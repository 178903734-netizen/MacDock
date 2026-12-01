# MacDock 窗口动画问题交接说明

> **状态更新（2026-11-27 晚，此文档以下内容为历史记录）**
>
> 第三节的三个卡点已解决，当前代码不再使用本文描述的兜底方案：
> 1. **DComp 替身层已通**：`WS_EX_NOREDIRECTIONBITMAP` + `CreateSwapChainForComposition` 能正常出画面，
>    `--dcomp-test` 实测 160 帧/2600ms≈61fps、readback 有内容。不再走"96 条切片"。
> 2. **最大化动画：最终交回系统**。试过 `WH_MOUSE_LL` + `WM_NCHITTEST==HTMAXBUTTON` 拦截自绘缩放，
>    观感始终不如系统 DWM 动画（内容重排/阴影/Z 序都要自己补），现已移除拦截，只保留最小化与从图标还原的替身动画。
>    系统过渡只在替身动画期间临时关闭、收尾立刻恢复。
> 3. **"两次动画""落点不对""黑一下"** 三个现象已定位并修复：
>    - 两次动画：`EVENT_SYSTEM_MINIMIZESTART` 会连发两次，且系统 DWM 过渡也在播；
>      改为拦最小化按钮 + 900ms 去重 + 事后路径不再补替身（只让系统播那一次）。
>    - 落点不对：起点/落点原来用 `GetWindowRect`/`rcNormalPosition`（含 8px 不可见边框），
>      改用 `DWMWA_EXTENDED_FRAME_BOUNDS`，并让"画面"与"矩形"成对缓存；
>      自检用 WPF 元素 `PointToScreen` 做独立交叉验证，与自算矩形误差 0–2px。
>    - 黑一下：原来动画结束同帧就撤替身，真窗口还没重绘；改为先 `PresentStatic` 盖住真窗口、
>      切换状态后 `DwmFlush` 等一帧，再交叉淡出收尾。
>
> 验证入口：`--dcomp-test`、`--test-minimize`、`--test-maximize`（日志见 `fly.log`）。
> 以下第一、二节描述的目标与环境仍然有效，第三、五节保留作"已排除路线"的记录。

写给接手的技术同学：这里有**完整代码 + 实测数据 + 已排除的路线**，请先读第三节“已试路线与实测结果”，不要重复我们已经验证失败的路。

---

## 一、目标

在 Windows 上复刻 macOS Dock 的窗口动画，要求：

1. **最小化**：窗口画面被 Dock 图标“吸进去”（Genie 漏斗形变），丝滑、无台阶、不黑闪
2. **还原**：从 Dock 图标“长回”窗口
3. **最大化**：也要有动画（目前完全没做）
4. 用户环境 4K@60Hz，要求不卡白、不闪

---

## 二、环境事实（实测，不是推测）

| 项 | 值 |
|---|---|
| 框架 | .NET 8 + WPF（`net8.0-windows`），C# |
| 系统 | Windows 11 |
| 屏幕 | 3840×2160 @ **60Hz**（`Win32_VideoController.MaxRefreshRate=60`） |
| DPI | **175%**（`dpiScale=1.75`，DIP 工作区 2194×1194） |
| 显卡 | NVIDIA GTX 770（Kepler，2013） |
| 第三方包 | 已允许使用，**Vortice 3.8.3 已装**（Direct3D11 / DXGI / DirectComposition / D3DCompiler） |
| Dock 主窗口 | `WindowStyle=None` + `AllowsTransparency=True` + `Background=Transparent` → **分层窗口，WPF 强制软件渲染** |

⚠️ 最后一条是所有性能问题的根源：主窗口是分层窗口，同一进程里的其他 WPF 窗口（替身层）也走软件渲染。

---

## 三、已试路线与实测结果（**请勿重复**）

### 路线 A：96 条横向 Image 切片 + RenderTransform（当前在用）

**做法**：把窗口快照按行切成 N 条 `CroppedBitmap`，每条一个 `Image`，每帧用 `ScaleTransform`+`TranslateTransform` 让各条独立缩放/位移；接缝高度用相邻 y 坐标之差保证无缝。

- 代码：`FlyLayer.cs`
- 实测：420ms 动画跑 22 帧 ≈ **52fps**
- 效果：漏斗形吸入明显，"吸"的感觉对了
- **问题：左右边缘是阶梯（锯齿）**，因为相邻切片的宽度是离散跳变的
- 已试优化：24→56→96 条（越多台阶越细），56→96 时帧率从 62fps 降到 52fps，台阶仍可见

