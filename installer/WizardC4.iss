{ C4 流光。保留 Inno 的目录校验、任务选择、进度与安装后运行机制。
  预览入口只包含界面，不加载安装逻辑。 }
const
  C4Width = 712;
  C4Height = 470;
  PersonalizeKey = 'Software\Microsoft\Windows\CurrentVersion\Themes\Personalize';
  TaskHistoryKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{8B1F2C34-7A6D-4E58-9C21-5F3D8E7A1B60}_is1';

var
  C4Active, UpdateActive, Night, IsUpgrade, FieldFocused: Boolean;
  C4Page, C4Dpi, Percent, ClockTicks: Integer;
  NativeBounds: TRect;
  NativeBorder: TFormBorderStyle;
  Pulse, DragProc: LongWord;
  Surface: TPanel;
  Art, Field, Bar, Gradient, SuccessMark, Shortcut: TBitmapImage;
  ProductName, VersionLine, InstallAt, SizeHint, WarningText,
    Headline, Detail, ProgressText: TLabel;
  DesktopChoice, StartupChoice, LaunchChoice, StatisticsChoice: TNewCheckBox;
  DesktopText, StartupText, LaunchText, StatisticsText: TLabel;
  Primary, Secondary, Browse, Minimize, Dismiss, Hot: TBitmapButton;

#ifdef C4Preview
function IsWindowEnabled(Window: HWND): Boolean;
  external 'IsWindowEnabled@user32.dll stdcall';
#endif
function StartPulse(Window, ID: LongWord; Interval: Cardinal; Callback: LongWord): LongWord;
  external 'SetTimer@user32.dll stdcall';
function StopPulse(Window, ID: LongWord): Boolean;
  external 'KillTimer@user32.dll stdcall';
function RegisterDrag(Window, Callback, ID, Data: LongWord): Boolean;
  external 'SetWindowSubclass@comctl32.dll stdcall';
function UnregisterDrag(Window, Callback, ID: LongWord): Boolean;
  external 'RemoveWindowSubclass@comctl32.dll stdcall';
function HandleDefault(Window: HWND; Msg: Cardinal; W, L: LongWord): LongInt;
  external 'DefSubclassProc@comctl32.dll stdcall';
function GetWorkArea(Action, Param: Cardinal; var Area: TRect; Flags: Cardinal): Boolean;
  external 'SystemParametersInfoW@user32.dll stdcall';
function SetCorners(Window: HWND; Attribute: Cardinal; var Value: Integer; Size: Cardinal): Integer;
  external 'DwmSetWindowAttribute@dwmapi.dll stdcall';
function QueryCursor(var Point: TPoint): Boolean;
  external 'GetCursorPos@user32.dll stdcall';
function ToLocal(Window: HWND; var Point: TPoint): Boolean;
  external 'ScreenToClient@user32.dll stdcall';
function ScaleMode(DC: LongWord; Mode: Integer): Integer;
  external 'SetStretchBltMode@gdi32.dll stdcall';
function CopyArt(Dest: LongWord; X, Y, W, H: Integer; Src: LongWord;
  SrcX, SrcY, SrcW, SrcH: Integer; Op: Cardinal): Boolean;
  external 'StretchBlt@gdi32.dll stdcall';

function Px(Value: Integer): Integer;
begin
  Result := (Value * C4Dpi + 48) div 96;
end;

function Tone(Light, Dark: TColor): TColor;
begin
  if Night then Result := Dark else Result := Light;
end;

function Ink: TColor;
begin
  Result := Tone($3C2414, $FFF6F2);
end;

function Muted: TColor;
begin
  Result := Tone($856D59, $DAC0AE);
end;

function Accent: TColor;
begin
  Result := Tone($DA5616, $FFC09E);
end;

function InputColor: TColor;
begin
  Result := Tone(clWhite, $402A1B);
end;

procedure Typeface(F: TFont; Name: String; Size: Integer; Color: TColor; Bold: Boolean);
begin
  F.Name := Name;
  F.Height := -Px(Size);
  F.Color := Color;
  if Bold then F.Style := [fsBold] else F.Style := [];
