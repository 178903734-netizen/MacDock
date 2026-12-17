using System.Windows;

namespace MacDockPrototype;

internal sealed partial class StageManager
{
    // 一个临时窗口属于自己的原应用组，显示在原布局上方。只有点卡片时才参与正式排版。
    StageOpenMode _openMode;
    bool _returnFloats;
    (Win Window, bool Activate)? _pendingFloat;
    (string Exe, long Until)? _floatingLaunch;

    public void SetOpenMode(StageOpenMode mode)
    {
        if (_openMode == mode) return;
        _openMode = mode;
        ClearFloatingRequests();
        _returnFloats = mode == StageOpenMode.Classic && _enabled;
        RunLog.AppendFly($"stage: open mode={mode}");
    }

    void ClearFloatingRequests()
    {
        _pendingFloat = null;
        _floatingLaunch = null;
        _workClick = null;
    }

    // 没有工作窗口时让首个应用正常上台，否则所有窗口都会变成浮窗。
    bool HasWorkLayout() => _wins.Values.Any(w => w.InLayout && !w.Parked && !Native.IsIconic(w.Hwnd));

    void RememberFloatingLaunch(string exe) =>
        _floatingLaunch = (exe, _clock.ElapsedMilliseconds + 10000);

    bool MatchesLaunch(Win w) => _floatingLaunch is { } request &&
        _clock.ElapsedMilliseconds <= request.Until && SameExe(w.ExePath, request.Exe);

    bool FloatByDefault(string exe) =>
        _openMode == StageOpenMode.Free || AppSettings.Current.AlwaysFloat(exe);

    bool FloatingCandidate(Win w) => FloatByDefault(w.ExePath) || MatchesLaunch(w) ||
        (_openMode == StageOpenMode.Smart && SmartFloat(w, dockClick: false));

    bool WantsFloating(Win w) => HasWorkLayout() && FloatingCandidate(w);

    bool TryFloatDockWindow(string exe, IntPtr preferred, bool force)
    {
        // 按真正的成员路径和预览卡片句柄找。应用组的 Group.ExePath 不一定代表被点击的成员。
        var candidates = _wins.Values.Where(w => SameExe(w.ExePath, exe) &&
            (preferred == IntPtr.Zero || preferred == w.Hwnd) &&
            Native.IsWindow(w.Hwnd) && Native.IsWindowVisible(w.Hwnd) && !VirtualDesktop.IsCloaked(w.Hwnd))
            .ToList();
        if (candidates.Count == 0) return false;
        var target = TopmostOf(candidates.Where(w => !w.InStack && !Native.IsIconic(w.Hwnd)).ToList())
            ?? TopmostOf(candidates.Where(w => !Native.IsIconic(w.Hwnd)).ToList()) ?? candidates[0];
        if (!force && !target.Floating && !SmartFloat(target, dockClick: true)) return false;
        if (Native.IsWindowHigherIntegrity(target.Hwnd)) return false;
        RequestFloating(target, activate: true);
        return true;
    }

    void RequestFloating(Win w, bool activate)
    {
        if (!_enabled || _suspended || !_wins.TryGetValue(w.Hwnd, out var current) || w != current) return;
        if (activate)
        {
            _pendingMemberHwnd = IntPtr.Zero;
            _pendingGroupId = 0;
            ClearFloatingRequests();
        }
        if (_busy || _mode != Mode.Idle)
        {
            // 被动焦点变化不能覆盖正在排队的显式点击。
            if (activate || _pendingFloat is not { Activate: true }) _pendingFloat = (w, activate);
            return;
        }
        _ = ShowFloatingAsync(w, activate);
    }

