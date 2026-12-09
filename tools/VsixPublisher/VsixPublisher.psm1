<#
.SYNOPSIS
    Makes the VsixPublisher.exe of a Visual Studio installation able to authenticate.

.DESCRIPTION
    VsixPublisher.exe 18.12.1583 cannot authenticate with any token: Microsoft.VisualStudio.Services.Common.dll
    references Microsoft.Identity.Client 4.85.2.0, the tool ships 4.87.0.0 in its lib folder, and
    VsixPublisher.exe.config has no binding redirect for it, so the first authentication fails with
    "VsixPub0031: Could not load file or assembly 'Microsoft.Identity.Client, Version=4.85.2.0 ...'".

    New-VsixPublisherCopy copies the tool to another folder and adds the redirect there, to the version of the
    Microsoft.Identity.Client the tool ships. The installation itself is left alone. A configuration that already
    redirects the assembly is copied as it is, so the copy is harmless once Microsoft fixes the tool.

    Delete this module, and use the installed tool directly, once an installed VsixPublisher.exe authenticates
    without it (tools/Test-VsixPublisher.ps1, which the VsixPublisher check workflow runs, says whether it does).
#>
Set-StrictMode -Version Latest

$script:AsmNamespace = 'urn:schemas-microsoft-com:asm.v1'
$script:MsalName = 'Microsoft.Identity.Client'
$script:MsalPublicKeyToken = '0a613f4dd989e8ae'

function Get-AssemblyVersionOfFile([string] $Path) {
    return [System.Reflection.AssemblyName]::GetAssemblyName($Path).Version.ToString()
}

# Adds the redirect to the configuration file, or returns $false when the file already redirects the assembly.
function Add-MsalBindingRedirect([string] $ConfigPath, [string] $Version) {
    $config = [xml]::new()
    $config.PreserveWhitespace = $true
    $config.Load($ConfigPath)

    $namespaces = [System.Xml.XmlNamespaceManager]::new($config.NameTable)
    $namespaces.AddNamespace('asm', $script:AsmNamespace)
    if ($config.SelectSingleNode("//asm:assemblyIdentity[@name='$script:MsalName']", $namespaces)) { return $false }

    $runtime = $config.SelectSingleNode('/configuration/runtime')
    if (-not $runtime) {
        $runtime = $config.CreateElement('runtime')
        [void] $config.DocumentElement.AppendChild($runtime)
    }
    $binding = $config.CreateElement('assemblyBinding', $script:AsmNamespace)
    $dependent = $config.CreateElement('dependentAssembly', $script:AsmNamespace)
    $identity = $config.CreateElement('assemblyIdentity', $script:AsmNamespace)
    $identity.SetAttribute('name', $script:MsalName)
    $identity.SetAttribute('publicKeyToken', $script:MsalPublicKeyToken)
    $identity.SetAttribute('culture', 'neutral')
    $redirect = $config.CreateElement('bindingRedirect', $script:AsmNamespace)
    $redirect.SetAttribute('oldVersion', "0.0.0.0-$Version")
    $redirect.SetAttribute('newVersion', $Version)
    [void] $dependent.AppendChild($identity)
    [void] $dependent.AppendChild($redirect)
    [void] $binding.AppendChild($dependent)
    [void] $runtime.AppendChild($binding)
    $config.Save($ConfigPath)
    return $true
}

function Find-VsixPublisher {
    <#
    .SYNOPSIS
        Returns the path of the VsixPublisher.exe of the newest Visual Studio installation that has the VSSDK
        (or, failing that, of the newest installation), as the GitHub-hosted Windows runner has it.
    #>
    [CmdletBinding()]
    param([string] $VsWhere = (Join-Path ${env:ProgramFiles(x86)} 'Microsoft Visual Studio\Installer\vswhere.exe'))

    $vs = & $VsWhere -latest -products * -requires Microsoft.VisualStudio.Component.VSSDK -property installationPath
    if (-not $vs) { $vs = & $VsWhere -latest -products * -property installationPath }
    if (-not $vs) { throw 'No Visual Studio installation found.' }
    $publisher = Join-Path $vs 'VSSDK\VisualStudioIntegration\Tools\Bin\VsixPublisher.exe'
    if (-not (Test-Path -LiteralPath $publisher)) { throw "VsixPublisher.exe not found under '$vs'." }
    return $publisher
}

function New-VsixPublisherCopy {
    <#
    .SYNOPSIS
        Copies VsixPublisher.exe and the files it loads to Destination, adds the Microsoft.Identity.Client binding
        redirect to the copy's configuration, and returns the path of the copied VsixPublisher.exe.
    .PARAMETER Publisher
        The installed VsixPublisher.exe.
    .PARAMETER Destination
        A folder for the copy; created when missing, and it must not contain a VsixPublisher.exe yet.
    .PARAMETER MsalVersion
        The version to redirect to. Default: the version of lib\Microsoft.Identity.Client.dll beside the tool.
    #>
    [CmdletBinding()]
    param(
        [Parameter(Mandatory)] [string] $Publisher,
        [Parameter(Mandatory)] [string] $Destination,
        [string] $MsalVersion
    )

    if (-not (Test-Path -LiteralPath $Publisher -PathType Leaf)) { throw "VsixPublisher.exe not found: $Publisher" }
    $source = Split-Path -Parent (Resolve-Path -LiteralPath $Publisher)
    $copiedPublisher = Join-Path $Destination 'VsixPublisher.exe'
    if (Test-Path -LiteralPath $copiedPublisher) { throw "$Destination already holds a VsixPublisher.exe." }

    # The tool probes lib\vsixpublisher and lib beside itself, and VsixCommandLine.dll is its command library.
    foreach ($required in 'VsixPublisher.exe.config', 'VsixCommandLine.dll', 'lib') {
        if (-not (Test-Path -LiteralPath (Join-Path $source $required))) { throw "VsixPublisher.exe is not complete: $required is missing beside it in $source." }
    }
    [void] (New-Item -ItemType Directory -Path $Destination -Force)
    Copy-Item -LiteralPath $Publisher, (Join-Path $source 'VsixPublisher.exe.config'), (Join-Path $source 'VsixCommandLine.dll') -Destination $Destination
    Copy-Item -LiteralPath (Join-Path $source 'lib') -Destination (Join-Path $Destination 'lib') -Recurse

    if (-not $MsalVersion) {
        $msal = Join-Path $source "lib\$script:MsalName.dll"
        if (-not (Test-Path -LiteralPath $msal)) { throw "$script:MsalName.dll is missing from $source\lib, so there is nothing to redirect to." }
        $MsalVersion = Get-AssemblyVersionOfFile $msal
    }
    $added = Add-MsalBindingRedirect -ConfigPath (Join-Path $Destination 'VsixPublisher.exe.config') -Version $MsalVersion
    if ($added) { Write-Host "Redirected $script:MsalName to $MsalVersion in the copy of VsixPublisher.exe." }
    else { Write-Host "VsixPublisher.exe already redirects $script:MsalName; copied unchanged." }
    return $copiedPublisher
}

Export-ModuleMember -Function Find-VsixPublisher, New-VsixPublisherCopy
