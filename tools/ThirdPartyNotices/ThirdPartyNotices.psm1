<#
.SYNOPSIS
    Renders THIRD-PARTY-NOTICES.txt from components.json, and checks a built package against it.

.DESCRIPTION
    components.json lists every third-party component the Visual Studio, VS Code and Rider packages
    ship: its licence, its copyright notice, and how to recognise it in a package (NuGet package ids,
    npm package names, Maven coordinates and file-name patterns). ConvertTo-ThirdPartyNotice renders
    the notices file from it; Test-ThirdPartyPackage reads a built .vsix or plugin .zip and reports
    every third-party binary in it that no component covers, so a new dependency cannot ship without
    a notice.

    Works in Windows PowerShell 5.1 and in PowerShell 7.
#>

Set-StrictMode -Version 3.0

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$script:Rule = '-' * 79

# Extensions of the files that carry third-party code. Extensionless native executables (createdump on
# Linux and macOS) are covered by the deps.json of the self-contained server, which lists them.
$script:BinaryExtensions = @('.dll', '.exe', '.so', '.dylib', '.jar')

function Read-ThirdPartyCatalog {
    <#
    .SYNOPSIS
        Reads components.json and the licence texts in the licenses folder next to it.
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)] [string] $Path)

    $json = [IO.File]::ReadAllText($Path) | ConvertFrom-Json
    $licenseDir = Join-Path (Split-Path -Parent $Path) 'licenses'
    $licenses = @{}
    foreach ($license in @($json.licenses)) {
        $file = Join-Path $licenseDir $license.file
        if (-not (Test-Path -LiteralPath $file)) { throw "Licence text '$($license.file)' for $($license.id) is missing from $licenseDir." }
        $licenses[$license.id] = [pscustomobject]@{
            Id      = $license.id
            Name    = $license.name
            # Short permissive licences are printed under each component, with its copyright notice;
            # long ones once at the end of the file.
            PerComponent = [bool] $license.perComponent
            Text    = (ConvertTo-UnixNewline ([IO.File]::ReadAllText($file))).TrimEnd()
        }
    }

    $components = foreach ($c in @($json.components)) {
        [pscustomobject]@{
            Name      = $c.name
            Url       = $c.url
            License   = $c.license
            Copyright = @($c.copyright)
            Packages  = @(Get-OptionalArray $c 'packages')
            Files     = @(Get-OptionalArray $c 'files')
            Note      = Get-OptionalValue $c 'note'
        }
    }

    [pscustomobject]@{
        Header     = @($json.header) -join "`n"
        OwnFiles   = @($json.ownFiles)
        Licenses   = $licenses
        Components = @($components)
    }
}

function Get-OptionalArray($Object, [string] $Name) {
    $p = $Object.PSObject.Properties[$Name]
    if ($p -and $null -ne $p.Value) { @($p.Value) } else { @() }
}

function Get-OptionalValue($Object, [string] $Name) {
    $p = $Object.PSObject.Properties[$Name]
    if ($p) { $p.Value } else { $null }
}

function ConvertTo-UnixNewline([string] $Text) { $Text.Replace("`r`n", "`n").Replace("`r", "`n") }

function Test-ThirdPartyCatalog {
    <#
    .SYNOPSIS
        Returns the problems in a catalog: missing fields, unknown licences, duplicate names or package ids.
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Catalog)

    $names = @{}
    $packages = @{}
    foreach ($c in $Catalog.Components) {
        if (-not $c.Name) { "A component has no name."; continue }
        if ($names.ContainsKey($c.Name)) { "Component '$($c.Name)' is listed twice." }
        $names[$c.Name] = $true
        if (-not $c.Url) { "Component '$($c.Name)' has no url." }
        if (-not $Catalog.Licenses.ContainsKey([string] $c.License)) { "Component '$($c.Name)' uses licence '$($c.License)', which has no entry in 'licenses'." }
        if ($c.Copyright.Count -eq 0 -or -not $c.Copyright[0]) { "Component '$($c.Name)' has no copyright notice." }
        if ($c.Packages.Count -eq 0 -and $c.Files.Count -eq 0) { "Component '$($c.Name)' has neither packages nor files, so no package can match it." }
        foreach ($p in $c.Packages) {
            if ($p -notmatch '^(nuget|npm|maven):.+') { "Component '$($c.Name)' has package '$p', which does not start with nuget:, npm: or maven:." }
            if ($packages.ContainsKey($p)) { "Package '$p' is listed under both '$($packages[$p])' and '$($c.Name)'." }
            $packages[$p] = $c.Name
        }
    }
    foreach ($id in $Catalog.Licenses.Keys) {
        if (-not @($Catalog.Components | Where-Object { $_.License -eq $id })) { "Licence '$id' is not used by any component." }
    }
}

