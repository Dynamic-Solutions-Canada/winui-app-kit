<#
.SYNOPSIS
    The third-party notices generator for every app on WinUI App Kit (HYG-3, D-085): build-msix.ps1 writes
    the file into each package it builds, and scripts/notices writes a preview from the same code.
.DESCRIPTION
    The notices are generated, never committed: a committed copy went stale on every package update, so
    each Dependabot pull request failed until someone regenerated it by hand. build-msix.ps1 calls
    Write-ThirdPartyNotices after the app and its companions are published, so every restore graph is the
    one this build used, and writes THIRD-PARTY-NOTICES.txt into the package layout's root, where the
    About page's link opens it (AboutInfo.BundledThirdPartyNotices).

    It reads the optional "notices" block of the app's windows-build.json:
      "notices": {
        "project": "MyApp/MyApp.csproj",   default: the top-level "project"
        "product_name": "My App"           default: listing.product_name
      }
    and every companion's project ("companions"), since companions ship in the same package. Each
    project's restore output is <project folder>/obj/project.assets.json, and each package's .nuspec and
    licence files come from the restore's package folders (falling back to $env:NUGET_PACKAGES, then
    ~/.nuget/packages, for a restore made in another environment, such as the SDK container).

    Every package in the graphs is listed except build-time tooling: names containing "BuildTools", and
    the .NET runtime's own compilers (ILCompiler for Native AOT, ILLink), whose output is the runtime.
    Licences are written out in full: a package's own licence file when it has one, otherwise the
    standard text for its SPDX expression from build/licences/. An expression with no text there fails
    the run, so a new dependency never ships without its licence; add the text to build/licences/.
    Identical texts are printed once and referenced. A package under a licence that requires it
    (Apache-2.0) has the NOTICE file it ships passed on, printed once like the licence texts.
    $NoticesPackageNotes adds a line for package contents the nuspec doesn't describe. The .NET runtime
    that ships inside the self-contained package is listed with a link to its notices.

    A restore older than the package versions declared now (the kit's build/WinUIAppKit.Packages.props
    and the app's Directory.Packages.props) stops the run, naming each package that moved, so a preview
    made right after a kit pin bump never shows the old list.

    Text files are read with their line endings normalised to LF, and the output is UTF-8 without a
    byte order mark, with LF line endings, on every platform.

    Dot-sourced by build-msix.ps1 and scripts/notices; defines functions only. Kept apart so tests/build
    can check it on Linux without packing anything. ASCII only, for Windows PowerShell 5.1 readers.
#>

# The file's name in the package, at the layout root. AboutInfo.BundledThirdPartyNotices opens this name
# beside the app's executable, so the two must change together.
$NoticesFileName = "THIRD-PARTY-NOTICES.txt"

# Licence texts by SPDX expression, stored verbatim from their official source (Apache-2.0 from
# https://www.apache.org/licenses/LICENSE-2.0.txt). The copyright line comes from each package's nuspec.
$NoticesLicenceFolder = Join-Path $PSScriptRoot "licences"

# The kit's build folder, for its central package versions; captured here, where $PSScriptRoot is this file's.
$NoticesKitBuildFolder = $PSScriptRoot

# Apache-2.0 section 4(d): a NOTICE file the package ships must be passed on with it.
$NoticesNoticeLicences = @("Apache-2.0")
$NoticesNoticeNames = @("notice", "notice.txt", "notice.md")

# Facts about a package's contents that its nuspec doesn't state, keyed by lower-case package id.
$NoticesPackageNotes = @{
    "sqlitepclraw.lib.e_sqlite3" = "Includes the SQLite engine, which is in the public domain: https://www.sqlite.org/copyright.html"
}

# Shipped inside the self-contained package but not in the NuGet graph (runtime packs): name, licence, notices.
$NoticesRuntimeEntries = @(
    , @(".NET runtime and Windows Desktop runtime", "MIT", "https://github.com/dotnet/runtime/blob/main/THIRD-PARTY-NOTICES.TXT")
)

# The rule between sections, 100 characters wide.
$NoticesRule = "=" * 100

# A text file's content with a byte order mark dropped and CRLF or CR line endings turned into LF, so
# the output is the same whichever platform or package wrote the file.
function Read-NoticesText([string]$Path) {
    $text = [IO.File]::ReadAllText($Path, [Text.Encoding]::UTF8)
    return $text.Replace("`r`n", "`n").Replace("`r", "`n")
}

# A value from a parsed JSON object, or $null when the property is absent (StrictMode-safe).
function Get-NoticesProperty($Object, [string]$Name) {
    if ($null -eq $Object) { return $null }
    $property = $Object.PSObject.Properties[$Name]
    if ($property) { return $property.Value }
    return $null
}

# The product name the notices are headed with: notices.product_name, else listing.product_name.
# Throws when neither is set.
function Get-NoticesProductName($Config) {
    $product = Get-NoticesProperty (Get-NoticesProperty $Config "notices") "product_name"
    if (-not $product) { $product = Get-NoticesProperty (Get-NoticesProperty $Config "listing") "product_name" }
    if (-not $product) { throw "Third-party notices: windows-build.json has no notices.product_name or listing.product_name" }
    return [string]$product
}

# The restore output of the app (notices.project, else project) and of each companion, as full paths
# to <project folder>/obj/project.assets.json. Throws when windows-build.json names no project.
function Get-NoticesAssetsPaths([string]$RepoRoot, $Config) {
    $project = Get-NoticesProperty (Get-NoticesProperty $Config "notices") "project"
    if (-not $project) { $project = Get-NoticesProperty $Config "project" }
    if (-not $project) { throw "Third-party notices: windows-build.json has no notices.project or project" }

    $projects = @([string]$project)
    foreach ($companion in @(Get-NoticesProperty $Config "companions")) {
        if ($null -ne $companion) { $projects += [string]$companion.project }
    }
    return @($projects | ForEach-Object { Join-Path (Split-Path (Join-Path $RepoRoot $_) -Parent) "obj/project.assets.json" })
}

# The central package versions the next restore will use: the kit's build/WinUIAppKit.Packages.props,
# then the app's own Directory.Packages.props, a later definition winning. Returns @{ name = version }.
function Get-NoticesDeclaredVersions([string]$RepoRoot) {
    $versions = @{}
    foreach ($source in @((Join-Path $NoticesKitBuildFolder "WinUIAppKit.Packages.props"), (Join-Path $RepoRoot "Directory.Packages.props"))) {
        if (-not (Test-Path -LiteralPath $source)) { continue }
        $text = Read-NoticesText $source
        foreach ($match in [regex]::Matches($text, '<PackageVersion\s+Include="([^"]+)"\s+Version="([^"]+)"')) {
            $versions[$match.Groups[1].Value] = $match.Groups[2].Value
        }
    }
    return $versions
}

# Throws when a restore predates the declared package versions, for example right after a kit pin bump
# that moves the Windows App SDK; otherwise the notices would list the old packages. Compares each
# centrally managed package the restore recorded with the version declared now; a package only one
# side knows is left alone.
function Assert-NoticesFreshRestore([string]$AssetsPath, $Assets, [hashtable]$Declared) {
    $stale = [Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)
    $frameworks = Get-NoticesProperty (Get-NoticesProperty $Assets "project") "frameworks"
    if ($null -ne $frameworks) {
        foreach ($framework in $frameworks.PSObject.Properties) {
            $central = Get-NoticesProperty $framework.Value "centralPackageVersions"
            if ($null -eq $central) { continue }
            foreach ($entry in $central.PSObject.Properties) {
                $wanted = $Declared[$entry.Name]
                if ($null -ne $wanted -and $wanted -ne $entry.Value) { [void]$stale.Add("$($entry.Name) $($entry.Value) (now $wanted)") }
            }
        }
    }
    if ($stale.Count -gt 0) {
        throw "Third-party notices: $AssetsPath is from an earlier restore: $(@($stale) -join ', '); restore the project again first"
    }
}

# True for build-time tooling that never ships: the Windows SDK build tools, and the .NET runtime's own
# compilers (Native AOT's ILCompiler, in a package per host, and ILLink), whose output is the .NET
# runtime, which is not listed for self-contained apps either.
function Test-NoticesToolchain([string]$Name) {
    $lowered = $Name.ToLowerInvariant()
    return ($lowered.Contains("buildtools") -or
        $lowered -eq "microsoft.net.illink.tasks" -or
        $lowered -eq "microsoft.dotnet.ilcompiler" -or
        ($lowered.StartsWith("runtime.") -and $lowered.EndsWith(".microsoft.dotnet.ilcompiler")))
}

# The folder a package was restored into: the first of the restore's package folders that holds the
# library's path, then $env:NUGET_PACKAGES and ~/.nuget/packages (a restore made in the SDK container
# records the container's paths). Throws when none has its .nuspec.
function Find-NoticesPackageFolder($Assets, [string]$Name, [string]$Version, [string]$RelativePath) {
    $roots = @()
    $packageFolders = Get-NoticesProperty $Assets "packageFolders"
    if ($null -ne $packageFolders) { $roots += @($packageFolders.PSObject.Properties.Name) }
    if ($env:NUGET_PACKAGES) { $roots += $env:NUGET_PACKAGES }
    $roots += Join-Path ([Environment]::GetFolderPath("UserProfile")) ".nuget/packages"

    if (-not $RelativePath) { $RelativePath = "$($Name.ToLowerInvariant())/$($Version.ToLowerInvariant())" }
    foreach ($root in $roots) {
        $folder = Join-Path $root $RelativePath
        if (Test-Path -LiteralPath $folder -PathType Container) {
            if (@(Get-ChildItem -LiteralPath $folder -Filter "*.nuspec" -File).Count -gt 0) { return $folder }
        }
    }
    throw "Third-party notices: $Name $Version is not in the package cache (looked in $($roots -join ', ')); restore first"
}

# Every shipped package in the restore graphs, without build-time tooling, sorted by lower-case name
# (ordinal, so the order is the same on every platform): objects with Name, Version and Folder.
# Throws when a restore output is missing or out of date.
function Get-NoticesPackages([string]$RepoRoot, [string[]]$AssetsPaths) {
    $declared = Get-NoticesDeclaredVersions $RepoRoot
    $found = [ordered]@{}
    foreach ($assetsPath in $AssetsPaths) {
        if (-not (Test-Path -LiteralPath $assetsPath)) {
            throw "Third-party notices: $assetsPath is missing; restore the project first"
        }
        $assets = (Read-NoticesText $assetsPath) | ConvertFrom-Json
        Assert-NoticesFreshRestore $assetsPath $assets $declared

        foreach ($library in (Get-NoticesProperty $assets "libraries").PSObject.Properties) {
            if ((Get-NoticesProperty $library.Value "type") -ne "package") { continue }
            $name, $version = $library.Name -split "/", 2
            if (Test-NoticesToolchain $name) { continue }
            $key = "$name/$version"
            if ($found.Contains($key)) { continue }
            $folder = Find-NoticesPackageFolder $assets $name $version (Get-NoticesProperty $library.Value "path")
            $found[$key] = [pscustomobject]@{ Name = $name; Version = $version; Folder = $folder }
        }
    }

    # Name first, then version, both ordinal on the lower-case text. The space between them sorts
    # below every character an id can hold, so "Foo" comes before "Foo.Core". NuGet ids and versions
    # are case-insensitive, so the lower-case key is unique.
    $byKey = @{}
    foreach ($package in $found.Values) { $byKey["$($package.Name.ToLowerInvariant()) $($package.Version.ToLowerInvariant())"] = $package }
    return , [object[]]@(Get-NoticesOrdinalOrder $byKey.Keys | ForEach-Object { $byKey[$_] })
}

# Strings in ordinal order, the same on every platform and culture (Sort-Object compares by culture).
function Get-NoticesOrdinalOrder([string[]]$Values) {
    $sorted = [string[]]@($Values)
    [Array]::Sort($sorted, [StringComparer]::Ordinal)
    return $sorted
}

# Licence, copyright and project URL from the package's .nuspec, as an object with LicenseType
# ("expression", "file" or ""), LicenseValue, Copyright and ProjectUrl.
function Read-NoticesNuspec([string]$Folder) {
    $nuspec = @(Get-ChildItem -LiteralPath $Folder -Filter "*.nuspec" -File)[0]
    $xml = [xml](Read-NoticesText $nuspec.FullName)
    $metadata = $xml.DocumentElement.SelectSingleNode("*[local-name()='metadata']")

    # The trimmed text of one metadata element, or "" when it is absent.
    $text = {
        param([string]$Tag)
        $node = $metadata.SelectSingleNode("*[local-name()='$Tag']")
        if ($null -eq $node) { return "" }
        return $node.InnerText.Trim()
    }

    $license = $metadata.SelectSingleNode("*[local-name()='license']")
    return [pscustomobject]@{
        LicenseType  = if ($null -ne $license) { $license.GetAttribute("type") } else { "" }
        LicenseValue = if ($null -ne $license) { $license.InnerText.Trim() } else { "" }
        Copyright    = & $text "copyright"
        ProjectUrl   = & $text "projectUrl"
    }
}

# The full licence text for a package: its own licence file, or the standard text of its expression.
# Throws for an expression with no stored text, a missing licence file, or no licence at all.
function Get-NoticesLicenceText([string]$Name, [string]$Folder, $Nuspec) {
    if ($Nuspec.LicenseType -eq "file") {
        $path = Join-Path $Folder $Nuspec.LicenseValue
        if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "Third-party notices: $Name names licence file $($Nuspec.LicenseValue), which the package does not contain"
        }
        return (Read-NoticesText $path).Trim()
    }

    if ($Nuspec.LicenseType -eq "expression") {
        $path = Join-Path $NoticesLicenceFolder "$($Nuspec.LicenseValue).txt"
        if ($Nuspec.LicenseValue -notmatch '^[A-Za-z0-9.+-]+$' -or -not (Test-Path -LiteralPath $path -PathType Leaf)) {
            throw "Third-party notices: $Name uses licence '$($Nuspec.LicenseValue)'; add its standard text to build/licences/ in the kit before shipping it"
        }
        return (Read-NoticesText $path).Trim("`n")
    }

    throw "Third-party notices: $Name declares no licence in its nuspec; check it by hand before shipping it"
}

