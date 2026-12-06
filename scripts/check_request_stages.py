from pathlib import Path
import json,subprocess,sys
exe=Path(sys.argv[1]).resolve()
p=subprocess.run([str(exe),'--data-task-contract'],capture_output=True,text=True,encoding='utf-8',timeout=30);assert p.returncode==0,(p.stdout,p.stderr)
version=json.loads(p.stdout).get('stageTimeoutContractVersion',0)
if version!=1:print(json.dumps({'stageTimeoutContractVersion':version,'scope':'legacy contract absent'}));sys.exit(2)
p=subprocess.run([str(exe),'--request-stage-contract'],capture_output=True,text=True,encoding='utf-8',timeout=30);assert p.returncode==0,(p.stdout,p.stderr)
v=json.loads(p.stdout);assert v['totalMayExceedBudget'] and v['timedOutStage']=='验证/第二步' and v['parentCancellationIsNotTimeout'] and v['externalRequests']==0
print(json.dumps(v,ensure_ascii=False))
