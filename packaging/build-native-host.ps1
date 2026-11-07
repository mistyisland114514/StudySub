$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path -Parent $PSScriptRoot
$python = Join-Path $projectRoot '.venv\Scripts\python.exe'
$modelName = 'sherpa-onnx-streaming-zipformer-en-2023-06-26'
$modelSource = Join-Path $projectRoot "models\$modelName"
$outputDirectory = Join-Path $projectRoot 'dist\studysub-native-host'

if (-not (Test-Path -LiteralPath $python -PathType Leaf)) {
    throw 'Project .venv Python was not found. Follow the README setup instructions first.'
}
if (-not (Test-Path -LiteralPath $modelSource -PathType Container)) {
    throw "Approved local ASR model was not found: $modelSource"
}

$requiredModelFiles = @(
    'encoder-epoch-99-avg-1-chunk-16-left-128.int8.onnx',
    'decoder-epoch-99-avg-1-chunk-16-left-128.onnx',
    'joiner-epoch-99-avg-1-chunk-16-left-128.int8.onnx',
    'tokens.txt'
)
foreach ($name in $requiredModelFiles) {
    if (-not (Test-Path -LiteralPath (Join-Path $modelSource $name) -PathType Leaf)) {
        throw "Required model file is missing: $name"
    }
}

& $python -m PyInstaller --noconfirm --onedir --console --name studysub-native-host `
    --paths (Join-Path $projectRoot 'src') --collect-all sherpa_onnx `
    (Join-Path $PSScriptRoot 'native_host_entry.py')
if ($LASTEXITCODE -ne 0) {
    throw "PyInstaller failed with exit code $LASTEXITCODE"
}

$modelOutput = Join-Path $outputDirectory "models\$modelName"
New-Item -ItemType Directory -Path $modelOutput -Force | Out-Null
foreach ($name in $requiredModelFiles) {
    Copy-Item -LiteralPath (Join-Path $modelSource $name) -Destination $modelOutput
}
Write-Host "Built host at $(Join-Path $outputDirectory 'studysub-native-host.exe')"
Write-Host "The model was copied beside the host. No recordings or bundled sample WAVs were copied."
