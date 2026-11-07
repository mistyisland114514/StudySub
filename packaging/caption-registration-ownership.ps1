param(
    [string]$InstallDirectory,
    [switch]$CheckOnly,
    [string]$CheckRegisteredManifestPath
)
$ErrorActionPreference = 'Stop'
$hostName = 'com.studysub.captions'
$subKey = 'Software\Microsoft\Edge\NativeMessagingHosts\' + $hostName

function Get-FullCanonicalPath([string]$Value) {
    if ([string]::IsNullOrWhiteSpace($Value)) { return $null }
    $driveQualified = $Value -match '^[A-Za-z]:[\\/]'
    $uncQualified = $Value -match '^\\\\[^\\]+\\[^\\]+(?:\\|$)'
    if (-not ($driveQualified -or $uncQualified)) { return $null }
    $root = [IO.Path]::GetPathRoot($Value)
    if ([string]::IsNullOrWhiteSpace($root) -or $Value -eq $root) { return $null }
    try { return [IO.Path]::GetFullPath($Value).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar) }
    catch { return $null }
}

function Test-CaptionRegistrationOwned([string]$AppDirectory, [string]$RegisteredManifest) {
    $app = Get-FullCanonicalPath $AppDirectory
    $registered = Get-FullCanonicalPath $RegisteredManifest
    if ($null -eq $app -or $null -eq $registered) { return $false }
    $expectedManifest = Get-FullCanonicalPath (Join-Path $app ($hostName + '.json'))
    $expectedHost = Get-FullCanonicalPath (Join-Path $app 'StudySub.ExtensionHost.exe')
    if (-not [string]::Equals($registered, $expectedManifest, [StringComparison]::OrdinalIgnoreCase) -or -not (Test-Path -LiteralPath $expectedManifest -PathType Leaf) -or
        -not (Test-Path -LiteralPath $expectedHost -PathType Leaf)) { return $false }
    $prefix = $app + [IO.Path]::DirectorySeparatorChar
    if (-not $expectedHost.StartsWith($prefix, [StringComparison]::OrdinalIgnoreCase)) { return $false }
    try {
        $manifest = Get-Content -LiteralPath $expectedManifest -Raw | ConvertFrom-Json
        if ($manifest.name -cne $hostName) { return $false }
        $manifestHost = Get-FullCanonicalPath ([string]$manifest.path)
        return [string]::Equals($manifestHost, $expectedHost, [StringComparison]::OrdinalIgnoreCase)
    }
    catch { return $false }
}

function Get-CurrentUserWmiManifest([string]$Sid) {
    $key = $Sid + '\' + $subKey
    $result = Invoke-CimMethod -Namespace 'root/default' -ClassName StdRegProv -MethodName GetStringValue `
        -Arguments @{ hDefKey = [uint32]2147483651; sSubKeyName = $key; sValueName = '' } -ErrorAction Stop
    if ($result.ReturnValue -eq 0) { return [string]$result.sValue }
    if ($result.ReturnValue -eq 2) { return $null }
    throw "StdRegProv GetStringValue returned $($result.ReturnValue)"
}

function Get-CurrentUserHkcuManifest() {
    $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey($subKey, $false)
    if ($null -eq $key) { return $null }
    try { return [string]$key.GetValue('') }
    finally { $key.Dispose() }
}

function Get-ViewManifest([string]$Kind, [string]$Sid) {
    if ($Kind -eq 'HKCU') { return Get-CurrentUserHkcuManifest }
    return Get-CurrentUserWmiManifest $Sid
}

if ($CheckOnly) {
    if ([string]::IsNullOrWhiteSpace($InstallDirectory) -or [string]::IsNullOrWhiteSpace($CheckRegisteredManifestPath)) {
        throw 'CheckOnly requires InstallDirectory and CheckRegisteredManifestPath.'
    }
    [pscustomobject]@{
        Owned = (Test-CaptionRegistrationOwned $InstallDirectory $CheckRegisteredManifestPath)
        RegistryWrites = $false
        ManifestPath = $CheckRegisteredManifestPath
    } | ConvertTo-Json -Compress
    exit 0
}

if ([string]::IsNullOrWhiteSpace($InstallDirectory)) { throw 'InstallDirectory is required.' }
$install = Get-FullCanonicalPath $InstallDirectory
$sid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value
$removed = @()
$failures = @()
foreach ($browser in @('Microsoft\Edge', 'Google\Chrome')) {
$subKey = 'Software\' + $browser + '\NativeMessagingHosts\' + $hostName
$views = @(
    @{ Kind = 'HKCU'; Path = 'HKCU:\' + $subKey; Value = $null; ReadError = $null },
    @{ Kind = 'HKU-SID'; Path = $sid + '\' + $subKey; Value = $null; ReadError = $null }
)
try { $views[0].Value = Get-CurrentUserHkcuManifest }
catch { $views[0].ReadError = $_.Exception.Message }
try { $views[1].Value = Get-CurrentUserWmiManifest $sid }
catch { $views[1].ReadError = $_.Exception.Message }

foreach ($view in $views) {
    if ($view.ReadError) {
        $failures += ("{0} {1} read failed: {2}" -f $browser, $view.Kind, $view.ReadError)
        continue
    }
    try { $currentValue = Get-ViewManifest $view.Kind $sid }
    catch { $failures += ("{0} {1} re-read failed: {2}" -f $browser, $view.Kind, $_.Exception.Message); continue }
    if (-not (Test-CaptionRegistrationOwned $install $currentValue)) {
        Write-Output ("Skipped {0} {1}: registration is absent, malformed, or owned by another installation." -f $browser, $view.Kind)
        continue
    }
    try {
        if ($view.Kind -eq 'HKCU') {
            Remove-Item -LiteralPath $view.Path -ErrorAction Stop
        }
        else {
            $result = Invoke-CimMethod -Namespace 'root/default' -ClassName StdRegProv -MethodName DeleteKey `
                -Arguments @{ hDefKey = [uint32]2147483651; sSubKeyName = $view.Path } -ErrorAction Stop
            if ($result.ReturnValue -notin @(0, 2)) { throw "StdRegProv DeleteKey returned $($result.ReturnValue)" }
        }
        $afterValue = Get-ViewManifest $view.Kind $sid
        if (Test-CaptionRegistrationOwned $install $afterValue) { throw 'owned registration still exists after deletion' }
        $removed += "$browser $($view.Kind)"
    }
    catch { $failures += ("{0} {1} removal failed: {2}" -f $browser, $view.Kind, $_.Exception.Message) }
}
}
if ($failures.Count -gt 0) {
    $failures | ForEach-Object { Write-Error $_ }
    exit 1
}
Write-Output ('Removed owned registration views: ' + ($removed -join ', '))
