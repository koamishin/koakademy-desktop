; Inno Setup 6 script for KoAkademy (Windows x64 self-contained WinUI 3)
; Supports both official KoAkademy builds and zero-fork white-label institution builds.
; Build from CI or locally via:
;   ISCC.exe /DMyAppVersion=0.21.1 /DMyFileVersion=0.21.1.0 /DMyPublishDir=<publish_dir> /DMyOutputDir=<dist_dir> installer\inno\KoAkademyDesktop.iss

#ifndef MyAppVersion
  #define MyAppVersion "0.21.1"
#endif
#ifndef MyFileVersion
  #define MyFileVersion "0.21.1.0"
#endif
#ifndef MyPublishDir
  #define MyPublishDir "..\..\bin\x64\Release\publish\win-x64"
#endif
#ifndef MyRepoRoot
  #define MyRepoRoot "..\.."
#endif
#ifndef MyAssetsDir
  #define MyAssetsDir MyRepoRoot + "\Assets"
#endif
#ifndef MyInstallerAssetsDir
  #define MyInstallerAssetsDir MyAssetsDir + "\Installer"
#endif
#ifndef MyOutputDir
  #define MyOutputDir "..\..\dist"
#endif

; Brand metadata defaults (overridable via /DMyApp* for white-label builds)
#ifndef MyAppId
  #define MyAppId "6D4C2B9A-3E71-4F8B-A19E-5C2D84F1E7A3"
#endif
#ifndef MyAppName
  #define MyAppName "KoAkademy"
#endif
#ifndef MyAppPublisher
  #define MyAppPublisher "Koamishin"
#endif
#ifndef MyAppDescription
  #define MyAppDescription "Native Windows administrative workspace for " + MyAppName
#endif
#ifndef MyAppCopyright
  #define MyAppCopyright "Copyright (c) " + MyAppPublisher + ". All rights reserved."
#endif
#ifndef MyAppURL
  #define MyAppURL "https://koamishin.org"
#endif
#ifndef MyAppSupportURL
  #define MyAppSupportURL "https://github.com/koamishin/koakademy-desktop/issues"
#endif
#ifndef MyAppUpdatesURL
  #define MyAppUpdatesURL "https://github.com/koamishin/koakademy-desktop/releases"
#endif
#ifndef MyAppAumid
  #define MyAppAumid "Koamishin.KoAkademy"
#endif
#ifndef MyAppExeName
  #define MyAppExeName "KoAkademyDesktop.exe"
#endif
#ifndef MyOutputBaseFilename
  #define MyOutputBaseFilename "KoAkademy-" + MyAppVersion + "-win-x64-setup"
#endif

[Setup]
AppId={{{#MyAppId}}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppSupportURL}
AppUpdatesURL={#MyAppUpdatesURL}
AppCopyright={#MyAppCopyright}
AppComments={#MyAppDescription}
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
SetupIconFile={#MyAssetsDir}\AppIcon.ico
WizardImageFile={#MyInstallerAssetsDir}\WizardImage.bmp
WizardSmallImageFile={#MyInstallerAssetsDir}\WizardSmallImage.bmp
UninstallDisplayIcon={app}\Assets\AppIcon.ico
UninstallDisplayName={#MyAppName}
VersionInfoVersion={#MyFileVersion}
VersionInfoTextVersion={#MyAppVersion}
VersionInfoCompany={#MyAppPublisher}
VersionInfoCopyright={#MyAppCopyright}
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

#if MyAppId == "6D4C2B9A-3E71-4F8B-A19E-5C2D84F1E7A3"
[InstallDelete]
; Clean up legacy pre-rebrand shortcuts when upgrading official KoAkademy in place
Type: files; Name: "{autoprograms}\KoAkademy Desktop.lnk"
Type: files; Name: "{autodesktop}\KoAkademy Desktop.lnk"
#endif

[Files]
Source: "{#MyPublishDir}\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\Assets\AppIcon.ico"; Comment: "{#MyAppDescription}"; AppUserModelID: "{#MyAppAumid}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\Assets\AppIcon.ico"; Comment: "{#MyAppDescription}"; AppUserModelID: "{#MyAppAumid}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall runasoriginaluser skipifsilent
Filename: "{app}\{#MyAppExeName}"; Flags: nowait runasoriginaluser skipifnotsilent; Check: ShouldRelaunchSilently

[Code]
function ShouldRelaunchSilently: Boolean;
begin
  Result := ExpandConstant('{param:RELAUNCH|0}') = '1';
end;
