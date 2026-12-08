using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Microsoft.Win32;

namespace MacDockPrototype;

/// <summary>
/// Windows 虚拟桌面支持：只用公开文档化能力 + 只读注册表。
///
/// 2026-12-02 实测后的实现要点（旧版按 120ms 轮询 + 前台窗口反推 GUID，切过去要 0.5~2 秒，
/// 空桌面上根本拿不到 GUID → Dock 留在旧桌面）：
///   1) 触发：订阅 EVENT_OBJECT_CLOAKED(0x8017)/UNCLOAKED(0x8018)。切桌面时 shell 用 DWM cloak
///      遮蔽别的桌面上的窗口，事件在同一瞬间到达（实测 1~2ms 内到齐），比轮询快一个量级。
///      注意不能加 WINEVENT_SKIPOWNPROCESS —— 否则收不到自己 Dock 的 cloak。
///   2) 目标桌面：读 HKCU\...\Explorer\SessionInfo\&lt;会话&gt;\VirtualDesktops\CurrentVirtualDesktop
///      （16 字节 GUID）。实测切桌面后立即更新；读不到时退回"窗口反推"(见 ProbeCurrentDesktop)。
///   3) 先算后搬：Dock 此刻还在旧桌面（被 cloak，用户看不见），先让宿主把新桌面的应用列表
///      无动画提交一遍，再 MoveWindowToDesktop 搬 Dock/顶栏 —— 用户看到的第一帧就是对的。
///   4) 是否"在当前桌面"：过渡期（cloak 后 600ms）用 DWMWA_CLOAKED 判定（最准）；
///      平时用 GUID 比较，问不出来就当"在"（宁可多显示，也不要应用凭空消失）。
/// </summary>
internal static class VirtualDesktop
{
    private static readonly Guid ClsidManager = new("AA509086-5CA9-4C25-8F95-589D3C07B48A");

