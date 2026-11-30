using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace MacDockPrototype;

/// <summary>
/// 启动台（macOS Launchpad 的简化版）：全屏半透明背景 + 应用网格 + 顶部搜索。
/// 点击图标启动应用并关闭；Esc / 点空白处关闭；打开缩放淡入，关闭淡出。
/// </summary>
internal sealed class LaunchpadWindow : Window
{
    private sealed class AppItem
    {
        public required string Name { get; init; }
        public required string Path { get; init; }
        public string? Exe { get; init; }
    }

    private static readonly Dictionary<string, ImageSource?> IconCache = new(StringComparer.OrdinalIgnoreCase);

    private readonly List<AppItem> _all;
    private readonly WrapPanel _grid = new();
    private readonly TextBox _search;
    private readonly ScaleTransform _zoom = new(0.94, 0.94);
    private readonly List<(Image Img, string Path)> _slots = new();
    private int _loadVersion;
    private bool _closing;

    public LaunchpadWindow(IEnumerable<(string Name, string Path, string? Exe)> apps)
    {
        _all = apps.Select(a => new AppItem { Name = a.Name, Path = a.Path, Exe = a.Exe }).ToList();

        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = true;
        ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = 0;
        Top = 0;
        Width = SystemParameters.PrimaryScreenWidth;
        Height = SystemParameters.PrimaryScreenHeight;

        var root = new Grid { RenderTransform = _zoom, RenderTransformOrigin = new Point(0.5, 0.5) };

        // 背景：半透明深色，点击空白关闭
        var backdrop = new Border
        {
            Background = new LinearGradientBrush(
                Color.FromArgb(0xE9, 0x10, 0x10, 0x16),
                Color.FromArgb(0xEE, 0x07, 0x07, 0x0B), 90)
        };
        backdrop.MouseLeftButtonUp += (_, _) => CloseAnimated();
        root.Children.Add(backdrop);

        // 搜索框
        _search = new TextBox
        {
            Width = 340,
            Height = 40,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 36, 0, 0),
            FontSize = 14,
            Foreground = Brushes.White,
            CaretBrush = Brushes.White,
            Background = new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(16, 0, 16, 0),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        // 圆角 + 占位提示
        var searchTemplate = new ControlTemplate(typeof(TextBox));
        var searchBorder = new FrameworkElementFactory(typeof(Border));
        searchBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(20));
        searchBorder.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(TextBox.BackgroundProperty));
        searchBorder.SetValue(Border.PaddingProperty, new TemplateBindingExtension(TextBox.PaddingProperty));
        var scrollHost = new FrameworkElementFactory(typeof(ScrollViewer));
        scrollHost.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Hidden);
        scrollHost.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Hidden);
        scrollHost.SetValue(FrameworkElement.NameProperty, "PART_ContentHost");
        searchBorder.AppendChild(scrollHost);
        searchTemplate.VisualTree = searchBorder;
        _search.Template = searchTemplate;
        _search.TextChanged += (_, _) => RebuildGrid(_search.Text);
        root.Children.Add(_search);

        // 网格
        _grid.HorizontalAlignment = HorizontalAlignment.Center;
        _grid.Margin = new Thickness(0, 96, 0, 24);
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = _grid,
            Margin = new Thickness(0, 0, 0, 0)
        };
        root.Children.Add(scroll);

        Content = root;
        RebuildGrid("");

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseAnimated();
            }
        };
    }

    /// <summary>缩放淡入。</summary>
    public void ShowAnimated()
    {
        Opacity = 0;
        Show();
        Activate();
        var fade = new DoubleAnimation(1, TimeSpan.FromMilliseconds(140));
        var zoom = new DoubleAnimation(1, TimeSpan.FromMilliseconds(190))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        BeginAnimation(OpacityProperty, fade);
        _zoom.BeginAnimation(ScaleTransform.ScaleXProperty, zoom);
        _zoom.BeginAnimation(ScaleTransform.ScaleYProperty, zoom);
        LoadIconsAsync();
    }

    /// <summary>淡出后关闭。</summary>
    public void CloseAnimated()
    {
        if (_closing) return;
        _closing = true;
        var fade = new DoubleAnimation(0, TimeSpan.FromMilliseconds(110));
        fade.Completed += (_, _) =>
        {
            try { Close(); } catch { /* 已关闭 */ }
        };
        BeginAnimation(OpacityProperty, fade);
    }

    private void RebuildGrid(string filter)
    {
        _grid.Children.Clear();
        _slots.Clear();
        var keyword = (filter ?? "").Trim();

        foreach (var app in _all)
        {
            if (keyword.Length > 0 &&
                app.Name.IndexOf(keyword, StringComparison.CurrentCultureIgnoreCase) < 0) continue;

            var image = new Image
            {
                Width = 88,
                Height = 88,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.Linear);

            var label = new TextBlock
            {
                Text = app.Name,
                FontSize = 12.5,
                Foreground = new SolidColorBrush(Color.FromArgb(0xF2, 0xFF, 0xFF, 0xFF)),
                TextAlignment = TextAlignment.Center,
                TextWrapping = TextWrapping.Wrap,
                MaxHeight = 34,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(4, 6, 4, 0)
            };

            var cell = new Grid { Width = 132, Height = 150 };
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Top };
            stack.Children.Add(image);
            cell.Children.Add(stack);
            cell.Children.Add(label);
            cell.Background = Brushes.Transparent;
            cell.Cursor = Cursors.Hand;
            cell.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                Launch(app);
            };
            // 悬停轻微放大（CSS 风格，用动画做）
            cell.MouseEnter += (_, _) =>
            {
                var t = new ScaleTransform(1.0, 1.0);
                cell.RenderTransform = t;
                cell.RenderTransformOrigin = new Point(0.5, 0.4);
                var a = new DoubleAnimation(1.06, TimeSpan.FromMilliseconds(90));
                t.BeginAnimation(ScaleTransform.ScaleXProperty, a);
                t.BeginAnimation(ScaleTransform.ScaleYProperty, a);
            };
            cell.MouseLeave += (_, _) =>
            {
                if (cell.RenderTransform is ScaleTransform t)
                {
                    var a = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(110));
                    t.BeginAnimation(ScaleTransform.ScaleXProperty, a);
                    t.BeginAnimation(ScaleTransform.ScaleYProperty, a);
                }
            };

            _grid.Children.Add(cell);
            _slots.Add((image, app.Exe ?? app.Path));
        }
        LoadIconsAsync();
    }

    private void LoadIconsAsync()
    {
        var version = ++_loadVersion;
        var slots = _slots.ToList();
        Task.Run(() =>
        {
            foreach (var (img, path) in slots)
            {
                if (version != _loadVersion) return;
                if (!IconCache.TryGetValue(path, out var icon))
                {
                    icon = Shortcuts.IconForPath(path);
                    IconCache[path] = icon;
                }
                if (icon == null) continue;
                var captured = icon;
                Dispatcher.BeginInvoke(new Action(() =>
                {
                    if (version != _loadVersion) return;
                    try { img.Source = captured; } catch { /* 窗口已关 */ }
                }));
            }
        });
    }

    private void Launch(AppItem app)
    {
        try
        {
            var target = !string.IsNullOrEmpty(app.Exe) ? app.Exe : app.Path;
            if (!string.IsNullOrEmpty(target))
                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"launchpad: start failed {app.Name} {ex.Message}");
        }
        CloseAnimated();
    }
}
