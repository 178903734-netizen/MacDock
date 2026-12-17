using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace MacDockPrototype;

public partial class DockWindow
{
    DesktopCatalog? _desktopCatalog;
    DockEntry? _desktopEntry;
    DesktopStackWindow? _desktopPanel;
    Window? _arrivalCard;
    bool _desktopUnread;
    DesktopFile[] _desktopWanted = [], _desktopFiles = [];
    BitmapSource[] _desktopCards = [];
    bool _desktopLoading, _desktopArrival;
    readonly DispatcherTimer _desktopPoll = new() { Interval = TimeSpan.FromSeconds(2) };
    readonly DispatcherTimer _desktopDrag = new() { Interval = TimeSpan.FromMilliseconds(540) };

    void StartDesktopStack()
    {
        _desktopCatalog = new DesktopCatalog(Dispatcher);
        _desktopCatalog.Updated += DesktopUpdated;
        DesktopIcons.VisibilityChanged += SyncDesktopStack;
        _desktopPoll.Tick += (_,_) => SyncDesktopStack();
        _desktopPoll.Start();
        _desktopDrag.Tick += (_,_) =>
        {
            if (_desktopPanel == null && IsLeftButtonPhysicallyDown()) ToggleDesktopStack(true);
            else if (!IsLeftButtonPhysicallyDown()) HoverDesktopStack(false);
            _desktopPanel?.KeepOpen();
        };
        SyncDesktopStack();
    }

    void CloseDesktopOverlays()
    {
        HoverDesktopStack(false);
        _arrivalCard?.Close();
        _desktopPanel?.Dismiss();
    }

    void StopDesktopStack()
    {
        DesktopIcons.VisibilityChanged -= SyncDesktopStack;
        _desktopPoll.Stop();
        _desktopDrag.Stop();
        _desktopCatalog?.Dispose();
        _desktopCatalog = null;
        ClearDesktopCards();
        _desktopPanel?.Close();
        _arrivalCard?.Close();
    }

    void SyncDesktopStack()
    {
        if (_exiting || _dragging || _dragArmed || _layingOut || _desktopCatalog == null) return;
        if (_arrivalCard != null && !AppSettings.Current.DesktopArrivalCard) _arrivalCard.Close();
        var list = DesktopIcons.FindListView();
        if (list == IntPtr.Zero) return;
        var visible = Native.IsWindowVisible(list);
        if (_desktopPanel != null) _desktopPanel.RestoreButton.Visibility = visible ? Visibility.Collapsed : Visibility.Visible;
        SetDesktopStack(!visible || AppSettings.Current.AlwaysShowDesktopStack);
    }

    void SetDesktopStack(bool show)
    {
        if (show == (_desktopEntry != null)) return;
        if (!show)
        {
            CloseDesktopOverlays();
            // 取消读取，已画出的三张随入口一起淡出，别在最后一刻闪回空文件夹。
            _desktopWanted = [];
            var old = _desktopEntry!;
            _desktopEntry = null;
            FadeOutAndRemove(old);
            if (!_entries.Contains(old)) ClearDesktopCards();
            return;
        }
        var trash = _entries.FindIndex(x => x.IsTrash);
        if (trash < 0 || _entries.Any(x => x.IsDesktop)) return;
        _desktopEntry = new DockEntry { Name = "桌面文件", Icon = DesktopStackArt.Folder(), IsDesktop = true };
        _gpu?.PreCaptureSettle();
        _entries.Insert(trash, _desktopEntry);
        AddVisualsFor(new[] { _desktopEntry });
        LayoutVisuals();
        FadeInEntry(_desktopEntry);
        if (_desktopCatalog?.Current is { } current) RefreshDesktopCards(current);
    }

    void RestoreDesktopIcons()
    {
        if (DesktopIcons.SetVisible(true)) _desktopPanel?.Dismiss();
        else ShowDesktopError("无法恢复桌面图标，请检查资源管理器的桌面显示设置。");
    }

