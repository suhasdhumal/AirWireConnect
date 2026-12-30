<#
.SYNOPSIS
  Signs and installs (or removes) the PadBridge virtual display driver on THIS PC.

.DESCRIPTION
  Install: creates a one-off self-signed code-signing certificate, trusts it on this PC, signs the
  driver and its catalog, deletes the private key, then creates the virtual display device.
  Does not touch boot settings: it never turns on test signing or changes Secure Boot.

.EXAMPLE
  .\Install-Driver.ps1 -PackageDir .\SecondScreenIdd\x64\Release
.EXAMPLE
  .\Install-Driver.ps1 -Uninstall
#>
#Requires -RunAsAdministrator
[CmdletBinding(DefaultParameterSetName = 'Install')]
param(
    # Folder holding the built SecondScreenIdd.dll.
    [Parameter(Mandatory, ParameterSetName = 'Install')] [string] $PackageDir,
    [Parameter(Mandatory, ParameterSetName = 'Uninstall')] [switch] $Uninstall,
    [string] $KitsRoot = "${env:ProgramFiles(x86)}\Windows Kits\10"
)
$ErrorActionPreference = 'Stop'
$HardwareId = 'Root\SecondScreenIdd'
$Subject    = 'CN=PadBridge local driver signing'

function Find-KitTool([string] $Name, [string] $Arch) {
    $tool = Get-ChildItem -Path "$KitsRoot\bin", "$KitsRoot\Tools" -Recurse -Filter $Name -ErrorAction SilentlyContinue |
        Where-Object { $_.Directory.Name -eq $Arch } | Sort-Object FullName | Select-Object -Last 1
    if (-not $tool) { throw "$Name ($Arch) not found under $KitsRoot. Install the Windows SDK and WDK." }
    $tool.FullName
}
function Invoke-Tool([string] $Exe, [string[]] $Arguments) {
    & $Exe @Arguments | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "$(Split-Path $Exe -Leaf) failed with exit code $LASTEXITCODE" }
}
function Remove-PadBridgeCert {
    foreach ($store in 'My', 'Root', 'TrustedPublisher') {
        Get-ChildItem "Cert:\LocalMachine\$store" | Where-Object Subject -eq $Subject | Remove-Item
    }
}

$devcon = Find-KitTool 'devcon.exe' 'x64'

if ($Uninstall) {
    & $devcon remove $HardwareId | Out-Host
    # Remove only driver packages whose original INF name is ours.
    Get-WindowsDriver -Online | Where-Object { (Split-Path $_.OriginalFileName -Leaf) -eq 'secondscreenidd.inf' } |
        ForEach-Object { Invoke-Tool 'pnputil.exe' @('/delete-driver', $_.Driver, '/uninstall') }
    Remove-PadBridgeCert
    Write-Host 'PadBridge driver, driver package and certificate removed.'
    return
}

$signtool = Find-KitTool 'signtool.exe' 'x64'
$inf2cat  = Find-KitTool 'Inf2Cat.exe' 'x86'

$dll = Get-ChildItem $PackageDir -Recurse -Filter SecondScreenIdd.dll | Select-Object -First 1
if (-not $dll) { throw "SecondScreenIdd.dll not found in $PackageDir. Build the driver first." }

# Inf2Cat rejects stray files, so stage exactly the driver and its INF.
$stage = Join-Path $env:TEMP "PadBridgeDriver-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $stage | Out-Null
Copy-Item $dll.FullName $stage
Copy-Item (Join-Path $PSScriptRoot 'SecondScreenIdd\SecondScreenIdd.inf') $stage

Remove-PadBridgeCert
$cert = New-SelfSignedCertificate -Type CodeSigningCert -Subject $Subject -CertStoreLocation Cert:\LocalMachine\My `
    -HashAlgorithm SHA256 -KeyExportPolicy NonExportable -NotAfter (Get-Date).AddYears(5)
try {
    $cer = Join-Path $stage 'cert.cer'
    Export-Certificate -Cert $cert -FilePath $cer | Out-Null
    foreach ($store in 'Root', 'TrustedPublisher') {
        Import-Certificate -FilePath $cer -CertStoreLocation "Cert:\LocalMachine\$store" | Out-Null
    }
    Remove-Item $cer

    $sign = @('sign', '/v', '/sm', '/s', 'My', '/sha1', $cert.Thumbprint, '/fd', 'SHA256')
    Invoke-Tool $signtool ($sign + (Join-Path $stage 'SecondScreenIdd.dll'))
    Invoke-Tool $inf2cat  @("/driver:$stage", '/os:10_X64', '/uselocaltime')
    Invoke-Tool $signtool ($sign + (Join-Path $stage 'SecondScreenIdd.cat'))
}
finally {
    # The certificate is now a trusted root on this PC, so its private key must not survive.
    Remove-Item "Cert:\LocalMachine\My\$($cert.Thumbprint)" -DeleteKey
}

# devcon 'install' always adds a device, so reuse an existing one on re-install.
$existing = & $devcon find $HardwareId | Select-String 'ROOT\\'
$verb = if ($existing) { 'update' } else { 'install' }
& $devcon $verb (Join-Path $stage 'SecondScreenIdd.inf') $HardwareId | Out-Host
if ($LASTEXITCODE -gt 1) { throw "devcon $verb failed with exit code $LASTEXITCODE. See C:\Windows\INF\setupapi.dev.log." }
if ($LASTEXITCODE -eq 1) { Write-Warning 'Windows needs a restart to finish.' }
Write-Host 'Installed. Open Settings > System > Display and choose "Extend these displays".'
