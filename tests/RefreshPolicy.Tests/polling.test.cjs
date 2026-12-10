// Actual full file-io.js + actual index api/summary/timing, inert DOM/fetch and deterministic timers.
// --observe returns matching old/new behavior without requiring the fix; --real uses >=30s wall time.
const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict'),path=require('node:path');
const root=process.argv.find(x=>x.startsWith('--source='))?.slice(9)||path.resolve(__dirname,'../..');
const web=path.join(root,'samples/OfflineTaskUi'),js=fs.readFileSync(path.join(web,'file-io.js'),'utf8'),html=fs.readFileSync(path.join(web,'index.html'),'utf8');
const flush=()=>new Promise(resolve=>setImmediate(resolve));
class Clock{
 constructor(){this.now=100000;this.id=0;this.jobs=new Map();}
 timeout(fn,ms){const id=++this.id;this.jobs.set(id,{fn,due:this.now+ms,interval:0});return id;}
 interval(fn,ms){const id=this.timeout(fn,ms);this.jobs.get(id).interval=ms;return id;}
 async advance(ms){const target=this.now+ms;let loops=0;while(true){const next=[...this.jobs].filter(([,j])=>j.due<=target).sort((a,b)=>a[1].due-b[1].due||a[0]-b[0])[0];if(!next)break;if(++loops>100000)throw Error('timer spin');const[id,j]=next;this.now=j.due;if(j.interval)j.due+=j.interval;else this.jobs.delete(id);j.fn();await flush();}this.now=target;await flush();}
}
class Element{
 constructor(){this.events={};this.children=[];this.value='';this.textContent='';this.style={};this.dataset={};this.classList={toggle(){}};this.open=false;}
 addEventListener(k,f){(this.events[k]??=[]).push(f);} dispatch(k){for(const f of this.events[k]||[])f({key:'Enter',preventDefault(){}});}click(){this.dispatch('click');}
 replaceChildren(...x){this.children=x;}append(x){this.children.push(x);}setAttribute(k,v){this[k]=v;}close(){this.open=false;}showModal(){this.open=true;}
}
function fixture(options={}){
 const clock=new Clock(),els=new Map(),$=id=>{if(!els.has(id))els.set(id,new Element());return els.get(id)};
 const state={epoch:1,loggedIn:true,rowsDelay:options.rowsDelay||0,statusDelay:options.statusDelay||0,viewState:options.viewState||'Running',hangStatus:0,bodyHangStatus:0,taskId:'fixture',count:0,renders:[],requests:[],activeStatus:0,activeRows:0,peakStatus:0,peakRows:0,aborted:0,late:[],unknown:[],selected:false};
 const initial={id:'fixture',name:'local',state:'Running',validationStarted:true,rowsCommitted:1,rowsFinished:2,rowsRead:1000,totalRows:1000,totalBytes:1,bytesRead:1,cpuAveragePercent:0,workingSetBytes:0,resultIndexBytes:0,counts:{},rowsPerSecond:17,elapsedMs:1000};
 const c={console,AbortController,TextEncoder,TextDecoder,URL,URLSearchParams,Date:class extends Date{constructor(...a){super(...(a.length?a:[clock.now]))}static now(){return clock.now}},setTimeout:(f,m)=>clock.timeout(f,m),clearTimeout:id=>clock.jobs.delete(id),setInterval:(f,m)=>clock.interval(f,m),document:{getElementById:$,createElement:()=>new Element()},sessionStorage:{removeItem(){},getItem(){return null},setItem(){}},btoa:x=>Buffer.from(x,'binary').toString('base64')};
 c.fetch=(url,o={})=>{
  const isStatus=url==='/files/current',isRows=/^\/files\/[^/]+\/rows\?/.test(url);if(!isStatus&&!isRows){state.unknown.push(url);return Promise.resolve({ok:true,text:async()=>JSON.stringify({...initial,id:state.selected?'replacement':state.taskId,state:'Ready',validationStarted:false}),json:async()=>initial});}
  const entry={url,method:o.method||'GET',sentAt:clock.now,aborted:false};state.requests.push(entry);
  if(isStatus){state.activeStatus++;state.peakStatus=Math.max(state.peakStatus,state.activeStatus);}else{state.activeRows++;state.peakRows=Math.max(state.peakRows,state.activeRows);}
  let done=false;const finish=()=>{if(done)return;done=true;if(isStatus)state.activeStatus--;else state.activeRows--;};
  const value=isStatus?{...initial,id:state.taskId,state:state.viewState,validationStarted:state.viewState==='Running',rowsCommitted:state.frozenCommitted??++state.count,previewContentVersion:state.contentVersion||0,rowsFinished:state.count+1}: {preview:true,rows:state.previewRows??[{lineNumber:1,account:'LOCAL_PREVIEW',status:'Other'}],total:state.previewRows?.length??1,queryMs:0};
  return new Promise((resolve,reject)=>{
   const complete=()=>{if(done)return;entry.receivedAt=clock.now;
    if(isStatus&&state.bodyHangStatus>0){state.bodyHangStatus--;o.signal?.removeEventListener('abort',abort);resolve({ok:true,text:()=>new Promise((res,rej)=>{const abort=()=>{entry.aborted=true;state.aborted++;finish();rej(Error('body abort'))};o.signal?.addEventListener('abort',abort,{once:true});state.late.push(()=>{finish();res(JSON.stringify(value))});})});return;}
    finish();resolve({ok:true,text:async()=>JSON.stringify(value)});
   };
   const abort=()=>{if(done)return;entry.aborted=true;state.aborted++;finish();reject(Error('fixture abort'));};o.signal?.addEventListener('abort',abort,{once:true});state.late.push(()=>{finish();reject(Error('fixture cleanup'))});
   if(isStatus&&state.hangStatus>0){state.hangStatus--;return;}
   if(isStatus&&state.statusDelay>0){clock.timeout(complete,state.statusDelay);return;}
   if(isRows&&state.rowsDelay>0){clock.timeout(complete,state.rowsDelay);return;}
   complete();
  });
 };
 vm.createContext(c);
 const apiLine=html.split('\n').find(l=>l.startsWith('async function api('));
 const format=html.slice(html.indexOf('function formatDashboardCount('),html.indexOf('let taskClock='));
 const timing=html.slice(html.indexOf('function formatTaskDuration('),html.indexOf('setInterval(refreshTaskTiming'));
 const summary=html.slice(html.indexOf('function showFileSummary('),html.indexOf('function reset('));
 vm.runInContext(`const $=id=>document.getElementById(id),metricIds=['statTotal','statCompleted','statRemaining','statRate','statGoogleOk','statGoogleFail','statExitOk','statExitFail','statTimeout','statCancelled','statExtra1','statExtra2'];let token='inert',uiPoll={startedAt:0,lastMs:0,lastRenderedAt:0,failures:0},taskClock=null;\n`+apiLine+'\n'+format+'\n'+timing+'\n'+summary+'\nglobalThis.actualApi=api;globalThis.summary=showFileSummary;globalThis.timing=refreshTaskTiming;globalThis.pollMetrics=()=>({...uiPoll});',c);
 const app={api:c.actualApi,currentSettings:()=>({sourceUrl:'http://127.0.0.1/inert'}),showFileSummary(view){c.summary(view);if(view)state.renders.push({time:clock.now,id:view.id,rows:view.rowsCommitted});},setResultsView(){},resultView:'data',get loggedIn(){return state.loggedIn},get epoch(){return state.epoch},get token(){return'inert'}};
 c.window={nodeConsole:app,confirm:()=>true};vm.runInContext(js.replace('  activate();setInterval(',`  window.testCachePolicy={entries:()=>categoryPreviewCache.size,rows:(category="all")=>categoryPreviewCache.get(category)?.rows??[],exportTick,setExport(value){exportJob=value;downloadSent=true;}};
  activate();setInterval(`),c);const timer=[...clock.jobs.values()].find(x=>x.interval===1000);assert(timer);const tick=async()=>{timer.fn();await flush();};
 return{clock,state,$,c,tick,app,async close(){for(const f of state.late)f();clock.jobs.clear();await flush();}};
}
async function observe(real=false){
 const f=fixture({rowsDelay:30000}),started=Date.now();await f.tick();
 for(let i=1;i<30;i++){if(real)await new Promise(r=>setTimeout(r,1000));await f.clock.advance(1000);}
 const during={virtualWindowMs:30000,statusRequests:f.state.requests.filter(x=>x.url==='/files/current').length,statusRenders:f.state.renders.length,previewRequests:f.state.requests.filter(x=>x.url.includes('/rows?')).length,peakStatus:f.state.peakStatus,peakPreview:f.state.peakRows};
 if(real)await new Promise(r=>setTimeout(r,1000));await f.clock.advance(1000);during.wallMs=Date.now()-started;await f.close();
 const g=fixture();await g.tick();g.state.hangStatus=1;await g.clock.advance(1000);const before=g.state.renders.length,last=g.c.pollMetrics().lastRenderedAt,speed=g.$('statRate').textContent;await g.clock.advance(3000);g.c.timing();const timeout={abortedAt3Seconds:g.state.aborted===1,preservedValues:g.$('statRate').textContent===speed&&g.c.pollMetrics().lastRenderedAt===last,staleLabel:g.$('taskRefreshAge').textContent};await g.clock.advance(1000);timeout.nextRoundRecovered=g.state.renders.length>before;timeout.peakStatus=g.state.peakStatus;await g.close();
 return{source:root,rowsHeld30Seconds:during,statusTimeout:timeout,externalRequests:0};
}
async function suite(){const results=[];const test=async(name,fn)=>{await fn();results.push(name);console.log('PASS '+name)};
 await test('30s_preview_hang_does_not_block_status_no_catchup',async()=>{const o=await observe();assert.equal(o.rowsHeld30Seconds.statusRenders,30);assert.equal(o.rowsHeld30Seconds.previewRequests,1);assert.equal(o.rowsHeld30Seconds.peakStatus,1);assert.equal(o.rowsHeld30Seconds.peakPreview,1);assert.equal(o.statusTimeout.abortedAt3Seconds,true);assert.equal(o.statusTimeout.nextRoundRecovered,true);assert.equal(o.statusTimeout.preservedValues,true);});
 await test('burst_ticks_are_single_flight',async()=>{const f=fixture();f.state.hangStatus=1;for(let i=0;i<50;i++)await f.tick();assert.equal(f.state.requests.length,1);assert.equal(f.state.peakStatus,1);await f.close();});
 await test('body_read_timeout_releases_gate_and_recovers',async()=>{const f=fixture();await f.tick();f.state.bodyHangStatus=1;await f.clock.advance(1000);await f.clock.advance(4000);assert.equal(f.state.aborted,1);assert(f.state.renders.length>=2);assert.equal(f.state.peakStatus,1);await f.close();});
 await test('category_change_does_not_cancel_status_or_accept_stale_preview',async()=>{const f=fixture({rowsDelay:30000});await f.tick();f.state.hangStatus=1;await f.clock.advance(1000);f.$('resultFilter').value='Timeout';f.$('resultFilter').dispatch('change');assert.equal(f.state.aborted,0);await f.clock.advance(29000);const cells=f.$('nodeTableBody').children.map(x=>x.children.map(x=>x.textContent));assert(!JSON.stringify(cells).includes('LOCAL_PREVIEW'));assert.equal(f.state.peakRows,1);assert(f.state.renders.length>10);await f.close();});
 await test('category_roundtrip_rejects_same_value_old_generation',async()=>{const f=fixture({rowsDelay:30000});await f.tick();for(const v of ['Timeout','all']){f.$('resultFilter').value=v;f.$('resultFilter').dispatch('change');}await f.clock.advance(30000);assert(!JSON.stringify(f.$('nodeTableBody').children).includes('LOCAL_PREVIEW'));await f.close();});
 await test('logout_discards_pending_status',async()=>{const f=fixture({statusDelay:1500});await f.tick();f.state.loggedIn=false;f.state.epoch++;await f.clock.advance(5000);assert.equal(f.state.renders.length,0);assert.equal(f.state.requests.filter(x=>x.url==='/files/current').length,1);await f.close();});
 await test('logout_discards_pending_preview',async()=>{const f=fixture({rowsDelay:30000});await f.tick();f.state.loggedIn=false;f.state.epoch++;await f.clock.advance(30000);assert(!JSON.stringify(f.$('nodeTableBody').children).includes('LOCAL_PREVIEW'));await f.close();});
 await test('new_session_filter_event_cannot_request_old_task',async()=>{const f=fixture();await f.tick();const before=f.state.requests.length;f.state.epoch++;f.$('resultFilter').value='Timeout';f.$('resultFilter').dispatch('change');await flush();assert.equal(f.state.requests.length,before);await f.clock.advance(1000);assert(f.state.requests.length>before);await f.close();});
 await test('new_current_task_discards_old_preview',async()=>{const f=fixture({rowsDelay:30000});await f.tick();f.state.taskId='new-task';await f.clock.advance(30000);assert.equal(f.state.renders.at(-1).id,'new-task');assert(!JSON.stringify(f.$('nodeTableBody').children).includes('LOCAL_PREVIEW'));await f.close();});
 await test('task_replacement_rejects_old_status_response',async()=>{const f=fixture({viewState:'Ready'});await f.tick();const before=f.state.renders.length;f.state.statusDelay=1500;await f.clock.advance(1000);f.state.selected=true;f.$('testButton').click();await flush();await flush();f.state.taskId='replacement';await f.clock.advance(5000);assert(f.state.renders.length>before);assert(f.state.renders.slice(before).every(x=>x.id==='replacement'));await f.close();});
 await test('non_status_control_timeouts_are_unchanged',async()=>{const f=fixture();for(const[url,method,expected]of [['/files/current','GET',3000],['/files/current','POST',60000],['/files/x/simulate','POST',60000],['/files/x/cancel','POST',60000],['/files/x/exports','POST',60000],['/proxy-api/connectivity','POST',150000],['/devices/pool','GET',3000]]){let ms;const original=f.c.setTimeout;f.c.setTimeout=(fn,t)=>{ms=t;return original(fn,t)};await f.c.actualApi(url,method);f.c.setTimeout=original;assert.equal(ms,expected,url);}await f.close();});
 await test('preview_failure_does_not_fail_status_or_reset_speed',async()=>{const f=fixture({rowsDelay:70000});await f.tick();await f.clock.advance(60000);assert(f.state.renders.length>=60);assert.equal(f.$('statRate').textContent,'17.0');assert.equal(f.state.peakRows,1);await f.close();});
 await test('unchanged_rows_do_not_rebuild_dom',async()=>{const f=fixture();await f.tick();await f.clock.advance(1000);const row=f.$('nodeTableBody').children[0];assert(row);await f.clock.advance(5000);assert.strictEqual(f.$('nodeTableBody').children[0],row);await f.close();});
 await test('terminal_task_retains_bounded_category_cache',async()=>{const f=fixture();await f.tick();await f.clock.advance(1000);assert(f.c.window.testCachePolicy.entries()>0);f.state.viewState='Completed';await f.clock.advance(2000);assert(f.c.window.testCachePolicy.entries()>0);assert.equal(f.c.window.testCachePolicy.rows().length,1);assert(f.$('nodeTableBody').children.length>0);await f.close();});
 await test('terminal_export_stops_polling',async()=>{const f=fixture();f.c.window.testCachePolicy.setExport({id:'done',state:'Completed'});const before=f.state.unknown.length;await f.c.window.testCachePolicy.exportTick();assert.equal(f.state.unknown.length,before);await f.close();});
 await test('same_prefix_content_version_invalidates_preview',async()=>{const f=fixture();f.state.frozenCommitted=7;await f.tick();await f.clock.advance(1000);const before=f.state.requests.filter(x=>x.url.includes('/rows?')).length;await f.clock.advance(1000);assert.equal(f.state.requests.filter(x=>x.url.includes('/rows?')).length,before);f.state.contentVersion=1;await f.clock.advance(2000);assert(f.state.requests.filter(x=>x.url.includes('/rows?')).length>before);await f.close();});
 await test('logout_releases_page_cache',async()=>{const f=fixture();await f.tick();await f.clock.advance(1000);f.state.loggedIn=false;f.state.epoch++;await f.clock.advance(1000);assert.equal(f.c.window.testCachePolicy.entries(),0);assert.equal(f.$('nodeTableBody').children.length,0);await f.close();});
 await test('category_fifo_evicts_oldest_and_keeps_latest100',async()=>{const f=fixture();f.state.previewRows=Array.from({length:150},(_,i)=>({lineNumber:i+1,status:'Other'}));f.state.frozenCommitted=150;await f.tick();await f.clock.advance(1000);let rows=f.c.window.testCachePolicy.rows();assert.equal(rows.length,100);assert.equal(rows[0].lineNumber,51);assert.equal(rows.at(-1).lineNumber,150);f.state.previewRows.push({lineNumber:151,status:'Other'});f.state.frozenCommitted=151;await f.clock.advance(2000);rows=f.c.window.testCachePolicy.rows();assert.equal(rows.length,100);assert.equal(rows[0].lineNumber,52);assert.equal(rows.at(-1).lineNumber,151);assert.equal(f.$('nodeTableBody').children.length,100);await f.close();});
 console.log(JSON.stringify({allPassed:true,cases:results.length,externalRequests:0,clock:'deterministic 30s windows; --real also observes30s wall time'}));
}
if(require.main===module)(process.argv.includes('--observe')?observe(process.argv.includes('--real')).then(x=>console.log(JSON.stringify(x))):suite()).catch(e=>{console.error(e);process.exitCode=1});
module.exports={fixture,observe,suite};
