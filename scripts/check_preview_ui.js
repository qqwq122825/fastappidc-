'use strict';
const fs=require('fs'),vm=require('vm'),assert=require('assert');
const root=process.argv[2]||'.';const src=fs.readFileSync(root+'/src/Node.Host/wwwroot/file-io.js','utf8');
const body=src.match(/const boundedPreviewRows=([^;]+);/)[1];const bounded=vm.runInNewContext('('+body+')');
let retained=[];for(const count of [150000,17,2000,0,100,101]){const payload={rows:Array.from({length:count},(_,i)=>({lineNumber:i+1}))};retained=bounded(payload);assert.strictEqual(retained.length,Math.min(count,100));assert.strictEqual(payload.rows.length,count);}
assert.deepStrictEqual(Array.from(bounded({})),[]);
const validate=vm.runInNewContext('('+src.match(/const validPreviewEmail=([^;]+);/)[1]+')');
assert(validate('person@example.test'));assert(validate(''));assert(!validate('person'));assert(!validate('partial@'));assert(!validate('a@b c'));
assert((src.match(/boundedPreviewRows\((rows|data)\)\.map/g)||[]).length===2);assert(src.includes('replaceChildren(...elements)'));assert(src.includes('preview=true&query='));
const html=fs.readFileSync(root+'/src/Node.Host/wwwroot/index.html','utf8');for(const id of ['previousPage','nextPage','historyPreviousPage','historyNextPage'])assert(html.includes('id="'+id+'" hidden'));
for(const name of ['LauncherForm.Files.cs','LauncherForm.HistoryWindow.cs'])assert(fs.readFileSync(root+'/src/Node.Host/'+name,'utf8').includes('.Rows.Take(100)'));
const match=html.match(/function currentSettings\(\)\{return (\{[^\n]+?\});\}/);assert(match);
const fields={sourceUrl:{value:'https://provider.example.test/api'},concurrency:{value:'1234'},retryCount:{value:'3'},timeoutSeconds:{value:'17'},startRow:{value:'123'},publicHeadersThroughProxy:{checked:false},publicHeaderReuse:{value:'11'},proxyMaxUses:{value:'9'},deviceMaxUses:{value:'77'},deviceCooldownSeconds:{value:'2'},skipAfterAccountSuccess:{checked:true},debugMode:{checked:true}};
const settings=vm.runInNewContext('('+match[1]+')',{$:id=>fields[id],savedListenPort:8999,Number});
assert.strictEqual(settings.listenPort,8999);assert.strictEqual(settings.startRow,123);assert.strictEqual(settings.deviceMaxUses,77);assert.strictEqual(settings.skipAfterAccountSuccess,true);assert.strictEqual(settings.publicHeadersThroughProxy,false);assert.strictEqual(settings.debugMode,true);
console.log(JSON.stringify({preview100:true,replaceNotAppend:true,exactEmailValidation:true,nativeSourceBounds:true,hiddenPagers:true,globalSettingsPayload:true,realNetworkCalls:0}));