    [ComImport, Guid("A5CD92FF-29BE-454C-8D04-D82879FB3F1B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IVirtualDesktopManager
    {
        [PreserveSig]
        int IsWindowOnCurrentVirtualDesktop(IntPtr topLevelWindow,
            [MarshalAs(UnmanagedType.Bool)] out bool onCurrentDesktop);

        [PreserveSig]
        int GetWindowDesktopId(IntPtr topLevelWindow, out Guid desktopId);

        [PreserveSig]
        int MoveWindowToDesktop(IntPtr topLevelWindow, ref Guid desktopId);
    }

    private sealed class ManagerHolder : IDisposable
    {
        public readonly IVirtualDesktopManager? Mgr;

        public ManagerHolder()
        {
            try
            {
                var type = Type.GetTypeFromCLSID(ClsidManager);
                Mgr = type == null ? null : (IVirtualDesktopManager)Activator.CreateInstance(type)!;
            }
            catch
            {
                Mgr = null;   // 极老系统 / 精简镜像：降级成"不筛不跟"，Dock 照常用
            }
        }

        public void Dispose()
        {
            try { if (Mgr is not null && Marshal.IsComObject(Mgr)) Marshal.ReleaseComObject(Mgr); }
            catch { /* 释放失败不影响使用 */ }
        }
    }

    // 一个线程一份 COM 对象：UI 线程是 STA，窗口枚举在工作线程（MTA），跨套间共用会走代理
    [ThreadStatic] private static ManagerHolder? _holder;
    [ThreadStatic] private static bool _probed;

    private static IVirtualDesktopManager? Manager()
    {
        if (_holder != null) return _holder.Mgr;
        if (_probed && _holder == null) return null;
        _probed = true;
        _holder = new ManagerHolder();
        if (_holder.Mgr == null) RunLog.AppendFly("vdesk: IVirtualDesktopManager unavailable (降级：不按桌面过滤)");
        return _holder.Mgr;
    }

    public static bool IsAvailable => Manager() != null;

    // ---------------- cloak 判定 ----------------

    public static bool IsCloaked(IntPtr h) =>
        Native.DwmGetWindowAttribute(h, Native.DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0;

    /// <summary>最近一次收到"自己的窗口被 cloak"的时刻：这段时间内以 cloak 状态为准（注册表可能还没刷新）。</summary>
    private static long _lastCloakAt;

    /// <summary>是否处在"刚切完桌面"的过渡期。</summary>
    public static bool InTransition => _lastCloakAt != 0 && Environment.TickCount64 - _lastCloakAt < 600;

    // ---------------- 当前桌面 GUID ----------------

    private static Guid _currentId = Guid.Empty;
    private static long _currentAt;
    private static readonly object CurrentLock = new();
    private const int CurrentTtlMs = 120;

    public static void InvalidateCurrentDesktop() => _currentAt = 0;

    /// <summary>注册表里"当前虚拟桌面"的键（会话级）。</summary>
    private static string CurrentDesktopKey
    {
        get
        {
            var session = Process.GetCurrentProcess().SessionId;
            return $@"Software\Microsoft\Windows\CurrentVersion\Explorer\SessionInfo\{session}\VirtualDesktops";
        }
    }

    /// <summary>读注册表里的当前桌面 GUID；值不存在（开机后没切过桌面）返回 false。</summary>
    private static bool TryReadRegistryCurrent(out Guid id)
    {
        id = Guid.Empty;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(CurrentDesktopKey, false);
            if (key?.GetValue("CurrentVirtualDesktop") is byte[] bytes && bytes.Length == 16)
            {
                id = new Guid(bytes);
                return id != Guid.Empty;
            }
        }
        catch
        {
            // 键不存在 / 被策略挡住：走窗口反推
        }
        return false;
    }

    public static bool TryGetCurrentDesktopId(out Guid id, bool forceRefresh = false)
    {
        id = Guid.Empty;
        if (Manager() == null) return false;

        if (!forceRefresh)
        {
            lock (CurrentLock)
            {
                if (_currentId != Guid.Empty && Environment.TickCount64 - _currentAt < CurrentTtlMs)
                {
                    id = _currentId;
                    return true;
                }
            }
        }

        var found = TryReadRegistryCurrent(out var reg) && reg != Guid.Empty ? reg : ProbeCurrentDesktop();
        if (found == Guid.Empty) return false;

        lock (CurrentLock)
        {
            _currentId = found;
            _currentAt = Environment.TickCount64;
        }
        id = found;
        return true;
    }

    /// <summary>注册表读不到时的兜底：找一个"必定在当前桌面"的窗口，问它的桌面 id。</summary>
    private static Guid ProbeCurrentDesktop()
    {
        var m = Manager();
        if (m == null) return Guid.Empty;
        foreach (var h in ProbeWindows())
        {
            if (IsCloaked(h)) continue;
            if (m.IsWindowOnCurrentVirtualDesktop(h, out var on) != 0 || !on) continue;
            if (m.GetWindowDesktopId(h, out var id) != 0 || id == Guid.Empty) continue;
            return id;
        }
        return Guid.Empty;
    }

    private static IEnumerable<IntPtr> ProbeWindows()
    {
        var fg = Native.GetForegroundWindow();
        if (IsForeign(fg)) yield return fg;
        if (Native.GetCursorPos(out var pt))
        {
            var root = Native.GetAncestor(Native.WindowFromPoint(pt), Native.GA_ROOT);
            if (IsForeign(root) && root != fg) yield return root;
        }

        var seen = new List<IntPtr>();
        Native.EnumWindows((h, _) =>
        {
            if (seen.Count >= 16) return false;
            if (!Native.IsWindowVisible(h) || !IsForeign(h)) return true;
            seen.Add(h);
            return true;
        }, IntPtr.Zero);
        foreach (var h in seen)
            if (h != fg) yield return h;
    }

    /// <summary>只认别人的窗口：切桌面那一刻 Dock 自己还在旧桌面，拿它当基准会算错。</summary>
    private static bool IsForeign(IntPtr h)
    {
        if (h == IntPtr.Zero) return false;
        Native.GetWindowThreadProcessId(h, out var pid);
        return pid != (uint)Environment.ProcessId;
    }

    // ---------------- 查询 ----------------

    /// <summary>
    /// 这个窗口是不是在"现在这个"虚拟桌面上。两条判据配合，避免"算成 0 个应用"：
    ///  · 没被 DWM 遮蔽 → 一定在当前桌面（最直接的证据）
    ///  · 被遮蔽了 → 可能是"切换过渡期还没解除遮蔽"，再用桌面 id 复核一次
    /// 两边都说不清时当"在当前桌面"（宁可多显示一个，也不要把 Dock 清空）。
    /// </summary>
    public static bool IsWindowOnCurrentDesktop(IntPtr hwnd)
    {
        var m = Manager();
        if (m == null || hwnd == IntPtr.Zero) return true;

        if (!IsCloaked(hwnd)) return true;

        if (m.GetWindowDesktopId(hwnd, out var own) == 0 && own != Guid.Empty &&
            TryGetCurrentDesktopId(out var current))
            return own == current;

        if (m.IsWindowOnCurrentVirtualDesktop(hwnd, out var on) == 0) return on;
        return true;
    }

    /// <summary>
    /// 窗口是否在指定虚拟桌面上：只查窗口的桌面 id 并和给定值比较，不依赖"当前桌面"缓存，
    /// 也不管 DWM 遮蔽 —— 切桌面瞬间（遮蔽还没解除、全量枚举拿不到东西时）用它做逐个预筛。
    /// 查不到时返回 true（保守保留，等全量枚举结算）。
    /// </summary>
    public static bool IsWindowOnDesktopId(IntPtr hwnd, Guid desktopId)
    {
        var m = Manager();
        if (m == null || hwnd == IntPtr.Zero || desktopId == Guid.Empty) return true;
        try
        {
            if (m.GetWindowDesktopId(hwnd, out var own) == 0 && own != Guid.Empty)
                return own == desktopId;
        }
        catch { }
        return true;
    }

    /// <summary>Dock 自己是不是在当前桌面（它被 cloak 就说明用户切走了）。</summary>
    public static bool SelfOnCurrentDesktop()
    {
        if (_selfWindow == IntPtr.Zero) return true;
        return !IsCloaked(_selfWindow);
    }

    /// <summary>窗口自己的桌面 id（读不到就返回 false，不做"保守当在"的放行）。</summary>
    public static bool TryGetWindowDesktopId(IntPtr hwnd, out Guid id)
    {
        id = Guid.Empty;
        var m = Manager();
        if (m == null || hwnd == IntPtr.Zero) return false;
        try { return m.GetWindowDesktopId(hwnd, out id) == 0 && id != Guid.Empty; }
        catch { return false; }
    }

    /// <summary>全部虚拟桌面的 id，按屏幕上的左右顺序（注册表 VirtualDesktopIDs）。读不到返回 false。</summary>
    public static bool TryGetDesktopOrder(out List<Guid> ids)
    {
        ids = new List<Guid>();
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\VirtualDesktops", false);
            if (key?.GetValue("VirtualDesktopIDs") is not byte[] bytes) return false;
            for (var i = 0; i + 16 <= bytes.Length; i += 16) ids.Add(new Guid(bytes.AsSpan(i, 16)));
            return ids.Count > 0;
        }
        catch { return false; }
    }

    /// <summary>这个窗口需不需要搬：被 cloak 了（在别的桌面），或者桌面 id 和当前不一致。</summary>
    public static bool NeedsFollow(IntPtr hwnd, out bool supported)
    {
        supported = false;
        var m = Manager();
        if (m == null || hwnd == IntPtr.Zero) return false;
        supported = true;
        if (IsCloaked(hwnd)) return true;
        if (m.GetWindowDesktopId(hwnd, out var own) == 0 && own != Guid.Empty &&
            TryGetCurrentDesktopId(out var cur))
            return own != cur;
        return false;
    }

    // ---------------- 搬窗口 ----------------

    /// <summary>
    /// 把窗口搬到 target 桌面，并确认它真的可见了（cloak == 0）。
    /// MoveWindowToDesktop 是同步 COM 调用，返回后 DWM 需要一两帧去 uncloak，所以这里做短重试。
    /// </summary>
    private static bool MoveAndVerify(IntPtr hwnd, Guid target, string who)
    {
        var m = Manager();
        if (m == null || hwnd == IntPtr.Zero) return true;

        if (m.GetWindowDesktopId(hwnd, out var own) == 0 && own == target && !IsCloaked(hwnd)) return true;

        var hr = m.MoveWindowToDesktop(hwnd, ref target);
        if (hr != 0 && hr != unchecked((int)0x8002802B))
            RunLog.AppendFly($"vdesk: {who} MoveWindowToDesktop hr=0x{hr:X8}");

        // 给 DWM 几帧：第一次没 uncloak 就再来一次，最后用"原生 hide→show"重入（系统会把新显示窗口放进当前桌面）
        for (var i = 0; i < 4 && IsCloaked(hwnd); i++)
        {
            if (i == 2)
            {
                Native.ShowWindow(hwnd, Native.SW_HIDE);
                Native.ShowWindow(hwnd, 0x0004 /* SW_SHOWNOACTIVATE */);
                RunLog.AppendFly($"vdesk: {who} 搬完仍被 cloak，用 hide→show 重入");
            }
            Thread.Sleep(20);
        }

        var ok = !IsCloaked(hwnd);
        if (!ok) RunLog.AppendFly($"vdesk: {who} 搬完仍不可见（cloaked）");
        return ok;
    }

    /// <summary>低频窗口（气泡/预览/动画替身层）在"要显示之前"调用一次即可，不必每次切桌面都搬。</summary>
    public static bool EnsureOnCurrentDesktop(IntPtr hwnd, string who = "")
    {
        var m = Manager();
        if (m == null || hwnd == IntPtr.Zero) return true;
        if (!IsCloaked(hwnd)) return true;
        if (!TryGetCurrentDesktopId(out var cur, forceRefresh: true)) return false;
        return MoveAndVerify(hwnd, cur, who);
    }

    // ---------------- 登记 / 事件 ----------------

    // 每次切桌面都必须立刻跟过去的窗口：Dock、顶栏
    private static readonly HashSet<IntPtr> Eager = new();
    // 低频窗口：只在显示前 EnsureOnCurrentDesktop
    private static readonly List<WeakReference<Window>> Targets = new();
    private static readonly List<IntPtr> RawTargets = new();
    private static IntPtr _selfWindow;
    private static readonly object Sync = new();

    /// <summary>Dock 自己被 cloak（= 用户切走了桌面）。宿主据此进入"切换事务"。</summary>
    public static event Action? SelfCloaked;

    /// <summary>窗口已经搬到新桌面之后触发（UI 线程）。</summary>
    public static event Action<Guid>? Followed;

    /// <summary>
    /// "先算后搬"：确定目标桌面后、搬窗口之前调用。此时 Dock 还在旧桌面（被 cloak，用户看不见），
    /// 宿主应当同步枚举并【无动画】一次性提交新列表。超时（默认 150ms）不再等，直接搬。
    /// </summary>
    public static Func<Guid, Task>? BeforeFollow;
    // 300ms：实测"边算边提取图标"能到 200ms+，限时太紧会退化成先搬后算（用户看到跳动）。
    // 图标已改为启动时预热 + 提交后补，正常路径只要 20~60ms，这个值只是保险。
    public static int BeforeFollowTimeoutMs = 300;

    private static IntPtr _cloakHook;
    private static Native.WinEventProc? _cloakProc;
    private static DispatcherTimer? _debounce;
    private static DispatcherTimer? _tick;
    private static bool _following, _again;
    private static long _lastFailLog;

    /// <summary>Dock/顶栏这类"必须跟过去"的窗口，按 [Window] 登记。</summary>
    public static void Register(Window window)
    {
        if (!IsAvailable) return;
        EnsureStarted();
        lock (Sync)
        {
            Targets.RemoveAll(t => !t.TryGetTarget(out _));
            foreach (var t in Targets)
                if (t.TryGetTarget(out var w) && ReferenceEquals(w, window)) return;
            Targets.Add(new WeakReference<Window>(window));
        }
    }

    /// <summary>低频窗口按 HWND 登记（不 eager 跟随，仅用于 cloak 判定与显示前搬）。</summary>
    public static void RegisterHandle(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        EnsureStarted();
        lock (Sync)
        {
            if (!RawTargets.Contains(hwnd)) RawTargets.Add(hwnd);
        }
    }

    /// <summary>登记 Dock 自己：既用于 cloak 判定（决定要不要进入切换事务），也 eager 跟随。</summary>
    public static void RegisterSelf(IntPtr hwnd)
    {
        _selfWindow = hwnd;
        if (hwnd == IntPtr.Zero) return;
        EnsureStarted();
        lock (Sync) Eager.Add(hwnd);
    }

    /// <summary>登记"切桌面必须立刻跟过去"的窗口（顶栏等）。</summary>
    public static void RegisterEager(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        EnsureStarted();
        lock (Sync) Eager.Add(hwnd);
    }

    private static void EnsureStarted()
    {
        if (_cloakHook != IntPtr.Zero || _tick != null) return;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;

        // 记住"当前在哪个桌面"，之后靠注册表变化判断用户是否切了桌面
        TryGetCurrentDesktopId(out _knownDesktopGuid, forceRefresh: true);

        _cloakProc = OnCloakEvent;
        // 只订阅"被 cloak / 解除 cloak"：这是切桌面的即时信号。pid=0 = 全部进程，
        // 但绝不能加 WINEVENT_SKIPOWNPROCESS，否则收不到自己 Dock/顶栏的 cloak。
        _cloakHook = Native.SetWinEventHook(Native.EVENT_OBJECT_CLOAKED, Native.EVENT_OBJECT_UNCLOAKED,
            IntPtr.Zero, _cloakProc, 0, 0, Native.WINEVENT_OUTOFCONTEXT);
        if (_cloakHook == IntPtr.Zero)
            RunLog.AppendFly("vdesk: cloak hook 安装失败，只剩 1s 兜底检查");
        else
            RunLog.AppendFly($"vdesk: cloak hook ok (0x8017/0x8018) = {_cloakHook}");

        _debounce = new DispatcherTimer(DispatcherPriority.Send, dispatcher)
        {
            // 一次切换会连发一串 cloak 事件（Dock/IME/顶栏各一个）：30ms 内合并成一次事务
            Interval = TimeSpan.FromMilliseconds(30)
        };
        _debounce.Tick += (_, _) =>
        {
            _debounce!.Stop();
            _ = FollowNowAsync();
        };

        // 兜底：漏事件、或"搬完没到位"时每秒再看一眼（开销极小）
        _tick = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _tick.Tick += (_, _) =>
        {
            if (_following || (_debounce?.IsEnabled ?? false)) return;
            foreach (var h in EagerWindows())
            {
                if (NeedsFollow(h, out _)) { ScheduleFollow(); break; }
            }
        };
        _tick.Start();
    }

    private static void OnCloakEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (hwnd == IntPtr.Zero || idObject != 0) return;   // 只看窗口本身（OBJID_WINDOW）
        bool mine;
        lock (Sync) mine = Eager.Contains(hwnd) || hwnd == _selfWindow;

        if (evt == Native.EVENT_OBJECT_CLOAKED)
        {
            _lastCloakAt = Environment.TickCount64;   // 进入过渡期：这段时间用 cloak 判"是否在当前桌面"
            Locked(AnyCloaked);                        // 原始信号：台前调度用它抢在系统动画前面盖盖子
            if (mine)
            {
                Locked(SelfCloaked);
                ScheduleFollow();
            }
            else
            {
                // 别的应用的窗口被 cloak —— 几乎只发生在"切虚拟桌面"（UWP 挂起也会，靠 GUID 变化过滤）。
                // Dock 现在不属于任何虚拟桌面（全桌面可见、自身不会被 cloak），切桌面的信号只能从这儿来。
                // 多等一会儿：这会儿新桌面的窗口还没解除遮蔽，立刻枚举会算出 0 个应用。
                ScheduleDesktopCheck(150);
            }
        }
        else if (evt == Native.EVENT_OBJECT_UNCLOAKED && !mine)
        {
            // 新桌面的窗口解除遮蔽 = 它们真的可用了，这是"可以安全枚举"的信号，比固定延时可靠。
            ScheduleDesktopCheck(30);
        }
    }

