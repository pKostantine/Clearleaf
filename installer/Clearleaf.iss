; Clearleaf per-user Windows installer (Inno Setup 6).

#define AppName "Clearleaf"
#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#define AppExe "Clearleaf.exe"

[Setup]
; Keep this ID unchanged so every release upgrades the existing installation.
AppId={{6F0C2B8E-4D7A-4C51-9E2B-3A1D8C5F7B90}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=Pierre Kostantine
VersionInfoVersion={#AppVersion}
VersionInfoProductName={#AppName}
PrivilegesRequired=lowest
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppName}
UsePreviousAppDir=yes
UsePreviousGroup=yes
UsePreviousTasks=yes
CloseApplications=yes
RestartApplications=no
Uninstallable=yes
CreateUninstallRegKey=yes
DisableProgramGroupPage=yes
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\{#AppExe}
OutputDir=..\dist
OutputBaseFilename=Clearleaf-Setup-{#AppVersion}
SetupIconFile=..\assets\Clearleaf.ico
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
WizardSizePercent=110
ChangesAssociations=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Shortcuts:"; Flags: unchecked

[Files]
Source: "..\dist\Clearleaf\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\Uninstall {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
; A ProgID for PDFs, so Clearleaf appears under "Open with" and in Default apps.
Root: HKCU; Subkey: "Software\Classes\Clearleaf.PDF"; ValueType: string; ValueData: "PDF Document"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\Clearleaf.PDF\DefaultIcon"; ValueType: string; ValueData: "{app}\{#AppExe},0"
Root: HKCU; Subkey: "Software\Classes\Clearleaf.PDF\shell\open\command"; ValueType: string; ValueData: """{app}\{#AppExe}"" ""%1"""
Root: HKCU; Subkey: "Software\Classes\.pdf\OpenWithProgids"; ValueType: string; ValueName: "Clearleaf.PDF"; ValueData: ""; Flags: uninsdeletevalue
Root: HKCU; Subkey: "Software\Classes\Applications\{#AppExe}\SupportedTypes"; ValueType: string; ValueName: ".pdf"; ValueData: ""; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\Applications\{#AppExe}\shell\open\command"; ValueType: string; ValueData: """{app}\{#AppExe}"" ""%1"""
Root: HKCU; Subkey: "Software\Clearleaf\Capabilities"; ValueType: string; ValueName: "ApplicationName"; ValueData: "Clearleaf"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Clearleaf\Capabilities"; ValueType: string; ValueName: "ApplicationDescription"; ValueData: "A fast PDF viewer and editor."
Root: HKCU; Subkey: "Software\Clearleaf\Capabilities\FileAssociations"; ValueType: string; ValueName: ".pdf"; ValueData: "Clearleaf.PDF"
Root: HKCU; Subkey: "Software\RegisteredApplications"; ValueType: string; ValueName: "Clearleaf"; ValueData: "Software\Clearleaf\Capabilities"; Flags: uninsdeletevalue

[Run]
Filename: "{app}\{#AppExe}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent
Filename: "ms-settings:defaultapps?registeredAppUser=Clearleaf"; Description: "Choose Clearleaf as the default PDF app"; Flags: shellexec postinstall skipifsilent unchecked nowait

[Messages]
WelcomeLabel2=This installs [name/ver] for your Windows account.%n%nClearleaf is a fast PDF viewer and editor: read, search, highlight, annotate, sign, fill forms and rearrange pages.%n%nEverything it needs is included; administrator access is not required.
