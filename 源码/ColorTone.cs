using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Threading;

namespace MultiWallCycle
{
    /// <summary>
    /// v2.5（测试版特性）：壁纸"色调签名"与主/副屏色调协调取图。
    ///
    /// 设计口径（与用户的约定一致）：
    /// ① 只看图片自身内容，不联网、不调外部进程；
    /// ② 签名只用两样东西——Lab 亮度 L* 与主色相 Hue（附带色度 Chroma 用于判断"这张图算不算有颜色"），
    ///    不做构图/风格相似度，避免过拟合也避免算力开销；
    /// ③ 取图不做"全库贪心"（那会让顺序轮换退化成永远那几张），只在"接下来 N 张"的滑动窗口里挑最接近的，
    ///    窗口里最好的一张也超阈值就老实按原顺序走（兜底，不硬凑）；
    /// ④ 签名按 路径|大小|修改时间 缓存，新图只算一次（解码到 32px，一张 4K 约 15~25ms）。
    /// </summary>
    public static class ColorTone
    {
        /// <summary>色调签名：L=Lab 亮度(0~100)，Hue=主色相(0~360)，Chroma=平均色度(0~1)。</summary>
        public struct Tone
        {
            public double L;
            public double Hue;
            public double Chroma;
            public bool Valid;
        }

        /// <summary>窗口大小：每次只在"接下来这么多张"里挑（太大=顺序被打乱，太小=挑不出相近的）。
        /// v2.5 实测后按用户要求由 8 扩到 16（匹配率更高，代价只是多比 8 张缓存签名，可忽略）。</summary>
        public const int WindowSize = 16;

        /// <summary>
        /// 色相在"色调距离"里的最大权重（剩下的是亮度权重）。
        /// 默认 0.35：以亮度为主，色相在有彩色的图上起辅助作用（v2.5 首版）。
        /// 编译 Test2 版时用 /define:TONE_COLOR70 切成 0.70——以色彩为主、亮度为辅，用来对比哪种更"稳"。
        /// 注意：色相权重并不是恒定的，还要乘以"两边都确实有彩色"的程度（见 Distance），
        /// 近乎黑白/灰雾的图对不会因为色相被误判。
        /// </summary>
#if TONE_COLOR70
        public const double DefaultHueWeight = 0.70;
#else
        public const double DefaultHueWeight = 0.35;
#endif

        /// <summary>运行时实际使用的色相权重（探针工具可改，用来对比不同权重）。</summary>
        public static double HueWeightMax = DefaultHueWeight;

        /// <summary>当前权重配比的可读描述（写进日志，方便对照两份 exe 的判定）。</summary>
        public static string ProfileName
        {
            get
            {
                return "色相 " + (int)Math.Round(HueWeightMax * 100) + "% / 亮度 "
                    + (int)Math.Round((1.0 - HueWeightMax) * 100) + "%";
            }
        }

        /// <summary>相似度阈值：超过它就认为"没有合适的"，按原顺序换（0~1，越小越严格）。
        /// v2.5 测试版3 由 0.28 收紧到 0.26（探针工具可临时改，用来复现旧口径）。</summary>
        public static double AcceptThreshold = 0.26;

        /// <summary>中性灰判定：平均色度低于此值，就当成"黑白/灰调图"。
        /// 这类图没有有意义的色相，只能按亮度和主屏比——所以给它们单独一条线，
        /// 否则永远抢不过彩色图（彩图靠色相就能拿很低的分）。探针可临时改，用于调这个门槛。</summary>
        public static double GrayChromaMax = 0.12;

        /// <summary>灰调图的"安全线"：只比亮度，亮度差 ≤ 0.30（ΔL* ≤ 12）就算合格，
        /// 并且优先于彩色匹配被选中。中性灰在色彩上对任何主屏都兼容，这是色彩学常识，也是实测结论。</summary>
        public const double GrayAcceptDl = 0.30;

        /// <summary>连着两张灰调时收紧一档，避免灰图连续霸屏（ΔL* ≤ 7 才继续优先）。</summary>
        public const double GrayAcceptDlTight = 0.18;

        /// <summary>完全匹配不上时的灰调兜底线：ΔL* ≤ 22 之内仍优先给灰调，
        /// 再暗/再亮就不硬塞了，老实按原顺序。</summary>
        public const double GrayFallbackDl = 0.55;

        /// <summary>新增图片的放宽阈值：新图自上次换图后加入，优先给它一次机会，
        /// 容忍度放宽到常规阈值的 2 倍；再超就回到常规窗口挑选（不让新图被色调饿死，也不硬塞）。</summary>
        public const double NewAcceptThreshold = 0.56;

