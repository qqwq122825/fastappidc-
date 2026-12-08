'use strict';
const fs=require('fs'),vm=require('vm'),assert=require('assert/strict');const src=fs.readFileSync((process.argv[2]||'.')+'/src/Node.Host/wwwroot/file-io.js','utf8');
class Element{constructor(){this.style={};this.value='';this.children=[];}addEventListener(){}replaceChildren(...v){this.children=v;}append(v){this.children.push(v);}setAttribute(){} }
const nodes=new Map();const $=id=>{if(!nodes.has(id))nodes.set(id,new Element());return nodes.get(id)};
const c={document:{getElementById:$,createElement:()=>new Element()},window:{nodeConsole:{loggedIn:false,epoch:1,showFileSummary(){}}},setInterval(){},sessionStorage:{getItem(){return null;},removeItem(){}}};
vm.createContext(c);vm.runInContext(src.replace('  activate();setInterval(', '  window.fixture={resetCategoryPreviewCache,cacheCategoryPreview,renderPreviewPage,categoryPreviewCache};\n  activate();setInterval('),c);
const f=c.window.fixture;f.resetCategoryPreviewCache('task1');const cats=[...f.categoryPreviewCache.keys()];assert.equal(cats.length,9);
for(const cat of cats){const count=cat==='Other'?9:1234;f.cacheCategoryPreview(cat,{preview:true,liveCache:true,queryMs:0,rows:Array.from({length:count},(_,i)=>({lineNumber:i,status:cat}))});}
assert.equal(f.categoryPreviewCache.get('Other').rows.length,9);for(const cat of cats)assert(f.categoryPreviewCache.get(cat).rows.length<=100);
f.renderPreviewPage(f.categoryPreviewCache.get('Other'));assert.equal($('nodeTableBody').children.length,9);
f.renderPreviewPage(f.categoryPreviewCache.get('Locked'));assert.equal($('nodeTableBody').children.length,100);
f.renderPreviewPage(f.categoryPreviewCache.get('Other'));assert.equal($('nodeTableBody').children.length,9);
f.resetCategoryPreviewCache('task2');assert([...f.categoryPreviewCache.values()].every(p=>p.rows.length===0));
assert(src.includes("if(!askedQuery)cacheCategoryPreview(category,rows)"));assert(src.includes('showCachedCategory();previewTick()'));
console.log(JSON.stringify({independentCategories:cats.length,maxEach:100,rareOther:9,switchBack:9,taskIsolation:true,queryDoesNotOverwrite:true,networkCalls:0}));
