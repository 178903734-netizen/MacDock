using System.IO;
using System.Text;
using System.Diagnostics;

namespace MacDockPrototype;

public partial class DockWindow
{
    private long _wechatLaunchUntil;

    private AppWindow? ResolveClick(DockEntry entry, out bool holdLaunch)
    {
        holdLaunch = false;
        var exe = entry.ProcessExe;
        if (!WeChatActivation.Supports(exe)) return PreferredWindow(entry.Windows);

        var result = WeChatActivation.Scan(exe!);
        var target = PreferredWindow(result.Windows);
        if (target != null)
        {
            _wechatLaunchUntil = 0;
            RunLog.AppendFly($"wechat: activate hwnd={target.Hwnd} minimized={target.Minimized} hidden={!Native.IsWindowVisible(target.Hwnd)}");
            return target;
        }
        // 缓存为空不代表程序已经退出。对仅驻留托盘、锁定或切换中的客户端禁止重启。
        holdLaunch = result.Running || Environment.TickCount64 < _wechatLaunchUntil;
        if (holdLaunch)
        {
            RunLog.AppendFly("wechat: no active window, skip duplicate launch");
            NotificationBanner.Show(new BannerSpec { App = "Dock", Title = "微信正在运行",
                Body = "暂未找到可恢复的微信窗口，请稍后重试或从系统托盘打开。" });
        }
        else _wechatLaunchUntil = Environment.TickCount64 + 3500;
        return null;
    }
}

