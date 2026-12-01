# 列出某进程的顶层窗口真实状态（可见性/矩形/placement），用于核对"左上角+变小"
param([Parameter(Mandatory=$true)][string]$Proc)
$src = @'
using System;
using System.Text;
using System.Collections.Generic;
using System.Runtime.InteropServices;
public struct RECTW { public int Left, Top, Right, Bottom; }
public struct POINTW { public int X, Y; }
public struct PLACEW { public int length, flags, showCmd; public POINTW minPos, maxPos; public RECTW normal; }
public class Wins {
    public delegate bool EnumProc(IntPtr h, IntPtr lp);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr lp);
    [DllImport("user32.dll")] public static extern int GetWindowThreadProcessId(IntPtr h, out int pid);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder s, int max);
    [DllImport("user32.dll", CharSet=CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder s, int max);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECTW r);
    [DllImport("user32.dll")] public static extern bool GetWindowPlacement(IntPtr h, ref PLACEW p);
    public static List<string> Dump(HashSet<int> pids) {
        var outp = new List<string>();
        EnumProc cb = (h, lp) => {
            int pid; GetWindowThreadProcessId(h, out pid);
            if (!pids.Contains(pid)) return true;
            var t = new StringBuilder(256); GetWindowText(h, t, 256);
            var c = new StringBuilder(256); GetClassName(h, c, 256);
            RECTW r; GetWindowRect(h, out r);
            var p = new PLACEW(); p.length = Marshal.SizeOf<PLACEW>();
            GetWindowPlacement(h, ref p);
            outp.Add("hwnd=" + h + " visible=" + IsWindowVisible(h) + " class=" + c + " title=[" + t + "] rect=" +
                     r.Left + "," + r.Top + "," + (r.Right-r.Left) + "x" + (r.Bottom-r.Top) +
                     " showCmd=" + p.showCmd + " normal=" + p.normal.Left + "," + p.normal.Top + "," +
                     (p.normal.Right-p.normal.Left) + "x" + (p.normal.Bottom-p.normal.Top));
            return true;
        };
        EnumWindows(cb, IntPtr.Zero);
        return outp;
    }
}
'@
if (-not ("Wins" -as [type])) { Add-Type -TypeDefinition $src }
$pids = @(Get-Process -Name $Proc -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
if ($pids.Count -eq 0) { Write-Output ("PROC-NOT-RUNNING " + $Proc); exit 0 }
$set = New-Object 'System.Collections.Generic.HashSet[int]'
foreach ($p in $pids) { [void]$set.Add($p) }
[Wins]::Dump($set) | ForEach-Object { Write-Output $_ }
