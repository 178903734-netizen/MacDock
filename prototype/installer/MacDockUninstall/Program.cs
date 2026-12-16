using System.Diagnostics;
using System.IO;
using Microsoft.Win32;
using WinForms = System.Windows.Forms;

namespace MacDockUninstall;

/// <summary>
/// 卸载程序：被 setup 装到安装目录里，"添加或删除程序"指向它。
/// 关掉正在跑的 MacDock（会先恢复任务栏）→ 删快捷方式 / 自启项 / 卸载项 → 删文件。
/// 用户设置（%LOCALAPPDATA%\MacDockPrototype：dock.json / settings.json / 背景图）默认保留，
/// 重装后 Dock 上的图标和设置还在——这是"卸载程序"而不是"清空用户数据"。
/// </summary>
internal static class Program
{
    private const string ExeName = "MacDockPrototype.exe";
    private const string ProcessName = "MacDockPrototype";
    private const string ShortcutName = "MacDock Desktop";
    private const string RegName = "MacDockDesktop";
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\" + RegName;

    [STAThread]
    private static void Main(string[] args)
    {
        WinForms.Application.EnableVisualStyles();

        var quiet = args.Any(a => a.Equals("/quiet", StringComparison.OrdinalIgnoreCase) ||
                                  a.Equals("/s", StringComparison.OrdinalIgnoreCase));

        var dir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
        if (!File.Exists(Path.Combine(dir, ExeName)))
        {
            // 从别处直接双击时，按默认安装目录找
            var fallback = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Programs", "MacDockDesktop");
            if (File.Exists(Path.Combine(fallback, ExeName))) dir = fallback;
        }

        if (!quiet)
        {
            var ans = WinForms.MessageBox.Show(
                "确定要卸载 " + ShortcutName + " 吗？\n\n" +
                "· 会关闭正在运行的 MacDock（自动恢复 Windows 任务栏）\n" +
                "· 会删除安装目录：" + dir + "\n" +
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

            // 文件：本程序自己删不掉自己，交给 cmd 在退出后删整个目录
            var self = Process.GetCurrentProcess().MainModule?.FileName ?? "";
            var others = Directory.Exists(dir)
                ? Directory.GetFiles(dir).Where(f => !string.Equals(f, self, StringComparison.OrdinalIgnoreCase)).ToList()
                : new List<string>();
            foreach (var f in others) DeleteFile(f, log);
            foreach (var sub in Directory.Exists(dir)
                         ? Directory.GetDirectories(dir).ToList()
                         : new List<string>())
            {
                try { Directory.Delete(sub, true); } catch (Exception ex) { log.Add("目录删除失败：" + ex.Message); }
            }

            ScheduleSelfDelete(dir);
            log.Add("已安排删除安装目录");

            if (!quiet)
            {
                WinForms.MessageBox.Show(
                    string.Join(Environment.NewLine, log) +
                    Environment.NewLine + Environment.NewLine + "卸载完成。你的 Dock 设置保留在：" +
                    Environment.NewLine + Path.Combine(
                        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MacDockPrototype"),
                    "卸载 " + ShortcutName, WinForms.MessageBoxButtons.OK, WinForms.MessageBoxIcon.Information);
            }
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

    private static void CloseRunning(List<string> log)
    {
        var procs = Process.GetProcessesByName(ProcessName).ToList();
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
                log.Add("已关闭运行中的 MacDock（pid " + p.Id + "）");
            }
            catch { }
            p.Dispose();
        }
        Thread.Sleep(400);
    }

    /// <summary>cmd 等本进程退出后把整个安装目录删掉（含本 exe）。</summary>
    private static void ScheduleSelfDelete(string dir)
    {
        try
        {
            var psi = new ProcessStartInfo("cmd.exe",
                "/c ping -n 3 127.0.0.1 >nul & rmdir /s /q \"" + dir + "\"")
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
