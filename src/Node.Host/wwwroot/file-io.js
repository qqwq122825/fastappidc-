'use strict';
(() => {
  const aliases={dataFileCategory:'resultFilter',dataFileRows:'nodeTableBody',dataFilePage:'pageInfo',dataFilePrevious:'previousPage',dataFileNext:'nextPage',exportDataFile:'exportButton',cancelFileScan:'cancelButton',dataFileProgress:'progressFill',dataFileName:'runState',dataFileStats:'progressCaption',dataFilePerf:'batchMeta',dataFileCounts:'poolInfo',exportFileProgress:'progressFill',exportFileStatus:'fileExportStatus'};
  const $=id=>document.getElementById(aliases[id]||id);
  let resultQuery='';
  const validPreviewEmail=value=>value.length<=254&&(!value||/^[^@\s]+@[^@\s]+$/.test(value));
  const boundedPreviewRows=page=>Array.isArray(page?.rows)?page.rows.slice(0,100):[];
  const categories=['all','PasswordCorrect','PasswordIncorrect','NotActivated','Locked','TwoFactor','NotExists','Timeout','Other'];
  const label=s=>({all:'全部行',PasswordCorrect:'密码正确',PasswordIncorrect:'密码错误',NotActivated:'未激活',Locked:'锁定',TwoFactor:'双重验证',NotExists:'不存在',Timeout:'超时',Other:'其他'})[s]||s;
  const stageText=value=>value===0?'init':value===1?'complete':'—';
  const exportFormat=category=>'accountPasswordBundle';
  const displayText=text=>String(text??'').replaceAll('（模拟）','').replaceAll('(模拟)','').replaceAll('模拟','');
  function updatePhase(view){
    const panel=$('phaseStatus');if(!panel)return;
    if(!view?.validationStarted){panel.hidden=true;return;}panel.hidden=false;
    const queued=Number(view.deferredTimeoutsQueued)||0,completed=Number(view.deferredRetriesCompleted)||0,resolved=Number(view.deferredRetriesResolved)||0;
    const phase=String(view.deferredRetryPhase||''),second=phase.length>0||completed>0;
    const stopped=view.state==='Cancelled'||phase.includes('停止'),finished=view.state==='Completed'||phase.includes('完成');
    panel.dataset.phase=stopped?'stopped':finished?'complete':second?'second':'first';
    $('phaseNumber').textContent=second?'二':'一';
    $('phaseTitle').textContent=second?'第二阶段 · 超时账号复检':'第一阶段 · 主任务验证';
    $('phaseState').textContent=stopped?'已停止':finished?'已完成':view.paused?'已暂停':view.stopping?'停止收尾中':phase.includes('准备')?'准备全新资源':'进行中';
    if(second){
      const n=x=>x.toLocaleString(),left=queued-completed,stillTimeout=completed-resolved;
      const consistent=[queued,completed,resolved].every(x=>Number.isSafeInteger(x)&&x>=0)&&left>=0&&stillTimeout>=0;
      const failed=view.state==='Failed';
      const prefix=failed?'复核中断':stopped?'复核已停止':finished&&left===0?'复核完成':finished?'复核已结束':'复核中';
      if(failed)$('phaseState').textContent='已中断';
      $('phaseDescription').textContent=consistent
        ?prefix+'：共 '+n(queued)+' 条，已复核 '+n(completed)+' 条（改归其他分类 '+n(resolved)+' 条，仍超时 '+n(stillTimeout)+' 条）'+(left?'，尚未复核 '+n(left)+' 条':'')+'。'
        :'复核统计暂不一致，请以最新提交的结果为准。';
    }else $('phaseDescription').textContent='按原顺序验证；超时耗尽后立即归类，并加入第二阶段复检队列。';
    $('phaseStatLabel1').textContent=second?'复检进度':'已归入第二阶段';$('phaseStatValue1').textContent=second?`${completed.toLocaleString()}/${queued.toLocaleString()}`:queued.toLocaleString();
    const secondaryLabel=$('phaseStatLabel2'),secondaryStat=secondaryLabel.parentElement;
    secondaryStat.hidden=!second;
    secondaryStat.parentElement.style.minWidth=second?'':'0';
    if(second){secondaryLabel.textContent='已解决';$('phaseStatValue2').textContent=resolved.toLocaleString();}
    $('phaseProgress').hidden=!second||queued===0;$('phaseProgressFill').style.width=(queued?Math.min(100,completed/queued*100):0)+'%';
  }
  const shortDeviceId=value=>{const text=String(value||'');return !text?'—':text.length<=18?text:text.slice(0,8)+'…'+text.slice(-6);};
  const validatingCount=view=>view?.validationStarted?(view.state==='Running'?Math.max(view.rowsCommitted||0,view.rowsFinished||0):(view.rowsCommitted||0)):0;
  const app=()=>window.nodeConsole,visible=()=>app()?.resultView==='data';
  let starting=false;let job=null,lastSeenId='',page=1,polling=false,previewPolling=false,previewVersion=0,stamp='',epoch=-1,uploading=false,controller=null,exportJob=null,exportPolling=false,exportKey='',downloadSent=false;
  let selectionVersion=0,clearing=false,exportChoosing=false;
  const slot='node-data-upload-session-v1';
  const message=(text,error=false)=>{$('fileMessage').textContent=displayText(text);$('fileMessage').className=error?'message error':'message';};
  const exporting=()=>exportJob?.state==='Running';
  function resetTaskDefaults(){resultQuery='';$('resultEmail').value='';/* global task settings retained */}
  let exportCategoryResolve=null,exportCategoryInputs=[],exportCategoryCounts={};
  function updateExportCategoryChoice(){
    const kept=exportCategoryInputs.filter(input=>input.checked),rows=kept.reduce((sum,input)=>sum+(Number(exportCategoryCounts[input.value])||0),0);
    $('exportCategoryConfirm').disabled=kept.length===0;
    $('exportCategoryHint').textContent=kept.length?`保留 ${kept.length} 个分类，共 ${rows.toLocaleString()} 行。`:'至少保留一个分类。';
  }
  function finishExportCategoryChoice(excluded=null){
    const resolve=exportCategoryResolve;if(!resolve)return;exportCategoryResolve=null;
    if($('exportCategoryDialog').open)$('exportCategoryDialog').close();resolve(excluded);
  }
  function chooseExportCategories(view){
    const active=categories.slice(1).filter(category=>(view.counts?.[category]||0)>0);
    if(active.length<=1)return Promise.resolve([]);
    exportCategoryCounts=view.counts||{};exportCategoryInputs=[];
    $('exportCategoryOptions').replaceChildren(...active.map(category=>{
      const row=document.createElement('label'),input=document.createElement('input'),text=document.createElement('span');
      row.className='export-category-option';input.type='checkbox';input.value=category;input.checked=true;
      text.textContent=label(category)+`（${Number(exportCategoryCounts[category]).toLocaleString()} 行）`;
      input.addEventListener('change',updateExportCategoryChoice);row.append(input,text);exportCategoryInputs.push(input);return row;
    }));
    updateExportCategoryChoice();
    return new Promise((resolve,reject)=>{exportCategoryResolve=resolve;try{$('exportCategoryDialog').showModal();}catch(error){exportCategoryResolve=null;reject(error);}});
  }
  $('exportCategoryForm').addEventListener('submit',event=>{event.preventDefault();updateExportCategoryChoice();if($('exportCategoryConfirm').disabled)return;finishExportCategoryChoice(exportCategoryInputs.filter(input=>!input.checked).map(input=>input.value));});
  $('exportCategoryCancel').addEventListener('click',()=>finishExportCategoryChoice());
  $('exportCategoryDialog').addEventListener('cancel',event=>{event.preventDefault();finishExportCategoryChoice();});
  $('exportCategoryDialog').addEventListener('close',()=>finishExportCategoryChoice());
  function controls(){const logged=app()?.loggedIn===true;$('chooseDataFile').disabled=clearing||!logged||uploading||exportChoosing;$('pauseDataUpload').disabled=!uploading;$('startRow').disabled=$('lowIpMode').disabled=$('publicHeadersThroughProxy').disabled=$('publicHeaderReuse').disabled=$('skipAfterAccountSuccess').disabled=$('debugMode').disabled=$('deviceCooldownSeconds').disabled=$('deviceMaxUses').disabled=job?.state==='Running'||starting;$('clearDataButton').disabled=!logged||clearing||uploading||starting||exportChoosing||exporting()||job?.state==='Running';$('pauseButton').disabled=!logged||starting||clearing||job?.state!=='Running'||job?.stopping;$('pauseButton').textContent=job?.paused?'继续':'暂停';$('testButton').disabled=exportChoosing||clearing||!logged||!job||job.state==='Running'||uploading||starting||exporting();if(!visible())return;$('cancelFileScan').textContent=exporting()?'停止导出':job?.stopping?'停止中':'终止任务';$('cancelFileScan').disabled=!logged||(!exporting()&&(job?.state!=='Running'||job?.stopping));$('exportDataFile').disabled=exportChoosing||!logged||!job||job.state==='Running'||exporting();$('detailsExportButton').disabled=$('exportDataFile').disabled||!job?.sqliteResultsVersion;$('exportDataFile').textContent=exporting()?`导出中 ${exportJob.percent.toFixed(0)}%`:'导出';}
  function activate(){page=1;stamp='';$('dataFileCategory').replaceChildren(...categories.map(value=>{const option=document.createElement('option');option.value=value;option.textContent=label(value);return option;}));$('dataFileCategory').value='all';app().showFileSummary(job);controls();}
  async function fingerprint(file){const first=new Uint8Array(await file.slice(0,64).arrayBuffer()),last=new Uint8Array(await file.slice(Math.max(0,file.size-64)).arrayBuffer());return btoa(String.fromCharCode(...first,...last));}
  async function upload(file){
    if(clearing||uploading||exportChoosing||!app()?.loggedIn)return;if(!file.name.toLowerCase().endsWith('.txt')||file.size>16*1024**3){message('只支持不超过16GiB的TXT。',true);return;}
    $('resultsHeading').textContent='当前任务结果';uploading=true;controller=new AbortController();controls();const session=app().epoch;let transferComplete=false;
    try{
      const fp=await fingerprint(file);let cached;try{cached=JSON.parse(sessionStorage.getItem(slot)||'null');}catch{}
      let state;if(cached?.name===file.name&&cached?.size===file.size&&cached?.fingerprint===fp){try{state=await app().api('/files/uploads/'+cached.id);}catch{}}
      if(!state||state.state!=='Uploading')state=await app().api('/files/uploads','POST',{name:file.name,size:file.size,fingerprint:fp});
      sessionStorage.setItem(slot,JSON.stringify({id:state.id,name:file.name,size:file.size,fingerprint:fp}));
      while(state.received<file.size){if(session!==app().epoch)throw new Error('session');const end=Math.min(file.size,state.received+state.chunkSize);$('uploadFileProgress').style.width=state.received/Math.max(1,file.size)*100+'%';message(`上传缓存 ${file.name}：${(state.received/Math.max(1,file.size)*100).toFixed(1)}%`);
        const response=await fetch('/files/uploads/'+state.id+'?offset='+state.received,{method:'PUT',headers:{'X-Node-Token':app().token,'Content-Type':'application/octet-stream'},body:file.slice(state.received,end),signal:controller.signal,credentials:'omit',redirect:'error'});if(!response.ok)throw new Error('chunk '+response.status);state=await response.json();}
      $('uploadFileProgress').style.width='100%';transferComplete=true;message('上传完成，正在识别编码并转换为UTF-8…');const ready=await app().api('/files/uploads/'+state.id+'/complete?prepareOnly=true','POST');selectionVersion++;job=ready;resetTaskDefaults();lastSeenId=job.id;sessionStorage.removeItem(slot);app().setResultsView('data');message(file.name+' · '+(file.size/1048576).toFixed(2)+'MiB · '+(job.headerEncoding||'UTF-8')+' · 就绪');await tick();
    }catch(error){message(error.name==='AbortError'?'上传已暂停；重选同一文件可从服务端提交偏移继续。':transferComplete?error.message+'。请修正数据后重新选择文件。':'上传未完成，可重选同一文件恢复。',true);}
    finally{uploading=false;controller=null;controls();}
  }
  let previewCacheTask='';const categoryPreviewCache=new Map();
  function cacheCategoryPreview(category,rows){if(categories.includes(category))categoryPreviewCache.set(category,{...rows,rows:boundedPreviewRows(rows)});}
  function resetCategoryPreviewCache(id){if(previewCacheTask===id)return;previewCacheTask=id;categoryPreviewCache.clear();for(const category of categories)categoryPreviewCache.set(category,{preview:true,rows:[],queryMs:0});}
  function showCachedCategory(){if(!job)return;resetCategoryPreviewCache(app().epoch+'/'+job.id);const rows=!resultQuery?categoryPreviewCache.get($('dataFileCategory').value||'all'):null;if(rows)renderPreviewPage(rows);else $('dataFileRows').replaceChildren();}
  function renderPreviewPage(rows){
        const elements=boundedPreviewRows(rows).map(item=>{const tr=document.createElement('tr');for(const value of [item.lineNumber,(item.account||'')+(item.truncated&&!item.password?'…':''),(item.password||'')+(item.truncated&&item.password?'…':''),label(item.status),item.verificationElapsedMs?`${item.verificationElapsedMs} ms`:`—`,item.srpComputeMicroseconds?`${(item.srpComputeMicroseconds/1000).toFixed(3)} ms`:`—`,item.timeoutCount||0,shortDeviceId(item.deviceId),item.deviceModel||'—',item.deviceOsVersion||'—',item.deviceMaxUses?`${item.deviceUsed}/${item.deviceMaxUses}`:'—',item.httpStatus??'—',item.businessCode||'—',stageText(item.stage),displayText(item.reason||item.detail||'—'),displayText(item.appleRawReason||'—'),displayText(item.timeoutDetail||'—')]){const td=document.createElement('td');td.textContent=String(value);tr.append(td);}return tr;});
        if(!elements.length){const tr=document.createElement('tr'),td=document.createElement('td');td.colSpan=17;td.className='empty';td.textContent=rows.liveCache?'当前分类暂无已返回结果。':'暂无匹配结果。';tr.append(td);elements.push(tr);} $('dataFileRows').replaceChildren(...elements);
        const pages=Math.max(1,Math.ceil(rows.total/100));if(rows.preview){page=1;$('dataFilePage').textContent=rows.liveCache?'实时分类缓存':'仅预览100条';$('resultCount').textContent=`${rows.liveCache?'实时分类缓存':'预览'} ${Math.min(100,rows.rows.length)}/100 条${rows.hasMore?'（还有更多）':''} · 更多结果请输入完整邮箱查询`;$('dataFilePrevious').disabled=$('dataFileNext').disabled=true;}else if(rows.liveCache){page=1;$('dataFilePage').textContent='实时缓存';$('resultCount').textContent=`实时缓存 ${rows.total.toLocaleString()}/${rows.liveCapacity.toLocaleString()} 条 · 累计返回 ${rows.returnedTotal.toLocaleString()} · 查询${rows.queryMs.toFixed(1)}ms`;$('dataFilePrevious').disabled=$('dataFileNext').disabled=true;}else{$('dataFilePage').textContent=`第 ${page.toLocaleString()} / ${pages.toLocaleString()} 页`;$('resultCount').textContent=`筛选 ${rows.total.toLocaleString()} 行 · 每页100 · 查询${rows.queryMs.toFixed(1)}ms`;$('dataFilePrevious').disabled=page<=1;$('dataFileNext').disabled=page>=pages;}
  }
  // Independent single-flight read. A slow preview must never hold the status gate.
  async function previewTick(){
    if(previewPolling||clearing||!app()?.loggedIn||epoch!==app().epoch||!visible()||!job)return;
    const view=job,requestEpoch=app().epoch,requestSelection=selectionVersion,askedVersion=previewVersion;
    const category=$('dataFileCategory').value||'all',next=`${view.id}/${view.state}/${view.rowsCommitted}/${view.rowsFinished||0}/${page}/${category}/${resultQuery}`;
    if(stamp===next)return;
    previewPolling=true;const asked=page,askedCategory=category,askedQuery=resultQuery;
    const current=()=>requestEpoch===app().epoch&&app().loggedIn&&!clearing&&visible()&&requestSelection===selectionVersion&&job?.id===view.id&&askedVersion===previewVersion&&asked===page&&askedQuery===resultQuery&&askedCategory===($('dataFileCategory').value||'all');
    try{
      const rows=await app().api(`/files/${view.id}/rows?page=1&size=100&category=${category}&preview=true&query=${encodeURIComponent(askedQuery)}`);
      if(!current())return;
      if(!askedQuery)cacheCategoryPreview(category,rows);
      renderPreviewPage(rows);stamp=next;
    }catch{if(current())message('表格预览读取失败；状态刷新继续，下轮重试。',true);}
    finally{previewPolling=false;}
  }
  async function tick(){
    if(app()&&epoch!==app().epoch){finishExportCategoryChoice();epoch=app().epoch;resetCategoryPreviewCache('');categoryPreviewCache.clear();resultQuery='';$('resultEmail').value='';job=null;lastSeenId='';exportJob=null;exportKey='';downloadSent=false;page=1;stamp='';if(!app().loggedIn){controller?.abort();sessionStorage.removeItem(slot);}if(visible()){app().showFileSummary(null);$('dataFileRows').replaceChildren();}}
    if(!app()?.loggedIn){updatePhase(null);controls();return;}if(polling||clearing)return;polling=true;const requestEpoch=app().epoch,requestSelection=selectionVersion;
    try{
      const view=await app().api('/files/current');if(requestSelection!==selectionVersion||requestEpoch!==app().epoch||!app().loggedIn||clearing)return;
      if(exportChoosing&&(view?.id!==job?.id||view?.state==='Running'))finishExportCategoryChoice();
      // A restarted backend has no current task. Do not leave the previous process's results on screen.
      if(!view){job=null;lastSeenId='';exportJob=null;exportKey='';downloadSent=false;resetCategoryPreviewCache('');categoryPreviewCache.clear();previewVersion++;stamp='';app().showFileSummary(null);updatePhase(null);$('dataFileRows').replaceChildren();$('dataFileName').textContent='未选择文件';$('dataFileStats').textContent='请选择TXT';$('dataFilePerf').textContent='';$('dataFileCounts').textContent='';$('fileExportStatus').hidden=true;return;}
      job=view;resetCategoryPreviewCache(requestEpoch+'/'+view.id);if(view.useDevicePool&&view.state==='Running'){$('deviceMaxUses').value=String(view.deviceMaxUses);$('deviceCooldownSeconds').value=String((view.deviceCooldownMs||0)/1000);}
      if(lastSeenId!==view.id){lastSeenId=view.id;page=1;stamp='';app().setResultsView('data');}
      if(!visible())return;app().showFileSummary(view);updatePhase(view);const returned=validatingCount(view),pct=view.validationStarted&&Math.max(view.rowsRead??view.totalRows??0,returned)>0?returned/Math.max(view.rowsRead??view.totalRows??0,returned)*100:view.totalBytes?view.bytesRead/view.totalBytes*100:view.state==='Completed'?100:0;
      const validating=view.validationStarted===true,prepared=view.mode==='PreflightOnly_NoBusinessValidation';$('proxyPoolHint').textContent=view.lowIpMode?'低IP模式：目标200；低于100按缺口补池；入口故障立即本地删除，无故障隔离；其他正常Worker可沿用；约30秒提前换批，业务503只换IP。':'多IP模式：目标等于并发；入口故障立即本地删除，无故障隔离；其他正常Worker可沿用；约30秒提前换批，业务503只换IP。';$('proxyPoolStatus').textContent=view.proxyFlow?`${view.lowIpMode?'低IP模式':'多IP模式'} · IP池状态：可用 ${(view.proxyPoolUsable||0).toLocaleString()}/${(view.proxyPoolTarget||0).toLocaleString()} · 补池线 ${(view.proxyPoolUsable||0).toLocaleString()}/${(view.proxyPoolRefillFloor||100).toLocaleString()} · 总保留 ${(view.proxyPoolRetained??view.proxyPoolAvailable??0).toLocaleString()} · 排空 ${(view.proxyPoolDraining||0).toLocaleString()} · 换批 ${(view.proxyPoolRotations||0).toLocaleString()} · 冷却 ${(view.proxyPoolCooling||0).toLocaleString()} · 入口故障 ${(view.proxyEntryFailures||0).toLocaleString()} · 已删除 ${(view.proxyPoolEvicted||0).toLocaleString()} · 业务超时 ${(view.businessTimeouts||0).toLocaleString()} · ${view.proxyPoolState||''}${view.state==='Running'&&(view.proxyPoolUsable||0)===0?' · 全部线程等待补池':''} ${view.proxyPoolError||''}`:'IP池状态：未启用代理';$('dataFileName').textContent=view.name+' · '+(validating?(view.state==='Running'?(view.stopping?'停止中（等待在途账号完成）':view.paused?'已暂停（可继续/终止）':'验证中'):view.state==='Completed'?'验证完成':view.state==='Cancelled'?'验证已停止':'验证未完成'):(prepared?'快速可读性检查通过，等待开始验证':view.state==='Running'?'扫描中':view.state==='Completed'?'文件已就绪':'扫描已停止'));
      if(!exporting()){$('dataFileProgress').style.width=Math.min(100,pct)+'%';$('progressTrack').setAttribute('aria-valuenow',String(Math.min(100,pct)));}
      $('speedCaption').hidden=true;$('speedCaption').textContent='';
      $('dataFileStats').textContent=`${pct.toFixed(1)}% · 已读入 ${(view.rowsRead??view.rowsCommitted).toLocaleString()} 行 · 已返回 ${(validating?returned:0).toLocaleString()} 行`+(validating?` · 已入表 ${(view.rowsCommitted||0).toLocaleString()} · 等待前序 ${(view.resultsAwaitingCommit||0).toLocaleString()}`+(view.rowsRecovered>0?` · 占位 ${view.rowsRecovered.toLocaleString()}（未回传，可重跑）`:'')+'':' · 尚未开始验证');if(prepared){$('dataFileStats').textContent=`${view.name} · ${(view.totalBytes/1048576).toFixed(2)}MiB · 已登记，账号行尚未读取`;}
      const activeStages=Object.entries(view.activeStages||{}).slice(0,5).map(([name,count])=>`${displayText(name)}:${count}`).join(' / ');
      $('dataFilePerf').textContent=(validating?`SRP ${view.srpBackend||'.NET BigInteger'} · 并发${view.inFlight}/${view.concurrency} · 预读窗口${(view.queueCapacity||100000).toLocaleString()} · 设备注册${view.deviceRegistering||0}/使用${view.deviceLeased||0}/空闲${view.deviceIdle||0}${activeStages?' · 当前阶段 '+activeStages:''} · 已跳过 ${(view.accountsSkipped||0).toLocaleString()}（成功账号重复） · 峰值${view.peakInFlight} · CPU均值${view.cpuAveragePercent.toFixed(2)}% · `:prepared?'点击开始验证后按可用内存自适应预读（最低10万行；高内存最多1亿行并尽量提前读到文件结束） · ':'仅解析文件 · ')+`内存${(view.workingSetBytes/1048576).toFixed(1)}MiB · 索引${(view.resultIndexBytes/1048576).toFixed(1)}MiB`;
      $('dataFileCounts').textContent=!validating?'':[view.latestIssue?`最新重试${view.latestIssueRow?`第${view.latestIssueRow}行`:''}：${displayText(view.latestIssue)}`:'',view.state==='Running'?'瞬时代理/公共头异常只重试当前 Worker，任务继续。':displayText(view.error||'')].filter(Boolean).join(' · ');
      previewTick();
    }catch{if(requestSelection===selectionVersion&&requestEpoch===app().epoch&&app().loggedIn&&!clearing)message('状态读取超时或失败；保留上次成功数值，下轮重试。',true);}finally{polling=false;controls();}
  }
  async function downloadExport(){if(!exportJob||exportJob.state!=='Completed'||downloadSent)return;const requestEpoch=app().epoch;downloadSent=true;try{const ticket=await app().api('/file-exports/'+exportJob.id+'/download-ticket','POST');if(requestEpoch!==app().epoch||!app().loggedIn)return;const link=document.createElement('a');link.href=ticket.url;link.download=exportJob.name||'';link.click();message(exportJob.rejectedRows>0?`已导出有效结果；不完整数据 ${exportJob.rejectedRows.toLocaleString()} 行已单列到ZIP异常行清单。`:exportJob.name?.toLowerCase().endsWith('.zip')?'已导出所选结果分类：ZIP内每类一个UTF-8 TXT。':'已导出结果：UTF-8 TXT，每行账号----密码。');}catch{downloadSent=false;message('下载未开始，请再次点击导出。',true);}}
  async function exportTick(){if(!exportJob||exportPolling||!app()?.loggedIn)return;exportPolling=true;const requestEpoch=app().epoch;try{const view=await app().api('/file-exports/'+exportJob.id);if(requestEpoch!==app().epoch||!app().loggedIn)return;exportJob=view;if(visible()){$('exportFileStatus').hidden=false;$('exportFileStatus').textContent=`导出 ${view.state} · ${view.percent.toFixed(1)}% · ${view.rowsWritten.toLocaleString()}/${view.totalRows.toLocaleString()}行 · ${(view.bytesWritten/1048576).toFixed(1)}MiB`;if(view.state==='Running')$('exportFileProgress').style.width=view.percent+'%';}if(view.state==='Completed')await downloadExport();}catch{message('导出状态读取失败。',true);}finally{exportPolling=false;controls();}}
  $('exportDataFile').addEventListener('click',async()=>{
    if(!visible()||!app()?.loggedIn||!job||job.state==='Running'||exporting()||exportChoosing)return;
    const selected=job,category=$('dataFileCategory').value||'all',requestEpoch=app().epoch,requestSelection=selectionVersion;
    const current=()=>app()?.loggedIn&&app().epoch===requestEpoch&&selectionVersion===requestSelection&&job?.id===selected.id&&job.state!=='Running'&&!clearing;
    exportChoosing=true;controls();
    try{
      const excluded=category==='all'?await chooseExportCategories(selected):[];
      if(excluded===null||!current())return;
      const key=`${selected.id}/${category}/${selected.rowsCommitted}/${excluded.join(',')}`;
      if(exportKey===key&&exportJob?.state==='Completed'){downloadSent=false;await downloadExport();return;}
      const excludeQuery=excluded.length?'&exclude='+encodeURIComponent(excluded.join(',')):'';
      const next=await app().api('/files/'+selected.id+'/exports?category='+category+'&format='+exportFormat(category)+excludeQuery,'POST');
      if(!current())return;exportKey=key;downloadSent=false;exportJob=next;await exportTick();
    }catch{message('导出未开始，请先完成/停止任务并检查磁盘。',true);}
    finally{exportChoosing=false;controls();}
  });
  $('detailsExportButton').addEventListener('click',async()=>{if(!visible()||!job||job.state==='Running'||exporting()||exportChoosing)return;const category=$('dataFileCategory').value||'all',key=`${job.id}/${category}/${job.rowsCommitted}/details`;try{if(exportKey===key&&exportJob?.state==='Completed'){downloadSent=false;await downloadExport();return;}exportKey=key;downloadSent=false;exportJob=await app().api('/files/'+job.id+'/exports?category='+category+'&format='+'details','POST');controls();exportTick();}catch{message('导出未开始，请先完成/停止任务并检查磁盘。',true);}});
  $('cancelFileScan').addEventListener('click',async()=>{if(!visible())return;try{if(exporting())await app().api('/file-exports/'+exportJob.id+'/cancel','POST');else if(job)await app().api('/files/'+job.id+'/cancel','POST');tick();exportTick();}catch{message('停止未确认。',true);}});
  $('resultEmailSearch').addEventListener('click',()=>{const input=$('resultEmail').value.trim();if(!validPreviewEmail(input)){message('请输入完整邮箱，不支持模糊查询；留空可恢复预览。',true);return;}resultQuery=input;previewVersion++;page=1;stamp='';$('dataFileRows').replaceChildren();previewTick();});$('resultEmail').addEventListener('keydown',e=>{if(e.key==='Enter'){e.preventDefault();$('resultEmailSearch').click();}});
  $('dataFileCategory').addEventListener('change',()=>{if(!visible())return;previewVersion++;page=1;stamp='';showCachedCategory();previewTick();});$('dataFilePrevious').addEventListener('click',()=>{if(!visible())return;previewVersion++;page=Math.max(1,page-1);stamp='';previewTick();});$('dataFileNext').addEventListener('click',()=>{if(!visible())return;previewVersion++;page++;stamp='';previewTick();});
  async function start(){if(exportChoosing||clearing||starting||!job||job.state==='Running'||exporting())return;starting=true;controls();try{if(job.validationStarted===true){const repeated=await app().api('/files/'+job.id+'/repeat','POST');selectionVersion++;job=repeated;$('dataFileCategory').value='all';page=1;stamp='';$('dataFileRows').replaceChildren();}const useProxy=true;const settings=app().currentSettings();if(useProxy){if(!settings.sourceUrl)throw new Error('请填写代理API；SOCKS5默认启用。');await app().api('/proxy-api/settings','POST',settings);}message(useProxy?(settings.lowIpMode?'正在提取目标200个IP；入口故障立即本地删除，约30秒提前换批，业务503仅换IP…':`正在提取目标${Number($('concurrency').value).toLocaleString()}个IP；入口故障立即本地删除，约30秒提前换批，业务503仅换IP…`):'正在启动验证…');const started=await app().api('/files/'+job.id+'/simulate','POST',{keepPreparingDevices:true,startRow:Number($('startRow').value),publicHeadersThroughProxy:$('publicHeadersThroughProxy').checked,publicHeaderReuse:Number($('publicHeaderReuse').value),proxyMaxUses:0,lowIpMode:$('lowIpMode').checked,concurrency:Number($('concurrency').value),useProxyFlow:useProxy,validateRowFormat:false,debugMode:$('debugMode').checked,skipAfterAccountSuccess:$('skipAfterAccountSuccess').checked,useDevicePool:true,deviceMaxUses:Number($('deviceMaxUses').value),deviceCooldownSeconds:Number($('deviceCooldownSeconds').value),proxyTtlSeconds:60});selectionVersion++;job=started;lastSeenId=job.id;page=1;stamp='';message(useProxy?`验证已从第${job.startRow||1}行开始。`:'验证已开始（不连接代理）。');tick();}catch(error){message('未开始：'+error.message,true);}finally{starting=false;controls();}}
  $('clearDataButton').addEventListener('click',async()=>{
    if(clearing||uploading||starting||exportChoosing||exporting()||job?.state==='Running')return;
    if(!window.confirm('此手动操作将永久删除 data/tasks 下的任务结果及上传、导出缓存和调试日志。命令行将无法再导出这些任务。外部原始TXT及代理设置保留；此操作不可撤销，是否继续？'))return;
    clearing=true;selectionVersion++;controls();
    try{await app().api('/files/clear','POST',{confirm:true});resetCategoryPreviewCache('');categoryPreviewCache.clear();selectionVersion++;job=null;lastSeenId='';exportJob=null;exportKey='';downloadSent=false;page=1;stamp='';sessionStorage.removeItem(slot);app().showFileSummary(null);updatePhase(null);$('dataFileRows').replaceChildren();$('resultsHeading').textContent='当前任务结果';$('dataFileName').textContent='未选择文件';$('dataFileStats').textContent='请选择TXT';$('dataFilePerf').textContent='';$('dataFileCounts').textContent='';$('proxyPoolStatus').textContent='IP池状态：未启动（目标200；补满后低于100才补池）';$('dataFilePage').textContent='第1页';$('resultCount').textContent='0行';$('dataFilePrevious').disabled=$('dataFileNext').disabled=true;$('dataFileProgress').style.width='0%';$('exportFileStatus').hidden=true;message('清理完成：任务结果与缓存已删除；外部TXT与代理设置保留。');}
    catch{message('清理未完成：请先停止任务/上传/导出并检查权限。',true);}finally{clearing=false;controls();}
  });
  $('pauseButton').addEventListener('click',async()=>{if(!job||job.state!=='Running')return;try{job=await app().api('/files/'+job.id+(job.paused?'/resume':'/pause'),'POST');message(job.paused?'已暂停：不再领取新账号；已领取线程继续完成并入库。':'已继续当前任务。');controls();tick();}catch{message('暂停/继续未确认，请刷新。',true);}});
  $('testButton').addEventListener('click',start);
  $('chooseDataFile').addEventListener('click',()=>{$('dataFileInput').value='';$('dataFileInput').click();});$('dataFileInput').addEventListener('change',()=>{const file=$('dataFileInput').files?.[0];if(file)upload(file);});$('pauseDataUpload').addEventListener('click',()=>controller?.abort());
  const drop=$('dataFileDrop');drop.addEventListener('dragover',e=>{e.preventDefault();});drop.addEventListener('drop',e=>{e.preventDefault();if(e.dataTransfer.files.length===1)upload(e.dataTransfer.files[0]);else message('一次选择一个TXT。',true);});drop.addEventListener('click',()=>{$('dataFileInput').value='';$('dataFileInput').click();});

  activate();setInterval(()=>{tick();previewTick();exportTick();},1000);controls();
})();