end;

procedure PositionC4(Item: TControl; X, Y, W, H: Integer);
begin
  Item.SetBounds(Px(X), Px(Y), Px(W), Px(H));
end;

function NewArt(X, Y, W, H: Integer): TBitmapImage;
begin
  Result := TBitmapImage.Create(WizardForm);
  Result.Parent := Surface;
  Result.AutoSize := False;
  PositionC4(Result, X, Y, W, H);
  Result.Bitmap.Width := Result.Width;
  Result.Bitmap.Height := Result.Height;
end;

function NewText(Text: String; X, Y, W, H, Size: Integer; Bold: Boolean): TLabel;
begin
  Result := TLabel.Create(WizardForm);
  Result.Parent := Surface;
  Result.StyleElements := [];
  Result.AutoSize := False;
  Result.WordWrap := False;
  Result.ShowAccelChar := False;
  Result.Transparent := True;
  PositionC4(Result, X, Y, W, H);
  Result.Caption := Text;
  Typeface(Result.Font, 'Microsoft YaHei UI', Size, Ink, Bold);
end;

procedure ChoiceClick(Sender: TObject);
var
  Box: TNewCheckBox;
begin
  Box := TNewCheckBox(TLabel(Sender).FocusControl);
  WizardForm.ActiveControl := Box;
  Box.Checked := not Box.Checked;
end;

function NewChoice(Text: String; X, Y, W: Integer; var Title: TLabel): TNewCheckBox;
begin
  Result := TNewCheckBox.Create(WizardForm);
  Result.Parent := Surface;
  Result.StyleElements := [];
  { Windows 的主题文字不会跟随正在切换的背景。保留原生框和可访问名称，
    旁边用可点击的透明文字显示同一标题。 }
  Result.Caption := '   ' + Text;
  Result.Cursor := crHand;
  PositionC4(Result, X, Y, 16, 28);
  Title := NewText(Text, X+24, Y+4, W-24, 24, 14, False);
  Title.Cursor := crHand;
  Title.FocusControl := Result;
  Title.OnClick := @ChoiceClick;
  Typeface(Result.Font, 'Microsoft YaHei UI', 14, Ink, False);
end;

function NewButton(Text: String; X, Y, W, H: Integer; Click: TNotifyEvent): TBitmapButton;
begin
  Result := TBitmapButton.Create(WizardForm);
  Result.Parent := Surface;
  Result.AutoSize := False;
  Result.Caption := Text;
  Result.Cursor := crHand;
  Result.TabStop := True;
  Result.OnClick := Click;
  { TBitmapButton 固定保留 2 个物理像素供键盘焦点框使用。 }
  Result.SetBounds(Px(X)-2, Px(Y)-2, Px(W)+4, Px(H)+4);
  Result.Bitmap.Width := Result.Width-4;
  Result.Bitmap.Height := Result.Height-4;
end;

#include "WizardDrawing.iss"

function CmdLineParamExists(Name: String): Boolean;
var
  I: Integer;
begin
  Result := True;
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), Name) = 0 then Exit;
  Result := False;
end;

function ReadNight: Boolean;
var
  Value: Cardinal;
begin
  Result := IsDarkInstallMode;
  if RegQueryDWordValue(HKCU, PersonalizeKey, 'AppsUseLightTheme', Value) then
    Result := Value = 0;
#ifdef C4Preview
  if CmdLineParamExists('/NIGHT') then Result := True;
  if CmdLineParamExists('/DAY') then Result := False;
  if CompareTheme then Result := not Result;
#endif
end;

function DragHeader(Window: HWND; Msg: Cardinal; W, L, ID, Data: LongWord): LongInt;
begin
  if (Msg = $0201) and ((L shr 16) < Px(48)) then begin
    PostMessage(WizardForm.Handle, $0112, $F012, 0);  { SC_MOVE + HTCAPTION }
    Result := 0;
  end else
    Result := HandleDefault(Window, Msg, W, L);
