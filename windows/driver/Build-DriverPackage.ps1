<#
.SYNOPSIS
  Builds, catalogs and signs the AWC screen driver into a folder the installer ships. Used by CI.

.DESCRIPTION
  Without -PfxPath, signs with a throwaway self-signed certificate whose private key is deleted
  before the script ends, and writes its public part (AwcIdd.cer) next to the driver. The AWC
  installer trusts that certificate on the user's PC so Windows accepts this exact driver build.
  With -PfxPath (a real code-signing certificate from repository secrets), signs with that instead.

.EXAMPLE
  .\Build-DriverPackage.ps1 -OutDir ..\..\out\payload\driver
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $OutDir,
    [string] $PfxPath,
    [string] $PfxPassword,
    [string] $KitsRoot = "${env:ProgramFiles(x86)}\Windows Kits\10"
)
$ErrorActionPreference = 'Stop'

function Find-KitTool([string] $Name, [string] $Arch) {
    $tool = Get-ChildItem -Path "$KitsRoot\bin" -Recurse -Filter $Name -ErrorAction SilentlyContinue |
        Where-Object { $_.Directory.Name -eq $Arch } | Sort-Object FullName | Select-Object -Last 1
    if (-not $tool) { throw "$Name ($Arch) not found under $KitsRoot. Install the Windows SDK and WDK." }
    $tool.FullName
}
function Invoke-Tool([string] $Exe, [string[]] $Arguments) {
    & $Exe @Arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "$(Split-Path $Exe -Leaf) failed with exit code $LASTEXITCODE" }
}

$msbuild = & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vswhere.exe" -latest -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' | Select-Object -First 1
if (-not $msbuild) { throw 'MSBuild not found.' }
Invoke-Tool $msbuild @((Join-Path $PSScriptRoot 'AwcIdd\AwcIdd.vcxproj'), '/p:Configuration=Release', '/p:Platform=x64', '/m', '/nologo')

$dll = Get-ChildItem (Join-Path $PSScriptRoot 'AwcIdd') -Recurse -Filter AwcIdd.dll | Where-Object FullName -match 'Release' | Select-Object -First 1
if (-not $dll) { throw 'AwcIdd.dll was not built.' }

New-Item -ItemType Directory -Force $OutDir | Out-Null
Get-ChildItem $OutDir | Remove-Item -Force
Copy-Item $dll.FullName $OutDir
Copy-Item (Join-Path $PSScriptRoot 'AwcIdd\AwcIdd.inf') $OutDir

$signtool = Find-KitTool 'signtool.exe' 'x64'
$inf2cat = Find-KitTool 'Inf2Cat.exe' 'x86'
Invoke-Tool $inf2cat @("/driver:$OutDir", '/os:10_X64', '/uselocaltime')

$timestamp = @('/tr', 'http://timestamp.digicert.com', '/td', 'SHA256')
if ($PfxPath) {
    $sign = @('sign', '/f', $PfxPath, '/p', $PfxPassword, '/fd', 'SHA256') + $timestamp
    Invoke-Tool $signtool ($sign + (Join-Path $OutDir 'AwcIdd.dll'))
    Invoke-Tool $signtool ($sign + (Join-Path $OutDir 'AwcIdd.cat'))
    $c = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2($PfxPath, $PfxPassword)
    [IO.File]::WriteAllBytes((Join-Path $OutDir 'AwcIdd.cer'), $c.Export('Cert'))
}
else {
    $cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject 'CN=AWC driver signing (one release only)' `
        -CertStoreLocation Cert:\CurrentUser\My -HashAlgorithm SHA256 -KeyExportPolicy NonExportable `
        -NotAfter (Get-Date).AddYears(10)
    try {
        Export-Certificate -Cert $cert -FilePath (Join-Path $OutDir 'AwcIdd.cer') | Out-Null
        $sign = @('sign', '/s', 'My', '/sha1', $cert.Thumbprint, '/fd', 'SHA256') + $timestamp
        Invoke-Tool $signtool ($sign + (Join-Path $OutDir 'AwcIdd.dll'))
        Invoke-Tool $signtool ($sign + (Join-Path $OutDir 'AwcIdd.cat'))
    }
    finally {
        # The private key never leaves this build.
        Remove-Item "Cert:\CurrentUser\My\$($cert.Thumbprint)" -DeleteKey
    }
}
Get-ChildItem $OutDir | Format-Table Name, Length | Out-Host
