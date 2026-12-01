"""Packaged EXE: real SQLite, debug opt-in,1s refill/failed eviction, restart history.
All accounts are synthetic. Provider is a non-forwarding loopback HTTP proxy fixture.
"""
from pathlib import Path
import hashlib,http.server,json,os,queue,socket,socketserver,sqlite3,subprocess,sys,tempfile,threading,time,urllib.request,urllib.error
root=Path(__file__).resolve().parent.parent;exe=Path(sys.argv[1]).resolve();fixture=Path(sys.argv[2]).resolve();assert fixture.is_file()
work=Path(tempfile.mkdtemp(prefix='ttl-debug-history-',dir=root/'artifacts'));data_root=work/'data';key='ttl-debug-history-fixture-'+'a'*48
requests=[];greetings=[];extra=[];errors=[];host=None
class Socks(socketserver.BaseRequestHandler):
 def handle(self):
  self.request.settimeout(10);hello=b''
  while len(hello)<3:
   part=self.request.recv(3-len(hello))
   if not part:return
   hello+=part
  greetings.append(hello.hex());self.request.sendall(b'\x05\x00')
  while True:
   value=self.request.recv(1024)
   if not value:return
   extra.append(value.hex())
class TCP(socketserver.ThreadingTCPServer):daemon_threads=True;allow_reuse_address=True
socks=TCP(('127.0.0.1',0),Socks);reserved=socket.socket();reserved.bind(('127.0.0.1',0));bad_port=reserved.getsockname()[1];reserved.close()
class Provider(http.server.BaseHTTPRequestHandler):
 def do_GET(self):
  requests.append({'url':self.path,'at':time.monotonic()});port=bad_port if len(requests)==1 else socks.server_address[1];body=f'127.0.0.1:{port}\r\n'.encode();self.send_response(200);self.send_header('Content-Length',str(len(body)));self.end_headers();self.wfile.write(body)
 def log_message(self,*args):pass
