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
  const controlText='label,button,legend,[role="button"],[role="tab"],[role="menuitem"]';
  const formRegion='form,[role="form"],[role="search"]';
  const hiddenOptions='[role="listbox"],[role="option"],datalist,[aria-live]:not([aria-live="off"])';
  const protectedRegion='pre,kbd,samp,script,style,noscript,textarea,select,option,math,iframe,'+
    '[contenteditable]:not([contenteditable="false"]),[role="textbox"],[inert],'+hiddenOptions+','+
    '[data-ft-translation],[data-ft-bilingual],video,audio,#movie_player,#bilibili-player,'+
    // TikTok 的视频卡片还包含作者、描述和按钮。只排除媒体和原生字幕节点。
    'transcript-segment-view-model,ytd-transcript-segment-renderer,ytd-transcript-renderer,'+
    '[target-id="engagement-panel-searchable-transcript"],.ytp-caption-window-container,.ytp-caption-segment,'+
    '.bpx-player-subtitle-wrap,.bili-subtitle-x-subtitle-panel-major-group,[class*="DivVideoClosedCaption"],'+
    '[data-e2e="video-closed-caption"],.imt-caption-container,#immersive-translate-caption-window';
  const svgDefinitions='defs,symbol,clipPath,mask,pattern,marker,filter,foreignObject';
  const interfaceRegion=[protectedRegion,hiddenInline,preserveInline,svgDefinitions].join(',');
  const skipRegion=[protectedRegion,'input,svg',formRegion,controlText].join(',');
  const ignore=[skipRegion,hiddenInline,preserveInline].join(',');
  const interfaceSelector=controlText+',input[placeholder],svg text';
  const contentSelector=block+',a';
  const fullPageSelector=contentSelector+','+interfaceSelector;
  const sensitiveField='input:is([type="password"],[type="email"],[type="tel"],[type="file"],'+
    '[autocomplete]:not([autocomplete="on"]):not([autocomplete="off"])),textarea,[contenteditable]:not([contenteditable="false"])';
  const ahead=560;
  const sentenceSegmenter=new Intl.Segmenter(undefined,{granularity:'sentence'});
  const owned=new WeakSet();
  const link='a[href]';
  const targetMarkers=new WeakSet();
  const projectionOwners=new WeakMap();
  const send=C.sendContentMessage;
  let current=null;

  function end(t,notify=true){
    if(!t||t.closed)return;
    t.closed=true;
    clearTimeout(t.timer);clearTimeout(t.scanTimer);clearInterval(t.life);cancelAnimationFrame(t.scrollFrame);
    t.io.disconnect();t.mo.disconnect();t.events.abort();
    for(const [el,job] of t.jobs)reset(t,el,job);
    if(t.sheet)document.adoptedStyleSheets=document.adoptedStyleSheets.filter(s=>s!==t.sheet);
    t.jobs.clear();t.cache.clear();t.near.clear();t.pending.clear();t.retries.length=0;t.scans.length=0;t.skipped.clear();
    t.assembly=null;
    if(current===t)current=null;
    if(notify&&chrome.runtime?.id)send({op:'ended',kind:'page',id:t.id}).catch(()=>{});
  }
  function valid(t){
    if(t.closed)return false;
    if(!chrome.runtime?.id||C.pageKey(location.href,true)!==t.key){
      end(t,!t.followNavigation);return false;
    }
    // 保留普通页面锚点。没有实际目标元素的片段变化也可能是 SPA 路由。
    if(location.hash!==t.hash){
      let anchor;
      try{anchor=decodeURIComponent(location.hash.slice(1));}catch{}
      if(location.hash&&(!anchor||anchor.toLowerCase()!=='top'&&
         !document.getElementById(anchor)&&!document.getElementsByName(anchor).length)){
        end(t,!t.followNavigation);return false;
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
  function inlineRuns(t,nodes,kind=''){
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
          const boxes=kind==='svg'? [node.parentElement.getBoundingClientRect()]:range.getClientRects();
          if(![...boxes].some(box=>box.width>0&&box.height>0&&inView(box)&&
             withinClipping(box,node.parentElement)))return false;
          sources.push({node,parent:node.parentNode,text:node.data});
        }
        pending+=node.data;return true;
      }
      if(node.nodeType!==1)return true;
      if(t.excludeSelector&&node.matches(t.excludeSelector))return false;
      if(!kind&&t.scope==='all'&&(node.matches(formRegion)||interfaceKind(t,node))){flush();return true;}
      if(kind&&node.matches(hiddenInline))return true;
      // 一些站点按钮的纯矢量图标没有可访问性标记。只跳过无文本或明确不可聚焦且没有交互后代的装饰图标。
      if(node.matches('svg:not([tabindex]):not([focusable="true"])')&&
         (kind==='control'||node.closest(link) instanceof HTMLAnchorElement)){
        const unlabelledIcon=kind==='control'&&!node.textContent.trim()&&!node.matches('[aria-label],[aria-labelledby],[aria-describedby]');
        const vectorIcon=(node.matches('[focusable="false"]')||unlabelledIcon)&&
          node.matches(':is(:not([role]),[role="img"],[role="presentation"],[role="none"])')&&
          !node.querySelector(':not(g,path,circle,ellipse,rect,line,polyline,polygon,title,desc,defs,clipPath,mask,linearGradient,radialGradient,stop),'+
            '[role="button"],[role="link"],[contenteditable]');
        if(node.matches('[aria-hidden="true"]')||vectorIcon)
          return !node.querySelector('foreignObject,a,script,[tabindex],[focusable="true"]')&&
            (!t.excludeSelector||!node.querySelector(t.excludeSelector));
      }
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
    const text=cleanText(parts.filter(part=>part.sources).map(part=>part.text).join(' '),Infinity);
    return text?{text,inline:parts}:null;
  }
  function extract(t,el){
    if(!eligible(el)||el.querySelector(block)||!withinSelectors(t,el)||!readable(el))return '';
    return safeInline(t,el)?cleanText(el.innerText,Infinity):'';
  }
  const hasBlock=node=>node.nodeType===1&&(node.matches(block)||node.querySelector(block));
  const inlineText=node=>node.nodeType===3&&node.data.trim()||
      node.nodeType===1&&!owned.has(node)&&!hasBlock(node)&&node.textContent.trim();
  function readRows(t,el){
    const kind=interfaceKind(t,el);
    if(!inScope(t,el)||!kind&&(!eligible(el)||parentHandlesLink(t,el)))return [];
    const rect=el.getBoundingClientRect();
    if(!readable(el,rect))return [];
    const position={first:el,last:null,distance:distance(rect),top:rect.top};
    if(kind){
      if(!withinClipping(rect,el.parentElement)||t.jobs.get(el)?.units.get(el)?.interfaceApplied)return [];
      if(kind==='placeholder'){
        if(!el.matches(':placeholder-shown'))return [];
        const placeholder=el.getAttribute('placeholder'),text=cleanText(placeholder);
        return text?[{...position,kind,placeholder,text}]:[];
      }
      const content=inlineRuns(t,Array.from(el.childNodes),kind);
      return content?.text?[{...position,kind,...content}]:[];
    }
    if(!el.querySelector(block)){
      if(t.jobs.get(el)?.units.get(el)?.projection)return [];
      const content=!el.matches(link)&&!el.querySelector(link)&&safeInline(t,el)?
        {text:cleanText(el.innerText,Infinity)}:inlineRuns(t,Array.from(el.childNodes));
      return content?.text?[{...position,...content}]:[];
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
    const boundaries=sentenceSegmenter.segment(text)[Symbol.iterator]();
    let boundary=boundaries.next();
    const pieces=[];
    let start=0;
    while(text.length-start>1200){
      // 末段保留足够长度，避免一个词碰巧落在切口后被当成完整术语。
      const limit=Math.min(start+1200,text.length-160);
      const min=start+480;
      let end=0;
      while(!boundary.done){
        const index=boundary.value.index+boundary.value.segment.length;
        if(index>limit)break;
        if(index>=min)end=index;
        boundary=boundaries.next();
      }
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
  const scanSelector=t=>t.scope==='all'?fullPageSelector:contentSelector;
  function isSearchForm(form){
    const native=form instanceof HTMLFormElement;
    if(form.querySelector(sensitiveField)||native&&Array.from(form.elements).some(el=>el.matches(sensitiveField)))return false;
    if(form.closest('[role="search"]')||form.querySelector('input[type="search"],input[role="searchbox"]'))return true;
    if(!native||!form.hasAttribute('action'))return false;
    try{
      const url=new URL(form.action,location.href);
      return url.origin===location.origin&&/(?:^|\/)search(?:[/-]|$)/i.test(url.pathname);
    }catch{return false;}
  }
  function interfaceKind(t,el){
    if(t.scope!=='all'||!el?.isConnected||!el.matches(interfaceSelector)||el.closest(interfaceRegion))return '';
    const form=el.form||el.control?.form||el.closest(formRegion);
    if(form&&!isSearchForm(form))return '';
    if(el instanceof SVGTextElement)return 'svg';
    if(el.closest('svg'))return '';
    if(!el.matches('input'))return el.control?.matches(sensitiveField)?'':'control';
    // 只读页面给出的可见占位文字。不会读取输入值或采集自动补全选项。
    const search=el.matches('input[type="search"],input[role="searchbox"]');
    return (search||form&&el.matches('input[type="text"],input:not([type])'))&&
      !el.matches(sensitiveField)?'placeholder':'';
  }
  const canWatch=(t,el)=>eligible(el)||!!interfaceKind(t,el);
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
    if(t.jobs.has(el)||!inScope(t,el))return;
    if(!interfaceKind(t,el)&&(!eligible(el)||parentHandlesLink(t,el)||
       el.querySelector(block)&&!Array.from(el.childNodes).some(inlineText)))return;
    t.jobs.set(el,{units:new Map()});
    t.io.observe(el);
  }
  function seedViewport(t){
    // 浏览器恢复滚动位置时，先发现当前屏幕内的段落，再分片扫描全页。
    if(t.scope==='tools'||scrollY<innerHeight)return;
    const points=[0.24,0.50,0.76];
    for(const y of [0.12,0.36,0.61,0.85])for(const x of points){
      const el=document.elementFromPoint(innerWidth*x,innerHeight*y)?.closest(scanSelector(t));
      if(el)watch(t,el);
    }
  }
  function scan(t,node) {
    if(t.scope==='tools'||node?.nodeType!==1||t.excludeSelector&&node.closest(t.excludeSelector)||
       node.closest(ignore)&&!(t.scope==='all'&&(node.matches(formRegion+',svg')||interfaceKind(t,node))))return;
    const selector=scanSelector(t);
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
    if(t.assembly?.el===el)t.assembly=null;
    for(const unit of job.units.values()){
      clearProjection(t,unit);
      restoreInterface(t,unit);
      unit.host?.remove();
    }
    if(el.hasAttribute(t.marker))el.removeAttribute(t.marker);
    el.removeAttribute(t.clampMarker);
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
      const el=root.closest(scanSelector(t));
      if(el)changed.add(el);
      if(el?.matches('a')){
        const parent=el.parentElement?.closest(block);
        if(parent)changed.add(parent);
      }
      if(rec.type==='attributes'){
        attributes.add(root);
        if(t.scope==='all'&&['type','autocomplete','role','action'].includes(rec.attributeName)){
          const form=root.form||root.closest(formRegion);
          if(form)attributes.add(form);
        }
      }
      else if(rec.type==='childList'){
        if(t.scope==='all'&&[...rec.addedNodes,...rec.removedNodes].some(n=>n.nodeType===1&&
           (n.matches(sensitiveField)||n.querySelector(sensitiveField)))){
          const form=root.closest(formRegion);
          if(form)attributes.add(form);
        }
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
      if(!canWatch(t,el))unwatch(t,el);else watch(t,el);
    }
    // 只重查变动子树。样式变化和虚拟列表的增删不遍历全页任务。
    if(t.scope!=='tools'){
      for(const node of new Set([...removed,...attributes])){
        for(const el of [node,...node.querySelectorAll(scanSelector(t))]){
          const job=t.jobs.get(el);
          if(!job)continue;
          if(!canWatch(t,el)||!inScope(t,el))unwatch(t,el);else reset(t,el,job);
        }
      }
      for(const node of new Set([...added,...attributes]))scan(t,node);
    }
    schedule(t,45);
  }
  function changeProjection(t,edit){
    const external=t.mo.takeRecords(),moved=new Map(),written=new Map();
    edit((node,from,to)=>moved.set(node,[from,to]),(node,attr,value)=>{
      written.set(node,attr);
      if(attr)node.setAttribute(attr,value);
      else node.data=value;
    });
    // 只忽略本轮回填的改动。站点自己的文字或者结构变化仍重新复核。
    for(const record of t.mo.takeRecords()){
      if(written.has(record.target)&&written.get(record.target)===record.attributeName&&record.type!=='childList')continue;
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
        translation.lang=C.languageTag(t.target);
        translation.dir='auto';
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
  const interfaceValue=({node,attr})=>attr?node.getAttribute(attr):node.data;
  function restoreInterface(t,unit){
    if(!unit.interfaceApplied)return;
    const parts=unit.interfaceApplied;
    unit.interfaceApplied=null;
    changeProjection(t,(_,write)=>{
      for(const part of parts)if(interfaceValue(part)===part.translated)write(part.node,part.attr,part.source);
    });
  }
  function displayInterface(t,el,unit){
    if(t.display==='source'){restoreInterface(t,unit);return;}
    if(unit.interfaceApplied||interfaceKind(t,el)!==unit.kind||!inScope(t,el))return;
    let parts;
    if(unit.kind==='placeholder'){
      if(!el.matches(':placeholder-shown'))return;
      parts=[{node:el,attr:'placeholder',source:unit.placeholder,translated:unit.interfaceTranslation}];
    }else{
      parts=unit.target.flatMap(run=>run.sources.map(({node,parent,text},index)=>({
        node,parent,attr:null,source:text,
        translated:(text.match(/^\s*/u)[0])+(index===0?run.value:'')+(text.match(/\s*$/u)[0])
      })));
    }
    if(!parts.length||parts.some(part=>interfaceValue(part)!==part.source||
       part.parent&&(part.node.parentNode!==part.parent||!el.contains(part.node))))return;
    unit.interfaceApplied=parts;
    // 操作控件在双语与仅译文模式都显示短译文，不替换控件、属性值或事件绑定。
    changeProjection(t,(_,write)=>{
      for(const part of parts)write(part.node,part.attr,part.translated);
    });
  }
  function ensureReaderStyles(t){
    if(t.sheet)return;
    const mark='['+t.marker+']';
    t.sheet=new CSSStyleSheet();
    // 仅在译文显示时解除当前文本块的行数限制，避免裁掉追加的译文。
    t.sheet.replaceSync(mark+'{font-size:0!important;line-height:0!important}'+
      mark+'>:not([data-ft-translation]),'+mark+'::before,'+mark+'::after{display:none!important}'+
      '['+t.clampMarker+']{-webkit-line-clamp:none!important;line-clamp:none!important}');
    document.adoptedStyleSheets=[...document.adoptedStyleSheets,t.sheet];
  }
  function display(t,el,unit){
    if(unit.kind){displayInterface(t,el,unit);return;}
    const target=t.display==='target';
    const show=t.display!=='source';
    if(unit.clamped){
      if(show)ensureReaderStyles(t);
      el.toggleAttribute(t.clampMarker,show);
    }
    unit.host.style.setProperty('display',!show||unit.inline&&target?'none':'block','important');
    if(unit.inline){
      if(target)project(t,el,unit);
      else clearProjection(t,unit);
    }else el.toggleAttribute(t.marker,target);
  }
  function setDisplay(t,mode){
    if(mode===t.display&&(mode!=='target'||t.sheet))return;
    t.display=mode;
    if(mode!=='source')t.resumeDisplay=mode;
    if(mode==='source')t.assembly=null;
    if(mode==='target'){
      // 保持站点原节点和事件绑定。用本次会话的属性标记临时隐藏源文字。
      ensureReaderStyles(t);
    }
    for(const [el,job] of t.jobs)for(const unit of job.units.values())
      if(unit.host||unit.interfaceTranslation)display(t,el,unit);
    t.tools.close();
    schedule(t,0);
  }
  const nextDisplay=t=>t.display==='source'?t.resumeDisplay||'dual':'source';
  function floatReader(id){
    const t=current;
    return t&&t.id===id&&t.scope!=='tools'&&valid(t)?t:null;
  }
  // 与浮标共用扩展隔离环境，只切换已获授权的当前文档和现有译文。
  globalThis.FTReaderDisplay=Object.freeze({
    state:id=>floatReader(id)?.display,
    toggle(id){
      const t=floatReader(id);
      if(!t||document.hidden)return;
      t.localDisplayAt=Date.now();
      setDisplay(t,nextDisplay(t));
      void send({op:'page-display-state',id:t.id,display:t.display}).catch(()=>{});
      return t.display;
    }
  });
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
    if(unit.kind){
      unit.target=target;
      unit.interfaceTranslation=value;
      displayInterface(t,el,unit);
      t.counts.paints++;
      return;
    }
    const host=document.createElement('span');
    owned.add(host);
    host.setAttribute('data-ft-translation','');host.setAttribute('translate','no');
    const style=getComputedStyle(el);
    unit.clamped=unit.first===el&&(parseInt(style.webkitLineClamp,10)>0||parseInt(style.lineClamp,10)>0);
    const font=parseFloat(style.fontSize);
    host.style.cssText='margin:.35em 0 .55em!important;text-align:inherit;line-height:1.6;white-space:normal;overflow-wrap:anywhere;font-size:'+font+'px!important;';
    const inner=document.createElement('span');
    inner.lang=C.languageTag(t.target);
    inner.dir='auto';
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
  function remember(t,text,value,term){
    const result={value,term};
    t.cache.set(text,result);
    if(t.assembly?.lines.has(text))t.assembly.results.set(text,result);
  }
  function stageParagraph(t,items){
    if(t.assembly)return;
    const next=items.find(item=>item.unit.remote.length>1);
    if(!next)return;
    // 只在视口调度范围内组装一个活跃段落，其余译文通过有界缓存复用。
    const lines=new Set(next.unit.remote),results=new Map();
    for(const text of lines){
      const result=t.cache.get(text);
      if(result!==undefined)results.set(text,result);
    }
    t.assembly={el:next.el,unit:next.unit,lines,results};
  }
  function sameInlinePart(previous,current){
    if(previous===current)return true;
    return previous?.sources&&current.sources&&previous.text===current.text&&
      previous.sources.length===current.sources.length&&current.sources.every((source,i)=>
        source.node===previous.sources[i].node&&source.parent===previous.sources[i].parent&&
        source.text===previous.sources[i].text);
  }
  function liveUnits(t,el,job,rows=readRows(t,el)){
    return rows.filter(row=>C.matchesSource(row.text,t.source)).map(row=>{
      let unit=job.units.get(row.first);
      const inlineChanged=unit?.inline?.length!==row.inline?.length||
        row.inline?.some((part,i)=>!sameInlinePart(unit.inline[i],part));
      if(unit?.text!==row.text||unit.last!==row.last||unit.kind!==row.kind||unit.placeholder!==row.placeholder||inlineChanged){
        if(unit&&t.assembly?.unit===unit)t.assembly=null;
        if(unit){clearProjection(t,unit);restoreInterface(t,unit);unit.host?.remove();}
        const inline=row.inline?.map(part=>part.sources?{...part,pieces:splitText(part.text)}:part);
        const pieces=inline?inline.flatMap(part=>part.pieces||[]):splitText(row.text);
        unit={...row,inline,pieces,remote:pieces.filter(line=>C.matchesSource(line,t.source)),done:false,host:null};
        job.units.set(row.first,unit);
      }
      unit.distance=row.distance;unit.top=row.top;
      return unit;
    });
  }
  function completed(t,unit){
    if(!unit.remote.length)return null;
    if(!unit.inline&&unit.pieces.length===1)return t.cache.get(unit.text);
    const results=t.assembly?.unit===unit?t.assembly.results:null;
    if(unit.remote.some(line=>!results?.has(line)&&!t.cache.has(line)))return null;
    const resolved=line=>results?.get(line)??t.cache.get(line);
    const join=['zh','ja','yue','wuu','hak'].includes(C.languageTag(t.target).split('-')[0])?'':' ';
    const hasTerm=line=>!!resolved(line)?.term;
    const term=unit.remote.some(hasTerm);
    const translate=line=>resolved(line)?.value??line;
    if(results)t.assembly=null;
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
      const units=liveUnits(t,el,job);
      if(t.assembly?.el===el&&!units.includes(t.assembly.unit))t.assembly=null;
      for(const unit of units){
        if(unit.done||unit.failed)continue;
        const results=t.assembly?.unit===unit?t.assembly.results:null;
        if(unit.remote.some(line=>t.skipped.has(line))){
          unit.failed=true;
          if(results)t.assembly=null;
          continue;
        }
        const value=completed(t,unit);
        if(value){t.counts.hits++;paint(t,el,unit,value);continue;}
        for(const line of unit.remote){
          if(results?.has(line)||t.cache.has(line)||t.pending.has(line))continue;
          const item=items.get(line);
          const targets=item?.targets||new Set();
          targets.add(el);
          if(!item||unit.distance<item.distance||unit.distance===item.distance&&unit.top<item.top)
            items.set(line,{line,distance:unit.distance,top:unit.top,targets,el,unit});
        }
      }
    }
    return [...items.values()].sort((a,b)=>a.distance-b.distance||a.top-b.top);
  }
  function nextBatch(t){
    let quick=t.quick;
    if(quick&&!quick.valid()){t.quick=null;quick=null;}
    if(quick){
      // 仅在语向相同时和正文共用译文。正文清洗会过滤 NUL，因此临时译向不会与正文键冲突。
      const key=quick.target===t.target?quick.text:quick.target+'\0'+quick.text;
      const value=t.cache.get(key);
      if(value!==undefined || t.problem || t.skipped.has(key)){
        if(value!==undefined)t.counts.hits++;
        t.quick=null;
        quick.show(value?.value,t.problem);
      }else if(!t.pending.has(key)){
        const index=t.retries.findIndex(r=>r.includes(key));
        if(index>=0)takeRetry(t,index,new Set([quick.text]));
        return {lines:[quick.text],quick,keys:[key],retry:index>=0};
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
    let ordered=prefetch||shortPage?available:visible;
    const assembly=t.assembly;
    if(assembly){
      if(assembly.unit.distance>0&&visible.some(item=>item.unit.remote.length>1)){
        // 离开可见区的长段不能占住组装位置，让新进入视口的长段一直重发。
        t.assembly=null;
      }else{
        const staged=ordered.filter(item=>assembly.lines.has(item.line)&&item.targets.has(assembly.el));
        // 等当前段落的在途批次时仍可翻译独立短段，不并行累积另一大段的结果。
        ordered=staged.length?staged:ordered.filter(item=>item.unit.remote.length===1);
      }
    }
    if(!ordered.length)return null;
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
    const selected=ordered.filter(item=>used.has(item.line));
    stageParagraph(t,selected);
    batch.targets=new Set(selected.flatMap(item=>[...item.targets]));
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
    const {lines,keys=lines,quick}=batch,request=++t.request;
    t.batches.set(request,batch);
    for(const key of keys)t.pending.add(key);
    t.busy++;schedule(t,0);
    let wait=0,countExtra=false;
    try {
      const r=await send({op:'translate',kind:'page',id:t.id,request,lines,quick:!!quick,target:quick?.target});
      if(!valid(t)||quick&&!quick.valid())return;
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
      if(quick&&!r?.out?.[0]){
        t.quick=null;
        quick.show(null,error);
        return;
      }
      if(!r?.ok&&!['format','page-rejected'].includes(error)){t.problem=error||'network';return;}
      if(r?.remoteOk){
        t.counts.requests++;t.counts.sent+=r.remoteRows;t.counts.chars+=r.chars;
        t.counts.apiMs+=r.ms;t.counts.maxMs=Math.max(t.counts.maxMs,r.ms);
      }
      t.counts.terms+=r?.terms||0;
      lines.forEach((text,i)=>{
        const value=r?.out?.[i];
        if(value){remember(t,keys[i],value,r.termRows[i]);return;}
        if(rejected.includes(text))return;
        if(!t.skipped.has(text)){t.skipped.set(text,true);t.counts.skipped++;}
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
    } catch {
      if(quick){
        if(quick.valid()){t.quick=null;quick.show(null,'network');}
      }else if(!t.closed)t.problem='network';
    }
    finally {
      if(t.problem)t.assembly=null;
      if(countExtra)t.extraBatches++;
      t.batches.delete(request);
      for(const key of keys)t.pending.delete(key);
      t.busy--;schedule(t,wait);
    }
  }
  function start(grant) {
    const key=C.pageKey(location.href,true),hash=location.hash;
    const pair=C.pair(grant?.source,grant?.target);
    if(!grant?.ok||!key||!pair||grant.route&&grant.route!==key)return false;
    // 旧消息可省略站点选择器，显式传入的非法值仍应拒绝。
    const {bodySelectors=[],excludeSelectors=[]}=grant;
    if(!Array.isArray(bodySelectors)||!Array.isArray(excludeSelectors))return false;
    if(current?.id===grant.id)return true;
    if(current)end(current,false);
    const marker='data-ft-reader-'+crypto.getRandomValues(new Uint32Array(2)).join('-');
    const t=current={...grant,...pair,key,hash,rootSelector:'',resumeDisplay:grant.resumeDisplay==='target'?'target':'dual',
      marker,clampMarker:marker+'-unclamp',
      jobs:new Map(),near:new Set(),cache:C.translationCache(1024,262144,entry=>entry.value.length),assembly:null,
      events:new AbortController(),scans:[],
      bodySelector:bodySelectors.join(','),excludeSelector:excludeSelectors.join(','),
      pending:new Set(),batches:new Map(),request:0,skipped:C.translationCache(1024,262144,()=>0),retries:[],busy:0,
      extraBatches:0,initialY:scrollY,scrolled:false,
      counts:{paints:0,requests:0,sent:0,chars:0,hits:0,terms:0,apiMs:0,maxMs:0,skipped:0}};
    t.io=new IntersectionObserver(entries=>{
      if(!valid(t))return;
      for(const e of entries){
        if(e.isIntersecting)t.near.add(e.target);
        else{
          t.near.delete(e.target);
          if(t.assembly?.el===e.target)t.assembly=null;
        }
      }
      schedule(t,0);
    },{rootMargin:ahead+'px 0px '+(t.fast?extraMargin():ahead)+'px'});
    t.tools=FTPageTools({
      signal:t.events.signal, own:node=>owned.add(node), active:()=>valid(t)&&!document.hidden,
      blockFor:node=>node?.closest(block+',a'),
      grant:t,split:splitText,text:el=>extract(t,el),
      clean:text=>{
        const value=cleanText(text,Infinity);
        return C.matchesSource(value,t.source)?text.split(/[\r\n]+/).map(C.clean).filter(Boolean).join('\n'):'';
      },
      request:quick=>{t.quick=quick;schedule(t,0);}
    });
    // 从弹窗直接选择仅译文时，也要创建只作用于本轮会话的原文隐藏样式。
    if(t.display==='target')setDisplay(t,'target');
    t.mo=new MutationObserver(list=>mutations(t,list));
    updateScope(t);
    seedViewport(t);
    if(!t.rootSelector)scan(t,document.body);
    t.mo.observe(document,{subtree:true,childList:true,characterData:true,attributes:true,
         attributeFilter:['id','class','style','role','href','translate','contenteditable','hidden','aria-hidden','inert',
           'placeholder','autocomplete','type','action','form','for','aria-live']});
    const signal=t.events.signal;
    window.addEventListener('pagehide',()=>end(t,!t.followNavigation),{once:true,signal});
    window.addEventListener('hashchange',()=>valid(t),{signal});
    window.navigation?.addEventListener('currententrychange',()=>valid(t),{signal});
    document.addEventListener('visibilitychange',()=>schedule(t),{signal});
    if(t.scope==='all')document.addEventListener('input',event=>{
      const el=event.target;
      if(interfaceKind(t,el)!=='placeholder')return;
      const unit=t.jobs.get(el)?.units.get(el);
      if(unit?.interfaceTranslation)displayInterface(t,el,unit);
      schedule(t);
    },{signal,capture:true});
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
    if(m.op==='page-display'){
      const t=current;
      // 等待中的弹窗命令不能覆盖用户随后在本页浮标做出的切换。
      const ok=!!t&&t.id===m.id&&valid(t)&&(m.deadline===undefined||Date.now()<m.deadline)&&
        (m.issuedAt===undefined||(t.localDisplayAt??0)<m.issuedAt);
      if(ok)setDisplay(t,m.toggle?nextDisplay(t):m.display);
      reply(ok?{ok,display:t.display}:{ok});
    }
    if(m.op==='page-lookup'){
      const t=current;
      if(!t||m.id!==t.id||typeof m.enabled!=='boolean'||!valid(t))return reply({ok:false});
      t.lookup=m.enabled;
      if(!m.enabled){t.tools.reset();t.quick=null;}
      reply({ok:true});
    }
    if(m.op==='reading-theme'&&m.id===current?.id&&current&&valid(current)){
      current.theme=m.theme;current.tools.theme(m.theme);reply({ok:true});
    }
    if(m.op==='page-valid'){
      const t=current;
      reply({ok:!!t&&t.id===m.id&&batchValid(t,t.batches.get(m.request))});
    }
    if(m.op==='page-stats'){
      const t=current;
      reply(t&&valid(t)?{active:true,kind:'page',source:t.source,target:t.target,scope:t.scope,display:t.display,lookup:t.lookup!==false,
        bodyMissing:!!t.bodySelector&&!document.querySelector(t.bodySelector),
        busy:!!t.busy,error:t.problem||'',rows:t.jobs.size,cache:t.cache.size,cacheUnits:t.cache.units,
        assemblyParts:t.assembly?.results.size||0,...t.counts}:{active:false});
    }
  });
})();
