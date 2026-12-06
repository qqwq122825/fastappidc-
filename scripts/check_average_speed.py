"""Packaged native/HTML renderers and live cumulative average; synthetic loopback only."""
from pathlib import Path
import hashlib,json,os,queue,subprocess,sys,tempfile,threading,time,urllib.request
root=Path(__file__).resolve().parent.parent;exe=Path(sys.argv[1]).resolve();source=Path(sys.argv[2]).resolve();assert source.is_file()
work=Path(tempfile.mkdtemp(prefix='average-speed-',dir=root/'artifacts'));key='average-speed-fixture-'+'a'*48
p=subprocess.Popen([str(exe),'--serve'],env=dict(os.environ,NODE_HOST_TOKEN=key,NODE_DATA_DIR=str(work/'data')),stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8');q=queue.Queue();errors=[]
def consume():
 for line in p.stdout:
  if line.startswith('READY '):q.put(json.loads(line[6:]))
threading.Thread(target=consume,daemon=True).start();threading.Thread(target=lambda:errors.extend(p.stderr.readlines()),daemon=True).start();op=urllib.request.build_opener(urllib.request.ProxyHandler({}));status=1
try:
 url=q.get(timeout=30)['url']
 def call(path,body=None,raw=False):
  with op.open(urllib.request.Request(url+path,data=json.dumps(body).encode() if body is not None else None,headers={'X-Node-Token':key,'Content-Type':'application/json'}),timeout=30) as response:
   b=response.read();return b.decode() if raw else json.loads(b) if b else None
 native_run=subprocess.run([str(exe),'--data-task-contract'],capture_output=True,text=True,encoding='utf-8',timeout=30);assert native_run.returncode==0,(native_run.stdout,native_run.stderr);native=json.loads(native_run.stdout)
 html=work/'served.html';html.write_text(call('/',raw=True),encoding='utf-8');web_run=subprocess.run(['node',str(root/'scripts/check_average_speed_ui.js'),str(html)],capture_output=True,text=True,encoding='utf-8',timeout=30);assert web_run.returncode in (0,2),(web_run.stdout,web_run.stderr);web=json.loads(web_run.stdout)
 advertised=native.get('averageSpeedContractVersion')==1
 if advertised:
  assert [x['value'] for x in native['averageSpeedPhases']]==web['expected'],native
  assert native['activeSpeed']=='40.0' and web['average_speed_contract']
 ready=call('/files/local',{'path':str(source),'prepareOnly':True});assert ready['state']=='Ready' and ready['rowsCommitted']==0
 job=call('/files/'+ready['id']+'/simulate',{'concurrency':40,'delayMs':25,'useProxyFlow':False,'validateRowFormat':False});samples=[];deadline=time.monotonic()+35
 while job['state']=='Running':
  assert time.monotonic()<deadline;time.sleep(.08);job=call('/files/'+job['id'])
  if job['elapsedMs']>1 and job['rowsCommitted']:
   elapsed=job['elapsedMs'];rows=job['rowsCommitted'];expected=rows*1000/elapsed
   assert abs(job['rowsPerSecond']-expected)<=rows*1000/(elapsed*(elapsed-1))+1e-6,job
   samples.append({k:job[k] for k in ['state','elapsedMs','rowsCommitted','rowsPerSecond','currentRowsPerSecond']})
 assert job['state']=='Completed' and job['rowsCommitted']==6000 and len(samples)>5
 time.sleep(.12);after=call('/files/'+job['id']);assert after['elapsedMs']==job['elapsedMs'] and after['rowsPerSecond']==job['rowsPerSecond']>0
 result={'average_speed_contract':advertised and web['average_speed_contract'],'native_active_speed':native['activeSpeed'],'native_phases':native.get('averageSpeedPhases'),'web':web,'live_samples':samples[::max(1,len(samples)//8)],'terminal_average':job['rowsPerSecond'],'terminal_current_rate':job['currentRowsPerSecond'],'terminal_average_frozen':True,'exe_sha256':hashlib.file_digest(exe.open('rb'),'sha256').hexdigest(),'external_requests':0,'scope':'6000 synthetic rows,40slots25ms finite math fixture; no provider/Google/account calls; not a 2000-slot network performance run'}
 print(json.dumps(result,ensure_ascii=False,sort_keys=True));status=0 if result['average_speed_contract'] else 2;call('/shutdown',{});p.wait(timeout=10)
finally:
 if p.poll() is None:p.terminate();p.wait(timeout=10)
 for line in errors:sys.stderr.write(line)
sys.exit(status)
