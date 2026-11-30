using System;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace MacDockPrototype;

/// <summary>
/// 读「当前输入法」（TSF）。第三方输入法（微信输入法/搜狗/QQ拼音）是 TIP 文字服务，
/// 不在 GetKeyboardLayoutList 的 HKL 列表里，只能走 TSF。
///
/// 接口定义严格对照桌面案例 ImeProbe.cs / msctf.h：
///   - ITfInputProcessorProfileMgr 的 IID 是 71C6E74C-0F28-11D8-A82A-00065B84435C
///   - TF_INPUTPROCESSORPROFILE 是 9 个字段（hklSubstitute / dwCaps 不能漏）
///   - GetActiveProfile 是 vtable 第 8 个方法，前 7 个必须占位
/// 之前读不到名字就是因为这三处不匹配。
/// </summary>
internal static class ImeProfiles
{
    static readonly Guid CLSID_TF_InputProcessorProfiles = new("33C53A50-F456-4884-B049-85FD643ECFED");
    static readonly Guid GUID_TFCAT_TIP_KEYBOARD = new("34745C63-B2F0-4784-8B67-5E12C8701A31");

    [StructLayout(LayoutKind.Sequential)]
    public struct TF_INPUTPROCESSORPROFILE
    {
        public uint dwProfileType;   // 1 = TIP（微信输入法/微软拼音）2 = 传统键盘布局 0 = 没取到
        public ushort langid;
        public Guid clsid;
        public Guid guidProfile;
        public Guid catid;
        public IntPtr hklSubstitute;
        public uint dwCaps;
        public IntPtr hkl;
        public uint dwFlags;
    }

