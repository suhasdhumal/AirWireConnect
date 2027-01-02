; Inno Setup 6 script for the AWC (AirWireConnect) Windows installer.
; Built by .github/workflows/ci.yml:  ISCC /DAppVersion=2.1.0 /DPayload=<staging dir> AWC.iss
; The staging dir holds AWC.exe (self-contained), AWC.apk (the Android app AWC offers to devices), driver\AwcIdd.{dll,inf,cat,cer} and setup.ps1.

#ifndef AppVersion
  #define AppVersion "2.1.0"
#endif
#ifndef Payload
  #define Payload "..\..\out\payload"
#endif

[Setup]
AppId={{6F1C2B8E-5A47-4E8B-9B0C-7A3E2D41C5AA}
AppName=AWC (AirWireConnect)
AppVersion={#AppVersion}
AppVerName=AWC {#AppVersion}
AppPublisher=AWC open-source project
AppPublisherURL=https://github.com/suhasdhumal/AirWireConnect
AppSupportURL=https://github.com/suhasdhumal/AirWireConnect/issues
DefaultDirName={autopf}\AWC
DefaultGroupName=AWC
DisableProgramGroupPage=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.18362
SetupIconFile=..\..\brand\AWC.ico
UninstallDisplayIcon={app}\AWC.exe
UninstallDisplayName=AWC (AirWireConnect)
LicenseFile=..\..\LICENSE
WizardStyle=modern
OutputDir=..\..\out
OutputBaseFilename=AWC-Setup-{#AppVersion}-x64
Compression=lzma2/max
SolidCompression=yes
CloseApplications=force
RestartIfNeededByRun=yes

[Tasks]
Name: "startup"; Description: "Start AWC in the tray when I sign in"; GroupDescription: "Options:"

[Files]
Source: "{#Payload}\AWC.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Payload}\AWC.apk"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist
Source: "{#Payload}\setup.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Payload}\driver\*"; DestDir: "{app}\driver"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\AWC"; Filename: "{app}\AWC.exe"; Comment: "Use a tablet or phone as an extra screen"
Name: "{commonstartup}\AWC"; Filename: "{app}\AWC.exe"; Parameters: "/tray"; Tasks: startup

[Run]
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; \
  Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\setup.ps1"" -Action Install -AppDir ""{app}"""; \
  StatusMsg: "Installing the AWC screen driver..."; Flags: runhidden waituntilterminated
Filename: "{app}\AWC.exe"; Description: "Open AWC now"; Flags: postinstall nowait skipifsilent runasoriginaluser

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/IM AWC.exe /F"; Flags: runhidden; RunOnceId: "StopAwc"
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; \
  Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\setup.ps1"" -Action Uninstall -AppDir ""{app}"""; \
  Flags: runhidden waituntilterminated; RunOnceId: "RemoveMachineSetup"

[Code]
function InitializeSetup(): Boolean;
var
  Code: Integer;
begin
  { An older AWC may be running from the tray; it holds files we replace. }
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM AWC.exe /F', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Result := True;
end;
