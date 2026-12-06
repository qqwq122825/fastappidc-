const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict');
const source=fs.readFileSync(process.argv[2],'utf8');
class Element{constructor(){this.classList={toggle(){}};this.value='';this.textContent='';this.style={};this.listeners={};}addEventListener(k,f){(this.listeners[k]??=[]).push(f);}setAttribute(k,v){this[k]=v;}replaceChildren(){} }
const elements=new Map();for(const m of source.matchAll(/id="([^"]+)"/g))elements.set(m[1],new Element());const get=id=>{assert(elements.has(id),id);return elements.get(id);};
let network=0;const sandbox={document:{getElementById:get},window:{},URLSearchParams,location:{hash:'',pathname:'/',search:''},history:{replaceState(){}},sessionStorage:{getItem(){return null;},removeItem(){},setItem(){}},setInterval(){},fetch(){network++;throw new Error('unexpected network');}};
vm.createContext(sandbox);vm.runInContext(source.match(/<script>([\s\S]*?)<\/script>/)[1],sandbox);
const base={validationStarted:true,rowsRead:300,rowsCommitted:100,elapsedMs:2500,rowsPerSecond:40,currentRowsPerSecond:42.5,state:'Running',counts:{}};
const views=[null,{...base,validationStarted:false},base,{...base,rowsCommitted:250,elapsedMs:5000,rowsPerSecond:50,currentRowsPerSecond:999},{...base,rowsCommitted:250,elapsedMs:5000,rowsPerSecond:50,currentRowsPerSecond:0,state:'Cancelled'},{...base,rowsCommitted:111,elapsedMs:2000,rowsPerSecond:55.5,currentRowsPerSecond:0,state:'Completed'}];
const hourly=[];const values=views.map(view=>{sandbox.window.nodeConsole.showFileSummary(view);hourly.push(elements.get('hourlyRateCaption')?.textContent??'(missing)');return get('statRate').textContent;});
const expected=['—','—','40.0','50.0','50.0','55.5'];const average=source.includes('data-speed-average="lifetime"');
assert.equal(network,0);if(average)assert.deepEqual(values,expected);
assert.deepEqual(hourly,['每小时处理量：—','每小时处理量：—','每小时处理量（按累计平均折算）：144,000 条/小时','每小时处理量（按累计平均折算）：180,000 条/小时','每小时处理量（按累计平均折算）：180,000 条/小时','每小时处理量（按累计平均折算）：199,800 条/小时']);
assert(source.includes('#dashboardSummary{grid-template-columns:repeat(6,minmax(0,1fr))'));
assert(source.indexOf('id="metricCard7"')<source.indexOf('id="metricCard6"'));
assert.equal(get('srpBackendBadge').textContent,'SRP —');
assert(source.indexOf('id="hourlyRateCaption"')>source.indexOf('id="speedCaption"'));
console.log(JSON.stringify({average_speed_contract:average,values,expected,hourly,network_calls:network,scope:'Actual served HTML inline renderer executed against fixed snapshots; no network'}));process.exitCode=average?0:2;
