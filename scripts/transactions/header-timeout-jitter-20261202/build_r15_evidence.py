from __future__ import annotations
from pathlib import Path
import hashlib, json, subprocess

root=Path(__file__).resolve().parents[3]
role=Path(__file__).resolve().parent
baseline="7637fa4398f7d8bc42845069967f3aa5f5997582"
modified="d93fe72"

def sha(path:Path)->str:
    return hashlib.sha256(path.read_bytes()).hexdigest()

def run(*args:str)->str:
    return subprocess.check_output(args,cwd=root,text=True,encoding="utf-8").strip()

changed=run("git","diff","--name-only",baseline,modified,"--",".").splitlines()
sources=[]
for name in changed:
    path=root/name
    sources.append({"path":name,"sha256":sha(path),"bytes":path.stat().st_size})

exe=root/"dist/NodeController.device-pool.exe"
patch=role/"DIFF_FILE.patch.gz"
rollback=role/"ROLLBACK.sh"
verification=role/"VERIFICATION.txt"
manifest=role/"MODIFIED_FILE.manifest.json"
probe=role/"PROBE.ps1"

marker="\n===== 20261203 WORKER SESSION R15 =====\n"
old=verification.read_text(encoding="utf-8",errors="replace")
if marker in old:
    old=old.split(marker,1)[0]

def log(name:str)->str:
    return (root/"artifacts/transaction"/name).read_text(encoding="utf-8",errors="replace").rstrip()

section=marker+f"""OBJECTIVE
按顺序实现：worker级HTTP/SOCKS/TLS复用；设备默认100次/公共头15次/冷却0；每入口6账号健康轮换；TCP/SOCKS连接建立最多10秒且每阶段预算保持配置值；实时阶段计数。

TARGET
{root}
BASELINE_COMMIT={baseline}
BASELINE_TREE=443be83697cdb34783255dacdcee0cbd03d83da2
MODIFIED_COMMIT={run('git','rev-parse',modified)}
MODIFIED_TREE={run('git','show','-s','--format=%T',modified)}

CHANGED_BRANCHES_FIELDS
IAccountVerifierSessionFactory/CreateSession -> DataFileWorkspace.Worker worker-local verifier session -> AppleGsaVerifier.Session cached HttpClient per route.
FileSimulationRequest.DeviceMaxUses=100; DeviceCooldownSeconds=0; PublicHeaderReuse=15.
FileSimulationRequest.ProxyMaxUses=6 -> Worker EntryUseLimit healthy rotation (evict=false).
AppleHttp.MaximumConnectTimeout=10s; SOCKS TCP ConnectAsync uses min(10, configured); RequestStageRunner.Timeout unchanged.
RequestStageRunner.ActivityChanged -> DataFileView.ActiveStages -> native/web current-stage display.

BASELINE_BEHAVIOR_COMMAND
powershell -File PROBE.ps1 -Repository D:\\c#gsa-r15-rollback
BASELINE_STDOUT
SESSION=False DEVICE=15 COOLDOWN=3 HEADER=15 PROXY_USES= CONNECT_CAP= LIVE_STAGES=False
BASELINE_STDERR
<empty>
BASELINE_EXIT=0

MODIFIED_BEHAVIOR_COMMAND
powershell -File PROBE.ps1 -Repository D:\\c#gsa
MODIFIED_STDOUT
SESSION=True DEVICE=100 COOLDOWN=0 HEADER=15 PROXY_USES=6 CONNECT_CAP=10 LIVE_STAGES=True
MODIFIED_STDERR
<empty>
MODIFIED_EXIT=0

ROLLBACK_BEHAVIOR_COMMAND
ROLLBACK.sh D:/c#gsa-r15-rollback ; powershell -File PROBE.ps1 -Repository D:\\c#gsa-r15-rollback
ROLLBACK_STDOUT
ROLLBACK_OK /d/c#gsa-r15-rollback
SESSION=False DEVICE=15 COOLDOWN=3 HEADER=15 PROXY_USES= CONNECT_CAP= LIVE_STAGES=False
ROLLBACK_TREE=443be83697cdb34783255dacdcee0cbd03d83da2
ROLLBACK_STDERR
<empty except Git CRLF normalization warnings>
ROLLBACK_EXIT=0

REAPPLY_STDOUT
REAPPLIED_TREE={run('git','show','-s','--format=%T',modified)}
SESSION=True DEVICE=100 COOLDOWN=0 HEADER=15 PROXY_USES=6 CONNECT_CAP=10 LIVE_STAGES=True
REAPPLY_EXIT=0

BUILD_LITERAL_OUTPUT
{log('current-build.txt')}

BASELINE_TEST_COMMAND
dotnet run --project tests/Node.Tests/Node.Tests.csproj -c Release
BASELINE_TEST_LITERAL_OUTPUT
{log('baseline-tests.txt')}

MODIFIED_TEST_COMMAND
dotnet run --project tests/Node.Tests/Node.Tests.csproj -c Release --no-build
MODIFIED_TEST_LITERAL_OUTPUT
{log('modified-tests.txt')}

ROLLBACK_TEST_COMMAND
dotnet run --project tests/Node.Tests/Node.Tests.csproj -c Release
ROLLBACK_TEST_LITERAL_OUTPUT
{log('rollback-tests.txt')}

PACKAGE_AND_STANDALONE_LITERAL_OUTPUT
{log('r15-smoke.txt')}
PACKAGE_SOURCE={root/'artifacts/worker-session-r15-win-x64-20261203/NodeController.exe'}
PACKAGE_INSTALLED={exe}
PACKAGE_SHA256={sha(exe)}
PACKAGE_BYTES={exe.stat().st_size}
PACKAGE_BUILD_ID=20261203-worker-session-r15
PACKAGE_STANDALONE_SMOKE=PASS

CORRECTED_ERRORS_RETAINED
1. BASELINE source record initially used unquoted HEAD^{{tree}} in PowerShell; git exit128 ambiguous argument. Corrected by quoting 'HEAD^{{tree}}'; baseline tree recorded.
2. First test run after live counters: 149/151, exit1. Causes: old cooldown test relied on prior default3; live fixture reused the same device ID and serialized workers. Corrected with explicit3-second test input and unique fixture device IDs; rerun 151/151 exit0.
3. First rollback invocation resolved Windows WSL bash and did not apply the patch. Corrected to C:\\Program Files\\Git\\bin\\bash.exe; ROLLBACK_OK observed.
4. Forward reapply without whitespace flags failed on CRLF working-copy context, git apply exit1. Corrected with the same --ignore-space-change --ignore-whitespace policy as rollback; reapplied tree exactly matched modified tree.
"""
verification.write_text(old+section,encoding="utf-8",newline="\n")

