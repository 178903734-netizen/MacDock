using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MacDockPrototype;

internal sealed record AppWindow(IntPtr Hwnd, string ExePath, string Title, bool Minimized);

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
        "QQPinyinUI", "QQPinyinStatus", "BaiduIME", "WeChatInputUI"
    };

    /// <summary>
    /// 输入法进程不进 Dock：输入时它们会弹出候选/状态窗口，被当成"应用"塞进 Dock。
    /// Dock 只画应用，不画输入法（输入法状态在顶栏菜单栏里）。
    /// </summary>
    private static readonly HashSet<string> SkipProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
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

    public static List<AppWindow> Enumerate(params IntPtr[] exclude)
    {
        // 只做"绝对不该显示"的排除，其余先收进候选，最后按进程挑主窗口。
        // 以前这里对每个窗口硬过滤（TOOLWINDOW / 标题为空 / 尺寸<160x120），
        // 结果把 Mini-Code Pro 的主窗(1295x729 但带 WS_EX_TOOLWINDOW)、便签日历(56x56、标题空)
        // 这类整窗丢掉；再叠加"漏一次就从 Dock 删条目"，表现就是图标有时显示有时不显示。
        var candidates = new List<(AppWindow Win, long Score)>();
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

                if (Native.DwmGetWindowAttribute(h, Native.DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0
                    && cloaked != 0)
                    return true;

                Native.GetWindowThreadProcessId(h, out var pid);
                if (pid == 0) return true;
                var path = Native.GetProcessPath(pid);
                if (string.IsNullOrEmpty(path)) return true;
                if (self != null && string.Equals(path, self, StringComparison.OrdinalIgnoreCase)) return true;
                if (IsInputMethodProcess(path)) return true;

                var title = new StringBuilder(512);
                Native.GetWindowText(h, title, 512);

                // 输入法候选/状态窗的典型组合：不可激活 + 工具窗 + 无标题
                if ((ex & 0x08000000L) != 0 && (ex & Native.WS_EX_TOOLWINDOW) != 0 && title.Length == 0) return true;

                // 最小化窗口的 GetWindowRect 是 -32000，不能用它判断；给最高优先级，保证它一定留在列表里
                // （否则 entry.Windows 会漏掉最小化窗口，Running 判断也就错了）
                var iconic = Native.IsIconic(h);
                long score;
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
                    var area = (long)(rect.Value.Width * rect.Value.Height);
                    // 只排除真正的小挂件/气泡/工具条（56x56 图标块、280x40 状态条、114x114 输入法框）
                    if (area < 40_000 && rect.Value.Width < 200) return true;
                    var tool = (ex & Native.WS_EX_TOOLWINDOW) != 0;
                    score = area + (tool ? 0 : 300_000) + (title.Length > 0 ? 150_000 : 0);
                }

                candidates.Add((new AppWindow(h, path!, title.ToString(), iconic), score));
            }
            catch
            {
                // 单个窗口访问失败不影响其它窗口
            }
            return true;
        }, IntPtr.Zero);

        // 同一进程往往还有一堆辅助窗（点击穿透层、悬浮球、输入法候选、阴影窗）。
        // 只保留该进程得分最高的那批（主窗口 + 同规格的第二窗口），避免"一个应用冒出四五个图标"。
        var result = new List<AppWindow>();
        foreach (var g in candidates.GroupBy(c => c.Win.ExePath, StringComparer.OrdinalIgnoreCase))
        {
            var max = g.Max(x => x.Score);
            foreach (var c in g)
                if (c.Score >= max * 0.6) result.Add(c.Win);
        }
        return result;
    }

    /// <summary>还原并置前；SetForegroundWindow 受前台锁限制时用 AttachThreadInput 绕过。</summary>
    public static void Activate(IntPtr hwnd)
    {
        var wasHidden = !Native.IsWindowVisible(hwnd);
        var wasIconic = Native.IsIconic(hwnd);
        if (wasIconic) Native.ShowWindow(hwnd, Native.SW_RESTORE);
        else if (wasHidden) Native.ShowWindow(hwnd, Native.SW_SHOWNORMAL);   // 托盘/后台驻留的隐藏窗口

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
        var captured = Capture(hwnd);
        if (captured != null && wr != null && IsUsableRect(wr.Value)) return (captured, wr.Value);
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

            lock (SnapshotLock)
            {
                if (Snapshots.TryGetValue(fg, out var old) && old.FromAnim)
                    return;   // 动画快照比"随手抓的前台图"更有价值，别覆盖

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

    /// <summary>超上限时先淘汰"随手抓的前台图"，动画快照留到最后。</summary>
    private static void TrimSnapshots()
    {
        if (Snapshots.Count <= MaxSnapshots) return;
        var victims = Snapshots.OrderBy(kv => kv.Value.FromAnim ? 1 : 0)
            .ThenBy(kv => kv.Value.At)
            .Take(Snapshots.Count - MaxSnapshots)
            .Select(kv => kv.Key)
            .ToList();
        foreach (var key in victims) Snapshots.Remove(key);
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

    public static void DropSnapshot(IntPtr hwnd)
    {
        lock (SnapshotLock) Snapshots.Remove(hwnd);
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
        if (rect == null) return null;
        var w = (int)rect.Value.Width;
        var h = (int)rect.Value.Height;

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

        // 全黑截图说明该程序拒绝 PrintWindow（部分硬件加速窗口），按失败处理
        if (result != null && IsMostlyBlack(result)) return null;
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
            var conv = new FormatConvertedBitmap(shot, PixelFormats.Bgra32, null, 0);
            var stride = conv.PixelWidth * 4;
            var px = new byte[stride * conv.PixelHeight];
            conv.CopyPixels(px, stride, 0);
            long sum = 0;
            var n = 0;
            for (var i = 0; i + 2 < px.Length; i += 4 * 211)
            {
                sum += (px[i] + px[i + 1] + px[i + 2]) / 3;
                n++;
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
            var stride = conv.PixelWidth * 4;
            var px = new byte[stride * conv.PixelHeight];
            conv.CopyPixels(px, stride, 0);
            long sum = 0;
            var n = 0;
            for (var i = 0; i + 2 < px.Length; i += 4 * 211)
            {
                sum += (px[i] + px[i + 1] + px[i + 2]) / 3;
                n++;
            }
            return n == 0 ? -1 : (double)sum / n;
        }
        catch
        {
            return -1;
        }
    }

    private static bool IsMostlyBlack(BitmapSource src)    {
        try
        {
            var conv = new FormatConvertedBitmap(src, PixelFormats.Bgra32, null, 0);
            var stride = conv.PixelWidth * 4;
            var pixels = new byte[stride * conv.PixelHeight];
            conv.CopyPixels(pixels, stride, 0);
            long bright = 0;
            for (var i = 0; i < pixels.Length; i += 4 * 97)
            {
                if (pixels[i] > 12 || pixels[i + 1] > 12 || pixels[i + 2] > 12) bright++;
            }
            var samples = pixels.Length / (4 * 97);
            return samples > 40 && bright < samples / 200;
        }
        catch
        {
            return false;
        }
    }
}