function Get-OrdinalSorted([object[]] $Items) {
    # Sort-Object compares with the current culture, which orders names such as ts-utils and tslib
    # differently in Windows PowerShell 5.1 and PowerShell 7; the file must not depend on the shell.
    # Array.Sort(keys, items) would leave the items unsorted: PowerShell passes a copy of an object[] to
    # the generic overload. So sort "name<NUL>index" keys alone and pick the items by index.
    $array = @($Items)
    $keys = [string[]] @(for ($i = 0; $i -lt $array.Count; $i++) { '{0}{1}{2:D6}' -f $array[$i].Name, [char] 0, $i })
    [Array]::Sort($keys, [StringComparer]::OrdinalIgnoreCase)
    , @($keys | ForEach-Object { $array[[int] $_.Substring($_.Length - 6)] })
}

function ConvertTo-ThirdPartyNotice {
    <#
    .SYNOPSIS
        Renders the text of THIRD-PARTY-NOTICES.txt, with LF line endings.
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)] $Catalog)

    $sb = New-Object System.Text.StringBuilder
    [void] $sb.Append($Catalog.Header.TrimEnd()).Append("`n")

    $sorted = Get-OrdinalSorted $Catalog.Components
    foreach ($c in $sorted) {
        $license = $Catalog.Licenses[$c.License]
        [void] $sb.Append("`n").Append($script:Rule).Append("`n`n")
        [void] $sb.Append($c.Name).Append("`n")
        [void] $sb.Append($c.Url).Append("`n")
        [void] $sb.Append('License: ').Append($license.Name).Append("`n")
        if ($c.Note) { [void] $sb.Append("`n").Append($c.Note.TrimEnd()).Append("`n") }
        [void] $sb.Append("`n")
        foreach ($line in $c.Copyright) { [void] $sb.Append($line).Append("`n") }
        if ($license.PerComponent) {
            [void] $sb.Append("`n").Append($license.Text).Append("`n")
        }
        else {
            [void] $sb.Append("`n").Append("The full text of the $($license.Name) is at the end of this file.").Append("`n")
        }
    }

    $appendix = Get-OrdinalSorted @($Catalog.Licenses.Values | Where-Object { -not $_.PerComponent -and ($sorted.License -contains $_.Id) })
    foreach ($license in $appendix) {
        [void] $sb.Append("`n").Append($script:Rule).Append("`n`n")
        [void] $sb.Append($license.Name).Append("`n`n")
        [void] $sb.Append($license.Text).Append("`n")
    }
    $sb.ToString()
}

function Test-ThirdPartyNoticeFile {
    <#
    .SYNOPSIS
        Returns a problem when the notices file is not what the catalog renders.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] $Catalog,
        [Parameter(Mandatory)] [string] $Path
    )
    if (-not (Test-Path -LiteralPath $Path)) { return "$Path does not exist." }
    $expected = ConvertTo-ThirdPartyNotice -Catalog $Catalog
    $actual = ConvertTo-UnixNewline ([IO.File]::ReadAllText($Path))
    if ($actual -cne $expected) {
        "$Path is not what components.json renders. Run ./tools/ThirdPartyNotices.ps1 Build and commit the result."
    }
}

function Test-WildcardMatch([string] $Value, [string] $Pattern) {
    # -like treats [ ] as character classes; package ids and file names never contain them.
    $Value -like $Pattern
}

function Find-ThirdPartyComponent {
    <#
    .SYNOPSIS
        Returns the component that covers a package id (nuget:Id, npm:name, maven:group:artifact) or a
        file name, or $null. An exact match wins over a wildcard one, so that, for example,
        System.IO.Abstractions is not taken for part of .NET by the System.* pattern.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] $Catalog,
        [string] $Package,
        [string] $FileName
    )
    if ($Package) {
        foreach ($c in $Catalog.Components) { foreach ($p in $c.Packages) { if ($p -notmatch '[*?]' -and $p -eq $Package) { return $c } } }
        foreach ($c in $Catalog.Components) { foreach ($p in $c.Packages) { if ($p -match '[*?]' -and (Test-WildcardMatch $Package $p)) { return $c } } }
    }
    if ($FileName) {
        foreach ($c in $Catalog.Components) { foreach ($f in $c.Files) { if ($f -notmatch '[*?]' -and $f -eq $FileName) { return $c } } }
        foreach ($c in $Catalog.Components) { foreach ($f in $c.Files) { if ($f -match '[*?]' -and (Test-WildcardMatch $FileName $f)) { return $c } } }
    }
    $null
}

