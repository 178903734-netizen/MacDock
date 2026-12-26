using System.ComponentModel;
using System.Diagnostics;
using System.IO;

namespace MacDockPrototype;

/// <summary>
/// 关闭提权进程（任务管理器、管理员 PowerShell / CMD）。
///
/// 为什么需要它：
///   普通权限进程对提权窗口发 WM_CLOSE 会被 UIPI 拦下——PostMessage 返回 false、
///   GetLastError = 5 (ERROR_ACCESS_DENIED)；Process.Kill 同样被拒。
///   所以"点了退出毫无反应"不是没发消息，是系统不让发。
///
/// 做法：点退出时立刻按错误码 5 判定提权 → 弹一次 UAC → 在提权的 PowerShell 里
/// 先礼貌关闭、等 3 秒再强杀。一次 UAC 完成两步，不会连弹两个确认框；
/// PID 会被复用，所以脚本里先校验进程名再动手——杀错比不杀更糟。
/// </summary>
internal static class QuitHelper
{
    private const int ErrorAccessDenied = 5;

    /// <summary>正在提权关闭中的进程：同一进程连点退出不会弹第二次 UAC。</summary>
    private static readonly HashSet<int> InFlight = new();

    /// <summary>WM_CLOSE 是不是被系统按权限拦下的（提权窗口）。</summary>
    public static bool WasDenied(bool posted, int lastError) => !posted && lastError == ErrorAccessDenied;

    /// <summary>
    /// 提权关闭。返回 true = 用户点了"是"（提权脚本已开始跑）；
    /// false = 点了"否"、启动失败，或这个进程已经在处理中（调用方应让图标原样不动）。
    /// 会阻塞到 UAC 出结果，调用方要放到后台线程。
    /// </summary>
    public static bool RequestQuit(int pid, string imageName, string reason)
    {
        lock (InFlight)
        {
            if (!InFlight.Add(pid))
            {
                RunLog.AppendFly($"quit: elevated already in flight pid={pid} image={imageName}");
                return false;
            }
        }

        var granted = false;
        try
        {
            var name = Path.GetFileNameWithoutExtension(imageName);
            var script = Path.Combine(Path.GetTempPath(), $"MacDock-quit-{pid}.ps1");
            File.WriteAllText(script, """
$ErrorActionPreference = 'SilentlyContinue'
$p = Get-Process -Id __PID__ -ErrorAction SilentlyContinue
if (-not $p -or $p.ProcessName -ine '__NAME__') { exit 0 }
if (-not $p.CloseMainWindow()) { try { & taskkill.exe /PID $p.Id /T /F 2>$null | Out-Null } catch { try { $p.Kill() } catch {} } ; exit 0 }
if (-not $p.WaitForExit(1500)) { try { & taskkill.exe /PID $p.Id /T /F 2>$null | Out-Null } catch { try { $p.Kill() } catch {} } }
""".Replace("__PID__", pid.ToString()).Replace("__NAME__", name));

            var psi = new ProcessStartInfo("powershell.exe",
                $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{script}\"")
            {
                UseShellExecute = true,              // 只有走 shell 才能用 runas 提权
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = true,
            };
            Process.Start(psi)?.Dispose();
            granted = true;
            RunLog.AppendFly($"quit: elevated pid={pid} image={name} granted ({reason})");
            return true;
        }
        catch (Exception ex)
        {
            RunLog.AppendFly($"quit: elevated pid={pid} image={imageName} Cancelled ({Describe(ex)})");
            return false;
        }
        finally
        {
            if (granted)
            {
                // 提权脚本最多还要 3 秒才强杀：这段时间保持"处理中"，避免重复弹窗
                _ = Task.Delay(6000).ContinueWith(_ => { lock (InFlight) InFlight.Remove(pid); });
            }
            else
            {
                lock (InFlight) InFlight.Remove(pid);
            }
        }
    }

    private static string Describe(Exception ex) =>
        ex is Win32Exception w ? $"win32={w.NativeErrorCode} {w.Message}" : ex.Message;
}