    async Task ShowFloatingAsync(Win w, bool activate)
    {
        if (!_enabled || _suspended || !_wins.TryGetValue(w.Hwnd, out var current) || current != w ||
            !Native.IsWindow(w.Hwnd) || !Native.IsWindowVisible(w.Hwnd) || VirtualDesktop.IsCloaked(w.Hwnd)) return;
        if (!activate && Native.GetForegroundWindow() != w.Hwnd) return;
        if (MatchesLaunch(w)) _floatingLaunch = null;
        if (_workClick?.Target == w.Hwnd) _workClick = null;
        var epoch = _epoch;
        if (w.InStack || Native.IsIconic(w.Hwnd))
        {
            // 只取一扇窗口，不把浏览器的其它窗口或应用组成员一起拉回来。
            if (!w.Parked && !Native.IsIconic(w.Hwnd) && IsOnScreen(w.Hwnd))
            {
                KeepInPlace(w);
                PushScene(SteadyScene());
            }
            else
            {
                if (w.TexKey == 0) return;
                await TransitionAsync(new(), new() { w }, floating: true);
            }
        }
        if (epoch != _epoch || _suspended || !_enabled || w.InStack || _pendingGroupId != 0 ||
            _pendingFloat is { Activate: true } || !_wins.TryGetValue(w.Hwnd, out current) || current != w) return;
        if (activate && Native.IsWindow(w.Hwnd)) RunningApps.Activate(w.Hwnd);
    }

    static void KeepInPlace(Win w)
    {
        w.Float();
        w.Fresh = false;
        w.AdoptFrom = null;
        w.Parked = false;
    }

    void AcceptFloatingWindows(List<Win> fresh)
    {
        if (!HasWorkLayout()) return;
        // 刚出现的窗口已由应用自行定位。保留它自己的大小、焦点和 z 序，不重排底下的工作窗口。
        var accepted = fresh.Where(w => !w.Parked && !Native.IsIconic(w.Hwnd) &&
            FloatingCandidate(w)).ToList();
        if (accepted.Count == 0) return;
        foreach (var w in accepted) KeepInPlace(w);
        if (accepted.Any(MatchesLaunch)) _floatingLaunch = null;
        if (accepted.Any(w => w.Hwnd == _workClick?.Target)) _workClick = null;
        PushScene(SteadyScene());
        RunLog.AppendFly($"stage: floating new={accepted.Count}, columns={StageColumnCount()}, mode={_openMode}");
        fresh.RemoveAll(w => w.Floating);
    }

    async Task FinishFloatingRequestsAsync()
    {
        if (_returnFloats)
        {
            _returnFloats = false;
            var floats = _wins.Values.Where(w => w.Floating && !FloatByDefault(w.ExePath)).ToList();
            // 工作布局已经关掉时留住用户还在用的窗口，避免切回经典模式后变成空桌面。
            if (floats.Count > 0 && HasWorkLayout())
                await TransitionAsync(floats, new());
            else if (floats.Count > 0)
            {
                foreach (var w in floats) w.InStack = false;
                PushScene(SteadyScene());
            }
        }
        if (_pendingFloat is not { } request || _pendingGroupId != 0) return;
        _pendingFloat = null;
        await ShowFloatingAsync(request.Window, request.Activate);
    }

    // 从侧边取回的窗口可能保存着停靠坐标或铺满整个屏幕的旧矩形。
    // 小工具保留原尺寸和位置，大窗口留出边缘，方便点回下面的工作窗口。
    internal static Rect FloatingBounds(Rect previous, Rect stage)
    {
        if (stage.Width <= 0 || stage.Height <= 0) return previous;
        var ratio = Math.Min(1, Math.Min(stage.Width * .86 / Math.Max(1, previous.Width),
            stage.Height * .86 / Math.Max(1, previous.Height)));
        var width = Math.Min(stage.Width, Math.Max(1, Math.Round(previous.Width * ratio)));
        var height = Math.Min(stage.Height, Math.Max(1, Math.Round(previous.Height * ratio)));
        if (ratio == 1 && stage.Contains(previous)) return previous;
        return new Rect(Math.Round(stage.Left + (stage.Width - width) / 2),
            Math.Round(stage.Top + (stage.Height - height) / 2), width, height);
    }
}
