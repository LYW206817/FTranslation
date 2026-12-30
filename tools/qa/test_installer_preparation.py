"""Windows + Inno Setup 6。仅编译临时空载荷，绝不执行生产安装器或 Windows Installer。"""
import os
import shutil
import subprocess
import tempfile
import unittest
import uuid
from pathlib import Path


SOURCE = Path(__file__).resolve().parents[2] / 'installer'
SETUP = r'''
#define AppName "Fast Translation"
#define AppPublisher "FastTranslation Project"
#define AppExeName "FastTranslation.exe"
[Setup]
AppId=PreparationTest__ID__
AppName=Preparation test
AppVersion=0
DefaultDirName=__TARGET__
DisableDirPage=yes
UsePreviousAppDir=no
DirExistsWarning=no
PrivilegesRequired=lowest
Uninstallable=no
CreateUninstallRegKey=no
CloseApplications=no
RestartApplications=no
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputBaseFilename=Check
OutputDir=.
[Code]
const
  UninstallKey = 'Software\FTPreparationTest-__ID__';
  CodeUnderTest = '{__ID__}';
var
  Attempts, ExitCode: Integer;
  RemoveKey, CanLaunch: Boolean;

function SimulateRemoval(Name, Args, Folder: String; Show: Integer; Wait: TExecWait; var Rc: Integer): Boolean;
begin
  if (Name <> ExpandConstant('{sys}\msiexec.exe')) or
     (Args <> '/x ' + CodeUnderTest + ' /qn /norestart') or (Wait <> ewWaitUntilTerminated) then
    RaiseException('unexpected command');
  Attempts := Attempts + 1;
  Result := CanLaunch;
  Rc := ExitCode;
  if Result and RemoveKey then RegDeleteKeyIncludingSubkeys(HKCU64, UninstallKey);
end;
'''
CHECKS = r'''
procedure Verify(Scenario: String; Ready: Boolean; Expected: Integer);
var
  Msg: String;
begin
  Attempts := 0;
  Msg := PrepareExistingInstallation;
  if ((Msg = '') <> Ready) or (Attempts <> Expected) or
    ((LegacyMsiVersion <> '') and (not Ready or (Expected = 0))) then RaiseException(Scenario);
  Log('PASS ' + Scenario);
end;

procedure VerifyBusy(Name: String);
var
  Busy: TFileStream;
begin
  Busy := TFileStream.Create(ExpandConstant('{app}\') + Name, fmOpenRead or fmShareExclusive);
  try
    Verify(Name, False, 0);
  finally
    Busy.Free;
  end;
end;

procedure VerifyIdentity(Key: String);
begin
  RegWriteStringValue(HKCU64, Key, 'DisplayName', '{#AppName}');
  RegWriteStringValue(HKCU64, Key, 'Publisher', 'Other');
  RegWriteStringValue(HKCU64, Key, 'DisplayVersion', '1.0.12');
  RegWriteStringValue(HKCU64, Key, 'UninstallString', 'MsiExec.exe /I' + CodeUnderTest);
  RegWriteDWordValue(HKCU64, Key, 'WindowsInstaller', 1);
  Verify('publisher', True, 0);
  RegWriteStringValue(HKCU64, Key, 'Publisher', '{#AppPublisher}');
  RegWriteStringValue(HKCU64, Key, 'DisplayVersion', '1.1.12');
  Verify('version', True, 0);
  RegWriteStringValue(HKCU64, Key, 'DisplayVersion', '1.0.12');
  RegWriteStringValue(HKCU64, Key, 'UninstallString', 'msiexec /X{00000000-0000-0000-0000-000000000000}');
  Verify('wrong code', True, 0);
  RegWriteStringValue(HKCU64, Key, 'UninstallString', 'msiexec /X ' + CodeUnderTest + ' /extra');
  Verify('extra args', True, 0);
  RegWriteStringValue(HKCU64, Key, 'UninstallString', 'msiexec /X ' + CodeUnderTest);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if CompareText(ExpandConstant('{app}'), '__TARGET__') <> 0 then RaiseException('target');
  if RegKeyExists(HKCU64, UninstallKey) then RaiseException('duplicate test');
  try
    Verify('empty', True, 0);
    VerifyIdentity(UninstallKey + '\' + CodeUnderTest);
    if not ExistingMsi then RaiseException('missing MSI');
    VerifyBusy('FastTranslation.exe');
    VerifyBusy('FastTranslation.dll');
    Verify('launch failure', False, 1);
    CanLaunch := True;
    ExitCode := 1603;
    Verify('uninstall failure', False, 1);
    ExitCode := 3010;
    Verify('restart needed', False, 1);
    ExitCode := 0;
    Verify('still present', False, 1);
    RemoveKey := True;
    Verify('success', True, 1);
    if LegacyMsiVersion <> '1.0.12' then RaiseException('wrong announcement');
    Log('PASS all');
  finally
    RegDeleteKeyIncludingSubkeys(HKCU64, UninstallKey);
  end;
end;
'''


