; Inno Setup script for BatteryBar. Build it with release.ps1 (it passes AppVersion).
; Per-user install (no admin rights): %LOCALAPPDATA%\Programs\BatteryBar

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#define AppName "BatteryBar"
#define AppExe "BatteryBar.exe"

[Setup]
AppId={{6F2B8E4A-3C1D-4B7E-9A5F-0D8C2E1B7A93}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=BatteryBar
VersionInfoVersion={#AppVersion}
VersionInfoDescription={#AppName} Setup
DefaultDirName={autopf}\{#AppName}
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
PrivilegesRequired=lowest
OutputDir=..\dist
OutputBaseFilename=BatteryBar-Setup-{#AppVersion}
SetupIconFile=..\res\app.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
WizardStyle=modern dynamic
Compression=lzma2/ultra
SolidCompression=yes
MinVersion=10.0
ArchitecturesAllowed=x64compatible arm64
ShowLanguageDialog=no
LanguageDetectionMethod=uilanguage
CloseApplications=no

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"

[CustomMessages]
en.StartWithWindows=Start BatteryBar with Windows
es.StartWithWindows=Iniciar BatteryBar con Windows
en.DesktopIcon=Create a desktop shortcut
es.DesktopIcon=Crear un acceso directo en el escritorio
en.Options=Options:
es.Options=Opciones:

[Tasks]
Name: "startup"; Description: "{cm:StartWithWindows}"; GroupDescription: "{cm:Options}"
Name: "desktopicon"; Description: "{cm:DesktopIcon}"; GroupDescription: "{cm:Options}"; Flags: unchecked

[Files]
Source: "..\bin\{#AppExe}"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#AppName}"; ValueData: """{app}\{#AppExe}"""; Tasks: startup; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\BatteryBar"; Flags: uninsdeletekey

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: filesandordirs; Name: "{localappdata}\BatteryBar"
Type: dirifempty; Name: "{app}"

[Code]
procedure KillApp();
var
  Code: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#AppExe}', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Sleep(400);
end;

// Close a running BatteryBar before replacing its files.
function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  KillApp();
  Result := '';
end;

// If "Start with Windows" is unticked on an update, remove a value left by a previous install.
procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssPostInstall) and not WizardIsTaskSelected('startup') then
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', '{#AppName}');
end;

function InitializeUninstall(): Boolean;
begin
  KillApp();
  Result := True;
end;

// Remove the tray-icon entries Windows stored for BatteryBar (HKCU\Control Panel\NotifyIconSettings).
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Names: TArrayOfString;
  I: Integer;
  Path, Exe: String;
begin
  if CurUninstallStep <> usPostUninstall then Exit;
  Exe := Lowercase(ExpandConstant('{app}\{#AppExe}'));
  if RegGetSubkeyNames(HKCU, 'Control Panel\NotifyIconSettings', Names) then
    for I := 0 to GetArrayLength(Names) - 1 do
      if RegQueryStringValue(HKCU, 'Control Panel\NotifyIconSettings\' + Names[I], 'ExecutablePath', Path) then
        if Lowercase(Path) = Exe then
          RegDeleteKeyIncludingSubkeys(HKCU, 'Control Panel\NotifyIconSettings\' + Names[I]);
end;
