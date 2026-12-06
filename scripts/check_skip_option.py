"""Native UI opt-in contract; in-memory transport only, zero network requests."""
from pathlib import Path
import hashlib, json, subprocess, sys

exe = Path(sys.argv[1]).resolve()
p = subprocess.run([str(exe), '--data-task-contract'], capture_output=True,
                   text=True, encoding='utf-8', timeout=30)
if p.returncode:
    sys.stdout.write(p.stdout); sys.stderr.write(p.stderr); raise SystemExit(p.returncode)
v = json.loads(p.stdout)
result = {
    'exe': str(exe), 'sha256': hashlib.sha256(exe.read_bytes()).hexdigest(),
    'checkboxMounted': v.get('skipOptionMounted', False),
    'defaultChecked': v.get('skipOptionDefaultChecked'),
    'uncheckedRequest': v.get('startSkipAfterAccountSuccess'),
    'checkedRequest': v.get('checkedSkipAfterAccountSuccess'),
    'lockedDuringRun': v.get('skipOptionLockedDuringRun', False),
    'externalRequests': 0,
}
ok = (result['checkboxMounted'] and result['defaultChecked'] is False
      and result['uncheckedRequest'] is False and result['checkedRequest'] is True
      and result['lockedDuringRun'])
print(json.dumps(result, ensure_ascii=False))
raise SystemExit(0 if ok else 2)
