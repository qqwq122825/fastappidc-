# LEGACY_FAST_PROFILE: this script uses the pre-categories simulation-win-x64 executable contract.
# Latest 2..5s/category acceptance uses benchmark_random_window.py instead.
"""Physical 10GiB synthetic account----password generator + actual EXE local-only load test.
No real credentials, no account service, no proxy, no network destination other than loopback.
"""
from pathlib import Path
import argparse,hashlib,json,os,platform,queue,shutil,subprocess,threading,time,urllib.request,uuid
root=Path(__file__).resolve().parent.parent
p=argparse.ArgumentParser();p.add_argument('--exe',required=True);p.add_argument('--gib',type=float,default=10);p.add_argument('--source');p.add_argument('--delay-ms',type=int,default=1);p.add_argument('--concurrency',type=int,default=2000);args=p.parse_args()
work=root/'artifacts/mock-benchmark'/uuid.uuid4().hex;work.mkdir(parents=True)
size=int(args.gib*1024**3)//1024*1024;assert size>0
assert shutil.disk_usage(work).free>size*3+2*1024**3
source=Path(args.source).resolve() if args.source else work/'synthetic-accounts-10GiB.txt'
start=time.monotonic();digest=hashlib.sha256()
if not args.source:
 with source.open('wb',buffering=1024*1024) as out:
  pad=b'SIMULATED_ONLY_'*80
  for first in range(1,size//1024+1,1024):
   rows=[]
   for i in range(first,min(first+1024,size//1024+1)):
    prefix=f'sim{i:016d}----MockPwd{(i*2654435761)&0xffffffff:08x}_'.encode()
    rows.append(prefix+pad[:1023-len(prefix)]+b'\n')
   block=b''.join(rows);assert len(block)==len(rows)*1024;out.write(block);digest.update(block)
else:
 assert source.stat().st_size==size
 with source.open('rb') as f:
  while b:=f.read(1024*1024):digest.update(b)
expected=digest.hexdigest();generation=time.monotonic()-start
(work/'GENERATOR.json').write_text(json.dumps({'path':str(source),'bytes':size,'rows':size//1024,'row_bytes':1024,'format':'simNNNN----MockPwd + synthetic padding + LF','sha256':expected,'seconds':generation,'sparse':False,'real_credentials':False},indent=2),encoding='utf-8')
print(json.dumps({'stage':'generated','source':str(source),'bytes':size,'rows':size//1024,'sha256':expected,'seconds':generation}),flush=True)
standalone=work/'standalone';standalone.mkdir();shutil.copyfile(args.exe,standalone/'NodeController.exe')
exe_sha=hashlib.file_digest((standalone/'NodeController.exe').open('rb'),'sha256').hexdigest()
key='mock-benchmark-'+ 'd'*32;env=dict(os.environ,NODE_HOST_TOKEN=key,NODE_DATA_DIR=str(work/'server-data'),DOTNET_ROOT=str(work/'no-runtime'),DOTNET_MULTILEVEL_LOOKUP='0')
err=(work/'host.stderr.txt').open('w');process=subprocess.Popen([str(standalone/'NodeController.exe'),'--serve'],env=env,stdout=subprocess.PIPE,stderr=err,text=True,encoding='utf-8');q=queue.Queue()
def consume():
 for line in process.stdout:
  if line.startswith('READY '):q.put(json.loads(line[6:]))
threading.Thread(target=consume,daemon=True).start();url=q.get(timeout=30)['url'];opener=urllib.request.build_opener(urllib.request.ProxyHandler({}))
def call(path,body=None):
 request=urllib.request.Request(url+path,data=json.dumps(body).encode() if body is not None else None,headers={'X-Node-Token':key,'Content-Type':'application/json'})
 with opener.open(request,timeout=60) as response:
  b=response.read();return json.loads(b) if b else None
def wait(job,stage):
 deadline=time.monotonic()+3600;samples=[];previous=0
 with (work/(stage+'-samples.jsonl')).open('w',encoding='utf-8') as log:
  while time.monotonic()<deadline:
   view=call('/files/'+job['id']);sample={k:view[k] for k in ('state','bytesRead','rowsCommitted','elapsedMs','rowsPerSecond','peakManagedBytes','workingSetBytes','peakInFlight','inFlight','cpuAveragePercent','cpuCurrentPercent','cpuPeakPercent','effectiveCpuCores','processThreads')};samples.append(sample);log.write(json.dumps(sample)+'\n');log.flush()
   if time.monotonic()-previous>=10:print(json.dumps({'stage':stage,**sample}),flush=True);previous=time.monotonic()
   if view['state']!='Running':
    assert view['state']=='Completed',view
    return view,samples
   time.sleep(1)
 raise TimeoutError(stage)
def correct(line):
 mask=(1<<64)-1;v=line^20261201
 for _ in range(32):
  v=(v+0x9e3779b97f4a7c15)&mask;v=((v^(v>>30))*0xbf58476d1ce4e5b9)&mask;v=((v^(v>>27))*0x94d049bb133111eb)&mask;v^=v>>31
 return v%100<20
try:
 parsed,parse_samples=wait(call('/files/local',{'path':str(source)}),'parse')
 assert parsed['rowsCommitted']==size//1024 and parsed['sha256']==expected
 mock,samples=wait(call('/files/'+parsed['id']+'/simulate',{'concurrency':args.concurrency,'delayMs':args.delay_ms,'seed':20261201,'successPercent':20}),'mock')
 assert mock['rowsCommitted']==size//1024 and mock['sha256']==expected and mock['counts']['MockCorrect']+mock['counts']['MockIncorrect']==size//1024
 assert mock['peakInFlight']<=args.concurrency and mock['inFlight']==0 and mock['reorderPeak']<=mock['queueCapacity']
 verified=0;query_ms=[]
 for page in (1,max(1,(size//1024+99)//100)):
  result=call('/files/'+mock['id']+'/rows?page='+str(page)+'&size=100&category=all');query_ms.append(result['queryMs']);assert 0<len(result['rows'])<=100
  for row in result['rows']:
   assert row['status']==('MockCorrect' if correct(row['lineNumber']) else 'MockIncorrect');verified+=1
 # Stream all original synthetic rows back out; never construct a 10GiB JSON or Blob.
 ticket=call('/files/'+mock['id']+'/export-ticket?category=all',{});start=time.monotonic();export=work/'exported-all.txt';got=hashlib.sha256();received=0
 with opener.open(url+ticket['url'],timeout=1800) as response,export.open('wb',buffering=1024*1024) as out:
  while b:=response.read(1024*1024):out.write(b);got.update(b);received+=len(b)
 export_seconds=time.monotonic()-start;assert received==size and got.hexdigest()==expected
 final=call('/files/'+mock['id']);pool=call('/proxy-pool');assert not pool['nodes']
 hardware=subprocess.run(['powershell.exe','-NoProfile','-Command',"[pscustomobject]@{cpu=(Get-CimInstance Win32_Processor | Select-Object Name,NumberOfCores,NumberOfLogicalProcessors);ram=(Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory;disk=(Get-PhysicalDisk | Select-Object FriendlyName,MediaType,Size)}|ConvertTo-Json -Depth 5"],capture_output=True,text=True,encoding='utf-8',errors='replace')
 result={'exe_sha256':exe_sha,'source':str(source),'export':str(export),'bytes':size,'rows':size//1024,'row_bytes':1024,'source_sha256':expected,'export_sha256':got.hexdigest(),'generation_seconds':generation,'simulation_options':{'concurrency':args.concurrency,'delay_ms':args.delay_ms,'success_percent':20,'seed':20261201},'parse':parsed,'mock':mock,'final_export_metrics':{k:v for k,v in final.items() if k.startswith('lastExport')},'export_seconds':export_seconds,'export_mib_s':size/1048576/export_seconds,'page_query_ms':query_ms,'independently_verified_outcome_rows':verified,'sample_count':len(samples),'hardware':hardware.stdout,'hardware_exit':hardware.returncode,'platform':platform.platform(),'proxy_pool_nodes':0,'real_account_validation':False,'simulator_network_requests':0,'scope':'single host, synthetic 1KiB rows, artificial async wait + 32 integer mixing rounds, not real authentication throughput; other host workloads may affect results'}
 (work/'RESULT.json').write_text(json.dumps(result,ensure_ascii=False,indent=2),encoding='utf-8');(root/'artifacts/mock-benchmark-latest.json').write_text(json.dumps({'result':str(work/'RESULT.json'),'work':str(work)},indent=2),encoding='utf-8')
 print('BENCHMARK_RESULT='+str(work/'RESULT.json'),flush=True);print(json.dumps(result,ensure_ascii=False),flush=True)
 call('/shutdown',{});process.wait(timeout=10)
finally:
 if process.poll() is None:process.terminate();process.wait(timeout=10)
 err.close()
