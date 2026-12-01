# 卸载残留体检 → 重装 → 启动，一次跑完
$ErrorActionPreference = 'Continue'
$dir = Join-Path $env:LOCALAPPDATA "Programs\MacDockDesktop"
$desk = Join-Path ([Environment]::GetFolderPath('Desktop')) 'MacDock Desktop.lnk'
$sm = Join-Path ([Environment]::GetFolderPath('Programs')) 'MacDock Desktop'

Write-Output "== 卸载 =="
$u = Join-Path $dir 'MacDockUninstall.exe'
if (Test-Path $u) {
    $p = Start-Process -FilePath $u -ArgumentList '/quiet' -PassThru -Wait
    Write-Output ("uninstall exit=" + $p.ExitCode)
} else { Write-Output "uninstaller-missing" }
Start-Sleep -Seconds 7

Write-Output "== 卸载后残留 =="
Write-Output ("installdir-exists=" + (Test-Path $dir))
Write-Output ("desktop-lnk-exists=" + (Test-Path $desk))
Write-Output ("startmenu-exists=" + (Test-Path $sm))
$run = (Get-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -ErrorAction SilentlyContinue).MacDockDesktop
Write-Output ("runkey=" + $(if ($run) { $run } else { "(none)" }))
$un = Get-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\MacDockDesktop" -ErrorAction SilentlyContinue
Write-Output ("uninstallkey=" + $(if ($un) { "EXISTS" } else { "(none)" }))
Write-Output ("procs=" + ((Get-Process -Name MacDockPrototype -ErrorAction SilentlyContinue | Measure-Object).Count))
$cfg = Join-Path $env:LOCALAPPDATA "MacDockPrototype\settings.json"
Write-Output ("user-settings-kept=" + (Test-Path $cfg))

Write-Output "== 重装 =="
$p2 = Start-Process -FilePath "D:\MacDock\prototype\installer\dist\MacDock-Setup-1.0.0.exe" -ArgumentList '--silent' -PassThru -Wait
Write-Output ("reinstall exit=" + $p2.ExitCode)
Start-Process -FilePath (Join-Path $dir 'MacDockPrototype.exe')
Start-Sleep -Seconds 9
Write-Output ("running-pids=" + ((Get-Process -Name MacDockPrototype -ErrorAction SilentlyContinue | ForEach-Object { $_.Id }) -join ','))
