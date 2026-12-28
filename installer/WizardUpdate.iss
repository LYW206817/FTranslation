{ 应用内更新与桌面窗口共用 2 倍图。光带高 194，两排步骤图标各高 32，
  最后一行依次为发现更新、空环、满环。文字、进度、控件均在运行时绘制。 }
const
  UpdateSizeX = 416;
  UpdateSizeY = 424;
  DialSize = 136;

var
  Dial, EmptyRing, FullRing: TBitmapImage;
  DownloadTitle, InstallTitle, RestartTitle: TLabel;

function SaveDC(DC: LongWord): Integer;
  external 'SaveDC@gdi32.dll stdcall';
function RestoreDC(DC: LongWord; Saved: Integer): Boolean;
  external 'RestoreDC@gdi32.dll stdcall';
function BeginPath(DC: LongWord): Boolean;
  external 'BeginPath@gdi32.dll stdcall';
function EndPath(DC: LongWord): Boolean;
  external 'EndPath@gdi32.dll stdcall';
function Pie(DC: LongWord; L, T, R, B, X1, Y1, X2, Y2: Integer): Boolean;
  external 'Pie@gdi32.dll stdcall';
function SelectClipPath(DC: LongWord; Mode: Integer): Boolean;
  external 'SelectClipPath@gdi32.dll stdcall';

function UpdateText(Text: String; X, Y, W, H, Size: Integer; Bold: Boolean): TLabel;
begin
  Result := NewText(Text, X, Y, W, H, Size, Bold);
  Result.Alignment := taCenter;
end;

procedure CreateUpdateControls;
begin
  Art := NewArt(0, 0, UpdateSizeX, UpdateSizeY);
  Dial := NewArt(140, 18, DialSize, DialSize);
  EmptyRing := NewArt(0, 0, DialSize, DialSize);
  FullRing := NewArt(0, 0, DialSize, DialSize);
  EmptyRing.Visible := False;
  FullRing.Visible := False;
  ProgressText := UpdateText('', 153, 80, 110, 40, 28, True);
  ProgressText.Font.Name := 'Segoe UI';
  Headline := UpdateText('正在安装更新', 20, 166, 376, 36, 24, True);
  VersionLine := UpdateText('{#AppName} {#AppVersion}', 20, 204, 376, 24, 14, False);
  VersionLine.Font.Name := 'Segoe UI';
  Detail := UpdateText('安装完成后，应用会自动打开。', 20, 246, 376, 25, 14, False);
  DownloadTitle := UpdateText('下载更新', 46, 326, 108, 22, 12, False);
  InstallTitle := UpdateText('安装更新', 154, 326, 108, 22, 12, True);
  RestartTitle := UpdateText('重新打开', 262, 326, 108, 22, 12, False);
  Secondary := NewButton('取消安装', 147, 362, 122, 36, @WindowClick);
  Minimize := NewButton('最小化', 336, 2, 38, 30, @WindowClick);
  Dismiss := NewButton('关闭', 374, 2, 38, 30, @WindowClick);
#ifdef C4Preview
  WizardForm.KeyPreview := True;
  WizardForm.OnKeyDown := @PreviewKey;
#endif
end;

procedure PaintUpdateProgress;
var
  DC: LongWord;
  Saved, W, R, X, Y: Integer;
  Angle: Extended;
  C: TCanvas;
begin
  C := Dial.Bitmap.Canvas;
  DC := C.Handle;
  W := Dial.Width;
  CopyArt(DC, 0, 0, W, W, EmptyRing.Bitmap.Canvas.Handle, 0, 0, W, W, $CC0020);
  if Percent > 0 then begin
    Angle := Percent * 0.062831853071796;
    R := W div 2;
    X := R + Round(W * 60 / 144 * Sin(Angle));
    Y := R - Round(W * 60 / 144 * Cos(Angle));
    Saved := SaveDC(DC);
    { GDI 的 Pie 是逆时针。用终点到 12 点的扇区裁出顺时针进度。 }
    if Percent < 100 then begin
      BeginPath(DC);
      Pie(DC, 0, 0, W, W, X, Y, R, 0);
      EndPath(DC);
      SelectClipPath(DC, 5);
    end;
    CopyArt(DC, 0, 0, W, W, FullRing.Bitmap.Canvas.Handle, 0, 0, W, W, $CC0020);
    RestoreDC(DC, Saved);
    C.Brush.Color := Accent;
    C.Pen.Color := Tone(clWhite, $352516);
    C.Pen.Width := Px(1);
    C.Ellipse(X-Px(4), Y-Px(4), X+Px(4), Y+Px(4));
  end;
  ProgressText.Caption := IntToStr(Percent) + '%';
  Dial.Invalidate;
end;

procedure LoadUpdateArt;
var
  Name: String;
  Sheet: TPngImage;
  DC, Src: LongWord;
  W: Integer;
begin
  if Night then Name := 'update-dark.png' else Name := 'update-light.png';
  if not FileExists(ExpandConstant('{tmp}\') + Name) then ExtractTemporaryFile(Name);
  Sheet := TPngImage.Create;
  try
    Sheet.LoadFromFile(ExpandConstant('{tmp}\') + Name);
    Src := Sheet.Canvas.Handle;
    DC := Art.Bitmap.Canvas.Handle;
    ScaleMode(DC, 4);
    CopyArt(DC, 0, 0, Art.Width, Px(194), Src, 0, 0, Sheet.Width, 388, $CC0020);
    CopyArt(DC, 0, Px(287), Art.Width, Px(32), Src, 0, 388, Sheet.Width, 64, $CC0020);
    W := Dial.Width;
    ScaleMode(EmptyRing.Bitmap.Canvas.Handle, 4);
    ScaleMode(FullRing.Bitmap.Canvas.Handle, 4);
    CopyArt(EmptyRing.Bitmap.Canvas.Handle, 0, 0, W, W, Src, 272, 516, 272, 272, $CC0020);
    CopyArt(FullRing.Bitmap.Canvas.Handle, 0, 0, W, W, Src, 544, 516, 272, 272, $CC0020);
  finally
    Sheet.Free;
  end;
end;

procedure PaintUpdate;
var
  C: TCanvas;
  Area: TRect;
begin
  C := Art.Bitmap.Canvas;
  C.Brush.Color := Tone(clWhite, $2E1B10);
  Area.Left := 0;
  Area.Top := 0;
  Area.Right := Art.Width;
  Area.Bottom := Art.Height;
  C.FillRect(Area);
  LoadUpdateArt;
  Headline.Font.Color := Ink;
  Detail.Font.Color := Muted;
  ProgressText.Font.Color := Ink;
  VersionLine.Font.Color := Muted;
  DownloadTitle.Font.Color := Muted;
  InstallTitle.Font.Color := Accent;
  RestartTitle.Font.Color := Muted;
  PaintUpdateProgress;
  PaintButton(Secondary);
  PaintButton(Minimize);
  PaintButton(Dismiss);
  Art.Invalidate;
end;
