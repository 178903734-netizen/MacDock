using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MacDockPrototype;

/// <summary>
/// 设置中心：顶栏通知中心右上角齿轮、系统托盘图标、Dock 右键「打开设置」都能打开它（同一个单例窗口）。
/// 所有改动立刻 AppSettings.Apply() → 广播 → Dock 窗口和顶栏当场重画，不需要重启。
///
/// 布局：左右双栏（左边分组导航，右边内容），毛玻璃底板。
/// 通透感的做法和顶栏面板/启动台同一条路（见 <see cref="GlassCapture"/> 的注释：
/// 分层窗口拿不到 DWM 系统模糊），区别是这里拖窗口只平移底图的取景框（Viewbox），
/// 不重新抓屏 —— 否则拖动过程中会把自己的界面也抓进去，越拖越糊。
/// </summary>
public partial class SettingsWindow : Window
{
    private static SettingsWindow? _inst;

    /// <summary>改设置时的写盘防抖：拖滑块不是每 1ms 都写一次文件。</summary>
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(160) };

    private bool _loading;      // 把设置灌进控件时不要触发"用户改了设置"

    /// <summary>打开设置时抓的一张全屏模糊图：整窗毛玻璃底板就是它的一段取景。</summary>
    private ImageSource? _deskBlur;
    private double _dpi = 1;
    private string _section = "appearance";

    /// <summary>打开（或激活已有的）设置中心。</summary>
    internal static void ShowCenter()
    {
        try
        {
            if (_inst != null)
            {
                if (_inst.WindowState == WindowState.Minimized) _inst.WindowState = WindowState.Normal;
                _inst.Activate();
                return;
            }

            var w = new SettingsWindow();
            _inst = w;
            w.Closed += (_, _) => { if (ReferenceEquals(_inst, w)) _inst = null; };
            w.Show();
            w.Activate();
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("settings: open failed " + ex.Message);
        }
    }

    /// <summary>
    /// 从更新横幅点进来：打开设置中心 → 切到「关于」→ 直接开始下载。
    /// 用户点横幅的意图就是"现在就更新"，不该让他进来后再找一个按钮点第二次。
    /// 已经下载过（Ready）的只刷新界面，让「立即重启更新」露出来。
    /// </summary>
    internal static void ShowAboutAndUpdate()
    {
        try
        {
            ShowCenter();
            var w = _inst;
            if (w == null) return;
            // 更新操作现在在独立的「更新」页，横幅点击直接落到那一页并开始下载
            w.NavUpdate.IsChecked = true;
            w.Activate();
            w.RefreshUpdateUi();
            w.StartDownloadAsync();
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("settings: about-update failed " + ex.Message);
        }
    }

    public SettingsWindow()
    {
        // 必须在 InitializeComponent 之前置位：XAML 里 Slider 的 Minimum 会把 Value 从 0 顶到 0.55，
        // 那一刻就会触发 ValueChanged 并把"55%"写进设置（用户没动任何东西，Dock 却突然变透明）。
        _loading = true;
        InitializeComponent();

        // 面板里的滚动条用顶栏同款细滚动条（系统默认的又宽又不留情面和深色玻璃不搭）
        try { Resources[typeof(System.Windows.Controls.Primitives.ScrollBar)] = MenuBarWindow.ThinScrollBarStyle(); }
        catch { /* 拿不到样式就用默认的 */ }

        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            AppSettings.Current.Apply();
        };

        // 整块标题栏拖动窗口；Esc 关闭
        TitleBar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch { /* 拖动过程被打断：忽略 */ } }
        };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) Close(); };

        LoadAppIcon();
        LoadSettingsIntoUi();
        AppSettings.Changed += RefreshStageMode;

        // 自动更新面板：订阅状态变化，并在打开时立刻按当前状态显示一次
        Updater.StatusChanged += OnUpdaterStatusChanged;
        RefreshUpdateUi();

        // 联系作者的二维码：从官网加载（失败就留着提示文字，不影响其它面板）
        LoadContactImages();

        // 毛玻璃底板：窗口还没显示，这时抓屏抓到的就是它身后真正的桌面/窗口
        CaptureBackdrop();
        Loaded += (_, _) =>
        {
            UpdateGlass();
            ShowSection(_section);
            // 自检：左侧导航和顶栏开关的屏幕坐标（自动化脚本按坐标点）
            Dispatcher.BeginInvoke(new Action(LogLayout), DispatcherPriority.ApplicationIdle);
        };
        LocationChanged += (_, _) => UpdateGlass();
        SizeChanged += (_, _) => UpdateGlass();
    }

    // ---------------- 毛玻璃 ----------------

    /// <summary>
    /// 把整个屏幕抓成一张 1/6 的模糊图。窗口显示后用它的一个子矩形当底板：
    /// 拖动窗口只改 Viewbox，不重新抓屏（重抓会把自己玻璃上的画面一起拍进去）。
    /// </summary>
    private void CaptureBackdrop()
    {
        try
        {
            _dpi = GlassCapture.DpiScale(this);
            var w = Math.Max(1, Native.GetSystemMetrics(Native.SM_CXSCREEN));
            var h = Math.Max(1, Native.GetSystemMetrics(Native.SM_CYSCREEN));
            _deskBlur = GlassCapture.CaptureBlurred(0, 0, w, h);
            RunLog.AppendFly($"settings: glass backdrop {(_deskBlur != null ? "ok" : "none")} {w}x{h} [{GlassCapture.LastStages}]");
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("settings: glass backdrop failed " + ex.Message);
        }
    }

    /// <summary>按窗口当前在屏幕上的位置，设置模糊底图的取景框（Viewbox 用相对坐标）。</summary>
    private void UpdateGlass()
    {
        if (_deskBlur == null) return;
        try
        {
            var screenW = (double)Math.Max(1, Native.GetSystemMetrics(Native.SM_CXSCREEN));
            var screenH = (double)Math.Max(1, Native.GetSystemMetrics(Native.SM_CYSCREEN));
            // Shell 外面留了 16 的投影边，玻璃只覆盖里面那块
            const double pad = 16;
            var leftPx = (Left + pad) * _dpi;
            var topPx = (Top + pad) * _dpi;
            var wPx = Math.Max(1, (ActualWidth > pad * 2 ? ActualWidth - pad * 2 : Width - pad * 2) * _dpi);
            var hPx = Math.Max(1, (ActualHeight > pad * 2 ? ActualHeight - pad * 2 : Height - pad * 2) * _dpi);

            var vx = leftPx / screenW;
            var vy = topPx / screenH;
            var vw = wPx / screenW;
            var vh = hPx / screenH;

            GlassBrush.ViewboxUnits = BrushMappingMode.RelativeToBoundingBox;
            GlassBrush.ImageSource = _deskBlur;
            GlassBrush.Viewbox = new Rect(vx, vy, Math.Min(1, Math.Max(0.01, vw)), Math.Min(1, Math.Max(0.01, vh)));
        }
        catch
        {
            // 取景算不出来就保持上一次的，玻璃底图不会突然变黑
        }
    }

    // ---------------- 外观 ----------------

    private void LoadAppIcon()
    {
        try
        {
            var info = Application.GetResourceStream(new Uri("assets/MacDock.ico", UriKind.Relative));
            if (info == null) return;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.StreamSource = info.Stream;
            bmp.DecodePixelWidth = 96;
            bmp.EndInit();
            bmp.Freeze();
            AppIcon.Source = bmp;
            Icon = bmp;      // 任务栏/Alt+Tab 也用它
        }
        catch
        {
            // 图标拿不到不影响功能
        }
    }

    // ---------------- 分组导航 ----------------

    /// <summary>自检用：窗口、左侧导航、顶栏开关的中心点（物理像素）写进日志，自动化脚本按它点。</summary>
    private void LogLayout()
    {
        try
        {
            var parts = new List<string>
            {
                $"window={(int)(Left * _dpi)},{(int)(Top * _dpi)},{(int)(ActualWidth * _dpi)},{(int)(ActualHeight * _dpi)}",
                $"navAppearance={CenterPx(NavAppearance)}",
                $"navTopBar={CenterPx(NavTopBar)}",
                $"navSystem={CenterPx(NavSystem)}",
                $"navAbout={CenterPx(NavAbout)}",
                $"barApps={CenterPx(BarApps)}",
                $"barOverview={CenterPx(BarOverview)}",
                $"barIme={CenterPx(BarIme)}",
                $"barWifi={CenterPx(BarWifi)}",
                $"barClock={CenterPx(BarClock)}",
                $"addQuickApp={CenterPx(AddQuickAppButton)}",
            };
            RunLog.AppendFly("settings: layout " + string.Join(" ", parts));
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("settings: layout log failed " + ex.Message);
        }
    }

    private static string CenterPx(FrameworkElement el)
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
    private void OnNavChecked(object sender, RoutedEventArgs e)
    {
        if (sender is not RadioButton rb || rb.Tag is not string tag) return;
        ShowSection(tag);
    }

    private void ShowSection(string section)
    {
        _section = section;
        PanelAppearance.Visibility = section == "appearance" ? Visibility.Visible : Visibility.Collapsed;
        PanelTopBar.Visibility = section == "topbar" ? Visibility.Visible : Visibility.Collapsed;
        PanelSystem.Visibility = section == "system" ? Visibility.Visible : Visibility.Collapsed;
        PanelUpdate.Visibility = section == "update" ? Visibility.Visible : Visibility.Collapsed;
        PanelAbout.Visibility = section == "about" ? Visibility.Visible : Visibility.Collapsed;
        ContentScroll.ScrollToTop();

        switch (section)
        {
            case "topbar":
                SectionTitleText.Text = "顶栏";
                SectionSubText.Text = "选择顶栏上显示哪些图标，勾掉立刻生效";
                break;
            case "system":
                SectionTitleText.Text = "系统";
                SectionSubText.Text = "开机启动和 Windows 任务栏";
                break;
            case "update":
                SectionTitleText.Text = "更新";
                SectionSubText.Text = "检查新版本，装好后自动重启";
                break;
            case "about":
                SectionTitleText.Text = "关于";
                SectionSubText.Text = "版本信息、官网和联系方式";
                break;
            default:
                SectionTitleText.Text = "外观";
                SectionSubText.Text = "Dock 的样式、大小和悬停效果";
                break;
        }
    }

    // ---------------- 设置 → 界面 ----------------

    private void LoadSettingsIntoUi()
    {
        _loading = true;
        try
        {
            var s = AppSettings.Current;

            StyleDark.IsChecked = s.BarStyle == "dark";
            StyleLight.IsChecked = s.BarStyle == "light";
            StyleGraphite.IsChecked = s.BarStyle == "graphite";
            StyleImage.IsChecked = s.BarStyle == "image";
            ImagePanel.Visibility = s.BarStyle == "image" ? Visibility.Visible : Visibility.Collapsed;
            RefreshImagePreview();

            DimSlider.Value = s.BarImageDim;
            DimValueText.Text = (int)Math.Round(s.BarImageDim * 100) + "%";

            OpacitySlider.Value = s.BarOpacity;
            OpacityValueText.Text = (int)Math.Round(s.BarOpacity * 100) + "%";

            IconSmall.IsChecked = s.IconScale < 0.75;
            IconMid.IsChecked = Math.Abs(s.IconScale - 0.83) < 0.09;
            IconLarge.IsChecked = s.IconScale >= 0.92;

            MagOff.IsChecked = s.Magnify < 0.05;
            MagMid.IsChecked = s.Magnify > 0.05 && s.Magnify < 0.9;
            MagFull.IsChecked = s.Magnify >= 0.9;

            SlimBarSwitch.IsChecked = s.SlimBar;
            DesktopKeysSwitch.IsChecked = s.DesktopKeys;
            DesktopArrivalSwitch.IsChecked = s.DesktopArrivalCard;
            DesktopStackSwitch.IsChecked = s.AlwaysShowDesktopStack;
            LiveIslandSwitch.IsChecked = s.LiveIsland;
            IslandMusicSwitch.IsChecked = s.IslandMusic;
            IslandRecorderSwitch.IsChecked = s.IslandRecorder;
            IslandMiniCodeSwitch.IsChecked = s.IslandMiniCode;
            AutoStartSwitch.IsChecked = s.AutoStart;
            TaskbarSwitch.IsChecked = DockWindow.Current == null ? !Taskbar.IsVisible() : !DockWindow.Current.TaskbarVisible;
            ClickCollapseSwitch.IsChecked = s.ClickIconCollapse;
            MaximizeFullSwitch.IsChecked = s.MaximizeAsFullscreen;
            ClipboardDockSwitch.IsChecked = s.ClipboardDock;

            // 台前调度缩略图列贴哪一侧（开着时切换会带动画滑过去）
            StageSideLeft.IsChecked = !s.StageStackRight;
            StageSideRight.IsChecked = s.StageStackRight;
            RefreshStageMode();
            StageSideLeft.IsEnabled = StageSideRight.IsEnabled = true;

            // 顶栏各项显隐
            RefreshQuickApps();
            BarApps.IsChecked = s.BarShown("apps");
            BarOverview.IsChecked = s.BarShown("overview");
            BarIme.IsChecked = s.BarShown("ime");
            BarWifi.IsChecked = s.BarShown("wifi");
            BarBt.IsChecked = s.BarShown("bt");
            BarVol.IsChecked = s.BarShown("vol");
            BarBattery.IsChecked = s.BarShown("battery");
            BarTaskbar.IsChecked = s.BarShown("taskbar");
            BarCc.IsChecked = s.BarShown("cc");
            BarClock.IsChecked = s.BarShown("clock");
            // 任务栏开关只有 Dock 在跑时才有意义（单独 --menubar 预览时顶栏本来就不显示它）
            BarTaskbar.IsEnabled = DockWindow.Current != null;

            var v = typeof(SettingsWindow).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
            VersionText.Text = "版本 " + v;            AboutText.Text = "MacDock —— Windows 上的 macOS 风格 Dock。"
                             + "所有设置存在本机，不上传任何数据。";
            ConfigPathText.Text = "配置文件：" + AppSettings.SettingsPath;
            StatusText.Text = "";
        }
        finally
        {
            _loading = false;
        }
    }

    private void RefreshImagePreview()
    {
        var path = AppSettings.Current.BarImage;
        var ok = !string.IsNullOrWhiteSpace(path) && File.Exists(path);
        ImageEmptyHint.Visibility = ok ? Visibility.Collapsed : Visibility.Visible;
        ImageEmptyHint.Text = string.IsNullOrWhiteSpace(path) ? "还没有选图片" : "图片已不在了，重新选一张";
        ClearImageButton.IsEnabled = ok;

        if (!ok)
        {
            ImagePreview.Background = new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
            return;
        }

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path);
            bmp.DecodePixelWidth = 560;
            bmp.EndInit();
            bmp.Freeze();

            var brush = new ImageBrush(bmp) { Stretch = Stretch.UniformToFill };
            brush.Freeze();
            ImagePreview.Background = brush;
        }
        catch
        {
            ImagePreview.Background = new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF));
            ImageEmptyHint.Visibility = Visibility.Visible;
            ImageEmptyHint.Text = "这张图片读不出来，换一张试试";
        }
    }

    /// <summary>改完统一走这里：标记保存 + 广播给 Dock（拖滑块用防抖，点按钮立刻存）。</summary>
    private void Touch(bool immediate = false)
    {
        if (_loading) return;
        if (immediate)
        {
            _saveTimer.Stop();
            AppSettings.Current.Apply();
            return;
        }
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    // ---------------- 事件 ----------------

    /// <summary>顶栏某一项显隐：勾掉马上广播，顶栏那条当场重排。</summary>
    private void OnBarItemToggle(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not ToggleButton tb || tb.Tag is not string key) return;
        var shown = tb.IsChecked == true;
        AppSettings.Current.SetBarShown(key, shown);
        Touch(true);
        var label = AppSettings.BarKeys.FirstOrDefault(k => k.Key == key).Label;
        StatusText.Text = string.IsNullOrEmpty(label)
            ? (shown ? "顶栏已显示该项" : "顶栏已隐藏该项")
            : (shown ? $"顶栏已显示「{label}」" : $"顶栏已隐藏「{label}」");
    }

    /// <summary>快捷应用的显示名：优先用程序自身的描述名（如 notepad.exe → 记事本），读不到退回文件名。</summary>
    private static string QuickAppLabel(string path)
    {
        try
        {
            var desc = System.Diagnostics.FileVersionInfo.GetVersionInfo(path).FileDescription;
            if (!string.IsNullOrWhiteSpace(desc)) return desc.Trim();
        }
        catch { /* 读不到版本信息就用文件名 */ }
        return AppSets.NameOf(path);
    }

    /// <summary>刷新「顶栏快捷图标」列表：图标 + 名称 + 路径，空列表给提示。</summary>
    private void RefreshQuickApps()
    {
        var apps = AppSettings.Current.BarQuickApps;
        QuickAppList.ItemsSource = apps.Select(path => new
        {
            Label = QuickAppLabel(path),
            PathName = path,
            Icon = Shortcuts.IconForPathCached(path),
        }).ToList();
        QuickAppEmptyHint.Visibility = apps.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        AddQuickAppButton.IsEnabled = apps.Count < AppSettings.MaxBarQuickApps;
        QuickAppLimitHint.Text = apps.Count >= AppSettings.MaxBarQuickApps
            ? $"最多 {AppSettings.MaxBarQuickApps} 个（已满）"
            : $"{apps.Count}/{AppSettings.MaxBarQuickApps}";
    }

    /// <summary>添加一个顶栏快捷应用：选任意程序（exe 或快捷方式），保存后顶栏那排小图标立刻重画。</summary>
    private void OnAddQuickApp(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        if (AppSettings.Current.BarQuickApps.Count >= AppSettings.MaxBarQuickApps)
        {
            StatusText.Text = $"顶栏最多放 {AppSettings.MaxBarQuickApps} 个快捷图标，先移除一个再添加";
            return;
        }

        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择要放到顶栏的应用",
            Filter = "程序(*.exe;*.lnk)|*.exe;*.lnk|所有文件(*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false,
        };
        try
        {
            // 默认从开始菜单的程序文件夹里找，选普通应用更省事
            var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            if (Directory.Exists(programs)) dlg.InitialDirectory = programs;
        }
        catch { /* 拿不到默认目录就让对话框自己决定 */ }

        if (dlg.ShowDialog(this) != true) return;
        var path = dlg.FileName;
        if (AppSettings.Current.BarQuickApps.Any(x => string.Equals(x, path, StringComparison.OrdinalIgnoreCase)))
        {
            StatusText.Text = $"「{QuickAppLabel(path)}」已经在顶栏了";
            return;
        }
        if (!AppSettings.Current.AddBarQuickApp(path))
        {
            StatusText.Text = $"顶栏最多放 {AppSettings.MaxBarQuickApps} 个快捷图标";
            return;
        }
        Touch(true);
        RefreshQuickApps();
        StatusText.Text = $"已添加「{QuickAppLabel(path)}」到顶栏";
    }

    /// <summary>移除一个顶栏快捷应用：立刻保存，顶栏图标跟着消失。</summary>
    private void OnRemoveQuickApp(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not Button { Tag: string path }) return;
        AppSettings.Current.RemoveBarQuickApp(path);
        Touch(true);
        RefreshQuickApps();
        StatusText.Text = $"已从顶栏移除「{QuickAppLabel(path)}」";
    }

    /// <summary>台前调度缩略图列换边：立刻保存 + 广播，Dock 收到后整列带动画滑到新的一侧。</summary>
    private void OnStageSideChecked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton rb || rb.Tag is not string side) return;
        AppSettings.Current.StageStackRight = side == "right";
        Touch(true);
        StatusText.Text = AppSettings.Current.StageStackRight
            ? "台前调度缩略图已移到右侧"
            : "台前调度缩略图已移到左侧";
    }

    private void RefreshStageMode()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.InvokeAsync(RefreshStageMode); return; }
        var settings = AppSettings.Current;
        StageClassic.IsChecked = settings.StageMode == StageOpenMode.Classic;
        StageSmart.IsChecked = settings.StageMode == StageOpenMode.Smart;
        StageFree.IsChecked = settings.StageMode == StageOpenMode.Free;
        StageModeHint.Text = AppSettings.StageModeHint(settings.StageMode);
        StageRuleList.ItemsSource = settings.StageFloatingApps
            .Select(exe => new { Label = AppSets.NameOf(exe), PathName = exe }).ToList();
    }

    private void OnStageModeClick(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton button ||
            !Enum.TryParse<StageOpenMode>(button.Tag as string, out var mode) || AppSettings.Current.StageMode == mode) return;
        AppSettings.Current.StageMode = mode;
        Touch(true);
        StatusText.Text = $"台前调度已切换到{button.Content}模式";
    }

    private void OnRemoveStageRule(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not Button { Tag: string exe }) return;
        AppSettings.Current.SetAlwaysFloat(exe, false);
        Touch(true);
        StatusText.Text = $"已移除「{AppSets.NameOf(exe)}」的悬浮规则";
    }

    private void OnStyleChecked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton rb || rb.Tag is not string style) return;

        // 点"图片"但还没选过图：直接把选图对话框弹出来，不然点了没反应
        if (style == "image" && !File.Exists(AppSettings.Current.BarImage))
        {
            var prev = AppSettings.Current.BarStyle;
            ImagePanel.Visibility = Visibility.Visible;
            if (!PickImage())
            {
                // 用户取消了选图：单选框要退回原来的样式，不能停在"图片"却什么都没有
                _loading = true;
                switch (prev)
                {
                    case "light": StyleLight.IsChecked = true; break;
                    case "graphite": StyleGraphite.IsChecked = true; break;
                    case "image": StyleImage.IsChecked = true; break;
                    default: StyleDark.IsChecked = true; break;
                }
                _loading = false;
                ImagePanel.Visibility = prev == "image" ? Visibility.Visible : Visibility.Collapsed;
                StatusText.Text = "没有选图片，背景保持原样";
                return;
            }
            StatusText.Text = "背景图片已应用";
            return;      // PickImage 内部已经保存并广播
        }

        AppSettings.Current.BarStyle = style;
        ImagePanel.Visibility = style == "image" ? Visibility.Visible : Visibility.Collapsed;
        RefreshImagePreview();
        Touch(true);
        StatusText.Text = style == "image" ? "已切换为自定义图片背景" : "已切换 Dock 背景样式";
    }

    private void OnOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (OpacityValueText == null) return;
        OpacityValueText.Text = (int)Math.Round(e.NewValue * 100) + "%";
        if (_loading) return;
        AppSettings.Current.BarOpacity = e.NewValue;
        Touch();
    }

    private void OnDimChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (DimValueText == null) return;
        DimValueText.Text = (int)Math.Round(e.NewValue * 100) + "%";
        if (_loading) return;
        AppSettings.Current.BarImageDim = e.NewValue;
        Touch();
    }

    private void OnIconSizeChecked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton rb || rb.Tag is not string tag) return;
        if (!double.TryParse(tag, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var scale)) return;
        AppSettings.Current.IconScale = scale;
        Touch(true);
        StatusText.Text = "图标大小已更新（" + Math.Round(48 * scale) + " DIP）";
    }

    private void OnMagnifyChecked(object sender, RoutedEventArgs e)
    {
        if (_loading || sender is not RadioButton rb || rb.Tag is not string tag) return;
        if (!double.TryParse(tag, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var mag)) return;
        AppSettings.Current.Magnify = mag;
        Touch(true);
        StatusText.Text = mag < 0.05 ? "已关闭悬停放大" : "放大强度已更新";
    }

    private void OnPickImageClick(object sender, RoutedEventArgs e) => PickImage();

    private bool PickImage()
    {
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择 Dock 背景图片",
            Filter = "图片文件(*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.webp)|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.webp|所有文件(*.*)|*.*",
            CheckFileExists = true,
        };
        if (dlg.ShowDialog(this) != true) return false;

        try
        {
            Directory.CreateDirectory(AppSettings.BackgroundDir);
            var ext = Path.GetExtension(dlg.FileName);
            if (string.IsNullOrEmpty(ext)) ext = ".png";
            // 复制一份到设置目录：用户之后移走/删掉原图，Dock 背景不会突然变空白
            var dest = Path.Combine(AppSettings.BackgroundDir, "dock-bg" + ext.ToLowerInvariant());
            foreach (var old in Directory.GetFiles(AppSettings.BackgroundDir, "dock-bg.*"))
            {
                if (!string.Equals(old, dest, StringComparison.OrdinalIgnoreCase))
                {
                    try { File.Delete(old); } catch { /* 旧文件删不掉不影响新图 */ }
                }
            }
            File.Copy(dlg.FileName, dest, true);

            AppSettings.Current.BarImage = dest;
            AppSettings.Current.BarStyle = "image";
            StyleImage.IsChecked = true;
            ImagePanel.Visibility = Visibility.Visible;
            RefreshImagePreview();
            Touch(true);
            StatusText.Text = "背景图片已应用";
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "这张图片用不了：" + ex.Message, "MacDock", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private void OnClearImageClick(object sender, RoutedEventArgs e)
    {
        AppSettings.Current.BarImage = "";
        if (AppSettings.Current.BarStyle == "image")
        {
            AppSettings.Current.BarStyle = "dark";
            StyleDark.IsChecked = true;
            ImagePanel.Visibility = Visibility.Collapsed;
        }
        RefreshImagePreview();
        Touch(true);
        StatusText.Text = "已清除自定义背景，回到深色";
    }

    private void OnDesktopFeature(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var cfg = AppSettings.Current;
        cfg.SlimBar = SlimBarSwitch.IsChecked == true;
        cfg.LiveIsland = LiveIslandSwitch.IsChecked == true;
        cfg.IslandMusic = IslandMusicSwitch.IsChecked == true;
        cfg.IslandRecorder = IslandRecorderSwitch.IsChecked == true;
        cfg.IslandMiniCode = IslandMiniCodeSwitch.IsChecked == true;
        cfg.DesktopKeys = DesktopKeysSwitch.IsChecked == true;
        cfg.DesktopArrivalCard = DesktopArrivalSwitch.IsChecked == true;
        cfg.AlwaysShowDesktopStack = DesktopStackSwitch.IsChecked == true;
        cfg.Apply();
        StatusText.Text = DockWindow.Current?.ShortcutHint ?? "";
    }

    private void OnAutoStartClick(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var want = AutoStartSwitch.IsChecked == true;
        StatusText.Text = want ? "正在开启开机自启…" : "正在关闭开机自启…";

        // 建 / 删计划任务要拉起 schtasks（约 100~300ms，卡住时最长 20 秒），别卡 UI 线程
        _ = Task.Run(() => AutoStart.Set(want)).ContinueWith(t =>
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (t.Status != TaskStatus.RanToCompletion || !t.Result)
                {
                    // 连兜底的 Run 键都没写成（多半被安全软件拦）：把开关拨回去，不能显示成"开了"
                    _loading = true;
                    AutoStartSwitch.IsChecked = !want;
                    _loading = false;
                    StatusText.Text = "开机自启没改成功（检查安全软件拦截）";
                    return;
                }
                AppSettings.Current.AutoStart = want;
                Touch(true);
                StatusText.Text = want ? "已开启开机自启" : "已关闭开机自启";
            }));
        });
    }

    private void OnTaskbarClick(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var hide = TaskbarSwitch.IsChecked == true;
        var dock = DockWindow.Current;
        if (dock == null)
        {
            StatusText.Text = "Dock 没在运行，这个开关暂不可用";
            _loading = true;
            TaskbarSwitch.IsChecked = !hide;
            _loading = false;
            return;
        }
        dock.SetTaskbarVisibleFromSettings(!hide);
        _loading = true;
        TaskbarSwitch.IsChecked = !dock.TaskbarVisible;
        _loading = false;
        StatusText.Text = hide ? "已隐藏 Windows 任务栏" : "已把 Windows 任务栏放回来";
    }

    private void OnClickCollapseClick(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var on = ClickCollapseSwitch.IsChecked == true;
        AppSettings.Current.ClickIconCollapse = on;
        Touch(true);
        StatusText.Text = on
            ? "已开启「点图标收起窗口」：再点一下最前面应用的 Dock 图标，窗口就缩回去"
            : "已关闭「点图标收起窗口」";
    }

    private void OnMaximizeFullscreenClick(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var on = MaximizeFullSwitch.IsChecked == true;
        AppSettings.Current.MaximizeAsFullscreen = on;
        Touch(true);
        StatusText.Text = on
            ? "已开启「最大化也像全屏一样」：最大化窗口会铺满屏幕，Dock 和顶栏自动隐藏"
            : "已关闭「最大化也像全屏一样」";
    }

    private void OnClipboardDockClick(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var on = ClipboardDockSwitch.IsChecked == true;
        AppSettings.Current.ClipboardDock = on;
        Touch(true);
        StatusText.Text = on
            ? "已开启「复制文件时显示临时图标」：复制文件/文件夹/路径后，Dock 右端会出现可点击打开的临时图标"
            : "已关闭「复制文件时显示临时图标」：不再监听剪贴板，已显示的临时图标已收起（固定项不受影响）";
    }

    private void OnResetClick(object sender, RoutedEventArgs e)
    {
        AppSettings.Current.ResetToDefault();
        LoadSettingsIntoUi();
        StatusText.Text = "外观已恢复默认（顶栏图标恢复全部显示，开机自启保持你原来的选择）";
    }

    private void OnQuitClick(object sender, RoutedEventArgs e)
    {
        var dock = DockWindow.Current;
        if (dock == null)
        {
            Application.Current.Shutdown();
            return;
        }
        Close();
        dock.RequestExit();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    // ───────────────────────── 自动更新 ─────────────────────────

    /// <summary>手动点「检查更新」。isManual 决定失败时是否显示具体错误（自动检查时静默）。</summary>
    private async void OnCheckUpdateClick(object sender, RoutedEventArgs e)
    {
        CheckUpdateButton.IsEnabled = false;
        try
        {
            await App.SafeCheckUpdateAsync(true);
        }
        finally
        {
            CheckUpdateButton.IsEnabled = true;
            RefreshUpdateUi();
        }
    }

    private void OnDownloadUpdateClick(object sender, RoutedEventArgs e) => StartDownloadAsync();

    /// <summary>开始下载。已经下好（Ready）就只刷新界面，不重复下同一份包。</summary>
    private async void StartDownloadAsync()
    {
        if (Updater.Status.Phase != UpdatePhase.Available)
        {
            RefreshUpdateUi();
            return;
        }

        DownloadUpdateButton.IsEnabled = false;
        try
        {
            var path = await Updater.DownloadAsync();
            if (path == null) RefreshUpdateUi();
        }
        finally
        {
            DownloadUpdateButton.IsEnabled = true;
            RefreshUpdateUi();
        }
    }

    private void OnInstallUpdateClick(object sender, RoutedEventArgs e)
    {
        var setup = Updater.LatestDownloadedSetup();
        if (setup == null)
        {
            UpdateStatusText.Text = "安装包不见了，请重新下载";
            return;
        }

        if (!Updater.ApplyUpdate(setup))
        {
            RefreshUpdateUi();
            return;
        }

        InstallUpdateButton.IsEnabled = false;
        UpdateStatusText.Text = "正在安装，MacDock 即将重启…";

        // 让安装器接管：本进程必须退出，否则文件被自己锁着覆盖不了
        Dispatcher.BeginInvoke(new Action(() =>
        {
            try { Close(); } catch { }
            try { Application.Current.Shutdown(); } catch { }
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>把 Updater.Status 翻译成界面状态。所有按钮的可见性只在这里决定。</summary>
    internal void RefreshUpdateUi()
    {
        try
        {
            var s = Updater.Status;

            UpdateCurrentText.Text = $"版本 {Updater.CurrentVersionText}"
                + (Updater.InstalledDir() == null ? "（当前不是安装版，不支持自动更新）" : "");

            UpdateStatusText.Text = string.IsNullOrEmpty(s.Message) ? "尚未检查" : s.Message;

            var downloading = s.Phase == UpdatePhase.Downloading;
            UpdateProgress.Visibility = downloading ? Visibility.Visible : Visibility.Collapsed;
            if (downloading) UpdateProgress.Value = Math.Max(0, Math.Min(100, s.Percent));

            DownloadUpdateButton.Visibility = s.Phase == UpdatePhase.Available
                ? Visibility.Visible : Visibility.Collapsed;
            InstallUpdateButton.Visibility = s.Phase == UpdatePhase.Ready
                ? Visibility.Visible : Visibility.Collapsed;

            CheckUpdateButton.IsEnabled = s.Phase != UpdatePhase.Checking
                                        && s.Phase != UpdatePhase.Downloading
                                        && s.Phase != UpdatePhase.Installing;
            CheckUpdateButton.Content = s.Phase == UpdatePhase.Checking ? "检查中…" : "检查更新";
        }
        catch { /* 界面刷新失败不影响主功能 */ }
    }

    private void OnUpdaterStatusChanged()
    {
        // 更新状态在后台线程变，必须切回 UI 线程再碰控件
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(RefreshUpdateUi));
            return;
        }
        RefreshUpdateUi();
    }

    // ───────────────────────── 联系作者 ─────────────────────────

    /// <summary>官网地址：改这一处就能换站。</summary>
    private const string SiteUrl = "https://macdock.meinb.com/";

    /// <summary>
    /// 二维码图片固定从官网加载，不打进安装包：换图只要替换服务器上的
    /// /assets/img/wechat-personal.jpg 和 wechat-group.jpg，用户不用重装程序。
    /// </summary>
    private const string QrPersonalUrl = SiteUrl + "assets/img/wechat-personal.png";
    private const string QrGroupUrl = SiteUrl + "assets/img/wechat-group.png";

    /// <summary>图片下载用独立 HttpClient：不跟更新检查共用超时，慢网也不至于卡住界面。</summary>
    private static readonly System.Net.Http.HttpClient ContactHttp =
        new() { Timeout = TimeSpan.FromSeconds(20) };

    /// <summary>
    /// 每个设置窗口实例只拉一次；关掉再打开会重新拉。
    /// 这样服务器上换了二维码（群码 7 天就过期，必须随时能换），重开设置就能看到新的。
    /// </summary>
    private bool _contactLoaded;

    private void OnOpenSiteClick(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(SiteUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("settings: open site failed " + ex.Message);
        }
    }

    private async void LoadContactImages()
    {
        if (_contactLoaded) return;
        _contactLoaded = true;
        await LoadQrAsync(QrPersonalUrl, QrPersonalImage, QrPersonalHint, "个人微信");
        await LoadQrAsync(QrGroupUrl, QrGroupImage, QrGroupHint, "交流群");
    }

    /// <summary>
    /// 拉一张二维码并塞进界面。失败不抛：只剩提示文字（还能点「打开官网」），
    /// 二维码过期或换图是常态，不能因为一张图让整个设置页报错。
    /// </summary>
    private static async System.Threading.Tasks.Task LoadQrAsync(
        string url, Image target, TextBlock hint, string label)
    {
        try
        {
            var bytes = await ContactHttp.GetByteArrayAsync(url);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;   // 读完就释放流，不留文件锁
            bmp.DecodePixelWidth = 460;                   // 显示宽度只有 170 DIP，解到 460px 够清晰又省内存
            bmp.StreamSource = new MemoryStream(bytes);
            bmp.EndInit();
            bmp.Freeze();                                 // 冻结后可直接交给 UI，不用来回切线程
            target.Source = bmp;
            hint.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex)
        {
            hint.Text = label + "二维码加载失败\n可点「打开官网」查看";
            RunLog.AppendFly("settings: qr failed " + url + " " + ex.GetType().Name);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        AppSettings.Changed -= RefreshStageMode;
        _saveTimer.Stop();
        Updater.StatusChanged -= OnUpdaterStatusChanged;
        base.OnClosed(e);
    }
}
