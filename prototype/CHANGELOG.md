# Changelog

## 2026-12-26（发布 v1.0.15）

- 本版内容：12-21d（桌面收纳新建 14 种文件/文件夹、顶栏笔记本电量）、12-22（Dock 右键退出整树杀，能退掉托盘/后台进程）、
  12-23（单独打开窗口位置落盘 `solo-rects.json`，窗口重建不再被 tile 矩形带偏）、12-24（复制文件/路径文本在 Dock 右端出现临时图标，
  可固定到 Dock；台前调度关掉舞台窗口后不再被系统顶替切组）、12-25（临时图标 10 秒自动消失、不进启动台、启动台右键可「移出启动台」）。
- 安装包 11,735,156 字节（11.19 MiB），SHA-256 `0b60cd002696f27878a66313b2f253a7aeaf7913e7aa5b11cfdcfc8f812ca9d7`。
- 发布验证：`publish-update.ps1 -NextPatch` 退出码 0；线上 update.json 无 BOM、version 1.0.15，下载 exe 实算 sha256 与清单一致；
  官网首页 / join 页 / site.js 的版本号、体积、hash、下载链接已同步并实测（旧文件备份为 `*.bak-20261226`）。
- GitHub：新建 Release v1.0.15（附安装包）；补齐英文 README（`README.en.md`）；LICENSE 恢复为标准 MIT 全文
  （原先附在尾部的第三方声明 README 里已有，GitHub 许可证识别从 Other 恢复为 MIT）；仅本地使用的开发探针/实验脚本
  （MSIX 实验、旧 NSIS 脚本、视频工具等）移出仓库并加入 `.gitignore`。

## 2026-12-25（临时图标 10 秒自动消失 / 不进启动台 / 启动台右键移出）

- 剪贴板/拖入的临时图标最多显示 10 秒自动收起（`DockWindow.xaml.cs`：`TempFileLifetimeMs` + `DispatcherTimer`，每来一批重新计时；到期 `ClearTempFiles` 只删 `IsTempFile`，固定项与已「固定到 Dock」的项不动）。
- 启动台不再收录临时图标：`CollectLaunchpadApps` 的 Dock 条目段过滤 `IsTempFile`。
- 启动台图标右键新增「移出启动台」（`LaunchpadWindow.cs` 给每个格子挂 `ContextMenu`），点了写进 `settings.json` 的 `LaunchpadHidden`（新增字段，按 exe 路径、AUMID 无 exe 时按路径记录，去重归一化在 `AppSettings.Clamp`）；`CollectLaunchpadApps` 过滤隐藏名单并让 Dock 侧缓存作废，重开启动台/重启程序仍保持隐藏。
- 验证：`dotnet build prototype/MacDockPrototype.csproj -c Release` 0 错误；按项目流程打包并静默升级本机安装版，启动器经 `--quit` 正常重启。真机复制文件夹：`clipboard: temp +1` 后 10.02 秒出现 `clipboard: cleared 1 temp` / `temp expired`；启动台预热在临时图标存在时收集（apps=143 未含临时项），搜索临时文件夹名无结果；把隐藏键写入 `settings.json` 重启后启动台 apps 142、搜索测试快捷方式无结果，删除隐藏键重启后恢复显示；隔离自检直接驱动编译产物 `LaunchpadWindow`：格子 `ContextMenu` 的菜单项为「移出启动台」，触发 Click 后回调收到正确名称/exe/路径且 `_all`、`_filtered` 立即减 1。
- 未验证：真机上用右键手势点开该菜单（当时受控电脑控制被用户接手停止；菜单项与点击逻辑已用真实 `LaunchpadWindow` 隔离程序验证，菜单本身是 WPF 标准 ContextMenu）。

## 2026-12-24（台前调度：关掉舞台程序后不再自动弹出另一个程序）

- 现象：台前调度下关掉舞台上的程序，系统随即把另一个程序顶上舞台；多窗组关掉其中一扇时别的组还会整组替换进来。用户没点任何东西。
- 根因：Windows 在窗口关闭后会把前台自动交给下一个窗口；`OnForeground` 只要看到卡片列里的窗口成了前台就切组上台，于是系统自动顶替被当成了用户主动切换。Tick 本身只删死窗口、并不切组。
- 做法：复用已有的「最小化后不自动切组」机制（`_noAutoSwitchUntil`，`prototype/StageManager.cs`）：`OnForeground` 记住上一扇前台，若它刚被关掉（窗口已销毁），这次变化按系统顶替忽略、不切组，并把抑制续到 2 秒；Tick 发现舞台窗口关闭时同样续上抑制兜底（顶替可能晚到、且上一扇此时已被移出跟踪表）。舞台空出来就留空、露出桌面；多窗组少一扇由 Tick 重排铺满剩下的窗口。点 Dock 图标、侧边卡片等手动切换走各自入口、不吃这条抑制（抑制只拦 `OnForeground` 这条自动链）。
- 验证：`dotnet build prototype/MacDockPrototype.csproj -c Release` 0 错误（既有 4 个警告不变）；`tests/Test-DesktopStack.ps1` 整套通过（含台前调度智能模式、悬浮工具窗、并排分栏等既有用例）。
- 未验证：真机关窗全流程（单窗组关掉留空桌面、多窗组关一扇不切组、关窗后立即手动 Alt+Tab 是否被抑制窗口挡一次）——本机正式实例在运行且带单实例锁，未启动第二个实例；装新版后实测一遍即可。

## 2026-12-24（新功能：复制文件/路径，Dock 右端出现临时图标）

- 做法：新增剪贴板监听（AddClipboardFormatListener + WM_CLIPBOARDUPDATE，防抖 150ms 后读一次，序列号跳过旧内容，读到正忙重试两次）。认两种来源：资源管理器复制的文件/文件夹（FileDrop）、整段（或逐行）就是路径的文本（`prototype/ClipboardPaths.cs`：去引号、file:// 解码、环境变量展开，只认盘符/UNC 绝对路径；后台查存在才显示，图标走现有共享缓存）。临时图标排在废纸篓左侧、不写 dock.json，下一批替换上一批，同路径已在 Dock 只弹跳不重复添加；点击用默认程序打开文件本身（安装包点了才走安装，复制瞬间不执行任何文件），文件已被删时点击弹横幅并收起临时项；右键可打开所在文件夹、固定到 Dock（dock.json 新增 Kind="file"，重启按文件项重建）、关闭，拖出条外同为关闭。拖任意文件/文件夹进 Dock 同样成为临时项（.lnk/.exe 保持原固定行为）。设置中心「系统」新增「复制文件时显示临时图标」开关（默认开），关掉即停监听并收起临时图标（已固定的文件项不受影响）。
- 验证：`dotnet build prototype/MacDockPrototype.csproj -c Release` 0 错误（既有 4 个警告不变）；`tests/Test-ClipboardPaths.ps1` 18 项断言全过（引号/file:///%USERPROFILE%/UNC 通过，句子/网址/相对路径/普通文本拒绝，多行去重与上限 6）。
- 未验证：真机 GUI 全流程（复制安装包点击安装、右键固定后重启仍在、关开关、拖入任意文件、删除文件后点击报错）——验证时本机已有正式实例在运行且 Dock 带单实例锁，未强行启动第二个实例；装新版后实测一遍即可。

## 2026-12-23（修：单独打开的窗口被应用组并排位置带偏）

- 现象：微信单独拉在中间、方方正正，却经常被摆回它在应用组里那一栏的位置。
- 根因：窗口「单独时的位置」`SoloPx` 只存在内存的 `Win` 对象上。窗口被丢弃重建（关主窗口进托盘被 Tick 撤跟踪、抓图失败、关开台前调度、MacDock 重启）时，新 `Win` 拿「发现那一刻的当前矩形」当单独位置——正处在组里并排时那就是 tile 矩形，于是被固化；手动拖动也只在切换/最小化那一瞬间被抄一次，中间关掉窗口就丢。
- 做法：新增 `prototype/SoloRects.cs`，按 exe 把单独矩形落盘到 `solo-rects.json`；`Win` 创建的种子与 `OrigPx` 改为存档优先（`SeedSoloPx`）；切换、最小化、Tick 巡检（每 ~1 秒发现用户手动拖过的未 tile 单独窗口）统一走 `RecordSolo` 记账并连同 `OrigPx` 一起更新，静默 1.5 秒后节流落盘，关台前调度时强制落盘；并排入口的种子也先查存档。
- 验证：`dotnet build prototype/MacDockPrototype.csproj -c Release` 0 错误（既有 4 个警告不变）；`tests/Test-DesktopStack.ps1` 整套通过（退出码 0），含新增两条断言「recreated window seeds solo geometry from archive, not current tile」「recreated window solos back to saved geometry」。
- 未验证：真机上「微信在组里待过、关进托盘、再单独打开」的全过程，需装新版后实测。

## 2026-12-22（Dock 点退出应用也能退掉后台/托盘进程）

- 根因：`QuitApp` 只对 `entry.Windows`（可见窗口）发 `WM_CLOSE`，而运行态也只数可见窗口；托盘应用主窗隐藏后菜单显示「打开」、动态图标被撤，根本点不到退出。点得到时，3 秒强杀只按 exe 名 + 完整路径重扫，启动器与真实进程不一致、或子进程续命都会漏。
- 做法：`prototype/DockWindow.xaml.cs` 退出先快照可见 + 隐藏窗口与同路径进程 PID（python 脚本类只认脚本身份/窗口 PID，防误杀别的脚本），3 秒后核对路径防 PID 复用再整树强杀，并按名 + 路径重扫兜底；右键菜单按进程存活显示「退出应用」；动态条目进程还活着时保留图标（切桌面立即撤的行为不变）。`prototype/QuitHelper.cs` 提权脚本改 `taskkill /T /F` 整树杀。
- 验证：`dotnet build prototype/MacDockPrototype.csproj -c Release` 0 错误（既有 4 个警告不变）。
- 未验证：真机托盘应用（微信/QQ 类）从 Dock 右键退出的全过程，需装新版后实测。

## 2026-12-21d（桌面收纳新建文件/文件夹 + 顶栏笔记本电量）

### 做法
- `prototype/DesktopCreate.cs`（新）：桌面文件收纳新增「新建」。类型共 14 种：文件夹、文本文档 .txt、Markdown .md、Word .docx、Excel .xlsx、PowerPoint .pptx、PDF .pdf、图片 .png、HTML .html、JSON .json、CSV .csv、RTF .rtf、XML .xml、ZIP .zip。
  Office 三件套写的是最小合法 OOXML 空包（docx 918B / xlsx 1563B / pptx 4268B），不是 0 字节文件；PDF 带正确 xref 的一页空白 PDF，PNG 是 1×1 透明图。
- 入口三处：收纳窗口标题行「全部文件」旁的「＋新建」下拉（文件夹 + 新建文件子菜单）、文件网格空白处右键、快捷键 Ctrl+N（新建文本文档）/ Ctrl+Shift+N（新建文件夹）。
  命名走独立小弹窗（输名称即可、不用带扩展名），重名自动加「(2)…」、建成后在网格里自动选中；创建位置 = 当前文件夹（桌面根或导航进去的文件夹）。
- `prototype/BatteryInfo.cs`（新）：kernel32 `GetSystemPowerStatus` 读电量。无电池判定 = BatteryFlag 带 128 且百分比 255（台式机特征）。
- `prototype/MenuBarPreview.cs`：顶栏声音后面新增电池项（电池壳填充 + 百分比；充电绿色、≤20% 红色，悬停提示充电状态与预计剩余分钟，点击打开系统电源设置）。
  `ApplyBarVisibility` 里 `battery` 键与「有电池」取与，所以台式机无论开关都自动不显示；15 秒刷新一次，跟随顶栏深浅配色。
- `prototype/AppSettings.cs`/`SettingsWindow.xaml(.cs)`：顶栏设置新增「电池电量」开关（键 `battery`），老配置默认显示在笔记本上、设置里可关；「极简菜单栏」不藏它（默认就是开着的，藏了笔记本开机看不到电量）。

### 验证
- `dotnet build prototype/MacDockPrototype.csproj -c Release` 0 错误（4 个既有警告不变）。
- 反射探针驱动真实 `DesktopStackWindow`/`MenuBarWindow`（`.probe-newitem-verify/`）：13 种文件样本逐个生成并结构校验通过（zip 完整性、OOXML 全部 XML 部件可解析、PDF xref 偏移、PNG IHDR CRC、JSON/XML 合法）；
  本机是台式机（`BatteryInfo` 实测 HasBattery=False），顶栏电池项实测 Collapsed；真实新建「验证新建.txt」落到桌面后网格自动更新 166→167 项并自动选中，探针结束已清理该文件。
- 未验证：真笔记本上的电量显示（本机无电池，只有 API 与显隐逻辑实测），新建的 docx/xlsx/pptx 在真 Word/WPS 里打开的效果（本机无 Office/LibreOffice，仅做到结构合法校验）。
- 修复（真机点测发现）：「新建文件」点不动——菜单做成了子菜单，但应用共用的 MenuItem 模板（`DockWindow.CreateMenu`）没有子菜单 Popup，子项永远不展开。改为平铺菜单（全部类型一级排列，分隔线复用 `DockWindow.MenuSeparator()`，该方法改 internal）；复测走真实点击链（按钮→菜单→选项→弹窗→创建），文件夹与 txt 均创建成功。

## 2026-12-21c（发布 v1.0.14）

- 本版内容：12-19（Javis 系统控制通道 `MacDock.System.v1`）、12-20（顶栏快捷图标可自定义）、
  12-21（修卸载误删：安装位置占用时改装子目录、卸载只删安装清单里的文件）、
  12-21b（修卸载后不还原：新增 `--quit` 显式退出通道，正常走完任务栏/桌面图标/被调度台挪走窗口的还原）。
- 安装包 11,681,396 字节（11.14 MiB），SHA-256 `3ee42716db50e3c111d279f8071d0a545ba2e8702d64d02220f1bfb72a43977e`。

## 2026-12-21b（修卸载后不还原：退出请求发错窗口，`--quit` 显式退出通道）

现场反馈 1.0.13 卸载后：Windows 任务栏没回来、桌面图标没恢复、被台前调度挪走的窗口留在原地。

### 根因
卸载器的 `CloseRunning` 调 `Process.CloseMainWindow()`（按 `MainWindowHandle` 发 WM_CLOSE）。Dock 有多个顶层
窗口（Dock 本体 / 灵动岛 / 顶栏 / 覆盖层），实测 `MainWindowHandle` 拿到的不是主窗口（986826 关掉后进程还在，
真正的主窗口是标题 `MacDock Prototype` 的 WPF 窗口，发 WM_CLOSE 才走正常退场）。关不掉 → 等满 25 秒被强杀 →
`DockWindow.OnClosed` 里的 `_stage?.Dispose()`（把挪走的窗口放回原位）和 `OnExit` 的 `Taskbar.EnsureVisible`、
`DesktopIcons.RestoreIfHiddenByUs` 都没机会跑。

### 做法
- `prototype/Program.cs`：新增显式退出通道 `--quit` —— 打开命名事件
  `Local\MacDockPrototype.QuitRequest` 并 Set；`App.xaml.cs` 启动后 `RegisterWaitForSingleObject` 监听，
  收到就 `Dispatcher` 上 `RequestExit()`（和托盘「退出 MacDock」同一条退场序列）。
- `prototype/installer/MacDockUninstall/Program.cs`：`CloseRunning` 先跑 `MacDockPrototype.exe --quit`（新版本）；
  还不走的老版本按窗口标题 `MacDock Prototype` 找主窗口发 WM_CLOSE；再兜底 `CloseMainWindow()`。
- `prototype/installer/MacDockSetup/Installer.cs`：安装器 `CloseRunning` 同样改成 `--quit` → 标题找窗口 → 兜底。
- 卸载器还把兜底恢复（任务栏可见性、桌面图标标记）和「自删排在提示框之后」都保留。

### 验证
- 真机：装新包到 `D:\MacDock\.probe-final\app` → 启动 Dock（台前调度接管 4 组窗口、2 个进舞台）→
  卸载器 `/quiet` **4.7 秒**退出码 0（改前 26.8 秒：25 秒等待 + 强杀）。
- 卸载后：两个进程都没了、`Shell_TrayWnd` 可见 True、桌面图标可见 True、安装目录已删；
  日志出现 `appbar: removal requested` → `stackbar: removal requested` → `banner: restored=87` →
  `guard restore`（正常退场链路）。
- 窗口位置前后对比：试前 3 个窗口（卸载器页、MiniMax Edge、FlClash）收回原位（误差 ≤7px），
  台前调度被收起的窗口已不在堆叠列（x=2229）；Mini-Code 窗口因测试期间被用户动过，位置不复原属正常。
- `dotnet build MacDockPrototype.csproj -c Release` 0 错误；`build-installer.ps1` 产出
  `dist\MacDock-Setup-1.0.0+20261221-0848.exe`；探针目录与本地 8791 模拟更新服务已清理。

## 2026-12-21（修卸载误删：安装位置占用时改装子目录，卸载只删安装清单里的文件）

现场反馈「卸载把同级东西都删了」：卸载器原来把安装目录里所有文件、所有子目录直接删空（`Program.cs` 的
`GetFiles(dir)` + `Directory.Delete(sub, true)` + `cmd rmdir /s /q`），安装器又允许把程序装进用户已有内容的文件夹。

### 做法
- `prototype/installer/MacDockSetup/Installer.cs`：新增 `ResolveInstallDir()`，`Run()` 改为返回最终安装目录：
  目标目录不存在 / 空的 / 里面已有 `MacDockPrototype.exe`（升级、重装）→ 就用它；
  里面有别的东西（或盘符根目录）→ 改装到 `<目标目录>\MacDockDesktop`（被占就 `-2`…`-9`），日志写明改到的子目录。
  `Run()` 解压后写安装清单 `installed-files.txt`（相对路径，含上次清单里仍在的条目）；快捷方式、注册表
  `InstallLocation`、卸载项一律用最终目录。
- `prototype/installer/MacDockSetup/SetupForm.cs`：界面版「安装后启动」、`--silent --launch`、失败回退都改用最终目录；
  界面把改过的实际安装位置写回目录输入框。
- `prototype/installer/MacDockUninstall/Program.cs`：卸载不再清空整个目录 ——
  目录里找不到 `MacDockPrototype.exe` 直接中止（不再沿当前文件夹删）；只删安装清单 `installed-files.txt` 里列的
  （并校验路径在安装目录内），没有清单的旧安装只删 `MacDock*` 开头的文件；清单涉及的子目录空了才删；
  目录里还有别人的东西就保留并提示；退出后 cmd 只 `del` 自己 + `rmdir`（不带 `/s`，只删空目录）。
- 验证：`dotnet build` 两个工程 0 错误；用 `build-installer.ps1` 打出的包真机走完整流程：
  `--silent --dir` 指向放着别人文件的文件夹 → 自动装到其 `MacDockDesktop` 子目录、清单 20 项、别人的文件未动；
  再跑卸载器 `/quiet` → MacDock 文件与卸载器自己都删掉、空的 `MacDockDesktop` 删掉，别人的 `someone-else.txt` / `notes\important.txt` 完好；
  只放卸载器 + 用户文件的非安装目录跑卸载器 → 一个文件都不删；空目录自删连测 3 次均成功（0.8~1.2 秒）；
  测试动过的桌面快捷方式 / 开始菜单 / 注册表卸载项 / 计划任务已按快照还原。

## 2026-12-20（顶栏那排小图标改成设置里可自定义的快捷打开图标）

### 做法
- `prototype/AppSettings.cs`：新增 `BarQuickApps`（应用路径列表，最多 8 个；`Clamp` 去空去重）+ `AddBarQuickApp/RemoveBarQuickApp`；
  顶栏键 `apps` 改叫「快捷应用图标」。
- `prototype/MenuBarPreview.cs`：`RebuildAppIcons()` 不再取真实托盘前 3 个，改为按 `BarQuickApps` 顺序画图标（点击 → `OpenBackgroundApp`，
  运行中唤到前台、没运行则启动）；有通知在闪的应用不在列表里时仍照旧补一个进这排（最多再补 4 个），
  `MenuBarAppIcon` 的弹跳/呼吸/蓝点逻辑原样保留；`OnSettingsChanged` 里列表签名变了就立刻重画；
  `AppDisplayName` 对未运行的快捷应用优先取程序描述名（如 notepad.exe → 记事本）。
- `prototype/SettingsWindow.xaml(.cs)`：「顶栏」页新增「顶栏快捷图标」区：列表（图标 + 名称 + 路径 + 移除）、「添加应用…」文件对话框
  （exe/lnk，默认从开始菜单程序目录打开，去重、上限 8 个）、空列表提示与计数。
- 验证：`dotnet build prototype/MacDockPrototype.csproj -c Release` 0 错误；隔离配置起新版（`--settings`）用 UIAutomation 真实操作设置窗口：
  添加 `C:\Windows\System32\notepad.exe` → `settings.json` 写入、设置列表显示「记事本」/1/8、顶栏布局日志出现 `app0=…:记事本`；
  点「移除」→ 列表清空、顶栏恢复；反射探针驱动真实 `MenuBarWindow`：对图标元素触发 `MouseLeftButtonUp` 后记事本进程 0→1，
  闪动应用（不在列表）仍被补到这排（带蓝点+动画），列表内应用闪动也带蓝点，闪动结束后恢复只剩快捷图标。

## 2026-12-19（新功能：Javis 系统控制通道 —— 本机命名管道开放音量/亮度/蓝牙/Wi-Fi/勿扰/通知/后台应用/媒体）

### 做法
- 新增 `prototype/SystemBridge.cs`：命名管道 `MacDock.System.v1`（`PipeOptions.CurrentUserOnly`，仅当前用户可连）的只读+控制服务端，
  UTF-8 JSON 一行一问一答：`{"action":"volume.set","value":30}` → `{"ok":true,"action":"volume.set","text":"音量已调到 30%","data":{"percent":30}}`，
  失败 `{"ok":false,"action":"...","error":"..."}`。**只认白名单动作**，不提供任意命令执行：
  `status`、`volume.get/set`、`brightness.get/set`、`bluetooth.get/set/devices/connect`、`wifi.get/set/list/connect/disconnect`、
  `dnd.get/set`、`notifications.list`、`apps.list`、`media.get/control`。
  能力全部复用现有实现：`SystemState`（音量 CoreAudio、亮度 DDC/CI、蓝牙 WinRT Radio/bthprops、Wi-Fi netsh/wlanapi、勿扰注册表）、
  `RunningApps.Enumerate`（后台应用，UI 线程调用）、`NotificationService.ReadAsync`（系统通知）、自持一份 `IslandMusic`（媒体，SMTC + 无会话时媒体键兜底）。
  每个动作 20 秒超时；请求行上限 8KB；并发上限 4 个连接；每次请求结果写 fly.log（`system-bridge: <action> -> ok/fail ...`）。
- `prototype/App.xaml.cs`：`OnStartup` 里 `ScreenRecorderBridge.Start()` 旁边启动 `SystemBridge.Start()`。不改动任何现有 UI 行为与 MiniCodeBridge。
- 验证：`dotnet build prototype/MacDockPrototype.csproj -c Release` 0 错误（4 个既有警告）。
  起新版测试实例后，经 Javis 侧 system 工具实测：`volume.get` 50% → `volume.set 30`（独立 PowerShell CoreAudio 探针读回 30，测后还原 50.12%）、
  `brightness.get/set 47%`、`bluetooth.get` true、`bluetooth.devices` 2 台（MX Master 3 已连接 / Mate 30 Pro 未连接）、
  `bluetooth.connect` 不存在的设备 → 明确报错并列出已配对设备、`wifi.get` 已连 kujia-5G、`wifi.list` 6 个网络、
  `wifi.connect` 未保存 SSID → 明确失败、`dnd.set false/true` 写注册表 `NOC_GLOBAL_SETTING_TOASTS_ENABLED` 1→0（独立 reg 读回，测后还原）、
  `notifications.list` 20 条、`apps.list` 11 个应用、`media.get` 无会话、`status` 一次读全（约 280ms）；
  停掉 MacDock 后调用返回「MacDock 没在运行」且不抛错。

## 2026-12-18b（发布 v1.0.12：修自动更新失败、新增全局退出快捷键）

### 自动更新失败修复（现场：1.0.9 → 1.0.10 更新）
- `installer/MacDockSetup/Installer.cs`
  - `CloseRunning`：先发 WM_CLOSE 等旧进程自己走完，等待窗口从 4 秒放宽到 **25 秒**（实测旧版退出序列要 15 秒上下）；
    超时后**只强杀 Dock 主进程**（有主窗口的那个），给守护进程 `--guard` 最多 12 秒自己还原任务栏后退出，不再连带杀守护进程；
    返回前再等所有进程和单实例锁释放。出错会写进 setup.log（以前 `Kill(true)` 的异常被 `catch { }` 吞了）。
  - `ExtractWithRetry`：重试从 4 次（3.75 秒）放宽到 **8 次、约 20 秒**（250/500/1000/2000/3000/4000/4000/5000ms），
    前几次失败间隙再调一次 `CloseRunning`，防止杀软/句柄释放抖动时整包失败。
  - 新增 `RecoverFromBackup`：安装失败时读 `update-state.json` 找到更新前备份，逐文件带重试还原回安装目录，并重新拉起旧版。
- `installer/MacDockSetup/SetupForm.cs`（`--silent` 失败路径）
  - 不再 `return 1` 静默消失：先回滚并拉起旧版，再弹一个置顶可见的「MacDock 自动更新失败」提示窗（30 秒自动关闭），写明原因与 setup.log 路径。

### 全局退出快捷键
- `DesktopFeatures.cs`：新增退出热键（`QuitId=0x2713`），**不受「快捷键」开关影响、始终注册**：
  默认 `Ctrl + Alt + Shift + X`（避开 Javis 的 `Ctrl+Alt+Shift+Q`），被占用时依次降级到 `Ctrl + Alt + Shift + F12` / `F11`；
  触发后走 `RequestExit()`（和托盘退出同一条退场路径，滑出并恢复 Windows 任务栏/AppBar 工作区）。
  实际生效的键写入 fly.log（`hotkey: quit registered …`、`desktop: … quit=True quitKey=…`）并显示在设置中心状态栏（`ShortcutHint`）。
- `SettingsWindow.xaml`：快捷键说明同步补上退出键。
- 验证：dotnet build 0 错误；本机装 1.0.12 后按 `Ctrl+Alt+Shift+X` → fly.log `hotkey: quit … -> RequestExit`、进程退出、`Shell_TrayWnd` 可见；
  故障注入（锁文件）实测：重试 8 次后 FAILED → 已从备份恢复旧版本 → 已重新拉起旧版本，并弹出失败提示；
  强杀路径实测：25 秒后只杀 Dock，守护进程 1 秒内还原任务栏并自行退出。
- 安装包 11,615,348 字节（11.08 MiB），SHA-256 `091f24e89a402a73294bd69f7bf0ab6543a1792f0114fde33781150ad0651e8d`。

## 2026-12-18（发布 v1.0.10：灵动岛 MiniCode 联动、桌面堆栈、台前调度智能/悬浮/分屏）

- 新增 MiniCode 灵动岛联动：键鼠交还、待办 / 授权 / 提问卡片、电脑控制常驻进度条；详情见 [docs/island.md](island.md)。
- 新增灵动岛音乐与媒体控制、专注计时、录屏控制。
- 新增桌面文件入口与桌面堆栈面板（最近添加、全部文件、搜索、排序、重命名、恢复桌面图标）。
- 台前调度新增智能 / 自由模式、应用始终悬浮、并排与宫格分屏（分隔线吸附、交换、单独放大）。
- 安装包 12,056,692 字节（11.50 MiB），SHA-256 `c3bbc82d38c608ddb06d82b563f419953cf104b8b7028ff905f7c19a53f39dc2`。

## 2026-12-16c（新功能：设置「最大化也像全屏一样」—— 应用最大化铺满屏幕时 Dock / 顶栏自动隐藏）

### 需求
- 普通应用最大化铺满屏幕时，也希望像全屏视频一样隐藏 Dock 和顶栏，鼠标碰屏幕底边（顶栏为右下角）再唤出；
  加开关控制，默认关闭（关着时和以前完全一样）。

### 做法
- `AppSettings.cs` / `SettingsWindow.xaml` / `.xaml.cs`：新增 `MaximizeAsFullscreen`（默认关）和设置中心「系统」里的开关。
- `SystemState.cs`：新增 `IsMaximizedFill`（有标题栏的最大化窗口左右/顶部贴齐所在显示器、底边盖过工作区）、
  `IsOnPrimaryMonitor`、`IsFullscreenLike`（真全屏，或开关打开时的最大化铺满）。
- `DockWindow.xaml.cs`：
  - `CheckFullScreenApp` 用 `IsFullscreenLike`：最大化铺满时 Dock 同样滑出屏幕、触底唤出；
  - 新增 `ExpandMaxLikeWorkArea` / `RestoreMaxLikeWorkArea`：主屏最大化窗口出现时临时摘掉底部 Dock 与
    缩略图列 AppBar，并临时把 Windows 任务栏 AppBar 状态置为 `ABS_AUTOHIDE`（否则仅 ShowWindow 隐藏的
    任务栏仍占着工作区底部一条，`SPI_SETWORKAREA` 会被 shell 立刻收回），再用 `SPI_SETWORKAREA` 把主屏
    工作区放到整块显示器（窗口真正铺满）；退出最大化/关开关时还原任务栏状态并重新登记 AppBar 收回工作区。
    - 置成自动隐藏后 shell 会把任务栏重新显示出来，鼠标碰底边会先弹出原生任务栏（抢走 Dock 唤出）；
      所以设置状态后立刻 `Taskbar.SetVisible(false)` 再藏掉，并在铺满期间每轮全屏轮询把又冒出来的任务栏压回去。
    任务栏原状态和 `RememberWork` 快照落盘，退出程序、切回原生任务栏、Explorer 重启、崩溃兜底
    （守护进程 `RestoreWorkAreaIfLeaked`）都有还原路径；
  - 铺满期间不登记 AppBar、不重排台前调度窗口。
- `MenuBarPreview.cs` / `ActivityIsland.cs`：顶栏与灵动岛用 `IsFullscreenLike`，最大化铺满时与真全屏一样滑出/隐藏，
  鼠标碰右下角唤出顶栏。
- `StageManager.cs`：`ReparkStrays` 在 `_suspended`（全屏/最大化铺满让位）时不挪窗口。
- 验证：`dotnet build -c Release -r win-x64` 0 error、2 个既有警告（StageManager CS8604、WFAC010）；
  实测记事本最大化：工作区 3840×2090 → 3840×2160、任务栏状态 0→1，窗口铺满 2194×1234；
  还原后工作区 3840×2044（Dock 正常让位）、任务栏状态回 0、状态文件删除。多屏/台前调度由用户自测。

## 2026-12-16b（修复：微信点 ✕ 藏进后台后，再点 Dock 图标直接唤出界面）

### 现象与根因
- 微信 4.x（`E:\Weixin\Weixin.exe`）点 ✕ 后不退出：主窗口句柄还在、位置不变，只是 `IsWindowVisible=false`
  （隐藏，不是最小化）。`WeChatActivation.Scan` 只收可见窗 → 候选为空 → 因进程还在跑弹横幅
  「微信正在运行」不激活（fly.log：`wechat: no active window, skip duplicate launch`）。
- 实测（本机）：只 `ShowWindow(SW_SHOWNORMAL)+SetForegroundWindow` 能把窗口壳显示出来、也到前台，
  但抓屏是整块白板（缩略图 mean 223.5 / 26 色）—— 微信不重绘。给它的托盘回调窗口
  `WxTrayIconMessageWindow` 发它注册的回调消息（wParam=图标 id，lParam=`0x0203` WM_LBUTTONDBLCLK，
  等价于用户双击托盘图标）后约 280ms 窗口可见且画面完整；只发 `WM_LBUTTONUP`(0x0202) 没反应。
  台前调度下卡片白板是同一根因（抓到的就是 ShowWindow 后的白帧）。

### 做法
- `WeChatActivation.cs`：
  - `Scan` 无可见窗时把隐藏的 rank=3 主窗（`WS_THICKFRAME`+标题 微信/WeChat/Weixin，按面积取最大，
    排除 174x197 的 `Weixin` 辅助窗）当候选，`ResolveClick` 就能返回它、不再弹「在后台」横幅。
  - 新增 `WakeAsync`：用 `TrayIcons.Enumerate()` 找同进程的托盘图标 → Post 回调消息
    （`WM_LBUTTONDBLCLK`）→ 轮询等窗口可见（900ms）→ 置前；找不到托盘图标或回调没反应时退回
    `RunningApps.Activate`（ShowWindow 兜底，400ms）。
- `DockWindow.xaml.cs`：`ActivateEntry` 与 `RetryQueuedActivate` 超时分支里，隐藏且是微信的窗口
  走 `WeChatActivation.WakeAsync`；可见/最小化路径不变。
- 台前调度开着时 `StageManager.TryHandleDockClick` 对隐藏微信本来就会 `hand back to dock` /
  `fall to dock`（`FindWindowsByExe` 过滤 `!IsWindowVisible`），落到同一条 `ResolveClick` → `WakeAsync`；
  唤醒后按正常「新窗口出现」路径进舞台，无需改 StageManager。
- 验证：`dotnet build -c Release -r win-x64` 0 error、2 个既有警告（StageManager CS8604、WFAC010）。
  真实点击/台前调度下唤醒由用户自测（未在开发版实跑）。

## 2026-12-16（合并 MacDock 1.1.0.3：微信点击修复 + 极简/聚焦搜索/快速预览/工作场景/灵动岛）

### 来源
桌面交付的 1.1.0.3 源码（基线 2175f04），做成 `v1.1.0.3` 分支（65c36c6）后三方合并进 main。
保留 main 独有的应用组 AppSets 与「点图标收起窗口 / 组卡✕解散」改动。

### 合并内容
- 1.1.0.3：微信图标点击按安装路径重扫窗口（`WeChatActivation.cs`），优先主窗口、排除登录窗/工具窗，
  同路径进程仍在时不再重复启动（3.5 秒保护期）。
- 1.1.0.1/1.1.0.2：极简菜单栏（`DesktopFeatures.cs`）、聚焦搜索（`SpotlightWindow`）、
  快速预览（`QuickLook*`）、工作场景（`WorkScenes*`）、灵动岛（`ActivityIsland*`）、Edge F11 全屏判断修正。
- 冲突解决（4 文件 7 处）：
  - `App.xaml.cs`：保留 `AppSets.Load()`；自检返回保留 `setCardOk && setCloseOk`；退出时加 `StopDesktopFeatures()`。
  - `DockWindow.xaml.cs`：启动台预热取 1.1.0.3 异步版 + `Prewarm(apps.Take(16))`；
    `ActivateEntry` 先走「点图标收起窗口」再走 1.1.0.3 的 `ResolveClick`（旧的最小化优先分支删除）。
  - `MenuBarPreview.cs`：补 `ActivityIsland.Volume(v)`。
  - `RunningApps.cs`：`SnapshotMaxBytes` 取 1.1.0.3 的 96 MiB。
- `version.txt` 仍为 1.0.0（本地打包版本，发版用 -Version 注入）。
- 验证：`dotnet build MacDockPrototype.csproj -c Release` 0 error，2 个既有警告（StageManager CS8604、WFAC010）。

## 2026-12-15（新功能：设置「点图标收起窗口」—— 再点一下最前面应用的 Dock 图标，整组窗口缩回图标）

### 需求
非台前调度下，希望点 Dock 图标也能把窗口收进图标里（以前只有点最小化按钮才缩），并且要有开关；
多窗口应用要有一个说得通的统一做法。

### 做法
- 设置 → 系统 新增开关「点图标收起窗口」（默认关）。关着时点图标与以前完全一致；
  台前调度开着时不生效（`_stage` 分支一行未动）。
- 只在「点 Dock 图标」这条入口（`OnMouseUp` → `ActivateEntry(entry, fromIcon: true)`）生效，
  启动台和右键菜单不受影响；忙时排队的点击也记住来源。
- 多窗口整组收放（`HandleClickCollapse` / `CollapseGroup` / `RestoreGroup`）：
  - 全部在屏幕上且应用在最前面 → 全部最小化：最前面的窗口播 genie（复用 `PlayMinimizeFly`），
    其余窗口同一时刻静默最小化（先关系统过渡、登记 `_selfMinimizing`，`EndMinAnim` 统一还回去）。
  - 全部缩着 → 整组还原：列表第一个窗口走原有 `AnimateRestore`，其余直接 `RestoreWindow` 出现。
  - 只缩了一部分 → 保持原行为只还原那一个；不在最前面 → 保持原激活；没运行 → 保持原启动。
  - 「应用在最前面」用 `_lastExternalForeground` 兜底：点 Dock 时前台可能先变成 Dock 自己。
- 代码：`AppSettings.cs`（ClickIconCollapse）、`SettingsWindow.xaml` / `.xaml.cs`、`DockWindow.xaml.cs`。

### 验证（2026-12-15，Release 构建 0 error；用临时 3 窗口 WinForms 探针实测）
- 开关关闭 + 应用在前台：点图标窗口全部不动（无 `collapse:` 日志）；不在前台时照旧激活。
- 开关开启：全在屏幕 + 前台 → `collapse: play ... silent=2` → 3 窗全部最小化；
  再点 → `collapse: group restore ... direct=2` + `restore: ... source=snapshot` → 3 窗全部还原。
- 只缩一个 → `collapse: partial ... -> 只还原那一个`，只还原那一个。
- 不在前台 → `collapse: not front ... -> activate`，只激活不收起。
- 台前调度开启 → 仍走 `stage: dock click ...`，无 `collapse:` 行为。

## 2026-12-14（晚：应用组组卡常驻 —— 点了成员卡不再丢掉整组入口）

### 需求
用户实测：有个应用组，点了其中一个成员之后，**那个组的图标就不见了**，问这样是否合理。

