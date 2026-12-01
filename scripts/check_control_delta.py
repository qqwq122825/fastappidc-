"""Matching baseline/modified/rollback command: local synthetic control flow only."""
from pathlib import Path
import hashlib,json,os,queue,subprocess,sys,tempfile,threading,time,urllib.request,urllib.error
root=Path(__file__).resolve().parent.parent;exe=Path(sys.argv[1]).resolve();work=Path(tempfile.mkdtemp(prefix='control-delta-',dir=root/'artifacts'));source=work/'synthetic.txt';source.write_text('fixture----MockOnly\n'*64,encoding='utf-8');original=hashlib.sha256(source.read_bytes()).hexdigest();key='control-delta-fixture-'+'d'*48
host=subprocess.Popen([str(exe),'--serve'],env=dict(os.environ,NODE_HOST_TOKEN=key,NODE_DATA_DIR=str(work/'data')),stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8');q=queue.Queue();errors=[]
def consume():
 for line in host.stdout:
  if line.startswith('READY '):q.put(json.loads(line[6:]))
threading.Thread(target=consume,daemon=True).start();threading.Thread(target=lambda:errors.extend(host.stderr.readlines()),daemon=True).start();url=q.get(timeout=30)['url'];op=urllib.request.build_opener(urllib.request.ProxyHandler({}))
def call(path,body=None):
 try:
  with op.open(urllib.request.Request(url+path,data=json.dumps(body).encode() if body is not None else None,headers={'X-Node-Token':key,'Content-Type':'application/json'}),timeout=15) as response:
   value=response.read();return response.status,json.loads(value) if value else None
 except urllib.error.HTTPError as error:return error.code,None
def get(path):
 code,value=call(path);assert code==200,(path,code);return value
try:
 ready=call('/files/local',{'path':str(source),'prepareOnly':True})[1];job=call('/files/'+ready['id']+'/simulate',{'concurrency':1,'delayMs':60,'validateRowFormat':False})[1];id=job['id'];time.sleep(.1)
 pause_http,paused=call('/files/'+id+'/pause',{})
 if pause_http!=200:
  resume_http,_=call('/files/'+id+'/resume',{});call('/files/'+id+'/cancel',{})
  end=time.monotonic()+5
  while get('/files/'+id)['state']=='Running':assert time.monotonic()<end;time.sleep(.02)
  delete_http,_=call('/files/history/'+id+'/delete',{'confirm':True})
  result={'contract':False,'pauseHttp':pause_http,'resumeHttp':resume_http,'deleteHttp':delete_http,'sourceSha256':original,'externalRequests':0};status=2
 else:
  assert paused['paused'];time.sleep(.25);prefix=get('/files/'+id)['rowsCommitted'];time.sleep(.3);assert get('/files/'+id)['rowsCommitted']==prefix
  resume_http,resumed=call('/files/'+id+'/resume',{});assert resume_http==200 and not resumed['paused'];time.sleep(.7);assert get('/files/'+id)['rowsCommitted']>prefix
  call('/files/'+id+'/pause',{});call('/files/'+id+'/cancel',{});end=time.monotonic()+5
  while (ended:=get('/files/'+id))['state']=='Running':assert time.monotonic()<end;time.sleep(.02)
  assert ended['state']=='Cancelled' and not ended['paused'];assert call('/files/history/'+id+'/delete',{'confirm':False})[0]==400
  folder=work/'data'/ended['resultDirectory'];delete_http,deleted=call('/files/history/'+id+'/delete',{'confirm':True});assert delete_http==200 and deleted['deleted'] and not folder.exists();assert call('/files/'+id)[0]==404
  result={'contract':True,'pauseHttp':pause_http,'resumeHttp':resume_http,'deleteHttp':delete_http,'stablePausedPrefix':True,'resumedPrefixAdvanced':True,'terminatePausedState':ended['state'],'confirmedDeleteRemovesResult':True,'sourceSha256':original,'externalRequests':0};status=0
 assert hashlib.sha256(source.read_bytes()).hexdigest()==original;assert call('/shutdown',{})[0]==200;host.wait(timeout=10);assert host.returncode==0;print(json.dumps(result,ensure_ascii=False,sort_keys=True))
finally:
 if host.poll() is None:host.terminate();host.wait(timeout=10)
 for error in errors:sys.stderr.write(error)
sys.exit(status)
