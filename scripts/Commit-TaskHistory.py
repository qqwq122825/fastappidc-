"""Extend the stable four-role transaction with current observed behavior."""
from pathlib import Path
import datetime, difflib, hashlib, json, os, shutil, subprocess, sys, tempfile, zipfile

root=Path(__file__).resolve().parent.parent
roles=root/'artifacts/transaction';art=root/'artifacts'
exe=art/'history-controls-win-x64/NodeController.exe'
baseline=roles/'BASELINE_REAL_TIMEOUT.exe'
original=roles/'ORIGINAL_ARCHIVE.zip'
candidate=roles/'MODIFIED_FILE.zip';patch=roles/'DIFF_FILE.patch';verification=roles/'VERIFICATION.txt';rollback=roles/'ROLLBACK.sh'
records=[]
def sha(path):
 with path.open('rb') as f:return hashlib.file_digest(f,'sha256').hexdigest()
def run(label,args,expected=0,cwd=root):
 result=subprocess.run([str(a) for a in args],cwd=cwd,capture_output=True,text=True,encoding='utf-8',errors='replace',timeout=300)
 record={'label':label,'cwd':str(cwd),'command':[str(a) for a in args],'stdout':result.stdout,'stderr':result.stderr,'exit':result.returncode};records.append(record)
 (art/'TASK_HISTORY_COMMANDS.json').write_text(json.dumps(records,ensure_ascii=False,indent=2),encoding='utf-8')
 print(label+': exit='+str(result.returncode),flush=True)
 assert result.returncode==expected,record
 return result
assert sha(original)=='6b71caa043d319eb31930841949b630518f6f8c25172cc98016cae53c95ef3e9'
assert sha(baseline)=='11403a27e4c5edb9755f2f17afe8e47a0fa307e0f32b4cd7dad72d97d9b03075'
previous_verification=verification.read_text(encoding='utf-8')
prior_archive_sha=sha(candidate)
shutil.copy2(verification,roles/'VERIFICATION.before-task-history.txt')
baseline_timeout=json.loads(run('BASELINE_TIMEOUT',[sys.executable,root/'scripts/check_real_timeout.py',baseline],2).stdout)
baseline_controls=json.loads(run('BASELINE_CONTROLS',[sys.executable,root/'scripts/check_control_delta.py',baseline],2).stdout)
baseline_workspace=json.loads(run('BASELINE_WORKSPACE',[sys.executable,root/'scripts/check_workspace_data.py',baseline],2).stdout)
modified_timeout=json.loads(run('MODIFIED_TIMEOUT',[sys.executable,root/'scripts/check_real_timeout.py',exe]).stdout)
modified_controls=json.loads(run('MODIFIED_CONTROLS',[sys.executable,root/'scripts/check_control_delta.py',exe]).stdout)
modified_workspace=json.loads(run('MODIFIED_WORKSPACE',[sys.executable,root/'scripts/check_workspace_data.py',exe]).stdout)
run('MODIFIED_API81',[sys.executable,root/'scripts/accept_api.py','--exe',exe])
default=json.loads(run('MODIFIED_EXE_DIRECTORY',[sys.executable,root/'scripts/check_sqlite_default_path.py',exe]).stdout)
node=Path(os.environ['USERPROFILE'])/'.cache/codex-runtimes/codex-primary-runtime/dependencies/node/bin/node.exe'
run('WEB_HISTORY_AND_CONFIRM_CLEAR',[node,root/'scripts/check_workspace_ui.js',root/'src/Node.Host/wwwroot/index.html',root/'src/Node.Host/wwwroot/file-io.js'])
native=run('NATIVE_HISTORY_UI',[exe,'--history-ui-contract','--screenshot',art/'task-history-ui-preview.png'])
assert json.loads(native.stdout)['gridRows']==1

