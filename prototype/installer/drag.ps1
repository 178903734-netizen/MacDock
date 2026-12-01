# 模拟"按住-拖动-松开"（物理像素，DPI 感知）：drag.ps1 -X 1200 -Y 300 -Dx 60 -Dy 40
param(
    [Parameter(Mandatory=$true)][int]$X,
    [Parameter(Mandatory=$true)][int]$Y,
    [int]$Dx = 60,
    [int]$Dy = 40
)
Add-Type -Namespace M2 -Name P -MemberDefinition @"
[DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
[DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
[DllImport("user32.dll")] public static extern void mouse_event(uint flags, uint dx, uint dy, uint data, System.UIntPtr extra);
"@
[void][M2.P]::SetProcessDPIAware()
$DOWN = 0x0002; $UP = 0x0004
[void][M2.P]::SetCursorPos($X, $Y)
Start-Sleep -Milliseconds 200
[M2.P]::mouse_event($DOWN, 0, 0, 0, [System.UIntPtr]::Zero)
Start-Sleep -Milliseconds 120
for ($i = 1; $i -le 6; $i++) {
    [void][M2.P]::SetCursorPos($X + [int]($Dx * $i / 6), $Y + [int]($Dy * $i / 6))
    Start-Sleep -Milliseconds 60
}
Start-Sleep -Milliseconds 120
[M2.P]::mouse_event($UP, 0, 0, 0, [System.UIntPtr]::Zero)
Write-Output ("dragged from " + $X + "," + $Y + " by " + $Dx + "," + $Dy)
