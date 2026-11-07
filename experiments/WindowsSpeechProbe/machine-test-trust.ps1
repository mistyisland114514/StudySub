param([Parameter(Mandatory)][ValidateSet('Add','Remove')][string]$Action)
$ErrorActionPreference = 'Stop'
$workspace = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$probeRoot = Join-Path $workspace 'build/speech-api-probe'
$thumbprint = 'E5C13D031DD83041488BB7949B8828B290F389EB'
$principal = [Security.Principal.WindowsPrincipal]::new([Security.Principal.WindowsIdentity]::GetCurrent())
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Administrator consent is required for LocalMachine TrustedPeople. No settings changed.' }
$publicFile = Join-Path $probeRoot 'signing/StudySub.SpeechProbe.cer'
$cert = [Security.Cryptography.X509Certificates.X509Certificate2]::new($publicFile)
if ($cert.Thumbprint -ne $thumbprint -or $cert.Subject -ne 'CN=StudySub Speech Probe') { throw 'Unexpected certificate; refusing.' }
$storeItem = "Cert:/LocalMachine/TrustedPeople/$thumbprint"
$receipt = Join-Path $probeRoot 'machine-trust-owned.json'
if ($Action -eq 'Add') {
    if (Test-Path -LiteralPath $storeItem) { throw 'Certificate already exists; refusing to assume ownership.' }
    if (Test-Path -LiteralPath $receipt) { throw 'Existing receipt; inspect before starting another test.' }
    Import-Certificate -FilePath $publicFile -CertStoreLocation 'Cert:/LocalMachine/TrustedPeople' | Out-Null
    @{ Thumbprint=$thumbprint; Store='LocalMachine/TrustedPeople'; CreatedFor='StudySub.SpeechProbe.Test' } | ConvertTo-Json | Set-Content -LiteralPath $receipt
} else {
    if (!(Test-Path -LiteralPath $receipt)) { throw 'No ownership receipt; refusing removal.' }
    $owned = Get-Content -LiteralPath $receipt -Raw | ConvertFrom-Json
    if ($owned.Thumbprint -ne $thumbprint -or $owned.Store -ne 'LocalMachine/TrustedPeople') { throw 'Invalid ownership receipt.' }
    if (Test-Path -LiteralPath $storeItem) { Remove-Item -LiteralPath $storeItem }
    Remove-Item -LiteralPath $receipt
}
@{ Action=$Action; Thumbprint=$thumbprint; Present=(Test-Path -LiteralPath $storeItem) } | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $probeRoot ('machine-trust-' + $Action.ToLowerInvariant() + '-result.json'))