    /// <summary>最近一次收到 cloak/uncloak 事件的时刻（Environment.TickCount64）：用来诊断"扫早了还是扫慢了"。</summary>
    public static long LastSwitchEventTick => _lastCloakAt;

    /// <summary>Dock/顶栏所在的桌面变了（Dock 全桌面可见时，这个信号来自其它应用的 cloak 事件 + 注册表对比）。</summary>
    public static event Action? DesktopSwitched;

    /// <summary>
    /// 任何窗口被 DWM cloak 的原始信号（不做去抖、不等注册表确认）：切桌面的第一现场。
    /// 探针实测新桌面的窗口在遮蔽事件后 10–20ms 就解除遮蔽并按原位置显示，
    /// 等 DesktopSwitched（去抖 150ms）再动手就来不及盖住中间态了。
    /// </summary>
    public static event Action? AnyCloaked;

    private static DispatcherTimer? _deskCheckTimer;
    private static Guid _knownDesktopGuid;

    // 最近一次"桌面切换"确认到的新桌面 GUID。只有注册表已更新、且和旧桌面不同才算"确认"；
    // 没确认（读不到/还没变）时预筛绝不能拿旧 GUID 筛——那会把新桌面的图标误收掉。
    private static Guid _switchTargetGuid;
    private static bool _switchTargetFresh;

