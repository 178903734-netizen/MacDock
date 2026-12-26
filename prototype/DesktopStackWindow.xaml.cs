using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace MacDockPrototype;

internal partial class DesktopStackWindow : Window
{
    readonly DesktopCatalog desktop;
    DesktopCatalog catalog;
    readonly Stack<string> folders = new();
    readonly DispatcherTimer tick = new() { Interval = TimeSpan.FromSeconds(1) };
    readonly HashSet<Image> images = new();
    readonly Dictionary<DesktopFile,Task<ImageSource?>> loaded = new();
    static readonly SemaphoreSlim imageSlots = new(3);
    readonly CancellationTokenSource lifetime = new();
    readonly ScaleTransform zoom = new();
    int sort, modal;
    bool dragging, dismissing, pendingUpdate, springLoaded;
    DesktopFile[] shown = Array.Empty<DesktopFile>();
    long hoverUntil;
    double maxHeight, bottom;
    public event Action? RestoreRequested;
    public event Action<string[]>? RecycleRequested;

    internal DesktopStackWindow(DesktopCatalog source)
    {
        desktop = catalog = source;
        InitializeComponent();
        SystemAppearance.Refresh();
        bool light = SystemAppearance.IsLight;
        void ColorKey(string key, string day, string night) =>
            Resources[key] = new SolidColorBrush((Color)ColorConverter.ConvertFromString(light ? day : night));
        ColorKey("Ink", "#172238", "#F9FBFF");
        ColorKey("Muted", "#4F6079", "#CFD8E8");
        ColorKey("Accent", "#0064CD", "#83C6FF");
        ColorKey("Well", "#15092D65", "#37000613");
        ColorKey("Tile", "#96FFFFFF", "#17FFFFFF");
        ColorKey("Line", "#21748BAA", "#2BFFFFFF");
        ColorKey("Hot", "#DBFFFFFF", "#30FFFFFF");
        ColorKey("Chosen", "#3B439EFF", "#594084D5");
        ColorKey("Bubble", "#F3F8FF", "#273951");
        Sheet.RenderTransform = zoom;
        Emblem.Source = DesktopStackArt.Folder();
        catalog.Updated += Update;
        Files.AddHandler(ScrollViewer.ScrollChangedEvent, new ScrollChangedEventHandler((_,_) => LoadVisible()));
        PreviewKeyDown += Keys;
        PreviewMouseLeftButtonDown += Press;
        PreviewMouseLeftButtonUp += Release;
        PreviewMouseRightButtonUp += Context;
        PreviewMouseMove += Move;
        DragOver += DraggingOver;
        DragLeave += (_,_) => DropCue.Visibility = Visibility.Collapsed;
        Drop += Dropped;
        Activated += (_,_) => springLoaded = false;
        Deactivated += (_,_) => Dispatcher.InvokeAsync(CheckFocus, DispatcherPriority.Background);
        Closed += (_,_) =>
        {
            tick.Stop();
            catalog.Updated -= Update;
            if (catalog != desktop) catalog.Dispose();
            lifetime.Cancel();
            images.Clear();
            loaded.Clear();
        };
        tick.Tick += (_,_) =>
        {
            if (pressed != null && Mouse.LeftButton == MouseButtonState.Released) EndPress();
            if (springLoaded && Environment.TickCount64 > hoverUntil) Dismiss();
            if (DateTime.Now.Second == 0 && !dragging && pressed == null) Latest.Items.Refresh();
            CheckFocus();
        };
    }

    void CheckFocus()
    {
        if (!IsActive && !springLoaded && !dragging && modal == 0 && OwnedWindows.Count == 0) Dismiss();
    }

