"""Actual packaged EXE: parse physical 10GiB, then finite 2000-slot random2..5s local mock.
A full ten-million-row 2..5s run takes hours; this explicitly measures a bounded window and cancels.
"""
from pathlib import Path
import argparse,hashlib,json,os,queue,shutil,subprocess,threading,time,urllib.request,uuid
root=Path(__file__).resolve().parent.parent
ap=argparse.ArgumentParser();ap.add_argument('--exe',required=True);ap.add_argument('--source',required=True);ap.add_argument('--seconds',type=int,default=90);args=ap.parse_args()
source=Path(args.source).resolve();meta=json.loads((source.parent/'DATASET.json').read_text(encoding='utf-8'));assert source.stat().st_size==meta['bytes']
work=root/'artifacts/random-window'/uuid.uuid4().hex;work.mkdir(parents=True);standalone=work/'standalone';standalone.mkdir();shutil.copyfile(args.exe,standalone/'NodeController.exe');exe_sha=hashlib.file_digest((standalone/'NodeController.exe').open('rb'),'sha256').hexdigest()
key='random-window-'+ 'e'*32;env=dict(os.environ,NODE_HOST_TOKEN=key,NODE_DATA_DIR=str(work/'data'),DOTNET_ROOT=str(work/'no-runtime'),DOTNET_MULTILEVEL_LOOKUP='0')
err=(work/'host.stderr.txt').open('w');p=subprocess.Popen([str(standalone/'NodeController.exe'),'--serve'],env=env,stdout=subprocess.PIPE,stderr=err,text=True,encoding='utf-8');q=queue.Queue()
def consume():
 for line in p.stdout:
  if line.startswith('READY '):q.put(json.loads(line[6:]))
threading.Thread(target=consume,daemon=True).start();url=q.get(timeout=30)['url'];opener=urllib.request.build_opener(urllib.request.ProxyHandler({}))
def call(path,body=None):
 req=urllib.request.Request(url+path,data=json.dumps(body).encode() if body is not None else None,headers={'X-Node-Token':key,'Content-Type':'application/json'})
 with opener.open(req,timeout=120) as r:
  b=r.read();return json.loads(b) if b else None
def wait(job):
 deadline=time.monotonic()+1800
 while time.monotonic()<deadline:
  job=call('/files/'+job['id'])
  if job['state']!='Running':assert job['state']=='Completed',job;return job
  time.sleep(1)
 raise TimeoutError()
def wrong(line):
 mask=(1<<64)-1;v=line^20261201
 for _ in range(32):v=(v+0x9e3779b97f4a7c15)&mask;v=((v^(v>>30))*0xbf58476d1ce4e5b9)&mask;v=((v^(v>>27))*0x94d049bb133111eb)&mask;v^=v>>31
 roll=v%100
 return roll>=20 and (roll-20)*100//80<60
