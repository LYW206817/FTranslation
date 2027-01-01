'use strict';
importScripts('core.js','direct.js','translation-services.js','site-rules.js','glossary.js','reading-worker.js','page-worker.js','page-float-worker.js','pdf-worker.js','visual-worker.js');
importScripts('account-session.js','account-worker.js','official-translation.js','settings-worker.js');
const store=chrome.storage.session;
const core=FTCore;
const pop=chrome.runtime.getURL('popup.html');
const optionsUrl=chrome.runtime.getURL('options.html');
const pdfUrl=chrome.runtime.getURL('pdf.html');
let paidBusy=false,control=Promise.resolve();
const videoFlights=new Map();
const translationQueues=new Map(),activeTranslations=new Map();
let translating=0,officialTextInFlight=false;
let officialTextWake,officialTextAfter=0,officialTextBackoff=0;

// 以标签轮转，同一标签的连续网页批次不会抢占其他标签的下一次机会。
function pumpTranslations(){
  clearTimeout(officialTextWake);
  while(translating<4){
    const canSendText=!officialTextInFlight&&Date.now()>=officialTextAfter;
    const entry=[...translationQueues].find(([tab,queue])=>(activeTranslations.get(tab)||0)<2 &&
      queue.some(job=>!job.officialText||canSendText));
    if(!entry){
      if(!officialTextInFlight&&translationQueues.size&&Date.now()<officialTextAfter)
        officialTextWake=setTimeout(pumpTranslations,Math.max(1,officialTextAfter-Date.now()));
      return;
    }
    const [tab,queue]=entry;
    const [job]=queue.splice(queue.findIndex(job=>!job.officialText||canSendText),1);
    translationQueues.delete(tab);
    if(queue.length)translationQueues.set(tab,queue);
    job.signal.removeEventListener('abort',job.cancel);
    translating++;
    if(job.officialText)officialTextInFlight=true;
    activeTranslations.set(tab,(activeTranslations.get(tab)||0)+1);
    job.resolve(()=>{
      const total=activeTranslations.get(tab)-1;
      if(total)activeTranslations.set(tab,total);else activeTranslations.delete(tab);
      translating--;
      if(job.officialText)officialTextInFlight=false;
      pumpTranslations();
    });
  }
}
function recordOfficialTextCapacity(result){
  // 同账号桌面端仍可能占名额。各标签共用退避，避免多个页面一起消耗网关限频预算。
  if(result.error==='gateway-busy'){
    officialTextBackoff=Math.min(8000,Math.max(1200,officialTextBackoff*2));
    officialTextAfter=Date.now()+officialTextBackoff;
  }else if(result.ok){officialTextBackoff=0;officialTextAfter=0;}
}
function translationSlot(tab,signal,officialText=false){
  if(signal.aborted)return Promise.resolve(null);
  return new Promise(resolve=>{
    const queue=translationQueues.get(tab)||[];
    const job={signal,officialText,resolve,cancel:()=>{
      queue.splice(queue.indexOf(job),1);
      if(!queue.length)translationQueues.delete(tab);
      resolve(null);
    }};
    queue.push(job);
    translationQueues.set(tab,queue);
    signal.addEventListener('abort',job.cancel,{once:true});
    pumpTranslations();
  });
}
async function withDeadline(promise,ms){
  let timer;
  try{return await Promise.race([promise,new Promise((_,reject)=>{timer=setTimeout(()=>reject(Error('timeout')),ms);})]);}
  finally{clearTimeout(timer);}
}
const serial=fn=>{ const p=control.then(fn,fn); control=p.catch(()=>{});return p; };
const fail=error=>({ok:false,error});
const videoCommands=new Set(['video-stop','video-display','video-direction','video-retry','video-skip','video-provider']);
const videoSlot=tab=>'ftVideo.'+tab;
const automaticSlot=tab=>'ftVideoGrant.'+tab;
const saveVideo=run=>store.set({[videoSlot(run.tab)]:run});
function canonicalVideoLanguages(saved){
  const pair=core.pair(saved?.source,saved?.target);
  if(!pair || pair.source===saved.source && (saved.target===undefined||pair.target===saved.target))return saved;
  const languages=saved.target===undefined?{source:pair.source}:pair;
  // 旧规则可能用原始语向作为代次。读入别名时保留这个标识。
  const revision=saved.rule?{ruleRevision:siteRuleRevision(saved)}:{};
  return {...saved,...languages,...revision};
}
async function videoState(tab){
  const key=videoSlot(tab),grant=automaticSlot(tab);
  const saved=await store.get([key,grant]);
  return {run:canonicalVideoLanguages(saved[key]),automatic:canonicalVideoLanguages(saved[grant])};
}
function asPopup(s) { return s.id===chrome.runtime.id && s.url===pop; }
function asTop(s) { return s.id===chrome.runtime.id && Number.isInteger(s.tab?.id) && s.frameId===0 && s.documentId && !!core.pageKey(s.url); }
async function samePopupDocument(tab,opened){
  if(!tab?.active||!opened?.documentId||opened.route!==core.pageKey(tab.url,true))return false;
  const [live]=await withDeadline(chrome.scripting.executeScript({
    target:{tabId:tab.id,documentIds:[opened.documentId]},injectImmediately:true,func:()=>location.href
  }),1200).catch(()=>[]);
  return live?.frameId===0&&live.documentId===opened.documentId&&core.pageKey(live.result,true)===opened.route;
}
async function pageHash(url,kind='video') {
  const key=kind==='video'?core.locationKey(url):core.pageKey(url,true);
  if (!key) return '';
  const hash=await crypto.subtle.digest('SHA-256',new TextEncoder().encode(key));
  return Array.from(new Uint8Array(hash),x=>x.toString(16).padStart(2,'0')).join('');
}
const expiresAlarm=tab=>'ft-video-expiry.'+tab;
// 登录代次阻止旧标签页在退出或换号后恢复发送。
const grantActive=grant=>!!grant&&FTAccount.matches(grant.account)&&(grant.until===undefined||grant.until>Date.now());
const providerOf=r=>r?.site?'pair':r?.provider||'ft';
// During pushState navigation Chrome keeps the document's original sender.url.
// Use it only to bind the origin. Require the live top tab and content script to agree on the video.
function currentVideo(s){
  const url=s.tab?.url;
  return asTop(s) && core.locationKey(url) && new URL(s.url).origin===new URL(url).origin ? url : '';
}
const validDisplay=mode=>['source','dual','target'].includes(mode);
const videoTarget=run=>run.target??core.defaultTarget(run.source);
async function updateVideoAlarm(tab){
  const {run,automatic}=await videoState(tab);
  const when=Math.min(run?.until??Infinity,automatic?.until??Infinity);
  if(Number.isFinite(when))await chrome.alarms.create(expiresAlarm(tab),{when});
  else await chrome.alarms.clear(expiresAlarm(tab));
}
async function stopVideo(tab,expected) {
  const {run}=await videoState(tab);
  if(!run || expected && expected!==run.id)return {ok:true};
  if(videoFlights.get(tab)?.id===run.id)videoFlights.get(tab).abort.abort();
  await stopTikTokVisual(tab);
  await store.remove(videoSlot(tab));
  await updateVideoAlarm(tab);
  const doc=run.doc||run.requester;
  void chrome.tabs.sendMessage(tab,{op:'clear',id:run.id},doc?{documentId:doc}:{frameId:0}).catch(()=>{});
  return {ok:true};
}
// 本站偏好只保存服务和显示设置。自动授权绑定到当前标签和站点。
const siteKey=site=>FTServices.videoRuleKey(FTAccount.owner,site);
const ruleKey=url=>siteKey(core.locationKey(url).split('/')[0]);
// 旧版保存的偏好没有代次，用原配置识别它的派生授权。
const siteRuleRevision=p=>p&&(p.ruleRevision??JSON.stringify([p.provider,p.source,p.target]));
async function preference(url){
  const key=ruleKey(url);
  if(!key)return null;
  const p=(await chrome.storage.local.get(key))[key];
  if(!FTDirect.known(p?.provider) || !core.supportsPair(p.provider,p.source,p.target) || !validDisplay(p.display))return null;
  return canonicalVideoLanguages({rule:key,ruleRevision:siteRuleRevision(p),provider:p.provider,
    source:p.source,target:p.target,display:p.display});
}
function autoGrant(tab,url,pref){
  return {...pref,tab,account:FTAccount.generation(),generation:crypto.randomUUID(),origin:new URL(url).origin,sent:0};
}
async function revokeSiteRule(key,exceptTab,revision){
  if(!key||key!==siteKey(key.at(-1)))return;
  // 先停止派生授权，再删除规则。后台中断时仍可从站点列表继续撤销。
  const matches=grant=>revision===undefined||siteRuleRevision(grant)===revision;
  for(const [slot,grant] of Object.entries(await store.get(null))){
    if(grant?.rule===key&&slot===automaticSlot(grant.tab)&&grant.tab!==exceptTab&&matches(grant))
      await stopVideoTab(grant.tab);
  }
  if(matches((await chrome.storage.local.get(key))[key]))await chrome.storage.local.remove(key);
}
function progress(run,automatic){
  const data={[videoSlot(run.tab)]:run};
  if(run.automatic && automatic){
    // 重载或换片仍复用本标签的发送计数与重试进度。
    data[automaticSlot(run.tab)]={...automatic,sent:run.sent,next:run.next,failures:run.failures||0};
  }
  return data;
}
async function stopVideoTab(tab,forget=false){
  if(!Number.isInteger(tab))return {ok:true};
  const {run,automatic}=await videoState(tab);
  if(forget)await revokeSiteRule(automatic?.rule||run?.rule,tab);
  await store.remove(automaticSlot(tab));
  if(run)await stopVideo(tab,run.id);
  else await updateVideoAlarm(tab);
  return {ok:true};
}
function publicGrant(r) {
  return {ok:true,id:r.id,source:r.source,target:r.target,site:!!r.site,provider:providerOf(r),kind:r.kind,
    failures:r.failures||0,automatic:!!r.automatic,always:!!r.rule,fromPlayer:!!r.requester&&!r.fromPopup,
    media:r.popupMedia,display:r.display||'dual',until:r.until};
}
async function savedProvider(scene){
  const saved=(await chrome.storage.local.get(FTServices.key))[FTServices.key];
  return (FTServices.normalize(saved)||FTServices.defaults()).providers[scene];
}
// 播放器入口只允许当前文档、前台标签和明确选择的字幕服务。登录与付费入口留在扩展弹窗。
async function playerAction(m,s) {
  const {run,automatic}=await videoState(s.tab.id);
  if(m.op==='video-stop'&&m.quick===true&&m.id===undefined){
    if(!m.key||m.key!==core.locationKey(currentVideo(s))||!(await chrome.tabs.get(s.tab.id)).active)return fail('off');
    if(run&&(run.requester&&run.requester!==s.documentId||!await match(run,s)))return fail('off');
    return stopVideoTab(s.tab.id);
  }
  if (videoCommands.has(m.op)) {
    if (run?.kind!=='video' || run.doc!==s.documentId || run.id!==m.id || !await match(run,s)) return fail('off');
    if(m.op==='video-stop')return stopVideoTab(run.tab,m.quick!==true);
    if(m.op==='video-provider'){
      if(!run.site || !FTDirect.known(m.provider) || !grantActive(run) ||
         !core.locationKey(currentVideo(s)).startsWith('t/') || !s.tab.active ||
         !(await chrome.tabs.get(run.tab)).active)return fail('off');
      if(!core.supportsPair(m.provider,run.source,run.target))return fail('video-language-provider');
      // 用户在播放器明确选服务后，沿用当前文档的授权、截止时间和计数。
      run.site=false;run.provider=m.provider;
      await store.set(progress(run,automatic));
      return {ok:true};
    }
    if(m.op==='video-skip' || m.op==='video-retry'){
      if(!FTDirect.known(run.provider) || run.site || !grantActive(run))return fail('off');
      if(m.op==='video-skip'){
        if(!Number.isSafeInteger(m.seq)||m.seq<1)return fail('bad');
        // 只撤销本视频的旧批次。已发出的字符仍计入额度，切片后的新请求不受影响。
        const flight=videoFlights.get(run.tab);
        if(flight?.id===run.id&&flight.seq===m.seq)flight.abort.abort('superseded');
        run.skipThrough=Math.max(run.skipThrough||0,m.seq);
      }else{
        if(run.failure || !(run.failures>=3) || !s.tab.active||!(await chrome.tabs.get(run.tab)).active)return fail('off');
        run.failures=0;
      }
      await store.set(progress(run,automatic));return {ok:true};
    }
    if(m.op==='video-direction'){
      // Correct one video's source without restarting its budget, TTL or automatic grant.
      if(!FTDirect.known(run.provider)&&!run.site || !core.isLanguage(m.source) ||
         run.failure || !grantActive(run) || m.detect && run.source!=='auto' && !run.detectedAuto ||
         !s.tab.active || !(await chrome.tabs.get(run.tab)).active)return fail('off');
      const source=core.languageOfTag(m.source);
      if(!m.detect&&source===run.target)return fail('language');
      const provider=providerOf(run),target=videoTarget({...run,source});
      if(m.detect&&source===target ? !core.supportsLanguage(provider,source,'source') :
        !core.supportsPair(provider,source,target))return fail('video-language-provider');
      run.detectedAuto=m.detect===true;
      run.source=source;await saveVideo(run);
      if(run.source!=='en')await stopTikTokVisual(run.tab);
      return {ok:true};
    }
    if(!validDisplay(m.display))return fail('bad');
    run.display=m.display;
    const saved={[videoSlot(run.tab)]:run};
    if(run.automatic && automatic){
      const revision=automatic.rule?siteRuleRevision(automatic):undefined;
      saved[automaticSlot(run.tab)]={...automatic,ruleRevision:revision,display:m.display};
      const pref=automatic.rule&&await preference(currentVideo(s));
      if(pref&&pref.ruleRevision===revision)
        await chrome.storage.local.set({[automatic.rule]:{source:pref.source,provider:pref.provider,
          ...(pref.target===undefined?{}:{target:pref.target}),ruleRevision:revision,display:m.display}});
    }
    await store.set(saved);return {ok:true};
  }
  if(m.op==='video-quick-start'){
    if(!s.tab.active || !m.key || core.locationKey(currentVideo(s))!==m.key || !validDisplay(m.display))return fail('denied');
    if(grantActive(run)){
      // 两个快捷入口可能同时点击。复用同一文档的授权，包括尚未 claim 的会话。
      return (run.doc||run.requester)===s.documentId&&await match(run,s)?{ok:true}:fail('occupied');
    }
    const provider=await savedProvider('video');
    if(!FTDirect.known(provider))return fail('video-use-popup');
    const {ftVideoLanguages:pref}=await chrome.storage.local.get('ftVideoLanguages');
    const saved=core.pair(pref?.source,pref?.target)?pref:{source:'auto'};
    return begin(s.tab.id,saved.source,false,false,provider,'video',s,m.display,false,saved.target);
  }
  if(grantActive(run))return fail('occupied');
  const pair=m.provider==='pair';
  if (!FTDirect.known(m.provider) && !pair || m.automatic ||
      !s.tab.active || !m.key || core.locationKey(currentVideo(s))!==m.key || !validDisplay(m.display)) return fail('denied');
  return begin(s.tab.id,m.source,false,pair,pair?'ft':m.provider,'video',s,m.display,m.always===true,m.target);
}
// 默认 FT 只服务原弹窗授权。直连必须显式选定厂商。
async function begin(tab,source,reload=false,site=false,provider='ft',kind='video',owner=null,display='dual',always=false,target,revokeSite=false,opened) {
  if(!validDisplay(display))return fail('bad');
  const detect=source==='auto' && (site || FTDirect.known(provider));
  if(!Number.isInteger(tab)||!detect&&!core.isLanguage(source)||kind!=='video')return fail('page');
  const pair=core.pair(source,target);
  if(!pair)return fail('language');
  const direct=FTDirect.known(provider);
  if(!direct && provider!=='ft' || always && (!direct||site) || site && direct)return fail('bad');
  if(!core.supportsPair(site?'pair':provider,source,target))return fail('video-language-provider');
  const t=await chrome.tabs.get(tab);
  if(opened!==undefined){
    const key=core.locationKey(t.url);
    if(!key||opened?.key!==key||!await samePopupDocument(t,opened))return fail('page-changed');
    if(opened.media||key==='t/feed'){
      const player=await withDeadline(chrome.tabs.sendMessage(tab,{op:'popup-media'},
        {documentId:opened.documentId}),1200).catch(()=>null);
      if(!opened.media||player?.media!==opened.media)return fail('page-changed');
    }
  }
  if(owner && (!t.active || core.locationKey(t.url)!==core.locationKey(currentVideo(owner))))return fail('off');
  if(site && !core.locationKey(t.url).startsWith('t/'))return fail('page');
  const digest=await pageHash(t.url,kind);
  if(!digest || direct && !t.active)return fail('page');
  // 用户明确关闭本站自动字幕时，也撤销其他标签仍在使用的旧版本站授权。
  if(revokeSite)await revokeSiteRule(ruleKey(t.url),tab);
  await stopVideoTab(tab);
  // 旧自动规则未指定译文语言时，在读到源语种后沿用原来的自动语向。
  const languages=target===undefined?{source:pair.source}:pair;
  const run={tab,kind,provider,...languages,digest,site:!!site,id:crypto.randomUUID(),until:Date.now()+30000,
    account:FTAccount.generation(),private:t.incognito,sent:0,automatic:always};
  run.display=display;
  if(owner)run.requester=owner.documentId;
  if(opened&&reload){
    run.reloadFrom=opened.documentId;
    run.reloadRoute=opened.route;
  }else if(opened){
    run.requester=opened.documentId;
    run.popupMedia=opened.media;
    run.fromPopup=true;
  }
  const info={[videoSlot(tab)]:run},grant=automaticSlot(tab);
  if(always){
    const rule=ruleKey(t.url);
    if(!rule)return fail('page');
    const saved={ruleRevision:crypto.randomUUID(),...languages,provider,display};
    info[grant]=autoGrant(tab,t.url,{rule,...saved});
    run.rule=rule;
    run.ruleRevision=saved.ruleRevision;
    await chrome.storage.local.set({[rule]:saved});
  }
  if(info[grant])run.grant=info[grant].generation;
  await store.set(info);
  await updateVideoAlarm(tab);
  try {
    if(reload&&opened){
      const live=await chrome.tabs.get(tab).catch(()=>null);
      const [result]=live?.active&&core.pageKey(live.url,true)===opened.route?
        await withDeadline(chrome.scripting.executeScript({
          target:{tabId:tab,documentIds:[opened.documentId]},injectImmediately:true,args:[live.url],
          func:expected=>{
            if(location.href!==expected)return false;
            setTimeout(()=>{if(location.href===expected)location.reload();},0);
            return true;
          }
        }),1200).catch(()=>[]):[];
      if(!result?.result){
        await revokeSiteRule(run.rule,tab,run.ruleRevision);
        await stopVideoTab(tab);
        return fail('page-changed');
      }
    }else if(reload) await chrome.tabs.reload(tab);
    else {
      const destination=run.requester?{documentId:run.requester}:{frameId:0};
      const ready=await withDeadline(chrome.tabs.sendMessage(tab,{op:'activate',key:opened?.key,media:run.popupMedia},destination),1200);
      if(ready?.error==='page-changed'){
        await revokeSiteRule(run.rule,tab,run.ruleRevision);
        await stopVideoTab(tab);
        return fail('page-changed');
      }
      if(!ready?.ok)throw Error();
    }
    return {ok:true};
  } catch {
    await revokeSiteRule(run.rule,tab,run.ruleRevision);
    await stopVideoTab(tab);return fail('reload');
  }
}
async function match(run,s,tab) {
  if (!run || run.tab!==s.tab.id || !asTop(s) || (run.doc && s.documentId!==run.doc)) return false;
  const t=tab||await chrome.tabs.get(s.tab.id);
  // SPA 再授权时 sender.url 可能仍是初次加载的 URL。网页和输入框绑定注入的文档 ID，路由以标签当前地址为准。
  if(run.kind==='input'||run.kind==='page')return (run.doc||run.requester)===s.documentId &&
    !!t.url && new URL(s.url).origin===new URL(t.url).origin && run.digest===await pageHash(t.url,run.kind);
  const url=run.kind==='video'?currentVideo(s):s.url;
  return !!url && run.digest===await pageHash(t.url,run.kind) && run.digest===await pageHash(url,run.kind);
}
async function claim(s,kind='video',key='',media) {
  if(kind!=='video' || !asTop(s) || !s.tab.active)return fail('off');
  let {run,automatic}=await videoState(s.tab.id);
  const url=currentVideo(s);
  if(!url || !key || core.locationKey(url)!==key)return fail('off');
  const rule=automatic?.rule?await preference(url):null;
  if(automatic?.rule&&!rule){
    await stopVideoTab(s.tab.id);
    return fail('off');
  }
  // A rule is read by site from the verified top tab, never from page events.
  if(run && !grantActive(run)){
    await stopVideo(run.tab,run.id);
    run=null;
  }
  // 本次播放继续沿用原授权。换片时，其他标签页修改的服务和语向也要生效。
  if(!run && (!grantActive(automatic)||!automatic.rule||rule.ruleRevision!==siteRuleRevision(automatic))){
    const pref=rule||await preference(url);
    if(!pref)return fail('off');
    automatic=autoGrant(s.tab.id,url,pref);
  }
  // 换视频后仅在原授权范围内重新申请。页面脚本不能指定服务、方向或跨域携带授权。
  if(!run && grantActive(automatic) && automatic.tab===s.tab.id &&
      FTDirect.known(automatic.provider) && core.supportsPair(automatic.provider,automatic.source,automatic.target) &&
      s.tab.active && new URL(url).origin===automatic.origin) {
    run={...automatic,automatic:true,kind,site:false,id:crypto.randomUUID(),grant:automatic.generation,sent:automatic.sent||0,digest:await pageHash(url)};
  }
  if (!run || run.kind!==kind || run.requester && run.requester!==s.documentId ||
      run.popupMedia && run.popupMedia!==media ||
      run.reloadFrom && (run.reloadFrom===s.documentId||run.reloadRoute!==core.pageKey(url,true)) ||
      !grantActive(run) || run.doc || !(await match(run,s)))return fail('off');
  if(run.automatic&&(!grantActive(automatic)||automatic.generation!==run.grant))return fail('off');
  run.doc=s.documentId;
  run.private=s.tab.incognito;
  delete run.until;
  await store.set(progress(run,automatic));await updateVideoAlarm(run.tab);
  return publicGrant(run);
}
async function playerData(m,s){
  const response=m.op==='video-response';
  if(response && (!Number.isSafeInteger(m.order) || m.order<=0))return fail('bad');
  const {run}=await videoState(s.tab.id);
  if(run?.kind!=='video' || !response && !FTDirect.known(run.provider) || run.site || run.doc!==s.documentId ||
     // An existing grant may retain a passive response while the tab is hidden.
     // Starting discovery or sending translations still requires the active tab.
     run.id!==m.id || run.failure || !grantActive(run) || !response && !s.tab.active ||
     !/^[yb]\//.test(core.locationKey(currentVideo(s))) || !await match(run,s))return fail('off');
  const [reply]=await chrome.scripting.executeScript({
    // The player can be ready while unrelated page scripts still block document_idle.
    // Read only the already installed bridge in this verified document.
    target:{tabId:run.tab,documentIds:[s.documentId]},world:'MAIN',injectImmediately:true,
    args:[response?m.order:0],
    func:order=>order?window[Symbol.for('ft.captionResponse.v2')]?.(order) || null:
                      window[Symbol.for('ft.captionCatalog.v2')]?.() || null
  });
  // One transient reply. Never persist the data or fetch a URL supplied by a page.
  if(reply?.documentId!==s.documentId || (await videoState(run.tab)).run?.id!==run.id || !await match(run,s))return fail('off');
  return response?{ok:true,raw:reply.result?.raw,url:reply.result?.url}:{ok:true,catalog:reply.result};
}
async function tiktokCatalog(m,s){
  const {run}=await videoState(s.tab.id),key=core.locationKey(currentVideo(s));
  if(run?.kind!=='video' || run.id!==m.id || run.doc!==s.documentId || !key.startsWith('t/') ||
     !s.tab.active || !grantActive(run) || !Number.isInteger(m.index) || m.index<0 || m.index>4095 ||
     typeof m.src!=='string' || m.src.length>8192 || !await match(run,s))return fail('off');
  const [reply]=await chrome.scripting.executeScript({
    target:{tabId:run.tab,documentIds:[run.doc]},world:'MAIN',injectImmediately:true,
    args:[m.index,m.src,key==='t/feed'?'':key.slice(2)],
    func:(index,src,id)=>window[Symbol.for('ft.tiktokCatalog.v1')]?.(index,src,id)||null
  });
  if(reply?.documentId!==run.doc || (await videoState(run.tab)).run?.id!==run.id || !await match(run,s))return fail('off');
  return {ok:true,catalog:reply.result};
}
async function dispatchDirect(m,s) {
  const tab=s.tab.id;
  if(videoFlights.has(tab))return fail('busy');
  const controller=new AbortController();
  const flight={id:m.id,seq:m.seq,abort:controller};
  videoFlights.set(tab,flight);
  let release;
  try {
    const {lines}=m;
    if(!Array.isArray(lines)||!lines.length||lines.length>8||lines.some(t=>typeof t!=='string'||!t||core.clean(t)!==t))return fail('bad');
    const chars=lines.reduce((n,t)=>n+t.length,0);
    if(chars>1600||new Set(lines).size!==lines.length)return fail('bad');
    release=await translationSlot(tab,controller.signal);
    if(!release)return fail(controller.signal.reason==='superseded'?'superseded':'off');
    // 排队结束后，播放可能已经暂停、跳播或换卡。让该文档确认仍在等本批。
    const playing=await withDeadline(chrome.tabs.sendMessage(tab,{op:'video-valid',id:m.id,seq:m.seq},
      {documentId:s.documentId}),1000).catch(()=>null);
    if(controller.signal.aborted)return fail(controller.signal.reason==='superseded'?'superseded':'off');
    if(!playing?.ok)return {ok:false,error:'busy',wait:250};
    const permit=await serial(async()=>{
      const {run,automatic}=await videoState(tab);
      if(controller.signal.aborted)return fail(controller.signal.reason==='superseded'?'superseded':'off');
      if(!run?.doc||!FTDirect.known(run.provider)||run.site||run.id!==m.id||!grantActive(run)||
           !(await match(run,s)))return fail('off');
      if(run.failure)return fail(run.failure);
      if(run.failures>=3)return fail('retry-paused');
      if(run.kind==='video' && m.seq && m.seq<=run.skipThrough)return fail('superseded');
      if(run.display==='source')return fail('busy');
      if(!core.supportsPair(run.provider,run.source,run.target))return fail('video-language-provider');
      if(run.source==='auto'&&run.target===undefined ||
         lines.some(t=>!core.matchesSource(t,run.source)||!core.isLine(t)))return fail('bad');
      if(!(await chrome.tabs.get(run.tab)).active)return {ok:false,error:'busy',wait:600};
      if(run.next>Date.now())return {ok:false,error:'busy',wait:run.next-Date.now()};
      if(run.automatic&&(!grantActive(automatic)||automatic.generation!==run.grant))return fail('off');
      if(run.rule&&!await preference(currentVideo(s))){await stopVideoTab(tab);return fail('off');}
      run.sent+=chars;run.next=Date.now()+500;
      await store.set(progress(run,automatic));
      return {ok:true,run};
    });
    if(!permit.ok)return permit;
    const {run}=permit;
    // 上一批排队期间有可能已切换标签页。发送前再核对活动状态及页面摘要。
    const live=await chrome.tabs.get(run.tab).catch(()=>null);
    if(controller.signal.aborted || !live?.active || await pageHash(live.url,run.kind)!==run.digest){
      await serial(async()=>{
        const {run:current,automatic}=await videoState(tab),data={};
        if(current?.id===run.id){
          current.sent-=chars;
          Object.assign(data,progress(current,automatic));
        }else if(run.grant && automatic?.generation===run.grant && automatic.sent>=chars){
          data[automaticSlot(tab)]={...automatic,sent:automatic.sent-chars};
        }
        await store.set(data);
      });
      if(controller.signal.aborted)return fail(controller.signal.reason==='superseded'?'superseded':'off');
      return {ok:false,error:'busy',wait:600};
    }
    const deadline=[3500,5000,7500][run.failures||0];
    const site=core.locationKey(currentVideo(s)).split('/')[0];
    const result=await translateBatch(run,'video',lines,m.seq,videoTarget(run),controller.signal,()=>
      FTDirect.request(run.provider,run.source,lines,controller.signal,deadline,site==='t'||site==='y',site==='y',videoTarget(run)));
    return await serial(async()=>{
      const {run:current,automatic}=await videoState(tab);
      if(current?.id!==run.id||current.source!==run.source||current.target!==run.target||!grantActive(current)||!(await match(current,s)))return fail('off');
      // 取消只能丢弃过期结果和瞬时故障，已经收到的拒绝或限流仍须停发。
      if(controller.signal.aborted && (result.ok||result.error==='off'||core.retryDelay(result.error,1)))
        return fail(controller.signal.reason==='superseded'?'superseded':'off');
      if(result.ok){
        if(current.failures){current.failures=0;await store.set(progress(current,automatic));}
        return result;
      }
      // 仅直连有局部补译。YouTube 只拆服务明确指出大小或单项拒绝的批次。
      if(result.error==='cue-rejected')return controller.signal.aborted?fail('superseded'):result;
      if(result.error==='format' && site==='t')return result;
      if(current.kind==='video' && core.retryDelay(result.error,1)){
        const failures=(current.failures||0)+1;
        const wait=core.retryDelay(result.error,failures);
        current.failures=failures;
        // 不留请求正文。到点后播放器从当时位置重算，重走授权、限频和预算检查。
        if(wait)current.next=Math.max(current.next,Date.now()+wait);
        await store.set(progress(current,automatic));
        return wait?{...result,wait,retry:failures}:fail('retry-paused');
      }
      // 服务明确拒绝、限流和其余不可恢复的回复停发。
      current.failure=result.error==='provider-temporary'?'provider-http':result.error;
      current.automatic=false;
      // 旧请求返回期间，其他标签可能已给本站重新授权。
      await revokeSiteRule(current.rule,tab,siteRuleRevision(automatic||current));
      await store.remove(automaticSlot(tab));await saveVideo(current);
      return fail(current.failure);
    });
  } catch {return fail('network');}
  finally {videoFlights.delete(tab);release?.();}
}
async function translate(message,s) {
  if(paidBusy)return fail('busy');
  const tab=s.tab.id,abort=new AbortController();
  if(videoFlights.has(tab))return fail('busy');
  videoFlights.set(tab,{id:message.id,abort});
  paidBusy=true;
  let release;
  try {
    const lines=message.lines;
    if (!Array.isArray(lines) || !lines.length || lines.length>4 || lines.some(t=>typeof t!=='string' || t!==core.clean(t) || !core.isLine(t))) return fail('bad');
    const body=core.numbered(lines);
    if (body.length>660) return fail('bad');
    release=await translationSlot(tab,abort.signal,true);
    if(!release)return fail('off');
    // 官方文本跨入口排队。轮到本批时，播放器可能已经换片、跳播或暂停。
    const playing=await withDeadline(chrome.tabs.sendMessage(tab,{op:'video-valid',id:message.id,seq:message.seq},
      {documentId:s.documentId}),1000).catch(()=>null);
    if(!playing?.ok)return abort.signal.aborted?fail('off'):{ok:false,error:'busy',wait:250};
    const released=await serial(async()=>{
      const {nextAt}=await store.get('nextAt'),{run}=await videoState(tab);
      if(abort.signal.aborted || !(await chrome.tabs.get(tab)).active)return {ok:false,error:'busy',wait:600};
      if (!run?.doc || run.site || providerOf(run)!=='ft' || run.kind!=='video' || run.id!==message.id ||
          !grantActive(run) || !await match(run,s) || !Number.isSafeInteger(message.seq) || message.seq<1) return fail('off');
      if(run.display==='source')return fail('busy');
      if(!core.supportsPair('ft',run.source,run.target))return fail('video-language-provider');
      if (lines.some(t=>!core.matchesSource(t,run.source)))return fail('bad');
      if (Date.now()<nextAt) return {ok:false,error:'busy',wait:nextAt-Date.now()};
      run.sent+=body.length;
      await store.set({[videoSlot(tab)]:run,nextAt:Date.now()+1550});
      return {ok:true,run};
    });
    if (!released.ok) return released;
    const {run}=released;
    const result=await translateBatch(run,'video',lines,message.seq,videoTarget(run),abort.signal);
    const next=(await videoState(run.tab)).run;
    if(abort.signal.aborted || next?.id!==run.id || next.source!==run.source || next.target!==run.target ||
       !grantActive(next) || !await match(next,s))return fail('off');
    if(result.error==='gateway-busy')return serial(async()=>{
      const current=(await videoState(tab)).run;
      if(abort.signal.aborted||current?.id!==run.id||!grantActive(current))return fail('off');
      current.sent-=body.length;
      await saveVideo(current);
      return {ok:false,error:'busy',wait:1100};
    });
    return result;
  } catch { return fail(abort.signal.aborted?'off':'unknown'); }
  finally { paidBusy=false;videoFlights.delete(tab);release?.(); }
}
async function handle(m,s,options) {
  if(asPdf(s))return handlePdf(m,s);
  if(options||asPopup(s)){
    if(m.op==='reading-list'||m.op==='reading-remove')return serial(()=>readingLibrary(m,s));
    if(m.op==='float-settings')return {ok:true,...await floatSettings()};
    if(m.op==='float-save')return saveFloatSettings(m);
    if(m.op==='glossary-list')return {ok:true,profiles:await glossaries()};
    if(m.op==='glossary-save')return serial(()=>changeGlossary(m));
  }
  if(options){
    if(m.op==='site-list')return {ok:true,rules:await siteRules()};
    if(m.op==='site-save'||m.op==='site-remove')return serial(()=>changeSiteRule(m));
    return fail('bad');
  }
  if (asPopup(s)) {
    if(m.op==='float-toggle-popup')return saveFloatSettings({enabled:m.enabled});
    if(m.op==='visual-sync'){
      if(typeof m.enabled!=='boolean'||!Number.isInteger(m.tab))return fail('bad');
      return serial(()=>setTikTokVisual(m.tab,m.enabled));
    }
    if(m.op==='popup-settings')return serial(()=>savePopupSettings(m));
    if(m.op==='pdf-open')return openPdf(m.tab,m.opener);
    if(m.op==='ocr-open'){
      await chrome.tabs.create({url:pdfUrl+'?image=1',openerTabId:m.tab});
      return {ok:true};
    }
    if (m.op==='status') {
      const summary=m.summary===true;
      const pageSite=await siteContext(m.tab);
      if(m.kind==='input'){
        const run=await pageRun(m.tab,'input');
        const granted=!!run?.doc&&grantActive(run);
        const info=!summary&&granted&&
          await withDeadline(chrome.tabs.sendMessage(m.tab,{op:'input-stats'},{documentId:run.doc}),1000).catch(()=>null);
        return {ok:true,kind:'input',running:summary?granted:!!info?.active,provider:run?.provider,
          source:run?.source,target:run?core.pair(run.source,run.target)?.target:undefined,
          pageSite,info:info?.active?{active:true,error:run.failure,sent:run.sent,previewOnly:run.previewOnly}:null};
      }
      const keys=['y','b','t'].map(siteKey);
      const saved=await chrome.storage.local.get(keys);
      if(m.kind==='page'){
        const current=await pageRun(m.tab);
        const running=grantActive(current);
        let info,connection;
        if(running){
          if(!current.doc)connection='pending';
          else if(!summary)try{
            const stats=await withDeadline(chrome.tabs.sendMessage(m.tab,{op:'page-stats'},
              {documentId:current.doc}),1000);
            if(stats?.active)info={...stats,sentRequests:current.sentRequests||0,sentUtf16:current.sent,
              reservedUtf16:reservedChars(current.id)};
            else connection='lost';
          }catch{connection='lost';}
        }
        return {ok:true,login:true,running,provider:current?.provider,source:current?.source,
          target:current?core.pair(current.source,current.target)?.target:undefined,scope:current?.scope,kind:'page',info,connection,
          lookup:running&&current.lookup!==false,display:current?.display,
          pageSite,floatEnabled:(await floatSettings()).enabled,sites:keys.filter(k=>saved[k]).map(k=>k.at(-1))};
      }
      const {run,automatic}=await videoState(m.tab);
      let info;
      if(run&&!summary)try {
        info=await withDeadline(chrome.tabs.sendMessage(run.tab,{op:'stats'},run.doc?{documentId:run.doc}:{frameId:0}),1000);
      }catch{}
      const pref=grantActive(automatic)?automatic:null;
      const sites=keys.filter(k=>saved[k] && pref?.rule!==k).map(k=>k.at(-1));
      const siteProviders=Object.fromEntries(keys.filter(k=>FTDirect.known(saved[k]?.provider)).map(k=>[k.at(-1),saved[k].provider]));
      return {ok:true,login:true,running:!!run,
        provider:run?providerOf(run):pref?.provider,kind:run?.kind,source:run?.source||pref?.source,
        target:run?videoTarget(run):pref?videoTarget(pref):undefined,
        detectedAuto:!!run?.detectedAuto,display:run?.display||pref?.display||'dual',followTarget:(run||pref)?.target===undefined,
        armed:!!pref,always:!!pref?.rule,autoHere:pref?.tab===m.tab,pageSite,sites,siteProviders,info,visualRunning:visualRunning(m.tab)};
    }
    if(m.op==='popup-site-provider')return serial(async()=>{
      const t=await chrome.tabs.get(m.tab);
      const pref=t.active&&await preference(t.url);
      if(!pref||pref.rule!==siteKey(m.site)||pref.provider!==m.previous)return fail('off');
      if(!FTDirect.known(m.provider)||!core.supportsPair(m.provider,pref.source,pref.target))return fail('video-language-provider');
      const {rule,...saved}=pref;
      await chrome.storage.local.set({[rule]:{...saved,provider:m.provider,ruleRevision:crypto.randomUUID()}});
      return {ok:true};
    });
    if(m.op==='forget-site')return serial(async()=>{
      if(!['y','b','t'].includes(m.site))return fail('bad');
      const key=siteKey(m.site);
      const {run,automatic}=await videoState(m.tab);
      if(run?.rule===key || automatic?.rule===key)return stopVideoTab(m.tab,true);
      await revokeSiteRule(key);return {ok:true};
    });
    if(m.op==='stop')return serial(()=>m.kind==='page'?stopPage(m.tab):stopVideoTab(m.tab));
    if(m.op==='input-stop')return serial(()=>stopPage(m.tab,undefined,'input'));
    if(m.op==='input-begin')return beginPage(m.tab,m.source,m.provider,'site','input','dual',false,null,m.target,undefined,m.opened??null);
    if(m.op==='popup-video-display'||m.op==='popup-video-pause'){
      // 播放器走现有的显示/停止命令，避免仅改变弹窗外观，或在切到原文后继续送译。
      if(!Number.isInteger(m.tab)||!(await chrome.tabs.get(m.tab)).active)return fail('off');
      const {run}=await videoState(m.tab);
      const pause=m.op==='popup-video-pause';
      if(pause&&!run?.doc)return serial(()=>stopVideoTab(m.tab));
      if(!run?.doc||!grantActive(run)||!pause&&!validDisplay(m.display))return fail('off');
      return withDeadline(chrome.tabs.sendMessage(m.tab,{op:m.op,id:run.id,display:m.display},
        {documentId:run.doc}),3000).catch(()=>fail('off'));
    }
    if(m.op==='page-lookup')return serial(()=>setPageLookup(m.tab,m.enabled));
    if(m.op==='page-display')return serial(()=>displayPage(m.tab,m.display));
    if(m.op==='begin' && m.kind==='page')return beginPage(m.tab,m.source,m.provider,m.scope,'page',m.display,m.fast===true,null,m.target,m.lookup,m.opened??null);
    if(m.op==='begin'&&!m.automatic)return serial(()=>begin(m.tab,m.source,!!m.reload,!!m.site,m.provider,m.kind,null,m.display??'dual',m.always===true,m.target,m.revokeSite===true,m.opened??null));
    return fail('bad');
  }
  if (!asTop(s)) return fail('denied');
  if(m.op==='visual-sample'||m.op==='visual-heartbeat')return sampleTikTokVisual(m,s);
  if(m.op==='reading-saved'||m.op==='reading-save')return serial(()=>updateReading(m,s));
  if(m.op==='float-status')return floatStatus(m,s);
  if(m.op==='float-toggle')return togglePageFloat(m,s);
  if(m.kind==='input'){
    if(m.op==='translate')return translatePage(m,s);
    if(m.op==='input-cancel')return serial(()=>cancelInput(m,s));
    if(m.op==='ended')return serial(async()=>{
      const run=await pageRun(s.tab.id,'input');
      if(run?.doc===s.documentId)await stopPage(s.tab.id,m.id,'input');
      return {ok:true};
    });
    return fail('bad');
  }
  if(m.op==='video-start'||m.op==='video-quick-start'||videoCommands.has(m.op))return serial(()=>playerAction(m,s));
  if(m.op==='video-catalog'||m.op==='video-response')return playerData(m,s);
  if(m.op==='tiktok-catalog')return tiktokCatalog(m,s);
  if(m.op==='claim')return serial(()=>claim(s,m.kind,m.key,m.media));
  if(m.op==='ended')return serial(async()=>{
    if(m.kind==='page'){
      const current=await pageRun(s.tab.id);
      if(current?.doc===s.documentId)await stopPage(s.tab.id,m.id);
      return {ok:true};
    }
    const {run}=await videoState(s.tab.id);
    if(run?.doc===s.documentId && run.id===m.id)await stopVideo(run.tab,run.id);
    return {ok:true};
  });
  if(m.op==='translate') {
    if(m.kind==='page')return translatePage(m,s);
    const {run}=await videoState(s.tab.id);
    if(!run||run.id!==m.id||run.doc!==s.documentId)return fail('off');
    return FTDirect.known(run.provider)?dispatchDirect(m,s):translate(m,s);
  }
  return fail('bad');
}
chrome.runtime.onMessage.addListener((m,s,respond)=>{
  authorizedMessage(m,s).then(respond,()=>respond(fail('unknown')));
  return true;
});
chrome.tabs.onRemoved.addListener(tab=>serial(async()=>{
  await closePdf(tab);
  await stopPage(tab);
  await stopPage(tab,undefined,'input');
  await stopVideoTab(tab);
}).catch(()=>{}));
chrome.tabs.onUpdated.addListener((tab,changes)=>{
  if(!changes.url && !changes.status)return;
  void followPageNavigation(tab,changes).catch(()=>{});
  serial(async()=>{
    if(changes.status==='loading' || changes.url && changes.url.split('?')[0]!==pdfUrl)
      await closePdf(tab);
    for(const kind of ['page','input']){
      const run=await pageRun(tab,kind);
      if(run && !run.origin && (changes.url && await pageHash(changes.url,kind)!==run.digest ||
         changes.status==='loading' && !changes.url && (!run.doc ||
         !(await withDeadline(chrome.tabs.sendMessage(tab,{op:kind+'-stats'},{documentId:run.doc}),750).catch(()=>null))?.active)))
        await stopPage(tab,run.id,kind);
    }
    const {run,automatic}=await videoState(tab);
    if(automatic) {
      // 离开已授权域后 Chrome 可能省略 URL。拿不到明确同源证据时不能保留自动授权。
      const url=changes.url||(await chrome.tabs.get(tab).catch(()=>null))?.url;
      if(!url || new URL(url).origin!==automatic.origin){await stopVideoTab(tab);return;}
    }
    if(run?.tab!==tab)return;
    if(changes.url && await pageHash(changes.url,run.kind)!==run.digest)await stopVideo(tab,run.id);
    else if(changes.status==='loading' && run.doc && !changes.url) {
      // 仅在真实换文档时释放。站内 fragment 与 history 更新不等于重载。
      try {
        const r=await withDeadline(chrome.tabs.sendMessage(tab,{op:'stats'},{documentId:run.doc}),750);
        if(!r?.active)await stopVideo(tab,run.id);
      } catch {await stopVideo(tab,run.id);}
    }
  }).catch(()=>{});
});
chrome.alarms.onAlarm.addListener(a=>{
  const match=/^ft-video-expiry\.(\d+)$/.exec(a.name);
  if(!match)return;
  const tab=Number(match[1]);
  serial(async()=>{
    const {run,automatic}=await videoState(tab);
    if(automatic && !grantActive(automatic))await stopVideoTab(tab);
    else if(run && !grantActive(run))await stopVideo(tab,run.id);
    else await updateVideoAlarm(tab);
  }).catch(()=>{});
});