    internal void Present(double center, double edge, Rect screen, double dpi, bool onDrag)
    {
        springLoaded = onDrag;
        ShowActivated = !onDrag;
        KeepOpen();
        Width = Math.Min(574, screen.Width);
        Left = Math.Clamp(center - Width / 2, screen.Left, screen.Right - Width);
        bottom = edge + 14;
        maxHeight = Math.Max(200, bottom - screen.Top - 32);
        Sheet.RenderTransformOrigin = new Point(Math.Clamp((center - Left - 17) / (Width - 34), 0, 1), 1);
        RefreshList();
        var background = GlassCapture.CaptureBlurred((int)((Left+17)*dpi), (int)((Top+16)*dpi),
            (int)((Width-34)*dpi), (int)((Height-36)*dpi));
        var light = SystemAppearance.IsLight;
        Glass.Background = background == null ? (Brush)Resources["Bubble"] : new ImageBrush(background);
        Surface.Background = new LinearGradientBrush(
            (Color)ColorConverter.ConvertFromString(light ? "#E9F9FBFF" : "#E22A3548"),
            (Color)ColorConverter.ConvertFromString(light ? "#DAE9EFFA" : "#E3121926"), 80);
        Sheet.Opacity = 0;
        Show();
        if (!onDrag) { Activate(); Files.Focus(); }
        Animate(true);
        tick.Start();
        catalog.Refresh();
    }

    public void KeepOpen() => hoverUntil = Environment.TickCount64 + 1700;
    public void Dismiss()
    {
        if (dismissing || !IsVisible) return;
        dismissing = true;
        IsHitTestVisible = false;
        Animate(false);
    }

