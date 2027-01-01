#ifndef Runtime
  #define Runtime "win-x64"
#endif
#define AppVersion "0.2.0"

[Setup]
AppId={{D6E6B64D-BC9F-4D09-A6DF-9FED606156E7}
AppName=写真の整理
AppVersion={#AppVersion}
DefaultDirName={localappdata}\CameraOrganizerApp
DefaultGroupName=写真の整理
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=..\dist
OutputBaseFilename=CameraOrganizer-Setup-{#Runtime}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\src\Windows\app.ico
UninstallDisplayIcon={app}\CameraOrganizer.exe
#if Runtime == "win-arm64"
ArchitecturesAllowed=arm64
#else
ArchitecturesAllowed=x64compatible
#endif
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"

[Files]
Source: "..\publish\{#Runtime}\CameraOrganizer.exe"; DestDir: "{app}"; Flags: ignoreversion

Source: "..\THIRD-PARTY-NOTICES.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{userdesktop}\写真を整理する"; Filename: "{app}\CameraOrganizer.exe"; WorkingDir: "{app}"
Name: "{userprograms}\写真を整理する"; Filename: "{app}\CameraOrganizer.exe"; WorkingDir: "{app}"

[Run]
Filename: "{app}\CameraOrganizer.exe"; Description: "写真の整理を起動する"; Flags: nowait postinstall skipifsilent unchecked