internal static class WeChatActivation
{
    internal static bool Supports(string? exe) =>
        string.Equals(Path.GetFileName(exe), "Weixin.exe", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(Path.GetFileName(exe), "WeChat.exe", StringComparison.OrdinalIgnoreCase);

    internal static int Rank(string cls, bool resizable, bool mainCaption)
    {
        if (cls.Equals("WeChatMainWndForPC", StringComparison.OrdinalIgnoreCase)) return 3;
        if (cls.Contains("Login", StringComparison.OrdinalIgnoreCase)) return 0;
        if (resizable && mainCaption) return 3;
        return resizable ? 2 : 1;
    }

    internal static (List<AppWindow> Windows, bool Running) Scan(string exe)
    {
        var ids = new HashSet<uint>();
        foreach (var proc in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
        {
            using (proc)
            {
                try
                {
                    var id = (uint)proc.Id;
                    if (string.Equals(Native.GetProcessPath(id), exe, StringComparison.OrdinalIgnoreCase))
                        ids.Add(id);
                }
                catch (InvalidOperationException) { } // 客户端刚退出
            }
        }
        var choices = new List<AppWindow>();
        if (ids.Count == 0) return (choices, false);
        int best = -1;
        // 微信 4.x 点 X 关闭是把主窗口藏进后台（句柄还在、IsWindowVisible=false），
        // 这时没有可见窗口可点。把隐藏的主窗口当"唤醒"候选：只在没有可见窗口时用，
        // 同进程里还有个 174x197 的隐藏辅助窗（标题 Weixin），按面积取最大的那个。
        AppWindow? hidden = null;
        long hiddenArea = 0;
        Native.EnumWindows((h, _) =>
        {
            Native.GetWindowThreadProcessId(h, out var pid);
            if (!ids.Contains(pid) || Native.GetWindow(h, Native.GW_OWNER) != IntPtr.Zero) return true;
            var ex = Native.GetWindowLongPtr(h, Native.GWL_EXSTYLE).ToInt64();
            if ((ex & (Native.WS_EX_TOOLWINDOW | 0x08000000L)) != 0) return true;
            var key = new StringBuilder(128);
            Native.GetClassName(h, key, key.Capacity);
            var cls = key.ToString();
            if (cls.Contains("TrayIcon", StringComparison.OrdinalIgnoreCase)) return true;
            var style = Native.GetWindowLongPtr(h, Native.GWL_STYLE).ToInt64();
            var sizable = (style & 0x00040000L) != 0; // WS_THICKFRAME
            var title = new StringBuilder(64);
            Native.GetWindowText(h, title, title.Capacity);
            bool main = title.ToString() is "微信" or "WeChat" or "Weixin";
            if (!sizable && title.Length == 0 && !cls.Contains("Login", StringComparison.OrdinalIgnoreCase)) return true;
            var rank = Rank(cls, sizable, main);
            if (!Native.IsWindowVisible(h))
            {
                if (rank == 3 && Native.GetWindowRect(h, out var wr) && wr.Width > 0 && wr.Height > 0)
                {
                    var area = (long)wr.Width * wr.Height;
                    if (area > hiddenArea)
                    {
                        hiddenArea = area;
                        hidden = new AppWindow(h, exe, "微信", Native.IsIconic(h));
                    }
                }
                return true;
            }
            if (rank < best) return true;
            if (rank > best) { choices.Clear(); best = rank; }
            choices.Add(new AppWindow(h, exe, "微信", Native.IsIconic(h)));
            return true;
        }, IntPtr.Zero);
        if (choices.Count == 0 && hidden != null) choices.Add(hidden);
        return (choices, true);
    }

    // ---------------- 从后台唤醒（点 ✕ 藏起来之后）----------------
    //
    // 实测（微信 4.x / Weixin.exe，Qt 窗口）：点 ✕ 后主窗口句柄还在、位置没变，只是 IsWindowVisible=false
    // （不是最小化）。这时直接 ShowWindow(SW_SHOWNORMAL)+SetForegroundWindow 能把窗口壳显示出来、
    // 也能到前台，但画面是整块白板 —— 微信不重绘。真正让它重新显示并画出内容的是给它的托盘回调窗口
    // 发它自己注册的回调消息（LOWORD(lParam)=WM_LBUTTONDBLCLK，等价于用户双击托盘图标）：
    // 实测约 280ms 后窗口可见且画面完整，甚至不需要先 ShowWindow。
    // 微信窗口的"假装已关闭"状态没有别的出口（没有可点到的主窗口、Dock 枚举也看不到隐藏窗），
    // 所以这条路径只在"窗口隐藏"时走；可见/最小化的处理不变。

    /// <summary>托盘双击时系统发给回调窗口的 lParam 低位（WM_LBUTTONDBLCLK）。</summary>
    private const int WM_LBUTTONDBLCLK = 0x0203;
    /// <summary>发完托盘回调后等微信自己把窗口显示出来的上限（毫秒）。实测 ~280ms。</summary>
    private const int WakeTrayWaitMs = 900;
    /// <summary>托盘回调没反应、退到 ShowWindow 后等窗口可见的上限（毫秒）。</summary>
    private const int WakeFallbackWaitMs = 400;

    /// <summary>
    /// 把"藏进后台"的微信主窗口唤回屏幕。异步：PostMessage 是异步的，要等微信自己把窗口显示出来。
    /// 先走托盘回调（微信才重绘）；找不到托盘图标或回调没反应，再退回 ShowWindow 兜底（至少窗口壳出来）。
    /// 返回是否最终变成可见窗口。
    /// </summary>
    internal static async Task<bool> WakeAsync(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !Native.IsWindow(hwnd)) return false;
        if (Native.IsWindowVisible(hwnd) && !Native.IsIconic(hwnd))
        {
            // 已经可见：只补置前，别再 ShowWindow 一次（会把刚画好的界面打回白板）
            if (Native.GetForegroundWindow() != hwnd) RunningApps.Activate(hwnd);
            return true;
        }
        var thread = Native.GetWindowThreadProcessId(hwnd, out var pid);
        if (thread == 0 || pid == 0) return false;

        var icon = await Task.Run(() => FindTrayIcon(pid)).ConfigureAwait(false);
        if (icon != null)
        {
            RunLog.AppendFly($"wechat: wake hwnd={hwnd} via tray cb=0x{icon.CallbackMessage:X} id={icon.Id}");
            Native.PostMessageW(icon.TrayHwnd, icon.CallbackMessage, (IntPtr)icon.Id, (IntPtr)WM_LBUTTONDBLCLK);
            if (await WaitVisibleAsync(hwnd, WakeTrayWaitMs).ConfigureAwait(false))
            {
                if (Native.GetForegroundWindow() != hwnd) RunningApps.Activate(hwnd);
                RunLog.AppendFly($"wechat: wake ok hwnd={hwnd} via tray");
                return true;
            }
            RunLog.AppendFly($"wechat: wake tray callback no effect hwnd={hwnd}, fallback ShowWindow");
        }
        else
        {
            RunLog.AppendFly($"wechat: wake tray icon not found pid={pid}, fallback ShowWindow");
        }

        // 兜底：至少把窗口壳显示出来（画面可能仍是白板，但界面可见、点得到）
        RunningApps.Activate(hwnd);
        var visible = await WaitVisibleAsync(hwnd, WakeFallbackWaitMs).ConfigureAwait(false);
        RunLog.AppendFly($"wechat: wake fallback hwnd={hwnd} visible={visible}");
        return visible;
    }

    /// <summary>和微信主窗口同进程的托盘图标：回调窗口句柄 / 图标 id / 回调消息都在它上面。</summary>
    private static TrayIcons.TrayIcon? FindTrayIcon(uint pid)
    {
        try
        {
            foreach (var icon in TrayIcons.Enumerate())
            {
                if (icon.Pid != pid || icon.TrayHwnd == IntPtr.Zero || icon.CallbackMessage == 0) continue;
                return icon;
            }
        }
        catch { /* 枚举失败：当作找不到，走 ShowWindow 兜底 */ }
        return null;
    }

    /// <summary>轮询等窗口变成"可见且没最小化"（回调消息是 Post 出去的，发完窗口还没出现）。</summary>
    private static async Task<bool> WaitVisibleAsync(IntPtr hwnd, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (true)
        {
            if (!Native.IsWindow(hwnd)) return false;
            if (Native.IsWindowVisible(hwnd) && !Native.IsIconic(hwnd)) return true;
            if (sw.ElapsedMilliseconds >= timeoutMs) return false;
            await Task.Delay(30).ConfigureAwait(false);
        }
    }
}