    void DesktopUpdated(DesktopCatalog.Snapshot snapshot)
    {
        if (_desktopEntry == null || _exiting) return;
        // 删除、重命名、原地改图和首次扫描也要更新封面，但不能当作刚下载。
        bool notify = snapshot.Arrivals.Length > 0 &&
            (_desktopPanel == null || _desktopPanel.BackButton.Visibility == Visibility.Visible);
        if (notify)
        {
            _desktopUnread = true;
            _desktopArrival = snapshot.Items.Length > 0 && snapshot.Arrivals.Contains(snapshot.Items[0]);
        }
        RefreshDesktopCards(snapshot);
        if (!notify) return;
        PaintDesktopStack();
        if (_desktopPanel != null) return;
        if (_parkedForTaskbar || _hiddenForFullscreen || _sliding || _launchpad?.IsVisible == true) return;
        BounceEntry(_desktopEntry, 1);
        if (AppSettings.Current.DesktopArrivalCard && _previewEntry == null && !_dragging)
            ShowArrival(snapshot.Arrivals);
    }

    void ClearDesktopCards()
    {
        _desktopUnread = _desktopArrival = false;
        _desktopWanted = _desktopFiles = [];
        _desktopCards = [];
        _gpu?.SetDesktopLayers(_desktopCards,false,false,false);
    }

    void RefreshDesktopCards(DesktopCatalog.Snapshot snapshot)
    {
        var recent = snapshot.Items.Take(DesktopStackArt.MaxCards).ToArray();
        if (recent.Length == 0) { ClearDesktopCards(); return; }
        if (recent.SequenceEqual(_desktopWanted)) return;
        _desktopWanted = recent;
        if (!_desktopLoading) _ = LoadDesktopCardsAsync();
    }

    // 只保留当前三张，下一次更新按 DesktopFile（含时间和大小）复用。慢速 Shell
    // 调用期间到达的更新合并成最后一批，旧结果不得覆盖新封面或已隐藏的入口。
    async Task LoadDesktopCardsAsync()
    {
        _desktopLoading = true;
        try
        {
            while (_desktopEntry != null && !_exiting && _desktopWanted.Length > 0)
            {
                var wanted = _desktopWanted;
                var cards = new BitmapSource[wanted.Length];
                for (int i=0; i<wanted.Length; i++)
                {
                    int old = Array.IndexOf(_desktopFiles,wanted[i]);
                    if (old >= 0) { cards[i] = _desktopCards[old]; continue; }
                    var file = wanted[i];
                    ImageSource? art = null;
                    try { art = await Task.Run(() => DesktopStackArt.Load(file)); }
                    catch (Exception) { /* Shell 没有可用缩略图时使用通用卡片。 */ }
                    if (wanted != _desktopWanted || _exiting) break;
                    cards[i] = DesktopStackArt.Card(file,art);
                }
                if (wanted != _desktopWanted || _exiting) continue;
                var initial = _desktopFiles.Length == 0;
                _desktopFiles = wanted;
                _desktopCards = cards;
                PaintDesktopStack(_desktopArrival && _desktopUnread);
                if (initial) RunLog.AppendFly($"desktop cards: ready count={cards.Length} gpu={_gpu != null}");
                _desktopArrival = false;
                break;
            }
        }
        catch (Exception ex)
        {
            _desktopWanted = [];
            RunLog.AppendFly("desktop cards: " + ex.GetType().Name);
        }
        finally { _desktopLoading = false; }
    }

    void PaintDesktopStack(bool arrival = false) =>
        _gpu?.SetDesktopLayers(_desktopCards,_desktopUnread,_desktopPanel != null || _desktopDrag.IsEnabled,arrival);

