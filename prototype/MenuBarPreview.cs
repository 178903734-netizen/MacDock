using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Shapes = System.Windows.Shapes;

namespace MacDockPrototype;

/// <summary>
/// 菜单栏 / 控制中心 / 通知中心原型（用 --menubar 启动，独立于现有 Dock）。
///
/// 视觉规范（照 macOS Sonoma 的菜单栏做法）：
///   通栏 28 DIP、深色半透明 + 底部 1px 高光、状态项 22 高 / 6 圆角 / 悬停白色 15%、
///   面板 16 圆角、1px 白色 15% 描边、40px 柔和大阴影、弹出 150ms 0.96→1 淡入。
///
/// 通知按实际读取结果启用，声音、亮度使用系统设备。
/// </summary>
internal sealed class MenuBarWindow : Window
{
    // ---------------- 调色板 ----------------
    static Brush Frozen(byte a, byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        br.Freeze();
        return br;
    }

    static Brush MakePanelBg()
    {
        var g = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        g.GradientStops.Add(new GradientStop(Color.FromArgb(0xF7, 0x31, 0x31, 0x3A), 0));
        g.GradientStops.Add(new GradientStop(Color.FromArgb(0xF2, 0x24, 0x24, 0x2B), 1));
        g.Freeze();
        return g;
    }

