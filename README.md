# MacDock 原型 v0.6（.NET 8 + WPF + D3D11/DirectComposition）

屏幕底部一条贴屏幕底边的半透明圆角图标栏：鼠标悬停时图标按距离波浪放大并显示名称气泡，
点击图标激活已运行的应用（不新开实例），接管 Windows 任务栏（默认隐藏，右键可还原），
窗口最小化时画面被"吸进"Dock 图标（Genie 形变，GPU 合成）。

## 怎么跑 / 怎么退

- 双击 `publish\MacDockPrototype.exe`（需要 .NET 8 Desktop Runtime）。
- Dock 贴屏幕底边居中；启动时任务栏截图替身下滑、Dock 浮入。
- 退出：右键 Dock →「退出 Dock」。退出、崩溃、被强杀都会把任务栏和工作区恢复：
  - 正常退出 `OnClosed` 恢复；
  - 未处理异常时恢复；
  - `--guard <pid>` 守护进程在 Dock 进程消失后恢复（哪怕被任务管理器强杀）。
- 右键菜单里「显示任务栏 / 隐藏任务栏」可随时还原系统任务栏。

## 当前功能

- **遮挡处理（v0.6 新增）**：
  - 注册底部 AppBar，把 Dock 条占的高度从工作区扣掉 → 最大化窗口底边正好落在 Dock 条上方，
    不再被盖住 45px（实测工作区 2090→2044，最大化窗口可见底边 2044 = Dock 条顶边）；
  - AppBar 用独立 1x1 宿主窗口注册，且启动时在 Dock 还在屏幕外就先注册：否则 shell 会在注册后
    ~50ms 把 Dock 窗口移到工作区底边（实测 1992→1876），表现为启动/退出时 Dock 闪一下/跳一下；
  - 真全屏应用（视频/游戏，覆盖整个显示器且无标题栏）时 Dock 自动滑出屏幕，
    鼠标移到屏幕底部唤出，退出全屏自动回来。
- **视觉**：48 DIP 图标、10 DIP 间距、18 DIP 圆角条、顶部细高光描边；图标放大时向上溢出条外（macOS 行为）；
  悬停名称气泡是独立小窗口；运行中的应用图标下方有小白点；新应用出现/应用请求注意时图标弹跳（2/3 下）。
- **动画**：波浪放大用连续鱼眼模型（余弦钟形），光标正下方不动、两侧对称推开，底座跟着向外撑开；
  所有变换只走 `RenderTransform`，不触发布局重排。
- **应用模型**：枚举顶层窗口按 exe 归组，桌面/开始菜单快捷方式作为固定项并合并运行中应用；
  点击图标：有窗口 → 激活（最小化则先还原，多窗口优先捞最小化的那个）；没有 → 启动。
- **最小化 / 还原**：D3D11 + DirectComposition 替身层（GPU 合成）播放 Genie：
  - 拦标准最小化按钮（`HTMINBUTTON`）；
  - 认领式覆盖自绘标题栏（Electron/Qt/自绘 WPF）：点标题栏右侧按钮区就抓图 + 预盖替身，0x16 来了即认领；
  - 还原从图标"长回来"，画面 + 落点用最小化时缓存的那一对（`DWMWA_EXTENDED_FRAME_BOUNDS`）；
  - 事件路径（Win+D/程序自己最小化）**不补替身**，只让系统动画播一次（宁可没有 genie，也不要两次动画叠位置错）。
- **位置自愈（v0.6 新增）**：AppBar 注册、工作区变化后 shell 会移动 Dock 窗口（实测 Top 1992→1876，
  表现为"Dock 跑到上面"）；注册后立即 + 350ms 延迟修正，每个 1.5s 刷新周期再兜底检查一次。
- **守护**：Dock 退出/崩溃/强杀后恢复任务栏，并按任务栏实际高度恢复工作区（AppBar 残留不会把桌面永久缩小）。

## 实测记录（本机 4K@175%，2026-11-30）

| 项目 | 结果 |
| --- | --- |
| 启动 | 单实例；Dock 窗口 Top=1992px（贴屏幕底），工作区 3840×2044 |
| 最大化窗口 | 可见底边 2044 = Dock 条顶边，不再被盖 |
| 全屏应用 | Dock 滑出 top=2160；退出全屏回到 1992 |
| 悬停波浪 | 22 图标慢速悬停 52–59 fps（快速扫动 60 fps），每秒 2–5 次 >25ms 卡顿 |
| 最小化（认领路径） | `claim candidate` 34 次、`claimed play` 33 次（命中率 97%） |
| 位置自愈 | AppBar 注册后 1 次修正（1072→1138），25 秒保持 1992 |
| 退出 | 任务栏恢复、工作区恢复 3840×2090 |

## 已知限制

- 主窗口是 `WindowStyle=None + AllowsTransparency=True` 的分层窗口，WPF 对这类窗口走软件渲染；
  22 图标时悬停 52–59fps（不是稳定 60），明显卡顿 2–5 次/秒。
- 事件路径（Win+D、程序自己最小化、部分自绘标题栏）没有 Genie，只有系统那一次动画。
- 快照缺失/过期时还原退化成"占位块 + 正确落点"的简版动画（约四成还原走这条路，
  TTL 已放宽到 30 分钟、上限 24 条）。
- 没有拖拽排序、右键窗口列表、Dock 缩略图、自动隐藏选项；不接管多显示器/虚拟桌面。
- UWP 应用的窗口按宿主 exe 归组。

## 文件

```
prototype/
  MacDockPrototype.csproj / app.manifest (PerMonitorV2)
  App.xaml(.cs)          单实例、--guard 守护、异常兜底
  DockWindow.xaml(.cs)   条布局、波浪放大、点击、最小化钩子、AppBar、全屏让位、位置自愈
  DCompFlyLayer.cs       D3D11 + DirectComposition 替身动画（主用）
  FlyLayer.cs            切片版兜底（DComp 不可用时）
  RunningApps.cs         顶层窗口枚举/归组、激活、抓图、快照
  Shortcuts.cs           快捷方式扫描/解析、shell 大图标提取
  Taskbar.cs             任务栏隐藏/恢复 + 守护进程
  TaskbarGhostWindow.cs  任务栏截图替身（启动/退出滑动）
  TipWindow.cs           悬停名称气泡（独立小窗口）
  Native.cs              全部 P/Invoke（含 AppBar）
  RunLog.cs              运行期日志
  publish/               双击运行的成品（需要 .NET 8 Desktop Runtime）
```

诊断日志：`%LOCALAPPDATA%\MacDockPrototype\` 下 `run.log`（DPI/窗口矩形/图标坐标）、
`fly.log`（最小化钩子、动画、AppBar、位置修正）、`fps.log`（渲染帧率/卡顿）、`crash.txt`。
