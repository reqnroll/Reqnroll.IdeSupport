<#
.SYNOPSIS
    Tests for VsixPublisher.psm1. Run: pwsh -File tools/VsixPublisher/VsixPublisher.Tests.ps1
    Exits with 1 when a test fails. Uses no test framework, like tools/Versioning/Versioning.Tests.ps1.
#>
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'VsixPublisher.psm1') -Force

$script:failures = 0

function Test-Case([string] $Name, [scriptblock] $Body) {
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

$originalConfig = @'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <runtime>
    <assemblyBinding xmlns="urn:schemas-microsoft-com:asm.v1">
      <probing privatePath="lib\vsixpublisher;lib" />
      <dependentAssembly>
        <assemblyIdentity name="Newtonsoft.Json" publicKeyToken="30ad4fe6b2a6aeed" culture="neutral" />
        <bindingRedirect oldVersion="0.0.0.0-13.0.0.0" newVersion="13.0.0.0" />
      </dependentAssembly>
    </assemblyBinding>
  </runtime>
  <startup>
    <supportedRuntime version="v4.0" sku=".NETFramework,Version=v4.7.2" />
  </startup>
</configuration>
'@

# A stand-in for a Visual Studio installation's VsixPublisher.exe and the files beside it.
function New-FakeInstallation([string] $Root, [string] $Config = $originalConfig) {
    $bin = Join-Path $Root 'Bin'
    [void] (New-Item -ItemType Directory -Path (Join-Path $bin 'lib') -Force)
    Set-Content -LiteralPath (Join-Path $bin 'VsixPublisher.exe') -Value 'exe'
    Set-Content -LiteralPath (Join-Path $bin 'VsixCommandLine.dll') -Value 'dll'
    Set-Content -LiteralPath (Join-Path $bin 'lib\Other.dll') -Value 'lib'
    Set-Content -LiteralPath (Join-Path $bin 'Microsoft.VisualStudio.Setup.Common.dll') -Value 'setup'
    Set-Content -LiteralPath (Join-Path $bin 'VsixPublisher.exe.config') -Value $Config -Encoding utf8
    Join-Path $bin 'VsixPublisher.exe'
}

function New-TempFolder {
    $path = Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N'))
    [void] (New-Item -ItemType Directory -Path $path)
    $path
}

function Get-Redirects([string] $ConfigPath) {
    $config = [xml](Get-Content -Raw -LiteralPath $ConfigPath)
    $namespaces = [System.Xml.XmlNamespaceManager]::new($config.NameTable)
    $namespaces.AddNamespace('asm', 'urn:schemas-microsoft-com:asm.v1')
    @($config.SelectNodes('//asm:dependentAssembly', $namespaces) | ForEach-Object {
        $id = $_.SelectSingleNode('asm:assemblyIdentity', $namespaces)
        $r = $_.SelectSingleNode('asm:bindingRedirect', $namespaces)
        '{0}|{1}|{2}|{3}' -f $id.name, $id.publicKeyToken, $r.oldVersion, $r.newVersion
    })
}

Write-Host 'New-VsixPublisherCopy'

Test-Case 'copies the tool and its files, redirecting Microsoft.Identity.Client to the given version' {
    $root = New-TempFolder
    try {
        $publisher = New-FakeInstallation (Join-Path $root 'vs')
        $copy = New-VsixPublisherCopy -Publisher $publisher -Destination (Join-Path $root 'copy') -MsalVersion '4.87.0.0' 6>$null

        Assert-Equal (Join-Path $root 'copy\VsixPublisher.exe') $copy 'returned path'
        foreach ($file in 'VsixPublisher.exe', 'VsixCommandLine.dll', 'Microsoft.VisualStudio.Setup.Common.dll', 'lib\Other.dll', 'VsixPublisher.exe.config') {
            if (-not (Test-Path -LiteralPath (Join-Path $root "copy\$file"))) { throw "The copy lacks $file." }
        }
        $redirects = Get-Redirects (Join-Path $root 'copy\VsixPublisher.exe.config')
        Assert-Equal 2 $redirects.Count 'redirect count'
        Assert-Equal 'Newtonsoft.Json|30ad4fe6b2a6aeed|0.0.0.0-13.0.0.0|13.0.0.0' $redirects[0] 'existing redirect'
        Assert-Equal 'Microsoft.Identity.Client|0a613f4dd989e8ae|0.0.0.0-4.87.0.0|4.87.0.0' $redirects[1] 'added redirect'
    }
    finally { Remove-Item -LiteralPath $root -Recurse -Force }
}

Test-Case 'leaves the installation, including its configuration, untouched' {
    $root = New-TempFolder
    try {
        $publisher = New-FakeInstallation (Join-Path $root 'vs')
        $before = Get-Content -Raw -LiteralPath "$publisher.config"
        New-VsixPublisherCopy -Publisher $publisher -Destination (Join-Path $root 'copy') -MsalVersion '4.87.0.0' 6>$null | Out-Null
        Assert-Equal $before (Get-Content -Raw -LiteralPath "$publisher.config") 'installed config'
    }
    finally { Remove-Item -LiteralPath $root -Recurse -Force }
}

Test-Case 'copies a configuration that already redirects the assembly unchanged' {
    $root = New-TempFolder
    try {
        $config = $originalConfig.Replace('  </runtime>', @'
    <assemblyBinding xmlns="urn:schemas-microsoft-com:asm.v1">
      <dependentAssembly>
        <assemblyIdentity name="Microsoft.Identity.Client" publicKeyToken="0a613f4dd989e8ae" culture="neutral" />
        <bindingRedirect oldVersion="0.0.0.0-4.90.0.0" newVersion="4.90.0.0" />
      </dependentAssembly>
    </assemblyBinding>
  </runtime>
'@)
        $publisher = New-FakeInstallation (Join-Path $root 'vs') $config
        New-VsixPublisherCopy -Publisher $publisher -Destination (Join-Path $root 'copy') -MsalVersion '4.87.0.0' 6>$null | Out-Null
        $redirects = Get-Redirects (Join-Path $root 'copy\VsixPublisher.exe.config')
        Assert-Equal 2 $redirects.Count 'redirect count'
        Assert-Equal 'Microsoft.Identity.Client|0a613f4dd989e8ae|0.0.0.0-4.90.0.0|4.90.0.0' $redirects[1] 'existing MSAL redirect'
    }
    finally { Remove-Item -LiteralPath $root -Recurse -Force }
}

Test-Case 'adds the runtime section to a configuration that has none' {
    $root = New-TempFolder
    try {
        $publisher = New-FakeInstallation (Join-Path $root 'vs') "<?xml version=`"1.0`"?><configuration></configuration>"
        New-VsixPublisherCopy -Publisher $publisher -Destination (Join-Path $root 'copy') -MsalVersion '4.87.0.0' 6>$null | Out-Null
        $redirects = Get-Redirects (Join-Path $root 'copy\VsixPublisher.exe.config')
        Assert-Equal 'Microsoft.Identity.Client|0a613f4dd989e8ae|0.0.0.0-4.87.0.0|4.87.0.0' ($redirects -join ';') 'redirects'
    }
    finally { Remove-Item -LiteralPath $root -Recurse -Force }
}

Test-Case 'reads the version of the Microsoft.Identity.Client the tool ships when none is given' {
    $root = New-TempFolder
    try {
        $publisher = New-FakeInstallation (Join-Path $root 'vs')
        # Any managed assembly will do as a stand-in; its version is the one that must be read.
        $stand = [System.Linq.Enumerable].Assembly.Location
        $expected = [System.Reflection.AssemblyName]::GetAssemblyName($stand).Version.ToString()
        Copy-Item -LiteralPath $stand -Destination (Join-Path (Split-Path $publisher) 'lib\Microsoft.Identity.Client.dll')
        New-VsixPublisherCopy -Publisher $publisher -Destination (Join-Path $root 'copy') 6>$null | Out-Null
        $redirects = Get-Redirects (Join-Path $root 'copy\VsixPublisher.exe.config')
        Assert-Equal "Microsoft.Identity.Client|0a613f4dd989e8ae|0.0.0.0-$expected|$expected" $redirects[1] 'added redirect'
    }
    finally { Remove-Item -LiteralPath $root -Recurse -Force }
}

Test-Case 'fails when the tool or its files are missing, or the destination is taken' {
    $root = New-TempFolder
    try {
        Assert-Throws { New-VsixPublisherCopy -Publisher (Join-Path $root 'none\VsixPublisher.exe') -Destination (Join-Path $root 'c1') -MsalVersion '4.87.0.0' } 'not found'

        $publisher = New-FakeInstallation (Join-Path $root 'vs')
        Remove-Item -LiteralPath (Join-Path (Split-Path $publisher) 'VsixCommandLine.dll')
        Assert-Throws { New-VsixPublisherCopy -Publisher $publisher -Destination (Join-Path $root 'c2') -MsalVersion '4.87.0.0' } 'VsixCommandLine.dll is missing'

        $publisher = New-FakeInstallation (Join-Path $root 'vs2')
        Assert-Throws { New-VsixPublisherCopy -Publisher $publisher -Destination (Join-Path $root 'c3') } 'nothing to redirect to'

        $publisher = New-FakeInstallation (Join-Path $root 'vs3')
        New-VsixPublisherCopy -Publisher $publisher -Destination (Join-Path $root 'c4') -MsalVersion '4.87.0.0' 6>$null | Out-Null
        Assert-Throws { New-VsixPublisherCopy -Publisher $publisher -Destination (Join-Path $root 'c4') -MsalVersion '4.87.0.0' } 'already holds'
    }
    finally { Remove-Item -LiteralPath $root -Recurse -Force }
}

if ($script:failures -gt 0) { Write-Host "$($script:failures) test(s) failed."; exit 1 }
Write-Host 'All tests passed.'
