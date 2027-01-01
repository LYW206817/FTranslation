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
  function choose(list,source,originalLanguage,destination){
    const declared=locale(originalLanguage);
    const declaredLanguage=C.languageOfTag(declared);
    const preferred=declaredLanguage?list.filter(c=>C.languageOfTag(c.lang)===declaredLanguage):[];
    const localeMatch=declared?list.find(c=>locale(c.lang)===declared):null;
    const original=list.find(c=>c.original)||localeMatch||(preferred.length===1?preferred[0]:null)||
      (list.length===1?list[0]:null);
    if(!original)return {};
    const lang=C.languageOfTag(original.lang);
    if(!lang)return {unsupported:true};
    if(source!=='auto' && lang!==C.languageOfTag(source))return {wrong:true,lang};
    const dest=destination===undefined?C.defaultTarget(lang):C.languageOfTag(destination);
    const targets=list.filter(c=>dest!==lang && c.url!==original.url && C.languageOfTag(c.lang)===dest);
    const target=targets.find(c=>locale(c.lang)===(dest==='zh'?'zh-hans':locale(dest)))||targets[0];
    return {original,target,lang};
  }
  const parse=FTCaptionData.vtt;
  const captionKinds=new Set(['subtitles','captions']);
  const cueText=cue=>C.clean(cue.getCueAsHTML?.().textContent??cue.text);
  function native(v,source){
    for(const track of v.textTracks||[]){
      const lang=C.languageOfTag(track.language);
      if(!captionKinds.has(track.kind) || !track.cues?.length || track.cues.length>15000 ||
         !C.isLanguage(lang) || source!=='auto' && source!==lang)continue;
      const rows=C.normalize(Array.from(track.cues,cue=>[cue.startTime,cue.endTime,cueText(cue)]));
      if(rows.length)return {rows,paired:[],lang,via:'native-track'};
    }
  }
  function nativeCueVisibility(video,language,expected){
    let pending=false;
    for(const track of video.textTracks||[]){
      if(!captionKinds.has(track.kind)||track.mode==='disabled'||C.languageOfTag(track.language)!==language)continue;
      pending=true;
      if(track.mode!=='showing')continue;
      for(const cue of track.activeCues||[]){
        if(typeof cue.text!=='string'||C.key(cueText(cue))!==expected)continue;
        const now=video.currentTime;
        if(now<cue.startTime||now>=cue.endTime)continue;
        // WebVTT 的 activeCues 可提前包含后面的词，行内时码到齐才确认整条。
        const stamps=cue.text.matchAll(/<((?:\d{2,}:)?[0-5]\d:[0-5]\d\.\d{3})>/g);
        if(Array.from(stamps,([,stamp])=>stamp.split(':').reduce((seconds,part)=>seconds*60+Number(part),0))
          .every(at=>at<=now))return 'visible';
      }
    }
    return pending?'pending':'absent';
  }

  // Range 测到的是文字布局，祖先的滚动区、裁剪和遮罩可能只露出其中一部分。
  function clipBounds(node,initial,cache){
    if(!node)return initial;
    if(cache.has(node))return cache.get(node);
    const outer=clipBounds(node.parentElement,initial,cache);
    const style=getComputedStyle(node);
    let box=null;
    if(outer&&style.clipPath==='none'&&style.maskImage==='none'&&style.clip==='auto'){
      const paint=/(?:^| )(?:paint|strict|content)(?: |$)/.test(style.contain);
      const clipX=paint||style.overflowX!=='visible';
      const clipY=paint||style.overflowY!=='visible';
      box=outer;
      if((clipX||clipY)&&node.getClientRects().length){
        const r=node.getBoundingClientRect();
        const sx=node.offsetWidth?r.width/node.offsetWidth:1;
        const sy=node.offsetHeight?r.height/node.offsetHeight:1;
        const left=r.left+node.clientLeft*sx,top=r.top+node.clientTop*sy;
        box={
          left:clipX?Math.max(outer.left,left):outer.left,
          right:clipX?Math.min(outer.right,left+node.clientWidth*sx):outer.right,
          top:clipY?Math.max(outer.top,top):outer.top,
          bottom:clipY?Math.min(outer.bottom,top+node.clientHeight*sy):outer.bottom
        };
      }
    }
    cache.set(node,box);
    return box;
  }
  function renderedCaption(video,player,selector){
    const frame=video.getBoundingClientRect(),range=document.createRange();
    const initial={left:Math.max(0,frame.left),right:Math.min(innerWidth,frame.right),
      top:Math.max(0,frame.top),bottom:Math.min(innerHeight,frame.bottom)};
    const clips=new Map();
    for(const caption of Array.from(player.querySelectorAll(selector)).slice(0,8)){
      if(!caption.textContent||caption.textContent.length>520)continue;
      const walker=document.createTreeWalker(caption,NodeFilter.SHOW_TEXT),visible=[];
      for(let i=0,node;(node=walker.nextNode())&&i<96;i++){
        const parent=node.parentElement;
        if(!node.textContent.trim()||!parent?.checkVisibility({opacityProperty:true,visibilityProperty:true}))continue;
        const bounds=clipBounds(parent,initial,clips);
        if(!bounds||/^rgba\(.*?,\s*0\)$/.test(getComputedStyle(parent).webkitTextFillColor))continue;
        range.selectNodeContents(node);
        const rects=Array.from(range.getClientRects()).filter(rect=>rect.width>0&&rect.height>0);
        if(rects.length&&rects.every(rect=>rect.left>=bounds.left-.5&&rect.right<=bounds.right+.5&&
          rect.top>=bounds.top-.5&&rect.bottom<=bounds.bottom+.5))visible.push(node.textContent);
      }
      const text=C.clean(visible.join(' '));
      if(text)return {text,caption};
    }
    return null;
  }
  async function catalog(runId,v,src,id){
    const index=Array.prototype.indexOf.call(document.querySelectorAll('video'),v);
    if(index<0 || index>4095)return null;
    const reply=await C.sendContentMessage({op:'tiktok-catalog',id:runId,index,src});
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
  async function read(runId,v,source,site,signal,nearby=false,promoted,destination){
    const path=route(),src=media(v),domId=playerId(v);
    const id=path==='feed'?domId:path;
    const current=()=>!signal.aborted && route()===path && v.isConnected && domId===playerId(v) &&
      (nearby?adjacent(pick()||v)===v || pick()===v:pick()===v && src===media(v));
    const inspect=()=>catalog(runId,v,media(v),id);
    const data=await inspect();
    if(!current())return {error:'changed'};
    const availability=!data?'unknown':data.unlisted?'unlisted':data.empty?'absent':data.list.length?'available':'unsupported';
    const {original,target,wrong,lang,unsupported}=choose(data?.list||[],source,data?.originalLanguage,destination);
    if(wrong)return {error:'language',lang};
    if(!original)return (!site&&!nearby&&native(v,source)) ||
      {error:unsupported||availability==='unsupported'?'unsupported':'no-track',availability};
    // 当前片两轨可并行读取，原轨一到即可画；相邻卡片仍只预取原轨。
    const pendingTarget=site&&target&&!nearby?download(target,signal):null;
    const primary=await readPrimary(original,inspect,current,signal,nearby,promoted);
    if(!current())return {error:'changed'};
    if(!primary.rows.length)return (!site&&!nearby&&native(v,source)) || {error:'track-read',lang,failure:primary.failure};
    return {rows:primary.rows,lang,id:data.id,target,destination,pendingTarget,via:primary.via,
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
      const {target}=choose(next?.list||[],data.lang,next?.originalLanguage,data.destination);
      if(target)return download(target,signal);
    }
    return {failure:'no-pair'};
  }
  globalThis.FTTikTok=Object.freeze({pick,cardOf,playerId,media,invalidate,adjacent,read,readPair,download,choose,parse,permitted,
    renderedCaption,nativeCueVisibility});
})();
