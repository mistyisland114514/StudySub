param(
    [ValidatePattern('^[A-Za-z0-9][A-Za-z0-9._-]*$')]
    [string]$OutputName = 'StudySub-verified'
)

$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$python = Join-Path $projectRoot '.venv\Scripts\python.exe'
$modelName = 'sherpa-onnx-streaming-zipformer-en-2023-06-26'
$modelSource = Join-Path $projectRoot "models\$modelName"
$packageDirectory = Join-Path $projectRoot "dist\$OutputName"
$buildDirectory = Join-Path $projectRoot "build\$OutputName"
if (Test-Path -LiteralPath $packageDirectory) {
    throw "Package output already exists; preserve it and choose a new -OutputName: $packageDirectory"
}
$iconPath = Join-Path $PSScriptRoot 'assets\studysub.ico'
$translationModelName = 'translate-en_zh-1_9'
$translationModelSource = Join-Path $projectRoot "models\$translationModelName"
if (-not (Test-Path -LiteralPath (Join-Path $translationModelSource 'model\model.bin') -PathType Leaf)) {
    throw 'Local translation model is missing. Run packaging/install_translation_model.py first.'
}
$requiredModelFiles = @(
    'encoder-epoch-99-avg-1-chunk-16-left-128.int8.onnx',
    'decoder-epoch-99-avg-1-chunk-16-left-128.onnx',
    'joiner-epoch-99-avg-1-chunk-16-left-128.int8.onnx',
    'tokens.txt'
)

if (-not (Test-Path -LiteralPath $python -PathType Leaf)) {
    throw 'Project .venv Python was not found. Follow the README setup instructions first.'
}
if (-not (Test-Path -LiteralPath $modelSource -PathType Container)) {
    throw "Approved local ASR model was not found: $modelSource"
}
& $python -c 'import proctap, ctranslate2, sentencepiece'
if ($LASTEXITCODE -ne 0) {
    throw 'The process-audio and local-translation extras are required for this package.'
}
foreach ($name in $requiredModelFiles) {
    if (-not (Test-Path -LiteralPath (Join-Path $modelSource $name) -PathType Leaf)) {
        throw "Required model file is missing: $name"
    }
}

& $python (Join-Path $PSScriptRoot 'build_icon.py')
if ($LASTEXITCODE -ne 0) { throw "Icon generation failed with exit code $LASTEXITCODE" }

Push-Location $projectRoot
$originalPath = $env:PATH
$pathSeparator = [System.IO.Path]::PathSeparator
# The Codex runtime can add Poppler's ICU 78 DLLs to PATH. PyInstaller then
# bundles them beside PySide6, but this Qt build imports the unversioned ICU
# API supplied by Windows. Keep this unrelated Poppler directory out of the
# build subprocess so it cannot shadow the compatible Windows ICU DLLs.
$buildPathEntries = $originalPath.Split($pathSeparator) | Where-Object {
    $_ -and $_ -notmatch '(?i)\\poppler\\Library\\bin\\?$'
}
$env:PATH = $buildPathEntries -join $pathSeparator
try {
    & $python -m PyInstaller --noconfirm --clean --onedir --windowed --name StudySub `
        --icon $iconPath --add-data "$iconPath;." `
        --specpath (Join-Path $buildDirectory 'desktop') `
        --distpath $packageDirectory `
        --workpath (Join-Path $buildDirectory 'desktop') `
        --paths (Join-Path $projectRoot 'src') `
        --collect-all sherpa_onnx --collect-all proctap --collect-all scipy `
        --collect-all ctranslate2 --collect-all sentencepiece `
        (Join-Path $PSScriptRoot 'desktop_entry.py')
    if ($LASTEXITCODE -ne 0) { throw "Desktop build failed with exit code $LASTEXITCODE" }

    & $python -m PyInstaller --noconfirm --clean --onedir --console --name StudySubNativeHost `
        --specpath (Join-Path $buildDirectory 'native-host') `
        --distpath $packageDirectory `
        --workpath (Join-Path $buildDirectory 'native-host') `
        --paths (Join-Path $projectRoot 'src') --collect-all sherpa_onnx `
        --collect-all ctranslate2 --collect-all sentencepiece `
        (Join-Path $PSScriptRoot 'native_host_entry.py')
    if ($LASTEXITCODE -ne 0) { throw "Native host build failed with exit code $LASTEXITCODE" }
} finally {
    $env:PATH = $originalPath
    Pop-Location
}

$modelOutput = Join-Path $packageDirectory "models\$modelName"
New-Item -ItemType Directory -Path $modelOutput -Force | Out-Null
foreach ($name in $requiredModelFiles) {
    Copy-Item -LiteralPath (Join-Path $modelSource $name) -Destination $modelOutput -Force
}
$translationModelOutput = Join-Path $packageDirectory "models\$translationModelName"
Copy-Item -LiteralPath $translationModelSource -Destination $translationModelOutput -Recurse
Copy-Item -LiteralPath (Join-Path $projectRoot 'docs\TRANSLATION_MODEL.md') -Destination $packageDirectory

$desktopExe = Join-Path $packageDirectory 'StudySub\StudySub.exe'
$hostExe = Join-Path $packageDirectory 'StudySubNativeHost\StudySubNativeHost.exe'
if (-not (Test-Path -LiteralPath $desktopExe -PathType Leaf)) { throw "Missing app: $desktopExe" }
if (-not (Test-Path -LiteralPath $hostExe -PathType Leaf)) { throw "Missing host: $hostExe" }
Write-Host "Built desktop app: $desktopExe"
Write-Host "Built browser host: $hostExe"
Write-Host "Shared model copied once to: $modelOutput"
Write-Host 'No recordings or bundled sample WAVs were copied.'
