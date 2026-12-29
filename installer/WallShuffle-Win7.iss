#ifndef MyAppVersion
  #define MyAppVersion "1.0.6"
#endif

#define MyAppName "WallShuffle"
#define MyAppPublisher "ThanhNguyenVN93"
#define MyAppURL "https://github.com/ThanhNguyenVN93/WallShuffle"
#define MyAppExeName "WallShuffle.exe"

[Setup]
AppId={{8D6E4A2B-7B4F-4E91-9A4C-3F2E1D8C5B01}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion} (Win7 SP1+ x86)
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}
MinVersion=6.1sp1
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir=..\publish\setup
OutputBaseFilename=WallShuffle-Win7-Setup-v{#MyAppVersion}-x86
SetupIconFile=..\src\WallShuffleWin7\Resources\app.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
CloseApplicationsFilter=*.exe
RestartApplications=no
AppMutex=WallShuffle_single

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "startup"; Description: "Chạy cùng Windows (Start with Windows)"; GroupDescription: "Tùy chọn khởi động:"

[Files]
Source: "..\src\WallShuffleWin7\bin\Release\net472\WallShuffle.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\src\WallShuffleWin7\bin\Release\net472\WallShuffle.exe.config"; DestDir: "{app}"; Flags: ignoreversion skipifsourcedoesntexist

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#MyAppName}"; ValueData: """{app}\{#MyAppExeName}"""; Flags: uninsdeletevalue; Tasks: startup

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent shellexec

[UninstallRun]
Filename: "taskkill"; Parameters: "/F /IM {#MyAppExeName}"; Flags: runhidden; RunOnceId: "KillWallShuffle"
