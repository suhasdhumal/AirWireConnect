<#
.SYNOPSIS
  Machine-wide setup for AWC (AirWireConnect). The AWC installer runs this once, as administrator.

.DESCRIPTION
  Install:
    - trusts the certificate that signed this release's AWC screen driver (its private key was
      deleted when the release was built, so it cannot sign anything else);
    - removes the old PadBridge/SecondScreen driver and its leftovers;
    - installs the AWC virtual display driver and creates its device, switched off until you connect;
    - registers two SYSTEM tasks, "AWC DisplayOn" and "AWC DisplayOff", which only switch that
      device on and off, and which signed-in users may start (so AWC never needs admin again);
    - allows AWC through Windows Firewall on Private networks only (TCP 7878 and 7881, UDP 7879).
  Uninstall: undoes all of that.
  Log: %ProgramData%\AWC\setup.log
#>
#Requires -RunAsAdministrator
param(
    [Parameter(Mandatory)] [ValidateSet('Install', 'Uninstall')] [string] $Action,
    [Parameter(Mandatory)] [string] $AppDir
)
$ErrorActionPreference = 'Stop'
$HardwareId = 'Root\AwcIdd'
$LegacyHardwareId = 'Root\SecondScreenIdd'
$RegKey = 'HKLM:\SOFTWARE\AWC'
$LogDir = Join-Path $env:ProgramData 'AWC'
New-Item -ItemType Directory -Force $LogDir | Out-Null
Start-Transcript -Path (Join-Path $LogDir 'setup.log') -Append | Out-Null

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;