# Supplemental rollback restores the unchanged predecessor, without replacing
# any older archive/executable rollback branch or embedded original baseline.
script=rollback.read_text(encoding='utf-8')
marker='# TASK_HISTORY_ROLLBACK_BEGIN'
if marker not in script:
 branch='''# TASK_HISTORY_ROLLBACK_BEGIN
if [ "${1-}" = --task-history-exe ]; then
  [ "$#" -eq 2 ] || { echo 'Usage: ROLLBACK.sh --task-history-exe TARGET_COPY' >&2; exit 2; }
  here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
  target=$2
  [ -f "$target" ] || { echo 'Target copy must exist' >&2; exit 2; }
  [ "$target" -ef "$here/BASELINE_REAL_TIMEOUT.exe" ] && { echo 'Refusing to overwrite baseline' >&2; exit 2; }
  expected=BASELINE_SHA
  tmp="${target}.rollback.$$"
  trap 'rm -f -- "$tmp"' EXIT HUP INT TERM
  cp -- "$here/BASELINE_REAL_TIMEOUT.exe" "$tmp"
  if command -v sha256sum >/dev/null 2>&1; then actual=$(sha256sum "$tmp" | cut -d ' ' -f 1); else actual=$(shasum -a 256 "$tmp" | cut -d ' ' -f 1); fi
  [ "$actual" = "$expected" ] || { echo 'Rollback baseline hash mismatch' >&2; exit 1; }
  mv -f -- "$tmp" "$target"
  echo "ROLLBACK_SHA256=$actual"
  exit 0
fi
# TASK_HISTORY_ROLLBACK_END
'''.replace('BASELINE_SHA',sha(baseline))
 script=script.replace('set -eu\n','set -eu\n'+branch,1)
 rollback.write_text(script,encoding='utf-8',newline='\n')
bash=Path('C:/Program Files/Git/bin/bash.exe')
run('ROLLBACK_SYNTAX',[bash,'-n',rollback.as_posix()])
run('ROLLBACK_EXECUTABLE_BIT',[bash,'-c','chmod +x "$1"','sh',rollback.as_posix()])
restored=roles/'rollback-task-history-copy.exe';shutil.copy2(exe,restored)
run('ROLLBACK_EXECUTE',[bash,rollback.as_posix(),'--task-history-exe',restored.as_posix()])
assert sha(restored)==sha(baseline)
rollback_timeout=json.loads(run('ROLLBACK_TIMEOUT',[sys.executable,root/'scripts/check_real_timeout.py',restored],2).stdout)
rollback_controls=json.loads(run('ROLLBACK_CONTROLS',[sys.executable,root/'scripts/check_control_delta.py',restored],2).stdout)
rollback_workspace=json.loads(run('ROLLBACK_WORKSPACE',[sys.executable,root/'scripts/check_workspace_data.py',restored],2).stdout)
assert baseline_timeout['healthy400']['counts']==rollback_timeout['healthy400']['counts']
assert baseline_workspace['clearEndpoint']==rollback_workspace['clearEndpoint']==405
assert modified_timeout['healthy400']['counts']['Timeout']==0
assert sha(exe)!='11403a27e4c5edb9755f2f17afe8e47a0fa307e0f32b4cd7dad72d97d9b03075'

