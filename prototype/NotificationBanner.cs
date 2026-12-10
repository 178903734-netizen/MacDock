using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace MacDockPrototype;

/// <summary>一条横幅的内容。</summary>
internal sealed class BannerSpec
{
    /// <summary>左上角那一行：应用名（macOS 横幅这里显示通知来源）。</summary>
    public string App = "";
    public string Title = "";
    public string Body = "";
    /// <summary>来源图标；拿不到就画一个字母块（用 Accent 做底色）。</summary>
    public ImageSource? Icon;
    /// <summary>字母块的底色。Warn=true 时强制橙色。</summary>
    public Color Accent = Color.FromRgb(0x0A, 0x84, 0xFF);
    /// <summary>警示样式（黄色感叹号 + 橙色描边），用于"移到回收站失败"这类反馈。</summary>
    public bool Warn;
    /// <summary>点横幅正文要做什么（一般是激活通知来源应用）。</summary>
    public Action? OnClick;
    /// <summary>右上角的次要说明（"刚刚"之类），可空。</summary>
    public string Meta = "";
    /// <summary>
    /// 常驻横幅：不自动消失，只能由用户点正文或 ✕ 关掉。
    /// 更新提示必须用这个 —— 普通通知自己滑走没关系，但"有新版本"一旦错过就要再等 6 小时。
    /// </summary>
    public bool Sticky;
}

/// <summary>
/// 仿 macOS 的通知横幅（毛玻璃）：屏幕右上角、圆角 16、模糊底图 + 深色染色、
/// 从上方滑下淡入、悬停暂停、点正文触发动作、关掉时向上滑出。
///
/// 玻璃的做法和 PopupPanel / 启动台一致：WPF 的分层窗口拿不到 DWM 模糊，
/// 所以弹出的瞬间抓一张屏幕矩形（<see cref="GlassCapture"/>）糊掉铺在最底层。
/// 横幅只有 352×90 左右，抓图+模糊是毫秒级，可以直接走在弹出路径上。
///
/// 多条横幅会像 macOS 那样从上往下堆叠，关掉一条后其余的平滑补位。
/// 全部 API 都要求在 UI 线程调用（DockWindow / MenuBarWindow 同一个线程）。
/// </summary>
internal static class NotificationBanner
{
    /// <summary>可见宽度（DIP）；窗口另外留一圈阴影空间。</summary>
    public const double WidthDip = 352;
    /// <summary>屏幕右上角离边距 / 第一条的顶部位置（让开顶栏）。</summary>
    public const double MarginRight = 12;
    public const double TopBase = 40;
    public const double Gap = 8;
    const int MaxBanners = 4;

    static readonly List<NotificationBannerWindow> _open = new();

