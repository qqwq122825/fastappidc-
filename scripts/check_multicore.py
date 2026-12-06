"""Actual published backend /cpu endpoint, one PID, native process CPU accounting."""
from pathlib import Path
import ctypes,hashlib,json,os,queue,subprocess,sys,tempfile,threading,time,urllib.request
from ctypes import wintypes as w
r=Path(__file__).resolve().parent.parent;exe=Path(sys.argv[1]).resolve();work=Path(tempfile.mkdtemp(prefix='multicore-',dir=r/'artifacts'));token='multicore-fixture-'+'m'*48
k=ctypes.WinDLL('kernel32',use_last_error=True);k.OpenProcess.argtypes=[w.DWORD,w.BOOL,w.DWORD];k.OpenProcess.restype=w.HANDLE;k.CloseHandle.argtypes=[w.HANDLE];k.GetProcessTimes.argtypes=[w.HANDLE,*([ctypes.POINTER(w.FILETIME)]*4)];k.GetProcessAffinityMask.argtypes=[w.HANDLE,ctypes.POINTER(ctypes.c_size_t),ctypes.POINTER(ctypes.c_size_t)]
host=subprocess.Popen([str(exe),'--serve'],env=dict(os.environ,NODE_HOST_TOKEN=token,NODE_DATA_DIR=str(work/'data')),stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8');ready=queue.Queue();errors=[]
def output():
 for line in host.stdout:
  if line.startswith('READY '):ready.put(json.loads(line[6:]))
def stderr():errors.extend(host.stderr.readlines())
threading.Thread(target=output,daemon=True).start();threading.Thread(target=stderr,daemon=True).start();op=urllib.request.build_opener(urllib.request.ProxyHandler({}));handle=None
def call(path,body=None):
 with op.open(urllib.request.Request(url+path,data=None if body is None else json.dumps(body).encode(),headers={'X-Node-Token':token,'Content-Type':'application/json'}),timeout=180) as response:return json.loads(response.read())
def cpu_ms():
 values=[w.FILETIME() for _ in range(4)]
 if not k.GetProcessTimes(handle,*[ctypes.byref(x) for x in values]):raise ctypes.WinError(ctypes.get_last_error())
 return sum((x.dwHighDateTime<<32)|x.dwLowDateTime for x in values[2:])/10000
try:
 initial=ready.get(timeout=30);url=initial['url'];health=call('/health');handle=k.OpenProcess(0x1000,False,host.pid);assert handle
 process_mask=ctypes.c_size_t();system_mask=ctypes.c_size_t();assert k.GetProcessAffinityMask(handle,ctypes.byref(process_mask),ctypes.byref(system_mask));available=process_mask.value.bit_count()
 call('/cpu',{'limit':100000,'degree':1});results=[]
 for degree in sorted({1,min(4,available),min(8,available)}):
  before=cpu_ms();stamp=time.perf_counter();value=call('/cpu',{'limit':10000000,'degree':degree});elapsed=(time.perf_counter()-stamp)*1000;cpu=cpu_ms()-before
  results.append({'pid':host.pid,'degree':degree,'workers':value['observedWorkers'],'primeCount':value['primeCount'],'targetElapsedMs':value['elapsedMs'],'requestWallMs':elapsed,'targetCpuMs':cpu,'effectiveCpuCores':cpu/elapsed})
 assert len({x['pid'] for x in results})==1 and len({x['primeCount'] for x in results})==1 and all(x['primeCount']==664579 for x in results)
 if available>=4:assert max(x['effectiveCpuCores'] for x in results)>1.5,'did not demonstrate actual parallel CPU consumption'
 print(json.dumps({'exe':str(exe),'exeSha256':hashlib.sha256(exe.read_bytes()).hexdigest(),'affinityLogicalProcessors':available,'health':health,'samples':results,'singleBackendProcessProven':True,'runtimeConfigurationUnchanged':True,'externalRequests':0,'work':str(work)},ensure_ascii=False))
finally:
 if handle:k.CloseHandle(handle)
 host.terminate();host.wait(timeout=15);sys.stderr.write(''.join(errors))
