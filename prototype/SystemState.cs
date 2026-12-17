using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace MacDockPrototype;

/// <summary>
/// 菜单栏要用的真实系统状态。全部走 P/Invoke / COM，不引入新 NuGet，也不改目标框架：
///   音量  —— CoreAudio IAudioEndpointVolume（主输出端点的 master scalar volume）
///   亮度  —— Dxva2 DDC/CI（外接显示器；面板不支持时返回 false，UI 置灰）
///   输入法 —— PostMessage(WM_INPUTLANGCHANGEREQUEST) 给点击前的前台窗口
///   全屏   —— 前台窗口矩形是否覆盖整块主屏（用于菜单栏自动隐藏）
/// </summary>
internal static partial class SystemState
{
    // ================= 音量：CoreAudio =================

    // 用户可以在 Windows 或其它程序里切换默认设备，旧端点即使仍在线也不能再用。
    // 每次操作按当前默认多媒体设备绑定，暂时没有设备时下次操作仍可重试。
    public static bool TryGetVolume(out double percent)
    {
        float level = 0;
        bool ok = WithDefaultVolume(v => v.GetMasterVolumeLevelScalar(out level) >= 0);
        percent = ok ? Math.Round(level * 100) : 0;
        return ok;
    }

    public static bool TrySetVolume(double percent)
    {
        var ctx = Guid.Empty;
        var level = (float)Math.Clamp(percent, 0, 100) / 100f;
        return WithDefaultVolume(v => v.SetMasterVolumeLevelScalar(level, ref ctx) >= 0);
    }

