# 三档实测：写设置 → 重启 → 取启动日志里的 base/eff（实际生效）→ 截图
$cfg = Join-Path $env:LOCALAPPDATA "MacDockPrototype\settings.json"
$log = Join-Path $env:LOCALAPPDATA "MacDockPrototype\fly.log"
$exe = "C:\Users\23764\AppData\Local\Programs\MacDockDesktop\MacDockPrototype.exe"

function Measure-Tier([double]$scale, [string]$tag) {
    $o = Get-Content $cfg -Raw | ConvertFrom-Json
    $o.IconScale = $scale
    $o.BarStyle  = "light"
    ($o | ConvertTo-Json) | Set-Content $cfg -Encoding UTF8
    Get-Process -Name MacDockPrototype -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 2500
    Start-Process -FilePath $exe
    Start-Sleep -Seconds 10

    $line = (Get-Content $log | Select-String -Pattern 'settings: startup' | Select-Object -Last 1).Line
    & powershell -NoProfile -ExecutionPolicy Bypass -File "D:\MacDock\prototype\installer\shot.ps1" `
        -Path ("D:\MacDock\prototype\installer\shots\42-" + $tag + ".png") -Crop "900,1860,2600,300" -Scale 0.62 | Out-Null
    $procs = (Get-Process -Name MacDockPrototype -ErrorAction SilentlyContinue | Measure-Object).Count
    Write-Output ("tier=" + $tag + " scale=" + $scale + " procs=" + $procs + " :: " + $line)
}

Measure-Tier 0.67 "small"
Measure-Tier 0.83 "mid"
Measure-Tier 1.00 "large"