### 根因（不是 bug，是 12-13 的一个过度修正）
`ComputeSlots` 的组卡条件是 `HasSetCard(g) && (IsGroupOffStage(g) || IsRestoreCard(g))`：
`IsGroupOffStage`（2337-2362）要求组里**没有任何一扇**成员窗口真在舞台上，而
`SwitchToMemberAsync` 只把那一个成员送上舞台、别的收回列 —— 于是点完成员卡组卡条件立刻为假，
组卡消失；12-14 早先加的 `_restoreSetCards`（重进补卡）也在 `SwitchToMemberAsync` 里被清掉。
来历见 `CHANGELOG` 12-13「三次修正」：当时用户报的是"新建组后同一个应用出现两张缩略图"，
那是**外观重复**，修法却选了"隐藏组卡"。

**为什么这算不合理**：组卡是"整组一起上舞台"的唯一入口。它一消失，剩下的成员卡点一张只会把
舞台上那个换下去（`SwitchToMemberAsync` 收 toStack），**再没有任何点击能把整组并排叫回来**，
只有 Shift+点成员卡（隐藏手势）能拼回来。另外 12-14 早先的"重进补卡"让同一个界面状态
（一个成员在舞台 + 其余在列）在重进后有组卡、点一下成员卡就没了，自相矛盾。

### 改动（用户选定方案 A）
`prototype/StageManager.cs`：
- `ComputeSlots`：组卡条件 → `HasSetCard(g)`（定义里 ≥2 个成员、组里还有在跑的窗口就画），
  不再看成员在不在舞台上；`minimizing` 参数随之删除（它只为组卡槽位存在过）。
- 删除重进补卡整套：`_restoreSetCards` 字段、`RefreshRestoreSetCards` / `IsRestoreCard` /
  `SetFullyOpen` / `IsGroupOffStage`，以及 `EnableAsync` / `Disable` / `SwitchToSetAsync` /
  `SwitchToMemberAsync` 里对它的读写。
- `MinimizeAsync`：删掉"整组收起 → 组卡从舞台区域收拢淡入"的 rising 代理（组卡本就在列里，
  再演一次就是"卡片先消失再从舞台飞回来"）；日志去掉 `sets=`。
- `TransitionAsync`：删掉 `closing`（组卡让位淡出，组卡现在不让位）；`risingCards` 保留 ——
  只剩"组定义从 1 个成员长到 2 个"这一种情况还会第一次出现组卡。
- `BuildScene` / `MakeSetCard` / `BuildSetDecals`：删掉 `skipCards`、`fadeInCards`、`skip` 参数；
  组卡的成员贴纸不再跟 `skipBack` 走（成员卡飞行时组卡上的快照不该跟着闪一下）。
- 常显的组卡靠外观区分：成员窗口错开叠放 + 底部图标条，和单窗口卡不是一个样子。

### 二次修正（同一晚，用户实测：点单个微信打开，微信缩略图还在列里）

**问题**：组卡常驻之后，应用组成员的卡在 `ComputeSlots` 里是**无条件**画的
（`foreach (var w in g.Wins.Where(x => x.TexKey != 0)) Push(...)`）——单独打开微信、微信上了舞台，
列里还挂着一张微信卡，和舞台上那份重复（就是 12-13 反感过的那种重复感）。

**口径（用户选定方案 B）**：只改"单独打开成员"这一路，建组并排维持 12-13 原样。
- 新增字段 `_soloMembers`（exe 集合）与 `SetSoloMember(g, exe?)`：一个组同时只留一个 solo 成员。
  `SwitchToMemberAsync`（点成员卡 / 从 Dock 单独打开 / Alt+Tab 到成员）设成该成员；
  `SwitchToSetAsync`（点组卡 / 加入应用组）、`JoinSetAsync` 新建并排、Shift+点成员卡加一栏都清掉。
- `ComputeSlots`：`!w.InStack && _soloMembers.Contains(w.ExePath)` 的窗口不画自己的卡 ——
  只作用于"此刻真在舞台上"的那几扇；被最小化 / 切到屏幕外后它照常回列。
- `Disable` 清空标记；组卡（整组入口）不受影响，仍然常驻。

### 三次修正（同一晚，用户口径：移出应用组时舞台侧也要跟着变）

**用户定的规则**：右侧缩略图上「移出应用组」——
- 被移出的成员**正占着主界面**：主界面上它消失（撤走），右侧它自己那张单个缩略图不变，
  组卡上叠着的那层它的界面消失；
- 它**不在主界面**：只把组卡上它那层界面去掉，别的都不动。

**原实现的问题**：
1. `LeaveSet` 只做 `RemoveMember → RebuildGroups → PushScene`，舞台上那扇窗口原地不动 ——
   移出后它变成普通组，普通组"在舞台上就没有卡"，于是界面上出现"主界面有个应用、列里找不到它"。
2. `RebuildGroups` 每次都 `new Group`（连带 `CardQuadId = _nextQuadId++`）—— 移出一个成员时
   整张组卡被换成一个新 quad id，渲染层当成新卡重画，而不是"只少一层贴图"。

**改动**：
- `LeaveSet` → `LeaveSetAsync`（菜单两处调用改 `_ = LeaveSetAsync(...)`）：
  先记下这个 exe 有几扇窗口真在舞台上（`!InStack && !IsIconic`）→ `RemoveMember` → `RebuildGroups`
  → 清掉它的 solo 标记；有窗口在舞台上就走 `TransitionAsync` 把它们收回列，
  原组剩下的成员按栏重新铺满（一个不剩也照收）。动画正在跑时只重画静态场景，不硬插一次交接。
- `RebuildGroups`：仍然存在的组**复用原 `Group` 对象**（Id / CardQuadId 不变，`Wins` 重新收），
  只有新出现的组才分配新 id。于是"移出成员 → 组卡少一层贴图"是同一个 quad 的贴纸变化，
  不会整张重画。普通组同理按 exe 复用。

### 四次修正（同一晚，用户口径：移出后只剩一个应用，组直接解散）

**问题**：`AppSets.RemoveMember` 只在组**空了**才删（`Members.Count == 0`），移出到只剩一个成员时
组定义还留着 —— 界面不出组卡（`HasSetCard` 要求 ≥2 个成员），右键那张成员卡却还挂着「移出应用组」，
看起来像"组还在但找不着"。用户要的是：这种情况那个组直接解散。

**改动**：
- `AppSets.cs`：`RemoveMember` → `Sets.RemoveAll(s => s.Members.Count < 2)`；
  `Join` / `Create`（把成员从原组摘走）以及 `Load` 的清洗同样按"成员 < 2 就删组"处理，
  任何路径都不再留单成员组。
- `StageManager.LeaveSetAsync`：移出后判一下组是否已消失（`ById` 为 null），
  日志记 `(dissolved: '组名' 只剩一个成员)`，并把原组所有成员的 solo 标记一起清掉；
  剩下那个应用回到独立应用，它自己的缩略图照旧（`RebuildGroups` 后按普通组重排）。

### 验证
- 编译：`dotnet build prototype/MacDockPrototype.csproj -c Release` **0 错误**（20 个警告，均原有）。
- 逻辑自测（`.probe-appset-20261213/harness`，反射驱动新构建产物）：**43 项全 PASS**：
  - 移出成员：**`RebuildGroups` 复用组对象（`same=True quad=1->1`，不会整张组卡重画）**；
    **移出 B 后只剩 {A} → 组直接解散（`ById` 为 null）、A 回到独立应用（`SetOf(A)` 为 null）**；
    建 [C, X] 把 C 从 [A, B, C] 摘走、原组还剩两个时保留（`sets=2`）。
  - 组卡常驻：建组并排中组卡也在（`cards=1`）、只最小化一个成员组卡照样在、整组被切走组卡在、
    **只切回一个成员组卡还在**（用户报的第一条）、组里只剩一个成员的窗口在跑组卡照旧在；
    单成员组仍不出组卡（`cards=0`）。
  - 单独打开成员：**A 在舞台上时列里没有 A 自己的卡（`B,B,C`）**、组卡与 B 的成员卡都在；
    solo 清掉后 A、B 的卡都回列里（`A,B,B,C`）。
  - 用户 `sets.json` 一字未变（`unchanged`）。
- 渲染自检：`--stage selftest`（第一轮跑过：组卡 `layers=3 icons=3 sd=90.7 VERDICT setCard=OK`）。

### 未验证 / 已知限制
- 真机（点真实组的成员卡 / 单独打开成员，看两张卡的去留是否符合预期）**未做**：需要装上新包、
  重启 Dock 并接管桌面窗口。
- 列里长期多一张组卡（3 个成员的组 = 组卡 + 3 张成员卡）——方案 A 已知的代价，用户接受。
- 组卡不再有"从无到有"的动画；唯一还起飞的是"加入应用组把组从 1 个成员长到 2 个"。
- 单独打开成员时，舞台上那个成员不再留自己的卡 —— 于是"Shift+点它的卡把它单独收回列"这条手势
  对它不生效（它此刻没卡可点）；要收它用最小化，或点组卡重新铺。

## 2026-12-14（应用组：加入应用组后，舞台要显示那个组）

### 需求
用户实测：目标组不在前台时，右键另一个应用 →「加入应用组：X」，结果界面上变成
「那个应用 + 当前前台应用」并排，X 组还留在缩略图列里 —— 不对，应该显示 X 组本身。

### 根因
`JoinSetAsync` 把「新建」和「加入」共用同一段舞台动作（`keepCols = ColumnsOfStage(LiveStageWins())`
＋ 右击应用作为 `addCols` → `AddToStageAsync`）。「新建」的目标是舞台上的应用，这么写是对的；
但「加入」的目标是一个**可能不在舞台上**的既有组，于是舞台上留下的只是"当前前台 + 刚加入的应用"。

### 改动
- `StageManager.JoinSetAsync`：新建 / 加入分开。
  - 新建：保持原样（舞台上同屏的应用 + 右击的这个，当场并排）。
  - 加入：`AppSets.Join` + `RebuildGroups` 之后走 `SwitchToSetAsync(g, join: false, prefer: 右击窗口)` ——
    等同点目标组的组卡：**整组一个成员一栏上台**（缺失成员按 `LaunchMissing` 启动），当前前台收回缩略图列。
- `StageManager.SwitchToSetAsync` 新增 `prefer`：那扇窗口在自己那一栏提到首位（栏内第一扇 = 活动窗口），
  收尾 `ActivateTop` 也优先带它到前台。
- `docs/app-sets-design.md`：行为表「加入应用组」一行改写。

### 验证
- 编译：**0 错误**（20 个警告，均为原有）。
- 逻辑自测：**36 项全 PASS**（本次无新增项、无回归）；用户 `sets.json` 一字未变。
- 真机（临时组 `cmd + FlClash` 在列里、前台是 powershell）：右击 msedge 卡 →「加入应用组：cmd + FlClash」：
  - 09:08:24.426 `stage: app set join 'cmd + FlClash 等 3 个' + msedge (members=3 stageCols=1)`
  - 09:08:24.430 `stage: set 'cmd + FlClash 等 3 个' toStage=3 cols=3 join=False`
  - 09:08:25.845 `transition done toStack=1 toStage=3 enter=3`（3 扇从列里上舞台，当前前台 1 扇收回列）
  - 测后 `sets.json` 已还原（`restore verified: SAME`）。

### 未验证 / 已知限制
- 加入时按 `LaunchMissing` 启动缺失成员（用户选的方案），组里有没打开的应用会被一起拉起来。
- 加入后右击的应用排在它那一栏首位并置前，但**栏序仍按组定义里的成员顺序**（新成员排在最后）。

## 2026-12-14（应用组：退出重进后，之前的组要立刻显示出来）

### 需求
用户：退出（MacDock 程序 / 台前调度开关）再进来，之前那个组里的应用一个都没退出、两个都还在界面，
就应该**立马把之前的组显示在界面上**。用户当场定的四条：
- 两种重进都要：退出程序再启动、关掉「台前调度」再打开，走同一套行为；
- 显示方式：**舞台只留前台那个成员，缩略图列里出组卡**（点组卡整组回舞台）；
- 只有组里一个成员还在运行：维持现状，只显示这个成员，不出组卡；
- 成员窗口**最小化不算"在界面"**。

### 根因
`EnableAsync` 开启时只把"前台窗口所在的组"送舞台，且前台组是应用组时只送前台那**一个成员**（603-609 行），
另一个成员进列。而组卡条件是"组里没有窗口在舞台上"（`IsGroupOffStage`）—— 组里有人还在舞台上就永远不出组卡。
于是重进后界面上只剩「一个应用 + 另一个应用的缩略图」，组根本不存在（12-13 的 fly.log 也是 `staged=1`）。

### 改动
- `StageManager._restoreSetCards`（重进要显示的组）：
  - `RefreshRestoreSetCards()`：开启时（`EnableAsync`，`DiscoverAsync` 之后）遍历所有应用组，
    定义里每个成员都有一个**没最小化**的窗口（`SetFullyOpen`）就记一笔；
  - `IsRestoreCard()` 进 `ComputeSlots` 的组卡条件：这种组即便有成员在舞台上也在列里画组卡，
    但要求此刻仍"全员在界面"—— 成员关掉/最小化后自动不画；
  - 清除时机：点组卡（`SwitchToSetAsync`）、单独点成员卡（`SwitchToMemberAsync`）、关掉台前调度（`Disable`）。
- `BuildScene` / `MakeSetCard`：新增 `fadeInCards`，重进补出来的组卡从透明淡入（`SetCardRiseMs`），不一帧硬跳。
- `.probe-appset-20261213/harness`：新增 4 项（重进出组卡 / 成员卡都在 / 只剩一个成员不出组卡 / 标清后不出组卡）。
- `docs/app-sets-design.md`：组卡条件补上"重进标记"，行为表补一行。

### 验证
- 编译：**0 错误 0 警告**。
- 逻辑自测（反射驱动新构建产物）：**36 项全 PASS**，含上述新增 4 项；用户 `sets.json` 一字未变。
- 真机（临时组 `cmd + FlClash` + 你的真实组 `Weixin + 群发管理`，两个成员都在运行）：
  - 重启 Dock（模拟退出重进）：07:02:17 `stage: restore set cards=2 (7e570002,6b3f8af4)`，
    07:02:19 `stage: enabled groups=10 wins=12 staged=1`；
  - 右击扫描缩略图列：y=90/160 `stage menu open title='cmd + FlClash' items=4`、
    y=650 `title='Weixin + 群发管理' items=4`（两张组卡），下面 y=230~440 `cmd`/`FlClash`、
    y=720~930 `Weixin`/`群发管理`（各 `items=1` 成员卡）；
  - 删掉临时组后再重启一次：07:04:11 `restore set cards=1 (6b3f8af4)`（只剩你的真实组）；
  - 测试后 `sets.json` 已还原（`restore verified: SAME`）。

### 未验证 / 已知限制
- 组卡淡入只过了编译和逻辑，没有逐帧看动画。
- 重进后舞台仍只留前台那个成员（用户选定的显示方式）；要整组并排得点组卡。
- 成员只以"最小化"存在时按用户口径不算在界面，组卡不出 —— 这与"两个应用都在界面"的口径一致。

## 2026-12-14（应用组：整组被切走后，缩略图列里没有组卡片）

### 需求
用户实测：组应用在舞台上时点别的应用，回到缩略图列就**找不到这个组了**（列里只剩各成员自己的卡）。

### 根因
组卡片的出现条件只看"整组被最小化"（旧 `IsGroupMinimized`：每扇窗口 `IsIconic`）。组在舞台上时点别的应用，
成员窗口走的是 `Park`（停到屏幕外，`InStack=true` + `Parked=true`），**不是最小化**，所以组卡不出现。
fly.log 实证（12-13 23:04）：`stage: set 'Weixin + 群发管理' toStage=2 cols=2 join=False` 之后点别的应用，
两个成员都是 `diag-capture hwnd=1182534 … parked=True inStack=True` / `hwnd=1838372 … parked=True inStack=True`，
其间没有任何组卡。

### 改动
- `StageManager.ComputeSlots`：组卡条件 `IsGroupMinimized` → 新的 `IsGroupOffStage` ——
  组里**没有窗口真在舞台上**（已经在列里 / 被 Park 到屏幕外 / 最小化 / 这一刻正被收起）就出组卡。
  仍有成员在舞台上（新建组当场并排、单独切回某个成员）或定义只剩一个成员时照旧不出：
  12-13 用户否掉的"同一个应用两张缩略图"不会再出现。
- `StageManager.TransitionAsync`：切走这一路新冒出来的组卡不再一帧硬跳 —— 从舞台上这组窗口围成的区域
  收拢到槽位、同时淡入（复用最小化时那套组卡代理，`SetCardRiseMs`）。
- `.probe-appset-20261213/harness`：新增 3 项 —— 整组被切走（parked、没最小化）→ 组卡出现；成员卡都在列里；
  只切回一个成员（已还原上舞台）→ 不出组卡。
- `docs/app-sets-design.md`：槽位一节的组卡条件改写，已知限制里删掉"被切走的组不出组卡"。

### 验证
- 编译：`dotnet build prototype/MacDockPrototype.csproj -c Release` **0 错误**（20 个警告，均为原有）。
- 逻辑自测（`.probe-appset-20261213/harness`，反射驱动新构建产物）：**34 项全 PASS**，
  含"整组被切走（parked、没最小化）：组卡片出现""只切回一个成员：不出组卡"；用户 `sets.json` 一字未变。
- 真机（新构建 06:48 重启，临时组 `cmd.exe + FlClash.exe`，测完已还原 sets.json：`restore verified: SAME`）：
  - 组在舞台上：06:49:03 `stage: app set 'cmd + FlClash' opened as group 4 (members=2)`，
    06:49:06 `transition done toStack=7 toStage=1`；
  - 打开一个不在组里的 powershell 窗口把组切走：06:49:33 `transition done toStack=1 toStage=1`；
  - 右击扫描缩略图列（`sweep.ps1`，x=190 逐 70px）：y=720/790 `stage menu open title='cmd + FlClash' items=4`
    （组卡，组菜单 4 项），下面 y=860~1000 `title='FlClash' items=1`、y=1070/1140 `title='cmd' items=1`
    （两张成员卡）—— 组卡 + 成员卡并存，正是设计模型；
  - 点组卡：06:52:11 `stage: set 'cmd + FlClash' toStage=2 cols=2 join=False` + `transition done toStage=2`
    （整组回舞台，每个成员一栏）。

### 未验证 / 已知限制
- 切走时组卡"从舞台区域收拢淡入"这一段只过了编译和逻辑，没有逐帧看动画（真机只确认组卡出现、点得开）。
- 开启台前调度时非前台的组现在也会在列里显示组卡（同一条件的自然结果）；只按代码推断，没单独跑一遍。
- 实测跑的是 `prototype/bin/Release` 的构建；安装目录里的旧版要重新打包安装才会带上这个修复。

## 2026-12-13（晚：应用组两处修正 —— 点菜单外收菜单、最小化只收一个）

### 需求
用户实测「应用组」后报了两处：
- 右键缩略图弹出的菜单，点空白处（别的程序、桌面、缩略图列的缝隙）有时不消失；
- 应用组里最小化任何一个窗口，两个窗口一起收进组卡片 —— 用户改回"只收被最小化的那一个"
  （当天早些时候定的"最小化一个成员就收整组"作废）。

### 改动
- `DockWindow.xaml.cs`：
  - 记下当前开着的缩略图菜单（`_stageCardMenu` / `_stageCardMenuOpen`），右键另一张卡时先收掉上一张，不再叠两张；
  - `OnLowLevelMouse`：菜单开着时，在全系统鼠标钩子里判断这次按下在不在菜单弹窗里
    （`DismissStageCardMenuIfOutside` / `IsInsideStageCardMenu`），在外面就当场收菜单。
    左键那一下吞掉（不落到下面的程序上），右键放行（落在另一张卡上正好弹它自己的菜单）；
    判不出菜单在哪时按"在菜单里"处理，不收也不吞。
  - 不再依赖 WPF 弹窗自己的"点外面就关"：菜单是在原生窗口的右键抬起消息里弹出来的，用户实测点空白处不消失。
- `Native.cs`：补 `WM_RBUTTONDOWN`。
- `StageManager.cs`：`MinimizeTargets` 只返回被最小化的那一扇（原来返回组里此刻在舞台上的所有窗口）；
  组卡片仍然只在整组都被最小化后才出现（`ComputeSlots` 未改）。
- `docs/app-sets-design.md`：最小化一条改写，补"点菜单外的空白处"一行。
- `.probe-appset-20261213/harness/Program.cs`：逻辑自测期望改成"最小化 A/B 只收自己"。

### 验证
- 编译：`dotnet build prototype/MacDockPrototype.csproj -c Release --nologo` **0 错误**（20 个警告，均为原有）。
- 逻辑自测（`.probe-appset-20261213/harness`，反射驱动新构建产物）：**31 项全 PASS**，
  含"最小化 A：只收 A 自己""最小化 B：只收 B 自己"；用户 `sets.json` 一字未变。
- 真机（新版本重启后）：
  - 最小化：`wordpad + chrome` 组并排在舞台上，最小化任一成员日志都是 `minimized into stack wins=1`
    （旧版本同场景是 `wins=2`）；另一个成员还在台上时 `sets=0`（不出组卡），整组都最小化后才 `sets=1`（组卡出现）。
  - 菜单：右键写字板缩略图 → `stage menu open title='wordpad' items=1`；左键点空白处 →
    `stage menu closed (click outside at=500,1900)`；截图确认菜单出现后又消失。
    点菜单项不受影响（22:43:12 弹菜单、22:43:13 点「新建应用组」建组成功）。

### 未验证 / 已知限制
- 菜单不消失的根因没有单独实测（推断是原生窗口里弹菜单导致 WPF 弹窗的鼠标捕获失效）；修复不依赖它。
- 右键点在菜单外收菜单这条只过了代码，没有真机点过。
- 收菜单依赖全系统鼠标钩子（`InstallMouseHook`）；钩子没装上时退回 WPF 自己的行为。
- 单成员的应用组仍然永久保留（移出成员后只剩 1 个时组不删），成员应用没开时界面上没有入口删它。

## 2026-12-13（台前调度「应用组」：几个应用绑成一张缩略图）

### 需求
台前调度里 Shift+点缩略图能把两个应用临时并排，但那是一次性的。用户要的是**固定的组**：
右键缩略图有「加入应用组」，之后这一组上舞台 / 最小化 / 重启后都在一起，
而且**组只占一张缩略图**，不影响单个应用照常打开。

### 用户确认的取舍
- 名字：「加入应用组」/「移出应用组」/「解散应用组」。
- 单独从 Dock / 开始菜单打开某个成员：**只开它自己**，组里其他成员留在列里。
- 最小化任一成员：**整组一起收回那张组卡片**（否则列里会同时出现组卡和单窗口卡）。
- 成员都没在运行：**组缩略图不显示**（组定义保留，成员再跑起来自动归组）。

### 组卡片长什么样
深色圆角底板（`#1B1B21` @88%，尺寸 = 卡宽 × 0.62）+ 成员窗口贴纸（每个成员一栏，
栏内多窗口错开露边、最多 3 张）+ 底部一排成员图标（最多 5 个，**没在运行的那个画成半透明**）。
没有 ✕ —— 一键关掉一串软件不是右键该干的事。悬停放大 1.12、推开邻卡，和普通卡一致。

### 改动
- `AppSets.cs`（新增）：组定义 + `%LOCALAPPDATA%\MacDockPrototype\sets.json` 读写，
  加入 / 移出 / 解散，组名按成员自动拼（"A + B"）。成员身份 = exe 完整路径。
- `StageLayout.cs`：抽出列排布原语 `PlaceBlocks`（组卡与普通卡共用同一条列，不互相压住），
  `StackRects` 改走它；新增 `SetTileRects`（成员贴纸）/ `SetIconRects`（图标条，返回归一化矩形）/
  `SetCardHeight`。
- `StageLayer.cs`：`StageDecal` + `StageQuad.Decals` —— "贴在卡片上的子图"，坐标是相对
  卡片显示矩形的 0..1，绘制时走父卡片同一个透视变换，所以悬停放大 / 整列重排 / 避让时贴纸
  自动跟随；`MaxQuads` 96 → 160；新增右键事件（`WM_RBUTTONUP`）。
- `StageManager.cs`：
  - `Group.SetId` / `CardQuadId`：应用组在内存里只有一个组对象，`GetOrCreateGroup` 按 sets 归属；
  - `ComputeSlots()` → `SlotMap { Tiles, Cards }`：**成员窗口的贴纸位置就是它的槽位**，
    于是"滑进卡片 / 从卡片里起飞 / 整列重排"全部沿用原有代理动画，没有为组另写一套动画；
  - `SwitchToSetAsync`（点组卡：每个成员一栏）、`SwitchToMemberAsync`（单独打开：只送它自己）、
    `MinimizeTargets`（最小化任一成员 → 整组）、`RebuildGroups`（加入/移出后当场重排）、
    右键菜单 `BuildCardMenu`；
  - `OnForeground` / `SyncFreshAsync` 对应用组走"单成员"路径。
- `DockWindow.xaml.cs`：接 `CardMenuRequested`，用 Dock 自己的菜单样式弹出。
- `App.xaml.cs`：启动时 `AppSets.Load()`；`--stage selftest` 增加组卡片渲染与像素断言。
- `docs/app-sets-design.md`（新增）：设计说明与已知限制。

### 验证
- 编译：`dotnet build prototype/MacDockPrototype.csproj -c Release` **0 错误**（19 个原有警告）。
- `MacDockPrototype.exe --stage selftest` **退出码 0**，四组断言全过：
  ```
  set card at=49,1463 288x179 tiles=3 icons=3 mean=130.6 sd=100.7 corner=53 VERDICT setCard=OK
  hit card=1(want 1) stage=-1(want -1) click=(193,721)want=(193,721) ok=True geom=ok
  close badge at=(306,662) corner dx=31 dy=31 inCorner=True idleHit=0 shownHit=10 click=10 gone=True VERDICT closeBadge=OK
  ```
  组卡片判据：底板四角 `corner=53`（< 90，底板真的画上了）+ 内容 `sd=100.7`（> 40，
  贴纸/图标真的叠上去了）。像素证据：`%LOCALAPPDATA%\MacDockPrototype\stage-selftest.png`。
  注：第一次跑 `setCard=FAIL` 是因为判据写错（用"整块均值偏暗"，而自检里有一张浅色窗口贴纸
  把均值抬到 130.6）——改成"四角深色 + 标准差"后通过，判据与被贴内容深浅无关。
- **未做真机操作验证**（需要用户点）：建组 / 整组上舞台 / 整组最小化 / 单独打开成员 / 重启后回读。

### 已知限制
- 组卡片上不显示文字组名（GPU 层没有文字渲染能力），组名在右键菜单标题与 fly.log 里。
- 共用一个 exe 的应用分不开（UWP 都挂 `ApplicationFrameHost.exe`、python 脚本应用都挂 `pythonw.exe`），
  要么整体进组，要么都进不了。
- Shift+点组卡时整组作为一栏并排，不铺成多栏；组内成员减少时不会自动"铺满重排"。
- 拖一张卡到另一张上建组、Ctrl+最小化只收一扇：未做。

### 二次修正（用户反馈：建组逻辑、组卡外观、最小化动画）

1. **建组后立刻并排上台**：以前只把两张卡合并成一张组卡、舞台上的应用没动 —— 这是用户说的
   "逻辑有点问题"。现在右键「新建应用组」后整组直接上舞台（每个成员一栏），当前界面立刻变并排。
2. **列里显示各成员单独缩略图**：并排时列里就是这两个应用各一张（点它只切回那个应用、不整组铺开）；
   整组被收起时才多一张组卡 —— 此时列里是「成员卡 ×N + 组卡」，两个成员就是 3 张。
3. **组卡改"错开叠放"**（方案 A，用户从三张预览里选的）：去掉整块深色底板
   （第一版 `#1B1B21@88%` 就是被说"丑"的原因），改成成员窗口同尺寸往右下错开、每层露 L 形边
   （约卡宽 5.5% ≈ 16px）、后层压暗（88% / 74%），右下角一排成员图标（未运行的半透明）；
   底托只剩 14% 一层。
4. **最小化到组卡的动画**（用户要求"一定丝滑没有跳跃感"）：
   - 组卡以前是"凭空出现"的一帧硬跳；现在是同一条弹簧里的代理：从舞台上这组窗口围成的区域
     （`UnionOf`）收拢到组卡槽位，同时 Alpha 0→1（`SetCardRiseMs` = 220ms），
     与成员代理同一时刻起步 —— 读成"两个窗口收成一组"；
   - `BuildScene` 新增 `skipCards`：最小化那一刻组卡由过渡层代理代表，静态场景先不画，
     否则会和代理重影、或干脆硬跳；
   - 抓图加了 150ms 预算（`MinimizeCaptureBudgetMs`）：超时先用现有纹理起飞、抓图在后台继续，
     避免"点了最小化要等半秒才动"；
   - `OnMinimize` 与 `MinimizeNow` 合并到同一条 `MinimizeAsync` 路径，去掉了
     "只进列（TransitionAsync）"那条会让组卡硬出现的分支。
5. 动画路径修正：`TransitionAsync` 里"是否从列卡起飞"改看 `InStack` 快照（`wasInStack`）——
   应用组成员在舞台上时也有自己的列卡，用"有槽位"当判据会让它凭空从列卡飞过来。

### 二次验证

- 编译：`dotnet build -c Release` **0 错误**。
- `MacDockPrototype.exe --stage selftest` **退出码 0**：
  ```
  set card at=49,1463 288x179 layers=3 icons=3 mean=185.4 sd=90.1 VERDICT setCard=OK
  hit card=1(want 1) stage=-1(want -1) click=(193,721)want=(193,721) ok=True geom=ok
  close badge ... VERDICT closeBadge=OK
  ```
  中间有一轮 `setCard=FAIL`（`sd=27.4`）：查下来是自检样本前后两层都用了深色窗口（对比不足），
  而且"前层铺满卡片"导致组卡和普通卡几乎分不清（`mean=233` / `corner=252`）。
  改成"三层同尺寸错开 + 前层浅色样本"后 `sd=90.1`，层次在像素上可辨。
- 真机动画手感**仍需用户实际最小化一次确认**：我这边只有自检帧和日志，看不到动态过程。

### 三次修正（用户反馈：新建组后同一个应用出现两张缩略图）

**现象**（用户截图）：右键缩略图「新建应用组」后，列里出现两张内容几乎相同的卡 ——
一张是组卡片、一张是该应用自己的卡；而且应用没有跑到主界面和当前应用同屏。

**根因**（两处）：
1. 组卡的出现条件写成了"组不在舞台上"（`!IsGroupOnStage`）。新建组时那个应用还在卡片列里
   （没上舞台），条件立刻成立 → 组卡和成员卡同时出现。而用户要的是"只有最小化才变成应用组"。
2. `JoinSet` 只做了"重排内存里的组对象 + 重画列"，没有任何舞台动作 ——
   所以建组不可能出现"跑到主界面同屏"的效果。

**改动**：
- `IsGroupMinimized(g)`（新增）：组里**每个**窗口都处于系统最小化状态才算"整组最小化"，
  以此区分"被切到别的组"（那是 Parked 到屏幕外，不是最小化）。
- `ComputeSlots`：组卡条件从 `!IsGroupOnStage` 换成 `IsGroupMinimized`。
  于是新建组 / 被切走 → 列里只有成员卡；用户点最小化 → 才多出一张组卡。
- `JoinSet`：建组 / 加入成功之后立刻 `SwitchToSetAsync(g, join: true)` ——
  保留舞台上那一组、目标组作为另一栏，就是手工 Shift+点并排的效果。
  交接动画忙时挂 `_pendingGroupId`，空闲后补做。

**验证**：编译 0 错误；`--stage selftest` 退出码 0（组卡渲染未受影响：
`set card ... layers=3 icons=3 mean=185.4 sd=90.1 VERDICT setCard=OK`）。
真机行为（建组即并排、只有最小化才出现组卡）需要用户实操确认。

### 四次修正（用户第 4 次描述：建组即同屏、两个缩略图都在、最小化收成一个组）

**现象**（fly.log 21:31:02 实录）：右键缩略图选了建组/加组之后，应用没有跑到主界面和当前应用同屏 ——
交接结果是 `toStage=1`；之后连点 chrome / 微信的成员卡三次，每次都是 `member focus … wins=1`（只切单个应用）。
用户要的模型：
> 桌面上有一个应用，右击列里另一个应用 →「新建应用组」→ 它直接上主界面、和当前应用同屏；
> 两个应用**各自的缩略图都留在列里**（右击的不变，原来主界面那个"返回"列里）；
> 两个一起最小化 → 收成**一张组卡**；点组卡两个一起打开；点单独的缩略图只打开那一个。

**根因**（四处）：
1. 建组只把被右击的那个应用放进了组（`AppSets.Join(exe, null)` 建的是"只含它"的组）。
   主界面上那个应用不算组成员：它在列里没有缩略图（"返回不去"），最小化也不跟着收
   （`MinimizeTargets` 只认组内窗口）。
2. 建组后的舞台动作走 `SwitchToSetAsync(join: true)`：整组同属一个组对象时退化成单栏叠放；
   组里有成员没被跟踪时 `AdoptWindow` 之后直接 `return`，交接中断 —— 那扇窗口被下一轮 Tick
   当成新窗口**单独**送上舞台（21:31 就是这样断的）。
3. 三轮修正把组卡条件换成 `IsGroupMinimized` 之后，`MinimizeAsync` 算槽位时窗口还没真的最小化
   （第 4 步才最小化）→ 组卡的槽位不在槽位表里 → "组卡从舞台区域收拢淡入"的代理**永远不产生**，
   组卡要到收尾的静态场景才硬出现（就是用户说的跳跃感，换了条件之后又回来了）。
4. 列里成员卡点一下只切单个应用、Shift+点成员卡没有并排语义 —— 没了组卡就没有办法再并排。

**改动**（`AppSets.cs` / `StageManager.cs`；渲染层和排布几何未动）：
- `AppSets.Create(members)`：一次建齐；`Join` 只用于加入已有组。
- `JoinSetAsync`（原 `JoinSet`）：
  - 新建 = **舞台上正同屏的那几个应用 + 右击的这个**；加入 = 只把右击的并进已有组；
  - 两种情况舞台动作一致 —— `AddToStageAsync`：舞台上原有的按栏原样保留、各自让位，右击的应用
    作为**新的一栏**从列里飞上来，最后把它置前；
  - 菜单项点下去时调度器可能正忙：等空闲（最多 2s）再动；舞台上没有别的应用时不建组，按普通点击处理
    （不再产生"单成员组"）。
- 分栏助手：`ColumnsOfStage`（普通组一栏、应用组一个成员一栏；栏序按屏幕左右；栏内 z 序最高的一扇
  = 活动窗口）、`ColumnsLayout`、`AddToStageAsync`、`SetColumns`、`MemberColumns`。
  `RestageAsync` 改成按现有栏重排；`TickAsync` 的"舞台上少了一栏就铺满"改数栏不数组
  （应用组自己并排时是一个组占几栏，少一个成员也要铺满）。
- `ComputeSlots(minimizing)`：`MinimizeAsync` 把"此刻正在最小化的窗口"传进去 → 收拢淡入重新有人演。
  `HasSetCard`：定义里只剩一个成员的组不出组卡（那张卡和成员自己的卡长得一样）。
- `TransitionAsync`：`prevSlots`（调用方在改组归属之前算好的槽位）+ `appearing`（这次才冒出来的卡
  淡入 —— A 的缩略图"返回"列里就是这一下）+ `closing`（从组卡展开时组卡原地淡出，不再挂到收尾
  才消失）；收尾补抓 appearing 窗口的画面，卡片别停在旧快照上。
- 点击：成员卡 Shift+点 = 并排开关（不在舞台上就作为一栏加进来，在舞台上就只收回它）；
  组卡 Shift+点 = 每个成员一栏加到当前舞台后面。挂起补做区分"点的是组卡还是成员卡"。
- `SwitchToSetAsync`：没被跟踪的成员先还原并**当场接管**（`AdoptSetMembersAsync`），不再中断交接。
- 新窗口判定按成员算（`FreshStacksOnStage`）：组里别的成员在舞台上，不等于新窗口是它的子窗口；
  应用组成员的新窗口上台时，其他成员（含正占着舞台的）收回列里。开启台前调度时前台窗口属于
  应用组 → 只送它那一个成员（以前整组叠进一栏）。

**验证**：
- 编译 0 错误（输出到临时目录 `.probe-appset-20261213/staging`，没打断当时在跑的 Dock）。
- 逻辑自测 `.probe-appset-20261213/harness`：反射驱动真实构建产物里的 `ComputeSlots` /
  `MinimizeTargets` / `ColumnsOfStage` / `AppSets.Create` 等（不开窗口、不写 fly.log；
  测试期间 sets.json 被独占句柄挡住、事后核对一字未变）—— **28 项全过**，覆盖：
  建组后 A 的卡出现在列里、并排中无组卡、最小化目标是整组、最小化那一刻组卡已在槽位表里、
  组卡在成员卡上方、单成员组不出组卡、成员分栏、新窗口按成员判定。
- 没跑 `--stage selftest`：本轮未改 `StageLayer.cs` / `StageLayout.cs`。
- **真机交接未验证**（动画与窗口摆放需要重启正在运行的 Dock）：待用户确认后做。

## 2026-12-12（浮层/HUD 不再被台前调度当成应用界面）

### 修复：听写浮窗在台前调度里变成一张点不开的黑卡
用户反馈：用 VoiceDock（Electron，双击文本框即时听写）时，识别浮窗被台前调度当成一个
独立应用界面缩进缩略图列，它应该跟主界面算同一个应用。

**实测的窗口身份**（`hwnd=0x80D28`，由 `main.cjs:198` 的 `makeDock()` 创建）：
```
cls=Chrome_WidgetWin_1  size=364x190  owner=0x0
ex=0x08000008 [TOPMOST|NOACTIVATE]  title='声舟 · 即时听写'
```
它漏过旧判据的三道关卡：有标题（所以"无标题才算辅助窗"拦不住）、364x190
（"宽<200 或高<120"拦不住）、owner=0（`IsOwnedPopup` 拦不住）。
被接管后抓图是全黑（`mean=5.7` / `white=0.0%`），于是缩略图列里多一张点不开的黑卡。

