// DwmMirrorWindow.cs
//
// 作用：给"点最小化 → 窗口被系统瞬间收走"这一刻提供一块"兜底画面"。
//
// 核心思路（和上一版相反）：
//   上一版：窗口还在时把镜像盖在它"上面"  → 镜像挡住鼠标，点最小化没反应。
//   本版  ：镜像放在目标窗口"正下面"（z-order 紧贴其后）
//           · 窗口还在  → 被窗口完整挡住：肉眼看不见、永远点不到、不影响 hover/按下状态
//           · 窗口被收走 → 镜像由 DWM 自动露出，不依赖任何回调/事件，所以没有"空窗"那一帧
//
// 约束：
//   · 必须在 UI 线程（有消息循环的线程）创建和调用。
//   · 这是独立窗口，不要再和 DCompFlyLayer 共用同一个 HWND（共用会引出 Wait(200)、
//     TOPMOST 切换、swapchain 内容盖住缩略图等一串问题）。
//   · 命名空间请改成工程里实际使用的那个。
//
// 注意：此文件我没有在 Windows 上编译/运行过，请先跑一遍 probe-and-patch.md 里的探针再接入。

using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace MacDockPrototype;

internal sealed class DwmMirrorWindow : IDisposable
{
    // ---------- 对外 ----------

    /// <summary>窗口句柄（需要 VirtualDesktop.RegisterHandle 时用）。</summary>
    public IntPtr Handle => _hwnd;

    /// <summary>当前镜像对应的源窗口。</summary>
    public IntPtr SourceWindow => _src;

    /// <summary>镜像已经就位（窗口显示、缩略图已注册）。</summary>
    public bool IsArmed => _visible && _thumb != IntPtr.Zero;

    /// <summary>显示前的钩子，用来做 VirtualDesktop.EnsureOnCurrentDesktop 之类的事。</summary>
    public Action<IntPtr>? BeforeShow { get; set; }

    /// <param name="layeredClickThrough">
    /// true：再叠加 WS_EX_LAYERED|WS_EX_TRANSPARENT。微软文档明确写了这种组合会让鼠标事件
    ///       穿透到下面的窗口（不受进程/线程限制），作为"双保险"。
    ///       但"DWM 缩略图能否画在 layered 窗口上"我没有实测，所以默认 false，
    ///       先用探针确认再打开。
    /// false：只靠 z-order 在目标下面 + HTTRANSPARENT（同线程才有效）。目标窗口不透明时已经足够。
    /// </param>
    public DwmMirrorWindow(bool layeredClickThrough = false)
    {
        _layered = layeredClickThrough;
        _wndProc = WndProc;   // 持有委托，防止被 GC

        _className = "MacDockMirror_" + Environment.ProcessId + "_" + Interlocked.Increment(ref _classSeq);
        _hInst = GetModuleHandleW(null);

        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = _hInst,
            lpszClassName = _className,
        };
        if (RegisterClassExW(ref wc) == 0)
            throw new InvalidOperationException("DwmMirrorWindow: RegisterClassEx failed, err=" + Marshal.GetLastWin32Error());

        // 注意：不带 WS_EX_TOPMOST —— 它必须待在普通窗口的 z-order 里，才能"贴在目标下面"。
        var ex = WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT;
        if (_layered) ex |= WS_EX_LAYERED;

        _hwnd = CreateWindowExW(ex, _className, "", WS_POPUP, 0, 0, 1, 1,
            IntPtr.Zero, IntPtr.Zero, _hInst, IntPtr.Zero);
        if (_hwnd == IntPtr.Zero)
            throw new InvalidOperationException("DwmMirrorWindow: CreateWindowEx failed, err=" + Marshal.GetLastWin32Error());

