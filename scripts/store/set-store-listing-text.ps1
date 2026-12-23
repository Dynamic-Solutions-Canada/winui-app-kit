<#
.SYNOPSIS
Writes each locale's listing text from the app's listings.json into the pending Store draft, and
verifies what the Store kept.
.DESCRIPTION
Run by store-publish when its listing_text input is on, after the package and any screenshots and before
the release notes. It belongs in the same run that staged the package: the Store CLI deletes a pending
draft and clones the published submission, so text written into a draft before that is lost.

Only the fields resolve-store-listing-text.ps1 plans are written. A field the source leaves out, a listing
the source does not have, titles, images, release notes, platform overrides, packages and pricing stay as
they are. The draft must expect exactly this package, so an unrelated draft is never changed. A locale the
draft has no listing for stops the run before any change. It never commits.
#>
param(
    [Parameter(Mandatory)][ValidatePattern('^[A-Z0-9]+$')][string]$AppId,
    [Parameter(Mandatory)][string]$UploadFileName,
    [string]$AssetsPath = 'store-assets'
)

$ErrorActionPreference = 'Stop'
$plan = & (Join-Path $PSScriptRoot 'resolve-store-listing-text.ps1') -AssetsPath $AssetsPath
$compare = Join-Path $PSScriptRoot 'compare-store-listing-text.ps1'

$session = & (Join-Path $PSScriptRoot 'get-store-session.ps1') -AppId $AppId
$submissionId = $session.PendingId
if ($submissionId -notmatch '^[0-9]+$') { throw 'No pending Store submission was found.' }
$uri = "$($session.Api)/submissions/$submissionId"

$draft = Invoke-RestMethod -Uri $uri -Headers $session.Headers
if ($draft.status -ne 'PendingCommit') { throw "Draft is not editable: $($draft.status)" }
if (@($draft.applicationPackages | Where-Object { $_.fileName -eq $UploadFileName -and $_.fileStatus -eq 'PendingUpload' }).Count -ne 1) {
    throw 'The draft does not contain the expected release upload.'
}

$before = & $compare -Submission $draft -Plan $plan
if ($before.Missing) {
    throw "The Store has no listing for $($before.Missing -join ', '). Add it in Partner Center, or remove it from listings.json."
}

$unmanaged = if ($before.Unmanaged) { "; left alone, not in listings.json: $($before.Unmanaged -join ', ')" } else { '' }
if (-not $before.Differences) {
    Write-Output "Submission ${submissionId}: listing text already matches listings.json$unmanaged; NOT committed."
    return
}

foreach ($listing in @($draft.listings.PSObject.Properties)) {
    $fields = $plan[$listing.Name.ToLowerInvariant()]
    if (-not $fields) { continue }
    foreach ($field in $fields.Keys) {
        $listing.Value.baseListing | Add-Member -NotePropertyName $field -NotePropertyValue $fields[$field] -Force
    }
}
$null = Invoke-RestMethod -Method Put -Uri $uri -Headers $session.Headers -ContentType 'application/json' -Body ($draft | ConvertTo-Json -Depth 100)

# Read back: a field the Store dropped or changed fails the run instead of going unnoticed.
$verified = Invoke-RestMethod -Uri $uri -Headers $session.Headers
$after = & $compare -Submission $verified -Plan $plan
if ($after.Differences -or $after.Missing) {
    $lost = @($after.Differences | ForEach-Object { "$($_.Locale) $($_.Field)" }) + @($after.Missing)
    throw "The Store did not keep the listing text for: $($lost -join ', '). The draft is not committed."
}

$changed = @($before.Differences | ForEach-Object { "$($_.Locale) $($_.Field)" })
Write-Output "Submission ${submissionId}: listing text updated and verified ($($changed -join ', '))$unmanaged; NOT committed."