    public static void Show(BannerSpec spec)
    {
        try
        {
            var app = Application.Current;
            if (app == null) return;
            if (!app.Dispatcher.CheckAccess())
            {
                app.Dispatcher.BeginInvoke(new Action(() => Show(spec)));
                return;
            }

            foreach (var b in _open.ToArray())
                if (b.Expired) b.Dismiss(animated: false);
            while (_open.Count >= MaxBanners) _open[0].Dismiss(animated: false);

            var win = new NotificationBannerWindow(spec);
            _open.Add(win);
            win.Closed += (_, _) => { _open.Remove(win); Reflow(); };
            Reflow();
            win.Popup();
            RunLog.AppendFly($"banner: show app={spec.App} title={spec.Title} warn={spec.Warn}");
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"banner: show failed {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>把现有横幅按顺序重新摆一遍（新的一条插在上面，其余往下推）。</summary>
    static void Reflow()
    {
        var y = TopBase;
        var screenW = SystemParameters.PrimaryScreenWidth;
        foreach (var win in _open)
        {
            win.MoveTo(screenW - WidthDip - MarginRight - NotificationBannerWindow.ShadowPad, y);
            y += win.BannerHeight + Gap;
        }
    }
}

/// <summary>单条横幅窗口。</summary>
internal sealed class NotificationBannerWindow : Window
{
    public const double ShadowPad = 18;
    const double Radius = 16;
    const int LifeSeconds = 5;
    /// <summary>关闭按钮直径（DIP）。</summary>
    const double CloseSize = 20;
    /// <summary>关闭按钮圆心相对横幅左上角往外探出多少（DIP）：压着圆角，和 macOS 的位置一致。</summary>
    const double CloseOut = 8;

    readonly BannerSpec _spec;
    /// <summary>整条横幅的动画容器：滑入/淡入淡出都作用在它上面，关闭按钮跟着一起动。</summary>
    readonly Grid _host;
    readonly Border _root;
    /// <summary>悬停才出现的关闭按钮：必须放在 _root 外面（见构造函数里的说明）。</summary>
    readonly Border _close;
    readonly Image _bg;
    readonly Border _tint;
    readonly TranslateTransform _slide = new(0, 0);
    readonly DispatcherTimer _life;
    readonly Brush _borderIdle;
    readonly Brush _borderHover;
    bool _closing;

    public bool Expired { get; private set; }
    /// <summary>堆叠间距按"内容高度"算：窗口比内容大一圈只是为了放阴影，阴影是透明的，允许上下重叠。</summary>
    public double BannerHeight => Height;

    public NotificationBannerWindow(BannerSpec spec)
    {
        _spec = spec;

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        // 高度由内容决定，但在 Popup() 里显式量一次再赋给 Window.Height。
        // 注意不能用 SizeToContent.Height：那样 WPF 会在 Show 时自己按窗口宽度重新量一遍，
        // 实测会把横幅拉成整屏高（1250 DIP），把下面所有内容顶到屏幕外。
        SizeToContent = SizeToContent.Manual;
        Width = NotificationBanner.WidthDip + ShadowPad * 2;
        FontFamily = MenuBarWindow.UiFont;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Ideal);

        _bg = new Image { Stretch = Stretch.Fill, IsHitTestVisible = false };
        RenderOptions.SetBitmapScalingMode(_bg, BitmapScalingMode.Linear);
        _tint = new Border { Background = MenuBarWindow.PanelBg, IsHitTestVisible = false };

        // 顶部一层很淡的高光：macOS 的玻璃有个光源感，纯色块会显得像块塑料
        var sheen = new Border
        {
            Height = 60,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            CornerRadius = new CornerRadius(Radius, Radius, 0, 0),
            Background = new LinearGradientBrush(
                Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF), Color.FromArgb(0x00, 0xFF, 0xFF, 0xFF), 90),
        };

        var body = BuildContent();

        var glass = new Grid();
        glass.Children.Add(_bg);
        glass.Children.Add(_tint);
        glass.Children.Add(sheen);
        glass.Children.Add(body);

        _borderIdle = spec.Warn
            ? new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xB0, 0x2E))
            : new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
        _borderHover = spec.Warn
            ? new SolidColorBrush(Color.FromArgb(0xCC, 0xFF, 0xB0, 0x2E))
            : new SolidColorBrush(Color.FromArgb(0x8A, 0xFF, 0xFF, 0xFF));

        _root = new Border
        {
            CornerRadius = new CornerRadius(Radius),
            BorderBrush = _borderIdle,
            BorderThickness = new Thickness(1),
            Margin = new Thickness(ShadowPad),
            Child = glass,
            Effect = new DropShadowEffect
            {
                BlurRadius = 34, ShadowDepth = 10, Direction = 270, Opacity = 0.45, Color = Colors.Black,
            },
        };

        // 关闭按钮**不能**放进 _root：_root 上有圆角 Clip（用来裁玻璃底图），挂在里面会被圆角切掉大半。
        // 实测（2026-12-09 探针）：✕ 圆心落在圆角外面 → 既看不见也点不到，点击直接穿透到桌面图标列表。
        _close = BuildCloseButton();

        _host = new Grid { RenderTransform = _slide, Opacity = 0 };
        _host.Children.Add(_root);
        _host.Children.Add(_close);
        Content = _host;
        _root.SizeChanged += (_, _) => UpdateClip();

        _life = new DispatcherTimer { Interval = TimeSpan.FromSeconds(LifeSeconds) };
        _life.Tick += (_, _) => { _life.Stop(); Expired = true; Dismiss(animated: true); };

        // 悬停就暂停自动消失（macOS 一样），离开后再给 2 秒；
        // 同时亮出关闭按钮、描边提亮 —— 多条堆叠时一眼看出压着的是哪一条、点 ✕ 会关哪一条。
        MouseEnter += (_, _) =>
        {
            _life.Stop();
            ShowClose(true);
        };
        MouseLeave += (_, _) =>
        {
            ShowClose(false);
            if (_closing || _spec.Sticky) return;   // 常驻横幅：鼠标移开也不开始倒计时
            _life.Interval = TimeSpan.FromSeconds(2);
            _life.Start();
        };
        MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            // 只有点在横幅本体（圆角矩形）上才算"点横幅"。窗口比本体大一圈阴影留白，
            // 以前点在留白 / 圆角外侧也会关掉横幅并激活应用，看着像点空了却误触。
            if (!IsInsideCard(e.GetPosition(_root))) return;
            try { _spec.OnClick?.Invoke(); } catch (Exception ex) { RunLog.AppendFly("banner: click failed " + ex.Message); }
            Dismiss(animated: true);
        };
    }

    UIElement BuildContent()
    {
        var grid = new Grid { Margin = new Thickness(13, 11, 12, 12) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(11) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        // ---- 图标 ----
        var tile = new Border
        {
            Width = 38, Height = 38,
            CornerRadius = new CornerRadius(9),
            VerticalAlignment = VerticalAlignment.Top,
            Background = new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)),
            Child = BuildIcon(),
        };
        Grid.SetColumn(tile, 0);
        grid.Children.Add(tile);

        // ---- 文字 ----
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var head = new StackPanel { Orientation = Orientation.Horizontal };
        head.Children.Add(new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(_spec.App) ? "通知" : _spec.App,
            FontSize = 11, Foreground = MenuBarWindow.W65, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        if (!string.IsNullOrWhiteSpace(_spec.Meta))
            head.Children.Add(new TextBlock
            {
                Text = "  " + _spec.Meta,
                FontSize = 10.5, Foreground = MenuBarWindow.W40,
                VerticalAlignment = VerticalAlignment.Center,
            });
        text.Children.Add(head);

        if (!string.IsNullOrWhiteSpace(_spec.Title))
            text.Children.Add(new TextBlock
            {
                Text = _spec.Title,
                FontSize = 13, FontWeight = FontWeights.SemiBold, Foreground = MenuBarWindow.W90,
                TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 1, 0, 0),
            });

        if (!string.IsNullOrWhiteSpace(_spec.Body))
            text.Children.Add(new TextBlock
            {
                Text = _spec.Body,
                FontSize = 11.5, Foreground = MenuBarWindow.W65, Margin = new Thickness(0, 2, 0, 0),
                TextWrapping = TextWrapping.Wrap, MaxHeight = 34,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });

        Grid.SetColumn(text, 2);
        grid.Children.Add(text);

        return grid;
    }

    /// <summary>
    /// 悬停才出现的关闭按钮（左上角，和 macOS 一致的位置：圆心压在圆角上，一半在横幅外）。
    /// 它是 <see cref="_host"/> 的直接子元素（不在 _root 的圆角 Clip 里），所以整颗圆都看得见、点得到。
    /// </summary>
    Border BuildCloseButton()
    {
        var close = new Border
        {
            Width = CloseSize, Height = CloseSize, CornerRadius = new CornerRadius(CloseSize / 2),
            Background = new SolidColorBrush(Color.FromArgb(0x66, 0, 0, 0)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x4A, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(ShadowPad - CloseOut, ShadowPad - CloseOut, 0, 0),
            Cursor = Cursors.Hand,
            Opacity = 0,
            Child = new TextBlock
            {
                Text = "✕", FontSize = 10, Foreground = MenuBarWindow.W90,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        // 点 ✕ = 只关这一条（不触发"点横幅跳应用"）
        close.MouseLeftButtonUp += (_, e) => { e.Handled = true; Dismiss(animated: true); };
        close.MouseEnter += (_, _) =>
        {
            // macOS：指针压上去变红，明确"这一下是关闭"
            close.Background = new SolidColorBrush(Color.FromArgb(0xF2, 0xFF, 0x5F, 0x57));
            close.BorderBrush = new SolidColorBrush(Color.FromArgb(0x66, 0xFF, 0xFF, 0xFF));
        };
        close.MouseLeave += (_, _) =>
        {
            close.Background = new SolidColorBrush(Color.FromArgb(0x66, 0, 0, 0));
            close.BorderBrush = new SolidColorBrush(Color.FromArgb(0x4A, 0xFF, 0xFF, 0xFF));
        };
        return close;
    }

    /// <summary>亮出 / 收起关闭按钮，同时把描边提亮（悬停态：这条横幅是"活的"）。</summary>
    void ShowClose(bool on)
    {
        _close.BeginAnimation(OpacityProperty,
            new DoubleAnimation(on ? 1 : 0, TimeSpan.FromMilliseconds(on ? 120 : 160)));
        _root.BorderBrush = on ? _borderHover : _borderIdle;
    }

    /// <summary>点是不是落在横幅本体（圆角矩形）里 —— 阴影留白和四个圆角外侧不算。</summary>
    bool IsInsideCard(Point p)
    {
        var w = _root.ActualWidth;
        var h = _root.ActualHeight;
        if (w <= 0 || h <= 0) return false;
        if (p.X < 0 || p.Y < 0 || p.X > w || p.Y > h) return false;
        // 圆角：把点夹到最近的圆角圆心，超出半径就是圆角外面
        var cx = p.X < Radius ? Radius : (p.X > w - Radius ? w - Radius : p.X);
        var cy = p.Y < Radius ? Radius : (p.Y > h - Radius ? h - Radius : p.Y);
        var dx = p.X - cx;
        var dy = p.Y - cy;
        return dx * dx + dy * dy <= Radius * Radius;
    }

    UIElement BuildIcon()
    {
        if (_spec.Icon != null)
            return new Image { Source = _spec.Icon, Width = 38, Height = 38, Stretch = Stretch.UniformToFill };

        if (_spec.Warn)
        {
            // 感叹号：⚠ 在等宽字里丑，直接画一个圆 + 竖条
            var g = new Grid();
            g.Children.Add(new Border
            {
                Width = 22, Height = 22, CornerRadius = new CornerRadius(11),
                Background = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xB0, 0x2E)),
                Child = new TextBlock
                {
                    Text = "!", FontSize = 14, FontWeight = FontWeights.Bold,
                    Foreground = new SolidColorBrush(Color.FromRgb(0xFF, 0xC1, 0x4D)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            });
            return g;
        }

        var name = string.IsNullOrWhiteSpace(_spec.App) ? "通" : _spec.App.Trim();
        var letter = name.Substring(0, 1).ToUpperInvariant();
        return new Border
        {
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(_spec.Accent),
            Child = new TextBlock
            {
                Text = letter, FontSize = 19, FontWeight = FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF)),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    void UpdateClip()
    {
        var w = _root.ActualWidth;
        var h = _root.ActualHeight;
        if (w <= 0 || h <= 0) return;
        _root.Clip = new RectangleGeometry(new Rect(0, 0, w, h), Radius, Radius);
    }

    /// <summary>先把内容量出高度（决定堆叠位置、也决定抓屏矩形），再抓玻璃底图并淡入。</summary>
    public void Popup()
    {
        var measured = MeasureHeight();
        RunLog.AppendFly($"banner: measure desired={_root.DesiredSize.Width:0}x{_root.DesiredSize.Height:0} -> h={measured:0}");
        Height = measured;
        var dpi = GlassCapture.DpiScale(this);
        var shot = GlassCapture.CaptureBlurred(
            (int)Math.Round(Left * dpi), (int)Math.Round(Top * dpi),
            (int)Math.Round(NotificationBanner.WidthDip * dpi), (int)Math.Round(Height * dpi));
        if (shot != null)
        {
            _bg.Source = shot;
            _tint.Background = MenuBarWindow.GlassTint;
        }

        Show();
        RunLog.AppendFly($"banner: popup hwnd=0x{new WindowInteropHelper(this).Handle.ToInt64():X} " +
                         $"at={Left:0},{Top:0} size={Width:0}x{Height:0} visible={IsVisible}");

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var dur = TimeSpan.FromMilliseconds(240);
        _host.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, dur) { EasingFunction = ease });
        _slide.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(-18, 0, dur) { EasingFunction = ease });

        // 常驻横幅不启动自动消失计时器：它唯一的出口是用户点正文或 ✕
        if (!_spec.Sticky) _life.Start();
    }

    double MeasureHeight()
    {
        _root.Measure(new Size(NotificationBanner.WidthDip, double.PositiveInfinity));
        return Math.Max(48, Math.Ceiling(_root.DesiredSize.Height));
    }

    /// <summary>由 <see cref="NotificationBanner.Reflow"/> 调用；换位置时补位动画。</summary>
    public void MoveTo(double left, double top)
    {
        if (!IsVisible)
        {
            Left = left;
            Top = top;
            return;
        }
        if (Math.Abs(Left - left) < 0.5 && Math.Abs(Top - top) < 0.5) return;

        var fromY = Top;
        var anim = new DoubleAnimation(fromY, top, TimeSpan.FromMilliseconds(180))
        {
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop,
        };
        Left = left;
        Top = top;
        // 用 slide 的 Y 做"从旧位置滑到新位置"：窗口本身已经摆到目标位，视觉上补这一段差
        var dy = fromY - top;
        if (Math.Abs(dy) < 0.5) return;
        _slide.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(dy, 0, TimeSpan.FromMilliseconds(180))
            {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            });
    }

    public void Dismiss(bool animated)
    {
        if (_closing) return;
        _closing = true;
        _life.Stop();
        if (!animated)
        {
            try { Close(); } catch { }
            return;
        }
        var ease = new CubicEase { EasingMode = EasingMode.EaseIn };
        var dur = TimeSpan.FromMilliseconds(170);
        var fade = new DoubleAnimation(0, dur) { EasingFunction = ease };
        fade.Completed += (_, _) => { try { Close(); } catch { } };
        _host.BeginAnimation(OpacityProperty, fade);
        _slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-12, dur) { EasingFunction = ease });
    }
}
