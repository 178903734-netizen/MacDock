using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace MacDockPrototype;

/// <summary>预览里的一张卡片 = 应用的一个窗口。</summary>
internal sealed class PreviewItem
{
    public required IntPtr Hwnd { get; init; }
    public required string Title { get; init; }
    public required bool Minimized { get; init; }
}

/// <summary>
/// 系统明暗外观（设置 → 个性化 → 颜色 → 选择模式）。
/// 只读 AppsUseLightTheme 这一个值：它决定"应用"用浅色还是深色，正是预览面板该跟的东西。
/// 读失败（企业策略/键被删）按深色处理——Dock 本体也是深色，退化成深色最不突兀。
/// </summary>
internal static class SystemAppearance
{
    public static bool IsLight { get; private set; } = Read();

    private static bool Read()
    {
        // 调试/对比用：MACDOCK_PREVIEW_THEME=light|dark 强制某一套配色，不想跟着系统走时用它出图
        var forced = Environment.GetEnvironmentVariable("MACDOCK_PREVIEW_THEME");
        if (string.Equals(forced, "light", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(forced, "dark", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int v && v != 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>重读注册表；返回是否真的变了（没变就不用重建 UI）。</summary>
    public static bool Refresh()
    {
        var was = IsLight;
        IsLight = Read();
        return was != IsLight;
    }
}

/// <summary>
/// 预览面板的一套配色。浅色照 macOS 浅色外观（浅色磨砂 + 深字），深色照深色外观（黑磨砂 + 白字）。
/// 两种主题的结构完全一致，只换颜色，这样布局代码不用分叉。
/// </summary>
internal sealed record Palette(
    Color PanelTint,          // 磨砂底上一层色调（有模糊背景图时用）
    Color PanelTintSolid,     // 抓不到背景时的实色回退
    Color PanelBorder,        // 面板外圈 1px 高光边
    Color CardFace,           // 卡片内层浅底（把缩略图从面板里"托"起来）
    Color CardFaceHover,
    Color CardBorder,         // 卡片 1px 描边：卡片和面板同属浅色，没有描边就糊成一片
    Color ThumbBg,            // 缩略图还没到位时的底色
    Color ThumbRing,
    Color ThumbRingHover,
    Color Title,
    Color TitleHover,
    Color CloseIdleBg,
    Color CloseHotBg,
    double ShadowOpacity,
    double ShadowBlur,
    double CardShadowOpacity)
{
    public static readonly Palette Light = new(
        PanelTint: Color.FromArgb(0x7A, 0xF4, 0xF3, 0xF6),
        PanelTintSolid: Color.FromArgb(0xF4, 0xF5, 0xF4, 0xF7),
        PanelBorder: Color.FromArgb(0xC8, 0xFF, 0xFF, 0xFF),
        CardFace: Color.FromArgb(0xE8, 0xFF, 0xFF, 0xFF),
        CardFaceHover: Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF),
        CardBorder: Color.FromArgb(0xAA, 0xFF, 0xFF, 0xFF),
        ThumbBg: Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF),
        ThumbRing: Color.FromArgb(0x30, 0x00, 0x00, 0x00),
        ThumbRingHover: Color.FromArgb(0x66, 0x00, 0x00, 0x00),
        Title: Color.FromArgb(0xE4, 0x1B, 0x1B, 0x21),
        TitleHover: Color.FromArgb(0xFF, 0x08, 0x08, 0x0C),
        CloseIdleBg: Color.FromArgb(0x2E, 0x00, 0x00, 0x00),
        CloseHotBg: Color.FromRgb(0xFF, 0x5F, 0x57),
        ShadowOpacity: 0.22,
        ShadowBlur: 30,
        CardShadowOpacity: 0.10);

    public static readonly Palette Dark = new(
        PanelTint: Color.FromArgb(0x88, 0x1D, 0x1D, 0x22),
        PanelTintSolid: Color.FromArgb(0xEE, 0x20, 0x20, 0x25),
        PanelBorder: Color.FromArgb(0x4A, 0xFF, 0xFF, 0xFF),
        CardFace: Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF),
        CardFaceHover: Color.FromArgb(0x44, 0xFF, 0xFF, 0xFF),
        CardBorder: Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF),
        ThumbBg: Color.FromArgb(0xFF, 0x26, 0x26, 0x2B),
        ThumbRing: Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF),
        ThumbRingHover: Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF),
        Title: Color.FromArgb(0xD6, 0xFF, 0xFF, 0xFF),
        TitleHover: Color.FromArgb(0xFF, 0xFF, 0xFF, 0xFF),
        CloseIdleBg: Color.FromArgb(0x59, 0x00, 0x00, 0x00),
        CloseHotBg: Color.FromRgb(0xFF, 0x5F, 0x57),
        ShadowOpacity: 0.45,
        ShadowBlur: 32,
        CardShadowOpacity: 0.32);

    public static Palette For(bool light) => light ? Light : Dark;
}

