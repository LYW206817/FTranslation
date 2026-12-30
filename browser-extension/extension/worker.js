'use strict';
importScripts('core.js','direct.js');
const ORIGIN='http://127.0.0.1:5214';
const store=chrome.storage.session;
const core=FTCore;
const pop=chrome.runtime.getURL('popup.html');
let busy=false,flight=null,control=Promise.resolve();
const serial=fn=>{ const p=control.then(fn,fn); control=p.catch(()=>{});return p; };
const fail=error=>({ok:false,error});
const state=()=>store.get(['token','run','nextAt','automatic']);
function asPopup(s) { return s.id===chrome.runtime.id && s.url===pop; }
function asTop(s) { return s.id===chrome.runtime.id && Number.isInteger(s.tab?.id) && s.frameId===0 && s.documentId && !!core.pageKey(s.url); }
async function pageHash(url,kind='video') {
  const key=kind==='page'?core.pageKey(url):core.locationKey(url);
  if (!key) return '';
  const hash=await crypto.subtle.digest('SHA-256',new TextEncoder().encode(key));
  return Array.from(new Uint8Array(hash),x=>x.toString(16).padStart(2,'0')).join('');
}
async function api(path,token,body,rid) {
  const headers={'Content-Type':'application/json'};
  if (token) headers.Authorization='Bearer '+token;
  if (rid) { headers['X-FT-Request-Id']=rid; headers['X-FT-Workload']='text'; }
  const res=await fetch(ORIGIN+path,{method:'POST',credentials:'omit',referrerPolicy:'no-referrer',
    cache:'no-store',redirect:'error',signal:AbortSignal.timeout(24000),headers,body:body?JSON.stringify(body):undefined});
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
  await store.set({token:r.data.accessToken});
  return {ok:true};
}
const expiresAlarm='ft-session-expiry';
const ttl=30*60*1000;
const providerOf=r=>r?.site?'pair':r?.provider||'ft';
const supportedVideo=url=>!!core.locationKey(url);
async function stop(expected) {
  const {run}=await state();
  if (!run || expected && expected!==run.id) return {ok:true};
  if (flight?.id===run.id) flight.abort.abort();
  await store.remove('run');
  try { await chrome.tabs.sendMessage(run.tab,{op:'clear',id:run.id},{frameId:0}); } catch {}
  return {ok:true};
}
async function stopAll() {
  await store.remove('automatic');
  await chrome.alarms.clear(expiresAlarm);
  return stop();
}
async function logout() {
  const {token}=await state();
  await stopAll();
  await store.remove('token');
  if (!token) return {ok:true};
  try { const r=await api('/api/v1/auth/logout',token);return r.ok?{ok:true}:r; }
  catch {return fail('logout');}
}
function publicGrant(r) {
  return {ok:true,id:r.id,source:r.source,site:!!r.site,provider:providerOf(r),kind:r.kind,
    automatic:!!r.automatic,until:r.until};
}
// 沿用旧调用签名。默认 FT 只服务旧字幕流程。直连必须显式选定厂商。
async function begin(tab,source,reload=false,site=false,provider='ft',kind='video',automatic=false) {
  if(!Number.isInteger(tab)||!['en','zh'].includes(source)||!['video','page'].includes(kind))return fail('page');
  const direct=FTDirect.known(provider);
  if(!direct && provider!=='ft' || kind==='page' && (!direct||reload||site||automatic) ||
      automatic && (!direct||site) || site && direct)return fail('bad');
  const {token}=await state();
  const t=await chrome.tabs.get(tab);
  if(site && !core.locationKey(t.url).startsWith('t/'))return fail('page');
  if(!direct && !token && !site)return fail('auth');
  const digest=await pageHash(t.url,kind);
  if(!digest || direct && !t.active)return fail('page');
  await stopAll();
  const run={tab,kind,provider,source,digest,site:!!site,id:crypto.randomUUID(),until:Date.now()+30000,sent:0,automatic};
  const info={run};
  // 仅当前标签、当前站点，最多 30 分钟。关闭浏览器或主动停止即撤销。
  if(automatic)info.automatic={tab,origin:new URL(t.url).origin,source,provider,until:Date.now()+ttl,sent:0};
  await store.set(info);
  await chrome.alarms.create(expiresAlarm,{when:run.until});
  try {
    if(reload) await chrome.tabs.reload(tab);
    else {
      if(kind==='page'){
        await chrome.scripting.executeScript({target:{tabId:tab,frameIds:[0]},files:['core.js','reader.js']});
      }
      const ready=await chrome.tabs.sendMessage(tab,{op:kind==='page'?'read-page':'activate'},{frameId:0});
      if(!ready?.ok)throw Error();
    }
    return {ok:true};
  } catch { await stopAll();return fail(kind==='page'?'injection':'reload'); }
}
async function match(run,s) {
  if (!run || run.tab!==s.tab.id || !asTop(s) || (run.doc && s.documentId!==run.doc)) return false;
  const t=await chrome.tabs.get(s.tab.id);
  return run.digest===await pageHash(t.url,run.kind) && run.digest===await pageHash(s.url,run.kind);
}
async function claim(s,kind='video') {
  let {token,run,automatic}=await state();
  if(!asTop(s))return fail('off');
  // 换视频后仅在原授权范围内重新申请。页面脚本不能指定服务、方向或跨域携带授权。
  if(!run && kind==='video' && automatic?.tab===s.tab.id && automatic.until>Date.now() &&
      FTDirect.known(automatic.provider) && s.tab.active && supportedVideo(s.url) &&
      new URL(s.url).origin===automatic.origin) {
    run={...automatic,automatic:true,kind,site:false,id:crypto.randomUUID(),sent:automatic.sent||0,digest:await pageHash(s.url)};
  }
  if (!run || run.kind!==kind || (!token&&!run.site&&!FTDirect.known(run.provider)) ||
      Date.now()>=run.until || run.doc || !(await match(run,s)))return fail('off');
  run.doc=s.documentId;
  run.until=run.automatic?Math.min(automatic?.until||0,Date.now()+ttl):Date.now()+ttl;
  if(run.until<=Date.now())return fail('off');
  await store.set({run});await chrome.alarms.create(expiresAlarm,{when:run.until});
  return publicGrant(run);
}
async function dispatchDirect(m,s) {
  if(busy)return fail('busy');
  busy=true;
  try {
    const {lines}=m;
    if(!Array.isArray(lines)||!lines.length||lines.length>8||lines.some(t=>typeof t!=='string'||!t||core.clean(t)!==t))return fail('bad');
    const chars=lines.reduce((n,t)=>n+t.length,0);
    if(chars>1600||new Set(lines).size!==lines.length)return fail('bad');
    const permit=await serial(async()=>{
      const {run,automatic}=await state();
      if(!run?.doc||!FTDirect.known(run.provider)||run.site||run.id!==m.id||Date.now()>=run.until||
           !(await match(run,s)))return fail('off');
      if(run.failure)return fail(run.failure);
      if(lines.some(t=>core.language(t)!==run.source || (run.kind==='page'?t.length>1200:!core.isLine(t))))return fail('bad');
      if(!(await chrome.tabs.get(run.tab)).active)return {ok:false,error:'busy',wait:600};
      if(run.next>Date.now())return {ok:false,error:'busy',wait:run.next-Date.now()};
      if(run.automatic&&(!automatic||automatic.tab!==run.tab||automatic.until<=Date.now()))return fail('off');
      if(run.sent+chars>24000){
        run.failure='direct-budget';run.automatic=false;
        await store.remove('automatic');await store.set({run});
        return fail(run.failure);
      }
      run.sent+=chars;run.next=Date.now()+500;
      // 自动播放的 30 分钟窗口共用一个文本上限和最短请求间隔，切换视频不会重置。
      await store.set(run.automatic?{run,automatic:{...automatic,sent:run.sent,next:run.next}}:{run});
      flight={id:run.id,abort:new AbortController()};
      return {ok:true,run,controller:flight.abort};
    });
    if(!permit.ok)return permit;
    const {run,controller}=permit;
    // 上一批排队期间有可能已切换标签页。发送前再核对活动状态及页面摘要。
    const live=await chrome.tabs.get(run.tab);
    if(controller.signal.aborted || !live.active || await pageHash(live.url,run.kind)!==run.digest){
      if(!controller.signal.aborted)await serial(async()=>{
        const {run:current,automatic}=await state();
        if(current?.id===run.id){
          current.sent-=chars;
          await store.set(current.automatic&&automatic?{run:current,automatic:{...automatic,sent:current.sent}}:{run:current});
        }
      });
      return controller.signal.aborted?fail('off'):{ok:false,error:'busy',wait:600};
    }
    const result=await FTDirect.request(run.provider,run.source,lines,controller.signal);
    return await serial(async()=>{
      const current=(await state()).run;
      if(current?.id!==run.id||controller.signal.aborted||Date.now()>=run.until||!(await match(current,s)))return fail('off');
      if(!result.ok) {
        // 网络/格式故障不会转送给其他厂商，也不会在换片时自动重试。
        current.failure=result.error;current.automatic=false;
        await store.remove('automatic');await store.set({run:current});
      }
      return result;
    });
  } catch {return fail('network');}
  finally {flight=null;busy=false;}
}
async function translate(message,s) {
  if (busy) return fail('busy');
  busy=true;
  try {
    const lines=message.lines;
    if (!Array.isArray(lines) || !lines.length || lines.length>4 || lines.some(t=>typeof t!=='string' || t!==core.clean(t) || !core.isLine(t))) return fail('bad');
    const body=core.numbered(lines);
    if (body.length>660) return fail('bad');
    const released=await serial(async()=>{
      const {run,token,nextAt}=await state();
      if (!token || !run?.doc || run.site || providerOf(run)!=='ft' || run.kind!=='video' || run.id!==message.id || Date.now()>=run.until || !await match(run,s)) return fail('off');
      if (lines.some(t=>core.language(t)!==run.source)) return fail('bad');
      if (Date.now()<nextAt) return {ok:false,error:'busy',wait:nextAt-Date.now()};
      if (run.sent+body.length>1800) return fail('budget');
      run.sent+=body.length;
      await store.set({run,nextAt:Date.now()+1550});
      return {ok:true,token,run};
    });
    if (!released.ok) return released;
    const {token,run}=released, english=run.source==='en';
    const t=performance.now();
    const r=await api('/v1/chat/completions',token,{
      model:'qwen-mt-flash',messages:[{role:'user',content:body}],
      translation_options:{source_lang:english?'English':'Chinese',target_lang:english?'Chinese':'English'}
    },crypto.randomUUID());
    const ms=Math.round(performance.now()-t);
    if (!r.ok) return r;
    const obj=r.data;
    const next=(await state()).run;
    if (next?.id!==run.id || !await match(next,s)) return fail('off');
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
  } catch { return fail('unknown'); }
  finally { busy=false; }
}
async function handle(m,s) {
  if (asPopup(s)) {
    if (m.op==='status') {
      const {token,run,automatic}=await state();
      let info;
      if(run && run.tab===m.tab)try {
        info=await chrome.tabs.sendMessage(run.tab,{op:run.kind==='page'?'page-stats':'stats'},{frameId:0});
      }catch{}
      const pref=automatic?.until>Date.now()?automatic:null;
      return {ok:true,login:!!token,running:!!run && run.tab===m.tab,other:!!run && run.tab!==m.tab,
        provider:run?providerOf(run):pref?.provider,kind:run?.kind,source:run?.source||pref?.source,
        armed:!!pref,autoHere:pref?.tab===m.tab,info};
    }
    if(m.op==='login')return serial(()=>login(m.email,m.password));
    if(m.op==='logout')return serial(logout);
    if(m.op==='stop')return serial(stopAll);
    if(m.op==='begin')return serial(()=>begin(m.tab,m.source,!!m.reload,!!m.site,m.provider,m.kind,!!m.automatic));
    return fail('bad');
  }
  if (!asTop(s)) return fail('denied');
  if(m.op==='claim')return serial(()=>claim(s,m.kind));
  if(m.op==='ended')return serial(async()=>{
    const {run}=await state();
    if(run?.doc===s.documentId && run.id===m.id)await stop(run.id);
    return {ok:true};
  });
  if(m.op==='translate') {
    const {run}=await state();
    if(!run||run.id!==m.id)return fail('off');
    return FTDirect.known(run.provider)?dispatchDirect(m,s):translate(m,s);
  }
  return fail('bad');
}
chrome.runtime.onMessage.addListener((m,s,respond)=>{
  handle(m,s).then(respond,()=>respond(fail('unknown')));
  return true;
});
chrome.tabs.onRemoved.addListener(tab=>serial(async()=>{
  const {run,automatic}=await state();
  if(run?.tab===tab || automatic?.tab===tab)await stopAll();
}).catch(()=>{}));
chrome.tabs.onUpdated.addListener((tab,changes)=>{
  if(!changes.url && !changes.status)return;
  serial(async()=>{
    const {run,automatic}=await state();
    if(automatic?.tab===tab) {
      // 离开已授权域后 Chrome 可能省略 URL。拿不到明确同源证据时不能保留自动授权。
      const url=changes.url||(await chrome.tabs.get(tab).catch(()=>null))?.url;
      if(!url || new URL(url).origin!==automatic.origin){await stopAll();return;}
    }
    if(run?.tab!==tab)return;
    if(changes.url && await pageHash(changes.url,run.kind)!==run.digest)await stop(run.id);
    else if(changes.status==='loading' && run.doc && !changes.url) {
      // 仅在真实换文档时释放。站内 fragment 与 history 更新不等于重载。
      try {
        const r=await chrome.tabs.sendMessage(tab,{op:run.kind==='page'?'page-stats':'stats'},{documentId:run.doc});
        if(!r?.active)await stop(run.id);
      } catch {await stop(run.id);}
    }
  }).catch(()=>{});
});
chrome.alarms.onAlarm.addListener(a=>{
  if(a.name===expiresAlarm)serial(async()=>{
    const {run,automatic}=await state();
    if(run && Date.now()>=run.until || automatic && Date.now()>=automatic.until)await stopAll();
  }).catch(()=>{});
});
