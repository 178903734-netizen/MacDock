using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace MacDockPrototype;

/// <summary>
/// 输入法三件事，三条路各走各的：
///
///   1) 顶栏「中/英」徽标 —— 必须跨进程实时（前台可能是 Chrome/微信/VS Code）。
///      用 GetKeyboardLayout(前台线程) 拿 HKL 判语言；中/英模式用 IMM → 默认 IME 窗口 → langid 三级兜底。
///      以前只走 ImmGetContext，对 TSF 应用返回 0，徽标就一直冻结在旧值 —— 这就是"显示不正确"。
///
///   2) 输入法名字 —— 第三方输入法（微信/搜狗）是 TIP 文字服务，不在 HKL 列表里，只能走 TSF。
///      TSF 的 profile 是 per-thread 的，要 AttachThreadInput 到前台线程才读得到。
///      这条路开销大（COM 创建 + 挂线程），所以限频调用，不做高频轮询。
///
///   3) 切换输入法 —— 用 ITfInputProcessorProfileMgr::ActivateProfile(TF_IPPMF_FORSESSION)，
///      等价于 Win+Space 全局切换，能切到微信输入法这类 TIP；PostMessage(WM_INPUTLANGCHANGEREQUEST)
///      只对传统 HKL 布局有效，对 TIP 完全无效（以前点了没反应就是踩这个）。
///
/// 接口定义对照 msctf.h：
///   - ITfInputProcessorProfileMgr  IID 71C6E74C-0F28-11D8-A82A-00065B84435C，GetActiveProfile 是第 8 个方法
///   - IEnumTfInputProcessorProfiles IID 71C6E74D-0F28-11D8-A82A-00065B84435C
///   - TF_INPUTPROCESSORPROFILE 9 个字段（hklSubstitute / dwCaps 不能漏）
/// </summary>
internal static class ImeProfiles
{
    static readonly Guid CLSID_TF_InputProcessorProfiles = new("33C53A50-F456-4884-B049-85FD643ECFED");
    static readonly Guid GUID_TFCAT_TIP_KEYBOARD = new("34745C63-B2F0-4784-8B67-5E12C8701A31");

    /// <summary>
    /// 是否允许给 IME 窗口发 WM_IME_CONTROL 读中英模式。
    /// 万一还听到"叮"声或输入卡顿，设环境变量 MACDOCK_NO_IME_MSG=1 启动就能立刻排除这条路
    /// （徽标会退回按 HKL 语言显示：中文输入法=中、英文键盘=英，Shift 切中英时不动）。
    /// </summary>
    static readonly bool AllowImeMessage =
        Environment.GetEnvironmentVariable("MACDOCK_NO_IME_MSG") != "1";

    const uint TF_PROFILETYPE_INPUTPROCESSOR = 1;
    const uint TF_PROFILETYPE_KEYBOARDLAYOUT = 2;
    const uint TF_IPPMF_FORSESSION = 0x20000000;
    const uint TF_IPPMF_DONTCARECURRENTINPUTLANGUAGE = 0x0004;

    /// <summary>一个输入法条目（面板列表 + 顶栏显示用）。</summary>
    public sealed class ImeInfo
    {
        public string Name = "";
        public ushort LangId;
        public uint ProfileType;
        public Guid Clsid;
        public Guid GuidProfile;
        public IntPtr Hkl;
        /// <summary>用户启用列表里的顺序号（越小越靠前），只在 Enumerate 内部排序用。</summary>
        public int Order = 999;
        /// <summary>TSF 登记的图标来源：dll/exe 路径 + 资源序号（传统键盘布局没有，为 null）。</summary>
        public string? IconFile;
        public int IconIndex = -1;

        public bool IsTip => ProfileType == TF_PROFILETYPE_INPUTPROCESSOR;
        public bool IsChinese => IsChineseLang(LangId);
        public string Badge => IsChinese ? "中" : "英";
    }

