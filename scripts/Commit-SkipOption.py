"""Finalize the existing four roles after local synthetic checkbox/performance acceptance."""
from pathlib import Path
import hashlib, json, os, shutil, subprocess, sys, tempfile, zipfile

r=Path(__file__).resolve().parent.parent;a=r/'artifacts';t=a/'transaction'
exe=a/'skip-option-win-x64/NodeController.exe';baseline=t/'BASELINE_SKIP_OPTION.exe'
candidate=t/'MODIFIED_FILE.zip';patch=t/'DIFF_FILE.patch';verification=t/'VERIFICATION.txt';rollback=t/'ROLLBACK.sh';original=t/'ORIGINAL_ARCHIVE.zip'
records=[]
def sha(p):
    with p.open('rb') as f:return hashlib.file_digest(f,'sha256').hexdigest()
def run(label,args,expected=0,cwd=r):
    p=subprocess.run([str(x) for x in args],cwd=cwd,capture_output=True,text=True,encoding='utf-8',errors='replace',timeout=180)
    record=dict(label=label,command=[str(x) for x in args],cwd=str(cwd),stdout=p.stdout,stderr=p.stderr,exit=p.returncode)
    records.append(record);(a/'SKIP_OPTION_COMMANDS.json').write_text(json.dumps(records,ensure_ascii=False,indent=2),encoding='utf-8')
    print(label+'='+str(p.returncode),flush=True);assert p.returncode==expected,record
    return p

assert sha(baseline)=='dd7824863d31156b7b117d5c57548b8c50f9277660dbc55c269a27d61608f469'
assert sha(a/'account-skip-win-x64/NodeController.exe')==sha(baseline)
assert sha(original)=='6b71caa043d319eb31930841949b630518f6f8c25172cc98016cae53c95ef3e9'
perf=json.loads((a/'SKIP_OPTION_1G_PERFORMANCE.json').read_text(encoding='utf-8'))
assert len(perf['samples'])==8 and perf['exeSha256']==sha(exe)
assert all(s['finalState']=='Completed' and s['fullSourceHashMatched'] for s in perf['samples'])
assert 'RESULT integration passed=81 failed=0' in (a/'skip-option.api.stdout.txt').read_text(encoding='utf-8-sig')
assert 'RESUME_EXIT=0' in (a/'skip-option.check-exits.txt').read_text(encoding='utf-8-sig')
assert 'RESULT total=93 passed=93 failed=0' in (a/'skip-option.publish.stdout.txt').read_text(encoding='utf-8-sig')
before=json.loads(run('BASELINE',[sys.executable,r/'scripts/check_skip_option.py',baseline],2).stdout)
after=json.loads(run('MODIFIED',[sys.executable,r/'scripts/check_skip_option.py',exe]).stdout)
assert before['uncheckedRequest'] is True and after['uncheckedRequest'] is False and after['checkedRequest'] is True
marker='# SKIP_OPTION_ROLLBACK'
script=rollback.read_text(encoding='utf-8')
if marker not in script:
    branch='''# SKIP_OPTION_ROLLBACK
if [ "${1-}" = --skip-option-exe ]; then
  [ "$#" -eq 2 ] || { echo 'Usage: ROLLBACK.sh --skip-option-exe TARGET_COPY' >&2; exit 2; }
  here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd); target=$2
  [ -f "$target" ] || { echo 'Target copy must exist' >&2; exit 2; }
  [ "$target" -ef "$here/BASELINE_SKIP_OPTION.exe" ] && { echo 'Refusing baseline overwrite' >&2; exit 2; }
  tmp="${target}.rollback.$$"; trap 'rm -f -- "$tmp"' EXIT HUP INT TERM
  cp -- "$here/BASELINE_SKIP_OPTION.exe" "$tmp"
  if command -v sha256sum >/dev/null 2>&1; then actual=$(sha256sum "$tmp" | cut -d ' ' -f 1); else actual=$(shasum -a 256 "$tmp" | cut -d ' ' -f 1); fi
  [ "$actual" = BASELINE_SHA ] || { echo 'Baseline hash mismatch' >&2; exit 1; }
  mv -f -- "$tmp" "$target"; echo "ROLLBACK_SHA256=$actual"; exit 0
fi
'''.replace('BASELINE_SHA',sha(baseline))
    rollback.write_text(script.replace('set -eu\n','set -eu\n'+branch,1),encoding='utf-8',newline='\n')
