# 两项实测：A 拖动标题栏右侧（替身应立即撤） B 最小化+左上角小窗口从 Dock 打开后是否回到正常位置
$log  = Join-Path $env:LOCALAPPDATA "MacDockPrototype\fly.log"
$run  = Join-Path $env:LOCALAPPDATA "MacDockPrototype\run.log"
$wins = "D:\MacDock\prototype\installer\wins.ps1"
$drag = "D:\MacDock\prototype\installer\drag.ps1"
$click = "D:\MacDock\prototype\installer\click-at.ps1"

Add-Type -Namespace V2 -Name W -MemberDefinition @"
[DllImport("user32.dll")] public static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
[DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
[DllImport("user32.dll")] public static extern IntPtr FindWindow(string cls, string title);
"@

function Get-Rec([string]$proc, [string]$titleLike) {
    $lines = & powershell -NoProfile -ExecutionPolicy Bypass -File $wins -Proc $proc
    $lines | Where-Object { $_ -like "*title=*$titleLike*" } | Select-Object -First 1
}

Write-Output "===== B 最小化 + 左上角小窗口 ====="
$np = Start-Process 'C:\Windows\System32\notepad.exe' -PassThru
Start-Sleep -Seconds 4
$rec = Get-Rec 'notepad' '记事本'
if (-not $rec) { $rec = (& powershell -NoProfile -ExecutionPolicy Bypass -File $wins -Proc notepad | Where-Object { $_ -like '*visible=True*' } | Select-Object -First 1) }
$hwnd = [int64]([regex]::Match($rec, 'hwnd=(\d+)').Groups[1].Value)
Write-Output ("记事本 " + $rec)
# 摆成"左上角一小块"再最小化，复现后台应用的坏 placement
[void][V2.W]::SetWindowPos([IntPtr]$hwnd, [IntPtr]::Zero, 2, 4, 520, 380, 0x0004)
Start-Sleep -Milliseconds 600
[void][V2.W]::ShowWindow([IntPtr]$hwnd, 6)   # SW_MINIMIZE
Start-Sleep -Seconds 3

$item = (Get-Content $run | Select-String -Pattern 'name=notepad') | Select-Object -First 1
if ($item) {
    $cx = [int](([regex]::Match($item.Line, 'centerPxX=(\d+)')).Groups[1].Value)
    $cy = [int](([regex]::Match($item.Line, 'centerPxY=(\d+)')).Groups[1].Value)
    Write-Output ("点 Dock 图标 notepad @ " + $cx + "," + $cy)
    & powershell -NoProfile -ExecutionPolicy Bypass -File $click -X $cx -Y $cy | Out-Null
    Start-Sleep -Seconds 3
    Write-Output ("点击后 " + (& powershell -NoProfile -ExecutionPolicy Bypass -File $wins -Proc notepad | Where-Object { $_ -like "*hwnd=$hwnd *" }))
    Get-Content $log | Select-String -Pattern 'activate: fixed' | Select-Object -Last 2 | ForEach-Object { Write-Output ("  LOG " + $_.Line) }
} else {
    Write-Output "run.log 里没有 notepad 条目"
}
Stop-Process -Id $np.Id -Force -ErrorAction SilentlyContinue

Write-Output "===== A 拖动标题栏右侧 ====="
$mc = (& powershell -NoProfile -ExecutionPolicy Bypass -File $wins -Proc 'Mini-Code Pro' | Where-Object { $_ -like '*visible=True*' -and $_ -like '*Chrome_WidgetWin_1*' } | Select-Object -First 1)
if (-not $mc) { Write-Output "Mini-Code Pro 窗口没找到"; exit 0 }
Write-Output ("Mini-Code " + $mc)
$m = [regex]::Match($mc, 'rect=(-?\d+),(-?\d+),(\d+)x(\d+)')
$x0 = [int]$m.Groups[1].Value; $y0 = [int]$m.Groups[2].Value
$w = [int]$m.Groups[3].Value
$before = (Get-Content $log | Measure-Object).Count
& powershell -NoProfile -ExecutionPolicy Bypass -File $drag -X ($x0 + $w - 70) -Y ($y0 + 18) -Dx 70 -Dy 50 | Write-Output
Start-Sleep -Seconds 2
Get-Content $log | Select-Object -Skip $before | Select-String -Pattern 'claim' | ForEach-Object { Write-Output ("  LOG " + $_.Line) }
# 拖回去，别动用户窗口的最终位置
& powershell -NoProfile -ExecutionPolicy Bypass -File $drag -X ($x0 + $w - 70 + 70) -Y ($y0 + 18 + 50) -Dx -70 -Dy -50 | Out-Null
