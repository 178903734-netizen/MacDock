using System.Threading;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MacDockPrototype;

/// <summary>Windows 任务栏的隐藏/恢复。退出、异常、以及守护进程都会恢复，避免任务栏永久消失。</summary>
internal static class Taskbar
{
    private static EventWaitHandle? _restoreBar;

    public static IntPtr FindBar()
    {
        var h = Native.FindWindowW("Shell_TrayWnd", null);
        return h != IntPtr.Zero ? h : Native.FindWindowW("Shell_SecondaryTrayWnd", null);
    }

    /// <summary>
    /// 取任务栏的 AppBar 状态（ABS_AUTOHIDE=自动隐藏 / ABS_ALWAYSONTOP）。
    /// 任务栏只是被 ShowWindow(SW_HIDE) 藏起来时，它的 AppBar 仍占着工作区底部那一条；
    /// 临时置成自动隐藏（ABS_AUTOHIDE）后，shell 会把任务栏的占位收到 0，工作区才能放到整屏。
    /// </summary>
    public static int GetAppBarState()
    {
        var h = FindBar();
        if (h == IntPtr.Zero) return 0;
        try
        {
            var data = new Native.APPBARDATA
            {
                cbSize = Marshal.SizeOf<Native.APPBARDATA>(),
                hWnd = h,
            };
            return (int)Native.SHAppBarMessage(Native.ABM_GETSTATE, ref data).ToInt64();
        }
        catch { return 0; }
    }

    public static bool SetAppBarState(int state)
    {
        var h = FindBar();
        if (h == IntPtr.Zero) return false;
        try
        {
            var data = new Native.APPBARDATA
            {
                cbSize = Marshal.SizeOf<Native.APPBARDATA>(),
                hWnd = h,
                lParam = new IntPtr(state),
            };
            return Native.SHAppBarMessage(Native.ABM_SETSTATE, ref data) != IntPtr.Zero;
        }
        catch { return false; }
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
        if (!visible && Native.IsWindowVisible(h)) _restoreBar?.Set();
        Native.ShowWindow(h, visible ? Native.SW_SHOW : Native.SW_HIDE);
        if (visible && Native.IsWindowVisible(h)) _restoreBar?.Reset();
    }

    /// <summary>只在"确实处于隐藏状态"时恢复，避免用户手动设置被覆盖。</summary>
    public static void EnsureVisible()
    {
        if (_restoreBar?.WaitOne(0) == false) return;
        if (!IsVisible()) SetVisible(true);
    }

    // 守护程序必须先取得主进程句柄，再允许主进程变更桌面。
    public static bool StartGuard()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return false;
            var token = Guid.NewGuid().ToString("N");
            var prefix = @"Local\MacDockPrototype.Guard." + token;
            using var ready = new EventWaitHandle(false, EventResetMode.ManualReset, prefix);
            _restoreBar = new EventWaitHandle(false, EventResetMode.ManualReset, prefix + ".bar");
            var psi = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true };
            if (string.Equals(System.IO.Path.GetFileName(exe), "dotnet.exe", StringComparison.OrdinalIgnoreCase))
                psi.ArgumentList.Add(typeof(Program).Assembly.Location);
            psi.ArgumentList.Add("--guard");
            psi.ArgumentList.Add(Environment.ProcessId.ToString());
            psi.ArgumentList.Add(token);
            using var child = Process.Start(psi);
            if (child != null && ready.WaitOne(TimeSpan.FromSeconds(15)) && !child.HasExited) return true;
            RunLog.AppendFly("guard: startup timeout or early exit");
        }
        catch (Exception ex) { RunLog.AppendFly("guard: startup failed " + ex.Message); }
        return false;
    }

    public static int RunGuard(int dockPid, string token)
    {
        if (!Guid.TryParseExact(token, "N", out _)) return 2;
        try
        {
            Native.EnsureDpiAware();
            var prefix = @"Local\MacDockPrototype.Guard." + token;
            using var ready = EventWaitHandle.OpenExisting(prefix);
            using var restore = EventWaitHandle.OpenExisting(prefix + ".bar");
            using var dock = Process.GetProcessById(dockPid);
            _ = dock.Handle;
            ready.Set();
            dock.WaitForExit();
            // 新一轮已经开始时，旧守护不能再动桌面和新一轮的恢复记录。
            using var recovery = new Mutex(false, Program.InstanceName, out var acquired);
            if (!acquired) return 0;
            for (var i = 0; restore.WaitOne(0) && i < 20 && !IsVisible(); i++)
            {
                SetVisible(true);
                Thread.Sleep(100);
            }
            DockWindow.RestoreWorkAreaIfLeaked(dockPid);
            BannerSuppressor.RestoreFromDisk();
            DesktopIcons.RestoreIfHiddenByUs();
            return 0;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly("guard: failed " + ex.Message);
            return 1;
        }
    }
}
