# MultiWallCycle (Multi-Monitor Slideshow Wallpaper)

A Windows desktop wallpaper rotation tool that fills the gaps left by the Microsoft Store app Dynamic Theme: **each monitor can use its own wallpaper folder and rotation interval**, built on the native Windows `IDesktopWallpaper` COM interface. It supports automatic Chinese/English switching and a portable green build.

- Version: **v2.5.0.0** (stable, portable / no installer)
- Runtime: Windows 10 / 11 (.NET Framework 4.x)
- Stack: C# / WinForms / WPF (PresentationCore, WindowsBase, System.Xaml)

## What's new in v2.5

- **Fixed**: after a low-resolution fullscreen game exited, the wallpaper caption stayed huge and never recovered. The caption size is derived from the monitor width cached by the engine; the game's mode left a stale value behind. The rect is now re-read before every switch and whenever the layout signature changes.
- **New**: on secondary monitors, "Match main tone" — picks the image (within the next 16) whose brightness and dominant hue are closest to the main screen's current wallpaper; black-and-white / low-saturation images are preferred when nothing is close enough. The interval follows the main screen.
- **New**: "Check updates" button next to Uninstall (with the current version shown), and a silent update check when opening About from the tray. Updates come from this repository's `dist/version.txt`.

## Repository Layout

```
├─ 源码/            # C# sources and icons
├─ 成品/            # MultiWallCycle.exe and sha256
├─ dist/            # version.txt + exe used by the built-in updater
├─ build.bat        # One-click build script (release, no log files)
├─ LICENSE          # GPL-3.0
└─ README.md
```

## Main Modules

| Source file | Responsibility |
|---|---|
| `Program.cs` | Entry point |
| `MainForm.cs` | Main UI (draft-based settings) |
| `WallpaperEngine.cs` | Wallpaper rotation engine (IDesktopWallpaper) |
| `Bing.cs` | Bing wallpaper fetching |
| `Config.cs` | Config read/write (portable config.json supported) |
| `CaptionSettingsForm.cs` | Caption / settings dialog |
| `ImageMeta.cs` | Image metadata (Exif) |
| `ColorTone.cs` | Colour/brightness signature & cross-screen tone matching |
| `Update.cs` | Version check and self-replacement |
| `Lang.cs` | Chinese/English text table |
| `AutoStart.cs` / `Uninstall.cs` | Auto-start / uninstall cleanup |
| `NativeMethods.cs` | Win32 interop |

## Build from Source

Double-click `build.bat`, or invoke the .NET Framework built-in `csc.exe` manually:

```powershell
.\build.bat
```

The output is `成品\MultiWallCycle.exe`. Use the test build's `build-test.bat` (output to `_test\`) when you need logs for troubleshooting.

> If the generated exe disappears immediately, it was most likely blocked by security software (e.g. Huorong). Add the folder to the whitelist and rebuild.

## Usage

Put `MultiWallCycle.exe` in a fixed folder and run it; for each monitor, choose a wallpaper folder and rotation interval, then click "Save and apply". The button next to Uninstall checks for a new release; About in the tray menu checks silently.

## License

This project is open-sourced under **GPL-3.0**; see [LICENSE](LICENSE). For non-commercial study and testing only. The author is not liable for any issues arising from its use and does not commit to future upgrades.

---

# 中文说明

一款 Windows 桌面壁纸定时轮换工具，补足微软商店 Dynamic Theme 的短板：**每个显示器可设置不同壁纸与不同更换间隔**，基于 Windows 原生 `IDesktopWallpaper` COM 接口实现。支持中英文界面自动切换、开机自启与绿色便携配置。

## v2.5 更新要点

- **修复**：进出低分辨率全屏游戏后，壁纸上的文字描述变得巨大且换图也不恢复。字号按"原图宽÷屏宽"换算，而屏宽取自缓存；游戏改过分辨率后该缓存值没被刷新。现在每次换图前、以及检测到布局变化时都会重新查询屏幕尺寸。
- **新增**：副屏「色调尽量与主屏协调」——在接下来的 16 张里挑亮度与主色相最接近主屏当前壁纸的一张；都不够接近时优先安排黑白/灰调图。更换间隔自动跟随主屏。
- **新增**：「卸载」旁的「检查更新」按钮（旁边显示当前版本），托盘「关于」关闭后静默检查更新。更新取自本仓库 `dist/version.txt`。

## 目录结构

```
├─ 源码/            # C# 源码与图标
├─ 成品/            # MultiWallCycle.exe、sha256
├─ dist/            # 内置更新检查用的 version.txt 与 exe
├─ build.bat        # 一键编译脚本（正式版，不写日志）
├─ LICENSE          # GPL-3.0
└─ README.md
```

## 主要模块

| 源码文件 | 职责 |
|---|---|
| `Program.cs` | 程序入口 |
| `MainForm.cs` | 主界面（草稿制设置） |
| `WallpaperEngine.cs` | 壁纸轮换引擎（IDesktopWallpaper） |
| `Bing.cs` | Bing 壁纸获取 |
| `Config.cs` | 配置读写（支持便携 config.json） |
| `CaptionSettingsForm.cs` | 字幕/设置窗口 |
| `ImageMeta.cs` | 图片元信息（Exif） |
| `ColorTone.cs` | 色调/亮度签名与跨屏色调匹配 |
| `Update.cs` | 版本检查与自替换升级 |
| `Lang.cs` | 中英文案表 |
| `AutoStart.cs` / `Uninstall.cs` | 开机自启 / 卸载清理 |
| `NativeMethods.cs` | Win32 互操作 |

## 从源码编译

双击 `build.bat`，或手动调用 .NET Framework 自带 `csc.exe`：

```powershell
.\build.bat
```

编译产物为 `成品\MultiWallCycle.exe`。需要日志排查时可参考 v2.5 测试版的 `build-test.bat`（输出到 `_test\`）。

> 若生成的 exe 立刻消失，多为安全软件（如火绒）拦截，请将目录加入白名单后重新编译。

## 使用

把 `MultiWallCycle.exe` 放到固定文件夹后双击运行，每块屏分别选择壁纸文件夹与更换间隔，点「保存并应用」。左下角「卸载」旁的按钮可检查更新，托盘「关于」关闭后也会静默检查一次。

## 许可

本项目以 **GPL-3.0** 协议开源，详见 [LICENSE](LICENSE)。仅限非商业用途的学习、测试；作者不对使用过程中出现的问题负责，也不承诺后续版本升级。
