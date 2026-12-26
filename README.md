**简体中文** · [English](README.en.md)

<div align="center">

<img src="docs/hero.webp" alt="MacDock v1.0.15 封面：Windows 秒变 Mac? —— 自研原生 Dock，装完就有 Mac 手感" width="100%" />

# MacDock v1.0.15 — 让 Windows 也有一条像 macOS 的 Dock

**原生 C# / WPF · .NET 8 · DirectComposition GPU 合成 · 零 Electron · 安装包 11.19 MiB（11,735,156 字节） · 免管理员权限装进用户目录**

[![Version](https://img.shields.io/badge/Version-v1.0.15-0A84FF?style=for-the-badge)](https://macdock.meinb.com/)
[![Platform](https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-5E5CE6?style=for-the-badge)](https://macdock.meinb.com/)
[![Installer Size](https://img.shields.io/badge/Installer-11.19%20MiB-30D158?style=for-the-badge)](#为什么选-macdock)
[![License](https://img.shields.io/badge/License-MIT-BF5AF2?style=for-the-badge)](LICENSE)

[🌐 官网与下载](https://macdock.meinb.com/) · [⬇️ 直链安装包](https://macdock-dl.oss-cn-heyuan.aliyuncs.com/MacDock-Setup-1.0.15.exe) · [💬 交流群 / 反馈](https://macdock.meinb.com/join.html)

<img src="docs/shot-desktop.webp" alt="MacDock 整屏界面示意：顶栏 + 桌面 + 居中排版的 Dock" width="100%" />

<sub>界面示意（Dock 已居中排版）：画面取自本机 3840×2160 实机截图，仅把 Dock 条挪到水平正中，壁纸与顶栏保持原样</sub>

> 独立开发与版权署名：**MacDock 作者（[@178903734-netizen](https://github.com/178903734-netizen)）**

</div>

---

## ✨ 为什么选 MacDock？

市面上的桌面美化软件常见两类问题：一类是套壳浏览器，一个「桌面挂件」背后塞着整套 Chromium，开机就吃掉几百 MB 内存；另一类动辄上百 MB 安装包，还要往系统目录写文件、要求管理员权限，卸载后桌面残留一堆改动。

**MacDock** 是**原生 .NET 8 + WPF** 桌面程序，直接和 Windows 的窗口管理器、DWM、DirectComposition 打交道，**没有 Electron、没有内嵌浏览器**；安装包 **11.19 MiB（11,735,156 字节）**，装进当前用户的 `%LOCALAPPDATA%\Programs\MacDockDesktop`，**全程不需要管理员权限**；不注入其它进程、**不修改任何系统文件**，所有快捷方式与开机自启都写在 HKCU；正常退出、崩溃、甚至被任务管理器强杀，都会把任务栏与桌面工作区**还原成原样**。

---

## 🎯 核心功能

- 🖱️ **Dock 悬停波浪放大**：按光标距离做连续鱼眼模型，光标正下方的图标不动、两侧对称推开，底座跟着向外撑开，图标放大时向上溢出条外 —— 和 macOS 一致。
- 🌀 **最小化「吸进」图标**：D3D11 + DirectComposition 在 GPU 上合成 Genie 形变，画面被吸进 Dock 图标，还原时从图标「长回来」，落点用最小化那一刻缓存的位置，不黑一下也不闪。
- 🚀 **启动台（Launchpad）**：最左边的液态玻璃图标点开全屏启动台，模糊桌面背景 + 应用网格 + 顶部搜索；图标异步加载、窗口预建，第二次打开只要 9–10 ms。
- 🎬 **台前调度（Stage Manager）** 在「设置 → 系统 → 台前调度模式」或侧边缩略图右键菜单选择打开方式。经典模式切换应用组，智能模式让录屏等工具和从工作窗口点开的浏览器尽量悬浮，自由模式默认保留当前布局。点侧边卡片可主动切换，按住 Shift 点击可并排。
  - 按住 Alt 点击 Dock 图标可临时打开一次。右键点击 Dock 图标或单个窗口的缩略图，选择「此应用始终悬浮打开」可记住选择。可在原菜单取消，也可在设置里移除。
  - 组合内两窗左右并排，三窗默认一主两副，四窗默认四宫格。拖动分隔线调整两边大小，靠近三分之一、二分之一、三分之二时会吸附。双击分隔线均分，四宫格中央圆点可同时调宽高。拖动窗口标题栏到另一格即可交换位置。
  - 鼠标移到标题栏中间稍停，点「单独」可临时放大，按 Esc 或点「返回组合」恢复。右键分隔线或点「布局」可左右互换、切换排列或恢复默认。点侧栏的成员卡可按上次单开时的尺寸打开，点组卡恢复组合。正式应用组会记住布局和比例，Shift 临时并排的调整仅在本次运行中保留。
  - 智能模式根据窗口类型、大小和点击来源判断，可能将普通链接也当成临时操作。浏览器自己控制新标签页，MacDock 只管理窗口。
- 🪟 **多窗口悬停预览**：一个应用开着好几个窗口时，悬停展开毛玻璃预览面板，每个窗口一张卡片（标题 + 缩略图），点哪张就切到哪个窗口。
- 🗓️ **顶栏（Menu Bar）**：屏幕顶边多一条会干活的栏 —— 输入法、WiFi、蓝牙、声音、托盘、日期时间、天气都是真实系统状态；点时间开通知中心，点控制中心调亮度音量。
- 🎧 **[灵动岛](docs/island.md)** 平时在主屏顶部留一条细线，悬停展开时钟、音乐控制、专注计时与录屏控制；支持 MiniCode 联动（键鼠交还、待办 / 授权 / 提问卡片、电脑控制常驻进度条）。在「设置 → 系统」可分别开关媒体、录屏控制和 MiniCode 本地接口。
- 🗂️ **桌面文件堆栈**：桌面图标隐藏后 Dock 自动多一个「桌面文件」入口，实时显示最近添加的桌面文件卡片；点开面板可查看全部桌面文件、搜索、排序、重命名，或一键恢复桌面图标；可在设置里让入口始终显示。
- 🔔 **通知中心与毛玻璃横幅**：按应用分组、可滚动、逐条滑出清除，也有「清除全部」；新通知从右上角弹横幅，悬停暂停消失，点正文跳到来源应用。
- 📌 **拖动排序 / 拖入添加 / 拖出移除**：按住图标左右拖动排序，其它图标弹簧平滑让位；把桌面 `.lnk` / `.exe` 拖进 Dock 即添加，拖到条外松手即移除，顺序存在 `dock.json`。
- 🗑️ **常驻废纸篓**：拖文件进去 = 移入系统回收站（可还原，绝不永久删除），拖过来时盖子掀开、松手合上压扁回弹。
- 🔁 **自动更新**：每 6 小时查一次更新清单，新版本弹横幅（每版只提示一次），下载后先校验 `sha256`，静默安装，新版本起不来自动回退上一版。
- 🛡️ **任务栏随开随关、退出即还原**：默认隐藏 Windows 任务栏，右键 Dock 或顶栏一键切回原生任务栏；Dock 以 AppBar 注册，最大化窗口底边正好停在 Dock 上沿。
- 🖥️ **最大化也像全屏一样**：在设置 → 系统里打开开关后，普通应用最大化铺满主屏时自动隐藏 Dock、顶栏与灵动岛，鼠标碰到屏幕边缘再唤出；默认关闭，开启后真正全屏的行为保持不变。
- ⚙️ **设置中心改完即生效**：外观（深色 / 浅色 / 石墨 / 自定义背景图、不透明度、图标大小、放大强度）、顶栏逐项开关、开机自启与卡片列位置，改一项当场重画，写盘有防抖。

---

## 🖼️ 核心界面一览

真实截图，均为 4K 原图压缩后的版本（仓库内为 webp，不存原图）。

| Dock 悬停波浪放大（光标处最大，两侧递减） | 台前调度卡片列 |
| :---: | :---: |
| ![悬停波浪放大](docs/shot-hero-wave.webp) | ![台前调度](docs/shot-stage.webp) |

| 控制中心（WiFi / 蓝牙、亮度、音量、后台应用） | 通知中心（按应用分组、可滚动） |
| :---: | :---: |
| ![控制中心](docs/panel-control.webp) | ![通知中心](docs/panel-notif.webp) |

| 设置中心（左边分组导航，右边一页一张卡片） | Dock 近景（运行中应用下方有小白点） |
| :---: | :---: |
| ![设置中心](docs/shot-settings.webp) | ![Dock 近景](docs/strip-dock.webp) |

---

## 🧱 原生是怎么实现的

| 能力 | 做法 |
|---|---|
| GPU 合成动画 | 波浪、弹跳、拖拽让位、废纸篓动画全在 DirectComposition 合成层跑，只改 `RenderTransform`，不触发布局重排 |
| DWM 缩略图镜像 | 最小化与还原取窗口「最后一帧」合成替身，所以吸入 / 长回来时不会黑屏闪烁 |
| 按 AppBar 注册 | Dock 自身高度从屏幕工作区里扣掉，最大化窗口底边落在 Dock 上沿，不会被盖住 |
| 真实窗口分组 | 按 exe 枚举顶层窗口归组，点击是激活真窗口而不是截图；多显示器、虚拟桌面都按系统真实状态 |
| 守护与恢复 | 独立守护进程在 Dock 进程消失后恢复任务栏与工作区，AppBar 残留不会把桌面永久缩小 |
| 托盘原生菜单 | 向原程序发系统消息取回它自己的右键菜单，个别不接受转发的程序兜底成自绘菜单 |

技术栈：`C# / WPF` · `net8.0-windows10.0.19041.0` · `Direct3D11` · `DirectComposition`（Vortice.D3D11 / Vortice.DirectComposition）· DWM 缩略图 API · AppBar / Shell 通知。

---

## 📥 系统要求与安装

| 项 | 要求 |
|---|---|
| 系统 | Windows 10 版本 2004（Build 19041）及以上，或 Windows 11 |
| 架构 | 64 位 x64 |
| 依赖 | .NET 8 Desktop Runtime（x64），**不随安装包附带**，安装程序会检查并提示 |
| 权限 | 免管理员，装到当前用户的 `%LOCALAPPDATA%\Programs\MacDockDesktop` |
| 安装包 | v1.0.15 · 11,735,156 字节（11.19 MiB） |
| SHA-256 | `0b60cd002696f27878a66313b2f253a7aeaf7913e7aa5b11cfdcfc8f812ca9d7` |

1. **装好 .NET 8 桌面运行时**：到微软官网下载 .NET 8 Desktop Runtime（x64），已经装过可跳过。
2. **运行安装包**：[下载 MacDock-Setup-1.0.15.exe](https://macdock-dl.oss-cn-heyuan.aliyuncs.com/MacDock-Setup-1.0.15.exe)（装之前可以先核对上面的 sha256），可选安装位置，可勾选「开机自动启动」「桌面快捷方式」「开始菜单快捷方式」，全程不需要管理员权限。
3. **Dock 出现在屏幕底边**。

**退出**：右键 Dock →「退出 Dock」，Windows 任务栏立刻恢复原样。
**卸载**：Windows 设置 → 应用 → 已安装的应用 → MacDock → 卸载。

官网 <https://macdock.meinb.com/> · 交流与反馈 <https://macdock.meinb.com/join.html>

---

## 🔄 自动更新

客户端内置更新，不用重新去官网找包：每隔 6 小时查一次 [update.json](https://macdock-dl.oss-cn-heyuan.aliyuncs.com/update.json) → 有新版本弹一条横幅（同一个版本只提示一次）→ 点横幅自动下载，下载完校验 `sha256`，不符就丢弃并换下一个地址 → 点「立即重启更新」静默安装并拉起新版 → 新版本启动失败自动回退上一版。

日志在 `%LOCALAPPDATA%\MacDockPrototype\`：`fly.log`（`update:` 行记录更新动作）、`setup.log`（安装器每一步）。

---

## ⚠️ 已知限制

写在这里比藏起来省事，这些都是当前版本的真实边界：

- Win+D、程序自己最小化这类「事件路径」没有 Genie 形变，只播系统那一次动画 —— 宁可少一次动画，也不让两次动画叠在一起错位。
- 抓不到窗口帧时（快照缺失或过期），还原会退化成「占位块 + 正确落点」的简版动画。
- UWP / 商店应用的窗口按宿主进程归组，不是每个磁贴一个图标。
- 个别托盘程序不接受转发的右键消息（例如微信、豆包），这些程序的托盘右键仍是 MacDock 自绘的菜单。
- 开发与实测环境是 Windows 10 22H2 x64；Windows 11 按要求支持但未逐项实测，AArch64 与更早的 Windows 10 不支持。

---

## 🛠️ 从源码构建

```powershell
# 主程序（需要 .NET 8 SDK）
cd prototype
dotnet build MacDockPrototype.csproj -c Release -r win-x64

# 打安装包（产物：installer\dist\MacDock-Setup-<Version>.exe）
powershell -NoProfile -ExecutionPolicy Bypass -File installer\build-installer.ps1 -Version 1.0.15
```

`prototype\version.txt` 里的 `1.0.0` 是本地打包时的固定版本号；对外发布版本由 `-Version` 参数注入三个工程，不改这个文件。

打包踩过的坑和打完后必查的几步（体积、依赖大小、payload 自检）记在 [prototype/installer/BUILD-LOG.md](prototype/installer/BUILD-LOG.md) 里，动手前建议先扫一眼。

---

## 📄 开源协议与第三方声明

本项目基于 [MIT License](LICENSE) 开源。

> MacDock 是**与 Apple Inc. 无任何关联**的独立第三方项目，未经 Apple 授权、赞助或认可。「macOS」「Mac」「Apple」是 Apple Inc. 的商标，此处仅用于说明界面相似性。本项目不包含、不复制 Apple 的任何代码或资源；截图中出现的第三方应用图标与名称归其各自所有者，仅用于展示程序实际运行效果。

如果 MacDock 让你的 Windows 桌面顺眼了，欢迎点亮右上角的 **⭐ Star**。

> 开发者与版权署名：**MacDock 作者** · 官网 [https://macdock.meinb.com](https://macdock.meinb.com/) · 交流群 [join.html](https://macdock.meinb.com/join.html)
