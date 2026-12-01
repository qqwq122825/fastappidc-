"""Finite EXE acceptance: synthetic account outcomes, loopback-only network faults.
The non-forwarding provider intercepts every provider request. No account login.
"""
from pathlib import Path
import hashlib, http.server, json, os, queue, socketserver, subprocess, sys, tempfile, threading, time, urllib.request

root = Path(__file__).resolve().parent.parent
exe = Path(sys.argv[1]).resolve()
work = Path(tempfile.mkdtemp(prefix='real-timeout-', dir=root/'artifacts'))
extra, greetings, errors, requests = [], [], [], []
class TCP(socketserver.ThreadingTCPServer):
    daemon_threads = True
    allow_reuse_address = True
class Socks(socketserver.BaseRequestHandler):
    def handle(self):
        self.request.settimeout(8)
        hello = b''
        while len(hello) < 3:
            part = self.request.recv(3-len(hello))
            if not part: return
            hello += part
        greetings.append((self.server.mode, hello.hex()))
        if self.server.mode == 'stall': time.sleep(1.6); return
        self.request.sendall(b'\x05\xff' if self.server.mode == 'reject' else b'\x05\x00')
        while True:
            part = self.request.recv(1024)
            if not part: return
            extra.append(part.hex())
servers = []
for mode in ('good', 'stall', 'reject'):
    server = TCP(('127.0.0.1', 0), Socks); server.mode = mode
    servers.append(server)
    threading.Thread(target=server.serve_forever, daemon=True).start()
good, stall, reject = [f'127.0.0.1:{s.server_address[1]}' for s in servers]
batch = [good]
class Provider(http.server.BaseHTTPRequestHandler):
    def do_GET(self):
        requests.append(self.path)
        body = ('\r\n'.join(batch)+'\r\n').encode()
        self.send_response(200); self.send_header('Content-Length', str(len(body)))
        self.end_headers(); self.wfile.write(body)
    def log_message(self, *args): pass
provider = http.server.ThreadingHTTPServer(('127.0.0.1', 0), Provider)
threading.Thread(target=provider.serve_forever, daemon=True).start()
proxy = f'http://127.0.0.1:{provider.server_address[1]}'
key = 'real-timeout-synthetic-fixture-'+'b'*48
host = None
op = urllib.request.build_opener(urllib.request.ProxyHandler({}))
def call(path, body=None):
    data = json.dumps(body).encode() if body is not None else None
    with op.open(urllib.request.Request(url+path, data=data, headers={'X-Node-Token':key, 'Content-Type':'application/json'}), timeout=30) as response:
        value = response.read(); return json.loads(value) if value else None
def run_case(name, count, addresses, retries=0, percent=20):
    global batch
    batch = addresses
    source = work/(name+'.txt')
    source.write_text(''.join(f'fixture{i}----MockOnly\n' for i in range(count)), encoding='utf-8')
    sha = hashlib.sha256(source.read_bytes()).hexdigest()
    ready = call('/files/local', {'path':str(source), 'prepareOnly':True})
    call('/proxy-api/settings', {'sourceUrl':'http://usapi.udealproxy.com:7777/iplist?fixture=real-timeout&num=1000', 'proxyKind':2, 'concurrency':1, 'retryCount':retries, 'timeoutSeconds':1})
    started = time.monotonic()
    job = call('/files/'+ready['id']+'/simulate', {'concurrency':1, 'delayMs':1, 'useProxyFlow':True, 'debugMode':True, 'successPercent':percent, 'seed':20261201, 'validateRowFormat':False})
    while job['state'] == 'Running':
        assert time.monotonic()-started < 25, job
        time.sleep(.02); job = call('/files/'+job['id'])
    assert (job['state'] == 'Completed' and job['rowsCommitted'] == count) or (name == 'negotiation-rejected' and job['state'] == 'Failed'), job
    page = call('/files/'+job['id']+'/rows?page=1&size=100&category=all')
    trace = call('/files/'+job['id']+'/debug-attempts?offset=0&limit=100')
    assert hashlib.sha256(source.read_bytes()).hexdigest() == sha
    return {'state':job['state'], 'error':job['error'], 'counts':job['counts'], 'elapsedMs':job['elapsedMs'], 'evicted':job['proxyPoolEvicted'], 'attempts':job['proxyHandshakeAttempts'], 'rows':page['rows'] if count == 1 else [], 'trace':trace['items'] if count == 1 else []}
try:
    ready_queue = queue.Queue()
    host = subprocess.Popen([str(exe), '--serve'], env=dict(os.environ, NODE_HOST_TOKEN=key, NODE_DATA_DIR=str(work/'data'), HTTP_PROXY=proxy, HTTPS_PROXY=proxy, ALL_PROXY=proxy, NO_PROXY='127.0.0.1,localhost'), stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding='utf-8')
    def consume():
        for line in host.stdout:
            if line.startswith('READY '): ready_queue.put(json.loads(line[6:]))
    threading.Thread(target=consume, daemon=True).start()
    threading.Thread(target=lambda:errors.extend(host.stderr.readlines()), daemon=True).start()
    url = ready_queue.get(timeout=30)['url']
    healthy = run_case('healthy400', 400, [good])
    timed = run_case('actual-timeout', 1, [stall], percent=100)
    switched = run_case('timeout-then-change-entry', 1, [stall, good], retries=1, percent=100)
    rejected = run_case('negotiation-rejected', 1, [reject], percent=100)
    assert healthy['counts']['PasswordCorrect'] > 0 and healthy['counts']['PasswordIncorrect'] > 0
    assert timed['counts']['Timeout'] == 1 and timed['elapsedMs'] >= 900 and timed['evicted'] == 1
    assert '代理连接超时' in timed['rows'][0]['detail']
    assert switched['counts']['PasswordCorrect'] == 1 and switched['counts']['Timeout'] == 0 and switched['attempts'] == 2 and switched['evicted'] == 1
    assert switched['rows'][0]['proxyAddress'] == good
    assert any(t['outcome'] == 'Timeout' and t['willRetry'] and t['stage'] == 'SOCKS5Handshake' and t['proxyAddress'] == stall for t in switched['trace'])
    assert any(t['outcome'] == 'Connected' and t['attempt'] == 2 and t['proxyAddress'] == good for t in switched['trace'])
    assert all(g[1] == '050100' for g in greetings) and not extra
    passed = healthy['counts']['Timeout'] == 0 and rejected['counts']['Timeout'] == 0 and rejected['counts']['Other'] == 1
    result = {'contract':passed, 'healthy400':healthy, 'actualTimeout':timed, 'changedEntry':switched, 'nonTimeoutFailure':rejected, 'connectCommands':len(extra), 'externalRequests':0, 'scope':'Synthetic accounts + non-forwarding loopback provider/SOCKS greeting only; no real provider or login', 'exeSha256':hashlib.sha256(exe.read_bytes()).hexdigest(), 'work':str(work)}
    call('/shutdown', {}); host.wait(timeout=10)
    assert host.returncode == 0
    print(json.dumps(result, ensure_ascii=False, sort_keys=True))
finally:
    if host is not None and host.poll() is None: host.terminate(); host.wait(timeout=10)
    provider.shutdown(); provider.server_close()
    for server in servers: server.shutdown(); server.server_close()
    for error in errors: sys.stderr.write(error)
sys.exit(0 if passed else 2)