**改动**：
- `RunningApps.IsOverlayWindow`（新增）：按 Windows shell 判定任务栏按钮的同一套语义识别浮层，
  判据顺序即判据本身 —— ① `WS_EX_APPWINDOW` 最优先（它压过 owner，排后面会把真应用误判成弹窗）；
  ② owner 可见且同进程 = 真对话框；③ `WS_EX_NOACTIVATE` = 贴着屏幕的 HUD。
  刻意**不**拿 `WS_EX_TOOLWINDOW` 当判据：Mini-Code Pro 主窗曾带这个标记，硬排会把它一起丢掉。
- `RunningApps.EnumerateCore` / `AllWindowExes` / `FindWindowsByExe`：三处枚举都接上该判据
  （真正的接管路径是 `Enumerate` → `TryAdoptDiscoveredWin`，只改 `LooksLikeHelper` 修不了这个 bug）。
- `StageManager.Park`：`TOPMOST` 或 `NOACTIVATE` 的浮层一律不搬 —— 挪到屏幕外等于让它凭空消失。
  这是对"判据没覆盖到的新软件"的兜底。
- `CaptureAsync`：命中浮层且抓图全空时**不分配 TexKey**，让 `DiscoverAsync` 按
  "抓不到图的窗口不接管"直接丢掉，连卡片都不建。
  注意不能用"图太黑"当通用判据：哔哩哔哩播放器实测 `mean=3.1 stdev=13.4 white=0.0%`，
  和浮窗（`mean=2.5 stdev=8.6 white=0.0%`）分不开，按图猜必然误杀深色主题应用。
- 日志：浮层会在 fly.log 留 `apps: skip overlay-hud exe=… cls=… size=…`，一眼看出判在哪条。

### 验证
- `probe/OverlayRuleTest.cs`（新增）：6 项判据回归测试，含"APPWINDOW + 有 owner 必须算应用"
  这个顺序问题的核心回归点，当前 6/6 通过。
- `probe/RuleProbe.cs`：把判据跑遍本机全部可见顶层窗口，确认无误伤真实第三方应用窗口
  （只有 MacDock 自己的舞台层、自己的 WPF 宿主窗、Progman 命中，三者都已被既有规则排除）。
- 编译：`dotnet build -c Release` 0 错误。
- **运行时实测**（重启新版本后，VoiceDock 浮窗处于可见状态时）：
  ```
  22:12:24.520 apps: skip overlay-hud exe=VoiceDock.exe cls=Chrome_WidgetWin_1 size=637x333 hwnd=527656
  ```
  hwnd=527656 即 0x80D28 那扇听写浮窗 —— 被新判据拦住。同一 hwnd 在新实例日志里
  **没有任何** `diag-capture` / `close card` / `park` 记录，即不再抓图、不再建卡、不再被挪走。
- 非回归：VoiceDock 主窗（hwnd=3408278）仍照常接管（`inStack=True`、正常参与舞台分配）。
  其抓图 `white=99.9%` 的白底现象在改动前的日志里就存在（旧记录 `white=99.5% stdev=8.2`），
  与本次改动无关。

## 2026-12-11d（提权期间台前调度完全让位；不搬过渡小窗）

### 修复：台前调度模式下装包，UAC 提示不出现
12-11 两次实测（12:59 / 14:38，均开启台前调度）都留下同一个现象：
```
stage: drop hidden window hwnd=14945310 exe=…赚客吧-1.0.7-安装版-Setup.exe
winEvent evt=0x16 hwnd=462660          ← 0.4 秒后，consent 的窗口收到"开始最小化"
```
之后 `consent.exe` 一直挂在后台（几小时后仍在，pid 28316 / 25864），
提示框再没上过屏；用户侧看到的是"点了安装没反应、UAC 弹不出来"。

**已核实的现场**（不靠猜）：
- `consent.exe` 的窗口类是 `$$Secure UAP Dummy Window Class For Interim Dialog`，标题
  「…正在请求你的许可」，被最小化在 `-32000,-32000` —— 提权请求确实发出去了，但提示没显示。
- 事故期间 `OpenInputDesktop` 一直是 Default（不是安全桌面），说明安全桌面切换根本没发生。
- 全量 fly.log（47 万行）里 `device removed` / `Present failed` / `0x887A…` **0 条** ——
  与 GPU/渲染层无关；此前一版分析的"设备丢失导致白屏"是另一个问题。
- 本地三次对照提权（父窗口在屏外 / 已隐藏 / 普通）**都能正常弹 UAC**，
  所以"父窗口停在屏外"本身不是充分原因。

**改动**（不确定是谁最小化的那个窗口，也不需要确定 —— 提权期间让这条路径上再没有我们的手）：
- `StageManager.ElevationHold`（新增）：提权期间台前调度一概不搬窗口、不发现、不交接。
  判据两条：① `Native.IsUserInputDesktop()` 为 false（安全桌面正在占用，最准）；
  ② 出现**新的** `consent.exe` pid（提权请求已发出，覆盖"提示还没上屏"的几百毫秒）。
  ② 有 20 秒上限，且只认没见过的 pid —— 实测 consent 会挂几小时不退，
  写成"只要它在就让位"会到期后重新计时，把台前调度永久挡住。
- `StageManager.Park`：**过渡提示小窗不搬**。NSIS 在请求 UAC 前后会产生一个
  `#32770`、257x74、带 `WS_EX_LAYERED|WS_EX_TRANSPARENT` 的小窗（12-11 实测 hwnd=2494308），
  它当时是**可见**的，所以 12-11c 的"不搬隐藏窗口"挡不住它，照样被停到物理 x=3900。
  新增 `IsTransientPopup`：分层/透明 + 尺寸 ≤640x300 一律不接管搬运。
- `Native`：新增 `OpenInputDesktop`/`CloseDesktop`/`IsUserInputDesktop`/`ConsentProcessIds`。
- 诊断：`fly: skip event-path minimize` 那行补上窗口类名（以前只有 hwnd，
  事后分不清最小化的是应用窗口还是系统提示窗）；让位开始/结束各记一行。
- 自检：`dotnet build -c Release` 通过（0 error）；让位判据与让位结束需在实机上装包复看 fly.log。

## 2026-12-11c（安装包/UAC 窗口被停到屏幕外后就再也看不到）

### 修复：台前调度把"隐藏中的窗口"挪到屏幕外，窗口再显示时停在屏外
12-11 实测（安装包 `赚客吧-1.0.7`，台前调度开启）：
```
12:49:58  hwnd=3083336 vis=1  942,406 503x362  「赚客吧 安装」   ← 窗口正常弹出
12:50:01  hwnd=3083336 vis=0  2229,406（=3900px，台前调度 Park 落点） ← 被挪到屏幕外并隐藏
12:50:01  stage: drop hidden window hwnd=3083336 …               ← 随后被踢出跟踪，卡片点了也回不来
12:50:06  menubar: apps window without exe name=consent pid=26100 ← UAC 对话框其实弹了
```
- `StageManager.Park`：**不再搬已经隐藏的窗口**（`IsWindowVisible == false` 直接跳过）。它本来就不在屏幕上，
  搬走只会在重新显示时留在屏外；NSIS 安装包在解压和 UAC 前后会反复隐藏自己的窗口，正好踩这条。
- `StageManager`：隐藏窗口被踢出跟踪时，**把它自己停过的位置还回去**（`MoveBackOnScreen`，回读校验，
  日志 `stage: un-park dropped window hwnd=… ok=… elevated=…`）。退出跟踪就等于不归它管，不能让它留在屏外。
- 与 12-11b 配套：b 版修的是"接管看不见的窗口、park/rescue 谎报"，c 版修的是"隐藏窗口被挪走后无人归还"。

## 2026-12-11b（台前调度不再接管「看不见」的窗口：安装包点开只剩一张卡片）

### 修复：点 Dock 图标后窗口不出现，屏幕上一片空白只剩卡片
安装包这类两段式程序（NSIS 壳，`asInvoker` 起窗口、之后自己 UAC 重启）在解压阶段窗口是**隐藏**的，
台前调度把"这个 exe 的 1 个窗口"当正常窗口接管并切过去 —— 屏幕上什么都不会出现；同一段时间
Dock/顶栏按 `IsWindowVisible` 采集，也拿不到图标。表现就是"点了没反应、界面根本看不到、只剩下一个卡片"。
- `StageManager.TryHandleDockClick`：组里没有**能看到的窗口**时交回 Dock（新增 `IsOnScreen`：进程还活着、
  `IsWindowVisible`、非最小化、未被 DWM 遮蔽、矩形落在虚拟屏内），日志新增 `onScreen=N` 便于下次核对。
- `StageManager.Park`：搬完**回读矩形**确认真的挪到屏幕外；搬不动（提权窗口被 UIPI 丢弃、自绘/全屏窗拒绝移动）
  就不再标 `Parked=true`，每个窗口记一次 `stage: park failed …（窗口没挪走，按未停靠处理）`。
  以前不看结果就记账，之后交接以为它已经在屏幕外，用户屏幕上却还杵在原地。
- `RunningApps.RescueOffscreenWindows`：提权窗口不再假装搬回来（`rescue: skip elevated …`，交回系统任务栏那条
  不受 UIPI 限制的通道）；普通窗口搬完回读校验，失败记 `rescue: move failed …` 且不计入 moved。
- 依据（12-11 fly.log）：`12:00:42 stage: dock click '…赚客吧-1.0.7-安装版-Setup.exe' -> group 12 wins=1 … iconic=0`
  之后没有任何 restore；`12:20:16 stage: drop hidden window hwnd=3804782 exe=UJem2…Setup.exe`，同一窗口
  `12:20:33` 才变可见（503x362，标题「赚客吧 安装」）；`12:01:09 rescue: total 9 orphan window(s) brought back`
  —— 有 9 个窗口被停在屏幕外 x=3900。

## 2026-12-11a（顶栏后台应用：UAC 提权窗口也能看见、能切换）

### 修复：安装向导等提权窗口在顶栏「后台应用」里消失
`MenuBarPreview.LoadApps` 对每个可见窗口取 `Process.MainModule.FileName` 判重，提权进程（UAC 之后的
安装向导、任务管理器、管理员终端）要 `PROCESS_VM_READ` 才读得到 MainModule，普通权限的 MacDock 必被拒，
`catch` 之后整条窗口被丢掉 —— 用户只能切回系统任务栏才能找到安装界面。
- 读路径逐项降级，任何一项失败都不再丢窗口：先试 `ProcessName` / `MainModule`，失败改用
  `Native.GetProcessPath`（`OpenProcess(QUERY_LIMITED_INFORMATION)` + `QueryFullProcessImageNameW`，
  同一用户的提权进程读得到，托盘枚举和退出流程走的已经是这条）；路径也读不到（系统保护进程）时
  留空 exe 照样进列表，图标退化成首字母块，点击仍能切过去。
- 去重键从「exe 字符串」改成 `exe:<路径>` / `pid:<进程>`：以前读不到 exe 的窗口全落到空字符串上会互相顶掉。
- 点击切换不需要额外改动：`RunningApps.Activate` 早已对提权窗口走 `WM_SYSCOMMAND/SC_RESTORE` 消息通道
  + `SetForegroundWindow`（UIPI 会静默丢掉 ShowWindow）。
- 连 exe 都读不到的窗口每个 pid 记一行 fly.log（`menubar: apps window without exe`），便于以后排查。

## 2026-12-10f（通知中心按时间排序）

### 修复：通知中心不按时间排序
`NotificationService.FetchAsync` 只按 `GetNotificationsAsync` 的返回顺序把通知分到各应用组里，
组内、组间都没排过时间 —— 面板显示的就是 API 的原始顺序，所以新通知可能排在旧通知下面。
- `NotifItem` 新增 `CreatedAt`（原始创建时间，本地时间）；`Time` 仍是由它算出的相对时间文案。
- `NotificationService.SortByTime`：组内新的在前；组按各自最新一条排，最新来通知的应用排最上面；
  时间相同的按 Id 大的在前（Id 单调递增），顺序稳定，面板指纹不会因顺序抖动误判"数据变了"而重建。
- 连带修一处会被排序带偏的地方：横幅原来取 `fresh.TakeLast(2)`，分组改成新的在前之后会弹成最旧的两条，
  现在先按时间正序排再取最后两条（最新的两条，先弹旧的后弹新的）。
- 折叠态分组只显示第一条，排序后显示的是该应用最新的一条（原来是谁排在 API 第一位就显示谁）。
- 自检：`--notif-sort-test`（纯逻辑，合成乱序数据核对组内 / 组间 / 同时间兜底），结果写 fly.log，退出码 0 = 全过。

## 2026-12-10e（1.0.3 发布：桌面图标开关 / 抓图黑名单 / Dock 整条居中 / 设置中心新页）

### 功能
- **桌面图标一键隐藏/显示**（`DesktopIcons.cs`，新增）：只切 `SHELLDLL_DefView` 下 `SysListView32 "FolderView"`
  的可见性（`ShowWindow`），不重启 explorer、不闪屏、不动注册表 `HideIcons`；进程退出时按标记文件
  `desktop-icons-hidden.by-macdock` 恢复自己隐藏过的那一次，用户自己关掉图标的情况不碰。
- **舞台管理器抓图失败黑名单**（`StageManager.cs` / `Native.cs` / `RunningApps.cs`）：同一窗口连续 2 次抓不到图
  就拉黑，60 秒后放一次探测，已销毁窗口每 5 秒清理；`SetWindowDisplayAffinity` 声明防截屏的窗口
  （`WDA_MONITOR` / `WDA_EXCLUDEFROMCAPTURE`，如迅雷悬浮球）直接跳过，不再每 250ms 空转 30~80ms 的抓图。
- **Dock 整条居中**（`DockWindow.xaml.cs`）：`CenterWholeBar=true` 时按整条（含运行中应用）居中，
  任何状态下条中心都在屏幕正中；`false` 仍回到"固定区居中 + DockLeftOffset 左移"。
- **设置中心新增「更新」「关于」页**（`SettingsWindow.xaml` / `.xaml.cs`）：官网入口、个人微信与群二维码
  （从官网加载，换图不用重装）。

### 打包工具链
- `build-installer.ps1` 新增 `-SelfContained`：主程序 / 卸载器 / 安装器三个工程统一自包含
  （缺一个都会让没装运行时的机器卡在那一步），产物命名 `MacDock-Setup-<ver>-full.exe`。
  脚本必须保存为 **UTF-8 with BOM**，否则 PowerShell 5.1 按 GBK 解码中文会报"字符串缺少终止符"。

### 官网：版本号 / 体积 / sha256 改为读 `update.json` 自动渲染
以前这三样硬编码在 `index.html`（4 处 exe 链接、7 处 `data-version`、3 处字节数、5 处 MiB、1 处 hash）、
`join.html`（2 + 2）和 `assets/site.js`，每次发版手工改，漏一处就"官网发旧包"。
- `assets/site.js` 新增 `MANIFEST_URL` + `loadManifest()`：`fetch` OSS 的 `update.json`（`cache: no-store`），
  成功后覆盖 `data-version` / `data-download` / `data-download-text` / `data-size-bytes` / `data-size-mib` / `#sha256Value`；
  `SITE.version`、`SITE.download` 降级为**兜底值**，拉不到就沿用 HTML 里写死的值，页面照常可用。
- `index.html`：体积与字节数套上 `data-size-mib`（5 处）/ `data-size-bytes`（3 处）。
- 复制按钮事件改成幂等（`btn.dataset.bound`），清单回来后 `initSha` 会再跑一次而不重复绑定。
- OSS 桶 `macdock-dl` 配了 CORS（`AllowedOrigin https://macdock.meinb.com`，GET/HEAD），否则浏览器 fetch 被拦。
- 验证方式：临时测试页把静态值故意写成 `9.9.9` / `9.99 MiB` / `1,234` / 64 个 0，浏览器渲染后显示
  `1.0.3` / `10.50 MiB` / `11,012,722 字节` / `5285FF05…C2A8D3`，下载链接指向 `MacDock-Setup-1.0.3.exe`；
  测试页验完即删（404）。**以后发版只更新 OSS 清单，官网自动跟着变。**

### 发布记录（1.0.3）
- OSS `update.json`：version `1.0.3`、size `11,012,722`、sha256 `5285ff05…c2a8d3`（无 BOM）；下载包复算逐字符一致。
- 官网：首页 4 处 exe 链接 + 7 处 `data-version`、`assets/site.js` 的 `version`、`join.html` 2 处全部 1.0.3，
  `sha256Value` 同步；robots / sitemap 200。
- 自包含包 `MacDock-Setup-1.0.3-full.exe`：364,789,409 字节（347.9 MB），payload 246,793,289 字节 / 255 文件，
  含 `coreclr.dll`、`hostfxr.dll`、`clrjit.dll`、`PresentationFramework.dll`、`wpfgfx_cor3.dll`，
  `runtimeconfig.json` 为 `includedFrameworks` 8.0.28。本机启动验证通过；**安装测试未做**（体积大，用户放弃）。

## 2026-12-10d（回退机制修复 + 本地打包版本与发布版本分离）

### 修复：回退机制形同虚设
`Updater.MarkHealthy()` 只要读到 state 就把它标成 `healthy=true`，没校验 state 里记的目标版本是不是**当前这一版**。
真实更新时 `ApplyUpdate` 先写好 state（`healthy=false`），旧进程退出时 `OnExit` 调用 `MarkHealthy`，
于是旧版本把自己标成"健康"，新版本首次启动看到 healthy 就清掉状态 —— 一旦新版起不来，**回退永远不会触发**。
- 证据：修复前日志 `12:02:56.933 1.0.0 运行正常，标记健康` → `12:02:59.156 上一轮已确认健康，清理状态`。
- 修复：`MarkHealthy` 增加 `state.toVersion == 当前版本` 判断。
- 实测两条路径：`toVersion` 写成 1.0.1（≠当前 1.0.0）时，Dock 正常退出后 `healthy` 仍为 **false**；
  写成 1.0.0（=当前）时，健康定时器触发后 `healthy` 变 **true**。

### 版本策略：本地打包与上传版本分离
- `version.txt` 固定 **1.0.0** 作为本地打包版本；上传版本从 **1.0.1** 起递增。
- `build-installer.ps1` 新增 `-Version`：传入时用 `-p:Version` 覆盖三个工程的程序集版本，不改 `version.txt`。
- `publish-update.ps1` 新增 `-Version`，透传给构建脚本；不传则沿用 `version.txt`。

### 实测（真机）
- `build-installer.ps1` → `MacDock-Setup-1.0.0.exe`（10.5 MB），安装后 `DisplayVersion=1.0.0`。
- `publish-update.ps1 -Version 1.0.1` → 线上清单 `version=1.0.1`（无 BOM）、包 `11,003,506` 字节、`sha256=9e6c3e5b…3e26`；
  本机 1.0.0 在真实 OSS 上 `12:02:21.670 已弹出更新横幅 1.0.1`，点横幅 `12:02:34` 下载校验通过，
  点「立即重启更新」后 `setup.log` 记录 `install ok, version=1.0.1` → `launched`，
  注册表 `DisplayVersion=1.0.1`、exe `1.0.1.0`、新进程起来。

## 2026-12-10c（修复：点「立即重启更新」后 Dock 退掉却不再启动）

### 根因
自动更新拉起安装器时用了 `ProcessStartInfo { UseShellExecute = true }`，走 ShellExecute 的进程创建是
**异步**的；调用方拿到 true 后立刻 `Close()` + `Application.Shutdown()` 退出进程，安装器实际没跑起来
（无进程、注册表 `DisplayVersion` 与 exe 都没变）。而 `--silent` 安装器把异常直接 `catch { return 1; }`，
一个字都不留，所以现象就是「点了、界面退掉了、然后什么都没有」。

### 做了什么
- `Updater.ApplyUpdate`：改用 `UseShellExecute = false`（CreateProcess，`Start` 返回时进程真实存在）、
  设置 `WorkingDirectory`、启动后等 400ms 让安装器起步、并校验 `HasExited`/`ExitCode`；
  日志里现在会打出安装器 pid。
- `SetupForm` 的 `--silent` 分支全程写 `%LOCALAPPDATA%\MacDockPrototype\setup.log`（每步 + 任何异常），
  失败不再无声无息。
- `Installer` 解压改为重试：单文件 `ExtractToFile` 撞 `IOException`/`UnauthorizedAccessException`
  会以 250→500→1000→2000ms 重试 4 次。更新场景下旧进程刚被关掉、或杀软正在扫刚落盘的文件，
  第一次解压失败是常态——不重试就会整包安装失败。

### 实测（真机）
- 手动 `--silent` 安装：exit 0，`setup.log` 逐步记录（含「运行中的 MacDock 已关闭」，为此等了约 4.6s）。
- 复现自动更新路径：本地假清单 1.2.2 → 点横幅 → 自动下载 → 点「立即重启更新」，
  `setup.log` 记录 `start … --launch` → `程序文件已解压` → `install ok` → **`launched …MacDockPrototype.exe`**，
  新进程于 11:52:09 / 11:52:14 起来，注册表 `DisplayVersion=1.2.1`、exe 版本 1.2.1.0。

## 2026-12-10b（发现新版自动提示：常驻横幅 + 点击直达下载）

### 做了什么
- **发现新版本时不再静默**：以前只有打开"设置中心 → 关于"才看得到有更新，现在自动检查发现新版会弹一条
  右上角通知横幅（复用 `NotificationBanner`），提示「有新版本 x.y.z」。
- **横幅常驻**：新增 `BannerSpec.Sticky` —— 不启动 5 秒生命计时器，鼠标移开也不开始倒计时，
  只能由用户点正文或 ✕ 关掉。更新提示错过一次要等 6 小时，所以不能像普通通知那样自己滑走。
- **点击直达**：点横幅 → 打开设置中心（已在则激活）→ 自动切到「关于」→ 立刻调用下载，
  不需要用户再找一个按钮点第二次。已经下载好的只刷新界面，露出「立即重启更新」。
- **每版只提示一次**：`AppSettings.LastUpdateNotified` 记下提示过的版本号，
  否则 6 小时一次的自动检查会每 6 小时弹一遍同样的横幅。

### 实测（真机，非推断）
- 编译：`dotnet build -c Release -r win-x64` **0 错误**。
- 触发：本地假清单（1.3.0）指到 127.0.0.1:8899 → `11:33:12 update: 发现新版 1.3.0` →
  `11:33:12.470 update: 已弹出更新横幅`，横幅窗口实测 `388×110` DIP。
- 常驻：两次全屏截图间隔 **18 秒**（生命期只有 5 秒），右上角 17200 个采样点像素**差异 0%**。
- 点击：真实鼠标点击横幅中心 → 设置中心打开并停在「关于」（日志 `settings: layout … navAbout`），
  1.5 秒后 `update: 下载完成并校验通过`（11,001,458 字节，服务端日志有 `GET /MacDock-Setup-1.3.0.exe 200`）。
- 界面状态（UI Automation 读出的实际文字）：`当前版本 / 版本 1.2.0`、`新版本 1.3.0 已下载并校验通过`、
  按钮 `立即重启更新`。

### 已知限制
- 提示记在本机 `settings.json`：换机器/清配置后会重新提示一次同一版本。

## 2026-12-10（发布清单 BOM 缺陷修复 + 1.2.0 正式上 OSS）

### 做了什么
- **修复一个让自动更新整体失效的缺陷**：发布脚本用 `Set-Content -Encoding utf8` 写 `update.json`，
  PowerShell 5.1 会给文件加 UTF-8 BOM（`EF BB BF`），而客户端用 `System.Text.Json` 解析，
  遇到 BOM 直接抛 `'0xEF' is an invalid start of a value` —— 所有客户端都查不到更新，
  而且后台自动检查是静默失败的（只写日志），没人会发现。
  - 发布端：`publish-update.ps1` 改为 `[System.IO.File]::WriteAllText(..., UTF8Encoding($false))`，写无 BOM。
  - 客户端：新增 `Updater.ParseManifest()`，解析前剥掉开头的 `U+FEFF`，一个字节的失误不再废掉整条链路。
- 上传工具就位：`ossutil v1.7.19` 位于 `D:\Toolchains\ossutil`（已在用户 PATH），
  `publish-update.ps1` 一条命令完成 构建 → 算 sha256 → 生成清单 → 上传 → 线上校验。

### 实测（真机）
- 发布 1.2.0：脚本退出码 **0**，脚本自身校验通过（清单 version=1.2.0，安装包大小 10999922）。
- 独立复核：线上 `update.json` 首字节为 `7b`（`{`，**无 BOM**）；对线上包重新下载算
  sha256 = `581a9140…982ce5`，与清单字段**完全一致**。
- BOM 行为用独立 .NET 程序实测：带 BOM 必抛 `JsonException`，剥掉后解析正常。

### 已知限制
- 更新是**全量**：每次升级下载整个安装包（1.2.0 ≈ 10.49 MB）并整包解压覆盖，无差量机制。
  这是有意选择——差量会破坏"整包一次 sha256 校验"和"整目录备份回退"这两条保证。
- 跨版本 1.0.0→1.2.0 直升未实测（历史实测为逐级 1.0.0→1.1.0→1.2.0）。

## 2026-12-09d（自动更新：检测 / 下载 / 安装 / 失败自动回退）

### 做了什么
桌面版从"用户自己去找新安装包"变成"程序自己发现新版并一键更新"，装坏了能自动退回旧版。

- **版本号收敛为单一来源**：新增 `prototype/version.txt` + `Directory.Build.props`，
  主程序 / 安装器 / 卸载器三个工程自动继承同一个版本号。
  原来版本号硬编码在 5 个地方（`build-installer.ps1`、`Installer.cs`、三个 `.csproj`），
  漏改任何一处就会"装完还提示有新版"（无限更新循环）或"永远不提示"。
- **新增 `prototype/Updater.cs`**（约 500 行）：
  - 检查：多清单地址依次尝试，带 `Cache-Control: no-store`；版本比较用 `System.Version`
    而不是字符串（字符串会认为 `1.0.10 < 1.0.9`，更新永远推不动）。
  - 下载：按 `mirrors` 顺序试，任一失败自动换下一个；边下边报进度。
  - 校验：**sha256 必须匹配**，不匹配就删掉换镜像。不校验等于给外部留了一条
    往用户机器塞任意程序的通道。
  - 安装：拉起 `setup.exe --silent --dir "<原目录>" --launch`。
- **安装器新增两个参数**（`SetupForm.cs`）：
  - `--dir`：装回原目录。不带的话永远装到默认路径，改过目录的用户会装出**两份程序**。
  - `--launch`：装完自动启动。不带的话用户会以为 Dock 消失了。
- **回退机制**（`Updater.HandleStartupRollback`，在 `Program.Main` 里、任何 WPF 代码之前执行）：
  更新前把当前安装目录完整备份到 `%LOCALAPPDATA%\MacDockPrototype\backup\<版本>`，
  并写 `update-state.json`（记录 from/to/备份路径/启动次数/是否健康）。
  新版启动时 attempts+1；**连续 2 次没跑起来就自动还原备份**并重新拉起旧版。
  健康判定：窗口显示后跑满 10 秒，或正常退出时置 `healthy=true` —— 这样"用户开了又关"
  不会被误判成"新版起不来"。
- **设置中心新增更新区**（关于页）：显示当前版本、检查更新按钮、下载进度条、
  下载完成后出现"立即重启更新"。状态全部来自 `Updater.Status`，按钮可见性只由状态机决定。
- **启动时机**：延迟 30~120 秒随机首次检查（错峰，且不和冷启动抢 IO），之后每 6 小时一次。
  非安装版（便携版 / 开发运行）直接跳过，避免把开发中的 exe 覆盖掉。
- **新增 `publish-update.ps1`**：一条命令完成 构建 → 算 sha256 → 生成 update.json → 上传 → 校验。
  上传顺序强制"先 exe 后清单"（反过来客户端会拿到 404）。

### 实测（真机，非推断）
- 编译：`dotnet build` **0 错误**。
- 安装器升级：1.0.0 → 1.1.0 → 1.2.0 两次实测，安装器退出码 **0**，
  注册表 `DisplayVersion` 跟随变化，`InstallLocation` **保持不变**（`--dir` 生效），
  `--launch` 自动拉起新进程。
- 版本比较：日志 `update: 已是最新（远端=1.0.0 本地=1.1.0）` —— 低版本不会误触发更新。
- 检测新版：日志 `update: 发现新版 1.2.0（本地 1.1.0）`。
- **回退实测**：构造"新版连续启动失败"场景，日志确认
  `1.1.0 连续 2 次未能正常运行，开始回退到 1.0.0`，
  安装目录出现了只存在于备份里的标记文件（回退前 `False` → 回退后 `True`），
  `update-state.json` 被清理，回退后程序自动重新拉起。
- 设置中心：截图确认版本号、检查更新按钮、状态文案均正确显示。

### 没有做的
- **没有真的往 OSS 传 1.2.0**。本机没有 ossutil，发布脚本走的是 `-SkipUpload` 分支
  （已验证构建、算 hash、生成清单都正确），实际上传需要你手动传两个文件或先配好 ossutil。
- 增量更新没做：每次都是全量 10.45 MB。用户量小的时候可以接受，量大了再说。
- 代码签名没做：安装包没有 Authenticode 签名，靠 HTTPS + sha256 保证完整性。
  要消掉 SmartScreen 提示得买代码签名证书。

## 2026-12-09c（全屏窗口右上角被当成"自绘标题栏最小化按钮"：点击被吞 + 窗口被最小化）

### 根因（fly.log 实测 21:09:22）
- 用户在**全屏** Mini-Code 窗口右上角 (3621,36) 点了一下：
  `minhook: down on custom-min-button hwnd=80743840 ht=1 at=3621,36` → `minhook: intercept minimize hwnd=80743840`。
- 钩子对"自绘标题栏"窗口按几何猜最小化按钮（`TryCustomCaptionRects`：窗口顶部从右往左第 3 个 `46*DPI` 按钮槽）。
  全屏 / 无边全屏窗口根本没有标题栏按钮，但它的窗口矩形 = 整块显示器，于是"右上角三个按钮槽"正好落在应用自己的内容上：
  点一下被吞掉、窗口还被我们最小化；紧接着台前调度把它收进堆叠（`stage: minimized into stack`），
  用户看到的就是"全屏界面点不动"。
- 同一次排查确认**不是**遮挡 / 输入被抢：全屏窗口 ENABLED=True、未 cloaked、无窗口区域、无鼠标捕获，
  `GetGUIThreadInfo` 显示它就是前台且有焦点；系统命中测试在该点返回 HTCLIENT；台前调度那层返回 HTTRANSPARENT；
  同一只鼠标在 Dock 上悬停正常（`tip=` 日志）。把点击直接塞进它的窗口过程（SendMessage WM_LBUTTONDOWN/UP）
  侧栏有反应（截图差异 4823 采样像素）—— 应用自己的点击处理是活的，被吃掉的是系统派发那一步。

### 变更
- `prototype/DockWindow.xaml.cs`
  - 新增 `CoversWholeMonitor(hwnd, rectPx)`：`MonitorFromWindow` + `GetMonitorInfoW` 取显示器矩形，窗口盖住整块显示器（容差 2px）即判为真全屏。
  - `TryCustomCaptionRects` 开头加守卫：全屏窗口直接返回 false（不认标题栏按钮槽），普通 / 最大化窗口照旧。
- `prototype/App.xaml.cs`：新增自检 `--minhook-test`（造一个盖住整块显示器的无边窗口 + 一个 800×600 窗口，问同一个判定）。

### 验证
- 编译：`dotnet build prototype/MacDockPrototype.csproj -c Release -o .probe-banner-20261209` → **0 错误 0 警告**。
- 自检 `--minhook-test`（真机 4K / 175%）：
  - `fullscreen rect=0,0-3840,2160 coversMonitor=True want=True OK`
  - `windowed rect=210,210-1610,1260 coversMonitor=False want=False OK`（普通窗口的几何猜测没被误伤）
  - `fullscreen min-slot point=(3639,35) insideOldZone=True guard=True` —— 正是修复前会被吞的那一下。

### 没有做的
- 没让用户用真实鼠标在全屏应用右上角复测（需要重启开发版后点一下确认）。
- 全屏窗口右上角若**真有**应用自绘的最小化按钮（罕见），现在也不拦了，交回系统默认行为。

## 2026-12-09b（通知横幅 ✕ 被圆角裁掉点不到 + 控制中心「桌面文件」一键隐藏/显示）

### 根因（探针 `.probe-banner-20261209/hit.ps1` / `shoot.ps1`，跑真实 `--banner-test`）
- 三条自检横幅的 ✕ 圆心（窗口内 (20.5, 20.5) DIP）处 `WindowFromPoint` 返回 **`SysListView32`（pid 8328 = explorer 桌面图标列表）**，不是横幅；卡片中心才命中横幅窗口 —— ✕ 那块区域根本不属于横幅。
- 悬停前后截图逐像素比对：**0 像素差异**，✕ 从来没画出来过。
- 原因：✕ 原来挂在 `_root`（Border，`Clip = RectangleGeometry(圆角 16)` 用来裁玻璃底图）里面，17px 圆点用 `-6,-6` 负边距压角：圆心离圆角弧心 **19.1 > 16**，整颗圆心落在圆角外 → 被 Clip 裁掉，也不参与命中测试，点击直接穿透到桌面图标。
- 顺带：窗口比横幅本体大一圈 18 DIP 阴影留白，点在留白上会走 Window 的 `MouseLeftButtonUp`（激活来源应用 + 关横幅），看着像点空却误触。

### 变更
- `prototype/NotificationBanner.cs`
  - 新增 `_host`（Grid，滑入/淡入淡出动画改作用在它上面），`_root` 保留圆角 Clip；关闭按钮 `_close` 改成 `_host` 的直接子元素（20 DIP 圆，圆心压在圆角上，一半在横幅外）—— 整颗圆可见、可点。
  - 悬停整条横幅（窗口级 `MouseEnter`，含阴影留白）就亮出 ✕ 并把描边提亮；✕ 自身悬停变 macOS 红 `#FF5F57`：多条堆叠时一眼看出压着哪一条、点 ✕ 会关哪一条。
  - `IsInsideCard`：只有点在圆角矩形本体里才算"点横幅"，阴影留白 / 圆角外侧不再误触。
- `prototype/DesktopIcons.cs`（新增）：桌面图标列表（`SHELLDLL_DefView` → `SysListView32 "FolderView"`，Progman 与 WorkerW 两条路径都找）用 `ShowWindow` 隐藏/恢复（不重启 explorer、不动壁纸）；隐藏时写 `%LOCALAPPDATA%\MacDockPrototype\desktop-icons-hidden.by-macdock` 标记，退出 / 守护进程只恢复"自己隐藏过的那一次"，用户在桌面右键关掉图标（HKCU `HideIcons=1`）时一律不碰。
- `prototype/MenuBarPreview.cs`：控制中心「只用 MacDock 横幅」下面新增「桌面文件」卡片（图标 + 两行字 + 右侧 macOS 开关，整张卡片可点），副标题永远读真实状态；新增 `GDesktopFiles` 图标。
- `prototype/Native.cs`：补 `FindWindowExW`。
- `prototype/App.xaml.cs` / `prototype/Taskbar.cs`：正常退出与守护进程路径调 `DesktopIcons.RestoreIfHiddenByUs()`；新增自检 `--cc-test <输出目录>`（离屏渲染控制中心 + 真对卡片发一次 `MouseLeftButtonUp`）；补 `using System.Windows.Controls/Input`。

### 验证
- 编译：`dotnet build prototype/MacDockPrototype.csproj -c Release -o .probe-banner-20261209` → **0 错误 0 警告**（临时输出目录，不锁正在运行的实例）。
- 横幅（`--banner-test` + `verify.ps1`）：悬停卡片后 ✕ 圆心 `WindowFromPoint` **命中横幅**（pid 21856）；点击后 banner1 消失、banner2/3 仍在；截图 `v1-hover-card.png`（✕ 完整可见 + 描边提亮）、`v2-hover-close.png`（✕ 变红）。
- 桌面文件（`--cc-test`，走真 C# 代码路径）：`cc-test: card=True sub=已显示 · 点一下隐藏` → 点一次 `deskicons: set visible=False -> now=False hwnd=0x1020E`、副标题变「已隐藏 · 点一下显示」→ 再点 `now=True`、副标题回「已显示」→ `cc-test: VERDICT OK visible=True (before=True)`。截图 `cc-panel.png`（卡片排版）、`desk-1-before.png` / `desk-2-hidden.png`（桌面图标真的消失，2.5 秒后仍隐藏）/ `desk-4-shown.png`（恢复）。

### 没有做的
- 桌面文件只切运行时可见性，**不改** HKCU `HideIcons`：explorer 重启或用户右键切「显示桌面图标」后图标会回来（下次点卡片再隐藏）。要持久化再单独加。
- 没在重启后的正式实例里跑：当前正在运行的 MacDock 还是旧代码，需重启才看到新功能。
- 横幅堆叠间距仍是窗口间 8 DIP（内容间 44 DIP，含上下 18 DIP 阴影留白），本轮没动。
- 多显示器只按主屏算（既有行为）；面板里「蓝牙」副标题被卡片宽度裁掉（既有，未动）。

## 2026-12-09（台前调度切换动画：砍掉"落地后冻着"的那 280ms）

> 用户要求原话：「你看下台前调度模式下的切换动画 还能优化的更舒服么 先分析一下」→「给个完整方案」→「按这个方案改 改之前记得git备份一下」。备份提交 `4f083a0`。

### 根因（fly.log 实测：12-09 08:17–08:48，40 次带入场代理的切换）
- 一次切换 `cost` 中位 **842ms**，其中 `tail` 中位 **447ms**（代理已经盖在真窗口上、画面完全冻结的那一段）。
- 拆开：揭示真窗口到高清重抓完成 **280ms**（192px 轮询中位 90ms + 高清重抓中位 187ms，最慢 632ms）＋ 重抓完成到结束 **145ms**（90ms 淡出 + 两次等帧，40 次里稳定在 128–218ms）。
- 上一轮分析把"等旧组缩略图收敛到 0.3px"的 320ms 当成主因；按时间戳核对后不成立 —— 它和上面那段并行，40 次里只有 1 次超时（`above-idle timeout after 351ms`）。
- 离群：`08:45:57 park=832ms`（无响应窗口的 SetWindowPos 卡住整次交接）、`08:46:01 paint=763ms`（第 7 步在 UI 线程上摆位，Dock 跟着卡）、`08:46:01 tail=1225ms`。