        private static readonly Dictionary<string, Tone> _cache = new Dictionary<string, Tone>();
        private static readonly object _lock = new object();
        private static bool _loaded;
        private static bool _dirty;

        private static string IndexPath
        {
            get { return Path.Combine(ConfigIO.ConfigDir, "tone_index.txt"); }
        }

        private static string CacheKey(string path)
        {
            try
            {
                FileInfo fi = new FileInfo(path);
                if (!fi.Exists) { return string.Empty; }
                return fi.FullName.ToLowerInvariant() + "|" + fi.Length + "|" + fi.LastWriteTimeUtc.Ticks;
            }
            catch
            {
                return string.Empty;
            }
        }

        // ---------------- 索引持久化 ----------------

        private static void EnsureLoaded()
        {
            if (_loaded) { return; }
            _loaded = true;
            try
            {
                if (!File.Exists(IndexPath)) { return; }
                string[] lines = File.ReadAllLines(IndexPath);
                foreach (string line in lines)
                {
                    if (line.Length == 0 || line[0] == '#') { continue; }
                    string[] parts = line.Split('\t');
                    if (parts.Length < 4) { continue; }
                    Tone t = new Tone();
                    t.L = double.Parse(parts[1]);
                    t.Hue = double.Parse(parts[2]);
                    t.Chroma = double.Parse(parts[3]);
                    t.Valid = true;
                    _cache[parts[0]] = t;
                }
            }
            catch (Exception ex)
            {
                Log.Warn("色调索引读取失败（将重建）: " + ex.Message);
                _cache.Clear();
            }
        }

        /// <summary>把新增的签名落盘（原子写；失败只记 Warn，不影响轮换）。</summary>
        public static void Flush()
        {
            lock (_lock)
            {
                if (!_dirty) { return; }
                _dirty = false;
                try
                {
                    Directory.CreateDirectory(ConfigIO.ConfigDir);
                    string tmp = IndexPath + ".tmp";
                    using (StreamWriter w = new StreamWriter(tmp, false, new System.Text.UTF8Encoding(false)))
                    {
                        w.WriteLine("# MultiWallCycle 色调索引 v1（键 = 全路径|字节数|修改时间Ticks）");
                        foreach (KeyValuePair<string, Tone> kv in _cache)
                        {
                            Tone t = kv.Value;
                            w.WriteLine(kv.Key + "\t" + t.L.ToString("F1") + "\t" + t.Hue.ToString("F1")
                                + "\t" + t.Chroma.ToString("F2"));
                        }
                    }
                    if (File.Exists(IndexPath)) { File.Replace(tmp, IndexPath, null); }
                    else { File.Move(tmp, IndexPath); }
                }
                catch (Exception ex)
                {
                    Log.Warn("色调索引写入失败（下次再写）: " + ex.Message);
                }
            }
        }

        // ---------------- 签名计算 ----------------

        /// <summary>取某张图的色调签名（带缓存）。取不到（文件损坏/格式不支持）返回 Valid=false。</summary>
        public static Tone Signature(string path)
        {
            string key = CacheKey(path);
            if (key.Length == 0) { return new Tone(); }
            lock (_lock)
            {
                EnsureLoaded();
                Tone cached;
                if (_cache.TryGetValue(key, out cached)) { return cached; }
            }

            Tone t = Compute(path);
            lock (_lock)
            {
                // 计算期间可能别的线程已经写入，重复也无妨（同图同结果）
                _cache[key] = t;
                if (t.Valid) { _dirty = true; }
            }
            return t;
        }

