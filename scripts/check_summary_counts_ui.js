'use strict';
const fs=require('fs'),vm=require('vm'),assert=require('assert/strict');const root=process.argv[2]||'.',snapshot=process.argv.includes('--snapshot');
const html=fs.readFileSync(root+'/src/Node.Host/wwwroot/index.html','utf8');
class Element{constructor(){this.style={};this.value='';this.textContent='';}addEventListener(){}setAttribute(){}replaceChildren(){}}
const nodes=new Map([...html.matchAll(/id="([^"]+)"/g)].map(m=>[m[1],new Element()]));let network=0;
const context={document:{getElementById:id=>nodes.get(id)},window:{},URLSearchParams,location:{hash:'',pathname:'/',search:''},history:{replaceState(){}},sessionStorage:{getItem(){return null},removeItem(){},setItem(){}},setInterval(){},fetch(){network++;throw Error('Unexpected network')}};
vm.createContext(context);vm.runInContext(html.match(/<script>([\s\S]*?)<\/script>/)[1],context);
const view={validationStarted:true,state:'Running',rowsRead:427680,rowsFinished:427354,rowsCommitted:327680,totalRows:0,rowsPerSecond:695.2,counts:{Locked:360450,NotExists:66750,Other:41}};
context.window.nodeConsole.showFileSummary(view);const ids=['statTotal','statCompleted','statRemaining','statRate','statExitFail','statCancelled','statExtra2'];const values=ids.map(id=>nodes.get(id).textContent);
if(!snapshot){assert.deepEqual(values,['42.77万+','42.74万','326+','695.2','36.05万','6.68万','41']);assert.equal(nodes.get('statTotal').title,'427,680 条');for(const [n,s] of [[9999,'9,999'],[10000,'1万'],[10001,'1万'],[10500,'1.05万'],[100000000,'1亿'],[123456789,'1.23亿']])assert.equal(vm.runInContext('('+html.match(/function formatDashboardCount[^\n]+/)[0]+')',context)(n),s);assert.equal(view.rowsRead,427680);}
assert.equal(network,0);console.log(JSON.stringify({values,network,storedRowsRead:view.rowsRead}));
