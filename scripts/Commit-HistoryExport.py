"""Extend stable transaction roles for normalized account/password TXT export."""
from pathlib import Path
import hashlib,json,os,shutil,subprocess,sys,tempfile,zipfile
root=Path(__file__).resolve().parent.parent;art=root/'artifacts';roles=art/'transaction'
exe=art/'history-export-win-x64/NodeController.exe';baseline=roles/'BASELINE_HISTORY_EXPORT.exe'
candidate=roles/'MODIFIED_FILE.zip';patch=roles/'DIFF_FILE.patch';verification=roles/'VERIFICATION.txt';rollback=roles/'ROLLBACK.sh'
records=[]
def sha(path):
 with path.open('rb') as f:return hashlib.file_digest(f,'sha256').hexdigest()
def run(label,args,expected=0,cwd=root):
 v=subprocess.run([str(a) for a in args],cwd=cwd,capture_output=True,text=True,encoding='utf-8',errors='replace',timeout=180);records.append({'label':label,'cwd':str(cwd),'command':[str(a) for a in args],'stdout':v.stdout,'stderr':v.stderr,'exit':v.returncode})
 (art/'HISTORY_EXPORT_COMMANDS.json').write_text(json.dumps(records,ensure_ascii=False,indent=2),encoding='utf-8');print(label+': exit='+str(v.returncode),flush=True);assert v.returncode==expected,records[-1];return v
assert sha(baseline)=='cd21ea9b6e2fd05373a56a1fd6052f8f18e916267fea47f2ad643aedee798b28'
before=json.loads(run('BASELINE',[sys.executable,root/'scripts/check_history_export.py',baseline],2).stdout)
after=json.loads(run('MODIFIED',[sys.executable,root/'scripts/check_history_export.py',exe]).stdout)
run('API_REGRESSION81',[sys.executable,root/'scripts/accept_api.py','--exe',exe])
node=Path(os.environ['USERPROFILE'])/'.cache/codex-runtimes/codex-primary-runtime/dependencies/node/bin/node.exe'
run('HTML_HISTORY_EXPORT',[node,root/'scripts/check_workspace_ui.js',root/'src/Node.Host/wwwroot/index.html',root/'src/Node.Host/wwwroot/file-io.js'])
run('NATIVE_HISTORY_EXPORT',[exe,'--history-ui-contract','--screenshot',art/'history-export-preview.png'])
script=rollback.read_text(encoding='utf-8');marker='# HISTORY_EXPORT_ROLLBACK'
if marker not in script:
 branch='''# HISTORY_EXPORT_ROLLBACK
if [ "${1-}" = --history-export-exe ]; then
  [ "$#" -eq 2 ] || { echo 'Usage: ROLLBACK.sh --history-export-exe TARGET_COPY' >&2; exit 2; }
  here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd); target=$2
  [ -f "$target" ] || { echo 'Target copy must exist' >&2; exit 2; }
  [ "$target" -ef "$here/BASELINE_HISTORY_EXPORT.exe" ] && { echo 'Refusing baseline overwrite' >&2; exit 2; }
  tmp="${target}.rollback.$$"; trap 'rm -f -- "$tmp"' EXIT HUP INT TERM
  cp -- "$here/BASELINE_HISTORY_EXPORT.exe" "$tmp"
  if command -v sha256sum >/dev/null 2>&1; then actual=$(sha256sum "$tmp" | cut -d ' ' -f 1); else actual=$(shasum -a 256 "$tmp" | cut -d ' ' -f 1); fi
  [ "$actual" = BASELINE_SHA ] || { echo 'Baseline hash mismatch' >&2; exit 1; }
  mv -f -- "$tmp" "$target"; echo "ROLLBACK_SHA256=$actual"; exit 0
fi
'''.replace('BASELINE_SHA',sha(baseline))
 rollback.write_text(script.replace('set -eu\n','set -eu\n'+branch,1),encoding='utf-8',newline='\n')
