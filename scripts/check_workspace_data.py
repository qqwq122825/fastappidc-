"""One real EXE, non-forwarding loopback provider, synthetic input only."""
from pathlib import Path
import hashlib, http.server, json, os, queue, socketserver, sqlite3, subprocess, sys, tempfile, threading, time, urllib.request, urllib.error, urllib.parse
root=Path(__file__).resolve().parent.parent
exe=Path(sys.argv[1]).resolve()
work=Path(tempfile.mkdtemp(prefix='workspace-data-',dir=root/'artifacts'));data=work/'data'
source=work/'synthetic.txt';source.write_text(''.join(f'fixture{i}----MockOnly\n' for i in range(205)),encoding='utf-8');original=hashlib.sha256(source.read_bytes()).hexdigest()
requests=[];extra=[];errors=[];batch_count=0
class Socks(socketserver.BaseRequestHandler):
 def handle(self):
  self.request.settimeout(10);hello=b''
  while len(hello)<3:
   part=self.request.recv(3-len(hello))
   if not part:return
   hello+=part
  assert hello==b'\x05\x01\x00';self.request.sendall(b'\x05\x00')
  if self.request.recv(1024):extra.append('destination traffic')
class TCP(socketserver.ThreadingTCPServer):daemon_threads=True;allow_reuse_address=True
socks=TCP(('127.0.0.1',0),Socks);good=f'127.0.0.1:{socks.server_address[1]}'
class Provider(http.server.BaseHTTPRequestHandler):
 def do_GET(self):
  requests.append(self.path)
  # First one starts immediately; refill supplies a single batch of1000.
  count=1 if len(requests)==1 else 1000
  body=('\n'.join([good]+[f'127.0.0.2:{i+1}' for i in range(count-1)])+'\n').encode()
  self.send_response(200);self.send_header('Content-Length',str(len(body)));self.end_headers();self.wfile.write(body)
 def log_message(self,*args):pass
