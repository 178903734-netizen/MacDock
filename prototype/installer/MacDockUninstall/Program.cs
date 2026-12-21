using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace MacDockUninstall;

/// <summary>
/// 卸载程序：被 setup 装到安装目录里，"添加或删除程序"指向它。
/// 关掉正在跑的 MacDock（会先恢复任务栏）→ 删快捷方式 / 自启项 / 卸载项 → 按安装清单删文件。
///
/// 文件只删安装器写进 installed-files.txt 的那些（MacDock 自己装进去的），
/// 安装目录里别人的文件一律不动；目录删空了才删目录，还有东西就留着。
/// 用户设置（%LOCALAPPDATA%\MacDockPrototype：dock.json / settings.json / 背景图）默认保留，
/// 重装后 Dock 上的图标和设置还在——这是"卸载程序"而不是"清空用户数据"。
/// </summary>
internal static class Program
{
    private const string ExeName = "MacDockPrototype.exe";
    private const string ProcessName = "MacDockPrototype";
    private const string ShortcutName = "MacDock Desktop";
    private const string RegName = "MacDockDesktop";
    private const string UninstallerExe = "MacDockUninstall.exe";
    private const string ManifestName = "installed-files.txt";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + RegName;

    [STAThread]
    private static void Main(string[] args)
    {
        WinForms.Application.EnableVisualStyles();

        var quiet = args.Any(a => a.Equals("/quiet", StringComparison.OrdinalIgnoreCase) ||
                                  a.Equals("/s", StringComparison.OrdinalIgnoreCase) ||
                                  a.Equals("/silent", StringComparison.OrdinalIgnoreCase));

        var dir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (!File.Exists(Path.Combine(dir, ExeName)))
        {
            // 从别处直接双击时，按默认安装目录找
            var fallback = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "MacDockDesktop");
            if (File.Exists(Path.Combine(fallback, ExeName))) dir = fallback;
        }

        // 主程序不在这个目录 = 这里不是安装目录（比如把卸载 exe 单独拷到别处双击）。
        // 以前不拦：接着会把当前文件夹整个删空，连别人的文件一起带走 —— 现在直接停手，什么都不删。
        if (!File.Exists(Path.Combine(dir, ExeName)))
        {
            if (!quiet)
            {
                WinForms.MessageBox.Show(
                    "这个文件夹里没有找到 " + ExeName + "：\n  " + dir +
                    "\n\n它看起来不是 MacDock 的安装目录，已停止卸载，没有删除任何文件。\n" +
                    "请从「设置 → 应用」或开始菜单里的「卸载 " + ShortcutName + "」再试一次。",
                    "卸载 " + ShortcutName, WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Warning);
            }
            return;
        }

        if (!quiet)
        {
            var ans = WinForms.MessageBox.Show(
                "确定要卸载 " + ShortcutName + " 吗？\n\n" +
                "· 会关闭正在运行的 MacDock（自动恢复 Windows 任务栏）\n" +
                "· 只会删除 MacDock 自己装进去的文件（安装目录：" + dir + "）\n" +
                "· 这个文件夹里其他文件不会动\n" +
                "· 你的 Dock 图标和设置会保留（重装后还在）",
                "卸载 " + ShortcutName,
                WinForms.MessageBoxButtons.YesNo, WinForms.MessageBoxIcon.Question,
                WinForms.MessageBoxDefaultButton.Button2);
            if (ans != WinForms.DialogResult.Yes) return;
        }

        var log = new List<string>();
        try
        {
            CloseRunning(log);

            // 快捷方式
            var desktop = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                ShortcutName + ".lnk");
            DeleteFile(desktop, log);

