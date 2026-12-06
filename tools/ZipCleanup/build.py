from pathlib import Path
import zipfile,hashlib
import argparse
parser=argparse.ArgumentParser(description='生成ZIP附加文件清理BAT')
parser.add_argument('--output',type=Path,help='输出文件夹（默认在artifacts下）')
args=parser.parse_args();source=Path(__file__).resolve().parent
out=(args.output or source.parents[1]/'artifacts/tools/ZIP清理').resolve();out.mkdir(parents=True,exist_ok=True)
cs=(source/'ZipExtrasCleaner.cs').read_text(encoding='utf-8')
ps=r'''$ErrorActionPreference='Stop'
[Console]::OutputEncoding=New-Object System.Text.UTF8Encoding($false)
try {
 $source=@'
CS_SOURCE
'@
 Add-Type -TypeDefinition $source -ReferencedAssemblies @('System.dll','System.Core.dll')
 $path=$env:NODE_ZIP_INPUT
 if ([string]::IsNullOrWhiteSpace($path)) { $path=Read-Host '请粘贴ZIP文件路径或ZIP所在目录，然后按回车' }
 $path=$path.Trim().Trim([char]34)
 if ([string]::IsNullOrWhiteSpace($path)) { throw '未输入路径。' }
 if (Test-Path -LiteralPath $path -PathType Container) {
  $files=@(Get-ChildItem -LiteralPath $path -Filter '*.zip' -File | Sort-Object FullName)
  if ($files.Count -eq 0) { throw '该目录没有ZIP文件。' }
 } elseif (Test-Path -LiteralPath $path -PathType Leaf) { $files=@(Get-Item -LiteralPath $path) }
 else { throw '找不到输入的ZIP文件或目录。' }
 Write-Host '只清理根目录的“导出说明.txt”和“异常行清单.txt”。其他条目不解压、不重新压缩。'
 Write-Host '原ZIP保留；新副本位于原文件旁的“已清理”文件夹，文件名不变。'
 foreach ($file in $files) {
  Write-Host ('正在处理：'+$file.FullName)
  $result=[ZipExtrasCleaner]::Clean($file.FullName)
  Write-Host ('结果文件：'+$result.OutputPath)
 }
 Write-Host '全部处理结束。原包均保留，副本在对应目录的“已清理”文件夹。'

 exit 0
} catch { Write-Host ('处理失败：'+$_.Exception.Message); exit 5 }
'''.replace('CS_SOURCE',cs.rstrip())
header='''@echo off
chcp 65001 >nul
setlocal DisableDelayedExpansion
set "NODE_ZIP_CLEAN_BAT=%~f0"
set "NODE_ZIP_INPUT=%~1"
powershell.exe -STA -NoLogo -NoProfile -ExecutionPolicy Bypass -Command "$s=[IO.File]::ReadAllText($env:NODE_ZIP_CLEAN_BAT,[Text.Encoding]::UTF8);$m='# POWERSHELL_PAYLOAD';$i=$s.LastIndexOf($m);& ([scriptblock]::Create($s.Substring($i+$m.Length)))"
set "RC=%ERRORLEVEL%"
pause
exit /b %RC%
# POWERSHELL_PAYLOAD
'''
bat=(header+ps).replace('\n','\r\n').encode('utf-8');p=out/'清理ZIP-移除说明和异常清单.bat';p.write_bytes(bat)
(out/'使用说明.txt').write_text('''将ZIP或其目录拖到“清理ZIP-移除说明和异常清单.bat”上；也可双击后粘贴ZIP文件路径或ZIP所在目录。目录模式只处理该层ZIP，不递归子文件夹。
只移除ZIP根目录的“导出说明.txt”“异常行清单.txt”（或对应无扩展名条目）。子文件夹中的同名文件不动；其他文件原样保留。
原ZIP不改；新副本放在旁边“已清理”文件夹，保持原ZIP名称。同名副本已存在时停止，不覆盖。没有这两个条目时不创建多余副本。
逐块复制压缩数据并改写ZIP目录，不解压、无需重压、不需要SQLite组件或EXE。需有足够磁盘容纳一份副本。保留文件的名称、内容、压缩数据、条目时间与目录字段不变。支持普通ZIP/ZIP64和常见UTF8/GBK中文目录，不处理分卷、损坏目录或目录数字签名。
这是移除可见ZIP条目的工具，不是隐私安全擦除工具；未引用的原局部记录可能仍留在副本底层。原包也会完整保留。
中文菜单、实际复制进度，验证后才显示100%；失败不发布未完成文件。Windows终端未在本机实测；同一C#处理器已用合成ZIP进行结构、内容和原包不变验证。
''',encoding='utf-8')
archive=out/'ZIP清理脚本.zip'
with zipfile.ZipFile(archive,'w',zipfile.ZIP_DEFLATED) as z:
 for n in [p.name,'使用说明.txt']:z.write(out/n,arcname=n)
with zipfile.ZipFile(archive) as z:assert z.testzip() is None and z.read(p.name)==bat
print('已生成',p,'字节',len(bat),'SHA256',hashlib.sha256(bat).hexdigest())
