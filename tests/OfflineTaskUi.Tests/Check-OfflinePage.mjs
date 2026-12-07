import assert from 'node:assert/strict';
import {readFile} from 'node:fs/promises';
import {setImmediate as turn} from 'node:timers/promises';
import vm from 'node:vm';

// Run the shipped inline script. The fixture controls fetch completion and the timer,
// including a response racing with abort. No browser installation or service is required.
const html = await readFile(new URL('../../samples/OfflineTaskUi/task.html', import.meta.url), 'utf8');
const labels = ['全部','密码正确','密码错误','未激活','锁定','双重验证','不存在','超时','其他','解析成功未验证','空行','编码非法','超长行','已成功跳过'];
const choices = html.match(/<select\b[^>]*\bid="filter"[^>]*>([\s\S]*?)<\/select>/)[1];
assert.deepEqual([...choices.matchAll(/<option\b[^>]*>([^<]*)<\/option>/g)].map(x=>x[1]), labels);
class Element {
    children=[]; files=[]; value=''; selectedIndex=0; textContent='';
    append(child) { this.children.push(child); }
    replaceChildren(fragment) { this.children = fragment ? [...fragment.children] : []; }
}
const elements = new Map([...html.matchAll(/\bid="([^"]+)"/g)].map(x => [x[1],new Element()]));
const el = id => { assert.ok(elements.has(id), id); return elements.get(id); };
const id = '00000000-0000-4000-8000-000000000001';
const snapshot = {id,phase:2,total:99,handedOff:17,committed:15,checkpoint:15,pending:2};
const requests=[], pages=[], frames=[];
const good = val => ({ok:true, json:async()=>val});
let tick;
vm.runInNewContext(html.match(/<script>([\s\S]*?)<\/script>/)[1], {
    document:{getElementById:el, createElement:()=>new Element(), createDocumentFragment:()=>new Element(), hidden:false},
    window:{addEventListener(){}}, location:{hash:'#task='+id, pathname:'/offline/'}, history:{}, AbortController,
    setInterval(fn){tick=fn;},
    async fetch(input,{signal}) {
        const u = new URL(input,'http://localhost');
        requests.push(u.pathname);
        if (u.pathname === '/offline/tasks/'+id) return good({...snapshot});
        assert.equal(u.pathname,'/offline/tasks/'+id+'/rows');
        assert.equal(u.searchParams.get('size'),'100');
        const category = Number(u.searchParams.get('category'));
        return new Promise(resolve=>pages.push({category,signal,complete(number,account='',password=''){
            resolve(good({page:0,size:100,total:1,items:[{number,account,password,outcome:labels[category],
                elapsedMs:0,timeoutCount:0,entrySwitchCount:0,attemptCount:0,deviceUsage:{used:0,max:0}, reason:labels[category]}]}));
        }}));
    }
}, {filename:'embedded-task.html'});
const rows=el('rows'), originalReplace=rows.replaceChildren.bind(rows);
rows.replaceChildren=fragment=>{originalReplace(fragment); frames.push(rows.children.map(tr=>tr.children.map(td=>td.textContent)));};
const choose=i=>{el('filter').selectedIndex=i;el('filter').onchange();};
const wait=async predicate=>{for(let i=0;i<50;i++){if(predicate())return;await turn();}assert.fail('Expected page state was not reached');};
await wait(()=>pages.length===1);
assert.equal(pages[0].category,0);
snapshot.handedOff++; snapshot.pending++;
tick(); // The slow all-results page is deliberately still pending.
await wait(()=>el('handedOff').textContent===String(snapshot.handedOff));
assert.equal(pages.length,1); // independent snapshot refresh; no duplicate page read
choose(9);
assert.equal(pages[0].signal.aborted,true);
pages[0].complete(999,'stale','stale'); // Even if the peer completes after abort, this must never render.
await wait(()=>pages.length===2);
for (let category=9;category<=13;category++){
    if(category>9){choose(category);await wait(()=>pages.at(-1).category===category);}
    const page=pages.at(-1);assert.equal(page.category,category);
    page.complete(category,category===9?'demo001':null,category===9?'mock002':null);
    await wait(()=>rows.children[0]?.children[0].textContent===String(category));
    assert.deepEqual(frames.at(-1), [[String(category),category===9?'demo001':'',category===9?'mock002':'',
        labels[category],'0','0','0','0','0/0',labels[category]]]);
}
assert.ok(frames.every(frame=>frame.every(cells=>!cells.includes('stale'))));
const reads=pages.length, polls=requests.length;
snapshot.handedOff++; snapshot.pending++;
for(let i=0;i<3;i++){tick();await turn();}
assert.equal(pages.length,reads);
assert.equal(requests.length,polls+3);
console.log('web_parse_categories=13 wire_columns=10 stale_page_dropped=1 stale_fetch_aborted=1 cached_page_reads=1 snapshot_during_pending_page=1');
