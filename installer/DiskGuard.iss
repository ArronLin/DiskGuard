; DiskGuard - Inno Setup 6 Installer Script
; Usage:
;   ISCC.exe /DAppVersion=1.0.0 /DPublishDir=..\dist\self-contained /DOutputDir=..\release DiskGuard.iss

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

#ifndef PublishDir
  #define PublishDir "..\publish"
#endif

#ifndef OutputDir
  #define OutputDir "..\release"
#endif

#define AppName "DiskGuard"
#define AppDisplayName "DiskGuard - C盘体检与安全清理助手"
#define AppPublisher "ArronLin"
#define AppURL "https://github.com/ArronLin/DiskGuard"
#define AppExeName "DiskGuard.exe"

[Setup]
AppId={{8F6A4C2B-9E3D-4D7A-B184-2E6F3A9C5D01}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}/issues
AppUpdatesURL={#AppURL}/releases
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
AllowNoIcons=yes
LicenseFile=..\LICENSE
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir={#OutputDir}
OutputBaseFilename=DiskGuard-Setup-{#AppVersion}-win-x64
SetupIconFile=..\Assets\DiskGuard.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppDisplayName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DisableProgramGroupPage=yes
CloseApplications=yes
RestartApplications=no

[Languages]
#ifdef HasZhCN
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
#endif
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式 (Create a desktop shortcut)"; GroupDescription: "附加选项 (Additional tasks):"

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Comment: "Windows C 盘体检与安全清理助手"
Name: "{group}\卸载 {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon; Comment: "Windows C 盘体检与安全清理助手"

[Run]
Filename: "{app}\{#AppExeName}"; Description: "立即启动 {#AppName} (Launch {#AppName})"; Flags: nowait postinstall skipifsilent
