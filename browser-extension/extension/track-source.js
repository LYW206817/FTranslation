/* ISOLATED world. A catalog is a hint, never a grant or an accepted caption.
 * Check every candidate again, then read a player-provided URL only in this tab. */
(() => {
  'use strict';
  const C=FTCore;
  function candidate(item,site,id){
    if(!item || typeof item.url!=='string' || !item.url || item.url.length>8192 ||
       typeof item.lang!=='string' || item.lang.length>64)return null;
    const locale=item.lang.toLowerCase().replace(/^ai-/,'').replaceAll('_','-');
    const lang=C.languageOfTag(locale);
    if(!lang)return null;
    try{
      const u=new URL(item.url,site==='y'?'https://www.youtube.com':'https://www.bilibili.com');
      if(u.protocol!=='https:' || u.username || u.password || u.port || u.hash)return null;
      if(site==='y'){
        const params=u.searchParams;
        if(u.hostname!=='www.youtube.com' || u.pathname!=='/api/timedtext' ||
          params.getAll('v').length!==1 || params.get('v')!==id || params.has('tlang') ||
          params.getAll('lang').length>1 ||
          params.has('lang') && C.languageOfTag(params.get('lang'))!==lang)return null;
      }else if(site!=='b' || u.hostname!=='aisubtitle.hdslb.com' || !u.pathname.startsWith('/bfs/'))return null;
      return {url:u.href,lang,locale,asr:item.asr===true || site==='y' && u.searchParams.get('kind')==='asr',
        original:item.original===true,preferred:item.preferred===true};
    }catch{return null;}
  }
  // 按用户源语言、音频和明确的原轨标记选择。站点记住的默认字幕只参与同语种排序。
  function choose(list,source,audioLang=''){
    const audio=typeof audioLang==='string'?audioLang.toLowerCase().replaceAll('_','-'):'';
    const trackLang=t=>t&&(C.languageOfTag(t.locale)||C.languageOfTag(t.lang));
    const marked=trackLang(list.find(t=>t.original&&!['en','zh'].includes(trackLang(t))));
    const lang=[C.languageOfTag(source),C.languageOfTag(audio),marked,'en','zh',trackLang(list[0])]
      .find(l=>l&&list.some(t=>trackLang(t)===l));
    const rank=t=>(t.asr?0:16)+(audio&&t.locale===audio?8:0)+(t.original||t.preferred?4:0)+
      (/^zh-(?:cn|hans)(?:-|$)/.test(t.locale)?2:0);
    return lang?list.filter(t=>trackLang(t)===lang).sort((a,b)=>rank(b)-rank(a))[0]:undefined;
  }
  async function inspect(runId,key,source,target){
    if(!key || C.locationKey(location.href)!==key)return {};
    const [site,id,p]=key.split('/');
    const reply=await C.sendContentMessage({op:'video-catalog',id:runId});
    const meta=reply?.ok && C.locationKey(location.href)===key?reply.catalog:null;
    if(!meta)return {};
    if(meta.state==='login' || meta.state==='playback')return {state:meta.state};
    if(meta.id!==id || site==='b' && (meta.p!==p || !/^[1-9]\d{0,17}$/.test(meta.cid)) ||
       !Array.isArray(meta.tracks) || meta.tracks.length>64)return {};
    const list=meta.tracks.map(item=>candidate(item,site,id)).filter(Boolean);
    if(site==='b'){
      const root=document.getElementById('bilibili-player');
      const cid=root?.dataset.cid || root?.querySelector('video[data-cid]')?.dataset.cid;
      if(cid && cid!==meta.cid || id.startsWith('BV') && root?.dataset.bvid && id!==root.dataset.bvid)return {};
    }
    // 目录条目和实际地址可能分两次到达。先保留可读备选，同时标记优选轨仍在等待。
    const listed=[];
    if(site==='y'){
      for(const item of meta.tracks){
        if(!item?.listedOnly || item.url!=='' || typeof item.lang!=='string' || item.lang.length>64)continue;
        const locale=item.lang.toLowerCase().replaceAll('_','-'),lang=C.languageOfTag(locale);
        if(lang)listed.push({listedOnly:true,lang,locale,asr:!!item.asr,
          original:item.original===true,preferred:item.preferred===true});
      }
    }
    const audioLocale=Array.isArray(meta.audioLanguages)&&meta.audioLanguages.length<=4?
      meta.audioLanguages.find(tag=>C.languageOfTag(tag)):meta.audioLang;
    const audio=C.languageOfTag(audioLocale);
    const best=choose([...list,...listed],source,audioLocale);
    if(!best)return {state:meta.tracks.length?'unreadable':''};
    const selected=choose(list,source,audioLocale)||best;
    const wanted=source!=='auto'?C.languageOfTag(source):audio||'en';
    const scope={cid:site==='b'?meta.cid:'',bili:site==='b'};
    // 两条地址只能来自同一次验证过的当前视频目录。不派生机器翻译 URL。
    const peer=FTCaptionPair.companion(list,selected,scope.bili,target);
    return {...selected,...scope,peer:peer?{...peer,...scope}:null,
      provisional:selected!==best || selected.lang!==wanted || selected.asr ||
        site==='y' && source==='auto' && !audio};
  }
  function sameTrack(a,b){
    return a.lang===b.lang && a.locale===b.locale && a.asr===b.asr && a.cid===b.cid &&
      (a.listedOnly?!!(b.url || b.listedOnly):a.url===b.url);
  }
  function resourceFor(entry,key,track){
    if(!['xmlhttprequest','fetch'].includes(entry.initiatorType) ||
       entry.responseStatus!==200 || !entry.decodedBodySize || entry.decodedBodySize>2400000)return;
    const item=candidate({url:entry.name,lang:track.locale||track.lang},'y',key.slice(2));
    if(!item)return;
    const params=new URL(entry.name).searchParams;
    const selected=track.url?new URL(track.url).searchParams:null;
    const name=selected?.get('name');
    const normalize=value=>value?.toLowerCase().replaceAll('_','-');
    const locale=normalize(params.get('lang'));
    // A generic language track can coexist with regional tracks in this document.
    if(!locale || locale!==normalize(selected?.get('lang')||track.locale) ||
       (params.get('kind')==='asr')!==track.asr ||
       (params.get('name')||'')!==(name||''))return;
    return item;
  }
  // A file may have been loaded before FT was authorized. Only consider completed,
  // matching requests from this document and before this session, never our own discovery.
  function previous(key,track,before){
    if(track.bili)return null;
    const entries=performance.getEntriesByType('resource');
    for(let i=entries.length-1;i>=0;i--){
      if(entries[i].responseEnd>before)continue;
      const resource=resourceFor(entries[i],key,track);
      if(resource)return resource;
    }
    return null;
  }
  async function read(track,signal){
    try{
      const res=await fetch(track.url,{credentials:'omit',referrerPolicy:'no-referrer',redirect:'error',
        cache:'no-store',signal:AbortSignal.any([signal,AbortSignal.timeout(8200)])});
      if(res.status!==200 || !res.body || res.url!==track.url)return {state:'unreadable'};
      const raw=await FTCaptionData.body(res);
      if(raw===null)return {state:'unreadable'};
      if(!raw.trim())return {state:'empty'};
      const data=FTCaptionTiming.track(FTCaptionData.parse(raw,track.bili));
      if(!data.rows.length)return {state:'unreadable'};
      const first=data.rows.slice(0,8).map(r=>r.text).join(' ');
      const detected=C.language(first);
      if(detected && !C.matchesSource(first,track.lang))return {state:'unreadable'};
      return {...data,lang:track.lang};
    }catch{return {state:'unreadable'};}
  }
  // Some YouTube players deliver an empty 200 for the descriptor and a populated
  // response only when *the player* requests captions. Never synthesize its parameters.
  // Use one short native load, with restoration limited to our own change on this video.
  function nativeLoad(v,key,track,runId,done,allowSwitch=false){
    const root=v.closest('#movie_player'),cc=root?.querySelector('button.ytp-subtitles-button');
    if(!cc?.offsetWidth || cc.disabled || cc.getAttribute('aria-disabled')==='true' ||
       !['true','false'].includes(cc.getAttribute('aria-pressed')) || document.hidden ||
       root.matches('.ad-showing,.ad-interrupting') || v.error || v.ended)return null;
    const wasOff=cc.getAttribute('aria-pressed')==='false',src=v.currentSrc;
    if(wasOff && !allowSwitch)return null;
    const start=performance.now(),listeners=new AbortController(),opts={capture:true,signal:listeners.signal};
    let finished=false,restored=false,resource=null,observed=null,checking=false;
    const same=()=>v.isConnected && v.currentSrc===src && cc.isConnected &&
      cc.closest('#movie_player')===root && root.querySelector('video')===v && C.locationKey(location.href)===key;
    function restore(){
      if(restored)return;
      restored=true;changes.disconnect();
      if(wasOff && same() && cc.getAttribute('aria-pressed')==='true')cc.click();
    }
    function finish(data,undo=true){
      if(finished)return;
      finished=true;
      clearTimeout(timer);listeners.abort();observer.disconnect();changes.disconnect();
      if(undo)restore();
      done(same() && !document.hidden?data:null);
    }
    // Join only the actual browser resource and the single-use response from
    // the same document and URL. Never take subtitle bytes from a DOM event.
    async function complete(){
      if(finished || checking || !resource || observed?.url!==resource.url)return;
      checking=true;
      try{
        const {rows,speech}=observed.data;
        const first=rows.slice(0,8).map(r=>r.text).join(' ');
        if(!rows.length || C.language(first)&&!C.matchesSource(first,track.lang))return finish(null);
        const current=await inspect(runId,key,track.lang);
        if(!same() || !sameTrack(track,current) || root.matches('.ad-showing,.ad-interrupting'))return finish(null);
        finish({rows,speech,lang:track.lang});
      }catch{finish(null);}
    }
    const observer=new PerformanceObserver(list=>{
      for(const entry of list.getEntries()){
        if(entry.startTime<start)continue;
        resource=resourceFor(entry,key,track);
        if(!resource)continue;
        if(!same() || document.hidden || root.matches('.ad-showing,.ad-interrupting'))return finish(null);
        observer.disconnect();restore();void complete();return;
      }
    });
    // Respect real state changes, including the player shortcut. Ctrl+C and typing
    // in an input do not mean the viewer wanted to leave native CC enabled.
    const changes=new MutationObserver(()=>{
      if(cc.getAttribute('aria-pressed')==='false')finish(null,false);
    });
    cc.addEventListener('click',e=>{if(e.isTrusted)finish(null,false);},opts);
    document.addEventListener('visibilitychange',()=>{if(document.hidden)finish(null);},opts);
    const timer=setTimeout(()=>finish(null),3200);
    changes.observe(cc,{attributes:true,attributeFilter:['aria-pressed']});
    observer.observe({type:'resource'});
    if(wasOff)cc.click();
    else document.dispatchEvent(new Event('ft-cc-refresh-v1'));
    return {
      accept(url,data){
        if(finished || checking || typeof url!=='string' || !data.rows.length || resource && resource.url!==url)return;
        observed={url,data};void complete();
      },
      cancel(){finish(null);}
    };
  }
  globalThis.FTTrackSource=Object.freeze({inspect,read,candidate,choose,nativeLoad,sameTrack,previous});
})();
