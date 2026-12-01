"""Build and verify the stable four-role delivery, without modifying the original archive."""
from pathlib import Path
import base64
import hashlib
import json
import os
import shutil
import subprocess
import tempfile
import zipfile

root = Path(__file__).resolve().parent.parent
roles = root / 'artifacts/transaction'
roles.mkdir(parents=True, exist_ok=True)
target_path = root / '归档.zip'
original = target_path if target_path.exists() else roles / 'ORIGINAL_ARCHIVE.zip'
candidate = roles / 'MODIFIED_FILE.zip'
patch = roles / 'DIFF_FILE.patch'
verification = roles / 'VERIFICATION.txt'
rollback = roles / 'ROLLBACK.sh'
exe = root / 'artifacts/history-controls-win-x64/NodeController.exe'
baseline_exe = roles / 'BASELINE.exe'
fixture = root / 'fixtures/ten-proxies.txt'
records = []

def digest(path):
    with open(path, 'rb') as stream:
        return hashlib.file_digest(stream, 'sha256').hexdigest()

def run(label, args, cwd=root, expected=0):
    result = subprocess.run([str(a) for a in args], cwd=cwd, text=True, encoding='utf-8', errors='replace', capture_output=True)
    records.append(dict(label=label, cwd=str(cwd), command=[str(a) for a in args], stdout=result.stdout, stderr=result.stderr, exit=result.returncode))
    (roles/'latest-partial-ledger.json').write_text(json.dumps(records,ensure_ascii=False,indent=2),encoding='utf-8')
    if result.returncode != expected:
        print(result.stdout, result.stderr)
        raise RuntimeError(f'{label}: exit {result.returncode}, expected {expected}')
    print(f'{label}: exit={result.returncode} ' + result.stdout.strip()[:260], flush=True)
    return result

original_sha = digest(original)
assert original_sha == '6b71caa043d319eb31930841949b630518f6f8c25172cc98016cae53c95ef3e9'
baseline_exe_sha = digest(baseline_exe)
assert baseline_exe_sha == '5b454e9e84967df772109ab44b0b813f3ef6482de3e08bce53f8caf80fb8698e'
exe_sha = digest(exe)

# A single executable, not a DLL-dependent output directory.
readme = exe.parent / 'README.txt'
assert readme.is_file(), 'Run Package-Server.ps1 before building delivery evidence'
(exe.parent / 'SHA256SUMS.txt').write_text(exe_sha + '  NodeController.exe\n', encoding='ascii')

# Build a changed COPY of the supplied archive: preserve original entries, overlay actual source/docs.
members = {}
with zipfile.ZipFile(original) as z:
    for info in z.infolist():
        if not info.is_dir(): members[info.filename] = z.read(info.filename)
for path in root.iterdir():
    if path.is_file() and path.suffix.lower() in ('.md','.txt','.json','.slnx','.props','.cmd'):
        members[path.name] = path.read_bytes()
for directory in ('src','tests','scripts','fixtures'):
    for path in (root / directory).rglob('*'):
        if path.is_file() and not any(part in ('bin','obj','__pycache__') for part in path.relative_to(root).parts):
            members[path.relative_to(root).as_posix()] = path.read_bytes()
for name in ('NodeController.exe','README.txt','SHA256SUMS.txt'):
    members['release/' + name] = (exe.parent / name).read_bytes()
members['baseline/original.zip'] = original.read_bytes()
temporary = candidate.with_suffix('.zip.tmp')
with zipfile.ZipFile(temporary, 'w', zipfile.ZIP_DEFLATED, compresslevel=6) as z:
    for name, data in sorted(members.items()): z.writestr(name, data)
os.replace(temporary, candidate)
candidate_sha = digest(candidate)

# Native git binary patch reconstructs the exact archive bytes.
work = Path(tempfile.mkdtemp(prefix='patch-build-', dir=roles))
run('DIFF_INIT', ['git','init','-q',str(work)])
shutil.copyfile(original, work / 'project.zip')
run('DIFF_BASELINE_INDEX', ['git','-c','core.autocrlf=false','add','--','project.zip'], cwd=work)
shutil.copyfile(candidate, work / 'project.zip')
run('WRITE_BINARY_PATCH', ['git','-c','core.autocrlf=false','diff','--binary','--output=' + str(patch),'--','project.zip'], cwd=work)
reconstructed = Path(tempfile.mkdtemp(prefix='patch-reopen-', dir=roles))
run('PATCH_INIT', ['git','init','-q',str(reconstructed)])
shutil.copyfile(original, reconstructed / 'project.zip')
run('PATCH_RECONSTRUCT', ['git','apply','--binary',str(patch)], cwd=reconstructed)
assert digest(reconstructed / 'project.zip') == candidate_sha

