"""Finite current-build 10GiB-source benchmark, NEVER full-file simulation/authentication."""
from pathlib import Path
import argparse,asyncio,hashlib,http.server,json,os,queue,shutil,statistics,struct,subprocess,threading,time,urllib.request,uuid
root=Path(__file__).resolve().parent.parent
ap=argparse.ArgumentParser();ap.add_argument('--exe',required=True);ap.add_argument('--source',required=True);ap.add_argument('--seconds',type=int,default=90);ap.add_argument('--mode',choices=['local','socks'],required=True);args=ap.parse_args()
assert args.seconds>=30
source=Path(args.source).resolve();meta=json.loads((source.parent/'DATASET.json').read_text(encoding='utf-8'));assert source.stat().st_size==meta['bytes']==10*1024**3
work=root/'artifacts/stream-performance'/(args.mode+'-'+uuid.uuid4().hex);work.mkdir(parents=True);standalone=work/'standalone';standalone.mkdir();exe=standalone/'NodeController.exe';shutil.copyfile(args.exe,exe)
with exe.open('rb') as f:exe_sha=hashlib.file_digest(f,'sha256').hexdigest()
fixture={'greetings':0,'extra_bytes':0,'active':0,'peak':0,'errors':0};provider_calls=[];loop=asyncio.new_event_loop();ready_queue=queue.Queue();writers=set()
async def client(reader,writer):
 writers.add(writer);fixture['active']+=1;fixture['peak']=max(fixture['peak'],fixture['active'])
 try:
  hello=await asyncio.wait_for(reader.readexactly(3),15)
  if hello!=b'\x05\x01\x00':fixture['extra_bytes']+=len(hello);return
  fixture['greetings']+=1;writer.write(b'\x05\x00');await writer.drain()
  while b:=await reader.read(4096):fixture['extra_bytes']+=len(b)
 except (ConnectionError,asyncio.IncompleteReadError,asyncio.TimeoutError):fixture['errors']+=1
 finally:
  fixture['active']-=1;writers.discard(writer);writer.close()
  try:await writer.wait_closed()
  except ConnectionError:pass
def fixture_thread():
 asyncio.set_event_loop(loop)
 async def setup():
  servers=[await asyncio.start_server(client,'127.0.0.1',0,backlog=8192) for _ in range(20)];ready_queue.put(servers)
 loop.run_until_complete(setup());loop.run_forever()
thread=threading.Thread(target=fixture_thread,daemon=True);thread.start();servers=ready_queue.get(timeout=10);ports=[s.sockets[0].getsockname()[1] for s in servers]
class Provider(http.server.BaseHTTPRequestHandler):
 def do_GET(self):
  provider_calls.append(self.path);body=('\n'.join(f'127.0.0.1:{port}' for port in ports)+'\n').encode();self.send_response(200);self.send_header('Content-Length',str(len(body)));self.end_headers();self.wfile.write(body)
 def log_message(self,*args):pass
provider=http.server.ThreadingHTTPServer(('127.0.0.1',0),Provider);threading.Thread(target=provider.serve_forever,daemon=True).start()
key='perf-fixture-'+'e'*48;env=dict(os.environ,NODE_HOST_TOKEN=key,NODE_DATA_DIR=str(work/'data'),DOTNET_ROOT=str(work/'no-runtime'),DOTNET_MULTILEVEL_LOOKUP='0')
if args.mode=='socks':env.update(HTTP_PROXY=f'http://127.0.0.1:{provider.server_address[1]}',HTTPS_PROXY=f'http://127.0.0.1:{provider.server_address[1]}',ALL_PROXY=f'http://127.0.0.1:{provider.server_address[1]}',NO_PROXY='127.0.0.1,localhost')
err=(work/'host.stderr.txt').open('w');p=subprocess.Popen([str(exe),'--serve'],env=env,stdout=subprocess.PIPE,stderr=err,text=True,encoding='utf-8');q=queue.Queue()
def consume():
 with (work/'host.stdout.txt').open('w',encoding='utf-8') as log:
  for line in p.stdout:
   log.write(line);log.flush()
   if line.startswith('READY '):q.put(json.loads(line[6:]))
threading.Thread(target=consume,daemon=True).start();op=urllib.request.build_opener(urllib.request.ProxyHandler({}))
def outcome(row):
 v=row^20261201;mask=(1<<64)-1
 for _ in range(32):v=(v+0x9e3779b97f4a7c15)&mask;v=((v^(v>>30))*0xbf58476d1ce4e5b9)&mask;v=((v^(v>>27))*0x94d049bb133111eb)&mask;v^=v>>31
 roll=v%100
 if roll<20:return 4
 rest=(roll-20)*100//80
 return 5 if rest<60 else 6 if rest<70 else 7 if rest<80 else 8 if rest<88 else 9 if rest<94 else 10 if rest<97 else 11
