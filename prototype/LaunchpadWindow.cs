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

    /// <summary>
    /// 图标按钮模板：完全透明，只放内容，避免默认 Button 的灰底/hover 样式。
    /// 注意：FrameworkTemplate 有线程亲和性，不能放进静态字段初始化器——Dock 启动 4 秒后会在
    /// 后台线程调 Prewarm()，静态构造会被那个线程抢先，模板就归后台线程所有；UI 线程一
    /// SetValue(Template) 触发 Seal() 就抛 InvalidOperationException（整个网格建不出来）。
    /// 所以延迟到 UI 线程真的要用时（RebuildPages）再建。
    /// </summary>
    private static ControlTemplate? _iconButtonTemplate;
    private static ControlTemplate IconButtonTemplate => _iconButtonTemplate ??= BuildIconButtonTemplate();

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
    private readonly TranslateTransform _topSlide = new(0, 0);
    private readonly Grid _bottom = new();
    private readonly Border _scrim;
    private readonly List<Border> _dotList = new();
    private readonly List<(Image Img, AppItem App)> _slots = new();
    private readonly Dictionary<Canvas, bool> _pageBuilt = new();
    private int _useCols = Cols;
    private int _perPage = Cols * Rows;
    private double _gridStartX;
    private double _gridStartY;
    private readonly Func<string, string?, string, bool> _launch;
    private readonly Action<string, string?, string> _hide;
    // 图标本体已收敛到 Shortcuts.SharedIconCache（Dock/启动台/顶栏共用一份，不再各存一份 256px）。
    // 这里只留"被判为白纸图标"的 key 集合：共享缓存存的是原图，启动台要按自己的标准把白纸图标换成字母图标。
    // 只存字符串，几乎不占内存。
    private static readonly HashSet<string> BlankIconKeys = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object CacheLock = new();

    private double _dpi = 1;
    /// <summary>上一次抓屏各阶段耗时（stretch / wrap / blur），只用于日志。</summary>
    private static string LastCaptureStages = "-";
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
    /// <summary>应用列表变过（Dock 侧新装/卸载）→ 下次打开必须重建网格。</summary>
    private bool _appsDirty;

    /// <summary>刚打开的 400ms 内不响应"点空白关闭"：打开它的那次点击，抬起(Up)会落在新窗口上。</summary>
    private bool JustOpened => Environment.TickCount64 - _openedTick < 400;

    public LaunchpadWindow(IEnumerable<(string Name, string Path, string? Exe)> apps,
        Func<string, string?, string, bool> launch,
        Action<string, string?, string> hide)
    {
        _launch = launch;
        _hide = hide;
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
        // 背景是把 1/6 的小图放大铺满：必须用 Linear（双线性）。HighQuality(Fant)
        // 在大倍率放大下每帧每像素要采几十个点，4K 全屏会把打开动画拖到 45fps 左右。
        RenderOptions.SetBitmapScalingMode(_backdrop, BitmapScalingMode.Linear);
        _root.Children.Add(_backdrop);

        // 点空白背景 = 退出（Mac 的行为）；内容区都在它上层，不会被它抢走点击
        _scrim = new Border
        {
            Background = new LinearGradientBrush(
                Color.FromArgb(0x52, 0x00, 0x00, 0x00),
                Color.FromArgb(0x74, 0x00, 0x00, 0x08), 90)
        };
        _scrim.MouseLeftButtonDown += (_, _) =>
        {
            if (JustOpened) return;
            CloseAnimated();
        };
        _root.Children.Add(_scrim);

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
            Background = Brushes.Transparent,
            RenderTransform = _topSlide,      // 入场时从上方滑下来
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
            if (_placeholder == null) return;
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

        _bottom.Children.Add(_empty);
        _bottom.Children.Add(_dots);
        content.Children.Add(_bottom);
        Grid.SetRow(_bottom, 2);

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
    private bool _hwndReady;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (_hwndReady) return;      // 窗口复用：尺寸/DPI/背景只在第一次建 hwnd 时算一次
        _hwndReady = true;
        var hwnd = new WindowInteropHelper(this).Handle;
        Native.MakeToolWindow(hwnd);     // 启动台不进任务视图/Alt+Tab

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

        // 背景：优先用 Dock 空闲时后台抓好的模糊图（命中就 0ms）；
        // 没有缓存才同步抓一次（4K 上要 120ms，这正是"点下去先愣一下"的来源之一）。
        var swBg = Stopwatch.StartNew();
        var bg = TakeBackdrop(rc.Left, rc.Top, rc.Width, rc.Height);
        var bgFromCache = bg != null;
        if (bg == null)
        {
            bg = CaptureDesktopBlurred(rc.Left, rc.Top, rc.Width, rc.Height);
            StoreBackdrop(rc.Left, rc.Top, rc.Width, rc.Height, bg);   // 顺手留给下次
        }
        swBg.Stop();
        if (bg != null) _backdrop.Source = bg;

        RunLog.AppendFly($"launchpad: rect px={rc.Left},{rc.Top} {rc.Width}x{rc.Height} " +
                         $"dpi={RunLog.F(dpi)} dip={RunLog.F(Width)}x{RunLog.F(Height)} " +
                         $"bg={(bg != null ? (bgFromCache ? "cache" : "live") : "none")} " +
                         $"capture={swBg.ElapsedMilliseconds}ms [{LastCaptureStages}]");

        var swBuild = Stopwatch.StartNew();
        ApplyFilter();
        RunLog.AppendFly($"launchpad: build {swBuild.ElapsedMilliseconds}ms");
    }

    // ---------------- 背景缓存 ----------------
    //
    // 从屏幕 DC 读回 4K 再缩到 1/6，实测 StretchBlt 要 76–82ms、三次 box blur 38–46ms，
    // 合计 120ms。放在"点开启动台"这条路径上，就是点下去先愣一下再开始淡入。
    // 所以在 Dock 空闲、屏幕上是干净桌面时先在后台抓好一张，打开时直接命中。

    private static readonly Dictionary<string, (ImageSource? Img, long At)> BackdropCache = new();
    private static readonly object BackdropLock = new();
    private static bool _backdropBusy;

    private static string BackdropKey(int x, int y, int w, int h) => $"{x},{y},{w}x{h}";

    /// <summary>在后台抓一块屏幕的模糊背景存起来（只该在屏幕上是桌面时调用）。</summary>
    public static void PrewarmBackdrop(int x, int y, int w, int h)
    {
        var key = BackdropKey(x, y, w, h);
        lock (BackdropLock)
        {
            if (_backdropBusy) return;
            _backdropBusy = true;
        }

        Task.Run(() =>
        {
            try
            {
                var sw = Stopwatch.StartNew();
                var img = CaptureDesktopBlurred(x, y, w, h);
                StoreBackdrop(x,y,w,h,img);
                RunLog.AppendFly($"launchpad: backdrop {(img != null ? "ok" : "fail")} {key} " +
                                 $"{sw.ElapsedMilliseconds}ms [{LastCaptureStages}]");
            }
            catch (Exception ex)
            {
                RunLog.AppendFly($"launchpad: backdrop fail {ex.GetType().Name}");
            }
            finally
            {
                lock (BackdropLock) _backdropBusy = false;
            }
        });
    }

    private static ImageSource? TakeBackdrop(int x, int y, int w, int h)
    {
        lock (BackdropLock)
            return BackdropCache.TryGetValue(BackdropKey(x, y, w, h), out var hit) ? hit.Img : null;
    }

    private static void StoreBackdrop(int x, int y, int w, int h, ImageSource? img)
    {
        if (img == null) return;
        lock (BackdropLock)
        {
            BackdropCache[BackdropKey(x, y, w, h)] = (img, Environment.TickCount64);
            if (BackdropCache.Count > 4) BackdropCache.Remove(BackdropCache.MinBy(p => p.Value.At).Key);
        }
    }

    /// <summary>启动台关掉之后屏幕回到桌面，等它重绘完再抓一张新的给下次用。</summary>
    private void PrewarmBackdropAfterClose()
    {
        if (_pxW <= 0 || _pxH <= 0) return;
        var (x, y, w, h) = ((int)_pxX, (int)_pxY, (int)_pxW, (int)_pxH);
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(220) };
        t.Tick += (_, _) =>
        {
            t.Stop();
            PrewarmBackdrop(x, y, w, h);
        };
        t.Start();
    }

    /// <summary>
    /// 抓当前桌面 → 模糊。关键：用 StretchBlt 一次缩到 1/6 再抓回来，
    /// 传输量从 4K 的 33MB 降到 ~0.9MB（原来"全屏 BitBlt + 托管里降采样"要在 UI 线程冻 190ms）。
    /// </summary>
    private static ImageSource? CaptureDesktopBlurred(int x, int y, int w, int h)
    {
        const int factor = 6;
        var dw = Math.Max(16, w / factor);
        var dh = Math.Max(16, h / factor);

        var screen = Native.GetDC(IntPtr.Zero);
        if (screen == IntPtr.Zero) return null;
        var mem = Native.CreateCompatibleDC(screen);
        var bmp = Native.CreateCompatibleBitmap(screen, dw, dh);
        if (bmp == IntPtr.Zero)
        {
            Native.DeleteDC(mem);
            Native.ReleaseDC(IntPtr.Zero, screen);
            return null;
        }

        var old = Native.SelectObject(mem, bmp);
        try
        {
            var stages = Stopwatch.StartNew();
            Native.SetStretchBltMode(mem, Native.COLORONCOLOR);
            if (!Native.StretchBlt(mem, 0, 0, dw, dh, screen, x, y, w, h, Native.SRCCOPY | 0x40000000))
                return null;
            var tStretch = stages.ElapsedMilliseconds;
            stages.Restart();
            var src = Imaging.CreateBitmapSourceFromHBitmap(bmp, IntPtr.Zero, Int32Rect.Empty,
                BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            var tWrap = stages.ElapsedMilliseconds;
            stages.Restart();
            var result = Blur(src);
            LastCaptureStages = $"stretch={tStretch}ms wrap={tWrap}ms blur={stages.ElapsedMilliseconds}ms";
            return result;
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

    private static ImageSource? Blur(BitmapSource src)
    {
        var w = src.PixelWidth;
        var h = src.PixelHeight;
        var conv = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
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

    /// <summary>
    /// 动画档位（A/B 用，MACDOCK_LP_ANIM=full|light|off）：
    ///   full  —— 背景淡入 + 顶栏滑入 + 网格 1.09→1 缩放淡入（挂 BitmapCache）+ 圆点淡入
    ///   light —— 背景直接到位，网格只做 1.05→1 的小幅缩放 + 短淡入，不挂 BitmapCache
    ///   off   —— 全部关掉
    /// 实测 4K 全屏下 full 会把帧间隔从 16.9ms 拉到 23ms（三分之一帧超 20ms），
    /// 所以默认走 light：视觉上仍然是"图标从大到小落位"，但每帧只动一小块像素。
    /// </summary>
    private static readonly string AnimMode =
        (Environment.GetEnvironmentVariable("MACDOCK_LP_ANIM") ?? "light").ToLowerInvariant();

    public void ShowAnimated()
    {
        _closing = false;
        _openedTick = Environment.TickCount64;

        // 复用窗口时（第二次以后打开）先把背景换成当前桌面缓存的那张，再回到干净状态。
        // 关键：搜索为空、分类是"全部"、应用列表没变时不动网格——元素没重建，
        // WPF 的渲染缓存还能直接用，首帧不用把一屏图标重新光栅化一遍。
        if (_hwndReady)
        {
            RefreshBackdrop();
            if (_search.Text.Length > 0)
            {
                _search.Text = "";                       // TextChanged → ApplyFilter
            }
            else if (_appsDirty || _category != "全部" || _page != 0)
            {
                if (_category != "全部")
                {
                    _category = "全部";
                    UpdateChipStyle();
                }
                ApplyFilter();
            }
            else
            {
                _slide.BeginAnimation(TranslateTransform.XProperty, null);
                _slide.X = 0;
                UpdateDots();
            }
        }

        var swShow = Stopwatch.StartNew();
        Show();
        swShow.Stop();
        RunLog.AppendFly($"launchpad: show() {swShow.ElapsedMilliseconds}ms reuse={_hwndReady}");
        StartFrameProbe("open");
        Topmost = true;
        Activate();
        try { Native.SetForegroundWindow(new WindowInteropHelper(this).Handle); } catch { }

        PlayOpenAnimation();
        FocusSearch();
    }

    // ---------------- 入场 / 退场动画 ----------------
    //
    // 以前这里只有一段 140ms 的整屏淡入，缩放被 AnimateZoom=false 关掉了：
    // 4K 全屏下对整棵内容树做非整数缩放，每帧都要把 3840×2160 重新光栅化一遍，
    // 实测把动画压到 ~50fps、三分之一帧超 20ms。
    //
    // 现在的做法：动画期间给图标网格挂 BitmapCache —— 缩放/淡入只对一张缓存位图做变换，
    // 不再逐帧重光栅化；动画播完立刻把缓存摘掉（那张位图 4K 下约 28MB，不能长期占着）。
    // 分四层错峰入场，对齐 macOS 启动台"图标从大到小落位"的观感。

    private static DoubleAnimation MakeDouble(double from, double to, int ms, int delayMs, EasingMode mode) =>
        new(from, to, TimeSpan.FromMilliseconds(ms))
        {
            BeginTime = TimeSpan.FromMilliseconds(delayMs),
            EasingFunction = new CubicEase { EasingMode = mode },
        };

    /// <summary>摘掉所有层上的动画（上次退场可能还没播完就又被打开了）。</summary>
    private void KillAnimations()
    {
        _backdrop.BeginAnimation(OpacityProperty, null);
        _scrim.BeginAnimation(OpacityProperty, null);
        _topPanel.BeginAnimation(OpacityProperty, null);
        _topSlide.BeginAnimation(TranslateTransform.YProperty, null);
        _viewport.BeginAnimation(OpacityProperty, null);
        _enter.BeginAnimation(ScaleTransform.ScaleXProperty, null);
        _enter.BeginAnimation(ScaleTransform.ScaleYProperty, null);
        _bottom.BeginAnimation(OpacityProperty, null);
        _viewport.CacheMode = null;
    }

    private void PlayOpenAnimation()
    {
        KillAnimations();

        if (AnimMode == "off")
        {
            SnapToRest();
            return;
        }

        var full = AnimMode == "full";

        // 1) 背景（模糊桌面）+ 压暗层。
        //    light 档直接到位：4K 下两层全屏 opacity 动画 = 每帧两次 3840×2160 合成，
        //    实测光这一项就把帧间隔从 16.9ms 拉到 23ms。模糊桌面"瞬间出现"观感上也不突兀。
        if (full)
        {
            _backdrop.Opacity = 0;
            _backdrop.BeginAnimation(OpacityProperty, MakeDouble(0, 1, 200, 0, EasingMode.EaseOut));
            _scrim.Opacity = 0;
            _scrim.BeginAnimation(OpacityProperty, MakeDouble(0, 1, 200, 0, EasingMode.EaseOut));
        }
        else
        {
            _backdrop.Opacity = 1;
            _scrim.Opacity = 1;
        }

        // 2) 顶栏（搜索框 + 分类）从上方滑下来 —— 区域小，滑入很便宜
        _topPanel.Opacity = 0;
        _topSlide.Y = -16;
        _topPanel.BeginAnimation(OpacityProperty, MakeDouble(0, 1, 220, 60, EasingMode.EaseOut));
        _topSlide.BeginAnimation(TranslateTransform.YProperty, MakeDouble(-16, 0, 280, 60, EasingMode.EaseOut));

        // 3) 图标网格：从大到小"落位"（macOS 启动台的观感）
        var from = full ? 1.09 : 1.05;
        var zoomMs = full ? 340 : 260;
        if (full) _viewport.CacheMode = new BitmapCache { RenderAtScale = 1.0, SnapsToDevicePixels = false };
        _viewport.Opacity = 0;
        _enter.ScaleX = _enter.ScaleY = from;
        _viewport.BeginAnimation(OpacityProperty, MakeDouble(0, 1, full ? 230 : 170, 30, EasingMode.EaseOut));
        var zoomX = MakeDouble(from, 1, zoomMs, 30, EasingMode.EaseOut);
        if (full) zoomX.Completed += (_, _) => _viewport.CacheMode = null;   // 播完立刻摘掉缓存
        _enter.BeginAnimation(ScaleTransform.ScaleXProperty, zoomX);
        // 同一个动画实例不能同时挂在两个属性上，必须各建一个
        _enter.BeginAnimation(ScaleTransform.ScaleYProperty, MakeDouble(from, 1, zoomMs, 30, EasingMode.EaseOut));

        // 4) 底部页面圆点最后出
        _bottom.Opacity = 0;
        _bottom.BeginAnimation(OpacityProperty, MakeDouble(0, 1, 200, 150, EasingMode.EaseOut));
    }

    /// <summary>把所有层直接摆到"已打开"的静止状态（关动画时用，也是退场动画播完的收尾）。</summary>
    private void SnapToRest()
    {
        _backdrop.Opacity = 1;
        _scrim.Opacity = 1;
        _topPanel.Opacity = 1;
        _topSlide.Y = 0;
        _viewport.Opacity = 1;
        _enter.ScaleX = _enter.ScaleY = 1;
        _bottom.Opacity = 1;
    }

    /// <summary>
    /// 打开动画期间的帧间隔采样：诊断"打开有点卡"用。
    /// 每帧贴一次时间戳，跑满 durationMs 后把最大/95 分位帧间隔写进 fly.log。
    /// </summary>
    private void StartFrameProbe(string tag, int durationMs = 1100)
    {
        var start = Stopwatch.GetTimestamp();
        var last = start;
        var gaps = new List<double>(128);
        EventHandler? onFrame = null;
        onFrame = (_, _) =>
        {
            var now = Stopwatch.GetTimestamp();
            gaps.Add((now - last) * 1000.0 / Stopwatch.Frequency);
            last = now;
            var elapsed = (now - start) * 1000.0 / Stopwatch.Frequency;
            if (elapsed < durationMs) return;
            CompositionTarget.Rendering -= onFrame;
            if (gaps.Count < 3) return;
            var sorted = gaps.OrderBy(g => g).ToList();
            var p95 = sorted[Math.Min(sorted.Count - 1, (int)(sorted.Count * 0.95))];
            var slow = gaps.Count(g => g > 20);
            RunLog.AppendFly($"launchpad: frames[{tag}] n={sorted.Count} max={RunLog.F(sorted[^1])}ms " +
                             $"p95={RunLog.F(p95)}ms avg={RunLog.F(gaps.Average())}ms over20={slow} " +
                             $"span={RunLog.F(elapsed)}ms tier={RenderCapability.Tier >> 16} anim={AnimMode}");
        };
        CompositionTarget.Rendering += onFrame;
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

    /// <summary>复用窗口时重新取当前显示器的模糊背景（Dock 空闲时已抓好，命中 0ms）。</summary>
    private void RefreshBackdrop()
    {
        if (_pxW <= 0 || _pxH <= 0) return;
        var bg = TakeBackdrop((int)_pxX, (int)_pxY, (int)_pxW, (int)_pxH);
        if (bg != null) _backdrop.Source = bg;
    }

    /// <summary>窗口复用：Dock 侧的应用列表变了（新装/卸载、缓存过期）时换掉条目。</summary>
    public void UpdateApps(IEnumerable<(string Name, string Path, string? Exe)> apps)
    {
        _all.Clear();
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
        _appsDirty = true;      // 下次打开重建网格
    }

    /// <summary>
    /// 预热：只建 hwnd 和整棵视觉树，不显示窗口（EnsureHandle 不 Show，用户看不到任何东西）。
    /// 首次打开那 250ms 的固定成本（建 hwnd、算显示器/DPI、建网格）就在这里提前付掉。
    /// </summary>
    public void PrewarmHandle()
    {
        if (_hwndReady) return;
        try
        {
            var sw = Stopwatch.StartNew();
            new WindowInteropHelper(this).EnsureHandle();
            RunLog.AppendFly($"launchpad: prewarm handle {sw.ElapsedMilliseconds}ms built={_hwndReady}");
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"launchpad: prewarm handle fail {ex.GetType().Name}: {ex.Message}");
        }
    }

    public void CloseAnimated()
    {
        if (_closing) return;
        _closing = true;

        // 退场和入场对称：图标网格略微放大并淡出（"吸回去"），背景/压暗层同时淡出。
        // 只做 170ms：全屏 opacity 每多播一帧就多一次 4K 合成。
        var finished = false;
        void Finish()
        {
            if (finished) return;
            finished = true;
            // 隐藏而不是销毁：4K 全屏窗口的渲染表面、整棵图标网格都留着，
            // 下次打开只剩一次 Show + 入场动画（实测重建窗口这条路首帧要 130ms 以上）。
            try { Hide(); } catch { /* 已隐藏 */ }
            KillAnimations();
            SnapToRest();
            RunLog.AppendFly("launchpad: hidden");
            // 窗口没了、桌面重新露出来：趁这会儿抓好下一次要用的模糊背景
            PrewarmBackdropAfterClose();
        }

        if (AnimMode == "off")
        {
            Finish();
            return;
        }

        var full = AnimMode == "full";
        if (full) _viewport.CacheMode = new BitmapCache { RenderAtScale = 1.0, SnapsToDevicePixels = false };
        var outMs = full ? 170 : 140;
        var gridOut = MakeDouble(1, 0, outMs, 0, EasingMode.EaseIn);
        gridOut.Completed += (_, _) => Finish();
        _viewport.BeginAnimation(OpacityProperty, gridOut);
        _enter.BeginAnimation(ScaleTransform.ScaleXProperty, MakeDouble(1, 1.05, outMs, 0, EasingMode.EaseIn));
        _enter.BeginAnimation(ScaleTransform.ScaleYProperty, MakeDouble(1, 1.05, outMs, 0, EasingMode.EaseIn));
        _topPanel.BeginAnimation(OpacityProperty, MakeDouble(1, 0, 120, 0, EasingMode.EaseIn));
        _bottom.BeginAnimation(OpacityProperty, MakeDouble(1, 0, 110, 0, EasingMode.EaseIn));
        if (full)
        {
            _backdrop.BeginAnimation(OpacityProperty, MakeDouble(1, 0, outMs, 0, EasingMode.EaseIn));
            _scrim.BeginAnimation(OpacityProperty, MakeDouble(1, 0, outMs, 0, EasingMode.EaseIn));
        }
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
        else if (e.Key == Key.Enter && _filtered.Count > 0)
        {
            // 搜索框有焦点时回车也要启动第一项：FocusSearch 让焦点永远在搜索框上，
            // 以前的 !searchFocused 条件等于"回车永远不启动"——搜到应用按回车没反应。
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
        _appsDirty = false;
        RebuildPages();
        LoadIconsAsync();
    }

    private static bool MatchKeyword(string name, string keyword)
    {
        if (name.IndexOf(keyword, StringComparison.CurrentCultureIgnoreCase) >= 0) return true;
        // 支持按拼音首字母搜（"wx" → 微信）
        return PinyinInitials(name).Contains(keyword, StringComparison.OrdinalIgnoreCase);
    }

    internal static string PinyinInitials(string name)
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

    private static readonly int[] InitialCuts =
            {
                0xB0A1, 0xB0C5, 0xB2C1, 0xB4EE, 0xB6EA, 0xB7A2, 0xB8C1, 0xB9FE, 0xBBF7,
                0xBFA6, 0xC0AC, 0xC2E8, 0xC4C3, 0xC5B6, 0xC5BE, 0xC6DA, 0xC8BB, 0xC8F6,
                0xCBFA, 0xCDDA, 0xCEF4, 0xD1B9, 0xD4D1
            };
    private static char PinyinFirst(char ch)
    {
        try
        {
            var bytes = System.Text.Encoding.GetEncoding("GB2312").GetBytes(ch.ToString());
            if (bytes.Length < 2) return ch;
            var code = bytes[0] * 256 + bytes[1];
            var table=InitialCuts;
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
        _pageBuilt.Clear();
        _dotList.Clear();
        _dots.Children.Clear();
        _slots.Clear();

        _empty.Visibility = _filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        _dots.Visibility = _filtered.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        // 搜索时结果少，按结果数收窄列数并整体居中（不然一个结果孤零零挂在左上角）
        var searching = (_search.Text ?? "").Trim().Length > 0;
        _useCols = searching ? Math.Clamp(_filtered.Count, 1, Cols) : Cols;

        _perPage = _useCols * Rows;
        var pageCount = Math.Max(1, (_filtered.Count + _perPage - 1) / _perPage);
        var gridW = _useCols * CellW;
        var gridH = Rows * CellH;
        _gridStartX = Math.Max(30, (_pageW - gridW) / 2);
        _gridStartY = Math.Max(6, (_viewportH - gridH) * 0.42);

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
            _pageBuilt[pageCanvas] = false;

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

        // 只先建当前页：4K 下每个 cell 是 Button + Image + 2 个 TextBlock，
        // 一次把两页 64 个全建出来，首帧光栅化要多花几十毫秒（实测首帧尖峰 63–137ms）。
        BuildPageCells(_page);

        var slots = _slots.Count;
        var pages = pageCount;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            RunLog.AppendFly($"launchpad: grid slots={slots} pages={pages} viewH={RunLog.F(_viewportH)} " +
                             $"actual={RunLog.F(_viewport.ActualHeight)}x{RunLog.F(_viewport.ActualWidth)} " +
                             $"start={RunLog.F(_gridStartX)},{RunLog.F(_gridStartY)} pageW={RunLog.F(_pageW)} " +
                             $"win={RunLog.F(Width)}x{RunLog.F(Height)} dpi={RunLog.F(_dpi)}");
        }), System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>某页的图标格子按需构建（首次打开只建当前页，翻到哪页建哪页）。</summary>
    private void BuildPageCells(int page)
    {
        if (page < 0 || page >= _pages.Children.Count) return;
        var pageCanvas = (Canvas)_pages.Children[page];
        if (_pageBuilt.TryGetValue(pageCanvas, out var built) && built) return;
        _pageBuilt[pageCanvas] = true;

        var useCols = _useCols;
        var perPage = _perPage;
        var startX = _gridStartX;
        var startY = _gridStartY;

        for (var slot = 0; slot < perPage; slot++)
        {
            var idx = page * perPage + slot;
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
                // 图标源是 256px 的 shell 图标，这里要缩到 112 DIP（1.75 倍屏 = 196px）；
                // Linear 缩小看不出差别，HighQuality 在整窗缩放动画里每帧都要重新过滤一遍。
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.Linear);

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

                // 右键：移出启动台（写进隐藏名单，持续生效）
                var menu = DockWindow.CreateMenu();
                var removeItem = new MenuItem { Header = "移出启动台" };
                removeItem.Click += (_, _) => RemoveApp(app);
                menu.Items.Add(removeItem);
                cell.ContextMenu = menu;

                Canvas.SetLeft(cell, startX + col * CellW);
                Canvas.SetTop(cell, startY + row * CellH);
                pageCanvas.Children.Add(cell);
                _slots.Add((image, app));
        }

        LoadIconsAsync();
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
        BuildPageCells(_page);      // 目标页可能是懒建的，翻过去之前先建好，不然会翻出一片空白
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

        // 先同步把缓存里已有的图标贴上（Dock 启动 4 秒后预热过，正常情况这里就贴完了）。
        // 之前一律丢后台再 BeginInvoke 回来，即使全命中也要晚一帧才贴：打开动画开头会看到一排空位。
        var pending = new List<(Image Img, AppItem App)>();
        var cachedHits = 0;
        foreach (var slot in slots)
        {
            var key = slot.App.Exe ?? slot.App.Path;
            ImageSource? cached;
            bool hit = Shortcuts.TryGetCachedIcon(key, out cached);
            if (!hit)
            {
                pending.Add(slot);
                continue;
            }
            // 共享缓存里是原图；白纸图标要按启动台的标准换成字母图标。
            bool blank;
            lock (CacheLock) blank = BlankIconKeys.Contains(key);
            var src = (cached == null || blank) ? LetterIcon(slot.App.Name, 256) : cached;
            slot.App.Icon = src;
            slot.Img.Source = src;
            cachedHits++;
        }

        if (pending.Count == 0)
        {
            RunLog.AppendFly($"launchpad: icons cached={cachedHits}");
            return;
        }

        Task.Run(() =>
        {
            var results = new (Image Img, AppItem App, ImageSource? Icon)[pending.Count];
            // 4 路并行：串行取 60 多个 shell 图标要 1 秒多，打开时会明显"空一下"
            Parallel.For(0, pending.Count, new ParallelOptions { MaxDegreeOfParallelism = 4 }, i =>
            {
                var (img, app) = pending[i];
                var key = app.Exe ?? app.Path;
                ImageSource? icon = null;
                try
                {
                    // 图标本体进共享缓存；白纸判定结果单独记，启动台读的时候自己换字母图标。
                    icon = Shortcuts.IconForPathCached(key);
                    bool blank = icon != null && IsBlankIcon(icon);
                    lock (CacheLock)
                    {
                        if (blank) { BlankIconKeys.Add(key); icon = null; }
                        else BlankIconKeys.Remove(key);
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

    /// <summary>Dock 起来后只预热前台常用的两批图标，等用户点启动台时直接命中缓存（秒开）。</summary>
    public static void Prewarm(IEnumerable<(string Name, string Path, string? Exe)> apps)
    {
        var keys = apps.Select(a => a.Exe ?? a.Path)
            .Where(k => !string.IsNullOrEmpty(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(32)
            .ToList();
        if (keys.Count == 0) return;

        Task.Run(() =>
        {
            var sw = Stopwatch.StartNew();
            Parallel.ForEach(keys, new ParallelOptions { MaxDegreeOfParallelism = 2 }, key =>
            {
                // 已被别处（Dock/顶栏）提取过就直接复用，不再重复调 SHGetFileInfo。
                if (Shortcuts.TryGetCachedIcon(key!, out _)) return;
                try
                {
                    var icon = Shortcuts.IconForPathCached(key!);
                    if (icon != null && IsBlankIcon(icon))
                    {
                        lock (CacheLock) BlankIconKeys.Add(key!);
                    }
                    else
                    {
                        lock (CacheLock) BlankIconKeys.Remove(key!);
                    }
                }
                catch { /* 单个失败不影响其它 */ }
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

    /// <summary>右键「移出启动台」：Dock 侧持久化到隐藏名单，这里立刻从本次列表和网格里移除。</summary>
    private void RemoveApp(AppItem app)
    {
        try { _hide(app.Name, app.Exe, app.Path); }
        catch (Exception ex) { RunLog.AppendFly($"launchpad: hide threw {app.Name} {ex.GetType().Name}: {ex.Message}"); }
        _all.Remove(app);
        ApplyFilter();
    }

    private void Launch(AppItem app)
    {
        // 交给 Dock 处理：已运行 → 把窗口提到前台（最小化的做还原动画）；未运行 → 启动并在 Dock 上弹跳。
        // 返回 false = 确实没起来（比如 MSIX 包内相对路径起不来）：这时不能关启动台，
        // 否则用户看到的就是"点了没反应"——图标闪一下留个反馈，让人知道点到了。
        var ok = false;
        try
        {
            ok = _launch(app.Name, app.Exe, app.Path);
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"launchpad: launch threw {app.Name} {ex.GetType().Name}: {ex.Message}");
        }
        RunLog.AppendFly($"launchpad: launch {app.Name} ok={ok}");
        if (ok)
        {
            CloseAnimated();
            return;
        }
        FlashIcon(app);
    }

    /// <summary>启动失败时让那个图标闪两下（不动 ScaleTransform，避免和悬停缩放打架）。</summary>
    private void FlashIcon(AppItem app)
    {
        foreach (var (img, a) in _slots)
        {
            if (!ReferenceEquals(a, app)) continue;
            var blink = new DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(420) };
            blink.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromPercent(0)));
            blink.KeyFrames.Add(new LinearDoubleKeyFrame(0.25, KeyTime.FromPercent(0.25)));
            blink.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromPercent(0.5)));
            blink.KeyFrames.Add(new LinearDoubleKeyFrame(0.25, KeyTime.FromPercent(0.75)));
            blink.KeyFrames.Add(new LinearDoubleKeyFrame(1.0, KeyTime.FromPercent(1)));
            img.BeginAnimation(OpacityProperty, blink);
            return;
        }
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
                "terminal", "powershell", "cmd", "claude", "chatgpt", "gpt", "copilot", "gemini",
                "minicode", "docker", "python", "java", "dotnet"))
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
