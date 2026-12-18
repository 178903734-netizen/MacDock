using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using Microsoft.Win32;

namespace MacDockSetup;

/// <summary>安装 / 卸载会用到的固定名字，卸载程序里有一份同样的常量。</summary>
internal static class InstallInfo
{
    /// <summary>主程序 exe 文件名（和 prototype 工程的 AssemblyName 一致）。</summary>
    internal const string ExeName = "MacDockPrototype.exe";
    internal const string ProcessName = "MacDockPrototype";
    /// <summary>快捷方式显示名：避开桌面/开始菜单里已有的 MacDock（那个是第三方安装版）。</summary>
    internal const string ShortcutName = "MacDock Desktop";
    internal const string DisplayName = "MacDock Desktop";
    internal const string Publisher = "MacDock";
    /// <summary>注册表 Run 值名 + 卸载项子键名，和程序里的 AutoStart.ValueName 一致。</summary>
    internal const string RegName = "MacDockDesktop";
    internal const string UninstallerName = "MacDockUninstall.exe";
    /// <summary>
    /// 安装器自己的版本号 = 打包时的 version.txt（经 Directory.Build.props 注入程序集）。
    /// 不再写死：写死的话改了 version.txt 却忘改这里，卸载列表里显示的版本就和实际装的对不上。
    /// </summary>
    internal static string Version =>
        typeof(InstallInfo).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";

    internal static string DefaultInstallDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs", "MacDockDesktop");

    internal static string DesktopShortcut => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), ShortcutName + ".lnk");

    internal static string StartMenuFolder => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.Programs), ShortcutName);

    internal const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    internal const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + RegName;
}

/// <summary>
/// 真正的安装动作（界面版和 --silent 无人值守版走同一份代码，避免两条路各写一遍装出不一样的东西）。
/// 全部是用户级操作：文件进 LocalAppData、快捷方式进当前用户桌面/开始菜单、注册表只写 HKCU。
/// </summary>
internal static class Installer
{
    internal sealed class Options
    {
        public string Dir = InstallInfo.DefaultInstallDir;
        public bool? AutoStart; // 静默升级时保留已有设置
        public bool DesktopShortcut = true;
        public bool StartMenuShortcut = true;
    }

    /// <summary>
    /// 执行安装。probe/progress 可为 null（静默模式）。
    /// 抛异常表示失败，调用方负责提示。
    /// </summary>
    internal static void Run(Options opt, Action<string>? log = null, Action<string, int>? progress = null)
    {
        var dir = opt.Dir;
        progress?.Invoke("正在关闭正在运行的 MacDock…", 4);
        CloseRunning(log);
        log?.Invoke("运行中的 MacDock 已关闭（如有）");

        Directory.CreateDirectory(dir);

        progress?.Invoke("正在解压程序文件…", 12);
        using (var payload = Assembly.GetExecutingAssembly().GetManifestResourceStream("payload.zip")
                             ?? throw new InvalidOperationException("安装包损坏：缺少程序文件（payload.zip）"))
        using (var zip = new ZipArchive(payload, ZipArchiveMode.Read))
        {
            var total = Math.Max(1, zip.Entries.Count);
            var i = 0;
            foreach (var entry in zip.Entries)
            {
                if (!string.IsNullOrEmpty(entry.Name))
                {
                    var target = Path.Combine(dir, entry.FullName.Replace('/', Path.DirectorySeparatorChar));
                    var parent = Path.GetDirectoryName(target);
                    if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                    ExtractWithRetry(entry, target, log);
                }
                i++;
                if (i % 8 == 0 || i == zip.Entries.Count)
                {
                    var percent = 12 + (int)(i * 60.0 / total);
                    progress?.Invoke("正在解压程序文件… " + i + "/" + zip.Entries.Count, percent);
                }
            }
        }
        log?.Invoke("程序文件已解压到 " + dir);

        // 卸载程序（"添加或删除程序"指向它）
        using (var uninstaller = Assembly.GetExecutingAssembly().GetManifestResourceStream("MacDockUninstall.exe"))
        {
            if (uninstaller != null)
            {
                using var fs = File.Create(Path.Combine(dir, InstallInfo.UninstallerName));
                uninstaller.CopyTo(fs);
                log?.Invoke("已放置卸载程序 " + InstallInfo.UninstallerName);
            }
        }

        var exePath = Path.Combine(dir, InstallInfo.ExeName);
        if (!File.Exists(exePath)) throw new InvalidOperationException("解压后找不到 " + InstallInfo.ExeName);

        progress?.Invoke("正在创建快捷方式…", 76);
        if (opt.DesktopShortcut)
        {
            ShellLink.Create(InstallInfo.DesktopShortcut, exePath, "", exePath, dir, InstallInfo.DisplayName);
            log?.Invoke("桌面快捷方式：" + InstallInfo.DesktopShortcut);
        }
        if (opt.StartMenuShortcut)
        {
            Directory.CreateDirectory(InstallInfo.StartMenuFolder);
            ShellLink.Create(Path.Combine(InstallInfo.StartMenuFolder, InstallInfo.ShortcutName + ".lnk"),
                exePath, "", exePath, dir, InstallInfo.DisplayName);
            var un = Path.Combine(dir, InstallInfo.UninstallerName);
            if (File.Exists(un))
            {
                ShellLink.Create(Path.Combine(InstallInfo.StartMenuFolder, "卸载 " + InstallInfo.ShortcutName + ".lnk"),
                    un, "", un, dir, "卸载 " + InstallInfo.DisplayName);
            }
            log?.Invoke("开始菜单：" + InstallInfo.StartMenuFolder);
        }

        progress?.Invoke("正在写开机自启…", 88);
        // 开机自启交给主程序自己注册（"用户登录时"计划任务，失败会自动退回 Run 键）。
        // 安装器不再直接写 Run 键：两条路各写一遍会留下"任务 + Run 键"并存，开机两个进程抢单例锁。
        var autoStartArg = opt.AutoStart switch
        {
            true => "--install-autostart",
            false => "--remove-autostart",
            null => "--sync-autostart"
        };
        var autoStartCode = RunMainProgram(exePath, autoStartArg);
        log?.Invoke("开机自启：" + autoStartArg + " 退出码 " + autoStartCode +
                    (autoStartCode == 0 ? "" : "（自启设置未确认，详见 fly.log）"));

        progress?.Invoke("正在登记卸载信息…", 94);
        WriteUninstallEntry(dir, exePath);
        progress?.Invoke("完成", 100);
    }

