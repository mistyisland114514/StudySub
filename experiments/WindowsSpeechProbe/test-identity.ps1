param([ValidateSet('Register','RegisterWithMachineTrust','Run','Remove')][string]$Action)
$ErrorActionPreference = 'Stop'
if (!$Action) { throw 'Choose Register, Run or Remove. Register requires explicit authorization for the temporary certificate trust.' }
$workspace = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$probeRoot = Join-Path $workspace 'build/speech-api-probe'
$expectedThumbprint = 'E5C13D031DD83041488BB7949B8828B290F389EB'
$expectedPackageHash = 'B8183E0778955E7003BCBAC3D1B90B73469DC6CD433BA7701B350EA463DDB33D'
$packageName = 'StudySub.SpeechProbe.Test'
if ($Action -in @('Register', 'RegisterWithMachineTrust')) {
    $packagePath = Join-Path $probeRoot 'StudySub.SpeechProbe.Test.signed.msix'
    $certificatePath = Join-Path $probeRoot 'signing/StudySub.SpeechProbe.cer'
    if ((Get-FileHash -LiteralPath $packagePath -Algorithm SHA256).Hash -ne $expectedPackageHash) { throw 'Unexpected test package hash.' }
    $certificate = [Security.Cryptography.X509Certificates.X509Certificate2]::new($certificatePath)
    if ($certificate.Thumbprint -ne $expectedThumbprint -or $certificate.Subject -ne 'CN=StudySub Speech Probe') { throw 'Unexpected certificate.' }
    if (Get-AppxPackage -Name $packageName) { throw 'Test package already registered; do not overwrite.' }
    $importedUserTrust = $false
    if ($Action -eq 'RegisterWithMachineTrust') {
        if (!(Test-Path -LiteralPath "Cert:/LocalMachine/TrustedPeople/$expectedThumbprint")) { throw 'Authorized machine test trust has not been added.' }
    } else {
        if (Test-Path -LiteralPath "Cert:/CurrentUser/TrustedPeople/$expectedThumbprint") { throw 'Temporary user certificate already exists; inspect ownership first.' }
        Import-Certificate -FilePath $certificatePath -CertStoreLocation 'Cert:/CurrentUser/TrustedPeople' | Out-Null
        $importedUserTrust = $true
    }
    try {
        Add-AppxPackage -Path $packagePath -ExternalLocation (Join-Path $probeRoot 'publish') -ErrorAction Stop
    } catch {
        # Remove only the exact temporary certificate imported above.
        if ($importedUserTrust) { Remove-Item -LiteralPath "Cert:/CurrentUser/TrustedPeople/$expectedThumbprint" }
        throw
    }
    Get-AppxPackage -Name $packageName | Select-Object Name,PackageFullName
} elseif ($Action -eq 'Run') {
    if (!(Get-AppxPackage -Name $packageName)) { throw 'Register the authorized test identity first.' }
    $env:DOTNET_ROOT = Join-Path $workspace 'build/dotnet-sdk/runtime'
    $fixture = Join-Path $probeRoot 'publish/synthetic-english.wav'
    & (Join-Path $probeRoot 'publish/WindowsSpeechProbe.exe') --prepare --stream $fixture 2> (Join-Path $probeRoot 'packaged-progress.log') | Tee-Object -FilePath (Join-Path $probeRoot 'packaged-result.json')
} else {
    $package = Get-AppxPackage -Name $packageName
    if ($package) { Remove-AppxPackage -Package $package.PackageFullName -ErrorAction Stop }
    $certificateItem = "Cert:/CurrentUser/TrustedPeople/$expectedThumbprint"
    # CurrentUser can expose an inherited LocalMachine certificate: remove it only from its real store.
    if (!(Test-Path -LiteralPath "Cert:/LocalMachine/TrustedPeople/$expectedThumbprint") -and (Test-Path -LiteralPath $certificateItem)) { Remove-Item -LiteralPath $certificateItem }
    Write-Output 'Owned test app removed; user trust cleaned where locally owned. Machine trust uses machine-test-trust.ps1 -Action Remove.'
}
