using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MacDockPrototype;

/// <summary>
/// 设置中心：顶栏通知中心右上角齿轮、系统托盘图标都能打开它（同一个单例窗口）。
/// 所有改动立刻 AppSettings.Apply() → 广播 → Dock 窗口当场重画，不需要重启。
/// 关掉再打开、重启程序，值都从 settings.json 读回来。
/// </summary>
public partial class SettingsWindow : Window
{
    private static SettingsWindow? _inst;

    /// <summary>改设置时的写盘防抖：拖滑块不是每 1ms 都写一次文件。</summary>
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(160) };

    private bool _loading;      // 把设置灌进控件时不要触发"用户改了设置"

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

    public SettingsWindow()
    {
        // 必须在 InitializeComponent 之前置位：XAML 里 Slider 的 Minimum 会把 Value 从 0 顶到 0.55，
        // 那一刻就会触发 ValueChanged 并把"55%"写进设置（用户没动任何东西，Dock 却突然变透明）。
        _loading = true;
        InitializeComponent();

        // 面板里的滚动条用顶栏同款细滚动条（系统默认的又宽又亮，和深色玻璃不搭）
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

            AutoStartSwitch.IsChecked = s.AutoStart;
            TaskbarSwitch.IsChecked = DockWindow.Current == null ? !Taskbar.IsVisible() : !DockWindow.Current.TaskbarVisible;

            var v = typeof(SettingsWindow).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
            VersionText.Text = "版本 " + v + " · 设置改完立刻生效";
            AboutText.Text = "MacDock —— Windows 上的 macOS 风格 Dock。"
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

    private void OnAutoStartClick(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        var want = AutoStartSwitch.IsChecked == true;
        var ok = AutoStart.Set(want);
        if (!ok)
        {
            // 写注册表失败（被安全软件拦）：把开关拨回去，不能显示成"开了"
            _loading = true;
            AutoStartSwitch.IsChecked = !want;
            _loading = false;
            StatusText.Text = "写注册表失败，开机自启没改成功（检查安全软件拦截）";
            return;
        }
        AppSettings.Current.AutoStart = want;
        Touch(true);
        StatusText.Text = want ? "已开启开机自启" : "已关闭开机自启";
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

    private void OnResetClick(object sender, RoutedEventArgs e)
    {
        AppSettings.Current.ResetToDefault();
        LoadSettingsIntoUi();
        StatusText.Text = "外观已恢复默认（开机自启保持你原来的选择）";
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

    protected override void OnClosed(EventArgs e)
    {
        _saveTimer.Stop();
        base.OnClosed(e);
    }
}
