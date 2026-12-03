# Reads, checks and exports CHANGELOG.md, which follows Keep a Changelog (https://keepachangelog.com)
# with two additions of this repository:
#
#   - every entry starts with the IDE it applies to:  - **VS Code:** ...
#     (**Visual Studio:**, **VS Code:**, **Rider:**, a comma-separated combination of those, or **All IDEs:**)
#   - every entry ends with its issue/PR numbers and contributors:  (#1332, #1333 by @alice, @bob)
#     (the numbers are optional, the contributors are not)
#
# Kept compatible with Windows PowerShell 5.1, because the Visual Studio build runs it there.

Set-StrictMode -Version 3.0

$script:RepositoryUrl = 'https://github.com/reqnroll/Reqnroll.IdeSupport'
$script:ChangeTypes = @('Added', 'Changed', 'Deprecated', 'Removed', 'Fixed', 'Security')
$script:IdeNames = [ordered]@{ VisualStudio = 'Visual Studio'; VSCode = 'VS Code'; Rider = 'Rider' }
$script:AllIdes = 'All IDEs'

$script:VersionHeadingPattern = '^## \[(?<version>[^\]]+)\](?<rest>.*)$'
$script:LinkDefinitionPattern = '^\[(?<label>[^\]]+)\]:\s*(?<url>\S+)\s*$'
$script:EntryPattern = '^- \*\*(?<scope>[^*]+):\*\* (?<text>.+?) \((?:(?<refs>#\d+(?:, #\d+)*) )?by (?<who>@[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?(?:, @[A-Za-z0-9](?:[A-Za-z0-9-]*[A-Za-z0-9])?)*)\)$'

function New-ChangelogProblem([int] $Line, [string] $Message) {
    [pscustomobject]@{ Line = $Line; Message = $Message }
}

function Read-ChangelogText([string] $Path) {
    [System.IO.File]::ReadAllText((Resolve-Path -LiteralPath $Path).ProviderPath, [System.Text.Encoding]::UTF8)
}

function Split-ChangelogScope([string] $Scope) {
    # Returns the IDE keys an entry's scope covers, or $null when the scope is not a valid one.
    if ($Scope -ceq $script:AllIdes) { return @($script:IdeNames.Keys) }
    $keys = @()
    foreach ($name in ($Scope -split ', ')) {
        $key = $null
        foreach ($k in $script:IdeNames.Keys) { if ($script:IdeNames[$k] -ceq $name) { $key = $k } }
        if ($null -eq $key -or $keys -contains $key) { return $null }
        $keys += $key
    }
    return $keys
}

