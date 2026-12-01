"""Native contract: always-on hidden SOCKS5 and one first batch shared by async slots."""
from pathlib import Path
import json,subprocess,sys
root=Path(__file__).resolve().parent.parent;exe=Path(sys.argv[1]).resolve();source=Path(sys.argv[2]).resolve();assert source.is_file()
p=subprocess.run([str(exe),'--data-task-contract'],capture_output=True,text=True,encoding='utf-8',timeout=30);assert p.returncode==0,(p.stdout,p.stderr);native=json.loads(p.stdout)
present=native.get('proxyPoolContractVersion')==1
result={'ip_pool_contract':present,'native_switch_mounted':native.get('proxySwitchMounted','historical visible checkbox'),'native_proxy_enabled':native['startUseProxy'],'allocation':native.get('slotAllocation'),'external_requests':0}
if present:
 assert native['proxySwitchMounted']==False and native['startUseProxy']==True
 plan=native['slotAllocation'];assert plan=={'concurrency':2000,'nodes':1000,'activeNodes':1000,'minimum':2,'maximum':2,'totalSlots':2000,'nodeSlots':[2]*1000}
 result['allocation']={k:v for k,v in plan.items() if k!='nodeSlots'}
 # Existing actual HTTP-provider/SOCKS5 fixture proves one API request and 8 concurrent
 # jobs through one entry; independent unit test proves per-entry slot ceilings + disk mapping.
 flow=subprocess.run([sys.executable,str(root/'scripts/check_start_flow.py'),str(exe),str(source)],capture_output=True,text=True,encoding='utf-8',timeout=45);assert flow.returncode==0,(flow.stdout,flow.stderr);flow=json.loads(flow.stdout)
 assert (len(flow['provider_calls'])>=1 if native.get('ttlDebugHistoryContractVersion')==1 else len(flow['provider_calls'])==1) and flow['socks5_greetings']==8 and flow['peak']==8
 result['first_batch_live_flow']=flow
print(json.dumps(result,ensure_ascii=False,sort_keys=True));sys.exit(0 if present else 2)
