# Changelog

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
