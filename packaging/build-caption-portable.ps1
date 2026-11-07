param(
    [string]$DotnetPath,
    [string]$PackageName = 'StudySub-0.4.0-ui-preview-win-x64',
    [string]$AudioHelperSource,
    [string]$AudioHelperManifest = (Join-Path $PSScriptRoot 'audio-helper-037-source.json'),
    [string]$InnoCompilerPath,
    [switch]$CreateZip,
    [switch]$CreateInstaller,
    [switch]$CreateTestInstaller
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if ($PackageName -notmatch '^[A-Za-z0-9][A-Za-z0-9._-]*$') { throw 'Invalid package name' }
$dist = Join-Path $root 'dist'
$releaseOutput = Join-Path $dist $PackageName
$archive = Join-Path $dist ($PackageName + '.zip')
$hashFile = $archive + '.sha256'
$taskBuild = Join-Path $root 'build'
$validationRoot = Join-Path $taskBuild 'installer-validation'
$python = Join-Path $root '.venv\Scripts\python.exe'
$guard = Join-Path $root 'packaging\caption_package_guard.py'
$iss = Join-Path $root 'packaging\caption-installer.iss'
$innoLanguages = Join-Path $root 'build\tools\inno-6.7.3\Languages'
if (-not $DotnetPath) { $DotnetPath = Join-Path $root 'build\dotnet-sdk\runtime\dotnet.exe' }
if (-not $InnoCompilerPath) { $InnoCompilerPath = Join-Path $root 'build\tools\inno-6.7.3\ISCC.exe' }
foreach ($required in @($DotnetPath, $python, $guard)) { if (-not (Test-Path -LiteralPath $required -PathType Leaf)) { throw "Required build tool missing: $required" } }
if (($CreateInstaller -or $CreateTestInstaller) -and (-not (Test-Path -LiteralPath $InnoCompilerPath -PathType Leaf) -or -not (Test-Path -LiteralPath (Join-Path $innoLanguages 'ChineseSimplified.isl')))) { throw 'Verified portable Inno Setup 6.7.3 compiler/language files are required.' }
if (-not (Test-Path -LiteralPath $dist)) { New-Item -ItemType Directory -Path $dist | Out-Null }
if (-not (Test-Path -LiteralPath $validationRoot)) { New-Item -ItemType Directory -Path $validationRoot | Out-Null }
if (Test-Path -LiteralPath $releaseOutput) { throw 'Package directory already exists; choose a new PackageName.' }
if ($CreateZip -and ((Test-Path -LiteralPath $archive) -or (Test-Path -LiteralPath $hashFile))) { throw 'ZIP or hash already exists; choose a new PackageName.' }

$env:DOTNET_CLI_HOME = Join-Path $taskBuild 'dotnet-home'
$env:APPDATA = Join-Path $taskBuild 'dotnet-appdata'
$env:NUGET_PACKAGES = Join-Path $taskBuild 'nuget-packages'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'
$env:DOTNET_NOLOGO = '1'
$staging = Join-Path $taskBuild ('caption-publish-' + [Guid]::NewGuid().ToString('N'))
$output = Join-Path $staging $PackageName
New-Item -ItemType Directory -Path $output -Force | Out-Null

$helperPinFamily = $null
if ($AudioHelperSource) {
    $helperSourceFull = [IO.Path]::GetFullPath($AudioHelperSource)
    $helperManifestFull = [IO.Path]::GetFullPath($AudioHelperManifest)
    $pinOutput = & $python $guard validate-helper-pair --repo-root $root --source $helperSourceFull --manifest $helperManifestFull
    if ($LASTEXITCODE) { throw 'Audio helper source/manifest pair is not an approved pinned pair.' }
    $helperPinFamily = [string]($pinOutput | Select-Object -Last 1)
}

function Publish-Project([string]$ProjectPath, [string]$Label) {
    & $DotnetPath restore $ProjectPath -r win-x64 --configfile (Join-Path $root 'desktop\NuGet.Config') -p:SelfContained=true -p:MSBuildEnableWorkloadResolver=false -p:BuildInParallel=false -m:1 -nr:false --verbosity minimal
    if ($LASTEXITCODE) { throw "$Label restore failed" }
    & $DotnetPath publish $ProjectPath -c Release -r win-x64 --self-contained true --no-restore -o $output -p:UseSharedCompilation=false -p:DebugType=None -p:DebugSymbols=false -p:MSBuildEnableWorkloadResolver=false -p:BuildInParallel=false -m:1 --verbosity minimal -nr:false
    if ($LASTEXITCODE) { throw "$Label publish failed" }
}

Publish-Project (Join-Path $root 'desktop\StudySub.Captions\StudySub.Captions.csproj') 'Captions app'
Publish-Project (Join-Path $root 'desktop\StudySub.AudioRoute\StudySub.AudioRoute.csproj') 'Audio controller'
Publish-Project (Join-Path $root 'desktop\StudySub.ExtensionHost\StudySub.ExtensionHost.csproj') 'Extension host'
Copy-Item -LiteralPath (Join-Path $output 'StudySub.Captions.exe') -Destination (Join-Path $output 'StudySub.Companion.exe')
$extensionOutput = Join-Path $output 'extension'
New-Item -ItemType Directory -Path $extensionOutput | Out-Null
Get-ChildItem -LiteralPath (Join-Path $root 'extension-captions') | Where-Object {
    $_.Name -notin @('ornamental-themes.css', 'themes')
} | ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $extensionOutput -Recurse }
Copy-Item -LiteralPath (Join-Path $root 'packaging\register-caption-extension.ps1') -Destination $output
Copy-Item -LiteralPath (Join-Path $root 'packaging\caption-registration-ownership.ps1') -Destination $output
$setupShortcut = @(Get-ChildItem -LiteralPath (Join-Path $root 'packaging') -File | Where-Object { $_.Extension -ieq '.cmd' -and $_.Name.StartsWith('StudySub', [StringComparison]::OrdinalIgnoreCase) })
$browserShortcut = @(Get-ChildItem -LiteralPath (Join-Path $root 'packaging') -File | Where-Object { $_.Extension -ieq '.url' -and $_.Name.StartsWith('StudySub', [StringComparison]::OrdinalIgnoreCase) })
if ($setupShortcut.Count -ne 1 -or $browserShortcut.Count -ne 1) { throw 'Expected one StudySub setup command and one browser-extension shortcut.' }
Copy-Item -LiteralPath $setupShortcut[0].FullName -Destination $output
Copy-Item -LiteralPath $browserShortcut[0].FullName -Destination $output
Copy-Item -LiteralPath (Join-Path $root 'packaging\caption-quick-start.md') -Destination $output
if ($AudioHelperSource) {
    $helperCopyOutput = & $python $guard copy-helper --source $helperSourceFull --target (Join-Path $output 'audio-helper') --manifest $AudioHelperManifest
    if ($LASTEXITCODE) { throw "Pinned audio helper family $helperPinFamily did not match its fixed source manifest." }
    $helperReuse = ($helperCopyOutput -join "`n") | ConvertFrom-Json
    $helperReuse | Add-Member -NotePropertyName pythonBaseline -NotePropertyValue '3.12 (project baseline; observed builder Python 3.12.10)'
    $helperReuse | Add-Member -NotePropertyName precompiledComponent -NotePropertyValue 'StudySub.AudioRelay PyInstaller onedir tree reused without rebuilding'
    $helperReuse | Add-Member -NotePropertyName sourceManifest -NotePropertyValue (Split-Path -Leaf $helperManifestFull)
    $helperReuse | Add-Member -NotePropertyName acceptanceLimit -NotePropertyValue 'Pinned helper copied without rebuilding; this evidence does not assert recognition or playback behavior.'
    $helperReuse.target = Join-Path $releaseOutput 'audio-helper'
    $helperEvidence = Join-Path $taskBuild ("audio-helper-$helperPinFamily-reuse.json")
    $helperReuse | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $helperEvidence -Encoding utf8
    Write-Output ("Pinned helper family $helperPinFamily copied and verified: " + $helperEvidence)
} else {
    $helperBuild = Join-Path $staging 'audio-build'
    & $python -m PyInstaller --clean --noconfirm --onedir --name StudySub.AudioRelay --paths (Join-Path $root 'src') --collect-binaries proctap --hidden-import proctap._native --collect-all soundcard --hidden-import _cffi_backend --copy-metadata numpy --copy-metadata proc-tap --copy-metadata SoundCard --copy-metadata cffi --distpath (Join-Path $helperBuild 'dist') --workpath (Join-Path $helperBuild 'work') --specpath $helperBuild (Join-Path $root 'desktop\audio_helper.py')
    if ($LASTEXITCODE) { throw 'Audio relay helper build failed' }
    Copy-Item -LiteralPath (Join-Path $helperBuild 'dist\StudySub.AudioRelay') -Destination (Join-Path $output 'audio-helper') -Recurse
    & $python (Join-Path $root 'packaging\write-audio-notices.py') (Join-Path $output 'audio-helper')
    if ($LASTEXITCODE) { throw 'Audio dependency notices failed' }
}
$upstream = Join-Path $root 'desktop\StudySub.Captions\upstream'
Copy-Item -LiteralPath (Join-Path $upstream 'LICENSE') -Destination (Join-Path $output 'LICENSE.txt')
Copy-Item -LiteralPath (Join-Path $upstream 'NOTICE.md') -Destination $output
Copy-Item -LiteralPath (Join-Path $upstream 'upstream-lock.json') -Destination $output
$portableGuide = @(Get-ChildItem -LiteralPath (Join-Path $root 'desktop\StudySub.Captions') -File -Filter '*.md')
if ($portableGuide.Count -ne 1) { throw 'Expected one portable usage guide in the Captions project directory.' }
Copy-Item -LiteralPath $portableGuide[0].FullName -Destination $output
$sdkRoot = Split-Path -Parent $DotnetPath
foreach ($notice in @('LICENSE.txt', 'ThirdPartyNotices.txt')) { if (Test-Path (Join-Path $sdkRoot $notice)) { Copy-Item (Join-Path $sdkRoot $notice) (Join-Path $output ('DOTNET-' + $notice)) } }

