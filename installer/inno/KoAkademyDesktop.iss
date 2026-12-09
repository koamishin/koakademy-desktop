; Inno Setup 6 script for KoAkademy Desktop (Windows x64 self-contained WinUI 3)
; Build from CI or locally via:
;   ISCC.exe /DMyAppVersion=0.5.0 /DMyFileVersion=0.5.0.0 /DMyPublishDir=<publish_dir> /DMyOutputDir=<dist_dir> installer\inno\KoAkademyDesktop.iss

#ifndef MyAppVersion
  #define MyAppVersion "0.10.0"
#endif
#ifndef MyFileVersion
  #define MyFileVersion "0.10.0.0"
#endif
#ifndef MyPublishDir
  #define MyPublishDir "..\..\bin\x64\Release\publish\win-x64"
#endif
#ifndef MyRepoRoot
  #define MyRepoRoot "..\.."
#endif
#ifndef MyOutputDir
  #define MyOutputDir "..\..\dist"
#endif
#ifndef MyOutputBaseFilename
  #define MyOutputBaseFilename "KoAkademyDesktop-" + MyAppVersion + "-win-x64-setup"
#endif

#define MyAppName "KoAkademy Desktop"
#define MyAppPublisher "Koamishin"
#define MyAppURL "https://github.com/koamishin/koakademy-desktop"
#define MyAppExeName "KoAkademyDesktop.exe"

[Setup]
AppId={{6D4C2B9A-3E71-4F8B-A19E-5C2D84F1E7A3}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog commandline
OutputDir={#MyOutputDir}
OutputBaseFilename={#MyOutputBaseFilename}
SetupIconFile={#MyRepoRoot}\Assets\AppIcon.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
VersionInfoVersion={#MyFileVersion}
VersionInfoTextVersion={#MyAppVersion}
VersionInfoCompany={#MyAppPublisher}
VersionInfoDescription={#MyAppName} Setup
VersionInfoProductName={#MyAppName}
VersionInfoProductVersion={#MyFileVersion}
VersionInfoProductTextVersion={#MyAppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
CloseApplicationsFilter=*.exe,*.dll
RestartApplications=yes

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#MyPublishDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Comment: "Native WinUI 3 administrative desktop workspace for KoAkademy"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; Comment: "Native WinUI 3 administrative desktop workspace for KoAkademy"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall runasoriginaluser skipifsilent
Filename: "{app}\{#MyAppExeName}"; Flags: nowait runasoriginaluser skipifnotsilent; Check: ShouldRelaunchSilently

[Code]
function ShouldRelaunchSilently: Boolean;
begin
  Result := ExpandConstant('{param:RELAUNCH|0}') = '1';
end;