report={'baseline':{'timeout':baseline_timeout,'workspace':baseline_workspace,'controls':baseline_controls},'modified':{'timeout':modified_timeout,'workspace':modified_workspace,'controls':modified_controls},'rollback':{'timeout':rollback_timeout,'workspace':rollback_workspace,'controls':rollback_controls},'baselineSha256':sha(baseline),'exeSha256':sha(exe),'restoredSha256':sha(restored),'originalSha256':sha(original),'priorModifiedArchiveSha256':prior_archive_sha,'roles':[str(p) for p in (candidate,patch,verification,rollback)],'scope':'Synthetic inputs and non-forwarding loopback networking only. Real supplier capacity/real account login NOT_RUN.'}
(art/'TASK_HISTORY_RESULT.json').write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf-8')
state_path=root/'WORKSPACE_STATE.json';state=json.loads(state_path.read_text(encoding='utf-8-sig'))
state.update(current_task='P1-A.TIMESTAMP_HISTORY_READONLY_CLEAR',ui_task='P1-A.TIMESTAMP_HISTORY_READONLY_CLEAR',last_confirmed_result='Time folders UTC+8 + readonly history205 rows/page2+restart page3 + batch1000 + confirmed idle-only clear/SQLite vacuum PASS.64/64 unit,81/81 API. Real timeout1s/retry different entry PASS; healthy400 baseline11 fake timeouts/new0/rollback11. Both EXE+archive rollback hashes verified; external source/settings unchanged. No account login or actual supplier capacity test.',next_executable_action='User tests final task-history EXE with their own supplier; no automatic real-account checks.',input_paths=[str(root/'src/Node.Engine/DataFileWorkspace.Simulation.cs'),str(root/'src/Node.Engine/DataFileWorkspace.History.cs'),str(root/'src/Node.Host/LauncherForm.History.cs')],acceptance_event='Dated task directories created on start; history readonly results reopen after restart; clear scoped data only; same four roles rebuilt and reopened',modified_exe_sha256=sha(exe),server_package=str(art/'NodeController-server-win-x64.zip'),server_package_sha256=sha(art/'NodeController-server-win-x64.zip'))
state['task_history_contract']={'status':'IMPLEMENTED_LOCAL_VERIFIED_USER_ACCEPTANCE_PENDING','exe':str(exe),'startupFolders':['data/tasks','data/file-cache'],'taskFolder':'data/tasks/YYYY-MM-DD/HH-mm-ss-fff_ID (UTC+8)','history':'header-only entry; independent native/HTML history page with view/delete confirmation/filter/page100/export; does not change current task; historical revalidation409 before provider call','originalTxt':'not copied; unchanged source required for preview/export; missing source statistics retained','batchSize':1000,'num':'execution override only; saved URL and all other query parameters retained','cleanup':'admin+explicit confirm, rejects active file/export/extraction; empties tasks/cache and vacuums task/proxy database; external TXT/settings retained','unit':64,'api':81,'report':str(art/'TASK_HISTORY_RESULT.json'),'network':'non-forwarding loopback SOCKS5 greeting; no CONNECT/login'}
state['run_control_contract']={'pause':'cooperative: no new dispatch/commit, in-flight connection may finish','resume':'current in-memory running task only','terminate':'cancel also unblocks a paused task','historyDelete':'confirmed owner-scoped delete; running/paused/exporting rejects409; external original TXT preserved','observed':modified_controls}
state_path.write_text(json.dumps(state,ensure_ascii=False,indent=2),encoding='utf-8')
design='''已实施：时间目录、只读历史、清理数据

EXE启动后（默认，不受启动工作目录影响）：
程序目录/
  NodeController.exe
  data/
    history.sqlite                 历史任务/代理目录索引
    settings/                      代理与程序设置（清理时保留）
    file-cache/                    上传/预读/导出缓存及兼容旧任务
    tasks/
      YYYY-MM-DD/                  UTC+8日期
        HH-mm-ss-fff_任务ID/        点击开始时创建，不覆盖同一毫秒任务
          job.json                 任务时间、状态、统计、原TXT定位
          README.txt               查看说明
          rows.bin / *.idx         逐行结果与分类索引
          attempts.jsonl / .idx     仅开启调试时生成

界面：主页面只显示当前任务。右上角“历史任务”打开独立历史页面/弹窗（Windows与HTML一致），按时间+文件名+状态选择，点击“查看”显示当时统计、结果、分类和100行分页；可导出，或二次确认“删除”单个历史任务。查看历史不修改主页面当前任务，运行/暂停/正在导出的任务不能删除。主页面不放历史列表或历史信息。当前任务支持暂停/继续/终止；暂停为协作式停止派发和提交，在途连接可结束；暂停中可直接终止。仅本次运行可继续，历史任务不支持重新校验/恢复。后端409拦截历史重校验，不先提取代理。旧任务位置不搬迁。

每次代理提取请求num=1000，只发一个请求；其它查询参数和保存的URL不变。供应商实际返回不足1000按实导入，单批最多1000；总池按需求有界、每秒检查缺口、一次提取在途。1000是请求量，不是保证实际可用或已验证的公网出口IP数。

清理数据：管理员按钮二次确认，运行/导出/上传请求期间不交叉删除；清除data/tasks与file-cache中的结果/上传/索引/导出/调试日志，并清空、收缩SQLite任务及代理记录。外部原TXT和设置保留。清理不可撤销，必要结果请先导出。

重要：不复制整份原TXT（避免大文件重复占盘和启动等待），所以历史明细预览与导出仍需原TXT原位且未修改；丢失时保留统计，但无法恢复原行。账号分类均为模拟，不执行真实登录；新任务超时只来自实际TCP/SOCKS5等待，失败后可按配置更换代理入口，未验证公网出口变化。
'''
(art/'HISTORY_STORAGE_DESIGN.txt').write_text(design,encoding='utf-8')
header='''# 最新已执行结果：按时间存储、只读历史与清理（2026-12-01）

最终EXE：`EXE_PATH`，SHA256 `EXE_HASH`。64/64单元、81/81 API；主页面暂停/继续/终止，右上角独立历史页查看/确认删除（Windows+HTML），1000批次、历史205行/第2页/重启第3页、后端禁止重校验409、清理确认400/运行中409/空缓存与空数据库/原TXT与设置保留均已观察通过。新超时随机分类0，真实1秒超时及不同入口重试通过。仅本地合成/回环测试，未实际供应商验收或账号登录。

默认启动自动建EXE旁data/tasks、file-cache和history.sqlite。新任务结果位于data/tasks/日期/时间_任务ID（UTC+8）；历史只读查看、分类、翻页和导出。原TXT不复制，历史预览/导出仍依赖原文件；旧历史保持原路径。清理会删除历史与上传/导出/调试缓存，不删外部原TXT和设置。

详细说明：`D:\\c#gsa\\artifacts\\HISTORY_STORAGE_DESIGN.txt`。证据：`D:\\c#gsa\\artifacts\\TASK_HISTORY_RESULT.json`。四角色路径沿用WORKSPACE_STATE.json。

---

'''.replace('EXE_PATH',str(exe)).replace('EXE_HASH',sha(exe))
current=root/'CURRENT_PROJECT.md';current.write_text(header+current.read_text(encoding='utf-8-sig'),encoding='utf-8')
log=root/'PROJECT_LOG.md';log.write_text(log.read_text(encoding='utf-8-sig')+'\n\n'+header,encoding='utf-8')

