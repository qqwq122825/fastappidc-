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
async function screenshot(name) {
    await evaluate('window.scrollTo(0,0)');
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
    assert.ok(await evaluate('Array.from(document.querySelectorAll("th")).some(t=>t.innerText.includes("账号"))'),'Missing account column');
    assert.ok(await evaluate('Array.from(document.querySelectorAll("th")).some(t=>t.innerText.includes("密码"))'),'Missing password column');
    assert.ok(seen('/task/state/0')&&seen('/simulation'),'The real endpoints must be read by the page');
    await viewport(1440,960); await screenshot('browser-desktop.png');
    await viewport(390,844); await screenshot('browser-mobile.png');
    await viewport(320,690);
    assert.deepEqual(errors,[],'Uncaught browser errors');
    console.log('edge_e2e=passed login=plain_url upload=3 completed=3 account_password_columns=present verification_speed=present desktop=1440 mobile=390,320 overflow=none');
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