function ConvertFrom-Changelog {
    <#
    .SYNOPSIS
    Parses changelog text into its versions, sections and entries, and lists what breaks the format.
    .OUTPUTS
    An object with Versions, LinkDefinitions and Problems. Problems is empty for a valid changelog.
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][AllowEmptyString()][string] $Text)

    $lines = $Text -split '\r?\n'
    $problems = New-Object System.Collections.Generic.List[object]
    $versions = New-Object System.Collections.Generic.List[object]
    $links = [ordered]@{}
    $version = $null
    $section = $null
    $inComment = $false

    if ($lines[0] -cne '# Changelog') {
        $problems.Add((New-ChangelogProblem 1 "The first line must be '# Changelog'."))
    }

    for ($i = 1; $i -lt $lines.Length; $i++) {
        $line = $lines[$i]
        $n = $i + 1

        if ($inComment) { if ($line -match '-->') { $inComment = $false }; continue }
        if ($line -match '^\s*<!--') { if ($line -notmatch '-->') { $inComment = $true }; continue }

        if ($line -match $script:LinkDefinitionPattern) {
            $label = $Matches['label']
            if ($links.Contains($label)) { $problems.Add((New-ChangelogProblem $n "The link [$label] is defined twice.")) }
            else { $links[$label] = [pscustomobject]@{ Url = $Matches['url']; Line = $n } }
            $version = $null; $section = $null
            continue
        }
        if ($links.Count -gt 0 -and $line.Trim() -ne '') {
            $problems.Add((New-ChangelogProblem $n 'Only link definitions may follow the link definitions at the end of the file.'))
            continue
        }

        if ($line -match $script:VersionHeadingPattern) {
            $name = $Matches['version']; $rest = $Matches['rest']; $date = $null
            if ($name -ceq 'Unreleased') {
                if ($rest -ne '') { $problems.Add((New-ChangelogProblem $n "'## [Unreleased]' takes no date or other text.")) }
                if ($versions.Count -gt 0) { $problems.Add((New-ChangelogProblem $n "'## [Unreleased]' must be the first version.")) }
            }
            elseif ($name -notmatch '^\d{4}\.\d+$') {
                $problems.Add((New-ChangelogProblem $n "Version '$name' must be <year>.<number>, for example 2026.3."))
            }
            elseif ($rest -notmatch '^ - (\d{4}-\d{2}-\d{2})$') {
                $problems.Add((New-ChangelogProblem $n "A released version heading must be '## [$name] - YYYY-MM-DD'."))
            }
            else { $date = $Matches[1] }
            foreach ($v in $versions) {
                if ($v.Name -ceq $name) { $problems.Add((New-ChangelogProblem $n "Version [$name] is listed twice.")) }
            }
            $version = [pscustomobject]@{
                Name = $name; Date = $date; Line = $n; Heading = $line
                Intro = New-Object System.Collections.Generic.List[string]
                Sections = New-Object System.Collections.Generic.List[object]
            }
            $versions.Add($version)
            $section = $null
            continue
        }

        if ($line -match '^### (.*)$') {
            $type = $Matches[1]
            if ($null -eq $version) { $problems.Add((New-ChangelogProblem $n 'A section must be inside a version.')); continue }
            if ($script:ChangeTypes -cnotcontains $type) {
                $problems.Add((New-ChangelogProblem $n "'$type' is not a Keep a Changelog section. Use one of: $($script:ChangeTypes -join ', ')."))
            }
            foreach ($s in $version.Sections) {
                if ($s.Type -ceq $type) { $problems.Add((New-ChangelogProblem $n "Version [$($version.Name)] has two '$type' sections.")) }
            }
            $section = [pscustomobject]@{ Type = $type; Line = $n; Entries = New-Object System.Collections.Generic.List[object] }
            $version.Sections.Add($section)
            continue
        }

        if ($line -match '^#') {
            $problems.Add((New-ChangelogProblem $n "Unexpected heading. Versions are '## [x]' and sections are '### Added' and the like."))
            continue
        }

        if ($line -match '^\s*[-*+] ') {
            if ($null -eq $section) { $problems.Add((New-ChangelogProblem $n "An entry must be under a section such as '### Fixed'.")); continue }
            if ($line -notmatch $script:EntryPattern) {
                $problems.Add((New-ChangelogProblem $n "An entry must be one line: '- **<IDE>:** What changed for the user. (#123 by @handle)'."))
                continue
            }
            $scope = $Matches['scope']
            $ides = Split-ChangelogScope $scope
            if ($null -eq $ides) {
                $problems.Add((New-ChangelogProblem $n "'$scope' is not an IDE. Use 'All IDEs', or one or more of: $(@($script:IdeNames.Values) -join ', ')."))
                continue
            }
            $refs = @()
            if ($Matches['refs']) { $refs = @($Matches['refs'] -split ', ' | ForEach-Object { [int]$_.Substring(1) }) }
            $section.Entries.Add([pscustomobject]@{
                Line = $n; Scope = $scope; Ides = $ides; Text = $Matches['text']
                References = $refs; Contributors = @($Matches['who'] -split ', ' | ForEach-Object { $_.Substring(1) })
            })
            continue
        }

        if ($line.Trim() -eq '') { continue }

        if ($null -ne $section) {
            $problems.Add((New-ChangelogProblem $n 'Only entries may be in a section. Write each entry on one line starting with "- ".'))
        }
        elseif ($null -ne $version) { $version.Intro.Add($line) }
        # Text before the first version is the file's own introduction.
    }

    if ($inComment) { $problems.Add((New-ChangelogProblem $lines.Length 'An HTML comment is not closed.')) }

    if ($versions.Count -eq 0 -or $versions[0].Name -cne 'Unreleased') {
        $problems.Add((New-ChangelogProblem 1 "The changelog must have a '## [Unreleased]' section as its first version."))
    }

    $previous = $null
    foreach ($v in $versions) {
        if ($null -ne $v.Date) {
            if ($null -ne $previous -and [version]$v.Name -ge [version]$previous.Name) {
                $problems.Add((New-ChangelogProblem $v.Line "Version [$($v.Name)] must come after [$($previous.Name)]: newest first."))
            }
            $previous = $v
        }
        if (-not $links.Contains($v.Name)) {
            $problems.Add((New-ChangelogProblem $v.Line "Version [$($v.Name)] needs a link definition '[$($v.Name)]: <url>' at the end of the file."))
        }
        foreach ($s in $v.Sections) {
            if ($s.Entries.Count -eq 0) { $problems.Add((New-ChangelogProblem $s.Line "Section '$($s.Type)' of [$($v.Name)] is empty. Remove it.")) }
        }
    }
    foreach ($label in $links.Keys) {
        $isVersion = $false
        foreach ($v in $versions) { if ($v.Name -ceq $label) { $isVersion = $true } }
        if (-not $isVersion) { $problems.Add((New-ChangelogProblem $links[$label].Line "The link [$label] does not belong to a version.")) }
    }

    [pscustomobject]@{ Versions = $versions.ToArray(); LinkDefinitions = $links; Problems = $problems.ToArray() }
}

