; 本机界面预览。没有应用载荷、快捷方式、注册表、[Run] 和升级代码。
; 仅接受交互预览，阻止通过准备页面。AppId 与正式安装相互独立。
#define AppName "Fast Translation"
#define C4Preview
#ifndef AppVersion
  #error "Pass /DAppVersion from Directory.Build.props"
#endif

[Setup]
AppId=FastTranslation.WizardPreview
AppName={#AppName}
AppVerName={#AppName} [本地界面预览]
AppVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\FastTranslation
OutputDir=..\.agents\design
OutputBaseFilename=FastTranslation-C4-Preview
PrivilegesRequired=lowest
UsePreviousAppDir=no
DisableProgramGroupPage=yes
DisableDirPage=no
DisableReadyPage=no
Uninstallable=no
CreateUninstallRegKey=no
CloseApplications=no
RestartApplications=no
MinVersion=10.0
#ifdef PreviewBytes
ExtraDiskSpaceRequired={#PreviewBytes}
#endif

#include "WizardAppearance.iss"

[Code]
var
  CompareTheme: Boolean;

procedure PreviewKey(Sender: TObject; var Key: Word; Shift: TShiftState);
begin
  if (Key = 117) and (Shift = []) then begin  { F6，仅预览切换对照 }
    CompareTheme := not CompareTheme;
    Key := 0;
  end;
end;

function InitializeSetup: Boolean;
begin
  Result := not WizardSilent;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '仅供本地预览，禁止实际安装。';
end;

#include "WizardC4.iss"

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  if UpdateActive and (CurPageID = wpSelectDir) then begin
    Result := False;
    Exit;
  end;
  Result := (CurPageID = wpWelcome) or (CurPageID = wpSelectDir) or
    (CurPageID = wpSelectTasks);
  if (CurPageID = wpReady) and ((C4Page = wpFinished) or not C4Active) then
    WizardForm.Close;
end;

procedure CancelButtonClick(CurPageID: Integer; var Cancel, Confirm: Boolean);
begin
  Confirm := (C4Page = wpInstalling) and not UpdateActive;
end;
