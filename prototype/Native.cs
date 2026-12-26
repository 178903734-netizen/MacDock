using System.Runtime.InteropServices;
using System.Text;

namespace MacDockPrototype;

internal static class Native
{
    public const int GWL_EXSTYLE = -20;
    public const int GWL_STYLE = -16;
    public const int WS_EX_TOOLWINDOW = 0x00000080;
    public const int WS_EX_TRANSPARENT = 0x00000020;
    public const int WS_EX_LAYERED = 0x00080000;
    /// <summary>
    /// 即使有 owner 也要出现在任务栏/Alt+Tab。它盖过 owner 的"从属"语义，
    /// 所以判"这扇窗算不算应用界面"时必须排在 owner 之前 —— 顺序错了会把真应用当成弹窗丢掉。
    /// </summary>
    public const int WS_EX_APPWINDOW = 0x00040000;
    /// <summary>
    /// 置顶窗（听写 HUD、录屏浮条这类）。台前调度绝不能把它挪到屏幕外：
    /// 它本来就是"贴着屏幕给用户看"的，挪走等于让它凭空消失。
    /// </summary>
    public const int WS_EX_TOPMOST = 0x00000008;
    /// <summary>点它不会抢焦点：窗口预览卡片靠它做到"点卡片 = 直接激活目标窗口"。</summary>
    public const int WS_EX_NOACTIVATE = 0x08000000;

    public const int SW_HIDE = 0;
    public const int SW_SHOWMINIMIZED = 2;
    public const int SW_SHOW = 5;
    public const int SW_MINIMIZE = 6;
    public const int SW_SHOWNA = 8;
    public const int SW_RESTORE = 9;
    public const int SW_SHOWMAXIMIZED = 3;
    public const int SW_SHOWNORMAL = 1;

    // 系统菜单命令：还原/最小化。任务栏点按钮走的就是这条路，跨进程（含跨权限）可用
    public const uint WM_SYSCOMMAND = 0x0112;
    public const int SC_RESTORE = 0xF120;
    public const int SC_MINIMIZE = 0xF020;

    // WINDOWPLACEMENT.flags：最小化前是最大化，SW_RESTORE 会回到最大化而不是普通矩形
    public const int WPF_RESTORETOMAXIMIZED = 0x0002;

    public const int DWMWA_CLOAKED = 14;
    public const int DWMWA_TRANSITIONS_FORCEDISABLED = 3;
    public const int DWMWA_CLOAK = 13;   // 可写：置 1 让 DWM "隐身"窗口（保持激活和 Z 序）
    public const int DWMWA_CAPTION_BUTTON_BOUNDS = 5;   // 只读：标题栏按钮区（窗口相对坐标）
    public const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;   // 只读：窗口真实可见矩形（不含 DWM 不可见边框）

    /// <summary>阻塞到 DWM 完成下一帧合成。替身层画完一帧后调它，确认画面已经真的上屏。</summary>
    [DllImport("dwmapi.dll")]
    public static extern int DwmFlush();

    // 剪贴板变化通知：注册后，本窗口会收到 WM_CLIPBOARDUPDATE（0x031D）。
    // 不用轮询：复制瞬间才读，平时零开销；序列号用来跳过我们自己写剪贴板时的重复触发。
    public const int WM_CLIPBOARDUPDATE = 0x031D;

    [DllImport("user32.dll")]
    public static extern bool AddClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern bool RemoveClipboardFormatListener(IntPtr hwnd);

    [DllImport("user32.dll")]
    public static extern uint GetClipboardSequenceNumber();

    // 系统度量：还原位置 rcNormalPosition 含不可见边框，换算可见矩形要扣掉它
    public const int SM_CXSIZEFRAME = 32, SM_CYSIZEFRAME = 33, SM_CXPADDEDBORDER = 92;

    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")]
    public static extern int DwmGetWindowAttributeRect(IntPtr hWnd, int attr, out RECT rect, int size);

    public const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016;
    public const uint EVENT_SYSTEM_MINIMIZEEND = 0x0017;
    public const uint EVENT_SYSTEM_FOREGROUND = 0x0003;  // 前台窗口变了（切应用 / 切虚拟桌面都会来一发）
    public const uint EVENT_SYSTEM_ALERT = 0x0002;      // 应用请求用户注意（闪窗/来消息常用它）
    public const uint EVENT_OBJECT_CREATE = 0x8000;     // 顶层窗口创建
    public const uint EVENT_OBJECT_DESTROY = 0x8001;    // …销毁
    public const uint EVENT_OBJECT_SHOW = 0x8002;       // …显示（应用启动/从托盘出来）
    public const uint EVENT_OBJECT_HIDE = 0x8003;       // …隐藏（关窗/缩到托盘）
    public const uint EVENT_OBJECT_CLOAKED = 0x8017;    // DWM 遮蔽窗口（切虚拟桌面/挂起）——切桌面的即时信号
    public const uint EVENT_OBJECT_UNCLOAKED = 0x8018;  // 解除遮蔽
    public const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    public const uint WINEVENT_SKIPOWNPROCESS = 0x0002;  // 自己窗口的事件不用来回回调（省一次跨进程调用）

