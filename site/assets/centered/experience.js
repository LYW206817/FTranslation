// 静态演示仅使用原型已有的例句、原图和译图。
(() => {
  "use strict";
  const $=s=>document.querySelector(s);
  const all=s=>Array.from(document.querySelectorAll(s));
  const reduced=matchMedia('(prefers-reduced-motion: reduce)');
  const scroller = $('.page-scroll');
  // 卡片接近视口时才合成。预留浮动距离，避免刚滑到边缘就反复启停。
  if ('IntersectionObserver' in window) {
    const planMotion = new IntersectionObserver(entries => {
      for (const {target, isIntersecting} of entries) target.classList.toggle('is-visible', isIntersecting);
    }, {root: scroller, rootMargin: '48px 0px'});
    for (const card of all('#plan-cards .plan')) {
      const sheen = document.createElement('span');
      sheen.className = 'plan-sheen';
      sheen.setAttribute('aria-hidden', 'true');
      const slot = document.createElement('div');
      slot.className = 'plan-float';
      card.append(sheen);
      card.before(slot);
      slot.append(card);
      planMotion.observe(slot);
    }
  }

  const pop=(node,amount=9)=>{
    if(!node||reduced.matches||!node.animate)return;
    node.animate([{opacity:.52,transform:'translateY('+amount+'px)'},{opacity:1,transform:'translateY(0)'}],
      {duration:315,easing:'cubic-bezier(.2,.8,.25,1)'});
  };
  all('.scene-key kbd').forEach(key=>{
    const parts=key.textContent.split(' + ');
    if(parts.length<2)return;
    const parent=key.parentElement;
    parent.replaceChildren();
    parts.forEach((name,i)=>{
      if(i) {const plus=document.createElement('small');plus.textContent='+';parent.append(plus);}
      const k=document.createElement('kbd');k.textContent=name;parent.append(k);
    });
  });
  const seeChange=(target,run,attr)=>{
    if(!target)return;
    new MutationObserver(run).observe(target,attr?{attributes:true,attributeFilter:[attr]}:{childList:true,subtree:true});
  };
  const stage=$('.prism-lesson'), diagram=$('#prism'), slider=$('.prism-control input');
  if(stage&&slider){
    const labels=all('#prism > span');
    const set=value=>{
      slider.value=String(value);
      const mixed=value>0&&value<100;
      stage.dataset.compare=mixed?'mixed':value===100?'translated':'original';
      slider.setAttribute('aria-valuetext',mixed?'左侧为译图，右侧为原图，分界在 '+value+'%':value===100?'译图':'原图');
      stage.style.setProperty('--cut',value+'%');
      stage.querySelectorAll('[data-view]').forEach(b=>b.setAttribute('aria-pressed',String(b.dataset.view===stage.dataset.compare)));
      labels.forEach(span=>{
        const current=span.offsetLeft/Math.max(1,diagram.clientWidth)*100;
        const translated=current<value;
        span.querySelector('[data-original]').style.visibility=translated?'hidden':'inherit';
        span.querySelector('[data-translated]').style.visibility=translated?'inherit':'hidden';
      });
    };
    slider.addEventListener('input',()=>set(+slider.value));
    stage.querySelectorAll('[data-view]').forEach(b=>b.addEventListener('click',()=>{
      set(b.dataset.view==='original'?0:100);labels.forEach(el=>pop(el,4));
    }));
    let pointer=null;
    function drag(e){
      if(pointer!==e.pointerId)return;
      const bounds=diagram.getBoundingClientRect();
      set(Math.round(100*Math.min(1,Math.max(0,(e.clientX-bounds.left)/Math.max(1,bounds.width)))));
    }
    diagram.addEventListener('pointerdown',e=>{
      if(e.button!==0||!e.isPrimary)return;
      pointer=e.pointerId;diagram.setPointerCapture(pointer);drag(e);
    });
    diagram.addEventListener('pointermove',drag);
    diagram.addEventListener('lostpointercapture',()=>{pointer=null;});

    set(100);
  }
  all('.scene').forEach(el=>seeChange(el,()=>{
    if(!el.inert){pop(el.querySelector('.lesson-stage'),13);pop(el.querySelector('h3'),6);}
  },'inert'));
  seeChange($('#lake-current'),()=>pop($('#lake-current')));
  seeChange($('#selection-result'),()=>pop($('#selection-result'),6));
  seeChange($('.handout-lesson'),()=>pop($('#handout'),6),'data-compare');
  seeChange($('.entry-title'),()=>{pop($('.entry-title'),6);pop($('.entry-definitions'),4);});
  if (!$('.page-turn')) seeChange($('#review-prompt'),()=>pop($('#review-prompt'),7));
  seeChange($('#review-answer'),()=>{if(!$('#review-answer').hidden)pop($('#review-answer'));},'hidden');
  all('.faq-list details').forEach(el=>el.addEventListener('toggle',()=>{
    if(el.open)el.querySelectorAll('p').forEach(p=>pop(p,4));
  }));
  // 细线随页面主题变色，讲义上的光线和例词的散射共用同一种笔触。
  const ns='http://www.w3.org/2000/svg';
  function makeSvg(target,w,h){
    const node=document.createElementNS(ns,'svg');
    node.setAttribute('viewBox','0 0 '+w+' '+h);node.setAttribute('aria-hidden','true');
    node.setAttribute('preserveAspectRatio','none');
    target.append(node);
    return node;
  }
  function curve(svg,d,color,width,opacity){
    const node=document.createElementNS(ns,'path');
    for(const [key,v] of Object.entries({d,fill:'none',stroke:color,'stroke-width':width,opacity})) node.setAttribute(key,v);
    svg.append(node);return node;
  }
  const note=$('.spectrum-sketch');
  if(note){
    const ink=makeSvg(note,180,185);
    for(let i=0;i<29;i++){
      const f=i/28;
      curve(ink,'M-10 '+(112+60*f)+' C78 '+(156-140*f)+' 133 '+(-54+230*f)+' 194 '+(62+72*f),i<16?'var(--translation)':'var(--wave)',1.1,.35);
    }
  }
  function edgeArt(holder,direction){
    const art=makeSvg(holder,440,320);
    for(let i=0;i<38;i++){
      const t=i/37;
      curve(art,'M-6 '+(16+180*t)+' C145 '+(-85+325*t)+' 159 '+(355-88*t)+' 275 '+(204-71*t)+' S366 '+(125-126*t)+' 463 '+(275-90*t),direction? 'var(--title-dot)':'var(--translation)',1.25,.18+.4*t);
    }
  }
  ['.download-lines','.gallery-lines'].forEach(sel=>{
    const parent=$(sel);
    if(!parent)return;
    [0,1].forEach(i=>{const el=document.createElement('span');parent.append(el);edgeArt(el,i);});
  });
  const metrics=$('#advantages');
  if(metrics&&'IntersectionObserver' in window&&!reduced.matches) {
    const watch=new IntersectionObserver(entries=>{
      if(entries.some(e=>e.isIntersecting)) {
        metrics.classList.add('illustrated');watch.disconnect();
      }
    },{threshold:.23,root:$('.page-scroll')});
    watch.observe(metrics);
  }
  const particles=$('.entry-particles');
  if(particles){
    let seed=417;
    const random=()=>((seed=(seed*48271)%2147483647)/2147483647);
    const art=makeSvg(particles,290,190);
    for(let i=0;i<188;i++){
      const x=random(), angle=(random()-.5)*1.29, radius=1+random()*3.1;
      const dot=document.createElementNS(ns,'circle');
      const peak=95+Math.sin(x*6.2)*19;
      const y=peak+angle*(35+145*x);
      for(const [k,v] of Object.entries({cx:x*284+3,cy:y,r:radius,fill:i%4?'var(--translation)':'var(--wave)',opacity:(.15+.7*random())*(.24+.76*x)}))dot.setAttribute(k,v);
      art.append(dot);
    }
    const scatter=()=>{
      if(reduced.matches||!art.animate)return;
      art.animate([{opacity:.1,transform:'scaleX(.32) translateX(-20px)'},{opacity:1,transform:'scaleX(1) translateX(0)'}],
        {duration:600,easing:'cubic-bezier(.16,1,.3,1)'});
    };
    seeChange($('.dictionary-sheet'),scatter,'data-word');
  }
})();
