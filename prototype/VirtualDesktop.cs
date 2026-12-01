using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;

namespace MacDockPrototype;

/// <summary>
/// Windows 虚拟桌面支持：只用微软公开文档化、Win10/Win11 都稳定的 IVirtualDesktopManager。
///
/// 为什么不用 IVirtualDesktopPinnedApps / IVirtualDesktopManagerInternal：
/// 那套接口没有文档，每个 Windows 版本 vtable 都在变（Win11 22H2/23H2/24H2 各不相同），
/// 系统一更新就会抛 AccessViolation 把整个 Dock 带崩。这里只做三件公开能力能表达的事：
///   · IsWindowOnCurrentVirtualDesktop —— 判断窗口在不在"现在这个"桌面（过滤应用、判断自己该不该跟过去）
///   · GetWindowDesktopId            —— 取窗口所在桌面的 GUID（和当前桌面对比）
///   · MoveWindowToDesktop           —— 把 Dock / 顶栏搬到当前桌面
/// 代价是"没有桌面切换事件"：只能轻量轮询（300ms 一次，单次是一个很快的 COM 调用）来发现切换。
/// </summary>
internal static class VirtualDesktop
{
    // CLSID_VirtualDesktopManager {AA509086-5CA9-4C25-8F95-589D3C07B48A}
    // IID_IVirtualDesktopManager   {A5CD92FF-29BE-454C-8D04-D82879FB3F1B}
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
                // 极老的系统 / 被精简过的镜像上没有这个 COM 对象：整体降级成"不筛不跟"，Dock 照常用
                Mgr = null;
            }
        }

        public void Dispose()
        {
            try { if (Mgr is not null && Marshal.IsComObject(Mgr)) Marshal.ReleaseComObject(Mgr); }
            catch { /* 释放失败不影响使用 */ }
        }
    }

    // 一个线程一份 COM 对象：UI 线程是 STA，窗口枚举在工作线程（MTA）上跑，
    // 跨套间共用同一个 RCW 会走代理，既慢又可能在切换桌面时抛异常。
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

    // ---------------- 当前桌面 GUID ----------------

    // 没有公开的"当前桌面 GUID"接口。办法是：找一个**必定在当前桌面**的窗口（前台窗口 / 光标下的窗口 /
    // 任意可见且没被 DWM cloak 的窗口），用 GetWindowDesktopId 取它的桌面 id —— 那就是当前桌面。
    // 结果缓存 250ms：一次刷新要判几十个窗口，不能每个都去枚举一遍。
    private static Guid _currentId = Guid.Empty;
    private static long _currentAt;
    private static readonly object CurrentLock = new();
    private const int CurrentTtlMs = 250;

    public static void InvalidateCurrentDesktop() => _currentAt = 0;

    /// <summary>Dock 自己的窗口：用来"提前发现桌面切换"（它一旦不在当前桌面，缓存肯定是旧的）。</summary>
    private static IntPtr _selfWindow;

    public static void RegisterSelf(IntPtr hwnd) => _selfWindow = hwnd;

    /// <summary>桌面切换（有人得跟着搬）时触发：Dock 收到后立刻重扫应用列表，不用等兜底轮询。</summary>
    public static event Action? DesktopChanged;

    private static void RaiseDesktopChanged()
    {
        try { DesktopChanged?.Invoke(); }
        catch { /* 订阅方出错不影响跟随 */ }
    }

    public static bool TryGetCurrentDesktopId(out Guid id, bool forceRefresh = false)
    {
        id = Guid.Empty;
        var m = Manager();
        if (m == null) return false;

        // 自己的窗口不在当前桌面 = 刚刚切过桌面，缓存的"当前桌面"已经过期：
        // 先清掉再算，否则这一轮会把新桌面上的应用全判成"别的桌面"筛掉，Dock 闪一下空。
        // 两条判定同 NeedsFollow：API 的 on-current 有滞后，GUID 比对是即时的。
        if (_selfWindow != IntPtr.Zero &&
            (DiffersFromUserDesktop(_selfWindow, m) ||
             (m.IsWindowOnCurrentVirtualDesktop(_selfWindow, out var selfOnCurrent) == 0 && !selfOnCurrent)))
        {
            _currentAt = 0;
            forceRefresh = true;
        }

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

        var found = ProbeCurrentDesktop(m);
        if (found == Guid.Empty) return false;

        lock (CurrentLock)
        {
            _currentId = found;
            _currentAt = Environment.TickCount64;
        }
        id = found;
        return true;
    }

    private static Guid ProbeCurrentDesktop(IVirtualDesktopManager m)
    {
        // 1) 前台窗口：切换桌面之后系统一定会把焦点给新桌面上的某个窗口，最可靠
        foreach (var h in ProbeWindows())
        {
            if (IsCloaked(h)) continue;
            if (m.IsWindowOnCurrentVirtualDesktop(h, out var on) != 0 || !on) continue;
            if (m.GetWindowDesktopId(h, out var id) != 0 || id == Guid.Empty) continue;
            return id;
        }
        return Guid.Empty;
    }

    /// <summary>候选窗口：前台窗口 → 光标下的窗口 → 枚举出来的可见顶层窗口（都跳过我们自己）。</summary>
    private static IEnumerable<IntPtr> ProbeWindows()
    {
        var fg = Native.GetForegroundWindow();
        if (IsForeign(fg)) yield return fg;

        if (Native.GetCursorPos(out var pt))
        {
            var under = Native.WindowFromPoint(pt);
            var root = Native.GetAncestor(under, Native.GA_ROOT);
            foreach (var h in new[] { under, root })
                if (IsForeign(h) && h != fg) yield return h;
        }

        var seen = new List<IntPtr>();
        Native.EnumWindows((h, _) =>
        {
            if (seen.Count >= 24) return false;
            if (!Native.IsWindowVisible(h)) return true;
            if (!IsForeign(h)) return true;
            seen.Add(h);
            return true;
        }, IntPtr.Zero);

        foreach (var h in seen)
        {
            if (h == fg) continue;
            yield return h;
        }
    }

    /// <summary>
    /// 一定要排除自己的窗口：切桌面的那一刻 Dock 自己还留在旧桌面上，
    /// 拿它当基准算出来的是"旧桌面 GUID"，会把 Dock 又搬回去，来回跳。
    /// </summary>
    private static bool IsForeign(IntPtr h)
    {
        if (h == IntPtr.Zero) return false;
        Native.GetWindowThreadProcessId(h, out var pid);
        return pid != (uint)Environment.ProcessId;
    }

    /// <summary>
    /// 用户正看着的那个窗口（前台窗口，拿不到就用光标下的窗口，再不行就找任意可见、没被 DWM cloak 的别人的窗口）；
    /// 只认别人的窗口。它一定在当前桌面上，是"现在桌面是哪个"的可靠参照。
    /// 兜底枚举这一条很关键：切桌面后如果前台/光标压在我们自己的 Dock 上，就只有它能给出参照，
    /// 否则退回 IsWindowOnCurrentVirtualDesktop 会晚 1 秒多才生效（实测就是这个让 Dock 慢半拍）。
    /// </summary>
    private static IntPtr UserDesktopWindow()
    {
        var fg = Native.GetForegroundWindow();
        if (IsForeign(fg) && !IsCloaked(fg)) return fg;

        if (Native.GetCursorPos(out var pt))
        {
            var root = Native.GetAncestor(Native.WindowFromPoint(pt), Native.GA_ROOT);
            if (IsForeign(root) && !IsCloaked(root)) return root;
        }

        var pick = IntPtr.Zero;
        Native.EnumWindows((h, _) =>
        {
            if (!Native.IsWindowVisible(h) || !IsForeign(h) || IsCloaked(h)) return true;
            pick = h;
            return false;
        }, IntPtr.Zero);
        return pick;
    }

    /// <summary>
    /// 这个窗口的桌面和"用户正在看的窗口"的桌面不一样吗（纯 GUID 比较）。
    /// 为什么不用 IsWindowOnCurrentVirtualDesktop 一条路：切桌面后它有几秒的滞后
    /// （实测 Dock 因此晚 1.8s 才搬过去，用户看到的是"切过去 Dock 不在"），
    /// GUID 比较是即时的，两条路取"或"，谁先发现就谁触发。
    /// </summary>
    private static bool DiffersFromUserDesktop(IntPtr hwnd, IVirtualDesktopManager m)
    {
        var reference = UserDesktopWindow();
        if (reference == IntPtr.Zero) return false;
        if (m.GetWindowDesktopId(reference, out var userDesktop) != 0 || userDesktop == Guid.Empty) return false;
        if (m.GetWindowDesktopId(hwnd, out var own) != 0 || own == Guid.Empty) return false;
        return own != userDesktop;
    }

    private static bool IsCloaked(IntPtr h) =>
        Native.DwmGetWindowAttribute(h, Native.DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0;

    // ---------------- 查询 / 跟随 ----------------

    /// <summary>
    /// 这个窗口是不是在现在这个虚拟桌面上。
    /// 优先比 GUID（IsWindowOnCurrentVirtualDesktop 对少数工具窗会误报 false，那会让应用从 Dock 上
    /// 凭空消失）；两边都问不出来时一律当"在当前桌面"——宁可多显示一个，也不要漏掉用户正在用的应用。
    /// </summary>
    /// <summary>
    /// 这个窗口是否需要搬到当前桌面。两条路取或：
    /// · IsWindowOnCurrentVirtualDesktop（文档化，但切桌面后有几秒滞后）
    /// · 和"用户正在看的窗口"比桌面 GUID（即时，切完立刻就能发现）
    /// </summary>
    public static bool NeedsFollow(IntPtr hwnd, out bool supported)
    {
        supported = false;
        var m = Manager();
        if (m == null || hwnd == IntPtr.Zero) return false;
        supported = true;
        if (m.IsWindowOnCurrentVirtualDesktop(hwnd, out var on) == 0 && !on) return true;
        return DiffersFromUserDesktop(hwnd, m);
    }

    /// <summary>Dock 自己是不是在当前桌面（决定要不要按"刚切过桌面"处理应用列表）。</summary>
    public static bool SelfOnCurrentDesktop()
    {
        if (_selfWindow == IntPtr.Zero) return true;
        return !NeedsFollow(_selfWindow, out _);
    }

    public static bool IsWindowOnCurrentDesktop(IntPtr hwnd)
    {
        var m = Manager();
        if (m == null || hwnd == IntPtr.Zero) return true;

        if (TryGetCurrentDesktopId(out var current) &&
            m.GetWindowDesktopId(hwnd, out var own) == 0 && own != Guid.Empty)
            return own == current;

        if (m.IsWindowOnCurrentVirtualDesktop(hwnd, out var on) == 0) return on;
        return true;
    }

    /// <summary>
    /// 把自己（Dock / 顶栏 / 浮层宿主）搬到当前桌面。本来就在当前桌面时什么都不做。
    /// 返回 true 表示"现在它已经在当前桌面上了"（含本来就好的情况）。
    /// </summary>
    public static bool EnsureOnCurrentDesktop(IntPtr hwnd, string who = "")
    {
        var m = Manager();
        if (m == null || hwnd == IntPtr.Zero) return true;

        if (m.IsWindowOnCurrentVirtualDesktop(hwnd, out var on) == 0 && on) return true;

        // 缓存的"当前桌面"可能是切换前那个，这里必须现算，否则会把窗口搬回旧桌面
        if (!TryGetCurrentDesktopId(out var current, forceRefresh: true))
        {
            RunLog.AppendFly($"vdesk: {who} 需要跟随，但取不到当前桌面 GUID");
            return false;
        }

        var hr = m.MoveWindowToDesktop(hwnd, ref current);
        if (hr != 0)
        {
            RunLog.AppendFly($"vdesk: {who} MoveWindowToDesktop failed hr=0x{hr:X8} hwnd={hwnd}");
            return false;
        }

        // 搬完就把"当前桌面"缓存校准成它落到的那个桌面：紧接着的那次应用枚举必须按新桌面对比，
        // 否则会拿切换前的旧 GUID 去比 → 新桌面上的应用全被当成"别的桌面"筛掉，Dock 闪一下空。
        try
        {
            if (m.GetWindowDesktopId(hwnd, out var landed) == 0 && landed != Guid.Empty)
            {
                lock (CurrentLock)
                {
                    _currentId = landed;
                    _currentAt = Environment.TickCount64;
                }
            }
            else
            {
                InvalidateCurrentDesktop();
            }
        }
        catch
        {
            InvalidateCurrentDesktop();
        }

        RunLog.AppendFly($"vdesk: {who} moved to desktop {current}");
        return true;
    }

    // ---------------- 定时跟随（Dock / 顶栏 / 浮层） ----------------

    // 没有桌面切换事件可用，所以登记进来的窗口每 300ms 轻量查一次：
    // 只有"不在当前桌面"时才动，静止时每次就一个 COM 查询（微秒级），不影响渲染。
    private static readonly List<WeakReference<Window>> Targets = new();
    // 直接用 hwnd 登记的（DComp/D3D 动画宿主不是 WPF Window）
    private static readonly List<IntPtr> RawTargets = new();
    // 上次尝试搬某个窗口的时刻：GUID 比对是即时的，所以一发现就搬（不等第 2 次），
    // 用 400ms 冷却防止失败时每 120ms 重试一次把日志刷满。
    private static readonly Dictionary<IntPtr, long> LastAttempt = new();
    private static DispatcherTimer? _timer;
    private static readonly object Sync = new();

    public static void Register(Window window)
    {
        if (!IsAvailable) return;
        lock (Sync)
        {
            Targets.RemoveAll(t => !t.TryGetTarget(out _));
            foreach (var t in Targets)
                if (t.TryGetTarget(out var w) && ReferenceEquals(w, window)) return;
            Targets.Add(new WeakReference<Window>(window));
        }
        EnsureTimer();
    }

    /// <summary>按 HWND 登记一个"要跟着当前桌面走"的窗口（动画替身层这类非 WPF Window 的宿主）。</summary>
    public static void RegisterHandle(IntPtr hwnd)
    {
        if (!IsAvailable || hwnd == IntPtr.Zero) return;
        lock (Sync)
        {
            if (RawTargets.Contains(hwnd)) return;
            RawTargets.Add(hwnd);
        }
        EnsureTimer();
    }

    private static void EnsureTimer()
    {
        if (_timer != null) return;
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;
        _timer = new DispatcherTimer(DispatcherPriority.Input, dispatcher)
        {
            // 120ms 查一次（单次就一个 COM 查询）：切桌面到 Dock 搬过去 ≈ 250ms，
            // 用户基本感觉不到延迟；再慢就会看到"Dock 先消失一下才在新桌面冒出来"。
            Interval = TimeSpan.FromMilliseconds(120)
        };
        _timer.Tick += (_, _) => FollowRegistered();
        _timer.Start();
    }

    /// <summary>400ms 内的重复尝试直接跳过（搬失败时别每 120ms 刷一次日志）。</summary>
    private static bool InCooldown(IntPtr hwnd)
    {
        var now = Environment.TickCount64;
        lock (Sync)
        {
            if (LastAttempt.TryGetValue(hwnd, out var at) && now - at < 400) return true;
            if (LastAttempt.Count > 64) LastAttempt.Clear();
            LastAttempt[hwnd] = now;
            return false;
        }
    }

    private static void FollowRegistered()
    {
        List<Window> windows;
        IntPtr[] raw;
        lock (Sync)
        {
            Targets.RemoveAll(t => !t.TryGetTarget(out _));
            windows = Targets.Select(t => t.TryGetTarget(out var w) ? w : null)
                .Where(w => w != null).Select(w => w!).ToList();
            raw = RawTargets.ToArray();
        }

        var changed = false;
        foreach (var hwnd in raw)
        {
            try
            {
                if (hwnd == IntPtr.Zero) continue;
                if (!NeedsFollow(hwnd, out _)) continue;
                if (InCooldown(hwnd)) continue;
                if (EnsureOnCurrentDesktop(hwnd, "overlay")) changed = true;
            }
            catch
            {
                // 单个宿主跟随失败不影响其它
            }
        }

        foreach (var w in windows)
        {
            try
            {
                if (!w.IsLoaded) continue;
                var hwnd = new WindowInteropHelper(w).Handle;
                if (hwnd == IntPtr.Zero) continue;
                if (!NeedsFollow(hwnd, out var supported)) continue;
                if (!supported) continue;
                if (InCooldown(hwnd)) continue;

                var name = string.IsNullOrEmpty(w.Title) ? w.GetType().Name : w.Title;
                if (!EnsureOnCurrentDesktop(hwnd, name)) continue;
                changed = true;

                // MoveWindowToDesktop 之后系统有时把窗口留在隐藏态：它本来是可见的话补一次 SHOWNOACTIVATE，
                // 不然用户看到的就是"Dock 跟着切过去了但没画出来"。
                if (w.IsVisible && !Native.IsWindowVisible(hwnd))
                    Native.ShowWindow(hwnd, 0x0004 /* SW_SHOWNOACTIVATE */);
            }
            catch
            {
                // 单个窗口跟随失败不影响其它窗口
            }
        }

        // 切桌面换了桌面：Dock 立刻重扫应用列表（不然要等 4s 兜底轮询才把别的桌面的应用换掉）
        if (changed) RaiseDesktopChanged();
    }
}
