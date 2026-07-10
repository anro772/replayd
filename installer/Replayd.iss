; Inno Setup script for Replayd
; Build with:  "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" installer\Replayd.iss
; Produces installer\Output\Replayd-Setup-<ver>.exe
;
; Prerequisites (run from the repo root):
;   1) Put an AMF-enabled ffmpeg.exe at .\ffmpeg\ffmpeg.exe  (e.g. from a gyan.dev full build).
;      It is shipped as a separate file next to the app (not embedded in the exe).
;   2) Publish the self-contained single-file exe (bundles the .NET runtime):
;        dotnet publish -c Release -r win-x64 --self-contained true ^
;          -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true

#define MyAppName "Replayd"
#define MyAppVersion "1.1.0"
#define MyAppPublisher "Andrei Stefan"
#define MyAppURL "https://github.com/anro772/replayd"
#define MyAppExeName "Replayd.exe"
#define MyPublishDir "..\bin\Release\net9.0-windows10.0.19041.0\win-x64\publish"

[Setup]
AppId={{7C3A9E14-2B5D-4F8A-9E21-6D0C1B7A4E33}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\{#MyAppExeName}
SetupIconFile=..\Assets\icon.ico
OutputDir=Output
OutputBaseFilename=Replayd-Setup-{#MyAppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
; Self-contained x64 build — no .NET prerequisite. Installs per-user (no admin prompt).
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked
Name: "startup"; Description: "Start Replayd (buffer armed) when I log in"; GroupDescription: "Startup:"

[Files]
Source: "{#MyPublishDir}\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion
; Bundled AMF ffmpeg from the repo's .\ffmpeg\ folder — see the prerequisites note at the top.
Source: "..\ffmpeg\ffmpeg.exe"; DestDir: "{app}\ffmpeg"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
; Optional autostart (minimized, buffer armed). Mirrors the in-app "Run at startup" toggle.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Replayd"; \
    ValueData: """{app}\{#MyAppExeName}"" --minimized"; Flags: uninsdeletevalue; Tasks: startup

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: nowait postinstall skipifsilent
