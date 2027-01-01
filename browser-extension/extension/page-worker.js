/* 网页阅读和输入框各自授权，共用直连调度。会话存储只保存授权及计数。 */
const pageSlot=(tab,kind)=> (kind==='input'?'ftInput.':'ftPage.')+tab;
const pageFlights=new Map();
const inputFlights=new Map();
const siteRuleStore=chrome.storage.local;

async function glossaries(){
  const saved=(await siteRuleStore.get(FTGlossary.key))[FTGlossary.key];
  return Object.fromEntries(FTGlossary.sources.map(source=>[source,saved?.[source]||FTGlossary.empty()]));
}
async function changeGlossary({source,version,enabled,text}){
  const parsed=FTGlossary.parse(source,text);
  if(parsed.error)return fail('bad');
  if(typeof enabled!=='boolean')return fail('bad');
  const profiles=await glossaries(),prior=profiles[source];
  if(version!==prior.version)return fail('stale');
  if(enabled===prior.enabled&&JSON.stringify(parsed.entries)===JSON.stringify(prior.entries))
    return {ok:true,profile:prior};

  // 与首次授权、送译、回包检查共用串行队列。撤销本语向授权同时清除页面内存和旧译文。
  await revokePageRuns(run=>run.kind==='page'&&run.source===source);
  const profile={version:crypto.randomUUID(),enabled,entries:parsed.entries};
  profiles[source]=profile;
  await siteRuleStore.set({[FTGlossary.key]:profiles});
  return {ok:true,profile};
}
async function revokePageRuns(matches){
  for(const [key,run] of Object.entries(await store.get(null))){
    if(/^ft(?:Page|Input)\.\d+$/.test(key)&&run&&matches(run))await stopPage(run.tab,run.id,run.kind);
  }
}
const reservedChars=runId=>[...(pageFlights.get(runId)?.values()||[])].reduce((total,n)=>total+n,0);