provider=http.server.ThreadingHTTPServer(('127.0.0.1',0),Provider)
for server in (socks,provider):threading.Thread(target=server.serve_forever,daemon=True).start()
proxy=f'http://127.0.0.1:{provider.server_address[1]}';key='workspace-data-fixture-'+'c'*48
op=urllib.request.build_opener(urllib.request.ProxyHandler({}));host=None
def launch():
 global host,url
 q=queue.Queue();host=subprocess.Popen([str(exe),'--serve'],env=dict(os.environ,NODE_HOST_TOKEN=key,NODE_DATA_DIR=str(data),HTTP_PROXY=proxy,HTTPS_PROXY=proxy,ALL_PROXY=proxy,NO_PROXY='127.0.0.1,localhost'),stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8')
 def consume():
  for line in host.stdout:
   if line.startswith('READY '):q.put(json.loads(line[6:]))
 threading.Thread(target=consume,daemon=True).start();threading.Thread(target=lambda:errors.extend(host.stderr.readlines()),daemon=True).start();url=q.get(timeout=30)['url']
def call(path,body=None):
 with op.open(urllib.request.Request(url+path,data=json.dumps(body).encode() if body is not None else None,headers={'X-Node-Token':key,'Content-Type':'application/json'}),timeout=30) as response:
  value=response.read();return json.loads(value) if value else None
def status(path,body):
 try:call(path,body);return 200
 except urllib.error.HTTPError as e:return e.code
def wait(view):
 end=time.monotonic()+30
 while view['state']=='Running':
  assert time.monotonic()<end,view;time.sleep(.03);view=call('/files/'+view['id'])
 return view
def stop():call('/shutdown',{});host.wait(timeout=10);assert host.returncode==0
try:
 launch()
 without_confirm=status('/files/clear',{'confirm':False})
 if without_confirm in (404,405):
  print(json.dumps({'contract':False,'clearEndpoint':without_confirm,'externalRequests':0}));stop();sys.exit(2)
 assert without_confirm==400
 settings={'sourceUrl':'http://usapi.udealproxy.com:7777/iplist?fixture=workspace&num=7&token=MockOnly%2BValue','proxyKind':2,'concurrency':1,'retryCount':0,'timeoutSeconds':1}
 call('/proxy-api/settings',settings);saved=call('/proxy-api/settings')
 ready=call('/files/local',{'path':str(source),'prepareOnly':True})
 # Keep a task alive across a one-second refill. No destination/credential request.
 live=call('/files/'+ready['id']+'/simulate',{'concurrency':2,'useProxyFlow':True,'delayMs':1800,'validateRowFormat':False})
 busy_clear=status('/files/clear',{'confirm':True});assert busy_clear==409
 end=time.monotonic()+12
 while len(requests)<2:
  assert time.monotonic()<end;time.sleep(.05)
 time.sleep(.15);observed=call('/files/'+live['id']);assert observed['proxyPoolTarget']==2
 paused=call('/files/'+live['id']+'/pause',{});assert paused['paused']
 time.sleep(.3);stable=call('/files/'+live['id'])['rowsCommitted'];time.sleep(.35);assert call('/files/'+live['id'])['rowsCommitted']==stable
 assert status('/files/history/'+live['id']+'/delete',{'confirm':True})==409
 assert not call('/files/'+live['id']+'/resume',{})['paused'];call('/files/'+live['id']+'/pause',{})
 # Pool target remains bounded by actual demand. Provider batch itself is1000;
 # next startup uses that batch immediately and imports1000 entries.
 call('/files/'+live['id']+'/cancel',{});terminated=wait(call('/files/'+live['id']));assert terminated['state']=='Cancelled' and not terminated['paused']
 first=wait(call('/files/'+ready['id']+'/simulate',{'concurrency':1,'delayMs':1,'validateRowFormat':False,'successPercent':20}))
 assert first['state']=='Completed' and first['rowsCommitted']==205
 result_folder=data/first['resultDirectory'];assert result_folder.parent.parent==data/'tasks' and result_folder.name.endswith('_'+first['id'])
 assert all((result_folder/name).is_file() for name in ('job.json','README.txt','rows.bin','Locked.idx'))
 assert status('/files/'+first['id']+'/simulate',{'concurrency':1,'delayMs':1,'useProxyFlow':True})==409
 assert status('/files/'+first['id']+'/simulate',{'concurrency':1,'delayMs':1})==409
 single=work/'one-row.txt';single.write_text('fixture----MockOnly\n',encoding='utf-8');single_ready=call('/files/local',{'path':str(single),'prepareOnly':True})
 batch=wait(call('/files/'+single_ready['id']+'/simulate',{'concurrency':1,'useProxyFlow':True,'delayMs':1,'validateRowFormat':False,'successPercent':100}))
 assert batch['proxyPoolTarget']==batch['proxyPoolAvailable']==1000,batch
 for address in requests:
  query=urllib.parse.parse_qs(urllib.parse.urlsplit(address).query)
  assert query['num']==['1000'] and query['token']==['MockOnly+Value'] and query['fixture']==['workspace'],query
 requests_before=len(requests)
 selected=call('/files/history/'+first['id']+'/select',{})
 page=call('/files/'+first['id']+'/rows?page=2&size=100&category=all')
 assert selected['id']==first['id'] and page['total']==205 and len(page['rows'])==100 and page['rows'][0]['lineNumber']==101
 assert call('/files/current')['id']==first['id'] and len(requests)==requests_before
 stop();launch();assert call('/files/current')['id']==first['id']
 reopened=call('/files/'+first['id']+'/rows?page=3&size=100&category=all');assert len(reopened['rows'])==5 and reopened['rows'][0]['lineNumber']==201
 assert status('/files/history/'+batch['id']+'/delete',{'confirm':False})==400
 assert call('/files/history/'+batch['id']+'/delete',{'confirm':True})['deleted']
 assert not (data/batch['resultDirectory']).exists() and call('/files/current')['id']==first['id']
 assert not any(item['id']==batch['id'] for item in call('/files/history?resultsOnly=true')['items'])
 call('/files/uploads',{'name':'partial.txt','size':20})
 assert call('/files/clear',{'confirm':True})['cleared']
 assert call('/files/current') is None and call('/files/history')['total']==0
 assert not list((data/'tasks').iterdir()) and not list((data/'file-cache').iterdir()) and call('/proxy-api/settings')==saved
 with sqlite3.connect(data/'history.sqlite') as db:
  assert db.execute('select count(*) from tasks').fetchone()[0]==0 and db.execute('select count(*) from proxy_entries').fetchone()[0]==0
  assert db.execute('pragma quick_check').fetchone()[0]=='ok'
 assert hashlib.sha256(source.read_bytes()).hexdigest()==original and not extra
 stop();launch();assert call('/files/history')['total']==0
 assert call('/files/local',{'path':str(source),'prepareOnly':True})['state']=='Ready';stop()
 native=subprocess.run([str(exe),'--history-ui-contract'],capture_output=True,text=True,encoding='utf-8',timeout=20);assert native.returncode==0,(native.stdout,native.stderr)
 ui=json.loads(native.stdout);assert ui['headerOnly'] and ui['independentPage'] and ui['viewAndDeleteButtons'] and not any(x.endswith('/select') for x in ui['calls'])
 assert ui['clearButtonMounted'] and ui['readOnly'] and ui['startDisabled'] and ui['category']==0 and ui['gridRows']==1 and ui['firstStatus']=='锁定（模拟）' and ui['locked']=='205',ui
 print(json.dumps({'contract':True,'pausePrefixStable':True,'resumeObserved':True,'terminateWhilePaused':'Cancelled','historyDeleteConfirmed':True,'historyDeleteWhileRunningHttp':409,'deletePreservedMainCurrent':True,'timeFolder':str(result_folder.relative_to(data)),'timeFolderFilesVerified':True,'revalidationHttp':409,'batchRequestSize':1000,'singleBatchImported':batch['proxyPoolTarget'],'batchRequests':requests_before,'historyRows':205,'page2FirstLine':page['rows'][0]['lineNumber'],'page3RowsAfterRestart':5,'selectDidNotRerun':True,'unconfirmedClearHttp':without_confirm,'busyClearHttp':busy_clear,'clearedHistory':0,'clearedCache':0,'clearedProxyRows':0,'settingsPreserved':True,'externalSourceSha256':original,'usableAfterClear':True,'sqliteIntegrity':'ok','nativeUi':ui,'externalRequests':0,'connectCommands':0,'work':str(work)},ensure_ascii=False,sort_keys=True))
finally:
 if host is not None and host.poll() is None:host.terminate();host.wait(timeout=10)
 for server in (provider,socks):server.shutdown();server.server_close()
 for error in errors:sys.stderr.write(error)
