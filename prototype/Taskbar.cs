using System.Diagnostics;

namespace MacDockPrototype;

/// <summary>Windows 任务栏的隐藏/恢复。退出、异常、以及守护进程都会恢复，避免任务栏永久消失。</summary>
internal static class Taskbar
{
    public static IntPtr FindBar()
    {
        var h = Native.FindWindowW("Shell_TrayWnd", null);
        return h != IntPtr.Zero ? h : Native.FindWindowW("Shell_SecondaryTrayWnd", null);
    }

    public static bool IsVisible()
    {
        var h = FindBar();
        return h != IntPtr.Zero && Native.IsWindowVisible(h);
    }

    public static void SetVisible(bool visible)
    {
        var h = FindBar();
        if (h == IntPtr.Zero) return;
        Native.ShowWindow(h, visible ? Native.SW_SHOW : Native.SW_HIDE);
    }

    /// <summary>只在"确实处于隐藏状态"时恢复，避免用户手动设置被覆盖。</summary>
    public static void EnsureVisible()
    {
        var h = FindBar();
        if (h == IntPtr.Zero) return;
        if (!Native.IsWindowVisible(h)) Native.ShowWindow(h, Native.SW_SHOW);
    }

    /// <summary>启动一个同 exe 的看守进程：本进程一旦退出（含崩溃/被强杀），它负责把任务栏放回来。</summary>
    public static void StartGuard()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            Process.Start(new ProcessStartInfo(exe, "--guard " + Environment.ProcessId)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }
        catch
        {
            // 守护进程起不来不影响 Dock 本身
        }
    }

    /// <summary>--guard 模式：等 Dock 退出后恢复任务栏，然后自身退出（无窗口、无残留）。</summary>
    public static void RunGuard(int dockPid)
    {
        try
        {
            var p = Process.GetProcessById(dockPid);
            p.WaitForExit();
        }
        catch
        {
            // Dock 已经不在了，直接恢复
        }

        for (var i = 0; i < 20; i++)
        {
            if (IsVisible()) break;
            SetVisible(true);
            System.Threading.Thread.Sleep(100);
            if (IsVisible()) break;
        }

        // AppBar 注册在进程被强杀/崩溃时 shell 不会自动回收（实测：工作区会永久停在缩小后的值）。
        // 守护进程是"Dock 已经没了"之后唯一还活着的同源进程，这里必须把工作区恢复。
        DockWindow.RestoreWorkAreaIfLeaked();

        // 被强杀 / 崩溃时主进程来不及还原的「系统通知横幅」设置，也在这里按磁盘记录还原
        BannerSuppressor.RestoreFromDisk();

        // 控制中心「桌面文件」隐藏过的那一次也按磁盘标记恢复（用户自己在桌面右键关掉图标则不碰）
        DesktopIcons.RestoreIfHiddenByUs();
    }
}
