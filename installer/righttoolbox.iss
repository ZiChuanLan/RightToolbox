; RightToolbox 安装包脚本（Inno Setup 6）
; 在线版：  ISCC.exe /DAppVersion=1.0.0 installer\righttoolbox.iss
; 离线版：  ISCC.exe /DAppVersion=1.0.0 /DOffline /DRuntimeFile=... installer\righttoolbox.iss
; 推荐用 scripts\build-installer.ps1 生成，它负责找 ISCC、取版本号、准备 Runtime 安装包。

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

#define AppName "RightToolbox"
#define AppPublisher "ZiChuanLan"
#define AppExeName "RightToolbox.exe"
#define AppUrl "https://github.com/ZiChuanLan/RightToolbox"
#define DotNetUrl "https://dotnet.microsoft.com/download/dotnet/10.0"

[Setup]
; AppId 决定升级/卸载的识别，永远不要改。
AppId={{9E4B7C31-2F6A-4A18-9D03-5C7B1E8A4F62}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppUrl}
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; 右键菜单与设置都写在 HKCU，安装不需要管理员权限。
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
OutputDir=..\artifacts\dist\installer
#ifdef Offline
OutputBaseFilename={#AppName}-{#AppVersion}-setup-offline
#else
OutputBaseFilename={#AppName}-{#AppVersion}-setup
#endif
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
UninstallDisplayIcon={app}\{#AppExeName}
MinVersion=10.0.17763
DisableDirPage=auto
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "chinesesimplified"; MessagesFile: "languages\ChineseSimplified.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务："; Flags: unchecked
Name: "launchafter"; Description: "安装完成后启动 {#AppName}"; GroupDescription: "附加任务："; Flags: unchecked

[Files]
Source: "..\artifacts\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
#ifdef Offline
Source: "{#RuntimeFile}"; DestDir: "{tmp}"; Flags: deleteafterinstall; Check: RuntimeMissing
#endif

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{group}\卸载 {#AppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; Description: "启动 {#AppName}"; Flags: nowait postinstall skipifsilent; Tasks: launchafter

; 卸载只移除安装目录：插件与会话状态在 %LOCALAPPDATA%\RightToolbox，保留用户数据。
[Code]
const
  DotNetDesktopKey = 'SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App';

function HasDesktop10In(Root: Integer): Boolean;
var
  Names: TArrayOfString;
  Index: Integer;
begin
  Result := False;
  if not RegGetSubkeyNames(Root, DotNetDesktopKey, Names) then Exit;
  for Index := 0 to GetArrayLength(Names) - 1 do
    if Pos('10.', Names[Index]) = 1 then
    begin
      Result := True;
      Exit;
    end;
end;

function IsDotNetDesktop10Installed: Boolean;
var
  FindRec: TFindRec;
begin
  // dotnet 把运行时版本写进 32 位注册表视图（WOW6432Node），64 位视图常为空，两边都查。
  Result := HasDesktop10In(HKLM32) or HasDesktop10In(HKLM64);
  if Result then Exit;

  // 注册表被清理过但安装目录还在时兜底。
  if FindFirst(ExpandConstant('{commonpf}\dotnet\shared\Microsoft.WindowsDesktop.App\10.*'), FindRec) then
  try
    repeat
      if FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY <> 0 then
      begin
        Result := True;
        Exit;
      end;
    until not FindNext(FindRec);
  finally
    FindClose(FindRec);
  end;
end;

function RuntimeMissing: Boolean;
begin
  Result := not IsDotNetDesktop10Installed;
end;

function InitializeSetup: Boolean;
var
  Prompt: String;
  Dummy: Integer;
begin
  Result := True;
  if IsDotNetDesktop10Installed then Exit;

#ifdef Offline
  // 离线版自带 Runtime 安装包，安装过程中静默装上，用户无需操作。
  Result := True;
#else
  Prompt := '缺少 .NET 10 桌面运行时（Desktop Runtime），{#AppName} 需要它才能启动。' + #13#10 + #13#10 +
    '接下来会打开官方下载页。安装完成后请重新运行本安装程序。' + #13#10 + #13#10 +
    '也可以改用离线版安装包（自带运行时，无需联网）。';
  if MsgBox(Prompt, mbConfirmation, MB_OKCANCEL) = IDOK then
    ShellExec('open', '{#DotNetUrl}', '', '', SW_SHOWNORMAL, ewNoWait, Dummy);
  Result := False;
#endif
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
  Installer: String;
begin
#ifdef Offline
  if CurStep = ssPostInstall then
  begin
    if IsDotNetDesktop10Installed then Exit;
    Installer := ExpandConstant('{tmp}\windowsdesktop-runtime-win-x64.exe');
    if not FileExists(Installer) then
    begin
      MsgBox('离线版应当自带运行时安装包，但它没有被解出来。请改用在线版并先安装 .NET 10 桌面运行时。', mbError, MB_OK);
      Exit;
    end;
    WizardForm.StatusLabel.Caption := '正在安装 .NET 10 桌面运行时…';
    if not Exec(Installer, '/install /quiet /norestart', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
      MsgBox('无法启动运行时安装程序。请手动安装 .NET 10 桌面运行时后再启动 {#AppName}。', mbError, MB_OK)
    else if (ResultCode <> 0) and (ResultCode <> 3010) then
      MsgBox('运行时安装返回代码 ' + IntToStr(ResultCode) + '。若 {#AppName} 无法启动，请手动安装 .NET 10 桌面运行时。', mbError, MB_OK);
  end;
#endif
end;
