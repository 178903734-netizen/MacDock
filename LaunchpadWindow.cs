using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace MacDockPrototype;

/// <summary>
/// 启动台（macOS Launchpad 风格）。
/// 全屏铺满一块显示器：背景 = 当前桌面截屏重度模糊（Mac 就是这么干的，不是实时玻璃），
/// 7×5 大图标网格、图标下不带名字、底部页面圆点、顶部胶囊搜索框（打开即可直接打字）。
/// 左右拖拽/滚轮/方向键翻页；点图标启动并关闭；点空白或 Esc 关闭。
/// </summary>
internal sealed class LaunchpadWindow : Window
{
    private sealed class AppItem
    {
        public required string Name { get; init; }
        public required string Path { get; init; }
        public string? Exe { get; init; }
        public string Category { get; init; } = "其他";
        public ImageSource? Icon { get; set; }
    }

    private static readonly string[] CategoryNames = { "全部", "影音", "办公", "开发", "工具", "游戏", "其他" };

    /// <summary>图标按钮模板：完全透明，只放内容，避免默认 Button 的灰底/hover 样式。</summary>
    private static readonly ControlTemplate IconButtonTemplate = BuildIconButtonTemplate();

    private static ControlTemplate BuildIconButtonTemplate()
    {
        var t = new ControlTemplate(typeof(Button));
        var presenter = new FrameworkElementFactory(typeof(ContentPresenter));
        presenter.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        presenter.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        t.VisualTree = presenter;
        return t;
    }

    // macOS 启动台是 7 列 × 5 行；图标固定 pt 尺寸，不随屏幕缩放（大屏看着才不空）
    private const int Cols = 7;
    private const int Rows = 5;
    private const double IconSize = 112;
    private const double CellW = 200;
    private const double CellH = 192;
    private const double TopArea = 120;
    private const double BottomArea = 62;

    private readonly List<AppItem> _all = new();
    private readonly List<AppItem> _filtered = new();
    private readonly Canvas _pages = new();
    private readonly TranslateTransform _slide = new(0, 0);
    private readonly ScaleTransform _enter = new(1, 1);
    private readonly Border _viewport;
    private readonly StackPanel _cats = new();
    private readonly StackPanel _dots = new();
    private readonly TextBlock _empty;
    private readonly Image _backdrop = new();
    private readonly Grid _root;
    private readonly Grid _contentHost;
    private readonly TextBox _search;
    private readonly TextBlock _placeholder;
    private readonly Border _searchPill;
    private readonly StackPanel _topPanel;
    private readonly List<Border> _dotList = new();
    private readonly List<(Image Img, AppItem App)> _slots = new();
    private readonly Action<string, string?, string> _launch;
    private static readonly Dictionary<string, ImageSource?> IconCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object CacheLock = new();

    private double _dpi = 1;
    private double _pageW = 1920;
    private double _pageH = 1080;
    private double _viewportH = 900;
    private int _page;
    private string _category = "全部";
    private bool _closing;
    private bool _pageDragging;
    private double _pageDragStartX;
    private double _pageDragStartOffset;
    private int _loadVersion;
    private long _lastWheelTick;
    private long _openedTick;

    /// <summary>刚打开的 400ms 内不响应"点空白关闭"：打开它的那次点击，抬起(Up)会落在新窗口上。</summary>
    private bool JustOpened => Environment.TickCount64 - _openedTick < 400;

