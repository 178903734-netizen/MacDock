using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace MacDockPrototype;

/// <summary>
/// Windows 系统托盘（右下角那排图标）的枚举与点击转发，外加「应用请求注意（任务栏闪烁）」的监听。
///
/// 为什么要读托盘而不是"有窗口的程序"：
///   用户在菜单栏点「后台应用」时，期待的是右下角托盘那一排（微信、输入法、显卡工具…），
///   右键要弹出**那个程序自己的菜单**。原来那份列表是自己拼的"所有带窗口的进程"，
///   右键自然只能给出我们自造的四个菜单项。
///
/// 枚举原理（Explorer 的托盘是跨进程 Toolbar）：
///   1. Shell_TrayWnd → TrayNotifyWnd → SysPager → ToolbarWindow32「用户提示通知区域」
///   2. 在 explorer.exe 里 VirtualAllocEx 一块 TBBUTTON，SendMessage(TB_GETBUTTON) 后用
///      ReadProcessMemory 读回 —— TBBUTTON 无法跨进程直接取，必须借对方地址空间。
///   3. TBBUTTON.dwData 指向 explorer 里的 TRAYDATA，其首字段就是托盘图标的回调窗口句柄。
///   4. 句柄 → 进程 → exe：图标和名字都从 exe 取，比猜 TRAYDATA 布局稳。
///
/// 点击转发：把 WM_LBUTTON*/WM_RBUTTON* 直接 Post 给托盘图标自己的回调窗口，
/// 程序看到的就是"用户在托盘上点了它"，于是自己弹自己的菜单。
///
/// 闪烁监听：RegisterShellHookWindow + HSHELL_FLASH。微信/QQ 这类应用来消息时闪的是
/// 任务栏按钮（不是系统 toast），而 MacDock 把任务栏藏起来了 —— 以前 SetWinEventHook 的
/// EVENT_SYSTEM_ALERT 接不到任何东西（日志里 0 次），换这条才有信号。
/// </summary>
internal static class TrayIcons
{
    public sealed class TrayIcon
    {
        /// <summary>托盘图标的回调窗口句柄（点击要发给它）。</summary>
        public IntPtr TrayHwnd;
        /// <summary>托盘图标 ID（Shell_NotifyIcon 的 uID，转发点击时必须带上）。</summary>
        public uint Id;
        /// <summary>
        /// 程序注册的回调消息（Shell_NotifyIcon 的 uCallbackMessage）。
        /// 用户点托盘图标时，系统就是把这条消息发给 TrayHwnd，wParam=Id、LOWORD(lParam)=鼠标消息。
        /// 想让它弹出**它自己的菜单**，就必须照系统的方式发这条消息，光发 WM_RBUTTONUP 很多程序不认。
        /// </summary>
        public uint CallbackMessage;
        public uint Pid;
        public string Exe = "";
        public string Name = "";
        /// <summary>该进程的主窗口（用来"点击进入应用"）。可能为 0。</summary>
        public IntPtr MainWindow;
    }

    /// <summary>某个窗口请求用户注意（任务栏闪烁）。参数是那个窗口的句柄。</summary>
    public static event Action<IntPtr>? Flashed;

    // 右键转发方式缓存：同一个托盘图标上次靠哪一级弹出来的菜单，下次直接试那一级，
    // 不用每次从头串行探测（原来光等超时就要 1.2 秒起）。四级全失败的图标记一个短时负缓存，
    // 20 秒内再右击只快速试一次标准姿势就走兜底，避免反复点、反复干等几秒。
    static readonly Dictionary<string, string> _rightHowCache = new();
    static readonly Dictionary<string, long> _rightFailAt = new();

    static string RightKey(TrayIcon icon) =>
        $"{icon.Pid}:{icon.Id}:0x{icon.TrayHwnd.ToInt64():X}:0x{icon.CallbackMessage:X}";

