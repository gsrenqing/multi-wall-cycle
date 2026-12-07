// ============================================================================
//  MultiWallCycle · v2.5 版本升级检查
//  设计原则（沿用 AboutTime 已验证的做法）：
//    1) 只用 .NET Framework 自带组件（System.Net + System.Web.Extensions），不加第三方库；
//    2) 仓库里放 dist/version.txt（首行版本号，第二行 exe 文件名）：Gitee / GitHub 的 raw 都可用；
//    3) 先 Gitee 后 GitHub；raw 都取不到时改问 release 接口（有 release 也能升级）；
//    4) 下载下来先验三道（体积、MZ 头），不合格直接丢弃，绝不覆盖正在用的本体；
//    5) 替换本体走临时 .cmd：等本进程退出 → 复制 → 重新拉起 → 自删（exe 运行中被系统锁住）。
//  说明：本程序界面不做 DPI 感知声明，网络请求不涉及 UI，全部放在后台线程里跑。
// ============================================================================
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace MultiWallCycle
{
    sealed class UpdateInfo
    {
        public string Version = "";   // 远端声明的版本号
        public string Url = "";       // exe 下载地址
        public string Notes = "";     // 版本说明（可空）
        public string Source = "";    // 命中的源（Gitee / GitHub）
        public bool Newer;            // 是否比本机新
    }

    static class Updater
    {
        // 主端 Gitee、镜像 GitHub（两端账号不同，所以是两个 slug）
        public const string GiteeRepo = "oldnewbie/multi-wall-cycle";
        public const string GitHubRepo = "gsrenqing/multi-wall-cycle";
        public const string Branch = "main";

        const int TLS11 = 768;
        const int TLS12 = 3072;
        static bool _netReady;
        static bool _busy;

        /// <summary>本机版本（三段式，如 2.5.0）。</summary>
        public static string LocalVersion()
        {
            try
            {
                Version v = Assembly.GetExecutingAssembly().GetName().Version;
                return v.Major + "." + v.Minor + "." + v.Build;
            }
            catch (Exception) { return "0.0.0"; }
        }

        /// <summary>界面显示用（如 2.5；末段为 0 时不显示）。</summary>
        public static string DisplayVersion()
        {
            try
            {
                Version v = Assembly.GetExecutingAssembly().GetName().Version;
                return v.Build > 0 ? (v.Major + "." + v.Minor + "." + v.Build) : (v.Major + "." + v.Minor);
            }
            catch (Exception) { return "0.0"; }
        }

        /// <summary>版本号比较：只比前三段数字，缺位按 0 算。remote 更新返回 true。</summary>
        public static bool IsNewer(string remote, string local)
        {
            int[] a = ParseVer(remote), b = ParseVer(local);
            for (int i = 0; i < 3; i++)
            {
                if (a[i] > b[i]) { return true; }
                if (a[i] < b[i]) { return false; }
            }
            return false;
        }

        static int[] ParseVer(string s)
        {
            int[] r = new int[] { 0, 0, 0 };
            if (string.IsNullOrEmpty(s)) { return r; }
            s = s.Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) { s = s.Substring(1); }
            string[] parts = s.Split('.', '-', '+', ' ');
            for (int i = 0; i < 3 && i < parts.Length; i++)
            {
                int v = 0;
                int.TryParse(parts[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out v);
                r[i] = v;
            }
            return r;
        }

        /// <summary>Gitee / GitHub 现在只认 TLS1.2+，.NET 4.0 的默认值握手会失败，按数值补齐。</summary>
        static void PrepareNet()
        {
            if (_netReady) { return; }
            _netReady = true;
            try
            {
                ServicePointManager.SecurityProtocol =
                    (SecurityProtocolType)(TLS12 | TLS11 | (int)SecurityProtocolType.Tls);
            }
            catch (Exception) { }
            try
            {
                ServicePointManager.Expect100Continue = false;
                ServicePointManager.DefaultConnectionLimit = 4;
            }
            catch (Exception) { }
        }

        /// <summary>raw 版 version.txt 源（先 Gitee 后 GitHub；GitHub 在国内常连不上，超时给短一些）。</summary>
        static List<string[]> RawSources()
        {
            List<string[]> list = new List<string[]>();
            list.Add(new string[] { "Gitee", "https://gitee.com/" + GiteeRepo + "/raw/" + Branch + "/dist/", "12000" });
            list.Add(new string[] { "GitHub", "https://raw.githubusercontent.com/" + GitHubRepo + "/" + Branch + "/dist/", "6000" });
            return list;
        }

        static string Explain(Exception ex)
        {
            WebException we = ex as WebException;
            if (we != null)
            {
                HttpWebResponse r = we.Response as HttpWebResponse;
                if (r != null && (int)r.StatusCode == 404) { return "版本文件不存在(404)，仓库还没发布更新文件"; }
                if (r != null && (int)r.StatusCode == 403) { return "被服务器拒绝(403)，仓库可能设成了私有"; }
                if (we.Status == WebExceptionStatus.Timeout) { return "连接超时"; }
                if (we.Status == WebExceptionStatus.NameResolutionFailure ||
                    we.Status == WebExceptionStatus.ConnectFailure) { return "域名解析/连接失败，请检查网络"; }
                if (we.Status == WebExceptionStatus.SecureChannelFailure ||
                    we.Status == WebExceptionStatus.TrustFailure) { return "TLS 握手失败，系统可能缺 TLS1.2 支持"; }
            }
            if (ex.Message.IndexOf("SSL/TLS", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return "TLS 握手失败，请确认系统已启用 TLS1.2";
            }
            return ex.Message;
        }

        static string Fetch(string url, int timeoutMs)
        {
            PrepareNet();
            HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
            req.Timeout = timeoutMs;
            req.ReadWriteTimeout = timeoutMs;
            req.UserAgent = "MultiWallCycle-Updater/" + LocalVersion();
            req.CachePolicy = new System.Net.Cache.RequestCachePolicy(System.Net.Cache.RequestCacheLevel.NoCacheNoStore);
            using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
            using (Stream s = resp.GetResponseStream())
            using (StreamReader r = new StreamReader(s, Encoding.UTF8))
            {
                return r.ReadToEnd();
            }
        }

        static string AbsoluteUrl(string baseUrl, string rel)
        {
            if (rel.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                rel.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) { return rel; }
            return baseUrl + rel.TrimStart('/');
        }

        /// <summary>
        /// 查一次更新。任一源成功即返回 true 并填 info；全部失败返回 false 并写原因。
        /// 顺序：Gitee raw → GitHub raw → Gitee release → GitHub release。
        /// </summary>
        public static bool Check(out UpdateInfo info, out string log)
        {
            info = null;
            StringBuilder sb = new StringBuilder();
            string local = LocalVersion();
            sb.AppendLine("本机版本 " + local);

            foreach (string[] src in RawSources())
            {
                string name = src[0], baseUrl = src[1];
                int tmo = 12000;
                if (src.Length > 2) { int.TryParse(src[2], out tmo); }
                try
                {
                    string txt = Fetch(baseUrl + "version.txt", tmo);
                    if (string.IsNullOrEmpty(txt)) { sb.AppendLine(name + "：version.txt 为空"); continue; }
                    string[] lines = txt.Replace("\r", "").Split('\n');
                    string ver = (lines.Length > 0) ? lines[0].Trim() : "";
                    if (ver.Length == 0) { sb.AppendLine(name + "：version.txt 首行没有版本号"); continue; }

                    UpdateInfo ui = new UpdateInfo();
                    ui.Version = ver;
                    ui.Source = name;
                    ui.Url = (lines.Length > 1 && lines[1].Trim().Length > 0)
                        ? AbsoluteUrl(baseUrl, lines[1].Trim())
                        : baseUrl + "MultiWallCycle.exe";
                    if (lines.Length > 2) { ui.Notes = lines[2].Trim(); }
                    ui.Newer = IsNewer(ver, local);
                    info = ui;
                    sb.AppendLine(name + "：远端 " + ver + (ui.Newer ? "（有新版）" : "（已是最新）"));
                    log = sb.ToString();
                    return true;
                }
                catch (Exception ex)
                {
                    sb.AppendLine(name + "：失败 " + Explain(ex));
                }
            }

            // raw 都拿不到时，问 release 接口（有的仓库只发 release、不放 dist/version.txt）
            string[][] apis = new string[][]
            {
                new string[] { "Gitee", "https://gitee.com/api/v5/repos/" + GiteeRepo + "/releases/latest" },
                new string[] { "GitHub", "https://api.github.com/repos/" + GitHubRepo + "/releases/latest" }
            };
            foreach (string[] api in apis)
            {
                try
                {
                    string json = Fetch(api[1], 8000);
                    UpdateInfo ui = ParseRelease(json, api[0]);
                    if (ui == null || ui.Version.Length == 0)
                    {
                        sb.AppendLine(api[0] + " release：没有可用的版本号");
                        continue;
                    }
                    ui.Newer = IsNewer(ui.Version, local);
                    info = ui;
                    sb.AppendLine(api[0] + " release：远端 " + ui.Version + (ui.Newer ? "（有新版）" : "（已是最新）"));
                    log = sb.ToString();
                    return true;
                }
                catch (Exception ex)
                {
                    sb.AppendLine(api[0] + " release：失败 " + Explain(ex));
                }
            }

            log = sb.ToString();
            return false;
        }

        /// <summary>解析 release JSON（Gitee 与 GitHub 的字段名一致：tag_name / body / assets[].browser_download_url）</summary>
        static UpdateInfo ParseRelease(string json, string source)
        {
            try
            {
                JavaScriptSerializer js = new JavaScriptSerializer();
                Dictionary<string, object> root = js.Deserialize<Dictionary<string, object>>(json);
                if (root == null) { return null; }
                UpdateInfo ui = new UpdateInfo();
                ui.Source = source + " release";
                object tn;
                if (root.TryGetValue("tag_name", out tn) && tn != null) { ui.Version = tn.ToString().Trim(); }
                object body;
                if (root.TryGetValue("body", out body) && body != null) { ui.Notes = body.ToString().Trim(); }
                object assets;
                if (root.TryGetValue("assets", out assets))
                {
                    object[] arr = assets as object[];
                    if (arr != null)
                    {
                        foreach (object o in arr)
                        {
                            Dictionary<string, object> a = o as Dictionary<string, object>;
                            if (a == null) { continue; }
                            object nm, dl;
                            a.TryGetValue("name", out nm);
                            a.TryGetValue("browser_download_url", out dl);
                            if (dl == null) { continue; }
                            string fileName = nm != null ? nm.ToString() : dl.ToString();
                            if (fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                            {
                                ui.Url = dl.ToString();
                                break;
                            }
                        }
                    }
                }
                return ui;
            }
            catch (Exception) { return null; }
        }

        /// <summary>下载新版 exe 到临时目录并校验（体积 + MZ 头）。失败返回 null。</summary>
        public static string Download(string url, out string log)
        {
            log = "";
            string tmp = Path.Combine(Path.GetTempPath(), "MultiWallCycle_new.exe");
            try
            {
                if (File.Exists(tmp)) { File.Delete(tmp); }
                PrepareNet();
                HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
                req.Timeout = 60000;
                req.ReadWriteTimeout = 60000;
                req.UserAgent = "MultiWallCycle-Updater/" + LocalVersion();
                using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
                using (Stream s = resp.GetResponseStream())
                using (FileStream fs = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                {
                    s.CopyTo(fs);
                }

                FileInfo fi = new FileInfo(tmp);
                if (!fi.Exists || fi.Length < 1024 * 128)
                {
                    log = "下载体积异常：" + (fi.Exists ? fi.Length.ToString() : "0") + " 字节";
                    TryDelete(tmp);
                    return null;
                }
                byte[] head = new byte[2];
                using (FileStream fs = new FileStream(tmp, FileMode.Open, FileAccess.Read))
                {
                    fs.Read(head, 0, 2);
                }
                if (head[0] != (byte)'M' || head[1] != (byte)'Z')
                {
                    log = "下载内容不是可执行文件（多半是 404 页面）";
                    TryDelete(tmp);
                    return null;
                }
                log = "下载完成：" + fi.Length + " 字节";
                return tmp;
            }
            catch (Exception ex)
            {
                log = "下载失败：" + Explain(ex);
                TryDelete(tmp);
                return null;
            }
        }

        static void TryDelete(string p)
        {
            try { if (File.Exists(p)) { File.Delete(p); } } catch (Exception) { }
        }

        /// <summary>用临时 .cmd 完成「等本进程退出 → 覆盖本体 → 拉起新版 → 自删」。调用方随后立刻退出程序。</summary>
        public static bool LaunchReplace(string newExe, string curExe, out string log)
        {
            log = "";
            try
            {
                string bat = Path.Combine(Path.GetTempPath(), "MultiWallCycle_update.cmd");
                StringBuilder sb = new StringBuilder();
                sb.AppendLine("@echo off");
                sb.AppendLine("chcp 65001 >nul");
                sb.AppendLine(":wait");
                // 用 ping 作 1 秒延时：脚本以隐藏窗口启动，不需要控制台与键盘输入
                sb.AppendLine("ping -n 2 127.0.0.1 >nul");
                sb.AppendLine("copy /y \"" + newExe + "\" \"" + curExe + "\" >nul 2>nul");
                sb.AppendLine("if errorlevel 1 goto retry");
                sb.AppendLine("start \"\" \"" + curExe + "\"");
                sb.AppendLine("del \"" + newExe + "\" >nul 2>nul");
                sb.AppendLine("(goto) 2>nul & del \"%~f0\"");
                sb.AppendLine("exit /b");
                sb.AppendLine(":retry");
                sb.AppendLine("set /a n+=1");
                sb.AppendLine("if %n% LSS 60 goto wait");
                sb.AppendLine("exit /b");
                File.WriteAllText(bat, sb.ToString(), new UTF8Encoding(false));

                ProcessStartInfo psi = new ProcessStartInfo("cmd.exe", "/c \"" + bat + "\"");
                psi.UseShellExecute = true;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                Process.Start(psi);
                return true;
            }
            catch (Exception ex)
            {
                log = "启动替换脚本失败：" + ex.Message;
                return false;
            }
        }

        /// <summary>
        /// 检查更新入口。
        /// silentNoUpdate = true 时（托盘「关于」顺带检查）：无更新/连不上都保持静默，只有发现新版才弹提示。
        /// </summary>
        public static void CheckAsync(Form owner, bool silentNoUpdate)
        {
            CheckAsync(owner, silentNoUpdate, null);
        }

        public static void CheckAsync(Form owner, bool silentNoUpdate, Action onDone)
        {
            if (_busy) { return; }
            _busy = true;
            try
            {
                ThreadPool.QueueUserWorkItem(delegate
                {
                    UpdateInfo info = null;
                    string log = "";
                    bool ok = false;
                    try { ok = Check(out info, out log); }
                    catch (Exception ex) { log = ex.Message; }

                    if (owner == null || !owner.IsHandleCreated)
                    {
                        _busy = false;
                        if (onDone != null) { try { onDone(); } catch (Exception) { } }
                        return;
                    }
                    try
                    {
                        owner.BeginInvoke(new Action(delegate
                        {
                            try { HandleResult(owner, ok, info, log, silentNoUpdate); }
                            finally
                            {
                                _busy = false;
                                if (onDone != null) { try { onDone(); } catch (Exception) { } }
                            }
                        }));
                    }
                    catch (Exception)
                    {
                        _busy = false;
                        if (onDone != null) { try { onDone(); } catch (Exception) { } }
                    }
                });
            }
            catch (Exception)
            {
                _busy = false;
                if (onDone != null) { try { onDone(); } catch (Exception) { } }
            }
        }

        static void HandleResult(Form owner, bool ok, UpdateInfo info, string log, bool silentNoUpdate)
        {
            bool en = Lang.IsEn;
            if (!ok)
            {
                Log.Warn("检查更新失败：" + (log ?? "").Replace("\r", " ").Replace("\n", " | "));
                if (silentNoUpdate) { return; }
                MessageBox.Show(owner,
                    (en ? "Cannot reach the update server right now.\r\n\r\n"
                        : "暂时连不上更新服务器。\r\n\r\n")
                    + (en ? "Details:\r\n" : "详情：\r\n") + log,
                    Lang.T("upd.title"), MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (info == null || !info.Newer)
            {
                if (silentNoUpdate) { return; }
                MessageBox.Show(owner,
                    Lang.T("upd.none", LocalVersion()),
                    Lang.T("upd.title"), MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }

            string ask = Lang.T("upd.found", info.Version, LocalVersion());
            if (!string.IsNullOrEmpty(info.Notes))
            {
                // 说明文字只取第一行，避免弹窗被超长正文撑到满屏
                string note = info.Notes.Replace("\r", "").Split('\n')[0].Trim();
                if (note.Length > 160) { note = note.Substring(0, 160) + "…"; }
                if (note.Length > 0) { ask += "\r\n\r\n" + note; }
            }
            if (MessageBox.Show(owner, ask, Lang.T("upd.foundtitle"),
                    MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK)
            {
                return;
            }

            string dlog;
            string tmp = Download(info.Url, out dlog);
            if (tmp == null)
            {
                MessageBox.Show(owner, Lang.T("upd.dlfail", dlog),
                    Lang.T("upd.title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            string rlog;
            string cur = Application.ExecutablePath;
            if (!LaunchReplace(tmp, cur, out rlog))
            {
                MessageBox.Show(owner, Lang.T("upd.replacefail", rlog),
                    Lang.T("upd.title"), MessageBoxButtons.OK, MessageBoxIcon.Error);
                return;
            }
            MessageBox.Show(owner, Lang.T("upd.restart"),
                Lang.T("upd.title"), MessageBoxButtons.OK, MessageBoxIcon.Information);
            Application.Exit();
        }
    }
}