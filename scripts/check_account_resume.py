"""Actual packaged EXE: pause+process restart and stop+resume from committed prefix.
Local synthetic source only. No moving/modifying source and no upstream requests."""
from pathlib import Path
import hashlib,json,os,queue,subprocess,sys,tempfile,threading,time,urllib.request
r=Path(__file__).resolve().parent.parent;exe=Path(sys.argv[1]).resolve();native=subprocess.run([str(exe),'--data-task-contract'],capture_output=True,text=True,encoding='utf-8',timeout=30);assert native.returncode==0;version=json.loads(native.stdout).get('resumeContractVersion',0)
if version!=1:print(json.dumps({'resumeContractVersion':version,'checkpointResume':False}));sys.exit(2)
work=Path(tempfile.mkdtemp(prefix='account-resume-',dir=r/'artifacts'));data=work/'data';source=work/'source1000.txt';source.write_text(''.join(f'fixture{i:04d}----MockOnly{i:04d}\n' for i in range(1000)),encoding='utf-8');original=hashlib.sha256(source.read_bytes()).hexdigest();token='resume-fixture-'+'r'*48;host=None;errors=[];op=urllib.request.build_opener(urllib.request.ProxyHandler({}))
def stop():
 global host
 if host is not None:host.terminate();host.wait(timeout=15);host=None
def launch():
 global host,url
 q=queue.Queue();host=subprocess.Popen([str(exe),'--serve'],env=dict(os.environ,NODE_HOST_TOKEN=token,NODE_DATA_DIR=str(data)),stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8');selected=host
 def output():
  for line in selected.stdout:
   if line.startswith('READY '):q.put(json.loads(line[6:]))
 def stderr():errors.extend(selected.stderr.readlines())
 threading.Thread(target=output,daemon=True).start();threading.Thread(target=stderr,daemon=True).start();url=q.get(timeout=30)['url']
def call(path,body=None):
 with op.open(urllib.request.Request(url+path,data=None if body is None else json.dumps(body).encode(),headers={'X-Node-Token':token,'Content-Type':'application/json'}),timeout=30) as response:
  b=response.read();return json.loads(b) if b else None
def wait(job,condition=lambda v:v['state']!='Running'):
 end=time.monotonic()+30
 while True:
  v=call('/files/'+job['id'])
  if condition(v):return v
  assert time.monotonic()<end,v
  time.sleep(.01)
def start():
 ready=call('/files/local',{'path':str(source),'prepareOnly':True})
 return call('/files/'+ready['id']+'/simulate',{'skipAfterAccountSuccess':True,'concurrency':100,'delayMs':80,'successPercent':35,'seed':20261201,'debugMode':True})
def prefix(folder,rows):
 with (folder/'rows.bin').open('rb') as f:return hashlib.sha256(f.read(rows*32)).hexdigest()
try:
 launch();job=start();wait(job,lambda v:v['rowsCommitted']>=100);call('/files/'+job['id']+'/pause',{});time.sleep(.05);paused=call('/files/'+job['id']);assert paused['paused'];stop()
 folder=data/paused['resultDirectory'];saved=json.loads((folder/'job.json').read_text(encoding='utf-8'))['view'];rows=saved['rowsCommitted'];offset=saved['bytesRead'];assert 0<rows<1000;before=prefix(folder,rows)
 launch();interrupted=call('/files/current');assert interrupted['id']==job['id'] and interrupted['state']=='Interrupted';continued=call('/files/'+job['id']+'/resume',{});done=wait(continued)
 assert done['state']=='Completed' and done['rowsCommitted']==1000 and done['resumeStartRow']==rows+1 and done['resumeStartByte']==offset and done['resumeCount']==1 and prefix(folder,rows)==before
 assert done['sha256']=='' and done['checksumScope']=='NotRecomputedAfterResume' and done['counts']['Timeout']==0
 first={'committedBeforeRestart':rows,'savedByteOffset':offset,'resumedFromRow':done['resumeStartRow'],'sameTaskId':done['id']==job['id'],'prefixUnchanged':True,'finalRows':1000}
 another=start();wait(another,lambda v:v['rowsCommitted']>=100);call('/files/'+another['id']+'/cancel',{});cancelled=wait(another);assert cancelled['state']=='Cancelled' and 0<cancelled['rowsCommitted']<1000;count=cancelled['rowsCommitted'];offset2=cancelled['bytesRead'];folder2=data/cancelled['resultDirectory'];before2=prefix(folder2,count);resumed=call('/files/'+another['id']+'/resume',{});final=wait(resumed)
 assert final['state']=='Completed' and final['rowsCommitted']==1000 and final['resumeStartRow']==count+1 and final['resumeStartByte']==offset2 and prefix(folder2,count)==before2 and final['counts']['Timeout']==0
 try:call('/files/'+final['id']+'/resume',{});raise AssertionError('completed task resumed')
 except urllib.error.HTTPError as error:assert error.code==409
 assert hashlib.sha256(source.read_bytes()).hexdigest()==original
 print(json.dumps({'resumeContractVersion':1,'configuredConcurrency':100,'pauseRestart':first,'stopResume':{'savedRows':count,'savedByteOffset':offset2,'resumedFromRow':final['resumeStartRow'],'prefixUnchanged':True,'finalRows':1000},'sourceNeverMovedOrModified':True,'completedTaskReadOnly':True,'noFalseTimeoutOnCancel':True,'scope':'Actual saved contiguous prefix; uncommitted in-flight window may replay, never skip gaps. Resume reads success-index metadata, not TXT prefix.','work':str(work),'externalRequests':0},ensure_ascii=False))
finally:
 stop();sys.stderr.write(''.join(errors))