    [ComImport, Guid("71C6E74C-0F28-11D8-A82A-00065B84435C"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ITfInputProcessorProfileMgr
    {
        void ActivateProfile();
        void DeactivateProfile();
        void GetProfile();
        void EnumProfiles();
        void ReleaseInputProcessor();
        void RegisterProfile();
        void UnregisterProfile();
        [PreserveSig] int GetActiveProfile(ref Guid catid, out TF_INPUTPROCESSORPROFILE profile);
    }

    [ComImport, Guid("1F02B6C5-7842-4EE6-8A0B-9A24183A95CA"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ITfInputProcessorProfiles
    {
        void Register();
        void Unregister();
        void AddLanguageProfile();
        void RemoveLanguageProfile();
        void EnumInputProcessorInfo();
        void GetDefaultLanguageProfile();
        void SetDefaultLanguageProfile();
        void ActivateLanguageProfile();
        void GetActiveLanguageProfile();
        [PreserveSig] int GetLanguageProfileDescription(ref Guid clsid, ushort langid, ref Guid profile,
            [MarshalAs(UnmanagedType.BStr)] out string desc);
    }

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] static extern IntPtr GetKeyboardLayout(uint idThread);
    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    static extern int SHLoadIndirectString(string src, StringBuilder buf, uint cch, IntPtr reserved);

    /// <summary>前台窗口所属线程的 HKL（只能区分语言，区分不了具体输入法）。</summary>
    public static IntPtr ForegroundHkl()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) return IntPtr.Zero;
        var tid = GetWindowThreadProcessId(hwnd, out _);
        return GetKeyboardLayout(tid);
    }

    /// <summary>返回 (hr, 名称, 来源)。hr==0 且 name!=null 才算真正取到。</summary>
    public static (int hr, string? name, string? source) Query()
    {
        object? com = null;
        try
        {
            com = Activator.CreateInstance(Type.GetTypeFromCLSID(CLSID_TF_InputProcessorProfiles)!);
            var mgr = (ITfInputProcessorProfileMgr)com!;
            var cat = GUID_TFCAT_TIP_KEYBOARD;

            var hr = mgr.GetActiveProfile(ref cat, out var p);
            // S_FALSE(1) 表示没找到，不能当成功
            if (hr != 0 || p.dwProfileType == 0) return (hr, null, null);

            if (p.dwProfileType == 1)
            {
                var profiles = (ITfInputProcessorProfiles)com;
                var clsid = p.clsid;
                var guid = p.guidProfile;
                if (profiles.GetLanguageProfileDescription(ref clsid, p.langid, ref guid, out var desc) == 0
                    && !string.IsNullOrWhiteSpace(desc))
                    return (0, desc, "api");

                var reg = RegistryName(p.clsid, p.langid, p.guidProfile);
                return (0, reg ?? p.clsid.ToString("B"), "registry");
            }

            return (0, LangName(p.langid), "hkl-type");
        }
        catch (Exception ex)
        {
            return (ex.HResult, null, null);
        }
        finally
        {
            if (com != null) Marshal.FinalReleaseComObject(com);
        }
    }

    public static string? GetActiveName() => Query().name;

    /// <summary>
    /// 问“前台应用线程”：AttachThreadInput 到前台窗口线程后再查 TSF。
    /// TSF 的 profile 是 per-thread 的，直接查只能拿到本进程默认值；挂到前台线程才可能读到它当前用的输入法。
    /// </summary>
    public static (int hr, string? name, string? source) ForegroundQuery()
    {
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return Query();
        var tid = GetWindowThreadProcessId(fg, out _);
        var cur = GetCurrentThreadId();
        if (tid == 0 || tid == cur) return Query();
        if (!AttachThreadInput(cur, tid, true)) return Query();
        try
        {
            return Query();
        }
        finally
        {
            AttachThreadInput(cur, tid, false);
        }
    }

    [DllImport("user32.dll")]
    static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

    [DllImport("kernel32.dll")]
    static extern uint GetCurrentThreadId();

    static string LangName(ushort langid)
    {
        try { return new CultureInfo(langid).NativeName; } catch { return $"0x{langid:X4}"; }
    }

    /// <summary>从注册表读 TIP 显示名（可能是 "@dll,-123"，需要 SHLoadIndirectString）。</summary>
    static string? RegistryName(Guid clsid, ushort langid, Guid profile)
    {
        var sub = $@"SOFTWARE\Microsoft\CTF\TIP\{clsid.ToString("B").ToUpperInvariant()}" +
                  $@"\LanguageProfile\0x{langid:x8}\{profile.ToString("B").ToUpperInvariant()}";
        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            try
            {
                using var k = root.OpenSubKey(sub);
                if (k?.GetValue("Description") is string d && d.Length > 0)
                {
                    if (d.StartsWith("@"))
                    {
                        var sb = new StringBuilder(260);
                        if (SHLoadIndirectString(d, sb, (uint)sb.Capacity, IntPtr.Zero) == 0) return sb.ToString();
                    }
                    return d;
                }
            }
            catch { /* 换下一个根继续 */ }
        }
        return null;
    }

    /// <summary>诊断：在 UI 线程 / 新建 STA / 新建 MTA 三种环境各查一次，日志里看哪种随切换变化。</summary>
    public static void Probe(Action<string> log)
    {
        var hkl = ForegroundHkl();
        log($"[IME] foreground HKL=0x{hkl.ToInt64():X}");
        Dump("ui-thread", log);
        RunOn(ApartmentState.STA, "new-STA", log);
        RunOn(ApartmentState.MTA, "new-MTA", log);
    }

    static void Dump(string tag, Action<string> log)
    {
        var (hr, name, src) = Query();
        log($"[IME:{tag}] hr=0x{hr:X8} -> {(name ?? "NULL")} ({(src ?? "-")})");
    }

    static void RunOn(ApartmentState apt, string tag, Action<string> log)
    {
        var t = new Thread(() => Dump(tag, log)) { IsBackground = true };
        t.SetApartmentState(apt);
        t.Start();
        t.Join(2000);
    }
}
