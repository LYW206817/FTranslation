; Fast Translation 安装器。
; 用它替掉 v1.x 的 WiX MSI，原因有两条（都是用户提的）：要一个经典安装向导，让用户
; 自选安装目录，还要一条程序自己就能触发的无人值守升级路径。
; 按用户安装（不弹 UAC），这样自动更新永远不会弹同意框。

#define AppName "Fast Translation"
#define AppVersion "1.5.15"
#define AppPublisher "FastTranslation Project"
#define AppExeName "FastTranslation.exe"

#ifndef AppPayloadDirectory
  #define AppPayloadDirectory "..\publish\ft-folder"
#endif

#ifdef FastTranslationLocalDiagnostic
  #define SetupFileName "FastTranslation-" + AppVersion + "-Setup-LOCAL-TEST-DO-NOT-DISTRIBUTE"
  #define SetupDisplayName AppName + " " + AppVersion + " [LOCAL TEST - DO NOT DISTRIBUTE]"
#else
  #define ApprovedFingerprintFile SourcePath + "..\tools\qa\approved-update-key.sha256"
  #if !FileExists(ApprovedFingerprintFile)
    #error "Official packaging requires the independently approved update key fingerprint. Use FastTranslationLocalDiagnostic for local compiler verification."
  #endif
  #define KeyCheckScript SourcePath + "..\tools\qa\assert-official-update-package.ps1"
  #define DQ '"'
  #if Exec("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -File " + DQ + KeyCheckScript + DQ + " -AppAssembly " + DQ + AppPayloadDirectory + "\FastTranslation.dll" + DQ + " -ExpectedVersion " + AppVersion, SourcePath, 1, 0) != 0
    #error "Official packaging rejected the staged application update key."
  #endif
  #define SetupFileName "FastTranslation-" + AppVersion + "-Setup"
  #define SetupDisplayName AppName + " " + AppVersion
#endif