function Get-ZipEntryText([IO.Compression.ZipArchiveEntry] $Entry) {
    $reader = New-Object IO.StreamReader($Entry.Open())
    try { $reader.ReadToEnd() } finally { $reader.Dispose() }
}

function Read-DepsJson([string] $Text) {
    <#
    .SYNOPSIS
        Maps each file a .NET deps.json lists to the library that brings it, as
        @{ 'gherkin.dll' = @{ Type = 'package'; Id = 'Gherkin' } }. Keys are lower-case file names.
    #>
    $deps = $Text | ConvertFrom-Json
    $libraries = @{}
    foreach ($p in $deps.libraries.PSObject.Properties) {
        $id = $p.Name.Substring(0, $p.Name.LastIndexOf('/'))
        $libraries[$p.Name] = [pscustomobject]@{ Type = $p.Value.type; Id = $id }
    }
    $files = @{}
    foreach ($target in $deps.targets.PSObject.Properties) {
        foreach ($lib in $target.Value.PSObject.Properties) {
            $library = $libraries[$lib.Name]
            if (-not $library) { continue }
            foreach ($group in 'runtime', 'native', 'resources', 'runtimeTargets') {
                $g = $lib.Value.PSObject.Properties[$group]
                if (-not $g) { continue }
                foreach ($asset in $g.Value.PSObject.Properties) {
                    $name = ($asset.Name -split '/')[-1].ToLowerInvariant()
                    if (-not $files.ContainsKey($name)) { $files[$name] = $library }
                }
            }
        }
    }
    $files
}

function Test-OwnFile([string] $FileName, [string[]] $Patterns) {
    foreach ($p in $Patterns) { if (Test-WildcardMatch $FileName $p) { return $true } }
    $false
}

function Get-ThirdPartyPackageReport {
    <#
    .SYNOPSIS
        Reads a built .vsix or plugin .zip and returns one row per third-party binary in it, with the
        component that covers it (Component is $null when none does).

    .DESCRIPTION
        A binary is attributed, in this order:
          1. to this repository, when its name matches one of the catalog's ownFiles patterns;
          2. through a deps.json in the same folder, to the NuGet package or .NET runtime pack that
             brings it (the self-contained LSP server and the .NET connectors have one);
          3. by its file name to a component's files patterns (.NET Framework outputs, such as the
             Visual Studio extension and the net462 connector, have no deps.json; Rider's jars).
        Satellite resource assemblies (de/X.resources.dll) are attributed like X.dll.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] $Catalog,
        [Parameter(Mandatory)] [string] $Path
    )

    $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $Path).ProviderPath)
    try {
        $entries = @($zip.Entries | Where-Object { $_.FullName -notmatch '/$' })
        $depsByFolder = @{}
        foreach ($e in $entries | Where-Object { $_.Name -like '*.deps.json' }) {
            $folder = Split-EntryFolder $e.FullName
            if (-not $depsByFolder.ContainsKey($folder)) { $depsByFolder[$folder] = @() }
            $depsByFolder[$folder] += , (Read-DepsJson (Get-ZipEntryText $e))
        }

        foreach ($e in $entries) {
            $ext = [IO.Path]::GetExtension($e.Name).ToLowerInvariant()
            if ($script:BinaryExtensions -notcontains $ext) { continue }
            $name = $e.Name
            if (Test-OwnFile $name $Catalog.OwnFiles) { continue }

            $folder = Split-EntryFolder $e.FullName
            $lookupName = $name
            if ($name -like '*.resources.dll') {
                # A satellite assembly is matched by file name like the assembly it localises.
                $lookupName = $name.Substring(0, $name.Length - '.resources.dll'.Length) + '.dll'
            }
            if (Test-OwnFile $lookupName $Catalog.OwnFiles) { continue }

            $component = $null
            $via = $null
            # The deps.json that lists a file can sit above it: satellites are in a culture folder, and
            # framework-dependent outputs put RID-specific assets under runtimes/<rid>/lib/<tfm>/.
            $candidates = New-Object System.Collections.Generic.List[string]
            for ($f = $folder; $true; $f = Split-EntryFolder $f) {
                $candidates.Add($f)
                if ($f -eq '') { break }
            }
            foreach ($candidate in $candidates) {
                if (-not $depsByFolder.ContainsKey($candidate)) { continue }
                foreach ($map in $depsByFolder[$candidate]) {
                    $library = $map[$name.ToLowerInvariant()]
                    if (-not $library) { continue }
                    switch ($library.Type) {
                        'project' { $via = 'project' }
                        'package' { $via = "nuget:$($library.Id)" }
                        'runtimepack' {
                            # runtimepack.Microsoft.NETCore.App.Runtime.win-x64 -> nuget:Microsoft.NETCore.App.Runtime
                            $pack = $library.Id -replace '^runtimepack\.', '' -replace '\.(win|linux|osx|linux-musl|freebsd)-[a-z0-9]+$', ''
                            $via = "nuget:$pack"
                        }
                        default { $via = "$($library.Type):$($library.Id)" }
                    }
                    break
                }
                if ($via) { break }
            }
            if ($via -eq 'project') { continue }
            if ($via) { $component = Find-ThirdPartyComponent -Catalog $Catalog -Package $via }
            if (-not $component) { $component = Find-ThirdPartyComponent -Catalog $Catalog -FileName $lookupName }

            [pscustomobject]@{
                Entry     = $e.FullName
                Package   = $via
                Component = $component
            }
        }
    }
    finally { $zip.Dispose() }
}

