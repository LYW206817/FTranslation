/* Only visual preferences are persistent. Cues and current video identity never enter this store. */
(() => {
  'use strict';
  const TT=!!globalThis.FTTikTok, KEY='ftCaptionStyle';
  const palette=Object.freeze({white:'#ffffff',mint:'#92f5d1',yellow:'#ffe382',blue:'#9ed8ff',peach:'#ffb8a4'});
  const defaults=Object.freeze({sourceSize:90,targetSize:115,sourceColor:'white',targetColor:'white',
    opacity:55,position:14,horizontal:50,reverse:false,outline:true,desktopHint:true});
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
  let prefs=defaults,mode='dual',moving=false,revision=0;
  let panel=null,relayout;
  function inset(next){
    if(next===panel||next&&panel&&next.left===panel.left&&next.right===panel.right&&
       next.top===panel.top&&next.bottom===panel.bottom)return;
    panel=next;
    relayout?.();
  }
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
    if(save&&chrome.runtime?.id)void chrome.storage?.local?.set({[KEY]:prefs}).catch(()=>{});
  }
  function reset(){
    const {desktopHint}=prefs;
    revision++;prefs={...defaults,desktopHint};moving=false;notify();
    const storage=chrome.storage?.local;
    if(!chrome.runtime?.id||!storage)return;
    if(desktopHint===defaults.desktopHint)void storage.remove(KEY).catch(()=>{});
    else void storage.set({[KEY]:{desktopHint}}).catch(()=>{});
  }
  function watch(fn){listeners.add(fn);return ()=>listeners.delete(fn);}
  function display(value){if(['dual','source','target'].includes(value)){mode=value;notify();}}
  function move(value){moving=value;notify();}
  function remove(t){
    t.disposeView?.();t.disposeView=null;
    t.caption?.remove();t.caption=null;t.text=null;t.shown=false;t.painted=-1;
  }
  // 预览和画面共用排版。只写入视觉属性，示例文字和播放内容各自在原有节点中更新。
  const captionCSS=`
    .box{display:inline-flex;position:relative;flex-direction:column;align-items:center;vertical-align:bottom;
      max-width:100%;box-sizing:border-box;padding:.42em .92em .48em;gap:.16em;border-radius:.62em;
      font:400 18px/1.3 "Segoe UI Variable Text","Segoe UI","Microsoft YaHei UI","PingFang SC",system-ui,sans-serif;
      color:#fff;white-space:pre-line;overflow-wrap:anywhere;text-wrap:balance;text-align:center;
      background:rgb(8 12 20 / var(--shade));box-shadow:0 .12em .54em rgb(0 0 0 / calc(var(--shade)*.28))}
    .box .src,.box .out{max-width:100%;letter-spacing:.008em}
    .box .src{font-weight:450}
    .box .out{font-weight:600}
    .box .src:has(+ .out:not([hidden])),.box.reserve .src{opacity:.85}
    .box.reserve::after{content:"";display:block;height:var(--line-height);flex:none}
    .box [hidden]{display:none!important}
  `;
  function styleCaption(box,src,out){
    src.style.fontSize=prefs.sourceSize+'%';out.style.fontSize=prefs.targetSize+'%';
    src.style.color=palette[prefs.sourceColor];out.style.color=palette[prefs.targetColor];
    box.style.setProperty('--shade',prefs.opacity/100);
    box.style.setProperty('--line-height',(prefs.targetSize*1.3/100)+'em');
    box.style.flexDirection=prefs.reverse?'column-reverse':'column';
    box.style.textShadow=prefs.outline?'0 .06em .12em #000c,0 0 .24em #0008':'none';
  }
  function mount(t) {
    const target=FTCaptionState.surface(t.video);
    if(!target){remove(t);return false;}
    if(t.caption?.parentElement===target)return true;
    remove(t);
    const host=document.createElement('div');
    host.setAttribute('data-ft-bilingual','');host.setAttribute('aria-hidden','true');
    host.toggleAttribute('data-ft-visual-sync',!!t.visual&&!t.visual.lost);
    host.style.cssText='position:absolute!important;left:4%!important;right:4%!important;pointer-events:none!important;z-index:2147483600!important;text-align:center!important;display:none;line-height:0';
    const shadow=host.attachShadow({mode:'open'});
    const css=document.createElement('style');
    css.textContent=`
      :host{all:initial}
      ${captionCSS}
      .box.moving{pointer-events:auto;touch-action:none;cursor:move;user-select:none;outline:2px solid #95b4ff;outline-offset:3px}
    `;
    const box=document.createElement('div');box.className='box';
    const src=document.createElement('div'),out=document.createElement('div');src.className='src';out.className='out';
    for(const el of [src,out])el.dir='auto';
    box.append(src,out);shadow.append(css,box);
    // 图像识别期间排除播放器上叠加的 DOM 字幕。压进视频像素的字幕不受样式影响。
    const hide=document.createElement('style');
    const scope=':has(> [data-ft-bilingual]:is([data-show],[data-ft-visual-sync]))';
    const surface=TT?':is([data-e2e="feed-video"],[data-e2e="browse-video"],[data-e2e="anchoring-player-column"],#tiktok-webapp-mobile-player-container,:fullscreen)':
      ':is(#movie_player,#bilibili-player,.bpx-player-video-area,:fullscreen)';
    const surfaceScope=surface+scope;
    const nativeScope=TT?surface+':has(> [data-ft-bilingual]:is([data-ft-visual-sync],[data-ft-native-proof][data-show]))':surfaceScope;
    hide.textContent=nativeScope+
      ' :is(.bpx-player-subtitle-wrap,.ytp-caption-window-container,[class*="DivVideoClosedCaption"]){visibility:hidden!important}'+
      surfaceScope+' :is(.imt-caption-container,#immersive-translate-caption-window){visibility:hidden!important;display:none!important}'+
      (TT?nativeScope+' [data-e2e="video-closed-caption"]{visibility:hidden!important;opacity:0!important}':'')+
      nativeScope+' video::cue{color:transparent!important;background:transparent!important;text-shadow:none!important}';
    host.append(hide);target.append(host);
    t.caption=host;t.text={src,out};
    function layout(){
      const h=target.clientHeight,w=target.clientWidth;
      const frame=TT?t.video.getBoundingClientRect():null,surface=TT?target.getBoundingClientRect():null;
      // TikTok may center a portrait video in a wide player. Keep the entire
      // subtitle within the video rectangle even when the player is wider.
      let left=TT?Math.max(0,frame.left-surface.left):0;
      let right=TT?Math.max(left+1,Math.min(w,frame.right-surface.left)):w;
      const top=TT?Math.max(0,frame.top-surface.top):0;
      const bottom=TT?Math.max(top+1,Math.min(h,frame.bottom-surface.top)):h;
      const frameWidth=right-left,height=bottom-top,portrait=height>frameWidth;
      // 保持同一视频的基准字号，设置面板只影响可用区域，不改用户的字号和位置。
      const base=portrait?Math.max(15,Math.min(24,frameWidth/25,height/32)):
        Math.max(14,Math.min(36,frameWidth/43,height/21));
      if(panel&&panel.left<right&&panel.right>left){
        const before=panel.left-left-8,after=right-panel.right-8;
        if(before>=280&&before>=after)right=panel.left-8;
        else if(after>=280)left=panel.right+8;
      }
      const width=right-left;
      box.style.fontSize=base+'px';
      box.style.maxWidth=Math.max(1,width*(portrait ? .93 : .89))+'px';
      const half=Math.min(width/2,box.offsetWidth/2+6);
      const x=Math.max(half,Math.min(width-half,width*prefs.horizontal/100));
      host.style.setProperty('left',left+'px','important');
      host.style.setProperty('right',(target.clientWidth-right)+'px','important');
      box.style.transform='translateX('+(x-width/2)+'px)';
      // 画面同步只识别视频下半部。把 FT 放到上半部，免得识别结果由自己生成。
      const boxHeight=box.offsetHeight;
      const desired=t.visual?height*.9-boxHeight:height*prefs.position/100;
      let gap=Math.max(3,Math.min(desired,height-boxHeight-8));
      if(!t.visual&&panel&&left<panel.right&&right>panel.left&&bottom-gap>panel.top-8&&bottom-gap-boxHeight<panel.bottom+8){
        const above=panel.top-top-8,below=bottom-panel.bottom-8;
        if(below>=boxHeight+3&&below>=above)gap=below-boxHeight;
        else if(above>=boxHeight+8)gap=bottom-panel.top+8;
      }
      host.style.bottom=(h-bottom+gap)+'px';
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
      styleCaption(box,src,out);
      box.classList.toggle('moving',moving);
      src.hidden=TT&&!t.visual&&!t.nativeCueProof||mode==='target'&&!!out.textContent;
      out.hidden=mode==='source'||!out.textContent;
      box.classList.toggle('reserve',t.direct&&mode==='dual'&&!out.textContent);
      layout();
    }
    const unwatch=watch(apply);
    relayout=layout;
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
    t.disposeView=()=>{observer.disconnect();unwatch();if(relayout===layout)relayout=null;cancelDrag();};
    return true;
  }
  function draw(t,line,translation,index=-1,showOriginal=false) {
    if(!t.caption||!t.text)return;
    const nativeTikTok=TT&&!t.visual&&!t.nativeCueProof;
    if(!line || nativeTikTok&&(mode==='source'||!translation) || !translation&&!TT&&mode!=='source'&&!showOriginal){
      if(t.shown){
        t.caption.removeAttribute('data-show');t.caption.style.display='none';
        t.text.src.textContent='';t.text.out.textContent='';
      }
      t.caption.removeAttribute('data-ft-native-proof');
      t.shown=false;t.painted=-1;
      return;
    }
    const output=translation||'';
    t.caption.toggleAttribute('data-ft-native-proof',TT&&!t.visual&&!!t.nativeCueProof);
    if(t.shown&&t.painted===index&&t.text.src.textContent===line&&t.text.out.textContent===output)return;
    if(t.text.src.textContent!==line)t.text.src.textContent=line;
    if(t.text.out.textContent!==output)t.text.out.textContent=output;
    t.text.src.hidden=nativeTikTok||mode==='target'&&!!output;
    t.text.out.hidden=mode==='source'||!output;
    t.text.src.parentElement.classList.toggle('reserve',t.direct&&mode==='dual'&&!output);
    if(!t.shown){
      t.caption.style.display='block';t.caption.setAttribute('data-show','');
    }
    t.shown=true;t.painted=index;t.counts.paints++;
  }
  globalThis.FTCaptionView=Object.freeze({mount,remove,draw,set,reset,watch,move,display,palette,inset,captionCSS,styleCaption,
    get prefs(){return prefs;},get mode(){return mode;},get moving(){return moving;}});
})();
