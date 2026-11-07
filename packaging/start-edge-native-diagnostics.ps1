param(
    [string]$EdgeExePath = 'C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe',
    [ValidatePattern('^[a-p]{32}$')][string]$ExtensionId
)

$ErrorActionPreference = 'Stop'
if (Get-Process msedge -ErrorAction SilentlyContinue) {
    throw 'Please save your work and fully exit Edge first. No browser processes were stopped.'
}
if (-not (Test-Path -LiteralPath $EdgeExePath -PathType Leaf)) {
    throw "Edge executable not found: $EdgeExePath"
}

$projectDirectory = Split-Path -Parent $PSScriptRoot
$logDirectory = Join-Path $projectDirectory 'build\edge-diagnostics'
New-Item -ItemType Directory -Path $logDirectory -Force | Out-Null
$logPath = Join-Path $logDirectory ("native-{0}.log" -f (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
$diagnosticUrl = 'edge://extensions/'
if ($ExtensionId) { $diagnosticUrl = 'chrome-extension://' + $ExtensionId + '/panel.html' }

# Logging is enabled only for this launch. The browser may also log unrelated
# errors; inspect only lines about StudySub/native messaging, never page data.
$edgeArguments = @(
    '--enable-logging',
    '--log-level=0',
    '--vmodule=launch_context*=1,native_process_launcher*=1,native_messaging*=1',
    ('--log-file="{0}"' -f $logPath),
    '--new-window',
    $diagnosticUrl
)
Start-Process -FilePath $EdgeExePath -ArgumentList $edgeArguments
Write-Output "Edge diagnostic log: $logPath"
Write-Output 'Retry StudySub once. Fully exit Edge afterward to end diagnostic logging.'
