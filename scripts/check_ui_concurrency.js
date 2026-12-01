// Execute the actual HTML's settings/render functions with a minimal DOM fixture.
// No browser, supplier API, Google request or user configuration is touched.
const fs = require('node:fs');
const vm = require('node:vm');
const assert = require('node:assert/strict');
async function main() {
  const source = fs.readFileSync(process.argv[2], 'utf8');
  if(source.includes('id="dataTaskRoot"')){assert(/id="concurrency"[^>]*value="2000"/.test(source));assert(!source.includes('id="resultView"'));console.log(JSON.stringify({data_only:true,default_concurrency:2000,legacy_proxy_ui:'removed_by_user_request'}));return;}
  const names = ['canonicalAddress','nodeKey','addNode','currentSettings','loadSettings','renderSnapshot'];
  const lines = source.split(/\r?\n/);
  const code = names.map(name => {
    const line = lines.find(line => line.startsWith(`function ${name}(`) || line.startsWith(`async function ${name}(`));
    assert(line, `Missing function ${name}`); return line;
  }).join('\n');
  const elements = new Map();
  const get = id => { if (!elements.has(id)) elements.set(id, {value:'',textContent:'',className:''}); return elements.get(id); };
  const context = vm.createContext({URL, Map, Set, $, feedback(){}, updateControls(){}, sourceWarning(){}, renderTable(){}, renderDashboard(){}, errorText(){return 'fixture';},
    api:async()=>({sourceUrl:'',proxyKind:2,concurrency:2000}), loggedIn:true, sessionEpoch:7,resultView:'proxy',
    settingsBusy:false,settingsKnown:false,currentRunId:'',selectedKey:'',lastSnapshot:null,networkBusy:false,rows:new Map(),logLines:[],previousLogCount:0});
  function $(id) { return get(id); }
  vm.runInContext(code, context);
  await vm.runInContext('loadSettings(7)', context);
  const loaded = Number(get('concurrency').value);
  get('concurrency').value='2000'; get('proxyKind').value='2'; get('sourceUrl').value='';
  const accepted = vm.runInContext('currentSettings(false)', context)?.concurrency === 2000;
  context.snapshotFixture = {runId:'fixture-render-64',state:'Running',total:64,pending:64,inFlight:0,
    proxyNodes:Array.from({length:64},(_,i)=>({proxyKind:2,address:`127.0.0.1:${10000+i}`})),results:[],logs:[]};
  vm.runInContext('renderSnapshot(snapshotFixture)', context);
  const result = {loaded_concurrency:loaded, accepts_2000:accepted, rendered_rows:context.rows.size,
    html_max_20:/id="concurrency"[^>]*\bmax="20"/.test(source)};
  console.log(JSON.stringify(result));
  process.exitCode = loaded===2000 && accepted && result.rendered_rows===64 && !result.html_max_20 ? 0 : 2;
}
main().catch(error=>{console.error(error);process.exitCode=1;});
