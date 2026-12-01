const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict');
const source=fs.readFileSync(process.argv[2],'utf8');
class Element{constructor(){this.value='';this.textContent='';this.style={};this.listeners={};this.hidden=false;this.children=[];}addEventListener(k,f){(this.listeners[k]??=[]).push(f);}replaceChildren(...x){this.children=x;}append(...x){this.children.push(...x);}setAttribute(k,v){this[k]=v;}}
const elements=new Map();for(const m of source.matchAll(/id="([^"]+)"/g))elements.set(m[1],new Element());const get=id=>{assert(elements.has(id),'missing '+id);return elements.get(id);};get('concurrency').value='2000';get('retryCount').value='0';get('timeoutSeconds').value='15';
let calls=0;const sandbox={document:{getElementById:get,createElement:()=>new Element()},window:{},URL,URLSearchParams,AbortController,location:{hash:'',pathname:'/',search:''},history:{replaceState(){}},sessionStorage:{getItem(){return null;},removeItem(){},setItem(){}},setTimeout(){},clearTimeout(){},fetch(){calls++;throw new Error('unexpected');}};
vm.createContext(sandbox);vm.runInContext(source.match(/<script>([\s\S]*?)<\/script>/)[1],sandbox);const ui=sandbox.window.nodeConsole;
const scan={totalRows:100,rowsCommitted:50,state:'Running',currentRowsPerSecond:99999,rowsPerSecond:40,validationStarted:false,counts:{}};ui.showFileSummary(scan);const parseRunning=get('statRate').textContent;ui.showFileSummary({...scan,state:'Completed'});const parseReady=get('statRate').textContent;ui.showFileSummary({...scan,validationStarted:true,currentRowsPerSecond:42.5});const validating=get('statRate').textContent;
const result={data_only:!source.includes('id="resultView"'),hidden_delay:!source.includes('id="mockDelay"'),default_concurrency:Number(ui.currentSettings().concurrency),parse_running_speed:parseRunning,parse_ready_speed:parseReady,validating_speed:validating,network_calls:calls};
const remaining=[];
for(const view of [null,scan,{...scan,state:'Completed'}, {...scan,validationStarted:true}, {...scan,validationStarted:true,state:'Completed',rowsCommitted:100},scan]){
 ui.showFileSummary(view);remaining.push({visible:get('metricCard2').style.visibility!=='hidden',value:get('statRemaining').textContent});
}
const alwaysRemaining=source.includes('data-remaining-placeholder="true"');result.remainingAlwaysVisible=alwaysRemaining;
result.remaining_phases=remaining;
result.remaining_gate=remaining.map(x=>x.visible).join(',')===(alwaysRemaining?'true,true,true,true,true,true':'false,false,false,true,true,false')&&remaining[3].value==='50'&&remaining[4].value==='0';
ui.showFileSummary({mode:'PreflightOnly_NoBusinessValidation',state:'Ready',totalRows:0,rowsRead:0,rowsCommitted:0,preflightRows:100,validationStarted:false,counts:{}});
result.preflight={total:get('statTotal').textContent,sampled:get('statCompleted').textContent,sampled_label:get('metricTitle1').textContent,remaining_visible:get('metricCard2').style.visibility!=='hidden',speed:get('statRate').textContent};
ui.showFileSummary({...scan,totalRows:0,validationStarted:true});result.unknown_remaining=get('statRemaining').textContent;
if(process.argv.includes('--require-remaining-gate')){assert.deepEqual(result.preflight,{total:'0',sampled:'0',sampled_label:'完成',remaining_visible:alwaysRemaining,speed:'—'});assert.equal(result.unknown_remaining,'0');}
if(process.argv.includes('--require-remaining-gate'))assert(result.remaining_gate,JSON.stringify(remaining));
ui.showFileSummary({...scan,validationStarted:true,rowsRead:80,rowsCommitted:30});result.dynamic_counts=[get('statTotal').textContent,get('statCompleted').textContent,get('statRemaining').textContent];if(source.includes('view?.rowsRead'))assert.deepEqual(result.dynamic_counts,['80','30','50']);
ui.showFileSummary({...scan,validationStarted:true,rowsRead:100,rowsCommitted:35});if(source.includes('view?.rowsRead'))assert.deepEqual([get('statTotal').textContent,get('statCompleted').textContent,get('statRemaining').textContent],['100','35','65']);
assert(result.data_only&&result.hidden_delay&&result.default_concurrency===2000);assert.equal(parseRunning,'—');assert.equal(parseReady,'—');assert.equal(validating,source.includes('data-speed-average="lifetime"')?'40.0':'42.5');assert.equal(calls,0);console.log(JSON.stringify(result));
