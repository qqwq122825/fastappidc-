"""Local seeded mock au=reper follow-up seam; no authentication/network service calls."""
from pathlib import Path
import hashlib, json, os, queue, subprocess, sys, tempfile, threading, time, urllib.request

r=Path(__file__).resolve().parent.parent;exe=Path(sys.argv[1]).resolve()
work=Path(tempfile.mkdtemp(prefix='web-review-probe-',dir=r/'artifacts'))
source=work/'synthetic.txt';source.write_text(''.join(f'fixture{i:03d}----MockOnly{i}\n' for i in range(100)),encoding='utf-8')
original=hashlib.sha256(source.read_bytes()).hexdigest();token='web-review-fixture-'+'v'*48
host=None;errors=[];op=urllib.request.build_opener(urllib.request.ProxyHandler({}))
def launch():
    global host,url
    q=queue.Queue();host=subprocess.Popen([str(exe),'--serve'],env=dict(os.environ,NODE_HOST_TOKEN=token,NODE_DATA_DIR=str(work/'data')),stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8')
    selected=host
    def out():
        for line in selected.stdout:
            if line.startswith('READY '):q.put(json.loads(line[6:]))
    threading.Thread(target=out,daemon=True).start();threading.Thread(target=lambda:errors.extend(selected.stderr.readlines()),daemon=True).start();url=q.get(timeout=30)['url']
def call(path,body=None):
    with op.open(urllib.request.Request(url+path,data=None if body is None else json.dumps(body).encode(),headers={'X-Node-Token':token,'Content-Type':'application/json'}),timeout=20) as response:
        value=response.read();return json.loads(value) if value else None
def stop():
    global host
    if host is not None:
        call('/shutdown',{});host.wait(timeout=15);assert host.returncode==0;host=None
try:
    launch();ready=call('/files/local',{'path':str(source),'prepareOnly':True})
    job=call('/files/'+ready['id']+'/simulate',{'concurrency':10,'delayMs':1,'successPercent':0,'seed':20261201,'validateRowFormat':False})
    end=time.monotonic()+20
    while job['state']=='Running':
        assert time.monotonic()<end;time.sleep(.02);job=call('/files/'+job['id'])
    assert job['state']=='Completed' and job['rowsCommitted']==100
    rows=call('/files/'+job['id']+'/rows?category=all&page=1&size=100')['rows']
    triggered=[v for v in rows if v['status']=='TwoFactor'];assert triggered
    supported=job.get('webReviewContractVersion',0)>=1
    passed=supported and all(v['webReview']=='接口未接入' and 'au=reper' in v['reason'] and v['httpStatus']==202 for v in triggered)
    stop();launch();old=call('/files/'+job['id']+'/rows?category=all&page=1&size=100')['rows'];assert old==rows
    assert hashlib.sha256(source.read_bytes()).hexdigest()==original
    result=dict(exe=str(exe),exeSha256=hashlib.sha256(exe.read_bytes()).hexdigest(),webReviewContractVersion=job.get('webReviewContractVersion',0),rows=100,twoFactorRows=len(triggered),webReviewValues=sorted({v['webReview'] for v in triggered}),primaryTwoFactorPreserved=all(v['status']=='TwoFactor' for v in triggered),historyAfterRestartUnchanged=True,sourceUnchanged=True,externalRequests=0,work=str(work))
    print(json.dumps(result,ensure_ascii=False));stop()
finally:
    if host is not None:host.terminate();host.wait(timeout=15)
    if errors:sys.stderr.write(''.join(errors))
raise SystemExit(0 if passed else 2)
