# 看某个进程的顶层窗口：可见性、矩形、placement（判断"左上角+变小"的真实来源）
param([Parameter(Mandatory=$true)][string]$Proc)
Add-Type -Namespace P -Name W -MemberDefinition @"
[DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr lp);
[DllImport("user32.dll")] public static extern int GetWindowThreadProcessId(IntPtr h, out int pid);
[DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
[DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, System.Text.StringBuilder s, int max);
[DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
[DllImport("user32.dll")] public static extern bool GetWindowPlacement(IntPtr h, ref PLACE);
[DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int max);
public delegate bool EnumProc(IntPtr h, IntPtr lp);
public struct RECT { public int Left, Top, Right, Bottom; }
public struct POINT { public int X, Y; }
public struct PLACE { public int length, flags, showCmd; public POINT minPos, maxPos; public RECT normal; }
"@
$pids = @(Get-Process -Name $Proc -ErrorAction SilentlyContinue | ForEach-Object { $_.Id })
if ($pids.Count -eq 0) { "PROC-NOT-RUNNING"; exit 0 }
$cb = [P.W+EnumProc]{
    param($h, $l)
    $pid2 = 0
    [void][P.W]::GetWindowThreadProcessId($h, [ref]$pid2)
    if ($pids -contains $pid2) {
        $t = New-Object System.Text.StringBuilder 256
        [void][P.W]::GetWindowText($h, $t, 256)
        $c = New-Object System.Text.StringBuilder 256
        [void][P.W]::GetClassName($h, $c, 256)
        $r = New-Object P.W+RECT
        [void][P.W]::GetWindowRect($h, [ref]$r)
        $pl = New-Object P.W+PLACE
        $pl.length = 60
        [void][P.W]::GetWindowPlacement($h, [ref]$pl)
        Write-Output ("hwnd=" + $h + " visible=" + [P.W]::IsWindowVisible($h) + " class=" + $c.ToString() +
                      " title=[" + $t.ToString() + "] rect=" + $r.Left + "," + $r.Top + "," +
                      ($r.Right - $r.Left) + "x" + ($r.Bottom - $r.Top) +
                      " showCmd=" + $pl.showCmd + " normal=" + $pl.normal.Left + "," + $pl.normal.Top + "," +
                      ($pl.normal.Right - $pl.normal.Left) + "x" + ($pl.normal.Bottom - $pl.normal.Top))
    }
    return $true
}
[void][P.W]::EnumWindows($cb, [IntPtr]::Zero)
