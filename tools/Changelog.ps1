<#
.SYNOPSIS
    Checks CHANGELOG.md, or writes release notes from it for one IDE.

.DESCRIPTION
    Test   Checks the file against the format described in CONTRIBUTING.md (Keep a Changelog, an IDE
           prefix and a "(#123 by @handle)" ending on every entry). Prints each problem and exits
           with 1 when there is one. In GitHub Actions the problems are also annotations.

    Export Writes Markdown release notes: only the entries for -Ide (all when left out), for -Version
           (every version when left out; Latest is [Unreleased] when it has entries, otherwise the newest
           release), with issue numbers turned into links and the contributors of each version listed
           at its end. Writes to -OutputPath, or to the output when left out.

    Works in Windows PowerShell 5.1 and in PowerShell 7.

.EXAMPLE
    ./tools/Changelog.ps1 Test

.EXAMPLE
    ./tools/Changelog.ps1 Export -Ide VSCode -OutputPath src/VSCode/CHANGELOG.md

.EXAMPLE
    ./tools/Changelog.ps1 Export -Ide Rider -Version Latest
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory, Position = 0)]
    [ValidateSet('Test', 'Export')]
    [string] $Command,

    [string] $Path,

    [ValidateSet('VisualStudio', 'VSCode', 'Rider')]
    [string] $Ide,

    [string] $Version,

    [string] $OutputPath
)

$ErrorActionPreference = 'Stop'
# Windows PowerShell 5.1 does not set $PSScriptRoot yet while it binds parameter defaults.
if (-not $Path) { $Path = Join-Path (Split-Path -Parent $PSScriptRoot) 'CHANGELOG.md' }
Import-Module (Join-Path $PSScriptRoot 'Changelog/Changelog.psm1') -Force

switch ($Command) {
    'Test' {
        $problems = @(Test-Changelog -Path $Path)
        foreach ($p in $problems) {
            Write-Host "${Path}:$($p.Line): $($p.Message)"
            if ($env:GITHUB_ACTIONS -eq 'true') {
                $file = Resolve-Path -LiteralPath $Path -Relative
                # Workflow-command data must have %, CR and LF escaped, or the message could end the command early.
                $message = $p.Message.Replace('%', '%25').Replace("`r", '%0D').Replace("`n", '%0A')
                Write-Host "::error file=$($file -replace '^\.[\\/]', '' -replace '\\', '/'),line=$($p.Line)::$message"
            }
        }
        if ($problems.Count -gt 0) {
            Write-Host "$($problems.Count) problem(s) in $Path. See CONTRIBUTING.md#changelog for the format."
            exit 1
        }
        Write-Host "$Path is a valid changelog."
    }
    'Export' {
        # Pass -Ide and -Version only when given: an empty -Ide fails the function's ValidateSet.
        $exportArgs = @{ Path = $Path }
        if ($Ide) { $exportArgs.Ide = $Ide }
        if ($Version) { $exportArgs.Version = $Version }
        $notes = Export-Changelog @exportArgs
        if ($OutputPath) {
            $full = $OutputPath
            if (-not [System.IO.Path]::IsPathRooted($full)) { $full = Join-Path (Get-Location).ProviderPath $full }
            $full = [System.IO.Path]::GetFullPath($full)
            $folder = Split-Path -Parent $full
            if (-not (Test-Path -LiteralPath $folder)) { New-Item -ItemType Directory -Path $folder | Out-Null }
            [System.IO.File]::WriteAllText($full, $notes, (New-Object System.Text.UTF8Encoding $false))
        }
        else {
            $notes
        }
    }
}
