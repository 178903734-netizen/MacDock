using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace MacDockPrototype;

/// <summary>
/// 菜单栏要用的真实系统状态。全部走 P/Invoke / COM，不引入新 NuGet，也不改目标框架：
///   音量  —— CoreAudio IAudioEndpointVolume（主输出端点的 master scalar volume）
///   亮度  —— Dxva2 DDC/CI（外接显示器；面板不支持时返回 false，UI 置灰）
///   输入法 —— PostMessage(WM_INPUTLANGCHANGEREQUEST) 给点击前的前台窗口
///   全屏   —— 前台窗口矩形是否覆盖整块主屏（用于菜单栏自动隐藏）
/// </summary>
internal static class SystemState
{
    // ================= 音量：CoreAudio =================

    static IAudioEndpointVolume? _vol;
    static bool _volDead;

    public static bool TryGetVolume(out double percent)
    {
        percent = 0;
        var v = Volume();
        if (v == null) return false;
        if (v.GetMasterVolumeLevelScalar(out var f) < 0) { _vol = null; return false; }
        percent = Math.Round(f * 100);
        return true;
    }

    public static bool TrySetVolume(double percent)
    {
        var v = Volume();
        if (v == null) return false;
        var ctx = Guid.Empty;
        if (v.SetMasterVolumeLevelScalar((float)Math.Clamp(percent, 0, 100) / 100f, ref ctx) < 0)
        {
            _vol = null;          // 设备切换（插耳机）后接口会失效，下次重新取
            return false;
        }
        return true;
    }

    static IAudioEndpointVolume? Volume()
    {
        if (_vol != null) return _vol;
        if (_volDead) return null;
        IMMDevice? dev = null;
        try
        {
            var clsid = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
            var iidEnum = typeof(IMMDeviceEnumerator).GUID;
            if (CoCreateInstance(ref clsid, IntPtr.Zero, 1 /*CLSCTX_INPROC_SERVER*/, ref iidEnum, out var enObj) < 0 ||
                enObj is not IMMDeviceEnumerator en)
            {
                _volDead = true;
                return null;
            }
            if (en.GetDefaultAudioEndpoint(0 /*eRender*/, 1 /*eMultimedia*/, out dev) < 0 || dev == null)
            {
                _volDead = true;
                return null;
            }
            var iid = typeof(IAudioEndpointVolume).GUID;
            if (dev.Activate(ref iid, 1 /*CLSCTX_INPROC_SERVER*/, IntPtr.Zero, out var iface) < 0 ||
                iface is not IAudioEndpointVolume v)
            {
                _volDead = true;
                return null;
            }
            _vol = v;
            return v;
        }
        catch
        {
            _volDead = true;
            return null;
        }
        finally
        {
            if (dev != null) Marshal.ReleaseComObject(dev);
        }
    }

    // ================= 亮度：Dxva2 DDC/CI =================

    static IntPtr _phys;
    static bool _brightnessDead;

    public static bool TryGetBrightness(out double percent)
    {
        percent = 0;
        if (!EnsureMonitor()) return false;
        if (!GetMonitorBrightness(_phys, out var min, out var cur, out var max) || max <= min)
        {
            _brightnessDead = true;
            return false;
        }
        percent = Math.Round((cur - min) * 100.0 / (max - min));
        return true;
    }

    public static bool TrySetBrightness(double percent)
    {
        if (!EnsureMonitor()) return false;
        if (!GetMonitorBrightness(_phys, out var min, out _, out var max) || max <= min) return false;
        var target = (uint)Math.Round(min + (max - min) * Math.Clamp(percent, 0, 100) / 100.0);
        return SetMonitorBrightness(_phys, target);
    }

