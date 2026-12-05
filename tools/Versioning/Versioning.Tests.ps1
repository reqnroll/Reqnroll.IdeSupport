<#
.SYNOPSIS
    Tests for Versioning.psm1. Run: pwsh -File tools/Versioning/Versioning.Tests.ps1 (also works in Windows PowerShell 5.1).
    Exits with 1 when a test fails. Uses no test framework, like tools/Changelog/Changelog.Tests.ps1.
#>
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'Versioning.psm1') -Force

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

function Assert-Throws([scriptblock] $Body, [string] $Fragment) {
    $message = $null
    try { & $Body | Out-Null } catch { $message = $_.Exception.Message }
    if ($null -eq $message) { throw "Expected an error containing '$Fragment'." }
    if (-not $message.Contains($Fragment)) { throw "Expected an error containing '$Fragment' but got '$message'." }
}

Write-Host 'Get-ReleaseMainVersion'

Test-Case 'keeps the repository version within its year' {
    Assert-Equal '2026.4' (Get-ReleaseMainVersion -RepositoryVersion 2026.4 -Date ([datetime]'2026-12-31'))
}

Test-Case 'starts the new year at .1' {
    Assert-Equal '2027.1' (Get-ReleaseMainVersion -RepositoryVersion 2026.4 -Date ([datetime]'2027-01-05'))
}

Test-Case 'starts the new year at .1 when more than a year has passed' {
    Assert-Equal '2028.1' (Get-ReleaseMainVersion -RepositoryVersion 2026.4 -Date ([datetime]'2028-06-01'))
}

Test-Case 'keeps a repository version already set for the new year' {
    Assert-Equal '2027.1' (Get-ReleaseMainVersion -RepositoryVersion 2027.1 -Date ([datetime]'2027-01-05'))
    Assert-Equal '2027.3' (Get-ReleaseMainVersion -RepositoryVersion 2027.3 -Date ([datetime]'2027-01-05'))
}

Test-Case 'refuses a version that is not <year>.<number>' {
    Assert-Throws { Get-ReleaseMainVersion -RepositoryVersion 26.4 -Date ([datetime]'2027-01-05') } 'must be <year>.<number>'
    Assert-Throws { Get-ReleaseMainVersion -RepositoryVersion 2026.4.1 -Date ([datetime]'2027-01-05') } 'must be <year>.<number>'
}

Write-Host 'Get-NextMainVersion'

Test-Case 'raises the number within the year' {
    Assert-Equal '2026.4' (Get-NextMainVersion -ReleasedVersion 2026.3)
    Assert-Equal '2027.2' (Get-NextMainVersion -ReleasedVersion 2027.1)
    Assert-Equal '2026.10' (Get-NextMainVersion -ReleasedVersion 2026.9)
}

Test-Case 'refuses a version that is not <year>.<number>' {
    Assert-Throws { Get-NextMainVersion -ReleasedVersion 'v2026.3' } 'must be <year>.<number>'
}

Write-Host ''
if ($script:failures -gt 0) {
    Write-Host "$($script:failures) of $($script:count) test(s) failed."
    exit 1
}
Write-Host "All $($script:count) tests passed."