# The NOTICE file a package ships at its root, when its licence requires passing it on; otherwise $null.
function Get-NoticesNoticeText([string]$Folder, $Nuspec) {
    if ($Nuspec.LicenseType -ne "expression" -or $NoticesNoticeLicences -notcontains $Nuspec.LicenseValue) { return $null }
    # Ordinal by name, so the same file wins on every platform when a package ships two.
    $names = @(Get-ChildItem -LiteralPath $Folder -File | ForEach-Object { $_.Name })
    foreach ($name in (Get-NoticesOrdinalOrder $names)) {
        if ($NoticesNoticeNames -contains $name.ToLowerInvariant()) { return (Read-NoticesText (Join-Path $Folder $name)).Trim() }
    }
    return $null
}

# The notices text: a header, one section per component, then each distinct licence text once, then
# each distinct NOTICE file once. Packages are objects from Get-NoticesPackages.
function Format-ThirdPartyNotices([object[]]$Packages, [string]$Product) {
    $sections = [Collections.Generic.List[string]]::new()
    $texts = [Collections.Generic.List[string]]::new()     # distinct licence texts, in first-use order
    $notices = [Collections.Generic.List[string]]::new()   # distinct NOTICE files, in first-use order

    foreach ($package in $Packages) {
        $nuspec = Read-NoticesNuspec $package.Folder
        $text = Get-NoticesLicenceText $package.Name $package.Folder $nuspec
        if (-not $texts.Contains($text)) { $texts.Add($text) }

        $label = if ($nuspec.LicenseType -eq "expression") { $nuspec.LicenseValue } else { "see licence text" }
        $lines = [Collections.Generic.List[string]]::new()
        $lines.Add("$($package.Name) $($package.Version)")
        $lines.Add("  Licence: $label (text $($texts.IndexOf($text) + 1) below)")
        if ($nuspec.Copyright) { $lines.Add("  $($nuspec.Copyright)") }
        if ($nuspec.ProjectUrl) { $lines.Add("  $($nuspec.ProjectUrl)") }

        $notice = Get-NoticesNoticeText $package.Folder $nuspec
        if ($notice) {
            if (-not $notices.Contains($notice)) { $notices.Add($notice) }
            $lines.Add("  NOTICE: notice $($notices.IndexOf($notice) + 1) below")
        }
        $note = $NoticesPackageNotes[$package.Name.ToLowerInvariant()]
        if ($note) { $lines.Add("  Note: $note") }
        $sections.Add($lines -join "`n")
    }

    foreach ($entry in $NoticesRuntimeEntries) {
        $sections.Add("$($entry[0])`n  Licence: $($entry[1])`n  Notices: $($entry[2])")
    }

    $header = @(
        "$Product`: third-party notices",
        "",
        "$Product includes the components below. Each is listed with its version, its licence and where",
        "to find it. Generated when this package was built.",
        ""
    ) -join "`n"
    $body = [Collections.Generic.List[string]]::new()
    foreach ($line in @($header, $NoticesRule, "COMPONENTS", $NoticesRule, "", ($sections -join "`n`n"), "")) { $body.Add($line) }
    for ($index = 0; $index -lt $texts.Count; $index++) {
        foreach ($line in @($NoticesRule, "LICENCE TEXT $($index + 1)", $NoticesRule, "", $texts[$index], "")) { $body.Add($line) }
    }
    for ($index = 0; $index -lt $notices.Count; $index++) {
        foreach ($line in @($NoticesRule, "NOTICE $($index + 1)", $NoticesRule, "", $notices[$index], "")) { $body.Add($line) }
    }
    return ($body -join "`n").TrimEnd() + "`n"
}

