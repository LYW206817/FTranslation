/* Only visual preferences are persistent. Cues and current video identity never enter this store. */
(() => {
  'use strict';
  const TT=!!globalThis.FTTikTok, KEY='ftCaptionStyle';
  const palette=Object.freeze({white:'#ffffff',mint:'#92f5d1',yellow:'#ffe382',blue:'#9ed8ff',peach:'#ffb8a4'});
  const defaults=Object.freeze({sourceSize:95,targetSize:110,sourceColor:'white',targetColor:'mint',
    opacity:75,position:14,horizontal:50,reverse:false,outline:true,desktopHint:true});
  const clamp=(val,min,max,fallback)=>Number.isFinite(val)?Math.max(min,Math.min(max,Math.round(val))):fallback;
  function clean(raw) {
    const color=(key)=>Object.hasOwn(palette,raw?.[key])?raw[key]:defaults[key];
    return {
      sourceSize:clamp(raw?.sourceSize,70,170,defaults.sourceSize),
      targetSize:clamp(raw?.targetSize,70,170,defaults.targetSize),
      sourceColor:color('sourceColor'),targetColor:color('targetColor'),
      opacity:clamp(raw?.opacity,0,100,defaults.opacity),
      position:clamp(raw?.position,5,85,defaults.position),
      horizontal:clamp(raw?.horizontal,5,95,defaults.horizontal),
      reverse:raw?.reverse===true,outline:raw?.outline!==false,desktopHint:raw?.desktopHint!==false
    };
  }
  let prefs=defaults,mode='dual',moving=false,revision=0,gutter=0;
  function inset(width){if(gutter!==width){gutter=width;notify();}}
  const listeners=new Set();
  const notify=()=>{for(const fn of listeners)fn();};
  chrome.storage.local.get(KEY).then(values=>{
    if(!revision){prefs=clean(values[KEY]);notify();}
  }).catch(()=>{});
  chrome.storage.onChanged.addListener((changes,area)=>{
    if(area!=='local'||!changes[KEY])return;
    const candidate=clean(changes[KEY].newValue);
    if(JSON.stringify(candidate)!==JSON.stringify(prefs)){prefs=candidate;revision++;notify();}
  });
  function set(values,save=true){
    revision++;prefs=clean({...prefs,...values});notify();
    if(save)void chrome.storage.local.set({[KEY]:prefs}).catch(()=>{});
  }
  function reset(){
    const {desktopHint}=prefs;
    revision++;prefs={...defaults,desktopHint};moving=false;notify();
    if(desktopHint===defaults.desktopHint)void chrome.storage.local.remove(KEY).catch(()=>{});
    else void chrome.storage.local.set({[KEY]:{desktopHint}}).catch(()=>{});
  }
  function watch(fn){listeners.add(fn);return ()=>listeners.delete(fn);}
  function display(value){if(['dual','source','target'].includes(value)){mode=value;notify();}}
  function move(value){moving=value;notify();}
  function remove(t){
    t.disposeView?.();t.disposeView=null;
    t.caption?.remove();t.caption=null;t.text=null;t.shown=false;t.painted=-1;
  }
  function mount(t) {
    const target=FTCaptionState.surface(t.video);
    if(!target){remove(t);return false;}
    if(t.caption?.parentElement===target)return true;
    remove(t);
    const host=document.createElement('div');
    host.setAttribute('data-ft-bilingual','');host.setAttribute('aria-hidden','true');
    host.style.cssText='position:absolute!important;left:4%!important;right:4%!important;pointer-events:none!important;z-index:2147483600!important;text-align:center!important;display:none;line-height:0';
    const shadow=host.attachShadow({mode:'open'});
    const css=document.createElement('style');
    css.textContent=`
      :host{all:initial}
      .box{display:inline-flex;flex-direction:column;align-items:center;vertical-align:bottom;
        gap:.12em;padding:.34em .7em .4em;border-radius:.33em;max-width:100%;box-sizing:border-box;
        font:500 18px/1.32 "Segoe UI Variable","Microsoft YaHei UI",system-ui,sans-serif;
        white-space:pre-line;overflow-wrap:anywhere;text-align:center;letter-spacing:.005em}
      .out{font-weight:660}
      /* Reserve the second line while waiting. Keep the original at the same baseline. */
      .box.reserve::after{content:"";height:var(--line-height);display:block}
      [hidden]{display:none!important}
      .box.moving{pointer-events:auto;touch-action:none;cursor:move;user-select:none;outline:2px dashed #78edcc;outline-offset:4px}
    `;
    const box=document.createElement('div');box.className='box';
    const src=document.createElement('div'),out=document.createElement('div');src.className='src';out.className='out';
    for(const el of [src,out])el.dir='auto';
    box.append(src,out);shadow.append(css,box);
    // Only suppress this player's own paint, and only while our replacement is on screen.
    const hide=document.createElement('style');
    const scope=':has(> [data-ft-bilingual][data-show])';
    const surfaceScope=(TT?':is([data-e2e="feed-video"],[data-e2e="browse-video"],[data-e2e="anchoring-player-column"],#tiktok-webapp-mobile-player-container,:fullscreen)':
      ':is(#movie_player,#bilibili-player,.bpx-player-video-area,:fullscreen)')+scope;
    hide.textContent=surfaceScope+
      ' :is(.bpx-player-subtitle-wrap,.ytp-caption-window-container,[class*="DivVideoClosedCaption"],#immersive-translate-caption-window){visibility:hidden!important}'+
      (TT?surfaceScope+' [data-e2e="video-closed-caption"]{visibility:hidden!important;opacity:0!important}':'')+
      surfaceScope+' video::cue{color:transparent!important;background:transparent!important;text-shadow:none!important}';
    host.append(hide);target.append(host);
    t.caption=host;t.text={src,out};
    function layout(){
      const w=Math.max(1,target.clientWidth-gutter),h=target.clientHeight;
      const frame=TT?t.video.getBoundingClientRect():null,surface=TT?target.getBoundingClientRect():null;
      // TikTok may center a portrait video in a wide player. Keep the entire
      // subtitle within the video rectangle even when the player is wider.
      const left=TT?Math.max(0,frame.left-surface.left):0;
      const right=TT?Math.max(left+1,Math.min(w,frame.right-surface.left)):w;
      const top=TT?Math.max(0,frame.top-surface.top):0;
      const bottom=TT?Math.max(top+1,Math.min(h,frame.bottom-surface.top)):h;
      const width=right-left,height=bottom-top;
      const base=TT?Math.max(13,Math.min(24,w/30,h/28)):Math.max(14,Math.min(36,w/44,h/21));
      box.style.fontSize=base+'px';
      box.style.maxWidth=Math.max(1,width*.92)+'px';
      const half=Math.min(width/2,box.offsetWidth/2+6);
      const x=Math.max(half,Math.min(width-half,width*prefs.horizontal/100));
      host.style.setProperty('left',left+'px','important');
      host.style.setProperty('right',(target.clientWidth-right)+'px','important');
      box.style.transform='translateX('+(x-width/2)+'px)';
      const gap=height*prefs.position/100;
      host.style.bottom=(h-bottom+Math.max(3,Math.min(gap,height-box.offsetHeight-8)))+'px';
      return {width,height,x,y:parseFloat(host.style.bottom)-(h-bottom)};
    }
    let drag;
    function cancelDrag(){
      if(!drag)return;
      // Keep capture until pointerup so the cancelled gesture cannot also click the player.
      const {original}=drag;drag=null;
      set(original,false);
    }
    function apply(){
      if(!moving&&drag)cancelDrag();
      src.style.fontSize=prefs.sourceSize+'%';out.style.fontSize=prefs.targetSize+'%';
      src.style.color=palette[prefs.sourceColor];out.style.color=palette[prefs.targetColor];
      box.style.backgroundColor='rgba(7,13,18,'+(prefs.opacity/100)+')';
      box.style.flexDirection=prefs.reverse?'column-reverse':'column';
      box.style.textShadow=prefs.outline?'0 1px 2px #000,0 0 4px #000b':'none';
      box.classList.toggle('moving',moving);
      src.hidden=mode==='target'&&!!out.textContent;
      out.hidden=mode==='source'||!out.textContent;
      box.style.setProperty('--line-height',(prefs.targetSize*1.32/100)+'em');
      box.classList.toggle('reserve',t.direct&&mode==='dual'&&!out.textContent);
      layout();
    }
    const unwatch=watch(apply);
    const observer=new ResizeObserver(layout);
    observer.observe(target);observer.observe(t.video);observer.observe(box);apply();
    box.addEventListener('pointerdown',e=>{
      if(!moving||!e.isTrusted||e.button!==0)return;
      e.stopPropagation();e.preventDefault();
      box.setPointerCapture(e.pointerId);
      drag={id:e.pointerId,original:{position:prefs.position,horizontal:prefs.horizontal},
        startX:e.clientX,startY:e.clientY,...layout()};
    });
    box.addEventListener('pointermove',e=>{
      if(!drag||drag.id!==e.pointerId||!e.isTrusted)return;
      e.stopPropagation();
      set({position:100*(drag.y+drag.startY-e.clientY)/drag.height,
        horizontal:100*(drag.x+e.clientX-drag.startX)/drag.width},false);
    });
    const finish=e=>{
      e.stopPropagation();
      if(!drag||drag.id!==e.pointerId)return;
      drag=null;set({});move(false);
    };
    box.addEventListener('pointerup',finish);
    box.addEventListener('pointercancel',()=>move(false));
    box.addEventListener('lostpointercapture',()=>{if(drag)move(false);});
    box.addEventListener('click',e=>e.stopPropagation());
    t.disposeView=()=>{observer.disconnect();unwatch();cancelDrag();};
    return true;
  }
  function draw(t,line,translation,index=-1,showOriginal=false) {
    if(!t.caption||!t.text)return;
    // Until the translation arrives the native caption remains visible. TikTok may only expose a file.
    if(!line || !translation && !TT && mode!=='source' && !showOriginal){
      if(t.shown){
        t.caption.removeAttribute('data-show');t.caption.style.display='none';
        t.text.src.textContent='';t.text.out.textContent='';
      }
      t.shown=false;t.painted=-1;
      return;
    }
    const output=translation||'';
    if(t.shown&&t.painted===index&&t.text.src.textContent===line&&t.text.out.textContent===output)return;
    if(t.text.src.textContent!==line)t.text.src.textContent=line;
    if(t.text.out.textContent!==output)t.text.out.textContent=output;
    t.text.src.hidden=mode==='target'&&!!output;
    t.text.out.hidden=mode==='source'||!output;
    t.text.src.parentElement.classList.toggle('reserve',t.direct&&mode==='dual'&&!output);
    if(!t.shown){
      t.caption.style.display='block';t.caption.setAttribute('data-show','');
    }
    t.shown=true;t.painted=index;t.counts.paints++;
  }
  globalThis.FTCaptionView=Object.freeze({mount,remove,draw,set,reset,watch,move,display,palette,inset,
    get prefs(){return prefs;},get mode(){return mode;},get moving(){return moving;}});
})();