# Self-contained archive rollback. Optional --exe restores the sibling pristine first executable.
encoded = base64.encodebytes(original.read_bytes()).decode('ascii')
script = '''#!/bin/sh
set -eu
kind=archive
case "${1-}" in --exe) kind=exe; shift;; --native-prompt) kind=native-prompt; shift;; --web-prompt) kind=web-prompt; shift;; --concurrency-exe) kind=concurrency-exe; shift;; --concurrency-web) kind=concurrency-web; shift;; --server-exe) kind=server-exe; shift;; --dashboard-exe) kind=dashboard-exe; shift;; --file-io-exe) kind=file-io-exe; shift;; --simulation-exe) kind=simulation-exe; shift;; --single-table-exe) kind=single-table-exe; shift;; --data-task-exe) kind=data-task-exe; shift;; --remaining-exe) kind=remaining-exe; shift;; --quick-read-exe) kind=quick-read-exe; shift;; --progress-exe) kind=progress-exe; shift;; --no-blank-exe) kind=no-blank-exe; shift;; --speed-file-exe) kind=speed-file-exe; shift;; --average-speed-exe) kind=average-speed-exe; shift;; --ip-pool-exe) kind=ip-pool-exe; shift;; --ttl-debug-exe) kind=ttl-debug-exe; shift;; esac
[ "$#" -eq 1 ] || { echo 'Usage: ROLLBACK.sh [--exe|--native-prompt|--web-prompt|--concurrency-exe|--concurrency-web|--server-exe|--dashboard-exe|--file-io-exe|--simulation-exe|--single-table-exe|--data-task-exe|--remaining-exe|--quick-read-exe|--progress-exe|--no-blank-exe|--speed-file-exe|--average-speed-exe|--ip-pool-exe|--ttl-debug-exe] TARGET_COPY' >&2; exit 2; }
target=$1
[ -f "$target" ] || { echo 'Target copy must exist' >&2; exit 2; }
here=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
tmp="${target}.rollback.$$"
trap 'rm -f -- "$tmp"' EXIT HUP INT TERM
if [ "$kind" = ttl-debug-exe ]; then
  expected=TTL_DEBUG_BASELINE_HASH
  [ "$target" -ef "$here/BASELINE_TTL_DEBUG.exe" ] && { echo 'Refusing to overwrite baseline' >&2; exit 2; }
  cp -- "$here/BASELINE_TTL_DEBUG.exe" "$tmp"
elif [ "$kind" = ip-pool-exe ]; then
  expected=IP_POOL_BASELINE_HASH
  [ "$target" -ef "$here/BASELINE_IP_POOL.exe" ] && { echo 'Refusing to overwrite baseline' >&2; exit 2; }
  cp -- "$here/BASELINE_IP_POOL.exe" "$tmp"
elif [ "$kind" = average-speed-exe ]; then
  expected=AVERAGE_SPEED_BASELINE_HASH
  [ "$target" -ef "$here/BASELINE_AVERAGE_SPEED.exe" ] && { echo 'Refusing to overwrite baseline' >&2; exit 2; }
  cp -- "$here/BASELINE_AVERAGE_SPEED.exe" "$tmp"
elif [ "$kind" = exe ]; then
  expected=EXE_SHA
  [ "$target" -ef "$here/BASELINE.exe" ] && { echo 'Refusing to overwrite baseline' >&2; exit 2; }
  cp -- "$here/BASELINE.exe" "$tmp"
elif [ "$kind" = concurrency-exe ]; then
  expected=CONCURRENCY_BASELINE_HASH
  [ "$target" -ef "$here/BASELINE_CONCURRENCY.exe" ] && { echo 'Refusing to overwrite baseline' >&2; exit 2; }
  cp -- "$here/BASELINE_CONCURRENCY.exe" "$tmp"
elif [ "$kind" = concurrency-web ]; then
  expected=CONCURRENCY_WEB_HASH
  cp -- "$here/BASELINE_CONCURRENCY/src/Node.Host/wwwroot/index.html" "$tmp"
elif [ "$kind" = server-exe ]; then
  expected=SERVER_BASELINE_HASH
  [ "$target" -ef "$here/BASELINE_SERVER_READY.exe" ] && { echo 'Refusing to overwrite baseline' >&2; exit 2; }
  cp -- "$here/BASELINE_SERVER_READY.exe" "$tmp"
elif [ "$kind" = dashboard-exe ]; then
  expected=DASHBOARD_BASELINE_HASH
  [ "$target" -ef "$here/BASELINE_DASHBOARD.exe" ] && { echo 'Refusing to overwrite baseline' >&2; exit 2; }
  cp -- "$here/BASELINE_DASHBOARD.exe" "$tmp"
elif [ "$kind" = file-io-exe ]; then
  expected=FILE_IO_BASELINE_HASH
  [ "$target" -ef "$here/BASELINE_FILE_IO.exe" ] && { echo 'Refusing to overwrite baseline' >&2; exit 2; }
  cp -- "$here/BASELINE_FILE_IO.exe" "$tmp"
elif [ "$kind" = simulation-exe ]; then
  expected=SIMULATION_BASELINE_HASH
  [ "$target" -ef "$here/BASELINE_SIMULATION.exe" ] && { echo 'Refusing to overwrite baseline' >&2; exit 2; }
  cp -- "$here/BASELINE_SIMULATION.exe" "$tmp"
elif [ "$kind" = single-table-exe ]; then
  expected=SINGLE_TABLE_BASELINE_HASH
  [ "$target" -ef "$here/BASELINE_SINGLE_TABLE.exe" ] && { echo 'Refusing to overwrite baseline' >&2; exit 2; }
  cp -- "$here/BASELINE_SINGLE_TABLE.exe" "$tmp"
elif [ "$kind" = data-task-exe ]; then
  expected=DATA_TASK_BASELINE_HASH
  [ "$target" -ef "$here/BASELINE_VALIDATION_SPEED.exe" ] && { echo 'Refusing to overwrite baseline' >&2; exit 2; }
  cp -- "$here/BASELINE_VALIDATION_SPEED.exe" "$tmp"
elif [ "$kind" = remaining-exe ]; then
  expected=REMAINING_BASELINE_HASH
  [ "$target" -ef "$here/BASELINE_REMAINING.exe" ] && { echo 'Refusing to overwrite baseline' >&2; exit 2; }
  cp -- "$here/BASELINE_REMAINING.exe" "$tmp"
elif [ "$kind" = quick-read-exe ]; then
  expected=QUICK_READ_BASELINE_HASH
  [ "$target" -ef "$here/BASELINE_FORMAT.exe" ] && { echo 'Refusing to overwrite baseline' >&2; exit 2; }
  cp -- "$here/BASELINE_FORMAT.exe" "$tmp"
elif [ "$kind" = progress-exe ]; then
  expected=PROGRESS_BASELINE_HASH
  [ "$target" -ef "$here/BASELINE_PROGRESS.exe" ] && { echo 'Refusing to overwrite baseline' >&2; exit 2; }
  cp -- "$here/BASELINE_PROGRESS.exe" "$tmp"
elif [ "$kind" = no-blank-exe ]; then
  expected=NO_BLANK_BASELINE_HASH
  [ "$target" -ef "$here/BASELINE_NO_BLANK.exe" ] && { echo 'Refusing to overwrite baseline' >&2; exit 2; }
  cp -- "$here/BASELINE_NO_BLANK.exe" "$tmp"
elif [ "$kind" = speed-file-exe ]; then
  expected=SPEED_FILE_BASELINE_HASH
  [ "$target" -ef "$here/BASELINE_SPEED_FILE.exe" ] && { echo 'Refusing to overwrite baseline' >&2; exit 2; }
  cp -- "$here/BASELINE_SPEED_FILE.exe" "$tmp"
elif [ "$kind" = native-prompt ]; then
  expected=NATIVE_PROMPT_SHA
  cp -- "$here/BASELINE_HTTP_PROMPT/LauncherForm.cs" "$tmp"
elif [ "$kind" = web-prompt ]; then
  expected=WEB_PROMPT_SHA
  cp -- "$here/BASELINE_HTTP_PROMPT/index.html" "$tmp"
else
  expected=ARCHIVE_SHA
  base64 -d > "$tmp" <<'PRISTINE_ARCHIVE'
BASE64
PRISTINE_ARCHIVE
fi
if command -v sha256sum >/dev/null 2>&1; then actual=$(sha256sum "$tmp" | cut -d ' ' -f 1)
else actual=$(shasum -a 256 "$tmp" | cut -d ' ' -f 1); fi
[ "$actual" = "$expected" ] || { echo 'Rollback hash mismatch' >&2; exit 3; }
mv -- "$tmp" "$target"
echo "ROLLBACK_$kind SHA256=$actual"
'''.replace('EXE_SHA', baseline_exe_sha).replace('ARCHIVE_SHA', original_sha).replace('BASE64', encoded.rstrip())
popup_baseline = roles / 'BASELINE_HTTP_PROMPT'
if popup_baseline.exists():
    script = script.replace('NATIVE_PROMPT_SHA', digest(popup_baseline / 'LauncherForm.cs')).replace('WEB_PROMPT_SHA', digest(popup_baseline / 'index.html'))
