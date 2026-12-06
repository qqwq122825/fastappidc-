"""Same input for baseline/modified/rollback: file is generic DATA, not proxies; no external calls."""
from pathlib import Path
import hashlib,json,os,queue,socket,subprocess,sys,threading,time,urllib.request,urllib.error,uuid
root=Path(__file__).resolve().parent.parent
exe=Path(sys.argv[1]).resolve();source=Path(sys.argv[2]).resolve()
assert source.stat().st_size <= 1024*1024, 'This fixture only accepts a <=1MiB sample; use the streaming benchmark for big files.'
key='file-io-fixture-'+'c'*32
with socket.socket() as s:s.bind(('127.0.0.1',0));remote_port=s.getsockname()[1]
data=root/'artifacts/file-io-fixture-data'/uuid.uuid4().hex
env=dict(os.environ,NODE_HOST_TOKEN=key,NODE_DATA_DIR=str(data),NODE_REMOTE_USERS=json.dumps({'alice':'file-alice-fixture','bob':'file-bob-fixture'}),DOTNET_ROOT=str(data/'not-installed'),DOTNET_MULTILEVEL_LOOKUP='0')
opener=urllib.request.build_opener(urllib.request.ProxyHandler({}));q=queue.Queue();errors=[]
def start():
 p=subprocess.Popen([str(exe),'--serve','--external','--http-port',str(remote_port)],env=env,stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8')
 def consume():
  for line in p.stdout:
   if line.startswith('READY '):q.put(json.loads(line[6:]))
 threading.Thread(target=consume,daemon=True).start();threading.Thread(target=lambda:errors.extend(p.stderr.readlines()),daemon=True).start()
 return p,q.get(timeout=30)['url']
p,url=start()
def call(path,body=None,method=None,token=key,base=None,raw=False):
 content=body if isinstance(body,bytes) else json.dumps(body).encode() if body is not None else None
 request=urllib.request.Request((base or url)+path,data=content,method=method,headers={'X-Node-Token':token,'Content-Type':'application/octet-stream' if isinstance(body,bytes) else 'application/json'})
 try:
  with opener.open(request,timeout=30) as response:
   b=response.read();return response.status,b if raw else json.loads(b) if b and 'json' in response.headers.get_content_type() else b
 except urllib.error.HTTPError as e:return e.code,None
def wait(id):
 deadline=time.monotonic()+30
 while time.monotonic()<deadline:
  code,view=call('/files/'+id)
  if code==200 and view['state']!='Running':return view
  time.sleep(.02)
 raise RuntimeError('file fixture did not finish')
try:
 payload=source.read_bytes();before=hashlib.sha256(payload).hexdigest()
 local_code,local=call('/files/local',{'path':str(source)})
 if local_code==404:
  upload_code,_=call('/files/uploads',{'name':source.name,'size':len(payload)})
  print(json.dumps({'file_io':False,'local_http':local_code,'upload_http':upload_code},sort_keys=True));status=2
 else:
  assert local_code==200,(local_code,local)
  local=wait(local['id']);assert local['state']=='Completed' and local['rowsCommitted']==200 and local['counts']['Parsed']==200
  assert local['sha256']==before
  _,page=call('/files/'+local['id']+'/rows?page=2&size=100&category=all');assert page['total']==200 and len(page['rows'])==100 and page['rows'][0]['lineNumber']==101
  assert call('/files/'+local['id']+'/rows?page=1&size=501')[0]==400
  remote=f'http://127.0.0.1:{remote_port}'
  assert call('/files/local',{'path':str(source)},token='file-alice-fixture',base=remote)[0]==403
  assert call('/files/'+local['id'],token='file-bob-fixture',base=remote)[0]==404
  _,ticket=call('/files/'+local['id']+'/export-ticket?category=all',{},'POST')
  _,export=call(ticket['url'],token='',raw=True);assert hashlib.sha256(export).hexdigest()==before
  assert call(ticket['url'],token='',raw=True)[0]==401
  _,upload=call('/files/uploads',{'name':source.name,'size':len(payload),'fingerprint':'fixture-'+before})
  half=len(payload)//2
  assert call('/files/uploads/'+upload['id']+'?offset=0',payload[:half],'PUT')[0]==200
  assert call('/files/uploads/'+upload['id']+'?offset=0',payload[:half],'PUT')[0]==409
  assert call('/files/uploads/'+upload['id']+'/complete',{},'POST')[0]==409
  call('/shutdown',{},'POST');p.wait(timeout=10);p,url=start()
  _,resumed=call('/files/uploads/'+upload['id']);assert resumed['received']==half
  assert call('/files/uploads/'+upload['id']+'?offset='+str(half),payload[half:],'PUT')[0]==200
  code,uploaded=call('/files/uploads/'+upload['id']+'/complete',{},'POST');assert code==200
  uploaded=wait(uploaded['id']);assert uploaded['rowsCommitted']==200 and uploaded['sha256']==before
  _,pool=call('/proxy-pool');assert len(pool['nodes'])==0
  _,ticket=call('/files/'+uploaded['id']+'/export-ticket?category=Parsed',{},'POST');_,export=call(ticket['url'],token='',raw=True);assert export==payload
  # A >300KiB chunk verifies the endpoint-specific limit override without a whole-file buffer in production.
  large=b'ordinary data\n'*65536
  _,bigger=call('/files/uploads',{'name':'chunk-boundary.txt','size':len(large)})
  assert call('/files/uploads/'+bigger['id']+'?offset=0',large,'PUT')[0]==200
  assert hashlib.sha256(source.read_bytes()).hexdigest()==before
  print(json.dumps({'file_io':True,'local_http':200,'upload_http':200,'rows':200,'page2_first_line':101,'page2_rows':100,'source_sha256':before,'local_export_sha256':hashlib.sha256(payload).hexdigest(),'upload_export_sha256':hashlib.sha256(export).hexdigest(),'restart_resume_offset':half,'duplicate_offset_http':409,'cross_owner_http':404,'remote_local_path_http':403,'chunk_over_300k_accepted':True,'proxy_pool_nodes':0,'network_checks':0},sort_keys=True));status=0
 call('/shutdown',{},'POST');p.wait(timeout=10)
finally:
 if p.poll() is None:p.terminate();p.wait(timeout=10)
 for line in errors:sys.stderr.write(line)
sys.exit(status)
