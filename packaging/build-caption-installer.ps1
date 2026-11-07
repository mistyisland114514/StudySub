param(
    [Parameter(Mandatory = $true)][string]$PayloadDirectory,
    [string]$PackageName,
    [string]$PackageVersion,
    [string]$InnoCompilerPath,
    [switch]$SkipReleaseInstaller,
    [switch]$CompileBranchesOnly,
    [switch]$CreateTestInstaller
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$payload = [IO.Path]::GetFullPath($PayloadDirectory)
$dist = Join-Path $root 'dist'
$validationRoot = Join-Path $root 'build\installer-validation'
$innoLanguages = Join-Path $root 'build\tools\inno-6.7.3\Languages'
$python = Join-Path $root '.venv\Scripts\python.exe'
$guard = Join-Path $root 'packaging\caption_package_guard.py'
$iss = Join-Path $root 'packaging\caption-installer.iss'
if (-not $InnoCompilerPath) { $InnoCompilerPath = Join-Path $root 'build\tools\inno-6.7.3\ISCC.exe' }
foreach ($required in @($payload, $InnoCompilerPath, $innoLanguages, $python, $guard, $iss)) {
    if (-not (Test-Path -LiteralPath $required)) { throw "Required existing-payload build input missing: $required" }
}
if (-not (Test-Path -LiteralPath (Join-Path $payload 'StudySub.Captions.exe')) -or -not (Test-Path -LiteralPath (Join-Path $payload 'audio-helper\StudySub.AudioRelay.exe'))) { throw 'Payload is incomplete.' }
if (Test-Path -LiteralPath (Join-Path $payload 'installed-mode.flag')) { throw 'Clean ZIP/payload must not contain installed-mode.flag.' }
$captionsAssembly = Join-Path $payload 'StudySub.Captions.dll'
if (-not (Test-Path -LiteralPath $captionsAssembly -PathType Leaf)) { throw 'Payload is missing StudySub.Captions.dll version metadata.' }
$assemblyVersion = [Reflection.AssemblyName]::GetAssemblyName($captionsAssembly).Version
if ($null -eq $assemblyVersion -or $assemblyVersion.Revision -gt 0) { throw 'Payload assembly version is not a supported three-part release version.' }
$payloadVersion = '{0}.{1}.{2}' -f $assemblyVersion.Major, $assemblyVersion.Minor, $assemblyVersion.Build
if ($PackageVersion -and $PackageVersion -ne $payloadVersion) { throw "Requested PackageVersion $PackageVersion does not match validated payload $payloadVersion." }
$PackageVersion = $payloadVersion
if (-not $PackageName) { $PackageName = "StudySub-ExtensionCompanion-$PackageVersion-full-entry-preview-win-x64" }
if ($PackageName -notmatch ('-' + [regex]::Escape($PackageVersion) + '-')) { throw "PackageName must identify payload version $PackageVersion." }
New-Item -ItemType Directory -Path $dist,$validationRoot -Force | Out-Null
$evidence = Join-Path $root 'build\caption-package-evidence.json'
& $python $guard validate --root $payload --evidence $evidence
if ($LASTEXITCODE) { throw 'Payload guard rejected the existing payload.' }

$installerName = $PackageName + '-Setup'
$installerPath = Join-Path $dist ($installerName + '.exe')
$releasePreprocessed = Join-Path $validationRoot 'release-caption-installer.preprocessed.iss'
if (-not $SkipReleaseInstaller) {
    if (Test-Path -LiteralPath $installerPath) { throw "Refusing to overwrite existing installer: $installerPath" }
    $releaseOutputDir = $dist
    $releaseOutputName = $installerName
} elseif (-not (Test-Path -LiteralPath $installerPath -PathType Leaf)) {
    throw "Cannot skip release compile because the installer is missing: $installerPath"
} else {
    $releaseOutputDir = Join-Path $validationRoot 'release-branch-check'
    New-Item -ItemType Directory -Path $releaseOutputDir -Force | Out-Null
    $releaseOutputName = $PackageName + '-ReleaseBranchCheck'
}
$compileOptions = @()
if ($CompileBranchesOnly) { $compileOptions += '/O-' }
$env:STUDYSUB_ISPP_EVIDENCE_FILE = $releasePreprocessed
& $InnoCompilerPath @compileOptions "/DPayloadDir=$payload" "/DOutputDir=$releaseOutputDir" "/DInnoLanguages=$innoLanguages" "/DWorkspaceRoot=$root" "/DPackageVersion=$PackageVersion" '/DTestBuild=0' "/DInstallerBaseName=$releaseOutputName" $iss
$env:STUDYSUB_ISPP_EVIDENCE_FILE = $null
if ($LASTEXITCODE) { throw 'Normal per-user installer branch compile failed.' }
if (-not (Test-Path -LiteralPath $releasePreprocessed -PathType Leaf)) { throw 'Release ISPP preprocessor evidence was not written.' }
if (-not $SkipReleaseInstaller) {
    if ($LASTEXITCODE) { throw 'Normal per-user installer compile failed.' }
} else {
    $branchCheckExe = Join-Path $releaseOutputDir ($releaseOutputName + '.exe')
    if (-not $CompileBranchesOnly -and -not (Test-Path -LiteralPath $branchCheckExe -PathType Leaf)) { throw 'Release branch-check installer was not produced.' }
}
$installerHash = (Get-FileHash -LiteralPath $installerPath -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -LiteralPath ($installerPath + '.sha256') -Value ($installerHash + '  ' + [IO.Path]::GetFileName($installerPath)) -Encoding ascii
Write-Output ('Published installer: ' + $installerPath + ' SHA256=' + $installerHash)

if (-not $CreateTestInstaller) { return }

$testRoot = Join-Path $validationRoot ('installer-lifecycle-' + [Guid]::NewGuid().ToString('N'))
$compilerDir = Join-Path $testRoot 'compiler'
New-Item -ItemType Directory -Path $compilerDir -Force | Out-Null
$testInstallerName = 'StudySub-TestBuild-' + [Guid]::NewGuid().ToString('N')
$testPreprocessed = Join-Path $testRoot 'testbuild-caption-installer.preprocessed.iss'
$env:STUDYSUB_ISPP_EVIDENCE_FILE = $testPreprocessed
& $InnoCompilerPath @compileOptions "/DPayloadDir=$payload" "/DOutputDir=$compilerDir" "/DInnoLanguages=$innoLanguages" "/DWorkspaceRoot=$root" "/DPackageVersion=$PackageVersion" "/DTestRoot=$testRoot" '/DTestBuild=1' "/DInstallerBaseName=$testInstallerName" $iss
$env:STUDYSUB_ISPP_EVIDENCE_FILE = $null
if ($LASTEXITCODE) { throw 'TestBuild installer compile failed.' }
if (-not (Test-Path -LiteralPath $testPreprocessed -PathType Leaf)) { throw 'TestBuild ISPP preprocessor evidence was not written.' }
$releasePreText = Get-Content -LiteralPath $releasePreprocessed -Raw
$testPreText = Get-Content -LiteralPath $testPreprocessed -Raw
foreach ($expected in @('Name: "{autoprograms}', 'Parameters: "--setup"; Description:', 'if CurUninstallStep = usUninstall', 'caption-registration-ownership.ps1', 'UsePreviousAppDir=no', 'UsePreviousTasks=no')) {
    if (-not $releasePreText.Contains($expected)) { throw "Release preprocessed branch is missing: $expected" }
}
if (-not $testPreText.Contains('CreateUninstallRegKey=no')) { throw 'TestBuild preprocessed branch does not disable uninstall registry entry creation.' }
foreach ($forbidden in @('Name: "{autoprograms}', 'Name: "{autodesktop}', 'Parameters: "--setup"; Description:', 'if CurUninstallStep = usUninstall', 'caption-registration-ownership.ps1', 'WindowsPowerShell\v1.0\powershell.exe')) {
    if ($testPreText.Contains($forbidden)) { throw "TestBuild preprocessed branch unexpectedly includes release-only entry: $forbidden" }
}
$branchEvidence = [pscustomobject]@{
    testBuildCompilerDefine = '1'; releaseCompilerDefine = '0'
    testBuildPreprocessedSha256 = (Get-FileHash -LiteralPath $testPreprocessed -Algorithm SHA256).Hash.ToLowerInvariant()
    releasePreprocessedSha256 = (Get-FileHash -LiteralPath $releasePreprocessed -Algorithm SHA256).Hash.ToLowerInvariant()
    testBuildArpDisabled = $testPreText.Contains('CreateUninstallRegKey=no')
    testBuildReleaseOnlyEntriesAbsent = $true
    releaseShortcutsSetupAndHostCleanupPresent = $true
    testBuildPreprocessedFile = $testPreprocessed; releasePreprocessedFile = $releasePreprocessed
}
$branchEvidence | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $testRoot 'installer-branch-validation.json') -Encoding utf8
if ($CompileBranchesOnly) {
    Write-Output ('Release and TestBuild ISPP branch evidence passed: ' + (Join-Path $testRoot 'installer-branch-validation.json'))
    return
}
$testExe = Join-Path $compilerDir ($testInstallerName + '.exe')
$installDir = Join-Path $testRoot 'install'
$localData = Join-Path $testRoot 'localappdata\StudySub\data'
New-Item -ItemType Directory -Path $localData -Force | Out-Null
$sentinel = Join-Path $localData 'preserve-through-install-update-uninstall.json'
Set-Content -LiteralPath $sentinel -Value '{"synthetic":true}' -Encoding utf8
$log = Join-Path $testRoot 'installer-lifecycle.log'
$quotedDir = '"' + $installDir + '"'
$quotedLog = '"' + $log + '"'
$args = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', ('/DIR=' + $quotedDir), ('/LOG=' + $quotedLog))
$installProcess = Start-Process -FilePath $testExe -ArgumentList $args -WindowStyle Hidden -Wait -PassThru
if ($installProcess.ExitCode -ne 0) { throw 'TestBuild installation failed.' }
$knownApp = Join-Path $installDir 'StudySub.Captions.exe'
if (-not (Test-Path -LiteralPath (Join-Path $installDir 'installed-mode.flag')) -or -not (Test-Path -LiteralPath (Join-Path $installDir 'audio-helper\StudySub.AudioRelay.exe'))) { throw 'TestBuild install did not include marker/helper.' }
Set-Content -LiteralPath $knownApp -Value 'synthetic upgrade probe' -Encoding ascii
$upgradeProcess = Start-Process -FilePath $testExe -ArgumentList $args -WindowStyle Hidden -Wait -PassThru
if ($upgradeProcess.ExitCode -ne 0) { throw 'TestBuild update/reinstall failed.' }
$expectedAppHash = (Get-FileHash -LiteralPath (Join-Path $payload 'StudySub.Captions.exe') -Algorithm SHA256).Hash
if ((Get-FileHash -LiteralPath $knownApp -Algorithm SHA256).Hash -ne $expectedAppHash) { throw 'Update did not restore the packaged application binary.' }
if ((Get-Content -LiteralPath $sentinel -Raw).Trim() -ne '{"synthetic":true}') { throw 'Synthetic user data changed during update.' }
$uninstaller = Join-Path $installDir 'unins000.exe'
$uninstallArgs = @('/VERYSILENT', '/SUPPRESSMSGBOXES', '/NORESTART', ('/LOG=' + $quotedLog))
$uninstallProcess = Start-Process -FilePath $uninstaller -ArgumentList $uninstallArgs -WindowStyle Hidden -Wait -PassThru
if ($uninstallProcess.ExitCode -ne 0) { throw 'TestBuild uninstall failed.' }
if (Test-Path -LiteralPath $knownApp) { throw 'Uninstall left packaged app files behind.' }
if (Test-Path -LiteralPath (Join-Path $installDir 'installed-mode.flag')) { throw 'Uninstall did not remove its own installed-mode marker.' }
if ((Get-Content -LiteralPath $sentinel -Raw).Trim() -ne '{"synthetic":true}') { throw 'Uninstall changed synthetic user data.' }
$report = [pscustomobject]@{
    installExit = $installProcess.ExitCode; updateExit = $upgradeProcess.ExitCode; uninstallExit = $uninstallProcess.ExitCode
    appHashRestored = $expectedAppHash; dataSentinelPreserved = $true; installedMarkerRemoved = $true
    arpEntryCreated = 'pending-current-external-read'; arpServerEnumValuesReturnValue = $null; arpServerEnumValuesEvidence = $null
    testBuildShortcutsEnabled = $false; testBuildPostInstallSetupEnabled = $false; hostCleanupEnabled = $false
    sourceBranchEvidence = Join-Path $testRoot 'installer-branch-validation.json'
    testInstaller = $testExe; lifecycleLog = $log
}
$report | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $testRoot 'installer-validation.json') -Encoding utf8
Write-Output ('TestBuild install/update/uninstall passed in isolated path: ' + $testRoot)
Write-Output ('Evidence: ' + (Join-Path $testRoot 'installer-validation.json'))
