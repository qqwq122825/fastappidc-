"""Synthetic upload -> bounded preflight -> explicit Start -> local SOCKS5 -> 3..5s -> export."""
from pathlib import Path
import hashlib,http.server,json,os,queue,re,socketserver,subprocess,sys,tempfile,threading,time,urllib.request

root=Path(__file__).resolve().parent.parent;exe=Path(sys.argv[1]).resolve();fixture=Path(sys.argv[2]).resolve()
work=Path(tempfile.mkdtemp(prefix='start-flow-',dir=root/'artifacts'));key='start-flow-fixture-'+'a'*48
provider_calls=[];greetings=[];extra=[];errors=[]
class Socks(socketserver.BaseRequestHandler):
 def handle(self):
  self.request.settimeout(15);hello=b''
  while len(hello)<3:
   b=self.request.recv(3-len(hello))
   if not b:return
   hello+=b
  greetings.append(hello.hex());self.request.sendall(b'\x05\x00')
  while True:
   b=self.request.recv(4096)
   if not b:break
   extra.append(b.hex())
class TCP(socketserver.ThreadingTCPServer):daemon_threads=True;allow_reuse_address=True
socks=TCP(('127.0.0.1',0),Socks)
class Provider(http.server.BaseHTTPRequestHandler):
 def do_GET(self):
  provider_calls.append(self.path);body=f'127.0.0.1:{socks.server_address[1]}\r\n'.encode();self.send_response(200);self.send_header('Content-Length',str(len(body)));self.end_headers();self.wfile.write(body)
 def log_message(self,*args):pass
