{ 成功覆盖安装后才把版本对交给主窗口。与安装来源、统计授权和账号无关。
  ssInstall 时仍能读旧版的卸载登记，ssPostInstall 在文件落地后、[Run] 之前。 }
const
  ReleaseNotesKey = 'Software\FastTranslation\ReleaseNotes';

var
  ReleaseNotesUpgrade: String;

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