try:
 parsed=wait(call('/files/local',{'path':str(source)}));assert parsed['totalBytes']==10*1024**3 and parsed['sha256']==meta['sha256'] and parsed['rowsCommitted']==meta['rows'];print('PARSE_10G='+json.dumps(parsed),flush=True)
 job=call('/files/'+parsed['id']+'/simulate',{'concurrency':2000,'minDelayMs':2000,'maxDelayMs':5000,'useProxyFlow':False});samples=[];start=time.monotonic()
 with (work/'samples.jsonl').open('w',encoding='utf-8') as log:
  while time.monotonic()-start<args.seconds:
   job=call('/files/'+job['id']);samples.append(job);log.write(json.dumps(job)+'\n');log.flush()
   if len(samples)%10==0:print('WINDOW='+json.dumps({k:job[k] for k in ('state','rowsCommitted','inFlight','peakInFlight','cpuAveragePercent','cpuPeakPercent','workingSetBytes','processThreads','scheduledDelayMinMs','scheduledDelayMaxMs')}),flush=True)
   assert job['state']=='Running',job;time.sleep(1)
 call('/files/'+job['id']+'/cancel',{})
 deadline=time.monotonic()+30
 while time.monotonic()<deadline:
  job=call('/files/'+job['id'])
  if job['state']!='Running':break
  time.sleep(.1)
 assert job['state']=='Cancelled' and job['peakInFlight']==2000 and job['inFlight']==0 and job['rowsCommitted']>0,job
 assert job['scheduledDelayMinMs']>=2000 and job['scheduledDelayMaxMs']<=5000
 assert sum(job['counts'].values())==job['rowsCommitted'] and job['counts']['InvalidUtf8']==0
 # Validate every committed prefix row's pseudo-random category independently while preparing expected wrong export hash.
 expected=hashlib.sha256();expected_rows=0;expected_bytes=0
 with source.open('rb') as f:
  for row in range(1,job['rowsCommitted']+1):
   b=f.read(1024);assert b.count(b'\n')==1 and b'---XMockPwd' in b
   if wrong(row):expected.update(b);expected_rows+=1;expected_bytes+=len(b)
 assert expected_rows==job['counts']['PasswordIncorrect']
 export=call('/files/'+job['id']+'/exports?category=PasswordIncorrect',{});progress=[]
 while export['state']=='Running':progress.append(export['percent']);time.sleep(.1);export=call('/file-exports/'+export['id'])
 assert export['state']=='Completed' and export['rowsWritten']==expected_rows and export['bytesWritten']==expected_bytes and export['sha256']==expected.hexdigest(),export
 ticket=call('/file-exports/'+export['id']+'/download-ticket',{});received=hashlib.sha256();download=work/'mock-incorrect-export.txt'
 with opener.open(url+ticket['url'],timeout=180) as response,download.open('wb') as out:
  while b:=response.read(65536):out.write(b);received.update(b)
 assert received.hexdigest()==expected.hexdigest()
 ticket=call('/file-exports/'+export['id']+'/download-ticket',{});req=urllib.request.Request(url+ticket['url'],headers={'Range':'bytes=1024-2047'})
 with opener.open(req,timeout=30) as response:assert response.status==206 and response.read()==download.read_bytes()[1024:2048]
 page=call('/files/'+job['id']+'/rows?page=2&size=100&category=PasswordIncorrect');assert len(page['rows'])==100 and all(r['status']=='PasswordIncorrect' for r in page['rows'])
 pool=call('/proxy-pool');assert not pool['nodes']
 steady=[s for s in samples if s['elapsedMs']>=10000]
 steady_rate=(steady[-1]['rowsCommitted']-steady[0]['rowsCommitted'])/((steady[-1]['elapsedMs']-steady[0]['elapsedMs'])/1000) if len(steady)>1 else 0
 hardware=subprocess.run(['powershell.exe','-NoProfile','-Command',"[pscustomobject]@{cpu=(Get-CimInstance Win32_Processor|Select-Object Name,NumberOfCores,NumberOfLogicalProcessors);ram=(Get-CimInstance Win32_ComputerSystem).TotalPhysicalMemory}|ConvertTo-Json -Depth 4"],capture_output=True,text=True,encoding='utf-8',errors='replace')
 report={'exe':str(Path(args.exe).resolve()),'exe_sha256':exe_sha,'source':str(source),'dataset':meta,'full_10GiB_parse':parsed,'simulation':job,'window_seconds':args.seconds,'full_2_5s_simulation_completed':False,'steady_committed_rows_per_second':steady_rate,'export':export,'export_download':str(download),'export_sha256':received.hexdigest(),'range_download_status':206,'page2_rows':100,'page_query_ms':page['queryMs'],'hardware':hardware.stdout,'real_provider_requests':0,'real_account_checks':0,'proxy_mode_test':'separate local TCP SOCKS5 fixture; real provider/proxy mode NOT_RUN','scope':'Full physical 10GiB file parsed. Finite random2..5s 2000 async-slot window only; cancelled prefix exported and verified. No real auth throughput claim.'}
 (work/'RESULT.json').write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf-8');(root/'artifacts/RANDOM_WINDOW_RESULT.json').write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf-8');print('RESULT='+str(work/'RESULT.json'),flush=True);print(json.dumps(report,ensure_ascii=False),flush=True)
 call('/shutdown',{});p.wait(timeout=10)
finally:
 if p.poll() is None:p.terminate();p.wait(timeout=10)
 err.close()