concurrency_baseline = roles/'BASELINE_CONCURRENCY.exe'
if concurrency_baseline.exists():
    script = script.replace('CONCURRENCY_BASELINE_HASH', digest(concurrency_baseline))
    script = script.replace('CONCURRENCY_WEB_HASH', digest(roles/'BASELINE_CONCURRENCY/src/Node.Host/wwwroot/index.html'))
server_baseline = roles/'BASELINE_SERVER_READY.exe'
if server_baseline.exists():
    script = script.replace('SERVER_BASELINE_HASH', digest(server_baseline))
dashboard_baseline = roles/'BASELINE_DASHBOARD.exe'
if dashboard_baseline.exists():
    script = script.replace('DASHBOARD_BASELINE_HASH', digest(dashboard_baseline))
file_io_baseline = roles/'BASELINE_FILE_IO.exe'
simulation_baseline = roles/'BASELINE_SIMULATION.exe'
assert digest(file_io_baseline) == '66f0dffe8130b32ba37eb2d8160216ea7670e736f97ff56f037a5b88a38bc79e'
assert digest(simulation_baseline) == 'e4afd63edc486d1f26ae70ed92d243c538fae8509660c0941cddeba6fe211544'
script = script.replace('FILE_IO_BASELINE_HASH', digest(file_io_baseline)).replace('SIMULATION_BASELINE_HASH', digest(simulation_baseline))
single_table_baseline=roles/'BASELINE_SINGLE_TABLE.exe'
assert digest(single_table_baseline)=='2aed958086edd112ee192715eee62ec083929afe0cd3ef4145e006cb109ce982'
script=script.replace('SINGLE_TABLE_BASELINE_HASH',digest(single_table_baseline))
data_task_baseline=roles/'BASELINE_VALIDATION_SPEED.exe'
assert digest(data_task_baseline)=='98cd8b31e2cafd168a504cae59372353ba5dae8886e50caa2ed40ccd4eb73e87'
script=script.replace('DATA_TASK_BASELINE_HASH',digest(data_task_baseline))
remaining_baseline=roles/'BASELINE_REMAINING.exe'
assert digest(remaining_baseline)=='31399a86d9106838954662e6e75e219987c7e68645c0d9c3d48ea7018ffc2c4f'
script=script.replace('REMAINING_BASELINE_HASH',digest(remaining_baseline))
quick_baseline=roles/'BASELINE_FORMAT.exe'
assert digest(quick_baseline)=='d0c837ba65f03bfc5cace90342896d32c89a09fb177f6a3c4dd2ec62a3057ae3'
script=script.replace('QUICK_READ_BASELINE_HASH',digest(quick_baseline))
progress_baseline=roles/'BASELINE_PROGRESS.exe'
assert digest(progress_baseline)=='23187b7889d350ef0ffdaa55f8ad59c83fd7841126e2967e910279d1a1a91189'
script=script.replace('PROGRESS_BASELINE_HASH',digest(progress_baseline))
no_blank_baseline=roles/'BASELINE_NO_BLANK.exe'
assert digest(no_blank_baseline)=='02101cf44c8acedc909216525594b49e8848c33a33ddcda4b56ab450eb81d357'
script=script.replace('NO_BLANK_BASELINE_HASH',digest(no_blank_baseline))
speed_file_baseline=roles/'BASELINE_SPEED_FILE.exe'
assert digest(speed_file_baseline)=='6d93b0157ec4c6f493823ec94a53d4b4240a54918c8775bb894f5654a4409254'
script=script.replace('SPEED_FILE_BASELINE_HASH',digest(speed_file_baseline))
average_speed_baseline=roles/'BASELINE_AVERAGE_SPEED.exe'
assert digest(average_speed_baseline)=='07b254f19dd6cd0807a2d52d8181a82445b4b03d02d8774d55ab7969cae8ab3a'
script=script.replace('AVERAGE_SPEED_BASELINE_HASH',digest(average_speed_baseline))
ip_pool_baseline=roles/'BASELINE_IP_POOL.exe'
assert digest(ip_pool_baseline)=='06bb83831dd8d2ff6ed28f0f4698f4aa4b57e684945c92eb03fc80c213e0d028'
script=script.replace('IP_POOL_BASELINE_HASH',digest(ip_pool_baseline))
ttl_debug_baseline=roles/'BASELINE_TTL_DEBUG.exe'
assert digest(ttl_debug_baseline)=='888c772495aeb38c868f2917d448b141a3da2a51c32ec89b446349f9cbfd5a34'
script=script.replace('TTL_DEBUG_BASELINE_HASH',digest(ttl_debug_baseline))
rollback.write_text(script, encoding='utf-8', newline='\n')
os.chmod(rollback, 0o755)
bash = Path('C:/Program Files/Git/bin/bash.exe')
restored_zip = roles / 'rollback-archive-copy.zip'
shutil.copyfile(candidate, restored_zip)
run('ROLLBACK_ARCHIVE', [bash,rollback.as_posix(),restored_zip.as_posix()])
assert digest(restored_zip) == original_sha
restored_exe = roles / 'rollback-executable-copy.exe'
shutil.copyfile(exe, restored_exe)
run('ROLLBACK_EXECUTABLE', [bash,rollback.as_posix(),'--exe',restored_exe.as_posix()])
assert digest(restored_exe) == baseline_exe_sha

