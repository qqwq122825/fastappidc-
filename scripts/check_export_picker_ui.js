'use strict';
const fs=require('fs'),vm=require('vm'),assert=require('assert/strict'),root=process.argv[2]||'.';
const html=fs.readFileSync(root+'/src/Node.Host/wwwroot/index.html','utf8'),src=fs.readFileSync(root+'/src/Node.Host/wwwroot/file-io.js','utf8');
assert(html.includes('id="exportCategoryDialog"'),'browser export category dialog is missing');
assert(html.includes('id="exportCategoryForm"')&&html.includes('aria-labelledby="exportCategoryTitle"'));
class Element{
 constructor(tag='div'){this.tag=tag;this.style={};this.children=[];this.value='';this.checked=false;this.disabled=false;this.open=false;this.textContent='';this.classList={toggle(){}};this.listeners={};this.dataset={};}
 addEventListener(k,f){(this.listeners[k]??=[]).push(f);} replaceChildren(...v){this.children=v;} append(...v){this.children.push(...v);} setAttribute(){}
 dispatch(k,event={}){return Promise.all((this.listeners[k]||[]).map(f=>f({preventDefault(){},...event})));}
 click(){return this.disabled?Promise.resolve():this.dispatch('click');}
 showModal(){assert(!this.open,'duplicate showModal');this.open=true;} close(){this.open=false;this.dispatch('close');}
}
function fixture(counts={PasswordCorrect:20,NotExists:30,Other:50},category='all',state='Completed'){
 const nodes=new Map([...html.matchAll(/id="([^"]+)"/g)].map(m=>[m[1],new Element()]));
 const get=id=>{assert(nodes.has(id),'missing DOM node: '+id);return nodes.get(id);};
 const calls=[];let n=0,failPost=false,current=null;const exports=new Map();
 const app={loggedIn:false,epoch:1,resultView:'data',showFileSummary(){},api:async(path,method='GET')=>{
  calls.push({path,method});
  if(path==='/files/current')return current;
  if(method==='POST'&&path.startsWith('/files/')){
   if(failPost){failPost=false;throw Error('fixture disk failure');}
   const id='export'+(++n),url=new URL(path,'http://fixture.test'),excluded=(url.searchParams.get('exclude')||'').split(',').filter(Boolean);
   const kept=Object.keys(counts).filter(c=>counts[c]>0&&!excluded.includes(c));
   const value={id,state:'Completed',percent:100,rowsWritten:1,totalRows:1,bytesWritten:1,name:kept.length>1?'selected.zip':'selected.txt',rejectedRows:0};exports.set(id,value);return value;
  }
  if(path.endsWith('/download-ticket'))return {url:'/fixture-download'};
  if(path.startsWith('/file-exports/'))return exports.get(path.split('/')[2]);
  throw Error('unexpected API '+path);
 }};
 const context={document:{getElementById:get,createElement:tag=>new Element(tag)},window:{nodeConsole:app},setInterval(){},sessionStorage:{getItem(){return null;},removeItem(){}},URL,Number};
 vm.createContext(context);vm.runInContext(src.replace('  activate();setInterval(', '  window.fixture={tick,seed:v=>{job=v;lastSeenId=v.id;epoch=app().epoch;selectionVersion++;controls();}};\n  activate();setInterval('),context);
 app.loggedIn=true;const view={id:'task1',state,rowsCommitted:100,counts};context.window.fixture.seed(view);get('resultFilter').value=category;
 const inputs=()=>get('exportCategoryOptions').children.map(row=>row.children[0]);
 return {get,calls,app,view,seed:context.window.fixture.seed,tick:context.window.fixture.tick,inputs,
  posts:()=>calls.filter(c=>c.method==='POST'&&c.path.startsWith('/files/')),
  choose:async excluded=>{for(const input of inputs())input.checked=!excluded.includes(input.value);await inputs()[0].dispatch('change');},
  submit:()=>get('exportCategoryForm').dispatch('submit'),failNext:()=>{failPost=true;},setCurrent:value=>{current=value;}};
}
const checks=[];
async function check(name,fn){await fn();checks.push(name);console.log('PASS '+name);}
(async()=>{
 await check('all export opens checked categories before any request',async()=>{const f=fixture(),pending=f.get('exportButton').click();assert(f.get('exportCategoryDialog').open);assert.equal(f.inputs().length,3);assert(f.inputs().every(x=>x.checked));assert(f.get('exportCategoryHint').textContent.includes('100'));assert.equal(f.posts().length,0);await f.get('exportCategoryCancel').click();await pending;assert.equal(f.posts().length,0);});
 await check('unchecked categories reach exclude and update selected row count',async()=>{const f=fixture(),pending=f.get('exportButton').click();await f.choose(['NotExists']);assert(f.get('exportCategoryHint').textContent.includes('70'));await f.submit();await pending;assert.equal(f.posts().length,1);assert.equal(new URL(f.posts()[0].path,'http://fixture.test').searchParams.get('exclude'),'NotExists');assert(!f.get('exportCategoryDialog').open);});
 await check('new selection invalidates package cache; same selection may reuse package',async()=>{const f=fixture();for(const excluded of [['NotExists'],['Other'],['Other']]){const pending=f.get('exportButton').click();assert(f.get('exportCategoryDialog').open);assert(f.inputs().every(x=>x.checked));await f.choose(excluded);await f.submit();await pending;}assert.equal(f.posts().length,2);assert.equal(new URL(f.posts()[1].path,'http://fixture.test').searchParams.get('exclude'),'Other');});
 await check('unchecking every category disables confirm and creates no export',async()=>{const f=fixture(),pending=f.get('exportButton').click();await f.choose(['PasswordCorrect','NotExists','Other']);assert(f.get('exportCategoryConfirm').disabled);await f.submit();assert.equal(f.posts().length,0);assert(f.get('exportCategoryDialog').open);await f.get('exportCategoryCancel').click();await pending;assert(!f.get('exportButton').disabled);});
 await check('one checked category is submitted without losing its exclusions',async()=>{const f=fixture(),pending=f.get('exportButton').click();await f.choose(['NotExists','Other']);assert(f.get('exportCategoryHint').textContent.includes('20'));await f.submit();await pending;assert.equal(new URL(f.posts()[0].path,'http://fixture.test').searchParams.get('exclude'),'NotExists,Other');});
 await check('Escape and native dialog close cancel without requests',async()=>{for(const close of ['cancel','close']){const f=fixture(),pending=f.get('exportButton').click();if(close==='cancel')await f.get('exportCategoryDialog').dispatch('cancel');else f.get('exportCategoryDialog').close();await pending;assert.equal(f.posts().length,0);assert(!f.get('exportButton').disabled);}});
 await check('single explicit category and single active category bypass dialog',async()=>{for(const f of [fixture(undefined,'NotExists'),fixture({PasswordCorrect:20})]){await f.get('exportButton').click();assert(!f.get('exportCategoryDialog').open);assert.equal(f.posts().length,1);assert.equal(new URL(f.posts()[0].path,'http://fixture.test').searchParams.get('exclude'),null);}});
 await check('double clicks and competing task controls are locked during selection',async()=>{const f=fixture(),pending=f.get('exportButton').click();assert(f.get('exportButton').disabled);assert(f.get('chooseDataFile').disabled);assert(f.get('testButton').disabled);assert(f.get('clearDataButton').disabled);await f.get('exportButton').click();await f.get('exportCategoryCancel').click();await pending;assert.equal(f.posts().length,0);});
 await check('logout/backend change cancels a pending selection',async()=>{const f=fixture(),pending=f.get('exportButton').click();f.app.epoch++;await f.tick();await pending;assert(!f.get('exportCategoryDialog').open);assert.equal(f.posts().length,0);});
 await check('failed export POST can be retried and does not leave controls stuck',async()=>{const f=fixture();f.failNext();for(let i=0;i<2;i++){const pending=f.get('exportButton').click();await f.submit();await pending;assert(!f.get('exportButton').disabled);}assert.equal(f.posts().length,2);});
 await check('running tasks never open a picker or start export',async()=>{const f=fixture(undefined,'all','Running');await f.get('exportButton').click();assert(!f.get('exportCategoryDialog').open);assert.equal(f.posts().length,0);});
 console.log(JSON.stringify({allPassed:true,total:checks.length,browserCategoryPicker:true,externalRequests:0,checks}));
})().catch(error=>{console.error(error);process.exitCode=1;});
