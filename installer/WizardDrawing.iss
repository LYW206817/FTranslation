{ 只缩放一次背景。组件底图从同一张已缩放画布取样，避免深色和高 DPI 下的色块。 }
procedure PaintScene;
var
  Picture: TPngImage;
  Name: String;
  DC: LongWord;
begin
  if Night then Name := 'c4-dark.png' else Name := 'c4-light.png';
  if not FileExists(ExpandConstant('{tmp}\') + Name) then ExtractTemporaryFile(Name);
  Picture := TPngImage.Create;
  try
    Picture.LoadFromFile(ExpandConstant('{tmp}\') + Name);
    DC := Art.Bitmap.Canvas.Handle;
    ScaleMode(DC, 4); { HALFTONE }
    CopyArt(DC, 0, 0, Art.Width, Art.Height, Picture.Canvas.Handle, 0, 0,
      Picture.Width, Picture.Height, $CC0020);
    Art.Invalidate;
  finally
    Picture.Free;
  end;
end;

procedure Underlay(B: TBitmap; X, Y: Integer);
begin
  CopyArt(B.Canvas.Handle, 0, 0, B.Width, B.Height, Art.Bitmap.Canvas.Handle,
    X, Y, B.Width, B.Height, $CC0020);
end;

procedure Rounded(C: TCanvas; W, H, Radius: Integer; Fill, Edge: TColor);
begin
  C.Brush.Style := bsSolid;
  C.Brush.Color := Fill;
  C.Pen.Color := Edge;
  C.Pen.Width := Px(1);
  C.RoundRect(0, 0, W, H, Px(2*Radius), Px(2*Radius));
  C.Brush.Style := bsClear;
end;

procedure PaintField;
var
  Edge: TColor;
  C: TCanvas;
begin
  FieldFocused := WizardForm.DirEdit.Focused or Browse.Focused;
  Edge := Tone($E5D7CC, $6C5343);
  if FieldFocused then Edge := Tone($ED7039, $FF9965);
  Underlay(Field.Bitmap, Field.Left, Field.Top);
  C := Field.Bitmap.Canvas;
  Rounded(C, Field.Width, Field.Height, 8, InputColor, Edge);
  C.Pen.Color := Tone($F1E5DC, $6C5343);
  C.MoveTo(Px(357), Px(12));
  C.LineTo(Px(357), Px(31));
  Field.Invalidate;
end;

procedure Centered(C: TCanvas; W, H: Integer; Text: String; Offset: Integer);
begin
  C.TextOut((W - C.TextWidth(Text)) div 2 + Offset, (H - C.TextHeight(Text)) div 2, Text);
end;

procedure Glyph(C: TCanvas; W, H: Integer; Code: String; Size: Integer; Color: TColor);
begin
  Typeface(C.Font, 'Segoe MDL2 Assets', Size, Color, False);
  Centered(C, W, H, Code, 0);
end;

procedure PaintPrimary(Button: TBitmapButton; C: TCanvas; W, H: Integer);
var
  Fill: TColor;
  Offset: Integer;
begin
  Fill := Tone($F15F23, $EC632B);
  if Button = Hot then Fill := Tone($DD4F15, $ED6932);
  Rounded(C, W, H, 8, Fill, Fill);
  Offset := 0;
  if C4Page = wpSelectDir then Offset := -Px(15);
  Typeface(C.Font, 'Microsoft YaHei UI', 15, clWhite, True);
  Centered(C, W, H, Button.Caption, Offset);
  if Offset <> 0 then begin
    Typeface(C.Font, 'Segoe MDL2 Assets', 15, clWhite, False);
    Centered(C, W, H, #59178, Px(40));
  end;
end;

procedure PaintButton(Button: TBitmapButton);
var
  C: TCanvas;
  W, H: Integer;
  Color: TColor;
begin
  if not Button.Visible then Exit;
  W := Button.Bitmap.Width;
  H := Button.Bitmap.Height;
  if Button = Browse then
    CopyArt(Button.Bitmap.Canvas.Handle, 0, 0, W, H, Field.Bitmap.Canvas.Handle,
      Button.Left+2-Field.Left, Button.Top+2-Field.Top, W, H, $CC0020)
  else Underlay(Button.Bitmap, Button.Left+2, Button.Top+2);
  C := Button.Bitmap.Canvas;
  C.Brush.Style := bsClear;
  Color := Muted;
  if Button = Hot then Color := Accent;
  if Button = Primary then PaintPrimary(Button, C, W, H)
  else if Button = Browse then begin
    Color := InputColor;
    if Button = Hot then Color := Tone($FFF4EB, $593B22);
    Rounded(C, W, H, 4, Color, Color);
    C.Pen.Width := Px(1);
    C.Pen.Color := Accent;
    C.MoveTo(Px(9), Px(19));
    C.LineTo(Px(9), Px(9));
    C.LineTo(Px(14), Px(9));
    C.LineTo(Px(16), Px(11));
    C.LineTo(Px(22), Px(11));
    C.LineTo(Px(22), Px(19));
    C.LineTo(Px(9), Px(19));
    C.MoveTo(Px(9), Px(13));
    C.LineTo(Px(22), Px(13));
    Typeface(C.Font, 'Microsoft YaHei UI', 13, Accent, False);
    Centered(C, W, H, Button.Caption, Px(10));
  end
  else if Button = Minimize then Glyph(C, W, H, #59681, 11, Color)
  else if Button = Dismiss then begin
    if Button = Hot then begin
      Rounded(C, W, H, 4, $3123C4, $3123C4);
      Color := clWhite;
    end;
    Glyph(C, W, H, #59579, 11, Color);
  end
  else begin
    if UpdateActive then begin
      Rounded(C, W, H, 9, Tone($FBF8F5, $352516), Tone($F0DFD1, $65452C));
      if Button <> Hot then Color := Ink;
    end;
    Typeface(C.Font, 'Microsoft YaHei UI', 14, Color, False);
    Centered(C, W, H, Button.Caption, 0);
  end;
  Button.Invalidate;
end;

{ 渐变只生成一次，后续按进度拉伸中段，保留两端的圆角。 }
procedure PrepareGradient;
var
  I: Integer;
  C: TCanvas;
begin
  Gradient := NewArt(0, 0, 128, 1);
  Gradient.Visible := False;
  C := Gradient.Bitmap.Canvas;
  for I := 0 to Gradient.Width-1 do begin
    C.Pen.Color := (37-33*I div Gradient.Width) + ((98+82*I div Gradient.Width) shl 8) +
      ((255-96*I div Gradient.Width) shl 16);
    C.MoveTo(I, 0);
    C.LineTo(I, Gradient.Height);
  end;
end;

procedure PaintProgress;
var
  C: TCanvas;
  W, H: Integer;
begin
  ProgressText.Caption := IntToStr(Percent) + '%';
  C := Bar.Bitmap.Canvas;
  Underlay(Bar.Bitmap, Bar.Left, Bar.Top);
  H := Bar.Height;
  C.Brush.Color := Tone($F6EBE4, $513822);
  C.Pen.Color := C.Brush.Color;
  C.Brush.Style := bsSolid;
  C.RoundRect(0, 0, Bar.Width, H, H, H);
  W := (Percent * Bar.Width) div 100;
  if W > 0 then begin
    C.Pen.Color := $FF6225;
    C.Brush.Color := C.Pen.Color;
    if W <= H then C.Ellipse(0, 0, W, H)
    else begin
      C.Ellipse(0, 0, H, H);
      C.Pen.Color := $9FB404;
      C.Brush.Color := C.Pen.Color;
      C.Ellipse(W-H, 0, W, H);
      ScaleMode(C.Handle, 3);
      CopyArt(C.Handle, H div 2, 0, W-H+1, H, Gradient.Bitmap.Canvas.Handle,
        0, 0, Gradient.Width, Gradient.Height, $CC0020);
    end;
  end;
  Bar.Invalidate;
end;

procedure PaintKey(C: TCanvas; X, Width: Integer; Key: String);
var
  Y: Integer;
begin
  C.Brush.Style := bsSolid;
  C.Brush.Color := InputColor;
  C.Pen.Width := Px(1);
  C.Pen.Color := Tone($E5D7CC, $6C5343);
  C.RoundRect(Px(X), 0, Px(X+Width), Px(27), Px(7), Px(7));
  C.Brush.Style := bsClear;
  Typeface(C.Font, 'Segoe UI', 13, Ink, False);
  Y := (Px(27)-C.TextHeight(Key)) div 2;
  C.TextOut(Px(X)+(Px(Width)-C.TextWidth(Key)) div 2, Y, Key);
end;

procedure PaintFinish;
var
  C: TCanvas;
begin
  Underlay(SuccessMark.Bitmap, SuccessMark.Left, SuccessMark.Top);
  C := SuccessMark.Bitmap.Canvas;
  C.Brush.Color := Tone($839800, $B3DA36);
  C.Pen.Color := C.Brush.Color;
  C.Ellipse(0, 0, SuccessMark.Width, SuccessMark.Height);
  C.Brush.Style := bsClear;
  Glyph(C, SuccessMark.Width, SuccessMark.Height, #59198, 13, Tone(clWhite, $302615));
  SuccessMark.Invalidate;

  Underlay(Shortcut.Bitmap, Shortcut.Left, Shortcut.Top);
  C := Shortcut.Bitmap.Canvas;
  PaintKey(C, 0, 36, 'Ctrl');
  PaintKey(C, 58, 33, 'Alt');
  PaintKey(C, 113, 25, 'T');
  Typeface(C.Font, 'Microsoft YaHei UI', 14, Muted, False);
  C.TextOut(Px(41), Px(4), '+');
  C.TextOut(Px(96), Px(4), '+');
  C.TextOut(Px(146), Px(4), '翻译');
  Shortcut.Invalidate;
end;

procedure PaintCheck(Box: TNewCheckBox);
begin
  Box.Color := Tone(clWhite, $2E1B10);
  Box.Font.Color := Ink;
end;

procedure ApplyTheme;
begin
  Surface.Color := Tone(clWhite, $2E1B10);
  PaintScene;
  ProductName.Font.Color := Ink;
  VersionLine.Font.Color := Muted;
  SizeHint.Font.Color := Muted;
  InstallAt.Font.Color := Ink;
  WarningText.Font.Color := Tone($125A85, $8DD2FF);
  Detail.Font.Color := Muted;
  ProgressText.Font.Color := Accent;
  Headline.Font.Color := Ink;
  WizardForm.DirEdit.Color := InputColor;
  WizardForm.DirEdit.Font.Color := Ink;
  DesktopText.Font.Color := Ink;
  StartupText.Font.Color := Ink;
  StatisticsText.Font.Color := Ink;
  LaunchText.Font.Color := Ink;
  PaintCheck(DesktopChoice);
  PaintCheck(StartupChoice);
  PaintCheck(StatisticsChoice);
  PaintCheck(LaunchChoice);
  PaintField;
  PaintFinish;
  PaintProgress;
  PaintButton(Primary);
  PaintButton(Secondary);
  PaintButton(Browse);
  PaintButton(Minimize);
  PaintButton(Dismiss);
  Surface.Invalidate;
end;