python = 'python'
run('BASELINE_ARCHIVE', [python,root/'scripts/archive_check.py',original], expected=2)
run('MODIFIED_ARCHIVE', [python,root/'scripts/archive_check.py',candidate])
run('ROLLBACK_ARCHIVE_BEHAVIOR', [python,root/'scripts/archive_check.py',restored_zip], expected=2)
run('BASELINE', [python,root/'scripts/probe_features.py',baseline_exe,fixture], expected=2)
run('MODIFIED', [python,root/'scripts/probe_features.py',exe,fixture])
run('ROLLBACK', [python,root/'scripts/probe_features.py',restored_exe,fixture], expected=2)
if popup_baseline.exists():
    native_copy, web_copy = roles/'rollback-popup-native.cs', roles/'rollback-popup-web.html'
    shutil.copyfile(root/'src/Node.Host/LauncherForm.cs', native_copy)
    shutil.copyfile(root/'src/Node.Host/wwwroot/index.html', web_copy)
    run('BASELINE_HTTP_PROMPT', [python,root/'scripts/check_api_prompt.py',popup_baseline/'LauncherForm.cs',popup_baseline/'index.html'], expected=2)
    run('MODIFIED_HTTP_PROMPT', [python,root/'scripts/check_api_prompt.py',root/'src/Node.Host/LauncherForm.cs',root/'src/Node.Host/wwwroot/index.html'])
    run('RESTORE_NATIVE_POPUP_COPY', [bash,rollback.as_posix(),'--native-prompt',native_copy.as_posix()])
    run('RESTORE_WEB_POPUP_COPY', [bash,rollback.as_posix(),'--web-prompt',web_copy.as_posix()])
    assert digest(native_copy) == digest(popup_baseline/'LauncherForm.cs')
    assert digest(web_copy) == digest(popup_baseline/'index.html')
    run('ROLLBACK_HTTP_PROMPT', [python,root/'scripts/check_api_prompt.py',native_copy,web_copy], expected=2)
if concurrency_baseline.exists():
    concurrency_copy = roles/'rollback-concurrency-copy.exe'
    shutil.copyfile(exe, concurrency_copy)
    run('BASELINE_CONCURRENCY', [python,root/'scripts/check_concurrency.py',concurrency_baseline,'2000'], expected=2)
    run('MODIFIED_CONCURRENCY', [python,root/'scripts/check_concurrency.py',exe,'2000'])
    run('RESTORE_CONCURRENCY_EXE_COPY', [bash,rollback.as_posix(),'--concurrency-exe',concurrency_copy.as_posix()])
    assert digest(concurrency_copy) == digest(concurrency_baseline)
    run('ROLLBACK_CONCURRENCY', [python,root/'scripts/check_concurrency.py',concurrency_copy,'2000'], expected=2)
    node = shutil.which('node')
    assert node, 'Node.js needed for offline HTML function regression'
    web_baseline = roles/'BASELINE_CONCURRENCY/src/Node.Host/wwwroot/index.html'
    web_copy = roles/'rollback-concurrency-web.html'
    shutil.copyfile(root/'src/Node.Host/wwwroot/index.html', web_copy)
    run('BASELINE_CONCURRENCY_UI', [node,root/'scripts/check_ui_concurrency.js',web_baseline], expected=2)
    run('MODIFIED_CONCURRENCY_UI', [node,root/'scripts/check_ui_concurrency.js',root/'src/Node.Host/wwwroot/index.html'])
    run('RESTORE_CONCURRENCY_WEB_COPY', [bash,rollback.as_posix(),'--concurrency-web',web_copy.as_posix()])
    assert digest(web_copy) == digest(web_baseline)
    run('ROLLBACK_CONCURRENCY_UI', [node,root/'scripts/check_ui_concurrency.js',web_copy], expected=2)
if server_baseline.exists():
    server_copy = roles/'rollback-server-copy.exe'
    shutil.copyfile(exe, server_copy)
    run('BASELINE_SERVER_READY', [python,root/'scripts/check_server_ready.py',server_baseline], expected=2)
    run('MODIFIED_SERVER_READY', [python,root/'scripts/check_server_ready.py',exe])
    run('RESTORE_SERVER_EXE_COPY', [bash,rollback.as_posix(),'--server-exe',server_copy.as_posix()])
    assert digest(server_copy) == digest(server_baseline)
    run('ROLLBACK_SERVER_READY', [python,root/'scripts/check_server_ready.py',server_copy], expected=2)
if dashboard_baseline.exists():
    dashboard_copy = roles/'rollback-dashboard-copy.exe'
    shutil.copyfile(exe, dashboard_copy)
    run('BASELINE_DASHBOARD', [python,root/'scripts/check_dashboard.py',dashboard_baseline], expected=2)
    run('MODIFIED_DASHBOARD', [python,root/'scripts/check_dashboard.py',exe])
    run('RESTORE_DASHBOARD_EXE_COPY', [bash,rollback.as_posix(),'--dashboard-exe',dashboard_copy.as_posix()])
    assert digest(dashboard_copy) == digest(dashboard_baseline)
    run('ROLLBACK_DASHBOARD', [python,root/'scripts/check_dashboard.py',dashboard_copy], expected=2)
