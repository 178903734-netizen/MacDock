using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Reflection;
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
        CloseRunning();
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
        var delay = 250;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                entry.ExtractToFile(target, true);
                if (attempt > 0) log?.Invoke($"重试 {attempt} 次后解压成功：{Path.GetFileName(target)}");
                return;
            }
            catch (Exception ex) when (attempt < 4 && (ex is IOException || ex is UnauthorizedAccessException))
            {
                log?.Invoke($"解压 {Path.GetFileName(target)} 第 {attempt + 1} 次失败（{ex.GetType().Name}），{delay}ms 后重试");
                Thread.Sleep(delay);
                delay *= 2;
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

    /// <summary>先礼后兵：发 WM_CLOSE 让它走正常的退场动画（会恢复任务栏），4 秒不走再强杀。</summary>
    internal static void CloseRunning()
    {
        var procs = Process.GetProcessesByName(InstallInfo.ProcessName).ToList();
        if (procs.Count == 0) return;

        foreach (var p in procs)
        {
            try { p.CloseMainWindow(); } catch { }
        }

        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 4000 && procs.Any(p => !p.HasExited)) Thread.Sleep(120);

        foreach (var p in procs)
        {
            try
            {
                if (!p.HasExited) p.Kill(true);
            }
            catch { }
            p.Dispose();
        }

        // 等单实例锁释放，别让新装的程序一启动就"检测到已运行"而退出
        Thread.Sleep(400);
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
