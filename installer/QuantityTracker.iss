; Inno Setup 6 script for Quantity Control Center.
; Build with:  build\publish.ps1 -Installer
; or manually: ISCC.exe /DAppVersion=1.0.0 /DPublishDir=..\artifacts\publish\win-x64 installer\QuantityTracker.iss
;
; Program files go to Program Files (read-only for users). All mutable data - database, logs,
; backups, exports - lives in %LOCALAPPDATA%\QuantityTracker (or QUANTITYTRACKER_DATA_DIR), so it
; survives upgrades and is never written under Program Files.

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish\win-x64"
#endif

#define AppName "Quantity Control Center"
#define AppExe "QuantityTracker.exe"

[Setup]
AppId={{6F0B7C1E-3E4B-4C55-9B8F-2F6E1B7A9C41}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
DefaultDirName={autopf}\QuantityTracker
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
OutputDir=..\artifacts\installer
OutputBaseFilename=QuantityTracker-Setup-{#AppVersion}-x64
SetupIconFile=..\src\QuantityTracker.Desktop\Assets\app.ico
UninstallDisplayIcon={app}\{#AppExe}
Compression=lzma2/max
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=admin
MinVersion=10.0.17763
WizardStyle=modern
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "simicon"; Description: "Create a shortcut for Simulation mode (training / testing without hardware)"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\{#AppName} (Simulation)"; Filename: "{app}\{#AppExe}"; Parameters: "--simulation"; Tasks: simicon
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; Remove the per-user auto-start entry if the app created one (Settings > Start automatically).
Filename: "{sys}\reg.exe"; Parameters: "delete HKCU\Software\Microsoft\Windows\CurrentVersion\Run /v QuantityControlCenter /f"; Flags: runhidden; RunOnceId: "RemoveAutoStart"

; Note: the database in %LOCALAPPDATA%\QuantityTracker is intentionally NOT removed on uninstall.
