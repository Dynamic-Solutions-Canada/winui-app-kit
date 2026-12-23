$ErrorActionPreference = 'Stop'
$store = Join-Path $PSScriptRoot '../../scripts/store'
$setPath = Join-Path $store 'set-store-listing-text.ps1'
$checkPath = Join-Path $store 'check-store-listing-text.ps1'
$assets = Join-Path $PSScriptRoot 'fixtures/store-assets'
$upload = 'FixtureApp-0.1.47.msixupload'
$temporary = Join-Path ([IO.Path]::GetTempPath()) ('store-text-test-' + [guid]::NewGuid().ToString('N'))

# Every script this path runs parses and is ASCII, as the other Store scripts are.
foreach ($name in @('get-store-session', 'resolve-store-listing-text', 'compare-store-listing-text', 'set-store-listing-text', 'check-store-listing-text')) {
    $path = Resolve-Path (Join-Path $store "$name.ps1")
    $tokens = $null
    $parseErrors = $null
    $null = [Management.Automation.Language.Parser]::ParseFile($path, [ref]$tokens, [ref]$parseErrors)
    if ($parseErrors) { throw ($parseErrors | Out-String) }
    if ([IO.File]::ReadAllBytes($path) | Where-Object { $_ -gt 127 }) { throw "$path is not ASCII" }
}

# Submission 123 is the pending draft and 100 the published one. en-gb is outside listings.json.
function Reset-Fixture {
    $global:fixture = @'
{"status":"PendingCommit","fileUploadUrl":"https://fixture.blob.core.windows.net/upload?sig=secret","pricing":{"priceId":"Tier1012"},
 "applicationPackages":[{"fileName":"FixtureApp-0.1.47.msixupload","fileStatus":"PendingUpload"}],
 "listings":{
  "en-us":{"baseListing":{"title":"Store title","shortDescription":"Does one thing well.","description":"Old text.\n\nALL DAY\nFrom the tray.","features":["One thing"],"keywords":["old"],"releaseNotes":"Notes","images":[{"fileName":"logo.png"}]},"platformOverrides":{"Windows81":{"description":"override"}}},
  "en-ca":{"baseListing":{"title":"Store title"}},
  "fr-fr":{"baseListing":{"title":"Titre"}},
  "en-gb":{"baseListing":{"title":"British","description":"By hand."}}}}
'@ | ConvertFrom-Json
    $global:calls = [Collections.Generic.List[string]]::new()
    $global:afterPut = $null
}
function global:Invoke-RestMethod {
    param($Method = 'Get', $Uri, $Headers, $Body, $ContentType)
    if ($Uri -like '*oauth2/token') { return @{ access_token = 'test-only' } }
    $global:calls.Add("$Method $Uri")
    if ($Uri -match '/submissions/(123|100)$') {
        if ($Method -eq 'Put') {
            $global:fixture = $Body | ConvertFrom-Json
            if ($global:afterPut) { & $global:afterPut }
        }
        return $global:fixture
    }
    return @{ pendingApplicationSubmission = @{ id = '123' }; lastPublishedApplicationSubmission = @{ id = '100' } }
}
function Check($Condition, [string]$Name) {
    if (-not $Condition) { throw $Name }
    Write-Output "PASS: $Name"
}
function Puts { @($global:calls | Where-Object { $_ -like 'Put *' }).Count }
function Writes { @($global:calls | Where-Object { $_ -notlike 'Get *' }).Count }
function Base([string]$Locale) { $global:fixture.listings.$Locale.baseListing }
function Set-Text([string]$Assets = $assets) { & $setPath -AppId 9TESTAPP0001 -UploadFileName $upload -AssetsPath $Assets }
# The error message a block fails with, or an empty string when it does not fail.
function Get-Failure([scriptblock]$Block) {
    try { $null = & $Block; return '' } catch { return $_.Exception.Message }
}
# A copy of the fixture listing with one change, as a store-assets folder.
function New-Assets([scriptblock]$Change) {
    $folder = Join-Path $temporary ([guid]::NewGuid().ToString('N'))
    $null = New-Item -ItemType Directory -Path "$folder/microsoft" -Force
    $source = Get-Content "$assets/microsoft/listings.json" -Raw -Encoding utf8 | ConvertFrom-Json
    & $Change $source.locales
    $source | ConvertTo-Json -Depth 10 | Set-Content "$folder/microsoft/listings.json" -Encoding utf8
    return $folder
}

