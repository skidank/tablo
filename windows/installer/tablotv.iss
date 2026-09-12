; Inno Setup script for TabloTV (Windows).
;
; Produces a single double-clickable TabloTV-Setup-<version>.exe. Deliberately a
; per-user install (PrivilegesRequired=lowest): the app talks to a DVR on the
; LAN and stores its settings under %APPDATA%, so it needs nothing machine-wide
; and nothing that would trigger a UAC prompt.
;
; Build it with ..\build.sh (macOS/Linux, via Docker) or ..\build.ps1 (Windows).

#define AppName "TabloTV"
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#define AppExe "TabloTV.exe"
#define AppPublisher "TabloTV"

[Setup]
; Keep this GUID stable forever — it's how Windows recognises an upgrade of an
; existing install rather than a second copy alongside it.
AppId={{6F3A9C41-7D28-4B16-9E7C-2A5D8B0E4F31}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
VersionInfoVersion={#AppVersion}

DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableDirPage=auto

PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog

; The payload is a self-contained .NET build plus all of LibVLC, so it is large
; and highly compressible; solid LZMA2 roughly thirds it.
Compression=lzma2/max
SolidCompression=yes
LZMANumBlockThreads=4

ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

; .NET 9's floor (Windows 10 1607 / Server 2016). Inno's default is 6.1sp1, and
; app.manifest's supportedOS only affects shimming — without this the wizard
; completes happily on Windows 7/8.1 and the failure is deferred to a loader
; error that never mentions the OS.
MinVersion=10.0.14393

OutputDir=..\dist
OutputBaseFilename={#AppName}-Setup-{#AppVersion}
SetupIconFile=..\src\TabloTV.App\Assets\{#AppName}.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
WizardStyle=modern

; Offer to shut a running copy down instead of failing halfway through an upgrade.
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Additional shortcuts:"

[InstallDelete]
; Inno only ever adds what the new payload contains; it never removes what an
; older payload left behind. Two parts of this tree churn their file *names* —
; the runtime's version-stamped DAC, and the ~320-file LibVLC plugin set — so
; without this {app} accumulates dead files across every upgrade. Runs before
; any file is installed. Deliberately NOT "{app}" wholesale: that would delete
; the running application directory and turn an interrupted install into a
; broken one. Clearing {app}\libvlc also drops VLC's generated plugins.dat,
; forcing a clean rescan against the new plugin set.
Type: files;          Name: "{app}\mscordaccore_*.dll"
Type: filesandordirs; Name: "{app}\libvlc"

[Files]
Source: "..\src\TabloTV.App\bin\publish\*"; DestDir: "{app}"; \
  Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "Launch {#AppName}"; \
  Flags: nowait postinstall skipifsilent

[UninstallDelete]
; Only build output — settings under %APPDATA%\TabloTV are the user's and are
; deliberately left in place so reinstalling keeps the configured Tablo address.
Type: filesandordirs; Name: "{app}\libvlc"
