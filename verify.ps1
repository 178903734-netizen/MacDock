param(
    [string]$Exe = 'D:\MacDock\prototype\publish\MacDockPrototype.exe',
    [string]$OutDir = 'D:\MacDock\prototype\shots'
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class W {
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern int GetSystemMetrics(int i);
    [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
    [DllImport("user32.dll")] public static extern void mouse_event(uint f, int dx, int dy, uint d, IntPtr e);
    [DllImport("user32.dll")] public static extern IntPtr SendMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr p);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    public delegate bool EnumProc(IntPtr h, IntPtr p);
}
'@
[W]::SetProcessDPIAware() | Out-Null

New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$screenW = [W]::GetSystemMetrics(0)
$screenH = [W]::GetSystemMetrics(1)
Write-Output "screenPx=${screenW}x${screenH}"

function Shot([string]$name, [int]$x, [int]$y, [int]$w, [int]$h) {
    if ($x -lt 0) { $x = 0 }
    if ($y -lt 0) { $y = 0 }
    if (($x + $w) -gt $screenW) { $w = $screenW - $x }
    if (($y + $h) -gt $screenH) { $h = $screenH - $y }
    $bmp = New-Object System.Drawing.Bitmap($w, $h)
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($x, $y, 0, 0, (New-Object System.Drawing.Size($w, $h)))
    $g.Dispose()
    $path = Join-Path $OutDir $name
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
    Write-Output "shot=$path"
}

# ---------- 1. 启动 ----------
Get-Process MacDockPrototype -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 500
Remove-Item "$env:LOCALAPPDATA\MacDockPrototype\run.log" -ErrorAction SilentlyContinue

$sw = [System.Diagnostics.Stopwatch]::StartNew()
$p = Start-Process -FilePath $Exe -PassThru
Start-Sleep -Seconds 3
$sw.Stop()

$procs = @(Get-Process MacDockPrototype -ErrorAction SilentlyContinue)
Write-Output "startupMs=$($sw.ElapsedMilliseconds) processCount=$($procs.Count) pid=$($procs[0].Id)"
$children = @(Get-CimInstance Win32_Process -Filter "ParentProcessId=$($p.Id)" -ErrorAction SilentlyContinue |
    Select-Object -ExpandProperty Name)
Write-Output "childProcesses=[$($children -join ',')]"

# ---------- 2. 单实例检查 ----------
$p2 = Start-Process -FilePath $Exe -PassThru
Start-Sleep -Seconds 2
$procs2 = @(Get-Process MacDockPrototype -ErrorAction SilentlyContinue)
Write-Output "afterSecondLaunch processCount=$($procs2.Count) secondAlive=$(-not $p2.HasExited)"

# ---------- 3. 读取运行期坐标 ----------
$logPath = "$env:LOCALAPPDATA\MacDockPrototype\run.log"
if (-not (Test-Path $logPath)) { throw 'run.log 未生成' }
$log = Get-Content $logPath -Encoding UTF8
$log | ForEach-Object { Write-Output "log: $_" }

$wl = $wt = $ww = $wh = 0
$winLine = $log | Where-Object { $_ -like 'windowPx=*' }
if ($winLine -match 'Left=(-?\d+),Top=(-?\d+),Width=(\d+),Height=(\d+)') {
    $wl = [int]$Matches[1]; $wt = [int]$Matches[2]; $ww = [int]$Matches[3]; $wh = [int]$Matches[4]
}
$items = @($log | Where-Object { $_ -match '^item\[' })
$mid = $items[[int]([math]::Floor($items.Count / 2))]
$cx = $cy = 0
if ($mid -match 'centerPxX=(\d+) centerPxY=(\d+)') { $cx = [int]$Matches[1]; $cy = [int]$Matches[2] }
Write-Output "dockPx=left=$wl top=$wt w=$ww h=$wh midIcon=($cx,$cy)"

$shotX = $wl - 140
$shotY = $wt - 110
$shotW = $ww + 280
$shotH = $screenH - $shotY

# ---------- 4. 常态截图（鼠标移出所有图标：先落到 Dock 条的空白处再移远） ----------
[W]::SetCursorPos(($wl + [int]($ww / 2)), ($wt + 12)) | Out-Null
Start-Sleep -Milliseconds 500
[W]::SetCursorPos(120, 900) | Out-Null
Start-Sleep -Milliseconds 800
Shot 'dock-normal.png' $shotX $shotY $shotW $shotH

# ---------- 5. 悬停截图（移到中间图标） ----------
[W]::SetCursorPos($cx, $cy) | Out-Null
Start-Sleep -Milliseconds 900
Shot 'dock-hover.png' $shotX $shotY $shotW $shotH
Shot 'full-hover.png' 0 0 $screenW $screenH

# ---------- 6. 右键菜单截图 ----------
[W]::SetCursorPos(($wl + [int]($ww / 2)), ($wt + 20)) | Out-Null
Start-Sleep -Milliseconds 400
[W]::mouse_event(0x0008, 0, 0, 0, [IntPtr]::Zero)
[W]::mouse_event(0x0010, 0, 0, 0, [IntPtr]::Zero)
Start-Sleep -Milliseconds 900
Shot 'dock-menu.png' $shotX $shotY $shotW $shotH

# ---------- 7. 通过菜单退出 ----------
[System.Windows.Forms.SendKeys]::SendWait('{DOWN}{ENTER}')
Start-Sleep -Seconds 2
$after = @(Get-Process MacDockPrototype -ErrorAction SilentlyContinue)
Write-Output "afterMenuExit processCount=$($after.Count)"

if ($after.Count -gt 0) {
    Write-Output 'menuExit=FAILED, fallback WM_CLOSE'
    [W]::EnumWindows({
            param($h, $l)
            $pid2 = 0
            [W]::GetWindowThreadProcessId($h, [ref]$pid2) | Out-Null
            if ($pid2 -eq $after[0].Id -and [W]::IsWindowVisible($h)) {
                [W]::SendMessage($h, 0x0010, [IntPtr]::Zero, [IntPtr]::Zero) | Out-Null
            }
            return $true
        }, [IntPtr]::Zero) | Out-Null
    Start-Sleep -Seconds 2
    $after = @(Get-Process MacDockPrototype -ErrorAction SilentlyContinue)
    Write-Output "afterFallbackExit processCount=$($after.Count)"
}

Write-Output 'DONE'