    bool OverDesktopStack(DragEventArgs e)
    {
        var hit = HitIndex(e.GetPosition(Bar).X);
        return hit >= 0 && _desktopEntry != null && _visuals[hit].Entry == _desktopEntry;
    }
    void HoverDesktopStack(bool over)
    {
        if (over == _desktopDrag.IsEnabled) return;
        if (over) _desktopDrag.Start(); else _desktopDrag.Stop();
        PaintDesktopStack();
    }
    Point? StackAnchor()
    {
        var icon = _visuals.FirstOrDefault(v => v.Entry == _desktopEntry);
        if (icon == null) return null;
        return new Point(Left + icon.BaseCenter + icon.CurOffset,
            Top + Height - BarBottomMargin - BarHeight + icon.CurTop - _iconSize * (Math.Max(1, icon.CurScale) - 1));
    }
    void ToggleDesktopStack(bool onDrag = false)
    {
        if (_desktopPanel != null) { _desktopPanel.Dismiss(); return; }
        if (_desktopCatalog == null || StackAnchor() is not { } anchor) return;
        _arrivalCard?.Close();
        HidePreview();
        _tipWindow?.HideTip();
        _tipName = null;
        var panel = _desktopPanel = new DesktopStackWindow(_desktopCatalog);
        panel.RestoreButton.Visibility = DesktopIcons.IsVisible() ? Visibility.Collapsed : Visibility.Visible;
        panel.RecycleRequested += RecycleDroppedFiles;
        panel.RestoreRequested += RestoreDesktopIcons;
        panel.Closed += (_,_) =>
        {
            _desktopPanel = null;
            if (!_exiting) PaintDesktopStack();
        };
        try
        {
            panel.Present(anchor.X, anchor.Y, MonitorRectDip(), ScreenDpi, onDrag);
            _desktopUnread = false;
            PaintDesktopStack();
        }
        catch (Exception ex)
        {
            panel.Close();
            RunLog.AppendFly("desktop panel: " + ex);
            ShowDesktopError("无法展开桌面文件，可右键在资源管理器中打开。");
        }
    }

    void ShowArrival(DesktopFile[] files)
    {
        if (StackAnchor() is not { } anchor) return;
        _arrivalCard?.Close();
        var screen = MonitorRectDip();
        var row = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(60,0,12,0) };
        row.Children.Add(new TextBlock { Text = files.Length == 1 ? files[0].Name : $"{files.Length} 个新项目",
            FontWeight = FontWeights.SemiBold, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis });
        row.Children.Add(new TextBlock { Text = "已添加到桌面", FontSize = 11, Opacity = .7, Margin = new Thickness(0,3,0,0) });
        var grid = new Grid();
        grid.Children.Add(new Image { Width = 38, Height = 38, HorizontalAlignment = HorizontalAlignment.Left,
            Source = DesktopStackArt.Folder(), Margin = new Thickness(12,0,0,0) });
        grid.Children.Add(row);
        var card = _arrivalCard = new Window
        {
            WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Topmost = true,
            ShowActivated = false, ShowInTaskbar = false, AllowsTransparency = true, Background = Brushes.Transparent,
            FontFamily = new FontFamily("Microsoft YaHei UI"), Cursor = Cursors.Hand, Width = 256, Height = 66,
            Left = Math.Clamp(anchor.X - 128, screen.Left, Math.Max(screen.Left,screen.Right - 256)), Top = anchor.Y - 80,
            Foreground = SystemAppearance.IsLight ? Brushes.Black : Brushes.White,
            Content = new Border { CornerRadius = new CornerRadius(17), Child = grid, BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromArgb(70,255,255,255)),
                Background = new SolidColorBrush(SystemAppearance.IsLight ? Color.FromArgb(246,246,249,255) : Color.FromArgb(246,33,43,62)) }
        };
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3.6) };
        timer.Tick += (_,_) => card.Close();
        card.Closed += (_,_) => { timer.Stop(); _arrivalCard = null; };
        card.MouseLeftButtonUp += (_,_) =>
        {
            card.Close();
            if (files.Length == 1) DesktopStackWindow.OpenPath(files[0].Path);
            else ToggleDesktopStack();
        };
        card.Show();
        card.BeginAnimation(OpacityProperty, new DoubleAnimation(0,1,TimeSpan.FromMilliseconds(170)));
        timer.Start();
    }
}