            var startMenu = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                ShortcutName);
            if (Directory.Exists(startMenu))
            {
                try
                {
                    Directory.Delete(startMenu, true);
                    log.Add("已删除开始菜单文件夹：" + startMenu);
                }
                catch (Exception ex) { log.Add("开始菜单删除失败：" + ex.Message); }
            }

            // 自启：先让主程序自己删掉"登录时"计划任务（任务名和标记只有它知道），再删 Run 键兜底
            var mainExe = Path.Combine(dir, ExeName);
            if (File.Exists(mainExe))
            {
                try
                {
                    using var p = Process.Start(new ProcessStartInfo(mainExe, "--cleanup-autostart") { UseShellExecute = false });
                    if (p != null && p.WaitForExit(30000)) log.Add(p.ExitCode == 0 ? "已移除登录自启计划任务" : $"移除登录自启计划任务失败（退出码 {p.ExitCode}）");
                    else
                    {
                        try { p?.Kill(true); } catch { }
                        log.Add("移除登录自启计划任务超时");
                    }
                }
                catch (Exception ex) { log.Add("移除登录自启计划任务失败：" + ex.Message); }
            }

            // 注册表
            DeleteRegistryValue(Registry.CurrentUser, RunKey, RegName, log);
            try
            {
                Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false);
                log.Add("已删除卸载登记项");
            }
            catch (Exception ex) { log.Add("卸载登记项删除失败：" + ex.Message); }

            // ── 文件：只删安装清单里列的，目录里别的东西一律留着 ──
            var self = Process.GetCurrentProcess().MainModule?.FileName ?? Path.Combine(dir, UninstallerExe);
            var manifestPath = Path.Combine(dir, ManifestName);
            var targets = new List<string>();
            if (File.Exists(manifestPath))
            {
                try
                {
                    foreach (var line in File.ReadAllLines(manifestPath))
                    {
                        var rel = line.Trim();
                        if (rel.Length == 0) continue;
                        if (!IsInsideDir(dir, rel))
                        {
                            log.Add("清单里这条路径不在安装目录内，已跳过：" + rel);
                            continue;
                        }
                        targets.Add(Path.Combine(dir, rel));
                    }
                }
                catch (Exception ex) { log.Add("读安装清单失败：" + ex.Message); }
            }
            else
            {
                // 旧版本装的还没写过清单：只删一眼能认出是 MacDock 的文件，其余不碰
                foreach (var f in Directory.GetFiles(dir))
                {
                    if (Path.GetFileName(f).StartsWith("MacDock", StringComparison.OrdinalIgnoreCase)) targets.Add(f);
                }
                log.Add("没有安装清单，只删除了 MacDock 开头的文件，其余保留");
            }

            foreach (var f in targets)
            {
                if (string.Equals(f, self, StringComparison.OrdinalIgnoreCase)) continue;  // 自己由 cmd 在退出后删
                DeleteFile(f, log);
            }
            DeleteFile(manifestPath, log);
            RemoveEmptySubDirs(dir, targets, log);

            // 目录里还有别人的东西 → 保留目录；只剩自己的话由 cmd 删自己 + 删空目录
            var leftovers = Directory.Exists(dir)
                ? Directory.GetFileSystemEntries(dir)
                    .Where(p => !string.Equals(p, self, StringComparison.OrdinalIgnoreCase)).ToList()
                : new List<string>();
            if (leftovers.Count > 0)
            {
                log.Add("安装目录里还有 " + leftovers.Count + " 项不是 MacDock 的东西，已保留：" + dir);
                log.Add("（确认不需要的话你手动删就行）");
            }
            else log.Add("已安排删除安装目录");

            if (!quiet)
            {
                WinForms.MessageBox.Show(
                    string.Join(Environment.NewLine, log) +
                    Environment.NewLine + Environment.NewLine + "卸载完成。你的 Dock 设置保留在：" +
                    Environment.NewLine + Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MacDockPrototype"),
                    "卸载 " + ShortcutName, WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Information);
            }

            // 自删必须排在提示框之后：cmd 只等 3 秒就 del，对话框还开着时 exe 正被本进程占着、
            // 删不掉 —— 卸载器就留在目录里了（实测卸载后安装目录还剩一个 MacDockUninstall.exe）。
            ScheduleSelfDelete(dir, self);
        }
        catch (Exception ex)
        {
            if (!quiet)
            {
                WinForms.MessageBox.Show("卸载过程中出错：" + ex.Message, "卸载 " + ShortcutName,
                    WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Error);
            }
        }
    }

    private static void DeleteFile(string path, List<string> log)
    {
        try
        {
            if (!File.Exists(path)) return;
            File.Delete(path);
            log.Add("已删除：" + path);
        }
        catch (Exception ex) { log.Add("删除失败 " + path + "：" + ex.Message); }
    }

    private static void DeleteRegistryValue(RegistryKey root, string keyPath, string valueName, List<string> log)
    {
        try
        {
            using var key = root.OpenSubKey(keyPath, true);
            if (key?.GetValue(valueName) == null) return;
            key.DeleteValue(valueName, false);
            log.Add("已删除注册表值 " + keyPath + "\\" + valueName);
        }
        catch (Exception ex) { log.Add("注册表删除失败：" + ex.Message); }
    }

    /// <summary>
    /// 先礼后兵地关掉正在跑的 MacDock。
    /// Dock 正常退场会做一整套还原：把台前调度挪走的窗口放回原位、恢复 Windows 任务栏、
    /// 恢复被它隐藏的桌面图标、还原工作区……所以必须让它自己走完。
    /// 以前这里只等 4 秒就 Kill(true) 连守护进程一起杀：退出序列被打断，
    /// 任务栏、桌面图标、被挪走的窗口全都没恢复（用户实测反映）。
    /// 现在和安装器一样：等它自己走（最长 25 秒）；实在不走只强杀 Dock 本体（不带进程树），
    /// 给守护进程留时间还原任务栏；最后还有一道兜底。
    /// </summary>
    private static void CloseRunning(List<string> log)
    {
        var procs = Process.GetProcessesByName(ProcessName).ToList();
        if (procs.Count == 0)
        {
            EnsureDesktopRestored(log);
            return;
        }

        // 有主窗口的是 Dock 本体；守护进程 --guard 没有窗口，等 Dock 退出后自己还原任务栏再退出。
        var main = procs.Where(HasWindow).ToList();
        if (main.Count == 0) main.Add(procs.OrderBy(StartTimeSafe).First());

        // 1) 首选显式退出通道：跑 MacDockPrototype.exe --quit，让已在跑的实例收到命名事件后
        //    走 RequestExit —— 和托盘「退出 MacDock」同一条退场序列（还原任务栏、桌面图标、调度台挪走的窗口）。
        var sw = Stopwatch.StartNew();
        if (TryQuitChannel(log))
            while (sw.ElapsedMilliseconds < 12000 && procs.Any(p => !HasExitedSafe(p))) Thread.Sleep(150);

        // 2) 还不走（老版本不认 --quit，或通道没送到）：
        //    给 Dock 真正的 WPF 主窗口（标题 "MacDock Prototype"）发 WM_CLOSE。
        //    不能用 Process.CloseMainWindow()：它按 MainWindowHandle 找窗口 —— 实测那拿到的是本进程另一个
        //    顶层窗口（关掉它进程还在、Dock 收不到退场信号），等满 25 秒被迫强杀，窗口就永远留在原地。
        if (procs.Any(p => !HasExitedSafe(p)))
        {
            var dock = Native.FindWindowW(null, "MacDock Prototype");
            if (dock != IntPtr.Zero)
            {
                Native.PostMessageW(dock, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero);
                log.Add("已请 MacDock 主窗口正常退出");
            }
            else
            {
                foreach (var p in procs)
                {
                    try { if (HasWindow(p)) p.CloseMainWindow(); } catch { }
                }
            }
        }

        sw.Restart();
        while (sw.ElapsedMilliseconds < 25000 && procs.Any(p => !HasExitedSafe(p))) Thread.Sleep(150);
        var waited = sw.ElapsedMilliseconds;

        foreach (var p in main)
        {
            if (HasExitedSafe(p)) continue;
            log.Add($"MacDock 进程 pid={p.Id} 在 {waited}ms 内未自行退出，强制结束");
            try
            {
                p.Kill();
                if (!p.WaitForExit(8000) && !HasExitedSafe(p))
                {
                    log.Add($"强制结束后 pid={p.Id} 仍未退出");
                    try { p.Kill(true); } catch { }
                    p.WaitForExit(3000);
                }
            }
            catch (Exception ex) { log.Add($"结束进程 pid={p.Id} 失败：{ex.GetType().Name} {ex.Message}"); }
        }

        // Dock 退出后守护进程要还原任务栏/工作区，通常 1~3 秒内自己退；给它时间，别抢在它前面杀
        sw.Restart();
        while (sw.ElapsedMilliseconds < 12000 && procs.Any(p => !HasExitedSafe(p))) Thread.Sleep(150);
        foreach (var p in procs)
        {
            if (HasExitedSafe(p)) continue;
            log.Add($"守护进程 pid={p.Id} 12 秒内未退出，强制结束");
            try { p.Kill(); p.WaitForExit(3000); } catch { }
        }
        foreach (var p in procs) p.Dispose();

        // 等进程和单实例锁彻底释放
        sw.Restart();
        var remaining = Process.GetProcessesByName(ProcessName);
        while (sw.ElapsedMilliseconds < 5000 && remaining.Length > 0)
        {
            foreach (var p in remaining) p.Dispose();
            Thread.Sleep(150);
            remaining = Process.GetProcessesByName(ProcessName);
        }
        foreach (var p in remaining) p.Dispose();
        Thread.Sleep(400);

        EnsureDesktopRestored(log);
    }

    /// <summary>
    /// 显式退出通道：跑 MacDockPrototype.exe --quit（新版本支持）。它会 Set 命名事件
    /// MacDock_Quit，已跑实例收到后走 RequestExit（和托盘「退出 MacDock」同一条退场序列）。
    /// 返回 true 表示已通知到。老版本不认这个参数（会当成第二次启动被单实例静默吞掉），返回 false 走兜底。
    /// </summary>
    private static bool TryQuitChannel(List<string> log)
    {
        try
        {
            var exe = Path.Combine(
                AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), ExeName);
            if (!File.Exists(exe)) return false;
            using var q = Process.Start(new ProcessStartInfo(exe, "--quit") { UseShellExecute = false, CreateNoWindow = true });
            if (q == null) return false;
            if (!q.WaitForExit(10000)) { try { q.Kill(); } catch { } return false; }
            if (q.ExitCode != 0) return false;
            log.Add("已通过 --quit 通道请 MacDock 正常退出");
            return true;
        }
        catch (Exception ex) { log.Add("--quit 通道失败：" + ex.Message); return false; }
    }

    private static bool HasWindow(Process p)
    {
        try { return p.MainWindowHandle != IntPtr.Zero; } catch { return false; }
    }

    private static DateTime StartTimeSafe(Process p)
    {
        try { return p.StartTime; } catch { return DateTime.MaxValue; }
    }

    private static bool HasExitedSafe(Process p)
    {
        try { return p.HasExited; } catch { return true; }
    }

    /// <summary>
    /// 兜底：Dock 是被强杀的 / 守护进程也没来得及还原时，把 Windows 任务栏和桌面图标放回来。
    /// 正常退场时主程序自己已经还原好，这里看得到「已经可见」就什么都不做。
    /// 桌面图标只在「隐藏是我们干的」（有标记文件）时才恢复，用户自己在桌面右键关掉的不碰。
    /// </summary>
    private static void EnsureDesktopRestored(List<string> log)
    {
        try
        {
            var bar = Native.FindWindowW("Shell_TrayWnd", null);
            if (bar == IntPtr.Zero) bar = Native.FindWindowW("Shell_SecondaryTrayWnd", null);
            if (bar != IntPtr.Zero && !Native.IsWindowVisible(bar))
            {
                Native.ShowWindow(bar, 5);   // SW_SHOW
                log.Add("已恢复 Windows 任务栏");
            }
        }
        catch (Exception ex) { log.Add("恢复 Windows 任务栏失败：" + ex.Message); }

        try
        {
            var marker = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "MacDockPrototype", "desktop-icons-hidden.by-macdock");
            if (!File.Exists(marker)) return;
            var list = FindDesktopIconList();
            if (list != IntPtr.Zero && !Native.IsWindowVisible(list))
            {
                Native.ShowWindow(list, 8);   // SW_SHOWNA：只显示不抢焦点
                log.Add("已恢复桌面图标");
            }
            File.Delete(marker);
        }
        catch (Exception ex) { log.Add("恢复桌面图标失败：" + ex.Message); }
    }

    private static IntPtr FindDesktopIconList()
    {
        var progman = Native.FindWindowW("Progman", null);
        var def = progman == IntPtr.Zero ? IntPtr.Zero : Native.FindWindowExW(progman, IntPtr.Zero, "SHELLDLL_DefView", null);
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

    /// <summary>相对路径 rel 解析后是否还在安装目录 dir 里面（挡掉 ..\ 之类越界）。</summary>
    private static bool IsInsideDir(string dir, string rel)
    {
        try
        {
            if (Path.IsPathRooted(rel)) return false;
            var root = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            var full = Path.GetFullPath(Path.Combine(dir, rel));
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    /// <summary>清单里的文件删完后，把它们住过的空子目录也清掉（只碰清单涉及的、且已经空了的目录）。</summary>
    private static void RemoveEmptySubDirs(string dir, List<string> targets, List<string> log)
    {
        var root = Path.GetFullPath(dir).TrimEnd(Path.DirectorySeparatorChar);
        var pending = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var t in targets)
        {
            var p = Path.GetDirectoryName(t);
            while (!string.IsNullOrEmpty(p) &&
                   !string.Equals(Path.GetFullPath(p).TrimEnd(Path.DirectorySeparatorChar), root, StringComparison.OrdinalIgnoreCase) &&
                   IsInsideDir(dir, Path.GetRelativePath(dir, p)))
            {
                pending.Add(p);
                p = Path.GetDirectoryName(p);
            }
        }
        foreach (var sub in pending.OrderByDescending(s => s.Length))
        {
            try
            {
                if (Directory.Exists(sub) && !Directory.EnumerateFileSystemEntries(sub).Any())
                {
                    Directory.Delete(sub, false);
                    log.Add("已删除空目录：" + sub);
                }
            }
            catch (Exception ex) { log.Add("目录删除失败 " + sub + "：" + ex.Message); }
        }
    }

    /// <summary>
    /// cmd 等本进程退出后：删掉本 exe，再删安装目录 —— rmdir 不带 /s，只删空目录：
    /// 目录里还有别人的文件就留着，绝不连带删。
    /// </summary>
    private static void ScheduleSelfDelete(string dir, string self)
    {
        try
        {
            var psi = new ProcessStartInfo("cmd.exe",
                "/c ping -n 3 127.0.0.1 >nul & del /f /q \"" + self + "\" & rmdir \"" + dir + "\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            Process.Start(psi);
        }
        catch
        {
            // 删不掉就留着，用户还能手动删
        }
    }
}

/// <summary>Win32：卸载兜底恢复 Windows 任务栏 / 桌面图标可见性用到的几个调用。</summary>
internal static class Native
{
    internal const int SW_SHOW = 5;
    internal const int SW_SHOWNA = 8;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern IntPtr FindWindowW(string? lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern IntPtr FindWindowExW(IntPtr hWndParent, IntPtr hWndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    internal static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    internal static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    internal static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
}
