param([string]$DotnetPath)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
if (-not $DotnetPath) { $DotnetPath = Join-Path $root 'build\dotnet-sdk\runtime\dotnet.exe' }
$env:DOTNET_CLI_HOME = Join-Path $root 'build\dotnet-home'
$env:APPDATA = Join-Path $root 'build\dotnet-appdata'
$env:NUGET_PACKAGES = Join-Path $root 'build\nuget-packages'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_GENERATE_ASPNET_CERTIFICATE = 'false'
$env:DOTNET_ADD_GLOBAL_TOOLS_TO_PATH = '0'
$env:STUDYSUB_TEST_OUTPUT = Join-Path $root ('build\captions-validation-' + [Guid]::NewGuid().ToString('N'))
$project = Join-Path $root 'desktop\StudySub.Captions.Core.Tests\StudySub.Captions.Core.Tests.csproj'
& $DotnetPath restore $project --configfile (Join-Path $root 'desktop\NuGet.Config') --verbosity quiet
if ($LASTEXITCODE) { throw 'Core restore failed' }
& $DotnetPath run --project $project --no-restore --verbosity quiet -p:UseSharedCompilation=false
if ($LASTEXITCODE) { throw 'Core checks failed' }
