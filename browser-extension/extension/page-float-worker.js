/* 网页浮标只在可选主机权限仍有效时注册。内容脚本仅在可信用户动作后申请当前文档授权。 */
const floatOrigins=['http://*/*','https://*/*'];
const floatKey='ftPageFloat';
const floatScript='ft-page-float';
const floatFiles=['float-brand.js','float-position.js','page-float.js'];
const floatStarting=new Map();
const floatPending=tab=>(floatStarting.get(tab)??0)>Date.now();

async function floatSettings(){
  const [{ftPageFloat:saved},granted,provider]=await Promise.all([
    siteRuleStore.get(floatKey),chrome.permissions.contains({origins:floatOrigins}),savedProvider('page')
  ]);
  const pair=core.pair(saved?.source,saved?.target)||core.pair('en','zh');
  return {enabled:saved?.enabled===true&&granted,granted,...pair,provider,
    providerName:FTServices.resolve('page',provider)?.name,supported:core.supportsPair(provider,pair.source,pair.target)};
}
async function floatChoiceIsCurrent(source,provider,target=core.defaultTarget(source)){
  const settings=await floatSettings();
  return settings.enabled&&settings.supported&&settings.provider===provider&&settings.source===source&&settings.target===target;
}
async function syncFloatScript(enabled){
  const [registered]=await chrome.scripting.getRegisteredContentScripts({ids:[floatScript]});
  if(registered&&enabled){
    // 旧版已经注册过浮标。更新脚本列表，不要求用户重新授予网站权限。
    if(registered.js?.join(',')!==floatFiles.join(','))
      await chrome.scripting.updateContentScripts([{id:floatScript,js:floatFiles}]);
    return;
  }
  if(enabled){
    await chrome.scripting.registerContentScripts([{id:floatScript,js:floatFiles,matches:floatOrigins,
      allFrames:false,runAt:'document_start',persistAcrossSessions:true,world:'ISOLATED'}]);
  }else if(registered){
    await chrome.scripting.unregisterContentScripts({ids:[floatScript]});
  }
}
async function syncOpenFloats(active=true){
  const injection=active?{files:floatFiles}:{func:()=>{
    // 账号尚未恢复时，仅移除上一代脚本遗留的浮标。并发登录已挂上的新浮标仍由新脚本管理。
    const current=globalThis.FTOverlays?.float;
    for(const host of document.querySelectorAll('html > div[data-ft-page-float]')){
      if(host!==current)host.remove();
    }
  }};
  const tabs=await chrome.tabs.query({});
  await Promise.allSettled(tabs.filter(tab=>!tab.incognito&&core.pageKey(tab.url)).map(tab=>
    chrome.scripting.executeScript({target:{tabId:tab.id,frameIds:[0]},...injection})));
}
function floatPreference(enabled,pair){
  const {source,target}=pair;
  // 旧设置不含目标语，按原来的语向推导。只有另选目标时才需要把它写入。
  return target===core.defaultTarget(source)?{enabled,source}:{enabled,source,target};
}
async function saveFloatSettings({enabled,source,target}){
  if(typeof enabled!=='boolean')return fail('bad');
  const result=await serial(async()=>{
    const before=await floatSettings();
    const pair=core.pair(source===undefined?before.source:source,
      target===undefined&&(source===undefined||source===before.source)?before.target:target);
    if(!pair)return fail('bad');
    if(enabled&&!before.granted)return fail('denied');
    const changed=before.source!==pair.source||before.target!==pair.target;
    // 更换服务后保留原有选择，用户仍可关闭浮标或分别调整语向。新语向必须由当前服务支持。
    if(changed&&!core.supportsPair(before.provider,pair.source,pair.target))return fail('language-provider');
    if(!enabled||changed)await revokePageRuns(run=>run.floating);
    // 先把关闭状态写入，已经注入的脚本会立即收起。启用前先确认能注册。
    if(enabled)await syncFloatScript(true);
    await siteRuleStore.set({[floatKey]:floatPreference(enabled,pair)});
    if(!enabled){
      await syncFloatScript(false);
      if(before.granted)await chrome.permissions.remove({origins:floatOrigins});
    }
    return {ok:true,...await floatSettings(),attach:enabled&&!before.enabled};
  });
  if(result.attach)void syncOpenFloats().catch(()=>{});
  return result;
}
async function reconcileFloat(){
  const settings=await floatSettings();
  if(!settings.granted){
    await revokePageRuns(run=>run.floating);
    const saved=(await siteRuleStore.get(floatKey))[floatKey];
    if(saved?.enabled)await siteRuleStore.set({[floatKey]:floatPreference(false,settings)});
  }
  const active=settings.enabled&&!!FTAccount.generation();
  await syncFloatScript(active);
  return {enabled:settings.enabled,active};
}
// 扩展重载后处理已有文档。账号可用时恢复入口，否则先清理旧浮标。
const queueFloatSync=(attach=false)=>void FTAccount.restore().then(()=>serial(reconcileFloat))
  .then(async ({enabled,active})=>{
    if(!enabled||!attach)return;
    await syncOpenFloats(active);
    if(!active)return;
    for(const tab of await chrome.tabs.query({})){
      if(!tab.incognito&&core.pageKey(tab.url))void chrome.tabs.sendMessage(tab.id,{op:'account-started'}).catch(()=>{});
    }
  }).catch(()=>{});
