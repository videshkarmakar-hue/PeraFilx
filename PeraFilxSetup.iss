#define AppName "PeraFilx"
#define AppVersion "2.0.3"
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
SetupIconFile=C:\Users\vides\AppData\Local\Temp\opencode\perafilx_work\perafilx_new.ico
WizardImageFile=C:\Users\vides\AppData\Local\Temp\opencode\perafilx_work\wizard_large_new.bmp
WizardSmallImageFile=C:\Users\vides\AppData\Local\Temp\opencode\perafilx_work\wizard_small_new.bmp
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
Filename: "{app}\{#AppExeName}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
Type: filesandordirs; Name: "{app}"



