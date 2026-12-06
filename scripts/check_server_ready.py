"""Same-input baseline/modified/rollback: plaintext UI/store and delayed SOCKS5 negotiation.
Only a loopback fixture is contacted; no supplier, Google or actual user settings are accessed.
"""
import json, os, pathlib, queue, socket, subprocess, sys, threading, time, urllib.error, urllib.request, uuid
exe = pathlib.Path(sys.argv[1]).resolve()
root = pathlib.Path(__file__).resolve().parent.parent
data = root/'artifacts/server-ready-fixture-data'/uuid.uuid4().hex
env = dict(os.environ, NODE_HOST_TOKEN='server-ready-fixture-'+'d'*32, NODE_DATA_DIR=str(data),
           DOTNET_ROOT=str(data/'not-installed'), DOTNET_MULTILEVEL_LOOKUP='0')
process = subprocess.Popen([str(exe),'--serve'],env=env,stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8')
ready, errors = queue.Queue(), []
def consume():
    for line in process.stdout:
        if line.startswith('READY '): ready.put(json.loads(line[6:]))
threading.Thread(target=consume,daemon=True).start()
threading.Thread(target=lambda:errors.extend(process.stderr.readlines()),daemon=True).start()
opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
def call(path,body=None):
    request=urllib.request.Request(url+path,data=json.dumps(body).encode() if body is not None else None,
        headers={'X-Node-Token':env['NODE_HOST_TOKEN'],'Content-Type':'application/json'})
    with opener.open(request,timeout=15) as response:
        text=response.read().decode('utf-8')
        return json.loads(text) if 'json' in response.headers.get_content_type() and text else text
listener=socket.socket();listener.bind(('127.0.0.1',0));listener.listen(1);listener.settimeout(20)
accepted=[]
def delayed_socks():
    try:
        conn,_=listener.accept();accepted.append(conn);conn.settimeout(10)
        conn.recv(512);time.sleep(5.5);conn.close()
    except OSError:pass
threading.Thread(target=delayed_socks,daemon=True).start()
try:
    url=ready.get(timeout=30)['url']
    page=call('/')
    configured={'sourceUrl':'http://usapi.udealproxy.com:7777/iplist?password=fixture-only&num=200','proxyKind':2,'concurrency':2000,'retryCount':0,'timeoutSeconds':15}
    call('/proxy-api/settings',configured)
    files=list(data.rglob('*.json'))
    plaintext=len(files)==1 and json.loads(files[0].read_text(encoding='utf-8'))==configured
    call('/start',dict(runId='delayed-local-socks',count=1,concurrency=1,timeoutSeconds=8,
        proxyKind=2,proxyAddress='127.0.0.1:'+str(listener.getsockname()[1]),checkExitIp=False))
    deadline=time.monotonic()+20
    while time.monotonic()<deadline:
        snapshot=call('/status')
        if snapshot and snapshot['results']:break
        time.sleep(.03)
    row=snapshot['results'][0]
    assert row['outcome']=='Failed' and row['statusCode'] is None and not row['exitIp']
    output={'plaintext_ui':'id="sourceUrl" type="text"' in page,'plaintext_json':plaintext,
        'request_timeout_seconds':8,'fixture_socks_delay_ms':5500,'observed_elapsed_ms':row['elapsedMs'],
        'error':row['error'],'no_direct_fallback':True}
    print(json.dumps(output,ensure_ascii=True,sort_keys=True),flush=True)
    status=0 if output['plaintext_ui'] and plaintext and row['elapsedMs']>=5200 and 'Google 检查' in row['error'] else 2
    call('/shutdown',{});process.wait(timeout=10)
finally:
    listener.close()
    for conn in accepted:conn.close()
    if process.poll() is None:process.terminate();process.wait(timeout=10)
    for line in errors:sys.stderr.write(line)
sys.exit(status)
