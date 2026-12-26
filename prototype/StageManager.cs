using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using WRect = System.Windows.Rect;

namespace MacDockPrototype;

/// <summary>
/// 台前调度（Stage Manager）的调度器。
///
/// 模型（对齐苹果）：所有窗口按 exe 分组；任意时刻只有一组在"舞台"上（真窗口摆在卡片列右侧），
/// 其余组的窗口全部挪到屏幕外，各用一张静态快照排成左侧卡片列，卡片左下角挂应用图标角标。
/// 切换一组 = 舞台上的窗口滑进卡片列 + 目标组的代理从卡片滑到舞台 → 真窗口在代理下面重绘 → 撤代理。
///
/// 交接顺序是"不闪"的关键（探针实测结论）：
///   1. 先把代理（静态快照）提交上屏并等一帧，确认它已经盖住真窗口；
///   2. 再撤/挪走真窗口 —— 中间没有"既没代理也没窗口"的空窗帧；
///   3. 目标真窗口在代理下面还原并摆到位，等它真的重绘完（连续两次探测都有内容）才撤代理。
/// 顺序反过来（先抬真窗口再等它画完）会露 284ms 的黑帧。
/// </summary>
internal sealed partial class StageManager : IDisposable
{
    private enum Mode { Off, Idle, Switching }

    private sealed class Win
    {
        public IntPtr Hwnd;
        public string ExePath = "";
        public int GroupId;
        /// <summary>窗口自己的尺寸（只用来算宽高比和舞台矩形，不随我们挪动而改）。</summary>
        public WRect SizePx;
        // 卡片截图会不断更新 SizePx，不能拿它当单独使用时的尺寸。
        public WRect SoloPx;
        public bool Tiled;
        public System.Windows.Size MinTile;
        /// <summary>窗口当前在屏幕上的矩形（我们把它挪到舞台后就是舞台矩形）。</summary>
        public WRect RectPx;
        /// <summary>开启台前调度之前的矩形，关闭时还原。</summary>
        public WRect OrigPx;
        public int TexKey;              // 0 = 还没有快照纹理（抓不到图的窗口不接管）
        public int StackQuadId;         // 卡片列里那张代理的 id（稳定）
        public int AboveQuadId;         // 过渡层里那张代理的 id（稳定）
        // 临时窗口有侧边卡片，但真窗口在屏幕上。它不占布局栏，也不改变应用组。
        private enum Place { Layout, Stack, Floating }
        private volatile Place _place;
        public bool InStack
        {
            get => _place == Place.Stack;
            set => _place = value ? Place.Stack : Place.Layout;
        }
        public void Float() => _place = Place.Floating;
        public bool Floating => _place == Place.Floating;
        public bool InLayout => _place == Place.Layout;
        public bool HasCard => !InLayout;
        public int Parking;
        public volatile bool Parked;             // true = 被我们挪到了屏幕外面
        public bool MovedByUs;
        /// <summary>刚出现的窗口（Dock 打开应用 / 新开窗口）：直接落到舞台矩形，不走"挪走再还原"。</summary>
        public bool Fresh;
        /// <summary>Adopt 进来的窗口（之前最小化、没跟踪到）：还原动画从缩略图列的占位槽出发，"从缩略图里展开"。</summary>
        public WRect? AdoptFrom;
    }

    private sealed class Group
    {
        public int Id;
        public string ExePath = "";
        /// <summary>
        /// 非空 = 这是一个「应用组」的组（12-13）：成员由 AppSets 定义，整个组在内存里只有一个 Group 对象。
        /// 列里每个成员窗口仍有自己的一张卡；只有整组都被最小化时才多一张组卡片（见 ComputeSlots）。
        /// 空 = 普通组（一个 exe 一组，在列里的窗口一扇一张卡），和以前完全一样。
        /// </summary>
        public string SetId = "";
        /// <summary>应用组卡片在列里的命中 id（普通组为 0）。只有应用组才有。</summary>
        public int CardQuadId;
        public List<Win> Wins = new();
        public bool IsSet => SetId.Length > 0;
        /// <summary>这个组的成员 exe 顺序（普通组 = 只有一个 ExePath）。</summary>
        public List<string> MemberExes()
        {
            // 每次都新建列表：以前返回静态共享实例，调用方一旦改动就会串组
            if (!IsSet) return ExePath.Length > 0 ? new List<string> { ExePath } : new List<string>();
            return AppSets.Current.ById(SetId)?.Members is { } m ? new List<string>(m) : new List<string>();
        }
    }

    /// <summary>列里的槽位：普通卡一扇窗口一块；应用组是一张组卡片（成员窗口的贴纸在卡片内部）。</summary>
    private sealed class SlotMap
    {
        public readonly Dictionary<Win, WRect> Tiles = new();
        public readonly Dictionary<Group, WRect> Cards = new();
        public bool ContainsKey(Win w) => Tiles.ContainsKey(w);
        public bool TryGetValue(Win w, out WRect r) => Tiles.TryGetValue(w, out r);
    }

    private readonly Dispatcher _ui;
    private readonly Action? _onChanged;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private StageLayer? _layer;
    private StageLayout _layout = null!;
    private double _dpi = 1;
    /// <summary>缩略图列贴哪一侧（true = 右侧）。设置页改，切换时整列带动画滑过去。</summary>
    private bool _wantRight;
    /// <summary>缩略图列换边的待办（动画忙时先记下，Tick 空闲时重放）。</summary>
    private bool _sideQueued;
    /// <summary>退出全屏后"把图层放回来"的待办（动画忙时先记下，Tick 空闲时重放）。</summary>
    private bool _revealQueued;
    /// <summary>切虚拟桌面后的刷新待办：台前调度正忙（交接动画中）时先记下，Tick 空闲时重放。</summary>
    private bool _desktopSwitchQueued;

    // ---------------- 每个虚拟桌面一份台前调度状态 ----------------
    //
    // 旧做法：切走时把旧桌面的窗口全部"撤出跟踪 + SetWindowPos 摆回原位 + 丢纹理"，切回来再重新发现、
    // 重新抓图、重新演一遍交接 —— 慢（要等 DWM 解除遮蔽，实测 570ms+，而重发现只等 160ms，
    // 等不到就判定"空桌面"把图层藏掉，再也不会回来），而且窗口摆回原位又被挪走 = 用户看到的跳动。
    // 新做法：窗口原样留在原桌面（不挪、不还原、纹理不丢），状态按桌面 id 存档；
    // 切到哪个桌面就把哪个桌面的存档换进来、把场景推回去。回到老桌面是"零重排、零抓图"。
    private Guid _stageDesktop;                   // _wins/_groups 现在属于哪个桌面；Empty = 查不到 id，走旧路径
    private readonly Dictionary<Guid, (Dictionary<IntPtr, Win> Wins, List<Group> Groups, int StageGroupsSeen)> _desktopStash = new();
    private int _desktopRetryLeft;                // 注册表比遮蔽慢半拍时的重查次数
    private bool _hiddenForSwitch;                // 切走的那一刻先把图层收起来了，等刷新结算后要放回去
    private long _switchDoneAt;                   // 最近一次换桌面完成的时刻（_clock 毫秒）
    private IntPtr _foregroundFromStash;          // 前台变成了"别的桌面存档里的窗口"（Alt+Tab / 应用自己置前）：换桌面结算后要把它那一组切上舞台
    /// <summary>
    /// 刚换完桌面的结算保护期：目标桌面的窗口要几百毫秒才解除遮蔽（实测 570ms+），这段时间里
    /// "被跟踪的窗口还处于 cloak"不能当成"又切走了"的证据 —— 否则刚推回去的缩略图列会被再收起、
    /// 等遮蔽解除又冒出来，用户看到的就是闪一下 / 跳一下。保护期内只认桌面 id 的变化。
    /// </summary>
    private bool RecentlySwitched => _switchDoneAt != 0 && _clock.ElapsedMilliseconds - _switchDoneAt < 1200;
    private static readonly int[] DesktopDiscoverDelaysMs = { 0, 40, 80, 120, 160, 200, 260 };   // 累计 ~860ms，盖过 DWM 解除遮蔽

    private bool _enabled;
    private bool _suspended;
    private bool _busy;
    /// <summary>_busy 被置位的时刻：看门狗用它判断"这个 busy 是不是烂在手里没人还"。</summary>
    private long _busyAt;
    private Mode _mode = Mode.Off;
    private long _switchAt;
    private int _pendingGroupId;
    /// <summary>
    /// 挂起的"切到某个成员"（应用组）：交接动画忙时先把要切的成员窗口记下，
    /// 空闲后只把它送上去，而不是把整组铺上舞台（见 OnForeground）。
    /// </summary>
    private IntPtr _pendingMemberHwnd;
    /// <summary>开关换代计数：关掉/重新打开时 +1，正在跑的交接看到它变了就作废。</summary>
    private int _epoch;

    private readonly List<Group> _groups = new();
    private readonly Dictionary<IntPtr, Win> _wins = new();
    /// <summary>
    /// 「单独打开某个成员」的那些 exe（12-14 晚）：从 Dock / 点成员卡 / Alt+Tab 只把这一个成员送上舞台时记一笔，
    /// 它在舞台上就不在列里再挂自己那张卡（用户实测："点单个微信打开，微信缩略图还在上面"）。
    /// 整组上台的路径（点组卡 / 新建组当场并排 / Shift+点加一栏）会把这个组整组清掉 ——
    /// 并排时两个成员各自的卡照旧都留在列里（12-13 定的原样）。
    /// 判定只作用于「此刻真在舞台上」的窗口（见 ComputeSlots）：最小化 / 被切走后卡照常回列。
    /// </summary>
    private readonly HashSet<string> _soloMembers = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _iconTex = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>缩略图右上角 ✕ 的两张贴图（常态 / 指针压上去的 macOS 红）。0 = 还没建。</summary>
    private int _closeTex, _closeHotTex;
    /// <summary>
    /// 应用组卡片的底板纹理（1x1 深色，圆角/阴影由着色器画）。0 = 还没建好，
    /// 还没建好时组卡片退化成"没有底板的贴纸"，不会画不出来。
    /// </summary>
    private int _setCardTex;
    /// <summary>✕ 的直径（DIP）。卡片宽按屏宽在 108~252 DIP 之间变，✕ 保持这个物理大小。</summary>
    private const double CloseBadgeDip = 19;
    /// <summary>
    /// 被 ✕ 掉、但应用没真把窗口销毁的（Electron 常见：hide 或干脆不理 WM_CLOSE）。
    /// 值 = (进程 id, 记录时刻)：发现逻辑会跳过它们，避免"点了叉，缩略图又冒出来"。
    /// </summary>
    private readonly Dictionary<IntPtr, (uint Pid, long At)> _closedWins = new();
    /// <summary>
    /// 被 ✕ 掉的窗口多久之内不重新接管（毫秒）。要盖住"关窗前我们把窗口摆回原位"到
    /// "应用真销毁窗口"这段时间；也要够短，用户点了「未保存」的取消之后能很快回到台前调度。
    /// </summary>
    private const long ClosedWinGraceMs = 1500;
    /// <summary>AdoptWindow 记下的"还原动画出发点"（按 hwnd 记账，DiscoverAsync 建 Win 时取走）。</summary>
    private readonly Dictionary<IntPtr, WRect> _adoptFrom = new();
    /// <summary>搬不动（UIPI 丢弃 / 窗口不接受移动）的窗口只记一次日志，别每次交接都刷。</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<IntPtr, byte> _parkFailLogged = new();

    // ---------------- 提权让位（12-11d）----------------
    //
    // 12-11 两次装包提权（12:59 / 14:38）都死在同一个模式上：
    //   stage: drop hidden window hwnd=…Setup.exe      ← 台前调度刚动完安装器的窗口
    //   winEvent evt=0x16 hwnd=<consent 的窗口>        ← 0.4 秒后 UAC 提示窗收到"开始最小化"
    // 之后 consent.exe 一直挂在后台不退出（几小时后还在），提示却再没上过屏。
    // 无法证明是我们最小化的它，但也不需要证明：UAC 是系统里最脆的一条流程，
    // 提权期间台前调度一概不搬窗口，这条路径上就再没有我们的手。
    /// <summary>让位窗口期截止时刻（_clock 毫秒）。0 = 当前没在让位。</summary>
    private long _elevationHoldUntil;
    /// <summary>本段让位的起始时刻，只用来算日志里的时长。</summary>
    private long _elevationSeenAt;
    private bool _elevationHoldLogged;
    /// <summary>已经触发过让位的 consent.exe pid。只认新 pid，免得僵尸进程反复重新计时。</summary>
    private readonly HashSet<int> _elevationSeenPids = new();
    /// <summary>consent.exe 出现后让位多久（毫秒）。不能只要它在就一直让位 —— 实测它会挂几个小时不退。</summary>
    private const long ElevationHoldMs = 20000;
    private int _nextGroupId = 1;
    private int _nextTex = 1000;
    private int _nextQuadId = 1;
    /// <summary>诊断用：纹理 key → 第一次用它的 hwnd。两个窗口共用一个 key 时就能在 diag-capture 行看到 dup-with。</summary>
    private static readonly Dictionary<int, IntPtr> _texOwner = new();
    private static bool? _diagDump;
    /// <summary>上一轮看到的"舞台上有几组"（并排 = 2）。变了就重排：并排时一组关掉/最小化，剩下的要铺满。</summary>
    private int _stageGroupsSeen = 1;
    /// <summary>有窗口的状态变了但场景还没重推（动画中最小化的兜底），下一轮 Tick 补上。</summary>
    private bool _sceneStale;
    private long _anchorAt;
    /// <summary>悬停的卡片（只影响画面：抬高 + 放大一点）。</summary>
    private Win? _hoverWin;
    /// <summary>悬停的应用组卡片（组卡不是某扇窗口，单独记一个；同一时刻只会有一个在悬停）。</summary>
    private Group? _hoverGroup;
    /// <summary>有新的顶层窗口出现（Dock 的事件钩子会立刻推一下，不等 300ms 轮询）。</summary>
    private bool _discoverSoon;
    private bool _discoverQueued;
    /// <summary>
    /// 这个时刻之前的前台变化一律不当成"用户想切组"。
    /// 最小化之后系统会把焦点交给别的窗口，那个前台事件不代表用户想看别的应用 ——
    /// 12-06 用户要求：最小化后舞台空着，等他自己点缩略图，不要自动把别的应用推上来。
    /// </summary>
    private long _noAutoSwitchUntil;
    private const long NoAutoSwitchAfterMinimizeMs = 2000;
    /// <summary>上一次前台窗口（每次 OnForeground 都记）：用来判断这次变化是不是"上一扇刚被关掉后的系统自动顶替"。</summary>
    private IntPtr _lastForegroundHwnd;
    /// <summary>关掉舞台上的窗口后，这段时间内前台变化不算切组：关窗瞬间 Windows 会把前台自动交给某个窗口
    /// （常常是卡片列里停在屏幕外的那张），那不是用户选的。舞台空出来就留空、露出桌面（12-24 用户要求），
    /// 用户点 Dock 图标或侧边卡片才重新上台。和最小化后的抑制是同一套 _noAutoSwitchUntil。</summary>
    private const long NoAutoSwitchAfterCloseMs = 2000;

    // ---------------- 切换动画参数（12-06o：往"mac 那种一下就位"的手感调） ----------------
    //
    // 用户反馈："点切换其中一个窗口，其他窗口会往后退一下，整个屏幕会有点晃"。
    // 根因不是某一段动画不好，而是点下去那一瞬间"所有东西同时动"：两组代理在飞，
    // 卡片列还在按新组合重新居中/重排 —— 整屏一起位移就读成"晃"。
    // 12-06o 的做法是"飞行的代理先走，静态卡晚一拍、按列里的顺序用更软的弹簧落位"。
    // 12-07 用户实测仍反馈"往后退一下 / 整屏晃"：延迟 + 逐张错开实际是"整列先僵住、
    // 再一张张短促抽动"。改成整列同时起步、同一条软弹簧：读成一次平滑的让位。

    /// <summary>卡片列重排用的弹簧角频率（46 ≈ 200ms，30 ≈ 300ms）：比飞行慢一档，整列是"沉"过去不是"抽"过去。</summary>
    private const double StripReflowOmega = 30;
    /// <summary>静态卡重排的起手延迟（毫秒）。0 = 与代理同帧起步，不再先僵住 90ms。</summary>
    private const double StripReflowDelayMs = 0;
    /// <summary>相邻两张卡的起手间隔（毫秒）。0 = 整列一起动，不再一张张抽。</summary>
    private const double StripReflowStaggerMs = 0;
    /// <summary>舞台上让位的真窗口自己滑过去要多久（毫秒）。</summary>
    private const int SlideMs = 180;
    /// <summary>等让位窗口滑完的上限（毫秒）：超了就直接摆到位（无响应窗口的 SetWindowPos 会卡系统超时）。</summary>
    private const int SlideWaitMs = 500;
    /// <summary>
    /// 揭示真窗口时代理退场的淡出时长（毫秒）。以前 150ms：那一整段是"缩略图"和"真窗口"
    /// 两张画面在叠着溶，用户能直接看出来；压到 90ms 就只读成"清晰了一下"。
    /// </summary>
    private const double RevealFadeMs = 90;
    /// <summary>
    /// paint-wait 第一段预算（150ms）耗尽后的加时轮询（毫秒）。慢重绘应用（还原中的
    /// Chromium 系 / 微信）画出第一帧要 284ms+：旧版到硬上限就直接进入 90ms 淡出，
    /// "代理淡掉、下面还是没画完的黑窗"就是切换黑闪（12-07 实测 10:34:48 一次）。
    /// 加时期间代理原地盖着（画面是旧的但完整），画完才换高清纹理、才让淡出开始。
    /// </summary>
    private const int PaintRepollMs = 500;
    /// <summary>
    /// 高清代理纹理的显存预算（字节）：超过就退回 960px 卡片尺寸，多窗口的机器显存不会无限涨。
    /// 2560×1440 的窗口约 19.6MB，200MB 大约够 10 扇大窗口。
    /// </summary>
    private const long ProxyBudgetBytes = 200L * 1024 * 1024;
    /// <summary>
    /// 代理刷新时"高清"抓图的宽度上限（像素）。代理飞到位要盖住整扇真窗口，抓成舞台宽度就是 1:1；
    /// 但抓图 + 上传的开销全压在淡出前的关键路径上（12-09 实测中位 187ms，最慢 632ms）。
    /// 1600 在 90ms 的淡出里放大到约 1900px 宽的舞台只放大 1.19 倍，看不出软。
    /// </summary>
    private const int ProxyCaptureMaxWidth = 1600;
    /// <summary>卡片→舞台的入场弹簧角频率（58 ≈ 170ms 收敛）。A/B 手感用：40 会让过程更看得清。</summary>
    private const double EnterOmega = 58;
    /// <summary>舞台→卡片列的退场弹簧角频率（46 = 渲染层默认 OmegaMove）。</summary>
    private const double LeaveOmega = 46;
    /// <summary>入场代理相对旧组起步的延迟（毫秒）：先让旧界面退、新界面随后到。</summary>
    private const int EnterLeadMs = 140;
    /// <summary>
    /// 旧组真窗口停到屏幕外的最长等待（毫秒）。无响应窗口的 SetWindowPos 会卡到系统超时，
    /// 12-09 fly.log 08:45:57 实测 park=832ms —— 整次交接都在等它，画面完全静止。
    /// </summary>
    private const int ParkWaitMs = 150;
    /// <summary>停靠超时后，收尾再补停一次的延迟（毫秒）。</summary>
    private const int ParkRetryDelayMs = 400;
    /// <summary>
    /// 舞台代理到位（正对屏幕、盖住真窗口）时的圆角（物理像素）。
    /// Win10 的窗口是直角；Win11（Build 22000 起）系统圆角取 8px —— 官方文档只给枚举不给像素值，
    /// 8 是常见测量值，Win11 上未实测（见 CHANGELOG 12-07c）。
    /// </summary>
    private readonly double _stageRadiusPx =
        Environment.OSVersion.Version.Build >= 22000 ? 8 : 0;
    /// <summary>上次重算"缩略图列有没有被界面压住"的时刻（鼠标钩子里节流用）。</summary>
    private long _coverAt;

    private DispatcherTimer? _tick;
    /// <summary>上次巡检「单独窗口手动位置」的时刻与最近一次记账时刻（SoloRects 落盘节流用）。</summary>
    private long _soloScanAt;
    private long _soloDirtyAt;

    // ---------------- 切桌面盖子（12-08d）----------------
    /// <summary>后台周期抓屏（切换前备好一帧干净的旧桌面）。</summary>
    private StageCover? _cover;
    private volatile bool _coverActive;
    private volatile bool _switchRunning;
    /// <summary>盖子 + 补画在盖子上面的旧卡片（退出时一起滑走淡出）。</summary>
    private List<StageQuad> _coverQuads = new();
    private const int CoverQuadId = 900_001;
    private const int CoverTexKey = 900_001;
    private const int CoverCopyIdOffset = 1_000_000;
    private const double CoverExitMs = 260;
    private const double CoverExitOmega = 24;
    /// <summary>盖子退出时顺着切换方向滑多远（占屏宽的比例）。滑一点 + 淡出，既有方向感又不用整屏滑完。</summary>
    private const double CoverShiftRatio = 0.08;
    /// <summary>盖子最晚要在遮蔽信号后多少毫秒内盖上；再晚系统动画已经播开，盖旧桌面等于闪回。</summary>
    private const long CoverMaxLateMs = 100;
    /// <summary>盖子盖上之后，最多等正在演的流程多少毫秒；超时还不空闲就撤盖子走原路径，不硬闯。</summary>
    private const long CoverBusyWaitMs = 3000;
    private long _lastCloakAt;
    private int _switchReruns;
    /// <summary>盖子纹理预热（启用台前调度时先传一次；舞台可见前等它完成）。</summary>
    private Task? _warmTask;

    public bool Enabled => _enabled;
    public bool Busy => _busy;
    /// <summary>缩略图列当前贴哪一侧。</summary>
    public bool StackRight => _wantRight;

    /// <summary>
    /// 台前调度开着时，缩略图列那一侧要从工作区里让出来的宽度（物理像素）：列 + 外边距，也就是舞台的起始边。
    /// Dock 侧拿它注册 AppBar，最大化窗口就从列右边开始，不会横跨到列上。没开 = 0。
    /// </summary>
    public double StackReservePx
    {
        get
        {
            if (!_enabled || _layout == null) return 0;
            var v = _layout.Virtual;
            return _layout.Right ? v.Right - _layout.Stage.Right : _layout.Stage.Left - v.Left;
        }
    }

    /// <summary>台前调度开了/关了、或者列换边之后触发：Dock 侧按 <see cref="StackReservePx"/> 重新登记工作区让位。</summary>
    public event Action? StackReserveChanged;

    /// <summary>
    /// 右键点了缩略图卡片：调度器把菜单项组好，Dock 窗口负责用自己那套样式弹出来（12-13）。
    /// 坐标是屏幕物理像素。在 UI 线程回调。
    /// </summary>
    public event Action<StageCardMenu>? CardMenuRequested;

    /// <summary>工作区变了（Dock 注册/注销 AppBar）之后：图层窗口要是被 shell 挪了，摆回原位。</summary>
    public void ReassertLayerBounds() => _layer?.ReassertBounds();

    /// <summary>
    /// 工作区变过之后（Dock 重新登记缩略图列的 AppBar：列换边、Explorer 重启）调用。
    /// 停在屏幕外的窗口可能被挪回了屏幕里（12-12 实测 WorkBuddy：工作区一变就被对到屏幕右边缘），
    /// 卡片列里的窗口就那样亮在舞台上。把"该在列里、却回到了屏幕上"的再停回去。
    /// 交接进行中不动：那时窗口本来就在路上。
    /// </summary>
    public void ReparkStrays()
    {
        if (!_enabled || _suspended || _busy || _mode != Mode.Idle) return;
        try
        {
            var parkLeft = _layout.Virtual.Right + 60;
            foreach (var w in _wins.Values.ToList())
            {
                if (!w.InStack || Native.IsIconic(w.Hwnd)) continue;
                var now = RunningApps.WindowRectPx(w.Hwnd);
                if (now == null || now.Value.Left >= parkLeft - 8) continue;
                RunLog.AppendFly($"stage: stacked window is back on screen -> park again " +
                                 $"hwnd={w.Hwnd} exe={System.IO.Path.GetFileName(w.ExePath)} at={now.Value.Left:0},{now.Value.Top:0}");
                Park(w);
            }
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("stage: repark strays failed " + ex.Message);
        }
    }

