{ 只检查本次安装目录。旧版在托盘中仍占用程序文件，用户必须先从托盘正常退出。
  单独下载的安装器无权替用户结束任务，更不能按进程名关闭其他副本。 }
var
  LegacyMsiVersion: String;

function CanReplace(FileName: String): Boolean;
var
  Probe: TFileStream;
begin
  Result := True;
  if not FileExists(FileName) then Exit;
  try
    Probe := TFileStream.Create(FileName, fmOpenReadWrite or fmShareExclusive);
    Probe.Free;
  except
    Log('cannot open application file exclusively: ' + FileName);
    Result := False;
  end;
end;

function IsProductCode(Code: String): Boolean;
var
  I: Integer;
begin
  Result := False;
  if Length(Code) <> 38 then Exit;
  if (Code[1] <> '{') or (Code[38] <> '}') then Exit;
  for I := 2 to 37 do begin
    case I of
      10, 15, 20, 25: if Code[I] <> '-' then Exit;
    else
      if Pos(Code[I], '0123456789ABCDEFabcdef') = 0 then Exit;
    end;
  end;
  Result := True;
end;

{ 旧 WiX 登记可能使用 /I 或 /X。只认可单个匹配的产品编号，不执行登记中的命令。 }
function MatchesMsiCommand(Command, Code: String): Boolean;
var
  Exe, Args, SystemMsi: String;
  I: Integer;
begin
  Result := False;
  Command := Trim(Command);
  I := Pos(' ', Command);
  if I = 0 then Exit;
  Exe := RemoveQuotes(Copy(Command, 1, I-1));
  SystemMsi := ExpandConstant('{sys}\msiexec.exe');
  if (CompareText(Exe, 'msiexec') <> 0) and (CompareText(Exe, 'msiexec.exe') <> 0) and
    (CompareText(Exe, SystemMsi) <> 0) then Exit;
  Args := Trim(Copy(Command, I+1, Length(Command)));
  if (CompareText(Copy(Args, 1, 2), '/i') <> 0) and (CompareText(Copy(Args, 1, 2), '/x') <> 0) then Exit;
  Result := CompareText(Trim(Copy(Args, 3, Length(Args))), Code) = 0;
end;

function IsLegacyMsi(Root: Integer; Code: String; var Previous: String): Boolean;
var
  Key, Value: String;
  IsMsi: Cardinal;
  Version: Int64;
begin
  Result := False;
  if not IsProductCode(Code) then Exit;
  Key := UninstallKey + '\' + Code;
  if not RegQueryStringValue(Root, Key, 'DisplayName', Value) or
    (CompareText(Value, '{#AppName}') <> 0) then Exit;
  if not RegQueryStringValue(Root, Key, 'Publisher', Value) or
    (CompareText(Value, '{#AppPublisher}') <> 0) then Exit;
  if not RegQueryDWordValue(Root, Key, 'WindowsInstaller', IsMsi) or (IsMsi <> 1) then Exit;
  if not RegQueryStringValue(Root, Key, 'DisplayVersion', Previous) or
    (Copy(Previous, 1, 4) <> '1.0.') or not StrToVersion(Previous, Version) then Exit;
  Result := RegQueryStringValue(Root, Key, 'UninstallString', Value) and MatchesMsiCommand(Value, Code);
end;

function FindLegacyMsi(var Root: Integer; var Code, Previous: String): Boolean;
var
  I, J: Integer;
  Roots: array[0..2] of Integer;
  Names: TArrayOfString;
begin
  Result := True;
  Roots[0] := HKCU64;
  Roots[1] := HKLM64;
  Roots[2] := HKLM32;
  for I := 0 to 2 do begin
    Root := Roots[I];
    if not RegGetSubkeyNames(Root, UninstallKey, Names) then Continue;
    for J := 0 to GetArrayLength(Names)-1 do begin
      Code := Names[J];
      if IsLegacyMsi(Root, Code, Previous) then Exit;
    end;
  end;
  Result := False;
end;

function ExistingMsi: Boolean;
var
  Root: Integer;
  Code, Previous: String;
begin
  Result := FindLegacyMsi(Root, Code, Previous);
end;

{ MSI 与 Inno 重叠管理同一批文件会导致后续修复误删。必须确认旧包已移除，
  才允许复制文件，并且只用确实迁移完成的版本生成升级公告。 }
function UninstallLegacyMsi: Boolean;
var
  Root, Rc: Integer;
  Code, Previous: String;
  Candidate, Known: Int64;
begin
  Result := False;
  while FindLegacyMsi(Root, Code, Previous) do begin
    Log('uninstalling legacy MSI ' + Code);
    if not Exec(ExpandConstant('{sys}\msiexec.exe'), '/x ' + Code + ' /qn /norestart', '',
      SW_HIDE, ewWaitUntilTerminated, Rc) then begin
      Log(Format('could not run Windows Installer, error %d', [Rc]));
      Exit;
    end;
    if (Rc <> 0) or RegKeyExists(Root, UninstallKey + '\' + Code) then begin
      Log(Format('legacy MSI removal not confirmed, exit code %d', [Rc]));
      Exit;
    end;
    if StrToVersion(Previous, Candidate) and
      (not StrToVersion(LegacyMsiVersion, Known) or (ComparePackedVersion(Candidate, Known) > 0)) then
      LegacyMsiVersion := Previous;
  end;
  Result := True;
end;

function PrepareExistingInstallation: String;
begin
  Result := '';
  if not CanReplace(ExpandConstant('{app}\{#AppExeName}')) or
    not CanReplace(ExpandConstant('{app}\FastTranslation.dll')) then
    Result := '安装目录中的程序文件正被占用或无法写入。请先保存工作，在系统托盘退出 Fast Translation，确认目录可写后重试。'
  else if not UninstallLegacyMsi then
    Result := '旧版 Fast Translation 未完成卸载，已停止安装。请在系统设置中检查旧版卸载状态，必要时重启电脑后重试。';
end;
