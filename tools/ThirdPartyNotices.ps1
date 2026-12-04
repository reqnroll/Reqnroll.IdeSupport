<#
.SYNOPSIS
    Writes THIRD-PARTY-NOTICES.txt, checks it, or checks a built package against it.

.DESCRIPTION
    Build   Writes THIRD-PARTY-NOTICES.txt at the repository root from tools/ThirdPartyNotices/components.json.

    Test    Checks components.json, and that THIRD-PARTY-NOTICES.txt is what it renders. Exits with 1
            when there is a problem.

    Check   Checks a built package (-Package: a Visual Studio .vsix, a VS Code .vsix or the Rider plugin
            .zip): that it contains the notices file at -NoticesEntry, unchanged, and that every
            third-party binary in it is covered by a component in components.json. With -NpmLock, also
            the npm packages the VS Code extension bundles. Exits with 1 when there is a problem.
            -Report prints the component each binary was attributed to.

    When a check fails because a dependency was added: add a component (or a package id or file
    pattern to an existing one) to components.json, run Build, and commit both files. CONTRIBUTING.md
    describes the fields.

    Works in Windows PowerShell 5.1 and in PowerShell 7.

.EXAMPLE
    ./tools/ThirdPartyNotices.ps1 Build

.EXAMPLE
    ./tools/ThirdPartyNotices.ps1 Check -Package src/VSCode/reqnroll-ide-support-vscode.vsix -NoticesEntry extension/THIRD-PARTY-NOTICES.txt -NpmLock src/VSCode/package-lock.json
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory, Position = 0)]
    [ValidateSet('Build', 'Test', 'Check')]
    [string] $Command,

    [string] $Package,

    [string] $NoticesEntry,

    [string] $NpmLock,

    [switch] $Report
)

$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'ThirdPartyNotices/ThirdPartyNotices.psm1') -Force

$repoRoot = Split-Path -Parent $PSScriptRoot
$catalogPath = Join-Path $PSScriptRoot 'ThirdPartyNotices/components.json'
$noticesPath = Join-Path $repoRoot 'THIRD-PARTY-NOTICES.txt'
$catalog = Read-ThirdPartyCatalog -Path $catalogPath

function Write-Problems([string[]] $Problems, [string] $File) {
    foreach ($p in $Problems) {
        Write-Host $p
        if ($env:GITHUB_ACTIONS -eq 'true') {
            # Workflow-command data must have %, CR and LF escaped, or the message could end the command early.
            $message = $p.Replace('%', '%25').Replace("`r", '%0D').Replace("`n", '%0A')
            Write-Host "::error file=${File}::$message"
        }
    }
}

switch ($Command) {
    'Build' {
        $problems = @(Test-ThirdPartyCatalog -Catalog $catalog)
        if ($problems.Count -gt 0) {
            Write-Problems $problems 'tools/ThirdPartyNotices/components.json'
            exit 1
        }
        # LF endings and no BOM, the same in both shells. Test and Check ignore line endings, so a CRLF
        # checkout still passes.
        [IO.File]::WriteAllText($noticesPath, (ConvertTo-ThirdPartyNotice -Catalog $catalog), (New-Object Text.UTF8Encoding($false)))
        Write-Host "Wrote $noticesPath ($($catalog.Components.Count) components)."
    }
    'Test' {
        $problems = @(Test-ThirdPartyCatalog -Catalog $catalog) + @(Test-ThirdPartyNoticeFile -Catalog $catalog -Path $noticesPath)
        if ($problems.Count -gt 0) {
            Write-Problems $problems 'tools/ThirdPartyNotices/components.json'
            exit 1
        }
        Write-Host "THIRD-PARTY-NOTICES.txt is up to date ($($catalog.Components.Count) components)."
    }
    'Check' {
        if (-not $Package -or -not $NoticesEntry) { throw 'Check needs -Package and -NoticesEntry.' }
        if ($Report) {
            Get-ThirdPartyPackageReport -Catalog $catalog -Path $Package |
                Sort-Object Entry |
                ForEach-Object { '{0}  ->  {1}' -f $_.Entry, $(if ($_.Component) { $_.Component.Name } else { '(none)' }) } |
                Write-Host
        }
        $problems = @(Test-ThirdPartyNoticeFile -Catalog $catalog -Path $noticesPath) +
            @(Test-ThirdPartyPackage -Catalog $catalog -Path $Package -NoticesEntry $NoticesEntry -NoticesPath $noticesPath -NpmLockPath $NpmLock)
        if ($problems.Count -gt 0) {
            Write-Problems $problems 'tools/ThirdPartyNotices/components.json'
            Write-Host "$($problems.Count) problem(s) in $Package. Add the missing components to tools/ThirdPartyNotices/components.json and run ./tools/ThirdPartyNotices.ps1 Build."
            exit 1
        }
        Write-Host "$Package ships $NoticesEntry and every third-party component in it has a notice."
    }
}
