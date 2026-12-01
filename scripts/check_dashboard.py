"""Actual EXE-served HTML + its real dashboard functions; all inputs are offline fixtures."""
import json,os,pathlib,queue,shutil,subprocess,sys,threading,urllib.request,uuid
root=pathlib.Path(__file__).resolve().parent.parent
exe=pathlib.Path(sys.argv[1]).resolve();work=root/'artifacts/dashboard-fixture-data'/uuid.uuid4().hex;work.mkdir(parents=True)
env=dict(os.environ,NODE_HOST_TOKEN='dashboard-fixture-'+'f'*32,NODE_DATA_DIR=str(work),DOTNET_ROOT=str(work/'not-installed'),DOTNET_MULTILEVEL_LOOKUP='0')
p=subprocess.Popen([str(exe),'--serve'],env=env,stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8')
q=queue.Queue();errors=[]
def consume():
 for line in p.stdout:
  if line.startswith('READY '):q.put(json.loads(line[6:]))
threading.Thread(target=consume,daemon=True).start();threading.Thread(target=lambda:errors.extend(p.stderr.readlines()),daemon=True).start()
opener=urllib.request.build_opener(urllib.request.ProxyHandler({}))
try:
 url=q.get(timeout=30)['url']
 with opener.open(url+'/',timeout=15) as response:page=response.read().decode('utf-8')
 path=work/'served.html';path.write_text(page,encoding='utf-8')
 result=subprocess.run([shutil.which('node'),str(root/'scripts/check_dashboard.js'),str(path)],capture_output=True,text=True,encoding='utf-8',errors='replace')
 print(result.stdout,end='');sys.stderr.write(result.stderr);status=result.returncode
 request=urllib.request.Request(url+'/shutdown',data=b'{}',headers={'X-Node-Token':env['NODE_HOST_TOKEN'],'Content-Type':'application/json'})
 with opener.open(request,timeout=10):pass
 p.wait(timeout=10)
finally:
 if p.poll() is None:p.terminate();p.wait(timeout=10)
 for line in errors:sys.stderr.write(line)
sys.exit(status)
