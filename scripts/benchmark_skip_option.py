"""Full 1GiB synthetic LOCAL-MOCK ABBA comparison; never contacts a proxy/auth service.

2000 async slots, forced 1ms mock delay, no cooldown/device retirement, seed fixed.
Two account distributions distinguish indexing cost from useful skip savings.
Native process CPU/I/O counters are logical process I/O, NOT physical disk traffic.
"""
from pathlib import Path
import argparse, ctypes, hashlib, json, os, queue, statistics, subprocess
import sys, tempfile, threading, time, urllib.request
from ctypes import wintypes as w

root = Path(__file__).resolve().parent.parent
parser = argparse.ArgumentParser()
parser.add_argument('exe')
args = parser.parse_args()
exe = Path(args.exe).resolve()
work = Path(tempfile.mkdtemp(prefix='skip-option-1g-', dir=root/'artifacts'))
token = 'local-synthetic-only-' + 'b'*48
op = urllib.request.build_opener(urllib.request.ProxyHandler({}))
k = ctypes.WinDLL('kernel32', use_last_error=True)
k.OpenProcess.argtypes = [w.DWORD, w.BOOL, w.DWORD]; k.OpenProcess.restype = w.HANDLE
k.CloseHandle.argtypes = [w.HANDLE]
k.GetProcessTimes.argtypes = [w.HANDLE, *([ctypes.POINTER(w.FILETIME)]*4)]

class Io(ctypes.Structure):
    _fields_ = [(n, ctypes.c_ulonglong) for n in
                ('readOperations', 'writeOperations', 'otherOperations',
                 'readBytes', 'writeBytes', 'otherBytes')]
k.GetProcessIoCounters.argtypes = [w.HANDLE, ctypes.POINTER(Io)]

def native(handle):
    values = [w.FILETIME() for _ in range(4)]
    if not k.GetProcessTimes(handle, *[ctypes.byref(v) for v in values]):
        raise ctypes.WinError(ctypes.get_last_error())
    io = Io()
    if not k.GetProcessIoCounters(handle, ctypes.byref(io)):
        raise ctypes.WinError(ctypes.get_last_error())
    return {'cpuMs': sum((v.dwHighDateTime << 32) | v.dwLowDateTime for v in values[2:])/10000,
            **{n: getattr(io, n) for n, _ in io._fields_}}

def emit(v):
    print(json.dumps(v, ensure_ascii=False), flush=True)

def fixture(kind):
    path = work/(kind+'-1GiB.txt')
    digest = hashlib.sha256()
    with path.open('xb') as f:
        for start in range(0, 1048576, 4096):
            rows = []
            for i in range(start, start+4096):
                account = i if kind == 'unique' else i % 1024
                header = f'synthetic{account:08d}----MockOnly{i:08d}'.encode('ascii')
                rows.append(header+b'x'*(1023-len(header))+b'\n')
            body = b''.join(rows); f.write(body); digest.update(body)
    assert path.stat().st_size == 1073741824
    return path, digest.hexdigest()

