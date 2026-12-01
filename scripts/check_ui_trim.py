"""Observe native layout contract and actual served header; isolated local host only."""
from pathlib import Path
import json,os,queue,subprocess,sys,tempfile,threading,urllib.request

exe=Path(sys.argv[1]).resolve()
work=Path(tempfile.mkdtemp(prefix='ui-trim-',dir=Path(__file__).resolve().parent.parent/'artifacts'))
p=subprocess.run([str(exe),'--device-ui-contract','--screenshot',str(work/'native.png')],capture_output=True,text=True,encoding='utf-8',timeout=30)
assert p.returncode==0,(p.stdout,p.stderr)
native=json.loads(p.stdout)
token='ui-trim-local-fixture-'+'t'*40
host=subprocess.Popen([str(exe),'--serve'],env=dict(os.environ,NODE_HOST_TOKEN=token,NODE_DATA_DIR=str(work/'data')),stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8')
ready=queue.Queue();errors=[]
def output():
 for line in host.stdout:
  if line.startswith('READY '):ready.put(json.loads(line[6:]))
def stderr():
 errors.extend(host.stderr.readlines())
threading.Thread(target=output,daemon=True).start();threading.Thread(target=stderr,daemon=True).start()
try:
 url=ready.get(timeout=30)['url']
 op=urllib.request.build_opener(urllib.request.ProxyHandler({}))
 with op.open(urllib.request.Request(url+'/',headers={'X-Node-Token':token}),timeout=15) as response:html=response.read().decode('utf-8')
 result={'nativeHeaderBrandMounted':native.get('headerBrandMounted'),'nativeHideLinkMounted':native.get('hideLinkMounted'),'webHeaderBrandMounted':'<div class="brand">' in html,'webHideLinkMounted':'id="showSourceButton"' in html,'apiPlaintext':'id="sourceUrl" type="text"' in html,'screenshot':str(work/'native.png'),'externalRequests':0}
 print(json.dumps(result,ensure_ascii=False))
 passed=result['nativeHeaderBrandMounted'] is False and result['nativeHideLinkMounted'] is False and not result['webHeaderBrandMounted'] and not result['webHideLinkMounted'] and result['apiPlaintext']
finally:
 host.terminate();host.wait(timeout=15)
 sys.stderr.write(''.join(errors))
sys.exit(0 if passed else 2)
