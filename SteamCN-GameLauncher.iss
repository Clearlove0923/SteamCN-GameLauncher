; Build through scripts/Publish-Release.ps1.
#ifndef MyAppVersion
  #error MyAppVersion must be supplied by the release script
#endif
#ifndef SourceDir
  #error SourceDir must be supplied by the release script
#endif
#define MyAppName "Steam国服游戏启动器"
#define MyAppIdName "SteamCN-GameLauncher"
#define MyAppExeName MyAppIdName + ".exe"
#define MyAppURL "https://github.com/Clearlove0923/SteamCN-GameLauncher"

[Setup]
; 独立仓库使用自己的安装器标识，不与旧项目建立升级关系。
AppId={{5274484C-9DD0-4995-AA31-2E01BFA0126A}
AppMutex=Local\SteamCN-GameLauncher_SingleInstance
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher=Violet0923
AppPublisherURL={#MyAppURL}
AppSupportURL={#MyAppURL}/issues
AppUpdatesURL={#MyAppURL}/releases/latest
; 保持现有安装目录；Kachina 使用 prefer-user，仅在目录不可写时请求 UAC。
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
DefaultDirName={localappdata}\Programs\{#MyAppIdName}
UninstallDisplayIcon={app}\{#MyAppExeName}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DisableProgramGroupPage=yes
OutputBaseFilename={#MyAppIdName}-v{#MyAppVersion}-win-x64-setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern windows11
SetupIconFile=Assets\Icons\SteamCN-GameLauncher.ico
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "chinesesimplified"; MessagesFile: "packaging\languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Dirs]
; 用户背景单独授权写入；升级、卸载时保留用户导入的图片。
Name: "{app}\Backgrounds"; Permissions: users-modify; Flags: uninsneveruninstall
Name: "{app}\logs"; Permissions: users-modify
; 一键更新的 ACF 滚动备份；升级和卸载时保留，便于用户恢复。
Name: "{app}\backups"; Permissions: users-modify; Flags: uninsneveruninstall
; 游戏时长、首页缓存与最后有效背景索引由运行中的应用维护，升级和卸载时保留。
Name: "{app}\GameTime"; Permissions: users-modify; Flags: uninsneveruninstall
Name: "{app}\HomeCache"; Permissions: users-modify; Flags: uninsneveruninstall
Name: "{app}\HomeState"; Permissions: users-modify; Flags: uninsneveruninstall

[InstallDelete]
; Remove only the obsolete bundled executable on in-place upgrades.
Type: files; Name: "{app}\python-runtime\Lib\site-packages\imageio_ffmpeg\binaries\ffmpeg-win-x86_64-v7.1.exe"

[Files]
; Runtime data must never enter the installer, even if a publish source contains it.
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "*.pdb,*.log,\GameTime\*,\HomeCache\*,\HomeState\*"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[Code]
procedure RemoveObsoleteLanguageDirectories;
var
  FindRec: TFindRec;
  DirectoryName: String;
  DirectoryPath: String;
  NormalizedName: String;
begin
  { Upgrading an older installation does not automatically remove resource
    directories that are absent from the new package. Identify WinUI language
    directories by their MUI payload so user-created folders remain untouched. }
  if not FindFirst(ExpandConstant('{app}\*'), FindRec) then
    Exit;

  try
    repeat
      DirectoryName := FindRec.Name;
      DirectoryPath := AddBackslash(ExpandConstant('{app}')) + DirectoryName;
      NormalizedName := Lowercase(DirectoryName);

      if (DirectoryName <> '.') and (DirectoryName <> '..') and
         DirExists(DirectoryPath) and
         (NormalizedName <> 'zh-cn') and (NormalizedName <> 'en-us') and
         (FileExists(AddBackslash(DirectoryPath) + 'Microsoft.ui.xaml.dll.mui') or
          FileExists(AddBackslash(DirectoryPath) + 'Microsoft.UI.Xaml.Phone.dll.mui')) then
      begin
        DelTree(DirectoryPath, True, True, True);
      end;
    until not FindNext(FindRec);
  finally
    FindClose(FindRec);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then
    RemoveObsoleteLanguageDirectories;
end;