    static Brush MakeGlassTint()
    {
        // 压在模糊底图上的染色：太实就看不出玻璃，太透文字发虚
        var g = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(0, 1) };
        g.GradientStops.Add(new GradientStop(Color.FromArgb(0xB8, 0x2C, 0x2C, 0x34), 0));
        g.GradientStops.Add(new GradientStop(Color.FromArgb(0xD2, 0x1E, 0x1E, 0x25), 1));
        g.Freeze();
        return g;
    }

    internal static readonly Brush BarBg = Frozen(0x73, 0x16, 0x16, 0x1C);
    internal static readonly Brush PanelBg = MakePanelBg();
    /// <summary>毛玻璃面板：模糊底图 + 这层半透明染色。</summary>
    internal static readonly Brush GlassTint = MakeGlassTint();
    internal static readonly Brush CardBg = Frozen(0x14, 0xFF, 0xFF, 0xFF);
    internal static readonly Brush CardStroke = Frozen(0x14, 0xFF, 0xFF, 0xFF);
    internal static readonly Brush HoverBg = Frozen(0x26, 0xFF, 0xFF, 0xFF);
    internal static readonly Brush W90 = Frozen(0xF2, 0xFF, 0xFF, 0xFF);
    internal static readonly Brush W65 = Frozen(0xA6, 0xFF, 0xFF, 0xFF);
    internal static readonly Brush W40 = Frozen(0x66, 0xFF, 0xFF, 0xFF);
    internal static readonly Brush W12 = Frozen(0x1F, 0xFF, 0xFF, 0xFF);
    internal static readonly Brush Accent = Frozen(0xFF, 0x0A, 0x84, 0xFF);
    /// <summary>录制红点：#FF3B30（对深色顶栏底 ≥3:1，见 CHANGELOG 实测）。</summary>
    internal static readonly Brush RecRed = Frozen(0xFF, 0xFF, 0x3B, 0x30);
    /// <summary>录制收尾时的「保存中…」灰字：比正文暗一档，明确"已经在存了"。</summary>
    internal static readonly Brush RecMuted = Frozen(0xFF, 0xA8, 0xAE, 0xB8);
    /// <summary>顶栏计时要等宽，秒数跳动时整条顶栏不能抖（Consolas 系统自带，不装字体）。</summary>
    internal static readonly FontFamily MonoFont = new("Consolas, Cascadia Mono, Courier New");
    /// <summary>
    /// 录制项的深色小底片。顶栏默认是「无背景」模式（Plain，直接压在壁纸上），
    /// 只靠投影的白字/红点在亮壁纸上会糊（实测红点对亮蓝天壁纸只有 1.36:1），
    /// 所以这一项自带一块 90% 黑底，任何壁纸下红点≥3:1、文字≥4.5:1。
    /// </summary>
    internal static readonly Brush RecChip = Frozen(0xE6, 0x0A, 0x0A, 0x0E);
    internal static readonly Brush RecChipHover = Frozen(0xF2, 0x24, 0x24, 0x2C);
    internal static readonly FontFamily UiFont = new("Microsoft YaHei UI, Segoe UI");

    // ---------------- 状态 ----------------
    double _volume = 42, _brightness = 62;
    bool _brightnessSupported;
    bool _btOn = true, _dnd;
    /// <summary>WiFi 无线电开关（null = 读不到，没装无线网卡）。</summary>
    bool? _wifiOn;
    SystemState.WifiState? _wifiState;
    List<SystemState.WifiNetwork> _wifiNetworks = new();
    /// <summary>WiFi 面板里上一次操作的结果（连接失败要看得见，不能静默）。</summary>
    string _wifiHint = "";
    BarMode _mode = BarMode.Plain;
    string _imeBadge = "中", _imeName = "输入法";
    IntPtr _imeHkl, _prevForeground;
    /// <summary>
    /// 最后一个「不是 MacDock 自己」的前台窗口。点顶栏/面板时本进程会短暂成为前台，
    /// 直接读 GetForegroundWindow 就会读到 MacDock 自己的输入法状态 —— 顶栏乱跳的根因。
    /// </summary>
    IntPtr _userForeground;
    string? _lastIconFile;
    int _lastIconIndex = -1;
    /// <summary>当前活跃输入法是不是中文输入法（来自 TSF 的 langid）。拿不到用户窗口时靠它判中/英。</summary>
    bool _lastImeIsChinese = true;
    readonly Dictionary<string, ImageSource?> _imeIconCache = new(StringComparer.Ordinal);

    readonly List<ImeProfiles.ImeInfo> _imes = new();
    readonly List<(string Name, string Exe, IntPtr Hwnd)> _apps = new();
    /// <summary>真实的 Windows 托盘图标（右下角那排），「后台应用」面板显示这些。</summary>
    readonly List<TrayIcons.TrayIcon> _trays = new();
    DateTime _nextTrayScan = DateTime.MinValue;
    /// <summary>正在闪动的托盘项（exe → 到期时间）：应用请求注意/来消息时图标闪。</summary>
    readonly Dictionary<string, DateTime> _flashUntil = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>上一次构建顶栏图标用的快捷应用列表签名：设置里改了列表才重建，别的不相关设置变更不打断闪动动画。</summary>
    string _quickAppsSig = "";
    /// <summary>真实蓝牙设备 / 音频输出设备（打开面板时现读，不做缓存）。</summary>
    List<SystemState.BtDevice> _btDevices = new();
    /// <summary>蓝牙面板的一句话操作结果（连接/断开/解除配对成功或失败都写，失败不静默）。</summary>
    string _btHint = "";
    /// <summary>上面那句结果是成功还是失败（决定提示卡的颜色）。</summary>
    bool _btHintOk = true;
    List<SystemState.AudioDevice> _audioDevices = new();
    /// <summary>
    /// 全屏 / 最大化应用把顶栏那条位置压住时，顶栏**不消失**，改停到屏幕右下角
    /// （用户 12-05 要求：上面隐藏、下面从底下冒出来）。true = 现在停在底部。
    /// </summary>
    bool _bottomMode;
    /// <summary>最新一次轮询得出的目标位置（true = 该在底部）。过渡动画播完才真正切状态。</summary>
    bool _wantBottom;
    /// <summary>顶部 ↔ 底部的两段过渡动画正在播：这段时间不要再发起新的过渡。</summary>
    bool _barBusy;
    /// <summary>底部模式正在跟随 Dock 平滑移动（与两段过渡分开，避免互相打断）。</summary>
    bool _barFollowBusy;
    /// <summary>自测强制模式（--menubar bottom / top）：非 null 时全屏轮询不再干预。</summary>
    string? _forceMode;
    /// <summary>底部模式下已滑出屏幕底边（真全屏时跟 Dock 一起躲）。</summary>
    bool _parkedBottom;
    /// <summary>真全屏下鼠标碰右下角把顶栏唤出来了。</summary>
    bool _revealedBottom;
    /// <summary>底部"滑出/滑回"动画正在播。</summary>
    bool _barParkBusy;
    /// <summary>跟随动画的令牌：每次发起新过渡就 +1，旧定时器发现自己过期就自己停。</summary>
    int _followToken;
    /// <summary>输入法采样器：在无窗口的后台线程上读 TSF（见 ImeSampler 注释）。</summary>
    readonly ImeSampler _sampler = new();
    readonly List<NotifGroup> _notifs = new();
    /// <summary>已经"看过"的通知 id：点过卡片、或从 Dock 打开过该应用。Dock 角标只数没看过的。</summary>
    readonly HashSet<(uint Id, string App, DateTime Created)> _notifAckIds = new();
    /// <summary>面板里当前画出来的通知卡片（构建时按显示顺序记录）：点「清除」要按顺序一条条收走。</summary>
    readonly List<(NotifGroup Group, Grid? Head, Border Card)> _notifCardEls = new();
    /// <summary>通知清除动画（滑出 + 折叠 + 淡出），数据在动画播完后才清。</summary>
    readonly ClearAnimator _clearAnim = new() { UseBitmapCache = false };   // 卡片带半透明文字，缓存后字会发虚
    /// <summary>清除动画进行中：这段时间不要重建面板，否则动画元素被丢掉，看着就是"闪一下"。</summary>
    bool _notifClearing;
    readonly HashSet<string> _hiddenApps = new(StringComparer.OrdinalIgnoreCase);
    // 应用图标已收敛到 Shortcuts.SharedIconCache（Dock/启动台/顶栏共用一份），这里不再单独存。
    StackPanel _appIconsPanel = null!;
    bool _notifAllowed;
    string _notifState = "正在读取系统通知…";
    bool _notifClosed;
    int _notifRevision;
    bool _removeFailed;
    DateTime _lastNotifRead;
    readonly HashSet<(uint Id, string App, DateTime Created)> _pendingRemovals = new();
    string _lastImeName = "";
    /// <summary>上一次实际画出来的输入法视觉（icon:文件#n / glyph:X），变了才写日志。</summary>
    string _lastImeVisual = "";
    /// <summary>上一次读到的输入法签名（名字|语言|图标），变了才写日志。</summary>
    string _lastImeSignature = "";
    /// <summary>当前中/英模式文本（"中"/"英"/"-"）：只用于提示与面板，不决定顶栏图标。</summary>
    string _lastImeModeText = "-";
    /// <summary>上一次 TSF 查询耗时(ms) / HRESULT / 连续失败次数：定位「用一会儿就冻结」用。</summary>
    int _lastQueryMs;
    int _lastQueryHr;
    int _imeFailStreak;
    DateTime _nextImeHb;
    string _notifFingerprint = "";
    DispatcherTimer? _notifTimer;
    /// <summary>面板滚动位置：RefreshPanel 重建内容后要接回来。</summary>
    double _panelScrollOffset;
    /// <summary>顶栏时钟旁的小蓝点：有新通知且面板没打开时亮着。</summary>
    Border? _notifDot;
    /// <summary>顶栏「后台应用」图标组右上角的蓝点：有程序在闪（来消息/请求注意）时亮着。</summary>
    Border? _flashDot;
    /// <summary>顶栏「任务栏」开关：图标 + 激活态底色（任务栏可见时亮起）。</summary>
    Border? _taskbarItem;
    Shapes.Path? _taskbarGlyph;
    bool _taskbarShown;
    /// <summary>顶栏「台前调度」开关：图标 + 激活态底色（台前调度开着时亮起）。</summary>
    Border? _stageItem;
    Shapes.Path? _stageGlyph;
    bool _stageOn;
    /// <summary>控制中心里和「通知」并排的「任务栏」小卡（只 Dock 模式显示，点击同一条切换路径）。</summary>
    Border? _taskbarCard;
    /// <summary>已经提醒过的系统通知 ID（新的才弹横幅，避免每次轮询都重复弹）。</summary>
    readonly HashSet<(uint Id, string App, DateTime Created)> _seenNotifIds = new();
    /// <summary>第一次读到通知列表时只做"记账"，不弹横幅（否则一启动就哗地弹一堆旧通知）。</summary>
    bool _notifSeeded;
    /// <summary>卡片点击失败的提示（面板底部一行，几秒后自动消失）。</summary>
    TextBlock? _notifHint;
    bool _notifLoading;

    PopupPanel? _panel;
    PanelKind _panelKind;

    Border _bar = null!;
    StackPanel _stack = null!;
    StackPanel _right = null!;
    TextBlock _clock = null!;
    Image _imeImage = null!;
    TextBlock _imeGlyph = null!;
    Border _imeItem = null!;
    Shapes.Path _volIcon = null!;
    Shapes.Path _btIcon = null!;
    Image _wifiIcon = null!;

    // ---- 顶栏配色（跟 Dock 底座走）：底部模式下底色和 Dock 是同一套，
    //      浅色底上白图标会糊成一片，所以图标/文字/分隔线也要跟着一起换 ----
    /// <summary>当前图标主色：深色底 = W90（近白），浅色底 = IconDark（近黑）。</summary>
    Brush _barIconBrush = W90;
    /// <summary>WiFi 图标是位图，颜色变了必须重新生成，所以要把当前颜色记下来。</summary>
    Color _wifiIconColor = WifiIconColor;
    /// <summary>「桌面总览」线条图标：跟着配色重刷。</summary>
    Shapes.Path? _overviewGlyph;
    /// <summary>控制中心的药丸描边 / 实心圆点：跟着配色重刷。</summary>
    Shapes.Path? _ccPill, _ccDots;
    /// <summary>「后台应用」九宫格的 9 个实心点：跟着配色重刷。</summary>
    readonly List<Border> _appsDots = new();
    /// <summary>顶栏里任务栏和时钟之间的竖分隔线：深色底 12% 白，浅色底 12% 黑。</summary>
    Border? _barSep;

    // 设置页可以单独显隐的顶栏项（键见 AppSettings.BarKeys）
    Border _appsItem = null!;
    /// <summary>顶栏右侧的「后台应用」九宫格按钮：面板要贴在它下面显示。</summary>
    Button? _appsPanelButton;
    Border _overviewItem = null!;
    Border _wifiItem = null!;
    Border _btItem = null!;
    Border _volItem = null!;
    Border _batteryItem = null!;
    Border? _batteryShell, _batteryFill, _batteryNub;
    TextBlock? _batteryText;
    bool _batteryLogged;
    int _batteryTick;
    Border _ccItem = null!;
    Border _clockItem = null!;
    readonly List<(string Key, Border Item)> _toggleItems = new();

    // ---- 录制中的顶栏项（录屏软件通过命名管道推过来的，见 ScreenRecorderBridge）----
    Border _recItem = null!;
    Border _recDot = null!;
    TextBlock _recTime = null!;
    Storyboard? _recBreath;
    /// <summary>上一次"该不该显示红点"，用来决定淡入还是淡出（重复事件不重播动画）。</summary>
    bool _recShown;

    // ---------------- 图标几何（24×24，线性 1.5px，仿 SF Symbols） ----------------
    const string GBluetooth = "M7 7 L17 17 L12 21 L12 3 L17 7 L7 17";
    const string GSpeaker = "M4 9 L4 15 L7.5 15 L13 19 L13 5 L7.5 9 Z";
    const string GVolMid = GSpeaker + " M16 8.5 A 5 5 0 0 1 16 15.5";
    const string GVolHigh = GVolMid + " M18.5 6 A 8.5 8.5 0 0 1 18.5 18";
    const string GVolMute = GSpeaker + " M16.5 9 L21 15 M21 9 L16.5 15";
    const string GSun = "M8 12 A 4 4 0 1 0 16 12 A 4 4 0 1 0 8 12 Z M12 2 L12 4.5 M12 19.5 L12 22 M2 12 L4.5 12 M19.5 12 L22 12 M4.9 4.9 L6.7 6.7 M17.3 17.3 L19.1 19.1 M19.1 4.9 L17.3 6.7 M6.7 17.3 L4.9 19.1";
    /// <summary>任务栏：一块屏幕轮廓 + 底部一条栏位（栏位上三个小点）。</summary>
    const string GTaskbar = "M5 4.5 H19 A2 2 0 0 1 21 6.5 V17.5 A2 2 0 0 1 19 19.5 H5 A2 2 0 0 1 3 17.5 V6.5 A2 2 0 0 1 5 4.5 Z M3 14.5 H21 M7.5 17 H7.6 M11.5 17 H11.6 M15.5 17 H15.6";
    // 台前调度：左边一大块舞台 + 右边一列堆叠
    const string GStage = "M5 4.5 H19 A2 2 0 0 1 21 6.5 V17.5 A2 2 0 0 1 19 19.5 H5 A2 2 0 0 1 3 17.5 V6.5 A2 2 0 0 1 5 4.5 Z M15 4.5 V19.5 M17.2 8 H18.8 M17.2 12 H18.8 M17.2 16 H18.8";
    /// <summary>桌面文件：一块屏幕轮廓 + 里面 2×2 个文件小块（控制中心「桌面文件」开关）。</summary>
    const string GDesktopFiles = "M5 4.5 H19 A2 2 0 0 1 21 6.5 V17.5 A2 2 0 0 1 19 19.5 H5 A2 2 0 0 1 3 17.5 V6.5 A2 2 0 0 1 5 4.5 Z " +
                                 "M7.2 8.6 H9.6 V11 H7.2 Z M12.4 8.6 H14.8 V11 H12.4 Z M7.2 13.4 H9.6 V15.8 H7.2 Z M12.4 13.4 H14.8 V15.8 H12.4 Z";
    /// <summary>桌面总览：两块并排的屏幕（= 多个虚拟桌面），中间留缝。</summary>
    const string GDesktopOverview = "M4 5.5 H9.5 A1.5 1.5 0 0 1 11 7 V17 A1.5 1.5 0 0 1 9.5 18.5 H4 A1.5 1.5 0 0 1 2.5 17 V7 A1.5 1.5 0 0 1 4 5.5 Z " +
                                    "M14.5 5.5 H20 A1.5 1.5 0 0 1 21.5 7 V17 A1.5 1.5 0 0 1 20 18.5 H14.5 A1.5 1.5 0 0 1 13 17 V7 A1.5 1.5 0 0 1 14.5 5.5 Z";
    /// <summary>横幅：圆角矩形 + 左侧小圆点 + 两行文字线。</summary>
    const string GBanner = "M5 6 H19 A2 2 0 0 1 21 8 V16 A2 2 0 0 1 19 18 H5 A2 2 0 0 1 3 16 V8 A2 2 0 0 1 5 6 Z M7.5 10 H7.6 M11 10.5 H17 M11 13.5 H15";
    const string GMoon = "M20 14.5 A 8 8 0 1 1 9.5 4 A 6.5 6.5 0 0 0 20 14.5 Z";
    /// <summary>齿轮：设置中心的入口（通知中心标题右上角 / 托盘菜单）。</summary>
    const string GGear = "M19.4 15 A1.65 1.65 0 0 0 19.73 16.82 L19.79 16.88 A2 2 0 0 1 19.79 19.71 A2 2 0 0 1 16.96 19.71 L16.9 19.65 " +
                         "A1.65 1.65 0 0 0 15.08 19.32 A1.65 1.65 0 0 0 14.08 20.83 L14.08 21 A2 2 0 0 1 12.08 23 A2 2 0 0 1 10.08 21 L10.08 20.91 " +
                         "A1.65 1.65 0 0 0 9 19.4 A1.65 1.65 0 0 0 7.18 19.73 L7.12 19.79 A2 2 0 0 1 4.29 19.79 A2 2 0 0 1 4.29 16.96 L4.35 16.9 " +
                         "A1.65 1.65 0 0 0 4.68 15.08 A1.65 1.65 0 0 0 3.17 14.08 L3 14.08 A2 2 0 0 1 1 12.08 A2 2 0 0 1 3 10.08 L3.09 10.08 " +
                         "A1.65 1.65 0 0 0 4.6 9 A1.65 1.65 0 0 0 4.27 7.18 L4.21 7.12 A2 2 0 0 1 4.21 4.29 A2 2 0 0 1 7.04 4.29 L7.1 4.35 " +
                         "A1.65 1.65 0 0 0 8.92 4.68 L9 4.68 A1.65 1.65 0 0 0 10 3.17 L10 3 A2 2 0 0 1 12 1 A2 2 0 0 1 14 3 L14 3.09 " +
                         "A1.65 1.65 0 0 0 15 4.6 A1.65 1.65 0 0 0 16.82 4.27 L16.88 4.21 A2 2 0 0 1 19.71 4.21 A2 2 0 0 1 19.71 7.04 L19.65 7.1 " +
                         "A1.65 1.65 0 0 0 19.32 8.92 L19.32 9 A1.65 1.65 0 0 0 20.83 10 L21 10 A2 2 0 0 1 23 12 A2 2 0 0 1 21 14 L20.91 14 " +
                         "A1.65 1.65 0 0 0 19.4 15 Z M15 12 A3 3 0 1 1 9 12 A3 3 0 1 1 15 12 Z";

    /// <summary>系统在输入法/键盘布局变化时发给顶层窗口的消息。</summary>
    const int WM_INPUTLANGCHANGE = 0x0051;

    public MenuBarWindow(string? autoPanel = null)
    {        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        FontFamily = UiFont;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);

        StartupTrace.Mark("menubar ctor begin");
        LoadIme();
        StartupTrace.Mark("menubar ime loaded");
        LoadApps();
        StartupTrace.Mark("menubar apps loaded");
        // 在验证通知读取前，先恢复可能由异常退出留下的 Windows 横幅设置。
        BannerSuppressor.RestoreAll();
        if (SystemState.TryGetVolume(out var vol0)) _volume = vol0;
        StartupTrace.Mark("menubar volume read");
        // Read DDC only when opening the control panel. A sleeping display must not block desktop startup.
        BuildUi();
        StartupTrace.Mark("menubar ui built");
        // 设置中心改「顶栏显示哪些图标」时立刻生效（设置窗口和顶栏同进程，回调就在 UI 线程上）
        AppSettings.Changed += OnSettingsChanged;
        Closed += (_, _) => AppSettings.Changed -= OnSettingsChanged;

        // 录屏软件推过来的录制状态（管道在 App 启动时就起好了，这里先补一次当前状态再订阅）
        ApplyRecorderState();
        ScreenRecorderBridge.Changed += OnScreenRecorderChanged;
        Closed += (_, _) => ScreenRecorderBridge.Changed -= OnScreenRecorderChanged;
        RunLog.AppendFly($"menubar: volume={_volume} brightness=deferred apps={_apps.Count} ime={_imes.Count} notif=pending");
        _ = SyncBluetoothAsync();
        _ = SyncWifiAsync();
        _ = RefreshBluetoothDevicesAsync();      // 控制中心的"已连接 N 个"要用真实设备数
        NotificationService.Changed += OnNotificationChanged;
        Closed += (_, _) =>
        {
            _notifClosed = true;
            _notifTimer?.Stop();
            NotificationService.Changed -= OnNotificationChanged;
            BannerSuppressor.RestoreAll();
        };

        // Dock 上点开某个应用 = 看过它的通知：通知算已读、角标熄灭，不然下一次轮询又把角标点亮
        if (Application.Current?.MainWindow is DockWindow dockApp)
            dockApp.AppOpenedByUser += (exe, hwnd) =>
                Dispatcher.BeginInvoke(new Action(() => AckNotifsFor(exe, null, hwnd)));

        // 兜底轮询：事件是主路（Changed），这里只防止漏事件。
        // 原来 3 秒一次并且每次都重建整个面板，导致展开状态被冲掉、看着像"点了没反应"。
        _notifTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _notifTimer.Tick += OnNotifTimer;
        _notifTimer.Start();
        _ = LoadNotificationsAsync();
        ApplyMode(BarMode.Plain);

        // 虚拟桌面：顶栏必须每次切桌面都立刻跟过去（eager）。hwnd 要 SourceInitialized 之后才有效。
        // 和 Dock 是两个窗口，各自都会被系统"留在"创建它的桌面上，不搬就只剩一半。
        // 顺带标成工具窗：任务视图/Alt+Tab 里不出现顶栏这条。
        SourceInitialized += (_, _) =>
        {
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            VirtualDesktop.RegisterEager(hwnd);
            Native.MakeToolWindow(hwnd);
        };

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => UpdateClock();
        timer.Start();
        UpdateClock();

        // 全屏 / 最大化 / 被别的窗口压住时，顶栏让到屏幕右下角：100ms 一查。
        // 原来 1500ms 一查，全屏或最大化之后最长要等 1.5 秒才让开 —— 那段时间时钟正好压在
        // 窗口的「— ▢ ✕」上（用户截图就是这样）；后来 250ms，用户实测拖窗口过去还是有点迟钝，
        // 所以再快一档：100ms ≈ 每帧内就能看到"窗口刚盖上来"。
        var fsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        fsTimer.Tick += (_, _) => UpdateFullscreenHide();
        fsTimer.Start();

        // 自测：--menubar bottom 强制顶栏停到底部（不用真开全屏应用就能看动画和排版），
        //       --menubar top 强制回顶部。
        //       --menubar bottom-cc / bottom-nc / bottom-apps … = 强制底部 + 立刻打开对应面板
        //       （验证面板是不是从顶栏上沿往上展开）。
        var force = autoPanel?.StartsWith("bottom", StringComparison.Ordinal) == true ? "bottom"
                  : autoPanel == "top" ? "top" : null;
        if (force != null)
        {
            _forceMode = force;
            fsTimer.Stop();                     // 强制期间不让全屏轮询把顶栏拉走
            var openPanel = autoPanel!.Length > "bottom".Length ? autoPanel["bottom-".Length..] : null;
            // 必须等 Loaded：窗口真正显示、布局定型后 ActualWidth 才是对的，
            // 否则落点会按 0 宽度算，直接飞出屏幕。
            Loaded += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
            {
                _wantBottom = _forceMode == "bottom";
                RunLog.AppendFly($"menubar: force mode={_forceMode} bottom={_bottomMode}");
                if (_bottomMode != _wantBottom) StartBarTransition(_wantBottom);
                // 等过渡动画播完（约 400ms）再开面板，否则面板会跟着顶栏一起滑
                if (!string.IsNullOrEmpty(openPanel))
                {
                    var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
                    t.Tick += (_, _) => { t.Stop(); OpenByName(openPanel!); };
                    t.Start();
                }
            }), DispatcherPriority.ApplicationIdle);
        }

        // 输入法：读取全部放到后台线程（见 ImeSampler 的注释 —— 在 UI 线程读只会拿到自己那份旧值，
        // 这就是"前几次能变、到文本框里打字后就不变了"的根因）。UI 线程只负责画，120ms 一跳保证跟手。
        _sampler.Start();
        var imeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        imeTimer.Tick += (_, _) => RefreshImeLabel();
        imeTimer.Start();
        RefreshImeLabel();

        // 托盘图标：启动先读一次，之后每 3 秒刷一遍（开关程序会变）。
        _ = RefreshTrayAsync();
        var trayTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        trayTimer.Tick += (_, _) => _ = RefreshTrayAsync();
        trayTimer.Start();

        // 运行中的应用（有窗口的程序）：5 秒刷一次，开关程序能跟上。
        // 注意实测本机托盘只剩 OneDrive 一个第三方图标，用户看到的那 19 个其实是"有窗口的程序"，
        // 所以面板分两组：托盘（可右键弹程序自己的菜单）+ 运行中应用（点了就进窗口）。
        var appsTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        appsTimer.Tick += (_, _) =>
        {
            var before = _apps.Count;
            LoadApps();
            if (_apps.Count != before && _panel != null && _panelKind == PanelKind.Apps) RefreshPanel();
        };
        appsTimer.Start();

        // 应用请求注意（任务栏闪烁）：微信/QQ 来消息走的是这条，不是系统 toast。
        // 收集到的信号会同时驱动顶栏图标闪动和 Dock 图标弹跳（Dock 那边订阅同一个事件）。
        TrayIcons.StartFlashWatch();
        TrayIcons.Flashed += h => Dispatcher.BeginInvoke(new Action(() => OnAppFlashed(h)));

        // 一次性诊断：三种线程环境各查一次，日志里看哪种能读到第三方输入法名
        Task.Run(() => ImeProfiles.Probe(msg => RunLog.AppendFly(msg)));

        // 输入法切换时系统会给顶层窗口发 WM_INPUTLANGCHANGE：收到就让采样线程立刻采一次，
        // 不必等下一个 200ms 周期（切换后肉眼要能看到立刻变）。
        SourceInitialized += (_, _) =>
        {
            if (PresentationSource.FromVisual(this) is System.Windows.Interop.HwndSource src)
            {
                src.AddHook((IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
                {
                    if (msg != WM_INPUTLANGCHANGE) return IntPtr.Zero;
                    _sampler.Poke();
                    Dispatcher.BeginInvoke(new Action(RefreshImeLabel), DispatcherPriority.Input);
                    return IntPtr.Zero;
                });
            }
        };

        Loaded += (_, _) =>
        {
            RunLog.AppendFly($"menubar: visible={IsVisible} left={Left} top={Top} w={ActualWidth} h={ActualHeight} " +
                             $"hwnd={new System.Windows.Interop.WindowInteropHelper(this).Handle} screen={SystemParameters.PrimaryScreenWidth}x{SystemParameters.PrimaryScreenHeight}");
            // 布局定型后把每项的屏幕坐标写进日志（自检/自动化点顶栏图标要用）
            Dispatcher.BeginInvoke(new Action(LogBarLayout), DispatcherPriority.ApplicationIdle);
            // bottom / top / bottom-xxx 是自测强制模式，不是面板名
            if (!string.IsNullOrEmpty(autoPanel) && !autoPanel.StartsWith("bottom", StringComparison.Ordinal) && autoPanel != "top")
                Dispatcher.BeginInvoke(new Action(() => OpenByName(autoPanel!)), DispatcherPriority.ApplicationIdle);
        };
    }

    // ================= 数据 =================

    /// <summary>
    /// 输入法列表从 TSF 枚举（微信输入法/搜狗/微软拼音都是 TIP，GetKeyboardLayoutList 根本列不出来，
    /// 以前面板里永远只有一项就是这个原因）。枚举失败才退回 HKL 列表。
    /// </summary>
    void LoadIme()
    {
        try { _imes.AddRange(ImeProfiles.Enumerate()); } catch { }

        if (_imes.Count == 0)
        {
            var n = GetKeyboardLayoutList(0, null);
            if (n > 0)
            {
                var arr = new IntPtr[n];
                n = GetKeyboardLayoutList(n, arr);
                for (var i = 0; i < n; i++)
                {
                    var hkl = arr[i];
                    var sb = new StringBuilder(128);
                    ImmGetDescriptionW(hkl, sb, sb.Capacity);
                    var lang = (ushort)(hkl.ToInt64() & 0xFFFF);
                    var desc = sb.ToString().Trim();
                    _imes.Add(new ImeProfiles.ImeInfo
                    {
                        Name = string.IsNullOrEmpty(desc) ? ImeProfiles.ReadForeground().LangName : desc,
                        LangId = lang,
                        ProfileType = 2,
                        Hkl = hkl,
                    });
                }
            }
        }
        if (_imes.Count == 0) _imes.Add(new ImeProfiles.ImeInfo { Name = "输入法", LangId = 0x0804 });

        var cur = _imes[0];
        _imeHkl = cur.Hkl;
        _imeName = cur.Name;
        _imeBadge = cur.Badge;
    }

    void LoadApps()
    {
        // 这些是系统宿主/设置类进程，不属于"用户在用的应用"
        var skip = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "ApplicationFrameHost", "SystemSettings", "TextInputHost", "ShellExperienceHost",
            "StartMenuExperienceHost", "SearchHost", "SearchApp", "LockApp", "Widgets",
            "BackgroundTaskHost", "RuntimeBroker", "dllhost", "WWAHost", "MacDockPrototype",
        };
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var self = Process.GetCurrentProcess().Id;
        var fresh = new List<(string Name, string Exe, IntPtr Hwnd)>();
        Native.EnumWindows((h, _) =>
        {
            if (!Native.IsWindowVisible(h) || Native.GetWindowTextLength(h) == 0) return true;
            // 虚拟桌面：别的桌面上开着的应用不该出现在当前顶栏的"后台应用"面板里
            if (!VirtualDesktop.IsWindowOnCurrentDesktop(h)) return true;
            Native.GetWindowThreadProcessId(h, out var pid);
            if (pid == self || pid == 0) return true;

            // 进程名 + 可执行文件路径：逐项降级取，任何一项读不到都不许把窗口整条丢掉。
            // 提权进程（UAC 之后的安装向导、任务管理器、管理员 PowerShell）读 MainModule 必抛
            // AccessDenied（它要 PROCESS_VM_READ），以前 catch 之后直接 return —— 于是"安装程序
            // 弹出来后顶栏后台应用里没有它，只能切回系统任务栏点"，这就是本 bug 的根因。
            var name = "";
            var exe = "";
            try
            {
                using var p = Process.GetProcessById((int)pid);
                try { name = p.ProcessName; } catch { /* 受保护进程连名字都读不到 */ }
                try { exe = p.MainModule?.FileName ?? ""; } catch { /* 提权进程：MainModule 必抛 */ }
            }
            catch { /* 进程刚好退出 */ }
            // 提权进程也能读到 exe 路径：OpenProcess(QUERY_LIMITED_INFORMATION) 跨完整性级别可用
            // （QuitHelper / 托盘枚举走的就是这条同名方法，本机已实测对提权进程有效）。
            if (exe.Length == 0) exe = Native.GetProcessPath((uint)pid) ?? "";
            if (name.Length == 0 && exe.Length > 0) name = System.IO.Path.GetFileNameWithoutExtension(exe);
            if (name.Length > 0 && skip.Contains(name)) return true;
            // 菜单/下拉/气泡这类 owned popup、WebView2 浏览器进程都不是"应用"（实测见
            // RunningApps.IsNonAppWindow）：否则顶栏后台应用面板里也能看到 msedgewebview2。
            if ((name.Length > 0 && RunningApps.IsNonAppProcess(name + ".exe")) ||
                (exe.Length > 0 && RunningApps.IsNonAppProcess(exe)) ||
                RunningApps.IsOwnedPopup(h)) return true;

            // 去重键：有 exe 按 exe（同一程序多个窗口只留一个）；连 exe 都读不到（系统保护进程）就按
            // 进程去重 —— 不能都落到空字符串上，否则几个读不到 exe 的提权窗口会互相顶掉只剩一个。
            if (!seen.Add(exe.Length > 0 ? "exe:" + exe : "pid:" + pid)) return true;
            fresh.Add((name, exe, h));
            if (exe.Length == 0) LogNoExeApp(pid, name);
            return true;
        }, IntPtr.Zero);

        // 重新枚举时整体换掉（这个方法现在每 5 秒会被调一次，开关程序要能跟上）
        _apps.Clear();
        _apps.AddRange(fresh);
    }

    /// <summary>连 exe 路径都读不到的窗口（系统保护进程）：每个进程只记一次日志，不刷屏。</summary>
    readonly HashSet<uint> _noExeAppLogged = new();

    void LogNoExeApp(uint pid, string name)
    {
        if (!_noExeAppLogged.Add(pid)) return;
        RunLog.AppendFly($"menubar: apps window without exe name={name} pid={pid}（图标退化成首字母块，点击仍能切过去）");
    }

    // ================= 菜单栏 =================

    void BuildUi()
    {
        _right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        // 后台应用：最多 3 个小图标，点击展开完整列表（右键图标有功能菜单）
        _appIconsPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        // 有程序在闪时，图标组右上角亮一个蓝点（图标太多被挤掉时也能看见"有事发生"）
        _flashDot = new Border
        {
            Width = 6, Height = 6, CornerRadius = new CornerRadius(3),
            Background = Accent,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, -1, 0),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
        };
        // 后台应用：左边一个九宫格图标专门负责"开面板"，右边那排小图标各自打开对应应用。
        // 以前整组都是"开面板"的按钮，点偏一点就落到小图标上、直接把应用打开了（用户 12-01 反馈）。
        _appsPanelButton = ItemButton(BackAppsGlyph(), () => Toggle(PanelKind.Apps), "后台应用", new Thickness(5, 0, 3, 0));
        _right.Children.Add(_appsPanelButton);
        var appsBox = new Grid();
        appsBox.Children.Add(_appIconsPanel);
        appsBox.Children.Add(_flashDot);
        _appsItem = Item(appsBox, null, "点图标直接打开对应应用", new Thickness(4, 0, 4, 0));
        _right.Children.Add(_appsItem);
        RebuildAppIcons();

        // 输入法：只画图标（中文模式 = 输入法自己的图标，英文模式 = 「A」），完整列表在面板里。
        // 固定 16×16 的 Grid 里叠两个来源，切换时宽度不变，顶栏不会跟着抖。
        _imeImage = new Image
        {
            Width = 16, Height = 16, Stretch = Stretch.Uniform,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _imeGlyph = new TextBlock
        {
            Text = "A", FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = _barIconBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        var imeBox = new Grid { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
        imeBox.Children.Add(_imeImage);
        imeBox.Children.Add(_imeGlyph);
        _imeItem = Item(imeBox, () => Toggle(PanelKind.Ime), "输入法");
        _right.Children.Add(_imeItem);

        // 桌面总览：点开显示所有虚拟桌面（先试系统自带的任务视图 Win+Tab，打不开就用自带总览兜底）。
        // 位置按用户要求放在输入法右边（和原来"输入法左边"调换过来）。
        _overviewGlyph = Glyph(GDesktopOverview, 16, 1.4, _barIconBrush);
        _overviewItem = Item(_overviewGlyph, OpenDesktopOverview, "桌面总览（所有虚拟桌面）");
        _right.Children.Add(_overviewItem);
        _right.Children.Add(Item(Glyph("M 10,3 A 7,7 0 1 1 9.99,3 M 15,15 L 21,21",16,1.7,_barIconBrush),
            () => { ClosePanel(); DockWindow.Current?.ShowSpotlight(); }, "聚焦搜索"));

        // WiFi / 蓝牙 / 声音
        _wifiIcon = WifiIconImage(0, 18, _wifiIconColor);
        _wifiItem = Item(_wifiIcon, () => Toggle(PanelKind.Wifi), "WiFi");
        _right.Children.Add(_wifiItem);

        _btIcon = Glyph(GBluetooth, 15, 1.6, _barIconBrush);
        _btItem = Item(_btIcon, () => Toggle(PanelKind.Bluetooth), "蓝牙");
        _right.Children.Add(_btItem);

        _volIcon = Glyph(GVolMid, 15, 1.5, _barIconBrush);
        _volItem = Item(_volIcon, () => Toggle(PanelKind.Sound), "声音");
        _right.Children.Add(_volItem);

        // 电池电量：只有笔记本（真有电池）才出现，台式机在 ApplyBarVisibility 里直接隐藏。
        // 画法是「描边电池壳 + 按电量填充 + 小凸起 + 百分比」，DPI 缩放下不糊、任何时候宽度都不跳。
        _batteryFill = new Border
        {
            Width = 0, Height = 6, CornerRadius = new CornerRadius(1.5),
            Background = _barIconBrush, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _batteryShell = new Border
        {
            Width = 22, Height = 11, CornerRadius = new CornerRadius(3.5),
            BorderThickness = new Thickness(1), BorderBrush = _barIconBrush,
            Background = Brushes.Transparent, Padding = new Thickness(1.5),
            VerticalAlignment = VerticalAlignment.Center, Child = _batteryFill,
        };
        _batteryNub = new Border
        {
            Width = 2, Height = 5, CornerRadius = new CornerRadius(1),
            Background = _barIconBrush, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(1.5, 0, 0, 0),
        };
        _batteryText = new TextBlock
        {
            FontSize = 12, Foreground = _barIconBrush, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(5, 0, 0, 0), MinWidth = 30,
        };
        var batteryBox = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        batteryBox.Children.Add(_batteryShell);
        batteryBox.Children.Add(_batteryNub);
        batteryBox.Children.Add(_batteryText);
        _batteryItem = Item(batteryBox, OpenBatterySettings, "电池电量", new Thickness(7, 0, 7, 0));
        _right.Children.Add(_batteryItem);
        UpdateBattery();

        // 任务栏临时开关：Dock 模式下任务栏默认藏起来，点一下把它请出来，再点收回去。
        // 只有 Dock 在跑时才有意义（单独 --menubar 预览时任务栏本来就在，不显示这个按钮）。
        _taskbarGlyph = Glyph(GTaskbar, 16, 1.4, _barIconBrush);
        _taskbarItem = Item(_taskbarGlyph, ToggleTaskbar, "任务栏（Dock 栏 / 原生任务栏切换）");
        _right.Children.Add(_taskbarItem);
        UpdateTaskbarToggle();

        // 台前调度开关：点一下把窗口收成"一组在舞台、其余在右侧堆叠"。
        _stageGlyph = Glyph(GStage, 16, 1.4, _barIconBrush);
        _stageItem = Item(_stageGlyph, ToggleStage, "台前调度（当前组在舞台，其余组缩到右侧）");
        _right.Children.Add(_stageItem);
        UpdateStageToggle();

        // 控制中心（双药丸）
        _ccItem = Item(ControlCenterIcon(), () => Toggle(PanelKind.ControlCenter), "控制中心");
        _right.Children.Add(_ccItem);

        // 录制中：图标组最右、时钟分隔线左侧。只有真的在录时才出现（待机/选源/倒计时都没有），
        // 点它就是"停止录制"——收尾交给录屏软件自己（它录完会弹编辑器）。
        _recDot = new Border
        {
            Width = 8, Height = 8, CornerRadius = new CornerRadius(4),
            Background = RecRed,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new Point(0.5, 0.5),
        };
        // 计时用等宽字 + 固定宽度：秒数从 09:59 走到 10:00 时整条顶栏不会跟着抖
        _recTime = new TextBlock
        {
            Text = "00:00",
            FontFamily = MonoFont,
            FontSize = 12,
            Foreground = _barIconBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0, 0, 0),
            MinWidth = 38,
            TextAlignment = TextAlignment.Center,
        };
        var recBox = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        recBox.Children.Add(_recDot);
        recBox.Children.Add(_recTime);
        _recItem = Item(recBox, ClickRecItem, "停止录制", new Thickness(7, 0, 7, 0));
        _recItem.Visibility = Visibility.Collapsed;
        _recItem.Opacity = 0;
        // 悬停仍然沿用现有项的样式（变亮的胶囊），只是基色是这块深色底
        _recItem.Background = RecChip;
        _recItem.MouseEnter += (_, _) => _recItem.Background = RecChipHover;
        _recItem.MouseLeave += (_, _) => _recItem.Background = RecChip;
        _right.Children.Add(_recItem);

        // 时间（macOS 新版：点时间开通知中心）
        _clock = new TextBlock
        {
            FontSize = 12, Foreground = _barIconBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0, 0, 0),
        };
        // 新通知提示：一个 6px 蓝点，打开通知面板后熄灭
        _notifDot = new Border
        {
            Width = 6, Height = 6, CornerRadius = new CornerRadius(3),
            Background = Accent,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 1, -2, 0),
            Visibility = Visibility.Collapsed,
            IsHitTestVisible = false,
        };
        var clockBox = new Grid();
        clockBox.Children.Add(_clock);
        clockBox.Children.Add(_notifDot);
        _clockItem = Item(clockBox, () => Toggle(PanelKind.Notification), "通知中心", padding: new Thickness(9, 0, 6, 0));
        _clockItem.Margin = new Thickness(6, 0, 0, 0);
        var clockItem = _clockItem;

        // 设置页「顶栏」那一栏按这些引用勾选/取消（键和 AppSettings.BarKeys 一致）
        _toggleItems.Clear();
        _toggleItems.Add(("apps", _appsItem));
        _toggleItems.Add(("overview", _overviewItem));
        _toggleItems.Add(("ime", _imeItem));
        _toggleItems.Add(("wifi", _wifiItem));
        _toggleItems.Add(("bt", _btItem));
        _toggleItems.Add(("vol", _volItem));
        _toggleItems.Add(("battery", _batteryItem));
        _toggleItems.Add(("taskbar", _taskbarItem));
        _toggleItems.Add(("stage", _stageItem));
        _toggleItems.Add(("cc", _ccItem));
        _toggleItems.Add(("rec", _recItem));
        _toggleItems.Add(("clock", _clockItem));
        ApplyBarVisibility();

        // 通栏：左列留空（以后放 Logo / 应用菜单），右列状态项
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _barSep = new Border { Width = 1, Height = 13, Background = W12, Margin = new Thickness(2, 0, 4, 0) };
        var sep = _barSep;
        var stack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 0, 6, 0),
        };
        _stack = stack;
        stack.Children.Add(_right);
        stack.Children.Add(sep);
        stack.Children.Add(clockItem);
        Grid.SetColumn(stack, 1);
        grid.Children.Add(stack);

        _bar = new Border
        {
            Background = BarBg,
            BorderBrush = W12,
            BorderThickness = new Thickness(0),
            Child = grid,
        };
        // 空白处点击收起面板
        _bar.MouseLeftButtonDown += (_, _) => ClosePanel();

        Content = _bar;

        // 右键菜单：三种形态（默认无背景，只留右上角图标）+ 退出
        var menu = new ContextMenu();
        var miPlain = new MenuItem { Header = "无背景（只留右上角图标）", IsCheckable = true };
        var miCapsule = new MenuItem { Header = "右上角胶囊", IsCheckable = true };
        var miBar = new MenuItem { Header = "通栏菜单栏", IsCheckable = true };
        miPlain.Click += (_, _) => { ApplyMode(BarMode.Plain); RefreshModeChecks(); };
        miCapsule.Click += (_, _) => { ApplyMode(BarMode.Capsule); RefreshModeChecks(); };
        miBar.Click += (_, _) => { ApplyMode(BarMode.FullBar); RefreshModeChecks(); };
        var miExit = new MenuItem { Header = "退出 MacDock" };
        miExit.Click += (_, _) => Application.Current.Shutdown();
        menu.Items.Add(miPlain);
        menu.Items.Add(miCapsule);
        menu.Items.Add(miBar);
        menu.Items.Add(new Separator());
        var miRestore = new MenuItem { Header = "显示所有已隐藏应用" };
        miRestore.Click += (_, _) => { _hiddenApps.Clear(); RebuildAppIcons(); RefreshPanel(); };
        menu.Items.Add(miRestore);
        menu.Items.Add(miExit);
        menu.Opened += (_, _) => RefreshModeChecks();
        _bar.ContextMenu = menu;

        void RefreshModeChecks()
        {
            miPlain.IsChecked = _mode == BarMode.Plain;
            miCapsule.IsChecked = _mode == BarMode.Capsule;
            miBar.IsChecked = _mode == BarMode.FullBar;
        }
    }

    void ApplyMode(BarMode mode)
    {
        _mode = mode;
        // 底部模式（顶栏让到右下角）下用户右键改形态：只记下来，回顶部才套用；
        // 底部一律是胶囊外观（ApplyBarLook），这里不能把窗口拉回顶部。
        if (_bottomMode)
        {
            ApplyBarLook();
            return;
        }
        SizeChanged -= OnBarSizeChanged;

        switch (mode)
        {
            case BarMode.Plain:
                // 只有右上角一组图标，没有横栏底色（默认，按用户要求）
                SizeToContent = SizeToContent.Width;
                Height = 28;
                Top = 6;
                _bar.Background = Brushes.Transparent;
                _bar.BorderBrush = Brushes.Transparent;
                _bar.BorderThickness = new Thickness(0);
                _bar.CornerRadius = new CornerRadius(8);
                _bar.Padding = new Thickness(4, 0, 6, 0);
                _bar.Effect = null;
                // 没有底片，靠轻投影保证图标在浅色壁纸上也看得清
                _stack.Effect = new DropShadowEffect { BlurRadius = 6, ShadowDepth = 1, Direction = 270, Opacity = 0.55, Color = Colors.Black };
                SizeChanged += OnBarSizeChanged;
                break;

            case BarMode.Capsule:
                SizeToContent = SizeToContent.Width;
                Height = 30;
                Top = 8;
                _bar.Background = BarBg;
                _bar.BorderBrush = W12;
                _bar.BorderThickness = new Thickness(1);
                _bar.CornerRadius = new CornerRadius(15);
                _bar.Padding = new Thickness(4, 0, 4, 0);
                _bar.Effect = new DropShadowEffect { BlurRadius = 26, ShadowDepth = 6, Direction = 270, Opacity = 0.38, Color = Colors.Black };
                _stack.Effect = null;
                SizeChanged += OnBarSizeChanged;
                break;

            default:
                SizeToContent = SizeToContent.Manual;
                Height = 28;
                Width = SystemParameters.PrimaryScreenWidth;
                Left = 0;
                Top = 0;
                _bar.Background = BarBg;
                _bar.BorderBrush = Brushes.Transparent;
                _bar.BorderThickness = new Thickness(0);
                _bar.CornerRadius = new CornerRadius(0);
                _bar.Padding = new Thickness(0);
                _bar.Effect = null;
                _stack.Effect = null;
                break;
        }

        if (mode != BarMode.FullBar)
            Dispatcher.BeginInvoke(new Action(AlignBar), DispatcherPriority.Loaded);
    }

    void OnBarSizeChanged(object? sender, SizeChangedEventArgs e) => AlignBar();

    /// <summary>
    /// 宽度变了之后重新贴边：顶部模式贴右上角，底部模式贴右下角（并避开 Dock）。
    /// 过渡动画进行中不碰位置（否则和动画抢 Top/Left）。
    /// </summary>
    void AlignBar()
    {
        if (_barBusy || _barFollowBusy || _barParkBusy) return;
        if (_bottomMode)
        {
            // 真全屏下已经滑出屏幕（parked）：位置由 SlideBarToBottom 管，别拉回来
            if (_parkedBottom) return;
            ComputeBottomTarget(out var bl, out var bt);
            Left = bl;
            Top = bt;
            return;
        }
        AlignBarToTop();
    }

    /// <summary>顶部形态的贴边：FullBar 通栏不动，Plain/Capsule 贴右上角。</summary>
    void AlignBarToTop()
    {
        if (_mode == BarMode.FullBar)
        {
            Left = 0;
            Top = 0;
            return;
        }
        var gap = _mode == BarMode.Capsule ? 12 : 10;
        Left = SystemParameters.PrimaryScreenWidth - ActualWidth - gap;
        Top = _mode == BarMode.Capsule ? 8 : 6;
    }

    void ToggleTaskbar()
    {
        if (Application.Current?.MainWindow is not DockWindow dock) return;
        ClosePanel();
        // 互斥切换：Dock 栏让位给原生任务栏（Dock 滑出、任务栏升起），再点一次换回来
        _taskbarShown = dock.ToggleDockTaskbarMode();
        UpdateTaskbarToggle();
        RunLog.AppendFly($"menubar: taskbar toggle shown={_taskbarShown}");
    }

    /// <summary>按任务栏真实可见性刷新开关：亮起 = 图标变蓝（macOS 顶栏的做法：无底色药丸 ——
    /// 12-06 前是"蓝图标 + 18% 饱和蓝药丸"，叠在毛玻璃上就是一摊发糊的蓝色）。</summary>
    void UpdateTaskbarToggle()
    {
        if (_taskbarItem == null || _taskbarGlyph == null) return;
        var on = Taskbar.IsVisible();
        _taskbarShown = on;
        _taskbarGlyph.Stroke = on ? Accent : _barIconBrush;
        // 控制中心里和「通知」并排的紧凑小条：文案跟着真实可见性走（面板关闭时字段指向旧卡，更新也不会有副作用）
        if (_taskbarCard?.Child is StackPanel sp && sp.Children.Count > 1 && sp.Children[1] is TextBlock tb)
            tb.Text = "任务栏 · " + (on ? "已显示" : "已隐藏");
    }

    /// <summary>顶栏「台前调度」开关：交给 Dock 窗口去切（只有 Dock 在跑时才有意义）。</summary>
    void ToggleStage()
    {
        if (Application.Current?.MainWindow is not DockWindow dock) return;
        ClosePanel();
        dock.ToggleStageManager();
        UpdateStageToggle();
    }

    /// <summary>按台前调度的真实开关状态刷新图标：开着 = 图标变蓝（同任务栏：无底色药丸）。</summary>
    void UpdateStageToggle()
    {
        if (_stageItem == null || _stageGlyph == null) return;
        var on = Application.Current?.MainWindow is DockWindow dock && dock.StageManagerOn;
        _stageOn = on;
        _stageGlyph.Stroke = on ? Accent : _barIconBrush;
    }

    /// <summary>
    /// 顶栏「桌面总览」图标：直接转发系统自带的任务视图（Win+Tab）——微软自己的多桌面总览。
    /// 系统没有公开 API 能"打开它"，只能模拟这个系统快捷键；点空白处由系统自己回到桌面。
    /// </summary>
    void OpenDesktopOverview()
    {
        ClosePanel();
        var sent = Native.SendSystemTaskView();
        RunLog.AppendFly($"menubar: overview -> win+tab events={sent}");
    }

    /// <summary>
    /// 按设置把顶栏的项逐个显隐（设置页勾选后立刻生效，不需要重启）。
    /// 「任务栏开关」还多一个前提：只有 Dock 在跑时才有意义（单独 --menubar 预览时任务栏本来就在）。
    /// </summary>
    // ---------------- 录制中的顶栏项 ----------------

    /// <summary>点红点 = 停止录制。收尾和弹编辑器都由录屏软件自己做（它收到 stop 后走原有 finishRecording）。</summary>
    void ClickRecItem()
    {
        var state = ScreenRecorderBridge.Last;
        if (state == null || state.State != "recording") return; // 已经在保存中，别重复按
        ScreenRecorderBridge.RequestStop();
        // 立刻给反馈：红点先转成「保存中…」，等录屏软件把 stopping 推过来也是同一套
        ShowRecTime("保存中…", true);
    }

    /// <summary>把桥接状态刷到顶栏（连接/断开/每秒 elapsed 都走这里）。</summary>
    void ApplyRecorderState()
    {
        var state = ScreenRecorderBridge.Last;
        var active = ScreenRecorderBridge.Connected && state != null
                     && (state.State == "recording" || state.State == "stopping");
        if (active)
        {
            if (state!.State == "stopping") ShowRecTime("保存中…", true);
            else ShowRecTime(FormatElapsed(state.Elapsed), false);
        }
        var show = active && AppSettings.Current.BarShown("rec");
        UpdateRecVisibility(show);
    }

    static string FormatElapsed(double seconds)
    {
        var total = (int)Math.Max(0, Math.Floor(seconds));
        return $"{total / 60:00}:{total % 60:00}";
    }

    void ShowRecTime(string text, bool saving)
    {
        if (!string.Equals(_recTime.Text, text, StringComparison.Ordinal)) _recTime.Text = text;
        // 保存中：静止的灰字；录制中：红点 + 白字，红点在呼吸
        _recDot.Visibility = saving ? Visibility.Collapsed : Visibility.Visible;
        _recTime.Foreground = saving ? RecMuted : _barIconBrush;
        _recTime.Margin = saving ? new Thickness(0, 0, 0, 0) : new Thickness(6, 0, 0, 0);
    }

    /// <summary>出现/消失都走 150ms 淡入淡出；已经在目标状态就不重播（每秒刷 elapsed 时不会闪）。</summary>
    void UpdateRecVisibility(bool show)
    {
        if (_recItem == null) return;
        if (show == _recShown && (show ? _recItem.Visibility == Visibility.Visible : _recItem.Visibility != Visibility.Visible))
            return;
        _recShown = show;
        var fade = new DoubleAnimation
        {
            To = show ? 1 : 0,
            Duration = TimeSpan.FromMilliseconds(150),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };
        if (show)
        {
            _recItem.Visibility = Visibility.Visible;
            StartRecBreath();
        }
        else
        {
            StopRecBreath();
            fade.Completed += (_, _) =>
            {
                if (!_recShown) _recItem.Visibility = Visibility.Collapsed;
            };
        }
        _recItem.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>红点呼吸：1.2 秒一个来回，最暗 0.6（再暗就看不出"红"了）。</summary>
    void StartRecBreath()
    {
        if (_recBreath != null) return;
        var breath = new DoubleAnimation
        {
            From = 1, To = 0.6,
            Duration = TimeSpan.FromMilliseconds(600),
            AutoReverse = true,
            RepeatBehavior = RepeatBehavior.Forever,
        };
        _recBreath = new Storyboard();
        _recBreath.Children.Add(breath);
        Storyboard.SetTarget(breath, _recDot);
        Storyboard.SetTargetProperty(breath, new PropertyPath(OpacityProperty));
        _recBreath.Begin();
    }

    void StopRecBreath()
    {
        if (_recBreath == null) return;
        _recBreath.Stop();
        _recBreath = null;
        _recDot.BeginAnimation(OpacityProperty, null);
        _recDot.Opacity = 1;
    }

    void ApplyBarVisibility()
    {
        if (_toggleItems.Count == 0) return;
        var cfg = AppSettings.Current;
        var dockRunning = Application.Current?.MainWindow is DockWindow;
        foreach (var (key, item) in _toggleItems)
        {
            if (item == null) continue;
            // 录制项自己管显隐（红点是"只在录制时出现"，而且要走淡入淡出），这里只把它重新算一遍
            if (key == "rec") { ApplyRecorderState(); continue; }
            var show = cfg.BarShown(key);
            // 电池：笔记本才有这项；台式机（无电池）无论设置开没开都不显示。
            // 也不跟「极简菜单栏」走——那是默认开着的，跟着藏了笔记本用户开机就看不到电量。
            if (key == "battery") show = show && BatteryInfo.TryGet()?.HasBattery == true;
            if (cfg.SlimBar && key is "apps" or "bt" or "stage" or "taskbar" or "vol") show = false;
            if (key == "taskbar" && !dockRunning) show = false;
            if (key == "stage" && !dockRunning) show = false;
            // 底部模式（顶栏让到右下角、和 Dock 同一行）：砍掉后台应用那排小图标，
            // 给 Dock 让出宽度（用户 12-05 选的方案）。九宫格按钮不在 _toggleItems 里，照样能开面板。
            if (key == "apps" && _bottomMode) show = false;
            item.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }
        // 宽度是 SizeToContent：显隐之后要重新贴右边，顺便把新坐标写日志（自检要点顶栏图标）
        if (_mode != BarMode.FullBar)
            Dispatcher.BeginInvoke(new Action(() => { AlignBar(); LogBarLayout(); }), DispatcherPriority.Loaded);
        else
            Dispatcher.BeginInvoke(new Action(LogBarLayout), DispatcherPriority.Loaded);
    }

    /// <summary>设置中心改了顶栏相关设置：重排一遍就行，别整条重建（会闪）。</summary>
    /// <summary>录屏软件的状态变了（管道在后台线程触发）：切回 UI 线程刷红点。</summary>
    void OnScreenRecorderChanged()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try { ApplyRecorderState(); }
            catch (Exception ex) { RunLog.AppendFly("menubar: apply recorder state failed " + ex.Message); }
        }));
    }

    void OnSettingsChanged()
    {
        // 设置里增删了顶栏快捷应用：立刻重画那排小图标（其余设置变化不重建，避免打断闪动动画）
        try
        {
            if (_appIconsPanel != null &&
                !string.Equals(_quickAppsSig, string.Join("\n", AppSettings.Current.BarQuickApps), StringComparison.Ordinal))
                RebuildAppIcons();
        }
        catch (Exception ex) { RunLog.AppendFly("menubar: rebuild app icons failed " + ex.Message); }

        try { ApplyBarVisibility(); }
        catch (Exception ex) { RunLog.AppendFly("menubar: apply bar visibility failed " + ex.Message); }

        // 设置里改了底座背景（dark/light/graphite/图片）或透明度：底部模式的顶栏要立刻跟着重刷，
        // 不然用户换完配色回到全屏，右下角还是旧颜色。宽度可能变（图标/分隔线没变时不会），重排一次。
        try
        {
            if (!_bottomMode || !IsLoaded) return;
            ApplyBarLook();
            UpdateLayout();
            AlignBar();
        }
        catch (Exception ex) { RunLog.AppendFly("menubar: bottom bar recolor failed " + ex.Message); }
    }

    /// <summary>
    /// 自检用：把顶栏每一项在屏幕上的中心点写进日志（物理像素）。
    /// 顶栏这些图标没有文字、又是 Border，自动化脚本没法按名字找，只能按这条日志点。
    /// </summary>
    void LogBarLayout()
    {
        try
        {
            var parts = new List<string>();
            foreach (var (key, item) in _toggleItems)
            {
                if (item == null || item.Visibility != Visibility.Visible || item.ActualWidth <= 0) continue;
                parts.Add($"{key}={CenterPx(item)}");
            }
            // 后台应用那排小图标各自对应哪个 exe，也一起写出来（点它就该打开那个应用）
            var i = 0;
            foreach (var child in _appIconsPanel.Children.OfType<FrameworkElement>())
            {
                if (child.ActualWidth <= 0) continue;
                var tip = child.ToolTip as string ?? "";
                parts.Add($"app{i++}={CenterPx(child)}{(string.IsNullOrEmpty(tip) ? "" : ":" + tip.Replace(' ', '_'))}");
            }
            RunLog.AppendFly("menubar: layout " + string.Join(" ", parts));
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("menubar: layout log failed " + ex.Message);
        }
    }

    static string CenterPx(FrameworkElement el)
    {
        try
        {
            var p = el.PointToScreen(new Point(el.ActualWidth / 2, el.ActualHeight / 2));
            return $"{(int)Math.Round(p.X)},{(int)Math.Round(p.Y)}";
        }
        catch
        {
            return "0,0";
        }
    }

    void UpdateClock()
    {
        UpdateTaskbarToggle();
        UpdateStageToggle();
        if (++_batteryTick % 15 == 1) UpdateBattery();
        var t = DateTime.Now;
        // 用户要求：星期前面也带日期，如「11月30日 周日 20:57」
        _clock.Text = t.ToString("M月d日") + " " + WeekName(t) + " " + t.ToString("HH:mm");
    }

    void UpdateVolumeIcon()
    {
        _volIcon.Data = Geometry.Parse(_volume <= 0 ? GVolMute : _volume < 34 ? GSpeaker : _volume < 67 ? GVolMid : GVolHigh);
    }

    /// <summary>
    /// 刷新电量项：没电池整项藏起来（台式机），有电池则填百分比、填充宽度与颜色，
    /// 并把「充电中 / 还剩约 N 分钟」写进悬停提示。15 秒由 UpdateClock 节流调用一次，
    /// 另在配色切换（ApplyBarIcons）时立刻重刷。
    /// </summary>
    void UpdateBattery()
    {
        if (_batteryText == null || _batteryFill == null || _batteryShell == null || _batteryNub == null) return;
        var info = BatteryInfo.TryGet();
        if (info is null || !info.HasBattery)
        {
            _batteryItem.Visibility = Visibility.Collapsed;
            if (!_batteryLogged)
            {
                _batteryLogged = true;
                RunLog.AppendFly($"battery: hasBattery=false settingShown={AppSettings.Current.BarShown("battery")}");
            }
            return;
        }
        if (!_batteryLogged)
        {
            _batteryLogged = true;
            RunLog.AppendFly($"battery: hasBattery=true percent={info.Percent} charging={info.Charging} onAc={info.OnAc}");
        }
        _batteryText.Text = info.Percent + "%";
        _batteryText.Foreground = _barIconBrush;
        _batteryShell.BorderBrush = _barIconBrush;
        _batteryNub.Background = _barIconBrush;
        _batteryFill.Width = 17 * info.Percent / 100.0;
        _batteryFill.Background = info.Charging
            ? Frozen(0xFF, 0x30, 0xD1, 0x58)
            : info.Percent <= 20 ? Frozen(0xFF, 0xFF, 0x45, 0x3A) : _barIconBrush;
        var state = info.Charging ? "充电中" : info.OnAc ? "已接通电源" : "使用电池供电";
        var left = info.SecondsRemaining >= 0 && !info.Charging
            ? $"，约剩 {(int)Math.Round(info.SecondsRemaining / 60.0)} 分钟" : "";
        _batteryItem.ToolTip = $"电池 {info.Percent}% · {state}{left}（点击打开系统电源设置）";
        System.Windows.Automation.AutomationProperties.SetName(_batteryItem, $"电池电量 {info.Percent}% {state}");
        if (AppSettings.Current.BarShown("battery")) _batteryItem.Visibility = Visibility.Visible;
    }

    void OpenBatterySettings()
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("ms-settings:batterysaver") { UseShellExecute = true });
        }
        catch (Exception ex) { RunLog.AppendFly("battery: open settings failed " + ex.GetType().Name); }
    }

    /// <summary>
    /// 顶栏输入法图标，只画图标、不显示名字：
    ///   中文模式 → 当前输入法自己的图标（微信 wetype_tip.dll / 微软拼音 ResourceDll.dll）
    ///   英文模式 → 「A」
    ///   取不到图标 → 退化成「中」字形，绝不留空白。
    ///
    /// 这里只读采样器的最新快照、只做 UI 更新，**不发任何 COM / 注册表 / 跨进程调用**：
    /// 真正的读取在 ImeSampler 的后台线程上（原因见那个类的注释，这是"切了不变"的根因）。
    /// </summary>
    void RefreshImeLabel()
    {
        var s = _sampler.Latest;
        if (s == null) return;

        _lastQueryHr = s.Hr;
        _lastQueryMs = s.Ms;
        if (s.Name.Length == 0)
        {
            // 读不到就保留上一次的图标（别把顶栏清空），但要记下来
            _imeFailStreak++;
            if (_imeFailStreak <= 2 || _imeFailStreak % 20 == 0)
                RunLog.AppendFly($"menubar: tsf ime null hr=0x{s.Hr:X8} streak={_imeFailStreak} ms={s.Ms}");
        }
        else
        {
            _imeFailStreak = 0;
            _lastImeName = s.Name;
            _imeName = s.Name;
            _lastIconFile = s.IconFile;
            _lastIconIndex = s.IconIndex;
            _lastImeIsChinese = ImeProfiles.IsChineseLang(s.LangId);

            var modeText = s.ChineseMode.HasValue ? (s.ChineseMode.Value ? "中" : "英") : "-";
            var sig = $"{s.Name}|{s.LangId:X4}|{s.IconFile}#{s.IconIndex}|{modeText}";
            if (sig != _lastImeSignature)
            {
                _lastImeSignature = sig;
                RunLog.AppendFly($"menubar: ime active={s.Name} source={s.Source} lang=0x{s.LangId:X4} " +
                                 $"icon={(s.IconFile ?? "-")}#{s.IconIndex} " +
                                 $"anchor={(s.Anchor == IntPtr.Zero ? "none" : "0x" + s.Anchor.ToInt64().ToString("X"))} " +
                                 $"mode={modeText} ms={s.Ms}");
                // 控制中心里那张「输入法」卡片写着名字+中英，换了要跟着变（原来开着面板一动不动）
                if (_panel != null && _panelKind == PanelKind.ControlCenter) RefreshPanel();
            }
        }

        var now = DateTime.UtcNow;
        if (now >= _nextImeHb)
        {
            _nextImeHb = now.AddSeconds(60);
            RunLog.AppendFly($"[IME-HB] name={_lastImeName} chinese={_lastImeIsChinese} hr=0x{_lastQueryHr:X8} " +
                             $"ms={_lastQueryMs} failStreak={_imeFailStreak} handles={Process.GetCurrentProcess().HandleCount}");
        }

        // 顶栏图标只按「输入法类型」画：中文输入法 → 它自己的图标；英文键盘布局 → A。
        //
        // 中/英模式（按 Shift）不再决定图标 —— 实测同一台机器不同窗口读数并不一致
        // （日志里 anchor=0x171066 恒为英、anchor=0x1080D86 恒为中），部分 Electron/Chrome 窗口的
        // IMC_GETOPENSTATUS 恒返回 0，据此画 A 会让中文输入法"卡在 A、怎么切都回不来"。
        // 中英状态改在 ToolTip 和输入法面板里显示，顶栏只表达"现在是哪个输入法"。
        _lastImeModeText = s.ChineseMode.HasValue ? (s.ChineseMode.Value ? "中" : "英") : "-";
        var vis = ApplyImeVisual(_lastImeIsChinese);
        if (vis != _lastImeVisual)
        {
            _lastImeVisual = vis;
            RunLog.AppendFly($"menubar: ime visual {vis}");
        }
    }

    /// <summary>按中/英状态决定顶栏画什么：真图标 / 「A」/ 回退字形。宽度固定 16，切换不抖。</summary>
    /// <returns>实际画出来的东西（"icon:文件#n" / "glyph:X"），状态变化时写日志用。</returns>
    string ApplyImeVisual(bool chinese)
    {
        var badge = chinese ? "中" : "英";
        // ToolTip 写清"哪个输入法 + 当前中/英模式"（顶栏图标不再表示中英，避免误显示成 A）
        var modeText = _lastImeModeText is "中" or "英" ? _lastImeModeText : "";
        _imeBadge = modeText.Length > 0 ? modeText : badge;
        if (_imeItem != null)
        {
            var name = _lastImeName is { Length: > 0 } n ? n : "输入法";
            _imeItem.ToolTip = modeText.Length > 0 ? name + " · " + modeText : name;
        }

        var icon = chinese ? LoadImeIcon(_lastIconFile, _lastIconIndex) : null;
        if (icon != null)
        {
            if (!ReferenceEquals(_imeImage.Source, icon)) _imeImage.Source = icon;
            if (_imeImage.Visibility != Visibility.Visible) _imeImage.Visibility = Visibility.Visible;
            if (_imeGlyph.Visibility != Visibility.Collapsed) _imeGlyph.Visibility = Visibility.Collapsed;
            return "icon:" + _lastIconFile + "#" + _lastIconIndex;
        }

        // 英文模式，或中文但取不到图标：字形兜底
        var glyph = chinese ? "中" : "A";
        if (_imeGlyph.Text != glyph) _imeGlyph.Text = glyph;
        if (_imeImage.Visibility != Visibility.Collapsed) _imeImage.Visibility = Visibility.Collapsed;
        if (_imeGlyph.Visibility != Visibility.Visible) _imeGlyph.Visibility = Visibility.Visible;
        return "glyph:" + glyph;
    }

    /// <summary>
    /// 最后一个「不是 MacDock 自己」的前台窗口；拿不到就返回 0（让调用方改用 TSF 判断语言）。
    /// 绝不能退回读 MacDock 自己的窗口：本进程窗口的 IME 上下文永远是英文模式，
    /// 顶栏会被钉死在「A」。实测 Win11 上 `Progman` 窗口根本不存在，之前的兜底等于没兜。
    /// </summary>
    IntPtr TrackUserForeground()
    {
        var fg = SystemState.ForegroundWindow();
        if (fg != IntPtr.Zero)
        {
            Native.GetWindowThreadProcessId(fg, out var pid);
            if (pid != 0 && pid != (uint)Environment.ProcessId) _userForeground = fg;
        }
        if (_userForeground != IntPtr.Zero)
        {
            Native.GetWindowThreadProcessId(_userForeground, out var p2);
            if (p2 == 0 || p2 == (uint)Environment.ProcessId) _userForeground = IntPtr.Zero;
        }
        return _userForeground;
    }

    /// <summary>按 (dll, 资源序号) 取输入法图标并缓存；取不到返回 null，由字形兜底。</summary>
    ImageSource? LoadImeIcon(string? file, int index)
    {
        if (string.IsNullOrEmpty(file) || index < 0) return null;
        var key = file + "#" + index;
        if (_imeIconCache.TryGetValue(key, out var cached)) return cached;

        ImageSource? src = null;
        var large = new IntPtr[1];
        var small = new IntPtr[1];
        try
        {
            if (ExtractIconEx(file!, index, large, small, 1) > 0)
            {
                var h = large[0] != IntPtr.Zero ? large[0] : small[0];
                if (h != IntPtr.Zero)
                {
                    // 先转成 WPF 位图，最后再销毁 HICON
                    src = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(
                        h, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                    src.Freeze();
                }
            }
        }
        catch { /* 图标坏了就回退字形，不影响其它功能 */ }
        finally
        {
            if (large[0] != IntPtr.Zero) DestroyIcon(large[0]);
            if (small[0] != IntPtr.Zero && small[0] != large[0]) DestroyIcon(small[0]);
        }

        _imeIconCache[key] = src;
        return src;
    }

    /// <summary>启动时对齐真实蓝牙状态；失败就保持默认，不影响其他功能。</summary>
    async Task SyncBluetoothAsync()
    {
        var state = await SystemState.GetBluetoothAsync();
        if (state == null) return;
        _btOn = state.Value;
        _btIcon.Opacity = _btOn ? 1 : 0.45;
        if (_panel != null && _panelKind == PanelKind.Bluetooth) RefreshPanel();
        RunLog.AppendFly($"menubar: bluetooth state={_btOn}");
    }

    // ---------------- WiFi ----------------

    bool WifiEnabled => _wifiOn != false;

    /// <summary>启动时对齐真实 WiFi 状态（无线电开关 + 当前连着的网络）。</summary>
    async Task SyncWifiAsync()
    {
        try
        {
            var st = await SystemState.ReadWifiStateAsync();
            _wifiState = st;
            _wifiOn = st.RadioOn;
            UpdateWifiVisuals();
            RunLog.AppendFly($"menubar: wifi radio={st.RadioOn} connected={st.Connected} ssid=[{st.Ssid}] signal={st.Signal}");
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"menubar: wifi state fail {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>WiFi 图标颜色：顶栏/面板统一用 90% 白；已连接那一行用强调蓝。</summary>
    static readonly Color WifiIconColor = Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF);
    static readonly Color WifiIconAccent = Color.FromArgb(0xF2, 0x0A, 0x84, 0xFF);

    /// <summary>macOS 风格 WiFi 图标控件（底部扇面 + 三条弧；level=-1 为关闭带斜杠）。</summary>
    static Image WifiIconImage(int level, double size, Color color) => new()
    {
        Width = size,
        Height = size,
        Stretch = Stretch.Uniform,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
        IsHitTestVisible = false,
        Source = WifiIcon.CreateImage(level, color),
    };

    /// <summary>当前该显示的档位：关闭 -1，否则按信号百分比分 0~3 档。</summary>
    int WifiIconLevel => !WifiEnabled ? -1 : WifiIcon.LevelFromPercent(CurrentWifiSignal);

    void UpdateWifiVisuals()
    {
        if (_wifiIcon == null) return;
        _wifiIcon.Source = WifiIcon.CreateImage(WifiIconLevel, _wifiIconColor);
    }

    /// <summary>该显示的信号值：连着用真实强度；开着但没连给 1 档；关掉就是 0。</summary>
    int CurrentWifiSignal =>
        !WifiEnabled ? 0 : _wifiState is { Connected: true } s ? s.Signal : 30;

    /// <summary>控制中心 WiFi 卡片的副标题。</summary>
    string WifiSummary()
    {
        if (_wifiOn == false) return "已关闭";
        if (_wifiState is { Connected: true }) return $"{_wifiState.Ssid} · 信号 {_wifiState.Signal}%";
        return _wifiOn == null ? "没有无线网卡" : "未连接";
    }

    /// <summary>打开 WiFi 面板时现读状态与可见网络（netsh 一次 100~300ms，放后台）。</summary>
    async Task LoadWifiForPanelAsync(bool rescan = true)
    {
        try
        {
            var st = await SystemState.ReadWifiStateAsync();
            _wifiState = st;
            _wifiOn = st.RadioOn;
            UpdateWifiVisuals();

            if (st.RadioOn == false)
            {
                _wifiNetworks = new List<SystemState.WifiNetwork>();
                if (_panel != null && _panelKind == PanelKind.Wifi) RefreshPanel();
                RunLog.AppendFly("menubar: wifi panel radio=False");
                return;
            }

            // ① 先用系统缓存立刻出列表：Windows 后台一直在扫，缓存通常就是最新的十几个网络，
            //    这样点开面板就是"秒出"。以前一进来就 WlanScan，反而把缓存冲掉、要等好几秒。
            _wifiNetworks = await SystemState.ReadWifiNetworksAsync();
            if (_panel != null && _panelKind == PanelKind.Wifi) RefreshPanel();

            // ② 缓存里几乎没有网络（刚开机 / 刚打开无线电）才真扫一次，边扫边补；点"刷新"时强制扫。
            if (rescan && _wifiNetworks.Count <= 1)
            {
                await SystemState.TriggerWifiScanAsync();
                for (var i = 0; i < 6; i++)
                {
                    await Task.Delay(800);
                    var nets = await SystemState.ReadWifiNetworksAsync();
                    if (nets.Count <= _wifiNetworks.Count) continue;
                    _wifiNetworks = nets;
                    if (_panel != null && _panelKind == PanelKind.Wifi) RefreshPanel();
                }
            }

            RunLog.AppendFly($"menubar: wifi panel radio={st.RadioOn} connected={st.Connected} networks={_wifiNetworks.Count}");
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"menubar: wifi panel fail {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>
    /// 点列表里的网络连过去（左键直接连，右键菜单也是这个入口）。
    /// 没有配置文件的新网络需要密码，我们代填不了——给明确提示并拉起系统网络面板。
    /// </summary>
    async Task ConnectFromWifiPanelAsync(string ssid)
    {
        _wifiHint = $"正在连接「{ssid}」…";
        RefreshPanel();

        var ok = await SystemState.ConnectWifiAsync(ssid);
        if (!ok)
        {
            RunLog.AppendFly($"menubar: wifi connect {ssid} -> no profile, open system flyout");
            _wifiHint = $"「{ssid}」需要输入密码，已打开系统网络面板";
            RefreshPanel();
            try { Process.Start(new ProcessStartInfo("ms-availablenetworks:") { UseShellExecute = true }); } catch { }
            return;
        }

        await Task.Delay(2500);      // 等系统完成关联
        await LoadWifiForPanelAsync();
        _wifiHint = _wifiState is { Connected: true } s && string.Equals(s.Ssid, ssid, StringComparison.OrdinalIgnoreCase)
            ? $"已连接到「{ssid}」"
            : $"已请求连接「{ssid}」，若没连上请检查密码或信号";
        RefreshPanel();
    }

    static Style? _ctxMenuStyle, _ctxMenuItemStyle;

    /// <summary>
    /// 右键菜单样式：WPF 默认 ContextMenu 是浅灰底 + 左侧一块空白图标列，铺在深色面板上很丑。
    /// 这里换成与面板同套配色的深色圆角卡片，菜单项 hover 用半透明白。
    /// Style 有线程亲和性，只在 UI 线程构建菜单时创建并缓存。
    /// </summary>
    static (Style? Menu, Style? Item) ContextMenuStyles()
    {
        if (_ctxMenuStyle != null && _ctxMenuItemStyle != null) return (_ctxMenuStyle, _ctxMenuItemStyle);

        const string menuXaml = @"
<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
       xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
       TargetType='ContextMenu'>" + @"
  <Setter Property='OverridesDefaultStyle' Value='True'/>
  <Setter Property='SnapsToDevicePixels' Value='True'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='ContextMenu'>
        <Border Background='#F22B2B31' BorderBrush='#33FFFFFF' BorderThickness='1' CornerRadius='10' Padding='4'>
          <StackPanel IsItemsHost='True'/>
        </Border>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>";

        const string itemXaml = @"
<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
       xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
       TargetType='MenuItem'>
  <Setter Property='OverridesDefaultStyle' Value='True'/>
  <Setter Property='Foreground' Value='#F2FFFFFF'/>
  <Setter Property='FontSize' Value='12'/>
  <Setter Property='FontFamily' Value='Microsoft YaHei UI, Segoe UI'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='MenuItem'>
        <Border x:Name='Bd' Background='Transparent' CornerRadius='6' Padding='10,6' Margin='0,1'>
          <ContentPresenter ContentSource='Header' VerticalAlignment='Center'/>
        </Border>
        <ControlTemplate.Triggers>
          <Trigger Property='IsHighlighted' Value='True'>
            <Setter TargetName='Bd' Property='Background' Value='#24FFFFFF'/>
          </Trigger>
          <Trigger Property='IsEnabled' Value='False'>
            <Setter Property='Foreground' Value='#66FFFFFF'/>
          </Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>";

        try
        {
            _ctxMenuStyle = (Style)System.Windows.Markup.XamlReader.Parse(menuXaml);
            _ctxMenuItemStyle = (Style)System.Windows.Markup.XamlReader.Parse(itemXaml);
        }
        catch (Exception ex)
        {
            // 样式挂掉也不能让面板构建失败（之前 x:Name 少了 xmlns:x 就整块面板都渲染不出来）
            RunLog.AppendFly($"menubar: wifi menu style fail {ex.GetType().Name}: {ex.Message}");
            _ctxMenuStyle = null;
            _ctxMenuItemStyle = null;
        }
        return (_ctxMenuStyle, _ctxMenuItemStyle);
    }

    /// <summary>网络右键菜单：连接 / 断开 / 网络设置（和 Windows 网络图标的右键体验一致）。</summary>
    ContextMenu BuildWifiMenu(string ssid, bool isCurrent)
    {
        var (menuStyle, itemStyle) = ContextMenuStyles();
        var menu = new ContextMenu { Style = menuStyle };

        MenuItem Make(string header, bool enabled = true)
        {
            var mi = new MenuItem { Header = header, Style = itemStyle, IsEnabled = enabled };
            menu.Items.Add(mi);
            return mi;
        }

        var connect = Make(isCurrent ? "已连接" : "连接", !isCurrent);
        connect.Click += async (_, _) => await ConnectFromWifiPanelAsync(ssid);
        menu.Opened += (_, _) => RunLog.AppendFly($"menubar: wifi menu open for {ssid} current={isCurrent}");

        var disconnect = Make("断开", isCurrent);
        disconnect.Click += async (_, _) =>
        {
            await SystemState.DisconnectWifiAsync();
            await Task.Delay(1200);
            await LoadWifiForPanelAsync();
            _wifiHint = $"已断开「{ssid}」";
            RefreshPanel();
        };

        Make("", false).Visibility = Visibility.Collapsed;
        var settings = Make("网络设置…");
        settings.Click += (_, _) =>
        {
            Process.Start(new ProcessStartInfo("ms-settings:network-wifi") { UseShellExecute = true });
            ClosePanel();
        };
        return menu;
    }

    void OnNotificationChanged()
    {
        if (!Dispatcher.HasShutdownStarted)
            Dispatcher.BeginInvoke(new Action(() => _ = LoadNotificationsAsync()));
    }

    async Task LoadNotificationsAsync(bool requestAccess = false)
    {
        if (_notifClosed || _notifLoading || _notifClearing) return;
        _notifLoading = true;
        int revision = _notifRevision;
        try
        {
            if (requestAccess) await NotificationService.EnsureAccessAsync();
            var (groups, platform, error, accessLost) = await NotificationService.ReadAsync();
            if (_notifClosed || _notifClearing || revision != _notifRevision) return;
            bool wasReady = _notifAllowed;
            if (error != null)
            {
                string message = NotificationService.HasIdentity() ? error : $"缺少应用包标识 · {error}";
                bool changed = message != _notifState;
                _notifState = message;
                _notifAllowed = false;
                _notifSeeded = false;
                BannerSuppressor.RestoreAll();
                if (changed)
                {
                    RunLog.AppendFly("notif: " + message);
                    // 明确撤销访问才清除历史内容。服务超时保留上次成功快照，并禁止对旧 ID 执行操作。
                    if (accessLost)
                    {
                        _notifs.Clear();
                        _pendingRemovals.Clear();
                        _notifAckIds.Clear();
                        _seenNotifIds.Clear();
                        _removeFailed = false;
                        _notifFingerprint = "";
                        PushNotifBadges();
                        if (_notifDot != null) _notifDot.Visibility = Visibility.Collapsed;
                    }
                    if (_panelKind is PanelKind.Notification or PanelKind.ControlCenter) RefreshPanel();
                }
                return;
            }

            _lastNotifRead = DateTime.Now;
            _notifAllowed = true;
            _notifState = "";
            NotificationService.StartWatching();
            if (!wasReady) RunLog.AppendFly($"notif: read ok identity={NotificationService.HasIdentity()} platform={platform}");
            // 以系统回读为准。删除请求返回成功也可能没有实际生效。
            bool verifying = _removeFailed || _pendingRemovals.Count != 0;
            bool failed = _removeFailed || _pendingRemovals.Overlaps(groups.SelectMany(g => g.Items).Select(i => i.Key));
            _pendingRemovals.Clear();
            _removeFailed = false;
            ApplyNotifGroups(groups, platform, !wasReady || verifying);
            if (failed && _panelKind == PanelKind.Notification) ShowNotifHint("部分通知未能清除，请稍后重试");
            if (!wasReady && _panelKind == PanelKind.ControlCenter) RefreshPanel();
        }
        finally
        {
            _notifLoading = false;
            if (!_notifClosed && !_notifClearing && revision != _notifRevision)
                _ = LoadNotificationsAsync();
            if (_notifTimer != null)
            {
                var seconds = !_notifAllowed ? 60 : _panel != null && _panelKind == PanelKind.Notification ? 3 : 12;
                var want = TimeSpan.FromSeconds(seconds);
                if (_notifTimer.Interval != want) _notifTimer.Interval = want;
            }
        }
    }

    void ApplyNotifGroups(List<NotifGroup> groups, int platform, bool force)
    {
        // 把「展开/收起」搬过来：Fetch 每次生成新对象，不搬的话用户点头部展开后，
        // 下一次轮询就把它打回收起态 —— 表现就是"点了没反应"。
        foreach (var g in groups)
        {
            var old = _notifs.FirstOrDefault(x => x.Key == g.Key);
            if (old != null) g.Expanded = old.Expanded;
        }

        // 开着「只用 MacDock 横幅」时，新应用的注册表项在它第一条通知后才出现：每次读到通知就补一遍
        BannerSuppressor.Sync();

        // ---- 新到的通知：记下来，稍后弹 macOS 风格的毛玻璃横幅 ----
        var fresh = new List<(NotifGroup Group, NotifItem Item)>();
        if (_notifSeeded)
        {
            foreach (var g in groups)
                foreach (var it in g.Items)
                    if (it.Id != 0 && !_seenNotifIds.Contains(it.Key))
                        fresh.Add((g, it));
        }
        _seenNotifIds.Clear();
        foreach (var g in groups)
            foreach (var it in g.Items)
                if (it.Id != 0) _seenNotifIds.Add(it.Key);
        _notifAckIds.IntersectWith(_seenNotifIds);
        _notifSeeded = true;

        // 数据没变就不重建 UI：频繁重建会让面板闪烁，还会丢掉 hover / 滚动位置
        var fp = NotifFingerprint(groups);
        var changed = force || fp != _notifFingerprint;
        var before = _notifs.Sum(g => g.Items.Count);
        _notifFingerprint = fp;
        // 没有可见变化时保留事件闭包持有的对象，展开操作才能命中当前分组。
        if (changed)
        {
            _notifs.Clear();
            _notifs.AddRange(groups);
        }

        var panelOpen = _panel != null && _panelKind == PanelKind.Notification;

        // 横幅：只有面板没开着时才弹（正看着通知中心就别糊一脸），一次最多两条
        // groups 已经按时间排成新的在前，fresh 顺着遍历就是新的在前；这里先按时间正序排回来，
        // TakeLast(2) 才是「最新的两条、先弹旧的后弹新的」，否则会弹成最旧的两条。
        if (!panelOpen)
            foreach (var (g, it) in fresh.OrderBy(f => f.Item.CreatedAt).TakeLast(2))
                ShowBannerFor(g, it);

        // 系统通知也让 Dock 图标跳一下（用户要求：和"来新消息"一样）；同一应用来多条只跳一轮
        if (fresh.Count > 0 && Application.Current?.MainWindow is DockWindow dockBounce)
            foreach (var g in fresh.Select(f => f.Group).Distinct())
                dockBounce.BounceForApp(g.App, ExeForNotifGroup(g), FindWindowByTitle(g.App));

        // Dock 角标跟着更新：有系统通知的应用亮红色计数（哪怕面板没开、UI 没重建）
        PushNotifBadges();

        if (!changed) return;

        // 面板没开着的时候来了新通知：时钟旁亮一个小蓝点，别让人以为"通知中心是死的"
        var after = groups.Sum(g => g.Items.Count);
        if (!panelOpen && _notifDot != null)
        {
            if (after == 0) _notifDot.Visibility = Visibility.Collapsed;
            else if (fresh.Count != 0 || after > before) _notifDot.Visibility = Visibility.Visible;
        }

        if (panelOpen && !_notifClearing) RefreshPanel();   // 清除动画播着的时候别重建，否则动画被掐断
        RunLog.AppendFly($"menubar: notifications platform={platform} groups={groups.Count} items={after} fresh={fresh.Count}");
    }

    /// <summary>
    /// 把「每个应用各有几条没看过的系统通知」推给 Dock 角标（全量覆盖，重复调用安全）。
    /// 拿不到对应 Dock 图标（应用没开 / 不在 Dock 上）就不推 —— 但通知中心照常显示。
    /// </summary>
    void PushNotifBadges()
    {
        if (Application.Current?.MainWindow is not DockWindow dock) return;
        var items = new List<(string App, string? Exe, IntPtr Hwnd, int Count)>();
        foreach (var g in _notifs)
        {
            var unread = g.Items.Count(i => i.Id == 0 || !_notifAckIds.Contains(i.Key));
            if (unread <= 0) continue;
            items.Add((g.App, ExeForNotifGroup(g), FindWindowByTitle(g.App), unread));
        }
        dock.SyncNotifBadges(items);
    }

    /// <summary>通知组 → exe：Win32 应用的 AUMID 常常就是 exe 全路径，能直接用；UWP 的 AUMID 不是，交给窗口/名字匹配。</summary>
    static string? ExeForNotifGroup(NotifGroup g)
    {
        foreach (var it in g.Items)
        {
            var aumid = it.Aumid;
            if (string.IsNullOrWhiteSpace(aumid)) continue;
            if (aumid.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && aumid.Contains(":\\")) return aumid;
        }
        return null;
    }

    /// <summary>点过这条通知（面板里点卡片、或从 Dock 打开过来源应用）：角标不再算它。</summary>
    void AckOneNotif(NotifItem it)
    {
        if (it.Id == 0) return;
        if (!_notifAckIds.Add(it.Key)) return;
        PushNotifBadges();
    }

    /// <summary>从 Dock 打开某个应用 = 看过它的通知：把该应用现有通知都标成已读，角标随之熄灭。</summary>
    void AckNotifsFor(string? exe, string? appName, IntPtr hwnd)
    {
        var hit = 0;
        foreach (var g in _notifs)
        {
            if (!GroupMatchesApp(g, exe, appName, hwnd)) continue;
            foreach (var it in g.Items)
                if (it.Id != 0 && _notifAckIds.Add(it.Key)) hit++;
        }
        if (hit > 0) RunLog.AppendFly($"menubar: notif ack {hit} exe={exe} app={appName}");
        PushNotifBadges();
    }

    /// <summary>通知组和"用户刚打开的那个应用"是不是同一个：exe 名 / 应用名 / 窗口句柄三选一命中即可。</summary>
    static bool GroupMatchesApp(NotifGroup g, string? exe, string? appName, IntPtr hwnd)
    {
        if (hwnd != IntPtr.Zero && FindWindowByTitle(g.App) == hwnd) return true;
        if (!string.IsNullOrWhiteSpace(exe))
        {
            var stem = System.IO.Path.GetFileNameWithoutExtension(exe);
            if (!string.IsNullOrWhiteSpace(stem) &&
                (g.App.Contains(stem, StringComparison.OrdinalIgnoreCase) ||
                 stem.Contains(g.App, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        if (!string.IsNullOrWhiteSpace(appName) &&
            (g.App.Contains(appName, StringComparison.OrdinalIgnoreCase) ||
             appName.Contains(g.App, StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    /// <summary>一条通知 → 一个 macOS 风格横幅（毛玻璃，点正文跳到来源应用）。</summary>
    void ShowBannerFor(NotifGroup g, NotifItem it)
    {
        var aumid = it.Aumid;
        var id = it.Id;
        NotificationBanner.Show(new BannerSpec
        {
            App = g.App,
            Title = it.Title,
            Body = it.Body,
            Meta = it.Time,
            Accent = ParseAccent(g.Color),
            Icon = NotifAppIcon(g.App),
            OnClick = () => ActivateNotifTarget(g.App, aumid, id),
        });
    }

    /// <summary>
    /// 横幅点和卡片点是同一件事：先按通知自己的点击目标跳，再退回 AUMID / 窗口。
    /// 横幅不属于面板，跳失败也没有地方显示提示，所以这里只写日志。
    /// </summary>
    void ActivateNotifTarget(string app, string aumid, uint id)
    {
        var target = NotificationStore.Read(id);
        if (target != null && NotificationService.ActivateWithTarget(aumid, target))
        {
            RunLog.AppendFly($"banner: activate ok(target) app={app} type={target.ActivationType} launch={target.Launch}");
            return;
        }
        if (!string.IsNullOrWhiteSpace(aumid) && NotificationService.ActivateApp(aumid))
        {
            RunLog.AppendFly($"banner: activate ok(uwp) app={app}");
            return;
        }
        var hwnd = FindWindowByTitle(app);
        if (hwnd != IntPtr.Zero)
        {
            RunLog.AppendFly($"banner: activate ok(window) app={app}");
            try { RunningApps.Activate(hwnd); } catch { /* 横幅已消失，失败只影响这一次 */ }
            return;
        }
        RunLog.AppendFly($"banner: activate failed app={app} aumid={aumid}");
    }

    static Color ParseAccent(string hex)
    {
        try
        {
            var c = (Color)ColorConverter.ConvertFromString(hex);
            return c;
        }
        catch { return Color.FromRgb(0x0A, 0x84, 0xFF); }
    }

    /// <summary>通知来源的图标：优先按名字匹配运行中的应用/托盘图标，匹配不到就让横幅画字母块。</summary>
    ImageSource? NotifAppIcon(string app)
    {
        try
        {
            // 名字完全一致优先，其次互相包含（"微信" ↔ "WeChat"这类拿不到，就退回字母块）
            (string Name, string Exe, IntPtr Hwnd)? picked = null;
            foreach (var a in _apps)
                if (string.Equals(a.Name, app, StringComparison.CurrentCultureIgnoreCase)) { picked = a; break; }
            if (picked == null)
                foreach (var a in _apps)
                    if (a.Name.Contains(app, StringComparison.CurrentCultureIgnoreCase) ||
                        app.Contains(a.Name, StringComparison.CurrentCultureIgnoreCase)) { picked = a; break; }

            if (picked is { Exe.Length: > 0 } hit) return CachedIcon(hit.Exe);

            var tray = _trays.FirstOrDefault(t => string.Equals(t.Name, app, StringComparison.CurrentCultureIgnoreCase));
            if (tray != null) return CachedIcon(tray.Exe);
        }
        catch { /* 图标拿不到就画字母块 */ }
        return null;
    }

    static string NotifFingerprint(List<NotifGroup> gs) =>
        string.Join("|", gs.Select(g => g.Key + "#" + g.App + "#" +
            string.Join(",", g.Items.Select(i => HashCode.Combine(i.Id, i.Title, i.Body, i.Time, i.CreatedAt)))));

    // ================= 面板调度 =================

    void OpenByName(string name)
    {
        switch (name)
        {
            case "cc": Toggle(PanelKind.ControlCenter); break;
            case "nc": Toggle(PanelKind.Notification); break;
            case "ime": Toggle(PanelKind.Ime); break;
            case "bt": Toggle(PanelKind.Bluetooth); break;
            case "wifi": Toggle(PanelKind.Wifi); break;
            case "sound": Toggle(PanelKind.Sound); break;
            case "apps": Toggle(PanelKind.Apps); break;
        }
    }

    void Toggle(PanelKind kind)
    {
        if (_panel != null && _panelKind == kind)
        {
            ClosePanel();
            return;
        }
        ShowPanel(kind);
    }

    void ShowPanel(PanelKind kind)
    {
        _prevForeground = SystemState.ForegroundWindow();
        if (kind == PanelKind.Notification)
        {
            _ = LoadNotificationsAsync();
            if (_notifDot != null) _notifDot.Visibility = Visibility.Collapsed;   // 看过了就熄灯
        }
        // 蓝牙面板要现读设备列表（不读就会显示"还没有配对过的设备"）
        if (kind == PanelKind.Bluetooth)
        {
            // 上一次连接/断开的结果不再清空：失败原因要留在面板上（带时间戳），关掉再打开也还能看到
            _ = LoadBluetoothForPanelAsync();
        }
        if (kind == PanelKind.Wifi) _ = LoadWifiForPanelAsync();
        if (kind == PanelKind.Apps) _ = RefreshTrayAsync();
        ClosePanel();
        _panelScrollOffset = 0;          // 新开面板从顶部开始
        var width = kind switch
        {
            PanelKind.ControlCenter => 308.0,
            PanelKind.Notification => 420.0,   // 12-02 用户要求：通知中心宽一点更舒服（原来 340 偏窄、纵向太长）
            PanelKind.Ime => 210.0,
            PanelKind.Bluetooth => 272.0,
            PanelKind.Sound => 286.0,
            PanelKind.Wifi => 292.0,
            _ => 300.0,
        };
        UIElement content = kind switch
        {
            PanelKind.ControlCenter => BuildControlCenter(),
            PanelKind.Notification => BuildNotificationCenter(),
            PanelKind.Ime => BuildImePanel(),
            PanelKind.Bluetooth => BuildBluetoothPanel(),
            PanelKind.Sound => BuildSoundPanel(),
            PanelKind.Wifi => BuildWifiPanel(),
            _ => BuildAppsPanel(),
        };

        if (kind == PanelKind.Apps) _appsExpanded = false;       // 每次打开都从折叠态开始
        var panel = new PopupPanel(width, WrapScroll(content, CapFor(kind)));
        panel.Closed += (_, _) => { if (ReferenceEquals(_panel, panel)) _panel = null; };
        _panel = panel;
        _panelKind = kind;

        var right = _mode switch { BarMode.Capsule => 12.0, BarMode.Plain => 10.0, _ => 10.0 };
        var top = _mode switch { BarMode.Capsule => 8 + 30 + 6.0, BarMode.Plain => 6 + 28 + 6.0, _ => 28 + 6.0 };
        // 底部模式：面板从顶栏**上沿往上**展开（底边贴顶栏），动画方向也跟着反过来
        if (_bottomMode)
        {
            var barTop = Top;                                    // 顶栏窗口顶边（DIP）
            var (bx, by) = PanelOriginBottom(kind, width, barTop);
            panel.ShowAt(bx, by, fromBottom: true);
            return;
        }
        var (px, py) = PanelOrigin(kind, width, right, top);
        panel.ShowAt(px, py);
    }

    /// <summary>
    /// 底部模式下面板的落点（DIP，**左上角**）：面板底边贴在顶栏上沿上方 8px，
    /// 水平方向贴屏幕右边（和顶栏右边缘对齐）；「后台应用」仍然以九宫格按钮为锚，水平居中于按钮。
    /// 面板高度由 PopupPanel 自己量（它要按可用高度决定要不要出滚动条），
    /// 所以这里返回的是「面板底边」而不是顶边 —— ShowAt(fromBottom) 会把底边对齐到这个 y。
    /// </summary>
    (double X, double BottomY) PanelOriginBottom(PanelKind kind, double width, double barTop)
    {
        var gap = 12.0;
        var x = ScreenWidthDip - width - gap;
        if (kind == PanelKind.Apps && _appsPanelButton is { IsLoaded: true } btn)
        {
            try
            {
                var dpi = PresentationSource.FromVisual(btn)?.CompositionTarget?.TransformToDevice.M11 ?? 1;
                if (dpi <= 0) dpi = 1;
                var tl = btn.PointToScreen(new Point(0, 0));
                var br = btn.PointToScreen(new Point(btn.ActualWidth, 0));
                var center = (tl.X + br.X) / 2 / dpi;
                x = center - width / 2;
            }
            catch { /* 取不到屏幕坐标就退回默认位置 */ }
        }
        x = Math.Max(8, Math.Min(x, ScreenWidthDip - width - 8));
        return (x, barTop - 8);
    }

    /// <summary>
    /// 面板最大内容高度：默认放到屏幕能容为止；三个"列表型"面板限高 —— 面板变矮，右边那条细滚动条
    /// 自然也跟着变短（用户 12-02 反馈：通知中心/WiFi 太长，滚动条太长）。
    /// </summary>
    double CapFor(PanelKind kind) => kind switch
    {
        PanelKind.Apps => AppsPanelMaxH,        // 后台应用：约 11 行
        PanelKind.Notification => 520,          // 通知中心：宽一点、短一点
        PanelKind.Wifi => 420,                  // WiFi 列表：约 6 行，再多就在面板内滚动
        _ => double.MaxValue,
    };

    /// <summary>
    /// 面板的落点（DIP）。默认贴屏幕右上角；「后台应用」以九宫格按钮为锚：水平居中于按钮、顶部贴在按钮下方
    /// （用户 12-02：面板要在那个图标的中间，不要只在最边上一个角对齐）。
    /// </summary>
    (double X, double Y) PanelOrigin(PanelKind kind, double width, double right, double top)
    {
        if (kind == PanelKind.Apps && _appsPanelButton is { IsLoaded: true } btn)
        {
            try
            {
                var dpi = PresentationSource.FromVisual(btn)?.CompositionTarget?.TransformToDevice.M11 ?? 1;
                if (dpi <= 0) dpi = 1;
                var tl = btn.PointToScreen(new Point(0, 0));
                var br = btn.PointToScreen(new Point(btn.ActualWidth, 0));
                var center = (tl.X + br.X) / 2 / dpi;        // 按钮中心（DIP）
                var x = center - width / 2;                  // 面板中心对齐按钮中心
                var y = tl.Y / dpi + btn.ActualHeight + 6;   // 贴在按钮下面
                x = Math.Max(8, Math.Min(x, SystemParameters.PrimaryScreenWidth - width - 8));
                return (x, y);
            }
            catch
            {
                // 取不到屏幕坐标就退回默认位置
            }
        }
        return (SystemParameters.PrimaryScreenWidth - width - right, top);
    }

    void ClosePanel()
    {
        var p = _panel;
        _panel = null;
        p?.Close();
    }

    void OnNotifTimer(object? sender, EventArgs e) => _ = LoadNotificationsAsync();

    /// <summary>通知多时面板不会超出屏幕：内部滚动，滚轮 / 细滚动条 / 拖动都能用。</summary>
    UIElement WrapScroll(UIElement content, double cap = double.MaxValue)
    {
        // 顶部模式：132 = 顶部让开菜单栏 + 面板自身 padding(22) + 阴影圈(36) + 底部边距
        // 底部模式：面板往上长，可用高度 = 顶栏上沿再往上到屏幕顶（留 8px 边距）
        var room = _bottomMode
            ? Math.Max(240, Top - 8 - 36)
            : Math.Max(240, SystemParameters.PrimaryScreenHeight - 148);
        var maxH = Math.Min(cap, room);
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = maxH,
            Focusable = false,
            Content = content,
        };

        // 面板内容变化会重建 ScrollViewer：把用户原来的滚动位置接回来，
        // 否则每来一条新通知、每展开一个分组，列表就会跳回顶部。
        var off = _panelScrollOffset;
        if (off > 0.5)
            scroll.Loaded += (_, _) => Dispatcher.BeginInvoke(new Action(() =>
            {
                scroll.ScrollToVerticalOffset(off);
            }), DispatcherPriority.Loaded);
        scroll.ScrollChanged += (_, e) =>
        {
            if (e.VerticalChange != 0) _panelScrollOffset = scroll.VerticalOffset;
        };
        return scroll;
    }

    /// <summary>「后台应用」面板的最大高度：约 11 行，再多就在面板内滚动，不再铺满整个屏幕高度。</summary>
    const double AppsPanelMaxH = 400;

    void RefreshPanel()
    {
        if (_panel == null) return;
        _panel.SetContent(WrapScroll(_panelKind switch
        {
            PanelKind.ControlCenter => BuildControlCenter(),
            PanelKind.Notification => BuildNotificationCenter(),
            PanelKind.Ime => BuildImePanel(),
            PanelKind.Bluetooth => BuildBluetoothPanel(),
            PanelKind.Sound => BuildSoundPanel(),
            PanelKind.Wifi => BuildWifiPanel(),
            _ => BuildAppsPanel(),
        }, CapFor(_panelKind)));
        // 底部模式：内容重建后高度会变（展开分组/通知增减），底边要重新贴回顶栏上沿，
        // 否则面板会往下长、盖住顶栏。顶部模式不用管（顶边固定，往下长就行）。
        if (_bottomMode) _panel.ReanchorBottom(Top - 8);
    }

    // 示例通知已移除：包标识 + 授权都通了，真实通知能直接读（日志 platform=31）。
    // 留着假数据只会在读失败时冒充"有通知"，让人以为是旧数据不刷新。

    static Brush ColorBrush(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    // ================= 控制中心 =================

    /// <summary>自检用（--cc-test）：把控制中心的内容搭出来但不弹面板。</summary>
    internal UIElement BuildControlCenterForTest() => BuildControlCenter();

    UIElement BuildControlCenter()
    {
        var root = new StackPanel();

        var row = new Grid { Margin = new Thickness(0, 0, 0, 9) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(9) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(104) });

        // 蓝牙大卡
        var btCard = Card(new Thickness(11, 9, 11, 9));
        btCard.Cursor = Cursors.Hand;
        var btDot = new Border
        {
            Width = 30, Height = 30, CornerRadius = new CornerRadius(15),
            Background = _btOn ? Accent : Frozen(0x29, 0xFF, 0xFF, 0xFF),
            Margin = new Thickness(0, 0, 9, 0),
            Child = Glyph(GBluetooth, 16, 1.6),
        };
        // 设备数用真实数据（原来写死「2 个设备」，和实际配对完全无关）
        var btState = new TextBlock { Text = BtSummary(), FontSize = 10.5, Foreground = W65, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 120 };
        var btText = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        btText.Children.Add(new TextBlock { Text = "蓝牙", FontSize = 12.5, Foreground = W90 });
        btText.Children.Add(btState);
        var btRow = new StackPanel { Orientation = Orientation.Horizontal };
        btRow.Children.Add(btDot);
        btRow.Children.Add(btText);
        btCard.Child = btRow;
        btCard.MouseLeftButtonUp += async (_, e) =>
        {
            e.Handled = true;
            var target = !_btOn;
            var ok = await SystemState.SetBluetoothAsync(target);
            if (ok) _btOn = target;
            btDot.Background = _btOn ? Accent : Frozen(0x29, 0xFF, 0xFF, 0xFF);
            btState.Text = BtSummary();
            _btIcon.Opacity = _btOn ? 1 : 0.45;
        };
        Grid.SetColumn(btCard, 0);
        row.Children.Add(btCard);

        // 右侧竖排：输入法 + 通知勿扰
        var col = new StackPanel();
        var imeCard = MiniCard("输入法", _imeName + " · " + _imeBadge);
        imeCard.Cursor = Cursors.Hand;
        imeCard.MouseLeftButtonUp += (_, e) => { e.Handled = true; ShowPanel(PanelKind.Ime); };
        var dndCard = MiniCard("通知", _dnd ? "勿扰已开启" : "未开启勿扰");
        dndCard.Cursor = Cursors.Hand;
        dndCard.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            // 接系统的「通知 toast 总开关」：关掉之后系统真的不再弹窗（原来是只改自己的 bool，纯假开关）
            var target = !_dnd;
            if (SystemState.SetDoNotDisturb(target)) _dnd = target;
            else _dnd = SystemState.GetDoNotDisturb();
            ((TextBlock)((StackPanel)dndCard.Child).Children[1]).Text = _dnd ? "勿扰已开启" : "未开启勿扰";
            RunLog.AppendFly($"menubar: dnd set={_dnd}");
        };
        col.Children.Add(imeCard);
        col.Children.Add(dndCard);
        // 原生任务栏：和「通知」并排的紧凑小条（顶栏已有图标，这里给面板里一个入口，不额外占宽度）
        var tbRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        tbRow.Children.Add(Glyph(GTaskbar, 14, 1.4));
        var tbText = new TextBlock
        {
            Text = "任务栏 · " + (Taskbar.IsVisible() ? "已显示" : "已隐藏"),
            FontSize = 11, Foreground = W65, Margin = new Thickness(6, 0, 0, 0),
        };
        tbRow.Children.Add(tbText);
        _taskbarCard = new Border
        {
            Background = CardBg,
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 0, 0, 9),
            Cursor = Cursors.Hand,
            Child = tbRow,
            Visibility = Application.Current?.MainWindow is DockWindow ? Visibility.Visible : Visibility.Collapsed,
        };
        _taskbarCard.MouseLeftButtonUp += (_, e) => { e.Handled = true; ToggleTaskbar(); };
        col.Children.Add(_taskbarCard);
        Grid.SetColumn(col, 2);
        row.Children.Add(col);
        root.Children.Add(row);

        // WiFi 大卡：点卡片主体打开网络列表，点右侧开关只切无线电
        var wifiCard = Card(new Thickness(11, 9, 11, 9));
        wifiCard.Margin = new Thickness(0, 0, 0, 9);
        wifiCard.Cursor = Cursors.Hand;
        var wifiDot = new Border
        {
            Width = 30, Height = 30, CornerRadius = new CornerRadius(15),
            Background = WifiEnabled ? Accent : Frozen(0x29, 0xFF, 0xFF, 0xFF),
            Margin = new Thickness(0, 0, 9, 0),
            Child = WifiIconImage(WifiIconLevel, 18, WifiIconColor),
        };
        var wifiState = new TextBlock
        {
            Text = WifiSummary(), FontSize = 10.5, Foreground = W65, Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 160,
        };
        var wifiText = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        wifiText.Children.Add(new TextBlock { Text = "WiFi", FontSize = 12.5, Foreground = W90 });
        wifiText.Children.Add(wifiState);
        var wifiLeft = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        wifiLeft.Children.Add(wifiDot);
        wifiLeft.Children.Add(wifiText);

        var wifiPill = new Border
        {
            Width = 34, Height = 20, CornerRadius = new CornerRadius(10),
            Background = WifiEnabled ? Accent : Frozen(0x33, 0xFF, 0xFF, 0xFF),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
        };
        wifiPill.Child = new Shapes.Ellipse
        {
            Width = 16, Height = 16, Fill = Brushes.White, Margin = new Thickness(2),
            HorizontalAlignment = WifiEnabled ? HorizontalAlignment.Right : HorizontalAlignment.Left,
        };
        var wifiGrid = new Grid();
        wifiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        wifiGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        wifiGrid.Children.Add(wifiLeft);
        Grid.SetColumn(wifiPill, 1);
        wifiGrid.Children.Add(wifiPill);
        wifiCard.Child = wifiGrid;
        wifiCard.MouseLeftButtonUp += (_, e) => { e.Handled = true; ShowPanel(PanelKind.Wifi); };
        wifiPill.MouseLeftButtonUp += async (_, e) =>
        {
            e.Handled = true;
            var target = !WifiEnabled;
            var ok = await SystemState.SetWifiRadioAsync(target);
            if (ok) _wifiOn = target;
            if (_wifiOn == false) _wifiNetworks = new List<SystemState.WifiNetwork>();
            UpdateWifiVisuals();
            RefreshPanel();
        };
        root.Children.Add(wifiCard);

        // 系统横幅开关：打开后 Windows 自己的通知横幅不再弹，只留 MacDock 的（通知照样进通知中心）
        root.Children.Add(BuildBannerCard());

        // 桌面文件（桌面图标）一键隐藏 / 显示：录屏、截图、专心干活时清桌面用
        root.Children.Add(BuildDesktopIconsCard());

        // 亮度 / 声音（真实硬件）
        // 亮度：显式读一次当前值（开机时若显示器还没就绪，这里会重试成功并点亮滑块）
        if (SystemState.TryGetBrightness(out var brNow)) { _brightness = brNow; _brightnessSupported = true; }
        else _brightnessSupported = false;
        root.Children.Add(SliderRow(Glyph(GSun, 16, 1.5), _brightnessSupported ? _brightness : 0, v =>
        {
            if (!SystemState.TrySetBrightness(v)) return false;
            _brightness = v;
            return true;
        }, enabled: _brightnessSupported,
           hint: _brightnessSupported ? null : "显示器暂时不响应亮度调节（DDC/CI），稍后重试或检查显示器设置",
           intervalMs: 150));

        root.Children.Add(VolumeSlider());

        // 后台应用（现在显示的是真实的 Windows 托盘图标）
        var appsCard = Card(new Thickness(11, 9, 11, 10));
        var head = new Grid();
        head.Children.Add(new TextBlock { Text = "后台应用", FontSize = 12, Foreground = W90, HorizontalAlignment = HorizontalAlignment.Left });
        head.Children.Add(new TextBlock { Text = _trays.Count + " 个", FontSize = 10.5, Foreground = W65, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center });
        var iconRow = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        foreach (var t in _trays.Take(6)) iconRow.Children.Add(TrayIconButton(t, 30, 7));
        if (_trays.Count > 6) iconRow.Children.Add(MoreChip(_trays.Count - 6, 30));
        if (_trays.Count == 0) iconRow.Children.Add(Text("没有托盘程序", 11, W40));
        var appsBody = new StackPanel();
        appsBody.Children.Add(head);
        appsBody.Children.Add(iconRow);
        appsCard.Child = appsBody;
        appsCard.Cursor = Cursors.Hand;
        appsCard.MouseLeftButtonUp += (_, e) => { e.Handled = true; ShowPanel(PanelKind.Apps); };
        root.Children.Add(appsCard);

        // 电源中心（用户框选的位置）：锁定 / 睡眠 / 重启 / 关机，每项都二次确认
        root.Children.Add(BuildPowerBar());

        return root;
    }

    // 电源图解（24 网格、笔画风格，和顶栏其它图标同一套画法）
    const string GLockPath = "M7 10.5 H17 A1.6 1.6 0 0 1 18.6 12.1 V18.9 A1.6 1.6 0 0 1 17 20.5 H7 A1.6 1.6 0 0 1 5.4 18.9 V12.1 A1.6 1.6 0 0 1 7 10.5 Z M8.6 10.5 V8.1 A3.4 3.4 0 0 1 15.4 8.1 V10.5";
    const string GRestartPath = "M19.2 7.6 A 8 8 0 1 0 20 12 M19.2 3.6 V7.6 H15.2";
    const string GPowerPath = "M12 3.6 V11.4 M7.6 6.4 A 6.8 6.8 0 1 0 16.4 6.4";

    /// <summary>
    /// 电源中心：毛玻璃底（白 17% → 6% 渐变 + 1px 高光描边），四个等宽按钮；
    /// 关机/重启用偏红的图标和悬停底色，提示这是"不可撤销"的两个。
    /// </summary>
    UIElement BuildPowerBar()
    {
        var card = new Border
        {
            CornerRadius = new CornerRadius(13),
            BorderThickness = new Thickness(1),
            BorderBrush = Frozen(0x28, 0xFF, 0xFF, 0xFF),
            Background = new LinearGradientBrush(
                Color.FromArgb(0x2C, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x10, 0xFF, 0xFF, 0xFF), 90),
            Padding = new Thickness(6, 7, 6, 7),
            Margin = new Thickness(0, 9, 0, 0),
        };
        var grid = new Grid();
        for (var i = 0; i < 4; i++)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var items = new (string Glyph, string Label, PowerKind Kind)[]
        {
            (GLockPath, "锁定", PowerKind.Lock),
            (GMoon, "睡眠", PowerKind.Sleep),
            (GRestartPath, "重启", PowerKind.Restart),
            (GPowerPath, "关机", PowerKind.Shutdown),
        };
        for (var i = 0; i < items.Length; i++)
        {
            var b = PowerButton(items[i].Glyph, items[i].Label, PowerActions.IsDestructive(items[i].Kind), items[i].Kind);
            Grid.SetColumn(b, i);
            grid.Children.Add(b);
        }
        card.Child = grid;
        return card;
    }

    Border PowerButton(string glyph, string label, bool danger, PowerKind kind)
    {
        var body = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        body.Children.Add(Glyph(glyph, 16, 1.5, danger ? Frozen(0xFF, 0xFF, 0x6B, 0x6B) : W90));
        body.Children.Add(new TextBlock
        {
            Text = label, FontSize = 10.5,
            Foreground = danger ? Frozen(0xE6, 0xFF, 0xD3, 0xD3) : W65,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 5, 0, 0),
        });
        var btn = new Border
        {
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(2, 7, 2, 7),
            Margin = new Thickness(1, 0, 1, 0),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            Child = body,
        };
        btn.MouseEnter += (_, _) => btn.Background = danger ? Frozen(0x3A, 0xFF, 0x45, 0x3A) : HoverBg;
        btn.MouseLeave += (_, _) => btn.Background = Brushes.Transparent;
        btn.MouseLeftButtonUp += (_, e) => { e.Handled = true; ConfirmPower(kind); };
        return btn;
    }

    /// <summary>电源按钮 → 二次确认框。确认框拿走焦点期间把面板"按住"，不然面板会先自己关掉。</summary>
    void ConfirmPower(PowerKind kind)
    {
        var panel = _panel;
        panel?.HoldForMenu(true);
        var dlg = new PowerConfirmWindow(kind, ok =>
        {
            panel?.HoldForMenu(false);
            if (ok) PowerActions.Run(kind);
        });
        dlg.Show();
    }

    /// <summary>
    /// 「只显示 MacDock 横幅」卡片：左图标 + 两行字，右侧 macOS 风格开关。默认关闭。
    /// 整张卡片都能点，不只是右边的药丸。
    /// </summary>
    UIElement BuildBannerCard()
    {
        var on = _notifAllowed && BannerSuppressor.Enabled;
        var card = Card(new Thickness(11, 9, 11, 9));
        card.Margin = new Thickness(0, 0, 0, 9);
        card.Cursor = Cursors.Hand;

        var dot = new Border
        {
            Width = 30, Height = 30, CornerRadius = new CornerRadius(15),
            Background = on ? Accent : Frozen(0x29, 0xFF, 0xFF, 0xFF),
            Margin = new Thickness(0, 0, 9, 0),
            Child = Glyph(GBanner, 16, 1.5),
        };
        var sub = new TextBlock
        {
            Text = _notifAllowed ? BannerSub(on) : "系统通知不可用，已暂停接管", FontSize = 10.5, Foreground = W65, Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 170,
        };
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = "只用 MacDock 横幅", FontSize = 12.5, Foreground = W90 });
        text.Children.Add(sub);
        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(dot);
        left.Children.Add(text);

        var knob = new Shapes.Ellipse
        {
            Width = 16, Height = 16, Fill = Brushes.White, Margin = new Thickness(2),
            HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left,
        };
        var pill = new Border
        {
            Width = 34, Height = 20, CornerRadius = new CornerRadius(10),
            Background = on ? Accent : Frozen(0x33, 0xFF, 0xFF, 0xFF),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Child = knob,
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(left);
        Grid.SetColumn(pill, 1);
        grid.Children.Add(pill);
        card.Child = grid;

        card.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (!_notifAllowed)
            {
                sub.Text = "请先在通知中心检查访问权限";
                return;
            }
            var target = !BannerSuppressor.Enabled;
            var n = BannerSuppressor.SetEnabled(target);
            var now = BannerSuppressor.Enabled;
            dot.Background = now ? Accent : Frozen(0x29, 0xFF, 0xFF, 0xFF);
            pill.Background = now ? Accent : Frozen(0x33, 0xFF, 0xFF, 0xFF);
            knob.HorizontalAlignment = now ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            sub.Text = now != target ? "设置失败，请检查恢复记录" : BannerSub(now, n);
            RunLog.AppendFly($"menubar: banner-only set={now} apps={n}");
        };
        return card;
    }

    static string BannerSub(bool on, int? n = null) =>
        BannerSuppressor.PendingRestore ? "恢复记录异常或仍有应用待还原" :
        on ? (n is > 0 ? $"已开启 · 已接管 {n} 个应用" : "已开启 · 待新通知时同步")
           : (n is > 0 ? $"已关闭 · 已还原 {n} 个应用" : "已关闭 · 与 Windows 横幅同时显示");

    /// <summary>
    /// 「桌面文件」卡片：一键隐藏 / 一键显示桌面上的图标（只动桌面图标列表，不重启 explorer、不动壁纸）。
    /// 左图标 + 两行字 + 右侧 macOS 风格开关，整张卡片都能点；副标题永远读真实状态。
    /// </summary>
    UIElement BuildDesktopIconsCard()
    {
        var shown = DesktopIcons.IsVisible();
        var card = Card(new Thickness(11, 9, 11, 9));
        card.Margin = new Thickness(0, 0, 0, 9);
        card.Cursor = Cursors.Hand;

        var dot = new Border
        {
            Width = 30, Height = 30, CornerRadius = new CornerRadius(15),
            Background = shown ? Accent : Frozen(0x29, 0xFF, 0xFF, 0xFF),
            Margin = new Thickness(0, 0, 9, 0),
            Child = Glyph(GDesktopFiles, 16, 1.5),
        };
        var sub = new TextBlock
        {
            Text = DesktopSub(shown), FontSize = 10.5, Foreground = W65, Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 170,
        };
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = "桌面文件", FontSize = 12.5, Foreground = W90 });
        text.Children.Add(sub);
        var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(dot);
        left.Children.Add(text);

        var knob = new Shapes.Ellipse
        {
            Width = 16, Height = 16, Fill = Brushes.White, Margin = new Thickness(2),
            HorizontalAlignment = shown ? HorizontalAlignment.Right : HorizontalAlignment.Left,
        };
        var pill = new Border
        {
            Width = 34, Height = 20, CornerRadius = new CornerRadius(10),
            Background = shown ? Accent : Frozen(0x33, 0xFF, 0xFF, 0xFF),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Child = knob,
        };
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(left);
        Grid.SetColumn(pill, 1);
        grid.Children.Add(pill);
        card.Child = grid;

        card.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            // 以真实可见性为准取反：面板开着的时候用户也可能在桌面右键改过
            var now = DesktopIcons.SetVisible(!DesktopIcons.IsVisible());
            dot.Background = now ? Accent : Frozen(0x29, 0xFF, 0xFF, 0xFF);
            pill.Background = now ? Accent : Frozen(0x33, 0xFF, 0xFF, 0xFF);
            knob.HorizontalAlignment = now ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            sub.Text = DesktopSub(now);
        };
        return card;
    }

    static string DesktopSub(bool shown) => shown
        ? "已显示 · 点一下隐藏"
        : "已隐藏 · 点一下显示";

    /// <summary>控制中心蓝牙卡片的副标题：连了几个 / 有没有蓝牙。</summary>
    string BtSummary()
    {
        if (!_btOn) return "已关闭";
        var connected = _btDevices.Count(d => d.Connected);
        if (_btDevices.Count == 0) return "已开启 · 无已配对设备";
        return connected > 0 ? $"已开启 · {connected} 个已连接" : $"已开启 · {_btDevices.Count} 个已配对";
    }

    // ================= WiFi 面板：开关 + 当前网络 + 可用网络（点击连接） =================

    UIElement BuildWifiPanel()
    {
        var root = new StackPanel();
        var head = new Grid { Margin = new Thickness(2, 2, 2, 8) };
        head.Children.Add(new TextBlock { Text = "WiFi", FontSize = 13, Foreground = W90, FontWeight = FontWeights.SemiBold });
        var state = new TextBlock
        {
            Text = _wifiOn == null ? "没有无线网卡" : _wifiOn == false ? "已关闭" : "已开启",
            FontSize = 11, Foreground = W65, HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        head.Children.Add(state);
        root.Children.Add(head);

        if (_wifiHint.Length > 0)
        {
            root.Children.Add(new TextBlock
            {
                Text = _wifiHint, FontSize = 10.5, Foreground = W65,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 0, 4, 7),
            });
        }

        if (_wifiOn == null)
        {
            root.Children.Add(new TextBlock
            {
                Text = "这台机器上没有可用的无线网卡", FontSize = 11, Foreground = W40,
                Margin = new Thickness(4, 0, 4, 6),
            });
            return root;
        }

        // 无线电开关
        var toggle = Card(new Thickness(11, 9, 11, 9), 8);
        toggle.Cursor = Cursors.Hand;
        var tg = new Grid();
        tg.Children.Add(new TextBlock
        {
            Text = WifiEnabled ? "关闭 WiFi" : "打开 WiFi", FontSize = 12.5, Foreground = W90,
            VerticalAlignment = VerticalAlignment.Center,
        });
        var pill = new Border
        {
            Width = 34, Height = 20, CornerRadius = new CornerRadius(10),
            Background = WifiEnabled ? Accent : Frozen(0x33, 0xFF, 0xFF, 0xFF),
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        pill.Child = new Shapes.Ellipse
        {
            Width = 16, Height = 16, Fill = Brushes.White, Margin = new Thickness(2),
            HorizontalAlignment = WifiEnabled ? HorizontalAlignment.Right : HorizontalAlignment.Left,
        };
        tg.Children.Add(pill);
        toggle.Child = tg;
        toggle.MouseLeftButtonUp += async (_, e) =>
        {
            e.Handled = true;
            var target = !WifiEnabled;
            var ok = await SystemState.SetWifiRadioAsync(target);
            if (ok) _wifiOn = target;
            UpdateWifiVisuals();
            await LoadWifiForPanelAsync();
            RefreshPanel();
        };
        root.Children.Add(toggle);

        if (_wifiOn == false)
        {
            root.Children.Add(new TextBlock
            {
                Text = "WiFi 已关闭，打开后可以看到附近的网络", FontSize = 11, Foreground = W40,
                Margin = new Thickness(4, 4, 4, 6),
            });
            return root;
        }

        // 当前网络（连着才显示）：整块用强调色淡底强调，右侧是断开胶囊
        if (_wifiState is { Connected: true } cs)
        {
            root.Children.Add(new TextBlock { Text = "当前网络", FontSize = 11, Foreground = W65, Margin = new Thickness(2, 2, 2, 6) });
            var cur = new Border
            {
                Background = Frozen(0x24, 0x0A, 0x84, 0xFF),
                BorderBrush = Frozen(0x3A, 0x0A, 0x84, 0xFF),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(13),
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 0, 0, 8),
            };
            var cg = new Grid();
            cg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            cg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            cg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            cg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var cico = new ContentControl
            {
                Content = WifiIconImage(WifiIcon.LevelFromPercent(cs.Signal), 20, WifiIconColor),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(cico, 0);
            cg.Children.Add(cico);

            var ctext = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            ctext.Children.Add(new TextBlock
            {
                Text = cs.Ssid, FontSize = 12.5, Foreground = W90, FontWeight = FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            ctext.Children.Add(new TextBlock
            {
                Text = $"已连接 · 信号 {cs.Signal}%", FontSize = 10.5, Foreground = W65,
                Margin = new Thickness(0, 2, 0, 0),
            });
            Grid.SetColumn(ctext, 2);
            cg.Children.Add(ctext);

            var dis = new Border
            {
                CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 5, 10, 5),
                Background = Frozen(0x30, 0xFF, 0xFF, 0xFF), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = "断开", FontSize = 10.5, Foreground = W90 },
            };
            dis.Cursor = Cursors.Hand;
            dis.MouseEnter += (_, _) => dis.Background = Frozen(0x48, 0xFF, 0xFF, 0xFF);
            dis.MouseLeave += (_, _) => dis.Background = Frozen(0x30, 0xFF, 0xFF, 0xFF);
            dis.MouseLeftButtonUp += async (_, e) =>
            {
                e.Handled = true;
                await SystemState.DisconnectWifiAsync();
                await Task.Delay(1200);
                await LoadWifiForPanelAsync();
                RefreshPanel();
            };
            Grid.SetColumn(dis, 3);
            cg.Children.Add(dis);

            cur.Child = cg;
            root.Children.Add(cur);
        }

        // 可用网络：点一下就连（有配置的直接连，新网络交给系统面板输密码）
        var netsHead = new Grid { Margin = new Thickness(2, 8, 2, 6) };
        netsHead.Children.Add(new TextBlock { Text = "可用网络", FontSize = 11, Foreground = W65 });
        var refresh = new TextBlock
        {
            Text = "刷新", FontSize = 11, Foreground = Accent,
            HorizontalAlignment = HorizontalAlignment.Right, Cursor = Cursors.Hand,
        };
        refresh.MouseLeftButtonUp += async (_, e) =>
        {
            e.Handled = true;
            _wifiHint = "正在扫描…";
            RefreshPanel();
            await LoadWifiForPanelAsync();
        };
        netsHead.Children.Add(refresh);
        root.Children.Add(netsHead);
        if (_wifiNetworks.Count == 0)
        {
            root.Children.Add(new TextBlock
            {
                Text = _wifiState == null ? "正在扫描…" : "没有扫描到网络",
                FontSize = 11, Foreground = W40, Margin = new Thickness(4, 0, 4, 6),
            });
        }
        foreach (var n in _wifiNetworks)
        {
            var isCurrent = _wifiState is { Connected: true } s2 &&
                            string.Equals(s2.Ssid, n.Ssid, StringComparison.OrdinalIgnoreCase);
            var row = WifiNetworkRow(n, isCurrent);
            var ssid = n.Ssid;
            // 右键菜单：连接 / 断开 / 网络设置（和 Windows 网络图标的右键体验一致）
            // 菜单样式创建失败也不能影响整个面板（之前 x:Name 少了 xmlns:x 直接把面板构建炸了）
            try { row.ContextMenu = BuildWifiMenu(ssid, isCurrent); }
            catch (Exception ex) { RunLog.AppendFly($"menubar: wifi menu build fail {ex.GetType().Name}: {ex.Message}"); }
            row.MouseEnter += (_, _) => { if (!isCurrent) row.Background = HoverBg; };
            row.MouseLeave += (_, _) => { if (!isCurrent) row.Background = CardBg; };
            row.MouseLeftButtonUp += async (_, e) =>
            {
                e.Handled = true;
                await ConnectFromWifiPanelAsync(ssid);
            };
            root.Children.Add(row);
        }

        var settings = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 4, 0, 0) };
        settings.Child = new TextBlock { Text = "网络设置…", FontSize = 12.5, Foreground = W90 };
        settings.MouseEnter += (_, _) => settings.Background = HoverBg;
        settings.MouseLeave += (_, _) => settings.Background = Brushes.Transparent;
        settings.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            Process.Start(new ProcessStartInfo("ms-settings:network-wifi") { UseShellExecute = true });
            ClosePanel();
        };
        root.Children.Add(settings);
        return root;
    }

    /// <summary>
    /// 可用网络行：左侧是按强度分级的信号图标，中间 SSID + 详情，右侧是状态
    /// （已连接 / 连接 / 设置）。卡片样式与蓝牙设备行保持一致。
    /// </summary>
    Border WifiNetworkRow(SystemState.WifiNetwork n, bool isCurrent)
    {
        var card = new Border
        {
            Background = isCurrent ? Frozen(0x1F, 0x0A, 0x84, 0xFF) : CardBg,
            BorderBrush = isCurrent ? Frozen(0x33, 0x0A, 0x84, 0xFF) : CardStroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(13),
            Padding = new Thickness(12, 9, 12, 9),
            Margin = new Thickness(0, 0, 0, 6),
            Cursor = Cursors.Hand,
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var ico = new ContentControl
        {
            Content = WifiIconImage(WifiIcon.LevelFromPercent(n.Signal), 18,
                isCurrent ? WifiIconAccent : WifiIconColor),
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(ico, 0);
        grid.Children.Add(ico);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = n.Ssid, FontSize = 12, Foreground = W90,
            FontWeight = isCurrent ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var sub = $"信号 {n.Signal}%" + (n.Secure ? " · 加密" : " · 开放") + (n.Saved ? " · 已保存" : " · 需密码");
        text.Children.Add(new TextBlock
        {
            Text = sub, FontSize = 10.5, Foreground = W65, Margin = new Thickness(0, 2, 0, 0),
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(text, 2);
        grid.Children.Add(text);

        var status = new TextBlock
        {
            Text = isCurrent ? "已连接" : n.Saved ? "连接" : "设置",
            FontSize = 10.5,
            Foreground = isCurrent ? Accent : n.Saved ? W65 : W40,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0),
        };
        Grid.SetColumn(status, 3);
        grid.Children.Add(status);

        card.Child = grid;
        return card;
    }

    // ================= 通知中心（系统通知，按应用分组） =================

    UIElement BuildNotificationCenter()
    {
        _notifCardEls.Clear();               // 面板重建了，旧元素引用全部作废
        var root = new StackPanel();
        root.Children.Add(BuildNcHeader());

        if (!_notifAllowed)
        {
            var hint = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = Frozen(0x26, 0x0A, 0x84, 0xFF),
                BorderBrush = Frozen(0x33, 0x0A, 0x84, 0xFF),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(11, 8, 11, 8),
                Margin = new Thickness(0, 0, 0, 10),
                Cursor = Cursors.Hand,
            };
            hint.Child = new TextBlock { Text = _notifState + "  ·  点击重试", TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Foreground = W90 };
            hint.MouseLeftButtonUp += (_, e) => { e.Handled = true; _ = LoadNotificationsAsync(requestAccess: true); };
            root.Children.Add(hint);
            if (_notifs.Count != 0)
            {
                root.Children.Add(new TextBlock { Text = $"上次更新 {_lastNotifRead:MM-dd HH:mm:ss} · 只读", FontSize = 11, Foreground = W65 });
                foreach (var group in _notifs)
                {
                    var cached = BuildNotifGroup(group);
                    cached.IsEnabled = false;
                    root.Children.Add(cached);
                }
            }
            return root;
        }

        if (!_notifs.Any(g => g.Items.Count > 0))
        {
            var empty = new StackPanel { Margin = new Thickness(0, 26, 0, 28), HorizontalAlignment = HorizontalAlignment.Center };
            empty.Children.Add(Glyph(GMoon, 26, 1.4, W40));
            empty.Children.Add(new TextBlock
            {
                Text = "没有新通知", FontSize = 12, Foreground = W40,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 10, 0, 0),
            });
            empty.Children.Add(new TextBlock
            {
                Text = "系统来了通知会自动出现在这里", FontSize = 10.5, Foreground = Frozen(0x40, 0xFF, 0xFF, 0xFF),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0),
            });
            root.Children.Add(empty);
            return root;
        }

        foreach (var g in _notifs.Where(x => x.Items.Count > 0)) root.Children.Add(BuildNotifGroup(g));

        // 点卡片却打不开来源应用时，在这里给一句人话，不然点击像没发生
        _notifHint = new TextBlock
        {
            FontSize = 10.5,
            Foreground = Frozen(0xFF, 0xFF, 0xB0, 0x4A),
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(6, 2, 6, 8),
            Visibility = Visibility.Collapsed,
        };
        root.Children.Add(_notifHint);

        var footer = new Grid { Margin = new Thickness(2, 2, 2, 2) };
        var clearAll = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(11, 6, 11, 6),
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = Frozen(0x14, 0xFF, 0xFF, 0xFF),
            Cursor = Cursors.Hand,
        };
        clearAll.Child = new TextBlock { Text = "清除全部", FontSize = 11.5, Foreground = W65 };
        clearAll.MouseEnter += (_, _) => { clearAll.Background = HoverBg; ((TextBlock)clearAll.Child).Foreground = W90; };
        clearAll.MouseLeave += (_, _) => { clearAll.Background = Frozen(0x14, 0xFF, 0xFF, 0xFF); ((TextBlock)clearAll.Child).Foreground = W65; };
        clearAll.MouseLeftButtonUp += (_, e) => { e.Handled = true; ClearAllNotifications(); };
        footer.Children.Add(clearAll);
        root.Children.Add(footer);
        return root;
    }

    UIElement BuildNcHeader()
    {
        var now = DateTime.Now;
        var g = new Grid { Margin = new Thickness(4, 2, 4, 12) };
        var left = new StackPanel { VerticalAlignment = VerticalAlignment.Bottom };
        left.Children.Add(new TextBlock { Text = now.ToString("M月d日") + " " + WeekName(now), FontSize = 11, Foreground = W65 });
        left.Children.Add(new TextBlock { Text = now.ToString("HH:mm"), FontSize = 30, Foreground = W90, FontWeight = FontWeights.SemiBold, LineHeight = 36 });

        // 右侧只放真实数据：之前那块「24° 晴 · 空气优」是写死的假天气，一直没接数据源
        var total = _notifs.Sum(x => x.Items.Count);
        var counter = new Border
        {
            Background = Frozen(0x14, 0xFF, 0xFF, 0xFF),
            BorderBrush = Frozen(0x1A, 0xFF, 0xFF, 0xFF),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(11),
            Padding = new Thickness(10, 5, 10, 5),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 6),
        };
        counter.Child = new TextBlock
        {
            Text = total > 0 ? total + " 条通知" : _notifAllowed ? "暂无通知" : "等待同步",
            FontSize = 10.5, Foreground = W65,
        };

        // 右上角设置齿轮：点进去是设置中心（Dock 背景 / 透明度 / 图标大小 / 开机自启…）
        var gear = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(8),
            Background = Frozen(0x14, 0xFF, 0xFF, 0xFF),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 0, 0, 8),
            Cursor = Cursors.Hand,
            ToolTip = "设置中心",
            Child = Glyph(GGear, 14, 1.3, W90),
        };
        gear.MouseEnter += (_, _) => gear.Background = HoverBg;
        gear.MouseLeave += (_, _) => gear.Background = Frozen(0x14, 0xFF, 0xFF, 0xFF);
        gear.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            ClosePanel();                 // 先收面板：设置中心是独立窗口，焦点要交给它
            SettingsWindow.ShowCenter();
        };

        var rightSide = new StackPanel
        {
            Orientation = Orientation.Vertical,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
        };
        rightSide.Children.Add(gear);
        rightSide.Children.Add(counter);
        counter.HorizontalAlignment = HorizontalAlignment.Right;
        counter.VerticalAlignment = VerticalAlignment.Bottom;
        counter.Margin = new Thickness(0);

        g.Children.Add(left);
        g.Children.Add(rightSide);
        return g;
    }

    UIElement BuildNotifGroup(NotifGroup g)
    {
        var wrap = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };

        var head = new Grid { Margin = new Thickness(2, 0, 4, 7), Cursor = Cursors.Hand, Background = Brushes.Transparent };
        var hl = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        hl.Children.Add(new Border
        {
            Width = 20, Height = 20, CornerRadius = new CornerRadius(6),
            Background = ColorBrush(g.Color),
            Margin = new Thickness(0, 0, 8, 0),
            Child = new TextBlock
            {
                Text = g.Glyph, FontSize = 10, Foreground = Brushes.White, FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        });
        hl.Children.Add(new TextBlock { Text = g.App, FontSize = 12, Foreground = W90, VerticalAlignment = VerticalAlignment.Center });
        hl.Children.Add(new TextBlock { Text = " · " + g.Items.Count + " 条", FontSize = 10.5, Foreground = W40, VerticalAlignment = VerticalAlignment.Center });
        head.Children.Add(hl);

        var clear = new TextBlock
        {
            Text = "清除", FontSize = 10.5, Foreground = W40,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand, Padding = new Thickness(6, 2, 2, 2),
        };
        clear.MouseEnter += (_, _) => clear.Foreground = W90;
        clear.MouseLeave += (_, _) => clear.Foreground = W40;
        clear.MouseLeftButtonUp += (_, e) => { e.Handled = true; ClearNotifGroup(g); };
        head.Children.Add(clear);

        head.MouseLeftButtonUp += (_, e) => { e.Handled = true; g.Expanded = !g.Expanded; RefreshPanel(); };
        wrap.Children.Add(head);

        foreach (var it in (g.Expanded ? g.Items : g.Items.Take(1).ToList()))
        {
            var card = BuildNotifCard(g, it);
            wrap.Children.Add(card);
            _notifCardEls.Add((g, head, card));      // 记下显示顺序，清除时按这个顺序一条条收走
        }
        if (!g.Expanded && g.Items.Count > 1)
        {
            // 「还有 N 条」做成可点的胶囊，点了就展开（以前是纯文字，点了没反应）
            var more = new Border
            {
                CornerRadius = new CornerRadius(9),
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(2, 1, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left,
                Background = Frozen(0x14, 0xFF, 0xFF, 0xFF),
                Cursor = Cursors.Hand,
            };
            more.Child = new TextBlock { Text = "还有 " + (g.Items.Count - 1) + " 条 · 展开", FontSize = 10.5, Foreground = W65 };
            more.MouseEnter += (_, _) => more.Background = HoverBg;
            more.MouseLeave += (_, _) => more.Background = Frozen(0x14, 0xFF, 0xFF, 0xFF);
            more.MouseLeftButtonUp += (_, e) => { e.Handled = true; g.Expanded = true; RefreshPanel(); };
            wrap.Children.Add(more);
            _notifCardEls.Add((g, head, more));      // 折叠态的「还有 N 条」也要跟着一起收走，不然清完它还留着
        }

        return wrap;
    }

    Border BuildNotifCard(NotifGroup g, NotifItem it)
    {
        var card = new Border
        {
            Background = Frozen(0x12, 0xFF, 0xFF, 0xFF),
            BorderBrush = Frozen(0x16, 0xFF, 0xFF, 0xFF),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(12, 9, 12, 11),
            Margin = new Thickness(0, 0, 0, 6),
        };
        var body = new StackPanel();

        var top = new Grid();
        top.Children.Add(new TextBlock { Text = it.Time, FontSize = 10, Foreground = W40, VerticalAlignment = VerticalAlignment.Center });
        var close = new TextBlock
        {
            Text = "✕", FontSize = 10, Foreground = W40,
            HorizontalAlignment = HorizontalAlignment.Right, Cursor = Cursors.Hand,
            Padding = new Thickness(4, 0, 0, 0),
        };
        close.MouseEnter += (_, _) => close.Foreground = W90;
        close.MouseLeave += (_, _) => close.Foreground = W40;
        close.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            ClearOneNotif(g, it, card);          // 单条也走同一套滑出动画（系统通知在动画播完后才删）
        };
        top.Children.Add(close);
        body.Children.Add(top);

        body.Children.Add(new TextBlock
        {
            Text = it.Title, FontSize = 12.5, Foreground = W90, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 4, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis,
        });
        body.Children.Add(new TextBlock
        {
            Text = it.Body, FontSize = 11, Foreground = W65,
            Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap, LineHeight = 16,
            MaxHeight = 48, TextTrimming = TextTrimming.CharacterEllipsis,   // 正文最多两行，长通知不把面板撑爆
        });
        card.Child = body;

        card.Cursor = Cursors.Hand;
        card.MouseEnter += (_, _) => card.Background = Frozen(0x1E, 0xFF, 0xFF, 0xFF);
        card.MouseLeave += (_, _) => card.Background = Frozen(0x12, 0xFF, 0xFF, 0xFF);

        // 点卡片 = 打开通知来源应用（和 macOS 一致）
        card.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            OpenNotifSource(g, it);
        };
        return card;
    }

    /// <summary>
    /// 点通知卡片：先按 AUMID 激活（UWP 应用），Win32 应用（微信 / Chrome / QQ 这类）
    /// 的 AUMID 用 IApplicationActivationManager 激活必然失败，要退回去按应用名找它的窗口。
    /// 两条都不行就留在面板上给提示 —— 之前失败是直接关面板 + 只写日志，用户看到的就是"点了没反应"。
    /// </summary>
    void OpenNotifSource(NotifGroup g, NotifItem it)
    {
        // 第一优先：按这条通知自己声明的点击目标激活 —— 这才是"点原生 toast 会到哪"的等价行为。
        // launch / activationType 从系统通知库读（UserNotificationListener 不暴露这两个字段）。
        var target = NotificationStore.Read(it.Id);
        if (target != null && NotificationService.ActivateWithTarget(it.Aumid, target))
        {
            RunLog.AppendFly($"menubar: notif activate ok(target) app={g.App} type={target.ActivationType} launch={target.Launch}");
            AckOneNotif(it);                  // 点开了就算看过：Dock 角标不再算这条
            ClosePanel();
            return;
        }

        if (!string.IsNullOrWhiteSpace(it.Aumid) && NotificationService.ActivateApp(it.Aumid))
        {
            RunLog.AppendFly($"menubar: notif activate ok(uwp) app={g.App} aumid={it.Aumid}");
            AckOneNotif(it);
            ClosePanel();
            return;
        }

        var hwnd = FindWindowByTitle(g.App);
        if (hwnd != IntPtr.Zero)
        {
            RunLog.AppendFly($"menubar: notif activate ok(window) app={g.App}");
            AckOneNotif(it);
            ActivateApp(hwnd);                // 内部会 ClosePanel
            return;
        }

        // 打不开就不算看过：内容没进到用户眼前，角标该留着
        RunLog.AppendFly($"menubar: notif activate failed app={g.App} aumid={it.Aumid}");
        ShowNotifHint("打不开「" + g.App + "」：它的通知没有可激活的窗口，可以点右上角 ✕ 直接清掉这条。");
    }

    /// <summary>按可见窗口标题找应用窗口（通知里的应用名通常是显示名，如「微信」）。</summary>
    static IntPtr FindWindowByTitle(string app)
    {
        if (string.IsNullOrWhiteSpace(app)) return IntPtr.Zero;
        var hit = IntPtr.Zero;
        Native.EnumWindows((h, _) =>
        {
            if (!Native.IsWindowVisible(h)) return true;
            // 菜单/下拉这个 owned popup 也可能带着应用名当标题，点它激活不了 → 直接跳过
            if (RunningApps.IsOwnedPopup(h)) return true;
            var len = Native.GetWindowTextLength(h);
            if (len <= 0) return true;
            var sb = new StringBuilder(len + 1);
            Native.GetWindowText(h, sb, sb.Capacity);
            if (sb.ToString().IndexOf(app, StringComparison.OrdinalIgnoreCase) < 0) return true;
            hit = h;
            return false;
        }, IntPtr.Zero);
        return hit;
    }

    void ShowNotifHint(string text)
    {
        if (_notifHint == null) return;
        _notifHint.Text = text;
        _notifHint.Visibility = Visibility.Visible;
        var t = new DispatcherTimer { Interval = TimeSpan.FromSeconds(7) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (_notifHint != null) _notifHint.Visibility = Visibility.Collapsed;
        };
        t.Start();
    }

    /// <summary>清一条分组：系统通知也一起移除，否则 4 秒后的轮询会把它读回来。</summary>
    void ClearNotifGroup(NotifGroup g)
    {
        if (!_notifAllowed || _notifClearing || _pendingRemovals.Count != 0) return;                  // 上一轮清理动画还没播完，别叠着来
        var targets = g.Items.ToList();              // 快照：动画期间新到的通知不跟着被清
        var anchors = _notifCardEls.Where(a => ReferenceEquals(a.Group, g)).ToList();
        if (anchors.Count == 0) { _notifRevision++; ApplyClearedAll(targets); _ = LoadNotificationsAsync(); return; }
        PlayNotifClear(anchors, () => ApplyClearedAll(targets));
    }

    void ClearAllNotifications()
    {
        if (!_notifAllowed || _notifClearing || _pendingRemovals.Count != 0) return;
        var targets = _notifs.SelectMany(g => g.Items).ToList();
        var anchors = _notifCardEls.ToList();
        if (anchors.Count == 0) { _notifRevision++; ApplyClearedAll(targets); _ = LoadNotificationsAsync(); return; }
        PlayNotifClear(anchors, () => ApplyClearedAll(targets));
    }

    /// <summary>单条 ✕：和清除一组共用同一套滑出动画，只清这一条。</summary>
    void ClearOneNotif(NotifGroup g, NotifItem it, Border card)
    {
        if (!_notifAllowed || _notifClearing || _pendingRemovals.Count != 0) return;
        PlayNotifClear(new List<(NotifGroup, Grid?, Border)> { (g, null, card) },
            () => ApplyClearedAll(new List<NotifItem> { it }));
    }

    /// <summary>
    /// 面板里手动搭的 StackPanel 卡片 → 交给 ClearAnimator 一条条滑走，全部走完才清数据并重建面板。
    /// 顺序按显示顺序（组头 → 本组卡片 → 「还有 N 条」胶囊），所以整块是从上往下一张张消失。
    /// 以前是点一下立刻 RefreshPanel，整片通知瞬间变空，看着像"闪了一下"。
    /// </summary>
    void PlayNotifClear(List<(NotifGroup Group, Grid? Head, Border Card)> anchors, Action apply)
    {
        _notifRevision++;
        _notifClearing = true;      // 轮询/事件别在这期间重建面板，否则动画元素被换掉，动到一半就断
        var els = new List<FrameworkElement>();
        var heads = new HashSet<Grid>();
        foreach (var (_, head, card) in anchors)
        {
            if (head != null && heads.Add(head)) els.Add(head);   // 组头只排一次
            els.Add(card);
        }
        RunLog.AppendFly($"menubar: notif clear anim els={els.Count}");

        var applied = false;
        Action once = () => { if (!applied) { applied = true; apply(); } };
        _ = PlayClearAsync(els, once);
    }

    async Task PlayClearAsync(List<FrameworkElement> els, Action onAllGone)
    {
        try
        {
            await _clearAnim.PlayAsync(els, onAllGone);
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("menubar: notif clear anim failed " + ex.Message);
            onAllGone();                     // 动画出错也得把数据清掉，不能停在"点了没反应"
        }
        finally
        {
            _notifClearing = false;
            await LoadNotificationsAsync();
            if (_pendingRemovals.Count != 0 || _removeFailed) RefreshPanel();
        }
    }

    // 仅提交请求，不提前改变本地列表，避免失败时出现先消失再弹回的假成功。
    void ApplyClearedAll(List<NotifItem> targets)
    {
        foreach (var it in targets)
        {
            if (it.Id != 0 && NotificationService.Remove(it.Id)) _pendingRemovals.Add(it.Key);
            else _removeFailed = true;
        }
    }

    // ================= 输入法 =================

    UIElement BuildImePanel()
    {
        var root = new StackPanel();

        // 系统只装了一个键盘布局时（本机 ime=1），列表里只有一项；用 Shift 切中/英模式才是有效操作
        var toggle = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 6),
            Background = Frozen(0x14, 0xFF, 0xFF, 0xFF),
            Cursor = Cursors.Hand,
        };
        var tg = new Grid();
        tg.Children.Add(new TextBlock { Text = "中 / 英 切换", FontSize = 12.5, Foreground = W90, VerticalAlignment = VerticalAlignment.Center });
        tg.Children.Add(new TextBlock { Text = "Shift", FontSize = 10, Foreground = W40, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center });
        toggle.Child = tg;
        toggle.MouseEnter += (_, _) => toggle.Background = HoverBg;
        toggle.MouseLeave += (_, _) => toggle.Background = Frozen(0x14, 0xFF, 0xFF, 0xFF);
        toggle.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            ClosePanel();
            InjectAfterForegroundReturns(SystemState.ToggleImeMode);
            RunLog.AppendFly("menubar: ime toggle shift");
        };
        root.Children.Add(toggle);

        var next = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 6),
            Background = Frozen(0x14, 0xFF, 0xFF, 0xFF),
            Cursor = Cursors.Hand,
        };
        var ng = new Grid();
        ng.Children.Add(new TextBlock { Text = "下一个输入法", FontSize = 12.5, Foreground = W90, VerticalAlignment = VerticalAlignment.Center });
        ng.Children.Add(new TextBlock { Text = "Win+Space", FontSize = 10, Foreground = W40, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center });
        next.Child = ng;
        next.MouseEnter += (_, _) => next.Background = HoverBg;
        next.MouseLeave += (_, _) => next.Background = Frozen(0x14, 0xFF, 0xFF, 0xFF);
        next.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            ClosePanel();
            InjectAfterForegroundReturns(SystemState.NextInputMethod);
            RunLog.AppendFly("menubar: ime next (win+space)");
        };
        root.Children.Add(next);

        // 列表用 TSF 枚举出来的真实输入法（微信输入法/微软拼音/搜狗都在），
        // 选中项按"TSF 当前名字"判断——TIP 之间 HKL 是一样的，用 HKL 根本区分不出来。
        foreach (var ime in _imes.Take(8))
        {
            var active = !string.IsNullOrEmpty(_lastImeName) && ime.Name == _lastImeName;
            var item = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(10, 7, 10, 7),
                Margin = new Thickness(0, 0, 0, 2),
                Background = active ? Accent : Brushes.Transparent,
                Cursor = Cursors.Hand,
            };
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            // 图标和顶栏同一套来源（TSF 注册表 IconFile/IconIndex），取不到就不占位
            var icon = LoadImeIcon(ime.IconFile, ime.IconIndex);
            if (icon != null)
            {
                var img = new Image
                {
                    Source = icon, Width = 16, Height = 16, Margin = new Thickness(0, 0, 8, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(img, 0);
                g.Children.Add(img);
            }

            var label = new TextBlock
            {
                Text = ime.Name, FontSize = 12.5, Foreground = W90,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                Margin = new Thickness(0, 0, 16, 0),
            };
            Grid.SetColumn(label, icon != null ? 1 : 0);
            if (icon == null) Grid.SetColumnSpan(label, 2);
            g.Children.Add(label);

            var mark = new TextBlock
            {
                // 当前这一项右边标出"中/英"：顶栏图标不再表示中英，这里补上，Shift 切完能直接看到
                Text = active ? ("●" + (_lastImeModeText is "中" or "英" ? " " + _lastImeModeText : "")) : ime.Badge,
                FontSize = 10,
                Foreground = active ? Brushes.White : W65,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(mark, 2);
            g.Children.Add(mark);

            item.Child = g;
            if (!active)
            {
                item.MouseEnter += (_, _) => item.Background = HoverBg;
                item.MouseLeave += (_, _) => item.Background = Brushes.Transparent;
            }
            item.MouseLeftButtonUp += (_, e) => { e.Handled = true; ClosePanel(); SwitchIme(ime); };
            root.Children.Add(item);
        }
        root.Children.Add(new Border { Height = 1, Background = W12, Margin = new Thickness(2, 6, 2, 6) });
        var settings = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 7, 10, 7), Child = new TextBlock { Text = "输入法设置…", FontSize = 12.5, Foreground = W90 } };
        settings.MouseEnter += (_, _) => settings.Background = HoverBg;
        settings.MouseLeave += (_, _) => settings.Background = Brushes.Transparent;
        settings.MouseLeftButtonUp += (_, e) => { e.Handled = true; Process.Start(new ProcessStartInfo("ms-settings:keyboard") { UseShellExecute = true }); ClosePanel(); };
        root.Children.Add(settings);
        return root;
    }

    /// <summary>
    /// 切到指定输入法。TIP（微信输入法/微软拼音/搜狗）必须走 TSF ActivateProfile；
    /// PostMessage(WM_INPUTLANGCHANGEREQUEST) 只对传统 HKL 布局有效，对 TIP 完全无效 ——
    /// 以前点列表"没反应"就是踩了这一条。
    /// </summary>
    void SwitchIme(ImeProfiles.ImeInfo ime)
    {
        var (ok, how) = (false, "-");
        if (ime.IsTip) (ok, how) = ImeProfiles.Activate(ime);

        if (!ok && ime.Hkl != IntPtr.Zero)
        {
            // 传统键盘布局：先发给"点开面板之前"的前台窗口，不行再退回本线程
            var posted = SystemState.SwitchIme(_prevForeground, ime.Hkl);
            if (!posted) ActivateKeyboardLayout(ime.Hkl, 1 /* KLF_ACTIVATE */);
            ok = posted;
            how = posted ? "hkl-post" : "hkl-self";
        }

        _imeHkl = ime.Hkl;
        _imeName = ime.Name;
        _imeBadge = ime.Badge;
        _lastImeName = ime.Name;
        _lastIconFile = ime.IconFile;
        _lastIconIndex = ime.IconIndex;
        ApplyImeVisual(ime.IsChinese);
        RunLog.AppendFly($"menubar: ime -> {ime.Name} ({(ok ? how : "failed " + how)})");

        RecheckImeSoon(220);   // 以系统回读为准，纠正乐观显示
    }

    /// <summary>切完等一下再回读真实状态（切输入法不是同步完成的）。</summary>
    void RecheckImeSoon(int ms)
    {
        _sampler.Poke();                     // 让后台采样线程立刻按新状态采一次
        ImeProfiles.InvalidateLiveCache();   // 不清缓存就别指望回读到新值
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (IsLoaded) { _sampler.Poke(); RefreshImeLabel(); }
        };
        t.Start();
    }

    /// <summary>
    /// 面板收起后先把前台还给用户原来的窗口，再注入按键。
    /// 只"等一下"是不够的：点面板会让 MacDock 成为前台，前台回不掉时 Shift / Win+Space
    /// 就落在 MacDock 自己身上被吞掉 —— 用户看到的就是"点了没反应、切不回来"。
    /// </summary>
    void InjectAfterForegroundReturns(Action inject)
    {
        var target = _prevForeground;
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (target != IntPtr.Zero)
            {
                try
                {
                    Native.GetWindowThreadProcessId(target, out var pid);
                    if (pid != 0 && pid != (uint)Environment.ProcessId) RunningApps.Activate(target);
                }
                catch { /* 激活失败也照常注入，交给系统自己选目标 */ }
            }

            // 激活之后再等一小段，让系统把前台切过去，否则按键仍可能落在旧窗口
            var t2 = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(70) };
            t2.Tick += (_, _) =>
            {
                t2.Stop();
                try { inject(); } catch { }
                RecheckImeSoon(180);
            };
            t2.Start();
        };
        t.Start();
    }

    /// <summary>激活后台应用：优先原窗口（最小化先还原）。</summary>
    void ActivateApp(IntPtr hwnd)
    {
        ClosePanel();
        if (hwnd == IntPtr.Zero) return;
        ClearDockBadge(hwnd: hwnd);
        try { RunningApps.Activate(hwnd); } catch (Exception ex) { RunLog.AppendFly("menubar: activate failed " + ex.Message); }
    }

    /// <summary>
    /// 「点进去」= 把该应用在 Dock 图标上的未读角标清掉（计数和显示都在 Dock 那边，
    /// 这里只转发：顶栏小图标 / 面板行 / 托盘行点一下都算看过了）。
    /// </summary>
    static void ClearDockBadge(string? exe = null, IntPtr hwnd = default)
    {
        if (Application.Current?.MainWindow is not DockWindow dock) return;
        if (hwnd != IntPtr.Zero) dock.ClearAppBadgeByHwnd(hwnd);
        else dock.ClearAppBadgeByExe(exe);
    }

    // ================= 蓝牙 / 声音 / 后台应用 =================

    UIElement BuildBluetoothPanel()
    {
        var root = new StackPanel();
        var head = new Grid { Margin = new Thickness(2, 2, 2, 8) };
        head.Children.Add(new TextBlock { Text = "蓝牙", FontSize = 13, Foreground = W90, FontWeight = FontWeights.SemiBold });
        var state = new TextBlock { Text = _btOn ? "已开启" : "已关闭", FontSize = 11, Foreground = W65, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
        head.Children.Add(state);
        root.Children.Add(head);

        var toggle = Card(new Thickness(11, 9, 11, 9), 8);
        toggle.Cursor = Cursors.Hand;
        var tg = new Grid();
        tg.Children.Add(new TextBlock { Text = _btOn ? "关闭蓝牙" : "打开蓝牙", FontSize = 12.5, Foreground = W90, VerticalAlignment = VerticalAlignment.Center });
        var pill = new Border { Width = 34, Height = 20, CornerRadius = new CornerRadius(10), Background = _btOn ? Accent : Frozen(0x33, 0xFF, 0xFF, 0xFF), HorizontalAlignment = HorizontalAlignment.Right };
        pill.Child = new Shapes.Ellipse { Width = 16, Height = 16, Fill = Brushes.White, HorizontalAlignment = _btOn ? HorizontalAlignment.Right : HorizontalAlignment.Left, Margin = new Thickness(2) };
        tg.Children.Add(pill);
        toggle.Child = tg;
        toggle.MouseLeftButtonUp += async (_, e) =>
        {
            e.Handled = true;
            var target = !_btOn;
            var ok = await SystemState.SetBluetoothAsync(target);
            if (ok) _btOn = target;
            state.Text = _btOn ? "已开启" : "已关闭";
            ((TextBlock)((Grid)toggle.Child).Children[0]).Text = _btOn ? "关闭蓝牙" : "打开蓝牙";
            pill.Background = _btOn ? Accent : Frozen(0x33, 0xFF, 0xFF, 0xFF);
            ((Shapes.Ellipse)pill.Child).HorizontalAlignment = _btOn ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            _btIcon.Opacity = _btOn ? 1 : 0.45;
            RunLog.AppendFly($"menubar: bluetooth set={target} ok={ok}");
            await RefreshBluetoothDevicesAsync();
            RefreshPanel();
        };
        root.Children.Add(toggle);

        // 操作结果放设备列表上面：失败原因一眼能看到，不用滚到面板底部找一行灰字
        if (_btHint.Length > 0)
        {
            var hintCard = new Border
            {
                CornerRadius = new CornerRadius(8),
                Padding = new Thickness(9, 7, 9, 7),
                Margin = new Thickness(0, 2, 0, 6),
                Background = _btHintOk ? Frozen(0x24, 0x30, 0xD1, 0x58) : Frozen(0x2A, 0xFF, 0x9F, 0x0A),
                BorderBrush = _btHintOk ? Frozen(0x55, 0x30, 0xD1, 0x58) : Frozen(0x77, 0xFF, 0x9F, 0x0A),
                BorderThickness = new Thickness(1),
            };
            hintCard.Child = new TextBlock
            {
                Text = _btHint, FontSize = 11.5, Foreground = W90,
                TextWrapping = TextWrapping.Wrap,
            };
            root.Children.Add(hintCard);
        }

        // 设备列表是真数据（原来写死「Mac 键盘 / AirPods Pro / 鼠标」和电量，和本机毫无关系）
        root.Children.Add(new TextBlock { Text = "设备", FontSize = 11, Foreground = W65, Margin = new Thickness(2, 4, 2, 6) });
        if (_btDevices.Count == 0)
            root.Children.Add(new TextBlock
            {
                Text = _btOn ? "还没有配对过的设备" : "蓝牙已关闭",
                FontSize = 11, Foreground = W40, Margin = new Thickness(4, 0, 4, 6),
            });
        foreach (var d in _btDevices)
        {
            // 已连接的那台用和声音面板一样的"选中视觉"（淡蓝底 + 勾），一眼看出现在连的是谁
            // 副标题如实说清这台设备能不能在菜单里操作：BLE 设备走不了 bthprops，只能去系统设置
            var sub = d.Connected
                ? (d.IsClassic ? "已连接 · 右键可断开" : "已连接 · 需在系统设置里断开")
                : (d.IsClassic ? "未连接 · 右键可连接" : "未连接 · 需在系统设置里连接");
            var row = DeviceRow(d.Name, GBluetooth, sub, d.Connected, d.Connected);
            var dev = d;
            try { row.ContextMenu = BuildBluetoothMenu(dev); }
            catch (Exception ex) { RunLog.AppendFly("menubar: bt menu build fail " + ex.GetType().Name + ": " + ex.Message); }
            root.Children.Add(row);
        }

        if (_btHint.Length > 0)
            root.Children.Add(new TextBlock
            {
                Text = _btHint, FontSize = 10.5, Foreground = W65,
                TextWrapping = TextWrapping.Wrap, Margin = new Thickness(4, 2, 4, 6),
            });

        var settings = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 4, 0, 0) };
        settings.Child = new TextBlock { Text = "蓝牙设置…", FontSize = 12.5, Foreground = W90 };
        settings.MouseEnter += (_, _) => settings.Background = HoverBg;
        settings.MouseLeave += (_, _) => settings.Background = Brushes.Transparent;
        settings.MouseLeftButtonUp += (_, e) => { e.Handled = true; Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true }); ClosePanel(); };
        root.Children.Add(settings);
        return root;
    }

    /// <summary>
    /// 一行设备。selected=true 时是"当前在用的那个"（默认输出设备 / 已连接的蓝牙设备）：
    /// 淡蓝底 + 蓝色描边 + 右侧一个勾，和未选中的行一眼能区分开（用户 12-02 要的选中效果）。
    /// </summary>
    Border DeviceRow(string name, string? iconData, string sub, bool connected, bool selected = false)
    {
        var card = selected
            ? new Border
            {
                Background = Frozen(0x26, 0x0A, 0x84, 0xFF),
                BorderBrush = Frozen(0x59, 0x0A, 0x84, 0xFF),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(13),
                Padding = new Thickness(11, 8, 11, 8),
                Margin = new Thickness(0, 0, 0, 6),
            }
            : Card(new Thickness(11, 8, 11, 8), 6);
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(9) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        UIElement ico = iconData != null
            ? Glyph(iconData, 15, 1.5, connected ? W90 : W40)
            : new Shapes.Ellipse { Width = 8, Height = 8, Fill = W40 };
        // 图标垫一个浅色圆角底：行高更整齐，和右侧文字有呼吸感（原来裸图标贴着文字）
        var icoHost = new Border
        {
            Width = 26, Height = 26, CornerRadius = new CornerRadius(8),
            Background = Frozen(0x16, 0xFF, 0xFF, 0xFF),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new ContentControl
            {
                Content = ico,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        Grid.SetColumn(icoHost, 0);
        g.Children.Add(icoHost);
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = name, FontSize = 12, Foreground = W90, TextTrimming = TextTrimming.CharacterEllipsis });
        if (!string.IsNullOrEmpty(sub)) text.Children.Add(new TextBlock { Text = sub, FontSize = 10.5, Foreground = W65, Margin = new Thickness(0, 1, 0, 0) });
        Grid.SetColumn(text, 2);
        g.Children.Add(text);
        if (selected)
        {
            var check = new TextBlock
            {
                Text = "✓", FontSize = 12.5, Foreground = Accent, FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0),
                IsHitTestVisible = false,
            };
            System.Windows.Automation.AutomationProperties.SetName(check, "当前选中");
            Grid.SetColumn(check, 3);
            g.Children.Add(check);
        }
        card.Child = g;
        return card;
    }

    /// <summary>
    /// 蓝牙设备的右键菜单：连接 / 断开 / 解除配对 / 蓝牙设置（和 WiFi 那行的操作习惯一致）。
    /// 连接/断开走 bthprops 的服务开关；纯 BLE 设备没有服务状态，会如实提示失败，不假装成功。
    /// </summary>
    ContextMenu BuildBluetoothMenu(SystemState.BtDevice d)
    {
        var (menuStyle, itemStyle) = ContextMenuStyles();
        var menu = new ContextMenu { Style = menuStyle };

        MenuItem Make(string header, bool enabled = true)
        {
            var mi = new MenuItem { Header = header, Style = itemStyle, IsEnabled = enabled };
            menu.Items.Add(mi);
            return mi;
        }

        Make(d.Connected ? "● 已连接" : "○ 未连接", false);

        // 连接/断开走 bthprops 的经典蓝牙服务开关，只有经典设备（BTHENUM）找得到。
        // 纯 BLE 设备（BTHLE\DEV_…，如 MX Master 3 走 BLE 连接时）在这套 API 里根本不存在，
        // 做成可点只会"点了没反应"，所以直接禁用并说明去系统设置。
        if (!d.IsClassic)
            Make("这台是 BLE 设备，Windows 没有公开的断开接口", false);

        var connect = Make("连接", d.IsClassic && !d.Connected);
        connect.Click += async (_, _) =>
        {
            var (ok, note) = SystemState.SetBluetoothDeviceConnected(d.Address, true);
            await AfterBluetoothActionAsync(d.Name, ok, note, "连接");
        };

        var disconnect = Make("断开", d.IsClassic && d.Connected);
        disconnect.Click += async (_, _) =>
        {
            var (ok, note) = SystemState.SetBluetoothDeviceConnected(d.Address, false);
            await AfterBluetoothActionAsync(d.Name, ok, note, "断开");
        };

        Make("", false).Visibility = Visibility.Collapsed;

        var unpair = Make("解除配对…");
        unpair.Click += async (_, _) =>
        {
            var (ok, note) = await SystemState.UnpairBluetoothAsync(d.Id, d.Name);
            await AfterBluetoothActionAsync(d.Name, ok, note, "解除配对");
        };

        var settings = Make(d.Connected ? "在系统设置里断开…" : "在系统设置里连接…");
        settings.Click += (_, _) =>
        {
            Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
            ClosePanel();
        };

        menu.Opened += (_, _) => RunLog.AppendFly(
            $"menubar: bt menu open for {d.Name} connected={d.Connected} classic={d.IsClassic} addr={d.Address:X12}");
        return menu;
    }

    /// <summary>蓝牙操作收尾：留痕 + 面板上给一句结果（失败不假装成功），再等系统状态刷新后重画。</summary>
    async Task AfterBluetoothActionAsync(string name, bool ok, string note, string action)
    {
        RunLog.AppendFly($"menubar: bt {action} \"{name}\" ok={ok} {note}");
        _btHintOk = ok;
        var stamp = DateTime.Now.ToString("HH:mm");
        _btHint = ok ? $"{stamp} {note}" : $"{stamp} {action}失败：{note}";
        await Task.Delay(ok ? 1200 : 150);
        await RefreshBluetoothDevicesAsync();
        RefreshPanel();
    }

    UIElement BuildSoundPanel()
    {
        var root = new StackPanel();
        root.Children.Add(new TextBlock { Text = "声音", FontSize = 13, Foreground = W90, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 2, 2, 8) });

        // 音量滑块真的调系统音量（原来只改了图标，声音一点没变）
        root.Children.Add(VolumeSlider());

        // 输出设备：真实端点列表，默认那台打「默认输出」，点一下就切过去
        root.Children.Add(new TextBlock { Text = "输出设备", FontSize = 11, Foreground = W65, Margin = new Thickness(2, 4, 2, 6) });
        _audioDevices = SystemState.GetRenderDevices();
        if (_audioDevices.Count == 0)
            root.Children.Add(new TextBlock { Text = "没有可用的播放设备", FontSize = 11, Foreground = W40, Margin = new Thickness(4, 0, 4, 6) });
        foreach (var d in _audioDevices)
        {
            var row = DeviceRow(d.Name, null, d.IsDefault ? "默认输出" : "点击切换为默认输出", true, d.IsDefault);
            if (!d.IsDefault)
            {
                var id = d.Id;
                row.Cursor = Cursors.Hand;
                row.MouseEnter += (_, _) => row.Background = HoverBg;
                row.MouseLeave += (_, _) => row.Background = CardBg;
                row.MouseLeftButtonUp += (_, e) =>
                {
                    e.Handled = true;
                    if (SystemState.SetDefaultRenderDevice(id))
                    {
                        RunLog.AppendFly($"menubar: audio default -> {d.Name}");
                        _volume = SystemState.TryGetVolume(out var v2) ? v2 : _volume;
                        UpdateVolumeIcon();
                        RefreshPanel();
                    }
                    else
                    {
                        // 系统不认这套接口时退回系统声音设置，别让点击像没发生
                        RunLog.AppendFly("menubar: audio default switch failed -> open settings");
                        Process.Start(new ProcessStartInfo("ms-settings:sound") { UseShellExecute = true });
                        ClosePanel();
                    }
                };
            }
            root.Children.Add(row);
        }
        return root;
    }

    /// <summary>
    /// 「后台应用」面板：真实的 Windows 托盘图标。
    ///   ­左键 = 托盘程序自己的左键行为，并且能进它的主窗口就切过去；
    ///   右键 = 把右键转发给托盘程序，弹出它自己的菜单（和右下角托盘一致），而不是我们自造的几项。
    /// </summary>
    UIElement BuildAppsPanel()
    {
        var root = new StackPanel();
        var head = new Grid { Margin = new Thickness(2, 2, 2, 8) };
        head.Children.Add(new TextBlock { Text = "后台应用", FontSize = 13, Foreground = W90, FontWeight = FontWeights.SemiBold });
        head.Children.Add(new TextBlock
        {
            Text = $"托盘 {_trays.Count} · 应用 {_apps.Count(x => !_hiddenApps.Contains(x.Exe))}",
            FontSize = 10.5, Foreground = W65,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
        });
        root.Children.Add(head);

        // ---- 第一组：系统托盘图标（右键 = 程序自己的菜单） ----
        if (_trays.Count == 0)
        {
            root.Children.Add(new TextBlock
            {
                Text = "现在没有第三方托盘图标", FontSize = 11, Foreground = W40,
                Margin = new Thickness(4, 2, 4, 6),
            });
        }
        foreach (var t in _trays)
        {
            var icon = t;
            var row = TrayRow(icon.Name, icon.Exe, () => OpenTrayApp(icon, false),
                p => OpenTrayApp(icon, true, p), IsFlashing(icon.Exe));
            root.Children.Add(row);
        }

        // ---- 第二组：运行中的应用（有窗口的程序，点了就进窗口） ----
        // 已经在托盘组里出现的程序不再重复列一遍；默认只显示前几个，其余折叠。
        var trayPids = new HashSet<uint>(_trays.Select(t => t.Pid));
        var trayExes = new HashSet<string>(_trays.Select(t => t.Exe ?? ""), StringComparer.OrdinalIgnoreCase);
        var running = _apps.Where(x =>
        {
            if (_hiddenApps.Contains(x.Exe)) return false;
            Native.GetWindowThreadProcessId(x.Hwnd, out var pid);
            return !trayPids.Contains(pid) && !trayExes.Contains(x.Exe ?? "");
        }).ToList();
        if (running.Count > 0)
        {
            root.Children.Add(new Border { Height = 1, Background = W12, Margin = new Thickness(2, 6, 2, 6) });
            var h2 = new Grid { Margin = new Thickness(2, 0, 2, 4) };
            h2.Children.Add(new TextBlock { Text = "运行中的应用", FontSize = 11, Foreground = W65 });
            h2.Children.Add(new TextBlock
            {
                Text = running.Count + " 个", FontSize = 10.5, Foreground = W40,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            });
            root.Children.Add(h2);

            const int Fold = 6;
            var shown = _appsExpanded ? running : running.Take(Fold).ToList();
            foreach (var a in shown)
            {
                var app = a;
                var row = TrayRow(app.Name, app.Exe,
                    () => ActivateApp(app.Hwnd),
                    p => ShowAppContextMenu(app, p),
                    IsFlashing(app.Exe));
                root.Children.Add(row);
            }

            if (running.Count > Fold)
            {
                var more = new Border
                {
                    CornerRadius = new CornerRadius(7), Padding = new Thickness(8, 5, 8, 5),
                    Margin = new Thickness(0, 2, 0, 0), Cursor = Cursors.Hand, Background = Brushes.Transparent,
                    Child = new TextBlock
                    {
                        Text = _appsExpanded ? "收起 ▴" : $"还有 {running.Count - Fold} 个 ▾",
                        FontSize = 11, Foreground = W65, HorizontalAlignment = HorizontalAlignment.Center,
                    },
                };
                more.MouseEnter += (_, _) => more.Background = HoverBg;
                more.MouseLeave += (_, _) => more.Background = Brushes.Transparent;
                more.MouseLeftButtonUp += (_, e) =>
                {
                    e.Handled = true;
                    _appsExpanded = !_appsExpanded;
                    RefreshPanel();
                };
                root.Children.Add(more);
            }
        }
        return root;
    }

    /// <summary>「后台应用」面板里运行中的应用是否展开全部（默认折叠到前 6 个）。</summary>
    bool _appsExpanded;

    /// <summary>面板里的一行：图标 + 名字；左键、右键各自有行为，闪动时整行泛蓝。</summary>
    Border TrayRow(string name, string exe, Action onLeft, Action<(int X, int Y)> onRight, bool flashing)
    {
        var row = new Border
        {
            CornerRadius = new CornerRadius(7), Padding = new Thickness(7, 3, 7, 3),
            Margin = new Thickness(0, 0, 0, 1), Cursor = Cursors.Hand, Background = Brushes.Transparent,
        };
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var ico = AppIcon(exe, name, 20, 0);
        Grid.SetColumn(ico, 0);
        g.Children.Add(ico);
        var label = new TextBlock
        {
            Text = name, FontSize = 12, Foreground = W90,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        };
        Grid.SetColumn(label, 2);
        g.Children.Add(label);
        row.Child = g;

        var normal = flashing ? Frozen(0x2E, 0x0A, 0x84, 0xFF) : Brushes.Transparent;
        row.Background = normal;
        row.MouseEnter += (_, _) => { if (!flashing) row.Background = HoverBg; };
        row.MouseLeave += (_, _) => row.Background = normal;
        row.MouseLeftButtonUp += (_, e) => { e.Handled = true; onLeft(); };
        row.MouseRightButtonUp += (_, e) => { e.Handled = true; onRight(GdiPoint(row)); };
        return row;
    }

    /// <summary>
    /// 拿不到真实光标时，菜单该弹在哪（物理像素）：跟着顶栏走 ——
    /// 顶栏在顶部就弹右上角，顶栏让到底部就弹右下角（否则菜单会孤零零飘在屏幕顶上）。
    /// </summary>
    (int X, int Y) FallbackMenuPoint()
    {
        var dpi = ScreenDpiScale;
        var x = (int)Math.Round(Native.GetSystemMetrics(Native.SM_CXSCREEN) - 60 * dpi);
        var y = _bottomMode
            ? (int)Math.Round((Top + Height / 2) * dpi)
            : (int)Math.Round(40 * dpi);
        return (x, y);
    }

    /// <summary>
    /// 运行中应用的右键菜单。
    /// 第一优先：这个程序在系统托盘里有图标 → 直接转发右键，让**它自己**弹出自己的菜单
    ///          （微信/QQ/OneDrive 都是这样，和右下角托盘右键完全一致）。
    ///          转发是否成功有真实检测（对方进程有没有弹出 #32768 菜单窗），弹出来就不再多此一举；
    ///          三种转发方式都没弹出菜单时，才退回下面这份通用菜单。
    /// 退路：纯窗口程序（没有托盘图标，Windows 里本来就没有"它自己的菜单"）→ 给一份任务栏右键那类常用操作。
    /// </summary>
    void ShowAppContextMenu((string Name, string Exe, IntPtr Hwnd) app, (int X, int Y) at)
    {
        if (at.X == 0 && at.Y == 0)
            at = FallbackMenuPoint();

        Native.GetWindowThreadProcessId(app.Hwnd, out var pid);
        var tray = _trays.FirstOrDefault(t => t.Pid == pid)
                   ?? _trays.FirstOrDefault(t => string.Equals(t.Exe, app.Exe, StringComparison.OrdinalIgnoreCase));

        if (tray != null)
        {
            // 有托盘图标：走和托盘行完全一样的转发流程（面板不关、只临时取消置顶、慢菜单多等一会儿）
            _ = ForwardTrayRightAsync(tray, at.X, at.Y, () => BuildAppMenu(app));
            return;
        }

        RunLog.AppendFly($"menubar: app right -> builtin menu app={app.Name} tray=none");
        var menu = BuildAppMenu(app);
        menu.PlacementTarget = _panel ?? (UIElement)this;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.Closed += (_, _) =>
        {
            // 右键菜单收起后，面板恢复"失焦自动关闭"，并按需恢复置顶
            _panel?.HoldForMenu(false);
            try { if (_panel != null) _panel.Topmost = true; } catch { }
        };
        menu.IsOpen = true;
    }

    /// <summary>
    /// 右键转发用的锚点（物理像素）：优先用真实光标位置 —— 用户就是在那儿点的，菜单贴着它弹出，
    /// 指针不用动；读不到光标才退到元素中心。
    /// </summary>
    static (int X, int Y) GdiPoint(FrameworkElement el)
    {
        try
        {
            if (Native.GetCursorPos(out var cp)) return (cp.X, cp.Y);
        }
        catch { /* 退到元素中心 */ }
        try
        {
            var p = el.PointToScreen(new Point(el.ActualWidth / 2, el.ActualHeight / 2));
            return ((int)Math.Round(p.X), (int)Math.Round(p.Y));
        }
        catch { return (0, 0); }
    }

    // ================= 小工具 =================

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern uint ExtractIconEx(string file, int index, IntPtr[] large, IntPtr[] small, uint count);

    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    static extern bool SetCursorPos(int x, int y);

    Border Item(UIElement content, Action? onClick, string tip = "", Thickness? padding = null)
    {
        var b = new Border
        {
            Height = 22,
            CornerRadius = new CornerRadius(6),
            Padding = padding ?? new Thickness(7, 0, 7, 0),
            Child = content,
            Background = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = onClick != null ? Cursors.Hand : Cursors.Arrow,
        };
        if (!string.IsNullOrEmpty(tip))
        {
            b.ToolTip = tip;
            // 读屏/自动化脚本按名字找得到（顶栏图标本身没有文字）
            System.Windows.Automation.AutomationProperties.SetName(b, tip);
        }
        b.MouseEnter += (_, _) => b.Background = HoverBg;
        b.MouseLeave += (_, _) => b.Background = Brushes.Transparent;
        if (onClick != null)
            b.MouseLeftButtonUp += (_, e) => { e.Handled = true; onClick(); };
        return b;
    }

    static TextBlock Text(string s, double size, Brush fg) => new() { Text = s, FontSize = size, Foreground = fg, VerticalAlignment = VerticalAlignment.Center };

    /// <summary>
    /// 顶栏的一个「真按钮」（外观和 Item() 完全一致）。角标用它而不是 Border 版 Item()：
    /// Button 有 AutomationPeer，读屏软件和自动化脚本能按名字找到并 Invoke，键盘也能 Tab 过来回车触发。
    /// </summary>
    Button ItemButton(UIElement content, Action onClick, string tip, Thickness padding)
    {
        var b = new Button
        {
            Height = 22,
            Padding = padding,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
            Content = content,
            ToolTip = tip,
            Focusable = true,
        };
        var shell = new FrameworkElementFactory(typeof(Border));
        shell.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        shell.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(BackgroundProperty));
        shell.SetValue(Border.PaddingProperty, new TemplateBindingExtension(PaddingProperty));
        shell.AppendChild(new FrameworkElementFactory(typeof(ContentPresenter)));
        b.Template = new ControlTemplate(typeof(Button)) { VisualTree = shell };
        if (!string.IsNullOrEmpty(tip)) System.Windows.Automation.AutomationProperties.SetName(b, tip);
        b.MouseEnter += (_, _) => b.Background = HoverBg;
        b.MouseLeave += (_, _) => b.Background = Brushes.Transparent;
        b.Click += (_, _) => onClick();
        return b;
    }

    /// <summary>macOS 风格细滚动条：4px 圆角胶囊，悬停/拖动变亮变粗，无箭头按钮。面板内所有 ScrollBar 共用。</summary>
    internal static Style ThinScrollBarStyle()
    {
        const string xaml = @"
<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'
       xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'
       TargetType='{x:Type ScrollBar}'>
  <Setter Property='Width' Value='10'/>
  <Setter Property='MinWidth' Value='10'/>
  <Setter Property='Background' Value='Transparent'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='{x:Type ScrollBar}'>
        <Grid Background='Transparent'>
          <Track x:Name='PART_Track' IsDirectionReversed='True' Focusable='False'>
            <Track.DecreaseRepeatButton>
              <RepeatButton Command='{x:Static ScrollBar.PageUpCommand}' Focusable='False' Opacity='0'/>
            </Track.DecreaseRepeatButton>
            <Track.Thumb>
              <Thumb>
                <Thumb.Template>
                  <ControlTemplate TargetType='{x:Type Thumb}'>
                    <!-- 固定长度的短胶囊：WPF 默认会把 thumb 拉成按内容比例的长度，
                         内容只溢出一点时就是一条几乎贯穿面板的长线（用户 12-02 反馈：太长好丑）。
                         这里让 Thumb 自己透明、内部胶囊固定 56px 贴着轨道顶部走（拖动/滚动位置照旧）。 -->
                    <Grid Background='Transparent' ClipToBounds='True'>
                      <Border x:Name='ThumbBorder' Width='4' Height='56' CornerRadius='2'
                              Background='#45FFFFFF' HorizontalAlignment='Center' VerticalAlignment='Top'/>
                    </Grid>
                    <ControlTemplate.Triggers>
                      <Trigger Property='IsMouseOver' Value='True'>
                        <Setter TargetName='ThumbBorder' Property='Width' Value='6'/>
                        <Setter TargetName='ThumbBorder' Property='Background' Value='#75FFFFFF'/>
                      </Trigger>
                      <Trigger Property='IsDragging' Value='True'>
                        <Setter TargetName='ThumbBorder' Property='Width' Value='6'/>
                        <Setter TargetName='ThumbBorder' Property='Background' Value='#9AFFFFFF'/>
                      </Trigger>
                    </ControlTemplate.Triggers>
                  </ControlTemplate>
                </Thumb.Template>
              </Thumb>
            </Track.Thumb>
            <Track.IncreaseRepeatButton>
              <RepeatButton Command='{x:Static ScrollBar.PageDownCommand}' Focusable='False' Opacity='0'/>
            </Track.IncreaseRepeatButton>
          </Track>
        </Grid>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>";
        var style = (Style)System.Windows.Markup.XamlReader.Parse(xaml);
        return style;
    }

    static Shapes.Path Glyph(string data, double size = 15, double thickness = 1.5, Brush? stroke = null) => new()
    {
        Data = Geometry.Parse(data),
        Stroke = stroke ?? W90,
        StrokeThickness = thickness,
        StrokeStartLineCap = PenLineCap.Round,
        StrokeEndLineCap = PenLineCap.Round,
        StrokeLineJoin = PenLineJoin.Round,
        Fill = Brushes.Transparent,
        Width = size,
        Height = size,
        Stretch = Stretch.Uniform,
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };

    UIElement ControlCenterIcon()
    {
        // 矢量精确绘制：两条药丸 + 各一个实心圆（比之前收小一档）
        var pills = new GeometryGroup();
        pills.Children.Add(new RectangleGeometry(new Rect(0.65, 0.65, 13.7, 5.4), 2.7, 2.7));
        pills.Children.Add(new RectangleGeometry(new Rect(0.65, 8.15, 13.7, 5.4), 2.7, 2.7));
        var dots = new GeometryGroup();
        dots.Children.Add(new EllipseGeometry(new Point(10.6, 3.35), 1.55, 1.55));
        dots.Children.Add(new EllipseGeometry(new Point(4.4, 10.85), 1.55, 1.55));

        var g = new Grid { Width = 15, Height = 14 };
        // 两个 Path 都记下来：底部模式换成浅色底座时要改成近黑
        _ccPill = new Shapes.Path { Data = pills, Stroke = _barIconBrush, StrokeThickness = 1.25, Fill = Brushes.Transparent };
        _ccDots = new Shapes.Path { Data = dots, Fill = _barIconBrush };
        g.Children.Add(_ccPill);
        g.Children.Add(_ccDots);
        return g;
    }

    static Border Card(Thickness pad) => new()
    {
        Background = CardBg,
        BorderBrush = CardStroke,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(13),
        Padding = pad,
    };

    static Border Card(Thickness pad, double marginBottom) => new()
    {
        Background = CardBg,
        BorderBrush = CardStroke,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(13),
        Padding = pad,
        Margin = new Thickness(0, 0, 0, marginBottom),
    };

    static Border MiniCard(string title, string sub)
    {
        var body = new StackPanel();
        body.Children.Add(new TextBlock { Text = title, FontSize = 12, Foreground = W90 });
        body.Children.Add(new TextBlock { Text = sub, FontSize = 10.5, Foreground = W65, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis });
        return new Border
        {
            Background = CardBg,
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(10, 8, 10, 8),
            Margin = new Thickness(0, 0, 0, 9),
            Child = body,
        };
    }

    Border VolumeSlider()
    {
        bool available = SystemState.TryGetVolume(out var current);
        if (available) _volume = current;
        return SliderRow(Glyph(GVolHigh, 16, 1.5), current, v =>
        {
            if (!SystemState.TrySetVolume(v)) return false;
            _volume = v;
            ActivityIsland.Volume(v);
            UpdateVolumeIcon();
            return true;
        }, enabled: available, hint: "未检测到音频输出设备，请连接后重新打开面板");
    }

    Border SliderRow(UIElement icon, double value, Func<double, bool> onChanged, bool enabled = true, string? hint = null, int intervalMs = 45)
    {
        var card = Card(new Thickness(11, 8, 11, 8), 9);
        if (!enabled)
        {
            card.Opacity = 0.45;
            card.ToolTip = hint;
        }
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(9) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var iconHost = new ContentControl { Content = icon, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(iconHost, 0);
        g.Children.Add(iconHost);

        var track = new Border
        {
            Height = 22,
            CornerRadius = new CornerRadius(11),
            Background = Frozen(0x26, 0xFF, 0xFF, 0xFF),
            ClipToBounds = true,
            Cursor = Cursors.Hand,
        };
        var fill = new Border
        {
            HorizontalAlignment = HorizontalAlignment.Left,
            CornerRadius = new CornerRadius(11),
            Background = new LinearGradientBrush(Color.FromArgb(0xF2, 255, 255, 255), Color.FromArgb(0xC8, 255, 255, 255), 90),
        };
        var trackGrid = new Grid();
        trackGrid.Children.Add(fill);
        track.Child = trackGrid;
        Grid.SetColumn(track, 2);
        g.Children.Add(track);

        if (enabled)
        {
            BindSlider(track, fill, value, onChanged, intervalMs);
        }
        else
        {
            track.Cursor = Cursors.Arrow;
            track.IsHitTestVisible = false;
            void ApplyDisabled() => fill.Width = Math.Max(0, track.ActualWidth * value / 100.0);
            track.SizeChanged += (_, _) => ApplyDisabled();
            ApplyDisabled();
        }
        card.Child = g;
        return card;
    }

    static void BindSlider(Border track, Border fill, double value, Func<double, bool> onChanged, int intervalMs)
    {
        void Apply() => fill.Width = Math.Max(0, track.ActualWidth * value / 100.0);
        track.SizeChanged += (_, _) => Apply();

        var drag = false;
        double confirmed = value;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(intervalMs) };
        void Commit()
        {
            timer.Stop();
            if (value == confirmed) return;
            if (onChanged(value))
            {
                confirmed = value;
                track.ToolTip = null;
            }
            else
            {
                value = confirmed;
                track.ToolTip = "设备未响应，已恢复上次确认的数值";
                Apply();
            }
        }
        timer.Tick += (_, _) => Commit();
        track.Unloaded += (_, _) => timer.Stop();
        void Set(Point p)
        {
            var w = Math.Max(1, track.ActualWidth);
            value = Math.Max(0, Math.Min(100, p.X / w * 100));
            if (!timer.IsEnabled) timer.Start();
            Apply();
        }
        track.MouseLeftButtonDown += (_, e) =>
        {
            drag = true;
            track.CaptureMouse();
            Set(e.GetPosition(track));
            e.Handled = true;
        };
        track.MouseMove += (_, e) => { if (drag) Set(e.GetPosition(track)); };
        track.MouseLeftButtonUp += (_, _) => { drag = false; track.ReleaseMouseCapture(); Commit(); };
        track.LostMouseCapture += (_, _) => { drag = false; Commit(); };
        Apply();
    }

    /// <summary>可点击的后台应用图标：点一下激活对应窗口。</summary>
    UIElement AppIconButton((string Name, string Exe, IntPtr Hwnd) app, double size, double marginRight)
    {
        var inner = AppIcon(app.Exe, app.Name, size, 0);
        var b = new Border
        {
            Child = inner,
            CornerRadius = new CornerRadius(size / 4),
            Margin = new Thickness(0, 0, marginRight, marginRight),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = app.Name,
        };
        b.MouseEnter += (_, _) => b.Opacity = 0.82;
        b.MouseLeave += (_, _) => b.Opacity = 1;
        b.MouseLeftButtonUp += (_, e) => { e.Handled = true; ActivateApp(app.Hwnd); };
        b.ContextMenu = BuildAppMenu(app);
        return b;
    }

    /// <summary>转发原生菜单期间临时取消面板置顶：否则 Topmost 的面板会盖住程序自己的菜单。</summary>
    void SuspendPanelTopmost()
    {
        try { if (_panel != null) _panel.Topmost = false; } catch { /* 面板已关就算了 */ }
    }

    /// <summary>过一会儿把面板恢复置顶（原生菜单消失后列表照常留在最上层）。</summary>
    void ResumePanelTopmostLater(int ms)
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            try { if (_panel != null) _panel.Topmost = true; } catch { /* 面板已关就算了 */ }
        };
        t.Start();
    }

    /// <summary>过一会儿解除"面板失焦不关闭"的锁定（原生菜单关掉后恢复正常行为）。</summary>
    void ReleaseHoldLater(int ms)
    {
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            _panel?.HoldForMenu(false);
        };
        t.Start();
    }

    /// <summary>
    /// 没有托盘图标的窗口程序，右键给一份任务栏右键那种常用操作。
    ///
    /// 说明：截图里那种「打开主窗口 / 清除任务栏角标 / 重启服务 / 退出」只能由**程序自己**提供 ——
    /// 那就是托盘菜单（托盘程序走 OpenTrayApp 转发，已经是它自己的菜单了）。
    /// 普通窗口程序 Windows 自己也只给通用项（固定、关闭、最近打开的文件），没有"每程序不同"的 API；
    /// 这里把程序名、窗口标题、该程序的其它窗口都列出来，至少每项内容是真的不同。
    /// </summary>
    ContextMenu BuildAppMenu((string Name, string Exe, IntPtr Hwnd) app)
    {
        var menu = new ContextMenu();

        // 顶部：程序名 + 这个窗口的标题（不同应用/不同窗口本来就不一样）
        menu.Items.Add(new MenuItem { Header = app.Name, IsEnabled = false, FontWeight = FontWeights.SemiBold });
        var winTitle = WindowTitle(app.Hwnd);
        if (winTitle.Length > 0 && !string.Equals(winTitle, app.Name, StringComparison.OrdinalIgnoreCase))
            menu.Items.Add(new MenuItem { Header = "  " + Shorten(winTitle, 42), IsEnabled = false, FontSize = 11 });
        menu.Items.Add(new Separator());

        // 该程序的所有窗口：多窗口时可以单独切过去（每个窗口标题不同）
        var wins = WindowsOfProcess(app.Hwnd);
        if (wins.Count > 1)
        {
            foreach (var w in wins.Take(8))
            {
                var wnd = w;
                var mi = new MenuItem { Header = Shorten(WindowTitle(wnd), 34) };
                mi.Click += (_, _) => ActivateApp(wnd);
                menu.Items.Add(mi);
            }
            menu.Items.Add(new Separator());
        }

        var miActivate = new MenuItem { Header = "显示 / 激活" };
        miActivate.Click += (_, _) => ActivateApp(app.Hwnd);

        var miMin = new MenuItem { Header = "最小化" };
        miMin.Click += (_, _) => { Native.MinimizeWindow(app.Hwnd); ClosePanel(); };

        var miMax = new MenuItem { Header = Native.IsZoomed(app.Hwnd) ? "向下还原" : "最大化" };
        miMax.Click += (_, _) =>
        {
            Native.ShowWindow(app.Hwnd, Native.IsZoomed(app.Hwnd) ? Native.SW_RESTORE : Native.SW_SHOWMAXIMIZED);
            ClosePanel();
        };

        var miClose = new MenuItem { Header = "关闭窗口" };
        miClose.Click += (_, _) => { PostMessage(app.Hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero); ClosePanel(); };

        var miLocate = new MenuItem { Header = "打开文件所在位置" };
        miLocate.Click += (_, _) =>
        {
            try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{app.Exe}\"") { UseShellExecute = true }); }
            catch (Exception ex) { RunLog.AppendFly("menubar: locate failed " + ex.Message); }
            ClosePanel();
        };

        var miCopy = new MenuItem { Header = "复制程序路径" };
        miCopy.Click += (_, _) =>
        {
            try { Clipboard.SetText(app.Exe); } catch { }
            ClosePanel();
        };

        var miKill = new MenuItem { Header = "结束任务" };
        miKill.Click += (_, _) =>
        {
            try
            {
                Native.GetWindowThreadProcessId(app.Hwnd, out var pid);
                if (pid != 0) Process.GetProcessById((int)pid).Kill();
                RunLog.AppendFly($"menubar: kill pid={pid} app={app.Name}");
            }
            catch (Exception ex) { RunLog.AppendFly("menubar: kill failed " + ex.Message); }
            ClosePanel();
        };

        var miRemove = new MenuItem { Header = "从菜单栏隐藏" };
        miRemove.Click += (_, _) => { _hiddenApps.Add(app.Exe); RebuildAppIcons(); RefreshPanel(); };

        menu.Items.Add(miActivate);
        menu.Items.Add(new Separator());
        menu.Items.Add(miMin);
        menu.Items.Add(miMax);
        menu.Items.Add(miClose);
        menu.Items.Add(new Separator());
        menu.Items.Add(miLocate);
        menu.Items.Add(miCopy);
        menu.Items.Add(new Separator());
        menu.Items.Add(miKill);
        menu.Items.Add(miRemove);
        ApplyDarkMenuStyle(menu);
        return menu;
    }

    /// <summary>把自建菜单（应用菜单/托盘兜底菜单）套上和 WiFi/蓝牙菜单同一套深色样式，免得在深色面板上弹出一张浅灰默认菜单。</summary>
    static void ApplyDarkMenuStyle(ContextMenu menu)
    {
        var (menuStyle, itemStyle) = ContextMenuStyles();
        if (menuStyle != null) menu.Style = menuStyle;
        if (itemStyle == null) return;
        foreach (var o in menu.Items)
            if (o is MenuItem mi) mi.Style = itemStyle;
    }

    static string WindowTitle(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return "";
        var len = Native.GetWindowTextLength(hwnd);
        if (len <= 0) return "";
        var sb = new StringBuilder(len + 1);
        Native.GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString();
    }

    static string Shorten(string s, int max) => s.Length <= max ? s : s.Substring(0, max - 1) + "…";

    /// <summary>同一进程的所有可见顶层窗口（多窗口应用右键时能分别切过去）。</summary>
    static List<IntPtr> WindowsOfProcess(IntPtr anyHwnd)
    {
        var list = new List<IntPtr>();
        if (anyHwnd == IntPtr.Zero) return list;
        Native.GetWindowThreadProcessId(anyHwnd, out var pid);
        if (pid == 0) return list;
        Native.EnumWindows((h, _) =>
        {
            if (!Native.IsWindowVisible(h) || Native.GetWindowTextLength(h) == 0) return true;
            // 同进程的菜单/下拉（owned popup）不是"第二个窗口"，别让它混进右键切换列表
            if (RunningApps.IsOwnedPopup(h)) return true;
            Native.GetWindowThreadProcessId(h, out var p);
            if (p == pid) list.Add(h);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// <summary>图标只提取一次：SHGetFileInfo 每次几十毫秒，面板每次重开会明显卡顿。走 Shortcuts 共享缓存。</summary>
    ImageSource? CachedIcon(string exe) => Shortcuts.IconForPathCached(exe);

    void RebuildAppIcons()
    {
        // 顶栏那排小图标 = 用户在设置里自己添加的快捷应用（点了打开/唤到前台）；
        // 有通知在闪动的应用即使没被添加，也会照旧补一个到这一排按原来的方式闪。
        _appIconsPanel.Children.Clear();

        // 过期的闪烁记录先清掉，否则"补到顶栏的闪动图标"会一直挂着
        var now = DateTime.UtcNow;
        foreach (var k in _flashUntil.Where(kv => kv.Value <= now).Select(kv => kv.Key).ToList())
            _flashUntil.Remove(k);

        var quickApps = AppSettings.Current.BarQuickApps;
        _quickAppsSig = string.Join("\n", quickApps);

        var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var exe in quickApps)
        {
            if (string.IsNullOrWhiteSpace(exe) || shown.Contains(exe)) continue;
            shown.Add(exe);
            _appIconsPanel.Children.Add(MenuBarAppIcon(exe, IsFlashing(exe)));
        }

        // 来消息/请求注意、但不在快捷列表里的程序，补一个到顶栏（保持原来的闪动显示）。
        // 最多再补 4 个，别让闪动图标把顶栏撑爆。
        var extra = 0;
        foreach (var exe in _flashUntil.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase))
        {
            if (extra >= 4) break;
            if (shown.Contains(exe)) continue;
            shown.Add(exe);
            extra++;
            _appIconsPanel.Children.Add(MenuBarAppIcon(exe, true));
        }

        if (_appIconsPanel.Children.Count == 0) _appIconsPanel.Children.Add(Text("应用", 12, W90));

        // 有应用在闪时，顶栏这一组旁边亮一个蓝点（图标被挤掉时至少还看得见"有事发生"）
        if (_flashDot != null)
            _flashDot.Visibility = _flashUntil.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// 顶栏的一个后台应用小图标。闪动状态 = 上下弹跳 + 一明一暗的呼吸 + 右上角蓝点，
    /// 三种一起用才在 13px 的尺寸上看得清楚（只改透明度几乎看不出来）。
    /// </summary>
    UIElement MenuBarAppIcon(string exe, bool flashing)
    {
        var host = new Grid { Width = 16, Height = 14, Margin = new Thickness(1, 0, 1, 0) };
        var src = CachedIcon(exe);
        if (src != null)
        {
            var img = new Image
            {
                Source = src, Width = 13, Height = 13,
                VerticalAlignment = VerticalAlignment.Bottom,
                HorizontalAlignment = HorizontalAlignment.Center,
                RenderTransformOrigin = new Point(0.5, 1),
            };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            var scale = new ScaleTransform(1, 1);
            var move = new TranslateTransform(0, 0);
            var group = new TransformGroup();
            group.Children.Add(scale);
            group.Children.Add(move);
            img.RenderTransform = group;
            host.Children.Add(img);

            if (flashing)
            {
                // 跳动：两次小弹跳为一轮，循环播放；幅度按 14px 的高度算，不夸张也不看不见
                var bounce = new DoubleAnimationUsingKeyFrames
                {
                    Duration = TimeSpan.FromMilliseconds(1200),
                    RepeatBehavior = RepeatBehavior.Forever,
                };
                bounce.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
                bounce.KeyFrames.Add(new EasingDoubleKeyFrame(-5, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(220)))
                    { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
                bounce.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(430)))
                    { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } });
                bounce.KeyFrames.Add(new EasingDoubleKeyFrame(-3, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(600)))
                    { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } });
                bounce.KeyFrames.Add(new EasingDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(780)))
                    { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseIn } });
                bounce.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1200))));
                move.BeginAnimation(TranslateTransform.YProperty, bounce);

                var pulse = new DoubleAnimation(1.0, 1.18, TimeSpan.FromMilliseconds(300))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseInOut },
                };
                scale.BeginAnimation(ScaleTransform.ScaleXProperty, pulse);
                scale.BeginAnimation(ScaleTransform.ScaleYProperty, pulse);

                var opacity = new DoubleAnimation(1.0, 0.55, TimeSpan.FromMilliseconds(300))
                {
                    AutoReverse = true,
                    RepeatBehavior = RepeatBehavior.Forever,
                    EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseInOut },
                };
                img.BeginAnimation(OpacityProperty, opacity);
            }
        }
        else
        {
            host.Children.Add(Text(exe.Length > 0 ? exe.Substring(0, 1).ToUpperInvariant() : "?", 11, W90));
        }

        if (flashing)
        {
            var dot = new Border
            {
                Width = 5, Height = 5, CornerRadius = new CornerRadius(2.5),
                Background = Accent,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 0, 0, 0),
                IsHitTestVisible = false,
            };
            host.Children.Add(dot);
        }

        // 图标本身可点（以前完全没有处理器，点击冒泡到外层的「后台应用」按钮，变成"打开面板"）。
        // 必须吃掉事件，否则外层 Item() 仍会当成点按钮。
        host.Cursor = Cursors.Hand;
        var label = AppDisplayName(exe);
        if (label.Length > 0)
        {
            host.ToolTip = label;
            System.Windows.Automation.AutomationProperties.SetName(host, label);
        }
        host.MouseLeftButtonUp += (_, e) => { e.Handled = true; OpenBackgroundApp(exe); };
        // 右键 = 这个应用自己的菜单（有托盘走转发、纯窗口走通用菜单）。
        // 以前这里什么都没挂，右击会一路冒到整条栏的菜单上，弹出来的是
        // 「形态/退出」那份，位置和内容都对不上。
        host.MouseRightButtonUp += (_, e) => { e.Handled = true; OpenBackgroundAppMenu(exe, host); };
        host.ContextMenuOpening += (_, e) => { e.Handled = true; };
        return host;
    }

    /// <summary>
    /// 顶栏「后台应用」入口图标：3×3 实心圆点。
    /// 不放底衬方块、不描边——顶栏是深色玻璃，加了底块反而显脏显糊（用户 12-01「难看」就是它）。
    /// 点直径 2.4 DIP、间隙 1.9 DIP，用 Canvas 精确摆位（不走 UniformGrid 的等分），
    /// 整体 11.4 DIP 居中在 16 DIP 里，和旁边 WiFi / 蓝牙那种 1.5 描边的线条图标视觉重量对齐。
    /// </summary>
    UIElement BackAppsGlyph()
    {
        const double dot = 2.4, gap = 1.9, box = 16;
        const double span = dot * 3 + gap * 2;
        var canvas = new Canvas { Width = box, Height = box, VerticalAlignment = VerticalAlignment.Center };
        var start = (box - span) / 2;
        _appsDots.Clear();        // 重建时换一批引用（配色重刷要用）
        for (var r = 0; r < 3; r++)
        {
            for (var c = 0; c < 3; c++)
            {
                var d = new Border
                {
                    Width = dot, Height = dot,
                    CornerRadius = new CornerRadius(dot / 2),
                    Background = _barIconBrush,
                };
                _appsDots.Add(d);
                Canvas.SetLeft(d, start + c * (dot + gap));
                Canvas.SetTop(d, start + r * (dot + gap));
                canvas.Children.Add(d);
            }
        }
        return canvas;
    }

    /// <summary>exe 对应的显示名：优先运行中窗口名，其次托盘名，最后退回文件名。</summary>
    string AppDisplayName(string exe)
    {
        foreach (var a in _apps)
            if (string.Equals(a.Exe, exe, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(a.Name))
                return a.Name;
        foreach (var t in _trays)
            if (string.Equals(t.Exe, exe, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(t.Name))
                return t.Name;
        // 设置里添加的快捷应用（可能还没运行）：优先用程序自身的描述名（如 WeChat.exe → 微信），
        // 读不到就退回文件名。
        try
        {
            var desc = System.Diagnostics.FileVersionInfo.GetVersionInfo(exe).FileDescription;
            if (!string.IsNullOrWhiteSpace(desc)) return desc.Trim();
        }
        catch { /* 读不到版本信息就用文件名 */ }
        try { return System.IO.Path.GetFileNameWithoutExtension(exe); } catch { return ""; }
    }

    /// <summary>
    /// 右击顶栏「后台应用」小图标：和面板里右击该应用一行走同一条路——
    /// 有窗口就 `ShowAppContextMenu`（内含托盘转发优先、没有则通用菜单），
    /// 只有托盘图标就直接转发，没窗口没托盘（快捷应用还没运行）则给一份通用菜单（至少有定位/复制路径）。
    /// </summary>
    void OpenBackgroundAppMenu(string exe, FrameworkElement anchor)
    {
        var pt = GdiPoint(anchor);
        var app = _apps.FirstOrDefault(a => string.Equals(a.Exe, exe, StringComparison.OrdinalIgnoreCase));
        if (app.Hwnd != IntPtr.Zero) { ShowAppContextMenu(app, pt); return; }

        var tray = _trays.FirstOrDefault(t => string.Equals(t.Exe, exe, StringComparison.OrdinalIgnoreCase));
        if (tray != null) { OpenTrayApp(tray, true, pt); return; }

        ShowAppContextMenu((AppDisplayName(exe), exe, IntPtr.Zero), pt);
    }

    /// <summary>
    /// 点顶栏「后台应用」图标：先按这个应用最近一条通知的点击目标跳（和点通知卡片同一条路），
    /// 没有带目标的通知就激活它的窗口，再不行转发一次托盘左键让程序自己进主窗口。
    /// 点过就当作看过了，停止闪动。
    /// </summary>
    void OpenBackgroundApp(string exe)
    {
        var name = AppDisplayName(exe);
        if (_flashUntil.Remove(exe))
        {
            // 不能在点击处理器里同步重建：RebuildAppIcons 会清掉正在处理这次点击的图标元素。
            // 推到 Dispatcher 下一轮，元素消失时事件早已派发完毕。
            Dispatcher.BeginInvoke(new Action(RebuildAppIcons));
            RunLog.AppendFly($"menubar: flash cleared by click app={name}");
        }

        ClosePanel();                        // 面板开着时点图标，先把面板收掉，别挡着应用窗口
        ClearDockBadge(exe: exe);            // 顶栏小图标点一下 = 进这个应用，Dock 上的未读角标清掉
        if (TryOpenLatestNotif(exe, name)) return;

        foreach (var a in _apps)
            if (string.Equals(a.Exe, exe, StringComparison.OrdinalIgnoreCase) && a.Hwnd != IntPtr.Zero)
            {
                TryActivate(a.Hwnd);
                RunLog.AppendFly($"menubar: app icon -> window app={name}");
                return;
            }

        var tray = _trays.FirstOrDefault(t => string.Equals(t.Exe, exe, StringComparison.OrdinalIgnoreCase));
        if (tray != null)
        {
            OpenTrayApp(tray, false);
            RunLog.AppendFly($"menubar: app icon -> tray app={name}");
            return;
        }

        // 最后一道：这个 exe 既没有窗口、也没有托盘图标（或转发托盘没反应，例如只有托盘的纯后台程序）。
        // 直接把它启动起来 —— 用户的要求是"点哪个图标就能打开哪个应用"，不能点了什么也不发生。
        if (TryLaunchExe(exe, name)) return;
        RunLog.AppendFly($"menubar: app icon no target app={name}");
    }

    /// <summary>兜底启动：按 exe 路径 ShellExecute（找不到文件就沿安装目录找同名 exe）。</summary>
    bool TryLaunchExe(string exe, string name)
    {
        try
        {
            var target = exe;
            if (string.IsNullOrEmpty(target) || !System.IO.File.Exists(target)) return false;
            var psi = new ProcessStartInfo(target) { UseShellExecute = true };
            var dir = System.IO.Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(dir)) psi.WorkingDirectory = dir;
            Process.Start(psi);
            RunLog.AppendFly($"menubar: app icon -> launch exe app={name} path={target}");
            return true;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"menubar: app icon launch failed app={name} {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 这个应用最近一条通知如果带点击目标，就按它的目标激活（等价于点原生 toast，能落到具体页面）。
    /// 返回 false 表示没有可用目标，调用方继续走"激活窗口"。
    /// </summary>
    bool TryOpenLatestNotif(string exe, string appName)
    {
        if (string.IsNullOrEmpty(appName)) return false;

        NotifGroup? group = null;
        foreach (var g in _notifs)
            if (g.Items.Count > 0 && string.Equals(g.App, appName, StringComparison.CurrentCultureIgnoreCase)) { group = g; break; }
        if (group == null)
            foreach (var g in _notifs)
                if (g.Items.Count > 0 && (g.App.Contains(appName, StringComparison.CurrentCultureIgnoreCase) ||
                                          appName.Contains(g.App, StringComparison.CurrentCultureIgnoreCase))) { group = g; break; }
        if (group == null) return false;

        // 通知 Id 单调递增，最大那条就是最新的
        var newest = group.Items.OrderByDescending(i => i.Id).First();
        var target = NotificationStore.Read(newest.Id);
        if (target == null || !NotificationService.ActivateWithTarget(newest.Aumid, target)) return false;

        RunLog.AppendFly($"menubar: app icon notif target app={appName} type={target.ActivationType} launch={target.Launch}");
        return true;
    }

    // ================= 托盘图标：读取 / 点击 / 闪动 =================

    /// <summary>重新读一遍托盘图标（3 秒一次；开关程序会变）。读失败就保留上一次的结果，不清空面板。</summary>
    async Task RefreshTrayAsync()
    {
        if (DateTime.UtcNow < _nextTrayScan) return;
        _nextTrayScan = DateTime.UtcNow.AddSeconds(2);
        List<TrayIcons.TrayIcon> list;
        try { list = await Task.Run(TrayIcons.Enumerate); }
        catch (Exception ex) { RunLog.AppendFly("tray: scan failed " + ex.Message); return; }

        var before = string.Join(",", _trays.Select(t => t.Name));
        var after = string.Join(",", list.Select(t => t.Name));
        _trays.Clear();
        _trays.AddRange(list);
        if (before != after)
        {
            RunLog.AppendFly($"menubar: tray icons={list.Count} :: {string.Join(" / ", list.Select(t => t.Name))}");
            RebuildAppIcons();
            if (_panel != null && _panelKind == PanelKind.Apps) RefreshPanel();
        }
    }

    /// <summary>点击托盘项：左键=程序自己的左键行为（能进主窗口就切过去），右键=让它自己弹菜单。</summary>
    void OpenTrayApp(TrayIcons.TrayIcon icon, bool rightClick, (int X, int Y)? at = null)
    {
        var (x, y) = at ?? (0, 0);
        if (rightClick && (x == 0 && y == 0))
        {
            // 没有可用坐标时退到顶栏所在的那个角，至少不会把菜单弹到 (0,0)
            (x, y) = FallbackMenuPoint();
        }
        if (rightClick)
        {
            // 右键：面板**不关**，只是转发期间临时取消置顶（否则会盖住程序自己的菜单）
            _ = ForwardTrayRightAsync(icon, x, y, () => BuildTrayFallbackMenu(icon));
            return;
        }

        ClosePanel();
        ClearDockBadge(exe: icon.Exe);       // 从面板进这个应用 = 看过了，Dock 上的未读角标清掉

        // 左键：优先"进入应用"（用户要的"点击也能进入应用"），没有主窗口就转发托盘左键。
        // 但转发不保证程序响应：OneDrive 认回调消息，便签日历 / 腾讯视频 这类不认（NotifyIcon 协议版本不同），
        // 点完屏幕可能毫无变化。所以记下点击前的可见窗口，稍后确认"到底有没有反应"，
        // 没反应就退回"直接启动它的 exe"——这是"点哪个图标就能打开哪个应用"的最后一道。
        var before = TrayIcons.VisibleWindowSet(icon.Pid);
        if (icon.MainWindow != IntPtr.Zero)
        {
            TryActivate(icon.MainWindow);
            RunLog.AppendFly($"menubar: tray left -> window app={icon.Name} hwnd=0x{icon.MainWindow.ToInt64():X}");
        }
        else
        {
            var ok = TrayIcons.Invoke(icon, rightClick, x, y);
            RunLog.AppendFly($"menubar: tray left app={icon.Name} ok={ok} cb=0x{icon.CallbackMessage:X}");
        }

        var pid = icon.Pid;
        var exe = icon.Exe;
        var name = icon.Name;
        _ = Task.Delay(800).ContinueWith(_ => Dispatcher.BeginInvoke(new Action(() =>
        {
            if (TrayClickTookEffect(pid, before)) return;
            if (TryLaunchExe(exe, name)) return;
            RunLog.AppendFly($"menubar: tray left no effect app={name}");
        })));
    }

    /// <summary>点托盘图标之后，这个进程有没有任何反应：变成前台，或出现新的可见窗口。</summary>
    bool TrayClickTookEffect(uint pid, HashSet<IntPtr> before)
    {
        try
        {
            var fg = Native.GetForegroundWindow();
            if (fg != IntPtr.Zero)
            {
                Native.GetWindowThreadProcessId(fg, out var fgPid);
                if (fgPid == pid) return true;
            }
            foreach (var h in TrayIcons.VisibleWindowSet(pid))
                if (!before.Contains(h)) return true;
        }
        catch { /* 查不到就当没反应，走兜底启动 */ }
        return false;
    }

    /// <summary>
    /// 托盘项右键：转发给它自己的回调消息，让程序弹出自己的菜单。
    /// 弹不出来（老程序/微软商店里的沙盒程序）时给一份基础菜单，而不是"点了没反应"。
    /// </summary>
    async Task ForwardTrayRightAsync(TrayIcons.TrayIcon icon, int x, int y, Func<ContextMenu> fallback)
    {
        SuspendPanelTopmost();          // 面板是 Topmost，会压住程序弹出的原生菜单
        _panel?.HoldForMenu(true);      // 转发期间不让面板因失焦自动关闭

        var res = await TrayIcons.InvokeRightAsync(icon, x, y);
        RunLog.AppendFly($"menubar: tray right native app={icon.Name} :: {res}");
        if (res.Opened)
        {
            // 程序自己的菜单已经出来了：等用户操作完再恢复面板（约 5 秒无动作算结束）
            ResumePanelTopmostLater(5000);
            ReleaseHoldLater(5000);
            return;
        }

        // 再给原生菜单最后一小会机会，防极慢程序刚好在这时弹出、和兜底菜单撞上（探测链里该等的已经等过）
        await Task.Delay(300);
        ResumePanelTopmostLater(300);

        var menu = fallback();
        menu.PlacementTarget = _panel ?? (UIElement)this;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        // MousePoint 按“打开这一刻”的光标算——探测链走完可能已过几百毫秒，期间指针被挪走了，
        // 菜单就会飘到别处。开菜单前把指针放回原点击点，菜单关掉再还原。
        Native.POINT orig = default;
        var moved = false;
        try
        {
            if (Native.GetCursorPos(out orig) && (Math.Abs(orig.X - x) > 3 || Math.Abs(orig.Y - y) > 3))
            {
                SetCursorPos(x, y);
                moved = true;
            }
        }
        catch { /* 读不到光标就按当前鼠标位置开 */ }
        menu.Closed += (_, _) =>
        {
            _panel?.HoldForMenu(false);
            try { if (_panel != null) _panel.Topmost = true; } catch { /* 面板已关就算了 */ }
            if (moved) { try { SetCursorPos(orig.X, orig.Y); } catch { } }
        };
        menu.IsOpen = true;
    }

    /// <summary>托盘菜单转发失败时的兜底菜单（只有能用 exe 做到的事，不假装是程序自己的菜单）。</summary>
    ContextMenu BuildTrayFallbackMenu(TrayIcons.TrayIcon icon)
    {
        var menu = new ContextMenu();
        menu.Items.Add(new MenuItem { Header = icon.Name, IsEnabled = false, FontWeight = FontWeights.SemiBold });
        menu.Items.Add(new MenuItem { Header = "这个程序没有可转发的托盘菜单", IsEnabled = false, FontSize = 11 });
        menu.Items.Add(new Separator());

        if (!string.IsNullOrWhiteSpace(icon.Exe))
        {
            var locate = new MenuItem { Header = "打开文件所在位置" };
            locate.Click += (_, _) =>
            {
                try { Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{icon.Exe}\"") { UseShellExecute = true }); }
                catch (Exception ex) { RunLog.AppendFly("menubar: tray locate failed " + ex.Message); }
            };
            menu.Items.Add(locate);

            var copy = new MenuItem { Header = "复制程序路径" };
            copy.Click += (_, _) => { try { Clipboard.SetText(icon.Exe); } catch { } };
            menu.Items.Add(copy);
        }

        if (icon.MainWindow != IntPtr.Zero)
        {
            var show = new MenuItem { Header = "显示 / 激活" };
            show.Click += (_, _) => TryActivate(icon.MainWindow);
            menu.Items.Add(show);
        }
        ApplyDarkMenuStyle(menu);
        return menu;
    }

    static void TryActivate(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        try { RunningApps.Activate(hwnd); } catch (Exception ex) { RunLog.AppendFly("menubar: tray activate failed " + ex.Message); }
    }

    /// <summary>托盘里可点的小图标（控制中心用）。</summary>
    UIElement TrayIconButton(TrayIcons.TrayIcon icon, double size, double marginRight)
    {
        var b = new Border
        {
            Child = AppIcon(icon.Exe, icon.Name, size, 0),
            CornerRadius = new CornerRadius(size / 4),
            Margin = new Thickness(0, 0, marginRight, marginRight),
            Background = Brushes.Transparent,
            Cursor = Cursors.Hand,
            ToolTip = icon.Name,
        };
        b.MouseEnter += (_, _) => b.Opacity = 0.82;
        b.MouseLeave += (_, _) => b.Opacity = 1;
        b.MouseLeftButtonUp += (_, e) => { e.Handled = true; OpenTrayApp(icon, false); };
        b.MouseRightButtonUp += (_, e) => { e.Handled = true; var p = GdiPoint(b); OpenTrayApp(icon, true, p); };
        return b;
    }

    /// <summary>这个 exe 正在闪（来消息/请求注意），10 秒内有效，之后自动恢复。</summary>
    bool IsFlashing(string exe) =>
        _flashUntil.TryGetValue(exe, out var until) && DateTime.UtcNow < until;

    /// <summary>
    /// 某个窗口请求用户注意（HSHELL_FLASH，微信/QQ 来消息就是这条）：
    /// 找到它对应的托盘项/进程，让顶栏图标和面板行闪一会儿，时钟旁亮蓝点。
    /// </summary>
    void OnAppFlashed(IntPtr hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId) return;
        var exe = Native.GetProcessPath(pid) ?? "";
        if (exe.Length == 0) return;

        _flashUntil[exe] = DateTime.UtcNow.AddSeconds(10);
        RunLog.AppendFly($"menubar: flash app={System.IO.Path.GetFileNameWithoutExtension(exe)} hwnd=0x{hwnd.ToInt64():X}");

        // 顶栏图标立刻画出来并开始跳动
        RebuildAppIcons();
        if (_panel != null && _panelKind == PanelKind.Apps) RefreshPanel();
        if (_notifDot != null && (_panel == null || _panelKind != PanelKind.Notification))
            _notifDot.Visibility = Visibility.Visible;

        // 到点只重画一次就够了 —— 不能每 400ms 重画：重画会重建图标元素，
        // 动画每次都从头开始，看起来反而"不动"（实测 5 帧截图完全一致）。
        var expire = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10.5) };
        expire.Tick += (_, _) =>
        {
            expire.Stop();
            if (IsFlashing(exe)) return;      // 期间又来了一次，让它自己的计时器收尾
            RebuildAppIcons();
            RunLog.AppendFly($"menubar: flash end app={System.IO.Path.GetFileNameWithoutExtension(exe)}");
        };
        expire.Start();
    }

    // ================= 全屏 / 最大化：顶栏让到底部右下角 =================

    /// <summary>
    /// 全屏 / 最大化应用把顶栏那条位置压住时，顶栏**不消失**，改停到屏幕右下角
    /// （用户 12-05 要求：上面隐藏、下面从底下冒出来，动画要丝滑）。
    ///
    /// 三条判据和以前一样（真全屏 / 最大化铺到屏幕顶边 / 顶栏那条位置被别的全屏窗口压住），
    /// 只是"让开"的动作从 Hide() 换成了"滑到右下角"。
    /// 用户明确要求过：全屏/最大化期间鼠标滑到屏幕顶边也不要再弹出来 —— 这条依然成立，
    /// 顶栏只在底部，不会回到顶部。
    /// </summary>
    // ---- 「顶栏被遮挡就挪到下面」的响应参数（12-05 用户要求）----
    // 用户原话：应用不全屏时也会压住顶栏，"拖过去就触发，拖回来没东西挡着就回来，两边都要有动画"。
    // 所以这里只留一个"两次确认"级别的去抖（挡住单帧噪声），不再是几百毫秒的等待。
    /// <summary>遮挡要连续看到这么久才算数（约等于两次轮询：挡住拖拽时单帧闪过的噪声）。</summary>
    const double CoverHoldMs = 100;
    /// <summary>遮挡消失要连续看到这么久才回顶部（同上，只防单帧）。</summary>
    const double ClearHoldMs = 100;
    /// <summary>刚回到顶部后的冷却时间：防止窗口刚好卡在边界上乒乓（一次过渡本身就要 400ms）。</summary>
    const double ReturnCooldownMs = 300;

    /// <summary>第一次看到遮挡的时刻（TickCount64，-1 = 当前没遮挡）。</summary>
    long _coverSeenMs = -1;
    /// <summary>第一次看到"没遮挡"的时刻（TickCount64，-1 = 当前有遮挡）。</summary>
    long _clearSeenMs = -1;
    /// <summary>上一次回到顶部的时刻（TickCount64）：冷却用。</summary>
    long _lastTopAtMs = long.MinValue / 2;
    /// <summary>诊断探针：最近一次"最接近触发遮挡"的候选窗口（DIP 描述），没触发时写日志用。</summary>
    string _coverProbe = "";
    /// <summary>探针上次写日志的时刻（TickCount64）：拖动窗口时每帧都在变，节流到 1.5s 一条。</summary>
    long _coverProbeAt = 0;
    /// <summary>顶部形态下量到的顶栏宽/高（DIP）：判定矩形以它为准，这样停在哪一侧都不会改变判据。</summary>
    double _topBarWdip, _topBarHdip;

    void UpdateFullscreenHide()
    {
        if (!IsLoaded || _forceMode != null) return;   // 自测强制模式：轮询不干预
        var now = Environment.TickCount64;
        var fg = SystemState.ForegroundWindow();

        // (1) 即刻判据（保持原来的即时反应，不加去抖）：前台是全屏/最大化，
        //     或者顶栏位置上压着别的全屏/最大化窗口 —— 这种情况必须马上让开。
        var urgent = IsFullscreenOrMaximized(fg);
        if (!urgent)
        {
            var covering = FullscreenCoveringBarStrip(anyWindow: false);
            if (covering != IntPtr.Zero)
            {
                urgent = true;
                fg = covering;
            }
        }

        // (2) 慢判据：顶栏那块矩形被**任意**别的窗口压着（不只是全屏/最大化）。
        //     只看"盖住顶栏大半"的窗口（见 FullscreenCoveringBarStrip 里的阈值），
        //     并且要求持续 CoverHoldMs —— 拖拽经过、候选框、悬浮气泡都不会把顶栏弄走。
        var covered = urgent || FullscreenCoveringBarStrip(anyWindow: true) != IntPtr.Zero;
        if (covered)
        {
            if (_coverSeenMs < 0) _coverSeenMs = now;
            _clearSeenMs = -1;
        }
        else
        {
            if (_clearSeenMs < 0) _clearSeenMs = now;
            _coverSeenMs = -1;
        }

        // 诊断探针：没判成遮挡时，把"最接近的候选窗口"节流写出来（1.5s 一条）。
        // 用户反馈"要往右拖很多才触发"就靠这条看出来到底差多少 DIP，不用猜。
        if (!covered && _coverProbe.Length > 0 && now - _coverProbeAt >= 1500)
        {
            _coverProbeAt = now;
            RunLog.AppendFly("menubar: " + _coverProbe);
        }

        var wantBottom = _bottomMode;
        if (!_bottomMode)
        {
            var held = _coverSeenMs >= 0 && now - _coverSeenMs >= CoverHoldMs;
            if (urgent || (held && now - _lastTopAtMs >= ReturnCooldownMs)) wantBottom = true;
        }
        else if (!urgent && _clearSeenMs >= 0 && now - _clearSeenMs >= ClearHoldMs)
        {
            wantBottom = false;
        }

        _wantBottom = wantBottom;
        if (_barBusy) return;                 // 过渡动画播完会自己按 _wantBottom 收敛
        if (wantBottom != _bottomMode)
        {
            // 面板开着时先不动：切形态会 ClosePanel，用户正看着的列表会凭空消失。
            // 遮挡条件一直在计时，面板一关就会自己按最新状态收敛。
            if (_panel?.IsVisible == true) return;
            RunLog.AppendFly(wantBottom
                ? $"menubar: {(urgent ? "fullscreen/max" : "bar area covered")} -> move to bottom (fg=0x{fg.ToInt64():X})"
                : "menubar: occlusion gone -> bar returns top");
            ClosePanel();
            // 真全屏（视频/游戏）时**不要在右下角露一下再消失**（用户 12-05 反馈"会弹起"）：
            // parkDirectly 让顶部滑出后直接落到屏幕外，不播"滑入"那一段。
            StartBarTransition(wantBottom, parkDirectly: wantBottom && SystemState.IsFullscreenLike(fg));
            if (!wantBottom) _lastTopAtMs = now;
            return;
        }
        // 已经在底部：真全屏（视频/游戏）时顶栏跟 Dock 一样滑出屏幕，鼠标碰右下角再弹出来
        if (_bottomMode) UpdateBottomPark(fg);
    }

    /// <summary>
    /// 底部模式下的"跟 Dock 一起躲全屏"（用户 12-05 要求）：
    /// 真全屏（视频/游戏，没有标题栏、铺满整屏）时顶栏也滑出屏幕底边 —— 不然一直压在画面上；
    /// 鼠标移到**右下角**（底边 + 顶栏所在的水平范围）时弹出来一下，离开后再滑回去。
    /// 只是"最大化"（有标题栏）时：开关「最大化也像全屏一样」关着则顶栏不动，一直停在右下角；
    /// 开关打开时和真全屏一样滑出屏幕底边（IsFullscreenLike）。
    /// </summary>
    void UpdateBottomPark(IntPtr fg)
    {
        if (_barParkBusy) return;
        // 开关打开时最大化铺满也算"像全屏一样"：同样滑出屏幕底边，鼠标碰右下角再弹出
        var trueFull = SystemState.IsFullscreenLike(fg);

        if (!trueFull)
        {
            if (_parkedBottom || _revealedBottom)
            {
                _parkedBottom = false;
                _revealedBottom = false;
                RunLog.AppendFly("menubar: not true-fullscreen -> bar unparks");
                SlideBarToBottom(visible: true);
            }
            return;
        }

        Native.GetCursorPos(out var pt);
        var screenHpx = Native.GetSystemMetrics(Native.SM_CYSCREEN);
        var dpi = ScreenDpiScale;
        if (dpi <= 0) dpi = 1;
        var barLeftPx = Left * dpi;
        // 热区：屏幕底边 + 顶栏所在的右下角那一段（往左多留 40px 方便够）
        var inHotZone = pt.Y >= screenHpx - 4 && pt.X >= barLeftPx - 40 * dpi;

        if (!_parkedBottom && !_revealedBottom)
        {
            if (inHotZone) return;                       // 刚进全屏时鼠标就在热区：不抢
            _parkedBottom = true;
            RunLog.AppendFly("menubar: true-fullscreen -> park below screen");
            ClosePanel();
            SlideBarToBottom(visible: false);
            return;
        }

        if (_parkedBottom && inHotZone)
        {
            _parkedBottom = false;
            _revealedBottom = true;
            RunLog.AppendFly("menubar: reveal (cursor at bottom-right)");
            SlideBarToBottom(visible: true);
        }
        else if (_revealedBottom && !inHotZone && !IsCursorOverBar(pt, dpi))
        {
            _revealedBottom = false;
            _parkedBottom = true;
            RunLog.AppendFly("menubar: park again (cursor left bar)");
            ClosePanel();
            SlideBarToBottom(visible: false);
        }
    }

    /// <summary>光标是否压在顶栏窗口上（已弹出的状态下用来决定要不要收回去）。</summary>
    bool IsCursorOverBar(Native.POINT pt, double dpi)
    {
        var w = ActualWidth > 1 ? ActualWidth : Width;
        var h = ActualHeight > 1 ? ActualHeight : Height;
        return pt.X >= (Left - 6) * dpi && pt.X <= (Left + w + 6) * dpi
            && pt.Y >= (Top - 6) * dpi && pt.Y <= (Top + h + 6) * dpi;
    }

    /// <summary>底部模式下在"可见 / 滑出屏幕底边"之间平滑切换（220ms ease-out）。</summary>
    void SlideBarToBottom(bool visible)
    {
        ComputeBottomTarget(out _, out var restTop);
        var toTop = visible ? restTop : ScreenHeightDip + 4;
        if (Math.Abs(Top - toTop) < 0.5) return;

        _barParkBusy = true;
        var from = Top;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        const double dur = 220.0;
        timer.Tick += (_, _) =>
        {
            var t = Math.Min(1.0, sw.Elapsed.TotalMilliseconds / dur);
            var e = 1 - Math.Pow(1 - t, 3);
            try { Top = from + (toTop - from) * e; } catch { }
            if (t < 1) return;
            timer.Stop();
            _barParkBusy = false;
        };
        timer.Start();
    }

    /// <summary>
    /// 顶部 ↔ 底部的过渡（用户要"上面隐藏、下面从底下冒出来"）：
    ///   去底部：先在顶部**向上滑出 + 淡出**（140ms），窗口瞬移到底部屏幕外，
    ///           再**从屏幕底边向上滑入 + 淡入**（260ms，ease-out）；
    ///   回顶部：反过来，先在底部向下滑出 + 淡出，再从屏幕顶边向下滑入 + 淡入。
    /// <paramref name="parkDirectly"/>=true 时（真全屏：视频/游戏）**跳过"滑入"那一段**，
    /// 顶部滑出后直接落到屏幕外 —— 用户 12-05 反馈"视频全屏时顶栏会在下面弹一下才消失"。
    /// 位置用 Left/Top 直接改（窗口本身是 Topmost 分层窗口），透明度走 Opacity。
    /// 全程用同一个 16ms 定时器按帧推进，缓动自己算，不依赖 WPF 动画在分层窗口上的表现。
    /// </summary>
    void StartBarTransition(bool toBottom, bool parkDirectly = false)
    {
        _barBusy = true;
        _followToken++;                        // 作废正在播的 Dock 跟随动画，别和过渡抢 Top/Left
        _barFollowBusy = false;
        _barParkBusy = false;
        _parkedBottom = false;
        _revealedBottom = false;
        if (!IsVisible) Show();

        // 顶部形态的落点（Plain/Capsule 贴右上角，FullBar 通栏）
        var topModeTop = _mode switch { BarMode.Capsule => 8.0, BarMode.Plain => 6.0, _ => 0.0 };
        var slide = 40.0;                                   // 滑出/滑入的距离（DIP）

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        var phase = 0;                                      // 0 = 滑出，1 = 滑入
        var fromTop = Top;
        var fromOpacity = Opacity;
        var outMs = 140.0;
        var inMs = 260.0;

        void Finish()
        {
            timer.Stop();
            _barBusy = false;
            Opacity = 1;
            // 动画播完按最新意图收敛（期间用户可能又切了全屏/退出全屏）
            if (_wantBottom != _bottomMode)
            {
                StartBarTransition(_wantBottom, _wantBottom && SystemState.IsFullscreenLike(SystemState.ForegroundWindow()));
                return;
            }
            // 过渡期间 SizeChanged 触发的 AlignBar 都被 _barBusy 挡掉了，这里补一次最终对齐
            AlignBar();
            if (_bottomMode) FollowBottomTarget();
            else if (Application.Current?.MainWindow is DockWindow dock) dock.SetRightReserve(0);   // 顶栏回顶部：Dock 恢复居中
        }

        timer.Tick += (_, _) =>
        {
            if (phase == 0)
            {
                var t = Math.Min(1.0, sw.Elapsed.TotalMilliseconds / outMs);
                var e = t * t;                                // ease-in：越滑越快
                try
                {
                    // 去底部 → 往上滑出；回顶部 → 往下滑出
                    Top = fromTop + (toBottom ? -slide : slide) * e;
                    Opacity = fromOpacity * (1 - e);
                }
                catch { }
                if (t < 1) return;

                // 换边：先把窗口挪到目标位置（屏幕外一个 slide 的距离），再滑进来
                _bottomMode = toBottom;
                ApplyBarLook();
                // 外观换完宽度会变（Plain→底部胶囊的 padding 不同，SizeToContent 要重新量）：
                // 不先跑一次布局，ActualWidth 还是旧宽度，落点会偏。
                UpdateLayout();
                if (toBottom && parkDirectly)
                {
                    // 真全屏（视频/游戏）：**不在右下角露一下**（用户 12-05 反馈"会弹起才消失"）。
                    // 上面已经"向上滑出 + 淡出"做完，这里直接把它停到屏幕外，等于滑走就不见了；
                    // Opacity 仍置 1（屏幕外看不见），这样鼠标碰右下角弹出来时是立刻可见的。
                    ComputeBottomTarget(out var pl, out _);
                    Left = pl;
                    Top = ScreenHeightDip + 4;
                    Opacity = 1;
                    _parkedBottom = true;
                    _revealedBottom = false;
                    RunLog.AppendFly($"menubar: direct park (true fullscreen) left={pl:0} top={Top:0}");
                    Finish();
                    return;
                }
                if (toBottom)
                {
                    ComputeBottomTarget(out var bl, out var bt);
                    Left = bl;
                    Top = bt + slide;
                }
                else
                {
                    AlignBarToTop();
                    Top = topModeTop - slide;
                }
                fromTop = Top;
                Opacity = 0;
                phase = 1;
                sw.Restart();
                return;
            }

            var t2 = Math.Min(1.0, sw.Elapsed.TotalMilliseconds / inMs);
            var e2 = 1 - Math.Pow(1 - t2, 3);                // ease-out：冲进来再缓缓停住
            try
            {
                Top = fromTop + (toBottom ? -slide : slide) * e2;
                Opacity = e2;
            }
            catch { }
            if (t2 < 1) return;
            Finish();
        };
        timer.Start();
    }

    /// <summary>
    /// 底部模式的落点（DIP）：**固定贴右下角** —— 离屏幕右边 12px，底边和 Dock 底座底边齐平
    /// （离屏幕底 6px）。顶栏自己不再躲 Dock：放不下时由 Dock 往左挪（SetRightReserve），
    /// 用户 12-05 明确要求"一定放得下"，而且"只有真放不下才让 Dock 动，平时 Dock 保持居中"。
    /// </summary>
    void ComputeBottomTarget(out double left, out double top)
    {
        var screenW = ScreenWidthDip;
        var screenH = ScreenHeightDip;
        var gap = 12.0;                                      // 离屏幕右边的距离
        var w = ActualWidth > 1 ? ActualWidth : Width;
        var h = ActualHeight > 1 ? ActualHeight : Height;
        left = Math.Max(0, Math.Round(screenW - w - gap));
        // 底边和 Dock 底座对齐：Dock 底座底边离屏幕底 6px（BarBottomMargin）
        top = Math.Max(0, Math.Min(Math.Round(screenH - h - 6), screenH - h));

        // 通知 Dock：右侧我占了这么多，放不下你就往左挪（放不下时它会缩图标兜底）。
        // 顶栏回顶部时传 0，Dock 恢复居中。
        if (Application.Current?.MainWindow is DockWindow dock)
            dock.SetRightReserve(_bottomMode ? w + gap + 16 : 0);

        // 落点只在变了的时候写日志（这个方法会被轮询调到，不能每次都刷）
        var sig = $"{left:0},{top:0}";
        if (sig != _lastBottomSig)
        {
            _lastBottomSig = sig;
            RunLog.AppendFly($"menubar: bottom target left={left:0} top={top:0} w={w:0} h={h:0} screen={screenW:0}x{screenH:0}");
        }
    }

    string? _lastBottomSig;

    /// <summary>
    /// 找到 Dock 底座在屏幕上的矩形（DIP），找不到返回 null。
    /// 同进程优先走 DockWindow 自己算（它知道底座左右边界）；拿不到就按窗口类名枚举，
    /// 用窗口矩形近似（窗口两侧的透明留白会让矩形偏宽，但垂直方向是准的，够用来让位）。
    /// </summary>
    Rect? FindDockBarRectDip()
    {
        if (Application.Current?.MainWindow is DockWindow dock) return dock.DockBarRectDip();

        var self = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var dpi = ScreenDpiScale;
        if (dpi <= 0) dpi = 1;
        var screenH = ScreenHeightDip;
        Rect? found = null;
        Native.EnumWindows((h, _) =>
        {
            if (found != null) return false;
            if (h == self) return true;                          // 自己就是 HwndWrapper[MacDockPrototype…]，必须排除
            if (!Native.IsWindowVisible(h)) return true;
            var cls = new StringBuilder(64);
            Native.GetClassName(h, cls, cls.Capacity);
            // Dock 主窗口是 WPF 窗口，类名形如 "HwndWrapper[MacDockPrototype.exe;;<guid>]"
            if (!cls.ToString().StartsWith("HwndWrapper[MacDockPrototype", StringComparison.Ordinal)) return true;
            if (!Native.GetWindowRect(h, out var wr)) return true;
            var w = (wr.Right - wr.Left) / dpi;
            var hgt = (wr.Bottom - wr.Top) / dpi;
            // Dock 窗口高度是 96 DIP（底座 60 + 悬停溢出余量），顶栏只有 28~32 —— 用高度区分两者
            if (w < 60 || hgt < 80) return true;
            // 底座顶边 = 窗口底边 - 底部留白(6) - 底座高(60)
            var top = (wr.Bottom - 66 * dpi) / dpi;
            if (top >= screenH - 1 || top < 0) return true;      // 已滑出屏幕 / 矩形读脏：不算
            found = new Rect(wr.Left / dpi, top, w, 60);
            return false;
        }, IntPtr.Zero);
        return found;
    }

    /// <summary>
    /// 底部模式下落点变了（窗口宽度变了 / 屏幕分辨率变了）：平滑挪过去，不跳。
    /// 注意：顶栏位置现在是**固定**的右下角，放不下时由 Dock 往左挪（SetRightReserve），
    /// 所以这里不再跟着 Dock 跑。真全屏已滑出屏幕时也不动（由 SlideBarToBottom 管）。
    /// </summary>
    void FollowBottomTarget()
    {
        if (_barBusy || _barFollowBusy || _barParkBusy || _parkedBottom) return;
        ComputeBottomTarget(out var tl, out var tt);
        if (Math.Abs(tl - Left) < 0.5 && Math.Abs(tt - Top) < 0.5) return;

        _barFollowBusy = true;
        var token = ++_followToken;
        var fromLeft = Left;
        var fromTop = Top;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
        const double dur = 220.0;
        timer.Tick += (_, _) =>
        {
            if (token != _followToken) { timer.Stop(); return; }   // 已被新过渡作废：别抢位置
            var t = Math.Min(1.0, sw.Elapsed.TotalMilliseconds / dur);
            var e = 1 - Math.Pow(1 - t, 3);
            try
            {
                Left = fromLeft + (tl - fromLeft) * e;
                Top = fromTop + (tt - fromTop) * e;
            }
            catch { }
            if (t < 1) return;
            timer.Stop();
            _barFollowBusy = false;
        };
        timer.Start();
    }

    /// <summary>
    /// 按当前是"顶部"还是"底部"套外观。
    /// 顶部：用户选的形态（Plain 无底色 / Capsule 胶囊 / FullBar 通栏）。
    /// 底部：强制胶囊 + 更实的底色 —— 浮在全屏画面上，没有底板图标会糊在视频里看不清。
    /// </summary>
    void ApplyBarLook()
    {
        SizeChanged -= OnBarSizeChanged;
        if (!_bottomMode)
        {
            // 顶部：图标恢复原来的白色（底部可能是浅色底座，刚才换过色）
            ApplyBarIcons(W90, WifiIconColor, W12);
            ApplyMode(_mode);
            ApplyBarVisibility();          // 顶部：按用户设置把图标放回来
            return;
        }
        // 底部：砍掉后台应用那排小图标（给 Dock 让宽度），其余按用户设置
        ApplyBarVisibility();
        SizeToContent = SizeToContent.Width;
        Height = 32;
        // 底色 = Dock 底座同一套配色（设置里的 dark / light / graphite / 自定义图片 + 透明度）。
        // 以前这里是一块写死的深色，用户换浅色底座时右下角两条颜色对不上（12-05 要求改）。
        _bar.Background = BuildBottomBarBrush(out var stroke, out var light);
        _bar.BorderBrush = new SolidColorBrush(stroke);
        _bar.BorderThickness = new Thickness(1);
        // 圆角和 Dock 底座一致（18），两个条并排才像一套东西
        _bar.CornerRadius = new CornerRadius(18);
        _bar.Padding = new Thickness(6, 0, 6, 0);
        _bar.Effect = new DropShadowEffect
        {
            BlurRadius = 26, ShadowDepth = 6, Direction = 270,
            Opacity = light ? 0.30 : 0.42,          // 浅色条压在亮画面上，阴影要更淡
            Color = Colors.Black,
        };
        _stack.Effect = null;
        // 浅色底座上白图标等于没有：线条 / 文字 / 实心点 / 分隔线 / WiFi 位图全换近黑
        ApplyBarIcons(light ? IconDark : W90, light ? IconDarkColor : WifiIconColor, light ? SeparatorDark : W12);
        SizeChanged += OnBarSizeChanged;
    }

    /// <summary>
    /// 底部模式的背景笔刷：直接套 Dock 底座那套配色 —— 两条并排在右下角，颜色必须是同一套。
    /// <paramref name="light"/> 回传"这是浅色底吗"，浅色底必须配深色图标。
    /// 自定义图片走 DrawingBrush（图 + 黑色遮罩，和 Dock 的 ApplyBarImage 一个思路）；
    /// 顶栏宽度随时钟文本变化，所以不预烘位图，交给 Brush 自己拉伸。
    /// </summary>
    Brush BuildBottomBarBrush(out Color stroke, out bool light)
    {
        var cfg = AppSettings.Current;
        var opacity = Math.Clamp(cfg.BarOpacity, 0.55, 1.0);
        byte A(byte a) => (byte)Math.Round(a * opacity);
        light = false;

        if (cfg.HasImage)
        {
            try
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;    // 读完就放开文件：用户换图/删图不受影响
                bmp.UriSource = new Uri(cfg.BarImage);
                bmp.EndInit();
                bmp.Freeze();

                // 先铺一块深色（图有透明区域时不能漏出桌面），再盖图，图组自身的 Opacity 当遮罩用
                var drawing = new DrawingGroup();
                drawing.Children.Add(new GeometryDrawing(
                    new SolidColorBrush(Color.FromArgb(A(0xFF), 0x18, 0x18, 0x1D)), null,
                    new RectangleGeometry(new Rect(0, 0, 1, 1))));
                var pic = new DrawingGroup { Opacity = 1 - Math.Clamp(cfg.BarImageDim, 0, 0.85) };
                pic.Children.Add(new ImageDrawing(bmp, new Rect(0, 0, 1, 1)));
                drawing.Children.Add(pic);
                drawing.Freeze();

                stroke = Color.FromArgb(A(0x3D), 0xFF, 0xFF, 0xFF);
                var imgBrush = new DrawingBrush(drawing)
                {
                    Stretch = Stretch.UniformToFill,
                    AlignmentX = AlignmentX.Center,
                    AlignmentY = AlignmentY.Center,
                };
                imgBrush.Freeze();
                return imgBrush;
            }
            catch
            {
                // 图读不出来：退回深色渐变，不能留一条空条（和 Dock 的退路一致）
            }
        }

        // 色值只有一份：DockWindow.BarColors（用户选的 dark / light / graphite）
        var (top, bottom, strokeColor) = DockWindow.BarColors(cfg);
        light = cfg.BarStyle == "light";
        stroke = Color.FromArgb(A(strokeColor.A), strokeColor.R, strokeColor.G, strokeColor.B);
        var brush = new LinearGradientBrush(
            Color.FromArgb(A(top.A), top.R, top.G, top.B),
            Color.FromArgb(A(bottom.A), bottom.R, bottom.G, bottom.B), 90);
        brush.Freeze();
        return brush;
    }

    /// <summary>浅色底座上的图标色：和 Dock 浅色底座的运行指示点同源（近黑，不刺眼）。</summary>
    static readonly Brush IconDark = Frozen(0xE6, 0x1D, 0x1D, 0x1F);
    static readonly Color IconDarkColor = Color.FromArgb(0xE6, 0x1D, 0x1D, 0x1F);
    /// <summary>浅色底座上的分隔线：12% 黑（深色底座是 12% 白）。</summary>
    static readonly Brush SeparatorDark = Frozen(0x24, 0x00, 0x00, 0x00);

    /// <summary>
    /// 把顶栏图标换成指定配色：线条图标 / 图标文字 / 实心点 / 分隔线 / WiFi 位图 / 任务栏开关一起换。
    /// 深色底座用近白（W90），浅色底座用近黑（IconDark）。通知蓝点这类强调色不动。
    /// </summary>
    void ApplyBarIcons(Brush primary, Color wifiColor, Brush separator)
    {
        _barIconBrush = primary;
        _wifiIconColor = wifiColor;
        if (_clock != null) _clock.Foreground = primary;
        if (_imeGlyph != null) _imeGlyph.Foreground = primary;
        if (_btIcon != null) _btIcon.Stroke = primary;
        if (_volIcon != null) _volIcon.Stroke = primary;
        if (_overviewGlyph != null) _overviewGlyph.Stroke = primary;
        if (_ccPill != null) _ccPill.Stroke = primary;
        if (_ccDots != null) _ccDots.Fill = primary;
        foreach (var d in _appsDots) d.Background = primary;
        if (_barSep != null) _barSep.Background = separator;
        if (_wifiIcon != null) _wifiIcon.Source = WifiIcon.CreateImage(WifiIconLevel, wifiColor);
        UpdateTaskbarToggle();      // 任务栏开着 = 强调蓝、关着 = 主色，要用新主色重刷一次
        UpdateStageToggle();
        UpdateBattery();            // 电池壳/百分比跟主色走（充电绿、低电量红除外）
    }

    /// <summary>屏幕尺寸必须用物理像素 ÷ DPI：AppBar 注册后 SystemParameters 会跟着工作区变。</summary>
    double ScreenDpiScale => GlassCapture.DpiScale(this);
    double ScreenWidthDip => Native.GetSystemMetrics(Native.SM_CXSCREEN) / ScreenDpiScale;
    double ScreenHeightDip => Native.GetSystemMetrics(Native.SM_CYSCREEN) / ScreenDpiScale;

    /// <summary>真全屏，或最大化且铺到屏幕顶边（这种情况顶栏会压住标题栏按钮）。</summary>
    static bool IsFullscreenOrMaximized(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        Native.GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId) return false;

        var cls = new StringBuilder(64);
        Native.GetClassName(hwnd, cls, cls.Capacity);
        switch (cls.ToString())
        {
            case "Progman":
            case "WorkerW":
            case "Shell_TrayWnd":
            case "Shell_SecondaryTrayWnd":
            case "Windows.UI.Core.CoreWindow":
                return false;
        }

        if (!Native.GetWindowRect(hwnd, out var r)) return false;
        if (r.Top > 2) return false;                 // 没铺到屏幕顶部：不挡顶栏

        // 只处理主屏上的窗口：副屏最大化不该让主屏顶栏消失
        var mon = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);
        var info = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
        if (Native.GetMonitorInfoW(mon, ref info) && info.rcMonitor.Left > 2) return false;

        var style = Native.GetWindowLongPtr(hwnd, Native.GWL_STYLE).ToInt64();
        if ((style & 0x01000000 /*WS_MAXIMIZE*/) != 0) return true;

        // 真全屏（视频/游戏/F11）：覆盖整个主屏
        return r.Left <= 0 && r.Right >= Native.GetSystemMetrics(Native.SM_CXSCREEN)
                          && r.Bottom >= Native.GetSystemMetrics(Native.SM_CYSCREEN);
    }

    /// <summary>
    /// **顶栏在顶部的那个位置**是否被别的窗口压着 —— 不问前台是谁。
    /// 两个用途：<paramref name="anyWindow"/>=false 只认全屏/最大化窗口（原判据，8×4 宽松阈值）；
    /// =true 时认**任意**窗口（12-05 用户要求："应用不全屏时也会遮挡"，飘一下也要让开）。
    ///
    /// 注意（12-05 改动）：顶栏会让到**屏幕右下角**，所以这里不能读窗口自己的 GetWindowRect
    /// —— 那样读到的已经是底部的矩形。改用「顶栏在顶部时应占的那块矩形」：右上角、
    /// 宽度 = 顶栏实际宽度（通栏形态是整屏），高度 = 顶栏高度 + 顶部留白。
    ///
    /// 判准的做法（避免乱跳）：
    ///   · 自己进程的窗口（顶栏面板、Dock、启动台）一律不算；
    ///   · 桌面 / 任务栏 / 系统 CoreWindow 不算；
    ///   · 任意窗口模式要求"盖住顶栏大半"（宽 ≥50%、高 ≥50%）：悬浮球、输入法候选框、
    ///     通知气泡这种小东西即使飘到角上也不会把顶栏弄走。
    /// 返回压住顶栏的那个窗口，没有则 IntPtr.Zero。
    /// </summary>
    IntPtr FullscreenCoveringBarStrip(bool anyWindow)
    {
        var self = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (self == IntPtr.Zero) return IntPtr.Zero;

        // 顶栏在顶部时应占的矩形（物理像素）
        // **稳定性关键（12-05 用户反馈"边缘位置会一会上一会下"）**：
        // 顶部形态宽 417 DIP、底部形态只有 390 DIP。如果判定矩形跟着"当前宽度"走，
        // 窗口边缘刚好卡在边界上就会死循环：
        //   按 417 算 = 遮挡 → 挪到下面 → 按 390 算 = 没遮挡 → 回顶部 → 又按 417 算 = 遮挡 …
        // 所以基准一律取"顶部形态量到的宽度/高度"和"当前"里更宽的那个，停在哪一侧都不影响判定。
        if (!_bottomMode && ActualWidth > 1)
        {
            _topBarWdip = ActualWidth;
            _topBarHdip = ActualHeight > 1 ? ActualHeight : Height;
        }
        var dpi = ScreenDpiScale;
        var screenW = Native.GetSystemMetrics(Native.SM_CXSCREEN);
        var wDip = Math.Max(_topBarWdip, ActualWidth > 1 ? ActualWidth : 0);
        var hDip = Math.Max(_topBarHdip, ActualHeight > 1 ? ActualHeight : 0);
        // 还没布局出来（ActualWidth 无效）：给个兜底尺寸。别让 NaN 进 (int)Math.Round(NaN)，
        // 那会得到 int.MinValue，矩形直接反过来（Left > Right）判定全废。
        if (wDip <= 1) wDip = 420;
        if (hDip <= 1) hDip = 32;
        var barW = _mode == BarMode.FullBar
            ? screenW
            : Math.Min(screenW, (int)Math.Round((wDip + 16) * dpi));   // 右侧还有约 10 DIP 留白
        var barH = Math.Max(4, (int)Math.Round((hDip + 10) * dpi));     // 顶部形态离屏幕顶 6~8 DIP
        // 回滞：已经挪到下面时往外多留 16 DIP，窗口要真的挪开这么远才算"遮挡解除"，
        // 否则边缘轻微抖动（含 DWM 阴影边界亚像素变化）就会来回切。
        var slackPx = _bottomMode ? (int)Math.Round(16 * dpi) : 0;
        var bar = new Native.RECT
        {
            Left = Math.Max(0, screenW - barW - slackPx),
            Top = 0,
            Right = screenW,
            Bottom = barH + slackPx,
        };
        if (bar.Right - bar.Left < 8 || bar.Bottom - bar.Top < 4) return IntPtr.Zero;

        // 盖住多少才算"遮住"（12-05 用户要求：**只要东西盖在那个位置就算**，不要 50% 那种比例）：
        //  · 任意窗口：只要有实质重叠（宽 ≥8px、高 ≥4px，和原来全屏判据一样宽）就触发 ——
        //    不再要求盖住顶栏一半，否则得把窗口拖过顶栏中线才动（用户实测反馈"要往右拖很多"）。
        //    防止"抖一下就切"靠的是 UpdateFullscreenHide 里的 600ms 持续判定，不是这里卡比例。
        //  · 全屏/最大化：同样的 8×4 阈值，只是额外要求那个窗口是全屏/最大化。
        const int needW = 8;
        const int needH = 4;
        var selfPid = (uint)Environment.ProcessId;

        var hit = IntPtr.Zero;
        // 诊断用：记下"最接近触发"的那个窗口，没触发时能直接从日志看出还差多少 DIP
        var bestId = IntPtr.Zero;
        long bestArea = 0;
        int bestOw = 0, bestOh = 0, bestNeedW = 0;
        Native.EnumWindows((h, _) =>
        {
            if (hit != IntPtr.Zero) return false;                  // 已经找到，停止枚举
            if (h == self) return true;
            // 自己进程的窗口：顶栏面板、Dock、启动台。它们本来就是自己画的，不算遮挡
            Native.GetWindowThreadProcessId(h, out var pid);
            if (pid == selfPid) return true;
            if (!Native.IsWindowVisible(h) || Native.IsIconic(h)) return true;
            // 菜单/下拉这类 owned popup 不算"应用界面压在顶栏上"：它一关就没了，
            // 按它避让会让顶栏跟着一闪（统一规则见 RunningApps.IsOwnedPopup）
            if (RunningApps.IsOwnedPopup(h)) return true;
            if (Native.DwmGetWindowAttribute(h, 14 /*DWMWA_CLOAKED*/, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;
            var cls = new StringBuilder(64);
            Native.GetClassName(h, cls, cls.Capacity);
            switch (cls.ToString())
            {
                case "Progman":
                case "WorkerW":
                case "Shell_TrayWnd":
                case "Shell_SecondaryTrayWnd":
                case "Windows.UI.Core.CoreWindow":
                    return true;
            }
            if (!Native.GetWindowRect(h, out var r)) return true;

            var ow = Math.Min(r.Right, bar.Right) - Math.Max(r.Left, bar.Left);
            var oh = Math.Min(r.Bottom, bar.Bottom) - Math.Max(r.Top, bar.Top);
            if (ow <= 0 || oh <= 0) return true;

            if (ow < needW || oh < needH)
            {
                // 没达标：记下覆盖面积最大的那个，供日志诊断（只在任意窗口模式下）
                if (anyWindow && (long)ow * oh > bestArea)
                {
                    bestArea = (long)ow * oh;
                    bestId = h;
                    bestOw = ow;
                    bestOh = oh;
                    bestNeedW = needW;
                }
                return true;
            }
            if (!anyWindow && !IsFullscreenOrMaximized(h)) return true;
            hit = h;
            return false;
        }, IntPtr.Zero);

        // 探针：把"最接近的候选"翻成 DIP 写进字段，由 UpdateFullscreenHide 节流输出
        if (anyWindow)
        {
            _coverProbe = bestId == IntPtr.Zero
                ? ""
                : $"cover probe: bar={bar.Left / dpi:0}..{bar.Right / dpi:0} y0..{bar.Bottom / dpi:0} dip, " +
                  $"cand=0x{bestId.ToInt64():X} overlap={bestOw / dpi:0}x{bestOh / dpi:0} dip, " +
                  $"need={bestNeedW / dpi:0}x{needH / dpi:0} dip (dpi={dpi:0.##})";
        }
        return hit;
    }

    /// <summary>打开蓝牙面板时把设备列表读出来再重画（读是异步的，避免把面板卡住）。</summary>
    async Task LoadBluetoothForPanelAsync()
    {
        await RefreshBluetoothDevicesAsync();
        if (_panel != null && _panelKind == PanelKind.Bluetooth) RefreshPanel();
    }

    /// <summary>读真实蓝牙设备（打开蓝牙面板、或开关蓝牙后调用）。</summary>
    async Task RefreshBluetoothDevicesAsync()
    {
        try
        {
            _btDevices = await SystemState.GetBluetoothDevicesAsync();
            RunLog.AppendFly($"menubar: bt devices={_btDevices.Count} :: " +
                             string.Join(" / ", _btDevices.Select(d =>
                                 d.Name + (d.Connected ? "(已连接)" : "(未连接)") + (d.IsClassic ? "[经典]" : "[BLE]"))));
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("menubar: bt devices failed " + ex.Message);
        }
    }

    UIElement AppIcon(string exe, string name, double size, double marginRight)
    {
        var src = CachedIcon(exe);
        if (src != null)
            return new Image { Source = src, Width = size, Height = size, Margin = new Thickness(0, 0, marginRight, marginRight) };
        return new Border
        {
            Width = size,
            Height = size,
            Margin = new Thickness(0, 0, marginRight, marginRight),
            CornerRadius = new CornerRadius(size / 4),
            Background = Frozen(0x2E, 0xFF, 0xFF, 0xFF),
            Child = new TextBlock
            {
                Text = name.Substring(0, Math.Min(1, name.Length)),
                FontSize = size / 2.6,
                Foreground = W90,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    static UIElement MoreChip(int count, double size) => new Border
    {
        Width = size,
        Height = size,
        Margin = new Thickness(0, 0, 7, 7),
        CornerRadius = new CornerRadius(size / 4),
        Background = Frozen(0x1F, 0xFF, 0xFF, 0xFF),
        Child = new TextBlock
        {
            Text = "+" + count,
            FontSize = 11,
            Foreground = W65,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        },
    };

    static string WeekName(DateTime t) => new[] { "周日", "周一", "周二", "周三", "周四", "周五", "周六" }[(int)t.DayOfWeek];

    // ================= P/Invoke（只本文件用到） =================

    [DllImport("user32.dll")]
    static extern int GetKeyboardLayoutList(int nBuff, [Out] IntPtr[]? lpList);

    [DllImport("imm32.dll", CharSet = CharSet.Unicode)]
    static extern int ImmGetDescriptionW(IntPtr hkl, StringBuilder buf, int len);

    [DllImport("user32.dll")]
    static extern IntPtr ActivateKeyboardLayout(IntPtr hkl, uint flags);

    [DllImport("user32.dll")]
    static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    const uint WM_CLOSE = 0x0010;
}

internal enum PanelKind
{
    ControlCenter,
    Notification,
    Ime,
    Bluetooth,
    Sound,
    Wifi,
    Apps,
}

/// <summary>
/// 输入法采样器：在一个**没有窗口**的后台 MTA 线程上反复读 TSF 当前输入法与中英模式。
///
/// 为什么不能在 UI 线程读（这是"前几次能变、到文本框里打字后就不变了"的根因，实测 probe/ImeProbe）：
///   ITfInputProcessorProfileMgr::GetActiveProfile 返回的是**调用线程自己的**输入法 profile。
///   菜单栏窗口所在的 UI 线程有窗口、也有自己的输入法上下文，它一旦被激活过，
///   以后就一直返回它自己那份旧值 —— 用户在 Chrome / 微信里怎么切都读不到。
///   同样带消息循环的 STA 隐藏窗口线程也读不到（实测四种情况恒为旧值）。
///   只有"没有窗口的 MTA 线程、每次新建 COM 对象再读"才拿到会话当前真正的值
///   （实测：焦点线程读到什么，它就跟着读到什么，4 次切换全同步）。
///
/// 采样结果做成不可变快照，UI 线程只读引用（volatile 引用赋值是原子的），不共享可变状态。
/// </summary>
internal sealed class ImeSampler
{
    public sealed class Sample
    {
        public int Seq;
        public string Name = "";
        public string? IconFile;
        public int IconIndex = -1;
        public ushort LangId;
        /// <summary>true=中文模式 false=英文模式 null=问不到。</summary>
        public bool? ChineseMode;
        public string Source = "";
        public int Hr;
        public int Ms;
        public IntPtr Anchor;
    }

    volatile Sample? _latest;
    long _seq;
    Thread? _thread;
    IntPtr _userFg;
    readonly ManualResetEventSlim _wake = new(false);

    public Sample? Latest => _latest;

    public void Start()
    {
        if (_thread != null) return;
        _thread = new Thread(Loop) { IsBackground = true, Name = "ime-sampler" };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
    }

    /// <summary>让采样线程立刻采一次（切换输入法后调用，不用等下一个周期）。</summary>
    public void Poke() => _wake.Set();

    void Loop()
    {
        while (true)
        {
            try
            {
                var sw = Stopwatch.StartNew();
                var anchor = TrackUserForeground();
                var ap = ImeProfiles.Query();
                // 中英模式要问「真正拿着焦点的那个控件」：Chrome 这类进程的顶层窗口
                // 对应的 IME 窗口是别人的，用焦点控件才问到它自己那份状态。
                var mode = anchor != IntPtr.Zero
                    ? ImeProfiles.QueryChineseMode(ImeProfiles.FocusControlOf(anchor))
                    : null;
                sw.Stop();

                _latest = new Sample
                {
                    Seq = (int)Interlocked.Increment(ref _seq),
                    Name = ap.Name ?? "",
                    IconFile = ap.IconFile,
                    IconIndex = ap.IconIndex,
                    LangId = ap.LangId,
                    ChineseMode = mode,
                    Source = ap.Source ?? "",
                    Hr = ap.Hr,
                    Ms = (int)sw.ElapsedMilliseconds,
                    Anchor = anchor,
                };
            }
            catch { /* 采样失败保留上一份快照，UI 不会闪成空 */ }

            _wake.Wait(200);
            _wake.Reset();
        }
    }

    /// <summary>最后一个「不是 MacDock 自己」的前台窗口（点顶栏时本进程会短暂成为前台）。</summary>
    IntPtr TrackUserForeground()
    {
        var fg = SystemState.ForegroundWindow();
        if (fg != IntPtr.Zero)
        {
            Native.GetWindowThreadProcessId(fg, out var pid);
            if (pid != 0 && pid != (uint)Environment.ProcessId) _userFg = fg;
        }
        if (_userFg != IntPtr.Zero)
        {
            Native.GetWindowThreadProcessId(_userFg, out var p2);
            if (p2 == 0 || p2 == (uint)Environment.ProcessId) _userFg = IntPtr.Zero;
        }
        return _userFg;
    }
}

/// <summary>菜单栏形态：无背景（只留右上角图标）/ 右上角胶囊 / 通栏菜单栏。</summary>
internal enum BarMode
{
    Plain,
    Capsule,
    FullBar,
}

/// <summary>
/// 菜单栏下面的浮层：16 圆角 + 毛玻璃背板 + 1px 高光描边 + 大阴影，150ms 0.97→1 淡入；点外面/Esc 关闭。
///
/// 毛玻璃做法：窗口是 AllowsTransparency=true 的分层窗口，拿不到 DWM 系统 acrylic，
/// 所以弹出前把面板将覆盖的那块屏幕抓下来模糊（<see cref="GlassCapture"/>），铺在背板最底层，
/// 再叠一层深色染色 —— 底下是什么颜色，面板就是什么颜色的玻璃。
/// </summary>
internal sealed class PopupPanel : Window
{
    /// <summary>窗口比可见面板大一圈，给外阴影留位置（阴影画在窗口内，分层窗口不会裁掉它）。</summary>
    const double ShadowPad = 18;
    const double Radius = 16;

    readonly Border _root;
    readonly Image _bg;
    readonly Border _tint;
    readonly ContentControl _host;
    bool _armed;

    public PopupPanel(double width, UIElement content)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = width + ShadowPad * 2;
        WindowStartupLocation = WindowStartupLocation.Manual;
        FontFamily = MenuBarWindow.UiFont;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        // 面板内的 ScrollViewer 用 macOS 风格细滚动条（默认系统滚动条又宽又亮，和深色玻璃不搭）
        Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = MenuBarWindow.ThinScrollBarStyle();

        _bg = new Image { Stretch = Stretch.Fill, IsHitTestVisible = false };
        RenderOptions.SetBitmapScalingMode(_bg, BitmapScalingMode.Linear);

        // 无底图时退回不透明深色玻璃；有底图时用半透明染色，让模糊的桌面透出来
        _tint = new Border { Background = MenuBarWindow.PanelBg, IsHitTestVisible = false };
        _host = new ContentControl { Content = content, Focusable = false, IsTabStop = false };

        var sheen = new Border
        {
            Height = 130,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            CornerRadius = new CornerRadius(Radius, Radius, 0, 0),
            Background = new LinearGradientBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 90),
        };

        var glass = new Grid();
        glass.Children.Add(_bg);
        glass.Children.Add(_tint);
        glass.Children.Add(sheen);
        glass.Children.Add(new Border { Padding = new Thickness(11), Child = _host });

        _root = new Border
        {
            CornerRadius = new CornerRadius(Radius),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(ShadowPad),
            Child = glass,
            Effect = new DropShadowEffect { BlurRadius = 40, ShadowDepth = 12, Direction = 270, Opacity = 0.5, Color = Colors.Black },
            RenderTransform = new ScaleTransform(0.97, 0.97),
            RenderTransformOrigin = new Point(1, 0),
            Opacity = 0,
        };
        Content = _root;
        _root.SizeChanged += (_, _) => UpdateClip();

        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Deactivated += (_, _) =>
        {
            // HoldOpen：原生菜单/右键菜单弹出来会抢焦点，这时候面板必须留着（否则"右键一下列表就没了"）
            if (!_armed || HoldOpen || !IsVisible) return;
            try { Close(); } catch { /* 关闭过程中再次失焦：忽略 */ }
        };
    }

    /// <summary>为 true 时失焦不自动关闭：转发原生菜单或弹出右键菜单期间用。</summary>
    public bool HoldOpen { get; private set; }

    public void HoldForMenu(bool hold) => HoldOpen = hold;

    /// <summary>Border 不会把子元素裁成圆角，毛玻璃底图会从四个角溢出来。</summary>
    void UpdateClip()
    {
        var w = _root.ActualWidth;
        var h = _root.ActualHeight;
        if (w <= 0 || h <= 0) return;
        _root.Clip = new RectangleGeometry(new Rect(0, 0, w, h), Radius, Radius);
    }

    public void SetContent(UIElement content) => _host.Content = content;

    /// <summary>
    /// 底部模式下内容重建后调用：把面板底边重新贴回 bottomY（顶栏上沿）。
    /// 内容高度可能变了（展开分组、通知增减），不重贴的话面板会往下长、盖住顶栏。
    /// </summary>
    public void ReanchorBottom(double bottomY)
    {
        if (!IsVisible) return;
        // 布局先跑一遍，拿到新的实际高度
        UpdateLayout();
        var h = Math.Max(48, ActualHeight - ShadowPad * 2);
        Top = bottomY - h - ShadowPad;
    }

    /// <summary>
    /// 定位并弹出。fromBottom=false：top 是面板**顶边**，往下长；
    /// fromBottom=true：top 是面板**底边**（贴顶栏上沿），往上长 —— 顶栏让到右下角时用这条。
    /// </summary>
    public void ShowAt(double left, double top, bool fromBottom = false)
    {
        // 内容高度先量出来：窗口还没 Show，拿不到 ActualHeight，而抓屏要用最终矩形。
        // 可用高度按「面板顶到屏幕底部」算，ScrollViewer 收到这个约束后自己出滚动条，
        // 窗口再封一层 MaxHeight —— 之前只限制了 ScrollViewer，结果整块面板底部被cut在屏幕外。
        var panelW = Width - ShadowPad * 2;
        // 底部模式：可用高度 = 底边往上到屏幕顶（留 8px）；顶部模式：顶边往下到屏幕底（留 30px）
        var availH = fromBottom
            ? Math.Max(160, top - 8)
            : Math.Max(160, SystemParameters.PrimaryScreenHeight - top - 30);
        _root.Measure(new Size(panelW, availH));
        var h = Math.Max(48, Math.Min(_root.DesiredSize.Height, availH));
        MaxHeight = h + ShadowPad * 2;
        if (fromBottom) top -= h;                 // 底边对齐 → 反推顶边

        var dpi = GlassCapture.DpiScale(this);
        var shot = GlassCapture.CaptureBlurred(
            (int)Math.Round(left * dpi), (int)Math.Round(top * dpi),
            (int)Math.Round(panelW * dpi), (int)Math.Round(h * dpi));
        if (shot != null)
        {
            _bg.Source = shot;
            _tint.Background = MenuBarWindow.GlassTint;   // 有底图 → 半透明染色
        }

        Left = left - ShadowPad;
        Top = top - ShadowPad;
        Show();
        Activate();

        // 顶部模式从右上角放大；底部模式从右下角放大（贴着顶栏那一侧）
        _root.RenderTransformOrigin = fromBottom ? new Point(1, 1) : new Point(1, 0);
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(150);
        _root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
        var st = (ScaleTransform)_root.RenderTransform;
        st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.97, 1, dur) { EasingFunction = ease });
        st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.97, 1, dur) { EasingFunction = ease });

        // 激活完成后才允许“失焦自动关闭”，否则 Show 的瞬间就会 Deactivated
        Dispatcher.BeginInvoke(new Action(() => _armed = true), DispatcherPriority.ApplicationIdle);
    }
}

/// <summary>一条通知。</summary>
internal sealed class NotifItem
{
    public uint Id;
    public (uint Id, string App, DateTime Created) Key => (Id, Aumid, CreatedAt);
    public string Aumid = "";
    public string Title = "";
    public string Body = "";
    public string Time = "";
    /// <summary>通知的原始创建时间（本地时间）：排序靠它，Time 只是给人看的相对时间文案。</summary>
    public DateTime CreatedAt;
}

/// <summary>按应用分组的一组通知。</summary>
internal sealed class NotifGroup
{
    public string App = "";
    public string Key = "";
    public string Glyph = "";
    public string Color = "#0A84FF";
    public bool Expanded = true;
    public List<NotifItem> Items = new();
}