sample = Path('C:/Users/Administrator/Desktop/1.txt')
for suffix, base, probe, input_file, flag in (
    ('FILE_IO',file_io_baseline,root/'scripts/check_file_io.py',sample,'--file-io-exe'),
    ('SIMULATION',simulation_baseline,root/'scripts/check_simulation.py',root/'fixtures/mock-accounts-6000.txt','--simulation-exe'),
    ('SINGLE_TABLE',single_table_baseline,root/'scripts/check_single_table.py',root/'fixtures/mock-accounts-6000.txt','--single-table-exe'),
    ('DATA_TASK',data_task_baseline,root/'scripts/check_data_task.py',root/'fixtures/mock-accounts-6000.txt','--data-task-exe'),
    ('REMAINING',remaining_baseline,root/'scripts/check_remaining.py',root/'fixtures/mock-accounts-6000.txt','--remaining-exe'),
    ('START_FLOW',remaining_baseline,root/'scripts/check_start_flow.py',root/'fixtures/mock-accounts-6000.txt','--remaining-exe'),
    ('QUICK_READ',quick_baseline,root/'scripts/check_fast_ready.py',root/'fixtures/mock-accounts-6000.txt','--quick-read-exe'),
    ('PROGRESS',progress_baseline,root/'scripts/check_progress.py',root/'fixtures/mock-accounts-6000.txt','--progress-exe'),
    ('NO_BLANK',no_blank_baseline,root/'scripts/check_no_blank.py',root/'fixtures/mock-accounts-6000.txt','--no-blank-exe'),
    ('SPEED_FILE',speed_file_baseline,root/'scripts/check_speed_file.py',root/'fixtures/mock-accounts-6000.txt','--speed-file-exe'),
    ('AVERAGE_SPEED',average_speed_baseline,root/'scripts/check_average_speed.py',root/'fixtures/mock-accounts-6000.txt','--average-speed-exe'),
    ('IP_POOL',ip_pool_baseline,root/'scripts/check_ip_pool.py',root/'fixtures/mock-accounts-6000.txt','--ip-pool-exe'),
    ('TTL_DEBUG',ttl_debug_baseline,root/'scripts/check_ttl_debug_history.py',root/'fixtures/mock-accounts-6000.txt','--ttl-debug-exe')):
    restored = roles/('rollback-' + suffix.lower() + '-copy.exe'); shutil.copyfile(exe,restored)
    run('BASELINE_' + suffix,[python,probe,base,input_file],expected=2)
    run('MODIFIED_' + suffix,[python,probe,exe,input_file])
    run('RESTORE_' + suffix + '_EXE_COPY',[bash,rollback.as_posix(),flag,restored.as_posix()])
    assert digest(restored) == digest(base)
    run('ROLLBACK_' + suffix,[python,probe,restored,input_file],expected=2)
run('OFFLINE_FINAL',[root/'.dotnet/dotnet.exe','run','--project',root/'tests/Node.Tests/Node.Tests.csproj','-c','Release','--no-build'])
run('SQLITE_DEFAULT_PATH', [python,root/'scripts/check_sqlite_default_path.py',exe])
run('FINAL_API_INTEGRATION', [python,root/'scripts/accept_api.py','--exe',exe])

