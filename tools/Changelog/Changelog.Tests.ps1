<#
.SYNOPSIS
    Tests for Changelog.psm1. Run: pwsh -File tools/Changelog/Changelog.Tests.ps1 (also works in Windows PowerShell 5.1).
    Exits with 1 when a test fails. Uses no test framework, so that it runs the same in both shells
    without installing anything.
#>
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Changelog.psm1') -Force

$script:failures = 0
$script:count = 0

function Test-Case([string] $Name, [scriptblock] $Body) {
    $script:count++
    try { & $Body; Write-Host "  ok   $Name" }
    catch { $script:failures++; Write-Host "  FAIL $Name`n       $($_.Exception.Message)" }
}

function Assert-Equal($Expected, $Actual, [string] $What = 'value') {
    if ($Expected -cne $Actual) { throw "Expected $What '$Expected' but was '$Actual'." }
}

function Assert-Problem([string] $Text, [int] $Line, [string] $Fragment) {
    $problems = @((ConvertFrom-Changelog -Text $Text).Problems)
    $match = @($problems | Where-Object { $_.Line -eq $Line -and $_.Message.Contains($Fragment) })
    if ($match.Count -eq 0) {
        $all = ($problems | ForEach-Object { "$($_.Line): $($_.Message)" }) -join '; '
        throw "Expected a problem on line $Line containing '$Fragment'. Got: $all"
    }
}

function Assert-Valid([string] $Text) {
    $problems = @((ConvertFrom-Changelog -Text $Text).Problems)
    if ($problems.Count -gt 0) { throw "Expected no problems. Got: " + (($problems | ForEach-Object { "$($_.Line): $($_.Message)" }) -join '; ') }
}

function Join-Lines([string[]] $Lines) { ($Lines -join "`n") + "`n" }

$valid = Join-Lines @(
    '# Changelog'
    ''
    'Intro text.'
    ''
    '## [Unreleased]'
    ''
    '### Added'
    ''
    '- **VS Code:** New thing. (#10 by @alice)'
    '- **All IDEs:** Shared thing. (#11, #12 by @bob, @alice)'
    ''
    '### Fixed'
    ''
    '- **Visual Studio, Rider:** Fixed thing. (by @carol)'
    ''
    '## [2026.2] - 2026-10-25'
    ''
    '### Fixed'
    ''
    '- **Rider:** Old fix. (#5 by @dave)'
    ''
    '## [2026.1] - 2026-10-21'
    ''
    'Initial release.'
    ''
    '[Unreleased]: https://example.test/compare/v2026.2...HEAD'
    '[2026.2]: https://example.test/compare/v2026.1...v2026.2'
    '[2026.1]: https://example.test/releases/tag/v2026.1'
)

function Set-Line([string] $Text, [int] $Line, [string] $Replacement) {
    $lines = $Text -split "`n"
    $lines[$Line - 1] = $Replacement
    $lines -join "`n"
}

