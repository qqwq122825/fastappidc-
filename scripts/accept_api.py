"""Finite local integration tests against the actual packaged EXE. No Google requests."""
import argparse
import json
import os
from pathlib import Path
import queue
import socket
import subprocess
import threading
import time
import urllib.error
import urllib.request
import uuid

root = Path(__file__).resolve().parent.parent
parser = argparse.ArgumentParser()
parser.add_argument('--exe', default=str(root / 'artifacts/ttl-debug-win-x64/NodeController.exe'))
args = parser.parse_args()
admin = 'fixture-admin-' + 'a' * 32
alice = 'fixture-alice-' + 'b' * 32
self_password = 'mtx123'
bob = 'fixture-bob-' + 'c' * 32
passed = 0

def check(condition, description):
    global passed
    if not condition:
        raise AssertionError(description)
    passed += 1
    print('PASS ' + description, flush=True)

with socket.socket() as candidate:
    candidate.bind(('127.0.0.1', 0))
    http_port = candidate.getsockname()[1]
env = os.environ.copy()
env.update(DOTNET_ROOT=str(root / 'artifacts/no-external-runtime'), DOTNET_MULTILEVEL_LOOKUP='0')
data_dir = root / 'artifacts/api-fixture-data' / uuid.uuid4().hex
env['NODE_DATA_DIR'] = str(data_dir)
env.update(NODE_HOST_TOKEN=admin,
           NODE_REMOTE_USERS=json.dumps({'self': self_password, 'alice': alice, 'bob': bob}))
process = subprocess.Popen([args.exe, '--serve', '--external', '--http-port', str(http_port)], env=env,
                           stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding='utf-8')
lines = queue.Queue()
stdout, stderr = [], []
def consume(stream, target, ready=False):
    for line in stream:
        target.append(line.rstrip())
        if ready and line.startswith('READY '):
            lines.put(json.loads(line[6:]))
threading.Thread(target=consume, args=(process.stdout, stdout, True), daemon=True).start()
threading.Thread(target=consume, args=(process.stderr, stderr), daemon=True).start()
opener = urllib.request.build_opener(urllib.request.ProxyHandler({}))

def request(url, key=None, method='GET', data=None, origin=None, client='web'):
    headers = {'X-Node-Client': client}
    if key is not None:
        headers['X-Node-Token'] = key
    if origin is not None:
        headers['Origin'] = origin
    if data is not None:
        headers['Content-Type'] = 'application/json'
        data = json.dumps(data).encode()
    call = urllib.request.Request(url, data=data, headers=headers, method=method)
    try:
        with opener.open(call, timeout=20) as response:
            body = response.read().decode('utf-8')
            return response.status, json.loads(body) if response.headers.get_content_type() == 'application/json' and body else body
    except urllib.error.HTTPError as error:
        return error.code, error.read().decode('utf-8')