### 路线 B：Viewport3D + MeshGeometry3D 连续网格（**失败**）

**做法**：64 行 × 2 列三角形网格，顶点位置每帧更新，UV 由光栅化线性插值 → 边缘天然连续无台阶。

- 代码：`FlyLayer3D.cs`
- 实测：**420ms 只跑 3 帧（约 7fps）**
- 原因：WPF 3D 在分层窗口下走软件光栅化，64 行带纹理采样无法接受
- 结论：**此路不通**，除非主窗口不再是分层窗口

### 路线 C：D3D11 + DirectComposition 常驻替身层（**管线通，窗口不出内容**）

**做法**：`WS_EX_NOREDIRECTIONBITMAP` 隐藏窗口 + `CreateSwapChainForComposition`（`AlphaMode.Premultiplied`）+ DComp visual 绑定 + 纹理上传 + 每帧 Present。

- 代码：`DCompFlyLayer.cs`，自检入口 `MacDockPrototype.exe --dcomp-test`（App.xaml.cs 的 `RunDCompSelfTest`）
- **已跑通的部分**（有日志）：
  - D3D11 设备创建 ✓
  - `CreateSwapChainForComposition` ✓
  - `DCompositionCreateDevice` + `CreateTargetForHwnd` + `CreateVisual` + `SetContent` + `SetRoot` + `Commit` ✓
  - 纹理上传 ✓（踩过坑：`CreateTexture2D` 用 `Immutable` 时必须显式传 `rowPitch`/`slicePitch`，否则 `E_INVALIDARG`）
  - 每帧 `Present` ✓（2.6s 跑 86 帧）
  - backbuffer 回读 ✓（`ReadBackStats`，用来证明"确实画了内容"，因为 GDI 截图抓不到 DComp 内容）
- **卡点**：
  1. 用系统窗口类 `STATIC`：管线全通、动画跑完、进程正常退出，但**窗口内容完全不可见**（全屏 GDI 截图和肉眼都看不到）
  2. 换成自定义窗口类（`RegisterClassExW` + `WM_PAINT`/`WM_ERASEBKGND` 返回 0）：**Dispatcher 消息循环直接不工作** —— `CompositionTarget.Rendering` 和 `DispatcherTimer` 都不触发，进程 `Responding=True` 但什么也不做
  3. 怀疑过窗口类名跨进程冲突（类名是会话级全局的），加进程 ID 后缀后仍不工作
- 结论：**这条是最有希望的路，但没打通**。三次同方向修正无进展后停手。

---

## 四、当前可运行方案的完整链路（供参考）

```
最小化：
  SetWinEventHook(EVENT_SYSTEM_MINIMIZESTART) 回调
  → WinEventHook 是【事后通知】，此时窗口已被系统最小化，GetWindowRect 变成 -32000
  → 起点优先用 GetWindowPlacement().rcNormalPosition（还原位置）
  → 画面：优先用"窗口还看得见时缓存的前台窗口快照"，其次 PrintWindow，最后应用图标
  → FlyLayer.Play(shot, fromPx, toPx, dpi, 420ms, 1.0 → 0.15)

还原（点 Dock 图标）：
  → 从图标矩形飞到窗口还原矩形（380ms，0.2 → 1.0）
  → 动画结束瞬间：DwmSetWindowAttribute(DWMWA_TRANSITIONS_FORCEDISABLED=1) → SW_RESTORE → 恢复属性
```

**踩过的坑（已修，别再踩）**：
1. `WinEventHook` 回调时窗口已最小化 → `PrintWindow` 只给黑图 → 必须用可见时缓存快照（`RunningApps.RefreshForegroundSnapshot`）
2. 切片数不能大于图像高度：48px 的图标兜底 + 96 条切片 → `CroppedBitmap` 越界 → 异常冒泡 → **整个 Dock 进程退出**（表现：Dock 消失 + Windows 任务栏自己回来）。已修：`activeRows = min(Rows, shot.PixelHeight)` + 边界 clamp + 两层 try/catch
3. 替身层窗口要**常驻 + 预热 Show 一次**，否则首次 Show 的 WPF 窗口初始化会让动画第一帧卡一下
4. 切片各自按比例缩放会裂开（条与条之间露出桌面）→ 必须用相邻 y 坐标差做高度

---

## 五、需要帮助解决的具体问题

### 问题 1（最关键）：如何在分层窗口应用里做到"连续网格 + 60fps"

WPF 内两条路都试过了：切片 52fps 有台阶，3D 网格 7fps。请评估：