function Test-Changelog {
    <#
    .SYNOPSIS
    Checks a changelog file against the format and returns its problems (none when it is valid).
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $Path)
    (ConvertFrom-Changelog -Text (Read-ChangelogText $Path)).Problems
}

function Format-ChangelogReferences([int[]] $References) {
    ($References | ForEach-Object { "[#$_]($script:RepositoryUrl/issues/$_)" }) -join ', '
}

function Export-Changelog {
    <#
    .SYNOPSIS
    Writes release notes from the changelog as Markdown: for one IDE or all, and for one version or all.
    .DESCRIPTION
    Entries for other IDEs are left out and, for a single IDE, the IDE prefix is dropped. Issue numbers
    become links, and each version ends with the contributors of its entries in alphabetical order.
    A section left with no entries is dropped; a version left with none says so.
    .PARAMETER Ide
    VisualStudio, VSCode or Rider. Leave it out to keep the entries of every IDE, with their prefixes.
    .PARAMETER Version
    A version such as 2026.3, Unreleased, or Latest: [Unreleased] when it has entries, otherwise the newest
    release. Leave it out for every version.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $Path,
        [ValidateSet('VisualStudio', 'VSCode', 'Rider')][string] $Ide,
        [string] $Version
    )

    $changelog = ConvertFrom-Changelog -Text (Read-ChangelogText $Path)
    if ($changelog.Problems.Count -gt 0) {
        $first = $changelog.Problems[0]
        throw "$Path is not a valid changelog ($($changelog.Problems.Count) problem(s)); line $($first.Line): $($first.Message) Run tools/Changelog.ps1 Test for the full list."
    }

    $versions = $changelog.Versions
    if ($Version -ceq 'Latest') {
        # [Unreleased] when it has entries, otherwise the newest release: what a build of the current
        # source ships, before and after a release moves the entries out of [Unreleased].
        $versions = @($versions | Where-Object { $_.Sections.Count -gt 0 -or $_.Intro.Count -gt 0 } | Select-Object -First 1)
        if ($versions.Count -eq 0) { throw "$Path has no version with entries." }
    }
    elseif ($Version) {
        $versions = @($versions | Where-Object { $_.Name -ceq $Version })
        if ($versions.Count -eq 0) { throw "$Path has no version [$Version]." }
    }

    $out = New-Object System.Text.StringBuilder
    $title = '# Changelog'
    if ($Ide) { $title = "# Changelog for $($script:IdeNames[$Ide])" }
    [void]$out.AppendLine($title)

    foreach ($v in $versions) {
        [void]$out.AppendLine().AppendLine($v.Heading)
        if ($v.Intro.Count -gt 0) { [void]$out.AppendLine(); foreach ($l in $v.Intro) { [void]$out.AppendLine($l) } }

        $contributors = [System.Collections.Generic.SortedSet[string]]::new([System.StringComparer]::OrdinalIgnoreCase)
        $written = 0
        foreach ($s in $v.Sections) {
            $entries = @($s.Entries | Where-Object { -not $Ide -or $_.Ides -contains $Ide })
            if ($entries.Count -eq 0) { continue }
            [void]$out.AppendLine().AppendLine("### $($s.Type)").AppendLine()
            foreach ($e in $entries) {
                $line = '- '
                if (-not $Ide) { $line += "**$($e.Scope):** " }
                $line += $e.Text
                if ($e.References.Count -gt 0) { $line += " ($(Format-ChangelogReferences $e.References))" }
                [void]$out.AppendLine($line)
                foreach ($c in $e.Contributors) { [void]$contributors.Add($c) }
                $written++
            }
        }
        if ($written -eq 0 -and $v.Intro.Count -eq 0) {
            $what = 'No changes'
            if ($Ide) { $what = "No changes for $($script:IdeNames[$Ide])" }
            [void]$out.AppendLine().AppendLine("$what in this version.")
        }
        if ($contributors.Count -gt 0) {
            $names = ($contributors | ForEach-Object { "[@$_](https://github.com/$_)" }) -join ', '
            [void]$out.AppendLine().AppendLine("*Contributors of this release (in alphabetical order):* $names")
        }
    }

    [void]$out.AppendLine()
    foreach ($v in $versions) { [void]$out.AppendLine("[$($v.Name)]: $($changelog.LinkDefinitions[$v.Name].Url)") }
    $out.ToString()
}