previous=json.loads(manifest.read_text(encoding="utf-8"))
revision={
  "date":"2026-12-03","buildId":"20261203-worker-session-r15",
  "baselineCommit":baseline,"baselineTree":"443be83697cdb34783255dacdcee0cbd03d83da2",
  "modifiedCommit":run("git","rev-parse",modified),"modifiedTree":run("git","show","-s","--format=%T",modified),
  "mechanism":"Worker-scoped reusable Apple HTTP transport; defaults 100/15/0; healthy SOCKS route rotation every6 accounts; 10s connect ceiling; live request-stage counters.",
  "changedBranch":"IAccountVerifierSessionFactory; FileSimulationRequest DeviceMaxUses/DeviceCooldownSeconds/ProxyMaxUses; AppleHttp.ConnectTimeout; RequestStageRunner.ActivityChanged/DataFileView.ActiveStages",
  "acceptance":{"baseline":"SESSION=False DEVICE=15 COOLDOWN=3 HEADER=15 PROXY_USES= CONNECT_CAP= LIVE_STAGES=False; 148/148",
                "modified":"SESSION=True DEVICE=100 COOLDOWN=0 HEADER=15 PROXY_USES=6 CONNECT_CAP=10 LIVE_STAGES=True; 151/151",
                "rollback":"baseline behavior restored; tree exact; 148/148","reapplied":"modified tree exact","package":"PASS","standaloneSmoke":"PASS"},
  "package":{"path":str(exe),"sha256":sha(exe),"bytes":exe.stat().st_size},
  "sourceFiles":sources
}
previous.setdefault("supplementalRevisions",[])
previous["supplementalRevisions"]=[r for r in previous["supplementalRevisions"] if r.get("buildId")!=revision["buildId"]]+[revision]
previous["latestRevision"]=revision["buildId"]
previous["artifacts"]=[
 {"role":"MODIFIED_FILE","path":str(manifest),"sha256":None,"bytes":None},
 {"role":"DIFF_FILE","path":str(patch),"sha256":sha(patch),"bytes":patch.stat().st_size},
 {"role":"VERIFICATION","path":str(verification),"sha256":sha(verification),"bytes":verification.stat().st_size},
 {"role":"ROLLBACK","path":str(rollback),"sha256":sha(rollback),"bytes":rollback.stat().st_size},
]
previous["supplementalProbe"]={"path":str(probe),"sha256":sha(probe),"bytes":probe.stat().st_size}
manifest.write_text(json.dumps(previous,ensure_ascii=False,indent=2)+"\n",encoding="utf-8",newline="\n")
print(manifest)
print(verification)
