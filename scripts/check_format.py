"""Packaged native/HTML terminology and actual per-row format branch regression."""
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
 code,job=call('/files/'+ready['id']+'/simulate',{'concurrency':32,'delayMs':1,'useProxyFlow':False});assert code==200
 deadline=time.monotonic()+30
 while job['state']=='Running':
  assert time.monotonic()<deadline;time.sleep(.01);_,job=call('/files/'+job['id'])
 assert job['state']=='Completed';_,page=call('/files/'+job['id']+'/rows?page=2&size=100&category=all')
 tail=[{'line':x['lineNumber'],'state':x['status'],'detail':x['detail']} for x in page['rows']]
 labels='格式检查' in native['preflightUi']['caption'] and '账号----密码' in html and '抽检' not in html
 matrix=all(cases[x]['http']==200 for x in ['four','three','hyphen_password']) and all(cases[x]['http']==400 for x in ['missing','blank_account','blank_password','line2_bad'])
 tail_ok=len(tail)==3 and all(x['state']=='Other' and '格式错误' in x['detail'] for x in tail[:2]) and '格式错误' not in tail[2]['detail']
 passed=labels and matrix and tail_ok and '第 2 行' in (cases['line2_bad']['error'] or '')
 print(json.dumps({'format_contract':passed,'labels_clear':labels,'cases':cases,'tail_after_first100':tail,'source':str(fixture),'external_requests':0,'real_authentication':False},ensure_ascii=False,sort_keys=True));status=0 if passed else 2
 call('/shutdown',{});p.wait(timeout=10)
finally:
 if p.poll() is None:p.terminate();p.wait(timeout=10)
 for line in errors:sys.stderr.write(line)
sys.exit(status)
