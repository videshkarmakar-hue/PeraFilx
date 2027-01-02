#define AppName "PeraFilx"
#define AppVersion "2.0.12"
#define AppExeName "shuffler.exe"
#define SourceDir "D:\\--\\PeraFilx"

[Setup]
AppId={{8F2C1A3B-4D5E-6789-ABCD-EF0123456789}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher=PeraFilx
AppPublisherURL=https://github.com/videshkarmakar-hue/PeraFilx
AppSupportURL=https://github.com/videshkarmakar-hue/PeraFilx
AppUpdatesURL=https://github.com/videshkarmakar-hue/PeraFilx/releases
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir=.
OutputBaseFilename={#AppName}Setup-{#AppVersion}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
SetupIconFile=assets\branding\peraflix.ico
WizardImageFile=assets\branding\wizard_large.bmp
WizardSmallImageFile=assets\branding\wizard_small.bmp
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DisableWelcomePage=no
DisableDirPage=no
DisableReadyPage=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "unins000.exe,unins000.dat"
Source: "version.txt"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\PeraFilxUpdater.exe"; Parameters: "--launch"
Name: "{group}\Check for Updates"; Filename: "{app}\PeraFilxUpdater.exe"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\PeraFilxUpdater.exe"; Parameters: "--launch"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "Launch {#AppName}"; Flags: nowait postinstall

[UninstallDelete]
Type: filesandordirs; Name: "{app}"

[Code]
var
  OldUpdaterStopped: Boolean;

// Older PeraFlixUpdater builds ran from the install folder and kept the app logo
// open, which made Setup abort on the locked file and roll the update back.
// Stop any updater started from the install folder before files are replaced.
// The new updater runs from %LOCALAPPDATA%\PeraFlix\update-state\agent, so it
// is never matched here and is left alone.
procedure StopInstallFolderUpdater();
var
  AppPath, Params: String;
  ResultCode: Integer;
begin
  if OldUpdaterStopped then
    Exit;
  OldUpdaterStopped := True;
  AppPath := ExpandConstant('{app}');
  Params := '-NoProfile -NonInteractive -ExecutionPolicy Bypass -WindowStyle Hidden -Command "Get-Process -Name PeraFilxUpdater -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith(''' + AppPath + ''', [System.StringComparison]::OrdinalIgnoreCase) } | Stop-Process -Force -ErrorAction SilentlyContinue"';
  Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Params, AppPath, SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopInstallFolderUpdater();
  Result := '';
end;