try {
    # A write: every planned field, copyFrom followed, and everything else kept.
    Reset-Fixture
    $output = Set-Text
    Check ((Puts) -eq 1 -and (Writes) -eq 1) 'one draft update, and no commit'
    Check ((Base 'en-us').description -ceq "Does one thing well.`n`nALL DAY`nFrom the tray." -and (Base 'en-us').features.Count -eq 2) 'en-us: text and features written'
    Check ((Base 'en-us').keywords -is [array] -and (Base 'en-us').keywords[0] -ceq 'one thing') 'en-us: a single keyword stays a list'
    Check ((Base 'en-ca').description -ceq (Base 'en-us').description) 'en-ca: the copyFrom text is written'
    Check ((Base 'fr-fr').features[1] -ceq ('Toute la journ' + [char]0xE9 + 'e')) 'fr-fr: accents survive'
    Check ((Base 'en-us').title -eq 'Store title' -and (Base 'en-us').releaseNotes -eq 'Notes' -and (Base 'en-us').images[0].fileName -eq 'logo.png') 'title, release notes and images are kept'
    Check ($global:fixture.listings.'en-us'.platformOverrides.Windows81.description -eq 'override' -and $global:fixture.pricing.priceId -eq 'Tier1012') 'platform overrides and pricing are kept'
    Check ((Base 'en-gb').description -eq 'By hand.' -and "$output" -match 'left alone, not in listings.json: en-gb') 'a listing outside listings.json is left alone and reported'
    Check ("$output" -notmatch 'sig=secret' -and "$output" -match 'NOT committed') 'the upload URL is never printed'

    # A second write finds nothing to do.
    $global:calls.Clear()
    $output = Set-Text
    Check ((Puts) -eq 0 -and "$output" -match 'already matches') 'matching text is not written again'

    # A field the source leaves out keeps the Store's value.
    $partial = New-Assets { param($locales) foreach ($name in @('keywords', 'shortDescription')) { $locales.'en-US'.PSObject.Properties.Remove($name) } }
    Reset-Fixture
    (Base 'en-us').shortDescription = 'By hand.'
    $null = Set-Text $partial
    Check ((Base 'en-us').keywords[0] -eq 'old' -and (Base 'en-us').shortDescription -eq 'By hand.') 'a field the source leaves out is not overwritten'
    Check (-not (Base 'en-ca').PSObject.Properties['keywords']) 'a field the source leaves out is not added either'
    Check ((Base 'en-us').features.Count -eq 2) 'the fields the source has are still written'

    # What the Store drops or changes fails the run; a line-ending change does not.
    Reset-Fixture
    $global:afterPut = { $global:fixture.listings.'fr-fr'.baseListing.keywords = @() }
    Check ((Get-Failure { Set-Text }) -match 'did not keep the listing text for: fr-fr keywords') 'a field the Store dropped fails the run'
    Reset-Fixture
    $global:afterPut = { $base = $global:fixture.listings.'en-us'.baseListing; $base.features = @($base.features[1], $base.features[0]) }
    Check ((Get-Failure { Set-Text }) -match 'en-us features') 'reordered features fail the run'
    Reset-Fixture
    $global:afterPut = { $base = $global:fixture.listings.'en-us'.baseListing; $base.description = $base.description.Replace("`n", "`r`n") }
    Check ((Get-Failure { Set-Text }) -eq '') 'Windows line endings from the Store are the same text'

    # Drafts that must not change.
    Reset-Fixture
    $global:fixture.applicationPackages[0].fileName = 'Other-1.0.0.msixupload'
    Check ((Get-Failure { Set-Text }) -match 'expected release upload' -and (Puts) -eq 0) 'an unrelated draft is not touched'
    Reset-Fixture
    $global:fixture.status = 'Certification'
    Check ((Get-Failure { Set-Text }) -match 'not editable' -and (Puts) -eq 0) 'a committed submission is not touched'
    Reset-Fixture
    $global:fixture.listings.PSObject.Properties.Remove('fr-fr')
    Check ((Get-Failure { Set-Text }) -match 'no listing for fr-fr' -and (Puts) -eq 0) 'a locale the Store lacks stops before any change'

    # Bad source text stops before any Store call at all.
    $bad = [ordered]@{
        'over the 270 limit' = { param($locales) $locales.'fr-FR'.shortDescription = 'x' * 271 }
        'over the 4000 limit' = { param($locales) $locales.'fr-FR'.fullDescription = 'x' * 4001 }
        'features has 21 items' = { param($locales) $locales.'fr-FR'.features = @(1..21 | ForEach-Object { "f$_" }) }
        'features 1 is 201 characters' = { param($locales) $locales.'fr-FR'.features = @('x' * 201) }
        'keywords 1 is 31 characters' = { param($locales) $locales.'fr-FR'.keywords = @('x' * 31) }
        'keywords has 22 words' = { param($locales) $locales.'fr-FR'.keywords = @('a b c d', 'a b c', 'a b c', 'a b c', 'a b c', 'a b c', 'a b c') }
        'features must be a non-empty list' = { param($locales) $locales.'fr-FR'.features = @() }
        'shortDescription is empty' = { param($locales) $locales.'fr-FR'.shortDescription = '' }
        'copies xx-XX' = { param($locales) $locales.'en-CA'.copyFrom = 'xx-XX' }
    }
    foreach ($expected in $bad.Keys) {
        $folder = New-Assets $bad[$expected]
        Reset-Fixture
        $message = Get-Failure { Set-Text $folder }
        Check ($message -match [regex]::Escape($expected) -and $global:calls.Count -eq 0) "refused before any Store call: $expected"
    }

    # Check mode: reads the published submission, reports, writes nothing and does not fail.
    Reset-Fixture
    $report = & $checkPath -AppId 9TESTAPP0001 -AssetsPath $assets
    Check ((Writes) -eq 0 -and @($global:calls | Where-Object { $_ -like '*/submissions/100' }).Count -eq 1) 'check: only GET requests, on the published submission'
    Check ($report -match '(?m)^### en-us: description$' -and $report -match '(?m)^- Old text\.$' -and $report -match '(?m)^\+ Does one thing well\.$') 'check: shows the changed lines'
    Check ($report -notmatch '(?s)### en-us: description.*?From the tray\..*?~~~~') 'check: leaves unchanged lines out'
    Check ($report -notmatch 'en-us: shortDescription') 'check: a matching field is not listed'
    Check ($report -match 'never changed: en-gb' -and $report -notmatch 'sig=secret') 'check: reports unmanaged listings, never the upload URL'

    # Before a release: a missing locale fails, a difference does not. Before submitting: both fail.
    Check ((Get-Failure { & $checkPath -AppId 9TESTAPP0001 -AssetsPath $assets -RequireEveryLocale }) -eq '') 'before a release: differences are allowed'
    Check ((Get-Failure { & $checkPath -AppId 9TESTAPP0001 -AssetsPath $assets -SubmissionId 123 -RequireMatch }) -match 'submission 123 does not match.*en-us description') 'before submitting: a difference fails'
    $null = Set-Text
    $matching = & $checkPath -AppId 9TESTAPP0001 -AssetsPath $assets -SubmissionId 123 -RequireMatch
    Check ($matching -match 'Every field in listings.json matches submission 123') 'before submitting: matching text passes'
    $global:fixture.listings.PSObject.Properties.Remove('fr-fr')
    Check ((Get-Failure { & $checkPath -AppId 9TESTAPP0001 -AssetsPath $assets -RequireEveryLocale }) -match 'no listing for fr-fr') 'before a release: a missing locale fails'
} finally {
    Remove-Item -LiteralPath $temporary -Recurse -Force -ErrorAction SilentlyContinue
}
