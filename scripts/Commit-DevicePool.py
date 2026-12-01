"""Freeze the tested device/verification module transaction and stable four roles."""
from pathlib import Path
import hashlib,json,os,shutil,subprocess,sys,tempfile,zipfile
r=Path(__file__).resolve().parent.parent;a=r/'artifacts';t=a/'transaction';exe=a/'device-pool-win-x64/NodeController.exe';baseline=t/'BASELINE_DEVICE_POOL.exe';original=t/'ORIGINAL_ARCHIVE.zip';candidate=t/'MODIFIED_FILE.zip';patch=t/'DIFF_FILE.patch';verification=t/'VERIFICATION.txt';rollback=t/'ROLLBACK.sh';records=[]
def sha(p):
 with p.open('rb') as f:return hashlib.file_digest(f,'sha256').hexdigest()
def run(label,args,expected=0,cwd=r):
 p=subprocess.run([str(x) for x in args],cwd=cwd,capture_output=True,text=True,encoding='utf-8',errors='replace',timeout=180);records.append({'label':label,'cwd':str(cwd),'command':[str(x) for x in args],'stdout':p.stdout,'stderr':p.stderr,'exit':p.returncode});print(label+'='+str(p.returncode),flush=True);assert p.returncode==expected,records[-1];return p
assert sha(baseline)=='b97c3669ce01a7fc1610c3434c6a2191d3b2b9fb112fa6a312bd6cdd9c83aa9b'
before=json.loads(run('BASELINE',[sys.executable,r/'scripts/check_device_pool.py',baseline],2).stdout)
after=json.loads((a/'device.final-modified.stdout.txt').read_text(encoding='utf-8-sig'));assert after['devicePoolContract'] and after['exeSha256']==sha(exe)
assert 'RESULT total=73 passed=73 failed=0' in (a/'device.batch-tests.stdout.txt').read_text(encoding='utf-8-sig')
assert 'RESULT integration passed=81 failed=0' in (a/'device.api.stdout.txt').read_text(encoding='utf-8-sig')
node=Path(os.environ['USERPROFILE'])/'.cache/codex-runtimes/codex-primary-runtime/dependencies/node/bin/node.exe'
run('HTML11_COLUMNS_AND_DEVICE6OF30',[node,r/'scripts/check_workspace_ui.js',r/'src/Node.Host/wwwroot/index.html',r/'src/Node.Host/wwwroot/file-io.js'])
native=json.loads(run('NATIVE11_COLUMNS',[exe,'--device-ui-contract','--screenshot',a/'device-main-preview.png']).stdout)
assert native['layout']['dataColumnTitles']==['#','账号','密码','状态','设备ID','使用','HTTP','业务码','Web复核','原因','超时详情']
run('NATIVE_HISTORY_SNAPSHOT',[exe,'--history-ui-contract','--screenshot',a/'device-history-preview.png'])
script=rollback.read_text(encoding='utf-8');marker='# DEVICE_POOL_ROLLBACK'
if marker not in script:
 branch='''# DEVICE_POOL_ROLLBACK
if [ "${1-}" = --device-pool-exe ]; then
  [ "$#" -eq 2 ] || { echo 'Usage: ROLLBACK.sh --device-pool-exe TARGET_COPY' >&2; exit 2; }
  here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd); target=$2
  [ -f "$target" ] || { echo 'Target copy must exist' >&2; exit 2; }
  [ "$target" -ef "$here/BASELINE_DEVICE_POOL.exe" ] && { echo 'Refusing baseline overwrite' >&2; exit 2; }
  tmp="${target}.rollback.$$"; trap 'rm -f -- "$tmp"' EXIT HUP INT TERM
  cp -- "$here/BASELINE_DEVICE_POOL.exe" "$tmp"
  if command -v sha256sum >/dev/null 2>&1; then actual=$(sha256sum "$tmp" | cut -d ' ' -f 1); else actual=$(shasum -a 256 "$tmp" | cut -d ' ' -f 1); fi
  [ "$actual" = BASELINE_SHA ] || { echo 'Baseline hash mismatch' >&2; exit 1; }
  mv -f -- "$tmp" "$target"; echo "ROLLBACK_SHA256=$actual"; exit 0
fi
'''.replace('BASELINE_SHA',sha(baseline))
 rollback.write_text(script.replace('set -eu\n','set -eu\n'+branch,1),encoding='utf-8',newline='\n')
