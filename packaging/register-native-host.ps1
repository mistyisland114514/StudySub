param(
    [Parameter(Mandatory = $true)]
    [ValidatePattern('^[a-p]{32}$')]
    [string]$ExtensionId,

    [Parameter(Mandatory = $true)]
    [string]$HostExePath
)

$resolvedHost = (Resolve-Path -LiteralPath $HostExePath -ErrorAction Stop).Path
if (-not (Test-Path -LiteralPath $resolvedHost -PathType Leaf)) {
    throw "Native Messaging host executable not found: $HostExePath"
}

$hostName = 'com.studysub.asr'
$userDataRoot = [Environment]::GetFolderPath('LocalApplicationData')
$hostDirectory = Join-Path $userDataRoot 'StudySub\native-host'
$manifestPath = Join-Path $hostDirectory 'host-manifest.json'
$registryPath = "HKCU:\Software\Microsoft\Edge\NativeMessagingHosts\$hostName"

New-Item -ItemType Directory -Path $hostDirectory -Force | Out-Null
$manifest = @{
    name = $hostName
    description = 'StudySub local streaming ASR'
    path = $resolvedHost
    type = 'stdio'
    allowed_origins = @("chrome-extension://$ExtensionId/")
} | ConvertTo-Json -Depth 4
[System.IO.File]::WriteAllText($manifestPath, $manifest, [System.Text.UTF8Encoding]::new($false))
New-Item -Path $registryPath -Force | Out-Null
Set-Item -Path $registryPath -Value $manifestPath

Write-Host "Registered StudySub Native Messaging host for this Windows user."
Write-Host "Manifest: $manifestPath"
Write-Host "Allowed Edge extension: $ExtensionId"
