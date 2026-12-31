/* 网页浮标只在可选主机权限仍有效时注册。内容脚本仅在可信用户动作后申请当前文档授权。 */
const floatOrigins=['http://*/*','https://*/*'];
const floatKey='ftPageFloat';
const floatScript='ft-page-float';
const floatStarting=new Set();

async function floatSettings(){
  const {ftPageFloat:saved}=await siteRuleStore.get(floatKey);
  const granted=await chrome.permissions.contains({origins:floatOrigins});
  return {enabled:saved?.enabled===true&&granted,granted,source:saved?.source==='zh'?'zh':'en'};
}
async function floatProvider(){
  const stored=(await siteRuleStore.get(FTServices.key))[FTServices.key];
  return FTServices.resolve('page',(FTServices.normalize(stored)||FTServices.defaults()).providers.page);
}
async function floatChoiceIsCurrent(source,provider){
  const settings=await floatSettings();
  return settings.enabled&&settings.source===source&&(await floatProvider())?.id===provider;
}
async function syncFloatScript(enabled){
  const registered=(await chrome.scripting.getRegisteredContentScripts({ids:[floatScript]})).length>0;
  if(enabled===registered)return;
  if(enabled){
    await chrome.scripting.registerContentScripts([{id:floatScript,js:['page-float.js'],matches:floatOrigins,
      allFrames:false,runAt:'document_start',persistAcrossSessions:true,world:'ISOLATED'}]);
  }else{
    await chrome.scripting.unregisterContentScripts({ids:[floatScript]});
  }
}
async function attachOpenFloats(){
  const tabs=await chrome.tabs.query({});
  await Promise.allSettled(tabs.filter(tab=>!tab.incognito&&core.pageKey(tab.url)).map(tab=>
    chrome.scripting.executeScript({target:{tabId:tab.id,frameIds:[0]},files:['page-float.js']})));
}
async function toggleFloatFromPopup(enabled){
  if(typeof enabled!=='boolean')return fail('bad');
  if(enabled){
    try{
      // 立即沿用弹窗点击手势发起权限请求，弹窗失焦后由后台接收结果。
      if(!await chrome.permissions.request({origins:floatOrigins}))return fail('float-denied');
    }catch{return fail('float-permission');}
  }
  return saveFloatSettings({enabled});
}
async function saveFloatSettings({enabled,source}){
  if(typeof enabled!=='boolean'||source!==undefined&&!['en','zh'].includes(source))return fail('bad');
  const result=await serial(async()=>{
    const before=await floatSettings();
    if(enabled&&!before.granted)return fail('denied');
    const direction=source??before.source;
    if(!enabled||before.source!==direction)await revokePageRuns(run=>run.floating);
    // 先把关闭状态写入，已经注入的脚本会立即收起。启用前先确认能注册。
    if(enabled)await syncFloatScript(true);
    await siteRuleStore.set({[floatKey]:{enabled,source:direction}});
    if(!enabled){
      await syncFloatScript(false);
      if(before.granted)await chrome.permissions.remove({origins:floatOrigins});
    }
    return {ok:true,...await floatSettings(),attach:enabled&&!before.enabled};
  });
  if(result.attach)void attachOpenFloats().catch(()=>{});
  return result;
}
async function reconcileFloat(){
  const settings=await floatSettings();
  if(!settings.granted){
    await revokePageRuns(run=>run.floating);
    const saved=(await siteRuleStore.get(floatKey))[floatKey];
    if(saved?.enabled)await siteRuleStore.set({[floatKey]:{enabled:false,source:settings.source}});
  }
  await syncFloatScript(settings.enabled);
}
// 回调晚于 worker 初始化执行，和授权、路径修改及送译复核共用同一队列。
const queueFloatSync=()=>void serial(reconcileFloat).catch(()=>{});
chrome.permissions.onRemoved.addListener(queueFloatSync);
chrome.runtime.onInstalled.addListener(queueFloatSync);
chrome.runtime.onStartup.addListener(queueFloatSync);

function floatMatches(expected,tab){
  return !tab?.incognito&&tab?.id===expected.tab&&core.pageKey(tab.url)===expected.key;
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
  const provider=await floatProvider();
  if(!provider)return null;
  return {expected,tab,source:settings.source,provider};
}
async function floatRun({tab,expected}){
  const run=await pageRun(tab.id);
  if(!run||run.scope==='tools'||run.until<=Date.now()||
     (run.doc&&run.doc!==expected.documentId)||run.digest!==await pageHash(tab.url,'page'))return null;
  return run;
}
async function floatStatus(m,s){
  const context=await floatContext(m,s);
  if(!context)return {ok:true,visible:false};
  const run=await floatRun(context);
  const {source,provider}=context;
  return {ok:true,visible:true,source:run?.source||source,
    provider:FTServices.resolve('page',run?.provider)?.name||provider.name,
    state:run?.doc?(run.display==='source'?'paused':'translated'):run||floatStarting.has(context.tab.id)?'pending':'ready'};
}
async function togglePageFloat(m,s){
  const tabId=s.tab.id;
  if(floatStarting.has(tabId))return fail('busy');
  floatStarting.add(tabId);
  try{
    const prepare=await serial(async()=>{
      const context=await floatContext(m,s);
      if(!context?.tab.active)return fail('off');
      const run=await floatRun(context);
      if(run){
        if(!run.doc)return fail('busy');
        return displayPage(tabId,run.display==='source'?run.resumeDisplay||'dual':'source',run.id);
      }
      return {ok:true,context};
    });
    if(!prepare.context)return prepare;
    const {source,provider,expected}=prepare.context;
    return beginPage(tabId,source,provider.id,'site','page','dual',true,expected);
  }finally{floatStarting.delete(tabId);}
}