# Reapply the change from the verified patch reconstruction; leave the original untouched.
shutil.copyfile(reconstructed / 'project.zip', candidate)
assert digest(candidate) == candidate_sha and digest(original) == original_sha
body = ['VERIFIED TRANSACTION / 2026-12-01 Asia/Shanghai',
    'TARGET=' + str(target_path), 'TARGET_SHA256=' + original_sha,
    'BASELINE_ARCHIVE_READ=' + str(original),
    'TARGET_PATH_PRESENT_AT_DELIVERY=' + str(target_path.exists()),
    'MODIFIED_FILE=' + str(candidate), 'DIFF_FILE=' + str(patch),
    'VERIFICATION=' + str(verification), 'ROLLBACK=' + str(rollback),
    'SUPPLEMENTAL_BASELINE_EXE=' + str(baseline_exe), 'BASELINE_EXE_SHA256=' + baseline_exe_sha,
    'MODIFIED_EXE=' + str(exe), 'MODIFIED_EXE_SHA256=' + exe_sha,
    'CANDIDATE_SHA256=' + candidate_sha, 'PATCH_RECONSTRUCTED_SHA256=' + candidate_sha,
    'HTTP_PROMPT_CHECK=source control-flow contract, plus packaged HTML served by the real EXE; no live supplier test or native dialog click was performed.',
    'CONCURRENCY_CHECK=2000 setting accepted; finite 64-node loopback-only negative batch; 2000 in-flight scheduler fixture. No real Google 2000-concurrency claim. Positive Int32 values only; actual node count, resources, 256KiB extraction response and finite batches still apply.',
    'PACKAGING_FAILURES=First Windows PowerShell CMD run exited1 because Get-FileHash was unavailable in this environment; replaced hash/archive modules with framework APIs. Second exited1 because Start-Process returned a blank ExitCode; cached the process Handle and refreshed after WaitForExit. Third exact one-click CMD exited0 with PACKAGE=PASS. Logs retained below.',
    'SERVER_READY_CHECK=ConnectTimeout follows request budget rather than fixed5s; sanitized typed Chinese error; API defaults visible with portable plaintext JSON. Single-file package smoke uses a fresh EXE-only directory and unavailable DOTNET_ROOT; remote server itself NOT_RUN.',
    'DASHBOARD_CHECK=WinForms + HTML task-settings/statistics/progress/results layout; real snapshot projection, search/filter/page100 and all-filtered-returned-result CSV. Concurrency default20, RetryCount 0..5(default0), TimeoutSeconds 1..60(default15) are persisted/applied. Extra retries repeat only the failed stage on the same route; 403/429/challenge/cancel never retry; extraction remains one call. Generic file parsing and synthetic mock extension described below; no real account/SQL/cluster implementation.',
    'TTL_DEBUG_CURRENT_OVERRIDE=Newest request overrides no-refill/same-entry retries: always-on hidden SOCKS5, immediate first batch shared least-used leases;1000 entries supply2000 slots2each. TTL default60s measured conservatively from extraction request start; expiry forbids new leases, assigned unexpired work may finish even when retired during prefetch. Replenisher checks each1s, only deficits/near-expiry, one fetch in-flight; bounded target<=8192, no unbounded accumulation. Failed entries evicted+quarantined60s; retry picks another valid entry; empty pool waits refill/cancel, no direct fallback. Normal mode no attempt log; DebugMode true uses2N bounded channel/single JSONL+seek-index writer with stage/typed failure/retry decision/entry/duration/mock final/extraction events, no API credentials or duplicate account passwords. Auto-created absolute EXE data/history.sqlite stores task catalogue + proxy address IDs; account rows remain32B+8B indexes, new row tag26=2 storesSQL proxy ID28..31; old0/1 compatible, bounded page ID lookups avoid unbounded historical catalogue RAM. Native+HTML page histories50/select no auto-resume; missing source explicit. New61-unit suite includes fake60s expiry1000/2000, real4/16 sharing, failed-node change/debug modes/SQLite reopen/owner isolation, one-flight cancel/shortTTL renewal. New packaged loopback probe retains actual Timeout or Socket causes, paced refill gaps, DB quick_check and restart; no real supplier/account/Google acceptance.',
    'IP_POOL_CURRENT_OVERRIDE=Latest correction: speed-first one fresh original-query extraction, never wait for as many distinct entries as concurrency. 1000 entries share2000 fixed async slots,2per entry; uneven cases floor/ceil. No automatic second extraction or num rewrite. SOCKS5 always true in main native+web, switch not mounted/native and hidden/web. Backend local-only API retained for fixtures. Fresh start replaces previous pool, failure cannot fall back to stale entries. Worker slot determines entry; actual entry index persisted in spare bytes28..31 of32B record tagged26=1, old untagged records use historical row mapping; indexes remain40B/row. Plan2000/1000 exact, actual4entry/16connection barrier fixture proves all4per entry and disk/reopen mapping. This is not2000live provider capacity acceptance or an auto-refill/expiry/health-check implementation.',
    'AVERAGE_SPEED_CURRENT_OVERRIDE=Latest user switches main native+HTML speed to cumulative RowsPerSecond=classified committed results/validation elapsed, beforeStart dash, terminal preserves frozen final average. Backend1second CurrentRowsPerSecond telemetry is unchanged; previous speed-file checks cover that telemetry, not current display. New native fixed snapshots and actual served HTML VM prove40.0/50.0 despite different instantaneous rates and retain50.0/55.5 on Cancelled/Completed; live6000-row fixture validates mean math. No source/proxy/concurrency/file behavior changed.',
    'SPEED_FILE_CHECK=CurrentRowsPerSecond now sampled independently once per full>=1000ms interval from classified committed rows; held between samples, idle window zero, terminal zero (no short-final-batch division). Periodic publisher runs even when no result arrives; disk commit500ms unchanged. Header metadata reports name/size/source/HeaderEncoding UTF8 or UTF8 BOM/DetectedRecordFormat four or three hyphens. Native FileDrop wired95 controls across form/grid/API box, shared open/drop registration, persistent rejection and blocks accidental old-file start; selection epoch rejects stale polls. Native CLI invokes the same handler with DataObject and real bounded prep, no window/backend network: this does not claim physical Explorer/UIPI drag tested. Main still64KiB/one example, ValidateRowFormat=false, no real account/Google requests.',
    'SPEED_FILE_BASELINE=' + str(speed_file_baseline) + ' SHA256=' + digest(speed_file_baseline),
    'NO_BLANK_CHECK=Latest user overrides earlier hide-before-start rule: Remaining is always visible in the third metric slot, placeholder0 before Start, speed stays dash. Native constructor/ApplyFileSummary Visible=true; HTML static visibility visible/aria-hidden false and renderer always visible. Existing dynamic total/complete/remaining computation, fixed4x3 grid, eight outcomes,64KiB quick readiness unchanged. Versioned remaining regression accepts historical hidden protocol only for archived builds; current no-blank probe specifically requires all phases visible and idle0.',
    'NO_BLANK_BASELINE=' + str(no_blank_baseline) + ' SHA256=' + digest(no_blank_baseline),
    'PROGRESS_CHECK=Newest final UI order is fixed 总数/完成/剩余/速度, first row4 columns. Native/HTML never rename completed to read/ready. RowsRead counts complete lines admitted into bounded window, not header sample; total follows published RowsRead, completion is classified committed prefix, remaining=max(0,total-completion). Header Ready shows0/0 and hides remaining/speed until Start. Read-only in-memory updates give backlog before first delayed result; counters monotonic, bounded2N published backlog, persist at normal result checkpoints. Eight result categories unchanged, status header账号状态. No extra full scan/row format pass. Old performance reports remain23187 provenance; no claim latest-counter build repeated90s benchmark.',
    'PROGRESS_FIXTURE_COMPAT_CORRECTION=Initial transaction exited1 at BASELINE_REMAINING: the shared HTML fixture incorrectly required the new rowsRead semantics from an older baseline. Actual old values100/30/70 were correct for that predecessor; gated new dynamic assertions on the served new field. Preserved literal failed stdout/stderr; production02101 EXE unchanged and new progress fixture had already passed. Partial ledger is now persisted after each command.',
    'PROGRESS_BASELINE=' + str(progress_baseline) + ' SHA256=' + digest(progress_baseline),
    'QUICK_READ_CHECK=Latest user supersedes100-row format validation: first64KiB readable UTF8 header plus first nonempty parseable example only. Main native and HTML always pass ValidateRowFormat=false, so streaming producer skips per-row UTF8/separator validation; raw line segmentation/bounded queue/index writing remain necessary. Old API default true is compatibility only. Blank first-example account/password rejected; four-hyphen delimiter preferred, three compatible, password bytes preserved. Later malformed fields do not block readiness or enter per-row format checking in the main mock path. This does not guarantee the whole file format or any real account credentials.',
    'WRITE_DESIGN=Workers enqueue result metadata, not per-worker TXT writes. Single ordered writer uses32B row +8B category index per committed row; global2N window bounds pending/reorder. With results arriving Commit flushes OS buffers roughly500ms, then atomic manifest; normal completion Flush(true). Not fsync per row, not a power-failure durability/resume guarantee. Export reads unchanged source spans using category indexes and streams TXT; source must remain available unchanged.',
    'FORMAT_TOOL_CORRECTION=Initial packaged label regression exited2 because the explicit four-hyphen example was missing from the main HTML hint; corrected label, then user superseded that route with quick header-only readiness. Historical failure stdout retained, not treated as current passing evidence.',
    'STREAM_START_CHECK=Newest user supersedes automatic full scanning: UI native PrepareOnly=true and HTML complete?prepareOnly=true read at most1MiB and check100 nonempty sample lines; Ready with rowsCommitted0/unknown total/no full hash, no background scan. Explicit Start creates the bounded streaming producer/2000 async slots; local provider fixture proves extraction once + SOCKS5 greeting + internal3..5s + categories + exact-byte export. No CONNECT/Google/account target. Unknown total/remaining is not guessed. Start/stop/refresh labels explicit; entire remaining metric hidden before validation.',
    'REMAINING_BASELINE=' + str(remaining_baseline) + ' SHA256=' + digest(remaining_baseline),
    'REMAINING_TOOL_CORRECTION=Optional AGENTS.md absent caused inspection exit1; corrected Test-Path returned0. A later inspection guessed split Scan/Upload.cs files absent (logic is in DataFileWorkspace.cs); source errors retained, final command exit0. No product execution or source change in those failed reads.',
    'DATA_TASK_CHECK=Data-only UI; proxy-quality/source selector and delay controls removed. ValidationStarted depends on explicit mock mode and nonzero concurrency, never scanner Running. Before Start current speed dash/no average. Single Start saves optional API then /files/{id}/simulate with default2000/SOCKS5 enabled/internal3..5s; no /proxy-api/test or Google. Native --data-task-contract executes real StartDataSimulationAsync with an injected in-memory transport (zero network/backend) and inspects fields/control tree; browser local-only click tested separately. Connection retry0..5 is same-node establishment only.',
    'DATA_TASK_BASELINE=' + str(data_task_baseline) + ' SHA256=' + digest(data_task_baseline),
    'DATA_TASK_COMMAND_ERROR=One PowerShell orchestration command exited1 at parse time due embedded here-string delimiter. Corrected delimiters constructed in Python; no product/test command ran in the failed cell. Preserved data-task.command-parse-error.txt.',
    'SINGLE_TABLE_CHECK=BuildDashboardLayout/SetResultsView/ConfigureResultColumns and shared HTML resultTable: one grid/table, one pager(page100), one export button; switches proxy/data schemas, categories/export all filtered pages. Removed duplicate file panel. Actual packaged native --layout-contract constructs form without showing it or starting backend; browser upload6000/filter/page2/one-click auto-download/source-switch tested separately.',
    'SINGLE_TABLE_BASELINE=' + str(single_table_baseline) + ' SHA256=' + digest(single_table_baseline),
    'SINGLE_TABLE_FIXTURE_CORRECTION=The extracted legacy JS function fixture initially exited1 because it omitted the new resultView variable. Added resultView=proxy to fixture context; full HTML execution and product package had passed. Initial literal stderr preserved.',
    'FILE_IO_CHECK=Native original read-only; HTML4MiB chunk cache/resume; UTF8 complete-line scanner; fixed32B row+8B category indexes; page100; background streamed TXT export.partial->SHA/atomic result.txt->Range download. File data NEVER becomes proxy pool nodes.',
    'MOCK_CHECK=2000 async work slots, bounded2N input/output/reorder windows, contiguous-prefix writer; seed-based synthetic correct/incorrect, default random3..5s (UI hidden). Optional fresh API extraction once and TCP+SOCKS5 no-auth greeting; NO SOCKS CONNECT/Google/exit/account target. Eight categories PasswordCorrect/PasswordIncorrect/NotActivated/Locked/TwoFactor/NotExists/Timeout/Other; proxy connection failures fold into Timeout with per-row detail. Summary total/completed/remaining/current500ms rate. Real provider mode NOT_RUN.',
    'MOCK_LIMITS=single TXT<=16GiB, line<=1MiB, mock concurrency1..8192 (proxy checker original setting unchanged); source read block1MiB, I/O buffers bounded; indexes40B/row. Interrupted scans/mock expose committed prefix only, no resume. Background export can cancel but generation cannot resume; Range only downloads an already published file. No SQLite account ledger/cluster/power-loss guarantee.',
    'FILE_IO_BASELINE=' + str(file_io_baseline) + ' SHA256=' + digest(file_io_baseline),
    'SIMULATION_BASELINE=' + str(simulation_baseline) + ' SHA256=' + digest(simulation_baseline),
    'NEW_FAILURE_CORRECTION=publish initially hit locked older benchmark EXE (MSB4018/exit1); corrected fresh output folder. First simulation package tests42/43 (exit1) exposed Completed-before-gate-release race; terminal view and gate release now serialized. Subsequent45/45 offline tests passed; original failed logs retained.',
    'LOOPBACK_TCP_STRESS_NOTE=One2000-TCP unit stress run observed1996/2000 successful negotiations and exited1. This is preserved, not relabeled as all-success. Protocol correctness now uses128 real TCP greetings at64 slots; capacity2000 is independently tested by local async fixtures and the finite2..5s window.',
    'Changed fields/symbols: DataFileWorkspace.StartLocal/AppendChunkAsync/StartSimulation/ExportAsync/StartExport, SimulateAsync and proxy greeting worker, file endpoints, both file UIs, FileSimulationRequest MinDelayMs/MaxDelayMs/UseProxyFlow, CPU/queue/progress metrics; '
    'Changed fields/symbols: Backend.RunAsync /proxy-api/settings and /proxy-api/test, HTTP opt-in, personal self owner, /activity; '
    'RunCoordinator frozen ProxyNodes and per-node results; ProxyBatchExecutor; DPAPI settings store; LauncherForm/API HTML simplified split views; HTTP API confirmation removed from both UIs; Concurrency positive-only, no fixed 20 cap, no 20-row or 200-node truncation; bounded producer and consumers run together.',
    'No original archive bytes were modified by the agent. The original path was absent at delivery; '
    'an exact-size/SHA256-matched copy was read from this user recycle bin into ORIGINAL_ARCHIVE.zip, '
    'without restoring or modifying the original path. Rollback operated only on separate copies.',
    'BASELINE supplied archive: no C# or EXE; first executable supplemental baseline lacks /activity and pool.',
    'MODIFIED: API settings/activity/pool present, default concurrency20; twenty independent node/exits fixture and HTTP/password/shared-state tests below. Manual-text endpoint is retained only as low-level import/parser contract, not shown in either main UI.',
    'ROLLBACK: original archive hash restored; executable feature probe again returns 404 for both endpoints.',
    'Real Google: predecessor executable SHA ' + baseline_exe_sha + ' was observed in Chrome with '
    'Google HTTP200, request 862ms, run c8782ca0ef9d444fa6a25c3aa7595fd5, PID34500, Direct, '
    'ipify exit 103.151.173.96. This is NOT final-candidate proxy/P1-10/20 evidence.',
    'Real supplier extraction/actual external proxy routing/public remote device/billion-line processing: '
    'NOT accepted by fixture tests; see task gate. No account checks were performed.',
    'API network compatibility correction: extraction previously bypassed OS proxy. Observed OS proxy enabled, '
    'uncredentialed provider /iplist over OS route returned HTTP200; extraction now honors OS proxy. '
    'This no-query diagnostic did not request an authenticated proxy batch and is not real-node acceptance.',
    'Initial observed SDK network request failed connection (exit1), recovered by approved official download SHA512 check.',
    'Initial unit run 13/14: fixture counted stream read twice; corrected counting stream, limit stayed 65536.',
    'Intermediate pool unit run 19/20: Unicode word-boundary missed IP adjacent to Chinese; fixed digit boundary.',
    'Intermediate 25/26 cancellation race: callbacks could finish synchronously before Cancel wrote Cancelling; '
    'fixed by publishing Cancelling before invoking callbacks. The 20-node cancellation fixture now repeats twenty times.',
    '\nCOMMAND LEDGER (literal stdout/stderr and exit status):']
