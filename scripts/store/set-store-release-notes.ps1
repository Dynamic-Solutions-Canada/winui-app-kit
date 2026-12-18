<#
.SYNOPSIS
Verifies a newly uploaded Store draft, sets the release notes of every listing locale, and optionally
submits it.
.DESCRIPTION
Requires the expected versioned upload so an unrelated pending draft cannot be submitted. Each locale's
"What's new" comes from resolve-store-release-notes.ps1: its catalog's notes file, else the English notes
(always the English notes for an English-only listing). Preserves all other listing and pricing
settings. Credentials come from CI.

Every draft is set to publish as soon as it is certified (targetPublishMode Immediate). Partner Center
copies the publishing mode from the previous submission, so a single release once held by hand would
otherwise leave every later one waiting for someone to press Publish. It commits only when the Store
kept that mode and the price is the draft's own. Run again after a commit, it only reports where the
submission stands: it never edits or commits a second time.

After a commit it waits up to 20 minutes for Microsoft to take the submission into certification. One
that Microsoft has accepted but is still pre-processing then is a success, reported as still waiting:
that step is Microsoft's queue and can take longer. A failed, canceled or never accepted one is an error.
#>
param(
    [Parameter(Mandatory)][ValidatePattern('^[A-Z0-9]+$')][string]$AppId,
    [Parameter(Mandatory)][string]$UploadFileName,
    [Parameter(Mandatory)][string]$NotesPath,
    [string]$WindowsBuildJson = 'windows-build.json',
    [ValidatePattern('^[0-9]+$')][string]$ExpectedSubmissionId,
    [switch]$Commit
)

$ErrorActionPreference = 'Stop'
# Resolve and check every locale's notes before touching the Store, so a bad file changes nothing.
$notes = & (Join-Path $PSScriptRoot 'resolve-store-release-notes.ps1') -NotesPath $NotesPath -WindowsBuildJson $WindowsBuildJson
function Get-LocaleNotes([string]$Locale) {
    $key = $Locale.ToLowerInvariant()
    if ($notes.Locales.ContainsKey($key)) { return $notes.Locales[$key] }
    return $notes.Default
}

$api = "https://manage.devcenter.microsoft.com/v1.0/my/applications/$AppId"
$token = Invoke-RestMethod -Method Post -Uri "https://login.microsoftonline.com/$env:AZURE_AD_TENANT_ID/oauth2/token" -Body @{
    grant_type = 'client_credentials'
    client_id = $env:AZURE_AD_APPLICATION_CLIENT_ID
    client_secret = $env:AZURE_AD_APPLICATION_SECRET
    resource = 'https://manage.devcenter.microsoft.com'
}
$headers = @{ Authorization = "Bearer $($token.access_token)" }
$app = Invoke-RestMethod -Uri $api -Headers $headers
$submissionId = [string]$app.pendingApplicationSubmission.id
if ($submissionId -notmatch '^[0-9]+$') { throw 'No pending Store submission was found.' }
if ($ExpectedSubmissionId -and $submissionId -ne $ExpectedSubmissionId) {
    throw 'The selected draft is not the current pending submission.'
}

$uri = "$api/submissions/$submissionId"

# How long to wait for a committed submission. Measured by the clock, because a status request can take
# longer than the pause between two; the workflow's submit job allows more time than this.
$ingestionWaitMinutes = 20
# True when the wait ended with the submission accepted but still pre-processing.
$script:stillPreProcessing = $false

# Wait for ingestion to accept a committed submission, not for the full certification process. Returns
# when it reaches certification, or when the time is up and it is pre-processing (Microsoft has the
# package and is checking it). Throws when it failed, was canceled, or was not accepted in time.
function Wait-ForIngestion {
    $accepted = @('Certification', 'PendingPublication', 'Publishing', 'Published', 'Release')
    $deadline = (Get-Date).AddMinutes($ingestionWaitMinutes)
    while ($true) {
        $status = (Invoke-RestMethod -Uri "$uri/status" -Headers $headers).status
        Write-Output "Submission $submissionId status: $status"
        if ($status -match 'Failed$' -or $status -eq 'Canceled') {
            throw "Store submission failed: $status. Review Partner Center."
        }
        if ($status -in $accepted) {
            return
        }
        if ((Get-Date) -ge $deadline) {
            break
        }
        Start-Sleep -Seconds 10
    }

    if ($status -ne 'PreProcessing') {
        throw "The Store has not accepted submission $submissionId after $ingestionWaitMinutes minutes (status: $status). Inspect it before retrying."
    }
    $script:stillPreProcessing = $true
}