### 变更（prototype/StageManager.cs）
- **埋点**：`stage: transition done` 新增 `poll` / `refresh(cap/up)` / `above1` / `fade` / `frames`；`proxy refreshed` 拆出 `cap=` / `up=`。下次只看日志就能判断该改哪一段。
- **高清重抓减负**：抓图宽度上限 2560 → `ProxyCaptureMaxWidth = 1600`（本机窗口约 1900px 宽，90ms 淡出里放大 1.19 倍看不出软）。
- **"视觉到位"判定**：第一次等过渡层（换层前）改用宽松判定；`WaitEnterDoneAsync` 走的 `EnterDone` 事件同样（见 StageLayer）。
- **收尾少等一帧**：淡出后过渡层只剩旧组代理（和背景层像素一致）与 alpha=0 的入场代理，`UpdateScene(SteadyScene())` 之后直接 `Show(true,false)`，不再等清空帧。
- **卡死窗口兜底**：第 7 步揭示与 2b 的 Fresh 摆位挪到后台并行（`RestoreWindowsAsync`，4 并发）；停靠最多等 `ParkWaitMs=150`，超时后 `ParkRetryDelayMs=400` 后台补停一次（只补仍然 `InStack && !Parked` 且 epoch 没变的）。
- **手感常量**：`EnterOmega=58` / `LeaveOmega=46` / `EnterLeadMs=140` 提成命名常量（本轮数值不变，留作 A/B）。

### 变更（prototype/StageLayer.cs）
- `QuadRt.SettledLoose` + `VisuallySettled()`：还差 ≤1.5px、速度 <15px/s、倾角差 <0.01 即"视觉到位"。只给换层/揭示用；严格阈值（0.3px / 2px/s）不动，悬停推挤、避让、整列重排照旧。
- `AboveSettled(bool loose = false)`；`_enterPending` 的到位检测改用 `SettledLoose`。
- `UploadTexture`：同尺寸且 mip 配置一致时只 `UpdateSubresource`（不再每张都 Drop + CreateTexture2D），像素缓冲改 `ArrayPool<byte>` 复用（原先每张 `new byte[stride*h]`，1900×1380 就是 10MB 大对象）。`TexEntry` 新增 `Mips` 标记，`UploadTextureRaw` 的复用也要求 `!Mips`。
- 新增 `FrameSeq`（已渲染帧数），给"限帧是否值得做"提供读数。

### 验证
- `dotnet build prototype/MacDockPrototype.csproj -c Release -o <临时目录>` → **0 错误 0 警告**。
- 直接 `dotnet build -c Release` 的收尾复制失败：`bin\Release\...\MacDockPrototype.exe` 被正在运行的两个实例锁住（PID 9500 / 23956）——**需要关掉现有实例后重建**，Dock 才会用上新代码。
- 真机切换未测：需要 `--stage on` 后连切 20 次以上，再按新日志的 `poll / refresh / above1 / fade / frames` 判断。

### 没有做的
- 第 5 步"渲染线程限帧"：等 `frames=` 的实测值，帧数接近刷新率就不做。
- 第 6 步曲线 A/B（ω40 / 起飞延迟 100ms）：主观手感，要真机对比。
- 1c"把 192px 轮询并进高清抓图"：常见情况省约 90ms，但慢重绘应用会多花一次大抓图，先不做。
- 收尾补抓（`CaptureAsync(..., tag:"tail")`）是否造成切换后卡顿未测，日志里还没拆耗时。

## 2026-12-08f（微信卡片空白：收尾补抓抓到屏幕外的白帧顶掉卡片图 —— 已修）

### 背景
- 用户反馈台前调度下微信卡片约 1 秒后变白；同事给的假设是「`TransitionAsync` 收尾补抓用屏幕外的白帧顶掉了卡片好图，给 `WS_POPUP` 窗口加过滤」。

### 根因（fly.log 实测）
- 17:52:57 / 17:52:58 同一次切换，微信 `hwnd=394246`：
  - `parked=False`（在舞台）`tag=tail`：1912x1393 mean=233.2 stdev=39.2 white=93.4% —— 有内容；
  - `parked=True`（停到屏幕外）`tag=tail`：1890x1382 mean=254.6 **stdev=9.1 white=99.8%** —— 近乎纯白。
- `IsUnusableShot` 只在 stdev<2 时拦纯色，9.1 能通过 → 白帧被上传，顶掉卡片原来那张有内容的图；时间点正好是交接结束后的补抓。
- 同一次切换里另外两个窗口 parked 补抓正常（Mini-Code Pro stdev 36.0 / 38.5，另一个 30.3）——只有微信这类 Qt 自绘边框窗口在屏幕外被 DWM 合成成白底。
- 上一轮"实测否定"是探针方法偏差：用 960 宽 + 移到 (-4000,-4000) 抓，实际场景是 1890 宽（接近窗口原尺寸）+ 停到屏幕右侧（x=3900）；缩放链缓存的 960 宽副本仍保留内容，所以没复现。

### 变更
- `StageManager.CaptureAsync` 上传前判白：`w.Parked && (stdev < 15 || white > 99%)` 的图**不上传**，保留旧纹理，日志记 `BLANK-KEEP-OLD`。其他窗口（含 parked 但抓到内容的）照旧刷新。
- 新增 `diag-capture` 诊断：每张要上传的图记 hwnd / tag / hiRes / tex / parked / inStack / iconic / 尺寸 / mean / stdev / white%；抓图失败也记 `FAILED`（原来失败是静默的）；纹理 key→hwnd 记账，两窗口共用一个 key 时带 `dup-with`。`dump-capture.flag` 存在时另存 PNG（诊断用，默认不开）。

### 验证
- `dotnet build -c Release` → 0 错误 19 警告（既有）。
- 真机 17:52:58.871 一次真实切换命中：`diag-capture: hwnd=394246 tag=tail BLANK-KEEP-OLD parked=True size=1890x1382 mean=254.6 stdev=9.1 white=99.8%`；同批 Mini-Code Pro / 另一窗口正常上传（stdev 36.5 / 37.4）。

### 没有做的
- 卡片人眼效果没逐帧截图确认（开台前调度会收走用户正在用的对话窗口），留给用户复现确认。
- `WS_POPUP` 过滤没采纳（改用抓图判据，覆盖面更广、不依赖窗口样式）。
- `_nextTex++` 并发撞号没改（本轮日志没出现真撞号；17:52 那次 `dup-with` 是诊断顺序 bug 造成的假阳性，已修）。
- 切换桌面时"先出现完整窗口再变缩略图"的问题仍排在下一步。

## 2026-12-08e（切桌面"第一次乱"：纹理复用 + 启用时等盖子就绪 + 发现路径边解除边抓）

> 用户反馈：「现在其实也还行，只是第一次切换到时候会乱一点」。

### 根因（fly.log 实测）
- 每次切换收尾 `ExitCoverAsync` 都 `DropTexture(CoverTexKey)`，下次切要重建 4K 纹理：tex 上传在 22/25ms 与 71/93/95/120/167/390ms 之间跳，重建那几次正压在"盖子必须抢在系统动画前上屏"的关键路径上，盖子晚到就露出 1–2 帧新桌面窗口。
- 开启台前调度时没有等快照/纹理就绪就亮舞台：首帧抓屏 78–94ms + 首次上传 199–239ms，这半秒内切桌面没有盖子，直接硬切。
- 切到没去过的桌面要现场枚举 + 等"全部"窗口解除遮蔽再一起抓图：各窗口解除时刻能差几百毫秒（探针日志 round2 实测最后一扇 +470ms），等在最后一扇上等于白等。

### 变更
- `StageLayer.UploadTextureRaw`：同尺寸纹理直接复用，只 `UpdateSubresource`；不再每次 `DropLocked` + `CreateTexture2D`。
- `StageManager.ExitCoverAsync` / `EndCover`：不再 `DropTexture(CoverTexKey)`，纹理留给下次复用。
- `StageManager.WarmCoverTexture` → `WarmCoverTextureAsync`（返回 Task，`finally` 里必定 Release 抓屏）+ 新增 `WaitCoverReadyAsync(700)`：舞台亮出来之前先等"至少一帧快照 + 纹理预热完成"，等不到也不阻塞。
- `StageCover.TryTake`：返回 false（还没抓到帧）时恢复 `_paused` —— 旧实现一次失败就把抓屏永久停掉、盖子静默失效；新增 `HasFrame`。
- `StageManager.DiscoverOnDesktopAsync`：把"等全部解除遮蔽再一起抓"改成边解除边抓（先解除的先抓），400ms 兜底不变。

### 验证（真机，12:23–12:24）
- 编译：`dotnet build -c Release` → **0 错误 19 警告**（与改动前一致）。
- 启用：`cover texture warmed 3840x2160 in 20ms`（原 51/199/239ms）。
- 第一次切（右）：`cover on tex=25ms copies=5` → `covered dir=1 restored=False hold=931ms`。
- 切回（左）：`cover on tex=26ms` → `covered dir=-1 restored=True hold=435ms`。
- 每次切换的 tex 都落在 25–26ms，原先 71–390ms 的波动消失。

### 已知限制
- 第一次切到没去过的桌面仍要 931ms：抓图 + 摆位本身占大头，本次没动"预发现"。
- C 探针（验证"切到指定桌面是否无动画"）未完成：本机是 Windows 10 22H2（19045），而依据（SylphyHornPlusWin11 #40、ViVeTool 特性开关）都来自 Win11；`raw.githubusercontent.com` / `cdn.jsdelivr.net` 均不可达，只拿到 `CLSID_ImmersiveShell = {C2F03A33-21F5-47FA-B4BB-156362A2F239}`，缺 `SID/IID_VirtualDesktopManagerInternal`，写不出可靠的 `SwitchDesktop` 调用。
- 未验证：多显示器、连续快速切换、最终画面观感。

## 2026-12-08d（切桌面盖子：用切换前的整屏快照盖住系统动画，新布局摆好再滑走淡出）

> 用户反馈原话：「切换缩略图变成另外一个界面缩略图 主界面也变 总是很跳跃 你可有啥好办法」。
> 原计划是"趁新桌面窗口还遮蔽着先摆好"（方案 A），探针实测后该前提不成立，改为盖子方案。

### 探针实测（`.probe-cloak-20261208/probe.log`、`kin.log`）
- 新桌面的窗口在旧桌面被遮蔽后 **10–19ms 就解除遮蔽**，并按它们原来的位置画出来 —— 没有"用户看不见"的窗口可以偷摆。
- 系统切换动画约 **670ms**：旧桌面约 200ms 内滑出；新桌面窗口 0ms 起在原位可见，约 150ms 起从另一侧滑入；往回切方向相反。
- 按桌面 id 能找到并量到遮蔽中的窗口，`SetWindowPos` 生效且位置保持；但挪动发生在动画里就是一次瞬移。
- z 序最靠上的窗口，两轮（第一次去 / 回到去过的桌面）都等于切换后的前台窗口。

### 变更
- `prototype/StageCover.cs`（新增）：后台每 1 秒用 GDI BitBlt 抓一张整屏（双缓冲）。切换瞬间 `TryTake` 交出"切换之前就抓完的那一帧"并暂停抓屏。
- `prototype/StageManager.cs`：
  - `OnAnyCloaked` 订阅原始遮蔽信号（不等 Dock 侧 150ms 去抖），确认桌面变了就 `RunCoveredSwitchAsync`；
  - 盖子先盖上，正在演的交接动画在盖子下面收完（最多等 3 秒，超时撤盖子走原排队刷新，不硬闯）；
  - `DesktopSwitchCoveredCore`：去过的桌面零重排；没来过的桌面按桌面 id 发现（`DiscoverOnDesktopAsync`）→ 等解除遮蔽 → 抓图（失败再试一次）→ 并行把窗口摆到位；
  - `ExitCoverAsync`：盖子 + 旧卡片顺着切换方向滑出屏宽 8% 并淡出 260ms；
  - 舞台组判定：前台窗口不在其中时用 z 序最靠上的那扇；盖子纹理开启时预热（首张上传 189ms → 之后 10–21ms）；
  - 收尾后复核当前桌面，变了就再来一轮（上限 3 次）。
- `prototype/StageLayer.cs`：`UploadTextureRaw`（指针直传，不走 WPF 格式转换）、`CurrentScene`、`RaiseFly`、`SetPinnedAbove` / `HoldFly`（盖子期间任何流程换场景 / 收尾都不会把盖子挤掉或把过渡层关掉）。
- `prototype/VirtualDesktop.cs`：`AnyCloaked` 原始事件、`IsCloaked` 公开、`TryGetWindowDesktopId`、`TryGetDesktopOrder`（读注册表 `VirtualDesktopIDs`，定滑动方向）。
- `prototype/RunningApps.cs`：`EnumerateOnDesktop(desktopId)`，按桌面 id 枚举、遮蔽中的窗口也收。

### 验证
- 编译：`dotnet build prototype/MacDockPrototype.csproj -c Release` → **0 错误 19 警告**（与改动前一致）。
- 真机（开发版）：fly.log 11:51 两次切换都盖上盖子 —— `cover texture warmed 3840x2160 in 51ms`、
  `cover on 3840x2160 tex=10ms copies=4` → `covered dir=1 restored=False groups=2 wins=2`；
  切回 `tex=21ms copies=1` → `covered dir=-1 restored=True groups=4 wins=4 hold=417ms`（含 340ms 淡出）。
- 画面：桌面复制（DXGI）在本机只出黑帧（GDI 对照有内容、无锁屏），改用过渡层 backbuffer 临时回读验证（验证后已删除该调试代码）：
  盖子里是完整的旧桌面（顶栏、Dock 图标都在），旧卡片补画在卡片列位置，退场帧是"滑出 + 变淡"。
  回读查出并修掉两个问题：盖子期间推场景会把盖子挤掉；盖子区域依赖工作区（会盖住 Dock 条）。

### 代价与已知限制
- 周期抓屏：整屏 BitBlt 本机实测 78–94ms/次，每秒一次、后台线程，台前调度开着时约占单核 8–9%（`StageCover.IntervalMs` 可调）。
- 盖子需要快照：开启台前调度后的第一秒内没有快照，切桌面会退回原来的硬切路径。
- 台前调度正忙超过 3 秒时切桌面：撤盖子走原路径。
- 盖子在遮蔽事件后约 10–35ms 盖上，之前可能有 1–2 帧新桌面窗口在原位露出。
- 未验证：最终合成画面的观感（需要用户实际切几次确认）；快速连续切桌面；多显示器。

## 2026-12-08c（切桌面一次性成型：去掉"缩略图先变、窗口再从缩略图切出来"的两段跳跃）

> 用户反馈原话：「切换是这样子 会有个切换的过程 就是 到那边 缩略图变成本桌面的 然后还有有个桌面窗口从缩略图切出来 会有明显的跳跃现象」。

### 根因
1. `DesktopSwitchRefreshCore` 切到"还没来过的桌面"时，`DiscoverAsync` 发现窗口后调用
   `SyncFreshAsync` → `TransitionAsync`：新发现窗口的 `InStack` 一律是 true，卡片列先按
   "所有窗口都在列里"排出来（第一段），再把前台组从卡片槽位飞上舞台、整列重排（第二段）。
2. `TransitionAsync` 的 `toStack` 只收 `!InStack` 的窗口，刚发现的窗口一个都不收 ——
   别的组的真窗口留在新桌面上，卡片和真窗口同时存在（主分支 12-08b 修过的第 5 条洞）。

### 变更（全部在 prototype/StageManager.cs）
- 新增 `ApplyDesktopLayoutInstantAsync(fresh)`：定前台组 → 刷新真实矩形 → 记账 `InStack` →
  真窗口按舞台矩形 `RestoreWindowTo`、别组窗口 `Park` 到屏幕外 → `PushScene` 一次推到位 → `AnchorBack`。
- `DesktopSwitchRefreshCore` 与 `DesktopSwitchLegacyCore` 改用它，并把 `_layer.Show` 移到布局之后
  （`Show(true, false)`）：不再先露旧场景，也不再演交接动画。
- 别组窗口的 `toStack` 不再用 `!InStack` 筛。
- 第二轮（用户要求"切过去先让桌面和缩略图变空、再显示"）：瞬时布局里先把**全部**真窗口 `Park` 到屏幕外
  （桌面瞬间空），再显示卡片列并等一帧画完（`WaitForSceneAsync`），最后才把前台组摆上舞台 ——
  前台窗口直接出现在最终位置，不再"从系统原位跳到舞台"被看见。

### 验证
- 编译：`dotnet build prototype/MacDockPrototype.csproj -c Release` → **0 错误 19 警告**（与改动前一致）。
- 未验证（要真机跑）：实际切桌面观感（空屏 → 卡片列 → 舞台窗口出现的节奏是否舒服）；
  回到已存档桌面是否仍是零重排。

## 2026-12-08b（切桌面：按桌面 id 判归属 / 最小化卡片跟着桌面回来 / 隐藏会自愈）

> 用户反馈原话：「切换桌面显示页不对 切回来 之前桌面台前调度反而消失了 看下原因」→「帮我改好」。

### 根因（12-08 那一版留下的四个洞）
1. **刷新会跨过下一次切换**：`OnDesktopSwitched` 动画忙时只记一个布尔 `_desktopSwitchQueued`，核心流程也没有"开始时在哪个桌面"的复核。
   fly.log 23:51:37.054 切到 788388d8 → 37.767 才撤旧（晚 713ms）→ 38.725 用户已切回 → 39.706 那一轮才推场景（`groups=5`）→ 40.119 才纠成 4。
   中间 1.6 秒屏上是两个桌面混着的卡。
2. **按 cloak 判归属**：`IsWindowOnCurrentDesktop` 没被遮蔽就直接算"在当前桌面"，而项目自己在 `RunningApps.Enumerate` 注释里写明
   "别的桌面的窗口有的不是 cloaked —— 最小化窗口、部分自绘窗口"。这些窗口第 1 步不撤、Tick 也不按桌面清，卡片一直留在新桌面。
3. **最小化窗口撤掉就回不来**：撤窗口时不还原最小化的（`!IsIconic` 守卫）并直接删跟踪，而发现逻辑永远跳过最小化窗口 ——
   台前调度本来就会把窗口最小化进卡片列，切走一次这些卡片就永久消失；那个桌面全是最小化窗口时 `_wins` 为空 → 整个图层隐藏。
4. **空桌面判得太早、隐藏后不自愈**：只重试 4×40ms≈160ms，DWM 解除遮蔽实测 570ms+（同日志里 Dock 侧 +31/+78/+125/+171ms 全 0 个窗口）；
   隐藏之后只有"再切桌面 / 退出全屏 / 交接动画"会显示，Tick 里 `PushScene` 只换场景、不 `Show(true)`。
5. **切过去后"卡片在、真窗口也在"**：`DiscoverAsync` 建新窗口时一律先标 `InStack = true`，而 `SyncFreshAsync` 收 `toStack`
   只认 `!InStack` —— 切桌面后一次发现多扇窗口，除前台组以外的窗口既不在 `toStage` 也不在 `toStack`，
   **没人把它们挪到屏幕外**。fly.log 10:07:00.715 实录：`refreshed groups=3 wins=3` 之后紧接 `transition done toStack=0 toStage=1`
   （3 个窗口只搬了 1 个上舞台）。用户看到的就是"缩略图还显示，桌面上却有两个界面"。

### 变更（全部在 prototype/StageManager.cs）
- `DesktopSwitchRefreshCore`：
  - 归属判定改成**桌面 id 比较**（`TryGetCurrentDesktopId(forceRefresh:true)` + `IsWindowOnDesktopId`），读不到 id 才退回原来的 cloak 判断；
  - 撤完立刻 `PushScene(null)`（旧场景里那些卡的纹理已释放，留着就是几张空卡）；
  - 发现阶段：过渡期（`!VirtualDesktop.InTransition`）结束且 ≥450ms 才算"真的空"，硬上限 2.5 秒；
  - 每次发现后复核桌面 id，变了就整轮作废 + `_desktopSwitchQueued` 重排（连续作废上限 6 次，防注册表读数抖动死循环）；
  - 日志补 `waited=` / `stashed=` / `back=`。
- 新增 `_offDesktop`（≤16 条，存 pid 防 HWND 复用）：切走时被最小化的窗口存起来、**纹理不释放**，回到这个桌面时
  `ReAdoptOffDesktop` 原样接回卡片列；销毁 / 在别的桌面还原 / 被 ✕ 掉的放掉纹理。
- 新增 `SyncDesktopMembership()`（Tick 每轮，过渡期内跳过）：按桌面 id 兜底撤掉不属于当前桌面的窗口 + 接回存着的；
  `PruneOffDesktop()` 清存着的死窗口。
- `DiscoverAsync` 加桌面 id 过滤（读不到当前桌面 id 时不过滤，保持原行为）。
- 隐藏自愈：`HideStageLayers` 记 `_layersHidden`，Tick 空闲时"藏着但列里有卡片"就 `RevealStageLayers()`。
- 撤窗口还原改用 `WindowRectFor`（`OrigPx` 是 DWM 可见矩形，直接当窗口矩形用会小一圈、偏右）。
- `RestoreAllInstantly` 一并清 `_offDesktop` 的纹理和 `_layersHidden`。
- **补第 5 条**：新增 `StackWinStillOnScreen(w)`（在卡片列里、但真窗口没停到屏幕外也没最小化）；
  `SyncFreshAsync` 与 `SwitchToGroupAsync` 的 `toStack` 现在都把它收进来 —— 切桌面后别的组的新窗口
  会演"从原位飞进卡片列"并真的被挪到屏幕外，不再留一个真窗口在桌面上。`SwitchToGroupAsync` 里额外排除
  `toStage` 成员，避免同一扇窗口既被挪走又被摆上舞台。

### 验证
- 编译：`dotnet build prototype/MacDockPrototype.csproj -c Release` → **0 错误 18 警告**（改动前也是 18 警告，未新增）；
  补第 5 条后增量编译 0 错误 0 警告。
- 真机（开发版 `dotnet run`，dll 10:10:28 晚于源码 10:10:00）：切桌面后日志出现 `toStack=2 toStage=1`
  （10:13:15.399，修复前同一场景是 `toStack=0 toStage=1`，另外 2 扇窗口留在屏幕上）——
  即"卡片在、真窗口也在"已不再出现。
- 未验证（要真机跑）：切桌面后的实际观感；最小化卡片跟着桌面来回；空桌面隐藏的时机
  （从 160ms 放宽到"过渡期结束 ≈600ms"，空桌面会多停约 0.5 秒才消失，这是有意的取舍）。
  真机看 fly.log 应出现 `desktop switched -> dropped N ... (stashed S, back B)`、`tick synced desktop membership`、
  `desktop changed during refresh -> requeued`、`layers revealed` 这几类新行。

## 2026-12-08（台前调度跟着虚拟桌面走：切桌面显示当前桌面的卡片列，空桌面整个隐藏）

> 用户反馈原话：「打开台前调度的时候 切换桌面 应该显示当前桌面台前调度界面 如果当前没有打开的软件界面 就不显示 你看下」。

### 根因
- `DockWindow.ApplyDesktopSwitchAsync`（切虚拟桌面的事务）只刷新 Dock 列表，**从不通知 `StageManager`**。
  台前调度的 `_wins`/`_groups` 还记着旧桌面的窗口，缩略图列原样留在界面上；
  新桌面没有窗口时，台前调度界面也不隐藏（用户看到的"切过去还是旧桌面那一列"）。

### 变更
- `StageManager.OnDesktopSwitched()`（新入口，`DockWindow` 切桌面事务里调用）：
  - 撤掉"不在当前桌面"的窗口：被我们停到屏幕外/舞台上的还原回 `OrigPx`、释放纹理、退出跟踪；
  - 重新发现当前桌面的窗口（DWM 解除遮蔽有延迟，空结果 40ms 重试最多 4 次，对齐 Dock 的重试节奏）；
  - **当前桌面没有任何打开的软件界面 → 整个台前调度图层隐藏**（`HideStageLayers`）；
  - 有窗口 → 正常走"新窗口上台"交接。
- 忙时挂起：交接动画进行中收到切桌面信号先记 `_desktopSwitchQueued`，`TickAsync` 空闲那一轮补做。
- `Resume()`（退出全屏）后也触发一次 `OnDesktopSwitched()`：覆盖"全屏期间切过桌面"的情况。
- `DockWindow.ApplyDesktopSwitchAsync` 开头调用 `_stage?.OnDesktopSwitched()`。

### 验证
- 编译：`dotnet build` → **0 错误 19 警告**（与改动前一致，未新增警告）。
- 未验证（要真机跑）：切桌面后的实际观感、空桌面隐藏/切回恢复的流畅度。

## 2026-12-07g（跳转列表索引落盘缓存 + 拆掉 UI 线程同步重建）

> 用户反馈原话：「现在又好点了 你看看 还有其他可以优化的么」。

### 问题（实测数据）
- `jumplist: indexed` 在 fly.log 里 109 次采样：**中位 855ms、超过 20 秒的 18 次、最坏 59,846ms**。
  每次开机冷启动那一次基本必然中招，扫描期间把整机 I/O 拖满，界面跟着卡
  （21:14 那次日志里 65.8 秒没有 UI 心跳）。
- 扫描量 2319 个文件 / 9.4MB，其中 **2195 个文件内容指向 msedge.exe**（自动化 profile 留下的），
  真正有价值的只有 127 个。所以"只扫最近 30 天"这种过滤无效：848 个里 794 个仍是 edge 垃圾，
  还会漏掉 73 个真实文件。
- `JumpLists.ForExe` 原来是 `_index ?? BuildIndex()`，而右键菜单在 **UI 线程** 上调用它：
  索引还没建好时右键，会在 UI 线程同步重跑一遍全量扫描，把 Dock 冻住几十秒。

### 做法
- **落盘缓存**（`%LOCALAPPDATA%\MacDockPrototype\jumplist-index.bin`）：
  存每个文件的 (名字, 大小, 修改时间) 和解析出的条目（含 Clean 标记）。
  下次启动只读目录元数据（`DirectoryInfo.GetFiles` 走目录项、不打开文件）做 diff，
  只有新增或变过的文件才重新解析；合并规则（anyClean / Score / MaxItemsPerExe）原样保留。
- **缓存安全**：magic + 版本号校验，损坏 / 版本不符 / 读取异常一律退回全量扫；
  写入走临时文件再 `File.Move(overwrite)`，中途被杀不会留下半个坏缓存。
- **拆掉 UI 线程同步重建**：索引未就绪时 `ForExe` 直接返回空并触发后台构建，
  不再同步 `BuildIndex()`。右键菜单本来就有"没有跳转列表就静默跳过、只显示自带项"的分支，行为不变。
- **首次冷扫降优先级**：`StartIndex` 由 `Task.Run` 改为 `ThreadPriority.BelowNormal` 的后台线程，
  别和登录期的其它启动项抢 CPU。

### 验证
- 编译：`dotnet build prototype/MacDockPrototype.csproj -c Release` → **0 错误 18 警告**（与改动前一致）。
- 未验证（要真机跑）：缓存首次写入与第二次命中的实际耗时、右键菜单在索引未就绪时的表现。
  重启后看 fly.log：第一次应是 `jumplist: indexed 2319 files (2319 parsed, 0 cached)`，
  之后再启动应变成 `(0 parsed, 2319 cached)`，目标耗时 < 1 秒。

## 2026-12-07f（开机自启改成"登录时"计划任务：绕开 Run 键约 10 秒排队，登录时不做过渡动画）

> 用户要求原话：「我感觉我这个软件每次开机 半天才能出来 怎么让他开机最快速度出来 替换原生的任务栏呢」。

### 做法
- **自启方式**（`AutoStart.cs` 整份替换）：优先注册"用户登录时"计划任务（延迟 0、`Priority=4`、不勾最高权限、
  不受电池 / 72 小时限制），失败自动退回原来的 `HKCU\...\Run`。任务名带用户 SID。启动路径上只读注册表，
  建任务丢到后台。
  - `Sync()`：任务已注册时顺手删掉残留 Run 键（否则每次开机两个进程抢单例锁，赢的可能是走慢路径的那个）；
    手动启动时后台核实任务还在不在（"已注册"标记会漂移）；失败重试有上限（3 次），登录启动不重试。
  - `Set(false)`：无条件删任务（标记丢了但任务还在时，关开关 / 卸载后它照样自启）。
- **登录自启的快速接管**（`DockWindow.QuickTakeoverAtLogon`）：计划任务可能比 Explorer 的任务栏还早，
  所以 Dock 先在屏幕外建好，等任务栏就绪（`ShellReady.WaitForTaskbarAsync`，40ms 轮询）立刻接管；
  不播"任务栏滑走 + Dock 浮入"的过渡（开机时用户没在看桌面）。守护进程推迟 2 秒再起。
- **Explorer 重启后重新接管**（`ShellReady.WatchTaskbarCreated`）：监听 `TaskbarCreated`，
  立刻 / 400ms / 1200ms 各接管一次（只隐藏一次会被 Explorer 随后的"显示"盖回去），
  隐藏前重截任务栏（退出动画要用），AppBar 标志清一次再重注册。
- **登录路径上的顺序**（`App.OnStartup`）：菜单栏 / 托盘 / 自启对齐改到接管完成之后再起
  （`DockWindow.CompanionsStarter` + 45 秒兜底），免得顶在"任务栏就绪 → Dock 就位"前面。
- **探针**（`StartupTrace.cs`）：fly.log 里搜 `startup:`，有 `processStart→Main`、
  `explorerStart→processStart`（后台线程算）、各里程碑毫秒数。顺带把优先级拉回"正常"
  （任务计划程序默认低于正常，子进程会继承）。
- **安装器**：两个安装器都不再直接写 Run 键，改成跑主程序的 `--install-autostart` / `--remove-autostart`
  （`installer.nsi`、`MacDockSetup/Installer.cs`、`MacDockUninstall/Program.cs`）。
- **设置页**：开关自启改成后台跑 schtasks，不卡 UI 线程。

### 验证
- 编译（都编到临时输出目录，避开正在运行的 exe 文件锁）：
  - `dotnet build prototype/MacDockPrototype.csproj -c Release` → **0 错误 18 警告**
    （警告条数与改动前一致，全部来自既有文件）。
  - `MacDockSetup` / `MacDockUninstall` → 0 错误 0 警告。
- 计划任务 XML：在本机**非提权**（`IsAdmin=False`）用 `schtasks /Create /XML` 建 `MacDockReviewTest` → 成功；
  读回 `Priority=4`、`DisallowStartIfOnBatteries=False`、`StopIfGoingOnBatteries=False`、
  `ExecutionTimeLimit=PT0S`、`RunLevel=Limited`；随后删除并复查已不存在。
  （仓库里的 XML 模板与送测版本逐字一致。）
- 未验证（要重启才能看）：登录任务是否真比 Run 键快、接管时序、Explorer 重启后的重新接管。
  重启后看 fly.log：`startup: explorer gap explorerStart→processStart=` 用 Run 键时通常 ≥ 10000ms，
  换任务后应接近 0；`taskbar ready` → `taskbar hidden, dock in place` 应是几十毫秒。

## 2026-12-07e（台前调度缩略图右上角 ✕：移到角上才出现，点击关窗并撤卡）

> 用户要求原话：「台前调度缩略图右上角加个x 但是平时不显示 要鼠标移动到右上角那个位置才会显示
> 点击就缩略图从那里移除并且关掉对应的窗口」。

### 做法
卡片是 GPU 画的（不是 WPF 控件），所以 ✕ 是一张贴图 quad，贴在卡片同一套透视变换上：

- **贴图**（`StageManager.CloseGlyph`）：96px 的"圆底 + 白叉"，直接算像素（1px 抗锯齿）。
  常态是半透明黑底（压在缩略图上够醒目、又不抢画面），`Hot` 版是 macOS 的 `#FF5F57`。
  整列共用两张，开启台前调度时上传一次（`EnsureCloseGlyphs`），关闭时随其它纹理一起释放。
- **显隐**（`StageLayer.UpdateCloseBadges`）：指针离 ✕ 中心 0.95×边长以内才淡入
  （指数趋近，约 100ms），移开淡出。**已显示时判定半径放大到 1.9×**：悬停会把卡片放大 12%、
  ✕ 跟着角一起外移，用同一个半径会来回跳，表现成 ✕ 一闪一闪。
- **几何**（`CloseBadgeGeometry`，绘制/悬停/命中/自检共用一处）：✕ 直径按 DIP 定（19 DIP，
  卡片宽只有 108~252 DIP，比例会让小卡上的 ✕ 细到点不中），位置贴当帧显示矩形的右上角、
  内缩 0.42×边长。之所以按"放大后的角"，是因为用户看到的就是放大后的角。
- **点击**：`WM_LBUTTONDOWN` 里**先判 ✕ 再判卡片**（✕ 压在卡片内部，不先判就会变成"切换到这个窗口"）。
  只有淡入过半的 ✕ 进命中表，鼠标扫过角落那一下不会误关窗口。
- **关窗**（`StageManager.OnCardCloseRequested`）：卡片先从列里撤掉（其余卡弹簧滑到位），
  再 `WM_CLOSE`（和点窗口自己的关闭按钮一致，有未保存内容照样弹确认，不做 TerminateProcess）。
  两个必须照顾的现实：
  1. 卡片里的窗口多半被我们停到了屏幕外。若直接关，应用弹的「未保存」确认框会跟着 owner
     出现在屏幕外 —— 用户既看不到也点不到。所以**先把窗口摆回原位再关**（代价是闪一下）。
  2. Electron 系常把 WM_CLOSE 当"隐藏窗口"甚至不理。所以记进 `_closedWins`，发现逻辑不再
     把它抓回来变成卡片（否则就是"点了叉，缩略图又冒出来"）；1500ms 宽限期后若它仍可见、
     未最小化、在屏幕内（= 用户点了「未保存」的取消），放开记录重新接管。

### 验证
- 编译：`dotnet build prototype/MacDockPrototype.csproj -c Release` → **0 错误 18 警告**
  （警告全是既有文件的可空性/未使用字段告警，条数与改动前一致）。
- 自检：`--stage selftest` 扩展了 ✕ 的验收，**退出码 0**，日志（fly.log）：
  ```
  stage selftest: close badge at=(306,662) corner dx=31 dy=31 inCorner=True
    idleHit=0(want 0) shownHit=10(want 10) click=10(want 10)
    cardClicksOnBadge=0(want 0) gone=True VERDICT closeBadge=OK
  ```
  即：指针在卡片中间时 ✕ 不出现且点不到（idleHit=0）→ 移到角上淡入后命中该卡（shownHit=10）
  → 点它只发 `CloseRequested`、没被当成"点卡片切换"（cardClicksOnBadge=0）→ 指针移开后
  又不可点（gone=True）；✕ 中心距卡片右边/上边各 31px，确实在右上角。
- 像素：截图 `%LOCALAPPDATA%\MacDockPrototype\stage-selftest.png` 里量到红底圆 32px 直径、
  65 个白像素构成叉，两者中心重合（305.9, 605.1 / 305.9, 605.6）—— 叉没偏出圆心。

### 未验证
- **真实运行时的整条链路没跑过**：自检只覆盖渲染层（画出来 / 悬停出现 / 命中 / 发事件），
  `OnCardCloseRequested` 里"撤卡 + WM_CLOSE + 关不掉时的回收"没有 E2E。要确认得手动：
  开台前调度 → 留一个应用的窗口在卡片列里 → 把鼠标移到该卡右上角 → 点 ✕。
- 手感（淡入时机、✕ 大小是否合适）只能人眼看；19 DIP 是按"卡片宽 108~252 DIP"估的，
  用户可能想更大/更小。
- 多显示器、右列（`StageStackRight`）下 ✕ 的位置没有实机验证 —— 代码走的是同一处几何
  （镜像由 `MakeTilt` 处理），但没截图核对。

## 2026-12-07d（台前调度切换黑闪：paint-wait 硬上限耗尽后"黑着淡出"）

> 用户反馈原话：「你查一下这个台前调度切换界面的时候为啥会黑闪一下，分析一下可有办法解决」。

### 根因：真窗口没画完时代理已经淡掉了
切换收尾（`TransitionAsync` 7a）把真窗口 `RestoreWindowTo` 摆到舞台后，靠 `WaitPaintedAsync`
（150ms 轮询 + 230ms 硬上限）等它画出第一帧内容，等不到也**照常走完 90ms 淡出**——
代理变透明时下面还是没画完的黑窗，这一下就是"黑闪"。慢重绘应用（还原中的
Chromium 系 / 微信）第一帧要 284ms+，预算必然不够。
实测对照（fly.log）：
- 10:34:48 一次实锤链条：`paint-wait timeout after 188ms, holding proxy`
  → `proxy refresh skipped (after-hold)`（DWM 也抓不到可用帧 = 真窗口确实没画完）
  → 90ms 后淡出 = 黑闪；
- 全天 `paint-wait timeout` 共 133 行，其中 09:41:30 一次 `after 816ms` ——
  老硬上限的"干睡补时"也盖不住极端慢的窗口。

### 改动（只动"等真窗口画完"这一段）
- `StageManager` 新增 `PaintRepollMs = 500`：第一段 150ms 没等到时**不放弃也不干睡**，
  代理原地盖着继续在后台线程轮询（30ms 一次，上限 +500ms），画完才换高清纹理、才放行淡出；
  加时也用完才退回旧行为（硬顶一小段后淡出，窗口可能真挂了，不能永远盖着）。
- 轮询区分失败原因：`RunningApps.LastDwmFailStage == 1`（缩略图根本挂不上，
  如更高权限窗口）直接判没救不白等；`== 2`（这一帧还没画完）才加时。
- 整个轮询收在 `Task.Run` 后台线程里：第一版把补等写在 UI 线程上（`Thread.Sleep`
  会卡 Dock 数百毫秒），已修正。`LastDwmFailStage` 是 `[ThreadStatic]`，
  改成紧跟 `CaptureViaDwm` 在同一线程读。
- 日志：旧的 `paint-wait timeout` 行改为 `paint-wait give up after {实际耗时}ms`
  （只在加时用完、确认没救时出现）；淡出前的 `proxy refreshed (painted)` 照旧。

