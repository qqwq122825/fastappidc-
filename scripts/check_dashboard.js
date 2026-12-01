// Full HTML control-flow regression with a minimal DOM, no external libraries or network.
const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict');
const source=fs.readFileSync(process.argv[2],'utf8');
if(source.includes('id="dataTaskRoot"')){require('./check_data_task_ui.js');return;}
if(!source.includes('id="dashboardSummary"')){console.log(JSON.stringify({dashboard:false}));process.exit(2);}
class Element{
 constructor(tag='div'){this.tag=tag;this.children=[];this.style={};this.value='';this.textContent='';this.className='';this.listeners={};this.disabled=false;}
 append(...items){this.children.push(...items);} replaceChildren(...items){this.children=items;}
 setAttribute(key,value){this[key]=String(value);} addEventListener(event,fn){(this.listeners[event]??=[]).push(fn);}
 click(){for(const fn of this.listeners.click??[])fn({preventDefault(){}});}
}
const elements=new Map();for(const match of source.matchAll(/id="([^"]+)"/g))elements.set(match[1],new Element());
const get=id=>{assert(elements.has(id),'missing DOM id: '+id);return elements.get(id);};
get('concurrency').value='20';get('retryCount').value='0';get('timeoutSeconds').value='15';get('proxyKind').value='2';get('resultFilter').value='all';
let script=source.match(/<script>([\s\S]*?)<\/script>/)[1];
script=script.replace('const fragment=new URLSearchParams(',"globalThis.dashboardTest={currentSettings,loadSettings,dashboardValues,renderSnapshot,filteredRows,buildResultsCsv,csvCell,rows,resetRun};const fragment=new URLSearchParams(");
let unexpectedFetch=0;
const sandbox={document:{getElementById:get,createElement:tag=>new Element(tag),hidden:false},URL,URLSearchParams,Blob,
 location:{hostname:'127.0.0.1',hash:'',pathname:'/',search:''},history:{replaceState(){}},
 sessionStorage:{getItem(){return null;},setItem(){},removeItem(){}},setTimeout(){return 0;},clearTimeout(){},
 window:{confirm(){throw Error('Unexpected confirmation');}},fetch(){unexpectedFetch++;throw Error('Unexpected network call');}};
vm.createContext(sandbox);vm.runInContext(script,sandbox,{timeout:5000});const ui=sandbox.dashboardTest;
get('retryCount').value='2';get('timeoutSeconds').value='7';const form=ui.currentSettings(false);assert.equal(form.retryCount,2);assert.equal(form.timeoutSeconds,7);
const fixture={runId:'dashboard-fixture',total:8,elapsedMs:2000,concurrency:8,pending:3,inFlight:0,peakInFlight:8,state:'Running',proxyNodes:[],logs:[],results:[
 {index:1,proxyKind:2,proxyAddress:'192.0.2.1:8001',outcome:'Success',statusCode:200,exitIp:'203.0.113.1',elapsedMs:100},
 {index:2,proxyKind:2,proxyAddress:'192.0.2.1:8002',outcome:'ExitIpFailed',statusCode:200,exitIp:'',exitIpError:'出口请求超时',elapsedMs:200},
 {index:3,proxyKind:2,proxyAddress:'192.0.2.1:8003',outcome:'GoogleFailed',error:'ConnectionError'},
 {index:4,proxyKind:2,proxyAddress:'192.0.2.1:8004',outcome:'Cancelled'},
 {index:5,proxyKind:2,proxyAddress:'192.0.2.1:8005',outcome:'EnvironmentLimited',statusCode:200} ]};
ui.renderSnapshot(fixture);const metrics=JSON.parse(JSON.stringify(ui.dashboardValues(fixture)));
assert.deepEqual(metrics,{total:8,completed:5,remaining:3,rate:2.5,googleOk:2,googleFail:2,exitOk:1,exitFail:1,timeout:1,cancelled:1,percent:62.5});
assert.equal(get('statGoogleOk').textContent,'2');assert.equal(get('progressFill').style.width,'62.5%');
get('resultFilter').value='exit-failed';assert.equal(ui.filteredRows().length,1);
const selectedCsv=ui.buildResultsCsv(ui.filteredRows());assert(selectedCsv.includes('8002'));assert(!selectedCsv.includes('8001'));
assert.equal(ui.csvCell('=formula'), '"\'=formula"');assert.equal(ui.csvCell('a,"b"'),'"a,""b"""');
const many={...fixture,runId:'dashboard-205',total:205,elapsedMs:10000,state:'Completed',pending:0,results:Array.from({length:205},(_,i)=>({index:i+1,proxyKind:2,proxyAddress:`192.0.2.1:${10000+i}`,outcome:'Success',statusCode:200,exitIp:`203.0.113.${i+1}`,elapsedMs:123,error:'',exitIpError:''}))};
get('resultFilter').value='all';ui.renderSnapshot(many);assert.equal(ui.rows.size,205);assert.equal(get('nodeTableBody').children.length,100);
get('nextPage').click();assert.equal(get('nodeTableBody').children.length,100);get('nextPage').click();assert.equal(get('nodeTableBody').children.length,5);
assert.equal(get('pageInfo').textContent,'第 3 / 3 页');assert.equal(ui.buildResultsCsv(ui.filteredRows()).split(/\r?\n/).length,206);
get('searchResults').value='203.0.113.42';assert.equal(ui.filteredRows().length,1);get('searchResults').listeners.input[0]();assert.equal(get('nodeTableBody').children.length,1);
assert.equal(unexpectedFetch,0);console.log(JSON.stringify({dashboard:true,settings:{concurrency:form.concurrency,retryCount:form.retryCount,timeoutSeconds:form.timeoutSeconds},metrics,rendered_all_rows:ui.rows.size,page_size:100,last_page_rows:5,export_rows:205,search_rows:1,network_calls:unexpectedFetch}));