# Generate the app's notices and write them to OutputPath (UTF-8, no byte order mark, LF). AssetsPaths
# overrides the restore outputs windows-build.json implies. Returns the number of packages listed.
# Throws, writing nothing, when a restore is missing or stale or a package's licence can't be shipped.
function Write-ThirdPartyNotices([string]$RepoRoot, $Config, [string]$OutputPath, [string[]]$AssetsPaths = @()) {
    $product = Get-NoticesProductName $Config
    if ($AssetsPaths.Count -eq 0) { $AssetsPaths = Get-NoticesAssetsPaths $RepoRoot $Config }
    $packages = Get-NoticesPackages $RepoRoot $AssetsPaths
    $content = Format-ThirdPartyNotices $packages $product

    New-Item (Split-Path $OutputPath -Parent) -ItemType Directory -Force | Out-Null
    [IO.File]::WriteAllText($OutputPath, $content, [Text.UTF8Encoding]::new($false))
    return $packages.Count
}

# Problems with the notices inside a finished .msix (a zip): $null when NoticesFileName is at its root
# and not empty, otherwise the message to fail the build with. A bundle is checked through the .msix
# packed into it, which build-msix.ps1 passes instead.
function Test-PackageNotices([string]$PackagePath) {
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $zip = [IO.Compression.ZipFile]::OpenRead($PackagePath)
    try {
        $entry = $zip.GetEntry($NoticesFileName)
        if ($null -eq $entry) { return "$PackagePath has no $NoticesFileName at its root (HYG-3)" }
        if ($entry.Length -eq 0) { return "$PackagePath has an empty $NoticesFileName (HYG-3)" }
        return $null
    } finally {
        $zip.Dispose()
    }
}
