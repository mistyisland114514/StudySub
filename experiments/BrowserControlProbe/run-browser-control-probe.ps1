param(
    [string]$PackageDirectory = "build/full-entry-phase2"
)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
$env:DOTNET_CLI_HOME = (Resolve-Path (Join-Path $repo 'build/dotnet-home')).Path
$env:NUGET_PACKAGES = (Resolve-Path (Join-Path $repo 'build/nuget-packages')).Path
$env:APPDATA = $env:DOTNET_CLI_HOME
$env:LOCALAPPDATA = $env:DOTNET_CLI_HOME
$dotnet = (Resolve-Path (Join-Path $repo 'build/dotnet-sdk/runtime/dotnet.exe')).Path
$packageRoot = (Resolve-Path (Join-Path $repo $PackageDirectory)).Path
foreach ($required in @('StudySub.ExtensionHost.exe', 'StudySub.ExtensionHost.runtimeconfig.json', 'StudySub.Captions.exe', 'StudySub.Captions.runtimeconfig.json', 'coreclr.dll', 'hostfxr.dll')) {
    if (-not (Test-Path -LiteralPath (Join-Path $packageRoot $required) -PathType Leaf)) { throw "Self-contained source package is missing $required" }
}
if (Test-Path -LiteralPath (Join-Path $packageRoot 'installed-mode.flag')) { throw 'Probe source unexpectedly selects installed data mode.' }
if (Test-Path -LiteralPath (Join-Path $packageRoot 'data')) { throw 'Probe source contains a data directory; refusing to copy it.' }

$runId = [guid]::NewGuid().ToString('N')
$runRoot = Join-Path $repo ("build/audio-routing/browser-control-probe-" + $runId)
$appRoot = Join-Path $runRoot 'app'
$localAppData = Join-Path $runRoot 'localappdata'
$probeStage = Join-Path $runRoot 'probe-stage'
New-Item -ItemType Directory -Path $appRoot, $localAppData, $probeStage | Out-Null
Copy-Item -Path (Join-Path $packageRoot '*') -Destination $appRoot -Recurse -Force

$sharedFiles = @('StudySub.Captions.Core.dll', 'StudySub.ExtensionHost.exe', 'StudySub.ExtensionHost.dll', 'StudySub.ExtensionHost.deps.json', 'StudySub.ExtensionHost.runtimeconfig.json')
$sharedBefore = @{}
foreach ($name in $sharedFiles) { $sharedBefore[$name] = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $appRoot $name)).Hash }

& $dotnet restore (Join-Path $PSScriptRoot 'BrowserControlProbe.csproj') --configfile (Join-Path $repo 'desktop/NuGet.Config') -r win-x64 -p:MSBuildEnableWorkloadResolver=false -p:BuildInParallel=false
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
& $dotnet publish (Join-Path $PSScriptRoot 'BrowserControlProbe.csproj') -c Release -r win-x64 --self-contained true --no-restore -p:MSBuildEnableWorkloadResolver=false -p:BuildInParallel=false -p:UseSharedCompilation=false -m:1 -nr:false -o $probeStage -v:minimal
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$candidateCoreHash = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $appRoot 'StudySub.Captions.Core.dll')).Hash
$probeCoreHash = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $probeStage 'StudySub.Captions.Core.dll')).Hash
if ($candidateCoreHash -ne $probeCoreHash) { throw 'Probe and candidate Core hashes differ; refusing to mix binaries.' }
foreach ($name in @('StudySub.Captions.exe', 'StudySub.Captions.dll', 'StudySub.Captions.deps.json', 'StudySub.Captions.runtimeconfig.json')) {
    $staged = Join-Path $probeStage $name
    if (-not (Test-Path -LiteralPath $staged -PathType Leaf)) { throw "Probe publish is missing $name" }
    Copy-Item -LiteralPath $staged -Destination (Join-Path $appRoot $name) -Force
}
foreach ($name in $sharedFiles) {
    $after = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $appRoot $name)).Hash
    if ($after -ne $sharedBefore[$name]) { throw "Candidate shared file changed during probe overlay: $name" }
}
$sharedEvidence = foreach ($name in $sharedFiles) {
    $appHash = (Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $appRoot $name)).Hash
    [pscustomobject]@{ file = $name; sourceHash = $sharedBefore[$name]; appHashAfterProbeOverlay = $appHash; unchanged = ($sharedBefore[$name] -eq $appHash) }
}
$composition = [pscustomobject]@{
    schema = 1
    probeCoreHash = $probeCoreHash
    candidateCoreHash = $candidateCoreHash
    probeCoreMatchesCandidate = ($probeCoreHash -eq $candidateCoreHash)
    probeOverlayAllowlist = @('StudySub.Captions.exe', 'StudySub.Captions.dll', 'StudySub.Captions.deps.json', 'StudySub.Captions.runtimeconfig.json')
    sharedFiles = @($sharedEvidence)
}
Set-Content -LiteralPath (Join-Path $runRoot 'composition.json') -Value ($composition | ConvertTo-Json -Depth 5) -Encoding utf8

$result = Join-Path $runRoot 'browser-control-probe.json'
$env:APPDATA = $localAppData
$env:LOCALAPPDATA = $localAppData
Push-Location $appRoot
try {
    & (Join-Path $appRoot 'StudySub.Captions.exe') --run $result
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
} finally { Pop-Location }
Write-Output "Evidence: $result"
