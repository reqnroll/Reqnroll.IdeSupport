<#
.SYNOPSIS
    Checks that the VsixPublisher.exe of this machine's Visual Studio can authenticate to the Marketplace, without
    publishing anything.

.DESCRIPTION
    Runs a copy of the tool prepared by New-VsixPublisherCopy (tools/VsixPublisher) against the Marketplace with a
    deliberately invalid token and a placeholder package. The tool authenticates before it reads the package, so the
    Marketplace is expected to refuse the token ("VS30063: You are not authorized"). That proves the tool loaded
    everything it needs to authenticate. What it must not report is VsixPub0031 "Could not load file or assembly":
    the tool's own packaging fault that stopped the release of 2026.3.2083.

    With -Unpatched the installed tool is run as it is, to see whether Microsoft has fixed it. Exits with 1 when the
    outcome is not the expected refusal. Needs no secret and changes nothing on the Marketplace.

.EXAMPLE
    ./tools/Test-VsixPublisher.ps1

.EXAMPLE
    ./tools/Test-VsixPublisher.ps1 -Unpatched
#>
[CmdletBinding()]
param(
    # Run the installed tool without the binding redirect.
    [switch] $Unpatched,
    # The publish manifest to pass; the publisher in it is what the invalid token is refused for.
    [string] $PublishManifest = (Join-Path $PSScriptRoot '..\src\VisualStudio\Reqnroll.IdeSupport.VisualStudio.Extension\publishManifest.json')
)
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'VsixPublisher\VsixPublisher.psm1') -Force

$work = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
[void] (New-Item -ItemType Directory -Path $work)
try {
    $installed = Find-VsixPublisher
    Write-Host "VsixPublisher.exe $((Get-Item -LiteralPath $installed).VersionInfo.FileVersion): $installed"
    $publisher = if ($Unpatched) { $installed } else { New-VsixPublisherCopy -Publisher $installed -Destination (Join-Path $work 'tool') }

    $payload = Join-Path $work 'placeholder.vsix'
    Set-Content -LiteralPath $payload -Value 'not a package'
    $output = (& $publisher publish -payload $payload -publishManifest (Resolve-Path -LiteralPath $PublishManifest).Path -personalAccessToken 'not-a-real-token' 2>&1 | Out-String)
    Write-Host $output.Trim()

    if ($output -match 'Could not load file or assembly') {
        Write-Host "::error::VsixPublisher.exe cannot load an assembly it needs to authenticate."
        exit 1
    }
    if ($output -notmatch 'VS30063') {
        Write-Host "::error::VsixPublisher.exe did not report the Marketplace's refusal of the invalid token (VS30063), so it is not known to authenticate."
        exit 1
    }
    Write-Host 'VsixPublisher.exe authenticated: the Marketplace refused the invalid token, as expected.'
}
finally { Remove-Item -LiteralPath $work -Recurse -Force -ErrorAction SilentlyContinue }
