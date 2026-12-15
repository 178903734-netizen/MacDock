using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32;

namespace MacDockPrototype;

/// <summary>
/// 开机自启：优先注册"用户登录时"的计划任务，失败再退回 HKCU\...\Run。
///
/// 为什么不能只用 Run 键：
///   Explorer 对 Run 键里的程序有一个内置排队——桌面摆好之后再等约 10 秒（StartupDelayInMSec，默认 10000）
///   才一个个启动。计划任务由任务计划程序在登录那一刻直接拉起，不走这条队。
///
/// 这份实现要避开的几个坑（都是"看起来配好了，其实更慢/更糟"的那种）：
///   1. 任务计划程序启动的进程默认优先级是 7（低于正常），而且子进程会继承它——
///      从 Dock 启动的 Edge、微信全都会变成"低于正常"。所以 XML 里必须写 Priority=4。
///   2. 默认"用电池时不启动 / 切到电池就停止"：笔记本拔着电开机 Dock 就不出来。
///   3. 默认"运行超过 72 小时就杀掉"：Dock 开机三天会无故消失。
///   4. 不能勾"最高权限"：否则 Dock 变管理员权限，它启动的所有程序都会是管理员权限。
///   5. 计划任务比 Explorer 的任务栏更早启动：程序必须自己等任务栏就绪（见 ShellReady.cs）。
///   6. 多个 Windows 用户装同一份软件时任务名不能重名：名字里带用户 SID。
///   7. "已注册"标记和任务本身会漂移（用户手删、安全软件清理、安装器重写 Run 键）：
///      启动时顺手清掉残留 Run 键，手动启动时核实任务还在不在。
///
/// 兼容旧接口：Sync() / Set(bool) / IsEnabled() / HasAnyEntry() / ValueName / ExePath / Command 都还在，
/// 设置中心和 App.OnStartup 的调用方式不用改。
/// </summary>
internal static class AutoStart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    /// <summary>值名和第三方 MacDock 的条目区分开，避免互相覆盖。</summary>
    internal const string ValueName = "MacDockDesktop";

    // 任务模式的"已注册"标记（和安装器的 InstallDir 放同一个键）：
    // 启动时只读一次注册表就知道要不要建任务，不用每次开机都拉起 schtasks.exe。
    private const string MarkerKey = @"Software\MacDockDesktop";
    private const string MarkerValue = "AutostartTask";
    private const string FailedValue = "AutostartTaskFailed";

    /// <summary>任务 XML 的版本号。以后改了 XML 内容就加一，老用户下次启动会自动重建任务。</summary>
    private const string Schema = "1";

    /// <summary>同一路径+版本连续失败到这个次数就不再自动重试（多半是安全软件长期拦截），等用户在设置里重新拨开关。</summary>
    private const int MaxAutoRetry = 3;

    /// <summary>计划任务传给程序的参数：程序据此知道"这次是登录自启"，走最快的接管路径。</summary>
    internal const string TaskArgs = "--autostart";

    private static readonly object Gate = new();

    /// <summary>当前进程的可执行路径（换安装目录后自动跟着变）。</summary>
    internal static string ExePath => Environment.ProcessPath ?? "";

    internal static string Command => string.IsNullOrEmpty(ExePath) ? "" : "\"" + ExePath + "\"";

    private static string Expected => Schema + "|" + ExePath;

    private static string? CurrentSid()
    {
        try
        {
            using var id = WindowsIdentity.GetCurrent();
            return id.User?.Value;
        }
        catch
        {
            return null;
        }
    }

    private static string? TaskName()
    {
        var sid = CurrentSid();
        return sid == null ? null : "MacDockAutostart-" + sid;
    }

    // ------------------------------------------------------------------ 对外接口

    /// <summary>开机自启此刻是不是已经指向本 exe（任务模式或 Run 键模式都算）。只读注册表，不拉进程。</summary>
    internal static bool IsEnabled() => TaskRegistered() || RunEntryMatches();

    /// <summary>有没有任何自启残留（任务标记或同名 Run 值，哪怕指向别的路径）。</summary>
    internal static bool HasAnyEntry()
    {
        try
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKey);
            if (run?.GetValue(ValueName) is string s && s.Length > 0) return true;
            using var mk = Registry.CurrentUser.OpenSubKey(MarkerKey);
            return mk?.GetValue(MarkerValue) != null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 开/关开机自启。返回 false = 连兜底的 Run 键都没写成（多半被安全软件拦了），调用方应把开关拨回去。
    /// 会同步拉起 schtasks.exe（约 100~300ms），调用方别放在 UI 线程上；启动路径上请用 Sync()。
    /// </summary>
    /// <param name="allowElevation">
    /// 普通权限创建任务失败时，是否弹一次 UAC 再试。默认 false：不打扰用户，直接退回 Run 键。
    /// 想让安装器"尽力拿到最快启动"的话，可以在安装时传 true。
    /// </param>
    internal static bool Set(bool on, bool allowElevation = false)
    {
        lock (Gate)
        {
            if (!on)
            {
                // 无条件删任务：标记丢了但任务还在时，不删就会"关了还自启 / 卸载后还自启"
                var taskRemoved = RemoveTask();
                var runRemoved = DeleteRunEntry();
                if (taskRemoved && runRemoved) ClearMarkers();
                return taskRemoved && runRemoved;
            }

            if (string.IsNullOrEmpty(ExePath)) return false;

            if (TryRegisterTask(allowElevation, out var detail))
            {
                WriteMarker(MarkerValue, Expected);
                ClearMarker(FailedValue);
                if (RunEntryExists() && !DeleteRunEntry())
                {
                    RunLog.AppendFly("autostart: stale Run entry remains after task registration");
                    return false;
                }
                RunLog.AppendFly("autostart: logon task registered " + detail);
                return true;
            }

            RunLog.AppendFly("autostart: logon task failed, fall back to Run key. " + detail);
            WriteMarker(FailedValue, Expected + "|" + (FailureCount() + 1));
            ClearMarker(MarkerValue);
            return WriteRunEntry();
        }
    }

    /// <summary>
    /// 启动时对齐一次。必须很快（它在 OnStartup 的同步路径上）：只读/写注册表，核实/建任务的活丢到后台。
    /// - 设置里关着：清掉残留。
    /// - 已经是任务模式：清掉残留 Run 键（否则每次开机两个进程抢单例锁）；手动启动时再核实任务还在不在。
    /// - 其余（刚装好 / 换了安装目录 / 任务 XML 升级）：先保证 Run 键兜底，再在后台建任务。
    /// </summary>
    internal static void Sync()
    {
        if (!AppSettings.Current.AutoStart)
        {
            if (HasAnyEntry()) _ = Task.Run(() => Set(false));
            return;
        }

        var logon = ShellReady.IsLogonLaunch();

        if (TaskRegistered())
        {
            // 安装器会重写 Run 键：任务和 Run 键并存时，赢的可能是 Run 键那个，于是又走回带动画的慢路径
            if (RunEntryExists()) DeleteRunEntry();

            // 标记只说"注册过"，不保证任务还在（用户手删 / 安全软件清理）。
            // 登录启动时任务显然刚跑过，不用核；手动启动时后台核一次，没了就重注册。
            if (!logon) _ = Task.Run(VerifyTaskOrReregister);
            return;
        }

        EnsureRunEntry();                          // 兜底：一次注册表写，几乎不花时间

        // 登录启动且失败过：先不重试（不占开机最忙的那一段），留给手动启动；
        // 连续失败到上限：不再自动重试，等用户在设置里重新拨开关（Set(false) 会把计数清掉）。
        var fails = FailureCount();
        if (fails >= MaxAutoRetry) return;
        if (logon && fails > 0) return;

        _ = Task.Run(async () =>
        {
            if (logon) await Task.Delay(TimeSpan.FromSeconds(20));      // 避开开机最忙的那一段
            if (AppSettings.Current.AutoStart) Set(true);               // 这 20 秒里用户可能已经关了
        });
    }

    // ------------------------------------------------------------------ 注册表（Run 键 / 标记）

    private static bool RunEntryMatches()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            var v = key?.GetValue(ValueName) as string;
            return !string.IsNullOrEmpty(v) && string.Equals(v.Trim(), Command, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>Run 键里有没有同名值（不管指向哪）。</summary>
    private static bool RunEntryExists()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            return key?.GetValue(ValueName) is string s && s.Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool WriteRunEntry()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, true);
            if (key == null || string.IsNullOrEmpty(Command)) return false;
            key.SetValue(ValueName, Command, RegistryValueKind.String);
            return RunEntryMatches();
        }
        catch
        {
            return false;
        }
    }

    private static void EnsureRunEntry()
    {
        if (!RunEntryMatches()) WriteRunEntry();
    }

    private static bool DeleteRunEntry()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, true);
            if (key == null) return false;
            if (key.GetValue(ValueName) != null) key.DeleteValue(ValueName, false);
            return key.GetValue(ValueName) == null;
        }
        catch
        {
            return false;
        }
    }

    private static bool TaskRegistered() => MarkerMatches(MarkerValue);

    private static bool MarkerMatches(string name)
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(MarkerKey);
            var v = key?.GetValue(name) as string;
            return !string.IsNullOrEmpty(v) && string.Equals(v, Expected, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static bool MarkerExists()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(MarkerKey);
            return key?.GetValue(MarkerValue) != null;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>同一路径+版本已经连续失败过几次（0 = 没失败过）。失败次数写在标记值的后半段。</summary>
    private static int FailureCount()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(MarkerKey);
            var v = key?.GetValue(FailedValue) as string;
            if (string.IsNullOrEmpty(v)) return 0;
            var prefix = Expected + "|";
            if (!v.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return 0;
            return int.TryParse(v[prefix.Length..], out var n) && n > 0 ? n : 1;
        }
        catch
        {
            return 0;
        }
    }

    private static void WriteMarker(string name, string value)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(MarkerKey, true);
            key?.SetValue(name, value, RegistryValueKind.String);
        }
        catch
        {
            // 标记写不进去的后果只是"下次启动又会尝试建一次任务"，不致命
        }
    }

    private static void ClearMarker(string name)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(MarkerKey, true);
            if (key?.GetValue(name) != null) key.DeleteValue(name, false);
        }
        catch
        {
            // 忽略
        }
    }

    private static void ClearMarkers()
    {
        ClearMarker(MarkerValue);
        ClearMarker(FailedValue);
    }

    // ------------------------------------------------------------------ 计划任务

    /// <summary>标记说任务已注册，但任务可能已被删掉。后台核实一次，不在就重注册。</summary>
    private static void VerifyTaskOrReregister()
    {
        var name = TaskName();
        if (name == null) return;
        var code = RunSchtasks($"/Query /TN \"{name}\"", elevated: false, out var detail);
        if (code == 0) return;
        RunLog.AppendFly($"autostart: logon task missing (exit={code}), re-registering. {detail}");
        if (AppSettings.Current.AutoStart) Set(true);
    }

    private static bool TryRegisterTask(bool allowElevation, out string detail)
    {
        detail = "";
        var sid = CurrentSid();
        var name = TaskName();
        if (sid == null || name == null)
        {
            detail = "cannot read user SID";
            return false;
        }
        if (!File.Exists(ExePath))
        {
            detail = "exe not found: " + ExePath;
            return false;
        }

        var tmp = Path.Combine(Path.GetTempPath(), "MacDockAutostart-" + Guid.NewGuid().ToString("N") + ".xml");
        try
        {
            // schtasks 要求 XML 是 UTF-16（带 BOM），和文件头里的 encoding="UTF-16" 一致
            File.WriteAllText(tmp, BuildTaskXml(sid), Encoding.Unicode);

            var args = $"/Create /TN \"{name}\" /XML \"{tmp}\" /F";
            var code = RunSchtasks(args, elevated: false, out detail);
            if (code != 0 && allowElevation)
            {
                var first = detail;
                code = RunSchtasks(args, elevated: true, out detail);
                detail = "unelevated: " + first + " | elevated: " + detail;
            }
            if (code != 0) detail = $"exit={code} {detail}";
            return code == 0;
        }
        catch (Exception ex)
        {
            detail = ex.Message;
            return false;
        }
        finally
        {
            try { File.Delete(tmp); } catch { /* 临时文件删不掉不影响 */ }
        }
    }

    private static bool RemoveTask()
    {
        var name = TaskName();
        if (name == null) return false;
        // 通过任务计划程序区分「已经不存在」与「权限不足」，不依赖本机语言。
        try
        {
            dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
            service.Connect();
            dynamic folder = service.GetFolder("\\");
            try
            {
                folder.DeleteTask(name, 0);
                _ = folder.GetTask(name);
                RunLog.AppendFly("autostart: task still present after deletion");
                return false;
            }
            catch (Exception ex) when (ex.HResult == unchecked((int)0x80070002))
            {
                return true;
            }
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"autostart: task removal failed {ex.HResult:X8}: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// 任务定义。关键项都在注释里说明了原因，改的时候同步把 Schema 加一。
    /// UserId 用 SID 而不是"域\用户名"：中文用户名、微软账户的显示名在这里都容易出幺蛾子，SID 永远准。
    /// </summary>
    private static string BuildTaskXml(string sid)
    {
        static string E(string s) => SecurityElement.Escape(s) ?? "";
        var exe = ExePath;
        var dir = Path.GetDirectoryName(exe) ?? "";

        return $@"<?xml version=""1.0"" encoding=""UTF-16""?>
<Task version=""1.2"" xmlns=""http://schemas.microsoft.com/windows/2004/02/mit/task"">
  <RegistrationInfo>
    <Description>MacDock 登录自启。登录时立刻启动，不经过 Run 键的约 10 秒排队。</Description>
  </RegistrationInfo>
  <Triggers>
    <LogonTrigger>
      <Enabled>true</Enabled>
      <UserId>{E(sid)}</UserId>
      <Delay>PT0S</Delay>
    </LogonTrigger>
  </Triggers>
  <Principals>
    <Principal id=""Author"">
      <UserId>{E(sid)}</UserId>
      <LogonType>InteractiveToken</LogonType>
      <RunLevel>LeastPrivilege</RunLevel>
    </Principal>
  </Principals>
  <Settings>
    <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
    <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries>
    <StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
    <AllowHardTerminate>true</AllowHardTerminate>
    <StartWhenAvailable>true</StartWhenAvailable>
    <RunOnlyIfNetworkAvailable>false</RunOnlyIfNetworkAvailable>
    <IdleSettings>
      <StopOnIdleEnd>false</StopOnIdleEnd>
      <RestartOnIdle>false</RestartOnIdle>
    </IdleSettings>
    <AllowStartOnDemand>true</AllowStartOnDemand>
    <Enabled>true</Enabled>
    <Hidden>false</Hidden>
    <RunOnlyIfIdle>false</RunOnlyIfIdle>
    <WakeToRun>false</WakeToRun>
    <ExecutionTimeLimit>PT0S</ExecutionTimeLimit>
    <Priority>4</Priority>
  </Settings>
  <Actions Context=""Author"">
    <Exec>
      <Command>{E(exe)}</Command>
      <Arguments>{TaskArgs}</Arguments>
      <WorkingDirectory>{E(dir)}</WorkingDirectory>
    </Exec>
  </Actions>
</Task>
";
    }

    /// <summary>跑 schtasks.exe。返回退出码（0 = 成功）；output 是它的输出或错误说明。</summary>
    private static int RunSchtasks(string args, bool elevated, out string output)
    {
        output = "";
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = Path.Combine(Environment.SystemDirectory, "schtasks.exe"),
                Arguments = args,
                CreateNoWindow = true
            };

            if (elevated)
            {
                psi.UseShellExecute = true;          // runas 必须走 ShellExecute，也就拿不到输出
                psi.Verb = "runas";
                psi.WindowStyle = ProcessWindowStyle.Hidden;
            }
            else
            {
                psi.UseShellExecute = false;
                psi.RedirectStandardOutput = true;
                psi.RedirectStandardError = true;
                try
                {
                    // schtasks 的中文输出是 OEM 代码页（GBK），不指定会乱码（App 启动时已注册 CodePages 提供程序）
                    var oem = Encoding.GetEncoding(CultureInfo.CurrentCulture.TextInfo.OEMCodePage);
                    psi.StandardOutputEncoding = oem;
                    psi.StandardErrorEncoding = oem;
                }
                catch
                {
                    // 拿不到就用默认编码，只影响日志可读性
                }
            }

            using var p = Process.Start(psi);
            if (p == null)
            {
                output = "cannot start schtasks.exe";
                return -1;
            }

            Task<string>? stdout = null, stderr = null;
            if (!elevated)
            {
                stdout = p.StandardOutput.ReadToEndAsync();
                stderr = p.StandardError.ReadToEndAsync();
            }

            if (!p.WaitForExit(20000))
            {
                try { p.Kill(); } catch { /* 提权进程杀不掉，忽略 */ }
                output = "schtasks timed out";
                return -2;
            }

            if (stdout != null && stderr != null) output = (stdout.Result + " " + stderr.Result).Trim();
            return p.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            output = "UAC cancelled by user";
            return -3;
        }
        catch (Exception ex)
        {
            output = ex.Message;
            return -4;
        }
    }
}
