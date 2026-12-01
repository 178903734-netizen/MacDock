# 给 MacDock 注册稀疏包身份（让 UserNotificationListener 可用）。
# 做法：只含清单的 msix + 自签证书（Subject 与清单 Publisher 一致）+ Add-AppxPackage -ExternalLocation。
# 卸载：Remove-AppxPackage MacDockPrototype_1.0.0.0_x64__<hash>（Get-AppxPackage MacDockPrototype 查全名）
$ErrorActionPreference = 'Stop'

$root = 'D:\MacDock\prototype'
$identityDir = Join-Path $root 'identity'
$assets = Join-Path $identityDir 'Assets'
$publisher = 'CN=MacDockDev'
$pfx = Join-Path $root 'MacDockDev.pfx'
$pfxPwd = 'MacDockLocalDev'
$msix = Join-Path $identityDir 'MacDock.identity.msix'
$target = Join-Path $root 'bin\Release\net8.0-windows10.0.19041.0\win-x64'
$makeappx = 'C:\Program Files (x86)\Windows Kits\10\bin\10.0.22621.0\x64\makeappx.exe'
$signtool = 'C:\Program Files (x86)\Windows Kits\10\bin\10.0.22621.0\x64\signtool.exe'

New-Item -ItemType Directory -Force -Path $assets | Out-Null

# 1) logo 150x150
Add-Type -AssemblyName System.Drawing
$bmp = New-Object System.Drawing.Bitmap 150, 150
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$g.Clear([System.Drawing.Color]::Transparent)
$brush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(255, 28, 28, 36))
$g.FillEllipse($brush, 4, 4, 142, 142)
$font = New-Object System.Drawing.Font('Segoe UI', 46, [System.Drawing.FontStyle]::Bold)
$sf = New-Object System.Drawing.StringFormat
$sf.Alignment = [System.Drawing.StringAlignment]::Center
$sf.LineAlignment = [System.Drawing.StringAlignment]::Center
$rect = New-Object System.Drawing.RectangleF 0, 0, 150, 150
$g.DrawString('MD', $font, [System.Drawing.Brushes]::White, $rect, $sf)
$g.Dispose()
$bmp.Save((Join-Path $assets 'logo.png'), [System.Drawing.Imaging.ImageFormat]::Png)
$bmp.Dispose()
Write-Output 'logo ok'

# 2) 自签证书（Subject 必须等于清单 Publisher）
$cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -eq $publisher } | Select-Object -First 1
if (-not $cert) {
    $cert = New-SelfSignedCertificate -Type Custom -Subject $publisher -KeyUsage DigitalSignature `
        -FriendlyName 'MacDock Local Dev' -CertStoreLocation 'Cert:\CurrentUser\My' `
        -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
    Write-Output ('cert created: ' + $cert.Thumbprint)
} else {
    Write-Output ('cert exists: ' + $cert.Thumbprint)
}
$secure = ConvertTo-SecureString -String $pfxPwd -Force -AsPlainText
Export-PfxCertificate -Cert $cert -FilePath $pfx -Password $secure | Out-Null

foreach ($storeName in 'Root', 'TrustedPeople') {
    $store = New-Object System.Security.Cryptography.X509Certificates.X509Store($storeName, 'CurrentUser')
    $store.Open('ReadWrite')
    $store.Add($cert)
    $store.Close()
}
Write-Output 'cert trusted'

# 3) 打包 + 签名（只打包清单和资源；pfx/脚本不在 identity 目录内）
$files = Join-Path $identityDir 'pack-files.txt'
@'
[Files]
"AppxManifest.xml" "AppxManifest.xml"
"Assets\logo.png" "Assets\logo.png"
'@ | Set-Content -Path $files -Encoding UTF8
if (Test-Path $msix) { Remove-Item $msix -Force }
& $makeappx pack /f $files /p $msix /o | Out-Null
& $signtool sign /fd SHA256 /f $pfx /p $pfxPwd $msix | Out-Null
Write-Output 'signed'

# 4) 注册到应用所在目录
$existing = Get-AppxPackage -Name 'MacDockPrototype' -ErrorAction SilentlyContinue
if ($existing) { Remove-AppxPackage -Package $existing.PackageFullName }
Add-AppxPackage -Path $msix -ExternalLocation $target
$pkg = Get-AppxPackage -Name 'MacDockPrototype'
Write-Output ('registered: ' + $pkg.PackageFullName)
Write-Output ('external: ' + $pkg.InstallLocation)
