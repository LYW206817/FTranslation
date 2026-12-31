// 独立阅读版。实际数据、播放器、词本状态与原图查看器沿用原组件。
(() => {
  'use strict';
  const $ = selector => document.querySelector(selector);
  const reduced = matchMedia('(prefers-reduced-motion: reduce)');
  const create = (name,attrs) => {
    const node = document.createElementNS('http://www.w3.org/2000/svg',name);
    Object.entries(attrs).forEach(([key,val]) => node.setAttribute(key,val));
    return node;
  };

  // 两组印刷线条只生成一次。页面不可见时停止动效。
  const listen = $('#how');
  const ink = create('svg',{viewBox:'0 0 900 420',preserveAspectRatio:'none',fill:'none'});
  const defs = create('defs',{});
  const gradient = create('linearGradient',{id:'sound-ink',x1:0,x2:1,y1:0,y2:0});
  for(const [offset,col,alpha] of [[0,'var(--translation)',0],[.25,'var(--translation)',.76],[.52,'#6865ed',.63],[.74,'var(--title-dot)',.84],[1,'#00b8a1',0]]) {
    gradient.append(create('stop',{offset,'stop-color':col,'stop-opacity':alpha}));
  }
  defs.append(gradient); ink.append(defs);
  for(let i=0;i<64;i++) {
    const f=i/63;
    ink.append(create('path',{d:'M0 '+(120+168*f)+' C188 '+(515-300*f)+' 208 '+(-120+325*f)+' 337 '+(160+100*f)+' S590 '+(380-249*f)+' 698 '+(184+58*f)+' S830 '+(90+230*f)+' 900 '+(204+20*f),
      stroke:'url(#sound-ink)','stroke-width':1.4, opacity:.8}));
  }
  $('.listening-lines').append(ink);
  const playbar = $('#how .playbar');
  let onScreen = true;
  function activity() {
    listen.toggleAttribute('data-active',onScreen && !document.hidden && playbar.classList.contains('playing'));
  }
  new MutationObserver(activity).observe(playbar,{attributes:true,attributeFilter:['class']});
  if ('IntersectionObserver' in window) {
    new IntersectionObserver(([entry]) => {
      onScreen=entry.isIntersecting && entry.intersectionRatio>=.01; activity();
    }, {root:$('.page-scroll'),threshold:.01}).observe($('.listening-object'));
  }
  document.addEventListener('visibilitychange',activity);
  // 色散习题沿用同一个入射点与光谱，切换句子时只改变光束的开度。
  const rays = $('.rays');
  const swatches = ['#ff7a6a','#ffb747','#f5df4a','#26daa9','#18ceeb','#237bfa','#7154ee'];
  for(let i=0;i<swatches.length;i++) {
    const x=346+i*4.6, y=244+i*7.2, edge=248+i*33;
    rays.append(create('path',{d:'M'+x+' '+y+' L710 '+edge+' v34 L'+(x+4.8)+' '+(y+7.5)+'Z',
      fill:swatches[i],opacity:.74}));
  }
  const pulse = (target,frames,duration=480) => {
    if (!target?.animate || reduced.matches || document.hidden) return;
    target.getAnimations().forEach(animation => animation.cancel());
    target.animate(frames,{duration,easing:'cubic-bezier(.22,.75,.26,1)'});
  };
  new MutationObserver(()=>pulse(rays,[{transform:'scaleY(.45)',opacity:.35},{transform:'scaleY(1)',opacity:1}],650))
    .observe($('#selection-result'),{childList:true});

  // 按真实显示大小绘制两侧散射粒子，停在页面上时没有逐帧重绘。
  const field = $('.scatter-field');
  const sheet = $('.dictionary-sheet');
  const clouds = [0,1].map(() => field.appendChild(document.createElement('canvas')));
  function paintClouds() {
    const styles=getComputedStyle(field);
    const ink=['--translation','--action','--title-dot','--wave'].map(name=>styles.getPropertyValue(name).trim());
    clouds.forEach((el,i)=>{
      const w=el.clientWidth,h=el.clientHeight;
      if (!w || !h) return;
      const ratio=Math.min(2,devicePixelRatio||1);
      el.width=Math.ceil(ratio*w); el.height=Math.ceil(ratio*h);
      const g=el.getContext('2d');
      if(!g) return;
      g.scale(ratio,ratio);
      let seed=1907+i*209;
      const random=()=> (seed=(seed*16807)%2147483647)/2147483647;
      const count=Math.min(1600,Math.ceil(w*2.7));
      for(let n=0;n<count;n++){
        const t=random(), spread=(random()+random()+random()-1.5);
        const sway=Math.sin(t*6.75+.24+i*.7)*(.015+.155*t);
        const y=.5+(i?1:-1)*sway+spread*(.045+.31*t);
        const x=(i?t:1-t)*w;
        const r=(.6+Math.pow(random(),3)*3.25)*Math.min(1.22,h/300);
        g.fillStyle=ink[i?(random()<.28?0:2):(random()<.35?3:0)];
        g.globalAlpha=(.26+random()*.73)*Math.min(1,t*5)*Math.min(1,(1-t)*4);
        g.beginPath(); g.arc(x,y*h,r,0,Math.PI*2);g.fill();
      }
    });
  }
  const paintWhenVisible = () => {
    if ('IntersectionObserver' in window) {
      const observer=new IntersectionObserver(([entry])=>{
        if(!entry.isIntersecting)return;
        observer.disconnect();
        startClouds();
      },{root:$('.page-scroll'),rootMargin:'220px 0px'});
      observer.observe(sheet);
    } else startClouds();
  };
  function startClouds() {
    const word=sheet.querySelector('.entry-title strong');
    const fit=()=>field.style.setProperty('--word-width',word.offsetWidth+'px');
    fit();
    if ('ResizeObserver' in window) {
      new ResizeObserver(fit).observe(word);
      new ResizeObserver(paintClouds).observe(clouds[0]);
    } else {
      const resize=()=>{fit();paintClouds();};
      resize();
      window.addEventListener('resize',resize);
      new MutationObserver(resize).observe(word,{childList:true});
    }
    new MutationObserver(paintClouds).observe(document.documentElement,{attributes:true,attributeFilter:['data-site-tone']});
    new MutationObserver(()=>{
      for (const canvas of clouds) pulse(canvas,
        [{transform:'scale(.35,.14)',opacity:.2},{transform:'scale(1)',opacity:1}],600);
    }).observe(sheet,{attributes:true,attributeFilter:['data-word']});
  }
  paintWhenVisible();
  const leaf=$('.practice > .turn-leaf');
  if (leaf) new MutationObserver(()=>{
    if (!leaf.offsetWidth) return;
    pulse(leaf,[
      {transform:'rotateY(0deg)',opacity:0},
      {transform:'rotateY(-23deg)',opacity:.92,offset:.15},
      {transform:'rotateY(-156deg)',opacity:.87,offset:.79},
      {transform:'rotateY(-180deg)',opacity:0}
    ],540);
  }).observe($('#review-prompt'),{childList:true});

  // 两侧图片只索引现有截图。所有选择、重试、预览与计时仍交给原轮播。
  const gallery=$('#accent-preview');
  const pages=[...$('#app-page').options];
  const previous=$('.previous-preview'),next=$('.next-preview');
  const details=$('.contact-sheet');
  const perf=$('#advantages');
  const drawNeighbors=()=>{
    const index=pages.findIndex(option=>option.value===gallery.dataset.page);
    [previous,next].forEach((node,i)=>{
      const target=pages[(index+(i?1:-1)+pages.length)%pages.length];
      const shot=node.querySelector('img');
      const url=target.dataset[gallery.dataset.accent];
      if(shot.getAttribute('src')!==url) shot.src=url;
      node.setAttribute('aria-label',(i?'下一张，':'上一张，')+target.text);
    });
  };
  drawNeighbors();
  gallery.addEventListener('ft-preview-change',drawNeighbors);
  previous.addEventListener('click',()=>$('#app-previous').click());
  next.addEventListener('click',()=>$('#app-next').click());
  [details,perf].forEach((part,i)=>{
    part.addEventListener('toggle',()=>{
      if(!part.open)return;
      (i?details:perf).open=false;
      gallery.dispatchEvent(new CustomEvent('ft-preview-pause'));
    });
    part.addEventListener('keydown',ev=>{
      if(ev.key==='Escape' && part.open){
        part.open=false;
        part.querySelector('summary').focus({preventScroll:true});
      }
    });
  });
  // 展开后定位到当前缩略图，适用于键盘、触控和窄屏。
  details.addEventListener('toggle',()=>{
    if(!details.open)return;
    requestAnimationFrame(()=>{
      const strip=$('#strip'),current=strip.querySelector('[aria-pressed=true]');
      if(!current)return;
      const a=strip.getBoundingClientRect(),b=current.getBoundingClientRect();
      if(b.right>a.right || b.left<a.left) strip.scrollLeft+=b.left-a.left-5;
      if(b.bottom>a.bottom || b.top<a.top) strip.scrollTop+=b.top-a.top-5;
    });
  });

  // 装饰只在首次滚入时短暂合成。保持正文、可点击区域和所有锚点的位置。
  if ('IntersectionObserver' in window && !reduced.matches && !navigator.connection?.saveData) {
    const firstView=new Map([
      [$('.listening-object'),()=>{
        pulse($('.listening-object'),[{transform:'translateY(16px) rotate(-6deg)'},{transform:'none'}],730);
      }],
      [$('.glass-figure'),()=>{
        pulse(rays,[{transform:'scaleY(.07)',opacity:.3},{transform:'scaleY(1)',opacity:1}],780);
      }],
      [field,()=>{
        for (const layer of clouds) pulse(layer,[{transform:'scale(.78,.32)',opacity:.3},{transform:'scale(1)',opacity:1}],715);
      }],
      [$('.practice'),()=>{
        pulse($('.binding'),[{opacity:.12},{opacity:1}],640);
        if(leaf?.offsetWidth) pulse(leaf,[{opacity:.6,transform:'rotateY(-58deg)'},{opacity:0,transform:'rotateY(0deg)'}],590);
      }],
      [gallery,()=>{
        for(const [side,offset] of [[previous,'8%'],[next,'-8%']]) {
          pulse(side.querySelector('img'),[{transform:'translateX('+offset+')',opacity:.62},{transform:'translateX(0)',opacity:1}],565);
        }
      }]
    ]);
    const enter=new IntersectionObserver(entries=>{
      for(const {target,isIntersecting} of entries) {
        if(!isIntersecting) continue;
        enter.unobserve(target);
        if (!target.closest("[inert]")) firstView.get(target)?.();
        firstView.delete(target);
      }
    },{root:$('.page-scroll'),threshold:.16});
    for(const node of firstView.keys()) enter.observe(node);
  }
})();