    void Animate(bool show)
    {
        var duration = TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? (show ? 215 : 110) : 1);
        var motion = new DoubleAnimation(show ? .82 : zoom.ScaleX, show ? 1 : .92, duration)
        {
            EasingFunction = show ? new BackEase { Amplitude = .42, EasingMode = EasingMode.EaseOut }
                : new QuadraticEase { EasingMode = EasingMode.EaseIn }
        };
        zoom.BeginAnimation(ScaleTransform.ScaleXProperty, motion);
        zoom.BeginAnimation(ScaleTransform.ScaleYProperty, motion);
        var fade = new DoubleAnimation(show ? 0 : Sheet.Opacity, show ? 1 : 0, duration)
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        if (!show) fade.Completed += (_,_) => { if (IsVisible) Close(); };
        Sheet.BeginAnimation(OpacityProperty, fade);
    }

    void Update(DesktopCatalog.Snapshot snapshot)
    {
        if (modal > 0 || dragging || pressed != null) { pendingUpdate = true; return; }
        if (!snapshot.Items.SequenceEqual(shown) || snapshot.Incomplete || pendingUpdate || shown.Length == 0
            || Status.Text == "部分目录不可用") RefreshList();
    }

    void RefreshList()
    {
        pendingUpdate = false;
        var selection = Selected().Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var snapshot = catalog.Current;
        shown = snapshot?.Items ?? Array.Empty<DesktopFile>();
        var q = Query.Text.Trim();
        var filtered = shown.Where(x => x.Name.Contains(q, StringComparison.CurrentCultureIgnoreCase));
        var list = (sort switch
        {
            1 => filtered.OrderBy(x => x.Label, StringComparer.CurrentCultureIgnoreCase),
            2 => filtered.OrderByDescending(x => x.Modified),
            3 => filtered.OrderBy(x => x.Folder ? "" : Path.GetExtension(x.Path), StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Name),
            _ => filtered
        }).ToArray();
        Count.Text = shown.Length + " 项";
        Heading.Text = q.Length == 0 ? "全部文件" : $"搜索结果  ·  {list.Length}";
        Empty.Text = snapshot == null ? "正在读取…" : list.Length > 0 ? "" : snapshot.Incomplete ? "无法读取，请检查文件夹权限"
            : q.Length > 0 ? "没有匹配的文件" : catalog == desktop ? "桌面很干净，拖入文件即可添加" : "此文件夹为空";
        var recent = catalog == desktop && shown.Length > 0 && maxHeight >= 380;
        Fresh.Visibility = recent && q.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Latest.ItemsSource = recent ? shown.Take(3).ToArray() : null;
        // 搜索和排序期间面板高度不变，输入框不会在光标下面跳动。
        if (!IsVisible || catalog == desktop && q.Length == 0)
        {
            Height = Math.Min(maxHeight, 194 + (recent ? 104 : 0) + Math.Clamp((shown.Length + 4) / 5, 1, 3) * 92);
            Top = bottom - Height;
        }
        Files.ItemsSource = list;
        foreach (var item in list.Where(f => selection.Contains(f.Path))) Files.SelectedItems.Add(item);
        // 刚新建的项目：等目录扫描把它带进快照后再选中它（扫描是异步的，先到的一帧可能还没有它）
        if (pendingNewPath != null)
        {
            var created = list.FirstOrDefault(f => string.Equals(f.Path, pendingNewPath, StringComparison.OrdinalIgnoreCase));
            if (created != null)
            {
                pendingNewPath = null;
                Files.SelectedItem = created;
                Files.ScrollIntoView(created);
            }
        }
        UpdateStatus();
        Dispatcher.InvokeAsync(LoadVisible, DispatcherPriority.Loaded);
    }

    void SelectionChanged(object sender, SelectionChangedEventArgs e) => UpdateStatus();
    void UpdateStatus()
    {
        if (Status == null) return;
        Status.Text = Files.SelectedItems.Count > 0 ? $"已选 {Files.SelectedItems.Count} 项"
            : catalog.Current?.Incomplete == true ? "部分目录不可用" : "";
    }

    void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsInitialized) return;
        Hint.Visibility = Query.Text.Length == 0 ? Visibility.Visible : Visibility.Hidden;
        ClearSearch.Visibility = Query.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RefreshList();
        if (Files.Items.Count > 0) Files.ScrollIntoView(Files.Items[0]);
    }
    void ClearQuery(object sender, RoutedEventArgs e) { Query.Clear(); Query.Focus(); }
    void SortClicked(object sender, RoutedEventArgs e)
    {
        var menu = DockWindow.CreateMenu();
        string[] names = ["按添加时间", "按名称", "按修改时间", "按类型"];
        for (int i = 0; i < names.Length; i++)
        {
            int index = i;
            MenuAction(menu, (i == sort ? "✓   " : "     ") + names[i], () =>
            {
                sort = index;
                Sorting.Text = names[index];
                RefreshList();
                if (Files.Items.Count > 0) Files.ScrollIntoView(Files.Items[0]);
            });
        }
        Popup(menu);
    }

    void LoadArt(object sender, RoutedEventArgs e)
    {
        var image = (Image)sender;
        if (images.Add(image)) image.Unloaded += UnloadArt;
        TryLoad(image);
    }
    void UnloadArt(object sender, RoutedEventArgs e)
    {
        var image = (Image)sender;
        images.Remove(image);
        image.Unloaded -= UnloadArt;
    }
    void ArtChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        var image = (Image)sender;
        image.Source = null;
        if (image.IsLoaded) TryLoad(image);
    }
    void LoadVisible()
    {
        if (IsVisible && !dismissing) foreach (var image in images.ToArray()) TryLoad(image);
    }
    async void TryLoad(Image image)
    {
        if (image.Source != null || image.Tag != null || image.DataContext is not DesktopFile file
            || !image.IsVisible || !Sheet.IsAncestorOf(image)) return;
        var y = image.TranslatePoint(new Point(), Sheet).Y;
        if (y < -50 || y > Height) return;
        image.Tag = file;
        try
        {
            if (!loaded.TryGetValue(file, out var task)) loaded[file] = task = ReadIcon(file);
            var result = await task;
            if (ReferenceEquals(image.DataContext, file) && !lifetime.IsCancellationRequested) image.Source = result;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { RunLog.AppendFly("desktop icon: " + ex.GetType().Name); }
        finally { image.Tag = null; if (!ReferenceEquals(image.DataContext, file) && image.IsLoaded) TryLoad(image); }
    }
    async Task<ImageSource?> ReadIcon(DesktopFile file)
    {
        var token = lifetime.Token;
        await imageSlots.WaitAsync(token);
        try { return await Task.Run(() => DesktopStackArt.Load(file), token); }
        finally { imageSlots.Release(); }
    }
}
