# 三档图标大小实测：写设置 → 重启 → 读 run.log 的 dock 宽度 → 截图
$cfg = Join-Path $env:LOCALAPPDATA "MacDockPrototype\settings.json"
$run = Join-Path $env:LOCALAPPDATA "MacDockPrototype\run.log"
$exe = "C:\Users\23764\AppData\Local\Programs\MacDockDesktop\MacDockPrototype.exe"

function Measure-Tier([double]$scale, [string]$tag) {
    $o = Get-Content $cfg -Raw | ConvertFrom-Json
    $o.IconScale = $scale
    $o.BarStyle  = "light"
    ($o | ConvertTo-Json) | Set-Content $cfg -Encoding UTF8
    Get-Process -Name MacDockPrototype -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 1600
    Start-Process -FilePath $exe
    Start-Sleep -Seconds 9

    $w = (Get-Content $run | Where-Object { $_ -like 'windowDip=*' }) -replace '.*Width=', '' -replace ',.*', ''
    $n = (Get-Content $run | Where-Object { $_ -like 'itemCount=*' }) -replace 'itemCount=', ''
    & powershell -NoProfile -ExecutionPolicy Bypass -File "D:\MacDock\prototype\installer\shot.ps1" `
        -Path ("D:\MacDock\prototype\installer\shots\41-tier-" + $tag + ".png") -Crop "900,1860,2600,300" -Scale 0.62 | Out-Null
    Write-Output ("tier=" + $tag + " scale=" + $scale + " icons=" + $n + " dockWidthDip=" + $w)
}

Measure-Tier 0.67 "small"
Measure-Tier 0.83 "mid"
Measure-Tier 1.00 "large"
