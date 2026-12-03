using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace MacDockPrototype;

/// <summary>预览里的一张卡片 = 应用的一个窗口。</summary>
internal sealed class PreviewItem
{
    public required IntPtr Hwnd { get; init; }
    public required string Title { get; init; }
    public required bool Minimized { get; init; }
}

/// <summary>
/// 多窗口预览：鼠标悬停在 Dock 图标上时，在图标上方弹出"标题 + 缩略图"卡片条（macOS 的窗口预览）。
/// 独立顶层窗口而不是 Dock 主窗口的一部分，理由和 TipWindow 一样：
/// Dock 主窗口每帧都在改图标位置，多塞几百像素高的内容会让每帧重绘的像素量翻倍。
/// 这个窗口是 WS_EX_NOACTIVATE（点卡片不抢焦点），点哪张卡由 Chosen 回调交给 Dock 去激活那个窗口。
/// </summary>
internal sealed class WindowPreviewWindow : Window
{
    private const double CardWidth = 204;
    private const double ThumbHeight = 118;
    private const double CardGap = 8;
    private const double PanelPad = 10;
    private const double ShadowRoom = 30;     // 窗口四周留给投影的透明边（不然投影被窗口边缘切掉）
    private const int MaxPerRow = 4;          // 一行最多几张卡片，再多就换行（窗口向上长）
    private const int MaxCards = 8;           // 一个应用最多显示几个窗口
    private const double ParkPos = -32000;

    private static readonly Brush CardBg = Frozen(Color.FromRgb(0xF8, 0xF8, 0xFA));
    private static readonly Brush CardHoverBg = Frozen(Colors.White);
    private static readonly Brush CardBorder = Frozen(Color.FromArgb(0x30, 0x00, 0x00, 0x00));
    private static readonly Brush CardHoverBorder = Frozen(Color.FromArgb(0xB4, 0x0A, 0x84, 0xFF));
    private static readonly Brush PanelBg = Frozen(Color.FromArgb(0xF3, 0xF1, 0xF1, 0xF4));
    private static readonly Brush PanelBorder = Frozen(Color.FromArgb(0x78, 0xFF, 0xFF, 0xFF));
    private static readonly Brush ThumbBg = Frozen(Color.FromRgb(0xE6, 0xE7, 0xEC));
    private static readonly Brush TitleFg = Frozen(Color.FromRgb(0x1A, 0x1A, 0x1E));
    private static readonly Brush PillBg = Frozen(Color.FromArgb(0xB4, 0x00, 0x00, 0x00));

    private readonly WrapPanel _row;
    private readonly Border _panel;
    private readonly List<PreviewItem> _items = new();
    private readonly List<Border> _cards = new();
    private readonly List<Image> _thumbs = new();
    private readonly List<Image> _placeholders = new();
    private int _thumbReady;
    private bool _parked = true;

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
        _panel = new Border
        {
            CornerRadius = new CornerRadius(18),
            Background = PanelBg,
            BorderBrush = PanelBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(PanelPad),
            Margin = new Thickness(ShadowRoom),
            Child = _row,
            Effect = new DropShadowEffect
            {
                BlurRadius = 26, ShadowDepth = 7, Direction = 270, Opacity = 0.30, Color = Colors.Black,
            },
        };
        Content = _panel;