    // ---------------- 枚举托盘图标 ----------------

    public static List<TrayIcon> Enumerate()
    {
        var result = new List<TrayIcon>();
        var seenPid = new HashSet<uint>();
        foreach (var toolbar in FindTrayToolbars())
            ScanToolbar(toolbar, result, seenPid);
        return result;
    }

    /// <summary>
    /// 扫一个托盘 Toolbar。Win11 会把新注册的图标放进「系统升级的通知区域」（溢出区），
    /// 只读「用户提示通知区域」会漏掉一大半第三方图标，所以两个 Toolbar 都要扫。
    /// </summary>
    static void ScanToolbar(IntPtr toolbar, List<TrayIcon> result, HashSet<uint> seenPid)
    {
        if (toolbar == IntPtr.Zero) return;

        GetWindowThreadProcessId(toolbar, out var explorerPid);
        if (explorerPid == 0) return;

        var count = (int)SendMessageTimeout(toolbar, TB_BUTTONCOUNT, IntPtr.Zero, IntPtr.Zero,
            SMTO_ABORTIFHUNG, 200, out var cr) != IntPtr.Zero ? (int)cr.ToInt64() : 0;
        if (count <= 0 || count > 512) return;

        var hProc = OpenProcess(PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE, false, explorerPid);
        if (hProc == IntPtr.Zero)
        {
            RunLog.AppendFly($"tray: open explorer pid={explorerPid} failed err={Marshal.GetLastWin32Error()}");
            return;
        }

        var remote = VirtualAllocEx(hProc, IntPtr.Zero, (IntPtr)Math.Max(0x1000, 64 * count),
            MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        try
        {
            if (remote == IntPtr.Zero) return;

            var buf = new byte[512];
            for (var i = 0; i < count; i++)
            {
                if (SendMessageTimeout(toolbar, TB_GETBUTTON, (IntPtr)i, remote,
                        SMTO_ABORTIFHUNG, 200, out _) == IntPtr.Zero) continue;
                if (!ReadProcessMemory(hProc, remote, buf, buf.Length, out var got) || got < 24) continue;

                // TBBUTTON (x64): iBitmap(4) idCommand(4) fsState(1) fsStyle(1) [2 pad] dwData(8) iString(8)
                var dwData = BitConverter.ToInt64(buf, 16);
                if (dwData == 0) continue;

                // dwData → explorer 里的 TRAYDATA：hwnd(8) + uID(4) + uCallbackMessage(4)
                var trayData = new byte[16];
                if (!ReadProcessMemory(hProc, (IntPtr)dwData, trayData, trayData.Length, out var g2) || g2 < 16) continue;
                var tmp = (IntPtr)BitConverter.ToInt64(trayData, 0);
                if (tmp == IntPtr.Zero) continue;
                var iconId = BitConverter.ToUInt32(trayData, 8);
                var callbackMsg = BitConverter.ToUInt32(trayData, 12);

                GetWindowThreadProcessId(tmp, out var pid);
                if (pid == 0 || pid == (uint)Environment.ProcessId) continue;
                if (!seenPid.Add(pid)) continue;          // 同一程序多个图标只留一个

                var exe = Native.GetProcessPath(pid) ?? "";
                if (exe.Length == 0) continue;
                var leaf = System.IO.Path.GetFileNameWithoutExtension(exe);
                if (IsSystemTrayLeaf(leaf)) continue;

                result.Add(new TrayIcon
                {
                    TrayHwnd = tmp,
                    Id = iconId,
                    CallbackMessage = callbackMsg,
                    Pid = pid,
                    Exe = exe,
                    Name = FriendlyName(exe, leaf),
                    MainWindow = FindMainWindow(pid),
                });
            }
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("tray: enumerate failed " + ex.Message);
        }
        finally
        {
            if (remote != IntPtr.Zero) VirtualFreeEx(hProc, remote, IntPtr.Zero, MEM_RELEASE);
            CloseHandle(hProc);
        }
    }

    /// <summary>系统自己的托盘项（时钟/音量/网络/输入指示/操作中心）不进「后台应用」。</summary>
    static bool IsSystemTrayLeaf(string leaf) =>
        leaf.Equals("explorer", StringComparison.OrdinalIgnoreCase) ||
        leaf.Equals("MacDockPrototype", StringComparison.OrdinalIgnoreCase) ||
        leaf.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase) ||
        leaf.Equals("SecurityHealthSystray", StringComparison.OrdinalIgnoreCase) ||
        leaf.Equals("ShellExperienceHost", StringComparison.OrdinalIgnoreCase) ||
        leaf.Equals("SystemSettings", StringComparison.OrdinalIgnoreCase);

