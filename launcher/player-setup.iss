[Setup]
AppId=TheSims3Online.Player
AppName=The Sims 3 Online
AppVersion={#PlayerVersion}
DefaultDirName={localappdata}\Programs\TheSims3Online
DefaultGroupName=The Sims 3 Online
AllowNoIcons=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
SetupIconFile=..\assets\launcher\icon.ico
UninstallDisplayIcon={app}\release\TheSims3OnlineLauncher.exe
OutputDir=..\artifacts\player-installer
OutputBaseFilename=TheSims3OnlineSetup
Compression=lzma2/fast
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "ptbr"; MessagesFile: "compiler:Languages\BrazilianPortuguese.isl"
Name: "es"; MessagesFile: "compiler:Languages\Spanish.isl"

[Files]
#include "..\artifacts\player-installer\files.iss"

[Icons]
Name: "{group}\The Sims 3 Online"; Filename: "{app}\release\TheSims3OnlineLauncher.exe"; WorkingDir: "{app}"

[Run]
Filename: "{app}\release\TheSims3OnlineLauncher.exe"; WorkingDir: "{app}"; Flags: nowait postinstall skipifsilent