### 验证
- 编译：`dotnet build prototype/MacDockPrototype.csproj -c Release` → **0 错误 19 警告**
  （警告全是既有文件的可空性警告，条数与改动前一致）。

### 未验证
- 手感（黑闪是否消失）只能人眼看；日志能证明的是"淡出前真窗口已画出内容"
  （`proxy refreshed ... (painted)` 且无 `give up`）。
- 133 次 timeout 里没有按应用分桶，"微信/Chromium 最慢"是从 CHANGELOG 旧记录
  （黑帧 284ms、Electron 最小化黑帧）推断的，本轮没逐个应用测。
- 现象复现依赖"窗口足够慢"：本轮没有稳定复现步骤，若用户再看到黑闪，
  抓 `paint-wait give up` 那一行前后的日志即可定位是哪种失败。

## 2026-12-07c（代理纹理分辨率：消除"从模糊变清晰"；兼顾 Win10 / Win11 分发）

> 用户反馈原话：「这个台前调度切换不是有个图片和窗口切换过程么，会有个窗口从模糊变清晰的过程，
> 在 dock 点击那个动画不是很明显，台前调度切换非常明显」；并补充「这个软件是准备分发给其他用户的，
> 大概是 win10 和 win11，你做的时候也得考虑这个，不能只是针对我这个版本优化」。
> 本轮只做根因（分辨率），不碰屏幕抓图 / 实时捕获（见"没做的"）。

### 根因（对照 Dock 还原动画的实证）
代理纹理**固定 960px**（`CaptureAsync` → `CaptureViaDwm(hwnd, 960)`），而舞台窗口按 `fly.log` 里
同一批窗口的 `restore:` 行是 1924~3018px 宽 → 代理被放大 **2.0~3.1 倍**，采样器是
`MinMagMipLinear`，放大必然发糊；代理还从 288px 的卡片槽位一路放大到 2000~3000px。
对照 Dock：常用路径 `source=snapshot` 的替身是屏幕截图 **1:1**（`shot=3018x1622` 对窗口
`3018x1622`），只有 fallback 才 `CaptureViaDwm(hwnd, 1280)` —— 这就是"Dock 不明显、台前调度明显"的原因。
另有三处次要差别：代理圆角固定 10dip（17.5px）而 Win10 窗口是直角；矩形带小数像素；
关闭台前调度时代理滑回原窗口（`DisableAnimatedAsync`）用的还是入列那张 960px 快照，且**没有重抓**。

### 改动
- **A 抓图宽度自适应**（`StageManager.CaptureAsync(wins, hiRes)`）：hiRes 时按这扇窗口**实际可见宽度**抓
  （clamp 960~2560），代理放大到舞台尺寸时就是 1:1；卡片列里的卡只有 ~300px 宽、用 mip，
  大纹理缩小显示反而更干净。走 hiRes 的两条：切换收尾的 `recapture`、最小化时的"趁窗口还在屏幕上抓最新画面"。
  发现新窗口（`DiscoverAsync`）仍是 960——那条路径要给新窗口立刻出卡，不能多等 100ms 级的大图抓取。
- **显存预算**：`StageLayer.TexEntry.Bytes` + `TextureBytes`（含 mip 估 4/3）；
  `ProxyBudgetBytes = 200MB`，超了就退回 960，多窗口机器显存不会无限涨。`RefreshProxyAsync` 同样受预算管，
  日志加 `hi=`。
- **整像素取整**：`StageLayout.StackRects` / `StageRects` 全部 `Math.Round`（卡片高度累加也用取整后的值，
  间距不会越累越偏）；到位后代理与真窗口（`SetWindowPos` 只接受整数）逐像素对齐。
- **圆角按系统版本收敛**：`StageQuad.RadiusEndPx` + `QuadRt.RadiusEndPx`；`MakeQuad` 在到位正对屏幕
  （`tilt == 0`）时传 `_stageRadiusPx`，`DrawLayer` 按 tilt 在卡片圆角（10dip）与它之间插值。
  `_stageRadiusPx`：`Environment.OSVersion.Version.Build >= 22000`（Win11）→ 8px，否则（Win10）→ 0。
- 静态卡（`BuildScene`）显式 `RadiusEndPx = -1`：始终保持卡片圆角，不收敛。

### 查证（官方文档，不凭记忆）
- `DWMWA_WINDOW_CORNER_PREFERENCE`：官方只标 **Use with DwmSetWindowAttribute**（没保证能 Get），
  Win11 Build 22000 起支持；枚举 `DWMWCP_DEFAULT=0 / DONOTROUND=1 / ROUND=2 / ROUNDSMALL=3`；
  官方 C# 示例给出属性值 **33**。**官方不给像素半径** → 8px 是常见测量值，Win11 上未实测。
  因为 Get 不受官方保证，运行时**不查询窗口圆角偏好**，只按系统版本分支。
- `Environment.OSVersion`：官方文档写明 .NET 5+ 在应用清单的兼容性模式下也返回**真实**系统版本 → 可用 Build 号判 Win11。

### 验证
- 编译：`dotnet build prototype/MacDockPrototype.csproj -c Release` → **0 错误 19 警告**
  （中途踩到一次 CS8983：`StageQuad` 是 struct，不能带字段初始值，已改为构造处显式传值）。

### 未验证 / 没做的
- **没部署、没实测**：手感（还糊不糊、还闪不闪）只能人眼看；显存实际占用、最小化抓高清多出来的延迟都没量。
- **Win11 的 8px 圆角没有实测**（本机是 Windows 10 22H2 / 19045）。若 Win11 上 DWM 缩略图四角给的不是"窗口圆角外的黑/透明"，
  8px 圆角可能露黑角 —— 8 是常见测量值，官方不给。
- **1080p / 2K 机器没测**：抓图宽度按窗口实际宽度自适应，理论上 1080p 用户是 1:1、显存更省，但没实机验证。
- **没做屏幕抓图（B）**：`CaptureScreen` 是 BitBlt 屏幕 DC，会把盖在上面的顶栏 / Dock / 别的窗口 /
  我们自己的过渡层代理一起抓进去；分发出去后别人的窗口布局更不可控。
- **没做 Windows.Graphics.Capture（F）**：用户是 Win10，被捕获窗口会出现黄色边框。
- **没做"代理起飞前原地停 60~100ms 抓新图"（C）**：窗口此时在屏幕外抓不到；当前版本已在到位后重抓。

## 2026-12-07b（点卡片被误判成"拖窗口靠近列" → 整列缩略图滑出屏幕再滑回来）

> 用户反馈原话：「我突然想到那个应用切换，台前调度缩略图不是会消失一下么，可能和我之前改的
> 有应用压在上面那个应用缩略图就消失一下有关系，能否改成正常应用压过去就消失这种机制还存在，
> 但是应用正常切换不会这样」。

### 根因：避让判定只看"左键按没按"，分不清点卡片和拖窗口
`StageLayer` 渲染循环里的避让判定是 `dragging = GetAsyncKeyState(VK_LBUTTON) && near`：
左键按下 + 指针在列附近 → 整列让开（`ApplyDodge(true)`，`Dg` 弹簧 ω22）。
**点卡片正好满足这两个条件**：按下那几十毫秒 `dragging=true`，指针又在卡片上 `near=true`，
整列立刻开始滑出屏幕（临界阻尼 ω22 按 100ms 就滑出约 1500px），松开再滑回来。
副作用还有 `RaiseTop()`：背景层被抬到 TOPMOST，要等指针离开列附近才放回去。
`StageManager.OnPointer`（鼠标钩子转发）里同一条判定也在按下后稍有移动时调 `BeginDodge()`。

`_covered` 那条（`IsStackCovered`：别的窗口矩形压进卡片列超过 12dip）本身不受影响：
正常切换时窗口是瞬移到屏幕外或舞台矩形的，不压列——本轮加了日志，部署后可以直接核对。

### 改动
- `StageLayer` 渲染循环：`overCard = HitCard(_lastPt) != 0`；指针压在卡片上按左键 = 在点卡片，不算拖拽
  （`dragging = 左键 && !overCard && ms >= _dodgeHoldUntil`）。
- `StageLayer.HoldDodge(ms)` + `StageManager.OnStageClick` 调 `HoldDodge(450)`：
  点了卡片后整列要重新落位，指针下面那张卡在动，这段时间一律不把左键当成拖拽。
- `StageManager.OnPointer`：`BeginDodge()` 前加 `_layer.HitCardId(x, y) == 0`。
- `SetStackCovered` / `ApplyDodge` 各加一行日志（`stage: stack covered=` / `stage: stack dodge on|off`），
  用来核对"正常切换没有触发避让、真的被压时仍然让开"。

### 验证
- 编译：`dotnet build prototype/MacDockPrototype.csproj -c Release` → **0 错误 19 警告**。
- 09:39 / 09:43 两次部署后实测（fly.log 09:39:40~09:43:17，共 11 次切换）：`stage: stack dodge` /
  `stage: stack covered` **0 行** —— 正常切换不触发避让。

### 未验证
- "应用真的压到列上"这条没有样本：11 次切换里没有窗口压过列，所以"压过去仍然让开"还没验证到
  （机制本身没动，只多了两个判定条件）。把窗口拖到列上 / 最大化压住列时应出现 `stack dodge on (covered=True)`。
- 旧版本没打 dodge 日志，所以"修复前点卡片必然触发一次整列滑出"是代码推导出来的，没有修复前的日志对照。
- 09:39 那批全是 Dock 图标路径；09:43 那批日志里没有 `dock click` 行，来源区分不了（见 12-07 的未验证）。
- "拖窗口经过列"这条仍按"左键 + 指针在列附近 + 不在卡片上"判定：拖动起点如果恰好落在卡片上会被漏判，
  实际拖窗口的起点在被拖的那扇窗口上，正常不会落在卡片上；未专门测这条边界。

## 2026-12-07（台前调度切换动画：又一轮"晃一下 / 缩略图换真窗口"——这次改的是瞬时跳变本身）

> 用户反馈原话（12-07，装的是含 12-06o 的 22:56 版）：「我点切换其中一个窗口，其他窗口会往后退一下，
> 这整个屏幕会有点晃动的感觉」；「切换不有个缩略图和真实窗口切换的画面么还是很明显的」；
> 方向：「丝滑，尽量没有闪烁感」。改前按要求做了 git 备份（`d4568f5`，含 12-06p 未提交改动）。

### 根因：12-06o 之后剩下的四处"一帧硬跳"，加一处分辨率差
1. **悬停推挤一帧归零**：`StageLayer.ComputeHoverPush` 在找不到悬停卡时把所有卡的 `PushY` 直接置 0。
   点下卡片那一下，被点的卡变成飞行代理（背景层里没有它了），hover 立刻为 null ——
   上下邻卡在一帧内从"被推开的位置"弹回原位。鼠标移开时同样是一帧硬跳。
2. **舞台上让位的窗口裸跳**：`TransitionAsync` 第 7 步对 toStage 里**已经在舞台上**的同组窗口也
   无条件 `RestoreWindowTo` 到新算的舞台矩形。点同组另一张卡时活动窗口换人
   （居中独占 ↔ 压后面露边），原窗口是一步 `SetWindowPos` 跳过去的 —— 这就是"点一下，其他窗口往后退一下"。
3. **整列重排是"先僵住、再一张张抽"**：12-06o 的 `StripReflowDelayMs=90` + `StaggerMs=18` 让静态卡
   先原地等 90ms、再从上往下每 18ms 抽一张。观感是"整列僵一下然后一串短促抽动"，仍被读成"晃"。
4. **被点的卡起飞时先缩一下**：入场代理从卡片槽位（原始尺寸）起飞，而那张卡此刻是悬停放大 1.12 倍的。
5. **代理是 960px 的旧快照**：入列时 `CaptureViaDwm(hwnd, 960)`，纹理上限 `MaxTexWidth=1280`。
   4K/175% 下舞台窗口约 3000px 宽 → 代理放大 3 倍多发虚，且内容是入列那一刻的
   （切换时不重抓，toStage 的窗口又停在屏幕外抓不到）→ 淡出时"模糊旧画面 → 清晰新画面"两张图在交叠。

### 改动
- `StageLayer`：
  - `QuadRt.PushY` 改为弹簧状态（`VPushY`）：`ComputeHoverPush(dt)` 只算目标值，实际偏移用
    `StepSpring`（ω=OmegaMove，与悬停展开同频）追；推挤还在动时标 `Animating`，
    否则渲染线程会判定静止睡过去、邻卡卡在半路。→ 根因 1。
  - `StageQuad.FromExpand`：新建代理的起始展开倍率。→ 根因 4。
  - `MaxTexWidth` 1280 → 2560；`HoverExpand` 由 private 改 internal（调度器要用）。→ 根因 5。
- `StageManager`：
  - `StripReflowOmega` 32 → 30，`StripReflowDelayMs` 90 → 0，`StripReflowStaggerMs` 18 → 0：
    整列同时起步、同一条软弹簧，读成一次平滑让位。→ 根因 3。
  - 新增 3b/5b/7b：已在舞台上的同组窗口若目标矩形变了，**真窗口自己逐帧滑过去**
    （`SlideWindowTo`，180ms ease-out，后台线程 `SetWindowPos`，边框按该窗口自己的量），
    第 7 步不再对它裸跳，7b 等滑完（或 500ms 超时）再精确摆位并记账。内容是实时的，没有代理交接。
    开启路径（`fromOverride`）不走这条。→ 根因 2。
  - `TransitionAsync(clicked)`：被点的那张卡的入场代理从悬停放大后的矩形起飞（`ScaleAbout` + `FromExpand`）。→ 根因 4。
  - `WaitPaintedAsync` 改为 `List<(Win W, WRect To)>` + 新增 `RefreshProxyAsync`：临淡出前按舞台宽度
    （clamp 960~2560）抓一张当前画面顶替代理纹理，抓到有内容才换。收尾后 entering 的窗口补抓回 960
    （`recapture`），显存回到平时水平。→ 根因 5。
    **第一版做错了**：把"判定画好"直接用舞台宽度的图抓（2560px 抓一次 + 抽样判定 >100ms），
    150ms 预算里做不完两次判定 —— 09:39 部署后实测 5 次切换全部 `paint-wait timeout`、重抓一次没成功。
    改回 192px 小图判定、大图只在临淡出前抓一次；第二版 09:43 部署后实测 5 次全部成功（见"验证"）。
  - `WindowRectFor` 拆出 `MeasureFrame`（滑动时边框只量一次）。
  - `transition done` 日志加 `shift=`；重抓另打一行 `stage: proxy refreshed to live window` 或 `proxy refresh skipped`。

### 验证
- 编译：`dotnet build prototype/MacDockPrototype.csproj -c Release` → **0 错误 19 警告**（警告全是既有文件的可空性警告，条数与改动前一致）。
- 09:39 部署后实测（fly.log 09:39:40~09:41:30，6 次切换，全部 Dock 图标路径）：
  `transition done ... enter=1 shift=0 cost=753~1322ms settle=320~361 paint=4~48 tail=375~953`；
  6 次全部 `paint-wait timeout after 187~816ms, holding proxy`、**没有一行 `proxy refreshed`**
  （第一版重抓从未生效，见上）；`stack dodge` / `stack covered` 0 行。
- 09:43 部署第二版后实测（fly.log 09:43:10~09:43:17，5 次切换）：
  5 次**全部** `stage: proxy refreshed to live window x1 (painted) in 90~173ms`，
  不再有 `paint-wait timeout`、也没有 `proxy refresh skipped`；
  `transition done ... enter=1 shift=0 cost=778~1350ms settle=174~970 paint=4~33 tail=318~395`；
  `stack dodge` / `stack covered` 仍 0 行。

### 未验证
- **手感只能人眼看**：用户 09:39 部署后实测过，但日志只能证明流程与时序，"丝滑 / 不闪"没有客观证据。
- `shift=` 一直是 0：两轮实测的切换都是切到别的应用（`toStack=1 toStage=1`），没有"点同组另一张卡"的样本，
  让位滑动（根因 2）没被触发过。
- 09:43 那 5 次切换日志里没有 `stage: dock click` 行，来源是点卡片列缩略图还是前台变化触发区分不了
  （两条路径都不打日志）；所以"重抓生效"已证实，"点卡片不再误触发避让"仍只有间接证据。
- 让位滑动用的是真窗口逐帧 `SetWindowPos`：窗口无响应时这条会卡系统超时（12-06o 记过 park 偶发 1~2 秒），
  现在有 500ms 上限 + 兜底摆位，但没有专门测无响应窗口。
- 代理圆角仍是 10dip（17.5px），与 Win11 窗口圆角不同；没改是因为不确定 DWM 缩略图四角给的是什么颜色，
  改小了可能露出黑角。要改得先实测缩略图四角像素。

## 2026-12-06p（视频/浏览器全屏后台前调度被整个关掉 → 改成只藏缩略图图层，窗口一概不动）

> 用户原话：「我发现 macdock 为啥视频全屏后 台前调度就关了 看下啥原因解决一下」。

### 根因：全屏触发的 Suspend 把台前调度**彻底关掉**了，而且关掉后再也回不来
`DockWindow.CheckFullScreenApp` 每 250ms 判前台是否真全屏，真全屏就调 `StageManager.Suspend()`。
旧实现是 `_suspended = true; Disable(animated: false);`，而 `Disable` 第一件事就是 `_enabled = false`
＋ `RestoreAllInstantly()`（把所有窗口 SetWindowPos 回原始矩形）＋ 图层收起。
更关键的是 `DockWindow` 里那两行是 `if (_stage is { Enabled: true }) { full ? Suspend() : Resume(); }` ——
`_enabled` 已经被置 false，`Enabled` 为 false，于是 `Resume()` 连调用都不会发生：
退出全屏后台前调度一直处于关闭状态，只能手动再开一次。用户看到的"视频全屏后台前调度就关了"就是这个。

### 改动（只动「全屏 → 台前调度」这一条）
- `StageManager.Suspend()`：改为**不碰 `_enabled`、不碰窗口**，只做三件事 —— 置 `_suspended`、
  停掉 250ms Tick（全屏期间不发现/不重排窗口，正在全屏的那个窗口也不会被我们挪）、
  调 `HideStageLayers()` 把 `StageLayer` 的两张分层窗口 `Show(false, false)` 并清空场景
  （缩略图列是独立的分层窗口，不藏就会盖在全屏画面上；舞台上的真窗口本来就被全屏窗盖着，
  卡片列里的窗口本来就在屏幕外，都不需要动）。
  正在跑的交接会在收尾时自己 Show 图层，所以 `HideLayersForFullscreenAsync` 先等空闲、
  藏完 120ms 再复查一次。
- `StageManager.Resume()`：`_suspended = false` → `RefreshStagedRects()`（全屏把窗口撑满又还原，
  刷新记账的 `RectPx/SizePx`，否则下一次交接的起飞点是旧矩形）→ 重启 Tick → `RevealStageLayers()`
  把图层放回来并推一次 `SteadyScene()`（卡片列原位重建，不重排、不播开启动画）。
  动画忙时记 `_revealQueued`，下一次 Tick 空闲时重放（和 `_sideQueued` 同一套做法）。
- `_suspended` 期间的动作闸门：`OnForeground`、`OnMinimize`、`MinimizeNow`、`OnStageClick` 直接不接管；
  点 Dock 图标先 `Resume()` 再走正常交接（否则会在图层藏着的状态下把窗口挪到屏幕外）。
- 改动范围只有这一条：切虚拟桌面/启动台/Dock 让位滑动的逻辑未动。

### 实测（本机 4K/175%，fly.log + 窗口状态 + 截图，2026-12-06 23:02~23:07）
- 真全屏窗口（铺满 3840x2160、无标题栏、前台）出现 → `23:02:17.147 dock: fullscreen app -> hide`
  → `23:02:17.364 stage: fullscreen -> thumbnails hidden (windows untouched)`；
  期间 `MacDockStage_26220` 背景层 `IsWindowVisible` 由 1 → **0**；全部 490 个窗口矩形**一个没变**（含卡片列里 6 扇停在 3840+60 的窗口）。
- 退出全屏 → `23:02:37.101 stage: fullscreen exited -> thumbnails back (cards=6)`，图层可见性 0 → **1**，
  整屏截图与全屏前的截图逐点相同（卡片列在原位）。
- 全程没有 `stage: enabled` / `stage: suspended` / `transition done` / `park` 这些行 ——
  证明没有还原窗口、没有重排、没有重放开启动画。
- 覆盖"全屏的就是台前调度自己管的窗口"这一主场景：让一扇被接管的窗口自己变成无标题栏铺满显示器
  （`23:06:15`），它的矩形停在 0,0,3840x2160 没被拉回舞台矩形，退出后 `23:06:39` 图层回来，窗口停在原位。

### 未验证
- 观感（藏/放图层那一下有没有闪）只能人眼看；日志与像素只能证明状态与位置。
- 全屏期间用户若点了 Dock 图标，走的是"先 Resume 再交接"，本轮没有专门测这条组合。

## 2026-12-06o（台前调度切换动画：整屏晃一下 / 缩略图换真窗口那一下看得出来）

> 用户反馈原话：「我点切换其中一个窗口，其他窗口会往后退一下，这整个屏幕会有点晃动的感觉」；
> 「切换不有个缩略图和真实窗口切换的画面么，还是很明显的」；方向：「尽可能接近原生 mac 台前调度」。

### 根因（四条，各自独立）
1. **点下去所有东西同时动**：两组代理在飞的同时，卡片列按新组合重排（新增/移走一组 → 整列
   重新垂直居中、必要时整体缩比），静态卡用默认弹簧（ω46 ≈ 200ms）跟着一起走 —— 整屏一起位移，
   读成"晃一下 / 其他窗口往后退"。
2. **"缩略图换真窗口"那一下的淡出从来没演完**：`8a` 提交 promote 场景后只 `WaitForSceneAsync(200)`
   （≈1 帧）就 `8b` 把过渡层清空，150ms 的淡出只跑了不到一帧就整层被撤 —— 用户看到的是"啪一下换成真窗口"。
3. **代理贴在真窗口位置时带的是"卡片外观"**：圆角 10dip + 20dip/0.34 的大阴影。真窗口所在位置多出
   一圈卡片影，代理一撤那圈影跟着消失 —— 交接处多一道可见的边。
4. **真窗口摆位比代理小一圈**：`SetWindowPos` 用的是 `EXTENDED_FRAME_BOUNDS`（可见矩形），
   而 Win10/11 的窗口矩形比可见矩形外扩约 8px（透明缩放热区）→ 真窗口可见部分比代理窄 16px、
   偏爱往里几个像素，代理一撤就"缩一下"。

### 改动
- `StageLayer.StageQuad` 新增 `MoveDelayMs`（已有代理改目标的延迟）与 `AlphaMs`（本次淡入淡出时长）；
  `Rebind` 把延迟目标记账到 `QuadRt.Staged*`，渲染线程到点才交给弹簧；排队期间算"未收敛"，
  否则渲染线程会判定静止直接睡过去。
- `StageManager.BuildScene(slots, skipBack, omega, moveDelayMs, staggerMs)`：卡片列落位用
  `StripReflowOmega = 32`（慢一档）+ `StripReflowDelayMs = 90`（等代理先飞）+ `StripReflowStaggerMs = 18`
  （从上往下一张张落）。新增 `SteadyScene()` 统一这组参数，切换/最小化的收尾提交都走它，
  免得后一次提交用默认弹簧把排队好的重排顶掉。
- 揭示真窗口：新增 `WaitAboveIdleAsync`（只等过渡层落定，不等背景层重排），promote 之后
  等淡出真的演完（`RevealFadeMs = 90`）再撤层；同时用一直没人调用的 `WaitPaintedAsync`
  等真窗口画出内容（上限 150ms/硬 230ms），避免"代理淡了、下面是还没画完的黑窗口"。
- `DrawLayer`：阴影跟着透视收敛（`look = clamp(tilt)`，正对屏幕时 0.6 倍模糊 / 0.58 倍不透明度，
  接近系统窗口软影），静态卡（tilt=1）外观不变。
- `StageManager.WindowRectFor`：把"想让它可见的矩形"换算成 `SetWindowPos` 的窗口矩形
  （按该窗口自己的窗口矩形-可见矩形量边框，异常值丢弃）→ 真窗口可见部分与代理完全对齐。
- `StageLayer.AnchorBack`：`GetWindow(hwnd, GW_HWNDNEXT)` 已经等于目标锚点就跳过 `SetWindowPos`。
  以前每 2 秒兜底 + 每次前台变化都无条件重锚，z 序一改 DWM 重新合成那块区域，缩略图列会闪一下。
- `OnStageClick` → `SwitchToGroupAsync(groupId, prefer)` → `TransitionAsync(activeIndex)`：
  点哪张卡就把那扇窗口带上舞台（以前总是组里第一扇非最小化窗口当前台）。
- 等待条件收紧：没有"入列代理"时（开启台前调度 / 新窗口直入）不再等过渡层 ——
  这一条来自实测，上一版在 UI 线程忙的开启路径上白等了 1155ms。

### 实测（本机 4K/175%，fly.log）
- 开启路径：改前 `cost=1712ms park=79 settle=168 tail=1457` + `above-idle timeout after 1155ms`；
  改后 `cost=795ms park=123 settle=289 paint=4 tail=375`，无超时、无 force recover。
- 点击切组（用户真实点击，toStack=1 toStage=1）：改前 `cost=447~976ms settle=280~893`；
  改后 `cost=358~706ms settle=244~354`（settle 变短是因为换层不再等卡片列重排）。
- 一次 `park=1992ms` 的异常记录（20:40:42）：`Park` 里 `SetWindowPos` 撞上无响应窗口的系统超时，
  与本次改动无关，未处理，见"未解决"。
- 自检 `--stage selftest`：`hit card=1 / stage=-1 / geom=ok / drawn=True`；
  `click=` 断言失败是既有 harness 问题（期望值没算上 `_back.X/_back.Y` 偏移），
  已用改动前的 HEAD 二进制复跑确认同样 exit=4。

### 未解决 / 未验证
- 手感（是否"丝滑、无闪烁"）只能人眼看：日志能证明时序与流程走通，不能证明观感。
- `park` 偶发 1~2 秒（无响应窗口的 SetWindowPos 系统超时）没处理。
- 代理贴到舞台上时仍是 960px 宽的快照，被放大到舞台尺寸会偏软；淡出压到 90ms 后只读成"清晰了一下"，
  但没有根本上解决分辨率差。

## 2026-12-06n（台前调度：12-06m 漏了 cloaked，文件夹仍点不开）

> 12-06m 装上后用户实测：「我刚刚点了 根本没有反应 那个文件夹」。

### 根因：启发式漏了 cloaked 一项
12-06m 的兜底选窗分两层，第二层用 `LooksLikeHelper` 猜"哪些是辅助窗"，只查了
`WS_EX_TOOLWINDOW` 和"小面积"。实测（fly.log 20:23:34 / 20:23:43 / 20:24:03）：
`adopt hwnd=197242 min=False title="" onDock=False rejected=4` —— 挑中的是 explorer.exe 里的
**ApplicationFrameWindow**（UWP 宿主，无标题、可见、非最小化、2194x1168、**cloaked=2**）。
激活一扇 cloaked 窗口屏幕上什么都不会变，用户看到的就是"根本没反应"。
Dock 自己的 `Enumerate` 本来就有这条过滤（`RunningApps.cs:138`），13-06m 的第二层没有。

同一探针还证明：当时 explorer 进程里**没有任何 `CabinetWClass` 文件夹窗口**（"home" 已不存在），
这次点击本该**新开**一个窗口，却被这扇死窗口吃掉并把返回值设成"已接管"，
Dock 的正常启动路径（`DockWindow.xaml.cs:4438-4459`）永远走不到。

### 修复
- `StageManager.LooksLikeHelper` 补 cloaked 判定（`DWMWA_CLOAKED`，规则与 `Enumerate` 完全一致）
  + 排除 `WS_EX_NOACTIVATE`。cloaked 且无标题的 ApplicationFrameWindow 被拒 → 第二层为空 →
  返回 false → 交回 Dock 走正常启动（`Process.Start(LaunchTarget)`）新开文件夹窗口。
- 实测通过：用户点图标后文件夹正常打开。

### 教训（写给下一轮）
"点不动"这类问题要先跑窗口枚举探针拿类名/标题/cloaked/矩形等硬事实，
不能靠日志推断 + 启发式补丁。12-06m 就是因为没实测，猜错了一个维度。

## 2026-12-06m（台前调度：资源管理器图标点了没反应）

> 用户反馈原话：「台前调度模式下那个文件夹老是点不开」。

### 根因（fly.log 20:12:36.586 / 38.101 / 40.653 / 41.756 连点 4 次实录）
点 Dock 图标走 `StageManager.TryHandleDockClick`。窗口最小化后不在台前调度的跟踪表里
（`DiscoverAsync` 直接跳过最小化窗口），于是走兜底分支：`RunningApps.FindWindowsByExe` 找同 exe 的窗口，
并**优先挑"没最小化的那个"**。`FindWindowsByExe` 只按类名黑名单过滤，Dock 自己的 `Enumerate`
还会丢掉无标题小窗 / 工具窗 / cloak 的窗口 —— explorer.exe 进程里常驻几个可见、没最小化的无标题小辅助窗，
于是每次都挑中它们（hwnd=66170）：激活辅助窗屏幕上什么都不出，函数又返回 true，
Dock 正常的"还原最小化窗口"再也走不到。真正要打开的窗口 hwnd=9440842（标题 "home"）始终没被还原，
4 次点击后没有任何 `restore:` 行。

### 修复（`StageManager.TryHandleDockClick` 兜底选窗）
1. **第一层**：只认 Dock 枚举（`RunningApps.Enumerate()`）也认可的窗口 —— 和 Dock 图标/预览里能看到的
   完全是同一批，辅助窗进不来。explorer 的"home"窗口在第一层被选中 → `AdoptWindow` 还原上台。
2. **第二层**：第一层为空时，才退到"别的桌面上开着的真窗口"，保住原来点图标能把别的桌面的应用唤过来的行为；
   这一层用 `LooksLikeHelper` 排除无标题的工具窗和面积 <40000 且宽 <200 的小窗（规则对齐 `Enumerate`）。
3. 两层都挑不到 → 返回 false，交回 Dock 正常还原/启动（原来这种情形会被辅助窗"吃掉"点击）。
4. 日志补全：候选窗口的 hwnd / 类名 / 标题 / 是否最小化、被拒数量，下次排查不用再猜 66170 是什么。

### 验证
- 编译：`dotnet build -c Release` 通过（0 error）。
- 运行时未验证：写日志的实例（20:12:01 启动）还在跑，本次没有重启复现；下次点资源管理器图标后
  fly.log 应出现 `stage: dock click 'C:\Windows\explorer.exe' -> adopt hwnd=... min=True title="home" onDock=True`。

## 2026-12-06e（台前调度第七轮：界面卡住不动 / 缩略图挤变形 / 切换跳跃）

> 用户反馈原话：「台前调度界面卡住不动」「缩略图挤变形了」「切换动画跳跃」。

### 一、"界面卡住不动"：4 个真实缺陷
1. **`_busy` 会永久卡死（最要命）**：`EnableAsync` 的 finally 写的是
   `if (epoch == _epoch) _busy = false;` —— 开启过程中被 `Disable/Suspend` 打断（它们 `_epoch++`）
   就再没人清，之后 `EnableAsync` / `Tick` / `TickAsync` 全被 `_busy` 挡掉，点开关没反应。
   修复：`EnterBusy()/LeaveBusy()`，任何持有者退出**无条件**归还；另加 `ReapStaleBusy()` 看门狗，
   `_busy` 挂着超过 8s 强制收回并留日志；`EnableAsync` 入口等 2s 拿不到也回收 + `ForceRecover`。
2. **UI 线程被同步阻塞**：`layer.WaitForScene(300)` 在 UI 线程上自旋等渲染线程
   （`_frameSignal.Wait(20)` 循环），交接一次最多冻 UI 300ms。
   修复：新增 `WaitForSceneAsync`（`await Task.Delay(3)` 轮询 gen），交接流程里 5 处
   （关闭 / 最小化 / 切换 / 两阶段换层 200ms）全部换成异步版。
3. **UI 线程和渲染线程抢同一把 `_gpuLock`**：抓图、建纹理、`UpdateSubresource`、`GenerateMips`
   原来在 UI 线程持锁做，和渲染线程的 `DrawLayer` 互等（"动画先卡一下"）。
   修复：`CaptureAsync` 的抓图（`Task.Run` + 并行）和上传（`Task.Run` 逐张 `UploadTexture`，
   内部自带 `_gpuLock`）全部挪到后台线程，UI 线程不再参与 GPU 锁。
4. **静止时渲染线程空转**：原来 `_wake.WaitOne(120)` 每 120ms 全量跑一遍弹簧 +
   `RefreshHitCards()` 分配数组，常驻 CPU/GC。
   修复：静止时 `WaitOne(-1)` 无限期睡到有人叫醒（提交场景 / 上传纹理 / 悬停 / 显隐 / 换边），
   只有"整列避让中"要轮询指针位置时才短等 30ms。
   背景层 swapchain 不再开全屏，按层矩形只开卡片列 + 阴影/悬停留白（自检日志
   `back=606x2160@0,0`，原来 3840×2160 整屏）。

### 二、缩略图"挤变形"
- 透视收敛：`MaxTiltRad` 15°→11°、`TiltFocal` 1.55→2.5，近侧边比远侧边高约
  **14~15.7% → 约 7%**（`s = F/(F+dx·sinθ)`，按 288px 卡宽、16:9 卡面算）。
- 角标跟卡片走同一条透视：`PushQuad` 统一走 `TiltXform.Project(offX, offY)`，
  不再按未倾斜矩形单独定位（原来卡片斜过去了、角标还留在原位，边缘对不上）。

### 三、切换动画"跳跃"
- **入场代理恢复**：12-06d 为修"叠影"把入场代理全删了，`toStage` 变成 `SetWindowPos`
  瞬间落位、零过渡 —— 这是最大的跳点。现在目标组代理从卡片列槽位飞到舞台矩形
  （`tilt 1→0`，侧身转正对），用快弹簧 `omega 40`；只给"原本就在卡片列里"的窗口播，
  Fresh 新窗口和已在舞台的同组窗口不播（否则又是叠影）。
- **删掉 90ms 静止停顿**：代理上屏后 `delayMs 90 → 0`，那一停顿本身就是"卡一下再动"。
- **换层拆成两阶段**：先把 toStack 静态卡画进背景层、`WaitForSceneAsync(200)` 等它真上屏，
  再清空过渡层、再等一次 —— 不再"一次提交里同时清空 A 层 + 新增 B 层"
  （两层是不同的 swapchain，Present 不同步会漏一帧空白或重影）。
- **退场代理转正对**：`tilt 1 / fromTilt 0`，从舞台上正对的窗口滑进卡片列、途中慢慢侧身，
  到位角度与静态卡一致，提升到背景层那一帧不会"啪"一下变斜。

### 验证
- 构建 0 错误 / 19 警告（`dotnet build prototype/MacDockPrototype.csproj -c Release`，exit 0）。
- `--stage selftest`：`stage: layer ready virtual=3840x2160@0,0 back=606x2160@0,0`、
  `stage selftest: ok drawn=True cards=3 card=288x geom=ok`（hit/stage/click 断言全过）。
- 真机 publish-out 启动（PID 28828）：`stage: toggle on=True`、`stage: enabled groups=4 wins=4 staged=1`；
  两次切换 `cost=658ms(capture=0 park=96 settle=430 paint=5 tail=127)`、
  `cost=648ms(capture=111 park=44 settle=406 paint=2 tail=85)`；无 `stale busy`、无 `force recover`、
  `crash.txt` 未新增。
- 静止空转：渲染线程 `WaitOne(-1)`；逐线程 6s CPU 采样最高 0.28s（≈4.7% of one core），无自旋线程。
- **未验证**：缩略图观感（约 7% 透视、角标对边）与切换是否还跳，要肉眼确认；
  UI 冻结只做了代码层修复，没做真人连点压测。

## 2026-12-06d（台前调度第六轮：切换叠影回归修复 / 拖动起手白抓窗口）

> 用户反馈原话：「切到桌界面 会突然再出现一个主界面叠上去」「拖动界面还是卡卡的」。

### 一、切换后叠出第二个主界面（12-06c 早揭示引入的回归）
- **根因**：早揭示让目标真窗口提前摆上舞台后，入场代理（圆角+阴影+旧截图）仍照旧飞过来
  落在它上面、停到 paint-wait 结束才撤——用户看到"切过去又叠出一个主界面"。
- **修复**：toStage 不再播任何 Above 代理（入场飞行 + 停盖静态全删），paint-wait 一并删除
  （它只为"代理盖在真窗口上等它画好"服务，现在没有代理盖着就不需要等）。
  观感取舍：目标组直接出现在舞台，旧组的退场代理照常滑进卡片列盖住。

### 二、拖动起手卡顿
- **铁证**：12-06 日志 10:49:09 拖 ChatGPT 起手：`claim candidate → claim layer armed →
  claim dropped by window move`——台前调度跟踪的窗口在标题栏按下时，Dock 仍走"最小化认领"
  的后台全窗抓图+预盖镜像，抓完发现是拖动又全撤掉，拖动起手那一下卡顿就是这套白工。
- **修复**：台前调度跟踪的窗口（`_stage.Handles(root)`）不走认领预盖——它的最小化
  已由台前调度接管（MinimizeNow/OnMinimize），认领只会和拖动打架。

### 验证
- 构建 0 错误；--stage selftest 全过（11:27:20 ok drawn=True card=288x geom=ok）；
  真机 --stage on：切换 cost=127/686ms、paint=0、无 force recover（fly.log 11:28:06/11）。

## 2026-12-06c（台前调度第五轮：切换期间"拖不动点不了"的代理死区）

> 用户反馈原话：「我开启台前调度 窗口经常拖不动 点不了 为啥还是解决不了」。

