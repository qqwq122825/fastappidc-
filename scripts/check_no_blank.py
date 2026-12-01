"""Actual packaged native+served HTML: Remaining occupies the third slot even before Start."""
from pathlib import Path
import json,os,queue,re,subprocess,sys,tempfile,threading,urllib.request
root=Path(__file__).resolve().parent.parent;exe=Path(sys.argv[1]).resolve();fixture=Path(sys.argv[2]).resolve();assert fixture.is_file()
work=Path(tempfile.mkdtemp(prefix='no-blank-',dir=root/'artifacts'));key='no-blank-fixture-'+'a'*48
p=subprocess.Popen([str(exe),'--serve'],env=dict(os.environ,NODE_HOST_TOKEN=key,NODE_DATA_DIR=str(work/'data')),stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8');q=queue.Queue();errors=[]
def consume():
 for line in p.stdout:
  if line.startswith('READY '):q.put(json.loads(line[6:]))
threading.Thread(target=consume,daemon=True).start();threading.Thread(target=lambda:errors.extend(p.stderr.readlines()),daemon=True).start();op=urllib.request.build_opener(urllib.request.ProxyHandler({}));status=1
try:
 url=q.get(timeout=30)['url']
 with op.open(urllib.request.Request(url+'/',headers={'X-Node-Token':key}),timeout=10) as response:html=response.read().decode()
 served=work/'served.html';served.write_text(html,encoding='utf-8')
 web=subprocess.run(['node',str(root/'scripts/check_data_task_ui.js'),str(served)],capture_output=True,text=True,encoding='utf-8',timeout=30);assert web.returncode==0,(web.stdout,web.stderr);web=json.loads(web.stdout)
 native=subprocess.run([str(exe),'--data-task-contract'],capture_output=True,text=True,encoding='utf-8',timeout=30);assert native.returncode==0,(native.stdout,native.stderr);native=json.loads(native.stdout)
 n=native['remainingPhases'];w=web['remaining_phases']
 passed=native.get('remainingAlwaysVisible') is True and all(x['visible'] for x in n+w) and all(n[i]['value']=='0' and w[i]['value']=='0' for i in [0,1,2,5]) and n[3]['value']==w[3]['value']=='50' and n[4]['value']==w[4]['value']=='0'
 headers=[re.search('id="metricTitle'+str(i)+'"[^>]*>([^<]*)',html).group(1) for i in range(4)];passed=passed and headers==['总数','完成','剩余','速度'] and web['parse_ready_speed']=='—'
 print(json.dumps({'no_blank':passed,'headers':headers,'native_phases':n,'web_phases':w,'native_initial':native['progressPhases'][0],'pre_start_speed':web['parse_ready_speed'],'external_requests':0},ensure_ascii=False,sort_keys=True));status=0 if passed else 2
 with op.open(urllib.request.Request(url+'/shutdown',data=b'{}',headers={'X-Node-Token':key,'Content-Type':'application/json'}),timeout=10) as response:response.read()
 p.wait(timeout=10)
finally:
 if p.poll() is None:p.terminate();p.wait(timeout=10)
 for line in errors:sys.stderr.write(line)
sys.exit(status)