    /// <summary>前台输入法的实时轻量状态（无 COM，可高频读）。</summary>
    public struct LiveState
    {
        public IntPtr Hkl;
        public ushort LangId;
        public bool IsChineseLang;
        /// <summary>true=中文模式 false=英文模式 null=读不到。</summary>
        public bool? ChineseMode;
        /// <summary>中文/英文的语言名，如「中文(简体)」「英语(美国)」。</summary>
        public string LangName;
        /// <summary>从 Keyboard Layouts 注册表查到的布局名，第三方 TIP 通常查不到。</summary>
        public string? LayoutName;
    }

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
        [PreserveSig] int ActivateProfile(uint dwProfileType, ushort langid, ref Guid rclsid, ref Guid guidProfile,
            IntPtr hkl, uint dwFlags);
        [PreserveSig] int DeactivateProfile(uint dwProfileType, ushort langid, ref Guid rclsid, ref Guid guidProfile,
            IntPtr hkl, uint dwFlags);
        [PreserveSig] int GetProfile(uint dwProfileType, ushort langid, ref Guid rclsid, ref Guid guidProfile,
            IntPtr hkl, out TF_INPUTPROCESSORPROFILE profile);
        [PreserveSig] int EnumProfiles(ushort langid, out IEnumTfInputProcessorProfiles? ppEnum);
        [PreserveSig] int ReleaseInputProcessor(ref Guid rclsid, uint dwFlags);
        [PreserveSig] int RegisterProfile(ref Guid rclsid, ushort langid, ref Guid guidProfile,
            [MarshalAs(UnmanagedType.LPWStr)] string pchDesc, uint cchDesc,
            [MarshalAs(UnmanagedType.LPWStr)] string pchIconFile, uint cchFile, uint uIconIndex,
            IntPtr hklSubstitute, uint dwPreferredLayout, uint dwFlags);
        [PreserveSig] int UnregisterProfile(ref Guid rclsid, ushort langid, ref Guid guidProfile, uint dwFlags);
        [PreserveSig] int GetActiveProfile(ref Guid catid, out TF_INPUTPROCESSORPROFILE profile);
    }

    [ComImport, Guid("71C6E74D-0F28-11D8-A82A-00065B84435C"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IEnumTfInputProcessorProfiles
    {
        [PreserveSig] int Clone(out IntPtr ppEnum);
        [PreserveSig] int Next(uint ulCount, IntPtr pProfile, out uint pcFetch);
        [PreserveSig] int Reset();
        [PreserveSig] int Skip(uint ulCount);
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

    // ================= 1) 顶栏实时状态（无 COM，可 200~400ms 高频读） =================

    public static LiveState ReadForeground(IntPtr hwnd = default)
    {
        var st = new LiveState { LangName = "", LayoutName = null };
        var fg = hwnd;
        if (fg == IntPtr.Zero)
        {
            try { fg = GetForegroundWindow(); } catch { return st; }
        }
        if (fg == IntPtr.Zero) return st;

        var tid = GetWindowThreadProcessId(fg, out _);
        if (tid != 0) st.Hkl = GetKeyboardLayout(tid);
        st.LangId = (ushort)(st.Hkl.ToInt64() & 0xFFFF);
        st.IsChineseLang = IsChineseLang(st.LangId);
        st.LangName = LangName(st.LangId);
        st.LayoutName = LayoutNameFromRegistry(st.Hkl);
        st.ChineseMode = ReadChineseMode(fg, st.Hkl);
        return st;
    }

    // 中英模式的读法是这两天"叮"声和输入卡顿的嫌疑点，所以加了缓存：
    // 同一前台窗口 + 同一 HKL 时 400ms 内复用上次结果，不再反复去戳输入法。
    static IntPtr _modeFg;
    static IntPtr _modeHkl;
    static bool? _modeValue;
    static long _modeTick;

    static bool? ReadChineseMode(IntPtr hwnd, IntPtr hkl)
    {
        var now = Environment.TickCount64;
        if (hwnd == _modeFg && hkl == _modeHkl && now - _modeTick < 400)
            return _modeValue;

        var mode = ReadChineseModeCore(hwnd);
        _modeFg = hwnd;
        _modeHkl = hkl;
        _modeValue = mode;
        _modeTick = now;
        return mode;
    }

    /// <summary>
    /// 中/英模式两路：
    ///   a) ImmGetContext + ImmGetConversionStatus（传统 IME 应用，纯查询无副作用）
    ///   b) 只问「真正的 IME 窗口」SendMessageTimeout(WM_IME_CONTROL, IMC_GETCONVERSIONMODE)
    ///
    /// 这里刻意不给普通应用窗口发 WM_IME_CONTROL 了：拿到 IME 窗口句柄失败时退回去发，
    /// 普通窗口不认识这条消息，轻则无效重则回一声"叮"，250ms 一次就变成"老是响"。
    /// 所以拿不到就返回 null，让调用方退回 langid 判断。
    /// </summary>
    static bool? ReadChineseModeCore(IntPtr hwnd)
    {
        var himc = ImmGetContext(hwnd);
        if (himc != IntPtr.Zero)
        {
            try
            {
                if (ImmGetConversionStatus(himc, out var conv, out _))
                    return (conv & IME_CMODE_NATIVE) != 0;
            }
            finally { ImmReleaseContext(hwnd, himc); }
        }

        var imeWnd = ImmGetDefaultIMEWnd(hwnd);
        if (imeWnd == IntPtr.Zero || !AllowImeMessage) return null;   // 没有 IME 窗口就到此为止，别乱发消息

        // 跨进程 SendMessage 必须设超时：对方线程卡住时不能把菜单栏一起拖死
        if (SendMessageTimeout(imeWnd, WM_IME_CONTROL, IMC_GETCONVERSIONMODE, IntPtr.Zero,
                SMTO_ABORTIFHUNG | SMTO_BLOCK, 40, out var r) != IntPtr.Zero)
            return (r.ToInt64() & IME_CMODE_NATIVE) != 0;

        return null;
    }

    /// <summary>
    /// 切换输入法后必须立刻回读真实状态，这里把 400ms 微缓存清掉。
    /// 不清的话：切换前后前台窗口和 HKL 都没变（TIP 之间共用同一个 HKL），缓存键完全命中，
    /// 回读拿到的还是切换前的值 —— 乐观更新被旧值盖回去，看着就是"点了没变"。
    /// </summary>
    public static void InvalidateLiveCache()
    {
        _modeFg = IntPtr.Zero;
        _modeHkl = IntPtr.Zero;
        _modeValue = null;
        _modeTick = 0;
    }

    /// <summary>中文语言判断按 primary language id（低 10 位）走，0804/0404/0C04/1004 都算。</summary>
    public static bool IsChineseLang(ushort langid) => (langid & 0x3FF) == 0x04;

    // ================= 中/英模式：两路一起读 =================
    //
    // 实测（probe/ImeProbe，2026-11-30，微信输入法 + 微软拼音）：
    //   微软拼音：切英文 → IMC_GETCONVERSIONMODE 从 0x401 变 0x0，OPENSTATUS 恒 1
    //   微信输入法：CONVERSIONMODE 恒 0x401，切英文只有 IMC_GETOPENSTATUS 从 1 变 0
    // 所以「中文模式 = 原生位(IME_CMODE_NATIVE) 开着 且 输入法没被关掉(OPENSTATUS != 0)」，
    // 两路都问才同时覆盖这两个输入法。只读任意一路，必然有一个输入法的 Shift 切换看不出来。
    //
    // 目标窗口要用「真正有焦点的那个控件」：从 GetGUIThreadInfo 里取 hwndFocus。
    // Chrome 这类进程顶层窗口的 ImmGetDefaultIMEWnd 是另一个进程的 IME 窗口，
    // 用焦点控件去问才拿到自己那份状态（实测 conv=0x1 与 0x401 两路结果不同）。
    public static bool? QueryChineseMode(IntPtr focusOrTopWnd)
    {
        if (focusOrTopWnd == IntPtr.Zero) return null;
        var imeWnd = ImmGetDefaultIMEWnd(focusOrTopWnd);
        if (imeWnd == IntPtr.Zero) imeWnd = focusOrTopWnd;

        var conv = SendIme(imeWnd, IMC_GETCONVERSIONMODE);
        var open = SendIme(imeWnd, IMC_GETOPENSTATUS);
        if (conv == null && open == null) return null;

        // 有一路读不到就只信另一路，别把"读不到"当成英文
        if (conv == null) return open != 0;
        if (open == null) return (conv.Value & IME_CMODE_NATIVE) != 0;
        return (conv.Value & IME_CMODE_NATIVE) != 0 && open.Value != 0;
    }

    static int? SendIme(IntPtr imeWnd, IntPtr cmd)
    {
        if (!AllowImeMessage) return null;
        // 跨进程 SendMessage 必须设超时：对方线程卡住时不能把菜单栏一起拖死
        if (SendMessageTimeout(imeWnd, WM_IME_CONTROL, cmd, IntPtr.Zero,
                SMTO_ABORTIFHUNG | SMTO_BLOCK, 40, out var r) == IntPtr.Zero) return null;
        return (int)r.ToInt64();
    }

    /// <summary>窗口所属线程里真正拿着键盘焦点的控件（找不到就返回顶层窗口）。</summary>
    public static IntPtr FocusControlOf(IntPtr topWnd)
    {
        if (topWnd == IntPtr.Zero) return IntPtr.Zero;
        var tid = GetWindowThreadProcessId(topWnd, out _);
        if (tid == 0) return topWnd;
        var gi = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        if (GetGUIThreadInfo(tid, ref gi))
        {
            if (gi.hwndFocus != IntPtr.Zero) return gi.hwndFocus;
            if (gi.hwndActive != IntPtr.Zero) return gi.hwndActive;
        }
        return topWnd;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct GUITHREADINFO
    {
        public int cbSize;
        public int flags;
        public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public RECT rcCaret;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    const IntPtr IMC_GETOPENSTATUS = (IntPtr)0x0005;

    [DllImport("user32.dll")]
    static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO info);

    /// <summary>Keyboard Layouts 注册表里的布局名；第三方 TIP 不注册自己的 HKL，多数查不到。</summary>
    static string? LayoutNameFromRegistry(IntPtr hkl)
    {
        if (hkl == IntPtr.Zero) return null;
        var id = ((uint)hkl.ToInt64()) & 0xFFFF;
        if (id == 0) return null;
        var sub = $@"SYSTEM\CurrentControlSet\Control\Keyboard Layouts\{id:x8}";
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(sub);
            var text = k?.GetValue("Layout Text") as string;
            if (string.IsNullOrEmpty(text)) return null;
            if (!text.StartsWith("@")) return text;
            var sb = new StringBuilder(260);
            if (SHLoadIndirectString(text, sb, (uint)sb.Capacity, IntPtr.Zero) == 0) return sb.ToString();
        }
        catch { }
        return null;
    }

    // ================= 2) 枚举输入法（面板列表用，低频） =================

    /// <summary>枚举所有已安装输入法。TIP（微信输入法/微软拼音）和传统布局都在里面。</summary>
    public static List<ImeInfo> Enumerate()
    {
        var list = new List<ImeInfo>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        object? com = null;
        IntPtr buf = IntPtr.Zero;
        IEnumTfInputProcessorProfiles? en = null;
        try
        {
            com = Activator.CreateInstance(Type.GetTypeFromCLSID(CLSID_TF_InputProcessorProfiles)!);
            var mgr = (ITfInputProcessorProfileMgr)com!;
            var profiles = (ITfInputProcessorProfiles)com!;
            if (mgr.EnumProfiles(0, out en) != 0 || en == null) return list;

            var size = Marshal.SizeOf<TF_INPUTPROCESSORPROFILE>();
            const int batch = 8;
            buf = Marshal.AllocHGlobal(size * batch);

            for (var guard = 0; guard < 8; guard++)
            {
                if (en.Next(batch, buf, out var got) != 0 || got == 0) break;
                for (var i = 0; i < got; i++)
                {
                    var p = Marshal.PtrToStructure<TF_INPUTPROCESSORPROFILE>(buf + i * size);
                    if (p.dwProfileType == 0) continue;

                    var name = p.dwProfileType == TF_PROFILETYPE_INPUTPROCESSOR
                        ? TipName(profiles, p)
                        : LayoutNameFromRegistry(p.hkl) ?? LangName(p.langid);
                    if (string.IsNullOrWhiteSpace(name)) continue;

                    // TIP 在注册表里登记了自己的图标（微信输入法 → wetype_tip.dll、微软拼音 → ResourceDll.dll），
                    // 传统键盘布局没有图标，留空由顶栏回退成字形。
                    var icon = p.dwProfileType == TF_PROFILETYPE_INPUTPROCESSOR
                        ? IconFromRegistry(p.clsid, p.langid, p.guidProfile)
                        : (file: (string?)null, index: -1);

                    // 同一输入法可能占多个 langid 条目，按「类型+名字」去重
                    if (!seen.Add(((int)p.dwProfileType) + "|" + name)) continue;

                    list.Add(new ImeInfo
                    {
                        Name = name!,
                        LangId = p.langid,
                        ProfileType = p.dwProfileType,
                        Clsid = p.clsid,
                        GuidProfile = p.guidProfile,
                        Hkl = p.hkl,
                        IconFile = icon.file,
                        IconIndex = icon.index,
                    });
                }
                if (got < batch) break;
            }
        }
        catch { /* 读不到就给空列表，面板显示兜底项 */ }
        finally
        {
            if (buf != IntPtr.Zero) Marshal.FreeHGlobal(buf);
            if (en != null) { try { Marshal.FinalReleaseComObject(en); } catch { } }
            if (com != null) { try { Marshal.FinalReleaseComObject(com); } catch { } }
        }

        // TSF 会把系统预装但用户没启用的几十个语音输入法全列出来（本机 30 个），
        // 用 Windows 设置里那份"已启用"清单过滤 + 按用户顺序排。
        var enabled = EnabledProfiles();
        if (enabled.Count > 0)
        {
            var picked = new List<ImeInfo>();
            foreach (var x in list)
            {
                if (enabled.TryGetValue(ProfileKey(x.Clsid, x.GuidProfile), out var order))
                {
                    x.Order = order;
                    picked.Add(x);
                }
            }
            if (picked.Count > 0)
            {
                picked.Sort((a, b) => a.Order.CompareTo(b.Order));
                return picked;
            }
        }

        // 中文输入法排前面，和系统输入法列表一致
        list.Sort((a, b) =>
        {
            var c = b.IsChinese.CompareTo(a.IsChinese);
            return c != 0 ? c : string.Compare(a.Name, b.Name, StringComparison.CurrentCulture);
        });
        return list;
    }

    static string ProfileKey(Guid clsid, Guid profile) => clsid.ToString("N") + "|" + profile.ToString("N");

    /// <summary>
    /// 用户真正启用的输入法。注册表里长这样（值 = 顺序号）：
    ///   HKCU\Control Panel\International\User Profile\zh-Hans-CN
    ///     "0804:{CLSID}{GUIDPROFILE}" = 1        → 微信输入法
    ///     "0804:{CLSID}{GUIDPROFILE}" = 2        → 微软拼音
    /// </summary>
    static Dictionary<string, int> EnabledProfiles()
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(@"Control Panel\International\User Profile");
            if (root == null) return map;
            foreach (var lang in root.GetSubKeyNames())
            {
                try
                {
                    using var k = root.OpenSubKey(lang);
                    if (k == null) continue;
                    foreach (var name in k.GetValueNames())
                    {
                        // 形如 "0804:{CLSID}{GUIDPROFILE}"，去掉花括号和连字符后正好 64 个 hex
                        if (name.Length < 70 || name[4] != ':') continue;
                        var raw = name[5..].Replace("{", "").Replace("}", "").Replace("-", "");
                        if (raw.Length < 64) continue;

                        var order = 999;
                        try
                        {
                            var v = k.GetValue(name);
                            if (v is int i) order = i;
                            else if (v is string s && int.TryParse(s, out var n)) order = n;
                        }
                        catch { }

                        map[raw[..32] + "|" + raw.Substring(32, 32)] = order;
                    }
                }
                catch { /* 单个语言分支坏掉不影响其它 */ }
            }
        }
        catch { }
        return map;
    }

    static string TipName(ITfInputProcessorProfiles profiles, TF_INPUTPROCESSORPROFILE p)
    {
        try
        {
            var clsid = p.clsid;
            var guid = p.guidProfile;
            if (profiles.GetLanguageProfileDescription(ref clsid, p.langid, ref guid, out var desc) == 0
                && !string.IsNullOrWhiteSpace(desc))
                return desc;
        }
        catch { }
        return RegistryName(p.clsid, p.langid, p.guidProfile) ?? p.clsid.ToString("B");
    }

    // ================= 3) 切换输入法（全局，等价 Win+Space） =================

    /// <summary>
    /// 全局切到指定输入法。TF_IPPMF_FORSESSION 让切换对整个登录会话生效，
    /// 所以不用管"点面板之前前台是哪个窗口"。失败再退回不带 FORSESSION 的进程内切换。
    /// </summary>
    public static (bool ok, string how) Activate(ImeInfo p)
    {
        object? com = null;
        try
        {
            com = Activator.CreateInstance(Type.GetTypeFromCLSID(CLSID_TF_InputProcessorProfiles)!);
            var mgr = (ITfInputProcessorProfileMgr)com!;
            var clsid = p.Clsid;
            var guid = p.GuidProfile;
            var hkl = p.ProfileType == TF_PROFILETYPE_KEYBOARDLAYOUT ? p.Hkl : IntPtr.Zero;

            var hr = mgr.ActivateProfile(p.ProfileType,
                p.LangId, ref clsid, ref guid, hkl,
                TF_IPPMF_FORSESSION | TF_IPPMF_DONTCARECURRENTINPUTLANGUAGE);
            if (hr == 0) return (true, "session");

            hr = mgr.ActivateProfile(p.ProfileType, p.LangId, ref clsid, ref guid, hkl,
                TF_IPPMF_DONTCARECURRENTINPUTLANGUAGE);
            if (hr == 0) return (true, "process");

            return (false, $"hr=0x{hr:X8}");
        }
        catch (Exception ex)
        {
            return (false, $"0x{ex.HResult:X8}");
        }
        finally
        {
            if (com != null) { try { Marshal.FinalReleaseComObject(com); } catch { } }
        }
    }

    // ================= TSF 读「当前进程」活跃输入法名（限频调用） =================

    /// <summary>当前活跃输入法的完整信息（名字 + 图标来源）。Hr==0 且 Name!=null 才算真正取到。</summary>
    public struct ActiveProfile
    {
        public int Hr;
        public string? Name;
        public string? Source;
        /// <summary>这份 profile 的语言 ID（0x0804 = 中文输入法）。拿不到用户窗口时靠它判中/英。</summary>
        public ushort LangId;
        /// <summary>顶栏画图标用：dll/exe 路径 + 资源序号；传统布局或读取失败为 null / -1。</summary>
        public string? IconFile;
        public int IconIndex;
    }

    public static ActiveProfile Query()
    {
        object? com = null;
        try
        {
            com = Activator.CreateInstance(Type.GetTypeFromCLSID(CLSID_TF_InputProcessorProfiles)!);
            var mgr = (ITfInputProcessorProfileMgr)com!;
            var cat = GUID_TFCAT_TIP_KEYBOARD;

            var hr = mgr.GetActiveProfile(ref cat, out var p);
            // S_FALSE(1) 表示没找到，不能当成功
            if (hr != 0 || p.dwProfileType == 0) return new ActiveProfile { Hr = hr };

            if (p.dwProfileType == TF_PROFILETYPE_INPUTPROCESSOR)
            {
                var profiles = (ITfInputProcessorProfiles)com!;
                var clsid = p.clsid;
                var guid = p.guidProfile;
                var icon = IconFromRegistry(p.clsid, p.langid, p.guidProfile);
                if (profiles.GetLanguageProfileDescription(ref clsid, p.langid, ref guid, out var desc) == 0
                    && !string.IsNullOrWhiteSpace(desc))
                    return new ActiveProfile
                    {
                        Name = desc, Source = "api", LangId = p.langid,
                        IconFile = icon.file, IconIndex = icon.index,
                    };

                var reg = RegistryName(p.clsid, p.langid, p.guidProfile);
                return new ActiveProfile
                {
                    Name = reg ?? p.clsid.ToString("B"),
                    Source = "registry",
                    LangId = p.langid,
                    IconFile = icon.file,
                    IconIndex = icon.index,
                };
            }

            return new ActiveProfile
            {
                Name = LayoutNameFromRegistry(p.hkl) ?? LangName(p.langid),
                Source = "hkl-type",
                LangId = p.langid,
                IconIndex = -1,
            };
        }
        catch (Exception ex)
        {
            return new ActiveProfile { Hr = ex.HResult, IconIndex = -1 };
        }
        finally
        {
            if (com != null) { try { Marshal.FinalReleaseComObject(com); } catch { } }
        }
    }

    /// <summary>
    /// 读当前输入法名。
    ///
    /// 以前这里是 AttachThreadInput 到前台线程再查 TSF。对照实验（同一秒内 attach / 不 attach
    /// 各读一次，再切输入法重复）证明两者结果完全一致 —— attach 一点用没有。
    /// 但它会把本进程和前台的输入队列合并，前台正在打字时容易把输入法上下文搅乱，
    /// 表现就是"突然打不出字"，所以直接去掉。
    /// </summary>
    public static ActiveProfile ForegroundQuery() => Query();

    public static string? GetActiveName() => Query().Name;

    // ================= 名字来源 =================

    static string LangName(ushort langid)
    {
        try { return new CultureInfo(langid).NativeName; } catch { return $"0x{langid:X4}"; }
    }

    static string TipProfileKey(Guid clsid, ushort langid, Guid profile) =>
        $@"SOFTWARE\Microsoft\CTF\TIP\{clsid.ToString("B").ToUpperInvariant()}" +
        $@"\LanguageProfile\0x{langid:x8}\{profile.ToString("B").ToUpperInvariant()}";

    /// <summary>
    /// 读 TIP 在注册表里登记的图标：IconFile 是 dll/exe 路径，IconIndex 是资源序号。
    /// 实测本机：微信输入法 → C:\Windows\system32\wetype_tip.dll 0，微软拼音 → ResourceDll.dll 0。
    /// </summary>
    static (string? file, int index) IconFromRegistry(Guid clsid, ushort langid, Guid profile)
    {
        // 顶栏 250ms 就要读一次名字/图标，注册表 IO 不能每次都做；同一 profile 的结果不会变。
        // 现在 Query() 会在后台线程上跑，这里必须加锁：Dictionary 并发写会直接崩。
        var key = $"{clsid:N}|{langid:X4}|{profile:N}";
        lock (_iconCache)
        {
            if (_iconCache.TryGetValue(key, out var hit)) return hit;
        }
        var v = IconFromRegistryCore(clsid, langid, profile);
        lock (_iconCache) _iconCache[key] = v;
        return v;
    }

    static readonly Dictionary<string, (string? file, int index)> _iconCache = new(StringComparer.OrdinalIgnoreCase);

    static (string? file, int index) IconFromRegistryCore(Guid clsid, ushort langid, Guid profile)
    {
        var sub = TipProfileKey(clsid, langid, profile);
        foreach (var root in new[] { Registry.LocalMachine, Registry.CurrentUser })
        {
            try
            {
                using var k = root.OpenSubKey(sub);
                if (k?.GetValue("IconFile") is not string file || file.Length == 0) continue;
                var idx = 0;
                switch (k.GetValue("IconIndex"))
                {
                    case int i: idx = i; break;
                    case string s when int.TryParse(s, out var n): idx = n; break;
                }
                return (file, idx);
            }
            catch { /* 换下一个根继续 */ }
        }
        return (null, -1);
    }

    /// <summary>从注册表读 TIP 显示名（可能是 "@dll,-123"，需要 SHLoadIndirectString）。</summary>
    static string? RegistryName(Guid clsid, ushort langid, Guid profile)
    {
        var sub = TipProfileKey(clsid, langid, profile);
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

    // ================= 诊断（启动时打一次，日志里看哪一路有效） =================

    /// <summary>
    /// 「打开文本框开始输入后，切换输入法顶栏不跟随」的对照诊断（--ime-test [秒数]）。
    /// 每秒同时打印三路读数：
    ///   plain    = 本进程线程直接读 TSF GetActiveProfile（顶栏现在用的是这条）
    ///   attached = AttachThreadInput 到前台线程后再读（读同一时刻的前台真实 profile）
    ///   hkl/lang/mode = 前台窗口线程的键盘布局与中英模式
    /// 切一次输入法，看哪一路跟着变，就能确定是"读数路径读不到"还是"根本没有切换信号"。
    /// </summary>
    public static void DiagLoop(int seconds, Action<string> log)
    {
        var self = GetCurrentThreadId();
        log($"[IME-T] start self={self} seconds={seconds}");
        for (var i = 0; i < seconds; i++)
        {
            var fg = GetForegroundWindow();
            var tid = fg != IntPtr.Zero ? GetWindowThreadProcessId(fg, out _) : 0;
            var st = ReadForeground(fg);
            var plain = Query();

            var attached = "skip";
            if (tid != 0 && tid != self && AttachThreadInput(self, tid, true))
            {
                try
                {
                    var a = Query();
                    attached = $"{(a.Name ?? "NULL")}(0x{a.LangId:X4})";
                }
                finally { AttachThreadInput(self, tid, false); }
            }

            log($"[IME-T] #{i} fg=0x{fg.ToInt64():X} tid={tid} hkl=0x{st.Hkl.ToInt64():X} lang=0x{st.LangId:X4} " +
                $"mode={(st.ChineseMode.HasValue ? (st.ChineseMode.Value ? "中" : "英") : "-")} " +
                $"| plain={(plain.Name ?? "NULL")}(0x{plain.LangId:X4}) attached={attached}");
            Thread.Sleep(1000);
        }
        log("[IME-T] end");
    }

    public static void Probe(Action<string> log)
    {
        try
        {
            var st = ReadForeground();
            log($"[IME] fg HKL=0x{st.Hkl.ToInt64():X} lang=0x{st.LangId:X4} mode={(st.ChineseMode.HasValue ? (st.ChineseMode.Value ? "中" : "英") : "null")} layout={st.LayoutName ?? "-"}");
            var fgq = ForegroundQuery();
            log($"[IME] tsf hr=0x{fgq.Hr:X8} -> {fgq.Name ?? "NULL"} ({fgq.Source ?? "-"}) " +
                $"icon={(fgq.IconFile ?? "-")}#{fgq.IconIndex}");

            var all = Enumerate();
            log($"[IME] enum count={all.Count} :: {string.Join(" / ", all.ConvertAll(x => x.Name + (x.IsChinese ? "(中)" : "(英)")))}");
        }
        catch (Exception ex)
        {
            log($"[IME] probe failed 0x{ex.HResult:X8}");
        }
    }

    // ================= P/Invoke =================

    const uint WM_NULL = 0x0000;
    const uint WM_IME_CONTROL = 0x0283;
    const IntPtr IMC_GETCONVERSIONMODE = (IntPtr)0x0001;
    const int IME_CMODE_NATIVE = 0x0001;
    const uint SMTO_ABORTIFHUNG = 0x0002;
    const uint SMTO_BLOCK = 0x0001;

    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll")] static extern IntPtr GetKeyboardLayout(uint idThread);
    [DllImport("user32.dll")] static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeout, out IntPtr result);

    [DllImport("imm32.dll")] static extern IntPtr ImmGetContext(IntPtr hWnd);
    [DllImport("imm32.dll")] static extern bool ImmReleaseContext(IntPtr hWnd, IntPtr hIMC);
    [DllImport("imm32.dll")] static extern bool ImmGetConversionStatus(IntPtr hIMC, out int conversion, out int sentence);
    [DllImport("imm32.dll")] static extern IntPtr ImmGetDefaultIMEWnd(IntPtr hWnd);

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    static extern int SHLoadIndirectString(string src, StringBuilder buf, uint cch, IntPtr reserved);
}