- **DComp 路线**：`WS_EX_NOREDIRECTIONBITMAP` 窗口 + `CreateSwapChainForComposition` 的最小可运行样板（见 `DCompFlyLayer.cs`，`--dcomp-test` 可复现）。**为什么窗口内容不显示？** 已知已设置：`WS_EX_NOREDIRECTIONBITMAP | TOPMOST | TRANSPARENT | NOACTIVATE | TOOLWINDOW`、`WS_POPUP`、swapchain `Premultiplied`、`FlipSequential`、`BufferCount=2`、`Scaling.Stretch`、DComp `Commit` 过、每帧 `Present(1, None)`（未检查返回值）
- **换自定义窗口类后消息循环不工作**，是否与 `RegisterClassExW` 的 `lpfnWndProc`（`Marshal.GetFunctionPointerForDelegate`）、`DefWindowProcW` 的 P/Invoke 声明（函数名带 `W` 但未设 `EntryPoint`）有关？
- 或者：**是否存在第三条路**——例如非分层窗口 + `DwmSetWindowAttribute` 圆角、`D3DImage`（WPF 与 D3D9Ex 互操作）、或 WinUI3 的 `Compositor`？

### 问题 2：最大化动画

macOS 绿按钮是**窗口框架插值 + 内容实时重排**，第三方进程无法做到内容重排。已知只能"替身放大 + 淡出 + 真窗口出现"。请评估：

- 用 `WH_MOUSE_LL` + `WM_NCHITTEST` 命中 `HTMAXBUTTON (9)` 拦截点击，是否可靠？已知坑：回调必须极快返回、跨 DPI 坐标换算、UIPI 拦截管理员窗口、自绘标题栏不响应 `WM_NCHITTEST`
- 或者退而求其次：监听 `EVENT_SYSTEM_MINIMIZESTART/END` 之外的状态变化（如 `EVENT_OBJECT_LOCATIONCHANGE` + `WINDOWPLACEMENT.showCmd == SW_SHOWMAXIMIZED`）做"事后动画"，可接受吗？

### 问题 3：60Hz 屏上的 dtMax 尖峰

Dock 主窗口（波浪放大动画）实测 `fps=58~65`、`costMs=0.0`（我们自己的逻辑不耗时），但 `dtMaxMs=45~60`。做过对照实验：把图标从 24 个减到 12 个、条宽从 1661px 减到 1236px（**面积 -26%**），`dtMax` 反而从 45.9ms 升到 51.7ms —— **证明瓶颈与绘制面积无关**。

猜测是 `UpdateLayeredWindow` 提交路径的固定开销，但未验证。请评估是否有办法验证/改善（例如换 DComp 是否真能解决）。

---

## 六、代码结构

| 文件 | 作用 |
|---|---|
| `FlyLayer.cs` | **当前在用的最小化/还原动画**（96 条切片 Genie） |
| `FlyLayer3D.cs` | 3D 连续网格实验版（7fps，未启用，`DockWindow` 里改回 `FlyLayer3D.Play` 可复现） |
| `DCompFlyLayer.cs` | DComp 替身层（管线通、窗口不出内容），`--dcomp-test` 自检 |
| `App.xaml.cs` | `--dcomp-test` / `--guard` 入口 |
| `DockWindow.xaml.cs` | Dock 主窗口：波浪放大、点击、右键退出、最小化钩子 `InstallMinimizeHook`/`OnWinEvent`/`AnimateMinimize`/`AnimateRestore`/`IconScreenRectPx` |
| `RunningApps.cs` | 窗口枚举、激活、`Capture`（PrintWindow）、`RefreshForegroundSnapshot`/`GetSnapshot`（快照缓存） |
| `Taskbar.cs` | Windows 任务栏隐藏/恢复 + 守护进程 |
| `Native.cs` | 全部 P/Invoke |
| `Shortcuts.cs` | .lnk 扫描/解析、shell 图标提取 |

编译运行：

```bash
cd D:\MacDock\prototype
dotnet publish -c Release -r win-x64 --self-contained false -o publish
publish\MacDockPrototype.exe            # 正常启动 Dock（会隐藏 Windows 任务栏，退出会恢复）
publish\MacDockPrototype.exe --dcomp-test   # DComp 自检，日志在 %LOCALAPPDATA%\MacDockPrototype\fly.log
```

诊断日志：
- `%LOCALAPPDATA%\MacDockPrototype\run.log`：DPI、窗口像素矩形、每个图标坐标
- `fly.log`：最小化钩子、飞行动画参数、DComp 自检、错误
- `fps.log`：`fps= / costMs= / dtMaxMs=` 每秒一行
- `crash.txt`：未处理异常堆栈
