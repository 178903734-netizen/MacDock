$publisher = 'CN=MacDockDev'
$cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object { $_.Subject -eq $publisher } | Select-Object -First 1
if (-not $cert) { throw 'cert missing' }
$cer = 'D:\MacDock\prototype\MacDockDev.cer'
Export-Certificate -Cert $cert -FilePath $cer -Force | Out-Null
Write-Output 'cer exported, UAC prompt incoming'
$p = Start-Process certutil -Verb RunAs -ArgumentList ('-addstore TrustedPeople "' + $cer + '"') -Wait -PassThru
Write-Output ('trustedpeople exit=' + $p.ExitCode)
Write-Output 'MACHINE_TRUST_DONE'
