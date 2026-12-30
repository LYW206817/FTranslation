{ 匿名统计默认开启，沿用用户保存的选择。只使用本次安装的随机编号，不读取账号、机器名或官网标识。
  失败时保留与客户端共用的待发送队列，绝不能中断安装或改变原有启动选择。 }
const
  StatsRoot = 'Software\FastTranslation\Statistics';
  StatsQueue = 'Software\FastTranslation\Statistics\Pending';

type
  TAttempt = record
    A, B, C, D: Cardinal;
  end;

var
  StatsStarted, StatsInstalling, StatsSucceeded, StatsCancelled, PreparationFailed: Boolean;
  StatsDecided, StatsExpectedEnabled: Boolean;
  StatsChannel, StatsId: String;
  StatsAt: Int64;
  StatsRequests: array[0..3] of Variant;
  StatsNames: array[0..3] of String;
  StatsCount: Integer;

function MakeGuid(var Data: TAttempt): Integer;
  external 'CoCreateGuid@ole32.dll stdcall';
procedure FileClock(var Data: Int64);
  external 'GetSystemTimeAsFileTime@kernel32.dll stdcall';

function SecondsUtc: Int64;
var
  T: Int64;
begin
  FileClock(T);
  Result := T div 10000000 - 11644473600;
end;

function AttemptId: String;
var
  G: TAttempt;
  Hex: String;
begin
  Result := '';
  if MakeGuid(G) <> 0 then Exit;
  Hex := Format('%.8x%.8x%.8x%.8x', [G.A, G.B, G.C, G.D]);
  if Length(Hex) <> 32 then Exit;
  Result := Lowercase(Copy(Hex, 1, 8) + '-' + Copy(Hex, 9, 4) + '-' + Copy(Hex, 13, 4) +
    '-' + Copy(Hex, 17, 4) + '-' + Copy(Hex, 21, 12));
end;

function StatisticsEnabled: Boolean;
var
  Choice: Cardinal;
begin
  if RegQueryDWordValue(HKCU64, StatsRoot, 'Enabled', Choice) then
    Result := Choice = 1
  else
    Result := not RegValueExists(HKCU64, StatsRoot, 'Enabled');
end;

procedure CaptureStatisticsPreference;
begin
#ifndef FastTranslationLocalDiagnostic
  StatsExpectedEnabled := StatisticsEnabled;
#endif
end;

function InstallChannel: String;
var
  Previous: String;
  Before, After: Int64;
begin
  Result := 'upgrade';
  if UpdatePid <> 0 then Exit;
  if RegQueryStringValue(HKCU64, UninstallKey + '\{8B1F2C34-7A6D-4E58-9C21-5F3D8E7A1B60}_is1',
                         'DisplayVersion', Previous) then begin
    Result := 'unknown';
    if StrToVersion(Previous, Before) and StrToVersion('{#AppVersion}', After) then begin
      if ComparePackedVersion(Before, After) = 0 then Result := 'repair'
      else if ComparePackedVersion(Before, After) < 0 then Result := 'upgrade';
    end;
    Exit;
  end;
  if ExistingMsi then Exit;
  Result := 'reinstall';
  if RegValueExists(HKCU64, StatsRoot, 'PreviouslyInstalled') then Exit;
  if FileExists(ExpandConstant('{localappdata}\FastTranslation\settings.json')) then Exit;
  Result := 'unknown';
  if (WizardForm.PrevAppDir <> '') or FileExists(ExpandConstant('{app}\{#AppExeName}')) then Exit;
  Result := 'new';
end;

function LaunchSource(Param: String): String;
begin
  if UpdatePid <> 0 then Result := '--after-update' else Result := '--after-setup';
end;

procedure QueueStatistic(Kind: String; Stamp: Int64);
var
  Body, Name: String;
  I: Integer;
begin
  if not StatsStarted or (StatsCount >= 4) then Exit;
  Name := StatsId + '.' + Kind;
  Body := '{"attempt":"' + StatsId + '","version":"{#AppVersion}","channel":"' + StatsChannel +
          '","kind":"' + Kind + '","at":' + IntToStr(Stamp) + '}';
  try
    RegWriteStringValue(HKCU64, StatsQueue, Name, Body);
    I := StatsCount;
    StatsNames[I] := Name;
    StatsRequests[I] := CreateOleObject('WinHttp.WinHttpRequest.5.1');
    StatsRequests[I].Open('POST', 'https://ftranslation.cn/api/v1/distribution/events', True);
    StatsRequests[I].Option[6] := False;
    StatsRequests[I].SetAutoLogonPolicy(2);
    StatsRequests[I].SetTimeouts(1500, 1500, 1500, 1500);
    StatsRequests[I].SetRequestHeader('Content-Type', 'application/json');
    StatsRequests[I].Send(Body);
    StatsCount := I+1;
  except
    { 没有可用网络时交给客户端重试。 }
  end;
end;

