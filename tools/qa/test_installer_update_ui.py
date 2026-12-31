"""用 Inno 的真实静默翻页顺序检查更新首帧。空载荷，无应用目录、登记、网络或重启。"""
import os
import shutil
import subprocess
import tempfile
import unittest
from pathlib import Path


SOURCE = Path(__file__).resolve().parents[2] / 'installer'
SCRIPT = r'''
#define AppName "Fast Translation"
#define AppVersion "0.0.0"
[Setup]
AppId=FastTranslation.UpdateTransitionTest
AppName={#AppName}
AppVersion={#AppVersion}
SourceDir=__SOURCE__
OutputDir=__OUTPUT__
OutputBaseFilename=Transition
DefaultDirName=__OUTPUT__\unused
UsePreviousAppDir=no
CreateAppDir=no
Uninstallable=no
CreateUninstallRegKey=no
PrivilegesRequired=lowest
CloseApplications=no
RestartApplications=no
DisableWelcomePage=no
#include "__SOURCE__\WizardAppearance.iss"

[Code]
var
  UpdatePid: Cardinal;
  FirstWindow: HWND;

function InitializeSetup: Boolean;
begin
  UpdatePid := StrToIntDef(ExpandConstant('{param:UPDATEPID|0}'), 0);
  Result := WizardSilent;
end;

procedure CaptureStatisticsPreference; begin end;
procedure FinishStatistics;
begin
  if WizardForm.OuterNotebook.Visible and WizardForm.PreparingLabel.Visible then
    Log('prepare: native error');
end;
function StatisticsEnabled: Boolean; begin Result := False; end;
function AutoStartEnabled: Boolean; begin Result := False; end;

#include "__SOURCE__\WizardC4.iss"

procedure Observe(Stage: String);
begin
  if not WizardForm.Visible then Log(Stage + ': hidden')
  else if WizardForm.OuterNotebook.Visible then Log(Stage + ': native')
  else if (Surface <> nil) and Surface.Visible and Dial.Visible then begin
    Log(Stage + ': ring ' + Headline.Caption);
    if Secondary.Visible then Log(Stage + ': cancel');
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  FirstWindow := WizardForm.Handle;
  Observe('prepare');
  if CmdLineParamExists('/FAILPREP') then Result := 'fixture preparation failure'
  else Result := '';
end;

procedure CurStepChanged(Step: TSetupStep);
begin
  if Step <> ssInstall then Exit;
  Observe('install');
  if WizardForm.Handle = FirstWindow then Log('same window');
end;
'''


@unittest.skipUnless(os.name == 'nt', 'Windows only')
class UpdateTransitionTests(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        compiler = shutil.which('ISCC.exe') or Path(os.environ['LOCALAPPDATA']) / 'Programs/Inno Setup 6/ISCC.exe'
        if not Path(compiler).is_file():
            raise unittest.SkipTest('需要 Inno Setup 6')
        folder = tempfile.TemporaryDirectory(prefix='ft-update-ui-')
        cls.addClassCleanup(folder.cleanup)
        cls.root = Path(folder.name)
        script = SCRIPT.replace('__SOURCE__', str(SOURCE)).replace('__OUTPUT__', str(cls.root))
        (cls.root / 'Transition.iss').write_text(script, encoding='utf-8-sig')
        subprocess.run([compiler, '/Q', 'Transition.iss'], cwd=cls.root, check=True, timeout=45)

    def run_wizard(self, *args, expected_exit=0):
        log = self.root / 'transition.log'
        proc = subprocess.run([self.root / 'Transition.exe', '/SUPPRESSMSGBOXES', '/NORESTART',
                               '/SP-', f'/LOG={log}', *args], cwd=self.root, timeout=30)
        result = log.read_text(encoding='utf-8-sig')
        self.assertEqual(expected_exit, proc.returncode, result)
        return '\n'.join(line for line in result.splitlines()
                         if any(key in line for key in ('prepare:', 'install:', 'same window')))

    def test_renders_one_ring_from_preparation_to_installation(self):
        result = self.run_wizard('/SILENT', '/UPDATEPID=123')
        self.assertIn('prepare: ring 正在准备更新', result)
        self.assertNotIn('prepare: cancel', result)
        self.assertIn('install: ring 正在安装更新', result)
        self.assertIn('install: cancel', result)
        self.assertIn('same window', result)

    def test_preparation_error_stops_before_install_and_restores_message(self):
        result = self.run_wizard('/SILENT', '/UPDATEPID=123', '/FAILPREP', expected_exit=7)
        self.assertIn('prepare: native error', result)
        self.assertNotIn('install:', result)

    def test_preserves_native_and_hidden_modes(self):
        for args, expected in [(('/SILENT',), 'native'), (('/SILENT', '/UPDATEPID=123', '/TASKS='), 'native'),
                               (('/VERYSILENT', '/UPDATEPID=123'), 'hidden')]:
            with self.subTest(args=args):
                result = self.run_wizard(*args)
                for stage in ('prepare', 'install'):
                    self.assertIn(f'{stage}: {expected}', result)


if __name__ == '__main__':
    unittest.main()
