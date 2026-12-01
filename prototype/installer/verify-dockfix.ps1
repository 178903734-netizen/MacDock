# 两项实测：①托盘隐藏窗口从 Dock 打开是否落在正常位置 ②拖动标题栏右侧时替身是否立刻撤
$log  = Join-Path $env:LOCALAPPDATA "MacDockPrototype\fly.log"
$run  = Join-Path $env:LOCALAPPDATA "MacDockPrototype\run.log"
$shot = "D:\MacDock\prototype\installer\shot.ps1"
$wins = "D:\MacDock\prototype\installer\wins.ps1"
$drag = "D:\MacDock\prototype\installer\drag.ps1"
$click = "D:\MacDock\prototype\installer\click-at.ps1"

Write-Output "===== ① 托盘隐藏窗口（VoiceDock）从 Dock 打开 ====="
& powershell -NoProfile -ExecutionPolicy Bypass -File $wins -Proc VoiceDock | Write-Output
$item = (Get-Content $run | Select-String -Pattern 'name=VoiceDock') | Select-Object -First 1
if ($item) {
    $cx = [int](([regex]::Match($item.Line, 'centerPxX=(\d+)')).Groups[1].Value)
    $cy = [int](([regex]::Match($item.Line, 'centerPxY=(\d+)')).Groups[1].Value)
    Write-Output ("点击 Dock 图标 VoiceDock @ " + $cx + "," + $cy)
    & powershell -NoProfile -ExecutionPolicy Bypass -File $click -X $cx -Y $cy | Write-Output
    Start-Sleep -Seconds 3
    Write-Output "---- 点击后 ----"
    & powershell -NoProfile -ExecutionPolicy Bypass -File $wins -Proc VoiceDock | Write-Output
} else {
    Write-Output "VoiceDock 不在 Dock 上，跳过"
}

Write-Output "===== ② 拖动标题栏右侧：替身应立即撤 ====="
$np = Start-Process 'C:\Windows\System32\notepad.exe' -PassThru
Start-Sleep -Seconds 4
$rect = & powershell -NoProfile -ExecutionPolicy Bypass -File $wins -Proc notepad
$line = $rect | Select-String -Pattern 'visible=True' | Select-Object -First 1
if ($line) {
    $m = [regex]::Match($line.Line, 'rect=(-?\d+),(-?\d+),(\d+)x(\d+)')
    $x0 = [int]$m.Groups[1].Value; $y0 = [int]$m.Groups[2].Value
    $w = [int]$m.Groups[3].Value;  $h = [int]$m.Groups[4].Value
    $px = $x0 + $w - 70      # 标题栏右侧按钮区
    $py = $y0 + 18
    Write-Output ("记事本 rect=" + $x0 + "," + $y0 + " " + $w + "x" + $h + " 拖动点=" + $px + "," + $py)
    $before = (Get-Content $log | Measure-Object).Count
    & powershell -NoProfile -ExecutionPolicy Bypass -File $drag -X $px -Y $py -Dx 70 -Dy 50 | Write-Output
    Start-Sleep -Seconds 2
    Get-Content $log | Select-Object -Skip $before | Select-String -Pattern 'claim' | ForEach-Object { Write-Output ("  LOG " + $_.Line) }
} else {
    Write-Output "记事本窗口没拿到"
}
Stop-Process -Id $np.Id -Force -ErrorAction SilentlyContinue
& powershell -NoProfile -ExecutionPolicy Bypass -File $shot -Path "D:\MacDock\prototype\installer\shots\50-after-tray-open.png" -Scale 0.42 | Out-Null