### 根因（第三个独立问题，与之前修的看门狗/Ruiss 盾窗无关）
- 切换组时舞台上先只显示"飞行的画面代理"（真窗口此刻被挪到屏幕外），
  旧顺序要等代理收敛（实测 settle **529~1192ms**）+ 等真窗口重绘确认后才把真窗口挪回舞台。
  这 0.5~1.2 秒里用户看到的是一张"会飞的画"——过渡层是点击穿透的，点/拖都落不到任何真窗口，
  表现就是"窗口拖不动、点不了"，切得越勤越明显。
- 日志铁证：用户 10:49–10:50 亲手复现的连续切换，每次 `settle=529~1192ms`（fly.log 10:49:36/43/53、10:50:02）。

### 修复（早揭示）
- `TransitionAsync` 新增步骤 5b：旧组窗口刚被挪出屏幕、代理刚上屏，**目标真窗口立刻摆回舞台矩形**。
  代理是 TOPMOST + 点击穿透的，继续在真窗口上方飞完动画、终点正好与之重合，无缝合体；
  用户从这一刻起就能点能拖，死区从 0.5~1.2s 压到 ~0.2s。
- 旧步骤 8 的重复挪窗删除（已提前）。

### 验证
- 构建 0 错误；--stage selftest 断言全过（11:06:33 hit/stage/geom ok，card=288x）；
  真机新版切换 `cost=480/352ms settle=45/30ms`（11:08:02、11:08:07），无 force recover。

## 2026-12-06b（台前调度第四轮：切换图标闪烁 / 缩略图再小 / 卡死看门狗误判）

> 用户反馈原话：「台前调度的缩略图 可以再小点」「切换的时候那个动画 图标不要带上可以么 不然点击到主界面图标突然消失 会闪一下」「有时候发现主界面还是会卡卡的 移动不了 或者点不了」。

### 一、主界面偶发卡死/点不了/移不了（根因，有日志铁证）
- **根因**：`MinimizeAsync` 置了 `Mode.Switching` 却没刷新 `_switchAt`，看门狗（Tick 里
  `now - _switchAt > 4000` 就 force recover）拿的还是上一次切换的起点。
  12-06 日志实录：10:20:33 切换完 → 10:20:37 点最小化 → 动画开跑才 **130ms** 就被误判
  "卡死超 4 秒"强拉 force recover → 场景重建、窗口重新 Park —— 用户看到的就是
  卡一下、图标闪、窗口点不了。
- **修复**：`MinimizeAsync` 入口刷新 `_switchAt = _clock.ElapsedMilliseconds`，
  看门狗从最小化动画的真实起点计时。

### 二、切换动画不带图标（防"图标突然消失闪一下"）
- 飞行中的代理卡不再带应用角标（`MakeQuad` 的 `IconTexKey = 0`）：动画只演窗口画面本身，
  角标只在停稳后的静态卡（BuildScene 背景层）上出现。代理撤掉时没有角标跟着消失，闪感即除。

### 三、缩略图再调小
- `CardRatio` 0.09 → 0.075，4K/175% 自检实测卡宽 346px → **288px**（--stage selftest
  `card=288x`），几何断言全过（命中/穿透/卡不裁切 geom=ok）。

### 验证
- 构建 0 错误；--stage selftest 全过；publish-out 已更新并真机运行，
  启动自愈再次生效（rescue: moved msedge/Weixin，2 个停靠窗口自动搬回）。

## 2026-12-06（台前调度第三轮：窗口停靠屏幕外救援三件套）

> 用户反馈原话：「为啥minicode 界面都显示不出来了」「我关掉软件也没切回来」。

### 事故链（为什么窗口会"消失"）
- 台前调度把非前台窗口停靠到虚拟屏外（x=2229/3900）。正常退出会还原，但两条路径漏网：
  1. 被停靠的窗口后来被最小化（Win+D 等）→ `RestoreAllInstantly` 见 `IsIconic` 直接跳过，
     placement 里的还原落点永远停在屏幕外——用户点开它"界面不见了"；
  2. Dock 崩溃 / 被强杀 → 没人还原，孤儿窗口停在屏幕外。
- 触发面放大：排查时每条 PowerShell 诊断命令都弹真窗口，台前调度把每个都当"新前台"摆上舞台，
  把正在用的窗口一次次挤出去（fly.log 09:51–09:53 每 2 秒一次 `stage: transition`）。

### 修复（三层保险）
1. **退出还原优先**（`DockWindow.OnClosed`）：`_stage.Dispose()`（内含还原）提前到 GPU 释放之前，
   纯 Win32 调用不依赖渲染层；渲染层销毁异常不再有机会吞掉还原。
2. **最小化窗口还原落点修正**（`StageManager.RestoreAllInstantly`）：最小化中的窗口不再直接跳过——
   若记忆的原位在虚拟屏外，用 `SetWindowPlacement` 把 placement 纠回屏幕内，
   用户下次点开它就落在可见处（Native.cs 新增 `SetWindowPlacement` 声明）。
3. **启动自愈**（`RunningApps.RescueOffscreenWindows`）：每次启动扫描"完全在虚拟屏外"的可见
   非最小化窗口（排除自己/桌面/输入法，≥160x100，最小化停靠区不算），级联搬回屏幕。
   排在 Background 优先级、先于台前调度的 ApplicationIdle 开启，不会误搬刚停靠的窗口。
   覆盖一切崩溃/强杀遗留。判据保守：部分出屏（用户自己拖出去一半）不动。

### 验证（真机）
- 启动自愈生效：`rescue: moved Mini-Code Pro hwnd=133750 from 3900,350 to 160,160`（上一轮遗留被自动救回）。
- 端到端：新增 `--exit-after <ms>` 自检参数走托盘同款 RequestExit 序列；
  新版启动→台前调度开→自动退出→`TASKBAR visible=True`，无屏幕外残留，进程归零（fly.log 10:19:03–04）。

## 2026-12-05c（开机秒出：任务栏切换不再等重活）

> 用户反馈原话：「电脑启动的时候 出来太慢了 我希望打开电脑软件立马出现 切换掉原先任务栏」。

- **预热挪出关键路径**：气泡/预览渲染面预热、切片兜底层改到首帧渲染后（Background 优先级）；
  台前调度的开启动画（要抓一整轮窗口快照，冷启动 1~5s）挪到 ApplicationIdle ——
  以前它们排在 OnLoaded 同步执行，任务栏切换要等它们全部跑完才开始。
- **人为延迟压缩**：启动序列触发 120ms → 16ms（一帧布局），Dock 挪出屏幕后的等待 80ms → 16ms。
- **ReadyToRun**：发布产物预编译（+`PublishReadyToRunComposite`），开机磁盘最忙的几秒里 JIT 不用再啃主程序集。
- 实测（本机 4K/175%）：进程启动 → 渲染层就绪 1.6s → 开始切任务栏 ~2.4s；台前调度动画 4.3s 空闲时才跑，不挡路。
- 仍不做的事：登录前就显示（Windows 登录后才能起用户进程，这是系统限制）；更快的路只有 UWP 壳或驱动级方案，不建议。

## 2026-12-05b（台前调度第二轮：开启收不干净 / 最小化吸入缩略图 / 缩略图左右侧 + Mac 风格 + 拖拽避让）

> 用户反馈原话：「点击了显示台前调度了 结果其他软件页面还在主界面」「主界面经常没办法使用点击变成了切换」
> 「最小化正常应该是回到台前调度缩略图」「希望加个设置 可以设置台前调度缩略图在左边还是右边」
> 「台前调度缩略图感觉有点大 还有mac是有角度的我希望改成和mac风格一样」「主界面可以随意拖到台前调度位置 台前调度图标消失
> 但是停下来 鼠标移动台前调度缩略图位置 缩略图又出现 一定都要有动画」。

### 一、开了台前调度其他窗口还在屏幕上（根因）
- **根因**：开启时 DiscoverAsync 把所有窗口标成 `Fresh`，而交接的挪窗条件是「Fresh 一律不挪」——
  于是除前台组外的所有窗口都被当"新窗口"留在原地。改成「Fresh 且目标是舞台」才豁免；
  开启时前台组清掉 Fresh、走 fromOverride 从原位滑入舞台，其余组正常挪出屏幕。

### 二、最小化 = 滑进缩略图列（不再吸进 Dock）
- Dock 拦下的最小化点击（HTMINBUTTON / 自绘按钮槽）在台前调度开着且跟踪该窗口时改走
  `StageManager.MinimizeNow`：关系统过渡 → 补最小化动作 → 代理从窗口原位滑进缩略图列。
- 0x16 事件路径：`OnMinimize` 接管时同时撤掉 Dock 的"认领替身"（镜像/genie 不再叠着播——
  之前两条动画抢同一扇窗口，出现"图标消失、画面割裂"）。
- 还原：Dock 点图标/预览卡片走 `TryHandleDockClick → AdoptWindow`，快照代理从缩略图列的
  占位槽出发展开到舞台（不再从 Dock 图标飞出来）。

### 三、缩略图列：更小 + Mac 侧身透视 + 左右可设置
- 卡宽 11.5% → **9%** 屏宽（上限 252px），读得清又不占地方。
- 卡片带 **15° 透视侧身**（靠舞台那侧更远、更窄），滑入动画到位后角度与静态卡一致，
  提升/换层那一帧不再"啪"地变样。角标挂卡片靠外下角，跟着透视、展开、避让一起动。
- 悬停：卡片放大 12% + 阴影加深，**上下邻卡被连续推开**（不重叠）。
- 设置中心 → 系统 →「台前调度缩略图位置：左 / 右」，开着时切换整列弹簧滑到另一侧。

### 四、拖窗口到缩略图列：整列让开，鼠标移回来再滑出
- LL 鼠标钩子把指针喂给台前调度：拖拽中指针进入列区 → 整列沿屏幕边缘**滑出**；
- 松手后鼠标移回列区 → 渲染线程自己检测（左键已松 + 指针在列附近）→ 整列**滑回**，全程弹簧动画。

### 五、其他
- 点缩略图命中判定改用渲染层的"实际显示矩形"（悬停展开后点得中）。
- 切组完成后 `ActivateTop` 带前台（点缩略图后键盘输入直接进那组）。

## 2026-12-05（台前调度：缩略图改版 + 打开应用不再闪 + 主应用点不动/拖不动 + 开关动画）

> 用户反馈原话：「台前调度缩略图丑的要死 我截图是苹果的请按那个模仿」「每次从 dock 栏打开好像还有那个
> dock 打开动画导致界面会闪一下」「有时候开启台前调度 主应用完全不能移动也不对 有时候在主应用点里面
> 东西反而变成了切换应用」「台前调度 开启和关闭都应该有个动画」。

### 一、缩略图按苹果截图重做（StageLayout / StageLayer）
- 卡片列从**右侧**挪到**左侧**，卡片不再 18° 透视倾斜、不再互相压叠：等宽、按窗口宽高比、空隙固定、整列居中。
- 每张卡左下角挂**应用图标角标**（256px jumbo 图标 → 圆角方 + 自身阴影，22% 悬在卡片左缘外侧，和截图一致）。
- 圆角 8dip、阴影 16dip；悬停那张卡放大 5.5% + 阴影加深 + 抬到别的卡上面（Z 排序，弹簧过渡）。
- 卡宽从 10.5% 屏宽提到 11.5%（4K/175% 下 403px → 442px），读得清窗口内容。
- 为此给顶点格式加了第 5 个属性（TEXCOORD3）：`b.x=1` 表示"这是图标，要认纹理 alpha"，
  否则透明角会变成黑块；窗口快照仍忽略 alpha（GDI 抓图的 alpha 常是 0）。

### 二、从 Dock 打开应用"界面闪一下"（根因是两个动画叠了）
- **根因（fly.log 实测）**：23:16:43 同一秒里既有 `restore: entry=TodayCN.runtime from=2827,2034 to=1005,287`
  （Dock 的 genie 还原），又有 `stage: transition done … cost=1151ms`（舞台交接）——
  最小化窗口不在 `_wins` 里，`TryHandleDockClick` 接不住，回落给 Dock 播 genie，然后台前调度再演一遍。
- 现在：台前调度开着时 Dock 一律不播还原/最小化动画（`StageManagerOn` 门控 + 预览卡片点击同一条规则）。
- `TryHandleDockClick` 接不住时用 `RunningApps.FindWindowsByExe` 找回来自己接管：关系统过渡 → 还原 → 请上舞台。
- 新窗口用 WinEvent（CREATE/SHOW/FOREGROUND）**立刻**通知 `StageManager.OnWindowAppeared()`，
  不再等 150ms 合并 + 250ms 轮询；新窗口直接落到它的舞台矩形（`Fresh` 标记，不走"挪走→再还原"两步）。
- 开启时不再"全空"：当前前台那一组留在舞台上，其余组滑进左侧卡片列。

### 三、"主应用完全不能移动 / 点里面反而变成切换应用"（点击被全屏背景层吃掉）
- **根因**：背景层是全屏窗口，以前整块 `HTCLIENT`。只要它压在某扇真窗口上面（z 序被打乱的瞬间、
  真窗口还在重绘的瞬间），整块点击就被它吃掉，落到"点空白 = 显示桌面"那支逻辑上。
- 现在：`WM_NCHITTEST` 只对**卡片矩形**返回 `HTCLIENT`，其余一律 `HTTRANSPARENT`（穿透给下面的真窗口）；
  命中矩形每帧跟着弹簧更新（`RefreshHitCards`），卡片在动画中也点得准。
- 顺带去掉「点舞台空白 → 收走全部窗口」这个隐藏手势（现在点空白就是点桌面）。
- 交接很快了：`DelayMs 200→90`、弹簧 `ω 20→26`、等重绘 `700→420ms`、等收敛 `1600→900ms`
  ——原来一次切换 911~1521ms，现在目标 ~400-600ms；动画中点到卡片改成排队（`_pendingGroupId`）不再丢。

### 四、开启/关闭都有动画
- 开启：每扇窗口的代理从它自己当前的位置出发，前台组滑到舞台、其余组滑进卡片列，之后卡片留下、代理撤掉。
- 关闭：所有窗口的代理从当前位置（舞台矩形/卡片槽位）滑回各自的原始矩形，真窗口在代理下面先还原好，
  最后代理淡出、图层收起。`Suspend()`（真全屏）和退出仍是瞬时收场，不演动画。
- 关掉再快速打开：`_epoch` 换代 + 等 `_busy` 收尾，避免两段动画抢同一个场景。

### 自检
- `--stage selftest` 现在会：合成 3 张窗口快照 + 3 个图标走真实 D3D/DComp 管线画一帧，
  做几何断言（卡片不重叠、列在舞台左侧、角标不出屏）、命中测试断言（卡片=1、舞台区=-1、点击回调坐标一致），
  截图存 `%LOCALAPPDATA%\MacDockPrototype\stage-selftest.png`，全过才返回 0。

## 2026-12-04（提权程序退不掉 / 顶栏应用图标点不动 / 最小化还原两处时序）

> 用户反馈原话：「任务管理器 退出好像退出不了」「可以让顶栏这三个应用都能点击么」
> 「dock退出应用 图标消失好像有点慢」（最后一条本次只查了原因，未改）。

### 一、提权程序退不掉（任务管理器、管理员 PowerShell / CMD）
- **根因（实测）**：任务管理器以管理员权限运行。普通权限进程给它的窗口发 `WM_CLOSE` 会被 UIPI 拦下
  （`PostMessage` 返回 false、`GetLastError = 5`），`Process.Kill` 也 `AccessDenied`；
  旧代码又把强杀循环里的异常整段 `catch` 静默吞掉，所以点了退出毫无反应、`fly.log` 里连一行都没有。
- 现在：点退出时按错误码 5 立刻判定提权（不等 3 秒兜底），弹一次 UAC，在提权的 PowerShell 里
  先 `CloseMainWindow()`、3 秒没退再 `Kill()` —— 一次 UAC 做完两步，不会连弹两个确认框。
- 提权脚本先按 PID + 进程名双重校验再动手（PID 会被复用，杀错比不杀更糟）。
- 点「否」：图标原样不动，`fly.log` 记 `quit: elevated … Cancelled`；同意后才播退场动画。
- 强杀循环改用 `Native.GetProcessPath`（`QueryFullProcessImageName`，提权进程也读得到）取路径；
  `Kill` 被拒记 `quit: kill denied … 需要管理员权限`，并转同一条提权关闭。
- 同一进程的提权关闭没结束前不重复弹窗；普通权限应用退出行为不变、不弹 UAC。
- 新增 `QuitHelper.cs`；`Native.PostMessageW` 补 `SetLastError = true`（否则取不到错误码 5）。

### 二、顶栏应用图标点不动
- **根因（实测）**：OneDrive 认回调消息所以能点开；便签日历 / 腾讯视频不认 —— 左键转发只发了裸
  `WM_LBUTTONDOWN/UP` 且坐标是 `(0,0)`，日志里的 `ok=True` 只代表消息发出去了，程序没理。
- 现在左键先发程序注册的回调消息（和右键同一条协议），再补裸消息兜底。
- 转发/激活后 800ms 核对：该进程变成前台或出现新的可见窗口才算有效，否则直接启动它的 exe
  （"点哪个图标就能打开哪个"的最后一道）。

### 三、最小化/还原的两处时序（取自外部补丁，按本机实际走的路径取舍）
- `PresentStatic` 对刚 `Show`（250ms 内）的替身多等一帧（≤17ms）：一次 `DwmFlush` 不保证窗口已经
  算进那一轮；`present` 实测从 ~8ms 变为 19~38ms，日志 `dcomp: present-static double-flush waited=…ms`。
- 最小化认领从「按下起 150ms」拆成「按住最多 400ms + 抬起后再等 90ms」：最小化是在鼠标抬起时
  才生效，按住稍久就退成系统动画（`ClaimHoldMaxMs` / `ClaimUpWaitMs` / `ArmClaimUpExpiry`）。

### 未改（已查因）
- 退出应用后图标消失约 1.5 秒：`MissingGraceMs = 700` 的去抖宽限期对「进程真退出」也生效，
  叠加 305ms 退场动画 + 150ms 事件防抖 + 60ms 合并。要快需按「进程是否还在」跳过宽限期，暂未改。
- 预览卡片的 ✕、菜单栏预览的关闭、`App.xaml.cs` 两处 `WM_CLOSE` 对提权窗口有同样盲区，未动。

## 2026-12-04（预览 ✕ 改成正圆贴右上角 / 卡片数=真最小化窗口数 / 叉掉的窗口不再回来）

> 用户反馈原话：「那个 x 点按钮圆圈是歪的 位置也不对 应该在右上角」「我哔哩哔哩开了两个窗口都最小化，
> 第一次悬停在 dock 图标上预览只有一个」「我叉掉一个预览窗口…又重新挂上去又变成两个窗口，其实那个窗口已经关了」
> 「以前是视频画面的截图，变成一个图标截图在上面」「我需要最小化多少窗口就显示多少窗口，叉掉哪个哪个就不显示」。

### 根因（实测）
- **✕ 歪/位置不对**：它是 `Border(CornerRadius=9) + 居中 Path`，叉的居中依赖布局对齐；更糟的是挂进了
  `thumbBox`（缩略图那层 `ClipToBounds` + 圆角 Clip 的子树），并且带着 `ToolTip="关闭这个窗口"`，
  鼠标一停上去提示框就把圆盖掉一半。用户截图里看到的就是"被吃掉一角 + 叉偏左"的圆。
- **叉掉的窗口又回来**：`_previewDismissed` 在每次新悬停时被 `Clear()`，而很多应用（哔哩哔哩这类 Electron
  尤其）收到 `WM_CLOSE` 只是隐藏自己甚至直接忽略，窗口仍是"活着 + 可见 + 已最小化"，于是
  `BuildPreviewItems` 的四个条件全部通过 → 卡片复活，且抓图抓不到画面 → 退回应用图标占位，
  就是用户说的"变成图标截图顶替视频画面"。
  日志实证（修复前）：`preview: close 哔哩哔哩 hwnd=2953672` 之后 2 秒 `preview: show 哔哩哔哩 cards=2`
  （该 hwnd 20 多分钟后仍 `alive=True vis=True icon=True`）。
- **第一次悬停少一张**：`ShowPreviewFor` 只用 `entry.Windows` 快照（最多 1.5s 前那次枚举）建卡片，
  快照里凑不出卡片时直接 `return`，实时枚举的兜底只在"已经弹出"之后才跑 → 慢一拍就只能再悬停一次。

### 变更
- `WindowPreview.cs`
  - ✕ 改成 `Canvas + Ellipse(18×18) + 绝对坐标叉`（圆心 (9,9)，叉 ±2.8），几何上保证正圆且叉居中；
    去掉 ToolTip（它会正好盖住圆）。新增 `CloseRectPx/ThumbRectPx/ThumbReady` 自检钩子。
  - **✕ 位置（用户 12-04 追加）**：从缩略图内侧挪到**卡片右上角**——用户箭头指的位置，缩略图内缩会落得太低。
    改挂在 `cardFace` 的 Grid 覆盖层（`Right/Top`，内缩 3 DIP），标题右 margin 给到 26 DIP 让位，
    长标题按省略号截断、不会钻到按钮底下。实测：徽章 32×32px，距卡片右 12 DIP、距卡片顶 10 DIP，
    底边在缩略图顶边之上（`closeBadgeAboveThumb=OK`）。
  - **✕ 常驻可见（用户 12-04 追加）**：「得固定有个 x，只是鼠标移动那个位置变红就行」——
    去掉卡片悬停才淡入的逻辑（不再 `Opacity 0→1`、也不再切 `IsHitTestVisible`），
    ✕ 一直显示（半透明深色圆 + 白叉），只有鼠标压在自己身上才变 macOS 红并放大 1.08。
- `DockWindow.xaml.cs`
  - `_previewDismissed` 不再每次悬停清空，改成"只要该窗口还活着+可见+仍最小化就一直排除"。
  - **第一版仍被用户实测打回**：旧 `PrunePreviewDismissed` 的作废条件是
    `!IsWindow || !IsWindowVisible || !IsIconic`，而应用处理 `WM_CLOSE` 时会自己 hide、状态跳动，
    于是保护瞬间就把记录清掉 → 0.3s 内 live 枚举把卡片刷回 2 张（用户日志：`close` → `refresh cards=2 dismissed=0`）。
    现在改成带状态机的记录：`{ Pid, At, Restored }`——
    · ✕ 之后 `DismissedGrace=0.8s` 内的任何可见性/最小化变化都不算数（关窗抖动）；
    · 只有"保护期外观察到可见且非最小化"才记 `Restored`（= 用户自己把它还原回屏幕）；
    · 只有 `Restored` 之后又重新最小化，才删除记录、允许它重新出现；
    · 窗口销毁或 HWND 被别的进程复用（pid 变了）才无条件删除。
    另外 `RefreshRunning()` 里也调 `PrunePreviewDismissed()`：用户还原窗口那一刻预览通常没开着，
    只靠悬停采样永远判定不到"他已还原"，那条排除会一直压到重启 Dock。
  - ✕ 关闭后 500ms 核对真实状态并写日志 `preview: close result … alive/visible/iconic dismissed=N -> gone|still open`。
  - 快照凑不出卡片时补扫一次实时枚举（`preview: first-scan … src=live`），命中就当场弹出。
  - 卡片列表来源进日志：`preview: show … src=snapshot` / `preview: live check … same=true` / `preview: refresh … src=live`。
- `App.xaml.cs`：新增 `--test-preview-close [目标exe]` 自检（两个窗口最小化 → 第一次悬停卡片数 →
  量 ✕ 矩形（正圆/在缩略图右上角）→ 真点 ✕ → 重新悬停只剩剩下那张）。

### 验证
- `dotnet build -c Release`：0 error。
- `--test-preview-close`（资源管理器）判定：`firstHoverAllCards=OK thumbnailsAreReal=OK closeBadgeIsCircle=OK
  closeBadgeInsideCard=OK closeBadgeTopRightOfCard=OK closeBadgeAboveThumb=OK
  afterCloseCards=OK closedWindowGone=OK noIconPlaceholder=OK`；
  几何：`badge rect=32x32 at 1779,1726 card=350x274 at 1482,1709 thumb top=1766`。
- **真实哔哩哔哩复测（用户指定）**：两个窗口都最小化 → 第一次悬停 `cards=2 total=2 dismissed=0`；
  点一次 ✕ → `close result … dismissed=1`；之后 3 次悬停（约 20s 内）全部 `cards=1 dismissed=1`。
  额外两条方向性验证：
  · 把被叉掉的窗口又 show 成"可见+最小化"→ `show … cards=1 total=2 dismissed=1`（
    `windows=2` 却只出 1 张卡 → 证明不是靠"窗口不可见"侥幸过滤，是名单在压着）；
  · 把该窗口还原回屏幕（`visible=1 iconic=0`）→ 日志 `restored by user` → 再最小化 →
    `re-minimized by user -> allow in preview` → 悬停 `cards=2 dismissed=0`（按用户要求的语义复活）。
- 幂等量测：✕ 32×32 px（18 DIP×1.08 悬停放大），叉质心相对圆心偏移 (−0.1,−0.1) px；距缩略图右/上边各 12 px（6.9 DIP）。
- 真实场景：哔哩哔哩两个最小化窗口，第一次悬停 `cards=2 total=2 thumbs ready=2/2`。

## 2026-12-04（窗口预览：毛玻璃面板 / 卡片各自独立 / 底部空带修掉 / 去掉最小化圆点）

> 用户反馈原话：「展示应用缩略图窗口太难看了」「为啥底下要留那么大空子」「为啥卡片不是单独一个个」
> 「为啥要加那个最小化按钮」「风格搞成毛玻璃效果吧」。本版按这几条逐条改，两套外观都做过实测截图。

### 根因
- **面板四周（尤其底下）一大块空**：`FrameworkElement.DesiredSize` 是**含 Margin** 的，而 `_panel.Margin`
  正好是四周留给投影的 `ShadowRoom=30`。`Place()` 按"DesiredSize 不含 Margin"的旧假设又加了一遍
  `ShadowRoom*2`，于是窗口比面板大 60 DIP，面板居中后四周各多出 30 DIP 空带。
  日志实证（修复前）：`desired=516x256.6 rowDesired=429.7x170.3 panel=516x257` —— 差 60 DIP，正好两圈。
- **卡片不是单独一个个**：卡片底和面板是同一档浅色/深色，只差一个很淡的描边，视觉上糊成一片；
  卡片间距也只有 10 DIP。
- **最小化标识碍事**：缩略图上压一个灰圆点（起因是更早那版「已最小化」大灰标签挡住画面）。
  预览本来就只收最小化窗口，这个标识不提供任何额外信息，只会挡缩略图。

### 变更
- `WindowPreview.cs` 视觉重做：
  - 面板做成真磨砂玻璃：弹出时 `GlassCapture.CaptureBlurred(..., factor: 8)` 抓面板背后那块屏幕，
    缩到 1/8 再三次 box blur 当底图（分层窗口拿不到 DWM 系统模糊），上面盖一层随系统明暗走的色调
    + 顶部 46 DIP 白色高光渐变 + 1px 白边，四周大投影。
  - 跟随系统明暗：读 `Personalize\AppsUseLightTheme`；`WM_SETTINGCHANGE / WM_THEMECHANGED /
    WM_DWMCOLORIZATIONCOLORCHANGED` 时重算配色并重建卡片（保留已抓到的缩略图，不闪）。
    调试可用环境变量 `MACDOCK_PREVIEW_THEME=light|dark` 强制某套配色出图。
  - 卡片：标题在上（13px 半粗）、缩略图在下；卡片实底 + 1px 高光描边 + 小投影，与面板明确分层；
    间距 10→14、面板内边距 10→12、圆角 20/14→22/16。
  - 悬停：卡片上浮 2 DIP + 卡片底提亮 + 缩略图描边加亮 + 标题加深 + 关闭按钮淡入。
  - 删除「已最小化」圆点徽标；`_row.Width` 加 2 DIP 余量（175% 缩放下 4 张卡会被挤成 3+1，2 张也会竖排）。
  - `Place()` 不再重复加 `ShadowRoom*2`；新增 `preview: layout` 日志（win/panel/desired/rowDesired/dpi）。

### 验证
- `dotnet build -c Release`：0 error。
- `--test-preview` 跑深/浅两套（真实悬停 → 弹预览 → 点卡片还原 → 最小化 → 再点还原）：两次均 exit 0。
- 日志 `preview: layout win=516x257 panel=456x197 desired=516x256.6` —— 面板尺寸 = desired − 60，四周空带消失。
- 截图：`.probe-shots/v3-dark/`、`.probe-shots/v3-light/`（05 是带 Dock 的整屏上下文，01 是面板特写）。

## 2026-12-03（最小化点不动 / 吸入动画变少 / 打开闪一下 / 放大的是图标）

> 本版是读代码 + 对照用户贴的 fly.log 分析得出的修改，**还没在 Windows 上编译和实测**。验证办法见"排查开关"。
> 上一版（同日早些时候）把"认领时替身没盖上"改成了"让系统动画播"，日志显示吸入动画少了约三成，且点不动，本版已纠正。

### 根因
- **点不动 / 点 ✕ 没真的关**：替身层窗口只有 `WS_EX_TRANSPARENT`、没有 `WS_EX_LAYERED`，`WM_NCHITTEST` 返回 `HTTRANSPARENT`——
  这个组合只对同线程窗口穿透，跨进程的应用窗口收不到点击。认领期间（点下后 ~50ms 预盖替身）鼠标抬起落在替身上被丢掉：
  标题栏的最小化/□/✕ 点了没反应，替身 400ms 后撤掉，窗口还在，用户再点一次。日志 `claim-first → armed → expired (no 0x16)` 连续 4 次、
  同一位置不认领（`learned-notmin`）时一次就最小化，就是它。替身晚于鼠标抬起才盖上的那几次（armed 后照样最小化并播 genie）是反例，说明问题在"抬起落在谁身上"。
- **✕ 关窗口后截图还留一会儿**：认领替身只等 400ms 定时器，窗口已经关了/隐藏了/最大化了也不撤。
- **"不是最小化"误记**：认领因为点击被吃而过期，被记成 not-min（容差 8px/6px，保存 10 分钟），点偏几像素就把真最小化按钮周围封住，只剩系统动画。
- **吸入动画变少**（上一版引入）：0x16 到时替身没盖好，旧代码会用快照/预存缩略图兜底补 genie，上一版直接放弃并加了两道 `IsIconic` 闸门。
- **打开时闪一下**：真窗口 `SW_RESTORE` 后立刻 170ms 淡出，Electron/Chromium/UWP 内容还没重绘，露出空白再"啪"地出现；旧的动画快照位置不更新，窗口挪动后还原会飞向旧位置。
- **动画里窗口三边有黑条（黑边）**：Win10/11 的窗口矩形比看得见的窗口每边外扩约 7~8px（左/右/下，透明的缩放热区）。
  `CaptureWindow` 的 DWM 缩略图 / PrintWindow 两个分支按整个窗口矩形出图并配整窗矩形，这圈透明区在黑底宿主里是纯黑，
  替身层对窗口截图又强制不透明（`opaque=true`），动画里就成了三边黑条。`HasBlackEdgeFrame` 只拦"四周一圈 >85% 全黑"，
  三边黑条约 68%，漏过。事件路径（Win+D 等）和还原兜底用的 DWM 画面同理（被压进可见矩形，黑条按比例缩小但还在）。
  前台窗口走屏幕抓取（只抓可见矩形）不受影响，所以"偶尔"。
- **打开时放大的是图标**（推断）：`CaptureViaDwm` 对已最小化窗口取到的可能是"图标放在纯色底上"的缩略图或比例不对的小图，它不黑、不纯色，能过现有过滤。

### 变更
- `DCompFlyLayer`：新增 `SetClickHole / ClearClickHole`（`SetWindowRgn` 挖洞，不碰窗口样式）；`Show()` 自动清洞。
- 认领预盖后在按下点周围（±110×±30 DIP）挖洞，鼠标抬起落到真窗口；播动画前补洞；日志 `claim click-hole ... hit=... ok/STILL-ON-LAYER` 自检。
- 认领期间每 40ms 检查目标：关闭/隐藏/位置大小变化 → 立刻撤替身（不再等满 400ms）。
- 恢复"点下就关系统过渡"，吸入动画优先；`PlayClaimedMinimize`：预盖了就直接播（不等抓图）；没预盖就按
  刚抓好的图 > 同位置快照/预存缩略图 > 再等抓图 ≤150ms > DWM 现取（校验通过才用）依次凑画面补 genie，凑不到才不播。
  新抓图是黑帧不预盖也不拿去存快照。
- 按钮记忆：键改为 `程序路径 + 窗口类名 + 是否最大化`；"不是最小化"需同一位置确认 2 次、容差 4px、只信 2 分钟；被 0x16 证实的最小化位置附近的旧 not-min 一并作废。
- 黑边：`TrimInvisibleBorder` 裁掉截图四周整行/整列纯黑的隐形边框（每侧上限 3% 宽；一路黑到上限视为真内容不裁），
  `CaptureViaDwm` 出图前自动裁，`CaptureWindow` 的 DWM / PrintWindow 分支裁后用 `PairedRect` 重配矩形（优先 DWM 可见矩形，比例差 <3% 才用，否则按裁掉的像素从整窗矩形扣）。
  日志 `dwm: trimmed invisible border ... L7 T0 R7 B7 of 1600x900` 可以确认裁到了。
- 还原：`IsPlausibleWindowShot`（比例 + 图标式画面检测）挡掉不像窗口的 DWM 画面；真窗口露面后 `WaitUntilPainted`（最长 380ms，画好即淡出）；
  事件路径存快照前校验、位置变了就换新（`StoreSnapshotIfBetter`，`RefreshForegroundSnapshot` 同理）。

