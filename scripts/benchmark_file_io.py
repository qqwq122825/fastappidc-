"""Reproducible physical-file scan/export benchmark. Default 10GiB; no proxy/business requests.
The generated source/export are test-owned artifacts; keep or remove only these exact files manually.
"""
from pathlib import Path
import argparse,hashlib,json,os,queue,subprocess,threading,time,urllib.request,uuid,shutil
root=Path(__file__).resolve().parent.parent
args=argparse.ArgumentParser();args.add_argument('--exe',required=True);args.add_argument('--gib',type=float,default=10);args.add_argument('--upload',action='store_true');args=args.parse_args()
work=root/'artifacts/file-benchmark'/uuid.uuid4().hex;work.mkdir(parents=True)
size=int(args.gib*1024**3)//1024*1024
assert size>0 and shutil.disk_usage(work).free>size*3+2*1024**3
source=work/'generated-data.txt';export=work/'exported-all.txt'
row=b'137.184.119.209:8546 ordinary DATA; no IP interpretation. '+b'x'*(1023-len(b'137.184.119.209:8546 ordinary DATA; no IP interpretation. '))+b'\n'
block=row*1024;digest=hashlib.sha256();t=time.monotonic()
with source.open('wb',buffering=1024*1024) as f:
 for _ in range(size//len(block)):f.write(block);digest.update(block)
 for remaining in [size%len(block)]:
  if remaining:f.write(block[:remaining]);digest.update(block[:remaining])
expected=digest.hexdigest();generation=time.monotonic()-t
print(json.dumps({'stage':'generated','path':str(source),'bytes':size,'rows':size//1024,'seconds':generation,'sha256':expected}),flush=True)
key='benchmark-file-'+ 'b'*32;env=dict(os.environ,NODE_HOST_TOKEN=key,NODE_DATA_DIR=str(work/'server-data'),DOTNET_ROOT=str(work/'no-runtime'),DOTNET_MULTILEVEL_LOOKUP='0')
standalone=work/'standalone';standalone.mkdir();shutil.copyfile(args.exe,standalone/'NodeController.exe')
exe_sha=hashlib.sha256((standalone/'NodeController.exe').read_bytes()).hexdigest()
p=subprocess.Popen([str(standalone/'NodeController.exe'),'--serve'],env=env,stdout=subprocess.PIPE,stderr=(work/'host.stderr.txt').open('w'),text=True,encoding='utf-8');q=queue.Queue()
def consume():
 for line in p.stdout:
  if line.startswith('READY '):q.put(json.loads(line[6:]))
threading.Thread(target=consume,daemon=True).start();url=q.get(timeout=30)['url'];opener=urllib.request.build_opener(urllib.request.ProxyHandler({}))
def call(path,body=None,method=None):
 b=body if isinstance(body,bytes) else json.dumps(body).encode() if body is not None else None
 request=urllib.request.Request(url+path,data=b,method=method,headers={'X-Node-Token':key,'Content-Type':'application/octet-stream' if isinstance(body,bytes) else 'application/json'})
 with opener.open(request,timeout=120) as r:
  data=r.read();return json.loads(data) if data else None
try:
 if args.upload:
  upload=call('/files/uploads',{'name':source.name,'size':size});start=time.monotonic()
  with source.open('rb') as f:
   while block:=f.read(4*1024*1024):upload=call('/files/uploads/'+upload['id']+'?offset='+str(upload['received']),block,'PUT')
  upload_seconds=time.monotonic()-start;job=call('/files/uploads/'+upload['id']+'/complete',{},'POST')
 else:upload_seconds=None;job=call('/files/local',{'path':str(source)})
 deadline=time.monotonic()+1800;last=0
 while time.monotonic()<deadline:
  job=call('/files/'+job['id'])
  if time.monotonic()-last>=5:print(json.dumps({'stage':'scan','state':job['state'],'bytes_read':job['bytesRead'],'rows':job['rowsCommitted'],'mib_s':job['miBPerSecond'],'managed_peak':job['peakManagedBytes'],'working_set':job['workingSetBytes']}),flush=True);last=time.monotonic()
  if job['state']!='Running':break
  time.sleep(.25)
 assert job['state']=='Completed' and job['totalBytes']==size and job['rowsCommitted']==size//1024 and job['sha256']==expected,job
 start=time.monotonic();page=call('/files/'+job['id']+'/rows?page='+str(max(1,(job['rowsCommitted']+99)//100))+'&size=100&category=Parsed');page_wall=(time.monotonic()-start)*1000
 assert 0<len(page['rows'])<=100 and page['total']==size//1024
 ticket=call('/files/'+job['id']+'/export-ticket?category=Parsed',{},'POST');start=time.monotonic();export_sha=hashlib.sha256();received=0
 with opener.open(url+ticket['url'],timeout=1800) as response,export.open('wb',buffering=1024*1024) as out:
  while data:=response.read(1024*1024):out.write(data);export_sha.update(data);received+=len(data)
 export_seconds=time.monotonic()-start
 assert received==size and export_sha.hexdigest()==expected
 final=call('/files/'+job['id']);pool=call('/proxy-pool');assert not pool['nodes']
 result={'exe_sha256':exe_sha,'source':str(source),'export':str(export),'bytes':size,'rows':size//1024,'sha256':expected,'export_sha256':export_sha.hexdigest(),'generation_seconds':generation,'upload_seconds':upload_seconds,'scan':job,'page_query_ms':page['queryMs'],'page_http_wall_ms':page_wall,'page_rows':len(page['rows']),'export_seconds':export_seconds,'export_mib_s':size/1048576/export_seconds,'server_export_metrics':{k:v for k,v in final.items() if k.startswith('lastExport')},'proxy_pool_nodes':0,'business_validation':'NOT_IMPLEMENTED','real_network_checks':0}
 (work/'RESULT.json').write_text(json.dumps(result,ensure_ascii=False,indent=2),encoding='utf-8')
 (root/'artifacts/file-benchmark-latest.json').write_text(json.dumps({'result':str(work/'RESULT.json')},indent=2),encoding='utf-8')
 print('BENCHMARK_RESULT='+str(work/'RESULT.json'),flush=True);print(json.dumps(result,ensure_ascii=False),flush=True)
 call('/shutdown',{},'POST');p.wait(timeout=10)
finally:
 if p.poll() is None:p.terminate();p.wait(timeout=10)
