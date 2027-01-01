/* Isolated world. One opt-in video, scoped to the current document. */
(() => {
  'use strict';
  const C=FTCore, send=C.sendContentMessage;
  const $=(s,root=document)=>root?.querySelector(s);
  const all=(s,root=document)=>[...root.querySelectorAll(s)];
  const B=location.hostname==='www.bilibili.com';
  const TT=location.hostname==='www.tiktok.com'?globalThis.FTTikTok:null;
  const select=B?'#bilibili-player video':'#movie_player video';
  const selector=B?'.bili-subtitle-x-subtitle-panel-major-group .bili-subtitle-x-subtitle-panel-text':'.ytp-caption-segment';
  const tiktokLiveLine='[class*="DivVideoClosedCaption"]';
  const tiktokCaption='[data-e2e="video-closed-caption"],'+tiktokLiveLine;
  const View=FTCaptionView,State=FTCaptionState,Timing=FTCaptionTiming;
  function draw(t,line,translation,index){
    if(!line){t.lastPaint=null;t.rolling=null;}
    View.draw(t,line,translation,index);
  }
  const pick=()=>TT?TT.pick():B?all(select).find(v=>!v.closest('.bpx-player-video-ad')):$(select);
  let popupMedia;
  function mediaIdentity(){
    TT?.invalidate();
    const video=pick();
    if(!video)return undefined;
    const source=video.currentSrc, item=TT?.playerId(video);
    // 推荐流可在同一路由重用播放器。一并核对视频节点、媒体源和条目，只向后台传递随机标识。
    if(popupMedia?.video!==video||popupMedia.source!==source||popupMedia.item!==item)
      popupMedia={video,source,item,id:crypto.randomUUID()};
    return popupMedia.id;
  }
  const ui=FTVideoUI.controls({get:stats,command});
  const targetLanguage=t=>t.target??C.defaultTarget(t.source);
  function describedSource(t){
    if(t.trackLanguage)return t.trackLanguage;
    if(t.kind!=='native')return '';
    return C.languageOfTag(t.nativeTrack?.language)||'';
  }
  const serviceAuto=t=>t.direct&&t.source==='auto'&&C.isLanguage(t.target)&&!describedSource(t);
  let session=null,stoppedKey='';
  async function command(m) {
    if (document.hidden || !m.key || m.key!==C.locationKey(location.href) || !pick())return {ok:false,error:'off'};
    if(m.op==='video-start'||m.op==='video-quick-start')return send({...m,display:View.mode});
    const t=session;
    if(!t&&m.op==='video-quick-stop'){
      // 总开关可能在播放器领取会话前关闭。保留本次关闭，撤销同页待领取的授权。
      stoppedKey=m.key;
      let stopped=false;
      try{
        const result=await send({op:'video-stop',key:m.key,quick:true});
        stopped=!!result?.ok;return result;
      }finally{if(!stopped&&stoppedKey===m.key)stoppedKey='';}
    }
    if(!t||t.key!==m.key)return {ok:false,error:'off'};
    if(m.op==='video-stop'||m.op==='video-quick-stop'){
      // 快捷关闭只停止当前页面。播放、切回前台时不重新套用本站自动规则。
      const quick=m.op==='video-quick-stop';
      if(quick)stoppedKey=t.key;
      try{
        const result=await send({op:'video-stop',id:t.id,quick});
        if(result?.ok&&t===session)clear(t,false);
        return result;
      }finally{
        if(t===session&&quick)stoppedKey='';
      }
    }
    if(t.video!==pick())return {ok:false,error:'off'};
    if(m.op==='video-provider'&&TT&&t.site&&t.rows.length&&['missing','unreadable'].includes(t.pairState)){
      const r=await send({op:m.op,id:t.id,provider:m.provider});
      if(r?.ok && t===session && !t.closed){
        t.site=false;t.direct=true;t.provider=m.provider;t.kind='vtt';t.pairState='';
        t.partialBatch={limit:8,healthy:0,single:new Set()};
        t.next=0;update(t);
      }
      return r;
    }
    if(m.op==='video-retry'&&t.retryPaused){
      const r=await send({op:m.op,id:t.id});
      if(r?.ok&&session===t){
        t.retryPaused=false;t.retryAt=0;t.next=0;t.retrying=0;
        update(t);
      }
      return r;
    }
    if(m.op==='video-direction')return changeDirection(t,m.source,false);
    if(m.op==='video-native' && canLoadNative(t)){
      t.allowNative=true;t.catalogAt=0;update(t);
      return {ok:true};
    }
    if(m.op==='video-transcript'){
      const open=transcriptButton(t);
      if(!open || View.mode==='source')return {ok:false,error:'transcript'};
      t.opened=true;open.click();return {ok:true};
    }
    if(m.op==='video-display'){
      // Stop locally first. Resume only after the worker has accepted the same choice.
      if(m.display==='source'){View.display(m.display);cancelBatch(t);cancelPeer(t);}
      const r=await send({op:m.op,id:t.id,display:m.display});
      if(r?.ok&&t===session)View.display(m.display);
      return r;
    }
    if(m.op==='resume'&&t.suspended&&t.availability==='resume'){
      t.suspended=false;t.absentSince=null;t.next=0;t.catalogAt=0;
      update(t);return {ok:true};
    }
    return {ok:false,error:'off'};
  }
  async function changeDirection(t,source,detect) {
    if(t.directionBusy || !C.isLanguage(source) || !t.direct&&!t.site)return {ok:false,error:'bad'};
    t.directionBusy=true;cancelBatch(t);
    try{
      const r=await send({op:'video-direction',id:t.id,source,detect});
      if(t!==session || t.closed)return {ok:false,error:'off'};
      if(!r?.ok){
        if(detect&&r?.error==='video-language-provider')t.rejectedSource=source;
        return {ok:false,error:r?.error||'off'};
      }
      if(!detect)t.requested=source;
      t.rejectedSource='';
      t.source=source;t.generation++;t.cache.clear();t.recent=[];t.next=0;t.lastIndex=-1;
      t.counts.futureReady=0;t.counts.onTime=0;draw(t);
      if(TT && t.ttError==='language'){
        t.ttError='';t.trackRequest?.abort();t.trackRequest=null;t.checkAt=0;
      }
      return {ok:true};
    } catch {return {ok:false,error:'unknown'};}
    finally {t.directionBusy=false;if(t===session&&!t.closed)tick(t);}
  }
  // Use the current, readable caption. A page event by itself may never authorize a direction.
  function detectLanguage(t,text) {
    const described=describedSource(t);
    if(described)return described;
    if(!TT && State.disabled(t.video) && !independent(t))return '';
    const cue=t.kind==='native'?t.rows[C.find(t.rows,t.video.currentTime)]?.text:'';
    const line=text||cue;
    if(!line||!C.isLine(line))return '';
    if(t.requested!=='auto'&&C.matchesSource(line,t.requested))return t.requested;
    // 没有平台原轨标注时，文字所属的书写系统不足以确定源语种。
    if(t.direct&&t.requested==='auto'&&C.isLanguage(t.target))return '';
    return C.language(line);
  }
  function clear(t,notify=true) {
    if (!t || t.closed) return;
    t.closed=true;
    document.dispatchEvent(new Event(TT?'ft-tiktok-release-v1':'ft-cc-release-v1'));
    t.trackRequest?.abort();t.ttWarm?.controller.abort();releaseCatalog(t);t.paired=[];t.mediaSrc='';
    t.control.abort();
    if(t.video && t.frame) t.video.cancelVideoFrameCallback?.(t.frame);
    t.listeners?.abort();
    clearTimeout(t.seekWake);clearTimeout(t.retryWake);clearTimeout(t.catalogWake);clearInterval(t.timer);
    cancelAnimationFrame(t.boundaryFrame);
    t.observer?.disconnect();t.adObserver?.disconnect();
    View.remove(t);
    t.cache.clear();t.rows=[];t.nodes=[];t.native='';t.latest='';t.text=null;
    t.recent=[];t.blocked='';t.lastPaint=null;t.rolling=null;t.nativeTrack=null;
    if (session===t) {session=null;View.move(false);ui.render();}
    if (notify) send({op:'ended',id:t.id}).catch(()=>{});
  }
  function resetTrack(t) {
    releasePeer(t);cancelBatch(t);t.generation++;t.rows=[];t.nodes=[];t.cache.clear();t.recent=[];t.speech=false;
    if(TT){t.tiktokCuePending=false;t.nativeCueProof=null;}
    if(t.partialBatch&&!TT)t.partialBatch={limit:8,healthy:0,single:new Set()};
    t.kind='waiting';t.trackLanguage='';t.lastIndex=-1;t.next=0;t.latest='';t.stable=0;t.lastLineAt=-Infinity;t.confirmedIndex=-1;
    t.counts.rows=0;t.counts.future=0;t.counts.lastEnd=0;
    draw(t);
  }
  function use(t,kind,rows,nodes=[],speech=false) {
    if (!rows.length || rows.length>15000) return;
    if ((kind==='file'||kind==='catalog' && !(t.video?.duration<=5)) && rows.length===1 && rows[0].start===0 && rows[0].end<=5) {
      resetTrack(t);t.kind='short';return;
    }
    const same=t.kind===kind && rows.length>=t.rows.length && t.rows.every((r,i)=>
      rows[i].start===r.start && rows[i].end===r.end && rows[i].text===r.text);
    if (same && rows.length===t.rows.length) { t.nodes=nodes;return; }
    // The first track can arrive after a current-line request. The document, move,
    // direction and exact-text cache key are unchanged, so don't tear down its paint or request.
    const promote=t.direct&&t.kind==='waiting'&&!t.rows.length&&['file','native','panel','catalog'].includes(kind);
    if(promote)t.next=0;
    else if(!same)resetTrack(t);
    t.rows=rows;t.nodes=nodes;t.kind=kind;t.speech=speech;
    t.counts.tracks++; t.counts.trackMs=Math.round(performance.now()-(t.trackStartedAt??t.born));
    t.counts.rows=rows.length;
    t.counts.future=rows.filter(r=>r.start>(t.video?.currentTime||0)+5).length;
    t.counts.lastEnd=Math.round(rows.at(-1).end);
  }
  function transcriptButton(t) {
    if(TT||B||!t.direct||t.opened||t.rows.length||t.suspended||t.problem||
       t.availability!=='ready'||document.hidden||!t.fallback)return null;
    return all('ytd-video-description-transcript-section-renderer button').find(el=>
      el.offsetWidth && !el.disabled && el.getAttribute('aria-disabled')!=='true');
  }
  const independent=t=>t.direct && ['catalog','vtt'].includes(t.kind);
  function cancelPeer(t){
    if(t.peerJob){
      t.peerJob.controller.abort();t.peerJob=null;t.peerTried='';
    }
    clearTimeout(t.peerWake);
  }
  function releasePeer(t){
    cancelPeer(t);
    t.peerTried='';t.platform=null;t.catalogTrack=null;
  }
  // 同时取两轨，原文先到即可显示。译轨始终只在此文档中，不进在线译文缓存。
  function readPeer(t,track,signal){
    if(!track?.peer || View.mode==='source' || t.suspended || document.hidden || State.interruption(t.video))return null;
    const controller=new AbortController();
    const job={track:track.peer,controller};
    const lifetime=AbortSignal.any([signal,t.control.signal,controller.signal]);
    job.done=FTTrackSource.read(job.track,lifetime);
    return job;
  }
  function joinPeer(t,v,track,job){
    const peer=track?.peer;
    if(!peer || t.peerTried===peer.url || View.mode==='source' || document.hidden || t.suspended ||
      !FTTrackSource.sameTrack(t.catalogTrack,track))return;
    if(!job || !FTTrackSource.sameTrack(job.track,peer))job=readPeer(t,track,t.control.signal);
    if(!job)return;
    cancelPeer(t);
    const rows=t.rows,src=v.currentSrc;
    t.peerJob=job;t.peerTried=peer.url;
    const current=()=>!t.closed && t===session && job===t.peerJob && t.rows===rows && !document.hidden &&
      !t.suspended && v===pick() && v.currentSrc===src && C.locationKey(location.href)===t.key &&
      !State.interruption(v) && !State.root(v)?.matches('.ad-showing,.ad-interrupting');
    // 缓冲、片头静音时让平台多一点时间。已有对白时只短等，慢译轨不能卡住首屏。
    const now=v.currentTime,index=C.find(rows,now);
    const gap=index<0?(rows[C.nextRow(rows,now)]?.start??now)-now:0;
    const delay=Math.min(1100,Math.max(300,gap*1000/(v.playbackRate||1)-520));
    job.until=performance.now()+delay;
    t.peerWake=setTimeout(()=>{if(current())tick(t);},delay+2);
    void job.done.then(async data=>{
      if(!data.rows || !current())return;
      const fresh=await FTTrackSource.inspect(t.id,t.key,t.requested,t.target);
      if(!current() || !fresh.peer || !FTTrackSource.sameTrack(track,fresh) ||
         !FTTrackSource.sameTrack(peer,fresh.peer))return;
      const match=FTCaptionPair.align(rows,data.rows,track.lang,track.asr||peer.asr,peer.lang);
      if(match.count)t.platform={...match,asr:peer.asr,ready:v.currentTime};
    }).catch(()=>{}).finally(()=>{
      if(job!==t.peerJob)return;
      if(!current())t.peerTried='';
      t.peerJob=null;clearTimeout(t.peerWake);
      t.next=0;
      if(!t.closed)tick(t);
    });
  }
  const platformLine=(t,i)=>!t.visual && ['catalog','vtt'].includes(t.kind) &&
    t.source===t.trackLanguage && t.platform?.byIndex[i];
  function directLines(t,idx,now,rate,end=0){
    let list=C.directBatch(t.rows,idx,now,rate,t.source,(s,i)=>platformLine(t,i)||t.cache.has(s),end);
    const partial=t.partialBatch;
    if(partial){
      const row=t.rows[idx];
      const shortLanding=row && row.text===list[0] && now>=row.start &&
        row.end-now<.95*(rate||1) && performance.now()-t.seekAt<900;
      // A short seek landing cannot afford sending a group, hitting a size
      // error and waiting through another provider interval to recover it.
      if(TT&&shortLanding || partial.single.has(list[0]))return list.slice(0,1);
      list=list.filter(text=>!partial.single.has(text)).slice(0,partial.limit);
    }
    // 从半句话中途进入时先顾及眼前几句，之后按正常窗口补足。避免短片额外拆批。
    if(t.kind==='catalog' && !t.counts.requests && !t.cache.size && idx>0 &&
      t.rows[idx]?.start<now-.12 && (t.rows.length>24 || t.peerJob))return list.slice(0,4);
    return list;
  }
  function releaseCatalog(t){
    releasePeer(t);clearTimeout(t.catalogWake);t.catalogWake=0;t.wakeAfterCatalog=null;
    t.nativeLoad?.cancel();t.nativeLoad=null;t.nativeTried=false;
    t.catalogRequest?.abort();t.catalogRequest=null;t.catalogState='';
    t.attempted='';t.catalogAt=0;t.catalogSrc='';t.refreshed=false;
    t.allowNative=false;t.recheckUntil=0;t.previousFailed='';
  }
  function adopt(t,v,data,descriptor,job){
    t.catalogState='ready';t.catalogSrc=v.currentSrc;t.allowNative=false;
    t.recheckUntil=data.provisional?(t.recheckUntil||performance.now()+9000):0;
    use(t,'catalog',data.rows,[],data.speech);
    if(t.kind==='short'){t.catalogState='short';return;}
    t.trackLanguage=data.lang;t.attempted='';t.nextDetection=0;
    t.trackInfo=data.locale||data.lang;t.machine=!!data.asr;
    if(descriptor){
      releasePeer(t);
      t.catalogTrack=descriptor;
      joinPeer(t,v,descriptor,job);
    }
    update(t);
  }
  // 空响应不等于没有字幕。默认不切换 CC，仅允许用户为当前视频单独授权一次。
  function canLoadNative(t){
    return t.direct&&!B&&!TT&&!t.problem&&!t.suspended&&!t.rows.length&&t.catalogState==='empty'&&
      !t.nativeTried&&!t.allowNative&&t.video&&!t.video.paused&&State.disabled(t.video)&&View.mode!=='source';
  }
  function loadFromPlayer(t,v,track){
    if(B || t.nativeTried || t.nativeLoad || v.paused || v.readyState<2 || v.seeking ||
       t.problem || t.suspended || t.rows.length || View.mode==='source' || State.disabled(v)&&!t.allowNative)return;
    t.nativeLoad=FTTrackSource.nativeLoad(v,t.key,track,t.id,data=>{
      t.nativeLoad=null;
      if(t.closed || t!==session || t.suspended || v!==pick())return;
      if(!data){t.catalogState='unreadable';return;}
      adopt(t,v,{...data,locale:track.locale,asr:track.asr});
    },t.allowNative);
    if(t.nativeLoad){t.nativeTried=true;t.allowNative=false;t.catalogState='loading';}
  }
  // Metadata arrives before the CC control on some pages and after playback on others.
  // Poll descriptors, never a failing URL. Bind the response to the same document and media.
  async function discover(t,v){
    if(!t.direct || document.hidden || v.ended || t.problem ||
       t.kind==='catalog' && performance.now()>=t.recheckUntil || t.catalogRequest || t.nativeLoad || performance.now()<t.catalogAt ||
       State.root(v)?.matches('.ad-showing,.ad-interrupting'))return;
    const age=performance.now()-t.born;
    // 有些页面只更新播放器对象，不发送媒体事件。启动初期每个更新周期都可检查一次。
    t.catalogAt=performance.now()+(t.kind!=='catalog' && age<1800?180:age<9000?450:2300);
    const request=t.catalogRequest=new AbortController(),src=v.currentSrc;
    let peerRead=null;
    const current=()=>!t.closed && !request.signal.aborted && t.catalogRequest===request &&
      session===t && v===pick() && v.currentSrc===src && !document.hidden &&
      C.locationKey(location.href)===t.key && !State.root(v)?.matches('.ad-showing,.ad-interrupting');
    try{
      const choice=t.requested;
      const next=await FTTrackSource.inspect(t.id,t.key,choice,t.target);
      if(!current())return;
      const upgrade=t.kind==='catalog';
      if(upgrade && !next.url)return;
      if(upgrade && t.catalogTrack && FTTrackSource.sameTrack(t.catalogTrack,next)){
        // B 站常先给原轨，稍后再由播放器补齐其他语言。
        if(t.peerTried && (!next.peer || !FTTrackSource.sameTrack(t.catalogTrack.peer,next.peer))){
          cancelPeer(t);t.platform=null;t.peerTried='';
        }
        t.catalogTrack=next;
        joinPeer(t,v,next);
        return;
      }
      if(upgrade && !t.catalogTrack && next.lang===t.trackLanguage &&
         next.locale===t.trackInfo && next.asr===t.machine)return;
      if(!next.url && !next.listedOnly){t.catalogState=next.state||'';return;}
      if(v.readyState<1)return;
      const recent=FTTrackSource.previous(t.key,next,t.born);
      const previous=recent?.url!==t.previousFailed && recent;
      const file=previous||next;
      if(!file.url || file.url===t.attempted){
        if(!file.url && !t.nativeTried)t.catalogState='empty';
        if(t.catalogState==='empty')loadFromPlayer(t,v,next);
        return;
      }
      t.attempted=file.url;
      if(!upgrade)t.catalogState='loading';
      const primary=FTTrackSource.read(file,request.signal);
      peerRead=readPeer(t,next,request.signal);
      let data=await primary;
      if(!current())return;
      // 历史资源可能已过期。再尝试同一目录提供的当前地址一次，不重复下载旧地址。
      if(!data.rows && previous)t.previousFailed=file.url;
      if(!data.rows && previous && next.url && next.url!==file.url){
        t.attempted=next.url;
        data=await FTTrackSource.read(next,request.signal);
        if(!current())return;
      }
      const fresh=await FTTrackSource.inspect(t.id,t.key,choice,t.target);
      if(!current()||choice!==t.requested){t.attempted='';return;}
      if(!FTTrackSource.sameTrack(next,fresh)){t.attempted='';if(!upgrade)t.catalogState='';return;}
      if(!data.rows){
        if(!upgrade){
          t.catalogState=data.state;
          if(data.state==='empty')loadFromPlayer(t,v,next);
        }
        return;
      }
      adopt(t,v,{...data,locale:next.locale,asr:next.asr,provisional:fresh.provisional},fresh,peerRead);
    }catch{
      if(current())t.catalogState='unreadable';
    }finally{
      if(peerRead && peerRead!==t.peerJob)peerRead.controller.abort();
      if(t.catalogRequest===request){
        if(!current()){t.attempted='';t.catalogState='';}
        t.catalogRequest=null;
        const wake=t.wakeAfterCatalog;t.wakeAfterCatalog=null;wake?.();
      }
    }
  }
  function loadRows(t) {
    const v=t.video;
    if (TT) {
      if(!v || document.hidden)return;
      if(!t.rows.length && !t.trackRequest && performance.now()>=t.checkAt &&
         !['language','no-pair','unsupported'].includes(t.ttError))void loadTikTok(t,v);
      warmTikTok(t,v);
      return;
    }
    if(!v)return;
    if(v.readyState>=1)void discover(t,v);
    if(t.catalogTrack && !t.peerTried && !t.problem && t.availability!=='ad')joinPeer(t,v,t.catalogTrack);
    if(t.kind==='catalog' || t.kind==='file')return;
    const active=Array.from(v.textTracks||[]).find(tr=>tr.mode==='showing' && ['captions','subtitles'].includes(tr.kind) && tr.cues?.length);
    if (active) {
      if (t.nativeTrack!==active || t.trackLength!==active.cues.length) {
        t.nativeTrack=active;t.trackLength=active.cues.length;
        use(t,'native',C.normalize(Array.from(active.cues,c=>[c.startTime,c.endTime,c.text])));
      }
      return;
    }
    if (t.kind==='native') {resetTrack(t); t.nativeTrack=null;}
    if (B) return;
    const nodes=all('transcript-segment-view-model, ytd-transcript-segment-renderer');
    if (!nodes.length) { if (t.kind==='panel') resetTrack(t);return; }
    if (nodes.length>15000) return;
    const read=node=>C.clean($('.ytAttributedStringHost,.segment-text',node)?.textContent);
    if (t.nodes[0]===nodes[0] && t.nodes.length===nodes.length && read(nodes[0])===t.rows[0]?.text &&
        read(nodes.at(-1))===t.rows.at(-1)?.text) return;
    const labels=nodes.map(el=>C.panelTime($('.ytwTranscriptSegmentViewModelTimestamp,.segment-timestamp',el)?.textContent));
    if (labels.some((s,i)=>s<0 || i>0 && s<labels[i-1])) return;
    const rows=nodes.map((el,i)=>({start:labels[i],end:Math.min(labels[i]+45,labels[i+1]??v.duration),text:read(el)}));
    if (rows.some(r=>!r.text || !Number.isFinite(r.end))) return;
    use(t,'panel',rows,nodes);
  }
  const sameTikTok=(t,v)=>t.video===v && v?.isConnected && t.mediaSrc===TT.media(v) && t.mediaId===TT.playerId(v);
  function warmTikTok(t,v){
    if(t.problem || t.ttWarm?.video===v || t.ttWarm?.from===v ||
       !t.direct&&!t.site || View.mode==='source')return;
    const next=TT.adjacent(v);
    if(!next)return;
    t.ttWarm?.controller.abort();
    const controller=new AbortController(),promoted=new AbortController(),id=TT.playerId(next);
    const warm={from:v,video:next,id,controller,promoted,ready:false};
    warm.done=TT.read(t.id,next,t.requested,t.site,controller.signal,true,promoted.signal,t.target)
      .then(data=>{warm.ready=!!data?.rows?.length;return data;}).catch(()=>null);
    t.ttWarm=warm;
  }
  async function loadTikTok(t,v){
    const request=t.trackRequest=new AbortController(),gen=t.generation;
    let rows;
    const current=()=>!request.signal.aborted && !t.closed && (rows?t.rows===rows:t.generation===gen) &&
      sameTikTok(t,v) && TT.pick()===v && C.locationKey(location.href)===t.key;
    const warm=t.ttWarm;
    let adopted=false;
    try{
      let data,prefetched='';
      if(warm?.video===v && warm.id===t.mediaId){
        const ready=warm.ready;
        warm.promoted.abort();
        data=await warm.done;
        if(data?.rows?.length)prefetched=ready?'ready':'in-flight';
        if(t.ttWarm===warm)t.ttWarm=null;
      }
      if(!current())return;
      if(!data?.rows)data=await TT.read(t.id,v,t.requested,t.site,request.signal,false,undefined,t.target);
      if(!current())return;
      t.trackLanguage=data.lang||'';
      t.ttError=data.error||'';t.ttAvailability=data.availability||'';
      t.trackFailure=data.failure||'';t.trackVia=data.via||'';t.trackPrefetched=prefetched;
      t.trackHeadersMs=data.headersMs||0;t.trackNetworkMs=data.networkMs||0;
      if(!data.rows){request.abort();return;}
      use(t,t.site?'pair':'vtt',data.rows);
      rows=t.rows;
      t.trackLanguage=data.lang;
      adopted=true;
      if(t.site){
        t.pairState='checking';
        update(t);
        const peer=await TT.readPair(t.id,v,data,request.signal,current);
        if(!current())return;
        t.paired=peer.rows||[];
        t.pairState=t.paired.length?'ready':peer.failure==='no-pair'?'missing':'unreadable';
        return;
      }
      if(t.direct && data.target && View.mode!=='source'){
        // Let the already available source timeline paint. A slow paired track
        // gets a short head start, after that uncovered cues go to the provider.
        const job={controller:request,until:performance.now()+220};
        t.peerJob=job;
        const {rows:paired}=await TT.download(data.target,request.signal);
        if(sameTikTok(t,v) && !t.closed && t.peerJob===job && t.rows===data.rows && !document.hidden){
          const match=FTCaptionPair.align(data.rows,paired,data.lang,false,t.target);
          if(match.count)t.platform={...match,ready:v.currentTime};
          t.peerJob=null;t.next=0;tick(t);
        }
      }
    }catch{
      if(current()){
        if(!adopted)t.ttError='track-read';
        else if(t.site)t.pairState='unreadable';
      }
    }finally{
      if(t.trackRequest===request){
        t.trackRequest=null;
        t.checkAt=performance.now()+(t.ttAvailability==='absent'?1700:t.ttError==='track-read'?1200:t.ttError?750:0);
      }
      if(!t.closed)tick(t);
    }
  }
  function nativeLine(t,ttSelector=tiktokLiveLine) {
    const player=State.root(t.video);
    if(!player)return '';
    const text=TT?(t.ttError==='unsupported'?'':TT.renderedCaption(t.video,player,ttSelector)?.text||''):
      C.clean(all(selector,player).map(e=>e.textContent).join(' '));
    // A login banner is not speech and must never be sent to a translator.
    return C.isLine(text)?text:'';
  }
  function tiktokCueRevealed(t,index){
    const row=t.rows[index],proof=t.nativeCueProof;
    // 播放器只会隐藏自己已经替换的原句。变化、跳播或换片后让平台重新显示，再读可见文字。
    if(row&&proof?.row===row&&proof.move===t.move&&proof.generation===t.generation&&proof.caption?.isConnected&&
       proof.caption.textContent===proof.raw&&t.caption?.hasAttribute('data-ft-native-proof'))return true;
    const player=row&&State.root(t.video),expected=C.key(row?.text);
    const native=player&&expected&&t.ttError!=='unsupported'?
      TT.nativeCueVisibility(t.video,t.trackLanguage||t.source,expected):'absent';
    if(native==='visible'){
      t.nativeCueProof={row};
      return true;
    }
    t.nativeCueProof=null;
    t.caption?.removeAttribute('data-ft-native-proof');
    if(!player||!expected||t.ttError==='unsupported')return false;
    // 有原字幕源但这一帧没读到整句时继续等。纯字幕轨的普通模式仍按时码。
    if(native==='absent'&&!player.querySelector(tiktokCaption))return true;
    const visible=TT.renderedCaption(t.video,player,tiktokCaption);
    if(!visible||C.key(visible.text)!==expected)return false;
    t.nativeCueProof={row,move:t.move,generation:t.generation,caption:visible.caption,raw:visible.caption.textContent};
    return true;
  }
  function visualCrop(t){
    if(ui.expanded || (window.visualViewport?.scale??1)!==1)return null;
    const v=t.video,frame=v.getBoundingClientRect();
    let {x,y,width,height}=frame;
    const fit=getComputedStyle(v).objectFit;
    if(v.videoWidth && v.videoHeight && ['contain','scale-down'].includes(fit)){
      const scale=Math.min(width/v.videoWidth,height/v.videoHeight,fit==='scale-down'?1:Infinity);
      x+=(width-v.videoWidth*scale)/2;y+=(height-v.videoHeight*scale)/2;
      width=v.videoWidth*scale;height=v.videoHeight*scale;
    }
    // 只交给本机 OCR 可见视频下半部。尺寸改变后，旧截图位置不能用于新画面。
    const left=Math.max(0,x+width*.06),right=Math.min(innerWidth,x+width*.94);
    const top=Math.max(0,y+height*.52),bottom=Math.min(innerHeight,y+height*.98);
    if(right-left<140||bottom-top<48)return null;
    const box=t.caption?.shadowRoot?.querySelector('.box')?.getBoundingClientRect();
    if(box?.width && box.height && box.left<right && box.right>left && box.top<bottom && box.bottom>top)return null;
    return {x:left/innerWidth,y:top/innerHeight,width:(right-left)/innerWidth,height:(bottom-top)/innerHeight};
  }
  function loseVisual(t,token){
    if(!t.visual||t.visual.token!==token)return;
    t.visual.lost=true;t.visual.cue=null;
    // 画面识别仍需重新授权，平台字幕应立即恢复。
    t.caption?.removeAttribute('data-ft-visual-sync');
    draw(t);
  }
  function visualCueRevealed(t,index,clock){
    const mode=t.visual,v=t.video,row=t.rows[index];
    if(mode.lost||!row||t.source!=='en'||C.language(row.text)!=='en'||document.hidden){mode.cue=null;return false;}
    if(mode.cue?.row!==row || mode.cue.move!==t.move || mode.cue.generation!==t.generation){
      t.visualSeq=(t.visualSeq||0)+1;
      mode.cue={row,move:t.move,generation:t.generation,seq:t.visualSeq,confirmed:false};
    }
    const cue=mode.cue;
    if(cue.confirmed)return true;
    // 识别结果只可放行取样时的同一条字幕。移位、换片或重新授权后即使回包也作废。
    if(mode.busy||clock<mode.next||clock-(t.landAt??-Infinity)<170)return false;
    const crop=visualCrop(t);
    if(!crop)return false;
    const aspect=innerWidth/innerHeight;
    const cropChanged=previous=>Object.keys(crop).some(key=>Math.abs(crop[key]-previous[key])>.008);
    if(cue.crop && (cue.aspect!==aspect||cropChanged(cue.crop))){mode.cue=null;return false;}
    cue.crop=crop;cue.aspect=aspect;
    mode.next=clock+320;mode.busy=true;
    void send({op:'visual-sample',id:t.id,token:mode.token,seq:cue.seq,text:row.text,crop,aspect}).then(r=>{
      if(!r?.confirmed||session!==t||t.closed||mode!==t.visual||mode.cue!==cue||t.video!==v||v.seeking||
         !sameTikTok(t,v)||document.hidden||cue.move!==t.move||cue.generation!==t.generation||
         t.rows[C.find(t.rows,v.currentTime)]!==row)return;
      const currentCrop=visualCrop(t);
      if(!currentCrop||aspect!==innerWidth/innerHeight||cropChanged(currentCrop))return;
      cue.confirmed=true;
      tick(t);
    }).catch(()=>{}).finally(()=>{mode.busy=false;});
    return false;
  }
  const similar=Timing.matches;
  function position(t,now,txt) {
    const rows=t.rows;
    if (TT || t.kind==='catalog' || t.kind==='native') return C.find(rows,now);
    if (t.kind==='panel') {
      if (!txt) return -1;
      const nominal=C.find(rows,now);
      if (nominal<0) return -1;
      for (const j of [nominal,nominal-1,nominal+1,nominal-2]) {
        const e=t.nodes[j],r=rows[j];
        if (!e || !e.isConnected || now<r.start-1 || now>r.end+1) continue;
        if (similar(txt,r.text) && (j===nominal || e.classList.contains('ytwTranscriptSegmentViewModelHostActive') || e.hasAttribute('active'))) return j;
      }
      return -1;
    }
    if (t.kind==='file') {
      const idx=C.find(rows,now);
      // Require confirmation against the active player. No billing from a page message alone.
      if (idx>=0 && similar(txt,rows[idx].text,t.speech)) return idx;
      if(t.speech && idx>=0 && t.direct && t.cache.get(rows[idx].text)?.text && now>=t.confirmedAt){
        if(t.active===idx && t.confirmedIndex===idx && now-t.confirmedAt<.65)return idx;
        if(idx>0 && t.confirmedIndex===idx-1 && now-t.confirmedAt<1.1 && now-rows[idx].start<.72 &&
            rows[idx].start-rows[idx-1].end<=.32 && Timing.follows(txt,rows[idx-1].text,rows[idx].text))return idx;
      }
      if (!txt) return -1;
      // Some players switch their own text one caption update before or after the cue boundary.
      // Permit only exact native text in this small neighborhood, never a free-running time offset.
      if (performance.now()-t.seekAt<350) return -1;
      const tolerance=Math.min(.48,.24*t.video.playbackRate);
      for (const j of [C.find(rows,now-tolerance),C.find(rows,now+tolerance),idx-1,idx+1]) {
        const r=rows[j];
        if (r && now>=r.start-tolerance && now<r.end+tolerance && C.key(txt) && C.key(txt)===C.key(r.text)) return j;
      }
      return -1;
    }
    return -1;
  }
  // 只撤销本次会话中的旧批次。落点仍在同一批时继续使用在途结果。
  function cancelBatch(t){
    const pending=t.batch;
    if(!pending || pending.cancelled || !t.direct)return;
    pending.cancelled=true;
    void send({op:'video-skip',id:t.id,seq:pending.seq}).catch(()=>{});
  }
  function bufferEnd(t,v){
    if(!independent(t)||v.seeking||v.paused||performance.now()-Math.max(t.born,t.seekAt)<1800)return 0;
    const ranges=v.buffered,now=v.currentTime;
    for(let i=0;i<ranges.length;i++){
      if(ranges.start(i)<=now && ranges.end(i)>=now)return ranges.end(i);
    }
    return 0;
  }
  function cache(t,text,value) {
    t.cache.delete(text);t.cache.set(text,value);
    if (t.cache.size>(t.direct?128:24)) t.cache.delete(t.cache.keys().next().value);
  }
  async function request(t,lines,index) {
    const scope=t.generation,move=t.move;
    const issued=t.video.currentTime;
    const considered=index<0?[]:t.rows.slice(index,index+(t.direct?64:8));
    if(t.direct&&index>0&&t.rows.length<=24&&t.rows.at(-1)?.end<=150)considered.push(...t.rows.slice(0,index));
    const positions=lines.map(text=>considered.find(r=>r.text===text));
    t.busy=true;
    const seq=++t.sequence;
    t.batch={seq,lines,move,scope};
    try {
      const r=await send({op:'translate',id:t.id,lines,seq});
      if (t.closed) return;
      if(r?.error==='superseded'){
        t.counts.cancelled++;t.next=0;return;
      }
      if(r?.retry && t.direct){
        t.retrying=r.retry;t.counts.retries++;
        t.retryAt=performance.now()+r.wait;
        clearTimeout(t.retryWake);
        t.retryWake=setTimeout(()=>{if(!t.closed)tick(t);},r.wait+5);
        return;
      }
      if (r?.error==='busy') {
        // Respect the remaining provider interval. Do not add another 140 ms when
        // the worker already knows exactly how much time remains.
        const wait=r.wait>0 ? r.wait+3 : 140;
        t.next=performance.now()+wait;
        return;
      }
      if(r?.error==='off'){clear(t);return;}
      const partial=t.partialBatch;
      if(partial && (r?.error==='cue-rejected' || TT && r?.error==='format')){
        if(scope!==t.generation || !TT&&t.batch?.cancelled)return;
        partial.healthy=0;
        if(lines.length>1){
          partial.limit=Math.max(1,Math.floor(lines.length/2));
          // 先补落点。长批失败后，再等一轮批量可能赶不上当前短句。
          partial.single.add(lines[0]);t.next=0;
        }else{
          partial.single.delete(lines[0]);cache(t,lines[0],{text:'',ready:t.video.currentTime});
          t.counts.unusable++;
        }
        return;
      }
      if(t.retrying&&r?.ok)t.counts.restored++;
      t.retryAt=0;t.retrying=0;
      if(r?.error==='retry-paused'){t.retryPaused=true;return;}
      if (!r?.ok) { t.problem=r?.error||'unknown';t.format=r?.format;return; }
      const n=t.counts;
      n.requests++;n.sent+=lines.length;n.chars+=r.chars;n.inTokens+=r.inTokens;n.outTokens+=r.outTokens;
      n.apiMs+=r.ms;n.maxMs=Math.max(n.maxMs,r.ms);n.wrapped+=r.wrapped?1:0;
      if (scope!==t.generation) {n.ignored++;return;}
      if (move!==t.move) n.moved++;
      if(partial && lines.length===partial.limit && r.out.every(Boolean) && ++partial.healthy===3){
        partial.limit=Math.min(8,partial.limit*2);partial.healthy=0;
      }
      const now=t.video?.currentTime;
      lines.forEach((s,i)=>{
        const value=r.out[i],ready=Number.isFinite(now)?now:Infinity;
        if(partial){
          if(value===null){partial.single.add(s);return;}
          partial.single.delete(s);
        }
        if (!C.key(value) || C.key(s)===C.key(value) || C.language(value) && !C.matchesSource(value,targetLanguage(t))) {
          cache(t,s,{text:'',ready});n.unusable++;return;
        }
        cache(t,s,{text:value,ready,at:positions[i]?.start,move});
        if(index<0 && move===t.move && t.direct){
          t.recent=[{line:s,out:value,ready,move},...t.recent].slice(0,5);
        }
        if (move===t.move && positions[i]?.start>Math.max(ready,issued)) n.futureReady++;
      });
      // Recompute the active cue from the current media clock. A response never paints directly.
    } catch {if (!t.closed) t.problem='unknown';}
    finally {t.batch=null;t.busy=false;if(!t.closed)tick(t);}
  }
  // currentTime already refers to the destination while the media decoder is
  // buffering. Coalesce drag events, warm only that window, and paint nothing yet.
  function warmSeek(t,v){
    const clock=performance.now();
    if(!independent(t) || t.suspended || t.problem || t.retryPaused || t.busy || t.directionBusy ||
       document.hidden || v.paused || v.ended || v.error || !t.caption?.isConnected ||
       t.source==='auto' || t.source===targetLanguage(t) || View.mode==='source' || clock<t.next || clock<t.retryAt || clock<t.seekUntil ||
       clock<t.peerJob?.until ||
       !['waiting','ready'].includes(t.availability) || t.catalogSrc && t.catalogSrc!==v.currentSrc ||
       State.root(v)?.matches('.ad-showing,.ad-interrupting') || pick()!==v)return;
    const now=v.currentTime,at=C.find(t.rows,now);
    const idx=at<0?C.nextRow(t.rows,now):at;
    const lines=directLines(t,idx,now,v.playbackRate);
    if(!lines.length)return;
    t.next=clock+240;
    void request(t,lines,idx);
  }
  function tick(t) {
    const v=t.video;
    if (t.closed || !v || !v.isConnected || t!==session) return;
    if(TT)t.tiktokCuePending=false;
    if (C.locationKey(location.href)!==t.key) {clear(t);return;}
    if (TT && (!sameTikTok(t,v)||TT.pick()!==v||performance.now()<(t.ttScrollUntil||0))) {draw(t);return;}
    if(t.interruption || State.interruption(v)){draw(t);return;}
    if(v.seeking || v.readyState===1 && independent(t)){draw(t);warmSeek(t,v);return;}
    if (v.ended || v.readyState<2 || t.suspended || !t.caption?.isConnected ||
      ['ad','login','playback','fullscreen'].includes(t.availability) ||
      (!B && $('#movie_player.ad-showing,#movie_player.ad-interrupting'))) { draw(t);return; }
    const clock=performance.now(),now=v.currentTime;
    if (t.nativeLoad || State.disabled(v) && !independent(t) || t.directionBusy || t.source==='auto'&&!serviceAuto(t)) {
      t.latest='';t.active=-1;t.fallback=false;draw(t);return;
    }
    const raw=independent(t)?'':nativeLine(t);
    const txt=t.direct&&!t.rows.length?Timing.rollingLine(t,raw,clock):raw;
    if(t.blocked && txt && txt!==t.blocked) {
      // A blank DOM swap is not evidence of a successful seek. A different readable
      // line is, and at 2x even a fixed 200 ms delay can lose the rest of that cue.
      t.freshLanding=t.direct&&!t.rows.length&&!similar(txt,t.blocked,true);
      t.blocked='';
    }
    const stable=Timing.stable(t,txt,clock);
    const idx=position(t,now,txt);
    if(t.speech && idx>=0 && similar(txt,t.rows[idx].text,true)){
      t.confirmedAt=now;t.confirmedIndex=idx;
    }
    const landed=t.freshLanding && !t.rows.length;
    const live=idx<0 && t.kind!=='short' && clock-(t.landAt??t.seekAt)>(landed?35:t.direct?140:450) &&
               !t.blocked && !!txt && C.isLine(txt) && C.matchesSource(txt,t.source);
    const direct=live && stable;
    const text=idx>=0 ? t.rows[idx].text : direct?txt:'';
    if(live)t.lastLineAt=clock;
    t.active=idx;t.fallback=idx<0 && (direct || t.direct&&!t.rows.length && clock-t.lastLineAt<1100);
    // 同一时间轴里偶尔有一句已是目标语言。只显示该行，不把上一句的译文带过来。
    // 未经独立校验或整轨方向选错时仍按原规则停下，不能据此改向或发送。
    const lang=text&&C.language(text),asIs=t.source===targetLanguage(t)||lang&&!C.matchesSource(text,t.source);
    if(asIs && t.source!==targetLanguage(t) && !(independent(t)&&t.trackLanguage===t.source)){draw(t);return;}
    let revealed=true;
    if(TT){
      // 画面同步开启后，时码只用于预译，当前句必须经过画面确认才能上屏。
      if(t.visual)revealed=visualCueRevealed(t,idx,clock);
      else if(t.rows.length)revealed=tiktokCueRevealed(t,idx);
      t.tiktokCuePending=idx>=0&&!revealed;
    }
    if(t.site){
      if (idx!==t.lastIndex && idx>=0) t.counts.activations++;
      t.lastIndex=idx;
      if(revealed&&idx>=0){
        const row=t.rows[idx],other=t.paired[C.find(t.paired,now)];
        const boundary=Math.min(row.end,t.rows[idx+1]?.start??Infinity);
        const aligned=other&&other.start>=row.start-.35&&other.end<=boundary+.2;
        if(aligned&&!t.pairReported){
          t.pairReported=true;
          void send({op:'account-pair',id:t.id,success:true,ms:performance.now()-t.born});
        }
        draw(t,text,aligned?other.text:undefined,idx);
      }
      else draw(t);
      return;
    }
    const reused=idx>=0 && !asIs && platformLine(t,idx);
    // 在线结果已显示时，迟到的译轨从下一句或再次定位开始用，避免同一句换两次译法。
    const keep=reused && t.lastPaint?.index===idx && t.lastPaint.source===text && t.lastPaint.target;
    const result=reused?{text:keep||reused,ready:t.platform.ready}:text&&!asIs?t.cache.get(text):null;
    if(!revealed)draw(t);
    else if(t.direct){
      const cached=asIs?null:live?Timing.currentTranslation(t,txt,now):
        idx>=0 && t.speech && !result?.text ? Timing.currentTranslation(t,text,now) : null;
      const current=cached?.line || text || (live&&!t.rows.length?txt:'');
      const paint=Timing.present(t,now,clock,current,cached?.out||result?.text,idx,live);
      // 即使在线翻译超时，也保留已经校验的时间轴原文和缓存。
      View.draw(t,paint?.source,paint?.target,paint?.index,!t.problem||independent(t));
    }else draw(t,text,result?.text,idx);
    if (idx!==t.lastIndex) {
      t.lastIndex=idx;
      if (idx>=0) {
        t.counts.activations++;
        if (result?.text) {
          t.counts.hits++;
          if(reused)t.counts.platformHits++;
          if (result.move===t.move && result.at===t.rows[idx].start && result.ready<result.at) t.counts.onTime++;
        }
      }
    }
    if (View.mode==='source' || t.source===targetLanguage(t) || t.problem || t.retryPaused || t.busy || document.hidden || clock<t.next || clock<t.retryAt ||
        clock<t.peerJob?.until ||
        (independent(t)?clock<t.seekUntil:clock-t.seekAt<(landed?45:200))) return;
    if(v.paused && (result||t.automatic||t.fromPlayer||t.retrying))return;
    if(!text){
      // 片头或对白间隙仅对已确认的独立时间轴准备下一句。
      if(!independent(t) || v.paused || idx>=0)return;
      const upcoming=C.nextRow(t.rows,now);
      t.next=clock+240;
      const lines=directLines(t,upcoming,now,v.playbackRate,bufferEnd(t,v));
      if(lines.length)void request(t,lines,upcoming);
      return;
    }
    if(t.direct){
      // Allow an already loading track to win. Skip tiny revisions of an unfinished prefix.
      if(idx<0 && !result && (clock-t.born<165 || Timing.waitForWords(t,text,now)))return;
      // Passive page events still require the current player's text to match.
      const lines=idx>=0?directLines(t,idx,now,v.playbackRate,bufferEnd(t,v)):result?[]:[text];
      if(lines.length){
        t.next=clock+(idx>=0?240:0);
        void request(t,lines,idx);
      }else if(idx>=0)t.next=clock+240;
      return;
    }
    if (idx>=0 && result && t.rows.slice(idx+1,idx+3).every(r=>t.cache.has(r.text))) return;
    const lines=idx>=0 ? C.batch(t.rows,idx,now,v.playbackRate,t.source,s=>t.cache.has(s),B?2:4):result?[]:[text];
    if (lines.length) {t.next=clock+180;void request(t,lines,idx);}
    else t.next=clock+300;
  }
  function bind(t,v) {
    if (t.video && t.frame) t.video.cancelVideoFrameCallback?.(t.frame);
    clearTimeout(t.seekWake);cancelAnimationFrame(t.boundaryFrame);t.boundaryFrame=0;
    t.listeners?.abort();t.adObserver?.disconnect();t.observer?.disconnect();
    if (t.video) {
      // Rebuilt media must confirm its own track; do not inherit a stale time map.
      draw(t);t.move++;resetTrack(t);t.nativeTrack=null;t.blocked='';
      t.observer=null;t.anchor=null;t.absentSince=null;
    }
    releaseCatalog(t);
    t.video=v;
    if(TT){
      t.trackRequest?.abort();t.trackRequest=null;t.paired=[];
      const previous=t.mediaId;
      t.mediaSrc=TT.media(v);t.mediaId=TT.playerId(v);
      t.ttCardTop=TT.cardOf(v)?.getBoundingClientRect().top;
      if(t.ttWarm && t.ttWarm.video!==v){t.ttWarm.controller.abort();t.ttWarm=null;}
      if(previous!==t.mediaId || t.kind==='waiting')t.checkAt=0;
      t.ttError='';t.ttAvailability='';t.pairState='';t.suspended=false;t.detected='';t.nextDetection=0;
      if(t.partialBatch)t.partialBatch={limit:8,healthy:0,single:new Set()};
      t.trackStartedAt=performance.now();t.trackFailure='';t.trackVia='';t.trackPrefetched='';
      t.trackHeadersMs=0;t.trackNetworkMs=0;
      t.counts.futureReady=0;t.counts.onTime=0;t.counts.trackMs=0;
      t.absentSince=null;t.lastLineAt=-Infinity;t.active=-1;t.fallback=false;t.seekUntil=0;t.landAt=undefined;
      ui.videoChanged();
    }
    const listeners=new AbortController();t.listeners=listeners;
    const listen=(e,f)=>v.addEventListener(e,f,{signal:listeners.signal});
    if(!B&&!TT){
      const updateInterruption=()=>{
        if(State.interruption(pick())!==(t.interruption||''))update(t);
      };
      listen('enterpictureinpicture',updateInterruption);
      listen('leavepictureinpicture',updateInterruption);
      const root=State.root(v);
      if(root){
        t.adObserver=new MutationObserver(updateInterruption);
        t.adObserver.observe(root,{attributes:true,attributeFilter:['class']});
      }
    }
    const run=()=>tick(t);
    listen('emptied',()=>{
      if(TT){TT.invalidate();draw(t);update(t);return;}
      if(State.interruption(v)==='ad'){update(t);return;}
      releaseCatalog(t);resetTrack(t);t.nativeTrack=null;t.move++;t.blocked='';t.fallback=false;
    });
    listen('seeking',()=>{
      t.blocked=t.latest||t.rolling?.clean||t.lastPaint?.source||t.blocked||'';t.latest='';
      const clock=performance.now(),rapid=clock-t.seekAt<310;
      t.freshLanding=false;t.seekAt=clock;t.landAt=Infinity;
      clearTimeout(t.seekWake);
      if(independent(t)){
        if(t.peerJob)t.peerJob.until=Math.min(t.peerJob.until,clock+120);
        // 单次定位很快发出，连续拖动等待最终落点，避免中间位置占满翻译额度。
        if(t.batch){
          const now=v.currentTime,pos=C.find(t.rows,now),idx=pos<0?C.nextRow(t.rows,now):pos;
          const needed=directLines(t,idx,now,v.playbackRate);
          // 命中当前句不代表下一句已准备好。保留能补上第一个缺口的批次。
          if(!t.batch.lines.includes(needed[0]))cancelBatch(t);
        }
        const delay=rapid?145:24;
        t.seekUntil=clock+delay;t.seekWake=setTimeout(run,delay+2);
      }
      t.move++;t.active=-1;t.lastIndex=-1;t.next=0;t.recent=[];t.confirmedIndex=-1;t.lastLineAt=-Infinity;t.fallback=false;draw(t);
    });
    listen('seeked',()=>{t.landAt=performance.now();t.stable=t.landAt;});
    for (const e of ['seeked','timeupdate','pause','play','ratechange','loadeddata','ended']) listen(e,run);
    const frame=()=>{if(!t.closed && t.video===v){run();t.frame=v.requestVideoFrameCallback(frame);}};
    if (v.requestVideoFrameCallback) t.frame=v.requestVideoFrameCallback(frame);
    // 视频帧率常低于屏幕刷新率。只在字幕索引改变的绘制帧补一次更新，不提前换句。
    const boundary=()=>{
      t.boundaryFrame=0;
      if(t.closed||t.video!==v||v.ended||v.paused||document.hidden)return;
      if(independent(t)&&!v.seeking&&v.readyState>=2&&C.find(t.rows,v.currentTime)!==t.active)run();
      t.boundaryFrame=requestAnimationFrame(boundary);
    };
    const watch=()=>{if(!t.boundaryFrame&&!v.paused&&!document.hidden)t.boundaryFrame=requestAnimationFrame(boundary);};
    listen('play',watch);
    document.addEventListener('visibilitychange',watch,{signal:listeners.signal});watch();
    if (v.textTracks) v.textTracks.addEventListener('change',()=>{loadRows(t);run();},{signal:listeners.signal});
  }
  function update(t) {
    if (t.closed) return;
    const expired=t.until!==undefined&&(Date.now()>=t.until||performance.now()>=t.deadline);
    if(!chrome.runtime?.id){clear(t,false);return;}
    if(C.locationKey(location.href)!==t.key||expired){clear(t);return;}
    const visual=t.visual,clock=performance.now();
    if(visual&&!visual.lost&&!document.hidden&&clock>=visual.heartbeat){
      visual.heartbeat=clock+1200;
      void send({op:'visual-heartbeat',id:t.id,token:visual.token}).then(r=>{
        if(!r?.ok && clock-visual.started>4500)loseVisual(t,visual.token);
      }).catch(()=>{if(clock-visual.started>4500)loseVisual(t,visual.token);});
    }
    const v=pick();
    if (!v) {draw(t);ui.sync(null);return;}
    const interruption=State.interruption(v);
    if(interruption){
      if(interruption!==t.interruption){
        t.interruption=interruption;t.generation++;t.move++;
        // 广告与浏览器画中画期间保留当前正片的时间轴和已译缓存。
        t.blocked=t.latest||t.lastPaint?.source||t.blocked;t.latest='';
        t.active=-1;t.lastIndex=-1;t.recent=[];t.lastLineAt=-Infinity;t.fallback=false;
        t.nativeLoad?.cancel();t.catalogRequest?.abort();cancelPeer(t);cancelBatch(t);
      }
      t.availability=interruption;draw(t);ui.sync(v);return;
    }
    if(t.interruption){
      t.interruption='';t.availability='waiting';t.catalogAt=0;t.next=0;
    }
    if (v!==t.video || TT && !sameTikTok(t,v) || t.catalogSrc && t.catalogSrc!==v.currentSrc) bind(t,v);
    View.mount(t);
    loadRows(t);
    const suspended=t.suspended;
    const caption=State.disabled(v)?'':nativeLine(t);
    t.detected=detectLanguage(t,caption);
    t.availability=State.update(t,caption);
    if(t.availability==='waiting' && !caption && v.readyState>=2 && !v.ended && !v.seeking &&
       !document.hidden && !t.suspended && t.fallback && performance.now()-t.lastLineAt<400)t.availability='ready';
    if(!TT&&!B&&t.direct&&!t.refreshed&&t.kind==='waiting'&&t.availability==='ready'&&
       !t.suspended && View.mode!=='source'){
      t.refreshed=true;document.dispatchEvent(new Event('ft-cc-refresh-v1'));
    }
    const automatic=t.requested==='auto' && t.detected && (t.source==='auto' ||
      (TT || t.kind==='catalog') && t.detected!==t.source);
    const reliable=independent(t)||TT||performance.now()-t.born>800&&t.catalogState!=='loading';
    const warming=independent(t) && !v.paused && !document.hidden && v.readyState>=1 &&
      t.availability==='waiting' && !v.ended && !v.error && !!State.surface(v);
    if(automatic&&t.detected!==t.rejectedSource&&reliable&&!t.directionBusy&&(['ready','language'].includes(t.availability)||warming)&&
       !t.suspended&&performance.now()>=(t.nextDetection||0)){
      t.nextDetection=performance.now()+(TT?250:1600);
      void changeDirection(t,t.detected,true);
    }
    if(!suspended && t.suspended){
      resetTrack(t);t.paired=[];t.blocked='';t.active=-1;t.fallback=false;
    }
    if (!t.observer || !t.anchor?.isConnected) {
      const anchor=TT?$(tiktokCaption,State.root(v)):$(B?'.bpx-player-subtitle-wrap':'.ytp-caption-window-container');
      if (anchor) {
        t.observer?.disconnect(); t.anchor=anchor;
        t.observer=new MutationObserver(()=>tick(t));
        const changes={subtree:true,childList:true,characterData:true};
        if(TT){changes.attributes=true;changes.attributeFilter=['class','hidden','style'];}
        t.observer.observe(anchor,changes);
        if(TT&&anchor.parentElement)t.observer.observe(anchor.parentElement,{childList:true});
      }
    }
    tick(t);
    ui.sync(v);
  }
  function stats() {
    const t=session;
    if (!t) return {active:false};
    const languageError=t.rejectedSource&&t.rejectedSource===t.detected?'video-language-provider':'';
    return {active:true,provider:t.provider,automatic:t.automatic,always:t.always,kind:t.fallback?'line':t.kind,source:t.source,target:targetLanguage(t),targetExplicit:t.target!==undefined,site:t.site,targetRows:t.paired.length,error:t.problem||languageError||(t.retryPaused?'retry-paused':'')||(t.rows.length||t.fallback?'':t.ttError)||'',format:t.format,...t.counts,
            availability:t.availability,discovery:t.catalogState||t.ttAvailability||'',detected:t.detected,display:View.mode,paused:!!t.video?.paused,
            trackVia:t.trackVia||'',trackFailure:t.trackFailure||'',trackPrefetched:t.trackPrefetched||'',pairState:t.pairState,
            trackHeadersMs:t.trackHeadersMs||0,trackNetworkMs:t.trackNetworkMs||0,
            canOpenTranscript:!!transcriptButton(t),canLoadNative:!!canLoadNative(t),retrying:t.retrying,
            trackLocale:t.kind==='catalog'?t.trackInfo:'',machine:t.kind==='catalog'&&t.machine,
            platformRows:t.platform?.count||0,platformAuto:!!t.platform?.asr,checkingPeer:!!t.peerJob,
            visible:t.shown||false,index:t.active,painted:t.painted,busy:t.busy,cache:t.cache.size,visualSync:!!t.visual,
            tiktokCuePending:!!t.tiktokCuePending};
  }
  let claiming=false;
  async function claim() {
    const key=C.locationKey(location.href);
    if (!key || stoppedKey===key || session || claiming || document.hidden) return;
    const media=mediaIdentity();
    let r;claiming=true;
    try {r=await send({op:'claim',kind:'video',key,media});}catch{return;}finally{claiming=false;}
    if (!r?.ok || session || stoppedKey===key || key!==C.locationKey(location.href)) return;
    if(r.media&&r.media!==mediaIdentity()){
      void send({op:'ended',id:r.id}).catch(()=>{});
      return;
    }
    View.display(r.display);
    const direct=['google','microsoft'].includes(r.provider);
    const deadline=r.until===undefined?Infinity:performance.now()+Math.max(0,r.until-Date.now());
    const t=session={id:r.id,key,requested:r.source,source:r.source,target:r.target,site:!!r.site,provider:r.provider,until:r.until,deadline,automatic:!!r.automatic,always:!!r.always,
      direct,fromPlayer:!!r.fromPlayer,paired:[],born:performance.now(),rows:[],nodes:[],kind:'waiting',
      availability:'waiting',suspended:false,absentSince:null,checkAt:0,recent:[],confirmedIndex:-1,
      partialBatch:direct&&!B?{limit:8,healthy:0,single:new Set()}:null,
      retryPaused:r.failures>=3,retrying:r.failures>0&&r.failures<3?r.failures:0,
      sequence:0,seekUntil:0,retryAt:0,busy:false,closed:false,move:0,generation:0,active:-1,lastIndex:-1,next:0,stable:0,seekAt:-1000,cache:new Map(),
      control:new AbortController(),counts:{tracks:0,rows:0,trackMs:0,future:0,lastEnd:0,activations:0,hits:0,platformHits:0,
        retries:0,restored:0,cancelled:0,requests:0,sent:0,chars:0,apiMs:0,maxMs:0,paints:0,futureReady:0,onTime:0,wrapped:0,ignored:0,moved:0,unusable:0,inTokens:0,outTokens:0}};
    const signal=t.control.signal;
    if(!TT && t.direct){
      // 迟到的播放器元数据不必再等两轮定时器。事件只唤醒目录检查，不能提供地址或字幕。
      const wake=()=>{
        if(t.closed || t.suspended || document.hidden || t.catalogWake)return;
        const minimum=t.kind==='catalog' && t.platform?1100:90;
        const delay=Math.max(0,(t.lastCatalogEvent||0)+minimum-performance.now());
        t.catalogWake=setTimeout(()=>{
          t.catalogWake=0;
          if(t.closed || t!==session || document.hidden)return;
          t.lastCatalogEvent=performance.now();
          if(t.catalogRequest){t.wakeAfterCatalog=wake;return;}
          t.catalogAt=0;
          if(t.kind==='catalog')t.recheckUntil=Math.max(t.recheckUntil,t.lastCatalogEvent+120);
          update(t);
        },delay);
      };
      for(const ev of ['loadedmetadata','loadeddata','playing'])
        document.addEventListener(ev,e=>{if(e.target===pick())wake();},{capture:true,signal});
      for(const ev of B?['ft-catalog-ready-v1']:['yt-player-updated','yt-navigate-finish'])
        document.addEventListener(ev,wake,{signal});
    }
    if(!TT)document.addEventListener('ft-cc-track-v1',async e=>{
      const order=e.detail,v=t.video,src=v?.currentSrc,load=t.nativeLoad,generation=t.generation;
      const valid=()=>!t.closed && t===session && t.kind!=='catalog' && t.nativeLoad===load &&
        C.locationKey(location.href)===key && (!v || v===pick() && v.currentSrc===src) &&
        (B || generation===t.generation && !State.interruption(v));
      if(!Number.isSafeInteger(order) || order<=0 || !valid())return;
      try {
        const reply=await send({op:'video-response',id:t.id,order});
        if(!valid() || !reply?.ok || typeof reply.raw!=='string' || reply.raw.length>2400000 ||
           order<=(t.responseOrder||0))return;
        t.responseOrder=order;
        const {rows,speech}=Timing.track(FTCaptionData.parse(reply.raw,B));
        if(load){load.accept(reply.url,{rows,speech});return;}
        if (rows.length && (t.direct || rows.slice(0,10).some(c=>C.matchesSource(c.text,t.source)))){
          use(t,'file',rows,[],speech);
          tick(t);
        }
        else if (rows.length) resetTrack(t);
      } catch {}
    },{signal});
    window.addEventListener('pagehide',()=>clear(t),{once:true,signal});
    document.addEventListener('visibilitychange',()=>{
      if(document.hidden){
        if(t.visual){t.visual.cue=null;draw(t);}
        cancelPeer(t);tick(t);
      }
      else update(t);
    },{signal});
    if(!TT)document.dispatchEvent(new Event('ft-cc-read-v1'));
    if(TT){
      let frame=0;
      const wake=event=>{
        TT.invalidate();
        if(event.type==='scroll' && t.key==='t/feed' && t.video){
          const top=TT.cardOf(t.video)?.getBoundingClientRect().top;
          if(Number.isFinite(top) && Math.abs(top-t.ttCardTop)>1){
            // The scroll can enter a different card before the next animation
            // callback rebinds the player. Clear the outgoing layer now.
            t.ttCardTop=top;t.ttScrollUntil=performance.now()+70;draw(t);
          }
        }
        if(!frame)frame=requestAnimationFrame(()=>{frame=0;if(!t.closed)update(t);});
      };
      for(const ev of ['scroll','playing','loadedmetadata','emptied','loadeddata'])
        document.addEventListener(ev,wake,{signal,capture:true,passive:true});
    }
    t.timer=setInterval(()=>update(t),TT?120:260);update(t);
  }
  chrome.runtime.onMessage.addListener((m,s,reply)=>{
    if(m.op==='account-ended'&&s.id===chrome.runtime.id){
      if(session)clear(session);
      return;
    }
    if (s.id!==chrome.runtime.id) return;
    if(m.op==='popup-media')reply({media:mediaIdentity()});
    else if(m.op==='activate'){
      if(m.key&&m.key!==C.locationKey(location.href)||m.media&&m.media!==mediaIdentity())
        return reply({ok:false,error:'page-changed'});
      stoppedKey='';reply({ok:true});void claim();
    }
    else if (m.op==='clear') {if(session?.id===m.id) clear(session,false);reply({ok:true});}
    else if(m.op==='visual-mode'){
      const t=session;
      if(!TT||!t||t.id!==m.id||t.closed||!t.direct||t.site||typeof m.enabled!=='boolean'||
         m.enabled&&(!['auto','en'].includes(t.source)||!t.video||document.hidden||typeof m.token!=='string'||!sameTikTok(t,t.video))){reply({ok:false});return;}
      const started=performance.now();
      t.visual=m.enabled?{token:m.token,heartbeat:0,started,next:started+150}:null;
      t.nativeCueProof=null;
      if(t.visual)cancelPeer(t);
      View.move(false);draw(t);View.remove(t);t.next=0;update(t);reply({ok:true});
    }
    else if(m.op==='visual-lost'&&session?.id===m.id){loseVisual(session,m.token);reply({ok:true});}
    else if(m.op==='popup-video-display'||m.op==='popup-video-pause'){
      if(!session||session.id!==m.id){reply({ok:false,error:'off'});return;}
      const op=m.op==='popup-video-pause'?'video-quick-stop':'video-display';
      command({op,key:session.key,display:m.display}).then(reply,()=>reply({ok:false,error:'off'}));
      return true;
    }
    else if(m.op==='video-shortcut'){
      if(m.deadline!==undefined&&Date.now()>=m.deadline){reply({ok:false,error:'timeout'});return;}
      ui.sync(pick());
      ui.shortcut(m.key,m.enabled).then(reply,()=>reply({ok:false,error:'off'}));
      return true;
    }
    else if(m.op==='video-valid'){
      const t=session,v=t?.video;
      reply({ok:!!v&&t.id===m.id&&t.batch?.seq===m.seq&&!t.batch.cancelled&&!document.hidden&&
        (t.direct||t.batch.move===t.move&&t.batch.scope===t.generation&&C.locationKey(location.href)===t.key&&
          (!TT||sameTikTok(t,v)&&TT.pick()===v))&&
        View.mode!=='source'&&!t.suspended&&!v.ended&&!v.seeking&&
        (!v.paused||!t.automatic&&!t.fromPlayer&&!t.retrying)});
    }
    else if (m.op==='stats') reply(stats());
  });
  // 首次加载、站内切片、从后台返回时均要重新向后台验证授权，不沿用旧文档的译文。
  let retry,monitor,priorKey='';
  function refreshUI() {
    if (!chrome.runtime?.id) {
      clearInterval(monitor);clearTimeout(retry);
      if(session)clear(session,false);
      ui.dispose();return;
    }
    if(document.hidden)return;
    const key=C.locationKey(location.href);
    if(key!==priorKey){priorKey=key;changed();}
    if(!session)ui.sync(key?pick():null);
  }
  function startMonitor(){
    if(!monitor)monitor=setInterval(refreshUI,760);
    refreshUI();
  }
  View.watch(()=>{
    const t=session;
    if(!t || t.closed)return;
    if(t.catalogTrack && View.mode!=='source')joinPeer(t,t.video,t.catalogTrack);
    tick(t);
  });
  document.addEventListener('fullscreenchange',()=>{if(session)update(session);else refreshUI();});
  window.addEventListener('pagehide',()=>{
    clearTimeout(retry);clearInterval(monitor);monitor=null;ui.detach();
  });
  window.addEventListener('pageshow',startMonitor);
  function changed() {
    if(stoppedKey!==C.locationKey(location.href))stoppedKey='';
    if(session && C.locationKey(location.href)!==session.key)clear(session);
    if(session||document.hidden||!C.locationKey(location.href))return;
    clearTimeout(retry);
    retry=setTimeout(()=>{if(!session)void claim();},TT?330:30);
  }
  document.addEventListener('visibilitychange',changed);
  document.addEventListener('yt-navigate-finish',changed);
  document.addEventListener('loadedmetadata',changed,true);
  document.addEventListener('play',changed,true);
  window.addEventListener('pageshow',changed);
  window.addEventListener('popstate',changed);
  startMonitor();void claim();
})();
