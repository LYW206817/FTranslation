/* 结果卡负责呈现与用户操作。授权、原选区核对、分批翻译和写回仍归各入口。 */
(() => {
  'use strict';
  if(globalThis.FTResultCard)return;
  const C=FTCore;
  const paths={
    speak:'M3 9h4l5-4v14l-5-4H3zM16 8q4 4 0 8m3-11q7 7 0 14',stop:'M6 6H18V18H6Z',
    save:'M5.3 5.2A2.2 2.2 0 0 1 7.5 3H16.5A2.2 2.2 0 0 1 18.7 5.2V20L12 16.5L5.3 20Z',
    expand:'M14 4H20V10 M20 4L13 11 M10 20H4V14 M4 20L11 13',
    shrink:'M20 10H14V4 M14 10L21 3 M4 14H10V20 M10 14L3 21',
    close:'m5 5 14 14M5 19 19 5',check:'m4 12 5 5L20 7',down:'m5 9 7 7 7-7',
    replace:'M3.4 7.5H20.2L15.7 3.1 M20.6 16.5H3.8L8.3 20.9',
    copy:'M10 8H18Q21 8 21 11V18Q21 21 18 21H11Q8 21 8 18V11Q8 8 10 8Z M16 5Q16 3 14 3H5Q3 3 3 5V14Q3 16 5 16'
  };
  function node(tag,cls='',value=''){
    const el=document.createElement(tag);
    if(cls)el.className=cls;
    if(value)el.textContent=value;
    return el;
  }
  function vector(name,attributes){
    const el=document.createElementNS('http://www.w3.org/2000/svg',name);
    for(const [key,value] of Object.entries(attributes))el.setAttribute(key,value);
    return el;
  }
  function icon(name){
    const svg=vector('svg',{viewBox:'0 0 24 24',class:'ri','aria-hidden':true});
    svg.append(vector('path',{d:paths[name],fill:name==='stop'?'currentColor':'none'}));
    return svg;
  }
  function ribbon(){
    const wrap=node('span','rd-ribbon');
    const svg=vector('svg',{viewBox:'0 0 120 36',preserveAspectRatio:'none',fill:'none','aria-hidden':true});
    for(const [d,stroke] of [
      ['M0 23 C28 23 36 4 60 10 S93 30 120 12','var(--ft-mark-blue)'],
      ['M0 12 C26 15 39 33 64 24 S92 5 120 17','var(--ft-mark-mint)']
    ]){
      for(const [y,width,opacity] of [[0,7,.07],[0,1.45,.92],[-2.6,1,.25],[2.6,1,.25]])
        svg.append(vector('path',{d,stroke,opacity,'stroke-width':width,transform:'translate(0 '+y+')'}));
    }
    wrap.append(svg);return wrap;
  }
  function label(el,title){el.title=title;el.setAttribute('aria-label',title);}
  function button(name,title,action,cls='rd-symbol',image=name,caption=''){
    const el=node('button',cls);
    el.type='button';el.dataset.do=name;label(el,title);
    if(image)el.append(icon(image));
    if(caption)el.append(caption);
    el.addEventListener('click',event=>{
      event.stopPropagation();
      if(event.isTrusted&&el.isConnected&&!el.disabled)action();
    });
    return el;
  }
  function mount({kind,grant,rect,own,inline}){
    const host=node('div');
    own?.(host);
    host.setAttribute('translate','no');
    host.style.cssText='all:initial!important;position:fixed!important;z-index:2147483647!important;'+
      'width:max-content!important;max-width:calc(100vw - 16px)!important;display:block!important;';
    const root=host.attachShadow({mode:kind==='input'?'closed':'open'});
    root.adoptedStyleSheets=[FTResultCardStyle];
    const frame=node('div','rd');
    const theme=value=>{frame.dataset.theme=value||'system';};
    theme(grant.theme);
    // 按钮点击不能先抢走输入焦点或清空原选区。
    frame.addEventListener('mousedown',event=>event.preventDefault());
    root.append(frame);document.documentElement.append(host);
    const events=new AbortController(),signal=events.signal;
    function place(){
      if(!host.isConnected)return;
      const box=typeof rect==='function'?rect():rect;
      const width=host.offsetWidth,height=host.offsetHeight;
      const anchor=host.hasAttribute('data-ft-input-action')?inline?.(host):null;
      const below=box.bottom+6,above=box.top-height-6;
      const top=below+height<=innerHeight-8||above<8&&innerHeight-box.bottom>box.top?below:above;
      host.style.setProperty('left',Math.max(8,Math.min(anchor?.left??box.left,innerWidth-width-8))+'px','important');
      host.style.setProperty('top',Math.max(8,Math.min(anchor?.top??top,innerHeight-height-8))+'px','important');
    }
    window.addEventListener('resize',place,{signal});
    const observer=new ResizeObserver(place);observer.observe(frame);
    function remove(){events.abort();observer.disconnect();host.remove();}
    return {host,frame,signal,place,remove,theme,focused:()=>!!root.activeElement};
  }
  function notice({message,close,...options}){
    const view=mount(options);
    view.host.dataset.ftInputPreview='';
    const toast=node('div','rd-toast'),status=node('span','',message);
    status.setAttribute('role','status');
    toast.append(status,button('close','关闭',close));
    view.frame.append(toast);view.place();
    return view;
  }

  // 在编辑器上方使用可键入过滤的列表，不用另一个文本框破坏原始选区。
  function languages({grant,toggle,panel,host,signal,choose}){
    const menu=node('div','rd-pop');
    menu.id='rd-targets';menu.hidden=true;menu.setAttribute('role','listbox');
    menu.setAttribute('aria-label','目标语言，键入语言名称或代码筛选');
    toggle.setAttribute('aria-controls',menu.id);toggle.setAttribute('aria-haspopup','listbox');
    toggle.setAttribute('aria-expanded','false');panel.append(menu);
    let choices=[],matches=[],current=-1,query='';
    function hide(){
      if(menu.hidden)return;
      menu.hidden=true;menu.style.maxHeight='';toggle.setAttribute('aria-expanded','false');
      menu.replaceChildren();choices=[];matches=[];query='';
    }
    function mark(index){
      matches[current]?.el.classList.remove('current');current=index;
      const el=matches[current]?.el;
      if(!el)return;
      el.classList.add('current');
      menu.scrollTop=Math.max(el.offsetTop+el.offsetHeight-menu.clientHeight+5,Math.min(menu.scrollTop,el.offsetTop-5));
    }
    function filter(){
      for(const option of choices){
        option.el.classList.remove('current');
        option.el.hidden=!option.search.includes(query);
      }
      matches=choices.filter(item=>!item.el.hidden);
      if(!matches.length){query='';filter();return;}
      mark(query?0:Math.max(0,matches.findIndex(item=>item.selected)));
    }
    function open(target){
      if(!menu.hidden){hide();return;}
      const names=new Intl.DisplayNames(['en'],{type:'language'});
      for(const [code,{label,tag}] of C.languageOptions(grant.provider)){
        if(code===grant.source)continue;
        const selected=code===target;
        const el=button('target',label,()=>{hide();if(!selected)choose(code);},'',null,label);
        el.tabIndex=-1;el.dataset.lang=code;el.setAttribute('role','option');el.setAttribute('aria-selected',selected);
        if(selected)el.append(icon('check'));
        const search=[code,label,tag,names.of(tag)].join(' ').toLowerCase();
        choices.push({el,code,search,selected});menu.append(el);
      }
      if(!choices.length)return;
      toggle.setAttribute('aria-expanded','true');
      menu.hidden=false;
      const box=toggle.getBoundingClientRect(),bounds=panel.getBoundingClientRect();
      menu.style.left=Math.max(0,Math.min(box.left-bounds.left,bounds.width-menu.offsetWidth-2))+'px';
      const top=box.bottom+4;
      const above=box.top-12,below=innerHeight-top-8;
      const up=below<menu.offsetHeight&&above>below;
      menu.style.maxHeight=Math.max(36,Math.min(228,up?above:below))+'px';
      menu.style.top=(up?box.top-bounds.top-menu.offsetHeight-4:top-bounds.top)+'px';
      filter();
    }
    function key(event){
      if(menu.hidden||event.altKey||event.ctrlKey||event.metaKey||event.isComposing)return false;
      const k=event.key;
      if(k==='Escape')hide();
      else if(k==='Enter'||k===' '){
        const {code,selected}=matches[current]||{};
        hide();
        if(code&&!selected)choose(code);
      }else if(k==='ArrowDown'||k==='ArrowUp')mark((current+(k==='ArrowDown'?1:-1)+matches.length)%matches.length);
      else if(k==='Home'||k==='End')mark(k==='Home'?0:matches.length-1);
      else if(k==='Backspace'||k.length===1){query=k==='Backspace'?query.slice(0,-1):query+k.toLowerCase();filter();}
      else {if(k==='Tab')hide();return false;}
      return true;
    }
    document.addEventListener('pointerdown',event=>{
      if(event.isTrusted&&!event.composedPath().includes(host))hide();
    },{capture:true,signal});
    panel.addEventListener('click',event=>{
      if(!menu.hidden&&!menu.contains(event.target)&&!toggle.contains(event.target)){
        hide();event.preventDefault();event.stopImmediatePropagation();
      }
    },{capture:true,signal});
    window.addEventListener('resize',hide,{signal});
    return {open,key,hide};
  }
  function create({kind,grant,text,rect,own,inline,valid,close,request,replace}){
    const view=mount({kind,grant,rect,own,inline});
    const {frame,host,place,signal}=view;
    const input=kind==='input';
    if(input)host.dataset.ftInputAction='';
    else host.dataset.ftReaderTool='';
    const trigger=button('translate','翻译选中文字',()=>start(),'rd-translate',null);
    FTFloatBrand.logo(trigger);trigger.append('翻译');frame.append(trigger);place();
    let target=grant.target,translation='',spoken=null,ready=false,pending=false,saved=false;
    let version=0,copyTimer=0,noteTimer=0,expanded=false,fold=false,long=false,mode='translated';
    const present=()=>host.isConnected&&valid();
    const panel=node('section','rd-card');
    panel.setAttribute('aria-label','Fast Translation '+(input?'输入框翻译':'翻译结果'));
    const head=node('header','rd-head'),direction=node('div','rd-dir');
    const from=node('span','',C.languageLabel(grant.source)),to=node('span');
    from.title=from.textContent;
    const sourceVoice=button('speak-source','朗读原文',()=>speak('source'),'rd-voice','speak');
    const targetVoice=button('speak-target','朗读译文',()=>speak('target'),'rd-voice','speak');
    const change=button('language','切换目标语言',()=>menu.open(target),'rd-tgt',null);
    change.append('→',to,icon('down'));
    const save=button('save','收藏到本机',()=>bookmark(!saved));
    const expand=button('expand','展开阅读',()=>{expanded=!expanded;draw();});
    const dismiss=button('close','关闭结果卡',close);
    FTFloatBrand.logo(head);
    direction.append(from,sourceVoice,change,targetVoice);
    head.append(direction,ribbon(),save,expand,dismiss);
    const content=node('div','rd-content');
    content.setAttribute('aria-live','polite');content.setAttribute('aria-label','阅读区');
    const foot=node('footer','rd-foot'),views=node('div','rd-views'),actions=node('div','rd-actions');
    views.setAttribute('role','group');views.setAttribute('aria-label','阅读方式');
    const original=button('source','展开原文',()=>{fold=!fold;draw();},'rd-fold',null,'原文');
    original.append(icon('down'));
    for(const [name,caption] of [['translated','译文'],['dual','对照'],['source','原文']]){
      views.append(button(name,caption,()=>{mode=name;draw();},'',null,caption));
    }
    const write=button('replace','替换选区',()=>{if(ready&&present())replace?.();},'','replace','替换');
    const copy=button('copy','复制译文',copyText,'rd-main','copy','复制');
    const retry=button('retry','重试',()=>start(target),'rd-main',null,'重试');
    actions.append(write,copy,retry);foot.append(original,views,actions);
    const note=node('div','rd-note');note.setAttribute('role','status');
    panel.append(head,content,foot,note);
    const menu=languages({grant,toggle:change,panel,host,signal,choose:start});

    function notify(message,temporary=false){
      clearTimeout(noteTimer);note.textContent=message;
      if(temporary)noteTimer=setTimeout(()=>{note.textContent='';},2600);
    }
    function resetSpeech(){
      spoken=null;delete panel.dataset.speaking;
      for(const [button,name] of [[sourceVoice,'原文'],[targetVoice,'译文']]){
        button.replaceChildren(icon('speak'));button.setAttribute('aria-pressed','false');
        label(button,'朗读'+name);
      }
    }
    function stopSpeech(){
      if(!spoken)return;
      resetSpeech();
      window.speechSynthesis?.cancel();
    }
    function speak(side){
      if(!ready||!present())return;
      const stop=panel.dataset.speaking===side;
      stopSpeech();if(stop)return;
      const source=side==='source',value=source?text:translation;
      const code=source?(grant.source==='auto'?C.language(text):grant.source):target;
      const language=C.languageTag(code).toLowerCase(),speech=window.speechSynthesis;
      // 不回退到浏览器默认引擎，以免把原文或译文交给联网语音服务。
      const voices=speech?.getVoices().filter(v=>v.localService)||[];
      const voice=voices.find(v=>v.lang.toLowerCase()===language)||
        voices.find(v=>v.lang.toLowerCase().split('-')[0]===language.split('-')[0]);
      if(!voice)return notify('未找到这种语言的本机语音。',true);
      if(speech.speaking||speech.pending||speech.paused)return notify('已有其他朗读任务。',true);
      const utterance=spoken=new SpeechSynthesisUtterance(value);
      utterance.voice=voice;utterance.lang=voice.lang;
      const button=source?sourceVoice:targetVoice;
      button.replaceChildren(icon('stop'));button.setAttribute('aria-pressed','true');
      label(button,'停止朗读');panel.dataset.speaking=side;
      utterance.onend=()=>{if(utterance===spoken)resetSpeech();};
      utterance.onerror=()=>{
        if(utterance!==spoken)return;
        resetSpeech();notify('本机语音暂不可用。',true);
      };
      try{speech.speak(utterance);}catch{utterance.onerror();}
    }
    async function bookmark(next){
      if(!ready||!present()||save.getAttribute('aria-busy')==='true')return;
      const current=version,read=next===undefined;
      save.setAttribute('aria-busy','true');
      const result=await C.sendContentMessage({op:read?'reading-saved':'reading-save',id:grant.id,
        kind,source:grant.source,target,text,translation,saved:next}).catch(()=>null);
      if(current!==version||!present())return;
      save.removeAttribute('aria-busy');
      if(result?.ok)saved=result.saved;
      else if(!read)notify('无法保存到本机，请检查收藏空间。',true);
      save.setAttribute('aria-pressed',saved);
      label(save,saved?'取消收藏':'收藏到本机');
    }
    function resetCopy(){
      copy.replaceChildren(icon('copy'),'复制');clearTimeout(copyTimer);
      label(copy,mode==='source'?'复制原文':'复制译文');
    }
    async function copyText(){
      if(!ready||!present())return;
      const current=version;
      try{
        await navigator.clipboard.writeText(mode==='source'?text:translation);
        if(current!==version||!present())return;
        copy.replaceChildren(icon('check'),'已复制');
        copyTimer=setTimeout(resetCopy,1500);
      }catch{if(current===version&&present())notify('复制失败，请检查剪贴板权限。',true);}
    }
    function paragraph(parent,value,source=false){
      const el=node(source?'p':'output',source?'rd-source':'rd-target',value);
      el.lang=C.languageTag(source?grant.source:target);el.dir='auto';parent.append(el);
    }
    const paragraphs=value=>value.split(/\r\n?|\n/).map(item=>item.trim()).filter(Boolean);
    function isLong(){
      // 与 Windows 客户端相同，测量 382px 正文宽的真实换行，短卡最多五行。
      const probe=node('div','rd-probe');
      frame.append(probe);
      probe.textContent=text;
      let result=probe.offsetHeight>27*5+1;
      if(!result){
        probe.lang=C.languageTag(target);probe.textContent=translation;
        result=probe.offsetHeight>27*5+1;
      }
      probe.remove();return result;
    }
    function draw(){
      const progress=content.scrollTop/Math.max(1,content.scrollHeight-content.clientHeight);
      const originalRows=paragraphs(text),translatedRows=paragraphs(translation);
      const paired=originalRows.length>1&&originalRows.length===translatedRows.length;
      panel.classList.toggle('long',long);
      panel.classList.toggle('enlarged',expanded);
      panel.dataset.view=mode;
      expand.hidden=!long;
      expand.replaceChildren(icon(expanded?'shrink':'expand'));
      label(expand,expanded?'收起阅读':'展开阅读');
      original.hidden=long;original.setAttribute('aria-expanded',fold);
      label(original,fold?'收起原文':'展开原文');
      views.hidden=!long;
      for(const button of views.children){
        button.hidden=button.dataset.do==='dual'&&!paired;
        button.setAttribute('aria-pressed',button.dataset.do===mode);
      }
      content.replaceChildren();resetCopy();
      if(mode==='dual'&&paired){
        translatedRows.forEach((value,index)=>{
          const pair=node('div','rd-pair');
          paragraph(pair,originalRows[index],true);paragraph(pair,value);
          content.append(pair);
        });
      }else{
        if(mode!=='source')paragraph(content,translation);
        if(mode==='source'||fold)paragraph(content,text,true);
      }
      content.scrollTop=progress*(content.scrollHeight-content.clientHeight);
      content.tabIndex=content.scrollHeight>content.clientHeight?0:-1;
      place();
    }
    async function start(code=target){
      if(pending||!present()||!C.supportsPair(grant.provider,grant.source,code))return;
      pending=true;ready=false;version++;
      stopSpeech();menu.hide();target=code;translation='';saved=false;
      if(input){delete host.dataset.ftInputAction;host.dataset.ftInputPreview='';}
      // 键盘进入卡片时先把焦点交给持续存在的按钮，移除入口不能触发编辑器失焦清理。
      const keyboard=view.focused();
      if(!panel.isConnected)frame.append(panel);
      if(keyboard)dismiss.focus({preventScroll:true});
      trigger.remove();
      to.textContent=C.languageLabel(target);label(change,'切换目标语言，当前为'+to.textContent);
      change.disabled=true;sourceVoice.disabled=true;targetVoice.disabled=true;
      // 切换语言时先清除上一条的收藏状态，失败时也不保留旧按钮或未决标记。
      save.removeAttribute('aria-busy');save.setAttribute('aria-pressed','false');label(save,'收藏到本机');
      save.hidden=expand.hidden=foot.hidden=retry.hidden=true;
      content.replaceChildren(node('output','rd-state','正在翻译…'));notify('');place();
      const result=await request(target);
      if(!present())return;
      pending=false;change.disabled=false;foot.hidden=false;
      if(!result?.translation){
        original.hidden=views.hidden=write.hidden=copy.hidden=true;
        retry.hidden=result?.retry===false;
        foot.hidden=retry.hidden;
        content.replaceChildren(node('output','rd-state',result?.error||'本次翻译未完成，原文已保留。'));
        place();return;
      }
      translation=result.translation;ready=true;long=isLong();
      expanded=fold=false;mode='translated';
      sourceVoice.disabled=targetVoice.disabled=copy.hidden=false;
      write.hidden=!replace;
      save.hidden=!!chrome.extension?.inIncognitoContext;
      if(!save.hidden)void bookmark();
      if(input&&!replace)notify('仅预览，原文已保留。');
      draw();
      if(keyboard&&view.focused())change.focus({preventScroll:true});
    }
    function key(event){
      if(!event.isTrusted||!present())return false;
      if(panel.isConnected&&menu.key(event))return true;
      if(event.key==='Tab'&&!event.shiftKey&&!event.ctrlKey&&!event.altKey&&!event.metaKey&&!view.focused()){
        const first=panel.isConnected?(change.disabled?dismiss:change):trigger;
        first.focus({preventScroll:true});return true;
      }
      return false;
    }
    function remove(){
      version++;stopSpeech();clearTimeout(copyTimer);clearTimeout(noteTimer);view.remove();
    }
    return {...view,start,key,remove,blocked(message){write.hidden=true;notify(message);}};
  }
  globalThis.FTResultCard=Object.freeze({create,notice});
})();
