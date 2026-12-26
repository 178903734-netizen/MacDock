using Rect = System.Windows.Rect;
using System.Runtime.InteropServices;
using Size = System.Windows.Size;

namespace MacDockPrototype;

internal sealed partial class StageManager
{
    // 一格对应一个应用。同一应用的多扇窗口仍按原有的前后次序放置。
    private sealed class SplitSession(List<List<Win>> columns, SplitOptions options, AppSets.Set? set)
    {
        public readonly List<List<Win>> Columns = columns;
        public readonly SplitOptions Options = options;
        public readonly AppSets.Set? Set = set;
        public StageSplitLayout Layout = null!;
        public Win? Focus;
        public IEnumerable<Win> All => Columns.SelectMany(c => c);

        public void Save()
        {
            Options.Order = Columns.Select(c => c[0].ExePath).ToList();
            if (Set == null) return;
            Set.Layouts[Columns.Count] = Options;
            AppSets.Current.Save();
        }
    }

    private SplitSession? _split;
    private readonly Dictionary<string, SplitOptions> _temporaryLayouts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, (string Id, long Until)> _joiningSet = new(StringComparer.OrdinalIgnoreCase);

    // 点组卡后启动较慢的成员可能隔几轮才被发现。只接回刚刚为当前组合启动的程序。
    private async Task JoinLaunchedMembersAsync(List<Win> fresh)
    {
        if (_joiningSet.Count == 0) return;
        foreach (var key in _joiningSet.Keys.Where(k => _joiningSet[k].Until < _clock.ElapsedMilliseconds).ToArray())
            _joiningSet.Remove(key);
        var live = LiveStageWins();
        var join = new List<Win>();
        foreach (var w in fresh)
        {
            if (!_joiningSet.Remove(w.ExePath, out var request) || GroupOf(w)?.SetId != request.Id ||
                _split?.Focus != null || !live.Any(x => x.GroupId == w.GroupId && !_soloMembers.Contains(x.ExePath)))
                continue;
            join.Add(w);
        }
        if (join.Count == 0) return;
        fresh.RemoveAll(join.Contains);
        var cols = ColumnsOfStage(live.Concat(join).ToList());
        if (join.All(w => w.GroupId == join[0].GroupId) && live.All(w => w.GroupId == join[0].GroupId)
            && AppSets.Current.ById(GroupOf(join[0])?.SetId) is { } set)
            cols = cols.OrderBy(c => set.Members.FindIndex(e => SameExe(e, c[0].ExePath))).ToList();
        var starts = ColumnsLayout(cols);
        await TransitionAsync(new(), cols.SelectMany(c => c).ToList(), columnStarts: starts, activeInColumn: starts);
    }

    private static Rect SoloRect(Win w) =>
        RunningApps.IsUsableRect(w.SoloPx) && w.Tiled ? w.SoloPx : w.SizePx;

    private static Rect KeepInside(Rect saved, Rect area)
    {
        var width = Math.Min(saved.Width, area.Width);
        var height = Math.Min(saved.Height, area.Height);
        return new Rect(Math.Clamp(saved.Left, area.Left, Math.Max(area.Left, area.Right - width)),
            Math.Clamp(saved.Top, area.Top, Math.Max(area.Top, area.Bottom - height)), width, height);
    }

    private static bool Flexible(Win w) =>
        (Native.GetWindowLongPtr(w.Hwnd, Native.GWL_STYLE).ToInt64() & 0x40000) != 0; // WS_THICKFRAME

    private static Rect InTile(Win w, Rect cell)
    {
        if (Flexible(w)) return cell;
        // 固定大小的小工具不能强制拉伸，居中摆放。
        var size = w.RectPx;
        return new Rect(Math.Round(cell.Left + (cell.Width - size.Width) / 2),
            Math.Round(cell.Top + (cell.Height - size.Height) / 2), size.Width, size.Height);
    }