/// <summary>
/// 多窗口预览：鼠标悬停在 Dock 图标上时，在图标上方弹出"缩略图 + 标题"卡片条（macOS 的窗口预览）。
/// 独立顶层窗口而不是 Dock 主窗口的一部分，理由和 TipWindow 一样：
/// Dock 主窗口每帧都在改图标位置，多塞几百像素高的内容会让每帧重绘的像素量翻倍。
/// 这个窗口是 WS_EX_NOACTIVATE（点卡片不抢焦点），点哪张卡由 Chosen 回调交给 Dock 去激活那个窗口。
///
/// 视觉照 macOS 的窗口预览重做：
///  · 面板是真磨砂玻璃——弹出时抓面板背后那块屏幕、缩到 1/6 再做三次 box blur 当底图，
///    上面盖一层随系统明暗走的色调（浅色系统浅色磨砂、深色系统黑磨砂）。WPF 分层窗口拿不到
///    DWM 的系统模糊，这是唯一能做到"透过面板看到壁纸"的路子（启动台也走这条）。
///  · 卡片是"标题在上、缩略图在下"：标题居中半粗，缩略图带圆角落在卡片内层浅底上，
///    像一张实物照片摆在卡面上，而不是上次那种"白图直接贴在黑面板上"。
///  · 「已最小化」从压住内容的大灰标签，改成缩略图左下角一个 18px 圆点徽标（一条横杠 + 悬停提示），
///    不再遮挡窗口画面。
///  · 关闭按钮藏在卡片右上角，平时几乎看不见，鼠标进卡片才淡入；移到 ✕ 上变 macOS 的红。
///  · 悬停：卡片整体微微上浮、内层底提亮、缩略图描边加亮、标题加深——四件事一起动，才有"浮起来"的手感。
/// </summary>
internal sealed class WindowPreviewWindow : Window
{
    private const double CardWidth = 200;
    private const double ThumbHeight = 114;
    private const double CardGap = 14;
    private const double PanelPad = 12;
    private const double ShadowRoom = 30;     // 窗口四周留给投影的透明边（不然投影被窗口边缘切掉）
    private const int MaxPerRow = 4;          // 一行最多几张卡片，再多就换行（窗口向上长）
    private const int MaxCards = 8;           // 一个应用最多显示几个窗口
    private const double ParkPos = -32000;
    private const double ThumbRadius = 10;
    private const double CardRadius = 16;
    private const double PanelRadius = 22;
    private const double CloseSize = 18;
    private const double CloseInset = 3;      // ✕ 距卡片右上角的内缩（DIP）：贴角，但不压住圆角也不压标题

    // ---- 配色：每次 applyTheme 按系统明暗重建 ----
    private Palette _pal = Palette.For(SystemAppearance.IsLight);
    private Brush _panelBorder = Brushes.Transparent;
    private Brush _cardFace = Brushes.Transparent;
    private Brush _cardFaceHover = Brushes.Transparent;
    private Brush _cardBorder = Brushes.Transparent;
    private Brush _thumbBg = Brushes.Transparent;
    private Brush _thumbRing = Brushes.Transparent;
    private Brush _thumbRingHover = Brushes.Transparent;
    private Brush _titleFg = Brushes.Transparent;
    private Brush _titleHoverFg = Brushes.Transparent;
    private Brush _closeIdleBg = Brushes.Transparent;
    private Brush _closeHotBg = Brushes.Transparent;

    private readonly WrapPanel _row;
    private readonly Border _panel;
    private readonly Border _tint;                 // 磨砂底图上的色调覆盖层
    private readonly Border _gloss;                // 顶部一道玻璃高光（毛玻璃的关键：亮边让面板像一块玻璃，而不是一块半透明灰板）
    private readonly ScaleTransform _panelScale = new(1, 1);
    private readonly TranslateTransform _panelSlide = new(0, 0);
    private readonly List<PreviewItem> _items = new();
    private readonly List<Border> _cards = new();
    private readonly Dictionary<IntPtr, Image> _thumbs = new();
    private readonly Dictionary<IntPtr, Image> _placeholders = new();
    private readonly Dictionary<IntPtr, Canvas> _closes = new();      // 每张卡右上角的 ✕（自检要量它的矩形）
    private readonly Dictionary<IntPtr, Border> _thumbBoxes = new();  // 缩略图框（自检要量 ✕ 在不在它右上角）
    private readonly HashSet<IntPtr> _thumbReady = new();
    private ImageSource? _backdrop;               // 面板背后的模糊屏（磨砂玻璃）
    private ImageSource? _lastIcon;               // 主题变了要重建卡片，得留一份图标
    private HwndSource? _src;
    private bool _parked = true;
    private bool _panelShown;                 // 面板已经播过入场动画（刷新时不重播）
    private bool _hiding;
    private double _anchorCenterX, _anchorBottom;
    private Rect _monitor;

