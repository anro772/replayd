; Inno Setup script for Replayd
; Build with:  "C:\Program Files (x86)\Inno Setup 6\ISCC.exe" installer\Replayd.iss
;              (or wherever ISCC.exe lives -- a winget install puts it at
;               %LOCALAPPDATA%\Programs\Inno Setup 6\ISCC.exe instead)
; Produces installer\Output\Replayd-Setup-<ver>.exe
;
; Prerequisites (run from the repo root):
;   1) Put an AMF-enabled ffmpeg.exe at .\ffmpeg\ffmpeg.exe.
;      It is shipped as a separate file next to the app (not embedded in the exe).
;
;      *** PIN TO ffmpeg 8.x -- NOT 7.x OR OLDER, NOT 9.0+ ***
;      Known-good: BtbN n8.1.2-34-g9b6c8969e0 (ffmpeg-n8.1.2-34-g9b6c8969e0-win64-gpl-8.1.zip).
;      The window is narrow in BOTH directions, measured on a 7900 XTX:
;        <=7.x : AMF rejects BGRA outright ("Format of input frames context (bgra) is not supported
;                by AMF"), so ddagrab -> av1_amf never starts. ffmpeg exits, BufferEngine restarts it
;                5x and then disarms -- presents as "nothing buffered, then it un-arms itself".
;        8.0/8.1: correct. Zero-copy works AND -color_range tv is honoured (black Y=16 / white Y=235).
;        9.0+  : runs, but AMF ignores -color_range tv and emits full range tagged "pc"
;                (black Y=1 / white Y=254), crushing blacks in players that assume limited range.
;      Since .\ffmpeg\ is gitignored, a bad binary is invisible to git -- verify before packaging
;      using the D3D11 probe in README "Requirements" (a software-BGRA test gives a false pass).
;   2) Publish the self-contained single-file exe (bundles the .NET runtime):
;        dotnet publish -c Release -r win-x64 --self-contained true ^
;          -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true

#define MyAppName "Replayd"
#define MyAppVersion "1.3.4"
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
; Self-contained x64 build - no .NET prerequisite. Installs per-user (no admin prompt).
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
; Upgrades are handled by the taskkill in [Code] below, not by Restart Manager - see the comment
; there for why RM can't close this app. Suppress RM's "files in use" page so it can't double up.
CloseApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked
Name: "startup"; Description: "Start Replayd (buffer armed) when I log in"; GroupDescription: "Startup:"

[Files]
Source: "{#MyPublishDir}\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion
; Bundled AMF ffmpeg from the repo's .\ffmpeg\ folder - see the prerequisites note at the top.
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
; The FPS overlay measures present events via ETW, which needs a real-time trace session and so must
; run elevated. Registering it as a service means elevation happens once, here, instead of a UAC
; prompt every time Replayd starts. Only possible in an admin install; a per-user install simply
; skips it and the overlay stays dark (the app degrades cleanly, it does not fail).
Filename: "{app}\{#MyAppExeName}"; Parameters: "--install-fps-service"; \
    StatusMsg: "Registering the FPS counter service..."; \
    Flags: runhidden waituntilterminated; Check: IsAdminInstallMode
; Always start the tray app after install, as the invoking (non-elevated) user, straight to the tray.
; NOT a postinstall checkbox: a reinstall where the user clicks Finish without ticking it - or an
; upgrade run mid-game - used to leave the app dead, so the overlay never appeared even though the
; service was healthy. runasoriginaluser keeps it at the user's integrity level and in their session
; (session 0 is the service's, not the desktop's); --minimized means it never steals focus from a game.
Filename: "{app}\{#MyAppExeName}"; Parameters: "--minimized"; \
    Flags: nowait runasoriginaluser

[UninstallRun]
Filename: "{app}\{#MyAppExeName}"; Parameters: "--uninstall-fps-service"; \
    Flags: runhidden waituntilterminated; Check: IsAdminInstallMode; RunOnceId: "RemoveFpsService"

[Code]
// Replayd normally runs in the tray, so on an upgrade its exe is locked and the install fails.
// Restart Manager can't help: MainWindow.OnClosing cancels WM_CLOSE (X hides to the tray rather
// than exiting), so a graceful RM shutdown request is ignored. Terminate it outright instead -
// nothing of value is lost, since the ring buffer is scratch data and the JobObject
// (JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE) takes the child ffmpeg down with it.
procedure KillRunningReplayd;
var
  ResultCode: Integer;
begin
  // The FPS service runs this same exe (--fps-service), so it locks the file just like the tray app.
  // It must be shut down GRACEFULLY and given time to finish: killing it mid-run leaves a partial
  // single-file bundle extraction behind, and the next version then refuses to start with
  // "Bundle header version compatibility check failed". Ask nicely, then wait.
  Exec(ExpandConstant('{sys}\sc.exe'), 'stop ReplaydFps', '',
       SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(4000);

  // Only the tray app gets the hard treatment; by now the service has exited on its own.
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM {#MyAppExeName} /F', '',
       SW_HIDE, ewWaitUntilTerminated, ResultCode);
  // A non-zero code just means it wasn't running; either way give the handles a moment to drop.
  Sleep(1200);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  KillRunningReplayd;
  Result := '';
end;

// Same problem on uninstall - the tray app would keep its own exe locked.
function InitializeUninstall(): Boolean;
begin
  KillRunningReplayd;
  Result := True;
end;