    static bool EnsureMonitor()
    {
        if (_phys != IntPtr.Zero) return true;
        if (_brightnessDead) return false;
        try
        {
            var hm = MonitorFromPoint(new POINT(), 1 /*MONITOR_DEFAULTTOPRIMARY*/);
            if (hm == IntPtr.Zero ||
                !GetNumberOfPhysicalMonitorsFromHMONITOR(hm, out var n) || n == 0) { _brightnessDead = true; return false; }
            var arr = new PHYSICAL_MONITOR[n];
            if (!GetPhysicalMonitorsFromHMONITOR(hm, n, arr)) { _brightnessDead = true; return false; }
            _phys = arr[0].hPhysicalMonitor;
            for (var i = 1u; i < n; i++) DestroyPhysicalMonitors(1, new[] { arr[i] });
            if (_phys == IntPtr.Zero) { _brightnessDead = true; return false; }
            return true;
        }
        catch
        {
            _brightnessDead = true;
            return false;
        }
    }

    // ================= 蓝牙：WinRT Radio =================

    public static async Task<bool?> GetBluetoothAsync()
    {
        try
        {
            var radios = await Windows.Devices.Radios.Radio.GetRadiosAsync();
            var bt = radios.FirstOrDefault(r => r.Kind == Windows.Devices.Radios.RadioKind.Bluetooth);
            return bt == null ? null : bt.State == Windows.Devices.Radios.RadioState.On;
        }
        catch { return null; }
    }

    public static async Task<bool> SetBluetoothAsync(bool on)
    {
        try
        {
            var radios = await Windows.Devices.Radios.Radio.GetRadiosAsync();
            var bt = radios.FirstOrDefault(r => r.Kind == Windows.Devices.Radios.RadioKind.Bluetooth);
            if (bt == null) return false;
            var status = await bt.SetStateAsync(on
                ? Windows.Devices.Radios.RadioState.On
                : Windows.Devices.Radios.RadioState.Off);
            return status == Windows.Devices.Radios.RadioAccessStatus.Allowed;
        }
        catch { return false; }
    }

    // ================= 输入法中/英模式切换 =================

    /// <summary>模拟 Shift：微软拼音等中文输入法用它切中/英模式（系统只有一个键盘布局时也能用）。</summary>
    public static void ToggleImeMode()
    {
        keybd_event(0x10 /*VK_SHIFT*/, 0, 0, UIntPtr.Zero);
        keybd_event(0x10, 0, 2 /*KEYEVENTF_KEYUP*/, UIntPtr.Zero);
    }

    /// <summary>模拟 Win+Space：在全部已安装输入法之间循环，第三方输入法（搜狗/QQ拼音等 TSF 输入法）也能切到。</summary>
    public static void NextInputMethod()
    {
        keybd_event(0x5B /*VK_LWIN*/, 0, 0, UIntPtr.Zero);
        keybd_event(0x20 /*VK_SPACE*/, 0, 0, UIntPtr.Zero);
        keybd_event(0x20, 0, 2 /*KEYEVENTF_KEYUP*/, UIntPtr.Zero);
        keybd_event(0x5B, 0, 2, UIntPtr.Zero);
    }

    /// <summary>读某个窗口所属线程当前的键盘布局（切换后回读真实状态用）。</summary>
    public static IntPtr CurrentLayout(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return IntPtr.Zero;
        var tid = GetWindowThreadProcessId(hwnd, out _);
        return GetKeyboardLayout(tid);
    }

    [DllImport("user32.dll")]
    static extern IntPtr GetKeyboardLayout(uint idThread);

    [DllImport("user32.dll")]
    static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    /// <summary>读前台窗口的输入法上下文：中文模式 = true / 英文模式 = false / 读不到 = null。
    /// 这是跨进程可用的实时状态（用户按 Shift 或切键盘时同一步变化）。</summary>
    public static bool? IsChineseMode(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return null;
        var himc = ImmGetContext(hwnd);
        if (himc == IntPtr.Zero) return null;
        try
        {
            if (!ImmGetConversionStatus(himc, out var conv, out _)) return null;
            return (conv & 0x0001 /*IME_CMODE_NATIVE*/) != 0;
        }
        finally
        {
            ImmReleaseContext(hwnd, himc);
        }
    }

    [DllImport("imm32.dll")]
    static extern IntPtr ImmGetContext(IntPtr hWnd);

    [DllImport("imm32.dll")]
    static extern bool ImmReleaseContext(IntPtr hWnd, IntPtr hIMC);