    /// <summary>
    /// 解压单个文件，遇到文件锁/权限抖动就重试。
    ///
    /// 自动更新场景下这一步最容易失败：旧进程可能刚被关掉、句柄还没完全释放，
    /// 或者杀毒软件正在扫描刚落盘的文件 —— 第一次 ExtractToFile 会撞 IOException。
    /// 不重试的后果是整包安装失败，而 --silent 模式没有界面，用户只会看到"点了没反应"。
    /// </summary>
    private static void ExtractWithRetry(ZipArchiveEntry entry, string target, Action<string>? log)
    {
        // 旧进程退出时可能还在还原任务栏/工作区（实测退出序列可拖到 10 秒以上），
        // 期间 dll 句柄一直锁着；杀毒软件扫描也会让解压短暂失败。
        // 所以重试窗口给到约 20 秒（250+500+1000+2000+3000+4000+4000+5000），
        // 每次失败之间再看一眼是不是还有 MacDock 进程没退，有就顺手再关一次。
        var delays = new[] { 250, 500, 1000, 2000, 3000, 4000, 4000, 5000 };
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                entry.ExtractToFile(target, true);
                if (attempt > 0) log?.Invoke($"重试 {attempt} 次后解压成功：{Path.GetFileName(target)}");
                return;
            }
            catch (Exception ex) when (attempt < delays.Length && (ex is IOException || ex is UnauthorizedAccessException))
            {
                var delay = delays[attempt];
                log?.Invoke($"解压 {Path.GetFileName(target)} 第 {attempt + 1} 次失败（{ex.GetType().Name}），{delay}ms 后重试");
                if (attempt < 3) CloseRunning(log);
                Thread.Sleep(delay);
            }
        }
    }

    /// <summary>跑一下主程序的一个参数分支（--install-autostart / --remove-autostart），等它退出。</summary>
    private static int RunMainProgram(string exePath, string args)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exePath, args) { UseShellExecute = false });
            if (p == null) return -1;
            if (!p.WaitForExit(30000))
            {
                try { p.Kill(true); } catch { }
                return -2;
            }
            return p.ExitCode;
        }
        catch
        {
            return -3;
        }
    }

    private static void WriteUninstallEntry(string dir, string exePath)
    {
        using var key = Registry.CurrentUser.CreateSubKey(InstallInfo.UninstallKey, true);
        if (key == null) return;
        var uninstaller = Path.Combine(dir, InstallInfo.UninstallerName);
        key.SetValue("DisplayName", InstallInfo.DisplayName + "（桌面 Dock）", RegistryValueKind.String);
        key.SetValue("DisplayVersion", InstallInfo.Version, RegistryValueKind.String);
        key.SetValue("Publisher", InstallInfo.Publisher, RegistryValueKind.String);
        key.SetValue("DisplayIcon", exePath + ",0", RegistryValueKind.String);
        key.SetValue("InstallLocation", dir, RegistryValueKind.String);
        key.SetValue("UninstallString", "\"" + uninstaller + "\"", RegistryValueKind.String);
        key.SetValue("QuietUninstallString", "\"" + uninstaller + "\" /quiet", RegistryValueKind.String);
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);

        try
        {
            var bytes = Directory.GetFiles(dir, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length);
            key.SetValue("EstimatedSize", (int)(bytes / 1024), RegistryValueKind.DWord);
        }
        catch { /* 估算大小失败无所谓 */ }
    }

    internal static bool IsRunning(out string path)
    {
        path = "";
        foreach (var p in Process.GetProcessesByName(InstallInfo.ProcessName))
        {
            try
            {
                path = p.MainModule?.FileName ?? "";
                return true;
            }
            catch { return true; }
        }
        return false;
    }

    /// <summary>
    /// 先礼后兵：发 WM_CLOSE 让它走正常退场（会恢复任务栏和 AppBar 工作区），
    /// 等它自己走完（最长 25 秒；实测旧版退出序列能拖到 15 秒上下，以前只等 4 秒，
    /// 旧进程还活着就去解压 dll，直接 IOException 失败）。
    /// 还不走的只强杀主进程（不带进程树）：守护进程 --guard 要等主进程退出后恢复任务栏，杀了它任务栏就没人管了。
    /// 最后等到进程真的消失、单实例锁释放再返回。
    /// </summary>
    internal static void CloseRunning(Action<string>? log = null)
    {
        var procs = Process.GetProcessesByName(InstallInfo.ProcessName).ToList();
        if (procs.Count == 0) return;

        // 有主窗口的是 Dock 本体；守护进程 --guard 没有窗口，等 Dock 退出后自己还原任务栏再退出。
        // 强杀时只能杀 Dock：把守护进程一起杀了，任务栏就没人恢复了。
        var main = procs.Where(HasWindow).ToList();
        if (main.Count == 0)
        {
            // 窗口句柄读不出来时退回"启动最早的那个是 Dock"
            var oldest = procs.OrderBy(p => StartTimeSafe(p)).First();
            main.Add(oldest);
        }

        foreach (var p in procs)
        {
            try { if (HasWindow(p)) p.CloseMainWindow(); } catch { }
        }

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 25000 && procs.Any(p => !HasExitedSafe(p))) Thread.Sleep(150);
        var waited = sw.ElapsedMilliseconds;

        foreach (var p in main)
        {
            if (HasExitedSafe(p)) continue;
            log?.Invoke($"旧进程 pid={p.Id} 在 {waited}ms 内未自行退出，强制结束");
            try
            {
                p.Kill();
                if (!p.WaitForExit(8000) && !HasExitedSafe(p))
                {
                    log?.Invoke($"强制结束后 pid={p.Id} 仍未退出");
                    try { p.Kill(true); } catch { }
                    p.WaitForExit(3000);
                }
            }
            catch (Exception ex)
            {
                log?.Invoke($"结束旧进程 pid={p.Id} 失败：{ex.GetType().Name} {ex.Message}");
            }
        }

        // Dock 退出后守护进程要还原任务栏/工作区，通常 1~3 秒内自己退；给它时间，别抢在它前面杀
        sw.Restart();
        while (sw.ElapsedMilliseconds < 12000 && procs.Any(p => !HasExitedSafe(p))) Thread.Sleep(150);
        foreach (var p in procs)
        {
            if (HasExitedSafe(p)) continue;
            log?.Invoke($"守护进程 pid={p.Id} 12 秒内未退出，强制结束");
            try { p.Kill(); p.WaitForExit(3000); } catch { }
        }
        foreach (var p in procs) p.Dispose();

        // 等进程和单实例锁彻底释放
        sw.Restart();
        var remaining = Process.GetProcessesByName(InstallInfo.ProcessName);
        while (sw.ElapsedMilliseconds < 5000 && remaining.Length > 0)
        {
            foreach (var p in remaining) p.Dispose();
            Thread.Sleep(150);
            remaining = Process.GetProcessesByName(InstallInfo.ProcessName);
        }
        if (remaining.Length > 0)
            log?.Invoke($"仍有 {remaining.Length} 个 MacDockPrototype 进程未退出：{string.Join(",", remaining.Select(p => p.Id))}");
        foreach (var p in remaining) p.Dispose();
        Thread.Sleep(400);
    }

    private static bool HasWindow(Process p)
    {
        try { return p.MainWindowHandle != IntPtr.Zero; }
        catch { return false; }
    }

    private static DateTime StartTimeSafe(Process p)
    {
        try { return p.StartTime; }
        catch { return DateTime.MaxValue; }
    }

    private static bool HasExitedSafe(Process p)
    {
        try { return p.HasExited; }
        catch { return true; }
    }

    /// <summary>
    /// 安装失败后的自愈：从 update-state.json 找到更新前的备份目录，还原回安装目录并重新拉起旧版。
    /// 只在自动更新场景有备份可还原；没有备份时只要原 exe 还在也照常拉起（总比绑定失败后桌面上什么都没有强）。
    /// 返回是否拉起了程序。
    /// </summary>
    internal static bool RecoverFromBackup(string installDir, Action<string>? log)
    {
        var appDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MacDockPrototype");
        var statePath = Path.Combine(appDir, "update-state.json");
        var backupDir = "";
        try
        {
            if (File.Exists(statePath))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(statePath));
                var root = doc.RootElement;
                var stDir = root.TryGetProperty("installDir", out var a) ? a.GetString() ?? "" : "";
                var stBackup = root.TryGetProperty("backupDir", out var b) ? b.GetString() ?? "" : "";
                if (stDir.Length > 0 && SamePath(stDir, installDir)) backupDir = stBackup;
            }
        }
        catch (Exception ex)
        {
            log?.Invoke("读取更新状态失败：" + ex.Message);
        }

        var restored = false;
        if (backupDir.Length > 0 && File.Exists(Path.Combine(backupDir, InstallInfo.ExeName)))
        {
            restored = RestoreDirectory(backupDir, installDir, log);
            log?.Invoke((restored ? "已从备份恢复旧版本：" : "从备份恢复旧版本失败：") + backupDir);
        }
        else
        {
            log?.Invoke("没有找到可用的旧版本备份（状态：" + (backupDir.Length > 0 ? backupDir : "无") + "）");
        }

        var exe = Path.Combine(installDir, InstallInfo.ExeName);
        if ((restored || File.Exists(exe)) && File.Exists(exe))
        {
            try
            {
                Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WorkingDirectory = installDir });
                log?.Invoke("已重新拉起旧版本：" + exe);
                return true;
            }
            catch (Exception ex)
            {
                log?.Invoke("重新拉起失败：" + ex.Message);
            }
        }
        else log?.Invoke("安装目录里没有可拉起的程序：" + exe);
        return false;
    }

    private static bool SamePath(string a, string b)
    {
        try
        {
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(a))
                .Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private static bool RestoreDirectory(string source, string target, Action<string>? log)
    {
        try
        {
            Directory.CreateDirectory(target);
            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                var dest = Path.Combine(target, Path.GetRelativePath(source, file));
                var parent = Path.GetDirectoryName(dest);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                var ok = false;
                for (var attempt = 0; attempt < 6 && !ok; attempt++)
                {
                    try { File.Copy(file, dest, true); ok = true; }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        log?.Invoke($"恢复 {Path.GetFileName(dest)} 第 {attempt + 1} 次失败（{ex.GetType().Name}），300ms 后重试");
                        Thread.Sleep(300);
                    }
                }
                if (!ok)
                {
                    log?.Invoke("恢复失败：" + dest);
                    return false;
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            log?.Invoke("恢复备份异常：" + ex.Message);
            return false;
        }
    }

    internal static bool DesktopRuntimePresent()
    {
        try
        {
            var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "dotnet", "shared", "Microsoft.WindowsDesktop.App");
            return Directory.Exists(root) &&
                   Directory.GetDirectories(root).Any(d => Path.GetFileName(d).StartsWith("8.", StringComparison.Ordinal));
        }
        catch { return false; }
    }
}