$evidence = Join-Path $taskBuild 'caption-package-evidence.json'
& $python $guard validate --root $output --evidence $evidence
if ($LASTEXITCODE) { throw 'Payload guard rejected the generated package.' }
$workspacePrefix = [IO.Path]::GetFullPath($root).TrimEnd([IO.Path]::DirectorySeparatorChar) + [IO.Path]::DirectorySeparatorChar
foreach ($moveTarget in @($output, $releaseOutput)) {
    $absoluteMoveTarget = [IO.Path]::GetFullPath($moveTarget)
    if (-not $absoluteMoveTarget.StartsWith($workspacePrefix, [StringComparison]::OrdinalIgnoreCase)) { throw 'Publish move must stay inside the workspace.' }
}
Move-Item -LiteralPath $output -Destination $releaseOutput
Write-Output ('Validated payload: ' + $releaseOutput)

if ($CreateZip) {
    & $python $guard zip --root $releaseOutput --archive $archive --package-name $PackageName --evidence $evidence
    if ($LASTEXITCODE) { throw 'ZIP creation/verification failed.' }
    $zipHash = (Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash.ToLowerInvariant()
    Set-Content -LiteralPath $hashFile -Value ($zipHash + '  ' + [IO.Path]::GetFileName($archive)) -Encoding ascii
    $chinesePathPrefix = ([char]0x4E2D).ToString() + [char]0x6587 + ' ' + [char]0x7A7A + [char]0x683C + [char]0x89E3 + [char]0x538B + '-'
    $extractDirectory = Join-Path $validationRoot ($chinesePathPrefix + [Guid]::NewGuid().ToString('N'))
    & $python $guard extract-verify --archive $archive --destination $extractDirectory --package-name $PackageName --evidence $evidence
    if ($LASTEXITCODE) { throw 'ZIP safe extraction/hash verification failed.' }
    Write-Output ('ZIP SHA256: ' + $zipHash)
}

$runSetupSmoke = {
    param([string]$Payload, [string]$WorkDir)
    $smokeProgram = Join-Path $Payload 'StudySub.Captions.exe'
    if (-not (Test-Path -LiteralPath (Join-Path $Payload 'audio-helper\StudySub.AudioRelay.exe')) -or -not (Test-Path -LiteralPath (Join-Path $Payload 'StudySub.AudioRoute.exe'))) { throw 'Setup smoke requires the complete audio helper/controller payload.' }
    New-Item -ItemType Directory -Path $WorkDir -Force | Out-Null
    Set-Content -LiteralPath (Join-Path $Payload 'installed-mode.flag') -Value 'smoke installed mode' -Encoding ascii
    $localApp = Join-Path $WorkDir 'localappdata'
    $reportPath = Join-Path $WorkDir 'setup-smoke.json'
    $env:STUDYSUB_SETUP_SMOKE_PROGRAM = $Payload
    $env:STUDYSUB_SETUP_SMOKE_LOCALAPPDATA = $localApp
    $env:STUDYSUB_SETUP_SMOKE_OUTPUT = $reportPath
    $process = Start-Process -FilePath $smokeProgram -ArgumentList '--setup-smoke' -WindowStyle Hidden -PassThru
    if (-not $process.WaitForExit(45000)) { Stop-Process -Id $process.Id -Force; throw 'Setup smoke exceeded 45 seconds.' }
    if ($process.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $reportPath)) { throw "Setup smoke failed (exit $($process.ExitCode))." }
    $report = Get-Content -LiteralPath $reportPath -Raw | ConvertFrom-Json
    if (-not $report.DataWritable -or -not $report.CableInventorySucceeded -or $report.CableInventorySkipped) { throw 'Setup smoke did not prove writable data path and successful helper inventory.' }
    if ([string]::IsNullOrWhiteSpace($report.Helper) -or $report.Helper -notmatch '已准备就绪|已准备好' -or -not (Test-Path -LiteralPath (Join-Path $localApp 'StudySub\data'))) { throw 'Setup smoke did not confirm helper and isolated data path.' }
    if (Test-Path -LiteralPath (Join-Path $Payload 'data')) { throw 'Setup smoke wrote into the program directory.' }
    return $report
}
$smokeCopy = Join-Path $taskBuild ('smoke-' + [Guid]::NewGuid().ToString('N').Substring(0, 8))
Copy-Item -LiteralPath $releaseOutput -Destination $smokeCopy -Recurse
$smokeReport = & $runSetupSmoke $smokeCopy (Join-Path $validationRoot ('setup-smoke-' + [Guid]::NewGuid().ToString('N')))
Write-Output ('Setup smoke passed: DataWritable=' + $smokeReport.DataWritable + ', CableInventorySucceeded=' + $smokeReport.CableInventorySucceeded + ', CableInventorySkipped=' + $smokeReport.CableInventorySkipped)

if ($CreateInstaller -or $CreateTestInstaller) {
    $installerScript = Join-Path $PSScriptRoot 'build-caption-installer.ps1'
    if ($CreateInstaller -and $CreateTestInstaller) {
        & $installerScript -PayloadDirectory $releaseOutput -PackageName $PackageName -CreateTestInstaller
    } elseif ($CreateTestInstaller) {
        & $installerScript -PayloadDirectory $releaseOutput -PackageName $PackageName -CreateTestInstaller -SkipReleaseInstaller
    } else {
        & $installerScript -PayloadDirectory $releaseOutput -PackageName $PackageName
    }
    if ($LASTEXITCODE) { throw 'Installer compile or isolated lifecycle validation failed.' }
}