    /// <summary>显示名优先用 exe 自己登记的「文件说明」（微信 → 微信），退回 exe 名。</summary>
    static string FriendlyName(string exe, string leaf)
    {
        try
        {
            var d = FileVersionInfo.GetVersionInfo(exe).FileDescription;
            if (!string.IsNullOrWhiteSpace(d) && d.Length <= 24 && !d.Contains(".dll", StringComparison.OrdinalIgnoreCase))
                return d.Trim();
        }
        catch { /* 读不到就用 exe 名 */ }
        return leaf;
    }

    static IntPtr FindMainWindow(uint pid)
    {
        var hit = IntPtr.Zero;
        Native.EnumWindows((h, _) =>
        {
            if (!Native.IsWindowVisible(h)) return true;
            GetWindowThreadProcessId(h, out var p);
            if (p != pid) return true;
            if (GetWindow(h, GW_OWNER) != IntPtr.Zero) return true;   // 跳过工具窗口
            var sb = new StringBuilder(8);
            GetClassName(h, sb, 8);
            if (sb.ToString() is "tooltips_class32" or "IME") return true;
            hit = h;
            return false;
        }, IntPtr.Zero);
        return hit;
    }

    /// <summary>
    /// 所有托盘 Toolbar：「用户提示通知区域」（可见那排）和「系统升级的通知区域」（溢出区）。
    /// Win11 把新注册的第三方图标直接放进溢出区，只读前者会漏图标。
    /// </summary>
    static List<IntPtr> FindTrayToolbars()
    {
        var hits = new List<IntPtr>();
        var bars = new List<IntPtr>();
        var main = FindWindowW("Shell_TrayWnd", null);
        if (main != IntPtr.Zero) bars.Add(main);
        var overflow = FindWindowW("NotifyIconOverflowWindow", null);
        if (overflow != IntPtr.Zero) bars.Add(overflow);

        foreach (var bar in bars)
        {
            var list = new List<IntPtr>();
            EnumChildWindows(bar, (h, _) =>
            {
                var cls = new StringBuilder(64);
                GetClassName(h, cls, cls.Capacity);
                if (cls.ToString() == "ToolbarWindow32") list.Add(h);
                return true;
            }, IntPtr.Zero);

            // 「用户提示通知区域」（可见那排）优先，其余（溢出那排）跟在后面
            list.Sort((a, b) =>
            {
                var ta = new StringBuilder(128);
                GetWindowText(a, ta, ta.Capacity);
                var tb = new StringBuilder(128);
                GetWindowText(b, tb, tb.Capacity);
                return Score(tb.ToString()).CompareTo(Score(ta.ToString()));
                static int Score(string t) => t.Contains("用户提示") ? 10 : t.Contains("通知区域") ? 5 : 0;
            });
            hits.AddRange(list);
        }
        return hits;
    }

    // ---------------- 右键转发：让它自己弹原生菜单 ----------------