    static bool WithDefaultVolume(Func<IAudioEndpointVolume, bool> action)
    {
        IMMDevice? dev = null;
        object? enObj = null, iface = null;
        try
        {
            var clsid = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
            var iidEnum = typeof(IMMDeviceEnumerator).GUID;
            if (CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iidEnum, out enObj) < 0 ||
                enObj is not IMMDeviceEnumerator en) return false;
            if (en.GetDefaultAudioEndpoint(0, 1, out dev) < 0 || dev == null) return false;
            var iid = typeof(IAudioEndpointVolume).GUID;
            return dev.Activate(ref iid, 1, IntPtr.Zero, out iface) >= 0 &&
                iface is IAudioEndpointVolume volume && action(volume);
        }
        catch (COMException) { return false; }
        finally
        {
            if (iface != null) Marshal.ReleaseComObject(iface);
            if (dev != null) Marshal.ReleaseComObject(dev);
            if (enObj != null) Marshal.ReleaseComObject(enObj);
        }
    }

    // ================= 亮度：Dxva2 DDC/CI =================
    //
    // 以前这里是"失败一次就永久标死"（_brightnessDead），于是显示器只要在启动那一刻
    // 还没被 DDC/CI 探到（本机实测同一台显示器连读 3 次都成功，说明能力是有的），
    // 整个会话就一直是"此显示器不支持亮度调节"，滑块灰到底。
    // 现在改成：失败只做 3 秒冷却，之后重试；句柄也跟着换显示器的场景重新取。

    static IntPtr _phys;
    /// <summary>句柄是否已经取到。注意：本机实测 hPhysicalMonitor 返回的就是 0，
    /// 但 GetMonitorBrightness(0) 照样能读到主显示器（PowerShell 探针同样传 0 成功）。
    /// 所以不能用"句柄 != 0"来判断初始化成功。</summary>
    static bool _monReady;
    static long _physRetryAt;
    static long _brightnessErrAt;

    public static bool TryGetBrightness(out double percent)
    {
        percent = 0;
        if (!EnsureMonitor()) return false;
        if (!GetMonitorBrightness(_phys, out var min, out var cur, out var max))
        {
            RunLog.AppendFly($"[BR] GetMonitorBrightness failed h=0x{_phys.ToInt64():X} err={Marshal.GetLastWin32Error()}");
            InvalidateMonitor();
            return false;
        }
        if (max <= min)
        {
            RunLog.AppendFly($"[BR] odd range min={min} cur={cur} max={max}");
            InvalidateMonitor();
            return false;
        }
        percent = Math.Round((cur - min) * 100.0 / (max - min));
        return true;
    }

    public static bool TrySetBrightness(double percent)
    {
        if (!EnsureMonitor()) return false;
        if (!GetMonitorBrightness(_phys, out var min, out _, out var max) || max <= min)
        {
            InvalidateMonitor();
            return false;
        }
        var target = (uint)Math.Round(min + (max - min) * Math.Clamp(percent, 0, 100) / 100.0);
        if (SetMonitorBrightness(_phys, target)) return true;
        InvalidateMonitor();
        return false;
    }

    /// <summary>句柄失效（换显示器 / DDC 暂时不响应）：丢掉句柄，1 秒后才允许重试，避免每帧都戳一次。</summary>
    static void InvalidateMonitor()
    {
        if (_monReady)
        {
            _monReady = false;
            try { DestroyPhysicalMonitors(1, new[] { new PHYSICAL_MONITOR { hPhysicalMonitor = _phys, szPhysicalMonitorDescription = "" } }); }
            catch { /* 释放失败不影响下次重新取 */ }
        }
        _phys = IntPtr.Zero;
        _physRetryAt = Environment.TickCount64 + 1000;   // 1 秒冷却：面板再打开就能重试，不必等太久
        _brightnessErrAt = Environment.TickCount64;
    }

    static bool EnsureMonitor()
    {
        if (_monReady) return true;
        if (Environment.TickCount64 < _physRetryAt) return false;
        _physRetryAt = Environment.TickCount64 + 1000;   // 本次尝试期间的冷却
        try
        {
            var hm = MonitorFromPoint(new POINT(), 1 /*MONITOR_DEFAULTTOPRIMARY*/);
            var n = 0u;
            var okN = GetNumberOfPhysicalMonitorsFromHMONITOR(hm, out n);
            if (hm == IntPtr.Zero || !okN || n == 0)
            {
                RunLog.AppendFly($"[BR] no physical monitor hm=0x{hm.ToInt64():X} okN={okN} n={n} err={Marshal.GetLastWin32Error()}");
                return false;
            }

            // 直接读非托管内存，不用 PHYSICAL_MONITOR[] 数组 + marshaler。
            // 结构布局（x64）：HANDLE hPhysicalMonitor @0 (8B) + WCHAR szDescription[128] @8 (256B) = 264B。
            const int stride = 264;
            var buf = Marshal.AllocHGlobal(stride * (int)n);
            try
            {
                if (!GetPhysicalMonitorsFromHMONITORRaw(hm, n, buf))
                {
                    RunLog.AppendFly($"[BR] GetPhysicalMonitors failed err={Marshal.GetLastWin32Error()}");
                    return false;
                }
                _phys = Marshal.ReadIntPtr(buf, 0);
                var desc = Marshal.PtrToStringUni(buf + 8) ?? "";
                for (var i = 1; i < (int)n; i++)
                {
                    var extra = Marshal.ReadIntPtr(buf, i * stride);
                    if (extra != IntPtr.Zero) DestroyPhysicalMonitor(extra);
                }
                // 本机 hPhysicalMonitor 就是 0，但 GetMonitorBrightness(0) 能读到主显示器，
                // 所以这里只要有 physical monitor 就认为可用（真正的成败交给下面的读取判断）。
                _monReady = true;
                RunLog.AppendFly($"[BR] phys=0x{_phys.ToInt64():X} desc={desc}");
                return true;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("[BR] EnsureMonitor exception " + ex.Message);
            return false;
        }
    }

    [DllImport("dxva2.dll", EntryPoint = "GetPhysicalMonitorsFromHMONITOR", SetLastError = true)]
    static extern bool GetPhysicalMonitorsFromHMONITORRaw(IntPtr hMonitor, uint count, IntPtr monitors);

    /// <summary>上次亮度读取是否失败过（面板上仍然给滑块，只是提示"该显示器暂不响应"）。</summary>
    public static bool BrightnessLastFailed => _brightnessErrAt != 0 && _phys == IntPtr.Zero;

    // ================= 蓝牙：WinRT Radio（开关）+ 已配对设备（列表） =================
    //
    // 以前面板里的设备是写死的（「Mac 键盘」「AirPods Pro」「鼠标」，还有写死的「2 个设备」），
    // 和这台机器实际配对的设备完全无关。现在改成读系统里真正配对过的蓝牙设备。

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

    public sealed class BtDevice
    {
        public string Name = "";
        public bool Connected;
        /// <summary>蓝牙地址（48 位）。连接/断开要靠它去 bthprops 里找设备。</summary>
        public ulong Address;
        /// <summary>AQS 设备 Id（解除配对用）。</summary>
        public string Id = "";
        /// <summary>
        /// 来自经典蓝牙（BR/EDR）枚举。只有它为 true，bthprops 的服务开关才可能找到这台设备：
        /// 纯 BLE 设备（PnP 实例是 BTHLE\DEV_…，例如 MX Master 3 通过 BLE 连接时）在经典枚举里不存在，
        /// 拿它的地址去 BluetoothFindFirstDevice 必然匹配不到（实测本机经典列表只有手机一台）。
        /// </summary>
        public bool IsClassic;
    }

    /// <summary>已配对（或曾经配对）的蓝牙设备 + 当前是否连着。读不到就返回空列表，UI 显示"没有设备"。</summary>
    public static async Task<List<BtDevice>> GetBluetoothDevicesAsync()
    {
        var list = new List<BtDevice>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string name, bool connected, ulong address = 0, string id = "", bool classic = false)
        {
            if (string.IsNullOrWhiteSpace(name)) return;
            if (!seen.Add(name)) return;
            list.Add(new BtDevice { Name = name, Connected = connected, Address = address, Id = id, IsClassic = classic });
        }

        // 经典蓝牙（耳机/手机/键盘鼠标的双模部分）
        try
        {
            var selector = Windows.Devices.Bluetooth.BluetoothDevice.GetDeviceSelectorFromPairingState(true);
            var infos = await Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(selector);
            foreach (var info in infos)
            {
                try
                {
                    var dev = await Windows.Devices.Bluetooth.BluetoothDevice.FromIdAsync(info.Id);
                    if (dev == null) continue;
                    var name = string.IsNullOrWhiteSpace(dev.Name) ? info.Name : dev.Name;
                    Add(name, dev.ConnectionStatus == Windows.Devices.Bluetooth.BluetoothConnectionStatus.Connected, dev.BluetoothAddress, info.Id);
                }
                catch { /* 单个设备读失败跳过 */ }
            }
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("bt: classic enumerate failed " + ex.Message);
        }

        // BLE（MX Master 3 这类只走 BLE 的设备，BluetoothDevice 那条根本列不出来）
        try
        {
            var selector = Windows.Devices.Bluetooth.BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
            var infos = await Windows.Devices.Enumeration.DeviceInformation.FindAllAsync(selector);
            foreach (var info in infos)
            {
                try
                {
                    var dev = await Windows.Devices.Bluetooth.BluetoothLEDevice.FromIdAsync(info.Id);
                    if (dev == null) continue;
                    var name = string.IsNullOrWhiteSpace(dev.Name) ? info.Name : dev.Name;
                    Add(name, dev.ConnectionStatus == Windows.Devices.Bluetooth.BluetoothConnectionStatus.Connected, dev.BluetoothAddress, info.Id);
                }
                catch { /* 单个设备读失败跳过 */ }
            }
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("bt: ble enumerate failed " + ex.Message);
        }

        // 已连接的排前面
        list.Sort((a, b) => b.Connected.CompareTo(a.Connected));
        return list;
    }

    // ================= 蓝牙：连接 / 断开 / 解除配对 =================
    //
    // WinRT 里只有"读状态"，没有 connect/disconnect。真正的连接/断开走 bthprops.cpl 的公开 API：
    // BluetoothFindFirstDevice 按地址找到设备 → BluetoothEnumerateInstalledServices 列出它的服务
    // → BluetoothSetServiceState 把这些服务全部启用(=连接)/禁用(=断开)。
    // 局限：只对经典蓝牙（A2DP/HSF 耳机、键鼠双模）有效；纯 BLE 设备（MX Master 这类）没有"服务状态"，
    // 会返回"服务不存在"，这时 UI 提示改用系统设置，不假装成功。

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemTime
    {
        public ushort Year, Month, DayOfWeek, Day, Hour, Minute, Second, Milliseconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BluetoothDeviceSearchParams
    {
        public int Size;
        [MarshalAs(UnmanagedType.Bool)] public bool ReturnAuthenticated;
        [MarshalAs(UnmanagedType.Bool)] public bool ReturnRemembered;
        [MarshalAs(UnmanagedType.Bool)] public bool ReturnUnknown;
        [MarshalAs(UnmanagedType.Bool)] public bool ReturnConnected;
        [MarshalAs(UnmanagedType.Bool)] public bool IssueInquiry;
        public byte TimeoutMultiplier;
        public IntPtr Radio;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct BluetoothDeviceInfo
    {
        public int Size;
        public ulong Address;
        public uint ClassOfDevice;
        [MarshalAs(UnmanagedType.Bool)] public bool Connected;
        [MarshalAs(UnmanagedType.Bool)] public bool Remembered;
        [MarshalAs(UnmanagedType.Bool)] public bool Authenticated;
        public SystemTime LastSeen;
        public SystemTime LastUsed;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 248)] public string Name;
    }

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern IntPtr BluetoothFindFirstDevice(ref BluetoothDeviceSearchParams search, ref BluetoothDeviceInfo info);

    [DllImport("bthprops.cpl", SetLastError = true)]
    private static extern bool BluetoothFindNextDevice(IntPtr find, ref BluetoothDeviceInfo info);

    [DllImport("bthprops.cpl")]
    private static extern bool BluetoothFindDeviceClose(IntPtr find);

    [DllImport("bthprops.cpl")]
    private static extern uint BluetoothEnumerateInstalledServices(IntPtr radio, ref BluetoothDeviceInfo info,
        ref uint serviceCount, [Out] Guid[]? services);

    [DllImport("bthprops.cpl")]
    private static extern uint BluetoothSetServiceState(IntPtr radio, ref BluetoothDeviceInfo info,
        ref Guid service, uint flags);

    private const uint BluetoothServiceEnable = 0x1;
    private const uint BluetoothServiceDisable = 0x2;

    /// <summary>
    /// 连接（enable=true）/断开 一台经典蓝牙设备。按蓝牙地址匹配，逐个服务启用或禁用。
    /// 返回 (是否成功, 说明)；说明用于 UI 提示和日志（不静默失败）。
    /// </summary>
    public static (bool Ok, string Note) SetBluetoothDeviceConnected(ulong address, bool enable)
    {
        if (address == 0) return (false, "这台设备没有可用的蓝牙地址（可能只走 BLE）");

        var find = IntPtr.Zero;
        try
        {
            var search = new BluetoothDeviceSearchParams
            {
                Size = Marshal.SizeOf<BluetoothDeviceSearchParams>(),
                ReturnAuthenticated = true,
                ReturnRemembered = true,
                ReturnConnected = true,
                IssueInquiry = false,
                Radio = IntPtr.Zero,
            };
            var info = new BluetoothDeviceInfo { Size = Marshal.SizeOf<BluetoothDeviceInfo>(), Name = "" };
            find = BluetoothFindFirstDevice(ref search, ref info);
            if (find == IntPtr.Zero) return (false, "系统里找不到蓝牙设备列表（蓝牙可能是关的）");

            var found = false;
            do
            {
                if (info.Address != address) continue;
                found = true;

                uint count = 0;
                // 第一次调用按文档返回 ERROR_MORE_DATA(234) 并把服务数量填进 count（实测 234 + count=17），
                // 所以这里只认 count：要是因为 234 就判成"没有服务"，右键菜单会永远点不动。
                BluetoothEnumerateInstalledServices(IntPtr.Zero, ref info, ref count, null);
                if (count == 0) return (false, "这台设备没有可切换的经典蓝牙服务（纯 BLE 设备请用系统设置）");

                var services = new Guid[count];
                var code = BluetoothEnumerateInstalledServices(IntPtr.Zero, ref info, ref count, services);
                if (code != 0) return (false, $"枚举服务失败 code={code}");

                var done = 0;
                var lastCode = 0u;
                foreach (var g in services)
                {
                    var svc = g;
                    lastCode = BluetoothSetServiceState(IntPtr.Zero, ref info, ref svc,
                        enable ? BluetoothServiceEnable : BluetoothServiceDisable);
                    if (lastCode == 0) done++;
                }
                return done > 0
                    ? (true, $"{info.Name} 已{(enable ? "连接" : "断开")}（{done}/{services.Length} 个服务）")
                    : (false, $"{info.Name} {(enable ? "连接" : "断开")}失败 code={lastCode}");
            } while (BluetoothFindNextDevice(find, ref info));

            return (false, found ? "操作失败" : "系统设备列表里没有这台设备的地址");
        }
        catch (Exception ex)
        {
            return (false, "蓝牙操作异常：" + ex.Message);
        }
        finally
        {
            if (find != IntPtr.Zero) BluetoothFindDeviceClose(find);
        }
    }

    /// <summary>解除配对（WinRT，BLE 设备也支持）。</summary>
    public static async Task<(bool Ok, string Note)> UnpairBluetoothAsync(string deviceId, string name)
    {
        try
        {
            if (string.IsNullOrEmpty(deviceId)) return (false, "这台设备没有可用的设备 Id");
            var info = await Windows.Devices.Enumeration.DeviceInformation.CreateFromIdAsync(deviceId);
            if (info?.Pairing == null) return (false, $"{name} 不支持解除配对");
            var result = await info.Pairing.UnpairAsync();
            return result.Status == Windows.Devices.Enumeration.DeviceUnpairingResultStatus.Unpaired
                ? (true, $"{name} 已解除配对")
                : (false, $"{name} 解除配对失败：{result.Status}");
        }
        catch (Exception ex)
        {
            return (false, "解除配对异常：" + ex.Message);
        }
    }

    // ================= 音频输出设备：CoreAudio 端点枚举 =================

    public sealed class AudioDevice
    {
        public string Id = "";
        public string Name = "";
        public bool IsDefault;
    }

    /// <summary>所有「活动的」播放设备（插拔/禁用会变，调用方不要缓存）。</summary>
    public static List<AudioDevice> GetRenderDevices()
    {
        var list = new List<AudioDevice>();
        IMMDeviceEnumeratorFull? en = null;
        try
        {
            en = CreateEnumerator();
            if (en == null) return list;

            en.GetDefaultAudioEndpoint(0 /*eRender*/, 1 /*eMultimedia*/, out var def);
            var defId = "";
            if (def != null)
            {
                try { if (def.GetId(out var s) >= 0) defId = s; } catch { }
                Marshal.ReleaseComObject(def);
            }

            if (en.EnumAudioEndpoints(0 /*eRender*/, DEVICE_STATE_ACTIVE, out var coll) < 0 || coll == null) return list;
            try
            {
                if (coll.GetCount(out var n) < 0) return list;
                for (var i = 0; i < n; i++)
                {
                    IMMDevice? dev = null;
                    try
                    {
                        if (coll.Item(i, out dev) < 0 || dev == null) continue;
                        if (dev.GetId(out var id) < 0) continue;
                        list.Add(new AudioDevice { Id = id, Name = FriendlyNameOf(dev), IsDefault = id == defId });
                    }
                    catch { /* 单个端点失败跳过 */ }
                    finally { if (dev != null) Marshal.ReleaseComObject(dev); }
                }
            }
            finally { Marshal.ReleaseComObject(coll); }
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("audio: enumerate failed " + ex.Message);
        }
        finally { if (en != null) Marshal.ReleaseComObject(en); }
        return list;
    }

    /// <summary>当前默认播放设备名（顶栏/控制中心显示用）。</summary>
    public static string? DefaultRenderName()
    {
        var list = GetRenderDevices();
        foreach (var d in list) if (d.IsDefault) return d.Name;
        return list.Count > 0 ? list[0].Name : null;
    }

    /// <summary>
    /// 把默认播放设备切到指定端点。走 IPolicyConfig（系统没有公开 API，这是各音频工具通用的做法），
    /// 切完回读确认；失败返回 false，界面会退回"打开系统声音设置"。
    /// </summary>
    public static bool SetDefaultRenderDevice(string deviceId)
    {
        if (string.IsNullOrEmpty(deviceId)) return false;
        object? com = null;
        try
        {
            var type = Type.GetTypeFromCLSID(new Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9"));
            if (type == null) return false;
            com = Activator.CreateInstance(type);
            if (com is not IPolicyConfig cfg) return false;
            for (var role = 0; role < 3; role++)      // Console / Multimedia / Communications
            {
                try { cfg.SetDefaultEndpoint(deviceId, role); } catch { }
            }
            var list = GetRenderDevices();
            foreach (var d in list) if (d.IsDefault) return d.Id == deviceId;
            return false;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"audio: set default failed 0x{ex.HResult:X8}");
            return false;
        }
        finally { if (com != null) { try { Marshal.FinalReleaseComObject(com); } catch { } } }
    }

    static string FriendlyNameOf(IMMDevice dev)
    {
        IPropertyStore? store = null;
        try
        {
            if (dev.OpenPropertyStore(0 /*STGM_READ*/, out store) < 0 || store == null) return "音频设备";
            var key = PKEY_Device_FriendlyName;
            if (store.GetValue(ref key, out var pv) < 0) return "音频设备";
            try
            {
                if (PropVariantToStringAlloc(ref pv, out var p) >= 0 && p != IntPtr.Zero)
                {
                    try { return Marshal.PtrToStringUni(p) ?? "音频设备"; }
                    finally { LocalFree(p); }
                }
                return "音频设备";
            }
            finally { PropVariantClear(ref pv); }
        }
        catch { return "音频设备"; }
        finally { if (store != null) Marshal.ReleaseComObject(store); }
    }

    static IMMDeviceEnumeratorFull? CreateEnumerator()
    {
        var clsid = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        var iid = typeof(IMMDeviceEnumeratorFull).GUID;
        if (CoCreateInstance(ref clsid, IntPtr.Zero, 1, ref iid, out var obj) < 0) return null;
        return obj as IMMDeviceEnumeratorFull;
    }

    // ================= 勿扰（专注助手） =================
    //
    // 原来控制中心那个「通知」卡片点了只改自己的一个 bool，对系统毫无影响 —— 假开关。
    // 这里接两样真东西：
    //   读：SHQueryUserNotificationState（系统是否处在「专注/演示/全屏」= 通知被压制）
    //   写：HKCU ...\Notifications\Settings\NOC_GLOBAL_SETTING_TOASTS_ENABLED = 0 关掉 toast

    public static bool GetDoNotDisturb()
    {
        try
        {
            if (SHQueryUserNotificationState(out var state) == 0)
            {
                // 2=BUSY 4=PRESENTATION 6=QUIET_TIME 都表示通知被压制
                if (state is 2 or 4 or 6) return true;
            }
        }
        catch { }
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Notifications\Settings");
            if (k?.GetValue("NOC_GLOBAL_SETTING_TOASTS_ENABLED") is int v) return v == 0;
        }
        catch { }
        return false;
    }

    public static bool SetDoNotDisturb(bool on)
    {
        try
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(
                @"SOFTWARE\Microsoft\Windows\CurrentVersion\Notifications\Settings");
            if (k == null) return false;
            k.SetValue("NOC_GLOBAL_SETTING_TOASTS_ENABLED", on ? 0 : 1,
                Microsoft.Win32.RegistryValueKind.DWord);
            return true;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("dnd: write failed " + ex.Message);
            return false;
        }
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

        // Chromium 从最大化切换到 F11 后仍可保留 WS_MAXIMIZE。
        // 以标题栏和所在显示器的物理边界为准，不能仅凭最大化标志排除。
        if (!Native.IsWindowVisible(hwnd) || Native.IsIconic(hwnd)) return false;
        var style = Native.GetWindowLongPtr(hwnd, Native.GWL_STYLE).ToInt64();
        if ((style & Native.WS_CAPTION) == Native.WS_CAPTION) return false;
        if (!Native.GetWindowRect(hwnd, out var r)) return false;
        var monitor = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);
        var info = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
        if (!Native.GetMonitorInfoW(monitor, ref info)) return false;
        var m = info.rcMonitor;
        return Math.Abs(r.Left - m.Left) <= 2 && Math.Abs(r.Top - m.Top) <= 2
            && Math.Abs(r.Right - m.Right) <= 2 && Math.Abs(r.Bottom - m.Bottom) <= 2;
    }

    /// <summary>
    /// 应用最大化铺满了所在显示器：有标题栏的普通最大化窗口（WS_MAXIMIZE），
    /// 左右和顶部贴齐显示器，底边至少盖到当前工作区底边（最大化窗口的不可见边框会略微超出）。
    /// 只看窗口状态，不管「最大化也像全屏一样」开关。
    /// </summary>
    public static bool IsMaximizedFill(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == 0 || pid == (uint)Environment.ProcessId) return false;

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

        if (!Native.IsWindowVisible(hwnd) || Native.IsIconic(hwnd)) return false;
        var style = Native.GetWindowLongPtr(hwnd, Native.GWL_STYLE).ToInt64();
        if ((style & 0x01000000 /*WS_MAXIMIZE*/) == 0) return false;
        if (!Native.GetWindowRect(hwnd, out var r) || r.Width <= 0 || r.Height <= 0) return false;

        var monitor = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);
        var info = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
        if (!Native.GetMonitorInfoW(monitor, ref info)) return false;
        var m = info.rcMonitor;
        const int slack = 32;   // 最大化窗口的不可见边框会向屏幕外扩几像素
        // 底边不要求贴到屏幕最底：普通最大化会停在当前工作区底边（让出 Dock / 任务栏），
        // 扩过工作区后才铺到屏幕底。放宽到屏幕高度的大约 4/5，避免应用还没跟着工作区重排时误判成"没最大化"。
        var minBottom = m.Bottom - Math.Max(120, (m.Bottom - m.Top) / 5);
        return r.Left <= m.Left + slack && r.Top <= m.Top + slack
            && r.Right >= m.Right - slack && r.Bottom >= minBottom
            && r.Left < m.Right && r.Right > m.Left
            && r.Top < m.Bottom && r.Bottom > m.Top;
    }

    /// <summary>窗口是否在主显示器上（主屏以外不扩工作区、不藏顶栏）。</summary>
    public static bool IsOnPrimaryMonitor(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return false;
        var monitor = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);
        var info = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
        return Native.GetMonitorInfoW(monitor, ref info)
            && info.rcMonitor.Left == 0 && info.rcMonitor.Top == 0;
    }

    /// <summary>「像全屏一样隐藏 Dock / 顶栏 / 灵动岛」的判据：真全屏，或者开关打开时的最大化铺满。</summary>
    public static bool IsFullscreenLike(IntPtr hwnd) =>
        IsFullscreen(hwnd) || (AppSettings.Current.MaximizeAsFullscreen && IsMaximizedFill(hwnd));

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

    /// <summary>完整版 IMMDeviceEnumerator（枚举播放设备要用，方法顺序必须照 vtable 排）。</summary>
    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceEnumeratorFull
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection? devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? device);
        [PreserveSig] int GetDevice(string id, out IMMDevice? device);
        [PreserveSig] int RegisterEndpointNotificationCallback(IntPtr client);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IntPtr client);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int Item(int index, out IMMDevice? device);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPropertyStore
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetAt(int index, out PROPERTYKEY key);
        [PreserveSig] int GetValue(ref PROPERTYKEY key, out PROPVARIANT value);
        [PreserveSig] int SetValue(ref PROPERTYKEY key, ref PROPVARIANT value);
        [PreserveSig] int Commit();
    }

    /// <summary>
    /// 切换默认播放设备。系统没有公开 API，这是各音频工具通用的 IPolicyConfig 做法；
    /// 只在 Win10 上验证过，失败会让调用方退回"打开系统声音设置"。
    /// </summary>
    [ComImport, Guid("F8679F50-850A-41CF-9C72-430F290290C8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat(string id, out IntPtr format);
        [PreserveSig] int GetDeviceFormat(string id, int isDefault, out IntPtr format);
        [PreserveSig] int ResetDeviceFormat(string id);
        [PreserveSig] int SetDeviceFormat(string id, IntPtr endpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod(string id, int isDefault, out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int SetProcessingPeriod(string id, ref long period);
        [PreserveSig] int GetShareMode(string id, out IntPtr mode);
        [PreserveSig] int SetShareMode(string id, IntPtr mode);
        [PreserveSig] int GetPropertyValue(string id, ref PROPERTYKEY key, out PROPVARIANT value);
        [PreserveSig] int SetPropertyValue(string id, ref PROPERTYKEY key, ref PROPVARIANT value);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
        [PreserveSig] int SetEndpointVisibility(string id, int visible);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PROPERTYKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    /// <summary>PROPVARIANT 在 x64 上是 24 字节（2+2+2+2 + 16 字节 union）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    struct PROPVARIANT
    {
        public ushort vt;
        public ushort r1, r2, r3;
        public IntPtr p1;
        public IntPtr p2;
    }

    static PROPERTYKEY PKEY_Device_FriendlyName => new()
    {
        fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"),
        pid = 14,
    };

    const int DEVICE_STATE_ACTIVE = 1;

    [DllImport("propsys.dll", CharSet = CharSet.Unicode)]
    static extern int PropVariantToStringAlloc(ref PROPVARIANT value, out IntPtr str);

    [DllImport("ole32.dll")]
    static extern int PropVariantClear(ref PROPVARIANT value);

    [DllImport("kernel32.dll")]
    static extern IntPtr LocalFree(IntPtr ptr);

    [DllImport("shell32.dll")]
    static extern int SHQueryUserNotificationState(out int state);

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams,
            [MarshalAs(UnmanagedType.IUnknown)] out object? iface);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore? store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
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
    static extern bool DestroyPhysicalMonitor(IntPtr hMonitor);

    [DllImport("dxva2.dll", SetLastError = true)]
    static extern bool SetMonitorBrightness(IntPtr hMonitor, uint brightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    static extern bool DestroyPhysicalMonitors(uint count, [In] PHYSICAL_MONITOR[] monitors);

    // ================= WiFi：Radio 开关 + netsh 状态/网络列表 =================
    //
    // 开关走 WinRT Radio（和蓝牙同一套；实测 SetStateAsync 返回 Allowed，不需要管理员）。
    // 状态/网络列表/连接走 netsh wlan（中文输出按 GBK/936 读，正则同时认中英文标签）。
    // 一次 netsh 要 100~300ms，所以全部包在 Task.Run 里，绝不占 UI 线程。

    public sealed class WifiNetwork
    {
        public string Ssid = "";
        public int Signal;          // 0~100
        public bool Secure;
        public bool Saved;          // 有配置文件（以前连过），可以直接连
    }

    public sealed class WifiState
    {
        public bool? RadioOn;       // null = 读不到（没有无线网卡）
        public bool Connected;
        public string Ssid = "";
        public int Signal;
        public string InterfaceName = "";
    }

    public static async Task<bool?> GetWifiRadioAsync()
    {
        try
        {
            var radios = await Windows.Devices.Radios.Radio.GetRadiosAsync();
            var wifi = radios.FirstOrDefault(r => r.Kind == Windows.Devices.Radios.RadioKind.WiFi);
            return wifi == null ? null : wifi.State == Windows.Devices.Radios.RadioState.On;
        }
        catch { return null; }
    }

    public static async Task<bool> SetWifiRadioAsync(bool on)
    {
        try
        {
            var radios = await Windows.Devices.Radios.Radio.GetRadiosAsync();
            var wifi = radios.FirstOrDefault(r => r.Kind == Windows.Devices.Radios.RadioKind.WiFi);
            if (wifi == null) return false;
            var status = await wifi.SetStateAsync(on
                ? Windows.Devices.Radios.RadioState.On
                : Windows.Devices.Radios.RadioState.Off);
            RunLog.AppendFly($"wifi: radio set={on} status={status}");
            return status == Windows.Devices.Radios.RadioAccessStatus.Allowed;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"wifi: radio set fail {ex.GetType().Name}: {ex.Message}");
            return false;
        }
    }

    public static async Task<WifiState> ReadWifiStateAsync()
    {
        var st = new WifiState { RadioOn = await GetWifiRadioAsync() };
        var text = await Task.Run(() => RunNetsh("wlan show interfaces"));
        if (text.Length == 0) return st;

        var name = Regex.Match(text, @"^\s*(名称|Name)\s*:\s*(.+)$", RegexOptions.Multiline);
        if (name.Success) st.InterfaceName = name.Groups[2].Value.Trim();

        var ssid = Regex.Match(text, @"^\s*SSID\s*:\s*(.+)$", RegexOptions.Multiline);
        if (ssid.Success) st.Ssid = ssid.Groups[1].Value.Trim();

        var sig = Regex.Match(text, @"^\s*(信号|Signal)\s*:\s*(\d+)%", RegexOptions.Multiline);
        if (sig.Success) st.Signal = int.Parse(sig.Groups[2].Value);

        st.Connected = st.Ssid.Length > 0 &&
                       Regex.IsMatch(text, @"^\s*(状态|State)\s*:\s*(已连接|connected)",
                           RegexOptions.Multiline | RegexOptions.IgnoreCase);
        return st;
    }

    /// <summary>
    /// 真正触发一次无线扫描。注意：netsh 只是读系统缓存、触发不了扫描（这就是"刚打开面板只有一个网络"的根因），
    /// 所以这里走 wlanapi 的 WlanScan；读列表也优先用它（结构化，不用再解析中文文本）。
    /// </summary>
    public static Task TriggerWifiScanAsync() => Task.Run(() =>
    {
        try
        {
            if (WlanOpenHandle(2, IntPtr.Zero, out _, out var handle) != 0) return;
            try
            {
                if (WlanEnumInterfaces(handle, IntPtr.Zero, out var ifListPtr) != 0) return;
                try
                {
                    var count = Marshal.ReadInt32(ifListPtr);
                    var size = Marshal.SizeOf<WLAN_INTERFACE_INFO>();
                    for (var i = 0; i < count; i++)
                    {
                        var info = Marshal.PtrToStructure<WLAN_INTERFACE_INFO>(IntPtr.Add(ifListPtr, 8 + i * size));
                        var guid = info.InterfaceGuid;
                        var hr = WlanScan(handle, ref guid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                        RunLog.AppendFly($"wifi: WlanScan hr=0x{hr:X8} iface={info.strInterfaceDescription}");
                    }
                }
                finally { WlanFreeMemory(ifListPtr); }
            }
            finally { WlanCloseHandle(handle, IntPtr.Zero); }
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"wifi: scan fail {ex.GetType().Name}: {ex.Message}");
        }
    });

    /// <summary>可见网络（按信号从强到弱），并标出哪些有配置可以直接连。优先 wlanapi，失败回退 netsh。</summary>
    public static async Task<List<WifiNetwork>> ReadWifiNetworksAsync()
    {
        var viaApi = await Task.Run(ReadNetworksViaWlanApi);
        if (viaApi.Count > 0) return viaApi;
        return await ReadNetworksViaNetshAsync();
    }

    static List<WifiNetwork> ReadNetworksViaWlanApi()
    {
        var list = new List<WifiNetwork>();
        try
        {
            if (WlanOpenHandle(2, IntPtr.Zero, out _, out var handle) != 0) return list;
            try
            {
                if (WlanEnumInterfaces(handle, IntPtr.Zero, out var ifListPtr) != 0) return list;
                try
                {
                    var ifCount = Marshal.ReadInt32(ifListPtr);
                    var ifSize = Marshal.SizeOf<WLAN_INTERFACE_INFO>();
                    for (var i = 0; i < ifCount; i++)
                    {
                        var info = Marshal.PtrToStructure<WLAN_INTERFACE_INFO>(IntPtr.Add(ifListPtr, 8 + i * ifSize));
                        var guid = info.InterfaceGuid;
                        // 0x1 = 包含隐藏网络（和 Windows 自己的列表一致）
                        if (WlanGetAvailableNetworkList(handle, ref guid, 0x1, IntPtr.Zero, out var netListPtr) != 0) continue;
                        try
                        {
                            var n = Marshal.ReadInt32(netListPtr);
                            var netSize = Marshal.SizeOf<WLAN_AVAILABLE_NETWORK>();
                            for (var j = 0; j < n; j++)
                            {
                                var net = Marshal.PtrToStructure<WLAN_AVAILABLE_NETWORK>(
                                    IntPtr.Add(netListPtr, 8 + j * netSize));
                                var ssid = ReadSsid(net.dot11Ssid);
                                if (ssid.Length == 0) continue;

                                var signal = (int)net.wlanSignalQuality;
                                var saved = !string.IsNullOrEmpty(net.strProfileName);
                                var existing = list.FirstOrDefault(x =>
                                    string.Equals(x.Ssid, ssid, StringComparison.OrdinalIgnoreCase));
                                if (existing != null)
                                {
                                    if (signal > existing.Signal) existing.Signal = signal;
                                    existing.Saved |= saved;
                                    continue;
                                }
                                list.Add(new WifiNetwork
                                {
                                    Ssid = ssid,
                                    Signal = signal,
                                    Secure = net.bSecurityEnabled != 0,
                                    Saved = saved,
                                });
                            }
                        }
                        finally { WlanFreeMemory(netListPtr); }
                    }
                }
                finally { WlanFreeMemory(ifListPtr); }
            }
            finally { WlanCloseHandle(handle, IntPtr.Zero); }
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"wifi: wlanapi read fail {ex.GetType().Name}: {ex.Message}");
        }
        return list.OrderByDescending(x => x.Signal).ToList();
    }

    static string ReadSsid(DOT11_SSID ssid)
    {
        if (ssid.ucSSID == null || ssid.uSSIDLength == 0) return "";
        var len = (int)Math.Min(ssid.uSSIDLength, (uint)ssid.ucSSID.Length);
        return Encoding.UTF8.GetString(ssid.ucSSID, 0, len).TrimEnd('\0');
    }

    /// <summary>netsh 兜底：解析 "SSID n : xxx" / "信号 : 87%"。wlanapi 不可用时才走这里。</summary>
    static async Task<List<WifiNetwork>> ReadNetworksViaNetshAsync()
    {
        var (text, saved) = await Task.Run(() =>
            (RunNetsh("wlan show networks mode=bssid"),
             new HashSet<string>(ParseWlanProfiles(RunNetsh("wlan show profiles")), StringComparer.OrdinalIgnoreCase)));

        var list = new List<WifiNetwork>();
        WifiNetwork? cur = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var head = Regex.Match(line, @"^SSID\s+\d+\s*:\s*(.*)$");
            if (head.Success)
            {
                var name = head.Groups[1].Value.Trim();
                cur = null;
                if (name.Length == 0) continue;         // 隐藏网络不列
                cur = new WifiNetwork { Ssid = name, Saved = saved.Contains(name) };
                list.Add(cur);
                continue;
            }
            if (cur == null) continue;

            var sig = Regex.Match(line, @"^\s*(信号|Signal)\s*:\s*(\d+)%");
            if (sig.Success)
            {
                var v = int.Parse(sig.Groups[2].Value);
                if (v > cur.Signal) cur.Signal = v;     // 多个 BSSID 取最强的
                continue;
            }
            var auth = Regex.Match(line, @"^\s*(身份验证|Authentication)\s*:\s*(.+)$");
            if (auth.Success)
            {
                var a = auth.Groups[2].Value.ToLowerInvariant();
                cur.Secure = !(a.Contains("开放") || a.Contains("open"));
            }
        }
        return list.OrderByDescending(x => x.Signal).ToList();
    }

    /// <summary>连到指定 SSID。没有配置（新网络要输密码）返回 false，界面引导去系统网络面板。</summary>
    public static async Task<bool> ConnectWifiAsync(string ssid)
    {
        var text = await Task.Run(() =>
        {
            var saved = ParseWlanProfiles(RunNetsh("wlan show profiles"));
            if (!saved.Contains(ssid, StringComparer.OrdinalIgnoreCase)) return "NO_PROFILE";
            return RunNetsh($"wlan connect name=\"{ssid}\" ssid=\"{ssid}\"");
        });
        if (text == "NO_PROFILE") return false;
        var ok = text.Contains("已成功") || text.Contains("successfully", StringComparison.OrdinalIgnoreCase) ||
                 text.Contains("已完成");
        RunLog.AppendFly($"wifi: connect {ssid} ok={ok}");
        return ok;
    }

    public static async Task<bool> DisconnectWifiAsync()
    {
        var text = await Task.Run(() => RunNetsh("wlan disconnect"));
        var ok = text.Length == 0 || text.Contains("已成功") ||
                 text.Contains("successfully", StringComparison.OrdinalIgnoreCase);
        RunLog.AppendFly($"wifi: disconnect ok={ok}");
        return ok;
    }

    /// <summary>跑 netsh 并按 GBK 读输出：中文系统的字段名/取值全是中文，用 UTF-8 读会变成乱码。</summary>
    static string RunNetsh(string arguments)
    {
        try
        {
            var psi = new ProcessStartInfo("netsh", arguments)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.GetEncoding(936),
                StandardErrorEncoding = Encoding.GetEncoding(936),
            };
            using var p = Process.Start(psi);
            if (p == null) return "";
            var output = p.StandardOutput.ReadToEnd();
            p.StandardError.ReadToEnd();
            p.WaitForExit(6000);
            return output;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"wifi: netsh fail {ex.GetType().Name}: {ex.Message}");
            return "";
        }
    }

    static List<string> ParseWlanProfiles(string text)
    {
        var list = new List<string>();
        foreach (Match m in Regex.Matches(text, @"^\s*(?:所有用户配置文件|All User Profile)\s*:\s*(.+)$", RegexOptions.Multiline))
            list.Add(m.Groups[1].Value.Trim());
        return list;
    }

    // ---------- wlanapi（WlanScan / WlanGetAvailableNetworkList） ----------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DOT11_SSID
    {
        public uint uSSIDLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] ucSSID;
    }

    // CharSet 必须是 Unicode：这些结构里的 WCHAR[256] 如果按默认的 Ansi 解析，
    // 每个字段的偏移都会减半 → SSID 读成 "jia" 这种残片、信号恒 0（实拍截图暴露过一次）。
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WLAN_INTERFACE_INFO
    {
        public Guid InterfaceGuid;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strInterfaceDescription;
        public int isState;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WLAN_AVAILABLE_NETWORK
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string strProfileName;
        public DOT11_SSID dot11Ssid;
        public int dot11BssType;
        public uint uNumberOfBssids;
        public int bNetworkConnectable;
        public uint wlanNotConnectableReason;
        public uint uNumberOfPhyTypes;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 8)] public int[] dot11PhyTypes;
        public int bMorePhyTypes;
        public uint wlanSignalQuality;
        public int bSecurityEnabled;
        public int dot11DefaultAuthAlgorithm;
        public int dot11DefaultCipherAlgorithm;
        public uint dwFlags;
        public uint dwReserved;
    }

    [DllImport("wlanapi.dll")]
    static extern int WlanOpenHandle(uint dwClientVersion, IntPtr pReserved,
        out uint pdwNegotiatedVersion, out IntPtr phClientHandle);

    [DllImport("wlanapi.dll")]
    static extern int WlanCloseHandle(IntPtr hClientHandle, IntPtr pReserved);

    [DllImport("wlanapi.dll")]
    static extern int WlanEnumInterfaces(IntPtr hClientHandle, IntPtr pReserved, out IntPtr ppInterfaceList);

    [DllImport("wlanapi.dll")]
    static extern int WlanScan(IntPtr hClientHandle, ref Guid pInterfaceGuid,
        IntPtr pDot11Ssid, IntPtr pIeData, IntPtr pReserved);

    [DllImport("wlanapi.dll")]
    static extern int WlanGetAvailableNetworkList(IntPtr hClientHandle, ref Guid pInterfaceGuid,
        uint dwFlags, IntPtr pReserved, out IntPtr ppAvailableNetworkList);

    [DllImport("wlanapi.dll")]
    static extern void WlanFreeMemory(IntPtr pMemory);

    const uint WM_INPUTLANGCHANGEREQUEST = 0x0050;
}
