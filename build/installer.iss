; Per-user installation, no administrator rights needed. Built by release.ps1.
#define AppName "Roblox Account Manager"
#define AppExe "RobloxAccountManager.exe"

[Setup]
AppId={{7B0C6B0E-3C1C-4F55-9C0B-6D2F6B6F0A51}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppName}
DefaultDirName={localappdata}\Programs\RobloxAccountManager
DisableProgramGroupPage=yes
DisableDirPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#OutputDir}
OutputBaseFilename=RobloxAccountManager-Setup-{#AppVersion}
SetupIconFile=..\src\Ram.App\Assets\app.ico
UninstallDisplayIcon={app}\{#AppExe}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=no

[Languages]
Name: "de"; MessagesFile: "compiler:Languages\German.isl"

[Tasks]
Name: "desktopicon"; Description: "Symbol auf dem Desktop anlegen"; Flags: unchecked

[InstallDelete]
; Files of an older version must not mix with the new ones.
Type: filesandordirs; Name: "{app}\*"; Check: IsOwnFolder

[UninstallDelete]
Type: dirifempty; Name: "{app}"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\docs\Anleitung.html"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\{#AppName} Anleitung"; Filename: "{app}\Anleitung.html"
Name: "{userprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{userdesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
; The app writes this value itself when "Mit Windows starten" is on; remove it on uninstall.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "RobloxAccountManager"; Flags: uninsdeletevalue

[Run]
Filename: "{app}\{#AppExe}"; Description: "{#AppName} starten"; Flags: nowait postinstall skipifsilent

[Code]
{ Only ever empty the folder of an earlier installation, never one with other files in it. }
function IsOwnFolder: Boolean;
begin
  Result := (CompareText(ExtractFileName(RemoveBackslash(ExpandConstant('{app}'))), 'RobloxAccountManager') = 0) and FileExists(ExpandConstant('{app}\{#AppExe}'));
end;

{ The window and the guard run from the same file, so both have to end before it can be replaced. Data is saved at once, nothing is lost. }
procedure StopApp;
var Code: Integer;
begin
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#AppExe}', '', SW_HIDE, ewWaitUntilTerminated, Code);
  if Code = 0 then Sleep(800);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopApp;
  Result := '';
end;

procedure CurUninstallStepChanged(Step: TUninstallStep);
var Data: String;
begin
  if Step = usUninstall then StopApp;
  if Step = usPostUninstall then
  begin
    Data := ExpandConstant('{localappdata}\RobloxAccountManager');
    { Silent uninstall always keeps the accounts. }
    if DirExists(Data) and (SuppressibleMsgBox('Sollen auch deine gespeicherten Accounts, Einstellungen und Sicherungen gelöscht werden?' + #13#10#13#10 +
      'Mit "Nein" bleiben sie erhalten, falls du die App wieder installierst.', mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES) then
      DelTree(Data, True, True, True);
  end;
end;