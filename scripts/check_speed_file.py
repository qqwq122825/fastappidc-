"""Real EXE: one-second completion averages, bounded file metadata and native drop handler."""
from pathlib import Path
import json,os,queue,subprocess,sys,tempfile,threading,time,urllib.request
root=Path(__file__).resolve().parent.parent;exe=Path(sys.argv[1]).resolve();source=Path(sys.argv[2]).resolve();assert source.is_file()
work=Path(tempfile.mkdtemp(prefix='speed-file-',dir=root/'artifacts'));key='speed-file-fixture-'+'a'*48
p=subprocess.Popen([str(exe),'--serve'],env=dict(os.environ,NODE_HOST_TOKEN=key,NODE_DATA_DIR=str(work/'data')),stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8');q=queue.Queue();errors=[]
def consume():
 for line in p.stdout:
  if line.startswith('READY '):q.put(json.loads(line[6:]))
threading.Thread(target=consume,daemon=True).start();threading.Thread(target=lambda:errors.extend(p.stderr.readlines()),daemon=True).start();op=urllib.request.build_opener(urllib.request.ProxyHandler({}));status=1
try:
 url=q.get(timeout=30)['url']
 def call(path,body=None):
  with op.open(urllib.request.Request(url+path,data=json.dumps(body).encode() if body is not None else None,headers={'X-Node-Token':key,'Content-Type':'application/json'}),timeout=30) as response:
   b=response.read();return json.loads(b) if b else None
 native=subprocess.run([str(exe),'--data-task-contract'],capture_output=True,text=True,encoding='utf-8',timeout=30);assert native.returncode==0,(native.stdout,native.stderr);native=json.loads(native.stdout)
 prepared=call('/files/local',{'path':str(source),'prepareOnly':True});assert prepared['state']=='Ready' and prepared['rowsCommitted']==0 and prepared['preflightBytes']<=65536
 job=call('/files/'+prepared['id']+'/simulate',{'concurrency':40,'delayMs':25,'useProxyFlow':False,'validateRowFormat':False});samples=[];deadline=time.monotonic()+30
 while job['state']=='Running':
  assert time.monotonic()<deadline;time.sleep(.08);job=call('/files/'+job['id']);samples.append(job)
 assert job['state']=='Completed' and job['rowsCommitted']==6000,job
 advertised=native.get('speedFileContractVersion')==1;drag=None;windows=[]
 if advertised:
  drag_run=subprocess.run([str(exe),'--speed-file-contract','--input',str(source)],capture_output=True,text=True,encoding='utf-8',timeout=30);assert drag_run.returncode==0,(drag_run.stdout,drag_run.stderr);drag=json.loads(drag_run.stdout)
  assert drag['dropAccepted'] and drag['recoveredAfterInvalid'] and drag['prepareOnly'] and drag['wholeWindowDrop'] and drag['gridDrop'] and drag['apiBoxDrop'],drag
  assert drag['backendNetworkStarted']==False and drag['windowShown']==False and len(drag['rejections'])>=3
  assert all(v['rejected'] for v in drag['rejections'])
  last=None
  for s in samples:
   if s['state']!='Running':continue
   assert s['speedAverageSeconds']==1
   if last and s['currentSpeedSampleMs']==last['currentSpeedSampleMs']:assert s['currentRowsPerSecond']==last['currentRowsPerSecond']
   if s['currentSpeedSampleMs'] and (not windows or windows[-1]['at_ms']!=s['currentSpeedSampleMs']):
    assert s['currentSpeedWindowMs']>=1000,s
    assert abs(s['currentRowsPerSecond']-s['currentSpeedSampleRows']*1000/s['currentSpeedWindowMs'])<1e-6
    windows.append({'at_ms':s['currentSpeedSampleMs'],'window_ms':s['currentSpeedWindowMs'],'rows':s['currentSpeedSampleRows'],'rate':s['currentRowsPerSecond']})
   last=s
  assert len(windows)>=2 and job['currentRowsPerSecond']==0,windows
  assert prepared['headerEncoding']=='UTF-8' and prepared['detectedRecordFormat']=='账号----密码'
 result={'speed_file_contract':advertised,'one_second_windows':windows,'legacy_rate_samples':[{'elapsed_ms':s['elapsedMs'],'rate':s['currentRowsPerSecond']} for s in samples[::5]],'final_rate':job['currentRowsPerSecond'],'file_metadata':{k:prepared.get(k) for k in ['name','totalBytes','source','headerEncoding','detectedRecordFormat','preflightBytes','preflightRows','rowsCommitted']},'native_drop':drag,'external_requests':0,'scope':'Local synthetic file and same native drag handler via DataObject, not physical Explorer/UIPI drag; no real account checks/provider calls'}
 print(json.dumps(result,ensure_ascii=False,sort_keys=True));status=0 if advertised else 2
 call('/shutdown',{});p.wait(timeout=10)
finally:
 if p.poll() is None:p.terminate();p.wait(timeout=10)
 for line in errors:sys.stderr.write(line)
sys.exit(status)
