// Installed Edge via its loopback DevTools endpoint. No package download is needed.
import {spawn} from 'node:child_process';
import {mkdtemp, writeFile, readFile, rm} from 'node:fs/promises';
import {tmpdir} from 'node:os';
import path from 'node:path';
import {once} from 'node:events';
import assert from 'node:assert/strict';
const [edge,out]=process.argv.slice(2);
if(!edge||!out||typeof WebSocket!=='function') throw Error('Expected Edge, evidence folder and Node 22+.');
const root=await mkdtemp(path.join(tmpdir(),'synthetic-browser-'));
const fixture=path.join(root,'three-examples.txt');
await writeFile(fixture,'demo0002----mock0017\r\ndemo0008----mock0500\r\ndemo0099----mock0090\r\n','utf8');
const local='http://127.0.0.1:8776/';
const browser=spawn(edge,['--headless=new','--no-first-run','--no-default-browser-check','--disable-gpu',
    '--no-proxy-server','--disable-background-networking','--disable-extensions','--disable-component-update',
    '--remote-debugging-address=127.0.0.1','--remote-debugging-port=0','--user-data-dir='+root,'about:blank'],{stdio:'ignore'});
const exited=once(browser,'exit').catch(()=>{});
const sleep=ms=>new Promise(r=>setTimeout(r,ms));
const wait=async(fn,msg,timeout=18000)=>{
    const until=Date.now()+timeout;
    do { const v=await fn(); if(v)return v; if(browser.exitCode!==null)throw Error('Edge exited during '+msg); await sleep(130); }while(Date.now()<until);
    throw Error('Timed out while checking '+msg);
};
let ws,stage='Edge startup';
const errors=[],responses=[],pending=new Map(),observers=new Map();
const capacityRequests=[],cookieAttached=new Set();
const headers17=['#','账号','密码','状态','验证耗时','SRP计算耗时','超时次数','设备ID（缩略）','设备型号','OS版本','使用','HTTP','业务码','阶段','原因','苹果原始原因','超时详情'];
let id=0;
function request(method,params={}) {
    const pid=++id;
    return new Promise((resolve,reject)=>{
        const timer=setTimeout(()=>{pending.delete(pid);reject(Error('CDP timeout: '+method))},8000);
        pending.set(pid,{resolve:r=>{clearTimeout(timer);resolve(r)},reject:e=>{clearTimeout(timer);reject(e)}});
        ws.send(JSON.stringify({id:pid,method,params}));
    });
}
function event(method,ms=6000){
    return new Promise((resolve,reject)=>{
        const timer=setTimeout(()=>{observers.delete(method);reject(Error('No browser event: '+method))},ms);
        observers.set(method,p=>{clearTimeout(timer);observers.delete(method);resolve(p)});
    });
}
async function evaluate(expression) {
    const r=await request('Runtime.evaluate',{expression,returnByValue:true,awaitPromise:true});
    if(r.exceptionDetails) throw Error('Browser evaluation failed during '+stage);
    return r.result.value;
}
const sel=s=>JSON.stringify(s);
async function click(s) {
    const point=await wait(()=>evaluate(`(()=>{const b=document.querySelector(${sel(s)});if(!b||b.disabled||!b.getClientRects().length)return null;b.scrollIntoView({block:"center",inline:"nearest"});const r=b.getBoundingClientRect();return {x:r.left+r.width/2,y:r.top+r.height/2}})()`),'enabled '+s);
    await request('Input.dispatchMouseEvent',{type:'mousePressed',button:'left',clickCount:1,buttons:1,...point});
    await request('Input.dispatchMouseEvent',{type:'mouseReleased',button:'left',clickCount:1,buttons:0,...point});
}
async function viewport(width,height) {
    await request('Emulation.setDeviceMetricsOverride',{width,height,deviceScaleFactor:1,mobile:false});
    await evaluate('window.scrollTo(0,0)');
    await sleep(180);
    const dimensions=await evaluate('({content:document.documentElement.scrollWidth,view:document.documentElement.clientWidth})');
    assert.ok(dimensions.content<=dimensions.view+1,'Page overflow at '+width+'px: '+JSON.stringify(dimensions));
}
async function screenshot(name,focus=null) {
    if(focus) await evaluate('document.querySelector('+sel(focus)+')?.scrollIntoView({block:"center"})');
    else await evaluate('window.scrollTo(0,0)');
    await sleep(100);
    const snap=await request('Page.captureScreenshot',{format:'png',captureBeyondViewport:false});
    await writeFile(path.join(out,name),Buffer.from(snap.data,'base64'));
}
const seen=(suffix,min=200,max=299)=>responses.some(r=>r.path===suffix&&r.code>=min&&r.code<=max);
try {
    const port=await wait(async()=>{try{return (await readFile(path.join(root,'DevToolsActivePort'),'utf8')).split('\n')[0]}catch{return null}},stage);
    const pages=await wait(async()=>{try{return await (await fetch('http://127.0.0.1:'+port+'/json/list',{signal:AbortSignal.timeout(1800)})).json()}catch{return null}},'DevTools page');
    const tab=pages.find(x=>x.type==='page'&&x.url==='about:blank')||pages.find(x=>x.type==='page');
    assert.ok(tab,'No Edge tab'); ws=new WebSocket(tab.webSocketDebuggerUrl); await once(ws,'open');
    ws.addEventListener('message',({data})=>{
        const p=JSON.parse(data);
        if(p.id&&pending.has(p.id)){const o=pending.get(p.id);pending.delete(p.id);if(p.error)o.reject(Error(String(p.error.message)));else o.resolve(p.result)}
        if(p.method==='Runtime.exceptionThrown')errors.push(p.params.exceptionDetails.text);
        if(p.method==='Network.requestWillBeSent' && p.params.request.url===local+'capacity') {
            const r=p.params.request;
            capacityRequests.push({id:p.params.requestId,method:r.method,
                customKey:Object.keys(r.headers).some(h=>h.toLowerCase()==='x-preview-key')});
        }
        // Retain only a boolean that the browser attached the HTTP-only session cookie.
        // No request headers, cookie values, file content, or access passwords are logged.
        if(p.method==='Network.requestWillBeSentExtraInfo' && p.params.associatedCookies?.some(c=>
            !c.blockedReasons.length && c.cookie.httpOnly && c.cookie.name.startsWith('PreviewSession_')))
            cookieAttached.add(p.params.requestId);
        if(p.method==='Network.responseReceived'){
            const u=new URL(p.params.response.url);
            if(u.origin===new URL(local).origin)responses.push({path:u.pathname,code:p.params.response.status});
        }
        if(p.method)observers.get(p.method)?.(p.params);
    });
    await Promise.all(['Page','Runtime','Network','DOM'].map(domain=>request(domain+'.enable')));
    await request('Emulation.setDeviceMetricsOverride',{width:1440,height:960,deviceScaleFactor:1,mobile:false});
    stage='normal password login';
    await request('Page.navigate',{url:local});
    await wait(()=>seen('/auth')&&evaluate('!document.querySelector("#loginMessage")?.innerText.includes("正在确认")'), 'initial login state');
    await click('#accessPassword');
    await request('Input.insertText',{text:'mtx123'});
    await click('#login');
    await wait(()=>seen('/login')&&evaluate('document.querySelector("#choose")?.getClientRects().length>0 && !document.querySelector("#choose")?.disabled'),'logged-in page');
    assert.equal(await evaluate('location.hash'),'');
    assert.ok(!await evaluate('Array.from(document.querySelectorAll("button,a,summary")).some(el=>el.getClientRects().length && /生成.*(账号|样例|TXT|数据)/i.test(el.innerText))'),'Sample generation must not be a user-facing action');
    stage='file chooser';
    await request('Page.setInterceptFileChooserDialog',{enabled:true});
    const [open]=await Promise.all([event('Page.fileChooserOpened'),click('#choose')]);
    assert.ok(open.backendNodeId,'File chooser is linked to an input');
    await request('DOM.setFileInputFiles',{files:[fixture],backendNodeId:open.backendNodeId});
    stage='synthetic upload';
    await click('#upload');
    await wait(()=>seen('/task/upload'),'successful synthetic upload');
    stage='start through browser';
    await click('#start');
    await wait(()=>seen('/task/control'),'accepted start action');
    stage='completed result rendering';
    await wait(()=>evaluate(`(()=>{const rows=Array.from(document.querySelectorAll("#results tr"),tr=>Array.from(tr.cells,c=>c.innerText.trim()));return [["demo0002","mock0017"],["demo0008","mock0500"],["demo0099","mock0090"]].every(([a,b])=>rows.some(c=>c[1]===a&&c[2]===b))})()`),'three matching result labels',38000);
    await wait(()=>evaluate('document.querySelector("#sim-completed")?.innerText.trim()==="3" && document.querySelector("#sim-remaining")?.innerText.trim()==="0"'),'completed counters');
    assert.ok(await evaluate('document.querySelector("#sim-rate")?.parentElement.querySelector("dt")?.innerText.includes("验证速度")'),'Missing verification-speed caption');
    const headings=await evaluate('Array.from(document.querySelector("#results").closest("table").tHead.rows[0].cells,c=>c.innerText.trim())');
    assert.deepEqual(headings,headers17,'Result headers differ from the desktop reference');
    assert.ok(await evaluate('Array.from(document.querySelector("#results").rows).every(r=>r.cells.length===17 && r.cells[15].innerText.trim()==="—")'),'All result rows must have 17 correctly aligned cells');
    stage='capacity timeline with browser session';
    assert.equal(capacityRequests.length,0,'Opening the dashboard should not eagerly read the capacity timeline');
    await click('#capacity > summary');
    await wait(()=>seen('/capacity')&&evaluate('!document.querySelector("#capPanel").hidden && document.querySelector("#capTime").options.length>=2'),'opened capacity timeline');
    assert.equal(capacityRequests.length,1);
    assert.equal(capacityRequests[0].method,'GET');
    assert.equal(capacityRequests[0].customKey,false);
    await wait(()=>cookieAttached.has(capacityRequests[0].id),'browser attached its session cookie');
    const settings=await evaluate('document.querySelector("#capSettings").innerText');
    assert.match(settings,/目标可用\s*200/);assert.match(settings,/容量上限\s*300/);
    const options=await evaluate('document.querySelector("#capTime").options.length');
    assert.ok(options<=100);
    const points=[];
    await evaluate('document.querySelector("#capTime").focus()');
    for(let i=0;i<options;i++) {
        if(i) {
            const key={key:'ArrowDown',code:'ArrowDown',windowsVirtualKeyCode:40,nativeVirtualKeyCode:40};
            await request('Input.dispatchKeyEvent',{type:'rawKeyDown',...key});
            await request('Input.dispatchKeyEvent',{type:'keyUp',...key});
            await wait(()=>evaluate('document.querySelector("#capTime").selectedIndex==='+i),'selected time point '+i);
        }
        const point=await evaluate(`(()=>{const value=id=>Number(document.getElementById(id).innerText.replaceAll(",","").trim());
            return {total:value("capTotal"),available:value("capAvailable"),draining:value("capDraining"),
                shortfall:value("capShortfall"),note:document.getElementById("capNote").innerText}})()`);
        const time=point.note.match(/^第\s*(\d+)\s*秒/);
        assert.ok(time,'Timeline must show a virtual time');
        points.push({...point,seconds:Number(time[1])});
        if(Number(time[1])===60) await screenshot('browser-capacity.png','#capacity');
    }
    assert.ok(points.some(p=>p.seconds===32 && p.total===300 && p.available===200 && p.draining===100 && p.shortfall===0),'Missing observed peak of 300 total / 200 available');
    assert.ok(points.some(p=>p.seconds===60 && p.total===100 && p.available===100 && p.draining===0 && p.shortfall===100),'Missing observed shortfall of 100 after expiry');
    await click('#capacity > summary');
    await wait(()=>evaluate('document.querySelector("#capacity").open===false'),'capacity collapsed');
    await click('#capacity > summary');
    await wait(()=>evaluate('document.querySelector("#capacity").open===true && !document.querySelector("#capPanel").hidden'),'capacity reopened');
    await sleep(180);
    assert.equal(capacityRequests.length,1,'Changing or reopening the static timeline should not submit any new request');
    assert.ok(seen('/task/state/0')&&seen('/simulation'),'The real endpoints must be read by the page');
    await viewport(1440,960); await screenshot('browser-desktop.png');
    await viewport(390,844); await screenshot('browser-mobile.png');
    await viewport(320,690);
    assert.deepEqual(errors,[],'Uncaught browser errors');
    console.log('edge_e2e=passed login=plain_url upload=3 completed=3 result_columns=17 verification_speed=present capacity_get_cookie=1 capacity_peak_total=300 capacity_peak_available=200 capacity_expiry_shortfall=100 desktop=1440 mobile=390,320 overflow=none');
} catch (e) {
    console.error('Browser smoke failure at '+stage+': '+e.message);
    try{if(ws?.readyState===WebSocket.OPEN)await screenshot('browser-failure.png')}catch{}
    process.exitCode=1;
} finally {
    if(ws?.readyState===WebSocket.OPEN){try{await Promise.race([request('Browser.close'),sleep(800)]);ws.close()}catch{}}
    await Promise.race([exited,sleep(1500)]); if(browser.exitCode===null)browser.kill();
    await Promise.race([exited,sleep(1500)]); 
    await rm(root,{force:true,recursive:true,maxRetries:4,retryDelay:200}).catch(()=>{});
}
