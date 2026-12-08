'use strict';
const fs=require('fs'),vm=require('vm'),assert=require('assert');
const root=process.argv[2]||'.';const src=fs.readFileSync(root+'/src/Node.Host/wwwroot/file-io.js','utf8');
const body=src.match(/const boundedPreviewRows=([^;]+);/)[1];const bounded=vm.runInNewContext('('+body+')');
let retained=[];for(const count of [150000,17,2000,0,100,101]){const payload={rows:Array.from({length:count},(_,i)=>({lineNumber:i+1}))};retained=bounded(payload);assert.strictEqual(retained.length,Math.min(count,100));assert.strictEqual(payload.rows.length,count);}
assert.deepStrictEqual(Array.from(bounded({})),[]);
const validate=vm.runInNewContext('('+src.match(/const validPreviewEmail=([^;]+);/)[1]+')');
assert(validate('person@example.test'));assert(validate(''));assert(!validate('person'));assert(!validate('partial@'));assert(!validate('a@b c'));
assert((src.match(/boundedPreviewRows\((rows|data)\)\.map/g)||[]).length===1);assert(src.includes('replaceChildren(...elements)'));assert(src.includes('preview=true&query='));
const html=fs.readFileSync(root+'/src/Node.Host/wwwroot/index.html','utf8');for(const id of ['previousPage','nextPage'])assert(html.includes('id="'+id+'" hidden'));
assert(!html.includes('id="proxyMaxUses"'));assert(!html.includes('每入口账号数'));assert(html.includes('id="proxyPoolStatus"'));assert(src.includes('proxyEntryFailures'));assert(src.includes('businessTimeouts'));assert(src.includes('proxyPoolRefillFloor'));
assert(!html.includes('id="metricCard12"'));assert(!html.includes('id="statSuccessSkipped"'));assert(html.includes('id="lowIpMode" type="checkbox" checked'));assert(src.includes('已跳过 ${(view.accountsSkipped||0).toLocaleString()}（成功账号重复）'));assert(src.includes("lowIpMode:$('lowIpMode').checked"));
assert(fs.readFileSync(root+'/src/Node.Host/LauncherForm.Files.cs','utf8').includes('.Rows.Take(100)'));
// v30+: native history UI was removed; only the current-task grid is mounted.
assert(!fs.existsSync(root+'/src/Node.Host/LauncherForm.HistoryWindow.cs'));
const match=html.match(/function currentSettings\(\)\{return (\{[^\n]+?\});\}/);assert(match);
const fields={sourceUrl:{value:'https://provider.example.test/api'},concurrency:{value:'1234'},retryCount:{value:'3'},timeoutSeconds:{value:'17'},startRow:{value:'123'},publicHeadersThroughProxy:{checked:false},publicHeaderReuse:{value:'11'},deviceMaxUses:{value:'77'},deviceCooldownSeconds:{value:'2'},skipAfterAccountSuccess:{checked:true},lowIpMode:{checked:false},debugMode:{checked:true}};
const settings=vm.runInNewContext('('+match[1]+')',{$:id=>fields[id],savedListenPort:8999,Number});
assert.strictEqual(settings.listenPort,8999);assert.strictEqual(settings.startRow,123);assert.strictEqual(settings.deviceMaxUses,77);assert.strictEqual(settings.skipAfterAccountSuccess,true);assert.strictEqual(settings.lowIpMode,false);assert.strictEqual(settings.publicHeadersThroughProxy,false);assert.strictEqual(settings.proxyMaxUses,0);assert.strictEqual(settings.debugMode,true);
console.log(JSON.stringify({preview100:true,replaceNotAppend:true,exactEmailValidation:true,nativeSourceBounds:true,hiddenPagers:true,globalSettingsPayload:true,realNetworkCalls:0}));