# 保留正式的开关、排队、撤回逻辑，替换渠道判断和网络发送。每次编译使用独立的测试登记。
STATISTICS_CHECKS = r'''
procedure DisableInClient;
begin
  if not RegWriteDWordValue(HKCU64, StatsRoot, 'Enabled', 0) or not ClearStatisticsQueue then
    RaiseException('client opt-out');
end;

procedure CheckChoice(Initial, Selected: Boolean; WithdrawAt, Sends: Integer);
var
  Expected: Boolean;
begin
  StatsStarted := False;
  StatsCount := 0;
  SentCount := 0;
  if not ClearStatisticsQueue then RaiseException('cleanup');
  if not RegWriteDWordValue(HKCU64, StatsRoot, 'Enabled', Ord(Initial)) then RaiseException('seed');
  CaptureStatisticsPreference;
  if WithdrawAt = 1 then DisableInClient;
  BeginStatistics(Selected);
  CheckStep(ssInstall);
  if WithdrawAt = 2 then DisableInClient;
  CheckStep(ssPostInstall);
  if WithdrawAt = 3 then begin
    if not StatisticsEnabled or (StatsCount <> 2) then RaiseException('opt-in failed');
    DisableInClient;
  end;
  CheckStep(ssDone);
  Expected := Selected and (WithdrawAt = 0);
  { 只检查队列会漏掉先发送又清空的错误。 }
  if SentCount <> Sends then RaiseException(Format('unexpected sends %d at %d', [SentCount, WithdrawAt]));
  if (StatisticsEnabled <> Expected) or (StatsCount <> 3 * Ord(Expected)) or
      (RegKeyExists(HKCU64, StatsQueue) <> Expected) or
      (RegValueExists(HKCU64, StatsRoot, 'FirstOpen') <> Expected) or
      not RegValueExists(HKCU64, StatsRoot, 'LastSample') then
    RaiseException(Format('statistics choice at %d', [WithdrawAt]));
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if RegKeyExists(HKCU64, StatsRoot) then RaiseException('duplicate test');
  try
    RegWriteStringValue(HKCU64, StatsRoot, 'LastSample', 'test');
    CheckChoice(True, False, 0, 0);
    CheckChoice(False, True, 0, 3);
    CheckChoice(True, True, 1, 0);
    CheckChoice(True, True, 2, 2);
    CheckChoice(False, True, 3, 2);
    Log('PASS all');
  finally
    RegDeleteKeyIncludingSubkeys(HKCU64, StatsRoot);
  end;
end;
'''


@unittest.skipUnless(os.name == 'nt', 'Windows only')
class InstallerPreparationTests(unittest.TestCase):
    def test_preparation(self):
        code = (SOURCE / 'Preparation.iss').read_text(encoding='utf-8-sig')
        self.assertEqual(1, code.count('Exec('))
        code = code.replace('Exec(', 'SimulateRemoval(')
        self.assertNotRegex(code, r'(?im)\b(?:Shell)?Exec\w*\s*\(|^#|^\[|taskkill|external\b')
        self.run_fixture(SETUP + code + CHECKS)

    def test_statistics_withdrawal(self):
        code = (SOURCE / 'Distribution.iss').read_text(encoding='utf-8-sig')
        code = code[:code.index('procedure CancelButtonClick')]
        code = code.replace(r'Software\FastTranslation\Statistics', r'Software\FTStatsTest-__ID__')
        self.assertEqual(2, code.count('FTStatsTest-__ID__'))
        channel = "function InstallChannel: String; begin Result := 'upgrade'; end;\n"
        code = code[:code.index('function InstallChannel')] + channel + code[code.index('procedure QueueStatistic'):]
        code = code.replace('StatsCount: Integer;', 'StatsCount, SentCount: Integer;')
        code = (code[:code.index('StatsRequests[I] := CreateOleObject')] + 'SentCount := SentCount + 1;\n    '
                + code[code.index('StatsCount := I+1;'):])
        code = code.replace('procedure CurStepChanged(', 'procedure CheckStep(')
        self.assertNotRegex(code, r'(?im)\b(?:Shell)?Exec\w*\s*\(|^\[|#include|HKLM|FastTranslation\\|'
                                  r'https?:|CreateOleObject|\.Send\(')
        header = SETUP.split('[Code]')[0] + '#define AppVersion "1.0.1"\n[Code]\n'
        self.run_fixture(header + code + STATISTICS_CHECKS)

    def run_fixture(self, template):
        compiler = shutil.which('ISCC.exe') or Path(os.environ['LOCALAPPDATA']) / 'Programs/Inno Setup 6/ISCC.exe'
        if not Path(compiler).is_file():
            self.skipTest('需要 Inno Setup 6')
        with tempfile.TemporaryDirectory(prefix='ft-prepare-') as folder:
            root = Path(folder)
            target = root / 'target'
            target.mkdir()
            for name in ['FastTranslation.exe', 'FastTranslation.dll']:
                (target / name).write_bytes(b'fixture')
            script = template.replace('__ID__', str(uuid.uuid4())).replace('__TARGET__', str(target))
            (root / 'Check.iss').write_text(script, encoding='utf-8-sig')
            subprocess.run([compiler, '/Q', 'Check.iss'], cwd=root, check=True, timeout=45)
            log = root / 'test.log'
            proc = subprocess.run([root / 'Check.exe', '/VERYSILENT', '/SUPPRESSMSGBOXES', '/SP-',
                                   '/NORESTART', f'/LOG={log}'], cwd=root, timeout=45)
            result = log.read_text(encoding='utf-8-sig')
            self.assertEqual(0, proc.returncode, result)
            self.assertIn('PASS all', result)


if __name__ == '__main__':
    unittest.main()
