<#
.SYNOPSIS
Shows how the app's listings.json differs from the text in the Store. Read-only: it changes nothing.
.DESCRIPTION
Compares with the last published submission, or with -SubmissionId. After the token request it makes only
GET requests. The report is Markdown: for each field that differs, the lines the Store has (-) and the
lines the source has instead (+).

By default differences are a result, not a failure. -RequireEveryLocale fails when the Store has no
listing for a locale in the source (used before a release uploads anything), and -RequireMatch also fails
on any difference (used before a draft is submitted).
#>
param(
    [Parameter(Mandatory)][ValidatePattern('^[A-Z0-9]+$')][string]$AppId,
    [string]$AssetsPath = 'store-assets',
    [ValidatePattern('^[0-9]*$')][string]$SubmissionId = '',
    [switch]$RequireEveryLocale,
    [switch]$RequireMatch
)

$ErrorActionPreference = 'Stop'
$plan = & (Join-Path $PSScriptRoot 'resolve-store-listing-text.ps1') -AssetsPath $AssetsPath

$session = & (Join-Path $PSScriptRoot 'get-store-session.ps1') -AppId $AppId
$against = "submission $SubmissionId"
if (-not $SubmissionId) {
    $SubmissionId = $session.PublishedId
    if (-not $SubmissionId) { throw 'The app has no published Store submission to compare with.' }
    $against = "the published listing (submission $SubmissionId)"
}

# Only GET requests from here on. Never print the submission itself: it can hold a signed upload address.
$submission = Invoke-RestMethod -Uri "$($session.Api)/submissions/$SubmissionId" -Headers $session.Headers
$result = & (Join-Path $PSScriptRoot 'compare-store-listing-text.ps1') -Submission $submission -Plan $plan

# The changed lines of one field, as diff lines; unchanged lines are left out.
function Get-ChangedLines($Difference) {
    $stored = @($Difference.Stored | ForEach-Object { $_ -split "`n" })
    $planned = @($Difference.Planned | ForEach-Object { $_ -split "`n" })
    $removed = @($stored | Where-Object { $_ -cnotin $planned } | ForEach-Object { "- $_" })
    $added = @($planned | Where-Object { $_ -cnotin $stored } | ForEach-Object { "+ $_" })
    if ($removed.Count + $added.Count -eq 0) { return '  (same lines, in a different order or number)' }
    return $removed + $added
}

$count = $result.Differences.Count
$report = @('## Store listing text', '')
$report += if ($count) { "$count field(s) differ from ${against}. Lines marked - are in the Store, + in listings.json." } else { "Every field in listings.json matches $against." }
if ($result.Missing) { $report += @('', "No listing in the Store for: $($result.Missing -join ', ').") }
if ($result.Unmanaged) { $report += @('', "In the Store but not in listings.json, so never changed: $($result.Unmanaged -join ', ').") }
foreach ($difference in $result.Differences) {
    # A tilde fence, because listing text could contain backticks.
    $report += @('', "### $($difference.Locale): $($difference.Field)", '', '~~~~diff') + @(Get-ChangedLines $difference) + @('~~~~')
}
Write-Output ($report -join "`n")

if (($RequireEveryLocale -or $RequireMatch) -and $result.Missing) {
    throw "The Store has no listing for $($result.Missing -join ', '). Add it in Partner Center, or remove it from listings.json."
}
if ($RequireMatch -and $count) {
    throw "The listing text in submission $SubmissionId does not match listings.json ($(@($result.Differences | ForEach-Object { "$($_.Locale) $($_.Field)" }) -join ', '))."
}