end;

procedure PrimaryClick(Sender: TObject);
begin
#ifdef C4Preview
  if C4Page = wpFinished then begin
    WizardForm.Close;
    Exit;
  end;
#endif
  if WizardForm.NextButton.Enabled and WizardForm.NextButton.Visible then
    WizardForm.NextButton.OnClick(WizardForm.NextButton);
end;

procedure WindowClick(Sender: TObject);
begin
  if Sender = Minimize then PostMessage(WizardForm.Handle, $0112, $F020, 0)
  else if C4Page = wpFinished then PrimaryClick(Sender)
  else if WizardForm.CancelButton.Enabled then WizardForm.Close;
end;

#include "WizardUpdate.iss"

procedure BrowseClick(Sender: TObject);
begin
  WizardForm.DirBrowseButton.OnClick(WizardForm.DirBrowseButton);
end;

procedure LaunchChanged(Sender: TObject);
begin
  if (C4Page = wpFinished) and (WizardForm.RunList.Items.Count = 1) then
    WizardForm.RunList.Checked[0] := LaunchChoice.Checked;
end;

function PreviouslyChecked(Tasks, Name: String): Boolean;
begin
  Result := Pos(',' + Name + ',', ',' + Lowercase(Tasks) + ',') > 0;
end;

procedure LoadChoices;
var
  Tasks: String;
begin
  IsUpgrade := WizardForm.PrevAppDir <> '';
  Tasks := '';
#ifdef C4Preview
  IsUpgrade := CmdLineParamExists('/UPGRADE');
  if IsUpgrade then Tasks := 'desktopicon';
#else
  if IsUpgrade then
    RegQueryStringValue(HKCU64, TaskHistoryKey, 'Inno Setup: Selected Tasks', Tasks);
#endif
  DesktopChoice.Checked := PreviouslyChecked(Tasks, 'desktopicon');
#ifndef C4Preview
  StartupChoice.Checked := AutoStartEnabled;
  StatisticsChoice.Checked := StatisticsEnabled;
#else
  StartupChoice.Checked := PreviouslyChecked(Tasks, 'autostart');
  StatisticsChoice.Checked := True;
#endif
end;

procedure FocusPath(Sender: TObject);
begin
  WizardForm.ActiveControl := WizardForm.DirEdit;
end;

procedure InitDirectory;
begin
  InstallAt := NewText('安装位置', 46, 177, 150, 24, 14, True);
  SizeHint := NewText(WizardForm.DiskSpaceLabel.Caption, 211, 178, 267, 22, 13, False);
  SizeHint.Alignment := taRightJustify;
  Field := NewArt(46, 206, 432, 43);
  Field.OnClick := @FocusPath;
  Field.Cursor := crIBeam;
  WizardForm.DirEdit.ShowHint := True;
  WizardForm.DirEdit.Hint := WizardForm.DirEdit.Text;
  WizardForm.DirEdit.Parent := Surface;
  WizardForm.DirEdit.StyleElements := [];
  WizardForm.DirEdit.AutoSize := False;
  WizardForm.DirEdit.BorderStyle := bsNone;
  Typeface(WizardForm.DirEdit.Font, 'Segoe UI', 13, Ink, False);
  PositionC4(WizardForm.DirEdit, 59, 218, 339, 22);
  Browse := NewButton('更改', 407, 213, 65, 29, @BrowseClick);
  DesktopChoice := NewChoice('创建桌面快捷方式', 46, 271, 160, DesktopText);
  StartupChoice := NewChoice('开机自动启动', 217, 271, 150, StartupText);
  StatisticsChoice := NewChoice('匿名统计安装、升级及启动情况（设置中可关闭）', 46, 301, 440, StatisticsText);
  WarningText := NewText('安装时会关闭 Fast Translation，请先保存工作。', 46, 335, 432, 24, 13, False);
  LoadChoices;
end;