    // ---- 最大化按钮点击拦截 ----
    public const int WM_NCHITTEST = 0x0084;
    public const int WM_CLOSE = 0x0010;   // 和点窗口自己的 ✕ 一样：走正常关闭流程（有未保存内容会弹确认）
    public const int WM_MOUSEMOVE = 0x0200;
    public const int WM_LBUTTONDOWN = 0x0201;
    public const int WM_LBUTTONUP = 0x0202;
    public const int WM_RBUTTONDOWN = 0x0204;
    public const int HTMAXBUTTON = 9;
    public const int HTMINBUTTON = 8;
    public const int HTCLIENT = 1;      // 自绘标题栏的窗口，右上角按钮区返回这个
    public const int HTCAPTION = 2;
    public const int HTCLOSE = 20;      // 标准标题栏的关闭按钮：用来区分"有标准按钮"和"自绘标题栏"
    public const int WH_MOUSE_LL = 14;
    public const uint LLMHF_INJECTED = 0x0001;
    public const uint SMTO_ABORTIFHUNG = 0x0002;

    public delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    public struct MSLLHOOKSTRUCT
    {
        public POINT pt;
        public uint mouseData, flags, time;
        public IntPtr dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr SetWindowsHookExW(int idHook, LowLevelMouseProc proc, IntPtr module, uint threadId);

    [DllImport("user32.dll")]
    public static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll")]
    public static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern IntPtr WindowFromPoint(POINT pt);

    [DllImport("user32.dll")]
    public static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    public const uint GA_ROOT = 2;

    [DllImport("user32.dll")]
    public static extern IntPtr SendMessageTimeoutW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeout, out IntPtr result);

    public static IntPtr MakeLParam(int x, int y) =>
        new IntPtr(unchecked((int)(((uint)y << 16) | ((uint)x & 0xFFFF))));