### 排查开关
- 在 `%LOCALAPPDATA%\MacDockPrototype\` 放空文件 `dump-shots.flag`：动画用到的/被拒绝的画面存成 PNG 到 `shots\`（最近 30 张）。
- `fly.log` 关键行：`claim click-hole ... STILL-ON-LAYER`（洞没生效）、`claim dropped, target closed/moved`、`claimed play prewarmed` / `claimed play`（走了哪条）、
  `claimed no anim`（真的没画面）、`restore: reject dwm shot`、`restore: paint-wait ... waited=`、`restore: rect mismatch`。

### 仍然存在的限制
- Win+D、键盘快捷键、程序自己最小化：只有系统动画（没有可靠的"事前"信号）。
- Win11 圆角：DWM 来源的画面四个圆角处仍有几像素的黑角（透明被强制不透明），屏幕抓取的不受影响；本版没处理。
- 替身没来得及盖上的那类最小化，窗口消失到替身出现之间仍有一小段空窗（换尺寸 `ResizeBuffers` 86~133ms 是大头，本版没动）。
- Dock 悬停预览卡片本身没有 ✕ 按钮；顶栏"后台应用"右键"关闭窗口"只是 `WM_CLOSE`，托盘常驻类应用（微信/QQ）会只隐藏不退出。

## 2026-12-02（设置中心排版：去掉多余标签，改成一页一张卡片）

### 变更
- 左侧导航删掉「设置」分组小标题，导航项直接接应用标题（macOS 设置侧栏没有这一行）。
- 内容区删掉卡片外的大写分组标签（DOCK 背景 / DOCK 外观 / 顶栏显示哪些图标 / 系统 / 关于）；外观页两段合并成一张卡片。
- 统一行式布局：标签在左、控件靠右（背景样式 / 图标大小 / 悬停放大改成右对齐分段），行与行之间用细分割线；顶栏页原来压在卡片顶部的说明移到页面副标题。

### 验证
- `dotnet build -c Release`：0 error。
- 实机打开设置中心逐页截图核对：外观 / 顶栏 / 系统 / 关于四页排版正常；点「图片」弹选图框取消后仍保持深色背景。

## 2026-12-02（闪屏：首次认领空窗 + 全屏首次 ResizeBuffers）

### 根因
- 微信等窗口**新位置第一次**点最小化：认领不预盖，0x16 到达时窗口先被系统瞬移走、替身晚 6~30ms 才上屏 → 露桌面一帧（16:43:52 微信 `claim-first` 就是它）。
- Edge 第一次**全屏**最小化：swapchain 要按 2898x1612 重建（133ms），尺寸建好后再用同一块只要 86ms（16:44 vs 16:47 两次对比）。

### 变更
- 认领时用"该窗口自己的"动画快照/预存缩略图**预盖**（同矩形、内存现成、几毫秒上屏），0x16 到达时替身已就位；素材是同一窗口画面，点 □/✕/工具栏时看到的是同一张图，撤掉不闪。
- swapchain **只在目标变大时重建**（比它小的动画复用大的）；Dock 启动时预热到"整屏 + 图标"的典型包围盒（2898x1638），全屏第一次最小化也不再 ResizeBuffers。
- 后续 B 调整（用户反馈悬停波浪发涩后）：预盖素材改用 **480px 小图**（不再上传 33MB 的 4K 快照）；
  swapchain **恢复按目标尺寸重建**（固定大 swapchain 会让普通动画多渲一倍像素、挤占 GPU 帧），只保留启动预热。

### 验证
- 启动日志 `dcomp: swapchain resized 2898x1638 ... (target 2898x1638)` 预热生效。
- 待实测：微信新位置首次点 – 不闪；Edge 首次全屏最小化不慢。

## 2026-12-02（最大化被误判成最小化 / 打开黑块黑边 / 认领闪烁：按实测重做按钮判定）

### 根因（实测）
- 鼠标钩子对自绘标题栏按"从右往左第 3 个 46 DIP 槽"硬猜最小化。MiniCode 的按钮是 71px 宽、整体左移、
  右边还有 114px 竖条 → 猜出来的槽正好压在 □ 和 ✕ 上（`down on custom-min-button at=2781,364` 就是 □ 中心），
  真正的最小化反而落在槽外（`miss`）→ 走认领 → 抓图 100~160ms、0x16 在 80ms 就到 → 空窗 47ms 闪一下。
- 浏览器工具栏的 +/↗/□ 也在标题条高度和右侧范围里，被算进最小化槽。
- 打开界面黑块/黑边：611 次还原里 158 次（26%）没有真画面、播 240px 深色占位块；另有 40 次 DWM 抓图残帧
  （外圈全黑）重试 2 次后仍被原样使用（`15:13:23.582/665` → `15:13:23.781` 还原 shot=1280x685）。
- 全屏动画卡：包围盒 8.3Mpx 超 5Mpx 预算 → 298 次降采样 1.33；每次 PrepareFly 都同步等
  WaitForCommitCompletion（一帧 16ms），连续动画白等。

### 变更
- **删掉几何猜测吞点击**：自绘标题栏不再按"第 3 格"判最小化，改为"认领 + 学习"：
  - 被 0x16 证实过的最小化位置 → 吞点击走拦截（窗口在替身下消失，零闪 + genie）；
  - 认领失败的位置（□/✕/工具栏图标）→ 记成"非最小化"，以后直接放行（不认领、不关过渡）；
  - 未证实位置 → 放行 + 认领（不预盖，避免贴上又撤的闪烁），认领窗口 150→400ms；
  - 记忆按"距窗口右边缘/顶部"的相对坐标存，窗口宽高一变作废。
- **认领不再预盖**（`claim layer armed→withdrawn` 148 次、平均存活 257ms 的闪烁来源）。
- **抓图没赶上（220ms）**时用同位置的动画快照/预存缩略图兜底，不再"窗口凭空消失"。
- **还原无真画面时不播深色占位块**，直接系统还原（26% 的还原走这条）。
- **DWM 残帧仍黑边时返回 null**；**PrintWindow 兜底图带黑边也丢弃**，两者都走预存缩略图/系统还原。
- **最大化窗口还原落点用 rcWork**，不再扣 12px 不可见边框（37 次落点偏 24px）。
- **降采样动画的 WaitForCommitCompletion 只在变换真变时等**（连续动画省一帧起手延迟）。

### 验证
- `dotnet build` 0 错误；日志新增 `minhook: down path=learned-min|learned-notmin|claim-first`、
  `minhook: remember MIN|not-min`、`restore: no shot ... system restore`、`dwm: reject black-edge frame`、
  `capture: drop black-edge frame`。
- 待用户实测：MiniCode □ 不再被最小化、– 第二次起零闪、浏览器 ↗ 无反应、打开无画面窗口不再黑块。

## 2026-12-02（蓝牙「断开」为什么点了没反应：BLE 设备走不了 bthprops，失败提示改成看得见）

### 根因（实测，非推断）
- 连接/断开走 `bthprops.cpl` 的经典蓝牙接口（`BluetoothFindFirstDevice` 按地址找 → `BluetoothSetServiceState`
  逐服务开关），只覆盖经典蓝牙（`BTHENUM`）。用 PowerShell 复刻同一次枚举：本机经典列表只有 **1 台**设备
  （Mate 30 Pro，`9017C8701DA1`）；`MX Master 3` 不在其中——它在 PnP 里的实例 ID 是
  `BTHLE\DEV_F5EE124CA495\…`，纯 BLE，地址永远匹配不到。fly.log 三次点击均为
  `ok=False 系统设备列表里没有这台设备的地址`。
- 经典设备也不保证成功：Mate 30 Pro 服务枚举正常（第一次 `234`、17 个服务、第二次 `enum2=0`），
  但 `BluetoothSetServiceState` 全返回 `87`（ERROR_INVALID_PARAMETER）——手机不靠服务开关建连。
- 结果只写在面板最底部一行 10.5px 灰字，且 `ShowPanel` 打开面板时清空，关掉再开什么都不剩；
  设备行仍显示「已连接」→ 观感就是"点了没反应"。

### 变更（只改反馈，不动硬件层）
- `SystemState.BtDevice` 增加 `IsClassic`：经典枚举标 true、BLE 枚举标 false（同名设备经典优先）。
- 蓝牙右键菜单：BLE 设备的「连接/断开」直接禁用，并加一条「这台是 BLE 设备，Windows 没有公开的断开接口」；
  「蓝牙设置…」按状态改文案为「在系统设置里断开…／连接…」。
- 设备行副标题如实区分：经典「已连接 · 右键可断开」，BLE「已连接 · 需在系统设置里断开」。
- 操作结果从底部灰字改成设备列表**上方**的提示卡（成功绿 / 失败橙，11.5px），带 `HH:mm` 时间戳；
  打开面板不再清空，关掉再开还能看到上次结果。
- fly.log 设备列表带类型：`MX Master 3(已连接)[BLE] / …(未连接)[经典]`。

## 2026-12-02（虚拟桌面改事件驱动：cloak 瞬间触发 + 注册表取当前桌面 + 先算后搬）

### 根因（12-01 那版实测暴露）
- 切桌面靠 120ms 轮询 + `IsWindowOnCurrentVirtualDesktop` 判定，实测切走后 1.7 秒才返回 false →
  Dock/顶栏"迟到"，用户看到 1~2 秒空窗。
- "当前桌面 GUID"靠前台窗口反推，**空桌面（新桌面没有任何应用窗口）上取不到** → 日志
  `vdesk: 需要跟随，但取不到当前桌面 GUID`，Dock 干脆留在旧桌面（用户：切过去没 Dock 和顶栏）。
- 列表更新与窗口搬运是两条时间线，Dock 搬过去时列表可能还是旧的 → 出现瞬间图标跳动。

### 变更
- **触发**：订阅 `EVENT_OBJECT_CLOAKED(0x8017)` / `UNCLOAKED(0x8018)`（全进程，**不能加 SKIPOWNPROCESS**），
  Dock 被 cloak = 用户切走了；30ms 内合并成一次事务。实测事件在切换同一瞬间到达（相差 1~2ms）。
  （顺带修正 12-01 文档里把 cloak 写成 0x8014/0x8015 的错误：那两个是文本选区/内容滚动事件。）
- **目标桌面**：改读 `HKCU\...\Explorer\SessionInfo\<会话ID>\VirtualDesktops\CurrentVirtualDesktop`（16 字节 GUID），
  实测切换后立即更新；读不到才退回"窗口反推"。删掉了无效的临时探针窗口。
- **先算后搬**：Dock 还在旧桌面（被 cloak、用户看不见）时先把新桌面列表**无动画一次性提交**
  （不淡入/不淡出/不弹跳），再 `MoveWindowToDesktop` 搬 Dock/顶栏，并校验 `DWMWA_CLOAKED==0`，
  不行就 hide→show 重入。若正有一轮刷新在跑，先等它结束（≤120ms）再提交，防止"先搬后算"露出旧列表。
- **低频窗口**（气泡/预览/动画替身层）不再每次跟随，改成显示前 `EnsureOnCurrentDesktop`。

### 实测（本机 Win10 22H2 19045）
- 切桌面端到端：`dock: 切桌面瞬时提交` → `vdesk: 跟随完成` 之间 86~421ms（含列表枚举与搬运）。
- **窗口能否拿桌面 id 取决于样式**：`WS_OVERLAPPEDWINDOW` 成功；`WS_POPUP`（含 TOOLWINDOW/LAYERED/NOACTIVATE
  组合）一律 `0x8002802B`。所以 Dock/顶栏这类 WPF 窗口有归属、能被 cloak；自建的 POPUP 哨兵窗口没有。

## 2026-12-01（加虚拟桌面支持：Dock/顶栏跟着当前桌面走、按桌面过滤应用、固定图标不再左右乱跳）

### 背景
- 之前 prototype 里完全没做虚拟桌面：Dock 和顶栏是普通顶层窗口，系统把它们留在创建时的那个桌面上，
  切到别的桌面就"没了"；应用枚举也没区分桌面，别的桌面上开着的程序会混进 Dock。

### 变更
- 新增 `VirtualDesktop.cs`（只用公开 COM `IVirtualDesktopManager`：`IsWindowOnCurrentVirtualDesktop` /
  `GetWindowDesktopId` / `MoveWindowToDesktop`；不碰未文档化的 PinnedApps / ManagerInternal，系统更新不会失效）。
  - Dock、顶栏、气泡、预览、D2D/DComp 替身层宿主都登记进来，每 120ms 轻量自查一次，不在当前桌面就搬过去。
  - "当前桌面是哪个"用"用户正在看的窗口"反推；切桌面后它若压在自家窗口上，就退到"任意可见、没被 cloak 的别人的窗口"，
    避免落到有 1 秒滞后的 `IsWindowOnCurrentVirtualDesktop` 上（这正是第一版"切过去 Dock 慢半拍"的原因）。
- `RunningApps.Enumerate`：按当前桌面过滤（cloak 判断挡不住最小化窗口和部分自绘窗口）。
- `DockWindow`：
  - 窗口位置改成按**固定区**（启动台 + 固定应用 + 废纸篓）居中定位，运行中应用的增减只往右长 → 固定图标一个像素都不动。
  - 名额满（26 个）时只挤"最右边的运行中应用"，绝不挤固定项；被挤掉的 exe 记进 `_evictedExe`，窗口还在时不来回抢名额。
  - 动态图标按"第一次出现"的序号排队，应用退出再启动 / 切桌面来回都回原槽位。
  - 新增/退出改成淡入淡出（160~180ms），退出是淡完再撤槽位。
- 运行状态刷新从 1.5s 轮询改成 `SetWinEventHook` 事件驱动（窗口创建/销毁/显示/隐藏 + 前台切换 + 最小化/还原，
  150ms 合并），4s 兜底轮询只防漏事件、顺带校正位置。
- 退出判定从"连续 3 个刷新周期"改成"按时间 700ms"，切桌面当场扫一遍（不等去抖）。

### 修掉的坑
- `LayoutVisuals` 重入崩溃：里面改 `Width` 会同步进 `MediaContext.Resize`，动画 `Completed` 回调又回来重建 `_visuals`，
  外层循环取值越界（`ArgumentOutOfRangeException`，实测切桌面时进程直接退出、守护进程把任务栏放了回来）。
  现在加了重入闸门，删除条目也排到下一拍再做。

### 未验证 / 待续
- 最新一版（参照窗口加 cloak 兜底）只验证了编译 + 启动，切桌面时延还没实测。

## 2026-12-01（改用 DWM 缩略图取"最后一帧"：吸入/还原不再黑一下、不闪）

### 根因
- 最小化窗口不再重绘，`PrintWindow` 抓目标窗口只能得到黑帧/一条空标题栏（Dock 启动前就最小化的窗口尤其如此），
  于是还原动画手里没有画面 → 播深色占位块 → 用户看到的"点开时动画刚开始是黑的/闪一下"。
- 自绘标题栏窗口最小化时新抓图要 100~300ms，而点击到窗口消失只有约 100ms，来不及盖也是一处闪。

### 变更
- 新增 `RunningApps.CaptureViaDwm(hwnd, targetWidth)`：建一个**屏幕外的不透明小宿主窗口**，把目标窗口的
  DWM 缩略图挂上去（`DwmRegisterThumbnail` + `DwmUpdateThumbnailProperties`），
  `DwmFlush()` 后用 `PrintWindow(PW_RENDERFULLCONTENT)` 把宿主自己拷成位图。
  读的是系统保留的合成帧：**最小化窗口也有画面**、尺寸正确（实测最小化记事本 `dwmSize=1052x796`）、几毫秒出图，
  且宿主在屏幕外也能拿到内容（实测 `PrintWindow(offscreen host)` 均值 242/标准差 45，不是黑块）。
- 接入三处：① `AnimateRestore` 没快照时**首选 DWM**（再退预存缩略图、最后才占位块）；② 事件路径最小化时用 DWM
  补存快照（以后还原就有真画面）；③ 预览缩略图对最小化窗口优先用 DWM。

### 实测
- `--test-minimize`：`fly: event-path minimize stored DWM shot` → 之后还原日志变成
  `restore: entry=notepad ... shot=1280x969 source=fallback:noSnapshot+dwm`（以前是 `shot=240x142` 占位块）；
  `after restore lumaMin=232.1 blackFrame=no`、`after event-path minimize lumaMin=232.7 blackFrame=no`、落点 `delta=(0,0)`。
- `--test-preview`：`thumbs ready=3/3`、无 `thumb failed`；`previewOpen/onlyMinimized/noOpenWindow/switchWindow/
  minimizeToIcon/minimizedCard/restoreFromCard` 全 OK。
- `dotnet build` 0 error。

### 未验证 / 已知限制
- 只测了记事本（Win11 自带）。Chrome/Electron 这类 GPU 合成窗口没实测（机制相同，任务栏预览也走它）。
- "`PrintWindow` 自己的宿主窗口会带出 DWM 缩略图"这个行为依赖 Windows 版本；挂不上就自动回落到原有快照/缩略图/图标占位。
- 每次取图会短暂建/销毁一个屏幕外宿主窗口（几毫秒），未在多屏/高缩放下压测。

## 2026-12-01（自绘标题栏窗口最小化"闪一下"：用刚拍的前台画面提前盖替身）

### 根因
- 自绘标题栏（Electron/Qt）走"认领"路径：点击先放行给系统，窗口被最小化时替身要有画面才能盖住。
  新抓图要 100~200ms（大窗口更久），而点击到窗口被最小化只有约 100ms。
  `fly.log` 里认领成功 112 次，25 次（约 22%）替身没来得及，窗口消失到替身出现隔了 6~73ms 以上，就是"闪一下"。

### 变更
- `RunningApps` 额外留一份最近一次前台抓图（1 张，画面 + 矩形）。
- `TryClaimMinimize`：认领时若该窗口 3 秒内有前台抓图、且矩形与当前相差 ≤4px，先用它预盖替身；
  新抓图到位后换成新图（`_claimFreshArmed` 防止旧图晚到盖回去）。矩形对不上就不预盖。
- 日志：预盖用旧图时 `claim layer armed ... (recent-foreground, fresh shot pending)`。

### 未验证
- 只编译通过，未在自绘标题栏窗口上实机点过；效果看 `fly.log` 里 `claimed play hwnd=`（没盖好）是否变少。

## 2026-12-01（悬停预览缩略图：刚进去就是正确画面）

### 根因
- 最小化窗口的 `GetWindowRect` 是停在 -32000 的 160x28 小条，`Capture()` 按它建位图，抓到的是一张小条，
  被拉伸到卡片上就是"缩略图不对"；这张错图还会进 6 秒缓存。
- 快照只在"拦截到最小化点击"时才存：Dock 启动前就最小化的窗口、Win+D、程序自己最小化，手里都没有可用画面。
- Electron/Chromium 窗口第一次最小化抓到黑帧（`ShotTooDark`）会丢弃快照，所以要最小化第二次才对。

### 变更
- **预存缩略图**：Dock 空闲时，前台窗口快照顺手存一张 480px 小图；其余可见窗口每轮轮流 `PrintWindow` 一个（同一窗口至少隔 4 秒）。
  全黑/纯色帧不入库，也不会顶掉库里原有的好图。窗口之后被最小化，悬停就直接用这张图。
- **悬停取图**：动画快照 + 预存缩略图里按时间新的在前，挑第一张"有内容"的；都没有才现抓。
- **现抓修正**：`Capture()` 对最小化窗口按还原后的尺寸建位图，不再用 -32000 小条。
- **缩图落成独立位图**：`RunningApps.Downscale` 不再用一直拽着 4K 原图的 `TransformedBitmap`。

### 已知限制
- Dock 启动前就最小化的 Electron/Chromium 窗口仍抓不到画面，卡片显示应用图标占位。
- 预存要等 Dock 空闲，刚启动后需要几个 1.5 秒周期才会覆盖所有可见窗口。

## 2026-12-01（多窗口悬停预览：标题 + 缩略图，点哪张开哪个）

### 变更
- **新增 `WindowPreview.cs`**：悬停 Dock 图标 0.28s 弹出卡片条，一张卡 = 应用的一个窗口（标题 + 实时缩略图），
  点哪张卡就激活那个窗口；最小化的窗口卡片带「已最小化」胶囊，点了走原有的「从图标里长回来」还原动画。
  **开在屏幕上的窗口一律不进预览**（用户 2026-12-01 明确要求）：预览只列"没在屏幕上"的窗口（最小化的），
  所以两个窗口都开着时预览是空的、只弹名称气泡；把窗口最小化收进图标后它们才会出现在卡片里。
  预览是**独立顶层窗口**（`WS_EX_NOACTIVATE` + `TOOLWINDOW`），点卡片不抢焦点、不抢走目标窗口的前台；
  一行最多 4 张、超过 8 张截断，多行时窗口向上长。
- **DockWindow 接入**：悬停判定复用名称气泡那套「停稳」判据（波浪到 95% + 平滑光标追上真实光标）；
  光标移到卡片上时 Dock 收不到 MouseMove，用 `_hoverPin` 把图标钉在放大态（和 macOS 一样）；
  跟踪定时器按全局光标位置决定收起（图标和预览都不在 → 0.22s 后收），跨过 8px 缝隙不会闪断。
  **多窗口应用不再弹名称气泡**（否则气泡先闪一下再被预览顶掉），单窗口应用照旧只弹名称。
- **缩略图**：后台并行 `PrintWindow`（最小化窗口系统不合成，优先用最小化动画存下的快照），
  先出标题、图到位再替换占位；缩略图缓存 6 秒（同一排图标反复扫过不重复抓图）。
- **"卡片发白/发黑"的修法**：窗口刚最小化时 `PrintWindow` 常返回一张全白/全黑的重定向面。
  现在预览侧用 `RunningApps.IsUnusableShot()` 把「全黑」和「亮度标准差 <2（纯白/纯色/一片灰）」都判为不可用，
  对失败的那张卡重试 3 次（90/220/220ms），仍失败才退回应用图标占位。
  **这个判据只能用在预览缩略图上**：一开始误加进 `RunningApps.Capture()`，而最小化/还原动画的替身画面也走它，
  白底窗口被判死后动画退回深色占位块 —— 用户反馈的"最小化时出现黑边/黑块"就是这么来的，已经把它从 `Capture()` 里摘掉。
- **修了一个既有缺陷**：应用启动/退出会 `RebuildVisuals()` 清空重加图标，鼠标下的元素被换掉 → WPF 发一次
  「假 MouseLeave」，把 `_mouseX` 清空；鼠标不动的这段时间里放大、气泡、预览全都唤不出来（要晃一下鼠标）。
  现在离开时先用真实光标位置核对，仍在条上就恢复悬停。
- **最小化拦截钩子排除本进程窗口**：预览卡片是独立窗口，右上角会被几何判定当成「标题栏按钮区」误吞点击。
- **新增自检 `--test-preview`**：3 个资源管理器窗口 → 真实鼠标悬停 → 卡片数/标题/缩略图 → 点第 2 张卡
  → 点真最小化按钮走吸入动画 → 卡片变「已最小化」→ 点它从图标还原。自检的合成点击改到线程池发送
  （UI 线程卡在 `SendInput` 里时，低级鼠标钩子的判定必然 200ms 超时被放行 —— 以前 `--test-minimize`
  「看起来没拦截」就是这么来的）。

### 修复（用户反馈：多窗口点开其中一个后，预览里另一个窗口不见了）
- 根因在 `RunningApps.Enumerate` 的"辅助窗"过滤：同一进程只保留「得分 ≥ 最高分 0.6 倍」的窗口，
  而得分主要由窗口面积决定 —— 一个窗口最大化（3840×2043 ≈ 7.8M 分）后阈值涨到 ≈4.7M，
  另一个正常大小的窗口（≈1.1M 分）直接被丢掉，`entry.Windows` 只剩 1 个，预览干脆不弹。
- 改成按性质保留：最小化窗口、以及「有标题且不是工具窗」的窗口一律保留；0.6 倍相对分数只用来兜底
  过滤无标题/工具窗那类辅助窗。被丢掉的窗口会在 `fly.log` 留 `apps: filter-drop ... area=...`（同 exe+标题 30 秒去重）。
- `--test-preview` 增加复现步骤：先把其中一个资源管理器窗口最大化，再悬停。实测 entry windows 仍为 5、预览 5 张卡
  （修复前该场景只剩 1 个窗口、预览不弹）。

### 实测
- `dotnet build -c Debug` 0 error；`dotnet publish -c Release -r win-x64 --self-contained false -o release\win-x64` exit 0。- `--test-preview` 全绿：`previewOpen=OK cards=3`、`switchWindow=OK previewClosed=OK`、
  `minimizeToIcon=OK`（`minhook: play from=714,352 1022x697 to=1083,2069 56x56`，430ms / 31 帧）、
  `minimizedCard=OK`、`restoreFromCard=OK foreground=OK posDelta=OK`；缩略图 3/3 到位（164ms）。
- `--test-minimize` 回归全绿：`restorePos=OK`、事件路径 `iconic=True`、`ICON GEOMETRY verdict=OK`。
- 截图：`installer/shots/preview/*.png`（展开、已最小化、最小化逐帧）。

### 未验证 / 已知限制
- 视觉细节（配色、间距、投影）只做了像素级结构核对（3 张卡片分隔、标题行有字、缩略图有真实内容、
  已最小化胶囊存在），没有肉眼确认画面观感。
- 只在本机 4K@175% 单屏验证，多屏 / 不同缩放比例没测。
- 缩略图首次抓图要 0.1~0.3s（PrintWindow 成本），这段时间卡片显示应用图标占位；再次悬停走缓存即时出现。
- 个别硬件加速窗口 `PrintWindow` 返回黑图 → 该卡只显示应用图标占位。
- 标题为空的应用窗口（资源管理器部分窗口）卡片标题退化成「应用名（窗口 N）」。

## 2026-12-01（Dock 角标接系统通知 + 跳一跳改节奏 + 控制中心加电源中心）

### 变更
- **Dock 角标接系统通知**：通知中心里哪个应用有未读通知，它的 Dock 图标就亮红色计数（和"来消息"共用同一个角标，
  两者**取大者**显示 —— 同一条消息既闪窗又进通知中心时不会算成 2 条）。
  数据流：`ApplyNotifGroups` / 点通知 / 打开应用后调 `PushNotifBadges()`（全量覆盖、幂等）→ `DockWindow.SyncNotifBadges()`
  → 按 **窗口句柄 → exe 路径 → 名字/窗口标题** 三级匹配到 Dock 图标；匹配不到就不亮，不硬塞。
- **看过就熄灭**：① 在通知中心点开某条通知（激活成功才 ack，打不开不算看过）② 从 Dock 点开这个应用
  （`DockWindow.AppOpenedByUser` 事件回传 exe/hwnd → `AckNotifsFor`）③ 清除通知/分组时角标跟着降。
  已读 id 记在 `_notifAckIds`（>400 条整体重置，通知 id 会复用）。
- **系统通知也跳一跳**：`fresh` 通知按应用去重后调 `DockWindow.BounceForApp()`，和"来新消息"同一套动画。
- **跳一跳改节奏**：原来是 8 下连着跳（≈2.1 秒一直动），改成 **每轮 3 下 → 停 560ms → 再 3 下**，
  一共 2 轮（总 2.1 秒）。参数在 `AttentionHopPerRound` / `AttentionRounds` / `AttentionRoundGapMs`。
- **控制中心底部加电源中心**（用户框选的位置，后台应用卡片下方）：锁定 / 睡眠 / 重启 / 关机四个等宽按钮，
  毛玻璃底（白 17%→6% 渐变 + 1px 高光描边），关机/重启用偏红图标与悬停底色。
  **四个都走二次确认**：新 `PowerMenu.cs` 里的 `PowerConfirmWindow`（独立毛玻璃小窗，屏幕居中，
  ESC / 点外面 = 取消，Enter = 确认），确认后 `PowerActions.Run()` 真正执行
  （`LockWorkStation` / `SetSuspendState` / `shutdown.exe /r|/s /t 0`）。
  确认框弹出期间用 `PopupPanel.HoldForMenu(true)` 按住面板，避免面板先因失焦自己关掉。

### 实测
- `dotnet build -c Debug` 0 error（既有 9 个 warning 不变）；`dotnet publish -c Release -o publish` exit 0。
- 停旧进程后重启：新进程 PID 32820（13:37:37），日志里有正常的应用图标扫描。
- 发 2 条测试通知（MacDock 自己的 AUMID）：日志出现 `bounce: notif no entry app=MacDock`
  —— 说明系统通知 → Dock 的调用链通了，且"找不到 Dock 图标就不亮/不跳"的分支生效（MacDock 自己不在 Dock 上）。

### 未验证 / 已知限制
- **角标"匹配成功"的路径没跑到**：本机注册表里微信/QQ 的 toast AUMID 都查不到，没法造出一条真正属于 Dock 图标的通知。
  需要等一条真实微信/QQ/浏览器通知来确认角标与熄灭；匹配失败时 `fly.log` 会留 `bounce: notif no entry app=XXX`。
- **跳一跳新节奏没肉眼确认**（3 下 / 停 560ms / 3 下），要看实际节奏就等一条真实消息。
- **电源动作一个都没真执行**（关机/重启会直接中断工作，留给用户自己点），所以 `PowerActions` 只验证到编译；
  睡眠用 `SetSuspendState(false,false,false)`，锁屏用 `LockWorkStation`，都不需要管理员权限，但关机/重启依赖系统策略。
- 二次确认窗的视觉（毛玻璃、按钮、居中位置）没截图核对。

## 2026-12-01（通知中心「清除」改成一条条滑出动画）

### 变更
- **点「清除全部」/ 分组「清除」不再是瞬间清空**：面板里手搭的卡片（连组头和「还有 N 条」胶囊）从上往下依次
  "先回拉一点、向右滑出、淡出"，滑到一半就开始折叠高度，下面的卡片顺势上移；全部走完才真正清 `_notifs`
  并重建面板，所以不会出现"数据先没、卡片还在"的闪烁。
  动画参数：间隔 45ms（卡片多时自动压缩，整体错开不超过 450ms）、滑出 + 淡出 340ms、折叠 240ms（滑到 55% 开始）、
  回拉 0.25、缩小到 0.92；都收在新增的 `ClearAnimator.cs` 里，改 `StaggerMs` / `SlideMs` / `CollapseStart` /
  `Anticipation` 就能调手感。
- **单条 ✕ 也走同一套动画**（`ClearOneNotif` → `PlayNotifClear`）：系统通知等动画播完才 `Remove`，避免轮询把
  删掉的通知读回来。以前是三个清除入口两套逻辑，现在是同一条路径。
- 动画期间 `_notifClearing = true`，1.5 秒轮询和 `NotificationService.Changed` 事件都不重建面板 ——
  不这样挡住的话，动画元素会被换成新元素，动到一半就没了。动画内部抛异常时也会立刻清数据 + 刷新，
  不会停在"点了没反应"。
- `ClearAnimator.UseBitmapCache = false`：卡片是半透明底 + 小字号正文，开位图缓存时文字会发虚。
  系统关掉"在 Windows 中显示动画"（`SystemParameters.ClientAreaAnimation = false`）时直接清空，不播动画。

### 实测
- `dotnet build -c Debug` 0 error（既有 9 个 warning 不变，新增文件没有引入新 warning）。

### 未验证 / 已知限制
- **动画观感没有逐帧核对**（按用户要求留给他自己测）：间隔 45ms、滑出 340ms、55% 折叠点都是估的，
  可能偏快或偏慢；手感不对时优先调 `StaggerMs` 和 `CollapseStart`。
- `dotnet publish -o publish` 没跑成功：`publish\MacDockPrototype.dll` 被正在运行的 MacDockPrototype(30624)
  锁住（那是 12:54 启动的旧版本）。关掉它之后需要重新 publish 才会覆盖正式目录。
- 卡片滑出距离 = 卡片宽 + 24 DIP，面板右边缘只离屏幕边 10 DIP，卡片飞出时会滑到屏幕外被裁掉；
  观感只在 175% 缩放下推演过，100% / 150% 没核对。

## 2026-12-01（Dock 图标未读角标：红色计数，点进去清空）

### 新增
- **Dock 图标右上角未读角标（iPhone 那种红色计数）**：某个应用"请求注意"（来消息 / 闪任务栏，`HSHELL_FLASH` 和
  `EVENT_SYSTEM_ALERT` 两条路都算）就给它 Dock 图标的角标 **+1**，连来几次累加几次（同一窗口 2 秒内只算一次，
  免得一条消息被刷成好几次）；超过 99 显示 `99+`；数字变化时轻轻回弹一下（1.35 → 1.0，200ms）。
  角标样式：`#FF3B30` 红色胶囊 + 白色 10.5 DIP 半粗数字 + 1.2 DIP 白边阴影，贴在图标右上角并往外探 5 DIP；
  它挂在图标本体里，所以悬停波浪放大、来消息弹跳时都跟着图标一起动。
- **点进去就清空**：Dock 图标点击（含被还原动画排队挡住的点击）、顶栏后台应用小图标点击、后台应用面板里的行点击、
  托盘行点击，都把该应用在 Dock 上的角标整条清掉（新增 `ClearAppBadgeByExe` / `ClearAppBadgeByHwnd` 给顶栏侧调用）。

### 实测
- 对微信窗口连发 3 次 `FlashWindowEx`（间隔 3 秒）：`fly.log` 记 `badge: 微信 count=1/2/3 icon=1381,2069 56x56`；
  同区域 4 倍放大截图里 iPhone 红像素 **246**（`badge-on.png`）。
- 点 Dock 微信图标：`badge: 微信 cleared`，同区域截图红色像素 **0**（`badge-off.png`）。
- `dotnet build -c Release` 0 error（9 个既有 warning 不变）；`dotnet publish ... -o publish` 成功并已重启生效。

### 未验证 / 已知限制
- 没有真实等一条微信消息，仍用同一条 shell 提醒路径（FlashWindowEx）触发。
- 顶栏小图标 / 面板行 / 托盘行这三条"点进去清空"只做了接线，没有逐条实测（实测的是 Dock 图标那条）。
- 角标视觉只在当前 175% 缩放下的 4 倍放大图里看过，100% / 150% 没核对。
- 计数只在内存里，Dock 重启即清零（不持久化）。

## 2026-12-01（来消息弹跳加长 + 顶栏「后台应用」入口图标）

### 变更
- **来消息 / 请求注意的 Dock 图标弹跳从 3 下改到 8 下（0.78 秒 → 2.08 秒）**：用户反馈"跳一下就没了、时间太短"。
  `BounceIcon` 的单跳时长 / 次数提成常量 `BounceHopMs`、`AttentionBounces`，去重窗口 `AttentionGapMs` 仍是 2 秒
  （连发消息时不打断正在播的那一段，避免图标瞬间掉回底部再起跳）。新应用首次出现仍是 2 下。
- **顶栏「后台应用」图标组左侧新增一个九宫格入口图标**（15px 圆角小块 + 3×3 圆点，WPF 矢量绘制，任何 DPI 都不糊）：
  点它打开「后台应用」面板。之前整组小图标本身就是"开面板"的按钮，点偏一点就落到某个应用图标上、直接把应用打开了
  （用户 12-01 反馈），现在图标组只负责"点哪个小图标进哪个应用"，开面板统一走左边这个入口。
  （中途曾错做成图标组右侧的「所有应用」角标去打开启动台，已按用户要求还原。）
  入口是真 Button（新增 `ItemButton`，外观与 `Item()` 一致）：有 AutomationPeer，读屏 / 自动化能按名字「后台应用」找到，
  键盘也能 Tab + Enter 触发。

### 实测
- 对微信主窗口调 `FlashWindowEx`（来消息走的就是同一条 shell `HSHELL_FLASH`）：`fly.log` 记
  `bounce: flash hwnd=3803912 entry=微信 bounces=8 dur=2080ms`；同时按 20–55ms 采样 Dock 条像素，
  微信图标在约 2 秒里连续上下起落，差异只出现在 x≈1416–1470 那一列（没波及其它图标）。
- 点角标（UIA 定位到 `Button 所有应用 rect=3216,16 33x38`，再真实鼠标点击）：`menubar: all apps -> launchpad` →
  `launchpad: open apps=126 ctor=1ms reuse=True` → `launchpad: show() 105ms`，启动台铺满屏幕；
  再点一次：`launchpad: hidden` → `dock: fullscreen exited -> dock returns`，Dock 回到屏幕。
- `dotnet build -c Release` 0 error（9 个既有 warning 不变）；`dotnet publish -c Release -r win-x64 --self-contained false -o publish`
  成功并已重启生效。

### 未验证 / 已知限制
- 没有真实等一条微信消息做端到端，只用同一条 shell 提醒路径（FlashWindowEx）触发。
- 角标只在当前 175% 缩放下核对过；100% / 150% DPI 下 11px 角标的清晰度没单独看。
- 启动台里点图标启动应用这条老路径本轮没有回归。

## 2026-12-01（任务栏开关：Dock 栏 ↔ 原生任务栏互斥切换）

### 变更
- **顶栏「任务栏」图标 / 控制中心「任务栏」小条改成互斥切换**：点一下 = 原生任务栏升起 + Dock 栏滑出屏幕（和退出动画一致），
  再点一下 = 原生任务栏收起 + Dock 栏滑回（和启动动画一致）。Dock 只滑出屏幕，进程和顶栏菜单栏保留，随时能点回来。
  `EnterTaskbarMode` / `ReturnFromTaskbarMode` 复用 `PlayExitSequence` / `PlayStartupSequenceAsync` 的替身 + `DwmFlush` + 20ms 时序，
  避免任务栏瞬切时底部露桌面/白条（防闪）。
  全屏让位、启动台让位、窗口尺寸兜底都加了 `_parkedForTaskbar` 判断，Dock 让位期间不会被拉回屏幕。

### 实测
- `dotnet build -c Release` 0 error；发布重启后 `fly.log` 记录到 4 次实际点击的互斥切换
  （`dock: taskbar mode on (dock parked)` ↔ `dock: taskbar mode off (dock back)`），
  AppBar 顺序正确（进入：先 removed 再显示任务栏；返回：先 registered 再隐藏任务栏），无新崩溃。
- 视觉防闪沿用启动/退出序列的同一套替身时序，仍建议人工确认一次。

## 2026-12-01（控制中心「任务栏」小条）

### 新增
- **控制中心「通知」下面加了「任务栏 · 已显示/已隐藏」紧凑小条**（同一列相邻、单行约 26px，不额外占宽），
  点一下临时显示 / 收起原生任务栏，走和顶栏「任务栏」图标、Dock 右键菜单相同的路径（含 AppBar 注销 / 注册）。
  只在 Dock 模式显示；文案每秒按 `Taskbar.IsVisible()` 同步，顶栏图标或右键菜单改过也会对上。

### 实测
- `dotnet build -c Release` 0 error（9 个既有 warning 不变）；发布重启后 `fly.log` 启动记录正常（menubar apps=18 notifAllowed=True）。

## 2026-12-01（只用 MacDock 横幅 + 顶栏任务栏开关）

### 新增
- **控制中心「只用 MacDock 横幅」开关（默认关闭）**。打开后把各应用 `HKCU\...\Notifications\Settings\<AUMID>\ShowBanner` 设为 0，
  Windows 自己的横幅不再弹，通知照常进通知中心，MacDock 的横幅照常出。不动全局「获取通知」开关（那个关了 MacDock 也读不到）。
  新类 `BannerSuppressor`：原值先记进 `%LOCALAPPDATA%\MacDockPrototype\banner.json` 再改；关闭 / 正常退出 / 守护进程（主进程被强杀）都按记录还原；
  通知到来和启动时补处理新出现的应用；MacDock 自己的项不动。
- **顶栏「任务栏」开关**（仅 Dock 模式显示）：点一下临时显示任务栏，再点收起，走和 Dock 右键「显示/隐藏任务栏」同一条路径
  （含工作区 AppBar 的注销 / 注册）；任务栏可见时图标亮蓝，每秒按真实可见性同步。

### 实测
- `MacDockPrototype.exe --banner-suppress-test`（真实注册表，82 个应用）：6/6 OK，退出码 0 ——
  开启后 81 个被管理项全为 0、MacDock 自己的项未动；关闭后逐项回到原值；开启后模拟崩溃由守护按磁盘记录还原 diff=0；收尾回到默认关闭。
- 控制中心卡片关闭态截图已核对；`dotnet build -c Release` 0 error。

### 未验证 / 已知限制
- 开启后 Windows 横幅是否真的不弹、MacDock 横幅是否照出：**没有用真实 toast 端到端验证**。
- 顶栏任务栏按钮的点击、亮起态、与 AppBar 的联动：**未在完整 Dock 下实测**。
- 新应用的第一条通知，Windows 横幅仍可能弹一次（注册表项那时才创建）。
- 只关横幅，通知提示音不受影响。

## 2026-12-01（点通知直达应用内页面 + 顶栏后台应用图标可点击）

### 新增
- **点通知卡片 / 横幅，按通知自己声明的目标跳转**（用户 12-01 反馈"别人的通知点开直达对应页面，我的只打开应用"）。
  根因：`NotificationService.ActivateApp` 调 `IApplicationActivationManager.ActivateApplication(aumid, null, ...)`，
  第二个参数 `arguments` 硬编码 `null`，应用收不到任何跳转参数，只能落到主界面。
  而 launch / activationType 官方 API 不给（`UserNotificationListener` 返回的 `Notification`
  只有 `Visual` 和 `ExpirationTime`），但明文存在系统通知库
  `%LOCALAPPDATA%\Microsoft\Windows\Notifications\wpndatabase.db` 的 `Notification.Payload` 里。
  新增 `NotificationStore`：用 Windows 自带的 `winsqlite3.dll`（`sqlite3_open_v2` + `mode=ro`，
  无新增 NuGet 依赖）按通知 Id 读回整条 toast XML，解析根节点的 `launch` / `activationType`。
  点击时按 Windows 自己的分派顺序走三条路（`NotificationService.Classify`）：
  protocol / 本身是 URI → 默认处理器打开；应用注册了通知激活器 → 调它的
  `INotificationActivationCallback.Activate`（launch 原样交回，Win32 应用跳具体会话的正规路径）；
  其余 → `ActivateApplication(aumid, launch, ...)` 把 launch 当 arguments 传进去。
  三条都不成立就退回原来的"激活应用窗口"，保证点了至少不会毫无反应。
- **顶栏「后台应用」小图标可点击**（以前完全没有点击处理器，点击冒泡到外层按钮，变成"打开面板"）。
  现在点它先按这个应用最近一条通知的目标跳（和点通知卡片同一条路），没有带目标的通知就激活窗口，
  再不行转发一次托盘左键；点过即清除闪动状态。

### 修复
- 点通知卡片失败时的提示逻辑保留不变，但**优先级重排**：先按通知自身的 launch 跳，再按 AUMID 激活，
  最后按窗口标题找。横幅点击（`ShowBannerFor`）也走同一套（`ActivateNotifTarget`），
  以前横幅只调 `ActivateApp` 且 UWP 以外全部静默失败。

### 实测（`MacDockPrototype.exe --notif-target-test 33588`，读真实 `fly.log`）
- 读库：`payload len=148`，读回 `<toast launch="probe-args-123">`，`OK id=33588 launch=probe-args-123`
- 解析器单测：**6/6 OK**（普通参数串 / URI / protocol / 无 launch / tile 载荷 / 带 &amp; 转义）
- 激活路径单测：**7/7 OK**（含剪映 `Bydance.JianyingPro` 正确识别出 `CustomActivator`
  `clsid=5f893601-1759-4295-85d1-35397050219b`）
- 编译：`dotnet build` 0 error；`dotnet publish -c Release` 成功

### 已知限制（不是这次没做完，是平台本身的上限）
- **本机当前 68 条活跃通知里，真实应用带 launch 的是 0 条**（我自己发的探针除外）。
  Mini-Code Pro 的 toast 是 `<toast><visual>…`，没写 launch；微信根本不往 Windows 通知中心投递
  （通知库里 0 条、通知设置里也没有它的 AUMID）。所以这次改完，点这些通知仍然只是打开应用 ——
  原生 Windows 点同样这两条也是一样的结果。要真正看到"直达具体页面"，需要发通知的应用
  在 toast 里写 launch（对 `com.minicode.pro` 就是加 `launch="minicode://session/xxx"`）。
- 读的是未文档化的私有库，Windows 升级可能改 schema；所有失败路径都返回 null 并退回老行为。

## 2026-12-01（顶栏：后台还有全屏应用时不再冒出来）

### 修复
- **全屏应用还在后台时，点 Dock 打开别的窗口，顶栏又冒出来压在全屏画面上**（用户 12-01 反馈）。
  根因：`UpdateFullscreenHide` 只按「前台窗口」是不是全屏/最大化来判断，全屏视频或浏览器还在、
  用户从 Dock 打开另一个窗口后前台变成那个新窗口，判定立刻变成"不该让开"。
  现在**再加一条判据**：顶栏自己那条矩形下面有没有别的全屏/最大化窗口
  （新方法 `FullscreenCoveringBarStrip`：`EnumWindows` 枚举 + 与顶栏矩形实质重叠 ≥8×4px
  ～ 排除本进程 / 桌面 / 任务栏 / 最小化 / DWM cloaked（别的虚拟桌面）/ 贴边小气泡），
  命中就让开，不管它是不是前台；没有遮挡时照旧立刻回来。

### 实测（探针 `probe/BarStripProbe`，跑的是真实 `MacDockPrototype.exe --menubar`，读顶栏窗口 IsWindowVisible）
- 基线（桌面无遮挡）：顶栏可见 = **True**
- 探针窗口最大化：顶栏隐藏 = **True**
- 最大化窗口留在后面 + 再置前一个普通窗口（**复现用户场景**）：顶栏仍隐藏 = **True**
  —— 改前代码走的是 `full=false → Show()` 这条分支，所以这里改前会重新显形
- 普通窗口关掉、最大化窗口仍在：仍隐藏 = **True**
- 取消最大化、窗口不再压顶部：顶栏重新出现 = **True**
- `RESULT PASS`，连跑两轮（第二轮前台是真实的 Mini-Code Pro 窗口）都 PASS

## 2026-12-01（Dock 废纸篓 + 仿 mac 毛玻璃通知横幅 + 托盘原生右键菜单 + 来消息跳动）

### 新增
- **Dock 右侧常驻废纸篓**：拖任意文件（文档/图片/文件夹/快捷方式）到废纸篓 = 移到**系统回收站**
  （`SHFileOperationW` + `FOF_ALLOWUNDO`，可在回收站还原，绝不永久删除）。只接受固定磁盘：
  U 盘 / 网络位置的路径直接拒绝并弹橙色警示横幅说明原因，不用"静默永久删除"来凑效果。
  拖过来时盖子掀开（17° 铰链旋转）、松手时盖子掀一下合上 + 桶身压扁回弹 + 一圈涟漪
  （`PlayTrashDrop`）；点一下打开回收站，右键菜单给「打开回收站 / 清空回收站…」（清空前系统级确认）。
  实测：临时文件拖进垃圾桶后源文件消失、`SHQueryRecycleBin` 条目数 60→61，
  fly.log 有 `trash: drop ... ok=True moved=1`。
- **仿 macOS 毛玻璃通知横幅**（`NotificationBanner.cs`）：屏幕右上角、圆角 16、
  抓屏幕底图做模糊 + 深色染色（和面板/启动台同一套玻璃做法），图标块 + 应用名 + 标题 + 正文，
  悬停暂停自动消失、悬停出关闭按钮、点正文跳到通知来源应用，多条从上往下堆叠。
  新通知到达时自动弹（`ApplyNotifGroups` 比对通知 ID，已读过的旧通知不重复弹）。
  垃圾桶成功/失败也复用这套横幅反馈。

### 修复 / 改进
- **顶栏「后台应用」右键现在是程序自己的菜单**：`TrayIcons` 现在从 TRAYDATA 里读 `uID` 和
  `uCallbackMessage`，按系统的方式给托盘窗口发回调消息（`uCallbackMessage` + wParam=uID +
  LOWORD(lParam)=WM_RBUTTONUP），另加 WM_CONTEXTMENU / 裸鼠标消息 / SendMessage 共四级尝试，
  每级都用"对方进程有没有在光标附近弹出菜单窗口"验证真实结果。
  实测标准托盘程序：`opened=True how=callback popup=#32768`（对方日志确认收到 `wParam=7 event=0x205`）。
  OneDrive 这类不按标准响应的程序不会弹菜单（WM_CONTEXTMENU 只会开它的活动中心，已按
  "贴着光标 + 菜单尺寸" 排除误判），此时自动兜底成原来的自绘菜单，并在 fly.log 记明原因。
- **托盘图标以前只枚举到 1 个（OneDrive）**：根因是只读了「用户提示通知区域」，
  而 Win11 把新注册的第三方图标放进溢出区「系统升级的通知区域」。现在两个 Toolbar 都扫，
  实测托盘项 **1 → 16**（微信 / 豆包 / Claude / Mini-Code Pro / FlClash / WorkBuddy …），
  「后台应用」面板和顶栏图标才真正对应右下角托盘。
- **来消息时顶栏图标跳动**：`HSHELL_FLASH` 收到后在顶栏补上该应用的图标（本来托盘里没图标的程序
  也会出现），做上下弹跳 + 一明一暗 + 右上角蓝点，图标组右上角另有蓝点提示。
  修掉一个真 bug：原来每 400ms 重画一次图标，重画会重建动画对象、动画每次都从头开始，
  结果"看起来完全不动"（连拍 5 帧像素一致）；改成开始画一次、10.5 秒后画一次收尾。
  实测 `FlashWindowEx` 后 fly.log 连续出现 `menubar: flash app=notepad`。

### 已知限制
- 微信 / 豆包 / WorkBuddy 的托盘菜单不接受任何形式的转发消息（4 种发法都没反应），
  这类程序右键仍是自绘菜单；这是程序自身的限制，不是漏做。

## 2026-12-01（启动台补 UWP/MSIX 应用 + 顶栏 WiFi + 全屏不再弹顶栏）

### 修复
- **启动台没有 ChatGPT / Claude 这类应用**：根因是列表只扫桌面和开始菜单的 `.lnk`，而 Store/MSIX 应用
  在开始菜单里根本不写快捷方式，只按 AUMID 注册（ChatGPT=`OpenAI.Codex_2p2nqsd0c76g0!App`）。
  新增 `AppsFolder.cs`：走 Shell 的 `shell:AppsFolder` 命名空间枚举（**176 项**，过滤后 111 项），
  与 `.lnk` 结果按"名字 + exe/AUMID"去重后并入启动台。列表从 **66 项涨到 126 项**。
  枚举一次要 300~370ms，所以做了 5 分钟新鲜缓存 + 30 分钟旧值先用的策略，Dock 启动 4 秒后在后台预热，
  打开启动台仍是 `collect=0ms`（打开耗时没有退化）。
- **点 ChatGPT 没反应**：MSIX 的 exe 在 `WindowsApps` 下，`Process.Start` 会被 AppContainer 拒绝。
  改为 `IApplicationActivationManager.ActivateApplication(AUMID)`，失败再回退 explorer 激活；
  Dock 里固定的 MSIX 应用（Dock 存的就是 `WindowsApps\...\ChatGPT.exe`）也一并走 AUMID 激活。
  实测日志：`launchpad: activate ChatGPT -> shell:AppsFolder\OpenAI.Codex_2p2nqsd0c76g0!App`，进程随后 RUNNING。
- **UWP 图标"奇形怪状"（一片蓝底 + 极小图案）**：`IShellItemImageFactory` 带 `ICONONLY` 返回的是
  plated 版（实测 95% 是蓝底，图案只占 5%）。改为直接读包内 logo 资源：注册表
  `AppModel\Repository\Packages\<FullName>\PackageRootFolder` 找到包目录 →
  `AppxManifest.xml` 的 `Square44x44Logo` → 在该目录变体里挑 `altform-unplated` + `targetsize-256`
  （透明底大图）。实测 38 个应用用上了包内 logo，设置/计算器/便笺/地图/ChatGPT 图标蓝底占比从 **90%+ 降到 0**。
  中途踩到两个坑，都已写在注释里：注册表值名是 `PackageRootFolder` 而不是 `PackageRoot`；
  后台线程里用 `BitmapImage` 解码会抛 `ArgumentNullException(Parameter 'key')`，改用 `PngBitmapDecoder`。
- **同名应用重复出现**（ChatGPT 两个、claude 两个）：运行中应用/ Dock 固定项也纳入名字去重。

### 新增
- **顶栏 WiFi**：顶栏加 WiFi 图标，控制中心加 WiFi 大卡（当前网络 + 开关），点开是 WiFi 面板：
  无线电开关（WinRT Radio）、当前网络（信号 + 断开）、可用网络列表（左键直接连、**右键菜单：连接 / 断开 / 网络设置**）、
  刷新按钮、网络设置入口。开关实测 `SetStateAsync → Allowed`，不需要管理员。
- **WiFi 扫描修正**：`netsh` 读到的永远是系统上一次扫描的缓存，刚开面板经常只有当前那 1 个网络；
  现在先触发扫描、等 1.8s 再读（实测同一时刻 **1 个 → 18 个**）。新网络需要密码时给明确提示并拉起系统网络面板，
  不再"点了没反应"。

### 修复
- **全屏时鼠标滑到屏幕顶边会把顶栏拽出来**：去掉 `UpdateFullscreenHide` 里"光标贴顶显现"的热区，
  全屏/最大化期间顶栏保持隐藏（退出全屏自动恢复）。

## 2026-11-30（顶栏：加日期 / 修"卡在 A" / 右键内容按程序区分）

### 修复
- **顶栏时间加日期**：`周日 20:57` → `11月30日 周日 20:57`。
- **输入法"只显示 A、切不回来"**：日志给出原因 —— 同一台机器不同窗口读到的中英状态并不一致
  （`anchor=0x171066` 恒为 `mode=英`、`anchor=0x1080D86` 恒为 `mode=中`），部分 Electron/Chrome 窗口的
  `IMC_GETOPENSTATUS` 恒返回 0，拿来画「A」就会让中文输入法卡在 A。现在**顶栏图标只表示"哪个输入法"**
  （中文输入法画它自己的图标、英文键盘布局才画 A），中英状态改在 **ToolTip** 和**输入法面板列表**（`● 中` / `● 英`）显示。
  验证：`mode=英` 时日志是 `menubar: ime visual icon:…wetype_tip.dll#0`（修复前同一情形是 `glyph:A`）。
- **点「中 / 英 切换」后按键被吞**：以前只是"关面板后等 90ms 再注入"，前台没回落时 Shift 落在 MacDock
  自己身上。现在先把前台还给用户原来的窗口（`RunningApps.Activate`），再等 70ms 注入；切换后回读。
- **右键内容每个程序都一样**：菜单顶部加上**程序名 + 该窗口标题**，多窗口应用列出**该程序的每个窗口**
  可分别切过去，再跟通用项。也把边界写进注释：截图里「打开主窗口 / 清除任务栏角标 / 重启服务 / 退出」
  那种只能由程序自己提供 —— 那就是托盘菜单，托盘项走转发已经是它自己的菜单。

### 未做（本轮明确没做）
- **JumpList（任务栏右键里的"最近打开的文件 / 常见任务"）**：这是 Windows 给普通窗口程序唯一
  "按程序不同"的来源，需要 `IApplicationDocumentLists` 的 CLSID 与 `SHGetPropertyStoreForWindow`
  取 AUMID。CLSID 我没有可靠来源，不猜着接（猜错会直接抛 COM 异常）。
- 全屏/最大化让开顶栏、来消息闪烁弹跳仍未实测到真实触发。

## 2026-11-30（顶栏九项修复：输入法冻结 / 托盘 / 设备 / 亮度 / 全屏）

### 修复
- **输入法图标"前几次能变、到文本框打字后就不变了"**（根因用 probe/ImeProbe 四种线程环境实测确认）：
  `ITfInputProcessorProfileMgr::GetActiveProfile` 返回的是**调用线程自己的** profile。菜单栏 UI 线程有窗口，
  一旦被激活过就永远返回它自己那份旧值；带消息循环的 STA 隐藏窗口线程同样读不到。
  改为 **ImeSampler：无窗口的后台 MTA 线程每 200ms 新建 COM 对象读一次**（实测焦点线程 WX/MSPY 四次切换，
  后台线程全部同步），UI 线程只读不可变快照、只做绘制。
- **按 Shift 切中/英图标不动**：以前只看"是不是中文输入法"。实测微软拼音看 `IMC_GETCONVERSIONMODE`
  （0x401↔0x0），微信输入法看 `IMC_GETOPENSTATUS`（1↔0），**两路都问**才都覆盖；目标窗口用
  `GetGUIThreadInfo.hwndFocus`（Chrome 顶层窗口的 IME 窗口属于别人）。
- **屏幕亮度永远是"不支持"**：两处原因。① 失败一次就永久 `_brightnessDead`，改成 1 秒冷却重试；
  ② 本机 `PHYSICAL_MONITOR.hPhysicalMonitor` 返回的就是 **0**，旧代码把"句柄==0"当失败直接返回，
  而 `GetMonitorBrightness(0)` 实际能读到主显示器。改为按"取到 physical monitor"判断初始化成功。
  实测 `brightness try1 ok=True value=85`。
- **蓝牙设备是假的**（写死「Mac 键盘 / AirPods Pro / 鼠标」+「2 个设备」）：改读真实的已配对设备，
  经典与 BLE 两个选择器合并。实测：`MX Master 3(已连接) / Mate 30 Pro(未连接)`。
- **输出设备是假的**（写死「扬声器（Realtek）/ AirPods Pro」）：改枚举活动播放端点，
  标记默认设备，点非默认项切换（IPolicyConfig，三个 role 都切）并回读确认。
  实测 3 个真实端点，默认 LG ULTRAFINE，切到 S/PDIF `ok=True` 并成功切回。
- **声音面板拖音量滑块不改系统音量**（只改图标）：接到 `IAudioEndpointVolume`。
- **控制中心的「勿扰」是假开关**：改接系统 toast 总开关（`NOC_GLOBAL_SETTING_TOASTS_ENABLED`），
  并用 `SHQueryUserNotificationState` 读当前是否被系统压制。
- **全屏/最大化时顶栏盖住「— ▢ ✕」**：检测从 1.5s 提速到 250ms，并把"最大化且铺到屏幕顶边"也算让开
  （原来显式排除最大化）；鼠标到屏幕顶边（≤2px）滑出，离开后收回。
- **来消息没反应**：`EVENT_SYSTEM_ALERT` 在本机 fly.log 里 0 次触发。改接
  `RegisterShellHookWindow` + `HSHELL_FLASH`（任务栏按钮闪烁）。已注册成功；收到后驱动
  顶栏图标明暗、面板行泛蓝、时钟旁蓝点、Dock 图标弹跳。

### 界面
- 「后台应用」分成两组：**托盘图标**（左键转发托盘点击并优先进主窗口，右键转发给程序弹它自己的菜单）
  与**运行中的应用 20 个**（右键补齐任务栏那类操作：显示/最小化/最大化/关闭/打开所在位置/复制路径/结束任务）。
- 运行中应用列表从"启动时读一次 + 最多 8 个"改成 **5 秒刷新 + 全部显示（可滚动）**。

### 验证
- `--av-test`：`bt devices=2`、`render devices=3`、`brightness try1 ok=True value=85`、
  默认设备切换 `ok=True` 且 restore 成功、`dnd=False`。
- 托盘：`menubar: tray icons=1 :: Microsoft OneDrive`、`menubar: tray right app=Microsoft OneDrive ok=True`。
- 输入法：`menubar: ime active=… mode=中` 与 `mode=英` 在切 Shift 前后都出现（旧版只有单一值）。
- 壳层钩子：`tray: flash watch ok=True hwnd=0x… msg=0xC028`。

### 已知限制
- **托盘图标真的只有 OneDrive**：probe/TrayProbe 输出「用户提示通知区域」共 3 个按钮
  （OneDrive + 2 个 explorer 系统图标），所以面板必须同时给"运行中的应用"，否则几乎是空的。
- 没有 JumpList（任务栏右键的"最近打开的文件/任务"）——要 AppUserModelID + 跳转列表解析，未做。
- `HSHELL_FLASH` 已注册但本次没有真实来消息事件，弹跳链路未实测到一次真实触发。
- 托盘右键转发只对"有托盘图标"的程序有效；纯窗口程序仍是我们自造的菜单。
- 多显示器：亮度仍只处理主屏物理监视器；托盘只读主屏 Shell_TrayWnd。

## 2026-11-30（顶栏通知中心：毛玻璃重做 + 能滚动 + 点击有反应 + 实时刷新）

### 修复
- **通知一多就看不到、也没有滚动条**：`WrapScroll()` 早就写好了但**从来没被调用过**，而面板是
  `SizeToContent.Height`，32 条通知把窗口撑到屏幕外面，底部直接被裁掉。现在所有面板内容都套一层
  ScrollViewer（`MaxHeight = 屏幕高 - 148`），窗口再用 `MaxHeight` 封顶 —— 通知面板可滚到底，滚动条换成
  macOS 风格的 4px 胶囊（悬停/拖动变粗变亮），滚动位置在面板重建后自动接回。
- **点通知没反应**：以前卡片点击只走 `ActivateApp(aumid)`，而 Win32 应用（微信 / Chrome / TeleAgent 这类）的
  AUMID 用 `IApplicationActivationManager` 激活必然失败，失败后只写日志、面板却已经关掉了，看起来就是"点了没反应"。
  现在 AUMID 失败会按应用名找它的可见窗口再激活；两条都不行就**留在面板上显示一行提示**，不再假装成功。
- **收不到实时通知**：`UserNotificationListener.NotificationChanged` 在部分环境根本不触发，兜底轮询原来固定 8 秒。
  改成面板打开时 1.5 秒、关闭时 4 秒；数据指纹（应用 + 条数 + 通知 id）变化才重建 UI，保留分组展开态和滚动位置。
- **清除单条 / 清除全部没同步系统通知**：现在先 `RemoveNotification` 再更新指纹，否则下一次轮询会把删掉的通知读回来。

### 界面（毛玻璃）
- 面板换成毛玻璃：弹出前抓「面板将要覆盖的那块屏幕」→ StretchBlt 缩到 1/6 → 三次 box blur
  （新增 `GlassCapture.cs`），铺在背板最底层，上面叠半透明深色染色 + 顶部高光 + 1px 白描边 + 大阴影。
  窗口四周加 18px `ShadowPad` 给阴影留位置（分层窗口原来会把阴影裁掉）。
- 通知中心重排：宽度 320 → 340；头部删掉写死的「24° 晴 · 空气优」假天气，换成真实通知条数；
  分组图标 20px 圆角、应用名提亮到 W90；折叠态的「还有 N 条」改成可点胶囊；卡片正文最多两行。
- 顶栏时钟旁加 6px 蓝点：面板没开时来了新通知就亮，打开面板即熄灭。

### 验证
- DPI-aware 截图：面板毛玻璃完整、底部圆角在屏内（`GetWindowRect` bottom ≤ 2160），32 条通知可滚到底。
- 滚轮滚动后内容位移、右侧细滚动条出现。
- 日志：`menubar: notif activate ok(uwp) app=手机连接 aumid=Microsoft.YourPhone_…`、
  `menubar: notif activate ok(window) app=WorkBuddy`。
- 实时：手动发一条 toast 后日志出现 `notifications platform=34 groups=6 items=33`（原来固定 33/32）。

### 已知限制
- 毛玻璃是「抓屏 + 模糊」的**静态**底图，面板开着时背后的窗口变化不会实时跟随（macOS 会）。
  分层窗口（`AllowsTransparency=true`）拿不到 DWM 的系统 acrylic，要真跟随得改非分层窗口 + 自绘圆角。
- 「AUMID 激活失败且找不到窗口」的提示路径没实测到（本机每条通知都能找到来源应用）。

## 2026-11-30（修：顶栏输入法图标恒显示「A」）

### 修复
- **图标永远是「A」，怎么切都不变**：中/英判断混用了 IMM 的 conversion mode，而微信输入法/微软拼音这类
  TSF 输入法对它恒返回"英文"——实测 Chrome 窗口 `ImmGetContext` 返回 0、`ImmGetDefaultIMEWnd` 拿到窗口但
  `WM_IME_CONTROL(IMC_GETCONVERSIONMODE)` 返回 0，据此画「A」等于把中文输入法永远画成英文。
  改为**只按 TSF 的 `langid` 判断**：中文输入法（0x0804）画它自己的图标，英文键盘布局才画「A」。
- **兜底窗口根本不存在**：`FindWindowW("Progman")` 在 Win11 上返回 0，兜底失效后回退去读 MacDock 自己的窗口
  （本进程 IME 上下文永远是英文模式）→ 顶栏钉死在「A」。改成拿不到用户窗口就返回 0，交给 langid 判断。
- 日志增加 `lang=` / `anchor=` / `mode=` 三个字段，能区分「输入法变了」和「只是中英模式变了」。

### 已知限制
- 中文输入法内按 **Shift 切中英**，图标不会变成「A」：TSF 输入法不报告可靠的 conversion mode，
  要精确区分需要读 `GUID_COMPARTMENT_KEYBOARD_OPENCLOSE`（未做）。

## 2026-11-30（菜单栏输入法：只显示图标 + 键盘切换实时跟随）

### 改进
- **顶栏不再显示输入法名字，只画一个 16×16 图标**：中文模式用输入法自己登记的图标
  （微信输入法 `wetype_tip.dll` #0、微软拼音 `ResourceDll.dll` #0，来自注册表
  `SOFTWARE\Microsoft\CTF\TIP\{clsid}\LanguageProfile\{langid}\{guid}` 的 `IconFile`/`IconIndex`）；
  英文模式整块换成「A」字形；取不到图标退化成「中」字形，不留空白。宽度固定 16，切换不抖。
- **键盘切换（Win+Space / Shift）顶栏立刻跟随**：读数从 `GetForegroundWindow()` 改成锚定
  「最后一个不是 MacDock 自己的前台窗口」。点顶栏/面板时本进程会短暂成为前台，以前这时读到的是
  MacDock 自己的输入法状态 —— 这就是"怎么切都显示不好"的直接原因。启动瞬间还没有锚点时退回桌面（Progman）。
- **切换后回读不再被 400ms 缓存挡住**：`RecheckImeSoon()` 增调 `InvalidateLiveCache()`。
  TIP 之间共用同一个 HKL，缓存键完全命中，以前回读 100% 拿到切换前的值，乐观更新被旧值盖回去。
- **Shift / Win+Space 注入等前台回落**：面板收起后先等 90ms 再注入，否则前台还是 MacDock，按键被吞（"点了没反应"）。
- **输入法面板列表也带上图标**（与顶栏同源），选中项仍是「●」。

### 验证
- 日志：`menubar: ime active=微软拼音 … icon=C:\Windows\SYSTEM32\InputMethod\Shared\ResourceDll.dll#0`
  → Win+Space → `menubar: ime active=微信输入法 … icon=C:\Windows\system32\wetype_tip.dll#0`。
- 截图：同一菜单栏区域 620×78，切换前后像素差 628 处，图标确实跟着变了。

## 2026-11-30（启动台：打开变丝滑 + 液体玻璃图标）

### 修复
- **有时点开启动台是一片背景、没有图标**：`IconButtonTemplate` 放在静态字段初始化器里，而 Dock 启动 4 秒后
  在**后台线程**调 `Prewarm()`，静态构造被后台线程抢先 → `ControlTemplate` 归后台线程所有，
  UI 线程一 `SetValue(Template)` 就 `Seal()` 失败抛 `InvalidOperationException`（`click ERROR`），
  网格建到一半中断。改成延迟到 UI 线程首次使用时创建。
- **点击到出现要 328–395ms**（"点一下先愣一下"）：`CollectLaunchpadApps()` 扫快捷方式 150ms +
  全屏抓屏+模糊 190ms 全在 UI 线程。现在分别改为列表缓存（0ms）与背景缓存（0ms）。
- **Dock 图标列表里冒出不存在的条目**：窗口复用后检查 run.log 无 `MacDockPrototype` 条目（隐藏窗口不被当作运行应用）。

### 改进（本机 4K@175% 实测）
- **抓屏**：`StretchBlt` 直接把屏幕缩到 1/6 再取回（原来是全屏 `BitBlt` 33MB + 托管里降采样）：
  capture 190ms → 120ms，其中 stretch 76–82ms、三次 box blur 38–46ms。
- **背景缓存**：Dock 空闲时每 45 秒后台抓一张、启动台关闭后立刻抓一张；打开时命中 → `capture=0ms`。
- **窗口复用**：关闭改成 `Hide()`，渲染表面/网格都留着 → 第二次以后 `show()` 245ms → 9–10ms。
- **预热 hwnd**：Dock 启动 4 秒后 `EnsureHandle()` 把"建 hwnd + 算显示器/DPI + 建网格"提前付掉，
  首次打开 `show()` 328ms → 96ms（剩下的是首次创建 4K 渲染表面）。
- **惰性分页**：只建当前页（35 格），翻到哪页建哪页（原来一次建 64 格）→ 首帧光栅化尖峰 137ms → 51–79ms。
- **图标贴图提前**：缓存命中时在 `Show()` 之前同步贴完（原来异步回来晚一帧，开头能看到一排空位）。
- **位图缩放模式**：背景 1/6 放大、图标 256→196px 都由 `HighQuality(Fant)` 改 `Linear`（4K 全屏每帧省一次重采样）。
- **动画**：去掉整窗 1.035→1 缩放（4K 全屏非整数缩放每帧重光栅化）；淡入 240ms → 140ms 且从 0.3 起淡
  （全屏 opacity 每帧合成整块 4K，时长越长掉帧越多）。
- **Dock 同步让位**：打开启动台时 Dock 立刻滑下，不再等 250ms 全屏轮询后才滑（两个动画不撞车）。
- **打开动画帧间隔**：avg 22.6/20.9ms → 16.7–18.4ms（≈60fps）；>20ms 的帧 18–20 个/1.1s → 11 个。
- **启动台图标换成液态玻璃**：半透明磨砂圆角块（白→淡蓝→淡紫渐变，透出 Dock 条模糊背景）+ 里面
  3×3 个彩色小图标（每个自带顶部反光）+ 整块顶部反光 + 底部内侧暗影 + 上亮下暗的细描边。

### 已知未做
- 打开动画开头仍有约 11 帧 >20ms（首帧光栅化 4K 内容 + 首个淡入），没有做到逐帧 16.7ms。
- 窗口复用后启动台固定显示在第一次计算的那台显示器上（多显示器场景不跟随鼠标所在屏）。
- 背景是"上次抓的桌面"，换壁纸后最长 45 秒内仍显示旧图。
- 调试开关：`MACDOCK_LP_NOFADE=1` / `MACDOCK_LP_NOSLIDE=1` 可关掉淡入/让位滑动做 A/B 对比。

## 2026-11-30（启动台返工：全屏 / 图标 / 搜索 / 点击）

### 修复
- **启动台只铺满屏幕的一小块**：`SystemParameters.PrimaryScreenWidth` 在 175% 缩放下给的是偏小值；
  改为 `GetMonitorInfo` 拿物理像素 + `VisualTreeHelper`/`GetDpiForWindow` 拿 DPI，再 `SetWindowPos` 按物理像素对齐。
  启动时还补了一次 `SetProcessDpiAwarenessContext(PerMonitorV2)`（manifest 不生效时的兜底）。
- **Dock 上的启动台图标只画出 4 个点**：`RenderTargetBitmap(size, size, 96*dpi, 96*dpi)` 把绘制坐标当成像素、
  位图 DPI 又是 1.75 倍，右下角被裁掉；改成按 96 DPI 输出。顺带调成 macOS 的 3×3 点阵 + 顶部高光 + 外描边。
- **搜索框能搜到但看不到字、没有光标**：自定义 `ControlTemplate` 里的 `PART_ContentHost` 没带起 TextBoxView；
  换回默认模板，圆角背景交给外层 Border。
- **点图标没反应**：原来在 `PreviewMouseLeftButtonDown` 里缩放整个 cell 并 `CaptureMouse`，
  Up 事件收不到；改成标准 `Button` + 模板透明化，只缩放图标本身。
- **点了启动台自己就关了**：打开它的那次点击，抬起(Up)落在刚铺满屏幕的启动台上，被当成"点空白退出"；
  打开后 400ms 内忽略空白点击。
- **拼音搜不到**（wx → 微信）：.NET Core 默认没有 GB2312 码表，`Encoding.GetEncoding("GB2312")` 抛异常被吞；
  启动时 `RegisterProvider(CodePagesEncodingProvider)`。

### 改进
- **背景**：打开时抓一张桌面 BitBlt → 缩到 1/6 → 三次 box blur → 铺满，得到 macOS 那种壁纸重模糊（不再是纯色）。
- **布局**：7 列 × 5 行，图标 112，格子 200×192，图标下显示应用名（深色描字垫底保证可读），网格水平居中。
- **图标**：白纸图标（无图标资源的 exe）判定后换成首字母渐变色块；并行 4 路提取 + Dock 启动 4 秒后预热缓存，
  首次打开从 1.3s 降到毫秒级。
- **搜索**：打开即可打字（自动聚焦 + 窗口级 TextInput 兜底），支持拼音首字母；结果少于 7 个时收窄列数并居中。
- **应用启动**：接到 Dock 的 `ActivateEntry`——已运行就激活窗口（最小化的走还原动画），
  没运行才启动并在 Dock 上弹跳；Dock 上还没有的条目启动后补一次弹跳。
- **动画**：背景 260ms 先显影 → 内容 240ms（延迟 70ms）跟上 → 视口 1.035→1 缩放 340ms；
  退出 150ms 淡出 + 0.985 收缩；图标 hover 1.06 / 按下 0.9 回弹；翻页 300ms CubicEaseOut。
- **列表清理**：过滤开始菜单深处的 Windows 管理工具、文档、网页快捷方式（原来会铺一屏白纸图标）。

### 已知未做
- 启动台里没有文件夹 / 图标拖拽排序。
- 启动台的匹配只按 exe 路径或同名，不同版本的同名应用（如旧版 WeChat vs 新版 Weixin）会各开各的。

## 2026-11-30（v0.6 遮挡与位置修复）

### 修复
- **最大化窗口底部被 Dock 盖住 45px**：注册底部 AppBar，把 Dock 条高度从工作区扣掉
  （工作区 2090→2044，最大化窗口可见底边 2044 = Dock 条顶边）。
- **全屏视频/游戏时 Dock 盖住画面**：检测真全屏（覆盖整个显示器且无标题栏）时 Dock 自动滑出屏幕，
  鼠标移到屏幕底部唤出，退出全屏自动回来。
- **Dock 跑到屏幕上方（用户反馈"经常跑到上面去"）**：AppBar 注册后 shell 会把 Dock 窗口移到工作区底边
  （实测 Top 1992→1876）；注册后立即 + 350ms 延迟修正，并在 1.5s 刷新周期兜底检查。
- **Dock 窗口位置错误地跟随工作区**：`SystemParameters.PrimaryScreenHeight` 在 AppBar 生效后返回工作区高度，
  导致 Dock 浮到工作区底边；改用 `GetSystemMetrics(SM_CYSCREEN) / DPI` 计算屏幕底边。
- **强杀后工作区永久缩小**：AppBar 注册在进程退出时 shell 不回收；守护进程按任务栏实际高度恢复工作区。
- **守护进程恢复工作区用整屏**：改为按任务栏高度恢复，避免最大化窗口压到任务栏上。

### 改进
- 还原快照 TTL 10 → 30 分钟、上限 16 → 24 条，减少"还原退化成占位块"的比例。
- 还原失败日志补 `hwnd` 与窗口数，便于定位是哪个窗口缺快照。

### 验证（本机 4K@175%）
- Dock 窗口 Top=1992px 稳定 25 秒；工作区 3840×2044；最大化窗口可见底边 2044。
- 全屏窗口出现 → Dock 滑出 2160；退出全屏 → 回到 1992。
- 悬停 22 图标慢速移动 52–59fps（快速扫动 60fps）。

### 已知未做
- 事件路径（Win+D/程序自最小化）仍无 Genie。
- 拖拽排序、右键窗口列表、Dock 缩略图、自动隐藏选项、多显示器接管均未实现。

## 2026-11-30（启动/退出闪帧修复）

### 修复
- **启动时 Dock 闪一下/跳一下**：AppBar 注册时用的是 Dock 主窗口，shell 在注册后 ~50ms
  会把"底部超出新工作区"的可见窗口移到工作区底边（实测 1992→1876）；1.5s 后再被修正回来，
  用户看到两次跳动。改为：
  - AppBar 用独立 1x1 宿主窗口注册（shell 不会移动它）；
  - 启动序列改成在 Dock 还在屏幕外时就注册（实测屏幕外窗口注册后完全不被移动）。
- **启动瞬间底部露出桌面/白条**：截图替身 Show 后没有等合成就隐藏真任务栏；加 `DwmFlush` + 20ms 等待。
- **退出时闪一下**：`UnregisterAppBar` 原来在 Dock 还显示时执行，工作区从 2044 弹回 2090，
  所有最大化窗口瞬间下移 46px。改到 Dock 已滑出屏幕、任务栏替身就位之后再注销。

### 验证
- probe（probe-wpf2/off）：可见窗口注册 AppBar 后 50ms 被移到 1876；屏幕外窗口注册后 600ms 不动。
- 修复后启动日志不再出现 `place top=1072->1138`，窗口 977,1992 连续 25 秒稳定。

## 2026-11-30（拖拽排序 / 拖入添加 / 拖出移除 / 固定项）

### 新增
- **拖拽排序**：按住图标左右拖动，图标跟随鼠标（放大 1.14 + 上浮），邻居按插入位置弹簧让位；
  松手 200ms 归位动画。拖动即固定（运行中应用拖一下就留在 Dock）。
- **拖出移除**：拖到条上方 56 DIP 外松手 → 缩小淡出后移除；固定项写回 `dock.json`，
  运行中应用本次会话不再显示（`_hiddenExe`）。
- **拖入添加**：从桌面/资源管理器把 `.lnk`/`.exe` 拖进 Dock，插到鼠标位置的插入点并弹跳两下。
- **右键固定**：图标右键菜单「固定到 Dock / 从 Dock 移除」。
- **持久化**：`%LOCALAPPDATA%\MacDockPrototype\dock.json` 保存固定项与顺序；
  首次运行扫描初始化，之后以配置为准。

### 修复
- 拖出失效：拖拽未 `CaptureMouse()`，鼠标一离开 Dock 窗口就收不到 MouseMove/ButtonUp，
  松手既不重排也不移除；拖拽开始捕获、结束时释放。

### 验证（自动化 SendInput 拖拽）
- 把 index0（微信）拖到 index1 位置：顺序变为 Chrome | 微信 | QQ，重启后保持。
- 把 index1（微信）拖到条上方 y=1780：run.log 中消失，`dock.json` pinned 11→10，重启后仍不在。
- 恢复配置后 pinned=11，顺序 Chrome | 微信 | QQ | VSCode。

## 2026-11-30（启动弹跳：macOS launch bounce）

### 新增
- **点击启动的图标持续弹跳**：点击一个还没运行的应用，Dock 图标循环弹跳（每跳 560ms、上浮 22 DIP，
  RepeatBehavior.Forever），直到应用窗口出现（`RefreshRunning` 检测到 Running）或 4 秒超时后停止。
  在此之前只有"新应用出现跳 2 下"和"应用请求注意跳 3 下"，点击启动没有任何反馈。
- 拖拽开始时会停掉启动弹跳（Move.Y 与拖拽上浮/归位冲突）。

### 验证
- 用 SendInput 点击一个未运行的图标（Google Chrome）：
  `13:38:56.135 bounce: launch start Google Chrome` → `13:38:57.768 bounce: launch stop Google Chrome`
  （1.6 秒，窗口出现即停）。

## 2026-11-30（启动台 Launchpad）

### 新增
- **Dock 最左边的启动台入口**：九宫格图标（程序化绘制：圆角深色底 + 3×3 白点），
  固定占 index 0，不参与拖拽排序/拖出移除/持久化；右键菜单为「打开启动台」。
- **全屏启动台窗口**（`LaunchpadWindow.cs`）：半透明深色背景 + 应用网格 + 顶部搜索框；
  - 应用来源 = 桌面/开始菜单全部快捷方式 + 运行中应用 + Dock 固定项，按 exe 去重，按名称排序；
  - 图标后台异步加载（119 个应用不卡 UI），静态缓存跨次复用；
  - 打开缩放淡入（190ms）、关闭淡出（110ms）；图标悬停轻微放大；
  - 点击图标启动应用并关闭；Esc / 点击空白处关闭；搜索框实时过滤。
- 启动台打开时 Dock 会按「全屏应用」规则自动滑下，关闭后回来（与 macOS 行为一致）。

### 验证
- 点击 Dock 最左边入口：`launchpad: open apps=119`，出现 3840×2160 全屏窗口；
  Esc 后 `launchpad: closed`，窗口消失、Dock 回位。
