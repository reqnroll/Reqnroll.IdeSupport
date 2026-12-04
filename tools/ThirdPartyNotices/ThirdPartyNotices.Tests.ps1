<#
.SYNOPSIS
    Tests for ThirdPartyNotices.psm1. Run: pwsh -File tools/ThirdPartyNotices/ThirdPartyNotices.Tests.ps1 (also works in
    Windows PowerShell 5.1). Exits with 1 when a test fails. Uses no test framework, so that it runs the same
    in both shells without installing anything.
#>
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'ThirdPartyNotices.psm1') -Force
Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$script:failures = 0
$script:count = 0
$script:temp = Join-Path ([IO.Path]::GetTempPath()) ("tpn-tests-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $script:temp | Out-Null

function Test-Case([string] $Name, [scriptblock] $Body) {
    $script:count++
    try { & $Body; Write-Host "  ok   $Name" }
    catch { $script:failures++; Write-Host "  FAIL $Name`n       $($_.Exception.Message)" }
}

function Assert-Equal($Expected, $Actual, [string] $What = 'value') {
    if ($Expected -cne $Actual) { throw "Expected $What '$Expected' but was '$Actual'." }
}

function Assert-True([bool] $Condition, [string] $Message) { if (-not $Condition) { throw $Message } }

function Assert-Contains([string[]] $Items, [string] $Fragment) {
    if (-not @($Items | Where-Object { $_.Contains($Fragment) })) {
        throw "Expected an item containing '$Fragment'. Got: " + ($Items -join ' | ')
    }
}

function Assert-Empty($Items) {
    $all = @($Items | Where-Object { $null -ne $_ })
    if ($all.Count -gt 0) { throw "Expected nothing. Got: " + ($all -join ' | ') }
}

# Writes a catalog folder (components.json + licenses/) and returns the catalog read back from it.
function New-Catalog([object[]] $Components, [object[]] $Licenses, [string[]] $OwnFiles = @('Reqnroll.*')) {
    $dir = Join-Path $script:temp ([guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path (Join-Path $dir 'licenses') | Out-Null
    if (-not $Licenses) {
        $Licenses = @(
            @{ id = 'MIT'; name = 'MIT License'; file = 'MIT.txt'; perComponent = $true; text = "MIT text`r`nline two" },
            @{ id = 'Apache-2.0'; name = 'Apache License 2.0'; file = 'Apache-2.0.txt'; perComponent = $false; text = 'APACHE TEXT' }
        )
    }
    foreach ($l in $Licenses) { [IO.File]::WriteAllText((Join-Path $dir "licenses/$($l.file)"), $l.text) }
    $json = @{
        header     = @('Notices header', 'second line')
        ownFiles   = $OwnFiles
        licenses   = @($Licenses | ForEach-Object { @{ id = $_.id; name = $_.name; file = $_.file; perComponent = $_.perComponent } })
        components = $Components
    } | ConvertTo-Json -Depth 6
    $path = Join-Path $dir 'components.json'
    [IO.File]::WriteAllText($path, $json)
    Read-ThirdPartyCatalog -Path $path
}

function New-Component([string] $Name, [string] $License = 'MIT', [string[]] $Packages = @(), [string[]] $Files = @(), [string] $Copyright = "Copyright (c) $Name authors") {
    @{ name = $Name; url = "https://example.test/$Name"; license = $License; copyright = @($Copyright); packages = $Packages; files = $Files }
}

# Writes a zip with the given entries (path -> text) and returns its path.
function New-Zip([hashtable] $Entries) {
    $path = Join-Path $script:temp ([guid]::NewGuid().ToString('N') + '.zip')
    $zip = [IO.Compression.ZipFile]::Open($path, [IO.Compression.ZipArchiveMode]::Create)
    try {
        foreach ($name in $Entries.Keys) {
            $writer = New-Object IO.StreamWriter($zip.CreateEntry($name).Open())
            try { $writer.Write([string] $Entries[$name]) } finally { $writer.Dispose() }
        }
    }
    finally { $zip.Dispose() }
    $path
}

function New-DepsJson([hashtable] $Libraries) {
    # $Libraries: 'Name/1.0' -> @{ type = 'package'; runtime = @('lib/x/Name.dll'); resources = @('de/Name.resources.dll') }
    $target = @{}
    $libs = @{}
    foreach ($key in $Libraries.Keys) {
        $l = $Libraries[$key]
        $entry = @{}
        foreach ($group in 'runtime', 'native', 'resources') {
            if ($l.ContainsKey($group)) {
                $assets = @{}
                foreach ($a in $l[$group]) { $assets[$a] = @{} }
                $entry[$group] = $assets
            }
        }
        $target[$key] = $entry
        $libs[$key] = @{ type = $l.type }
    }
    @{ targets = @{ 'net10.0/win-x64' = $target }; libraries = $libs } | ConvertTo-Json -Depth 8
}

function Get-Report($Catalog, [string] $Zip) {
    $map = @{}
    foreach ($row in Get-ThirdPartyPackageReport -Catalog $Catalog -Path $Zip) {
        $map[$row.Entry] = if ($row.Component) { $row.Component.Name } else { '(none)' }
    }
    $map
}

try {
    Write-Host 'Catalog checks'

    Test-Case 'a valid catalog has no problems' {
        $c = New-Catalog @((New-Component 'A' -Packages 'nuget:A'), (New-Component 'B' 'Apache-2.0' -Files 'B.dll'))
        Assert-Empty (Test-ThirdPartyCatalog -Catalog $c)
    }

    Test-Case 'reports an unknown licence, a missing copyright and a component nothing can match' {
        $c = New-Catalog @(
            (New-Component 'A' 'GPL-9' -Packages 'nuget:A'),
            (New-Component 'B' -Packages 'nuget:B' -Copyright ''),
            (New-Component 'C'),
            (New-Component 'D' 'Apache-2.0' -Packages 'nuget:D'))
        $problems = @(Test-ThirdPartyCatalog -Catalog $c)
        Assert-Contains $problems "'A' uses licence 'GPL-9'"
        Assert-Contains $problems "'B' has no copyright notice"
        Assert-Contains $problems "'C' has neither packages nor files"
    }

    Test-Case 'reports a package listed under two components, a bad prefix and an unused licence' {
        $c = New-Catalog @((New-Component 'A' -Packages 'nuget:X'), (New-Component 'B' -Packages 'nuget:X', 'pypi:y'))
        $problems = @(Test-ThirdPartyCatalog -Catalog $c)
        Assert-Contains $problems "Package 'nuget:X' is listed under both 'A' and 'B'"
        Assert-Contains $problems "'pypi:y', which does not start with"
        Assert-Contains $problems "Licence 'Apache-2.0' is not used"
    }

    Write-Host 'Rendering'

    Test-Case 'renders components sorted by name, short licences inline and long ones once at the end' {
        $c = New-Catalog @(
            (New-Component 'zeta' -Packages 'nuget:Z'),
            (New-Component 'Alpha' 'Apache-2.0' -Packages 'nuget:A'),
            (New-Component 'beta' 'Apache-2.0' -Packages 'nuget:B'))
        $text = ConvertTo-ThirdPartyNotice -Catalog $c
        Assert-True ($text.StartsWith("Notices header`nsecond line`n")) 'header first'
        Assert-True (-not $text.Contains("`r")) 'LF line endings only'
        $a = $text.IndexOf("`nAlpha`n"); $b = $text.IndexOf("`nbeta`n"); $z = $text.IndexOf("`nzeta`n")
        Assert-True ($a -gt 0 -and $a -lt $b -and $b -lt $z) "components sorted case-insensitively ($a, $b, $z)"
        Assert-True ($text.Contains("Copyright (c) zeta authors`n`nMIT text`nline two`n")) 'MIT text under its copyright notice, newlines normalised'
        Assert-Equal 1 ([regex]::Matches($text, 'APACHE TEXT').Count) 'Apache text count'
        Assert-True ($text.IndexOf('APACHE TEXT') -gt $z) 'Apache text after the components'
        Assert-True ($text.Contains('The full text of the Apache License 2.0 is at the end of this file.')) 'pointer to the appendix'
    }

    Test-Case 'renders a note under the licence line' {
        $comp = New-Component 'A' -Packages 'nuget:A'
        $comp.note = "First line`nsecond line"
        $text = ConvertTo-ThirdPartyNotice -Catalog (New-Catalog @($comp) @(@{ id = 'MIT'; name = 'MIT License'; file = 'MIT.txt'; perComponent = $true; text = 'M' }))
        Assert-True ($text.Contains("License: MIT License`n`nFirst line`nsecond line`n`nCopyright (c) A authors")) 'note placement'
    }

    Test-Case 'Test-ThirdPartyNoticeFile accepts a CRLF copy and reports a stale one' {
        $c = New-Catalog @((New-Component 'A' -Packages 'nuget:A'), (New-Component 'B' 'Apache-2.0' -Packages 'nuget:B'))
        $file = Join-Path $script:temp 'NOTICES.txt'
        [IO.File]::WriteAllText($file, (ConvertTo-ThirdPartyNotice -Catalog $c).Replace("`n", "`r`n"))
        Assert-Empty (Test-ThirdPartyNoticeFile -Catalog $c -Path $file)
        [IO.File]::WriteAllText($file, 'old')
        Assert-Contains @(Test-ThirdPartyNoticeFile -Catalog $c -Path $file) 'is not what components.json renders'
        Assert-Contains @(Test-ThirdPartyNoticeFile -Catalog $c -Path (Join-Path $script:temp 'missing.txt')) 'does not exist'
    }

    Write-Host 'Matching'

    $matchCatalog = New-Catalog @(
        (New-Component '.NET' -Packages 'nuget:System.*', 'nuget:Microsoft.NETCore.App.Runtime' -Files 'System.*.dll'),
        (New-Component 'Abstractions' -Packages 'nuget:System.IO.Abstractions' -Files 'System.IO.Abstractions.dll'),
        (New-Component 'Gherkin' -Packages 'nuget:Gherkin', 'maven:io.cucumber:gherkin' -Files 'Gherkin.dll', 'gherkin-*.jar'),
        (New-Component 'Telemetry' -Packages 'npm:@vscode/extension-telemetry'))

    Test-Case 'an exact package id or file name wins over a wildcard' {
        Assert-Equal 'Abstractions' (Find-ThirdPartyComponent -Catalog $matchCatalog -Package 'nuget:System.IO.Abstractions').Name 'package match'
        Assert-Equal '.NET' (Find-ThirdPartyComponent -Catalog $matchCatalog -Package 'nuget:System.Text.Json').Name 'wildcard package match'
        Assert-Equal 'Abstractions' (Find-ThirdPartyComponent -Catalog $matchCatalog -FileName 'System.IO.Abstractions.dll').Name 'file match'
        Assert-Equal 'Gherkin' (Find-ThirdPartyComponent -Catalog $matchCatalog -FileName 'gherkin-43.0.0.jar').Name 'jar match'
        Assert-Equal $null (Find-ThirdPartyComponent -Catalog $matchCatalog -Package 'nuget:Other' -FileName 'Other.dll') 'no match'
    }

    Write-Host 'Package report'

    Test-Case 'attributes binaries through deps.json, file patterns and satellite folders; skips own files' {
        $deps = New-DepsJson @{
            'Gherkin/39.1.0'                                     = @{ type = 'package'; runtime = @('lib/netstandard2.0/Gherkin.dll'); resources = @('de/Gherkin.resources.dll') }
            'Reqnroll.Server/1.0.0'                              = @{ type = 'project'; runtime = @('Reqnroll.Server.dll') }
            'runtimepack.Microsoft.NETCore.App.Runtime.win-x64/10.0.0' = @{ type = 'runtimepack'; native = @('coreclr.dll') }
            'Mystery/1.0.0'                                      = @{ type = 'package'; runtime = @('lib/net8.0/Renamed.dll') }
        }
        $zip = New-Zip @{
            'server/app.deps.json'                    = $deps
            'server/Gherkin.dll'                      = ''
            'server/de/Gherkin.resources.dll'         = ''
            'server/coreclr.dll'                      = ''
            'server/Reqnroll.Server.dll'              = ''
            'server/Renamed.dll'                      = ''
            'server/Connectors/net462/System.Memory.dll' = ''
            'server/Connectors/net462/Unknown.dll'    = ''
            'lib/gherkin-43.0.0.jar'                  = ''
            'lib/readme.txt'                          = ''
            'Reqnroll.Extension.dll'                  = ''
        }
        $report = Get-Report $matchCatalog $zip
        Assert-Equal 'Gherkin' $report['server/Gherkin.dll'] 'deps.json package'
        Assert-Equal 'Gherkin' $report['server/de/Gherkin.resources.dll'] 'satellite assembly'
        Assert-Equal '.NET' $report['server/coreclr.dll'] 'runtime pack'
        Assert-Equal '.NET' $report['server/Connectors/net462/System.Memory.dll'] 'file pattern without deps.json'
        Assert-Equal 'Gherkin' $report['lib/gherkin-43.0.0.jar'] 'jar'
        Assert-Equal '(none)' $report['server/Renamed.dll'] 'deps.json package without a component'
        Assert-Equal '(none)' $report['server/Connectors/net462/Unknown.dll'] 'unknown file'
        Assert-True (-not $report.ContainsKey('server/Reqnroll.Server.dll')) 'project reference skipped'
        Assert-True (-not $report.ContainsKey('Reqnroll.Extension.dll')) 'own file skipped'
        Assert-True (-not $report.ContainsKey('lib/readme.txt')) 'non-binary skipped'
    }

    Test-Case 'uses a deps.json in a folder above the binary, as for runtimes/<rid>/lib assets' {
        $deps = New-DepsJson @{ 'Gherkin/39.1.0' = @{ type = 'package'; runtime = @('runtimes/win/lib/net8.0/Native.Helper.dll') } }
        $zip = New-Zip @{
            'connector/app.deps.json'                                 = $deps
            'connector/runtimes/win/lib/net8.0/Native.Helper.dll'     = ''
        }
        Assert-Equal 'Gherkin' (Get-Report $matchCatalog $zip)['connector/runtimes/win/lib/net8.0/Native.Helper.dll'] 'ancestor deps.json'
    }

    Write-Host 'Package check'

    $noticesFile = Join-Path $script:temp 'committed.txt'
    [IO.File]::WriteAllText($noticesFile, "line one`nline two`n")

    Test-Case 'a package with the notices file and only covered binaries passes, whatever its line endings' {
        $zip = New-Zip @{ 'ext/NOTICES.txt' = "line one`r`nline two`r`n"; 'ext/Gherkin.dll' = '' }
        Assert-Empty (Test-ThirdPartyPackage -Catalog $matchCatalog -Path $zip -NoticesEntry 'ext/NOTICES.txt' -NoticesPath $noticesFile)
    }

    Test-Case 'reports a missing notices file, a changed one and an uncovered binary' {
        $zip = New-Zip @{ 'ext/Other.dll' = '' }
        $problems = @(Test-ThirdPartyPackage -Catalog $matchCatalog -Path $zip -NoticesEntry 'ext/NOTICES.txt' -NoticesPath $noticesFile)
        Assert-Contains $problems 'The package has no ext/NOTICES.txt.'
        Assert-Contains $problems 'ext/Other.dll is not covered'
        $zip = New-Zip @{ 'ext/NOTICES.txt' = 'something else' }
        Assert-Contains @(Test-ThirdPartyPackage -Catalog $matchCatalog -Path $zip -NoticesEntry 'ext/NOTICES.txt' -NoticesPath $noticesFile) 'differs from'
    }

    Test-Case 'reports bundled npm packages without a component, ignoring dev dependencies' {
        $lock = Join-Path $script:temp 'package-lock.json'
        [IO.File]::WriteAllText($lock, (@{
                    packages = @{
                        ''                                          = @{ name = 'root' }
                        'node_modules/@vscode/extension-telemetry'  = @{ version = '1.0.0' }
                        'node_modules/a/node_modules/left-pad'      = @{ version = '1.0.0' }
                        'node_modules/typescript'                   = @{ version = '6.0.0'; dev = $true }
                        'node_modules/fsevents'                     = @{ version = '2.0.0'; devOptional = $true }
                    }
                } | ConvertTo-Json -Depth 4))
        Assert-Equal '@vscode/extension-telemetry|left-pad' ((Get-NpmProductionPackage -LockPath $lock) -join '|') 'production packages'
        $zip = New-Zip @{ 'ext/NOTICES.txt' = "line one`nline two`n" }
        $problems = @(Test-ThirdPartyPackage -Catalog $matchCatalog -Path $zip -NoticesEntry 'ext/NOTICES.txt' -NoticesPath $noticesFile -NpmLockPath $lock)
        Assert-Equal 1 $problems.Count 'problem count'
        Assert-Contains $problems 'npm package left-pad'
    }

    Write-Host 'Repository catalog'

    Test-Case 'components.json is valid and THIRD-PARTY-NOTICES.txt is up to date' {
        $catalog = Read-ThirdPartyCatalog -Path (Join-Path $PSScriptRoot 'components.json')
        Assert-Empty (Test-ThirdPartyCatalog -Catalog $catalog)
        Assert-Empty (Test-ThirdPartyNoticeFile -Catalog $catalog -Path (Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'THIRD-PARTY-NOTICES.txt'))
    }
}
finally {
    Remove-Item -LiteralPath $script:temp -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "$($script:count - $script:failures)/$($script:count) passed."
if ($script:failures -gt 0) { exit 1 }
