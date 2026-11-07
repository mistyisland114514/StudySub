$ErrorActionPreference = 'Stop'

$hostName = 'com.studysub.asr'
$registryPath = "HKCU:\Software\Microsoft\Edge\NativeMessagingHosts\$hostName"
if (-not (Test-Path -LiteralPath $registryPath)) {
    Write-Host 'StudySub Native Messaging host is not registered for this user.'
    exit 0
}

$registeredManifest = (Get-Item -LiteralPath $registryPath).GetValue('')
$expectedDirectory = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'StudySub\native-host'
$expectedManifest = [System.IO.Path]::GetFullPath((Join-Path $expectedDirectory 'host-manifest.json'))
if (-not $registeredManifest -or
    [System.IO.Path]::GetFullPath($registeredManifest) -ne $expectedManifest) {
    throw "Refusing to remove an unexpected registration: $registeredManifest"
}

$manifest = Get-Content -LiteralPath $expectedManifest -Raw | ConvertFrom-Json
if ($manifest.name -ne $hostName) {
    throw "Refusing to remove a manifest for an unexpected host: $($manifest.name)"
}

Remove-Item -LiteralPath $registryPath
Write-Host 'Removed only the StudySub Native Messaging registry entry for this user.'
Write-Host "The manifest was preserved at: $expectedManifest"