try:
 url=q.get(timeout=30)['url']
 def call(path,body=None):
  with op.open(urllib.request.Request(url+path,data=json.dumps(body).encode() if body is not None else None,headers={'X-Node-Token':key,'Content-Type':'application/json'}),timeout=60) as response:
   b=response.read();return json.loads(b) if b else None
 start=time.monotonic();prepared=call('/files/local',{'path':str(source),'prepareOnly':True});prepare_ms=(time.monotonic()-start)*1000
 assert prepared['state']=='Ready' and prepared['preflightBytes']<=1048576 and prepared['totalRows']==prepared['rowsCommitted']==0 and not prepared['sha256']
 if args.mode=='socks':call('/proxy-api/settings',{'sourceUrl':'http://usapi.udealproxy.com:7777/iplist?fixture=performance&num=20','proxyKind':2,'concurrency':2000,'retryCount':0,'timeoutSeconds':15})
 assert not provider_calls and not fixture['greetings']
 job=call('/files/'+prepared['id']+'/simulate',{'concurrency':2000,'useProxyFlow':args.mode=='socks','validateRowFormat':False});samples=[];pages=[];start=time.monotonic()
 owner=hashlib.sha256(b'self').hexdigest().upper();folder=work/'data/file-cache'/owner/job['id'];assert folder.is_dir()
 with (work/'samples.jsonl').open('w',encoding='utf-8') as log:
  while time.monotonic()-start<args.seconds:
   job=call('/files/'+job['id']);assert job['state']=='Running';sample=dict(job)
   if job['rowsCommitted']>0:
    live_size=(folder/'rows.bin').stat().st_size;assert live_size>=job['rowsCommitted']*32;sample['observed_rows_file_bytes']=live_size
    begin=time.monotonic();page=call('/files/'+job['id']+'/rows?page=2&size=100&category=all');pages.append({'query_ms':page['queryMs'],'http_ms':(time.monotonic()-begin)*1000,'rows':len(page['rows'])})
   samples.append(sample);log.write(json.dumps(sample)+'\n');log.flush()
   if len(samples)%10==0:print(json.dumps({'mode':args.mode,**{k:job[k] for k in ['rowsCommitted','inFlight','peakInFlight','cpuAveragePercent','workingSetBytes','proxyHandshakeAttempts','proxyHandshakeSucceeded']}},ensure_ascii=False),flush=True)
   time.sleep(1)
 call('/files/'+job['id']+'/cancel',{});deadline=time.monotonic()+30
 while time.monotonic()<deadline:
  job=call('/files/'+job['id'])
  if job['state']!='Running':break
  time.sleep(.05)
 assert job['state']=='Cancelled' and job['peakInFlight']==2000 and job['inFlight']==0 and job['rowsCommitted']>1000,job
 assert job['scheduledDelayMinMs']>=3000 and job['scheduledDelayMaxMs']<=5000 and job['reorderPeak']<=4000
 names=['Parsed','Empty','InvalidUtf8','TooLong','PasswordCorrect','PasswordIncorrect','NotActivated','Locked','TwoFactor','NotExists','Timeout','Other'];counts=dict.fromkeys(names,0);expected=hashlib.sha256();wrong_rows=0;failed_prefix=0
 with (folder/'rows.bin').open('rb') as records,source.open('rb') as src:
  for row in range(1,job['rowsCommitted']+1):
   offset,length,span,status,reason=struct.unpack('<qqqBB6x',records.read(32));assert (offset,length,span)==((row-1)*1024,1023,1024)
   want=outcome(row)
   if status==10 and reason in (1,2):failed_prefix+=1
   if status!=want:assert args.mode=='socks' and status==10 and reason in (1,2)
   counts[names[status]]+=1;data=src.read(1024);assert data.endswith(b'\n') and b'---XMockPwd' in data
   if status==5:expected.update(data);wrong_rows+=1
  assert records.read()==b''
 assert counts==job['counts'] and sum(counts.values())==job['rowsCommitted']
 index_bytes=sum((folder/(name+'.idx')).stat().st_size for name in names)+(folder/'rows.bin').stat().st_size;assert index_bytes==job['rowsCommitted']*40
 begin=time.monotonic();export=call('/files/'+job['id']+'/exports?category=PasswordIncorrect',{})
 while export['state']=='Running':time.sleep(.05);export=call('/file-exports/'+export['id'])
 assert export['state']=='Completed' and export['rowsWritten']==wrong_rows and export['sha256']==expected.hexdigest();generation_wall=time.monotonic()-begin
 ticket=call('/file-exports/'+export['id']+'/download-ticket',{});got=hashlib.sha256();download=work/'incorrect.txt';begin=time.monotonic()
 with op.open(url+ticket['url'],timeout=60) as response,download.open('wb') as out:
  while b:=response.read(65536):out.write(b);got.update(b)
 download_seconds=time.monotonic()-begin;assert got.hexdigest()==expected.hexdigest()
 ticket=call('/file-exports/'+export['id']+'/download-ticket',{})
 with op.open(urllib.request.Request(url+ticket['url'],headers={'Range':'bytes=1024-2047'}),timeout=10) as response:
  with download.open('rb') as f:f.seek(1024);assert response.status==206 and response.read()==f.read(1024)
 if args.mode=='socks':assert len(provider_calls)==1 and fixture['extra_bytes']==0 and job['proxyHandshakeSucceeded']>0
 else:assert not provider_calls and not fixture['greetings'] and not job['proxyHandshakeAttempts']
 steady=[s for s in samples if s['elapsedMs']>=15000];rate=(steady[-1]['rowsCommitted']-steady[0]['rowsCommitted'])/((steady[-1]['elapsedMs']-steady[0]['elapsedMs'])/1000)
 def percentile(values,p):return sorted(values)[min(len(values)-1,int((len(values)-1)*p))]
 report={'mode':args.mode,'exe':str(Path(args.exe).resolve()),'exe_sha256':exe_sha,'source':str(source),'source_bytes':source.stat().st_size,'source_full_sha':'historical dataset metadata, not rehashed for bounded preflight','preflight':{'milliseconds':prepare_ms,'bytes':prepared['preflightBytes'],'checked_nonempty_rows':prepared['preflightRows'],'full_scan':False},'window_seconds':args.seconds,'concurrency':2000,'delay_ms':[3000,5000],'simulation':job,'steady_rows_per_second':rate,'ideal_wait_only_rows_per_second':500,'cpu_average_percent_all_logical_cores':job['cpuAveragePercent'],'logical_cores':job['processorCount'],'peak_working_set_mib':job['peakWorkingSetBytes']/1048576,'peak_managed_mib':job['peakManagedBytes']/1048576,'working_set_first15s_mib':statistics.median(s['workingSetBytes'] for s in steady[:15])/1048576,'working_set_last15s_mib':statistics.median(s['workingSetBytes'] for s in steady[-15:])/1048576,'os_threads':job['processThreads'],'disk_index_bytes':index_bytes,'index_bytes_per_committed_row':40,'all_committed_row_metadata_independently_verified':True,'proxy_failure_prefix_rows':failed_prefix,'proxy_fixture':fixture,'provider_calls':provider_calls,'page100':{'samples':len(pages),'backend_p50_ms':percentile([x['query_ms'] for x in pages],.5),'backend_p95_ms':percentile([x['query_ms'] for x in pages],.95),'http_p95_ms':percentile([x['http_ms'] for x in pages],.95)},'wrong_export':export,'export_generation_wall_seconds':generation_wall,'export_download_seconds':download_seconds,'export_download':str(download),'export_sha256':got.hexdigest(),'range_status':206,'external_provider_or_account_requests':0,'scope':'Current EXE finite90s window using existing10GiB source. Not full-file3..5s completion; synthetic no-auth SOCKS5 greetings only, no CONNECT/Google/real account checks. Local hot-prefix exports, not cold sustained disk benchmark.'}
 (work/'RESULT.json').write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf-8');(root/'artifacts'/('PERFORMANCE_'+args.mode.upper()+'.json')).write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf-8');print('RESULT='+str(work/'RESULT.json'),flush=True);print(json.dumps(report,ensure_ascii=False),flush=True)
 call('/shutdown',{});p.wait(timeout=10)
finally:
 if p.poll() is None:p.terminate();p.wait(timeout=10)
 err.close();provider.shutdown();provider.server_close()
 async def cleanup():
  for server in servers:server.close()
  for writer in list(writers):writer.close()
  await asyncio.gather(*(server.wait_closed() for server in servers));await asyncio.sleep(.1)
 asyncio.run_coroutine_threadsafe(cleanup(),loop).result(timeout=10);loop.call_soon_threadsafe(loop.stop);thread.join(timeout=10)