async function siteRules(){
  const {key,normalize}=FTSiteRules;
  const result=(await siteRuleStore.get(key))[key];
  return Array.isArray(result)?result.map(normalize).filter(Boolean):[];
}
async function siteContext(tab){
  if(!Number.isInteger(tab))return null;
  const live=await chrome.tabs.get(tab).catch(()=>null);
  return live?.active&&core.pageKey(live.url)?FTSiteRules.policy(await siteRules(),live.url):null;
}
// 弹窗只允许修改当前域名的开关和范围，不覆盖路径、选择器或父域规则。
// 与选项页共用串行队列。旧弹窗不能覆盖其它窗口刚刚保存的偏好。
async function savePopupSettings(m){
  const key=FTServices.key;
  const next=FTServices.normalize(m.preferences),prior=FTServices.normalize(m.previous);
  if(!next||!prior)return fail('bad');
  const stored=(await siteRuleStore.get(key))[key];
  const current=FTServices.normalize(stored)||FTServices.defaults();
  if(JSON.stringify(prior)!==JSON.stringify(current))return fail('stale');
  const changes=JSON.stringify(next)===JSON.stringify(current)&&(!stored||FTServices.normalize(stored))?{}:{[key]:next};
  if(m.site){
    const policy=await siteContext(m.tab);
    if(!policy||policy.host!==m.site.host||policy.rule.host&&policy.rule.host!==policy.host||
      JSON.stringify(policy.rule)!==JSON.stringify(m.site.before))return fail('stale');
    const rule={...policy.rule,host:policy.host,subdomains:!!policy.rule.subdomains,
      scope:m.site.scope??policy.rule.scope,mode:m.site.mode,input:m.site.input};
    if(rule.mode===policy.rule.mode&&rule.scope===policy.rule.scope&&rule.input===policy.rule.input&&
       !Object.keys(changes).length)return {ok:true};
    const saved=await changeSiteRule({op:'site-save',rule,before:policy.rule},changes);
    if(!saved.ok)return saved;
  }else if(Object.keys(changes).length)await siteRuleStore.set(changes);
  if(prior.providers.page!==next.providers.page)await revokePageRuns(run=>run.floating);
  return {ok:true};
}
async function changeSiteRule(m,changes={}){
  const updating=m.op==='site-save';
  const entry=updating?FTSiteRules.normalize(m.rule):null;
  const host=updating?entry?.host:FTSiteRules.host(m.host);
  if(!host)return fail('bad');
  const before=await siteRules();
  if(JSON.stringify(FTSiteRules.resolve(before,host))!==JSON.stringify(m.before))return fail('stale');
  const after=before.filter(rule=>rule.host!==host);
  if(entry)after.push(entry);
  if(!entry && before.length===after.length)return {ok:true};
  after.sort((a,b)=>a.host.localeCompare(b.host,'en'));

  // 规则修改和送译许可使用同一个串行队列，先撤销受影响的会话，再持久化。无需查看未授权的普通标签。
  for(const [key,run] of Object.entries(await store.get(null))){
    if(!/^ft(?:Page|Input)\.\d+$/.test(key)||!run)continue;
    const url=(await chrome.tabs.get(run.tab).catch(()=>null))?.url;
    const previous=FTSiteRules.policy(before,url),next=FTSiteRules.policy(after,url);
    function reading(rule){
      return run.kind==='input'?[rule.input]:[rule.scope,rule.bodySelectors,rule.excludeSelectors];
    }
    if(!next||next.pathBlocked||previous.rule.mode!==next.rule.mode||
       JSON.stringify(reading(previous.rule))!==JSON.stringify(reading(next.rule))){
      await stopPage(run.tab,run.id,run.kind);
    }
  }
  await siteRuleStore.set({...changes,[FTSiteRules.key]:after});
  return {ok:true};
}
chrome.tabs.onActivated.addListener(({tabId,windowId})=>{
  // 即使很快切回，失去前台期间的输入框请求也不能继续回填。
  for(const flight of inputFlights.values()){
    if(flight.windowId===windowId && flight.tab!==tabId)flight.abort.abort();
  }
});
async function pageRun(tab,kind='page'){
  const key=pageSlot(tab,kind);
  return (await store.get(key))[key];
}
const savePage=run=>store.set({[pageSlot(run.tab,run.kind)]:run});
async function stopPage(tab,expected,kind='page'){
  const run=await pageRun(tab,kind);
  if(!run || expected && run.id!==expected)return {ok:true};
  for(const abort of pageFlights.get(run.id)?.keys()||[])abort.abort();
  await store.remove(pageSlot(tab,kind));
  const op=kind==='input'?'clear-input':'clear';
  if(run.doc)void chrome.tabs.sendMessage(tab,{op,id:run.id},{documentId:run.doc}).catch(()=>{});
  return {ok:true};
}
const pageDisplays=new Set(['dual','target','source']);
async function displayPage(tab,display,expected){
  if(!pageDisplays.has(display))return fail('bad');
  const run=await pageRun(tab);
  if(!run?.doc||(expected&&run.id!==expected)||!(await chrome.tabs.get(tab)).active||Date.now()>=run.until)return fail('off');
  try {
    const result=await chrome.tabs.sendMessage(tab,{op:'page-display',id:run.id,display},{documentId:run.doc});
    if(!result?.ok)return fail('off');
    run.display=display;
    if(display!=='source')run.resumeDisplay=display;
    await savePage(run);
    return result;
  }catch{return fail('off');}
}
async function beginPage(tab,source,provider,scope='site',kind='page',display='dual',fast=false,float=null){
  if(!Number.isInteger(tab) || !['en','zh'].includes(source) || !FTDirect.known(provider) ||
     !['site','main','all','tools'].includes(scope)||!['dual','target'].includes(display))return fail('bad');
  const pending=await serial(async()=>{
    const live=await chrome.tabs.get(tab),digest=await pageHash(live.url,'page');
    const policy=FTSiteRules.policy(await siteRules(),live.url);
    if(!live.active || !digest || !policy)return fail('page');
    if(float&&(!floatMatches(float,live)||!await floatChoiceIsCurrent(source,provider)))return fail('off');
    const {rule,pathBlocked}=policy;
    if(rule.mode==='off')return fail('site-off');
    if(pathBlocked)return fail('site-path');
    await stopPage(tab,undefined,kind);
    const run={tab,kind,provider,source,scope:scope==='site'?rule.scope:scope,digest,
      previewOnly:kind==='input'&&rule.input==='preview',id:crypto.randomUUID(),until:Date.now()+8000,sent:0};
    if(float)run.floating=true;
    if(kind==='page'){
      run.display=run.resumeDisplay=display;
      run.glossaryVersion=(await glossaries())[source].version;
      run.bodySelectors=rule.bodySelectors;
      run.excludeSelectors=rule.excludeSelectors;
    }
    await savePage(run);
    return {ok:true,run};
  });
  if(!pending.ok)return pending;
  const {run}=pending,input=kind==='input';
  let error='injection';
  try{
    const shared=['core.js','float-brand.js','result-card-style.js','result-card.js'];
    const files=input?[...shared,'input.js']:[...shared,'reader-tools.js','reader.js'];
    // 网页脚本晚于正文加载时，不阻塞其他标签的授权、停止和送译。
    const [injected]=await withDeadline(chrome.scripting.executeScript({
      target:float?{tabId:tab,documentIds:[float.documentId]}:{tabId:tab,frameIds:[0]},files,injectImmediately:true
    }),4500);
    if(!injected?.documentId||float&&float.documentId!==injected.documentId)throw Error();
    error='page-connection';
    const delivery=await serial(async()=>{
      const current=await pageRun(tab,kind),live=await chrome.tabs.get(tab).catch(()=>null);
      if(current?.id!==run.id || Date.now()>=run.until || !live?.active || await pageHash(live.url,'page')!==run.digest)
        return null;
      if(float&&(!floatMatches(float,live)||!await floatChoiceIsCurrent(source,provider)))return null;
      run.doc=injected.documentId;
      run.until=Date.now()+ttl;
      await savePage(run);
      const grant={...publicGrant(run),fast,floating:!!float,scope:run.scope,bodySelectors:run.bodySelectors||[],
        excludeSelectors:run.excludeSelectors||[],previewOnly:run.previewOnly};
      const message={op:input?'read-input':'read-page',grant};
      return {reply:withDeadline(chrome.tabs.sendMessage(tab,message,{documentId:run.doc}),2500).catch(()=>null)};
    });
    if((await delivery?.reply)?.ok)return {ok:true};
  }catch{}
  await serial(()=>stopPage(tab,run.id,kind));
  return fail(error);
}
async function cancelInput(m,s){
  const run=await pageRun(s.tab.id,'input');
  const pending=inputFlights.get(m.id);
  if(run?.id===m.id && run.doc===s.documentId && pending?.request===m.request)pending.abort.abort();
  return {ok:true};
}
async function translatePage(m,s){
  const {lines}=m;
  const input=m.kind==='input';
  if(!Array.isArray(lines)||!lines.length||lines.length>8||new Set(lines).size!==lines.length ||
     lines.some(t=>typeof t!=='string'||!t||t.length>1200||
       (input?!t.trim()||/[\u0000-\u0008\u000b-\u001f\u007f]/.test(t)||!t.isWellFormed():core.clean(t)!==t)))
    return fail('bad');
  if(!Number.isSafeInteger(m.request)||m.request<1||input&&lines.length!==1)return fail('bad');
  const chars=lines.reduce((n,t)=>n+t.length,0);
  if(chars>1600)return fail('bad');
  const permit=await serial(async()=>{
    const run=await pageRun(s.tab.id,m.kind);
    if(!run?.doc || run.id!==m.id || Date.now()>=run.until || !await match(run,s))return fail('off');
    if(run.failure)return fail(run.failure);
    if(run.scope==='tools'&&m.quick!==true)return fail('bad');
    const tab=input||m.quick===true?await chrome.tabs.get(run.tab):null;
    if(tab&&(lines.length!==1||!tab.active))
      return {ok:false,error:'busy',wait:110};
    if(lines.some(t=>core.language(t)!==run.source))return fail('bad');
    const profile=input?FTGlossary.empty():(await glossaries())[run.source];
    if((run.glossaryVersion||'')!==profile.version)return fail('off');
    // 只有本次待译片段的上下文和临时编号进入直连请求。原文仍用于授权复核、去重和重排。
    const rows=FTGlossary.prepare(lines,profile,run.source);
    const remote=rows.filter(row=>row.remote).map(row=>row.remote);
    const remoteChars=remote.reduce((total,line)=>total+line.length,0);
    const pending=pageFlights.get(run.id)||new Map();
    if(pending.size>=(input?1:2))
      return {ok:false,error:'busy',wait:110};
    if(remoteChars&&run.sent+reservedChars(run.id)+remoteChars>24000)return fail('direct-budget');
    const abort=new AbortController();
    pending.set(abort,remoteChars);pageFlights.set(run.id,pending);
    if(input)inputFlights.set(run.id,{request:m.request,abort,tab:run.tab,windowId:tab.windowId});
    return {ok:true,run,abort,pending,rows,remote,remoteChars};
  });
  if(!permit.ok)return permit;
  const {run,abort,pending,rows,remote,remoteChars}=permit;
  let release;
  try{
    if(remote.length){
      release=await translationSlot(run.tab,abort.signal);
      if(!release)return fail('off');
    }
    // 等待调度期间，段落可能移入免译容器，选区也可能失焦。先请授权文档核对当前批次。
    const confirmed=await withDeadline(chrome.tabs.sendMessage(run.tab,
      {op:input?'input-valid':'page-valid',id:run.id,request:m.request},{documentId:run.doc}),2500).catch(()=>null);
    if(!confirmed)return fail(abort.signal.aborted?'off':'page-connection');
    const delivery=await serial(async()=>{
      const current=await pageRun(run.tab,run.kind);
      const rules=await siteRules();
      const tab=await chrome.tabs.get(run.tab).catch(()=>null);
      const policy=FTSiteRules.policy(rules,tab?.url);
      const allowed=current?.id===run.id&&Date.now()<current.until&&!current.failure&&policy&&
        policy.rule.mode!=='off'&&!policy.pathBlocked&&await match(current,s,tab);
      if(!allowed||abort.signal.aborted||!confirmed?.ok||(input||m.quick===true)&&!tab.active)
        return {error:allowed&&!input&&!abort.signal.aborted?'stale':'off'};
      if(run.floating&&!await floatChoiceIsCurrent(run.source,run.provider))return {error:'off'};
      if(!remote.length)return {result:{ok:true,out:[]}};
      // 预留只计在线项。通过复核后才转入已发计数，服务失败不退回这笔计数。
      current.sent+=remoteChars;
      current.sentRequests=(current.sentRequests||0)+1;
      await savePage(current);
      // 保存计数期间还可能导航或失去前台。实际送译前再核对实时标签，废弃批次撤回计数。
      const latest=await chrome.tabs.get(run.tab).catch(()=>null);
      const floatingAllowed=!run.floating||await chrome.permissions.contains({origins:floatOrigins})&&!latest?.incognito;
      if(!floatingAllowed||abort.signal.aborted||!latest?.url||core.pageKey(latest.url,true)!==core.pageKey(tab.url,true)||
         FTSiteRules.policy(rules,latest.url)?.pathBlocked||(input||m.quick===true)&&!latest.active){
        current.sent-=remoteChars;
        current.sentRequests--;
        await savePage(current);
        return {error:'off'};
      }
      pending.set(abort,0);
      return {result:FTDirect.request(run.provider,run.source,remote,abort.signal,9000,true,input?false:'page')};
    });
    if(delivery.error)return fail(delivery.error);
    const result=await delivery.result;
    return await serial(async()=>{
      const live=await pageRun(s.tab.id,m.kind);
      if(live?.id!==run.id || Date.now()>=live.until || !await match(live,s))return fail('off');
      if(input && !(await chrome.tabs.get(run.tab)).active)return fail('off');
      if(run.floating&&!await floatChoiceIsCurrent(run.source,run.provider))return fail('off');
      if(abort.signal.aborted)return fail(live.failure||'off');
      if(['limit','provider-denied','provider-http'].includes(result.error)){
        live.failure=result.error;
        await savePage(live);
        for(const active of pending.keys())if(active!==abort)active.abort();
      }
      if(input)return result;
      const rejected=result.error==='page-rejected'&&remote.length>1?lines.filter((_,i)=>rows[i].remote):[];
      if(!result.ok&&remote.length===lines.length&&!rejected.length)return result;
      let index=0;
      const out=rows.map(row=>{
        if(!row.remote)return row.local;
        const value=result.out?.[index++]??null;
        return row.restore?row.restore(value):value;
      });
      const termRows=rows.map((row,i)=>!!out[i]&&row.hits>0);
      const terms=rows.reduce((n,row,i)=>n+(termRows[i]?row.hits:0),0);
      return {ok:true,out,termRows,terms,
        rejected,remoteRows:remote.length,remoteOk:remote.length>0&&result.ok,chars:remoteChars,
        ms:result.ms||0,partialError:result.error};
    });
  }finally{
    pending.delete(abort);
    if(!pending.size)pageFlights.delete(run.id);
    if(input)inputFlights.delete(run.id);
    release?.();
  }
}