        // layered 窗口必须调一次这个才会被画出来
        if (_layered) SetLayeredWindowAttributes(_hwnd, 0, 255, LWA_ALPHA);
    }

    /// <summary>
    /// 在按下最小化候选按钮的那一刻调用：注册缩略图，并把镜像窗口放到 target 的正下方。
    /// 此时 target 仍在最上面，所以点击、hover、按下状态都不受影响。
    /// </summary>
    /// <param name="flush">true 时 DwmFlush 一次确保镜像已被合成（会多等最多一帧；一般人手点击不需要）。</param>
    public bool Arm(IntPtr target, bool flush = false)
    {
        if (_hwnd == IntPtr.Zero || target == IntPtr.Zero || !IsWindow(target)) return false;
        if (!GetWindowRect(target, out var win)) return false;

        var vis = GetVisibleFrame(target, win);
        int w = vis.Right - vis.Left, h = vis.Bottom - vis.Top;
        if (w < 2 || h < 2) return false;

        // 同一个源窗口就复用注册，换了才重新注册
        if (_src != target || _thumb == IntPtr.Zero)
        {
            Unregister();
            if (DwmRegisterThumbnail(_hwnd, target, out var id) != 0 || id == IntPtr.Zero) return false;
            _thumb = id;
            _src = target;
        }

        var props = new DWM_THUMBNAIL_PROPERTIES
        {
            dwFlags = DWM_TNP_RECTDESTINATION | DWM_TNP_OPACITY | DWM_TNP_VISIBLE,
            rcDestination = new RECT(0, 0, w, h),
            opacity = 255,
            fVisible = true,
            fSourceClientAreaOnly = false,
        };

        // Win10/11 的窗口四周有一圈不可见的缩放边框（GetWindowRect 比肉眼看到的大 ~7px）。
        // 只取"肉眼可见的那一块"做 1:1 映射；否则整窗被缩进 w×h，会有轻微缩放和偏移。
        // 源尺寸和 GetWindowRect 对不上（DPI 虚拟化、UWP 宿主等）就退回"整窗缩放"，宁可略糊也不错位。
        if (DwmQueryThumbnailSourceSize(_thumb, out var sz) == 0 &&
            sz.cx == win.Right - win.Left && sz.cy == win.Bottom - win.Top)
        {
            props.dwFlags |= DWM_TNP_RECTSOURCE;
            props.rcSource = new RECT(vis.Left - win.Left, vis.Top - win.Top,
                                      vis.Right - win.Left, vis.Bottom - win.Top);
        }

        if (DwmUpdateThumbnailProperties(_thumb, ref props) != 0)
        {
            Unregister();
            return false;
        }

        _armedWin = win;
        BeforeShow?.Invoke(_hwnd);

        // 关键一行：hWndInsertAfter = target  →  紧贴在 target 正下方，且不是 TOPMOST。
        if (!SetWindowPos(_hwnd, target, vis.Left, vis.Top, w, h, SWP_NOACTIVATE | SWP_SHOWWINDOW))
        {
            Unregister();
            return false;
        }

        _visible = true;
        if (flush) { try { DwmFlush(); } catch { } }
        return true;
    }

    /// <summary>
    /// 鼠标抬起（还没交给目标窗口）时再贴一次：
    /// 点击会激活目标并把它抬到最上面，而镜像还停在"旧位置的下面"。
    /// 重新贴一次，保证镜像仍然紧贴在目标正下方（否则被原来盖住目标的别的窗口挡住一部分）。
    /// </summary>
    public void Reanchor()
    {
        if (!_visible || _src == IntPtr.Zero || !IsWindow(_src)) return;
        SetWindowPos(_hwnd, _src, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>
    /// 把镜像抬到最上层。只在"源窗口已经被系统收走（0x16 之后）"时调用：
    /// 那一刻不需要再被窗口遮住，抬高才能保证它不被别的窗口盖住 —— 露出来的必须一直是最后一帧。
    /// </summary>
    public void BringToTop()
    {
        if (!_visible || _hwnd == IntPtr.Zero) return;
        SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    /// <summary>
    /// 源窗口是否"变了但不是最小化"：已销毁 / 隐藏到托盘 / 位置或大小变了（最大化、还原、被拖走）。
    /// 这些情况下镜像一旦露出来就是"残影"，要立刻撤掉。
    /// 最小化（IsIconic）是我们要接住的情形，返回 false。
    /// </summary>
    public bool SourceChangedNotMinimized()
    {
        if (_src == IntPtr.Zero) return false;
        if (!IsWindow(_src)) return true;

        // 顺序很重要：先读矩形，再判 IsIconic。
        // 系统最小化时先置 WS_MINIMIZE 样式，再挪窗口；这样读到"挪走后的矩形"时 IsIconic 一定已经为 true，
        // 不会把一次真正的最小化误判成"窗口移动"而丢掉动画。
        var okRect = GetWindowRect(_src, out var r);
        if (IsIconic(_src)) return false;
        if (!IsWindowVisible(_src)) return true;
        if (!okRect) return true;

        return Math.Abs(r.Left - _armedWin.Left) > 4 || Math.Abs(r.Top - _armedWin.Top) > 4 ||
               Math.Abs((r.Right - r.Left) - (_armedWin.Right - _armedWin.Left)) > 4 ||
               Math.Abs((r.Bottom - r.Top) - (_armedWin.Bottom - _armedWin.Top)) > 4;
    }

    /// <summary>
    /// 撤掉镜像（隐藏窗口 + 注销缩略图）。
    /// 在"替身层的静态帧已经上屏"之后调用：替身是 TOPMOST，盖在镜像上面，所以这一步肉眼看不出变化。
    /// ⚠️ 必须在 PlayAnimation 之前撤，否则镜像会作为一块静止的窗口留在动画后面。
    /// </summary>
    public void Disarm()
    {
        if (_hwnd != IntPtr.Zero && _visible) ShowWindow(_hwnd, SW_HIDE);
        _visible = false;
        Unregister();
        _src = IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Disarm();
        if (_hwnd != IntPtr.Zero) { DestroyWindow(_hwnd); _hwnd = IntPtr.Zero; }
        UnregisterClassW(_className, _hInst);
    }

    // ---------- 内部 ----------

    private void Unregister()
    {
        if (_thumb != IntPtr.Zero)
        {
            try { DwmUnregisterThumbnail(_thumb); } catch { }
            _thumb = IntPtr.Zero;
        }
    }

    /// <summary>肉眼可见的窗口框（去掉不可见缩放边框和阴影），并夹到 GetWindowRect 以内。</summary>
    private static RECT GetVisibleFrame(IntPtr hwnd, RECT win)
    {
        if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT r, Marshal.SizeOf<RECT>()) == 0)
        {
            var c = new RECT(Math.Max(r.Left, win.Left), Math.Max(r.Top, win.Top),
                             Math.Min(r.Right, win.Right), Math.Min(r.Bottom, win.Bottom));
            if (c.Right - c.Left > 1 && c.Bottom - c.Top > 1) return c;
        }
        return win;
    }

    private IntPtr WndProc(IntPtr h, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_NCHITTEST:     return new IntPtr(HTTRANSPARENT);
            case WM_MOUSEACTIVATE: return new IntPtr(MA_NOACTIVATE);
            case WM_ERASEBKGND:    return new IntPtr(1);   // 内容全由缩略图覆盖，不擦背景
        }
        return DefWindowProcW(h, msg, wParam, lParam);
    }

    private readonly bool _layered;
    private readonly string _className;
    private readonly IntPtr _hInst;
    private readonly WndProcDelegate _wndProc;
    private static int _classSeq;

    private IntPtr _hwnd;
    private IntPtr _thumb;
    private IntPtr _src;
    private RECT _armedWin;
    private bool _visible;
    private bool _disposed;

    // ---------- Win32 ----------

    private const int WS_POPUP = unchecked((int)0x80000000);
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;

    private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const int SW_HIDE = 0;
    private const uint LWA_ALPHA = 0x2;

    private const uint WM_ERASEBKGND = 0x0014;
    private const uint WM_NCHITTEST = 0x0084;
    private const uint WM_MOUSEACTIVATE = 0x0021;
    private const int HTTRANSPARENT = -1;
    private const int MA_NOACTIVATE = 3;

    private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const uint DWM_TNP_RECTDESTINATION = 0x1;
    private const uint DWM_TNP_RECTSOURCE = 0x2;
    private const uint DWM_TNP_OPACITY = 0x4;
    private const uint DWM_TNP_VISIBLE = 0x8;

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
        public RECT(int l, int t, int r, int b) { Left = l; Top = t; Right = r; Bottom = b; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx, cy; }

    [StructLayout(LayoutKind.Sequential)]
    private struct DWM_THUMBNAIL_PROPERTIES
    {
        public uint dwFlags;
        public RECT rcDestination;
        public RECT rcSource;
        public byte opacity;
        [MarshalAs(UnmanagedType.Bool)] public bool fVisible;
        [MarshalAs(UnmanagedType.Bool)] public bool fSourceClientAreaOnly;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW wc);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UnregisterClassW(string className, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(int exStyle, string className, string windowName, int style,
        int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr hInstance, IntPtr param);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int cmd);

    [DllImport("user32.dll")]
    private static extern bool SetLayeredWindowAttributes(IntPtr hWnd, uint crKey, byte alpha, uint flags);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("dwmapi.dll")]
    private static extern int DwmRegisterThumbnail(IntPtr dest, IntPtr src, out IntPtr thumb);

    [DllImport("dwmapi.dll")]
    private static extern int DwmUnregisterThumbnail(IntPtr thumb);

    [DllImport("dwmapi.dll")]
    private static extern int DwmUpdateThumbnailProperties(IntPtr thumb, ref DWM_THUMBNAIL_PROPERTIES props);

    [DllImport("dwmapi.dll")]
    private static extern int DwmQueryThumbnailSourceSize(IntPtr thumb, out SIZE size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT value, int size);

    [DllImport("dwmapi.dll")]
    private static extern int DwmFlush();
}
