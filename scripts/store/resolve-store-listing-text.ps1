<#
.SYNOPSIS
Works out the Store listing text of each locale from the app's listings.json, without any Store call.
.DESCRIPTION
Used when a Store run owns the listing text (store-publish's listing_text input) and by its check mode.
Reads store-assets/microsoft/listings.json (LIST-3), follows copyFrom, and maps the source's field names
to the submission API's: shortDescription, fullDescription (the API's description), features and keywords.

A field the source leaves out is left out of the plan too, so nothing downstream writes, clears or
compares it. The title and the hero text are never planned, and captions belong to the screenshots step.

Stops when a planned field is empty or over the Store's limit (LIST-5); nothing is ever shortened. The
limits are also in scripts/check-listing.py: change both together.

Returns a hashtable: each lower-case listing locale maps to an ordered dictionary of API field name to
value (a string, or an array of strings for features and keywords).
#>
param(
    [Parameter(Mandatory)][string]$AssetsPath
)

$ErrorActionPreference = 'Stop'
$keywordWordsMax = 21
# Each source field: its name in the submission API, the longest text allowed, and for a list the most items.
$fields = [ordered]@{
    shortDescription = @{ StoreName = 'shortDescription'; TextMax = 270; ItemsMax = 0 }
    fullDescription = @{ StoreName = 'description'; TextMax = 4000; ItemsMax = 0 }
    features = @{ StoreName = 'features'; TextMax = 200; ItemsMax = 20 }
    keywords = @{ StoreName = 'keywords'; TextMax = 30; ItemsMax = 7 }
}

$listingPath = Join-Path $AssetsPath 'microsoft/listings.json'
if (-not (Test-Path -LiteralPath $listingPath)) { throw "Store listing text needs $listingPath." }
$locales = (Get-Content -LiteralPath $listingPath -Raw -Encoding utf8 | ConvertFrom-Json).locales
if (-not $locales -or @($locales.PSObject.Properties).Count -eq 0) { throw "$listingPath has no locales." }

# One text value: present and within its limit.
function Assert-Text([string]$Where, $Value, [int]$Max) {
    if ($Value -isnot [string] -or [string]::IsNullOrWhiteSpace($Value)) {
        throw "listings.json: $Where is empty or not text. Leave the field out to keep what the Store has."
    }
    if ($Value.Length -gt $Max) { throw "listings.json: $Where is $($Value.Length) characters, over the $Max limit." }
}

# The planned fields of one full record, checked.
function Get-PlannedFields([string]$Locale, $Record) {
    $planned = [ordered]@{}
    foreach ($name in $fields.Keys) {
        $property = $Record.PSObject.Properties[$name]
        if (-not $property) { continue }

        $rule = $fields[$name]
        $where = "$Locale.$name"
        if ($rule.ItemsMax -eq 0) {
            Assert-Text $where $property.Value $rule.TextMax
            $planned[$rule.StoreName] = $property.Value
            continue
        }

        if ($property.Value -isnot [array] -or $property.Value.Count -eq 0) {
            throw "listings.json: $where must be a non-empty list. Leave the field out to keep what the Store has."
        }
        if ($property.Value.Count -gt $rule.ItemsMax) {
            throw "listings.json: $where has $($property.Value.Count) items, over the $($rule.ItemsMax) limit."
        }
        for ($index = 0; $index -lt $property.Value.Count; $index++) {
            Assert-Text "$where $($index + 1)" $property.Value[$index] $rule.TextMax
        }
        $planned[$rule.StoreName] = [string[]]$property.Value
    }

    if ($planned.Contains('keywords')) {
        $words = @($planned['keywords'] | ForEach-Object { $_.Trim() -split '\s+' }).Count
        if ($words -gt $keywordWordsMax) {
            throw "listings.json: $Locale.keywords has $words words combined, over the $keywordWordsMax limit."
        }
    }
    return $planned
}

$plan = @{}
foreach ($property in $locales.PSObject.Properties) {
    $name = $property.Name
    $record = $property.Value
    if ($record.PSObject.Properties['copyFrom']) {
        $name = [string]$record.copyFrom
        $target = $locales.PSObject.Properties[$name]
        if (-not $target) { throw "listings.json: $($property.Name) copies $name, which it does not have." }
        $record = $target.Value
        if ($record.PSObject.Properties['copyFrom']) { throw "listings.json: $($property.Name) copies $name, which is itself a copy." }
    }
    $plan[$property.Name.ToLowerInvariant()] = Get-PlannedFields $name $record
}
return $plan
