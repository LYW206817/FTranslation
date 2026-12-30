/* 只在用户点击“翻译网页”后注入顶层文档。发给后台的是可见段落文本，没有 HTML、链接地址和表单值。 */
(() => {
  'use strict';
  if(globalThis.__ftReaderV1)return;
  globalThis.__ftReaderV1=true;
  const C=FTCore;
  const block='p,h1,h2,h3,h4,h5,h6,li,blockquote,dd,dt,figcaption,td,th,summary,article,main,section,div';
  const ignore='pre,code,kbd,samp,script,style,noscript,textarea,form,input,button,select,option,svg,math,iframe,'+
    '[contenteditable]:not([contenteditable="false"]),[role="textbox"],.notranslate,[translate="no"],[hidden],[inert],'+
    '[aria-hidden="true"],[data-ft-translation],[data-ft-bilingual],video,audio,#movie_player,#bilibili-player,'+
    '[data-e2e="feed-video"],[data-e2e="browse-video"],#tiktok-webapp-mobile-player-container,'+
    'transcript-segment-view-model,ytd-transcript-segment-renderer,ytd-transcript-renderer,'+
    '[target-id="engagement-panel-searchable-transcript"],.ytp-caption-window-container,.ytp-caption-segment,'+
    '.bpx-player-subtitle-wrap,.bili-subtitle-x-subtitle-panel-major-group,[class*="DivVideoClosedCaption"]';
  const owned=new WeakSet();
  const send=m=>chrome.runtime.sendMessage(m);
  let current=null;
  function end(t,notify=true){
    if(!t||t.closed)return;
    t.closed=true;
    clearTimeout(t.timer);clearInterval(t.life);
    t.io.disconnect();t.mo.disconnect();t.events.abort();
    for(const job of t.jobs.values())job.host?.remove();
    t.jobs.clear();t.cache.clear();t.near.clear();
    if(current===t)current=null;
    if(notify)send({op:'ended',id:t.id}).catch(()=>{});
  }
  function valid(t){
    if(t.closed)return false;
    if(!chrome.runtime?.id||Date.now()>=t.until||location.href!==t.url){end(t);return false;}
    return t===current;
  }
  function readable(el) {
    if(!el.checkVisibility?.({checkOpacity:true,checkVisibilityCSS:true}))return false;
    const rect=el.getBoundingClientRect(),css=getComputedStyle(el);
    // 不读取挪出视口、裁剪为辅助文本、透明字体或缩至 1px 的内容。
    return rect.width>=2&&rect.height>=2&&rect.right>0&&rect.left<innerWidth&&
      rect.bottom>=-280&&rect.top<=innerHeight+280&&parseFloat(css.fontSize)>=3&&
      css.clip==='auto'&&css.clipPath==='none'&&
      !/^rgba\(.+,\s*0\)$/.test(css.color)&&!/^rgba\(.+,\s*0\)$/.test(css.webkitTextFillColor);
  }
  function extract(el) {
    if(!el.isConnected||el.closest(ignore)||el.isContentEditable||el.querySelector(block)||
        !el.getClientRects().length||!readable(el))return '';
    // 含编辑区、表单或禁止翻译标记的混合段整个跳过，避免把子节点文字拼进别的段落。
    for(const child of el.querySelectorAll('*')){
      // 网页自身可以伪造 data-* 标记，只有本次创建的展示节点可豁免过滤。
      if(owned.has(child)||child.tagName==='BR')continue;
      if(child.matches(ignore))return '';
      if(!child.textContent.trim())continue;
      if(!readable(child))return '';
    }
    const str=C.clean(el.innerText);
    if(str.length<2||str.length>1200||/https?:\/\/|[\w.+-]+@[\w-]+\.[a-z]{2,}/i.test(str))return '';
    return str;
  }
  function watch(t,el) {
    if(!el||t.jobs.has(el)||el.closest(ignore)||!el.matches(block)||el.querySelector(block))return;
    if(t.jobs.size>=3500)return;
    t.jobs.set(el,{source:'',done:false,host:null});
    t.io.observe(el);
  }
  function scan(t,node) {
    if(node?.nodeType!==1 || node.closest(ignore))return;
    watch(t,node);
    for(const el of node.querySelectorAll(block)){if(t.jobs.size>=3500)break;watch(t,el);}
  }
  function reset(job) {job.host?.remove();job.host=null;job.source='';job.done=false;}
  function unwatch(t,el) {
    const job=t.jobs.get(el);
    if(!job)return;
    reset(job);t.jobs.delete(el);t.near.delete(el);t.io.unobserve(el);
  }
  function mutations(t,records){
    if(!valid(t))return;
    let removed=false,changed=false;
    for(const rec of records) {
      if(rec.type==='childList' && [...rec.addedNodes,...rec.removedNodes].every(n=>owned.has(n)))continue;
      const root=rec.target.nodeType===1?rec.target:rec.target.parentElement;
      if(!root||root.closest('[data-ft-translation]'))continue;
      changed=true;
      const el=root.closest(block);
      if(el) {const job=t.jobs.get(el);if(job)reset(job);watch(t,el);}
      if(rec.type==='attributes'){
        for(const [child,job] of t.jobs)if(root.contains(child))reset(job);
        scan(t,root);
      }else{
        for(const n of rec.addedNodes)scan(t,n);
        if(rec.removedNodes.length)removed=true;
      }
    }
    if(removed)for(const el of t.jobs.keys())if(!el.isConnected)unwatch(t,el);
    if(changed)schedule(t,125);
  }
  function paint(t,el,job,text,out) {
    if(job.done||!valid(t)||!el.isConnected||extract(el)!==text)return;
    job.done=true;job.source=text;
    if(!out||C.key(out)===C.key(text))return;
    const host=document.createElement('span');
    owned.add(host);
    host.setAttribute('data-ft-translation','');host.setAttribute('translate','no');
    host.style.cssText='display:block!important;margin:.35em 0 .55em!important;text-align:inherit;line-height:1.6;white-space:normal;overflow-wrap:anywhere;';
    const inner=document.createElement('span');
    inner.lang=t.source==='en'?'zh-Hans':'en';
    inner.style.cssText='display:block;padding-inline-start:.68em;border-inline-start:2px solid #32af94;font-weight:400;font-size:.97em;color:inherit;';
    inner.textContent=out;host.attachShadow({mode:'open'}).append(inner);
    el.append(host);job.host=host;t.counts.paints++;
  }
  function schedule(t,ms=70){
    if(t.closed||t.busy||t.problem||t.timer||document.hidden)return;
    t.timer=setTimeout(()=>{t.timer=0;void pump(t);},ms);
  }
  async function pump(t) {
    if(!valid(t)||t.busy||t.problem||document.hidden)return;
    const lines=[];let size=0;
    for(const el of t.near) {
      const job=t.jobs.get(el);
      if(!job||job.done)continue;
      const text=extract(el);
      if(!text||C.language(text)!==t.source)continue;
      const value=t.cache.get(text);
      if(value!==undefined) {t.counts.hits++;paint(t,el,job,text,value);continue;}
      if(lines.includes(text))continue;
      if(lines.length>=8||size+text.length>1600)break;
      size+=text.length;lines.push(text);
    }
    if(!lines.length)return;
    t.busy=true;
    let wait=90;
    try {
      const r=await send({op:'translate',id:t.id,lines});
      if(!valid(t))return;
      if(r?.error==='busy'){wait=Math.max(220,r.wait||0);return;}
      if(!r?.ok){t.problem=r?.error||'network';return;}
      t.counts.requests++;t.counts.sent+=lines.length;t.counts.chars+=r.chars;
      t.counts.apiMs+=r.ms;t.counts.maxMs=Math.max(t.counts.maxMs,r.ms);
      lines.forEach((text,i)=>{
        t.cache.set(text,r.out[i]);
        if(t.cache.size>512)t.cache.delete(t.cache.keys().next().value);
      });
      // 发送期间 DOM 可能已更新。只把结果交给当前仍持有同一原文的段落。
      const displayed=new Set();
      for(const el of t.near){
        const job=t.jobs.get(el);
        if(!job||job.done)continue;
        const text=extract(el);
        if(!lines.includes(text))continue;
        paint(t,el,job,text,t.cache.get(text));
        if(!job.done)continue;
        if(displayed.has(text))t.counts.hits++;
        displayed.add(text);
      }
    } catch {if(!t.closed)t.problem='network';}
    finally {t.busy=false;schedule(t,wait);}
  }
  async function start() {
    if(current)return;
    const url=location.href;
    const grant=await send({op:'claim',kind:'page'}).catch(()=>null);
    if(!grant?.ok||current||location.href!==url)return;
    const t=current={...grant,url,jobs:new Map(),near:new Set(),cache:new Map(),events:new AbortController(),
      counts:{paints:0,requests:0,sent:0,chars:0,hits:0,apiMs:0,maxMs:0}};
    t.io=new IntersectionObserver(entries=>{
      if(!valid(t))return;
      for(const e of entries)if(e.isIntersecting)t.near.add(e.target);else t.near.delete(e.target);
      schedule(t);
    },{rootMargin:'280px 0px'});
    t.mo=new MutationObserver(list=>mutations(t,list));
    scan(t,document.body);
    t.mo.observe(document.documentElement,{subtree:true,childList:true,characterData:true,attributes:true,
         attributeFilter:['translate','contenteditable','hidden','aria-hidden','inert']});
    const signal=t.events.signal;
    window.addEventListener('pagehide',()=>end(t),{once:true,signal});
    document.addEventListener('visibilitychange',()=>schedule(t),{signal});
    t.life=setInterval(()=>{valid(t);},800);
  }
  chrome.runtime.onMessage.addListener((m,s,reply)=>{
    if(s.id!==chrome.runtime.id)return;
    if(m.op==='read-page'){reply({ok:true});void start();}
    if(m.op==='clear'&&current?.id===m.id){end(current,false);reply({ok:true});}
    if(m.op==='page-stats'){
      const t=current;
      reply(t?{active:true,kind:'page',source:t.source,busy:!!t.busy,error:t.problem||'',rows:t.jobs.size,
        cache:t.cache.size,...t.counts}:{active:false});
    }
  });
})();
