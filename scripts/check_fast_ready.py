"""Fast readability and first-example check; main path has NO per-row format/UTF8 pass."""
from pathlib import Path
import json,os,queue,subprocess,sys,tempfile,threading,time,urllib.request,urllib.error
root=Path(__file__).resolve().parent.parent;exe=Path(sys.argv[1]).resolve();fixture=Path(sys.argv[2]).resolve();assert fixture.is_file()
work=Path(tempfile.mkdtemp(prefix='format-check-',dir=root/'artifacts'));key='format-fixture-'+'b'*48
p=subprocess.Popen([str(exe),'--serve'],env=dict(os.environ,NODE_HOST_TOKEN=key,NODE_DATA_DIR=str(work/'data')),stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8');q=queue.Queue();errors=[]
def consume():
 for line in p.stdout:
  if line.startswith('READY '):q.put(json.loads(line[6:]))
threading.Thread(target=consume,daemon=True).start();threading.Thread(target=lambda:errors.extend(p.stderr.readlines()),daemon=True).start();op=urllib.request.build_opener(urllib.request.ProxyHandler({}));status=1
try:
 url=q.get(timeout=30)['url']
 def call(path,body=None,raw=False):
  req=urllib.request.Request(url+path,data=json.dumps(body).encode() if body is not None else None,headers={'X-Node-Token':key,'Content-Type':'application/json'})
  try:
   with op.open(req,timeout=30) as response:b=response.read();return response.status,b.decode() if raw else json.loads(b) if b else None
  except urllib.error.HTTPError as error:return error.code,json.loads(error.read())
 _,html=call('/',raw=True);native=subprocess.run([str(exe),'--data-task-contract'],capture_output=True,text=True,encoding='utf-8',timeout=30);assert native.returncode==0;native=json.loads(native.stdout)
 cases={}
 for name,data in {'four':'sim----MockOnly','three':'sim---MockOnly','hyphen_password':'sim-----','missing':'sim----','blank_account':'   ----MockOnly','blank_password':'sim----   ','line2_bad':'sim----MockOnly\nno delimiter'}.items():
  path=work/(name+'.txt');path.write_text(data,encoding='utf-8');code,view=call('/files/local',{'path':str(path),'prepareOnly':True});cases[name]={'http':code,'state':view.get('state'),'error':view.get('error')}
 path=work/'tail.txt';path.write_text('\n'.join(['sim----MockOnly']*100+['   ----MockOnly','sim----   ','sim-----']),encoding='utf-8')
 code,ready=call('/files/local',{'path':str(path),'prepareOnly':True});assert code==200
 code,job=call('/files/'+ready['id']+'/simulate',{'concurrency':32,'delayMs':1,'useProxyFlow':False,'validateRowFormat':False});assert code==200
 deadline=time.monotonic()+30
 while job['state']=='Running':
  assert time.monotonic()<deadline;time.sleep(.01);_,job=call('/files/'+job['id'])
 assert job['state']=='Completed';_,page=call('/files/'+job['id']+'/rows?page=2&size=100&category=all')
 tail=[{'line':x['lineNumber'],'state':x['status'],'detail':x['detail']} for x in page['rows']]
 labels='可读' in native['preflightUi']['caption'] and native.get('rowFormatValidation') is False and '首个非空样例' in html
 _,js=call('/file-io.js',raw=True);labels=labels and 'validateRowFormat:false' in js
 matrix=all(cases[x]['http']==200 for x in ['four','three','hyphen_password','line2_bad']) and all(cases[x]['http']==400 for x in ['missing','blank_account','blank_password'])
 tail_ok=len(tail)==3 and all('格式错误' not in x['detail'] for x in tail) and job.get('rowFormatValidation') is False
 big=root/'artifacts/test-data/虚拟账号密码-10GiB.txt';t=time.monotonic();_,quick=call('/files/local',{'path':str(big),'prepareOnly':True});latency=(time.monotonic()-t)*1000
 bounded=quick.get('preflightBytes',0)<=65536 and quick.get('preflightRows')==1 and quick['rowsCommitted']==0 and quick['totalRows']==0 and quick['sha256']==''
 passed=labels and matrix and tail_ok and bounded
 print(json.dumps({'fast_ready_contract':passed,'bounded_header':bounded,'header_bytes':quick.get('preflightBytes'),'header_rows':quick.get('preflightRows'),'ready_ms':latency,'row_format_validation':job.get('rowFormatValidation'),'labels_clear':labels,'cases':cases,'tail_after_first100':tail,'source':str(fixture),'external_requests':0,'real_authentication':False},ensure_ascii=False,sort_keys=True));status=0 if passed else 2
 call('/shutdown',{});p.wait(timeout=10)
finally:
 if p.poll() is None:p.terminate();p.wait(timeout=10)
 for line in errors:sys.stderr.write(line)
sys.exit(status)
