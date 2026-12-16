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
            RunLog.AppendFly($"wechat: activate hwnd={target.Hwnd} minimized={target.Minimized}");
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
        Native.EnumWindows((h, _) =>
        {
            Native.GetWindowThreadProcessId(h, out var pid);
            if (!ids.Contains(pid) || !Native.IsWindowVisible(h) ||
                Native.GetWindow(h, Native.GW_OWNER) != IntPtr.Zero) return true;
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
            if (rank < best) return true;
            if (rank > best) { choices.Clear(); best = rank; }
            choices.Add(new AppWindow(h, exe, "微信", Native.IsIconic(h)));
            return true;
        }, IntPtr.Zero);
        return (choices, true);
    }
}