async function notifyFloatPermissionLoss(){
  if(await chrome.permissions.contains({origins:floatOrigins}))return;
  // 页内切换失效无需等待共享队列清理授权。只通知已有阅读会话的文档。
  for(const [key,run] of Object.entries(await store.get(null))){
    if(/^ftPage\.\d+$/.test(key)&&run?.doc)void chrome.tabs.sendMessage(run.tab,{op:'float-permission-lost'},
      {documentId:run.doc}).catch(()=>{});
  }
}
chrome.permissions.onRemoved.addListener(()=>{
  void notifyFloatPermissionLoss().catch(()=>{});
  queueFloatSync();
});
chrome.runtime.onInstalled.addListener(()=>queueFloatSync(true));
chrome.runtime.onStartup.addListener(()=>queueFloatSync());

function floatMatches(expected,tab){
  return !tab?.incognito&&tab?.id===expected.tab&&core.pageKey(tab.url)===expected.key&&
    (expected.until===undefined||expected.until>Date.now());
}
async function floatContext(m,s){
  const key=typeof m.url==='string'&&core.pageKey(m.url);
  if(!key||new URL(m.url).origin!==new URL(s.url).origin||s.tab.incognito)return null;
  const expected={key,tab:s.tab.id,documentId:s.documentId};
  const tab=await chrome.tabs.get(expected.tab).catch(()=>null);
  if(!floatMatches(expected,tab))return null;
  const settings=await floatSettings();
  if(!settings.enabled)return null;
  const policy=FTSiteRules.policy(await siteRules(),tab.url);
  if(!policy||policy.pathBlocked||policy.rule.mode==='off')return null;
  const videoKey=core.locationKey(tab.url);
  if(videoKey&&!videoKey.startsWith('t/'))return {expected,tab,videoKey};
  // 推荐流和探索页也可能没有播放器。由当前文档确认是否可以同时启动字幕。
  const combinedVideoKey=videoKey&&m.videoKey===videoKey?videoKey:undefined;
  const provider=FTServices.resolve('page',settings.provider);
  if(!provider)return null;
  return {expected,tab,source:settings.source,target:settings.target,provider,supported:settings.supported,combinedVideoKey};
}
async function floatRun({tab,expected}){
  const run=await pageRun(tab.id);
  if(!grantActive(run)||run.scope==='tools'||
     (run.doc&&run.doc!==expected.documentId)||run.digest!==await pageHash(tab.url,'page'))return null;
  return run;
}
async function floatStatus(m,s){
  const context=await floatContext(m,s);
  if(!context)return {ok:true,visible:false};
  const languagePair=(source,target)=>core.languageLabel(source)+(target?' → '+core.languageLabel(target):'');
  if(context.videoKey){
    const {run}=await videoState(context.tab.id);
    const active=grantActive(run)&&(!run.requester||run.requester===s.documentId)&&await match(run,s,context.tab);
    const source=active?run.source:'auto',target=active?(run.target??(source==='auto'?undefined:core.defaultTarget(source))):undefined;
    return {ok:true,visible:true,video:true,source,target,direction:languagePair(source,target),
      provider:FTServices.resolve('video',active?providerOf(run):await savedProvider('video'))?.name,
      state:active?'translated':floatPending(context.tab.id)?'pending':'ready'};
  }
  const run=await floatRun(context);
  const {source,target}=core.pair(run?.source,run?.target)||context;
  const {provider}=context;
  const combined=!!context.combinedVideoKey;
  return {ok:true,visible:true,source,target,combined,pageRunId:run?.doc&&!combined?run.id:undefined,direction:languagePair(source,target),
    provider:FTServices.resolve('page',run?.provider)?.name||provider.name,
    state:run?.doc?(run.display==='source'?'paused':'translated'):run||floatPending(context.tab.id)?'pending':
      context.supported?'ready':'language-provider'};
}
function floatVideoShortcut({tab,expected},key,enabled){
  // 指定状态时只开启或只关闭，避免把已经开启的播放器字幕误切掉。
  const now=Date.now(),deadline=Math.min(now+5000,expected.until);
  if(deadline<=now)return fail('timeout');
  return withDeadline(chrome.tabs.sendMessage(tab.id,{op:'video-shortcut',key,enabled,deadline},
    {documentId:expected.documentId}),deadline-now).catch(()=>fail('page-connection'));
}
async function togglePageFloat(m,s){
  const tabId=s.tab.id;
  if(floatPending(tabId))return fail('busy');
  const latest=Date.now()+12000;
  const until=Number.isFinite(m.until)?Math.min(m.until,latest):latest;
  floatStarting.set(tabId,until);
  try{
    const prepare=await serial(async()=>{
      const context=await floatContext(m,s);
      if(Date.now()>=until)return fail('timeout');
      if(!context?.tab.active)return fail('off');
      context.expected.until=until;
      if(context.videoKey)return {ok:true,context};
      const run=await floatRun(context);
      if(run){
        if(!run.doc)return fail('busy');
        const pageResult=await displayPage(tabId,undefined,run.id,until);
        return pageResult.ok&&context.combinedVideoKey?{context,pageResult}:pageResult;
      }
      if(!context.supported){
        const pageResult=fail('language-provider');
        return context.combinedVideoKey?{context,pageResult}:pageResult;
      }
      return {ok:true,context};
    });
    if(!prepare.context)return prepare;
    const {source,target,provider,expected,videoKey,combinedVideoKey}=prepare.context;
    if(videoKey)return await floatVideoShortcut(prepare.context,videoKey);
    const page=prepare.pageResult||beginPage(tabId,source,provider.id,'site','page','dual',true,expected,target);
    if(!combinedVideoKey)return await page;
    const [result]=await Promise.all([page,
      floatVideoShortcut(prepare.context,combinedVideoKey,prepare.pageResult?.display!=='source')]);
    return result;
  }finally{if(floatStarting.get(tabId)===until)floatStarting.delete(tabId);}
}
