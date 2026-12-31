/* 网页正文仅在用户授权的顶层文档中处理。 */
(() => {
  'use strict';
  if(globalThis.__ftReaderV1)return;
  globalThis.__ftReaderV1=true;
  const C=FTCore;
  const block='body,p,h1,h2,h3,h4,h5,h6,li,blockquote,dd,dt,figcaption,td,th,summary,article,main,section,div,header,nav,aside,footer';
  const navigation='nav,[role="navigation"]';
  const shell=navigation+',header,aside,footer,[role="banner"],[role="complementary"],[role="contentinfo"]';
  const primary='main,[role="main"]';
  const preserveInline='code,.notranslate,[translate="no"]';
  const hiddenInline='[hidden],[aria-hidden="true"]';
  const skipRegion='pre,kbd,samp,script,style,noscript,textarea,form,input,button,select,option,svg,math,iframe,'+
    '[contenteditable]:not([contenteditable="false"]),[role="textbox"],[role="form"],[role="search"],label,[inert],'+
    '[data-ft-translation],[data-ft-bilingual],video,audio,#movie_player,#bilibili-player,'+
    '[data-e2e="feed-video"],[data-e2e="browse-video"],#tiktok-webapp-mobile-player-container,'+
    'transcript-segment-view-model,ytd-transcript-segment-renderer,ytd-transcript-renderer,'+
    '[target-id="engagement-panel-searchable-transcript"],.ytp-caption-window-container,.ytp-caption-segment,'+
    '.bpx-player-subtitle-wrap,.bili-subtitle-x-subtitle-panel-major-group,[class*="DivVideoClosedCaption"]';
  const ignore=[skipRegion,hiddenInline,preserveInline].join(',');
  const ahead=560;
  const sentenceSegmenter=new Intl.Segmenter(undefined,{granularity:'sentence'});
  const owned=new WeakSet();
  const link='a[href]';
  const targetMarkers=new WeakSet();
  const projectionOwners=new WeakMap();
  const send=m=>chrome.runtime.sendMessage(m);
  let current=null;

  function end(t,notify=true){
    if(!t||t.closed)return;
    t.closed=true;
    clearTimeout(t.timer);clearTimeout(t.scanTimer);clearInterval(t.life);cancelAnimationFrame(t.scrollFrame);
    t.io.disconnect();t.mo.disconnect();t.events.abort();
    for(const [el,job] of t.jobs)reset(t,el,job);
    if(t.sheet)document.adoptedStyleSheets=document.adoptedStyleSheets.filter(s=>s!==t.sheet);
    t.jobs.clear();t.cache.clear();t.near.clear();t.pending.clear();t.retries.length=0;t.scans.length=0;t.skipped.clear();
    if(current===t)current=null;
    if(notify)send({op:'ended',kind:'page',id:t.id}).catch(()=>{});
  }
  function valid(t){
    if(t.closed)return false;
    if(!chrome.runtime?.id||Date.now()>=t.until||C.pageKey(location.href,true)!==t.key){
      end(t);return false;
    }
    // 保留普通页面锚点。没有实际目标元素的片段变化也可能是 SPA 路由。
    if(location.hash!==t.hash){
      let anchor;
      try{anchor=decodeURIComponent(location.hash.slice(1));}catch{}
      if(location.hash&&(!anchor||!document.getElementById(anchor)&&!document.getElementsByName(anchor).length)){
        end(t);return false;
      }
      t.hash=location.hash;
    }
    return t===current;
  }
  function readable(el,rect=el.getBoundingClientRect()) {
    if(!el.checkVisibility({checkOpacity:true,checkVisibilityCSS:true}))return false;
    const css=getComputedStyle(el);
    return rect.width>=1&&rect.height>=2&&inView(rect)&&parseFloat(css.fontSize)>=3&&
      css.clip==='auto'&&css.clipPath==='none'&&
      !/^rgba\(.+,\s*0\)$/.test(css.color)&&!/^rgba\(.+,\s*0\)$/.test(css.webkitTextFillColor);
  }
  const immediate=t=>t?.fast&&!t.scrolled&&t.extraBatches<2&&t.display!=='source'&&!document.hidden;
  const extraMargin=()=>Math.max(ahead,2*innerHeight);
  const inView=rect=>rect.right>0&&rect.left<innerWidth&&rect.bottom>=-ahead&&
    rect.top<=innerHeight+(immediate(current)?extraMargin():ahead);
  const distance=rect=>Math.max(0,rect.top-innerHeight,-rect.bottom);
  function cleanText(text,limit=1200){
    const str=C.clean(text);
    return str.length>=2&&str.length<=limit&&!/https?:\/\/|[\w.+-]+@[\w-]+\.[a-z]{2,}/i.test(str)&&
      str.isWellFormed()?str:'';
  }
  function eligible(el){
    return el?.isConnected && !el.closest(ignore) && !el.isContentEditable;
  }
  function withinClipping(rect,el){
    let {top,right,bottom,left}=rect;
    for(let parent=el;parent&&parent!==document.documentElement;parent=parent.parentElement){
      const css=getComputedStyle(parent);
      if(css.clip!=='auto'||css.clipPath!=='none')return false;
      if(css.overflowX==='visible'&&css.overflowY==='visible')continue;
      if(!parent.offsetWidth||!parent.offsetHeight)continue;
      const box=parent.getBoundingClientRect();
      const sx=box.width/parent.offsetWidth,sy=box.height/parent.offsetHeight;
      const x=box.left+parent.clientLeft*sx,y=box.top+parent.clientTop*sy;
      if(css.overflowX!=='visible'){
        left=Math.max(left,x);right=Math.min(right,x+parent.clientWidth*sx);
      }
      if(css.overflowY!=='visible'){
        top=Math.max(top,y);bottom=Math.min(bottom,y+parent.clientHeight*sy);
      }
      if(left>=right||top>=bottom)return false;
    }
    return true;
  }
  function safeInline(t,el,includeRoot=false){
    const children=el.querySelectorAll('*');
    for(const child of includeRoot?[el,...children]:children){
      if(owned.has(child))continue;
      if(child.matches(ignore)||t.excludeSelector&&child.matches(t.excludeSelector))return false;
      if(child.tagName==='BR'||!child.textContent.trim())continue;
      const box=child.getBoundingClientRect();
      if(!readable(child,box)||includeRoot&&!withinClipping(box,child.parentElement))return false;
    }
    return true;
  }
  function inlineRuns(t,nodes){
    const parts=[];
    let pending='',sources=[];
    function flush(){
      const text=C.clean(pending);
      if(text)parts.push({text,sources});
      pending='';sources=[];
    }
    function visit(node){
      if(owned.has(node))return true;
      if(node.nodeType===3){
        if(node.data.trim()){
          // 使用文本节点自身的布局，避免把自定义组件未投影的子节点当成可见正文。
          const range=document.createRange();
          range.selectNodeContents(node);
          if(![...range.getClientRects()].some(box=>box.width>0&&box.height>0&&inView(box)&&
             withinClipping(box,node.parentElement)))return false;
          sources.push({node,parent:node.parentNode,text:node.data});
        }
        pending+=node.data;return true;
      }
      if(node.nodeType!==1)return true;
      if(t.excludeSelector&&node.matches(t.excludeSelector))return false;
      // 装饰性 SVG 只保留原节点。它的内容不进入链接的译文请求。
      if(node.matches('svg[aria-hidden="true"]:not([tabindex]):not([focusable="true"])')&&
         node.closest(link) instanceof HTMLAnchorElement)
        return !node.querySelector('foreignObject,a,script,[tabindex],[focusable="true"]')&&
          (!t.excludeSelector||!node.querySelector(t.excludeSelector));
      if(node.matches(skipRegion))return false;
      const visible=node.checkVisibility({checkOpacity:true,checkVisibilityCSS:true});
      const hiddenAnchor=node.matches('a[href^="#"]')&&(!visible||node.matches(hiddenInline));
      const literal=node.matches(preserveInline);
      if(hiddenAnchor||literal){
        // 只对可独立保护的行内节点切片。站点排除和敏感容器仍会拦截整个片段。
        if(node.querySelector(skipRegion)||t.excludeSelector&&node.querySelector(t.excludeSelector))return false;
        if(literal&&!hiddenAnchor&&(!visible||node.matches(hiddenInline)||node.querySelector(hiddenInline)||
           !readable(node)||!withinClipping(node.getBoundingClientRect(),node.parentElement)))return false;
        if(!hiddenAnchor){flush();parts.push(node);}
        return true;
      }
      if(node.matches(hiddenInline))return false;
      if(node.tagName==='BR'){flush();return true;}
      if(node.textContent.trim()&&(!readable(node)||!withinClipping(node.getBoundingClientRect(),node.parentElement)))return false;
      const anchor=node.matches(link);
      // 整页范围下独立处理导航链接，避免与同一行的搜索框或菜单按钮合为一个片段。
      if(anchor&&standaloneNavLink(t,node)){flush();return true;}
      // 单独翻译链接标签，译文才能留在站点原有的可点击节点内。
      if(anchor)flush();
      if(!Array.from(node.childNodes).every(visit))return false;
      if(anchor)flush();
      return true;
    }
    if(!nodes.every(visit))return null;
    flush();
    const text=cleanText(parts.filter(part=>part.sources).map(part=>part.text).join(' '),24000);
    return text?{text,inline:parts}:null;
  }
  function extract(t,el){
    if(!eligible(el)||el.querySelector(block)||!withinSelectors(t,el)||!readable(el))return '';
    return safeInline(t,el)?cleanText(el.innerText):'';
  }
  const hasBlock=node=>node.nodeType===1&&(node.matches(block)||node.querySelector(block));
  const inlineText=node=>node.nodeType===3&&node.data.trim()||
      node.nodeType===1&&!owned.has(node)&&!hasBlock(node)&&node.textContent.trim();
  function readRows(t,el){
    if(!eligible(el)||!inScope(t,el)||parentHandlesLink(t,el))return [];
    const rect=el.getBoundingClientRect();
    if(!readable(el,rect))return [];
    if(!el.querySelector(block)){
      if(t.jobs.get(el)?.units.get(el)?.projection)return [];
      const content=!el.matches(link)&&!el.querySelector(link)&&safeInline(t,el)?
        {text:cleanText(el.innerText,24000)}:inlineRuns(t,Array.from(el.childNodes));
      return content?.text?[{first:el,last:null,...content,distance:distance(rect),top:rect.top}]:[];
    }

    // 混排容器按块级子项划界。站点排除及敏感内容仍拦截整个行内片段。
    const rows=[];
    let nodes=[],projected=false;
    function finish(){
      const group=nodes,alreadyProjected=projected;
      nodes=[];projected=false;
      if(alreadyProjected||!group.some(inlineText))return;
      const first=group[0],last=group.at(-1),range=document.createRange();
      range.setStartBefore(first);range.setEndAfter(last);
      const box=range.getBoundingClientRect();
      // IO 观察的是整个混排容器，直属区间仍须排除被内层滚动区完全裁去的文字。
      if(!inView(box)||box.width<1||box.height<2||!withinClipping(box,el))return;
      const content=inlineRuns(t,group);
      if(content?.text)rows.push({first,last,...content,distance:distance(box),top:box.top});
    }
    for(const node of el.childNodes){
      if(targetMarkers.has(node)){projected=true;continue;}
      if(owned.has(node))continue;
      if(hasBlock(node)){finish();continue;}
      if(node.nodeType===1||node.nodeType===3)nodes.push(node);
    }
    finish();
    return rows;
  }
  function splitText(text){
    if(text.length<=1200)return [text];
    const ends=Array.from(sentenceSegmenter.segment(text),part=>part.index+part.segment.length);
    const pieces=[];
    let start=0;
    while(text.length-start>1200){
      // 末段保留足够长度，避免一个词碰巧落在切口后被当成完整术语。
      const limit=Math.min(start+1200,text.length-160);
      const min=start+480;
      let end=ends.findLast(index=>index>=min&&index<=limit);
      if(!end){
        const space=text.lastIndexOf(' ',limit);
        end=space>=min?space:limit;
        if(/[\uDC00-\uDFFF]/.test(text[end]))end--;
      }
      pieces.push(text.slice(start,end).trim());start=end;
    }
    pieces.push(text.slice(start).trim());
    return pieces;
  }
  function withinSelectors(t,el){
    return (!t.bodySelector||el.closest(t.bodySelector))&&(!t.excludeSelector||!el.closest(t.excludeSelector));
  }
  function inScope(t,el){
    if(!withinSelectors(t,el))return false;
    if(t.scope!=='main')return t.scope==='all';
    const selector=t.bodySelector||t.rootSelector;
    const landmark=selector&&el.closest(selector);
    if(selector&&!landmark)return false;
    const region=el.closest(shell);
    return !region || !!landmark && (
      landmark===region || region.contains(landmark) ||
      region.matches('header,footer') && landmark.contains(region)
    );
  }
  function updateScope(t){
    if(t.scope!=='main'||t.bodySelector)return;
    const exists=selector=>Array.from(document.querySelectorAll(selector)).some(el=>
      !el.closest(ignore) && el.checkVisibility({checkOpacity:true,checkVisibilityCSS:true}));
    const next=exists(primary)?primary:exists('article')?'article':'';
    if(next===t.rootSelector)return;
    t.rootSelector=next;
    for(const el of t.jobs.keys())if(!inScope(t,el))unwatch(t,el);
    scan(t,document.body);
  }
  function standaloneNavLink(t,el){
    return t.scope==='all'&&el instanceof HTMLAnchorElement&&el.matches(link)&&!!el.closest(navigation);
  }
  function parentHandlesLink(t,el){
    if(!el.matches('a')||standaloneNavLink(t,el))return false;
    const parent=el.parentElement?.closest(block);
    return eligible(parent)&&inScope(t,parent);
  }
  function watch(t,el) {
    if(!eligible(el)||t.jobs.has(el)||!inScope(t,el)||parentHandlesLink(t,el))return;
    if(el.querySelector(block)&&!Array.from(el.childNodes).some(inlineText))return;
    t.jobs.set(el,{units:new Map()});
    t.io.observe(el);
  }
  function seedViewport(t){
    // 浏览器恢复滚动位置时，先发现当前屏幕内的段落，再分片扫描全页。
    if(t.scope==='tools'||scrollY<innerHeight)return;
    const points=[0.24,0.50,0.76];
    for(const y of [0.12,0.36,0.61,0.85])for(const x of points){
      const el=document.elementFromPoint(innerWidth*x,innerHeight*y)?.closest(block+',a');
      if(el)watch(t,el);
    }
  }
  function scan(t,node) {
    if(t.scope==='tools'||node?.nodeType!==1||node.closest(ignore)||
       t.excludeSelector&&node.closest(t.excludeSelector))return;
    const selector=block+',a';
    if(node.matches(selector))watch(t,node);
    const nodes=node.querySelectorAll(selector);
    if(!nodes.length)return;
    t.scans.push(nodes.values());
    if(!t.scanTimer)scanSlice(t);
  }
  function scanSlice(t){
    t.scanTimer=0;
    if(!valid(t))return;
    // 分片注册观察，长页面的末尾也能进入视口调度。
    for(let i=0;t.scans.length&&i<220;){
      const item=t.scans[0].next();
      if(item.done)t.scans.shift();
      else{watch(t,item.value);i++;}
    }
    if(t.scans.length)t.scanTimer=setTimeout(()=>scanSlice(t),0);
  }
  function reset(t,el,job) {
    for(const unit of job.units.values()){
      clearProjection(t,unit);
      unit.host?.remove();
    }
    if(el.hasAttribute(t.marker))el.removeAttribute(t.marker);
    job.units.clear();
  }
  function unwatch(t,el) {
    const job=t.jobs.get(el);
    if(!job)return;
    reset(t,el,job);t.jobs.delete(el);t.near.delete(el);t.io.unobserve(el);
  }
  function mutations(t,records){
    if(!valid(t))return;
    const changed=new Set(),added=new Set(),removed=new Set(),attributes=new Set();
    for(const rec of records) {
      if(rec.type==='childList')for(const node of rec.removedNodes){
        const parent=projectionOwners.get(node);
        if(parent)changed.add(parent);
      }
      if(rec.type==='childList' && [...rec.addedNodes,...rec.removedNodes].every(n=>owned.has(n))){
        if(![...(t.jobs.get(rec.target)?.units.values()||[])].some(unit=>unit.host&&!unit.host.isConnected))continue;
      }
      const root=rec.target.nodeType===1?rec.target:rec.target.parentElement;
      if(!root||root.closest('[data-ft-translation]'))continue;
      const el=root.closest(block+',a');
      if(el)changed.add(el);
      if(el?.matches('a')){
        const parent=el.parentElement?.closest(block);
        if(parent)changed.add(parent);
      }
      if(rec.type==='attributes')attributes.add(root);
      else if(rec.type==='childList'){
        for(const n of rec.addedNodes)if(n.nodeType===1&&!owned.has(n))added.add(n);
        for(const n of rec.removedNodes)if(n.nodeType===1&&!owned.has(n))removed.add(n);
      }
    }
    const structure=added.size||removed.size||attributes.size;
    if(!changed.size&&!structure)return;
    if(structure)updateScope(t);
    t.tools.check();
    for(const el of changed){
      const job=t.jobs.get(el);
      if(job)reset(t,el,job);
      if(!eligible(el))unwatch(t,el);else watch(t,el);
    }
    // 只重查变动子树。样式变化和虚拟列表的增删不遍历全页任务。
    if(t.scope!=='tools'){
      for(const node of new Set([...removed,...attributes])){
        for(const el of [node,...node.querySelectorAll(block+',a')]){
          const job=t.jobs.get(el);
          if(!job)continue;
          if(!eligible(el)||!inScope(t,el))unwatch(t,el);else reset(t,el,job);
        }
      }
      for(const node of new Set([...added,...attributes]))scan(t,node);
    }
    schedule(t,45);
  }
  function changeProjection(t,edit){
    const external=t.mo.takeRecords(),moved=new Map();
    edit((node,from,to)=>moved.set(node,[from,to]));
    // 只识别本次搬动的源文字和自有节点，其余网页变动照常复核。
    for(const record of t.mo.takeRecords()){
      if(record.type!=='childList'||![...record.addedNodes,...record.removedNodes].every(node=>
        owned.has(node)||moved.get(node)?.includes(record.target)))external.push(record);
    }
    if(external.length)queueMicrotask(()=>mutations(t,external));
  }
  function clearProjection(t,unit){
    const projection=unit.projection;
    if(!projection)return;
    unit.projection=null;
    changeProjection(t,move=>{
      for(const {wrapper,target} of projection.runs){
        target?.remove();
        if(!wrapper.parentNode)continue;
        const children=[...wrapper.childNodes];
        for(const child of children)move(child,wrapper,wrapper.parentNode);
        // 站点更新后只解开仍存在的包装，保留包装中当前的节点。
        wrapper.replaceWith(...children);
      }
      projection.marker.remove();
    });
  }
  function project(t,el,unit){
    if(unit.projection||!unit.target?.length||!eligible(el)||!inScope(t,el))return;
    if(unit.last&&unit.first.parentNode!==el)return;
    for(const run of unit.target)for(const {node,parent,text} of run.sources){
      const current=node.parentElement;
      if(node.parentNode!==parent||node.data!==text||!el.contains(node)||!eligible(current)||
         !withinSelectors(t,current)||!current.checkVisibility({checkOpacity:true,checkVisibilityCSS:true}))return;
    }
    const marker=document.createComment('ft-target');
    owned.add(marker);targetMarkers.add(marker);projectionOwners.set(marker,el);
    const projection=unit.projection={marker,runs:[]};
    changeProjection(t,move=>{
      el.insertBefore(marker,unit.last?unit.first:el.firstChild);
      for(const run of unit.target){
        const first=run.sources[0].node,last=run.sources.at(-1).node;
        const translation=document.createElement('span');
        translation.setAttribute('data-ft-translation','');
        translation.setAttribute('translate','no');
        translation.lang=t.source==='en'?'zh-Hans':'en';
        if(first.parentElement.closest(link))translation.style.pointerEvents='none';
        translation.textContent=(/^\s/u.test(first.data)?' ':'')+run.value+(/\s$/u.test(last.data)?' ':'');
        owned.add(translation);projectionOwners.set(translation,el);
        first.before(translation);
        for(const {node,parent} of run.sources){
          const wrapper=document.createElement('span');
          wrapper.hidden=true;
          wrapper.style.setProperty('display','none','important');
          owned.add(wrapper);projectionOwners.set(wrapper,el);
          node.before(wrapper);
          move(node,parent,wrapper);
          wrapper.append(node);
          projection.runs.push({wrapper,target:node===first?translation:null});
        }
      }
    });
  }
  function display(t,el,unit){
    const target=t.display==='target';
    unit.host.style.setProperty('display',t.display==='source'||unit.inline&&target?'none':'block','important');
    if(unit.inline){
      if(target)project(t,el,unit);
      else clearProjection(t,unit);
    }else el.toggleAttribute(t.marker,target);
  }
  function setDisplay(t,mode){
    if(mode===t.display&&(mode!=='target'||t.sheet))return;
    t.display=mode;
    if(mode==='target'&&!t.sheet){
      // 保持站点原节点和事件绑定。用本次会话的属性标记临时隐藏源文字。
      const mark='['+t.marker+']';
      t.sheet=new CSSStyleSheet();
      t.sheet.replaceSync(mark+'{font-size:0!important;line-height:0!important}'+
        mark+'>:not([data-ft-translation]),'+mark+'::before,'+mark+'::after{display:none!important}');
      document.adoptedStyleSheets=[...document.adoptedStyleSheets,t.sheet];
    }
    for(const [el,job] of t.jobs)for(const unit of job.units.values())if(unit.host)display(t,el,unit);
    t.tools.close();
    schedule(t,0);
  }
  function writeTranslation(inner,value,layout){
    if(!layout){inner.textContent=value;return;}
    for(const part of layout){
      if(typeof part==='string'){
        if(inner.hasChildNodes())inner.append(' ');
        inner.append(part);
      }else if(part.localName==='code'&&!part.firstElementChild&&readable(part)&&
               withinClipping(part.getBoundingClientRect(),part.parentElement)){
        // 仅在译文旁本地恢复可见纯文本代码，正文和缓存均未包含这个字面量。
        const code=document.createElement('code');
        code.textContent=part.textContent;
        if(inner.hasChildNodes())inner.append(' ');
        inner.append(code);
      }
    }
  }
  function paint(t,el,unit,{value,term,layout,target}) {
    if(unit.done||!valid(t))return;
    unit.done=true;
    // 用户可以显式指定大小写或标点，在线译文继续复用原有的同文抑制。
    if(term?value===unit.text:C.key(value)===C.key(unit.text))return;
    const host=document.createElement('span');
    owned.add(host);
    host.setAttribute('data-ft-translation','');host.setAttribute('translate','no');
    const font=parseFloat(getComputedStyle(el).fontSize);
    host.style.cssText='margin:.35em 0 .55em!important;text-align:inherit;line-height:1.6;white-space:normal;overflow-wrap:anywhere;font-size:'+font+'px!important;';
    const inner=document.createElement('span');
    inner.lang=t.source==='en'?'zh-Hans':'en';
    inner.style.cssText='display:block;padding-inline-start:.68em;border-inline-start:2px solid #32af94;font-weight:400;font-size:.97em;color:inherit;';
    writeTranslation(inner,value,layout);
    host.attachShadow({mode:'open'}).append(inner);
    if(unit.last){
      host.setAttribute('data-ft-mixed','');
      unit.last.after(host);
    }else el.append(host);
    unit.host=host;unit.target=target;display(t,el,unit);t.counts.paints++;
  }
  function schedule(t,ms=0){
    if(t.closed||t.busy>=2)return;
    const now=performance.now(),wake=Math.max(now+ms,t.resumeAt||0);
    if(t.timer&&wake>=t.wakeAt)return;
    clearTimeout(t.timer);
    t.wakeAt=wake;
    t.timer=setTimeout(()=>{t.timer=0;void pump(t);},wake-now);
  }
  function cached(t,text){
    const value=t.cache.get(text);
    if(value!==undefined){t.cache.delete(text);t.cache.set(text,value);}
    return value;
  }
  function remember(t,text,value,term){
    t.cache.set(text,{value,term});
    t.cacheUnits+=text.length+value.length;
    while(t.cache.size>1024||t.cacheUnits>262144){
      const [oldText,oldValue]=t.cache.entries().next().value;
      t.cache.delete(oldText);
      t.cacheUnits-=oldText.length+oldValue.value.length;
    }
  }
  function sameInlinePart(previous,current){
    if(previous===current)return true;
    return previous?.sources&&current.sources&&previous.text===current.text&&
      previous.sources.length===current.sources.length&&current.sources.every((source,i)=>
        source.node===previous.sources[i].node&&source.parent===previous.sources[i].parent&&
        source.text===previous.sources[i].text);
  }
  function liveUnits(t,el,job,rows=readRows(t,el)){
    return rows.filter(row=>C.language(row.text)===t.source).map(row=>{
      let unit=job.units.get(row.first);
      const inlineChanged=unit?.inline?.length!==row.inline?.length||
        row.inline?.some((part,i)=>!sameInlinePart(unit.inline[i],part));
      if(unit?.text!==row.text||unit.last!==row.last||inlineChanged){
        if(unit){clearProjection(t,unit);unit.host?.remove();}
        const inline=row.inline?.map(part=>part.sources?{...part,pieces:splitText(part.text)}:part);
        const pieces=inline?inline.flatMap(part=>part.pieces||[]):splitText(row.text);
        unit={...row,inline,pieces,remote:pieces.filter(line=>C.language(line)===t.source),done:false,host:null};
        job.units.set(row.first,unit);
      }
      unit.distance=row.distance;unit.top=row.top;
      return unit;
    });
  }
  function completed(t,unit){
    if(!unit.remote.length||unit.remote.some(line=>!t.cache.has(line)))return null;
    if(!unit.inline&&unit.pieces.length===1)return cached(t,unit.text);
    const join=t.source==='en'?'':' ';
    const hasTerm=line=>!!t.cache.get(line)?.term;
    const term=unit.remote.some(hasTerm);
    const translate=line=>unit.remote.includes(line)?cached(t,line).value:line;
    if(unit.inline){
      const target=[],layout=unit.inline.map(part=>{
        if(!part.sources)return part;
        const value=part.pieces.map(translate).join(join);
        if(part.pieces.some(hasTerm)?value!==part.text:C.key(value)!==C.key(part.text))target.push({...part,value});
        return value;
      });
      return {value:layout.filter(part=>typeof part==='string').join(' '),term,layout,target};
    }
    return {value:unit.pieces.map(translate).join(join),term};
  }
  function candidates(t){
    if(t.problem||t.display==='source')return [];
    const items=new Map();
    for(const el of t.near){
      const job=t.jobs.get(el);
      if(!job||job.units.get(el)?.done)continue;
      for(const unit of liveUnits(t,el,job)){
        if(unit.done||unit.remote.some(line=>t.skipped.has(line)))continue;
        const value=completed(t,unit);
        if(value){t.counts.hits++;paint(t,el,unit,value);continue;}
        for(const line of unit.remote){
          if(t.cache.has(line)||t.pending.has(line))continue;
          const item=items.get(line);
          const targets=item?.targets||new Set();
          targets.add(el);
          if(!item||unit.distance<item.distance||unit.distance===item.distance&&unit.top<item.top)
            items.set(line,{line,distance:unit.distance,top:unit.top,targets});
        }
      }
    }
    return [...items.values()].sort((a,b)=>a.distance-b.distance||a.top-b.top);
  }
  function nextBatch(t){
    let quick=t.quick;
    if(quick&&!quick.valid()){t.quick=null;quick=null;}
    if(quick){
      const value=cached(t,quick.text);
      if(value!==undefined || t.problem || t.skipped.has(quick.text)){
        if(value!==undefined)t.counts.hits++;
        t.quick=null;
        quick.show(value?.value,t.problem);
      }else if(!t.pending.has(quick.text)){
        const index=t.retries.findIndex(r=>r.includes(quick.text));
        if(index>=0)takeRetry(t,index,new Set([quick.text]));
        return {lines:[quick.text],quick,retry:index>=0};
      }
    }
    const available=candidates(t);
    const visible=available.filter(item=>!item.distance);
    const prefetch=!visible.length;
    if(!available.length||prefetch&&[...t.batches.values()].some(batch=>batch.prefetch))return null;
    // 短页能放进一个原有批次时一起送译。长页保持可见段落优先，只留一个预取批次在途。
    const shortPage=immediate(t)&&visible.length&&t.request===0&&!t.scans.length&&
      document.scrollingElement?.scrollHeight<=3*innerHeight+2&&
      available.length<=8&&available.reduce((size,item)=>size+item.line.length,0)<=1600;
    const ordered=prefetch||shortPage?available:visible;
    const texts=new Set(ordered.map(item=>item.line));
    const index=t.retries.findIndex(rows=>rows.some(line=>texts.has(line)));
    const batch=index>=0?takeRetry(t,index,texts):{lines:[]};
    if(index<0){
      let size=0;
      for(const {line} of ordered){
        if(batch.lines.length===8)break;
        if(size+line.length>1600)continue;
        size+=line.length;batch.lines.push(line);
      }
    }
    const used=new Set(batch.lines);
    batch.targets=new Set(ordered.filter(item=>used.has(item.line)).flatMap(item=>[...item.targets]));
    batch.prefetch=prefetch;
    batch.extended=ordered.some(item=>used.has(item.line)&&item.distance>ahead);
    return batch;
  }
  function takeRetry(t,index,texts){
    const retry=t.retries[index];
    const lines=retry.filter(s=>texts.has(s));
    const offscreen=retry.filter(s=>!texts.has(s));
    t.retries.splice(index,1,...(offscreen.length?[offscreen]:[]));
    return {lines,retry:true};
  }
  function batchValid(t,batch){
    if(!batch||!valid(t))return false;
    if(t.floating&&document.hidden)return false;
    if(batch.quick)return batch.quick.valid();
    if(t.display==='source')return false;
    const remaining=new Set(batch.lines);
    for(const el of batch.targets){
      const job=t.jobs.get(el);
      if(!job||!t.near.has(el))continue;
      for(const unit of liveUnits(t,el,job))for(const line of unit.remote)remaining.delete(line);
      if(!remaining.size)return true;
    }
    return false;
  }
  async function pump(t) {
    if(!valid(t)||t.busy>=2||t.floating&&document.hidden)return;
    const batch=nextBatch(t);
    if(!batch)return;
    const {lines}=batch,request=++t.request;
    t.batches.set(request,batch);
    for(const line of lines)t.pending.add(line);
    t.busy++;schedule(t,0);
    let wait=0,countExtra=false;
    try {
      const r=await send({op:'translate',kind:'page',id:t.id,request,lines,quick:!!batch.quick});
      if(!valid(t))return;
      if(r?.error==='off'){end(t,false);return;}
      if(r?.error==='stale'){
        if(batch.retry)t.retries.unshift(lines);
        return;
      }
      if(r?.error==='busy'){
        if(batch.retry)t.retries.unshift(lines);
        wait=Math.max(80,r.wait||0);t.resumeAt=performance.now()+wait;return;
      }
      countExtra=batch.extended;
      // 只拆分服务明确拒收的批次。超时、坏回包和成功响应中的缺项都可能已送达。
      const rejected=r?.rejected||[];
      if(rejected.length){
        const mid=Math.ceil(rejected.length/2);
        t.retries.unshift(rejected.slice(0,mid),rejected.slice(mid));
      }
      const error=r?.error||r?.partialError;
      if(!r?.ok&&!['format','page-rejected'].includes(error)){t.problem=error||'network';return;}
      if(r?.remoteOk){
        t.counts.requests++;t.counts.sent+=r.remoteRows;t.counts.chars+=r.chars;
        t.counts.apiMs+=r.ms;t.counts.maxMs=Math.max(t.counts.maxMs,r.ms);
      }
      t.counts.terms+=r?.terms||0;
      lines.forEach((text,i)=>{
        const value=r?.out?.[i];
        if(value){remember(t,text,value,r.termRows[i]);return;}
        if(rejected.includes(text))return;
        if(!t.skipped.has(text)){t.skipped.add(text);t.counts.skipped++;}
      });
      if(error&&!['format','page-rejected'].includes(error))t.problem=error;
      // 回填前重新提取同一位置，任何片段改动都需要与完整的新段落重新配对。
      if(t.display!=='source'&&!batch.quick){
        const fresh=new Set(lines),displayed=new Set();
        for(const el of batch.targets){
          const job=t.jobs.get(el);
          if(!job||!t.near.has(el))continue;
          for(const unit of liveUnits(t,el,job)){
            if(unit.done||!unit.remote.some(line=>fresh.has(line)))continue;
            const value=completed(t,unit);
            if(!value)continue;
            paint(t,el,unit,value);
            if(displayed.has(unit.text))t.counts.hits++;
            displayed.add(unit.text);
          }
        }
      }
    } catch {if(!t.closed)t.problem='network';}
    finally {
      if(countExtra)t.extraBatches++;
      t.batches.delete(request);
      for(const line of lines)t.pending.delete(line);
      t.busy--;schedule(t,wait);
    }
  }
  function start(grant) {
    const key=C.pageKey(location.href,true),hash=location.hash;
    if(!grant?.ok||!key)return false;
    if(current?.id===grant.id)return true;
    if(current)end(current,false);
    const t=current={...grant,key,hash,rootSelector:'',marker:'data-ft-reader-'+crypto.getRandomValues(new Uint32Array(2)).join('-'),
      jobs:new Map(),near:new Set(),cache:new Map(),cacheUnits:0,events:new AbortController(),scans:[],
      bodySelector:grant.bodySelectors.join(','),excludeSelector:grant.excludeSelectors.join(','),
      pending:new Set(),batches:new Map(),request:0,skipped:new Set(),retries:[],busy:0,
      extraBatches:0,initialY:scrollY,scrolled:false,
      counts:{paints:0,requests:0,sent:0,chars:0,hits:0,terms:0,apiMs:0,maxMs:0,skipped:0}};
    t.io=new IntersectionObserver(entries=>{
      if(!valid(t))return;
      for(const e of entries)if(e.isIntersecting)t.near.add(e.target);else t.near.delete(e.target);
      schedule(t,0);
    },{rootMargin:ahead+'px 0px '+(t.fast?extraMargin():ahead)+'px'});
    t.tools=FTPageTools({
      signal:t.events.signal, own:node=>owned.add(node), active:()=>valid(t)&&!document.hidden,
      blockFor:node=>node?.closest(block+',a'),
      text:el=>extract(t,el), clean:text=>{const value=cleanText(text);return C.language(value)===t.source?value:'';},
      request:quick=>{t.quick=quick;schedule(t,0);},
      lang:t.source==='en'?'zh-Hans':'en'
    });
    // 从弹窗直接选择仅译文时，也要创建只作用于本轮会话的原文隐藏样式。
    if(t.display==='target')setDisplay(t,'target');
    t.mo=new MutationObserver(list=>mutations(t,list));
    updateScope(t);
    seedViewport(t);
    if(!t.rootSelector)scan(t,document.body);
    t.mo.observe(document,{subtree:true,childList:true,characterData:true,attributes:true,
         attributeFilter:['id','class','style','role','href','translate','contenteditable','hidden','aria-hidden','inert']});
    const signal=t.events.signal;
    window.addEventListener('pagehide',()=>end(t),{once:true,signal});
    window.addEventListener('hashchange',()=>valid(t),{signal});
    window.navigation?.addEventListener('currententrychange',()=>valid(t),{signal});
    document.addEventListener('visibilitychange',()=>schedule(t),{signal});
    document.addEventListener('scroll',()=>{
      if(t.scrollFrame)return;
      t.scrollFrame=requestAnimationFrame(()=>{
        t.scrollFrame=0;
        if(t.fast&&Math.abs(scrollY-t.initialY)>80)t.scrolled=true;
        schedule(t);
      });
    },{signal,capture:true,passive:true});
    t.life=setInterval(()=>{valid(t);},800);
    return true;
  }
  chrome.runtime.onMessage.addListener((m,s,reply)=>{
    if(s.id!==chrome.runtime.id)return;
    if(m.op==='read-page')reply({ok:start(m.grant)});
    if(m.op==='clear'&&current?.id===m.id){end(current,false);reply({ok:true});}
    if(m.op==='page-display'&&current?.id===m.id&&valid(current)){
      setDisplay(current,m.display);reply({ok:true});
    }
    if(m.op==='page-valid'){
      const t=current;
      reply({ok:!!t&&t.id===m.id&&batchValid(t,t.batches.get(m.request))});
    }
    if(m.op==='page-stats'){
      const t=current;
      reply(t&&valid(t)?{active:true,kind:'page',source:t.source,scope:t.scope,display:t.display,
        bodyMissing:!!t.bodySelector&&!document.querySelector(t.bodySelector),
        busy:!!t.busy,error:t.problem||'',rows:t.jobs.size,cache:t.cache.size,...t.counts}:{active:false});
    }
  });
})();
