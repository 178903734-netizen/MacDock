# 点一个 Dock 认识的应用窗口的最小化按钮，看日志里是否出现 luma / 黑帧护栏记录
$log = Join-Path $env:LOCALAPPDATA "MacDockPrototype\fly.log"
$wins = "D:\MacDock\prototype\installer\wins.ps1"
$click = "D:\MacDock\prototype\installer\click-at.ps1"

$rec = (& powershell -NoProfile -ExecutionPolicy Bypass -File $wins -Proc 'Mini-Code Pro' |
        Where-Object { $_ -like '*visible=True*' -and $_ -like '*Chrome_WidgetWin_1*' } | Select-Object -First 1)
if (-not $rec) { Write-Output "Mini-Code 窗口没找到"; exit 0 }
$m = [regex]::Match($rec, 'rect=(-?\d+),(-?\d+),(\d+)x(\d+)')
$x0 = [int]$m.Groups[1].Value; $y0 = [int]$m.Groups[2].Value
$w = [int]$m.Groups[3].Value;  $h = [int]$m.Groups[4].Value
Write-Output ("窗口 " + $x0 + "," + $y0 + " " + $w + "x" + $h)

$before = (Get-Content $log | Measure-Object).Count
$minX = $x0 + $w - 46
$minY = $y0 + 18
Write-Output ("点最小化按钮 @ " + $minX + "," + $minY)
& powershell -NoProfile -ExecutionPolicy Bypass -File $click -X $minX -Y $minY | Write-Output
Start-Sleep -Seconds 3
Get-Content $log | Select-Object -Skip $before | Select-String -Pattern 'luma|minhook|intercept' |
    ForEach-Object { Write-Output ("  LOG " + $_.Line) }

# 还原窗口（点 Dock 图标），别让用户的窗口留在最小化
$run = Join-Path $env:LOCALAPPDATA "MacDockPrototype\run.log"
$item = (Get-Content $run | Select-String -Pattern 'name=Mini-Code Pro') | Select-Object -First 1
if ($item) {
    $cx = [int](([regex]::Match($item.Line, 'centerPxX=(\d+)')).Groups[1].Value)
    $cy = [int](([regex]::Match($item.Line, 'centerPxY=(\d+)')).Groups[1].Value)
    Write-Output ("从 Dock 还原 @ " + $cx + "," + $cy)
    & powershell -NoProfile -ExecutionPolicy Bypass -File $click -X $cx -Y $cy | Out-Null
    Start-Sleep -Seconds 3
    Write-Output (& powershell -NoProfile -ExecutionPolicy Bypass -File $wins -Proc 'Mini-Code Pro' |
                  Where-Object { $_ -like '*visible=True*' -and $_ -like '*Chrome_WidgetWin_1*' } | Select-Object -First 1)
}
