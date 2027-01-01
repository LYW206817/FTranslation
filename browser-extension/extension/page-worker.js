/* 网页阅读和输入框各自授权，共用直连调度。会话存储只保存授权及计数。 */
const pageSlot=(tab,kind)=> (kind==='input'?'ftInput.':'ftPage.')+tab;
const pageFlights=new Map();
const inputFlights=new Map();
const pageNavigationChecks=new Map();
const siteRuleStore=chrome.storage.local;
const usesPageGlossary=run=>run.kind==='page'&&FTGlossary.sources.includes(run.source)&&
  (run.target??core.defaultTarget(run.source))===core.defaultTarget(run.source);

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
  await revokePageRuns(run=>run.source===source&&usesPageGlossary(run));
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
  if(m.generation&&!FTAccount.matches(m.generation))return fail('off');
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
  if(prior.theme!==next.theme){
    for(const [key,run] of Object.entries(await store.get(null))){
      if(/^ft(?:Input|Page)\.\d+$/.test(key)&&run?.doc)
        void chrome.tabs.sendMessage(run.tab,{op:'reading-theme',id:run.id,theme:next.theme},{documentId:run.doc}).catch(()=>{});
    }
  }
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
function clearPageDocument(run){
  for(const abort of pageFlights.get(run.id)?.keys()||[])abort.abort();
  const op=run.kind==='input'?'clear-input':'clear';
  if(run.doc)void chrome.tabs.sendMessage(run.tab,{op,id:run.id},{documentId:run.doc}).catch(()=>{});
}
async function stopPage(tab,expected,kind='page'){
  const run=await pageRun(tab,kind);
  if(!run || expected && run.id!==expected)return {ok:true};
  if(kind==='page')pageNavigationChecks.delete(tab);
  clearPageDocument(run);
  await store.remove(pageSlot(tab,kind));
  return {ok:true};
}
const pageDisplays=new Set(['dual','target','source']);
const pageOrigin=url=>core.pageKey(url)?new URL(url).origin:'';
function updatePageDisplay(run,display){
  run.display=display;
  if(display!=='source')run.resumeDisplay=display;
  return savePage(run);
}
async function rememberPageDisplay(m,s){
  const run=await pageRun(s.tab.id);
  if(run?.doc===s.documentId&&run.id===m.id&&grantActive(run)&&pageDisplays.has(m.display))
    await updatePageDisplay(run,m.display);
  return {ok:true};
}
async function displayPage(tab,display,expected,until=Infinity){
  const toggle=display===undefined&&!!expected;
  if(!toggle&&!pageDisplays.has(display))return fail('bad');
  const run=await pageRun(tab);
  if(!run?.doc||(expected&&run.id!==expected)||!(await chrome.tabs.get(tab)).active||!grantActive(run))return fail('off');
  const now=Date.now(),deadline=Math.min(now+2500,until);
  if(deadline<=now)return fail('timeout');
  const fallback=toggle?(run.display==='source'?run.resumeDisplay||'dual':'source'):display;
  try {
    // 背景标签未回执时要释放共享队列，过期命令也不能再写到页面上。
    const result=await withDeadline(chrome.tabs.sendMessage(tab,{op:'page-display',id:run.id,
      display:fallback,toggle,issuedAt:now,deadline},
      {documentId:run.doc}),deadline-now);
    if(!result?.ok)return fail('off');
    await updatePageDisplay(run,pageDisplays.has(result.display)?result.display:fallback);
    return result;
  }catch{return fail('off');}
}
async function setPageLookup(tab,enabled){
  const run=await pageRun(tab);
  if(typeof enabled!=='boolean'||!run?.doc||run.scope==='tools'||!grantActive(run)||
      !(await chrome.tabs.get(tab)).active)return fail('off');
  const result=await withDeadline(chrome.tabs.sendMessage(tab,{op:'page-lookup',id:run.id,enabled},
    {documentId:run.doc}),2000).catch(()=>null);
  if(!result?.ok)return fail('page-connection');
  await savePage({...run,lookup:enabled});
  return {ok:true};
}
async function beginPage(tab,source,provider,scope='site',kind='page',display='dual',fast=false,float=null,target,lookup,opened){
  const pair=core.pair(source,target);
  if(!Number.isInteger(tab) || !pair || !FTServices.resolve(kind,provider) ||
     !['site','main','all','tools'].includes(scope)||!pageDisplays.has(display))return fail('bad');
  if(!core.supportsPair(provider,pair.source,pair.target))return fail('language-provider');
  const pending=await serial(async()=>{
    const live=await chrome.tabs.get(tab),digest=await pageHash(live.url,'page');
    const policy=FTSiteRules.policy(await siteRules(),live.url);
    if(!live.active || !digest || !policy)return fail('page');
    if(opened!==undefined&&!await samePopupDocument(live,opened))return fail('page-changed');
    if(float&&(!floatMatches(float,live)||!await floatChoiceIsCurrent(pair.source,provider,pair.target)))return fail('off');
    const {rule,pathBlocked}=policy;
    if(rule.mode==='off')return fail('site-off');
    if(pathBlocked)return fail('site-path');
    // 浮标保留自己的语向。用户显式保存阅读偏好后，下一次开启才应用，已有站点规则优先。
    if(float){
      const saved=(await siteRuleStore.get(FTServices.readingKey))[FTServices.readingKey];
      if(saved){
        const reading=FTServices.reading(saved);
        display=reading.display;
        if(!rule.host)scope=reading.scope;
      }
    }
    await stopPage(tab,undefined,kind);
    const run={tab,kind,provider,...pair,scope:scope==='site'?rule.scope:scope,digest,
      account:FTAccount.generation(),private:live.incognito,
      previewOnly:kind==='input'&&rule.input==='preview',id:crypto.randomUUID(),until:Date.now()+8000,sent:0};
    if(float)run.floating=true;
    if(kind==='page'){
      if(run.scope!=='tools'){
        run.origin=pageOrigin(live.url);
        run.sessionId=run.id;
      }
      run.lookup=run.scope==='tools'||lookup!==false;
      run.display=display;
      run.resumeDisplay=display==='source'?'dual':display;
      run.glossaryVersion=usesPageGlossary(run)?(await glossaries())[run.source].version:'';
      run.bodySelectors=rule.bodySelectors;
      run.excludeSelectors=rule.excludeSelectors;
    }
    await savePage(run);
    return {ok:true,run};
  });
  if(!pending.ok)return pending;
  return attachPage(pending.run,{float,documentId:float?.documentId||opened?.documentId,fast});
}
async function connectPageDocument(run,{float,documentId,fast=false,navigation=false}){
  const {tab,kind}=run,input=kind==='input';
  let error='injection';
  try{
    const files=['core.js','float-brand.js','result-card-style.js','result-card.js',
      ...(input?['input.js']:['reader-tools.js','reader.js'])];
    // 网页脚本晚于正文加载时，不阻塞其他标签的授权、停止和送译。
    const [injected]=await withDeadline(chrome.scripting.executeScript({
      target:documentId?{tabId:tab,documentIds:[documentId]}:{tabId:tab,frameIds:[0]},files,injectImmediately:true
    }),4500);
    if(!injected?.documentId||documentId&&documentId!==injected.documentId)throw Error();
    error='page-connection';
    const delivery=await serial(async()=>{
      const current=await pageRun(tab,kind),live=await chrome.tabs.get(tab).catch(()=>null);
      if(current?.id!==run.id || !grantActive(current) || !live || !navigation&&!live.active ||
         await pageHash(live.url,'page')!==current.digest)
        return null;
      if(float&&!floatMatches(float,live)||current.floating&&
         !await floatChoiceIsCurrent(current.source,current.provider,current.target))return null;
      current.doc=injected.documentId;
      current.targetDoc=current.doc;
      delete current.until;
      await savePage(current);
      const preferences=(await siteRuleStore.get(FTServices.key))[FTServices.key];
      const grant={...publicGrant(current),theme:FTServices.normalize(preferences)?.theme||'system',lookup:current.lookup!==false,
        route:core.pageKey(live.url,true),fast,floating:!!current.floating,followNavigation:!!current.origin,
        resumeDisplay:current.resumeDisplay,scope:current.scope,bodySelectors:current.bodySelectors||[],
        excludeSelectors:current.excludeSelectors||[],previewOnly:current.previewOnly};
      const message={op:input?'read-input':'read-page',grant};
      return {reply:withDeadline(chrome.tabs.sendMessage(tab,message,{documentId:current.doc}),2500).catch(()=>null)};
    });
    if((await delivery?.reply)?.ok)return {ok:true};
  }catch{}
  return fail(error);
}
async function attachPage(run,options){
  const {tab,kind}=run;
  let result=await connectPageDocument(run,options);
  if(!result.ok&&options.navigation){
    const current=await pageRun(tab,kind);
    if(current?.id===run.id&&grantActive(current)){
      // 注入或回执可能暂时失败。仅在目标仍为当前顶层文档时重试一次。
      // 沿用同一运行 ID，阅读器已经收到第一次消息时也只初始化一次。
      const probe=await probePageDocument(tab,run.id);
      if(probe?.documentId===options.documentId&&await pageHash(probe.result?.url,'page')===run.digest)
        result=await connectPageDocument(run,options);
    }
  }
  await serial(async()=>{
    const current=await pageRun(tab,kind);
    if(current?.id!==run.id)return;
    if(result.ok){
      delete current.targetDoc;
      await savePage(current);
    }else if(options.navigation){
      // 记录这次尝试的文档，迟到的 complete 事件不会反复重试。
      clearPageDocument(current);
      delete current.doc;
      current.until=Date.now();
      await savePage(current);
      await clearIdleAccountAlarm();
    }else await stopPage(tab,run.id,kind);
  });
  if(result.ok&&options.navigation)void monitorAccount(run.account,{pulseNow:false}).catch(()=>{});
  return result;
}

