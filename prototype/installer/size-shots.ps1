# 逐档写设置并重启，各截一张 Dock（等价验证三档尺寸与浅色配色）
$cfg = Join-Path $env:LOCALAPPDATA "MacDockPrototype\settings.json"
$exe = "C:\Users\23764\AppData\Local\Programs\MacDockDesktop\MacDockPrototype.exe"

function Set-Shot([double]$scale, [string]$style, [string]$out) {
    $o = Get-Content $cfg -Raw | ConvertFrom-Json
    $o.IconScale = $scale
    $o.BarStyle = $style
    ($o | ConvertTo-Json) | Set-Content $cfg -Encoding UTF8
    Get-Process -Name MacDockPrototype -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 1500
    Start-Process -FilePath $exe
    Start-Sleep -Seconds 8
    & powershell -NoProfile -ExecutionPolicy Bypass -File "D:\MacDock\prototype\installer\shot.ps1" -Path $out -Crop "600,1880,2600,280" -Scale 0.7 | Out-Null
    Write-Output ("done " + $out + " scale=" + $scale + " style=" + $style)
}

Set-Shot 1.0  "light" "D:\MacDock\prototype\installer\shots\36-light-mid.png"
Set-Shot 1.17 "light" "D:\MacDock\prototype\installer\shots\37-light-large.png"
Set-Shot 0.83 "light" "D:\MacDock\prototype\installer\shots\38-light-small.png"
