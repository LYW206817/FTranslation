/* MAIN world. Read only the current player's list of caption resources. No requests,
 * player changes or subtitle bodies here. The isolated script treats every field as untrusted. */
(() => {
  'use strict';
  const bili=location.hostname==='www.bilibili.com';
  const cut=(s,n=64)=>typeof s==='string' && s.length<=n?s:'';
  const positive=n=>Number.isSafeInteger(+n) && +n>0?String(+n):'';
  function youtube(id){
    const player=document.getElementById('movie_player');
    if(!player || player.matches('.ad-showing,.ad-interrupting'))return;
    const actual=player.getVideoData?.()?.video_id;
    if(actual && actual!==id)return;
    const live=player.getPlayerResponse?.();
    if(live?.videoDetails?.videoId && live.videoDetails.videoId!==id)return;
    const status=live?.playabilityStatus?.status;
    if(status && status!=='OK')return {state:status==='LOGIN_REQUIRED'?'login':'playback'};
    for(const data of [live,window.ytInitialPlayerResponse]){
      if(data?.videoDetails?.videoId!==id || data.videoDetails.isLive ||
        data.playabilityStatus?.status && data.playabilityStatus.status!=='OK')continue;
      const caps=data.captions?.playerCaptionsTracklistRenderer;
      if(!Array.isArray(caps?.captionTracks) || !caps.captionTracks.length)continue;
      const audio=caps.audioTracks?.[caps.defaultAudioTrackIndex||0];
      // 默认字幕可能是用户上次挑的译轨，不能据此推断当前音频。
      const preferred=audio?.defaultCaptionTrackIndex ?? audio?.captionTrackIndices?.[0];
      let playing;
      try{playing=player.getAudioTrack?.();}catch{}
      const audioLanguages=[playing?.languageCode,playing?.id,audio?.audioTrackId,data.videoDetails.defaultAudioLanguage]
        .map(s=>cut(s).split('.')[0]).filter(s=>/^[a-z]{2,3}(?:[-_][a-z0-9]{2,8})*$/i.test(s));
      return {id,audioLanguages,tracks:caps.captionTracks.slice(0,64).map((q,i)=>({
        url:cut(q?.baseUrl,8192),lang:cut(q?.languageCode),asr:q?.kind==='asr',
        preferred:i===preferred,
        // A playable video may declare the language before it supplies a URL.
        listedOnly:actual===id && status==='OK' && (q?.baseUrl==null || q.baseUrl==='')
      }))};
    }
  }

  // B's player often receives the list before the extension is enabled. Retain only
  // one list of file descriptors in this document, never cookies or the player response.
  let recent=null,sequence=0;
  const part=()=>positive(new URL(location.href).searchParams.get('p')||1);
  const video=()=>location.pathname.match(/\/video\/(BV\w+|av\d+)\/?$/)?.[1]||'';
  const same=(value,id)=>id.startsWith('BV')?id===value?.bvid:id==='av'+positive(value?.aid);
  function entries(list){
    return Array.isArray(list)?list.slice(0,48).map(q=>({
      lang:cut(q?.lan),url:cut(q?.subtitle_url,8192),asr:/^ai-/i.test(q?.lan)||q?.ai_type>0
    })):[];
  }
  const partCid=(data,p)=>positive(data?.pages?.[+p-1]?.cid || (p==='1'?data?.cid:null));
  function bilibili(id,p){
    if(video()!==id || part()!==p)return;
    const data=window.__INITIAL_STATE__?.videoData;
    if(data && !same(data,id))return;
    const cid=partCid(data,p);
    const root=document.getElementById('bilibili-player');
    const playerCid=positive(root?.dataset.cid || root?.querySelector('video[data-cid]')?.dataset.cid || window.cid);
    if(!cid || playerCid && cid!==playerCid || root?.dataset.bvid && root.dataset.bvid!==data?.bvid)return;
    const record=recent?.id===id && recent.p===p && recent.cid===cid ? recent : null;
    // Top-level subtitle.list can refer to another part. Never reuse it across cids.
    const list=cid && positive(data?.cid)===cid ? entries(data?.subtitle?.list):[];
    const tracks=record?.tracks.some(t=>t.url)?record.tracks:list;
    const login=root?.querySelector('.bpx-player-ctrl-subtitle-language-unlogin-content');
    const restricted=(record?.guest || tracks.length>0) && !tracks.some(t=>t.url) &&
      login?.checkVisibility({opacityProperty:true,visibilityProperty:true});
    return {id,p,cid,tracks,state:restricted?'login':''};
  }
  function catalogRequest(src,method){
    if(String(method||'GET').toUpperCase()!=='GET' || !video())return null;
    const url=new URL(src,location.href);
    if(url.origin!=='https://api.bilibili.com' || !/^\/x\/player\/(?:wbi\/)?v2$/.test(url.pathname))return null;
    const cid=positive(url.searchParams.get('cid')),p=part();
    return cid && p?{id:video(),p,cid}:null;
  }
  function capture(req,value){
    if(req.id!==video() || req.p!==part())return;
    if(typeof value==='string' && value.length>1500000)return;
    const initial=window.__INITIAL_STATE__?.videoData;
    const expected=same(initial,req.id)?partCid(initial,req.p):'';
    // 分 P 预加载可以与当前请求交错。旧分 P 或同一目录的较早请求都不能覆盖当前响应。
    if(expected && req.cid!==expected || recent?.id===req.id && recent.p===req.p &&
      recent.cid===req.cid && req.order<recent.order)return;
    const reply=typeof value==='string'?JSON.parse(value):value;
    const data=reply?.data;
    if((reply?.code!=null && reply.code!==0) || !same(data,req.id) ||
      positive(data?.cid)!==req.cid || !Array.isArray(data.subtitle?.subtitles))return;
    const tracks=entries(data.subtitle.subtitles);
    recent={...req,tracks,guest:data.login_mid===0};
    // 只通知目录已到，绝不向页面广播地址或内容。接收方仍须经后台确认文档和授权。
    if(tracks.some(t=>t.url))document.dispatchEvent(new Event('ft-catalog-ready-v1'));
  }
  if(bili){
    const proto=XMLHttpRequest.prototype,open=proto.open,prior=window.fetch;
    proto.open=function(method,src){
      const result=Reflect.apply(open,this,arguments);
      try{
        const req=catalogRequest(src,method);
        if(!req)return result;
        req.order=++sequence;
        this.addEventListener('load',function(){
          try{
            const end=catalogRequest(this.responseURL);
            if(!end || end.cid!==req.cid || this.status!==200 || !['','text','json'].includes(this.responseType))return;
            capture(req,this.responseType==='json'?this.response:this.responseText);
          }catch{}
        },{once:true});
      }catch{}
      return result;
    };
    window.fetch=function(input,init){
      const result=Reflect.apply(prior,this,arguments);
      try{
        const req=catalogRequest(input?.url||input,init?.method||input?.method);
        if(req){
          req.order=++sequence;
          result.then(async res=>{
            const end=catalogRequest(res.url);
            if(res.ok && end?.cid===req.cid && +(res.headers.get('content-length')||0)<=1500000)
              capture(req,await res.clone().text());
          }).catch(()=>{});
        }
      }catch{}
      return result;
    };
    window.addEventListener('pagehide',()=>{recent=null;});
  }
  // Only a document-targeted extension invocation collects the return value.
  // No catalog event to race, override or broadcast to other listeners on the page.
  Object.defineProperty(window,Symbol.for('ft.captionCatalog.v2'),{value:()=>{
    try{
      return (bili?bilibili(video(),part()):youtube(new URL(location.href).searchParams.get('v'))) || null;
    }catch{return null;}
  }});
})();
