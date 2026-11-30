using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace MacDockPrototype;

/// <summary>
/// 启动台（macOS Launchpad 风格）：全屏半透明背景 + 大图标分页网格 + 分类标签 + 搜索。
/// 左右拖拽/滚轮/方向键翻页，底部页面圆点；点击图标启动并关闭；Esc/点空白关闭。
/// </summary>
internal sealed class LaunchpadWindow : Window
{
    private sealed class AppItem
    {
        public required string Name { get; init; }
        public required string Path { get; init; }
        public string? Exe { get; init; }
        public string Category { get; init; } = "其他";
    }

    private static readonly Dictionary<string, ImageSource?> IconCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly string[] CategoryNames = { "全部", "影音", "办公", "开发", "工具", "游戏", "其他" };

    private const int Cols = 8;
    private const int Rows = 5;
    private const double CellW = 152;
    private const double CellH = 174;
    private const double IconSize = 116;

    private readonly List<AppItem> _all;
    private readonly List<AppItem> _filtered = new();
    private readonly Border _viewport;
    private readonly Canvas _pages = new();
    private readonly TranslateTransform _slide = new(0, 0);
    private readonly TextBox _search;
    private readonly TextBlock _placeholder;
    private readonly StackPanel _cats = new();
    private readonly StackPanel _dots = new();
    private readonly TextBlock _empty;
    private readonly ScaleTransform _zoom = new(0.96, 0.96);
    private readonly List<Border> _dotList = new();
    private readonly List<(Image Img, string Path)> _slots = new();

    private int _page;
    private double _pageW;
    private double _viewportH;
    private string _category = "全部";
    private bool _closing;
    private bool _pageDragging;
    private double _pageDragStartX;
    private double _pageDragStartOffset;
    private int _loadVersion;

