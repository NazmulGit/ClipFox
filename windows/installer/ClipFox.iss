; ClipFox for Windows — Inno Setup 6 script (per-user install, no admin rights).
;
; Build (from windows/installer):
;   iscc /DArch=x64   /DAppVersion=2.0.2 /DSourceDir=..\dist\win-x64   ClipFox.iss
;   iscc /DArch=arm64 /DAppVersion=2.0.2 /DSourceDir=..\dist\win-arm64 ClipFox.iss
; Output: ..\dist\ClipFox-<version>-win-<arch>-setup.exe
;
; SourceDir must contain the self-contained single-file publish output (ClipFox.exe).

#ifndef Arch
  #define Arch "x64"
#endif
#ifndef AppVersion
  #define AppVersion "2.0.2"
#endif
#ifndef NumericVersion
  ; VersionInfoVersion must be numeric (a.b.c[.d]); pass /DNumericVersion=2.0.2 for tags like v2.0.2-beta1.
  #define NumericVersion AppVersion
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\win-" + Arch
#endif
#ifndef OutputDir
  #define OutputDir "..\dist"
#endif

#define AppName "ClipFox"
#define AppExe "ClipFox.exe"
#define AppPublisher "ClipFox contributors"
#define AppURL "https://github.com/NazmulGit/ClipFox"

#if Arch == "arm64"
  #define ArchAllowed "arm64"
#else
  ; x64 build also installs on ARM64 Windows 11 (runs under x64 emulation); prefer the arm64 installer there.
  #define ArchAllowed "x64compatible"
#endif

[Setup]
; Stable AppId: never change it, or upgrades install side by side instead of replacing the old version.
AppId={{6B3E2A91-4C7D-4F2B-9E1A-5D8C0F7B3A24}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}/issues
AppUpdatesURL={#AppURL}/releases
VersionInfoVersion={#NumericVersion}
VersionInfoProductName={#AppName}
VersionInfoCompany={#AppPublisher}
VersionInfoDescription={#AppName} Setup
; Per-user install: no UAC prompt, everything under the user's profile.
PrivilegesRequired=lowest
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableDirPage=auto
UsePreviousAppDir=yes
ArchitecturesAllowed={#ArchAllowed}
ArchitecturesInstallIn64BitMode={#ArchAllowed}
MinVersion=10.0.17763
LicenseFile=..\..\LICENSE
SetupIconFile=..\assets\ClipFox.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
OutputDir={#OutputDir}
OutputBaseFilename={#AppName}-{#AppVersion}-win-{#Arch}-setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
CloseApplicationsFilter={#AppExe}
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "startup"; Description: "Start {#AppName} when Windows starts"; GroupDescription: "Startup:"

[Files]
Source: "{#SourceDir}\{#AppExe}"; DestDir: "{app}"; Flags: ignoreversion
; Anything else the publish step produced (e.g. native libraries if not bundled), except debug symbols.
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "{#AppExe},*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs skipifsourcedoesntexist
Source: "..\..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion

[Icons]
Name: "{userprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"
Name: "{userdesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
; "Start ClipFox when Windows starts" (per user). The value is removed again by the uninstaller.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#AppName}"; \
  ValueData: """{app}\{#AppExe}"" --background"; Flags: uninsdeletevalue; Tasks: startup

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; Ask a running instance to quit before files are removed (ignored if not running).
Filename: "{sys}\taskkill.exe"; Parameters: "/IM {#AppExe} /F"; Flags: runhidden skipifdoesntexist; RunOnceId: "StopClipFox"

[UninstallDelete]
Type: filesandordirs; Name: "{app}"

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
  begin
    { The Run value may also have been written by the app's own "Start with Windows" setting. }
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', '{#AppName}');
  end;
end;
