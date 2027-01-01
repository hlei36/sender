#define MyAppName "sender"
#define MyAppFullName "sender 文件传输"
#define MyAppVersion "2.0.12"
#define MyAppPublisher "sender"
#define MyAppExeName "SenderExe.exe"
#define MyPublishDir "publish"

[Setup]
AppId={{B7F3A9E2-4D1C-4E8B-9A56-2C3D4E5F6A7B}
AppName={#MyAppFullName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppFullName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\Sender
DefaultGroupName=sender
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
MinVersion=10.0.19041
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\installer
OutputBaseFilename=sender-setup-{#MyAppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
UninstallDisplayIcon={app}\{#MyAppExeName},0
UninstallDisplayName={#MyAppFullName}

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional icons:"
Name: "autostart"; Description: "Start sender automatically when Windows starts"; GroupDescription: "Startup:"

[Files]
Source: "{#MyPublishDir}\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\sender"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\sender"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
; 文件与文件夹右键菜单：sender（与程序内 ShellIntegration 保持一致）
Root: HKCU; Subkey: "Software\Classes\*\shell\Sender"; ValueType: string; ValueName: ""; ValueData: "sender"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\*\shell\Sender"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName},0"
Root: HKCU; Subkey: "Software\Classes\*\shell\Sender"; ValueType: string; ValueName: "MultiSelectModel"; ValueData: "Player"
Root: HKCU; Subkey: "Software\Classes\*\shell\Sender\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" --share ""%1"""
Root: HKCU; Subkey: "Software\Classes\Folder\shell\Sender"; ValueType: string; ValueName: ""; ValueData: "sender"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\Folder\shell\Sender"; ValueType: string; ValueName: "Icon"; ValueData: "{app}\{#MyAppExeName},0"
Root: HKCU; Subkey: "Software\Classes\Folder\shell\Sender"; ValueType: string; ValueName: "MultiSelectModel"; ValueData: "Player"
Root: HKCU; Subkey: "Software\Classes\Folder\shell\Sender\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" --share ""%1"""
; 开机自启（当前用户）
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "SenderExe"; ValueData: """{app}\{#MyAppExeName}"""; Tasks: autostart; Flags: uninsdeletevalue

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Launch sender now (runs in the system tray)"; Flags: nowait postinstall skipifsilent

[Code]
function KillRunningSender: Boolean;
var
  ResultCode: Integer;
begin
  Exec('taskkill.exe', '/F /IM {#MyAppExeName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(500);
  Result := True;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  KillRunningSender;
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  MarkerDir: String;
begin
  // 安装器已处理开机自启任务：写入标记，避免应用首次启动时再强制开启自启覆盖用户选择
  if CurStep = ssPostInstall then
  begin
    MarkerDir := ExpandConstant('{localappdata}\Sender');
    if not DirExists(MarkerDir) then ForceDirectories(MarkerDir);
    SaveStringToFile(MarkerDir + '\autostart_initialized', '1', False);
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    KillRunningSender;
    RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\*\shell\Sender');
    RegDeleteKeyIncludingSubkeys(HKCU, 'Software\Classes\Folder\shell\Sender');
    RegDeleteValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', 'SenderExe');
  end;
end;
