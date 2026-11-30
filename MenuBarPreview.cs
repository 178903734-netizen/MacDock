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

    internal static readonly Brush BarBg = Frozen(0x73, 0x16, 0x16, 0x1C);
    internal static readonly Brush PanelBg = MakePanelBg();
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
    BarMode _mode = BarMode.Plain;
    string _imeBadge = "中", _imeName = "输入法";
    IntPtr _imeHkl, _prevForeground;

    readonly List<ImeProfiles.ImeInfo> _imes = new();
    readonly List<(string Name, string Exe, IntPtr Hwnd)> _apps = new();
    readonly List<NotifGroup> _notifs = new();
    readonly HashSet<string> _hiddenApps = new(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, ImageSource?> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    StackPanel _appIconsPanel = null!;
    bool _notifAllowed;
    bool _tsfNullLogged;
    string _lastImeName = "";
    DateTime _nextTsfQuery;
    string _notifFingerprint = "";
    DispatcherTimer? _notifTimer;

    PopupPanel? _panel;
    PanelKind _panelKind;

    Border _bar = null!;
    StackPanel _stack = null!;
    StackPanel _right = null!;
    TextBlock _clock = null!;
    TextBlock _imeLabel = null!;
    Border _imeChip = null!;
    Shapes.Path _volIcon = null!;
    Shapes.Path _btIcon = null!;

    // ---------------- 图标几何（24×24，线性 1.5px，仿 SF Symbols） ----------------
    const string GBluetooth = "M7 7 L17 17 L12 21 L12 3 L17 7 L7 17";
    const string GSpeaker = "M4 9 L4 15 L7.5 15 L13 19 L13 5 L7.5 9 Z";
    const string GVolMid = GSpeaker + " M16 8.5 A 5 5 0 0 1 16 15.5";
    const string GVolHigh = GVolMid + " M18.5 6 A 8.5 8.5 0 0 1 18.5 18";
    const string GVolMute = GSpeaker + " M16.5 9 L21 15 M21 9 L16.5 15";
    const string GSun = "M8 12 A 4 4 0 1 0 16 12 A 4 4 0 1 0 8 12 Z M12 2 L12 4.5 M12 19.5 L12 22 M2 12 L4.5 12 M19.5 12 L22 12 M4.9 4.9 L6.7 6.7 M17.3 17.3 L19.1 19.1 M19.1 4.9 L17.3 6.7 M6.7 17.3 L4.9 19.1";
    const string GMoon = "M20 14.5 A 8 8 0 1 1 9.5 4 A 6.5 6.5 0 0 0 20 14.5 Z";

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

        // 真全屏应用时让开右上角（mac 也是全屏时收起菜单栏；退出全屏自动回来）
        var fsTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
        fsTimer.Tick += (_, _) =>
        {
            if (!IsLoaded) return;
            var fg = SystemState.ForegroundWindow();
            if (fg == IntPtr.Zero) return;
            var full = SystemState.IsFullscreen(fg);
            if (full && IsVisible) { ClosePanel(); Hide(); }
            else if (!full && !IsVisible) Show();
        };
        fsTimer.Start();

        // 每 2 秒读一次 TSF 当前输入法：第三方输入法（微信输入法/搜狗/QQ拼音）不在 HKL 列表里，
        // 只有这条路能拿到名字并显示在顶栏。读不到就保持 HKL 徽标（中/英）。
        var imeTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        imeTimer.Tick += (_, _) => RefreshImeLabel();
        imeTimer.Start();
        RefreshImeLabel();

        // 一次性诊断：三种线程环境各查一次，日志里看哪种能读到第三方输入法名
        Task.Run(() => ImeProfiles.Probe(msg => RunLog.AppendFly(msg)));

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
                _apps.Add((p.ProcessName, exe, h));
            }
            catch { /* 受保护进程读不到 MainModule，跳过 */ }
            return true;
        }, IntPtr.Zero);
    }

    // ================= 菜单栏 =================

    void BuildUi()
    {
        _right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

        // 后台应用：最多 3 个小图标，点击展开完整列表（右键图标有功能菜单）
        _appIconsPanel = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _right.Children.Add(Item(_appIconsPanel, () => Toggle(PanelKind.Apps), "后台应用"));
        RebuildAppIcons();

        // 输入法：只显示一个小徽标（中/英），完整列表在面板里
        var imeBox = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        _imeChip = new Border
        {
            CornerRadius = new CornerRadius(5),
            BorderBrush = Frozen(0x8C, 0xFF, 0xFF, 0xFF),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(3.5, 0.5, 3.5, 0.5),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = _imeBadge, FontSize = 10.5, Foreground = W90 },
        };
        _imeLabel = new TextBlock
        {
            Text = _imeName,
            FontSize = 11.5,
            Foreground = W65,
            MaxWidth = 84,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };        imeBox.Children.Add(_imeChip);
        imeBox.Children.Add(_imeLabel);
        _right.Children.Add(Item(imeBox, () => Toggle(PanelKind.Ime), "输入法"));

        // 蓝牙 / 声音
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
        var clockItem = Item(_clock, () => Toggle(PanelKind.Notification), "通知中心", padding: new Thickness(9, 0, 6, 0));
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
        _clock.Text = WeekName(t) + " " + t.ToString("HH:mm");
    }

    void UpdateVolumeIcon()
    {
        _volIcon.Data = Geometry.Parse(_volume <= 0 ? GVolMute : _volume < 34 ? GSpeaker : _volume < 67 ? GVolMid : GVolHigh);
    }

    /// <summary>
    /// 顶栏输入法显示，两条路分开走：
    ///   徽标（中/英）—— 每 250ms 读一次前台 HKL + conversion mode，跨进程、无 COM，切一下就变。
    ///   名字 —— TSF profile 是 per-thread 的，必须 AttachThreadInput 到前台线程，开销大所以限频。
    /// 以前两件事都塞在 250ms 的 COM+AttachThreadInput 里，既慢又拿不到中英状态（Imm 对 TSF 应用返回 0）。
    /// </summary>
    void RefreshImeLabel()
    {
        var st = ImeProfiles.ReadForeground();

        // 1) 中/英模式：拿到真实 conversion mode 就用它；拿不到退回 HKL 语言判断（至少不会冻结在旧值）
        var badge = st.ChineseMode.HasValue
            ? (st.ChineseMode.Value ? "中" : "英")
            : (st.IsChineseLang ? "中" : "英");
        if (((TextBlock)_imeChip.Child).Text != badge)
        {
            _imeBadge = badge;
            ((TextBlock)_imeChip.Child).Text = badge;
        }

        // 2) 名字：限频 1.2 秒，名字没变就不碰 UI
        var now = DateTime.UtcNow;
        if (now < _nextTsfQuery) return;
        _nextTsfQuery = now.AddMilliseconds(1200);

        var (hr, name, src) = ImeProfiles.ForegroundQuery();
        if (string.IsNullOrEmpty(name))
        {
            // 前台是 TSF-only 应用时偶尔读不到：保留上一次的名字，别把顶栏清空
            if (!_tsfNullLogged)
            {
                _tsfNullLogged = true;
                RunLog.AppendFly($"menubar: tsf ime null hr=0x{hr:X8} lang=0x{st.LangId:X4} layout={st.LayoutName ?? "-"}");
            }
            return;
        }
        if (name == _lastImeName) return;
        _lastImeName = name;
        _imeName = name;
        _imeLabel.Text = name;   // 长度交给 TextTrimming，手工截断会把「微信输入法」切成「微信输入」
        RunLog.AppendFly($"menubar: ime active={name} source={src} badge={badge}");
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

    /// <summary>读系统通知：有身份 + 已授权时用真实通知替换示例数据。</summary>
    async Task LoadNotificationsAsync()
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
        _notifFingerprint = fp;
        _notifs.Clear();
        _notifs.AddRange(groups);

        if (!changed) return;
        if (_panel != null && _panelKind == PanelKind.Notification) RefreshPanel();
        RunLog.AppendFly($"menubar: notifications platform={platform} groups={groups.Count} items={groups.Sum(g => g.Items.Count)}");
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
        if (kind == PanelKind.Notification) _ = LoadNotificationsAsync();
        ClosePanel();
        var width = kind switch
        {
            PanelKind.ControlCenter => 308.0,
            PanelKind.Notification => 320.0,
            PanelKind.Ime => 210.0,
            PanelKind.Bluetooth => 272.0,
            PanelKind.Sound => 286.0,
            _ => 300.0,
        };
        UIElement content = kind switch
        {
            PanelKind.ControlCenter => BuildControlCenter(),
            PanelKind.Notification => BuildNotificationCenter(),
            PanelKind.Ime => BuildImePanel(),
            PanelKind.Bluetooth => BuildBluetoothPanel(),
            PanelKind.Sound => BuildSoundPanel(),
            _ => BuildAppsPanel(),
        };

        var panel = new PopupPanel(width, content);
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

    /// <summary>通知多时面板不会超出屏幕：内部滚动，滚轮/滚动条都能用。</summary>
    static UIElement WrapScroll(UIElement content)
    {
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            MaxHeight = SystemParameters.PrimaryScreenHeight * 0.72,
            Padding = new Thickness(0, 0, 6, 0),
        };
        scroll.Content = content;
        return scroll;
    }

    void RefreshPanel()
    {
        if (_panel == null) return;
        _panel.SetContent(_panelKind switch
        {
            PanelKind.ControlCenter => BuildControlCenter(),
            PanelKind.Notification => BuildNotificationCenter(),
            PanelKind.Ime => BuildImePanel(),
            PanelKind.Bluetooth => BuildBluetoothPanel(),
            PanelKind.Sound => BuildSoundPanel(),
            _ => BuildAppsPanel(),
        });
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
        var btState = new TextBlock { Text = _btOn ? "已开启 · 2 个设备" : "已关闭", FontSize = 10.5, Foreground = W65, Margin = new Thickness(0, 2, 0, 0) };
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
            btState.Text = _btOn ? "已开启 · 2 个设备" : "已关闭";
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
            _dnd = !_dnd;            // TODO: 接系统勿扰（QUNS / Focus Assist）
            ((TextBlock)((StackPanel)dndCard.Child).Children[1]).Text = _dnd ? "勿扰已开启" : "未开启勿扰";
        };
        col.Children.Add(imeCard);
        col.Children.Add(dndCard);
        Grid.SetColumn(col, 2);
        row.Children.Add(col);
        root.Children.Add(row);

        // 亮度 / 声音（真实硬件）
        root.Children.Add(SliderRow(Glyph(GSun, 16, 1.5), _brightnessSupported ? _brightness : 0, v =>
        {
            _brightness = v;
            SystemState.TrySetBrightness(v);
        }, enabled: _brightnessSupported, hint: _brightnessSupported ? null : "此显示器不支持亮度调节（需 DDC/CI）"));

        root.Children.Add(SliderRow(Glyph(GVolHigh, 16, 1.5), _volume, v =>
        {
            _volume = v;
            SystemState.TrySetVolume(v);
            UpdateVolumeIcon();
        }));

        // 后台应用
        var appsCard = Card(new Thickness(11, 9, 11, 10));
        var head = new Grid();
        head.Children.Add(new TextBlock { Text = "后台应用", FontSize = 12, Foreground = W90, HorizontalAlignment = HorizontalAlignment.Left });
        head.Children.Add(new TextBlock { Text = _apps.Count + " 个在运行", FontSize = 10.5, Foreground = W65, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center });
        var iconRow = new WrapPanel { Margin = new Thickness(0, 8, 0, 0) };
        var visibleApps = _apps.Where(x => !_hiddenApps.Contains(x.Exe)).ToList();
        foreach (var a in visibleApps.Take(6)) iconRow.Children.Add(AppIconButton(a, 30, 7));
        if (visibleApps.Count > 6) iconRow.Children.Add(MoreChip(visibleApps.Count - 6, 30));
        var appsBody = new StackPanel();
        appsBody.Children.Add(head);
        appsBody.Children.Add(iconRow);
        appsCard.Child = appsBody;
        root.Children.Add(appsCard);

        return root;
    }

    // ================= 通知中心（假数据，按应用分组） =================

    UIElement BuildNotificationCenter()
    {
        var root = new StackPanel();
        root.Children.Add(BuildNcHeader());

        if (!_notifAllowed)
        {
            var hint = new Border
            {
                CornerRadius = new CornerRadius(10),
                Background = Frozen(0x1F, 0x0A, 0x84, 0xFF),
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
            var empty = new StackPanel { Margin = new Thickness(0, 30, 0, 32), HorizontalAlignment = HorizontalAlignment.Center };
            empty.Children.Add(Glyph(GMoon, 26, 1.4, W40));
            empty.Children.Add(new TextBlock
            {
                Text = "没有新通知", FontSize = 12, Foreground = W40,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 10, 0, 0),
            });
            root.Children.Add(empty);
            return root;
        }

        foreach (var g in _notifs.Where(x => x.Items.Count > 0)) root.Children.Add(BuildNotifGroup(g));

        var footer = new Grid { Margin = new Thickness(2, 4, 2, 2) };
        var clearAll = new Border
        {
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(11, 6, 11, 6),
            HorizontalAlignment = HorizontalAlignment.Right,
            Background = Frozen(0x14, 0xFF, 0xFF, 0xFF),
            Cursor = Cursors.Hand,
        };
        clearAll.Child = new TextBlock { Text = "清除全部", FontSize = 11.5, Foreground = W65 };
        clearAll.MouseEnter += (_, _) => clearAll.Background = HoverBg;
        clearAll.MouseLeave += (_, _) => clearAll.Background = Frozen(0x14, 0xFF, 0xFF, 0xFF);
        clearAll.MouseLeftButtonUp += (_, e) => { e.Handled = true; foreach (var g in _notifs) g.Items.Clear(); RefreshPanel(); };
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
        left.Children.Add(new TextBlock { Text = now.ToString("HH:mm"), FontSize = 28, Foreground = W90, FontWeight = FontWeights.SemiBold, LineHeight = 34 });

        var weather = new Border
        {
            Background = Frozen(0x14, 0xFF, 0xFF, 0xFF),
            BorderBrush = Frozen(0x1A, 0xFF, 0xFF, 0xFF),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(13),
            Padding = new Thickness(11, 8, 11, 8),
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        var wb = new StackPanel();
        wb.Children.Add(new TextBlock { Text = "24°", FontSize = 16, Foreground = W90, FontWeight = FontWeights.SemiBold });
        wb.Children.Add(new TextBlock { Text = "晴 · 空气优", FontSize = 10.5, Foreground = W65, Margin = new Thickness(0, 2, 0, 0) });
        weather.Child = wb;

        g.Children.Add(left);
        g.Children.Add(weather);
        return g;
    }

    UIElement BuildNotifGroup(NotifGroup g)
    {
        var wrap = new StackPanel { Margin = new Thickness(0, 0, 0, 11) };

        var head = new Grid { Margin = new Thickness(4, 0, 4, 6), Cursor = Cursors.Hand };
        var hl = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        hl.Children.Add(new Border
        {
            Width = 18, Height = 18, CornerRadius = new CornerRadius(5),
            Background = ColorBrush(g.Color),
            Margin = new Thickness(0, 0, 7, 0),
            Child = new TextBlock
            {
                Text = g.Glyph, FontSize = 9.5, Foreground = Brushes.White, FontWeight = FontWeights.Bold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        });
        hl.Children.Add(new TextBlock { Text = g.App, FontSize = 11.5, Foreground = W65, VerticalAlignment = VerticalAlignment.Center });
        hl.Children.Add(new TextBlock { Text = " · " + g.Items.Count + " 条", FontSize = 11, Foreground = W40, VerticalAlignment = VerticalAlignment.Center });
        head.Children.Add(hl);

        var clear = new TextBlock
        {
            Text = "清除", FontSize = 10.5, Foreground = W40,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand,
        };
        clear.MouseEnter += (_, _) => clear.Foreground = W90;
        clear.MouseLeave += (_, _) => clear.Foreground = W40;
        clear.MouseLeftButtonUp += (_, e) => { e.Handled = true; g.Items.Clear(); RefreshPanel(); };
        head.Children.Add(clear);

        head.MouseLeftButtonUp += (_, e) => { e.Handled = true; g.Expanded = !g.Expanded; RefreshPanel(); };
        wrap.Children.Add(head);

        foreach (var it in (g.Expanded ? g.Items : g.Items.Take(1).ToList())) wrap.Children.Add(BuildNotifCard(g, it));
        if (!g.Expanded && g.Items.Count > 1)
            wrap.Children.Add(new TextBlock { Text = "还有 " + (g.Items.Count - 1) + " 条", FontSize = 10.5, Foreground = W40, Margin = new Thickness(8, 1, 0, 0) });

        return wrap;
    }

    Border BuildNotifCard(NotifGroup g, NotifItem it)
    {
        var card = new Border
        {
            Background = CardBg,
            BorderBrush = CardStroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(11, 9, 11, 10),
            Margin = new Thickness(0, 0, 0, 6),
        };
        var body = new StackPanel();

        var top = new Grid();
        top.Children.Add(new TextBlock { Text = it.Time, FontSize = 10, Foreground = W40 });
        var close = new TextBlock
        {
            Text = "✕", FontSize = 10, Foreground = W40,
            HorizontalAlignment = HorizontalAlignment.Right, Cursor = Cursors.Hand,
        };
        close.MouseEnter += (_, _) => close.Foreground = W90;
        close.MouseLeave += (_, _) => close.Foreground = W40;
        close.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            if (it.Id != 0) NotificationService.Remove(it.Id);
            g.Items.Remove(it);
            RefreshPanel();
        };
        top.Children.Add(close);
        body.Children.Add(top);

        body.Children.Add(new TextBlock
        {
            Text = it.Title, FontSize = 12.5, Foreground = W90, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 3, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis,
        });
        body.Children.Add(new TextBlock
        {
            Text = it.Body, FontSize = 11, Foreground = W65,
            Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap, LineHeight = 16,
        });
        card.Child = body;

        card.Cursor = Cursors.Hand;
        card.MouseEnter += (_, _) => card.Background = Frozen(0x1C, 0xFF, 0xFF, 0xFF);
        card.MouseLeave += (_, _) => card.Background = CardBg;

        // 点卡片 = 打开通知来源应用（和 macOS 一致）。以前整张卡没有任何点击处理，
        // 加上每 3 秒重建面板，所以看起来"点了没反应"。
        card.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            var aumid = it.Aumid;
            ClosePanel();
            var ok = !string.IsNullOrWhiteSpace(aumid) && NotificationService.ActivateApp(aumid);
            RunLog.AppendFly($"menubar: notif activate {(ok ? "ok" : "failed")} aumid={aumid}");
        };
        return card;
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
            SystemState.ToggleImeMode();
            ClosePanel();
            RecheckImeSoon(200);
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
            SystemState.NextInputMethod();
            ClosePanel();
            RecheckImeSoon(300);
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
            g.Children.Add(new TextBlock { Text = ime.Name, FontSize = 12.5, Foreground = W90, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 24, 0) });
            g.Children.Add(new TextBlock { Text = active ? "●" : ime.Badge, FontSize = 10, Foreground = active ? Brushes.White : W65, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center });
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
        _imeLabel.Text = ime.Name;
        ((TextBlock)_imeChip.Child).Text = ime.Badge;
        _lastImeName = ime.Name;
        RunLog.AppendFly($"menubar: ime -> {ime.Name} ({(ok ? how : "failed " + how)})");

        RecheckImeSoon(220);   // 以系统回读为准，纠正乐观显示
    }

    /// <summary>切完等一下再回读真实状态（切输入法不是同步完成的）。</summary>
    void RecheckImeSoon(int ms)
    {
        _nextTsfQuery = DateTime.MinValue;
        var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (IsLoaded) RefreshImeLabel();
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
            ApplyBtUi();
            RunLog.AppendFly($"menubar: bluetooth set={target} ok={ok}");

            void ApplyBtUi()
            {
                state.Text = _btOn ? "已开启" : "已关闭";
                ((TextBlock)((Grid)toggle.Child).Children[0]).Text = _btOn ? "关闭蓝牙" : "打开蓝牙";
                pill.Background = _btOn ? Accent : Frozen(0x33, 0xFF, 0xFF, 0xFF);
                ((Shapes.Ellipse)pill.Child).HorizontalAlignment = _btOn ? HorizontalAlignment.Right : HorizontalAlignment.Left;
                _btIcon.Opacity = _btOn ? 1 : 0.45;
            }
        };
        root.Children.Add(toggle);

        root.Children.Add(DeviceRow("设备", null, "", false));
        root.Children.Add(DeviceRow("Mac 键盘", GBluetooth, "已连接 · 电量 86%", true));
        root.Children.Add(DeviceRow("AirPods Pro", GBluetooth, "已连接 · 电量 64%", true));
        root.Children.Add(DeviceRow("鼠标", GBluetooth, "未连接", false));

        var settings = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 8, 10, 8), Margin = new Thickness(0, 4, 0, 0) };
        settings.Child = new TextBlock { Text = "蓝牙设置…", FontSize = 12.5, Foreground = W90 };
        settings.MouseEnter += (_, _) => settings.Background = HoverBg;
        settings.MouseLeave += (_, _) => settings.Background = Brushes.Transparent;
        settings.MouseLeftButtonUp += (_, e) => { e.Handled = true; Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true }); ClosePanel(); };
        root.Children.Add(settings);
        return root;
    }

    Border DeviceRow(string name, string? iconData, string sub, bool connected)
    {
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
        text.Children.Add(new TextBlock { Text = name, FontSize = 12, Foreground = W90 });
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
        root.Children.Add(SliderRow(Glyph(GVolHigh, 16, 1.5), _volume, v =>
        {
            _volume = v;
            UpdateVolumeIcon();
        }));
        root.Children.Add(new TextBlock { Text = "输出设备", FontSize = 11, Foreground = W65, Margin = new Thickness(2, 4, 2, 6) });
        root.Children.Add(DeviceRow("扬声器（Realtek）", null, "默认输出", true));
        root.Children.Add(DeviceRow("AirPods Pro", GBluetooth, "蓝牙", true));
        return root;
    }

    UIElement BuildAppsPanel()
    {
        var root = new StackPanel();
        var head = new Grid { Margin = new Thickness(2, 2, 2, 8) };
        head.Children.Add(new TextBlock { Text = "后台应用", FontSize = 13, Foreground = W90, FontWeight = FontWeights.SemiBold });
        head.Children.Add(new TextBlock { Text = _apps.Count + " 个", FontSize = 11, Foreground = W65, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center });
        root.Children.Add(head);

        foreach (var a in _apps.Where(x => !_hiddenApps.Contains(x.Exe)).Take(8))
        {
            var row = new Border { CornerRadius = new CornerRadius(8), Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 0, 0, 2), Cursor = Cursors.Hand };
            var g = new Grid();
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(9) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var ico = AppIcon(a.Exe, a.Name, 26, 0);
            Grid.SetColumn(ico, 0);
            g.Children.Add(ico);
            var name = new TextBlock { Text = a.Name, FontSize = 12, Foreground = W90, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
            Grid.SetColumn(name, 2);
            g.Children.Add(name);
            row.Child = g;
            row.MouseEnter += (_, _) => row.Background = HoverBg;
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
            row.MouseLeftButtonUp += (_, e) => { e.Handled = true; ActivateApp(a.Hwnd); };
            row.ContextMenu = BuildAppMenu(a);
            root.Children.Add(row);
        }
        return root;
    }

    // ================= 小工具 =================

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
        if (!string.IsNullOrEmpty(tip)) b.ToolTip = tip;
        b.MouseEnter += (_, _) => b.Background = HoverBg;
        b.MouseLeave += (_, _) => b.Background = Brushes.Transparent;
        if (onClick != null)
            b.MouseLeftButtonUp += (_, e) => { e.Handled = true; onClick(); };
        return b;
    }

    static TextBlock Text(string s, double size, Brush fg) => new() { Text = s, FontSize = size, Foreground = fg, VerticalAlignment = VerticalAlignment.Center };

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

    /// <summary>后台应用右键菜单：激活 / 隐藏窗口 / 关闭窗口 / 从菜单栏隐藏。</summary>
    ContextMenu BuildAppMenu((string Name, string Exe, IntPtr Hwnd) app)
    {
        var menu = new ContextMenu();
        var miActivate = new MenuItem { Header = "显示 / 激活" };
        miActivate.Click += (_, _) => ActivateApp(app.Hwnd);
        var miHide = new MenuItem { Header = "隐藏窗口" };
        miHide.Click += (_, _) => { Native.ShowWindow(app.Hwnd, 0 /* SW_HIDE */); ClosePanel(); };
        var miClose = new MenuItem { Header = "关闭窗口" };
        miClose.Click += (_, _) => { PostMessage(app.Hwnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero); ClosePanel(); };
        var miRemove = new MenuItem { Header = "从菜单栏隐藏" };
        miRemove.Click += (_, _) => { _hiddenApps.Add(app.Exe); RebuildAppIcons(); RefreshPanel(); };
        menu.Items.Add(miActivate);
        menu.Items.Add(new Separator());
        menu.Items.Add(miHide);
        menu.Items.Add(miClose);
        menu.Items.Add(new Separator());
        menu.Items.Add(miRemove);
        return menu;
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
        _appIconsPanel.Children.Clear();
        foreach (var a in _apps.Where(x => !_hiddenApps.Contains(x.Exe)).Take(3))
        {
            var src = CachedIcon(a.Exe);
            if (src == null) continue;
            _appIconsPanel.Children.Add(new Image
            {
                Source = src, Width = 13, Height = 13,
                Margin = new Thickness(1, 0, 1, 0),
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        if (_appIconsPanel.Children.Count == 0) _appIconsPanel.Children.Add(Text("应用", 12, W90));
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
    Apps,
}

/// <summary>菜单栏形态：无背景（只留右上角图标）/ 右上角胶囊 / 通栏菜单栏。</summary>
internal enum BarMode
{
    Plain,
    Capsule,
    FullBar,
}

/// <summary>菜单栏下面的浮层：16 圆角、1px 描边、大阴影，150ms 0.96→1 淡入；点外面/Esc 关闭。</summary>
internal sealed class PopupPanel : Window
{
    readonly Border _root;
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
        Width = width;
        WindowStartupLocation = WindowStartupLocation.Manual;
        FontFamily = MenuBarWindow.UiFont;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;

        _root = new Border
        {
            CornerRadius = new CornerRadius(16),
            Background = MenuBarWindow.PanelBg,
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(11),
            Child = content,
            Effect = new DropShadowEffect { BlurRadius = 36, ShadowDepth = 10, Direction = 270, Opacity = 0.45, Color = Colors.Black },
            RenderTransform = new ScaleTransform(0.96, 0.96),
            RenderTransformOrigin = new Point(1, 0),
            Opacity = 0,
        };
        Content = _root;

        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };
        Deactivated += (_, _) =>
        {
            if (!_armed || !IsVisible) return;
            try { Close(); } catch { /* 关闭过程中再次失焦：忽略 */ }
        };
    }

    public void SetContent(UIElement content) => _root.Child = content;

    public void ShowAt(double left, double top)
    {
        Left = left;
        Top = top;
        Show();
        Activate();

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(150);
        _root.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
        var st = (ScaleTransform)_root.RenderTransform;
        st.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(0.96, 1, dur) { EasingFunction = ease });
        st.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation(0.96, 1, dur) { EasingFunction = ease });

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