    [DllImport("imm32.dll")]
    static extern bool ImmGetConversionStatus(IntPtr hIMC, out int conversion, out int sentence);

    // ================= 前台窗口 / 输入法 / 全屏 =================

    public static IntPtr ForegroundWindow() => GetForegroundWindow();

    /// <summary>把输入法切换请求发给“点开面板之前”的前台窗口（面板自己拿焦点时切换没有意义）。</summary>
    public static bool SwitchIme(IntPtr hwnd, IntPtr hkl)
    {
        if (hwnd == IntPtr.Zero || hkl == IntPtr.Zero) return false;
        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == (uint)Environment.ProcessId) return false;
        return PostMessage(hwnd, WM_INPUTLANGCHANGEREQUEST, IntPtr.Zero, hkl);
    }

    public static bool IsFullscreen(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;

        // 本进程自己的窗口（菜单栏/面板/启动台）不算全屏，否则打开启动台后菜单栏会一直不回来
        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == (uint)Environment.ProcessId) return false;

        // 桌面、任务栏、系统外壳窗口虽然铺满屏幕，但不是"全屏应用"
        var sb = new StringBuilder(64);
        GetClassName(hwnd, sb, sb.Capacity);
        switch (sb.ToString())
        {
            case "Progman":
            case "WorkerW":
            case "Shell_TrayWnd":
            case "Shell_SecondaryTrayWnd":
            case "Windows.UI.Core.CoreWindow":
                return false;
        }

        if (!GetWindowRect(hwnd, out var r)) return false;
        // 最大化窗口不是全屏：MacDock 隐藏任务栏后最大化窗口同样铺满屏幕，误判会把菜单栏一直藏起来
        if ((GetWindowLong(hwnd, GWL_STYLE) & WS_MAXIMIZE) != 0) return false;
        var sw = GetSystemMetrics(0);
        var sh = GetSystemMetrics(1);
        return r.Left <= 0 && r.Top <= 0 && r.Right >= sw && r.Bottom >= sh;
    }

    // ================= COM =================

    [DllImport("ole32.dll")]
    static extern int CoCreateInstance(ref Guid clsid, IntPtr outer, int clsCtx, ref Guid iid,
        [MarshalAs(UnmanagedType.IUnknown)] out object? iface);

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IntPtr devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object? iface);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IAudioEndpointVolume
    {
        // 前两个方法（Register/UnregisterControlChangeNotify）用占位占住 vtable
        [PreserveSig] int RegisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr notify);
        [PreserveSig] int GetChannelCount(out uint channelCount);
        [PreserveSig] int SetMasterVolumeLevel(float level, ref Guid eventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid eventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float level);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
    }

    // ================= Win32 =================

    [StructLayout(LayoutKind.Sequential)]
    struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PHYSICAL_MONITOR
    {
        public IntPtr hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szPhysicalMonitorDescription;
    }

    [DllImport("user32.dll")]
    static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    [DllImport("user32.dll")]
    static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);

    [DllImport("user32.dll")]
    static extern int GetWindowLong(IntPtr hWnd, int index);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int GetClassName(IntPtr hWnd, StringBuilder name, int maxCount);

    const int GWL_STYLE = -16;
    const int WS_MAXIMIZE = 0x01000000;

    [DllImport("user32.dll")]
    static extern int GetSystemMetrics(int index);

    [DllImport("user32.dll")]
    static extern IntPtr MonitorFromPoint(POINT pt, uint flags);

    [DllImport("dxva2.dll", SetLastError = true)]
    static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint number);

    [DllImport("dxva2.dll", SetLastError = true)]
    static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, uint count,
        [Out] PHYSICAL_MONITOR[] monitors);

    [DllImport("dxva2.dll", SetLastError = true)]
    static extern bool GetMonitorBrightness(IntPtr hMonitor, out uint min, out uint current, out uint max);

    [DllImport("dxva2.dll", SetLastError = true)]
    static extern bool SetMonitorBrightness(IntPtr hMonitor, uint brightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    static extern bool DestroyPhysicalMonitors(uint count, [In] PHYSICAL_MONITOR[] monitors);

    const uint WM_INPUTLANGCHANGEREQUEST = 0x0050;
}