procedure CreateControls;
begin
  Art := NewArt(0, 0, C4Width, C4Height);
  ProductName := NewText('{#AppName}', 120, 66, 391, 48, 31, True);
  ProductName.Font.Name := 'Segoe UI';
  VersionLine := NewText('Windows 版   ·   {#AppVersion}', 142, 112, 362, 25, 13, False);
#ifdef C4Preview
  VersionLine.Caption := VersionLine.Caption + '   ·   本地预览';
  WizardForm.KeyPreview := True;
  WizardForm.OnKeyDown := @PreviewKey;
#else
  #ifdef FastTranslationLocalDiagnostic
  VersionLine.Caption := VersionLine.Caption + '   ·   LOCAL TEST - DO NOT DISTRIBUTE';
  VersionLine.Font.Height := -Px(11);
  #endif
#endif
  InitDirectory;
  SuccessMark := NewArt(46, 178, 23, 23);
  Shortcut := NewArt(141, 222, 190, 28);
  Headline := NewText('', 46, 174, 312, 40, 23, True);
  Detail := NewText('', 46, 244, 428, 45, 14, False);
  ProgressText := NewText('', 379, 178, 95, 32, 17, True);
  ProgressText.Alignment := taRightJustify;
  Bar := NewArt(46, 224, 428, 6);
  PrepareGradient;
  LaunchChoice := NewChoice('完成后启动 Fast Translation', 46, 279, 340, LaunchText);
  LaunchChoice.OnClick := @LaunchChanged;
  Primary := NewButton('开始安装', 46, 375, 156, 44, @PrimaryClick);
  Secondary := NewButton('取消', 220, 375, 60, 44, @WindowClick);
  Minimize := NewButton('最小化', 622, 2, 42, 30, @WindowClick);
  Dismiss := NewButton('关闭', 668, 2, 42, 30, @WindowClick);
end;

procedure SetDirectoryVisible(Show: Boolean);
begin
  InstallAt.Visible := Show;
  SizeHint.Visible := Show;
  Field.Visible := Show;
  WizardForm.DirEdit.Visible := Show;
  Browse.Visible := Show;
  DesktopChoice.Visible := Show;
  DesktopText.Visible := Show;
  StartupText.Visible := Show;
  StartupChoice.Visible := Show;
  StatisticsChoice.Visible := Show;
  StatisticsText.Visible := Show;
  WarningText.Visible := Show and IsUpgrade;
end;

procedure ShowC4Page(Page: Integer);
var
  Entry, Busy, Done: Boolean;
begin
  C4Page := Page;
  Entry := Page = wpSelectDir;
  Done := Page = wpFinished;
  Busy := (Page = wpInstalling) or (Page = wpPreparing);
  SetDirectoryVisible(Entry);
  Headline.Visible := not Entry;
  Detail.Visible := not Entry;
  SuccessMark.Visible := Done;
  Shortcut.Visible := Done;
  LaunchChoice.Visible := Done;
  LaunchText.Visible := Done;
  ProgressText.Visible := Page = wpInstalling;
  Bar.Visible := Busy;
  Primary.Visible := Entry or Done;
  Secondary.Visible := Entry or ((Page = wpInstalling) and WizardForm.CancelButton.Enabled);
  Dismiss.Enabled := Done or Secondary.Visible;
  if Entry then begin
    if IsUpgrade then Primary.Caption := '覆盖安装' else Primary.Caption := '开始安装';
    Secondary.Left := Px(220)-2;
  end;
  if Busy then begin
    Percent := 0;
    PaintProgress;
    Secondary.Left := Px(46)-2;
    Headline.Left := Px(46);
    PositionC4(Detail, 46, 244, 428, 45);
    Headline.Caption := '正在安装';
    Detail.Caption := '正在复制程序文件…';
    if Page = wpPreparing then Detail.Caption := '正在准备安装…';
  end;
  if Done then begin
    Headline.Left := Px(79);
    Headline.Caption := '安装完成';
    PositionC4(Detail, 46, 226, 94, 27);
    Detail.Caption := '选中文字，按';
    Primary.Caption := '完成';
    if WizardForm.RunList.Items.Count = 1 then
      LaunchChoice.Checked := WizardForm.RunList.Checked[0]
    else LaunchChoice.Checked := True;
  end;
  PaintButton(Primary);
  PaintButton(Secondary);
  Surface.Visible := True;
  Surface.BringToFront;
  if Primary.CanFocus then WizardForm.ActiveControl := Primary;
  Surface.Update;
