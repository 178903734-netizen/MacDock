$publisher = 'CN=MacDockDev'
$cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -eq $publisher } | Select-Object -First 1
if (-not $cert) { throw 'cert missing' }
Write-Output ('cert: ' + $cert.Thumbprint)
foreach ($s in 'Root', 'TrustedPeople') {
    $has = Get-ChildItem ('Cert:\CurrentUser\' + $s) | Where-Object { $_.Thumbprint -eq $cert.Thumbprint }
    if ($has) {
        Write-Output ($s + ': already trusted')
    } else {
        Write-Output ($s + ': adding, click YES if popup appears')
        $store = New-Object System.Security.Cryptography.X509Certificates.X509Store($s, 'CurrentUser')
        $store.Open('ReadWrite')
        $store.Add($cert)
        $store.Close()
        Write-Output ($s + ': added')
    }
}
Write-Output 'TRUST_DONE'
