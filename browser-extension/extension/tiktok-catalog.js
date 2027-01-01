/* MAIN world, TikTok only. Resolve the selected player's catalog and reuse a
 * recent matching WebVTT from the same document when available. */
(() => {
  'use strict';
  const slot=Symbol.for('ft.tiktokCatalog.v1');
  const card='[data-e2e="feed-video"],[data-e2e="browse-video"],#tiktok-webapp-mobile-player-container,[data-e2e="anchoring-player-column"]';
  const videoId=id=>typeof id==='string' && /^[0-9]{12,24}$/.test(id);
  const nativeFiles=new Map();
  const maxTrackSize=1800000;
  const retainedTrackSize=262144;
  let releaseTimer=0;

  function committedFiber(fiber,trees){
    if(!fiber?.alternate)return fiber;
    let root=fiber,depth=0;
    while(root.return && depth++<256)root=root.return;
    const current=root.stateNode?.current;
    if(!current || root.return)return null;
    let reachable=trees.get(current);
    if(!reachable){
      reachable=new Set();
      const pending=[current];
      while(pending.length && reachable.size<24000){
        const node=pending.pop();
        if(!node || reachable.has(node))continue;
        reachable.add(node);
        pending.push(node.sibling,node.child);
      }
      trees.set(current,reachable);
    }
    if(reachable.has(fiber))return fiber;
    return reachable.has(fiber.alternate)?fiber.alternate:null;
  }
  function propsOf(video,root,expected){
    const trees=new Map();
    let empty=null,unlisted=null;
    for(let el=video;el;el=el.parentElement){
      const fiberKey=Object.keys(el).find(k=>k.startsWith('__reactFiber$'));
      // A reused feed card keeps its host Fiber between React commits. Choose
      // the one reachable from the committed root before reading its props.
      for(let f=committedFiber(el[fiberKey],trees),depth=0;f && depth<16;f=f.return,depth++){
        const props=f.memoizedProps;
        for(const item of [props?.item,props?.videoInfo]){
          const id=item?.id,meta=item?.video||item;
          if(!videoId(id) || expected && id!==expected || !meta || typeof meta!=='object')continue;
          const primary=meta?.claInfo?.captionInfos,legacy=meta?.subtitleInfos;
          if(primary?.length || legacy?.length)return {id,meta};
          if(Array.isArray(primary)||Array.isArray(legacy))empty??={id,meta};
          else if(item?.video || meta.playAddr || Number.isFinite(meta.duration))unlisted??={id,meta};
        }
        if(typeof f.type==='string' && f.stateNode===root.parentElement)break;
      }
      if(el===root)break;
    }
    return empty||unlisted;
  }

  function detail(expected){
    if(!expected)return null;
    const tag=document.getElementById('__UNIVERSAL_DATA_FOR_REHYDRATION__');
    if(tag?.tagName!=='SCRIPT' || tag.textContent.length>5000000)return null;
    try{
      const item=JSON.parse(tag.textContent)?.__DEFAULT_SCOPE__?.['webapp.video-detail']?.itemInfo?.itemStruct;
      return item?.id===expected?{id:expected,meta:item.video}:null;
    }catch{return null;}
  }

  function isTrackHost(url){
    if(typeof url!=='string'||url.length>8192)return false;
    const u=new URL(url,location.href);
    return u.protocol==='https:' && !u.username && !u.password && !u.port && !u.hash &&
      /^v[0-9]+m?-webapp\.(?:tiktok|tiktokcdn(?:-[a-z0-9]+)?)\.com$/.test(u.hostname) &&
      u.pathname.includes('/video/tos/');
  }
  function mountedTrack(url){
    for(const video of document.querySelectorAll('video')){
      const root=video.closest(card);
      if(!root)continue;
      const r=video.getBoundingClientRect();
      if(r.width<90 || r.height<90 || r.bottom<-innerHeight || r.top>2*innerHeight)continue;
      const id=video.closest('[id^="xgwrapper-"],.xgplayer-container')?.id.match(/-(\d{12,24})$/)?.[1];
      const item=propsOf(video,root,id);
      if(!item)continue;
      if(item.meta.claInfo?.captionInfos?.some(track=>track?.url===url) ||
         item.meta.subtitleInfos?.some(track=>track?.Url===url))return true;
    }
    return false;
  }
  function trimNativeFiles(){
    clearTimeout(releaseTimer);releaseTimer=0;
    const now=performance.now();
    let next=Infinity;
    for(const [url,file] of nativeFiles){
      if(file.until<=now){nativeFiles.delete(url);continue;}
      if(file.retained && file.retainUntil<=now)file.retained=null;
      if(file.retained)next=Math.min(next,file.retainUntil);
    }
    if(Number.isFinite(next))releaseTimer=setTimeout(trimNativeFiles,Math.max(1,next-now));
  }
  // TikTok may have already loaded the exact catalog URL before FT starts.
  // Give verified, nearby WebVTT responses a short lifetime in memory so an
  // extension popup doesn't lose them to GC before the document requests them.
  const xhr=XMLHttpRequest.prototype,open=xhr.open;
  xhr.open=function(method,url){
    const result=Reflect.apply(open,this,arguments);
    try{
      if(String(method).toUpperCase()!=='GET' || !isTrackHost(url))return result;
      this.addEventListener('load',function(event){
        if(!event.isTrusted || this.status!==200 || this.responseURL!==url)return;
        const now=performance.now(),entry={request:new WeakRef(this),until:now+30000};
        try{
          if(['','text'].includes(this.responseType) && this.responseText.length<=retainedTrackSize &&
             /^\uFEFF?WEBVTT(?:[ \t\r\n]|$)/.test(this.responseText) && mountedTrack(url)){
            entry.retained=this;entry.retainUntil=now+10000;
            const hot=[...nativeFiles.values()].filter(file=>file.retained);
            if(hot.length>=4)hot[0].retained=null;
          }
        }catch{}
        nativeFiles.delete(url);
        nativeFiles.set(url,entry);
        if(nativeFiles.size>24)nativeFiles.delete(nativeFiles.keys().next().value);
        trimNativeFiles();
        if(entry.retained)document.dispatchEvent(new Event('ft-tiktok-track-ready-v1'));
      },{once:true});
    }catch{}
    return result;
  };
  const release=()=>{clearTimeout(releaseTimer);releaseTimer=0;nativeFiles.clear();};
  window.addEventListener('pagehide',release);
  document.addEventListener('ft-tiktok-release-v1',release);

  function nativeBody(url){
    const entry=nativeFiles.get(url),request=entry?.retained||entry?.request.deref();
    if(!request || performance.now()>=entry.until || request.responseURL!==url || request.status!==200)return '';
    try{
      const data=request.response;
      const raw=typeof data==='string'?data:data instanceof ArrayBuffer && data.byteLength<=maxTrackSize?
        new TextDecoder('utf-8',{fatal:true}).decode(data):'';
      return raw.length<=maxTrackSize && /^\uFEFF?WEBVTT(?:[ \t\r\n]|$)/.test(raw)?raw:'';
    }catch{return '';}
  }
  Object.defineProperty(window,slot,{value(index,src,expected){
    const v=document.querySelectorAll('video')[index],root=v?.closest(card);
    if(!root || v.currentSrc!==src)return null;
    const playerId=v.closest('[id^="xgwrapper-"],.xgplayer-container')?.id.match(/(?:^|[-_])(\d{12,24})$/)?.[1];
    if(expected && playerId && playerId!==expected)return null;
    const runtime=propsOf(v,root,expected||playerId);
    const item=runtime?.meta.claInfo?.captionInfos?.length || runtime?.meta.subtitleInfos?.length?
      runtime:detail(expected)||runtime;
    const meta=item?.meta,primary=meta?.claInfo?.captionInfos,legacy=meta?.subtitleInfos;
    if(!Array.isArray(primary) && !Array.isArray(legacy))
      return item?{id:item.id,empty:false,unlisted:true,list:[]}:null;
    const normalize=(url,lang,original)=>({url,lang:typeof lang==='string'?lang.slice(0,35):'',original});
    const list=[],urls=new Map();
    function add(item,format){
      if(typeof format!=='string' || format.toLowerCase()!=='webvtt' ||
         typeof item.url!=='string' || item.url.length>8192)return;
      const previous=urls.get(item.url);
      if(previous){
        if(!previous.lang || previous.lang.toLowerCase()===item.lang.toLowerCase()){
          previous.lang||=item.lang;
          previous.original||=item.original;
        }
        return;
      }
      urls.set(item.url,item);list.push(item);
    }
    for(const row of Array.isArray(primary)?primary.slice(0,50):[]){
      if(row)add(normalize(row.url,row.languageCode,row.isOriginalCaption===true),row.captionFormat);
    }
    const original=meta.claInfo?.originalLanguageCode;
    for(const row of Array.isArray(legacy)?legacy.slice(0,50):[]){
      if(row)add(normalize(row.Url,row.LanguageCodeName,!!original&&original===row.LanguageCodeName),row.Format);
    }
    let remaining=maxTrackSize;
    for(const track of list.slice(0,50)){
      if(remaining<=0 || !/^[a-z]{2,3}(?:[-_][a-z0-9]{2,8})*$/i.test(track.lang))continue;
      const body=nativeBody(track.url);
      if(body && body.length<=remaining){track.body=body;remaining-=body.length;}
    }
    return {id:item.id,empty:!primary?.length && !legacy?.length && !original,
      originalLanguage:typeof original==='string'?original.slice(0,35):'',list:list.slice(0,50)};
  }});
})();
