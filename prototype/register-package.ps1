$ErrorActionPreference = 'Stop'
$root = 'D:\MacDock\prototype'
$identityDir = Join-Path $root 'identity'
$pfx = Join-Path $root 'MacDockDev.pfx'
$pfxPwd = 'MacDockLocalDev'
$msix = Join-Path $identityDir 'MacDock.identity.msix'
$target = Join-Path $root 'bin\Release\net8.0-windows10.0.19041.0\win-x64'
$makeappx = 'C:\Program Files (x86)\Windows Kits\10\bin\10.0.22621.0\x64\makeappx.exe'
$signtool = 'C:\Program Files (x86)\Windows Kits\10\bin\10.0.22621.0\x64\signtool.exe'

if (-not (Test-Path (Join-Path $identityDir 'Assets\logo.png'))) { throw 'logo missing, run register-cert.ps1 first' }

$files = Join-Path $identityDir 'pack-files.txt'
$manifest = Join-Path $identityDir 'AppxManifest.xml'
$logo = Join-Path $identityDir 'Assets\logo.png'
@"
[Files]
"$manifest" "AppxManifest.xml"
"$logo" "Assets\logo.png"
"@ | Set-Content -Path $files -Encoding ASCII

if (Test-Path $msix) { Remove-Item $msix -Force }
& $makeappx pack /f $files /p $msix /o /nv
if ($LASTEXITCODE -ne 0) { throw ('makeappx failed: ' + $LASTEXITCODE) }

& $signtool sign /fd SHA256 /f $pfx /p $pfxPwd $msix
if ($LASTEXITCODE -ne 0) { throw ('signtool failed: ' + $LASTEXITCODE) }
Write-Output 'signed'

$existing = Get-AppxPackage -Name 'MacDockPrototype' -ErrorAction SilentlyContinue
if ($existing) { Remove-AppxPackage -Package $existing.PackageFullName }
Add-AppxPackage -Path $msix -ExternalLocation $target
$pkg = Get-AppxPackage -Name 'MacDockPrototype'
if (-not $pkg) { throw 'registration returned no package' }
Write-Output ('registered: ' + $pkg.PackageFullName)
Write-Output ('publisher: ' + $pkg.Publisher)