function Split-EntryFolder([string] $EntryPath) {
    $i = $EntryPath.LastIndexOf('/')
    if ($i -lt 0) { '' } else { $EntryPath.Substring(0, $i) }
}

function Get-NpmProductionPackage {
    <#
    .SYNOPSIS
        Returns the names of the packages a package-lock.json installs for production (not dev), which
        esbuild bundles into the VS Code extension.
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)] [string] $LockPath)

    # The lock keys the root package by the empty string, which ConvertFrom-Json accepts only as a
    # hashtable (PowerShell 6 and later); Windows PowerShell 5.1 has no -AsHashtable, so it uses the
    # .NET Framework serializer instead. Both give dictionaries indexed by key.
    $text = [IO.File]::ReadAllText($LockPath)
    if ($PSVersionTable.PSVersion.Major -ge 6) {
        $lock = $text | ConvertFrom-Json -AsHashtable
    }
    else {
        Add-Type -AssemblyName System.Web.Extensions
        $serializer = New-Object System.Web.Script.Serialization.JavaScriptSerializer
        $serializer.MaxJsonLength = [int]::MaxValue
        $lock = $serializer.DeserializeObject($text)
    }
    $packages = $lock['packages']
    $names = foreach ($key in @($packages.Keys)) {
        $i = $key.LastIndexOf('node_modules/')
        if ($i -lt 0) { continue }
        $v = $packages[$key]
        if ($v.ContainsKey('dev') -and $v['dev']) { continue }
        if ($v.ContainsKey('devOptional') -and $v['devOptional']) { continue }
        $key.Substring($i + 'node_modules/'.Length)
    }
    @($names | Sort-Object -Unique)
}

function Test-ThirdPartyPackage {
    <#
    .SYNOPSIS
        Returns the problems in a built package: no notices file, a notices file that differs from the
        committed one, third-party binaries no component covers, and (with -NpmLockPath) bundled npm
        packages no component covers.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] $Catalog,
        [Parameter(Mandatory)] [string] $Path,
        [Parameter(Mandatory)] [string] $NoticesEntry,
        [Parameter(Mandatory)] [string] $NoticesPath,
        [string] $NpmLockPath
    )

    $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $Path).ProviderPath)
    try {
        $entry = $zip.GetEntry($NoticesEntry)
        if (-not $entry) { "The package has no $NoticesEntry." }
        else {
            $committed = ConvertTo-UnixNewline ([IO.File]::ReadAllText($NoticesPath))
            if ((ConvertTo-UnixNewline (Get-ZipEntryText $entry)) -cne $committed) { "$NoticesEntry in the package differs from $NoticesPath." }
        }
    }
    finally { $zip.Dispose() }

    foreach ($row in Get-ThirdPartyPackageReport -Catalog $Catalog -Path $Path) {
        if ($row.Component) { continue }
        $what = if ($row.Package) { " (from $($row.Package))" } else { '' }
        "$($row.Entry)$what is not covered by any component in components.json."
    }

    if ($NpmLockPath) {
        foreach ($name in Get-NpmProductionPackage -LockPath $NpmLockPath) {
            if (-not (Find-ThirdPartyComponent -Catalog $Catalog -Package "npm:$name")) {
                "npm package $name (a production dependency in $NpmLockPath, bundled into the extension) is not covered by any component in components.json."
            }
        }
    }
}

Export-ModuleMember -Function Read-ThirdPartyCatalog, Test-ThirdPartyCatalog, ConvertTo-ThirdPartyNotice, Test-ThirdPartyNoticeFile,
    Find-ThirdPartyComponent, Read-DepsJson, Get-ThirdPartyPackageReport, Get-NpmProductionPackage, Test-ThirdPartyPackage
