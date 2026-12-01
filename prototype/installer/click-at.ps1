# 真实鼠标点击（物理像素坐标，DPI 感知）：click-at.ps1 -X 1234 -Y 567 [-Double]
param(
    [Parameter(Mandatory=$true)][int]$X,
    [Parameter(Mandatory=$true)][int]$Y,
    [switch]$Double,
    [int]$MoveOnly = 0
)
Add-Type -Namespace M -Name P -MemberDefinition @"
[DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
[DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
[DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, System.UIntPtr extra);
[DllImport("user32.dll")] public static extern bool SetForegroundWindow(System.IntPtr h);
"@
[void][M.P]::SetProcessDPIAware()
[void][M.P]::SetCursorPos($X, $Y)
Start-Sleep -Milliseconds 150
if ($MoveOnly -eq 1) { Write-Output ("moved to " + $X + "," + $Y); exit 0 }

$LEFTDOWN = 0x0002
$LEFTUP = 0x0004
[M.P]::mouse_event($LEFTDOWN, 0, 0, 0, [System.UIntPtr]::Zero)
Start-Sleep -Milliseconds 40
[M.P]::mouse_event($LEFTUP, 0, 0, 0, [System.UIntPtr]::Zero)

if ($Double) {
    Start-Sleep -Milliseconds 60
    [M.P]::mouse_event($LEFTDOWN, 0, 0, 0, [System.UIntPtr]::Zero)
    Start-Sleep -Milliseconds 40
    [M.P]::mouse_event($LEFTUP, 0, 0, 0, [System.UIntPtr]::Zero)
}
Write-Output ("clicked " + $X + "," + $Y + " double=" + $Double)