{ Enabled=0 在队列清理失败时仍要保留。LastSample 仅含版本和日期，不能因切换开关重复计数。 }
function ClearStatisticsQueue: Boolean;
begin
  Result := False;
  if RegKeyExists(HKCU64, StatsQueue) and not RegDeleteKeyIncludingSubkeys(HKCU64, StatsQueue) then Exit;
  if RegValueExists(HKCU64, StatsRoot, 'FirstOpen') and
     not RegDeleteValue(HKCU64, StatsRoot, 'FirstOpen') then Exit;
  if RegValueExists(HKCU64, StatsRoot, 'UpgradeOffer') and
     not RegDeleteValue(HKCU64, StatsRoot, 'UpgradeOffer') then Exit;
  Result := True;
end;

procedure StopStatistics;
var
  I: Integer;
begin
  StatsStarted := False;
  for I := 0 to StatsCount-1 do begin
    try
      StatsRequests[I].Abort();
    except
      Log('statistics request already completed');
    end;
  end;
  StatsCount := 0;
  if not ClearStatisticsQueue then Log('statistics cleanup incomplete');
end;

{ 等待托盘退出期间，用户可能刚在客户端关闭了统计。旧勾选不能覆盖较新的关闭决定。
  原来就已关闭的用户仍可在向导中明确勾选开启。 }
function StatisticsRevoked: Boolean;
begin
  Result := StatsExpectedEnabled and not StatisticsEnabled;
  if Result then StopStatistics;
end;

procedure BeginStatistics(Choice: Boolean);
begin
#ifdef FastTranslationLocalDiagnostic
  { 诊断包不访问线上，不碰正式客户端的统计首选项。 }
  Exit;
#endif
  try
    PreparationFailed := False;
    StatsCancelled := False;
    StatsDecided := True;
    if StatisticsRevoked then Exit;
    if not Choice then begin
      if not RegWriteDWordValue(HKCU64, StatsRoot, 'Enabled', 0) then
        Log('could not persist statistics opt-out')
      else
        StatsExpectedEnabled := False;
      StopStatistics;
      Exit;
    end;
    if not StatisticsEnabled and not ClearStatisticsQueue then begin
      StatsStarted := False;
      Log('statistics disabled because cleanup failed');
      Exit;
    end;
    if StatsStarted then Exit;
    StatsId := AttemptId;
    if StatsId = '' then Exit;
    StatsChannel := InstallChannel;
    StatsStarted := True;
    QueueStatistic('setup', SecondsUtc);
  except
    StatsStarted := False;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if not StatsDecided then Exit;
  try
    if StatsStarted then StatisticsRevoked;
    if CurStep = ssInstall then begin
      StatsInstalling := True;
      StatsCancelled := False;
      QueueStatistic('start', SecondsUtc);
    end;
    if CurStep = ssPostInstall then begin
      { 此时文件已装好，[Run] 还没执行。先交接一次性首次显示凭证，成功结束后再发安装回执。 }
      StatsAt := SecondsUtc;
      RegWriteDWordValue(HKCU64, StatsRoot, 'PreviouslyInstalled', 1);
      { 清理旧版可能留下的升级询问标记，不再创建。 }
      RegDeleteValue(HKCU64, StatsRoot, 'UpgradeOffer');
      if StatsStarted then begin
        if not RegWriteDWordValue(HKCU64, StatsRoot, 'Enabled', 1) then begin
          StatsStarted := False;
          Log('could not persist statistics opt-in');
          Exit;
        end;
        { 从关闭改成开启后，新客户端仍可在完成页关闭统计。ssDone 必须再次核对。 }
        StatsExpectedEnabled := True;
        RegWriteStringValue(HKCU64, StatsRoot, 'FirstOpen',
          '{#AppVersion}|' + StatsChannel + '|' + StatsId);
      end;
    end;
    if CurStep = ssDone then begin
      StatsSucceeded := True;
      if StatsAt > 0 then QueueStatistic('installed', StatsAt);
    end;
  except
    { 统计不得使安装失败。 }
  end;
end;

procedure CancelButtonClick(CurPageID: Integer; var Cancel, Confirm: Boolean);
begin
  if Cancel then StatsCancelled := True;
end;

procedure FinishStatistics;
var
  I, Status: Integer;
  Sent: Boolean;
begin
  if not StatsStarted then Exit;
  try
    if StatisticsRevoked then Exit;
    if not StatsSucceeded then begin
      if StatsCancelled or (not StatsInstalling and not PreparationFailed) then
        QueueStatistic('cancelled', SecondsUtc)
      else QueueStatistic('failed', SecondsUtc);
    end;
    { 只在安装程序退出时给最后一条回执最多 1 秒。即使用户取消勾选启动也能独立记录安装。 }
    for I := StatsCount-1 downto 0 do begin
      try
        if I = StatsCount-1 then Sent := StatsRequests[I].WaitForResponse(1)
        else Sent := StatsRequests[I].WaitForResponse(0);
        if Sent then begin
          Status := StatsRequests[I].Status;
          if Status = 204 then RegDeleteValue(HKCU64, StatsQueue, StatsNames[I]);
        end;
      except
      end;
    end;
  except
  end;
end;