# Changed source patch is supplemental; the stable DIFF_FILE is the exact binary
# archive patch, reconstructible from the immutable original.
source_diff=[]
with zipfile.ZipFile(candidate) as old:
 for path in (root/'src').rglob('*'):
  if not path.is_file() or any(p in ('bin','obj') for p in path.relative_to(root).parts):continue
  name=path.relative_to(root).as_posix();before=old.read(name).decode('utf-8-sig') if name in old.namelist() else ''
  after=path.read_text(encoding='utf-8-sig')
  if before!=after:source_diff.extend(difflib.unified_diff(before.splitlines(True),after.splitlines(True),'a/'+name,'b/'+name))
(roles/'TASK_HISTORY_SOURCE.diff').write_text(''.join(source_diff),encoding='utf-8')
members={}
with zipfile.ZipFile(original) as old:
 for info in old.infolist():
  if not info.is_dir():members[info.filename]=old.read(info.filename)
for path in root.iterdir():
 if path.is_file() and path.suffix.lower() in ('.md','.txt','.json','.slnx','.props','.cmd'):members[path.name]=path.read_bytes()
for directory in ('src','tests','scripts','fixtures'):
 for path in (root/directory).rglob('*'):
  if path.is_file() and not any(p in ('bin','obj','__pycache__') for p in path.relative_to(root).parts):members[path.relative_to(root).as_posix()]=path.read_bytes()
for name in ('NodeController.exe','README.txt','SHA256SUMS.txt'):members['release/'+name]=(exe.parent/name).read_bytes()
members['release/HISTORY_STORAGE_DESIGN.txt']=(art/'HISTORY_STORAGE_DESIGN.txt').read_bytes()
members['baseline/original.zip']=original.read_bytes()
tmp=candidate.with_suffix('.zip.tmp')
with zipfile.ZipFile(tmp,'w',zipfile.ZIP_DEFLATED,compresslevel=6) as archive:
 for name,data_bytes in sorted(members.items()):archive.writestr(name,data_bytes)
