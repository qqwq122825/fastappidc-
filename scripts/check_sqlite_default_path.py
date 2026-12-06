"""EXE-only cold start: SQLite belongs to EXE/data, not an unrelated process cwd."""
from pathlib import Path
import hashlib,json,os,queue,shutil,sqlite3,subprocess,sys,tempfile,threading,urllib.request
root=Path(__file__).resolve().parent.parent;source=Path(sys.argv[1]).resolve();work=Path(tempfile.mkdtemp(prefix='sqlite-default-path-',dir=root/'artifacts'));folder=work/'exe-only';folder.mkdir();cwd=work/'different-cwd';cwd.mkdir();copy=folder/'NodeController.exe';shutil.copyfile(source,copy)
key='sqlite-default-path-fixture-'+'a'*48;env=dict(os.environ,NODE_HOST_TOKEN=key,DOTNET_ROOT=str(work/'unavailable-runtime'),DOTNET_MULTILEVEL_LOOKUP='0');env.pop('NODE_DATA_DIR',None)
p=subprocess.Popen([str(copy),'--serve'],cwd=cwd,env=env,stdout=subprocess.PIPE,stderr=subprocess.PIPE,text=True,encoding='utf-8');q=queue.Queue();errors=[]
def consume():
 for line in p.stdout:
  if line.startswith('READY '):q.put(json.loads(line[6:]))
threading.Thread(target=consume,daemon=True).start();threading.Thread(target=lambda:errors.extend(p.stderr.readlines()),daemon=True).start();op=urllib.request.build_opener(urllib.request.ProxyHandler({}))
try:
 url=q.get(timeout=30)['url'];db=folder/'data/history.sqlite';assert (folder/'data/tasks').is_dir() and (folder/'data/file-cache').is_dir();assert db.read_bytes().startswith(b'SQLite format 3\0');assert not (cwd/'data').exists()
 # Never request settings: do not load or migrate the user's real legacy credentials.
 request=urllib.request.Request(url+'/health',headers={'X-Node-Token':key})
 with op.open(request,timeout=10) as response:assert json.load(response)['pid']==p.pid
 request=urllib.request.Request(url+'/shutdown',data=b'{}',headers={'X-Node-Token':key,'Content-Type':'application/json'})
 with op.open(request,timeout=10) as response:assert response.status==200
 p.wait(timeout=10);assert p.returncode==0
 with sqlite3.connect(db) as connection:assert connection.execute('PRAGMA quick_check').fetchone()[0]=='ok';assert connection.execute('SELECT count(*) FROM tasks').fetchone()[0]==0
 digest=lambda path:hashlib.file_digest(path.open('rb'),'sha256').hexdigest();assert digest(source)==digest(copy)
 print(json.dumps({'exe_only_start':True,'cwd':str(cwd),'exe_copy':str(copy),'database':str(db),'database_belongs_to_exe':True,'cwd_data_created':False,'sqlite_integrity':'ok','settings_read':False,'source_exe_sha256':digest(source),'exit':p.returncode},ensure_ascii=False))
finally:
 if p.poll() is None:p.terminate();p.wait(timeout=10)
 for line in errors:sys.stderr.write(line)
