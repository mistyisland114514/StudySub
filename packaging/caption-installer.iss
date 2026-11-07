#ifndef PackageVersion
#error PackageVersion must be derived from the validated payload
#endif
#ifndef PayloadDir
#error PayloadDir must point at the validated portable payload
#endif
#ifndef OutputDir
#error OutputDir must point at the requested installer output directory
#endif
#ifndef InnoLanguages
#error InnoLanguages must point at the verified Inno Setup language files
#endif
#ifndef TestRoot
#define TestRoot ""
#endif
#ifndef WorkspaceRoot
#error WorkspaceRoot must point at the repository root
#endif
#ifndef TestBuild
#define TestBuild 0
#endif
#define IsTestBuild Int(TestBuild)
#if (IsTestBuild != 0) && (IsTestBuild != 1)
#error TestBuild must evaluate to 0 or 1
#endif
#ifndef InstallerBaseName
#define InstallerBaseName "StudySub-" + PackageVersion + "-Setup"
#endif

#if IsTestBuild == 1
#define ApplicationId "StudySub.WindowsCaptions.TestBuild." + PackageVersion
#else
#define ApplicationId "StudySub.WindowsCaptions"
#endif

[Setup]
AppId={#ApplicationId}
AppName=StudySub 实时双语字幕
AppVersion={#PackageVersion}
AppPublisher=StudySub
DefaultDirName={code:GetDefaultInstallDirectory}
UsePreviousAppDir=no
UsePreviousTasks=no
DefaultGroupName=StudySub
OutputDir={#OutputDir}
OutputBaseFilename={#InstallerBaseName}
SetupIconFile=assets\studysub.ico
UninstallDisplayName=StudySub 实时双语字幕
UninstallDisplayIcon={app}\StudySub.Captions.exe
PrivilegesRequired=lowest
ArchitecturesAllowed=x64
ArchitecturesInstallIn64BitMode=x64
DisableProgramGroupPage=yes
CloseApplications=no
RestartApplications=no
RestartIfNeededByRun=no
Uninstallable=yes
#if IsTestBuild == 1
CreateUninstallRegKey=no
#endif
MinVersion=10.0.22621
Compression=lzma2
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "chinesesimplified"; MessagesFile: "{#InnoLanguages}\ChineseSimplified.isl"

[Tasks]
#if IsTestBuild == 0
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "快捷方式："
#endif

[Files]
Source: "{#PayloadDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
#if IsTestBuild == 0
Name: "{autoprograms}\StudySub\StudySub 实时双语字幕"; Filename: "{app}\StudySub.Captions.exe"
Name: "{autoprograms}\StudySub\首次设置检查"; Filename: "{app}\StudySub.Captions.exe"; Parameters: "--setup"
Name: "{autoprograms}\StudySub\浏览器组件设置"; Filename: "{app}\StudySub.Companion.exe"
Name: "{autoprograms}\StudySub\浏览器扩展管理"; Filename: "{app}\StudySub浏览器扩展.url"
Name: "{autodesktop}\StudySub 实时双语字幕"; Filename: "{app}\StudySub.Captions.exe"; Tasks: desktopicon
#endif

[Run]
#if IsTestBuild == 0
Filename: "{app}\StudySub.Captions.exe"; Parameters: "--setup"; Description: "打开 StudySub 首次设置检查"; Flags: postinstall skipifsilent
#endif

[UninstallDelete]
Type: files; Name: "{app}\installed-mode.flag"

[Code]
var
  UninstallClearHistory: Boolean;
  UninstallPendingCreated: Boolean;

#if IsTestBuild == 0
procedure ClearUninstallPending;
var
  PendingPath: String;
begin
  if UninstallPendingCreated then begin
    PendingPath := ExpandConstant('{app}\uninstall-pending.flag');
    if FileExists(PendingPath) then DeleteFile(PendingPath);
    UninstallPendingCreated := False;
  end;
end;
#endif

function GetDefaultInstallDirectory(Param: String): String;
begin
#if IsTestBuild == 1
  Result := ExpandConstant('{#TestRoot}\install');
#else
  Result := ExpandConstant('{localappdata}\Programs\StudySub');
#endif
end;

function NormalizePath(Value: String): String;
begin
  Result := ExpandConstant(Value);
  while (Length(Result) > 3) and (Result[Length(Result)] = '\') do
    Delete(Result, Length(Result), 1);
end;

function IsWithinDirectory(PathValue, DirectoryValue: String): Boolean;
var
  FullPath, FullDirectory: String;
begin
  FullPath := Lowercase(NormalizePath(PathValue));
  FullDirectory := Lowercase(NormalizePath(DirectoryValue));
  Result := (FullPath = FullDirectory) or
    (Copy(FullPath, 1, Length(FullDirectory) + 1) = FullDirectory + '\');
end;

function InitializeSetup(): Boolean;
begin
  Result := True;
#if IsTestBuild == 1
  if not IsWithinDirectory(ExpandFileName(ExpandConstant('{#TestRoot}')), ExpandFileName(ExpandConstant('{#WorkspaceRoot}\build\installer-validation'))) then begin
    MsgBox('TestRoot 不在工作区的 build/installer-validation 路径中。', mbCriticalError, MB_OK);
    Result := False;
  end;
#endif
end;

function InitializeUninstall(): Boolean;
var
  ResultCode: Integer;
  AssistantPath, InstalledFlag, PendingPath: String;
begin
  Result := True;
#if IsTestBuild == 0
  UninstallPendingCreated := False;
  UninstallClearHistory := False;
  if UninstallSilent then begin
    MsgBox('StudySub 卸载需要先确认历史保留和活动连接状态；请使用交互式卸载程序。', mbError, MB_OK);
    Result := False;
    exit;
  end;
  InstalledFlag := ExpandConstant('{app}\installed-mode.flag');
  if not FileExists(InstalledFlag) then begin
    MsgBox('此目录没有当前安装版标记。为避免清理便携版数据，卸载已取消。', mbCriticalError, MB_OK);
    Result := False;
    exit;
  end;
  PendingPath := ExpandConstant('{app}\uninstall-pending.flag');
  if not SaveStringToFile(PendingPath, 'StudySub uninstall maintenance' + #13#10, False) then begin
    MsgBox('无法建立本安装的卸载维护标记，卸载已取消。', mbCriticalError, MB_OK);
    Result := False;
    exit;
  end;
  UninstallPendingCreated := True;
  AssistantPath := ExpandConstant('{app}\StudySub.Captions.exe');
  if not FileExists(AssistantPath) then begin
    ClearUninstallPending;
    MsgBox('找不到 StudySub 卸载助手，已取消卸载以保护用户数据。', mbCriticalError, MB_OK);
    Result := False;
    exit;
  end;
  if not Exec(AssistantPath, '--uninstall-assistant', ExpandConstant('{app}'), SW_SHOWNORMAL,
      ewWaitUntilTerminated, ResultCode) then begin
    ClearUninstallPending;
    MsgBox('无法打开 StudySub 卸载选项，卸载已取消。', mbCriticalError, MB_OK);
    Result := False;
    exit;
  end;
  if (ResultCode = 10) or (ResultCode = 12) then UninstallClearHistory := False
  else if (ResultCode = 11) or (ResultCode = 13) then UninstallClearHistory := True
  else begin
    ClearUninstallPending;
    Result := False;
  end;
#endif
end;

procedure DeinitializeUninstall;
begin
#if IsTestBuild == 0
  ClearUninstallPending;
#endif
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    SaveStringToFile(ExpandConstant('{app}\installed-mode.flag'), 'StudySub installed mode' + #13#10, False);
end;

#if IsTestBuild == 1
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  AppPath, TestPath, WorkspaceValidationPath: String;
begin
  Result := '';
  AppPath := ExpandFileName(ExpandConstant('{app}'));
  TestPath := ExpandFileName(ExpandConstant('{#TestRoot}'));
  WorkspaceValidationPath := ExpandFileName(ExpandConstant('{#WorkspaceRoot}\build\installer-validation'));
  if not IsWithinDirectory(AppPath, TestPath) then
    Result := 'TestBuild 只能安装到 build/installer-validation 隔离目录。';
  if (Result = '') and not IsWithinDirectory(TestPath, WorkspaceValidationPath) then
    Result := 'TestRoot 不在工作区的 build/installer-validation 路径中。';
end;
#endif

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  ResultCode: Integer;
  ScriptPath, Args, AppPath: String;
begin
#if IsTestBuild == 0
  if CurUninstallStep = usUninstall then begin
    AppPath := ExpandConstant('{app}\StudySub.Captions.exe');
    Args := '--uninstall-commit';
    if UninstallClearHistory then Args := Args + ' --clear-history';
    if not Exec(AppPath, Args, ExpandConstant('{app}'), SW_SHOWNORMAL, ewWaitUntilTerminated, ResultCode) then begin
      MsgBox('无法运行 StudySub 数据清理；卸载已取消。', mbCriticalError, MB_OK);
      Abort;
    end;
    if ResultCode <> 0 then begin
      MsgBox('StudySub 无法安全完成所选数据清理，卸载已取消。', mbCriticalError, MB_OK);
      Abort;
    end;

    ScriptPath := ExpandConstant('{app}\caption-registration-ownership.ps1');
    if not FileExists(ScriptPath) then begin
      MsgBox('无法核实并清理浏览器连接登记，已取消卸载以避免遗留无效入口。', mbCriticalError, MB_OK);
      Abort;
    end;
    Args := '-NoProfile -ExecutionPolicy Bypass -File "' + ScriptPath + '" -InstallDirectory "' + ExpandConstant('{app}') + '"';
    if not Exec(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Args, '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then begin
      MsgBox('无法运行浏览器连接登记检查，已取消卸载。', mbCriticalError, MB_OK);
      Abort;
    end;
    if ResultCode <> 0 then begin
      MsgBox('未能安全清理属于此安装的浏览器连接登记，卸载已取消。请修复权限后重试。', mbCriticalError, MB_OK);
      Abort;
    end;
  end;
#endif
end;

#if GetEnv("STUDYSUB_ISPP_EVIDENCE_FILE") != ""
#call SaveToFile(GetEnv("STUDYSUB_ISPP_EVIDENCE_FILE"))
#endif