    /// <summary>本次桌面切换是否已确认目标桌面 GUID（预筛收拢用它；没确认就退回枚举结算）。</summary>
    public static bool TryGetSwitchTargetDesktop(out Guid id)
    {
        id = _switchTargetGuid;
        return _switchTargetFresh && id != Guid.Empty;
    }

    /// <summary>一簇 cloak/uncloak 事件合并成一次"当前桌面是否变了"的检查；delayMs 给 DWM 留出解除遮蔽的时间。</summary>
    private static void ScheduleDesktopCheck(int delayMs = 30)
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;
        if (_deskCheckTimer == null)
        {
            _deskCheckTimer = new DispatcherTimer(DispatcherPriority.Send, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(delayMs)
            };
            _deskCheckTimer.Tick += (_, _) =>
            {
                _deskCheckTimer!.Stop();
                CheckDesktopChanged();
            };
        }
        // 已经在等待：把间隔调大一点等更晚的事件，但不要无限延后
        if (_deskCheckTimer.IsEnabled)
        {
            if (_deskCheckTimer.Interval.TotalMilliseconds < delayMs)
                _deskCheckTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
            return;
        }
        _deskCheckTimer.Interval = TimeSpan.FromMilliseconds(delayMs);
        _deskCheckTimer.Start();
    }

    private static long _lastSwitchRaiseAt;

    private static void CheckDesktopChanged()
    {
        // 一簇事件只触发一次；UWP 挂起之类也会 cloak，多刷一次的代价只是一次 15ms 的枚举。
        var now = Environment.TickCount64;
        if (now - _lastSwitchRaiseAt < 200) return;
        _lastSwitchRaiseAt = now;

        if (TryGetCurrentDesktopId(out var cur, forceRefresh: true) && cur != Guid.Empty && cur != _knownDesktopGuid)
        {
            _knownDesktopGuid = cur;
            _switchTargetGuid = cur;
            _switchTargetFresh = true;      // 注册表已更新：预筛可以放心用这个 GUID 收拢别桌面图标
            RunLog.AppendFly($"vdesk: 桌面切换 -> {Short(cur)}");
        }
        else
        {
            _switchTargetFresh = false;     // GUID 没读到/还没变：预筛没有可靠目标，退回枚举结算
            // GUID 还没更新（注册表有一两百毫秒延迟）：不能因为读不到就当没切换 ——
            // 这时枚举会用 cloak 判断（过渡期），照样能算对。
            RunLog.AppendFly("vdesk: 窗口遮蔽变化 -> 按切桌面刷新");
        }

        _lastCloakAt = now;      // 之后 600ms 是过渡期：过滤走 cloak
        Locked(DesktopSwitched);
    }

    private static void Locked(Action? a)
    {
        try { a?.Invoke(); } catch (Exception ex) { RunLog.AppendFly("vdesk: 事件处理异常 " + ex.Message); }
    }

    private static void ScheduleFollow()
    {
        if (_debounce == null) return;
        if (!_debounce.IsEnabled) _debounce.Start();
    }

    /// <summary>对外：立刻检查并跟随（低频窗口显示前、宿主强制刷新时用）。</summary>
    public static Task FollowNowAsync() => FollowCoreAsync();

    private static async Task FollowCoreAsync()
    {
        if (_following) { _again = true; return; }
        _following = true;
        try
        {
            do
            {
                _again = false;
                await FollowOnceAsync();
            } while (_again);
        }
        finally
        {
            _following = false;
        }
    }

    private static async Task FollowOnceAsync()
    {
        var m = Manager();
        if (m == null) return;
        InvalidateCurrentDesktop();

        var need = EagerWindows().Where(h => NeedsFollow(h, out _)).ToList();
        if (need.Count == 0) return;

        if (!TryGetCurrentDesktopId(out var target, forceRefresh: true))
        {
            // 注册表可能比 cloak 事件晚几十毫秒：短轮询补上，仍拿不到就下次事件再来
            for (var i = 0; i < 3 && !TryGetCurrentDesktopId(out target, true); i++)
                await Task.Delay(40);
            if (target == Guid.Empty)
            {
                LogThrottled($"vdesk: 需要跟随但取不到当前桌面 GUID（{need.Count} 个窗口）");
                return;
            }
        }

        // 1) 先算：Dock 仍在旧桌面、被 cloak，用户看不见 —— 这里把新列表算好并瞬时提交
        var hook = BeforeFollow;
        if (hook != null)
        {
            try
            {
                var task = hook(target);
                if (await Task.WhenAny(task, Task.Delay(BeforeFollowTimeoutMs)) != task)
                    RunLog.AppendFly("vdesk: BeforeFollow 超时，先搬窗口");
            }
            catch (Exception ex)
            {
                RunLog.AppendFly("vdesk: BeforeFollow 异常 " + ex.Message);
            }
        }

        // 2) 后搬
        foreach (var h in need) MoveAndVerify(h, target, Name(h));

        TryGetCurrentDesktopId(out var now, forceRefresh: true);
        Locked(() => Followed?.Invoke(now));
        RunLog.AppendFly($"vdesk: 跟随完成 target={Short(target)} windows={need.Count}");
    }

    private static IEnumerable<IntPtr> EagerWindows()
    {
        List<IntPtr> list;
        lock (Sync) list = Eager.ToList();
        foreach (var h in list) yield return h;
    }

    private static string Name(IntPtr h)
    {
        if (h == _selfWindow) return "Dock";
        var len = Native.GetWindowTextLength(h);
        if (len > 0)
        {
            var sb = new System.Text.StringBuilder(128);
            Native.GetWindowText(h, sb, 128);
            if (sb.Length > 0) return sb.ToString();
        }
        return "0x" + h.ToInt64().ToString("X");
    }

    private static void LogThrottled(string message)
    {
        var now = Environment.TickCount64;
        if (now - _lastFailLog < 2000) return;
        _lastFailLog = now;
        RunLog.AppendFly(message);
    }

    private static string Short(Guid g) => g == Guid.Empty ? "-" : g.ToString()[..8];

    /// <summary>把 WeakReference 登记的窗口也纳入 eager 跟随（顶栏、以及早期版本的兼容路径）。</summary>
    public static void PromoteRegisteredToEager()
    {
        List<Window> wins;
        lock (Sync)
        {
            Targets.RemoveAll(t => !t.TryGetTarget(out _));
            wins = Targets.Select(t => t.TryGetTarget(out var w) ? w : null)
                .Where(w => w != null).Select(w => w!).ToList();
        }
        foreach (var w in wins)
        {
            if (!w.IsLoaded) continue;
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd != IntPtr.Zero) RegisterEager(hwnd);
        }
    }
}