bash='C:/Program Files/Git/bin/bash.exe';restored=t/'rollback-skip-option-copy.exe';shutil.copy2(exe,restored)
run('ROLLBACK_SYNTAX',[bash,'-n',rollback.as_posix()])
run('ROLLBACK_EXECUTE',[bash,rollback.as_posix(),'--skip-option-exe',restored.as_posix()])
assert sha(restored)==sha(baseline)
undo=json.loads(run('ROLLBACK',[sys.executable,r/'scripts/check_skip_option.py',restored],2).stdout)
assert undo['checkboxMounted'] is False and undo['uncheckedRequest'] is True
assert sha(exe)==perf['exeSha256']

cpu=json.loads((a/'skip-option.multicore.stdout.txt').read_text(encoding='utf-8-sig'))
assert cpu['exeSha256']==sha(exe)
pipeline=json.loads((a/'multicore.pipeline.stdout.txt').read_text(encoding='utf-8-sig'))
report=dict(baseline=before,modified=after,rollback=undo,exe=str(exe),exeSha256=sha(exe),
    restoredSha256=sha(restored),changedField='FileSimulationRequest.SkipAfterAccountSuccess',
    behavior='New tasks opt in via default-unchecked native+HTML checkbox; running control locked; saved resume Options remain authoritative.',
    performanceReport=str(a/'SKIP_OPTION_1G_PERFORMANCE.json'),performanceSummary=perf['summary'],
    multicoreActualExe=cpu,multicoreSourcePipeline=pipeline,unitTests=93,apiTests=81,
    scope='Local synthetic verifier/registration only; no real authentication/proxy/device service requests. Full1GiB tests use1ms artificial delay/cooldown0/unlimited per-device uses, not user default limits.',
    knownIssues=['Slow downloads retain preexisting global file request lock.','History deletion retains preexisting export caches/tickets.'])
(a/'SKIP_OPTION_RESULT.json').write_text(json.dumps(report,ensure_ascii=False,indent=2),encoding='utf-8')

lines=['# 默认关闭的成功账号自动跳过与1GiB性能校验（2026-12-02）',
    '',f'EXE：`{exe}`；SHA256 `{sha(exe)}`。原生与HTML任务设置提供“成功账号自动跳过”，新启动默认不勾选，勾选后新任务启用，运行中不可修改；继续任务沿用原任务保存的Options，不受当前勾选变化影响。',
    '', '实测1GiB=1,073,741,824字节、1,048,576行；两种分布各OFF/ON/ON/OFF，全8次完整完成且全源SHA一致。2000为异步工作槽，并非2000系统线程。为测本地上限，强制1ms延迟、冷却0、设备次数Int32Max，每次2000个合成设备；没有真实账号/代理/设备注册服务请求。', '']
for name,v in perf['summary'].items():
    lines.append(f"- {name}: OFF {v['offMeanSeconds']:.2f}s / ON {v['onMeanSeconds']:.2f}s；吞吐变化{v['throughputChangePercent']:+.2f}%；整机CPU均值{v['offMeanCpuPercent']:.2f}% / {v['onMeanCpuPercent']:.2f}%；峰值工作集{v['offPeakWorkingSetMiB']:.1f}/{v['onPeakWorkingSetMiB']:.1f}MiB。")
lines+=['','50%不是固定损耗；账号不重复时索引没有跳过收益，重复账号成功命中时减少后续本地校验。重复场景OFF两次10.37s/19.98s波动明显，不能据此保证提速；本地1ms工作极轻，跳过查索引也有成本。数据大小不能替代行数/重复度。CPU为目标进程用户+内核时间除墙钟和20逻辑CPU；I/O计数含缓存/逻辑I/O，不是物理盘带宽；同机缓存/调度没有严格控制，结果不是硬件容量保证。',
    '',f'同进程多核：当前成品PID{cpu["health"]["pid"]}的独立CPU接口8路约{cpu["samples"][-1]["effectiveCpuCores"]:.2f}等效核；当前引擎源引用的真实工作槽流水线PID{pipeline["pid"]}，8路约{pipeline["samples"][-1]["effectiveCpuCores"]:.2f}等效核（非替换成品EXE）。C#不存在传统CPython的全局解释器锁，但单条串行计算不会自动拆分；async I/O也不意味着CPU并行。',
    '',f'详细逐次资源/设备使用与原始输出：`{a/"SKIP_OPTION_1G_PERFORMANCE.json"}`；四角色复用既有路径。旧版本保留，不强制关闭用户窗口。旧下载锁/历史导出缓存问题仍未修。',
    '', '本轮93/93单元、81/81API及成功跳过/暂停停止继续回归通过；既有暂停重启/停止续跑连续已提交前缀、在途缺口37、64位偏移测试记录保留。本轮界面/API/继续任务结果见VERIFICATION.txt。',
    '', '官方参考：https://learn.microsoft.com/en-us/dotnet/csharp/asynchronous-programming/async-scenarios 、https://learn.microsoft.com/en-us/dotnet/standard/threading/the-managed-thread-pool 、https://docs.python.org/3/library/threading.html 。']