    /// <summary>右键转发的结果，写日志/决定要不要兜底都靠它。</summary>
    public sealed class RightResult
    {
        public bool Opened;
        /// <summary>callback=回调消息 / rawbutton=裸鼠标消息 / contextmenu=WM_CONTEXTMENU / none=没弹出来。</summary>
        public string How = "none";
        public string PopupClass = "";
        public long PopupHwnd;
        /// <summary>每一级尝试的结果（诊断用）。</summary>
        public List<string> Attempts = new();
        public override string ToString() =>
            $"opened={Opened} how={How} popup={PopupClass}#0x{PopupHwnd:X} attempts=[{string.Join(" / ", Attempts)}]";
    }

    /// <summary>
    /// 右键托盘图标：把它**自己的**右键菜单弹出来（和右下角托盘右键一模一样）。
    ///
    /// 为什么要发回调消息而不是 WM_RBUTTONUP：程序用 Shell_NotifyIcon 注册的是
    /// "uCallbackMessage + uID"，用户点击时系统发的是 uCallbackMessage（wParam=uID、
    /// LOWORD(lParam)=WM_RBUTTONUP）。很多程序只认这条消息，直接 PostMessage(WM_RBUTTONUP)
    /// 它们根本不处理，于是就"点了没反应"。
    ///
    /// 四级尝试 + 真实检测：每发一种都看对方进程有没有弹出一层新的菜单窗口（类名 #32768 或浮层），
    /// 弹出来了才算成功；都不行就返回 none，由调用方决定兜底（不硬凑）。
    /// </summary>
    public static async Task<RightResult> InvokeRightAsync(TrayIcon icon, int x, int y)
    {
        if (icon.TrayHwnd == IntPtr.Zero) return new RightResult();

        // 程序弹菜单是以"当前光标"为锚点的。调用方传的就是用户点下去的位置时，光标本来就在那儿，
        // 一动不动（之前无条件 SetCursorPos 到行中心，用户每右键一次指针就瞬移一下）。
        // 只有坐标和光标真的对不上（诊断入口、键盘触发）才临时挪过去，菜单出来后立刻放回原处。
        var moved = false;
        Native.POINT orig = default;
        try
        {
            if (Native.GetCursorPos(out orig) && (Math.Abs(orig.X - x) > 3 || Math.Abs(orig.Y - y) > 3))
            {
                SetCursorPos(x, y);
                moved = true;
            }
        }
        catch { /* 读不到光标就不动它，菜单位置可能偏一点 */ }

        try { return await InvokeRightCoreAsync(icon, x, y); }
        finally
        {
            if (moved) { try { SetCursorPos(orig.X, orig.Y); } catch { } }
        }
    }