    private SplitSession BuildSplit(List<List<Win>> columns)
    {
        var first = columns[0][0];
        var group = GroupOf(first);
        var set = group is { IsSet: true } && columns.All(c => c[0].GroupId == first.GroupId)
            ? AppSets.Current.ById(group.SetId) : null;
        SplitOptions? options;
        if (set != null)
        {
            set.Layouts ??= new();
            set.Layouts.TryGetValue(columns.Count, out options);
        }
        else
        {
            var key = string.Join("|", columns.Select(c => c[0].ExePath).Order(StringComparer.OrdinalIgnoreCase));
            if (!_temporaryLayouts.TryGetValue(key, out options))
            {
                if (_temporaryLayouts.Count >= 64) _temporaryLayouts.Clear();
                _temporaryLayouts[key] = options = new();
                options.Reset(columns.Count);
            }
        }
        if (options == null)
        {
            options = new();
            options.Reset(columns.Count);
        }
        if (options.Order is { Count: > 0 })
        {
            columns = columns.OrderBy(c =>
            {
                int i = options.Order.FindIndex(e => SameExe(e, c[0].ExePath));
                return i < 0 ? int.MaxValue : i;
            }).ToList();
        }
        var s = new SplitSession(columns, options, set);
        ComputeCells(s);
        return s;
    }

    private void ComputeCells(SplitSession s)
    {
        var mins = s.Columns.Select(c => Flexible(c[0]) ? c[0].MinTile : c[0].RectPx.Size).ToArray();
        s.Layout = new StageSplitLayout(_layout.Stage, _dpi, s.Options, mins);
    }