bash='C:/Program Files/Git/bin/bash.exe';restored=t/'rollback-device-pool-copy.exe';shutil.copy2(exe,restored);run('ROLLBACK_SYNTAX',[bash,'-n',rollback.as_posix()]);run('ROLLBACK_EXECUTE',[bash,rollback.as_posix(),'--device-pool-exe',restored.as_posix()]);assert sha(restored)==sha(baseline)
undo=json.loads(run('ROLLBACK',[sys.executable,r/'scripts/check_device_pool.py',restored],2).stdout)
report={'baseline':before,'modified':after,'rollback':undo,'baselineExeSha256':sha(baseline),'exeSha256':sha(exe),'restoredSha256':sha(restored),'unit':73,'api':81,'knownOpenIoIssues':['Slow downloads still hold the preexisting global file request lock.','History deletion still leaves preexisting export caches/tickets.'],'scope':'Mock registration/baseid/HTTP/business results only; no real device/account request.10GiB input was tested in a finite4s accelerated local window, not full validation throughput.'}
(a/'DEVICE_POOL_RESULT.json').write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf-8')
state_path=r/'WORKSPACE_STATE.json';state=json.loads(state_path.read_text(encoding='utf-8'));state.update(current_task='P1-A.DEVICE_POOL_MODULAR_VERIFICATION',last_confirmed_result='73/73unit81/81API PASS; owner-scoped sticky device leases, cancel/EOF return without reset,7/15 reuse, retire15/no16, random1..3s baseid, per-row6/30 across restart;11 columns and explicit mock HTTP/business codes.200 concurrency10GiB finite window PASS after async batched device catalogue; same4roles and rollback exact. Known download-lock/export-cache IO issues remain open.',next_executable_action='User closes old EXE and replaces it in its original runtime directory, preserving data. Separate follow-up should fix the two recorded IO issues; no automatic real-account requests.',modified_exe_sha256=sha(exe),server_package_sha256=sha(a/'NodeController-server-win-x64.zip'))
state['device_pool_contract']={'status':'IMPLEMENTED_LOCAL_VERIFIED','exe':str(exe),'deviceMaxUsesDefault':15,'registration':'worker rents first; otherwise cancellable mock1..3s random baseid','lease':'exclusive sticky per worker; returned on EOF/cancel only after verifier exits; usage preserved across tasks','scope':'owner-scoped host memory; backend restart creates a new pool','indexBytesPerRow':60,'deviceSidecar':'version1,12B catalogID/used/limit snapshot','responseEvidence':'version1,8B offset plus bounded/deduplicated templates; no credentials','columns':native['layout']['dataColumnTitles'],'modulesDoc':str(r/'VERIFICATION_MODULES.txt'),'unit':73,'api':81,'report':str(a/'DEVICE_POOL_RESULT.json'),'knownOpenIoIssues':report['knownOpenIoIssues']}
state_path.write_text(json.dumps(state,ensure_ascii=False,indent=2),encoding='utf-8')
header='# 最新交付：模块化设备池、模拟响应及11列结果（2026-12-01）\n\nEXE：`'+str(exe)+'`，SHA256 `'+sha(exe)+'`。73/73单元、81/81 API通过。设备次数默认15，不是设备数量；工作槽先取池、无设备模拟注册1..3s并生成随机baseid，持续复用，耗尽淘汰；EOF/终止归还且不清零，暂停持有。结果是每行6/30快照，重启历史保持。\n\n接口交接：`D:\\c#gsa\\VERIFICATION_MODULES.txt`。注册器/验证器/响应映射/设备池/有界批量目录写入已独立。结果表为#、账号、密码、状态、设备ID、使用、HTTP、业务码、Web复核、原因、超时详情。HTTP/业务码为模拟，Web复核未执行；刷新按钮和主区冗长格式/路径已移除。\n\n200并发逐设备同步SQLite写入曾出现状态请求超时，改为有界异步批量目录后，真实10GiB输入的有限窗口暂停/终止复测通过（不是全量账号验证）。此前慢下载全局锁、删除历史残留导出缓存两项IO问题仍待修。升级先关闭旧程序，覆盖原运行目录EXE并保留data；不得把新构建目录里的空data当原历史。\n\n---\n\n'
current=r/'CURRENT_PROJECT.md';current.write_text(header+current.read_text(encoding='utf-8-sig'),encoding='utf-8');log=r/'PROJECT_LOG.md';log.write_text(log.read_text(encoding='utf-8-sig').rstrip()+'\n\n'+header.rstrip()+'\n',encoding='utf-8')
readme=r/'README.md';text=readme.read_text(encoding='utf-8').replace('artifacts/history-export-win-x64','artifacts/device-pool-win-x64');text+='\n## 模块化设备与验证接口\n\n主UI开启设备池：工作槽先借、缺少则模拟注册1..3秒；设备次数默认15，持续持有到用尽，停止后归还且保留次数。结果表11列含设备ID/6/30、模拟HTTP及业务码；Web复核未执行。接口和同事接手入口见`D:/c#gsa/VERIFICATION_MODULES.txt`。新模式固定索引60B/行加有界证据正文；原TXT不复制，10GiB输入仍单独保存在test-inputs，不纳入Git。此前审查的下载锁和删除导出缓存问题仍待修。\n';readme.write_text(text,encoding='utf-8')
assert sha(original)=='6b71caa043d319eb31930841949b630518f6f8c25172cc98016cae53c95ef3e9'
with zipfile.ZipFile(candidate) as z:members={i.filename:z.read(i.filename) for i in z.infolist() if not i.is_dir()}
for p in r.iterdir():
 if p.is_file() and p.suffix.lower() in ('.md','.txt','.json','.slnx','.props','.cmd'):members[p.name]=p.read_bytes()