async function probePageDocument(tab,id){
  const [probe]=await withDeadline(chrome.scripting.executeScript({
    target:{tabId:tab,frameIds:[0]},injectImmediately:true,args:[id],
    func:id=>({url:location.href,ready:!!document.body,display:globalThis.FTReaderDisplay?.state(id)})
  }),1200).catch(()=>[]);
  return probe;
}

async function waitForPageDocument(tab,prior,check,route,loading,reloading){
  const deadline=performance.now()+12000;
  let delay=60;
  // 同址刷新可能先报告 loading，此时顶层仍是旧文档。只等新文档正文出现，图片等资源可以继续加载。
  for(let attempt=0;pageNavigationChecks.get(tab)===check;attempt++){
    const probe=await probePageDocument(tab,prior.id);
    if(probe?.documentId&&probe.result?.ready&&core.pageKey(probe.result.url,true)===route&&
       (!reloading||probe.documentId!==(prior.doc||prior.targetDoc)))return probe;
    // complete 会取代 loading 检查，也给主线程繁忙时丢掉的第一次探测一次补偿机会。
    if(loading?performance.now()>=deadline:attempt>=1)return;
    await new Promise(resolve=>setTimeout(resolve,delay));
    delay=Math.min(delay*2,500);
  }
}

async function followPageNavigation(tab,changes){
  const check={};
  pageNavigationChecks.set(tab,check);
  let pending;
  try{
    const prior=await pageRun(tab);
    if(!prior?.origin)return;
    await FTAccount.restore();
    const live=await chrome.tabs.get(tab).catch(()=>null);
    const route=core.pageKey(live?.url,true);
    const allowed=(url,rules)=>{
      if(pageOrigin(url)!==prior.origin)return false;
      const policy=FTSiteRules.policy(rules,url);
      return policy&&policy.rule.mode!=='off'&&!policy.pathBlocked;
    };
    const rules=await siteRules();
    const blockedUrl=changes.url&&!allowed(changes.url,rules);
    const loading=changes.status==='loading'||live?.status==='loading';
    const reloading=changes.status==='loading'&&!changes.url;
    const probe=blockedUrl||!allowed(live?.url,rules)?undefined:
      await waitForPageDocument(tab,prior,check,route,loading,reloading);
    pending=await serial(async()=>{
      const current=await pageRun(tab);
      if(current?.sessionId!==prior.sessionId)return;
      // 明确离开授权范围即撤销，即使这次导航的探测结果已被后一次取代。
      if(blockedUrl||!FTAccount.matches(current.account)){
        await stopPage(tab,current.id);
        return;
      }
      if(pageNavigationChecks.get(tab)!==check)return;
      const latest=await chrome.tabs.get(tab).catch(()=>null);
      const latestRules=await siteRules();
      if(pageNavigationChecks.get(tab)!==check)return;
      if(!allowed(latest?.url,latestRules)){
        if(latest?.url||changes.status==='complete')await stopPage(tab,current.id);
        return;
      }
      if(!probe||core.pageKey(latest.url,true)!==route)return;
      const digest=await pageHash(latest.url,'page');
      // 连续刷新时 URL 可能完全一样。旧探测不得清理已接续的新文档。
      if(pageNavigationChecks.get(tab)!==check)return;
      if(digest===current.digest&&(current.targetDoc===probe.documentId||
         current.doc===probe.documentId&&(current.id!==prior.id||probe.result.display)))return;
      if(current.failure){await stopPage(tab,current.id);return;}
      clearPageDocument(current);
      delete current.doc;
      const next={...current,id:crypto.randomUUID(),digest,targetDoc:probe.documentId,until:Date.now()+8000,sent:0,sentRequests:0};
      await savePage(next);
      return next;
    });
  }finally{
    if(pageNavigationChecks.get(tab)===check)pageNavigationChecks.delete(tab);
  }
  if(pending)await attachPage(pending,{documentId:pending.targetDoc,navigation:true});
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
    if(!run?.doc || run.id!==m.id || !grantActive(run) || !await match(run,s))return fail('off');
    if(run.failure)return fail(run.failure);
    // 结果卡可临时更换译文语言，不影响整页语向、站点规则或默认偏好。
    if(m.target!==undefined&&!input&&m.quick!==true)return fail('bad');
    if(m.quick===true&&run.lookup===false)return fail('stale');
    const target=m.target??run.target??core.defaultTarget(run.source);
    if(!core.supportsPair(run.provider,run.source,target))return fail('language-provider');
    if(run.scope==='tools'&&m.quick!==true)return fail('bad');
    const tab=input||m.quick===true?await chrome.tabs.get(run.tab):null;
    if(tab&&(lines.length!==1||!tab.active))
      return {ok:false,error:'busy',wait:110};
    if(lines.some(text=>!core.matchesSource(text,run.source)))return fail('bad');
    const profile=usesPageGlossary({...run,target})?(await glossaries())[run.source]:FTGlossary.empty();
    if(target===run.target&&(run.glossaryVersion||'')!==profile.version)return fail('off');
    // 只有本次待译片段的上下文和临时编号进入直连请求。原文仍用于授权复核、去重和重排。
    const rows=FTGlossary.prepare(lines,profile,run.source);
    const remote=rows.filter(row=>row.remote).map(row=>row.remote);
    const remoteChars=remote.reduce((total,line)=>total+line.length,0);
    const pending=pageFlights.get(run.id)||new Map();
    if(pending.size>=(input?1:2))
      return {ok:false,error:'busy',wait:110};
    const abort=new AbortController();
    pending.set(abort,remoteChars);pageFlights.set(run.id,pending);
    if(input)inputFlights.set(run.id,{request:m.request,abort,tab:run.tab,windowId:tab.windowId});
    return {ok:true,run,target,abort,pending,rows,remote,remoteChars};
  });
  if(!permit.ok)return permit;
  const {run,target,abort,pending,rows,remote,remoteChars}=permit;
  // 网关拒绝后取消同页的待发批次，保留失败原因与已经显示的译文。
  const cancelled=async()=>{
    const current=await pageRun(run.tab,run.kind);
    return fail(current?.id===run.id&&current.failure||'off');
  };
  let release;
  try{
    if(remote.length){
      release=await translationSlot(run.tab,abort.signal,run.provider==='ft');
      if(!release)return cancelled();
    }
    // 等待调度期间，段落可能移入免译容器，选区也可能失焦。先请授权文档核对当前批次。
    const confirmed=await withDeadline(chrome.tabs.sendMessage(run.tab,
      {op:input?'input-valid':'page-valid',id:run.id,request:m.request},{documentId:run.doc}),2500).catch(()=>null);
    if(abort.signal.aborted)return cancelled();
    if(!confirmed)return fail('page-connection');
    const delivery=await serial(async()=>{
      const current=await pageRun(run.tab,run.kind);
      const rules=await siteRules();
      const tab=await chrome.tabs.get(run.tab).catch(()=>null);
      const policy=FTSiteRules.policy(rules,tab?.url);
      if(m.quick===true&&current?.lookup===false)return {error:'stale'};
      const allowed=current?.id===run.id&&grantActive(current)&&!current.failure&&policy&&
        policy.rule.mode!=='off'&&!policy.pathBlocked&&await match(current,s,tab);
      if(current?.id===run.id&&current.failure)return {error:current.failure};
      if(!allowed||abort.signal.aborted||!confirmed?.ok||(input||m.quick===true)&&!tab.active)
        return {error:allowed&&!input&&!abort.signal.aborted?'stale':'off'};
      if(run.floating&&!await floatChoiceIsCurrent(run.source,run.provider,run.target))return {error:'off'};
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
      const feature=input?'input':m.quick?'selection':'page';
      return {result:translateBatch(run,feature,remote,m.request,target,abort.signal,()=>
        FTDirect.request(run.provider,run.source,remote,abort.signal,9000,true,input?false:'page',target))};
    });
    if(delivery.error)return fail(delivery.error);
    const result=await delivery.result;
    return await serial(async()=>{
      const live=await pageRun(s.tab.id,m.kind);
      if(live?.id!==run.id || !grantActive(live) || !await match(live,s))return fail('off');
      if(input && !(await chrome.tabs.get(run.tab)).active)return fail('off');
      if(run.floating&&!await floatChoiceIsCurrent(run.source,run.provider,run.target))return fail('off');
      if(abort.signal.aborted)return fail(live.failure||'off');
      // 网关确认未进结算。整页可回到调度器重查当前批，点译和输入框保留手动重试。
      if(result.error==='gateway-busy'){
        live.sent-=remoteChars;
        live.sentRequests--;
        await savePage(live);
        return input||m.quick?result:{ok:false,error:'busy',wait:1100};
      }
      if(core.accountErrors[result.error]||['limit','provider-denied','provider-http'].includes(result.error)){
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
