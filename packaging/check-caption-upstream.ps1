param([string]$ReleaseMetadataPath)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$lockPath = Join-Path $root 'desktop\StudySub.Captions\upstream\upstream-lock.json'
$baseline = Get-Content -LiteralPath $lockPath -Raw | ConvertFrom-Json
if ($ReleaseMetadataPath) { $release = Get-Content -LiteralPath $ReleaseMetadataPath -Raw | ConvertFrom-Json }
else { $release = Invoke-RestMethod -Uri 'https://api.github.com/repos/SakiRinn/LiveCaptions-Translator/releases/latest' -Headers @{'User-Agent'='StudySub-upstream-review'} }
if ($release.tag_name -notmatch '^[A-Za-z0-9._-]+$') { throw 'Unexpected upstream tag; manual review required.' }
Write-Output ('Pinned upstream: ' + $baseline.tag)
Write-Output ('Latest release: ' + $release.tag_name)
if ($baseline.tag -eq $release.tag_name) { Write-Output 'No newer upstream release. Local code was not modified.'; exit 0 }
Write-Output 'New release found. Review the following upstream paths before adapting local code:'
$baseline.files | ForEach-Object { Write-Output $_.path }
Write-Output ('Review: https://github.com/SakiRinn/LiveCaptions-Translator/compare/' + $baseline.tag + '...' + $release.tag_name)
Write-Output 'No code, binaries, local history, or version locks were changed. Follow docs/UPSTREAM_CAPTIONS_WORKFLOW.md.'
