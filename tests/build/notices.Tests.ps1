$ErrorActionPreference = 'Stop'
$scriptPath = Join-Path $PSScriptRoot '../../build/notices.ps1'
if ([IO.File]::ReadAllBytes((Resolve-Path $scriptPath)) | Where-Object { $_ -gt 127 }) { throw "$scriptPath is not ASCII" }
. $scriptPath

function Check-Output($Condition, [string]$Name) {
    if (-not $Condition) { throw $Name }
    Write-Output "PASS: $Name"
}

# The message a call throws, or '' when it does not throw.
function Get-ThrownMessage([scriptblock]$Call) {
    try { & $Call; return '' } catch { return $_.Exception.Message }
}

$root = Join-Path ([IO.Path]::GetTempPath()) ("notices-" + [guid]::NewGuid().ToString('N'))
try {
    # --- A package cache shaped like NuGet's: <id lower>/<version lower>/<id>.nuspec ---

    $packages = Join-Path $root 'packages'
    $utf8 = [Text.UTF8Encoding]::new($false)

    # One package folder with its nuspec. License is '<license type="..">value</license>' or ''.
    function New-Package([string]$Name, [string]$Version, [string]$License, [hashtable]$Files = @{}) {
        $folder = Join-Path $packages "$($Name.ToLowerInvariant())/$($Version.ToLowerInvariant())"
        New-Item $folder -ItemType Directory -Force | Out-Null
        $nuspec = "<?xml version=`"1.0`"?><package xmlns=`"http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd`"><metadata>" +
            "<id>$Name</id><version>$Version</version>$License<copyright>Copyright $Name authors</copyright>" +
            "<projectUrl>https://example.com/$Name</projectUrl></metadata></package>"
        [IO.File]::WriteAllText((Join-Path $folder "$($Name.ToLowerInvariant()).nuspec"), $nuspec, $utf8)
        foreach ($file in $Files.Keys) { [IO.File]::WriteAllText((Join-Path $folder $file), $Files[$file], $utf8) }
    }
    $mit = '<license type="expression">MIT</license>'
    New-Package 'Alpha' '1.0.0' $mit
    New-Package 'Alpha.Core' '1.0.0' $mit
    # A licence file written on Windows, with CRLF line endings and a byte order mark.
    New-Package 'Bravo' '2.0.0' '<license type="file">LICENSE.txt</license>' @{ 'LICENSE.txt' = "`u{FEFF}Bravo licence`r`nline two`r`n" }
    New-Package 'Charlie' '3.0.0' '<license type="expression">Apache-2.0</license>' @{ 'NOTICE.txt' = "Charlie NOTICE`r`n" }
    New-Package 'Microsoft.Windows.SDK.BuildTools' '10.0.1' $mit
    New-Package 'runtime.win-x64.Microsoft.DotNet.ILCompiler' '10.0.1' $mit
    New-Package 'Delta' '4.0.0' '<license type="expression">GPL-3.0-only</license>'
    New-Package 'Echo' '5.0.0' ''

    # A project.assets.json naming these libraries, with optional central versions.
    function New-Assets([string]$Project, [string[]]$Libraries, [hashtable]$Central = @{}) {
        $folder = Join-Path $root "$Project/obj"
        New-Item $folder -ItemType Directory -Force | Out-Null
        $entries = @($Libraries | ForEach-Object { "`"$_`": { `"type`": `"package`", `"path`": `"$($_.ToLowerInvariant())`" }" })
        $entries += '"OtherProject/1.0.0": { "type": "project", "path": "../Other/Other.csproj" }'
        $centralJson = ($Central.Keys | ForEach-Object { "`"$_`": `"$($Central[$_])`"" }) -join ', '
        $packageFolder = ($packages -replace '\\', '\\') + '/'
        $json = "{ `"libraries`": { $($entries -join ', ') }, `"packageFolders`": { `"$packageFolder`": {} }, " +
            "`"project`": { `"frameworks`": { `"net10.0-windows10.0.19041.0`": { `"centralPackageVersions`": { $centralJson } } } } }"
        [IO.File]::WriteAllText((Join-Path $folder 'project.assets.json'), $json, $utf8)
    }
    New-Assets 'App' @('Charlie/3.0.0', 'Alpha.Core/1.0.0', 'Bravo/2.0.0', 'Microsoft.Windows.SDK.BuildTools/10.0.1') @{ 'Alpha.Core' = '1.0.0' }
    New-Assets 'Widget' @('Alpha/1.0.0', 'Bravo/2.0.0', 'runtime.win-x64.Microsoft.DotNet.ILCompiler/10.0.1')

    $config = [pscustomobject]@{
        project    = 'App/App.csproj'
        listing    = [pscustomobject]@{ product_name = 'My App' }
        companions = @([pscustomobject]@{ project = 'Widget/Widget.csproj' })
    }

    # --- Generating ---

    $output = Join-Path $root 'out/THIRD-PARTY-NOTICES.txt'
    $count = Write-ThirdPartyNotices $root $config $output
    $bytes = [IO.File]::ReadAllBytes($output)
    $text = [IO.File]::ReadAllText($output)

    Check-Output ($count -eq 4) 'every package in the app and companion graphs is listed once, without build tooling or projects'
    Check-Output ($text.StartsWith("My App: third-party notices`n`nMy App includes the components below.")) 'the header names the product from listing.product_name'
    Check-Output ($text -notmatch 'BuildTools|ILCompiler|OtherProject') 'the Windows SDK build tools, ILCompiler and project references are left out'
    $order = @([regex]::Matches($text, '(?m)^(Alpha|Alpha\.Core|Bravo|Charlie) \d') | ForEach-Object { $_.Groups[1].Value })
    Check-Output (($order -join ',') -ceq 'Alpha,Alpha.Core,Bravo,Charlie') 'packages are sorted by name, a name before its longer relatives'
    Check-Output ($text.Contains("Alpha 1.0.0`n  Licence: MIT (text 1 below)`n  Copyright Alpha authors`n  https://example.com/Alpha")) 'a section has the version, licence, copyright and project link'
    Check-Output ($text.Contains("Alpha.Core 1.0.0`n  Licence: MIT (text 1 below)")) 'a licence text shared by two packages is printed once and referenced'
    Check-Output ($text.Contains("Bravo 2.0.0`n  Licence: see licence text (text 2 below)")) 'a licence file is labelled and gets its own text'
    Check-Output ($text.Contains("`n`nBravo licence`nline two`n`n")) 'a licence file is read without its byte order mark and with LF line endings'
    Check-Output ($text.Contains("Charlie 3.0.0`n  Licence: Apache-2.0 (text 3 below)") -and $text.Contains("  NOTICE: notice 1 below")) 'an Apache-2.0 package references its NOTICE file'
    Check-Output ($text.Contains("NOTICE 1`n$NoticesRule`n`nCharlie NOTICE`n")) 'the NOTICE file is passed on'
    Check-Output ($text.Contains('Apache License') -and $text.Contains('Permission is hereby granted')) 'expression licences are written out from build/licences'
    Check-Output ($text.Contains(".NET runtime and Windows Desktop runtime`n  Licence: MIT`n  Notices: https://github.com/dotnet/runtime/")) 'the .NET runtime is listed with a link to its notices'
    Check-Output (-not $text.Contains("`r")) 'the output has LF line endings only'
    Check-Output ($bytes[0] -ne 0xEF -and $text.EndsWith("`n") -and -not $text.EndsWith("`n`n")) 'the output is UTF-8 without a byte order mark and ends with one newline'

    $named = [pscustomobject]@{ project = 'App/App.csproj'; notices = [pscustomobject]@{ product_name = 'Named' } }
    Write-ThirdPartyNotices $root $named $output | Out-Null
    Check-Output ([IO.File]::ReadAllText($output).StartsWith('Named: third-party notices')) 'notices.product_name wins over the listing'

    # --- Refusing to generate ---

    $noName = [pscustomobject]@{ project = 'App/App.csproj' }
    Check-Output ((Get-ThrownMessage { Write-ThirdPartyNotices $root $noName $output }) -match 'no notices.product_name or listing.product_name') 'a missing product name fails'
    $noRestore = [pscustomobject]@{ project = 'Missing/Missing.csproj'; listing = $config.listing }
    Check-Output ((Get-ThrownMessage { Write-ThirdPartyNotices $root $noRestore $output }) -match 'project.assets.json is missing; restore') 'a project that was never restored fails'

    New-Assets 'Gpl' @('Delta/4.0.0')
    $gpl = [pscustomobject]@{ project = 'Gpl/Gpl.csproj'; listing = $config.listing }
    Check-Output ((Get-ThrownMessage { Write-ThirdPartyNotices $root $gpl $output }) -match "Delta uses licence 'GPL-3.0-only'; add its standard text to build/licences/") 'a licence expression with no stored text fails'
    New-Assets 'Unlicensed' @('Echo/5.0.0')
    $unlicensed = [pscustomobject]@{ project = 'Unlicensed/Unlicensed.csproj'; listing = $config.listing }
    Check-Output ((Get-ThrownMessage { Write-ThirdPartyNotices $root $unlicensed $output }) -match 'Echo declares no licence') 'a package with no licence fails'
    New-Assets 'Uncached' @('Foxtrot/6.0.0')
    $uncached = [pscustomobject]@{ project = 'Uncached/Uncached.csproj'; listing = $config.listing }
    Check-Output ((Get-ThrownMessage { Write-ThirdPartyNotices $root $uncached $output }) -match 'Foxtrot 6.0.0 is not in the package cache') 'a package missing from the cache fails'

    # A restore older than the declared central versions, as right after a kit pin bump.
    [IO.File]::WriteAllText((Join-Path $root 'Directory.Packages.props'), '<Project><ItemGroup><PackageVersion Include="Alpha.Core" Version="1.1.0" /></ItemGroup></Project>', $utf8)
    Check-Output ((Get-ThrownMessage { Write-ThirdPartyNotices $root $config $output }) -match 'from an earlier restore: Alpha.Core 1.0.0 \(now 1.1.0\)') 'a stale restore fails, naming the package that moved'
    Remove-Item (Join-Path $root 'Directory.Packages.props')

    # --- The package check ---

    Add-Type -AssemblyName System.IO.Compression.FileSystem
    # A zip with the given entries ({ name = content }), like a packed .msix.
    function New-Zip([string]$Name, [hashtable]$Entries) {
        $path = Join-Path $root $Name
        $zip = [IO.Compression.ZipFile]::Open($path, 'Create')
        try {
            foreach ($entry in $Entries.Keys) {
                $writer = [IO.StreamWriter]::new($zip.CreateEntry($entry).Open())
                try { $writer.Write($Entries[$entry]) } finally { $writer.Dispose() }
            }
        } finally {
            $zip.Dispose()
        }
        return $path
    }
    $good = New-Zip 'good.msix' @{ 'App.exe' = 'x'; $NoticesFileName = 'notices' }
    Check-Output ($null -eq (Test-PackageNotices $good)) 'a package with the notices at its root passes'
    $missing = New-Zip 'missing.msix' @{ 'App.exe' = 'x'; "Assets/$NoticesFileName" = 'notices' }
    Check-Output ((Test-PackageNotices $missing) -match 'has no THIRD-PARTY-NOTICES.txt at its root') 'a package without the notices at its root fails'
    $empty = New-Zip 'empty.msix' @{ $NoticesFileName = '' }
    Check-Output ((Test-PackageNotices $empty) -match 'has an empty THIRD-PARTY-NOTICES.txt') 'a package with an empty notices file fails'
} finally {
    Remove-Item -LiteralPath $root -Recurse -Force -ErrorAction SilentlyContinue
}