doc='\n'.join(lines)+'\n';(r/'PERFORMANCE_RESULT.md').write_text(doc,encoding='utf-8')
statepath=r/'WORKSPACE_STATE.json';state=json.loads(statepath.read_text(encoding='utf-8'))
state.update(current_task='P1-A.SKIP_OPTION_FULL_1G_PERFORMANCE',modified_exe_sha256=sha(exe),
    last_confirmed_result='Default-off native+HTML SkipAfterAccountSuccess checkbox, unchecked=false/checked=true/locked while running; full1GiB8runs2000 async slots synthetic ABBA with exact source SHA and recorded CPU/RAM/I/O/device counts; same4roles and exact rollback.',
    next_executable_action='User closes older EXE and uses skip-option-win-x64 in original data directory, preserving data. New tasks default off; saved resume Options unchanged.',
    acceptance_event='Opt-in UI contract and full1GiB comparison completed; report resources honestly, no fixed50% claim; baseline/modified/rollback observed.')
state['skip_option_performance']={'exe':str(exe),'default':False,'field':'SkipAfterAccountSuccess','report':str(a/'SKIP_OPTION_1G_PERFORMANCE.json'),'summary':perf['summary'],'scope':report['scope']}
statepath.write_text(json.dumps(state,ensure_ascii=False,indent=2),encoding='utf-8')
p=r/'CURRENT_PROJECT.md';p.write_text(doc+'\n---\n\n'+p.read_text(encoding='utf-8-sig'),encoding='utf-8')
p=r/'README.md';p.write_text(doc+'\n---\n\n'+p.read_text(encoding='utf-8-sig'),encoding='utf-8')
p=r/'PROJECT_LOG.md';p.write_text(p.read_text(encoding='utf-8-sig').rstrip()+'\n\n'+doc,encoding='utf-8')

readme=exe.parent/'README.txt';readme.write_text('Local synthetic data test application; Windows x64 standalone EXE.\nClose older program and replace EXE in its original directory, preserving data.\nNew tasks: Success-account auto-skip is default OFF; opt in via checkbox. Running options locked. Resume uses saved task options.\nFull1GiB benchmark uses accelerated synthetic settings, NOT actual authentication throughput.\nSee PERFORMANCE_RESULT.md and VERIFICATION_MODULES.txt for evidence and interfaces.\n',encoding='utf-8')
(exe.parent/'SHA256SUMS.txt').write_text(sha(exe)+'  NodeController.exe\n',encoding='ascii')

# Extend existing candidate rather than creating another delivery-role set.
with zipfile.ZipFile(candidate) as z:members={i.filename:z.read(i.filename) for i in z.infolist() if not i.is_dir()}
for p in r.iterdir():
    if p.is_file() and p.suffix.lower() in ('.md','.txt','.json','.slnx','.props','.cmd'):members[p.name]=p.read_bytes()
for directory in ('src','tests','scripts','fixtures'):
    for p in (r/directory).rglob('*'):
        if p.is_file() and not any(x in ('bin','obj','__pycache__') for x in p.relative_to(r).parts):members[p.relative_to(r).as_posix()]=p.read_bytes()
for name in ('NodeController.exe','README.txt','SHA256SUMS.txt'):members['release/'+name]=(exe.parent/name).read_bytes()
members['release/PERFORMANCE_RESULT.md']=doc.encode('utf-8')
temporary=candidate.with_suffix('.zip.tmp')
with zipfile.ZipFile(temporary,'w',zipfile.ZIP_DEFLATED,compresslevel=6) as z:
    for name,body in sorted(members.items()):z.writestr(name,body)
os.replace(temporary,candidate)
work=Path(tempfile.mkdtemp(prefix='skip-option-patch-',dir=t))
run('DIFF_INIT',['git','init','-q',work]);shutil.copy2(original,work/'project.zip')
run('DIFF_INDEX',['git','-c','core.autocrlf=false','add','--','project.zip'],cwd=work)
shutil.copy2(candidate,work/'project.zip')
run('DIFF_BINARY',['git','-c','core.autocrlf=false','diff','--binary','--output='+str(patch),'--','project.zip'],cwd=work)
shutil.copy2(original,work/'project.zip');run('PATCH_RECONSTRUCT',['git','apply','--binary',patch],cwd=work)
assert sha(work/'project.zip')==sha(candidate)