samples = []
for kind in ('unique', 'repeated1024'):
    source, source_sha = fixture(kind)
    for order, enabled in enumerate((False, True, True, False)):
        data = work/f'{kind}-{order}-data'
        ready = queue.Queue(); errors = []
        host = subprocess.Popen([str(exe), '--serve'],
            env=dict(os.environ, NODE_HOST_TOKEN=token, NODE_DATA_DIR=str(data)),
            stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, encoding='utf-8')
        handle = None
        def read_ready(stream):
            for line in stream:
                if line.startswith('READY '): ready.put(json.loads(line[6:]))
        threading.Thread(target=read_ready, args=(host.stdout,), daemon=True).start()
        threading.Thread(target=lambda: errors.extend(host.stderr.readlines()), daemon=True).start()
        try:
            url = ready.get(timeout=30)['url']
            def call(path, body=None):
                req = urllib.request.Request(url+path,
                    data=None if body is None else json.dumps(body).encode(),
                    headers={'X-Node-Token': token, 'Content-Type': 'application/json'})
                with op.open(req, timeout=60) as response: return json.loads(response.read())
            health = call('/health')
            prepared = call('/files/local', {'path': str(source), 'prepareOnly': True})
            handle = k.OpenProcess(0x1000, False, host.pid); assert handle
            before = native(handle); stamp = time.perf_counter()
            v = call('/files/'+prepared['id']+'/simulate', {
                'concurrency': 2000, 'delayMs': 1, 'useProxyFlow': False,
                'useDevicePool': True, 'deviceMaxUses': 2147483647,
                'deviceCooldownSeconds': 0, 'skipAfterAccountSuccess': enabled,
                'successPercent': 35, 'seed': 20261201, 'validateRowFormat': False})
            observed_memory = observed_threads = observed_peak = 0
            history = []; deadline = stamp+600
            while v['state'] == 'Running':
                assert time.perf_counter() < deadline, 'bounded benchmark deadline exceeded'
                observed_memory = max(observed_memory, v['workingSetBytes'])
                observed_threads = max(observed_threads, v['processThreads'])
                observed_peak = max(observed_peak, v['peakInFlight'])
                history.append({key: v.get(key) for key in
                    ('rowsCommitted','workingSetBytes','processThreads','cpuTotalMs','inFlight')})
                time.sleep(.25); v = call('/files/'+v['id'])
            elapsed = time.perf_counter()-stamp; after = native(handle)
            assert v['state'] == 'Completed' and v['rowsCommitted'] == 1048576, v
            assert v['bytesRead'] == 1073741824 and v['sha256'] == source_sha, v
            skipped = v['counts'].get('Skipped', 0)
            assert (skipped > 0) == (enabled and kind != 'unique')
            assert v['deviceUsesStarted'] == 1048576-skipped
            folder = data/v['resultDirectory']
            io = {key: after[key]-before[key] for key in after}
            cores = io['cpuMs']/(elapsed*1000)
            sample = dict(distribution=kind, order=order, enabled=enabled, pid=host.pid,
                sourceBytes=1073741824, sourceRows=1048576, sourceSha256=source_sha,
                wallSeconds=elapsed, rowsPerSecond=1048576/elapsed, effectiveCpuCores=cores,
                cpuPercentWholeMachine=cores/health['processorCount']*100,
                workingSetPeakBytes=max(observed_memory,v['peakWorkingSetBytes']),
                managedPeakBytes=v['peakManagedBytes'], maxSampledOsThreads=max(observed_threads,v['processThreads']),
                actualPeakInFlight=max(observed_peak,v['peakInFlight']), skipped=skipped,
                devicesRegistered=v['devicesRegistered'], deviceUsesStarted=v['deviceUsesStarted'],
                resultFolderBytes=sum(p.stat().st_size for p in folder.rglob('*') if p.is_file()),
                successDbBytes=sum(p.stat().st_size for p in folder.glob('account-success.sqlite*')),
                successPendingPeak=v.get('accountSuccessPendingPeak',0), nativeProcessIo=io,
                finalState=v['state'], fullSourceHashMatched=True, externalRequests=0)
            assert not errors, errors
            (work/f'{kind}-{order}-samples.json').write_text(json.dumps(history), encoding='utf-8')
            (work/f'{kind}-{order}-final.json').write_text(json.dumps(v,ensure_ascii=False,indent=2),encoding='utf-8')
            samples.append(sample); emit(sample)
            (work/'partial.json').write_text(json.dumps(samples,ensure_ascii=False,indent=2),encoding='utf-8')
        finally:
            if handle: k.CloseHandle(handle)
            host.terminate(); host.wait(timeout=15)
            if errors: sys.stderr.write(''.join(errors))
    with source.open('rb') as f: assert hashlib.file_digest(f,'sha256').hexdigest() == source_sha

summary = {}
for kind in ('unique', 'repeated1024'):
    off = [s for s in samples if s['distribution']==kind and not s['enabled']]
    on = [s for s in samples if s['distribution']==kind and s['enabled']]
    summary[kind] = {
        'offMeanSeconds': statistics.mean(s['wallSeconds'] for s in off),
        'onMeanSeconds': statistics.mean(s['wallSeconds'] for s in on),
        'throughputChangePercent': (statistics.mean(s['rowsPerSecond'] for s in on)/statistics.mean(s['rowsPerSecond'] for s in off)-1)*100,
        'offMeanCpuPercent': statistics.mean(s['cpuPercentWholeMachine'] for s in off),
        'onMeanCpuPercent': statistics.mean(s['cpuPercentWholeMachine'] for s in on),
        'offPeakWorkingSetMiB': max(s['workingSetPeakBytes'] for s in off)/1048576,
        'onPeakWorkingSetMiB': max(s['workingSetPeakBytes'] for s in on)/1048576,
    }
report = dict(exe=str(exe), exeSha256=hashlib.sha256(exe.read_bytes()).hexdigest(),
    work=str(work), logicalProcessors=health['processorCount'], samples=samples, summary=summary,
    options=dict(concurrency=2000,delayMs=1,deviceCooldownSeconds=0,deviceMaxUses=2147483647,successPercent=35),
    scope='Full synthetic 1GiB x 8 runs; local mock only, OFF ON ON OFF per distribution; not real authentication throughput or default cooldown/retirement behavior.',
    limits='CPU is process user+kernel divided by wall and20 logical CPUs; sampled OS thread maximum; process I/O counters include cached/logical I/O, not physical disk; shared-machine cache/scheduling not controlled.',
    externalRequests=0)
out = root/'artifacts/SKIP_OPTION_1G_PERFORMANCE.json'
out.write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf-8')
emit({'report': str(out), 'summary': summary, 'completedRuns': len(samples)})
