<#
.SYNOPSIS
Compares the listing text in a Store submission with the planned text. Makes no Store call.
.DESCRIPTION
Shared by the check mode, the write step's read-back and the check before a draft is submitted, so all
three agree on what "the same" means: exact text, in order, ignoring only the line-ending style.
Only planned fields are compared.

Returns a hashtable: Differences lists every field that differs (Locale, Field, Stored, Planned);
Missing lists the planned locales the submission has no listing for; Unmanaged lists the submission's
listings that the source does not have, which no step changes.
#>
param(
    [Parameter(Mandatory)][object]$Submission,
    # From resolve-store-listing-text.ps1.
    [Parameter(Mandatory)][hashtable]$Plan
)

$ErrorActionPreference = 'Stop'

# A field's value as an array of strings with one line-ending style; a missing value is an empty array.
function ConvertTo-Comparable($Value) {
    return @($Value | Where-Object { $null -ne $_ } | ForEach-Object { ([string]$_).Replace("`r`n", "`n") })
}

# True when both have the same items in the same order. Compared one by one, never joined, because a
# joined comparison cannot tell one item holding a line break from two items.
function Test-SameItems([string[]]$Left, [string[]]$Right) {
    if ($Left.Count -ne $Right.Count) { return $false }
    for ($index = 0; $index -lt $Left.Count; $index++) {
        if ($Left[$index] -cne $Right[$index]) { return $false }
    }
    return $true
}

$listings = @{}
foreach ($listing in @($Submission.listings.PSObject.Properties)) {
    $listings[$listing.Name.ToLowerInvariant()] = $listing.Value.baseListing
}

$differences = foreach ($locale in @($Plan.Keys | Where-Object { $listings.ContainsKey($_) } | Sort-Object)) {
    foreach ($field in $Plan[$locale].Keys) {
        $stored = @(ConvertTo-Comparable $listings[$locale].$field)
        $planned = @(ConvertTo-Comparable $Plan[$locale][$field])
        if (-not (Test-SameItems $stored $planned)) {
            [pscustomobject]@{ Locale = $locale; Field = $field; Stored = $stored; Planned = $planned }
        }
    }
}

return @{
    Differences = @($differences | Where-Object { $null -ne $_ })
    Missing = @($Plan.Keys | Where-Object { -not $listings.ContainsKey($_) } | Sort-Object)
    Unmanaged = @($listings.Keys | Where-Object { -not $Plan.ContainsKey($_) } | Sort-Object)
}
