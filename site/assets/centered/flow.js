// 开场只使用界面上现有的字幕、进度条和商标。整段无声，不读取设备或用户输入。
(() => {
  'use strict';
  const root=document.documentElement;
  const $=s=>document.querySelector(s);
  const hero=$('.hero'), scroll=$('.page-scroll');
  const print=$('.signal-print'), first=$('.first-print'), canvas=$('#signal');
  const mark=$('.opening-mark'), voice=$('.opening-voice');
  const source=$('.opening-source'), translation=$('.opening-translation');
  const cue=$('#lake-current'), playbar=$('.playbar'), demo=$('.caption-window');
  const headings=$('.caption-heading');
  const nav=$('.nav'), logo=$('.nav .brand img'), menu=$('#menu-toggle');
  const replay=$('.replay-show'), skip=$('.skip-show');
  const noMotion=matchMedia('(prefers-reduced-motion: reduce)');
  const contrast=matchMedia('(forced-colors: active)');
  const compact=matchMedia('(max-width: 820px), (max-aspect-ratio: 1/1)');
  const network=navigator.connection;
  const quiet=()=>noMotion.matches || contrast.matches || network?.saveData;
  const clamp=n=>Math.min(1,Math.max(0,n));
  const ramp=(t,a,b)=>clamp((t-a)/(b-a));
  const smooth=x=>x*x*(3-2*x);
  const ease=x=>1-(1-x)**3;
  const slide=x=>x<.5?8*x**4:1-((-2*x+2)**4)/2;
  const lerp=(a,b,t)=>a+(b-a)*t;
  const opacity=(el,value)=>el.style.opacity=value;
  const transform=(el,value)=>el.style.transform=value;
  const active=()=>root.classList.contains('opening');
  const reset=(...nodes)=>nodes.forEach(el=>{
    el.style.removeProperty('opacity');
    el.style.removeProperty('transform');
    el.style.removeProperty('color');
  });
  const showField=on=>root.classList.toggle('field-on',on);
  const layers=[$('.hero-copy h1'),$('.hero-lede'),$('.hero-actions'),$('.hero-meta'),$('.hero .handoff')];
  const windowImage=$('.real-window'), copy=$('.hero-copy');
  const jump=$('.jump-demo');
  const duration=2780;
  let surface, checked=false, frame=0, idle=0, started=0, failSafe=0;
  let journey=[], words=[], symbols=[], bars=[], pulseAt=-9000, visible=true;
  let manual=false, width=0, height=0, size, dx=0, dy=0;
  function measure(){
    width=hero.clientWidth; height=hero.clientHeight;
    const d=Math.min(window.devicePixelRatio || 1, 1.5,Math.sqrt(1440000/(width*height)));
    size={w:Math.round(width*d),h:Math.round(height*d),portrait:compact.matches?1:0};
  }
  let blendAt=null, lastTick=0, waveTime=0;
  let drive=0, level=0, steerX=0, steerY=0;
  let targetX=0, targetY=0;
  function fallback(){
    surface=null;
    blendAt=null;
    showField(false);
    reset(canvas,print,first);
    fullyLive=false;
    resume();
  }
  // 把着色器编译和每帧绘制放到工作线程，准备期间同一时间线继续播放静帧过渡。
  function initField(){
    if(checked || quiet())return;
    checked=true;
    try {
      surface=window.FTSignalThread?.(canvas,fallback);
      if(!surface && !canvas.transferControlToOffscreen){
        const gl=window.FTSignal?.(canvas);
        if(gl && !gl.software)surface=gl;
      }
    }catch{fallback();}
  }
  function paint(open,time,power,x,y,stamp){
    if(!surface || quiet())return 0;
    try{
      const ok=surface.draw({...size,open,time,power,tone:root.dataset.siteTone,dx:x,dy:y});
      if(!ok)return 0;
      if(blendAt===null){
        blendAt=stamp;
        showField(true);
      }
      const mix=surface.threaded?smooth(ramp(stamp,blendAt,blendAt+(active()?330:170))):1;
      return mix;
    }catch{
      fallback();
      return 0;
    }
  }
  canvas.addEventListener('webglcontextlost',fallback);
  function cleanField(){
    showField(false);
    blendAt=null;
    surface?.reset?.();
    reset(canvas,print,first);
  }
  // 首屏可见时维持低幅度的连续波动。鼠标只改变曲面方向和强度，不切换底图。
  let stillMotion, fullyLive=false;
  function stopIdle(){
    cancelAnimationFrame(idle);
    idle=0;
    stillMotion?.cancel();
    stillMotion=null;
    fullyLive=false;
    lastTick=drive=level=steerX=steerY=dx=dy=0;
    pulseAt=-9000;
    if(!active() && (blendAt!==null || print.style.transform))cleanField();
  }
  const canMove=()=>visible && !active() && !quiet() && !document.hidden;
  function breathe(now){
    idle=0;
    if(!canMove())return stopIdle();
    initField();
    if(!surface){
      // 硬件曲面不可用时，仅合成现有高清底图，避免软件逐像素重绘。
      if(!stillMotion && print.animate){
        const path=Array.from({length:49},(_,i)=>{
          const angle=2*Math.PI*i/48;
          const x=.40*Math.sin(angle),y=.53*Math.sin(angle*2);
          const scale=1+.008*(1-Math.cos(angle));
          return {transform:'translate3d('+x+'%,'+y+'%,0) scale('+scale+')'};
        });
        stillMotion=print.animate(path,{duration:9200,iterations:Infinity,easing:'linear'});
      }
      return;
    }
    const dt=lastTick?Math.min(34,Math.max(0,now-lastTick)):0;
    lastTick=now;
    waveTime+=dt*.00081;
    const moving=1-smooth(ramp(now-pulseAt,135,1470));
    const target=Math.max(playbar.classList.contains('playing') ? .50 : 0, .24+.19*moving);
    const response=1-Math.exp(-dt/116);
    const steer=1-Math.exp(-dt/152);
    drive=lerp(drive,target,response);
    level=lerp(level,drive,response);
    steerX=lerp(steerX,targetX*moving,steer);
    steerY=lerp(steerY,targetY*moving,steer);
    dx=lerp(dx,steerX,steer);
    dy=lerp(dy,steerY,steer);
    const mix=paint(1,waveTime,level,dx,dy,now);
    if(blendAt!==null && !fullyLive){
      opacity(canvas,mix);
      opacity(print,1-mix*mix);
      fullyLive=mix===1;
    }
    idle=requestAnimationFrame(breathe);
  }
  function resume(){
    if(!idle && !stillMotion && canMove())idle=requestAnimationFrame(breathe);
  }
  function wake(){
    if(!canMove())return;
    pulseAt=performance.now();
    resume();
  }
  hero.addEventListener('pointermove',event=>{
    if(event.pointerType!=='mouse'||active()||quiet()||!visible)return;
    targetX=event.clientX/Math.max(1,width)*2-1;
    targetY=(event.clientY+scroll.scrollTop)/Math.max(1,height)*2-1;
    wake();
  },{passive:true});
  new MutationObserver(wake).observe(playbar,{attributes:true,attributeFilter:['class']});
  new MutationObserver(wake).observe(cue,{childList:true});
  // 配色菜单只替换首屏对应的真实语音翻译原图。下方图库仍由自己的三个强调色按钮控制。
  const toneShots={classic:'electro','bolt-lake':'lake',blue:'violet'};
  const speech=$('#app-page option[value="speech"]');
  let toneVersion=0;
  async function updateSpeechImage(){
    const revision=++toneVersion;
    const accent=toneShots[root.dataset.siteTone]||'electro';
    const file=speech.dataset[accent];
    const current=windowImage.querySelector('img');
    if(!file || current.getAttribute('src')===file)return;
    const shot=new Image(1750,1140);
    shot.src=file;
    try{await shot.decode();}catch{return;}
    if(revision!==toneVersion)return;
    const name=$('.accent-switch [data-accent="'+accent+'"]').textContent.trim();
    shot.alt='Fast Translation 语音翻译窗口，'+name+'强调色，含字幕预览、实时同传和语音记录';
    windowImage.dataset.preview='语音翻译 · '+name;
    windowImage.setAttribute('href',file);
    current.replaceWith(shot);
    if(!quiet() && !active() && shot.animate){
      shot.animate([{opacity:.55},{opacity:1}],{duration:200,easing:'ease-out'});
    }
  }
  updateSpeechImage();
  new MutationObserver(()=>{
    if(active())finish();
    updateSpeechImage();
    wake();
  }).observe(root,{attributes:true,attributeFilter:['data-site-tone']});
  const locate=()=>{
    const a=hero.getBoundingClientRect(), middle=innerHeight/2;
    visible=a.bottom>0 && a.top<innerHeight;
    root.classList.toggle('above-fold',a.bottom>middle && a.top<middle);
    const gallery=$('.gallery-stage').getBoundingClientRect();
    root.classList.toggle('in-gallery',gallery.top<middle && gallery.bottom>middle);
    if(!visible)stopIdle();else resume();
    if(active() && scroll.scrollTop>2)finish();
  };
  scroll.addEventListener('scroll',locate,{passive:true});
  window.addEventListener('resize',()=>{
    if(active() && Math.abs(width-hero.clientWidth)>2)finish();
    measure();
    locate();
  },{passive:true});
  function letterSpans(node,list){
    node.replaceChildren();
    return list.map(text=>{
      const el=document.createElement('span');
      el.style.display='inline-block';
      el.style.whiteSpace='pre';
      el.textContent=text;
      node.append(el);
      return el;
    });
  }
  function guide(el,target){
    const current=el.getBoundingClientRect();
    const c=target.getBoundingClientRect();
    return {
      el, x:c.x+c.width/2-current.x-current.width/2,
      y:c.y+c.height/2-current.y-current.height/2,
      scale:Math.min(c.width/current.width,c.height/current.height)
    };
  }
  function travel({el,x,y,scale},k,startScale=1,lift=0){
    const tx=k*x, ty=k*y-lift*Math.sin(k*Math.PI);
    transform(el,'translate3d('+tx+'px,'+ty+'px,0) scale('+lerp(startScale,scale,k)+')');
  }
  function arrange(){
    const en=cue.querySelector('span');
    const cn=cue.lastChild;
    words=letterSpans(source,en.textContent.match(/\S+\s*/g) || [en.textContent]);
    symbols=letterSpans(translation,[...cn.textContent]);
    const peaks=Array.from(document.querySelectorAll('.track button[aria-current] i'));
    voice.replaceChildren();
    bars=peaks.map((peak,i)=>{
      const item=document.createElement('i');
      item.style.height=peak.style.getPropertyValue('--peak');
      voice.append(item);
      return item;
    });
    reset(mark,source,translation,voice,nav,logo,windowImage,copy,demo,cue,...layers);
    // 两行字幕轻轻向上收起，品牌标志继续飞回导航，镜头留给居中标题。
    journey=[guide(mark,logo)];
  }
  function direct(t){
    const sec=t/1000;
    const unveil=smooth(ramp(t,1440,2650));
    const settle=smooth(ramp(t,1760,2740));
    const power=(.79+.19*Math.sin(sec*4.1))*(1-settle);
    const story=smooth(ramp(t,1420,1920));
    const emblem=slide(ramp(t,1310,2020));
    const exit=smooth(ramp(t,1440,1810));
    // 设备迟迟未就绪时沿用当前画面，避免在字幕收起时突然切换曲面。
    const late=surface?.threaded && blendAt===null && t>1050;
    const live=late?0:paint(unveil,.33+sec*.73,power,0,0,t);
    // 备用图和实时画面共用开场进度。最后 130 毫秒只在波形落定时接回高清静帧。
    const finishMix=smooth(ramp(t,2650,duration));
    const mix=live*(1-finishMix);
    if(blendAt!==null)opacity(canvas,mix);
    opacity(first,(1-mix*mix)*(1-smooth(ramp(t,1480,2230))));
    opacity(print,(1-mix*mix)*smooth(ramp(t,1530,2300)));
    if(mix<1){
      transform(first,'translate3d(0,'+(Math.sin(sec*3)*1.6-1.5)+'%,0) scale('+(1.15-.14*ease(ramp(t,0,1720))+.12*unveil)+')');
      transform(print,'translate3d(0,'+((1-unveil)*-9)+'%,0) scale('+(1.22-.22*unveil)+')');
    }
    const arrive=ease(ramp(t,0,620));
    travel(journey[0],emblem,.65+.35*arrive,Math.min(92,height*.09));
    opacity(mark,(.55+.45*arrive)*(1-smooth(ramp(t,2080,2250))));
    opacity(skip,1-smooth(ramp(t,1650,1960)));
    opacity(voice,(1-smooth(ramp(t,1350,1800)))*smooth(ramp(t,80,380)));
    if(t<1820)bars.forEach((item,i)=>{
      const envelope=.48+.48*Math.sin(sec*11-i*.48);
      transform(item,'scaleY('+(.35+envelope*1.3)+')');
    });
    if(t<1820)words.forEach((el,i)=>{
      const k=ease(ramp(t,110+i*71,500+i*71));
      opacity(el,k);transform(el,'translateY('+((1-k)*14)+'px)');
    });
    if(t<1820)symbols.forEach((el,i)=>{
      const start=515+i*61;
      const k=ease(ramp(t,start,start+370));
      opacity(el,k);transform(el,'translateY('+((1-k)*22)+'px)');
      el.style.color='color-mix(in srgb, var(--signal) '+(100-100*smooth(ramp(t,start+220,start+635)))+'%, var(--subtitle-flight,white))';
    });
    transform(source,'translateY('+(-story*42)+'px) scale('+(1-story*.08)+')');
    transform(translation,'translateY('+(-story*50)+'px) scale('+(1-story*.12)+')');
    opacity(source,1-exit);opacity(translation,1-exit);

    opacity(nav,smooth(ramp(t,1940,2210)));
    opacity(logo,smooth(ramp(t,2050,2210)));
    opacity(copy,1);
    layers.forEach((el,i)=>{
      const start=1790+i*66;
      const k=ease(ramp(t,start,start+700));
      opacity(el,k);transform(el,'translateY('+((1-k)*34)+'px)');
    });
    opacity(jump,smooth(ramp(t,2280,2680)));
  }
  function advance(now){
    if(!active())return;
    if(!started)started=now;
    // 页面首次合成或窗口切换耗时较长时，平滑续播，不突然跳过字幕。
    if(lastTick && now-lastTick>48)started+=now-lastTick-48;
    lastTick=now;
    const t=Math.max(0,now-started);
    if(t>=duration)return finish();
    direct(t);
    frame=requestAnimationFrame(advance);
  }
  function finish(){
    if(!active())return;
    const returnFocus=manual || document.activeElement===skip;
    clearTimeout(failSafe);cancelAnimationFrame(frame);
    lastTick=0;
    root.classList.remove('opening');
    reset(nav,logo,windowImage,copy,demo,cue,headings,playbar,skip,$('.jump-demo'),...layers);
    cleanField();
    if(returnFocus)replay.focus({preventScroll:true});
    manual=false;
    resume();
  }
  function begin(fromButton){
    if(contrast.matches || (!fromButton && (quiet() || location.hash || scroll.scrollTop>2)))return finish();
    stopIdle();
    if(fromButton){
      if(menu.getAttribute('aria-expanded')==='true')menu.click();
      $('.site-palette').open=false;
      if(demo.classList.contains('full-text'))demo.querySelector('.history-toggle').click();
      if(playbar.classList.contains('playing'))$('#play-captions').click();
      scroll.scrollTo({top:0,behavior:'instant'});
      root.classList.add('opening');
      skip.focus({preventScroll:true});
    }
    try{
      manual=fromButton;
      started=0;
      measure();
      initField();
      arrange();
      direct(0);
      frame=requestAnimationFrame(advance);
      failSafe=setTimeout(finish,4400);
    }catch{finish();}
  }
  replay.addEventListener('click',()=>begin(true));
  skip.addEventListener('click',finish);
  document.addEventListener('keydown',e=>{
    if(active() && ['Tab','Escape','Enter',' ','ArrowDown','PageDown','End'].includes(e.key)){
      if(e.key!=='Tab')e.preventDefault();
      finish();
    }
  },true);
  document.addEventListener('pointerdown',e=>{
    if(active() && !skip.contains(e.target))finish();
  },{capture:true,passive:true});
  document.addEventListener('visibilitychange',()=>{
    if(document.hidden){finish();stopIdle();}
    else resume();
  });
  window.addEventListener('hashchange',finish);
  const syncMotion=()=>{finish();stopIdle();resume();};
  [noMotion,contrast].forEach(query=>query.addEventListener('change',syncMotion));
  let saveData=network?.saveData;
  network?.addEventListener?.('change',()=>{
    if(saveData===network.saveData)return;
    saveData=network.saveData;
    syncMotion();
  });
  // 不改原有请求、错误重试或轮播逻辑。手动切换相同页面的强调色时，从产品的色点向外揭示新原图。
  const view=$('#accent-preview');
  const picture=view.querySelector('a');
  let lastPage=view.dataset.page, lastImage=picture.getAttribute('href'), change;
  const clearWipe=()=>{
    if(change){change.cancel();change=null;}
    picture.style.removeProperty('background-image');
  };
  view.addEventListener('ft-preview-change',event=>{
    const current=picture.querySelector('img:not([inert])');
    const next=picture.getAttribute('href');
    clearWipe();
    if(lastPage===view.dataset.page && lastImage!==next && !event.detail.automatic && !quiet() && current?.animate){
      picture.style.backgroundImage='url("'+lastImage+'")';
      change=current.animate([{clipPath:'circle(0% at 81% 4%)'},{clipPath:'circle(136% at 81% 4%)'}],
        {duration:470,easing:'cubic-bezier(.28,.7,.16,1)'});
      change.onfinish=clearWipe;
    }
    lastImage=next;lastPage=view.dataset.page;
  });
  noMotion.addEventListener('change',clearWipe);
  clearTimeout(window.ftOpeningTimer);
  root.classList.add('stage-ready');
  measure();locate();
  if(active())begin(false);
})();
