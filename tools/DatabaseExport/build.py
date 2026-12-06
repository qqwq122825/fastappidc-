from pathlib import Path
import hashlib,shutil,zipfile
import argparse,os
parser=argparse.ArgumentParser(description='生成中文数据库只读导出脚本包')
parser.add_argument('--output',type=Path,help='输出文件夹（默认在artifacts下）')
parser.add_argument('--sqlite-dll',type=Path,help='可显式指定Windows x64的e_sqlite3.dll')
args=parser.parse_args()
out=Path(__file__).resolve().parent;root=out.parents[1];folder=(args.output or root/'artifacts/tools/数据库导出').resolve();folder.mkdir(parents=True,exist_ok=True)
cache=Path(os.environ.get('NUGET_PACKAGES',str(Path.home()/'.nuget/packages')))
dll=args.sqlite_dll or cache/'sqlitepclraw.lib.e_sqlite3/2.1.13/runtimes/win-x64/native/e_sqlite3.dll'
if not dll.is_file():raise SystemExit('未找到SQLite原生组件，请先dotnet restore，或传入--sqlite-dll。')
cs=(out/'DirectDbExporter.cs').read_text(encoding='utf-8')
ps=r'''$ErrorActionPreference='Stop'
[Console]::OutputEncoding=New-Object System.Text.UTF8Encoding($false)
try {
 if (![Environment]::Is64BitProcess) { throw '请使用64位系统自带的终端运行脚本。' }
 $root=[IO.Path]::GetDirectoryName($env:NODE_DIRECT_RECOVERY_BAT)
 $dll=Join-Path $root 'e_sqlite3.dll'
 if (!(Test-Path -LiteralPath $dll -PathType Leaf)) { throw '请把压缩包里的数据库组件 e_sqlite3.dll 和本脚本放在一起。' }
 Add-Type -TypeDefinition 'using System; using System.Runtime.InteropServices; public static class RecoveryNative { [DllImport("kernel32",CharSet=CharSet.Unicode,SetLastError=true)] public static extern IntPtr LoadLibrary(string path); }'
 if ([RecoveryNative]::LoadLibrary($dll) -eq [IntPtr]::Zero) { throw '数据库组件加载失败，请确认使用的是64位版本。' }
 Add-Type -AssemblyName System.IO.Compression
 $source=@'
CS_SOURCE
'@
 Add-Type -TypeDefinition $source -ReferencedAssemblies @('System.dll','System.Core.dll','System.IO.Compression.dll')
 $tasksRoot=Join-Path $root 'tasks'
 if (!(Test-Path -LiteralPath $tasksRoot -PathType Container)) { throw '请把脚本和数据库组件放进原程序的数据文件夹，与任务目录 tasks 同级。' }
 $tasks=@(Get-ChildItem -LiteralPath $tasksRoot -Filter 'results.sqlite' -File -Recurse | Sort-Object FullName)
 if ($tasks.Count -eq 0) { throw '没有找到已经保存结果的任务数据库。' }
 Write-Host '========== 数据库只读导出 =========='
 Write-Host '不需要关闭软件。请勿在导出期间清理或删除对应任务。'
 for ($i=0;$i -lt $tasks.Count;$i++) { Write-Host ('[{0}] {1}' -f ($i+1),$tasks[$i].DirectoryName) }
 $n=0
 if (![int]::TryParse((Read-Host '请输入任务编号（输入0退出）'),[ref]$n)) { throw '任务编号必须是数字。' }
 if ($n -eq 0) { exit 0 }
 if ($n -lt 1 -or $n -gt $tasks.Count) { throw '任务编号超出列表范围。' }
 Write-Host '开始读取已提交的数据。分类、文件名和账号密码规则与软件一致。'
 $result=[DirectDbExporter]::Export($tasks[$n-1].FullName,(Join-Path $root '数据库导出'))
 Write-Host ('输出文件：'+$result.ZipPath)
 Write-Host ('业务分类总行数：'+$result.Rows+'；有效账号密码：'+$result.Credentials+'；异常行：'+$result.Incomplete)
 if ($result.Excluded -gt 0) { Write-Host ('按软件规则未参与业务分类导出的记录：'+$result.Excluded+' 行（已跳过、仅解析、空行等）。') }
 Write-Host '导出成功。请妥善保管含账号密码的文件。'
 Start-Process explorer.exe -ArgumentList ('"'+[IO.Path]::GetDirectoryName($result.ZipPath)+'"')
 exit 0
} catch { Write-Host ('导出失败：'+$_.Exception.Message); exit 5 }
'''.replace('CS_SOURCE',cs.rstrip())
header='''@echo off
chcp 65001 >nul
setlocal DisableDelayedExpansion
set "NODE_DIRECT_RECOVERY_BAT=%~f0"
powershell.exe -NoLogo -NoProfile -ExecutionPolicy Bypass -Command "$s=[IO.File]::ReadAllText($env:NODE_DIRECT_RECOVERY_BAT,[Text.Encoding]::UTF8);$m='# POWERSHELL_PAYLOAD';$i=$s.LastIndexOf($m);& ([scriptblock]::Create($s.Substring($i+$m.Length)))"
set "RC=%ERRORLEVEL%"
pause
exit /b %RC%
# POWERSHELL_PAYLOAD
'''
bat=(header+ps).replace('\n','\r\n').encode('utf-8');name='数据库导出-中文同软件规则.bat';(folder/name).write_bytes(bat)
prior=out/'third_party'
for old,new in [('e_sqlite3.dll','e_sqlite3.dll'),('LICENSE-Apache-2.0.txt','第三方许可证.txt'),('NOTICE.txt','第三方声明.txt'),('SQLite-dependency-provenance.xml','数据库组件来源.xml')]:shutil.copy2(dll if old=='e_sqlite3.dll' else prior/old,folder/new)
(folder/'使用说明.txt').write_text('''数据库导出脚本（中文同软件规则版）

把“数据库导出-中文同软件规则.bat”和“e_sqlite3.dll”放进原程序的data文件夹，与tasks同级。双击脚本，输入任务编号。
脚本只读已提交的SQLite快照，不启动主程序，不需要关闭窗口，不依赖原始账号TXT。导出期间不要删除任务或清理数据。长快照可能延迟WAL回收，大任务建议先停止对应任务。
结果位于data\\数据库导出。多分类：日期时间_全部结果(业务总条数)_账号密码.zip；包内直接放“日期时间_密码正确(有效条数)_账号密码.txt”等文件，没有英文目录或编号前缀。
按软件顺序导出八个业务分类：密码正确、密码错误、未激活、锁定、双重验证、不存在、超时、其他。已跳过、仅解析和空行等不计入业务分类总数；终端单独显示未参与的数量。
正常单分类直接TXT；含异常行即使只有一个分类也生成ZIP。异常行清单.txt保留已保存字段，缺失字段不伪造，控制字符转义；不生成导出说明.txt，异常行清单保留；终端显示对账。空业务分类生成全部结果(0)的空TXT。正常数据为无BOM UTF-8、CRLF、每行账号----密码，密码不修剪。
进度：统计阶段显示动态扫描状态，随后显示实际百分比及已处理/总行数，落盘后才显示100%。同名结果不覆盖；请稍后重试。
本包不改EXE或数据库。若已放过数据库组件，只替换BAT即可。ZIP和TXT含明文账号密码，请保密。
已运行本机原生SQLite与最新版EXE导出引擎的对照检查。Windows终端/系统脚本宿主尚未在本机实测。
''',encoding='utf-8')
(folder/'文件校验值.txt').write_text(''.join(hashlib.sha256(p.read_bytes()).hexdigest()+'  '+p.name+'\n' for p in sorted(folder.iterdir()) if p.name!='文件校验值.txt'),encoding='utf-8')
archive=folder.parent/(folder.name+'.zip')
with zipfile.ZipFile(archive,'w',zipfile.ZIP_DEFLATED) as z:
 for p in sorted(folder.iterdir()):z.write(p,arcname=p.name)
with zipfile.ZipFile(archive) as z:assert z.testzip() is None;assert z.read(name)==bat
assert bat.startswith(b'@echo off\r\n') and not bat.startswith(b'\xef\xbb\xbf') and bat.count(b'\n')==bat.count(b'\r\n')
assert all(x<128 for x in bat.split(b'# POWERSHELL_PAYLOAD\r\n')[0]);print('已创建',archive,'字节',archive.stat().st_size,'SHA256',hashlib.sha256(archive.read_bytes()).hexdigest())
