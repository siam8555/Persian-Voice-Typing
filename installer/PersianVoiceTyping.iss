; Scripted installer for the offline Windows application.
#define AppName "Persian Voice Typing"
#define AppVersion "0.2.0"

[Setup]
AppId={{A4F87B3D-0D75-4B71-91C4-2E3D53E89A10}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=Persian Voice Typing
DefaultDirName={autopf}\Persian Voice Typing
DefaultGroupName={#AppName}
OutputDir=..\installer-output
OutputBaseFilename=PersianVoiceTyping-Setup
SetupIconFile=
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
UninstallDisplayIcon={app}\PersianVoiceTyping.exe
DisableProgramGroupPage=yes
CloseApplications=yes
RestartApplications=no

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Additional shortcuts:"

[Files]
Source: "..\artifacts\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\PersianVoiceTyping.exe"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\PersianVoiceTyping.exe"; Tasks: desktopicon

[Run]
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\Install-Tsf.ps1"" -Confirmed"; Flags: runhidden waituntilterminated; StatusMsg: "Registering Windows text input service..."
Filename: "{app}\PersianVoiceTyping.exe"; Description: "Launch Persian Voice Typing"; Flags: postinstall nowait skipifsilent

[UninstallRun]
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\Uninstall-Tsf.ps1"""; Flags: runhidden waituntilterminated; RunOnceId: "RemovePersianVoiceTypingTsf"
