"""Same synthetic input, actual EXE HTML baseline/modified/rollback. No real upstream calls."""
from pathlib import Path
import hashlib,json,os,queue,re,subprocess,sys,threading,time,urllib.request,uuid
root=Path(__file__).resolve().parent.parent;exe=Path(sys.argv[1]).resolve();source=Path(sys.argv[2]).resolve();work=root/'artifacts/single-table-fixture'/uuid.uuid4().hex;work.mkdir(parents=True);key='single-table-'+ 'a'*32
p=subprocess.Popen([str(exe),'--serve'],env=dict(os.environ,NODE_HOST_TOKEN=key,NODE_DATA_DIR=str(work/'data'),DOTNET_ROOT=str(work/'missing-runtime'),DOTNET_MULTILEVEL_LOOKUP='0'),stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8');q=queue.Queue();errors=[]
def consume():
 for line in p.stdout:
  if line.startswith('READY '):q.put(json.loads(line[6:]))
threading.Thread(target=consume,daemon=True).start();threading.Thread(target=lambda:errors.extend(p.stderr.readlines()),daemon=True).start();url=q.get(timeout=30)['url'];opener=urllib.request.build_opener(urllib.request.ProxyHandler({}))
def call(path,body=None,raw=False):
 request=urllib.request.Request(url+path,data=json.dumps(body).encode() if body is not None else None,headers={'X-Node-Token':key,'Content-Type':'application/json'})
 with opener.open(request,timeout=30) as r:
  b=r.read();return b if raw else json.loads(b) if b else None
def wait(job):
 deadline=time.monotonic()+30
 while time.monotonic()<deadline:
  job=call('/files/'+job['id'])
  if job['state']!='Running':assert job['state']=='Completed',job;return job
  time.sleep(.01)
 raise TimeoutError()
try:
 html=call('/',raw=True).decode('utf-8');tables=len(re.findall(r'<table\b',html));exports=sum(('id="'+name+'"') in html for name in ['exportButton','exportDataFile','downloadFileExport']);pagers=sum(('id="'+name+'"') in html for name in ['previousPage','dataFilePrevious'])
 if tables!=1 or exports!=1 or pagers!=1:
  print(json.dumps({'single_table':False,'tables':tables,'export_buttons':exports,'pager_sets':pagers,'real_upstream_requests':0},sort_keys=True));status=2
 else:
  parsed=wait(call('/files/local',{'path':str(source)}));mock=wait(call('/files/'+parsed['id']+'/simulate',{'concurrency':2000,'delayMs':30}));assert mock['rowsCommitted']==6000
  pages=[call('/files/'+mock['id']+'/rows?page='+str(n)+'&size=100&category=PasswordIncorrect') for n in [1,2,29]];assert [len(p['rows']) for p in pages]==[100,100,67] and all(p['total']==2867 for p in pages)
  assert pages[0]['rows'][0]['lineNumber']!=pages[1]['rows'][0]['lineNumber']
  export=call('/files/'+mock['id']+'/exports?category=PasswordIncorrect',{})
  for _ in range(300):
   export=call('/file-exports/'+export['id'])
   if export['state']!='Running':break
   time.sleep(.01)
  assert export['state']=='Completed' and export['rowsWritten']==2867
  ticket=call('/file-exports/'+export['id']+'/download-ticket',{});download=call(ticket['url'],raw=True);assert hashlib.sha256(download).hexdigest()==export['sha256']
  layout=subprocess.run([str(exe),'--layout-contract'],capture_output=True,text=True,encoding='utf-8',timeout=30);assert layout.returncode==0,(layout.stdout,layout.stderr)
  native=json.loads(layout.stdout);assert native['tables']==1 and native['exportButtons']==1 and native['previousButtons']==native['nextButtons']==1 and native['pageSize']==100
  print(json.dumps({'single_table':True,'tables':tables,'export_buttons':exports,'pager_sets':pagers,'native':native,'filtered_total':2867,'page_rows':[100,100,67],'export_rows':export['rowsWritten'],'export_sha256':export['sha256'],'real_upstream_requests':0},sort_keys=True));status=0
 call('/shutdown',{});p.wait(timeout=10)
finally:
 if p.poll() is None:p.terminate();p.wait(timeout=10)
 for line in errors:sys.stderr.write(line)
sys.exit(status)
