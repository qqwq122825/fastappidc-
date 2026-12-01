"""100-row10-worker duplicate-account check; optional physical10GiB ABBA short windows.
All accounts/devices/results are local fixtures, no external request is made."""
from pathlib import Path
import argparse,hashlib,json,os,queue,re,statistics,subprocess,tempfile,threading,time,urllib.request
r=Path(__file__).resolve().parent.parent;parser=argparse.ArgumentParser();parser.add_argument('exe');parser.add_argument('--large',action='store_true');parser.add_argument('--large-concurrency',type=int,default=10);args=parser.parse_args();exe=Path(args.exe).resolve();work=Path(tempfile.mkdtemp(prefix='account-skip-',dir=r/'artifacts'));token='account-skip-fixture-'+'s'*48;host=None;host_id=0;errors=[]
op=urllib.request.build_opener(urllib.request.ProxyHandler({}))
def stop():
 global host
 if host is not None:
  host.terminate();host.wait(timeout=15);host=None
def launch(data):
 global host,url,host_id
 host_id+=1;q=queue.Queue();host=subprocess.Popen([str(exe),'--serve'],env=dict(os.environ,NODE_HOST_TOKEN=token,NODE_DATA_DIR=str(data)),stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8');selected=host
 def out():
  for line in selected.stdout:
   if line.startswith('READY '):q.put(json.loads(line[6:]))
 def err():errors.extend(selected.stderr.readlines())
 threading.Thread(target=out,daemon=True).start();threading.Thread(target=err,daemon=True).start();url=q.get(timeout=30)['url']
def call(path,body=None,raw=False):
 with op.open(urllib.request.Request(url+path,data=None if body is None else json.dumps(body).encode(),headers={'X-Node-Token':token,'Content-Type':'application/json'}),timeout=30) as response:
  b=response.read();return b if raw else json.loads(b) if b else None
def wait(job,condition=lambda v:v['state']!='Running',seconds=30):
 end=time.monotonic()+seconds
 while True:
  v=call('/files/'+job['id'])
  if condition(v):return v
  assert time.monotonic()<end,v
  time.sleep(.02)
def start(source,enabled,delay=20,concurrency=10):
 prepared=call('/files/local',{'path':str(source),'prepareOnly':True})
 return call('/files/'+prepared['id']+'/simulate',{'concurrency':concurrency,'delayMs':delay,'useDevicePool':True,'deviceMaxUses':2147483647,'deviceCooldownSeconds':0,'skipAfterAccountSuccess':enabled,'successPercent':35,'seed':20261201,'validateRowFormat':False})
try:
 source=r/'test-inputs/虚拟账号密码-100条-重复账号.txt';source.parent.mkdir(exist_ok=True);body=''.join(f'fixture{i%10:02d}----MockOnly{i//10:02d}\n' for i in range(100)).encode()
 if source.exists():assert source.read_bytes()==body,'refusing to overwrite a different user file'
 else:source.write_bytes(body)
 data=work/'data';launch(data);done=wait(start(source,True));assert done['state']=='Completed' and done['rowsCommitted']==100
 rows=call('/files/'+done['id']+'/rows?category=all&page=1&size=100')['rows'];skipped=[x for x in rows if x['status']=='Skipped'];passed=done.get('skipAfterAccountSuccess') is True and len(skipped)>0
 result={'sourcePath':str(source),'sourceRows':100,'sourceSha256':hashlib.sha256(body).hexdigest(),'configuredConcurrency':10,'observedPeakInFlight':done['peakInFlight'],'enabled':done.get('skipAfterAccountSuccess',False),'verified':100-len(skipped),'skipped':len(skipped),'counts':done['counts'],'externalRequests':0,'work':str(work)}
 if passed:
  assert done['deviceUsesStarted']==100-len(skipped) and done['accountsSucceeded']==len({x['account'] for x in rows if x['status']=='PasswordCorrect'})
  for row in skipped:
   assert any(success['status']=='PasswordCorrect' and success['account']==row['account'] for success in rows) and row['reason']=='该账号已验证成功，已跳过' and row['httpStatus'] is None and row['deviceUsed']==0 and row['deviceId']==''
  filtered=call('/files/'+done['id']+'/rows?category=Skipped&page=1&size=100');assert filtered['total']==len(skipped)
  export=call('/files/'+done['id']+'/exports?category=Skipped&format=accountPassword',{})
  while export['state']=='Running':time.sleep(.02);export=call('/file-exports/'+export['id'])
  assert export['state']=='Completed';ticket=call('/file-exports/'+export['id']+'/download-ticket',{});download=call(ticket['url'],raw=True);assert download==''.join(x['account']+'----'+x['password']+'\r\n' for x in skipped).encode()
  stop();launch(data);reopened=call('/files/'+done['id']+'/rows?category=Skipped&page=1&size=100');assert reopened['rows']==filtered['rows']
  native=subprocess.run([str(exe),'--data-task-contract'],capture_output=True,text=True,encoding='utf-8',timeout=30);contract=json.loads(native.stdout);assert (contract.get('checkedSkipAfterAccountSuccess',contract['startSkipAfterAccountSuccess'])) and contract['skipStatusLabel']=='已跳过'
  result.update(historyAndFilteredExport=True,nativeEnabled=True,deviceUsesNotConsumedBySkips=True)
  (work/'100-row-results.json').write_text(json.dumps(rows,ensure_ascii=False,indent=2),encoding='utf-8')
 if passed and args.large:
  large=r/'test-inputs/虚拟账号密码-10GiB.txt';assert large.stat().st_size==10737418240
  samples=[];stop()
  for i,enabled in enumerate([False,True,True,False]):
   bench_data=work/('bench-'+str(i));launch(bench_data);job=start(large,enabled,1,args.large_concurrency)
   warm=wait(job,lambda v:v['state']!='Running' or v['deviceRegistering']==0 and v['deviceLeased']==args.large_concurrency and v['rowsCommitted']>=50,seconds=20);assert warm['state']=='Running'
   stamp=time.monotonic();before=call('/files/'+job['id']);time.sleep(5);after=call('/files/'+job['id']);elapsed=time.monotonic()-stamp
   call('/files/'+job['id']+'/cancel',{});ended=wait(job);assert ended['state']=='Cancelled' and ended['deviceLeased']==ended['deviceRegistering']==0 and ended['reorderPeak']<=args.large_concurrency*2
   folder=bench_data/ended['resultDirectory'];db_bytes=sum(p.stat().st_size for p in folder.glob('account-success.sqlite*'))
   samples.append({'enabled':enabled,'windowSeconds':elapsed,'committedDelta':after['rowsCommitted']-before['rowsCommitted'],'rowsPerSecond':(after['rowsCommitted']-before['rowsCommitted'])/elapsed,'cpuDeltaMs':after['cpuTotalMs']-before['cpuTotalMs'],'cpuMsPer1000Rows':(after['cpuTotalMs']-before['cpuTotalMs'])*1000/max(1,after['rowsCommitted']-before['rowsCommitted']),'successWriteMsDelta':after.get('accountSuccessWriteMs',0)-before.get('accountSuccessWriteMs',0),'successWrittenDelta':after.get('accountSuccessWritten',0)-before.get('accountSuccessWritten',0),'successPendingPeak':after.get('accountSuccessPendingPeak',0),'workingSetBytes':after['workingSetBytes'],'peakManagedBytes':after['peakManagedBytes'],'successDbBytes':db_bytes,'skipped':after['counts'].get('Skipped',0),'rowsCommittedAtStop':ended['rowsCommitted'],'queueCapacity':ended['queueCapacity']});stop()
  off=statistics.mean(x['rowsPerSecond'] for x in samples if not x['enabled']);on=statistics.mean(x['rowsPerSecond'] for x in samples if x['enabled']);result['largeInputWindows']={'sourceBytes':large.stat().st_size,'configuredConcurrency':args.large_concurrency,'delayMs':1,'deviceCooldownSeconds':0,'order':'OFF ON ON OFF; separate host/data per sample','samples':samples,'meanOffRowsPerSecond':off,'meanOnRowsPerSecond':on,'onVersusOffPercent':(on/off-1)*100,'scope':'Four finite5s warmed local windows on physical10GiB input; not a full10GiB verification run, not real authentication throughput, no exact overhead guarantee.'}
 assert source.read_bytes()==body
 print(json.dumps(result,ensure_ascii=False))
finally:
 stop();sys_errors=''.join(errors)
 if sys_errors:import sys;sys.stderr.write(sys_errors)
raise SystemExit(0 if passed else 2)