    /// <summary>用户点了某张卡片（Hwnd 就是那个窗口）。</summary>
    public event Action<PreviewItem>? Chosen;

    /// <summary>用户点了卡片上的 ✕：真的关掉那个窗口（走 WM_CLOSE，和点窗口自己的关闭按钮一致）。</summary>
    public event Action<PreviewItem>? CloseRequested;

    public IReadOnlyList<PreviewItem> Items => _items;
    public bool IsOpen { get; private set; }
    public IntPtr Hwnd { get; private set; }

    public WindowPreviewWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        SizeToContent = SizeToContent.Manual;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        FontFamily = new FontFamily("Microsoft YaHei UI, Segoe UI");
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);

        _row = new WrapPanel { Orientation = Orientation.Horizontal };

        // 色调层：无子元素 → DesiredSize 为 0，不参与撑大面板；圆角自己画，盖住磨砂底图的边缘
        _tint = new Border { CornerRadius = new CornerRadius(PanelRadius - 1), IsHitTestVisible = false };

        // 高光层：从顶边往下 46 DIP，由白渐到全透明，盖在最上面。
        // 真实玻璃在顶部有一条被光打亮的边，少了它面板就只是一块半透明灰板；
        // alpha 很低（浅色 0x46 / 深色 0x2A），不会压住卡片内容。
        _gloss = new Border
        {
            Height = 46,
            VerticalAlignment = VerticalAlignment.Top,
            CornerRadius = new CornerRadius(PanelRadius, PanelRadius, 0, 0),
            IsHitTestVisible = false,
        };

        // 内容层：Margin 而不是面板的 Padding —— 磨砂底图要铺满整个面板，不能被 padding 缩进去
        var inner = new Border
        {
            Margin = new Thickness(PanelPad),
            Child = _row,
        };

        _panel = new Border
        {
            CornerRadius = new CornerRadius(PanelRadius),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(ShadowRoom),
            Child = new Grid { Children = { _tint, inner, _gloss } },
            // 入场/退场动画挂在面板自己的变换上（缩放 + 上移），不动窗口位置
            RenderTransform = new TransformGroup { Children = { _panelScale, _panelSlide } },
            RenderTransformOrigin = new Point(0.5, 1.0),
        };
        Content = _panel;
        ApplyTheme();

        SourceInitialized += (_, _) =>
        {
            Hwnd = new WindowInteropHelper(this).Handle;
            var ex = Native.GetWindowLongPtr(Hwnd, Native.GWL_EXSTYLE).ToInt64();
            // NOACTIVATE：点卡片不激活预览窗口，目标窗口才能直接拿到前台（否则要再抢一次）
            Native.SetWindowLongPtr(Hwnd, Native.GWL_EXSTYLE,
                new IntPtr(ex | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW));

            // 系统切换明暗/主题色时刷新配色（预览开着也立刻换，不留一套过期颜色）
            _src = HwndSource.FromHwnd(Hwnd);
            _src?.AddHook(WndProc);
        };
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        // WM_SETTINGCHANGE / WM_THEMECHANGED / WM_DWMCOLORIZATIONCOLORCHANGED
        if (msg is 0x001A or 0x031A or 0x0320)
        {
            Dispatcher.BeginInvoke(new Action(OnSystemThemeMayChanged));
        }
        return IntPtr.Zero;
    }

    private void OnSystemThemeMayChanged()
    {
        if (!SystemAppearance.Refresh()) return;
        ApplyTheme();
        if (!IsOpen) return;
        // 卡片颜色是建卡时定的：换主题要重建一遍，位置不动，避免闪一下。
        // 重建会清空 _thumbs，所以先把已经抓到的缩略图存下来、重建后原样贴回（不播淡入，别在主题切换时闪两下）
        var shots = new Dictionary<IntPtr, ImageSource>();
        foreach (var kv in _thumbs)
            if (kv.Value.Source != null) shots[kv.Key] = kv.Value.Source;
        Build(_items.ToList(), _lastIcon);
        foreach (var kv in shots)
        {
            if (!_thumbs.TryGetValue(kv.Key, out var img)) continue;
            img.Source = kv.Value;
            img.Visibility = Visibility.Visible;
            if (_placeholders.TryGetValue(kv.Key, out var ph)) ph.Visibility = Visibility.Collapsed;
            _thumbReady.Add(kv.Key);
        }
        Place();
        InvalidateVisual();
    }

    /// <summary>玻璃高光：顶边最亮，往下淡到全透明。</summary>
    private static Brush GlassGloss(bool light)
    {
        var top = Color.FromArgb((byte)(light ? 0x5C : 0x3C), 0xFF, 0xFF, 0xFF);
        var bottom = Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF);
        var b = new LinearGradientBrush(top, bottom, 90);
        b.Freeze();
        return b;
    }

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    /// <summary>按当前系统明暗重算所有画刷（面板底、卡片底、字色、投影）。</summary>
    private void ApplyTheme()
    {
        _pal = Palette.For(SystemAppearance.IsLight);
        _panelBorder = Frozen(_pal.PanelBorder);
        _cardFace = Frozen(_pal.CardFace);
        _cardFaceHover = Frozen(_pal.CardFaceHover);
        _cardBorder = Frozen(_pal.CardBorder);
        _thumbBg = Frozen(_pal.ThumbBg);
        _thumbRing = Frozen(_pal.ThumbRing);
        _thumbRingHover = Frozen(_pal.ThumbRingHover);
        _titleFg = Frozen(_pal.Title);
        _titleHoverFg = Frozen(_pal.TitleHover);
        _closeIdleBg = Frozen(_pal.CloseIdleBg);
        _closeHotBg = Frozen(_pal.CloseHotBg);

        _tint.Background = Frozen(_backdrop != null ? _pal.PanelTint : _pal.PanelTintSolid);
        _gloss.Background = GlassGloss(SystemAppearance.IsLight);
        _panel.BorderBrush = _panelBorder;
        // 浅色面板在深色壁纸上要一点柔和投影才"浮"起来；深色面板靠投影把边缘从暗壁纸里分出来
        _panel.Effect = new DropShadowEffect
        {
            BlurRadius = _pal.ShadowBlur,
            ShadowDepth = 10,
            Direction = 270,
            Opacity = _pal.ShadowOpacity,
            Color = Colors.Black,
        };
    }

    /// <summary>启动时预热（在屏幕外 Show 一次）：把建分层窗口/建渲染面的开销提前付掉。</summary>
    public void Warmup()
    {
        try
        {
            Left = ParkPos;
            Top = ParkPos;
            Width = 200;
            Height = 200;
            Show();
            _parked = true;
        }
        catch
        {
            // 预热失败不影响功能，退化成第一次悬停时才 Show
        }
    }

    /// <summary>
    /// 显示预览。anchorCenterX / anchorBottom 是 Dock 图标的中心 X 和上沿（DIP），预览贴在它上方。
    /// monitor 是图标所在显示器的整块矩形（DIP），用来把窗口夹回屏幕内。
    /// </summary>
    public void ShowPreview(IReadOnlyList<PreviewItem> items, ImageSource? appIcon,
        double anchorCenterX, double anchorBottom, Rect monitor)
    {
        _lastIcon = appIcon;
        Build(items, appIcon);
        _anchorCenterX = anchorCenterX;
        _anchorBottom = anchorBottom;
        _monitor = monitor;

        var firstShow = !_panelShown;
        // 面板还在屏幕外时抓磨砂底图：这时候屏幕上那块地方是干净的桌面，不会把上一版面板自己糊进去
        var canCapture = _parked || _backdrop == null;
        Place(captureBackdrop: canCapture);

        _hiding = false;
        if (!IsVisible) Show();
        _parked = false;
        IsOpen = true;

        // 入场：整块面板淡入 + 从下方 10px 浮上来 + 轻微放大到位（macOS 那种"顶出来"的感觉）。
        // 只在第一次弹出时播；预览开着时窗口列表变了重建卡片，不重播（否则会闪）。
        if (firstShow)
        {
            _panelShown = true;
            _panel.BeginAnimation(OpacityProperty, null);
            _panelScale.BeginAnimation(ScaleTransform.ScaleXProperty, null);
            _panelScale.BeginAnimation(ScaleTransform.ScaleYProperty, null);
            _panelSlide.BeginAnimation(TranslateTransform.YProperty, null);
            _panel.Opacity = 0;
            _panelScale.ScaleX = _panelScale.ScaleY = 0.94;
            _panelSlide.Y = 10;
            AnimateOpacity(_panel, 1, 170, EasingMode.EaseOut);
            AnimateScale(_panelScale, 1, 210, EasingMode.EaseOut);
            AnimateSlide(_panelSlide, 0, 210, EasingMode.EaseOut);
        }
        else
        {
            _panel.BeginAnimation(OpacityProperty, null);
            _panel.Opacity = 1;
            _panelScale.ScaleX = _panelScale.ScaleY = 1;
            _panelSlide.Y = 0;
        }
        InvalidateVisual();
    }

    /// <summary>
    /// 抓面板背后那块屏幕，缩到 1/6 再糊三次当磨砂底图。
    /// 必须在窗口挪到目标位置之前调用：那时窗口还在屏幕外，抓到的才是纯桌面。
    /// 面板只有两三百 DIP 宽，实测几毫秒，同步做不会拖慢弹出。
    /// </summary>
    private void CaptureBackdrop(double left, double top, double panelW, double panelH)
    {
        try
        {
            var dpi = GlassCapture.DpiScale(this);
            var x = (int)Math.Round(left * dpi);
            var y = (int)Math.Round(top * dpi);
            var w = Math.Max(48, (int)Math.Round(panelW * dpi));
            var h = Math.Max(48, (int)Math.Round(panelH * dpi));
            _backdrop = GlassCapture.CaptureBlurred(x, y, w, h, 8);
        }
        catch
        {
            _backdrop = null;
        }

        // 磨砂图直接当面板背景：Border 的背景会按 CornerRadius 裁角，不会漏出直角
        _panel.Background = _backdrop != null
            ? new ImageBrush(_backdrop) { Stretch = Stretch.Fill, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top }
            : Brushes.Transparent;
        _tint.Background = Frozen(_backdrop != null ? _pal.PanelTint : _pal.PanelTintSolid);
    }

    /// <summary>量尺寸 + 摆位置（打开和卡片被移除后都要重算）。</summary>
    private void Place(bool captureBackdrop = false)
    {
        // 量出真实尺寸：WrapPanel 宽度已按"一行几张"钉死，高度随行数增长（窗口向上长）。
        // 注意：DesiredSize 是含 Margin 的（Measure 会把外边距算进去），而 _panel 的 Margin 正好是
        // 四周留给投影的 ShadowRoom —— 所以窗口尺寸直接用 size，绝不能再加一遍 ShadowRoom*2，
        // 否则面板四周会各多出 30 DIP 的透明/空白带（旧代码就是这里，表现为"面板底下留一大块空"）。
        _panel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = _panel.DesiredSize;
        var w = Math.Ceiling(Math.Max(120, size.Width));
        var h = Math.Ceiling(Math.Max(80, size.Height));
        Width = w;
        Height = h;

        // 下面所有夹取都按"看得见的面板"算（窗口去掉四周投影留边）
        var panelW = w - ShadowRoom * 2;
        var panelH = h - ShadowRoom * 2;
        var left = Math.Round(_anchorCenterX - panelW / 2) - ShadowRoom;
        var top = Math.Round(_anchorBottom - panelH) - ShadowRoom;   // 面板底边正好落在 anchorBottom 上

        const double edge = 6;
        if (left + ShadowRoom < _monitor.Left + edge) left = _monitor.Left + edge - ShadowRoom;
        if (left + ShadowRoom + panelW > _monitor.Right - edge) left = _monitor.Right - edge - panelW - ShadowRoom;
        if (top + ShadowRoom < _monitor.Top + edge) top = _monitor.Top + edge - ShadowRoom;
        if (top + ShadowRoom + panelH > _monitor.Bottom - edge) top = _monitor.Bottom - edge - panelH - ShadowRoom;

        // 抓屏要在改 Left/Top 之前：此刻窗口还在屏幕外（或上次的位置），抓到的背景才干净
        if (captureBackdrop) CaptureBackdrop(left + ShadowRoom, top + ShadowRoom, panelW, panelH);

        RunLog.AppendFly($"preview: layout win={w:0.#}x{h:0.#} panel={panelW:0.#}x{panelH:0.#} " +
                         $"desired={size.Width:0.#}x{size.Height:0.#} cards={_cards.Count} " +
                         $"rowDesired={_row.DesiredSize.Width:0.#}x{_row.DesiredSize.Height:0.#} " +
                         $"dpi={GlassCapture.DpiScale(this):0.##}");

        Left = left;
        Top = top;
    }

    public void HidePreview()
    {
        IsOpen = false;
        _panelShown = false;
        if (_parked || !IsVisible || _hiding) return;
        _hiding = true;

        // 退场：快速淡出 + 往下沉一点，播完再停到屏幕外。
        // 停在屏幕外而不是 Hide()：4K 下分层窗口重建渲染面很贵，下次悬停要能秒开。
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(110))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
        };
        fade.Completed += (_, _) =>
        {
            if (!_hiding) return;     // 期间又被 ShowPreview 抢回来了
            _hiding = false;
            _parked = true;
            Left = ParkPos;
            Top = ParkPos;
            _panel.BeginAnimation(OpacityProperty, null);
            _panel.Opacity = 1;
            _panelScale.ScaleX = _panelScale.ScaleY = 1;
            _panelSlide.Y = 0;
        };
        _panel.BeginAnimation(OpacityProperty, fade);
        AnimateScale(_panelScale, 0.96, 110, EasingMode.EaseIn);
        AnimateSlide(_panelSlide, 6, 110, EasingMode.EaseIn);
    }

    /// <summary>缩略图到位后替换占位图（抓图是异步的，先出标题再补图）。按 hwnd 找卡，不靠下标。</summary>
    public void SetThumb(IntPtr hwnd, ImageSource? shot)
    {
        if (shot == null || !_thumbs.TryGetValue(hwnd, out var img)) return;
        img.Source = shot;
        img.Visibility = Visibility.Visible;      // 没图之前是 Collapsed（只显示应用图标占位）
        if (_placeholders.TryGetValue(hwnd, out var ph)) ph.Visibility = Visibility.Collapsed;
        _thumbReady.Add(hwnd);
        // 图是后补的：淡入 140ms，别让缩略图"啪"一下蹦出来
        img.Opacity = 0;
        AnimateOpacity(img, 1, 140, EasingMode.EaseOut);
    }

    /// <summary>所有卡片的缩略图是否都到位（自检用来等图，避免截到"只有标题"的中间态）。</summary>
    public bool ThumbsReady => _thumbs.Count == 0 || _thumbReady.Count >= _thumbs.Count;

    /// <summary>
    /// 把某个窗口的卡片动画着移出去：先缩小淡出，再把占位宽度收成 0，面板跟着变窄。
    /// 用户点 ✕、或者窗口在别处被关掉了，都走这一条（不是整块预览"啪"一下消失）。
    /// 返回 false 表示没有这张卡。
    /// </summary>
    public bool RemoveCard(IntPtr hwnd)
    {
        var idx = _items.FindIndex(i => i.Hwnd == hwnd);
        if (idx < 0 || idx >= _cards.Count) return false;

        var card = _cards[idx];
        // 立刻从逻辑列表里摘掉：后续 SetThumb / 命中判定都按新列表走，不等动画播完
        _items.RemoveAt(idx);
        _cards.RemoveAt(idx);
        _thumbs.Remove(hwnd);
        _placeholders.Remove(hwnd);
        _closes.Remove(hwnd);
        _thumbBoxes.Remove(hwnd);
        _thumbReady.Remove(hwnd);
        if (_items.Count == 0) return true;      // 最后一张：让调用方直接收起整块预览

        card.IsHitTestVisible = false;
        if (card.RenderTransform is not ScaleTransform shrink)
        {
            shrink = new ScaleTransform(1, 1);
            card.RenderTransform = shrink;
            card.RenderTransformOrigin = new Point(0.5, 0.5);
        }

        var outMs = 170;
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(outMs))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn },
        };
        fade.Completed += (_, _) =>
        {
            // 宽度收成 0：WrapPanel 会把后面的卡片往左推，面板宽度同步收窄
            var collapse = new DoubleAnimation(0, TimeSpan.FromMilliseconds(190))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
            };
            collapse.Completed += (_, _) =>
            {
                _row.Children.Remove(card);
                var perRow = Math.Min(MaxPerRow, Math.Max(1, _items.Count));
                // 宽度多给 2 DIP：175% 缩放时卡片宽 200 DIP 折成 350px、外边距折成 9px，
                // 按 DIP 算正好等宽，实际像素上每张都多占一点，最后一张会被挤到下一行（2 张卡也竖排）
                _row.Width = perRow * (CardWidth + CardGap) + 2;
                if (IsOpen) Place();      // 面板变窄了：窗口跟着重摆，别让卡片跑出屏幕
            };
            card.BeginAnimation(WidthProperty, collapse);
            card.BeginAnimation(MarginProperty, new ThicknessAnimation(
                new Thickness(CardGap / 2), new Thickness(0), TimeSpan.FromMilliseconds(190))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
            });
        };
        card.BeginAnimation(OpacityProperty, fade);
        AnimateScale(shrink, 0.78, outMs, EasingMode.EaseIn);
        return true;
    }

    /// <summary>光标（物理像素）是否落在预览窗口上——移到预览上不能算"离开 Dock"。</summary>
    public bool ContainsScreenPx(Point pt)
    {
        if (!IsOpen || Hwnd == IntPtr.Zero) return false;
        if (!Native.GetWindowRect(Hwnd, out var r)) return false;
        return pt.X >= r.Left && pt.X <= r.Right && pt.Y >= r.Top && pt.Y <= r.Bottom;
    }

    /// <summary>自检用：第 index 张卡片在屏幕上的矩形（物理像素）。</summary>
    public Rect? CardRectPx(int index)
    {
        if (index < 0 || index >= _cards.Count) return null;
        var card = _cards[index];
        if (card.ActualWidth <= 0) return null;
        try
        {
            var tl = card.PointToScreen(new Point(0, 0));
            var br = card.PointToScreen(new Point(card.ActualWidth, card.ActualHeight));
            return new Rect(tl, br);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>自检用：某张卡的 ✕ 在屏幕上的矩形（物理像素）——验收"正圆 + 在缩略图右上角"用。</summary>
    public Rect? CloseRectPx(IntPtr hwnd) => ElementRectPx(_closes, hwnd);

    /// <summary>自检用：某张卡的缩略图矩形（物理像素）。</summary>
    public Rect? ThumbRectPx(IntPtr hwnd) => ElementRectPx(_thumbBoxes, hwnd);

    /// <summary>自检用：某张卡是不是已经拿到真实画面（false = 还挂着应用图标占位）。</summary>
    public bool ThumbReady(IntPtr hwnd) => _thumbReady.Contains(hwnd);

    private static Rect? ElementRectPx<T>(Dictionary<IntPtr, T> map, IntPtr hwnd) where T : FrameworkElement
    {
        if (!map.TryGetValue(hwnd, out var el) || el.ActualWidth <= 0 || el.ActualHeight <= 0) return null;
        try
        {
            var tl = el.PointToScreen(new Point(0, 0));
            var br = el.PointToScreen(new Point(el.ActualWidth, el.ActualHeight));
            return new Rect(tl, br);
        }
        catch
        {
            return null;
        }
    }

    private void Build(IReadOnlyList<PreviewItem> items, ImageSource? appIcon)
    {
        _row.Children.Clear();
        _cards.Clear();
        _thumbs.Clear();
        _placeholders.Clear();
        _closes.Clear();
        _thumbBoxes.Clear();
        _thumbReady.Clear();
        _items.Clear();
        _items.AddRange(items);

        var count = Math.Min(items.Count, MaxCards);
        var perRow = Math.Min(MaxPerRow, Math.Max(1, count));
        // 多给 2 DIP 的同款余量，见 RemoveCard 里的说明
        _row.Width = perRow * (CardWidth + CardGap) + 2;

        for (var i = 0; i < count; i++) _row.Children.Add(BuildCard(items[i], appIcon));
    }

    private Border BuildCard(PreviewItem item, ImageSource? appIcon)
    {
        var thumb = new Image
        {
            Stretch = Stretch.UniformToFill,
            // 放进缩略图内的 Grid 后要 Stretch 才会铺满（Center 会让它按自身比例缩在中间）
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            Visibility = Visibility.Collapsed,
        };
        RenderOptions.SetBitmapScalingMode(thumb, BitmapScalingMode.HighQuality);

        var placeholder = new Image
        {
            Source = appIcon,
            Width = 44,
            Height = 44,
            Stretch = Stretch.Uniform,
            Opacity = 0.85,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        RenderOptions.SetBitmapScalingMode(placeholder, BitmapScalingMode.HighQuality);

        // 圆角裁切：Border 的 CornerRadius 不会真的裁子元素，必须自己给一个圆角 Clip
        var thumbBox = new Border
        {
            CornerRadius = new CornerRadius(ThumbRadius),
            Background = _thumbBg,
            BorderBrush = _thumbRing,
            BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Child = thumb,
        };
        thumbBox.SizeChanged += (_, _) =>
        {
            if (thumbBox.ActualWidth <= 0 || thumbBox.ActualHeight <= 0) return;
            thumbBox.Clip = new RectangleGeometry(
                new Rect(0, 0, thumbBox.ActualWidth, thumbBox.ActualHeight), ThumbRadius, ThumbRadius);
        };

        var thumbHost = new Grid { Height = ThumbHeight };
        thumbHost.Children.Add(placeholder);
        thumbHost.Children.Add(thumbBox);

        // ---- 右上角的 ✕（常驻可见：鼠标压上去才变红，不做淡入） ----
        // 用户 12-04：不要"悬停卡片才淡入"，固定有一个 ✕ 更直观；移到 ✕ 上变 macOS 的红并略微放大。
        //
        // 画法：Canvas + 绝对坐标——圆是 18x18 的 Ellipse（宽高相等，必然是正圆），
        // 叉是圆心 (9,9) 的两条线。位置完全由几何决定，不经过布局对齐，
        // 所以不会再出现"圆圈被拉歪 / 叉偏出圆心"。之前用 Border(CornerRadius=9) + 居中 Path，
        // 还挂在缩略图那层被圆角裁切的容器里，实测叉偏左 1.5 DIP，而且 ToolTip 弹出时正好压住圆。
        var closeCanvas = new Canvas
        {
            Width = CloseSize,
            Height = CloseSize,
            Background = Brushes.Transparent,     // 透明底也要有 Background，整块 18x18 才可点
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, CloseInset, CloseInset, 0),
            Cursor = Cursors.Hand,
            RenderTransformOrigin = new Point(0.5, 0.5),
        };
        var closeCircle = new System.Windows.Shapes.Ellipse
        {
            Width = CloseSize,
            Height = CloseSize,
            Fill = _closeIdleBg,
        };
        Canvas.SetLeft(closeCircle, 0);
        Canvas.SetTop(closeCircle, 0);
        var closeGlyph = new System.Windows.Shapes.Path
        {
            Stroke = Brushes.White,
            StrokeThickness = 1.6,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            // 坐标就是 Canvas 内的绝对坐标：圆心 (9,9)，叉从 ±2.8 画到 ∓2.8
            Data = Geometry.Parse("M 6.2,6.2 L 11.8,11.8 M 11.8,6.2 L 6.2,11.8"),
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(closeGlyph, 0);
        Canvas.SetTop(closeGlyph, 0);
        closeCanvas.Children.Add(closeCircle);
        closeCanvas.Children.Add(closeGlyph);

        var closeScale = new ScaleTransform(1, 1);
        closeCanvas.RenderTransform = closeScale;
        closeCanvas.MouseEnter += (_, _) =>
        {
            closeCircle.Fill = _closeHotBg;
            AnimateScale(closeScale, 1.08, 110, EasingMode.EaseOut);
        };
        closeCanvas.MouseLeave += (_, _) =>
        {
            closeCircle.Fill = _closeIdleBg;
            AnimateScale(closeScale, 1.0, 150, EasingMode.EaseOut);
        };
        // 按下/抬起都在这里吃掉：卡片自己的"切换窗口"和 Dock 的点击都不该被带起来
        closeCanvas.MouseLeftButtonDown += (_, e) => e.Handled = true;
        closeCanvas.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            CloseRequested?.Invoke(item);
        };
        // ✕ 挂在**卡片**那一层（不是缩略图的 thumbHost）：用户 12-04 明确要它在卡片右上角
        // （箭头指的位置），缩略图内缩会落得太低——标题行占掉的高度把它压下去了。
        // 这里由 cardFace 的 Grid 覆盖层定位，缩略图/标题都不参与，也就不受缩略图圆角裁剪影响。
        // 标题会给它让位（见下方 title 的右 margin），避免长标题被按钮压住。

        // macOS 的预览：标题在缩略图上方、居中、一行半粗字
        // 右侧留 26 DIP 给 ✕：标题在"扣掉按钮宽度"的可用宽度里居中，长标题按省略号截断，
        // 不会钻到按钮底下（用户反馈"X 压住标题"必须避免）。
        var title = new TextBlock
        {
            Text = item.Title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = _titleFg,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(2, 1, 26, 8),
        };

        // 卡片内层浅底：把缩略图从面板里"托"出来，卡片才有卡片的形状（参考图里也是这么分层）。
        // 描边 + 一点小投影是关键：面板和卡片都是浅色，只靠底色深浅差会糊成一片。
        var cardFace = new Border
        {
            CornerRadius = new CornerRadius(CardRadius),
            Background = _cardFace,
            BorderBrush = _cardBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 6, 8, 8),
            Child = new Grid { Children = { new StackPanel { Children = { title, thumbHost } }, closeCanvas } },
            Effect = new DropShadowEffect
            {
                BlurRadius = 12, ShadowDepth = 2, Direction = 270,
                Opacity = _pal.CardShadowOpacity, Color = Colors.Black,
            },
        };

        var card = new Border
        {
            Width = CardWidth,
            Margin = new Thickness(CardGap / 2),
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(CardRadius),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Cursor = Cursors.Hand,
            SnapsToDevicePixels = true,
            RenderTransformOrigin = new Point(0.5, 0.5),
            Child = cardFace,
        };
        var lift = new TranslateTransform(0, 0);
        card.RenderTransform = lift;

        // 悬停四件事一起动：卡片上浮、内层底提亮、缩略图描边加亮、标题加深
        // （✕ 不再跟着卡片悬停淡入：它常驻可见，只有压在自己身上才变红，见上面的 MouseEnter）
        card.MouseEnter += (_, _) =>
        {
            cardFace.Background = _cardFaceHover;
            thumbBox.BorderBrush = _thumbRingHover;
            title.Foreground = _titleHoverFg;
            AnimateTranslate(lift, -2, 150, EasingMode.EaseOut);
        };
        card.MouseLeave += (_, _) =>
        {
            cardFace.Background = _cardFace;
            thumbBox.BorderBrush = _thumbRing;
            title.Foreground = _titleFg;
            AnimateTranslate(lift, 0, 190, EasingMode.EaseOut);
        };
        // 按下就吃掉事件：避免点击穿透到 Dock/桌面，也避免它变成"拖动窗口"
        card.MouseLeftButtonDown += (_, e) => e.Handled = true;
        card.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            Chosen?.Invoke(item);
        };

        _cards.Add(card);
        _thumbs[item.Hwnd] = thumb;
        _placeholders[item.Hwnd] = placeholder;
        _closes[item.Hwnd] = closeCanvas;
        _thumbBoxes[item.Hwnd] = thumbBox;
        return card;
    }

    // ---------------- 小动画工具 ----------------

    private static void AnimateOpacity(UIElement el, double to, int ms, EasingMode mode)
    {
        el.BeginAnimation(OpacityProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = new CubicEase { EasingMode = mode },
        });
    }

    private static void AnimateScale(ScaleTransform scale, double to, int ms, EasingMode mode)
    {
        var anim = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = new CubicEase { EasingMode = mode },
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private static void AnimateSlide(TranslateTransform tr, double to, int ms, EasingMode mode)
    {
        tr.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = new CubicEase { EasingMode = mode },
        });
    }

    private static void AnimateTranslate(TranslateTransform tr, double to, int ms, EasingMode mode)
    {
        tr.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = new CubicEase { EasingMode = mode },
        });
    }
}
