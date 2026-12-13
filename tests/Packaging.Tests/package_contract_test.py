"""Static packaging contract. Does not execute Windows PowerShell or the EXE."""
from pathlib import Path
import unittest
ROOT = Path(__file__).resolve().parents[2]
class PackagingContract(unittest.TestCase):
    @classmethod
    def setUpClass(cls):
        cls.cmd=(ROOT/'一键打包.cmd').read_text()
        cls.ps=(ROOT/'scripts/Package-SingleProcess.ps1').read_text()
    def test_entry(self):
        self.assertIn('scripts\\Package-SingleProcess.ps1',self.cmd)
        self.assertNotIn('Package-Server.ps1',self.cmd)
    def test_failure_code(self):
        self.assertIn('set "result=%errorlevel%"',self.cmd)
        self.assertIn('exit /b %result%',self.cmd)
    def test_only_active_project(self):
        self.assertIn("samples\\OfflineTaskUiHost\\OfflineTaskUiHost.csproj",self.ps)
        self.assertIn('& $sdk publish $project',self.ps)
        self.assertNotIn('NodeController.slnx',self.ps)
        self.assertNotIn('src\\Node.Host',self.ps)
    def test_self_contained_single_file(self):
        for flag in ['--self-contained true','-r win-x64','-p:PublishSingleFile=true','-p:IncludeNativeLibrariesForSelfExtract=true']:
            self.assertIn(flag,self.ps)
    def test_expected_name(self):
        self.assertIn("'DataVerifier.exe'",self.ps)
        self.assertNotIn('NodeController.exe',self.ps)
    def test_versioned_deliverable(self):
        self.assertIn("Content -LiteralPath $project",self.ps)
        self.assertNotIn("Directory.Build.props",self.ps)
        self.assertIn("$deliverable = 'DataVerifier-' + $version + '-win-x64.exe'",self.ps)
        self.assertIn("$destination = Join-Path $OutputDirectory $deliverable",self.ps)
        sums=self.ps[self.ps.index('SHA256SUMS.txt'):]
        self.assertIn('$deliverable',sums)
        self.assertNotIn("-Destination (Join-Path $OutputDirectory 'DataVerifier.exe')",self.ps)
        self.assertIn('DataVerifier-',self.cmd)
    def test_single_process_version_line(self):
        csproj=(ROOT/'samples/OfflineTaskUiHost/OfflineTaskUiHost.csproj').read_text()
        self.assertIn('<Version>1.0.0</Version>',csproj)
        self.assertIn('<AssemblyVersion>1.0.0.0</AssemblyVersion>',csproj)
        self.assertIn('<FileVersion>1.0.0.0</FileVersion>',csproj)
        self.assertIn('BuildDateUtc8',(ROOT/'Directory.Build.props').read_text())
    def test_local_fixture(self):
        self.assertIn("'--local-ui-check'",self.ps)
        for name in ['firstRows','queryRows','resetRows','noPager','displayPollMs','terminalCategoryCacheRetained']:
            self.assertIn('$report.'+name,self.ps)
    def test_checks_before_replacement(self):
        self.assertLess(self.ps.index('$report.firstRows'),self.ps.index('Copy-Item -LiteralPath $exe -Destination $destination'))
        self.assertIn('if ($LASTEXITCODE -ne 0)',self.ps)
        self.assertIn('if ($process.ExitCode -ne 0)',self.ps)
    def test_cleanup(self):
        self.assertIn('} finally {',self.ps)
        self.assertIn('Remove-Item -LiteralPath $stage -Recurse -Force',self.ps)
    def test_checksum(self):
        self.assertIn('Get-FileHash -LiteralPath $destination -Algorithm SHA256',self.ps)
        self.assertIn('SHA256SUMS.txt',self.ps)
    def test_no_legacy_smoke(self):
        self.assertNotIn('--serve',self.ps)
        self.assertNotIn('history.sqlite',self.ps)
if __name__=='__main__':unittest.main(verbosity=2)