for record in records:
    body += ['\nLABEL=' + record['label'], 'CWD=' + record['cwd'],
             'ARGV=' + json.dumps(record['command'], ensure_ascii=False),
             'STDOUT_BEGIN',record['stdout'],'STDOUT_END','STDERR_BEGIN',record['stderr'],'STDERR_END','EXIT=' + str(record['exit'])]
for filename in ('tests.final.stdout.txt','tests.final.stderr.txt','tests.initial-failure.stdout.txt','tests.initial-failure.stderr.txt',
                 'tests.pool-whitelist-failure.stdout.txt','tests.pool-whitelist-failure.stderr.txt',
                 'publish.incomplete-ui-failure.stdout.txt','publish.incomplete-ui-failure.stderr.txt',
                 'publish.cancel-race-failure.stdout.txt','publish.cancel-race-failure.stderr.txt',
                 'publish.final.stdout.txt','publish.final.stderr.txt',
                 'publish.concurrency.stdout.txt','publish.concurrency.stderr.txt',
                 'package.server.stdout.txt','package.server.stderr.txt',
                 'package.server.initial.stdout.txt','package.server.initial.stderr.txt',
                 'package.cmd.stdout.txt','package.cmd.stderr.txt',
                 'package.cmd.initial.stdout.txt','package.cmd.initial.stderr.txt',
                 'package.cmd.exitcode-failure.stdout.txt','package.cmd.exitcode-failure.stderr.txt',
                 'dashboard.build.stdout.txt','dashboard.build.stderr.txt',
                 'dashboard-settings.unit.stdout.txt','dashboard-settings.unit.stderr.txt',
                 'package.dashboard-settings.stdout.txt','package.dashboard-settings.stderr.txt'):
    path = root / 'artifacts' / filename
    if path.exists(): body += ['\nSUPPLEMENTAL_LOG=' + str(path),path.read_text(encoding='utf-8')]
