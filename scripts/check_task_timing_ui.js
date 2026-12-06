'use strict';
const fs=require('fs'),vm=require('vm'),assert=require('assert/strict');
const root=process.argv[2],baseline=process.argv.includes('--baseline');
const html=fs.readFileSync(root+'/src/Node.Host/wwwroot/index.html','utf8');
const present=['taskElapsed','taskRemaining','taskRefreshAge'].every(id=>html.includes('id="'+id+'"'));
if(baseline){assert.equal(present,false);console.log(JSON.stringify({timeFieldsPresent:false,expected:'baseline missing time fields',externalRequests:0}));process.exit(0);}
assert(present);
class Element{constructor(){this.classList={toggle(){}};this.style={};this.value='';this.textContent='';this.title='';}addEventListener(){}setAttribute(){}replaceChildren(){}}
const nodes=new Map([...html.matchAll(/id="([^"]+)"/g)].map(m=>[m[1],new Element()]));let network=0,now=Date.parse('2026-12-06T11:30:00Z');const timers=[];
class Clock extends Date{static now(){return now;}}
const context={Date:Clock,document:{getElementById:id=>nodes.get(id)},window:{},URLSearchParams,location:{hash:'',pathname:'/',search:''},history:{replaceState(){}},sessionStorage:{getItem(){return null},removeItem(){},setItem(){}},setInterval(f){timers.push(f);},fetch(){network++;throw Error('Unexpected network')}};
vm.createContext(context);vm.runInContext(html.match(/<script>([\s\S]*?)<\/script>/)[1],context);
const show=context.window.nodeConsole.showFileSummary,tick=()=>context.window.nodeConsole.refreshTaskTiming();
const view={id:'fixture',validationStarted:true,state:'Running',elapsedMs:65000,totalRows:1000,rowsRead:1000,rowsFinished:400,rowsCommitted:300,rowsPerSecond:10,counts:{}};
show(view);assert.match(nodes.get('taskElapsed').textContent,/00:01:05/);assert.equal(nodes.get('hourlyRateCaption').textContent,'3.6万条/小时 · 预计剩余 00:01:00');assert.doesNotMatch(nodes.get('hourlyRateCaption').textContent,/累计平均|折算|每小时处理量/);assert.match(nodes.get('taskRemaining').textContent,/00:01:00/);
now+=6000;tick();assert.match(nodes.get('taskElapsed').textContent,/00:01:11/);assert.match(nodes.get('taskRemaining').textContent,/00:01:00/);assert.match(nodes.get('taskRefreshAge').textContent,/6.*秒/); // ETA does not pretend unobserved work completed
show({...view,elapsedMs:66000});assert.match(nodes.get('taskElapsed').textContent,/00:01:11/); // stale backend clock cannot rewind a live clock
show({...view,totalRows:0});assert.match(nodes.get('taskRemaining').textContent,/总数统计中/);
show({...view,paused:true});assert.match(nodes.get('taskRemaining').textContent,/暂停/);
show({...view,stopping:true});assert.match(nodes.get('taskRemaining').textContent,/收尾/);
show({...view,rowsFinished:1000});assert.match(nodes.get('taskRemaining').textContent,/入库/);
show({...view,state:'Completed',elapsedMs:70000,rowsCommitted:1000});now+=3000;tick();assert.match(nodes.get('taskElapsed').textContent,/00:01:10/);assert.match(nodes.get('taskRemaining').textContent,/已完成/);
show({...view,id:'second',elapsedMs:1000});assert.match(nodes.get('taskElapsed').textContent,/00:00:01/);
show(null);assert.match(nodes.get('taskElapsed').textContent,/—/);assert.match(nodes.get('taskRemaining').textContent,/未开始/);
assert(html.includes('hostDetails'));assert(!/textContent='Host PID/.test(html));assert.equal(network,0);
console.log(JSON.stringify({cases:11,compactHourlyAndRemaining:true,elapsed:true,remaining:true,unknownTotal:true,staleSnapshot:true,terminalFrozen:true,headerDetailsCollapsed:true,externalRequests:network}));
