using System.IO;
using Microsoft.Win32;

namespace MacDockPrototype;

/// <summary>
/// 桌面文件（桌面图标）的一键隐藏 / 显示。
///
/// 只动资源管理器桌面那个图标列表本身（<c>SHELLDLL_DefView</c> 下的 <c>SysListView32 "FolderView"</c>），
/// 用 <c>ShowWindow</c> 切换可见性：不重启 explorer、不闪屏、壁纸不受影响（2026-12-09 探针实测：
/// 隐藏后 2.5 秒仍是隐藏，<c>SW_SHOWNA</c> 立刻恢复）。
///
/// 为什么不改注册表 <c>HideIcons</c>：那是用户"显示桌面图标"的系统设置，改它等于替用户改设置，
/// 而且一旦进程被强杀就再也回不去。这里只改运行时可见性，进程退出时按磁盘标记恢复自己隐藏过的那一次；
/// 用户自己在桌面右键关掉图标（<c>HideIcons=1</c>）的情况一律不碰。
/// </summary>
internal static class DesktopIcons
{
    public static event Action? VisibilityChanged;
    /// <summary>"这次隐藏是 MacDock 干的"标记文件：退出 / 守护进程据此决定要不要恢复。</summary>
    static string Marker => Path.Combine(RunLog.Dir, "desktop-icons-hidden.by-macdock");

    /// <summary>桌面图标列表的窗口句柄；资源管理器没跑或结构异常时返回 <see cref="IntPtr.Zero"/>。</summary>
    public static IntPtr FindListView()
    {
        // Progman 正常持有 SHELLDLL_DefView；"显示桌面"/explorer 重启后它可能挂到某个 WorkerW 下面，两处都找。
        var progman = Native.FindWindowW("Progman", null);
        var def = progman == IntPtr.Zero
            ? IntPtr.Zero
            : Native.FindWindowExW(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
        if (def == IntPtr.Zero)
        {
            var worker = IntPtr.Zero;
            while (true)
            {
                worker = Native.FindWindowExW(IntPtr.Zero, worker, "WorkerW", null);
                if (worker == IntPtr.Zero) break;
                def = Native.FindWindowExW(worker, IntPtr.Zero, "SHELLDLL_DefView", null);
                if (def != IntPtr.Zero) break;
            }
        }
        if (def == IntPtr.Zero) return IntPtr.Zero;

        var list = Native.FindWindowExW(def, IntPtr.Zero, "SysListView32", "FolderView");
        return list != IntPtr.Zero ? list : Native.FindWindowExW(def, IntPtr.Zero, "SysListView32", null);
    }

    /// <summary>桌面文件现在是不是看得见。找不到图标列表（explorer 没跑）时按"看得见"算，不去误报。</summary>
    public static bool IsVisible()
    {
        var list = FindListView();
        return list == IntPtr.Zero || Native.IsWindowVisible(list);
    }

    /// <summary>
    /// 隐藏 / 显示桌面文件。返回执行后的真实可见性（用 <see cref="IsVisible"/> 复核，不信 ShowWindow 的返回值）。
    /// 隐藏时写标记文件，恢复时删掉它 —— 只有 MacDock 隐藏过的那一次才会在退出时被恢复。
    /// </summary>
    public static bool SetVisible(bool visible)
    {
        var list = FindListView();
        if (list == IntPtr.Zero)
        {
            RunLog.AppendFly($"deskicons: set visible={visible} failed (icon list not found)");
            return IsVisible();
        }

        // SW_SHOWNA：只显示、不激活 —— 别让桌面抢走当前窗口的焦点
        Native.ShowWindow(list, visible ? Native.SW_SHOWNA : Native.SW_HIDE);
        var now = IsVisible();
        try
        {
            if (visible) File.Delete(Marker);
            else
            {
                Directory.CreateDirectory(RunLog.Dir);
                File.WriteAllText(Marker, DateTime.Now.ToString("o"));
            }
        }
        catch
        {
            // 标记写不了只影响"崩溃后能不能自动恢复"，不影响本次切换
        }
        RunLog.AppendFly($"deskicons: set visible={visible} -> now={now} hwnd=0x{list.ToInt64():X}");
        VisibilityChanged?.Invoke();
        return now;
    }

    /// <summary>
    /// 退出 / 守护进程调用：只有"隐藏是 MacDock 干的"才恢复，而且用户自己在桌面右键关了图标
    /// （注册表 <c>HideIcons=1</c>）时不碰 —— 那是用户的选择，不能被我们覆盖。
    /// </summary>
    public static void RestoreIfHiddenByUs()
    {
        try
        {
            if (!File.Exists(Marker)) return;
            if (UserHidIconsInShell())
            {
                RunLog.AppendFly("deskicons: restore skipped (user turned desktop icons off in shell)");
                File.Delete(Marker);
                return;
            }
            var list = FindListView();
            if (list != IntPtr.Zero && !Native.IsWindowVisible(list))
            {
                Native.ShowWindow(list, Native.SW_SHOWNA);
                RunLog.AppendFly($"deskicons: restored on exit visible={Native.IsWindowVisible(list)}");
            }
            File.Delete(Marker);
        }
        catch (System.Exception ex)
        {
            RunLog.AppendFly("deskicons: restore failed " + ex.Message);
        }
    }

    /// <summary>用户在桌面右键菜单里关掉了"显示桌面图标"（注册表 HideIcons=1）。</summary>
    static bool UserHidIconsInShell()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced");
            return key?.GetValue("HideIcons") is int v && v != 0;
        }
        catch
        {
            return false;
        }
    }
}
