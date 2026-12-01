"""Packaged native/web display-only copy probe; all verification stays local/mock."""
from pathlib import Path
import json,os,queue,re,subprocess,sys,tempfile,threading,urllib.request,time
r=Path(__file__).resolve().parent.parent;exe=Path(sys.argv[1]).resolve();work=Path(tempfile.mkdtemp(prefix='ui-copy-',dir=r/'artifacts'))
def native(flag):
 p=subprocess.run([str(exe),flag],capture_output=True,text=True,encoding='utf-8',timeout=30);assert p.returncode==0,(p.stdout,p.stderr);return json.loads(p.stdout)
ui=native('--data-task-contract');history=native('--history-ui-contract');token='ui-copy-fixture-'+'c'*48
host=subprocess.Popen([str(exe),'--serve'],env=dict(os.environ,NODE_HOST_TOKEN=token,NODE_DATA_DIR=str(work/'data')),stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8');ready=queue.Queue();errors=[]
def output():
 for line in host.stdout:
  if line.startswith('READY '):ready.put(json.loads(line[6:]))
def stderr():errors.extend(host.stderr.readlines())
threading.Thread(target=output,daemon=True).start();threading.Thread(target=stderr,daemon=True).start();op=urllib.request.build_opener(urllib.request.ProxyHandler({}))
def call(path,body=None,raw=False):
 with op.open(urllib.request.Request(url+path,data=None if body is None else json.dumps(body).encode(),headers={'X-Node-Token':token,'Content-Type':'application/json'}),timeout=20) as response:
  data=response.read().decode();return data if raw else json.loads(data)
try:
 url=ready.get(timeout=30)['url'];html=call('/',raw=True);title=re.search(r'<title>(.*?)</title>',html).group(1);notice='已连接，文件仅快速可读性检查' in html
 display=ui.get('uiDisplayCopy');status=history['firstStatus'];phases=ui['phaseTexts']
 passed=display is not None and '模拟' not in status+title+''.join(phases) and not notice
 if display is not None:
  assert display['cells'][1:3]==['模拟账号','模拟密码'],'never sanitize account/password data'
  assert all('模拟' not in str(display['cells'][i]) for i in [3,9,10]) and all('模拟' not in x for x in display['categories'])
  assert '模拟' not in display['title']
 if passed:
  source=work/'fixture.txt';source.write_text('模拟账号----模拟密码\n',encoding='utf-8');prepared=call('/files/local',{'path':str(source),'prepareOnly':True});job=call('/files/'+prepared['id']+'/simulate',{'useDevicePool':True,'deviceCooldownSeconds':0,'concurrency':1,'delayMs':1,'successPercent':100});end=time.monotonic()+15
  while job['state']=='Running':
   assert time.monotonic()<end;time.sleep(.02);job=call('/files/'+job['id'])
  row=call('/files/'+job['id']+'/rows?category=all&page=1&size=100')['rows'][0]
  assert row['httpIsSimulated'] and '模拟' in row['reason'] and row['account']=='模拟账号' and row['password']=='模拟密码'
 print(json.dumps({'nativeHistoryStatus':status,'nativeReason':history.get('firstReason'),'nativePhaseTexts':phases,'webTitle':title,'loginNoticePresent':notice,'displayOnlyContract':display is not None,'rawMockEvidencePreserved':passed,'accountPasswordUnchanged':passed,'externalRequests':0},ensure_ascii=False))
finally:
 host.terminate();host.wait(timeout=15);sys.stderr.write(''.join(errors))
sys.exit(0 if passed else 2)