    static async Task<RightResult> InvokeRightCoreAsync(TrayIcon icon, int x, int y)
    {
        var res = new RightResult();
        var lp = MakeLParam(x, y);
        var key = RightKey(icon);
        string? cachedHow = null;
        _rightHowCache.TryGetValue(key, out cachedHow);
        var recentFail = cachedHow == null
            && _rightFailAt.TryGetValue(key, out var failAt)
            && Environment.TickCount64 - failAt is >= 0 and <= 20000;

        // 尝试顺序：上次成功的方式排第一（多等一会儿，兼容偏慢的程序）；最近刚全失败过，
        // 只快速试一次标准姿势就收手走兜底；其余按 callback → callback-contextmenu →
        // rawbutton → callback-send 全走一遍，但每级超时都比以前短得多——菜单正常都是
        // 一两百毫秒内画出来，等满一秒只会让用户觉得卡死。
        var order = new List<string>();
        void Add(string how) { if (!order.Contains(how)) order.Add(how); }
        if (cachedHow != null) Add(cachedHow);
        if (recentFail) Add("callback");
        else { Add("callback"); Add("callback-contextmenu"); Add("rawbutton"); Add("callback-send"); }

        foreach (var how in order)
        {
            // 需要回调消息的那几级，图标没注册回调就跳过（和以前行为一致）
            if (how != "rawbutton" && icon.CallbackMessage == 0) continue;

            var waitMs = how == cachedHow ? 1300
                : how == "callback" ? 650
                : how == "callback-send" ? 300
                : 450;
            bool ok;
            var label = how + ":no-menu";

            if (how == "callback")
            {
                // ① 程序注册的回调消息 + 右键抬起（标准姿势）
                var before = VisibleWindowsOf(icon.Pid);
                PostMessageW(icon.TrayHwnd, icon.CallbackMessage, (IntPtr)icon.Id, (IntPtr)(WM_RBUTTONUP & 0xFFFF));
                ok = await WaitPopupAsync(icon.Pid, before, waitMs, x, y, res);
            }
            else if (how == "callback-contextmenu")
            {
                // ② 回调消息 + WM_CONTEXTMENU（少数程序是挂在这条上的）
                var before = VisibleWindowsOf(icon.Pid);
                PostMessageW(icon.TrayHwnd, icon.CallbackMessage, (IntPtr)icon.Id, (IntPtr)(WM_CONTEXTMENU & 0xFFFF));
                ok = await WaitPopupAsync(icon.Pid, before, waitMs, x, y, res);
            }
            else if (how == "rawbutton")
            {
                // ③ 裸鼠标消息（老式程序只认这个）
                var before = VisibleWindowsOf(icon.Pid);
                PostMessageW(icon.TrayHwnd, WM_RBUTTONDOWN, (IntPtr)MK_RBUTTON, lp);
                await Task.Delay(60);
                PostMessageW(icon.TrayHwnd, WM_RBUTTONUP, IntPtr.Zero, lp);
                ok = await WaitPopupAsync(icon.Pid, before, waitMs, x, y, res);
            }
            else
            {
                // ④ 同步发送（SendMessage 会在对方处理消息时阻塞：真的弹了模态菜单，这里会超时）——
                //    超时本身就说明"菜单真的开了"，用它兜住"Post 的消息被对方忽略"的情况。
                //    必须放后台线程：同步调用留在 UI 线程上最多把界面冻住 700ms。
                var before = VisibleWindowsOf(icon.Pid);
                var sw = System.Diagnostics.Stopwatch.StartNew();
                await Task.Run(() => SendMessageTimeout(icon.TrayHwnd, icon.CallbackMessage, (IntPtr)icon.Id,
                    (IntPtr)(WM_RBUTTONUP & 0xFFFF), SMTO_ABORTIFHUNG | SMTO_BLOCK, 700, out _));
                if (sw.ElapsedMilliseconds >= 550) label = "callback-send:blocked-but-no-window";
                ok = await WaitPopupAsync(icon.Pid, before, waitMs, x, y, res);
            }

            if (ok)
            {
                res.How = how;
                _rightHowCache[key] = how;
                _rightFailAt.Remove(key);
                return res;
            }
            res.Attempts.Add(label);
            if (recentFail) break;
        }

        _rightFailAt[key] = Environment.TickCount64;

        // 全部打不通：把诊断信息带回去（调用方据此决定兜底，并在日志里说明为什么）
        res.Attempts.Add($"hwnd=0x{icon.TrayHwnd.ToInt64():X} id={icon.Id} cb=0x{icon.CallbackMessage:X} pid={icon.Pid}");
        return res;
    }

    /// <summary>诊断：这个托盘图标对"左键"有没有反应（有反应说明消息能送到，只是右键这条路不通）。</summary>
    public static async Task<bool> ProbeLeftClickAsync(TrayIcon icon, int x, int y)
    {
        if (icon.TrayHwnd == IntPtr.Zero || icon.CallbackMessage == 0) return false;
        Native.POINT orig = default;
        var moved = false;
        try
        {
            if (Native.GetCursorPos(out orig) && (Math.Abs(orig.X - x) > 3 || Math.Abs(orig.Y - y) > 3))
            {
                SetCursorPos(x, y);
                moved = true;
            }
        }
        catch { }
        try
        {
            var before = VisibleWindowsOf(icon.Pid);
            PostMessageW(icon.TrayHwnd, icon.CallbackMessage, (IntPtr)icon.Id, (IntPtr)(WM_LBUTTONUP & 0xFFFF));
            var dummy = new RightResult();
            return await WaitPopupAsync(icon.Pid, before, 900, x, y, dummy);
        }
        finally
        {
            if (moved) { try { SetCursorPos(orig.X, orig.Y); } catch { } }
        }
    }

