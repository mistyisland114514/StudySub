param([switch]$PrepareModel)
$ErrorActionPreference = 'Stop'
$workspace = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../..'))
$dotnet = Join-Path $workspace 'build/dotnet-sdk/runtime/dotnet.exe'
$probeOutput = Join-Path $workspace 'build/speech-api-probe/publish'
if (!(Test-Path -LiteralPath $dotnet)) { throw 'Project-local .NET 8 SDK is required.' }
$env:DOTNET_CLI_HOME = Join-Path $workspace 'build/dotnet-home'
$env:APPDATA = Join-Path $workspace 'build/dotnet-appdata'
$env:NUGET_PACKAGES = Join-Path $workspace 'build/nuget-packages'
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
& $dotnet publish (Join-Path $PSScriptRoot 'WindowsSpeechProbe.csproj') -c Release -o $probeOutput --configfile (Join-Path $workspace 'desktop/NuGet.Config') -p:UseSharedCompilation=false -nr:false --verbosity minimal
if ($LASTEXITCODE) { throw 'Probe build failed.' }
$probeArguments = @((Join-Path $probeOutput 'WindowsSpeechProbe.dll'))
if ($PrepareModel) { $probeArguments += '--prepare' }
& $dotnet @probeArguments