    public LaunchpadWindow(IEnumerable<(string Name, string Path, string? Exe)> apps)
    {
        _all = apps.Select(a => new AppItem
        {
            Name = a.Name,
            Path = a.Path,
            Exe = a.Exe,
            Category = Classify(a.Name, a.Exe)
        }).ToList();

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
        _pageW = Width;
        _viewportH = Math.Max(200, Height - 210);

        var root = new Grid { RenderTransform = _zoom, RenderTransformOrigin = new Point(0.5, 0.5) };

        // 背景：接近 macOS 的深色半透明（WPF 无法模糊背后桌面，用暗色渐变代替）
        var backdrop = new Border
        {
            Background = new LinearGradientBrush(
                Color.FromArgb(0xE6, 0x12, 0x12, 0x1A),
                Color.FromArgb(0xF0, 0x05, 0x05, 0x09), 90)
        };
        backdrop.MouseLeftButtonUp += (_, _) => CloseAnimated();
        root.Children.Add(backdrop);

        var content = new Grid();
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        content.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 顶部：搜索框 + 分类标签
        var top = new StackPanel { Margin = new Thickness(0, 34, 0, 8) };

        var searchWrap = new Grid { Width = 360, HorizontalAlignment = HorizontalAlignment.Center };
        _search = new TextBox
        {
            Height = 42,
            FontSize = 14,
            Foreground = Brushes.White,
            CaretBrush = Brushes.White,
            Background = new SolidColorBrush(Color.FromArgb(0x2A, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(0),
            Padding = new Thickness(40, 0, 16, 0),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        var searchTemplate = new ControlTemplate(typeof(TextBox));
        var searchBorder = new FrameworkElementFactory(typeof(Border));
        searchBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(21));
        searchBorder.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(TextBox.BackgroundProperty));
        searchBorder.SetValue(Border.PaddingProperty, new TemplateBindingExtension(TextBox.PaddingProperty));
        var searchScroll = new FrameworkElementFactory(typeof(ScrollViewer));
        searchScroll.SetValue(ScrollViewer.HorizontalScrollBarVisibilityProperty, ScrollBarVisibility.Hidden);
        searchScroll.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Hidden);
        searchScroll.SetValue(FrameworkElement.NameProperty, "PART_ContentHost");
        searchBorder.AppendChild(searchScroll);
        searchTemplate.VisualTree = searchBorder;
        _search.Template = searchTemplate;
        _search.TextChanged += (_, _) =>
        {
            _placeholder.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            ApplyFilter();
        };
        searchWrap.Children.Add(_search);

        var mag = new TextBlock
        {
            Text = "\uE71E",
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 15,
            Foreground = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF)),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(15, 0, 0, 0),
            IsHitTestVisible = false
        };
        searchWrap.Children.Add(mag);

        _placeholder = new TextBlock
        {
            Text = "搜索应用",
            FontSize = 13.5,
            Foreground = new SolidColorBrush(Color.FromArgb(0x80, 0xFF, 0xFF, 0xFF)),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(40, 0, 0, 0),
            IsHitTestVisible = false
        };
        searchWrap.Children.Add(_placeholder);
        top.Children.Add(searchWrap);

        _cats.HorizontalAlignment = HorizontalAlignment.Center;
        _cats.Margin = new Thickness(0, 14, 0, 0);
        top.Children.Add(_cats);
        BuildCategoryChips();
        content.Children.Add(top);
        Grid.SetRow(top, 0);

        // 中间：分页视口
        _viewport = new Border
        {
            ClipToBounds = true,
            Background = Brushes.Transparent,
            Height = _viewportH
        };
        _pages.RenderTransform = _slide;
        _viewport.Child = _pages;
        content.Children.Add(_viewport);
        Grid.SetRow(_viewport, 1);

        // 底部：页面圆点 / 空状态
        var bottom = new StackPanel
        {
            Height = 56,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        _dots.Orientation = Orientation.Horizontal;
        _dots.HorizontalAlignment = HorizontalAlignment.Center;
        _dots.VerticalAlignment = VerticalAlignment.Center;
        _empty = new TextBlock
        {
            Text = "没有找到应用",
            FontSize = 14,
            Foreground = new SolidColorBrush(Color.FromArgb(0x99, 0xFF, 0xFF, 0xFF)),
            HorizontalAlignment = HorizontalAlignment.Center,
            Visibility = Visibility.Collapsed
        };
        bottom.Children.Add(_empty);
        bottom.Children.Add(_dots);
        content.Children.Add(bottom);
        Grid.SetRow(bottom, 2);

        root.Children.Add(content);
        Content = root;

        // 翻页交互：拖拽 / 滚轮 / 方向键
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
            if (!_pageDragging && Math.Abs(dx) > 12) _pageDragging = true;
            if (!_pageDragging) return;
            var max = Math.Max(0, (_dotList.Count - 1) * _pageW);
            _slide.BeginAnimation(TranslateTransform.XProperty, null);
            _slide.X = Math.Clamp(_pageDragStartOffset + dx, -max, 0);
        };
        _viewport.MouseLeftButtonUp += (_, e) =>
        {
            if (!_pageDragging) return;
            var dx = e.GetPosition(this).X - _pageDragStartX;
            _pageDragging = false;
            if (dx < -_pageW * 0.12) GoToPage(_page + 1);
            else if (dx > _pageW * 0.12) GoToPage(_page - 1);
            else GoToPage(_page);
        };
        _viewport.PreviewMouseWheel += (_, e) =>
        {
            if (e.Delta < 0) GoToPage(_page + 1);
            else GoToPage(_page - 1);
            e.Handled = true;
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                CloseAnimated();
            }
            else if (e.Key == Key.Right && !_search.IsKeyboardFocusWithin)
            {
                GoToPage(_page + 1);
                e.Handled = true;
            }
            else if (e.Key == Key.Left && !_search.IsKeyboardFocusWithin)
            {
                GoToPage(_page - 1);
                e.Handled = true;
            }
        };

        ApplyFilter();
    }

    /// <summary>打开：缩放淡入 + 聚焦搜索框。</summary>
    public void ShowAnimated()
    {
        Opacity = 0;
        Show();
        Activate();
        var fade = new DoubleAnimation(1, TimeSpan.FromMilliseconds(140));
        var zoom = new DoubleAnimation(1, TimeSpan.FromMilliseconds(200))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        BeginAnimation(OpacityProperty, fade);
        _zoom.BeginAnimation(ScaleTransform.ScaleXProperty, zoom);
        _zoom.BeginAnimation(ScaleTransform.ScaleYProperty, zoom);
        RebuildPages();
        LoadIconsAsync();
    }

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

    // ---------------- 分类 / 过滤 ----------------

    private void BuildCategoryChips()
    {
        foreach (var name in CategoryNames)
        {
            var chip = new Border
            {
                CornerRadius = new CornerRadius(14),
                Padding = new Thickness(14, 6, 14, 6),
                Margin = new Thickness(4, 0, 4, 0),
                Background = new SolidColorBrush(Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF)),
                Child = new TextBlock
                {
                    Text = name,
                    FontSize = 12.5,
                    Foreground = new SolidColorBrush(Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF))
                },
                Cursor = Cursors.Hand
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
            var selected = i < CategoryNames.Length && CategoryNames[i] == _category;
            chip.Background = new SolidColorBrush(selected
                ? Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF)
                : Color.FromArgb(0x1E, 0xFF, 0xFF, 0xFF));
            text.Foreground = new SolidColorBrush(selected
                ? Color.FromArgb(0xFF, 0x1A, 0x1A, 0x22)
                : Color.FromArgb(0xE6, 0xFF, 0xFF, 0xFF));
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
            if (keyword.Length > 0 && app.Name.IndexOf(keyword, StringComparison.CurrentCultureIgnoreCase) < 0) continue;
            _filtered.Add(app);
        }
        _page = 0;
        _slide.BeginAnimation(TranslateTransform.XProperty, null);
        _slide.X = 0;
        RebuildPages();
        LoadIconsAsync();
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

        var perPage = Cols * Rows;
        var pageCount = Math.Max(1, (_filtered.Count + perPage - 1) / perPage);
        var gridW = Cols * CellW;
        var startX = Math.Max(24, (_pageW - gridW) / 2);
        var startY = 10.0;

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
                var col = slot % Cols;
                var row = slot / Cols;

                var image = new Image
                {
                    Width = IconSize,
                    Height = IconSize,
                    Stretch = Stretch.Uniform,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.Linear);

                var label = new TextBlock
                {
                    Text = app.Name,
                    FontSize = 12.5,
                    Foreground = new SolidColorBrush(Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF)),
                    TextAlignment = TextAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    MaxHeight = 34,
                    Width = CellW - 16,
                    Margin = new Thickness(0, 8, 0, 0)
                };

                var stack = new StackPanel { Width = CellW, HorizontalAlignment = HorizontalAlignment.Center };
                stack.Children.Add(image);
                stack.Children.Add(label);

                var cell = new Border
                {
                    Width = CellW,
                    Height = CellH,
                    Background = Brushes.Transparent,
                    CornerRadius = new CornerRadius(16),
                    Child = stack,
                    Cursor = Cursors.Hand
                };
                cell.MouseEnter += (_, _) =>
                {
                    cell.Background = new SolidColorBrush(Color.FromArgb(0x16, 0xFF, 0xFF, 0xFF));
                };
                cell.MouseLeave += (_, _) =>
                {
                    cell.Background = Brushes.Transparent;
                };
                // 按下/抬起位移很小才算点击（拖拽翻页时不误触发）
                Point downPoint = default;
                cell.PreviewMouseLeftButtonDown += (_, e) => downPoint = e.GetPosition(cell);
                cell.MouseLeftButtonUp += (_, e) =>
                {
                    var up = e.GetPosition(cell);
                    if (Math.Abs(up.X - downPoint.X) > 6 || Math.Abs(up.Y - downPoint.Y) > 6) return;
                    e.Handled = true;
                    Launch(app);
                };

                Canvas.SetLeft(cell, startX + col * CellW);
                Canvas.SetTop(cell, startY + row * CellH);
                pageCanvas.Children.Add(cell);
                _slots.Add((image, app.Exe ?? app.Path));
            }

            var dot = new Border
            {
                Width = 7,
                Height = 7,
                CornerRadius = new CornerRadius(3.5),
                Margin = new Thickness(0, 0, 8, 0),
                Background = new SolidColorBrush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF))
            };
            _dots.Children.Add(dot);
            _dotList.Add(dot);
        }
        UpdateDots();
    }

    private void UpdateDots()
    {
        for (var i = 0; i < _dotList.Count; i++)
        {
            var active = i == _page;
            _dotList[i].Background = new SolidColorBrush(active
                ? Color.FromArgb(0xF0, 0xFF, 0xFF, 0xFF)
                : Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF));
        }
    }

    private void GoToPage(int page)
    {
        if (_dotList.Count == 0) return;
        _page = Math.Clamp(page, 0, _dotList.Count - 1);
        var target = -_page * _pageW;
        var anim = new DoubleAnimation(target, TimeSpan.FromMilliseconds(260))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        _slide.BeginAnimation(TranslateTransform.XProperty, anim);
        UpdateDots();
    }

    private void LoadIconsAsync()
    {
        var version = ++_loadVersion;
        var slots = _slots.ToList();
        if (slots.Count == 0) return;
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
            RunLog.AppendFly($"launchpad: launch {app.Name}");
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"launchpad: start failed {app.Name} {ex.Message}");
        }
        CloseAnimated();
    }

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