end;

procedure CurInstallProgressChanged(CurProgress, MaxProgress: Integer);
var
  Value: Integer;
begin
  if not (C4Active or UpdateActive) or (C4Page <> wpInstalling) or (MaxProgress <= 0) then Exit;
  Value := (Int64(CurProgress) * 100) div MaxProgress;
  if (Value < 0) or (Value > 100) or (Value = Percent) then Exit;
  Percent := Value;
  if UpdateActive then begin
    PaintUpdateProgress;
    Exit;
  end;
  if Value >= 99 then Detail.Caption := '正在完成安装…';
  PaintProgress;
end;

function HoverAt(P: TPoint; B: TBitmapButton): Boolean;
begin
  Result := False;
  if B = nil then Exit;
  Result := B.Enabled and B.Visible and
    (P.X >= B.Left) and (P.Y >= B.Top) and
    (P.X < B.Left+B.Width) and (P.Y < B.Top+B.Height);
end;

procedure UpdateHover;
var
  P: TPoint;
  NewHot, WasHot: TBitmapButton;
begin
  NewHot := nil;
  if WizardForm.Active and QueryCursor(P) and ToLocal(Surface.Handle, P) then begin
    if HoverAt(P, Primary) then NewHot := Primary
    else if HoverAt(P, Secondary) then NewHot := Secondary
    else if HoverAt(P, Browse) then NewHot := Browse
    else if HoverAt(P, Minimize) then NewHot := Minimize
    else if HoverAt(P, Dismiss) then NewHot := Dismiss;
  end;
  if Hot = NewHot then Exit;
  WasHot := Hot;
  Hot := NewHot;
  if WasHot <> nil then PaintButton(WasHot);
  if Hot <> nil then PaintButton(Hot);
end;

procedure SyncUpdateActions;
begin
  Secondary.Visible := (C4Page = wpInstalling) and WizardForm.CancelButton.Enabled;
  Dismiss.Visible := C4Page = wpInstalling;
  Dismiss.Enabled := Secondary.Visible;
end;

procedure Tick(Window: HWND; Msg: Cardinal; ID: LongWord; Time: Cardinal);
var
  Dark: Boolean;
begin
  if not (C4Active or UpdateActive) or (ID <> Pulse) or not Surface.Visible then Exit;
  ClockTicks := (ClockTicks + 1) mod 10;
  if ClockTicks = 0 then begin
    if C4Active and Field.Visible and (WizardForm.DirEdit.Text <> WizardForm.DirEdit.Hint) then
      WizardForm.DirEdit.Hint := WizardForm.DirEdit.Text;
    Dark := ReadNight;
    if Night <> Dark then begin
      Night := Dark;
      if UpdateActive then PaintUpdate else ApplyTheme;
    end;
  end;
  if C4Active and Field.Visible and (FieldFocused <> (WizardForm.DirEdit.Focused or Browse.Focused)) then
    PaintField;
  if UpdateActive then SyncUpdateActions;
  UpdateHover;
#ifdef C4Preview
  if (C4Page = wpInstalling) and IsWindowEnabled(WizardForm.Handle) then begin
    if Percent < 100 then CurInstallProgressChanged(Percent+1, 100)
    else if UpdateActive then CurInstallProgressChanged(0, 100)
    else ShowC4Page(wpFinished);
  end;
#endif
end;

function HasTaskOverrides(Task: String): Boolean;
var
  I: Integer;
  Arg, Items: String;
