using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Interop;
using System.Windows.Threading;
using Shapes = System.Windows.Shapes;

namespace MacDockPrototype;

public partial class DockWindow : Window
{
    // ---- 尺寸（DIP）----
    private const double MaxIconSize = 48;
    private const double MinIconSize = 32;
    private const double BarPad = 10;
    private const double BarHeight = 60;
    private const double BarBottomMargin = 6;
    private const double PeakScaleMax = 1.62;        // 悬停图标最大放大（默认值，设置中心可调）
    private const double InfluenceSlots = 3.0;       // 钟形曲线半径（单位：图标槽宽）。3.0 时邻居≈+75%、隔一个≈+25%，和 macOS 一致
    private const double BarCapDip = 24;             // 底座圆角段宽度（圆角半径 18 + 描边余量）
    private const double CursorTau = 0.018;          // 光标跟随的平滑时间常数（秒）：只用来滤掉鼠标抖动
    private const double TipDelay = 0.05;            // 光标停稳多久后才显示/切换气泡（秒）
    private const int HookUiTimeoutMs = 200;         // 钩子线程等 UI 线程做"要不要拦这次点击"的最长时间
    private const double MinFrameInterval = 0.012;   // 渲染回调的最小间隔（秒），更短的连发回调直接跳过
    private const double HoverOmega = 26;            // 放大量 0↔1 的临界阻尼弹簧频率（rad/s），约 0.18s 到 95%
    // 条宽上限占屏宽比例。原来是 0.45，图标一多就把用户选的「大」压回和「中」一样大甚至更小
    // （21 个图标时 40/48/56 三档全被缩到 38-39），看起来像"选大反而最小"。
    // 现在只在真的放不下时才缩，用户选的档位优先。
    private const double BarWidthRatio = 0.72;
    private const double TrashGap = 0;               // 废纸篓和普通图标之间的分隔距离（用户要求：和其他图标一样紧挨着，不要空隙）

    private double _iconSize = MaxIconSize;
    private double _baseIconSize = MaxIconSize;      // 设置中心的"图标大小"→ 基准尺寸
    /// <summary>上一次生效的底座配色（运行小圆点颜色跟着它变，浅色底上白点根本看不见）。</summary>
    private string _indicatorStyle = "";
    private double _peakScale = PeakScaleMax;        // 设置中心的"放大强度"→ 悬停最大放大
    private double _gap = 10;
    private double _slot = MaxIconSize + 10;
    private double Influence => _slot * InfluenceSlots;   // 放大影响半径
    // 底座单侧最多向外撑开 (PeakScale-1)*Influence/2；窗口左右各留这么多透明空间（透明像素点击穿透，不挡桌面）
    private double SideRoom => Math.Ceiling((_peakScale - 1) * Influence * 0.5) + 8;
    private const int MaxPinned = 11;
    private const int MaxEntries = 26;               // 总图标上限；名额满时先挤掉最右边（最晚出现）的运行中应用

    private readonly List<DockEntry> _entries = new();
    private readonly List<IconVisual> _visuals = new();
    // 图标缓存已收敛到 Shortcuts.SharedIconCache（Dock/启动台/顶栏共用一份，见 Shortcuts.IconForPathCached）。
    // 兜底轮询：应用增减现在由 WinEvent 事件驱动（InstallAppsHook），这里只防漏事件、
    // 并顺便做缩略图预热和"被 shell 挪走位置"的校正，所以从 1.5s 放到 4s。
    private readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromSeconds(4) };

    // ---- 虚拟桌面（Dock 跟着当前桌面走；见 VirtualDesktop） ----
    // 固定区（启动台 + 固定应用 + 废纸篓）的底座宽度：窗口按它居中定位，
    // 运行中应用的增减只往右边长，固定图标一个像素都不动。
    private double _anchorBarWidth;
    // 整条 Dock 在"固定区居中"之后统一再往左挪这么多 DIP（仅 CenterWholeBar=false 时生效）。
    // 为什么是常量：开应用时窗口只往右长，固定图标本来不动，于是整条的重心会越来越偏右
    //（实测 w=946 时条中心比屏幕中心右 147 DIP）；左挪一个固定量把两个状态都拉到接近屏幕正中，
    // 又因为不跟着 Width 走，固定图标依旧一像素不漂。想调就只改这一个数。
    private const double DockLeftOffset = 110;
    // 用户 12-10 要先体验的版本：true = 整条 Dock（含运行中应用）一直居中，
    // 开/关应用时整排跟着左右挪，任何状态下条中心都在屏幕正中（牺牲"固定图标不漂"）。
    // false = 回到"只有左边固定区居中 + DockLeftOffset 左移"，固定图标不随开应用移动。
    private const bool CenterWholeBar = true;
    // 动态图标按"第一次出现"的序号排队：应用退出再启动、切桌面来回，都回到原来的位置，不插到末尾。
    private readonly Dictionary<string, long> _exeSeenOrder = new(StringComparer.OrdinalIgnoreCase);
    private long _exeSeq;
    private readonly List<DockEntry> _fadingOut = new();
    // 桌面切换收拢中的图标（正在"往当中缩没"，结算列表时不要再碰它们）
    private readonly List<DockEntry> _collapsing = new();
    // 多久没看到窗口就算应用退出（按时间，不按刷新次数）：700ms 足够跨过标题为空/改尺寸这类抖动，
    // 又不会像"3 个刷新周期"那样随兜底轮询周期一起漂。
    private const double MissingGraceMs = 700;
    // 刚切完虚拟桌面：这一轮不做"等 700ms"的去抖，当前桌面上不存在的动态项立刻撤。
    private bool _desktopSweep;
    // 正值"切桌面瞬时提交"中：新增/删除都不走淡入淡出。
    private bool _desktopSwitchInstant;
    // 切桌面后的"瞬时窗口期"（ms）：这段时间内所有刷新都按一次性替换处理，避免出现
    // "图标一个个淡入"的重新加载观感（用户 12-02 反馈切回来时看到图标重新出现）。
    private double _instantUntilMs;
    // 刷新进行中被要求"瞬时刷新一次"：这一轮结束后补上。
    private bool _pendingInstantRefresh;
    // 上一轮"切桌面刷新"是否因为枚举出 0 个窗口而放弃了提交（DWM 还没解除遮蔽）。
    private bool _desktopScanWasEmpty;
    // 名额满被挤出去的 exe：它的窗口还在时不再抢名额回来（否则每轮来回挤，图标一直抖）。
    private readonly HashSet<string> _evictedExe = new(StringComparer.OrdinalIgnoreCase);
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    /// <summary>渲染循环守护（GPU 版）：只兜"悬停状态和真实光标不一致"这一种失同步。</summary>
    private DispatcherTimer? _waveWatchdog;
    private int _waveWatchdogFixes;          // 本次启动累计纠正次数（fps.log 每秒行里带一眼）

    private double? _mouseX;
    private double _barBaseLeft, _barBaseRight;   // 静止时底座左右边界（窗口坐标，DIP）
    private IntPtr _hwnd;
    /// <summary>最近一个别的前台顶层窗口（不含本进程）。点 Dock 图标时前台可能先变成 Dock 自己，
    /// 判断"这个应用在最前面"要用它兜底（见 ForegroundRootForCollapse）。</summary>
    private IntPtr _lastExternalForeground;

    /// <summary>
    /// 屏幕右侧被顶栏（底部模式）占用的宽度（DIP），0 = 没被占用，Dock 照常居中。
    /// 只有顶栏真的停到右下角、且居中状态下会压到它时才把 Dock 往左推（见 PlaceAtScreenBottom）。
    /// </summary>
    private double _rightReserve;
    /// <summary>右侧让位正在平滑移动中：这段时间 PlaceAtScreenBottom 不要直接跳位置。</summary>
    private bool _reserveAnimBusy;

    // ---- GPU 渲染层（DCompDockLayer）：波浪/弹跳/淡入/拖拽/废纸篓动画全在它里面跑，
    //      WPF 窗口只剩输入宿主（内容为空 → 没有 WPF 渲染回调，软件渲染成本归零）----
    private DCompDockLayer? _gpu;
    private bool _gpuTried;
    // ---- 台前调度（StageManager）：一组窗口在舞台、其余组缩成快照排在右侧 ----
    private StageManager? _stage;
    private IntPtr _stageHook;
    private Native.WinEventProc? _stageProc;
    /// <summary>当前开着的缩略图右键菜单（只在 UI 线程读写）。收菜单一律走 CloseStageCardMenu。</summary>
    private ContextMenu? _stageCardMenu;
    /// <summary>缩略图右键菜单开着（钩子线程读）：决定"菜单外的按下"要不要问 UI 线程收菜单。</summary>
    private volatile bool _stageCardMenuOpen;
    private readonly Dictionary<DockEntry, int> _gpuKeys = new();   // 条目 → 稳定纹理 key（>=1000）
    private int _gpuKeySeq = 1000;
    // 角标位图缓存：上次渲染的计数（变了才重渲 + 上传 GPU）
    private readonly Dictionary<DockEntry, (int Count, int TexW)> _badgeTex = new();
    private IntPtr _winEventHook;
    private IntPtr _alertHook;
    private Native.WinEventProc? _alertProc;
    // 事件驱动刷新（应用开关/切换前台/最小化都会立刻触发一次，替代原来的 1.5s 轮询）
    private IntPtr _appsHook;
    private IntPtr _appsSystemHook;
    private Native.WinEventProc? _appsProc;
    private DispatcherTimer? _appsDebounce;
    private readonly Dictionary<IntPtr, double> _lastAlertAt = new();
    private Native.WinEventProc? _winEventProc;
    private bool _busyRestoring;
    private IntPtr _llMouseHook;
    private Native.LowLevelMouseProc? _llMouseProc;
    private bool _refreshing;
    private string? _tipName;
    private TipWindow? _tipWindow;
    private DCompFlyLayer? _dcompFly;
    private bool _dcompFlyTried;
    private int _fsW, _fsH;
    private double _lastTipX = -9999, _lastTipY = -9999;
    private string? _tipWant;                // 光标此刻最近的图标名（气泡的"目标"：稳定一小会儿才真正显示）
    private double _tipWantSince;
    private double _tipProbeX = double.NaN;
    private bool _tipPending;                // 气泡正在等光标停稳/波浪收敛（hitch 归因字段 + UI 泵保持节奏用）
    private System.Windows.Threading.Dispatcher? _hookDispatcher;   // 鼠标钩子所在线程的 Dispatcher

    // ---- 多窗口预览（悬停图标弹出各窗口的标题 + 缩略图）----
    private const double PreviewDelay = 0.28;        // 光标停在这个图标上多久才弹预览（秒）
    private const double PreviewLeaveGrace = 0.22;   // 光标既不在图标也不在预览上多久后收起（秒，跨过中间缝隙）
    private const int PreviewThumbWidth = 480;       // 缩略图宽（物理像素）：再大卡片里也看不清，白占内存
    private const double PreviewThumbTtl = 6;        // 缩略图缓存有效期（秒）：反复扫过同一排图标不重复抓图
    private readonly Dictionary<IntPtr, (BitmapSource Shot, double At)> _previewThumbCache = new();
    private WindowPreviewWindow? _preview;
    private DockEntry? _previewEntry;                // 正在为哪个图标显示预览
    private string? _previewLiveExe;                 // 上一次"悬停时实时枚举窗口"的应用（节流用）
    private double _previewLiveAt;
    private DockEntry? _previewWantEntry;            // 悬停计时中的目标（停够 PreviewDelay 才真弹）
    private double _previewWantSince;
    private DockEntry? _previewLiveTried;            // 这次悬停已经为它补扫过一次实时窗口列表（避免每帧都扫）
    private double? _hoverPin;                       // 光标进到预览里时把"放大钉在被悬停的图标上"的位置
    private DispatcherTimer? _previewTrackTimer;
    private double _previewOutsideSince;

    // ---- 拖拽排序 / 拖入添加 / 拖出移除 ----
    private const double DragOutDip = 56;      // 拖到条上方多高算"拖出 Dock"
    private const double DragStartDip = 6;     // 按下后移动多少 DIP 才算开始拖拽（区分点击）
    private DockEntry? _dragEntry;
    private IconVisual? _dragVisual;
    private bool _dragArmed;                   // 已按下，还没超过拖拽阈值
    private bool _dragging;
    private Point _dragStartP;
    private double _dragX;
    private bool _dragOut;
    private bool _dragOverTrash;                        // 拖进来的文件正悬在废纸篓上（盖子掀开中）
    private int _dragFromIndex;
    private int _dragToIndex;
    private double _dragSettleUntil;           // 归位动画结束时间（ms），期间冻结波浪
    private readonly HashSet<string> _hiddenExe = new(StringComparer.OrdinalIgnoreCase);   // 拖出移除的运行中应用（本次会话）

    // ---- 剪贴板临时图标（复制文件/路径 → 右端临时项，点击打开）----
    private const int MaxTempFiles = 6;               // 一批最多显示几个（资源管理器多选复制）
    private uint _clipSeq;                            // 上次已处理剪贴板序列号（跳过启动前的旧内容与重复读）
    private bool _clipListening;
    private HwndSource? _clipSource;
    private DispatcherTimer? _clipTimer;
    private int _clipRetry;                           // 读剪贴板正忙时的重试次数
    private const int TempFileLifetimeMs = 10_000;    // 临时图标最多显示 10 秒就自动消失
    private DispatcherTimer? _tempExpireTimer;

    private sealed class DockEntry
    {
        public string Name = "";
        /// <summary>应用身份：普通应用 = 进程 exe；python 脚本应用 = 脚本文件的绝对路径（见 RunningApps.AppWindow）。</summary>
        public string? ExePath;
        public string? LauncherExe;
        public string? LaunchTarget;
        /// <summary>启动参数。只有 python 脚本应用才有：它的 LaunchTarget 是解释器，脚本在参数里。</summary>
        public string? LaunchArgs;
        public string? WorkDir;                     // 脚本应用启动时的工作目录
        public ImageSource? Icon;
        public List<AppWindow> Windows = new();
        public bool Dynamic;
        public bool Pinned;               // 用户固定（拖拽/右键/配置文件），应用退出后仍保留
        public bool IsLaunchpad;          // 启动台入口（固定在最左边，不参与拖拽/持久化）
        public bool IsDesktop;
        public bool IsTrash;              // 废纸篓（常驻最右边，不参与拖拽/持久化）
        /// <summary>普通文件/文件夹项（复制或拖入来的）：点击 = 用默认程序打开文件本身，不走"找窗口/还原窗口"的应用逻辑。
        /// 固定后（Pinned）写 dock.json，Kind="file"；重启时按文件项重建。</summary>
        public bool IsFileItem;
        /// <summary>剪贴板/拖入的临时文件项：IsFileItem 且未固定——不写 dock.json，下一批复制直接替换，
        /// 右键"固定到 Dock"才转正。Dynamic 恒 false，所以不会被刷新逻辑当成退出中的应用撤掉。</summary>
        public bool IsTempFile;
        /// <summary>动态项"第一次出现"的序号：重排时按它排，应用回来还是原来的位置。</summary>
        public long Order;
        public int MissingTicks;          // 连续多少次刷新没看到它的窗口（去抖用，避免轮询抖动就删图标）
        /// <summary>"第一次没看到窗口"的时刻（ms，0=当前看得到）：按时间判退出，不按刷新次数。</summary>
        public long MissingSinceMs;
        public bool Running => Windows.Count > 0;
        /// <summary>python 脚本应用：按脚本文件认（ExePath 不是 exe），启动、退出都要单独处理，见 ScriptHost。</summary>
        public bool IsScriptApp => !string.IsNullOrEmpty(LaunchArgs);
        /// <summary>进程真正的 exe。只有 python 脚本应用才要填（ExePath 是脚本文件）；普通应用留空。</summary>
        public string? HostExe;
        /// <summary>进程真正的 exe：脚本应用是解释器，其它就是 ExePath。顶栏 / 通知 / 退出都按它认应用。</summary>
        public string? ProcessExe => HostExe ?? ExePath;
    }

    private sealed class IconVisual
    {
        public required DockEntry Entry { get; init; }
        public double BaseCenter;
        /// <summary>由 PullRenderState() 从渲染线程发布的值刷新（HitIndex/气泡/替身落点读）。</summary>
        public double CurScale = 1;
        public double CurOffset;
        public double CurTop;
    }

    /// <summary>废纸篓的可见部件（渲染成三张纹理上传 GPU：桶身 / 盖子 / 涟漪）。</summary>
    private sealed class TrashParts
    {
        public required UIElement Root;
        public required UIElement Art;      // 挂 BodyRoot/LidRoot 的 24 单位画布（烘焙前要从它上面摘零件）
        public required UIElement BodyRoot;
        public required UIElement LidRoot;
        public required RotateTransform LidRotate;
        public required ScaleTransform BodyScale;
        public required Shapes.Ellipse Ring;
        public required ScaleTransform RingScale;
    }

    public DockWindow()
    {
        StartupTrace.Mark("dock ctor begin");
        InitializeComponent();
        StartupTrace.Mark("xaml loaded");
        SourceInitialized += (_, _) =>
        {
            _hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            Native.MakeToolWindow(_hwnd);       // 任务视图/Alt+Tab 里不再出现"MacDock Prototype"这张卡
        };
        Loaded += OnLoaded;
        Closed += OnClosed;

        // 设置中心 / 托盘要能找到这个窗口（改设置立刻生效、退出走完整退场序列）
        Current = this;
        ReadSettingsIntoFields();
        AppSettings.Changed += OnSettingsChanged;
        PreviewMouseMove += OnMouseMove;
        MouseLeave += OnMouseLeave;
        PreviewMouseLeftButtonDown += OnMouseDown;
        PreviewMouseLeftButtonUp += OnMouseUp;
        // 拖拽中鼠标捕获被系统抢走（切窗口/弹窗/UAC/截图工具）：OnMouseUp 收不到，
        // 不处理就会永久卡在"拖拽中"（用户 12-05 反馈：底座消失、图标散开、只能重启）。
        // 抢走捕获属于取消，不能提交删除或排序。
        LostMouseCapture += (_, _) =>
        {
            if (_dragging || _dragArmed) CancelDrag();
        };
        PreviewMouseRightButtonUp += OnMouseRightUp;
        AllowDrop = true;
        DragOver += OnDragOver;
        DragLeave += OnDragLeave;
        Drop += OnDrop;
        StartupTrace.Mark("dock ctor done");
    }

    // ---------------- 生命周期 ----------------

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        StartupTrace.Mark("onloaded begin");
        _tipWindow = new TipWindow();
        StartupTrace.Mark("tip window ready");
        _preview = new WindowPreviewWindow();
        StartupTrace.Mark("preview window ready");
        _preview.Chosen += OnPreviewChosen;
        _preview.CloseRequested += OnPreviewCloseRequested;
        // 重预热（气泡/预览渲染面、切片兜底层）+ 台前调度的开启动画（要抓一整轮窗口快照，1~5s）：
        // 全部挪到首帧渲染之后再做。以前它们排在 OnLoaded 里同步跑，开机冷启动时任务栏
        // 要等这一整段跑完才开始切（用户 12-05 反馈"打开电脑软件出来太慢"的直接来源）。
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                // 启动自愈：上一轮崩溃/强杀可能留下停在屏幕外的孤儿窗口（台前调度停靠的），
                // 趁台前调度还没开（它在 ApplicationIdle 才开）先扫一遍搬回来。
                // 优先级顺序是关键：Background 先于 ApplicationIdle，rescue 一定跑完才开始停靠。
                RunningApps.RescueOffscreenWindows();
            }
            catch (Exception ex) { RunLog.AppendFly("rescue: startup failed " + ex.Message); }
        }), System.Windows.Threading.DispatcherPriority.Background);
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                _tipWindow?.Warmup();       // 首次 Show() 的建窗/建渲染面要几十毫秒，别落在第一次悬停的动画里
                _preview?.Warmup();
                if (_dcompFly == null) FlyLayer.EnsureHost();
            }
            catch (Exception ex) { RunLog.AppendFly("dock: warmup failed " + ex.Message); }
        }), System.Windows.Threading.DispatcherPriority.Background);
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try
            {
                if (AppSettings.Current.StageManager) SetStageManager(true);
            }
            catch (Exception ex) { RunLog.AppendFly("stage: startup enable failed " + ex.Message); }
        }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        StartupTrace.Mark("gpu layers begin");
        EnsureDCompFly();        // DComp 替身层（主用，最小化动画要用，保持在启动路径上）
        StartupTrace.Mark("dcomp fly ready");
        EnsureGpuLayer();        // Dock 本体的 GPU 渲染层（波浪/图标/底座全部走 DComp）
        StartupTrace.Mark("gpu layer ready");
        BuildFromScratch();
        StartupTrace.Mark("build from scratch done");
        RebuildVisuals();
        StartupTrace.Mark("rebuild visuals done");
        PlaceAtScreenBottom();
        StartupTrace.Mark("place at bottom done");
        LayoutVisuals();
        StartupTrace.Mark("layout visuals done");
        RunLog.AppendFly($"settings: startup style={AppSettings.Current.BarStyle} base={_baseIconSize} " +
                         $"eff={_iconSize} slot={_slot} peak={RunLog.F(_peakScale)}");

        // 启动动画期间 Dock 必须一开始就在屏幕外：否则它会先以"正常位置"露出来，
        // 被任务栏压住下半截（两者都贴底、Dock 更高），过一会儿才被挪走 —— 看起来就是
        // "Dock 先出现被遮住半屏、然后消失、然后才重新浮上来"。
        _sliding = true;
        Top = ScreenHeightDip;

        _originalWork = ReadWork();
        _refreshTimer.Tick += (_, _) => RefreshRunning();
        _refreshTimer.Start();
        InstallAppsHook();
        InstallMinimizeHook();
        InstallMouseHook();
        if (AppSettings.Current.ClipboardDock) StartClipboardListening();

        // Explorer 崩溃/被结束任务后会重建任务栏并广播 TaskbarCreated：新任务栏默认可见，不处理就盖住 Dock。
        // 回调会被调三次（立刻 / 400ms / 1200ms），所以必须幂等：只在任务栏可见时截图 + 隐藏，AppBar 标志只清一次。
        var lastTaskbar = Taskbar.FindBar();
        Native.GetWindowThreadProcessId(lastTaskbar, out var lastShellPid);
        ShellReady.WatchTaskbarCreated(_hwnd, () =>
        {
            if (_exiting || _parkedForTaskbar) return;   // 退出中 / 用户主动让位给原生任务栏：别抢
            if (Taskbar.IsVisible())
            {
                var bar = Taskbar.FindBar();
                var rect = bar != IntPtr.Zero ? RunningApps.WindowRectPx(bar) : null;
                if (rect != null)
                {
                    _taskbarRectPx = rect.Value;
                    _taskbarShot = RunningApps.CaptureScreen(rect.Value);   // 退出动画要升回新任务栏的样子
                }
                Taskbar.SetVisible(false);
            }
            var newTaskbar = Taskbar.FindBar();
            Native.GetWindowThreadProcessId(newTaskbar, out var explorerPid);
            if (TaskbarChanged(lastTaskbar,lastShellPid,newTaskbar,explorerPid))
            {
                lastTaskbar = newTaskbar;
                lastShellPid = explorerPid;
                _appBarRegistered = false;      // 新 shell 里旧注册已经丢了，标志必须先清
                _stackBarRegistered = false;    // 缩略图列那一条的注册也一样
            }
            if (_maxLikeWorkExpanded)
            {
                // 新 shell 重建后工作区会被任务栏 AppBar 重新占住：再铺满一次并藏掉任务栏
                EnableTaskbarAutoHideForMaxFill();
                SetWorkAreaFullForMaxLike();
                Taskbar.SetVisible(false);
            }
            else
            {
                RegisterAppBar();
                UpdateStackAppBar();
            }
        });
        StartFullScreenWatch();
        StartWaveWatchdog();

        // 虚拟桌面（2026-12-02 实测后改）：切桌面的即时信号是 DWM cloak 事件（0x8017），
        // Dock 被 cloak 就说明用户切走了；此刻它还在旧桌面、用户看不见，正好"先算后搬"。
        VirtualDesktop.RegisterSelf(_hwnd);
        VirtualDesktop.SelfCloaked += OnVirtualDesktopCloaked;
        // Dock 现在不属于任何虚拟桌面（全桌面可见），自己不会被 cloak —— 切桌面的信号来自别的应用的
        // cloak 事件 + 注册表当前桌面变化，收到就立刻把列表换成新桌面的。
        VirtualDesktop.DesktopSwitched += OnExternalDesktopSwitch;
        VirtualDesktop.BeforeFollow = _ => ApplyDesktopSwitchAsync();
        // 搬完之后再确认一次列表：万一 BeforeFollow 超时（先搬后算），这里立刻把列表纠成新桌面的
        VirtualDesktop.Followed += OnFollowedDesktop;
        // 气泡/预览/动画替身层是低频窗口：改成"要显示前 EnsureOnCurrentDesktop"，不必每次切桌面都搬。
        if (_tipWindow != null) VirtualDesktop.Register(_tipWindow);
        if (_preview != null) VirtualDesktop.Register(_preview);

        // 启动动画：任务栏截图替身从原位滑下去，Dock 从屏幕底部浮上来。
        // 开机要"秒出"：这里只等一帧布局（16ms），不再等 120ms。
        DispatcherTimer startTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
        startTimer.Tick += (_, _) =>
        {
            startTimer.Stop();
            _ = PlayStartupSequenceAsync();
        };
        startTimer.Start();
        StartupTrace.Mark("dock loaded");
    }

    /// <summary>
    /// 把 256px 源图标预缩到"最大显示尺寸"再交给 WPF：
    /// 动画每帧只需要做接近 1:1 的插值，避免每帧对大图重采样（这是掉帧的主要来源之一）。
    /// </summary>
    private ImageSource? PrepareIcon(ImageSource? source)
    {
        if (source is not BitmapSource bmp) return source;
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            if (dpi <= 0) dpi = 1;
            var target = (int)Math.Ceiling(_iconSize * _peakScale * dpi);
            if (bmp.PixelWidth <= target) return bmp;
            var scale = (double)target / bmp.PixelWidth;
            var scaled = new TransformedBitmap(bmp, new ScaleTransform(scale, scale));
            scaled.Freeze();
            return scaled;
        }
        catch
        {
            return source;
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        try { StopClipboardListening(); } catch { }
        VirtualDesktop.SelfCloaked -= OnVirtualDesktopCloaked;
        VirtualDesktop.DesktopSwitched -= OnExternalDesktopSwitch;
        VirtualDesktop.BeforeFollow = null;
        try { _refreshTimer.Stop(); } catch { }
        // 台前调度的还原必须最先做：它把窗口挪到了屏幕外，进程一旦结束就没人知道那些窗口
        // 该回哪。先还原窗口（纯 Win32 调用，不依赖 GPU），再收渲染层 —— 顺序反了的话
        // GPU 层销毁中的异常/耗时都可能让还原被跳过，窗口就永远停在屏幕外。
        try { _stage?.Dispose(); _stage = null; } catch { }
        try { _gpu?.Dispose(); _gpu = null; } catch { }
        _waveWatchdog?.Stop();
        _uiPump?.Stop();
        _fullScreenTimer?.Stop();
        _boundsCheckTimer?.Stop();
        if (_stageHook != IntPtr.Zero) Native.UnhookWinEvent(_stageHook);
        try { _tipWindow?.Close(); } catch { }
        try { _preview?.Close(); } catch { }
        _previewTrackTimer?.Stop();
        if (_winEventHook != IntPtr.Zero) Native.UnhookWinEvent(_winEventHook);
        if (_alertHook != IntPtr.Zero) Native.UnhookWinEvent(_alertHook);
        if (_appsHook != IntPtr.Zero) Native.UnhookWinEvent(_appsHook);
        if (_appsSystemHook != IntPtr.Zero) Native.UnhookWinEvent(_appsSystemHook);
        _appsDebounce?.Stop();
        if (_llMouseHook != IntPtr.Zero) Native.UnhookWindowsHookEx(_llMouseHook);
        _hookDispatcher?.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Normal);
        UnregisterAppBar();
        DestroyAppBarHost();
        UnregisterStackAppBar();
        DestroyStackAppBarHost();
        RestoreMaxLikeWorkAreaOnExit();
        Taskbar.EnsureVisible();
        AppSettings.Changed -= OnSettingsChanged;
        RunSafely(() => _mirror?.Dispose());
        _mirror = null;
        if (ReferenceEquals(Current, this)) Current = null;
    }

    // ---------------- 设置中心 ----------------

    /// <summary>当前 Dock 窗口（设置中心 / 托盘菜单拿到它才能立刻应用设置、走完整退出流程）。</summary>
    internal static DockWindow? Current { get; private set; }

    /// <summary>登录自启时由 App 填入：Dock 接管完任务栏之后再起菜单栏 / 托盘，别让它们顶在接管前面。</summary>
    internal static Action? CompanionsStarter;
    internal bool TakeoverDone { get; private set; }

    /// <summary>接管完成（或启动序列出错）时调用一次，通知 App 可以起菜单栏 / 托盘了。</summary>
    private static void RaiseTakeoverDone()
    {
        var starter = CompanionsStarter;
        if (starter == null) return;
        CompanionsStarter = null;
        try { starter(); }
        catch (Exception ex) { RunLog.AppendFly("dock: companions start failed " + ex.Message); }
    }

    /// <summary>决定运行指示点颜色的配色键：图片背景当作深色处理。</summary>
    private static string IndicatorStyleKey =>
        AppSettings.Current.HasImage ? "image" : AppSettings.Current.BarStyle;

    /// <summary>
    /// 运行指示点（图标下方那个小圆点）颜色：浅色底座上用近黑，其余用白。
    /// macOS 浅色 Dock 上指示点就是深灰的，写死白色在浅色条上几乎看不见。
    /// </summary>
    private static SolidColorBrush MakeIndicatorBrush()
    {
        var light = IndicatorStyleKey == "light";
        var b = new SolidColorBrush(light
            ? Color.FromArgb(0xD9, 0x1D, 0x1D, 0x1F)
            : Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF));
        b.Freeze();
        return b;
    }

    /// <summary>只换配色时把底座/小圆点纹理重烘上传（BuildBarBackground 里含小圆点颜色）。</summary>
    private void ApplyIndicatorBrush()
    {
        BuildBarBackground();
    }

    private void ReadSettingsIntoFields()
    {
        var s = AppSettings.Current;
        _peakScale = 1 + (PeakScaleMax - 1) * Math.Clamp(s.Magnify, 0, 1);
        // 范围必须和 AppSettings.Clamp 一致（0.6..1.1）：这里曾经写成 0.8..1.15，
        // 把「小」档的 0.67 抬成 0.8（=38 DIP），导致小档和中档看起来一模一样。
        _baseIconSize = Math.Round(MaxIconSize * Math.Clamp(s.IconScale, 0.6, 1.1));
    }

    private void OnSettingsChanged()
    {
        // 广播可能来自任意窗口线程（实际都是 UI 线程），保险起见回 Dispatcher 处理
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(ApplySettingsNow));
            return;
        }
        ApplySettingsNow();
    }

    /// <summary>
    /// 设置改完立刻生效：图标大小/放大强度影响布局，底座配色/透明度/图片影响背景位图。
    /// 悬停中途改设置也安全——LayoutVisuals 会把每个图标的缩放先归零，再按当前光标位置重算波浪。
    /// </summary>
    internal void ApplySettingsNow()
    {
        try
        {
            // 剪贴板临时图标开关：开 → 开始监听（幂等）；关 → 停监听并收起临时图标（固定文件项不动）
            try
            {
                if (AppSettings.Current.ClipboardDock) StartClipboardListening();
                else { StopClipboardListening(); ClearTempFiles(); }
            }
            catch (Exception ex) { RunLog.AppendFly("clipboard: toggle failed " + ex.Message); }
            // 台前调度缩略图列换边（设置页左/右）：相同值时 SetStackSide 自己会短路
            try { _stage?.SetStackSide(AppSettings.Current.StageStackRight); } catch { }
            _stage?.SetOpenMode(AppSettings.Current.StageMode);
            if (!IsLoaded || _visuals.Count == 0)
            {
                ReadSettingsIntoFields();     // 还没建图标：只记下参数，OnLoaded 布局时用
                return;
            }

            var oldBase = _baseIconSize;
            var oldStyle = _indicatorStyle;
            ReadSettingsIntoFields();

            if (Math.Abs(oldBase - _baseIconSize) > 0.01)
            {
                // 图标尺寸变了：启动台/废纸篓是预渲染位图，必须按新尺寸重画。
                // 这里只把 _iconSize 打成哨兵，真正重建交给 LayoutVisuals → EnsureMetrics：
                // 之前在这里直接 RebuildVisuals()，拿 -1 当宽高创建 Image 会抛异常，
                // 图标被清空后不再回来（用户看到"改一下大小图标全没了，改回去也不恢复"）。
                BuildFromScratch();
                _iconSize = -1;
                LayoutVisuals();              // EnsureMetrics 发现尺寸变了 → RebuildVisuals
            }
            else
            {
                BuildBarBackground();        // 底座/小圆点纹理按新配色重烘（小圆点颜色包含在内）
                LayoutVisuals();
            }
            _indicatorStyle = IndicatorStyleKey;
            RunLog.AppendFly($"settings: applied style={AppSettings.Current.BarStyle} " +
                             $"opacity={RunLog.F(AppSettings.Current.BarOpacity)} " +
                             $"base={_baseIconSize} eff={_iconSize} peak={RunLog.F(_peakScale)}");
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("settings: apply failed " + ex.Message);
        }
    }

    /// <summary>托盘/设置中心的「退出 MacDock」：走和右键菜单一样的退场动画，任务栏会还回来。</summary>
    internal void RequestExit()
    {
        if (_exiting) return;
        _exiting = true;
        PlayExitSequence();
    }

    /// <summary>设置中心的「隐藏 Windows 任务栏」开关：只在状态确实不同时才切换。</summary>
    internal void SetTaskbarVisibleFromSettings(bool visible)
    {
        if (_exiting || _sliding) return;
        if (_parkedForTaskbar == visible) return;
        OnToggleTaskbar(this, null!);
    }

    internal bool TaskbarVisible => _parkedForTaskbar;

    private void PlaceAtScreenBottom()
    {
        if (_reserveAnimBusy) return;              // 右侧让位的平滑移动正在播，别跳位置
        // 必须用"屏幕"物理尺寸，不能用 SystemParameters.PrimaryScreenHeight：
        // AppBar 把工作区从 2160 收到 2044 之后，WPF 这个值会跟着工作区变，
        // Dock 就会浮到工作区底边（实测窗口 Top 从 1992 变成 1876），不贴屏幕底。
        var screenW = ScreenWidthDip;
        var screenH = ScreenHeightDip;
        // CenterWholeBar=true：按**整条**（含运行中应用）居中，任何状态下条中心都在屏幕正中；
        // 开应用时整排会跟着左右挪半个槽（用户 12-10 要看的"一直居中"观感）。
        // CenterWholeBar=false：按**固定区**居中，运行中应用增减时窗口往右长、固定图标原地不动，
        // 再叠一个 DockLeftOffset 的固定左移。
        var anchor = CenterWholeBar
            ? Math.Min(Width, screenW)
            : (_anchorBarWidth > 0 ? _anchorBarWidth : Math.Min(Width, screenW));
        var newLeft = CenterWholeBar
            ? Math.Round((screenW - anchor) / 2)
            : Math.Round((screenW - anchor) / 2 - SideRoom - DockLeftOffset);
        // 内容比固定区宽时窗口向右长，别让它右边缘出屏；左边缘也不能跑到屏幕外
        newLeft = Math.Max(0, Math.Min(newLeft, Math.Max(0, Math.Round(screenW - Width))));

        // 右侧被顶栏（底部模式）占着：底座右边缘不许越过让位线。
        // **只有真的会压到才左移** —— 平时（_rightReserve == 0）这里什么都不做，Dock 照常居中。
        if (_rightReserve > 0)
        {
            var limit = screenW - _rightReserve;
            var barRight = newLeft + _barBaseRight;
            if (barRight > limit)
            {
                var shifted = Math.Max(0, Math.Round(newLeft - (barRight - limit)));
                if (shifted != newLeft)
                {
                    RunLog.AppendFly($"dock: shift left for menubar {newLeft:0}->{shifted:0} " +
                                     $"(barRight={barRight:0} limit={limit:0} reserve={_rightReserve:0})");
                    newLeft = shifted;
                }
            }
        }

        var newTop = Math.Round(screenH - Height);
        if (Math.Abs(Top - newTop) > 0.5 || Math.Abs(Left - newLeft) > 0.5)
            RunLog.AppendFly($"dock: place left={Left:0}->{newLeft:0} top={Top:0}->{newTop:0} " +
                             $"anchor={anchor:0} w={Width:0} screenH={screenH:0.##} dpi={ScreenDpi:0.##} " +
                             $"px={Native.GetSystemMetrics(Native.SM_CYSCREEN)}");
        Left = newLeft;
        Top = newTop;
    }

    /// <summary>
    /// 顶栏（底部模式）通知 Dock：屏幕右侧我占了 <paramref name="reserve"/> DIP，你放不下就往左挪。
    /// 传 0 = 顶栏回顶部了，Dock 恢复居中。
    /// 放不下时先左移；左移到头还放不下就缩图标（EnsureMetrics 里按让位后的可用宽度算），
    /// 保证"一定放得下"。整个过程平滑移动，不跳。
    /// </summary>
    internal void SetRightReserve(double reserve)
    {
        reserve = Math.Max(0, Math.Round(reserve));
        if (Math.Abs(reserve - _rightReserve) < 0.5) return;
        var old = _rightReserve;
        _rightReserve = reserve;
        RunLog.AppendFly($"dock: right reserve {old:0} -> {reserve:0}");

        // 图标数没变但可用宽度变了：重算一次，必要时缩图标
        if (IsLoaded && !_exiting) LayoutVisuals();

        if (!IsLoaded || _exiting || _hiddenForFullscreen || _parkedForTaskbar || _sliding) return;
        var screenW = ScreenWidthDip;
        var target = ComputeLeftWithReserve(screenW);
        if (Math.Abs(target - Left) < 0.5) return;

        // 平滑挪过去（220ms ease-out），和顶栏滑入的节奏对得上
        _reserveAnimBusy = true;
        var from = Left;
        var sw = Stopwatch.StartNew();
        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        const double dur = 220.0;
        timer.Tick += (_, _) =>
        {
            var t = Math.Min(1.0, sw.Elapsed.TotalMilliseconds / dur);
            var e = 1 - Math.Pow(1 - t, 3);
            try { Left = from + (target - from) * e; } catch { }
            if (t < 1) return;
            timer.Stop();
            _reserveAnimBusy = false;
        };
        timer.Start();
    }

    /// <summary>按当前居中方式（整条居中 / 固定区居中）+ 右侧让位，算出窗口 Left（不写窗口）。</summary>
    private double ComputeLeftWithReserve(double screenW)
    {
        var anchor = CenterWholeBar
            ? Math.Min(Width, screenW)
            : (_anchorBarWidth > 0 ? _anchorBarWidth : Math.Min(Width, screenW));
        var left = CenterWholeBar
            ? Math.Round((screenW - anchor) / 2)
            : Math.Round((screenW - anchor) / 2 - SideRoom - DockLeftOffset);
        left = Math.Max(0, Math.Min(left, Math.Max(0, Math.Round(screenW - Width))));
        if (_rightReserve > 0)
        {
            var limit = screenW - _rightReserve;
            var barRight = left + _barBaseRight;
            if (barRight > limit) left = Math.Max(0, Math.Round(left - (barRight - limit)));
        }
        return left;
    }

    /// <summary>
    /// 把 Dock 拉回屏幕底边——但只在"它应该可见"的时候。
    /// 场景：注册/注销 AppBar 之后 shell 会 SetWindowPos 我们的窗口，把它对到工作区底边
    ///（实测 Top 从 1992 变成 1876，Dock 浮到半空，用户会看到"Dock 跑到上面去了"）；
    /// 全屏让位、启动/退出序列、自动滑动期间不能动它。
    /// 注意：悬停时也要修（AppBar 注册后 shell 移动的窗口正好覆盖鼠标所在位置，
    /// 之前因为 _mouseX != null 跳过修正，位置就一直是错的）。
    /// </summary>
    private void EnsureDockAtScreenBottom()
    {
        if (_hiddenForFullscreen || _sliding || _autoSlideBusy || _exiting || _parkedForTaskbar) return;
        PlaceAtScreenBottom();
    }

    private double ScreenDpi => VisualTreeHelper.GetDpi(this).DpiScaleX > 0
        ? VisualTreeHelper.GetDpi(this).DpiScaleX
        : 1;

    private double ScreenWidthDip => Native.GetSystemMetrics(Native.SM_CXSCREEN) / ScreenDpi;

    private double ScreenHeightDip => Native.GetSystemMetrics(Native.SM_CYSCREEN) / ScreenDpi;

    // ---------------- 启动/退出序列（任务栏滑出 + Dock 浮入）----------------

    /// <summary>
    /// 登录自启的接管：不做"任务栏滑走 / Dock 浮入"的过渡（开机时用户没在看桌面，过渡只是多花时间）。
    /// 截图只为退出时"任务栏升回来"的动画留底。
    /// </summary>
    private void QuickTakeoverAtLogon(double targetTop)
    {
        try
        {
            _originalWork = ReadWork() ?? _originalWork;
            var bar = Taskbar.FindBar();
            if (bar != IntPtr.Zero)
            {
                var rect = RunningApps.WindowRectPx(bar);
                if (rect != null)
                {
                    _taskbarRectPx = rect.Value;
                    _taskbarShot = RunningApps.CaptureScreen(rect.Value);
                }
            }

            if (Taskbar.IsVisible())
            {
                Taskbar.SetVisible(false);
                UpdateTaskbarMenuText();
            }
            RegisterAppBar();      // Dock 此刻还在屏幕外：shell 不会去挪它

            Top = targetTop;
            _sliding = false;
            PlaceAtScreenBottom();
            TakeoverDone = !Taskbar.IsVisible() && _appBarRegistered;
            StartupTrace.Mark("taskbar hidden, dock in place");
        }
        finally
        {
            RaiseTakeoverDone();   // 菜单栏 / 托盘排在接管之后起
        }

    }

    /// <summary>
    /// 启动序列：Dock 先藏到屏幕下方 → 截任务栏 → 截图替身盖住任务栏 → 隐藏真任务栏 →
    /// 替身下滑 + Dock 上浮同时进行 → 替身关闭。退出序列是它的逆过程（见 PlayExitSequence）。
    /// </summary>
    private async Task PlayStartupSequenceAsync()
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            if (dpi <= 0) dpi = 1;

            var screenH = ScreenHeightDip;
            var targetTop = Math.Round(screenH - Height);   // 贴屏幕底边的最终位置

            // 1. 确保 Dock 在屏幕外（OnLoaded 已经预先移出去），截图里不会拍进 Dock 自己
            _sliding = true;
            Top = screenH;

            if (ShellReady.IsLogonLaunch())
            {
                // 登录自启：计划任务可能比 Explorer 的任务栏还早。Dock 此刻已在屏幕外建好，
                // 在这里等任务栏搭完，一就绪立刻接管 —— Dock 出现的时刻只取决于 Explorer。
                StartupTrace.Mark("waiting for taskbar");
                var ready = await ShellReady.WaitForTaskbarAsync(TimeSpan.FromSeconds(30));
                StartupTrace.Mark(ready ? "taskbar ready" : "taskbar wait timed out");
                QuickTakeoverAtLogon(targetTop);
                return;
            }

            await Task.Delay(16);

            // 2. 截图任务栏（此刻还可见）
            var bar = Taskbar.FindBar();
            var barRect = bar != IntPtr.Zero ? RunningApps.WindowRectPx(bar) : null;
            // 只对底部任务栏做滑动；顶部/侧边任务栏滑出屏幕的方向不对，直接切更自然
            var bottomBar = barRect != null && barRect.Value.Top > screenH * 0.5;
            if (barRect != null)
            {
                _taskbarRectPx = barRect.Value;
                _taskbarShot = RunningApps.CaptureScreen(barRect.Value);
            }

            // 3. 截图替身先盖上，再隐藏真任务栏：桌面不会空一帧
            if (bottomBar && _taskbarShot != null)
            {
                _taskbarGhost = new TaskbarGhostWindow(_taskbarShot, _taskbarRectPx, dpi);
                _taskbarGhost.Show();
                BringSelfToFront();     // Dock 保持在替身之上：任务栏从 Dock 后面滑下去
                // 等替身这一帧真的合成上屏，再隐藏真任务栏——否则任务栏消失的瞬间
                // 替身还没画出来，底部会露出桌面/白条（用户看到的"闪一下"）。
                Native.DwmFlush();
                await Task.Delay(20);
            }

            if (Taskbar.IsVisible())
            {
                Taskbar.SetVisible(false);
                UpdateTaskbarMenuText();
            }

            // 4. 趁 Dock 还在屏幕外注册 AppBar。
            //    实测（probe-wpf2/off）：对"底部超出新工作区"的可见窗口，shell 会在注册后 ~50ms
            //    把窗口移到工作区底边（1992→1876）；对完全在屏幕外的窗口则完全不动。
            //    之前等 Dock 浮上来才注册，用户看到的就是"Dock 出现后闪一下/跳一下"。
            RegisterAppBar();

            // 5. 双动画
            if (_taskbarGhost != null)
            {
                var ghost = _taskbarGhost;
                AnimateSlide(ghost, ghost.Top, screenH, SlideMs, () =>
                {
                    try { ghost.Close(); } catch { }
                    if (ReferenceEquals(_taskbarGhost, ghost)) _taskbarGhost = null;
                });
            }
            AnimateSlide(this, screenH, targetTop, SlideMs + 40, () =>
            {
                _sliding = false;
                PlaceAtScreenBottom();
                TakeoverDone = !Taskbar.IsVisible() && _appBarRegistered;
                RaiseTakeoverDone();
            });
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("dock: startup sequence failed " + ex.Message);
            _sliding = false;
            PlaceAtScreenBottom();
            RaiseTakeoverDone();
        }
    }

    /// <summary>退出序列：Dock 沉下去 + 任务栏替身从下方升回原位 → 显示真任务栏 → 关闭。</summary>
    private void PlayExitSequence()
    {
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (dpi <= 0) dpi = 1;
        var screenH = ScreenHeightDip;

        // 注意：AppBar 不在这里注销。此时 Dock 还在屏幕上，注销会让工作区从 2044 弹回 2090，
        // 所有最大化窗口瞬间下移 46px —— 用户看到的就是"退出时也闪一下"。
        // 改到 Dock 已经滑出屏幕、任务栏替身就位之后再注销（见下方 done 回调）。

        // 任务栏替身用启动时缓存的截图（运行期间任务栏一直是隐藏的，无法现拍）
        TaskbarGhostWindow? ghost = null;
        if (_taskbarShot != null && _taskbarRectPx.Width > 0)
        {
            ghost = new TaskbarGhostWindow(_taskbarShot, _taskbarRectPx, dpi);
            ghost.Top = screenH;
            ghost.Show();
            BringSelfToFront();
        }

        _sliding = true;
        AnimateSlide(this, Top, screenH, SlideMs);

        if (ghost != null)
        {
            var g = ghost;
            var ghostTarget = _taskbarRectPx.Top / dpi;
            AnimateSlide(g, screenH, ghostTarget, SlideMs, () =>
            {
                // Dock 已经滑出屏幕：这时才把工作区交还任务栏（最大化窗口在 Dock 消失后才让位）
                UnregisterAppBar();
                RestoreMaxLikeWorkAreaOnExit();
                Taskbar.SetVisible(true);      // 真任务栏在替身下面瞬间就位
                try { g.Close(); } catch { }
                _sliding = false;
                Close();
            });
        }
        else
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SlideMs) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                UnregisterAppBar();
                RestoreMaxLikeWorkAreaOnExit();
                Taskbar.SetVisible(true);
                _sliding = false;
                Close();
            };
            timer.Start();
        }
    }

    /// <summary>窗口从 fromTop 滑到 toTop（DIP），ease-out 收尾；窗口整体移动只能改 Top。</summary>
    private void AnimateSlide(Window w, double fromTop, double toTop, double durationMs, Action? done = null)
    {
        if (Math.Abs(fromTop - toTop) < 0.5)
        {
            try { w.Top = toTop; } catch { }
            done?.Invoke();
            return;
        }

        var sw = Stopwatch.StartNew();
        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        try { w.Top = fromTop; } catch { }
        timer.Tick += (_, _) =>
        {
            var t = Math.Min(1.0, sw.Elapsed.TotalMilliseconds / durationMs);
            var e = 1 - Math.Pow(1 - t, 3);
            try { w.Top = fromTop + (toTop - fromTop) * e; } catch { }
            if (t >= 1)
            {
                timer.Stop();
                done?.Invoke();
            }
        };
        timer.Start();
    }

    /// <summary>把 Dock 窗口重新提到 Topmost 组最前面（替身 Show 之后调用）。</summary>
    private void BringSelfToFront()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            // HWND_TOPMOST + SWP_NOSIZE | SWP_NOMOVE
            Native.SetWindowPos(hwnd, new IntPtr(-1), 0, 0, 0, 0, 0x0001 | 0x0002);
        }
        catch
        {
            // 提不到最前不影响功能
        }
    }

    /// <summary>台前调度当前是否开着（顶栏图标按它显示激活态）。</summary>
    internal bool StageManagerOn => _stage?.Enabled ?? false;

    internal void ToggleStageManager() => SetStageManager(!StageManagerOn);

    /// <summary>开关台前调度，并把状态记进设置（下次启动自动恢复）。</summary>
    internal void SetStageManager(bool on)
    {
        if (on == StageManagerOn) return;
        AppSettings.Current.StageManager = on;
        AppSettings.Current.Apply();
        if (on)
        {
            if (_stage == null)
            {
                _stage = new StageManager(Dispatcher, VisualTreeHelper.GetDpi(this).DpiScaleX, RefreshRunning);
                // 开关、列换边之后按缩略图列的实际宽度登记工作区让位（最大化窗口不再压在列上）
                _stage.StackReserveChanged += OnStackReserveChanged;
                // 缩略图右键（12-13）：应用组的"加入 / 移出 / 解散"都从这张菜单进
                _stage.CardMenuRequested += OnStageCardMenu;
            }
            _stage.SetEnabled(true);
        }
        else _stage?.SetEnabled(false);
        RunLog.AppendFly($"stage: toggle on={on}");
    }

    private void OnStackReserveChanged() => UpdateStackAppBar();

    /// <summary>
    /// 台前调度缩略图的右键菜单（12-13）：应用组的加入 / 移出 / 解散。
    /// 菜单项由调度器组好（它才知道卡片对应哪个组、哪个应用），这里只负责用 Dock 自己的
    /// 样式弹出来、把点击转回给调度器 —— 两边不互相持有状态。
    /// </summary>
    private void OnStageCardMenu(StageCardMenu req)
    {
        try
        {
            // 上一张菜单还开着（右键另一张卡）：先收掉，别叠两张
            CloseStageCardMenu("reopen");
            var menu = CreateMenu();
            menu.PlacementTarget = Bar;
            // 右键点在哪里，菜单就弹在哪里：WPF 的 MousePoint 在弹出那一刻取指针位置，
            // 比把物理像素换算成 DIP 再 AbsolutePoint 更准（多显示器不同 DPI 时尤其明显）。
            menu.Placement = PlacementMode.MousePoint;
            if (!string.IsNullOrEmpty(req.Title))
                menu.Items.Add(new MenuItem { Header = req.Title, IsEnabled = false });
            foreach (var (header, invoke) in req.Items)
            {
                var mi = new MenuItem { Header = header };
                mi.Click += (_, _) =>
                {
                    try { invoke(); } catch (Exception ex) { RunLog.AppendFly("stage menu item failed " + ex.Message); }
                };
                menu.Items.Add(mi);
            }
            menu.Items.Add(MenuSeparator());
            foreach (var (mode, label) in new[] { (StageOpenMode.Classic, "经典模式"),
                (StageOpenMode.Smart, "智能模式"), (StageOpenMode.Free, "自由模式") })
            {
                var item = new MenuItem { Header = AppSettings.Current.StageMode == mode ? label + "  ✓" : label,
                    ToolTip = AppSettings.StageModeHint(mode) };
                item.Click += (_, _) =>
                {
                    if (AppSettings.Current.StageMode == mode) return;
                    AppSettings.Current.StageMode = mode;
                    AppSettings.Current.Apply();
                };
                menu.Items.Add(item);
            }
            menu.Closed += (_, _) =>
            {
                // 点菜单项、Esc……WPF 自己关的也算数：钩子线程要立刻知道菜单已经没了
                if (!ReferenceEquals(_stageCardMenu, menu)) return;
                _stageCardMenu = null;
                _stageCardMenuOpen = false;
            };
            _stageCardMenu = menu;
            menu.IsOpen = true;
            _stageCardMenuOpen = true;
            RunLog.AppendFly($"stage menu open title='{req.Title}' items={req.Items.Count}");
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("stage menu popup failed " + ex.Message);
        }
    }

    /// <summary>收掉缩略图右键菜单（没开着就什么都不做）。只在 UI 线程调用。</summary>
    private void CloseStageCardMenu(string why)
    {
        var menu = _stageCardMenu;
        _stageCardMenu = null;
        _stageCardMenuOpen = false;
        if (menu == null) return;
        try { if (menu.IsOpen) menu.IsOpen = false; } catch { }
        RunLog.AppendFly($"stage menu closed ({why})");
    }

    /// <summary>
    /// 钩子线程来问（UI 线程上执行）：菜单开着、这次按下点在菜单外面 → 收掉菜单，返回 true。
    /// 判不出菜单在哪时一律当"点在菜单里"：宁可不收，也不能把点菜单项的那一下吞掉。
    /// </summary>
    private bool DismissStageCardMenuIfOutside(int x, int y)
    {
        var menu = _stageCardMenu;
        if (menu == null) { _stageCardMenuOpen = false; return false; }
        if (IsInsideStageCardMenu(menu, x, y)) return false;
        CloseStageCardMenu($"click outside at={x},{y}");
        return true;
    }

    /// <summary>屏幕物理像素 (x, y) 是不是落在菜单弹窗里。判不出来返回 true（按"在里面"处理）。</summary>
    private static bool IsInsideStageCardMenu(ContextMenu menu, int x, int y)
    {
        try
        {
            if (PresentationSource.FromVisual(menu) is not HwndSource src) return true;
            if (!Native.GetWindowRect(src.Handle, out var r)) return true;
            return x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom;
        }
        catch { return true; }
    }

    /// <summary>
    /// 顶栏 / 控制中心「任务栏」开关：在「Dock 栏」和「原生任务栏」之间互斥切换。
    /// 返回切换后的目标状态（true = 原生任务栏显示、Dock 已让位；false = Dock 回来、任务栏隐藏）。
    /// </summary>
    internal bool ToggleDockTaskbarMode()
    {
        if (_exiting || _sliding) return TaskbarVisible;
        if (_parkedForTaskbar) ReturnFromTaskbarMode();
        else EnterTaskbarMode();
        return _parkedForTaskbar;
    }

    /// <summary>Dock 栏 → 原生任务栏：Dock 滑出屏幕（和退出动画一样），任务栏替身从下方升回原位。</summary>
    private void EnterTaskbarMode()
    {
        if (_parkedForTaskbar || _sliding || _exiting) return;
        if (_maxLikeWorkExpanded)
        {
            // 正在为「最大化也像全屏一样」扩工作区：切回原生任务栏前先把状态收干净
            RestoreMaxLikeWorkAreaOnExit();
            _hiddenForFullscreen = false;
            _dockRevealedInFullscreen = false;
        }
        _parkedForTaskbar = true;
        CloseDesktopOverlays();
        _sliding = true;
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (dpi <= 0) dpi = 1;
        var screenH = ScreenHeightDip;

        TaskbarGhostWindow? ghost = null;
        if (_taskbarShot != null && _taskbarRectPx.Width > 0)
        {
            ghost = new TaskbarGhostWindow(_taskbarShot, _taskbarRectPx, dpi);
            ghost.Top = screenH;
            ghost.Show();
            BringSelfToFront();
        }

        AnimateSlide(this, Top, screenH, SlideMs);

        if (ghost != null)
        {
            var g = ghost;
            var ghostTarget = _taskbarRectPx.Top / dpi;
            AnimateSlide(g, screenH, ghostTarget, SlideMs, () =>
            {
                // Dock 已经滑出屏幕：这时才把工作区交还任务栏（和退出序列同一顺序，避免底部闪）
                UnregisterAppBar();
                Taskbar.SetVisible(true);
                try { g.Close(); } catch { }
                _sliding = false;
                UpdateTaskbarMenuText();
                RunLog.AppendFly("dock: taskbar mode on (dock parked)");
            });
        }
        else
        {
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(SlideMs) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                UnregisterAppBar();
                Taskbar.SetVisible(true);
                _sliding = false;
                UpdateTaskbarMenuText();
                RunLog.AppendFly("dock: taskbar mode on (no ghost)");
            };
            timer.Start();
        }
    }

    /// <summary>原生任务栏 → Dock 栏：任务栏先被截图替身盖住再隐藏，Dock 从屏幕下方浮回（和启动动画一样）。</summary>
    private void ReturnFromTaskbarMode()
    {
        if (!_parkedForTaskbar || _sliding || _exiting) return;
        _parkedForTaskbar = false;
        _sliding = true;
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (dpi <= 0) dpi = 1;
        var screenH = ScreenHeightDip;
        var targetTop = Math.Round(screenH - Height);
        Top = screenH;   // Dock 本来就在屏幕外

        // 此刻任务栏可见：现拍一张，替身先盖上再隐藏真任务栏（和启动序列同一套防闪顺序）
        var bar = Taskbar.FindBar();
        var barRect = bar != IntPtr.Zero ? RunningApps.WindowRectPx(bar) : null;
        var bottomBar = barRect != null && barRect.Value.Top > screenH * 0.5;
        if (barRect != null)
        {
            _taskbarRectPx = barRect.Value;
            _taskbarShot = RunningApps.CaptureScreen(barRect.Value);
        }

        if (bottomBar && _taskbarShot != null)
        {
            var ghost = new TaskbarGhostWindow(_taskbarShot, _taskbarRectPx, dpi);
            ghost.Show();
            BringSelfToFront();
            // 等替身这一帧真的合成上屏，再隐藏真任务栏（否则任务栏消失瞬间替身还没画出来，底部会闪）
            Native.DwmFlush();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
            timer.Tick += (_, _) =>
            {
                timer.Stop();
                FinishReturn(screenH, targetTop, ghost);
            };
            timer.Start();
            return;
        }
        FinishReturn(screenH, targetTop, null);
    }

    private void FinishReturn(double screenH, double targetTop, TaskbarGhostWindow? ghost)
    {
        if (_exiting) { ghost?.Close(); return; }
        if (Taskbar.IsVisible()) Taskbar.SetVisible(false);
        RegisterAppBar();
        if (ghost != null)
        {
            var g = ghost;
            AnimateSlide(g, g.Top, screenH, SlideMs, () => { try { g.Close(); } catch { } });
        }
        AnimateSlide(this, screenH, targetTop, SlideMs + 40, () =>
        {
            _sliding = false;
            PlaceAtScreenBottom();
            UpdateTaskbarMenuText();
            RunLog.AppendFly("dock: taskbar mode off (dock back)");
        });
    }

    // ---------------- AppBar：让 Dock 条占的高度从"工作区"里扣掉 ----------------
    //
    // 之前只 ShowWindow(SW_HIDE) 隐藏任务栏，任务栏的 AppBar 注册仍在 → 工作区还是 2160 的高度
    //（实测 2090），而 Dock 条顶边在 2044 → 最大化窗口/全屏视频底部被 Dock 盖住 45px、点不到。
    // 注册我们自己的底部 AppBar 后，shell 把工作区收到 Dock 条顶边，最大化窗口正好让出 Dock。
    // 实测：注册 AppBar(高 116px) 后 workarea 2090 → 2044。

    private bool _appBarRegistered;
    private Native.APPBARDATA _appBarData;
    private IntPtr _appBarHost;

    /// <summary>
    /// AppBar 用独立的小宿主窗口注册，不用 Dock 主窗口：
    /// shell 在 ABM_SETPOS 之后会把"AppBar 窗口"SetWindowPos 到工作区底边
    ///（实测 Dock 主窗口 Top 1992→1876），Dock 就会跳一下/闪一下 —— 用户反馈
    /// "打开 dock 那个动画里出现新 dock 会闪一下" 就是它。
    /// 宿主窗口 1x1 无内容，被移走也看不见，Dock 主窗口完全不受影响。
    /// </summary>
    private IntPtr EnsureAppBarHost()
    {
        if (_appBarHost != IntPtr.Zero) return _appBarHost;
        _appBarHost = CreateAppBarHost("MacDockAppBarHost");
        return _appBarHost;
    }

    /// <summary>建一个屏外 1x1 的 AppBar 宿主窗口（底部 Dock 条和缩略图列各用一个，见 EnsureAppBarHost 的说明）。</summary>
    private static IntPtr CreateAppBarHost(string name)
    {
        try
        {
            var hwnd = Native.CreateWindowExW(
                Native.WS_EX_TOOLWINDOW, "STATIC", name,
                unchecked((int)0x80000000) /*WS_POPUP*/, -100, -100, 1, 1,
                IntPtr.Zero, IntPtr.Zero, Native.GetModuleHandleW(null), IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
            {
                RunLog.AppendFly($"appbar: host create failed ({name})");
                return IntPtr.Zero;
            }
            Native.ShowWindow(hwnd, Native.SW_SHOWNA);   // 可见（屏外）才被 shell 认
            return hwnd;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"appbar: host create exception ({name}) " + ex.Message);
            return IntPtr.Zero;
        }
    }

    /// <summary>注册底部 AppBar（Dock 条高度），使工作区让出 Dock。</summary>
    internal static bool TaskbarChanged(IntPtr previous, uint pid, IntPtr current, uint owner) =>
        current != IntPtr.Zero && (current != previous || (owner != 0 && owner != pid));

    private void RegisterAppBar()
    {
        if (_maxLikeWorkExpanded) return;   // 最大化铺满期间 AppBar 全部摘掉，退出最大化后统一登记
        if (_appBarRegistered || _hwnd == IntPtr.Zero) return;
        var host = EnsureAppBarHost();
        if (host == IntPtr.Zero) return;
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            if (dpi <= 0) dpi = 1;
            var screenW = Native.GetSystemMetrics(Native.SM_CXSCREEN);
            var screenH = Native.GetSystemMetrics(Native.SM_CYSCREEN);
            // Dock 条实际占的物理高度：条高 + 底边距（不含上方图标放大用的透明留白，
            // 那部分不挡内容；把 96 DIP 整窗都让出去会让最大化窗口底部空一条桌面）
            var barPx = (int)Math.Round((BarHeight + BarBottomMargin) * dpi);

            var data = new Native.APPBARDATA
            {
                cbSize = Marshal.SizeOf<Native.APPBARDATA>(),
                hWnd = host,
                uCallbackMessage = 0x0400 + 0x0D0,   // 我们不需要 ABM_ 回调，给个合法值即可
                uEdge = Native.ABE_BOTTOM,
            };
            if (Native.SHAppBarMessage(Native.ABM_NEW, ref data) == IntPtr.Zero)
            {
                RunLog.AppendFly("appbar: ABM_NEW failed (最大化窗口仍会被 Dock 盖住)");
                return;
            }

            data.rc.Left = 0;
            data.rc.Top = screenH - barPx;
            data.rc.Right = screenW;
            data.rc.Bottom = screenH;
            Native.SHAppBarMessage(Native.ABM_QUERYPOS, ref data);
            // QUERYPOS 会把矩形收紧到可用空间；上下边可能被别的 AppBar 挤，重新钉回底部
            data.rc.Top = Math.Min(screenH - barPx, data.rc.Bottom - 1);
            data.rc.Bottom = screenH;
            data.rc.Left = 0;
            data.rc.Right = screenW;
            Native.SHAppBarMessage(Native.ABM_SETPOS, ref data);

            _appBarData = data;
            _appBarRegistered = true;
            RememberWork();
            RunLog.AppendFly($"appbar: registered bottom {barPx}px (workarea gives way to dock bar)");

            // 兜底：工作区变化后 Dock 窗口位置若被改（注册宿主窗口后理论上不会），拉回屏幕底
            Dispatcher.BeginInvoke(new Action(EnsureDockAtScreenBottom),
                System.Windows.Threading.DispatcherPriority.Background);
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("appbar: register failed " + ex.Message);
        }
    }

    /// <summary>注销 AppBar 并恢复工作区。退出、切回任务栏、崩溃兜底都要走到这里。</summary>
    private void UnregisterAppBar()
    {
        if (!_appBarRegistered) return;
        _appBarRegistered = false;
        try
        {
            var data = _appBarData;
            if (data.cbSize == 0) data.cbSize = Marshal.SizeOf<Native.APPBARDATA>();
            if (data.hWnd == IntPtr.Zero) data.hWnd = _appBarHost != IntPtr.Zero ? _appBarHost : _hwnd;
            Native.SHAppBarMessage(Native.ABM_REMOVE, ref data);
            RunLog.AppendFly("appbar: removal requested");
            // 注销后工作区复原，shell 也可能再动一次窗口
            Dispatcher.BeginInvoke(new Action(EnsureDockAtScreenBottom),
                System.Windows.Threading.DispatcherPriority.Background);
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("appbar: remove failed " + ex.Message);
        }
    }

    /// <summary>销毁 AppBar 宿主窗口（退出时调用，避免留下一个屏外的 1x1 窗口）。</summary>
    private void DestroyAppBarHost()
    {
        if (_appBarHost == IntPtr.Zero) return;
        try { Native.DestroyWindow(_appBarHost); } catch { /* 忽略 */ }
        _appBarHost = IntPtr.Zero;
    }

    // ---------------- 缩略图列的 AppBar：台前调度开着时，列占的那一条也从工作区里扣掉 ----------------
    //
    // 以前只扣了底部 Dock 条：窗口一最大化就横跨整个屏幕宽度，缩略图列被压在下面。列只好躲到屏幕外，
    // 鼠标一靠近左边缘再滑回来、置顶盖在窗口上 —— 窗口贴着左边的按钮（最大化浏览器的返回/刷新/主页）
    // 就被缩略图挡住点不到（12-11、12-12 两次用户反馈"台前调度下边缘按钮点不动"）。
    // 现在列那一条也算工作区外的：最大化窗口从列右边开始，正好铺满舞台，和缩略图不再重叠。

    private bool _stackBarRegistered;
    private bool _stackBarRight;
    private int _stackBarWidth;
    private Native.APPBARDATA _stackBarData;
    private IntPtr _stackBarHost;
    private DispatcherTimer? _boundsCheckTimer;
    private int _boundsCheckRound;

    /// <summary>按台前调度当前的状态登记/撤销缩略图列的工作区让位。幂等；列换边或宽度变了会重新登记。</summary>
    internal void UpdateStackAppBar()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(UpdateStackAppBar));
            return;
        }
        if (_maxLikeWorkExpanded) return;   // 同上：最大化铺满期间不登记缩略图列 AppBar
        try
        {
            var stage = _stage;
            var width = stage != null && !_exiting ? (int)Math.Ceiling(stage.StackReservePx) : 0;
            if (width < 1)
            {
                UnregisterStackAppBar();
                return;
            }
            var right = stage!.StackRight;
            if (_stackBarRegistered && right == _stackBarRight && width == _stackBarWidth) return;
            UnregisterStackAppBar();
            RegisterStackAppBar(right, width);
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("stackbar: update failed " + ex.Message);
        }
    }

    private void RegisterStackAppBar(bool right, int widthPx)
    {
        var host = _stackBarHost != IntPtr.Zero ? _stackBarHost : (_stackBarHost = CreateAppBarHost("MacDockAppBarStackHost"));
        if (host == IntPtr.Zero) return;
        var screenW = Native.GetSystemMetrics(Native.SM_CXSCREEN);
        var screenH = Native.GetSystemMetrics(Native.SM_CYSCREEN);
        var data = new Native.APPBARDATA
        {
            cbSize = Marshal.SizeOf<Native.APPBARDATA>(),
            hWnd = host,
            uCallbackMessage = 0x0400 + 0x0D0,
            uEdge = right ? Native.ABE_RIGHT : Native.ABE_LEFT,
        };
        if (Native.SHAppBarMessage(Native.ABM_NEW, ref data) == IntPtr.Zero)
        {
            // 多半是上一回没注销干净（这个宿主窗口还登记着）：先摘掉，再登记一次
            Native.SHAppBarMessage(Native.ABM_REMOVE, ref data);
            if (Native.SHAppBarMessage(Native.ABM_NEW, ref data) == IntPtr.Zero)
            {
                RunLog.AppendFly("stackbar: ABM_NEW failed (最大化窗口仍会横跨到缩略图列上)");
                return;
            }
        }

        data.rc.Left = right ? screenW - widthPx : 0;
        data.rc.Top = 0;
        data.rc.Right = right ? screenW : widthPx;
        data.rc.Bottom = screenH;
        Native.SHAppBarMessage(Native.ABM_QUERYPOS, ref data);
        // QUERYPOS 把矩形收紧到可用空间：上下让给别的 AppBar（底部 Dock 条），左右重新钉回屏幕边
        data.rc.Left = right ? screenW - widthPx : 0;
        data.rc.Right = right ? screenW : widthPx;
        Native.SHAppBarMessage(Native.ABM_SETPOS, ref data);

        _stackBarData = data;
        _stackBarRegistered = true;
        RememberWork();
        _stackBarRight = right;
        _stackBarWidth = widthPx;
        RunLog.AppendFly($"stackbar: registered {(right ? "right" : "left")} {widthPx}px " +
                         $"(workarea gives way to thumbnail column) " +
                         $"rc={data.rc.Left},{data.rc.Top}-{data.rc.Right},{data.rc.Bottom}");
        ScheduleBoundsCheck();
    }

    private void UnregisterStackAppBar()
    {
        if (!_stackBarRegistered) return;
        _stackBarRegistered = false;
        try
        {
            var data = _stackBarData;
            data.cbSize = Marshal.SizeOf<Native.APPBARDATA>();
            Native.SHAppBarMessage(Native.ABM_REMOVE, ref data);
            if (!_exiting && _appBarRegistered) RememberWork();
            RunLog.AppendFly("stackbar: removal requested");
            ScheduleBoundsCheck();
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("stackbar: remove failed " + ex.Message);
        }
    }

    /// <summary>销毁缩略图列的 AppBar 宿主窗口（退出时调用）。</summary>
    private void DestroyStackAppBarHost()
    {
        if (_stackBarHost == IntPtr.Zero) return;
        try { Native.DestroyWindow(_stackBarHost); } catch { /* 忽略 */ }
        _stackBarHost = IntPtr.Zero;
    }

    /// <summary>
    /// 工作区刚变过（AppBar 注册/注销）：shell 会在几十毫秒内顺手把伸出工作区的窗口对到工作区边上
    /// （见 EnsureDockAtScreenBottom）。分三拍回读（150ms / 再过 550ms / 再过 1300ms）：
    /// 图层窗口和 Dock 条被挪了就摆回去，该停在屏幕外的窗口被挪回来了就再停回去，
    /// 最后记一笔还有没有最大化窗口伸进缩略图列那一条。
    /// </summary>
    private void ScheduleBoundsCheck()
    {
        if (_boundsCheckTimer == null)
        {
            _boundsCheckTimer = new DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(150),
            };
            _boundsCheckTimer.Tick += (_, _) =>
            {
                _boundsCheckTimer.Stop();
                try { _stage?.ReassertLayerBounds(); } catch { }
                EnsureDockAtScreenBottom();
                // 工作区一变，个别停在屏幕外的窗口会被挪回屏幕里：该在卡片列里的再停回去
                try { _stage?.ReparkStrays(); } catch { }
                // 第三拍隔得久一点：有的应用反应慢，要过一秒多才把窗口挪回屏幕里
                if (_boundsCheckRound++ < 2)
                {
                    _boundsCheckTimer.Interval = TimeSpan.FromMilliseconds(_boundsCheckRound == 1 ? 550 : 1300);
                    _boundsCheckTimer.Start();
                    return;
                }
                _boundsCheckRound = 0;
                LogMaximizedOverColumn();
            };
        }
        _boundsCheckRound = 0;
        _boundsCheckTimer.Interval = TimeSpan.FromMilliseconds(150);
        _boundsCheckTimer.Start();
    }

    /// <summary>
    /// 工作区变了以后，系统一般会自己把最大化窗口重新对到新工作区。没对上的（还伸进缩略图列那一条的）
    /// 写进日志，方便查。
    /// </summary>
    private void LogMaximizedOverColumn()
    {
        if (!_stackBarRegistered) return;
        try
        {
            var self = (uint)Environment.ProcessId;
            var screenW = Native.GetSystemMetrics(Native.SM_CXSCREEN);
            var edge = _stackBarWidth - 20;       // 最大化窗口比工作区多伸出一圈不可见的边框，留出这点余量
            Native.EnumWindows((h, _) =>
            {
                try
                {
                    if (!Native.IsWindowVisible(h) || Native.IsIconic(h)) return true;
                    Native.GetWindowThreadProcessId(h, out var pid);
                    if (pid == 0 || pid == self) return true;
                    if ((Native.GetWindowLongPtr(h, Native.GWL_STYLE).ToInt64() & 0x01000000 /*WS_MAXIMIZE*/) == 0) return true;
                    if (!Native.GetWindowRect(h, out var r) || r.Width < 200 || r.Height < 120) return true;
                    var over = _stackBarRight ? r.Right > screenW - edge : r.Left < edge;
                    if (over)
                        RunLog.AppendFly($"stackbar: maximized window still over the column pid={pid} " +
                                         $"rect={r.Left},{r.Top}-{r.Right},{r.Bottom}");
                }
                catch { /* 单个窗口读不出来不影响其它 */ }
                return true;
            }, IntPtr.Zero);
        }
        catch { /* 只是诊断 */ }
    }

    // 严格记录本次接管前后的工作区，不能用屏幕尺寸猜测第三方工具栏的占位。
    private static Native.RECT? _originalWork;
    private static string WorkPath(int pid) => Path.Combine(
        AppSettings.DataDir, $"workarea-{pid}.txt");

    private static Native.RECT? ReadWork()
    {
        var rect = new Native.RECT();
        return Native.SystemParametersInfoW(0x0030 /* SPI_GETWORKAREA */, 0, ref rect, 0) &&
               rect.Width > 0 && rect.Height > 0 ? rect : null;
    }

    private static void RememberWork()
    {
        try
        {
            if (_originalWork is not { } before || ReadWork() is not { } applied) return;
            var path = WorkPath(Environment.ProcessId);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var values = new[] { Native.GetSystemMetrics(Native.SM_CXSCREEN), Native.GetSystemMetrics(Native.SM_CYSCREEN),
                before.Left, before.Top, before.Right, before.Bottom, applied.Left, applied.Top, applied.Right, applied.Bottom };
            File.WriteAllText(path + ".tmp", string.Join(",", values));
            File.Move(path + ".tmp", path, true);
        }
        catch (Exception ex) { RunLog.AppendFly("workarea: snapshot failed " + ex.Message); }
    }

    internal static void RestoreWorkAreaIfLeaked(int? dockPid = null)
    {
        try
        {
            RestoreTaskbarStateIfLeaked(dockPid ?? Environment.ProcessId);
            var path = WorkPath(dockPid ?? Environment.ProcessId);
            if (!File.Exists(path) || ReadWork() is not { } now) return;
            var a = File.ReadAllText(path).Split(',').Select(int.Parse).ToArray();
            if (a.Length != 10 || a[0] != Native.GetSystemMetrics(Native.SM_CXSCREEN) ||
                a[1] != Native.GetSystemMetrics(Native.SM_CYSCREEN)) return;
            var before = new Native.RECT { Left = a[2], Top = a[3], Right = a[4], Bottom = a[5] };
            if (before.Width <= 0 || before.Height <= 0 || before.Left < 0 || before.Top < 0 ||
                before.Right > a[0] || before.Bottom > a[1]) return;
            if (now.Equals(before)) { File.Delete(path); return; }
            // Shell 可能已恢复部分边界。其它软件改过任一边时不覆盖。
            if ((now.Left != a[6] && now.Left != a[2]) || (now.Top != a[7] && now.Top != a[3]) ||
                (now.Right != a[8] && now.Right != a[4]) || (now.Bottom != a[9] && now.Bottom != a[5])) return;
            if (Native.SystemParametersInfoW(Native.SPI_SETWORKAREA, 0, ref before, Native.SPIF_SENDCHANGE) &&
                ReadWork() is { } actual && actual.Equals(before))
            {
                File.Delete(path);
                RunLog.AppendFly("workarea: restored and verified");
            }
            else RunLog.AppendFly("workarea: restore could not be verified");
        }
        catch (Exception ex) { RunLog.AppendFly("workarea: recovery failed " + ex.Message); }
    }

    // ---------------- 最大化也像全屏一样（2026-12-16c）----------------
    //
    // 开关打开时，前台窗口最大化铺满主屏也算"全屏"：Dock / 顶栏 / 灵动岛一起让位。
    // 普通最大化窗口本来只铺到工作区（底部让给 Dock），所以这里临时摘掉底部 Dock 与缩略图列
    // 的 AppBar，并把主屏工作区用 SPI_SETWORKAREA 放到整块显示器，窗口才真的铺满；
    // 退出最大化 / 关掉开关 / 退出程序时必须还原工作区和 AppBar。
    // 关键：只是 ShowWindow 隐藏的 Windows 任务栏，其 AppBar 仍占着底部一条（实测 70px），
    // 单靠 SPI_SETWORKAREA 会被 shell 立刻收回去；所以还要把任务栏 AppBar 状态临时置为
    // ABS_AUTOHIDE（任务栏占位变为 0），工作区才真的能放到整屏。原状态写进小文件，
    // 正常退出/恢复时还原，崩溃时由守护进程的 RestoreWorkAreaIfLeaked 兜底。
    // 工作区快照仍由 RememberWork 记录。

    private bool _maxLikeWorkExpanded;          // 已为最大化铺满临时扩过主屏工作区
    private int _taskbarStateBeforeMaxFill = -1; // 改任务栏自动隐藏前的状态；-1 = 没改过

    private static string MaxFillTaskbarStatePath(int pid) =>
        Path.Combine(AppSettings.DataDir, $"maxfill-taskbar-{pid}.txt");

    /// <summary>任务栏原状态先落盘，崩溃后守护进程才能替我们还原（不能把用户任务栏永久留在自动隐藏）。</summary>
    private void EnableTaskbarAutoHideForMaxFill()
    {
        try
        {
            var state = Taskbar.GetAppBarState();
            if ((state & Native.ABS_AUTOHIDE) != 0) return;   // 本来就是自动隐藏：不用改
            var path = MaxFillTaskbarStatePath(Environment.ProcessId);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, state.ToString());
            if (Taskbar.SetAppBarState(state | Native.ABS_AUTOHIDE))
            {
                _taskbarStateBeforeMaxFill = state;
                // 置成自动隐藏后 shell 会把（之前被 ShowWindow 藏起来的）任务栏重新显示出来；
                // 不立刻再藏掉的话，鼠标碰底边优先触发的是原生任务栏的自动隐藏弹出，Dock 反而唤不出。
                Taskbar.SetVisible(false);
            }
            else
            {
                try { File.Delete(path); } catch { }
                RunLog.AppendFly("workarea: taskbar auto-hide for max-fill failed");
            }
        }
        catch (Exception ex) { RunLog.AppendFly("workarea: taskbar auto-hide for max-fill failed " + ex.Message); }
    }

    private void RestoreTaskbarStateForMaxFill()
    {
        if (_taskbarStateBeforeMaxFill < 0) return;
        var state = _taskbarStateBeforeMaxFill;
        _taskbarStateBeforeMaxFill = -1;
        try
        {
            Taskbar.SetAppBarState(state);
            RunLog.AppendFly($"workarea: taskbar state restored ({state})");
        }
        catch (Exception ex) { RunLog.AppendFly("workarea: taskbar state restore failed " + ex.Message); }
        try { File.Delete(MaxFillTaskbarStatePath(Environment.ProcessId)); } catch { }
    }

    private static void RestoreTaskbarStateIfLeaked(int dockPid)
    {
        try
        {
            var path = MaxFillTaskbarStatePath(dockPid);
            if (!File.Exists(path)) return;
            if (int.TryParse(File.ReadAllText(path).Trim(), out var state))
            {
                Taskbar.SetAppBarState(state);
                RunLog.AppendFly($"workarea: taskbar state restored after leak ({state})");
            }
            File.Delete(path);
        }
        catch (Exception ex) { RunLog.AppendFly("workarea: taskbar state recovery failed " + ex.Message); }
    }

    /// <summary>把主屏工作区临时设成整块显示器（仅主屏；当前前台不是主屏窗口时不改）。</summary>
    private bool SetWorkAreaFullForMaxLike()
    {
        try
        {
            var mon = Native.MonitorFromWindow(Native.GetForegroundWindow(), Native.MONITOR_DEFAULTTONEAREST);
            var info = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
            if (!Native.GetMonitorInfoW(mon, ref info)) return false;
            var rect = info.rcMonitor;
            if (rect.Left != 0 || rect.Top != 0) return false;   // 系统只有主屏的工作区能这样设
            var r = rect;
            if (!Native.SystemParametersInfoW(Native.SPI_SETWORKAREA, 0, ref r, Native.SPIF_SENDCHANGE))
                return false;
            RememberWork();
            return true;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("workarea: max-fill set failed " + ex.Message);
            return false;
        }
    }

    private void ExpandMaxLikeWorkArea()
    {
        if (_maxLikeWorkExpanded) return;
        _maxLikeWorkExpanded = true;         // 先置位：注销 AppBar 触发的回调不要再登记/挪 Dock
        EnableTaskbarAutoHideForMaxFill();
        UnregisterAppBar();
        UnregisterStackAppBar();
        if (!SetWorkAreaFullForMaxLike())
        {
            RunLog.AppendFly("workarea: max-fill expand failed -> restore appbars");
            RestoreTaskbarStateForMaxFill();
            _maxLikeWorkExpanded = false;
            RegisterAppBar();
            UpdateStackAppBar();
            return;
        }
        // 扩工作区时 shell 可能把自动隐藏的任务栏再亮一下；铺满期间必须始终藏着
        Taskbar.SetVisible(false);
        RunLog.AppendFly($"workarea: expanded for maximized fill (fg={Native.GetForegroundWindow()})");
    }

    /// <summary>退出最大化/关开关：重新登记 AppBar，让 shell 把工作区收回到 Dock（和缩略图列）让出的样子。</summary>
    private void RestoreMaxLikeWorkArea()
    {
        if (!_maxLikeWorkExpanded) return;
        _maxLikeWorkExpanded = false;
        try
        {
            RestoreTaskbarStateForMaxFill();
            Taskbar.SetVisible(false);   // 还原状态后任务栏仍应保持隐藏（Dock 模式下）
            RegisterAppBar();
            UpdateStackAppBar();
            if (!_appBarRegistered && _originalWork is { } before)
            {
                // AppBar 登记失败（宿主窗口建不出来等）时的兜底：至少别把工作区留在整屏
                var r = before;
                if (Native.SystemParametersInfoW(Native.SPI_SETWORKAREA, 0, ref r, Native.SPIF_SENDCHANGE))
                    RunLog.AppendFly("workarea: restored to original (appbar unavailable)");
            }
            RunLog.AppendFly("workarea: restored after maximized fill");
        }
        catch (Exception ex) { RunLog.AppendFly("workarea: max-fill restore failed " + ex.Message); }
    }

    /// <summary>
    /// 退出程序 / 切回原生任务栏时：不再重新登记我们的 AppBar，直接把工作区还原成接管前的样子
    /// （Windows 任务栏本身的工作区留位由它自己的 AppBar 负责）。幂等。
    /// </summary>
    private void RestoreMaxLikeWorkAreaOnExit()
    {
        if (!_maxLikeWorkExpanded) return;
        _maxLikeWorkExpanded = false;
        try
        {
            RestoreTaskbarStateForMaxFill();
            if (_originalWork is { } before)
            {
                var r = before;
                if (Native.SystemParametersInfoW(Native.SPI_SETWORKAREA, 0, ref r, Native.SPIF_SENDCHANGE))
                    RunLog.AppendFly("workarea: restored before exit");
            }
        }
        catch (Exception ex) { RunLog.AppendFly("workarea: exit restore failed " + ex.Message); }
    }

    // ---------------- 全屏应用自动让位 ----------------
    //
    // 全屏视频/游戏时 Dock 是 Topmost，会盖在画面底部（实测 105px）。macOS 的做法是全屏时隐藏 Dock。
    // 这里用一条 250ms 的定时器检查前台窗口是否"真全屏"（覆盖整个显示器且无标题栏），
    // 是则 Dock 滑下去，鼠标移到屏幕底部再滑回；退出全屏立刻滑回。

    private DispatcherTimer? _fullScreenTimer;
    private bool _hiddenForFullscreen;       // 前台是全屏（或最大化铺满）应用、Dock 已滑到屏幕外
    private bool _dockRevealedInFullscreen;  // 全屏模式下鼠标触底临时唤出了 Dock
    private bool _autoSlideBusy;             // 自动让位动画进行中（防止两段叠加）

    private void StartFullScreenWatch()
    {
        _fullScreenTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _fullScreenTimer.Tick += (_, _) => CheckFullScreenApp();
        _fullScreenTimer.Start();
    }

    private void CheckFullScreenApp()
    {
        // 最大化铺满期间 Windows 任务栏被临时置成自动隐藏：shell 在切窗口/按键等时机可能又把它显示出来；
        // 每次轮询都压回去，否则鼠标碰底边会先弹出原生任务栏，盖住 / 抢走 Dock 的唤出。
        if (_maxLikeWorkExpanded && !_parkedForTaskbar && !_exiting && Taskbar.IsVisible())
        {
            Taskbar.SetVisible(false);
            RunLog.AppendFly("workarea: native taskbar reappeared during max-fill -> hide again");
        }
        if (_sliding || _exiting || _autoSlideBusy || _parkedForTaskbar) return;
        if (_desktopPanel != null || _desktopDrag.IsEnabled) return;

        var fg = Native.GetForegroundWindow();
        // 启动台开着时前台就是它自己（全屏、无标题栏）：不算"全屏应用"，
        // Dock 保持原位不动 —— 藏/回动画只会让 Dock 在启动台开关前后跳一下。
        if (_launchpad is { IsVisible: true } && fg == new WindowInteropHelper(_launchpad).Handle) return;

        var trueFull = SystemState.IsFullscreen(fg);
        // 「最大化也像全屏一样」开关打开时，最大化铺满主屏也按全屏处理
        var maxFill = AppSettings.Current.MaximizeAsFullscreen && SystemState.IsMaximizedFill(fg);
        var full = trueFull || maxFill;
        // 台前调度：真全屏时只把缩略图列那层收起来（窗口一概不动，不还原、不重排），
        // 退出全屏直接把图层放回来。以前这里是 Suspend→Disable→Resume→EnableAsync，
        // 等于每次全屏都把台前调度整个关掉再重开。
        if (_stage is { Enabled: true })
        {
            if (full) _stage.Suspend();
            else _stage.Resume();
        }
        var screenHDip = ScreenHeightDip;
        var targetTop = Math.Round(screenHDip - Height);

        if (!full)
        {
            // 退出全屏/退出最大化：把 Dock 放回来（只处理我们自己藏起来的那一次）
            if (_hiddenForFullscreen)
            {
                _hiddenForFullscreen = false;
                _dockRevealedInFullscreen = false;
                if (_maxLikeWorkExpanded)
                {
                    RunLog.AppendFly("dock: maximized-fill exited -> restore workarea");
                    RestoreMaxLikeWorkArea();
                }
                RunLog.AppendFly("dock: fullscreen exited -> dock returns");
                SlideAuto(Top, targetTop, () => PlaceAtScreenBottom());
            }
            return;
        }

        // 只有"有标题栏的普通最大化窗口在主屏"才需要把工作区临时放到整屏；
        // 真全屏窗口本身盖住整屏，副屏最大化也不该动主屏工作区。
        var wantExpand = !trueFull && maxFill && SystemState.IsOnPrimaryMonitor(fg);
        if (_hiddenForFullscreen)
        {
            if (wantExpand && !_maxLikeWorkExpanded)
            {
                ExpandMaxLikeWorkArea();
            }
            else if (!wantExpand && _maxLikeWorkExpanded)
            {
                RestoreMaxLikeWorkArea();
            }
        }

        Native.GetCursorPos(out var pt);
        var atBottom = pt.Y >= Native.GetSystemMetrics(Native.SM_CYSCREEN) - 4;

        if (!_hiddenForFullscreen)
        {
            // 刚进入全屏/最大化铺满：鼠标不在屏幕底部就让位；在底部时不抢（用户正要碰 Dock）
            if (atBottom) return;
            _hiddenForFullscreen = true;
            _dockRevealedInFullscreen = false;
            if (wantExpand) ExpandMaxLikeWorkArea();
            RunLog.AppendFly($"dock: fullscreen-like app -> hide (fg={fg}, trueFull={trueFull}, maxFill={maxFill})");
            SlideAuto(Top, screenHDip);
            return;
        }

        // 已让位：鼠标移到屏幕底边唤出 Dock；离开 Dock 且不在底部时重新滑下去
        if (atBottom && !_dockRevealedInFullscreen)
        {
            _dockRevealedInFullscreen = true;
            RunLog.AppendFly("dock: fullscreen reveal (cursor at bottom)");
            SlideAuto(Top, targetTop);
        }
        else if (_dockRevealedInFullscreen && !atBottom && _mouseX == null)
        {
            _dockRevealedInFullscreen = false;
            RunLog.AppendFly("dock: fullscreen hide again (cursor left dock)");
            SlideAuto(Top, screenHDip);
        }
    }

    /// <summary>自动让位用的滑动：不碰 _sliding（那个是启动/退出序列的状态），自己防叠加。</summary>
    private void SlideAuto(double fromTop, double toTop, Action? done = null)
    {
        if (Math.Abs(fromTop - toTop) < 0.5)
        {
            try { Top = toTop; } catch { }
            done?.Invoke();
            return;
        }
        _autoSlideBusy = true;
        AnimateSlide(this, fromTop, toTop, 220, () =>
        {
            _autoSlideBusy = false;
            done?.Invoke();
        });
    }

    // ---------------- 应用条目 ----------------

    /// <summary>
    /// 为运行中的新应用腾位置：只挤"最右边的运行中应用"，**绝不挤固定项** ——
    /// 挤掉固定项会让整排固定图标左移一个槽，正是用户反馈的"切桌面/开关应用时图标乱跳"。
    /// 挤掉的 exe 记进 _evictedExe：它的窗口还在时不反复来回（否则每轮都会"挤掉 ChatGPT 加进 notepad"
    /// 地抖个不停，日志里就是一串 room full）。
    /// </summary>
    private bool MakeRoom()
    {
        if (_entries.Count < MaxEntries) return true;
        var victim = _entries.LastOrDefault(e => e.Dynamic && !e.Pinned && !e.IsTrash && !e.IsLaunchpad);
        if (victim == null) return false;
        if (!string.IsNullOrEmpty(victim.ExePath)) _evictedExe.Add(victim.ExePath!);
        RunLog.AppendFly($"dock: room full, drop {victim.Name} (不挤固定项)");
        _entries.Remove(victim);
        return true;
    }

    /// <summary>给动态项分配"第一次出现"的序号（同一个 exe 永远用同一个序号）。</summary>
    private long OrderFor(string exePath)
    {
        if (_exeSeenOrder.TryGetValue(exePath, out var seq)) return seq;
        seq = ++_exeSeq;
        _exeSeenOrder[exePath] = seq;
        return seq;
    }

    /// <summary>
    /// 动态项插到"固定区之后、废纸篓之前"，并按 Order 递增排好：
    /// 应用退出再启动、切桌面来回都会回到原来的相对位置，不会一直往右挪。
    /// </summary>
    private void InsertDynamic(DockEntry entry)
    {
        var insertAt = _entries.Count;
        for (var i = _entries.Count - 1; i >= 0; i--)
        {
            var e = _entries[i];
            if (e.IsTrash || e.IsDesktop || e.IsTempFile) { insertAt = i; continue; }
            if (!e.Dynamic) break;                        // 固定区结束，插入点就在这里
            if (!e.Pinned && e.Order < entry.Order) break; // 已按序号排好
            insertAt = i;
        }
        _entries.Insert(insertAt, entry);
    }

    private ImageSource? IconFor(string path)
    {
        // 图标缓存已收敛到 Shortcuts 共享一份（Dock/启动台/顶栏原先各存一份 256px）。
        return Shortcuts.IconForPathCached(path);
    }

    /// <summary>
    /// 把"同一个应用的窗口"变成运行中的条目。python 脚本应用（窗口带 Script）按脚本认：
    /// 名字取脚本名，启动用"解释器 + 参数"，图标用解释器的（IconFor 里面会换算）。
    /// <paramref name="icon"/> 由调用方决定：启动时要同步取，刷新时只拿缓存里现成的。
    /// </summary>
    private DockEntry CreateDynamicEntry(IGrouping<string, AppWindow> g, ImageSource? icon)
    {
        var first = g.First();
        var script = first.Script;
        var entry = new DockEntry
        {
            Name = script != null
                ? ScriptHost.DisplayName(first.ExePath,
                    g.Select(w => w.Title).FirstOrDefault(t => !string.IsNullOrWhiteSpace(t)))
                : Path.GetFileNameWithoutExtension(first.ExePath),
            ExePath = first.ExePath,
            LaunchTarget = script?.Exe ?? first.ExePath,
            LaunchArgs = script?.Args,
            WorkDir = script?.WorkDir,
            HostExe = script?.Exe,
            Icon = icon,
            Dynamic = true,
            Order = OrderFor(first.ExePath)
        };
        entry.Windows.AddRange(g);
        return entry;
    }

    /// <summary>
    /// 脚本叫 app.py / main.py 时名字取窗口标题。窗口刚出现那一下可能还没标题（先建窗、再设标题），
    /// 所以条目刚建出来那几轮刷新都补一次；一旦有了正经名字就不再跟着标题变（标题会随时变，名字不能跟着跳）。
    /// </summary>
    private static void RefreshScriptName(DockEntry e)
    {
        var stem = Path.GetFileNameWithoutExtension(e.ExePath);
        if (!ScriptHost.IsGenericName(stem) || !string.Equals(e.Name, stem, StringComparison.OrdinalIgnoreCase)) return;
        var title = e.Windows.Select(w => w.Title.Trim()).FirstOrDefault(t => t.Length > 0);
        if (title != null) e.Name = ScriptHost.DisplayName(e.ExePath!, title);
    }

    private void BuildFromScratch()
    {
        _entries.Clear();
        // 启动台固定在最左边（不参与拖拽排序，也不写进 dock.json）
        _entries.Add(new DockEntry
        {
            Name = "启动台",
            IsLaunchpad = true,
            Icon = BuildLaunchpadIcon()
        });
        var pinned = Shortcuts.LoadPinned(MaxPinned);
        var windows = RunningApps.Enumerate(_hwnd);
        var used = new HashSet<IntPtr>();

        foreach (var p in pinned)
        {
            // 文件固定项（复制来的文件右键固定下来的）：没有窗口要匹配，点击直接打开文件本身
            if (p.IsFileItem)
            {
                _entries.Add(new DockEntry
                {
                    Name = p.Name,
                    ExePath = p.ShortcutPath,
                    LaunchTarget = p.ShortcutPath,
                    Icon = p.Icon,
                    Pinned = true,
                    IsFileItem = true
                });
                continue;
            }
            var identity = p.TargetExe == null ? null : Shortcuts.WindowIdentity(p.TargetExe);
            var mapped = identity != p.TargetExe;
            var entry = new DockEntry
            {
                Name = p.Name,
                ExePath = identity,
                LauncherExe = mapped ? p.TargetExe : null,
                LaunchTarget = p.ShortcutPath,
                LaunchArgs = p.Args,
                WorkDir = p.WorkDir,
                HostExe = mapped ? identity : p.ProcessExe,
                Icon = p.Icon,
                Pinned = true
            };
            if (p.TargetExe != null)
            {
                foreach (var w in windows.Where(w =>
                             string.Equals(w.ExePath, identity, StringComparison.OrdinalIgnoreCase)))
                {
                    entry.Windows.Add(w);
                    used.Add(w.Hwnd);
                }
            }
            _entries.Add(entry);
        }

        foreach (var g in windows.Where(w => !used.Contains(w.Hwnd) && !_hiddenExe.Contains(w.ExePath))
                     .GroupBy(w => w.ExePath, StringComparer.OrdinalIgnoreCase))
        {
            if (!MakeRoom()) break;
            var entry = CreateDynamicEntry(g, IconFor(g.First().ExePath));
            _entries.Add(entry);

            // 从启动台拉起的新应用：等 Dock 把图标行重建出来再弹一下
            if (_launchPending.Remove(g.First().ExePath))
            {
                var added = entry;
                var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(260) };
                t.Tick += (_, _) =>
                {
                    t.Stop();
                    try { StartLaunchBounce(added); } catch { /* 弹跳失败不影响启动 */ }
                };
                t.Start();
            }
        }

        // 废纸篓固定在最右边（用户要求：Dock 右侧常驻，拖任意文件进去 = 进系统回收站）
        _entries.Add(new DockEntry { Name = "废纸篓", IsTrash = true });
        if (_desktopEntry != null) _entries.Insert(_entries.Count - 1, _desktopEntry);

        // 启动台图标预热：等 Dock 启动动画走完再慢慢抓，用户点启动台时就不用等图标了。
        // 顺手把应用列表也扫好（那次扫描 150ms，放这里比放在点击路径上好得多）。
        var warm = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        warm.Tick += async (_, _) =>
        {
            warm.Stop();
            // 跳转列表索引：扫一遍系统里所有 .customDestinations-ms（约两千个文件），
            // 不预热的话第一次右键要现扫，会卡一下。幂等，重复调没关系。
            JumpLists.StartIndex();
            // 图标预热（虚拟桌面）：把所有桌面上应用的图标先提取好。
            // 不预热的话，第一次切到某个桌面时要在"先算后搬"里现提取图标（几十毫秒一个），
            // 必然超过限时 → 退化成先搬后算 → 用户又能看到图标跳动。
            // 图标缓存现在在 Shortcuts 里共享一份且自带锁，工作线程直接调即可，不用再回 UI 线程合并。
            _ = Task.Run(() =>
            {
                try
                {
                    var warmed = 0;
                    foreach (var exe in RunningApps.AllWindowExes(_hwnd))
                    {
                        if (Shortcuts.TryGetCachedIcon(exe, out _)) continue;
                        Shortcuts.IconForPathCached(exe);
                        warmed++;
                    }
                    if (warmed > 0)
                        RunLog.AppendFly($"apps: 图标预热 {warmed} 个（所有桌面）");
                }
                catch
                {
                    // 预热失败不影响切桌面：那一轮只是慢一点
                }
            });
            try
            {
                // AppsFolder 枚举一次要 300ms+：先在后台把缓存填好，回到 UI 线程时
                // CollectLaunchpadApps 里那步就是命中缓存（0 成本），不会卡住渲染。
                await Task.Run(() => { try { AppsFolder.Apps(); } catch { /* 枚举失败就只用 .lnk */ } });
                var apps = await Task.Run(CollectLaunchpadApps);
                if (_exiting || !IsLoaded) return;
                _launchpadApps = apps;
                _launchpadAppsAt = Environment.TickCount64;
                LaunchpadWindow.Prewarm(apps.Take(16));
                // 只预热轻量数据。首次打开时再创建全屏窗口，避免空闲时分配全屏渲染面。
                if (_launchpad == null && !_exiting && _mouseX == null)
                {
                    var (x, y, w, h) = PrimaryMonitorRectPx();
                    LaunchpadWindow.PrewarmBackdrop(x, y, w, h);
                }
            }
            catch
            {
                // 预热失败不影响使用
            }
        };
        warm.Start();

        // 启动台模糊背景：抓一次 4K 桌面要 120ms（实测 stretch 76ms + blur 40ms），绝不能放在点击路径上。
        // 启动台没开、也没在拖拽时每 45 秒在后台抓一张，打开时直接命中缓存。
        var backdropWarm = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(45) };
        backdropWarm.Tick += (_, _) =>
        {
            PruneThumbCache();
            if (_launchpad is { IsVisible: true }) return;                      // 启动台盖着屏，抓到的是它自己
            if (_dragging || _dragArmed || _busyRestoring || _busyMinAnim) return;  // 动画中画面不是"桌面"
            // 光标在 Dock 上/附近也跳过：4K BitBlt 走的是 DWM 合成管线，和波浪的 vsync 渲染撞车
            // 就是"总是卡一下"的来源（18:15:09 实测一次抓屏 = maxGap 117ms + 3 个 hitch）。
            if (_mouseX != null || CursorOverDock(out _)) return;
            var (x, y, w, h) = PrimaryMonitorRectPx();
            LaunchpadWindow.PrewarmBackdrop(x, y, w, h);
        };
        backdropWarm.Start();
    }

    /// <summary>
    /// 同步一次运行状态：只更新窗口集合与运行点，条目结构变了才重建图标行。
    /// 窗口枚举、进程路径查询、图标提取都是同步系统调用，放在 UI 线程会把渲染帧顶成
    /// 60ms 的尖峰，所以整体丢到工作线程。
    /// instant=true 用于"切虚拟桌面"：Dock 此刻还在旧桌面、用户看不见，
    /// 新增/删除一律不走淡入淡出（否则搬过去的第一帧会看到图标在变）。
    /// </summary>
    private void RefreshRunning()
    {
        // 顺手维护"被叉掉"名单：窗口被销毁 / HWND 被复用 / 用户自己还原回屏幕，都要在这里被看到。
        // 不能只挂在预览路径上——用户还原窗口那一刻预览通常没开着，只靠悬停采样就永远判定不到"他已还原"，
        // 那条排除会一直压到重启 Dock（表现：还原再最小化，卡片还是不出现）。
        PrunePreviewDismissed();
        // 顺手回收过期/超量的窗口快照：纯删缓存，不碰任何画面逻辑。
        RunningApps.PruneSnapshots();
        RunningApps.PruneVisibleRects();
        _ = RefreshRunningCore(instant: false);
    }

    internal static bool ShouldDeferEmptyScan(bool switching,int count,bool haveWindows) =>
        switching && count == 0 && haveWindows;

    private async Task RefreshRunningCore(bool instant)
    {
        _desktopScanWasEmpty = false;
        if (_refreshing)
        {
            // 正在刷新：记下来，等这一轮结束再补一次（切桌面不能被挡掉）
            if (instant) _pendingInstantRefresh = true;
            return;
        }
        _refreshing = true;
        try
        {
            var exclude = _hwnd;
            // 前台窗口快照 = 对整个窗口做一次屏幕 BitBlt（4K 全屏窗口约 30MB）。它虽然在工作线程里跑，
            // 但屏幕 BitBlt 要让 DWM 现出一份桌面拷贝，期间整个桌面的合成都会被拖住——
            // 每 1.5s 一次，正好撞上悬停 Dock 时的波浪动画，就是那种"隔一会儿卡一下"。
            // 所以只在 Dock 完全空闲（没悬停、没任何动画）时才抓；悬停期间跳过，下一个空闲周期补上。
            var allowSnapshot = _mouseX == null && !(_gpu?.State.Moving ?? false)
                                && !_animLayerBusy && !_busyMinAnim && !_busyRestoring;
            var sw = Stopwatch.StartNew();
            var windows = await Task.Run(() =>
            {
                if (allowSnapshot) RunningApps.RefreshForegroundSnapshot(exclude);
                var list = RunningApps.Enumerate(exclude);
                // 空闲时每轮给一个可见窗口预存缩略图：之后它被最小化，悬停预览手里就有张真画面。
                // 2026-12-01 先停掉观察：用户反馈"偶尔点最小化没反应"，这套 PrintWindow 会打断目标窗口的消息循环，
                // 而且取图已经改走 DWM（CaptureViaDwm），它不是必需品。确认无副作用后再删代码。
                if (allowSnapshot && RunningApps.EnableLiveThumbPolling)
                    RunningApps.RefreshLiveThumbs(list.Where(w => !w.Minimized).Select(w => w.Hwnd).ToList());
                return list;
            });
            if (instant)
            {
                var since = VirtualDesktop.LastSwitchEventTick == 0
                    ? -1
                    : Environment.TickCount64 - VirtualDesktop.LastSwitchEventTick;
                RunLog.AppendFly($"dock: 切桌面扫描 {sw.ElapsedMilliseconds}ms（{windows.Count} 窗口，距cloak事件 {since}ms）");
            }

            // 图标一律"先提交、后台补"：提取一个图标要几十上百毫秒，18 个就是 4 秒
            // （实测切桌面 4325ms 就是这么来的）。这里只登记缺图标的 exe，提交完再后台补，
            // 补好后就地换 Image.Source —— 不重建整排，图标不会"重新出现"。
            var missingExes = windows.Select(w => w.ExePath)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(p => !Shortcuts.TryGetCachedIcon(p, out _))
                .ToList();
            if (missingExes.Count > 0) _ = FillIconsAsync(missingExes);

            var knownExe = new HashSet<string>(
                _entries.Where(x => !string.IsNullOrEmpty(x.ExePath)).Select(x => x.ExePath!),
                StringComparer.OrdinalIgnoreCase);

            var nowMs = _clock.Elapsed.TotalMilliseconds;
            var instantNow = instant || _desktopSwitchInstant || nowMs < _instantUntilMs;
            // 空结果保护：切桌面那一轮如果枚举出 0 个窗口、而 Dock 上还有动态图标，说明"还没结算完"
            // （DWM 尚未解除新桌面窗口的遮蔽）。这时提交会把 Dock 清空，然后得等下一轮才补回来 ——
            // 实测就是这样"第一次快、后面变空又变慢"。宁可这次不提交，等 uncloak 事件带来的下一次刷新。
            if (ShouldDeferEmptyScan(instantNow, windows.Count, _entries.Any(e => e.Dynamic || e.Windows.Count != 0)))
            {
                _desktopScanWasEmpty = true;
                RunLog.AppendFly($"dock: 切桌面枚举为空（遮蔽未解除 / 被桌面过滤 {RunningApps.LastDesktopSkipped} 个），跳过这次提交");
                return;
            }

            if (_dragging || _dragArmed) { if (instantNow) _desktopSweep = true; return; }
            var runningChanged = false;
            foreach (var e in _entries)
            {
                if (_fadingOut.Contains(e) || _pendingRemove.Contains(e) || _collapsing.Contains(e)) continue;   // 正在淡出/收拢/待删：不再更新
                if (e.IsFileItem) continue;   // 文件项没有窗口身份：不参与窗口匹配/运行点/去抖（否则会被当成"退出的应用"撤掉或点亮运行点）
                var wasRunning = e.Running;
                e.Windows = string.IsNullOrEmpty(e.ExePath)
                    ? new List<AppWindow>()
                    : windows.Where(w => string.Equals(w.ExePath, e.ExePath, StringComparison.OrdinalIgnoreCase)).ToList();
                if (e.IsScriptApp) RefreshScriptName(e);
                if (e.Running != wasRunning) runningChanged = true;
                // 去抖：窗口枚举本身有抖动（标题暂时为空、窗口正在改尺寸、应用切到托盘），
                // 漏一次就删条目会让图标"闪一下消失、再出现在别的位置"。
                // 判多久没看到：按**时间**，不按刷新次数 —— 次数阈值会随轮询周期一起漂（4s 兜底 × 3 = 十几秒）。
                if (e.Running)
                {
                    e.MissingTicks = 0;
                    e.MissingSinceMs = 0;
                }
                else
                {
                    e.MissingTicks++;
                    if (e.MissingSinceMs <= 0) e.MissingSinceMs = (long)nowMs;
                }
            }

            // 名额满被挤掉的应用：窗口都没了才把"不再抢名额"的记号清掉（它以后重新开就该再出现）
            if (_evictedExe.Count > 0)
            {
                var alive = new HashSet<string>(windows.Select(w => w.ExePath), StringComparer.OrdinalIgnoreCase);
                _evictedExe.RemoveWhere(e => !alive.Contains(e));
            }

            // 启动弹跳：应用窗口出现就停；4 秒还没出来也停（避免无限跳）
            if (_launchBounceAt.Count > 0)
            {
                foreach (var kv in _launchBounceAt.ToList())
                {
                    if (kv.Key.Running || nowMs - kv.Value > 4000)
                        StopLaunchBounce(kv.Key);
                }
            }

            var newGroups = windows.Where(w => !knownExe.Contains(w.ExePath) && !_hiddenExe.Contains(w.ExePath) &&
                                               !_evictedExe.Contains(w.ExePath))
                .GroupBy(w => w.ExePath, StringComparer.OrdinalIgnoreCase)
                .ToList();
            // 切虚拟桌面：当前桌面上看不到的动态项立刻撤（这不是抖动，是确定的事实），
            // 不等 700ms 去抖 —— 用户要的是"切过去就已经是新桌面的样子"。
            // Dock 自己还没搬过去也说明刚切过桌面，同样按"扫一遍"处理。
            if (!VirtualDesktop.SelfOnCurrentDesktop()) _desktopSweep = true;
            // 切桌面后的 800ms 窗口期里，连"补扫"也按一次性替换处理：
            // 否则补扫发现的新图标会走淡入，观感就是"切回来时图标重新加载"。
            var sweep = _desktopSweep || instantNow;
            _desktopSweep = false;
            var removed = _entries
                .Where(x => x.Dynamic && !x.Pinned && !_fadingOut.Contains(x) && !_pendingRemove.Contains(x) &&
                            !_collapsing.Contains(x) &&      // 收拢动画自己会收尾：这里再删会让它瞬间弹走
                            // 切桌面（sweep）仍立即撤本桌面看不到的条目；普通路径下进程还活着（托盘后台）就留图标，
                            // 否则没图标就没法在 Dock 上右键退出它。进程真退了下一轮自然撤走。
                            !x.Running && (sweep || (nowMs - x.MissingSinceMs >= MissingGraceMs && !HasAliveProcess(x))))
                .ToList();

            // 运行小点跟着 Running 状态走：场景快照里带 Running 字段，交给 PublishScene 发布
            // （渲染线程按场景画点，这边不用逐个改可视性）。

            if (newGroups.Count > 0 || removed.Count > 0)
            {
                var added = new List<DockEntry>();
                foreach (var g in newGroups)
                {
                    if (_entries.Count >= MaxEntries && !MakeRoom()) break;
                    var entry = CreateDynamicEntry(g,
                        Shortcuts.TryGetCachedIcon(g.First().ExePath, out var icon) ? icon : null);
                    // 按"第一次出现"的序号插到固定区之后：应用回来还是原来的槽位，不会一直往右挪
                    InsertDynamic(entry);
                    added.Add(entry);
                }
                EnsureTrashLast();
                // 只为新增图标建视觉对象：整排 RebuildVisuals 会清掉全部图标纹理再逐个重传，
                // 用户看到的就是"整个 Dock 刷新一下、图标逐个弹出"。尺寸真被压小时，
                // LayoutVisuals 里的 EnsureMetrics 会自己走一次全量重建。
                AddVisualsFor(added);
                LayoutVisuals();
                // 切桌面这一轮（不管是不是 instant 调用）一律"一次性替换"：
                // 逐条淡出会让每个图标各触发一次重建，用户看到的是"图标一个一个变少"。
                if (instantNow)
                {
                    foreach (var r in removed) _entries.Remove(r);
                    if (_entries.Count != _visuals.Count) { RebuildVisuals(); LayoutVisuals(); }
                    RunLog.AppendFly($"dock: 切桌面瞬时提交 +{added.Count} -{removed.Count}");
                    return;
                }
                // 应用第一次出现在 Dock：像 macOS 那样跳两下（ga 新启动）
                foreach (var e in added)
                {
                    FadeInEntry(e);
                    BounceEntry(e, 2);
                }
                // 退出的应用淡出后再删：整排不跟着平移，只让这一个变淡消失
                foreach (var r in removed) FadeOutAndRemove(r);
                return;
            }

            // 运行点（白点）由场景里的 Running 字段决定：条目结构没变时也要把新状态推给
            // 渲染线程，否则应用退出后白点会一直亮着（用户看到"退出了白点还在"）。
            if (runningChanged) PublishScene();

            // 安全网：某段动画中断会让那个窗口的系统过渡一直停在关闭状态，
            // 表现成"它以后最大化/还原没有动画、直接闪一下变"——不能让 Dock 留下这种影响。
            RecoverLeakedTransitions();

            // 兜底：AppBar 注册/工作区变化后 shell 可能把 Dock 窗口挪到工作区底边，
            // 每个刷新周期检查一次位置（只有真的偏了才动，静止时零开销）。
            EnsureDockAtScreenBottom();
        }
        catch
        {
            // 刷新失败保持现状，下个周期再试
        }
        finally
        {
            _refreshing = false;
            if (_pendingInstantRefresh)
            {
                // 切桌面时正好撞上普通刷新：补一次瞬时提交，别让用户看到旧列表
                _pendingInstantRefresh = false;
                _ = Dispatcher.BeginInvoke(new Action(() => _ = RefreshRunningCore(instant: true)),
                    DispatcherPriority.Send);
            }
        }
    }

    // ---------------- 事件驱动的运行状态刷新 ----------------
    //
    // 以前是 1.5s 轮询：应用开关、切虚拟桌面之后，图标和运行小点最多要 1.5 秒才跟上。
    // 现在挂 WinEvent：顶层窗口创建/销毁/显示/隐藏 + 前台切换 + 最小化/还原都会立刻来一发，
    // 150ms 内的事件合并成一次 RefreshRunning（应用启动时会连发好几个事件，不合并就是白扫好几次窗口）。
    // 4s 的 _refreshTimer 保留为兜底（漏事件、缩略图预热、被 shell 挪走的位置校正）。

    private void InstallAppsHook()
    {
        _appsProc = (_, evt, hwnd, idObject, idChild, _, _) =>
        {
            if (hwnd == IntPtr.Zero) return;
            if (idObject != 0 || idChild != 0) return;   // OBJID_WINDOW=0：只看顶层窗口本身
            // 最近一个别的前台窗口（这条钩子带 SKIPOWNPROCESS，不会记到 Dock 自己）
            if (evt == Native.EVENT_SYSTEM_FOREGROUND) _lastExternalForeground = hwnd;
            if (evt is 0x000A or 0x000B) // EVENT_SYSTEM_MOVESIZESTART / MOVESIZEEND
                Dispatcher.BeginInvoke(new Action(() => _stage?.OnTileMove(hwnd, evt == 0x000A)));
            // 台前调度：新窗口一出现就立刻通知它（别等 150ms 合并刷新后的 300ms 轮询）——
            // 晚一步就是"窗口先在桌面上闪一下，然后再被挪上舞台"。
            if (evt == Native.EVENT_OBJECT_CREATE || evt == Native.EVENT_OBJECT_SHOW ||
                evt == Native.EVENT_SYSTEM_FOREGROUND)
                try { _stage?.OnWindowAppeared(); } catch { /* 通知失败不影响 Dock 刷新 */ }
            ScheduleAppsRefresh();
        };
        _appsHook = Native.SetWinEventHook(Native.EVENT_OBJECT_CREATE, Native.EVENT_OBJECT_HIDE,
            IntPtr.Zero, _appsProc, 0, 0, Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);
        _appsSystemHook = Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_MINIMIZEEND,
            IntPtr.Zero, _appsProc, 0, 0, Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);
        // 台前调度：前台切到堆叠里的某一组时，把它切上舞台（macOS 台前调度的行为）
        _stageProc = (_, _, hwnd, idObject, idChild, _, _) =>
        {
            if (hwnd == IntPtr.Zero || idObject != 0 || idChild != 0) return;
            Dispatcher.BeginInvoke(new Action(() => { RememberForeground(hwnd); _stage?.OnForeground(hwnd); }));
        };
        _stageHook = Native.SetWinEventHook(Native.EVENT_SYSTEM_FOREGROUND, Native.EVENT_SYSTEM_FOREGROUND,
            IntPtr.Zero, _stageProc, 0, 0, Native.WINEVENT_OUTOFCONTEXT | Native.WINEVENT_SKIPOWNPROCESS);
        RunLog.AppendFly($"apps: event hooks object=0x{_appsHook} system=0x{_appsSystemHook}");
    }

    private void ScheduleAppsRefresh()
    {
        if (_exiting) return;
        if (_appsDebounce == null)
        {
            _appsDebounce = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(150)
            };
            _appsDebounce.Tick += (_, _) =>
            {
                _appsDebounce?.Stop();
                if (_exiting) return;
                RefreshRunning();
            };
        }
        if (_appsDebounce.IsEnabled) return;   // 这个窗口期里已经排了一次：合并掉
        _appsDebounce.Start();
    }

    // ---------------- 视觉 ----------------

    private readonly HashSet<string> _iconFilling = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 后台补齐缺失图标：提取完合并进共享图标缓存，然后【就地】换掉已显示图标的 Image.Source。
    /// 不重建整排 —— 重建会让图标"重新出现"，切桌面时尤其明显。
    /// </summary>
    private async Task FillIconsAsync(List<string> exes)
    {
        List<string> todo;
        lock (_iconFilling)
        {
            todo = exes.Where(e => !_iconFilling.Contains(e)).ToList();
            foreach (var e in todo) _iconFilling.Add(e);
        }
        if (todo.Count == 0) return;

        try
        {
            // IconForPathCached 提取完直接写进共享缓存，别的面板（启动台/顶栏）也能命中。
            await Task.Run(() =>
            {
                foreach (var exe in todo)
                {
                    try { Shortcuts.IconForPathCached(exe); } catch { /* 提取失败就留空，下次再试 */ }
                }
            });
        }
        catch
        {
            // 提取失败就别留占位，下次再试
        }
        finally
        {
            lock (_iconFilling) foreach (var e in todo) _iconFilling.Remove(e);
        }

        // 图标晚到：就地换纹理上传（key 不变），不重建整排
        var gpu = _gpu;
        if (gpu == null) return;
        foreach (var v in _visuals)
        {
            if (string.IsNullOrEmpty(v.Entry.ExePath)) continue;
            if (v.Entry.Icon is BitmapSource) continue;                 // 早就有图标了
            if (!Shortcuts.TryGetCachedIcon(v.Entry.ExePath!, out var late) || late is not BitmapSource bmp) continue;
            v.Entry.Icon = late;
            var src = PrepareIcon(bmp);
            if (src is BitmapSource s) gpu.UploadTexture(GpuKeyFor(v.Entry), s);
        }
    }

    /// <summary>
    /// 用户切了虚拟桌面（信号来自其它应用的 cloak 事件 + 注册表当前桌面变化）。
    /// Dock 现在全桌面可见、不需要搬，只要把列表立刻换成新桌面的 —— 且不带淡入淡出。
    /// </summary>
    private void OnExternalDesktopSwitch()
    {
        if (_exiting || !IsLoaded) return;
        CloseDesktopOverlays();
        _desktopSweep = true;
        _desktopSwitchInstant = true;
        _instantUntilMs = _clock.Elapsed.TotalMilliseconds + 800;
        // 预筛收拢：切换信号一到就逐个核对每个图标所属的桌面 GUID，别的桌面的图标立刻
        // 开始"往当中收拢"退场（不等全量枚举——枚举要等 DWM 解除遮蔽，实测 570ms+，
        // 那段时间旧图标一直裸露，等枚举成功又是瞬间弹走 = 用户看到的"闪一遍再消失"）。
        PrecollapseForeignEntries();
        _ = Dispatcher.BeginInvoke(new Action(() => _ = ApplyDesktopSwitchAsync()), DispatcherPriority.Send);
    }

    /// <summary>
    /// 切桌面信号一到就预筛：逐个核对 Dock 图标的窗口属于哪个桌面（只查桌面 id，不受 DWM 遮蔽影响，
    /// 全量枚举等不到的过渡期它照样能答），别的桌面的图标立即启动"往当中收拢"退场（340ms）。
    /// 不等全量枚举——枚举要等遮蔽解除（实测 570ms+），那段时间旧图标一直裸露，
    /// 枚举成功那一刻又瞬间弹走，就是用户看到的"先闪一遍再消失"。
    /// 查不到当前桌面 GUID 就整体跳过（退回枚举结算的老路径，不会误删）。
    /// </summary>
    private void PrecollapseForeignEntries()
    {
        if (_exiting || !IsLoaded) return;
        // 只用"本次切换已确认"的目标桌面（注册表已更新且和旧桌面不同）。没确认时绝不能拿
        // 旧 GUID 筛——那会把新桌面的图标误收掉；此时退回枚举结算的老路径（慢但不会错）。
        if (!VirtualDesktop.TryGetSwitchTargetDesktop(out var cur)) return;
        var gpu = _gpu;
        if (gpu == null) return;

        var targets = new List<DockEntry>();
        foreach (var e in _entries)
        {
            if (!e.Dynamic || e.Pinned || _collapsing.Contains(e) || _fadingOut.Contains(e)) continue;
            if (e.Windows.Count == 0) continue;
            // 同一应用在两个桌面都开了窗：只要有一个窗口在新桌面就保留（只收"整个应用都搬走了"的）
            var anyHere = false;
            foreach (var w in e.Windows)
                if (VirtualDesktop.IsWindowOnDesktopId(w.Hwnd, cur)) { anyHere = true; break; }
            if (!anyHere) targets.Add(e);
        }
        if (targets.Count == 0) return;

        RunLog.AppendFly($"dock: 预筛收拢 {targets.Count} 个别桌面图标 (vdesk {cur.ToString("N").Substring(0, 8)})");
        foreach (var e in targets)
        {
            _collapsing.Add(e);
            gpu.CollapseToCenter(GpuKeyFor(e), () =>
            {
                _collapsing.Remove(e);
                _pendingRemove.Add(e);
                // 排到同一拍统一处理：这一批收拢完的图标一次性撤，幸存图标一起平滑滑位
                FlushPendingRemoves();
            });
        }
    }

    /// <summary>
    /// Dock 被 DWM cloak = 用户切走了桌面（EVENT_OBJECT_CLOAKED 0x8017，实测在切换瞬间到达）。
    /// 此刻 Dock 还在旧桌面、用户看不见，正好"先算后搬"：先把新桌面的列表无动画提交，
    /// 再由 VirtualDesktop 把 Dock/顶栏搬过去 —— 用户看到的第一帧就是正确内容。
    /// </summary>
    private void OnVirtualDesktopCloaked()
    {
        if (_exiting || !IsLoaded) return;
        _desktopSweep = true;
        _desktopSwitchInstant = true;
        // 切桌面后 800ms 内：所有刷新都按"一次性替换"处理（含 follow-up 的补扫），
        // 否则补扫时新增的图标会走淡入，观感就是"图标重新加载"。
        _instantUntilMs = _clock.Elapsed.TotalMilliseconds + 800;
        // 同一个切换信号：能确认到新桌面 GUID 就先把别桌面图标收拢起来（不等枚举）
        PrecollapseForeignEntries();
        _ = Dispatcher.BeginInvoke(new Action(() => _ = ApplyDesktopSwitchAsync()),
            DispatcherPriority.Send);
    }

    /// <summary>
    /// 切换事务里的"先算"：同步枚举（cloak 过滤此刻已即时生效）+ 无动画一次性提交。
    /// 必须先于"搬窗口"完成，否则搬过去的第一帧还是旧列表（用户看到的跳动）。
    /// </summary>
    private async Task ApplyDesktopSwitchAsync()
    {
        if (_exiting || !IsLoaded) return;
        _desktopSwitchInstant = true;
        // 台前调度跟着桌面走：只显示当前桌面的窗口；当前桌面没有窗口就隐藏整个界面。
        // 注意这里不能等枚举结果——DWM 解除遮蔽有延迟，台前调度自己会重试（见 OnDesktopSwitched）。
        _stage?.OnDesktopSwitched();
        try
        {
            // 正有一轮普通刷新在跑（工作线程枚举中）：等它结束再提交，最多等 120ms，
            // 不能直接返回 —— 直接返回等于跳过"先算"，Dock 会先带着旧列表搬过去。
            for (var i = 0; i < 12 && _refreshing; i++) await Task.Delay(10);
            _pendingInstantRefresh = false;

            // 切桌面这一轮最多试 4 次：DWM 解除遮蔽有几十到几百毫秒延迟，扫早了会算出 0 个应用
            //（实测 13:57:11 连续两次为空，Dock 就停在旧图标上了）。空就 40ms 再来一次，成功即提交。
            // 全部为空就保持现状（不清空）—— 宁可旧图标多停留一会儿，也不能把 Dock 删空。
            for (var attempt = 0; attempt < 4; attempt++)
            {
                await RefreshRunningCore(instant: true);
                if (!_desktopScanWasEmpty) break;
                if (attempt == 3) break;
                RunLog.AppendFly($"dock: 切桌面扫描为空，40ms 后重试（第 {attempt + 2}/4 次）");
                await Task.Delay(40);
            }
        }
        finally
        {
            _desktopSwitchInstant = false;
            // instant 提交时故意跳过了图标提取：这里补一轮普通刷新把图标填上（160ms 后，
            // 那时 Dock 已经在新桌面上，更新图标不会引起整排移动）
            ScheduleAppsRefresh();
            // 兜底：600ms 后再刷一次。切桌面瞬间 DWM 遮蔽/注册表都可能还没稳定，
            // 那一次判断用的是稳定的状态（非过渡期的 GUID 比较），结果必然正确。
            _ = SettleAfterSwitchAsync();
        }
    }

    /// <summary>切桌面 600ms 后的兜底刷新：只在前几次没算准时起作用，算准了就是一次空转。</summary>
    private async Task SettleAfterSwitchAsync()
    {
        try
        {
            await Task.Delay(600);
            if (_exiting || !IsLoaded) return;
            await RefreshRunningCore(instant: true);
        }
        catch
        {
            // 兜底失败保持现状，4 秒轮询还会再试
        }
    }

    /// <summary>
    /// 窗口已经搬到新桌面之后：再确认一次列表。
    /// 万一 BeforeFollow 超时（先搬后算），这里立刻把列表纠成新桌面的，把"看到旧图标"的时间压到最短；
    /// 正常路径下这次扫描是幂等的，不会产生视觉变化。
    /// </summary>
    private void OnFollowedDesktop(Guid target)
    {
        if (_exiting || !IsLoaded) return;
        _ = Dispatcher.BeginInvoke(new Action(() => _ = ApplyDesktopSwitchAsync()), DispatcherPriority.Send);
    }

    /// <summary>新出现的动态图标淡入（整排不动，只有它自己从透明长出来）。</summary>
    private void FadeInEntry(DockEntry entry)
    {
        if (_visuals.All(x => x.Entry != entry)) return;
        _gpu?.FadeIn(GpuKeyFor(entry));
    }

    /// <summary>
    /// 应用退出的动态图标：先淡出，动画结束才从这个槽位上撤掉。
    /// 多个同时退出的（切桌面就是一批）会合并成一次重建 —— 逐个重建会让用户看到
    /// "图标一个一个变少"，而不是"一批一起消失"。
    /// </summary>
    private void FadeOutAndRemove(DockEntry entry)
    {
        if (_fadingOut.Contains(entry)) return;
        _fadingOut.Add(entry);
        var v = _visuals.FirstOrDefault(x => x.Entry == entry);
        if (v == null)
        {
            _fadingOut.Remove(entry);
            _entries.Remove(entry);
            return;
        }
        var gpu = _gpu;
        if (gpu == null)
        {
            // GPU 层不可用（理论上不会）：直接走删除，不留半透明残影
            _fadingOut.Remove(entry);
            _pendingRemove.Add(entry);
            FlushPendingRemoves();
            return;
        }
        gpu.FadeOutRemove(GpuKeyFor(entry), () =>
        {
            _fadingOut.Remove(entry);
            _pendingRemove.Add(entry);
            // 排到同一拍统一处理：这一批淡出完的图标一次性消失
            FlushPendingRemoves();
        });
    }

    private DispatcherTimer? _removeSweep;
    private readonly List<DockEntry> _pendingRemove = new();

    private void FlushPendingRemoves()
    {
        if (_removeSweep == null)
        {
            _removeSweep = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(60)
            };
            _removeSweep.Tick += (_, _) =>
            {
                _removeSweep!.Stop();
                ApplyPendingRemoves();
            };
        }
        if (!_removeSweep.IsEnabled) _removeSweep.Start();
    }

    private void ApplyPendingRemoves()
    {
        if (_pendingRemove.Count == 0) return;
        var names = string.Join("/", _pendingRemove.Select(e => e.Name));
        foreach (var e in _pendingRemove) _entries.Remove(e);
        // 只摘掉这几个图标：整排 RebuildVisuals 会清掉全部图标纹理再逐个重传，
        // 用户看到的是"应用图标一消失，整个 Dock 刷新一下"。
        RemoveVisualsFor(_pendingRemove);
        _pendingRemove.Clear();
        RunLog.AppendFly($"dock: -(批量收拢/淡出) {names}");
        // 幸存图标别瞬间合拢：先抓当前视觉位置，新场景到位后从这里 200ms ease-out 滑到新槽位
        _gpu?.PreCaptureSettle();
        LayoutVisuals();
    }

    /// <summary>
    /// 增量添加图标：只给新条目建视觉对象、只上传它自己的纹理，其余图标的纹理和动画状态原样不动。
    /// 整排 RebuildVisuals 会先把所有图标纹理清掉再逐个重传，视觉上就是"整个 Dock 刷新、图标逐个弹出"。
    /// </summary>
    private void AddVisualsFor(IReadOnlyList<DockEntry> added)
    {
        if (added.Count == 0) return;
        // 尺寸还没算好（-1 是"待 EnsureMetrics 重算"的哨兵）时不能建图标：交给它之后的全量重建
        if (_iconSize <= 0) { RebuildVisuals(); return; }
        var gpu = _gpu;
        foreach (var entry in added)
        {
            if (_visuals.Any(v => ReferenceEquals(v.Entry, entry))) continue;
            _visuals.Add(new IconVisual { Entry = entry });
            if (entry.IsTrash) continue;
            var src = PrepareIcon(entry.Icon);
            if (gpu != null && src is BitmapSource bmp) gpu.UploadTexture(GpuKeyFor(entry), bmp);
        }
        SyncVisualOrder();
    }

    /// <summary>
    /// 让 _visuals 与 _entries 同序（LayoutVisualsCore 按下标算槽位）。只调整列表顺序，
    /// 不新建视觉对象，已显示图标的纹理和动画状态都不受影响。
    /// </summary>
    private void SyncVisualOrder()
    {
        var order = new Dictionary<DockEntry, int>(_entries.Count);
        for (var i = 0; i < _entries.Count; i++) order[_entries[i]] = i;
        _visuals.RemoveAll(v => !order.ContainsKey(v.Entry));
        _visuals.Sort((a, b) => order[a.Entry].CompareTo(order[b.Entry]));
    }

    /// <summary>
    /// 增量移除图标：只摘掉这些条目的视觉对象和私有纹理，其余图标原样不动。
    /// 整排 RebuildVisuals 会先清掉全部图标纹理再逐个重传，用户看到的是"图标一消失，整个 Dock 刷新一下"。
    /// 调用前这些条目应已从 _entries 移除。
    /// </summary>
    private void RemoveVisualsFor(IEnumerable<DockEntry> gone)
    {
        var gpu = _gpu;
        foreach (var e in gone)
        {
            if (e.IsDesktop && _desktopEntry == null) ClearDesktopCards();
            if (!_gpuKeys.TryGetValue(e, out var key)) continue;
            gpu?.DropTexture(key);
            gpu?.DropTexture(key + 500000);    // 角标纹理（BadgeKeyFor）
            _gpuKeys.Remove(e);
            _badgeTex.Remove(e);
        }
        SyncVisualOrder();   // 按 _entries 重排，顺带摘掉已不在列表里的视觉对象
    }

    private void RebuildVisuals()
    {
        _visuals.Clear();
        // 尺寸还没算好（-1 是"待 EnsureMetrics 重算"的哨兵）时不能建图标。
        if (_iconSize <= 0) return;

        var gpu = _gpu;
        gpu?.ClearItemTextures();
        var dpi = ScreenDpi;

        foreach (var entry in _entries)
        {
            _visuals.Add(new IconVisual { Entry = entry });
            if (entry.IsTrash) continue;   // 废纸篓不走图标纹理，走桶身/盖子/涟漪三件
            var src = PrepareIcon(entry.Icon);
            if (gpu != null && src is BitmapSource bmp) gpu.UploadTexture(GpuKeyFor(entry), bmp);
        }

        // 废纸篓三件纹理：跟图标尺寸走（EnsureMetrics 改了尺寸就会走到这里重烘）
        if (gpu != null)
        {
            var px = (int)Math.Ceiling(_iconSize * _peakScale * dpi);
            var parts = BuildTrashVisual(24);
            // 桶身/盖子是 24 单位的裸 Canvas：UploadElementTexture 只会 Measure/Arrange，Canvas
            // 不会自己长大，24 单位的矢量只占 px 位图的左上角 ~26% —— 垃圾桶显得特别小的根因。
            // 各套一层 Viewbox 铺满再烘；这个 parts 实例只用于烘焙（Root 树没人用），
            // 先把 body/lid 从 art Canvas 摘下来，否则 Viewbox.Child 会报"已是另一个元素的子元素"。
            var art = (System.Windows.Controls.Canvas)parts.Art;
            art.Children.Remove(parts.BodyRoot);
            art.Children.Remove(parts.LidRoot);
            UploadElementTexture(gpu, DCompDockLayer.TexTrashBody, FullBleed(parts.BodyRoot, px), px);
            UploadElementTexture(gpu, DCompDockLayer.TexTrashLid, FullBleed(parts.LidRoot, px), px);
            // 涟漪：单独渲一个白色圆环（parts.Ring 平时 Opacity=0，渲出来是空图）
            var ring = new Shapes.Ellipse
            {
                Width = 24, Height = 24,
                Stroke = Brushes.White, StrokeThickness = 1.6,
            };
            UploadElementTexture(gpu, DCompDockLayer.TexTrashRing, FullBleed(ring, px), Math.Max(8, px));
        }
    }

    /// <summary>把固定 DIP 尺寸的矢量元素铺满 px 见方的位图（裸 Canvas/Shape 不会随 Measure 长大）。</summary>
    private static Viewbox FullBleed(UIElement art, int px)
        => new() { Width = px, Height = px, Child = art, Stretch = Stretch.Uniform };

    /// <summary>把一个 WPF 元素按指定像素边长烘成位图并上传 GPU（key 重复=换内容）。</summary>
    private static void UploadElementTexture(DCompDockLayer gpu, int key, UIElement el, int px)
        => UploadElementTexture(gpu, key, el, px, px);

    private static void UploadElementTexture(DCompDockLayer gpu, int key, UIElement el, int wPx, int hPx)
    {
        try
        {
            wPx = Math.Max(8, wPx);
            hPx = Math.Max(8, hPx);
            el.Measure(new Size(wPx, hPx));
            el.Arrange(new Rect(0, 0, wPx, hPx));
            var rtb = new RenderTargetBitmap(wPx, hPx, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(el);
            rtb.Freeze();
            gpu.UploadTexture(key, rtb);
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"docklayer: element tex {key} failed {ex.Message}");
        }
    }

    /// <summary>条目 → 稳定纹理 key（图标私有，重建时清理）。同一 exe 反复增删共用一个 key。</summary>
    private int GpuKeyFor(DockEntry entry)
    {
        if (_gpuKeys.TryGetValue(entry, out var k)) return k;
        k = _gpuKeySeq++;
        _gpuKeys[entry] = k;
        return k;
    }

    private bool _layingOut;
    private bool _layoutAgain;

    /// <summary>
    /// 重入闸门：LayoutVisuals 里改 Width → WPF 同步进 MediaContext.Resize → 动画 Completed 回调
    /// 又回来调 RebuildVisuals/LayoutVisuals，_visuals 会被清空重建，外层那个循环就 IndexOutOfRange 崩掉。
    /// 现在重入时只登记一次"稍后再排"，绝不在半路改列表。
    /// </summary>
    private void LayoutVisuals()
    {
        if (_layingOut)
        {
            _layoutAgain = true;
            return;
        }
        _layingOut = true;
        try
        {
            LayoutVisualsCore();
        }
        finally
        {
            _layingOut = false;
        }
        if (!_layoutAgain) return;
        _layoutAgain = false;
        LayoutVisuals();
    }

    private void LayoutVisualsCore()
    {
        EnsureMetrics(_entries.Count);
        var n = _visuals.Count;
        // 废纸篓和普通图标之间留一段空隙（macOS 也是分开的）；它永远在最后
        var trashIndex = TrashVisualIndex();
        var barWidth = Math.Max(120, n * _slot - _gap + BarPad * 2 + (trashIndex >= 0 ? TrashGap : 0));

        // 固定区（启动台 + 固定应用 + 废纸篓）的宽度：窗口按它居中，运行中应用的增减只往右长。
        // 这样"切桌面 / 开关应用"时固定图标一个像素都不动 —— 这就是"图标乱跳"的根因修复。
        var fixedCount = _visuals.Count(v => !v.Entry.Dynamic);
        var anchorWidth = Math.Max(120, fixedCount * _slot - _gap + BarPad * 2 + (trashIndex >= 0 ? TrashGap : 0));
        _anchorBarWidth = anchorWidth;

        // 窗口 = 底座 + 左右各一段透明空间：放大时底座会像 macOS 那样向两侧撑开
        var side = SideRoom;
        var newWidth = Math.Max(barWidth, anchorWidth) + side * 2;
        if (Math.Abs(Width - newWidth) > 0.5)
        {
            Width = newWidth;
            // 全屏自动让位（_hiddenForFullscreen）/ 让位给原生任务栏（_parkedForTaskbar）时不能把 Dock 拉回屏幕内
            if (!_sliding && !_hiddenForFullscreen && !_parkedForTaskbar) PlaceAtScreenBottom();
        }

        _barBaseLeft = side;
        _barBaseRight = side + barWidth;
        BuildBarBackground();

        for (var i = 0; i < n; i++)
        {
            var v = _visuals[i];
            var left = side + BarPad + i * _slot + (trashIndex >= 0 && i >= trashIndex ? TrashGap : 0);
            v.BaseCenter = left + _iconSize / 2;
            v.CurTop = (BarHeight - _iconSize) / 2;
        }
        PublishScene();     // 悬停中重建/改设置：渲染线程按当前光标重算波浪，不闪回原样
        WriteRunLog();
    }

    // ---------------- 场景快照 → GPU 渲染层 ----------------

    /// <summary>
    /// 把当前的布局/尺寸/底座/角标整份推给渲染线程。结构变化（重建/设置/增删/角标/换图）都会先改
    /// 本地状态再调这里，渲染线程永远拿到一份完整快照，不需要逐属性同步。
    /// </summary>
    private void PublishScene()
    {
        var gpu = _gpu;
        if (gpu == null) return;
        var dpi = ScreenDpi;
        var trashIndex = TrashVisualIndex();

        var scene = new DockScene
        {
            Dpi = dpi,
            IconSizePx = _iconSize * dpi,
            SlotPx = _slot * dpi,
            GapPx = _gap * dpi,
            PeakScale = _peakScale,
            InfluencePx = Influence * dpi,
            BarLeftPx = (int)Math.Round(_barBaseLeft * dpi),
            BarRightPx = (int)Math.Round(_barBaseRight * dpi),
            BarTopPx = (Height - BarBottomMargin - BarHeight) * dpi,
            BarHeightPx = BarHeight * dpi,
            BarCapPx = BarCapDip * dpi,
            BarPadPx = BarPad * dpi,
            BarImageMode = AppSettings.Current.HasImage,
            BarLeftTexKey = DCompDockLayer.TexBarLeft,
            BarMidTexKey = DCompDockLayer.TexBarMid,
            BarRightTexKey = DCompDockLayer.TexBarRight,
            BarImageTexKey = DCompDockLayer.TexBarImage,
            DotTexKey = DCompDockLayer.TexDot,
        };

        var items = new DockSceneItem[_visuals.Count];
        for (var i = 0; i < _visuals.Count; i++)
        {
            var v = _visuals[i];
            var item = new DockSceneItem
            {
                Key = GpuKeyFor(v.Entry),
                BaseCenterPx = v.BaseCenter * dpi,
                IsTrash = v.Entry.IsTrash,
                IsDesktop = v.Entry.IsDesktop,
                Running = v.Entry.Running,
                IconTexKey = v.Entry.IsTrash ? -1 : GpuKeyFor(v.Entry),
                Badge = BadgeOf(v.Entry),
            };
            // 角标位图：计数变了才重渲上传（渲染线程只拿 key + 像素宽）
            if (item.Badge > 0)
            {
                var cacheOk = _badgeTex.TryGetValue(v.Entry, out var prev) && prev.Count == item.Badge;
                if (!cacheOk)
                {
                    var (bmp, wPx) = RenderBadge(item.Badge, dpi);
                    if (bmp != null)
                    {
                        gpu.UploadTexture(BadgeKeyFor(v.Entry), bmp);
                        _badgeTex[v.Entry] = (item.Badge, wPx);
                        cacheOk = true;
                    }
                }
                if (cacheOk)
                {
                    item.BadgeTexKey = BadgeKeyFor(v.Entry);
                    item.BadgeTexW = _badgeTex[v.Entry].TexW;
                }
            }
            items[i] = item;
        }
        scene.Items = items;
        gpu.UpdateScene(scene);
    }

    /// <summary>角标位图（红色胶囊 + 白字，贴右上角）。返回 位图 和像素宽。</summary>
    private static (BitmapSource?, int) RenderBadge(int count, double dpi)
    {
        try
        {
            var text = count > 99 ? "99+" : count.ToString();
            var badge = new Border
            {
                Height = 18, MinWidth = 18,
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(5, 0, 5, 0),
                Background = new SolidColorBrush(Color.FromRgb(0xFF, 0x3B, 0x30)),
                Child = new TextBlock
                {
                    Text = text,
                    FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            };
            badge.Measure(new Size(double.PositiveInfinity, 18));
            badge.Arrange(new Rect(0, 0, Math.Max(18, badge.DesiredSize.Width), 18));
            var wPx = (int)Math.Ceiling(Math.Max(18, badge.DesiredSize.Width) * dpi);
            var hPx = (int)Math.Ceiling(18 * dpi);
            var rtb = new RenderTargetBitmap(wPx, hPx, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32);
            rtb.Render(badge);
            rtb.Freeze();
            return (rtb, wPx);
        }
        catch
        {
            return (null, 0);
        }
    }

    /// <summary>角标纹理 key：图标私有（>=1000），但和图标本体分开，换图标不换角标。</summary>
    private int BadgeKeyFor(DockEntry entry) => GpuKeyFor(entry) + 500000;


    // ---------------- 废纸篓（Dock 右侧常驻） ----------------

    /// <summary>废纸篓在 _visuals 里的下标（没有就是 -1）。</summary>
    private int TrashVisualIndex()
    {
        for (var i = 0; i < _visuals.Count; i++) if (_visuals[i].Entry.IsTrash) return i;
        return -1;
    }


    /// <summary>
    /// 画一个废纸篓：在 24×24 的坐标里画好，再整体缩放到图标大小。
    ///   盖子 = 提手 + 盖板，绕左端铰链可以掀开（拖文件过来时掀开，松手时合上）；
    ///   桶身 = 上宽下窄的圆角梯形 + 三条竖纹，投放时会被"压扁再弹回"。
    /// 全部矢量绘制：放大到 1.6 倍不糊，动画只是改 Transform，每帧没有重采样成本。
    /// </summary>
    private static TrashParts BuildTrashVisual(double size)
    {
        // macOS 的废纸篓是"金属桶"：竖向渐变 + 左侧高光 + 桶口暗影 + 三条竖纹。
        // 光是一块灰底色，跟两边五颜六色的应用图标放在一起会有明显断裂感（用户反馈过），
        // 所以这里用了 3 段渐变、内侧暗影和顶部高光，宽度也开到 24 单位里的一大半。
        var bodyFill = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        bodyFill.GradientStops.Add(new GradientStop(Color.FromArgb(0xFF, 0xFC, 0xFD, 0xFF), 0));
        bodyFill.GradientStops.Add(new GradientStop(Color.FromArgb(0xFF, 0xE4, 0xEA, 0xF3), 0.42));
        bodyFill.GradientStops.Add(new GradientStop(Color.FromArgb(0xFF, 0xB8, 0xC2, 0xD2), 1));

        var lidFill = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        lidFill.GradientStops.Add(new GradientStop(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF), 0));
        lidFill.GradientStops.Add(new GradientStop(Color.FromArgb(0xFF, 0xDF, 0xE6, 0xF1), 1));

        var rimFill = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        rimFill.GradientStops.Add(new GradientStop(Color.FromArgb(0xFF, 0xF6, 0xF9, 0xFD), 0));
        rimFill.GradientStops.Add(new GradientStop(Color.FromArgb(0xFF, 0xBC, 0xC6, 0xD6), 1));

        var outline = new SolidColorBrush(Color.FromArgb(0x50, 0x24, 0x2C, 0x39));
        var ribBrush = new SolidColorBrush(Color.FromArgb(0x4A, 0x4E, 0x59, 0x6B));

        // ---- 桶身 ----
        var body = new Canvas { Width = 24, Height = 24 };
        body.Children.Add(new Shapes.Path
        {
            Data = Geometry.Parse("M3.9 9.0 L20.1 9.0 L17.85 21.2 A2.2 2.2 0 0 1 15.65 23.3 L8.35 23.3 A2.2 2.2 0 0 1 6.15 21.2 Z"),
            Fill = bodyFill,
            Stroke = outline,
            StrokeThickness = 0.55,
        });

        // 桶口暗影：桶身内侧一条深色带，看起来才"是个开口的桶"而不是一块平板
        var innerShadow = new Shapes.Rectangle
        {
            Width = 15.4, Height = 1.5, RadiusX = 0.7, RadiusY = 0.7,
            Fill = new LinearGradientBrush(
                Color.FromArgb(0x3A, 0x39, 0x45, 0x56), Color.FromArgb(0x00, 0x39, 0x45, 0x56), 90),
        };
        Canvas.SetLeft(innerShadow, 4.3);
        Canvas.SetTop(innerShadow, 10.0);
        body.Children.Add(innerShadow);

        for (var i = 0; i < 3; i++)
        {
            var rib = new Shapes.Rectangle
            {
                Width = 0.8, Height = 10.4, RadiusX = 0.4, RadiusY = 0.4, Fill = ribBrush,
            };
            Canvas.SetLeft(rib, 8.35 + i * 3.7);
            Canvas.SetTop(rib, 11.4);
            body.Children.Add(rib);
        }

        // 左侧高光：一条竖着的白色微光，是金属质感的关键
        var gloss = new Shapes.Rectangle
        {
            Width = 1.8, Height = 10.6, RadiusX = 0.9, RadiusY = 0.9,
            Fill = new LinearGradientBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 90),
        };
        Canvas.SetLeft(gloss, 4.9);
        Canvas.SetTop(gloss, 11.0);
        body.Children.Add(gloss);

        var bodyScale = new ScaleTransform(1, 1, 12, 23.3);
        body.RenderTransform = bodyScale;

        // ---- 桶口 ----
        var rim = new Shapes.Rectangle
        {
            Width = 17.0, Height = 1.9, RadiusX = 0.95, RadiusY = 0.95, Fill = rimFill,
            Stroke = outline, StrokeThickness = 0.5,
        };
        Canvas.SetLeft(rim, 3.5);
        Canvas.SetTop(rim, 8.4);
        body.Children.Add(rim);

        // ---- 盖子（提手 + 盖板） ----
        var lid = new Canvas { Width = 24, Height = 24 };
        var handle = new Shapes.Rectangle
        {
            Width = 5.6, Height = 2.3, RadiusX = 1.15, RadiusY = 1.15, Fill = lidFill,
            Stroke = outline, StrokeThickness = 0.45,
        };
        Canvas.SetLeft(handle, 9.2);
        Canvas.SetTop(handle, 2.2);
        lid.Children.Add(handle);

        var plate = new Shapes.Rectangle
        {
            Width = 18.4, Height = 3.5, RadiusX = 1.9, RadiusY = 1.9, Fill = lidFill,
            Stroke = outline, StrokeThickness = 0.55,
        };
        Canvas.SetLeft(plate, 2.8);
        Canvas.SetTop(plate, 4.9);
        lid.Children.Add(plate);

        // 盖子顶部一道高光
        var lidGloss = new Shapes.Rectangle
        {
            Width = 15.0, Height = 0.7, RadiusX = 0.35, RadiusY = 0.35,
            Fill = new SolidColorBrush(Color.FromArgb(0xAA, 0xFF, 0xFF, 0xFF)),
        };
        Canvas.SetLeft(lidGloss, 4.5);
        Canvas.SetTop(lidGloss, 5.35);
        lid.Children.Add(lidGloss);

        var lidRotate = new RotateTransform(0, 4.2, 8.4);   // 铰链在盖子左端下方
        lid.RenderTransform = lidRotate;

        var art = new Canvas { Width = 24, Height = 24 };
        art.Children.Add(body);
        art.Children.Add(lid);
        var view = new Viewbox
        {
            Width = size, Height = size, Child = art, Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };

        // ---- 投放涟漪（平时不可见） ----
        var ring = new Shapes.Ellipse
        {
            Width = size, Height = size,
            Stroke = new SolidColorBrush(Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF)),
            StrokeThickness = 1.6,
            Opacity = 0,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        var ringScale = new ScaleTransform(0.55, 0.55, size / 2, size / 2);
        ring.RenderTransform = ringScale;

        var root = new Grid { Width = size, Height = size };
        root.Children.Add(ring);
        root.Children.Add(view);

        return new TrashParts
        {
            Root = root,
            Art = art,
            BodyRoot = body,
            LidRoot = lid,
            LidRotate = lidRotate,
            BodyScale = bodyScale,
            Ring = ring,
            RingScale = ringScale,
        };
    }

    // GPU 渲染层的盖子状态镜像（去重用：同样的开/合不重复触发动画）
    private bool _trashOpen;

    /// <summary>拖文件悬停到废纸篓上时掀盖（离开就合上）。角度动画在 GPU 渲染线程里跑。</summary>
    private void SetTrashOpen(bool open)
    {
        if (_trashOpen == open) return;
        _trashOpen = open;
        _gpu?.TrashOpen(open);
    }

    /// <summary>投放动画：盖子掀一下再合上，桶身压扁再弹回，成功时再放一圈涟漪。</summary>
    private void PlayTrashDrop(bool ok)
    {
        _trashOpen = false;
        _gpu?.TrashDrop(ok);
    }

    /// <summary>拖进来的东西是否落在废纸篓上。</summary>
    private bool IsOverTrash(double xInBar)
    {
        var idx = HitIndex(xInBar);
        return idx >= 0 && _visuals[idx].Entry.IsTrash;
    }

    /// <summary>
    /// 把拖进废纸篓的文件移到**系统回收站**（可还原，不是永久删除）。
    /// SHFileOperation 是同步的，但几 MB 以内是毫秒级；真遇到大目录也不该卡住渲染线程，所以丢后台。
    /// </summary>
    private async void RecycleDroppedFiles(string[] files)
    {
        RecycleBin.Outcome outcome;
        try { outcome = await Task.Run(() => RecycleBin.MoveToRecycleBin(files, _hwnd)); }
        catch (Exception ex)
        {
            RunLog.AppendFly("trash: operation failed " + ex.Message);
            outcome = new RecycleBin.Outcome { Message = "回收结果未知，请核对源位置和回收站。" };
        }
        RunLog.AppendFly($"trash: drop count={files.Length} :: {outcome}");
        PlayTrashDrop(outcome.Ok);
        SetTrashOpen(false);

        if (outcome.Ok)
        {
            var first = files.Length == 1 ? Path.GetFileName(files[0]) : $"{outcome.Moved} 个项目";
            NotificationBanner.Show(new BannerSpec
            {
                App = "废纸篓",
                Title = $"{first} 已从原位置移走",
                Body = outcome.Message,
                Meta = "刚刚",
                Icon = TrashIconImage(38),
                OnClick = RecycleBin.Open,
            });
            return;
        }

        // 失败必须说清楚为什么（U 盘/网络位置/被占用），不能静默什么都没发生
        NotificationBanner.Show(new BannerSpec
        {
            App = "废纸篓",
            Title = "请检查回收结果",
            Body = outcome.Message,
            Meta = outcome.Refused ? "已取消" : "需核对",
            Warn = true,
            OnClick = RecycleBin.Open,
        });
    }

    /// <summary>清空回收站：不可撤销，先问一句（这是唯一会真正删除文件的操作）。</summary>
    private void EmptyRecycleBinWithConfirm()
    {
        var count = RecycleBin.QueryItems();
        var text = count > 0 ? $"回收站里有 {count} 个项目，清空后无法还原。确定清空？" : "回收站现在是空的。仍然清空？";
        var answer = MessageBox.Show(this, text, "清空回收站", MessageBoxButton.OKCancel, MessageBoxImage.Warning);
        if (answer != MessageBoxResult.OK) return;
        var hr = RecycleBin.Empty();
        RunLog.AppendFly($"trash: empty recycle bin hr=0x{hr:X} itemsBefore={count} itemsAfter={RecycleBin.QueryItems()}");
    }

    /// <summary>横幅里用的废纸篓小图标（同一个矢量图渲成位图）。</summary>
    private static ImageSource? TrashIconImage(double size)
    {
        try
        {
            var dpi = 2.0;   // 渲 2 倍，横幅里 38DIP 也不糊
            var px = (int)Math.Ceiling(size * dpi);
            var parts = BuildTrashVisual(px);
            parts.Root.Measure(new Size(px, px));
            parts.Root.Arrange(new Rect(0, 0, px, px));
            var rtb = new RenderTargetBitmap(px, px, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32);
            rtb.Render(parts.Root);
            rtb.Freeze();
            return rtb;
        }
        catch { return null; }
    }

    /// <summary>
    /// 图标数多时按屏幕宽度自适应缩小图标：条越宽，每帧整窗重绘越慢。
    /// 上限取屏宽的 45%，超出就按 2 DIP 步长缩到最小 32 DIP。
    /// </summary>
    private void EnsureMetrics(int count)
    {
        var maxBar = ScreenWidthDip * BarWidthRatio;
        // 右侧被顶栏（底部模式）占着：可用宽度要扣掉，扣完放不下就缩图标 —— 保证"一定放得下"。
        // _rightReserve == 0（平时）时这里等于没改，Dock 尺寸和现在完全一样。
        if (_rightReserve > 0) maxBar = Math.Min(maxBar, ScreenWidthDip - _rightReserve - SideRoom * 2);
        var size = _baseIconSize;
        var gap = 10.0;
        while (size > MinIconSize)
        {
            var w = count * (size + gap) - gap + BarPad * 2;
            if (w <= maxBar) break;
            size -= 2;
            gap = Math.Max(6, Math.Round(size * 0.21));
        }

        if (Math.Abs(size - _iconSize) < 0.4) return;
        if (Math.Abs(size - _baseIconSize) > 0.4)
        {
            // 图标太多放不下时会被压小：留一条记录，别让"选了大多半没变"变成悬案
            RunLog.AppendFly($"metrics: shrink {_baseIconSize}->{size} for {count} icons (maxBar={RunLog.F(maxBar)})");
        }
        _iconSize = size;
        _gap = gap;
        _slot = size + gap;
        RebuildVisuals();   // 图标尺寸变了必须重建（位图预缩放尺寸也跟着变）
    }

    /// <summary>
    /// 把底座的圆角渐变背景预渲染成位图，并切成 左圆角 / 1px 中段 / 右圆角 三块。
    /// 与宽度无关（只和 DPI、高度有关），所以底座随放大变宽时：圆角原样保持，只有中段在横向拉伸；
    /// 每帧依旧只是几次图片 blit，不用重新光栅化渐变/圆角/描边。
    /// </summary>
    /// <summary>
    /// 把底座的圆角渐变背景预渲染成位图，切成 左圆角 / 1px 中段 / 右圆角 三块上传 GPU，
    /// 顺带烘运行指示点。宽度无关（只和 DPI、高度有关），悬停撑宽时 GPU 只做三段 blit。
    /// </summary>
    private void BuildBarBackground()
    {
        var gpu = _gpu;
        if (gpu == null) return;
        try
        {
            var dpi = ScreenDpi;
            if (dpi <= 0) dpi = 1;

            var cfg = AppSettings.Current;
            var (top, bottom, stroke) = BarColors(cfg);
            var opacity = Math.Clamp(cfg.BarOpacity, 0.55, 1.0);
            byte A(byte a) => (byte)Math.Round(a * opacity);

            var capPx = (int)Math.Ceiling(BarCapDip * dpi);
            var hPx = Math.Max(2, (int)Math.Round(BarHeight * dpi));
            var wPx = capPx * 2 + 8;                 // 中间留 8px，取其中 1 列做中段
            var wDip = wPx / dpi;
            var hDip = hPx / dpi;

            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                var brush = new LinearGradientBrush(
                    Color.FromArgb(A(top.A), top.R, top.G, top.B),
                    Color.FromArgb(A(bottom.A), bottom.R, bottom.G, bottom.B), 90);
                var pen = new Pen(new SolidColorBrush(Color.FromArgb(A(stroke.A), stroke.R, stroke.G, stroke.B)), 1);
                dc.DrawRoundedRectangle(brush, pen, new Rect(0.5, 0.5, Math.Max(1, wDip - 1), Math.Max(1, hDip - 1)), 18, 18);

                if (cfg.BarStyle == "light")
                {
                    // 浅色底加一道顶部高光（玻璃反光），否则白条看起来是一块死白的板子
                    var sheen = new Pen(new SolidColorBrush(Color.FromArgb(A(0xB0), 0xFF, 0xFF, 0xFF)), 1);
                    dc.DrawLine(sheen, new Point(12, 1.6), new Point(Math.Max(13, wDip - 12), 1.6));
                }
            }

            var rtb = new RenderTargetBitmap(wPx, hPx, 96 * dpi, 96 * dpi, PixelFormats.Pbgra32);
            rtb.Render(visual);
            rtb.Freeze();

            var left = new CroppedBitmap(rtb, new Int32Rect(0, 0, capPx, hPx));
            var mid = new CroppedBitmap(rtb, new Int32Rect(capPx + 3, 0, 1, hPx));   // 远离圆角弧线的一整列
            var right = new CroppedBitmap(rtb, new Int32Rect(wPx - capPx, 0, capPx, hPx));
            left.Freeze();
            mid.Freeze();
            right.Freeze();

            gpu.UploadTexture(DCompDockLayer.TexBarLeft, left);
            gpu.UploadTexture(DCompDockLayer.TexBarMid, mid);
            gpu.UploadTexture(DCompDockLayer.TexBarRight, right);

            // 运行指示点（3 DIP 圆）：浅色底座用近黑，其余用白
            var light = IndicatorStyleKey == "light";
            var dotD = Math.Max(3, (int)Math.Ceiling(3 * dpi));
            var dot = new DrawingVisual();
            using (var dc = dot.RenderOpen())
            {
                var c = light ? Color.FromArgb(0xD9, 0x1D, 0x1D, 0x1F) : Color.FromArgb(0xCC, 0xFF, 0xFF, 0xFF);
                dc.DrawEllipse(new SolidColorBrush(c), null, new Point(dotD / 2.0, dotD / 2.0), dotD / 2.0, dotD / 2.0);
            }
            var dotBmp = new RenderTargetBitmap(dotD, dotD, 96, 96, PixelFormats.Pbgra32);
            dotBmp.Render(dot);
            dotBmp.Freeze();
            gpu.UploadTexture(DCompDockLayer.TexDot, dotBmp);

            ApplyBarImage(gpu, cfg, opacity, dpi);
        }
        catch
        {
            // 背景位图失败不影响功能
        }
    }

    /// <summary>
    /// 底座配色（预设三套），返回 渐变上/下 + 描边。
    /// **顶栏底部模式复用这一套**（MenuBarPreview.BuildBottomBarBrush）：顶栏在右下角和 Dock 并排，
    /// 两处各写一份配色迟早会不一样，所以色值只在这里定义一次。
    /// </summary>
    internal static (Color Top, Color Bottom, Color Stroke) BarColors(AppSettings cfg)
    {
        return cfg.BarStyle switch
        {
            // 浅色：上半近白、下半微冷灰，边界用 12% 黑描边（白条压在亮壁纸上也不会糊成一片）
            "light" => (Color.FromArgb(0xF7, 0xFF, 0xFF, 0xFF), Color.FromArgb(0xF0, 0xE3, 0xE8, 0xF0),
                        Color.FromArgb(0x1F, 0x00, 0x00, 0x00)),
            "graphite" => (Color.FromArgb(0xF2, 0x4E, 0x51, 0x58), Color.FromArgb(0xF2, 0x2B, 0x2D, 0x33),
                           Color.FromArgb(0x3D, 0xFF, 0xFF, 0xFF)),
            _ => (Color.FromArgb(0xF2, 0x2D, 0x2D, 0x35), Color.FromArgb(0xF2, 0x15, 0x15, 0x19),
                  Color.FromArgb(0x3D, 0xFF, 0xFF, 0xFF)),
        };
    }

    /// <summary>
    /// 自定义背景图：整条底座烘成一张位图（图 UniformToFill + 黑色遮罩 + 圆角高光描边）上传 GPU。
    /// 选图不可用时退回三片渐变（不上传 TexBarImage，场景里 BarImageMode=false），不能画成空底座。
    /// </summary>
    private void ApplyBarImage(DCompDockLayer gpu, AppSettings cfg, double opacity, double dpi)
    {
        if (!cfg.HasImage) return;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;      // 读完就放文件句柄：用户换图/删图不受影响
            bmp.UriSource = new Uri(cfg.BarImage);
            bmp.EndInit();
            bmp.Freeze();

            var wDip = Math.Max(120, _barBaseRight - _barBaseLeft);
            var hDip = BarHeight;
            var wPx = (int)Math.Ceiling(wDip * dpi);
            var hPx = (int)Math.Ceiling(hDip * dpi);

            // 和旧 XAML 同一套外观：图 + 遮罩 + 1px 高光描边 + 18 圆角
            var box = new Grid
            {
                Width = wPx / dpi,
                Height = hPx / dpi,
                Clip = new RectangleGeometry(new Rect(0, 0, wPx / dpi, hPx / dpi), 18, 18),
            };
            var fill = new Border
            {
                CornerRadius = new CornerRadius(18),
                Background = new ImageBrush(bmp)
                {
                    Stretch = Stretch.UniformToFill,
                    AlignmentX = AlignmentX.Center,
                    AlignmentY = AlignmentY.Center,
                    Opacity = opacity,
                },
            };
            var dim = new Border
            {
                CornerRadius = new CornerRadius(18),
                Background = Brushes.Black,
                Opacity = Math.Clamp(cfg.BarImageDim, 0, 0.85),
            };
            var stroke = new Border
            {
                CornerRadius = new CornerRadius(18),
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x3D, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
            };
            box.Children.Add(fill);
            box.Children.Add(dim);
            box.Children.Add(stroke);

            UploadElementTexture(gpu, DCompDockLayer.TexBarImage, box, wPx, hPx);
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("bar image failed " + ex.Message);
        }
    }

    /// <summary>
    /// 运行期事实记录（DPI、窗口像素矩形、每个图标中心），供自动化截图脚本定位鼠标。
    /// </summary>
    private void WriteRunLog()
    {
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            var barTop = Height - BarBottomMargin - BarHeight;
            var lines = new List<string>
            {
                "time=" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                "pid=" + Environment.ProcessId,
                "dpiScale=" + RunLog.F(dpi),
                "allowsTransparency=" + AllowsTransparency,
                "renderTier=" + (RenderCapability.Tier >> 16),
                "itemCount=" + _visuals.Count,
                "taskbarVisible=" + Taskbar.IsVisible(),
                "windowDip=Left=" + RunLog.F(Left) + ",Top=" + RunLog.F(Top) +
                ",Width=" + RunLog.F(Width) + ",Height=" + RunLog.F(Height),
                "windowPx=Left=" + Math.Round(Left * dpi) + ",Top=" + Math.Round(Top * dpi) +
                ",Width=" + Math.Round(Width * dpi) + ",Height=" + Math.Round(Height * dpi)
            };

            for (var i = 0; i < _visuals.Count; i++)
            {
                var v = _visuals[i];
                var cx = Left + v.BaseCenter;
                var cy = Top + barTop + v.CurTop + _iconSize / 2;
                lines.Add($"item[{i}] name={v.Entry.Name} running={v.Entry.Running} " +
                          $"centerPxX={Math.Round(cx * dpi)} centerPxY={Math.Round(cy * dpi)}");
            }
            RunLog.Write(lines);
        }
        catch
        {
            // 记录失败不影响运行
        }
    }

    // ---------------- 波浪放大（GPU 渲染层） ----------------
    //
    // 模型不变（连续"鱼眼"，和 macOS 一致）：s(u) = 1 + A·Bell(u)、位移 = A·∫Bell，
    // A = (PeakScale-1)·hover，hover 是 0..1 的临界阻尼弹簧。
    // 但计算和绘制全部搬进了 DCompDockLayer 的专用渲染线程（vsync 锁帧），
    // 这边只剩三件事：把光标位置喂过去、按需把渲染线程发布的当前值拉回来、定时核对光标。

    /// <summary>
    /// 把渲染线程发布的当前值（每个图标的 offset/scale）拉回本地 IconVisual，
    /// 供 HitIndex / 气泡 / 预览锚点 / 替身落点使用。UI 泵定时调用；读的是整份数组，无撕裂。
    /// </summary>
    private void PullRenderState()
    {
        var gpu = _gpu;
        if (gpu == null) return;
        var off = gpu.State.Offsets;
        var scl = gpu.State.Scales;
        var items = _visuals;
        for (var i = 0; i < items.Count && i < off.Length && i < scl.Length; i++)
        {
            items[i].CurOffset = off[i];
            items[i].CurScale = scl[i];
        }
    }

    /// <summary>悬停中且波浪没停稳的判据（气泡/预览用，读渲染线程发布的量）。</summary>
    private bool WaveBusy => Math.Abs(1 - (_gpu?.State.Hover ?? 0)) > 0.05;

    // ---------------- UI 泵：低频把渲染状态拉回来 ----------------
    //
    // 波浪动画本体在 GPU 渲染线程里跑，WPF 这边没有任何渲染回调了。
    // 气泡去重（位置差 <2px 不挪）、预览计时、替身落点都只要"近似当前值"，
    // 40ms 拉一次足够（鼠标停稳后这些值本来就不动了），悬停期间也不用更高频。

    private DispatcherTimer? _uiPump;

    private void StartUiPump()
    {
        if (_uiPump != null) return;
        _uiPump = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(40),
        };
        _uiPump.Tick += (_, _) =>
        {
            try
            {
                if (_mouseX == null) return;    // 没悬停：图标都在静止位，不用拉
                PullRenderState();
                SyncTipDiag();
                UpdateTip(_clock.Elapsed.TotalSeconds);
                UpdatePreview(_clock.Elapsed.TotalSeconds);
                if (_tipName != null) PositionTip();
            }
            catch
            {
                // 泵本身绝不能影响 Dock
            }
        };
        _uiPump.Start();
    }

    /// <summary>慢帧归因字段同步给渲染线程（fly.log 的 hitch 行里带一眼）。</summary>
    private void SyncTipDiag()
    {
        _gpu?.SetDiag($"tip={_tipName ?? "null"} tipPending={_tipPending} " +
                      $"preview={(_previewEntry?.Name ?? "null")} claim={(_pendingClaim != null)} refreshing={_refreshing}");
    }

    // ---------------- 渲染状态守护 ----------------
    //
    // 旧版要兜"该动却没帧"（WPF Rendering 静默停摆）；GPU 渲染线程有专用循环和事件唤醒，
    // 这一种已经不存在了。剩下的只有"悬停状态和真实光标不一致"（MouseMove 丢了 / MouseLeave 丢了），
    // 每 400ms 用全局光标位置核对一次。

    private void StartWaveWatchdog()
    {
        if (_waveWatchdog != null) return;
        _waveWatchdog = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(400),
        };
        _waveWatchdog.Tick += (_, _) => WaveWatchdog();
        _waveWatchdog.Start();
    }

    /// <summary>左键现在是不是真的按着（读系统按键状态，不依赖 WPF 事件）。</summary>
    private static bool IsLeftButtonPhysicallyDown()
        => (Native.GetAsyncKeyState(Native.VK_LBUTTON) & 0x8000) != 0;

    private void WaveWatchdog()
    {
        try
        {
            if (_gpu == null) return;
            var state = _gpu.State;

            // (0) 拖拽卡死兜底（用户 12-05 反馈"不小心拖一下图标就卡住、底座消失、只能重启"）：
            //     拖拽只靠 PreviewMouseLeftButtonUp 结束。鼠标捕获一旦被系统抢走（切窗口、弹窗、
            //     UAC、右键菜单、截图工具…），OnMouseUp 永远收不到，_dragging 就一直是 true，
            //     渲染层也停在"拖拽中"。这里每 400ms 用**真实按键状态**核对：
            if ((_dragging || _dragArmed) && !IsLeftButtonPhysicallyDown())
            {
                _waveWatchdogFixes++;
                CancelDrag();
                return;
            }

            // (1) 预览窗口已经不在了，_previewEntry/_hoverPin 却还挂着：放大被永久钉在那一个图标上。
            if (_previewEntry != null && !(_preview?.IsOpen ?? false))
            {
                _waveWatchdogFixes++;
                RunLog.AppendFly($"wave: watchdog preview closed without cleanup entry={_previewEntry.Name} pin={_hoverPin:0.0}");
                HidePreview();
            }
            else if (_hoverPin != null && _previewEntry == null && !_dragging)
            {
                _waveWatchdogFixes++;
                RunLog.AppendFly($"wave: watchdog clear orphan pin={_hoverPin:0.0} hover={state.Hover:0.000}");
                _hoverPin = null;
                _gpu.SetPin(null);
            }

            // (2) MouseLeave 丢了：光标早就离开 Dock，_mouseX 还在 → 放大停在离开时那个图标上。
            //     反过来光标明明在 Dock 上、_mouseX 却是 null（MouseMove 丢了）也在这里补回来。
            if (!_dragging && _previewEntry == null)
            {
                if (_mouseX != null && !CursorOverDock(out var xNow))
                {
                    _waveWatchdogFixes++;
                    RunLog.AppendFly($"wave: watchdog drop stale hover mouseX={_mouseX:0.0} hover={state.Hover:0.000}");
                    LeaveDockHover();
                }
                else if (_mouseX == null && _hoverPin == null && state.Hover < 0.0005
                         && _clock.Elapsed.TotalMilliseconds > _dragSettleUntil + 300
                         && CursorOverDock(out var xBack))
                {
                    // 只在放大完全收回去时补，避免和拖拽归位/正在收的动画抢状态。
                    _waveWatchdogFixes++;
                    RunLog.AppendFly($"wave: watchdog restore hover x={xBack:0.0} hover={state.Hover:0.000}");
                    _mouseX = xBack;
                    _gpu.SetMouse(xBack * ScreenDpi);
                }
                else if (_mouseX != null && CursorOverDock(out var xSync) && Math.Abs(xSync - _mouseX.Value) > _slot)
                {
                    // 阈值 = 一个槽宽（≈42px）：WPF 对快速移动会合并 MouseMove，UI 侧 _mouseX 天然落后
                    // ~20px，6px 的阈值会在快速扫动时每秒误报。真正的失步（事件不再送达）漂移会
                    // 持续累积，1200px/s 的扫速下 35ms 就超一个槽，仍然秒级救回。
                    _waveWatchdogFixes++;
                    RunLog.AppendFly($"wave: watchdog resync mouseX={_mouseX:0.0} -> {xSync:0.0}");
                    _mouseX = xSync;
                    _gpu.SetMouse(xSync * ScreenDpi);
                }
            }

            // 修正数随 fps.log 一起落盘
            _gpu.WatchdogFixes = _waveWatchdogFixes;
        }
        catch
        {
            // 守护逻辑本身绝不能影响 Dock
        }
    }

    // ---------------- GPU 渲染层生命周期 ----------------

    /// <summary>创建并启动 Dock 本体的 GPU 渲染层（失败只写日志：宿主窗口照常工作，只是没有画面）。</summary>
    private void EnsureGpuLayer()
    {
        if (_gpuTried) return;
        _gpuTried = true;
        try
        {
            var layer = new DCompDockLayer();
            if (!layer.Initialize(_hwnd, Dispatcher))
            {
                layer.Dispose();
                RunLog.AppendFly("dock: gpu layer init FAILED");
                return;
            }
            _gpu = layer;
            _gpu.WatchdogFixes = 0;
            if (_desktopCards.Length > 0) PaintDesktopStack();
            RunLog.AppendFly("dock: gpu layer ready (dcomp dock render)");
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("dock: gpu layer init exception " + ex.Message);
        }
    }

    // ---------------- 鼠标 ----------------

    private void OnMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        var p = e.GetPosition(Bar);
        var idx = HitIndex(p.X);
        if (idx < 0) return;
        if (_visuals[idx].Entry.IsLaunchpad) return;   // 启动台是入口，不参与拖拽
        if (_visuals[idx].Entry.IsTrash || _visuals[idx].Entry.IsDesktop) return;
        // 先只"武装"：移动超过阈值才算拖拽，短按仍是点击
        _dragEntry = _visuals[idx].Entry;
        _dragVisual = _visuals[idx];
        _dragArmed = true;
        _dragging = false;
        _dragStartP = p;
        _dragX = p.X;
        _dragFromIndex = idx;
        _dragToIndex = idx;      // 默认原地；拖动时由 ComputeDropIndex 实时更新
        _dragOut = false;
    }

    /// <summary>
    /// 拖拽落点：光标右边还剩几个「可移动」图标，就插到第几位 —— 也就是"拖到哪两个图标之间就插在哪"。
    ///
    /// 返回的是**把被拖图标从列表里拿掉之后**的插入下标（和 DCompDockLayer 里的 dragTarget 同一套算法，
    /// 视觉上让出来的那个空位就是松手后它落进去的位置，两边必须一致）。
    /// 0 号是启动台、末位是废纸篓，都不参与比较；但 0 号占着槽位，所以从 1 起步。
    ///
    /// 以前这里压根没算过（_dragToIndex 从来没被赋值，恒为 0）→ 松手后 insert = Max(1, 0) = 1，
    /// 不管拖到哪儿图标都跑到最前面（用户 12-05 反馈）。渲染层的让位动画一直是对的，只有落点没跟上。
    /// </summary>
    private int ComputeDropIndex(double xInBar)
    {
        var n = _visuals.Count;
        var target = 1;
        for (var i = 1; i < n; i++)
        {
            var v = _visuals[i];
            if (i == _dragFromIndex || v.Entry.IsTrash || v.Entry.IsDesktop) continue;
            // 用静止槽位中心（BaseCenter），不是当前视觉位置 —— 拖拽期间别的图标正在让位滑动
            if (xInBar > v.BaseCenter) target++;
        }
        return target;
    }

    private void OnMouseMove(object sender, MouseEventArgs e)
    {
        var p = e.GetPosition(Bar);
        var gpu = _gpu;
        _hoverPin = null;    // 光标回到 Dock 上：放大重新跟随真实光标
        gpu?.SetPin(null);

        if (_dragArmed && e.LeftButton != MouseButtonState.Pressed)
        {
            CancelDrag();
            return;
        }
        if (_dragArmed && !_dragging)
        {
            if (Math.Abs(p.X - _dragStartP.X) > DragStartDip || Math.Abs(p.Y - _dragStartP.Y) > DragStartDip)
            {
                _dragging = true;
                // 捕获鼠标：拖出区在窗口上方外面，不捕获的话鼠标一离开 Dock 窗口就收不到
                // MouseMove/ButtonUp，松手既不会移除也不会重排（拖出失效的根因）。
                if (!CaptureMouse()) { CancelDrag(); return; }
                // 拖拽时停掉启动弹跳（弹跳的上浮会和拖拽的上浮冲突）
                if (_dragEntry != null) StopLaunchBounce(_dragEntry);
                // 拖拽期间冻结波浪和气泡：渲染线程里 dragActive 会压住波浪，这边清 UI 状态即可
                _mouseX = null;
                _tipName = null;
                _tipWant = null;
                _tipPending = false;
                _tipProbeX = double.NaN;
                _tipWindow?.HideTip();
                gpu?.SetMouse(null);
                gpu?.UpdateDrag(true, p.X * ScreenDpi, false, _dragFromIndex);
                RunLog.AppendFly($"drag: start {_dragEntry?.Name} from={_dragFromIndex}");
            }
        }

        if (_dragging)
        {
            _dragX = p.X;
            _dragOut = p.Y < -DragOutDip;
            _dragToIndex = ComputeDropIndex(p.X);
            gpu?.UpdateDrag(true, p.X * ScreenDpi, _dragOut, _dragFromIndex);
            return;
        }

        _mouseX = p.X;
        gpu?.SetMouse(p.X * ScreenDpi);
        StartUiPump();
    }

    /// <summary>
    /// 气泡状态机（UI 泵 40ms 一次）。目标 = 光标最近的图标（间隙里也算，不再因为掠过 10px 的缝隙而消失）。
    /// 目标变了：旧气泡立刻收起；光标停稳 TipDelay 且波浪收敛后，才在新图标上方显示。
    /// </summary>
    private void UpdateTip(double now)
    {
        if (_desktopPanel != null) return;
        if (_mouseX == null) return;     // 离开 Dock 由 OnMouseLeave 处理
        var mx = _mouseX.Value;
        var idx = HitIndex(mx, loose: true);
        // 多窗口应用由"窗口预览"接管：不再显示名称气泡，否则气泡会先闪一下再被预览顶掉
        var hovered = idx >= 0 ? _visuals[idx].Entry : null;
        var want = hovered != null && !IsPreviewCandidate(hovered) ? hovered.Name : null;

        // 光标离开上次采样点超过 3px，或目标换了 → 重新计时（"停稳"的定义）
        if (double.IsNaN(_tipProbeX) || Math.Abs(mx - _tipProbeX) > 3 || want != _tipWant)
        {
            _tipProbeX = mx;
            _tipWant = want;
            _tipWantSince = now;
        }
        _tipPending = want != _tipName;

        if (want == _tipName) return;

        // 目标换了：旧气泡马上收起，免得它挂在旧图标上方。收起 = 停放到屏幕外，只是一次移动，不再 Hide()/Show()。
        if (_tipName != null)
        {
            _tipName = null;
            _tipWindow?.HideTip();
            _lastTipX = _lastTipY = -9999;      // 否则回到同一个位置时"位置没变"的去重会让它再也出不来
        }

        if (want == null) return;
        // "波浪够稳了"：放大量到 95%、平滑光标追上真实光标（读渲染线程发布的量）。
        var gpu = _gpu;
        var waveBusy = Math.Abs(1 - (gpu?.State.Hover ?? 0)) > 0.05 ||
                       Math.Abs(mx - (gpu?.State.CursorX ?? 0) / ScreenDpi) > 1.0;
        if (now - _tipWantSince < TipDelay || waveBusy) return;

        _tipName = want;
        PositionTip();
    }

    private void OnMouseLeave(object sender, MouseEventArgs e)
    {
        // "假离开"：应用启动/退出会让 Dock 重建图标，WPF 就发一次 MouseLeave——但光标其实还停在 Dock 上。
        if (!_dragging && TryRecoverHoverFromCursor()) return;

        LeaveDockHover();
    }

    /// <summary>把"光标在 Dock 上"的悬停状态清干净（真离开、以及守护线程纠正丢失的 MouseLeave 共用）。</summary>
    private void LeaveDockHover()
    {
        _mouseX = null;
        _tipName = null;
        _tipWant = null;
        _tipProbeX = double.NaN;
        _tipPending = false;
        _lastTipX = _lastTipY = -9999;
        _tipWindow?.HideTip();
        _gpu?.SetMouse(null);      // 渲染线程把放大量缓缓落回 0
    }

    /// <summary>
    /// 光标此刻（按全局光标，不信 WPF 的进入/离开事件）是否落在 Dock 条上；在的话给出条内 X（DIP）。
    /// 只认"落在条的高度范围内且横向在窗口内"，光标进到预览卡片里（条上方）不算。
    /// </summary>
    private bool CursorOverDock(out double xInBar)
    {
        xInBar = 0;
        try
        {
            if (!Native.GetCursorPos(out var pt)) return false;
            var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
            if (dpi <= 0) dpi = 1;
            var xDip = pt.X / dpi;
            var yDip = pt.Y / dpi;
            var barTop = Top + Height - BarBottomMargin - BarHeight;
            if (yDip < barTop || yDip > Top + Height) return false;
            if (xDip < Left || xDip > Left + Width) return false;
            xInBar = xDip - Left;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 光标真的还在 Dock 条上吗？在的话把 _mouseX 按真实光标位置恢复（离开事件的"假离开"就靠它区分）。
    /// </summary>
    private bool TryRecoverHoverFromCursor()
    {
        if (!CursorOverDock(out var xInBar)) return false;
        _mouseX = xInBar;
        _gpu?.SetMouse(xInBar * ScreenDpi);
        return true;
    }

    /// <param name="loose">true=按"整个槽位"判定（图标 + 两侧各半个间隙），用于气泡：光标掠过缝隙时仍算在邻近图标上。
    /// 点击/右键仍用严格命中（false），点在缝隙里不会误触发。</param>
    private int HitIndex(double xInBar, bool loose = false)
    {
        var best = -1;
        var bestDist = double.MaxValue;
        for (var i = 0; i < _visuals.Count; i++)
        {
            var v = _visuals[i];
            var center = v.BaseCenter + v.CurOffset;
            var half = (_iconSize + (loose ? _gap : 0)) * v.CurScale / 2;
            var d = Math.Abs(xInBar - center);
            if (d <= half && d < bestDist)
            {
                best = i;
                bestDist = d;
            }
        }
        return best;
    }

    private void PositionTip()
    {
        if (_tipWindow == null || _mouseX == null) return;
        var idx = HitIndex(_mouseX.Value, loose: true);
        if (idx < 0) return;
        var v = _visuals[idx];
        var centerX = Left + v.BaseCenter + v.CurOffset;
        var barTop = Height - BarBottomMargin - BarHeight;
        var iconTop = Top + barTop + v.CurTop + _iconSize - _iconSize * v.CurScale;
        // 气泡是独立的透明窗口，每帧移动它等于每帧重绘一个分层窗口；
        // 位置变化小于 2px 就不动，动画收敛后自然停下。
        if (Math.Abs(centerX - _lastTipX) < 2 && Math.Abs(iconTop - _lastTipY) < 2) return;
        _lastTipX = centerX;
        _lastTipY = iconTop;
        _tipWindow.ShowTip(v.Entry.Name, centerX, iconTop - 6);
    }

    // ---------------- 多窗口预览（悬停图标 → 各窗口标题 + 缩略图） ----------------
    //
    // 交互（对齐 macOS）：
    //   · 光标停在一个"有 ≥2 个窗口"的图标上 0.28s → 图标上方弹出卡片条，每张 = 一个窗口（标题 + 实时缩略图）；
    //   · 光标移到卡片上时 Dock 收不到 MouseMove，靠跟踪定时器看全局光标位置，同时把图标钉在放大态；
    //   · 点某张卡 → 该窗口置前（最小化的走"从图标里长回来"的还原动画）；
    //   · 光标离开图标和预览超过 0.22s → 收起。

    /// <summary>
    /// 这个图标该不该弹窗口预览：有"最小化的窗口"才弹——开在屏幕上的窗口都不算（它们不进预览），
    /// 所以一个应用哪怕有 3 个窗口、只要全都开着，悬停就只弹名称气泡。
    /// 三个条件都即时查（不能用 entry.Windows 的旧状态）：窗口可能刚被关掉、隐藏到托盘、
    /// 或者已经还原回屏幕上了。这个方法每帧都会调，所以只查 Win32 的几个廉价属性，不做进程反查。
    /// </summary>
    private static bool IsPreviewCandidate(DockEntry entry)
    {
        if (entry.IsTrash || entry.IsLaunchpad || entry.IsDesktop || entry.IsFileItem) return false;
        foreach (var w in entry.Windows)
        {
            if (w.Hwnd == IntPtr.Zero) continue;
            if (!Native.IsWindow(w.Hwnd)) continue;
            if (!Native.IsWindowVisible(w.Hwnd)) continue;
            if (Native.IsIconic(w.Hwnd)) return true;
        }
        return false;
    }

    /// <summary>每帧调用：悬停计时 + 该收该弹。真正的收起判定在跟踪定时器里（光标可能已经不在 Dock 上）。</summary>
    private void UpdatePreview(double now)
    {
        if (_desktopPanel != null) return;
        if (_mouseX == null) return;    // 光标已离开 Dock：预览的收放交给跟踪定时器
        if (_dragging || _busyRestoring || _busyMinAnim || _animLayerBusy)
        {
            if (_previewEntry != null || _previewWantEntry != null)
            {
                _previewWantEntry = null;
                HidePreview();
            }
            return;
        }

        var idx = HitIndex(_mouseX.Value);
        var entry = idx >= 0 ? _visuals[idx].Entry : null;
        if (entry == null || !IsPreviewCandidate(entry))
        {
            _previewWantEntry = null;
            if (_previewEntry != null) HidePreview();
            return;
        }

        if (ReferenceEquals(_previewEntry, entry)) return;   // 这个图标的预览已经开着
        if (_previewEntry != null) HidePreview();            // 换到别的图标：先收旧的

        if (!ReferenceEquals(_previewWantEntry, entry))
        {
            _previewWantEntry = entry;
            _previewWantSince = now;
            _previewLiveTried = null;     // 换了图标：下一次「快照里没窗口」还值得补扫一次
        }

        // 和名称气泡同一个判据：波浪到 95%、平滑光标追上真实光标（读渲染线程发布的量）
        var gpu = _gpu;
        var waveBusy = Math.Abs(1 - (gpu?.State.Hover ?? 0)) > 0.05 ||
                       Math.Abs(_mouseX.Value - (gpu?.State.CursorX ?? 0) / ScreenDpi) > 1.0;
        if (now - _previewWantSince < PreviewDelay || waveBusy) return;
        ShowPreviewFor(entry);
    }

    private void ShowPreviewFor(DockEntry entry)
    {
        if (_preview == null) return;
        var v = _visuals.FirstOrDefault(x => ReferenceEquals(x.Entry, entry));
        if (v == null) return;

        // 只把"没开在屏幕上"的窗口放进预览（用户 12-01 明确要求）：
        // 已经打开的窗口——不管是不是前台，只要还在屏幕上都算"已经打开"，一律不进预览；
        // 两个窗口都打开着，预览里就是空的（这时候只弹名称气泡）。预览只收最小化的窗口。
        //
        // 这里**不清** _previewDismissed：用户叉掉的窗口只要还是"最小化且活着"（应用没真正销毁它，
        // 例如 Electron 应用收到 WM_CLOSE 只是把自己隐藏/忽略），它就不该在下一轮悬停里又冒出来。
        // 记录在 PrunePreviewDismissed 里按真实状态清理：窗口销毁 / 隐藏 / 还原回屏幕就重新听真窗口列表的。
        PrunePreviewDismissed();
        var items = BuildPreviewItems(entry, entry.Windows, out var skipped, _previewDismissed);
        if (items.Count < 1)
        {
            // 快照（最多 1.5s 前那次枚举）里没有可进预览的窗口，但可能刚好有一个窗口才最小化完、
            // 或才被枚举进来——旧代码在这里直接 return，用户就得再悬停一次才看得到。
            // 每次悬停只补扫一次（_previewLiveTried），扫到就当场弹出来。
            if (!ReferenceEquals(_previewLiveTried, entry))
            {
                _previewLiveTried = entry;
                ShowPreviewIfLiveFindsAsync(entry);
            }
            return;
        }
        RefreshPreviewItemsSoon(entry, force: true);   // entry.Windows 是 4s 前的快照，悬停时再对一次真窗口列表

        // 名称气泡让位（它的"位置没变就不动"去重也要重置，否则下次回到同一处出不来）
        _tipName = null;
        _tipWant = null;
        _tipPending = false;
        _tipWindow?.HideTip();
        _lastTipX = _lastTipY = -9999;

        var barTop = Height - BarBottomMargin - BarHeight;
        var centerX = Left + v.BaseCenter + v.CurOffset;
        var iconBottom = Top + barTop + v.CurTop + _iconSize;
        var iconTop = iconBottom - _iconSize * Math.Max(1.0, v.CurScale);

        _previewEntry = entry;
        _previewOutsideSince = 0;
        // 光标马上要移到预览上（Dock 收不到 MouseMove）：把放大钉在这个图标上
        _hoverPin = v.BaseCenter;
        _gpu?.SetPin(v.BaseCenter * ScreenDpi);
        _preview.ShowPreview(items, entry.Icon, centerX, iconTop - 8, MonitorRectDip());
        RunLog.AppendFly($"preview: show {entry.Name} cards={items.Count} " +
                         $"total={entry.Windows.Count} skipOpen={skipped} src=snapshot " +
                         $"dismissed={_previewDismissed.Count} " +
                         $"anchor={centerX:0},{iconTop - 8:0} at={_preview.Left:0},{_preview.Top:0}");
        StartPreviewTracking();
        CapturePreviewThumbs(entry, items);
    }

    /// <summary>
    /// 从窗口列表里挑"该进预览"的卡片：窗口还在（没被关掉）、还看得见（隐藏到托盘的不算）、
    /// 仍然属于这个 exe、已最小化。
    /// 四个条件都要即时查：<paramref name="windows"/> 可能来自 4 秒前那次刷新，
    /// 里面既有刚关掉/刚隐藏的窗口（会多出一张卡），也可能缺刚开的新窗口。
    /// "仍然属于这个 exe"这条不能省：HWND 会被系统回收复用，窗口关掉后它的号码可能马上
    /// 被别的窗口（甚至别的进程）领走，只查 IsWindow 会把"已经关掉的窗口"当成活的。
    /// </summary>
    private static List<PreviewItem> BuildPreviewItems(DockEntry entry, List<AppWindow> windows,
        out int skipped, IReadOnlyDictionary<IntPtr, DismissedWindow>? dismissed = null)
    {
        var items = new List<PreviewItem>();
        skipped = 0;
        var exe = entry.ExePath;
        for (var i = 0; i < windows.Count && items.Count < 8; i++)
        {
            var w = windows[i];
            if (w.Hwnd == IntPtr.Zero) continue;
            if (dismissed != null && dismissed.ContainsKey(w.Hwnd)) continue;   // 这次预览里已经被 ✕ 掉了
            if (!Native.IsWindow(w.Hwnd)) continue;            // 已经关掉了
            if (!Native.IsWindowVisible(w.Hwnd)) continue;     // 隐藏到托盘 / 关窗只是隐藏
            if (!Native.IsIconic(w.Hwnd)) { skipped++; continue; }   // 还开在屏幕上：不算"最小化预览"
            if (!string.IsNullOrEmpty(exe) && !OwnedByExe(w.Hwnd, exe)) continue;   // HWND 被别的窗口复用了
            var title = string.IsNullOrWhiteSpace(w.Title) ? $"{entry.Name}（窗口 {items.Count + 1}）" : w.Title;
            items.Add(new PreviewItem { Hwnd = w.Hwnd, Title = title, Minimized = true });
        }
        return items;
    }

    /// <summary>这个 hwnd 现在的属主进程是不是还是这个应用（挡住 HWND 被系统回收复用）。</summary>
    private static bool OwnedByExe(IntPtr hwnd, string exe)
    {
        try
        {
            // 按身份比（普通应用 = 进程 exe，和以前一样；python 脚本应用 = 脚本路径）
            var path = RunningApps.IdentityPathOfHwnd(hwnd);
            return !string.IsNullOrEmpty(path) && string.Equals(path, exe, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 被用户 ✕ 掉、但窗口本身还没真消失的窗口。带两个额外状态：
    ///  · <see cref="Pid"/>：挡住 HWND 被系统回收后复用（同 hwnd 换了进程就不是原来那个窗口了）；
    ///  · <see cref="At"/>/<see cref="Restored"/>：✕ 的时刻，以及用户是否**自己**把它还原回屏幕过。
    /// 只要没真关掉，它就一直不进预览；想让它重新出现，必须"用户还原回屏幕 → 再自己最小化"。
    /// ✕ 之后 <see cref="DismissedGrace"/> 内的状态变化一律不算还原（应用处理 WM_CLOSE 时会 hide / 瞬间还原，
    /// 用户 12-04 复测：旧逻辑就在这个抖动窗口里把记录清掉，0.3s 内卡片就被 live 枚举刷回 2 张）。
    /// </summary>
    private sealed class DismissedWindow
    {
        public uint Pid;
        public double At;           // ✕ 的时刻（秒）：保护期内一律不判"用户还原"
        public bool Restored;       // 用户自己还原回屏幕过（再最小化之后才允许重新出现）
    }

    private readonly Dictionary<IntPtr, DismissedWindow> _previewDismissed = new();

    /// <summary>✕ 之后这段时间内的可见性/最小化变化都不算"用户还原"（关窗过程本身的抖动）。</summary>
    private const double DismissedGrace = 0.8;

    /// <summary>
    /// 维护"被叉掉"名单。只有三种情况作废：
    ///  1. 窗口真没了（销毁，或 HWND 被别的进程复用）；
    ///  2. 用户自己把它还原回屏幕（保护期外，观察到"可见且非最小化"）；
    ///  3. 上述还原之后，用户又重新最小化了它。
    /// 隐藏 / 关窗处理中的可见性抖动 / 保护期内的任何变化——都不作废，否则卡片会被实时枚举刷回来。
    /// </summary>
    private void PrunePreviewDismissed()
    {
        if (_previewDismissed.Count == 0) return;
        var now = _clock.Elapsed.TotalSeconds;
        foreach (var (hwnd, st) in _previewDismissed.ToList())
        {
            if (!Native.IsWindow(hwnd))
            {
                _previewDismissed.Remove(hwnd);      // 窗口真销毁了：这张卡本来也进不了预览
                continue;
            }
            Native.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid != 0 && st.Pid != 0 && pid != st.Pid)
            {
                _previewDismissed.Remove(hwnd);      // HWND 被复用成别的进程的窗口
                RunLog.AppendFly($"preview: dismissed hwnd={hwnd} reused by another process -> drop record");
                continue;
            }

            var visible = Native.IsWindowVisible(hwnd);
            var iconic = Native.IsIconic(hwnd);

            if (!st.Restored && now - st.At >= DismissedGrace && visible && !iconic)
            {
                st.Restored = true;                  // 保护期过后还"可见且非最小化" = 用户自己把它还原了
                RunLog.AppendFly($"preview: dismissed hwnd={hwnd} restored by user " +
                                 $"(will show again once minimized)");
            }

            if (st.Restored && visible && iconic)
            {
                _previewDismissed.Remove(hwnd);      // 用户还原后又自己最小化：允许它重新出现
                RunLog.AppendFly($"preview: dismissed hwnd={hwnd} re-minimized by user -> allow in preview");
            }
        }
    }

    /// <summary>
    /// 快照里一张卡都凑不出来时的补扫：实时枚举一次，如果确实有最小化窗口就当场弹预览。
    /// 旧代码在 items.Count &lt; 1 时直接 return，快照慢一拍（窗口刚最小化完 / 刚被枚举进来）
    /// 用户就得"再悬停一次"才看得到——用户反馈的"第一次只有一个、第二次才两个"就落在这条路径上。
    /// </summary>
    private void ShowPreviewIfLiveFindsAsync(DockEntry entry)
    {
        var exe = entry.ExePath;
        if (string.IsNullOrEmpty(exe)) return;
        var self = _hwnd;
        _ = Task.Run(() =>
        {
            List<AppWindow> mine;
            try
            {
                mine = RunningApps.Enumerate(self)
                    .Where(w => string.Equals(w.ExePath, exe, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
            catch
            {
                return;     // 枚举失败：这一轮就当没有，下一次悬停再试
            }
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_preview == null || _preview.IsOpen) return;                     // 期间已经弹出来了
                if (_mouseX == null || !ReferenceEquals(_previewWantEntry, entry)) return;  // 光标已经走了/换了图标
                if (!_entries.Contains(entry)) return;
                PrunePreviewDismissed();
                var items = BuildPreviewItems(entry, mine, out _, _previewDismissed);
                RunLog.AppendFly($"preview: first-scan {entry.Name} cards={items.Count} " +
                                 $"windows={mine.Count} src=live");
                if (items.Count < 1) return;
                entry.Windows = mine;
                ShowPreviewFor(entry);   // 这次快照里就有了，走正常弹出流程
            }));
        });
    }

    /// <summary>
    /// 悬停时把"这个应用到底有几个窗口"再对一次真窗口列表，结果不同就立刻重建卡片。
    /// 为什么需要：entry.Windows 只在刷新时才更新（兜底 4 秒一轮），于是
    ///  · 刚开的第二个窗口要等下一轮才进列表 → 两个都最小化，预览里却只有一张卡；
    ///  · 关掉的窗口要等下一轮才消失      → 关了一个，预览里还留着两张。
    /// 枚举在后台线程做（和 RefreshRunningCore 一样），只在卡片真的变了时才重建，避免抖动。
    /// force=false 时带 0.25s 节流：预览开着时跟踪定时器会反复调它，不能每次都枚举一遍全屏窗口。
    /// </summary>
    private void RefreshPreviewItemsSoon(DockEntry entry, bool force = false)
    {
        var exe = entry.ExePath;
        if (string.IsNullOrEmpty(exe)) return;
        var now = _clock.Elapsed.TotalSeconds;
        if (!force && string.Equals(_previewLiveExe, exe, StringComparison.OrdinalIgnoreCase) &&
            now - _previewLiveAt < 0.25) return;
        _previewLiveExe = exe;
        _previewLiveAt = now;

        var self = _hwnd;
        _ = Task.Run(() =>
        {
            List<AppWindow> mine;
            try
            {
                mine = RunningApps.Enumerate(self)
                    .Where(w => string.Equals(w.ExePath, exe, StringComparison.OrdinalIgnoreCase))
                    .ToList();
            }
            catch
            {
                return;     // 枚举失败就用缓存那份，下一次悬停再校正
            }
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_preview == null || !_preview.IsOpen || !ReferenceEquals(_previewEntry, entry)) return;
                entry.Windows = mine;    // 顺手把缓存的窗口列表也校正了（Dock 圆点/角标跟着变）
                PrunePreviewDismissed();
                var v = _visuals.FirstOrDefault(x => ReferenceEquals(x.Entry, entry));
                if (v == null) return;
                var items = BuildPreviewItems(entry, mine, out _, _previewDismissed);
                if (items.Count < 1)
                {
                    // 窗口全没了（都关了/都还原了/都隐藏了/都被叉掉了）：收起预览，别留着一排已经失效的卡片
                    RunLog.AppendFly($"preview: all windows gone -> hide {entry.Name} " +
                                     $"windows={mine.Count} dismissed={_previewDismissed.Count}");
                    HidePreview();
                    return;
                }
                var changed = items.Count != _preview.Items.Count ||
                              items.Any(i => !_preview.Items.Any(o => o.Hwnd == i.Hwnd));
                if (!changed)
                {
                    // 只在"补扫"的那一次留痕：记录卡片列表此刻是实时枚举确认过的（排查看时序问题时用）
                    if (force)
                        RunLog.AppendFly($"preview: live check {entry.Name} cards={items.Count} same=true " +
                                         $"windows={mine.Count} dismissed={_previewDismissed.Count}");
                    return;
                }

                var barTop = Height - BarBottomMargin - BarHeight;
                var centerX = Left + v.BaseCenter + v.CurOffset;
                var iconBottom = Top + barTop + v.CurTop + _iconSize;
                var iconTop = iconBottom - _iconSize * Math.Max(1.0, v.CurScale);
                _preview.ShowPreview(items, entry.Icon, centerX, iconTop - 8, MonitorRectDip());
                RunLog.AppendFly($"preview: refresh {entry.Name} cards={items.Count} src=live " +
                                 $"windows={mine.Count} dismissed={_previewDismissed.Count}");
                CapturePreviewThumbs(entry, items);
            }));
        });
    }

    /// <summary>缩略图在后台并行抓（PrintWindow 一个窗口 100~300ms，串联 3 个窗口要 1 秒，太慢）。</summary>
    private void CapturePreviewThumbs(DockEntry entry, List<PreviewItem> items)
    {
        var targets = items.Select(i => (i.Hwnd, i.Minimized)).ToList();
        var now = _clock.Elapsed.TotalSeconds;

        // 6 秒内抓过的画面直接用：反复扫过同一排图标不该每次都重新抓一遍
        var cached = new Dictionary<int, BitmapSource>();
        for (var i = 0; i < targets.Count; i++)
        {
            if (_previewThumbCache.TryGetValue(targets[i].Hwnd, out var c) && now - c.At < PreviewThumbTtl)
                cached[i] = c.Shot;
        }
        if (cached.Count > 0)
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (_preview == null || !_preview.IsOpen || !ReferenceEquals(_previewEntry, entry)) return;
                foreach (var kv in cached) _preview.SetThumb(targets[kv.Key].Hwnd, kv.Value);
            }));
        }

        var todo = Enumerable.Range(0, targets.Count).Where(i => !cached.ContainsKey(i)).ToList();
        if (todo.Count == 0) return;

        var hwnds = targets.Select(t => t.Hwnd).ToList();
        var mins = targets.Select(t => t.Minimized).ToList();
        Task.Run(() =>
        {
            var shots = new (int Index, BitmapSource Shot)[todo.Count];
            Parallel.For(0, todo.Count, k =>
            {
                var i = todo[k];
                try
                {
                    BitmapSource? shot = null;
                    // 最小化窗口系统不合成，现抓基本是小条/黑图：先用窗口还看得见时存下的画面
                    // （最小化动画快照 + 预存缩略图，新的在前），逐张挑第一张"有内容"的。
                    // "白板/黑板帧"只在预览这一侧过滤，动画替身画面不能用这条判据。
                    if (mins[i])
                    {
                        // 最小化窗口优先 DWM 现取：系统那份画面最准，也不用等"最小化动画的快照"
                        var dwm = RunningApps.CaptureViaDwm(hwnds[i], PreviewThumbWidth);
                        if (dwm != null) shot = dwm;
                    }
                    foreach (var stored in shot != null
                                 ? new List<BitmapSource>()
                                 : RunningApps.GetStoredShots(hwnds[i], TimeSpan.FromMinutes(30)))
                    {
                        if (RunningApps.IsUnusableShot(stored)) continue;
                        shot = stored;
                        break;
                    }
                    // 没有存图再现抓（Capture 已按还原尺寸建位图）。重试给 DWM 时间把内容画上去。
                    for (var attempt = 0; shot == null && attempt < 4; attempt++)
                    {
                        if (attempt > 0) Thread.Sleep(attempt == 1 ? 90 : 220);
                        var live = RunningApps.Capture(hwnds[i]);
                        if (live != null && !RunningApps.IsUnusableShot(live)) shot = live;
                    }
                    if (shot == null)
                    {
                        RunLog.AppendFly($"preview: thumb failed hwnd={hwnds[i]} minimized={mins[i]} (keep placeholder)");
                        return;
                    }
                    var scaled = RunningApps.Downscale(shot, PreviewThumbWidth) ?? shot;
                    shots[k] = (i, scaled);
                }
                catch
                {
                    // 单个窗口抓图失败 → 这张卡保留应用图标占位
                }
            });
            var got = shots.Where(s => s.Shot != null).ToList();
            Dispatcher.BeginInvoke(new Action(() =>
            {
                foreach (var (index, shot) in got)
                    _previewThumbCache[hwnds[index]] = (shot, _clock.Elapsed.TotalSeconds);
                PruneThumbCache();
                // 抓完时预览可能已经收起/换成别的应用：只补还给同一个应用
                if (_preview == null || !_preview.IsOpen || !ReferenceEquals(_previewEntry, entry)) return;
                foreach (var (index, shot) in got) _preview.SetThumb(hwnds[index], shot);
                RunLog.AppendFly($"preview: thumbs {entry.Name} ready={got.Count}/{targets.Count} " +
                                 $"cached={cached.Count}");
            }));
        });
    }

    private void PruneThumbCache()
    {
        var now = _clock.Elapsed.TotalSeconds;
        foreach (var key in _previewThumbCache.Where(kv => now - kv.Value.At > PreviewThumbTtl)
                     .Select(kv => kv.Key).ToList())
            _previewThumbCache.Remove(key);
        if (_previewThumbCache.Count <= 32) return;
        foreach (var key in _previewThumbCache.OrderBy(kv => kv.Value.At).Take(_previewThumbCache.Count - 32)
                     .Select(kv => kv.Key).ToList())
            _previewThumbCache.Remove(key);
    }

    private static BitmapSource? DownscaleShot(BitmapSource shot, int targetWidth)
    {
        try
        {
            if (shot.PixelWidth <= targetWidth) return shot;
            var scale = (double)targetWidth / shot.PixelWidth;
            var tb = new TransformedBitmap(shot, new ScaleTransform(scale, scale));
            tb.Freeze();
            return tb;
        }
        catch
        {
            return shot;
        }
    }

    /// <summary>图标所在显示器的整块矩形（DIP）：预览窗口不能跑到屏幕外。</summary>
    private Rect MonitorRectDip()
    {
        try
        {
            var mon = Native.MonitorFromWindow(_hwnd, Native.MONITOR_DEFAULTTONEAREST);
            var info = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
            if (Native.GetMonitorInfoW(mon, ref info))
            {
                var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
                if (dpi <= 0) dpi = 1;
                var r = info.rcMonitor;
                return new Rect(r.Left / dpi, r.Top / dpi, r.Width / dpi, r.Height / dpi);
            }
        }
        catch
        {
            // 拿不到显示器信息就用主屏工作区兜底
        }
        var wa = SystemParameters.WorkArea;
        return new Rect(wa.Left, wa.Top, wa.Width, wa.Height);
    }

    private void StartPreviewTracking()
    {
        if (_previewTrackTimer == null)
        {
            _previewTrackTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(55),
            };
            _previewTrackTimer.Tick += (_, _) => TrackPreviewOpen();
        }
        _previewTrackTimer.Start();
    }

    /// <summary>
    /// 预览开着时的收放判定：光标在图标上或在卡片上就留着，两处都不在且超过宽限期才收。
    /// 用全局光标 + 物理像素矩形，避开"Dock 和预览窗口 DPI 可能不同"的换算错误。
    /// </summary>
    private void TrackPreviewOpen()
    {
        if (_preview == null || !_preview.IsOpen || _previewEntry == null)
        {
            _previewTrackTimer?.Stop();
            return;
        }
        var entry = _previewEntry;
        if (!_entries.Contains(entry) || !IsPreviewCandidate(entry))
        {
            HidePreview();      // 窗口被关掉/应用退出：预览内容已经不对了
            return;
        }

        // 预览开着时持续对真窗口列表：用户在别处关掉一个窗口、新开一个窗口，
        // 卡片必须马上跟上（以前要等下一次悬停才校正，表现就是"关了窗口预览还是两个"）。
        // 内部带 0.25s 节流，这里每 55ms 调一次也不会把全屏窗口枚举跑爆。
        PrunePreviewDismissed();     // 被叉掉的窗口如果被还原/隐藏/销毁了，就重新听真窗口列表的
        RefreshPreviewItemsSoon(entry);

        if (!Native.GetCursorPos(out var pt)) return;

        var inside = _preview.ContainsScreenPx(new Point(pt.X, pt.Y));
        if (!inside && _hwnd != IntPtr.Zero && Native.GetWindowRect(_hwnd, out var wr))
            inside = pt.X >= wr.Left && pt.X <= wr.Right && pt.Y >= wr.Top && pt.Y <= wr.Bottom;
        if (inside)
        {
            _previewOutsideSince = 0;
            return;
        }

        var now = _clock.Elapsed.TotalSeconds;
        if (_previewOutsideSince <= 0)
        {
            _previewOutsideSince = now;
            return;
        }
        if (now - _previewOutsideSince >= PreviewLeaveGrace) HidePreview();
    }

    private void HidePreview()
    {
        var had = _previewEntry != null || (_preview?.IsOpen ?? false);
        _previewEntry = null;
        _previewWantEntry = null;
        _previewLiveTried = null;
        _hoverPin = null;
        _previewOutsideSince = 0;
        _previewTrackTimer?.Stop();
        try { _preview?.HidePreview(); } catch { }
        if (!had) return;
        _gpu?.SetPin(null);     // 渲染线程把放大量缓缓落回 0
    }

    /// <summary>点了预览里的某张卡片：激活那个窗口（最小化的走"从图标里长回来"）。</summary>
    private void OnPreviewChosen(PreviewItem item)
    {
        var entry = _previewEntry;
        HidePreview();
        if (entry == null) return;
        var win = entry.Windows.FirstOrDefault(w => w.Hwnd == item.Hwnd);
        RunLog.AppendFly($"preview: click {entry.Name} hwnd={item.Hwnd} title=\"{item.Title}\" " +
                         $"minimized={item.Minimized} found={win != null}");
        if (win == null) return;
        try
        {
            ClearAppBadge(entry);
            // ProcessExe：python 脚本应用给的是解释器路径 —— 顶栏那边是按进程 exe 认应用的
            AppOpenedByUser?.Invoke(entry.ProcessExe, win.Hwnd);
        }
        catch
        {
            // 角标/通知联动失败不影响切换窗口
        }
        // 台前调度开着：点预览卡片 = 切到那一组（最小化的由它还原上舞台，别播 genie）
        if (StageManagerOn && _stage is { Enabled: true } && _stage.TryHandleDockClick(entry.ExePath, win.Hwnd,
                Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))) return;
        // 台前调度开着时不要播 genie：它和舞台交接会叠成两段动画（界面闪一下）
        if (win.Minimized && !_busyRestoring && !_busyMinAnim && !_animLayerBusy && !StageManagerOn)
            AnimateRestore(entry, win);
        else
            RunningApps.Activate(win.Hwnd);
    }

    /// <summary>
    /// 点了预览卡片右上角的 ✕：真的把那个窗口关掉。
    /// 走 WM_CLOSE（等同于点窗口自己的关闭按钮），所以有未保存内容的应用照样会弹确认，
    /// 不会像 TerminateProcess 那样把用户的东西直接丢掉。
    /// 这次不收起整块预览：只让被点的那张卡缩小淡出、面板跟着变窄，剩下的窗口卡片留着。
    /// </summary>
    private void OnPreviewCloseRequested(PreviewItem item)
    {
        var name = _previewEntry?.Name ?? "?";
        RunLog.AppendFly($"preview: close {name} hwnd={item.Hwnd} title=\"{item.Title}\" minimized={item.Minimized}");
        // 记进"被叉掉"的名单：很多应用（Electron 系尤其）收到 WM_CLOSE 只是把自己隐藏、
        // 甚至直接忽略，窗口会继续活在枚举结果里。只靠"窗口是否还存在"过滤，就会出现
        // 用户 12-04 反馈的"叉掉一个，重新悬停又变回两个窗口，其中一张还是应用图标占位"。
        // 记录带 pid：同一个 hwnd 后来被系统复用给别的进程时，能认出"这不是原来那个窗口"。
        Native.GetWindowThreadProcessId(item.Hwnd, out var closedPid);
        _previewDismissed[item.Hwnd] = new DismissedWindow
        {
            Pid = closedPid,
            At = _clock.Elapsed.TotalSeconds,      // 保护期起点：关窗过程的抖动不算"用户还原"
        };

        var left = _preview?.Items.Count ?? 0;
        if (_preview != null && left <= 1)
        {
            HidePreview();      // 只剩这一张：整块收起
        }
        else
        {
            try { _preview?.RemoveCard(item.Hwnd); } catch { /* 动画失败不影响关窗 */ }
        }

        try
        {
            Native.PostMessageW(item.Hwnd, (uint)Native.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("preview: close failed " + ex.Message);
            return;
        }
        // 关了之后图标/卡片要跟着变：给目标一点时间处理 WM_CLOSE（可能弹"未保存"确认框）再刷一次。
        // 同时把"到底关掉没有"记进日志——这一行就是排查"叉掉的窗口又回来"的直接证据：
        // alive=True 说明应用没真销毁窗口，那张卡是被 _previewDismissed 压着的。
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            var alive = Native.IsWindow(item.Hwnd);
            var visible = alive && Native.IsWindowVisible(item.Hwnd);
            var iconic = alive && Native.IsIconic(item.Hwnd);
            RunLog.AppendFly($"preview: close result hwnd={item.Hwnd} alive={alive} visible={visible} iconic={iconic} " +
                             $"dismissed={_previewDismissed.Count} " +
                             $"-> {(!alive || !visible ? "gone" : "still open (kept out of preview)")}");
            RefreshRunning();
        };
        timer.Start();
    }

    private void OnMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left) return;
        if (_dragging)
        {
            e.Handled = true;
            FinishDrag();
            return;
        }
        if (_dragArmed)
        {
            _dragArmed = false;
            _dragEntry = null;
            _dragVisual = null;
        }
        var idx = HitIndex(e.GetPosition(Bar).X);
        if (idx < 0) return;
        e.Handled = true;
        if (_previewEntry != null) HidePreview();     // 直接点图标：收起预览，按"打开应用"处理
        // 点击是唯一会让 Dock 直接执行外部动作的入口，这里兜住所有异常：
        // 单个动作失败只写日志，绝不能让桌面上的任务栏被"顺手恢复"（表现为 Dock 突然消失）。
        try
        {
            ActivateEntry(_visuals[idx].Entry, fromIcon: true);
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"click ERROR {ex.GetType().Name}: {ex.Message}");
            RunLog.AppendFly("click ERROR stack: " +
                             (ex.StackTrace ?? "").Replace("\r", "").Replace("\n", " | "));
        }
    }

    /// <summary>
    /// 拖拽松手：在 Dock 内 → 重排（并固定），动画归位；在拖出区 → 缩小淡出后移除。
    /// </summary>
    private void CancelDrag()
    {
        _dragArmed = _dragging = _dragOut = false;
        _dragEntry = null;
        _dragVisual = null;
        if (IsMouseCaptured) ReleaseMouseCapture();
        _gpu?.UpdateDrag(false, 0, false, -1);
        LayoutVisuals();
    }

    private void FinishDrag()
    {
        // 防重入：ReleaseMouseCapture() 会同步触发 LostMouseCapture，那边也会调 FinishDrag。
        if (_finishingDrag) return;
        _finishingDrag = true;
        try
        {
            FinishDragCore();
        }
        finally
        {
            _finishingDrag = false;
        }
    }

    /// <summary>拖拽中鼠标捕获被系统抢走时的标记（见构造函数里的 LostMouseCapture）。</summary>
    private bool _finishingDrag;

    private void FinishDragCore()
    {
        var entry = _dragEntry;
        var visual = _dragVisual;
        var from = entry == null ? -1 : _entries.IndexOf(entry);
        if (from < 0) { CancelDrag(); return; }
        var to = _dragToIndex;
        var outZone = _dragOut;
        var dropX = _dragX;

        // 先清状态再释放捕获：否则 ReleaseMouseCapture 触发的 LostMouseCapture 会看到 _dragging 还是 true。
        _dragging = false;
        _dragArmed = false;
        _dragEntry = null;
        _dragVisual = null;
        _dragOut = false;

        // 拖出移除：直接关掉拖拽态（没有重排，不需要归位动画）。
        // 重排则相反 —— **不能在换场景之前关拖拽态**（用户 12-05 反馈"松手时图标闪跳一下再替换"）：
        // 关早了，渲染线程会抢出一帧「拖拽已关、场景还是旧的」，那一帧让位偏移全部归零，
        // 已经让开的图标瞬间弹回原槽，下一帧才滑出去。
        // 所以这里只"挂起"松手（ArmDrop），由下面 LayoutVisuals → UpdateScene 在同一个锁里
        // 一起完成「关拖拽态 + 抓归位快照 + 换新场景」—— 让位动画里别的图标已经滑开了，直接落进去。
        if (entry == null || outZone)
            _gpu?.UpdateDrag(false, 0, false, -1);
        else
            _gpu?.ArmDrop(from, dropX * ScreenDpi, -8 * ScreenDpi, 1.14);

        if (IsMouseCaptured) ReleaseMouseCapture();
        if (entry == null) return;

        if (outZone)
        {
            RunLog.AppendFly($"drag: remove {entry.Name} (out)");
            PlayRemovePulse(visual, () => RemoveEntry(entry, persist: true));
            return;
        }

        // 临时文件项只许拖出收起（上面 outZone 已处理）；拖回条内不重排、更不触发下面"拖动即固定"，回临时区归位
        if (entry.IsTempFile)
        {
            EnsureTrashLast();
            SyncVisualOrder();
            LayoutVisuals();
            _dragSettleUntil = _clock.Elapsed.TotalMilliseconds + 260;
            _mouseX = null;
            _gpu?.SetMouse(null);
            return;
        }

        if (from >= 0 && from < _entries.Count)
        {
            _entries.RemoveAt(from);
            // 启动台固定占 0 号位，废纸篓固定占末位：插入点只能在 [1, 末位-1] 之间
            var maxInsert = _entries.Count - _entries.Count(e => e.IsTrash || e.IsDesktop);
            var insert = Math.Max(1, Math.Clamp(to, 0, Math.Max(1, maxInsert)));
            _entries.Insert(insert, entry);
            RunLog.AppendFly($"drag: reorder {entry.Name} {from}->{insert} (dropX={dropX:0})");
        }
        EnsureTrashLast();
        // 拖动即固定（macOS 语义：把运行中应用的图标拖一下就会留在 Dock 上）
        entry.Pinned = true;
        entry.Dynamic = false;
        SavePinned();

        SyncVisualOrder();      // 重排只调顺序，不重传纹理（整排重建会让图标闪一下）
        LayoutVisuals();        // UpdateScene 消费 settle 快照，图标从旧位置滑到新槽位（200ms ease-out，渲染线程跑）
        _dragSettleUntil = _clock.Elapsed.TotalMilliseconds + 260;

        _mouseX = null;
        _gpu?.SetMouse(null);
    }

    /// <summary>拖出移除的小动画：缩小 + 淡出，结束后再真正删除条目。</summary>
    private void PlayRemovePulse(IconVisual? v, Action done)
    {
        if (v == null || _gpu == null)
        {
            done();
            return;
        }
        _gpu.RemovePulse(GpuKeyFor(v.Entry), done);
    }

    /// <summary>废纸篓永远排在最后一个（运行中应用是追加到末尾的，追加完要把废纸篓换回末位）。</summary>
    private void EnsureTrashLast()
    {
        var trash = _entries.FirstOrDefault(e => e.IsTrash);
        if (trash == null) return;
        if (!ReferenceEquals(_entries[^1], trash))
        {
            _entries.Remove(trash);
            _entries.Add(trash);
        }
        if (_desktopEntry != null && _entries[^2] != _desktopEntry && _entries.Remove(_desktopEntry))
            _entries.Insert(_entries.Count - 1, _desktopEntry);
        // 临时文件项抱团排在桌面项/废纸篓前面：一批复制进来整体替换，不散到应用区里
        var temps = _entries.Where(e => e.IsTempFile).ToList();
        if (temps.Count > 0)
        {
            foreach (var t in temps) _entries.Remove(t);
            var anchor = _desktopEntry != null && _entries.Contains(_desktopEntry) ? _desktopEntry : trash;
            var at = _entries.IndexOf(anchor);
            if (at < 0) at = _entries.Count;
            _entries.InsertRange(at, temps);
        }
    }

    /// <summary>从 Dock 移除一项：固定的写配置；运行中的应用记住本次会话不再显示（退出后清空）。</summary>
    private void RemoveEntry(DockEntry entry, bool persist)    {
        if (!_entries.Remove(entry)) return;
        if (persist)
        {
            if (entry.Pinned) SavePinned();
            else if (!entry.IsFileItem && !string.IsNullOrEmpty(entry.ExePath)) _hiddenExe.Add(entry.ExePath);   // 文件项的"路径"不是进程 exe，不能进隐藏名单
        }
        RemoveVisualsFor(new[] { entry });   // 只摘掉这一个，其余图标原样不动
        LayoutVisuals();
        _mouseX = null;
        _gpu?.SetMouse(null);
        RunLog.AppendFly($"dock: entry removed {entry.Name} pinned={entry.Pinned}");
    }

    /// <summary>把当前所有固定项（含顺序）写进 dock.json。</summary>
    private void SavePinned()
    {
        try
        {
            var cfg = new DockConfig
            {
                Pinned = _entries.Where(e => e.Pinned).Select(e => new DockConfig.PinnedItem
                {
                    Path = e.LaunchTarget ?? e.ExePath ?? "",
                    Name = e.Name,
                    Exe = e.LauncherExe ?? e.ExePath,
                    Args = e.LaunchArgs,             // python 脚本应用：没有它启动的就只是光秃秃的解释器
                    WorkDir = e.WorkDir,
                    Kind = e.IsFileItem ? "file" : null   // 文件项重启后仍按文件打开，而不是当成应用启动
                }).ToList()
            };
            if (!cfg.Save())
            {
                NotificationBanner.Show(new BannerSpec { App = "Dock", Title = "固定项保存失败",
                    Body = "本次调整可能在重启后丢失，请检查配置文件是否可写。", Warn = true });
                return;
            }
            RunLog.AppendFly($"config: saved {cfg.Pinned.Count} pinned");
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("config: save failed " + ex.Message);
        }
    }

    // ---------------- 剪贴板临时图标（复制文件/路径 → 右端临时项，点击打开）----------------
    //
    // 设计要点：
    // - 只监听不轮询：AddClipboardFormatListener + WM_CLIPBOARDUPDATE，复制瞬间才读一次，平时零开销。
    // - 认两种来源：资源管理器复制的文件/文件夹（FileDrop）、整段就是路径的文本（见 ClipboardPaths）。
    //   普通文字读完解析为空就结束，临时图标也不动（复制普通文字不该把刚复制的安装包冲掉）。
    // - 临时项 IsTempFile=true、不写 dock.json，下一批替换上一批；右键"固定到 Dock"才转正为文件固定项。
    // - 复制本身绝不打开任何东西；只有用户点临时图标才 ShellExecute（安装包点了才走安装/UAC）。

    /// <summary>开始监听剪贴板变化（幂等；关开关、退出时停）。序列号基线在启动时记下，
    /// 启动前就躺在剪贴板里的旧内容不会一开机就冒图标。</summary>
    private void StartClipboardListening()
    {
        if (_clipListening || _hwnd == IntPtr.Zero) return;
        _clipSource ??= HwndSource.FromHwnd(_hwnd);
        _clipSource?.AddHook(ClipboardWndProc);
        if (Native.AddClipboardFormatListener(_hwnd))
        {
            _clipListening = true;
            _clipSeq = Native.GetClipboardSequenceNumber();
            if (_clipTimer == null)
            {
                _clipTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
                _clipTimer.Tick += ClipTimerTick;
            }
            RunLog.AppendFly("clipboard: listening");
        }
        else
        {
            _clipSource?.RemoveHook(ClipboardWndProc);
            RunLog.AppendFly("clipboard: AddClipboardFormatListener failed");
        }
    }

    private void StopClipboardListening()
    {
        try { _clipTimer?.Stop(); } catch { }
        _clipListening = false;
        if (_hwnd != IntPtr.Zero)
        {
            try { Native.RemoveClipboardFormatListener(_hwnd); } catch { }
        }
        try { _clipSource?.RemoveHook(ClipboardWndProc); } catch { }
    }

    private IntPtr ClipboardWndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // 有的程序是分几次写剪贴板、连发好几下，统一防抖 150ms 后只读最后一次
        if (msg == Native.WM_CLIPBOARDUPDATE && _clipListening)
        {
            _clipTimer?.Stop();
            _clipTimer?.Start();
        }
        return IntPtr.Zero;
    }

    private void ClipTimerTick(object? sender, EventArgs e)
    {
        _clipTimer?.Stop();
        if (!_clipListening) return;
        uint seq;
        try { seq = Native.GetClipboardSequenceNumber(); }
        catch { return; }
        if (seq == _clipSeq) return;   // 没变（比如只是抖动重入）：不重复读

        List<string>? paths = null;
        try
        {
            // 资源管理器复制文件/文件夹优先：这是 FileDrop，带完整路径列表
            if (Clipboard.ContainsFileDropList())
            {
                var list = Clipboard.GetFileDropList();
                if (list != null && list.Count > 0)
                    paths = list.Cast<string>().ToList();
            }
            if (paths == null && Clipboard.ContainsText())
                paths = ClipboardPaths.ParseText(Clipboard.GetText());
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // 剪贴板正忙（别的程序写到一半）：稍等重试两次，还不行就认下序列号别死循环
            if (_clipRetry < 2)
            {
                _clipRetry++;
                _clipTimer?.Start();
            }
            else
            {
                _clipRetry = 0;
                _clipSeq = seq;
            }
            return;
        }
        catch (Exception ex)
        {
            _clipRetry = 0;
            _clipSeq = seq;
            RunLog.AppendFly("clipboard: read failed " + ex.GetType().Name);
            return;
        }
        _clipRetry = 0;
        _clipSeq = seq;
        if (paths == null || paths.Count == 0) return;   // 普通文字：什么都不显示，临时图标也不动
        _ = ShowTempFilesAsync(paths, "clipboard");
    }

    /// <summary>把一批路径显示成临时图标（剪贴板与拖入共用）。存在性在后台查（UNC 路径能卡几秒，
    /// 不能放在 UI 线程）；查完回 UI 线程替换上一批临时项。调用方必须在 UI 线程。</summary>
    private async Task ShowTempFilesAsync(IReadOnlyList<string> rawPaths, string source)
    {
        try
        {
            var candidates = rawPaths
                .Where(p => !string.IsNullOrWhiteSpace(p))
                .Take(MaxTempFiles)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (candidates.Count == 0) return;
            var ready = await Task.Run(() =>
            {
                var ok = new List<string>();
                foreach (var p in candidates)
                {
                    bool exists = false;
                    try { exists = File.Exists(p) || Directory.Exists(p); } catch { }
                    if (exists) ok.Add(p);
                }
                return ok;
            });
            if (ready.Count == 0) return;
            ApplyTempFiles(ready, source);
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("clipboard: show failed " + ex.GetType().Name + " " + ex.Message);
        }
    }

    /// <summary>把已校验存在的一批路径落到 Dock 右端：替换旧临时批（已固定的文件项不动），
    /// 已在 Dock 上同路径的条目只弹跳不重复加图标。</summary>
    private void ApplyTempFiles(List<string> paths, string source)
    {
        var keep = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        var removed = _entries
            .Where(e => e.IsTempFile && !keep.Contains(e.LaunchTarget ?? ""))
            .ToList();
        foreach (var r in removed) _entries.Remove(r);

        var added = new List<DockEntry>();
        var bounce = new List<DockEntry>();
        foreach (var p in paths)
        {
            var sameFile = _entries.FirstOrDefault(e => e.IsFileItem &&
                string.Equals(e.LaunchTarget, p, StringComparison.OrdinalIgnoreCase));
            if (sameFile != null) { bounce.Add(sameFile); continue; }
            var sameApp = _entries.FirstOrDefault(e => !e.IsFileItem &&
                (string.Equals(e.ExePath, p, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(e.LaunchTarget, p, StringComparison.OrdinalIgnoreCase)));
            if (sameApp != null) { bounce.Add(sameApp); continue; }

            var entry = new DockEntry
            {
                Name = TempDisplayName(p),
                ExePath = p,
                LaunchTarget = p,
                Icon = Shortcuts.IconForPathCached(p),
                IsFileItem = true,
                IsTempFile = true
            };
            var trashAt = _entries.FindIndex(e => e.IsTrash);
            if (trashAt < 0) _entries.Add(entry);
            else _entries.Insert(trashAt, entry);
            added.Add(entry);
        }

        if (removed.Count == 0 && added.Count == 0)
        {
            foreach (var b in bounce) BounceEntry(b, 2);
            if (bounce.Count > 0)
                RunLog.AppendFly($"clipboard: already on dock ({source}) [{string.Join(",", paths.Select(Path.GetFileName))}]");
            ResetTempExpireTimer();
            return;
        }

        EnsureTrashLast();   // 临时项统一收拢到桌面项/废纸篓前面
        if (removed.Count > 0) RemoveVisualsFor(removed);
        if (added.Count > 0) AddVisualsFor(added);
        LayoutVisuals();
        foreach (var b in bounce) BounceEntry(b, 2);
        foreach (var a in added) BounceEntry(a, 2);
        RunLog.AppendFly($"clipboard: temp +{added.Count} -{removed.Count} ({source}) " +
                         $"[{string.Join(",", added.Select(a => Path.GetFileName(a.LaunchTarget ?? "")))}]");
        ResetTempExpireTimer();
    }

    /// <summary>临时图标寿命计时：还有临时项就重新计 10 秒，没有就停表。</summary>
    private void ResetTempExpireTimer()
    {
        if (!_entries.Any(e => e.IsTempFile))
        {
            try { _tempExpireTimer?.Stop(); } catch { }
            return;
        }
        if (_tempExpireTimer == null)
        {
            _tempExpireTimer = new DispatcherTimer();
            _tempExpireTimer.Tick += TempExpireTick;
        }
        _tempExpireTimer.Stop();
        _tempExpireTimer.Interval = TimeSpan.FromMilliseconds(TempFileLifetimeMs);
        _tempExpireTimer.Start();
    }

    private void TempExpireTick(object? sender, EventArgs e)
    {
        _tempExpireTimer?.Stop();
        ClearTempFiles();
        RunLog.AppendFly("clipboard: temp expired");
    }

    /// <summary>收起全部临时图标（到期或关开关时用）：只动临时项，固定的文件项和应用项都不受影响。</summary>
    private void ClearTempFiles()
    {
        try { _tempExpireTimer?.Stop(); } catch { }
        var temps = _entries.Where(e => e.IsTempFile).ToList();
        if (temps.Count == 0) return;
        foreach (var t in temps) _entries.Remove(t);
        RemoveVisualsFor(temps);
        LayoutVisuals();
        RunLog.AppendFly($"clipboard: cleared {temps.Count} temp");
    }

    private static string TempDisplayName(string p)
    {
        try
        {
            if (Directory.Exists(p))
            {
                var n = Path.GetFileName(p.TrimEnd('\\', '/'));
                return string.IsNullOrEmpty(n) ? p : n;
            }
            var stem = Path.GetFileNameWithoutExtension(p);
            return string.IsNullOrEmpty(stem) ? Path.GetFileName(p) : stem;
        }
        catch { return p; }
    }

    /// <summary>文件项点击：直接用默认程序打开文件/文件夹本身（安装包走正常安装流程）。
    /// 失败（文件被删/移动）弹横幅说明，临时项顺手收掉，免得留个点不动的死图标。</summary>
    private void OpenFileItem(DockEntry entry)
    {
        var path = entry.LaunchTarget ?? entry.ExePath;
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
            RunLog.AppendFly($"fileitem: open {Path.GetFileName(path)}");
            BounceEntry(entry, 2);
        }
        catch (Exception ex)
        {
            bool gone = !File.Exists(path) && !Directory.Exists(path);
            var code = (ex as System.ComponentModel.Win32Exception)?.NativeErrorCode;
            NotificationBanner.Show(new BannerSpec
            {
                App = "Dock",
                Title = $"无法打开 {entry.Name}",
                Body = gone ? "文件或文件夹不存在，可能已被移动或删除。"
                            : "请检查文件路径或访问权限。",
                Warn = true
            });
            RunLog.AppendFly($"fileitem: open FAILED {entry.Name} err={code?.ToString() ?? ex.GetType().Name} {ex.Message}");
            if (gone && entry.IsTempFile && _entries.Remove(entry))
            {
                RemoveVisualsFor(new[] { entry });
                LayoutVisuals();
            }
        }
    }

    /// <summary>文件项右键"打开所在文件夹"：文件夹本身就打开它；文件则在资源管理器里定位选中。</summary>
    private static void OpenContainingFolder(string path)
    {
        try
        {
            if (Directory.Exists(path))
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true })?.Dispose();
            else
                Process.Start("explorer.exe", "/select,\"" + path + "\"")?.Dispose();
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("fileitem: locate failed " + ex.Message);
        }
    }

    // ---------------- 点击行为 ----------------

    private const string MenuTemplateXaml = @"
<ControlTemplate xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
                 xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
                 TargetType='ContextMenu'>
  <Border Background='#F21B1B21' CornerRadius='12' BorderBrush='#3AFFFFFF' BorderThickness='1' Padding='5'>
    <StackPanel IsItemsHost='True' />
  </Border>
</ControlTemplate>";

    private const string MenuItemStyleXaml = @"
<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
       xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
       TargetType='MenuItem'>
  <Setter Property='OverridesDefaultStyle' Value='True' />
  <Setter Property='Foreground' Value='#F3F3F6' />
  <Setter Property='FontSize' Value='12.5' />
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='MenuItem'>
        <Border x:Name='Bd' Background='Transparent' CornerRadius='7' Padding='12,7' MinWidth='128'>
          <ContentPresenter ContentSource='Header' RecognizesAccessKey='False' VerticalAlignment='Center' />
        </Border>
        <ControlTemplate.Triggers>
          <Trigger Property='IsHighlighted' Value='True'>
            <Setter TargetName='Bd' Property='Background' Value='#2EFFFFFF' />
          </Trigger>
          <Trigger Property='IsEnabled' Value='False'>
            <Setter Property='Foreground' Value='#8CFFFFFF' />
            <Setter TargetName='Bd' Property='Padding' Value='12,3,12,2' />
          </Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>";

    internal static ContextMenu CreateMenu()
    {
        var menu = new ContextMenu
        {
            HasDropShadow = false,
            Template = (ControlTemplate)XamlReader.Parse(MenuTemplateXaml)
        };
        menu.Resources.Add(typeof(MenuItem), (Style)XamlReader.Parse(MenuItemStyleXaml));
        return menu;
    }

    /// <summary>菜单分隔线。现有菜单样式没给 Separator 写模板，用一条 1px 的禁用项代替。</summary>
    internal static MenuItem MenuSeparator() => new()
    {
        IsEnabled = false,
        Header = new Border
        {
            Height = 1,
            Background = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)),
            Margin = new Thickness(0, 3, 0, 3)
        }
    };

    /// <summary>图标右键：退出该应用。空白处不拦截，仍走 Dock 自带菜单（任务栏/退出 Dock）。</summary>
    private void OnMouseRightUp(object sender, MouseButtonEventArgs e)
    {
        var idx = HitIndex(e.GetPosition(Bar).X);
        if (idx < 0) return;
        e.Handled = true;

        var entry = _visuals[idx].Entry;
        var menu = CreateMenu();
        menu.PlacementTarget = Bar;
        menu.Placement = PlacementMode.MousePoint;

        if (entry.IsLaunchpad)
        {
            var focus = new MenuItem { Header = "聚焦搜索" };
            focus.Click += (_,_) => ShowSpotlight();
            menu.Items.Add(focus);
            var scenes = new MenuItem { Header = "工作场景" };
            scenes.Click += (_,_) => WorkScenes.ShowManager();
            menu.Items.Add(scenes);
            var openLp = new MenuItem { Header = "打开启动台" };
            openLp.Click += (_, _) => ToggleLaunchpad();
            menu.Items.Add(openLp);
            menu.IsOpen = true;
            return;
        }

        if (entry.IsDesktop)
        {
            var open = new MenuItem { Header = "在资源管理器中打开" };
            open.Click += (_,_) => DesktopStackWindow.OpenPath("shell:Desktop");
            var show = new MenuItem { Header = "显示桌面图标" };
            show.Click += (_,_) => RestoreDesktopIcons();
            menu.Items.Add(open);
            if (!DesktopIcons.IsVisible()) menu.Items.Add(show);
            menu.IsOpen = true;
            return;
        }
        if (entry.IsTrash)
        {
            menu.Items.Add(new MenuItem { Header = "废纸篓", IsEnabled = false });
            var open = new MenuItem { Header = "打开回收站" };
            open.Click += (_, _) => RecycleBin.Open();
            var empty = new MenuItem { Header = "清空回收站…" };
            empty.Click += (_, _) => EmptyRecycleBinWithConfirm();
            menu.Items.Add(open);
            menu.Items.Add(empty);
            menu.IsOpen = true;
            return;
        }

        // 文件项（复制/拖入来的普通文件）：没有应用进程/跳转列表，只给打开文件本身的几项；
        // 临时项多一个「固定到 Dock」，固定后和普通固定项一样写 dock.json（Kind=file）
        if (entry.IsFileItem)
        {
            var path = entry.LaunchTarget ?? entry.ExePath ?? "";
            menu.Items.Add(new MenuItem { Header = entry.Name, IsEnabled = false, ToolTip = path });
            var openFile = new MenuItem { Header = "打开" };
            openFile.Click += (_, _) => OpenFileItem(entry);
            menu.Items.Add(openFile);
            var locate = new MenuItem { Header = "打开所在文件夹" };
            locate.Click += (_, _) => OpenContainingFolder(path);
            menu.Items.Add(locate);
            menu.Items.Add(MenuSeparator());
            if (entry.IsTempFile)
            {
                var pinFile = new MenuItem { Header = "固定到 Dock" };
                pinFile.Click += (_, _) =>
                {
                    entry.IsTempFile = false;
                    entry.Pinned = true;
                    SavePinned();
                    BounceEntry(entry, 1);
                    RunLog.AppendFly($"fileitem: pin {entry.Name}");
                };
                menu.Items.Add(pinFile);
                var closeTemp = new MenuItem { Header = "关闭" };
                closeTemp.Click += (_, _) => RemoveEntry(entry, persist: true);
                menu.Items.Add(closeTemp);
            }
            else
            {
                var unpinFile = new MenuItem { Header = "从 Dock 移除" };
                unpinFile.Click += (_, _) => RemoveEntry(entry, persist: true);
                menu.Items.Add(unpinFile);
            }
            menu.IsOpen = true;
            return;
        }

        // 系统跳转列表（和系统任务栏右键一样）：最近关闭 / 任务 等分组。
        // 索引还没建好、或者这个应用根本没有跳转列表，就静默跳过，只显示下面自带那几项。
        var groups = JumpLists.Grouped(entry.ExePath);
        if (groups.Count > 0)
        {
            foreach (var (category, items) in groups)
            {
                menu.Items.Add(new MenuItem { Header = category, IsEnabled = false });
                foreach (var it in items)
                {
                    var mi = new MenuItem { Header = it.Title };
                    mi.Click += (_, _) => JumpLists.Launch(it);
                    menu.Items.Add(mi);
                }
            }
            menu.Items.Add(MenuSeparator());
        }

        menu.Items.Add(new MenuItem { Header = entry.Name, IsEnabled = false });

        // 固定 / 取消固定（固定项会写进 dock.json，重启后仍按这个顺序显示）
        var pin = new MenuItem { Header = entry.Pinned ? "从 Dock 移除" : "固定到 Dock" };
        pin.Click += (_, _) =>
        {
            if (entry.Pinned)
            {
                RemoveEntry(entry, persist: true);
            }
            else
            {
                entry.Pinned = true;
                entry.Dynamic = false;
                SavePinned();
                RunLog.AppendFly($"dock: pin {entry.Name}");
                BounceEntry(entry, 1);
            }
        };
        menu.Items.Add(pin);

        if (StageManagerOn && !string.IsNullOrWhiteSpace(entry.ExePath))
        {
            var (label, toggle) = AppSettings.Current.FloatingRuleItem(entry.ExePath);
            var rule = new MenuItem { Header = label, ToolTip = "下次打开时保留当前布局。点侧边卡片仍可切换。" };
            rule.Click += (_, _) => toggle();
            menu.Items.Add(rule);
        }

        // 打开 / 退出放在最底部（用户要求）：这是对"这个应用"最重的动作，和 macOS 一致
        // 后台/托盘驻留的应用主窗口已隐藏，entry.Running（只数可见窗口）为 false，
        // 菜单会误显「打开」且点不到退出——所以这里按"进程还在不在"判，
        // 有后台进程就给「退出应用」，QuitApp 内部再按 PID 快照收尾。
        var canQuit = entry.Running || HasRunningProcess(entry);
        var action = new MenuItem { Header = canQuit ? "退出应用" : "打开" };
        action.Click += (_, _) =>
        {
            if (canQuit) QuitApp(entry);
            else ActivateEntry(entry);
        };
        menu.Items.Add(action);

        menu.IsOpen = true;
    }

    // ---------------- 拖入添加（从桌面/资源管理器拖 .lnk/.exe 进 Dock）----------------

    private void OnDragOver(object sender, DragEventArgs e)
    {
        var hasFiles = e.Data.GetDataPresent(DataFormats.FileDrop);
        var overTrash = hasFiles && IsOverTrash(e.GetPosition(Bar).X);
        var overStack = hasFiles && OverDesktopStack(e);
        HoverDesktopStack(overStack);
        e.Effects = !hasFiles ? DragDropEffects.None
            : overStack ? DesktopStackWindow.TransferEffect(e, DesktopCatalog.Desktop, out _)
            : overTrash ? DragDropEffects.Move
            : DragDropEffects.Copy;
        if (overTrash != _dragOverTrash)
        {
            _dragOverTrash = overTrash;
            SetTrashOpen(overTrash);   // 掀盖 / 合盖
        }
        e.Handled = true;
    }

    /// <summary>拖着东西离开了 Dock 窗口：别再让废纸篓一直掀着盖。</summary>
    private void OnDragLeave(object sender, DragEventArgs e)
    {
        HoverDesktopStack(false);
        if (!_dragOverTrash) return;
        _dragOverTrash = false;
        SetTrashOpen(false);
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        HoverDesktopStack(false);
        if (OverDesktopStack(e))
        {
            DesktopStackWindow.AcceptDrop(e, DesktopCatalog.Desktop, _hwnd);
            _desktopPanel?.Dismiss();
            return;
        }
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || files.Length == 0) return;
        e.Handled = true;

        // 丢在废纸篓上：任何类型（文档、图片、文件夹、快捷方式）都进系统回收站
        if (IsOverTrash(e.GetPosition(Bar).X))
        {
            _dragOverTrash = false;
            RecycleDroppedFiles(files);
            return;
        }
        _dragOverTrash = false;
        SetTrashOpen(false);

        var p = e.GetPosition(Bar);
        var hit = HitIndex(p.X);
        var insert = hit >= 0 ? hit + 1 : _entries.Count;
        var added = 0;
        var tempFiles = new List<string>();
        foreach (var f in files)
        {
            var ext = Path.GetExtension(f).ToLowerInvariant();
            if (ext != ".lnk" && ext != ".exe")
            {
                // 普通文件/文件夹/安装包（.msi 等）：放行成临时图标，和复制的效果一致；
                // 存在性由 ShowTempFilesAsync 在后台统一查，这里只先攒着
                tempFiles.Add(f);
                continue;
            }
            var exe = ext == ".exe" ? f : Shortcuts.ResolveTarget(f);
            if (string.IsNullOrEmpty(exe)) continue;
            // 快捷方式指向 Python 解释器（目标 pythonw.exe、参数里带脚本）：按它启动的脚本认，
            // 和"固定运行中的应用"是同一套身份，运行起来的窗口才对得上这个图标。普通快捷方式不进这个分支。
            var originalExe = exe;
            exe = Shortcuts.WindowIdentity(exe);
            var launcher = originalExe != exe ? originalExe : null;
            var shortcutScript = RunningApps.IsScriptHost(exe) ? Shortcuts.ScriptOfShortcut(f) : null;
            if (shortcutScript != null)
            {
                RunningApps.RegisterScript(shortcutScript);
                exe = shortcutScript.Path;
            }
            if (_entries.Any(x => string.Equals(x.ExePath, exe, StringComparison.OrdinalIgnoreCase)))
            {
                // 已在 Dock：拖入只是把它移到插入点
                var existing = _entries.First(x => string.Equals(x.ExePath, exe, StringComparison.OrdinalIgnoreCase));
                if (_entries.IndexOf(existing) < insert) insert--;
                _entries.Remove(existing);
                insert = Math.Clamp(insert, 0, _entries.Count);
                _entries.Insert(insert, existing);
                insert++;
                if (launcher != null) existing.LauncherExe = launcher;
                if ((ext == ".lnk" || launcher != null) && string.IsNullOrEmpty(existing.LaunchArgs))
                {
                    existing.LaunchTarget = Shortcuts.PreserveLink(f);
                    existing.HostExe = shortcutScript?.Exe;
                }
                existing.Pinned = true;
                existing.Dynamic = false;
                continue;
            }
            var name = Path.GetFileNameWithoutExtension(f);
            var entry = new DockEntry
            {
                Name = name,
                ExePath = exe,
                LauncherExe = launcher,
                LaunchTarget = Shortcuts.PreserveLink(f),
                HostExe = shortcutScript?.Exe,
                Icon = Shortcuts.IconForPath(exe),
                Pinned = true,
                Dynamic = false
            };
            insert = Math.Clamp(insert, 0, _entries.Count);
            _entries.Insert(insert, entry);
            insert++;
            added++;
            RunLog.AppendFly($"dock: drop add {name} path={f}");
        }
        if (tempFiles.Count > 0)
        {
            // 临时项异步落位（存在性在后台查）；不等它，本批固定项先照常布局
            _ = ShowTempFilesAsync(tempFiles, "drop");
        }
        if (added == 0 && tempFiles.Count == 0)
        {
            RunLog.AppendFly($"dock: drop ignored {string.Join(",", files)}");
            return;
        }
        if (added == 0)
        {
            _mouseX = null;
            _gpu?.SetMouse(null);
            return;   // 纯临时项：布局交给 ApplyTempFiles 那边统一做
        }

        EnsureTrashLast();
        SavePinned();
        RebuildVisuals();
        LayoutVisuals();
        if (added > 0 && _entries.Count > 0)
        {
            var last = _entries[Math.Clamp(insert - 1, 0, _entries.Count - 1)];
            BounceEntry(last, 2);
        }
        _mouseX = null;
        _gpu?.SetMouse(null);
    }

    private void QuitApp(DockEntry entry)
    {
        var exePath = entry.ExePath;
        var isScriptHost = RunningApps.IsScriptHost(entry.ProcessExe ?? "");
        // 脚本身份条目：ExePath 是脚本文件；直接指向解释器的条目：ExePath 是 pythonw.exe 本身。
        var scriptIdentity = isScriptHost && !string.IsNullOrEmpty(exePath)
            && !exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

        // 0) 拍快照：entry.Windows（可见窗口）+ 同 exe 的隐藏窗口（托盘驻留时主窗不可见，
        //    Enumerate 已滤掉，只看 entry.Windows 会漏掉后台应用）；再按完整 exe 路径补一份
        //    进程 PID，无窗口的纯后台进程也覆盖得到。
        //    python 脚本类只认脚本身份/窗口 PID，绝不按 pythonw 名字乱杀别的脚本。
        var quitWindows = entry.Windows.ToList();
        if (!string.IsNullOrEmpty(exePath) && !isScriptHost)
        {
            try
            {
                foreach (var hw in RunningApps.FindWindowsByExe(exePath, includeHidden: true))
                {
                    if (quitWindows.All(w => w.Hwnd != hw.Hwnd)) quitWindows.Add(hw);
                }
            }
            catch { /* 隐藏窗口扫不到就只退缓存里那批窗口 */ }
        }

        var windowPids = PidsOfWindows(quitWindows);
        List<uint> processPids;
        if (scriptIdentity) processPids = FindScriptPids(entry);
        else if (isScriptHost) processPids = new List<uint>();
        else processPids = FindPidsByExePath(entry.ProcessExe ?? exePath);

        var snapshotPids = windowPids.Union(processPids).ToList();
        // PID 复用防呆：快照时记下每个 PID 的身份路径（脚本类记脚本路径），3 秒后核对一致才杀。
        var snapshotPaths = new Dictionary<uint, string>();
        foreach (var pid in snapshotPids)
        {
            snapshotPaths[pid] = isScriptHost
                ? (RunningApps.IdentityPathOfProcess(pid) ?? "")
                : (Native.GetProcessPath(pid) ?? "");
        }

        RunLog.AppendFly($"quit: {entry.Name} windows={quitWindows.Count} (cached={entry.Windows.Count}) " +
                         $"pids={string.Join(",", snapshotPids)} scriptHost={isScriptHost}");

        // 1) 先礼貌关闭，让应用自己保存后退出。
        //    提权窗口（任务管理器、管理员 PowerShell/CMD）的 WM_CLOSE 会被 UIPI 拦下：
        //    PostMessage 返回 false、GetLastError = 5 —— 所以要看错误码，不能一律当成功。
        //    托盘应用收到 WM_CLOSE 常只隐藏自己、不退出，靠下面第 3 步的快照强杀收尾。
        var denied = false;
        foreach (var w in quitWindows.ToList())
        {
            var posted = Native.PostMessageW(w.Hwnd, 0x0010 /*WM_CLOSE*/, IntPtr.Zero, IntPtr.Zero);
            if (QuitHelper.WasDenied(posted, Marshal.GetLastWin32Error())) denied = true;
        }

        // python 脚本应用：进程名就是解释器名，只认快照 PID（窗口 PID 或脚本身份 PID）。
        var scriptPids = isScriptHost ? snapshotPids : null;

        // 2) 提权进程：普通权限怎么发都没用（Kill 也会 AccessDenied），立刻弹一次 UAC，
        //    在提权脚本里先礼貌关闭、超时再强杀。用户点"否"就什么都不做，图标原样不动。
        if (denied && snapshotPids.Count > 0)
        {
            // 提权优先找窗口所属 PID（最可信），没有窗口 PID 才用同路径进程快照的第一个。
            var pid = windowPids.Count > 0 ? windowPids[0] : snapshotPids[0];
            // 提权脚本里要按 ProcessName 核对，图片名必须是真实进程 exe 名（脚本类快照路径是脚本路径，不能用）
            var deniedImage = Path.GetFileNameWithoutExtension(
                Native.GetProcessPath(pid) ?? entry.ProcessExe ?? exePath ?? "");
            RunLog.AppendFly($"quit: wm_close denied (提权进程) {Path.GetFileName(entry.ProcessExe ?? exePath)} pid={pid}");
            var e = entry;
            _ = Task.Run(() =>
            {
                if (QuitHelper.RequestQuit((int)pid, deniedImage,
                        "wm_close denied=5"))
                    Dispatcher.BeginInvoke(new Action(() => PlayQuitPulse(e)));
            });
            return;
        }
        if (denied && !isScriptHost && !string.IsNullOrEmpty(exePath))
        {
            var target = FindRunningProcess(exePath);
            if (target != null)
            {
                var (pid, image) = target.Value;
                RunLog.AppendFly($"quit: wm_close denied (提权进程) {Path.GetFileName(exePath)} pid={pid}");
                var e = entry;
                _ = Task.Run(() =>
                {
                    if (QuitHelper.RequestQuit(pid, image, "wm_close denied=5"))
                        Dispatcher.BeginInvoke(new Action(() => PlayQuitPulse(e)));
                });
                return;
            }
        }

        PlayQuitPulse(entry);

        if (scriptPids != null)
        {
            // 3) 3 秒还赖着就强杀：脚本应用只杀上面记下的那几个进程号
            var scriptTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            scriptTimer.Tick += (_, _) =>
            {
                scriptTimer.Stop();
                foreach (var pid in scriptPids)
                    KillScriptProcess(pid, entry, snapshotPaths.TryGetValue(pid, out var sp) ? sp : null);
            };
            scriptTimer.Start();
            return;
        }

        if (string.IsNullOrEmpty(exePath) && snapshotPids.Count == 0) return;

        // 3) 3 秒还赖着就强杀（普通进程）：先杀快照 PID（窗口所属 + 同路径后台进程，
        //    无窗口的托盘应用也覆盖），再按名字+完整路径重扫兜底；都走整树杀并去重。
        //    提权进程在这里读 MainModule 会抛异常 —— 以前被 catch 静默吞掉，连日志都没有；
        //    现在读路径走 Native.GetProcessPath（QueryFullProcessImageName，提权进程也读得到），
        //    Kill 被拒会记 quit: kill denied 并转同一条提权关闭。
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            var killed = new HashSet<uint>();
            foreach (var pid0 in snapshotPids)
            {
                if (KillSnapshotProcess(pid0, snapshotPaths.TryGetValue(pid0, out var sp0) ? sp0 : "", entry))
                    killed.Add(pid0);
            }
            if (string.IsNullOrEmpty(exePath)) return;
            var name = Path.GetFileNameWithoutExtension(exePath);
            foreach (var proc in Process.GetProcessesByName(name))
            {
                var image = name;
                var pid = 0;
                try
                {
                    pid = proc.Id;
                    if (killed.Contains((uint)pid)) continue;
                    image = proc.ProcessName;

                    // 提权进程读 MainModule 必抛（它要 PROCESS_QUERY_INFORMATION|VM_READ），
                    // 但 OpenProcess(QUERY_LIMITED_INFORMATION) + QueryFullProcessImageNameW 对提权进程读得到，
                    // 所以直接走这条，不再先试那个必抛的。
                    var path = Native.GetProcessPath((uint)pid) ?? "";
                    if (path.Length > 0 && !string.Equals(path, exePath, StringComparison.OrdinalIgnoreCase)) continue;

                    if (!TryKillEntireTree(proc)) continue;
                    RunLog.AppendFly($"quit: killed {image}({pid})");
                }
                catch (Exception killEx) when (killEx is System.ComponentModel.Win32Exception w && w.NativeErrorCode == 5)
                {
                    // AccessDenied 单独当分支：这是"权限不够"，不是"出错了"，可以转提权关闭
                    RunLog.AppendFly($"quit: kill denied {image}({pid}) AccessDenied：需要管理员权限");
                    _ = Task.Run(() => QuitHelper.RequestQuit(pid, image, "kill denied=5"));
                }
                catch (Exception ex)
                {
                    // 不再静默：任何失败都留一行，否则下次又是"日志里一条都没有"
                    RunLog.AppendFly($"quit: kill failed {image}({pid}) {ex.GetType().Name}: {ex.Message}");
                }
                finally { proc.Dispose(); }
            }
        };
        timer.Start();
    }

    /// <summary>这个条目是否还有后台进程在跑（主窗口已隐藏、entry.Running 为 false 时也要认）。
    /// 只在右键菜单打开时调用一次，不是轮询热路径。脚本类只认脚本身份，防误判别的 python 脚本。</summary>
    private static bool HasRunningProcess(DockEntry entry)
    {
        if (entry.Running) return true;
        if (string.IsNullOrEmpty(entry.ExePath)) return false;
        try
        {
            return HasAliveProcess(entry)
                || RunningApps.FindWindowsByExe(entry.ExePath, includeHidden: true).Count > 0;
        }
        catch { return false; }
    }

    /// <summary>只按进程判存活（不扫窗口）：托盘后台应用进程还在就留图标，让用户能右键退出；
    /// 脚本类只认脚本身份，ExePath 是 pythonw.exe 本身的条目无从区分，只认窗口（这里返回 false）。</summary>
    private static bool HasAliveProcess(DockEntry entry)
    {
        if (string.IsNullOrEmpty(entry.ExePath)) return false;
        try
        {
            if (RunningApps.IsScriptHost(entry.ProcessExe ?? ""))
            {
                if (entry.ExePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return false;
                return FindScriptPids(entry).Count > 0;
            }
            return FindPidsByExePath(entry.ProcessExe).Count > 0;
        }
        catch { return false; }
    }

    /// <summary>按完整 exe 路径找进程 PID（读不到路径时按同名进程算，与强杀兜底同一口径）。</summary>
    private static List<uint> FindPidsByExePath(string? exePath)
    {
        var result = new List<uint>();
        if (string.IsNullOrEmpty(exePath)) return result;
        var name = Path.GetFileNameWithoutExtension(exePath);
        if (string.IsNullOrEmpty(name)) return result;
        try
        {
            foreach (var proc in Process.GetProcessesByName(name))
            {
                try
                {
                    var path = Native.GetProcessPath((uint)proc.Id) ?? "";
                    if (path.Length == 0 || string.Equals(path, exePath, StringComparison.OrdinalIgnoreCase))
                        result.Add((uint)proc.Id);
                }
                finally { proc.Dispose(); }
            }
        }
        catch { /* 枚举失败当作没找到 */ }
        return result;
    }

    /// <summary>按脚本身份找进程 PID：解释器进程名相同，只能靠命令行核对脚本路径。</summary>
    private static List<uint> FindScriptPids(DockEntry entry)
    {
        var result = new List<uint>();
        if (string.IsNullOrEmpty(entry.ExePath) || string.IsNullOrEmpty(entry.ProcessExe)) return result;
        var name = Path.GetFileNameWithoutExtension(entry.ProcessExe);
        if (string.IsNullOrEmpty(name)) return result;
        try
        {
            foreach (var proc in Process.GetProcessesByName(name))
            {
                try
                {
                    if (string.Equals(RunningApps.IdentityPathOfProcess((uint)proc.Id), entry.ExePath, StringComparison.OrdinalIgnoreCase))
                        result.Add((uint)proc.Id);
                }
                finally { proc.Dispose(); }
            }
        }
        catch { /* 枚举失败当作没找到 */ }
        return result;
    }

    /// <summary>杀快照里的一个 PID：先核对路径没被复用，再整树杀；提权被拒转 QuitHelper。</summary>
    private static bool KillSnapshotProcess(uint pid, string expectedPath, DockEntry entry)
    {
        var image = Path.GetFileNameWithoutExtension(expectedPath);
        if (string.IsNullOrEmpty(image))
            image = Path.GetFileNameWithoutExtension(entry.ProcessExe ?? "");
        try
        {
            var curPath = Native.GetProcessPath(pid) ?? "";
            if (expectedPath.Length > 0 && curPath.Length > 0
                && !string.Equals(curPath, expectedPath, StringComparison.OrdinalIgnoreCase))
            {
                RunLog.AppendFly($"quit: pid {pid} 路径已变（疑似 PID 复用），跳过 expected={expectedPath} now={curPath}");
                return false;
            }
            using var proc = Process.GetProcessById((int)pid);
            if (proc.HasExited) return false;
            image = proc.ProcessName;
            if (!TryKillEntireTree(proc)) return false;
            RunLog.AppendFly($"quit: killed {image}({pid})");
            return true;
        }
        catch (ArgumentException) { return false; }
        catch (Exception killEx) when (killEx is System.ComponentModel.Win32Exception w && w.NativeErrorCode == 5)
        {
            RunLog.AppendFly($"quit: kill denied {image}({pid}) AccessDenied：需要管理员权限");
            _ = Task.Run(() => QuitHelper.RequestQuit((int)pid, image, "kill denied=5"));
            return false;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"quit: kill failed {image}({pid}) {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    /// <summary>先整树杀（常驻子进程会在后台续命），整树杀不成就退单进程杀。AccessDenied 原样抛给调用方。</summary>
    private static bool TryKillEntireTree(Process proc)
    {
        try { proc.Kill(entireProcessTree: true); return true; }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception w && w.NativeErrorCode == 5) { throw; }
        catch (InvalidOperationException) { return false; }
        catch
        {
            try { proc.Kill(); return true; }
            catch (InvalidOperationException) { return false; }
        }
    }

    /// <summary>按 exe 文件名找一个还在跑的进程（提权进程读不到路径，只能按名字找）。</summary>
    static (int Pid, string Image)? FindRunningProcess(string exePath)
    {
        var name = Path.GetFileNameWithoutExtension(exePath);
        if (string.IsNullOrEmpty(name)) return null;
        try
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try { return (p.Id, name); } finally { p.Dispose(); }
            }
        }
        catch { /* 枚举失败当作没找到 */ }
        return null;
    }

    /// <summary>这些窗口现在各属于哪些进程（去重；窗口已经没了的收不进来）。</summary>
    private static List<uint> PidsOfWindows(List<AppWindow> windows)
    {
        var pids = new List<uint>();
        foreach (var w in windows)
        {
            try
            {
                Native.GetWindowThreadProcessId(w.Hwnd, out var pid);
                if (pid != 0 && !pids.Contains(pid)) pids.Add(pid);
            }
            catch
            {
                // 单个窗口读不到不影响其它
            }
        }
        return pids;
    }

    /// <summary>
    /// 强杀脚本应用的一个进程。先核对它现在跑的还是这个脚本 —— 进程退了以后 PID 会被系统复用，
    /// 不核对就可能杀掉刚拿到这个号的别的程序。
    /// </summary>
    private static void KillScriptProcess(uint pid, DockEntry entry, string? expectedIdentity = null)
    {
        var image = Path.GetFileNameWithoutExtension(entry.ProcessExe ?? "");
        try
        {
            // 核对身份：优先用快照那一刻的身份（解释器条目的快照身份是脚本路径，与 entry.ExePath 不是一回事）
            var expected = !string.IsNullOrEmpty(expectedIdentity) ? expectedIdentity : entry.ExePath;
            if (!string.Equals(RunningApps.IdentityPathOfProcess(pid), expected, StringComparison.OrdinalIgnoreCase))
                return;
            using var proc = Process.GetProcessById((int)pid);
            if (!TryKillEntireTree(proc)) return;
            RunLog.AppendFly($"quit: killed {proc.ProcessName}({pid})");
        }
        catch (ArgumentException)
        {
            // 进程已经退了：本来就是要它退
        }
        catch (Exception killEx) when (killEx is System.ComponentModel.Win32Exception w && w.NativeErrorCode == 5)
        {
            // AccessDenied 单独当分支：这是"权限不够"，不是"出错了"，可以转提权关闭
            RunLog.AppendFly($"quit: kill denied {image}({pid}) AccessDenied：需要管理员权限");
            _ = Task.Run(() => QuitHelper.RequestQuit((int)pid, image, "kill denied=5"));
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"quit: kill failed {image}({pid}) {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 启动 python 脚本应用：解释器 + 脚本参数，工作目录用当初那个。
    /// 不能把脚本文件丢给 Shell 靠文件关联打开 —— 这台机器 .py 的打开方式是记事本，打开的是源码。
    /// </summary>
    private void LaunchScriptApp(DockEntry entry)
    {
        // 脚本文件不在了（版本目录改名 / 删除）就直接说清楚：pythonw 报错是没有窗口的，用户只会看到"点了没反应"
        if (string.IsNullOrEmpty(entry.ExePath) || !File.Exists(entry.ExePath))
        {
            RunLog.AppendFly($"dock: launch FAILED {entry.Name} script missing={entry.ExePath}");
            return;
        }
        try
        {
            PreemptStageForNewLaunch();    // 12-06j：旧组先退，新窗口弹出前舞台已空
            Process.Start(new ProcessStartInfo(entry.LaunchTarget!, entry.LaunchArgs!)
            {
                UseShellExecute = true,
                WorkingDirectory = entry.WorkDir ?? ""
            });
            RunLog.AppendFly($"dock: launch {entry.Name} -> {entry.LaunchTarget} {entry.LaunchArgs}");
            // 和普通应用一样弹跳到窗口出现（RefreshRunning 检测到 Running 或 4 秒超时后停止）
            StartLaunchBounce(entry);
        }
        catch (Exception ex)
        {
            var code = (ex as System.ComponentModel.Win32Exception)?.NativeErrorCode;
            RunLog.AppendFly($"dock: launch FAILED {entry.Name} target={entry.LaunchTarget} {entry.LaunchArgs} " +
                             $"err={code?.ToString() ?? ex.GetType().Name} {ex.Message}");
        }
    }

    /// <summary>退出效果：图标先微微放大，再缩小淡出；动画结束刷新列表（固定项由场景重建恢复原样）。</summary>
    private void PlayQuitPulse(DockEntry entry)
    {
        if (_visuals.All(x => !ReferenceEquals(x.Entry, entry))) return;
        var gpu = _gpu;
        if (gpu == null)
        {
            RefreshRunning();
            return;
        }
        gpu.QuitPulse(GpuKeyFor(entry), () =>
        {
            // 应用真的退掉后动态条目会被 RefreshRunning 移除，场景重建顺手带走视觉状态；
            // 固定项（Pinned）条目保留、场景不重建，必须显式复位 —— 否则它会永远停在
            // 0.12 缩放 / 0.05 透明度上（用户看到"Dock 那格空了，重开应用也不回来"）。
            var still = _entries.Contains(entry);
            RunLog.AppendFly($"quit: pulse done {entry.Name} inDock={still} pinned={entry.Pinned} dynamic={entry.Dynamic}");
            if (still) gpu.ResetPulse(GpuKeyFor(entry));
            Dispatcher.BeginInvoke(() => RefreshRunning(), DispatcherPriority.Background);
        });
    }

    /// <summary>台前调度的当前组先退进缩略图列，给马上要弹出的新窗口腾出空舞台（12-06j）。
    /// 只在台前调度开着时有效；抢先交接失败不影响正常启动流程。</summary>
    private void PreemptStageForNewLaunch()
    {
        if (!StageManagerOn || _stage is not { Enabled: true }) return;
        try { _stage.PreemptStageForLaunch(); } catch { /* 抢先失败不影响启动 */ }
    }

    // ---------------- 点图标收起窗口 / 整组还原（设置「点图标收起窗口」，默认关）----------------
    //
    // 开关开着且台前调度关着时，再点一下"最前面那个应用"的 Dock 图标 = 把这一组窗口整组收起：
    //   · 全部在屏幕上 且 应用在最前面 → 全部最小化（最前面那个播 genie，其余同一时刻静默最小化）
    //   · 全部缩着 → 整组还原（一个窗口播从图标长回来的动画，其余直接出现）
    //   · 只缩了一部分 → 不接管，保持原来的"只还原那一个"
    //   · 应用不在最前面 → 不接管，保持原来的激活；没运行 → 不接管，保持原来的启动
    // 台前调度开着时调用方已经先走 _stage 分支，这里再兜一层，绝不碰它。

    private bool HandleClickCollapse(DockEntry entry)
    {
        if (!AppSettings.Current.ClickIconCollapse) return false;      // 开关关着：和以前完全一样
        if (StageManagerOn) return false;                              // 台前调度开着不生效
        if (entry.IsLaunchpad || entry.IsTrash) return false;
        var wins = entry.Windows;
        if (wins.Count == 0) return false;                             // 没运行 → 走原来的启动

        var iconic = wins.Where(w => Native.IsIconic(w.Hwnd)).Select(w => w.Hwnd).ToList();
        var shown = wins.Where(w => !Native.IsIconic(w.Hwnd)).Select(w => w.Hwnd).ToList();
        if (iconic.Count > 0 && shown.Count > 0)
        {
            RunLog.AppendFly($"collapse: partial {entry.Name} shown={shown.Count} minimized={iconic.Count} -> 只还原那一个");
            return false;                                              // 只缩了一部分：保持原行为
        }
        if (shown.Count == 0)
        {
            RestoreGroup(entry, iconic);                               // 全部缩着 → 整组还原
            return true;
        }

        // 全部在屏幕上：只有应用窗口在最前面时点图标才收起；不在最前面 → 不接管（走原来的激活）
        var fgRoot = ForegroundRootForCollapse();
        var front = shown.FirstOrDefault(h => h == fgRoot);
        if (front == IntPtr.Zero)
        {
            RunLog.AppendFly($"collapse: not front {entry.Name} fg={fgRoot} -> activate");
            return false;
        }
        CollapseGroup(entry, front, shown);
        return true;
    }

    /// <summary>
    /// 判断"哪个窗口在最前面"用的根窗口。点 Dock 图标时前台可能先变成了 Dock 自己（同进程），
    /// 那种情况用最近一个别的前台窗口兜底 —— 否则"应用本来在最前面"会被误判成不在前台。
    /// </summary>
    private IntPtr ForegroundRootForCollapse()
    {
        var fg = Native.GetForegroundWindow();
        if (fg != IntPtr.Zero)
        {
            Native.GetWindowThreadProcessId(fg, out var pid);
            if (pid == (uint)Environment.ProcessId) fg = _lastExternalForeground;
        }
        if (fg == IntPtr.Zero) return IntPtr.Zero;
        var root = Native.GetAncestor(fg, Native.GA_ROOT);
        return root != IntPtr.Zero ? root : fg;
    }

    /// <summary>整组收起：最前面那个窗口播 genie 缩回图标，其余窗口同一时刻静默最小化（系统过渡先关掉）。</summary>
    private void CollapseGroup(DockEntry entry, IntPtr frontHwnd, List<IntPtr> hwnds)
    {
        var others = hwnds.Where(h => h != frontHwnd).ToList();
        var iconPx = IconScreenRectPx(entry);
        (BitmapSource Shot, Rect RectPx)? state = null;
        if (iconPx != null)
        {
            try { state = RunningApps.CaptureWindow(frontHwnd); } catch { state = null; }
        }
        RunLog.AppendFly($"collapse: click {entry.Name} windows={hwnds.Count} front={frontHwnd} " +
                         $"icon={iconPx != null} shot={state != null}");

        // 系统过渡全关：替身演 genie 时系统不能再播一段；其余窗口要"同一时刻静默"缩走
        foreach (var h in hwnds) DisableTransitions(h);
        // 收走过程中系统会发 MINIMIZESTART：先全部登记成"自己收的"，
        // 事件路径（AnimateMinimize）就不会再补动画/抢拍 —— 否则会多播或存到坏快照
        foreach (var h in hwnds) _selfMinimizing.Add(h);

        if (iconPx == null || state == null || ShotTooDark(state.Value.Shot, frontHwnd, "collapse"))
        {
            // 没画面/没图标/黑帧：不演 genie，整组静默最小化（不叠系统动画，也不闪黑帧）
            RunLog.AppendFly($"collapse: no anim -> silent minimize all windows={hwnds.Count}");
            foreach (var h in hwnds) Native.MinimizeWindow(h);
            _selfMinimizing.Remove(frontHwnd);
            EnableTransitions(frontHwnd);
            ReleaseGroupSilentLater(others, 250);
            RefreshRunning();
            return;
        }

        var (shot, rectPx) = state.Value;
        RunningApps.StoreSnapshot(frontHwnd, shot, rectPx);   // 还原时复用同一对（画面+落点）

        if (!BeginMinAnim(frontHwnd))
        {
            // 去重/忙挡住这段动画：点击已经发生，窗口必须真的收回去
            RunLog.AppendFly($"collapse: anim skipped (busy/dedupe) -> silent minimize all");
            foreach (var h in hwnds) Native.MinimizeWindow(h);
            _selfMinimizing.Remove(frontHwnd);
            EnableTransitions(frontHwnd);
            ReleaseGroupSilentLater(others, 250);
            RefreshRunning();
            return;
        }

        var icon = iconPx.Value;
        RunLog.AppendFly($"collapse: play {entry.Name} front={frontHwnd} from={rectPx.Left:0},{rectPx.Top:0} " +
                         $"{rectPx.Width:0}x{rectPx.Height:0} to={icon.Left:0},{icon.Top:0} {icon.Width:0}x{icon.Height:0} " +
                         $"shot={shot.PixelWidth}x{shot.PixelHeight} silent={others.Count}");

        // 静默窗口的标记/系统过渡由 EndMinAnim → ReleaseGroupSilent 一起还回去（外加安全网定时器）
        _groupSilentMin.AddRange(others);
        ArmGroupSilentSafety();

        // 替身先盖住最前面那个窗口 → 真窗口最小化（系统过渡已关）→ 同一时刻其余窗口静默最小化 → 播 genie
        PlayMinimizeFly(frontHwnd, shot, rectPx, icon,
            () => Native.MinimizeWindow(frontHwnd),
            () =>
            {
                foreach (var h in others)
                {
                    try { if (!Native.MinimizeWindow(h)) RunLog.AppendFly($"collapse: silent minimize failed hwnd={h}"); }
                    catch (Exception ex) { RunLog.AppendFly($"collapse: silent minimize err hwnd={h} {ex.Message}"); }
                }
            });
    }

    /// <summary>整组还原：一个窗口播"从图标长回来"的动画（沿用原有 AnimateRestore 的全部兜底），其余直接出现。</summary>
    private void RestoreGroup(DockEntry entry, List<IntPtr> iconicHwnds)
    {
        var wins = entry.Windows.Where(w => iconicHwnds.Contains(w.Hwnd)).ToList();
        if (wins.Count == 0) return;
        var primary = wins[0];
        var others = wins.Skip(1).Select(w => w.Hwnd).ToList();
        RunLog.AppendFly($"collapse: group restore {entry.Name} windows={wins.Count} anim={primary.Hwnd} direct={others.Count}");

        // 先直接把其余窗口放出来（系统过渡临时关掉：直接出现，不和动画叠两段）
        foreach (var h in others)
        {
            try
            {
                DisableTransitions(h);
                if (!Native.RestoreWindow(h)) RunLog.AppendFly($"collapse: direct restore failed hwnd={h}");
                Native.DwmFlush();
            }
            catch (Exception ex) { RunLog.AppendFly($"collapse: direct restore err hwnd={h} {ex.Message}"); }
            finally { EnableTransitions(h); }
        }

        // 主窗口走原来的还原动画；它内部遇到忙/高权限/没画面都会自己退回系统还原，
        // 不会把已经放出来的窗口再收回去
        AnimateRestore(entry, primary);
    }

    /// <summary>整组收起时被"静默最小化"的其它窗口（等动画收尾/延时后清标记并还回系统过渡）。</summary>
    private readonly List<IntPtr> _groupSilentMin = new();

    private void ReleaseGroupSilent()
    {
        if (_groupSilentMin.Count == 0) return;
        foreach (var h in _groupSilentMin)
        {
            _selfMinimizing.Remove(h);
            EnableTransitions(h);
        }
        RunLog.AppendFly($"collapse: silent windows released count={_groupSilentMin.Count}");
        _groupSilentMin.Clear();
    }

    private void ReleaseGroupSilentLater(List<IntPtr> hwnds, int delayMs)
    {
        if (hwnds.Count == 0) return;
        foreach (var h in hwnds) if (!_groupSilentMin.Contains(h)) _groupSilentMin.Add(h);
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(delayMs) };
        timer.Tick += (_, _) => { timer.Stop(); ReleaseGroupSilent(); };
        timer.Start();
    }

    /// <summary>安全网：genie 动画异常没回调 EndMinAnim 时，别让静默窗口的过渡一直关着。</summary>
    private void ArmGroupSilentSafety()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (_groupSilentMin.Count == 0) return;
            RunLog.AppendFly("collapse: safety release silent windows");
            ReleaseGroupSilent();
        };
        timer.Start();
    }

    private void ActivateEntry(DockEntry entry, bool fromIcon = false)
    {
        if (entry.IsDesktop) { ToggleDesktopStack(); return; }
        // 点了就算看过了：这个应用在 Dock 上的未读角标整条清空（含被下面"排队重试"分支挡住的点击）
        ClearAppBadge(entry);
        // 通知中心那边也要把这个应用的通知算作已读，否则下一次轮询又把角标点亮
        AppOpenedByUser?.Invoke(entry.ProcessExe, entry.Windows.FirstOrDefault()?.Hwnd ?? IntPtr.Zero);
        if (entry.IsLaunchpad)
        {
            ToggleLaunchpad();
            return;
        }
        // 废纸篓：点一下就是打开系统回收站（macOS 也是点开废纸篓看里面的东西）
        if (entry.IsTrash)
        {
            RunLog.AppendFly("trash: click -> open recycle bin");
            RecycleBin.Open();
            return;
        }
        // 文件项（复制/拖入的普通文件、文件夹，含固定下来的）：直接打开文件本身，
        // 不走下面的找窗口/台前调度/点图标收起（它没有窗口身份，Windows 也永远匹配不上）
        if (entry.IsFileItem)
        {
            OpenFileItem(entry);
            return;
        }

        // 台前调度开着时点图标 = 把这一组切上舞台（当前组已经在舞台上就是激活它）
        if (_stage is { Enabled: true } && _stage.TryHandleDockClick(entry.ExePath,
                temporary: fromIcon && Keyboard.Modifiers.HasFlag(ModifierKeys.Alt))) return;

        // 替身层正被上一段动画占用时不能直接 return（用户只会感觉"点了没反应"）：
        // 排队 200ms 后重试，最多 3 次（≈600ms，覆盖一段 380+170ms 的还原动画）。
        if (_busyRestoring || _busyMinAnim || _animLayerBusy || _restoreQueueBusy)
        {
            if (_pendingActivate != null)
            {
                _pendingActivate = entry; // 连点时以最后一次选择为准
                return;
            }
            _pendingActivate = entry;
            _pendingActivateFromIcon = fromIcon;
            _restoreQueueBusy = true;
            RunLog.AppendFly($"click: queued {entry.Name} busy=(restore={_busyRestoring},min={_busyMinAnim},layer={_animLayerBusy})");
            RetryQueuedActivate(1);
            return;
        }

        // 「点图标收起窗口」开关（默认关）：只接管点 Dock 图标这一条入口，台前调度开着时不生效。
        // 开关关着时下面这里直接返回 false，行为和以前完全一样。
        if (fromIcon && HandleClickCollapse(entry)) return;

        var best = ResolveClick(entry, out var holdLaunch);
        if (best != null)
        {
            if (Native.IsIconic(best.Hwnd)) AnimateRestore(entry,best);
            // 微信点 ✕ 是藏进后台（隐藏而不是最小化）：ShowWindow 只能唤出一个白板窗口，
            // 要走它自己的托盘回调唤醒（见 WeChatActivation.WakeAsync）。
            else if (!Native.IsWindowVisible(best.Hwnd) && WeChatActivation.Supports(entry.ProcessExe))
                _ = WeChatActivation.WakeAsync(best.Hwnd);
            else if (Native.GetForegroundWindow()!=best.Hwnd) RunningApps.Activate(best.Hwnd);
            return;
        }

        if (holdLaunch) return;
        if (!string.IsNullOrEmpty(entry.LaunchTarget))
        {
            // python 脚本应用：启动的是"解释器 + 脚本参数"，不走下面的 MSIX 判定
            // （商店版 Python 的解释器也在 WindowsApps 下，会被那条判定当成商店应用去激活，脚本不会跑），也不靠文件关联。
            if (entry.IsScriptApp)
            {
                LaunchScriptApp(entry);
                return;
            }
            // 旧版固定的"光杆解释器"（只有 pythonw.exe、没有脚本参数）：启动起来也只是立刻退出。
            // 记一行让 fly.log 说得清 —— 这种条目要移除后重新固定。
            if (RunningApps.IsScriptHost(entry.LaunchTarget))
                RunLog.AppendFly($"dock: launch note {entry.Name} 是不带脚本参数的解释器固定项（旧版固定的，需移除后重新固定）");
            // MSIX 包内的 exe（C:\Program Files\WindowsApps\...）不能直接 Start，
            // AppContainer 会拒绝启动，用户看到的就是"点了没反应"。换成 AUMID 激活。
            var packagedAumid = AppsFolder.AumidForExePath(entry.ExePath ?? entry.LaunchTarget);
            if (packagedAumid != null)
            {
                PreemptStageForNewLaunch();   // 12-06j：旧组先退进缩略图列，新窗口落在空舞台上
                if (AppsFolder.Activate(packagedAumid))
                {
                    RunLog.AppendFly($"dock: activate packaged {entry.Name} -> {packagedAumid}");
                    StartLaunchBounce(entry);
                    return;
                }
            }
            try
            {
                PreemptStageForNewLaunch();    // 12-06j：旧组先退，新窗口弹出前舞台已空
                Process.Start(new ProcessStartInfo(entry.LaunchTarget) { UseShellExecute = true });
                RunLog.AppendFly($"dock: launch {entry.Name} -> {entry.LaunchTarget}");
                // macOS 的"打开应用图标跳一跳"：点击启动后一直弹跳，直到应用窗口出现
                //（RefreshRunning 检测到 Running 或 4 秒超时后停止）。
                StartLaunchBounce(entry);
            }
            catch (Exception ex)
            {
                // 以前只写 Debug 输出，fly.log 里看不到：提权程序（任务管理器）被 UAC 拒绝（1223）、
                // 路径失效这类失败，用户看到的就是"点了没反应"，却没有任何线索。
                var code = (ex as System.ComponentModel.Win32Exception)?.NativeErrorCode;
                NotificationBanner.Show(new BannerSpec { App = "Dock", Title = $"无法打开 {entry.Name}",
                    Body = "请检查快捷方式、程序路径或访问权限。", Warn = true });
                RunLog.AppendFly($"dock: launch FAILED {entry.Name} target={entry.LaunchTarget} " +
                                 $"err={code?.ToString() ?? ex.GetType().Name} {ex.Message}");
            }
        }
    }

    // ---------------- 启动弹跳（macOS launch bounce）----------------
    //
    // 点击 Dock 图标启动一个还没运行的应用时，图标循环弹跳直到窗口出现；
    // 一次性的 BounceIcon 只适合"新应用出现/来消息"这种固定次数的反馈。

    private readonly Dictionary<DockEntry, double> _launchBounceAt = new();

    private void StartLaunchBounce(DockEntry entry)
    {
        if (_visuals.All(x => !ReferenceEquals(x.Entry, entry))) return;
        _gpu?.BounceLaunch(GpuKeyFor(entry));
        _launchBounceAt[entry] = _clock.Elapsed.TotalMilliseconds;
        RunLog.AppendFly($"bounce: launch start {entry.Name}");
    }

    private void StopLaunchBounce(DockEntry entry)
    {
        if (!_launchBounceAt.Remove(entry)) return;
        _gpu?.StopBounce(GpuKeyFor(entry));
        RunLog.AppendFly($"bounce: launch stop {entry.Name}");
    }

    private DockEntry? _pendingActivate;
    private bool _pendingActivateFromIcon;
    private bool _restoreQueueBusy;

    // ---------------- 启动台（Launchpad）----------------

    private LaunchpadWindow? _launchpad;

    /// <summary>
    /// 启动台应用列表缓存：扫桌面/开始菜单快捷方式要 150ms（实测），放在点击路径上就是"点一下先卡一下"。
    /// Dock 启动 4 秒后的图标预热会顺手把它扫好，之后每次打开直接用；超过 5 分钟下次打开时重扫。
    /// </summary>
    private List<(string Name, string Path, string? Exe)>? _launchpadApps;
    private long _launchpadAppsAt;

    private List<(string Name, string Path, string? Exe)> LaunchpadAppsCached(bool force = false)
    {
        var fresh = !force && _launchpadApps != null &&
                    Environment.TickCount64 - _launchpadAppsAt < 5 * 60_000;
        if (fresh) return _launchpadApps!;
        _launchpadApps = CollectLaunchpadApps();
        _launchpadAppsAt = Environment.TickCount64;
        return _launchpadApps;
    }

    /// <summary>主显示器的物理像素矩形（抓屏和全屏窗口都按物理像素对齐，不能用 DIP）。</summary>
    private static (int X, int Y, int W, int H) PrimaryMonitorRectPx()
    {
        var mon = Native.MonitorFromWindow(IntPtr.Zero, Native.MONITOR_DEFAULTTOPRIMARY);
        var mi = new Native.MONITORINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFO>() };
        if (Native.GetMonitorInfoW(mon, ref mi))
        {
            var r = mi.rcMonitor;
            return (r.Left, r.Top, r.Width, r.Height);
        }
        return (0, 0, Native.GetSystemMetrics(Native.SM_CXSCREEN), Native.GetSystemMetrics(Native.SM_CYSCREEN));
    }

    private void ToggleLaunchpad()
    {
        // 窗口换成复用的：关闭只是 Hide，所以"开着"用 IsVisible 判断，不能看实例是否为 null。
        if (_launchpad is { IsVisible: true })
        {
            _launchpad.CloseAnimated();
            return;
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var apps = LaunchpadAppsCached();
        var collectMs = sw.ElapsedMilliseconds;
        sw.Restart();
        if (_launchpad == null)
        {
            _launchpad = new LaunchpadWindow(apps, LaunchFromLaunchpad, HideFromLaunchpad);
        }
        else
        {
            _launchpad.UpdateApps(apps);   // 复用实例：列表可能变了（新装/卸载）
        }
        // Dock 不再为启动台让位：启动台本来就是全屏覆盖层，底下有没有 Dock 都看不见，
        // 藏/回两段动画只会让 Dock 在打开前后"跳"一下。
        RunLog.AppendFly($"launchpad: open apps={apps.Count} collect={collectMs}ms " +
                         $"ctor={sw.ElapsedMilliseconds}ms reuse={collectMs == 0}");
        _launchpad.ShowAnimated();
    }

    /// <summary>
    /// 启动台点图标：能对上 Dock 条目的走 Dock 自己的逻辑——
    /// 已运行 → 把窗口提到前台（最小化的走还原动画）；没运行 → 启动 + 图标弹跳到窗口出现。
    /// 返回 false 表示"确实没起来"，启动台据此保持打开（否则用户点了没反应、启动台还自己关了）。
    /// </summary>
    private bool LaunchFromLaunchpad(string name, string? exe, string path)
    {
        if (exe != null) exe = Shortcuts.WindowIdentity(exe);
        // 1) UWP/MSIX 应用没有 exe，只有 AUMID：Process.Start 起不来，必须走 Shell 激活。
        if (AppsFolder.IsAumidPath(path) && AppsFolder.Activate(AppsFolder.AumidOf(path)))
        {
            RunLog.AppendFly($"launchpad: activate {name} -> {path}");
            return true;
        }

        // 2) Dock 上已经有这个应用：交给 Dock（置前 / 还原动画 / 弹跳）
        var entry = _entries.FirstOrDefault(e => !e.IsLaunchpad && !string.IsNullOrEmpty(e.ExePath)
                          && !string.IsNullOrEmpty(exe)
                          && string.Equals(e.ExePath, exe, StringComparison.OrdinalIgnoreCase))
                    ?? _entries.FirstOrDefault(e => !e.IsLaunchpad
                          && string.Equals(e.Name, name, StringComparison.CurrentCultureIgnoreCase));
        if (entry != null)
        {
            RunLog.AppendFly($"launchpad: -> dock entry {entry.Name} running={entry.Running}");
            ActivateEntry(entry);
            return true;
        }

        // 3) python 脚本应用，Dock 上没有它的条目：身份是脚本文件，不能当文件丢给 Shell
        //    （.py 的打开方式是记事本，那样打开的是源码）。还在跑就还原窗口，没在跑就按"解释器 + 参数"启动。
        if (RunningApps.TryGetScript(exe ?? path, out var script))
            return LaunchScriptFromLaunchpad(name, script);

        // 4) Dock 上没有条目，但这个 exe 其实已经有窗口在跑（含最小化/在别的桌面）：
        //    单实例应用（夸克/豆包这类 Electron 壳）再 Process.Start 只是把"打开"信号
        //    发给旧进程然后自己退出，最小化的主窗口原样不动 —— 用户看到的就是"点了没反应"，
        //    只能一遍遍地点。已有窗口直接还原置前，别再起新进程。
        var direct = ResolveLaunchTarget(exe) ?? ResolveLaunchTarget(path);
        if (!string.IsNullOrEmpty(direct))
        {
            var alive = RunningApps.FindWindowsByExe(direct);
            if (alive.Count > 0)
            {
                var target = alive[0];
                RunLog.AppendFly($"launchpad: revive {name} -> hwnd={target.Hwnd} " +
                                 $"min={target.Minimized} title=\"{target.Title}\"");
                VirtualDesktop.EnsureOnCurrentDesktop(target.Hwnd, "launchpad");
                RunningApps.Activate(target.Hwnd);
                return true;
            }
        }

        // 5) 直接启动。只有"绝对路径 + 文件真的在"才能 Process.Start；
        //    系统自带工具的 Target 是 {KnownFolder GUID}\xxx.exe，展开后才是真路径；
        //    MSIX 包的 .lnk 解析出来是包内相对路径（如 {1AC14E77-...}\SnippingTool.exe），
        //    以前这里直接 Start 会抛"系统找不到指定的文件"，表现就是"点了没反应"。
        if (direct != null)
        {
            if (!string.IsNullOrEmpty(exe)) _launchPending.Add(exe);
            PreemptStageForNewLaunch();       // 12-06j：旧组先退进缩略图列，新窗口落在空舞台上
            try
            {
                Process.Start(new ProcessStartInfo(direct) { UseShellExecute = true });
                RunLog.AppendFly($"launchpad: start new {name} -> {direct}");
                return true;
            }
            catch (Exception ex)
            {
                RunLog.AppendFly($"launchpad: start failed {name} {ex.Message}");
            }
        }

        // 6) 回退：反查 AUMID（包内 exe 路径 → AUMID，名字 → AUMID），走 Shell 激活
        var aumid = AppsFolder.AumidForExePath(exe ?? path) ?? AppsFolder.AumidByName(name);
        if (aumid != null)
        {
            PreemptStageForNewLaunch();       // 12-06j：同上，旧组先退再拉新应用
            if (AppsFolder.Activate(aumid))
            {
                RunLog.AppendFly($"launchpad: activate(fallback) {name} -> {aumid}");
                return true;
            }
        }

        // 7) 最后再试一次原路径（.lnk 本身、文件夹、协议名这类 Shell 能解析的东西）
        if (!string.IsNullOrEmpty(path) && !string.Equals(path, direct, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
                RunLog.AppendFly($"launchpad: start shell {name} -> {path}");
                return true;
            }
            catch (Exception ex)
            {
                RunLog.AppendFly($"launchpad: start shell failed {name} {ex.Message}");
            }
        }

        RunLog.AppendFly($"launchpad: launch FAILED {name} exe={exe ?? "null"} path={path}");
        return false;
    }

    /// <summary>启动台点 python 脚本应用（Dock 上没有它的条目时）：还在跑就还原窗口，没在跑就按"解释器 + 参数"启动。</summary>
    private bool LaunchScriptFromLaunchpad(string name, ScriptLaunch script)
    {
        var alive = RunningApps.FindWindowsByExe(script.Path);
        if (alive.Count > 0)
        {
            VirtualDesktop.EnsureOnCurrentDesktop(alive[0].Hwnd, "launchpad");
            RunningApps.Activate(alive[0].Hwnd);
            RunLog.AppendFly($"launchpad: revive script {name} hwnd={alive[0].Hwnd}");
            return true;
        }
        // 脚本文件不在了：解释器起来就退、没有窗口，直接当"没起来"（启动台保持打开，不会让人以为点到了却没反应）
        if (!File.Exists(script.Path))
        {
            RunLog.AppendFly($"launchpad: script missing {name} {script.Path}");
            return false;
        }
        try
        {
            PreemptStageForNewLaunch();       // 12-06j：旧组先退进缩略图列，新窗口落在空舞台上
            Process.Start(new ProcessStartInfo(script.Exe, script.Args)
            {
                UseShellExecute = true,
                WorkingDirectory = script.WorkDir ?? ""
            });
            RunLog.AppendFly($"launchpad: start script {name} -> {script.Exe} {script.Args}");
            return true;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"launchpad: start script failed {name} {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 展开 shell 命名空间路径开头的 KnownFolder GUID：
    /// <c>{1AC14E77-02E7-4E5D-B744-2EB1AE5198B7}\mspaint.exe</c> → <c>C:\Windows\System32\mspaint.exe</c>。
    /// AppsFolder 枚举把"画图 / 记事本 / cmd / PowerShell / 写字板"这类系统自带工具的 Target
    /// 解析成这种形式（{1AC14E77…}=System32、{6D809377…}=Windows、{D65231B0…}=SysWOW64）。
    /// 不展开的话既不能 Process.Start（不是绝对路径、文件也"不存在"）、也反查不到 AUMID（不是 MSIX），
    /// 两条路都断了 —— 表现就是启动台里点了没反应。
    /// </summary>
    private static string? ExpandKnownFolderPath(string? target)
    {
        if (string.IsNullOrEmpty(target) || target[0] != '{') return null;
        var end = target.IndexOf('}');
        if (end <= 1) return null;
        if (!Guid.TryParse(target[..(end + 1)], out var folderId)) return null;
        var rest = target[(end + 1)..].TrimStart('\\', '/');
        IntPtr ptr = IntPtr.Zero;
        try
        {
            if (SHGetKnownFolderPath(ref folderId, 0, IntPtr.Zero, out ptr) != 0 || ptr == IntPtr.Zero) return null;
            var root = System.Runtime.InteropServices.Marshal.PtrToStringUni(ptr);
            if (string.IsNullOrEmpty(root)) return null;
            return rest.Length == 0 ? root : Path.Combine(root, rest);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (ptr != IntPtr.Zero) System.Runtime.InteropServices.Marshal.FreeCoTaskMem(ptr);
        }
    }

    [System.Runtime.InteropServices.DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath(ref Guid rfid, uint dwFlags, IntPtr hToken, out IntPtr ppszPath);

    /// <summary>
    /// 把启动台条目的目标解析成"能直接丢给 Process.Start 的绝对路径"。
    /// 返回 null 表示这条路走不通（调用方继续往 AUMID / .lnk 兜底）。
    /// </summary>
    private static string? ResolveLaunchTarget(string? target)
    {
        if (string.IsNullOrWhiteSpace(target)) return null;
        var real = ExpandKnownFolderPath(target) ?? target;
        try
        {
            if (!Path.IsPathRooted(real)) return null;
            if (real.StartsWith("shell:", StringComparison.OrdinalIgnoreCase)) return null;
            return File.Exists(real) ? real : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 自检：按 <see cref="LaunchFromLaunchpad"/> 的判定顺序把启动台列表过一遍，
    /// 把"点了起不来"的条目写进 fly.log。启动台有 120+ 个图标，靠用户一个个点根本排查不完。
    /// </summary>
    private void DiagnoseLaunchpadApps(List<(string Name, string Path, string? Exe)> apps)
    {
        var bad = new List<string>();
        foreach (var (name, path, exe) in apps)
        {
            if (AppsFolder.IsAumidPath(path)) continue;                       // 走 AUMID 激活
            if (_entries.Any(e => !e.IsLaunchpad && !string.IsNullOrEmpty(e.ExePath) &&
                                  !string.IsNullOrEmpty(exe) &&
                                  string.Equals(e.ExePath, exe, StringComparison.OrdinalIgnoreCase))) continue;
            if (_entries.Any(e => !e.IsLaunchpad &&
                                  string.Equals(e.Name, name, StringComparison.CurrentCultureIgnoreCase))) continue;
            var target = !string.IsNullOrEmpty(exe) ? exe : path;
            if (ResolveLaunchTarget(target) != null) continue;                 // 能直接 Start
            if (AppsFolder.AumidForExePath(exe ?? path) != null) continue;    // 能反查到 AUMID
            if (AppsFolder.AumidByName(name) != null) continue;               // 能按名字查到 AUMID
            if (!string.IsNullOrEmpty(path) && ResolveLaunchTarget(path) != null) continue;
            bad.Add($"{name} [exe={exe ?? "null"} path={path}]");
        }
        RunLog.AppendFly($"launchpad: diag total={apps.Count} unlaunchable={bad.Count}");
        foreach (var b in bad.Take(30)) RunLog.AppendFly("launchpad: diag BAD " + b);
    }

    /// <summary>刚刚由启动台发起、还没出现在 Dock 上的应用：等它被刷新进 Dock 后补一次弹跳。</summary>
    private readonly HashSet<string> _launchPending = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 启动台列表：桌面/开始菜单全部快捷方式 + AppsFolder（UWP/MSIX：ChatGPT、Claude 这类没有 .lnk）
    /// + 运行中应用 + Dock 固定项，按 exe/AUMID 与名字去重。
    /// </summary>
    private List<(string Name, string Path, string? Exe)> CollectLaunchpadApps()
    {
        var list = new List<(string, string, string?)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var lnk in Shortcuts.ScanAllShortcuts())
            {
                var name = Path.GetFileNameWithoutExtension(lnk);
                var exe = Shortcuts.ResolveTarget(lnk);
                if (Shortcuts.IsLaunchpadJunk(lnk, exe)) continue;
                if (!seen.Add(exe ?? lnk)) continue;
                seenNames.Add(name);
                list.Add((name, lnk, exe));
            }
        }
        catch
        {
            // 扫描失败不影响已有结果
        }
        try
        {
            // UWP/Store 应用只按 AUMID 注册，开始在菜单里没有 .lnk，必须从 AppsFolder 补。
            // 命中缓存的枚举是 0 成本，缓存在 Dock 起来的预热里已经填好。
            foreach (var app in AppsFolder.Apps())
            {
                if (seenNames.Contains(app.Name)) continue;       // 与 .lnk / Dock 固定项同名的不重复铺
                if (!seen.Add(app.Target)) continue;
                seenNames.Add(app.Name);
                list.Add((app.Name, app.LaunchPath, app.IsAumid ? null : app.Target));
            }
        }
        catch
        {
            // AppsFolder 枚举失败不影响 .lnk 那部分
        }
        try
        {
            foreach (var w in RunningApps.Enumerate(_hwnd))
            {
                // python 脚本应用叫脚本名（app.py 这种太泛的用窗口标题），别再几个脚本都叫 pythonw
                var name = w.Script != null
                    ? ScriptHost.DisplayName(w.ExePath, w.Title)
                    : Path.GetFileNameWithoutExtension(w.ExePath);
                if (!seen.Add(w.ExePath)) continue;
                // 同名只留一个：ChatGPT/Claude 这类既是 MSIX 又在运行时，
                // 不挡的话启动台里会出现两个同名图标（一个 AUMID 版、一个 exe 版）。
                if (!seenNames.Add(name)) continue;
                list.Add((name, w.ExePath, w.ExePath));
            }
        }
        catch
        {
            // 窗口枚举失败不影响
        }
        // 剪贴板/拖入的临时图标（IsTempFile）不进启动台；只收固定项/常驻项
        foreach (var e in _entries.Where(x => !x.IsLaunchpad && !x.IsTempFile && !string.IsNullOrEmpty(x.ExePath)))
        {
            if (!seen.Add(e.ExePath!)) continue;
            if (!seenNames.Add(e.Name)) continue;
            list.Add((e.Name, e.LaunchTarget ?? e.ExePath!, e.ExePath));
        }
        // 用户在启动台右键「移出启动台」隐藏掉的条目
        var hidden = LaunchpadHiddenKeys();
        return list
            .Where(x => !hidden.Contains(LaunchpadHideKey(x.Item3, x.Item2)))
            .OrderBy(x => x.Item1, StringComparer.CurrentCulture).ToList();
    }

    /// <summary>启动台隐藏名单的身份键：优先用 exe，AUMID 这类没有 exe 的用 Path。</summary>
    private static string LaunchpadHideKey(string? exe, string path) =>
        string.IsNullOrWhiteSpace(exe) ? path : exe;

    private static HashSet<string> LaunchpadHiddenKeys() =>
        new((AppSettings.Current.LaunchpadHidden ?? new()).Where(k => !string.IsNullOrWhiteSpace(k)),
            StringComparer.OrdinalIgnoreCase);

    /// <summary>启动台右键「移出启动台」：写进 settings.json 隐藏名单（持续生效），并让下一次收集重算。</summary>
    private void HideFromLaunchpad(string name, string? exe, string path)
    {
        var key = LaunchpadHideKey(exe, path);
        if (string.IsNullOrWhiteSpace(key)) return;
        var s = AppSettings.Current;
        s.LaunchpadHidden ??= new List<string>();
        if (!s.LaunchpadHidden.Contains(key, StringComparer.OrdinalIgnoreCase))
        {
            s.LaunchpadHidden.Add(key);
            if (!s.Save())
                RunLog.AppendFly($"launchpad: hide save FAILED {name}");
        }
        _launchpadApps = null;      // 下次打开重新收集（会过滤隐藏项）
        _launchpadAppsAt = 0;
        RunLog.AppendFly($"launchpad: hide {name} key={key}");
    }

    /// <summary>
    /// 启动台图标：液态玻璃（liquid glass）——半透明磨砂圆角块，里面 3×3 个彩色小图标。
    /// 全部程序化绘制（DrawingVisual → RenderTargetBitmap）；位图按 96 DPI 输出，绘制坐标即像素。
    /// </summary>
    private ImageSource BuildLaunchpadIcon()
    {
        var dpi = ScreenDpi;
        var size = (int)Math.Ceiling(_baseIconSize * _peakScale * dpi);
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var pad = size * 0.05;
            var rect = new Rect(pad, pad, size - pad * 2, size - pad * 2);
            var rr = size * 0.225;

            // 1) 玻璃主体：顶部亮白 → 中部淡蓝 → 底部淡紫；带 alpha，让 Dock 条的模糊背景透上来才有玻璃感
            var glass = new LinearGradientBrush { StartPoint = new Point(0.15, 0), EndPoint = new Point(0.85, 1) };
            glass.GradientStops.Add(new GradientStop(Color.FromArgb(0xD8, 0xFF, 0xFF, 0xFF), 0));
            glass.GradientStops.Add(new GradientStop(Color.FromArgb(0xA6, 0xDE, 0xEA, 0xFF), 0.48));
            glass.GradientStops.Add(new GradientStop(Color.FromArgb(0x84, 0xC2, 0xD2, 0xF5), 1));
            dc.DrawRoundedRectangle(glass, null, rect, rr, rr);

            // 2) 里面 3×3 个彩色小图标（相邻不同色，看起来像一格格 App）
            Color[] keys =
            {
                Color.FromRgb(0x3B, 0x82, 0xF6), Color.FromRgb(0x34, 0xC7, 0x7B), Color.FromRgb(0xF2, 0xC1, 0x3D),
                Color.FromRgb(0xEB, 0x57, 0x57), Color.FromRgb(0x9B, 0x5D, 0xE5), Color.FromRgb(0x22, 0xB8, 0xCF),
                Color.FromRgb(0xF2, 0x8C, 0x3B), Color.FromRgb(0xE8, 0x6C, 0xA8), Color.FromRgb(0x5B, 0x8D, 0xEF)
            };
            var cell = size * 0.185;
            var gap = size * 0.052;
            var cr = cell * 0.3;
            var step = cell + gap;
            var origin = size * 0.5 - (step * 3 - gap) * 0.5;
            var i = 0;
            for (var row = 0; row < 3; row++)
            {
                for (var col = 0; col < 3; col++)
                {
                    var c = keys[i++];
                    var br = new Rect(origin + col * step, origin + row * step, cell, cell);
                    var fill = new LinearGradientBrush(Blend(c, 0.34), c, 90);
                    dc.DrawRoundedRectangle(fill, null, br, cr, cr);

                    // 每个小图标顶部一道反光，跟真图标一样有玻璃面
                    dc.PushClip(new RectangleGeometry(br, cr, cr));
                    var shine = new LinearGradientBrush(
                        Color.FromArgb(0x8A, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 90);
                    dc.DrawRectangle(shine, null, new Rect(br.X, br.Y, br.Width, br.Height * 0.55));
                    dc.Pop();
                }
            }

            // 3) 整块玻璃的顶部反光 + 底部内侧暗影（有这一层才有"厚度"，不然就是一张色片）
            dc.PushClip(new RectangleGeometry(rect, rr, rr));
            var gloss = new LinearGradientBrush(
                Color.FromArgb(0x92, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 90);
            dc.DrawRectangle(gloss, null, new Rect(rect.X, rect.Y, rect.Width, rect.Height * 0.44));
            var inner = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0.55),
                EndPoint = new Point(0, 1)
            };
            inner.GradientStops.Add(new GradientStop(Color.FromArgb(0x00, 0x1B, 0x27, 0x4A), 0));
            inner.GradientStops.Add(new GradientStop(Color.FromArgb(0x2A, 0x1B, 0x27, 0x4A), 1));
            dc.DrawRectangle(inner, null, new Rect(rect.X, rect.Y, rect.Width, rect.Height));
            dc.Pop();

            // 4) 边缘：上亮下暗的细描边，像玻璃边缘的光
            var edge = new LinearGradientBrush(
                Color.FromArgb(0x94, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x46, 0x2B, 0x3A, 0x6B), 90);
            dc.DrawRoundedRectangle(null, new Pen(edge, Math.Max(1, size * 0.012)), rect, rr, rr);
        }
        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    /// <summary>把颜色往白里推（amount=1 变纯白），用于小图标的顶部渐变色。</summary>
    private static Color Blend(Color c, double amount) => Color.FromRgb(
        (byte)Math.Min(255, c.R + (255 - c.R) * amount),
        (byte)Math.Min(255, c.G + (255 - c.G) * amount),
        (byte)Math.Min(255, c.B + (255 - c.B) * amount));

    private void RetryQueuedActivate(int attempt)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            var queued = _pendingActivate;
            if (queued == null)
            {
                _restoreQueueBusy = false;
                return;
            }
            if (_busyRestoring || _busyMinAnim || _animLayerBusy)
            {
                if (attempt < 5)    // 5 × 200ms，覆盖一段 460+170ms 的还原动画
                {
                    RetryQueuedActivate(attempt + 1);
                    return;
                }
                RunLog.AppendFly($"click: queue timeout {queued.Name} (still busy) -> system activate");
                _pendingActivate = null;
                _pendingActivateFromIcon = false;
                _restoreQueueBusy = false;
                var win = ResolveClick(queued, out _);
                if (win != null)
                {
                    if (!Native.IsWindowVisible(win.Hwnd) && WeChatActivation.Supports(queued.ProcessExe))
                        _ = WeChatActivation.WakeAsync(win.Hwnd);
                    else RunningApps.Activate(win.Hwnd);
                }
                return;
            }

            _pendingActivate = null;
            var fromIcon = _pendingActivateFromIcon;
            _pendingActivateFromIcon = false;
            _restoreQueueBusy = false;
            RunLog.AppendFly($"click: queue replay {queued.Name} attempt={attempt}");
            ActivateEntry(queued, fromIcon);
        };
        timer.Start();
    }

    /// <summary>
    /// 从 Dock 图标"长"回窗口。替身的落点必须和"最小化时那一对（画面 + 可见矩形）"完全一致，
    /// 否则真窗口一出现就会跳一下——这是"返回位置不对"的直接原因。
    /// </summary>
    private void AnimateRestore(DockEntry entry, AppWindow window)
    {
        if (_busyRestoring || _busyMinAnim || _animLayerBusy)
        {
            RunLog.AppendFly($"restore: busy, skip {entry.Name}");
            return;
        }

        // 提权窗口（任务管理器 / 管理员 PowerShell / 罗技 Options+ 的提权实例）：ShowWindow 会被
        // UIPI 丢弃，系统过渡动画也关不掉（DwmSetWindowAttribute 返回 E_HANDLE）。这时再播截图替身
        // 就会和系统自己的还原动画叠在一起，用户看到的是"替换一下、闪一下"。
        // 这类窗口直接交回系统还原 —— 效果和从任务栏点一下完全一致。
        if (Native.IsWindowHigherIntegrity(window.Hwnd))
        {
            RunLog.AppendFly($"restore: {entry.Name} 权限高于自身 -> 系统原生还原（不播替身）");
            RunningApps.Activate(window.Hwnd);
            RefreshRunning();
            return;
        }

        var iconPx = IconScreenRectPx(entry);
        var state = RunningApps.GetSnapshotState(window.Hwnd, TimeSpan.FromMinutes(30));

        BitmapSource shot;
        Rect targetPx;
        var source = "snapshot";
        var fallbackAnim = false;      // fallback 的占位画面只在短时长里铺开，不做整段 genie

        // 快照不仅要"矩形合法"，画面也得像这个窗口：事件路径存下的 DWM 帧可能是"应用图标放在纯色底上"
        // 或比例不对的图，拉到窗口大小就是"应用图标在放大"。不可信的当没有快照，走下面的兜底。
        var snapWhy = "";
        var snapOk = false;
        if (state != null)
        {
            if (!RunningApps.IsUsableRect(state.Value.RectPx)) snapWhy = "badRect";
            else if (!RunningApps.IsPlausibleWindowShot(state.Value.Shot, state.Value.RectPx, out var why, checkIconLike: false)) snapWhy = "badShot:" + why;
            else snapOk = true;
        }

        if (snapOk)
        {
            shot = state!.Value.Shot;
            targetPx = state.Value.RectPx;   // 与 shot 成对的可见矩形，落点必须用它
        }
        else
        {
            // 快照缺失或不合法（-32000 停靠矩形 / 黑图 / 屏外）：不再直接放弃动画，
            // 改成"图标 → 窗口"的简版：落点用最后看到的可见矩形，画面用应用图标。
            var reason = state == null ? "noSnapshot" : "badSnapshotRect";
            if (state != null)
            {
                RunLog.AppendFly($"restore: drop bad snapshot {entry.Name} rect=" +
                                 $"{state.Value.RectPx.Left:0},{state.Value.RectPx.Top:0} " +
                                 $"{state.Value.RectPx.Width:0}x{state.Value.RectPx.Height:0} why={snapWhy}");
                RunningApps.DumpShot("rejected-snapshot", state.Value.Shot);
                RunningApps.DropSnapshot(window.Hwnd);
            }

            var fallbackTarget = RunningApps.GetLastVisibleRect(window.Hwnd, TimeSpan.FromMinutes(30))
                                 ?? FallbackTargetPx(window.Hwnd);
            if (fallbackTarget == null || !RunningApps.IsUsableRect(fallbackTarget.Value))
            {
                RunLog.AppendFly($"restore: fallback({reason}) no usable target for {entry.Name} " +
                                 $"hwnd={window.Hwnd} windows={entry.Windows.Count} -> system animation");
                RunningApps.Activate(window.Hwnd);
                return;
            }

            // 以前这里拿 `entry.Icon`（256px 应用图标）当整块纹理拉伸成窗口 ——
            // 用户描述"最大化时出现一个图标变大"就是它：图标被放成窗口大小，糊成一坨。
            // 现在用"窗口形状的暗色占位"，形态仍然从 Dock 图标长出来，但不会被看成"图标放大"。
            // 没有动画快照时别再直接上深色占位块 —— 那就是用户看到的"点图标出来时闪一下"（占位块长开 → 真窗口浮现）。
            // 预存缩略图（窗口还看得见时存的画面，最小化/还原都可复用）有就用它，图像是真的，观感差别只在清晰度。
            // 首选 DWM 现取：系统保留着这个窗口的最后一帧（最小化也有），几毫秒出图，尺寸正确、内容最新
            var dwmShot = RunningApps.CaptureViaDwm(window.Hwnd, 1280);
            if (dwmShot != null && !RunningApps.IsPlausibleWindowShot(dwmShot, fallbackTarget.Value, out var dwmWhy))
            {
                // 最小化窗口的 DWM 缩略图有时是图标式画面/错比例，宁可退到预存缩略图或系统还原
                RunLog.AppendFly($"restore: reject dwm shot {entry.Name} {dwmShot.PixelWidth}x{dwmShot.PixelHeight} ({dwmWhy})");
                RunningApps.DumpShot("rejected-dwm", dwmShot);
                dwmShot = null;
            }
            var fbRect = fallbackTarget.Value;
            var stored = dwmShot == null
                ? RunningApps.GetStoredShots(window.Hwnd, TimeSpan.FromMinutes(30))
                    .FirstOrDefault(sh => !RunningApps.IsUnusableShot(sh) &&
                                          RunningApps.IsPlausibleWindowShot(sh, fbRect, out _))
                : null;
            if (dwmShot != null)
            {
                shot = dwmShot;
                targetPx = fallbackTarget.Value;
                fallbackAnim = false;
                source = $"fallback:{reason}+dwm";
            }
            else if (stored != null)
            {
                shot = stored;
                targetPx = fallbackTarget.Value;
                fallbackAnim = false;        // 有真画面就按正常时长播，不用那段"快速糊过去"的短动画
                source = $"fallback:{reason}+storedThumb";
            }
            else
            {
                // 没有真画面（DWM 现取和预存缩略图都失败）：以前这里播一块 240px 宽的深色占位，
                // 拉到大窗口上就是用户看到的"打开界面出现黑块/黑边"（日志里 26% 的还原走这条）。
                // 现在直接交回系统还原动画：宁可少一段 genie，也不要拿假画面冒充窗口。
                RunLog.AppendFly($"restore: no shot for {entry.Name} (dwm+stored failed) -> system restore");
                RunningApps.Activate(window.Hwnd);
                return;
            }
        }

        if (iconPx == null)
        {
            RunLog.AppendFly($"restore: no icon rect for {entry.Name} -> system animation");
            RunningApps.Activate(window.Hwnd);
            return;
        }

        RunningApps.DumpShot("restore-" + new string(source.Select(ch => char.IsLetterOrDigit(ch) ? ch : '-').ToArray()), shot);

        _busyRestoring = true;
        _animLayerBusy = true;
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        var restoreToMax = IsPlacementRestoreToMaximized(window.Hwnd);

        void Finish()
        {
            _busyRestoring = false;
            _animLayerBusy = false;
            EnableTransitions(window.Hwnd);   // 把系统过渡还给这个窗口（最大化/还原还要用）
            RefreshRunning();
        }

        void RevealWindow()
        {
            // 系统还原过渡临时关掉：替身已经在终态，系统再播一段就变成"两次动画"
            DisableTransitions(window.Hwnd);
            if (restoreToMax) Native.ShowWindow(window.Hwnd, Native.SW_SHOWMAXIMIZED);
            else Native.ShowWindow(window.Hwnd, Native.SW_RESTORE);
            // 提权窗口（任务管理器、管理员 PowerShell、罗技 Options+ 的提权实例）上 ShowWindow 会被
            // UIPI 静默丢弃：调用不报错、窗口也不动一碗。这里必须验证，否则替身照常淡出，用户看到的
            // 就是"弹出来一下就没了"。验证不过就走消息通道（任务栏用的那条，跨权限有效）。
            if (Native.IsIconic(window.Hwnd))
            {
                var ok = Native.RestoreWindow(window.Hwnd);
                RunLog.AppendFly($"restore: ShowWindow ignored {entry.Name} -> SC_RESTORE {(ok ? "ok" : "failed")}");
            }
            // 等真窗口这一帧真的合成出来，再撤替身，否则中间会露一帧桌面（黑闪）
            Native.DwmFlush();
        }

        RunLog.AppendFly($"restore: entry={entry.Name} from={iconPx.Value.Left:0},{iconPx.Value.Top:0} " +
                         $"to={targetPx.Left:0},{targetPx.Top:0} {targetPx.Width:0}x{targetPx.Height:0} " +
                         $"shot={shot.PixelWidth}x{shot.PixelHeight} toMax={restoreToMax} source={source}");

        var durationMs = fallbackAnim ? FallbackRestoreMs : RestoreDurationMs;
        if (PrepareFly(shot, targetPx, iconPx.Value, 0f, out var targetRel, out var iconRel, out var layer))
        {
            layer!.PresentStatic(iconRel, 0f);   // 替身从图标那一点开始（此刻屏幕上确实只有 Dock）
            layer.PlayAnimation(iconRel, targetRel, durationMs, 0f, 1f, genie: true, () =>
            {
                try
                {
                    RevealWindow();     // 替身正好盖住窗口该出现的位置，这时才放真窗口出来
                    // 以前这里立刻开始 170ms 淡出。Electron / Chromium / UWP 这类窗口刚还原时内容要几十到几百毫秒
                    // 才重绘出来，淡出一结束露出来的是一块空白/黑底，随后内容"啪"地出现——就是"打开界面偶尔闪一下"。
                    // 现在先让替身保持原样，等真窗口的 DWM 画面已经有内容（或超时）再淡出。
                    var realNow = RunningApps.VisibleRectPx(window.Hwnd);
                    if (realNow != null && !(Math.Abs(realNow.Value.Left - targetPx.Left) <= 6 &&
                                             Math.Abs(realNow.Value.Top - targetPx.Top) <= 6 &&
                                             Math.Abs(realNow.Value.Width - targetPx.Width) <= 6 &&
                                             Math.Abs(realNow.Value.Height - targetPx.Height) <= 6))
                        RunLog.AppendFly($"restore: rect mismatch {entry.Name} anim={targetPx.Left:0},{targetPx.Top:0} " +
                                         $"{targetPx.Width:0}x{targetPx.Height:0} real={realNow.Value.Left:0},{realNow.Value.Top:0} " +
                                         $"{realNow.Value.Width:0}x{realNow.Value.Height:0}");
                    WaitUntilPainted(window.Hwnd, shot, PaintWaitMaxMs, () =>
                    {
                        try
                        {
                            // 交叉淡出：真窗口在底下把内容画完，替身原地淡出，避免"最后一帧跳变"
                            layer.PlayAnimation(targetRel, targetRel, CrossFadeMs, 1f, 0f, genie: false, () =>
                            {
                                RunSafely(layer.Hide);
                                DiagFrame("restore: afterHide", targetPx);
                                RunningApps.Activate(window.Hwnd);
                                Finish();
                            }, Dispatcher);
                        }
                        catch (Exception ex2)
                        {
                            RunLog.AppendFly("restore: crossfade failed " + ex2.Message);
                            RunSafely(layer.Hide);
                            RunSafely(() => RunningApps.Activate(window.Hwnd));
                            Finish();
                        }
                    });
                }
                catch (Exception ex)
                {
                    RunLog.AppendFly("restore: finish failed " + ex.Message);
                    RunSafely(layer.Hide);
                    RunSafely(() => RunningApps.Activate(window.Hwnd));
                    Finish();
                }
            }, Dispatcher, reverse: true);   // 倒放：窗口从图标里"倒"出来
            return;
        }

        // 兜底：切片版
        FlyLayer.Play(shot, iconPx.Value, targetPx, dpi, durationMs, 0.0, 1.0, () =>
        {
            RunSafely(RevealWindow);
            RunSafely(() => RunningApps.Activate(window.Hwnd));
            Finish();
        });
    }

    /// <summary>真窗口露面后最多等它画好内容这么久（ms）。内容一出现就立刻进入淡出，不会白等满。</summary>
    private const int PaintWaitMaxMs = 380;

    /// <summary>
    /// 到了 PaintWaitMaxMs 还没画好时，替身最多再顶着等到这个时长（ms）。
    /// 为什么需要：替身手里是"窗口还看得见时"的**真画面**，真窗口这会儿是黑/空的；
    /// 一超时就淡出，用户看到的就是整块黑屏（实测哔哩哔哩视频窗口 14:51:52、14:53:56 两次都是
    /// `paint-wait ... result=timeout waited≈460ms`，随后淡出 → 黑屏，且窗口自己后来也不重绘了）。
    /// 顶着替身最多多花 0.5 秒，比露黑屏好；超过就一直等到硬上限再淡出，绝不无限期挂着。
    /// </summary>
    private const int PaintWaitHoldMaxMs = 900;

    /// <summary>
    /// 等还原后的真窗口"画好了"再回调 done（UI 线程）。判据：它的 DWM 缩略图已经不是黑/纯色。
    /// 探测在工作线程上跑（每次几十毫秒），不会卡住 Dock。以下情况不白等，直接回调：
    ///  · DWM 缩略图根本挂不上（例如更高权限的窗口）——再试也没用；
    ///  · 动画用的那张画面本身就是黑/纯色（黑底终端之类），"有内容"这个判据对它没意义。
    /// 到了 PaintWaitMaxMs 还没画好不立刻放弃，继续顶到 PaintWaitHoldMaxMs 再淡出（避免露黑屏）。
    /// </summary>
    private void WaitUntilPainted(IntPtr hwnd, BitmapSource animShot, int maxMs, Action done)
    {
        _ = Task.Run(async () =>
        {
            var sw = Stopwatch.StartNew();
            var why = "timeout";
            var checkedFlat = false;
            long kickedAt = -1000;      // 上一次"补还原"的时刻（ms）；初始值让它第一次就补一次
            try
            {
                while (true)
                {
                    BitmapSource? probe = null;
                    try { probe = RunningApps.CaptureViaDwm(hwnd, 192); } catch { /* 当作没画好 */ }
                    var stage = RunningApps.LastDwmFailStage;     // 必须紧跟在调用后读（线程静态）
                    // 最小化窗口同样能取到 DWM 最后一帧缩略图，所以"有图"不等于"还原成功、已经画好"。
                    // 不在这里卡一道 IsIconic，提权窗口（ShowWindow 被 UIPI 丢弃）就会 85ms 判成
                    // painted，替身随即淡出 —— 用户看到的就是"弹出来一下、闪一下没了"。
                    if (probe != null && !Native.IsIconic(hwnd)) { why = "painted"; break; }
                    if (stage == 1) { why = "probe-unavailable"; break; }

                    // 还原被系统吞了（跨权限）：隔 150ms 补一次还原，别干等替身顶到硬上限
                    if (Native.IsIconic(hwnd) && sw.ElapsedMilliseconds - kickedAt >= 150)
                    {
                        kickedAt = sw.ElapsedMilliseconds;
                        Native.RestoreWindow(hwnd);
                    }

                    // 第一次探测没成功才去判断动画画面是不是纯色（4K 图取样要几十毫秒，别拖慢常见的"一次就好"）
                    if (!checkedFlat)
                    {
                        checkedFlat = true;
                        var flatAnim = false;
                        try { flatAnim = RunningApps.IsUnusableShot(animShot); } catch { /* 取样失败就按有内容处理 */ }
                        if (flatAnim) { why = "flat-anim-shot"; break; }
                    }

                    // 到点了还没画好：替身继续顶着（它是真画面），别淡出去露黑屏；顶到硬上限才放弃
                    if (sw.ElapsedMilliseconds >= maxMs)
                    {
                        if (sw.ElapsedMilliseconds >= PaintWaitHoldMaxMs) { why = "hold-timeout"; break; }
                        await Task.Delay(60);
                        continue;
                    }
                    await Task.Delay(20);
                }
            }
            catch
            {
                why = "error";
            }
            RunLog.AppendFly($"restore: paint-wait hwnd={hwnd} result={why} waited={sw.ElapsedMilliseconds}ms");
            try { _ = Dispatcher.BeginInvoke(done); }
            catch { /* 正在退出：不用再收尾 */ }
        });
    }

    /// <summary>最小化窗口还原后将处于的屏幕矩形（物理像素）。
    /// 最小化状态下 GetWindowPlacement.showCmd == SW_SHOWMINIMIZED，此时 flags 的 WPF_RESTORETOMAXIMIZED
    /// 才表示"还原后会回到最大化"；rcNormalPosition 只是"非最大化时的位置"，直接用会飞错目标。</summary>
    internal static Rect? RestoreTargetPx(IntPtr hwnd)
    {
        var placement = new Native.WINDOWPLACEMENT { length = Marshal.SizeOf<Native.WINDOWPLACEMENT>() };
        if (!Native.GetWindowPlacement(hwnd, ref placement)) return null;

        if ((placement.flags & Native.WPF_RESTORETOMAXIMIZED) != 0 || placement.showCmd == Native.SW_SHOWMAXIMIZED)
            return MaximizedRectPx(hwnd);

        var r = placement.rcNormalPosition;
        if (r.Width <= 0 || r.Height <= 0) return null;
        return new Rect(r.Left, r.Top, r.Width, r.Height);
    }

    /// <summary>窗口所在显示器上"最大化后的实际矩形"（物理像素）。
    /// 最大化窗口的 GetWindowRect 比屏幕大出约 8px 边框（DWM 3D 边框残留），可见区域其实是工作区；
    /// 用实测可见矩形，避免替身飞到"屏幕外 8px"的目标、落点又收回工作区造成二次跳变。</summary>
    private static Rect? MaximizedRectPx(IntPtr hwnd)
    {
        var mon = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);
        var info = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
        if (!Native.GetMonitorInfoW(mon, ref info)) return null;
        return new Rect(info.rcWork.Left, info.rcWork.Top, info.rcWork.Width, info.rcWork.Height);
    }

    /// <summary>
    /// 没有可用快照时的兜底落点：RestoreTargetPx（最大化→工作区 / 否则 rcNormalPosition），
    /// 再扣掉 DWM 的不可见缩放边框，换成"肉眼可见矩形"。
    /// 差几个像素也好过"完全没有动画直接弹出来"。
    /// </summary>
    private static Rect? FallbackTargetPx(IntPtr hwnd)
    {
        var t = RestoreTargetPx(hwnd);
        if (t == null) return null;
        // 最大化窗口：RestoreTargetPx 返回的就是 rcWork（肉眼可见区域），
        // 不能再按"不可见缩放边框"扣 12px —— 否则替身落点比真窗口小一圈，
        // 交叉淡出的最后一帧窗口边缘会向外跳 12px（日志里 37 次 to=12,0 3816x2032 就是它）。
        if (IsMaximizedTarget(hwnd)) return t;
        return ShrinkByMetrics(hwnd, t.Value);
    }

    /// <summary>这个窗口（可能正被最小化）还原后是不是最大化，或者当前就是最大化。</summary>
    private static bool IsMaximizedTarget(IntPtr hwnd)
    {
        if (Native.IsZoomed(hwnd)) return true;
        var placement = new Native.WINDOWPLACEMENT { length = Marshal.SizeOf<Native.WINDOWPLACEMENT>() };
        if (!Native.GetWindowPlacement(hwnd, ref placement)) return false;
        return placement.showCmd == Native.SW_SHOWMAXIMIZED ||
               (placement.showCmd == Native.SW_SHOWMINIMIZED &&
                (placement.flags & Native.WPF_RESTORETOMAXIMIZED) != 0);
    }

    /// <summary>
    /// 没有窗口画面时用的替身纹理：一块"窗口形状"的暗色占位（按目标宽高比），
    /// 取代以前的"应用图标拉伸" —— 后者会被看成"图标变大"，用户明确说不对。
    /// </summary>
    private static BitmapSource BuildPlaceholderShot(Rect target)
    {
        var w = 240;
        var h = Math.Max(60, (int)Math.Round(240.0 * Math.Max(1, target.Height) / Math.Max(1, target.Width)));
        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var brush = new LinearGradientBrush(
                Color.FromArgb(0xEE, 0x2D, 0x2D, 0x35),
                Color.FromArgb(0xEE, 0x15, 0x15, 0x19), 90);
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(0x3D, 0xFF, 0xFF, 0xFF)), 1);
            dc.DrawRoundedRectangle(brush, pen, new Rect(0.5, 0.5, Math.Max(1, w - 1), Math.Max(1, h - 1)), 10, 10);
        }
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private static bool IsPlacementRestoreToMaximized(IntPtr hwnd)
    {
        var placement = new Native.WINDOWPLACEMENT { length = Marshal.SizeOf<Native.WINDOWPLACEMENT>() };
        if (!Native.GetWindowPlacement(hwnd, ref placement)) return false;
        return placement.showCmd == Native.SW_SHOWMINIMIZED
            && (placement.flags & Native.WPF_RESTORETOMAXIMIZED) != 0;
    }

    /// <summary>初始化 DComp 替身层（整屏 swapchain，GPU 合成）。失败则回退切片版。</summary>
    private bool EnsureDCompFly()
    {
        if (_dcompFlyTried) return _dcompFly != null;
        _dcompFlyTried = true;
        try
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            _fsW = Native.GetSystemMetrics(Native.SM_CXSCREEN);
            _fsH = Native.GetSystemMetrics(Native.SM_CYSCREEN);

            var layer = new DCompFlyLayer();
            StartupTrace.Mark("dcomp fly layer created");
            if (!layer.Initialize(_fsW, _fsH))
            {
                layer.Dispose();
                RunLog.AppendFly($"dock: dcomp fly init FAILED, fallback to slices");
                return false;
            }

            // 预热一帧再藏起来：第一次 Show 会建 DWM 合成资源
            layer.Show(0, 0, _fsW, _fsH);
            // 预热 swapchain 到"整屏 + 图标"的典型包围盒（降采样后约 2898x1638）：
            // 第一次全屏最小化只需要同量级 resize，比从整屏重建快。
            layer.SetTargetRect(0, 0, _fsW + 24, _fsH + 24);
            layer.Hide();

            _dcompFly = layer;
            RunLog.AppendFly($"dock: dcomp fly ready {_fsW}x{_fsH}");
            try
            {
                _mirror = new DwmMirrorWindow { BeforeShow = h => VirtualDesktop.EnsureOnCurrentDesktop(h, "mirror") };
                VirtualDesktop.RegisterHandle(_mirror.Handle);
                RunLog.AppendFly("mirror: ready");
            }
            catch (Exception ex) { RunLog.AppendFly("mirror: create failed " + ex.Message); }
            return true;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("dock: dcomp fly init exception " + ex.Message);
            return false;
        }
    }

    /// <summary>
    /// 把替身层准备好：定位到 a∪b 的包围盒、上传快照、显示窗口（还没画内容）。
    /// swapchain 只覆盖这个包围盒，整屏覆盖在 4K 上太贵（实测 38fps）。
    /// 返回 false 表示 DComp 不可用，调用方走 FlyLayer 切片兜底。
    /// </summary>
    private bool PrepareFly(BitmapSource shot, Rect aPx, Rect bPx, float initialAlpha,
        out Rect aRel, out Rect bRel, out DCompFlyLayer? layer)
    {
        aRel = aPx;
        bRel = bPx;
        layer = null;
        if (!EnsureDCompFly() || _dcompFly == null) return false;

        var l = _dcompFly;
        try
        {
            var bounds = Rect.Union(aPx, bPx);
            bounds.Inflate(12, 12);
            var bx = (int)Math.Floor(bounds.Left);
            var by = (int)Math.Floor(bounds.Top);
            var bw = (int)Math.Ceiling(bounds.Width);
            var bh = (int)Math.Ceiling(bounds.Height);

            l.SetTargetRect(bx, by, bw, bh);
            l.SetTexture(shot, opaque: true);

            aRel = new Rect(aPx.Left - bx, aPx.Top - by, aPx.Width, aPx.Height);
            bRel = new Rect(bPx.Left - bx, bPx.Top - by, bPx.Width, bPx.Height);

            // 关键顺序：先把第一帧塞进 swapchain，再显示窗口。
            // 反过来（先 Show 再渲染）时，DWM 合成到的是 swapchain 里上一段动画的残留内容
            // ——通常就是上次最小化停在图标处的那一小块，看起来正是"界面先变小一点、然后才开始最小化"。
            l.RenderStatic(aRel, initialAlpha);
            l.Show(bx, by, bw, bh);

            layer = l;
            return true;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("fly: prepare failed " + ex.Message);
            RunSafely(l.Hide);
            return false;
        }
    }

    private static void RunSafely(Action? action)
    {
        if (action == null) return;
        try
        {
            action();
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("fly: action error " + ex.Message);
        }
    }

    /// <summary>窗口已经最小化、拿不到实时边框时，用系统度量扣掉不可见边框。</summary>
    /// <summary>窗口已经最小化、拿不到实时边框时，用系统度量扣掉不可见边框。
    /// Win11 的不可见缩放边框只出现在左/右/下三边（顶部标题栏从 0 开始），
    /// 以前上下左右都扣，顶部会凭空上移一截，落点反而更歪。</summary>
    private static Rect ShrinkByMetrics(IntPtr hwnd, Rect target)
    {
        const long WS_THICKFRAME = 0x00040000;
        var style = Native.GetWindowLongPtr(hwnd, Native.GWL_STYLE).ToInt64();
        if ((style & WS_THICKFRAME) == 0) return target;

        var fx = Native.GetSystemMetrics(Native.SM_CXSIZEFRAME) + Native.GetSystemMetrics(Native.SM_CXPADDEDBORDER);
        var fy = Native.GetSystemMetrics(Native.SM_CYSIZEFRAME) + Native.GetSystemMetrics(Native.SM_CXPADDEDBORDER);
        if (fx <= 0 || fy <= 0) return target;
        if (target.Width <= 2 * fx + 40 || target.Height <= 2 * fy + 40) return target;
        return new Rect(target.Left + fx, target.Top, target.Width - 2 * fx, target.Height - fy);
    }

    private Rect? IconScreenRectPx(DockEntry entry)
    {
        var v = _visuals.FirstOrDefault(x => ReferenceEquals(x.Entry, entry));
        if (v == null) return null;
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        // 必须用【当前】值：替身要落到的位置是图标"现在真正画在屏幕上"的位置。
        // 取渲染线程发布的实时值（State.Offsets/Scales），不用 UI 侧的 CurOffset/CurScale 缓存：
        // 图标刚重建或布局刚变时缓存还没同步，落点会偏 50~120px（用户看到的"没吸进原图标"）。
        // 以前靠 PlayAnimation 开头等 200ms 歪打正着地完成了这次同步，200ms 修掉后就得自己取实时值。
        var offset = v.CurOffset;
        var scale = Math.Max(1.0, v.CurScale);
        var gpu = _gpu;
        var idx = _visuals.IndexOf(v);
        var offArr = gpu?.State.Offsets;
        var sclArr = gpu?.State.Scales;
        if (gpu != null && idx >= 0 && offArr != null && sclArr != null &&
            idx < offArr.Length && idx < sclArr.Length)
        {
            offset = offArr[idx] / dpi;
            scale = Math.Max(1.0, sclArr[idx]);
        }
        var centerX = v.BaseCenter + offset;
        var barTop = Height - BarBottomMargin - BarHeight;
        var bottom = barTop + v.CurTop + _iconSize;          // 图标底边（缩放基准在底边中点）
        var size = _iconSize * scale;
        var left = Left + centerX - size / 2;
        var top = Top + bottom - size;
        return new Rect(left * dpi, top * dpi, size * dpi, size * dpi);
    }

    /// <summary>自检用：把替身层动画帧回读成 PNG（GDI 抓不到 DComp 层，只能走 GPU 回读）。</summary>
    internal void DumpFlyFrames(string? dir)
    {
        try
        {
            if (dir != null) Directory.CreateDirectory(dir);
            if (_dcompFly != null) _dcompFly.DumpDir = dir;
        }
        catch { /* 转储不可用不影响动画 */ }
    }

    /// <summary>单次起落时长（起 115ms + 落 135ms，末帧留 10ms 间隔）。</summary>
    private const double BounceHopMs = 260;

    /// <summary>
    /// 来消息/请求注意的节奏：每轮跳 3 下 → 停 560ms → 再跳 3 下，一共 2 轮（≈2.1 秒）。
    /// 用户 12-01 反馈"8 下连着跳看着像一直跳"，改成"跳几下、停一下、再跳几下"才像提醒。
    /// </summary>
    private const int AttentionHopPerRound = 3;
    private const int AttentionRounds = 2;
    private const double AttentionRoundGapMs = 560;

    /// <summary>同一窗口这期间内只起跳一次：连发消息时让当前这一段跳完，避免动画中途被打断（会瞬间掉回底部再起跳）。</summary>
    private const double AttentionGapMs = 2000;

    private static double AttentionBounceMs =>
        AttentionRounds * (BounceHopMs * AttentionHopPerRound) + (AttentionRounds - 1) * AttentionRoundGapMs;

    // ---------------- 未读角标（iPhone 那种红色计数）----------------
    //
    // 两种来源，同一个角标：
    //   · 请求注意（HSHELL_FLASH / EVENT_SYSTEM_ALERT，微信 QQ 来消息就是它）→ 累加计数；
    //   · 通知中心的系统通知条数 → 由 MenuBarWindow 每次轮询同步过来（SyncNotifBadges）。
    // 两者取大者显示（同一条消息既闪窗又进通知中心时不会算成 2 条）。
    // 用户点进这个应用（Dock 图标、顶栏小图标、后台应用面板里的行）就把两条来源一起清掉。
    private readonly Dictionary<DockEntry, int> _appBadge = new();
    private readonly Dictionary<DockEntry, int> _notifBadge = new();

    /// <summary>用户从 Dock 打开了某个应用（exe, 第一窗口句柄）：通知中心据此把该应用的通知算作已读。</summary>
    internal event Action<string?, IntPtr>? AppOpenedByUser;

    private int BadgeOf(DockEntry e) =>
        Math.Max(_appBadge.TryGetValue(e, out var a) ? a : 0, _notifBadge.TryGetValue(e, out var b) ? b : 0);

    /// <summary>通知中心推过来的"每个应用有几条未读系统通知"：全量覆盖，0 条就熄灯。</summary>
    internal void SyncNotifBadges(IReadOnlyList<(string App, string? Exe, IntPtr Hwnd, int Count)> items)
    {
        var next = new Dictionary<DockEntry, int>();
        foreach (var it in items)
        {
            if (it.Count <= 0) continue;
            var entry = MatchEntry(it.App, it.Exe, it.Hwnd);
            if (entry == null || entry.IsLaunchpad || entry.IsTrash) continue;
            next.TryGetValue(entry, out var cur);
            next[entry] = Math.Max(cur, it.Count);
        }

        var changed = new List<DockEntry>();
        foreach (var e in _notifBadge.Keys.Union(next.Keys).ToList())
        {
            var before = _notifBadge.TryGetValue(e, out var b) ? b : 0;
            var after = next.TryGetValue(e, out var n) ? n : 0;
            if (before == after) continue;
            if (after <= 0) _notifBadge.Remove(e);
            else _notifBadge[e] = after;
            changed.Add(e);
        }
        foreach (var e in changed) UpdateAppBadge(e);
        if (changed.Count > 0)
            RunLog.AppendFly($"badge: notif sync changed={changed.Count} items={items.Count}");
    }

    /// <summary>
    /// 通知里的应用 → Dock 图标。三级匹配：窗口句柄（最准，同一 exe 多窗口也对）→ exe 路径 → 名字/窗口标题。
    /// 匹配不到就返回 null：应用没开或不在 Dock 上时不该硬塞角标。
    /// </summary>
    private DockEntry? MatchEntry(string? app, string? exe, IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero)
        {
            var byHwnd = _entries.FirstOrDefault(e => e.Windows.Any(w => w.Hwnd == hwnd));
            if (byHwnd != null) return byHwnd;
        }
        if (!string.IsNullOrWhiteSpace(exe))
        {
            var byExe = _entries.FirstOrDefault(e => string.Equals(e.ExePath, exe, StringComparison.OrdinalIgnoreCase));
            if (byExe != null) return byExe;
        }
        if (string.IsNullOrWhiteSpace(app)) return null;

        var appStem = Path.GetFileNameWithoutExtension(app.Trim());
        foreach (var e in _entries)
        {
            if (e.IsLaunchpad || e.IsTrash) continue;
            var exeStem = string.IsNullOrEmpty(e.ExePath) ? "" : Path.GetFileNameWithoutExtension(e.ExePath);
            if (!string.IsNullOrEmpty(exeStem) &&
                (string.Equals(exeStem, appStem, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(exeStem, app, StringComparison.OrdinalIgnoreCase)))
                return e;
            if (e.Name.Contains(app, StringComparison.OrdinalIgnoreCase) ||
                app.Contains(e.Name, StringComparison.OrdinalIgnoreCase) ||
                e.Windows.Any(w => !string.IsNullOrEmpty(w.Title) && w.Title.Contains(app, StringComparison.OrdinalIgnoreCase)))
                return e;
        }
        return null;
    }

    private void BumpAppBadge(DockEntry entry)
    {
        if (entry.IsLaunchpad || entry.IsTrash) return;
        _appBadge.TryGetValue(entry, out var n);
        _appBadge[entry] = ++n;
        UpdateAppBadge(entry);
        var rect = IconScreenRectPx(entry);
        RunLog.AppendFly(rect is { } r
            ? $"badge: {entry.Name} count={BadgeOf(entry)} icon={r.X:0},{r.Y:0} {r.Width:0}x{r.Height:0}"
            : $"badge: {entry.Name} count={BadgeOf(entry)}");
    }

    private void ClearAppBadge(DockEntry entry)
    {
        var had = _appBadge.Remove(entry) | _notifBadge.Remove(entry);   // 两个来源一起清
        if (!had) return;
        UpdateAppBadge(entry);
        RunLog.AppendFly($"badge: {entry.Name} cleared");
    }

    /// <summary>顶栏 / 面板那边「点进去」时按 exe 清角标（顶栏是按 exe 认应用的）。</summary>
    internal void ClearAppBadgeByExe(string? exe)
    {
        if (string.IsNullOrEmpty(exe)) return;
        // 脚本应用在 Dock 上的身份是脚本路径，顶栏传进来的却是进程 exe（pythonw.exe）：按它的解释器比
        foreach (var e in _entries.Where(x => string.Equals(x.ProcessExe, exe, StringComparison.OrdinalIgnoreCase)).ToList())
            ClearAppBadge(e);
    }

    /// <summary>按窗口句柄清角标（面板里点某一行 = 进那个窗口）。</summary>
    internal void ClearAppBadgeByHwnd(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        foreach (var e in _entries.Where(x => x.Windows.Any(w => w.Hwnd == hwnd)).ToList())
            ClearAppBadge(e);
    }

    /// <summary>
    /// 角标更新：计数画进场景快照（PublishScene 时按需重烘位图上传 GPU），渲染线程发现 Badge 变了会回弹一下。
    /// </summary>
    private void UpdateAppBadge(DockEntry entry)
    {
        PublishScene();
    }

    /// <summary>
    /// macOS 那种"图标跳一下"（GPU 渲染线程里跑，弹跳和波浪互不干扰）：
    ///   · 应用第一次出现在 Dock（新启动）→ 跳 2 下；
    ///   · 应用请求用户注意（EVENT_SYSTEM_ALERT / HSHELL_FLASH，微信 QQ 来消息就是它）→ 跳 hops 下 × rounds 轮。
    /// </summary>
    private void BounceIcon(IconVisual v, int hops, int rounds = 1, double roundGapMs = 0)
    {
        _gpu?.BounceAttention(GpuKeyFor(v.Entry), hops, rounds, roundGapMs);
    }

    private void BounceEntry(DockEntry entry, int hops, int rounds = 1, double roundGapMs = 0)
    {
        var v = _visuals.FirstOrDefault(x => ReferenceEquals(x.Entry, entry));
        if (v != null) BounceIcon(v, hops, rounds, roundGapMs);
    }

    /// <summary>
    /// 通知中心来了新通知：按应用名 / exe / 窗口句柄找到 Dock 图标，让它按"跳几下停一下"的节奏跳一轮。
    /// 找不到对应图标（应用没开、不在 Dock 上）就什么都不做 —— 横幅照常弹。
    /// </summary>
    internal void BounceForApp(string? app, string? exe, IntPtr hwnd)
    {
        var entry = MatchEntry(app, exe, hwnd);
        if (entry == null) { RunLog.AppendFly($"bounce: notif no entry app={app}"); return; }
        RunLog.AppendFly($"bounce: notif entry={entry.Name} hops={AttentionHopPerRound}x{AttentionRounds}");
        BounceEntry(entry, AttentionHopPerRound, AttentionRounds, AttentionRoundGapMs);
    }

    /// <summary>应用请求注意（闪窗/来消息）→ 对应 Dock 图标跳几下，AttentionGapMs 内同一窗口只起跳一次。</summary>
    private void OnAlertEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (idObject != 0 || hwnd == IntPtr.Zero) return;
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                var entry = _entries.FirstOrDefault(e => e.Windows.Any(w => w.Hwnd == hwnd));
                if (entry == null) return;
                var now = _clock.Elapsed.TotalMilliseconds;
                if (_lastAlertAt.TryGetValue(hwnd, out var last) && now - last < AttentionGapMs) return;
                _lastAlertAt[hwnd] = now;
                RunLog.AppendFly($"bounce: alert hwnd={hwnd} entry={entry.Name} hops={AttentionHopPerRound}x{AttentionRounds} dur={AttentionBounceMs:0}ms");
                BounceEntry(entry, AttentionHopPerRound, AttentionRounds, AttentionRoundGapMs);
                BumpAppBadge(entry);
            }
            catch { /* 弹跳失败不影响其它逻辑 */ }
        });
    }

    /// <summary>自检用：某个窗口对应的 Dock 图标屏幕矩形（物理像素）。</summary>
    internal Rect? IconRectForWindow(IntPtr hwnd)
    {
        var entry = _entries.FirstOrDefault(e => e.Windows.Any(w => w.Hwnd == hwnd));
        return entry != null ? IconScreenRectPx(entry) : null;
    }

    /// <summary>
    /// 自检用：图标此刻真实画在屏幕哪里（含放大/位移，物理像素）—— GPU 版直接按渲染线程发布的值算，
    /// 和 IconScreenRectPx 两条独立来源对上，才说明替身落点真的是图标所在位置。
    /// </summary>
    internal Rect? IconVisualRectPx(IntPtr hwnd)
    {
        var entry = _entries.FirstOrDefault(e => e.Windows.Any(w => w.Hwnd == hwnd));
        var v = entry != null ? _visuals.FirstOrDefault(x => ReferenceEquals(x.Entry, entry)) : null;
        if (v == null) return null;
        var gpu = _gpu;
        var dpi = ScreenDpi;
        var idx = _visuals.IndexOf(v);
        var off = gpu?.State.Offsets;
        var scl = gpu?.State.Scales;
        if (off == null || scl == null || idx < 0 || idx >= off.Length || idx >= scl.Length) return null;
        var cx = (Left + v.BaseCenter + off[idx] / dpi) * dpi;
        var size = _iconSize * scl[idx] * dpi;
        // 渲染层的公式（DCompDockLayer 波浪循环）：iconBottom = BarTop + (BarHeight - IconSize)/2 + IconSize
        // 换算到窗口坐标 = Height - BarBottomMargin - (BarHeight - IconSize)/2。之前这里多减了一个
        // _iconSize，自检里 visual 比 computed 高整整一个图标（delta=(0,56,0) MISMATCH）。
        var bottom = (Top + Height - BarBottomMargin - (BarHeight - _iconSize) / 2) * dpi;
        return new Rect(cx - size / 2, bottom - size, size, size);
    }

    /// <summary>自检用：不经鼠标（避开 hover 放大把点击带偏），直接触发某个窗口的还原动画。</summary>
    internal void TestRestore(IntPtr hwnd)
    {
        var entry = _entries.FirstOrDefault(e => e.Windows.Any(w => w.Hwnd == hwnd));
        var window = entry?.Windows.FirstOrDefault(w => w.Hwnd == hwnd);
        if (entry != null && window != null) AnimateRestore(entry, window);
    }

    /// <summary>自检用：某个窗口所属应用在 Dock 上的全部窗口（顺序 = 枚举顺序 = 预览卡片顺序）。</summary>
    internal List<AppWindow> EntryWindowsFor(IntPtr hwnd)
    {
        var entry = _entries.FirstOrDefault(e => e.Windows.Any(w => w.Hwnd == hwnd));
        return entry?.Windows.ToList() ?? new List<AppWindow>();
    }

    /// <summary>自检用：应用（按窗口句柄定位）的 Dock 图标屏幕矩形（物理像素）。</summary>
    internal Rect? IconRectForEntry(IntPtr hwnd) => IconRectForWindow(hwnd);

    internal bool PreviewOpen => _preview?.IsOpen == true;

    /// <summary>自检用：当前预览里的卡片数据（没开预览就是 null）。</summary>
    internal IReadOnlyList<PreviewItem>? PreviewItems => _preview?.IsOpen == true ? _preview.Items : null;

    /// <summary>自检用：第 index 张卡片在屏幕上的矩形（物理像素）。</summary>
    internal Rect? PreviewCardRectPx(int index) => _preview?.CardRectPx(index);

    /// <summary>自检用：某张卡右上角 ✕ 的屏幕矩形（物理像素）。</summary>
    internal Rect? PreviewCloseRectPx(IntPtr hwnd) => _preview?.CloseRectPx(hwnd);

    /// <summary>自检用：某张卡缩略图的屏幕矩形（物理像素）。</summary>
    internal Rect? PreviewThumbRectPx(IntPtr hwnd) => _preview?.ThumbRectPx(hwnd);

    /// <summary>自检用：某张卡是否已经拿到真实窗口画面（false = 还挂着应用图标占位）。</summary>
    internal bool PreviewThumbReady(IntPtr hwnd) => _preview?.ThumbReady(hwnd) == true;

    /// <summary>自检用：预览里的缩略图是否全都到位了。</summary>
    internal bool PreviewThumbsReady => _preview?.ThumbsReady == true;

    /// <summary>自检用：预览窗口的屏幕矩形（物理像素）。</summary>
    internal Rect? PreviewWindowRectPx()
    {
        if (_preview == null || !_preview.IsOpen || _preview.Hwnd == IntPtr.Zero) return null;
        if (!Native.GetWindowRect(_preview.Hwnd, out var r)) return null;
        return new Rect(r.Left, r.Top, r.Width, r.Height);
    }

    /// <summary>
    /// 顶栏让到底部时用来避让：Dock **底座**（那条圆角条，不含两侧透明留白）在屏幕上的矩形，DIP。
    /// Dock 不在屏幕上（未加载 / 已让位给原生任务栏 / 滑出屏幕）时返回 null —— 顶栏就可以贴屏幕底。
    /// 顶栏只要在垂直方向上让开这个矩形即可，水平方向重不重叠由调用方判断。
    /// </summary>
    internal Rect? DockBarRectDip()
    {
        if (!IsLoaded || _hwnd == IntPtr.Zero) return null;
        if (_parkedForTaskbar || _exiting) return null;
        var w = _barBaseRight - _barBaseLeft;
        if (w <= 0) return null;
        // 底座顶边用**窗口真实位置**算，不读 WPF 的 Top：
        // Dock 滑动动画是直接改 Top 的，但 AppBar / shell 也可能随时挪窗口，
        // 读真实矩形才能保证「顶栏让位」和用户眼睛看到的 Dock 一致。
        if (!Native.GetWindowRect(_hwnd, out var wr)) return null;
        var dpi = ScreenDpi;
        if (dpi <= 0) dpi = 1;
        var top = (wr.Bottom - (BarBottomMargin + BarHeight) * dpi) / dpi;
        var screenH = ScreenHeightDip;
        if (top >= screenH - 1) return null;          // 已经滑出屏幕（全屏让位中）：等于不在屏幕上
        return new Rect((wr.Left + _barBaseLeft * dpi) / dpi, top, w, BarHeight);
    }

    /// <summary>自检用：Dock 主窗口的屏幕矩形（物理像素）。</summary>
    internal Rect? DockWindowRectPx()
    {
        if (_hwnd == IntPtr.Zero) return null;
        if (!Native.GetWindowRect(_hwnd, out var r)) return null;
        return new Rect(r.Left, r.Top, r.Width, r.Height);
    }

    /// <summary>自检用：光标模拟能否直接落到预览卡片上（不依赖真实鼠标轨迹）。</summary>
    internal void TestHidePreview() => HidePreview();

    /// <summary>自检用：悬停/预览状态快照（排查"为什么没弹预览"时要能看到内部状态）。</summary>
    internal string HoverDiag()
    {
        var idx = _mouseX.HasValue ? HitIndex(_mouseX.Value) : -1;
        var entry = idx >= 0 ? _visuals[idx].Entry : null;
        Native.GetCursorPos(out var pt);
        var gpu = _gpu;
        return $"cursor={pt.X},{pt.Y} mouseX={(_mouseX?.ToString("0.0") ?? "null")} hover={(gpu?.State.Hover ?? 0):0.00} hit={idx} " +
               $"entry={(entry?.Name ?? "null")} windows={(entry?.Windows.Count ?? 0)} " +
               $"candidate={(entry != null && IsPreviewCandidate(entry))} " +
               $"want={(_previewWantEntry?.Name ?? "null")} since={(_previewWantSince <= 0 ? 0 : _clock.Elapsed.TotalSeconds - _previewWantSince):0.00} " +
               $"gpuLayer={(_gpu != null ? "on" : "off")} busy={(_busyRestoring || _busyMinAnim || _animLayerBusy)} " +
               $"previewWin={((_preview?.IsOpen ?? false) ? "open" : "closed")}";
    }

    // ---------------- 最小化 / 还原 / 最大化动画 ----------------
    //
    // 三条路径统一遵守同一个顺序，这是"只有一次动画、落点不跳、过程不黑屏"的关键：
    //   1. 抓"画面 + 它对应的屏幕可见矩形"成对数据（矩形用 DWMWA_EXTENDED_FRAME_BOUNDS）；
    //   2. 替身层先把这一帧画到屏幕上并等 DWM 合成完成（PresentStatic + DwmFlush）；
    //   3. 确认替身已经盖住真窗口，这时才让真窗口消失/切换状态（系统过渡动画事先关掉）；
    //   4. 动画到终态后先让真窗口就位并等一帧合成，再交叉淡出替身（不露桌面、不黑屏）。

    private const double MinDurationMs = 430;       // 略短于 macOS 的 0.5s：4K 上拖到 0.5s 反而显钝
    private const double RestoreDurationMs = 420;
    private const double FallbackRestoreMs = 240;   // 没有画面快照时的占位动画：只要"快"，不要"演"
    private const double CrossFadeMs = 170;    // 替身淡出时长：给真窗口重排内容留时间
    private const double MinDedupeMs = 900;    // 同一窗口这段时间内只播一次最小化动画

    private bool _busyMinAnim;
    private IntPtr _lastMinHwnd;
    private double _lastMinAt = -1e9;
    private readonly HashSet<IntPtr> _selfMinimizing = new();
    private (IntPtr Hwnd, int DownX, int DownY, Task<(BitmapSource Shot, Rect RectPx)?>? Prep, long At)? _pendingMinClick;

    // 认领式最小化：点标题栏右侧但没被认成"最小化按钮"时，先抓图 + 临时关掉该窗口的系统过渡；
    // 若随后 ClaimWindowMs 内这个窗口真的最小化了（EVENT_SYSTEM_MINIMIZESTART），就说明这一下
    // 点的就是最小化——用点击瞬间抓的图播 genie。不再依赖"右起第 3 格"的几何猜测，
    // Electron/Qt/自绘 WPF 这类拿不到 HTMINBUTTON 的窗口也能覆盖。
    // 没最小化就立刻 DropPendingClaim 把过渡还回去，窗口完全不受影响。
    private (IntPtr Hwnd, Task<(BitmapSource Shot, Rect RectPx)?>? Prep, double At)? _pendingClaim;
    private object? _claimToken;
    /// <summary>认领时的按下点（屏幕像素）：指针一移开就说明是拖动，必须立刻撤掉预盖的替身。</summary>
    private (int X, int Y)? _claimPressPt;
    // 认领窗口：6683305 的怂版哲学——真正的 0x16 是点击后几毫秒就到，等太久了没好处。
    // 但最小化是在鼠标【抬起】时才生效的，而原来的 150ms 是从【按下】开始数的：按住超过 150ms
    // （很多人点鼠标就是这个时长）认领就先过期，替身被撤、系统过渡被还回去，随后真正的 0x16
    // 到来时已经没人认领，退成系统动画（有时 genie 有时没有）。
    // 现在拆成两段：按下后最多撑 ClaimHoldMaxMs；一旦抬起，改成从抬起时刻起再等 ClaimUpWaitMs。
    // 认领期间没有替身盖上（预盖条件苛刻：3 秒内的前台抓图 + 矩形对得上），屏幕上不会多出任何东西。
    private const double ClaimHoldMaxMs = 400;
    // 抬起之后等 0x16 的时间：事件一般在抬起后几十毫秒内到；取 90ms 而不是 150ms，
    // 是因为没有镜像、靠旧画面预盖的兜底路径上，点最大化/关闭按钮时那张旧画面要等这段时间才撤——越短越好。
    private const double ClaimUpWaitMs = 90;
    // 预盖的替身：抓图完成后就把截图盖到窗口上（和窗口画面一样，看不出区别），
    // 0x16 到来时窗口在它下面消失，用户看不到"先闪一下"。
    private (IntPtr Hwnd, Rect FromRel, Rect IconRel)? _claimLayerShown;
    /// <summary>镜像窗口（认领最小化时贴在目标窗口正下方，窗口消失那一帧由 DWM 自动露出）。</summary>
    private DwmMirrorWindow? _mirror;
    /// <summary>当前已经布好镜像的窗口（0 = 没有）。</summary>
    private IntPtr _claimThumbHwnd;
    private Rect _claimRectPx;   // 认领时窗口的屏幕矩形（up 时用它判断窗口有没有被拖动）
    private bool _claimFreshArmed;   // 本次认领已经用"新抓图"预盖过了（预盖用的旧图不能再盖回去）
    // 台前调度跟踪的窗口：只关系统过渡 + 贴镜像，不走 Dock 的抓图/预盖；0x16 后镜像交给台前调度代理接班。
    private bool _claimStage;

    // 启动/退出序列：任务栏截图替身 + Dock 滑动
    private TaskbarGhostWindow? _taskbarGhost;
    private BitmapSource? _taskbarShot;      // 启动时缓存的截图（退出时复用，任务栏已隐藏无法再截）
    private Rect _taskbarRectPx;
    private bool _sliding;                   // 滑动中：LayoutVisuals 不要重置 Top
    private bool _parkedForTaskbar;          // 已让位给原生任务栏：Dock 滑出屏幕、进程保留（菜单栏还在）
    private bool _exiting;
    private const double SlideMs = 380;

    private void InstallMinimizeHook()
    {
        _winEventProc = OnWinEvent;
        _winEventHook = Native.SetWinEventHook(Native.EVENT_SYSTEM_MINIMIZESTART, Native.EVENT_SYSTEM_MINIMIZEEND,
            IntPtr.Zero, _winEventProc, 0, 0, Native.WINEVENT_OUTOFCONTEXT);
        RunLog.AppendFly($"hook installed={_winEventHook}");

        // 第二个钩子：只管"应用请求用户注意"，用来让图标跳一下（macOS 的 attention bounce）
        _alertProc = OnAlertEvent;
        _alertHook = Native.SetWinEventHook(Native.EVENT_SYSTEM_ALERT, Native.EVENT_SYSTEM_ALERT,
            IntPtr.Zero, _alertProc, 0, 0, Native.WINEVENT_OUTOFCONTEXT);
        RunLog.AppendFly($"alert hook installed={_alertHook}");

        // 第三条路（真正能收到微信/QQ 来消息的那条）：shell hook 的 HSHELL_FLASH。
        // EVENT_SYSTEM_ALERT 实测在本机一次都没触发（fly.log 里 0 条），而"任务栏按钮闪"走的是 shell 通知。
        // 任务栏被我们藏起来了，所以这个信号以前没人接 —— 现在由它驱动 Dock 图标弹跳 + 顶栏图标闪动。
        TrayIcons.StartFlashWatch();
        TrayIcons.Flashed += hwnd => Dispatcher.BeginInvoke(new Action(() => OnFlashAttention(hwnd)));
    }

    /// <summary>窗口请求用户注意（来消息闪任务栏）→ 对应 Dock 图标跳几下；AttentionGapMs 内同一窗口只起跳一次。</summary>
    private void OnFlashAttention(IntPtr hwnd)
    {
        try
        {
            var entry = _entries.FirstOrDefault(e => e.Windows.Any(w => w.Hwnd == hwnd));
            if (entry == null) return;
            var now = _clock.Elapsed.TotalMilliseconds;
            if (_lastAlertAt.TryGetValue(hwnd, out var last) && now - last < AttentionGapMs) return;
            _lastAlertAt[hwnd] = now;
            RunLog.AppendFly($"bounce: flash hwnd={hwnd} entry={entry.Name} hops={AttentionHopPerRound}x{AttentionRounds} dur={AttentionBounceMs:0}ms");
            BounceEntry(entry, AttentionHopPerRound, AttentionRounds, AttentionRoundGapMs);
            BumpAppBadge(entry);
        }
        catch { /* 弹跳失败不影响其它逻辑 */ }
    }

    private void OnWinEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        RunLog.AppendFly($"winEvent evt=0x{evt:X} hwnd={hwnd} idObject={idObject}");
        if (idObject != 0 || evt != Native.EVENT_SYSTEM_MINIMIZESTART) return;
        Dispatcher.BeginInvoke(() =>
        {
            // 台前调度开着时最小化 = 滑进缩略图列（不再播 genie）；
            // 它接管的同时会把该窗口的系统过渡关掉——认领如果正压在这扇窗口上必须撤掉，
            // 否则镜面替身会一直停在原地（用户 12-05 反馈的"图标消失/割裂"之一）。
            // 台前调度轻量认领（自绘标题栏）：镜像不能立刻撤，否则在代理上屏前的这 ~100ms 里
            // 窗口已经消失、桌面会闪一下；改为把镜像交给台前调度，代理画上第一帧后再撤。
            var stageClaim = _pendingClaim != null && _pendingClaim.Value.Hwnd == hwnd && _claimStage;
            if (_stage is { Enabled: true } && _stage.OnMinimize(hwnd, stageClaim ? OnStageMinimizeCovered : null))
            {
                if (_pendingClaim != null && _pendingClaim.Value.Hwnd == hwnd)
                {
                    if (_claimStage)
                    {
                        _pendingClaim = null;
                        _claimPressPt = null;
                        _claimToken = null;
                        _claimStage = false;
                        _transitionsDisabledAt.Remove(hwnd);   // 过渡开关交给台前调度管
                        if (_claimThumbHwnd == hwnd)
                        {
                            RunSafely(() => _mirror?.BringToTop());
                            RunLog.AppendFly($"minhook: stage claim hit hwnd={hwnd} (mirror handed to stage)");
                        }
                    }
                    else DropPendingClaim();
                }
                return;
            }
            AnimateMinimize(hwnd);
        });
    }

    /// <summary>开始一段最小化动画前的占位/去重。返回 false 表示这段动画不该播。</summary>
    private bool BeginMinAnim(IntPtr hwnd)
    {
        var now = _clock.Elapsed.TotalMilliseconds;
        if (_busyMinAnim || _animLayerBusy || _busyRestoring) return false;
        // EVENT_SYSTEM_MINIMIZESTART 对同一个窗口会来两次（最小化开始一次、动画收尾又一次），
        // 不去重就是把同一段动画播两遍——用户说的"出现两次动画"。
        if (hwnd == _lastMinHwnd && now - _lastMinAt < MinDedupeMs) return false;

        _busyMinAnim = true;
        _animLayerBusy = true;
        _lastMinHwnd = hwnd;
        _lastMinAt = now;
        return true;
    }

    private void EndMinAnim(IntPtr hwnd)
    {
        _busyMinAnim = false;
        _animLayerBusy = false;
        _selfMinimizing.Remove(hwnd);
        EnableTransitions(hwnd);      // 替身演完了，系统过渡要还给这个窗口（最大化还要用系统动画）
        ReleaseGroupSilent();         // 整组收起时静默最小化的其它窗口：一起清标记、还过渡
        RefreshRunning();
    }

    /// <summary>临时关掉该窗口的系统过渡：否则系统最小化动画和替身动画会各播一次。
    /// 只按需开关，不能常驻——常驻连最大化/还原的系统动画一起关掉了。</summary>
    private void DisableTransitions(IntPtr hwnd)
    {
        var one = 1;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_TRANSITIONS_FORCEDISABLED, ref one, sizeof(int));
        _transitionsDisabledAt[hwnd] = _clock.Elapsed.TotalMilliseconds;
    }

    private void EnableTransitions(IntPtr hwnd)
    {
        _transitionsDisabledAt.Remove(hwnd);
        var zero = 0;
        Native.DwmSetWindowAttribute(hwnd, Native.DWMWA_TRANSITIONS_FORCEDISABLED, ref zero, sizeof(int));
    }

    /// <summary>
    /// 安全网：某段动画异常中断会让那个窗口的过渡一直停在"关闭"状态，
    /// 表现为它以后最大化/还原都没有系统动画（看起来像"闪一下直接变"）。
    /// 超过 5 秒还没恢复的一律强制打开，避免 Dock 影响到别的软件。
    /// </summary>
    private void RecoverLeakedTransitions()
    {
        if (_transitionsDisabledAt.Count == 0) return;
        var now = _clock.Elapsed.TotalMilliseconds;
        foreach (var kv in _transitionsDisabledAt.ToList())
        {
            if (now - kv.Value < 5000) continue;
            EnableTransitions(kv.Key);
            RunLog.AppendFly($"safety: re-enabled transitions hwnd={kv.Key} (leaked by interrupted anim)");
        }
    }

    /// <summary>
    /// 事后最小化（Win+D、程序自己最小化、窗口不响应 WM_NCHITTEST 拿不到按钮区）。
    /// 这些情况我们没拦住点击，系统的过渡动画已经在播；再补一段替身就会变成
    /// "界面先缩小一下、然后又飞一次"，而且起点只能拿过期缓存、落点也不对。
    /// 所以这里什么都不补，让系统那一次动画播完，只记一条日志。
    /// </summary>
    private void AnimateMinimize(IntPtr hwnd)
    {
        if (_selfMinimizing.Contains(hwnd)) return;   // 自己拦下的，替身正在播

        // 认领：刚才点过这个窗口的标题栏、已经抓图并关了系统过渡。
        // 0x16 就是"这次点击确实触发了最小化"的证明——不用管按钮长什么样。
        var claim = _pendingClaim;
        if (claim != null && claim.Value.Hwnd == hwnd &&
            _clock.Elapsed.TotalMilliseconds - claim.Value.At <= ClaimHoldMaxMs + ClaimUpWaitMs + 100)
        {
            _pendingClaim = null;
            _claimToken = null;
            _claimPressPt = null;
            _claimStage = false;
            PlayClaimedMinimize(hwnd, claim.Value.Prep);
            return;
        }

        // 系统路径（Win+D/程序自己最小化/拦不到的自绘按钮）：替身不播（系统动画在播，不能盖两层）。
        //
        // 以前这里会在事件之后 Task.Run 抢拍一张"画面+矩形"存快照——但 WinEvent 是事后通知，
        // 多数时候窗口已经被搬到 -32000，抓到的就是停靠矩形（254x45）+ 全黑图；
        // 那份坏快照被 StoreSnapshotIfAbsent 存下、FromAnim=true 又阻止前台刷新覆盖，
        // 于是这个窗口以后每次还原都飞向 -31989,-32000 —— 这才是"返回位置不对"的根。
        //
        // 现在：只有窗口确实还可见（少数情况事件抢在系统最小化之前）才补拍，其余一律不存，
        // 还原侧用"最后可见矩形 + 图标"的 fallback 动画兜底。
        var iconic = Native.IsIconic(hwnd);
        // 12-11d：带上类名。以前只记 hwnd，事后分不清最小化的是应用窗口还是 UAC/consent
        // 那种系统提示窗 —— 装包提权失败时恰好就是 consent 的窗口在这一行出现。
        var mcls = new System.Text.StringBuilder(256);
        Native.GetClassName(hwnd, mcls, 256);
        RunLog.AppendFly($"fly: skip event-path minimize hwnd={hwnd} cls={mcls} iconic={iconic} (system animation only)");
        if (iconic)
        {
            // 这条路径以前什么都不存，之后点图标还原就"没有画面"，只能播占位块（= 闪一下）。
            // 首选：用 DWM 现取一张（系统保留的最后一帧，最小化后也拿得到），配上正确的落点存成快照。
            var dwmRect = RunningApps.GetLastVisibleRect(hwnd, TimeSpan.FromMinutes(30)) ?? RestoreTargetPx(hwnd);
            if (dwmRect != null)
            {
                Task.Run(() =>
                {
                    try
                    {
                        var dwmShot = RunningApps.CaptureViaDwm(hwnd, 1280);
                        if (dwmShot == null) return;
                        // 窗口已经最小化，DWM 给的可能是"图标放在纯色底上"或比例不对的图：不合格就不存，
                        // 否则它会一直占着快照位（30 分钟），之后每次点图标还原都是"应用图标在放大"。
                        if (!RunningApps.IsPlausibleWindowShot(dwmShot, dwmRect.Value, out var whyBad))
                        {
                            RunLog.AppendFly($"fly: event-path DWM shot rejected hwnd={hwnd} ({whyBad})");
                            RunningApps.DumpShot("rejected-event-dwm", dwmShot);
                            return;
                        }
                        RunningApps.StoreSnapshotIfBetter(hwnd, dwmShot, dwmRect.Value);
                        RunningApps.DumpShot("event-dwm", dwmShot);
                        RunLog.AppendFly($"fly: event-path minimize stored DWM shot hwnd={hwnd}");
                    }
                    catch
                    {
                        // 存快照失败不影响最小化本身
                    }
                });
            }
            // 次选：3 秒内刚抓过的前台画面（矩形和最后一次可见矩形对得上才用，避免存错落点）。
            var fresh = RunningApps.GetFreshForeground(hwnd, TimeSpan.FromSeconds(3));
            var lastVis = RunningApps.GetLastVisibleRect(hwnd, TimeSpan.FromMinutes(30));
            if (fresh != null &&
                (lastVis == null ||
                 (Math.Abs(fresh.Value.RectPx.Left - lastVis.Value.Left) <= 6 &&
                  Math.Abs(fresh.Value.RectPx.Top - lastVis.Value.Top) <= 6 &&
                  Math.Abs(fresh.Value.RectPx.Width - lastVis.Value.Width) <= 6 &&
                  Math.Abs(fresh.Value.RectPx.Height - lastVis.Value.Height) <= 6)))
            {
                RunningApps.StoreSnapshotIfAbsent(hwnd, fresh.Value.Shot, fresh.Value.RectPx);
                RunLog.AppendFly($"fly: event-path minimize stores recent foreground shot hwnd={hwnd}");
            }
            return;
        }

        Task.Run(() =>
        {
            try
            {
                var state = RunningApps.CaptureWindow(hwnd);
                if (state == null)
                {
                    RunLog.AppendFly($"fly: event-path capture failed hwnd={hwnd} (no usable shot)");
                    return;
                }
                RunningApps.StoreSnapshotIfBetter(hwnd, state.Value.Shot, state.Value.RectPx);
                RunLog.AppendFly($"fly: event-path snapshot stored hwnd={hwnd} {RunLog.F(state.Value.RectPx.Width)}x{RunLog.F(state.Value.RectPx.Height)}");
            }
            catch
            {
                // 抢拍失败不影响系统动画
            }
        });
    }

    /// <summary>两个矩形是否几乎重合（预盖素材必须和当前窗口位置对得上，否则会盖歪）。</summary>
    private static bool RectClose(Rect a, Rect b, double tol) =>
        Math.Abs(a.Left - b.Left) <= tol && Math.Abs(a.Top - b.Top) <= tol &&
        Math.Abs(a.Width - b.Width) <= tol && Math.Abs(a.Height - b.Height) <= tol;

    /// <summary>
    /// 认领一个"可能是最小化"的点击：抓图 + 临时关掉该窗口的系统过渡。
    /// 之后 0x16 真的来了，说明点中的就是最小化——用这张图播 genie；
    /// 超时没来就 DropPendingClaim 把过渡还回去，窗口完全不受影响。
    /// 判据只有"点击在标题条右侧按钮区 + 随后窗口真的最小化了"，不猜按钮长什么样。
    /// stageLight=true（台前调度跟踪的窗口）：不抓图/不预盖，只关过渡 + 贴镜像，
    /// 0x16 后由 OnStageMinimizeCovered 在台前调度代理上屏时撤镜像。
    /// </summary>
    private void TryClaimMinimize(IntPtr root, int x, int y, bool stageLight = false)
    {
        var rect = RunningApps.VisibleRectPx(root) ?? RunningApps.WindowRectPx(root);
        if (rect == null) return;
        var r = rect.Value;

        var dpi = Math.Max(96u, GetDpiForWindow(root)) / 96d;
        var capH = Math.Min(40 * dpi, Math.Max(24 * dpi, r.Height * 0.06));
        if (y < r.Top || y > r.Top + capH) return;           // 只在标题条高度内
        if (x < r.Right - 420 * dpi) return;                 // 只在右侧按钮区

        // 只认 Dock 认识的窗口，避免影响普通软件自己的标题栏行为
        var entry = _entries.FirstOrDefault(e => e.Windows.Any(w => w.Hwnd == root));
        if (entry == null) return;

        DropPendingClaim();                                  // 上一个还没兑现的认领先收尾
        if (_animLayerBusy || _busyMinAnim || _busyRestoring) return;

        var screenShot = Native.GetForegroundWindow() == root;
        var prep = stageLight ? null : Task.Run(() => RunningApps.CaptureWindow(root, screenShot));
        var token = _claimToken = new object();
        _pendingClaim = (root, prep, _clock.Elapsed.TotalMilliseconds);
        _claimStage = stageLight;
        _claimRectPx = r;
        _claimPressPt = (x, y);
        // 真最小化时系统别播动画，替身自己播；没最小化就马上还回去。
        // （上一版曾改成"替身盖上之后才关"，结果替身来不及盖的那一类最小化全部退成系统动画，
        //  日志里吸入动画少了三成，已恢复：genie 优先，慢的那一类靠下面的快速兜底把空窗压到最短。）
        DisableTransitions(root);
        RunLog.AppendFly(stageLight
            ? $"minhook: stage claim candidate hwnd={root} at={x},{y} (caption-right, waiting 0x16)"
            : $"minhook: claim candidate hwnd={root} at={x},{y} (caption-right, waiting 0x16)");

        // 镜像窗口紧贴在目标"下面"：窗口还在时被它完整挡住（看不见、也点不到，不影响 hover/按下），
        // 窗口被系统收走的那一帧由 DWM 自动露出 —— 不靠任何事件回调，所以没有空窗。
        _claimThumbHwnd = IntPtr.Zero;
        if (_mirror != null)
        {
            try
            {
                if (_mirror.Arm(root))
                {
                    _claimThumbHwnd = root;
                    RunLog.AppendFly($"minhook: claim mirror armed hwnd={root}");
                    _ = MirrorWatchdogAsync(token, root);
                }
                else RunLog.AppendFly($"minhook: claim mirror arm failed hwnd={root}");
            }
            catch (Exception ex) { RunLog.AppendFly("minhook: claim mirror err " + ex.Message); }
        }

        _claimFreshArmed = false;
        if (!stageLight && prep != null)
        {
            // 6683305 的预盖条件（刻意苛刻）：只用"3 秒内刚抓过的前台画面"，且矩形和当前窗口对得上
            // （±4px）。拿不到合格素材就宁可不预盖——屏幕上不会多出任何东西，鼠标也不被挡，
            // 点到的一直是真窗口。有合格素材才先盖上：0x16 到来时窗口在替身下面消失，看不到"先闪一下"。
            var recent = RunningApps.GetFreshForeground(root, TimeSpan.FromSeconds(3));
            if (recent != null &&
                Math.Abs(recent.Value.RectPx.Left - r.Left) <= 4 && Math.Abs(recent.Value.RectPx.Top - r.Top) <= 4 &&
                Math.Abs(recent.Value.RectPx.Width - r.Width) <= 4 && Math.Abs(recent.Value.RectPx.Height - r.Height) <= 4)
            {
                WarmClaimTexture(root, Task.FromResult<(BitmapSource Shot, Rect RectPx)?>(recent), token, stale: true);
            }

            // 新抓图到位后替换成最新画面（stale 逻辑防止旧图晚到盖回去）
            WarmClaimTexture(root, prep, token);
        }
        // 按下后 ClaimHoldMaxMs 内一直没等到 0x16 / 没抬起 = 不是最小化（长按、慢拖）：撤替身、还回系统过渡。
        // 抬起之后的 ClaimUpWaitMs 由 ArmClaimUpExpiry 另起一个计时（见 OnLlButtonUp）。
        // 不轮询、不开洞、不记 notmin——拿不准就让给系统，系统动画朴素但永不闪、永不吞点击。
        _ = Task.Delay((int)ClaimHoldMaxMs).ContinueWith(_ =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (!ReferenceEquals(_claimToken, token)) return;   // 已被新的认领覆盖
                DropPendingClaim();
            });
        });
    }

    /// <summary>
    /// 鼠标抬起了（最小化按钮就在这一刻触发）：认领改成"从抬起起再等 ClaimUpWaitMs"。
    /// 等到了还没 0x16 才算猜错。同一个 token，0x16 先到时 _claimToken 已被清空，这里自然什么都不做。
    /// </summary>
    private void ArmClaimUpExpiry()
    {
        var token = _claimToken;
        if (token == null) return;
        // 台前调度轻量认领：镜像要撑到 0x16 后由台前调度代理接班，给事件多留一点余量；
        // 最大化/关闭/拖动由 8ms 看门狗和拖动取消先撤，不会傻等这段。
        var waitMs = _claimStage ? 250 : ClaimUpWaitMs;
        _ = Task.Delay((int)waitMs).ContinueWith(_ =>
        {
            try
            {
                Dispatcher.BeginInvoke(() =>
                {
                    if (!ReferenceEquals(_claimToken, token)) return;
                    DropPendingClaim();
                });
            }
            catch { /* 正在退出 */ }
        });
    }

    /// <summary>认领没兑现（这次点击不是最小化）：撤掉预盖的替身，把系统过渡还回去。</summary>
    private void DropPendingClaim()
    {
        var c = _pendingClaim;
        if (c == null) return;
        _pendingClaim = null;
        _claimPressPt = null;
        _claimStage = false;

        var shown = _claimLayerShown;
        if (shown != null && shown.Value.Hwnd == c.Value.Hwnd)
        {
            _claimLayerShown = null;
            RunSafely(() => _dcompFly?.Hide());
            RunLog.AppendFly($"minhook: claim layer withdrawn hwnd={c.Value.Hwnd}");
        }

        // 镜像可能已经在屏上（按下就预盖了）：注销 + 藏窗口
        if (_claimThumbHwnd == c.Value.Hwnd)
        {
            DropClaimThumbnail(c.Value.Hwnd);
            RunLog.AppendFly($"minhook: claim thumb detach hwnd={c.Value.Hwnd}");
        }

        EnableTransitions(c.Value.Hwnd);
        RunLog.AppendFly($"minhook: claim expired hwnd={c.Value.Hwnd} (no 0x16)");
    }

    /// <summary>
    /// 台前调度代理已经画上第一帧（或明确不播动画）：这时候才撤掉认领镜像——
    /// 镜像和代理第一帧都在窗口原位且内容相同，切换时肉眼看不出变化。
    /// 同时把还没清的轻量认领清掉，避免过期定时器半路把系统过渡又打开。
    /// </summary>
    private void OnStageMinimizeCovered(IntPtr hwnd)
    {
        var touched = false;
        if (_claimThumbHwnd == hwnd)
        {
            _claimThumbHwnd = IntPtr.Zero;
            RunSafely(() => _mirror?.Disarm());
            touched = true;
        }
        if (_pendingClaim != null && _pendingClaim.Value.Hwnd == hwnd && _claimStage)
        {
            _pendingClaim = null;
            _claimPressPt = null;
            _claimToken = null;
            _claimStage = false;
            _transitionsDisabledAt.Remove(hwnd);   // 过渡开关交给台前调度管
            touched = true;
        }
        if (touched) RunLog.AppendFly($"minhook: stage mirror handed off hwnd={hwnd}");
    }

    /// <summary>撤掉某个窗口的缩略图镜像（已显示的要连窗口一起藏起来，否则静态图会停在屏幕上）。</summary>
    private void DropClaimThumbnail(IntPtr hwnd)
    {
        if (_claimThumbHwnd != hwnd) return;
        _claimThumbHwnd = IntPtr.Zero;
        RunSafely(() => _mirror?.Disarm());
    }

    /// <summary>
    /// 认领窗口期内盯着源窗口：关闭 / 隐藏 / 位置大小变了（最大化、还原、被拖走）就立刻撤镜像，
    /// 否则这些操作会先把镜像露出来当残影。真正的最小化（IsIconic）不算"变了"。
    /// </summary>
    private async Task MirrorWatchdogAsync(object token, IntPtr hwnd)
    {
        for (var i = 0; i < 20; i++)
        {
            await Task.Delay(8);
            if (!ReferenceEquals(_claimToken, token)) return;      // 已兑现（0x16）或已撤销
            if (_mirror?.SourceChangedNotMinimized() == true)
            {
                RunLog.AppendFly($"minhook: claim mirror dropped (closed/moved/hidden) hwnd={hwnd}");
                DropPendingClaim();
                return;
            }
        }
    }

    /// <summary>
    /// 抓图完成后：先把纹理传进替身层，再把替身"预盖"到窗口上（画面和窗口一模一样，看不出区别）。
    /// 这样 0x16 到来时窗口外壳已经消失也无所谓——替身早就盖住了，看不到中间那一下闪。
    /// </summary>
    private void WarmClaimTexture(IntPtr hwnd, Task<(BitmapSource Shot, Rect RectPx)?> prep, object token,
        bool stale = false)
    {
        _ = prep.ContinueWith(t =>
        {
            if (t.Status != TaskStatus.RanToCompletion || t.Result == null) return;
            // 缩略图模式：内容源只保留 DWM 镜像，抓图结果留给 genie/还原用，
            // 不再拿它去预盖（两个内容源叠在一起会互相盖，反而闪）
            if (_claimThumbHwnd == hwnd) return;
            var (shot, rectPx) = t.Result.Value;

            // Electron / Chromium 的第一次抓图常是全黑帧：盖上去就是一块黑板（也是"闪一下"）。
            // 新抓图是黑的就不盖，保留已经盖好的旧画面；没有旧画面的话，0x16 到时 PlayClaimedMinimize 会再凑别的画面补 genie。
            if (!stale)
            {
                var luma = RunningApps.SampleLuma(shot);
                if (luma >= 0 && luma < 8)
                {
                    RunLog.AppendFly($"minhook: claim fresh shot too dark (luma={luma:0.0}), not armed hwnd={hwnd}");
                    return;
                }
            }

            // 纹理上传最贵，先在后台线程做（SetTexture 内部有锁）；0x16 时 PrepareFly 遇到同一张图会跳过
            // 预盖用的旧图：新抓图已经到位就不再上传，免得旧图的上传晚到、盖掉新图
            if (stale && _claimFreshArmed) return;
            try { _dcompFly?.SetTexture(shot); }
            catch (Exception ex) { RunLog.AppendFly("minhook: claim warm failed " + ex.Message); }

            Dispatcher.BeginInvoke(() =>
            {
                if (!ReferenceEquals(_claimToken, token)) return;
                var c = _pendingClaim;
                if (c == null || c.Value.Hwnd != hwnd) return;
                if (_animLayerBusy || _busyMinAnim || _busyRestoring) return;
                if (stale && _claimFreshArmed) return;     // 新抓图已经盖上了，旧图别再盖回去
                if (!stale) _claimFreshArmed = true;

                var entry = _entries.FirstOrDefault(e => e.Windows.Any(w => w.Hwnd == hwnd));
                var iconPx = entry != null ? IconScreenRectPx(entry) : null;
                if (entry == null || iconPx == null) return;

                if (!PrepareFly(shot, rectPx, iconPx.Value, 1f, out var fromRel, out var iconRel, out var layer)) return;
                layer!.PresentStatic(fromRel);
                _claimLayerShown = (hwnd, fromRel, iconRel);
                RunLog.AppendFly($"minhook: claim layer armed hwnd={hwnd}{(stale ? " (recent-foreground, fresh shot pending)" : "")}");
            });
        }, TaskScheduler.Default);
    }

    /// <summary>
    /// 认领成立（0x16 已到：这次点击确实是最小化；系统过渡在认领时就关了，窗口已经瞬间消失）。
    ///  · 替身已经预盖在窗口上 → 直接播 genie（不等抓图，替身此刻是静止的）；
    ///  · 没预盖上 → 以最快的方式凑一张"像这个窗口"的画面补 genie：
    ///    刚抓好的图 > 同位置的动画快照/预存缩略图 > 再等抓图最多 150ms > DWM 现取（过校验才用）。
    ///    窗口已经没了，任何真画面都好过"凭空消失"。
    /// </summary>
    private async void PlayClaimedMinimize(IntPtr hwnd, Task<(BitmapSource Shot, Rect RectPx)?>? prep)
    {
        var shown = _claimLayerShown;
        var armed = shown != null && shown.Value.Hwnd == hwnd && _dcompFly != null;
        var thumbArmed = !armed && _claimThumbHwnd == hwnd && _mirror is { IsArmed: true };

        // 0x16 = 窗口已经被系统收走：镜像此刻正露在目标位置上（按下时就贴在窗口下方），
        // 这里把它抬到最上层，保证不被别的窗口盖住 —— 直到 PresentStatic 用同一画面接班。
        if (thumbArmed)
        {
            RunSafely(() => _mirror?.BringToTop());
            RunLog.AppendFly($"minhook: claimed mirror shown hwnd={hwnd}");
        }

        if (!BeginMinAnim(hwnd))
        {
            // 点击已经放行、窗口已经被最小化且过渡已关：补不了动画。预盖的替身必须撤掉，别让静态图停在屏幕上。
            if (armed)
            {
                _claimLayerShown = null;
                RunSafely(() => _dcompFly?.Hide());
            }
            DropClaimThumbnail(hwnd);
            EnableTransitions(hwnd);
            Native.MinimizeWindow(hwnd);
            RunLog.AppendFly($"minhook: anim busy -> minimize without animation hwnd={hwnd}");
            return;
        }

        try
        {
            if (armed)
            {
                _claimLayerShown = null;
                _claimThumbHwnd = IntPtr.Zero;   // 走抓图预盖这一路时镜像用不上，撤掉别留残影
                RunSafely(() => _mirror?.Disarm());
                // 新抓图已经好了就存给还原用；没好就后台好了再存，替身不用干等
                (BitmapSource Shot, Rect RectPx)? fresh = null;
                if (prep != null && prep.IsCompletedSuccessfully) fresh = prep.Result;
                else KeepClaimShotForRestore(hwnd, prep);
                if (fresh != null && ShotTooDark(fresh.Value.Shot, hwnd, "claimed-prewarmed")) fresh = null;
                if (fresh != null) RunningApps.StoreSnapshot(hwnd, fresh.Value.Shot, fresh.Value.RectPx);

                _selfMinimizing.Add(hwnd);
                var preLayer = _dcompFly!;
                RunLog.AppendFly($"minhook: claimed play prewarmed hwnd={hwnd}");
                preLayer.PlayAnimation(shown!.Value.FromRel, shown.Value.IconRel, MinDurationMs, 1f, 0f, genie: true, () =>
                {
                    RunSafely(preLayer.Hide);
                    EndMinAnim(hwnd);
                }, Dispatcher);
                return;
            }

            // ---- 没预盖上：窗口已经没了，尽快凑一张画面 ----
            var last = RunningApps.GetLastVisibleRect(hwnd, TimeSpan.FromMinutes(30));
            (BitmapSource Shot, Rect RectPx)? state = null;

            bool Usable((BitmapSource Shot, Rect RectPx) c, string where) =>
                !ShotTooDark(c.Shot, hwnd, where);

            if (prep != null && prep.IsCompletedSuccessfully && prep.Result is { } done0 && Usable(done0, "claimed"))
                state = done0;

            if (state == null && last != null && RunningApps.IsUsableRect(last.Value))
            {
                var snap = RunningApps.GetSnapshotState(hwnd, TimeSpan.FromMinutes(30));
                if (snap != null && RunningApps.IsUsableRect(snap.Value.RectPx) && RectClose(snap.Value.RectPx, last.Value, 4))
                {
                    state = snap;
                }
                else
                {
                    var lastRect = last.Value;
                    var stored = RunningApps.GetStoredShots(hwnd, TimeSpan.FromMinutes(30))
                        .FirstOrDefault(sh => !RunningApps.IsUnusableShot(sh) &&
                                              RunningApps.IsPlausibleWindowShot(sh, lastRect, out _));
                    if (stored != null) state = (stored, lastRect);
                }
            }

            if (state == null && prep != null && !prep.IsCompleted)
            {
                var finished = await Task.WhenAny(prep, Task.Delay(150));
                if (ReferenceEquals(finished, prep) && prep.Status == TaskStatus.RanToCompletion &&
                    prep.Result is { } done1 && Usable(done1, "claimed-late"))
                    state = done1;
            }

            if (state == null && last != null && RunningApps.IsUsableRect(last.Value))
            {
                // 最后手段：DWM 现取最后一帧（工作线程，别卡 UI），过了"像这个窗口"的校验才用
                var lastRect = last.Value;
                var dwm = await Task.Run(() => RunningApps.CaptureViaDwm(hwnd, 1280));
                var dwmWhy = "";
                if (dwm != null && RunningApps.IsPlausibleWindowShot(dwm, lastRect, out dwmWhy) &&
                    !ShotTooDark(dwm, hwnd, "claimed-dwm"))
                    state = (dwm, lastRect);
                else if (dwm != null)
                    RunLog.AppendFly($"minhook: claimed dwm shot rejected hwnd={hwnd} ({dwmWhy})");
            }

            var entry = _entries.FirstOrDefault(e => e.Windows.Any(w => w.Hwnd == hwnd));
            var iconPx = entry != null ? IconScreenRectPx(entry) : null;
            if (entry == null || iconPx == null || state == null)
            {
                RunLog.AppendFly($"minhook: claimed no anim hwnd={hwnd} entry={entry != null} icon={iconPx != null} shot={state != null}");
                DropClaimThumbnail(hwnd);   // 窗口本来就没了，镜像立刻撤，别多停一拍像卡顿
                EnableTransitions(hwnd);
                EndMinAnim(hwnd);
                return;
            }

            var (shot, rectPx) = state.Value;
            RunningApps.StoreSnapshot(hwnd, shot, rectPx);
            _selfMinimizing.Add(hwnd);
            RunLog.AppendFly($"minhook: claimed play hwnd={hwnd} from={rectPx.Left:0},{rectPx.Top:0} " +
                             $"{rectPx.Width:0}x{rectPx.Height:0} to={iconPx.Value.Left:0},{iconPx.Value.Top:0} " +
                             $"{iconPx.Value.Width:0}x{iconPx.Value.Height:0}");
            // 真窗口此刻已经被系统最小化了（点击已放行），这里只补替身，不再动窗口
            PlayMinimizeFly(hwnd, shot, rectPx, iconPx.Value, null,
                thumbArmed ? () =>
                {
                    // DComp 内容已经和镜像一模一样地上了屏，现在撤镜像：看不出切换
                    _claimThumbHwnd = IntPtr.Zero;
                    _mirror?.Disarm();
                } : null);
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("minhook: claimed anim failed " + ex.Message);
            DropClaimThumbnail(hwnd);
            RunSafely(() => _dcompFly?.Hide());
            EnableTransitions(hwnd);
            EndMinAnim(hwnd);
        }
    }

    /// <summary>认领抓到的画面存成这个窗口的还原快照（后台等抓图完成；黑帧/不像窗口的不存）。</summary>
    private static void KeepClaimShotForRestore(IntPtr hwnd, Task<(BitmapSource Shot, Rect RectPx)?>? prep)
    {
        if (prep == null) return;
        _ = prep.ContinueWith(t =>
        {
            try
            {
                if (t.Status != TaskStatus.RanToCompletion || t.Result == null) return;
                var (shot, rect) = t.Result.Value;
                var luma = RunningApps.SampleLuma(shot);
                if (luma >= 0 && luma < 8) return;
                if (!RunningApps.IsPlausibleWindowShot(shot, rect, out _, checkIconLike: false)) return;
                RunningApps.StoreSnapshot(hwnd, shot, rect);
            }
            catch
            {
                // 存不存快照都不影响这次最小化
            }
        }, TaskScheduler.Default);
    }

    /// <summary>
    /// 核心播放：shot 从窗口矩形吸进 Dock 图标。
    /// realWindowAction 在"替身已经贴住屏幕、和真窗口一模一样"之后才执行（把真窗口最小化），
    /// 所以用户永远看不到真窗口消失的中间态。
    /// </summary>
    private void PlayMinimizeFly(IntPtr hwnd, BitmapSource shot, Rect fromPx, Rect iconPx,
        Action? realWindowAction, Action? afterStatic = null)
    {
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;

        if (PrepareFly(shot, fromPx, iconPx, 1f, out var fromRel, out var iconRel, out var layer))
        {
            layer!.PresentStatic(fromRel);    // 替身先盖住窗口原位置并等它真的上屏
            RunSafely(realWindowAction);      // 现在才让真窗口消失（系统过渡已关，不会有第二段动画）
            RunSafely(afterStatic);           // 缩略图模式：DComp 内容已上屏，这时撤镜像，画面看起来没变
            layer.PlayAnimation(fromRel, iconRel, MinDurationMs, 1f, 0f, genie: true, () =>
            {
                RunSafely(layer.Hide);
                EndMinAnim(hwnd);
            }, Dispatcher);
            return;
        }

        // 兜底：切片版（有台阶，但位置和透明度语义一致）
        RunSafely(realWindowAction);
        RunSafely(afterStatic);
        FlyLayer.Play(shot, fromPx, iconPx, dpi, MinDurationMs, 1.0, 0.0, () => EndMinAnim(hwnd));
    }

    // ---------------- 最大化动画 ----------------

    /// <summary>
    /// 安装 LL 鼠标钩子，拦截标题栏"最小化按钮"的点击（最大化/还原交回系统动画）。
    /// 拦下来的理由是：系统的最小化过渡和替身动画会各播一次（用户看到的"两次动画"），
    /// 而且在事后钩子里拿不到窗口当时的画面和位置，只能拿过期缓存。
    /// 拦不到的情况（Win+D、程序自己最小化、窗口没响应 WM_NCHITTEST）一律不补替身，
    /// 让系统那一次动画播完——宁可没有 genie，也不要两次动画叠位置错。
    /// </summary>
    /// <summary>
    /// WH_MOUSE_LL 是系统级钩子：系统里【每一个】鼠标事件（含每次移动）都要先交给安装它的线程处理完、
    /// 钩子返回后才会继续派发。装在 UI 线程上，意味着 UI 线程一忙（动画每一帧都在忙），
    /// 全系统的鼠标移动就要排队等它——悬停 Dock 时指针本身和波浪一起发涩。
    /// 所以钩子放到专用线程（自带 Dispatcher 消息循环）：
    ///   · 鼠标移动等海量事件在这个线程里直接放行，完全不碰 UI 线程；
    ///   · 只有真正的左键按下/抬起才同步问一次 UI 线程"要不要拦"（那部分逻辑要读 _entries / WPF 对象，必须在 UI 线程）。
    /// </summary>
    private void InstallMouseHook()
    {
        _llMouseProc = OnLowLevelMouse;
        var ready = new ManualResetEventSlim(false);   // 刻意不 Dispose：超时后线程仍可能 Set，Dispose 了会抛异常
        var thread = new Thread(() =>
        {
            var ok = false;
            try
            {
                _hookDispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
                _llMouseHook = Native.SetWindowsHookExW(Native.WH_MOUSE_LL, _llMouseProc,
                    Native.GetModuleHandleW(null), 0);
                ok = _llMouseHook != IntPtr.Zero;
                RunLog.AppendFly($"minhook installed={ok} thread=dedicated err={Marshal.GetLastWin32Error()}");
            }
            catch (Exception ex)
            {
                RunLog.AppendFly("minhook install failed: " + ex.Message);
            }
            finally
            {
                ready.Set();
            }

            // 消息循环：LL 钩子的回调是通过安装线程的消息队列派发的，没有它钩子根本不会被调用
            if (ok) System.Windows.Threading.Dispatcher.Run();
        })
        {
            IsBackground = true,
            Name = "MacDock.MouseHook"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait(2000);
    }

    /// <summary>
    /// 认领期间指针挪了位置：说明这次是拖动/选词之类，不是点最小化——
    /// 立即撤掉预盖的替身并还原系统过渡，别让一张静态快照压在真窗口上。
    /// 跑在钩子线程，跨线程投递到 UI 执行。
    /// </summary>
    private void CancelClaimIfDragged(Native.MSLLHOOKSTRUCT data)
    {
        if (_pendingClaim == null) return;
        var press = _claimPressPt;
        if (press == null) return;
        var dx = data.pt.X - press.Value.X;
        var dy = data.pt.Y - press.Value.Y;
        if (dx * dx + dy * dy <= 36) return;      // 6px 内算手抖，不算拖动

        var token = _claimToken;
        _claimPressPt = null;
        try
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (!ReferenceEquals(_claimToken, token)) return;
                DropPendingClaim();
                RunLog.AppendFly("minhook: claim cancelled by pointer move (drag, not minimize)");
            }), System.Windows.Threading.DispatcherPriority.Send);
        }
        catch
        {
            // 钩子线程上任何异常都不能往上抛
        }
    }

    private IntPtr OnLowLevelMouse(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode == 0 && _stageCardMenuOpen)
        {
            var press = (uint)wParam;
            // 缩略图右键菜单开着：菜单外的按下先用来收菜单。
            // 不能指望 WPF 弹窗自己"点外面就关"：菜单是在原生窗口的右键抬起消息里弹出来的，
            // 用户实测点空白处（别的程序、桌面、缩略图列的缝隙）菜单不消失。
            // 这一段放在忙碌判断之前：动画期间菜单也必须能收。
            if (press == Native.WM_LBUTTONDOWN || press == Native.WM_RBUTTONDOWN)
            {
                var at = Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(lParam);
                try
                {
                    var dismiss = Dispatcher.InvokeAsync<bool>(
                        () => DismissStageCardMenuIfOutside(at.pt.X, at.pt.Y),
                        System.Windows.Threading.DispatcherPriority.Send);
                    if (dismiss.Wait(TimeSpan.FromMilliseconds(HookUiTimeoutMs))
                        == System.Windows.Threading.DispatcherOperationStatus.Completed)
                    {
                        // 左键这一下只用来关菜单：吞掉，别让它落到下面的程序上误点。
                        // 右键放行：落在另一张卡上正好弹它自己的菜单。
                        if (dismiss.Result && press == Native.WM_LBUTTONDOWN) return new IntPtr(1);
                    }
                    else dismiss.Abort();     // UI 线程太忙：这次不收，也不吞点击
                }
                catch
                {
                    // 钩子线程上任何异常都不能往上抛
                }
            }
        }

        // 注意：这里跑在钩子线程上。忙碌（替身层被最小化/还原动画占用）时不拦：放行给系统走默认行为。
        // 拦下却播不了动画 → 点击被吃掉、窗口没反应。
        if (nCode == 0 && ((!_busyRestoring && !_animLayerBusy) || (uint)wParam == Native.WM_LBUTTONUP))
        {
            var msg = (uint)wParam;
            if (msg == Native.WM_MOUSEMOVE)
            {
                // 按下之后指针动了 = 用户在拖窗口/拖选，不是最小化：预盖的替身必须马上撤掉，
                // 否则它停在原位、真窗口在动，看起来就是"两个界面，然后其中一个突然消失"。
                CancelClaimIfDragged(Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(lParam));
                // 台前调度：指针位置喂给它（拖窗口靠近缩略图列 → 整列避让；松手移回来 → 滑回）
                try
                {
                    var mp = Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(lParam);
                    _stage?.OnPointer(mp.pt.X, mp.pt.Y);
                }
                catch { /* 钩子线程异常不能外抛 */ }
                return Native.CallNextHookEx(_llMouseHook, nCode, wParam, lParam);
            }
            if (msg == Native.WM_LBUTTONDOWN || msg == Native.WM_LBUTTONUP)
            {
                // lParam 只在回调期间有效：先把结构拷出来，再跨线程用
                var data = Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(lParam);
                // 自检模式留痕：能区分"钩子根本没收到这次点击"和"收到了但判定成不用拦"
                if (AllowInjectedForTest && msg == Native.WM_LBUTTONDOWN)
                    RunLog.AppendFly($"minhook: lldown at={data.pt.X},{data.pt.Y} " +
                                     $"injected={(data.flags & Native.LLMHF_INJECTED) != 0}");
                var swallow = false;
                try
                {
                    var op = Dispatcher.InvokeAsync<bool>(() => DecideSwallow(msg, data),
                        System.Windows.Threading.DispatcherPriority.Send);
                    if (op.Wait(TimeSpan.FromMilliseconds(HookUiTimeoutMs))
                        == System.Windows.Threading.DispatcherOperationStatus.Completed)
                        swallow = op.Result;
                    else
                        op.Abort();     // UI 线程太忙：放行这次点击（系统自带动画照常），别把全系统输入拖住
                }
                catch
                {
                    // 出任何问题都放行，绝不能因为钩子异常吃掉用户的点击
                }
                if (swallow) return new IntPtr(1);   // 吞掉：窗口收不到这次点击，最小化时机由动画接管
            }
        }
        return Native.CallNextHookEx(_llMouseHook, nCode, wParam, lParam);
    }

    /// <summary>UI 线程上执行：这次左键按下/抬起要不要拦（原来 OnLowLevelMouse 里的判断，逻辑不变）。</summary>
    private bool DecideSwallow(uint msg, Native.MSLLHOOKSTRUCT data)
    {
        if ((_busyRestoring || _animLayerBusy) && msg != Native.WM_LBUTTONUP) return false;
        var injected = (data.flags & Native.LLMHF_INJECTED) != 0;
        // 只拦真实鼠标；自检模式的合成事件（SendInput）显式放行
        if (injected && !AllowInjectedForTest) return false;
        if (msg == Native.WM_LBUTTONDOWN) return OnLlButtonDown(data.pt.X, data.pt.Y);
        if (msg == Native.WM_LBUTTONUP) return OnLlButtonUp(data.pt.X, data.pt.Y);
        return false;
    }

    /// <summary>自检模式放行 SendInput 合成点击（LLMHF_INJECTED），供 --test-minimize 走拦截路径。</summary>
    internal static bool AllowInjectedForTest;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private bool OnLlButtonDown(int x, int y)
    {
        _pendingMinClick = null;
        // 快速命中检查（钩子里必须极快返回）：从点下位置拿根窗口，向它发 WM_NCHITTEST
        var hwnd = Native.WindowFromPoint(new Native.POINT { X = x, Y = y });
        var root = hwnd == IntPtr.Zero ? IntPtr.Zero : Native.GetAncestor(hwnd, Native.GA_ROOT);
        _stage?.OnStagePointerDown(root);
        if (AllowInjectedForTest)
            RunLog.AppendFly($"minhook: lldown chain at={x},{y} hwnd={hwnd} root={root} self={_hwnd} " +
                             $"vis={(root != IntPtr.Zero && Native.IsWindowVisible(root))} " +
                             $"iconic={(root != IntPtr.Zero && Native.IsIconic(root))}");
        if (hwnd == IntPtr.Zero) return false;
        if (root == IntPtr.Zero || root == _hwnd) return false;
        // Dock 自己的窗口（名称气泡、窗口预览卡片…）不参与最小化拦截：
        // 预览卡片是独立窗口，右上角也会被判成"标题栏按钮区"，会把点卡片误吞掉。
        Native.GetWindowThreadProcessId(root, out var rootPid);
        if (rootPid == (uint)Environment.ProcessId)
        {
            RunLog.AppendFly($"minhook: skip own window hwnd={root} at={x},{y}");
            return false;
        }
        if (!Native.IsWindowVisible(root) || Native.IsIconic(root)) return false;

        // 超时/失败时 hit 保持 0，会被当成"不在按钮上"静默放行——这里记一笔，方便区分"没点到"和"窗口卡了"
        var ok = Native.SendMessageTimeoutW(root, Native.WM_NCHITTEST, IntPtr.Zero,
            Native.MakeLParam(x, y), Native.SMTO_ABORTIFHUNG, 120, out var hit);
        if (ok == IntPtr.Zero)
        {
            RunLog.AppendFly($"minhook: NCHITTEST timeout hwnd={root} at={x},{y}");
            return false;
        }

        var ht = (int)hit;
        if (AllowInjectedForTest)
            RunLog.AppendFly($"minhook: lldown probe root={root} ht={ht} at={x},{y}");
        var isMinButton = ht == Native.HTMINBUTTON;   // 最大化按钮(HTMAXBUTTON)不拦：交回系统动画
        if (!isMinButton && (ht == Native.HTCLIENT || ht == Native.HTCAPTION))
        {
            // 自绘标题栏没有可靠按钮边界。放行原始点击，等最小化事件确认后再播动画。
            if (CoversWholeMonitor(root, RunningApps.VisibleRectPx(root) ?? Rect.Empty)) return false;
        }
        else if (!isMinButton)
        {
            // HTMAXBUTTON（最大化/还原按钮）或其它非标题条命中：一律交回系统。
            // 注意：这里以前写成 `ht != HTMAXBUTTON` 才 return，结果 ht=9（最大化/还原）会漏到
            // 下面的拦截路径，点"最大化/还原"被当成最小化 —— LanChat 就是这样被误最小化的
            // （日志 `down on ... ht=9` 紧跟 `intercept minimize`）。
            return false;
        }

        if (!isMinButton)
        {
            // 标准按钮和几何都没认出来，但点击确实落在标题条右侧按钮区。
            // 不再猜"是不是最小化"：一律放行 + 认领，等 0x16 事件证明（见 TryClaimMinimize）。
            // 台前调度跟踪的窗口（微信这类自绘标题栏）：走轻量认领——只关系统过渡 + 贴镜像，
            // 不再抓全窗/预盖（拖动起手那一下卡顿就是它）；否则系统会先播一段自己的最小化动画
            // （窗口向下缩一下），台前调度代理再补滑进缩略图列，看起来就是"向下闪一下"。
            if (StageManagerOn && _stage is { Enabled: true } && _stage.Handles(root))
            {
                TryClaimMinimize(root, x, y, stageLight: true);
                return false;
            }
            TryClaimMinimize(root, x, y);
            return false;
        }

        // 只管 Dock 认识的窗口；不认识的不拦（避免影响没装 Dock 语义的普通使用）。
        // 注意：这里不要再用"图标矩形能否算出来"当前置条件——算不出来时会让点击整体放行，
        // 表现为"点了最小化没反应/变成系统自己最小化"。真正的兜底在动画侧（拿不到就不播、交回系统）。
        var entry = _entries.FirstOrDefault(e => e.Windows.Any(w => w.Hwnd == root));
        if (entry == null)
        {
            // 1.5s 刷新间隙里新开的窗口还没进 entries，按进程路径兜底匹配一次，
            // 否则这类窗口点最小化按钮直接漏给系统（"有时候没有动画"的一个来源）
            try
            {
                // 按身份比（普通应用 = 进程 exe，和以前一样；python 脚本应用 = 脚本路径）
                var path = RunningApps.IdentityPathOfHwnd(root);
                if (!string.IsNullOrEmpty(path))
                    entry = _entries.FirstOrDefault(e =>
                        string.Equals(e.ExePath, path, StringComparison.OrdinalIgnoreCase));
            }
            catch { }
        }
        if (entry == null)
        {
            RunLog.AppendFly($"minhook: skip unknown window hwnd={root}");
            return false;
        }

        // down 就开始后台抓"画面 + 矩形"：up 时手里已经有料，动画不用等准备（否则窗口会先呆一下）。
        // 前台窗口用屏幕抓（最忠实）；非前台窗口用 PrintWindow（屏幕抓会抓到压在它上面的别的程序）。
        var screenShot = Native.GetForegroundWindow() == root;
        _pendingMinClick = (root, x, y, Task.Run(() => RunningApps.CaptureWindow(root, screenShot)),
            (long)_clock.Elapsed.TotalMilliseconds);
        RunLog.AppendFly($"minhook: down on HTMINBUTTON hwnd={root} at={x},{y} foreground={screenShot}");
        return true;
    }

    /// <summary>自绘标题栏右上角按钮区的几何：zone=三个按钮槽，minSlot=最小化那一个。</summary>
    private bool TryCustomCaptionRects(IntPtr root, out Rect zone, out Rect minSlot)
    {
        zone = Rect.Empty;
        minSlot = Rect.Empty;
        var rect = RunningApps.VisibleRectPx(root) ?? RunningApps.WindowRectPx(root);
        if (rect == null) return false;

        var r = rect.Value;
        // 真全屏 / 无边全屏窗口没有标题栏按钮：把整块显示器都盖住的窗口不能套"右上角三个按钮槽"的几何猜测，
        // 否则用户在全屏应用右上角点一下就被钩子吞掉、窗口还被最小化（12-09 21:09:22 实测 Mini-Code）。
        if (CoversWholeMonitor(root, r)) return false;
        var dpi = Math.Max(96u, GetDpiForWindow(root)) / 96d;
        var capH = Math.Min(40 * dpi, Math.Max(24 * dpi, r.Height * 0.06));   // 标题条高度上限
        if (capH > r.Height) capH = r.Height;
        var bw = 46 * dpi;                                                   // 单个窗口按钮宽度（Win11 惯例）
        zone = new Rect(r.Right - 3 * bw, r.Top, 3 * bw, capH);
        minSlot = new Rect(r.Right - 3 * bw, r.Top, bw, capH);
        return true;
    }

    /// <summary>
    /// 窗口是不是把整块显示器都盖住了（真全屏 / 无边全屏）。这种窗口没有标题栏按钮，
    /// 不能按"右上角三个按钮槽"去猜最小化按钮 —— 猜中的结果是点击被吞、窗口被最小化。
    /// </summary>
    internal static bool CoversWholeMonitor(IntPtr hwnd, Rect rPx)
    {
        try
        {
            var mon = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);
            if (mon == IntPtr.Zero) return false;
            var info = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
            if (!Native.GetMonitorInfoW(mon, ref info)) return false;
            var m = info.rcMonitor;
            // 容差 2px：DWM 边框 / 取整会差一两像素
            return rPx.Left <= m.Left + 2 && rPx.Top <= m.Top + 2 &&
                   rPx.Right >= m.Right - 2 && rPx.Bottom >= m.Bottom - 2;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>自检用：自绘标题栏"最小化槽"和"非最小化槽"的点击点（物理像素）。</summary>
    internal (Point Min, Point Miss)? CustomCaptionPointsPx(IntPtr hwnd)
    {
        if (!TryCustomCaptionRects(hwnd, out var zone, out var minSlot)) return null;
        var min = new Point(minSlot.Left + minSlot.Width / 2, minSlot.Top + minSlot.Height / 2);
        var miss = new Point(minSlot.Right + minSlot.Width / 2, minSlot.Top + minSlot.Height / 2);
        return (min, miss);
    }

    private bool OnLlButtonUp(int x, int y)
    {
        // 认领中的窗口如果已经被拖走（矩形变了），立刻撤掉预盖替身——否则贴图会留在原地
        var claim = _pendingClaim;
        if (claim != null)
        {
            var now = RunningApps.VisibleRectPx(claim.Value.Hwnd) ?? RunningApps.WindowRectPx(claim.Value.Hwnd);
            if (now != null &&
                (Math.Abs(now.Value.Left - _claimRectPx.Left) > 4 || Math.Abs(now.Value.Top - _claimRectPx.Top) > 4 ||
                 Math.Abs(now.Value.Width - _claimRectPx.Width) > 4 || Math.Abs(now.Value.Height - _claimRectPx.Height) > 4))
            {
                RunLog.AppendFly($"minhook: claim dropped by window move hwnd={claim.Value.Hwnd}");
                DropPendingClaim();
            }
            else if (_claimThumbHwnd == claim.Value.Hwnd)
            {
                _mirror?.Reanchor();   // 点击会激活并抬高目标窗口，镜像要重新贴回它正下方
            }
        }

        // 没被拖走：从【抬起】这一刻起再等 ClaimUpWaitMs 看 0x16 来不来（见 ClaimHoldMaxMs 的说明）
        if (_pendingClaim != null) ArmClaimUpExpiry();

        var min = _pendingMinClick;
        if (min == null) return false;

        _pendingMinClick = null;
        // 以实际按钮为准。长按不超时，拖出按钮取消，已拦截的按下必须配对处理抬起。
        var under = Native.WindowFromPoint(new Native.POINT { X = x, Y = y });
        var target = min.Value.Hwnd;
        if (under == IntPtr.Zero || Native.GetAncestor(under, Native.GA_ROOT) != target ||
            Native.IsIconic(target)) return true;
        if (Native.SendMessageTimeoutW(target, Native.WM_NCHITTEST, IntPtr.Zero, Native.MakeLParam(x, y),
                Native.SMTO_ABORTIFHUNG, 80, out var hit) == IntPtr.Zero || (int)hit != Native.HTMINBUTTON)
            return true;
        if (_busyRestoring || _animLayerBusy || _busyMinAnim)
        {
            Native.MinimizeWindow(target);
            return true;
        }

        // 拦截成立：up 也吞掉，后面自己补动作
        RunLog.AppendFly($"minhook: intercept minimize hwnd={min.Value.Hwnd}");
        // 台前调度开着且跟踪着这扇窗口：最小化 = 滑进缩略图列（不吸进 Dock）
        if (_stage is { Enabled: true } && _stage.Handles(min.Value.Hwnd))
        {
            _stage.MinimizeNow(min.Value.Hwnd);
            return true;
        }
        Dispatcher.BeginInvoke(DispatcherPriority.Input,
            new Action(async () => await MinimizeInterceptedAsync(min.Value.Hwnd, min.Value.Prep)));
        return true;
    }

    /// <summary>
    /// 最小化按钮被我们吃掉了，这里补齐真正的动作。
    /// 抓图最多等 300ms：超时也照样最小化，绝不能因为动画准备失败就把用户这一下点击吞掉。
    /// </summary>
    private async Task MinimizeInterceptedAsync(IntPtr hwnd,
        Task<(BitmapSource Shot, Rect RectPx)?>? prep)
    {
        // intercept 路径不需要镜像：点击已被吞掉，窗口在 PresentStatic 之后才最小化，本来就不会提前消失。
        (BitmapSource Shot, Rect RectPx)? state = null;
        try
        {
            if (prep != null)
            {
                var done = await Task.WhenAny(prep, Task.Delay(300));
                if (ReferenceEquals(done, prep) && prep.Status == TaskStatus.RanToCompletion)
                    state = prep.Result;
            }
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("minhook: prep failed " + ex.Message);
        }

        try
        {
            AnimateMinimizeIntercepted(hwnd, state);
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("minhook: animate failed " + ex.Message);
            EnableTransitions(hwnd);   // 动画没播成，把系统过渡还回去，动作交回系统
            Native.MinimizeWindow(hwnd);
        }
    }

    /// <summary>
    /// 最小化替身用的这张抓图是不是"黑帧"。
    /// Electron / Chrome 内核的窗口第一次抓图经常拿到全黑（DWM 还没合成完），
    /// 把它盖到窗口上就是用户看到的"闪一下"——有吸入动画，但中间黑一帧，很不舒服。
    /// 这种情况宁可不播替身，交回系统自己的最小化动画（系统动画不会闪）。
    /// </summary>
    private static bool ShotTooDark(BitmapSource? shot, IntPtr hwnd, string where)
    {
        var luma = RunningApps.SampleLuma(shot);
        RunLog.AppendFly($"minhook: {where} shot luma={luma:0.0} hwnd={hwnd}");
        return luma >= 0 && luma < 8;
    }

    private void AnimateMinimizeIntercepted(IntPtr hwnd, (BitmapSource Shot, Rect RectPx)? prep)
    {
        if (!Native.IsWindowVisible(hwnd) || Native.IsIconic(hwnd)) return;

        if (!BeginMinAnim(hwnd))
        {
            DropClaimThumbnail(hwnd);                       // 镜像先撤，别停在屏幕上
            Native.MinimizeWindow(hwnd);   // 点击已经吞掉，动作必须补上
            return;
        }

        var entry = _entries.FirstOrDefault(e => e.Windows.Any(w => w.Hwnd == hwnd));
        var iconPx = entry != null ? IconScreenRectPx(entry) : null;
        var state = prep ?? RunningApps.CaptureWindow(hwnd);
        if (entry == null || iconPx == null || state == null)
        {
            RunLog.AppendFly($"minhook: skip anim entry={entry != null} icon={iconPx != null} shot={state != null}");
            EndMinAnim(hwnd);
            DropClaimThumbnail(hwnd);
            Native.MinimizeWindow(hwnd);
            return;
        }

        var (shot, rectPx) = state.Value;
        if (ShotTooDark(shot, hwnd, "intercepted"))
        {
            // 抓到的画面是黑的：播替身等于先黑一帧再吸走。交给系统动画，虽然朴素但不闪。
            EndMinAnim(hwnd);
            EnableTransitions(hwnd);
            DropClaimThumbnail(hwnd);
            Native.MinimizeWindow(hwnd);
            return;
        }

        RunningApps.StoreSnapshot(hwnd, shot, rectPx);   // 还原时复用同一对（画面+落点）

        // 临时关掉系统过渡：接下来我们自己最小化 + 播替身，系统再播一段就成两次动画了。
        // EndMinAnim 里会把它打开，保证这个窗口以后的最大化/还原仍然是系统动画。
        DisableTransitions(hwnd);
        _selfMinimizing.Add(hwnd);

        // 生产日志里也做一次落点交叉验证：自算的图标矩形 vs WPF 图标元素真实屏幕位置。
        // 用户报"没落对图标"时，这两个值的差就是问题量级（含 hover 放大/回弹的状态）。
        var visualIcon = IconVisualRectPx(hwnd);
        var deltaText = visualIcon is { } v
            ? $"visual={v.Left:0},{v.Top:0} {v.Width:0}x{v.Height:0} " +
              $"delta=({Math.Abs(iconPx.Value.Left - v.Left):0},{Math.Abs(iconPx.Value.Top - v.Top):0}," +
              $"{Math.Abs(iconPx.Value.Width - v.Width):0})"
            : "visual=n/a";

        RunLog.AppendFly($"minhook: play from={rectPx.Left:0},{rectPx.Top:0} " +
                         $"{rectPx.Width:0}x{rectPx.Height:0} shot={shot.PixelWidth}x{shot.PixelHeight} " +
                         $"to={iconPx.Value.Left:0},{iconPx.Value.Top:0} {iconPx.Value.Width:0}x{iconPx.Value.Height:0} " +
                         deltaText);

        PlayMinimizeFly(hwnd, shot, rectPx, iconPx.Value,
            () => { Native.MinimizeWindow(hwnd); },
            _claimThumbHwnd == hwnd ? (Action)(() =>
            {
                // DComp 内容已经和镜像一致地上了屏，现在撤镜像：看不出切换
                _claimThumbHwnd = IntPtr.Zero;
                _mirror?.Disarm();
            }) : null);
    }

    // 最大化/还原（绿按钮）不再拦截：交回系统 DWM 动画。
    // 自绘缩放版试过两轮，观感始终不如系统动画（内容重排、阴影、Z 序都得自己补），
    // 所以这里只保留最小化/从图标还原的替身动画。

    /// <summary>窗口"非最大化"时的矩形（物理像素）——用于判断落点和自检。</summary>
    private static Rect? NormalRectPx(IntPtr hwnd)
    {
        var placement = new Native.WINDOWPLACEMENT { length = Marshal.SizeOf<Native.WINDOWPLACEMENT>() };
        if (!Native.GetWindowPlacement(hwnd, ref placement)) return null;
        var r = placement.rcNormalPosition;
        if (r.Width <= 0 || r.Height <= 0) return null;
        return new Rect(r.Left, r.Top, r.Width, r.Height);
    }

    /// <summary>自检用：真窗口露面后那一帧在屏幕上是黑是亮（抓一帧算平均亮度写日志）。</summary>
    internal static bool DiagnoseFinishedFrame;

    private static void DiagFrame(string tag, Rect rectPx)
    {
        if (!DiagnoseFinishedFrame) return;
        try { Native.DwmFlush(); } catch { /* 忽略 */ }
        RunLog.AppendFly($"{tag} luma={RunningApps.SampleLuma(rectPx):0.0} rect={rectPx.Width:0}x{rectPx.Height:0}");
    }

    private bool _animLayerBusy;   // 替身层被最小化/还原动画占用中
    private readonly Dictionary<IntPtr, double> _transitionsDisabledAt = new();   // 临时关了系统过渡的窗口 + 时间

    private void UpdateTaskbarMenuText()
    {
        TaskbarMenuItem.Header = TaskbarVisible ? "隐藏任务栏" : "显示任务栏";
    }

    private void OnToggleTaskbar(object sender, RoutedEventArgs e)
    {
        ToggleDockTaskbarMode();
        UpdateTaskbarMenuText();
    }

    /// <summary>顶栏「任务栏」开关调用：和右键菜单「显示/隐藏任务栏」同一条路径。返回切换后任务栏是否可见。</summary>
    internal bool ToggleTaskbarFromMenuBar()
    {
        return ToggleDockTaskbarMode();
    }

    private void OnMenuOpened(object sender, RoutedEventArgs e)
    {
        UpdateTaskbarMenuText();
    }

    /// <summary>Dock 空白处右键 →「打开设置」：和托盘/顶栏齿轮同一个单例设置窗口。</summary>
    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        SettingsWindow.ShowCenter();
    }

    private void OnExitClick(object sender, RoutedEventArgs e)
    {
        if (_exiting) return;
        _exiting = true;
        PlayExitSequence();
    }
}
