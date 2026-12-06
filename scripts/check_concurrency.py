"""Same-input concurrency regression: isolated saved settings and loopback-only proxy batch."""
import json, os, pathlib, queue, socket, subprocess, sys, threading, time, urllib.error, urllib.request, uuid

exe = pathlib.Path(sys.argv[1]).resolve()
requested = int(sys.argv[2]) if len(sys.argv) > 2 else 2000
key = 'concurrency-fixture-' + 'c' * 32
root = pathlib.Path(__file__).resolve().parent.parent
env = dict(os.environ, NODE_HOST_TOKEN=key, NODE_DATA_DIR=str(root / 'artifacts/concurrency-fixture-data' / uuid.uuid4().hex))
env.update(DOTNET_ROOT=str(exe.parent / 'no-external-runtime'), DOTNET_MULTILEVEL_LOOKUP='0')
process = subprocess.Popen([str(exe), '--serve'], env=env, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding='utf-8')
ready, errors = queue.Queue(), []
def consume():
    for line in process.stdout:
        if line.startswith('READY '): ready.put(json.loads(line[6:]))
threading.Thread(target=consume, daemon=True).start()
threading.Thread(target=lambda: errors.extend(process.stderr.readlines()), daemon=True).start()
opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))
connections = []
listener = socket.socket()
listener.bind(('127.0.0.1', 0)); listener.listen(128); listener.settimeout(.1)
stop = threading.Event()
def accept_loop():
    while not stop.is_set():
        try:
            conn, _ = listener.accept(); connections.append(conn)
        except socket.timeout: continue
        except OSError: break
threading.Thread(target=accept_loop, daemon=True).start()
def call(path, body=None):
    data = json.dumps(body).encode() if body is not None else None
    req = urllib.request.Request(url + path, data=data, headers={'X-Node-Token':key, 'Content-Type':'application/json'})
    try:
        with opener.open(req, timeout=15) as response:
            content = response.read()
            return response.status, json.loads(content) if content else None
    except urllib.error.HTTPError as error: return error.code, None
try:
    url = ready.get(timeout=30)['url']
    save_code, _ = call('/proxy-api/settings', {'sourceUrl':'', 'proxyKind':2, 'concurrency':requested})
    _, settings = call('/proxy-api/settings')
    batch = dict(runId='concurrency-loopback-fixture', count=64, concurrency=64, timeoutSeconds=1,
                 proxyKind=2, proxyAddress='127.0.0.1:' + str(listener.getsockname()[1]), checkExitIp=False)
    batch['proxyNodes'] = [{'proxyKind':2, 'address':batch['proxyAddress']} for _ in range(64)]
    start_code, snapshot = call('/start', batch)
    if start_code == 200:
        deadline = time.monotonic() + 15
        while time.monotonic() < deadline:
            _, snapshot = call('/status')
            if snapshot and snapshot['state'] in ('Failed','Completed','Cancelled','EnvironmentLimited'): break
            time.sleep(.02)
    result = dict(requested_concurrency=requested, save_http=save_code, saved_concurrency=settings['concurrency'],
                  batch_count=64, batch_concurrency=64, start_http=start_code,
                  terminal_count=len(snapshot['results']) if snapshot else 0,
                  peak=snapshot['peakInFlight'] if snapshot else 0,
                  failed=snapshot['failed'] if snapshot else 0)
    print(json.dumps(result, sort_keys=True), flush=True)
    status = 0 if save_code == 200 and result['saved_concurrency'] == requested and start_code == 200 and result['terminal_count'] == 64 and result['failed'] == 64 and result['peak'] > 20 else 2
    if snapshot: assert all(not row['exitIp'] for row in snapshot['results'])
    call('/shutdown', {}); process.wait(timeout=10)
finally:
    stop.set(); listener.close()
    for conn in connections: conn.close()
    if process.poll() is None: process.terminate(); process.wait(timeout=10)
    for line in errors: sys.stderr.write(line)
sys.exit(status)
