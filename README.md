# MacDock 原型 v0.2（.NET 8 + WPF）

屏幕底部一条贴屏幕底边的半透明圆角图标栏，鼠标悬停时图标按距离波浪放大并显示名称气泡，
点击图标激活已运行的应用（不新开实例），接管 Windows 任务栏（默认隐藏，右键可还原），
窗口最小化时画面飞入 Dock 图标。只用 .NET 8 自带框架，无第三方 NuGet 包。

## 怎么跑 / 怎么退

- 双击 `MacDockPrototype.exe`，或桌面快捷方式「MacDock 原型.lnk」。
- Dock 贴屏幕底边居中，并隐藏 Windows 任务栏。
- 退出：在 Dock 条上右键 →「退出 Dock」。退出、崩溃、被强杀都会把任务栏放回来：
  - 正常退出 `OnClosed` 恢复；
  - 未处理异常时恢复；
  - 同 exe 起的守护进程（`--guard <pid>`）在 Dock 进程消失后恢复（哪怕被任务管理器强杀）。
- 右键菜单里「显示任务栏 / 隐藏任务栏」可随时还原系统任务栏（运行时隐藏的那个入口）。

## v0.2 做了什么

- **视觉**：48 DIP 图标、10 DIP 间距、18 DIP 圆角条、顶部细高光描边；图标放大时向上溢出条外（macOS 行为），
  悬停名称气泡是独立的小窗口贴着图标上方；运行中的应用图标下方有小白点。
- **动画**：所有图标用 `RenderTransform`（Scale + Translate）每帧更新，不触发布局重排；
  缩放按鼠标距离衰减（`1 - d/R`，指数 1.35，峰值 1.62 倍），放大时相邻图标被挤压平移，条宽保持不变。
  帧率实测 60 fps（`%LOCALAPPDATA%\MacDockPrototype\run.log` 里的 `fps=` 行）。
- **应用模型**：枚举顶层窗口（跳过工具窗口、cloaked、无标题、过小的窗口），按 exe 归组；
  桌面/开始菜单快捷方式作为固定项，并按 `.lnk` 目标 exe 与运行中应用合并。
  点击图标：有窗口 → 激活（最小化则先还原）；没有 → 启动。
- **任务栏接管**：`FindWindow("Shell_TrayWnd")` + `ShowWindow(SW_HIDE)`。
- **最小化动画**：拦标题栏最小化按钮（`WH_MOUSE_LL` + `WM_NCHITTEST==HTMINBUTTON`），先在 down 时后台抓
  "画面 + 它对应的可见矩形"（`DWMWA_EXTENDED_FRAME_BOUNDS`），up 后临时关掉该系统过渡、替身层先画一帧
  静态画面（`PresentStatic` + `DwmFlush`）盖住真窗口，再 `SW_MINIMIZE` 并播 420ms Genie 吸入。
  **拦不到的入口（Win+D、程序自己最小化、窗口不响应 WM_NCHITTEST）不补替身**，只让系统那一次动画播完
  —— 否则会出现"界面先缩小一下、然后又飞一次"。
- **还原动画**：从 Dock 图标长回窗口（380ms），落点用与快照成对的可见矩形，收尾 `SW_RESTORE` 后再交叉淡出替身。
- **最大化/还原（绿按钮）**：不拦，交回系统 DWM 动画。系统过渡只在上面两段替身动画期间临时关闭，
  动画收尾立刻恢复（`EnableTransitions`），保证最大化仍然是系统动画。

## 渲染路径与已知限制

- 主窗口是 `WindowStyle=None` + `AllowsTransparency=True` 的**分层窗口**，WPF 对这种窗口走**软件渲染**
  （不进 GPU 合成），日志里 `allowsTransparency=True`、`renderTier=2` 说明系统本身有硬件加速能力，但这一路用不上。
- 为把帧率做上去做的三件事（都在代码里）：
  1. 帧驱动从 `DispatcherTimer`（受 15.6ms 定时器精度限制，实测 39 fps）改为 `CompositionTarget.Rendering`，
     并用一次 `InvalidateVisual()` 把空闲的渲染循环拉起来 → 实测 60 fps，最大帧间隔 46ms → 21ms；
  2. 图标源位图预缩放到"最大显示尺寸"（48×1.62×DPI），动画时接近 1:1 采样，缩放模式用 `Linear`；
  3. 条的圆角渐变背景预渲染成 `RenderTargetBitmap`，每帧只剩一次图片 blit；
     名称气泡移出主窗口（独立小窗口），主窗口高度 132→96 DIP，减少每帧重绘面积。
