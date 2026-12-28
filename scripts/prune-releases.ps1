<#
    Keeps the 3 most recent GitHub releases of an app and deletes the older ones (docs/MODULES.md, "Releases kept").
    The host and every module repository use this one script: scripts/publish-host.ps1 calls it, the module release
    workflows run it through .github/actions/prune-releases.

      powershell -File scripts/prune-releases.ps1 -Repo luingry/Tamarillo          lists what would go
      powershell -File scripts/prune-releases.ps1 -Repo luingry/Tamarillo -Apply   deletes it (cannot be undone)

    Three releases always have a place among the ones kept: the newest, the one GitHub marks as latest (apps and
    READMEs read releases/latest) and the one the published catalog downloads from. The most recent others fill
    what is left. Drafts are not public: they are neither counted nor deleted. Git tags are never deleted.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][ValidatePattern('^[\w.-]+/[\w.-]+$')][string]$Repo,
    [ValidateRange(1, 100)][int]$Keep = 3,
    [string]$CatalogRepo = 'luingry/SwissTechKnife',
    [ValidateRange(0, 60)][int]$RetrySeconds = 2,
    [switch]$Apply
)
# Native stderr must not become a terminating error in Windows PowerShell 5.1; exit codes are checked instead.
$ErrorActionPreference = 'Continue'

function Invoke-Gh([string[]]$Arguments, [string]$Action, [switch]$MayBeGone) {
    for ($attempt = 1; ; $attempt++) {
        $output = @(& gh @Arguments)
        if ($LASTEXITCODE -eq 0) { return $output }
        # A deletion GitHub answered with an error may still have happened: the retry then finds nothing.
        if ($MayBeGone -and ($output -join '') -match '"status":\s*"404"') { return }
        if ($attempt -ge 4) { throw "$Action failed with exit code $LASTEXITCODE." }
        Start-Sleep -Seconds ($RetrySeconds * $attempt)
    }
}

# Everything is read before anything is deleted: a failed read stops the script with every release in place.
$rows = Invoke-Gh @('api', '--paginate', "repos/$Repo/releases?per_page=100", '--jq', '.[] | select(.draft | not) | [.id, .published_at, .tag_name] | @tsv') 'Listing releases'
$releases = @($rows | Where-Object { $_ } | ForEach-Object {
    $id, $published, $tag = $_ -split "`t"
    [pscustomobject]@{ Id = [long]$id; Published = $published; Tag = $tag }
} | Sort-Object Published, Id -Descending)
if ($releases.Count -le $Keep) {
    Write-Host "$Repo has $($releases.Count) release(s); nothing to delete."
    return
}
$latest = Invoke-Gh @('api', "repos/$Repo/releases/latest", '--jq', '.tag_name') 'Reading the latest release'
$catalog = (Invoke-Gh @('api', '-H', 'Accept: application/vnd.github.raw', "repos/$CatalogRepo/contents/catalog/catalog.json") 'Reading the catalog') -join "`n"
if ($catalog -notmatch '"modules"') { throw 'The catalog could not be read; nothing was deleted.' }
$download = 'https://github\.com/' + [regex]::Escape($Repo) + '/releases/download/([^/"]+)/'
$published = @([regex]::Matches($catalog, $download, 'IgnoreCase') | ForEach-Object { [uri]::UnescapeDataString($_.Groups[1].Value) })

$protected = @($releases[0].Tag) + @($latest) + $published
$kept = @($releases | Where-Object { $protected -ccontains $_.Tag })
$others = @($releases | Where-Object { $protected -cnotcontains $_.Tag })
$free = [Math]::Max(0, $Keep - $kept.Count)
$kept += @($others | Select-Object -First $free)
$old = @($others | Select-Object -Skip $free)

Write-Host "$Repo keeps $(@($kept | Sort-Object Published -Descending | ForEach-Object { $_.Tag }) -join ', ')"
$failed = @()
foreach ($release in $old) {
    if (-not $Apply) { Write-Host "  would delete $($release.Tag)"; continue }
    # By id: the endpoint leaves the git tag alone.
    try {
        Invoke-Gh @('api', '--method', 'DELETE', "repos/$Repo/releases/$($release.Id)") "Deleting $($release.Tag)" -MayBeGone | Out-Null
        Write-Host "  deleted $($release.Tag)"
    } catch {
        Write-Warning $_.Exception.Message
        $failed += $release.Tag
    }
}
if ($failed.Count) { throw "Not deleted: $($failed -join ', '). The next release tries again." }