for log in sorted((root/'artifacts').glob('*file-io*.txt')) + sorted((root/'artifacts').glob('*simulation*.txt')) + sorted((root/'artifacts').glob('*categories*.txt')) + sorted((root/'artifacts').glob('*single-table*.txt')) + sorted((root/'artifacts').glob('*data-task*.txt')) + sorted((root/'artifacts').glob('*remaining*.txt')) + sorted((root/'artifacts').glob('*start-flow*.txt')) + sorted((root/'artifacts').glob('*preflight*.txt')) + sorted((root/'artifacts').glob('*quick-read*.txt')) + sorted((root/'artifacts').glob('*fast-ready*.txt')) + sorted((root/'artifacts').glob('*format*.txt')) + sorted((root/'artifacts').glob('performance.*.txt')) + sorted((root/'artifacts').glob('*progress*.txt')) + sorted((root/'artifacts').glob('*no-blank*.txt')) + sorted((root/'artifacts').glob('*speed-file*.txt')) + sorted((root/'artifacts').glob('*average-speed*.txt')) + sorted((root/'artifacts').glob('*ip-pool*.txt')) + sorted((root/'artifacts').glob('*ttl-debug*.txt')) + sorted((root/'artifacts').glob('sqlite.*.txt')) + sorted((root/'artifacts').glob('dataset.10g.*.txt')) + sorted((root/'artifacts').glob('random-window.*.txt')):
    if log.is_file(): body += ['\nSUPPLEMENTAL_LOG=' + str(log),log.read_text(encoding='utf-8-sig',errors='replace')]
for report in (root/'artifacts/test-data/DATASET.json',root/'artifacts/RANDOM_WINDOW_RESULT.json',root/'artifacts/FILE_IO_RESULT.json',root/'artifacts/SINGLE_TABLE_RESULT.json',root/'artifacts/DATA_TASK_RESULT.json',root/'artifacts/STREAM_START_RESULT.json',root/'artifacts/QUICK_READ_RESULT.json',root/'artifacts/PERFORMANCE_LOCAL.json',root/'artifacts/PERFORMANCE_SOCKS.json',root/'artifacts/PROGRESS_RESULT.json',root/'artifacts/NO_BLANK_RESULT.json',root/'artifacts/SPEED_FILE_RESULT.json',root/'artifacts/AVERAGE_SPEED_RESULT.json',root/'artifacts/IP_POOL_RESULT.json',root/'artifacts/TTL_DEBUG_HISTORY_RESULT.json'):
    if report.exists(): body += ['\nSUPPLEMENTAL_REPORT=' + str(report),report.read_text(encoding='utf-8-sig')]
for report in sorted((root/'artifacts/file-benchmark').glob('*/RESULT.json')) + sorted((root/'artifacts/mock-benchmark').glob('*/RESULT.json')):
    body += ['\nCAPACITY_REPORT=' + str(report),report.read_text(encoding='utf-8')]
verification.write_text('\n'.join(body), encoding='utf-8')
(roles / 'ledger.json').write_text(json.dumps(records, ensure_ascii=False, indent=2), encoding='utf-8')

# Reopen all four parseable roles before reporting.
with zipfile.ZipFile(candidate) as z: assert z.testzip() is None
with patch.open('rb') as f: assert f.read(20).startswith(b'diff --git')
assert verification.read_text(encoding='utf-8').startswith('VERIFIED TRANSACTION')
assert rollback.read_text(encoding='utf-8').startswith('#!/bin/sh')
for path in (candidate, patch, verification, rollback):
    print(json.dumps({'path':str(path),'sha256':digest(path),'bytes':path.stat().st_size}, ensure_ascii=False), flush=True)