try:
    ready = lines.get(timeout=30)
    local = ready['url'].rstrip('/')
    remote = f'http://127.0.0.1:{http_port}'
    print('Host readiness ' + json.dumps({'url': local, 'pid': ready['pid'], 'httpPort': http_port}), flush=True)
    page_code, page_html = request(local + '/')
    check(page_code == 200, 'embedded HTML served by packaged EXE')
    check(('SOCKS5' in page_html and ('id="mockProxyFlow"' in page_html or '<option value="2">SOCKS5</option>' in page_html)) and '<option value="1">HTTP CONNECT</option>' not in page_html,
          'packaged HTML offers SOCKS5 nodes only, no HTTP proxy option')
    check('poolTextForm' not in page_html and 'poolUseButton' not in page_html, 'packaged primary UI contains no manual-text or node-picking controls')
    check("window.confirm('此 HTTP API" not in page_html, 'packaged web Test action has no extra HTTP plaintext confirmation')
    check('id="concurrency" type="number" min="1" max="20"' not in page_html and 'concurrency>20' not in page_html,
          'packaged web UI has no old twenty-concurrency maximum')
    check('nodes.slice(0,20)' not in page_html and 'rows.size>=20' not in page_html,
          'packaged web result table is not truncated to twenty rows')
    check('id="sourceUrl" type="text"' in page_html, 'API URL is visible plaintext by default')
    check(request(local + '/health')[0] == 401, 'unauthenticated API rejected: 401')
    check(request(local + '/health', 'invalid')[0] == 401, 'wrong key rejected: 401')
    code, health = request(local + '/health', admin)
    check(code == 200 and health['pid'] == process.pid, 'local admin health and exact backend PID')
    check(request(local + '/health', admin, origin='https://attacker.invalid')[0] == 403, 'cross-origin request rejected: 403')
    check(request(remote + '/health', self_password)[0] == 200, 'simple password mtx123 authenticates over opt-in external HTTP, no certificate')
    check(request(remote + '/health', alice)[0] == 200, 'Alice independently authenticated')
    check(request(remote + '/health', bob)[0] == 200, 'Bob independently authenticated')
    check(request(remote + '/health', admin)[0] == 401, 'admin key cannot authenticate on external listener')
    check(request(local + '/health', alice)[0] == 401, 'remote user key cannot authenticate on admin listener')
    check(request(remote + '/shutdown', alice, 'POST')[0] == 403, 'remote user cannot stop service: 403')
    check(request(remote + '/status', alice)[0] == 204 and request(remote + '/status', bob)[0] == 204, 'empty user histories independently return 204')
    check(request(local + '/proxy-api/settings')[0] == 401, 'saved API configuration requires authentication')
    code, settings = request(local + '/proxy-api/settings', admin)
    check(code == 200 and settings['concurrency'] == 20 and settings['sourceUrl'] == '', 'API settings default to empty URL and concurrency 20')
    check(settings['proxyKind'] == 2, 'node proxy protocol defaults to SOCKS5')
    check(settings['retryCount'] == 0 and settings['timeoutSeconds'] == 15, 'default retry0 and per-attempt timeout15')
    configured = {'sourceUrl':'http://usapi.udealproxy.com:7777/iplist?password=fixture-secret-only&num=200','proxyKind':2,'concurrency':2000,'retryCount':2,'timeoutSeconds':7}
    code, saved = request(local + '/proxy-api/settings', admin, 'POST', configured, client='native')
    check(code == 200 and saved['saved'], 'save API settings succeeds without extraction')
    check(request(local + '/proxy-api/settings', admin, 'POST', dict(configured,proxyKind=1))[0] == 400,
          'primary API workflow rejects HTTP node protocol; SOCKS5 only')
    check(request(remote + '/proxy-api/settings', self_password)[1] == configured, 'personal web reads exactly the settings saved by native')
    check(request(local + '/proxy-api/settings', admin, 'POST', dict(configured,retryCount=6))[0] == 400, 'retry budget above five rejected')
    check(request(local + '/proxy-api/settings', admin, 'POST', dict(configured,timeoutSeconds=0))[0] == 400, 'nonpositive timeout rejected')
    check(request(remote + '/proxy-api/settings', alice)[1]['sourceUrl'] == '', 'separate user cannot read personal API credentials')
    blobs = list(data_dir.rglob('*.json'))
    check(len(blobs) == 1 and json.loads(blobs[0].read_text(encoding='utf-8')) == configured,
          'API settings are portable plaintext JSON with original URL/query unchanged')
    check(request(local + '/proxy-api/test', admin, 'POST', dict(configured,concurrency=0))[0] == 400, 'API test rejects zero concurrency before extraction')
    check(request(local + '/proxy-api/test', admin, 'POST', dict(configured,sourceUrl=''))[0] == 400, 'API test rejects empty URL before extraction')
    check(request(local + '/proxy-api/test', admin, 'POST', dict(configured,sourceUrl='http://127.0.0.1:1/iplist'))[0] == 400,
          'API test rejects unapproved private extraction URL without network access')
    check(request(local + '/activity', admin)[1]['networkBusy'] is False, 'save and rejected tests never start network checks')
    check(request(local + '/activity')[0] == 401, 'shared activity requires authentication')
    code, activity = request(local + '/activity', admin)
    check(code == 200 and not activity['networkBusy'] and not activity['cpuBusy'], 'shared activity initially idle')
    check(not any(key in activity for key in ('owner','password','results','proxyAddress')), 'global activity exposes no private input/result')
    ports = [8546,8610,8625,8641,8694,8754,8768,8810,8818,8837]
    nodes_text = '\n'.join('137.184.119.209:' + str(port) for port in ports)
    code, imported = request(local + '/proxy-pool/import', admin, 'POST', {'text':nodes_text,'proxyKind':1}, client='native')
    check(code == 200 and imported['added'] == 10 and imported['total'] == 10, 'ten supplied endpoint fixtures imported without probing')
    check(len(request(remote + '/proxy-pool', self_password)[1]['nodes']) == 10, 'native and personal web password share exact pool')
    check(len(request(remote + '/proxy-pool', alice)[1]['nodes']) == 0, 'independent user pool remains private')
    code, duplicate = request(remote + '/proxy-pool/import', self_password, 'POST', {'text':nodes_text,'proxyKind':1})
    check(code == 200 and duplicate['added'] == 0 and duplicate['duplicates'] == 10, 'web import deduplicates native pool nodes')
    code, whitelist = request(local + '/proxy-pool/import', admin, 'POST', {'text':'白名单不存在103.151.173.96','proxyKind':1})
    check(code == 200 and whitelist['outcome'] == 'WhitelistRequired' and whitelist['requiredIp'] == '103.151.173.96' and whitelist['total'] == 10,
          'whitelist error returns exact required IP and preserves ten-node pool')
    check(request(local + '/proxy-pool/import', admin, 'POST', {'sourceUrl':'http://127.0.0.1:1/iplist','proxyKind':1})[0] == 400,
          'invalid extraction source rejected without fetch')
    invalid = dict(runId='invalid-bounds', count=0, concurrency=1, proxyKind=0, checkExitIp=False)
    check(request(remote + '/start', alice, 'POST', invalid)[0] == 400, 'nonpositive batch rejected before execution: 400')
    payload = dict(runId='alice-loopback-proxy', count=1, concurrency=1, timeoutSeconds=2,
                   proxyKind=1, proxyAddress='http://127.0.0.1:1', username='fixture', password='not-a-real-secret', checkExitIp=False)
    code, batch = request(remote + '/start', alice, 'POST', payload)
    check(code == 200, 'Alice can start one finite closed-loopback-proxy negative test')
    code, active = request(local + '/activity', admin, client='native')
    check(code == 200 and active['networkBusy'] and active['networkClient'] == 'Web', 'native observer sees web task in progress')
    other = dict(payload, runId='native-duplicate-denied')
    check(request(local + '/start', admin, 'POST', other, client='native')[0] == 409, 'backend blocks native duplicate while web task is active')
    deadline = time.monotonic() + 10
    while time.monotonic() < deadline:
        code, result = request(remote + '/status', alice)
        if code == 200 and result['state'] in ('Completed', 'Failed', 'Cancelled', 'EnvironmentLimited'):
            break
        time.sleep(.05)
    check(result['state'] == 'Failed' and result['failed'] == 1 and len(result['results']) == 1,
          'closed proxy produces one Failed terminal result, no direct fallback')
    check(request(remote + '/status', bob)[0] == 204, 'Bob cannot read Alice task/status')
    cancel_code, _ = request(remote + '/cancel', bob, 'POST')
    check(cancel_code in (204, 404), 'Bob cannot cancel Alice task')
    check('not-a-real-secret' not in json.dumps(result), 'proxy password absent from snapshots and logs')
    check(result['proxyKind'] == 1 and result['proxyAddress'] == '127.0.0.1:1', 'structured route metadata contains entry, not an invented exit')
    # One explicit finite negative batch after the global cooldown; never contacts Google.
    time.sleep(5.1)
    native = dict(payload, runId='native-loopback-proxy')
    code, _ = request(local + '/start', admin, 'POST', native, client='native')
    check(code == 200, 'native client starts the same shared network engine')
    code, active = request(remote + '/activity', self_password)
    check(code == 200 and active['networkBusy'] and active['networkClient'] == 'Native', 'web observer sees native task in progress')
    code, own = request(remote + '/status', self_password)
    check(code == 200 and own['runId'] == native['runId'], 'personal web sees exact native runId and shared result state')
    check(request(remote + '/start', self_password, 'POST', dict(native,runId='web-duplicate-denied'))[0] == 409,
          'backend blocks web duplicate while native task is active')
    check(request(local + '/start', admin, 'POST', native, client='native')[0] == 200, 'duplicate same runId is idempotent')
    check(request(remote + '/cancel', self_password, 'POST')[0] == 200, 'personal web can cancel its shared native task')
    deadline = time.monotonic() + 5
    while time.monotonic() < deadline:
        code, active = request(local + '/activity', admin)
        if not active['networkBusy']: break
        time.sleep(.05)
    check(not active['networkBusy'], 'both clients observe shared task returning to idle')
    time.sleep(5.1)
    reservations = []
    try:
        nodes = []
        for _ in range(20):
            sock = socket.socket(); sock.bind(('127.0.0.1',0)); reservations.append(sock)
            nodes.append({'proxyKind':2,'address':'127.0.0.1:' + str(sock.getsockname()[1])})
        batch20 = dict(runId='twenty-closed-local-node-fixtures',count=20,concurrency=20,timeoutSeconds=1,checkExitIp=False,proxyKind=2,proxyNodes=nodes)
        code, _ = request(local + '/start', admin, 'POST', batch20, client='native')
        check(code == 200, 'actual packaged Host accepts twenty independent node fixtures')
        deadline = time.monotonic() + 10
        while time.monotonic() < deadline:
            code, negative20 = request(remote + '/status', self_password)
            if negative20['state'] in ('Completed','Failed','Cancelled','EnvironmentLimited'): break
            time.sleep(.05)
        check(len(negative20['proxyNodes']) == 20 and len(negative20['results']) == 20, 'shared snapshot has twenty node identities and twenty terminals')
        check(len({item['proxyAddress'] for item in negative20['results']}) == 20 and negative20['failed'] == 20,
              'twenty closed local proxies fail independently, never Direct success')
        check(all(item['exitIp'] == '' for item in negative20['results']), 'failed nodes never receive a fabricated shared exit IP')
        check(0 < negative20['peakInFlight'] <= 20, 'observed node-workflow peak bounded by twenty, not claimed as real Google peak')
        print('NODE_BATCH_LOCAL_NEGATIVE ' + json.dumps({'total':20,'failed':negative20['failed'],'nodePeak':negative20['peakInFlight']}), flush=True)
    finally:
        for sock in reservations: sock.close()
    time.sleep(5.1)
    retry_fixture = dict(runId='retry-timeout-loopback',count=1,concurrency=1,timeoutSeconds=1,retryCount=1,checkExitIp=False,proxyKind=2,
                         proxyNodes=[{'proxyKind':2,'address':'127.0.0.1:1'}])
    code, _ = request(local + '/start', admin, 'POST', retry_fixture)
    check(code == 200, 'real Host accepts retry/timeout task settings')
    deadline = time.monotonic() + 10
    while time.monotonic() < deadline:
        _, retry_state = request(local + '/status', admin)
        if retry_state['state'] in ('Failed','Completed','Cancelled','EnvironmentLimited'): break
        time.sleep(.03)
    check(retry_state['retryCount'] == 1 and retry_state['timeoutSeconds'] == 1, 'snapshot records applied retry/timeout values')
    check(retry_state['results'][0]['googleAttempts'] == 2 and retry_state['results'][0]['exitAttempts'] == 0,
          'real Host retries closed proxy exactly once, never queries exit after Google failure')
    for degree in sorted({1, min(4, health['processorCount'])}):
        code, cpu = request(remote + '/cpu', alice, 'POST', {'limit': 1_000_000, 'degree': degree})
        check(code == 200 and cpu['primeCount'] == 78498, f'CPU degree={degree} exact prime count: 78498')
        print('CPU_OBSERVED ' + json.dumps(cpu, sort_keys=True), flush=True)
    check(request(remote + '/cpu', bob, 'POST', {'limit': 100, 'degree': health['processorCount'] + 1})[0] == 400,
          'CPU degree exceeding available processors rejected')
    check(request(local + '/shutdown', admin, 'POST')[0] == 200, 'local admin can gracefully shut down')
    process.wait(timeout=10)
    check(process.returncode == 0, 'backend graceful exit: 0')
    # Seed an isolated legacy file, then remove only this fake JSON to test migration.
    # No actual user configuration is read or changed.
    plain_path = list(data_dir.rglob('*.json'))[0]
    legacy_path = plain_path.with_suffix('.bin')
    seed_script = '''Add-Type -AssemblyName System.Security;
$path = 'FILE_PATH'; $sha=[Security.Cryptography.SHA256]::Create();
$entropy=$sha.ComputeHash([Text.Encoding]::UTF8.GetBytes('NodeController.ProxyApiSettings.v1|self'));
$settings=Get-Content -LiteralPath 'PLAIN_PATH' -Raw | ConvertFrom-Json; $settings.proxyKind=1;
$bytes=[Text.Encoding]::UTF8.GetBytes(($settings | ConvertTo-Json -Compress));
$protected=[Security.Cryptography.ProtectedData]::Protect($bytes,$entropy,[Security.Cryptography.DataProtectionScope]::CurrentUser);
[IO.File]::WriteAllBytes($path,$protected); Write-Output 'LEGACY_FIXTURE_PROTOCOL=HTTP';'''.replace('FILE_PATH',str(legacy_path).replace("'","''")).replace('PLAIN_PATH',str(plain_path).replace("'","''"))
    seeded = subprocess.run(['powershell.exe','-NoProfile','-Command',seed_script],capture_output=True,text=True)
    check(seeded.returncode == 0, 'isolated legacy HTTP configuration fixture encrypted successfully')
    legacy_bytes = legacy_path.read_bytes()
    plain_path.unlink()
    first_pid = process.pid
    process = subprocess.Popen([args.exe,'--serve'], env=env, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding='utf-8')
    threading.Thread(target=consume, args=(process.stdout, stdout, True), daemon=True).start()
    threading.Thread(target=consume, args=(process.stderr, stderr), daemon=True).start()
    restart_ready = lines.get(timeout=30)
    local = restart_ready['url'].rstrip('/')
    check(process.pid != first_pid, 'configuration persistence checked in a new backend process')
    check(request(local + '/proxy-api/settings', admin)[1] == configured, 'restart preserves API URL/concurrency and migrates legacy HTTP nodes to SOCKS5')
    check(json.loads(plain_path.read_text(encoding='utf-8')) == configured and legacy_path.read_bytes() == legacy_bytes,
          'legacy migration creates portable plaintext JSON and leaves original encrypted bytes unchanged')
    check(request(local + '/shutdown', admin, 'POST')[0] == 200, 'restarted backend shuts down normally')
    process.wait(timeout=10)
    check(process.returncode == 0, 'restarted backend exit: 0')
    # Copy only the plaintext JSON into a new data directory; no DPAPI file travels.
    portable_data = root / 'artifacts/api-portable-fixture-data' / uuid.uuid4().hex
    portable_path = portable_data / 'settings' / plain_path.name
    portable_path.parent.mkdir(parents=True)
    portable_path.write_bytes(plain_path.read_bytes())
    env['NODE_DATA_DIR'] = str(portable_data)
    process = subprocess.Popen([args.exe,'--serve'], env=env, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding='utf-8')
    threading.Thread(target=consume, args=(process.stdout, stdout, True), daemon=True).start()
    threading.Thread(target=consume, args=(process.stderr, stderr), daemon=True).start()
    local = lines.get(timeout=30)['url'].rstrip('/')
    check(request(local + '/proxy-api/settings', admin)[1] == configured, 'JSON-only portable copy loads exact settings in a fresh backend')
    check(not list(portable_data.rglob('*.bin')), 'portable configuration needs no encrypted DPAPI file')
    check(request(local + '/shutdown', admin, 'POST')[0] == 200, 'portable backend shuts down normally')
    process.wait(timeout=10)
    check(process.returncode == 0, 'portable backend exit: 0')
    print(f'RESULT integration passed={passed} failed=0; real remote device and Google NOT_RUN', flush=True)
finally:
    if process.poll() is None:
        process.terminate()
        process.wait(timeout=10)
    (root / 'artifacts/api-host.stdout.txt').write_text('\n'.join(stdout), encoding='utf-8')
    (root / 'artifacts/api-host.stderr.txt').write_text('\n'.join(stderr), encoding='utf-8')