public static class AwcDevSetup
{
    [StructLayout(LayoutKind.Sequential)]
    struct SP_DEVINFO_DATA { public int cbSize; public Guid ClassGuid; public int DevInst; public IntPtr Reserved; }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiGetINFClassW(string inf, out Guid classGuid, StringBuilder className, int size, IntPtr required);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern IntPtr SetupDiCreateDeviceInfoList(ref Guid classGuid, IntPtr hwnd);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiCreateDeviceInfoW(IntPtr set, string name, ref Guid classGuid, string desc, IntPtr hwnd, int flags, ref SP_DEVINFO_DATA data);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool SetupDiSetDeviceRegistryPropertyW(IntPtr set, ref SP_DEVINFO_DATA data, int property, byte[] buffer, int size);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiCallClassInstaller(int function, IntPtr set, ref SP_DEVINFO_DATA data);
    [DllImport("setupapi.dll", SetLastError = true)]
    static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
    [DllImport("newdev.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool UpdateDriverForPlugAndPlayDevicesW(IntPtr hwnd, string hardwareId, string inf, int flags, out bool reboot);

    const int DICD_GENERATE_ID = 1, SPDRP_HARDWAREID = 1, DIF_REGISTERDEVICE = 0x19, INSTALLFLAG_FORCE = 1;

    /// Creates a root-enumerated device with this hardware ID (what "devcon install" does).
    public static void CreateRootDevice(string inf, string hardwareId)
    {
        Guid cls;
        var name = new StringBuilder(64);
        if (!SetupDiGetINFClassW(inf, out cls, name, name.Capacity, IntPtr.Zero)) throw new System.ComponentModel.Win32Exception();
        IntPtr set = SetupDiCreateDeviceInfoList(ref cls, IntPtr.Zero);
        if (set == new IntPtr(-1)) throw new System.ComponentModel.Win32Exception();
        try
        {
            var data = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf(typeof(SP_DEVINFO_DATA)) };
            if (!SetupDiCreateDeviceInfoW(set, name.ToString(), ref cls, null, IntPtr.Zero, DICD_GENERATE_ID, ref data))
                throw new System.ComponentModel.Win32Exception();
            byte[] ids = Encoding.Unicode.GetBytes(hardwareId + "\0\0");
            if (!SetupDiSetDeviceRegistryPropertyW(set, ref data, SPDRP_HARDWAREID, ids, ids.Length))
                throw new System.ComponentModel.Win32Exception();
            if (!SetupDiCallClassInstaller(DIF_REGISTERDEVICE, set, ref data))
                throw new System.ComponentModel.Win32Exception();
        }
        finally { SetupDiDestroyDeviceInfoList(set); }
    }

    /// Installs the driver on every device with this hardware ID. Returns true if Windows wants a restart.
    public static bool UpdateDriver(string inf, string hardwareId)
    {
        bool reboot;
        if (!UpdateDriverForPlugAndPlayDevicesW(IntPtr.Zero, hardwareId, inf, INSTALLFLAG_FORCE, out reboot))
            throw new System.ComponentModel.Win32Exception();
        return reboot;
    }
}
'@

function Get-DevicesByHardwareId([string] $Id) {
    Get-PnpDevice -ErrorAction SilentlyContinue | Where-Object { $_.HardwareID -contains $Id }
}

function Remove-DriverPackages([string] $InfName) {
    Get-WindowsDriver -Online -ErrorAction SilentlyContinue |
        Where-Object { (Split-Path $_.OriginalFileName -Leaf) -eq $InfName } |
        ForEach-Object { pnputil.exe /delete-driver $_.Driver /uninstall /force | Out-Host }
}

function Remove-Legacy {
    # PadBridge / SecondScreen, the project's earlier names.
    foreach ($d in Get-DevicesByHardwareId $LegacyHardwareId) { pnputil.exe /remove-device $d.InstanceId | Out-Host }
    Remove-DriverPackages 'secondscreenidd.inf'
    foreach ($store in 'Root', 'TrustedPublisher', 'My') {
        Get-ChildItem "Cert:\LocalMachine\$store" | Where-Object Subject -eq 'CN=PadBridge local driver signing' | Remove-Item
    }
    foreach ($t in 'PadBridge Wired', 'PadBridge Wireless', 'PadBridge Stop', 'PadBridge App', 'PadBridge Tray',
                   'PadBridge DisplayOn', 'PadBridge DisplayOff') {
        Unregister-ScheduledTask -TaskName $t -Confirm:$false -ErrorAction SilentlyContinue
    }
    Get-NetFirewallRule -DisplayName 'PadBridge*' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    # Older hand-built copies of the app started from each user's Startup folder.
    foreach ($profile in Get-ChildItem 'C:\Users' -Directory -ErrorAction SilentlyContinue) {
        $startup = Join-Path $profile.FullName 'AppData\Roaming\Microsoft\Windows\Start Menu\Programs\Startup'
        Remove-Item (Join-Path $startup 'PadBridge.lnk'), (Join-Path $startup 'AWC.lnk') -ErrorAction SilentlyContinue
    }
    Get-Process PadBridge, SecondScreenHost -ErrorAction SilentlyContinue | Stop-Process -Force
    Get-Process AWC -ErrorAction SilentlyContinue |
        Where-Object { $_.Path -and -not $_.Path.StartsWith($AppDir, [StringComparison]::OrdinalIgnoreCase) } |
        Stop-Process -Force
}

function Remove-Awc {
    foreach ($d in Get-DevicesByHardwareId $HardwareId) { pnputil.exe /remove-device $d.InstanceId | Out-Host }
    Remove-DriverPackages 'awcidd.inf'
    $thumb = (Get-ItemProperty $RegKey -ErrorAction SilentlyContinue).DriverCertThumbprint
    if ($thumb) {
        foreach ($store in 'Root', 'TrustedPublisher') { Remove-Item "Cert:\LocalMachine\$store\$thumb" -ErrorAction SilentlyContinue }
    }
    foreach ($t in 'AWC DisplayOn', 'AWC DisplayOff') { Unregister-ScheduledTask -TaskName $t -Confirm:$false -ErrorAction SilentlyContinue }
    Get-NetFirewallRule -Group 'AWC (AirWireConnect)' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    Remove-Item $RegKey -Recurse -ErrorAction SilentlyContinue
}

try {
    if ($Action -eq 'Uninstall') {
        Remove-Awc
        Write-Host 'AWC machine setup removed.'
        return
    }

    $driverDir = Join-Path $AppDir 'driver'
    $inf = Join-Path $driverDir 'AwcIdd.inf'
    $cer = Join-Path $driverDir 'AwcIdd.cer'

    Remove-Legacy

    # Remove the previous release's certificate before trusting this one.
    $old = (Get-ItemProperty $RegKey -ErrorAction SilentlyContinue).DriverCertThumbprint
    if ($old) { foreach ($store in 'Root', 'TrustedPublisher') { Remove-Item "Cert:\LocalMachine\$store\$old" -ErrorAction SilentlyContinue } }
    $cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 $cer
    foreach ($store in 'Root', 'TrustedPublisher') { Import-Certificate -FilePath $cer -CertStoreLocation "Cert:\LocalMachine\$store" | Out-Null }
    New-Item $RegKey -Force | Out-Null
    Set-ItemProperty $RegKey DriverCertThumbprint $cert.Thumbprint

    pnputil.exe /add-driver $inf /install | Out-Host
    if (-not (Get-DevicesByHardwareId $HardwareId)) { [AwcDevSetup]::CreateRootDevice($inf, $HardwareId) }
    $reboot = [AwcDevSetup]::UpdateDriver($inf, $HardwareId)

    $device = Get-DevicesByHardwareId $HardwareId | Select-Object -First 1
    if (-not $device) { throw 'The AWC screen device was not created. See C:\Windows\INF\setupapi.dev.log.' }
    $id = $device.InstanceId
    Set-ItemProperty $RegKey DisplayInstanceId $id
    Set-ItemProperty $RegKey InstallDir $AppDir

    # The screen appears only while AWC is connected.
    pnputil.exe /disable-device $id | Out-Host

    $sys = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest
    $set = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit (New-TimeSpan -Minutes 2)
    Register-ScheduledTask -TaskName 'AWC DisplayOn' -Principal $sys -Settings $set -Force `
        -Action (New-ScheduledTaskAction -Execute 'pnputil.exe' -Argument "/enable-device `"$id`"") | Out-Null
    Register-ScheduledTask -TaskName 'AWC DisplayOff' -Principal $sys -Settings $set -Force `
        -Action (New-ScheduledTaskAction -Execute 'pnputil.exe' -Argument "/disable-device `"$id`"") | Out-Null
    # Signed-in users may run these two tasks, nothing else. They do only what their action says.
    $svc = New-Object -ComObject Schedule.Service
    $svc.Connect()
    foreach ($t in 'AWC DisplayOn', 'AWC DisplayOff') {
        $svc.GetFolder('\').GetTask($t).SetSecurityDescriptor('D:(A;;FA;;;SY)(A;;FA;;;BA)(A;;GRGX;;;AU)', 0)
    }

    Get-NetFirewallRule -Group 'AWC (AirWireConnect)' -ErrorAction SilentlyContinue | Remove-NetFirewallRule
    $exe = Join-Path $AppDir 'AWC.exe'
    New-NetFirewallRule -DisplayName 'AWC (AirWireConnect) - tablet connection' -Group 'AWC (AirWireConnect)' -Direction Inbound `
        -Program $exe -Protocol TCP -LocalPort 7878 -Profile Private -Action Allow | Out-Null
    New-NetFirewallRule -DisplayName 'AWC (AirWireConnect) - tablet discovery' -Group 'AWC (AirWireConnect)' -Direction Inbound `
        -Program $exe -Protocol UDP -LocalPort 7879 -Profile Private -Action Allow | Out-Null

    # Used only while AWC shows its QR code for devices without the app.
    New-NetFirewallRule -DisplayName 'AWC (AirWireConnect) - browser connection' -Group 'AWC (AirWireConnect)' -Direction Inbound `
        -Program $exe -Protocol TCP -LocalPort 7881 -RemoteAddress LocalSubnet -Profile Private -Action Allow | Out-Null

    if ($reboot) { Write-Warning 'Windows needs a restart to finish installing the AWC screen.' ; exit 3010 }
    Write-Host 'AWC machine setup done.'
}
catch {
    Write-Error $_
    exit 1
}
finally {
    Stop-Transcript | Out-Null
}
