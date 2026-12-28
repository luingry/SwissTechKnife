<#
    Checks which releases scripts/prune-releases.ps1 deletes, against a fake gh: nothing here reaches GitHub.
    powershell -File scripts/test-prune-releases.ps1
#>
$ErrorActionPreference = 'Stop'
$script = Join-Path $PSScriptRoot 'prune-releases.ps1'
$failures = 0

# Newest first, one minute apart. The id is the position, so a deletion can be traced back to its tag.
function Test-Prune([string]$Name, [string[]]$Tags, [string]$Latest, [string]$CatalogTag, [string[]]$Expected, [string]$Fail = '', [switch]$DryRun, [switch]$Throws, [switch]$Gone) {
    $global:fake = @{ Tags = $Tags; Latest = $Latest; CatalogTag = $CatalogTag; Fail = $Fail; Gone = $Gone; Deleted = @() }
    $threw = $false
    try { & $script -Repo 'owner/App' -RetrySeconds 0 -Apply:(-not $DryRun) 3>$null 6>$null } catch { $threw = $true }
    $ok = (($global:fake.Deleted -join ',') -ceq ($Expected -join ',')) -and ($threw -eq [bool]$Throws)
    if ($ok) { Write-Host "  ok    $Name" } else {
        $script:failures++
        Write-Host "  FAIL  $Name (deleted: $($global:fake.Deleted -join ', '); threw: $threw)" -ForegroundColor Red
    }
}

function global:gh {
    $line = $args -join ' '
    $global:LASTEXITCODE = 0
    if ($global:fake.Fail -and $line -match $global:fake.Fail) { $global:LASTEXITCODE = 1; return }
    if ($line -match 'DELETE' -and $global:fake.Gone) { $global:LASTEXITCODE = 1; return '{"message":"Not Found","status":"404"}' }
    if ($line -match '--method DELETE repos/owner/App/releases/(\d+)$') { $global:fake.Deleted += $global:fake.Tags[[int]$Matches[1]]; return }
    if ($line -match 'releases/latest') { return $global:fake.Latest }
    if ($line -match 'contents/catalog/catalog\.json') {
        return '{ "modules": [ {', ('"package": "https://github.com/Owner/app/releases/download/' + $global:fake.CatalogTag + '/app-1.0.0.zip"'), '} ] }'
    }
    if ($line -match '--paginate repos/owner/App/releases') {
        for ($i = 0; $i -lt $global:fake.Tags.Count; $i++) {
            "$i`t$(([datetime]'2026-01-01').AddMinutes(-$i).ToString('yyyy-MM-ddTHH:mm:ssZ'))`t$($global:fake.Tags[$i])"
        }
        return
    }
    throw "Unexpected gh call: $line"
}

try {
    Test-Prune 'three releases: nothing to delete' v3, v2, v1 v3 v3 @()
    Test-Prune 'one release: nothing to delete' v1 v1 v1 @()
    Test-Prune 'the oldest ones go' v5, v4, v3, v2, v1 v5 v5 v2, v1
    Test-Prune 'the release the catalog names stays' v5, v4, v3, v2, v1 v5 v1 v3, v2
    Test-Prune 'the latest release stays when it is not the newest' module-v3, module-v2, module-v1, v9, v8 v9 module-v3 module-v1, v8
    Test-Prune 'newest, latest and catalog are three different releases' v6, v5, v4, v3, v2 v4 v2 v5, v3
    Test-Prune 'without -Apply nothing is deleted' v5, v4, v3, v2, v1 v5 v5 @() -DryRun
    Test-Prune 'an unreadable list deletes nothing' v5, v4, v3, v2, v1 v5 v5 @() -Fail 'paginate' -Throws
    Test-Prune 'an unreadable catalog deletes nothing' v5, v4, v3, v2, v1 v5 v5 @() -Fail 'catalog' -Throws
    Test-Prune 'an unknown latest release deletes nothing' v5, v4, v3, v2, v1 v5 v5 @() -Fail 'releases/latest' -Throws
    Test-Prune 'one failed deletion does not stop the others' v5, v4, v3, v2, v1 v5 v5 @('v1') -Fail 'DELETE .*/3$' -Throws
    Test-Prune 'a release that is already gone is not a failure' v5, v4, v3, v2, v1 v5 v5 @() -Gone
} finally {
    Remove-Item Function:\gh
    Remove-Variable fake -Scope Global -ErrorAction SilentlyContinue
}
if ($failures) { throw "$failures check(s) failed." }
Write-Host 'Release pruning checks passed.' -ForegroundColor Green