    static async Task<bool> WaitPopupAsync(uint pid, HashSet<IntPtr> before, int timeoutMs, int x, int y, RightResult res)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds <= timeoutMs)
        {
            if (TryFindNewPopup(pid, before, x, y, out var hwnd, out var cls))
            {
                res.Opened = true;
                res.PopupHwnd = hwnd.ToInt64();
                res.PopupClass = cls;
                return true;
            }
            await Task.Delay(30);
        }
        return false;
    }

    /// <summary>这个进程当前的可见窗口集合（调用方用点击前后对比判断"程序有没有反应"）。</summary>
    public static HashSet<IntPtr> VisibleWindowSet(uint pid) => VisibleWindowsOf(pid);

    static HashSet<IntPtr> VisibleWindowsOf(uint pid)
    {
        var set = new HashSet<IntPtr>();
        try
        {
            Native.EnumWindows((h, _) =>
            {
                GetWindowThreadProcessId(h, out var p);
                if (p == pid && Native.IsWindowVisible(h)) set.Add(h);
                return true;
            }, IntPtr.Zero);
        }
        catch { /* 枚举失败当作没有旧窗口 */ }
        return set;
    }

    /// <summary>
    /// 找出这个进程在这次操作之后新出现的**菜单**窗口。
    ///
    /// 为什么还要看位置：OneDrive 这类程序收到 WM_CONTEXTMENU 会弹出它自己的"活动中心"浮层，
    /// 那也是一个新窗口，但它不是菜单。菜单一定贴着光标弹出来，所以只认
    /// 「类名 #32768」或者「左上角离点击点很近（≤160px）」的新窗口。
    /// </summary>
    static bool TryFindNewPopup(uint pid, HashSet<IntPtr> before, int x, int y, out IntPtr found, out string cls)
    {
        var hit = IntPtr.Zero;
        var klass = "";
        try
        {
            Native.EnumWindows((h, _) =>
            {
                GetWindowThreadProcessId(h, out var p);
                if (p != pid || before.Contains(h) || !Native.IsWindowVisible(h)) return true;

                var sb = new StringBuilder(64);
                GetClassName(h, sb, sb.Capacity);
                var c = sb.ToString();
                if (c.StartsWith("tooltips", StringComparison.OrdinalIgnoreCase)) return true;

                if (!Native.GetWindowRect(h, out var r)) return true;
                var w = r.Right - r.Left;
                var hgt = r.Bottom - r.Top;
                if (w < 24 || hgt < 14) return true;

                var isMenu = c == "#32768";                       // 经典 Win32 菜单
                var style = Native.GetWindowLongPtr(h, Native.GWL_STYLE).ToInt64();
                var hasCaption = (style & 0x00C00000L) != 0;       // 有标题栏的基本是正常窗口，不是菜单
                // 菜单一般贴着光标弹出；但不少程序会把菜单弹到自己在系统右下角的真实
                // 托盘图标旁（离我们顶栏的点击点很远），那种菜单一出现便会成为前台窗口，
                // 把“是前台窗口”也算成功信号，否则会误判没弹出、反复重发消息把菜单开关打架。
                var containsCursor = r.Left - 8 <= x && x <= r.Right + 8 && r.Top - 8 <= y && y <= r.Bottom + 8;
                var nearCursor = Math.Abs(r.Left - x) <= 200 && Math.Abs(r.Top - y) <= 200;
                var isForeground = Native.GetForegroundWindow() == h;
                if (!isMenu && (hasCaption || !(containsCursor || nearCursor || isForeground))) return true;
                hit = h;
                klass = c;
                return false;
            }, IntPtr.Zero);
        }
        catch { /* 枚举异常当作没找到 */ }
        found = hit;
        cls = klass;
        return hit != IntPtr.Zero;
    }

    // ---------------- 点击转发 ----------------

    /// <summary>
    /// 把点击转给托盘程序自己。leftClick=false 时先让光标停在图标位置，
    /// 程序弹菜单时会以光标为锚点（系统真实行为也是这样）。
    /// </summary>
    public static bool Invoke(TrayIcon icon, bool rightClick, int screenX, int screenY)
    {
        if (icon.TrayHwnd == IntPtr.Zero) return false;
        var lp = MakeLParam(screenX, screenY);
        try
        {
            if (rightClick)
            {
                SetCursorPos(screenX, screenY);
                PostMessageW(icon.TrayHwnd, WM_RBUTTONDOWN, (IntPtr)MK_RBUTTON, lp);
                PostMessageW(icon.TrayHwnd, WM_RBUTTONUP, IntPtr.Zero, lp);
            }
            else
            {
                // 系统和程序约定的点法：发它注册的回调消息，LOWORD(lParam)=WM_LBUTTONUP（和右键 ① 同一协议）。
                // 以前只发裸 WM_LBUTTONDOWN/UP、坐标还是 (0,0)：OneDrive / 便签日历 / 腾讯视频这类
                // 只认回调消息的程序会当没点，表现就是"顶栏图标点了没反应"。
                if (icon.CallbackMessage != 0)
                    PostMessageW(icon.TrayHwnd, icon.CallbackMessage, (IntPtr)icon.Id, (IntPtr)(WM_LBUTTONUP & 0xFFFF));
                PostMessageW(icon.TrayHwnd, WM_LBUTTONDOWN, (IntPtr)MK_LBUTTON, lp);
                PostMessageW(icon.TrayHwnd, WM_LBUTTONUP, IntPtr.Zero, lp);
            }
            return true;
        }
        catch { return false; }
    }

    static IntPtr MakeLParam(int x, int y) => (IntPtr)((y << 16) | (x & 0xFFFF));

    // ---------------- 闪烁监听 ----------------

    static IntPtr _hookWnd;
    static WndProcDelegate? _wndProc;
    static bool _started;
    static uint _shellHookMsg;
    static string _className = "MacDockFlashWatch";

    public static void StartFlashWatch()
    {
        if (_started) return;
        _started = true;
        try
        {
            var hInst = GetModuleHandleW(null);
            _wndProc = FlashWndProc;
            var wc = new WNDCLASSEX
            {
                cbSize = Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = _wndProc,
                hInstance = hInst,
                lpszClassName = _className,
            };
            var atom = RegisterClassExW(ref wc);
            if (atom == 0 && Marshal.GetLastWin32Error() != ERROR_CLASS_ALREADY_EXISTS)
                RunLog.AppendFly($"tray: register class failed err={Marshal.GetLastWin32Error()}");

            _shellHookMsg = RegisterWindowMessageW("SHELLHOOK");
            // 必须是普通顶层窗口：message-only 窗口收不到 shell hook
            _hookWnd = CreateWindowExW(WS_EX_TOOLWINDOW, _className, "MacDockFlashWatch",
                0 /* 无 WS_VISIBLE */, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, hInst, IntPtr.Zero);
            if (_hookWnd == IntPtr.Zero)
            {
                RunLog.AppendFly($"tray: hook window failed err={Marshal.GetLastWin32Error()}");
                return;
            }
            var ok = RegisterShellHookWindow(_hookWnd);
            RunLog.AppendFly($"tray: flash watch ok={ok} hwnd=0x{_hookWnd.ToInt64():X} msg=0x{_shellHookMsg:X}");
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("tray: flash watch failed " + ex.Message);
        }
    }

    static IntPtr FlashWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (_shellHookMsg != 0 && msg == _shellHookMsg)
        {
            // wParam 是 shell 事件码，lParam 是窗口句柄
            if ((int)wParam == HSHELL_FLASH && lParam != IntPtr.Zero)
            {
                var h = lParam;
                try { Flashed?.Invoke(h); } catch { /* 订阅方异常不影响监听 */ }
            }
            return IntPtr.Zero;
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    // ---------------- P/Invoke ----------------

    delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    delegate bool EnumChildProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    static extern bool EnumChildWindows(IntPtr parent, EnumChildProc cb, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASSEX
    {
        public int cbSize;
        public uint style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern ushort RegisterClassExW(ref WNDCLASSEX wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr CreateWindowExW(int exStyle, string cls, string name, int style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);

    [DllImport("user32.dll")]
    static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr w, IntPtr l);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern uint RegisterWindowMessageW(string name);

    [DllImport("user32.dll")]
    static extern bool RegisterShellHookWindow(IntPtr hWnd);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr GetModuleHandleW(string? name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr FindWindowW(string? cls, string? name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(IntPtr h, StringBuilder sb, int n);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetWindowText(IntPtr h, StringBuilder sb, int n);

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

    [DllImport("user32.dll")]
    static extern IntPtr GetWindow(IntPtr h, uint cmd);

    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SendMessageTimeout(IntPtr h, uint msg, IntPtr w, IntPtr l, uint flags, uint timeout, out IntPtr result);

    [DllImport("user32.dll")]
    static extern bool PostMessageW(IntPtr h, uint msg, IntPtr w, IntPtr l);

    [DllImport("user32.dll")]
    static extern bool SetCursorPos(int x, int y);

    [DllImport("kernel32.dll")]
    static extern IntPtr OpenProcess(int access, bool inherit, uint pid);

    [DllImport("kernel32.dll")]
    static extern IntPtr VirtualAllocEx(IntPtr proc, IntPtr addr, IntPtr size, int type, int protect);

    [DllImport("kernel32.dll")]
    static extern bool VirtualFreeEx(IntPtr proc, IntPtr addr, IntPtr size, int type);

    [DllImport("kernel32.dll")]
    static extern bool ReadProcessMemory(IntPtr proc, IntPtr addr, byte[] buf, int size, out int read);

    [DllImport("kernel32.dll")]
    static extern bool CloseHandle(IntPtr h);

    const uint TB_BUTTONCOUNT = 0x0418;
    const uint TB_GETBUTTON = 0x0417;
    const uint SMTO_ABORTIFHUNG = 0x0002;
    const uint SMTO_BLOCK = 0x0001;
    const int PROCESS_VM_OPERATION = 0x0008;
    const int PROCESS_VM_READ = 0x0010;
    const int PROCESS_VM_WRITE = 0x0020;
    const int MEM_COMMIT = 0x1000;
    const int MEM_RESERVE = 0x2000;
    const int MEM_RELEASE = 0x8000;
    const int PAGE_READWRITE = 0x04;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const uint GW_OWNER = 4;
    const uint WM_LBUTTONDOWN = 0x0201;
    const uint WM_LBUTTONUP = 0x0202;
    const uint WM_RBUTTONDOWN = 0x0204;
    const uint WM_RBUTTONUP = 0x0205;
    const uint WM_CONTEXTMENU = 0x007B;
    const long WS_POPUP = 0x80000000;
    const int MK_LBUTTON = 0x0001;
    const int MK_RBUTTON = 0x0002;
    const int HSHELL_FLASH = 0x8006;
    const int ERROR_CLASS_ALREADY_EXISTS = 1410;
}
