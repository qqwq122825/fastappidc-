// Exercise the actual history UI block with an inert DOM/API; no browser/network.
const fs=require('node:fs'),vm=require('node:vm'),assert=require('node:assert/strict'),path=require('node:path');
class Element {
 constructor(){this.events={};this.children=[];this.value='';this.textContent='';this.disabled=false;}
 addEventListener(name,fn){this.events[name]=fn;}
 replaceChildren(...items){this.children=items;}
 append(item){this.children.push(item);}
 click(){return this.events.click?.();}
}
const elements=new Map(),$=id=>{if(!elements.has(id))elements.set(id,new Element());return elements.get(id);};
const good={id:'good',name:'healthy',state:'Completed',rowsCommitted:1,startRow:1,sqliteResultsVersion:1,counts:{Other:1},error:'',resultDirectory:'tasks/fixture'};
const bad={id:'bad',name:'corrupt',state:'Failed',rowsCommitted:3,view:{error:'历史记录不可用／冲突：分类不一致'}};
let page=[{...good,view:good},bad],late;
const api=async url=>{
 if(url.startsWith('/files/history?'))return{items:page,total:page.length};
 if(url==='/files/bad'){if(late)return late;throw Error('generic backend conflict');}
 if(url==='/files/good')return good;
 if(url.startsWith('/files/good/rows'))return{rows:[{lineNumber:1,status:'Other'}],hasMore:false};
 throw Error('unexpected URL '+url);
};
const source=fs.readFileSync(path.join(__dirname,'../../src/Node.Host/wwwroot/file-io.js'),'utf8');
const start=source.indexOf('  let historyJob=null'),end=source.indexOf("  $('deleteHistory').addEventListener",start);assert(start>=0&&end>start);
const context={$,document:{createElement:()=>new Element()},app:()=>({api}),historyOffset:0,historyQuery:'',categories:['all','Other'],label:x=>x,boundedPreviewRows:x=>x.rows,shortDeviceId:()=>'',stageText:()=>'',displayText:x=>x};
vm.createContext(context);vm.runInContext(source.slice(start,end)+'\nglobalThis.load=loadHistoryPage;globalThis.selected=()=>historyJob;',context);
(async()=>{
 await context.load();await $('viewHistory').click();assert.equal(context.selected().id,'good');assert.equal($('historyRows').children.length,1);assert.equal($('exportHistory').disabled,false);
 assert.equal($('historySelect').children[1].textContent,'corrupt · 不可用／冲突');
 $('historySelect').value='bad';await $('viewHistory').click();assert.equal(context.selected(),null);assert.equal($('historyRows').children.length,0);assert.equal($('historyStats').textContent,'');assert.equal($('exportHistory').disabled,true);assert.equal($('detailsHistoryExport').disabled,true);assert.match($('historyContext').textContent,/分类不一致/);
 let reject;late=new Promise((_,r)=>{reject=r;});const stale=$('viewHistory').click();$('historySelect').value='good';await $('viewHistory').click();const healthyText=$('historyContext').textContent;reject(Error('late stale rejection'));await stale;assert.equal(context.selected().id,'good');assert.equal($('historyContext').textContent,healthyText);assert.equal($('exportHistory').disabled,false);
 page=[];await context.load();assert.equal(context.selected(),null);assert.equal($('historyStats').textContent,'');assert.equal($('historyRows').children.length,0);assert.equal($('exportHistory').disabled,true);
 console.log('PASS HistoryUI 4/4: explicit conflict label; cleared stale data/export; ignored stale failure; cleared empty page; externalRequests=0');
})().catch(error=>{console.error(error);process.exitCode=1;});
