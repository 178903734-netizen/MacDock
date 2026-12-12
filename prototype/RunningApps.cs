using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MacDockPrototype;

/// <summary>
/// python 脚本应用的身份 + 启动方式（怎么认出来的见 ScriptHost）。几个脚本共用一个 pythonw.exe，
/// 所以这类应用按脚本文件认：<see cref="AppWindow.ExePath"/> 是脚本路径而不是 exe，真正的启动命令在这里。
/// </summary>
internal sealed record ScriptLaunch(string Path, string Exe, string Args, string? WorkDir);

/// <summary>
/// 一个应用窗口。<see cref="ExePath"/> 是这个应用的**身份路径**：普通应用就是进程 exe；
/// python 脚本应用是脚本文件的绝对路径（此时 <paramref name="Script"/> 非 null）。
/// Dock 里所有"这个窗口属于哪个条目"的比较都拿它比，所以脚本应用天然各是各的条目。
/// </summary>
/// <param name="Script">非 null = python 脚本应用。</param>
internal sealed record AppWindow(IntPtr Hwnd, string ExePath, string Title, bool Minimized, ScriptLaunch? Script = null);

/// <summary>枚举"任务栏里会出现"的顶层窗口，按可执行文件归组，并负责激活/还原/抓图。</summary>
internal static class RunningApps
{
    private static readonly string[] SkipClasses =
    {
        "Progman", "WorkerW", "Shell_TrayWnd", "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow", "IME", "MSCTFIME UI", "ForegroundStaging",
        "ApplicationManager_DesktopShellWindow", "MultitaskingViewFrame",
        "XamlExplorerHostIslandWindow", "Windows.Internal.Shell.TabProxyWindow",
        // 第三方输入法的候选窗/状态窗类名（CiceroUIWndFrame 是 TSF 输入法窗口）
        "CiceroUIWndFrame", "SogouInputUI", "SogouPY", "SoPY_Status", "SoPY_Comp",
        "QQPinyinUI", "QQPinyinStatus", "BaiduIME", "WeChatInputUI",
        // shell 辅助窗：桌面图标的提示气泡、右键菜单、拖拽影像、任务栏缩略图 —— 都不是"应用"。
        // 12-07 实锤：tooltips_class32 的气窗 269x89，过得了下面"面积<40000 且宽<200"的小窗过滤
        // （宽 269），没开文件夹窗口时它就是 explorer 组的最高分 → 台前调度把它当应用接管、
        // 停到屏幕外，缩略图列里多一张点不出内容的白卡（停靠探针 + fly.log 定位）。
        "tooltips_class32", "SysDragImage", "#32768", "TaskListThumbnailWnd"
    };