provider=http.server.ThreadingHTTPServer(('127.0.0.1',0),Provider)
for server in [socks,provider]:threading.Thread(target=server.serve_forever,daemon=True).start()
op=urllib.request.build_opener(urllib.request.ProxyHandler({}));proxy=f'http://127.0.0.1:{provider.server_address[1]}'
def launch():
 global host,url
 q=queue.Queue();host=subprocess.Popen([str(exe),'--serve'],env=dict(os.environ,NODE_HOST_TOKEN=key,NODE_DATA_DIR=str(data_root),HTTP_PROXY=proxy,HTTPS_PROXY=proxy,ALL_PROXY=proxy,NO_PROXY='127.0.0.1,localhost'),stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8')
 def consume():
  for line in host.stdout:
   if line.startswith('READY '):q.put(json.loads(line[6:]))
 threading.Thread(target=consume,daemon=True).start();threading.Thread(target=lambda:errors.extend(host.stderr.readlines()),daemon=True).start();url=q.get(timeout=30)['url']
def call(path,body=None,raw=False):
 with op.open(urllib.request.Request(url+path,data=json.dumps(body).encode() if body is not None else None,headers={'X-Node-Token':key,'Content-Type':'application/json'}),timeout=30) as response:
  value=response.read();return value if raw else json.loads(value) if value else None
def wait(job):
 deadline=time.monotonic()+30
 while job['state']=='Running':
  assert time.monotonic()<deadline,job;time.sleep(.03);job=call('/files/'+job['id'])
 assert job['state']=='Completed',job
 return job
def shutdown():
 call('/shutdown',{});host.wait(timeout=10);assert host.returncode==0
status=1
try:
 launch();native_run=subprocess.run([str(exe),'--data-task-contract'],capture_output=True,text=True,encoding='utf-8',timeout=30);assert native_run.returncode==0,(native_run.stdout,native_run.stderr);native=json.loads(native_run.stdout);advertised=native.get('ttlDebugHistoryContractVersion')==1
 try:history=call('/files/history?offset=0&limit=50');history_http=200
 except urllib.error.HTTPError as error:history_http=error.code;history=None
 result={'ttl_debug_history_contract':advertised,'history_http':history_http,'sqlite_file_created':(data_root/'history.sqlite').is_file(),'external_requests':0,'scope':'Own loopback HTTP provider/SOCKS fixture, synthetic4 rows, no CONNECT/Google/account target. TTL60 expiry checked separately by fake monotonic clock unit, not a60s live supplier run.'}
 if not advertised:status=2;shutdown()
 else:
  assert history_http==200 and result['sqlite_file_created']
  assert native['defaultDebug']==False and native['ttlSeconds']==60 and native['refillSeconds']==1 and native['historyButtonMounted'] and not native['proxySwitchMounted']
  html=call('/',raw=True).decode();assert 'id="historySelect"' in html and 'id="debugMode" type="checkbox">' in html
  assert (data_root/'history.sqlite').read_bytes().startswith(b'SQLite format 3\0')
  source=work/'synthetic4.txt';source.write_bytes(b'\n'.join(fixture.read_bytes().splitlines()[:4]));original=hashlib.sha256(source.read_bytes()).hexdigest()
  ready=call('/files/local',{'path':str(source),'prepareOnly':True});normal=wait(call('/files/'+ready['id']+'/simulate',{'concurrency':2,'delayMs':1,'validateRowFormat':False}));assert normal['debugMode']==False and normal['debugAttemptsWritten']==0
  assert call('/files/'+normal['id']+'/debug-attempts')['total']==0 and not list(data_root.rglob('attempts.jsonl'))
  source_url='http://usapi.udealproxy.com:7777/iplist?fixture=ttl-debug&num=1000'
  call('/proxy-api/settings',{'sourceUrl':source_url,'proxyKind':2,'concurrency':2,'retryCount':1,'timeoutSeconds':2})
  debug=wait(call('/files/'+ready['id']+'/simulate',{'concurrency':2,'delayMs':20,'useProxyFlow':True,'debugMode':True,'successPercent':100,'validateRowFormat':False}));assert debug['rowsCommitted']==debug['counts']['PasswordCorrect']==4 and debug['proxyPoolEvicted']==1,debug
  assert len(requests)>=2 and all(x['url']==source_url for x in requests),requests
  gaps=[b['at']-a['at'] for a,b in zip(requests,requests[1:])];assert all(gap>=.9 for gap in gaps),gaps;request_count=len(requests)
  assert greetings==['050100']*4 and not extra,(greetings,extra)
  traces=call('/files/'+debug['id']+'/debug-attempts?offset=0&limit=100');assert traces['total']==debug['debugAttemptsWritten']>8
  assert any(x['willRetry'] and x['stage'] in ['TCPConnect','SOCKS5Handshake'] and (x['outcome'].startswith('Socket:') or x['outcome'] in ['Timeout','SOCKS5/IO']) for x in traces['items'])
  assert any(x['stage']=='ProxyExtraction' for x in traces['items']) and any(x['attempt']==2 and x['outcome']=='Connected' for x in traces['items'])
  assert len(call('/files/'+debug['id']+'/debug-attempts?offset=2&limit=2')['items'])==2
  page=call('/files/'+debug['id']+'/rows?page=1&size=100&category=all');assert all(x['proxyAddress']==f'127.0.0.1:{socks.server_address[1]}' for x in page['rows'])
  history=call('/files/history?offset=0&limit=1');assert history['total']>=3 and len(history['items'])==1
  shutdown();launch();reopened=call('/files/history?offset=0&limit=50');assert any(x['id']==debug['id'] and x['rowsCommitted']==4 and x['debugMode'] for x in reopened['items'])
  selected=call('/files/history/'+normal['id']+'/select',{});assert selected['id']==normal['id'] and selected['state']=='Completed' and call('/files/current')['id']==normal['id']
  assert call('/files/'+debug['id']+'/debug-attempts')['total']==traces['total'] and len(requests)==request_count
  with sqlite3.connect(data_root/'history.sqlite') as db:
   assert db.execute('PRAGMA quick_check').fetchone()[0]=='ok';schema=db.execute('PRAGMA user_version').fetchone()[0];task_count=db.execute('SELECT count(*) FROM tasks').fetchone()[0];proxy_count=db.execute('SELECT count(*) FROM proxy_entries').fetchone()[0]
   assert db.execute("SELECT count(*) FROM tasks WHERE instr(view_json,'MockOnly')>0").fetchone()[0]==0
  assert hashlib.sha256(source.read_bytes()).hexdigest()==original
  result.update(default_debug=False,ttl_seconds=60,refill_seconds=1,native_history=True,normal_trace_count=0,debug_trace_count=traces['total'],retry_cause_retained=True,failed_entry_evicted=debug['proxyPoolEvicted'],refill_requests=request_count,refill_gap_seconds=[round(gap,3) for gap in gaps],single_original_num=1000,successful_socks_greetings=4,connect_commands=0,history_total=task_count,history_reopened=True,history_selection_no_rerun=True,sqlite_schema=schema,sqlite_integrity='ok',sqlite_proxy_entries=proxy_count,source_sha256=original,db_path=str(data_root/'history.sqlite'),debug_log=str(next((data_root/debug['resultDirectory']).glob('attempts.jsonl'))),final_average=debug['rowsPerSecond'],attempt_sample=traces['items'][:6]);status=0;shutdown()
 print(json.dumps(result,ensure_ascii=False,sort_keys=True))
finally:
 if host is not None and host.poll() is None:host.terminate();host.wait(timeout=10)
 provider.shutdown();socks.shutdown();provider.server_close();socks.server_close()
 for line in errors:sys.stderr.write(line)
sys.exit(status)
