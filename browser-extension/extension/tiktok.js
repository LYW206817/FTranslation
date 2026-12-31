/* TikTok tracks stay in the owning content script. The catalog describes only
 * the selected player or one adjoining player already mounted on the page. */
(() => {
  'use strict';
  const C=FTCore;
  const trackDeadline=12500;
  const slowHeadersMs=1250;
  const card='[data-e2e="feed-video"],[data-e2e="browse-video"],#tiktok-webapp-mobile-player-container,[data-e2e="anchoring-player-column"]';
  const cardOf=v=>v?.closest(card);
  const route=()=>C.locationKey(location.href).slice(2);
  const playerId=v=>v?.closest('[id^="xgwrapper-"],.xgplayer-container')?.id.match(/(?:^|[-_])(\d{12,24})$/)?.[1]||'';
  const media=v=>v?.currentSrc||'';
  let selected=null,checked=-Infinity,lastRoute='';
  const invalidate=()=>{checked=-Infinity;};
  function pick(){
    const path=route(),now=performance.now();
    if(!path)return null;
    if(path===lastRoute && (!selected || selected.isConnected) && now-checked<64)return selected;
    lastRoute=path;checked=now;
    const fs=document.fullscreenElement;
    let best=null,score=0;
    for(const v of document.querySelectorAll('video')){
      const root=cardOf(v);
      if(!root || fs && fs!==v && !fs.contains(v))continue;
      if(path!=='feed' && playerId(v) && playerId(v)!==path)continue;
      const q=v.getBoundingClientRect();
      if(q.width<90 || q.height<90)continue;
      const wide=Math.max(0,Math.min(innerWidth,q.right)-Math.max(0,q.left));
      const high=Math.max(0,Math.min(innerHeight,q.bottom)-Math.max(0,q.top));
      const visible=wide/q.width*high/q.height;
      // TikTok can keep the playing video itself transparent while drawing
      // the frame in the player. The card is the visible surface.
      if(visible<.16 || !root.getClientRects().length)continue;
      const center=Math.abs(innerHeight/2-(q.top+q.bottom)/2)/innerHeight;
      const value=visible*2-center+(!v.paused&&!v.ended?0.26:0)+(v===selected?0.05:0);
      if(value>score){score=value;best=v;}
    }
    selected=best;
    return best;
  }
  function adjacent(v){
    if(route()!=='feed')return null;
    const y=v.getBoundingClientRect().top;
    let next=null,distance=Infinity;
    for(const el of document.querySelectorAll('video')){
      if(el===v || !cardOf(el) || !playerId(el))continue;
      const r=el.getBoundingClientRect(),d=r.top-y;
      if(d>100 && d<distance && d<innerHeight*1.5 && r.width>=90 && r.height>=90){next=el;distance=d;}
    }
    return next;
  }
  function permitted(url){
    if(typeof url!=='string'||url.length>8192)return false;
    try{
      const u=new URL(url);
      return u.protocol==='https:'&&!u.username&&!u.password&&!u.port&&!u.hash&&
        /^v[0-9]+m?-webapp\.(?:tiktok|tiktokcdn(?:-[a-z0-9]+)?)\.com$/.test(u.hostname)&&
        u.pathname.includes('/video/tos/');
    }catch{return false;}
  }
  const locale=lang=>typeof lang==='string'?lang.toLowerCase().replaceAll('_','-'):'';
  function choose(list,source,originalLanguage){
    const declared=locale(originalLanguage);
    const sameLanguage=(item,lang)=>item.lang.split('-')[0]===lang;
    const preferred=declared?list.filter(c=>sameLanguage(c,declared.split('-')[0])):[];
    const localeMatch=preferred.find(c=>c.lang===declared);
    const original=list.find(c=>c.original)||localeMatch||(preferred.length===1?preferred[0]:null)||
      (list.length===1?list[0]:null);
    if(!original)return {};
    const lang=original.lang.split('-')[0];
    if(!['en','zh'].includes(lang))return {unsupported:true};
    if(source!=='auto' && lang!==source)return {wrong:true,lang};
    const dest=lang==='en'?'zh':'en';
    const targets=list.filter(c=>c.url!==original.url && c.lang.split('-')[0]===dest);
    const target=targets.find(c=>c.lang===(dest==='zh'?'zh-hans':'en'))||targets[0];
    return {original,target,lang};
  }
  const parse=FTCaptionData.vtt;
  function native(v,source){
    for(const track of v.textTracks||[]){
      const lang=track.language.toLowerCase().split(/[-_]/)[0];
      if(!['subtitles','captions'].includes(track.kind) || !track.cues?.length || track.cues.length>15000 ||
         !['en','zh'].includes(lang) || source!=='auto' && source!==lang)continue;
      const rows=C.normalize(Array.from(track.cues,cue=>[cue.startTime,cue.endTime,cue.text]));
      if(rows.length)return {rows,paired:[],lang,via:'native-track'};
    }
  }
  async function catalog(runId,v,src,id){
    const index=Array.prototype.indexOf.call(document.querySelectorAll('video'),v);
    if(index<0 || index>4095)return null;
    const reply=await chrome.runtime.sendMessage({op:'tiktok-catalog',id:runId,index,src});
    const data=reply?.ok?reply.catalog:null;
    if(!/^[0-9]{12,24}$/.test(data?.id) || id && data.id!==id ||
       !Array.isArray(data.list) || data.list.length>50)return null;
    return {id:data.id,empty:data.empty===true,unlisted:data.unlisted===true,originalLanguage:locale(data.originalLanguage),
      list:data.list.filter(c=>permitted(c?.url) && typeof c.lang==='string').map(c=>({...c,lang:locale(c.lang)}))};
  }
  async function download(desc,signal,{priority='auto',onHeaders}={}){
    const start=performance.now();
    let headersMs=0;
    const result=(rows,failure='',via='cdn')=>({rows,failure,via,headersMs,networkMs:Math.round(performance.now()-start)});
    if(signal.aborted)return result([],'cancelled');
    if(desc.body){
      const rows=parse(desc.body);
      if(rows.length)return result(rows,'','site');
    }
    try{
      const res=await fetch(desc.url,{credentials:'omit',referrerPolicy:'no-referrer',redirect:'error',cache:'no-store',priority,
        signal:AbortSignal.any([signal,AbortSignal.timeout(trackDeadline)])});
      headersMs=Math.round(performance.now()-start);
      onHeaders?.();
      if(!res.ok)return result([],'http-'+res.status);
      const rows=parse(await FTCaptionData.body(res,1800000,true));
      return result(rows,rows.length?'':'invalid-vtt');
    }catch(error){
      return result([],signal.aborted?'cancelled':error?.name==='TimeoutError'?'timeout':'network');
    }
  }
  async function coldRead(desc,signal,nearby,promoted){
    const abort=new AbortController(),deadline=AbortSignal.timeout(trackDeadline);
    const lifetime=AbortSignal.any([signal,abort.signal,deadline]);
    const started=performance.now();
    let timer=0,hasHeaders=false,second;
    const first=download(desc,lifetime,{priority:nearby?'low':'high',onHeaders:()=>{hasHeaders=true;}});
    const fallback=new Promise(resolve=>{
      const schedule=()=>{
        timer=setTimeout(()=>{
          if(hasHeaders||lifetime.aborted)return;
          second=download(desc,lifetime,{priority:'high'}).then(result=>({...result,via:'cdn-hedge'}));
          resolve(second.then(result=>({result,fallback:true})));
        },Math.max(0,started+slowHeadersMs-performance.now()));
      };
      // A neighbor normally has one low-priority read. Give it the same
      // bounded fallback as the current clip only when it actually takes over.
      if(nearby && !promoted?.aborted)promoted?.addEventListener('abort',schedule,{once:true,signal:lifetime});
      else schedule();
    });
    try{
      const {result,fallback:used}=await Promise.race([first.then(result=>({result,fallback:false})),fallback]);
      const chosen=result.rows.length || !second || /^http-(?:401|403|404|429)$/.test(result.failure) ?
        result : await (used?first:second);
      return deadline.aborted && !signal.aborted && !chosen.rows.length ? {...chosen,failure:'timeout'}:chosen;
    }finally{clearTimeout(timer);abort.abort();}
  }
  async function readPrimary(desc,inspect,current,signal,nearby,promoted){
    if(desc.body || signal.aborted)return download(desc,signal);
    const reader=new AbortController(),lifetime=AbortSignal.any([signal,reader.signal]);
    let timer=0,pending=false,lastCheck=0;
    const fromSite=new Promise(resolve=>{
      async function check(){
        timer=0;
        if(!current() || lifetime.aborted)return;
        pending=true;lastCheck=performance.now();
        try{
          const catalog=await inspect();
          if(!current() || lifetime.aborted)return;
          const candidate=catalog?.list.find(item=>item.url===desc.url && item.lang===desc.lang);
          const rows=candidate?.body?parse(candidate.body):[];
          if(rows.length)resolve({rows,failure:'',via:'site'});
        }catch{}
        finally{pending=false;}
      }
      const wake=()=>{
        if(!timer && !pending && !lifetime.aborted)
          timer=setTimeout(check,Math.max(0,lastCheck+120-performance.now()));
      };
      // The page event only wakes a fresh, document-bound lookup. Race the
      // site's exact WebVTT with our read so a slow CDN request cannot hold it up.
      document.addEventListener('ft-tiktok-track-ready-v1',wake,{signal:lifetime});
      timer=setTimeout(check,160);
    });
    try{return await Promise.race([coldRead(desc,lifetime,nearby,promoted),fromSite]);}
    finally{clearTimeout(timer);reader.abort();}
  }
  async function read(runId,v,source,site,signal,nearby=false,promoted){
    const path=route(),src=media(v),domId=playerId(v);
    const id=path==='feed'?domId:path;
    const current=()=>!signal.aborted && route()===path && v.isConnected && domId===playerId(v) &&
      (nearby?adjacent(pick()||v)===v || pick()===v:pick()===v && src===media(v));
    const inspect=()=>catalog(runId,v,media(v),id);
    const data=await inspect();
    if(!current())return {error:'changed'};
    const availability=!data?'unknown':data.unlisted?'unlisted':data.empty?'absent':data.list.length?'available':'unsupported';
    const {original,target,wrong,lang,unsupported}=choose(data?.list||[],source,data?.originalLanguage);
    if(wrong)return {error:'language',lang};
    if(!original)return (!site&&!nearby&&native(v,source)) ||
      {error:unsupported||availability==='unsupported'?'unsupported':'no-track',availability};
    // 当前片两轨可并行读取，原轨一到即可画；相邻卡片仍只预取原轨。
    const pendingTarget=site&&target&&!nearby?download(target,signal):null;
    const primary=await readPrimary(original,inspect,current,signal,nearby,promoted);
    if(!current())return {error:'changed'};
    if(!primary.rows.length)return (!site&&!nearby&&native(v,source)) || {error:'track-read',lang,failure:primary.failure};
    return {rows:primary.rows,lang,id:data.id,target,pendingTarget,via:primary.via,
      headersMs:primary.headersMs||0,networkMs:primary.networkMs||0};
  }
  function waitForCatalog(delay,signal){
    if(signal.aborted)return Promise.resolve();
    return new Promise(resolve=>{
      const timer=setTimeout(done,delay);
      function done(){
        clearTimeout(timer);
        signal.removeEventListener('abort',done);
        resolve();
      }
      signal.addEventListener('abort',done,{once:true});
    });
  }
  async function readPair(runId,v,data,signal,current){
    if(data.pendingTarget)return data.pendingTarget;
    if(data.target)return download(data.target,signal);
    // 推荐流会在首批播放器属性之后补目录。只回查同一视频的已授权目录，刷走即停。
    for(const delay of [0,350,850]){
      if(delay)await waitForCatalog(delay,signal);
      if(!current())return {failure:'cancelled'};
      const next=await catalog(runId,v,media(v),data.id);
      if(!current())return {failure:'cancelled'};
      const {target}=choose(next?.list||[],data.lang,next?.originalLanguage);
      if(target)return download(target,signal);
    }
    return {failure:'no-pair'};
  }
  globalThis.FTTikTok=Object.freeze({pick,cardOf,playerId,media,invalidate,adjacent,read,readPair,download,choose,parse,permitted});
})();