begin
  Result := True;
  for I := 1 to ParamCount do begin
    Arg := Uppercase(ParamStr(I));
    if (Pos('/TASKS=', Arg) = 1) or (Pos('/LOADINF=', Arg) = 1) then Exit;
    if Pos('/MERGETASKS=', Arg) <> 1 then Continue;
    if Task = '' then Exit;
    { 仅覆盖其他任务时，仍须继承自启和匿名统计各自的实际状态。 }
    Items := Copy(Arg, Length('/MERGETASKS=') + 1, Length(Arg));
    if PreviouslyChecked(Items, Task) or PreviouslyChecked(Items, '!' + Task) then Exit;
  end;
  Result := False;
end;

procedure FitToScreen(W, H: Integer);
var
  Work: TRect;
  Limit: Integer;
begin
  C4Dpi := WizardForm.Font.PixelsPerInch;
#ifdef C4Preview
  Limit := StrToIntDef(ExpandConstant('{param:DPI|0}'), 0);
  if (Limit >= 96) and (Limit <= 288) then C4Dpi := Limit;
#endif
  if not GetWorkArea(48, 0, Work, 0) then Exit;  { SPI_GETWORKAREA }
  Limit := (Work.Right - Work.Left - 16) * 96 div W;
  if Limit < C4Dpi then C4Dpi := Limit;
  Limit := (Work.Bottom - Work.Top - 16) * 96 div H;
  if Limit < C4Dpi then C4Dpi := Limit;
end;

procedure CreateSurface(W, H: Integer);
var
  RoundCorners: Integer;
begin
  FitToScreen(W, H);
  Night := ReadNight;
  WizardForm.BorderStyle := bsNone;
  WizardForm.ClientWidth := Px(W);
  WizardForm.ClientHeight := Px(H);
  RoundCorners := 2;
  SetCorners(WizardForm.Handle, 33, RoundCorners, 4);
  Surface := TPanel.Create(WizardForm);
  Surface.Parent := WizardForm;
  Surface.StyleElements := [];
  Surface.ParentBackground := False;
  Surface.BevelOuter := bvNone;
  PositionC4(Surface, 0, 0, W, H);
  if UpdateActive then begin
    CreateUpdateControls;
    PaintUpdate;
  end else begin
    CreateControls;
    ApplyTheme;
  end;
  DragProc := CreateCallback(@DragHeader);
  RegisterDrag(Surface.Handle, DragProc, 1, 0);
  Pulse := StartPulse(WizardForm.Handle, 43271, 65, CreateCallback(@Tick));
end;

procedure InitializeWizard;
begin
  { 只有应用内更新接管静默向导，命令行指定任务和高对比度保留原生流程。 }
#ifdef C4Preview
  UpdateActive := CmdLineParamExists('/UPDATEUI');
#else
  CaptureStatisticsPreference;
  UpdateActive := WizardSilent and (UpdatePid <> 0) and not CmdLineParamExists('/VERYSILENT');
#endif
  if UpdateActive then WizardForm.FilenameLabel.Visible := False;
  UpdateActive := UpdateActive and not HighContrastActive and not HasTaskOverrides('');
  C4Active := not UpdateActive and not WizardSilent and not HighContrastActive and not HasTaskOverrides('');
  if C4Active then CreateSurface(C4Width, C4Height);
end;

procedure DeinitializeSetup;
begin
#ifndef C4Preview
  FinishStatistics;
#endif
  C4Active := False;
  UpdateActive := False;
  if Pulse <> 0 then StopPulse(WizardForm.Handle, Pulse);
  if DragProc <> 0 then UnregisterDrag(Surface.Handle, DragProc, 1);
end;

procedure ChooseTask(Name: String; Enabled: Boolean);
begin
  if Enabled then WizardSelectTasks(Name) else WizardSelectTasks('!' + Name);
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := False;
#ifdef C4Preview
  if UpdateActive then begin
    Result := PageID = wpWelcome;
    Exit;
  end;
#endif
#ifndef C4Preview
  if (PageID = wpSelectTasks) and not C4Active then begin
    if not HasTaskOverrides('statistics') then ChooseTask('statistics', StatisticsEnabled);
    if not HasTaskOverrides('autostart') then ChooseTask('autostart', AutoStartEnabled);
  end;
