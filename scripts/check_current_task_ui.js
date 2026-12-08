// Execute the shipped browser code against its real DOM IDs; synthetic API only.
'use strict';
const fs=require('fs'),vm=require('vm'),assert=require('assert/strict'),root=process.argv[2]||'.';
const html=fs.readFileSync(root+'/src/Node.Host/wwwroot/index.html','utf8');
const src=fs.readFileSync(root+'/src/Node.Host/wwwroot/file-io.js','utf8');
assert(!/id="(?:history|viewHistory|exportHistory|deleteHistory|closeHistory)/i.test(html));
assert(!/history/i.test(src));
class Element { constructor(){this.style={};this.children=[];this.value='';this.classList={toggle(){}};this.listeners={};this.dataset={};}addEventListener(k,f){this.listeners[k]=f;}replaceChildren(...v){this.children=v;}append(v){this.children.push(v);}setAttribute(){} }
const nodes=new Map([...html.matchAll(/id="([^"]+)"/g)].map(m=>[m[1],new Element()]));
const get=id=>{assert(nodes.has(id),'removed/missing DOM node accessed: '+id);return nodes.get(id);};
let calls=[],summaries=[];
const app={loggedIn:false,epoch:0,resultView:'data',showFileSummary(v){summaries.push(v);},api:async path=>{calls.push(path);assert.equal(path,'/files/current');return null;}};
const c={document:{getElementById:get,createElement:()=>new Element()},window:{nodeConsole:app},setInterval(){},sessionStorage:{getItem(){return null;},removeItem(){}}};
vm.createContext(c);
vm.runInContext(src.replace('  activate();setInterval(', '  window.fixture={tick,getJob:()=>job,setJob:v=>{job=v;lastSeenId=v.id;}};\n  activate();setInterval('),c);
(async()=>{
 await c.window.fixture.tick(); // logged-out initialization must not touch a removed history node.
 app.loggedIn=true;await c.window.fixture.tick();
 c.window.fixture.setJob({id:'previous-process-task',state:'Completed'});get('nodeTableBody').children=[{old:true}];
 await c.window.fixture.tick();
 assert.equal(c.window.fixture.getJob(),null);assert.equal(get('nodeTableBody').children.length,0);assert.equal(summaries.at(-1),null);
 assert.equal(get('exportButton').disabled,true);assert.equal(get('testButton').disabled,true);
 console.log(JSON.stringify({historyUiRemoved:true,noHistoryApiCalls:true,strictDomInitialization:true,backendRestartClearsStaleTask:true,externalRequests:0}));
})().catch(e=>{console.error(e);process.exitCode=1;});