- 仍然存在、需要下一版换渲染路径才能解决：
  - 气泡是真实窗口，hover 快速切换时可能有 1 帧延迟；
  - 分层窗口无法局部失效，每帧整窗提交，图标很多（20+）时软件合成为主成本；
  - 真·Genie 扭曲效果做不到：最小化是用 `PrintWindow` 截图 + 缩放位移动画近似，
    部分硬件加速应用（如某些 Chromium 窗口）抓不到画面时会退化为用应用图标飞行；
  - 不接管 Windows 的窗口 Z 序/多桌面，UWP 应用的窗口归组按宿主 exe 计算。
- 有意不做：台前调度、通知、写注册表、开机自启、改系统主题。

## 验证记录（本机实测，2026-11-27）

| 项目 | 结果 |
| --- | --- |
| 启动 | 进程数 1，无子进程（不弹 cmd/conhost）；重复启动仍是 1 个实例 |
| 悬停波浪放大 | 截图对比有差异，`fps=60.0 costMs=0.0 dtMaxMs=21.0` |
| 点击已运行应用 | 前台窗口 notepad → Weixin（pid 3000），Weixin 实例数 5 → 5（未新开） |
| 最小化动画 | `fly.log`: `entry=notepad captured=True from=991,175,1045,718 to=3096,2055,84,84`，抓帧显示飞行画面 |
| 任务栏 | 启动后 `Shell_TrayWnd` visible True → False；退出/守护进程恢复 |
| 退出 | 进程数 0，任务栏恢复 |
| 最小化（拦截路径） | `--test-minimize`：`minhook: play from=1002,175 1023x707 shot=1023x707`（画面与矩形成对），只剩一段 `anim frames=30 dur=420ms`，窗口 `iconic=True` |
| 图标落点（交叉验证） | 两条独立来源对上：自算 `computed=2679,2067 60x60` vs WPF 图标元素真实屏幕位置 `visual=2679,2068 60x60`，`delta=(0,2,1) verdict=OK` |
| 最小化（事后路径） | `ShowWindow(SW_MINIMIZE)` 走 `EVENT_SYSTEM_MINIMIZESTART`：日志 `fly: skip event-path minimize (system animation only)`，不再叠加替身，全程只有系统那一次 |
| 还原落点 | `VERDICT restorePos=OK`（delta=(0,0,0,0)，`restore: afterHide luma=251.4` 无黑帧，快照 `cached=True shot=1023x707` 未退化成图标） |
| 最大化/还原（绿按钮） | 不拦截，交回系统：`--test-maximize` 点按钮后 `zoomed=True visible=True`，日志无 `maxhook`/`maxanim` |
| DComp 替身层 | `--dcomp-test`：160 帧/2600ms ≈61fps（vsync 锁帧），readback `colored=12560 alphaSet=12560` 证明确实出画面 |

运行期事实日志：`%LOCALAPPDATA%\MacDockPrototype\run.log`（DPI、窗口像素矩形、图标坐标、fps），
`fly.log`（最小化钩子与飞行动画参数）。

## 文件

```
prototype/
  MacDockPrototype.csproj / app.manifest (PerMonitorV2)
  App.xaml(.cs)          单实例、--guard 守护、异常兜底恢复任务栏
  DockWindow.xaml(.cs)   条布局、波浪放大、点击行为、最小化钩子、运行期日志
  Shortcuts.cs           快捷方式扫描/解析、shell 大图标提取 + 透明边裁剪
  RunningApps.cs         顶层窗口枚举/归组、激活、抓图
  Taskbar.cs             任务栏隐藏/恢复 + 守护进程
  FlyAnimation.cs        最小化/还原的飞行动画层
  TipWindow.cs           悬停名称气泡（独立小窗口）
  Native.cs              全部 P/Invoke
  RunLog.cs              运行期日志
  publish/               双击运行的成品（需要 .NET 8 Desktop Runtime）
  shots/                 验收截图与验证脚本
```
