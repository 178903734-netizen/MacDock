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
        public uint Pid;
        public string Exe = "";
        public string Name = "";
        /// <summary>该进程的主窗口（用来"点击进入应用"）。可能为 0。</summary>
        public IntPtr MainWindow;
    }

    /// <summary>某个窗口请求用户注意（任务栏闪烁）。参数是那个窗口的句柄。</summary>
    public static event Action<IntPtr>? Flashed;

    // ---------------- 枚举托盘图标 ----------------

    public static List<TrayIcon> Enumerate()
    {
        var result = new List<TrayIcon>();
        var toolbar = FindTrayToolbar();
        if (toolbar == IntPtr.Zero) return result;

        GetWindowThreadProcessId(toolbar, out var explorerPid);
        if (explorerPid == 0) return result;

        var count = (int)SendMessageTimeout(toolbar, TB_BUTTONCOUNT, IntPtr.Zero, IntPtr.Zero,
            SMTO_ABORTIFHUNG, 200, out var cr) != IntPtr.Zero ? (int)cr.ToInt64() : 0;
        if (count <= 0 || count > 512) return result;

        var hProc = OpenProcess(PROCESS_VM_OPERATION | PROCESS_VM_READ | PROCESS_VM_WRITE, false, explorerPid);
        if (hProc == IntPtr.Zero)
        {
            RunLog.AppendFly($"tray: open explorer pid={explorerPid} failed err={Marshal.GetLastWin32Error()}");
            return result;
        }

        var remote = VirtualAllocEx(hProc, IntPtr.Zero, (IntPtr)Math.Max(0x1000, 64 * count),
            MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
        try
        {
            if (remote == IntPtr.Zero) return result;

            var buf = new byte[512];
            var seenPid = new HashSet<uint>();
            for (var i = 0; i < count; i++)
            {
                if (SendMessageTimeout(toolbar, TB_GETBUTTON, (IntPtr)i, remote,
                        SMTO_ABORTIFHUNG, 200, out _) == IntPtr.Zero) continue;
                if (!ReadProcessMemory(hProc, remote, buf, buf.Length, out var got) || got < 24) continue;

                // TBBUTTON (x64): iBitmap(4) idCommand(4) fsState(1) fsStyle(1) [2 pad] dwData(8) iString(8)
                var dwData = BitConverter.ToInt64(buf, 16);
                if (dwData == 0) continue;

                // dwData → explorer 里的 TRAYDATA，首字段是回调窗口
                var tmp = IntPtr.Zero;
                var trayHwndBuf = new byte[8];
                if (!ReadProcessMemory(hProc, (IntPtr)dwData, trayHwndBuf, 8, out var g2) || g2 < 8) continue;
                tmp = (IntPtr)BitConverter.ToInt64(trayHwndBuf, 0);
                if (tmp == IntPtr.Zero) continue;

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

        return result;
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

    static IntPtr FindTrayToolbar()
    {
        // 主屏托盘；Win11 上可能还有 Shell_SecondaryTrayWnd（多显示器），先只看主屏
        var bar = FindWindowW("Shell_TrayWnd", null);
        if (bar == IntPtr.Zero) return IntPtr.Zero;

        var hit = IntPtr.Zero;
        var best = -1;
        EnumChildWindows(bar, (h, _) =>
        {
            var cls = new StringBuilder(64);
            GetClassName(h, cls, cls.Capacity);
            if (cls.ToString() != "ToolbarWindow32") return true;
            var txt = new StringBuilder(128);
            GetWindowText(h, txt, txt.Capacity);
            var t = txt.ToString();
            // 「用户提示通知区域」是可见那排；「系统升级的通知区域」是溢出的隐藏那排
            var score = t.Contains("用户提示") ? 10 : t.Contains("通知区域") ? 5 : 0;
            if (score > best) { best = score; hit = h; }
            return true;
        }, IntPtr.Zero);
        return hit;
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
    const int MK_LBUTTON = 0x0001;
    const int MK_RBUTTON = 0x0002;
    const int HSHELL_FLASH = 0x8006;
    const int ERROR_CLASS_ALREADY_EXISTS = 1410;
}
