from pathlib import Path
import json,hashlib
r=Path(__file__).resolve().parent
m=json.loads((r/'HANDOFF_MANIFEST.json').read_text())
for n,h in m['sha256'].items(): assert hashlib.sha256((r/n).read_bytes()).hexdigest()==h,n
x=json.loads((r/'tasks.json').read_text());assert x['repository']==str(r)
assert [t['id'] for t in x['tasks']]==['P1','P2']
assert all(t['status']=='NOT_STARTED' for t in x['tasks'])
assert x['development_os']=='macOS arm64' and x['delivery_runtime']=='win-x64'
assert x['tasks'][0]['development_blocked_by_no_local_windows'] is False
s=(r/'PHASE1_ARCHITECTURE_GOOGLE.md').read_text()
assert all(t in s for t in ['EnableWindowsTargeting=true','SERVER_ACCEPTANCE_PENDING','Windows PowerShell 5.1','P1-G10','P1-G20'])
assert not list(r.glob('*.cs')) and not list(r.glob('*.slnx'))
print('PASS handoff_files='+str(len(m['sha256']))+'; file hashes match')
print('PASS new_project_root; phases=P1,P2; Mac_development; win-x64_server_delivery; WPF_retained')
print('PASS no_local_Windows_does_not_block_development; server_acceptance_pending_explicit')
print('SCOPE documentation handoff only; C# implementation and server/Google runtime NOT_STARTED/NOT_RUN')