os.replace(tmp,candidate)
work=Path(tempfile.mkdtemp(prefix='task-history-patch-',dir=roles))
run('DIFF_INIT',['git','init','-q',work]);shutil.copy2(original,work/'project.zip')
run('DIFF_INDEX',['git','-c','core.autocrlf=false','add','--','project.zip'],cwd=work)
shutil.copy2(candidate,work/'project.zip')
run('EXACT_BINARY_DIFF',['git','-c','core.autocrlf=false','diff','--binary','--output='+str(patch),'--','project.zip'],cwd=work)
shutil.copy2(original,work/'project.zip');run('PATCH_RECONSTRUCT',['git','apply','--binary',patch],cwd=work)
assert sha(work/'project.zip')==sha(candidate)
archive_copy=roles/'rollback-task-history-archive.zip';shutil.copy2(candidate,archive_copy)
run('ARCHIVE_ROLLBACK',[bash,rollback.as_posix(),archive_copy.as_posix()]);assert sha(archive_copy)==sha(original)
assert sha(exe)==report['exeSha256'] # rollback never touched the changed executable.
body=['\n\nLATEST TASK HISTORY TRANSACTION (supersedes historical behavior notes above)',json.dumps(report,ensure_ascii=False,indent=2),'SYMBOLS=DataFileWorkspace.MockOutcome/SimulateAsync/StartSimulation/Folder/ClearData/History, TaskHistoryStore.Clear/ResultDirectory, Backend.FetchBatch num1000, DataFileEndpoints /files/clear and simulate historical409, LauncherForm.SelectHistoryAsync/ClearDataAsync, file-io history selection/clear', 'BASELINE healthy400: 11 invented Timeout; no cleanup endpoint(405); SOCKS rejection aborts task.', 'MODIFIED healthy400: 0 Timeout; actual1s timeout recorded; retry uses different entry; rejection Other. Time folders+readonly history+clear contract PASS.', 'ROLLBACK restored hash exact; healthy400 again11 Timeout and cleanup endpoint405. Changed EXE remained unchanged/reapplied state.', 'CORRECTIONS=Initial network probe exit1 exposed original InvalidDataException abort; probe accepts and reports baseline Failed instead of assuming Completed. New unit build initial exit1 CS4007 awaited inside span comparison; assigned bytes before comparison and rebuilt64/64. Cleanup-absent baseline is405 (GET dynamic route exists), not404; corrected absence fixture. Batch fixture initially timed out after knowingly-unused loopback endpoints; replaced with one synthetic row to verify import1000 without falsely asserting1000 connectivity. Native hidden-form bitmap was blank; corrected transparent non-activating fixture Show path with backend startup disabled, then visually reopened real controls; no real user windows were touched. Original stderr preserved in supplemental logs.']
for record in records:body+=['\nLABEL='+record['label'],'CWD='+record['cwd'],'ARGV='+json.dumps(record['command'],ensure_ascii=False),'STDOUT_BEGIN',record['stdout'],'STDOUT_END','STDERR_BEGIN',record['stderr'],'STDERR_END','EXIT='+str(record['exit'])]
for pattern in ('history-controls.*.txt','task-history.*.txt','workspace-ui.*.txt','real-timeout.*.txt'):
 for path in sorted(art.glob(pattern)):
  if path.is_file():body+=['SUPPLEMENTAL_LOG='+str(path),path.read_text(encoding='utf-8-sig',errors='replace')]
body+=['ORIGINAL_SHA256='+sha(original),'MODIFIED_FILE_SHA256='+sha(candidate),'DIFF_FILE_SHA256='+sha(patch),'ROLLBACK_SHA256='+sha(rollback),'RESTORED_EXE_SHA256='+sha(restored),'FINAL_EXE_SHA256='+sha(exe)]
verification.write_text(previous_verification+'\n'.join(body),encoding='utf-8')
with zipfile.ZipFile(candidate) as archive:
 assert archive.testzip() is None and hashlib.sha256(archive.read('release/NodeController.exe')).hexdigest()==sha(exe)
assert patch.read_bytes().startswith(b'diff --git')
assert 'LATEST TASK HISTORY TRANSACTION' in verification.read_text(encoding='utf-8')
assert marker in rollback.read_text(encoding='utf-8')
assert sha(original)==report['originalSha256'] and sha(restored)==sha(baseline)
for path in (candidate,patch,verification,rollback):print(json.dumps({'path':str(path),'sha256':sha(path),'bytes':path.stat().st_size},ensure_ascii=False),flush=True)
print('COMMIT=PASS EXE='+str(exe),flush=True)
