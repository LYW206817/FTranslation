{ 成功覆盖安装后才把版本对交给主窗口。与安装来源、统计授权和账号无关。
  ssInstall 时仍能读旧版的卸载登记，ssPostInstall 在文件落地后、[Run] 之前。 }
const
  ReleaseNotesKey = 'Software\FastTranslation\ReleaseNotes';

var
  ReleaseNotesUpgrade, LegacyMsiVersion: String;

{ PrepareToInstall 先清理旧 WiX 包，ssInstall 时其卸载登记已不存在。
  调用方已核对名称和卸载程序，这里还要核对产品编号、发布者和历史版本范围。 }
procedure RememberLegacyMsi(Root: Integer; ProductCode, Command: String);
var
  Key, Publisher, Previous: String;
  IsMsi: Cardinal;
  Candidate, Known: Int64;
begin
  try
    Key := UninstallKey + '\' + ProductCode;
    if (Length(ProductCode) <> 38) or (Pos(Lowercase(ProductCode), Lowercase(Command)) = 0) then Exit;
    if not RegQueryDWordValue(Root, Key, 'WindowsInstaller', IsMsi) or (IsMsi <> 1) then Exit;
    if not RegQueryStringValue(Root, Key, 'Publisher', Publisher) or
       (CompareText(Publisher, '{#AppPublisher}') <> 0) then Exit;
    if not RegQueryStringValue(Root, Key, 'DisplayVersion', Previous) or
       (Copy(Previous, 1, 4) <> '1.0.') or not StrToVersion(Previous, Candidate) then Exit;
    if not StrToVersion(LegacyMsiVersion, Known) or (ComparePackedVersion(Candidate, Known) > 0) then
      LegacyMsiVersion := Previous;
  except
    { 旧版信息不完整时不推断升级，也不影响卸载。 }
  end;
end;

function ReadReleaseNotesUpgrade: String;
var
  Key, Previous: String;
  Before, After: Int64;
begin
  Result := '';
  Key := UninstallKey + '\{8B1F2C34-7A6D-4E58-9C21-5F3D8E7A1B60}_is1';
  { 两种登记并存时始终以 Inno 为准，残留的 MSI 不能令同版重装误弹。 }
  if RegKeyExists(HKCU64, Key) then begin
    if not RegQueryStringValue(HKCU64, Key, 'DisplayVersion', Previous) then Exit;
  end else
    Previous := LegacyMsiVersion;
  if not StrToVersion(Previous, Before) or not StrToVersion('{#AppVersion}', After) then Exit;
  if (Before > 0) and (ComparePackedVersion(Before, After) < 0) then
    Result := Previous + '|{#AppVersion}';
end;

<event('CurStepChanged')>
procedure PrepareReleaseNotes(CurStep: TSetupStep);
begin
#ifdef FastTranslationLocalDiagnostic
  Exit;
#endif
  try
    if CurStep = ssInstall then ReleaseNotesUpgrade := ReadReleaseNotesUpgrade;
    if CurStep = ssPostInstall then begin
      if ReleaseNotesUpgrade = '' then
        RegDeleteValue(HKCU64, ReleaseNotesKey, 'Pending')
      else
        RegWriteStringValue(HKCU64, ReleaseNotesKey, 'Pending', ReleaseNotesUpgrade);
    end;
  except
    { 公告丢失不能影响安装和重启。 }
  end;
end;
