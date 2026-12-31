'use strict';
importScripts('core.js','direct.js','translation-services.js','site-rules.js','glossary.js','page-worker.js','page-float-worker.js','pdf-worker.js');
const ORIGIN='http://127.0.0.1:5214';
const store=chrome.storage.session;
const core=FTCore;
const pop=chrome.runtime.getURL('popup.html');
const optionsUrl=chrome.runtime.getURL('options.html');
const pdfUrl=chrome.runtime.getURL('pdf.html');
let paidBusy=false,control=Promise.resolve();
const videoFlights=new Map();
const translationQueues=new Map(),activeTranslations=new Map();
let translating=0;

// 以标签轮转，同一标签的连续网页批次不会抢占其他标签的下一次机会。
function pumpTranslations(){
  while(translating<4){
    const entry=[...translationQueues].find(([tab])=>(activeTranslations.get(tab)||0)<2);
    if(!entry)return;
    const [tab,queue]=entry,job=queue.shift();
    translationQueues.delete(tab);
    if(queue.length)translationQueues.set(tab,queue);
    job.signal.removeEventListener('abort',job.cancel);
    translating++;
    activeTranslations.set(tab,(activeTranslations.get(tab)||0)+1);
    job.resolve(()=>{
      const total=activeTranslations.get(tab)-1;
      if(total)activeTranslations.set(tab,total);else activeTranslations.delete(tab);
      translating--;
      pumpTranslations();
    });
  }
}
function translationSlot(tab,signal){
  if(signal.aborted)return Promise.resolve(null);
  return new Promise(resolve=>{
    const queue=translationQueues.get(tab)||[];
    const job={signal,resolve,cancel:()=>{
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
const state=()=>store.get(['token','nextAt']);
const videoSlot=tab=>'ftVideo.'+tab;
const automaticSlot=tab=>'ftVideoGrant.'+tab;
const saveVideo=run=>store.set({[videoSlot(run.tab)]:run});
async function videoState(tab){
  const key=videoSlot(tab),grant=automaticSlot(tab);
  const saved=await store.get([key,grant]);
  return {run:saved[key],automatic:saved[grant]};
}
function asPopup(s) { return s.id===chrome.runtime.id && s.url===pop; }
function asTop(s) { return s.id===chrome.runtime.id && Number.isInteger(s.tab?.id) && s.frameId===0 && s.documentId && !!core.pageKey(s.url); }
async function pageHash(url,kind='video') {
  const key=kind==='video'?core.locationKey(url):core.pageKey(url,true);
  if (!key) return '';
  const hash=await crypto.subtle.digest('SHA-256',new TextEncoder().encode(key));
  return Array.from(new Uint8Array(hash),x=>x.toString(16).padStart(2,'0')).join('');
}
async function api(path,token,body,rid,abort) {
  const headers={'Content-Type':'application/json'};
  if (token) headers.Authorization='Bearer '+token;
  if (rid) { headers['X-FT-Request-Id']=rid; headers['X-FT-Workload']='text'; }
  const timeout=AbortSignal.timeout(24000);
  const res=await fetch(ORIGIN+path,{method:'POST',credentials:'omit',referrerPolicy:'no-referrer',
    cache:'no-store',redirect:'error',signal:abort?AbortSignal.any([timeout,abort]):timeout,
    headers,body:body?JSON.stringify(body):undefined});
  if (!res.ok) return fail(({401:'auth',402:'quota',403:'denied',409:'conflict',429:'limit'})[res.status]||'http-'+res.status);
  return {ok:true,data:res.status===204?null:await res.json().catch(()=>null)};
}
async function fingerprint() {
  let {installation}=await chrome.storage.local.get('installation');
  if (!installation) { installation=crypto.randomUUID(); await chrome.storage.local.set({installation}); }
  return installation;
}
async function login(email,password) {
  if ((await state()).token) return fail('active');
  if (!email?.trim() || !password) return fail('auth');
  const r=await api('/api/v1/auth/login','',{email:email.trim(),password,deviceFingerprint:await fingerprint(),deviceName:'FT Chrome 字幕原型'});
  if (!r.ok) return r;
  if (typeof r.data?.accessToken!=='string') return fail('auth');
  await revokePageRuns(()=>true);
  await store.set({token:r.data.accessToken});
  return {ok:true};
}
const expiresAlarm=tab=>'ft-video-expiry.'+tab;
const ttl=30*60*1000;
const providerOf=r=>r?.site?'pair':r?.provider||'ft';
// During pushState navigation Chrome keeps the document's original sender.url.
// Use it only to bind the origin. Require the live top tab and content script to agree on the video.
function currentVideo(s){
  const url=s.tab?.url;
  return asTop(s) && core.locationKey(url) && new URL(s.url).origin===new URL(url).origin ? url : '';
}
const validDisplay=mode=>['source','dual','target'].includes(mode);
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
  await store.remove(videoSlot(tab));
  await updateVideoAlarm(tab);
  const doc=run.doc||run.requester;
  void chrome.tabs.sendMessage(tab,{op:'clear',id:run.id},doc?{documentId:doc}:{frameId:0}).catch(()=>{});
  return {ok:true};
}
// Site preferences contain no page, user, resource or subtitle identifiers. Session
// budgets survive tab changes but not a browser restart. A manual stop revokes the rule.
const ruleKey=url=>{
  const site=core.locationKey(url).split('/')[0];
  return site?'ftVideoAuto.'+site:'';
};
const budgetKey=key=>key+'.budget';
async function preference(url){
  const key=ruleKey(url);
  if(!key)return null;
  const p=(await chrome.storage.local.get(key))[key];
  if(!FTDirect.known(p?.provider) || !['auto','en','zh'].includes(p.source) || !validDisplay(p.display))return null;
  return {rule:key,provider:p.provider,source:p.source,display:p.display};
}
async function forgetRule(key){
  if(!/^ftVideoAuto\.[ybt]$/.test(key))return;
  await chrome.storage.local.remove(key);
  // 已明确授权的其他标签可能仍在用这个窗口。清除偏好不退还已发送额度。
}
async function autoGrant(tab,url,pref){
  const key=budgetKey(pref.rule);
  let budget=(await store.get(key))[key];
  if(!(budget?.until>Date.now())){
    budget={sent:0,until:Date.now()+ttl};
    await store.set({[key]:budget});
  }
  return {...pref,tab,generation:crypto.randomUUID(),origin:new URL(url).origin,sent:0,until:budget.until};
}
function progress(run,automatic){
  const data={[videoSlot(run.tab)]:run};
  if(run.automatic && automatic){
    // 重载或换片仍复用本标签的计数与重试进度。站点规则的总字符上限另行累计。
    data[automaticSlot(run.tab)]={...automatic,sent:run.sent,next:run.next,failures:run.failures||0};
  }
  return data;
}
async function stopVideoTab(tab,forget=false){
  if(!Number.isInteger(tab))return {ok:true};
  const {run,automatic}=await videoState(tab);
  if(forget)await forgetRule(automatic?.rule||run?.rule);
  await store.remove(automaticSlot(tab));
  if(run)await stopVideo(tab,run.id);
  else await updateVideoAlarm(tab);
  return {ok:true};
}
async function logout() {
  const {token}=await state();
  for(const [key,run] of Object.entries(await store.get(null))){
    if(/^ftVideo\.\d+$/.test(key)&&providerOf(run)==='ft')await stopVideo(run.tab,run.id);
  }
  await revokePageRuns(()=>true);
  await store.remove('token');
  if (!token) return {ok:true};
  try { const r=await api('/api/v1/auth/logout',token);return r.ok?{ok:true}:r; }
  catch {return fail('logout');}
}
function publicGrant(r) {
  return {ok:true,id:r.id,source:r.source,site:!!r.site,provider:providerOf(r),kind:r.kind,
    failures:r.failures||0,automatic:!!r.automatic,always:!!r.rule,fromPlayer:!!r.requester,display:r.display||'dual',until:r.until};
}
// 播放器入口只允许当前文档、前台标签和明确选择的字幕服务。登录与付费入口留在扩展弹窗。
async function playerAction(m,s) {
  const {run,automatic}=await videoState(s.tab.id);
  if (videoCommands.has(m.op)) {
    if (run?.kind!=='video' || run.doc!==s.documentId || run.id!==m.id || !await match(run,s)) return fail('off');
    if(m.op==='video-stop')return stopVideoTab(run.tab,true);
    if(m.op==='video-provider'){
      if(!run.site || !FTDirect.known(m.provider) || Date.now()>=run.until ||
         !core.locationKey(currentVideo(s)).startsWith('t/') || !s.tab.active ||
         !(await chrome.tabs.get(run.tab)).active)return fail('off');
      // 用户在播放器明确选服务后，沿用当前文档的授权、截止时间和计数。
      run.site=false;run.provider=m.provider;
      await store.set(progress(run,automatic));
      return {ok:true};
    }
    if(m.op==='video-skip' || m.op==='video-retry'){
      if(!FTDirect.known(run.provider) || run.site || Date.now()>=run.until)return fail('off');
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
      if(!FTDirect.known(run.provider)&&!run.site || !['en','zh'].includes(m.source) ||
         run.failure || Date.now()>=run.until || m.detect && run.source!=='auto' && !run.detectedAuto ||
         !s.tab.active || !(await chrome.tabs.get(run.tab)).active)return fail('off');
      run.detectedAuto=m.detect===true;
      run.source=m.source;await saveVideo(run);return {ok:true};
    }
    if(!validDisplay(m.display))return fail('bad');
    run.display=m.display;
    const saved={[videoSlot(run.tab)]:run};
    if(run.automatic && automatic){
      saved[automaticSlot(run.tab)]={...automatic,display:m.display};
      const pref=automatic.rule&&await preference(currentVideo(s));
      if(pref?.provider===automatic.provider&&pref.source===automatic.source)
        await chrome.storage.local.set({[automatic.rule]:{source:pref.source,provider:pref.provider,display:m.display}});
    }
    await store.set(saved);return {ok:true};
  }
  if(run?.until>Date.now())return fail('occupied');
  const pair=m.provider==='pair';
  if (!FTDirect.known(m.provider) && !pair || pair && m.automatic ||
      !s.tab.active || !m.key || core.locationKey(currentVideo(s))!==m.key || !validDisplay(m.display)) return fail('denied');
  return begin(s.tab.id,m.source,false,pair,pair?'ft':m.provider,'video',m.automatic===true,s,m.display,m.always===true);
}
// 默认 FT 只服务原弹窗授权。直连必须显式选定厂商。
async function begin(tab,source,reload=false,site=false,provider='ft',kind='video',automatic=false,owner=null,display='dual',always=false) {
  if(always && automatic)return fail('bad');
  automatic=automatic||always;
  const detect=source==='auto' && (site || FTDirect.known(provider));
  if(!Number.isInteger(tab)||!detect&&!['en','zh'].includes(source)||kind!=='video')return fail('page');
  const direct=FTDirect.known(provider);
  if(!direct && provider!=='ft' || automatic && (!direct||site) || site && direct)return fail('bad');
  const {token}=await state();
  const t=await chrome.tabs.get(tab);
  if(owner && (!t.active || core.locationKey(t.url)!==core.locationKey(currentVideo(owner))))return fail('off');
  if(site && !core.locationKey(t.url).startsWith('t/'))return fail('page');
  if(!direct && !token && !site)return fail('auth');
  const digest=await pageHash(t.url,kind);
  if(!digest || direct && !t.active)return fail('page');
  await stopVideoTab(tab);
  const run={tab,kind,provider,source,digest,site:!!site,id:crypto.randomUUID(),until:Date.now()+30000,sent:0,automatic};
  if(owner){run.requester=owner.documentId;run.display=display;}
  const info={[videoSlot(tab)]:run},grant=automaticSlot(tab);
  if(always){
    const rule=ruleKey(t.url);
    if(!rule)return fail('page');
    info[grant]=await autoGrant(tab,t.url,{rule,source,provider,display});
    run.rule=rule;
    await chrome.storage.local.set({[rule]:{source,provider,display}});
  }else if(automatic)info[grant]={tab,generation:crypto.randomUUID(),origin:new URL(t.url).origin,source,provider,display,until:Date.now()+ttl,sent:0};
  if(info[grant])run.grant=info[grant].generation;
  await store.set(info);
  await updateVideoAlarm(tab);
  try {
    if(reload) await chrome.tabs.reload(tab);
    else {
      const target=owner?{documentId:owner.documentId}:{frameId:0};
      const ready=await withDeadline(chrome.tabs.sendMessage(tab,{op:'activate'},target),1200);
      if(!ready?.ok)throw Error();
    }
    return {ok:true};
  } catch { await stopVideoTab(tab,true);return fail('reload'); }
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
async function claim(s,kind='video',key='') {
  if(kind!=='video' || !asTop(s) || !s.tab.active)return fail('off');
  const {token}=await state();
  let {run,automatic}=await videoState(s.tab.id);
  const url=currentVideo(s);
  if(!url || !key || core.locationKey(url)!==key)return fail('off');
  // A rule is read by site from the verified top tab, never from page events.
  if(run && Date.now()>=run.until){
    await stopVideo(run.tab,run.id);
    run=null;
  }
  if(!run && !(automatic?.until>Date.now())){
    const pref=await preference(url);
    if(pref)automatic=await autoGrant(s.tab.id,url,pref);
  }
  // 换视频后仅在原授权范围内重新申请。页面脚本不能指定服务、方向或跨域携带授权。
  if(!run && automatic?.tab===s.tab.id && automatic.until>Date.now() &&
      FTDirect.known(automatic.provider) && s.tab.active && new URL(url).origin===automatic.origin) {
    run={...automatic,automatic:true,kind,site:false,id:crypto.randomUUID(),grant:automatic.generation,sent:automatic.sent||0,digest:await pageHash(url)};
  }
  if (!run || run.kind!==kind || run.requester && run.requester!==s.documentId || (!token&&!run.site&&!FTDirect.known(run.provider)) ||
      Date.now()>=run.until || run.doc || !(await match(run,s)))return fail('off');
  run.doc=s.documentId;
  run.until=run.automatic?Math.min(automatic?.until||0,Date.now()+ttl):Date.now()+ttl;
  if(run.until<=Date.now())return fail('off');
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
     run.id!==m.id || run.failure || Date.now()>=run.until || !response && !s.tab.active ||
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
     !s.tab.active || Date.now()>=run.until || !Number.isInteger(m.index) || m.index<0 || m.index>4095 ||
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
      if(!run?.doc||!FTDirect.known(run.provider)||run.site||run.id!==m.id||Date.now()>=run.until||
           !(await match(run,s)))return fail('off');
      if(run.failure)return fail(run.failure);
      if(run.failures>=3)return fail('retry-paused');
      if(run.kind==='video' && m.seq && m.seq<=run.skipThrough)return fail('superseded');
      if(run.display==='source')return fail('busy');
      if(lines.some(t=>core.language(t)!==run.source || !core.isLine(t)))return fail('bad');
      if(!(await chrome.tabs.get(run.tab)).active)return {ok:false,error:'busy',wait:600};
      if(run.next>Date.now())return {ok:false,error:'busy',wait:run.next-Date.now()};
      if(run.automatic&&(!automatic||automatic.generation!==run.grant||automatic.until<=Date.now()))return fail('off');
      const key=run.rule&&budgetKey(run.rule);
      const budget=key?(await store.get(key))[key]:null;
      if(run.sent+chars>24000 || budget && budget.sent+chars>24000){
        run.failure='direct-budget';run.automatic=false;
        await forgetRule(run.rule);
        await store.remove(automaticSlot(tab));await saveVideo(run);
        return fail(run.failure);
      }
      run.sent+=chars;run.next=Date.now()+500;
      const data=progress(run,automatic);
      if(budget)data[key]={...budget,sent:budget.sent+chars};
      await store.set(data);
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
        if(run.rule){
          const key=budgetKey(run.rule),budget=(await store.get(key))[key];
          if(budget?.until===run.until)data[key]={...budget,sent:budget.sent-chars};
        }
        await store.set(data);
      });
      if(controller.signal.aborted)return fail(controller.signal.reason==='superseded'?'superseded':'off');
      return {ok:false,error:'busy',wait:600};
    }
    const deadline=[3500,5000,7500][run.failures||0];
    const site=core.locationKey(currentVideo(s)).split('/')[0];
    const result=await FTDirect.request(run.provider,run.source,lines,controller.signal,deadline,site==='t'||site==='y',site==='y');
    return await serial(async()=>{
      const {run:current,automatic}=await videoState(tab);
      if(current?.id!==run.id||current.source!==run.source||Date.now()>=run.until||!(await match(current,s)))return fail('off');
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
      await forgetRule(current.rule);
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
    release=await translationSlot(tab,abort.signal);
    if(!release)return fail('off');
    const released=await serial(async()=>{
      const {token,nextAt}=await state(),{run}=await videoState(tab);
      if(abort.signal.aborted || !(await chrome.tabs.get(tab)).active)return {ok:false,error:'busy',wait:600};
      if (!token || !run?.doc || run.site || providerOf(run)!=='ft' || run.kind!=='video' || run.id!==message.id || Date.now()>=run.until || !await match(run,s)) return fail('off');
      if(run.display==='source')return fail('busy');
      if (lines.some(t=>core.language(t)!==run.source)) return fail('bad');
      if (Date.now()<nextAt) return {ok:false,error:'busy',wait:nextAt-Date.now()};
      if (run.sent+body.length>1800) return fail('budget');
      run.sent+=body.length;
      await store.set({[videoSlot(tab)]:run,nextAt:Date.now()+1550});
      return {ok:true,token,run};
    });
    if (!released.ok) return released;
    const {token,run}=released, english=run.source==='en';
    const t=performance.now();
    const r=await api('/v1/chat/completions',token,{
      model:'qwen-mt-flash',messages:[{role:'user',content:body}],
      translation_options:{source_lang:english?'English':'Chinese',target_lang:english?'Chinese':'English'}
    },crypto.randomUUID(),abort.signal);
    const ms=Math.round(performance.now()-t);
    const next=(await videoState(run.tab)).run;
    if(abort.signal.aborted || next?.id!==run.id || Date.now()>=run.until || !await match(next,s))return fail('off');
    if(!r.ok)return r;
    const obj=r.data;
    const reply=obj?.choices?.[0];
    const out=reply?.finish_reason==='stop' ? core.split(reply.message?.content,lines.length):null;
    const plain=typeof reply?.message?.content==='string'?reply.message.content:'';
    const rows=plain.split(/\r?\n/).filter(t=>t.trim()).length;
    if (!out || out.some(t=>t.length>1200)) {
      const tags=Array.from(plain.matchAll(/[\[［]([0-9]{2})[\]］]/gu));
      return {...fail('format'),format:{
        expected:lines.length,rows,markers:tags.length,stop:reply?.finish_reason==='stop',
        ordered:tags.every((m,i)=>+m[1]===i+1),
        prefix:!!tags.length && !!core.clean(plain.slice(0,tags[0].index)),
        empty:tags.filter((m,i)=>!core.clean(plain.slice(m.index+m[0].length,tags[i+1]?.index??plain.length))).length
      }};
    }
    return {ok:true,out,ms,wrapped:rows!==lines.length,inTokens:+obj.usage?.prompt_tokens||0,outTokens:+obj.usage?.completion_tokens||0,chars:body.length};
  } catch { return fail(abort.signal.aborted?'off':'unknown'); }
  finally { paidBusy=false;videoFlights.delete(tab);release?.(); }
}
async function handle(m,s) {
  if(asPdf(s))return handlePdf(m,s);
  const options=s.id===chrome.runtime.id && s.url?.split(/[?#]/,1)[0]===optionsUrl;
  if(options||asPopup(s)){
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
    if(m.op==='float-toggle-popup')return toggleFloatFromPopup(m.enabled);
    if(m.op==='popup-settings')return serial(()=>savePopupSettings(m));
    if(m.op==='pdf-open')return openPdf(m.tab,m.opener);
    if(m.op==='ocr-open'){
      await chrome.tabs.create({url:pdfUrl+'?image=1',openerTabId:m.tab});
      return {ok:true};
    }
    if (m.op==='status') {
      const pageSite=await siteContext(m.tab);
      if(m.kind==='input'){
        const run=await pageRun(m.tab,'input');
        const info=run?.doc && run.until>Date.now() &&
          await withDeadline(chrome.tabs.sendMessage(m.tab,{op:'input-stats'},{documentId:run.doc}),1000).catch(()=>null);
        return {ok:true,kind:'input',running:!!info?.active,provider:run?.provider,
          source:run?.source,pageSite,info:info?.active?{active:true,error:run.failure,sent:run.sent,previewOnly:run.previewOnly}:null};
      }
      const {token}=await state();
      const keys=['y','b','t'].map(s=>'ftVideoAuto.'+s);
      const saved=await chrome.storage.local.get(keys);
      if(m.kind==='page'){
        const current=await pageRun(m.tab);
        const running=current?.until>Date.now();
        let info,connection;
        if(running){
          if(!current.doc)connection='pending';
          else try{
            const stats=await withDeadline(chrome.tabs.sendMessage(m.tab,{op:'page-stats'},
              {documentId:current.doc}),1000);
            if(stats?.active)info={...stats,sentRequests:current.sentRequests||0,sentUtf16:current.sent,
              reservedUtf16:reservedChars(current.id)};
            else connection='lost';
          }catch{connection='lost';}
        }
        return {ok:true,login:!!token,running,provider:current?.provider,source:current?.source,scope:current?.scope,kind:'page',info,connection,
          pageSite,floatEnabled:(await floatSettings()).enabled,sites:keys.filter(k=>saved[k]).map(k=>k.at(-1))};
      }
      const {run,automatic}=await videoState(m.tab);
      let info;
      if(run)try {
        info=await withDeadline(chrome.tabs.sendMessage(run.tab,{op:'stats'},run.doc?{documentId:run.doc}:{frameId:0}),1000);
      }catch{}
      const pref=automatic?.until>Date.now()?automatic:null;
      const sites=keys.filter(k=>saved[k] && pref?.rule!==k).map(k=>k.at(-1));
      return {ok:true,login:!!token,running:!!run,
        provider:run?providerOf(run):pref?.provider,kind:run?.kind,source:run?.source||pref?.source,
        armed:!!pref,always:!!pref?.rule,autoHere:pref?.tab===m.tab,pageSite,sites,info};
    }
    if(m.op==='login')return serial(()=>login(m.email,m.password));
    if(m.op==='logout')return serial(logout);
    if(m.op==='forget-site')return serial(async()=>{
      if(!['y','b','t'].includes(m.site))return fail('bad');
      const key='ftVideoAuto.'+m.site;
      const {run,automatic}=await videoState(m.tab);
      if(run?.rule===key || automatic?.rule===key)return stopVideoTab(m.tab,true);
      await forgetRule(key);return {ok:true};
    });
    if(m.op==='stop')return serial(()=>m.kind==='page'?stopPage(m.tab):stopVideoTab(m.tab,true));
    if(m.op==='input-stop')return serial(()=>stopPage(m.tab,undefined,'input'));
    if(m.op==='input-begin')return beginPage(m.tab,m.source,m.provider,'site','input');
    if(m.op==='page-display')return serial(()=>displayPage(m.tab,m.display));
    if(m.op==='begin' && m.kind==='page')return beginPage(m.tab,m.source,m.provider,m.scope,'page',m.display,m.fast===true);
    if(m.op==='begin')return serial(()=>begin(m.tab,m.source,!!m.reload,!!m.site,m.provider,m.kind,!!m.automatic,null,'dual',m.always===true));
    return fail('bad');
  }
  if (!asTop(s)) return fail('denied');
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
  if(m.op==='video-start'||videoCommands.has(m.op))return serial(()=>playerAction(m,s));
  if(m.op==='video-catalog'||m.op==='video-response')return playerData(m,s);
  if(m.op==='tiktok-catalog')return tiktokCatalog(m,s);
  if(m.op==='claim')return serial(()=>claim(s,m.kind,m.key));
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
  handle(m,s).then(respond,()=>respond(fail('unknown')));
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
  serial(async()=>{
    if(changes.status==='loading' || changes.url && changes.url.split('?')[0]!==pdfUrl)
      await closePdf(tab);
    for(const kind of ['page','input']){
      const run=await pageRun(tab,kind);
      if(run && (changes.url && await pageHash(changes.url,kind)!==run.digest ||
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
    if(automatic && Date.now()>=automatic.until)await stopVideoTab(tab);
    else if(run && Date.now()>=run.until)await stopVideo(tab,run.id);
    else await updateVideoAlarm(tab);
  }).catch(()=>{});
});
