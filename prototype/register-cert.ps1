$ErrorActionPreference = 'Stop'
$publisher = 'CN=MacDockDev'
$pfx = 'D:\MacDock\prototype\MacDockDev.pfx'
$pwd = 'MacDockLocalDev'

$cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -eq $publisher } | Select-Object -First 1
if (-not $cert) {
    $cert = New-SelfSignedCertificate -Type Custom -Subject $publisher -KeyUsage DigitalSignature -FriendlyName 'MacDock Local Dev' -CertStoreLocation 'Cert:\CurrentUser\My' -TextExtension @('2.5.29.37={text}1.3.6.1.5.5.7.3.3', '2.5.29.19={text}')
    Write-Output ('cert created: ' + $cert.Thumbprint)
} else {
    Write-Output ('cert exists: ' + $cert.Thumbprint)
}

if (-not (Test-Path $pfx)) {
    $secure = ConvertTo-SecureString -String $pwd -Force -AsPlainText
    Export-PfxCertificate -Cert $cert -FilePath $pfx -Password $secure | Out-Null
    Write-Output 'pfx exported'
}

$rootHas = Get-ChildItem Cert:\CurrentUser\Root | Where-Object { $_.Thumbprint -eq $cert.Thumbprint }
if ($rootHas) {
    Write-Output 'root already trusted'
} else {
    Write-Output 'popup: click YES in the security warning'
    $store = New-Object System.Security.Cryptography.X509Certificates.X509Store('Root', 'CurrentUser')
    $store.Open('ReadWrite')
    $store.Add($cert)
    $store.Close()
    Write-Output 'root added'
}
Write-Output 'CERT_DONE'
