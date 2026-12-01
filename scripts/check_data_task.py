"""Matched old/new/restored EXE probe for data-only UI, validation-speed gate and Start defaults."""
from pathlib import Path
import hashlib,json,os,queue,re,subprocess,sys,threading,time,urllib.request,uuid
root=Path(__file__).resolve().parent.parent;exe=Path(sys.argv[1]).resolve();source=Path(sys.argv[2]).resolve();work=root/'artifacts/data-task-fixture'/uuid.uuid4().hex;work.mkdir(parents=True);key='data-task-'+ 'a'*32
p=subprocess.Popen([str(exe),'--serve'],env=dict(os.environ,NODE_HOST_TOKEN=key,NODE_DATA_DIR=str(work/'data'),DOTNET_ROOT=str(work/'no-runtime'),DOTNET_MULTILEVEL_LOOKUP='0'),stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8');q=queue.Queue();errors=[]
def consume():
 for line in p.stdout:
  if line.startswith('READY '):q.put(json.loads(line[6:]))
threading.Thread(target=consume,daemon=True).start();threading.Thread(target=lambda:errors.extend(p.stderr.readlines()),daemon=True).start();url=q.get(timeout=30)['url'];opener=urllib.request.build_opener(urllib.request.ProxyHandler({}))
def call(path,body=None,raw=False):
 with opener.open(urllib.request.Request(url+path,data=json.dumps(body).encode() if body is not None else None,headers={'X-Node-Token':key,'Content-Type':'application/json'}),timeout=30) as r:
  b=r.read();return b if raw else json.loads(b) if b else None
def wait(job):
 deadline=time.monotonic()+30
 while time.monotonic()<deadline:
  job=call('/files/'+job['id'])
  if job['state']!='Running':assert job['state']=='Completed',job;return job
  time.sleep(.01)
 raise TimeoutError()
try:
 html=call('/',raw=True).decode('utf-8');oldMode='id="resultView"' in html;delay='id="mockDelay"' in html
 if 'id="dataTaskRoot"' not in html:
  print(json.dumps({'data_task_only':False,'source_selector':oldMode,'delay_inputs':delay,'validation_speed_gate':False,'real_upstream_requests':0},sort_keys=True));status=2
 else:
  assert not oldMode and not delay and len(re.findall(r'<table\b',html))==1
  served=work/'served.html';served.write_text(html,encoding='utf-8');ui=subprocess.run(['node',str(root/'scripts/check_data_task_ui.js'),str(served)],capture_output=True,text=True,encoding='utf-8');assert ui.returncode==0,(ui.stdout,ui.stderr)
  native=subprocess.run([str(exe),'--data-task-contract'],capture_output=True,text=True,encoding='utf-8',timeout=30);assert native.returncode==0,(native.stdout,native.stderr);view=json.loads(native.stdout)
  assert view['parseRunningSpeed']==view['readySpeed']=='—' and not view['parseAverage'] and view['activeSpeed']==('40.0' if view.get('averageSpeedContractVersion')==1 else '42.5')
  assert view['startConcurrency']==2000 and view['startUseProxy']==True and view['defaultMinDelayMs']==3000 and view['defaultMaxDelayMs']==5000 and view['visibleDelayLabels']==view['proxyDetectionLabels']==0 and not view['sourceSelectorMounted']
  assert '/proxy-api/settings' in view['startPaths'] and any(p.endswith('/simulate') for p in view['startPaths']) and '/proxy-api/test' not in view['startPaths']
  parsed=wait(call('/files/local',{'path':str(source)}));assert parsed['validationStarted']==False and parsed['rowsCommitted']==6000
  mock=wait(call('/files/'+parsed['id']+'/simulate',{'concurrency':2000,'delayMs':30,'useProxyFlow':False}));assert mock['validationStarted'] and mock['peakInFlight']==2000 and sum(mock['counts'].values())==6000
  print(json.dumps({'data_task_only':True,'source_selector':False,'delay_inputs':False,'validation_speed_gate':True,'native':view,'web':json.loads(ui.stdout),'parsed_rows':parsed['rowsCommitted'],'parsed_validation_started':parsed['validationStarted'],'mock_validation_started':mock['validationStarted'],'mock_peak':mock['peakInFlight'],'real_upstream_requests':0},sort_keys=True));status=0
 call('/shutdown',{});p.wait(timeout=10)
finally:
 if p.poll() is None:p.terminate();p.wait(timeout=10)
 for line in errors:sys.stderr.write(line)
sys.exit(status)
