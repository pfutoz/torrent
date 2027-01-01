#define MyAppName "Torrent"
#define MyAppVersion "1.2.0"
#define MyAppPublisher "pfutoz"
#define MyAppURL "https://github.com/pfutoz/torrent"
#define MyAppExeName "Torrent.exe"
#define MyAppMutex "Local\Torrent_SingleInstance_Mutex"

[Setup]
AppId={{8E9A6F4B-2C1D-4E7A-9B3F-1D5C8A2E4F10}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
AllowNoIcons=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir=output
OutputBaseFilename=TorrentSetup
SetupIconFile=..\src\Torrent.App\Assets\torrent.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
AppMutex={#MyAppMutex}
CloseApplications=yes
RestartApplications=no
ChangesAssociations=yes

[Languages]
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "assocto"; Description: ".torrent ファイルを {#MyAppName} に関連付ける"; GroupDescription: "ファイル・プロトコル関連付け:"
Name: "assocmagnet"; Description: "magnet: リンクを {#MyAppName} に関連付ける"; GroupDescription: "ファイル・プロトコル関連付け:"
Name: "autostart"; Description: "Windows 起動時に {#MyAppName} をトレイ最小化で自動起動する"; GroupDescription: "スタートアップ:"; Flags: unchecked

[Files]
Source: "stage\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\torrent.ico"
Name: "{group}\{cm:UninstallProgram,{#MyAppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; IconFilename: "{app}\Assets\torrent.ico"; Tasks: desktopicon

[Registry]
; .torrent file association
Root: HKA; Subkey: "Software\Classes\.torrent"; ValueType: string; ValueName: ""; ValueData: "Torrent.TorrentFile"; Flags: uninsdeletevalue; Tasks: assocto
Root: HKA; Subkey: "Software\Classes\Torrent.TorrentFile"; ValueType: string; ValueName: ""; ValueData: "BitTorrent File"; Flags: uninsdeletekey; Tasks: assocto
Root: HKA; Subkey: "Software\Classes\Torrent.TorrentFile\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\Assets\torrent.ico"",0"; Tasks: assocto
Root: HKA; Subkey: "Software\Classes\Torrent.TorrentFile\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: assocto

; magnet: URI protocol association
Root: HKA; Subkey: "Software\Classes\magnet"; ValueType: string; ValueName: ""; ValueData: "URL:Magnet URI"; Flags: uninsdeletekey; Tasks: assocmagnet
Root: HKA; Subkey: "Software\Classes\magnet"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""; Tasks: assocmagnet
Root: HKA; Subkey: "Software\Classes\magnet\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: """{app}\Assets\torrent.ico"",0"; Tasks: assocmagnet
Root: HKA; Subkey: "Software\Classes\magnet\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: assocmagnet

; Optional Windows AutoStart
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#MyAppName}"; ValueData: """{app}\{#MyAppExeName}"" --minimized"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent
