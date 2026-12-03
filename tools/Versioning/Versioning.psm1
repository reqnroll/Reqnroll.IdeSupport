# Picks the version of a release from build/Version.props and the date, and the version that follows it.
#
# Versions are <year>.<number>: the number counts the releases of that year, from 1. The repository holds
# the next release's version in ReqnrollIdeSupportMainVersion (build/Version.props), raised after each
# release. When a year has passed since, the release instead takes the new year's first version.
#
# Kept compatible with Windows PowerShell 5.1, like the other tools.

Set-StrictMode -Version 3.0

function ConvertTo-MainVersion([string] $Version) {
    if ($Version -notmatch '^(?<year>\d{4})\.(?<number>\d+)$') {
        throw "Version '$Version' must be <year>.<number>, for example 2026.3."
    }
    [pscustomobject]@{ Year = [int]$Matches['year']; Number = [int]$Matches['number'] }
}

function Get-ReleaseMainVersion {
    <#
    .SYNOPSIS
    The <year>.<number> version a release made on -Date carries.
    .DESCRIPTION
    -RepositoryVersion (ReqnrollIdeSupportMainVersion) while its year is the release's year or later;
    otherwise <the release's year>.1, the first release of the new year.
    .EXAMPLE
    Get-ReleaseMainVersion -RepositoryVersion 2026.4 -Date ([datetime]'2027-01-05')   # 2027.1
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)][string] $RepositoryVersion,
        [Parameter(Mandatory)][datetime] $Date
    )
    $version = ConvertTo-MainVersion $RepositoryVersion
    if ($version.Year -lt $Date.Year) { return "$($Date.Year).1" }
    $RepositoryVersion
}

function Get-NextMainVersion {
    <#
    .SYNOPSIS
    The version the repository moves to after releasing -ReleasedVersion: the same year, the next number.
    .EXAMPLE
    Get-NextMainVersion -ReleasedVersion 2027.1   # 2027.2
    #>
    [CmdletBinding()]
    param([Parameter(Mandatory)][string] $ReleasedVersion)
    $version = ConvertTo-MainVersion $ReleasedVersion
    "$($version.Year).$($version.Number + 1)"
}

Export-ModuleMember -Function Get-ReleaseMainVersion, Get-NextMainVersion
