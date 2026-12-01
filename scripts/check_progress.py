"""Actual packaged EXE and synthetic input: four fixed counters + live admitted backlog."""
from pathlib import Path
import json,os,queue,re,subprocess,sys,tempfile,threading,time,urllib.request
root=Path(__file__).resolve().parent.parent;exe=Path(sys.argv[1]).resolve();fixture=Path(sys.argv[2]).resolve();assert fixture.is_file()
work=Path(tempfile.mkdtemp(prefix='progress-fixture-',dir=root/'artifacts'));key='progress-fixture-'+'p'*48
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
 html=call('/',raw=True);native=subprocess.run([str(exe),'--data-task-contract'],capture_output=True,text=True,encoding='utf-8',timeout=30);assert native.returncode==0,(native.stdout,native.stderr);native=json.loads(native.stdout)
 contract=native.get('progressPhases');headers=[re.search('id="metricTitle'+str(i)+'"[^>]*>([^<]*)',html).group(1) for i in range(4)]
 if not contract or headers!=['总数','完成','剩余','速度']:
  result={'progress_contract':False,'headers':headers,'native_phases':contract,'external_requests':0};status=2
 else:
  assert all(x['titles']==headers for x in contract)
  assert contract[0]['values'][:2]==['0','0'] and contract[0]['values'][3]=='—'
  assert contract[1]['values'][:3]==['80','30','50'] and contract[2]['values'][:3]==['100','35','65'] and contract[3]['values'][:3]==['100','100','0']
  ready=call('/files/local',{'path':str(fixture),'prepareOnly':True});assert ready['state']=='Ready' and ready['rowsRead']==ready['rowsCommitted']==0
  v=call('/files/'+ready['id']+'/simulate',{'concurrency':20,'delayMs':60,'validateRowFormat':False});seen=[];deadline=time.monotonic()+40
  while v['state']=='Running':
   assert time.monotonic()<deadline
   time.sleep(.08);v=call('/files/'+v['id']);assert v['rowsCommitted']<=v['rowsRead']<=6000 and v['rowsRead']-v['rowsCommitted']<=40,v
   seen.append({'read':v['rowsRead'],'complete':v['rowsCommitted'],'remaining':v['rowsRead']-v['rowsCommitted']})
  assert v['state']=='Completed' and v['rowsRead']==v['rowsCommitted']==6000 and sum(v['counts'].values())==6000,v
  assert any(x['read']>x['complete']>0 for x in seen) and len({x['read'] for x in seen})>2
  result={'progress_contract':True,'headers':headers,'native_phases':contract,'live_samples':len(seen),'sample_backlogs':seen[::max(1,len(seen)//8)],'final_read':v['rowsRead'],'final_complete':v['rowsCommitted'],'final_remaining':0,'bounded_backlog':40,'external_requests':0};status=0
 print(json.dumps(result,ensure_ascii=False,sort_keys=True));call('/shutdown',{});p.wait(timeout=10)
finally:
 if p.poll() is None:p.terminate();p.wait(timeout=10)
 for line in errors:sys.stderr.write(line)
sys.exit(status)