function Update-ChangelogForRelease {
    <#
    .SYNOPSIS
    Rolls the changelog for a release: [Unreleased] becomes [<Version>] - <Date>, under a new empty [Unreleased].
    .DESCRIPTION
    The [Unreleased] link must compare the previous release tag with HEAD (".../compare/<previous tag>...HEAD").
    It is rewritten to compare <Tag> with HEAD, and [<Version>] gets a link comparing the previous tag with <Tag>.
    Fails, changing nothing, when the changelog breaks the format, when [Unreleased] has no entries, when
    [<Version>] is already listed, or when the result would break the format (for example, a version that is
    not newer than the last release).
    .PARAMETER Text
    The changelog text.
    .PARAMETER Version
    The release's <year>.<number> version, such as 2026.3.
    .PARAMETER Tag
    The release's git tag: v<Version>.<build number>, such as v2026.3.1910.
    .PARAMETER Date
    The release date, YYYY-MM-DD.
    .OUTPUTS
    The rolled changelog text, with the line endings of the input.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $Text,
        [Parameter(Mandatory)][string] $Version,
        [Parameter(Mandatory)][string] $Tag,
        [Parameter(Mandatory)][string] $Date
    )

    if ($Version -notmatch '^\d{4}\.\d+$') { throw "Version '$Version' must be <year>.<number>, for example 2026.3." }
    if ($Tag -notmatch ('^v' + [regex]::Escape($Version) + '\.\d+$')) { throw "Tag '$Tag' must be v$Version.<build number>." }
    if ($Date -notmatch '^\d{4}-\d{2}-\d{2}$') { throw "Date '$Date' must be YYYY-MM-DD." }

    $changelog = ConvertFrom-Changelog -Text $Text
    if ($changelog.Problems.Count -gt 0) {
        $first = $changelog.Problems[0]
        throw "The changelog is not valid ($($changelog.Problems.Count) problem(s)); line $($first.Line): $($first.Message) Run tools/Changelog.ps1 Test for the full list."
    }
    foreach ($v in $changelog.Versions) {
        if ($v.Name -ceq $Version) { throw "Version [$Version] is already in the changelog." }
    }
    $unreleased = $changelog.Versions[0]
    if ($unreleased.Sections.Count -eq 0 -and $unreleased.Intro.Count -eq 0) {
        throw '[Unreleased] has no entries: there is nothing to release.'
    }
    $link = $changelog.LinkDefinitions['Unreleased']
    if ($link.Url -notmatch '^(?<base>.+)/compare/(?<previous>[^/]+)\.\.\.HEAD$') {
        throw "The [Unreleased] link must compare the previous release tag with HEAD (<repository>/compare/<tag>...HEAD), but is '$($link.Url)'."
    }
    $base = $Matches['base']; $previous = $Matches['previous']

    $newline = "`n"
    if ($Text.Contains("`r`n")) { $newline = "`r`n" }
    $lines = New-Object System.Collections.Generic.List[string]
    $lines.AddRange([string[]]($Text -split '\r?\n'))
    # Line numbers are 1-based. The link comes after the heading, so change it first: the heading's index stays put.
    $lines[$link.Line - 1] = "[Unreleased]: $base/compare/$Tag...HEAD"
    $lines.Insert($link.Line, "[$Version]: $base/compare/$previous...$Tag")
    $lines.Insert($unreleased.Line, "## [$Version] - $Date")
    $lines.Insert($unreleased.Line, '')

    $result = $lines -join $newline
    $problems = @((ConvertFrom-Changelog -Text $result).Problems)
    if ($problems.Count -gt 0) {
        throw "The rolled changelog would not be valid; line $($problems[0].Line): $($problems[0].Message)"
    }
    $result
}

Export-ModuleMember -Function ConvertFrom-Changelog, Test-Changelog, Export-Changelog, Update-ChangelogForRelease
