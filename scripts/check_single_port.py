"""Local fixture only: one port8776; no Apple/proxy-provider requests or firewall changes."""
import json,os,queue,socket,subprocess,sys,tempfile,threading,urllib.request,urllib.error
from pathlib import Path
exe=Path(sys.argv[1]).resolve()
opener=urllib.request.build_opener(urllib.request.ProxyHandler({}))
admin='single-port-admin-'+'a'*32
viewer='single-port-viewer-'+'b'*32

def request(url,key=None,method='GET'):
 headers={'X-Node-Token':key} if key else {}
 try:
  with opener.open(urllib.request.Request(url,data=b'{}' if method=='POST' else None,method=method,headers=headers),timeout=2) as response:
   body=response.read();return response.status,json.loads(body) if body and response.headers.get_content_type()=='application/json' else None
 except urllib.error.HTTPError as error:return error.code,None

def check(value,message):
 if not value:raise AssertionError(message)
 print('PASS '+message,flush=True)

with socket.socket(socket.AF_INET,socket.SOCK_DGRAM) as probe:
 probe.connect(('192.0.2.1',80));lan=probe.getsockname()[0] # Route lookup only; no datagram sent.
check(not lan.startswith('127.'),'non-loopback fixture address available')
with tempfile.TemporaryDirectory(prefix='single-port-') as temporary:
 for external in (False,True):
  env=os.environ.copy();env.update(NODE_APPLE_MODE='simulate',NODE_HOST_TOKEN=admin,NODE_REMOTE_USERS=json.dumps({'viewer':viewer}),NODE_DATA_DIR=str(Path(temporary)/('external' if external else 'local')),NODE_SETTINGS_DIR=str(Path(temporary)/'settings'))
  if not external:env.pop('NODE_DATA_DIR',None) # Verify the real default EXE/data path.
  args=[str(exe),'--serve']+(['--external','--port','8776'] if external else [])
  process=subprocess.Popen(args,env=env,stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8');ready=queue.Queue();errors=[]
  def consume():
   for line in process.stdout:
    if line.startswith('READY '):ready.put(json.loads(line[6:]));break
  threading.Thread(target=consume,daemon=True).start()
  threading.Thread(target=lambda:errors.extend(process.stderr),daemon=True).start()
  try:
   announced=ready.get(timeout=30);local=announced['url'].rstrip('/');remote=f'http://{lan}:8776'
   check(local=='http://127.0.0.1:8776','local address uses configured/default8776')
   code,health=request(local+'/health',admin);check(code==200 and health['listenPort']==8776,'loopback admin health on8776')
   if not external:check(not (exe.parent/'data/history.sqlite').exists() and (exe.parent/'data/tasks').is_dir(),'task root stays beside EXE; legacy history database is not recreated')
   check(request(local+'/health')[0]==401,'unauthenticated local API denied')
   if external:
    check(urllib.parse.urlsplit(announced['externalUrl']).port==8776,'external metadata uses the same8776')
    check(request(remote+'/health',viewer)[0]==200,'non-loopback remote password accepted on8776')
    check(request(remote+'/health',admin)[0]==401,'non-loopback client cannot use local-admin token')
    check(request(remote+'/shutdown',viewer,'POST')[0]==403,'remote viewer cannot shut down service')
   else:
    try:request(remote+'/health',viewer);reachable=True
    except (OSError,urllib.error.URLError,TimeoutError):reachable=False
    check(not reachable,'external-off listener is not reachable through server LAN address')
   request(local+'/shutdown',admin,'POST');process.wait(timeout=15);check(process.returncode==0,'graceful stop closes the single listener')
  finally:
   if process.poll() is None:process.kill();process.wait(timeout=10)
print('SINGLE_PORT=PASS; local/external share8776; off=loopback only; external retains role isolation')