    public LaunchpadWindow(IEnumerable<(string Name, string Path, string? Exe)> apps,
        Action<string, string?, string> launch)
    {
        _launch = launch;
        foreach (var a in apps)
        {
            _all.Add(new AppItem
            {
                Name = a.Name,
                Path = a.Path,
                Exe = a.Exe,
                Category = Classify(a.Name, a.Exe)
            });
        }

        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = false;          // 全屏不透明：4K 下比分层窗口快得多，也不会出现"窗口比屏幕小"
        Background = new SolidColorBrush(Color.FromRgb(0x10, 0x10, 0x14));
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        Cursor = Cursors.Arrow;

        _root = new Grid { ClipToBounds = true, Background = Brushes.Transparent };

        // 背景：桌面截屏重模糊（SourceInitialized 里填）
        _backdrop.Stretch = Stretch.Fill;
        _backdrop.IsHitTestVisible = false;
        RenderOptions.SetBitmapScalingMode(_backdrop, BitmapScalingMode.HighQuality);
        _root.Children.Add(_backdrop);

        var scrim = new Border
        {
            Background = new LinearGradientBrush(
                Color.FromArgb(0x52, 0x00, 0x00, 0x00),
                Color.FromArgb(0x74, 0x00, 0x00, 0x08), 90)
        };
        // 点空白背景 = 退出（Mac 的行为）；内容区都在它上层，不会被它抢走点击
        scrim.MouseLeftButtonDown += (_, _) =>
        {
            if (JustOpened) return;
            CloseAnimated();
        };
        _root.Children.Add(scrim);

        var content = new Grid();
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(TopArea) });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(BottomArea) });
        _root.Children.Add(content);
        _contentHost = content;

        // ---------- 顶部：胶囊搜索框 + 分类 ----------
        // 整块透明背景：点这片空白不该把启动台关掉（Mac 上点这里什么都不会发生）
        _topPanel = new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 30, 0, 0),
            Background = Brushes.Transparent
        };
        var top = _topPanel;

        var searchWrap = new Grid
        {
            Width = 262,
            Height = 34,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        _searchPill = new Border
        {
            CornerRadius = new CornerRadius(17),
            Background = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1)
        };
        searchWrap.Children.Add(_searchPill);

        _search = new TextBox
        {
            Height = 34,
            FontSize = 13,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            Foreground = Brushes.White,
            CaretBrush = Brushes.White,
            SelectionBrush = new SolidColorBrush(Color.FromArgb(0x88, 0x3B, 0x82, 0xF6)),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            // 用默认模板：之前自己套模板，文本框能收到输入但字和光标都画不出来
            Padding = new Thickness(0),
            Margin = new Thickness(33, 0, 12, 0),
            VerticalContentAlignment = VerticalAlignment.Center,
            Cursor = Cursors.IBeam,
            Focusable = true,
            IsTabStop = true
        };
        _search.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Hidden);
        _search.TextChanged += (_, _) =>
        {
            _placeholder.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            ApplyFilter();
        };
        _search.GotKeyboardFocus += (_, _) => UpdateSearchVisual(focused: true);
        _search.LostKeyboardFocus += (_, _) => UpdateSearchVisual(focused: false);
        searchWrap.Children.Add(_search);

        var mag = new TextBlock
        {
            Text = "\uE721",
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF)),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(14, 0, 0, 0),
            IsHitTestVisible = false
        };
        searchWrap.Children.Add(mag);

        _placeholder = new TextBlock
        {
            Text = "搜索",
            FontSize = 13,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            Foreground = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF)),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(33, 0, 12, 0),
            IsHitTestVisible = false
        };
        searchWrap.Children.Add(_placeholder);
        top.Children.Add(searchWrap);

        _cats.Orientation = Orientation.Horizontal;
        _cats.HorizontalAlignment = HorizontalAlignment.Center;
        _cats.Margin = new Thickness(0, 12, 0, 0);
        top.Children.Add(_cats);
        BuildCategoryChips();

        content.Children.Add(top);
        Grid.SetRow(top, 0);

        // ---------- 中间：分页视口 ----------
        _viewport = new Border
        {
            ClipToBounds = true,
            Background = Brushes.Transparent
        };
        _viewport.RenderTransform = _enter;
        _viewport.RenderTransformOrigin = new Point(0.5, 0.5);
        _pages.RenderTransform = _slide;
        _viewport.Child = _pages;
        content.Children.Add(_viewport);
        Grid.SetRow(_viewport, 1);

        // ---------- 底部：页面圆点 ----------
        _empty = new TextBlock
        {
            Text = "没有找到应用",
            FontSize = 13.5,
            FontFamily = new FontFamily("Microsoft YaHei UI"),
            Foreground = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF)),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        _dots.Orientation = Orientation.Horizontal;
        _dots.HorizontalAlignment = HorizontalAlignment.Center;
        _dots.VerticalAlignment = VerticalAlignment.Center;

        var bottom = new Grid();
        bottom.Children.Add(_empty);
        bottom.Children.Add(_dots);
        content.Children.Add(bottom);
        Grid.SetRow(bottom, 2);

        Content = _root;

        // ---------- 交互 ----------
        _viewport.MouseLeftButtonDown += (_, e) =>
        {
            _pageDragging = false;
            _pageDragStartX = e.GetPosition(this).X;
            _pageDragStartOffset = _slide.X;
        };
        _viewport.MouseMove += (_, e) =>
        {
            if (e.LeftButton != MouseButtonState.Pressed) return;
            var dx = e.GetPosition(this).X - _pageDragStartX;
            if (!_pageDragging && Math.Abs(dx) > 14) _pageDragging = true;
            if (!_pageDragging) return;
            var max = Math.Max(0, (_dotList.Count - 1) * _pageW);
            _slide.BeginAnimation(TranslateTransform.XProperty, null);
            _slide.X = Math.Clamp(_pageDragStartOffset + dx, -max, 0);
            Mouse.Capture(_viewport);
        };
        _viewport.MouseLeftButtonUp += (_, e) =>
        {
            if (_viewport.IsMouseCaptured) _viewport.ReleaseMouseCapture();
            if (!_pageDragging)
            {
                // 落在图标上的点击已被图标吃掉（Handled），走到这里的都是空白处 → 退出
                if (!JustOpened) CloseAnimated();
                return;
            }
            var dx = e.GetPosition(this).X - _pageDragStartX;
            _pageDragging = false;
            if (dx < -_pageW * 0.1) GoToPage(_page + 1);
            else if (dx > _pageW * 0.1) GoToPage(_page - 1);
            else GoToPage(_page);
        };
        _viewport.PreviewMouseWheel += (_, e) =>
        {
            var now = Environment.TickCount64;
            if (now - _lastWheelTick < 260) { e.Handled = true; return; }
            _lastWheelTick = now;
            if (e.Delta < 0) GoToPage(_page + 1);
            else GoToPage(_page - 1);
            e.Handled = true;
        };

        PreviewKeyDown += OnKeyDown;
        PreviewTextInput += OnTextInput;
    }

    // ---------------- 窗口级初始化：尺寸 / DPI / 背景 ----------------

    private double _pxW, _pxH;
    private double _pxX, _pxY;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;

        var mon = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);
        var mi = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
        if (!Native.GetMonitorInfoW(mon, ref mi))
        {
            mi.rcMonitor = new Native.RECT
            {
                Left = 0,
                Top = 0,
                Right = Native.GetSystemMetrics(Native.SM_CXSCREEN),
                Bottom = Native.GetSystemMetrics(Native.SM_CYSCREEN)
            };
        }
        var rc = mi.rcMonitor;

        // 不用 SystemParameters.PrimaryScreenWidth：175% 缩放下它会给出偏小的值，窗口铺不满屏。
        var dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (dpi <= 0.1) dpi = GetDpiForWindow(hwnd) / 96.0;
        if (dpi <= 0.1) dpi = 1;
        _dpi = dpi;

        _pxX = rc.Left;
        _pxY = rc.Top;
        _pxW = rc.Width;
        _pxH = rc.Height;

        Left = rc.Left / dpi;
        Top = rc.Top / dpi;
        Width = rc.Width / dpi;
        Height = rc.Height / dpi;

        // 物理像素级校正：DIP 四舍五入会差 1~2px，边缘会漏出桌面色
        Native.SetWindowPos(hwnd, IntPtr.Zero, rc.Left, rc.Top, rc.Width, rc.Height,
            SWP_NOZORDER | SWP_NOACTIVATE);

        _pageW = Width;
        _pageH = Height;
        _viewportH = Math.Max(200, _pageH - TopArea - BottomArea);

        // 背景：此刻窗口还没显示，抓到的就是干净桌面
        var bg = CaptureDesktopBlurred(rc.Left, rc.Top, rc.Width, rc.Height);
        if (bg != null) _backdrop.Source = bg;

        RunLog.AppendFly($"launchpad: rect px={rc.Left},{rc.Top} {rc.Width}x{rc.Height} " +
                         $"dpi={RunLog.F(dpi)} dip={RunLog.F(Width)}x{RunLog.F(Height)} bg={(bg != null ? "ok" : "none")}");

        ApplyFilter();
    }

    /// <summary>抓当前桌面 → 缩到 1/6 → 三次 box blur → 放大铺满。Mac 的启动台背景就是壁纸重模糊。</summary>
    private static ImageSource? CaptureDesktopBlurred(int x, int y, int w, int h)
    {
        var screen = Native.GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return null;
        var mem = Native.CreateCompatibleDC(screen);
        var bmp = Native.CreateCompatibleBitmap(screen, w, h);
        if (bmp == IntPtr.Zero)
        {
            Native.DeleteDC(mem);
            Native.ReleaseDC(IntPtr.Zero, screen);
            return null;
        }

        var old = Native.SelectObject(mem, bmp);
        try
        {
            if (!Native.BitBlt(mem, 0, 0, w, h, screen, x, y, Native.SRCCOPY | 0x40000000)) return null;
            var src = Imaging.CreateBitmapSourceFromHBitmap(bmp, IntPtr.Zero, Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return BlurDownscale(src, 6);
        }
        catch
        {
            return null;
        }
        finally
        {
            Native.SelectObject(mem, old);
            Native.DeleteObject(bmp);
            Native.DeleteDC(mem);
            Native.ReleaseDC(IntPtr.Zero, screen);
        }
    }

    private static ImageSource? BlurDownscale(BitmapSource src, int factor)
    {
        var w = Math.Max(16, src.PixelWidth / factor);
        var h = Math.Max(16, src.PixelHeight / factor);
        var scaled = new TransformedBitmap(src,
            new ScaleTransform((double)w / src.PixelWidth, (double)h / src.PixelHeight));
        var conv = new FormatConvertedBitmap(scaled, PixelFormats.Bgra32, null, 0);
        conv.Freeze();

        var stride = w * 4;
        var px = new byte[stride * h];
        conv.CopyPixels(px, stride, 0);

        BoxBlur(px, w, h, 3);
        BoxBlur(px, w, h, 3);
        BoxBlur(px, w, h, 3);

        var output = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, px, stride);
        output.Freeze();
        return output;
    }

    private static void BoxBlur(byte[] px, int w, int h, int r)
    {
        var tmp = new byte[px.Length];
        var div = 2 * r + 1;
        for (var y = 0; y < h; y++)
        {
            var row = y * w * 4;
            for (var c = 0; c < 4; c++)
            {
                var sum = 0;
                for (var i = -r; i <= r; i++) sum += px[row + Math.Clamp(i, 0, w - 1) * 4 + c];
                for (var x = 0; x < w; x++)
                {
                    tmp[row + x * 4 + c] = (byte)(sum / div);
                    var add = Math.Clamp(x + r + 1, 0, w - 1);
                    var sub = Math.Clamp(x - r, 0, w - 1);
                    sum += px[row + add * 4 + c] - px[row + sub * 4 + c];
                }
            }
        }

        for (var x = 0; x < w; x++)
        {
            var col = x * 4;
            for (var c = 0; c < 4; c++)
            {
                var sum = 0;
                for (var i = -r; i <= r; i++) sum += tmp[Math.Clamp(i, 0, h - 1) * w * 4 + col + c];
                for (var y = 0; y < h; y++)
                {
                    px[y * w * 4 + col + c] = (byte)(sum / div);
                    var add = Math.Clamp(y + r + 1, 0, h - 1);
                    var sub = Math.Clamp(y - r, 0, h - 1);
                    sum += tmp[add * w * 4 + col + c] - tmp[sub * w * 4 + col + c];
                }
            }
        }
    }

    // ---------------- 显示 / 关闭 ----------------

    public void ShowAnimated()
    {
        _openedTick = Environment.TickCount64;
        Show();
        Topmost = true;
        Activate();
        try { Native.SetForegroundWindow(new WindowInteropHelper(this).Handle); } catch { }

        // 分层淡入：背景（模糊桌面）先快速显影，内容稍后跟上，跟 Mac 一样有"层次"而不是整窗啪一下
        _backdrop.Opacity = 0;
        _contentHost.Opacity = 0;

        var bgFade = new DoubleAnimation(1, TimeSpan.FromMilliseconds(260))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        _backdrop.BeginAnimation(OpacityProperty, bgFade);

        var contentFade = new DoubleAnimation(1, TimeSpan.FromMilliseconds(240))
        {
            BeginTime = TimeSpan.FromMilliseconds(70),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        _contentHost.BeginAnimation(OpacityProperty, contentFade);

        _enter.ScaleX = 1.035;
        _enter.ScaleY = 1.035;
        var zoom = new DoubleAnimation(1, TimeSpan.FromMilliseconds(340))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        _enter.BeginAnimation(ScaleTransform.ScaleXProperty, zoom);
        _enter.BeginAnimation(ScaleTransform.ScaleYProperty, zoom);

        FocusSearch();
    }

    /// <summary>打开后直接能打字（Mac 就是打开即输入）；Win32 前台切换有延迟，补两次焦点。</summary>
    private void FocusSearch()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _search.Focus();
            Keyboard.Focus(_search);
            _search.CaretIndex = _search.Text.Length;
        }), System.Windows.Threading.DispatcherPriority.Input);

        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            if (_closing) return;
            if (!_search.IsKeyboardFocusWithin)
            {
                _search.Focus();
                Keyboard.Focus(_search);
                _search.CaretIndex = _search.Text.Length;
            }
            RunLog.AppendFly($"launchpad: search focus={_search.IsKeyboardFocusWithin} active={IsActive}");
        };
        t.Start();
    }

    public void CloseAnimated()
    {
        if (_closing) return;
        _closing = true;

        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(150))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        fade.Completed += (_, _) =>
        {
            try { Close(); } catch { /* 已关 */ }
        };
        _contentHost.BeginAnimation(OpacityProperty, fade);
        _backdrop.BeginAnimation(OpacityProperty, fade);

        // 退场时往回收一点，和打开时的 1.035 → 1 形成对称（Mac 的启动台进/出都是"呼吸"的）
        var zoom = new DoubleAnimation(0.985, TimeSpan.FromMilliseconds(190))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn }
        };
        _enter.BeginAnimation(ScaleTransform.ScaleXProperty, zoom);
        _enter.BeginAnimation(ScaleTransform.ScaleYProperty, zoom);
    }

    // ---------------- 搜索 / 分类 ----------------

    private void UpdateSearchVisual(bool focused)
    {
        _searchPill.Background = new SolidColorBrush(focused
            ? Color.FromArgb(0x4A, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
        _searchPill.BorderBrush = new SolidColorBrush(focused
            ? Color.FromArgb(0x55, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
    }

    private void OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (_search.Text.Length > 0)
            {
                _search.Clear();
                FocusSearch();
            }
            else
            {
                CloseAnimated();
            }
            return;
        }

        var searchFocused = _search.IsKeyboardFocusWithin;

        if (e.Key == Key.Back && !searchFocused && _search.Text.Length > 0)
        {
            e.Handled = true;
            _search.Text = _search.Text[..^1];
            return;
        }

        if (e.Key == Key.Right && !searchFocused)
        {
            GoToPage(_page + 1);
            e.Handled = true;
        }
        else if (e.Key == Key.Left && !searchFocused)
        {
            GoToPage(_page - 1);
            e.Handled = true;
        }
        else if (e.Key == Key.Enter && !searchFocused && _filtered.Count > 0)
        {
            Launch(_filtered[0]);
            e.Handled = true;
        }
        else if ((e.Key == Key.Down || e.Key == Key.Up || e.Key == Key.Space) && !searchFocused)
        {
            e.Handled = true;   // 别让方向键/空格在网格里乱跳
        }
    }

    /// <summary>焦点意外丢到窗口上时，直接敲字也能进搜索框。</summary>
    private void OnTextInput(object sender, TextCompositionEventArgs e)
    {
        if (_search.IsKeyboardFocusWithin) return;
        if (string.IsNullOrEmpty(e.Text) || char.IsControl(e.Text[0])) return;
        _search.Text += e.Text;
        _search.CaretIndex = _search.Text.Length;
        _search.Focus();
        e.Handled = true;
    }

    private void BuildCategoryChips()
    {
        foreach (var name in CategoryNames)
        {
            var chip = new Border
            {
                CornerRadius = new CornerRadius(11),
                Padding = new Thickness(11, 4, 11, 5),
                Margin = new Thickness(3, 0, 3, 0),
                Background = Brushes.Transparent,
                Cursor = Cursors.Hand,
                Child = new TextBlock
                {
                    Text = name,
                    FontSize = 11.5,
                    FontFamily = new FontFamily("Microsoft YaHei UI"),
                    Foreground = new SolidColorBrush(Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF))
                }
            };
            chip.MouseEnter += (_, _) =>
            {
                if (_category != name) chip.Background = new SolidColorBrush(Color.FromArgb(0x1A, 0xFF, 0xFF, 0xFF));
            };
            chip.MouseLeave += (_, _) =>
            {
                if (_category != name) chip.Background = Brushes.Transparent;
            };
            chip.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                _category = name;
                UpdateChipStyle();
                ApplyFilter();
            };
            _cats.Children.Add(chip);
        }
        UpdateChipStyle();
    }

    private void UpdateChipStyle()
    {
        for (var i = 0; i < _cats.Children.Count; i++)
        {
            var chip = (Border)_cats.Children[i];
            var text = (TextBlock)chip.Child;
            var selected = CategoryNames[i] == _category;
            chip.Background = new SolidColorBrush(selected
                ? Color.FromArgb(0x2E, 0xFF, 0xFF, 0xFF)
                : Colors.Transparent);
            text.Foreground = new SolidColorBrush(selected
                ? Colors.White
                : Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF));
            text.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
        }
    }

    private void ApplyFilter()
    {
        var keyword = (_search.Text ?? "").Trim();
        _filtered.Clear();
        foreach (var app in _all)
        {
            if (_category != "全部" && app.Category != _category) continue;
            if (keyword.Length > 0 && !MatchKeyword(app.Name, keyword)) continue;
            _filtered.Add(app);
        }
        _page = 0;
        _slide.BeginAnimation(TranslateTransform.XProperty, null);
        _slide.X = 0;
        RebuildPages();
        LoadIconsAsync();
    }

    private static bool MatchKeyword(string name, string keyword)
    {
        if (name.IndexOf(keyword, StringComparison.CurrentCultureIgnoreCase) >= 0) return true;
        // 支持按拼音首字母搜（"wx" → 微信）
        return PinyinInitials(name).Contains(keyword, StringComparison.OrdinalIgnoreCase);
    }

    private static string PinyinInitials(string name)
    {
        var sb = new System.Text.StringBuilder(name.Length);
        foreach (var ch in name)
        {
            if (ch < 0x4E00 || ch > 0x9FA5)
            {
                sb.Append(char.ToLowerInvariant(ch));
                continue;
            }
            try
            {
                sb.Append(PinyinFirst(ch));
            }
            catch
            {
                sb.Append(ch);
            }
        }
        return sb.ToString();
    }

    private static char PinyinFirst(char ch)
    {
        try
        {
            var bytes = System.Text.Encoding.GetEncoding("GB2312").GetBytes(ch.ToString());
            if (bytes.Length < 2) return ch;
            var code = bytes[0] * 256 + bytes[1];
            int[] table =
            {
                0xB0A1, 0xB0C5, 0xB2C1, 0xB4EE, 0xB6EA, 0xB7A2, 0xB8C1, 0xB9FE, 0xBBF7,
                0xBFA6, 0xC0AC, 0xC2E8, 0xC4C3, 0xC5B6, 0xC5BE, 0xC6DA, 0xC8BB, 0xC8F6,
                0xCBFA, 0xCDDA, 0xCEF4, 0xD1B9, 0xD4D1
            };
            const string letters = "ABCDEFGHJKLMNOPQRSTWXYZ";
            for (var i = table.Length - 1; i >= 0; i--)
                if (code >= table[i]) return letters[Math.Min(i, letters.Length - 1)];
            return ch;
        }
        catch
        {
            return ch;
        }
    }

    // ---------------- 分页构建 ----------------

    private void RebuildPages()
    {
        _pages.Children.Clear();
        _dotList.Clear();
        _dots.Children.Clear();
        _slots.Clear();

        _empty.Visibility = _filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _dots.Visibility = _filtered.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        // 搜索时结果少，按结果数收窄列数并整体居中（不然一个结果孤零零挂在左上角）
        var searching = (_search.Text ?? "").Trim().Length > 0;
        var useCols = searching ? Math.Clamp(_filtered.Count, 1, Cols) : Cols;

        var perPage = useCols * Rows;
        var pageCount = Math.Max(1, (_filtered.Count + perPage - 1) / perPage);
        var gridW = useCols * CellW;
        var gridH = Rows * CellH;
        var startX = Math.Max(30, (_pageW - gridW) / 2);
        var startY = Math.Max(6, (_viewportH - gridH) * 0.42);

        for (var p = 0; p < pageCount; p++)
        {
            var pageCanvas = new Canvas
            {
                Width = _pageW,
                Height = _viewportH,
                Background = Brushes.Transparent
            };
            Canvas.SetLeft(pageCanvas, p * _pageW);
            _pages.Children.Add(pageCanvas);

            for (var slot = 0; slot < perPage; slot++)
            {
                var idx = p * perPage + slot;
                if (idx >= _filtered.Count) break;
                var app = _filtered[idx];
                var col = slot % useCols;
                var row = slot / useCols;

                var image = new Image
                {
                    Width = IconSize,
                    Height = IconSize,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    RenderTransformOrigin = new Point(0.5, 0.5)
                };
                var iconScale = new ScaleTransform(1, 1);
                image.RenderTransform = iconScale;
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);

                if (app.Icon != null) image.Source = app.Icon;

                var label = new TextBlock
                {
                    Text = app.Name,
                    FontSize = 12.5,
                    FontFamily = new FontFamily("Microsoft YaHei UI"),
                    Foreground = new SolidColorBrush(Color.FromArgb(0xF5, 0xFF, 0xFF, 0xFF)),
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    LineHeight = 17,
                    LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                    MaxHeight = 36,
                    Width = CellW - 14,
                    Margin = new Thickness(0, 8, 0, 0)
                };

                // 名字要压在模糊背景上，用一层深色描字垫底（比 DropShadowEffect 便宜得多）
                var labelShadow = new TextBlock
                {
                    Text = app.Name,
                    FontSize = 12.5,
                    FontFamily = label.FontFamily,
                    Foreground = new SolidColorBrush(Color.FromArgb(0x99, 0x00, 0x00, 0x00)),
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    LineHeight = 17,
                    LineStackingStrategy = LineStackingStrategy.BlockLineHeight,
                    MaxHeight = 36,
                    Width = CellW - 14,
                    Margin = new Thickness(0, 9, 0, 0)
                };

                var labelHost = new Grid();
                labelHost.Children.Add(labelShadow);
                labelHost.Children.Add(label);

                var stack = new StackPanel
                {
                    Width = CellW,
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                stack.Children.Add(image);
                stack.Children.Add(labelHost);

                var cell = new Button
                {
                    Width = CellW,
                    Height = CellH,
                    Background = Brushes.Transparent,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(0),
                    Cursor = Cursors.Hand,
                    Focusable = false,
                    Content = stack,
                    Template = IconButtonTemplate,
                    HorizontalContentAlignment = HorizontalAlignment.Center,
                    VerticalContentAlignment = VerticalAlignment.Center
                };

                // 让自动化脚本/读屏能按应用名找到图标
                AutomationProperties.SetName(cell, app.Name);

                // 只缩放图标本身，不动 cell 的盒子：缩放盒子会让鼠标在按下瞬间"跑出"元素，
                // Up 事件收不到，表现就是点了没反应。
                cell.MouseEnter += (_, _) => AnimateScale(iconScale, 1.06, 130);
                cell.MouseLeave += (_, _) => AnimateScale(iconScale, 1.0, 160);
                cell.PreviewMouseLeftButtonDown += (_, _) => AnimateScale(iconScale, 0.9, 70);
                cell.Click += (_, _) =>
                {
                    AnimateScale(iconScale, cell.IsMouseOver ? 1.06 : 1.0, 170);
                    Launch(app);
                };

                Canvas.SetLeft(cell, startX + col * CellW);
                Canvas.SetTop(cell, startY + row * CellH);
                pageCanvas.Children.Add(cell);
                _slots.Add((image, app));
            }

            var dot = new Border
            {
                Width = 7,
                Height = 7,
                CornerRadius = new CornerRadius(3.5),
                Margin = new Thickness(4.5, 0, 4.5, 0),
                Background = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF))
            };
            _dots.Children.Add(dot);
            _dotList.Add(dot);
        }
        UpdateDots();

        var slots = _slots.Count;
        var pages = pageCount;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            RunLog.AppendFly($"launchpad: grid slots={slots} pages={pages} viewH={RunLog.F(_viewportH)} " +
                             $"actual={RunLog.F(_viewport.ActualHeight)}x{RunLog.F(_viewport.ActualWidth)} " +
                             $"start={RunLog.F(startX)},{RunLog.F(startY)} pageW={RunLog.F(_pageW)} " +
                             $"win={RunLog.F(Width)}x{RunLog.F(Height)} dpi={RunLog.F(_dpi)}");
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    private static void AnimateScale(ScaleTransform scale, double to, int ms)
    {
        var anim = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, anim);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, anim);
    }

    private void UpdateDots()
    {
        for (var i = 0; i < _dotList.Count; i++)
        {
            var active = i == _page;
            _dotList[i].Background = new SolidColorBrush(active
                ? Colors.White
                : Color.FromArgb(0x38, 0xFF, 0xFF, 0xFF));
        }
    }

    private void GoToPage(int page)
    {
        if (_dotList.Count == 0) return;
        _page = Math.Clamp(page, 0, _dotList.Count - 1);
        var anim = new DoubleAnimation(-_page * _pageW, TimeSpan.FromMilliseconds(300))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        _slide.BeginAnimation(TranslateTransform.XProperty, anim);
        UpdateDots();
    }

    // ---------------- 图标加载 ----------------

    private void LoadIconsAsync()
    {
        var version = ++_loadVersion;
        var slots = _slots.Where(s => s.Img.Source == null).ToList();
        if (slots.Count == 0) return;

        Task.Run(() =>
        {
            var results = new (Image Img, AppItem App, ImageSource? Icon)[slots.Count];
            // 4 路并行：串行取 60 多个 shell 图标要 1 秒多，打开时会明显"空一下"
            Parallel.For(0, slots.Count, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
            {
                var (img, app) = slots[i];
                var key = app.Exe ?? app.Path;
                ImageSource? icon = null;
                try
                {
                    lock (CacheLock)
                    {
                        if (!IconCache.TryGetValue(key, out icon))
                        {
                            icon = Shortcuts.IconForPath(key);
                            if (icon != null && IsBlankIcon(icon)) icon = null;
                            IconCache[key] = icon;
                        }
                    }
                }
                catch (Exception ex)
                {
                    RunLog.AppendFly($"launchpad: icon fail {app.Name} {ex.Message}");
                }
                results[i] = (img, app, icon);
            });

            if (version != _loadVersion) return;
            // 一次性批量贴图：逐个 BeginInvoke 的话，4K 全屏每贴一个就触发一次整窗重绘，
            // 几十个图标会把渲染线程排到几秒之后（表现就是"只画出前十几个"）。
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (version != _loadVersion) return;
                var ok = 0;
                foreach (var (img, app, icon) in results)
                {
                    if (img == null) continue;
                    try
                    {
                        var src = icon ?? LetterIcon(app.Name, 256);
                        app.Icon = src;
                        img.Source = src;
                        ok++;
                    }
                    catch (Exception ex)
                    {
                        RunLog.AppendFly($"launchpad: icon apply fail {app.Name} {ex.Message}");
                    }
                }
                RunLog.AppendFly($"launchpad: icons loaded={ok}");
            }), System.Windows.Threading.DispatcherPriority.Normal);
        });
    }

    /// <summary>Dock 起来后先在后台把图标全提取一遍，等用户点启动台时直接命中缓存（秒开）。</summary>
    public static void Prewarm(IEnumerable<(string Name, string Path, string? Exe)> apps)
    {
        var keys = apps.Select(a => a.Exe ?? a.Path)
            .Where(k => !string.IsNullOrEmpty(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (keys.Count == 0) return;

        Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            Parallel.ForEach(keys, new ParallelOptions { MaxDegreeOfParallelism = 4 }, key =>
            {
                lock (CacheLock)
                {
                    if (IconCache.ContainsKey(key!)) return;
                }
                ImageSource? icon = null;
                try
                {
                    icon = Shortcuts.IconForPath(key!);
                    if (icon != null && IsBlankIcon(icon)) icon = null;
                }
                catch { /* 单个失败不影响其它 */ }
                lock (CacheLock) IconCache[key!] = icon;
            });
            RunLog.AppendFly($"launchpad: prewarm {keys.Count} icons in {sw.ElapsedMilliseconds}ms");
        });
    }

    /// <summary>白纸图标（没有图标资源的 exe）判定：几乎全白视为无效。</summary>
    private static bool IsBlankIcon(ImageSource source)
    {
        try
        {
            if (source is not BitmapSource bmp) return true;
            var conv = new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
            conv.Freeze();
            var w = conv.PixelWidth;
            var h = conv.PixelHeight;
            if (w < 4 || h < 4) return true;
            var stride = w * 4;
            var px = new byte[stride * h];
            conv.CopyPixels(px, stride, 0);

            var white = 0;
            var total = 0;
            var stepX = Math.Max(1, w / 28);
            var stepY = Math.Max(1, h / 28);
            for (var y = 0; y < h; y += stepY)
            {
                for (var x = 0; x < w; x += stepX)
                {
                    var i = y * stride + x * 4;
                    if (px[i + 3] < 24) continue;
                    total++;
                    if (px[i] > 232 && px[i + 1] > 232 && px[i + 2] > 232) white++;
                }
            }
            return total > 0 && white >= total * 0.9;
        }
        catch
        {
            return true;
        }
    }

    private static readonly Color[] LetterPalette =
    {
        Color.FromRgb(0x5B, 0x8D, 0xEF), Color.FromRgb(0x34, 0xC7, 0x79),
        Color.FromRgb(0xF2, 0x9D, 0x38), Color.FromRgb(0xEB, 0x57, 0x5F),
        Color.FromRgb(0x9B, 0x5D, 0xE5), Color.FromRgb(0x00, 0xB8, 0xD9),
        Color.FromRgb(0xE0, 0x6C, 0xA8), Color.FromRgb(0x6D, 0x7C, 0x8C)
    };

    /// <summary>没图标的 exe 用首字母色块顶上，比一堆白纸好看，也更容易认。</summary>
    private static ImageSource LetterIcon(string name, int px)
    {
        var initial = string.IsNullOrWhiteSpace(name) ? "?" : name.Trim()[..1].ToUpperInvariant();
        var baseColor = LetterPalette[Math.Abs(name.GetHashCode(StringComparison.Ordinal)) % LetterPalette.Length];

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var rect = new Rect(px * 0.04, px * 0.04, px * 0.92, px * 0.92);
            var brush = new LinearGradientBrush(Lighten(baseColor, 0.16), Darken(baseColor, 0.18), 90);
            dc.DrawRoundedRectangle(brush, null, rect, px * 0.225, px * 0.225);

            var ft = new FormattedText(initial, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                px * 0.44, Brushes.White, 1.0);
            dc.DrawText(ft, new Point((px - ft.Width) / 2, (px - ft.Height) / 2 - px * 0.015));
        }
        var rtb = new RenderTargetBitmap(px, px, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private static Color Lighten(Color c, double amount) => Color.FromRgb(
        (byte)Math.Min(255, c.R + (255 - c.R) * amount),
        (byte)Math.Min(255, c.G + (255 - c.G) * amount),
        (byte)Math.Min(255, c.B + (255 - c.B) * amount));

    private static Color Darken(Color c, double amount) => Color.FromRgb(
        (byte)(c.R * (1 - amount)), (byte)(c.G * (1 - amount)), (byte)(c.B * (1 - amount)));

    private void Launch(AppItem app)
    {
        // 交给 Dock 处理：已运行 → 把窗口提到前台（最小化的做还原动画）；未运行 → 启动并在 Dock 上弹跳
        try
        {
            _launch(app.Name, app.Exe, app.Path);
            RunLog.AppendFly($"launchpad: launch {app.Name}");
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"launchpad: start failed {app.Name} {ex.Message}");
        }
        CloseAnimated();
    }

    // ---------------- Win32 ----------------

    private const uint SWP_NOZORDER = 0x0004;
    private const uint SWP_NOACTIVATE = 0x0010;

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    // ---------------- 分类 ----------------

    /// <summary>按名称/路径关键词粗略归类（macOS Launchpad 的文件夹替代）。</summary>
    private static string Classify(string name, string? exe)
    {
        var s = (name + " " + (exe ?? "")).ToLowerInvariant();
        if (Match(s, "bilibili", "哔哩", "iqiyi", "爱奇艺", "youku", "优酷", "music", "音乐", "网易云",
                "spotify", "vlc", "potplayer", "mpc", "视频", "播放", "netflix", "youtube", "腾讯视频", "qq影音"))
            return "影音";
        if (Match(s, "word", "excel", "powerpoint", "office", "wps", "微信", "wechat", "qq", "钉钉",
                "dingtalk", "飞书", "lark", "outlook", "mail", "邮件", "便签", "日历", "calendar",
                "pdf", "acrobat", "笔记", "会议", "zoom", "teams"))
            return "办公";
        if (Match(s, "code", "visualstudio", "devenv", "pycharm", "idea", "webstorm", "goland",
                "node", "npm", "git", "postman", "dbeaver", "navicat", "xshell", "putty",
                "terminal", "powershell", "cmd", "claude", "minicode", "docker", "python", "java", "dotnet"))
            return "开发";
        if (Match(s, "steam", "epic", "game", "游戏", "wegame", "英雄联盟", "lol"))
            return "游戏";
        if (Match(s, "rar", "7-zip", "zip", "everything", "截图", "snip", "计算器", "calc", "设置",
                "settings", "控制面板", "control", "画图", "paint", "照片", "photos", "相机", "camera",
                "任务管理器", "taskmgr", "资源管理器", "explorer", "迅雷", "thunder", "flclash", "clash",
                "v2ray", "代理", "vpn", "defender", "驱动", "driver", "网盘", "百度", "夸克"))
            return "工具";
        return "其他";
    }

    private static bool Match(string s, params string[] keys)
    {
        foreach (var k in keys)
            if (s.Contains(k)) return true;
        return false;
    }
}