    /// <summary>开启台前调度收尾之后延迟一会儿再巡一遍（这时忙标记已经放开）；正忙着就隔一秒再看，最多三轮。</summary>
    private async Task ReparkStraysLaterAsync(int epoch)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try { await Task.Delay(1200); } catch { return; }
            if (epoch != _epoch) return;                       // 中途关了 / 重新开了：这一轮作废
            if (!_enabled || _busy || _mode != Mode.Idle) continue;
            try { ReparkStrays(); } catch { /* 巡不到就等下一次工作区变化 */ }
            return;
        }
    }

    /// <summary>左键按下那一刻指针底下是哪扇顶层窗口、它当时在哪：用来判断"这次按下是不是在挪窗口"。</summary>
    private IntPtr _pressWin;
    private Native.RECT _pressRect;
    private bool _pressKnown;

    /// <summary>这一次按下确实在挪窗口（系统的移动循环开着，或者那扇窗口挪了）。钩子线程写、渲染线程读。</summary>
    private volatile bool _windowDrag;

    /// <summary>这扇窗口是否被台前调度跟踪（Dock 侧用来决定拦不拦最小化、认不认领）。</summary>
    public bool Handles(IntPtr hwnd) => _enabled && _wins.ContainsKey(hwnd);

    public StageManager(Dispatcher ui, double dpi, Action? onChanged = null)
    {
        _ui = ui;
        _dpi = dpi > 0.1 ? dpi : 1;
        _onChanged = onChanged;
        _wantRight = AppSettings.Current.StageStackRight;
        _openMode = AppSettings.Current.StageMode;
        VirtualDesktop.AnyCloaked += OnAnyCloaked;
    }

    // ---------------- 忙标记（带自愈） ----------------
    //
    // 12-06 用户反馈"开启台前调度经常界面卡住不动"。根因之一就在这里：
    // 以前 EnableAsync 的 finally 写的是 `if (epoch == _epoch) _busy = false;` ——
    // 开启过程中只要被 Disable/Suspend 打断（它们会 _epoch++），这个 _busy 就再也没人清。
    // 之后所有入口（EnableAsync / Tick / TickAsync）看到 _busy 直接 return，
    // 台前调度彻底瘫痪，点了开关也没反应。
    //
    // 现在：任何持有者退出时无条件归还；另有看门狗兜底，_busy 挂了超过 8 秒就当它烂了。

    private void EnterBusy()
    {
        _busy = true;
        _busyAt = _clock.ElapsedMilliseconds;
    }

    private void LeaveBusy() => _busy = false;

    /// <summary>看门狗：_busy 被某个早已放弃的流程攥在手里超过 8 秒 → 强制归还。</summary>
    private void ReapStaleBusy(long now)
    {
        if (!_busy) return;
        if (now - _busyAt <= 8000) return;
        RunLog.AppendFly($"stage: stale busy for {now - _busyAt}ms -> reclaimed");
        _busy = false;
        if (_mode == Mode.Switching) ForceRecover();
    }

    // ---------------- 开关 ----------------

    public void SetEnabled(bool on)
    {
        if (on == _enabled) return;
        if (on) { _suspended = false; _ = EnableAsync(); }
        else Disable(animated: true);
    }

    public void Toggle() => SetEnabled(!_enabled);

    /// <summary>
    /// 真全屏应用出现（视频全屏 / 浏览器 F11）：只把台前调度**自己的图层**收起来，窗口一概不动。
    ///
    /// 以前这里是 `Disable(animated:false)`：把所有窗口还原回原位、撤销台前调度，
    /// 退出全屏再跑一遍 EnableAsync（重新开启动画 + 重新排版）—— 用户看到的就是
    /// "一全屏，台前调度就被关掉了"。真正该藏的只有缩略图列（两张分层窗口会盖在全屏画面上）。
    /// 舞台上的真窗口本来就被全屏窗口盖住，卡片列里的窗口本来就在屏幕外，都不需要动。
    /// </summary>
    public void Suspend()
    {
        if (!_enabled || _suspended) return;
        _suspended = true;
        HideSplitTools();
        _hoverWin = null;
        ClearFloatingRequests();
        _pendingGroupId = 0;
        _tick?.Stop();          // 全屏期间不发现/不重排窗口：正在全屏的那个也不能被我们挪
        _ = HideLayersForFullscreenAsync();
    }

    /// <summary>
    /// 藏图层。正在跑的交接会在收尾时自己 Show 一遍图层，所以先等它空闲，藏完再复查一次。
    /// </summary>
    private async Task HideLayersForFullscreenAsync()
    {
        var sw = Stopwatch.StartNew();
        while ((_busy || _mode != Mode.Idle) && _suspended && sw.ElapsedMilliseconds < 4000)
            await Task.Delay(30);
        if (!_suspended || !_enabled) return;
        HideStageLayers();
        await Task.Delay(120);
        if (_suspended && _enabled) HideStageLayers();
        RunLog.AppendFly("stage: fullscreen -> thumbnails hidden (windows untouched)");
    }

    private void HideStageLayers()
    {
        HideSplitTools();
        try
        {
            _layer?.Show(false, false);
            _layer?.UpdateScene(new StageScene());   // 清空场景：下次显示的第一帧别闪出旧代理
        }
        catch { /* 藏失败不影响全屏本身 */ }
    }

    /// <summary>退出全屏：把图层放回来（窗口还是原来那些位置，只重建卡片场景）。</summary>
    public void Resume()
    {
        if (!_enabled || !_suspended) return;
        _suspended = false;
        RefreshStagedRects();       // 全屏改过窗口矩形：刷新记账，别拿旧矩形当下一次动画的起点
        _revealQueued = false;
        StartTick();
        if (_busy || _mode != Mode.Idle) { _revealQueued = true; return; }
        RevealStageLayers();
        // 全屏期间可能切过虚拟桌面：退出全屏后按"当前桌面"重刷一遍（无窗口桌面自动隐藏）
        OnDesktopSwitched();
    }

    private void RevealStageLayers(string why = "fullscreen exited")
    {
        if (!_enabled || _layer == null) return;
        try
        {
            var cards = _wins.Values.Any(w => w.HasCard && w.TexKey != 0);
            _layer.Show(true, false);
            _layer.UpdateScene(SteadyScene());
            if (cards) _layer.AnchorBack();
        }
        catch { /* 显示失败下一轮 Tick 还会再推一次 */ }
        RunLog.AppendFly($"stage: {why} -> thumbnails back (cards={_wins.Values.Count(w => w.InStack && w.TexKey != 0)})");
    }

    /// <summary>
    /// 舞台上的真窗口重新量一遍矩形。全屏/退出全屏会把窗口撑满又还原，
    /// 我们记着的 RectPx 就旧了 —— 下一次交接的起飞点会从错的地方开始。
    /// </summary>
    private void RefreshStagedRects()
    {
        foreach (var w in _wins.Values)
        {
            if (w.InStack || w.Parked || Native.IsIconic(w.Hwnd)) continue;
            try
            {
                var r = RunningApps.VisibleRectPx(w.Hwnd);
                if (r != null && RunningApps.IsUsableRect(r.Value))
                {
                    w.RectPx = r.Value;
                    w.SizePx = r.Value;
                }
            }
            catch { /* 单个窗口量不到不影响其它 */ }
        }
    }

    /// <summary>
    /// 开启。有动画：每扇窗口的代理从它自己现在的位置出发，
    /// 当前前台那一组滑到舞台、其余组滑进左侧卡片列（苹果的行为：开启后台前调度不空屏）。
    /// </summary>
    private async Task EnableAsync()
    {
        // 上一段"关闭动画"还在跑：等它收完再开，否则两层会抢同一个场景
        var swWait = Stopwatch.StartNew();
        while (_busy && swWait.ElapsedMilliseconds < 2000) await Task.Delay(30);
        if (_busy)
        {
            // 等不到就当它烂了（见 ReapStaleBusy），不能一走了之 —— 那样 _enabled 永远起不来
            RunLog.AppendFly("stage: enable waited 2s for busy, reclaiming");
            LeaveBusy();
            if (_mode == Mode.Switching) ForceRecover();
        }
        EnterBusy();
        var epoch = ++_epoch;
        try
        {
            _enabled = true;
            _stageDesktop = CurrentDesktopOrEmpty();
            _desktopStash.Clear();
            _hiddenForSwitch = false;
            _layout = StageLayout.Compute(_dpi, _wantRight);
            // 先让工作区把缩略图列那一条让出来，再去挪窗口。工作区一变，系统（或应用自己）会把一些窗口
            // 挪回屏幕里 —— 12-12 实测：列的 AppBar 一登记，停在屏幕外的 WorkBuddy 窗口被对到屏幕右边缘。
            // 等它们挪完我们再收，窗口就不会在收进卡片列之后又被拉回舞台上。
            RaiseStackReserveChanged();
            if (_layer == null)
            {
                var l = new StageLayer();
                if (!l.Initialize(_ui, _layout))
                {
                    _enabled = false;
                    return;
                }
                l.Click += OnStageClick;
                l.HoverChanged += OnCardHover;
                l.DodgeEnded += OnDodgeEnded;
                l.CloseRequested += OnCardCloseRequested;
                l.CardMenu += OnCardRightClick;
                l.SetDragDetector(() => _windowDrag);   // "按着左键"要确实在挪窗口才算拖拽，见 TrackWindowDrag
                _layer = l;
            }
            _layer.UpdateSide(_layout);
            _layer.SetStackNearHit(_layout.PointerNearStack);
            if (_cover == null)
            {
                // 盖满整个虚拟屏：实测 GDI 抓屏连顶栏和 Dock 图标都抓得到，
                // 所以盖子期间它们也一起"定住"，不会出现盖子边缘露出新桌面窗口的缺口
                var v = _layout.Virtual;
                _cover = new StageCover(v);
                _cover.Start();
            }
            _warmTask ??= WarmCoverTextureAsync();

            // macOS 的台前调度不盖桌面：桌面照常可见，只是窗口被收走。所以这里不抓任何背景。
            await DiscoverAsync();
            await EnsureIconsAsync();
            EnsureCloseGlyphs();
            EnsureSetCardTexture();
            if (epoch != _epoch) return;

            _mode = Mode.Idle;
            if (_wins.Count == 0)
            {
                _stageGroupsSeen = 0;
                StartTick();
                RunLog.AppendFly("stage: enabled (no windows)");
                return;
            }

            // 前台那一组留在舞台上，其余组缩进缩略图列。
            // 注意前台组走 fromOverride 路径（窗口留在原位演滑入），所以要清掉 Fresh：
            // Fresh 的"直接落位不演动画"是给新打开的窗口用的，开启时对前台组不适用
            // （开启时前台组已经摆在用户眼前，从原位滑到舞台才对）。
            var fg = Native.GetForegroundWindow();
            var keepGroup = _wins.TryGetValue(fg, out var fw) ? fw.GroupId : 0;
            if (keepGroup == 0)
                keepGroup = _wins.Values.GroupBy(w => w.GroupId).OrderByDescending(g => g.Count()).First().Key;
            var toStage = _wins.Values.Where(w => w.GroupId == keepGroup).ToList();
            // 前台窗口属于应用组时只送它所属的那个成员（"单独打开成员 = 只开它自己"）：
            // 整组一起上台又只按一栏排，几个成员会叠成一摞。
            if (_groups.Any(g => g.Id == keepGroup && g.IsSet))
            {
                var member = fw != null && fw.GroupId == keepGroup ? fw.ExePath : toStage[0].ExePath;
                toStage = toStage.Where(w => SameExe(w.ExePath, member)).ToList();
            }
            var toStack = _wins.Values.Where(w => !toStage.Contains(w)).ToList();
            foreach (var w in toStage) w.Fresh = false;

            // 此刻所有窗口都还在屏幕上：代理从每扇窗口自己现在的位置出发
            var from = new Dictionary<Win, WRect>();
            foreach (var w in _wins.Values) from[w] = w.RectPx;

            // 舞台亮出来之前先等盖子可用：没有快照/纹理的那一次切换只能硬切，
            // 正是用户说的"第一次切换会乱一点"。等不到也不阻塞（最多 700ms）。
            await WaitCoverReadyAsync(700);

            _layer.Show(true, true);
            _layer.AnchorBack();
            await TransitionAsync(toStack, toStage, from, skipCapture: true, delayMs: 0, epoch: epoch);
            _stageGroupsSeen = StageColumnCount();

            StartTick();
            RunLog.AppendFly($"stage: enabled groups={_groups.Count} wins={_wins.Count} " +
                             $"staged={_wins.Values.Count(w => !w.InStack)} mode={_openMode}");
            _onChanged?.Invoke();
            // 开启前工作区先让出了缩略图列那一条：有的应用反应慢，窗口被我们收走之后才把自己挪回屏幕里。
            // 稍后再巡一遍，别让它亮在舞台上。
            _ = ReparkStraysLaterAsync(epoch);
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("stage: enable failed " + ex);
        }
        finally
        {
            // 无条件归还：以前是 `if (epoch == _epoch) _busy = false;`，被 Disable/Suspend 打断
            // （它们会 _epoch++）时 _busy 永远没人清，台前调度就此瘫痪。
            LeaveBusy();
            // 开成了（或者没开成）都让 Dock 按现在的状态登记/撤销工作区让位
            RaiseStackReserveChanged();
        }
    }

    /// <summary>关闭。animated = true 时先把所有窗口的代理滑回原位再揭开（丝滑收场）。</summary>
    public void Disable(bool animated = true)
    {
        if (!_enabled) return;
        SoloRects.Save();   // 单独位置存档立刻落盘：关掉台前调度 Wins 就清空了
        _enabled = false;
        _epoch++;
        CloseSplitTools();
        _split = null;
        _joiningSet.Clear();
        _tick?.Stop();
        StopCover();
        RaiseStackReserveChanged();     // 列不在了，工作区让位也该还回去
        _pendingGroupId = 0;
        _hoverWin = null;
        ClearFloatingRequests();
        _returnFloats = false;
        _discoverSoon = false;
        _soloMembers.Clear();           // 关掉就没有"单独打开的成员"这回事了
        if (!animated || _layer == null || _wins.Count == 0)
        {
            _mode = Mode.Off;
            RestoreAllInstantly(keepTextures: false);
            try { _layer?.UpdateScene(new StageScene()); } catch { }   // 同上：不留幽灵帧
            return;
        }
        _ = DisableAnimatedAsync();
    }

    /// <summary>
    /// 关闭动画：每扇窗口的代理从当前位置（舞台矩形 / 卡片槽位）滑回它自己的原始矩形，
    /// 真窗口在代理下面先还原好，最后代理淡出、图层收起。
    /// </summary>
    private async Task DisableAnimatedAsync()
    {
        var epoch = _epoch;
        EnterBusy();
        // RestoreAllInstantly 结尾会清空 _wins：窗口纹理名单要在清空前留住，
        // finally 里才能把它们真正从 GPU 释放（以前每次带动画关闭都漏一整批）。
        var allWins = _wins.Values.Concat(StashedWins()).ToList();
        try
        {
            // 正在跑的交接要先走完，否则它会把我们刚摆正的窗口又挪走
            var sw = Stopwatch.StartNew();
            while (_mode == Mode.Switching && sw.ElapsedMilliseconds < 2500) await Task.Delay(30);

            var layer = _layer;
            if (layer == null) { RestoreAllInstantly(keepTextures: false); return; }

            _mode = Mode.Switching;
            var slots = ComputeSlots();
            var scene = new StageScene();          // 卡片也交给过渡层画：两层不会各画一份
            var i = 0;
            foreach (var w in _wins.Values)
            {
                if (w.TexKey == 0) continue;
                var from = !w.InStack
                    ? w.RectPx
                    : (slots.TryGetValue(w, out var s) ? s : w.RectPx);
                scene.Above.Add(MakeQuad(w, w.AboveQuadId, from, w.OrigPx,
                    delayMs: Math.Min(i++, 7) * 14, alpha: 1, hitTest: false, above: true,
                    fromTilt: !w.InStack ? 0 : 1));
            }
            layer.Show(true, true);
            layer.UpdateScene(scene);
            await layer.WaitForSceneAsync(300);
            if (epoch != _epoch) return;

            // 12-06g 修"关闭时全部窗口闪一下"：WaitForSceneAsync 只代表"第一帧画完"，
            // 代理才刚离开起点几个像素 —— 以前就在这时把真窗口 SetWindowPos 跳回原位，
            // 代理还没飞到、原位先冒出一份真身，闪完才被盖住。
            // 正确顺序：第一帧盖住当前位置 → 舞台上的真窗口先撤到屏幕外（卡片列里的本来就在屏外）
            // → 等代理全部飞到各自原位 → 真窗口在代理下面还原 → 代理淡出。全程任何时刻只有一份可见。
            var toParkOff = _wins.Values.Where(w => !w.InStack && !Native.IsIconic(w.Hwnd)).ToList();
            if (toParkOff.Count > 0)
                await Task.Run(() => Parallel.ForEach(toParkOff, new ParallelOptions { MaxDegreeOfParallelism = 4 }, w =>
                {
                    try { Park(w); } catch { /* 单个失败不影响其它 */ }
                }));
            if (epoch != _epoch) return;

            await WaitSettledAsync(1200);
            if (epoch != _epoch) return;

            // 真窗口全部回原位（此刻代理已经盖在原位上，看不到跳变）
            RestoreAllInstantly(keepTextures: true);

            // 代理原地淡出，露出已经就位的真窗口
            var fade = new StageScene();
            foreach (var q0 in scene.Above)
            {
                var q = q0;
                q.Alpha = 0;
                fade.Above.Add(q);
            }
            layer.UpdateScene(fade);
            await Task.Delay(220);
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("stage: disable anim failed " + ex.Message);
            RestoreAllInstantly(keepTextures: false);
        }
        finally
        {
            _mode = Mode.Off;
            if (_layer != null)
            {
                _layer.Show(false, false);
                foreach (var w in allWins)
                    if (w.TexKey != 0) { try { _layer.DropTexture(w.TexKey); } catch { } }
                DropAllTextures();      // 图标纹理（_wins 已清空，里面的循环自然为空）
                // 清空过渡层场景：留着的话下次开启 Show 的第一帧会把这批已解散的
                // 代理原样画出来闪一帧（12-06g 幽灵帧）。
                _layer.UpdateScene(new StageScene());
            }
            LeaveBusy();
            _onChanged?.Invoke();
        }
    }

    /// <summary>把所有被我们挪过的窗口放回它原来的位置（不动用户自己最小化的窗口）。</summary>
    private void RestoreAllInstantly(bool keepTextures)
    {
        try
        {
            var v = _layout != null ? _layout.Virtual : new WRect(0, 0,
                Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN),
                Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN));

            // 别的桌面存档里的窗口也一并放回原位（关闭台前调度时用户可能正停在另一个桌面）
            foreach (var w in _wins.Values.Concat(StashedWins()).ToList())
            {
                try
                {
                    if (Native.IsIconic(w.Hwnd))
                    {
                        // 最小化中的窗口不能 SetWindowPos（会被忽略），但它的"还原落点"停在 placement 里。
                        // 被我们停靠到屏幕外之后又最小化的窗口（Win+D / 程序自己收起），还原落点
                        // 仍是屏幕外 —— 用户点开它界面就"不见了"。这里趁退出把 placement 纠回屏幕内。
                        var pl = new Native.WINDOWPLACEMENT { length = System.Runtime.InteropServices.Marshal.SizeOf<Native.WINDOWPLACEMENT>() };
                        if (Native.GetWindowPlacement(w.Hwnd, ref pl) &&
                            RunningApps.IsUsableRect(w.OrigPx) && w.OrigPx.Right > v.Right - 8)
                        {
                            var o = w.OrigPx;
                            var onScreen = o.Left >= v.Right - 200 ? new WRect(v.Left + 160, v.Top + 160, o.Width, o.Height) : o;
                            pl.rcNormalPosition = new Native.RECT
                            {
                                Left = (int)onScreen.Left, Top = (int)onScreen.Top,
                                Right = (int)(onScreen.Left + onScreen.Width), Bottom = (int)(onScreen.Top + onScreen.Height),
                            };
                            Native.SetWindowPlacement(w.Hwnd, ref pl);
                            RunLog.AppendFly($"stage: fixed iconic restore pos hwnd={w.Hwnd} -> {RunLog.F(onScreen.Left)},{RunLog.F(onScreen.Top)}");
                        }
                        continue;
                    }
                    if (w.Parked || w.MovedByUs)
                        Native.SetWindowPos(w.Hwnd, IntPtr.Zero,
                            (int)w.OrigPx.Left, (int)w.OrigPx.Top,
                            (int)w.OrigPx.Width, (int)w.OrigPx.Height,
                            0x0004 | 0x0010);
                }
                catch { /* 单个窗口还原失败不影响其它 */ }
                finally { EnableTransitions(w.Hwnd); }
            }
        }
        catch { }

        if (!keepTextures && _layer != null) DropAllTextures();
        _groups.Clear();
        _wins.Clear();
        _desktopStash.Clear();
        _stageDesktop = Guid.Empty;
        _stageGroupsSeen = 0;
        _hiddenForSwitch = false;
        _closedWins.Clear();        // 台前调度关掉了：「被 ✕ 掉」的记录也一起作废，下次开启重新接管
        _hoverWin = null;
        _onChanged?.Invoke();
    }

    private void DropAllTextures()
    {
        if (_layer == null) return;
        foreach (var w in _wins.Values.Concat(StashedWins()))
            if (w.TexKey != 0) _layer.DropTexture(w.TexKey);
        foreach (var key in _iconTex.Values) _layer.DropTexture(key);
        _iconTex.Clear();
        // ✕ 贴图也一起放掉：下次开启时 EnsureCloseGlyphs 会重新上传
        if (_closeTex != 0) { _layer.DropTexture(_closeTex); _closeTex = 0; }
        if (_closeHotTex != 0) { _layer.DropTexture(_closeHotTex); _closeHotTex = 0; }
    }

    public void Dispose()
    {
        VirtualDesktop.AnyCloaked -= OnAnyCloaked;
        try { Disable(animated: false); } catch { }
        StopCover();
        try { _layer?.Dispose(); } catch { }
        _layer = null;
    }

    // ---------------- 外部事件 ----------------

    /// <summary>
    /// 用户切了虚拟桌面（Dock 的桌面切换事务里调用）：台前调度只接管"当前桌面"的窗口。
    /// 1) 切走的那一刻先把全桌面可见的缩略图图层收起来（别在新桌面上露旧桌面的卡片）；
    /// 2) 旧桌面的窗口原样存档（不挪、不还原、纹理不丢），换入新桌面的存档 —— 回到去过的桌面是
    ///    "零重排、零抓图、不演交接"，没有跳动；
    /// 3) 没来过的桌面：重新发现窗口，等待拉长到 ~860ms 盖过 DWM 解除遮蔽的延迟；
    /// 4) 当前桌面没有任何打开的软件界面 → 台前调度整体隐藏（用户要求：空桌面不显示）。
    /// </summary>
    public void OnDesktopSwitched()
    {
        if (!_enabled || _suspended || _layer == null) return;
        // 遮蔽事件里已经先一步盖上盖子了：Dock 侧这个去抖信号不用再做任何事
        if (_switchRunning || _coverActive) return;
        var cur = CurrentDesktopOrEmpty();
        if (cur != Guid.Empty && _stageDesktop != Guid.Empty && cur != _stageDesktop)
        {
            // 这条路本来就是去抖 150ms 之后才来的：按遮蔽事件的时刻算，多半已经超过盖子的时限
            _ = RunCoveredSwitchAsync(cur, _lastCloakAt > 0 ? _lastCloakAt : _clock.ElapsedMilliseconds);
            return;
        }
        _desktopRetryLeft = 8;
        RequestDesktopRefresh();
    }

    private void RequestDesktopRefresh()
    {
        if (!_enabled || _suspended || _layer == null) return;
        if (_switchRunning || _coverActive) return;   // 盖子流程正在处理这次切换
        // 缩略图列的两张图层是"全桌面可见"的：用户切走的这一刻它们还在画旧桌面的卡片。
        // 能确认“被跟踪的窗口已经被 cloak” = 真的切走了，立刻把图层收起来，别在新桌面上露一帧旧缩略图。
        if (!_hiddenForSwitch)
        {
            var cur = CurrentDesktopOrEmpty();
            var differs = cur != Guid.Empty && _stageDesktop != Guid.Empty && cur != _stageDesktop;
            if (differs || (!RecentlySwitched && AnyTrackedWindowCloaked()))
            {
                _hiddenForSwitch = true;
                HideStageLayers();
            }
        }
        if (_busy || _mode != Mode.Idle) { _desktopSwitchQueued = true; return; }
        _ = RunDesktopSwitchAsync();
    }

    private async Task RunDesktopSwitchAsync()
    {
        if (!_enabled || _suspended || _layer == null || _busy || _mode != Mode.Idle) return;
        EnterBusy();
        try { await DesktopSwitchRefreshCore(); }
        catch (Exception ex) { RunLog.AppendFly("stage: desktop switch failed " + ex.Message); }
        finally { LeaveBusy(); }
    }

    private static Guid CurrentDesktopOrEmpty()
    {
        try { return VirtualDesktop.TryGetCurrentDesktopId(out var id, forceRefresh: true) ? id : Guid.Empty; }
        catch { return Guid.Empty; }
    }

    /// <summary>被跟踪的（非最小化）窗口里有没有被 DWM cloak 的：正常情况下当前桌面上的窗口不会被 cloak。</summary>
    private bool AnyTrackedWindowCloaked()
    {
        try
        {
            foreach (var w in _wins.Values)
            {
                if (!Native.IsWindow(w.Hwnd) || Native.IsIconic(w.Hwnd)) continue;
                if (Native.DwmGetWindowAttribute(w.Hwnd, Native.DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
                    return true;
            }
        }
        catch { /* 查不到就当没被遮蔽 */ }
        return false;
    }

    private void ScheduleDesktopRetry(int delayMs)
    {
        _ = Task.Delay(delayMs).ContinueWith(_ =>
        {
            try { _ui.BeginInvoke(new Action(RequestDesktopRefresh)); }
            catch { /* 正在退出 */ }
        });
    }

    /// <summary>刷新结算（没切、或已经换好）：把切走时收起的图层按现状放回去 / 空桌面就保持隐藏。</summary>
    private void FinishDesktopRefresh()
    {
        if (!_hiddenForSwitch) return;
        _hiddenForSwitch = false;
        if (_wins.Count > 0) RevealStageLayers("desktop unchanged"); else HideStageLayers();
    }

    /// <summary>桌面切换的核心刷新（调用方需已持 _busy）。</summary>
    private async Task DesktopSwitchRefreshCore()
    {
        if (!_enabled || _suspended || _layer == null) return;
        var epoch = _epoch;
        try
        {
            var target = CurrentDesktopOrEmpty();

            // 查不到桌面 id（极老系统 / 精简镜像）：退回旧路径 —— 撤掉别的桌面的窗口 + 重新发现
            if (target == Guid.Empty || _stageDesktop == Guid.Empty)
            {
                await DesktopSwitchLegacyCore();
                _stageDesktop = CurrentDesktopOrEmpty();
                _hiddenForSwitch = false;
                return;
            }

            if (target == _stageDesktop)
            {
                // 没切；或者注册表比 cloak 慢半拍：被跟踪的窗口已经被遮蔽说明其实切走了，稍后再查一次
                if (!RecentlySwitched && AnyTrackedWindowCloaked())
                {
                    if (_desktopRetryLeft > 0)
                    {
                        _desktopRetryLeft--;
                        ScheduleDesktopRetry(80);
                        return;
                    }
                    // 重查了几轮注册表还是没变、窗口却一直被遮蔽：当作"查不到桌面 id"，退回旧路径结算。
                    // 桌面 id 先清空：此刻 _wins 的归属不可信，下一次切换时按旧路径重新认。
                    RunLog.AppendFly("stage: desktop id never changed but windows are cloaked -> legacy refresh");
                    await DesktopSwitchLegacyCore();
                    _stageDesktop = Guid.Empty;
                    _hiddenForSwitch = false;
                    return;
                }
                _desktopRetryLeft = 0;
                FinishDesktopRefresh();
                return;
            }

            // 真的换桌面了：旧桌面这批窗口原样存档（一个都不动），再换入目标桌面的存档
            var fromDesk = _stageDesktop;
            StashCurrentDesktop();
            _stageDesktop = target;
            _desktopRetryLeft = 0;
            _switchDoneAt = _clock.ElapsedMilliseconds;
            _layer.FollowDesktop();      // 图层窗口万一没跟过来，先搬到当前桌面

            var restored = false;
            if (_desktopStash.Remove(target, out var saved))
            {
                RestoreDesktopFromStash(saved);
                restored = _wins.Count > 0;
            }

            if (restored)
            {
                // 窗口原封不动，只要把场景推回去：零重排、零抓图、不演交接
                _hiddenForSwitch = false;
                RevealStageLayers("desktop restored");
                // 用户是点了这个桌面上"缩在列里"的某扇窗口过来的（Alt+Tab 等）：把它那一组切上舞台
                var fgHwnd = _foregroundFromStash != IntPtr.Zero ? _foregroundFromStash : Native.GetForegroundWindow();
                _foregroundFromStash = IntPtr.Zero;
                if (_wins.TryGetValue(fgHwnd, out var fgWin) && fgWin.InStack && !Native.IsIconic(fgHwnd))
                {
                    if (WantsFloating(fgWin)) _pendingFloat = (fgWin, false);
                    else _pendingGroupId = fgWin.GroupId;
                }
                RunLog.AppendFly($"stage: desktop {Short(fromDesk)} -> {Short(target)} restored groups={_groups.Count} wins={_wins.Count}");
                return;
            }

            // 这个桌面还没来过（或存档里的窗口都没了）：发现窗口。
            // 切桌面瞬间 DWM 还没解除新桌面窗口的遮蔽（Dock 侧实测 570ms+），只等 160ms 就判"空桌面"
            // 会把图层藏掉再也不回来 —— 这是"切回来台前调度消失"的根因。逐步拉长等待，最多 ~860ms。
            List<Win>? fresh = null;
            foreach (var delay in DesktopDiscoverDelaysMs)
            {
                if (delay > 0) await Task.Delay(delay);
                if (epoch != _epoch) return;
                fresh = await DiscoverAsync();
                if (epoch != _epoch) return;
                if (fresh.Count > 0) break;
            }

            // 等的这段时间里用户又切走了：新发现的窗口属于别的桌面，撤掉，让排队的刷新按新桌面重来
            if (fresh is { Count: > 0 } && CurrentDesktopOrEmpty() != target)
            {
                DropWins(fresh);
                _desktopSwitchQueued = true;
                return;
            }

            _hiddenForSwitch = false;
            if (_wins.Count == 0)
            {
                HideStageLayers();
                RunLog.AppendFly($"stage: desktop {Short(fromDesk)} -> {Short(target)} no windows, stage hidden");
                return;
            }
            // 一次性成型：卡片列和舞台一起摆到最终位置，最后才显示图层。
            // 以前这里是 Show 完再走 SyncFreshAsync/TransitionAsync：卡片列先按"所有窗口都在列里"排出来，
            // 再把前台组从卡片槽位飞上舞台、整列重排 —— 用户看到的就是"缩略图先变成本桌面的、
            // 然后有窗口从缩略图里切出来"的两段跳跃。
            if (fresh is { Count: > 0 }) await ApplyDesktopLayoutInstantAsync(fresh);
            else PushScene(null);
            _layer.Show(true, false);
            RunLog.AppendFly($"stage: desktop {Short(fromDesk)} -> {Short(target)} discovered groups={_groups.Count} wins={_wins.Count}");
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("stage: desktop switch core failed " + ex.Message);
            _hiddenForSwitch = false;
            if (epoch == _epoch) ForceRecover(); else _mode = Mode.Off;
        }
    }

    private static string Short(Guid g) => g == Guid.Empty ? "-" : g.ToString()[..8];

    /// <summary>当前桌面的窗口状态存档（窗口不动、纹理不丢），并清空 _wins/_groups 等新桌面换入。</summary>
    private void StashCurrentDesktop()
    {
        CloseSplitTools();
        _split = null;
        _joiningSet.Clear();
        if (_stageDesktop == Guid.Empty) return;
        if (_wins.Count == 0 && _groups.Count == 0)
        {
            _desktopStash.Remove(_stageDesktop);
        }
        else
        {
            _desktopStash[_stageDesktop] = (new Dictionary<IntPtr, Win>(_wins), new List<Group>(_groups), _stageGroupsSeen);
        }
        _wins.Clear();
        _groups.Clear();
        _hoverWin = null;
        _pendingGroupId = 0;
        _stageGroupsSeen = 0;
        ClearFloatingRequests();
    }

    /// <summary>换入存档：先剔掉已经不在的窗口 / 被用户拖到别的桌面的窗口（摆回原位），再并入 _wins/_groups。</summary>
    private void RestoreDesktopFromStash((Dictionary<IntPtr, Win> Wins, List<Group> Groups, int StageGroupsSeen) saved)
    {
        var gone = saved.Wins.Values
            .Where(w => !Native.IsWindow(w.Hwnd) || !VirtualDesktop.IsWindowOnDesktopId(w.Hwnd, _stageDesktop))
            .ToList();
        foreach (var w in gone)
        {
            try
            {
                if (Native.IsWindow(w.Hwnd))
                {
                    if (!Native.IsIconic(w.Hwnd) && (w.Parked || w.MovedByUs) && RunningApps.IsUsableRect(w.OrigPx))
                        Native.SetWindowPos(w.Hwnd, IntPtr.Zero, (int)w.OrigPx.Left, (int)w.OrigPx.Top,
                            (int)w.OrigPx.Width, (int)w.OrigPx.Height, 0x0004 | 0x0010);
                    EnableTransitions(w.Hwnd);
                }
            }
            catch { /* 单个窗口还原失败不影响其它 */ }
            saved.Wins.Remove(w.Hwnd);
            saved.Groups.FirstOrDefault(g => g.Id == w.GroupId)?.Wins.Remove(w);
            if (w.TexKey != 0) { try { _layer?.DropTexture(w.TexKey); } catch { } }
        }
        saved.Groups.RemoveAll(g => g.Wins.Count == 0);
        foreach (var kv in saved.Wins) _wins[kv.Key] = kv.Value;
        _groups.AddRange(saved.Groups);
        _stageGroupsSeen = saved.StageGroupsSeen;
        var live = ColumnsOfStage(LiveStageWins());
        if (live.Count > 1)
        {
            _split = BuildSplit(live);
            SyncSplitTools();
        }
        if (gone.Count > 0) RunLog.AppendFly($"stage: stash restore dropped {gone.Count} stale window(s)");
    }

    private enum StashClaim { NotStashed, StillOwnedElsewhere, Claimed }

    /// <summary>从别的桌面存档认领同一窗口（Win+Tab 跨桌面移动 / 设为"所有桌面显示"），保留真实 OrigPx 与纹理，避免两份存档互相打架。</summary>
    private StashClaim TryClaimStashedWin(IntPtr hwnd, Guid targetDesk, out Win? claimed)
    {
        claimed = null;
        foreach (var (desk, saved) in _desktopStash.ToList())
        {
            if (!saved.Wins.TryGetValue(hwnd, out var w)) continue;
            // 窗口其实还属于那个存档桌面（只是短时间没被 cloak）：别抢过来
            if (VirtualDesktop.TryGetWindowDesktopId(hwnd, out var own) && own == desk && own != targetDesk)
                return StashClaim.StillOwnedElsewhere;

            saved.Wins.Remove(hwnd);
            saved.Groups.FirstOrDefault(g => g.Id == w.GroupId)?.Wins.Remove(w);
            saved.Groups.RemoveAll(g => g.Wins.Count == 0);
            if (saved.Wins.Count == 0) _desktopStash.Remove(desk);
            claimed = w;
            return StashClaim.Claimed;
        }
        return StashClaim.NotStashed;
    }

    /// <summary>把一批窗口从当前跟踪集合移除并释放纹理。</summary>
    private void DropWins(IEnumerable<Win> wins)
    {
        foreach (var w in wins)
        {
            _wins.Remove(w.Hwnd);
            _groups.FirstOrDefault(g => g.Id == w.GroupId)?.Wins.Remove(w);
            // 注意：这里故意不清抓图失败黑名单 —— 抓不到图的窗口每 tick 都会被
            // "撤出舞台 → 重新发现 → 再抓一次"，清掉就等于黑名单永远生效不了。
            // 窗口真销毁/句柄被复用由 PruneCaptureFails（IsWindow + pid 校验）兜住。
            if (w.TexKey != 0) { try { _layer?.DropTexture(w.TexKey); } catch { } }
        }
        _groups.RemoveAll(g => g.Wins.Count == 0);
    }

    private IEnumerable<Win> StashedWins() => _desktopStash.Values.SelectMany(s => s.Wins.Values);

    private bool IsStashed(IntPtr hwnd) => _desktopStash.Values.Any(s => s.Wins.ContainsKey(hwnd));

    /// <summary>旧路径（查不到桌面 id 时用）：撤旧桌面窗口 → 重新发现 → 空桌面隐藏。</summary>
    private async Task DesktopSwitchLegacyCore()
    {
        if (!_enabled || _suspended || _layer == null) return;
        var epoch = _epoch;
        try
        {
            // 1) 撤掉不在当前桌面的窗口：还原被我们动过的（舞台/屏幕外的），并释放纹理
            var gone = _wins.Values.Where(w => !VirtualDesktop.IsWindowOnCurrentDesktop(w.Hwnd)).ToList();
            if (gone.Count > 0)
            {
                foreach (var w in gone)
                {
                    try
                    {
                        // 非最小化且被我们动过：还原回原位（它在旧桌面，用户切回去是正常窗口）
                        if (!Native.IsIconic(w.Hwnd) && (w.Parked || w.MovedByUs) && RunningApps.IsUsableRect(w.OrigPx))
                            Native.SetWindowPos(w.Hwnd, IntPtr.Zero, (int)w.OrigPx.Left, (int)w.OrigPx.Top,
                                (int)w.OrigPx.Width, (int)w.OrigPx.Height, 0x0004 | 0x0010);
                        EnableTransitions(w.Hwnd);
                    }
                    catch { /* 单个窗口还原失败不影响其它 */ }
                    _wins.Remove(w.Hwnd);
                    _groups.FirstOrDefault(g => g.Id == w.GroupId)?.Wins.Remove(w);
                    if (w.TexKey != 0) { try { _layer?.DropTexture(w.TexKey); } catch { } }
                }
                _groups.RemoveAll(g => g.Wins.Count == 0);
                RunLog.AppendFly($"stage: desktop switched (legacy) -> dropped {gone.Count} window(s) from other desktop");
            }

            // 2) 重新发现当前桌面的窗口：DWM 解除遮蔽要几百毫秒，等待拉长到 ~860ms
            List<Win>? fresh = null;
            foreach (var delay in DesktopDiscoverDelaysMs)
            {
                if (delay > 0) await Task.Delay(delay);
                if (epoch != _epoch) return;
                fresh = await DiscoverAsync();
                if (fresh.Count > 0) break;
            }
            if (epoch != _epoch) return;

            // 3) 当前桌面没有任何打开的软件界面 → 台前调度整体不显示
            if (_wins.Count == 0)
            {
                HideStageLayers();
                RunLog.AppendFly("stage: desktop switched (legacy) -> no windows on this desktop, stage hidden");
                return;
            }

            // 4) 有窗口：一次性成型（前台组直接落在舞台矩形，其余进卡片列），不演交接动画
            if (fresh is { Count: > 0 }) await ApplyDesktopLayoutInstantAsync(fresh);
            else PushScene(null);
            _layer?.Show(true, false);
            RunLog.AppendFly($"stage: desktop switched (legacy) -> refreshed groups={_groups.Count} wins={_wins.Count}");
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("stage: desktop switch legacy failed " + ex.Message);
            if (epoch == _epoch) ForceRecover(); else _mode = Mode.Off;
        }
    }

    // ---------------- 切桌面盖子（12-08d）----------------
    //
    // 探针实测（.probe-cloak-20261208）：
    //   · 新桌面的窗口在旧桌面被遮蔽后 10–20ms 就解除遮蔽，并按它们原来的位置画出来；
    //   · 系统切换动画约 670ms：旧桌面约 200ms 内滑出，新桌面窗口约 150ms 起从另一侧滑入；
    //   · 遮蔽期间 SetWindowPos 生效，但挪动发生在动画里就是一次瞬移。
    // 所以"趁用户看不见先摆好"不成立。改成：遮蔽事件一到就用切换前备好的整屏快照盖住舞台区，
    // 在盖子下面把窗口摆到最终位置、卡片列建好，最后盖子顺着切换方向滑走并淡出。

    /// <summary>
    /// 任何窗口被 DWM cloak 的原始信号：确认桌面真的变了就立刻盖盖子
    /// （比 Dock 侧去抖 150ms 的 DesktopSwitched 早一个量级）。不是切桌面的 cloak（UWP 挂起等）不理会。
    /// </summary>
    private void OnAnyCloaked()
    {
        if (!_enabled || _suspended || _layer == null || _switchRunning || _coverActive) return;
        if (!_ui.CheckAccess()) { _ui.BeginInvoke(new Action(OnAnyCloaked)); return; }
        _lastCloakAt = _clock.ElapsedMilliseconds;
        var cur = CurrentDesktopOrEmpty();
        // 注册表在遮蔽事件时已经更新（探针实测）；读不到 id 就交给 Dock 侧的旧路径
        if (cur == Guid.Empty || _stageDesktop == Guid.Empty || cur == _stageDesktop) return;
        _ = RunCoveredSwitchAsync(cur, _lastCloakAt);
    }

    private async Task RunCoveredSwitchAsync(Guid target, long signalAt)
    {
        if (_switchRunning || !_enabled || _suspended || _layer == null) return;
        _switchRunning = true;
        var epoch = _epoch;
        var sw = Stopwatch.StartNew();
        var covered = false;
        var enteredBusy = false;
        try
        {
            // 盖子必须抢在系统动画前面：先盖上，正在演的交接动画在盖子下面收完（用户看不到）。
            // 晚于遮蔽信号太久（界面线程被卡住）就不盖：那时系统动画已经播开，盖旧桌面等于闪回。
            var late = _clock.ElapsedMilliseconds - signalAt > CoverMaxLateMs;
            covered = !late && TryBeginCover();
            var wait = Stopwatch.StartNew();
            while ((_busy || _mode != Mode.Idle) && _enabled && !_suspended && epoch == _epoch &&
                   wait.ElapsedMilliseconds < CoverBusyWaitMs)
                await Task.Delay(15);
            if (!_enabled || _suspended || _layer == null || epoch != _epoch) return;
            if (_busy || _mode != Mode.Idle)
            {
                // 等了 3 秒还没空闲（某个流程卡住了）：不能硬闯 —— 两套流程混着跑会把窗口摆乱
                //（12-08d 实测：刚开启台前调度就切桌面，1.5 秒没收完就硬走，结果新旧桌面的窗口混在一份名单里）。
                // 撤掉盖子，交给 Tick 里排队的原刷新路径。
                RunLog.AppendFly("stage: cover aborted, stage still busy after 3s -> queued refresh");
                EndCover();
                _desktopSwitchQueued = true;
                return;
            }
            EnterBusy();
            enteredBusy = true;
            if (covered) await DesktopSwitchCoveredCore(target, epoch, sw);
            else
            {
                // 盖子没盖上时退回原刷新路径：立刻藏起旧桌面卡片列，别在等待发现期间露在新桌面上
                if (!_hiddenForSwitch)
                {
                    _hiddenForSwitch = true;
                    HideStageLayers();
                }
                await DesktopSwitchRefreshCore();
            }
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("stage: covered switch failed " + ex.Message);
        }
        finally
        {
            if (covered) EndCover();
            _switchRunning = false;
            if (enteredBusy) LeaveBusy();
            // 盖子期间用户又切走了：这一轮收尾后按"现在的桌面"再来一轮（连续重试有上限，防读数抖动死循环）
            var now = CurrentDesktopOrEmpty();
            if (_enabled && !_suspended && _layer != null && now != Guid.Empty && now != _stageDesktop)
            {
                if (++_switchReruns <= 3) _ = RunCoveredSwitchAsync(now, _clock.ElapsedMilliseconds);
                else RunLog.AppendFly($"stage: desktop still differs after 3 reruns ({Short(now)} vs {Short(_stageDesktop)}), give up until next switch");
            }
            else _switchReruns = 0;
        }
    }

    /// <summary>
    /// 预热盖子纹理：第一张 3840×2044 的纹理首次上传实测要 189ms（驱动分配显存），放在切换那一刻做，
    /// 盖子就晚到、系统动画已经播开了。开启台前调度时先传一次，之后每次只要 ~18ms。
    /// </summary>
    /// <summary>
    /// 预热盖子纹理：第一张 4K 纹理首次上传实测要 189–239ms（驱动分配显存），
    /// 放在切换那一刻做，盖子就晚到、系统动画已经播开了。开启台前调度时先传一次，之后每次只要 ~18ms。
    /// 返回的 Task 让启用流程可以等"盖子真的可用"再把舞台亮出来。
    /// </summary>
    private async Task WarmCoverTextureAsync()
    {
        var layer = _layer;
        var cover = _cover;
        if (layer == null || cover == null) return;
        for (var i = 0; i < 40 && !cover.HasFrame; i++) await Task.Delay(20);   // 等第一帧抓完（实测 78–94ms）
        if (_cover != cover || _layer != layer) return;
        if (!cover.TryTake(out var bits, out var w, out var h)) return;        // 没抓到帧：TryTake 已自行恢复抓屏
        try
        {
            var t0 = _clock.ElapsedMilliseconds;
            await Task.Run(() => layer.UploadTextureRaw(CoverTexKey, bits, w, h));
            RunLog.AppendFly($"stage: cover texture warmed {w}x{h} in {_clock.ElapsedMilliseconds - t0}ms");
        }
        finally { cover.Release(); }   // 上传成功与否都必须放开抓屏，否则盖子从此不可用
    }

    /// <summary>
    /// 等盖子真的可用（至少抓到一帧 + 纹理预热完），最多 maxMs。
    /// 没有盖子的那一次切桌面会退回硬切 —— 正是用户说的"第一次切换会乱一点"。
    /// </summary>
    private async Task WaitCoverReadyAsync(int maxMs)
    {
        var cover = _cover;
        if (cover == null) return;
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < maxMs && !cover.HasFrame) await Task.Delay(10);
        var warm = _warmTask;
        if (warm == null || warm.IsCompleted) return;
        var left = (int)Math.Max(0, maxMs - sw.ElapsedMilliseconds);
        if (left <= 0) return;
        try { await Task.WhenAny(warm, Task.Delay(left)); } catch { /* 预热失败不影响启用 */ }
    }

    /// <summary>把盖子盖上：上传快照纹理 → 过渡层画"盖子 + 原样补画的旧卡片" → 抬到所有置顶窗口之上。</summary>
    private bool TryBeginCover()
    {
        if (_layer == null || _cover == null) return false;
        if (!_cover.TryTake(out var bits, out var w, out var h)) return false;
        var t0 = _clock.ElapsedMilliseconds;
        _layer.UploadTextureRaw(CoverTexKey, bits, w, h);
        var region = _cover.Region;
        var scene = new StageScene();
        scene.Above.Add(new StageQuad
        {
            Id = CoverQuadId,
            TexKey = CoverTexKey,
            X = region.Left, Y = region.Top, W = region.Width, H = region.Height,
            Alpha = 1, FromAlpha = 1,
            RadiusPx = 0, RadiusEndPx = -1,
            ShadowPx = 0, ShadowAlpha = 0,
            Tilt = 0, Z = -1_000_000, HitTest = false,
        });
        // GDI 抓不到 DComp 图层：缩略图卡片用同一份 quad 原样补画在盖子上面
        //（id 错开：两层共用一张运行期表，同一个 id 不能既在背景层又在过渡层）
        var cur = _layer.CurrentScene;
        foreach (var q0 in cur.Back.Concat(cur.Above))
        {
            var q = q0;
            q.Id += CoverCopyIdOffset;
            q.HasFrom = false; q.HasFromTilt = false;
            q.FromAlpha = 1;
            q.DelayMs = 0; q.MoveDelayMs = 0; q.NeedEnter = false; q.HitTest = false;
            scene.Above.Add(q);
        }
        _coverQuads = scene.Above;
        _layer.RaiseFly();
        _layer.Show(false, true);
        _layer.UpdateScene(scene);
        // 钉住：之后任何流程换场景 / 收尾都不会把盖子挤掉或把过渡层关掉（12-08d 回读实测过漏掉的坏处）
        _layer.SetPinnedAbove(_coverQuads);
        _layer.HoldFly = true;
        _coverActive = true;
        RunLog.AppendFly($"stage: cover on {w}x{h} tex={_clock.ElapsedMilliseconds - t0}ms " +
                         $"copies={scene.Above.Count - 1} captureCost={_cover.LastCostMs}ms");
        return true;
    }

    private async Task DesktopSwitchCoveredCore(Guid target, int epoch, Stopwatch sw)
    {
        if (_layer == null) return;
        var fromDesk = _stageDesktop;
        var dir = SwitchDirection(fromDesk, target);
        StashCurrentDesktop();
        _stageDesktop = target;
        _switchDoneAt = _clock.ElapsedMilliseconds;
        _layer.FollowDesktop();

        var restored = false;
        if (_desktopStash.Remove(target, out var saved))
        {
            RestoreDesktopFromStash(saved);
            restored = _wins.Count > 0;
        }

        if (restored)
        {
            // 去过的桌面：窗口原封不动，只要把场景推回去；如果是 Alt+Tab 点了列里的某扇窗口切过来的，趁盖子还在先把那组摆上舞台
            var fgHwnd = _foregroundFromStash != IntPtr.Zero ? _foregroundFromStash : Native.GetForegroundWindow();
            _foregroundFromStash = IntPtr.Zero;
            if (_wins.TryGetValue(fgHwnd, out var fgWin) && fgWin.InStack && !Native.IsIconic(fgHwnd))
            {
                if (WantsFloating(fgWin))
                {
                    _pendingFloat = (fgWin, false);
                    PushScene(null);
                }
                else await PromoteGroupUnderCoverAsync(fgWin.GroupId, fgWin.Hwnd);
            }
            else
                PushScene(null);
        }
        else
        {
            var fresh = await DiscoverOnDesktopAsync(target, epoch);
            if (epoch != _epoch) return;
            // 发现期间用户又切到了别的桌面：作废这批窗口，立刻跳过退场动画让 finally 按新桌面重跑
            var nowDesk = CurrentDesktopOrEmpty();
            if (nowDesk != Guid.Empty && nowDesk != target)
            {
                DropWins(fresh);
                return;
            }
            if (fresh.Count > 0) await ApplyDesktopLayoutInstantAsync(fresh);
            else PushScene(null);
        }

        await ExitCoverAsync(dir);
        RunLog.AppendFly($"stage: desktop {Short(fromDesk)} -> {Short(target)} covered dir={dir} restored={restored} " +
                         $"groups={_groups.Count} wins={_wins.Count} hold={sw.ElapsedMilliseconds}ms");
    }

    /// <summary>在盖子遮住屏幕的前提下，把指定组（含 Alt+Tab 目标窗口）直接摆上舞台、其余组停到屏外。</summary>
    private async Task PromoteGroupUnderCoverAsync(int groupId, IntPtr preferHwnd)
    {
        if (_layer == null) return;
        var g = _groups.FirstOrDefault(x => x.Id == groupId);
        if (g == null) { PushScene(null); return; }

        var toStage = g.Wins.ToList();
        var toStageSet = new HashSet<Win>(toStage);
        var toStack = _wins.Values.Where(w => !toStageSet.Contains(w)).ToList();
        var activeIdx = toStage.FindIndex(w => w.Hwnd == preferHwnd);
        if (activeIdx < 0) activeIdx = ActiveStageIndex(toStage);
        await LayoutStageAndStackInstantAsync(toStage, toStack, activeIdx, refreshRects: false);
    }

    /// <summary>
    /// 按桌面 id 找目标桌面上的窗口（不等 DWM 解除遮蔽），等解除遮蔽后抓图。
    /// 抓不到图的窗口不接管，留在原位。
    /// </summary>
    private async Task<List<Win>> DiscoverOnDesktopAsync(Guid desk, int epoch)
    {
        var fresh = new List<Win>();
        List<AppWindow> list;
        try { list = await Task.Run(() => RunningApps.EnumerateOnDesktop(desk)); }
        catch { return fresh; }

        foreach (var a in list)
        {
            var w = TryAdoptDiscoveredWin(a, desk, filterForeignDesktop: false);
            if (w != null) fresh.Add(w);
        }

        // 解除遮蔽之后才抓得到图。以前是等"全部"窗口解除完再一起抓：本机实测各窗口的解除时刻
        // 能差几百毫秒，等在最后一扇上等于白等。改成边等边抓，先解除的先抓。
        var sw = Stopwatch.StartNew();
        var pending = new List<Win>(fresh);
        while (pending.Count > 0 && sw.ElapsedMilliseconds < 400 && epoch == _epoch)
        {
            var ready = pending.Where(w => !VirtualDesktop.IsCloaked(w.Hwnd)).ToList();
            if (ready.Count > 0)
            {
                await CaptureAsync(ready);
                pending.RemoveAll(ready.Contains);
                continue;
            }
            await Task.Delay(8);
        }
        if (epoch != _epoch) return fresh;
        // 400ms 还没解除的（异常情况）：照样抓一次，抓不到就走下面的失败处理
        if (pending.Count > 0) await CaptureAsync(pending);
        var failed = fresh.Where(w => w.TexKey == 0).ToList();
        if (failed.Count > 0)
        {
            // 切换动画里的窗口第一下可能抓不到（系统正在合成它）：等一下再试一次
            await Task.Delay(120);
            if (epoch != _epoch) return fresh;
            await CaptureAsync(failed);
        }

        var uncaptured = fresh.Where(x => x.TexKey == 0).ToList();
        if (uncaptured.Count > 0) DropWins(uncaptured);
        fresh.RemoveAll(w => w.TexKey == 0);
        if (fresh.Count > 0) await EnsureIconsAsync();
        return fresh;
    }

    /// <summary>盖子退场：背景层换成新布局的卡片列，盖子和旧卡片顺着切换方向滑走并淡出。</summary>
    private async Task ExitCoverAsync(int dir)
    {
        var layer = _layer;
        if (layer == null || !_coverActive) return;
        var steady = BuildScene(null);
        var scene = new StageScene();
        scene.Back.AddRange(steady.Back);
        var shift = -dir * _layout.Virtual.Width * CoverShiftRatio;   // 往右切：旧桌面往左滑走
        foreach (var q0 in _coverQuads)
        {
            var q = q0;
            q.X += shift;
            q.Alpha = 0;
            q.AlphaMs = CoverExitMs;
            q.Omega = CoverExitOmega;
            scene.Above.Add(q);
        }
        var hasCards = steady.Back.Count > 0;
        layer.SetPinnedAbove(null);      // 解除钉住：这一份就是退场场景（盖子 + 旧卡片滑走淡出）
        layer.Show(hasCards, true);
        layer.UpdateScene(scene);
        await layer.WaitForSceneAsync(200);
        await Task.Delay((int)CoverExitMs + 80);
        _coverActive = false;
        _cover?.Release();
        layer.HoldFly = false;
        layer.Show(hasCards, false);
        PushScene(null);
        // 盖子纹理故意不丢：下次切换复用同尺寸纹理只 UpdateSubresource，
        // 重建 4K 纹理要 50–100ms，正好卡在"盖子必须抢在系统动画前上屏"的关键路径上
        _coverQuads.Clear();
        if (hasCards) { try { layer.AnchorBack(); } catch { /* 锚不动也不影响显示 */ } }
    }

    /// <summary>兜底：流程中途出错时把盖子立刻撤掉（正常路径由 ExitCoverAsync 收尾）。</summary>
    private void EndCover()
    {
        if (!_coverActive) return;
        _coverActive = false;
        try { _cover?.Release(); } catch { }
        _coverQuads.Clear();
        var layer = _layer;
        if (layer == null) return;
        try
        {
            var hasCards = _wins.Values.Any(w => w.HasCard && w.TexKey != 0);
            layer.SetPinnedAbove(null);
            layer.HoldFly = false;
            layer.Show(hasCards, false);
            PushScene(null);
            // 同上：保留盖子纹理供下次复用
        }
        catch { }
    }

    private void StopCover()
    {
        EndCover();
        try { _cover?.Dispose(); } catch { }
        _cover = null;
    }

    /// <summary>切换方向：+1 = 往右（后面的桌面），-1 = 往左，0 = 读不到桌面顺序（盖子原地淡出）。</summary>
    private static int SwitchDirection(Guid from, Guid to)
    {
        try
        {
            if (!VirtualDesktop.TryGetDesktopOrder(out var order)) return 0;
            var a = order.IndexOf(from);
            var b = order.IndexOf(to);
            return a < 0 || b < 0 || a == b ? 0 : (b > a ? 1 : -1);
        }
        catch { return 0; }
    }

    /// <summary>
    /// 这批窗口里 z 序最靠上的那一扇（EnumWindows 自上而下）。
    /// 探针实测：切过去之后系统给的前台窗口就是它 —— 过渡期 GetForegroundWindow 还没换过来时用它定舞台组。
    /// </summary>
    private static Win? TopmostOf(List<Win> wins)
    {
        if (wins.Count == 0) return null;
        var set = new HashSet<IntPtr>(wins.Select(w => w.Hwnd));
        Win? top = null;
        Native.EnumWindows((h, _) => { if (set.Contains(h)) top = wins.First(w => w.Hwnd == h); return top == null; },
            IntPtr.Zero);
        return top;
    }

    /// <summary>
    /// 缩略图列换到另一侧（设置页切换左右时调用）。开着时整列卡片弹簧滑到新的一边，
    /// 舞台上的窗口不动（舞台矩形变了也不挪：用户正在用，别打扰；下一次切换窗口时会用新布局）。
    /// </summary>
    public void SetStackSide(bool right)
    {
        if (right == _wantRight) return;
        _wantRight = right;
        _layout = StageLayout.Compute(_dpi, right);
        RaiseStackReserveChanged();     // 列换到另一边了，工作区让位也跟着换边
        if (!_enabled || _layer == null) return;
        if (_busy || _mode != Mode.Idle)
        {
            _sideQueued = true;      // 动画忙：Tick 空闲时重放
            return;
        }
        _layer.UpdateSide(_layout);
        _layer.SetStackNearHit(_layout.PointerNearStack);
        PushScene(null);            // 新槽位整列弹簧滑过去
        if (_split is { Focus: null }) _ = RestageAsync();
        RunLog.AppendFly($"stage: stack side -> {(right ? "right" : "left")}");
    }

    /// <summary>
    /// 鼠标钩子把指针位置推过来（Dock 的 LL 钩子每次移动都调）。
    /// 拖拽判定在这里做：左键按着 + 指针在缩略图列附近 + 前台窗口不在舞台上 → 整列避让。
    /// </summary>
    public void OnPointer(int x, int y)
    {
        if (!_enabled || _layer == null || _mode == Mode.Off) return;
        _layer.NotifyPointer(x, y);
        if (_layout == null) return;
        try
        {
            // 这次按下是不是在挪窗口（以前只看左键：在列附近点旁边窗口的东西，整列也会滑出去再滑回来）
            TrackWindowDrag(x, y);
            // 指针在卡片上按左键 = 点卡片，不是拖窗口（见 StageLayer 的避让判定）
            if (_windowDrag && _layout.PointerNearStack(x, y) && _layer.HitCardId(x, y) == 0)
                _layer.BeginDodge();                     // 拖着窗口靠近缩略图列：整列提前让开
            // 拖动中窗口矩形一直在变：节流重算"有没有界面压在列上"，让位判定跟得上（钩子线程，只发信号）
            var now = _clock.ElapsedMilliseconds;
            if (now - _coverAt > 80)
            {
                _coverAt = now;
                PushStackCovered();
            }
        }
        catch { /* 钩子线程上的异常不能往外抛 */ }
    }

    /// <summary>
    /// 记录"这次左键按下是不是在挪窗口"。渲染层判避让时来问（<see cref="StageLayer.SetDragDetector"/>）。
    ///
    /// 以前避让只看左键：指针在"列附近"（含舞台最左边那 28px）只要按着左键又不在卡片上，整列就先滑出去、
    /// 松手再滑回来 —— 用户点旁边窗口贴着左边的按钮，缩略图闪一下（12-12）。
    /// 两种情况算真在挪窗口：前台线程进了系统的移动/缩放循环（拖标题栏、拖边框），或者按下之后
    /// 指针底下那扇窗口的位置变了（自己处理拖动的窗口）。只点不动不算。
    /// </summary>
    private void TrackWindowDrag(int x, int y)
    {
        var down = (Native.GetAsyncKeyState(0x01) & 0x8000) != 0;
        if (!down)
        {
            _pressKnown = false;
            _windowDrag = false;
            return;
        }
        if (_windowDrag) return;
        if (InMoveSizeLoop()) { _windowDrag = true; return; }
        if (!_pressKnown)
        {
            // 按下后的第一次移动：记下指针底下是哪扇窗口、它当时在哪
            _pressKnown = true;
            _pressWin = IntPtr.Zero;
            var h = Native.WindowFromPoint(new Native.POINT { X = x, Y = y });
            var root = h == IntPtr.Zero ? IntPtr.Zero : Native.GetAncestor(h, Native.GA_ROOT);
            if (root != IntPtr.Zero && Native.GetWindowRect(root, out _pressRect)) _pressWin = root;
            return;
        }
        if (_pressWin == IntPtr.Zero || !Native.GetWindowRect(_pressWin, out var now)) return;
        if (Math.Abs(now.Left - _pressRect.Left) > 2 || Math.Abs(now.Top - _pressRect.Top) > 2 ||
            Math.Abs(now.Right - _pressRect.Right) > 2 || Math.Abs(now.Bottom - _pressRect.Bottom) > 2)
            _windowDrag = true;
    }

    /// <summary>前台线程是不是正在系统的移动/缩放循环里（拖标题栏、拖边框一按下就会进）。</summary>
    private static bool InMoveSizeLoop()
    {
        var info = new Native.GUITHREADINFO { cbSize = Marshal.SizeOf<Native.GUITHREADINFO>() };
        return Native.GetGUIThreadInfo(0, ref info) && (info.flags & Native.GUI_INMOVESIZE) != 0;
    }

    /// <summary>后台线程上重算"列有没有被压住"并推给图层（枚举窗口不占调用线程）。</summary>
    private void PushStackCovered()
    {
        var layer = _layer;
        if (layer == null) return;
        _ = Task.Run(() =>
        {
            try { var (covered, fullscreen) = IsStackCovered(); layer.SetStackCovered(covered, fullscreen); }
            catch { /* 枚举失败就等下一次 */ }
        });
    }

    private void RaiseStackReserveChanged()
    {
        try { StackReserveChanged?.Invoke(); }
        catch (Exception ex) { RunLog.AppendFly("stage: stack reserve notify failed " + ex.Message); }
    }

    /// <summary>
    /// 有没有别的应用界面压在缩略图列上（窗口被挪到列上 / 最大化 / 全屏）。
    /// 压着就让整列让开，鼠标移到列上再弹回来（见 StageLayer 的避让判定）。
    /// Fullscreen = 压着的是铺满整个显示器的无边框窗口，这种不弹回来（见 <see cref="IsBorderlessFullMonitor"/>）。
    /// </summary>
    private (bool Covered, bool Fullscreen) IsStackCovered()
    {
        var l = _layout;
        if (l == null) return (false, false);
        var self = (uint)Environment.ProcessId;
        var minOverlap = 12 * _dpi;      // 擦边不算：至少压进来这么多才算"界面在列上"
        var covered = false;
        var fullscreen = false;

        Native.EnumWindows((h, _) =>
        {
            try
            {
                // 只找到普通窗口压着还不够：后面可能还有整屏的，找到才算齐
                if (covered && fullscreen) return false;
                if (!Native.IsWindowVisible(h) || Native.IsIconic(h)) return true;
                Native.GetWindowThreadProcessId(h, out var pid);
                if (pid == 0 || pid == self) return true;          // 自己的图层 / Dock / 顶栏不算
                // 菜单/下拉（owned popup，如 WebView2 的 <select> 下拉）不是"界面压在列上"：
                // 它一关就没，按它避让会让整列跟着闪一下（统一规则见 RunningApps.IsOwnedPopup）
                if (RunningApps.IsOwnedPopup(h)) return true;
                var ex = Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64();
                if ((ex & Native.WS_EX_TOOLWINDOW) != 0) return true;
                var cls = new System.Text.StringBuilder(64);
                Native.GetClassName(h, cls, 64);
                if (cls.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd") return true;
                if (Native.DwmGetWindowAttribute(h, Native.DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
                    return true;                                   // 别的虚拟桌面上的窗口
                var r = RunningApps.VisibleRectPx(h);
                if (r == null || !RunningApps.IsUsableRect(r.Value)) return true;
                var v = r.Value;
                var ox = Math.Min(v.Right, l.CardLeft + l.CardWidth) - Math.Max(v.Left, l.CardLeft);
                var oy = Math.Min(v.Bottom, l.ColumnBottom) - Math.Max(v.Top, l.ColumnTop);
                if (ox > minOverlap && oy > minOverlap)
                {
                    covered = true;
                    if (!fullscreen && IsBorderlessFullMonitor(h, v)) fullscreen = true;
                }
            }
            catch { /* 单个窗口取不到矩形不影响其它 */ }
            return true;
        }, IntPtr.Zero);
        return (covered, fullscreen);
    }

    /// <summary>
    /// 没有标题栏、正好铺满所在显示器的窗口：全屏视频、自己铺满的界面、截图工具的遮罩。
    /// 它盖着列的时候缩略图不该在鼠标靠近时弹回来 —— 弹回来就盖住人家贴着边的按钮。
    /// 有标题栏的不算：那是最大化，最大化窗口归工作区让位（Dock 的缩略图列 AppBar）管。
    /// </summary>
    private static bool IsBorderlessFullMonitor(IntPtr h, WRect v)
    {
        var style = Native.GetWindowLongPtr(h, Native.GWL_STYLE).ToInt64();
        if ((style & Native.WS_CAPTION) == Native.WS_CAPTION) return false;
        var mon = Native.MonitorFromWindow(h, Native.MONITOR_DEFAULTTONEAREST);
        var info = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
        if (!Native.GetMonitorInfoW(mon, ref info)) return false;
        var m = info.rcMonitor;
        return Math.Abs(v.Left - m.Left) <= 2 && Math.Abs(v.Top - m.Top) <= 2 &&
               Math.Abs(v.Right - m.Right) <= 2 && Math.Abs(v.Bottom - m.Bottom) <= 2;
    }

    private void OnDodgeEnded()
    {
        // 整列滑回后重申一次 z 序：避让期间别的窗口可能压到背景层上面
        try { _layer?.AnchorBack(); } catch { }
    }

    /// <summary>
    /// Dock 图标被点。返回 true = 台前调度接管了（Dock 不要再播还原/最小化动画，
    /// 否则会和舞台交接叠成"两段动画 + 界面闪一下"）。
    /// </summary>
    public bool TryHandleDockClick(string? exePath, IntPtr preferred = default, bool temporary = false)
    {
        if (!_enabled || string.IsNullOrEmpty(exePath)) return false;
        // 全屏图层藏着时点 Dock 图标：用户就是想切应用，先把缩略图/图层放回来再交接
        // （隐藏状态下的交接会把窗口挪到屏幕外，图层却还是藏着的）
        if (_suspended) Resume();

        _workClick = null;
        var hasLayout = HasWorkLayout();
        var useFloat = (FloatByDefault(exePath) || temporary) && hasLayout;
        _floatingLaunch = null;
        if (hasLayout && (useFloat || _openMode == StageOpenMode.Smart) &&
            TryFloatDockWindow(exePath, preferred, useFloat)) return true;
        if (useFloat && temporary && !FloatByDefault(exePath)) RememberFloatingLaunch(exePath);
        // 应用组的 Group.ExePath 为空。点 Dock 中的成员时按实际 exe 找回单窗，
        // 避免仅激活已经在屏幕上的半宽窗口。明确的浮窗请求仍优先。
        if (!useFloat)
        {
            var member = _wins.Values.Where(w => SameExe(w.ExePath, exePath) &&
                (preferred == IntPtr.Zero || preferred == w.Hwnd) && GroupOf(w) is { IsSet: true } &&
                Native.IsWindowVisible(w.Hwnd) && !VirtualDesktop.IsCloaked(w.Hwnd))
                .OrderByDescending(w => w.InLayout).ThenBy(w => Native.IsIconic(w.Hwnd)).FirstOrDefault();
            if (member != null && GroupOf(member) is { } owner && !Native.IsWindowHigherIntegrity(member.Hwnd))
            {
                if (_busy || _mode != Mode.Idle)
                {
                    _pendingGroupId = owner.Id;
                    _pendingMemberHwnd = member.Hwnd;
                }
                else _ = SwitchToMemberAsync(owner, member);
                return true;
            }
        }
        var g = useFloat ? null : _groups.FirstOrDefault(x => string.Equals(x.ExePath, exePath, StringComparison.OrdinalIgnoreCase));
        // 提权窗口（任务管理器 / 管理员终端）台前调度挪不动（UIPI 静默丢弃），认领了只会"点了没反应"：
        // 整组都是提权窗口时不认领，交回 Dock 自己的提权窗口路径
        if (g != null && g.Wins.Count > 0 && g.Wins.All(x => Native.IsWindowHigherIntegrity(x.Hwnd)))
        {
            RunLog.AppendFly($"stage: dock click '{exePath}' -> group {g.Id} is elevated, hand back to dock");
            return false;
        }
        if (g != null && g.Wins.Count > 0)
        {
            // 组里全是"看不见"的窗口（被 DWM 遮蔽 / 停在屏幕外 / 隐藏了）时不能接管：
            // 切过去屏幕上什么都不会出现，用户看到的就是"点了没反应，只剩一张卡片"。
            // 12-11 实测：安装包这类窗口在解压阶段是隐藏的（stage: drop hidden window），
            // 点 Dock 图标时组里恰好只有这一扇，接管过去屏幕上就是空的。
            var onScreen = g.Wins.Count(w => IsOnScreen(w.Hwnd));
            if (onScreen == 0)
            {
                RunLog.AppendFly($"stage: dock click '{exePath}' -> group {g.Id} has no on-screen window " +
                                 $"(wins={g.Wins.Count}), hand back to dock");
                return false;
            }
            // 12-06l 诊断日志：认领了但要防"组里全是睡着的窗口"被静默吞掉（见 ActivateTop）
            RunLog.AppendFly($"stage: dock click '{exePath}' -> group {g.Id} wins={g.Wins.Count} " +
                             $"onScreen={onScreen} busy={_busy} mode={_mode} iconic={g.Wins.Count(x => Native.IsIconic(x.Hwnd))}");
            if (_busy || _mode != Mode.Idle) { _pendingGroupId = g.Id; return true; }
            _ = SwitchToGroupAsync(g.Id);
            return true;
        }

        // 没有跟踪到窗口：多半是它被最小化了（最小化窗口不在 _wins 里）。
        // 自己把它还原上舞台 —— 不能让 Dock 去播 genie，那段动画和舞台交接会打架。
        //
        // 12-06m 修"资源管理器图标点了没反应"（fly.log 20:12:36~41 连点 4 次实录）：
        // 以前直接吃 FindWindowsByExe 的结果并优先挑"没最小化的"。FindWindowsByExe 只按类名黑名单
        // 过滤，Dock 自己的 Enumerate 还会丢掉无标题小窗 / 工具窗 / cloak 的窗口 —— explorer.exe
        // 进程里常驻几个可见、没最小化的无标题小辅助窗，于是每次都挑中它们（hwnd=66170）：激活
        // 辅助窗屏幕上什么都不出，这里又返回 true，Dock 正常的"还原最小化窗口"再也走不到。
        // 现在分两层挑：① Dock 枚举也认可的窗口（和 Dock 图标/预览里能看到的完全是同一批）；
        // ② 一个都没有时，才退到"别的桌面上开着的真窗口"（保住原来点图标能把别的桌面的应用唤过来的行为）。
        // 两层都挑不到就交回 Dock 正常还原/启动。
        var found = RunningApps.FindWindowsByExe(exePath);
        var dockWins = new HashSet<IntPtr>();
        try { dockWins = RunningApps.Enumerate().Select(w => w.Hwnd).ToHashSet(); }
        catch { /* 枚举失败：第一层当作空，走第二层 */ }
        var onDock = found.Where(w => dockWins.Contains(w.Hwnd)).ToList();
        // 别的桌面存档里的窗口（可能正停靠在屏幕外）不能在这里 Adopt：只是 Activate 一下它还在屏幕外，
        // 交回 Dock 的正常路径；Alt+Tab 这类系统切桌面走 OnForeground → 换桌面结算后切组
        var others = found.Where(w => !dockWins.Contains(w.Hwnd) && !LooksLikeHelper(w) && !IsStashed(w.Hwnd)).ToList();
        var target = onDock.FirstOrDefault(w => w.Hwnd == preferred)
                     ?? onDock.FirstOrDefault(w => !w.Minimized) ?? onDock.FirstOrDefault()
                     ?? others.FirstOrDefault(w => !w.Minimized) ?? others.FirstOrDefault();
        if (target == null)
        {
            RunLog.AppendFly($"stage: dock click '{exePath}' -> no usable window " +
                             $"(exeMatches={found.Count} [{DescribeWindows(found)}]), fall to dock");
            return false;      // 没有能用的窗口：交给 Dock 正常还原/启动（弹跳 + 新窗口由我们接）
        }
        if (Native.IsWindowHigherIntegrity(target.Hwnd))
        {
            // AdoptWindow 的"缩略图列出发"动画对提权窗口没有意义（Discover 也不会接管它），
            // 直接交回 Dock：它对提权窗口有专门的还原 / 置前路径（RestoreWindow + Activate）
            RunLog.AppendFly($"stage: dock click '{exePath}' -> elevated hwnd={target.Hwnd} min={target.Minimized}, hand back to dock");
            return false;
        }
        RunLog.AppendFly($"stage: dock click '{exePath}' -> adopt hwnd={target.Hwnd} min={target.Minimized} " +
                         $"title=\"{target.Title}\" onDock={dockWins.Contains(target.Hwnd)} " +
                         $"rejected={found.Count - onDock.Count - others.Count}");
        AdoptWindow(target.Hwnd);
        return true;
    }

    /// <summary>
    /// 窗口此刻是否真的能在屏幕上看到：还活着、没最小化、没被 DWM 遮蔽（别的桌面/UWP 挂起），
    /// 并且矩形落在虚拟屏内。台前调度接管/切组前必须过这一关 —— 接管一扇看不见的窗口，
    /// 用户看到的就是"点了没反应，只剩一张卡片"。
    /// </summary>
    private static bool IsOnScreen(IntPtr hwnd)
    {
        try
        {
            if (!Native.IsWindow(hwnd) || !Native.IsWindowVisible(hwnd) || Native.IsIconic(hwnd)) return false;
            if (VirtualDesktop.IsCloaked(hwnd)) return false;
            var r = RunningApps.VisibleRectPx(hwnd);
            return r != null && RunningApps.IsUsableRect(r.Value);
        }
        catch { return false; }
    }

    /// <summary>
    /// Dock 自己不显示的窗口里，哪些"不能拿来上台"（辅助窗 / 屏幕上没有内容的窗口）。
    /// 规则对齐 RunningApps.Enumerate：最小化的窗口一律当真窗口；cloaked 的一律不要；
    /// 无标题的只认"不是工具窗/不可激活窗、且够大"的。
    ///
    /// 12-06n 补 cloaked（12-06m 的漏项，20:23 实测踩到）：explorer.exe 里常驻一扇
    /// ApplicationFrameWindow（UWP 宿主，无标题、可见、非最小化、2194x1168、cloaked=2）。
    /// Enumerate 会因为 cloaked 把它滤掉（RunningApps.cs:138），所以它在 onDock=False 这一侧；
    /// 但 12-06m 的辅助窗判断只看工具窗和面积，放它过关 —— 激活一扇 cloaked 窗口屏幕上
    /// 什么都不会变，用户看到的就是"点了根本没反应"。cloaked = 屏幕上没有内容，激活它没有意义。
    /// </summary>
    private static bool LooksLikeHelper(AppWindow w)
    {
        if (w.Minimized) return false;
        try
        {
            // 录制中的录屏浮窗不参与台前调度：用户录屏时它就贴在屏幕上，被收进右侧堆叠会连录制画面一起乱。
            // 待机时这扇窗口照旧按老规则判断（ScreenRecorderBridge 只在真录的时候才认这个句柄）。
            if (ScreenRecorderBridge.IsRecordingOverlay(w.Hwnd)) return true;
            // 菜单/下拉这类 owned popup（WebView2 的 <select> 下拉就是一个）也不能上台：
            // 激活它屏幕上什么都不会变，用户看到的是"点了根本没反应"。统一规则见 RunningApps.IsOwnedPopup。
            if (RunningApps.IsNonAppWindow(w.Hwnd, w.ExePath)) return true;
            // 窄或矮的窗口一律不接管（悬浮球/状态条/细长悬浮侧条）。有标题也拦：
            // 细长侧条通常带标题（实测 84x536 的 "Dock"），只看"无标题"会漏过去。
            var size = RunningApps.WindowRectPx(w.Hwnd);
            if (size == null) return true;
            if (size.Value.Width < 200 || size.Value.Height < 120) return true;
            if (Native.DwmGetWindowAttribute(w.Hwnd, Native.DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0
                && cloaked != 0)
            {
                // cloak 有两种来源：① 别的虚拟桌面上的真窗口 —— 点图标就该把它唤过来（激活后系统自己切桌面）；
                // ② 本桌面上被 shell 藏起来的 UWP 宿主（12-06n 那扇 ApplicationFrameWindow）—— 激活了没东西可看。
                // 12-06n 把两者一刀切成辅助窗，别的桌面上的应用（含任务管理器）从 Dock 再也唤不回来。
                // 窗口属于别的桌面 = ①；查不到桌面信息时保守按②处理（IsWindowOnDesktopId 查不到返回 true）。
                if (VirtualDesktop.TryGetCurrentDesktopId(out var curDesk) &&
                    !VirtualDesktop.IsWindowOnDesktopId(w.Hwnd, curDesk))
                    return false;
                return true;
            }
            if (!string.IsNullOrEmpty(w.Title)) return false;
            var ex = Native.GetWindowLongPtr(w.Hwnd, Native.GWL_EXSTYLE).ToInt64();
            if ((ex & Native.WS_EX_TOOLWINDOW) != 0) return true;
            if ((ex & Native.WS_EX_NOACTIVATE) != 0) return true;
            return false;
        }
        catch { return true; }
    }

    /// <summary>诊断用：把候选窗口的 hwnd / 类名 / 标题 / 是否最小化列出来（最多 6 个）。</summary>
    private static string DescribeWindows(List<AppWindow> list)
    {
        if (list.Count == 0) return "none";
        return string.Join(", ", list.Take(6).Select(w =>
            $"{w.Hwnd}(min={w.Minimized},cls={ClassOf(w.Hwnd)},title=\"{w.Title}\")"));
    }

    private static string ClassOf(IntPtr hwnd)
    {
        try
        {
            var cls = new StringBuilder(256);
            Native.GetClassName(hwnd, cls, 256);
            return cls.ToString();
        }
        catch { return "?"; }
    }

    /// <summary>
    /// 12-06j 曾在这里做"点击瞬间把当前组抢先退进缩略图列"，12-06k 撤掉：应用加载时长不可预知
    /// （有的好几秒才画窗口），抢先退会让舞台空等很久，用户觉得"切太快了、不连贯"。
    /// 现在的策略：新窗口露头的那一刻才交接（EVENT_OBJECT_SHOW → OnWindowAppeared →
    /// SyncFreshAsync），配合 TransitionAsync 里"抓图不再挡道"，旧组和新窗口同一个动作里完成，
    /// 两边都不空等。这已是物理上最早的"弹出之前"——再早就是猜。
    /// </summary>
    public void PreemptStageForLaunch()
    {
    }

    /// <summary>
    /// 把一个现有窗口（最小化的 / 没跟踪到的）直接请上舞台，不播任何系统动画。
    /// 先抓一张快照、在缩略图列里占一个槽当出发点（用户要求：还原=从台前调度缩略图里展开，
    /// 不是从 Dock 图标里飞出来），再还原 → DiscoverAsync 会带着 AdoptFrom 走 TransitionAsync。
    /// </summary>
    private void AdoptWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return;
        try
        {
            DisableTransitions(hwnd);
            if (Native.IsIconic(hwnd))
            {
                Native.ShowWindow(hwnd, Native.SW_RESTORE);
                if (Native.IsIconic(hwnd)) Native.RestoreWindow(hwnd);
            }
            // 12-06l 诊断日志：还原手段用尽还 iconic 就能在日志里直接看到
            RunLog.AppendFly($"stage: adopt hwnd={hwnd} iconic_after_restore={Native.IsIconic(hwnd)}");
            // 还原动画的出发点：先按最小化前的矩形在缩略图列里算一个槽（Discover 之后会按真实比例重排，
            // 这里只求一个合理的"从列里出发"的视觉起点），记账交给后续 Transition 用
            try
            {
                var last = RunningApps.GetLastVisibleRect(hwnd, TimeSpan.FromMinutes(60));
                if (last != null && RunningApps.IsUsableRect(last.Value))
                    _adoptFrom[hwnd] = _layout.StackRects(
                        new List<IReadOnlyList<WRect>> { new List<WRect> { new WRect(0, 0, last.Value.Width, last.Value.Height) } })[0][0];
            }
            catch { /* 占位槽算不出来就不给出发点，直接落位 */ }
            RunningApps.Activate(hwnd);
        }
        catch (Exception ex) { RunLog.AppendFly("stage: adopt failed " + ex.Message); }
        // 还原完再把系统过渡还回去（1200ms 足够我们把它摆到舞台上）
        var t = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(1200) };
        t.Tick += (_, _) => { t.Stop(); EnableTransitions(hwnd); };
        t.Start();
        OnWindowAppeared();
    }

    /// <summary>前台窗口变了：属于卡片列里某一组就把它切上舞台（macOS 台前调度的行为）。</summary>
    public void OnForeground(IntPtr hwnd)
    {
        if (!_enabled || _suspended || hwnd == IntPtr.Zero) return;
        TrackWorkActivation(hwnd);
        var prevFg = _lastForegroundHwnd;
        _lastForegroundHwnd = hwnd;
        // 上一扇前台刚被关掉（窗口已销毁）：这次前台变化是系统自动顶替，不是用户点的 —— 不切组。
        // 舞台上还有别的窗口就留着它们（少一扇的组由 Tick 重排铺满）；舞台空了就留空（桌面），
        // 用户点 Dock/侧边卡片才上台。手动切换走各自的入口、不吃这条抑制，所以不受影响。
        if (prevFg != IntPtr.Zero && prevFg != hwnd &&
            _wins.TryGetValue(prevFg, out _) && !Native.IsWindow(prevFg))
        {
            _noAutoSwitchUntil = _clock.ElapsedMilliseconds + NoAutoSwitchAfterCloseMs;
            RunLog.AppendFly($"stage: ignore fg fallback after close prev={prevFg} now={hwnd}");
            return;
        }
        if (_clock.ElapsedMilliseconds < _noAutoSwitchUntil) return;   // 刚最小化/刚关窗：焦点变化不算切组
        if (!_wins.TryGetValue(hwnd, out var w))
        {
            // 前台窗口在别的桌面的存档里：系统马上会切过去，记下来，等换桌面结算后把它那一组切上舞台
            if (_stageDesktop != Guid.Empty && IsStashed(hwnd)) _foregroundFromStash = hwnd;
            return;
        }
        _layer?.AnchorBack();
        if (w.Floating) return;
        if (w.Fresh && _joiningSet.TryGetValue(w.ExePath, out var joining) &&
            joining.Until >= _clock.ElapsedMilliseconds && GroupOf(w)?.SetId == joining.Id) return;
        if (w.InStack && WantsFloating(w) && !Native.IsIconic(hwnd))
        {
            // 新窗口可能还在抓取第一帧，等 SyncFreshAsync 统一接收，避免同一窗口入场两次。
            if (!w.Fresh && _mode == Mode.Idle && _pendingGroupId == 0) RequestFloating(w, activate: false);
            return;
        }
        // 应用开子窗口（新窗口落在已经在舞台的那一组）：这不是切组，交给 Tick 的 fresh 就地叠在父窗口上。
        // 不挡住的话下面会走 SwitchToGroupAsync —— 它的 toStage 只认 InStack 的窗口，也就是这扇新窗口自己，
        // 父窗口和并排的另一组会被一起收进卡片列（12-12 实测：开"打开"对话框，并排直接退掉）。
        // 应用组按成员判（FreshStacksOnStage）：组里别的成员在舞台上时，这扇新窗口要走下面的成员路径。
        if (w.Fresh && FreshStacksOnStage(w)) return;
        // 并排时前台切到第三个组（Alt+Tab / 点它的窗口）：收回其它组，恢复单组。
        // 前台属于已在舞台的组（两窗互点）不动，否则并排会被自己点散。
        if (StageGroupCount() > 1 && !IsGroupOnStage(w.GroupId) && GroupOf(w) is not { IsSet: true })
        {
            _ = SwitchToGroupAsync(w.GroupId);
            return;
        }
        if (!w.InStack || Native.IsIconic(hwnd)) return;
        // 应用组（12-13）：从 Dock / 开始菜单单独打开、或 Alt+Tab 切到某个成员时，
        // 只把这一个成员送上舞台，组里其他成员留在卡片列里 —— 用户明确要求"单独打开就是单独成员"。
        // 组已经在舞台上时窗口的 InStack 是 false，上面已经 return，不会把整组拆散。
        var mg = GroupOf(w);
        if (mg is { IsSet: true })
        {
            if (_busy || _mode != Mode.Idle) { _pendingGroupId = mg.Id; _pendingMemberHwnd = hwnd; return; }
            _ = SwitchToMemberAsync(mg, w);
            return;
        }
        if (_busy || _mode != Mode.Idle) { _pendingGroupId = w.GroupId; return; }
        _ = SwitchToGroupAsync(w.GroupId);
    }

    /// <summary>
    /// 用户点了最小化按钮（点击已被 Dock 拦下）：关系统过渡 → 代理先从窗口原位出发滑进缩略图列，
    /// 等代理真的盖在窗口上（WaitForScene）才补上真正的最小化动作——中间没有"窗口先消失、代理后到"的空窗帧。
    /// </summary>
    /// <summary>
    /// 用户点了最小化按钮（点击已被 Dock 拦下）：关系统过渡 → 代理先从窗口原位出发滑进缩略图列，
    /// 等代理真的盖在窗口上（WaitForScene）才补上真正的最小化动作——中间没有"窗口先消失、代理后到"的空窗帧。
    /// 12-13：应用组的窗口最小化 = 只收被最小化的这一扇（当天先做成整组一起收，当天用户改回，见 MinimizeTargets）。
    /// </summary>
    public void MinimizeNow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return;
        if (_suspended)
        {
            // 全屏图层藏着：不演交接（代理在藏着的图层上，动画用户也看不见）
            if (_wins.TryGetValue(hwnd, out var ws))
            {
                foreach (var x in MinimizeTargets(ws)) { x.InStack = true; Native.MinimizeWindow(x.Hwnd); }
                _sceneStale = true;
            }
            else Native.MinimizeWindow(hwnd);
            return;
        }
        _noAutoSwitchUntil = _clock.ElapsedMilliseconds + NoAutoSwitchAfterMinimizeMs;
        if (!_wins.TryGetValue(hwnd, out var w))
        {
            Native.MinimizeWindow(hwnd);      // 没跟踪到：动作必须补上，动画交给系统
            return;
        }
        if (w.InStack || Native.IsIconic(hwnd)) { Native.MinimizeWindow(hwnd); return; }

        var wins = MinimizeTargets(w);
        foreach (var x in wins) DisableTransitions(x.Hwnd);   // 系统别播自己的最小化动画：代理来演
        if (_busy || _mode != Mode.Idle)
        {
            foreach (var x in wins) { x.InStack = true; Native.MinimizeWindow(x.Hwnd); }
            _sceneStale = true;
            return;
        }
        _ = MinimizeAsync(wins);
    }

    /// <summary>
    /// 最小化要收哪些窗口：只收被最小化的这一扇（普通应用和应用组都一样）。
    /// 12-13 当天先做成"应用组最小化一个成员 → 整组一起收进组卡片"，当天晚些时候用户改回
    /// "只收这一个"：它回列里自己的缩略图，组卡片等整组都被最小化之后才出现（见 ComputeSlots）。
    /// </summary>
    private List<Win> MinimizeTargets(Win w) => new() { w };

    /// <summary>组卡片在"整组收起"那一刻从无到有：给它一段收拢 + 淡入的时长（毫秒）。</summary>
    private const double SetCardRiseMs = 220;
    /// <summary>
    /// 最小化前抓图最多等多久（毫秒）。超过就先用现有纹理起飞、抓图在后台继续：
    /// 滑走的代理用旧一点的画面用户看不出来，而"点了最小化要等半秒才动"是实打实的手感问题。
    /// </summary>
    private const int MinimizeCaptureBudgetMs = 150;

    /// <summary>
    /// 最小化的完整交接：抓图（有预算）→ 代理上屏盖住窗口 → 组卡开始收拢淡入 →
    /// 真正最小化 → 代理与组卡一起落进卡片列 → 提升静态卡。
    ///
    /// 12-13 手感修正：整组收起时，组卡片以前是"凭空出现"的一帧硬跳（用户说的跳跃感）。
    /// 现在它是同一个弹簧里的另一张代理：从舞台上这组窗口围成的区域收拢到组卡槽位，
    /// 同时从透明淡入 —— 和成员代理同一时刻起步，读成"两个窗口收成一组"，
    /// 中间没有任何一帧是"突然多出一张卡"。
    /// </summary>
    private async Task MinimizeAsync(List<Win> wins, Action<IntPtr>? onCovered = null)
    {
        var layer = _layer;
        if (wins.Count == 0) return;
        if (layer == null)
        {
            foreach (var w in wins) Native.MinimizeWindow(w.Hwnd);
            foreach (var w in wins) onCovered?.Invoke(w.Hwnd);
            return;
        }
        var covered = false;
        var epoch = _epoch;
        _noAutoSwitchUntil = _clock.ElapsedMilliseconds + NoAutoSwitchAfterMinimizeMs;
        _mode = Mode.Switching;
        HideSplitTools();
        // 看门狗按 _switchAt 判断"卡死超 4 秒"。这里不刷新的话它拿的还是上一次切换的起点：
        // 最小化动画开跑才 130ms 就被误判超时强拉 force recover（12-06 日志 10:20:37 实录），
        // 场景重建 + 窗口重 Park —— 用户看到的就是"卡一下、图标闪、窗口点不了"。
        _switchAt = _clock.ElapsedMilliseconds;
        _hoverWin = null;
        _hoverGroup = null;
        try
        {
            foreach (var w in wins)
                if (w.InLayout && !w.Tiled && !w.Parked && RunningApps.VisibleRectPx(w.Hwnd) is { } solo &&
                    RunningApps.IsUsableRect(solo)) RecordSolo(w, solo);
            // 1) 趁窗口还在屏幕上抓一张最新画面，但只等 MinimizeCaptureBudgetMs：
            //    超时就用现有纹理先起飞，抓图在后台继续（画面晚一步更新，好过整段动画推迟半秒）。
            var cap = CaptureAsync(wins, hiRes: true, tag: "slide");
            await Task.WhenAny(cap, Task.Delay(MinimizeCaptureBudgetMs));
            if (epoch != _epoch) return;

            // 2) 改标记、算新槽位。组卡常驻（12-14）：最小化不再让组卡"从无到有"，
            //    所以这里只需要成员卡自己的槽位 —— 它们从舞台上这扇窗口的位置滑进列里。
            foreach (var w in wins) w.InStack = true;
            var slots = ComputeSlots();

            var scene = BuildScene(slots, skipBack: wins);
            foreach (var w in wins)
            {
                if (!slots.Tiles.TryGetValue(w, out var slot)) continue;
                scene.Above.Add(MakeQuad(w, w.AboveQuadId, w.RectPx, slot, 0, alpha: 1, hitTest: false, above: true,
                    tilt: 1, fromTilt: 0));
            }
            layer.Show(true, scene.Above.Count > 0);
            layer.UpdateScene(scene);
            // 自绘标题栏窗口的认领镜像此刻是 TOPMOST（窗口被系统瞬间收走时靠它遮住空窗）：
            // 过渡层要抬到它上面，否则代理上屏后被镜像盖住；镜像由 onCovered 在本帧画完后撤。
            if (onCovered != null) layer.RaiseFly();
            await layer.WaitForSceneAsync(300);  // 代理已经盖在窗口正上方（异步等，不冻 UI 线程）
            if (epoch != _epoch) return;
            foreach (var w in wins) onCovered?.Invoke(w.Hwnd);
            covered = true;

            // 4) 现在才真正最小化：窗口在代理下面消失，用户看不到空窗
            foreach (var w in wins) Native.MinimizeWindow(w.Hwnd);

            // 5) 等成员代理落定，再提升成静态卡
            //    只等过渡层：卡片列自己的重新落位在背景层，不该拖住"最小化完成"这一步。
            await WaitAboveIdleAsync(layer, 700);
            if (epoch != _epoch) return;
            layer.UpdateScene(SteadyScene());
            layer.Show(true, false);
            foreach (var w in wins) EnableTransitions(w.Hwnd);
            _mode = Mode.Idle;
            RunLog.AppendFly($"stage: minimized into stack wins={wins.Count} " +
                             $"cost={_clock.ElapsedMilliseconds - _switchAt}ms");
            _onChanged?.Invoke();
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("stage: minimize failed " + ex.Message);
            if (epoch == _epoch) ForceRecover(); else _mode = Mode.Off;
        }
        finally
        {
            if (!covered && onCovered != null)
            {
                // 动画没走完（被新切换打断/异常）：镜像不能留在屏上，过渡也还给窗口
                foreach (var w in wins)
                {
                    try { onCovered(w.Hwnd); } catch { }
                    try { EnableTransitions(w.Hwnd); } catch { }
                }
            }
            if (epoch != _epoch && _mode == Mode.Switching) _mode = Mode.Off;
        }
    }

    /// <summary>若干个矩形的并集：组卡起飞时的"舞台区域"就是这一组窗口围出来的那块。</summary>
    private static WRect UnionOf(List<WRect> rects)
    {
        var l = rects[0].Left;
        var t = rects[0].Top;
        var r = rects[0].Right;
        var b = rects[0].Bottom;
        for (var i = 1; i < rects.Count; i++)
        {
            l = Math.Min(l, rects[i].Left);
            t = Math.Min(t, rects[i].Top);
            r = Math.Max(r, rects[i].Right);
            b = Math.Max(b, rects[i].Bottom);
        }
        return new WRect(l, t, Math.Max(1, r - l), Math.Max(1, b - t));
    }

    /// <summary>窗口开始最小化：返回 true 表示台前调度接管了（不要再播 genie）。</summary>
    public bool OnMinimize(IntPtr hwnd, Action<IntPtr>? onCovered = null)
    {
        if (!_enabled || _suspended || _mode == Mode.Off) return false;
        _noAutoSwitchUntil = _clock.ElapsedMilliseconds + NoAutoSwitchAfterMinimizeMs;
        if (!_wins.TryGetValue(hwnd, out var w)) return false;   // 没跟踪的窗口交给 Dock 正常处理
        if (w.InStack) return true;              // 本来就在卡片列里：没什么可播的
        var wins = MinimizeTargets(w);
        // 接管就关掉系统过渡：Dock 侧认领如果也压在这扇窗口上，会以为 genie 要播——
        // 由 Dock 收到返回 true 后撤掉认领（见 OnWinEvent）。
        foreach (var x in wins) DisableTransitions(x.Hwnd);
        if (_busy || _mode != Mode.Idle)
        {
            foreach (var x in wins)
            {
                x.InStack = true;
                Native.MinimizeWindow(x.Hwnd);
                EnableTransitions(x.Hwnd);
            }
            _sceneStale = true;                  // 动画中：只记账，下一轮 Tick 会把场景补齐
            foreach (var x in wins) onCovered?.Invoke(x.Hwnd);
            return true;
        }
        // 和 MinimizeNow 走同一条路径：代理盖住窗口才真正最小化，组卡片从舞台区域收拢淡入。
        // （以前走 TransitionAsync 的"只进列"，组卡是静态卡、凭空出现 —— 就是那个跳跃感。）
        _ = MinimizeAsync(wins, onCovered);
        return true;
    }

    /// <summary>
    /// 有新的顶层窗口出现（Dock 的 WinEvent 钩子直接推过来，不等 300ms 轮询）。
    /// 从 Dock 打开应用时，这一步决定"新窗口是直接出现在舞台上"还是"先露一下再被挪走"。
    /// </summary>
    public void OnWindowAppeared()
    {
        if (!_enabled || _suspended) return;
        _discoverSoon = true;
        if (_discoverQueued) return;
        _discoverQueued = true;
        try
        {
            _ui.BeginInvoke(new Action(() =>
            {
                _discoverQueued = false;
                if (!_enabled || _busy || _mode != Mode.Idle || !_discoverSoon) return;
                _ = TickAsync();
            }), DispatcherPriority.Background);
        }
        catch { _discoverQueued = false; }
    }

    private void OnCardHover(int quadId)
    {
        if (!_enabled || _layer == null) return;
        var win = quadId == 0 ? null : _wins.Values.FirstOrDefault(w => w.StackQuadId == quadId);
        var grp = quadId == 0 ? null : _groups.FirstOrDefault(g => g.IsSet && g.CardQuadId == quadId);
        if (ReferenceEquals(win, _hoverWin) && ReferenceEquals(grp, _hoverGroup)) return;
        _hoverWin = win;
        _hoverGroup = grp;
        // 动画中不要抢场景：交接的场景里有正在滑的代理，被这张静态场景顶掉就露了
        if (_mode == Mode.Idle && !_busy) PushScene(null);
    }

    private void OnStageClick(int x, int y)
    {
        if (!_enabled || _suspended) return;
        // 命中判定用渲染层报上来的"实际显示矩形"（悬停展开、避让中都跟得上），
        // 不再用静态槽位——悬停展开后卡片的可视边比槽位大一圈，静态判定会点空。
        var id = _layer?.HitCardId(x, y) ?? 0;
        if (id == 0) return;
        ClearFloatingRequests();
        // 点了卡片：接下来整列要重新落位，这段时间别把还按着的左键当成"拖窗口靠近列"
        _layer?.HoldDodge(450);
        var shift = (Native.GetAsyncKeyState(0x10) & 0x8000) != 0;

        _ = HandleStageCardAsync(id, shift);
    }

    private async Task HandleStageCardAsync(int id, bool shift)
    {
        // 忙时保留点击当下的 Shift 意图，不能等交接结束后把它当成单独打开。
        if (shift && !await WaitIdleAsync(2000)) return;
        _pendingMemberHwnd = IntPtr.Zero;
        // 应用组卡片：整组上舞台（每个成员一栏）。Shift+点 = 整组作为新的几栏加到当前舞台上。
        var setGroup = _groups.FirstOrDefault(g => g.IsSet && g.CardQuadId == id);
        if (setGroup != null)
        {
            if (_busy || _mode != Mode.Idle) { _pendingGroupId = setGroup.Id; return; }
            _ = SwitchToSetAsync(setGroup, join: shift);
            return;
        }

        var win = _wins.Values.FirstOrDefault(w => w.StackQuadId == id);
        if (win == null) return;

        // 应用组的成员卡：只切这一个成员（"单独应用的缩略图"就该单独切回它），组里其他成员留在列里；
        // 要整组上舞台点的是组卡片。
        var mg = GroupOf(win);
        if (mg is { IsSet: true })
        {
            if (_busy || _mode != Mode.Idle) { _pendingGroupId = mg.Id; _pendingMemberHwnd = win.Hwnd; return; }
            if (shift)
            {
                // Shift+点成员卡 = 并排开关：它不在舞台上就作为新的一栏加进来；已经在舞台上就只把它收回去
                if (mg.Wins.Any(x => SameExe(x.ExePath, win.ExePath) && x.InLayout)) _ = CollapseMemberAsync(win.ExePath);
                else
                {
                    SetSoloMember(mg, null);      // 并排：这个组两个成员的卡都该留在列里（12-13 原样）
                    _ = AddToStageAsync(ColumnsOfStage(LiveStageWins()), MemberColumns(mg, win));
                }
                return;
            }
            _ = SwitchToMemberAsync(mg, win);
            return;
        }

        if (_busy || _mode != Mode.Idle) { _pendingGroupId = win.GroupId; return; }

        // Shift+点缩略图 = 并排（把这一组和当前前台组一起放上舞台）；已在舞台的组再 Shift+点 = 收回。
        if (shift && IsGroupOnStage(win.GroupId))
        {
            _ = CollapseGroupAsync(win.GroupId);
            return;
        }
        // 点哪张卡就把那扇窗口带上舞台（macOS：缩略图=窗口，不是"切到那个应用"）
        _ = SwitchToGroupAsync(win.GroupId, win.Hwnd, join: shift);
    }

    // ---------------- 应用组（12-13） ----------------

    /// <summary>两个 exe 路径是否同一个应用（Windows 路径口径，大小写不敏感）。</summary>
    private static bool SameExe(string a, string b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>这扇窗口属于哪个组（组对象在 _groups 里，窗口只记 GroupId）。</summary>
    private Group? GroupOf(Win w) => _groups.FirstOrDefault(g => g.Id == w.GroupId);

    /// <summary>
    /// 这一组有没有组卡片可画：只有"真正的组"才有 —— 定义里至少两个成员。
    /// 只剩一个成员的组不出组卡：那张卡和成员自己的卡长得一模一样，列里就是"同一个应用两张缩略图"
    /// （用户 12-13 截图指出的正是这个）。
    /// </summary>
    private static bool HasSetCard(Group g) =>
        (AppSets.Current.ById(g.SetId)?.Members.Count ?? 0) >= 2;

    // ---------------- 舞台分栏 ----------------
    //
    // 并排的舞台是"几栏"：普通组一组一栏，应用组一个成员一栏。TransitionAsync 只认
    // columnStarts（每栏在 toStage 里的起始下标），这里负责把窗口整理成栏。

    /// <summary>舞台分栏的键：同一个键的窗口在同一栏。</summary>
    private string ColumnKey(Win w)
    {
        var g = GroupOf(w);
        return g is { IsSet: true } ? g.Id + "|" + w.ExePath : w.GroupId.ToString();
    }

    /// <summary>舞台上现在有几栏（并排 = 2 以上）。舞台上少了一栏时剩下的要铺满，见 TickAsync。</summary>
    private int StageColumnCount()
    {
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in _wins.Values)
            if (w.InLayout && !Native.IsIconic(w.Hwnd)) keys.Add(ColumnKey(w));
        return keys.Count;
    }

    /// <summary>此刻真在舞台上显示着的窗口：不在卡片列里、没停在屏幕外、没最小化。</summary>
    private List<Win> LiveStageWins() =>
        _wins.Values.Where(w => w.InLayout && !w.Parked && !Native.IsIconic(w.Hwnd)).ToList();

    /// <summary>
    /// 舞台上现有窗口怎么分栏：栏序 = 此刻屏幕上从左到右；栏内 z 序最靠上的一扇排第一
    /// （= 这一栏的活动窗口，独占前台），其余跟在后面 —— 重新排版时活动窗口不变，
    /// 用户正在看的那扇不会被同栏的别的窗口换下去。
    /// </summary>
    private List<List<Win>> ColumnsOfStage(List<Win> stage)
    {
        var cols = new List<(string Key, List<Win> Wins)>();
        foreach (var w in stage.OrderBy(w => CurrentRectOf(w).Left))
        {
            var key = ColumnKey(w);
            var c = cols.FirstOrDefault(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase));
            if (c.Wins == null)
            {
                c = (key, new List<Win>());
                cols.Add(c);
            }
            c.Wins.Add(w);
        }
        var result = new List<List<Win>>();
        foreach (var c in cols)
        {
            var top = TopmostOf(c.Wins);
            var ordered = new List<Win>(c.Wins);
            if (top != null)
            {
                ordered.Remove(top);
                ordered.Insert(0, top);
            }
            result.Add(ordered);
        }
        return result;
    }

    /// <summary>每栏在摊平列表里的起始下标（TransitionAsync 的 columnStarts / activeInColumn：栏内第一扇 = 活动窗口）。空栏跳过。</summary>
    private static List<int> ColumnsLayout(List<List<Win>> cols)
    {
        var starts = new List<int>();
        var i = 0;
        foreach (var c in cols)
        {
            if (c.Count == 0) continue;
            starts.Add(i);
            i += c.Count;
        }
        return starts;
    }

    /// <summary>
    /// 把 addCols 作为新的几栏加到舞台上：舞台上原有的窗口按 keepCols 的栏序、栏内顺序原样保留，
    /// 各自让位变窄；addCols 里的窗口从卡片列飞上来。其余窗口照旧让位进卡片列。
    /// prevSlots = 这次交接之前列里的卡（调用方在改组归属之前算好的那份，新冒出来的卡才认得出来）。
    /// </summary>
    private async Task AddToStageAsync(List<List<Win>> keepCols, List<List<Win>> addCols, SlotMap? prevSlots = null)
    {
        var cols = keepCols.Concat(addCols).Where(c => c.Count > 0).ToList();
        var toStage = cols.SelectMany(c => c).ToList();
        var onStage = new HashSet<Win>(toStage);
        var toStack = _wins.Values.Where(w => !onStage.Contains(w) && !w.InStack).ToList();
        toStack.AddRange(_wins.Values.Where(w => !onStage.Contains(w) && w.InStack && StackWinStillOnScreen(w)));
        var starts = ColumnsLayout(cols);
        RunLog.AppendFly($"stage: stage together cols={cols.Count} keep={keepCols.Count} " +
                         $"add={addCols.Sum(c => c.Count)} stack={toStack.Count}");
        await TransitionAsync(toStack, toStage, columnStarts: starts, activeInColumn: starts, prevSlots: prevSlots);
    }

    /// <summary>应用组某个成员"还在卡片列里"的窗口组成的一栏：prefer 那扇排第一（活动窗口）。</summary>
    private static List<List<Win>> MemberColumns(Group g, Win prefer)
    {
        var col = g.Wins.Where(w => SameExe(w.ExePath, prefer.ExePath) && w.HasCard)
            .OrderByDescending(w => ReferenceEquals(w, prefer))
            .ThenBy(w => Native.IsIconic(w.Hwnd) ? 1 : 0).ToList();
        return col.Count > 0 ? new List<List<Win>> { col } : new List<List<Win>>();
    }

    /// <summary>应用组在舞台上的分栏：一个成员一栏（按组定义里的成员顺序）。栏内第一扇 = 活动窗口。</summary>
    private static List<List<Win>> SetColumns(Group g, AppSets.Set set)
    {
        var cols = new List<List<Win>>();
        foreach (var exe in set.Members)
        {
            var ws = g.Wins.Where(w => SameExe(w.ExePath, exe)).ToList();
            if (ws.Count == 0) continue;
            var top = TopmostOf(ws.Where(w => !Native.IsIconic(w.Hwnd)).ToList());
            cols.Add(ws.OrderByDescending(w => ReferenceEquals(w, top))
                .ThenBy(w => Native.IsIconic(w.Hwnd) ? 1 : 0).ToList());
        }
        return cols;
    }

    /// <summary>
    /// Shift+点已经在舞台上的成员卡：只把这个成员收回卡片列，舞台上其余的按栏重新铺满。
    /// 舞台上只剩它时不收：收完就空桌面了，和"取消并排"的意图不符。
    /// </summary>
    private async Task CollapseMemberAsync(string exe)
    {
        var live = LiveStageWins();
        var leave = live.Where(w => SameExe(w.ExePath, exe)).ToList();
        var stayCols = ColumnsOfStage(live.Where(w => !SameExe(w.ExePath, exe)).ToList());
        if (leave.Count == 0 || stayCols.Count == 0) return;
        var starts = ColumnsLayout(stayCols);
        RunLog.AppendFly($"stage: member collapse {AppSets.NameOf(exe)} stay={stayCols.Sum(c => c.Count)}");
        await TransitionAsync(leave, stayCols.SelectMany(c => c).ToList(),
            columnStarts: starts, activeInColumn: starts);
    }

    /// <summary>
    /// 这扇新窗口算不算"开在已经在舞台上的那一组里"（就地叠上去、不重排，见 StackFreshOnParentAsync）。
    /// 应用组要按成员算：组里别的成员在舞台上，不代表这扇新窗口是它的子窗口 ——
    /// 否则从 Dock 单独打开一个成员时，它的窗口会叠在另一个成员上面，而不是只留它自己在舞台上。
    /// </summary>
    private bool FreshStacksOnStage(Win child)
    {
        var g = GroupOf(child);
        if (g == null) return false;
        return g.Wins.Any(w => !w.InStack && (!g.IsSet || SameExe(w.ExePath, child.ExePath)));
    }

    /// <summary>
    /// 处理挂起的"切到某某组 / 某某成员"：交接动画忙时只记 id，这里空闲后补做。
    /// 应用组要区分"整组上台"（点组卡）和"只切某个成员"（单独打开 / Alt+Tab），
    /// 所以挂起时连成员窗口一起记下来（见 OnForeground）。
    /// 挂起的 id 是应用组、又没记成员窗口 = 点的是组卡片，补做时也得按组卡片来
    /// （走 SwitchToGroupAsync 会把整组叠进一栏，和空闲时点组卡的结果对不上）。
    /// </summary>
    private async Task RunPendingAsync()
    {
        var id = _pendingGroupId;
        var member = _pendingMemberHwnd;
        _pendingGroupId = 0;
        _pendingMemberHwnd = IntPtr.Zero;
        if (id == 0) return;
        if (member != IntPtr.Zero && _wins.TryGetValue(member, out var w))
        {
            var g = GroupOf(w);
            if (g is { IsSet: true })
            {
                await SwitchToMemberAsync(g, w);
                return;
            }
        }
        var pg = _groups.FirstOrDefault(x => x.Id == id);
        if (pg is { IsSet: true })
        {
            await SwitchToSetAsync(pg, join: false);
            return;
        }
        await SwitchToGroupAsync(id);
    }

    private void OnCardRightClick(int x, int y)
    {
        if (!_enabled || _suspended) return;
        if (_busy || _mode != Mode.Idle) return;      // 交接动画中弹菜单只会让状态更难对
        var id = _layer?.HitCardId(x, y) ?? 0;
        if (id == 0) return;
        var menu = BuildCardMenu(id, x, y);
        if (menu == null || menu.Items.Count == 0) return;
        try { CardMenuRequested?.Invoke(menu); }
        catch (Exception ex) { RunLog.AppendFly("stage: card menu failed " + ex.Message); }
    }

    /// <summary>
    /// 右键菜单项：组卡片给"移出某个成员 / 打开时启动未运行 / 解散"；
    /// 普通卡给"加入某个已有的组 / 新建组"，已经在组里的给"移出组"。
    /// 组多的时候不做二级子菜单，直接把每个组平铺成一项 —— 卡片上右键本来就是"快速决定"。
    /// </summary>
    private StageCardMenu? BuildCardMenu(int id, int x, int y)
    {
        var menu = new StageCardMenu { X = x, Y = y };

        var setGroup = _groups.FirstOrDefault(g => g.IsSet && g.CardQuadId == id);
        if (setGroup != null)
        {
            var set = AppSets.Current.ById(setGroup.SetId);
            if (set == null) return null;
            menu.Title = set.Name;
            foreach (var exe in set.Members.ToList())
            {
                var target = exe;
                var label = AppSets.NameOf(exe);
                menu.Items.Add(($"{label} 移出应用组", () => _ = LeaveSetAsync(target)));
            }
            var setId = set.Id;
            menu.Items.Add((set.LaunchMissing ? "打开时启动未运行的应用  ✓" : "打开时启动未运行的应用",
                () => ToggleLaunchMissing(setId)));
            menu.Items.Add(("解散应用组", () => DissolveSet(setId)));
            return menu;
        }

        var win = _wins.Values.FirstOrDefault(w => w.StackQuadId == id);
        if (win == null) return null;
        menu.Title = AppSets.NameOf(win.ExePath);
        if (win.HasCard && HasWorkLayout())
            menu.Items.Add((win.Floating ? "置于前台" : "临时打开", () => RequestFloating(win, activate: true)));
        if (!string.IsNullOrWhiteSpace(win.ExePath))
            menu.Items.Add(AppSettings.Current.FloatingRuleItem(win.ExePath));
        var cur = AppSets.Current.SetOf(win.ExePath);
        if (cur != null)
        {
            var leaveExe = win.ExePath;
            menu.Items.Add(($"移出应用组：{cur.Name}", () => _ = LeaveSetAsync(leaveExe)));
            return menu;
        }
        foreach (var s in AppSets.Current.Sets.ToList())
        {
            var sid = s.Id;
            menu.Items.Add(($"加入应用组：{s.Name}", () => _ = JoinSetAsync(win, sid)));
        }
        menu.Items.Add(("新建应用组", () => _ = JoinSetAsync(win, null)));
        return menu;
    }

    /// <summary>等调度器空闲（不在交接、没人持忙标记）。台前调度没开 / 图层藏着 / 超时都返回 false。</summary>
    private async Task<bool> WaitIdleAsync(int maxMs)
    {
        if (!_enabled || _suspended || _mode == Mode.Off) return false;
        var sw = Stopwatch.StartNew();
        while (_busy || _mode != Mode.Idle)
        {
            if (sw.ElapsedMilliseconds >= maxMs) return false;
            await Task.Delay(25);
        }
        return _enabled && !_suspended && _mode == Mode.Idle;
    }

    /// <summary>
    /// 右键菜单「新建应用组」/「加入应用组：某组」（用户 12-13 定的模型，12-14 修正第二句）：
    ///  · 新建 = 此刻舞台上同屏的那几个应用 + 右击的这个，绑成一个组，当场并排：
    ///    舞台上原有的原样保留，右击的这个作为新的一栏加在最后。
    ///  · 加入 = 把右击的这个并进已有的组，然后**让那个组成为舞台焦点**：
    ///    整组一个成员一栏上舞台（等同点它的组卡），当前前台收回缩略图列。
    ///    以前这里和"新建"共用"加在当前舞台后面"，目标组不在前台时就成了"当前前台 + 刚加入的应用"，
    ///    用户要的那个组反而还在列里 —— 12-14 实测反馈后改成现在这样。
    /// 应用组的成员在列里各有自己的一张卡（见 ComputeSlots）。
    /// </summary>
    private async Task JoinSetAsync(Win win, string? setId)
    {
        var exe = win.ExePath;
        try
        {
            // 菜单项点下去时调度器可能正忙（一轮 Tick 的发现 / 一次交接收尾）：等它空闲再动
            if (!await WaitIdleAsync(2000))
            {
                RunLog.AppendFly($"stage: app set '{AppSets.NameOf(exe)}' ignored (busy or stage off)");
                return;
            }
            // 菜单开着的时候这扇窗口可能已经没了 / 被重新接管过：以现在跟踪着的那个为准
            if (!_wins.TryGetValue(win.Hwnd, out var live)) return;
            win = live;
            exe = win.ExePath;
            var epoch = _epoch;
            var before = ComputeSlots();                         // 列里现在有哪些卡（之后新冒出来的卡要淡入）
            var keepCols = ColumnsOfStage(LiveStageWins());

            var create = string.IsNullOrEmpty(setId);
            AppSets.Set set;
            if (create)
            {
                // 新组的成员顺序 = 舞台上从左到右的应用，右击的这个排在最后（它加在最右边）
                var stageExes = new List<string>();
                foreach (var w in keepCols.SelectMany(c => c))
                    if (!SameExe(w.ExePath, exe) && !stageExes.Any(x => SameExe(x, w.ExePath))) stageExes.Add(w.ExePath);
                if (stageExes.Count == 0)
                {
                    // 舞台上没有别的应用：没有能绑在一起的对象。不建组，按点了一下这张卡处理。
                    RunLog.AppendFly($"stage: app set '{AppSets.NameOf(exe)}' nothing else on stage, switch only");
                    await SwitchToGroupAsync(win.GroupId, win.Hwnd);
                    return;
                }
                set = AppSets.Current.Create(stageExes.Append(exe));
            }
            else
            {
                set = AppSets.Current.Join(exe, setId);
            }
            RunLog.AppendFly($"stage: app set {(create ? "create" : "join")} '{set.Name}' + {AppSets.NameOf(exe)} " +
                             $"(members={set.Members.Count} stageCols={keepCols.Count})");
            RebuildGroups();
            _ = EnsureIconsAsync();       // 新成员的图标要补上（组卡片右下那一排）
            _onChanged?.Invoke();
            if (epoch != _epoch) { PushScene(null); return; }

            var g = _groups.FirstOrDefault(x => x.IsSet && string.Equals(x.SetId, set.Id, StringComparison.Ordinal));
            if (g == null) { PushScene(null); return; }

            // 加入已有组（12-14 修正）：舞台焦点必须移到那个组本身。
            // 以前「加入」和「新建」共用同一句"舞台原有的保留、右击的应用加在最后"的动作，
            // 于是目标组不在前台时，界面上变成"当前前台应用 + 刚加入的应用"两栏并排，
            // 目标组还待在缩略图列里 —— 用户实测指出这是错的。
            // 现在等同于点目标组的组卡：整组一个成员一栏上台（缺失成员按 LaunchMissing 启动），
            // 当前前台收回缩略图列；刚加入的那扇排它那一栏首位、并带到前台。
            if (!create)
            {
                await SwitchToSetAsync(g, join: false, prefer: win.Hwnd);
                return;
            }

            // 右击的这个应用还在列里的窗口 = 要加进舞台的那一栏：点中的那扇排第一（活动窗口），没最小化的跟上。
            // 它已经有一部分窗口在舞台上（另一部分在列里）时就并进它原来那一栏，不另起一栏。
            var add = g.Wins.Where(w => SameExe(w.ExePath, exe) && w.HasCard)
                .OrderByDescending(w => ReferenceEquals(w, win)).ThenBy(w => Native.IsIconic(w.Hwnd) ? 1 : 0).ToList();
            var addCols = new List<List<Win>>();
            var own = keepCols.FirstOrDefault(c => c.Any(w => SameExe(w.ExePath, exe)));
            if (add.Count > 0)
            {
                if (own != null) own.AddRange(add);
                else addCols.Add(add);
            }

            // 交接之前先不推场景：新冒出来的那张卡由交接那一帧带着淡入（推早了就是硬出现）。
            SetSoloMember(g, null);       // 新建组当场并排：两个成员的卡都留在列里（12-13 原样）
            await AddToStageAsync(keepCols, addCols, prevSlots: before);
            if (epoch != _epoch || add.Count == 0) return;

            // 加进来的应用置前：用户是冲着它来的
            var front = add.FirstOrDefault(w => ReferenceEquals(w, win) && !Native.IsIconic(w.Hwnd))
                        ?? add.FirstOrDefault(w => !Native.IsIconic(w.Hwnd)) ?? add[0];
            RunningApps.Activate(front.Hwnd);
            RunLog.AppendFly($"stage: app set '{set.Name}' staged together cols={keepCols.Count + addCols.Count}");
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("stage: join app set failed " + ex.Message);
            PushScene(null);
        }
    }

    /// <summary>
    /// 右键「移出应用组」（12-14 晚按用户口径补了舞台侧处理）：
    ///  · 被移出的成员**正占着主界面**：从主界面撤走，回到列里当独立应用（它自己那张缩略图不变），
    ///    主界面上原组剩下的成员按栏重新铺满 —— 用户："如果在主界面就是主界面消失"。
    ///  · 它不在主界面（在列里 / 只最小化 / 没在跑）：只把组卡上它那一层贴图去掉，别的不动 ——
    ///    RebuildGroups 之后组卡贴图取自组内窗口，自然少一层。
    /// 组里只剩一个成员时组卡整张不画（`HasSetCard` 的既有规则）。
    /// </summary>
    private async Task LeaveSetAsync(string exe)
    {
        var onStage = _wins.Values
            .Where(w => SameExe(w.ExePath, exe) && !w.InStack && !Native.IsIconic(w.Hwnd)).ToList();
        var setBefore = AppSets.Current.SetOf(exe);
        var membersBefore = setBefore?.Members.ToList() ?? new List<string>();
        AppSets.Current.RemoveMember(exe);
        // 移出后只剩一个成员时 RemoveMember 会直接解散这个组（12-14 晚）：日志里记一笔，好对账
        var dissolved = setBefore != null && AppSets.Current.ById(setBefore.Id) == null;
        RunLog.AppendFly($"stage: app set leave {AppSets.NameOf(exe)} onStage={onStage.Count}" +
                         (dissolved ? $" (dissolved: '{setBefore!.Name}' 只剩一个成员)" : ""));
        foreach (var m in membersBefore) _soloMembers.Remove(m);   // 它（和可能被解散的组里其他人）不再是组员
        RebuildGroups();
        _onChanged?.Invoke();

        if (onStage.Count == 0) { PushScene(null); return; }
        if (_layer == null || _mode == Mode.Switching) { PushScene(null); return; }   // 动画中：只重画静态场景

        // 收回列：舞台上原组剩下的按栏重新铺满；一个不剩也照收（别让已经不属于这个组的应用占着主界面）
        var stay = LiveStageWins().Where(w => !SameExe(w.ExePath, exe)).ToList();
        var cols = ColumnsOfStage(stay);
        var starts = ColumnsLayout(cols);
        await TransitionAsync(onStage, cols.SelectMany(c => c).ToList(), columnStarts: starts, activeInColumn: starts);
    }

    private void DissolveSet(string setId)
    {
        var set = AppSets.Current.ById(setId);
        AppSets.Current.Dissolve(setId);
        RunLog.AppendFly($"stage: app set dissolved '{set?.Name}' id={setId}");
        RebuildGroups();
        PushScene(null);
        _onChanged?.Invoke();
    }

    private void ToggleLaunchMissing(string setId)
    {
        var s = AppSets.Current.ById(setId);
        if (s == null) return;
        s.LaunchMissing = !s.LaunchMissing;
        AppSets.Current.Save();
        RunLog.AppendFly($"stage: app set '{s.Name}' launchMissing={s.LaunchMissing}");
    }

    /// <summary>
    /// 组定义变了（加入 / 移出 / 解散）之后，按最新成员表把内存里的组对象整重整一遍：
    /// 同一个应用组的窗口全部并进同一个 Group（列里就只剩一张组卡），
    /// 不再属于任何组的窗口退回"按 exe 分"的普通组。
    /// 这样"把 A 加进 B 的组"当场就是一张卡，不用关掉台前调度再开。
    /// </summary>
    /// <summary>
    /// 组定义变了（加入 / 移出 / 解散）之后，按最新成员表把内存里的组对象整重整一遍：
    /// 同一个应用组的窗口全部并进同一个 Group（列里就只剩一张组卡），
    /// 不再属于任何组的窗口退回"按 exe 分"的普通组。
    /// 这样"把 A 加进 B 的组"当场就是一张卡，不用关掉台前调度再开。
    ///
    /// 12-14 晚：仍然存在的组**复用原对象**（Id / CardQuadId 不变）。以前每次都 new，
    /// 于是"移出一个成员"时整张组卡换成一个新 quad id —— 渲染层当成新卡重画，
    /// 而不是"组卡上少一层贴图"（用户要的正是后者）。
    /// </summary>
    private void RebuildGroups()
    {
        var oldBySet = new Dictionary<string, Group>(StringComparer.Ordinal);
        var oldByExe = new Dictionary<string, Group>(StringComparer.OrdinalIgnoreCase);
        foreach (var g in _groups)
        {
            if (g.IsSet) oldBySet.TryAdd(g.SetId, g);
            else if (g.ExePath.Length > 0) oldByExe.TryAdd(g.ExePath, g);
        }

        var bySet = new Dictionary<string, Group>(StringComparer.Ordinal);
        var byExe = new Dictionary<string, Group>(StringComparer.OrdinalIgnoreCase);
        var kept = new List<Group>();
        foreach (var w in _groups.SelectMany(g => g.Wins).ToList())
        {
            var set = AppSets.Current.SetOf(w.ExePath);
            Group host;
            if (set != null)
            {
                if (!bySet.TryGetValue(set.Id, out host!))
                {
                    host = oldBySet.TryGetValue(set.Id, out var prev)
                        ? prev                                            // 复用：组卡 quad id 保持稳定
                        : new Group { Id = _nextGroupId++, SetId = set.Id, CardQuadId = _nextQuadId++ };
                    host.Wins = new List<Win>();                          // 重新收窗口，旧的清空
                    bySet[set.Id] = host;
                    kept.Add(host);
                }
            }
            else if (!byExe.TryGetValue(w.ExePath, out host!))
            {
                host = oldByExe.TryGetValue(w.ExePath, out var prev)
                    ? prev
                    : new Group { Id = _nextGroupId++, ExePath = w.ExePath };
                host.Wins = new List<Win>();
                byExe[w.ExePath] = host;
                kept.Add(host);
            }
            w.GroupId = host.Id;
            host.Wins.Add(w);
        }
        _groups.Clear();
        _groups.AddRange(kept);
        // 组对象可能被复用、Wins 也重新收过：挂起的"切到某某组"不可信，悬停状态一起清掉
        _pendingGroupId = 0;
        _pendingMemberHwnd = IntPtr.Zero;
        _hoverWin = null;
        _hoverGroup = null;
    }

    /// <summary>
    /// 点应用组卡片：整组上舞台，每个成员一栏（栏序 = 组定义里的成员顺序，栏内沿用现有叠放规则）。
    /// join = Shift+点：舞台上原有的不动，整组的每一栏加在后面。
    /// prefer = 希望成为活动窗口的那扇（从「加入应用组：X」进来时是刚加入的应用）：
    /// 它所在那一栏把它提到首位，最后也带它到前台 —— 用户是冲着它点的。
    /// </summary>
    private async Task SwitchToSetAsync(Group g, bool join, IntPtr prefer = default)
    {
        var set = AppSets.Current.ById(g.SetId);
        if (set == null) return;
        var epoch = _epoch;

        // 组里有成员"系统里还开着窗口、却没被跟踪"：先请回来，别让它拖断这次交接
        var missing = set.Members.Where(exe => !g.Wins.Any(w => SameExe(w.ExePath, exe))).ToList();
        if (missing.Count > 0)
        {
            // 下面要等几轮发现：这期间别让 Tick 抢先起一次交接。
            // 忙标记"谁持有谁归还"：从 Tick 的挂起补做进来时它已经持有，别替人家还掉。
            var hold = !_busy;
            if (hold) EnterBusy();
            try { await AdoptSetMembersAsync(set, missing); }
            finally { if (hold) LeaveBusy(); }
            if (epoch != _epoch || !_enabled || _mode != Mode.Idle) return;
        }

        var cols = SetColumns(g, set);
        // prefer 那扇提到它所在栏的首位：栏内第一扇就是这一栏的活动窗口（独占前台）。
        if (prefer != IntPtr.Zero)
        {
            foreach (var c in cols)
            {
                var idx = c.FindIndex(w => w.Hwnd == prefer);
                if (idx <= 0) continue;
                var w = c[idx];
                c.RemoveAt(idx);
                c.Insert(0, w);
            }
        }
        if (cols.Count == 0)
        {
            RunLog.AppendFly($"stage: set '{set.Name}' has nothing to stage");
            return;
        }
        RunLog.AppendFly($"stage: set '{set.Name}' toStage={cols.Sum(c => c.Count)} cols={cols.Count} join={join}");
        SetSoloMember(g, null);          // 整组上台 / 并排：成员卡都回列里（12-13 原样）
        if (join)
        {
            await AddToStageAsync(ColumnsOfStage(LiveStageWins().Where(w => w.GroupId != g.Id).ToList()), cols);
            return;
        }

        var toStage = cols.SelectMany(c => c).ToList();
        var onStage = new HashSet<Win>(toStage);
        var toStack = _wins.Values.Where(w => !onStage.Contains(w) && !w.InStack).ToList();
        toStack.AddRange(_wins.Values.Where(w => !onStage.Contains(w) && w.InStack && StackWinStillOnScreen(w)));
        var starts = ColumnsLayout(cols);
        await TransitionAsync(toStack, toStage, columnStarts: starts, activeInColumn: starts);
        // 从「加入应用组」进来时把刚加入的那扇带到前台；点组卡照旧取第一个没最小化的
        var front = prefer != IntPtr.Zero ? toStage.FirstOrDefault(w => w.Hwnd == prefer) : null;
        ActivateTop(g, front ?? toStage.FirstOrDefault(w => !Native.IsIconic(w.Hwnd)));
    }

    /// <summary>
    /// 应用组里没被跟踪的成员：系统里还开着窗口的（典型是被最小化成未跟踪）还原并当场接管；
    /// 接管不到、或者根本没有窗口的，按设置启动。返回这次启动了几个。
    ///
    /// 以前这里 AdoptWindow 之后直接 return：整个"点组卡"的交接就此中断，那扇窗口被下一轮 Tick
    /// 当成新窗口单独送上舞台 —— 用户看到的就是"点了组卡只出来一个应用"
    /// （12-13 fly.log 21:31:02 实录：adopt 之后 toStage=1）。
    /// </summary>
    private async Task<int> AdoptSetMembersAsync(AppSets.Set set, List<string> missing)
    {
        var hwnds = new List<IntPtr>();
        foreach (var exe in missing)
        {
            var found = RunningApps.FindWindowsByExe(exe);
            var pick = found.FirstOrDefault(x => !x.Minimized) ?? found.FirstOrDefault();
            if (pick == null || Native.IsWindowHigherIntegrity(pick.Hwnd)) continue;
            RunLog.AppendFly($"stage: set '{set.Name}' adopt {AppSets.NameOf(exe)} hwnd={pick.Hwnd}");
            AdoptWindow(pick.Hwnd);
            hwnds.Add(pick.Hwnd);
        }
        // 还原 + 激活之后窗口要一小会儿才进得了枚举：当场发现几轮，把它接管进组再继续交接
        var epoch = _epoch;
        for (var attempt = 0; attempt < 5 && hwnds.Any(h => !_wins.ContainsKey(h)); attempt++)
        {
            await DiscoverAsync();
            if (epoch != _epoch || !_enabled) return 0;
            if (hwnds.All(h => _wins.ContainsKey(h))) break;
            await Task.Delay(40);
        }
        var launched = 0;
        if (set.LaunchMissing)
            foreach (var exe in missing.Where(exe => !_wins.Values.Any(w => SameExe(w.ExePath, exe))))
                if (TryLaunchExe(exe))
                {
                    _joiningSet[exe] = (set.Id, _clock.ElapsedMilliseconds + 15000);
                    launched++;
                }
                else RunLog.AppendFly($"stage: set '{set.Name}' cannot launch {AppSets.NameOf(exe)}");
        return launched;
    }

    /// <summary>
    /// 把某个应用组的「单独打开成员」状态设成 exe（null = 取消：整组上台 / 并排）。
    /// 一个组同时只留一个 solo 成员：换着点两个成员时，上了舞台的那个卡收起、回到列里的那个卡回来，
    /// 不会两张都藏掉。只按 exe 记账，判定时还要看"这扇窗口此刻真在舞台上"（见 ComputeSlots）。
    /// </summary>
    private void SetSoloMember(Group g, string? exe)
    {
        var exes = AppSets.Current.ById(g.SetId)?.Members ?? g.Wins.Select(w => w.ExePath).Distinct().ToList();
        foreach (var e in exes) _soloMembers.Remove(e);
        if (!string.IsNullOrEmpty(exe)) _soloMembers.Add(exe);
    }

    /// <summary>
    /// 单独打开 / 切到应用组的某个成员：只把这一个成员送上舞台，组里其他成员留在列里。
    /// （用户 12-13 定的：从 Dock / 开始菜单点开一个成员，或点它在列里的缩略图，就只开它自己。）
    /// 带上来的是这个成员的全部窗口（含最小化的），点中的那扇是活动窗口 ——
    /// 和普通组"点哪张卡就把那一组带上来"同一个口径。
    /// </summary>
    private async Task SwitchToMemberAsync(Group g, Win w)
    {
        var toStage = g.Wins.Where(x => SameExe(x.ExePath, w.ExePath))
            .OrderByDescending(x => ReferenceEquals(x, w))
            .ThenBy(x => Native.IsIconic(x.Hwnd) ? 1 : 0).ToList();
        if (toStage.Count == 0) return;
        var onStage = new HashSet<Win>(toStage);
        var toStack = _wins.Values.Where(x => !onStage.Contains(x) && !x.InStack).ToList();
        toStack.AddRange(_wins.Values.Where(x => !onStage.Contains(x) && x.InStack && StackWinStillOnScreen(x)));
        RunLog.AppendFly($"stage: member focus {AppSets.NameOf(w.ExePath)} wins={toStage.Count} (set kept in strip)");
        SetSoloMember(g, w.ExePath);     // 只开这一个成员：它自己的卡从列里收走，别再挂一张重复的
        await TransitionAsync(toStack, toStage, activeIndex: 0, clicked: w.Hwnd);
        ActivateTop(g, w);
    }

    /// <summary>启动一个 exe（应用组成员没在跑时用）。成功返回 true。</summary>
    private static bool TryLaunchExe(string exe)
    {
        try
        {
            if (string.IsNullOrEmpty(exe) || !System.IO.File.Exists(exe)) return false;
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"stage: launch {exe} failed {ex.Message}");
            return false;
        }
    }

    // ---------------- 发现 / 同步 ----------------

    private async Task<List<Win>> DiscoverAsync()
    {
        _discoverSoon = false;
        var fresh = new List<Win>();
        List<AppWindow> list;
        try { list = await Task.Run(() => RunningApps.Enumerate()); }
        catch { return fresh; }

        foreach (var a in list)
        {
            var w = TryAdoptDiscoveredWin(a, _stageDesktop, filterForeignDesktop: true);
            if (w != null) fresh.Add(w);
        }

        await CaptureAsync(fresh);

        // 抓不到图的窗口不接管：留在屏幕上，别把它挪走了却没有任何东西代表它
        var uncaptured = fresh.Where(x => x.TexKey == 0).ToList();
        if (uncaptured.Count > 0) DropWins(uncaptured);
        fresh.RemoveAll(w => w.TexKey == 0);
        if (fresh.Count > 0) await EnsureIconsAsync();
        return fresh;
    }

    /// <summary>记一笔「这个窗口单独打开时的位置」：更新 SoloPx 与 OrigPx（关台前调度时的还原目标），
    /// 并落盘到 SoloRects。只允许在窗口没被 tile 时调用 —— tile 矩形记进来，单独打开就会被摆回
    /// 组里那栏（12-23 的 bug），所有调用点都守着这条。</summary>
    private void RecordSolo(Win w, WRect rect)
    {
        if (!RunningApps.IsUsableRect(rect)) return;
        w.SoloPx = rect;
        w.OrigPx = rect;
        SoloRects.Set(w.ExePath, rect);
        _soloDirtyAt = _clock.ElapsedMilliseconds;
    }

    /// <summary>新 Win 的 SoloPx 种子：跨桌面存档里的旧值优先，其次落盘存档；都没有才用
    /// 「发现那一刻的当前矩形」—— 窗口若正在组里并排，那个值就是 tile 矩形，
    /// 所以存档必须排在它前面（12-23）。</summary>
    private static WRect SeedSoloPx(string exe, Win? claimed, WRect sizeRect)
    {
        if (claimed != null && RunningApps.IsUsableRect(claimed.SoloPx)) return claimed.SoloPx;
        if (SoloRects.Get(exe) is { } saved && RunningApps.IsUsableRect(saved)) return saved;
        return sizeRect;
    }

    /// <summary>过滤、跨桌面认领并构建新发现的 Win；不符合接管条件返回 null。</summary>
    private Win? TryAdoptDiscoveredWin(AppWindow a, Guid targetDesk, bool filterForeignDesktop)
    {
        if (_wins.ContainsKey(a.Hwnd)) return null;
        if (_closedWins.ContainsKey(a.Hwnd)) return null;            // 用户点了 ✕，应用还没真销毁窗口
        if (a.Minimized) return null;
        if (Native.IsWindowHigherIntegrity(a.Hwnd)) return null;    // 提权窗口不接管（也搬不动）
        // 安装程序不接管：NSIS 安装器在提权前后会反复隐藏/重建自己的窗口，
        // 接管后缩略图是空白卡片、点击只能闪一下（12-11 用户实测：装包时缩略图出现又消失、UAC 不弹）。
        // 判据用 exe 名：setup / install —— 安装包几乎都这么命名。
        var exeName = System.IO.Path.GetFileNameWithoutExtension(a.ExePath) ?? "";
        if (exeName.Contains("setup", StringComparison.OrdinalIgnoreCase) ||
            exeName.Contains("install", StringComparison.OrdinalIgnoreCase))
            return null;
        // 别的桌面上没有被 cloak 的窗口（自绘/透明工具窗等）不能混进当前桌面
        if (filterForeignDesktop && targetDesk != Guid.Empty &&
            VirtualDesktop.TryGetWindowDesktopId(a.Hwnd, out var wDesk) && wDesk != targetDesk)
            return null;
        // 如果窗口还在别的桌面存档里：还属于那边的跳过；已搬过来或所有桌面可见则认领过来
        if (TryClaimStashedWin(a.Hwnd, targetDesk, out var claimed) == StashClaim.StillOwnedElsewhere)
            return null;

        var rect = RunningApps.VisibleRectPx(a.Hwnd) ?? RunningApps.WindowRectPx(a.Hwnd);
        // 从别的桌面拖过来时可能还停在屏幕外（Parked）：保留旧存档里的真实尺寸与原始位置
        var sizeRect = rect != null && RunningApps.IsUsableRect(rect.Value)
            ? rect.Value
            : (claimed != null && RunningApps.IsUsableRect(claimed.SizePx) ? claimed.SizePx : default);
        if (sizeRect == default) return null;

        var g = GetOrCreateGroup(a.ExePath);
        // 单独位置的种子走存档（12-23）：窗口重建时若正处在组里的 tile 上，
        // 直接拿当前矩形当 SoloPx 会把 tile 固化成单独位置
        var soloSeed = SeedSoloPx(a.ExePath, claimed, sizeRect);
        var w = new Win
        {
            Hwnd = a.Hwnd,
            ExePath = a.ExePath,
            GroupId = g.Id,
            SizePx = sizeRect,
            SoloPx = soloSeed,
            Tiled = claimed?.Tiled ?? false,
            RectPx = sizeRect,
            OrigPx = claimed != null && RunningApps.IsUsableRect(claimed.OrigPx) ? claimed.OrigPx : soloSeed,
            TexKey = claimed?.TexKey ?? 0,
            Parked = claimed?.Parked ?? false,
            MovedByUs = claimed?.MovedByUs ?? false,
            StackQuadId = _nextQuadId++,
            AboveQuadId = _nextQuadId++,
            InStack = true,
            Fresh = true,
        };
        g.Wins.Add(w);
        _wins[a.Hwnd] = w;
        // AdoptWindow 预留的"从缩略图列出发"的占位槽：还原动画用它当起点
        if (_adoptFrom.Remove(a.Hwnd, out var af)) w.AdoptFrom = af;
        return w;
    }

    /// <summary>
    /// 取/建一个组。12-13：exe 属于某个应用组时，归到那个组（整个应用组在内存里只有一个 Group 对象）——
    /// 两个成员窗口在不同时刻被发现，也会落进同一个组，列里就只有一张组卡片。
    /// </summary>
    private Group GetOrCreateGroup(string exe)
    {
        var set = AppSets.Current.SetOf(exe);
        if (set != null)
        {
            var gs = _groups.FirstOrDefault(x => x.IsSet && string.Equals(x.SetId, set.Id, StringComparison.Ordinal));
            if (gs != null) return gs;
            gs = new Group { Id = _nextGroupId++, SetId = set.Id, CardQuadId = _nextQuadId++ };
            _groups.Add(gs);
            RunLog.AppendFly($"stage: app set '{set.Name}' opened as group {gs.Id} (members={set.Members.Count})");
            return gs;
        }
        var g = _groups.FirstOrDefault(x => !x.IsSet && string.Equals(x.ExePath, exe, StringComparison.OrdinalIgnoreCase));
        if (g != null) return g;
        g = new Group { Id = _nextGroupId++, ExePath = exe };
        _groups.Add(g);
        return g;
    }

    /// <summary>
    /// 抓窗口快照并上传成代理纹理。
    /// 抓图和上传都放后台线程：上传要持 _gpuLock 建纹理 + UpdateSubresource + GenerateMips，
    /// 以前跑在 UI 线程上，渲染线程（DrawLayer）要同一把锁 —— 两边互相等，
    /// 表现就是"界面卡住不动 + 动画先顿一下"。
    /// </summary>
    private async Task CaptureAsync(List<Win> wins, bool hiRes = false, string tag = "")
    {
        if (_layer == null || wins.Count == 0) return;
        var layer = _layer;
        // 高清纹理只在显存预算内抓：超了就退回卡片尺寸（960）
        var hi = hiRes && layer.TextureBytes < ProxyBudgetBytes;
        // 并行抓：多窗口时逐个 DWM 抓图会线性叠加（实测每个 30~80ms），合成一次 ~60ms 省掉这段延迟
        var shots = new (Win W, BitmapSource? Shot, WRect? Rect)[wins.Count];
        var fails = new string?[wins.Count];
        // 抓图前先分拣（12-10）：防截屏窗口、已经连续失败被拉黑的窗口，直接从这批里剔掉。
        // 它们每次抓图都要建宿主窗口 + 等两帧 + 拷屏（实测 30~80ms），结果永远是黑底 ——
        // 迅雷悬浮球（Chrome_WidgetWin_0、整窗几乎全透明）就是这样：tick 每 250ms 拉一次，
        // 每秒空转 2 次、fly.log 每秒刷 2 行。被跳过的窗口仍然照旧更新可见矩形（别的地方要用）。
        PruneCaptureFails();
        var skips = new string?[wins.Count];
        for (var i = 0; i < wins.Count; i++)
        {
            var sk = CaptureSkip(wins[i].Hwnd);
            if (sk == null) continue;
            skips[i] = sk;
            shots[i] = (wins[i], null, RunningApps.VisibleRectPx(wins[i].Hwnd));
        }
        await Task.Run(() => Parallel.For(0, wins.Count, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
        {
            if (skips[i] != null) return;      // 上面判定过：这窗口抓不到，别再花一次抓图的时间
            var w = wins[i];
            try
            {
                var rect = RunningApps.VisibleRectPx(w.Hwnd);
                // 高清：按这扇窗口实际显示的宽度抓（封顶 2560）—— 代理放大到舞台尺寸时就是 1:1。
                // 卡片列里的卡只有 ~300px 宽、用的是 mip，大纹理缩小显示反而更干净。
                var width = hi ? (int)Math.Clamp(rect?.Width ?? w.SizePx.Width, 960, 2560) : 960;
                var s = RunningApps.CaptureViaDwm(w.Hwnd, width);
                if (s == null) fails[i] = $"null stage={RunningApps.LastDwmFailStage}";
                else if (RunningApps.IsUnusableShot(s)) { fails[i] = $"unusable stage={RunningApps.LastDwmFailStage}"; s = null; }
                shots[i] = (w, s, rect);
            }
            catch (Exception ex) { fails[i] = "exception " + ex.Message; shots[i] = (w, null, null); }
        }));
        // 诊断：抓不到图的记一行（同 hwnd 只在首次失败 + 到达阈值被拉黑时各写一行）——
        // "卡片白"很可能就是这张图一直没抓到，但同一个抓不到的窗口不该每秒刷屏幕。
        for (var i = 0; i < fails.Length; i++)
        {
            if (fails[i] != null)
            {
                NoteCaptureFail(shots[i].W, shots[i].Rect, fails[i]!, tag);
                continue;
            }
            if (skips[i] == null && shots[i].Shot != null) NoteCaptureOk(shots[i].W.Hwnd);
        }

        foreach (var (w, _, rect) in shots)
        {
            if (rect != null && RunningApps.IsUsableRect(rect.Value))
            {
                w.RectPx = rect.Value;
                w.SizePx = rect.Value;
            }
        }

        // 上传也在后台线程做（StageLayer.UploadTexture 内部有 _gpuLock 保护，线程安全）
        var jobs = shots.Where(s => s.Shot != null).Select(s => (s.W, s.Shot!)).ToList();
        if (jobs.Count == 0) return;
        await Task.Run(() =>
        {
            foreach (var (w, shot) in jobs)
                {
                    try
                    {
                        var (mean, sd, white) = ShotStats(shot);
                        // 屏幕外的窗口有时只被 DWM 合成出一张白底（微信这类自绘边框窗口实测 stdev 9.1 / 白 99.8%），
                        // 拿它顶掉卡片原来那张有内容的图，就是"缩略图先有内容、约 1 秒后变白"。保留旧纹理。
                        var blank = w.Parked && (sd < 15 || white > 99);
                        // 全空/纯色的图：多半是抓不到内容的窗口（浮层、透明窗、防截屏窗）—— 但**不能只靠它**做判据。
                        // 实测反例：哔哩哔哩播放器的黑色界面 mean=3.1 stdev=13.4 white=0.0%，
                        // 和 VoiceDock 听写浮窗（mean=2.5 stdev=8.6 white=0.0%）几乎分不开。
                        // 深色主题的真实界面和纯色空图在亮度统计上就是重叠的，按图猜必然误杀真窗口。
                        // 所以这里只处理"已知该拦"的窗口：命中浮层判据、或本来就没抓到过纹理的。
                        // 普通窗口抓出黑图时保持原行为（照常上传），交给浮层判据去识别。
                        var knownOverlay = RunningApps.IsOverlayWindow(w.Hwnd);
                        var empty = knownOverlay && mean < 20 && white < 1;
                        DiagCapture(w, shot, hiRes, tag, mean, sd, white,
                            blank ? " BLANK-KEEP-OLD" : empty ? " OVERLAY-NO-CARD" : "");
                        // 关键：空图不分配 TexKey。TexKey 仍是 0 的话，DiscoverAsync 会把它归进
                        // "抓不到图的窗口不接管"那一批直接丢掉 —— 连卡片都不会建。
                        // 若先分配再跳过上传，卡片会建出来但没有纹理，仍然是一张黑卡。
                        if (blank || empty) continue;
                        if (w.TexKey == 0) w.TexKey = _nextTex++;
                        layer.UploadTexture(w.TexKey, shot);
                    }
                    catch { /* 单张上传失败：这张卡没纹理，不影响其它 */ }
                }
        });
    }

    // ---------------- 抓图失败黑名单（diag-capture 的重试策略，12-10） ----------------

    /// <summary>
    /// 同一扇窗口连续抓不到几次就拉黑、不再重试。阈值取 2：既容忍"窗口刚创建、DWM 还没合成出第一帧"
    /// 这类一次就能恢复的抖动，又能在半秒内（tick 250ms）止住无限重试。
    /// </summary>
    private const int CaptureFailThreshold = 2;
    /// <summary>
    /// 拉黑之后隔多久放一次"探测"：窗口可能只是当时在过渡动画/最小化才抓不到，
    /// 所以不是永久放弃。探测失败不会重复写日志（见 CapFail.LoggedFail）。
    /// </summary>
    private const long CaptureFailRetryMs = 60_000;
    private const long CaptureFailPruneMs = 5_000;    // 多久清一次已销毁窗口的条目
    private const int CaptureFailMaxEntries = 256;    // 兜底上限：句柄被反复复用时字典也不会无限长

    /// <summary>一扇窗口当前的抓图失败状态。按 hwnd 记，不挂在 Win 上 —— 窗口被撤出舞台
    /// 又立刻被重新接管的（迅雷悬浮球每 tick 都走一遍这个循环）不该把失败记录也一起丢掉。</summary>
    private sealed class CapFail
    {
        public int Count;         // 这一轮（上次成功之后）连续失败的次数
        public bool LoggedFail;   // "首次失败"那行写过一次；窗口恢复可抓之前不再重复写
        public bool LoggedSkip;   // "防截屏 SKIP"那行写过一次
        public long LastFailMs;   // 最近一次失败时刻（黑名单的"隔多久再探一次"以此计时）
        public uint Pid;          // 记下当时的窗口进程：句柄被系统复用时换进程了就作废旧记录
    }

    private static readonly object _capFailLock = new();
    private static readonly Dictionary<IntPtr, CapFail> _capFails = new();   // hwnd -> 失败状态
    private static readonly Queue<IntPtr> _capFailOrder = new();             // 插入顺序（裁剪用）
    private static long _capFailPruneAt;

    /// <summary>
    /// 这扇窗口现在该不该跳过抓图：返回 null 表示照常抓，否则是跳过原因。
    /// 两道闸：① 窗口自己声明了防截屏（拷屏/DWM 缩略图都只有黑底，抓多少次都不会成功）；
    /// ② 已经连续失败达到阈值被拉黑。
    /// </summary>
    private static string? CaptureSkip(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return null;

        if (RunningApps.IsCaptureBlocked(hwnd, out var affinity))
        {
            var line = "";
            lock (_capFailLock)
            {
                var st = PeekCapFailLocked(hwnd) ?? NewCapFailLocked(hwnd);
                if (!st.LoggedSkip)          // 每个窗口只提示一次
                {
                    st.LoggedSkip = true;
                    line = $"diag-capture: hwnd={hwnd} SKIP 窗口声明了防截屏 affinity=0x{affinity:X}" +
                           "（抓出来只会是黑底，之后不再尝试）";
                }
            }
            if (line.Length > 0) RunLog.AppendFly(line);
            return $"affinity=0x{affinity:X}";
        }

        lock (_capFailLock)
        {
            var st = PeekCapFailLocked(hwnd);
            if (st == null || st.Count < CaptureFailThreshold) return null;
            // 到了重试间隔就放行一次探测：抓得到就恢复（成功会清掉记录），抓不到继续静默拉黑
            if (Environment.TickCount64 - st.LastFailMs >= CaptureFailRetryMs) return null;
            return $"blacklisted fails={st.Count}";
        }
    }

    /// <summary>取这扇窗口的失败记录：pid 变了说明句柄已被别的窗口复用，旧记录（含拉黑）作废。</summary>
    private static CapFail? PeekCapFailLocked(IntPtr hwnd)
    {
        if (!_capFails.TryGetValue(hwnd, out var st)) return null;
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid != 0 && st.Pid != 0 && pid != st.Pid)
        {
            _capFails.Remove(hwnd);
            return null;
        }
        return st;
    }

    private static CapFail NewCapFailLocked(IntPtr hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        var st = new CapFail { Pid = pid };
        _capFails[hwnd] = st;
        _capFailOrder.Enqueue(hwnd);
        return st;
    }

    /// <summary>
    /// 记一次抓图失败：同一个 hwnd 只在"首次失败"和"到达阈值被拉黑"时各写一行，之后静默。
    /// 以前是每次失败都写一行 —— 一个永远抓不到的窗口（迅雷悬浮球）就能把 fly.log 每秒刷 2 行。
    /// </summary>
    private static void NoteCaptureFail(Win w, WRect? rect, string why, string tag)
    {
        var hwnd = w.Hwnd;
        var line = "";
        lock (_capFailLock)
        {
            if (hwnd == IntPtr.Zero)
            {
                line = FailLine(hwnd, rect, why, tag, w);
            }
            else
            {
                var st = PeekCapFailLocked(hwnd) ?? NewCapFailLocked(hwnd);
                st.Count++;
                st.LastFailMs = Environment.TickCount64;
                if (!st.LoggedFail)
                {
                    st.LoggedFail = true;
                    line = FailLine(hwnd, rect, why, tag, w);
                }
                else if (st.Count == CaptureFailThreshold)
                {
                    line = $"diag-capture: hwnd={hwnd} BLACKLIST 连续 {st.Count} 次抓不到" +
                           "（原因见上一行 FAILED），之后不再尝试，每 60 秒最多重探一次";
                }
            }
        }
        if (line.Length > 0) RunLog.AppendFly(line);
    }

    private static string FailLine(IntPtr hwnd, WRect? rect, string why, string tag, Win w) =>
        $"diag-capture: hwnd={hwnd} tag={tag} FAILED {why} " +
        $"parked={w.Parked} inStack={w.InStack} tex={w.TexKey} " +
        $"rect={(rect is { } r ? $"{(int)r.Width}x{(int)r.Height}" : "null")}";

    /// <summary>抓到图了：清掉这扇窗口的失败计数/拉黑状态（窗口后来恢复了要能重新抓到）。</summary>
    private static void NoteCaptureOk(IntPtr hwnd) => ForgetCaptureFail(hwnd);

    /// <summary>忘掉某扇窗口的失败记录：窗口撤出舞台、或句柄会被系统复用时都必须清，免得误伤新窗口。</summary>
    private static void ForgetCaptureFail(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        lock (_capFailLock) _capFails.Remove(hwnd);
    }

    /// <summary>
    /// 清掉已经销毁窗口的黑名单条目（最多每 5 秒做一次），并兜一个条目数上限：
    /// 句柄被反复复用的极端情况下，字典也不会随运行时间无限增长。
    /// 句柄复用（窗口销毁、句柄号被新窗口拿到）另外由 PeekCapFailLocked 的 pid 校验兜住。
    /// </summary>
    private static void PruneCaptureFails()
    {
        var now = Environment.TickCount64;
        lock (_capFailLock)
        {
            if (_capFails.Count == 0) return;
            if (now - _capFailPruneAt < CaptureFailPruneMs && _capFails.Count <= CaptureFailMaxEntries) return;
            _capFailPruneAt = now;
            foreach (var h in _capFails.Keys.ToList())
                if (!Native.IsWindow(h)) _capFails.Remove(h);
            while (_capFails.Count > CaptureFailMaxEntries && _capFailOrder.Count > 0)
                _capFails.Remove(_capFailOrder.Dequeue());
            if (_capFailOrder.Count > CaptureFailMaxEntries * 4)   // 顺序队列里陈旧的句柄太多就重建
            {
                _capFailOrder.Clear();
                foreach (var h in _capFails.Keys) _capFailOrder.Enqueue(h);
            }
        }
    }

    /// <summary>
    /// 抓图诊断（12-08）：每次要上传卡片画面时记一行 `diag-capture:`，把这张图的像素统计、
    /// 纹理 key、窗口状态一起写进 fly.log —— 用来确认"卡片变白"到底是抓到了白图、还是 key 被别的贴图顶掉。
    /// 只写日志，不改任何行为。想在 fly.log 之外再存图：在 %LOCALAPPDATA%\MacDockPrototype\ 放个
    /// 空文件 dump-capture.flag，图会落到同目录 capture-dumps\（只留最近 60 张）。
    /// </summary>
    private static void DiagCapture(Win w, BitmapSource shot, bool hiRes, string tag,
        double mean, double sd, double white, string extra = "")
    {
        try
        {
            var dup = "";
            lock (_texOwner)
            {
                if (_texOwner.TryGetValue(w.TexKey, out var owner) && owner != w.Hwnd)
                    dup = $" dup-with={owner}";
                else
                    _texOwner[w.TexKey] = w.Hwnd;
            }
            RunLog.AppendFly(
                $"diag-capture: hwnd={w.Hwnd} tag={tag} hiRes={hiRes} tex={w.TexKey}{dup}{extra} " +
                $"parked={w.Parked} inStack={w.InStack} iconic={Native.IsIconic(w.Hwnd)} " +
                $"size={shot.PixelWidth}x{shot.PixelHeight} mean={mean:0.0} stdev={sd:0.0} white={white:0.0}%");
            if (DiagDumpOn()) DumpShot(w, shot, tag);
        }
        catch
        {
            // 诊断失败不影响抓图
        }
    }

    /// <summary>诊断开关：dump-capture.flag 存在才存 PNG（每个进程只读一次）。</summary>
    private static bool DiagDumpOn()
    {
        if (_diagDump is bool on) return on;
        var flag = false;
        try { flag = System.IO.File.Exists(System.IO.Path.Combine(RunLog.Dir, "dump-capture.flag")); }
        catch { }
        _diagDump = flag;
        return flag;
    }

    private static void DumpShot(Win w, BitmapSource shot, string tag)
    {
        try
        {
            var dir = System.IO.Path.Combine(RunLog.Dir, "capture-dumps");
            System.IO.Directory.CreateDirectory(dir);
            var name = $"{DateTime.Now:HHmmss-fff}_{w.Hwnd}_{(tag.Length == 0 ? "cap" : tag)}_{(w.Parked ? "parked" : "on")}.png";
            using (var fs = System.IO.File.Create(System.IO.Path.Combine(dir, name)))
            {
                var enc = new PngBitmapEncoder();
                enc.Frames.Add(BitmapFrame.Create(shot));
                enc.Save(fs);
            }
            // 只留最近 60 张，免得长期开着把磁盘塞满
            var files = new System.IO.DirectoryInfo(dir).GetFiles("*.png");
            if (files.Length > 60)
                foreach (var f in files.OrderBy(x => x.LastWriteTimeUtc).Take(files.Length - 60))
                    try { f.Delete(); } catch { }
        }
        catch
        {
            // 存图失败不影响抓图
        }
    }

    /// <summary>
    /// 画面统计（抽样每 401 个像素取一个）：平均亮度 / 亮度标准差 / 接近纯白占比。
    /// 标准差 &lt;2 就是 IsUnusableShot 判的"纯色"；微信这类浅色界面白占比天然很高，要和白帧分开看。
    /// </summary>
    private static (double Mean, double Sd, double White) ShotStats(BitmapSource src)
    {
        var conv = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
        int w = conv.PixelWidth, h = conv.PixelHeight;
        if (w <= 0 || h <= 0) return (0, 0, 0);
        var stride = w * 4;
        var row = new byte[stride];
        long sum = 0, sum2 = 0, n = 0, white = 0, index = 0;
        for (var y = 0; y < h; y++)
        {
            conv.CopyPixels(new Int32Rect(0, y, w, 1), row, stride, 0);
            for (var x = 0; x < w; x++, index++)
            {
                if (index % 401 != 0) continue;
                var i = x * 4;
                double v = (row[i] + row[i + 1] + row[i + 2]) / 3.0;
                sum += (long)v;
                sum2 += (long)(v * v);
                if (v > 200) white++;
                n++;
            }
        }
        if (n == 0) return (0, 0, 0);
        var mean = (double)sum / n;
        var sd = Math.Sqrt(Math.Max(0, (double)sum2 / n - mean * mean));
        return (mean, sd, 100.0 * white / n);
    }

    /// <summary>每个应用抓一张大图标当卡片角标（苹果的缩略图左下角就挂着这个）。</summary>
    private async Task EnsureIconsAsync()
    {
        var layer = _layer;
        if (layer == null) return;
        // 应用组的成员也要有图标（组卡片底部那一排），所以按"组 → 成员 exe"铺开；
        // 以前只看 g.ExePath，应用组的 ExePath 是空的，一个图标都拿不到。
        var exes = new List<string>();
        foreach (var g in _groups.ToList()) exes.AddRange(g.MemberExes());
        foreach (var exe in exes.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (string.IsNullOrEmpty(exe) || _iconTex.ContainsKey(exe)) continue;
            var key = _nextTex++;
            _iconTex[exe] = key;
            System.Windows.Media.ImageSource? img;
            try { img = await Task.Run(() => Shortcuts.IconForPath(exe)); }
            catch { img = null; }
            if (img is not BitmapSource bmp)
            {
                _iconTex.Remove(exe);
                continue;
            }
            try { layer.UploadTexture(key, bmp, mips: true); } catch { /* 角标失败只是少个图标 */ }
        }
    }

    /// <summary>
    /// 应用组卡片的底板：一张 1x1 深色纹理，圆角/阴影/透视全部由着色器画。
    /// 不合成"整张组卡片"的贴图 —— 成员窗口内容一刷新，卡片上的贴纸就该跟着变，
    /// 合成静态图就得在每次窗口重绘时重拍+重传，代价远大于多画几个 quad。
    /// </summary>
    private void EnsureSetCardTexture()
    {
        if (_setCardTex != 0 || _layer == null) return;
        try
        {
            // premultiplied BGRA：14% 的深色底托。方案 A 改成"错开叠放"后不再需要整块底板
            // （第一版那种一整块 #1B1B21@88% 就是被说"丑"的原因）；只留极淡一层，
            // 让叠放窗口之间错开的那条缝不显得空，也不会读成黑板。
            const double alpha = 0.14;
            var a = (byte)Math.Round(255 * alpha);
            var px = new[]
            {
                (byte)Math.Round(0x0E * alpha),   // B
                (byte)Math.Round(0x0E * alpha),   // G
                (byte)Math.Round(0x0E * alpha),   // R
                a,
            };
            var key = _nextTex++;
            var bmp = BitmapSource.Create(1, 1, 96, 96, PixelFormats.Pbgra32, null, px, 4);
            _layer.UploadTexture(key, bmp, mips: false);
            _setCardTex = key;
        }
        catch (Exception ex)
        {
            _setCardTex = 0;
            RunLog.AppendFly("stage: set card texture failed " + ex.Message);
        }
    }

    private int IconTexFor(string exe) =>
        !string.IsNullOrEmpty(exe) && _iconTex.TryGetValue(exe, out var key) ? key : 0;

    /// <summary>
    /// 缩略图右上角 ✕ 的两张贴图（常态 / 指针压上去的 macOS 红）。整列卡片共用，上传一次即可。
    /// 贴图生成失败只是没有 ✕（CloseTexKey = 0），不影响其它功能。
    /// </summary>
    private void EnsureCloseGlyphs()
    {
        var layer = _layer;
        if (layer == null || _closeTex != 0 || _closeHotTex != 0) return;
        try
        {
            var normal = _nextTex++;
            var hot = _nextTex++;
            layer.UploadTexture(normal, CloseGlyph(96, hot: false), mips: true);
            layer.UploadTexture(hot, CloseGlyph(96, hot: true), mips: true);
            _closeTex = normal;
            _closeHotTex = hot;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("stage: close glyph upload failed " + ex.Message);
            _closeTex = 0;
            _closeHotTex = 0;
        }
    }

    /// <summary>
    /// 画一个 ✕ 圆钮：圆底 + 两条 45° 白线。
    /// 直接算像素而不是走 WPF 绘图：这张图会被渲染层当纹理采样，尺寸固定、抗锯齿只要 1px，
    /// 自己算最省事，也不受 UI 线程/布局影响。
    /// </summary>
    internal static BitmapSource CloseGlyph(int size, bool hot)
    {
        size = Math.Max(16, size);
        var stride = size * 4;
        var px = new byte[stride * size];
        var half = size / 2.0;
        var radius = half - Math.Max(1.0, size * 0.02);      // 留 1~2px 边，纹理采样不会切到圆的边缘
        var arm = half * 0.34;                                // 叉的臂长（从圆心量）
        var stroke = Math.Max(1.6, size * 0.085);             // 线宽
        // 常态：半透明黑（压在缩略图上够醒目，又不抢画面）；热态：macOS 的关闭红
        double cr = hot ? 0xFF : 0x12, cg = hot ? 0x5F : 0x12, cb = hot ? 0x57 : 0x14;
        var baseAlpha = hot ? 1.0 : 0.62;
        for (var y = 0; y < size; y++)
        {
            for (var x = 0; x < size; x++)
            {
                var dx = x + 0.5 - half;
                var dy = y + 0.5 - half;
                var inside = Math.Clamp(radius - Math.Sqrt(dx * dx + dy * dy) + 0.5, 0, 1);
                if (inside <= 0) continue;                     // 圆外全透明

                // 叉：两条 45° 直线（y=x 与 y=-x），取"到线的距离"做 1px 抗锯齿
                var onArm = Math.Abs(dx) <= arm && Math.Abs(dy) <= arm;
                var d1 = Math.Abs(dx - dy) / Math.Sqrt(2);
                var d2 = Math.Abs(dx + dy) / Math.Sqrt(2);
                var k = onArm ? Math.Clamp(stroke / 2 - Math.Min(d1, d2) + 0.5, 0, 1) : 0;

                // 白叉盖在圆底上：颜色按 k 混合；叉自己不透明白（k→1 时 alpha 也是 1）
                var r = (byte)Math.Round(cr * (1 - k) + 255 * k);
                var g = (byte)Math.Round(cg * (1 - k) + 255 * k);
                var b = (byte)Math.Round(cb * (1 - k) + 255 * k);
                var a = Math.Max(baseAlpha * inside, k);

                var o = y * stride + x * 4;
                px[o] = b;                 // BGRA：和 UploadTexture 转 Pbgra32 前的顺序一致
                px[o + 1] = g;
                px[o + 2] = r;
                px[o + 3] = (byte)Math.Round(Math.Clamp(a, 0, 1) * 255);
            }
        }
        var bmp = BitmapSource.Create(size, size, 96, 96, PixelFormats.Bgra32, null, px, stride);
        bmp.Freeze();
        return bmp;
    }

    /// <summary>
    /// 点了缩略图右上角的 ✕：把这扇窗口关掉、卡片从列里移除。
    ///
    /// 走 WM_CLOSE（和点窗口自己的关闭按钮完全一样：有未保存内容的应用照样会弹确认），
    /// 不做 TerminateProcess。这里有两个必须照顾的真实现：
    ///
    /// 1) 卡片列里的窗口多半被我们停到了屏幕外（`Parked`）。应用收到 WM_CLOSE 后如果弹
    ///    "未保存"确认框，那个框是相对 owner 定位的 —— owner 在屏幕外，框也在屏幕外：
    ///    用户既看不到也点不到，窗口永远关不掉。所以**先把它摆回原位再关**。
    ///    代价是关掉前窗口会在原位闪一下（多数应用 100~300ms 内就没了）。
    /// 2) Electron 系常把 WM_CLOSE 当成"隐藏窗口"甚至干脆不理。所以卡片先撤、窗口记进
    ///    <see cref="_closedWins"/>（发现逻辑不再把它抓回来变成卡片）；800ms 后复查，
    ///    还活着且可见就搬回屏幕内 —— 不然它会永远停在屏幕外，那才是真的"窗口丢了"。
    /// </summary>
    private void OnCardCloseRequested(int quadId)
    {
        if (!_enabled || _suspended) return;
        // 应用组组卡右上角的 ✕：解散整个组合（只删组定义，成员窗口不关），
        // 和右键菜单「解散应用组」走同一条 DissolveSet。
        var setGroup = _groups.FirstOrDefault(g => g.IsSet && g.CardQuadId == quadId);
        if (setGroup != null)
        {
            if (_busy || _mode != Mode.Idle)
            {
                RunLog.AppendFly($"stage: group close ignored (busy mode={_mode}) setId={setGroup.SetId}");
                return;
            }
            RunLog.AppendFly($"stage: group close card quad={quadId} setId={setGroup.SetId}");
            DissolveSet(setGroup.SetId);
            return;
        }
        var win = _wins.Values.FirstOrDefault(w => w.StackQuadId == quadId);
        if (win == null) return;
        if (_busy || _mode != Mode.Idle)
        {
            RunLog.AppendFly($"stage: close ignored (busy mode={_mode}) hwnd={win.Hwnd}");
            return;
        }
        var hwnd = win.Hwnd;
        var orig = win.OrigPx;
        var wasParked = win.Parked || win.MovedByUs;
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        RunLog.AppendFly($"stage: close card hwnd={hwnd} exe={System.IO.Path.GetFileName(win.ExePath)} " +
                         $"iconic={Native.IsIconic(hwnd)} parked={win.Parked}");

        // 先把卡片从列里撤掉：用户点完就该立刻看到它消失（其它卡弹簧滑到位）
        _wins.Remove(hwnd);
        _groups.FirstOrDefault(g => g.Id == win.GroupId)?.Wins.Remove(win);
        _groups.RemoveAll(g => g.Wins.Count == 0);
        if (ReferenceEquals(_hoverWin, win)) _hoverWin = null;
        if (win.TexKey != 0) { try { _layer?.DropTexture(win.TexKey); } catch { } }
        _closedWins[hwnd] = (pid, _clock.ElapsedMilliseconds);
        PushScene(SteadyScene());

        // 被我们停到屏幕外的：先摆回原位，确认框才有地方弹出来（见上面注释 1）
        if (wasParked && !Native.IsIconic(hwnd) && RunningApps.IsUsableRect(orig))
        {
            try
            {
                Native.SetWindowPos(hwnd, IntPtr.Zero, (int)orig.Left, (int)orig.Top,
                    (int)orig.Width, (int)orig.Height, 0x0004 | 0x0010);   // NOSIZE|NOZORDER|NOACTIVATE
            }
            catch { /* 摆不回去也照常发关闭：宁可闪一下也别不关 */ }
        }

        try { Native.PostMessageW(hwnd, (uint)Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero); }
        catch (Exception ex) { RunLog.AppendFly("stage: close failed " + ex.Message); }

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            try
            {
                var alive = Native.IsWindow(hwnd);
                var visible = alive && Native.IsWindowVisible(hwnd);
                var iconic = alive && Native.IsIconic(hwnd);
                // 只记结果，不再动窗口：应用把窗口藏起来（Electron 常见）本来就是它的"关闭语义"，
                // 硬 show 回来会变成"点了 ✕ 它又冒出来"。窗口还留在屏幕上的情况同理 ——
                // 它现在停在原位、用户能自己操作，比被反复搬来搬去好。
                RunLog.AppendFly($"stage: close result hwnd={hwnd} alive={alive} visible={visible} iconic={iconic}" +
                                 (alive && visible && !iconic ? " (kept out of stack until destroyed)" : ""));
            }
            catch { /* 复查失败不影响关窗本身 */ }
            _onChanged?.Invoke();
        };
        timer.Start();
        _onChanged?.Invoke();
    }

    /// <summary>
    /// 清理"被 ✕ 掉"的记录。三种情况放开：
    ///  · 窗口真销毁了（正常关闭，最常见）；
    ///  · HWND 被系统复用给了别的进程（pid 变了，说明不是原来那个窗口）；
    ///  · 记了一段时间（<see cref="ClosedWinGraceMs"/>）后窗口仍可见且不在最小化 —— 说明
    ///    应用弹了「未保存」确认框、用户点了取消，窗口本来就该留着：放回去重新接管。
    /// 刻意**不**按"一可见就放开"：关窗前后我们自己会把被停到屏幕外的窗口摆回原处，
    /// 立刻按可见性放开的话，发现逻辑马上又把它收成卡片、再停回屏幕外 ——
    /// 用户看到的就是"点了叉，缩略图又冒出来"。宽限期就是为了避开这段抖动。
    /// </summary>
    private void PruneClosedWins()
    {
        if (_closedWins.Count == 0) return;
        var now = _clock.ElapsedMilliseconds;
        foreach (var (hwnd, rec) in _closedWins.ToList())
        {
            if (!Native.IsWindow(hwnd)) { _closedWins.Remove(hwnd); continue; }
            Native.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid != rec.Pid) { _closedWins.Remove(hwnd); continue; }
            if (now - rec.At < ClosedWinGraceMs) continue;
            if (Native.IsIconic(hwnd) || !Native.IsWindowVisible(hwnd)) continue;
            var r = RunningApps.VisibleRectPx(hwnd);
            if (r == null || !RunningApps.IsUsableRect(r.Value)) continue;
            _closedWins.Remove(hwnd);
            RunLog.AppendFly($"stage: closed win still open after {now - rec.At}ms, re-adopt hwnd={hwnd}");
        }
    }

    /// <summary>
    /// 切到某一组。prefer = 用户点中的那一扇卡片对应的窗口：它要成为舞台上"独占前台"的那扇
    /// （macOS 点哪张缩略图就把那扇窗口带到前面，不是随便挑组里第一扇）。
    /// </summary>
    private async Task SwitchToGroupAsync(int groupId, IntPtr prefer = default, bool join = false)
    {
        var g = _groups.FirstOrDefault(x => x.Id == groupId);
        if (g == null) return;

        // Shift 连续添加时，保留已有的每一栏（含应用组内部的各个成员）。
        var toStage = g.Wins.Where(w => w.HasCard).ToList();
        if (join)
        {
            var add = toStage.Where(w => !Native.IsIconic(w.Hwnd))
                .OrderByDescending(w => w.Hwnd == prefer).ToList();
            if (add.Count == 0) return;
            await AddToStageAsync(ColumnsOfStage(LiveStageWins()), [add]);
            ActivateTop(g, add[0]);
            return;
        }
        if (toStage.Count == 0)
        {
            ActivateTop(g, prefer == default ? null : g.Wins.FirstOrDefault(w => w.Hwnd == prefer));
            return;
        }
        var toStageSet = new HashSet<Win>(toStage);
        var toStack = _wins.Values.Where(w => !toStageSet.Contains(w) && !w.InStack).ToList();
        // 别的组里"卡片在列里、真窗口还在屏幕上"的也要收进来，否则切组后会留下一张卡片 + 一个真窗口
        toStack.AddRange(_wins.Values.Where(w => !toStageSet.Contains(w) && w.InStack && StackWinStillOnScreen(w)));
        var active = prefer != default ? toStage.FindIndex(w => w.Hwnd == prefer) : -1;
        await TransitionAsync(toStack, toStage, activeIndex: active, clicked: prefer);
        ActivateTop(g, active >= 0 ? toStage[active] : null);
    }

    /// <summary>这组现在有没有窗口在舞台上（不在卡片列里就算）。</summary>
    private bool IsGroupOnStage(int groupId) =>
        _groups.FirstOrDefault(g => g.Id == groupId)?.Wins.Any(w => w.InLayout) == true;

    /// <summary>舞台上现在有几组（并排 = 2）。</summary>
    private int StageGroupCount() => _groups.Count(g => g.Wins.Any(w => w.InLayout));

    /// <summary>
    /// 把一组从舞台收回卡片列（Shift+点已在舞台的组 = 取消并排）。
    /// 舞台上只剩这一组时不收：收完就空桌面了，和"取消并排"的意图不符。
    /// </summary>
    private async Task CollapseGroupAsync(int groupId)
    {
        var g = _groups.FirstOrDefault(x => x.Id == groupId);
        if (g == null) return;
        var leave = g.Wins.Where(w => !w.InStack).ToList();
        if (leave.Count == 0) return;
        var stay = _wins.Values.Where(w => !leave.Contains(w) && w.InLayout).ToList();
        if (stay.Count == 0) return;
        var cols = ColumnsOfStage(stay);
        var starts = ColumnsLayout(cols);
        await TransitionAsync(leave, cols.SelectMany(c => c).ToList(), columnStarts: starts, activeInColumn: starts);
    }

    /// <summary>
    /// 按当前舞台上的窗口重新排版（纯重排：不进不出卡片列）。
    /// 用在"并排时其中一栏关掉/最小化，剩下的要铺满"。
    /// 按现有的栏重排（普通组一栏、应用组的每个成员一栏）：应用组自己并排时是一个组占几栏，
    /// 少了一个成员也要铺满；以前只按"组数"切两栏，应用组会被整组叠回一栏。
    /// </summary>
    private async Task RestageAsync()
    {
        if (_mode != Mode.Idle) return;
        var cols = ColumnsOfStage(LiveStageWins());
        if (cols.Count == 0) return;
        var starts = ColumnsLayout(cols);
        await TransitionAsync(new List<Win>(), cols.SelectMany(c => c).ToList(),
            columnStarts: starts, activeInColumn: starts);
    }

    private static void ActivateTop(Group g, Win? prefer = null)
    {
        // 12-06l：组里全是最小化窗口时以前直接静默返回（w == null 什么都不做）——
        // 用户点 Dock 图标/预览卡片就"点了没反应"（12-06 实录：explorer 组唯一窗口被
        // 非 intercept 路径最小化成 InStack=false + iconic，TryHandleDockClick 认领后
        // SwitchToGroupAsync 的 toStage 为空、这里找不到醒着的窗口，点击凭空消失）。
        // macOS 语义：点图标永远把应用唤起来 —— 没有醒着的就还原第一个（Activate 自带
        // iconic→RestoreWindow），还原上台的后续交给 OnForeground 正常交接。
        var w = prefer ?? g.Wins.FirstOrDefault(x => !Native.IsIconic(x.Hwnd)) ?? g.Wins.FirstOrDefault();
        if (w != null) RunningApps.Activate(w.Hwnd);
    }

    /// <summary>
    /// 舞台上哪扇窗口是"活动"的（12-06h 堆叠排布里独占前台、全尺寸的那扇）：
    /// 前台窗口在组里就它活动（开启台前调度时用户正看着的那扇）；否则与 ActivateTop
    /// 同一条规则——第一扇没最小化的，保证"独占的那扇"和切换后置顶的是同一扇。
    /// </summary>
    private static int ActiveStageIndex(List<Win> toStage)
    {
        var fg = Native.GetForegroundWindow();
        var i = toStage.FindIndex(w => w.Hwnd == fg);
        if (i >= 0) return i;
        i = toStage.FindIndex(w => !Native.IsIconic(w.Hwnd));
        return i >= 0 ? i : 0;
    }

    /// <summary>
    /// 一次完整的交接：toStack 的窗口滑进左侧卡片列，toStage 的窗口从卡片滑到舞台。
    /// 两组代理在同一次 UpdateScene 里提交，中间没有"旧组已经走了、新组还没来"的帧。
    ///
    /// 12-06e 动画重排（用户："切换动画能否做好点，丝滑点不要有跳跃的感觉"）：
    ///  · 目标组恢复入场动画 —— 代理从它在卡片列里的槽位飞到舞台矩形，途中从"侧身"转成正对，
    ///    飞到位之后才揭示真窗口、代理原地淡出。这是 macOS 的做法，也是"跳跃感"的最大来源：
    ///    12-06d 把入场代理全删了之后，目标组是 SetWindowPos 瞬间落位的，零过渡。
    ///  · 入场代理用快弹簧（omega 40，settle ~230ms），把"代理飞着、真窗口还没上屏"的死区
    ///    压到比 12-06c 的 0.5~1.2s 短一个量级。
    ///  · 代理上屏后不再原地停 90ms（delayMs 90 → 0）：那一停顿本身就是"卡一下再动"。
    ///  · 换层（过渡层 → 背景层）改成两阶段：先让背景层把卡片画出来、过渡层的代理原地留着，
    ///    等背景层真的上屏一帧再撤过渡层。两层是不同 swapchain，Present 不同步，
    ///    一次提交里同时清 A 加 B 会漏一帧空白或重影。
    /// </summary>
    private async Task TransitionAsync(List<Win> toStack, List<Win> toStage,
        Dictionary<Win, WRect>? fromOverride = null, bool skipCapture = false,
        double delayMs = 0, int epoch = -1, int activeIndex = -1, IntPtr clicked = default,
        IReadOnlyList<int>? columnStarts = null, IReadOnlyList<int>? activeInColumn = null,
        SlotMap? prevSlots = null, bool floating = false, SplitSession? focusBack = null)
    {
        if (_layer == null || _mode == Mode.Switching) return;
        if (toStack.Count == 0 && toStage.Count == 0) return;
        if (epoch < 0) epoch = _epoch;
        _mode = Mode.Switching;
        HideSplitTools();
        _switchAt = _clock.ElapsedMilliseconds;
        _hoverWin = null;
        var layer = _layer;
        var frame0 = layer.FrameSeq;   // 这次切换一共画了多少帧（限帧前后对比用）
        long tMark = 0, tCapture = 0, tPark = 0, tSettle = 0, tPaint = 0;
        try
        {
            // 0) 两批窗口的实际矩形先刷新（12-06i 修"用户拉大的窗口莫名被缩小"；12-06k 扩到 toStack）：
            //    RectPx/SizePx 只在入列抓图那一刻记录，之后用户自己 resize 从不回写 —— 组内一有
            //    新窗口/切换，全组就按旧尺寸重排，拉大的微信被强制缩回。toStack 也要刷：卡片槽
            //    按真实宽高比排，旧尺寸会让卡片变形。只刷"真实可见、没被我们停靠"的：
            //    park 在屏幕外的窗口拿不到有效矩形，保留原值。
            foreach (var w in toStage.Concat(toStack))
            {
                if (w.Parked || Native.IsIconic(w.Hwnd)) continue;
                try
                {
                    var cur = RunningApps.VisibleRectPx(w.Hwnd);
                    if (cur != null && RunningApps.IsUsableRect(cur.Value))
                    {
                        w.RectPx = cur.Value;
                        w.SizePx = cur.Value;
                        if (w.InLayout && !w.Tiled) RecordSolo(w, cur.Value);
                    }
                }
                catch { /* 单扇刷新失败不影响排版 */ }
            }

            // 1) 卡片纹理重抓推迟到交接收尾之后（12-06k）：toStack 的卡片纹理本来就存在，
            //    重抓只是让内容新一点。以前这里同步 await：点击后屏幕完全静止 77~333ms，
            //    "新界面都出现了、旧的还没开始退"的慢半拍主体就是这段；中间一版改成动画期间
            //    后台抓，又会在飞行最猛的几帧抢 GPU 锁 —— 用户要求丝滑，现在动画期间完全不抓，
            //    收尾后再补（DWM 抓不到屏幕外的就保持旧纹理，无副作用）。
            List<Win>? recapture = skipCapture
                ? null
                : toStack.Where(w => !Native.IsIconic(w.Hwnd) && w.TexKey != 0).ToList();
            // 2) 目标组的舞台矩形（按窗口自己的尺寸算）—— 2b 的 Fresh 摆位马上要用。
            //     12-06h 堆叠排布：活动窗口独占舞台，其余压后面露边（见 StageLayout.StageRects）。
            //     并排（columnStarts 两栏）：每栏各自算，栏内规则不变。
            var activeIdx = activeIndex >= 0 && activeIndex < toStage.Count ? activeIndex : ActiveStageIndex(toStage);
            var joining = toStage.Any(w => !w.Tiled || w.InStack || w.Parked || w.Fresh || Native.IsIconic(w.Hwnd));
            var stageRects = PlanStage(toStage, activeIdx, columnStarts, activeInColumn, floating, focusBack);
            // 组合入场只展示最终尺寸的真窗口。单开时的旧快照拉满分屏区域后，
            // 字体、工具栏都会先放大，等真实内容重排才缩回去。组内换位仍保留滑动。
            var splitEntry = joining && !floating && fromOverride == null && _split is { Focus: null };
            tMark = _clock.ElapsedMilliseconds - _switchAt;
            tCapture = 0;   // 抓图已转后台（只负责刷新卡片纹理），不再计入切换耗时

            // 2b) 刚出现的窗口立刻摆到它的舞台矩形上（赶在它被用户看清之前）。
            //     从 Dock 打开的应用不该"先在应用自己要的位置露一下，再跳到舞台"——
            //     这一句就是"打开时界面闪一下"的直接修复。它们已经在舞台上了，所以不再播入场代理。
            //     12-09：摆位放后台并行 —— ShowWindow/SetWindowPos 遇到无响应窗口会在 UI 线程上卡到系统超时。
            var freshPlace = new List<(Win W, WRect To)>();
            for (var i = 0; i < toStage.Count; i++)
            {
                var w = toStage[i];
                if (!w.Fresh) continue;
                var to = i < stageRects.Count ? stageRects[i] : w.RectPx;
                if (Math.Abs(to.Left - w.RectPx.Left) < 1 && Math.Abs(to.Top - w.RectPx.Top) < 1 &&
                    Math.Abs(to.Width - w.RectPx.Width) < 1 && Math.Abs(to.Height - w.RectPx.Height) < 1) continue;
                freshPlace.Add((w, to));
            }
            await RestoreWindowsAsync(freshPlace);

            // 3) 旧槽位（toStage 现在还在卡片列里）→ 改标记 → 新槽位
            //    注意：应用组的成员窗口在舞台上时也有一张自己的列卡（12-13 用户定的模型），
            //    所以 oldSlots 不再等价于"在列里"。判断"切换前是否真在列里"要用 InStack 快照。
            var wasInStack = new HashSet<Win>(_wins.Values.Where(w => w.InStack));
            var oldSlots = prevSlots ?? ComputeSlots();   // prevSlots：调用方在改组归属之前算好的那份
            foreach (var w in toStack) w.InStack = true;
            foreach (var w in toStage)
                if (floating) w.Float(); else w.InStack = false;
            var newSlots = ComputeSlots();

            //    这次才在列里冒出来、又没有代理替它演的卡（下面交给 BuildScene 淡入）：
            //    典型是刚被拉进应用组、此刻还在舞台上的那个应用 —— 它从此在列里有自己的卡了，
            //    而它的窗口哪儿都不去，没有"飞进去"这个过程可演。
            var appearing = newSlots.Tiles.Keys.Where(t => !oldSlots.ContainsKey(t)).ToList();

            //    这次才出现的组卡片：12-14 组卡改常驻之后，"整组被切走 / 被收进列"都不再有
            //    从无到有这一下；剩下一种 —— 组定义从 1 个成员长到 2 个（加入应用组），
            //    那一刻列里才第一次有组卡，让它从舞台上这组窗口围成的区域收拢淡入，不要一帧硬跳出来。
            var risingCards = new List<(Group G, WRect Card, WRect From)>();
            if (fromOverride == null && _setCardTex != 0)
            {
                foreach (var kv in newSlots.Cards.ToList())
                {
                    var rg = kv.Key;
                    if (oldSlots.Cards.ContainsKey(rg)) continue;      // 本来就在列里，位置上不变
                    var fromRects = rg.Wins.Where(w => !w.Parked && w.TexKey != 0)
                        .Select(w => w.RectPx).Where(r => r.Width > 4 && r.Height > 4).ToList();
                    if (fromRects.Count == 0) continue;
                    risingCards.Add((rg, kv.Value, UnionOf(fromRects)));
                    newSlots.Cards.Remove(rg);                         // 由过渡层的代理代表它
                }
            }

            // 3b) 已经在舞台上的同组窗口：活动窗口换了（点的是同组另一张卡 / 新窗口并进这一组），
            //     它的舞台矩形就要变（居中独占 ↔ 压后面露边）。以前是第 7 步裸 SetWindowPos 一步跳过去 ——
            //     用户说的"点一下，其它窗口往后退一下"就是这一下。现在让真窗口自己逐帧滑过去：
            //     它一直在屏幕上、内容是实时的，不需要代理遮，也没有"代理换真窗口"的交接。
            //     开启路径（fromOverride）不走这条：那里的入场代理 + 撤到屏幕外已经处理好了。
            var shifting = new List<(Win W, WRect From, WRect To)>();
            if (fromOverride == null && !splitEntry)
            {
                for (var i = 0; i < toStage.Count; i++)
                {
                    var w = toStage[i];
                    if (w.Fresh || w.Parked || Native.IsIconic(w.Hwnd)) continue;
                    if (wasInStack.Contains(w)) continue;      // 在卡片列里的：走入场代理
                    var to = i < stageRects.Count ? stageRects[i] : w.RectPx;
                    if (Math.Abs(to.Left - w.RectPx.Left) < 2 && Math.Abs(to.Top - w.RectPx.Top) < 2 &&
                        Math.Abs(to.Width - w.RectPx.Width) < 2 && Math.Abs(to.Height - w.RectPx.Height) < 2) continue;
                    shifting.Add((w, w.RectPx, to));
                }
            }
            var sliding = new HashSet<Win>(shifting.Select(s => s.W));

            // 4) 一次提交：Back 只画"没在动"的卡片；Above 画两组正在滑的代理。
            //    静态卡（留在列里的那些）这时候不跟着重排：它们的槽位马上会变（整列要重新居中），
            //    跟着一起动就是"点一下，整屏都在抖"。这里让它们原地等一拍（MoveDelayMs），
            //    飞行中的代理先把视线带走，之后整列再从下往上轻轻沉到新槽位。
            var scene = BuildScene(newSlots, skipBack: toStack, omega: StripReflowOmega,
                moveDelayMs: StripReflowDelayMs, staggerMs: StripReflowStaggerMs, appearing: appearing);
            var idx = 0;
            foreach (var w in toStack)
            {
                if (w.TexKey == 0) continue;
                var slot = newSlots.TryGetValue(w, out var s) ? s : w.RectPx;
                var from = fromOverride != null && fromOverride.TryGetValue(w, out var fr) ? fr : w.RectPx;
                // tilt=1 / fromTilt=0：从舞台上正对的窗口滑进卡片列，途中慢慢"转过身子"，
                // 到位时角度和静态卡片一致，提升到背景层那一帧不会"啪"一下变斜。
                scene.Above.Add(MakeQuad(w, w.AboveQuadId, from, slot,
                    delayMs + Math.Min(idx++, 6) * 12, alpha: 1, hitTest: false, above: true,
                    tilt: 1, fromTilt: 0, omega: LeaveOmega));
            }

            // 4b) 入场代理：从卡片列里的槽位飞到舞台矩形，角度从"侧身"转成正对。
            //     只给"原本就在卡片列里"的窗口播：已经在舞台上的同组窗口保持原位不动，
            //     Fresh 的新窗口 2b 已经摆好了 —— 再飞一个代理过来就是叠影。
            var entering = new List<(Win W, WRect To)>();
            // 12-06k 顺序感：先让旧组动起来，新组晚 140ms 起飞 —— 用户要求"旧界面先退、新界面随后到"。
            //    两组同时起飞会读成"新的先到"：入场弹簧更快（omega 58）、还先揭示真窗口。
            //    没有旧组要退（新窗口直入 / 关闭收场）就不额外等。
            var enterLead = toStack.Count > 0 ? EnterLeadMs : 0;
            for (var i = 0; !splitEntry && i < toStage.Count; i++)
            {
                var w = toStage[i];
                if (w.TexKey == 0 || w.Fresh) continue;
                // 原来不在卡片列里的：开启路径（fromOverride 记录每扇窗口的当前位置）从它
                // 现在的位置播同一条入场弹簧 —— 12-06g 以前直接不播，第 7 步
                // RestoreWindowTo 裸 SetWindowPos，"开启时前置窗口闪一下"就是这一跳。
                // 正常切组没有 fromOverride：不在卡片列的照旧不播。
                // 只有"切换前真在列里"的才从那张列卡起飞；应用组的成员在舞台上时也有一张
                // 自己的列卡（12-13），用"有槽位"当判据会让它凭空从列卡飞过来。
                var fromOldSlot = wasInStack.Contains(w);
                WRect from;
                if (fromOldSlot)
                {
                    from = oldSlots.TryGetValue(w, out var slotFrom) ? slotFrom : w.RectPx;
                }
                else if (fromOverride != null && fromOverride.TryGetValue(w, out var overrideFrom))
                {
                    from = overrideFrom;
                }
                else continue;
                var to = i < stageRects.Count ? stageRects[i] : w.RectPx;
                // 用户点的就是这一张：它此刻还是"悬停放大"的样子，代理从放大后的矩形起飞、
                // 飞行途中收到原尺寸 —— 从原尺寸起飞的话，点下去那一下这张卡会先"缩一下"。
                var picked = clicked != IntPtr.Zero && w.Hwnd == clicked && fromOldSlot;
                if (picked) from = StageLayout.ScaleAbout(from, StageLayer.HoverExpand);
                entering.Add((w, to));
                // omega 58 ≈ ~170ms 收敛；NeedEnter = 到位即报 EnterDone，第 6 步不等旧组尾巴
                scene.Above.Add(MakeQuad(w, w.AboveQuadId, from, to,
                    delayMs + enterLead, alpha: 1, hitTest: false, above: true,
                    tilt: 0, fromTilt: fromOldSlot ? 1 : 0, omega: EnterOmega, needEnter: true,
                    fromExpand: picked ? StageLayer.HoverExpand : 1));
            }
            foreach (var (g, card, fromRect) in risingCards)
            {
                // 从舞台上这组窗口围成的区域收拢到组卡槽位、同时从透明淡入：
                // 起点是正对屏幕的真窗口（Tilt 0），到位时和静态组卡一样侧身（Tilt 1）。
                scene.Above.Add(new StageQuad
                {
                    Id = g.CardQuadId,
                    TexKey = _setCardTex,
                    X = card.Left, Y = card.Top, W = card.Width, H = card.Height,
                    HasFrom = true,
                    FromX = fromRect.Left, FromY = fromRect.Top, FromW = fromRect.Width, FromH = fromRect.Height,
                    Alpha = 1, FromAlpha = 0, AlphaMs = SetCardRiseMs,
                    RadiusPx = 12 * _layout.Dpi, RadiusEndPx = -1,
                    ShadowPx = 20 * _layout.Dpi, ShadowAlpha = 0.34,
                    Tilt = 1, HasFromTilt = true, FromTilt = 0,
                    Omega = LeaveOmega,
                    HitTest = false,                          // 飞行中的组卡不吃点击
                    Decals = BuildSetDecals(g, card),         // 贴纸归一化，跟着卡片一起收拢
                });
            }

            layer.Show(true, scene.Above.Count > 0);     // 先显示再提交：渲染线程处理新场景时过渡层必须已经可见
            layer.UpdateScene(scene);
            await layer.WaitForSceneAsync(300);          // 异步等：不冻 UI 线程
            if (epoch != _epoch) return;

            // 5) 代理已经盖住真窗口 → 现在才把真窗口挪走。
            //    toStage 不用挪：它们本来就被停靠在屏幕外（Fresh 的已在 2b 摆上舞台）。
            //    toStack 里的 Fresh（开启时刚发现、或后台新冒出来的别组窗口）必须挪走：
            //    以前的条件是"Fresh 一律不挪"，开启台前调度时所有窗口都是 Fresh，
            //    于是其余组的窗口全部留在屏幕上 —— 这就是"开了台前调度其他软件还在主界面"的根因。
            var toPark = toStack
                .Where(w => !w.Parked && !Native.IsIconic(w.Hwnd))
                .ToList();
            // 12-06g 开启路径：前台组的真窗口也撤到屏幕外 —— 入场代理飞离原位后，
            // 真窗口留在原地会裸露到第 7 步（~170ms）。撤走后代理到位、第 7 步直接
            // 揭到舞台矩形，任何时刻只有一份可见。Fresh 已在 2b 摆上舞台，不动它；
            // 抓不到图的（TexKey==0）没有代理遮着，撤了就是凭空消失，也留在原地。
            if (fromOverride != null)
                toPark.AddRange(toStage.Where(w => w.TexKey != 0 && !w.Fresh && !w.Parked && !Native.IsIconic(w.Hwnd)));
            if (toPark.Count > 0)
            {
                var jobs = toPark.Select(w => HandleParkAsync(w, epoch)).ToArray();
                var parked = Task.WhenAll(jobs);
                if (await Task.WhenAny(parked, Task.Delay(ParkWaitMs)) != parked)
                    RunLog.AppendFly($"stage: deferred parking {jobs.Count(t => !t.IsCompleted)}");
            }
            if (epoch != _epoch) return;
            tPark = _clock.ElapsedMilliseconds - _switchAt - tMark;
            tMark = _clock.ElapsedMilliseconds - _switchAt;

            // 5b) 舞台上让位的窗口现在开始自己滑（与飞行代理同一时刻起步）。
            //     放后台线程：窗口无响应时 SetWindowPos 会卡住系统超时，不能占着 UI 线程。
            var slides = new List<Task>();
            foreach (var (w, from, to) in shifting)
                slides.Add(Task.Run(() => SlideWindowTo(w, from, to, SlideMs)));

            // 6) 只等入场代理到位（卡片列→舞台那一段）。旧组滑进卡片列的尾巴不等了：
            //    视线焦点已经在舞台上，列那边的尾巴收没收完根本看不出来 —— 12-06f 之前
            //    这里等全场收敛（settle 实测 335~470ms），是"过程感明显"的最大一段。
            //    没有入场代理（新窗口直入 / 只进列）照旧等收敛，promote 才不会吃掉飞行中的代理。
            if (splitEntry)
            {
                // 旧组收回期间在屏外完成重排。无需等收回动画完全停稳，新组可以直接就位。
                await PrepareSplitEntryAsync(toStage, stageRects);
            }
            else if (entering.Count > 0) await WaitEnterDoneAsync(layer, 500);
            else if (toStack.Count > 0) await WaitAboveIdleAsync(layer, 500);
            // 只剩"目标组直接上台"（开启台前调度 / 新窗口直入）时没有任何代理要等：
            // 开启路径做过实测，多等一层会白花上千毫秒（UI 线程在开启阶段还忙着抓图/还原）。
            if (epoch != _epoch) return;
            tSettle = _clock.ElapsedMilliseconds - _switchAt - tMark;
            tMark = _clock.ElapsedMilliseconds - _switchAt;

            // 7) 入场代理到位 → 揭示目标真窗口（此刻还被代理盖着，看不到跳变）
            //    12-09：放后台并行（原来在 UI 线程逐个 ShowWindow/SetWindowPos，
            //    遇到无响应窗口就是 08:46:01 那次的 paint=763ms，整个 Dock 跟着卡）。
            var reveal = new List<(Win W, WRect To)>();
            for (var i = 0; i < toStage.Count; i++)
            {
                var w = toStage[i];
                if (sliding.Contains(w)) continue;     // 正在自己滑过去（5b），不在这里一步跳到位
                reveal.Add((w, i < stageRects.Count ? stageRects[i] : w.RectPx));
            }
            await RestoreWindowsAsync(reveal, splitEntry);
            tPaint = _clock.ElapsedMilliseconds - _switchAt - tMark;
            tMark = _clock.ElapsedMilliseconds - _switchAt;

            // 7a) 同时等两件事（都异步，不占 UI 线程）：
            //     · 旧组滑进卡片列的尾巴落定（promote 换层时静态卡才冒出来，飞行中会和它重影）；
            //     · 目标真窗口真的画出内容（连续两次抓图都有内容）。不等就淡出代理，
            //       会看到"代理淡了、下面还是没画完的黑窗口"那一闪 —— 以前只有注释写着要等，
            //       实现早被删了（WaitPaintedAsync 一直是死代码）。
            // 7a) 同时等两件事（都异步，不占 UI 线程）：
            //     · 过渡层的飞行代理落定（promote 换层时静态卡才冒出来，飞行中会和它重影）；
            //     · 刚掀开的那扇真窗口真的画出内容（连续两次抓图都有内容）。不等就淡出代理，
            //       会看到"代理淡了、下面还是没画完的黑窗口"那一闪 —— 以前只有注释写着要等，
            //       实现早被删了（WaitPaintedAsync 一直是死代码）。只等"从缩略图里展开"的那些，
            //       已经在舞台上的同组窗口一直是画着的，不用等。
            var painted = WaitPaintedAsync(
                entering.Where(e => !Native.IsIconic(e.W.Hwnd)).ToList(), 150, 230);
            //     换层只等过渡层（飞行代理）落定：卡片列的重新落位比飞行慢一档，
            //     但它在背景层，晚一点落完不会被换层切断 —— 等它只会让代理多盖住真窗口 100ms+。
            //     入场代理 step 6 已经等过了，这里要等的只有"滑进卡片列"的那批。
            //     12-09：用宽松判定（视觉到位）—— 换层只需要两层像素对得上，0.3px 的最后一段是白等。
            long tAbove1 = 0, tFade = 0;
            if (toStack.Count > 0)
            {
                var swAbove = Stopwatch.StartNew();
                await WaitAboveIdleAsync(layer, 320, loose: true);
                tAbove1 = swAbove.ElapsedMilliseconds;
            }
            var paintStats = await painted;
            if (epoch != _epoch) return;

            // 7b) 让位窗口滑完没：没按时滑完（无响应窗口）就直接摆到位，状态记账统一在这里收口。
            if (slides.Count > 0)
            {
                await Task.WhenAny(Task.WhenAll(slides), Task.Delay(SlideWaitMs));
                await Task.Run(() =>
                {
                    foreach (var (w, _, to) in shifting)
                    {
                        try { RestoreWindowTo(w, to); }
                        catch { /* 单个窗口失败不影响其它 */ }
                    }
                });
            }

            // 8) 两阶段换层：
            //    8a) 背景层开始画 toStack 的静态卡片，过渡层的代理原地留着（已收敛，不会动），
            //        入场代理原地淡出。像素完全一样，所以这一帧两层重合也看不出重影。
            //        淡出用 RevealFadeMs（90ms）：这一层"缩略图溶成真窗口"的时间越短，
            //        越只读成"清晰了一下"，不至于看出是两张画面在交叠。
            var promote = SteadyScene();
            foreach (var w in toStack)
            {
                if (w.TexKey == 0 || !newSlots.TryGetValue(w, out var s)) continue;
                promote.Above.Add(MakeQuad(w, w.AboveQuadId, s, s,
                    0, alpha: 1, hitTest: false, above: true, tilt: 1, fromTilt: 1));
            }
            foreach (var (w, to) in entering)
            {
                promote.Above.Add(MakeQuad(w, w.AboveQuadId, to, to,
                    0, alpha: 0, hitTest: false, above: true, tilt: 0, fromTilt: 0, alphaMs: RevealFadeMs));
            }
            layer.UpdateScene(promote);
            await layer.WaitForSceneAsync(200);          // 背景层的卡片真的上屏了
            // 等入场代理真的淡完再撤过渡层：以前这一句紧接着就是 8b，
            // 90~150ms 的淡出只演了不到一帧就被整层撤掉 —— 用户看到的就是"啪一下换成真窗口"。
            var swFade = Stopwatch.StartNew();
            await WaitAboveIdleAsync(layer, 220);
            if (epoch != _epoch || layer != _layer) return;
            tFade = swFade.ElapsedMilliseconds;

            //    8b) 过渡层清空并收起（同一份 Back 参数：卡片列还在沉位，别把它的排队目标顶掉）
            //    12-09：不再等"清空帧" —— 淡出结束时过渡层只剩旧组代理（已在槽位上、和背景层像素一致）
            //    和 alpha=0 的入场代理（绘制时跳过），直接收起和等一帧再收起在屏幕上完全等价。
            layer.UpdateScene(SteadyScene());
            layer.Show(true, false);
            // 代理撤了，系统过渡要还给这批窗口（否则它们以后最大化/还原都没有系统动画）
            foreach (var w in toStack) EnableTransitions(w.Hwnd);
            foreach (var w in toStage) EnableTransitions(w.Hwnd);
            foreach (var w in _wins.Values) w.Fresh = false;

            // 交接收尾后补抓卡片纹理（12-06k）：动画已结束，上传不再和飞行帧抢 GPU 锁。
            // entering 的窗口也补抓一次：揭示时换上的是舞台尺寸的高清纹理（盖住真窗口那一下用），
            // 收尾后换回卡片尺寸，显存回到平时的水平。
            if (recapture != null)
            {
                if (splitEntry)
                    foreach (var w in toStage)
                        if (w.TexKey != 0 && !recapture.Contains(w)) recapture.Add(w);
                foreach (var w in entering.Select(e => e.W))
                    if (!recapture.Contains(w)) recapture.Add(w);
                // 这次才在列里冒出来的卡（还在舞台上的应用组成员）：补抓一张当前画面，别停留在旧快照上
                foreach (var w in appearing)
                    if (!recapture.Contains(w) && !Native.IsIconic(w.Hwnd)) recapture.Add(w);
            }
            if (recapture is { Count: > 0 })
                _ = Task.Run(async () => { try { await CaptureAsync(recapture, hiRes: true, tag: "tail"); } catch { } });

            _mode = Mode.Idle;
            if (!floating && toStage.Count > 0) _stageGroupsSeen = StageColumnCount();
            SyncSplitTools();
            RunLog.AppendFly($"stage: transition done toStack={toStack.Count} toStage={toStage.Count} " +
                             $"enter={entering.Count} shift={shifting.Count} splitEntry={splitEntry} cost={_clock.ElapsedMilliseconds - _switchAt}ms " +
                             $"capture={tCapture} park={tPark} settle={tSettle} paint={tPaint} " +
                             $"tail={_clock.ElapsedMilliseconds - _switchAt - tMark} " +
                             $"poll={paintStats.PollMs} refresh={paintStats.CaptureMs + paintStats.UploadMs}" +
                             $"(cap={paintStats.CaptureMs} up={paintStats.UploadMs}) " +
                             $"above1={tAbove1} fade={tFade} frames={layer.FrameSeq - frame0}");
            _onChanged?.Invoke();
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("stage: transition failed " + ex);
            if (epoch == _epoch) ForceRecover(); else _mode = Mode.Off;
        }
        finally
        {
            if (epoch != _epoch)
            {
                if (_mode == Mode.Switching) _mode = Mode.Off;
            }
            else if (_mode == Mode.Switching) ForceRecover();
        }
    }

    private async Task WaitSettledAsync(int maxMs)
    {
        var layer = _layer;
        if (layer == null) return;
        await Task.Delay(24);
        if (!layer.IsAnimating) return;
        var tcs = new TaskCompletionSource();
        Action? h = null;
        h = () => { layer.Settled -= h; tcs.TrySetResult(); };
        layer.Settled += h;
        try { await Task.WhenAny(tcs.Task, Task.Delay(maxMs)); }
        finally { layer.Settled -= h; }
    }

    /// <summary>
    /// 等过渡层里的代理全部落定（轮询渲染层状态，最多 maxMs）。
    /// 以前用 WaitSettledAsync 等"全场收敛"：卡片列重排变慢之后，那会白白多等 100ms+，
    /// 期间真窗口一直被代理盖着不动。
    /// </summary>
    private static async Task WaitAboveIdleAsync(StageLayer layer, int maxMs, bool loose = false)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < maxMs)
        {
            if (layer.AboveSettled(loose)) return;
            await Task.Delay(8);
        }
        // Recheck after a late dispatcher tick. A submitted frame can settle during the final delay.
        if (layer.AboveSettled(loose)) return;
        if (!loose && layer.AboveSettled(true)) return;
        RunLog.AppendFly($"stage: finish transition with steady scene after {sw.ElapsedMilliseconds}ms loose={loose}");
    }

    /// <summary>等入场代理（卡片列→舞台）到位：渲染线程在最后一张 NeedEnter 代理收敛时回调一次。</summary>
    private async Task WaitEnterDoneAsync(StageLayer layer, int maxMs)
    {
        var tcs = new TaskCompletionSource();
        Action? h = null;
        h = () => { layer.EnterDone -= h; tcs.TrySetResult(); };
        layer.EnterDone += h;
        try
        {
            // 先挂事件再查标记：查到 false 说明到位事件已经在挂上之前发过了，直接过
            if (!layer.HasPendingEnter) return;
            await Task.WhenAny(tcs.Task, Task.Delay(maxMs));
        }
        finally { layer.EnterDone -= h; }
    }

    /// <summary>这批真窗口"画好了没"的耗时明细（切换收尾日志用）。</summary>
    private struct PaintStats
    {
        public bool Painted;
        public long PollMs;        // 小图轮询判定（192px）
        public long CaptureMs;     // 淡出前那次高清抓图
        public long UploadMs;      // 高清纹理上传
        public int Count;
    }

    /// <summary>
    /// 等这批真窗口画好内容，并在代理淡出前把代理纹理换成"此刻的真窗口"（12-07）。
    ///
    /// 12-07 第一版把"判定画好"和"抓高清图"合成一步（判定直接抓舞台宽度的图），
    /// 实测 5 次切换全部 `paint-wait timeout`：2560px 的图抓一次 + 抽样判定就要 100ms 以上，
    /// 150ms 预算里做不完两次 —— 重抓一次都没成功。改回小图判定（192px），大图只在临淡出前抓一次。
    /// </summary>
    private async Task<PaintStats> WaitPaintedAsync(List<(Win W, WRect To)> targets, int maxMs, int hardMs)
    {
        var stats = new PaintStats();
        if (targets.Count == 0) return stats;
        var layer = _layer;
        if (layer == null) return stats;
        var sw = Stopwatch.StartNew();
        // 整个轮询都在后台线程：以前"没等到"之后的补等写在 UI 线程上，Thread.Sleep 会把 Dock 卡住几百毫秒
        // （12-06 记过同类教训）。LastDwmFailStage 是 [ThreadStatic]，必须紧跟 CaptureViaDwm 在同一线程读。
        var painted = await Task.Run(() =>
        {
            var budget = maxMs;
            while (true)
            {
                var all = true;
                var failStage = 0;
                foreach (var (w, _) in targets)
                {
                    if (Native.IsIconic(w.Hwnd)) { all = false; break; }
                    var s = RunningApps.CaptureViaDwm(w.Hwnd, 192);
                    if (s == null || RunningApps.IsUnusableShot(s))
                    {
                        all = false;
                        // 1 = 缩略图根本挂不上（如更高权限窗口），再试也没用；2 = 这一帧还没画完，值得继续等
                        failStage = Math.Max(failStage, RunningApps.LastDwmFailStage);
                        break;
                    }
                }
                if (all) return true;
                if (failStage == 1) return false;       // 挂不上的等再久也黑，别白等
                if (sw.ElapsedMilliseconds >= budget)
                {
                    // 第一段预算耗尽：不是放弃 —— 代理原地盖着加时轮询，直到真窗口真的画出内容
                    // （慢重绘应用第一帧要 284ms+；旧版到这里就直接进入 90ms 淡出，
                    // "代理淡掉、下面还是黑窗"就是切换黑闪的主体，12-07 实测 10:34:48 一次）。
                    if (budget == maxMs) { budget = maxMs + PaintRepollMs; }
                    else return false;                   // 加时也用完：真没画出来，交给调用方兜底
                }
                Thread.Sleep(30);
            }
        });
        if (!painted)
        {
            RunLog.AppendFly($"stage: paint-wait give up after {sw.ElapsedMilliseconds}ms, holding proxy");
            // 加时用完还是黑窗：窗口多半挂了，不能永远盖着 —— 硬顶一小段后照旧淡出
            await Task.Delay(Math.Min(260, hardMs));
        }
        stats.PollMs = sw.ElapsedMilliseconds;
        stats.Painted = painted;
        // 临淡出前：按舞台宽度抓一张当前画面顶替代理纹理（抓到有内容才换）
        var (capMs, upMs, count) = await RefreshProxyAsync(targets, painted ? "painted" : "after-hold");
        stats.CaptureMs = capMs;
        stats.UploadMs = upMs;
        stats.Count = count;
        return stats;
    }

    /// <summary>
    /// 按舞台宽度抓这批窗口的当前画面，顶替代理原来那张入列快照。
    /// 代理淡出时显示的已经是真窗口当前的内容和分辨率，"缩略图换真窗口"那一下
    /// 就只剩极短的清晰度变化，不再是两张不同的画面在交叠。
    /// 抓不到有内容的图（窗口还没重绘完 / 已最小化）就保持旧纹理。
    /// </summary>
    private async Task<(long CaptureMs, long UploadMs, int Count)> RefreshProxyAsync(
        List<(Win W, WRect To)> targets, string when)
    {
        var layer = _layer;
        if (layer == null) return (0, 0, 0);
        // 显存预算：超了就不按舞台宽度抓（退回 960），代理会略糊一点但显存不涨
        var hi = layer.TextureBytes < ProxyBudgetBytes;
        var sw = Stopwatch.StartNew();
        List<(Win W, BitmapSource Shot)>? shots = null;
        long capMs = 0, upMs = 0;
        try
        {
            shots = await Task.Run(() =>
            {
                var list = new List<(Win W, BitmapSource Shot)>();
                foreach (var (w, to) in targets)
                {
                    try
                    {
                        if (Native.IsIconic(w.Hwnd)) continue;
                        // 抓图宽度 = 这扇窗口在舞台上的显示宽度：代理放大到舞台尺寸时就是 1:1。
                        // 12-09：上限从 2560 收到 ProxyCaptureMaxWidth —— 这笔开销整个压在淡出前的关键路径上。
                        var s = RunningApps.CaptureViaDwm(w.Hwnd,
                            hi ? (int)Math.Clamp(to.Width, 960, ProxyCaptureMaxWidth) : 960);
                        if (s == null || RunningApps.IsUnusableShot(s)) continue;
                        list.Add((w, s));
                    }
                    catch { /* 单扇抓不到不影响其它 */ }
                }
                return list;
            });
            capMs = sw.ElapsedMilliseconds;
            if (shots.Count > 0)
            {
                var swUp = Stopwatch.StartNew();
                await Task.Run(() =>
                {
                    foreach (var (w, shot) in shots)
                    {
                        try { if (w.TexKey != 0) layer.UploadTexture(w.TexKey, shot); }
                        catch { /* 单张上传失败：代理还是旧纹理 */ }
                    }
                });
                upMs = swUp.ElapsedMilliseconds;
            }
        }
        catch { shots = null; }
        var total = sw.ElapsedMilliseconds;
        RunLog.AppendFly(shots is { Count: > 0 }
            ? $"stage: proxy refreshed to live window x{shots.Count} ({when}) hi={hi} in {total}ms (cap={capMs} up={upMs})"
            : $"stage: proxy refresh skipped ({when}) hi={hi} in {total}ms (cap={capMs})");
        return (capMs, upMs, shots?.Count ?? 0);
    }

    /// <summary>交接卡死的兜底：按标记把窗口状态摆正，图层恢复成静态。</summary>
    private void ForceRecover()
    {
        CloseSplitTools();
        _split = null;
        RunLog.AppendFly("stage: force recover");
        EndCover();
        if (!_enabled)
        {
            _mode = Mode.Off;
            RestoreAllInstantly(keepTextures: false);
            return;
        }
        try
        {
            foreach (var w in _wins.Values.ToList())
            {
                if (w.InStack && !w.Parked && !Native.IsIconic(w.Hwnd) && w.TexKey != 0) Park(w);
                else if (!w.InStack && (w.Parked || Native.IsIconic(w.Hwnd))) RestoreWindowTo(w, w.RectPx);
                EnableTransitions(w.Hwnd);
            }
            if (_layer != null)
            {
                _layer.UpdateScene(BuildScene(ComputeSlots()));
                _layer.Show(true, false);
            }
        }
        catch (Exception ex) { RunLog.AppendFly("stage: recover failed " + ex.Message); }
        _mode = Mode.Idle;
    }

    // ---------------- 场景构建 ----------------

    /// <summary>
    /// 计算列里的槽位。
    ///
    /// 普通组：一扇窗口一块（老行为，只在列里的窗口才有卡）。
    /// 应用组（12-13 用户定的模型，12-14 补齐组卡入口）：
    ///  · 成员窗口在列里**各有自己的一张卡** —— 无论真窗口此刻在舞台上还是在列里
    ///    （并排时列里显示那两个应用的单独缩略图，点它只切回那个应用）；
    ///  · 组卡片（整组入口）**只要定义里还有 ≥2 个成员、组里还有窗口在跑，就一直画在列里**：
    ///    点它整组一起上舞台。12-14 之前它是"整组都不在舞台上才出现"，于是点了其中一个成员卡
    ///    之后整组入口就没了 —— 想再让整组并排回舞台没有任何入口（点成员卡只会把它换下去），
    ///    用户报的就是这个。重复感靠组卡自己的外观（成员错开叠放 + 图标条）区分，不靠隐藏。
    ///  · 定义里只剩一个成员时不画组卡：那张卡和成员自己的卡长得一样。
    /// </summary>
    private SlotMap ComputeSlots()
    {
        var result = new SlotMap();
        var groups = _groups.Where(g => g.IsSet
            ? g.Wins.Any(w => w.TexKey != 0)
            : g.Wins.Any(w => w.HasCard && w.TexKey != 0)).ToList();
        if (groups.Count == 0) return result;

        var cardGap = _layout.CardGap;
        var groupGap = _layout.GroupGap;
        var blocks = new List<(double Height, double GapBefore)>();
        var owners = new List<(Group G, Win? W)>();
        var firstBlock = true;

        double CardHeightOf(Win w)
        {
            var aspect = w.SizePx.Width > 1 ? w.SizePx.Height / w.SizePx.Width : 0.62;
            aspect = Math.Clamp(aspect, 0.35, 2.2);
            return _layout.CardWidth * aspect;
        }

        for (var gi = 0; gi < groups.Count; gi++)
        {
            var g = groups[gi];
            var firstInGroup = true;

            void Push(double height, Win? w)
            {
                var before = firstBlock ? 0 : (firstInGroup ? groupGap : cardGap);
                firstBlock = false;
                firstInGroup = false;
                blocks.Add((height, before));
                owners.Add((g, w));
            }

            if (g.IsSet)
            {
                // 组卡常驻（12-14 晚）：只要这个组还有在跑的窗口就画整组入口，
                // 不管成员此刻在舞台上、在列里、被切到屏幕外还是被最小化。
                if (HasSetCard(g))
                    Push(_layout.SetCardHeight, null);
                foreach (var w in g.Wins.Where(x => x.TexKey != 0))
                {
                    // 但「单独打开某个成员」时，它在舞台上就不在列里再挂一张自己的卡
                    // （用户实测：点单个微信打开，微信缩略图还在列里 —— 重复）。
                    // 只作用于此刻真在舞台上的那扇：最小化 / 被切走后它照常回列，
                    // 并排（整组上台 / 新建组 / Shift+点加一栏）不看这个标记，两张卡都在。
                    if (w.InLayout && _soloMembers.Contains(w.ExePath)) continue;
                    Push(CardHeightOf(w), w);
                }
                continue;
            }
            foreach (var w in g.Wins.Where(x => x.HasCard && x.TexKey != 0)) Push(CardHeightOf(w), w);
        }

        var rects = _layout.PlaceBlocks(blocks);
        for (var k = 0; k < rects.Count && k < owners.Count; k++)
        {
            var (g, w) = owners[k];
            if (w == null) result.Cards[g] = rects[k];
            else result.Tiles[w] = rects[k];
        }
        return result;
    }

    /// <summary>
    /// appearing = 这次才在列里冒出来、又没有代理替它演的卡：从透明淡入，不"啪"一下出现。
    /// 只对渲染层里还没出现过的那张卡生效（已经在屏上的卡每次提交都带同样的参数，不受影响）。
    /// </summary>
    private StageScene BuildScene(SlotMap? slots, IEnumerable<Win>? skipBack = null,
        double omega = 0, double moveDelayMs = 0, double staggerMs = 0,
        List<Win>? appearing = null)
    {
        // macOS 的台前调度不盖桌面：背景层只画左侧卡片列，桌面照常透出来。
        var scene = new StageScene { BackdropTexKey = 0 };
        slots ??= ComputeSlots();
        var skip = skipBack != null ? new HashSet<Win>(skipBack) : null;
        var z = 0;
        var n = 0;

        // 按 _groups 顺序走（不是按字典插入顺序），列里的上下顺序才稳定
        foreach (var g in _groups)
        {
            // 组卡排在成员卡前面（整组入口在上、成员在下），并且常驻（12-14）：不管成员此刻在
            // 舞台上还是在列里都画 —— 它就是这个组唯一的"整组入口"。贴纸不跟 skip 走：
            // 成员卡正在飞进飞出时，组卡上那几张快照要保持原样，不能跟着闪一下。
            if (g.IsSet && slots.Cards.TryGetValue(g, out var card))
                scene.Back.Add(MakeSetCard(g, card, omega, moveDelayMs, ref z, ref n, staggerMs));

            foreach (var w in g.Wins)
            {
                if (!slots.Tiles.TryGetValue(w, out var r)) continue;
                if (skip != null && skip.Contains(w)) continue;
                var hovered = ReferenceEquals(_hoverWin, w) && _mode == Mode.Idle && !_busy;
                var fadeIn = appearing != null && appearing.Contains(w);
                var q = new StageQuad
                {
                    Id = w.StackQuadId,
                    TexKey = w.TexKey,
                    X = r.Left, Y = r.Top, W = r.Width, H = r.Height,
                    Alpha = 1, FromAlpha = fadeIn ? 0 : 1,
                    AlphaMs = fadeIn ? SetCardRiseMs : 0,
                    RadiusPx = 10 * _layout.Dpi,
                    RadiusEndPx = -1,             // 静态卡始终是侧身卡片圆角，不收敛
                    ShadowPx = 20 * _layout.Dpi,
                    ShadowAlpha = 0.34,
                    Z = hovered ? 10000 : z++,
                    Tilt = 1,                    // 缩略图卡片带 macOS 那种"侧身"透视
                    HitTest = true,
                    Omega = omega,
                    // 整列重排要"晚一拍、按顺序"落位：数组顺序就是列里的上下顺序，
                    // 从上往下一张接一张滑，读成"整列让开"，不是"所有窗口同时抽一下"。
                    MoveDelayMs = moveDelayMs + (staggerMs > 0 ? Math.Min(n++, 6) * staggerMs : 0),
                    IconTexKey = IconTexFor(w.ExePath),
                    IconRatio = StageLayout.BadgeRatio,
                    IconRadiusRatio = StageLayout.BadgeRadiusRatio,
                    // 右上角 ✕：只有卡片列里的静态卡有（飞行代理和舞台上的真窗口都没有）
                    CloseTexKey = _closeTex,
                    CloseHotTexKey = _closeHotTex,
                    // 用卡片宽度的比例表示，这样卡片随列宽缩小时 ✕ 跟着按比例小，
                    // 但整体大小按 DIP 定（19 DIP 直径 ≈ macOS 那个关闭钮的手感）。
                    CloseRatio = _layout.CardWidth > 1 ? CloseBadgeDip * _layout.Dpi / _layout.CardWidth : 0.17,
                };
                scene.Back.Add(q);
            }
        }
        return scene;
    }

    /// <summary>
    /// 应用组卡片（方案 A · 错开叠放）：成员窗口像一叠卡错开叠起来，最上层是活动成员，
    /// 后两层露边并压暗；右下角一排成员图标（没在运行的那个半透明）。
    /// 不用整块深色底板（那样像"黑板贴纸"）；只留一层很淡的底托，让错开处的缝隙不显得空。
    /// 右上角 ✕ = 解散整个组合（只删组定义，成员窗口不关），和右键菜单「解散应用组」同一条路。
    /// </summary>
    private StageQuad MakeSetCard(Group g, WRect r,
        double omega, double moveDelayMs, ref int z, ref int n, double staggerMs)
    {
        var hovered = ReferenceEquals(_hoverGroup, g) && _mode == Mode.Idle && !_busy;
        return new StageQuad
        {
            Id = g.CardQuadId,
            TexKey = _setCardTex,
            X = r.Left, Y = r.Top, W = r.Width, H = r.Height,
            Alpha = 1, FromAlpha = 1, AlphaMs = 0,
            RadiusPx = 12 * _layout.Dpi,
            RadiusEndPx = -1,
            ShadowPx = 20 * _layout.Dpi,
            ShadowAlpha = 0.34,
            Z = hovered ? 10000 : z++,
            Tilt = 1,
            HitTest = true,
            Omega = omega,
            MoveDelayMs = moveDelayMs + (staggerMs > 0 ? Math.Min(n++, 6) * staggerMs : 0),
            IconTexKey = 0,
            // 右上角 ✕：悬停显隐 / 命中 / 点击全走 StageLayer 的通用逻辑（同普通窗口卡）
            CloseTexKey = _closeTex,
            CloseHotTexKey = _closeHotTex,
            CloseRatio = _layout.CardWidth > 1 ? CloseBadgeDip * _layout.Dpi / _layout.CardWidth : 0.17,
            Decals = BuildSetDecals(g, r),
        };
    }

    /// <summary>
    /// 组卡片上的子图：成员窗口的叠放层（后层先画、压暗一点）+ 右下角成员图标条。
    /// 坐标全部归一化到卡片矩形，卡片悬停放大 / 整列重排时由渲染层跟着缩放。
    /// </summary>
    private StageDecal[] BuildSetDecals(Group g, WRect card)
    {
        var list = new List<StageDecal>();
        if (card.Width < 8 || card.Height < 8) return list.ToArray();
        var w0 = Math.Max(1.0, card.Width);
        var h0 = Math.Max(1.0, card.Height);
        double U(double x) => (x - card.Left) / w0;
        double V(double y) => (y - card.Top) / h0;

        // 叠放：舞台上的成员排最前（那是用户正在看的），其余跟在后面，最多 3 层
        var layers = g.Wins
            .Where(w => w.TexKey != 0)
            .OrderByDescending(w => !w.InStack)
            .ToList();
        var boxes = _layout.SetStackRects(card, layers.Select(w => w.SizePx).ToList());
        // 反着加：渲染层按数组顺序绘制，后面的盖前面 —— 后层先画，前层（活动成员）压在最上面
        for (var i = boxes.Count - 1; i >= 0 && i < layers.Count; i--)
        {
            var t = boxes[i];
            var alpha = i == 0 ? 1.0 : (i == 1 ? 0.88 : 0.74);
            list.Add(new StageDecal
            {
                TexKey = layers[i].TexKey,
                U0 = U(t.Left), V0 = V(t.Top), U1 = U(t.Right), V1 = V(t.Bottom),
                Alpha = alpha, TexAlpha = false, RadiusRatio = 0.055,
            });
        }

        // 右下角一排成员图标：没在运行的那个半透明，一眼看出"组里有谁、谁还没起来"
        var exes = g.MemberExes();
        var icons = _layout.SetIconRects(exes.Count);
        for (var i = 0; i < exes.Count && i < icons.Count; i++)
        {
            var key = IconTexFor(exes[i]);
            if (key == 0) continue;
            var running = g.Wins.Any(w => SameExe(w.ExePath, exes[i]));
            var ir = icons[i];
            list.Add(new StageDecal
            {
                TexKey = key,
                U0 = ir.Left, V0 = ir.Top, U1 = ir.Right, V1 = ir.Bottom,
                Alpha = running ? 1.0 : 0.42,
                TexAlpha = true,
                RadiusRatio = StageLayout.BadgeRadiusRatio,
            });
        }
        return list.ToArray();
    }

    /// <summary>过渡层里的一张代理：从 from 滑到 to。tilt = 到位后的透视角（进卡片列 1，上舞台 0）。
    /// fromTilt = 出发时的透视角（舞台上的窗口是 0，卡片列里的是 1）—— 代理在飞行途中慢慢
    /// "转过身子"，到位时角度和静态卡一致，落地不会"啪"一下变斜。
    /// omega = 这一张的弹簧速度（入场代理用更快的弹簧，把"点不了真窗口"的死区压到最短）。
    /// 飞行中的代理不带应用角标（IconTexKey=0）：角标只在停稳的静态卡上出现。
    /// 12-06 用户反馈"切换动画带上图标，动画一完图标突然消失会闪一下"——代理撤掉时角标跟着消失就是那个闪。</summary>
    private StageQuad MakeQuad(Win w, int id, WRect from, WRect to, double delayMs,
        double alpha, bool hitTest, bool above, double tilt = 0, double fromTilt = 0, double omega = 0,
        bool needEnter = false, double alphaMs = 0, double fromExpand = 1)
    {
        return new StageQuad
        {
            Id = id,
            TexKey = w.TexKey,
            NeedEnter = needEnter,
            X = to.Left, Y = to.Top, W = to.Width, H = to.Height,
            HasFrom = true,
            FromX = from.Left, FromY = from.Top, FromW = from.Width, FromH = from.Height,
            Alpha = alpha, FromAlpha = 1,
            AlphaMs = alphaMs,
            DelayMs = delayMs,
            Tilt = tilt,
            HasFromTilt = true,
            FromTilt = fromTilt,
            FromExpand = fromExpand,
            Omega = omega,
            RadiusPx = 10 * _layout.Dpi,
            // 到位正对屏幕（tilt 0）时圆角收敛成真窗口自己的圆角；进卡片列（tilt 1）保持 10dip
            RadiusEndPx = tilt == 0 ? _stageRadiusPx : -1,
            ShadowPx = 20 * _layout.Dpi,
            ShadowAlpha = 0.34,
            Z = 0,
            HitTest = hitTest,
            IconTexKey = 0,
        };
    }

    /// <summary>
    /// 静止场景：卡片列"落位"的参数每次都一样（慢一档 + 晚一拍 + 逐张错开）。
    /// 切换/最小化的收尾提交都走它，免得后一次提交用默认弹簧把前一次排队好的重排顶掉。
    /// </summary>
    private StageScene SteadyScene() => BuildScene(ComputeSlots(), omega: StripReflowOmega,
        moveDelayMs: StripReflowDelayMs, staggerMs: StripReflowStaggerMs);

    private void PushScene(StageScene? scene)
    {
        if (_layer == null) return;
        _layer.UpdateScene(scene ?? BuildScene(null));   // 盖子由渲染层钉住（SetPinnedAbove），这里不用管
    }

    // ---------------- 窗口操作 ----------------

    /// <summary>
    /// 把窗口挪到屏幕外面（不是最小化）。
    /// macOS 台前调度就是这么做的：窗口还"活着"，只是不在视野里 ——
    /// 切回来时不用还原，也就不会有系统的还原动画和"还原后内容错乱"那 1 秒。
    /// </summary>
    // Never launch a second move while an unresponsive window is still processing the first.
    private async Task HandleParkAsync(Win w, int epoch)
    {
        Native.GetWindowThreadProcessId(w.Hwnd, out var pid);
        bool Current() => epoch == _epoch && _enabled && !_suspended &&
            _wins.TryGetValue(w.Hwnd, out var current) && current == w &&
            Native.GetWindowThreadProcessId(w.Hwnd, out var owner) != 0 && owner == pid;
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (!Current() || w.Parked || (attempt > 0 && !w.InStack)) return;
                var stack = w.InStack;
                await Task.Run(() =>
                {
                    if (Native.SendMessageTimeoutW(w.Hwnd, 0, IntPtr.Zero, IntPtr.Zero,
                        Native.SMTO_ABORTIFHUNG, 80, out _) == IntPtr.Zero) return;
                    if (epoch == _epoch && stack == w.InStack && _enabled && !_suspended &&
                        Native.GetWindowThreadProcessId(w.Hwnd, out var owner) != 0 && owner == pid)
                        Park(w);
                });
                if (!Current() || w.Parked || !w.InStack || Native.IsIconic(w.Hwnd)) return;
                if (attempt == 0) await Task.Delay(ParkRetryDelayMs);
            }
            if (Current() && w.InStack && !w.Parked)
                RunLog.AppendFly($"stage: slow window left visible hwnd={w.Hwnd}");
        }
        catch (Exception ex) { RunLog.AppendFly($"stage: park cancelled {ex.GetType().Name}"); }
    }

    private void Park(Win w)
    {
        if (Interlocked.CompareExchange(ref w.Parking,1,0) != 0) return;
        try { ParkCore(w); }
        finally { Volatile.Write(ref w.Parking,0); }
    }

    private void ParkCore(Win w)
    {
        if (Native.IsIconic(w.Hwnd)) return;
        // 已经隐藏的窗口不用搬：它本来就不在屏幕上，搬走只会在它重新显示时把它留在屏外。
        // 12-11 实测：安装包（NSIS）在解压和 UAC 前后会把自己的窗口藏起来，被我们搬到 x=3900 之后
        // 再显示就没人看得见 —— 用户侧表现是"界面根本看不到，点卡片也回不来"。
        if (!Native.IsWindowVisible(w.Hwnd)) return;
        // 过渡提示小窗（NSIS 提权前后那个 257x74 的半透明 layered 对话框）也不搬：
        // 12-11c 只挡住了"已隐藏"的窗口，这类小窗当时是可见的，照样被停到了 x=3900。
        // 它不是应用主界面，搬走没有任何视觉收益，却正好在提权流程中间。
        if (IsTransientPopup(w.Hwnd))
        {
            if (_parkFailLogged.TryAdd(w.Hwnd, 0))
                RunLog.AppendFly($"stage: skip transient popup hwnd={w.Hwnd} exe={System.IO.Path.GetFileName(w.ExePath)}（过渡提示小窗不搬）");
            return;
        }
        // 置顶/不可激活的浮层（听写 HUD、录屏浮条、屏显）一律不搬。
        // 它们是"贴着屏幕给用户看"的，搬走等于让它凭空消失；而且它们本来就不该进卡片列，
        // 走到这里说明前面的浮层过滤漏了（新软件、判据没覆盖到），这里兜住最后一关 ——
        // 宁可让它在屏幕上多待一会儿，也不要挪到屏幕外让用户找不回来。
        if (IsPinnedOverlay(w.Hwnd))
        {
            if (_parkFailLogged.TryAdd(w.Hwnd, 0))
                RunLog.AppendFly($"stage: skip pinned overlay hwnd={w.Hwnd} exe={System.IO.Path.GetFileName(w.ExePath)}（置顶/不可激活浮层不搬）");
            return;
        }
        var v = _layout.Virtual;
        if (Native.IsZoomed(w.Hwnd))
        {
            DisableTransitions(w.Hwnd);
            Native.ShowWindow(w.Hwnd, Native.SW_RESTORE);
        }
        // 只挪位置，尺寸一个字都不碰（SWP_NOSIZE）：SizePx 来自 VisibleRectPx 的可见边界，
        // 与 GetWindowRect 差一圈边框/阴影，带着尺寸搬会让窗口每次台前调度开合都缩一点
        // （2026-12-11 用户反馈：有些窗口经常被缩成很小）。
        Native.SetWindowPos(w.Hwnd, IntPtr.Zero,
            (int)(v.Right + 60), (int)w.RectPx.Top,
            0, 0,
            0x0001 | 0x0004 | 0x0010);   // SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE
        // 回读确认真挪走了：提权窗口会被 UIPI 静默丢弃，某些自绘/全屏窗口也不接受移动。
        // 以前不看结果就标 Parked=true —— 之后交接以为它已经在屏幕外，实际用户屏幕上它还杵在原地，
        // 表现就是"窗口不该在的时候还在 / 该出现的时候什么都没有"。
        var after = RunningApps.WindowRectPx(w.Hwnd);
        if (after == null || Math.Abs(after.Value.Left - (v.Right + 60)) > 8)
        {
            if (_parkFailLogged.TryAdd(w.Hwnd, 0))
                RunLog.AppendFly($"stage: park failed hwnd={w.Hwnd} exe={System.IO.Path.GetFileName(w.ExePath)} " +
                                 $"elevated={Native.IsWindowHigherIntegrity(w.Hwnd)}（窗口没挪走，按未停靠处理）");
            return;
        }
        w.Parked = true;
        w.MovedByUs = true;
    }

    private void RestoreWindowTo(Win w, WRect r)
    {
        var wait = Stopwatch.StartNew();
        while (Volatile.Read(ref w.Parking) != 0 && wait.ElapsedMilliseconds < 150) Thread.Sleep(4);
        DisableTransitions(w.Hwnd);      // 还原时别让系统播自己的动画（代理已经演完了）
        if (Native.IsZoomed(w.Hwnd)) Native.ShowWindow(w.Hwnd, Native.SW_RESTORE);
        if (Native.IsIconic(w.Hwnd))
        {
            Native.ShowWindow(w.Hwnd, Native.SW_RESTORE);
            if (Native.IsIconic(w.Hwnd)) Native.RestoreWindow(w.Hwnd);
        }
        var to = WindowRectFor(w.Hwnd, r);
        Native.SetWindowPos(w.Hwnd, IntPtr.Zero,
            to.X, to.Y, to.W, to.H,
            0x0004 | 0x0010);           // SWP_NOZORDER | SWP_NOACTIVATE
        w.RectPx = r;
        w.MovedByUs = true;
        w.Parked = false;
    }

    /// <summary>
    /// 把这批真窗口一次性摆到位（后台并行）。ShowWindow / SetWindowPos 碰到无响应的窗口会卡到
    /// 系统超时 —— 12-09 fly.log 08:46:01 实测 paint=763ms，在 UI 线程上做就是整个 Dock 跟着卡住。
    /// </summary>
    private Task RestoreWindowsAsync(List<(Win W, WRect To)> list, bool splitEntry = false)
    {
        if (list.Count == 0) return Task.CompletedTask;
        return Task.Run(() => Parallel.ForEach(list, new ParallelOptions { MaxDegreeOfParallelism = 4 }, it =>
        {
            try
            {
                if (splitEntry && (Native.IsIconic(it.W.Hwnd) || Native.IsZoomed(it.W.Hwnd)))
                    RestoreIntoTile(it.W.Hwnd, it.To);
                RestoreWindowTo(it.W, it.To);
            }
            catch { /* 单个窗口摆位失败不影响其它 */ }
        }));
    }

    /// <summary>
    /// 这扇窗口"肉眼可见的矩形"比它的窗口矩形往里收了多少（左/上/右/下，物理像素）。
    ///
    /// Win10/11 的窗口矩形比肉眼可见的那圈多出左/右/下各约 8px 的缩放热区（完全透明）。
    /// 以前直接按可见矩形摆：真窗口的可见部分比代理小一圈、还往里偏几个像素 ——
    /// 代理一淡出就"缩一下/挪一下"，正是"缩略图换真窗口那一下看得出来"。
    /// 量不出来（停车矩形/异常值）就当 0。
    /// </summary>
    private static (double L, double T, double R, double B) MeasureFrame(IntPtr hwnd)
    {
        double l = 0, t = 0, r = 0, b = 0;
        try
        {
            var wr = RunningApps.WindowRectPx(hwnd);
            var vis = RunningApps.VisibleRectPx(hwnd);
            if (wr != null && vis != null && vis.Value.Width > 8 && vis.Value.Height > 8)
            {
                l = vis.Value.Left - wr.Value.Left;
                t = vis.Value.Top - wr.Value.Top;
                r = wr.Value.Right - vis.Value.Right;
                b = wr.Value.Bottom - vis.Value.Bottom;
                const double maxPad = 128;   // 比这还大就不是缩放热区了（窗口在停车/异常状态）
                if (l < 0 || t < 0 || r < 0 || b < 0 || l > maxPad || t > maxPad || r > maxPad || b > maxPad)
                    l = t = r = b = 0;
            }
        }
        catch { l = t = r = b = 0; }
        return (l, t, r, b);
    }

    /// <summary>"想让它可见的那块矩形" → SetWindowPos 该传的窗口矩形（按这扇窗口自己的边框换算）。</summary>
    private static (int X, int Y, int W, int H) WindowRectFor(IntPtr hwnd, WRect visible)
    {
        var (l, t, r, b) = MeasureFrame(hwnd);
        return ((int)Math.Round(visible.Left - l), (int)Math.Round(visible.Top - t),
                (int)Math.Round(visible.Width + l + r), (int)Math.Round(visible.Height + t + b));
    }

    /// <summary>
    /// 真窗口自己从 from 滑到 to（逐帧 SetWindowPos，ease-out，12-07）。
    ///
    /// 用在"舞台上让位的窗口"上：它一直在屏幕上、内容是实时的，
    /// 比"盖一张代理滑过去再撤"少一次交接，也不会闪回入列时的旧快照。
    /// 终点由调用方 RestoreWindowTo 精确摆一次并记账；这里只管过程。
    /// </summary>
    private static void SlideWindowTo(Win w, WRect from, WRect to, int durationMs)
    {
        try
        {
            DisableTransitions(w.Hwnd);
            var (l, t, r, b) = MeasureFrame(w.Hwnd);
            var sw = Stopwatch.StartNew();
            while (true)
            {
                var u = sw.Elapsed.TotalMilliseconds / Math.Max(1, durationMs);
                if (u >= 1) break;
                var e = 1 - (1 - u) * (1 - u);   // ease-out：起步快、收尾慢，和代理的临界阻尼弹簧同一走势
                Native.SetWindowPos(w.Hwnd, IntPtr.Zero,
                    (int)Math.Round(from.Left + (to.Left - from.Left) * e - l),
                    (int)Math.Round(from.Top + (to.Top - from.Top) * e - t),
                    (int)Math.Round(from.Width + (to.Width - from.Width) * e + l + r),
                    (int)Math.Round(from.Height + (to.Height - from.Height) * e + t + b),
                    0x0004 | 0x0010);          // SWP_NOZORDER | SWP_NOACTIVATE
                Thread.Sleep(12);
            }
        }
        catch { /* 滑不动就交给调用方的兜底摆位 */ }
    }

    private static void DisableTransitions(IntPtr hwnd)
    {
        var one = 1;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_TRANSITIONS_FORCEDISABLED, ref one, sizeof(int));
    }

    private static void EnableTransitions(IntPtr hwnd)
    {
        var zero = 0;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_TRANSITIONS_FORCEDISABLED, ref zero, sizeof(int));
    }

    // ---------------- 兜底轮询 ----------------

    private void StartTick()
    {
        if (_tick != null) { _tick.Start(); return; }
        _tick = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _tick.Tick += (_, _) => Tick();
        _tick.Start();
    }

    /// <summary>
    /// UAC 提权正在进行：这段时间台前调度一概不搬窗口、不发现、不交接。
    /// <para>
    /// 判据两条，任一成立即让位：
    /// ① 输入桌面已经不是用户桌面（安全桌面正在显示 UAC 提示 / 锁屏）—— 这条最准，
    ///    安全桌面是独立桌面，普通进程只能靠 OpenInputDesktop 判断；
    /// ② consent.exe 在跑（提权请求已发出）—— 覆盖"提示还没上屏"的那几百毫秒。
    /// ② 有上限 <see cref="ElevationHoldMs"/>：实测 consent 会挂几个小时不退，不能一直让位。
    /// </para>
    /// </summary>
    private bool ElevationHold(long now)
    {
        // 安全桌面正在占用：无条件让位，也不计时（它一消失就恢复）
        if (!Native.IsUserInputDesktop())
        {
            if (_elevationHoldUntil == 0)
                RunLog.AppendFly("stage: UAC 安全桌面已占用 -> 台前调度让位（不搬窗口）");
            _elevationSeenAt = now;
            _elevationHoldUntil = long.MaxValue;
            return true;
        }
        if (_elevationHoldUntil == long.MaxValue)
        {
            _elevationHoldUntil = 0;
            _elevationHoldLogged = false;
            RunLog.AppendFly("stage: 离开 UAC 安全桌面 -> 台前调度恢复");
        }

        // ---- ② consent.exe：只认"没见过的那个 pid" ----
        //
        // 不能写"只要 consent.exe 在跑就让位"：实测它会挂几个小时不退（12:59、14:38 各留一个），
        // 那样到期后会重新计时，台前调度就永久瘫痪了。所以记下已经让位过的 pid，
        // 只有出现新 pid（= 新的提权请求）才起一段新的让位窗口。
        var pids = Native.ConsentProcessIds();
        var fresh = pids.FirstOrDefault(p => !_elevationSeenPids.Contains(p));
        if (fresh != 0 && _elevationSeenPids.Add(fresh))
        {
            _elevationSeenAt = now;
            _elevationHoldUntil = now + ElevationHoldMs;
            _elevationHoldLogged = false;
        }
        // 僵尸都退了就清账，下次提权能正常识别（pid 会被复用，不能一直记着）
        if (pids.Length == 0 && _elevationSeenPids.Count > 0) _elevationSeenPids.Clear();

        if (now < _elevationHoldUntil)
        {
            if (!_elevationHoldLogged)
            {
                _elevationHoldLogged = true;
                RunLog.AppendFly($"stage: 提权请求 consent pid={fresh} -> 让位 {ElevationHoldMs}ms，不搬任何窗口" +
                                 $"（其它 consent: [{string.Join(",", pids)}]）");
            }
            return true;
        }

        if (_elevationHoldUntil != 0)
        {
            _elevationHoldUntil = 0;
            _elevationHoldLogged = false;
            RunLog.AppendFly($"stage: 让位结束（{now - _elevationSeenAt}ms）-> 台前调度恢复");
        }
        return false;
    }

    /// <summary>巡检：舞台上单独（未 tile）摆着的窗口被用户手动挪了位置，就把新位置记进 SoloPx 并落盘。
    /// 以前只在切换/最小化那一瞬间抄一次，用户拖完直接关掉窗口（进托盘、被撤跟踪）这笔就丢了，
    /// 重建后又被组里并排的 tile 矩形顶替（12-23）。每 ~1 秒扫一遍；
    /// 与我们自己刚摆到的 RectPx 一致的跳过（那是 KeepInside 钳过的落点，不是用户的新位置）；
    /// 落盘节流：最近一次记账静默 1.5 秒后写。</summary>
    private void ScanSoloRects()
    {
        var now = _clock.ElapsedMilliseconds;
        if (now - _soloScanAt >= 1000)
        {
            _soloScanAt = now;
            foreach (var w in _wins.Values)
            {
                if (!w.InLayout || w.Tiled || w.Parked || w.Floating) continue;
                if (Native.IsIconic(w.Hwnd) || Native.IsZoomed(w.Hwnd)) continue;
                WRect cur;
                try
                {
                    if (RunningApps.VisibleRectPx(w.Hwnd) is not { } vis) continue;
                    cur = vis;
                }
                catch { continue; }
                if (!RunningApps.IsUsableRect(cur) || cur == w.RectPx) continue;
                if (Math.Abs(cur.Left - w.SoloPx.Left) > 2 || Math.Abs(cur.Top - w.SoloPx.Top) > 2 ||
                    Math.Abs(cur.Width - w.SoloPx.Width) > 2 || Math.Abs(cur.Height - w.SoloPx.Height) > 2)
                    RecordSolo(w, cur);
            }
        }
        if (SoloRects.Dirty && now - _soloDirtyAt > 1500) SoloRects.Save();
    }

    private void Tick()
    {
        if (!_enabled || _layer == null) return;
        // z 序重申：别的窗口被插到背景层下面时才需要重锚，平时 2 秒一次就够
        var now = _clock.ElapsedMilliseconds;

        // UAC 提权期间只做最保守的事：不碰任何别人的窗口。
        // 12-11 两次装包都死在"台前调度刚动完安装器窗口、UAC 提示就再也不出现"上。
        // 注意别在这里清 _busy：那是"谁持有谁归还"的，别的异步流程还攥着它。
        // 让位期间只保留看门狗，避免 _busy 烂在手里导致提权结束后台前调度再也起不来。
        if (ElevationHold(now)) { ReapStaleBusy(now); return; }

        if (now - _anchorAt > 2000) { _anchorAt = now; _layer.AnchorBack(); }

        // 缩略图列上有没有别的应用界面压着（窗口挪过来 / 最大化 / 全屏）：
        // 压着就让位，鼠标移到列上再弹回来。枚举窗口放后台线程，别占 UI 线程。
        PushStackCovered();

        // 忙标记自愈：某个早已放弃的流程把 _busy 攥在手里不放（历史上真出过），收回来
        ReapStaleBusy(now);

        if (_mode == Mode.Switching)
        {
            if (now - _switchAt > 4000) ForceRecover();
            return;
        }
        if (_busy || _mode != Mode.Idle) return;
        _ = TickAsync();
    }

    private async Task TickAsync()
    {
        if (_busy || _mode != Mode.Idle || _dragAxis != null) return;
        EnterBusy();
        try
        {
            // 切桌面待办：台前调度正忙时挂起的桌面刷新，空闲这一轮补做（与正常发现同一节奏）
            if (_desktopSwitchQueued)
            {
                _desktopSwitchQueued = false;
                await DesktopSwitchRefreshCore();
                return;   // 本轮已完成完整的"撤旧 + 发现 + 空桌面隐藏"，不再重复普通刷新
            }

            // 清掉已经关掉的窗口；窗口还在但被藏起来的（桌面图标提示气泡被 explorer 收回、
            // 应用自己退到托盘）一并撤卡 —— 屏幕上已经没有它的内容，卡片留着就是一张
            // 点不开的白卡（12-07 实锤：tooltips_class32 被当成应用接管、停到屏幕外后
            // explorer 把它隐藏，卡片却一直留在列里，点进去只有角标啥都没有）。
            // 最小化不算"藏起来"：最小化窗口有还原语义，卡片要保留。
            PruneClosedWins();
            ScanSoloRects();   // 用户手动拖过的单独位置及时记账落盘（12-23）
            var dead = _wins.Values.Where(w => !Native.IsWindow(w.Hwnd)).ToList();
            var hidden = _wins.Values.Where(w => Native.IsWindow(w.Hwnd) &&
                !Native.IsWindowVisible(w.Hwnd) && !Native.IsIconic(w.Hwnd)).ToList();
            foreach (var w in hidden)
            {
                RunLog.AppendFly($"stage: drop hidden window hwnd={w.Hwnd} exe={System.IO.Path.GetFileName(w.ExePath)}");
                // 退出跟踪 = 这扇窗口不归台前调度管了，那就得把它自己停过的位置还回去：
                // 否则窗口重新显示时还待在屏幕外，用户"看不到、点卡片也回不来"
                // （12-11 实测：安装包 UAC 前后停在 x=3900，consent 对话框出现过，安装界面始终不可见）。
                if (!Native.IsIconic(w.Hwnd)) MoveBackOnScreen(w);
            }
            dead.AddRange(hidden);
            if (dead.Count > 0)
            {
                foreach (var w in dead)
                {
                    _wins.Remove(w.Hwnd);
                    _groups.FirstOrDefault(g => g.Id == w.GroupId)?.Wins.Remove(w);
                    if (w.TexKey != 0) _layer?.DropTexture(w.TexKey);
                }
                _groups.RemoveAll(g => g.Wins.Count == 0);
                // 舞台上的窗口关掉了：接下来系统自动顶上来的前台不算切组（见 OnForeground）。
                // 这里再兜一层：顶替可能在 Tick 之后才到、且上一扇前台此时已被移出 _wins，
                // OnForeground 那条认不出"上一扇刚死"，只能靠这段时间窗挡住。
                if (dead.Any(w => !w.InStack))
                {
                    _noAutoSwitchUntil = _clock.ElapsedMilliseconds + NoAutoSwitchAfterCloseMs;
                    RunLog.AppendFly($"stage: stage window closed, auto-switch suppressed {dead.Count(w => !w.InStack)} win(s)");
                }
                PushScene(null);
            }

            var fresh = await DiscoverAsync();
            if (!_enabled || _mode != Mode.Idle) return;
            if (_suspended)
            {
                // 抓图期间进入全屏，不能把尚未停靠的可见窗口误记成侧边卡片。恢复后重新发现。
                DropWins(fresh.Where(w => !w.Parked));
                return;
            }
            if (_pendingGroupId == 0 && fresh.Count > 0)
            {
                await JoinLaunchedMembersAsync(fresh);
                if (!_enabled || _suspended || _mode != Mode.Idle) return;
                AcceptFloatingWindows(fresh);
            }
            // 并排时舞台上少了一栏（那组/那个成员的窗口关掉/最小化）：剩下的铺满。
            // 栏 = 普通组一栏、应用组每个成员一栏（应用组自己并排时是一个组占几栏，少一个成员也要铺满）。
            // 仅在栏数比上一轮减少（且仍有窗口在舞台上）时重排，避免 0→1 / 1→2 误触发，且切换中不更新计数。
            var stageGroups = StageColumnCount();
            if (_split is { Focus: { } focus } zoom && !OnStage(focus) && _pendingGroupId == 0 && fresh.Count == 0)
            {
                // 放大查看时关闭或最小化这扇窗口，自动回到仍打开的成员。
                var remaining = zoom.All.Where(w => Tracked(w) && !Native.IsIconic(w.Hwnd)).ToList();
                _split = null;
                CloseSplitTools();
                if (remaining.Count > 0)
                {
                    var cols = ColumnsOfStage(remaining);
                    var starts = ColumnsLayout(cols);
                    await TransitionAsync(new(), cols.SelectMany(c => c).ToList(), columnStarts: starts, activeInColumn: starts);
                    return;
                }
            }
            if (stageGroups == 0 && _split != null)
            {
                CloseSplitTools();
                _split = null;
            }
            if (stageGroups != _stageGroupsSeen && _mode == Mode.Idle)
            {
                var droppedFromMulti = stageGroups > 0 && stageGroups < _stageGroupsSeen;
                _stageGroupsSeen = stageGroups;
                if (droppedFromMulti && fresh.Count == 0 && _pendingGroupId == 0) await RestageAsync();
            }
            if (fresh.Count > 0)
            {
                if (_pendingGroupId != 0)
                {
                    // 切换已经在排队：新窗口直接并入目标组，一次交接完成
                    await RunPendingAsync();
                }
                else await SyncFreshAsync(fresh);
            }
            else if (_sceneStale)
            {
                _sceneStale = false;
                PushScene(null);
            }
            else if (_pendingGroupId != 0)
            {
                await RunPendingAsync();
            }
            if (_mode == Mode.Idle && _enabled && !_suspended && _pendingGroupId == 0)
                await FinishFloatingRequestsAsync();
            if (_sideQueued)
            {
                _sideQueued = false;
                _layer?.UpdateSide(_layout);
                if (_layer != null && _layout != null) _layer.SetStackNearHit(_layout.PointerNearStack);
                PushScene(null);
                if (_split is { Focus: null }) await RestageAsync();
            }
            if (_revealQueued)
            {
                _revealQueued = false;
                RevealStageLayers();
            }
        }
        catch (Exception ex) { RunLog.AppendFly("stage: tick failed " + ex.Message); }
        finally { LeaveBusy(); }
    }

    /// <summary>
    /// 切到"还没来过的桌面"后一次性成型：卡片列和舞台一起摆到最终位置，不演交接动画。
    /// 以前这里走 SyncFreshAsync → TransitionAsync：新发现的窗口 InStack 一律是 true，卡片列先按
    /// "所有窗口都在列里"排出来，再把前台组从卡片槽位飞上舞台、整列重排 —— 用户看到的就是
    /// "缩略图先变成本桌面的、然后有窗口从缩略图里切出来"的两段跳跃。
    /// 另外 TransitionAsync 的 toStack 只收 "!InStack" 的窗口，刚发现的窗口一个都不收，
    /// 别的组的真窗口就留在新桌面上（卡片和真窗口同时存在），这里一并按最终布局挪走。
    /// </summary>
    private async Task ApplyDesktopLayoutInstantAsync(List<Win> fresh)
    {
        if (_layer == null || fresh.Count == 0) return;

        var fg = Native.GetForegroundWindow();
        Win? fgWin = fresh.FirstOrDefault(w => w.Hwnd == fg);
        if (fgWin == null && fg != IntPtr.Zero && _wins.TryGetValue(fg, out var f)) fgWin = f;
        // 过渡期系统还没把前台换到新桌面：按 z 序最靠上的那扇定舞台组（探针实测两者一致）
        var target = fgWin ?? TopmostOf(fresh) ?? fresh[0];

        var toStage = _groups.FirstOrDefault(g => g.Id == target.GroupId)?.Wins.ToList() ?? new List<Win>();
        if (!toStage.Contains(target)) toStage.Add(target);
        var toStack = _wins.Values.Where(w => w.GroupId != target.GroupId).ToList();

        var parked = await LayoutStageAndStackInstantAsync(toStage, toStack, ActiveStageIndex(toStage), refreshRects: true);
        RunLog.AppendFly($"stage: desktop layout instant stage={toStage.Count} stack={toStack.Count} parked={parked}");
    }

    /// <summary>一次性把指定组摆上舞台、其余组停到屏幕外并同步推送场景（无交接动画）。</summary>
    private async Task<int> LayoutStageAndStackInstantAsync(List<Win> toStage, List<Win> toStack, int activeIdx, bool refreshRects)
    {
        if (_layer == null) return 0;
        if (refreshRects)
        {
            // 1) 真实矩形：用户 resize 过的窗口别按入列时的旧尺寸排（与 TransitionAsync 第 0 步一致）
            foreach (var w in toStage.Concat(toStack))
            {
                if (w.Parked || Native.IsIconic(w.Hwnd)) continue;
                try
                {
                    var cur = RunningApps.VisibleRectPx(w.Hwnd);
                    if (cur != null && RunningApps.IsUsableRect(cur.Value))
                    {
                        w.RectPx = cur.Value;
                        w.SizePx = cur.Value;
                    }
                }
                catch { /* 单扇刷新失败不影响排版 */ }
            }
        }

        // 2) 记账：舞台组不在卡片列，其余组都在列里
        foreach (var w in toStage) w.InStack = false;
        foreach (var w in toStack) w.InStack = true;

        // 3) 舞台矩形 + 真窗口一次到位。挪窗口放后台线程：无响应窗口的 SetWindowPos 会卡住系统超时。
        var stageRects = PlanStage(toStage, activeIdx);
        var park = toStack.Where(w => !w.Parked && !Native.IsIconic(w.Hwnd)).ToList();
        var parked = 0;
        // 并行挪：系统切换动画期间单次 SetWindowPos 可能被卡住 70–220ms（探针实测），逐个挪会拖成几百毫秒
        var jobs = new List<Action>();
        for (var i = 0; i < toStage.Count; i++)
        {
            var w = toStage[i];
            var r = i < stageRects.Count ? stageRects[i] : w.RectPx;
            jobs.Add(() => { try { RestoreWindowTo(w, r); } catch { /* 单个窗口失败不影响其它 */ } });
        }
        foreach (var w in park)
            jobs.Add(() => { try { Park(w); Interlocked.Increment(ref parked); } catch { /* 单个窗口失败不影响其它 */ } });
        await Task.Run(() => Parallel.ForEach(jobs, new ParallelOptions { MaxDegreeOfParallelism = 8 }, j => j()));
        foreach (var w in toStage) EnableTransitions(w.Hwnd);
        foreach (var w in park) EnableTransitions(w.Hwnd);

        // 4) 场景一次推到位：卡片列直接落在最终槽位，没有"先全在列里、再重排"的中间态
        _stageGroupsSeen = StageColumnCount();
        SyncSplitTools();
        PushScene(null);
        // 新桌面上可能有不归我们接管的窗口（提权窗口等）：把背景层重新锚到它们下面，别盖住
        try { _layer.AnchorBack(); } catch { /* 锚不动也不影响显示 */ }
        return parked;
    }

    /// <summary>
    /// 这扇窗口"该在卡片列里"，但真窗口还留在屏幕上（没停到屏幕外、也没最小化）。
    /// 切桌面/切组时一次发现多扇窗口，别的组的新窗口正好落在这个状态：卡片显示了、真窗口也还在屏幕上
    /// （12-08 用户反馈"缩略图还显示但桌面上显示两个界面"）。必须补进 toStack 让它被挪走。
    /// </summary>
    private static bool StackWinStillOnScreen(Win w) => !w.Parked && !Native.IsIconic(w.Hwnd);

    /// <summary>
    /// 过渡提示小窗：安装器/提权流程中间弹的那种半透明小对话框，不该被台前调度搬走。
    /// <para>
    /// 12-11 实测：NSIS 安装器在请求 UAC 前后会显示一个 <c>#32770</c>、257x74、
    /// 带 <c>WS_EX_LAYERED|WS_EX_TRANSPARENT</c> 的小窗（hwnd=2494308）。它不是应用主界面，
    /// 当时是可见的，所以 12-11c 的"不搬隐藏窗口"挡不住它 —— 它照样被停到物理 x=3900，
    /// 正好卡在提权流程中间。判据取"分层/透明 + 尺寸明显小于正常应用窗口"。
    /// </para>
    /// </summary>
    private static bool IsTransientPopup(IntPtr hwnd)
    {
        try
        {
            var ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
            var layered = (ex & Native.WS_EX_LAYERED) != 0;
            var transparent = (ex & Native.WS_EX_TRANSPARENT) != 0;
            if (!layered && !transparent) return false;
            if (!Native.GetWindowRect(hwnd, out var r)) return false;
            // 半透明提示窗都做得很小；正常应用窗口（哪怕带 layered）不会小于这个尺寸
            return r.Width <= 640 && r.Height <= 300;
        }
        catch { return false; }
    }

    /// <summary>
    /// 置顶或不可激活的浮层：台前调度绝不能搬它。
    /// <para>
    /// 和 <see cref="IsTransientPopup"/> 的区别：那个看"半透明 + 小"（安装器的过渡提示框），
    /// 这个看"置顶 / 点了不抢焦点"（听写 HUD、录屏浮条）。两者都是从"这扇窗口能不能被搬"出发，
    /// 而不是从"它算不算应用"出发 —— 判断错了顶多是它多留在屏幕上，用户还能自己关掉。
    /// </para>
    /// </summary>
    private static bool IsPinnedOverlay(IntPtr hwnd)
    {
        try
        {
            var ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
            return (ex & Native.WS_EX_TOPMOST) != 0 || (ex & Native.WS_EX_NOACTIVATE) != 0;
        }
        catch { return false; }
    }

    /// <summary>
    /// 把一扇已经退出跟踪的窗口搬回屏幕内（撤销台前调度自己的停车）。
    /// 位置优先用它自己的原始矩形；原始矩形不可用/也在屏外时退回到虚拟屏内左上角的级联位。
    /// 只对"当前确实完全在屏外"的窗口动手，已经能在屏幕上看到的一律不碰。
    /// </summary>
    private void MoveBackOnScreen(Win w)
    {
        try
        {
            var cur = RunningApps.WindowRectPx(w.Hwnd);
            if (cur != null && RunningApps.IsUsableRect(cur.Value)) return;   // 已经在屏内
            var v = _layout.Virtual;
            var target = RunningApps.IsUsableRect(w.OrigPx)
                ? w.OrigPx
                : new WRect(v.Left + 160, v.Top + 160, w.SizePx.Width, w.SizePx.Height);
            Native.SetWindowPos(w.Hwnd, IntPtr.Zero,
                (int)target.Left, (int)target.Top, (int)target.Width, (int)target.Height,
                0x0004 | 0x0010);          // SWP_NOZORDER | SWP_NOACTIVATE
            var after = RunningApps.WindowRectPx(w.Hwnd);
            var ok = after != null && RunningApps.IsUsableRect(after.Value);
            RunLog.AppendFly($"stage: un-park dropped window hwnd={w.Hwnd} to " +
                             $"{RunLog.F(target.Left)},{RunLog.F(target.Top)} ok={ok} " +
                             $"elevated={Native.IsWindowHigherIntegrity(w.Hwnd)}");
            w.Parked = false;
        }
        catch { /* 搬不动就算了，别影响其它窗口的清理 */ }
    }

    /// <summary>
    /// 新出现的窗口：它那一组直接上舞台（macOS：从 Dock 打开的应用占住舞台），其余组让位进卡片列。
    /// 新窗口自己不演"卡片→舞台"那段：它就是从这里出现的，直接落到舞台矩形里最像"应用打开了"。
    /// </summary>
    private async Task SyncFreshAsync(List<Win> fresh)
    {
        var fg = Native.GetForegroundWindow();
        Win? fgWin = fresh.FirstOrDefault(w => w.Hwnd == fg);
        if (fgWin == null && fg != IntPtr.Zero && _wins.TryGetValue(fg, out var f)) fgWin = f;
        var target = fgWin ?? fresh[0];

        // 12-12 应用开子窗口（新窗口落在"已经在舞台上"的那一组）：不重排、不收回并排，
        // 就地叠在父窗口当前位置上。见 StackFreshOnParentAsync。
        // 应用组按成员判（FreshStacksOnStage）：别的成员在舞台上，不等于这扇新窗口是它的子窗口。
        if (FreshStacksOnStage(target) || _pendingFloat?.Window == target)
        {
            await StackFreshOnParentAsync(fresh, target);
            return;
        }

        // 应用组（12-13）：新窗口只把"它自己这个成员"送上舞台，组里其他成员留在卡片列里
        //（用户定的"单独打开成员 = 只开它自己"）；普通组照旧整组上台。
        var tg = _groups.FirstOrDefault(x => x.Id == target.GroupId);
        List<Win> toStage;
        if (tg is { IsSet: true })
        {
            toStage = tg.Wins.Where(x => SameExe(x.ExePath, target.ExePath)).ToList();
            if (!toStage.Contains(target)) toStage.Add(target);
        }
        else
        {
            toStage = tg?.Wins.ToList() ?? new List<Win>();
            if (!toStage.Contains(target)) toStage.Add(target);
        }
        // 同组里已经在舞台上的窗口保持原位（只是重新排版）；
        // 别的组里"卡片在列里、真窗口却还在屏幕上"的也要收进来（12-08b：不补就会留下一张卡片 + 一个真窗口）。
        // 应用组例外：组里别的成员（哪怕正占着舞台）也要收回列里 —— 否则新成员的窗口铺满舞台压在它上面。
        var toStageSet = new HashSet<Win>(toStage);
        var otherMembersToo = tg is { IsSet: true };
        var toStack = _wins.Values
            .Where(w => (otherMembersToo || w.GroupId != target.GroupId) && !toStageSet.Contains(w) &&
                        (!w.InStack || StackWinStillOnScreen(w)))
            .ToList();

        await TransitionAsync(toStack, toStage);
    }

    /// <summary>
    /// 应用开子窗口：新窗口属于"已经在舞台上"的那一组（打开/另存为/查找这类 owned 对话框，
    /// 或微信新开一个聊天窗口）。macOS 台前调度里这种新窗口就地叠在当前窗口上，其余窗口一概不动。
    /// <para>
    /// 12-12 用户反馈：并排（Shift+点缩略图）之后应用开子窗口，并排直接退掉了；应用不在正中时
    /// 开子窗口还会"先移到正中再叠上去"。根因是这类新窗口以前走 SyncFreshAsync 的整组重排：
    /// 整组按舞台矩形重新摆（父窗口从并排的一栏/原位被挪到舞台正中），并排的另一组被收进卡片列。
    /// </para>
    /// 这里只做三件事：子窗口摆到父窗口当前矩形的正中、其余窗口一个像素都不动、
    /// 不在舞台上那一组的新窗口照旧收进卡片列（它们本来就是刚出现的，没有"演交接"的需求）。
    /// </summary>
    private async Task StackFreshOnParentAsync(List<Win> fresh, Win target)
    {
        var placed = new List<(Win W, WRect To)>();
        var park = new List<Win>();
        var v = _layout.Virtual;
        foreach (var w in fresh)
        {
            if (!FreshStacksOnStage(w)) { park.Add(w); continue; }   // 别的组 / 别的成员的新窗口：照旧进卡片列
            var anchor = AnchorForFresh(w) ?? target;
            // 同一批里主窗口已按临时方式打开，后续子窗口不能凭空变成新的工作栏。
            if (anchor.Floating)
            {
                KeepInPlace(w);
                continue;
            }
            var baseRect = CurrentRectOf(anchor);
            // 子窗口用自己的尺寸（对话框按内容定好大小），父窗口只有一个位置给参考：两者中心对齐
            var size = w.SizePx.Width > 8 && w.SizePx.Height > 8 ? w.SizePx : baseRect;
            var x = baseRect.Left + (baseRect.Width - size.Width) / 2;
            var y = baseRect.Top + (baseRect.Height - size.Height) / 2;
            // 比屏幕还大时也别把它钳到屏幕外：对话框露出一半就点不到按钮了
            x = Math.Clamp(x, v.Left, Math.Max(v.Left, v.Right - size.Width));
            y = Math.Clamp(y, v.Top, Math.Max(v.Top, v.Bottom - size.Height));
            placed.Add((w, new WRect(Math.Round(x), Math.Round(y),
                Math.Round(size.Width), Math.Round(size.Height))));
        }
        // 先记账再搬：这扇窗口属于舞台（不在卡片列），下一次 Tick 看到它时不会再当成新窗口。
        // Fresh 清掉是因为它已经落到位置上了，之后再切组/重排要按普通舞台窗口走。
        foreach (var (w, to) in placed)
        {
            w.InStack = false;
            w.Parked = false;
            w.Fresh = false;
            RunLog.AppendFly($"stage: child window stacked hwnd={w.Hwnd} " +
                             $"exe={System.IO.Path.GetFileName(w.ExePath)} " +
                             $"rect={RunLog.F(to.Left)},{RunLog.F(to.Top)} {RunLog.F(to.Width)}x{RunLog.F(to.Height)} " +
                             $"stagedGroups={StageGroupCount()} (stage layout kept)");
        }
        foreach (var w in park)
        {
            w.InStack = true;
            w.Fresh = false;
        }
        // 挂起的"切组"是这扇子窗口自己触发的（OnForeground）：别让它待会儿把父窗口顶掉
        if (_pendingGroupId == target.GroupId) _pendingGroupId = 0;
        _stageGroupsSeen = StageColumnCount();
        await RestoreWindowsAsync(placed);
        if (park.Count > 0)
            await Task.Run(() => Parallel.ForEach(park, new ParallelOptions { MaxDegreeOfParallelism = 4 },
                w => { try { Park(w); } catch { /* 单扇失败不影响其它 */ } }));
        PushScene(null);
    }

    /// <summary>
    /// 子窗口该叠在哪扇窗口上：优先它的 owner（真对话框都有），拿不到就按这一组舞台窗口的 z 序最上面那扇。
    /// 应用组只在同一个成员的窗口里找：别的成员的窗口不是它的父窗口。
    /// </summary>
    private Win? AnchorForFresh(Win child)
    {
        try
        {
            var owner = Native.GetWindow(child.Hwnd, Native.GW_OWNER);
            if (owner != IntPtr.Zero && owner != child.Hwnd &&
                _wins.TryGetValue(owner, out var ow) && !ow.InStack)
                return ow;
        }
        catch { /* 拿不到 owner 就退回组内 z 序 */ }
        var g = _groups.FirstOrDefault(x => x.Id == child.GroupId);
        if (g == null) return null;
        var onStage = g.Wins.Where(w => w != child && !w.InStack && (!g.IsSet || SameExe(w.ExePath, child.ExePath))).ToList();
        if (onStage.Count == 0) return null;
        var live = onStage.Where(w => !w.Parked && !Native.IsIconic(w.Hwnd)).ToList();
        return TopmostOf(live) ?? live.FirstOrDefault() ?? onStage[0];
    }

    /// <summary>窗口此刻在屏幕上的矩形（拿不到有效值就退回记账的 RectPx）。</summary>
    private static WRect CurrentRectOf(Win w)
    {
        try
        {
            var cur = RunningApps.VisibleRectPx(w.Hwnd);
            if (cur != null && RunningApps.IsUsableRect(cur.Value)) return cur.Value;
        }
        catch { /* 读不到就用记账值 */ }
        return w.RectPx;
    }
}

/// <summary>
/// 右键缩略图卡片的菜单请求：调度器组好菜单项，Dock 窗口用自己那套样式弹出来（12-13）。
/// 菜单项的执行为 Action，由 Dock 在点击时调用 —— 这样调度器的状态机不用管 WPF 菜单生命周期。
/// </summary>
internal sealed class StageCardMenu
{
    /// <summary>屏幕物理像素坐标（菜单在这一点弹出）。</summary>
    public double X, Y;
    /// <summary>标题：组名 / 应用名。Dock 侧画成一行不可点的说明文字（可能为空）。</summary>
    public string Title = "";
    public List<(string Header, Action Invoke)> Items = new();
}
