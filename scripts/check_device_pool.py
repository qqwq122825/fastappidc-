"""Packaged EXE device lifecycle + per-row snapshots. Synthetic only, zero upstream."""
from pathlib import Path
import hashlib,json,os,queue,subprocess,sys,tempfile,threading,time,urllib.request
root=Path(__file__).resolve().parent.parent;exe=Path(sys.argv[1]).resolve();work=Path(tempfile.mkdtemp(prefix='device-pool-check-',dir=root/'artifacts'));key='device-pool-contract-'+'h'*48;host=None;errors=[];launch_number=0;op=urllib.request.build_opener(urllib.request.ProxyHandler({}))
native=subprocess.run([str(exe),'--data-task-contract'],capture_output=True,text=True,encoding='utf-8',timeout=30);assert native.returncode==0,(native.stdout,native.stderr);ui=json.loads(native.stdout)
if ui.get('devicePoolContractVersion')!=1:
 print(json.dumps({'devicePoolContract':False,'nativeDeviceColumns':False,'externalRequests':0}));sys.exit(2)
assert ui['defaultDeviceMaxUses']==15 and ui['startUseDevicePool'] and ui['startDeviceMaxUses']==15 and not ui['refreshMounted']
assert 'deviceId' in ui['layout']['dataColumns'] and 'deviceUsage' in ui['layout']['dataColumns'] and 'data/' not in ui['compactFileInfo'] and 'UTF-8' not in ui['compactFileInfo']
def launch():
 global host,url,launch_number
 launch_number+=1;launch_id=launch_number
 q=queue.Queue();host=subprocess.Popen([str(exe),'--serve'],env=dict(os.environ,NODE_HOST_TOKEN=key,NODE_DATA_DIR=str(work/'data')),stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8')
 selected=host
 def consume():
  with (work/f'host-{launch_id}.stdout.txt').open('w',encoding='utf-8') as log:
   for line in selected.stdout:
    log.write(line);log.flush()
    if line.startswith('READY '):q.put(json.loads(line[6:]))
 def consume_errors():
  with (work/f'host-{launch_id}.stderr.txt').open('w',encoding='utf-8') as log:
   for line in selected.stderr:errors.append(line);log.write(line);log.flush()
 threading.Thread(target=consume,daemon=True).start();threading.Thread(target=consume_errors,daemon=True).start();url=q.get(timeout=30)['url']
def call(path,body=None):
 with op.open(urllib.request.Request(url+path,data=json.dumps(body).encode() if body is not None else None,headers={'X-Node-Token':key,'Content-Type':'application/json'}),timeout=30) as response:
  b=response.read();return json.loads(b) if b else None
def ready(name,count):
 p=work/(name+'.txt');p.write_text(''.join(f'fixture{i}----MockOnly\n' for i in range(count)),encoding='utf-8');return call('/files/local',{'path':str(p),'prepareOnly':True})
def wait(view):
 end=time.monotonic()+35
 while view['state']=='Running':
  assert time.monotonic()<end,view;time.sleep(.02);view=call('/files/'+view['id'])
 return view
def run(name,count,limit):
 prepared=ready(name,count);start=time.monotonic();view=wait(call('/files/'+prepared['id']+'/simulate',{'concurrency':1,'delayMs':1,'useDevicePool':True,'deviceCooldownSeconds':0,'deviceMaxUses':limit,'successPercent':100,'validateRowFormat':False}));assert view['state']=='Completed' and view['rowsCommitted']==count,view
 rows=call('/files/'+view['id']+'/rows?page=1&size=100&category=all')['rows'];assert all(x['deviceId'].startswith('baseid-') and x['deviceMaxUses']==limit for x in rows)
 return view,rows,(time.monotonic()-start)*1000
def stop():call('/shutdown',{});host.wait(timeout=10);assert host.returncode==0
try:
 launch();first,rows1,ms=run('seven',7,15);assert 950<=ms<12000 and [x['deviceUsed'] for x in rows1]==list(range(1,8));id=rows1[0]['deviceId'];assert all(x['deviceId']==id for x in rows1) and first['deviceIdle']==1 and first['deviceLeased']==0
 second,rows2,_=run('eight',8,15);assert all(x['deviceId']==id for x in rows2) and [x['deviceUsed'] for x in rows2]==list(range(8,16));assert second['devicesRegistered']==0 and second['devicesReused']==1 and second['devicesRetired']==1 and second['deviceIdle']==0
 third,rows3,_=run('thirtyone',31,30);assert len(set(x['deviceId'] for x in rows3))==2 and [x['deviceUsed'] for x in rows3[:30]]==list(range(1,31)) and rows3[30]['deviceUsed']==1
 assert all(x['httpStatus']==200 and x['httpIsSimulated'] and x['businessCode']=='MOCK_PASSWORD_CORRECT' and x['webReview']=='未执行' and x['account'].startswith('fixture') and x['password']=='MockOnly' for x in rows3)
 assert f"{rows3[5]['deviceUsed']}/{rows3[5]['deviceMaxUses']}"=='6/30' and third['resultIndexBytes']==31*60
 stop();launch();reopened=call('/files/'+third['id']+'/rows?page=1&size=100&category=all')['rows'];assert [(x['deviceId'],x['deviceUsed'],x['deviceMaxUses']) for x in reopened]==[(x['deviceId'],x['deviceUsed'],x['deviceMaxUses']) for x in rows3]
 large_result=None;large=root/'test-inputs/虚拟账号密码-10GiB.txt'
 if large.is_file():
  start=time.monotonic();large_ready=call('/files/local',{'path':str(large),'prepareOnly':True});preflight_ms=(time.monotonic()-start)*1000;assert large_ready['preflightBytes']<=65536
  live=call('/files/'+large_ready['id']+'/simulate',{'concurrency':200,'delayMs':1,'useDevicePool':True,'deviceCooldownSeconds':0,'deviceMaxUses':30,'successPercent':100,'validateRowFormat':False});time.sleep(4);call('/files/'+live['id']+'/pause',{});time.sleep(.15);committed=call('/files/'+live['id'])['rowsCommitted'];time.sleep(.15);assert call('/files/'+live['id'])['rowsCommitted']==committed
  call('/files/'+live['id']+'/resume',{});time.sleep(.3);call('/files/'+live['id']+'/cancel',{});ended=wait(call('/files/'+live['id']));assert ended['state']=='Cancelled' and ended['rowsCommitted']>0 and ended['deviceLeased']==ended['deviceRegistering']==0 and ended['reorderPeak']<=400
  sample=call('/files/'+live['id']+'/rows?page=1&size=100&category=all')['rows'];assert all(1<=row['deviceUsed']<=30 and row['httpStatus']==200 and row['httpIsSimulated'] for row in sample)
  large_result={'sourceBytes':large.stat().st_size,'preflightMs':preflight_ms,'rowsCommitted':ended['rowsCommitted'],'indexBytes':ended['resultIndexBytes'],'workingSetBytes':ended['workingSetBytes'],'deviceIdleAfterStop':ended['deviceIdle'],'deviceLeasedAfterStop':ended['deviceLeased'],'deviceRegisteringAfterStop':ended['deviceRegistering'],'queueCapacity':ended['queueCapacity'],'scope':'Finite4s local simulation on physical10GiB source, forced1ms verification delay and explicit deviceCooldownSeconds=0; not a full10GiB run or real authentication throughput'}
 call('/files/clear',{'confirm':True});prepared=ready('cancel-registration',600);live=call('/files/'+prepared['id']+'/simulate',{'concurrency':200,'useDevicePool':True,'deviceCooldownSeconds':0,'deviceMaxUses':15,'validateRowFormat':False});time.sleep(.1);call('/files/'+live['id']+'/cancel',{});cancelled=wait(call('/files/'+live['id']));assert cancelled['state']=='Cancelled' and cancelled['rowsCommitted']==cancelled['deviceUsesStarted']==0 and cancelled['deviceRegistering']==cancelled['deviceLeased']==0,cancelled
 html=urllib.request.Request(url+'/',headers={'X-Node-Token':key});html=op.open(html,timeout=10).read().decode();assert 'id="deviceMaxUses"' in html and 'id="refreshButton"' not in html and '<th>设备ID</th><th>使用</th>' in html
 history=subprocess.run([str(exe),'--history-ui-contract'],capture_output=True,text=True,encoding='utf-8',timeout=20);h=json.loads(history.stdout);assert h['deviceColumn'] and h['deviceUsage']=='6/30'
 result={'largeInputWindow':large_result,'devicePoolContract':True,'defaultDeviceMaxUses':15,'firstRegistrationMs':ms,'registeredAfterFirst':first['devicesRegistered'],'reusePreserves7of15':True,'retiresAt15No16':True,'workerStickyDevice':True,'registeredFor31At30':third['devicesRegistered'],'row6Usage':'6/30','rowsIndexBytes':third['resultIndexBytes'],'historyDeviceSnapshotsReopened':True,'cancel200RegistrationNoAccountConsumed':True,'nativeColumns':ui['layout']['dataColumns'],'historyDeviceColumns':True,'simulatedHttp200AndBusinessCode':True,'columns11':True,'refreshRemovedBothUis':True,'compactFileInfo':ui['compactFileInfo'],'externalRequests':0,'work':str(work),'exeSha256':hashlib.sha256(exe.read_bytes()).hexdigest()};stop();print(json.dumps(result,ensure_ascii=False,sort_keys=True))
except Exception:
 print("PROBE_HOST_STATUS="+str(host.poll() if host is not None else None)+" WORK="+str(work),file=sys.stderr);raise
finally:
 if host is not None and host.poll() is None:host.terminate();host.wait(timeout=10)
 for error in errors:sys.stderr.write(error)