provider=http.server.ThreadingHTTPServer(('127.0.0.1',0),Provider)
for server in (socks,provider):threading.Thread(target=server.serve_forever,daemon=True).start()
# Honor the product's provider allowlist. Route its one HTTP request to our non-forwarding
# local HTTP proxy fixture through the normal supported environment, never change DNS/hosts.
proxy_url=f'http://127.0.0.1:{provider.server_address[1]}'
p=subprocess.Popen([str(exe),'--serve'],env=dict(os.environ,NODE_HOST_TOKEN=key,NODE_DATA_DIR=str(work/'data'),HTTP_PROXY=proxy_url,HTTPS_PROXY=proxy_url,ALL_PROXY=proxy_url,NO_PROXY='127.0.0.1,localhost'),stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8');q=queue.Queue()
def consume():
 for line in p.stdout:
  if line.startswith('READY '):q.put(json.loads(line[6:]))
threading.Thread(target=consume,daemon=True).start();threading.Thread(target=lambda:errors.extend(p.stderr.readlines()),daemon=True).start()
op=urllib.request.build_opener(urllib.request.ProxyHandler({}));status=1
try:
 url=q.get(timeout=30)['url']
 def call(path,body=None,method=None,raw=False):
  data=body if isinstance(body,bytes) else json.dumps(body).encode() if body is not None else None
  with op.open(urllib.request.Request(url+path,data=data,method=method,headers={'X-Node-Token':key,'Content-Type':'application/octet-stream' if isinstance(body,bytes) else 'application/json'}),timeout=30) as response:
   b=response.read();return b if raw else json.loads(b) if b else None
 html=call('/',raw=True).decode();js=call('/file-io.js',raw=True).decode()
 native=subprocess.run([str(exe),'--data-task-contract'],capture_output=True,text=True,encoding='utf-8',timeout=30);assert native.returncode==0,(native.stdout,native.stderr);native=json.loads(native.stdout)
 buttons=[re.search('id="'+i+'"[^>]*>([^<]+)',html).group(1) for i in ['testButton','cancelButton','refreshButton']]
 correct=buttons==['开始验证','停止任务','刷新状态'] and native.get('buttonLabels')==buttons and native.get('defaultMinDelayMs')==3000 and native.get('defaultMaxDelayMs')==5000 and 'preflightUi' in native and '/complete?prepareOnly=true' in js
 result={'start_flow':correct,'buttons':buttons,'native_buttons':native.get('buttonLabels'),'default_delay_ms':[native.get('defaultMinDelayMs'),native.get('defaultMaxDelayMs')],'native_preflight':native.get('preflightUi'),'external_requests':0}
 if not correct:status=2
 else:
  # Real existing10GiB file: bounded read only, never start its long simulation here.
  big=root/'artifacts/test-data/虚拟账号密码-10GiB.txt'
  if big.exists():
   start=time.monotonic();ready=call('/files/local',{'path':str(big),'prepareOnly':True});latency=(time.monotonic()-start)*1000
   assert ready['state']=='Ready' and ready['preflightBytes']<=1048576 and ready['rowsCommitted']==ready['totalRows']==0 and ready['sha256']=='' and not ready['validationStarted'],ready
   result['large_file']={'bytes':ready['totalBytes'],'preflight_bytes':ready['preflightBytes'],'sample_rows':ready['preflightRows'],'readiness_ms':round(latency,3),'full_scan':False,'source':str(big)}
  data=b'\n'.join(fixture.read_bytes().splitlines()[:8]);n=len(data.splitlines());assert n==8
  u=call('/files/uploads',{'name':'synthetic8.txt','size':len(data),'fingerprint':'fixture-only'})
  call('/files/uploads/'+u['id']+'?offset=0',data,'PUT');ready=call('/files/uploads/'+u['id']+'/complete?prepareOnly=true',{})
  assert ready['state']=='Ready' and ready['rowsCommitted']==0 and ready['totalRows']==0 and not ready['validationStarted'],ready
  source_url='http://usapi.udealproxy.com:7777/iplist?fixture=unchanged&num=8'
  call('/proxy-api/settings',{'sourceUrl':source_url,'proxyKind':2,'concurrency':8,'retryCount':0,'timeoutSeconds':15})
  assert not provider_calls and not greetings,'preflight/save must not pull proxy'
  start=time.monotonic();v=call('/files/'+ready['id']+'/simulate',{'concurrency':8,'useProxyFlow':True});assert v['validationStarted'];first_commit=None
  while v['state']=='Running':
   assert time.monotonic()-start<30,v
   time.sleep(.05);v=call('/files/'+v['id'])
   if v['rowsCommitted'] and first_commit is None:first_commit=time.monotonic()-start
  assert v['state']=='Completed' and v['rowsCommitted']==n and sum(v['counts'].values())==n,v
  assert 3000<=v['scheduledDelayMinMs']<=v['scheduledDelayMaxMs']<=5000 and v['mockMinDelayMs']==3000 and v['mockMaxDelayMs']==5000,v
  assert v['proxyHandshakeSucceeded']==n and v['proxyHandshakeAttempts']==n and greetings==['050100']*n and not extra,(greetings,extra,v)
  if native.get('ttlDebugHistoryContractVersion')==1:assert 1<=len(provider_calls)<=8 and all(x==source_url for x in provider_calls),provider_calls
  else:assert provider_calls==[source_url],provider_calls
  export=call('/files/'+v['id']+'/exports?category=all',{})
  while export['state']=='Running':time.sleep(.02);export=call('/file-exports/'+export['id'])
  assert export['state']=='Completed';ticket=call('/file-exports/'+export['id']+'/download-ticket',{});download=call(ticket['url'],raw=True);assert download==data
  result['ttl_refill_enabled']=native.get('ttlDebugHistoryContractVersion')==1
  result.update(upload_preflight={'state':ready['state'],'sample_rows':ready['preflightRows'],'rows_committed':ready['rowsCommitted'],'total_rows_known':False,'source_hash_not_computed':ready['sha256']==''},provider_calls=provider_calls,socks5_greetings=len(greetings),connect_commands=len(extra),result_rows=v['rowsCommitted'],category_sum=sum(v['counts'].values()),counts=v['counts'],scheduled_delay_ms=[v['scheduledDelayMinMs'],v['scheduledDelayMaxMs']],first_commit_seconds=round(first_commit,3),peak=v['peakInFlight'],export_sha256=hashlib.sha256(download).hexdigest(),same_bytes=True)
  status=0
 print(json.dumps(result,ensure_ascii=False,sort_keys=True))
 call('/shutdown',{});p.wait(timeout=10)
finally:
 if p.poll() is None:p.terminate();p.wait(timeout=10)
 provider.shutdown();socks.shutdown();provider.server_close();socks.server_close()
 for line in errors:sys.stderr.write(line)
sys.exit(status)
