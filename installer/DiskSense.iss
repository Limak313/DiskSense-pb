; DiskSense 安装包（Inno Setup 6）
; 由 tools/build-installer.ps1 传入 MyAppVersion / MySourceDir；
; 手工编译：ISCC.exe /DMyAppVersion=1.2.4 "/DMySourceDir=..\publish" installer\DiskSense.iss

#ifndef MyAppVersion
  #define MyAppVersion "1.2.4"
#endif
#ifndef MySourceDir
  #define MySourceDir "..\publish"
#endif
#ifndef MyInstanceSuffix
  #define MyInstanceSuffix ""
#endif
#ifndef MyAppGuid
  #define MyAppGuid "E5D3E99E-2686-4D91-AA93-53E8B61D0E22"
#endif

[Setup]
AppId={{{#MyAppGuid}}
AppName=DiskSense{#MyInstanceSuffix}
AppVersion={#MyAppVersion}
AppVerName=DiskSense{#MyInstanceSuffix} {#MyAppVersion}
AppPublisher=Limak313
AppPublisherURL=https://github.com/Limak313/DiskSense-pb
AppSupportURL=https://github.com/Limak313/DiskSense-pb
AppUpdatesURL=https://github.com/Limak313/DiskSense-pb/releases
DefaultDirName={autopf}\DiskSense{#MyInstanceSuffix}
DefaultGroupName=DiskSense{#MyInstanceSuffix}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir=..\dist
OutputBaseFilename=DiskSense-{#MyAppVersion}-setup
SetupIconFile=..\tools\app.ico
UninstallDisplayIcon={app}\DiskSense.App.exe
; 丢弃旧版卸载记录里的整目录删除动作，按本次完整安装留下的记录卸载。
UninstallLogMode=overwrite
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=yes
RestartApplications=no
VersionInfoVersion={#MyAppVersion}
VersionInfoProductName=DiskSense
VersionInfoDescription=DiskSense 安装包

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加图标："; Flags: checkedonce

[Files]
Source: "{#MySourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\DiskSense"; Filename: "{app}\DiskSense.App.exe"
Name: "{group}\卸载 DiskSense"; Filename: "{uninstallexe}"
Name: "{autodesktop}\DiskSense{#MyInstanceSuffix}"; Filename: "{app}\DiskSense.App.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\DiskSense.App.exe"; Description: "启动 DiskSense"; Flags: nowait postinstall skipifsilent

[Code]
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    DataDir := ExpandConstant('{localappdata}\DiskSense');
    if not UninstallSilent then
      MsgBox('卸载完成。快照、审计与设置仍保留在：' + #13#10 + DataDir, mbInformation, MB_OK);
  end;
end;