#endif
  if not C4Active then Exit;
  if PageID = wpWelcome then Result := True;
  { Inno 到达任务页时才生成任务。保留目录页原生检查和 [Tasks] 的实际执行。 }
  if PageID = wpSelectTasks then begin
    if WizardForm.CurPageID = wpSelectDir then begin
      ChooseTask('desktopicon', DesktopChoice.Checked);
      ChooseTask('autostart', StartupChoice.Checked);
      ChooseTask('statistics', StatisticsChoice.Checked);
    end;
    Result := True;
  end;
#ifndef C4Preview
  if PageID = wpReady then Result := True;
#endif
end;

{ /SILENT 在调用 PrepareToInstall 之前就会显示 wpPreparing。
  首次显示前完成改尺寸和绘制，进入安装页后只更新同一面板的状态。 }
procedure ShowUpdatePage(Page: Integer);
begin
  C4Page := Page;
  if Surface = nil then begin
    NativeBorder := WizardForm.BorderStyle;
    NativeBounds.Left := WizardForm.Left;
    NativeBounds.Top := WizardForm.Top;
    NativeBounds.Right := WizardForm.Left + WizardForm.Width;
    NativeBounds.Bottom := WizardForm.Top + WizardForm.Height;
    WizardForm.OuterNotebook.Visible := False;
    CreateSurface(UpdateSizeX, UpdateSizeY);
    WizardForm.Left := (NativeBounds.Left + NativeBounds.Right - WizardForm.Width) div 2;
    WizardForm.Top := (NativeBounds.Top + NativeBounds.Bottom - WizardForm.Height) div 2;
    Surface.BringToFront;
  end;
  if Page = wpPreparing then Headline.Caption := '正在准备更新'
  else Headline.Caption := '正在安装更新';
  SyncUpdateActions;
  Surface.Update;
end;

{ 准备失败或要求重启时，Inno 会带着说明再次进入准备页。恢复原生布局和操作。 }
procedure RestorePreparationPage;
begin
  UpdateActive := False;
  if Surface = nil then Exit;
  if Pulse <> 0 then StopPulse(WizardForm.Handle, Pulse);
  Pulse := 0;
  Surface.Visible := False;
  WizardForm.BorderStyle := NativeBorder;
  WizardForm.SetBounds(NativeBounds.Left, NativeBounds.Top,
    NativeBounds.Right - NativeBounds.Left, NativeBounds.Bottom - NativeBounds.Top);
  WizardForm.OuterNotebook.Visible := True;
end;

procedure CurPageChanged(CurPageID: Integer);
var
  UseC4: Boolean;
begin
  if UpdateActive then begin
#ifdef C4Preview
    if CurPageID = wpSelectDir then ShowUpdatePage(wpInstalling);
#else
    if (CurPageID = wpPreparing) and WizardForm.PreparingLabel.Visible then
      RestorePreparationPage
    else if (CurPageID = wpPreparing) or (CurPageID = wpInstalling) then
      ShowUpdatePage(CurPageID);
#endif
    Exit;
  end;
  if not C4Active or (CurPageID = wpWelcome) then Exit;
#ifdef C4Preview
  if CurPageID = wpReady then begin
    Log('C4 preview tasks: ' + WizardSelectedTasks(False));
    ShowC4Page(wpInstalling);
    Exit;
  end;
#endif
  { 遇到重启、准备失败等特殊页，保留 Inno 自己的说明和操作。 }
  UseC4 := (CurPageID = wpSelectDir) or (CurPageID = wpInstalling) or
    ((CurPageID = wpFinished) and not WizardForm.YesRadio.Visible and
     (WizardForm.RunList.Items.Count = 1));
  WizardForm.OuterNotebook.Visible := not UseC4;
  WizardForm.NextButton.TabStop := not UseC4;
  WizardForm.BackButton.TabStop := not UseC4;
  WizardForm.CancelButton.TabStop := not UseC4;
  Surface.Visible := UseC4;
  if UseC4 then ShowC4Page(CurPageID);
end;
