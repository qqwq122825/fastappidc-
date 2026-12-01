"""Same-input baseline/modified/rollback feature probe. Never accesses an external host."""
import json, os, pathlib, queue, subprocess, sys, threading, urllib.request, urllib.error, uuid
exe, fixture = sys.argv[1:]
key = 'feature-probe-fixture-' + 'f' * 32
env = dict(os.environ, NODE_HOST_TOKEN=key)
env.update(DOTNET_ROOT=str(pathlib.Path(exe).parent / 'no-external-runtime'), DOTNET_MULTILEVEL_LOOKUP='0')
env['NODE_DATA_DIR'] = str(pathlib.Path(__file__).resolve().parent.parent / 'artifacts/feature-fixture-data' / uuid.uuid4().hex)
p = subprocess.Popen([exe, '--serve'], env=env, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding='utf-8')
q = queue.Queue()
def consume():
    for line in p.stdout:
        if line.startswith('READY '): q.put(json.loads(line[6:]))
threading.Thread(target=consume, daemon=True).start()
opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
def call(path, body=None):
    data = json.dumps(body).encode() if body is not None else None
    req = urllib.request.Request(url + path, data=data, headers={'X-Node-Token':key,'Content-Type':'application/json'})
    try:
        with opener.open(req, timeout=10) as r:
            content = r.read()
            return r.status, json.loads(content) if content else None
    except urllib.error.HTTPError as e: return e.code, None
try:
    url = q.get(timeout=30)['url']
    activity_status, _ = call('/activity')
    import_status, pool = call('/proxy-pool/import', {'text':pathlib.Path(fixture).read_text(),'proxyKind':1})
    settings_status, settings = call('/proxy-api/settings')
    result = dict(activity_http=activity_status,pool_import_http=import_status,api_settings_http=settings_status,default_concurrency=settings['concurrency'] if settings else 0,default_proxy_protocol=settings['proxyKind'] if settings else 0,added=pool['added'] if pool else 0,total=pool['total'] if pool else 0)
    print(json.dumps(result, sort_keys=True))
    status = 0 if activity_status == 200 and import_status == 200 and settings_status == 200 and result['default_concurrency'] == 20 and result['default_proxy_protocol'] == 2 and result['added'] == 10 else 2
    call('/shutdown', {})
    p.wait(timeout=10)
finally:
    if p.poll() is None: p.terminate(); p.wait(timeout=10)
sys.exit(status)