    /// <summary>
    /// explorer.exe 里允许当"应用"的窗口类：文件窗口（CabinetWClass/ExploreWClass）、UWP 宿主
    /// （ApplicationFrameWindow）。这个进程里还有一堆 shell 辅助窗（提示气泡、菜单、托盘飞出页……），
    /// 其中带标题/够大的能骗过面积过滤；没开文件夹窗口时它就是最高分 → 台前调度把它当应用接管，
    /// 缩略图列多一张点不出内容的白卡（12-07 停靠探针实锤 tooltips_class32 269x89）。类名黑名单
    /// 抓不全（ATL:xxx、ForegroundStaging 等都在这个进程里），explorer 反向用白名单。
    /// </summary>
    private static readonly HashSet<string> ExplorerAppClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "CabinetWClass", "ExploreWClass", "ApplicationFrameWindow"
    };

    /// <summary>explorer.exe 的窗口只有白名单里的类才算"应用"；别的进程不受限。</summary>
    private static bool IsShellAppWindow(string path, string clsName) =>
        !path.EndsWith("\\explorer.exe", StringComparison.OrdinalIgnoreCase) ||
        ExplorerAppClasses.Contains(clsName);

    /// <summary>
    /// 不进 Dock 的进程：输入法（候选/状态窗）+ 常驻后台工具。
    /// 输入法弹候选窗会被当"应用"塞进 Dock；后台工具（如 Ruiss 跨屏键鼠：
    /// 它的全屏护盾窗 RuissShieldWindow 切屏瞬间短暂可见，面积 2.7M + 带标题，
    /// 骗过面积过滤，Dock 和台前调度缩略图里就会冒出来，12-06 实测探针）整进程不收。
    /// </summary>
    private static readonly HashSet<string> SkipProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        // 后台工具（整进程过滤：护盾/边缘热区/托盘窗都不是"应用"）
        "ruiss",
        // 微信输入法（WeType）
        "wetype_renderer", "wetype_server", "wetype_service", "wetype_update", "WeType", "WeChatIME",
        "SogouInput", "SGTool", "SogouImeBroker", "SogouCloud",
        "QQPinyin", "QQPinyinDaemon", "QQPinyinInstall", "QQPinyinUpdate",
        "BaiduPinyin", "BaiduIME", "BaiduImeBroker",
        "WeChatInput", "WeChatAppEx",
        "WeaselServer", "WeaselDeployer", "rime", "fcitx",
        "ChsIME", "InputMethodHost", "TextInputHost", "XunfeiIME", "iFlyInput",
        "logioptionsplus_agent",
    };

    /// <summary>
    /// 通用输入法判定：不枚举具体产品，按进程名前缀 + 安装路径特征识别。
    /// 覆盖微信输入法(wetype)、搜狗、QQ拼音、百度、小狼毫/Weasel、Rime、ChsIME、讯飞等。
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex InputMethodName =
        new(@"^(wetype|sogou|qqpinyin|baidu|wechatime|wechatinput|weasel|rime|fcitx|chsime|textinput|inputmethod|xunfei|ifly)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Compiled);

    private static bool IsInputMethodProcess(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrEmpty(name)) return false;
        if (InputMethodName.IsMatch(name)) return true;
        if (SkipProcesses.Contains(name)) return true;
        return path.Contains(@"\Tencent\WeType\", StringComparison.OrdinalIgnoreCase)
            || path.Contains(@"SogouInput", StringComparison.OrdinalIgnoreCase)
            || path.Contains(@"\Baidu\BaiduPinyin", StringComparison.OrdinalIgnoreCase)
            || path.Contains(@"Microsoft Shared\IME", StringComparison.OrdinalIgnoreCase)
            || path.Contains(@"\Rime\", StringComparison.OrdinalIgnoreCase);
    }

    // ---------------- 不是"应用窗口"的顶层窗（统一入口，所有 EnumWindows 都得过这一关） ----------------
    //
    // 12-11 用户反馈：在群发管理（WinForms + WebView2 套壳）里点开"发送给"下拉菜单，
    // Dock 里立刻多出一个叫 msedgewebview2 的图标，点它直接跳到缩略图、点不开。
    // 探针实测（.probe-webview-popup）：下拉菜单是 msedgewebview2.exe 进程里的一个顶层窗
    //   cls=Chrome_WidgetWin_1 title="" owner=<群发管理主窗 hwnd> rect=131x111
    //   style=0x96000000(WS_POPUP|WS_VISIBLE) ex=0x08200000(WS_EX_NOACTIVATE…)
    // 也就是说：它是**宿主应用主窗口的 owned popup**，但 exe 路径跟宿主不同，
    // 于是被当成"另一个应用"成组进 Dock（名字直接取进程名），点它激活的是一扇不可激活的
    // popup —— 表现就是"跳缩略图、点不开"。
    //
    // 两条规则，缺一不可：
    //   ① 整进程不收 WebView2 浏览器进程：它自己的顶层窗全是宿主网页里的弹出层（<select> 下拉、
    //      右键菜单、日期选择器、提示气泡），从不是"应用"；宿主应用的窗口在宿主进程里
    //      （群发管理.exe 的 WinForms 主窗），所以整进程过滤不会把套壳应用本身弄丢。
    //   ② 任何进程的 owned + NOACTIVATE + WS_POPUP 顶层窗都不算窗口：菜单/下拉/气泡的通用特征。
    //      真窗口和真对话框不会是 NOACTIVATE（那样用户没法点进去操作），所以不会误伤；
    //      Electron / Chromium 的应用主窗是普通顶层窗（不 owned、可激活），照旧收。

    /// <summary>WebView2 的浏览器/渲染进程名（不区分大小写比较，不含 .exe）。</summary>
    private static readonly HashSet<string> WebViewHostProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "msedgewebview2",
    };

    /// <summary>这个进程的顶层窗一律不算应用窗口（WebView2 浏览器进程）。</summary>
    public static bool IsNonAppProcess(string exePath)
    {
        if (string.IsNullOrEmpty(exePath)) return false;
        return WebViewHostProcesses.Contains(Path.GetFileNameWithoutExtension(exePath));
    }

    /// <summary>
    /// 被某个窗口 own 的、不可激活的 popup 顶层窗 = 菜单/下拉/气泡，不是应用窗口。
    /// 见上面 12-11 的实测（WebView2 的 &lt;select&gt; 下拉就是这个形状）。
    /// </summary>
    public static bool IsOwnedPopup(IntPtr hwnd)
    {
        try
        {
            if (Native.GetWindow(hwnd, Native.GW_OWNER) == IntPtr.Zero) return false;
            var ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
            if ((ex & Native.WS_EX_NOACTIVATE) == 0) return false;
            var style = Native.GetWindowLongPtr(hwnd, Native.GWL_STYLE).ToInt64();
            return (style & Native.WS_POPUP) != 0;
        }
        catch
        {
            return false;   // 读不到样式就按"真窗口"处理，宁可多留一个条目也不要少东西
        }
    }

    /// <summary>
    /// 统一判定：这扇顶层窗是不是"根本不是应用窗口"（菜单/下拉/气泡 + WebView2 浏览器进程）。
    /// 所有 EnumWindows 的调用方都要过这一关，否则只修 Dock 会在顶栏/台前调度里留一半同样的 bug。
    /// </summary>
    public static bool IsNonAppWindow(IntPtr hwnd, string exePath) =>
        IsNonAppProcess(exePath) || IsOwnedPopup(hwnd) || IsOverlayWindow(hwnd);

    /// <summary>
    /// 浮层/HUD 判定：贴着屏幕显示的小界面（听写浮窗、录屏浮条、屏显 OSD、截图取景框），
    /// 它不是一个"可以切过去用的应用界面"，台前调度接管它只会得到一张黑卡、还可能把它挪出屏幕。
    /// <para>
    /// 实测依据（12-12）：VoiceDock（Electron）的听写浮窗 hwnd=0x80D28，364x190、
    /// <c>ex=0x08000008 [TOPMOST|NOACTIVATE]</c>、owner=0、标题"声舟 · 即时听写"。
    /// 它过了旧判据的全部关卡：有标题（所以"无标题才算辅助窗"挡不住）、
    /// 364x190（所以"宽<200 或高<120"挡不住）、owner=0（所以 IsOwnedPopup 挡不住），
    /// 于是被当正式应用接管 —— 抓图拿到全黑（mean=5.7 white=0.0%），缩略图列里多一张点不开的卡。
    /// </para>
    /// <para>
    /// 判据顺序（从强到弱，顺序本身是判据的一部分）：
    /// <list type="number">
    /// <item><c>WS_EX_APPWINDOW</c> 最优先 —— 应用明确要求"我要出现在任务栏"，即使有 owner 也成立。
    /// 把它排在 owner 后面会把这类真应用误判成弹窗。</item>
    /// <item>有 owner 且 owner 可见、同 exe —— 真对话框（"另存为"/"查找"），跟着父窗走。
    /// 要求 owner 可见：老 Delphi 程序的主窗体常挂在一个隐藏的 owner 窗口下，
    /// 只看"有 owner"会把整个主界面丢掉。</item>
    /// <item><c>WS_EX_NOACTIVATE</c> 且无 <c>WS_EX_APPWINDOW</c> —— 点了不抢焦点的窗。
    /// 它仍能用鼠标交互，算不上"绝对不可用"，但当不了"你正在用的那个界面"，所以不占舞台。</item>
    /// </list>
    /// </para>
    /// <para>
    /// 刻意**不**把 <c>WS_EX_TOOLWINDOW</c> 当判据：RunningApps.EnumerateCore 的注释记着
    /// Mini-Code Pro 的主窗曾带这个标记（1295x729），硬排会把它从 Dock 和台前调度里一起丢掉。
    /// 工具窗的过滤继续由既有的"无标题"和尺寸规则负责，这里不重复也不加码。
    /// </para>
    /// <para>
    /// 兜底局限（已知，不指望它 100% 覆盖）：只设了 <c>skipTaskbar</c> 又能被激活的浮窗，
    /// 样式里不留任何痕迹，这套规则拦不住 —— 那类窗口靠"抓图全空不成卡"和用户排除名单兜底。
    /// </para>
    /// </summary>
    public static bool IsOverlayWindow(IntPtr hwnd)
    {
        try
        {
            var ex = Native.GetWindowLongPtr(hwnd, Native.GWL_EXSTYLE).ToInt64();
            // ① 应用自己声明了"我是正式应用窗口" —— 压过下面所有判据
            if ((ex & Native.WS_EX_APPWINDOW) != 0) return false;

            // ② 真对话框：owner 可见、且和自己是同一个 exe（跨进程 owner 基本只出现在宿主/插件场景）
            var owner = Native.GetWindow(hwnd, Native.GW_OWNER);
            if (owner != IntPtr.Zero && owner != hwnd &&
                Native.IsWindowVisible(owner) && SameProcess(hwnd, owner))
                return true;

            // ③ 不可激活窗：贴在屏幕上的 HUD/浮条（VoiceDock 的听写浮窗就是这条命中的）
            if ((ex & Native.WS_EX_NOACTIVATE) != 0) return true;

            return false;
        }
        catch
        {
            return false;   // 读不到样式按"真窗口"处理：宁可多留一个条目，也不要少东西
        }
    }

    /// <summary>两扇窗口是否属于同一个进程（拿不到时按"不是"处理，让调用方走保守分支）。</summary>
    private static bool SameProcess(IntPtr a, IntPtr b)
    {
        try
        {
            Native.GetWindowThreadProcessId(a, out var pa);
            Native.GetWindowThreadProcessId(b, out var pb);
            return pa != 0 && pa == pb;
        }
        catch { return false; }
    }

    /// <summary>窗口类名（过滤/留痕用；取不到返回 "?"）。</summary>
    public static string ClassNameOf(IntPtr hwnd)
    {
        try
        {
            var sb = new StringBuilder(256);
            Native.GetClassName(hwnd, sb, 256);
            return sb.ToString();
        }
        catch { return "?"; }
    }

    /// <summary>上一次 Enumerate 里有多少窗口因为"不在当前虚拟桌面"被过滤掉（诊断用）。</summary>
    public static int LastDesktopSkipped;

    /// <summary>
    /// 所有桌面上"像应用窗口"的进程路径（不做虚拟桌面/图标过滤）。
    /// 用途：切桌面时新桌面的应用第一次出现要提取图标，而图标提取是几十毫秒一个 —— 那会让
    /// "先算后搬"的列表提交超时（实测超时后退化成先搬后算，用户就又能看到图标跳动）。
    /// 启动后拿这个列表在后台把图标全部预热进 _iconCache，切桌面时零提取。
    /// </summary>
    public static List<string> AllWindowExes(IntPtr exclude)
    {
        var self = Environment.ProcessPath;
        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            Native.EnumWindows((h, _) =>
            {
                try
                {
                    if (h == exclude || !Native.IsWindowVisible(h)) return true;
                    Native.GetWindowThreadProcessId(h, out var pid);
                    if (pid == 0) return true;
                    var path = Native.GetProcessPath(pid);
                    if (string.IsNullOrEmpty(path)) return true;
                    if (self != null && string.Equals(path, self, StringComparison.OrdinalIgnoreCase)) return true;
                    if (IsInputMethodProcess(path)) return true;
                    // 菜单/下拉/气泡、WebView2 浏览器进程：不是应用（见 IsNonAppWindow）
                    if (IsNonAppProcess(path)) { LogNonAppWindow(h, path, ClassNameOf(h), "webview-host"); return true; }
                    if (IsOwnedPopup(h)) { LogNonAppWindow(h, path, ClassNameOf(h), "owned-popup"); return true; }
                    if (IsOverlayWindow(h)) { LogNonAppWindow(h, path, ClassNameOf(h), "overlay-hud"); return true; }
                    if (seen.Add(path)) result.Add(path);
                }
                catch
                {
                    // 单个窗口访问失败不影响其它
                }
                return true;
            }, IntPtr.Zero);
        }
        catch
        {
            // 枚举失败就只预热拿到的这些
        }
        return result;
    }

    public static List<AppWindow> Enumerate(params IntPtr[] exclude) => EnumerateCore(null, exclude);

    /// <summary>
    /// 指定虚拟桌面上的窗口：按桌面 id 判归属，**被 DWM 遮蔽的窗口也收**。
    /// 切桌面时用：遮蔽事件一到就能列出目标桌面的窗口，不必等 DWM 解除遮蔽。
    /// </summary>
    public static List<AppWindow> EnumerateOnDesktop(Guid desktopId) => EnumerateCore(desktopId, Array.Empty<IntPtr>());

    private static List<AppWindow> EnumerateCore(Guid? desktopId, IntPtr[] exclude)
    {
        if (desktopId == null) LastDesktopSkipped = 0;
        // 只做"绝对不该显示"的排除，其余先收进候选，最后按进程挑主窗口。
        // 以前这里对每个窗口硬过滤（TOOLWINDOW / 标题为空 / 尺寸<160x120），
        // 结果把 Mini-Code Pro 的主窗(1295x729 但带 WS_EX_TOOLWINDOW)、便签日历(56x56、标题空)
        // 这类整窗丢掉；再叠加"漏一次就从 Dock 删条目"，表现就是图标有时显示有时不显示。
        var candidates = new List<(AppWindow Win, long Score, long Area, bool Tool, int TitleLen)>();
        var self = Environment.ProcessPath;

        Native.EnumWindows((h, _) =>
        {
            try
            {
                if (exclude.Contains(h)) return true;
                if (!Native.IsWindowVisible(h)) return true;

                var ex = Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64();
                var cls = new StringBuilder(256);
                Native.GetClassName(h, cls, 256);
                var clsName = cls.ToString();
                if (SkipClasses.Contains(clsName)) return true;
                // 输入法候选/状态窗：类名里带 IME / InputMethod 的一律不进 Dock
                if (clsName.Contains("IME", StringComparison.OrdinalIgnoreCase) ||
                    clsName.Contains("InputMethod", StringComparison.OrdinalIgnoreCase)) return true;

                if (desktopId == null)
                {
                    if (Native.DwmGetWindowAttribute(h, Native.DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0
                        && cloaked != 0)
                        return true;

                    // 虚拟桌面：只收"现在这个桌面"上的窗口。别的桌面上开着的应用不该出现在当前 Dock 上
                    // （它们有的不是 cloaked —— 最小化窗口、部分自绘窗口 —— 光靠上面的 cloak 判断挡不住）。
                    if (!VirtualDesktop.IsWindowOnCurrentDesktop(h))
                    {
                        LastDesktopSkipped++;
                        return true;
                    }
                }
                else if (!VirtualDesktop.TryGetWindowDesktopId(h, out var own) || own != desktopId.Value)
                {
                    // 指定桌面：只认桌面 id 确实等于目标的（读不到 id 的一律不收，别把别的桌面的窗口搬走）
                    return true;
                }

                Native.GetWindowThreadProcessId(h, out var pid);
                if (pid == 0) return true;
                var path = Native.GetProcessPath(pid);
                if (string.IsNullOrEmpty(path)) return true;
                if (self != null && string.Equals(path, self, StringComparison.OrdinalIgnoreCase)) return true;
                if (IsInputMethodProcess(path)) return true;
                // 菜单/下拉/气泡 + WebView2 浏览器进程：不是应用窗口，见 IsNonAppWindow 的实测说明。
                // 放在尺寸/最小化判定之前：最小化的 popup 这类畸形状态也不会漏进 Dock。
                if (IsNonAppProcess(path)) { LogNonAppWindow(h, path, clsName, "webview-host"); return true; }
                if (IsOwnedPopup(h)) { LogNonAppWindow(h, path, clsName, "owned-popup"); return true; }
                // 浮层/HUD（听写浮窗、录屏浮条、屏显 OSD）：不是"可以切过去用的应用界面"。
                // 放在尺寸判定之前 —— 判据靠样式而不是尺寸，364x190 这种"够大"的 HUD 也拦得住。
                if (IsOverlayWindow(h)) { LogNonAppWindow(h, path, clsName, "overlay-hud"); return true; }
                // explorer 的窗口按类名白名单收（提示气泡/菜单等 shell 辅助窗不算应用，见 IsShellAppWindow）
                if (!IsShellAppWindow(path, clsName)) return true;

                var title = new StringBuilder(512);
                Native.GetWindowText(h, title, 512);

                // 输入法候选/状态窗的典型组合：不可激活 + 工具窗 + 无标题
                if ((ex & 0x08000000L) != 0 && (ex & Native.WS_EX_TOOLWINDOW) != 0 && title.Length == 0) return true;

                // 最小化窗口的 GetWindowRect 是 -32000，不能用它判断；给最高优先级，保证它一定留在列表里
                // （否则 entry.Windows 会漏掉最小化窗口，Running 判断也就错了）
                var iconic = Native.IsIconic(h);
                long score;
                long area = 0;
                var tool = (ex & Native.WS_EX_TOOLWINDOW) != 0;
                if (iconic)
                {
                    score = 900_000;
                }
                else
                {
                    var rect = WindowRectPx(h);
                    if (rect == null) return true;
                    // 记下"可见时真正的可见矩形"：还原时快照丢失/被判非法，这是唯一正确的落点来源
                    var vis = VisibleRectPx(h);
                    if (vis != null) RememberVisibleRect(h, vis.Value);
                    area = (long)(rect.Value.Width * rect.Value.Height);
                    // 窄或矮的窗口一律不接管：悬浮球/气泡/状态条/输入法框（56x56 图标块、280x40 状态条），
                    // 以及细长的悬浮侧条（实测 84x536 的 "Dock" 条）。以前要求"面积小 且 窄"才排除，
                    // 细长条面积过线就漏过去 → 台前调度给它出卡片、还把它 Park 到屏幕外压住界面。
                    if (rect.Value.Width < 200 || rect.Value.Height < 120) return true;
                    score = area + (tool ? 0 : 300_000) + (title.Length > 0 ? 150_000 : 0);
                }

                // python 脚本应用按脚本文件认（几个脚本共用一个 pythonw.exe）。认不出来就还是 pythonw.exe，和以前一样。
                // 上面的过滤都用真实 exe 判过了，到这里才换成脚本身份。
                var script = IsScriptHost(path) ? ResolveScript(path, pid) : null;
                candidates.Add((new AppWindow(h, script?.Path ?? path!, title.ToString(), iconic, script), score, area, tool, title.Length));
            }
            catch
            {
                // 单个窗口访问失败不影响其它窗口
            }
            return true;
        }, IntPtr.Zero);

        // 同一进程往往还有一堆辅助窗（点击穿透层、悬浮球、输入法候选、阴影窗），要过滤掉。
        //
        // 以前只按"得分 >= 最高分 0.6 倍"过滤，而得分主要由**窗口面积**决定 ——
        // 于是"把一个窗口放大/最大化，同进程另一个正常窗口"会被判成分数不够直接丢掉：
        // 8.4M(最大化) × 0.6 = 5.0M，另一个 700k 的窗口必然出局。
        // 表现就是用户反馈的"点开其中一个窗口后，Dock 悬停预览里另一个窗口不见了"。
        // 现在：真实窗口（有标题、不是工具窗）按性质保留，相对分数只用来兜底过滤可疑的辅助窗。
        var result = new List<AppWindow>();
        foreach (var g in candidates.GroupBy(c => c.Win.ExePath, StringComparer.OrdinalIgnoreCase))
        {
            var max = g.Max(x => x.Score);
            foreach (var c in g)
            {
                var realWindow = c.Win.Minimized || (c.TitleLen > 0 && !c.Tool);
                if (realWindow || c.Score >= max * 0.6)
                {
                    result.Add(c.Win);
                    continue;
                }
                LogFilteredWindow(c.Win, c.Area);
            }
        }
        return result;
    }

    /// <summary>被"辅助窗"启发式过滤掉的窗口留痕（同一个 exe+标题 30 秒内只记一次，别把日志刷爆）。</summary>
    private static void LogFilteredWindow(AppWindow win, long area)
    {
        try
        {
            var key = win.ExePath + "|" + win.Title;
            var now = Environment.TickCount64;
            lock (FilteredLock)
            {
                if (FilteredLog.TryGetValue(key, out var at) && now - at < 30_000) return;
                FilteredLog[key] = now;
                if (FilteredLog.Count > 200) FilteredLog.Clear();
            }
            RunLog.AppendFly($"apps: filter-drop exe={Path.GetFileName(win.ExePath)} \"{win.Title}\" area={area}");
        }
        catch
        {
            // 留痕失败不影响枚举
        }
    }

    /// <summary>
    /// 被"不是应用窗口"规则（菜单/下拉/气泡、WebView2 浏览器进程）滤掉的窗口留痕。
    /// 探针 + 这条日志能直接看出"下拉菜单是不是就在这儿被挡住的"，节流 30 秒/窗口。
    /// </summary>
    private static void LogNonAppWindow(IntPtr hwnd, string path, string clsName, string reason)
    {
        try
        {
            var key = "napp:" + reason + ":" + hwnd.ToInt64();
            var now = Environment.TickCount64;
            lock (FilteredLock)
            {
                if (FilteredLog.TryGetValue(key, out var at) && now - at < 30_000) return;
                FilteredLog[key] = now;
                if (FilteredLog.Count > 200) FilteredLog.Clear();
            }
            var size = WindowRectPx(hwnd);
            var dims = size == null ? "?" : $"{size.Value.Width:0}x{size.Value.Height:0}";
            RunLog.AppendFly($"apps: skip {reason} exe={Path.GetFileName(path)} cls={clsName} size={dims} hwnd={hwnd.ToInt64()}");
        }
        catch
        {
            // 留痕失败不影响枚举
        }
    }

    private static readonly Dictionary<string, long> FilteredLog = new();
    private static readonly object FilteredLock = new();

    /// <summary>
    /// 按可执行文件路径找"已经在跑"的窗口（含最小化的、别的桌面的）。
    /// 启动台点图标用：Dock 上没有这个应用的条目时，靠它判断"其实已经开着，只是窗口最小化了"。
    /// 这种情况再 Process.Start 只会把"打开"信号发给单实例旧进程然后自己退出，
    /// 最小化的窗口原样不动 —— 用户看到的就是"点了没反应"，只能一遍遍地点。
    /// 返回按"当前桌面优先、非最小化优先"排序的列表；空列表 = 确实没在跑。
    /// </summary>
    public static List<AppWindow> FindWindowsByExe(string exePath)
    {
        var found = new List<(AppWindow Win, int Rank)>();
        if (string.IsNullOrWhiteSpace(exePath)) return new List<AppWindow>();
        var self = Environment.ProcessPath;
        try
        {
            Native.EnumWindows((h, _) =>
            {
                try
                {
                    if (!Native.IsWindowVisible(h)) return true;   // 最小化窗口也是"可见"的，能收到
                    Native.GetWindowThreadProcessId(h, out var pid);
                    if (pid == 0) return true;
                    var path = Native.GetProcessPath(pid);
                    if (string.IsNullOrEmpty(path)) return true;
                    if (self != null && string.Equals(path, self, StringComparison.OrdinalIgnoreCase)) return true;
                    ScriptLaunch? script = null;
                    if (!string.Equals(path, exePath, StringComparison.OrdinalIgnoreCase))
                    {
                        // 普通应用比 exe 就定了；python 脚本应用的身份是脚本路径，再按脚本比一次
                        if (!IsScriptHost(path)) return true;
                        script = ResolveScript(path, pid);
                        if (script == null || !string.Equals(script.Path, exePath, StringComparison.OrdinalIgnoreCase)) return true;
                    }

                    var cls = new StringBuilder(256);
                    Native.GetClassName(h, cls, 256);
                    var clsName = cls.ToString();
                    if (SkipClasses.Contains(clsName)) return true;
                    if (clsName.Contains("IME", StringComparison.OrdinalIgnoreCase) ||
                        clsName.Contains("InputMethod", StringComparison.OrdinalIgnoreCase)) return true;
                    if (IsInputMethodProcess(path)) return true;
                    // 菜单/下拉/气泡、WebView2 浏览器进程、浮层 HUD：不是应用窗口（见 IsNonAppWindow）
                    if (IsNonAppProcess(path) || IsOwnedPopup(h) || IsOverlayWindow(h)) return true;
                    // explorer 只认真文件窗口（白名单见 IsShellAppWindow），提示气泡/菜单窗不算
                    if (!IsShellAppWindow(path, clsName)) return true;

                    var title = new StringBuilder(512);
                    Native.GetWindowText(h, title, 512);
                    var iconic = Native.IsIconic(h);
                    var onCurrent = VirtualDesktop.IsWindowOnCurrentDesktop(h);
                    var rank = (onCurrent ? 2 : 0) + (iconic ? 0 : 1);
                    found.Add((new AppWindow(h, script?.Path ?? path, title.ToString(), iconic, script), rank));
                }
                catch
                {
                    // 单个窗口访问失败不影响其它
                }
                return true;
            }, IntPtr.Zero);
        }
        catch
        {
            // 枚举失败 = 当作没找到，调用方走正常启动
        }
        return found.OrderByDescending(x => x.Rank).Select(x => x.Win).ToList();
    }

    // ---------------- python 脚本应用（按脚本文件认，见 ScriptHost）----------------

    /// <summary>已经认出来的脚本应用：脚本路径（= 身份）→ 启动命令。按身份取图标、启动台点击启动都查这里。</summary>
    private static readonly Dictionary<string, ScriptLaunch> Scripts = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object ScriptsLock = new();

    /// <summary>这个进程是不是 Python 解释器（python / pythonw / py …）。</summary>
    public static bool IsScriptHost(string processPath) => ScriptHost.IsHost(processPath);

    /// <summary>
    /// 读进程命令行，认出它跑的是哪个脚本。认不出来（-c / -m / 脚本文件不在了 / 读不到命令行）返回 null，
    /// 调用方就按普通进程（只认 pythonw.exe）处理，和改动以前一样。
    /// </summary>
    public static ScriptLaunch? ResolveScript(string hostExe, uint pid)
    {
        try
        {
            var commandLine = Native.GetProcessCommandLine(pid);
            if (string.IsNullOrWhiteSpace(commandLine)) return null;
            var cwd = Native.GetProcessWorkingDirectory(pid);
            var found = ScriptHost.Resolve(commandLine, cwd);
            if (found == null) return null;
            // 工作目录读不到（提权进程 / 32 位解释器）就用脚本所在目录：和双击脚本时一样
            var launch = new ScriptLaunch(found.Value.Script, hostExe, found.Value.Args,
                cwd ?? Path.GetDirectoryName(found.Value.Script));
            lock (ScriptsLock) Scripts[launch.Path] = launch;
            return launch;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>固定项从 dock.json 读回来时登记：应用没在跑的时候，图标和启动台点击也认得它。</summary>
    public static void RegisterScript(ScriptLaunch launch)
    {
        lock (ScriptsLock) Scripts[launch.Path] = launch;
    }

    public static bool TryGetScript(string identity, out ScriptLaunch launch)
    {
        lock (ScriptsLock) return Scripts.TryGetValue(identity, out launch!);
    }

    /// <summary>
    /// 取图标该用的路径：脚本应用用解释器的 —— .py 自己的图标由文件关联决定（这台机器关联的是记事本，
    /// 没配图标时就是一张白纸），其他应用就是它自己。
    /// </summary>
    public static string IconPathFor(string identityPath)
    {
        // 普通应用：绝大多数调用到这儿就返回
        if (identityPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return identityPath;
        lock (ScriptsLock) return Scripts.TryGetValue(identityPath, out var script) ? script.Exe : identityPath;
    }

    /// <summary>进程现在的身份路径（exe，或 python 脚本应用的脚本路径）；进程没了返回 null。</summary>
    public static string? IdentityPathOfProcess(uint pid)
    {
        var path = Native.GetProcessPath(pid);
        if (string.IsNullOrEmpty(path)) return null;
        return IsScriptHost(path) ? ResolveScript(path, pid)?.Path ?? path : path;
    }

    /// <summary>
    /// 这个窗口现在属于哪个应用（身份路径）；窗口没了返回 null。
    /// 给"HWND 会被系统回收复用"的防呆检查用：只看 IsWindow 会把已经关掉的窗口当成活的。
    /// </summary>
    public static string? IdentityPathOfHwnd(IntPtr hwnd)
    {
        try
        {
            Native.GetWindowThreadProcessId(hwnd, out var pid);
            return pid == 0 ? null : IdentityPathOfProcess(pid);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>还原并置前；SetForegroundWindow 受前台锁限制时用 AttachThreadInput 绕过。</summary>
    public static void Activate(IntPtr hwnd)
    {
        var wasHidden = !Native.IsWindowVisible(hwnd);
        var wasIconic = Native.IsIconic(hwnd);
        // 目标窗口可能是提权进程（任务管理器 / 管理员 PowerShell / 罗技 Options+ 的提权实例），
        // 那种窗口上 ShowWindow 会被 UIPI 静默丢弃，必须走 RestoreWindow 的消息通道兜底。
        if (wasIconic) Native.RestoreWindow(hwnd);
        else if (wasHidden)
        {
            Native.ShowWindow(hwnd, Native.SW_SHOWNORMAL);   // 托盘/后台驻留的隐藏窗口
            if (!Native.IsWindowVisible(hwnd))               // 提权窗口：ShowWindow 被丢，走消息通道
                Native.SendMessageTimeoutW(hwnd, Native.WM_SYSCOMMAND, new IntPtr(Native.SC_RESTORE),
                    IntPtr.Zero, Native.SMTO_ABORTIFHUNG, 150, out _);
        }

        var fg = Native.GetForegroundWindow();
        var fgThread = Native.GetWindowThreadProcessId(fg, out _);
        var curThread = Native.GetCurrentThreadId();
        var attached = false;
        try
        {
            if (fgThread != 0 && fgThread != curThread)
                attached = Native.AttachThreadInput(curThread, fgThread, true);
            Native.SetForegroundWindow(hwnd);
        }
        finally
        {
            if (attached) Native.AttachThreadInput(curThread, fgThread, false);
        }

        // 从"隐藏/最小化"状态拉起来的后台窗口，很多（托盘应用、Electron 应用）保存的矩形就是
        // 左上角一小块（实测：VoiceDock normal=0,3 960x680、另一个应用 1,6 1020x695），
        // 一还原就"界面跑到左上角还变小了"。只在这种"顶到屏幕左上角且明显偏小"的情况下纠一次位；
        // 用户本来就摆好的可见窗口一律不动。
        if (wasHidden || wasIconic) FixSmallHiddenWindow(hwnd);
    }

    /// <summary>隐藏窗口拉起来后如果挤在左上角一小块 / 大半在屏幕外，按工作区居中摆成正常大小。</summary>
    private static void FixSmallHiddenWindow(IntPtr hwnd)
    {
        try
        {
            if (Native.IsIconic(hwnd) || Native.IsZoomed(hwnd)) return;
            if (!Native.GetWindowRect(hwnd, out var r)) return;
            var w = r.Width;
            var h = r.Height;
            if (w <= 0 || h <= 0) return;

            var mon = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);
            var info = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
            if (!Native.GetMonitorInfoW(mon, ref info)) return;
            var work = info.rcWork;
            if (work.Width <= 0 || work.Height <= 0) return;

            // 只认"确实离谱的小"（600px 宽的正常窗口不能动），嫌疑交给 pinnedTopLeft 那条
            var tiny = w < 480 || h < 320;
            var outside = r.Right <= work.Left + 8 || r.Bottom <= work.Top + 8 ||
                          r.Left >= work.Right - 8 || r.Top >= work.Bottom - 8;
            // "顶死在左上角 + 面积明显小于工作区"= 后台窗口默认 placement 的典型特征
            var pinnedTopLeft = r.Left <= work.Left + 16 && r.Top <= work.Top + 16 &&
                                (long)w * h < (long)work.Width * work.Height * 7 / 10;
            if (!tiny && !outside && !pinnedTopLeft) return;

            var nw = Math.Min(work.Width - 40, Math.Max(w, (int)(work.Width * 0.78)));
            var nh = Math.Min(work.Height - 40, Math.Max(h, (int)(work.Height * 0.78)));
            var nx = work.Left + (work.Width - nw) / 2;
            var ny = work.Top + (work.Height - nh) / 2;
            Native.SetWindowPos(hwnd, IntPtr.Zero, nx, ny, nw, nh,
                0x0004 /*SWP_NOZORDER*/ | 0x0010 /*SWP_NOACTIVATE*/);
            RunLog.AppendFly($"activate: fixed small hidden window {w}x{h}@{r.Left},{r.Top} -> " +
                             $"{nw}x{nh}@{nx},{ny} (tiny={tiny} outside={outside} pinnedTopLeft={pinnedTopLeft})");
        }
        catch
        {
            // 纠位失败不影响把窗口拉到前台
        }
    }

    /// <summary>最小化窗口还原后的屏幕矩形（物理像素）。最小化状态下 GetWindowRect 是 -32000，必须用 placement。</summary>
    public static Rect? RestoreRectPx(IntPtr hwnd)
    {
        var placement = new Native.WINDOWPLACEMENT { length = Marshal.SizeOf<Native.WINDOWPLACEMENT>() };
        if (!Native.GetWindowPlacement(hwnd, ref placement)) return null;

        // 关键：rcNormalPosition 是"非最大化"时的位置。
        // 窗口本来是最大化（最大化后再最小化）时，还原后是满屏，
        // 用 rcNormalPosition 会让替身飞向小矩形，动画结束窗口铺满 → 位置跳变（闪一下换位置）。
        if (placement.showCmd == 3 /* SW_SHOWMAXIMIZED */)
        {
            var mon = Native.MonitorFromWindow(hwnd, Native.MONITOR_DEFAULTTONEAREST);
            var info = new Native.MONITORINFO { cbSize = Marshal.SizeOf<Native.MONITORINFO>() };
            if (Native.GetMonitorInfoW(mon, ref info))
            {
                var work = info.rcWork;
                if (work.Width > 0 && work.Height > 0)
                    return new Rect(work.Left, work.Top, work.Width, work.Height);
            }
        }

        var r = placement.rcNormalPosition;
        if (r.Width <= 0 || r.Height <= 0) return null;
        return new Rect(r.Left, r.Top, r.Width, r.Height);
    }

    public static Rect? WindowRectPx(IntPtr hwnd)
    {
        if (!Native.GetWindowRect(hwnd, out var r)) return null;
        if (r.Width <= 0 || r.Height <= 0) return null;
        return new Rect(r.Left, r.Top, r.Width, r.Height);
    }

    // ---------------- 矩形合法性 / 可见矩形记忆 ----------------
    //
    // 最小化窗口在 Windows 里被搬到屏幕外停放（约 -31989,-32000，尺寸剩 254x45 这类"标题条"大小）。
    // 这个矩形对替身动画毫无意义：拿它当落点就是"还原飞到左下角"，拿这块坐标抓图只会得到全黑。
    // 所以从这里开始，任何进入快照/落点的矩形都必须先过 IsUsableRect。

    /// <summary>是不是最小化窗口的"停靠矩形"（-32000 区域）。</summary>
    public static bool IsParkedRect(Rect r) => r.Left <= -30000 || r.Top <= -30000;

    /// <summary>能不能当快照/落点用：有面积、不在停靠区、并且和虚拟屏有交集。</summary>
    public static bool IsUsableRect(Rect r)
    {
        if (r.Width < 16 || r.Height < 16) return false;
        if (IsParkedRect(r)) return false;
        var vx = Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN);
        var vy = Native.GetSystemMetrics(Native.SM_YVIRTUALSCREEN);
        var vw = Math.Max(1, Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN));
        var vh = Math.Max(1, Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN));
        var virtualScreen = new Rect(vx, vy, vw, vh);
        virtualScreen.Inflate(16, 16);
        return virtualScreen.IntersectsWith(r);
    }

    // 窗口"上一次可见时的真实矩形"。最小化之后 DWM 只给停靠矩形，GetWindowPlacement 只给含不可见边框的矩形，
    // 这份记忆是最后一个正确来源（窗口可见时每 1.5s 刷新一次，足够新）。
    private static readonly Dictionary<IntPtr, (Rect Rect, DateTime At)> VisibleRects = new();
    private static readonly object VisibleRectsLock = new();

    public static void RememberVisibleRect(IntPtr hwnd, Rect rectPx)
    {
        if (!IsUsableRect(rectPx)) return;
        lock (VisibleRectsLock) VisibleRects[hwnd] = (rectPx, DateTime.UtcNow);
    }

    /// <summary>
    /// 启动自愈：把"完全在虚拟屏外"的可见窗口搬回屏幕。
    /// 台前调度把窗口挪到屏幕外停靠，正常退出会还原；但崩溃 / 被强杀 / 还原被跳过时，
    /// 这些窗口就成了没人认领的孤儿 —— 用户看到的就是"软件开着但界面不见了"（12-06 实例：
    /// msedge / claude / 公众号排版器停在 2229 处，救援脚本才搬回来）。
    /// 判据刻意保守：只搬"完全在虚拟屏外"的窗口，部分出屏的（用户自己拖出去一半）不动。
    /// 排除自己、桌面、输入法；搬回时保持尺寸，级联摆放避开屏幕边缘。
    /// </summary>
    public static int RescueOffscreenWindows()
    {
        var moved = 0;
        try
        {
            var vx = Native.GetSystemMetrics(Native.SM_XVIRTUALSCREEN);
            var vy = Native.GetSystemMetrics(Native.SM_YVIRTUALSCREEN);
            var vw = Math.Max(1, Native.GetSystemMetrics(Native.SM_CXVIRTUALSCREEN));
            var vh = Math.Max(1, Native.GetSystemMetrics(Native.SM_CYVIRTUALSCREEN));
            var self = Environment.ProcessPath;
            var targets = new List<(IntPtr H, Rect R, string Proc)>();
            var elevated = new List<(IntPtr H, Rect R, string Proc)>();

            Native.EnumWindows((h, _) =>
            {
                try
                {
                    if (!Native.IsWindowVisible(h) || Native.IsIconic(h)) return true;
                    Native.GetWindowThreadProcessId(h, out var pid);
                    if (pid == 0) return true;
                    var path = Native.GetProcessPath(pid);
                    if (string.IsNullOrEmpty(path)) return true;
                    if (self != null && string.Equals(path, self, StringComparison.OrdinalIgnoreCase)) return true;
                    var cls = new StringBuilder(256);
                    Native.GetClassName(h, cls, 256);
                    var clsName = cls.ToString();
                    if (SkipClasses.Contains(clsName) || clsName.Contains("IME", StringComparison.OrdinalIgnoreCase)) return true;
                    var proc = Path.GetFileNameWithoutExtension(path);
                    if (SkipProcesses.Contains(proc)) return true;

                    var r = WindowRectPx(h);
                    if (r == null) return true;
                    var rr = r.Value;
                    if (rr.Width < 160 || rr.Height < 100) return true;      // 小挂件/气泡不动
                    // 完全在虚拟屏外（左右上下都不挨着）才算孤儿；部分出屏的不动
                    var outside = rr.Right <= vx + 8 || rr.Bottom <= vy + 8 ||
                                  rr.Left >= vx + vw - 8 || rr.Top >= vy + vh - 8;
                    // 抵达区（-32000 的最小化停靠区）另算：那是系统行为，不 rescue
                    if (outside && !IsParkedRect(rr))
                    {
                        // 提权窗口（管理员终端 / 提权安装器）：UIPI 会把 SetWindowPos 静默丢弃，搬也是白搬。
                        // 以前这里照搬、照记 "rescue: moved"，日志里看着救回来了，屏幕上其实一直在屏外 —— 记成遗弃清单，
                        // 交给用户从系统任务栏点开（那条通道不受 UIPI 限制）。
                        if (Native.IsWindowHigherIntegrity(h)) elevated.Add((h, rr, proc));
                        else targets.Add((h, rr, proc));
                    }
                }
                catch { /* 单个窗口失败不影响扫描 */ }
                return true;
            }, IntPtr.Zero);

            var i = 0;
            foreach (var (h, r, proc) in targets)
            {
                try
                {
                    var x = vx + 160 + (i % 6) * 90;
                    var y = vy + 160 + (i % 6) * 70;
                    Native.SetWindowPos(h, IntPtr.Zero, x, y, (int)r.Width, (int)r.Height,
                        0x0004 | 0x0010);          // SWP_NOZORDER | SWP_NOACTIVATE
                    // 搬完必须回读一次：窗口不接受这次移动时（无响应、自绘全屏、被别的规则锁住），
                    // 不校验就会打出 "rescue: moved" 骗人，用户那边窗口其实还停在屏幕外。
                    var after = WindowRectPx(h);
                    if (after == null || IsParkedRect(after.Value) ||
                        after.Value.Right <= vx + 8 || after.Value.Left >= vx + vw - 8 ||
                        after.Value.Bottom <= vy + 8 || after.Value.Top >= vy + vh - 8)
                    {
                        RunLog.AppendFly($"rescue: move failed {proc} hwnd={h} at " +
                                         $"{(after == null ? "?" : $"{RunLog.F(after.Value.Left)},{RunLog.F(after.Value.Top)}")}（仍未回到屏幕上）");
                        i++;
                        continue;
                    }
                    RememberVisibleRect(h, new Rect(x, y, r.Width, r.Height));
                    RunLog.AppendFly($"rescue: moved {proc} hwnd={h} from {RunLog.F(r.Left)},{RunLog.F(r.Top)} to {x},{y}");
                    moved++;
                }
                catch { /* 搬不动就算了，别影响其它 */ }
                i++;
            }
            foreach (var (h, r, proc) in elevated)
                RunLog.AppendFly($"rescue: skip elevated {proc} hwnd={h} at {RunLog.F(r.Left)},{RunLog.F(r.Top)}" +
                                 "（UIPI 搬不动，需从系统任务栏点开）");
            if (moved > 0) RunLog.AppendFly($"rescue: total {moved} orphan window(s) brought back");
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("rescue: scan failed " + ex.Message);
        }
        return moved;
    }

    public static Rect? GetLastVisibleRect(IntPtr hwnd, TimeSpan maxAge)
    {
        lock (VisibleRectsLock)
        {
            if (!VisibleRects.TryGetValue(hwnd, out var e)) return null;
            if (DateTime.UtcNow - e.At > maxAge) return null;
            return IsUsableRect(e.Rect) ? e.Rect : null;
        }
    }

    /// <summary>
    /// 回收过期条目。这份表原来只增不减：窗口关掉后它的 HWND 记录一直留着，
    /// HWND 还会被系统复用给新窗口，所以留着也是错的。条目本身很小，但长期跑会一直涨。
    /// </summary>
    public static void PruneVisibleRects()
    {
        var now = DateTime.UtcNow;
        lock (VisibleRectsLock)
        {
            if (VisibleRects.Count == 0) return;
            foreach (var key in VisibleRects
                         .Where(kv => now - kv.Value.At > VisibleRectMaxAge)
                         .Select(kv => kv.Key).ToList())
                VisibleRects.Remove(key);
        }
    }

    /// <summary>可见矩形记忆最长留多久。读侧最多只查 30 分钟内的（见调用方），过期即无用。</summary>
    private static readonly TimeSpan VisibleRectMaxAge = TimeSpan.FromMinutes(30);

    /// <summary>
    /// 窗口"真实可见矩形"（物理像素）。GetWindowRect 在 Win10+ 会多出约 8px 的不可见 resize 边框，
    /// 拿它当替身动画的起点/落点，画面就会比真窗口大一圈：动画结束真窗口一出现就"往里缩一下"，
    /// 用户看到的就是"返回位置不对"。EXTENDED_FRAME_BOUNDS 才是肉眼看到的那块。
    /// </summary>
    public static Rect? VisibleRectPx(IntPtr hwnd)
    {
        if (Native.DwmGetWindowAttributeRect(hwnd, Native.DWMWA_EXTENDED_FRAME_BOUNDS,
                out var r, Marshal.SizeOf<Native.RECT>()) == 0
            && r.Width > 0 && r.Height > 0)
            return new Rect(r.Left, r.Top, r.Width, r.Height);

        return WindowRectPx(hwnd);
    }

    /// <summary>
    /// 窗口还在屏幕上时，抓"画面 + 它对应的屏幕矩形"这一对。
    /// 替身动画必须用成对数据：画面尺寸和矩形不一致 → 拉伸变形 / 落点偏移。
    /// preferScreen=true（窗口在前台）走屏幕抓取，最忠实；
    /// 窗口被别的程序压着时（非前台）改走 PrintWindow，否则会抓到压在它上面的别的画面。
    /// </summary>
    public static (BitmapSource Shot, Rect RectPx)? CaptureWindow(IntPtr hwnd, bool preferScreen = true)
    {
        // 已经最小化：屏幕上是没有它的，抓到的只会是停靠矩形/残影/黑块。
        // 以前这里会"抓成功"并把 -31989,-32000 存成落点，还原时窗口就往左下角飞。
        if (Native.IsIconic(hwnd)) return null;

        if (preferScreen)
        {
            var vis = VisibleRectPx(hwnd);
            if (vis != null && IsUsableRect(vis.Value))
            {
                var screen = CaptureScreen(vis.Value);
                if (screen != null) return (screen, vis.Value);
            }
        }

        var wr = WindowRectPx(hwnd);
        // 非前台窗口的 PrintWindow 图常带透明孔洞（未绘制区域 RGB=0,A=0），贴到不透明的替身层上就是一圈黑边。
        // DWM 那条路是"宿主黑底 + 缩略图铺满"，整张不透明、尺寸也准，所以优先用它；失败再退回 PrintWindow。
        var dwm = CaptureViaDwm(hwnd, 1600);
        var dwmTrim = LastDwmTrim;      // 紧跟调用读（线程静态）
        if (dwm != null && wr != null && IsUsableRect(wr.Value))
            return (dwm, PairedRect(hwnd, wr.Value, dwm, dwmTrim.L, dwmTrim.T, dwmTrim.R, dwmTrim.B, dwmTrim.SrcW, dwmTrim.SrcH));
        var captured = Capture(hwnd);
        if (captured != null && wr != null && IsUsableRect(wr.Value))
        {
            // PrintWindow 常把未绘制区域留成 RGB=0（=黑），贴到不透明替身上就是一圈黑边
            // （日志里 40 次 DWM 残帧之外，这是另一条独立的黑边来源）。边缘发黑的帧直接丢，
            // 交给调用方走预存缩略图 / 系统还原，别让它进最小化/还原动画。
            if (HasBlackEdgeFrame(captured))
            {
                RunLog.AppendFly($"capture: drop black-edge frame hwnd={hwnd} {captured.PixelWidth}x{captured.PixelHeight}");
                return null;
            }
            // PrintWindow 按整窗矩形出图（1:1），外围隐形边框同样是黑的：裁掉并重新配矩形
            var preW = captured.PixelWidth;
            var preH = captured.PixelHeight;
            var trimmed = TrimInvisibleBorder(captured, out var cl, out var ct, out var cr, out var cb);
            return (trimmed, PairedRect(hwnd, wr.Value, trimmed, cl, ct, cr, cb, preW, preH));
        }
        return null;
    }

    // 窗口可见时抓下的快照。最小化那一刻窗口已经不在了，PrintWindow 只能拿到黑图，
    // 所以必须在它还看得见的时候存下来（这是"最小化黑一下"的根因）。
    // 存的是"画面 + 对应屏幕可见矩形 + 时间"三元组：还原时必须用同一对，否则落点会偏。
    // FromAnim=true 表示是"真的播过最小化动画"那一次存的，淘汰时优先保住它——
    // 否则前台窗口每 1.5s 换一次，动画快照很快被挤掉，还原就退化成小图标放大。
    private static readonly Dictionary<IntPtr, (BitmapSource Shot, Rect RectPx, DateTime At, bool FromAnim)> Snapshots = new();
    private static readonly object SnapshotLock = new();
    private const int MaxSnapshots = 24;
    /// <summary>快照最长留多久。读侧本来就只认 30 分钟内的（GetStoredShots），过期留着纯占内存。</summary>
    private static readonly TimeSpan SnapshotMaxAge = TimeSpan.FromMinutes(30);
    /// <summary>快照总字节上限。24 条 × 4K 全屏窗口 = 800MB，1080p 也正好 200MB，必须按字节管住。</summary>
    private const long SnapshotMaxBytes = 300L * 1024 * 1024;

    public static void RefreshForegroundSnapshot(IntPtr exclude)
    {
        try
        {
            var fg = Native.GetForegroundWindow();
            if (fg == IntPtr.Zero || fg == exclude) return;
            if (!Native.IsWindowVisible(fg) || Native.IsIconic(fg)) return;

            Native.GetWindowThreadProcessId(fg, out var pid);
            var path = Native.GetProcessPath(pid);
            if (string.IsNullOrEmpty(path)) return;

            var state = CaptureWindow(fg);
            if (state == null) return;

            // 同时存一张小缩略图：之后它被 Win+D / 程序自己最小化时，悬停预览有张刚拍的图可用
            StoreLiveThumb(fg, state.Value.Shot);

            // 最近一次前台抓图单独留一份（只留 1 张）：上面的 Snapshots 对"播过最小化动画"的窗口不再更新，
            // 而自绘标题栏窗口最小化时要拿"刚刚的画面"提前盖替身，不能用很久以前的动画快照。
            if (KeepLastForeground)
            {
                lock (SnapshotLock)
                    _lastForeground = (fg, state.Value.Shot, state.Value.RectPx, DateTime.UtcNow);
            }

            lock (SnapshotLock)
            {
                // 动画快照比"随手抓的前台图"更有价值，别覆盖——但前提是它和窗口现在的位置/大小还对得上。
                // 窗口还原后被挪动或改了大小，旧快照的矩形就是错的：之后用 Win+D / 程序自己最小化，
                // 还原动画会飞向旧位置，真窗口一出现就"跳"一下（用户看到的"打开界面偶尔闪一下"的来源之一）。
                if (Snapshots.TryGetValue(fg, out var old) && old.FromAnim &&
                    RectNear(old.RectPx, state.Value.RectPx, 6))
                    return;

                Snapshots[fg] = (state.Value.Shot, state.Value.RectPx, DateTime.UtcNow, false);
                TrimSnapshots();
            }
        }
        catch
        {
            // 快照失败不影响主流程
        }
    }

    /// <summary>
    /// 存一张快照。最小化动画手里本来就有正确画面，存下来供还原时用，
    /// 否则还原只能重新抓图（窗口已最小化抓不到）→ 退化成 48px 图标放大，看起来"图标变成应用"。
    /// rectPx 是这张画面在屏幕上占据的矩形，还原时替身要落到这里。
    /// </summary>
    public static void StoreSnapshot(IntPtr hwnd, BitmapSource shot, Rect rectPx)
    {
        if (!Validate(shot, rectPx, "StoreSnapshot")) return;
        lock (SnapshotLock)
        {
            Snapshots[hwnd] = (shot, rectPx, DateTime.UtcNow, true);
            TrimSnapshots();
        }
    }

    /// <summary>快照入库前统一闸门：画面和矩形必须成对且可信，否则还原时的落点就是垃圾。</summary>
    private static bool Validate(BitmapSource shot, Rect rectPx, string from)
    {
        if (shot.PixelWidth < 8 || shot.PixelHeight < 8)
        {
            RunLog.AppendFly($"snapshot: reject {from} shot-empty {shot.PixelWidth}x{shot.PixelHeight}");
            return false;
        }
        if (!IsUsableRect(rectPx))
        {
            RunLog.AppendFly($"snapshot: reject {from} rect={rectPx.Left:0},{rectPx.Top:0} " +
                             $"{rectPx.Width:0}x{rectPx.Height:0} (parked/offscreen)");
            return false;
        }
        return true;
    }

    /// <summary>
    /// 事件路径（Win+D/程序自己最小化）补拍：只在没有快照时存。
    /// 拦截路径存的快照是动画起手的高质量画面，不能被系统动画途中抓的残影覆盖。
    /// </summary>
    public static void StoreSnapshotIfAbsent(IntPtr hwnd, BitmapSource shot, Rect rectPx)
    {
        if (!Validate(shot, rectPx, "StoreSnapshotIfAbsent")) return;
        lock (SnapshotLock)
        {
            if (Snapshots.ContainsKey(hwnd)) return;
            Snapshots[hwnd] = (shot, rectPx, DateTime.UtcNow, true);
            TrimSnapshots();
        }
    }

    /// <summary>
    /// 事件路径补拍用：位置没变就保留原来的（可能是动画起手的高质量图），
    /// 位置/大小变了就换成新的——旧快照的落点已经不对，留着只会在还原时"飞错地方再跳一下"。
    /// </summary>
    public static void StoreSnapshotIfBetter(IntPtr hwnd, BitmapSource shot, Rect rectPx)
    {
        if (!Validate(shot, rectPx, "StoreSnapshotIfBetter")) return;
        lock (SnapshotLock)
        {
            if (Snapshots.TryGetValue(hwnd, out var old) && IsUsableRect(old.RectPx) && RectNear(old.RectPx, rectPx, 6))
                return;
            Snapshots[hwnd] = (shot, rectPx, DateTime.UtcNow, true);
            TrimSnapshots();
        }
    }

    private static bool RectNear(Rect a, Rect b, double tol) =>
        Math.Abs(a.Left - b.Left) <= tol && Math.Abs(a.Top - b.Top) <= tol &&
        Math.Abs(a.Width - b.Width) <= tol && Math.Abs(a.Height - b.Height) <= tol;

    /// <summary>
    /// 一张快照实际占多少字节。CroppedBitmap / TransformedBitmap 只是视图，会一直拽着源图不放
    /// （Downscale 的注释里就写过这个坑），所以要顺着 Source 链找到真正被持有的那张大图来算，
    /// 否则按视图尺寸估会严重低估。
    /// </summary>
    private static long EstimateShotBytes(BitmapSource shot)
    {
        long w = shot.PixelWidth, h = shot.PixelHeight;
        BitmapSource? cur = shot;
        for (var depth = 0; depth < 8 && cur != null; depth++)
        {
            w = Math.Max(w, cur.PixelWidth);
            h = Math.Max(h, cur.PixelHeight);
            cur = cur switch
            {
                CroppedBitmap c => c.Source,
                TransformedBitmap t => t.Source,
                FormatConvertedBitmap f => f.Source,
                _ => null
            };
        }
        return w * h * 4;
    }

    /// <summary>
    /// 快照回收，三条规则一起跑：
    /// ① 时间过期：超过 SnapshotMaxAge 没人用的直接删。读侧（GetStoredShots / GetSnapshotState）
    ///    本来就把超过 30 分钟的当"没有"，所以这里删掉不改变任何行为，只是把内存还回来。
    /// ② 条数上限：保留原来的 MaxSnapshots，动画快照优先存活。
    /// ③ 字节上限：这是关键——原来只按条数封顶，一张 4K 全屏窗口 33MB、24 张就是 800MB，
    ///    1080p 屏上 24 张也正好 200MB（用户看到的数字）。按总字节封顶才是真正管住内存的那条。
    /// </summary>
    private static void TrimSnapshots()
    {
        if (Snapshots.Count == 0) return;

        var now = DateTime.UtcNow;
        foreach (var key in Snapshots
                     .Where(kv => now - kv.Value.At > SnapshotMaxAge)
                     .Select(kv => kv.Key).ToList())
            Snapshots.Remove(key);

        if (Snapshots.Count > MaxSnapshots)
        {
            var victims = Snapshots.OrderBy(kv => kv.Value.FromAnim ? 1 : 0)
                .ThenBy(kv => kv.Value.At)
                .Take(Snapshots.Count - MaxSnapshots)
                .Select(kv => kv.Key)
                .ToList();
            foreach (var key in victims) Snapshots.Remove(key);
        }

        // 字节上限：超了就从最旧的开始删（动画快照同样优先保住），删到不超为止。
        var total = Snapshots.Sum(kv => EstimateShotBytes(kv.Value.Shot));
        if (total <= SnapshotMaxBytes) return;
        foreach (var kv in Snapshots.OrderBy(kv => kv.Value.FromAnim ? 1 : 0)
                     .ThenBy(kv => kv.Value.At).ToList())
        {
            if (total <= SnapshotMaxBytes) break;
            total -= EstimateShotBytes(kv.Value.Shot);
            Snapshots.Remove(kv.Key);
        }
    }

    public static BitmapSource? GetSnapshot(IntPtr hwnd, TimeSpan maxAge) =>
        GetSnapshotState(hwnd, maxAge)?.Shot;

    /// <summary>连画面和它对应的屏幕矩形一起取，替身还原必须用这一对。</summary>
    public static (BitmapSource Shot, Rect RectPx)? GetSnapshotState(IntPtr hwnd, TimeSpan maxAge)
    {
        lock (SnapshotLock)
        {
            if (!Snapshots.TryGetValue(hwnd, out var entry)) return null;
            if (DateTime.UtcNow - entry.At > maxAge) return null;
            return (entry.Shot, entry.RectPx);
        }
    }

    /// <summary>
    /// 实验开关（2026-12-01）：预存缩略图轮询。关掉后预览只能靠 DWM / 动画快照取图。
    /// 用户反馈"偶尔点最小化没反应"，先停这套 PrintWindow 观察；确认没问题再删代码。
    /// </summary>
    public static readonly bool EnableLiveThumbPolling = false;

    /// <summary>
    /// 实验开关（2026-12-01）：是否保留"最近一次前台抓图"。它的唯一用途是给认领式最小化"预盖"替身，
    /// 而预盖会先把窗口盖住，万一这次点击最后不是最小化，窗口会僵在那里一会儿（= 点了没反应）。
    /// 现在最小化取图已经走 DWM（几十毫秒），不预盖也来得及，所以先停掉。
    /// </summary>
    private static readonly bool KeepLastForeground = false;

    private static (IntPtr Hwnd, BitmapSource Shot, Rect RectPx, DateTime At)? _lastForeground;

    /// <summary>这个窗口最近 maxAge 内的前台抓图（画面 + 当时的可见矩形）；没有或太旧返回 null。</summary>
    public static (BitmapSource Shot, Rect RectPx)? GetFreshForeground(IntPtr hwnd, TimeSpan maxAge)
    {
        lock (SnapshotLock)
        {
            if (_lastForeground is not { } f || f.Hwnd != hwnd) return null;
            if (DateTime.UtcNow - f.At > maxAge) return null;
            return (f.Shot, f.RectPx);
        }
    }

    public static void DropSnapshot(IntPtr hwnd)
    {
        lock (SnapshotLock) Snapshots.Remove(hwnd);
    }

    /// <summary>
    /// 周期性回收（Dock 的 4 秒刷新里调）：只按时间/字节清掉没人要的快照，不碰任何画面逻辑。
    /// 没有它的话过期快照要等到"下一次刚好有新快照写入"才会被清——用户如果一直不最小化窗口，
    /// 那 24 张老图就一直躺着。
    /// </summary>
    public static void PruneSnapshots()
    {
        lock (SnapshotLock) TrimSnapshots();
    }

    // ---------------- 预览缩略图的"预存"----------------
    //
    // 最小化窗口抓不到画面（系统不再合成，PrintWindow 只有停靠小条/黑图），所以缩略图必须在窗口
    // 还看得见的时候存好。这份存的是 480px 宽的小图（不是 4K 原图），几十张也不占内存。
    // 来源：前台窗口的屏幕快照（RefreshForegroundSnapshot 顺手存）+ 空闲时对其它可见窗口轮流 PrintWindow。

    private const int LiveThumbWidth = 480;
    private const int MaxLiveThumbs = 48;
    private static readonly Dictionary<IntPtr, (BitmapSource Shot, DateTime At)> LiveThumbs = new();
    private static readonly Dictionary<IntPtr, DateTime> LiveAttempts = new();
    private static readonly object LiveThumbLock = new();

    /// <summary>缩到指定宽度并真正落成新位图（TransformedBitmap 会一直拽着原图不放，4K 原图 33MB）。</summary>
    public static BitmapSource? Downscale(BitmapSource shot, int targetWidth)
    {
        try
        {
            if (shot.PixelWidth <= targetWidth) return shot;
            var scale = (double)targetWidth / shot.PixelWidth;
            var tb = new TransformedBitmap(shot, new ScaleTransform(scale, scale));
            var bytesPerPixel = Math.Max(1, tb.Format.BitsPerPixel / 8);
            var stride = tb.PixelWidth * bytesPerPixel;
            var pixels = new byte[stride * tb.PixelHeight];
            tb.CopyPixels(pixels, stride, 0);
            var copy = BitmapSource.Create(tb.PixelWidth, tb.PixelHeight, 96, 96, tb.Format, null, pixels, stride);
            copy.Freeze();
            return copy;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>窗口可见时存一张缩略图。全黑/纯色的帧不入库，也不会顶掉库里原有的好图。</summary>
    public static void StoreLiveThumb(IntPtr hwnd, BitmapSource shot)
    {
        var small = Downscale(shot, LiveThumbWidth);
        if (small == null || IsUnusableShot(small)) return;
        lock (LiveThumbLock)
        {
            LiveThumbs[hwnd] = (small, DateTime.UtcNow);
            if (LiveThumbs.Count > MaxLiveThumbs)
            {
                foreach (var k in LiveThumbs.OrderBy(kv => kv.Value.At)
                             .Take(LiveThumbs.Count - MaxLiveThumbs).Select(kv => kv.Key).ToList())
                    LiveThumbs.Remove(k);
            }
        }
    }

    /// <summary>
    /// 悬停预览取图用：这个窗口所有存过的画面（动画快照 + 预存缩略图），新的在前。
    /// 调用方按顺序挑第一张可用的——"新"比"来源"重要：窗口还原又改了内容，旧的动画快照就过期了。
    /// </summary>
    public static List<BitmapSource> GetStoredShots(IntPtr hwnd, TimeSpan maxAge)
    {
        var found = new List<(BitmapSource Shot, DateTime At)>();
        lock (SnapshotLock)
        {
            if (Snapshots.TryGetValue(hwnd, out var s) && DateTime.UtcNow - s.At <= maxAge)
                found.Add((s.Shot, s.At));
        }
        lock (LiveThumbLock)
        {
            if (LiveThumbs.TryGetValue(hwnd, out var l) && DateTime.UtcNow - l.At <= maxAge)
                found.Add((l.Shot, l.At));
        }
        return found.OrderByDescending(x => x.At).Select(x => x.Shot).ToList();
    }

    /// <summary>
    /// 空闲时每个周期给一个"最久没抓过"的可见窗口补一张缩略图（PrintWindow，不碰屏幕 BitBlt，不拖 DWM）。
    /// 抓失败的窗口也记一次尝试，避免永远抓不了的那个把后面的窗口饿死。
    /// </summary>
    public static void RefreshLiveThumbs(IEnumerable<IntPtr> visibleWindows)
    {
        try
        {
            var fg = Native.GetForegroundWindow();     // 前台窗口由 RefreshForegroundSnapshot 负责
            var pick = IntPtr.Zero;
            var oldest = DateTime.MaxValue;
            lock (LiveThumbLock)
            {
                foreach (var h in visibleWindows)
                {
                    if (h == fg) continue;
                    var at = LiveAttempts.TryGetValue(h, out var t) ? t : DateTime.MinValue;
                    if (at < oldest) { oldest = at; pick = h; }
                }
                if (LiveAttempts.Count > 200) LiveAttempts.Clear();
                if (pick == IntPtr.Zero || DateTime.UtcNow - oldest < TimeSpan.FromSeconds(4)) return;
                LiveAttempts[pick] = DateTime.UtcNow;
            }

            if (!Native.IsWindowVisible(pick) || Native.IsIconic(pick)) return;
            var wr = WindowRectPx(pick);
            if (wr == null || wr.Value.Width < 120 || wr.Value.Height < 80) return;
            var shot = Capture(pick);
            if (shot != null) StoreLiveThumb(pick, shot);
        }
        catch
        {
            // 预存失败不影响主流程：悬停时退回"没有图就显示应用图标"
        }
    }

    /// <summary>
    /// 从屏幕直接抓指定矩形。窗口可见时这是最可靠的方式：
    /// PrintWindow 会把客户区外/未绘制区域留成 RGB=0,A=0，之后一旦强制 opaque 就变成黑边。
    /// </summary>
    public static BitmapSource? CaptureScreen(Rect rectPx)
    {
        // 停靠矩形（最小化窗口停在 -32000 附近）整块在屏外，BitBlt 照样返回成功但内容是黑的，
        // 以前就是靠这个"假成功"把落点写成 -31989,-32000 的。
        if (IsParkedRect(rectPx)) return null;

        var x = (int)Math.Floor(rectPx.Left);
        var y = (int)Math.Floor(rectPx.Top);
        var w = (int)Math.Ceiling(rectPx.Width);
        var h = (int)Math.Ceiling(rectPx.Height);
        if (w <= 0 || h <= 0) return null;

        var screenDc = Native.GetDC(IntPtr.Zero);
        var memDc = Native.CreateCompatibleDC(screenDc);
        var bmp = Native.CreateCompatibleBitmap(screenDc, w, h);
        var old = Native.SelectObject(memDc, bmp);
        BitmapSource? result = null;
        try
        {
            if (Native.BitBlt(memDc, 0, 0, w, h, screenDc, x, y, Native.SRCCOPY))
            {
                result = Imaging.CreateBitmapSourceFromHBitmap(bmp, IntPtr.Zero, Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                result.Freeze();
                // 全黑 = 抓错了地方（屏外/已最小化），当失败处理，不能拿去当替身画面
                if (IsMostlyBlack(result)) result = null;
            }
        }
        catch
        {
            result = null;
        }
        finally
        {
            Native.SelectObject(memDc, old);
            Native.DeleteObject(bmp);
            Native.DeleteDC(memDc);
            Native.ReleaseDC(IntPtr.Zero, screenDc);
        }
        return result;
    }

    /// <summary>抓当前窗口画面（含 DWM 合成内容），失败返回 null。</summary>
    public static BitmapSource? Capture(IntPtr hwnd)
    {
        var rect = WindowRectPx(hwnd);
        // 最小化窗口的 GetWindowRect 是停在 -32000 的 160x28 小条：按它建位图，抓到的就是一张小条
        // （悬停预览里"缩略图不对"的根因之一）。改按还原后的尺寸建位图，让窗口按完整大小把自己画出来。
        if (Native.IsIconic(hwnd))
        {
            var restore = RestoreRectPx(hwnd);
            if (restore != null && restore.Value.Width >= 120 && restore.Value.Height >= 80) rect = restore;
        }
        if (rect == null) return null;
        var w = (int)rect.Value.Width;
        var h = (int)rect.Value.Height;
        if (w <= 0 || h <= 0 || w > 8192 || h > 8192) return null;

        var screenDc = Native.GetDC(IntPtr.Zero);
        var memDc = Native.CreateCompatibleDC(screenDc);
        var bmp = Native.CreateCompatibleBitmap(screenDc, w, h);
        var old = Native.SelectObject(memDc, bmp);
        BitmapSource? result = null;
        try
        {
            if (Native.PrintWindow(hwnd, memDc, Native.PW_RENDERFULLCONTENT))
            {
                result = Imaging.CreateBitmapSourceFromHBitmap(bmp, IntPtr.Zero, Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                result.Freeze();
            }
        }
        catch
        {
            result = null;
        }
        finally
        {
            Native.SelectObject(memDc, old);
            Native.DeleteObject(bmp);
            Native.DeleteDC(memDc);
            Native.ReleaseDC(IntPtr.Zero, screenDc);
        }

        // 只排除"全黑"（该程序拒绝 PrintWindow）。注意**不能**在这里连"发白/纯色"一起排除：
        // 这个函数的产物也是最小化/还原动画的替身画面（CaptureWindow 的兜底路径），
        // 白底窗口被判死会让动画退回深色占位块 —— 表现就是"最小化时出现黑边/黑块"（已踩过）。
        // "白板帧"的过滤只放在预览缩略图那一侧（DockWindow.CapturePreviewThumbs 调 IsUnusableShot）。
        if (result != null && IsMostlyBlack(result)) return null;
        return result;
    }

    /// <summary>
    /// 用 DWM 缩略图取"窗口最后一帧"的位图：屏幕外建一个小宿主窗口 → 把目标窗口的缩略图挂上去 →
    /// PrintWindow 这个宿主窗口自己，把系统合成出来的画面拷成位图。
    /// 为什么不用 PrintWindow 直接抓目标窗口：最小化窗口不再重绘（拿到的常是黑帧/小条），
    /// 自绘标题栏的大窗口又要 100~300ms（"吸入时闪一下"的一个来源）。
    /// DWM 这条路读的是系统保留的合成帧：最小化窗口也有画面、几毫秒出图，尺寸还能由我们自己定
    /// （预览要 480 宽就建 480 宽的宿主，比抓 4K 再缩更快更清楚）。
    /// 失败返回 null，调用方继续走原有兜底。
    /// </summary>
    /// <summary>
    /// 最近一次 CaptureViaDwm 返回 null 的原因（只在调用线程上读，紧跟着调用读）：
    /// 1 = DWM 缩略图根本挂不上/查不到尺寸（例如目标是更高权限的窗口）——再试也没用；
    /// 2 = 挂上了，但这一帧是黑/纯色/残帧——窗口可能还没画完，值得等一会儿再试。
    /// </summary>
    [ThreadStatic] public static int LastDwmFailStage;

    /// <summary>
    /// 最近一次 CaptureViaDwm 成功出图时裁掉的隐形边框（左/上/右/下，单位是出图前的像素）和出图前的尺寸。
    /// 只在调用线程上、紧跟着调用读。CaptureWindow 用它把画面和矩形重新配成一对。
    /// </summary>
    [ThreadStatic] public static (int L, int T, int R, int B, int SrcW, int SrcH) LastDwmTrim;

    /// <summary>
    /// 裁掉截图四周"纯黑的隐形边框"。
    /// Win10/11 的窗口矩形比看得见的窗口每边外扩约 7~8px（左/右/下，是缩放热区，完全透明）。
    /// DWM 缩略图和 PrintWindow 都按整个窗口矩形出图，这圈透明区在黑底宿主 / 黑底位图里就是纯黑；
    /// 替身层对窗口截图强制不透明（opaque=true），于是动画里窗口左/右/下三边多出黑条（= "打开动画出现黑边"）。
    /// HasBlackEdgeFrame 只拦"四周一圈全黑 > 85%"，三边黑条约 68%，会漏过去。
    /// 每侧最多裁 3% 宽（6~40px）：整行/整列几乎全黑（≥98.5%）才算边框；
    /// 一路黑到上限说明是真内容（黑色侧栏、黑底画面），这一侧不裁。多裁 1px 去掉缩放产生的半透明过渡。
    /// </summary>
    public static BitmapSource TrimInvisibleBorder(BitmapSource shot, out int left, out int top, out int right, out int bottom)
    {
        left = top = right = bottom = 0;
        try
        {
            var conv = new FormatConvertedBitmap(shot, PixelFormats.Bgra32, null, 0);
            int w = conv.PixelWidth, h = conv.PixelHeight;
            if (w < 64 || h < 48) return shot;
            var stride = w * 4;
            var maxPx = Math.Clamp((int)Math.Ceiling(w * 0.03), 6, 40);

            // 逐行读一遍，同时累加"每列有多少非黑像素"和"每行有多少非黑像素"：
            // 判定结果和原来整图拷贝后逐列/逐行扫完全一样，但不再开 w*h*4 的整图数组（4K = 33MB）。
            var colBad = new int[w];
            var rowBad = new int[h];
            var row = new byte[stride];
            for (var y = 0; y < h; y++)
            {
                conv.CopyPixels(new Int32Rect(0, y, w, 1), row, stride, 0);
                var bad = 0;
                for (var x = 0; x < w; x++)
                {
                    var i = x * 4;
                    if (row[i] <= 6 && row[i + 1] <= 6 && row[i + 2] <= 6) continue;
                    bad++;
                    colBad[x]++;
                }
                rowBad[y] = bad;
            }

            var colLimit = (int)(h * 0.015);
            var rowLimit = (int)(w * 0.015);
            bool ColDark(int x) => colBad[x] <= colLimit;
            bool RowDark(int y) => rowBad[y] <= rowLimit;

            int Scan(Func<int, bool> dark, int from, int step)
            {
                var k = 0;
                while (k < maxPx && dark(from + step * k)) k++;
                return k >= maxPx ? 0 : k;      // 一路黑到上限 = 真内容，不裁
            }

            var l = Scan(ColDark, 0, 1);
            var r = Scan(ColDark, w - 1, -1);
            var t = Scan(RowDark, 0, 1);
            var b = Scan(RowDark, h - 1, -1);
            if (l > 0) l++;
            if (r > 0) r++;
            if (t > 0) t++;
            if (b > 0) b++;
            if (l + r >= w / 2 || t + b >= h / 2) return shot;      // 裁得过头，肯定不是边框
            if (l + t + r + b == 0) return shot;

            var cropped = new CroppedBitmap(shot, new Int32Rect(l, t, w - l - r, h - t - b));
            cropped.Freeze();
            left = l; top = t; right = r; bottom = b;
            return cropped;
        }
        catch
        {
            left = top = right = bottom = 0;
            return shot;
        }
    }

    /// <summary>
    /// 把（已裁边的）画面和它对应的屏幕矩形配成一对。优先用 DWM 的可见矩形（比例对得上才用），
    /// 否则按裁掉的像素从整窗矩形里扣出来——保证"画面画在哪、矩形就在哪"。
    /// </summary>
    private static Rect PairedRect(IntPtr hwnd, Rect windowRect, BitmapSource trimmed,
        int l, int t, int r, int b, int preW, int preH)
    {
        var sx = preW > 0 && windowRect.Width > 0 ? preW / windowRect.Width : 1.0;
        var sy = preH > 0 && windowRect.Height > 0 ? preH / windowRect.Height : 1.0;
        var byTrim = new Rect(windowRect.Left + l / sx, windowRect.Top + t / sy,
            Math.Max(1.0, windowRect.Width - (l + r) / sx), Math.Max(1.0, windowRect.Height - (t + b) / sy));

        var vis = VisibleRectPx(hwnd);
        if (vis != null && IsUsableRect(vis.Value) && trimmed.PixelHeight > 0 && vis.Value.Height > 0)
        {
            var a = (double)trimmed.PixelWidth / trimmed.PixelHeight;
            var v = vis.Value.Width / vis.Value.Height;
            if (Math.Abs(a / v - 1.0) < 0.03) return vis.Value;
        }
        return byTrim;
    }

    /// <summary>
    /// 这扇窗口是不是自己声明了"不允许抓屏"（SetWindowDisplayAffinity）。
    /// <para>
    /// WDA_EXCLUDEFROMCAPTURE(0x11) / WDA_MONITOR(0x1) 的窗口，拷屏和 DWM 缩略图都只会给黑底：
    /// CaptureViaDwm 一定在 PrintHostWindow 那一步判成"黑/纯色"返回 null（stage=2），
    /// 调多少次都不会变。调用方拿到 true 就别再试了，直接跳过去省掉每次 30~80ms 的空转。
    /// </para>
    /// affinity 原样返回，方便写进日志核对。查询本身只有几微秒，不需要缓存（缓存反而会
    /// 在句柄被系统复用时误判）。
    /// </summary>
    public static bool IsCaptureBlocked(IntPtr hwnd, out uint affinity)
    {
        affinity = Native.WDA_NONE;
        if (hwnd == IntPtr.Zero) return false;
        try
        {
            if (!Native.GetWindowDisplayAffinity(hwnd, out var a)) { affinity = Native.WDA_NONE; return false; }
            affinity = a;
            return a == Native.WDA_EXCLUDEFROMCAPTURE || a == Native.WDA_MONITOR;
        }
        catch
        {
            affinity = Native.WDA_NONE;
            return false;
        }
    }

    public static BitmapSource? CaptureViaDwm(IntPtr hwnd, int targetWidth)
    {
        LastDwmFailStage = 0;
        LastDwmTrim = default;
        if (hwnd == IntPtr.Zero) { LastDwmFailStage = 1; return null; }
        var w = Math.Max(64, Math.Min(2560, targetWidth));
        IntPtr host = IntPtr.Zero, thumb = IntPtr.Zero;
        try
        {
            // 必须是"不透明"的普通窗口（分层窗口上 DWM 贴不了缩略图），先建小尺寸再按源比例调大小
            host = Native.CreateWindowExW(Native.WS_EX_TOOLWINDOW | Native.WS_EX_NOACTIVATE,
                "Static", "", Native.WS_POPUP | Native.SS_BLACKRECT,
                -4000, -4000, 8, 8, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (host == IntPtr.Zero) { LastDwmFailStage = 1; return null; }
            Native.ShowWindow(host, Native.SW_SHOWNA);     // 要在"显示"状态 DWM 才会往上合成（屏幕外没关系）

            if (IndirectRegister(host, hwnd, out thumb) != 0) { LastDwmFailStage = 1; return null; }
            if (Native.DwmQueryThumbnailSourceSize(thumb, out var src) != 0 || src.cx <= 0 || src.cy <= 0) { LastDwmFailStage = 1; return null; }

            // 宿主比例必须和源窗口一致，否则缩略图只能按比例塞进去，四周留一圈黑（= 用户看到的"黑边"）
            var h = (int)Math.Round((double)w * src.cy / src.cx);
            h = Math.Max(32, Math.Min(2560, h));
            Native.SetWindowPos(host, IntPtr.Zero, -4000, -4000, w, h,
                Native.SWP_NOZORDER | Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);

            var props = new Native.DWM_THUMBNAIL_PROPERTIES
            {
                dwFlags = Native.DWM_TNP_RECTDESTINATION | Native.DWM_TNP_VISIBLE | Native.DWM_TNP_OPACITY,
                opacity = 255,
                fVisible = true,
                rcDestination = new Native.RECT { Left = 0, Top = 0, Right = w, Bottom = h },
            };
            if (Native.DwmUpdateThumbnailProperties(thumb, ref props) != 0) { LastDwmFailStage = 1; return null; }

            // 刚建好/刚改过尺寸的宿主，DWM 有时只合成了一部分：拷出来四周是一圈黑底（黑边），
            // 或者整张还是空的黑底。这里先等两帧，再按"外圈一圈全黑 + 中间有内容"判残帧并重试。
            Native.DwmFlush();
            Thread.Sleep(12);
            Native.DwmFlush();

            var shot = PrintHostWindow(host, w, h);
            for (var attempt = 0; attempt < 2 && (shot == null || HasBlackEdgeFrame(shot)); attempt++)
            {
                if (shot != null)
                    RunLog.AppendFly($"dwm: black-edge frame hwnd={hwnd} {shot.PixelWidth}x{shot.PixelHeight} attempt={attempt + 1}");
                Thread.Sleep(attempt == 0 ? 30 : 60);
                Native.DwmFlush();
                var retry = PrintHostWindow(host, w, h);
                if (retry != null) shot = retry;
            }
            // 重试预算用完还是残帧：宁可返回 null 走别的兜底（预存缩略图 / 系统还原），
            // 也不要把"四周一圈黑"的画面交给替身动画 —— 那就是"打开界面出现黑边"的直接来源。
            if (shot != null && HasBlackEdgeFrame(shot))
            {
                RunLog.AppendFly($"dwm: reject black-edge frame hwnd={hwnd} {shot.PixelWidth}x{shot.PixelHeight}");
                LastDwmFailStage = 2;
                return null;
            }
            if (shot == null) { LastDwmFailStage = 2; return null; }     // 挂上了但 PrintHostWindow 判成黑/纯色

            // 窗口外围的隐形边框在黑底宿主上是纯黑：裁掉，否则动画里窗口三边带黑条
            var preW = shot.PixelWidth;
            var preH = shot.PixelHeight;
            shot = TrimInvisibleBorder(shot, out var tl, out var tt, out var tr, out var tb);
            LastDwmTrim = (tl, tt, tr, tb, preW, preH);
            if (tl + tt + tr + tb > 0)
                RunLog.AppendFly($"dwm: trimmed invisible border hwnd={hwnd} L{tl} T{tt} R{tr} B{tb} of {preW}x{preH}");
            return shot;
        }
        catch
        {
            LastDwmFailStage = 1;
            return null;
        }
        finally
        {
            try
            {
                if (thumb != IntPtr.Zero) Native.DwmUnregisterThumbnail(thumb);
                if (host != IntPtr.Zero) Native.DestroyWindow(host);
            }
            catch
            {
                // 清理失败不影响调用方
            }
        }
    }

    private static int IndirectRegister(IntPtr host, IntPtr src, out IntPtr thumb) =>
        Native.DwmRegisterThumbnail(host, src, out thumb);

    /// <summary>
    /// 这一帧是不是"只合成了一半"的残帧：外圈 2px 一圈几乎全黑、而中间有内容。
    /// 黑底宿主（SS_BLACKRECT）在缩略图还没完全铺上去时拷出来就是这种图，
    /// 直接拿去当还原动画的画面 → 窗口四周一圈黑边。
    /// 正常深色界面（终端、暗色主题）也可能边缘偏暗，所以只在"中间明显有内容"时才判成残帧，
    /// 且调用方只重试有限次数、失败也接受最后一张，不会因此丢掉真画面。
    /// </summary>
    public static bool HasBlackEdgeFrame(BitmapSource shot)
    {
        try
        {
            // 逐行读，不整图拷贝：外圈两环 + 中心区域都能从同一遍扫描里取到，判定结果不变。
            var conv = new FormatConvertedBitmap(shot, PixelFormats.Bgra32, null, 0);
            int w = conv.PixelWidth, h = conv.PixelHeight;
            if (w < 16 || h < 16) return false;
            var stride = w * 4;
            var row = new byte[stride];

            int edgeDark = 0, edgeTotal = 0;
            long sum = 0; var n = 0;
            void Count(int x)
            {
                var i = x * 4;
                edgeTotal++;
                if (row[i] < 16 && row[i + 1] < 16 && row[i + 2] < 16) edgeDark++;
            }

            for (var y = 0; y < h; y++)
            {
                conv.CopyPixels(new Int32Rect(0, y, w, 1), row, stride, 0);
                for (var ring = 0; ring < 2; ring++)
                {
                    Count(ring);
                    Count(w - 1 - ring);
                }
                var isEdgeRow = y < 2 || y >= h - 2;
                if (isEdgeRow)
                    for (var x = 0; x < w; x++) Count(x);
                else if (y >= h / 4 && y < h * 3 / 4 && (y - h / 4) % 3 == 0)
                    for (var x = w / 4; x < w * 3 / 4; x += 3)
                    {
                        var i = x * 4;
                        sum += (row[i] + row[i + 1] + row[i + 2]) / 3;
                        n++;
                    }
            }

            var centerMean = n == 0 ? 0 : (double)sum / n;
            var edgeDarkRatio = edgeTotal == 0 ? 0 : (double)edgeDark / edgeTotal;
            return edgeDarkRatio > 0.85 && centerMean > 30;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>把宿主窗口自己打印成位图（PW_RENDERFULLCONTENT 才会带上 DWM 贴上去的缩略图）。</summary>
    private static BitmapSource? PrintHostWindow(IntPtr host, int w, int h)
    {
        var screenDc = Native.GetDC(IntPtr.Zero);
        var memDc = Native.CreateCompatibleDC(screenDc);
        var bmp = Native.CreateCompatibleBitmap(screenDc, w, h);
        var old = Native.SelectObject(memDc, bmp);
        BitmapSource? result = null;
        try
        {
            if (Native.PrintWindow(host, memDc, Native.PW_RENDERFULLCONTENT))
            {
                result = Imaging.CreateBitmapSourceFromHBitmap(bmp, IntPtr.Zero, Int32Rect.Empty,
                    BitmapSizeOptions.FromEmptyOptions());
                result.Freeze();
                if (IsUnusableShot(result)) result = null;   // 全黑/纯色 = 没合成上
            }
        }
        catch
        {
            result = null;
        }
        finally
        {
            Native.SelectObject(memDc, old);
            Native.DeleteObject(bmp);
            Native.DeleteDC(memDc);
            Native.ReleaseDC(IntPtr.Zero, screenDc);
        }
        return result;
    }

    /// <summary>抓一块屏幕矩形算平均亮度（抽样），返回 -1 表示抓取失败。自检用来判断有没有黑帧。</summary>
    /// <summary>
    /// 抓到的画面整体的平均亮度。Electron/Chrome 类窗口的第一次 PrintWindow/DWM 抓图
    /// 经常返回黑帧（第一次最小化"闪一下"就是这张黑图被盖到窗口上），用它可以先验一遍再决定盖不盖。
    /// </summary>
    public static double SampleLuma(BitmapSource? shot)
    {
        if (shot == null || shot.PixelWidth < 8 || shot.PixelHeight < 8) return -1;
        try
        {
            // 逐行读，不整图拷贝。抽样点仍按"全局每 211 个像素取一个"，结果与改之前一致。
            var conv = new FormatConvertedBitmap(shot, PixelFormats.Bgra32, null, 0);
            int w = conv.PixelWidth, h = conv.PixelHeight;
            if (w <= 0 || h <= 0) return -1;
            var stride = w * 4;
            var row = new byte[stride];
            long sum = 0;
            var n = 0;
            long index = 0;
            for (var y = 0; y < h; y++)
            {
                conv.CopyPixels(new Int32Rect(0, y, w, 1), row, stride, 0);
                for (var x = 0; x < w; x++, index++)
                {
                    if (index % 211 != 0) continue;
                    var i = x * 4;
                    sum += (row[i] + row[i + 1] + row[i + 2]) / 3;
                    n++;
                }
            }
            return n == 0 ? -1 : (double)sum / n;
        }
        catch
        {
            return -1;
        }
    }

    public static double SampleLuma(Rect rectPx)
    {
        if (rectPx.Width < 8 || rectPx.Height < 8) return -1;
        var shot = CaptureScreen(rectPx);
        if (shot == null) return -1;
        try
        {
            var conv = new FormatConvertedBitmap(shot, PixelFormats.Bgra32, null, 0);
            int w = conv.PixelWidth, h = conv.PixelHeight;
            if (w <= 0 || h <= 0) return -1;
            var stride = w * 4;
            var row = new byte[stride];
            long sum = 0;
            var n = 0;
            long index = 0;
            for (var y = 0; y < h; y++)
            {
                conv.CopyPixels(new Int32Rect(0, y, w, 1), row, stride, 0);
                for (var x = 0; x < w; x++, index++)
                {
                    if (index % 211 != 0) continue;
                    var i = x * 4;
                    sum += (row[i] + row[i + 1] + row[i + 2]) / 3;
                    n++;
                }
            }
            return n == 0 ? -1 : (double)sum / n;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>
    /// 这张画面能不能当"这个窗口"的替身画面（最小化/还原动画的纹理）。
    /// 为什么需要：DWM 对已最小化窗口给的缩略图不一定是窗口内容——有的应用（UWP / Chromium / Electron / 设置了
    /// 图标式缩略图的程序）拿到的是"应用图标放在一块纯色底上"，或者尺寸比例根本不是窗口的。
    /// 它不是全黑、也不是纯色，会通过 IsUnusableShot，直接当纹理拉到窗口大小，看起来就是"应用图标在放大"。
    /// 这里按两条硬指标挡掉：①比例和该窗口可见矩形差太多；②"四周一圈纯色 + 中间一小块居中内容"（图标式画面）。
    /// </summary>
    public static bool IsPlausibleWindowShot(BitmapSource? shot, Rect expectedRectPx, out string reason,
        bool checkIconLike = true)
    {
        reason = "";
        if (shot == null) { reason = "null"; return false; }
        if (shot.PixelWidth < 64 || shot.PixelHeight < 48) { reason = $"tiny {shot.PixelWidth}x{shot.PixelHeight}"; return false; }

        if (expectedRectPx.Width > 0 && expectedRectPx.Height > 0)
        {
            var a = (double)shot.PixelWidth / shot.PixelHeight;
            var b = expectedRectPx.Width / expectedRectPx.Height;
            if (Math.Abs(a / b - 1.0) > 0.15)
            {
                reason = $"aspect shot={a:0.00} rect={b:0.00}";
                return false;
            }
        }

        // 屏幕/PrintWindow 抓的真窗口（拦截路径存的快照）不需要这条：小而居中的启动画面类窗口有被误判的可能。
        // 它只用来挡 DWM 对最小化窗口给的"图标式缩略图"。
        if (checkIconLike && LooksLikeIconFrame(shot)) { reason = "icon-like"; return false; }
        return true;
    }

    /// <summary>
    /// "图标式画面"检测：在 96x60 的网格上抽样亮度——外圈两格几乎同色（纯色底），
    /// 而内部有内容、且内容的外接框小、居中、接近方形。真窗口的标题栏/侧栏/文字不会满足这组条件。
    /// 只读取抽样的 60 行，不会把 4K 大图整张拷出来。
    /// </summary>
    public static bool LooksLikeIconFrame(BitmapSource shot)
    {
        try
        {
            var conv = new FormatConvertedBitmap(shot, PixelFormats.Bgra32, null, 0);
            int w = conv.PixelWidth, h = conv.PixelHeight;
            if (w < 64 || h < 48) return false;

            const int gx = 96, gy = 60;
            var luma = new int[gx * gy];
            var row = new byte[w * 4];
            for (var j = 0; j < gy; j++)
            {
                var y = Math.Min(h - 1, (int)((j + 0.5) * h / gy));
                conv.CopyPixels(new Int32Rect(0, y, w, 1), row, w * 4, 0);
                for (var i = 0; i < gx; i++)
                {
                    var x = Math.Min(w - 1, (int)((i + 0.5) * w / gx));
                    var o = x * 4;
                    luma[j * gx + i] = (int)(0.114 * row[o] + 0.587 * row[o + 1] + 0.299 * row[o + 2]);
                }
            }

            // 外圈（2 格宽）的中位亮度当底色
            var ring = new List<int>();
            for (var j = 0; j < gy; j++)
                for (var i = 0; i < gx; i++)
                    if (i < 2 || i >= gx - 2 || j < 2 || j >= gy - 2) ring.Add(luma[j * gx + i]);
            ring.Sort();
            var bg = ring[ring.Count / 2];
            var flat = ring.Count(v => Math.Abs(v - bg) <= 8) / (double)ring.Count;
            if (flat < 0.97) return false;     // 外圈有结构（标题栏/边框/内容）= 真窗口

            int minX = gx, minY = gy, maxX = -1, maxY = -1, n = 0;
            for (var j = 2; j < gy - 2; j++)
                for (var i = 2; i < gx - 2; i++)
                    if (Math.Abs(luma[j * gx + i] - bg) > 14)
                    {
                        n++;
                        if (i < minX) minX = i;
                        if (i > maxX) maxX = i;
                        if (j < minY) minY = j;
                        if (j > maxY) maxY = j;
                    }
            if (n < 6) return false;           // 内部也是一片纯色：交给 IsUnusableShot 去判，这里不管

            var bw = (maxX - minX + 1) / (double)gx;          // 外接框占宽比
            var bh = (maxY - minY + 1) / (double)gy;
            var cx = (minX + maxX + 1) / 2.0 / gx;
            var cy = (minY + maxY + 1) / 2.0 / gy;
            var pxAspect = (bw * w) / Math.Max(1.0, bh * h);   // 外接框的像素宽高比

            return bw <= 0.38 && bh <= 0.55
                   && Math.Abs(cx - 0.5) <= 0.12 && Math.Abs(cy - 0.5) <= 0.12
                   && pxAspect >= 0.5 && pxAspect <= 2.0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 排查用：在 %LOCALAPPDATA%\MacDockPrototype\ 下放一个空文件 dump-shots.flag，
    /// 之后每次最小化/还原用到的画面都会存成 PNG 到 shots\ 目录（只留最近 30 张）。
    /// 没有这个文件时什么都不做。
    /// </summary>
    public static void DumpShot(string tag, BitmapSource? shot)
    {
        try
        {
            if (shot == null || !File.Exists(Path.Combine(RunLog.Dir, "dump-shots.flag"))) return;
            var dir = Path.Combine(RunLog.Dir, "shots");
            Directory.CreateDirectory(dir);
            var name = $"{DateTime.Now:HHmmss_fff}_{tag}_{shot.PixelWidth}x{shot.PixelHeight}.png";
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(shot));
            using (var fs = File.Create(Path.Combine(dir, name))) enc.Save(fs);
            var old = new DirectoryInfo(dir).GetFiles("*.png").OrderBy(f => f.CreationTimeUtc).ToList();
            for (var i = 0; i < old.Count - 30; i++)
            {
                try { old[i].Delete(); } catch { /* 清理失败无所谓 */ }
            }
        }
        catch
        {
            // 转储只是排查工具，失败不影响动画
        }
    }

    /// <summary>
    /// 这一帧能不能当**预览缩略图**：全黑、或"画面是平的"（纯白/纯色）都算失败。
    /// 窗口刚最小化时 PrintWindow 常返回一张全白/全黑的重定向面，直接显示就是用户说的"卡片发白/发黑"。
    /// 判据：抽样像素的亮度标准差极小 = 没有任何内容。
    /// 只给预览卡片用：动画替身画面不能用它筛（白底窗口是正常的，会被误杀成占位块）。
    /// </summary>
    public static bool IsUnusableShot(BitmapSource src)
    {
        if (IsMostlyBlack(src)) return true;
        try
        {
            // 逐行读，不整图拷贝（原来这里先让 IsMostlyBlack 拷一遍 33MB，自己再拷一遍）。
            // 抽样点仍按"全局每 211 个像素取一个"，判定结果与改之前一致。
            var conv = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
            int w = conv.PixelWidth, h = conv.PixelHeight;
            if (w <= 0 || h <= 0) return false;
            var stride = w * 4;
            var row = new byte[stride];
            long sum = 0, sum2 = 0, n = 0, index = 0;
            for (var y = 0; y < h; y++)
            {
                conv.CopyPixels(new Int32Rect(0, y, w, 1), row, stride, 0);
                for (var x = 0; x < w; x++, index++)
                {
                    if (index % 211 != 0) continue;
                    var i = x * 4;
                    double v = (row[i] + row[i + 1] + row[i + 2]) / 3.0;
                    sum += (long)v;
                    sum2 += (long)(v * v);
                    n++;
                }
            }
            if (n < 40) return false;
            var mean = (double)sum / n;
            var variance = Math.Max(0, (double)sum2 / n - mean * mean);
            var stdev = Math.Sqrt(variance);
            return stdev < 2.0;      // 亮度标准差 <2 = 几乎纯色（全白/全黑/一片灰）
        }
        catch
        {
            return false;
        }
    }

    private static bool IsMostlyBlack(BitmapSource src)    {
        try
        {
            // 逐行读（复用一行缓冲），不整图拷贝：4K 图整张拷是 33MB，进 LOH 且不压缩，
            // 回收完工作集也降不回来。抽样点仍按"全局每 97 个像素取一个"，和改之前取到的是同一批点。
            var conv = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
            int w = conv.PixelWidth, h = conv.PixelHeight;
            if (w <= 0 || h <= 0) return false;
            var stride = w * 4;
            var row = new byte[stride];
            long bright = 0, samples = 0, index = 0;
            for (var y = 0; y < h; y++)
            {
                conv.CopyPixels(new Int32Rect(0, y, w, 1), row, stride, 0);
                for (var x = 0; x < w; x++, index++)
                {
                    if (index % 97 != 0) continue;
                    var i = x * 4;
                    samples++;
                    if (row[i] > 12 || row[i + 1] > 12 || row[i + 2] > 12) bright++;
                }
            }
            return samples > 40 && bright < samples / 200;
        }
        catch
        {
            return false;
        }
    }
}