for directory in ('src','tests','scripts','fixtures'):
 for p in (r/directory).rglob('*'):
  if p.is_file() and not any(x in ('bin','obj','__pycache__') for x in p.relative_to(r).parts):members[p.relative_to(r).as_posix()]=p.read_bytes()
for name in ('NodeController.exe','README.txt','SHA256SUMS.txt'):members['release/'+name]=(exe.parent/name).read_bytes()
members['release/VERIFICATION_MODULES.txt']=(r/'VERIFICATION_MODULES.txt').read_bytes();temp=candidate.with_suffix('.zip.tmp')
with zipfile.ZipFile(temp,'w',zipfile.ZIP_DEFLATED,compresslevel=6) as z:
 for name,body in sorted(members.items()):z.writestr(name,body)
os.replace(temp,candidate)
work=Path(tempfile.mkdtemp(prefix='device-patch-',dir=t));run('DIFF_INIT',['git','init','-q',work]);shutil.copy2(original,work/'project.zip');run('DIFF_INDEX',['git','-c','core.autocrlf=false','add','--','project.zip'],cwd=work);shutil.copy2(candidate,work/'project.zip');run('EXACT_BINARY_DIFF',['git','-c','core.autocrlf=false','diff','--binary','--output='+str(patch),'--','project.zip'],cwd=work);shutil.copy2(original,work/'project.zip');run('PATCH_RECONSTRUCT',['git','apply','--binary',patch],cwd=work);assert sha(work/'project.zip')==sha(candidate)
source_diff=run('SOURCE_DIFF',['git','diff','--','src','tests','scripts','VERIFICATION_MODULES.txt']);(t/'DEVICE_POOL_SOURCE.diff').write_text(source_diff.stdout,encoding='utf-8')
body=['\nLATEST DEVICE POOL / MODULAR VERIFICATION TRANSACTION',json.dumps(report,ensure_ascii=False,indent=2),'Changed symbols: IDeviceRegistrar.RegisterAsync/RetireAsync, IAccountVerifier.VerifyAsync, MockResponseMapper.For, DevicePool.RentAsync/Lease.BeginUse/DisposeAsync, DeviceCatalogue batched persistence, AccountRecord.ReadCredentialsAsync, VerificationEvidenceStore, DataFileWorkspace constructor injection/worker/row sidecars, native+HTML11-column tables.','BASELINE=device contract absent(exit2). MODIFIED=pool reuse/limit/cancellation/history snapshots/mock200/compact UI PASS(exit0). ROLLBACK=contract absent again(exit2), restored EXE hash exact; candidate EXE remained changed.','CORRECTIONS=Schema build first exited1 CS0136 due local skip shadowing page offset; renamed to bomSkip and rebuilt0. Initial200-concurrency10GiB probe got a connection reset; diagnostic rerun retained host logs and showed host alive with30s request timeout while synchronous per-device catalogue writes contended with state persistence. Replaced with bounded async DeviceCatalogue and batched SQLite transactions; unchanged200-concurrency scenario now completed pause/resume/terminate, including6462 committed rows in the recorded4s forced1ms window. This is a correctness/responsiveness regression check, not full10GiB throughput or real device/login acceptance. Original failure stdout/stderr retained. No other claim that the two earlier IO issues were fixed.']
for rec in records:body+=['LABEL='+rec['label'],'ARGV='+json.dumps(rec['command'],ensure_ascii=False),'STDOUT_BEGIN',rec['stdout'],'STDOUT_END','STDERR_BEGIN',rec['stderr'],'STDERR_END','EXIT='+str(rec['exit'])]
for p in sorted(a.glob('device.*.txt')):
 if p.is_file():body+=['SUPPLEMENTAL_LOG='+str(p),p.read_text(encoding='utf-8-sig',errors='replace')]
body+=['CURRENT_EXE_SHA256='+sha(exe),'BASELINE_EXE_SHA256='+sha(baseline),'RESTORED_EXE_SHA256='+sha(restored),'MODIFIED_FILE_SHA256='+sha(candidate),'DIFF_FILE_SHA256='+sha(patch),'ORIGINAL_ARCHIVE_SHA256='+sha(original)]
with verification.open('a',encoding='utf-8') as f:f.write('\n'.join(body)+'\n')
with zipfile.ZipFile(candidate) as z:assert z.testzip() is None and hashlib.sha256(z.read('release/NodeController.exe')).hexdigest()==sha(exe)
assert patch.read_bytes().startswith(b'diff --git') and 'LATEST DEVICE POOL' in verification.read_text(encoding='utf-8') and marker in rollback.read_text(encoding='utf-8')
for p in (candidate,patch,verification,rollback):print(json.dumps({'path':str(p.resolve()),'sha256':sha(p),'bytes':p.stat().st_size},ensure_ascii=False),flush=True)
(a/'DEVICE_POOL_COMMANDS.json').write_text(json.dumps(records,ensure_ascii=False,indent=2),encoding='utf-8');print('DEVICE_TRANSACTION=PASS',flush=True)
