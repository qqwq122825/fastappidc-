"""Active single-process LOCAL gate. Never starts authentication, proxy APIs or real accounts."""
from pathlib import Path
import os, shutil, subprocess, sys
root=Path(__file__).resolve().parent.parent
dotnet=shutil.which('dotnet') or str(Path.home()/'.dotnet/dotnet')
commands=[
 [dotnet,'build','NodeController.slnx','-c','Release','-p:EnableWindowsTargeting=true','--nologo'],
 *[[dotnet,'run','--project','tests/'+name,'-c','Release'] for name in
   ['Node.Tests','RuntimeStorage.Tests','RecoveryPolicy.Tests','LocalApp.Tests','LocalReadCache.Tests','PerfPort.Tests']],
 ['node','tests/RefreshPolicy.Tests/polling.test.cjs'],
 ['node','tests/RefreshPolicy.Tests/polling.test.cjs','--observe','--real'],
]
failed=[]
for command in commands:
 print('\n### '+ ' '.join(command),flush=True)
 try: result=subprocess.run(command,cwd=root,timeout=600)
 except subprocess.TimeoutExpired:
  print('FAIL: 600-second local acceptance deadline',flush=True);failed.append(command);continue
 if result.returncode:failed.append(command)
print('\nLOCAL_GATE='+('FAIL' if failed else 'PASS')+'; failed_commands='+str(len(failed)))
sys.exit(bool(failed))
