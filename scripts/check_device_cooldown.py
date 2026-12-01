"""Finite real-time cooldown probe, synthetic accounts, no external requests."""
from pathlib import Path
from datetime import datetime
import json,os,queue,subprocess,sys,tempfile,threading,time,urllib.request,urllib.error
root=Path(__file__).resolve().parent.parent;exe=Path(sys.argv[1]).resolve()
work=Path(tempfile.mkdtemp(prefix='device-cooldown-',dir=root/'artifacts'));token='cooldown-fixture-'+'c'*48
host=subprocess.Popen([str(exe),'--serve'],env=dict(os.environ,NODE_HOST_TOKEN=token,NODE_DATA_DIR=str(work/'data')),stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8')
ready=queue.Queue();errors=[]
def output():
 for line in host.stdout:
  if line.startswith('READY '):ready.put(json.loads(line[6:]))
def stderr():errors.extend(host.stderr.readlines())
threading.Thread(target=output,daemon=True).start();threading.Thread(target=stderr,daemon=True).start()
op=urllib.request.build_opener(urllib.request.ProxyHandler({}))
def call(path,body=None):
 with op.open(urllib.request.Request(url+path,data=None if body is None else json.dumps(body).encode(),headers={'X-Node-Token':token,'Content-Type':'application/json'}),timeout=20) as response:
  b=response.read();return json.loads(b) if b else None
def source(name,rows):
 p=work/(name+'.txt');p.write_text('fixture----MockOnly\n'*rows,encoding='utf-8');return call('/files/local',{'path':str(p),'prepareOnly':True})
def start(prepared,seconds=None):
 options={'useDevicePool':True,'deviceMaxUses':15,'concurrency':1,'delayMs':1,'successPercent':100,'validateRowFormat':False,'debugMode':True}
 if seconds is not None:options['deviceCooldownSeconds']=seconds
 return call('/files/'+prepared['id']+'/simulate',options)
def wait(job,predicate=lambda v:v['state']!='Running'):
 end=time.monotonic()+20
 while True:
  v=call('/files/'+job['id'])
  if predicate(v):return v
  assert time.monotonic()<end,v
  time.sleep(.01)
try:
 url=ready.get(timeout=30)['url'];done=wait(start(source('two-rows',2)));assert done['state']=='Completed'
 traces=[json.loads(line) for line in (work/'data'/done['resultDirectory']/'attempts.jsonl').read_text(encoding='utf-8').splitlines()];finished=[datetime.fromisoformat(t['utc'].replace('Z','+00:00')) for t in traces if t['stage']=='MockResult'];assert len(finished)==2,traces
 gap=(finished[1]-finished[0]).total_seconds()*1000
 rows=call('/files/'+done['id']+'/rows?page=1&size=100&category=all')['rows'];assert rows[0]['deviceId']==rows[1]['deviceId'] and [r['deviceUsed'] for r in rows]==[1,2]
 result={'deviceCooldownMs':done.get('deviceCooldownMs',0),'sameDeviceCompletionGapMs':gap,'sameDeviceUsage':[1,2],'externalRequests':0,'work':str(work)}
 passed=result['deviceCooldownMs']==3000 and gap>=2990
 if passed:
  cancelled=start(source('cancel-while-cooling',3));first=wait(cancelled,lambda v:v['deviceUsesStarted']>=1);assert first['deviceUsesStarted']==1,first
  stop=time.monotonic();call('/files/'+cancelled['id']+'/cancel',{});ended=wait(cancelled);stop_ms=(time.monotonic()-stop)*1000
  assert ended['state']=='Cancelled' and ended['deviceUsesStarted']==1 and ended['deviceLeased']==0 and ended['deviceIdle']==1 and stop_ms<1500,ended
  prepared=source('next-task',1);stamp=time.monotonic();next_done=wait(start(prepared));next_ms=(time.monotonic()-stamp)*1000
  next_row=call('/files/'+next_done['id']+'/rows?page=1&size=100&category=all')['rows'][0]
  assert next_ms<1500 and next_done['devicesRegistered']==0 and next_row['deviceUsed']==4,(next_ms,next_done,next_row)
  result.update(cancelDuringCooldownMs=stop_ms,cancelConsumesNoNextAccount=True,nextTaskMs=next_ms,nextTaskUsage=next_row['deviceUsed'],stopClearsCooldownButPreservesUses=True)
  configured={}
  for seconds in [0,1]:
   configured_done=wait(start(source('configured-'+str(seconds),2),seconds))
   configured_trace=[json.loads(line) for line in (work/'data'/configured_done['resultDirectory']/'attempts.jsonl').read_text(encoding='utf-8').splitlines()]
   events=[datetime.fromisoformat(t['utc'].replace('Z','+00:00')) for t in configured_trace if t['stage']=='MockResult'];interval=(events[1]-events[0]).total_seconds()*1000
   assert configured_done['deviceCooldownMs']==seconds*1000 and (interval>=990 if seconds else interval<1500),(seconds,interval,configured_done)
   configured[str(seconds)]={'metadataMs':configured_done['deviceCooldownMs'],'sameDeviceGapMs':interval}
  invalid_source=source('invalid-cooldown',1)
  for seconds in [-1,3601]:
   try:start(invalid_source,seconds);raise AssertionError('invalid cooldown accepted')
   except urllib.error.HTTPError as error:assert error.code==400
  native=subprocess.run([str(exe),'--data-task-contract'],capture_output=True,text=True,encoding='utf-8',timeout=30);assert native.returncode==0;contract=json.loads(native.stdout)
  assert contract['deviceCooldownControlMounted'] and contract['defaultDeviceCooldownSeconds']==contract['startDeviceCooldownSeconds']==3,contract
  with op.open(urllib.request.Request(url+'/',headers={'X-Node-Token':token}),timeout=10) as response:html=response.read().decode()
  assert 'id="deviceCooldownSeconds" type="number" min="0" max="3600" step="1" value="3"' in html
  result.update(configuredSeconds=configured,invalidBoundsRejected=True,nativeAndWebInputDefault3=True)

 print(json.dumps(result,ensure_ascii=False))
finally:
 host.terminate();host.wait(timeout=15);sys.stderr.write(''.join(errors))
sys.exit(0 if passed else 2)
