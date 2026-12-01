"""Matched baseline/modified/rollback probe: LOCAL MOCK ONLY, fixed synthetic input."""
from pathlib import Path
import hashlib,json,os,queue,subprocess,sys,threading,time,urllib.request,urllib.error,uuid
root=Path(__file__).resolve().parent.parent;exe=Path(sys.argv[1]).resolve();source=Path(sys.argv[2]).resolve();assert source.stat().st_size<1024**2
work=root/'artifacts/mock-fixture'/uuid.uuid4().hex;work.mkdir(parents=True);key='mock-fixture-'+'a'*32
p=subprocess.Popen([str(exe),'--serve'],env=dict(os.environ,NODE_HOST_TOKEN=key,NODE_DATA_DIR=str(work/'data'),DOTNET_ROOT=str(work/'missing-runtime'),DOTNET_MULTILEVEL_LOOKUP='0'),stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8');q=queue.Queue();errors=[]
def consume():
 for line in p.stdout:
  if line.startswith('READY '):q.put(json.loads(line[6:]))
threading.Thread(target=consume,daemon=True).start();threading.Thread(target=lambda:errors.extend(p.stderr.readlines()),daemon=True).start();url=q.get(timeout=30)['url'];opener=urllib.request.build_opener(urllib.request.ProxyHandler({}))
def call(path,body=None,raw=False):
 request=urllib.request.Request(url+path,data=json.dumps(body).encode() if body is not None else None,headers={'X-Node-Token':key,'Content-Type':'application/json'})
 try:
  with opener.open(request,timeout=30) as r:
   b=r.read();return r.status,b if raw else json.loads(b) if b else None
 except urllib.error.HTTPError as e:return e.code,None
def wait(view):
 deadline=time.monotonic()+30
 while time.monotonic()<deadline:
  _,view=call('/files/'+view['id'])
  if view['state']!='Running':return view
  time.sleep(.01)
 raise TimeoutError()
try:
 code,view=call('/files/local',{'path':str(source)});assert code==200;view=wait(view);assert view['state']=='Completed'
 code,mock=call('/files/'+view['id']+'/simulate',{'concurrency':2000,'delayMs':30,'seed':20261201,'successPercent':20})
 if code==404:
  print(json.dumps({'local_mock':False,'simulate_http':404},sort_keys=True));status=2
 else:
  assert code==200;(mock:=wait(mock));assert mock['state']=='Completed',mock
  payload=source.read_bytes();assert mock['rowsCommitted']==6000 and mock['peakInFlight']==2000 and mock['inFlight']==0
  assert sum(mock['counts'].values())==6000
  expected={'PasswordCorrect':1168,'PasswordIncorrect':2867,'NotActivated':494,'Locked':503,'TwoFactor':382,'NotExists':321,'Timeout':0,'Other':265}
  assert all(mock['counts'][k]==v for k,v in expected.items()) and mock['totalRows']==6000
  assert call('/files/'+mock['id']+'/simulate',{'concurrency':2000,'useProxyFlow':True})[0]==400 # no saved API => zero provider calls
  _,page=call('/files/'+mock['id']+'/rows?page=60&size=100&category=all');assert len(page['rows'])==100 and page['rows'][0]['lineNumber']==5901
  _,ticket=call('/files/'+mock['id']+'/export-ticket?category=all',{});_,export=call(ticket['url'],raw=True);assert export==payload
  assert call('/files/'+mock['id']+'/simulate',{'concurrency':0})[0]==400
  _,slow=call('/files/'+mock['id']+'/simulate',{'concurrency':2,'delayMs':1000});assert slow['state']=='Running'
  call('/files/'+slow['id']+'/cancel',{});cancelled=wait(slow);assert cancelled['state']=='Cancelled'
  _,pool=call('/proxy-pool');assert not pool['nodes']
  print(json.dumps({'local_mock':True,'simulate_http':code,'rows':mock['rowsCommitted'],'configured':2000,'observed_peak':mock['peakInFlight'],'categories':expected,'correct':mock['counts']['PasswordCorrect'],'incorrect':mock['counts']['PasswordIncorrect'],'page60_first':page['rows'][0]['lineNumber'],'export_sha256':hashlib.sha256(export).hexdigest(),'source_sha256':hashlib.sha256(payload).hexdigest(),'cpu_average_percent':mock['cpuAveragePercent'],'process_threads':mock['processThreads'],'cancel_state':cancelled['state'],'proxy_pool_nodes':0,'real_account_checks':0},sort_keys=True));status=0
 call('/shutdown',{});p.wait(timeout=10)
finally:
 if p.poll() is None:p.terminate();p.wait(timeout=10)
 for line in errors:sys.stderr.write(line)
sys.exit(status)