[Setup]
; AppId 与 MSI 的 product code 不同：这是另一个包，如果复用
; MSI 身份，Windows Installer 会去尝试修复旧的那个。
AppId={{8B1F2C34-7A6D-4E58-9C21-5F3D8E7A1B60}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#SetupDisplayName}
AppPublisher={#AppPublisher}
AppPublisherURL=https://github.com/LYW206817/FTranslation-Updates
AppSupportURL=https://github.com/LYW206817/FTranslation-Updates
DefaultDirName={localappdata}\Programs\FastTranslation
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; 默认值是 "auto"：只要这个 AppId 已注册，就隐藏目录页 ——
; 这就是升级时看不到改路径入口的原因。改成始终显示该页。
DisableDirPage=no
; 静默升级必须保留用户当初选的目录。
UsePreviousAppDir=yes
PrivilegesRequired=lowest
OutputDir=..\publish\dist
OutputBaseFilename={#SetupFileName}
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName}
Compression=lzma2/ultra64
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
; 应用是托盘程序，关闭按钮只是隐藏窗口，所以 Restart Manager 无法
; 关掉它。升级路径改为显式等待调用方的 PID（见 [Code]）。
CloseApplications=no
RestartApplications=no
DisableWelcomePage=no

#include "WizardAppearance.iss"

[CustomMessages]
zh.LaunchApp=启动 {#AppName}
zh.PrepareCaption=正在准备安装
zh.PrepareDesc=正在清理上一版留下的组件,请稍候…

[Files]
Source: "{#AppPayloadDirectory}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{group}\{cm:UninstallProgram,{#AppName}}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Run]
; 静默升级时也会执行（没有 skipifsilent）：应用把安装交给我们后退出，
; 否则就没有别的东西能把它重新拉起来。
Filename: "{app}\{#AppExeName}"; Parameters: "{code:LaunchSource}"; Description: "{cm:LaunchApp}"; Flags: nowait postinstall

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; \
    ValueName: "FastTranslation"; Flags: deletevalue; Check: ShouldRemoveAutoStart
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; \
    ValueName: "FastTranslation"; ValueData: """{app}\{#AppExeName}"" --autostart"; Flags: uninsdeletevalue; Check: ShouldRegisterAutoStart

[Code]
const
  UninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall';
  StartupKey = 'Software\Microsoft\Windows\CurrentVersion\Run';

var
  UpdatePid: Cardinal;

function OpenProcess(dwDesiredAccess: Cardinal; bInheritHandle: Boolean; dwProcessId: Cardinal): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function WaitForSingleObject(hHandle: THandle; dwMilliseconds: Cardinal): Cardinal;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function CloseHandle(hObject: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

{ /UPDATEPID= —— 应用自我升级时设置。 }
procedure ParseUpdatePid();
var
  i, p: Integer;
  param: String;
begin
  UpdatePid := 0;
  for i := 1 to ParamCount do
  begin
    param := ParamStr(i);
    if CompareText(Copy(param, 1, 11), '/UPDATEPID=') = 0 then
    begin
      p := StrToIntDef(Copy(param, 12, Length(param)), 0);
      if p > 0 then
        UpdatePid := Cardinal(p);
    end;
  end;
end;

function WaitForUpdateProcess(): Boolean;
var
  h: THandle;
  rc: Cardinal;
begin
  Result := True;
  if UpdatePid = 0 then Exit;
  h := OpenProcess($00100000, False, UpdatePid);
  if h = 0 then
  begin
    { ERROR_INVALID_PARAMETER 表示 PID 已不存在；其他错误无法确认退出。 }
    Result := DLLGetLastError = 87;
    Exit;
  end;
  try
    Log(Format('waiting for the updating app (pid %d) to exit', [UpdatePid]));
    rc := WaitForSingleObject(h, 60000);
    Log(Format('wait result %d for pid %d', [rc, UpdatePid]));
    Result := rc = 0;
  finally
    CloseHandle(h);
  end;
end;

{ 应用是托盘程序：关闭按钮只是隐藏窗口，所以 Restart Manager（
  CloseApplications 那套机制）关不掉它，它加载过的每个文件都拒绝被覆盖。
  用户下载 Setup.exe 在应用还缩在托盘时运行，会在中途撞上
  "DeleteFile failed; code 5"。这里直接杀掉它是安全的——它没有未保存的状态，
  而且 [Run] 会把它重新启动——自我更新时也无害，那时它已经退出了。 }
procedure CloseRunningApp();
var
  rc: Integer;
begin
  if UpdatePid <> 0 then Exit;
  if not Exec('taskkill.exe', '/f /im ' + '{#AppExeName}', '', SW_HIDE, ewWaitUntilTerminated, rc) then
    Log('taskkill could not be started')
  else
    Log(Format('taskkill returned %d (128 = no such process)', [rc]));
end;

#include "ReleaseNotes.iss"

{ 卸载 1.0.x 的 MSI。否则两个包会在同一目录里拥有重叠的文件，
  之后 MSI 修复会删掉它认为属于自己的那份（v29 事故）。 }
procedure UninstallLegacyMsi();
var
  roots: array[0..2] of Integer;
  root, i, j, rc: Integer;
  names: TArrayOfString;
  displayName, uninstallString: String;
begin
  roots[0] := HKEY_CURRENT_USER;
  roots[1] := HKEY_LOCAL_MACHINE;
  roots[2] := HKEY_LOCAL_MACHINE_32;
  for i := 0 to 2 do
  begin
    root := roots[i];
    if not RegGetSubkeyNames(root, UninstallKey, names) then Continue;
    for j := 0 to GetArrayLength(names) - 1 do
    begin
      if not RegQueryStringValue(root, UninstallKey + '\' + names[j], 'DisplayName', displayName) then Continue;
      if CompareText(displayName, 'Fast Translation') <> 0 then Continue;
      if Copy(names[j], 1, 1) <> '{' then Continue;
      if not RegQueryStringValue(root, UninstallKey + '\' + names[j], 'UninstallString', uninstallString) then Continue;
      if Pos('msiexec', Lowercase(uninstallString)) = 0 then Continue;
      RememberLegacyMsi(root, names[j], uninstallString);
      Log('uninstalling legacy MSI ' + names[j]);
      Exec('msiexec.exe', '/x ' + names[j] + ' /qn /norestart', '', SW_HIDE, ewWaitUntilTerminated, rc);
    end;
  end;
end;

{ 用户可能在设置里改变过自启。只接管旧目录或本次安装目录的标准命令，
  其他路径、自定义参数或无法读取的登记一律不改。 }
function StartupMatches(const Command, Directory: String): Boolean;
var
  Exe: String;
begin
  Result := False;
  if Directory = '' then Exit;
  Exe := '"' + AddBackslash(Directory) + '{#AppExeName}"';
  Result := (CompareText(Command, Exe) = 0) or (CompareText(Command, Exe + ' --autostart') = 0);
end;

function AutoStartEnabled: Boolean;
var
  Command: String;
begin
  Result := RegQueryStringValue(HKCU64, StartupKey, 'FastTranslation', Command) and
    (StartupMatches(Command, WizardForm.PrevAppDir) or StartupMatches(Command, WizardDirValue));
end;

function ShouldRegisterAutoStart: Boolean;
begin
  Result := WizardIsTaskSelected('autostart') and
    (not RegValueExists(HKCU64, StartupKey, 'FastTranslation') or AutoStartEnabled);
end;

function ShouldRemoveAutoStart: Boolean;
begin
  Result := not WizardIsTaskSelected('autostart') and AutoStartEnabled;
end;

#include "Distribution.iss"
#include "WizardC4.iss"

{ 旧 MSI 必须在新文件落地之前清掉：两个包会抢占同样的路径。
  C4 在当前窗口显示准备状态，内置向导沿用跑马灯，静默升级不显示额外页面。 }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  page: TOutputMarqueeProgressWizardPage;
begin
  Result := '';
  NeedsRestart := False;
  BeginStatistics(WizardIsTaskSelected('statistics'));
  if C4Active then ShowC4Page(wpPreparing);
  if not WaitForUpdateProcess() then
  begin
    Result := '未能确认旧版 Fast Translation 已退出，已停止安装。关闭旧版程序后再试。';
    PreparationFailed := True;
    Log(Result);
    Exit;
  end;
  if WizardSilent() or C4Active then
  begin
    CloseRunningApp();
    UninstallLegacyMsi();
    Exit;
  end;
  page := CreateOutputMarqueeProgressPage(ExpandConstant('{cm:PrepareCaption}'),
    ExpandConstant('{cm:PrepareDesc}'));
  try
    page.Show();
    page.Animate();
    CloseRunningApp();
    UninstallLegacyMsi();
  finally
    page.Hide();
  end;
end;

function InitializeSetup(): Boolean;
begin
  ParseUpdatePid();
  Log('localappdata = ' + ExpandConstant('{localappdata}'));
  Log('default dir = ' + ExpandConstant('{localappdata}\Programs\FastTranslation'));
  Log('previous dir = ' + GetPreviousData('AppDir', '<none>'));
  Result := True;
end;