        SourceInitialized += (_, _) =>
        {
            Hwnd = new WindowInteropHelper(this).Handle;
            var ex = Native.GetWindowLongPtr(Hwnd, Native.GWL_EXSTYLE).ToInt64();
            // NOACTIVATE：点卡片不激活预览窗口，目标窗口才能直接拿到前台（否则要再抢一次）
            Native.SetWindowLongPtr(Hwnd, Native.GWL_EXSTYLE,
                new IntPtr(ex | Native.WS_EX_NOACTIVATE | Native.WS_EX_TOOLWINDOW));
        };
    }

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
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
        Build(items, appIcon);

        // 量出真实尺寸：WrapPanel 宽度已按"一行几张"钉死，高度随行数增长（窗口向上长）
        _panel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = _panel.DesiredSize;
        var w = Math.Ceiling(Math.Max(120, size.Width));
        var h = Math.Ceiling(Math.Max(80, size.Height));
        Width = w;
        Height = h;

        var left = Math.Round(anchorCenterX - w / 2);
        var top = Math.Round(anchorBottom - h + ShadowRoom);   // _panel 的底边正好落在 anchorBottom 上

        // 夹回显示器内（只用可见的那块面板算，投影的透明边可以出屏）
        const double edge = 6;
        if (left + ShadowRoom < monitor.Left + edge) left = monitor.Left + edge - ShadowRoom;
        if (left + w - ShadowRoom > monitor.Right - edge) left = monitor.Right - edge - (w - ShadowRoom);
        if (top + ShadowRoom < monitor.Top + edge) top = monitor.Top + edge - ShadowRoom;
        if (top + h - ShadowRoom > monitor.Bottom - edge) top = monitor.Bottom - edge - (h - ShadowRoom);

        Left = left;
        Top = top;
        if (!IsVisible) Show();
        _parked = false;
        IsOpen = true;
        InvalidateVisual();
    }

    public void HidePreview()
    {
        IsOpen = false;
        if (_parked || !IsVisible) return;
        _parked = true;
        Left = ParkPos;
        Top = ParkPos;
    }

    /// <summary>缩略图到位后替换占位图（抓图是异步的，先出标题再补图）。</summary>
    public void SetThumb(int index, ImageSource? shot)
    {
        if (shot == null || index < 0 || index >= _thumbs.Count) return;
        var img = _thumbs[index];
        if (img.Source == null) _thumbReady++;
        img.Source = shot;
        img.Visibility = Visibility.Visible;      // 没图之前是 Collapsed（只显示应用图标占位）
        if (index < _placeholders.Count) _placeholders[index].Visibility = Visibility.Collapsed;
    }

    /// <summary>所有卡片的缩略图是否都到位（自检用来等图，避免截到"只有标题"的中间态）。</summary>
    public bool ThumbsReady => _thumbs.Count == 0 || _thumbReady >= _thumbs.Count;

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

    private void Build(IReadOnlyList<PreviewItem> items, ImageSource? appIcon)
    {
        _row.Children.Clear();
        _cards.Clear();
        _thumbs.Clear();
        _placeholders.Clear();
        _items.Clear();
        _thumbReady = 0;
        _items.AddRange(items);

        var count = Math.Min(items.Count, MaxCards);
        var perRow = Math.Min(MaxPerRow, Math.Max(1, count));
        _row.Width = perRow * (CardWidth + CardGap);

        for (var i = 0; i < count; i++) _row.Children.Add(BuildCard(items[i], appIcon));
    }

    private Border BuildCard(PreviewItem item, ImageSource? appIcon)
    {
        var title = new TextBlock
        {
            Text = item.Title,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = TitleFg,
            TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
            Margin = new Thickness(1, 1, 1, 6),
        };

        var thumb = new Image
        {
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed,
        };
        RenderOptions.SetBitmapScalingMode(thumb, BitmapScalingMode.HighQuality);

        var placeholder = new Image
        {
            Source = appIcon,
            Width = 46,
            Height = 46,
            Stretch = Stretch.Uniform,
            Opacity = 0.9,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        RenderOptions.SetBitmapScalingMode(placeholder, BitmapScalingMode.HighQuality);

        // 圆角裁切：Border 的 CornerRadius 不会真的裁子元素，必须自己给一个圆角 Clip
        var thumbBox = new Border
        {
            CornerRadius = new CornerRadius(8),
            Background = ThumbBg,
            ClipToBounds = true,
            Child = thumb,
        };
        thumbBox.SizeChanged += (_, _) =>
        {
            if (thumbBox.ActualWidth <= 0 || thumbBox.ActualHeight <= 0) return;
            thumbBox.Clip = new RectangleGeometry(
                new Rect(0, 0, thumbBox.ActualWidth, thumbBox.ActualHeight), 8, 8);
        };

        var thumbHost = new Grid { Height = ThumbHeight };
        thumbHost.Children.Add(placeholder);
        thumbHost.Children.Add(thumbBox);

        // 卡片右上角的 ✕：真的关掉这个窗口（走 WM_CLOSE，和点窗口自己的关闭按钮一样）。
        // 只吃自己这一下点击，不触发"切换到这个窗口"。
        var closeBadge = new Border
        {
            Width = 20,
            Height = 20,
            CornerRadius = new CornerRadius(10),
            Background = Frozen(Color.FromArgb(0x66, 0x00, 0x00, 0x00)),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(6),
            Cursor = Cursors.Hand,
            ToolTip = "关闭这个窗口",
            Child = new TextBlock
            {
                Text = "✕",
                FontSize = 11,
                FontWeight = FontWeights.Bold,
                Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        var closeBadgeIdle = closeBadge.Background;
        var closeBadgeHot = Frozen(Color.FromArgb(0xD8, 0xD1, 0x1A, 0x1A));
        closeBadge.MouseEnter += (_, _) => closeBadge.Background = closeBadgeHot;
        closeBadge.MouseLeave += (_, _) => closeBadge.Background = closeBadgeIdle;
        // 按下/抬起都在这里吃掉：卡片自己的"切换窗口"和 Dock 的点击都不该被带起来
        closeBadge.MouseLeftButtonDown += (_, e) => e.Handled = true;
        closeBadge.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            CloseRequested?.Invoke(item);
        };
        thumbHost.Children.Add(closeBadge);

        if (item.Minimized)
        {
            thumbHost.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(7),
                Background = PillBg,
                Padding = new Thickness(6, 1, 6, 2),
                Margin = new Thickness(6),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                IsHitTestVisible = false,
                Child = new TextBlock
                {
                    Text = "已最小化",
                    FontSize = 10,
                    Foreground = Brushes.White,
                },
            });
        }

        var card = new Border
        {
            Width = CardWidth,
            Margin = new Thickness(CardGap / 2),
            Padding = new Thickness(8),
            CornerRadius = new CornerRadius(12),
            Background = CardBg,
            BorderBrush = CardBorder,
            BorderThickness = new Thickness(1),
            Cursor = Cursors.Hand,
            SnapsToDevicePixels = true,
            Child = new StackPanel { Children = { title, thumbHost } },
        };

        card.MouseEnter += (_, _) =>
        {
            card.Background = CardHoverBg;
            card.BorderBrush = CardHoverBorder;
        };
        card.MouseLeave += (_, _) =>
        {
            card.Background = CardBg;
            card.BorderBrush = CardBorder;
        };
        // 按下就吃掉事件：避免点击穿透到 Dock/桌面，也避免它变成"拖动窗口"
        card.MouseLeftButtonDown += (_, e) => e.Handled = true;
        card.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            Chosen?.Invoke(item);
        };

        _cards.Add(card);
        _thumbs.Add(thumb);
        _placeholders.Add(placeholder);
        return card;
    }
}