body=['\nSKIP_OPTION_FULL_1G_AND_MULTICORE_ACCEPTANCE_2026_12_02',json.dumps(report,ensure_ascii=False,indent=2),
    'TARGET=D:\\c#gsa; original archive and previous published EXE unchanged. Changed field: FileSimulationRequest.SkipAfterAccountSuccess; native checkbox + HTML checkbox -> explicit bool, default false.',
    'BASELINE=default start true/no checkbox, probe exit2. MODIFIED=unchecked false/checked true/control locked, probe exit0. ROLLBACK=same original default start true/no checkbox, probe exit2; restored hash equals baseline; modified EXE retained.',
    'Commands use only synthetic input and local/in-memory transports. Prior accepted resume/skip outcomes remain in ledger, not claimed rerun by this checkbox probe.',
    'Retained corrections: inspection attempted nonexistent LauncherForm.Settings.cs (Get-Content ItemNotFound), corrected to existing partials. Screenshot first passed --screenshot to --data-task-contract, which ignores it; view_image failed OS2. PowerShell GUI invocation did not wait (blank exit); corrected using Python subprocess.run with --device-ui-contract and absolute screenshot path: exit0, empty stderr, PNG reopened and checkbox visible/unchecked. rg literal LauncherForm*.cs returned OS123, corrected with directory -g *.cs. No product failure inferred.']
for rec in records:body+=['COMMAND='+json.dumps(rec['command'],ensure_ascii=False),'CWD='+rec['cwd'],'STDOUT_BEGIN',rec['stdout'],'STDOUT_END','STDERR_BEGIN',rec['stderr'],'STDERR_END','EXIT='+str(rec['exit'])]
for p in sorted(a.glob('skip-option.*.txt')):
    body+=['LOG='+str(p),p.read_text(encoding='utf-8-sig',errors='replace')]
for name in ('multicore.actual-exe.stdout.txt','multicore.actual-exe.stderr.txt','multicore.pipeline.stdout.txt','multicore.pipeline.stderr.txt','multicore.harness-build.stdout.txt','multicore.harness-build.stderr.txt'):
    body+=['LOG='+str(a/name),(a/name).read_text(encoding='utf-8-sig',errors='replace')]
body+=['MULTICORE_COMMAND=python scripts/check_multicore.py artifacts/skip-option-win-x64/NodeController.exe; EXIT=0',
    'PIPELINE_COMMAND=.dotnet/dotnet.exe artifacts/multicore-harness/bin/Release/net10.0/MulticoreHarness.dll; EXIT=0',
    'PERFORMANCE_COMMAND=python scripts/benchmark_skip_option.py artifacts/skip-option-win-x64/NodeController.exe; EXIT=0',
    'REGRESSION_COMMAND=python scripts/accept_api.py --exe artifacts/skip-option-win-x64/NodeController.exe; EXIT=0',
    'ACCOUNT_COMMAND=python scripts/check_account_skip.py artifacts/skip-option-win-x64/NodeController.exe; EXIT=0',
    'RESUME_COMMAND=python scripts/check_account_resume.py artifacts/skip-option-win-x64/NodeController.exe; EXIT=0',
    'WEB_COMMAND=node scripts/check_workspace_ui.js src/Node.Host/wwwroot/index.html src/Node.Host/wwwroot/file-io.js; EXIT=0',
    'PREVIEW_COMMAND=Python subprocess.run([NodeController.exe,--device-ui-contract,--screenshot,ABSOLUTE_PATH]); EXIT=0',
    'BASELINE_SHA256='+sha(baseline),'RESTORED_SHA256='+sha(restored),'CURRENT_EXE_SHA256='+sha(exe),'MODIFIED_FILE_SHA256='+sha(candidate),'DIFF_FILE_SHA256='+sha(patch)]
with verification.open('a',encoding='utf-8') as f:f.write('\n'.join(body)+'\n')
with zipfile.ZipFile(candidate) as z:assert z.testzip() is None and hashlib.sha256(z.read('release/NodeController.exe')).hexdigest()==sha(exe)
assert patch.read_bytes().startswith(b'diff --git') and 'SKIP_OPTION_FULL_1G_AND_MULTICORE' in verification.read_text(encoding='utf-8') and marker in rollback.read_text(encoding='utf-8')
roles=[dict(path=str(p.resolve()),bytes=p.stat().st_size,sha256=sha(p)) for p in (candidate,patch,verification,rollback)]
reopen=dict(roles=roles,exe=str(exe),exeSha256=sha(exe),baseline=before,modified=after,rollback=undo,restoredSha256=sha(restored),originalArchiveSha256=sha(original),performanceReport=str(a/'SKIP_OPTION_1G_PERFORMANCE.json'))
(a/'FINAL_ROLE_REOPEN.json').write_text(json.dumps(reopen,ensure_ascii=False,indent=2),encoding='utf-8')
for item in roles:print(json.dumps(item,ensure_ascii=False),flush=True)
print('SKIP_OPTION_TRANSACTION=PASS',flush=True)
