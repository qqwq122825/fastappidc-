"""Same packaged-EXE synthetic UI input for baseline, changed copy and rollback."""
from pathlib import Path
import json, os, queue, subprocess, sys, tempfile, threading, urllib.request

root=Path(__file__).resolve().parent.parent
exe=Path(sys.argv[1]).resolve();source=Path(sys.argv[2]).resolve()
assert source.is_file()
work=Path(tempfile.mkdtemp(prefix='remaining-',dir=root/'artifacts'))
key='remaining-fixture-'+'a'*48
p=subprocess.Popen([str(exe),'--serve'],env=dict(os.environ,NODE_HOST_TOKEN=key,NODE_DATA_DIR=str(work/'data')),stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8')
q=queue.Queue();errors=[]
def consume():
 for line in p.stdout:
  if line.startswith('READY '):q.put(json.loads(line[6:]))
threading.Thread(target=consume,daemon=True).start()
threading.Thread(target=lambda:errors.extend(p.stderr.readlines()),daemon=True).start()
opener=urllib.request.build_opener(urllib.request.ProxyHandler({}));status=1
try:
 url=q.get(timeout=30)['url']
 with opener.open(urllib.request.Request(url+'/',headers={'X-Node-Token':key}),timeout=10) as response:html=response.read()
 served=work/'served.html';served.write_bytes(html)
 web=subprocess.run(['node',str(root/'scripts/check_data_task_ui.js'),str(served)],capture_output=True,text=True,encoding='utf-8',timeout=30)
 assert web.returncode==0,(web.stdout,web.stderr)
 web=json.loads(web.stdout)
 native=subprocess.run([str(exe),'--data-task-contract'],capture_output=True,text=True,encoding='utf-8',timeout=30)
 assert native.returncode==0,(native.stdout,native.stderr)
 native=json.loads(native.stdout)
 phases=native.get('remainingPhases')
 always=native.get('remainingAlwaysVisible') is True
 gate=bool(phases) and [v['visible'] for v in phases]==([True]*6 if always else [False,False,False,True,True,False]) and phases[3]['value']=='50' and phases[4]['value']=='0'
 passed=gate and web['remaining_gate']
 print(json.dumps({'remaining_after_validation_only':passed and not always,'remaining_always_visible':always,'remaining_contract_passed':passed,'native_gate':gate,'native_phases':phases,'web_phases':web['remaining_phases'],'input':str(source),'network_scope':'own loopback only; no supplier/Google/account requests'},ensure_ascii=False,sort_keys=True))
 status=0 if passed else 2
 with opener.open(urllib.request.Request(url+'/shutdown',data=b'{}',headers={'X-Node-Token':key,'Content-Type':'application/json'}),timeout=10) as response:response.read()
 p.wait(timeout=10)
finally:
 if p.poll() is None:p.terminate();p.wait(timeout=10)
 for line in errors:sys.stderr.write(line)
sys.exit(status)
