using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Cursors = System.Windows.Input.Cursors;
using Color = System.Windows.Media.Color;
using Brushes = System.Windows.Media.Brushes;
using Point = System.Windows.Point;

namespace MacDockPrototype;

internal sealed partial class StageManager
{
    // 只占用窗口之间的窄缝，不在应用上盖全屏透明层。
    private sealed class SplitTool : Window
    {
        private readonly IntPtr _hwnd;
        private Rect _bounds;
        public SplitTool(UIElement child)
        {
            ShowActivated = ShowInTaskbar = Focusable = false;
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            AllowsTransparency = Topmost = true;
            Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
            SizeToContent = SizeToContent.Manual;
            Width = Height = 1;
            Left = Top = -12000;
            Content = child;
            _hwnd = new WindowInteropHelper(this).EnsureHandle();
            Native.MakeToolWindow(_hwnd);
            var style = Native.GetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE).ToInt64();
            Native.SetWindowLongPtr(_hwnd, Native.GWL_EXSTYLE, new IntPtr(style | Native.WS_EX_NOACTIVATE));
        }

        public void Place(Rect bounds)
        {
            if (_bounds == bounds && IsVisible) return;
            _bounds = bounds;
            if (!IsVisible)
            {
                Show();
                BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));
            }
            Native.SetWindowPos(_hwnd, new IntPtr(-1), (int)Math.Round(bounds.Left), (int)Math.Round(bounds.Top),
                Math.Max(1, (int)Math.Round(bounds.Width)), Math.Max(1, (int)Math.Round(bounds.Height)), 0x0010);
        }
    }

    private readonly List<SplitTool> _splitBars = new();
    private SplitTool? _pill;
    private int _pillIndex = -1;
    private int _titleHover = -1;
    private long _titleHoverSince;
    private ContextMenu? _splitMenu;
    private DispatcherTimer? _splitTimer;
    private SplitAxis? _dragAxis;
    private (double X, double Y, double Second) _beforeDrag;
    private Point _grab;
    private long _lastResize;
    private bool _escapeDown;
    private (Win Win, Rect Start)? _movingTile;

    private void HideSplitTools()
    {
        _movingTile = null;
        _titleHover = -1;
        if (_splitMenu != null) _splitMenu.IsOpen = false;
        if (_dragAxis != null) EndDrag(false);
        foreach (var bar in _splitBars) bar.Hide();
        _pill?.Hide();
    }

    private void CloseSplitTools()
    {
        _splitTimer?.Stop();
        _splitTimer = null;
        HideSplitTools();
        foreach (var bar in _splitBars) bar.Close();
        _splitBars.Clear();
        _pill?.Close();
        _pill = null;
        _splitMenu = null;
        _pillIndex = -1;
    }

    private void SyncSplitTools()
    {
        CloseSplitTools();
        var s = _split;
        if (!_enabled || s == null || _layer == null || _layer.BackHwnd == IntPtr.Zero) return;
        try
        {
            if (s.Focus == null)
            {
                LearnMinimums(s);
                foreach (var bar in s.Layout.Bars) _splitBars.Add(MakeBar(s, bar.Axis));
            }
            _escapeDown = KeyDown(0x1B);
            _splitTimer = new DispatcherTimer(DispatcherPriority.Input, _ui) { Interval = TimeSpan.FromMilliseconds(64) };
            _splitTimer.Tick += (_, _) => UpdateSplitTools(s);
            _splitTimer.Start();
            UpdateSplitTools(s);
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("stage: split controls unavailable " + ex.Message);
            CloseSplitTools();
        }
    }

    private void LearnMinimums(SplitSession s)
    {
        bool changed = false;
        foreach (var c in s.Columns)
        {
            var w = c[0];
            if (!OnStage(w) || !Flexible(w) || Native.IsZoomed(w.Hwnd)) continue;
            if (RunningApps.VisibleRectPx(w.Hwnd) is not { } actual) continue;
            // 仅用应用拒绝继续缩小时的实际边界。移动和最大化不能写成最小尺寸。
            double width = w.MinTile.Width, height = w.MinTile.Height;
            if (actual.Width > w.RectPx.Width + 3 && Math.Abs(actual.Left - w.RectPx.Left) < 4)
                width = Math.Max(width, actual.Width);
            if (actual.Height > w.RectPx.Height + 3 && Math.Abs(actual.Top - w.RectPx.Top) < 4)
                height = Math.Max(height, actual.Height);
            if (width == w.MinTile.Width && height == w.MinTile.Height) continue;
            w.MinTile = new System.Windows.Size(width, height);
            changed = true;
        }
        if (changed) ApplySplit(s);
    }

    private static bool KeyDown(int vk) => (Native.GetAsyncKeyState(vk) & 0x8000) != 0;

    private void UpdateSplitTools(SplitSession s)
    {
        if (_split != s || !_enabled || _mode != Mode.Idle || _suspended || _hiddenForSwitch ||
            _splitMenu?.IsOpen == true) return;
        if (_dragAxis != null)
        {
            if (KeyDown(0x1B)) EndDrag(true);
            else if (!KeyDown(1)) EndDrag(false);
            return;
        }
        if (_movingTile != null && !KeyDown(1) && !OnStage(_movingTile.Value.Win)) _movingTile = null;
        bool escape = KeyDown(0x1B), pressed = escape && !_escapeDown;
        _escapeDown = escape;
        var fg = Native.GetForegroundWindow();
        if (!s.All.Any(w => w.Hwnd == fg && OnStage(w)) || Native.IsZoomed(fg) || _movingTile != null)
        {
            foreach (var bar in _splitBars) if (bar.IsVisible) bar.Hide();
            if (_pill?.IsVisible == true) _pill.Hide();
            return;
        }
        if (s.Focus != null)
        {
            if (pressed) { _ = ReflowSplitAsync(s); return; }
            ShowPill(s, -1, _layout.Stage);
            return;
        }
        PositionBars(s);
        if (_pill is { IsMouseOver: true, IsVisible: true }) return;
        int title = -1;
        if (!KeyDown(1) && Native.GetCursorPos(out var pt))
        {
            for (int i = 0; i < s.Layout.Cells.Count; i++)
            {
                var cell = s.Layout.Cells[i];
                if (Math.Abs(pt.X - (cell.Left + cell.Width / 2)) > Math.Min(cell.Width / 2, 128 * _dpi)
                    || pt.Y < cell.Top || pt.Y > cell.Top + 34 * _dpi) continue;
                title = i;
                break;
            }
        }
        // 经过标签栏或横向分隔条时别把操作条弹在鼠标下面。
        if (title != _titleHover)
        {
            _titleHover = title;
            _titleHoverSince = _clock.ElapsedMilliseconds;
        }
        if (title >= 0 && _clock.ElapsedMilliseconds - _titleHoverSince >= 200)
        {
            ShowPill(s, title, s.Layout.Cells[title]);
            return;
        }
        if (_pill?.IsVisible == true) _pill.Hide();
    }

    private void PositionBars(SplitSession s)
    {
        if (_suspended || _hiddenForSwitch || _mode != Mode.Idle) return;
        for (int i = 0; i < _splitBars.Count; i++) _splitBars[i].Place(s.Layout.Bars[i].Bounds);
    }

    private void ShowPill(SplitSession s, int index, Rect cell)
    {
        if (_pill == null || _pillIndex != index)
        {
            _pill?.Close();
            _pillIndex = index;
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            void ActionLabel(string label, string tip, Action invoke)
            {
                var item = new Border
                {
                    Background = Brushes.Transparent, CornerRadius = new CornerRadius(12),
                    Padding = new Thickness(10, 3, 10, 3), Cursor = Cursors.Hand, ToolTip = tip,
                    Child = new TextBlock { Text = label, Foreground = Brushes.White, FontSize = 12,
                        VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold }
                };
                item.MouseEnter += (_, _) => item.Background = new SolidColorBrush(Color.FromRgb(44, 120, 233));
                item.MouseLeave += (_, _) => item.Background = Brushes.Transparent;
                item.MouseLeftButtonUp += (_, e) => { e.Handled = true; invoke(); };
                row.Children.Add(item);
            }
            if (index < 0) ActionLabel("↩  返回组合", "按 Esc 也可以返回", () => _ = ReflowSplitAsync(s));
            else
            {
                ActionLabel("单独", "临时放大，按 Esc 返回", () => _ = FocusTileAsync(s, index));
                ActionLabel("布局 ⌄", "切换布局、交换位置或恢复默认", () => OpenSplitMenu(s, _pill!));
            }
            _pill = new SplitTool(new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(245, 33, 41, 56)),
                CornerRadius = new CornerRadius(15), BorderThickness = new Thickness(1),
                BorderBrush = new SolidColorBrush(Color.FromArgb(86, 255, 255, 255)),
                Child = row, Padding = new Thickness(2), HorizontalAlignment = HorizontalAlignment.Center
            });
        }
        var top = cell.Top > _layout.Stage.Top + 1 ? cell.Top : cell.Top - 17 * _dpi;
        _pill.Place(new Rect(cell.Left + cell.Width / 2 - 57 * _dpi, top, 114 * _dpi, 30 * _dpi));
    }

    private void OpenSplitMenu(SplitSession s, SplitTool tool)
    {
        var menu = _splitMenu = new ContextMenu { PlacementTarget = tool,
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint, FontSize = 13 };
        void Item(string text, Func<Task> action)
        {
            var item = new MenuItem { Header = text, Padding = new Thickness(8, 5, 12, 5) };
            item.Click += (_, _) => _ = action();
            menu.Items.Add(item);
        }
        Item("左右互换", () => MirrorSplitAsync(s));
        int n = s.Columns.Count;
        if (n is 3 or 4)
        {
            var label = n == 3 ? s.Options.Alternate ? "一主两副" : "三栏并排" :
                s.Options.Alternate ? "四宫格" : "一主三副";
            Item(label, () => ReflowSplitAsync(s, () => s.Options.Reset(n, !s.Options.Alternate)));
        }
        Item("恢复默认布局", () => ResetSplitAsync(s));
        menu.Items.Add(new Separator());
        for (int i = 0; i < n; i++)
        {
            int index = i;
            Item("单独查看    " + AppSets.NameOf(s.Columns[i][0].ExePath), () => FocusTileAsync(s, index));
        }
        menu.IsOpen = true;
    }

    private SplitTool MakeBar(SplitSession s, SplitAxis axis)
    {
        bool vertical = axis is SplitAxis.X or SplitAxis.SecondX, both = axis == SplitAxis.Both;
        var marker = new Border
        {
            Width = both ? 16 : vertical ? 5 : 40, Height = both ? 16 : vertical ? 40 : 5,
            CornerRadius = new CornerRadius(9), Background = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromArgb(125, 23, 37, 63)), BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Opacity = .68, IsHitTestVisible = false
        };
        var tool = new SplitTool(marker)
        {
            Cursor = both ? Cursors.SizeAll : vertical ? Cursors.SizeWE : Cursors.SizeNS,
            ToolTip = "拖动调比例  ·  双击均分  ·  右键布局"
        };
        void Light(bool hot)
        {
            marker.Background = hot ? new SolidColorBrush(Color.FromRgb(48, 156, 255)) : Brushes.White;
            marker.BeginAnimation(UIElement.OpacityProperty,
                new DoubleAnimation(hot ? 1 : .68, TimeSpan.FromMilliseconds(110)));
            tool.Background = new SolidColorBrush(hot ? Color.FromArgb(45, 58, 153, 255) : Color.FromArgb(1, 0, 0, 0));
        }
        tool.MouseEnter += (_, _) => Light(true);
        tool.MouseLeave += (_, _) => { if (!tool.IsMouseCaptured) Light(false); };
        tool.MouseRightButtonUp += (_, _) => OpenSplitMenu(s, tool);
        tool.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (e.ClickCount == 2) { _ = EqualizeAsync(s, axis); return; }
            if (!Native.GetCursorPos(out var pt) || !tool.CaptureMouse()) return;
            var p = s.Options;
            _beforeDrag = (p.X, p.Y, p.Second);
            var box = s.Layout.Bars.First(b => b.Axis == axis).Bounds;
            _grab = new Point(pt.X - box.Left - box.Width / 2, pt.Y - box.Top - box.Height / 2);
            _dragAxis = axis;
            _lastResize = -1;
            _pill?.Hide();
        };
        tool.MouseMove += (_, _) => { if (tool.IsMouseCaptured) ResizeFromPointer(s, false); };
        tool.MouseLeftButtonUp += (_, _) => { if (tool.IsMouseCaptured) EndDrag(false); };
        tool.LostMouseCapture += (_, _) => { if (_dragAxis == axis) EndDrag(false); Light(tool.IsMouseOver); };
        return tool;
    }

    private void ResizeFromPointer(SplitSession s, bool final)
    {
        long now = _clock.ElapsedMilliseconds;
        if (_dragAxis is not { } axis || !Native.GetCursorPos(out var pt) ||
            (!final && _lastResize >= 0 && now - _lastResize < 15)) return;
        var area = _layout.Stage;
        var p = s.Options;
        double x = (pt.X - _grab.X - area.Left) / area.Width;
        double y = (pt.Y - _grab.Y - area.Top) / area.Height;
        double X() => Math.Clamp(StageSplitLayout.Snap(x, area.Width, _dpi), .1, .9);
        double Y() => Math.Clamp(StageSplitLayout.Snap(y, area.Height, _dpi), .1, .9);
        if (axis is SplitAxis.X or SplitAxis.Both) p.X = X();
        if (axis is SplitAxis.Y or SplitAxis.Both) p.Y = Y();
        if (axis == SplitAxis.SecondX) p.Second = X();
        if (axis == SplitAxis.SecondY) p.Second = Y();
        ApplySplit(s);
        _lastResize = now;
    }

    private void EndDrag(bool cancel)
    {
        if (_dragAxis == null || _split == null) return;
        var s = _split;
        if (_lastResize >= 0 && _enabled && !_suspended && _mode == Mode.Idle)
        {
            if (cancel)
            {
                (s.Options.X, s.Options.Y, s.Options.Second) = _beforeDrag;
                ApplySplit(s);
            }
            else
            {
                ResizeFromPointer(s, true);
                s.Save();
                _ = CheckSplitLimitsAsync(s);
            }
        }
        _dragAxis = null;
        foreach (var tool in _splitBars) if (tool.IsMouseCaptured) tool.ReleaseMouseCapture();
    }

    private async Task CheckSplitLimitsAsync(SplitSession s)
    {
        await Task.Delay(160);
        if (_enabled && !_suspended && !_hiddenForSwitch && _split == s && _mode == Mode.Idle &&
            _dragAxis == null && _movingTile == null) LearnMinimums(s);
    }

    // 复用 Dock 已有的系统移动事件，只有真窗口发生平移、鼠标落到另一格才交换。
    public void OnTileMove(IntPtr hwnd, bool start)
    {
        if (_split is not { Focus: null } s || !_enabled || _suspended || _mode != Mode.Idle || _dragAxis != null) return;
        if (start)
        {
            var w = s.All.FirstOrDefault(w => w.Hwnd == hwnd);
            if (w != null && KeyDown(1) && RunningApps.VisibleRectPx(hwnd) is { } rect) _movingTile = (w, rect);
            return;
        }
        if (_movingTile is not { } move || move.Win.Hwnd != hwnd) return;
        _movingTile = null;
        if (!OnStage(move.Win) || Native.IsZoomed(hwnd) || !Native.GetCursorPos(out var pt) ||
            RunningApps.VisibleRectPx(hwnd) is not { } end ||
            Math.Abs(end.Width - move.Start.Width) > 5 || Math.Abs(end.Height - move.Start.Height) > 5 ||
            Math.Abs(end.X - move.Start.X) + Math.Abs(end.Y - move.Start.Y) < 15 * _dpi) return;
        int a = s.Columns.FindIndex(c => c.Contains(move.Win));
        int b = s.Layout.Cells.FindIndex(cell => cell.Contains(pt.X, pt.Y));
        if (a >= 0 && b >= 0 && a != b) _ = SwapTilesAsync(s, a, b);
    }
}