        /// <summary>解码到 32px 后统计亮度与色相。任何异常都退化为"无签名"，绝不影响换图。</summary>
        private static Tone Compute(string path)
        {
            Tone t = new Tone();
            byte[] buf = null;
            int w = 0, h = 0;
            try
            {
                // 只用 GDI+，不用 WPF 的 WIC（WIC 一旦在本进程初始化，会把进程 DPI 感知改成
                // PerMonitor，界面整体按 175% 重新缩放，AutoSize 的文字标签随即变宽、压住相邻按钮。
                // v2.4 的界面是靠"进程不感知 DPI + 系统虚拟化"才稳的，这条不能动。）
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (Image img = Image.FromStream(fs, false, false))
                {
                    using (Bitmap small = new Bitmap(32, 32, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                    {
                        using (Graphics g = Graphics.FromImage(small))
                        {
                            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.Bilinear;
                            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
                            g.DrawImage(img, new Rectangle(0, 0, 32, 32));
                        }
                        w = small.Width;
                        h = small.Height;
                        buf = new byte[w * h * 4];
                        System.Drawing.Imaging.BitmapData bd = small.LockBits(
                            new Rectangle(0, 0, w, h),
                            System.Drawing.Imaging.ImageLockMode.ReadOnly,
                            System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                        try
                        {
                            for (int y = 0; y < h; y++)
                            {
                                IntPtr row = (IntPtr)((long)bd.Scan0 + (long)y * bd.Stride);
                                System.Runtime.InteropServices.Marshal.Copy(row, buf, y * w * 4, w * 4);
                            }
                        }
                        finally
                        {
                            small.UnlockBits(bd);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warn("色调分析：解码失败（该图不参与色调协调） " + Path.GetFileName(path) + " : " + ex.Message);
                return t;
            }

            if (w <= 0 || h <= 0 || buf == null) { return t; }

            double sumL = 0.0;
            int n = 0;
            double[] hueW = new double[24];      // 24 个 15° 色相桶，按 S*V 加权
            double sumChroma = 0.0;
            double sumChromaW = 0.0;
            double cosSum = 0.0, sinSum = 0.0;   // 色相圆周平均（避免 0°/360° 断裂）

            for (int i = 0, p = 0; i < w * h; i++, p += 4)
            {
                double b = buf[p] / 255.0;
                double g = buf[p + 1] / 255.0;
                double r = buf[p + 2] / 255.0;

                // sRGB → 线性光，再取相对亮度 → Lab 的 L*（0=黑, 100=白）
                double lr = Lin(r), lg = Lin(g), lb = Lin(b);
                double y = 0.2126 * lr + 0.7152 * lg + 0.0722 * lb;
                double lstar = y > 0.008856 ? (116.0 * Math.Pow(y, 1.0 / 3.0) - 16.0) : (903.3 * y);
                if (lstar < 0) { lstar = 0; }
                if (lstar > 100) { lstar = 100; }
                sumL += lstar;
                n++;

                double max = Math.Max(r, Math.Max(g, b));
                double min = Math.Min(r, Math.Min(g, b));
                double v = max;
                double s = max <= 0.0001 ? 0.0 : (max - min) / max;
                sumChroma += s;

                // 只有"有颜色且不太亮/不太暗"的像素参与色相统计：天空过曝、阴影、纯灰都不该定调子
                if (s >= 0.12 && v >= 0.15 && v <= 0.92)
                {
                    double hue;
                    double d = max - min;
                    if (d < 0.0001) { hue = 0; }
                    else if (max == r) { hue = 60.0 * (((g - b) / d) % 6.0); }
                    else if (max == g) { hue = 60.0 * (((b - r) / d) + 2.0); }
                    else { hue = 60.0 * (((r - g) / d) + 4.0); }
                    if (hue < 0) { hue += 360.0; }

                    double weight = s * v;
                    int bin = (int)(hue / 15.0);
                    if (bin < 0) { bin = 0; }
                    if (bin > 23) { bin = 23; }
                    hueW[bin] += weight;
                    sumChromaW += weight;

                    double rad = hue * Math.PI / 180.0;
                    cosSum += Math.Cos(rad) * weight;
                    sinSum += Math.Sin(rad) * weight;
                }
            }

            if (n == 0) { return t; }
            t.L = sumL / n;
            t.Chroma = sumChroma / n;

            if (sumChromaW > 0.0001)
            {
                double hue = Math.Atan2(sinSum, cosSum) * 180.0 / Math.PI;
                if (hue < 0) { hue += 360.0; }
                t.Hue = hue;
            }
            else
            {
                t.Hue = 0;   // 近乎无彩色：色相不可靠，距离计算里会被降权
            }
            t.Valid = true;
            return t;
        }

        private static double Lin(double c)
        {
            return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
        }

        // ---------------- 相似度 ----------------

        /// <summary>
        /// 两张图的色调距离（0=几乎一样，1=完全不像）。
        /// 亮度差占主要权重；色相按圆周距离计，且只有两边都"确实有颜色"时才计入——
        /// 否则把蓝天和灰色水泥墙的"色相差"当回事，等于瞎判。
        /// </summary>
        public static double Distance(Tone a, Tone b)
        {
            if (!a.Valid || !b.Valid) { return 1.0; }

            double dl = Math.Abs(a.L - b.L) / 40.0;       // 亮度差 40 个单位即视为差满
            if (dl > 1.0) { dl = 1.0; }

            double dh = 0.0;
            double minC = Math.Min(a.Chroma, b.Chroma);
            if (minC > 0.02)
            {
                double d = Math.Abs(a.Hue - b.Hue);
                if (d > 180.0) { d = 360.0 - d; }
                dh = d / 180.0;
            }

            // 有颜色的程度 → 色相权重（色度越低越不看重色相，退化成"只比明暗"）
            double wHue = HueWeightMax * Math.Min(1.0, minC / 0.30);
            double wL = 1.0 - wHue;
            return wL * dl + wHue * dh;
        }

        /// <summary>
        /// 给候选序列打分：返回最佳候选在 seqPos 起的窗口内的偏移（0 起），以及分数。
        /// v2.5：excludePath —— 主屏当前正在用的那张要从候选里剔除，避免"主副屏同一个文件夹时
        /// 色调匹配把同一张图又挑一次"（两屏同图，副屏就白换了）。
        /// </summary>
        public static int PickBest(List<string> order, int seqPos, Tone reference, int window, string excludePath,
            out double bestScore, out List<string> trace)
        {
            bestScore = 1.0;
            int bestOffset = -1;
            trace = new List<string>();
            if (!reference.Valid || order == null || order.Count == 0) { return -1; }

            int n = Math.Min(window, order.Count);
            for (int k = 0; k < n; k++)
            {
                int idx = (seqPos + k) % order.Count;
                if (idx < 0) { idx += order.Count; }
                // 参考图自己（偏移 0 那张）当然最像，但它就是"下一张"，没有协调意义，跳过
                if (k == 0) { continue; }
                if (IsExcluded(order[idx], excludePath))
                {
                    trace.Add(k + ":" + Path.GetFileName(order[idx]) + "=主屏当前图，跳过");
                    continue;
                }
                Tone t = Signature(order[idx]);
                double score = Distance(reference, t);
                trace.Add(k + ":" + Path.GetFileName(order[idx]) + "=" + score.ToString("F2"));
                if (score < bestScore)
                {
                    bestScore = score;
                    bestOffset = k;
                }
            }
            return bestOffset;
        }

        /// <summary>v2.5：在给定的一小组候选里挑最接近的（用于"新增图片优先"）。
        /// 与窗口版不同：这里不跳过第 1 张——新图只有它们自己参与比较。</summary>
        public static int PickSubset(List<string> candidates, Tone reference, string excludePath,
            out double bestScore, out List<string> trace)
        {
            bestScore = 1.0;
            trace = new List<string>();
            if (!reference.Valid || candidates == null || candidates.Count == 0) { return -1; }
            int best = -1;
            for (int k = 0; k < candidates.Count; k++)
            {
                if (IsExcluded(candidates[k], excludePath))
                {
                    trace.Add(k + ":" + Path.GetFileName(candidates[k]) + "=主屏当前图，跳过");
                    continue;
                }
                Tone t = Signature(candidates[k]);
                double score = Distance(reference, t);
                trace.Add(k + ":" + Path.GetFileName(candidates[k]) + "=" + score.ToString("F2"));
                if (score < bestScore)
                {
                    bestScore = score;
                    best = k;
                }
            }
            return best;
        }

        private static bool IsExcluded(string path, string excludePath)
        {
            return !string.IsNullOrEmpty(excludePath) && path != null
                && string.Equals(path, excludePath, StringComparison.OrdinalIgnoreCase);
        }

        // ---------------- 窗口择一（v2.5 测试版3：灰调优先） ----------------

        /// <summary>这次窗口择一的结果类型，用于写日志与"上一张是不是灰调"的记档。</summary>
        public enum ToneMatchKind
        {
            /// <summary>窗口里没有合格候选，交给调用方按原顺序换。</summary>
            None = 0,
            /// <summary>常规彩色匹配（距离 ≤ AcceptThreshold）。</summary>
            Color = 1,
            /// <summary>黑白/灰调优先（亮度差 ≤ GrayAcceptDl）。</summary>
            GrayPreferred = 2,
            /// <summary>完全匹配不上，改给黑白/灰调（亮度差 ≤ GrayFallbackDl）。</summary>
            GrayFallback = 3
        }

        /// <summary>
        /// v2.5 测试版3：在窗口里择一，顺序是
        /// ① 有亮度相合的"黑白/灰调"候选 → 优先给它（中性灰配任何主屏都不脏色）；
        /// ② 否则按常规色调距离挑，且必须 ≤ AcceptThreshold（0.26）；
        /// ③ 常规也挑不出来 → 再看有没有亮度勉强能看的灰调，优先给它；
        /// ④ 都没有 → 返回 -1，调用方按原顺序换。
        /// 窗口第 1 张（偏移 0）始终跳过——那就是"下一张"，拿它当候选等于什么都没做。
        /// </summary>
        public static int PickWindow(List<string> window, Tone reference, string excludePath, string avoidPath,
            bool lastWasGray, out double score, out ToneMatchKind kind, out List<string> trace)
        {
            score = 1.0;
            kind = ToneMatchKind.None;
            trace = new List<string>();
            if (!reference.Valid || window == null || window.Count == 0) { return -1; }

            int bestColor = -1; double bestColorScore = 1.0;
            int bestGray = -1; double bestGrayDl = 1.0;
            int fallbackGray = -1; double fallbackDl = 1.0;

            for (int k = 1; k < window.Count; k++)
            {
                string p = window[k];
                if (IsExcluded(p, excludePath))
                {
                    trace.Add(k + ":" + Path.GetFileName(p) + "=主屏当前图，跳过");
                    continue;
                }
                if (IsExcluded(p, avoidPath))
                {
                    trace.Add(k + ":" + Path.GetFileName(p) + "=本屏上一张，跳过");
                    continue;
                }
                Tone t = Signature(p);
                if (!t.Valid)
                {
                    trace.Add(k + ":" + Path.GetFileName(p) + "=读取失败，跳过");
                    continue;
                }

                if (t.Chroma < GrayChromaMax)
                {
                    // 灰调：色相没意义，只看亮度
                    double dl = Math.Min(1.0, Math.Abs(reference.L - t.L) / 40.0);
                    trace.Add(k + ":" + Path.GetFileName(p) + "=灰调，亮度差 " + dl.ToString("F2"));
                    double limit = lastWasGray ? GrayAcceptDlTight : GrayAcceptDl;
                    if (dl <= limit && dl < bestGrayDl) { bestGrayDl = dl; bestGray = k; }
                    if (dl <= GrayFallbackDl && dl < fallbackDl) { fallbackDl = dl; fallbackGray = k; }
                }
                else
                {
                    double s = Distance(reference, t);
                    trace.Add(k + ":" + Path.GetFileName(p) + "=" + s.ToString("F2"));
                    if (s < bestColorScore) { bestColorScore = s; bestColor = k; }
                }
            }

            if (bestGray >= 0)
            {
                score = bestGrayDl;
                kind = ToneMatchKind.GrayPreferred;
                return bestGray;
            }
            if (bestColor >= 0 && bestColorScore <= AcceptThreshold)
            {
                score = bestColorScore;
                kind = ToneMatchKind.Color;
                return bestColor;
            }
            if (fallbackGray >= 0)
            {
                score = fallbackDl;
                kind = ToneMatchKind.GrayFallback;
                return fallbackGray;
            }

            score = bestColorScore;
            return -1;
        }

        /// <summary>
        /// v2.5：后台预热若干文件夹的签名（每次启动/重扫时做一次），
        /// 让"第一次换图"不必现场解码 8 张。低优先级线程，出错只记日志。
        /// </summary>
        public static void WarmAsync(List<string> folders)
        {
            if (folders == null || folders.Count == 0) { return; }
            Thread th = new Thread(delegate()
            {
                try
                {
                    int done = 0;
                    foreach (string folder in folders)
                    {
                        if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder)) { continue; }
                        string[] all;
                        try { all = Directory.GetFiles(folder); }
                        catch { continue; }
                        foreach (string f in all)
                        {
                            string ext = Path.GetExtension(f).ToLowerInvariant();
                            if (ext != ".jpg" && ext != ".jpeg" && ext != ".png" && ext != ".bmp"
                                && ext != ".webp" && ext != ".gif") { continue; }
                            Signature(f);
                            done++;
                            if (done % 32 == 0) { Flush(); }
                            if (done >= 500) { break; }   // 单次预热上限，避免超大图库拖太久
                        }
                        if (done >= 500) { break; }
                    }
                    Flush();
                    Log.Info("色调索引预热完成，本次分析 " + done + " 张");
                }
                catch (Exception ex)
                {
                    Log.Warn("色调索引预热失败: " + ex.Message);
                }
            });
            th.IsBackground = true;
            th.Priority = ThreadPriority.BelowNormal;
            th.Start();
        }
    }
}