    // 真实窗口停靠在虚拟屏右侧。先只改大小，让应用在屏外排好文字和工具栏，
    // 等桌面合成一帧后再移动。没有尺寸变化时连这一帧也不需要等。
    private static async Task PrepareSplitEntryAsync(List<Win> windows, List<Rect> targets)
    {
        var parked = windows.Select((w, i) => (W: w, To: targets[i]))
            .Where(p => p.W.Parked && Flexible(p.W)).ToArray();
        if (parked.Length == 0) return;
        await Task.Run(() =>
        {
            int changed = 0;
            Parallel.ForEach(parked, new ParallelOptions { MaxDegreeOfParallelism = 4 }, p =>
            {
                var w = p.W;
                var hwnd = w.Hwnd;
                if (!w.Parked || w.Parking != 0 || Native.IsIconic(hwnd) || Native.IsZoomed(hwnd) ||
                    RunningApps.WindowRectPx(hwnd) is not { } rect ||
                    rect.Left < Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN) +
                                Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN)) return;
                var target = WindowRectFor(hwnd, p.To);
                if (rect.Width == target.W && rect.Height == target.H) return;
                DisableTransitions(hwnd);
                const uint keepPosition = 0x0002 | 0x0004 | 0x0010; // NOMOVE | NOZORDER | NOACTIVATE
                if (Native.SetWindowPos(hwnd, IntPtr.Zero, 0, 0, target.W, target.H, keepPosition))
                    Interlocked.Increment(ref changed);
            });
            if (changed > 0) Native.DwmFlush();
        });
    }

    // 最小化或最大化的窗口不能在屏外预排。把目标位置和还原指令一起提交，
    // 免得 SW_RESTORE 先展开到原来的大窗口，再被 SetWindowPos 缩回分栏。
    private static void RestoreIntoTile(IntPtr hwnd, Rect cell)
    {
        var placement = new Native.WINDOWPLACEMENT { length = Marshal.SizeOf<Native.WINDOWPLACEMENT>() };
        if (!Native.GetWindowPlacement(hwnd, ref placement)) return;
        var (x, y, width, height) = WindowRectFor(hwnd, cell);
        // 普通顶层窗口的 rcNormalPosition 以工作区为基准，工具窗口用屏幕坐标。
        var info = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
        if ((Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64() & Native.WS_EX_TOOLWINDOW) == 0 &&
            Native.GetMonitorInfoW(Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST), ref info))
        {
            x -= info.rcWork.Left - info.rcMonitor.Left;
            y -= info.rcWork.Top - info.rcMonitor.Top;
        }
        placement.rcNormalPosition = new Native.RECT { Left = x, Top = y, Right = x + width, Bottom = y + height };
        placement.flags &= ~Native.WPF_RESTORETOMAXIMIZED;
        placement.showCmd = 4; // SW_SHOWNOACTIVATE
        DisableTransitions(hwnd);
        Native.SetWindowPlacement(hwnd, ref placement);
    }

    private List<Rect> PlanStage(List<Win> windows, int active, IReadOnlyList<int>? starts = null,
        IReadOnlyList<int>? activeInColumn = null, bool floating = false, SplitSession? focusBack = null)
    {
        if (floating) return [FloatingBounds(SoloRect(windows[0]), _layout.Stage)];
        if (windows.Count == 0)
        {
            if (!_wins.Values.Any(w => w.InLayout)) _split = null;
            return new();
        }

        List<List<Win>> cols = new();
        if (starts is { Count: > 1 })
        {
            for (int i = 0; i < starts.Count; i++)
            {
                int start = starts[i], end = i + 1 < starts.Count ? starts[i + 1] : windows.Count;
                int top = activeInColumn != null && i < activeInColumn.Count ? activeInColumn[i] : start;
                cols.Add(windows.GetRange(start, end - start).OrderByDescending(w => w == windows[top]).ToList());
            }
        }
        else if (windows.Count > 1 && focusBack == null)
            cols = ColumnsOfStage(windows);

        _split = focusBack;
        if (cols.Count > 1 || focusBack != null)
        {
            foreach (var w in windows)
            {
                // SoloPx 还没种子时优先查落盘存档（12-23），都没有才拿 SizePx 兜底；
                // 兜底值只进内存、不落盘：它可能是关进列里时的旧尺寸，不该固化成单独位置
                if (!w.Tiled && !RunningApps.IsUsableRect(w.SoloPx))
                    w.SoloPx = SoloRects.Get(w.ExePath) is { } sv && RunningApps.IsUsableRect(sv) ? sv : w.SizePx;
                w.Tiled = true;
            }
            if (focusBack != null) return windows.Select(w => InTile(w, _layout.Stage)).ToList();
            var s = _split = BuildSplit(cols);
            var targets = new Dictionary<Win, Rect>();
            for (int i = 0; i < s.Columns.Count; i++)
                foreach (var w in s.Columns[i]) targets[w] = InTile(w, s.Layout.Cells[i]);
            return windows.Select(w => targets[w]).ToList();
        }

        var rects = _layout.StageRects(windows.Select(SoloRect).ToList(), active);
        for (int i = 0; i < windows.Count; i++)
        {
            var w = windows[i];
            if ((w.Tiled || GroupOf(w) is { IsSet: true }) && i == active && RunningApps.IsUsableRect(w.SoloPx))
                rects[i] = KeepInside(w.SoloPx, _layout.Stage);
            w.Tiled = false;
        }
        return rects;
    }

    private bool Tracked(Win w) => _wins.GetValueOrDefault(w.Hwnd) == w && Native.IsWindow(w.Hwnd);
    private bool OnStage(Win w) => Tracked(w) && w.InLayout && !w.Parked && !Native.IsIconic(w.Hwnd);

    private async Task ReflowSplitAsync(SplitSession s, Action? edit = null)
    {
        if (!await WaitIdleAsync(1500) || _split != s || _dragAxis != null) return;
        if (edit != null) { edit(); s.Save(); }
        bool returning = s.Focus != null;
        var cols = s.Columns.Select(c => c.Where(w => returning ? Tracked(w) && !Native.IsIconic(w.Hwnd) :
            OnStage(w)).ToList()).Where(c => c.Count > 0).ToList();
        if (cols.Count == 0) { CloseSplitTools(); _split = null; return; }
        // 同一应用在并排期间新打开的子窗口仍跟着自己的栏走。
        foreach (var w in LiveStageWins())
            if (!cols.Any(c => c.Contains(w)))
                cols.Find(c => ColumnKey(c[0]) == ColumnKey(w))?.Add(w);
        var starts = ColumnsLayout(cols);
        await TransitionAsync(new(), cols.SelectMany(c => c).ToList(), columnStarts: starts, activeInColumn: starts);
    }

    private async Task FocusTileAsync(SplitSession s, int index)
    {
        if (!await WaitIdleAsync(1500) || _split != s || s.Focus != null || _dragAxis != null) return;
        var members = s.Columns[index].Where(OnStage).ToList();
        if (members.Count == 0) return;
        var w = TopmostOf(members) ?? members[0];
        s.Focus = w;
        var others = LiveStageWins().Where(x => x != w).ToList();
        await TransitionAsync(others, [w], clicked: w.Hwnd, focusBack: s);
        if (_enabled && _split == s && OnStage(w)) RunningApps.Activate(w.Hwnd);
    }

    private Task SwapTilesAsync(SplitSession s, int a, int b) => ReflowSplitAsync(s, () =>
        (s.Columns[a], s.Columns[b]) = (s.Columns[b], s.Columns[a]));

    private Task MirrorSplitAsync(SplitSession s) => ReflowSplitAsync(s, () =>
    {
        var cols = s.Columns;
        var p = s.Options;
        if (cols.Count == 3 && p.Alternate)
        {
            cols.Reverse();
            (p.X, p.Second) = (1 - p.Second, 1 - p.X);
            return;
        }
        if (cols.Count == 2 || cols.Count == 4 && !p.Alternate)
        {
            (cols[0], cols[1]) = (cols[1], cols[0]);
            if (cols.Count == 4) (cols[2], cols[3]) = (cols[3], cols[2]);
        }
        else p.Mirror = !p.Mirror;
        p.X = 1 - p.X;
    });

    private Task ResetSplitAsync(SplitSession s) => ReflowSplitAsync(s, () =>
    {
        s.Options.Reset(s.Columns.Count);
        if (s.Set != null) s.Columns.Sort((a, b) =>
            s.Set.Members.FindIndex(e => SameExe(e, a[0].ExePath)).CompareTo(
            s.Set.Members.FindIndex(e => SameExe(e, b[0].ExePath))));
    });

    private Task EqualizeAsync(SplitSession s, SplitAxis axis) => ReflowSplitAsync(s, () =>
    {
        var p = s.Options;
        if (s.Columns.Count == 3 && p.Alternate ||
            s.Columns.Count == 4 && p.Alternate && axis != SplitAxis.X)
        {
            if (s.Columns.Count == 3) p.X = 1d / 3;
            else p.Y = 1d / 3;
            p.Second = 2d / 3;
            return;
        }
        if (axis is SplitAxis.X or SplitAxis.Both) p.X = .5;
        if (axis is SplitAxis.Y or SplitAxis.Both) p.Y = .5;
    });

    // 分隔条拖动使用异步 SetWindowPos，繁忙的外部应用不会卡住 Dock 的消息循环。
    private void ApplySplit(SplitSession s)
    {
        ComputeCells(s);
        for (int i = 0; i < s.Columns.Count; i++)
        {
            foreach (var w in s.Columns[i])
            {
                if (!OnStage(w) || Native.IsZoomed(w.Hwnd)) continue;
                var target = InTile(w, s.Layout.Cells[i]);
                if (w.RectPx == target) continue;
                var r = WindowRectFor(w.Hwnd, target);
                if (Native.SetWindowPos(w.Hwnd, IntPtr.Zero, r.X, r.Y, r.W, r.H, 0x4014))
                {
                    w.RectPx = target;
                    w.MovedByUs = true;
                }
            }
        }
        PositionBars(s);
    }
}
