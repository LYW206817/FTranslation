/* Isolated world. One opt-in video, scoped to the current document. */
(() => {
  'use strict';
  const C=FTCore, send=m=>chrome.runtime.sendMessage(m);
  const $=(s,root=document)=>root?.querySelector(s);
  const all=(s,root=document)=>[...root.querySelectorAll(s)];
  const B=location.hostname==='www.bilibili.com';
  const TT=location.hostname==='www.tiktok.com'?globalThis.FTTikTok:null;
  const select=B?'#bilibili-player video':'#movie_player video';
  const selector=B?'.bili-subtitle-x-subtitle-panel-major-group .bili-subtitle-x-subtitle-panel-text':'.ytp-caption-segment';
  let session=null;
  function clear(t,notify=true) {
    if (!t || t.closed) return;
    t.closed=true;
    if (!TT) document.dispatchEvent(new Event('ft-cc-release-v1'));
    t.trackRequest?.abort();t.paired=[];t.mediaSrc='';
    t.control.abort();
    if(t.video && t.frame) t.video.cancelVideoFrameCallback?.(t.frame);
    t.listeners?.abort();
    clearInterval(t.timer);
    t.observer?.disconnect();
    t.caption?.remove(); t.hide?.remove();
    t.cache.clear(); t.rows=[];t.nodes=[];t.native='';t.latest='';t.text=null;
    if (session===t) session=null;
    if (notify) send({op:'ended',id:t.id}).catch(()=>{});
  }
  function resetTrack(t) {
    t.generation++;t.rows=[];t.nodes=[];t.cache.clear();
    t.kind='waiting';t.lastIndex=-1;t.next=0;t.latest='';t.stable=0;
    t.counts.rows=0;t.counts.future=0;t.counts.lastEnd=0;
    draw(t);
  }
  function use(t,kind,rows,nodes=[]) {
    if (!rows.length || rows.length>15000) return;
    if (kind==='file' && rows.length===1 && rows[0].start===0 && rows[0].end<=5) {
      resetTrack(t);t.kind='short';return;
    }
    const same=t.kind===kind && rows.length>=t.rows.length && t.rows.every((r,i)=>
      rows[i].start===r.start && rows[i].end===r.end && rows[i].text===r.text);
    if (same && rows.length===t.rows.length) { t.nodes=nodes;return; }
    if (!same) resetTrack(t);
    t.rows=rows;t.nodes=nodes;t.kind=kind;
    t.counts.tracks++; t.counts.trackMs=Math.round(performance.now()-t.born);
    t.counts.rows=rows.length;
    t.counts.future=rows.filter(r=>r.start>(t.video?.currentTime||0)+5).length;
    t.counts.lastEnd=Math.round(rows.at(-1).end);
  }
  function controls(t) {
    // Only after a popup action. The official panel is optional and may use a different language.
    if (t.automatic || B || performance.now()-t.born>26000 || t.kind==='file' || t.kind==='native') return;
    if ($('transcript-segment-view-model') || $('ytd-transcript-segment-renderer')) return;
    const open=all('ytd-video-description-transcript-section-renderer button').find(el=>el.offsetWidth);
    if (open && !t.opened) { t.opened=true;open.click();return; }
    const expand=$('ytd-watch-metadata #expand, #description-inline-expander #expand');
    if (expand?.offsetWidth && !t.expanded) { t.expanded=true;expand.click(); }
  }
  function loadRows(t) {
    const v=t.video;
    if (TT) {
      if (!v || t.trackRequest) return;
      const request=t.trackRequest=new AbortController();
      t.mediaSrc=v.currentSrc;
      TT.read(v,t.source,t.site,request.signal).then(data=>{
        if (t.closed || t.trackRequest!==request) return;
        if (data.error) {t.problem=data.error;return;}
        if (TT.pick()!==v || t.mediaSrc!==v.currentSrc) {clear(t);return;}
        t.paired=data.paired;
        use(t,t.site?'pair':'vtt',data.rows);
        tick(t);
      }).catch(()=>{if(!t.closed&&t.trackRequest===request)t.problem='no-track';});
      return;
    }
    if (!v || t.kind==='file') return;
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
    if (!nodes.length) { if (t.kind==='panel') resetTrack(t); controls(t);return; }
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
  function style(t) {
    const target=TT?TT.cardOf(t.video):$(B?'#bilibili-player .bpx-player-video-area':'#movie_player');
    if (!target) return false;
    if (t.caption?.parentElement===target) return true;
    t.caption?.remove(); t.hide?.remove();
    const host=document.createElement('div');
    host.setAttribute('data-ft-bilingual','');host.setAttribute('aria-hidden','true');
    host.style.cssText='position:absolute!important;bottom:12%!important;left:5%!important;right:5%!important;pointer-events:none!important;z-index:2147483600!important;text-align:center!important;display:none';
    if(TT){host.style.bottom='22%';host.style.right='12%';}
    const shadow=host.attachShadow({mode:'open'});
    const css=document.createElement('style');
    css.textContent=':host{all:initial} .box{display:inline-block;max-width:100%;border-radius:8px;background:rgba(11,16,25,.86);padding:.32em .8em .42em;font:500 clamp(15px,1.65vw,28px)/1.34 system-ui,"Microsoft YaHei",sans-serif;white-space:normal;overflow-wrap:anywhere;text-align:center;color:#fff;text-shadow:0 1px 2px #000}.out{font-weight:650;color:#a8f3dc;font-size:1.04em;margin-top:.15em}.src{font-size:.88em}';
    if(TT)css.textContent+='.box{font-size:clamp(13px,1.15vw,18px);line-height:1.26;padding:.35em .55em}';
    const box=document.createElement('div');box.className='box';
    const src=document.createElement('div'),out=document.createElement('div');src.className='src';out.className='out';
    box.append(src,out);shadow.append(css,box);target.append(host);
    const hide=document.createElement('style');
    hide.textContent=(B?'#bilibili-player .bpx-player-video-area':'#movie_player')+':has(> [data-ft-bilingual][data-show]) :is(.bpx-player-subtitle-wrap,.ytp-caption-window-container,#immersive-translate-caption-window){visibility:hidden!important;}';
    if(TT)hide.textContent=':is([data-e2e="feed-video"],[data-e2e="browse-video"],#tiktok-webapp-mobile-player-container):has(> [data-ft-bilingual][data-show]) :is([class*="DivVideoClosedCaption"],#immersive-translate-caption-window){visibility:hidden!important}';
    host.append(hide);
    t.caption=host;t.hide=hide;t.text={src,out};t.shown=false;t.painted=-1;
    return true;
  }
  function draw(t,line,translation,index=-1) {
    if (!t.caption || !t.text) return;
    if (!line || !translation) {
      if (t.shown) {
        t.caption.removeAttribute('data-show');t.caption.style.display='none';
        t.text.src.textContent='';t.text.out.textContent='';
      }
      t.shown=false;t.painted=-1;
      return;
    }
    if (t.shown && t.painted===index && t.text.src.textContent===line && t.text.out.textContent===translation) return;
    t.text.src.textContent=line;t.text.out.textContent=translation;
    t.caption.style.display='block';t.caption.setAttribute('data-show','');
    t.shown=true;t.painted=index;t.counts.paints++;
  }
  const similar=(a,b)=>{
    a=C.key(a);b=C.key(b);
    return !!a && !!b && (a===b || (Math.min(a.length,b.length)>=2 && (a.includes(b)||b.includes(a))));
  };
  function position(t,now,txt) {
    const rows=t.rows;
    if (TT || t.kind==='native') return C.find(rows,now);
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
      if (!txt) return -1;
      const idx=C.find(rows,now);
      // Require confirmation against the active player. No billing from a page message alone.
      if (idx>=0 && similar(txt,rows[idx].text)) return idx;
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
  function cache(t,text,value) {
    t.cache.delete(text);t.cache.set(text,value);
    if (t.cache.size>(t.direct?128:24)) t.cache.delete(t.cache.keys().next().value);
  }
  async function request(t,lines,index) {
    const scope=t.generation,move=t.move;
    const issued=t.video.currentTime;
    const considered=index<0?[]:t.rows.slice(index,index+(t.direct?48:8));
    if(t.direct&&index>0&&t.rows.length<=24&&t.rows.at(-1)?.end<=150)considered.push(...t.rows.slice(0,index));
    const positions=lines.map(text=>considered.find(r=>r.text===text));
    t.busy=true;
    try {
      const r=await send({op:'translate',id:t.id,lines});
      if (t.closed) return;
      if (r?.error==='busy') { t.next=performance.now()+Math.max(140,r.wait||0);return; }
      if(r?.error==='off'){clear(t);return;}
      if (!r?.ok) { t.problem=r?.error||'unknown';t.format=r?.format;return; }
      const n=t.counts;
      n.requests++;n.sent+=lines.length;n.chars+=r.chars;n.inTokens+=r.inTokens;n.outTokens+=r.outTokens;
      n.apiMs+=r.ms;n.maxMs=Math.max(n.maxMs,r.ms);n.wrapped+=r.wrapped?1:0;
      if (scope!==t.generation) {n.ignored++;return;}
      if (move!==t.move) n.moved++;
      const now=t.video?.currentTime;
      lines.forEach((s,i)=>{
        const value=r.out[i],ready=Number.isFinite(now)?now:Infinity;
        if (C.language(value)===t.source || !C.key(value) || C.key(s)===C.key(value)) {
          cache(t,s,{text:'',ready});n.unusable++;return;
        }
        cache(t,s,{text:value,ready,at:positions[i]?.start,move});
        if (move===t.move && positions[i]?.start>Math.max(ready,issued)) n.futureReady++;
      });
      // Recompute the active cue from the current media clock. A response never paints directly.
    } catch {if (!t.closed) t.problem='unknown';}
    finally {t.busy=false;if(!t.closed)tick(t);}
  }
  function tick(t) {
    const v=t.video;
    if (t.closed || !v || !v.isConnected || t!==session) return;
    if (C.locationKey(location.href)!==t.key) {clear(t);return;}
    if (TT && t.mediaSrc && (!TT.same(v,t.key.slice(2),t.mediaSrc)||TT.pick()!==v)) {clear(t);return;}
    if (v.seeking || v.ended || v.readyState<2 || (!B && $('#movie_player.ad-showing'))) { draw(t);return; }
    const clock=performance.now(),now=v.currentTime;
    const disabled=TT?false:B?!!$('.bpx-player-ctrl-subtitle-close-switch.bpx-state-active'):
                      $('.ytp-subtitles-button')?.getAttribute('aria-pressed')==='false';
    if (disabled) {t.latest='';t.active=-1;t.fallback=false;draw(t);return;}
    const txt=TT?'':C.clean(all(selector).map(e=>e.textContent).join(' '));
    if (t.blocked && txt!==t.blocked) t.blocked='';
    if (txt!==t.latest) {t.latest=txt;t.stable=clock;}
    const idx=position(t,now,txt);
    const direct=idx<0 && t.kind!=='short' && clock-t.born>2600 && clock-t.stable>(t.rows.length?550:175) &&
                 clock-(t.landAt??t.seekAt)>450 && !t.blocked && txt && C.isLine(txt) && C.language(txt)===t.source;
    const text=idx>=0 ? t.rows[idx].text : direct?txt:'';
    t.active=idx;t.fallback=!!direct;
    if(t.site){
      const other=C.find(t.paired,now);
      if (idx!==t.lastIndex && idx>=0) t.counts.activations++;
      t.lastIndex=idx;
      draw(t,text,t.paired[other]?.text,idx);
      return;
    }
    const result=text?t.cache.get(text):null;
    draw(t,text,result?.text,idx);
    if (idx!==t.lastIndex) {
      t.lastIndex=idx;
      if (idx>=0) {
        t.counts.activations++;
        if (result?.text) {
          t.counts.hits++;
          if (result.move===t.move && result.at===t.rows[idx].start && result.ready<result.at) t.counts.onTime++;
        }
      }
    }
    if (!text || t.problem || t.busy || clock<t.next || clock-t.seekAt<200 || document.hidden) return;
    if(v.paused && (result||t.automatic))return;
    if(t.direct){
      // 来自文件的轨道仍须由当前播放器原文确认；预取只改变请求顺序，不直接改变屏幕内容。
      const lines=idx>=0?C.directBatch(t.rows,idx,now,v.playbackRate,t.source,s=>t.cache.has(s)):result?[]:[text];
      t.next=clock+240;
      if(lines.length)void request(t,lines,idx);
      return;
    }
    if (idx>=0 && result && t.rows.slice(idx+1,idx+3).every(r=>t.cache.has(r.text))) return;
    const lines=idx>=0 ? C.batch(t.rows,idx,now,v.playbackRate,t.source,s=>t.cache.has(s),B?2:4):result?[]:[text];
    if (lines.length) {t.next=clock+180;void request(t,lines,idx);}
    else t.next=clock+300;
  }
  function bind(t,v) {
    if (t.video && t.frame) t.video.cancelVideoFrameCallback?.(t.frame);
    t.listeners?.abort();t.observer?.disconnect();
    if (t.video) {draw(t);t.move++;}
    t.video=v;
    const listeners=new AbortController();t.listeners=listeners;
    const listen=(e,f)=>v.addEventListener(e,f,{signal:listeners.signal});
    const run=()=>tick(t);
    listen('seeking',()=>{
      t.blocked=t.latest||t.blocked||'';t.latest='';t.seekAt=performance.now();t.landAt=Infinity;
      t.move++;t.active=-1;t.lastIndex=-1;t.next=0;draw(t);
    });
    listen('seeked',()=>{t.landAt=performance.now();t.stable=t.landAt;});
    for (const e of ['seeked','timeupdate','pause','play','ratechange','loadeddata','ended']) listen(e,run);
    const frame=()=>{if(!t.closed && t.video===v){run();t.frame=v.requestVideoFrameCallback(frame);}};
    if (v.requestVideoFrameCallback) t.frame=v.requestVideoFrameCallback(frame);
    if (v.textTracks) v.textTracks.addEventListener('change',()=>{loadRows(t);run();},{signal:listeners.signal});
  }
  function update(t) {
    if (t.closed) return;
    if (!chrome.runtime?.id || C.locationKey(location.href)!==t.key || Date.now()>=t.until || performance.now()-t.born>30*60000) {clear(t);return;}
    const v=TT?TT.pick():$(select);
    if (TT && t.video && (t.video!==v || t.mediaSrc && t.mediaSrc!==v?.currentSrc)) {clear(t);return;}
    if (!v) {draw(t);return;}
    if (v!==t.video) bind(t,v);
    style(t);
    loadRows(t);
    if (!TT && (!t.observer || !t.anchor?.isConnected)) {
      const anchor=$(B?'.bpx-player-subtitle-wrap':'.ytp-caption-window-container');
      if (anchor) {
        t.observer?.disconnect(); t.anchor=anchor;
        t.observer=new MutationObserver(()=>tick(t));
        t.observer.observe(anchor,{subtree:true,childList:true,characterData:true});
      }
    }
    tick(t);
  }
  function stats() {
    const t=session;
    if (!t) return {active:false};
    return {active:true,provider:t.provider,automatic:t.automatic,kind:t.fallback?'line':t.kind,source:t.source,site:t.site,targetRows:t.paired.length,error:t.problem||'',format:t.format,...t.counts,
            visible:t.shown||false,index:t.active,painted:t.painted,busy:t.busy,cache:t.cache.size};
  }
  let claiming=false;
  async function claim() {
    const key=C.locationKey(location.href);
    if (!key || session || claiming || document.hidden) return;
    let r;claiming=true;
    try {r=await send({op:'claim',kind:'video'});}catch{return;}finally{claiming=false;}
    if (!r?.ok || session || key!==C.locationKey(location.href)) return;
    const t=session={id:r.id,key,source:r.source,site:!!r.site,provider:r.provider,until:r.until,automatic:!!r.automatic,
      direct:['google','microsoft'].includes(r.provider),paired:[],born:performance.now(),rows:[],nodes:[],kind:'waiting',
      busy:false,closed:false,move:0,generation:0,active:-1,lastIndex:-1,next:0,stable:0,seekAt:-1000,cache:new Map(),
      control:new AbortController(),counts:{tracks:0,rows:0,trackMs:0,future:0,lastEnd:0,activations:0,hits:0,
        requests:0,sent:0,chars:0,apiMs:0,maxMs:0,paints:0,futureReady:0,onTime:0,wrapped:0,ignored:0,moved:0,unusable:0,inTokens:0,outTokens:0}};
    const signal=t.control.signal;
    if(!TT)document.addEventListener('ft-cc-track-v1',e=>{
      if (t.closed || typeof e.detail!=='string' || e.detail.length>2400000 || C.locationKey(location.href)!==key) return;
      try {
        const rows=C.normalize(JSON.parse(e.detail));
        if (rows.length && rows.slice(0,10).some(c=>C.language(c.text)===t.source)) use(t,'file',rows);
        else if (rows.length) resetTrack(t);
      } catch {}
    },{signal});
    window.addEventListener('pagehide',()=>clear(t),{once:true,signal});
    document.addEventListener('visibilitychange',()=>tick(t),{signal});
    if(!TT)document.dispatchEvent(new Event('ft-cc-read-v1'));
    if(TT)document.addEventListener('scroll',()=>{if(t.video&&TT.pick()!==t.video)clear(t);},{signal,capture:true,passive:true});
    t.timer=setInterval(()=>update(t),260);update(t);
  }
  chrome.runtime.onMessage.addListener((m,s,reply)=>{
    if (s.id!==chrome.runtime.id) return;
    if (m.op==='activate') {reply({ok:true});void claim();}
    else if (m.op==='clear') {if(session?.id===m.id) clear(session,false);reply({ok:true});}
    else if (m.op==='stats') reply(stats());
  });
  // 首次加载、站内切片、从后台返回时均要重新向后台验证授权，不沿用旧文档的译文。
  let retry;
  function changed() {
    if(session && C.locationKey(location.href)!==session.key)clear(session);
    if(session||document.hidden||!C.locationKey(location.href))return;
    clearTimeout(retry);
    retry=setTimeout(()=>{if(!session)void claim();},330);
  }
  document.addEventListener('visibilitychange',changed);
  document.addEventListener('yt-navigate-finish',changed);
  document.addEventListener('loadedmetadata',changed,true);
  document.addEventListener('play',changed,true);
  window.addEventListener('pageshow',changed);
  window.addEventListener('popstate',changed);
  void claim();
})();