bash='C:/Program Files/Git/bin/bash.exe';restored=roles/'rollback-history-export-copy.exe';shutil.copy2(exe,restored)
run('ROLLBACK_SYNTAX',[bash,'-n',rollback.as_posix()]);run('ROLLBACK_EXECUTE',[bash,rollback.as_posix(),'--history-export-exe',restored.as_posix()]);assert sha(restored)==sha(baseline)
restored_result=json.loads(run('ROLLBACK',[sys.executable,root/'scripts/check_history_export.py',restored],2).stdout)
assert before['outputSha256']==restored_result['outputSha256'] and after['contract']
report={'baseline':before,'modified':after,'rollback':restored_result,'baselineExeSha256':sha(baseline),'exeSha256':sha(exe),'restoredSha256':sha(restored),'firstGitCommit':run('GIT_INITIAL_COMMIT',['git','rev-list','--max-parents=0','HEAD']).stdout.strip(),'scope':'Local synthetic account/password formatting only; no login, no provider requests.'}
(art/'HISTORY_EXPORT_RESULT.json').write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf-8')
statepath=root/'WORKSPACE_STATE.json';state=json.loads(statepath.read_text(encoding='utf-8'));state.update(current_task='P1-A.HISTORY_EXPORT_TXT',last_confirmed_result='History top-toolbar Export TXT in Windows+HTML; all205 + filtered44 account----password UTF8/CRLF exact after restart; malformed rows fail without publishing.66/66unit81/81API. Baseline/new/rollback=2/0/2; restored EXE hash exact; raw source unchanged.',next_executable_action='User closes old running version and opens final history-export EXE; no automatic real account requests.',modified_exe_sha256=sha(exe),server_package_sha256=sha(art/'NodeController-server-win-x64.zip'))
state['history_export_contract']={'exe':str(exe),'format':'accountPassword','encoding':'UTF8 without BOM','newline':'CRLF','line':'account----password','scope':'all rows in selected category, not just visible page','invalidRows':'explicit safe line-number failure, no partial downloadable TXT','sourceUnchanged':True,'historyButton':'top toolbar next to View','unit':66,'api':81,'report':str(art/'HISTORY_EXPORT_RESULT.json'),'legacyOriginalApi':'unchanged default original format'}
state['task_history_contract']['exe']=str(exe);state['task_history_contract']['unit']=66
statepath.write_text(json.dumps(state,ensure_ascii=False,indent=2),encoding='utf-8')
readme=root/'README.md';text=readme.read_text(encoding='utf-8').replace('artifacts/history-controls-win-x64','artifacts/history-export-win-x64');text+='\n## 历史与主页面TXT导出\n\n历史页面顶部“查看”旁为“导出TXT”。先查看一个任务，再按分类导出全部页；每行只有账号----密码，UTF-8无BOM、CRLF换行，不含状态/代理/表头。兼容原数据三横杠并统一成四横杠，不改原始TXT、不截断密码。选中行格式异常时提示行号、导出失败，不发布不完整TXT。\n'
readme.write_text(text,encoding='utf-8')
header='# 最新修改：历史任务TXT导出（2026-12-01）\n\nWindows与HTML历史页顶部提供“导出TXT”；主页面导出使用相同格式。每行账号----密码、UTF8无BOM、CRLF、无表头/状态/代理；选中分类全部页。重启历史205行及筛选44行逐字节验证通过；原始TXT不变。66/66单元、81/81 API。历史不可重新校验。\n\n最终EXE：`'+str(exe)+'`；SHA256 `'+sha(exe)+'`。本地Git初始化版本已提交8e37f7f，这次导出作为单独提交。清理删除约90.2GiB生成产物，旧版若正在运行仍保留其EXE与数据，未强制关闭。\n\n---\n\n'
current=root/'CURRENT_PROJECT.md';current.write_text(header+current.read_text(encoding='utf-8-sig'),encoding='utf-8')
log=root/'PROJECT_LOG.md';log.write_text(log.read_text(encoding='utf-8-sig').rstrip()+'\n\n'+header.rstrip()+'\n',encoding='utf-8')
# The original immutable archive remains the baseline for exact binary patching.
original=roles/'ORIGINAL_ARCHIVE.zip';assert sha(original)=='6b71caa043d319eb31930841949b630518f6f8c25172cc98016cae53c95ef3e9'
with zipfile.ZipFile(candidate) as z:members={item.filename:z.read(item.filename) for item in z.infolist() if not item.is_dir()}
for path in root.iterdir():
 if path.is_file() and path.suffix.lower() in ('.md','.txt','.json','.slnx','.props','.cmd'):members[path.name]=path.read_bytes()
