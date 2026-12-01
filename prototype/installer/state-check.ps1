# 安装/卸载状态体检：任务栏是否可见、Run 项、卸载登记项、快捷方式、安装目录、进程
# 用法：powershell -NoProfile -ExecutionPolicy Bypass -File installer\state-check.ps1
Add-Type -Namespace W -Name T -MemberDefinition @'
[DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern IntPtr FindWindow(string cls, string win);
[DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
'@

$bar = [W.T]::FindWindow("Shell_TrayWnd", $null)
Write-Output ("taskbarVisible=" + [W.T]::IsWindowVisible($bar))

$run = Get-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Run" -ErrorAction SilentlyContinue
Write-Output ("run:MacDockDesktop=" + $run.MacDockDesktop)

$un = Get-ItemProperty "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\MacDockDesktop" -ErrorAction SilentlyContinue
if ($un) {
    Write-Output ("uninstall:DisplayName=" + $un.DisplayName)
    Write-Output ("uninstall:UninstallString=" + $un.UninstallString)
    Write-Output ("uninstall:DisplayIcon=" + $un.DisplayIcon)
    Write-Output ("uninstall:EstimatedSize(KB)=" + $un.EstimatedSize)
} else {
    Write-Output "uninstall:(none)"
}

$dir = Join-Path $env:LOCALAPPDATA "Programs\MacDockDesktop"
if (Test-Path $dir) {
    $files = Get-ChildItem $dir -Recurse -File
    Write-Output ("installdir=YES files=" + $files.Count + " sizeMB=" + [Math]::Round(($files | Measure-Object Length -Sum).Sum / 1MB, 1))
    Write-Output ("installdir:exe=" + (Test-Path (Join-Path $dir "MacDockPrototype.exe")) + " uninstaller=" + (Test-Path (Join-Path $dir "MacDockUninstall.exe")))
} else {
    Write-Output "installdir=NO"
}

$sh = New-Object -ComObject WScript.Shell
foreach ($p in @(
    (Join-Path ([Environment]::GetFolderPath('Desktop')) 'MacDock Desktop.lnk'),
    (Join-Path ([Environment]::GetFolderPath('Programs')) 'MacDock Desktop\MacDock Desktop.lnk'),
    (Join-Path ([Environment]::GetFolderPath('Programs')) 'MacDock Desktop\卸载 MacDock Desktop.lnk'))) {
    if (Test-Path $p) {
        $l = $sh.CreateShortcut($p)
        Write-Output ("lnk:" + (Split-Path $p -Leaf) + " -> " + $l.TargetPath + " | icon=" + $l.IconLocation)
    } else {
        Write-Output ("lnk:MISSING " + $p)
    }
}

$procs = Get-Process -Name MacDockPrototype -ErrorAction SilentlyContinue
if ($procs) {
    foreach ($p in $procs) { Write-Output ("proc:" + $p.Id + " " + $p.Path + " title=" + $p.MainWindowTitle) }
} else {
    Write-Output "proc:none"
}

$cfg = Join-Path $env:LOCALAPPDATA "MacDockPrototype\settings.json"
if (Test-Path $cfg) { Write-Output "settings.json:"; Get-Content $cfg } else { Write-Output "settings.json:(none)" }