    // ---- 合成鼠标点击（仅 --test-maximize 自检用）----
    [StructLayout(LayoutKind.Sequential)]
    public struct MOUSEINPUT
    {
        public int dx, dy;
        public uint mouseData, dwFlags, time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Explicit)]
    public struct INPUTUNION
    {
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public KEYBDINPUT ki;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct INPUT
    {
        public uint type;
        public INPUTUNION u;
    }

    public const uint INPUT_MOUSE = 0;
    public const uint INPUT_KEYBOARD = 1;
    public const uint MOUSEEVENTF_MOVE = 0x0001;
    public const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    public const uint MOUSEEVENTF_LEFTUP = 0x0004;
    public const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
    public const uint KEYEVENTF_KEYUP = 0x0002;
    public const ushort VK_LWIN = 0x5B, VK_LCONTROL = 0xA2, VK_LEFT = 0x25, VK_RIGHT = 0x27, VK_TAB = 0x09;

    static INPUT KeyInput(ushort vk, bool up) => new()
    {
        type = INPUT_KEYBOARD,
        u = new INPUTUNION
        {
            ki = new KEYBDINPUT
            {
                wVk = vk,
                dwFlags = up ? KEYEVENTF_KEYUP : 0,
            },
        },
    };

    /// <summary>按一次 Win+Tab：打开系统自带的任务视图（就是能看所有虚拟桌面布局的那个界面）。</summary>
    public static uint SendSystemTaskView()
    {
        var inputs = new[] { KeyInput(VK_LWIN, false), KeyInput(VK_TAB, false), KeyInput(VK_TAB, true), KeyInput(VK_LWIN, true) };
        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    internal static bool SendMediaKey(int direction)
    {
        ushort key = direction switch { -1 => 0xB1, 1 => 0xB0, _ => 0xB3 };
        var inputs = new[] { KeyInput(key, false), KeyInput(key, true) };
        return SendInput(2, inputs, Marshal.SizeOf<INPUT>()) == 2;
    }

    /// <summary>
    /// 把窗口标成"工具窗"：系统任务视图（Win+Tab）、Alt+Tab、任务栏都不会再把 MacDock 自己的面板
    /// （Dock 条、顶栏、启动台、窗口预览、气泡、通知横幅）当成一个应用窗口列进去。
    /// 用户 12-02 反馈：多桌面展开时里面躺着一条「MacDock Prototype」，就是这个原因。
    /// </summary>
    public static void MakeToolWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return;
        try
        {
            var ex = GetWindowLongPtr(hwnd, GWL_EXSTYLE).ToInt64();
            if ((ex & WS_EX_TOOLWINDOW) != 0) return;
            SetWindowLongPtr(hwnd, GWL_EXSTYLE, new IntPtr(ex | WS_EX_TOOLWINDOW));
        }
        catch
        {
            // 改不了样式不影响 Dock 本身
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    public static extern uint SendInput(uint nInputs, INPUT[] inputs, int cbSize);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int index);
    public const int SM_CXSCREEN = 0, SM_CYSCREEN = 1;
    // 多屏包围盒（判断矩形是否在屏幕内必须用它，写死主屏尺寸会把副屏上的窗口判成非法）
    public const int SM_XVIRTUALSCREEN = 76, SM_YVIRTUALSCREEN = 77;
    public const int SM_CXVIRTUALSCREEN = 78, SM_CYVIRTUALSCREEN = 79;

    /// <summary>把鼠标移到物理坐标 (x,y) 并点击一次（合成事件带 LLMHF_INJECTED）。返回 SendInput 注入的事件数。</summary>
    public static uint SendMouseClick(int x, int y)
    {
        var w = Math.Max(1, GetSystemMetrics(SM_CXSCREEN));
        var h = Math.Max(1, GetSystemMetrics(SM_CYSCREEN));
        var nx = (int)(x * 65535.0 / (w - 1));
        var ny = (int)(y * 65535.0 / (h - 1));
        var inputs = new[]
        {
            new INPUT { type = INPUT_MOUSE, u = new INPUTUNION { mi = new MOUSEINPUT { dx = nx, dy = ny, dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE } } },
            new INPUT { type = INPUT_MOUSE, u = new INPUTUNION { mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_LEFTDOWN } } },
            new INPUT { type = INPUT_MOUSE, u = new INPUTUNION { mi = new MOUSEINPUT { dwFlags = MOUSEEVENTF_LEFTUP } } },
        };
        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    /// <summary>只把鼠标移到物理坐标 (x,y)（不点击）。自检里用它走真实的"悬停"路径。</summary>
    public static uint SendMouseMove(int x, int y)
    {
        var w = Math.Max(1, GetSystemMetrics(SM_CXSCREEN));
        var h = Math.Max(1, GetSystemMetrics(SM_CYSCREEN));
        var nx = (int)(x * 65535.0 / (w - 1));
        var ny = (int)(y * 65535.0 / (h - 1));
        var inputs = new[]
        {
            new INPUT { type = INPUT_MOUSE, u = new INPUTUNION { mi = new MOUSEINPUT { dx = nx, dy = ny, dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE } } },
        };
        return SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    public const uint PW_RENDERFULLCONTENT = 0x00000002;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct WINDOWPLACEMENT
    {
        public int length;
        public int flags;
        public int showCmd;
        public POINT ptMinPosition;
        public POINT ptMaxPosition;
        public RECT rcNormalPosition;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X, Y;
    }

    public delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    public delegate void WinEventProc(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time);

    [DllImport("user32.dll")]
    public static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool IsZoomed(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern int GetClassName(IntPtr hWnd, StringBuilder sb, int max);

    [DllImport("user32.dll")]
    public static extern bool IsWindow(IntPtr hWnd);

    // 防截屏保护：窗口自己用 SetWindowDisplayAffinity 声明"别抓我"。
    // WDA_NONE=0 正常；WDA_MONITOR=1 / WDA_EXCLUDEFROMCAPTURE=0x11 这两种，拷屏和 DWM 缩略图都只会拿到黑底。
    public const uint WDA_NONE = 0x0;
    public const uint WDA_MONITOR = 0x1;
    public const uint WDA_EXCLUDEFROMCAPTURE = 0x11;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool GetWindowDisplayAffinity(IntPtr hWnd, out uint affinity);

    // ---------------- 输入桌面 / UAC 提权 ----------------
    //
    // OpenInputDesktop 拿不到句柄 = 当前输入桌面不是用户桌面（UAC 安全桌面正在显示、或者锁屏）。
    // 12-11 实测：UAC 提示显示期间返回 0（GetLastError=5 拒绝访问）；普通桌面返回有效句柄。
    // 这条比"猜前台窗口是谁"可靠 —— 安全桌面是另一个桌面，普通进程只能靠它判断。
    public const uint DESKTOP_READOBJECTS = 0x0001;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr OpenInputDesktop(uint dwFlags, bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool CloseDesktop(IntPtr hDesktop);

    /// <summary>当前输入桌面是不是普通用户桌面。false = 安全桌面（UAC 提示 / 锁屏）正在占用。</summary>
    public static bool IsUserInputDesktop()
    {
        var h = OpenInputDesktop(0, false, DESKTOP_READOBJECTS);
        if (h == IntPtr.Zero) return false;
        CloseDesktop(h);
        return true;
    }

    private static long _consentCheckedAt;
    private static int[] _consentPids = Array.Empty<int>();

    /// <summary>
    /// 当前在跑的 consent.exe（UAC 提权请求）进程 id 列表，1 秒缓存。
    /// <para>
    /// 返回 id 而不是 bool：调用方必须能区分"新的提权请求"和"挂了几小时不退的僵尸"。
    /// 实测 consent.exe 会一直留着不退出（12:59、14:38 各留一个，几小时后还在），
    /// 只判断"存在"会让让位逻辑在到期后重新计时，永久挡住调用方。
    /// </para>
    /// </summary>
    public static int[] ConsentProcessIds()
    {
        var now = Environment.TickCount64;
        if (now - _consentCheckedAt < 1000) return _consentPids;
        _consentCheckedAt = now;
        try
        {
            // 注意不能写 using var list = Process.GetProcessesByName(...)：返回 Process[]，不是 IDisposable
            var list = System.Diagnostics.Process.GetProcessesByName("consent");
            var ids = new int[list.Length];
            for (var i = 0; i < list.Length; i++)
            {
                ids[i] = list[i].Id;
                list[i].Dispose();
            }
            _consentPids = ids;
        }
        catch { _consentPids = Array.Empty<int>(); }
        return _consentPids;
    }

    /// <summary>z 序相邻窗口（cmd: 2 = GW_HWNDNEXT，即本窗口正下方那一个）。</summary>
    [DllImport("user32.dll")]
    public static extern IntPtr GetWindow(IntPtr hWnd, uint cmd);

    /// <summary>GetWindow 的 cmd：拥有者窗口（菜单/下拉这类 popup 靠它挂到宿主窗口上）。</summary>
    public const uint GW_OWNER = 4;

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll")]
    public static extern IntPtr GetWindowLongPtr(IntPtr hWnd, int index);

    [DllImport("user32.dll")]
    public static extern IntPtr SetWindowLongPtr(IntPtr hWnd, int index, IntPtr value);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern IntPtr CreateWindowExW(int exStyle, string className, string windowName,
        int style, int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern bool SetWindowPos(IntPtr hWnd, IntPtr insertAfter,
        int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    public static extern bool ShowWindow(IntPtr hWnd, int cmd);

    /// <summary>
    /// 还原窗口（等同"从任务栏点一下"）。返回 true 表示窗口确实不再是最小化状态。
    ///
    /// 为什么不能只用 ShowWindow：目标窗口属于更高完整性级别的进程时（提权程序：任务管理器、
    /// 管理员 PowerShell、罗技 Options+ 的提权实例），ShowWindow 会被 UIPI **静默丢弃** ——
    /// 不抛错、窗口也纹丝不动；而同一台机器上对同级窗口一次就成。这种"还原没生效"以前没人发现，
    /// 于是替身动画照常淡出，用户看到的就是"窗口弹出来一下、闪一下没了"。
    /// 实测（本机，Medium 进程还原 High 完整性窗口）：ShowWindow 1.5 秒后窗口仍最小化，
    /// 换成 WM_SYSCOMMAND/SC_RESTORE 立即还原 —— 所以这里按 ShowWindow → SendMessage → PostMessage
    /// 三级兜底：消息通道就是任务栏用的那条，不受 UIPI 限制。
    /// </summary>
    public static bool RestoreWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        if (!IsIconic(hwnd)) return true;

        ShowWindow(hwnd, SW_RESTORE);
        if (!IsIconic(hwnd)) return true;

        // 用 SendMessageTimeout（带 SMTO_ABORTIFHUNG）：目标线程卡住也不会把 Dock 的 UI 线程拖住。
        // 超时给 150ms —— 这条调用会出现在动画结束回调（UI 线程）和 paint-wait 循环里，
        // 给 500ms 的话目标一卡就是肉眼可见的顿挫。
        SendMessageTimeoutW(hwnd, WM_SYSCOMMAND, new IntPtr(SC_RESTORE), IntPtr.Zero,
            SMTO_ABORTIFHUNG, 150, out _);
        if (!IsIconic(hwnd)) return true;

        // 最后一级是异步的：发完要短等待再判，否则必然记成 failed，排查时误导。
        PostMessageW(hwnd, WM_SYSCOMMAND, new IntPtr(SC_RESTORE), IntPtr.Zero);
        return WaitIconic(hwnd, false, 60);
    }

    /// <summary>
    /// 最小化窗口 —— 和 <see cref="RestoreWindow"/> 对称。提权窗口上 ShowWindow(SW_MINIMIZE) 同样会被
    /// UIPI 静默丢弃：点击已经被拦下来了，吸入动画也播完了，窗口却还原地不动。
    /// 所以这里也补 WM_SYSCOMMAND/SC_MINIMIZE 这条系统消息通道。
    /// </summary>
    public static bool MinimizeWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        if (IsIconic(hwnd)) return true;

        ShowWindow(hwnd, SW_MINIMIZE);
        if (IsIconic(hwnd)) return true;

        SendMessageTimeoutW(hwnd, WM_SYSCOMMAND, new IntPtr(SC_MINIMIZE), IntPtr.Zero,
            SMTO_ABORTIFHUNG, 150, out _);
        if (IsIconic(hwnd)) return true;

        PostMessageW(hwnd, WM_SYSCOMMAND, new IntPtr(SC_MINIMIZE), IntPtr.Zero);
        return WaitIconic(hwnd, true, 60);
    }

    /// <summary>短轮询等窗口进入/离开最小化状态（PostMessage 是异步的，发完立刻判会误报失败）。</summary>
    private static bool WaitIconic(IntPtr hwnd, bool wantIconic, int timeoutMs)
    {
        if (IsIconic(hwnd) == wantIconic) return true;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            System.Threading.Thread.Sleep(10);
            if (IsIconic(hwnd) == wantIconic) return true;
        }
        return IsIconic(hwnd) == wantIconic;
    }

    [DllImport("user32.dll")]
    public static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern bool AttachThreadInput(uint attachTo, uint attachFrom, bool attach);

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindowW(string? className, string? windowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr FindWindowExW(IntPtr parent, IntPtr after, string? className, string? windowName);

    [DllImport("user32.dll")]
    public static extern bool GetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT placement);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SetWindowPlacement(IntPtr hWnd, ref WINDOWPLACEMENT placement);

    [DllImport("dwmapi.dll")]
    public static extern int DwmGetWindowAttribute(IntPtr hWnd, int attr, out int value, int size);

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hWnd, int attr, ref int value, int size);

    // ---- DWM 缩略图：让系统把窗口"最后一帧"贴到我们自己的宿主窗口上（最小化窗口也有画面）----
    public const int DWM_TNP_RECTDESTINATION = 0x1;
    public const int DWM_TNP_RECTSOURCE = 0x2;
    public const int DWM_TNP_OPACITY = 0x4;
    public const int DWM_TNP_VISIBLE = 0x8;

    public const uint SWP_SHOWWINDOW = 0x0040;
    public const uint SWP_NOZORDER = 0x0004;
    public const uint SWP_NOACTIVATE = 0x0010;
    public const int WS_POPUP = unchecked((int)0x80000000);
    public const int SS_BLACKRECT = 0x00000004;

    [StructLayout(LayoutKind.Sequential)]
    public struct SIZE
    {
        public int cx, cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct DWM_THUMBNAIL_PROPERTIES
    {
        public int dwFlags;
        public RECT rcDestination;
        public RECT rcSource;
        public byte opacity;
        [MarshalAs(UnmanagedType.Bool)] public bool fVisible;
        [MarshalAs(UnmanagedType.Bool)] public bool fSourceClientAreaOnly;
    }

    [DllImport("dwmapi.dll")]
    public static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr src, out IntPtr thumb);

    [DllImport("dwmapi.dll")]
    public static extern int DwmUnregisterThumbnail(IntPtr thumb);

    [DllImport("dwmapi.dll")]
    public static extern int DwmUpdateThumbnailProperties(IntPtr thumb, ref DWM_THUMBNAIL_PROPERTIES props);

    [DllImport("dwmapi.dll")]
    public static extern int DwmQueryThumbnailSourceSize(IntPtr thumb, out SIZE size);

    [DllImport("user32.dll")]
    public static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr module,
        WinEventProc callback, uint processId, uint threadId, uint flags);

    [DllImport("user32.dll")]
    public static extern bool UnhookWinEvent(IntPtr hook);

    [StructLayout(LayoutKind.Sequential)]
    public struct TRACKMOUSEEVENT
    {
        public int cbSize;
        public uint dwFlags;
        public IntPtr hwndTrack;
        public uint dwHoverTime;
    }

    [DllImport("user32.dll")]
    public static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT tme);

    [DllImport("user32.dll")]
    public static extern uint GetDpiForSystem();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    public static extern bool PrintWindow(IntPtr hWnd, IntPtr hdc, uint flags);

    [DllImport("user32.dll")]
    public static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    public static extern int ReleaseDC(IntPtr hWnd, IntPtr hdc);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    public static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int width, int height);

    [DllImport("gdi32.dll")]
    public static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    public static extern bool DeleteDC(IntPtr hdc);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern bool QueryFullProcessImageNameW(IntPtr hProcess, int flags, StringBuilder exeName, ref int size);

    [DllImport("kernel32.dll")]
    public static extern IntPtr OpenProcess(int access, bool inherit, uint pid);

    [DllImport("kernel32.dll")]
    public static extern bool CloseHandle(IntPtr handle);

    public const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    // ---- 完整性级别（判断"提权窗口"用）----
    private const int TOKEN_QUERY = 0x0008;
    private const int TokenIntegrityLevel = 25;

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    public static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass,
        IntPtr tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("advapi32.dll")]
    public static extern IntPtr GetSidSubAuthorityCount(IntPtr sid);

    [DllImport("advapi32.dll")]
    public static extern IntPtr GetSidSubAuthority(IntPtr sid, int index);

    [DllImport("kernel32.dll")]
    public static extern IntPtr GetCurrentProcess();

    /// <summary>令牌完整性级别 RID（Medium=0x2000，High=0x3000，System=0x4000）；失败返回 -1。pid=0 取自身。</summary>
    private static int IntegrityRidOf(uint pid) => IntegrityRidOf(pid, out _);

    /// <param name="tokenDenied">进程能打开、但令牌被拒（ERROR_ACCESS_DENIED）：同一用户下几乎只有"权限更高"才会这样。</param>
    private static int IntegrityRidOf(uint pid, out bool tokenDenied)
    {
        tokenDenied = false;
        var own = pid == 0;
        var h = own ? GetCurrentProcess() : OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return -1;
        try
        {
            if (!OpenProcessToken(h, TOKEN_QUERY, out var token))
            {
                tokenDenied = !own && Marshal.GetLastWin32Error() == 5;   // ERROR_ACCESS_DENIED
                return -1;
            }
            try
            {
                GetTokenInformation(token, TokenIntegrityLevel, IntPtr.Zero, 0, out var need);
                if (need <= 0) return -1;
                var buf = Marshal.AllocHGlobal(need);
                try
                {
                    if (!GetTokenInformation(token, TokenIntegrityLevel, buf, need, out _)) return -1;
                    var sid = Marshal.ReadIntPtr(buf);                    // TOKEN_MANDATORY_LABEL.Label
                    var count = Marshal.ReadByte(GetSidSubAuthorityCount(sid));
                    if (count <= 0) return -1;
                    return Marshal.ReadInt32(GetSidSubAuthority(sid, count - 1));
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            finally { CloseHandle(token); }
        }
        finally
        {
            if (!own) CloseHandle(h);
        }
    }

    private static int? _selfRid;

    /// <summary>
    /// 目标窗口是否属于"比自己权限更高"的进程 —— 也就是提权窗口（任务管理器、管理员 PowerShell、
    /// 罗技 Options+ 的提权实例）。
    ///
    /// 这类窗口上实测：ShowWindow 被 UIPI 静默丢弃（窗口纹丝不动），
    /// DwmSetWindowAttribute(TRANSITIONS_FORCEDISABLED) 返回 0x80070006（E_HANDLE）关不掉系统过渡。
    /// 也就是说系统自己的还原动画一定会播，我们没法关 —— 这时候再叠一段截图替身，
    /// 用户看到的就是"替换一下、闪一下"。所以这类窗口应当直接交回系统还原（等同从任务栏点一下）。
    ///
    /// 判断失败时返回 false：行为退回老路子，不会因为读不到权限就把动画全关掉。
    /// </summary>
    public static bool IsWindowHigherIntegrity(IntPtr hwnd)
    {
        try
        {
            if (hwnd == IntPtr.Zero) return false;
            // 自身的完整性级别只缓存"读成功"的结果：以前失败的 -1 也被缓存，之后整个进程生命周期里
            // 这个方法永远返回 false —— 任务管理器这类提权窗口就被当成普通窗口去接管/挪动，
            // 而 UIPI 会静默丢掉这些操作，表现就是"点了任务管理器没反应"。
            if (_selfRid is not { } selfRid || selfRid < 0)
            {
                var r = IntegrityRidOf(0);
                if (r < 0) return false;
                _selfRid = selfRid = r;
            }
            GetWindowThreadProcessId(hwnd, out var pid);
            if (pid == 0) return false;
            var rid = IntegrityRidOf(pid, out var denied);
            if (rid >= 0) return rid > selfRid;
            // 读不到对方令牌：进程打得开、令牌被拒 = 权限比自己高（以前这里当"同级"，提权窗口就漏过去了）
            return denied;
        }
        catch
        {
            return false;
        }
    }

    public static string? GetProcessPath(uint pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            var size = sb.Capacity;
            if (QueryFullProcessImageNameW(h, 0, sb, ref size)) return sb.ToString(0, size);
            return null;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    // ---- 进程命令行 / 工作目录（认 python 脚本应用用，见 ScriptHost）----
    private const int PROCESS_QUERY_INFORMATION = 0x0400;
    private const int PROCESS_VM_READ = 0x0010;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr baseAddress, [Out] byte[] buffer, int size, out IntPtr read);

    [DllImport("kernel32.dll")]
    private static extern bool IsWow64Process(IntPtr hProcess, [MarshalAs(UnmanagedType.Bool)] out bool wow64);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(IntPtr hProcess, int infoClass, IntPtr buffer, int length, out int returnLength);

    /// <summary>
    /// 进程的完整命令行（含开头的 exe）。读不到（进程已退出 / 没权限）返回 null。
    /// 只要 QUERY_LIMITED_INFORMATION —— 和 <see cref="GetProcessPath"/> 同一个权限，提权进程也读得到
    /// （12-12 实测：和 WMI 的 CommandLine 一致，单次约 0.02ms）。
    /// </summary>
    public static string? GetProcessCommandLine(uint pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            // ProcessCommandLineInformation = 60：返回一个 UNICODE_STRING，字符串本体就在同一块缓冲里
            const int ProcessCommandLineInformation = 60;
            NtQueryInformationProcess(h, ProcessCommandLineInformation, IntPtr.Zero, 0, out var len);
            if (len <= 0) return null;
            var buf = Marshal.AllocHGlobal(len);
            try
            {
                if (NtQueryInformationProcess(h, ProcessCommandLineInformation, buf, len, out _) != 0) return null;
                // UNICODE_STRING { USHORT Length; USHORT MaximumLength; (补齐) PVOID Buffer; } —— 本程序是 win-x64，Buffer 在偏移 8
                var length = Marshal.ReadInt16(buf);
                var chars = Marshal.ReadIntPtr(buf, IntPtr.Size);
                if (length <= 0 || chars == IntPtr.Zero) return null;
                return Marshal.PtrToStringUni(chars, length / 2);
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        finally
        {
            CloseHandle(h);
        }
    }

    /// <summary>
    /// 进程的当前工作目录（不带末尾的反斜杠）。读不到返回 null —— 提权进程、32 位进程（本程序是 win-x64，
    /// 这里只认 64 位 PEB 布局）、进程已退出都会走到这里，调用方退回"脚本所在目录"即可。
    /// </summary>
    public static string? GetProcessWorkingDirectory(uint pid)
    {
        var h = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            if (!IsWow64Process(h, out var wow64) || wow64) return null;
            // ProcessBasicInformation = 0：缓冲不够时它**不回报**需要的长度（12-12 实测拿到 0），
            // 所以不问大小，直接按 x64 的 48 字节给。
            const int ProcessBasicInformation = 0;
            const int BasicInfoSize = 48;
            var info = Marshal.AllocHGlobal(BasicInfoSize);
            IntPtr peb;
            try
            {
                if (NtQueryInformationProcess(h, ProcessBasicInformation, info, BasicInfoSize, out _) != 0) return null;
                peb = Marshal.ReadIntPtr(info, IntPtr.Size);       // PROCESS_BASIC_INFORMATION.PebBaseAddress
            }
            finally
            {
                Marshal.FreeHGlobal(info);
            }

            // PEB.ProcessParameters → RTL_USER_PROCESS_PARAMETERS.CurrentDirectory.DosPath（x64 偏移；12-12 探针实测）
            if (!ReadPointer(h, peb + 0x20, out var parameters)) return null;
            var head = new byte[16];                               // UNICODE_STRING
            if (!ReadProcessMemory(h, parameters + 0x38, head, head.Length, out var read) ||
                read.ToInt64() < head.Length) return null;
            var length = BitConverter.ToUInt16(head, 0);
            var chars = new IntPtr(BitConverter.ToInt64(head, 8));
            if (length <= 0 || length > 32766 || chars == IntPtr.Zero) return null;
            var text = new byte[length];
            if (!ReadProcessMemory(h, chars, text, length, out read) || read.ToInt64() < length) return null;
            return System.IO.Path.TrimEndingDirectorySeparator(Encoding.Unicode.GetString(text));
        }
        catch
        {
            return null;        // 进程中途退出（读到一半没了）之类：当读不到
        }
        finally
        {
            CloseHandle(h);
        }
    }

    private static bool ReadPointer(IntPtr h, IntPtr address, out IntPtr value)
    {
        var b = new byte[IntPtr.Size];
        value = IntPtr.Zero;
        if (!ReadProcessMemory(h, address, b, b.Length, out var read) || read.ToInt64() < b.Length) return false;
        value = new IntPtr(BitConverter.ToInt64(b, 0));
        return true;
    }

    public delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)] public string? lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)] public string lpszClassName;
        public IntPtr hIconSm;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern ushort RegisterClassExW(ref WNDCLASSEXW wndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr GetModuleHandleW(string? moduleName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("gdi32.dll")]
    public static extern bool BitBlt(IntPtr hdc, int x, int y, int width, int height,
        IntPtr src, int srcX, int srcY, uint rop);

    /// <summary>抓屏时直接缩放：一次 StretchBlt 缩到目标尺寸，比"全屏 BitBlt + 在托管里缩"快一个数量级。</summary>
    [DllImport("gdi32.dll")]
    public static extern bool StretchBlt(IntPtr hdc, int x, int y, int width, int height,
        IntPtr src, int srcX, int srcY, int srcWidth, int srcHeight, uint rop);

    [DllImport("gdi32.dll")]
    public static extern int SetStretchBltMode(IntPtr hdc, int mode);

    /// <summary>下采样模式：直接丢像素（最快）。之后还要做三次 box blur，锯齿看不出来。</summary>
    public const int COLORONCOLOR = 3;

    public const uint SRCCOPY = 0x00CC0020;

    [StructLayout(LayoutKind.Sequential)]
    public struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    // ---- AppBar：让 Dock 占用的底部区域成为"工作区之外"，最大化窗口不再被盖 ----
    //
    // 背景：Dock 用 ShowWindow(SW_HIDE) 藏任务栏，任务栏的 AppBar 注册仍在，
    // 所以工作区仍是 2090（屏 2160）；而 Dock 条顶边在 2044 → 最大化窗口底部被盖 45px。
    // 注册我们自己的底部 AppBar 后，shell 会把工作区收到 2044，最大化窗口正好让出 Dock。
    [StructLayout(LayoutKind.Sequential)]
    public struct APPBARDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public RECT rc;
        public IntPtr lParam;
    }

    public const uint ABM_NEW = 0;
    public const uint ABM_REMOVE = 1;
    public const uint ABM_QUERYPOS = 2;
    public const uint ABM_SETPOS = 3;
    public const uint ABM_GETSTATE = 4;
    public const uint ABM_SETSTATE = 10;
    public const int ABS_AUTOHIDE = 0x1;
    public const uint ABE_LEFT = 0, ABE_TOP = 1, ABE_RIGHT = 2, ABE_BOTTOM = 3;

    [DllImport("shell32.dll")]
    public static extern IntPtr SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);

    public const int WS_CAPTION = 0x00C00000;

    [StructLayout(LayoutKind.Sequential)]
    public struct CURSORINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hCursor;
        public POINT ptScreenPos;
    }

    [DllImport("user32.dll")]
    public static extern bool GetCursorPos(out POINT pt);

    /// <summary>鼠标左键虚拟键码（配合 GetAsyncKeyState 判断"左键现在是不是真的按着"）。</summary>
    public const int VK_LBUTTON = 0x01;

    /// <summary>
    /// 异步读取按键状态：最高位（0x8000）= 当前正被按下。
    /// 拖拽卡死兜底要用：WPF 的 MouseUp 可能永远收不到（鼠标捕获被系统抢走），
    /// 只有这个能反映"用户其实早就松手了"。
    /// </summary>
    [DllImport("user32.dll")]
    public static extern short GetAsyncKeyState(int vKey);

    /// <summary>GUI thread info 的 flags：这个线程正在系统的移动/缩放循环里（拖标题栏、拖边框）。</summary>
    public const uint GUI_INMOVESIZE = 0x0002;

    [StructLayout(LayoutKind.Sequential)]
    public struct GUITHREADINFO
    {
        public int cbSize;
        public uint flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public RECT rcCaret;
    }

    /// <summary>idThread = 0 表示前台线程。用来问"现在是不是正在拖窗口"（flags 带 GUI_INMOVESIZE）。</summary>
    [DllImport("user32.dll")]
    public static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO lpgui);

    public const uint SPI_SETWORKAREA = 0x002F;
    public const uint SPIF_SENDCHANGE = 0x0002;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool SystemParametersInfoW(uint uiAction, uint uiParam, ref RECT pvParam, uint fWinIni);

    [DllImport("user32.dll")]
    public static extern IntPtr MonitorFromWindow(IntPtr hWnd, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    public static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MONITORINFO info);

    public const uint MONITOR_DEFAULTTONEAREST = 2;
    public const uint MONITOR_DEFAULTTOPRIMARY = 1;

    // ---- DPI 感知 ----
    // manifest 里声明了 PerMonitorV2，但发布/提权等场景偶尔不生效（表现为窗口只铺满屏幕的 57%）。
    // 启动时再显式调一次；已经生效时调用会失败，无害。
    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr value);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();

    public static void EnsureDpiAware()
    {
        try
        {
            if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return;   // PER_MONITOR_AWARE_V2
        }
        catch
        {
            // 老系统没有这个 API
        }
        try { SetProcessDPIAware(); } catch { /* 已由 manifest 处理 */ }
    }

}
