; Build with Inno Setup 6+. Publish first: chattingapp\scripts\publish-installer.ps1

#define MyAppName "TS3 Messenger"
#define MyAppVersion "1.0.13"
#define MyAppPublisher "TS-3"
#define MyAppExeName "Ts3Messenger.exe"
#define MyHelperExeName "ScreenHelper.exe"

[Setup]
AppId={{A8B3C9D1-4F2E-4A5B-9C8D-1E2F3A4B5C6D}}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
DefaultDirName={autopf}\TS3 Messenger
DefaultGroupName={#MyAppName}
OutputDir=..\dist\installer
OutputBaseFilename=TS3Messenger-Setup
Compression=lzma2
SolidCompression=yes
PrivilegesRequired=admin
ArchitecturesInstallIn64BitMode=x64
UsePreviousAppDir=yes
DisableDirPage=auto
; Close apps that lock files under {app}, then overwrite (upgrade).
CloseApplications=force
CloseApplicationsFilter={#MyAppExeName},{#MyHelperExeName},Ts3ScreenWatch.exe,*.pdb

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"

[Tasks]
Name: "desktopicon"; Description: "Create desktop shortcut"; GroupDescription: "Additional icons:"
Name: "messengerstartup"; Description: "Start messenger at logon (tray)"; GroupDescription: "Messenger:"; Flags: checkedonce

[Files]
Source: "..\dist\TS3 Messenger\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb"

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[InstallDelete]
Type: files; Name: "{app}\Ts3ScreenWatch.exe"

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "ScreenHelper"; ValueData: """{app}\{#MyHelperExeName}"""; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "Ts3ScreenWatch"; Flags: deletevalue uninsdeletevalue
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Ts3Messenger"; ValueData: """{app}\{#MyAppExeName}"" --startup"; Tasks: messengerstartup; Flags: uninsdeletevalue

[Code]
procedure Sleep(MS: Cardinal);
  external 'Sleep@kernel32.dll stdcall';

function KillIfRunning(const ImageName: string): Boolean;
var
  ResultCode: Integer;
begin
  if Exec(ExpandConstant('{cmd}'), '/C taskkill /IM ' + ImageName + ' /F /T', '',
    SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    Result := True
  else
    Result := False;
end;

function ProcessExists(const ImageName: string): Boolean;
var
  ResultCode: Integer;
begin
  if Exec(ExpandConstant('{cmd}'),
    '/C tasklist /FI "IMAGENAME eq ' + ImageName + '" /NH | find /I "' + ImageName + '"',
  '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
    Result := (ResultCode = 0)
  else
    Result := False;
end;

procedure StopAllRelatedProcesses();
var
  Attempt: Integer;
begin
  for Attempt := 1 to 4 do
  begin
    KillIfRunning('{#MyAppExeName}');
    KillIfRunning('{#MyHelperExeName}');
    KillIfRunning('Ts3ScreenWatch.exe');
    Sleep(350);
    if not ProcessExists('{#MyAppExeName}')
       and not ProcessExists('{#MyHelperExeName}')
       and not ProcessExists('Ts3ScreenWatch.exe') then
      Exit;
  end;
end;

function InitializeSetup(): Boolean;
begin
  StopAllRelatedProcesses();
  Result := True;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  NeedsRestart := False;
  StopAllRelatedProcesses();
  if ProcessExists('{#MyAppExeName}') then
  begin
  Result := 'TS3 Messenger is still running. From the tray icon choose Exit, then run setup again.';
    Exit;
  end;
  if ProcessExists('{#MyHelperExeName}') then
  begin
    Result := 'ScreenHelper is still running. Close TS3 Messenger completely from the tray (Exit), then run setup again.';
    Exit;
  end;
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
begin
  if CurStep = ssInstall then
    StopAllRelatedProcesses();
  if CurStep = ssPostInstall then
  begin
    Exec(ExpandConstant('{app}\{#MyHelperExeName}'), '', '', SW_HIDE, ewNoWait, ResultCode);
    Exec(ExpandConstant('{app}\{#MyAppExeName}'), '--startup', '', SW_HIDE, ewNoWait, ResultCode);
  end;
end;