for name in ('.gitignore','.gitattributes'):members[name]=(root/name).read_bytes()
for directory in ('src','tests','scripts','fixtures'):
 for path in (root/directory).rglob('*'):
  if path.is_file() and not any(x in ('bin','obj','__pycache__') for x in path.relative_to(root).parts):members[path.relative_to(root).as_posix()]=path.read_bytes()
for name in ('NodeController.exe','README.txt','SHA256SUMS.txt'):members['release/'+name]=(exe.parent/name).read_bytes()
temp=candidate.with_suffix('.zip.tmp')
with zipfile.ZipFile(temp,'w',zipfile.ZIP_DEFLATED,compresslevel=6) as z:
 for name,body in sorted(members.items()):z.writestr(name,body)
os.replace(temp,candidate)
work=Path(tempfile.mkdtemp(prefix='export-patch-',dir=roles));run('PATCH_INIT',['git','init','-q',work]);shutil.copy2(original,work/'project.zip');run('PATCH_INDEX',['git','-c','core.autocrlf=false','add','--','project.zip'],cwd=work);shutil.copy2(candidate,work/'project.zip');run('WRITE_EXACT_DIFF',['git','-c','core.autocrlf=false','diff','--binary','--output='+str(patch),'--','project.zip'],cwd=work);shutil.copy2(original,work/'project.zip');run('RECONSTRUCT',['git','apply','--binary',patch],cwd=work);assert sha(work/'project.zip')==sha(candidate)
body=['\nLATEST HISTORY EXPORT TRANSACTION',json.dumps(report,ensure_ascii=False,indent=2),'Changed symbols: DataFileWorkspace.StartExport/ExportAccountPasswordAsync/BuildExport; FileExportView.Format; /files/{id}/exports format query; native HistoryResultsForm export top toolbar and both UIs request format=accountPassword.','BASELINE original-format205 lines, mixed3/4dash, top button false, exit2. MODIFIED normalized205 and filtered44 exact, top button true, exit0. ROLLBACK original output SHA exact and exit2; EXE SHA restored exactly.','Source TXT was read-only. Actual account login/provider capacity NOT_RUN. The prior Git whitespace check flagged preexisting Markdown hard breaks; original snapshot committed as-is. Cleanup summary display initially selected OrderedDictionary incorrectly (null display); actual JSON had correct removedBytes=96898621769 and removedFiles=8400; changed display cast to PSCustomObject. Patch tool rejected delete+add same README in one patch, corrected with one UTF8 write; no product command ran in that rejected call.']
for rec in records:body+=['LABEL='+rec['label'],'ARGV='+json.dumps(rec['command'],ensure_ascii=False),'STDOUT_BEGIN',rec['stdout'],'STDOUT_END','STDERR_BEGIN',rec['stderr'],'STDERR_END','EXIT='+str(rec['exit'])]
for path in sorted(art.glob('export.*.txt'))+sorted(art.glob('local-git.*.txt')):
 if path.is_file():body+=['SUPPLEMENTAL_LOG='+str(path),path.read_text(encoding='utf-8-sig',errors='replace')]
body+=['CURRENT_EXE_SHA256='+sha(exe),'MODIFIED_FILE_SHA256='+sha(candidate),'DIFF_FILE_SHA256='+sha(patch),'RESTORED_EXE_SHA256='+sha(restored)]
with verification.open('a',encoding='utf-8') as f:f.write('\n'.join(body)+'\n')
with zipfile.ZipFile(candidate) as z:assert z.testzip() is None and hashlib.sha256(z.read('release/NodeController.exe')).hexdigest()==sha(exe)
assert patch.read_bytes().startswith(b'diff --git') and 'LATEST HISTORY EXPORT TRANSACTION' in verification.read_text(encoding='utf-8') and marker in rollback.read_text(encoding='utf-8')
metadata=[]
for path in (candidate,patch,verification,rollback):
 item={'path':str(path.resolve()),'sha256':sha(path),'bytes':path.stat().st_size};metadata.append(item);print(json.dumps(item,ensure_ascii=False),flush=True)
(art/'FINAL_ROLE_REOPEN.json').write_text(json.dumps(metadata,ensure_ascii=False,indent=2),encoding='utf-8');print('EXPORT_TRANSACTION=PASS',flush=True)
