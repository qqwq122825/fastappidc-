"""Matching EXE baseline/new/rollback: synthetic export, no network requests."""
from pathlib import Path
import hashlib,json,os,queue,subprocess,sys,tempfile,threading,time,urllib.request
root=Path(__file__).resolve().parent.parent;exe=Path(sys.argv[1]).resolve();work=Path(tempfile.mkdtemp(prefix='export-check-',dir=root/'artifacts'));source=work/'synthetic.txt'
lines=[f'fixture{i}@example.test'+('---' if i%2 else '----')+f'MockOnly{i}---suffix' for i in range(205)]
source.write_bytes(b'\xef\xbb\xbf'+('\n'.join(lines)).encode());original=hashlib.sha256(source.read_bytes()).hexdigest();key='history-export-fixture-'+'e'*48;errors=[];host=None
op=urllib.request.build_opener(urllib.request.ProxyHandler({}))
def launch():
 global host,url
 q=queue.Queue();host=subprocess.Popen([str(exe),'--serve'],env=dict(os.environ,NODE_HOST_TOKEN=key,NODE_DATA_DIR=str(work/'data')),stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8')
 def consume():
  for line in host.stdout:
   if line.startswith('READY '):q.put(json.loads(line[6:]))
 threading.Thread(target=consume,daemon=True).start();threading.Thread(target=lambda:errors.extend(host.stderr.readlines()),daemon=True).start();url=q.get(timeout=30)['url']
def call(path,body=None,raw=False):
 with op.open(urllib.request.Request(url+path,data=json.dumps(body).encode() if body is not None else None,headers={'X-Node-Token':key,'Content-Type':'application/json'}),timeout=30) as response:
  value=response.read();return value if raw else json.loads(value) if value else None
def wait(path,view):
 end=time.monotonic()+30
 while view['state']=='Running':
  assert time.monotonic()<end;time.sleep(.02);view=call(path+view['id'])
 assert view['state']=='Completed',view;return view
def stop():call('/shutdown',{});host.wait(timeout=10);assert host.returncode==0
try:
 launch();ready=call('/files/local',{'path':str(source),'prepareOnly':True});job=wait('/files/',call('/files/'+ready['id']+'/simulate',{'concurrency':4,'delayMs':1,'successPercent':20,'validateRowFormat':False}));stop();launch()
 assert any(x['id']==job['id'] for x in call('/files/history?resultsOnly=true')['items'])
 export=wait('/file-exports/',call('/files/'+job['id']+'/exports?category=all&format=accountPassword',{}))
 ticket=call('/file-exports/'+export['id']+'/download-ticket',{});output=call(ticket['url'],raw=True)
 expected=''.join(f'fixture{i}@example.test----MockOnly{i}---suffix\r\n' for i in range(205)).encode()
 normalized=output==expected and export.get('format')=='accountPassword'
 selected='PasswordCorrect';chosen=[]
 page=1
 while True:
  rows=call('/files/'+job['id']+f'/rows?category={selected}&page={page}&size=100');chosen.extend(row['lineNumber']-1 for row in rows['rows'])
  if page*100>=rows['total']:break
  page+=1
 filtered=wait('/file-exports/',call('/files/'+job['id']+f'/exports?category={selected}&format=accountPassword',{}));ticket=call('/file-exports/'+filtered['id']+'/download-ticket',{});subset=call(ticket['url'],raw=True)
 subset_expected=''.join(f'fixture{i}@example.test----MockOnly{i}---suffix\r\n' for i in chosen).encode()
 assert hashlib.sha256(source.read_bytes()).hexdigest()==original
 native=subprocess.run([str(exe),'--history-ui-contract'],capture_output=True,text=True,encoding='utf-8',timeout=20);assert native.returncode==0;ui=json.loads(native.stdout)
 passed=normalized and subset==subset_expected and ui.get('exportInTopToolbar') is True and ui.get('exportButtonText')=='导出TXT'
 (work/'all-账号密码.txt').write_bytes(output);(work/'filtered-账号密码.txt').write_bytes(subset)
 result={'contract':passed,'normalizedAccountPasswordTxt':normalized,'allRows':len(output.splitlines()),'filteredRows':len(chosen),'filterExact':subset==subset_expected,'originalSourceSha256':original,'outputSha256':hashlib.sha256(output).hexdigest(),'outputBytes':len(output),'historyAfterRestart':True,'nativeTopExport':ui.get('exportInTopToolbar',False),'exportFormat':export.get('format','original'),'filename':export['name'],'sampleSyntheticLines':output.decode('utf-8-sig').splitlines()[:2],'externalRequests':0,'work':str(work)}
 stop();print(json.dumps(result,ensure_ascii=False,sort_keys=True))
finally:
 if host is not None and host.poll() is None:host.terminate();host.wait(timeout=10)
 for error in errors:sys.stderr.write(error)
sys.exit(0 if passed else 2)
