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
/// 数据分层（P0 原型）：
///   真实数据：时钟、输入法列表（GetKeyboardLayoutList）、后台应用（EnumWindows + shell 图标）
///   本地状态：音量、亮度、蓝牙开关、勿扰（滑块与开关真的能拖/能切，但不驱动硬件；
///             接真数据的位置在 UpdateVolumeIcon / SetBrightness / ToggleBluetooth 里，见注释）
///   通知：假数据（接系统通知需要 sparse package 包标识，见 README 设计文档）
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
    /// <summary>真实蓝牙设备 / 音频输出设备（打开面板时现读，不做缓存）。</summary>
    List<SystemState.BtDevice> _btDevices = new();
    List<SystemState.AudioDevice> _audioDevices = new();
    /// <summary>全屏或最大化应用在前面时顶栏让开，鼠标移到屏幕顶边再滑出来。</summary>
    bool _hiddenForFullscreen;
    /// <summary>输入法采样器：在无窗口的后台线程上读 TSF（见 ImeSampler 注释）。</summary>
    readonly ImeSampler _sampler = new();
    readonly List<NotifGroup> _notifs = new();
    readonly HashSet<string> _hiddenApps = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, ImageSource?> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    StackPanel _appIconsPanel = null!;
    bool _notifAllowed;
    bool _tsfNullLogged;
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
    Shapes.Path _wifiIcon = null!;

    // ---------------- 图标几何（24×24，线性 1.5px，仿 SF Symbols） ----------------
    const string GBluetooth = "M7 7 L17 17 L12 21 L12 3 L17 7 L7 17";
    const string GSpeaker = "M4 9 L4 15 L7.5 15 L13 19 L13 5 L7.5 9 Z";
    const string GVolMid = GSpeaker + " M16 8.5 A 5 5 0 0 1 16 15.5";
    const string GVolHigh = GVolMid + " M18.5 6 A 8.5 8.5 0 0 1 18.5 18";
    const string GVolMute = GSpeaker + " M16.5 9 L21 15 M21 9 L16.5 15";
    const string GSun = "M8 12 A 4 4 0 1 0 16 12 A 4 4 0 1 0 8 12 Z M12 2 L12 4.5 M12 19.5 L12 22 M2 12 L4.5 12 M19.5 12 L22 12 M4.9 4.9 L6.7 6.7 M17.3 17.3 L19.1 19.1 M19.1 4.9 L17.3 6.7 M6.7 17.3 L4.9 19.1";
    const string GMoon = "M20 14.5 A 8 8 0 1 1 9.5 4 A 6.5 6.5 0 0 0 20 14.5 Z";
    const string GWiFi = "M2.5 8.8 A 13.5 13.5 0 0 1 21.5 8.8 M6 12.4 A 8.5 8.5 0 0 1 18 12.4 M9.6 16 A 3.4 3.4 0 0 1 14.4 16";

    /// <summary>系统在输入法/键盘布局变化时发给顶层窗口的消息。</summary>
    const int WM_INPUTLANGCHANGE = 0x0051;

    public MenuBarWindow(string? autoPanel = null)
    {
        WindowStyle = WindowStyle.None;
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

        LoadIme();
        LoadApps();
        _notifAllowed = NotificationService.IsAccessAllowed();   // 构造时就同步读一次，面板第一眼不会误报"未授权"
        // 真实状态：音量读主输出端点，亮度读显示器 DDC/CI（不支持则滑块置灰）
        if (SystemState.TryGetVolume(out var vol0)) _volume = vol0;
        _brightnessSupported = SystemState.TryGetBrightness(out var br0);
        if (_brightnessSupported) _brightness = br0;
        BuildUi();
        RunLog.AppendFly($"menubar: volume={_volume} brightness={(_brightnessSupported ? _brightness.ToString("0") : "unsupported")} apps={_apps.Count} ime={_imes.Count} notifAllowed={_notifAllowed}");
        _ = SyncBluetoothAsync();
        _ = SyncWifiAsync();
        _ = RefreshBluetoothDevicesAsync();      // 控制中心的"已连接 N 个"要用真实设备数
        _ = LoadNotificationsAsync();
        NotificationService.Changed += () => Dispatcher.BeginInvoke(new Action(() => _ = LoadNotificationsAsync()));
        NotificationService.StartWatching();

        // 兜底轮询：事件是主路（Changed），这里只防止漏事件。
        // 原来 3 秒一次并且每次都重建整个面板，导致展开状态被冲掉、看着像"点了没反应"。
        _notifTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(8) };
        _notifTimer.Tick += OnNotifTimer;
        _notifTimer.Start();
        ApplyMode(BarMode.Plain);

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) => UpdateClock();
        timer.Start();
        UpdateClock();

        // 全屏 / 最大化应用在前面时顶栏让开：250ms 一查。原来 1500ms 一查，
        // 全屏或最大化之后最长要等 1.5 秒才让开 —— 那段时间时钟正好压在窗口的「— ▢ ✕」上（用户截图就是这样）。
        // 让开之后鼠标移到屏幕顶边会滑出来，离开顶部再缩回去。
        var fsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        fsTimer.Tick += (_, _) => UpdateFullscreenHide();
        fsTimer.Start();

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
            if (!string.IsNullOrEmpty(autoPanel))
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
            Native.GetWindowThreadProcessId(h, out var pid);
            if (pid == self) return true;
            try
            {
                var p = Process.GetProcessById((int)pid);
                if (skip.Contains(p.ProcessName)) return true;
                var exe = p.MainModule?.FileName;
                if (string.IsNullOrEmpty(exe) || !seen.Add(exe)) return true;
                fresh.Add((p.ProcessName, exe, h));
            }
            catch { /* 受保护进程读不到 MainModule，跳过 */ }
            return true;
        }, IntPtr.Zero);

        // 重新枚举时整体换掉（这个方法现在每 5 秒会被调一次，开关程序要能跟上）
        _apps.Clear();
        _apps.AddRange(fresh);
    }

    // ================= 菜单栏 =================

    void BuildUi()
    {
        _right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        // 后台应用：最多 3 个小图标，点击展开完整列表（右键图标有功能菜单）
        _appIconsPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _right.Children.Add(Item(_appIconsPanel, () => Toggle(PanelKind.Apps), "后台应用"));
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
            Text = "A", FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = W90,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        var imeBox = new Grid { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
        imeBox.Children.Add(_imeImage);
        imeBox.Children.Add(_imeGlyph);
        _imeItem = Item(imeBox, () => Toggle(PanelKind.Ime), "输入法");
        _right.Children.Add(_imeItem);

        // WiFi / 蓝牙 / 声音
        _wifiIcon = Glyph(GWiFi, 16, 1.5);
        _right.Children.Add(Item(_wifiIcon, () => Toggle(PanelKind.Wifi), "WiFi"));

        _btIcon = Glyph(GBluetooth, 15, 1.6);
        _right.Children.Add(Item(_btIcon, () => Toggle(PanelKind.Bluetooth), "蓝牙"));

        _volIcon = Glyph(GVolMid, 15, 1.5);
        _right.Children.Add(Item(_volIcon, () => Toggle(PanelKind.Sound), "声音"));

        // 控制中心（双药丸）
        _right.Children.Add(Item(ControlCenterIcon(), () => Toggle(PanelKind.ControlCenter), "控制中心"));

        // 时间（macOS 新版：点时间开通知中心）
        _clock = new TextBlock
        {
            FontSize = 12, Foreground = W90,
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
        var clockItem = Item(clockBox, () => Toggle(PanelKind.Notification), "通知中心", padding: new Thickness(9, 0, 6, 0));
        clockItem.Margin = new Thickness(6, 0, 0, 0);

        // 通栏：左列留空（以后放 Logo / 应用菜单），右列状态项
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var sep = new Border { Width = 1, Height = 13, Background = W12, Margin = new Thickness(2, 0, 4, 0) };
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

    void AlignBar()
    {
        if (_mode == BarMode.FullBar) return;
        var gap = _mode == BarMode.Capsule ? 12 : 10;
        Left = SystemParameters.PrimaryScreenWidth - ActualWidth - gap;
    }

    void UpdateClock()
    {
        var t = DateTime.Now;
        // 用户要求：星期前面也带日期，如「11月30日 周日 20:57」
        _clock.Text = t.ToString("M月d日") + " " + WeekName(t) + " " + t.ToString("HH:mm");
    }

    void UpdateVolumeIcon()
    {
        _volIcon.Data = Geometry.Parse(_volume <= 0 ? GVolMute : _volume < 34 ? GSpeaker : _volume < 67 ? GVolMid : GVolHigh);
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

    void UpdateWifiVisuals()
    {
        if (_wifiIcon != null) _wifiIcon.Opacity = WifiEnabled ? 1 : 0.45;
    }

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

            // netsh 读到的永远是系统"上一次扫描"的缓存：刚打开面板常常只有当前那一个网络，
            // 触发一次扫描、等系统扫完再读，才和 Windows 自己的网络列表对得上（实测 1 → 18 个）。
            if (rescan)
            {
                await SystemState.TriggerWifiScanAsync();
                await Task.Delay(1800);
            }

            _wifiNetworks = await SystemState.ReadWifiNetworksAsync();
            if (_panel != null && _panelKind == PanelKind.Wifi) RefreshPanel();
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

    /// <summary>网络右键菜单：连接 / 断开 / 网络设置（和 Windows 网络图标的右键体验一致）。</summary>
    ContextMenu BuildWifiMenu(string ssid, bool isCurrent)
    {
        var menu = new ContextMenu
        {
            Background = Frozen(0xF2, 0x28, 0x28, 0x2C),
            BorderBrush = Frozen(0x38, 0xFF, 0xFF, 0xFF),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(2),
        };

        MenuItem Make(string header, bool enabled = true)
        {
            var mi = new MenuItem
            {
                Header = header,
                Foreground = enabled ? W90 : W40,
                Background = Brushes.Transparent,
                Padding = new Thickness(10, 5, 14, 5),
                IsEnabled = enabled,
            };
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

    /// <summary>读系统通知：有身份 + 已授权时用真实通知替换示例数据。</summary>
    async Task LoadNotificationsAsync()
    {
        if (_notifLoading) return;                 // 事件和轮询可能同时进来，避免交错清空 _notifs
        _notifLoading = true;
        try
        {
            if (!NotificationService.HasIdentity())
            {
                RunLog.AppendFly("menubar: notification no identity");
                return;
            }

            // 已授权时同步读状态就够了（廉价）；只有没授权才可能弹系统授权框
            _notifAllowed = NotificationService.IsAccessAllowed() || await NotificationService.EnsureAccessAsync();
            if (!_notifAllowed)
            {
                if (_panel != null && _panelKind == PanelKind.Notification) RefreshPanel();
                return;
            }

            var (groups, platform) = await NotificationService.FetchAsync();
            ApplyNotifGroups(groups, platform);
        }
        finally
        {
            _notifLoading = false;
            // 面板开着读勤一点（看着像实时），关着就慢一点少占 CPU
            if (_notifTimer != null)
            {
                var want = _panel != null && _panelKind == PanelKind.Notification
                    ? TimeSpan.FromSeconds(1.5)
                    : TimeSpan.FromSeconds(4);
                if (_notifTimer.Interval != want) _notifTimer.Interval = want;
            }
        }
    }

    void ApplyNotifGroups(List<NotifGroup> groups, int platform)
    {
        // 把「展开/收起」搬过来：Fetch 每次生成新对象，不搬的话用户点头部展开后，
        // 下一次轮询就把它打回收起态 —— 表现就是"点了没反应"。
        foreach (var g in groups)
        {
            var old = _notifs.FirstOrDefault(x => x.App == g.App);
            if (old != null) g.Expanded = old.Expanded;
        }

        // 数据没变就不重建 UI：频繁重建会让面板闪烁，还会丢掉 hover / 滚动位置
        var fp = NotifFingerprint(groups);
        var changed = fp != _notifFingerprint;
        var before = _notifs.Sum(g => g.Items.Count);
        _notifFingerprint = fp;
        _notifs.Clear();
        _notifs.AddRange(groups);

        if (!changed) return;

        // 面板没开着的时候来了新通知：时钟旁亮一个小蓝点，别让人以为"通知中心是死的"
        var after = groups.Sum(g => g.Items.Count);
        var panelOpen = _panel != null && _panelKind == PanelKind.Notification;
        if (!panelOpen && after > before && _notifDot != null) _notifDot.Visibility = Visibility.Visible;

        if (panelOpen) RefreshPanel();
        RunLog.AppendFly($"menubar: notifications platform={platform} groups={groups.Count} items={after}");
    }

    static string NotifFingerprint(List<NotifGroup> gs) =>
        string.Join("|", gs.Select(g => g.App + "#" + g.Items.Count + "#" +
            string.Join(",", g.Items.Select(i => i.Id))));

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
        if (kind == PanelKind.Bluetooth) _ = LoadBluetoothForPanelAsync();
        if (kind == PanelKind.Wifi) _ = LoadWifiForPanelAsync();
        if (kind == PanelKind.Apps) _ = RefreshTrayAsync();
        ClosePanel();
        _panelScrollOffset = 0;          // 新开面板从顶部开始
        var width = kind switch
        {
            PanelKind.ControlCenter => 308.0,
            PanelKind.Notification => 340.0,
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

        var panel = new PopupPanel(width, WrapScroll(content));
        panel.Closed += (_, _) => { if (ReferenceEquals(_panel, panel)) _panel = null; };
        _panel = panel;
        _panelKind = kind;

        var right = _mode switch { BarMode.Capsule => 12.0, BarMode.Plain => 10.0, _ => 10.0 };
        var top = _mode switch { BarMode.Capsule => 8 + 30 + 6.0, BarMode.Plain => 6 + 28 + 6.0, _ => 28 + 6.0 };
        panel.ShowAt(SystemParameters.PrimaryScreenWidth - width - right, top);
    }

    void ClosePanel()
    {
        var p = _panel;
        _panel = null;
        p?.Close();
    }

    void OnNotifTimer(object? sender, EventArgs e) => _ = LoadNotificationsAsync();

    /// <summary>通知多时面板不会超出屏幕：内部滚动，滚轮 / 细滚动条 / 拖动都能用。</summary>
    UIElement WrapScroll(UIElement content)
    {
        // 132 = 顶部让开菜单栏 + 面板自身 padding(22) + 阴影圈(36) + 底部边距
        var maxH = Math.Max(240, SystemParameters.PrimaryScreenHeight - 148);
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
        }));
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
            Child = Glyph(GWiFi, 16, 1.6),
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

        // 亮度 / 声音（真实硬件）
        // 亮度：显式读一次当前值（开机时若显示器还没就绪，这里会重试成功并点亮滑块）
        if (SystemState.TryGetBrightness(out var brNow)) { _brightness = brNow; _brightnessSupported = true; }
        else _brightnessSupported = false;
        root.Children.Add(SliderRow(Glyph(GSun, 16, 1.5), _brightnessSupported ? _brightness : 0, v =>
        {
            _brightness = v;
            if (!SystemState.TrySetBrightness(v))
                RunLog.AppendFly($"menubar: brightness set {v:0} failed");
        }, enabled: _brightnessSupported,
           hint: _brightnessSupported ? null : "显示器暂时不响应亮度调节（DDC/CI），稍后重试或检查显示器设置"));

        root.Children.Add(SliderRow(Glyph(GVolHigh, 16, 1.5), _volume, v =>
        {
            _volume = v;
            SystemState.TrySetVolume(v);
            UpdateVolumeIcon();
        }));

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

        return root;
    }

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

        // 当前网络（连着才显示）
        if (_wifiState is { Connected: true } cs)
        {
            root.Children.Add(new TextBlock { Text = "当前网络", FontSize = 11, Foreground = W65, Margin = new Thickness(2, 6, 2, 6) });
            var cur = Card(new Thickness(11, 8, 11, 8), 6);
            var cg = new Grid();
            cg.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            cg.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var ctext = new StackPanel();
            ctext.Children.Add(new TextBlock { Text = cs.Ssid, FontSize = 12, Foreground = W90, TextTrimming = TextTrimming.CharacterEllipsis });
            ctext.Children.Add(new TextBlock { Text = $"已连接 · 信号 {cs.Signal}%", FontSize = 10.5, Foreground = W65, Margin = new Thickness(0, 1, 0, 0) });
            cg.Children.Add(ctext);
            var dis = new Border
            {
                CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 4, 8, 4),
                Background = Frozen(0x22, 0xFF, 0xFF, 0xFF), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = "断开", FontSize = 11, Foreground = W90 },
            };
            dis.Cursor = Cursors.Hand;
            dis.MouseLeftButtonUp += async (_, e) =>
            {
                e.Handled = true;
                await SystemState.DisconnectWifiAsync();
                await Task.Delay(1200);
                await LoadWifiForPanelAsync();
                RefreshPanel();
            };
            Grid.SetColumn(dis, 1);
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
            var sub = $"{n.Signal}%" + (n.Secure ? " · 加密" : " · 开放") + (n.Saved ? " · 已保存" : "");
            var row = DeviceRow(n.Ssid, GWiFi, sub, isCurrent || n.Saved);
            if (isCurrent) row.Background = Frozen(0x1F, 0x0A, 0x84, 0xFF);
            row.Cursor = Cursors.Hand;
            var ssid = n.Ssid;
            // 右键菜单：连接 / 断开 / 网络设置（和 Windows 网络图标的右键体验一致）
            row.ContextMenu = BuildWifiMenu(ssid, isCurrent);
            row.MouseEnter += (_, _) => { if (!isCurrent) row.Background = HoverBg; };
            row.MouseLeave += (_, _) => { if (!isCurrent) row.Background = Brushes.Transparent; };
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

    // ================= 通知中心（系统通知，按应用分组） =================

    UIElement BuildNotificationCenter()
    {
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
            hint.Child = new TextBlock { Text = "系统通知未授权 · 点此申请", FontSize = 11.5, Foreground = W90 };
            hint.MouseLeftButtonUp += (_, e) => { e.Handled = true; _ = LoadNotificationsAsync(); };
            root.Children.Add(hint);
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
            Text = total > 0 ? total + " 条通知" : "暂无通知",
            FontSize = 10.5, Foreground = W65,
        };

        g.Children.Add(left);
        g.Children.Add(counter);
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

        foreach (var it in (g.Expanded ? g.Items : g.Items.Take(1).ToList())) wrap.Children.Add(BuildNotifCard(g, it));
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
            if (it.Id != 0) NotificationService.Remove(it.Id);   // 连系统通知一起清，不然下次轮询又回来
            g.Items.Remove(it);
            _notifFingerprint = NotifFingerprint(_notifs);
            RefreshPanel();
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
        if (!string.IsNullOrWhiteSpace(it.Aumid) && NotificationService.ActivateApp(it.Aumid))
        {
            RunLog.AppendFly($"menubar: notif activate ok(uwp) app={g.App} aumid={it.Aumid}");
            ClosePanel();
            return;
        }

        var hwnd = FindWindowByTitle(g.App);
        if (hwnd != IntPtr.Zero)
        {
            RunLog.AppendFly($"menubar: notif activate ok(window) app={g.App}");
            ActivateApp(hwnd);                // 内部会 ClosePanel
            return;
        }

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
        foreach (var it in g.Items)
            if (it.Id != 0) NotificationService.Remove(it.Id);
        g.Items.Clear();
        _notifFingerprint = NotifFingerprint(_notifs);   // 清完指纹要跟着变，不然下次轮询认为"没变化"不刷新
        RefreshPanel();
    }

    void ClearAllNotifications()
    {
        foreach (var g in _notifs)
        {
            foreach (var it in g.Items)
                if (it.Id != 0) NotificationService.Remove(it.Id);
            g.Items.Clear();
        }
        _notifFingerprint = NotifFingerprint(_notifs);
        RefreshPanel();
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
        try { RunningApps.Activate(hwnd); } catch (Exception ex) { RunLog.AppendFly("menubar: activate failed " + ex.Message); }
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

        // 设备列表是真数据（原来写死「Mac 键盘 / AirPods Pro / 鼠标」和电量，和本机毫无关系）
        root.Children.Add(new TextBlock { Text = "设备", FontSize = 11, Foreground = W65, Margin = new Thickness(2, 4, 2, 6) });
        if (_btDevices.Count == 0)
            root.Children.Add(new TextBlock
            {
                Text = _btOn ? "还没有配对过的设备" : "蓝牙已关闭",
                FontSize = 11, Foreground = W40, Margin = new Thickness(4, 0, 4, 6),
            });
        foreach (var d in _btDevices)
            root.Children.Add(DeviceRow(d.Name, GBluetooth, d.Connected ? "已连接" : "未连接", d.Connected));

        var settings = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 4, 0, 0) };
        settings.Child = new TextBlock { Text = "蓝牙设置…", FontSize = 12.5, Foreground = W90 };
        settings.MouseEnter += (_, _) => settings.Background = HoverBg;
        settings.MouseLeave += (_, _) => settings.Background = Brushes.Transparent;
        settings.MouseLeftButtonUp += (_, e) => { e.Handled = true; Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true }); ClosePanel(); };
        root.Children.Add(settings);
        return root;
    }

    Border DeviceRow(string name, string? iconData, string sub, bool connected)    {
        var card = Card(new Thickness(11, 8, 11, 8), 6);
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(9) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        UIElement ico = iconData != null
            ? Glyph(iconData, 15, 1.5, connected ? W90 : W40)
            : new Shapes.Ellipse { Width = 8, Height = 8, Fill = W40 };
        var icoHost = new ContentControl { Content = ico, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(icoHost, 0);
        g.Children.Add(icoHost);
        var text = new StackPanel();
        text.Children.Add(new TextBlock { Text = name, FontSize = 12, Foreground = W90, TextTrimming = TextTrimming.CharacterEllipsis });
        if (!string.IsNullOrEmpty(sub)) text.Children.Add(new TextBlock { Text = sub, FontSize = 10.5, Foreground = W65, Margin = new Thickness(0, 1, 0, 0) });
        Grid.SetColumn(text, 2);
        g.Children.Add(text);
        card.Child = g;
        return card;
    }

    UIElement BuildSoundPanel()
    {
        var root = new StackPanel();
        root.Children.Add(new TextBlock { Text = "声音", FontSize = 13, Foreground = W90, FontWeight = FontWeights.SemiBold, Margin = new Thickness(2, 2, 2, 8) });

        // 音量滑块真的调系统音量（原来只改了图标，声音一点没变）
        if (SystemState.TryGetVolume(out var vNow)) _volume = vNow;
        root.Children.Add(SliderRow(Glyph(GVolHigh, 16, 1.5), _volume, v =>
        {
            _volume = v;
            if (!SystemState.TrySetVolume(v)) RunLog.AppendFly($"menubar: volume set {v:0} failed");
            UpdateVolumeIcon();
        }));

        // 输出设备：真实端点列表，默认那台打「默认输出」，点一下就切过去
        root.Children.Add(new TextBlock { Text = "输出设备", FontSize = 11, Foreground = W65, Margin = new Thickness(2, 4, 2, 6) });
        _audioDevices = SystemState.GetRenderDevices();
        if (_audioDevices.Count == 0)
            root.Children.Add(new TextBlock { Text = "没有可用的播放设备", FontSize = 11, Foreground = W40, Margin = new Thickness(4, 0, 4, 6) });
        foreach (var d in _audioDevices)
        {
            var row = DeviceRow(d.Name, null, d.IsDefault ? "默认输出" : "点击切换为默认输出", true);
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
        var running = _apps.Where(x => !_hiddenApps.Contains(x.Exe)).ToList();
        if (running.Count > 0)
        {
            root.Children.Add(new Border { Height = 1, Background = W12, Margin = new Thickness(2, 8, 2, 7) });
            var h2 = new Grid { Margin = new Thickness(2, 0, 2, 6) };
            h2.Children.Add(new TextBlock { Text = "运行中的应用", FontSize = 11, Foreground = W65 });
            h2.Children.Add(new TextBlock
            {
                Text = running.Count + " 个", FontSize = 10.5, Foreground = W40,
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            });
            root.Children.Add(h2);

            foreach (var a in running)
            {
                var app = a;
                var row = TrayRow(app.Name, app.Exe,
                    () => ActivateApp(app.Hwnd),
                    p => ShowAppContextMenu(app, p),
                    IsFlashing(app.Exe));
                root.Children.Add(row);
            }
        }
        return root;
    }

    /// <summary>面板里的一行：图标 + 名字；左键、右键各自有行为，闪动时整行泛蓝。</summary>
    Border TrayRow(string name, string exe, Action onLeft, Action<(int X, int Y)> onRight, bool flashing)
    {
        var row = new Border
        {
            CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 6, 8, 6),
            Margin = new Thickness(0, 0, 0, 2), Cursor = Cursors.Hand, Background = Brushes.Transparent,
        };
        var g = new Grid();
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(9) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var ico = AppIcon(exe, name, 26, 0);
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
    /// 运行中应用的右键菜单。
    /// 第一优先：这个程序在系统托盘里有图标 → 直接把右键转给它，弹**它自己的菜单**
    ///          （这才是"Windows 里右键那个程序"真正给的东西，微信/QQ/Doubao 都是这样）。
    /// 退路：纯窗口程序（没有托盘图标）→ 给一份任务栏右键那类常用操作。
    /// </summary>
    void ShowAppContextMenu((string Name, string Exe, IntPtr Hwnd) app, (int X, int Y) at)
    {
        Native.GetWindowThreadProcessId(app.Hwnd, out var pid);
        var tray = _trays.FirstOrDefault(t => t.Pid == pid)
                   ?? _trays.FirstOrDefault(t => string.Equals(t.Exe, app.Exe, StringComparison.OrdinalIgnoreCase));
        if (tray != null)
        {
            RunLog.AppendFly($"menubar: app right -> tray menu app={app.Name}");
            OpenTrayApp(tray, true, at);
            return;
        }

        RunLog.AppendFly($"menubar: app right -> builtin menu app={app.Name}");
        var menu = BuildAppMenu(app);
        menu.PlacementTarget = _panel;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    /// <summary>行元素中心点的物理像素坐标（右键转发时把光标放这儿，程序弹出的菜单才会出现在图标旁边）。</summary>
    static (int X, int Y) GdiPoint(FrameworkElement el)
    {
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
                    <Border x:Name='ThumbBorder' Width='4' CornerRadius='2'
                            Background='#45FFFFFF' HorizontalAlignment='Center'/>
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

    static UIElement ControlCenterIcon()
    {
        // 矢量精确绘制：两条药丸 + 各一个实心圆（比之前收小一档）
        var pills = new GeometryGroup();
        pills.Children.Add(new RectangleGeometry(new Rect(0.65, 0.65, 13.7, 5.4), 2.7, 2.7));
        pills.Children.Add(new RectangleGeometry(new Rect(0.65, 8.15, 13.7, 5.4), 2.7, 2.7));
        var dots = new GeometryGroup();
        dots.Children.Add(new EllipseGeometry(new Point(10.6, 3.35), 1.55, 1.55));
        dots.Children.Add(new EllipseGeometry(new Point(4.4, 10.85), 1.55, 1.55));

        var g = new Grid { Width = 15, Height = 14 };
        g.Children.Add(new Shapes.Path { Data = pills, Stroke = W90, StrokeThickness = 1.25, Fill = Brushes.Transparent });
        g.Children.Add(new Shapes.Path { Data = dots, Fill = W90 });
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

    Border SliderRow(UIElement icon, double value, Action<double> onChanged, bool enabled = true, string? hint = null)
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
            BindSlider(track, fill, value, onChanged);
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

    static void BindSlider(Border track, Border fill, double value, Action<double> onChanged)
    {
        void Apply() => fill.Width = Math.Max(0, track.ActualWidth * value / 100.0);
        track.SizeChanged += (_, _) => Apply();

        var drag = false;
        void Set(Point p)
        {
            var w = Math.Max(1, track.ActualWidth);
            value = Math.Max(0, Math.Min(100, p.X / w * 100));
            onChanged(value);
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
        track.MouseLeftButtonUp += (_, _) => { drag = false; track.ReleaseMouseCapture(); };
        track.LostMouseCapture += (_, _) => drag = false;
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
        miMin.Click += (_, _) => { Native.ShowWindow(app.Hwnd, Native.SW_MINIMIZE); ClosePanel(); };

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
        return menu;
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
            Native.GetWindowThreadProcessId(h, out var p);
            if (p == pid) list.Add(h);
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// <summary>图标只提取一次：SHGetFileInfo 每次几十毫秒，面板每次重开会明显卡顿。</summary>
    ImageSource? CachedIcon(string exe)
    {
        if (_iconCache.TryGetValue(exe, out var cached)) return cached;
        var src = Shortcuts.IconForPath(exe);
        _iconCache[exe] = src;
        return src;
    }

    void RebuildAppIcons()
    {
        // 顶栏那三个小图标现在来自真实托盘（原来取自"有窗口的程序"，和右下角托盘不是一回事）
        _appIconsPanel.Children.Clear();
        foreach (var t in _trays.Take(3))
        {
            var src = CachedIcon(t.Exe);
            if (src == null) continue;
            var img = new Image
            {
                Source = src, Width = 13, Height = 13,
                Margin = new Thickness(1, 0, 1, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            if (IsFlashing(t.Exe)) img.Opacity = 0.45;   // 来消息时图标一明一暗
            _appIconsPanel.Children.Add(img);
        }
        if (_appIconsPanel.Children.Count == 0) _appIconsPanel.Children.Add(Text("应用", 12, W90));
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
            // 没有可用坐标时退到屏幕右上角，至少不会把菜单弹到 (0,0)
            x = (int)Math.Round(SystemParameters.PrimaryScreenWidth) - 60;
            y = 40;
        }
        ClosePanel();

        // 左键：优先"进入应用"（用户要的"点击也能进入应用"），再补一次托盘左键
        if (!rightClick && icon.MainWindow != IntPtr.Zero)
        {
            TryActivate(icon.MainWindow);
            RunLog.AppendFly($"menubar: tray left -> window app={icon.Name}");
            return;
        }
        if (!rightClick)
        {
            TryActivate(icon.MainWindow);
            RunLog.AppendFly($"menubar: tray left app={icon.Name} (no window)");
        }
        var ok = TrayIcons.Invoke(icon, rightClick, x, y);
        RunLog.AppendFly($"menubar: tray {(rightClick ? "right" : "left")} app={icon.Name} ok={ok}");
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

        // 顶栏图标明暗交替几下；面板开着就重画（行背景泛蓝）
        RebuildAppIcons();
        if (_panel != null && _panelKind == PanelKind.Apps) RefreshPanel();
        if (_notifDot != null && (_panel == null || _panelKind != PanelKind.Notification))
            _notifDot.Visibility = Visibility.Visible;

        Pulse(() => IsFlashing(exe), RebuildAppIcons, 10);
    }

    /// <summary>在测试条件成立期间，每 400ms 抖一次 UI（闪动效果），条件失效即停。</summary>
    void Pulse(Func<bool> alive, Action tick, int maxTicks)
    {
        var n = 0;
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        t.Tick += (_, _) =>
        {
            n++;
            if (n >= maxTicks || !alive()) { t.Stop(); tick(); return; }
            tick();
        };
        t.Start();
    }

    // ================= 全屏 / 最大化：顶栏让开 =================

    /// <summary>
    /// 前台是「真全屏」或「最大化」应用时把顶栏收起来（用户要求：全屏时隐藏，最大化时也别挡着
    /// 窗口右上角的「— ▢ ✕」）。
    /// 用户明确要求：全屏/最大化期间鼠标滑到屏幕顶边也不要再弹出来——以前这里有个"贴顶显现"，
    /// 全屏看视频时往下拖动鼠标就会把顶栏拽出来盖住画面，所以直接去掉这条热区。
    /// </summary>
    void UpdateFullscreenHide()
    {
        if (!IsLoaded) return;
        var fg = SystemState.ForegroundWindow();
        var full = IsFullscreenOrMaximized(fg);

        if (full)
        {
            if (!_hiddenForFullscreen)
            {
                _hiddenForFullscreen = true;
                RunLog.AppendFly($"menubar: fullscreen/max -> hide (fg=0x{fg.ToInt64():X})");
            }
            if (IsVisible) { ClosePanel(); Hide(); }
            return;
        }

        if (_hiddenForFullscreen)
        {
            _hiddenForFullscreen = false;
            RunLog.AppendFly("menubar: fullscreen/max exited -> bar returns");
        }
        if (!IsVisible) Show();
    }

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
                             string.Join(" / ", _btDevices.Select(d => d.Name + (d.Connected ? "(已连接)" : "(未连接)"))));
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
            if (!_armed || !IsVisible) return;
            try { Close(); } catch { /* 关闭过程中再次失焦：忽略 */ }
        };
    }

    /// <summary>Border 不会把子元素裁成圆角，毛玻璃底图会从四个角溢出来。</summary>
    void UpdateClip()
    {
        var w = _root.ActualWidth;
        var h = _root.ActualHeight;
        if (w <= 0 || h <= 0) return;
        _root.Clip = new RectangleGeometry(new Rect(0, 0, w, h), Radius, Radius);
    }

    public void SetContent(UIElement content) => _host.Content = content;

    public void ShowAt(double left, double top)
    {
        // 内容高度先量出来：窗口还没 Show，拿不到 ActualHeight，而抓屏要用最终矩形。
        // 可用高度按「面板顶到屏幕底部」算，ScrollViewer 收到这个约束后自己出滚动条，
        // 窗口再封一层 MaxHeight —— 之前只限制了 ScrollViewer，结果整块面板底部被cut在屏幕外。
        var panelW = Width - ShadowPad * 2;
        var availH = Math.Max(160, SystemParameters.PrimaryScreenHeight - top - 30);
        _root.Measure(new Size(panelW, availH));
        var h = Math.Max(48, Math.Min(_root.DesiredSize.Height, availH));
        MaxHeight = h + ShadowPad * 2;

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

/// <summary>一条通知（假数据模型）。</summary>
internal sealed class NotifItem
{
    public uint Id;
    public string Aumid = "";
    public string Title = "";
    public string Body = "";
    public string Time = "";
}

/// <summary>按应用分组的一组通知。</summary>
internal sealed class NotifGroup
{
    public string App = "";
    public string Glyph = "";
    public string Color = "#0A84FF";
    public bool Expanded = true;
    public List<NotifItem> Items = new();
}