$temp = Join-Path ([System.IO.Path]::GetTempPath()) ("changelog-tests-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temp | Out-Null
$validPath = Join-Path $temp 'CHANGELOG.md'
[System.IO.File]::WriteAllText($validPath, $valid)

Write-Host 'ConvertFrom-Changelog'

Test-Case 'accepts a valid changelog' { Assert-Valid $valid }

Test-Case 'accepts the repository changelog' {
    $repo = Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'CHANGELOG.md'
    $problems = @(Test-Changelog -Path $repo)
    Assert-Equal 0 $problems.Count 'problem count'
}

Test-Case 'reads entries with their IDEs, references and contributors' {
    $c = ConvertFrom-Changelog -Text $valid
    $entry = $c.Versions[0].Sections[0].Entries[1]
    Assert-Equal 'Shared thing.' $entry.Text 'text'
    Assert-Equal 'VisualStudio,VSCode,Rider' ($entry.Ides -join ',') 'IDEs'
    Assert-Equal '11,12' ($entry.References -join ',') 'references'
    Assert-Equal 'bob,alice' ($entry.Contributors -join ',') 'contributors'
    Assert-Equal 'VisualStudio,Rider' ($c.Versions[0].Sections[1].Entries[0].Ides -join ',') 'combined IDEs'
}

Test-Case 'requires the title' { Assert-Problem (Set-Line $valid 1 '# Change log') 1 "'# Changelog'" }

Test-Case 'requires Unreleased first' {
    $text = $valid -replace '## \[Unreleased\]', '## [2026.3] - 2026-11-01' -replace '\[Unreleased\]: ', '[2026.3]: '
    Assert-Problem $text 1 "'## [Unreleased]'"
}

Test-Case 'rejects a date on Unreleased' { Assert-Problem (Set-Line $valid 5 '## [Unreleased] - 2026-11-01') 5 'takes no date' }

Test-Case 'requires a date on a released version' { Assert-Problem (Set-Line $valid 16 '## [2026.2]') 16 'YYYY-MM-DD' }

Test-Case 'rejects a version that is not year.number' { Assert-Problem (Set-Line $valid 16 '## [2026.2.1564] - 2026-10-25') 16 '<year>.<number>' }

Test-Case 'requires newest version first' {
    $text = (Set-Line $valid 16 '## [2025.9] - 2026-10-25') -replace '\[2026\.2\]: ', '[2025.9]: '
    Assert-Problem $text 22 'newest first'
}

Test-Case 'rejects a section that is not Keep a Changelog' { Assert-Problem (Set-Line $valid 7 '### Improvements') 7 'not a Keep a Changelog section' }

Test-Case 'rejects a section heading with a colon' { Assert-Problem (Set-Line $valid 7 '### Added:') 7 'not a Keep a Changelog section' }

Test-Case 'rejects a duplicate section' { Assert-Problem (Set-Line $valid 12 '### Added') 12 "two 'Added' sections" }

Test-Case 'rejects an entry without an IDE prefix' { Assert-Problem (Set-Line $valid 9 '- New thing. (#10 by @alice)') 9 'must be one line' }

Test-Case 'rejects an unknown IDE' { Assert-Problem (Set-Line $valid 9 '- **VSCode:** New thing. (#10 by @alice)') 9 "'VSCode' is not an IDE" }

Test-Case 'rejects All IDEs combined with an IDE' { Assert-Problem (Set-Line $valid 9 '- **All IDEs, Rider:** New thing. (#10 by @alice)') 9 'is not an IDE' }

Test-Case 'rejects an IDE named twice' { Assert-Problem (Set-Line $valid 9 '- **Rider, Rider:** New thing. (#10 by @alice)') 9 'is not an IDE' }

Test-Case 'rejects an entry without contributors' { Assert-Problem (Set-Line $valid 9 '- **VS Code:** New thing. (#10)') 9 'must be one line' }

Test-Case 'rejects a linked issue reference' { Assert-Problem (Set-Line $valid 9 '- **VS Code:** New thing. ([#10](https://x/10) by @alice)') 9 'must be one line' }

Test-Case 'rejects an asterisk bullet' { Assert-Problem (Set-Line $valid 9 '* **VS Code:** New thing. (#10 by @alice)') 9 'must be one line' }

Test-Case 'rejects an entry continued on the next line' { Assert-Problem (Set-Line $valid 10 '  continued text') 10 'Only entries may be in a section' }

Test-Case 'rejects an empty section' { Assert-Problem (Set-Line $valid 14 '') 12 "Section 'Fixed' of [Unreleased] is empty" }

Test-Case 'requires a link definition per version' {
    $text = $valid -replace '\[2026\.1\]: [^\n]*\n', ''
    Assert-Problem $text 22 'needs a link definition'
}

Test-Case 'rejects a link definition that is not a version' {
    Assert-Problem ($valid + "[2025.1]: https://example.test`n") 29 'does not belong to a version'
}

Test-Case 'rejects text after the link definitions' { Assert-Problem ($valid + "More text`n") 29 'Only link definitions may follow' }

Test-Case 'ignores HTML comments' {
    Assert-Valid ($valid -replace '### Added\n', "### Added`n<!--`n- not an entry`n### Nope`n-->`n")
}

Write-Host 'Export-Changelog'

Test-Case 'exports every IDE with prefixes and linked references' {
    $notes = Export-Changelog -Path $validPath
    if ($notes -notmatch '(?m)^- \*\*All IDEs:\*\* Shared thing\. \(\[#11\]\(https://github\.com/reqnroll/Reqnroll\.IdeSupport/issues/11\), \[#12\]\(https://github\.com/reqnroll/Reqnroll\.IdeSupport/issues/12\)\)\r?$') {
        throw "Unexpected entry in:`n$notes"
    }
    if ($notes -notmatch '(?m)^- \*\*Visual Studio, Rider:\*\* Fixed thing\.\r?$') { throw "Entry without references not exported as expected:`n$notes" }
}

Test-Case 'exports one IDE without prefixes and drops sections left empty' {
    $notes = Export-Changelog -Path $validPath -Ide VSCode -Version Unreleased
    if ($notes -notmatch '(?m)^# Changelog for VS Code\r?$') { throw "Missing title:`n$notes" }
    if ($notes -notmatch '(?m)^- New thing\. ') { throw "Missing VS Code entry:`n$notes" }
    if ($notes -notmatch '(?m)^- Shared thing\. ') { throw "Missing All IDEs entry:`n$notes" }
    if ($notes -match 'Fixed') { throw "The Fixed section has no VS Code entry and must be dropped:`n$notes" }
    if ($notes -match '## \[2026\.2\]') { throw "Only Unreleased was asked for:`n$notes" }
}

Test-Case 'lists contributors once per version in alphabetical order' {
    $notes = Export-Changelog -Path $validPath -Version Unreleased
    $expected = '*Contributors of this release (in alphabetical order):* [@alice](https://github.com/alice), [@bob](https://github.com/bob), [@carol](https://github.com/carol)'
    if (-not $notes.Contains($expected)) { throw "Missing '$expected' in:`n$notes" }
}

Test-Case 'says so when a version has nothing for the IDE' {
    $notes = Export-Changelog -Path $validPath -Ide VSCode -Version 2026.2
    if ($notes -notmatch 'No changes for VS Code in this version\.') { throw "Missing note:`n$notes" }
    if ($notes -match 'Contributors') { throw "No contributors expected:`n$notes" }
}

Test-Case 'keeps the introduction of a version' {
    $notes = Export-Changelog -Path $validPath -Ide Rider -Version 2026.1
    if ($notes -notmatch 'Initial release\.') { throw "Missing introduction:`n$notes" }
    if ($notes -match 'No changes') { throw "A version with an introduction is not empty:`n$notes" }
}

Test-Case 'ends with the link definitions of the exported versions' {
    $notes = Export-Changelog -Path $validPath -Version 2026.2
    if ($notes -notmatch '(?m)^\[2026\.2\]: https://example\.test/compare/v2026\.1\.\.\.v2026\.2\r?$') { throw "Missing link:`n$notes" }
    if ($notes -match '\[Unreleased\]:') { throw "Only the exported version's link expected:`n$notes" }
}

Test-Case 'exports Unreleased as the latest version while it has entries' {
    $notes = Export-Changelog -Path $validPath -Version Latest
    if ($notes -notmatch '(?m)^## \[Unreleased\]') { throw "Expected Unreleased:`n$notes" }
    if ($notes -match '## \[2026\.2\]') { throw "Only one version expected:`n$notes" }
}

Test-Case 'exports the newest release as the latest version once Unreleased is empty' {
    $rolled = Join-Path $temp 'rolled.md'
    $lines = $valid -split "`n"
    # Keep '## [Unreleased]' (line 5) but drop its sections (lines 6-15).
    [System.IO.File]::WriteAllText($rolled, ((@($lines[0..4]) + @($lines[15..($lines.Length - 1)])) -join "`n"))
    Assert-Equal 0 @(Test-Changelog -Path $rolled).Count 'problem count'
    $notes = Export-Changelog -Path $rolled -Version Latest
    if ($notes -notmatch '(?m)^## \[2026\.2\] - 2026-10-25') { throw "Expected 2026.2:`n$notes" }
    if ($notes -match 'Unreleased') { throw "Unreleased has no entries:`n$notes" }
}

Test-Case 'fails for an unknown version' {
    $failed = $false
    try { Export-Changelog -Path $validPath -Version 2030.1 | Out-Null } catch { $failed = $_.Exception.Message -like '*no version `[2030.1`]*' }
    if (-not $failed) { throw 'Expected an error naming the missing version.' }
}

Test-Case 'refuses to export an invalid changelog' {
    $bad = Join-Path $temp 'bad.md'
    [System.IO.File]::WriteAllText($bad, (Set-Line $valid 7 '### Improvements'))
    $failed = $false
    try { Export-Changelog -Path $bad | Out-Null } catch { $failed = $_.Exception.Message -like '*not a valid changelog*' }
    if (-not $failed) { throw 'Expected the export to fail.' }
}

Write-Host 'Update-ChangelogForRelease'

$released = Join-Lines @(
    '# Changelog'
    ''
    'Intro text.'
    ''
    '## [Unreleased]'
    ''
    '## [2026.3] - 2026-12-03'
    ''
    '### Added'
    ''
    '- **VS Code:** New thing. (#10 by @alice)'
    '- **All IDEs:** Shared thing. (#11, #12 by @bob, @alice)'
    ''
    '### Fixed'
    ''
    '- **Visual Studio, Rider:** Fixed thing. (by @carol)'
    ''
    '## [2026.2] - 2026-10-25'
    ''
    '### Fixed'
    ''
    '- **Rider:** Old fix. (#5 by @dave)'
    ''
    '## [2026.1] - 2026-10-21'
    ''
    'Initial release.'
    ''
    '[Unreleased]: https://example.test/compare/v2026.3.1910...HEAD'
    '[2026.3]: https://example.test/compare/v2026.2...v2026.3.1910'
    '[2026.2]: https://example.test/compare/v2026.1...v2026.2'
    '[2026.1]: https://example.test/releases/tag/v2026.1'
)

function Assert-RollFails([string] $Text, [string] $Version, [string] $Tag, [string] $Fragment) {
    $message = $null
    try { Update-ChangelogForRelease -Text $Text -Version $Version -Tag $Tag -Date '2026-12-03' | Out-Null }
    catch { $message = $_.Exception.Message }
    if ($null -eq $message) { throw "Expected the roll to fail with '$Fragment'." }
    if (-not $message.Contains($Fragment)) { throw "Expected an error containing '$Fragment' but got '$message'." }
}

Test-Case 'rolls Unreleased into the version and adds its compare link' {
    $rolled = Update-ChangelogForRelease -Text $valid -Version 2026.3 -Tag v2026.3.1910 -Date 2026-12-03
    Assert-Equal $released $rolled 'rolled changelog'
    Assert-Valid $rolled
}

Test-Case 'keeps CRLF line endings' {
    $rolled = Update-ChangelogForRelease -Text ($valid -replace "`n", "`r`n") -Version 2026.3 -Tag v2026.3.1910 -Date 2026-12-03
    Assert-Equal ($released -replace "`n", "`r`n") $rolled 'rolled changelog'
}

Test-Case 'exports the rolled version as the latest one' {
    $rolledPath = Join-Path $temp 'released.md'
    [System.IO.File]::WriteAllText($rolledPath, $released)
    $notes = Export-Changelog -Path $rolledPath -Ide VSCode -Version Latest
    if ($notes -notmatch '(?m)^## \[2026\.3\] - 2026-12-03') { throw "Expected 2026.3:`n$notes" }
    if ($notes -notmatch '(?m)^\[2026\.3\]: https://example\.test/compare/v2026\.2\.\.\.v2026\.3\.1910') { throw "Expected the 2026.3 link:`n$notes" }
}

Test-Case 'refuses to roll an empty Unreleased' {
    Assert-RollFails $released 2026.4 v2026.4.2000 'nothing to release'
}

Test-Case 'refuses a version that is already listed' {
    Assert-RollFails $valid 2026.2 v2026.2.2000 'already in the changelog'
}

Test-Case 'refuses a version older than the last release' {
    Assert-RollFails $valid 2026.0 v2026.0.2000 'would not be valid'
}

Test-Case 'refuses a tag that does not carry the version' {
    Assert-RollFails $valid 2026.3 v2026.4.1910 'must be v2026.3.<build number>'
}

Test-Case 'refuses an invalid changelog' {
    Assert-RollFails (Set-Line $valid 7 '### Improvements') 2026.3 v2026.3.1910 'not valid'
}

Test-Case 'refuses an Unreleased link that does not compare a tag with HEAD' {
    Assert-RollFails ($valid -replace 'compare/v2026\.2\.\.\.HEAD', 'commits/main') 2026.3 v2026.3.1910 'must compare the previous release tag'
}

Remove-Item -Recurse -Force $temp

Write-Host ''
if ($script:failures -gt 0) {
    Write-Host "$($script:failures) of $($script:count) test(s) failed."
    exit 1
}
Write-Host "All $($script:count) tests passed."