# Report the committed submission, and stop if it would wait for someone to press Publish: the mode
# cannot be changed once the submission is committed, so a person has to know. One that is still
# pre-processing is also reported in the run's summary, so a green run never reads as certified.
function Confirm-CommittedSubmission {
    $submitted = Invoke-RestMethod -Uri $uri -Headers $headers
    $submitted.applicationPackages | Select-Object fileName, version, architecture, fileStatus | Format-Table -AutoSize
    if ($submitted.targetPublishMode -ne 'Immediate') {
        throw "Submission $submissionId is committed with publishing mode $($submitted.targetPublishMode). Publish it in Partner Center once it is certified."
    }
    Write-Output "Publishes when certified; price tier: $($submitted.pricing.priceId)"
    if ($script:stillPreProcessing) {
        $pending = "Submission $submissionId was submitted, but Microsoft is still pre-processing it, so it is not in certification yet. Nothing needs to be submitted again. To check it later, run this workflow with inspect_draft = $submissionId."
        Write-Output $pending
        if ($env:GITHUB_STEP_SUMMARY) { $pending >> $env:GITHUB_STEP_SUMMARY }
    }
}

$draft = Invoke-RestMethod -Uri $uri -Headers $headers

# A re-run after a commit only reads the submission: it changes nothing and commits nothing.
if ($Commit -and $ExpectedSubmissionId -and $draft.status -ne 'PendingCommit') {
    Write-Output "Submission $submissionId was already committed ($($draft.status)); reading its status only."
    Wait-ForIngestion
    Confirm-CommittedSubmission
    return
}

if ($draft.status -ne 'PendingCommit') { throw "Draft is not editable: $($draft.status)" }
if (@($draft.applicationPackages | Where-Object {
    $_.fileName -eq $UploadFileName -and $_.fileStatus -eq 'PendingUpload'
}).Count -ne 1) {
    throw 'The draft does not contain the expected release upload.'
}

# The draft's own price: saving the notes must never come with a different tier.
$draftPriceId = $draft.pricing.priceId
# Set it outright rather than keep the draft's: that one is inherited from the previous submission.
$draft | Add-Member -NotePropertyName targetPublishMode -NotePropertyValue 'Immediate' -Force

# Set every listing's notes; everything else in the listing and its platform overrides is kept.
$listings = @($draft.listings.PSObject.Properties)
if (@($listings | Where-Object Name -Match '^en(-|$)').Count -eq 0) { throw 'No English Store listing was found.' }
foreach ($listing in $listings) {
    $listing.Value.baseListing | Add-Member -NotePropertyName releaseNotes -NotePropertyValue (Get-LocaleNotes $listing.Name) -Force
}
Invoke-RestMethod -Method Put -Uri $uri -Headers $headers -ContentType 'application/json' -Body ($draft | ConvertTo-Json -Depth 100) | Out-Null

$verified = Invoke-RestMethod -Uri $uri -Headers $headers
foreach ($listing in $listings) {
    if ($verified.listings.($listing.Name).baseListing.releaseNotes -cne (Get-LocaleNotes $listing.Name)) {
        throw "Release notes were not retained for $($listing.Name)."
    }
}
$fromEnglish = @($listings | Where-Object { (Get-LocaleNotes $_.Name) -ceq $notes.Default } | ForEach-Object Name)
$translated = @($listings | Where-Object { (Get-LocaleNotes $_.Name) -cne $notes.Default } | ForEach-Object Name)
Write-Output "Submission ${submissionId}: verified What's new: $($notes.Default)"
Write-Output "English notes: $($fromEnglish -join ', '); translated notes: $(if ($translated) { $translated -join ', ' } else { 'none' })$(if ($notes.EnglishOnly) { ' (English-only listing)' })"
Write-Output "Price tier: $($verified.pricing.priceId); publishing mode: $($verified.targetPublishMode)"
if ($verified.targetPublishMode -ne 'Immediate') { throw "The Store kept publishing mode $($verified.targetPublishMode) instead of Immediate. Not committing." }
if ($verified.pricing.priceId -ne $draftPriceId) { throw "The price changed from $draftPriceId to $($verified.pricing.priceId). Not committing." }

if ($Commit) {
    Invoke-RestMethod -Method Post -Uri "$uri/commit" -Headers $headers -ContentType 'application/json' | Out-Null
    Wait-ForIngestion
    Confirm-CommittedSubmission
}
