/* 只在当前文档明确开启后显示选区工具，选区及撤销所需信息仅留在本页内存。 */
(() => {
  'use strict';
  if (globalThis.ftInputInstalled) return;
  globalThis.ftInputInstalled = true;

  const send = message => FTCore.sendContentMessage({kind:'input', ...message});
  const sensitive = /(?:^|[^a-z0-9])(?:pass(?:word|wd|code)?|pwd|credential|user(?:name|id)|login|log[-_ ]?in|sign[-_ ]?in|email|phone|otp|totp|2fa|mfa|pin|captcha|verification|verify|auth(?:entication)?|security[-_ ]?code|one[-_ ]?time|cv[cv]|csc|iban|ssn|card(?:[-_ ]?(?:number|no|holder))?|cc|pay(?:ment)?|billing|checkout|account[-_ ]?number)(?:$|[^a-z0-9])|密码|口令|凭据|验证码|验证代码|安全码|登录|用户名|银行卡|信用卡|卡号|支付|付款|账单|身份证|邮箱|手机号/i;
  const privateControl = 'input[type="password" i],input[autocomplete~="username" i],'+
    'input[autocomplete~="current-password" i],input[autocomplete~="new-password" i],'+
    'input[autocomplete~="one-time-code" i],input[autocomplete*="cc-" i]';
  const blocked = '[hidden],[inert],[data-private],[aria-hidden="true" i],[aria-disabled="true" i],'+
    '[aria-readonly="true" i],[translate="no"],.notranslate,[role="combobox"],'+
    '.ProseMirror,.ql-editor,.CodeMirror,.cm-editor,.monaco-editor,'+
    '[data-lexical-editor],[data-slate-editor],[data-grammarly-shadow-root]';
  const errors = {
    ...FTCore.accountErrors,
    timeout:'翻译超时，原文已保留。', busy:'翻译队列正忙，请稍后重新触发。',
    'gateway-busy':'当前账号正在处理其他翻译，请稍后重试。',
    'language-provider':'所选服务不支持当前语向，请在扩展弹窗调整。',
    limit:'服务请求受限，本次授权已停止送译。',
    'provider-denied':'所选服务拒绝请求，本次授权已停止送译。',
    'provider-http':'所选服务暂不可用，本次授权已停止送译。'
  };
  let session = null;

  function sensitiveMetadata(el,region=false) {
    if (!el) return false;
    const fields = ['id','name','class','placeholder','aria-label','title','action','data-testid',
      'data-field','data-purpose','data-lpfield'];
    const names = fields.filter(name=>!region || name!=='class').map(name => el.getAttribute(name)).concat(
      [...(el.labels || [])].map(label => label.textContent),
      (el.getAttribute('aria-labelledby') || '').split(/\s+/).slice(0,8)
        .map(id => document.getElementById(id)?.textContent)
    );
    const autocomplete = (el.getAttribute('autocomplete') || '').trim().toLowerCase();
    return !['','on','off'].includes(autocomplete) ||
      names.some(value => value && sensitive.test(value.replace(/([a-z])([A-Z])/g,'$1 $2')));
  }

  function editorKind(el) {
    if (!(el instanceof HTMLElement) || el.getRootNode()!==document || !el.isConnected ||
        el.closest(blocked) || document.designMode==='on' ||
        !el.checkVisibility({opacityProperty:true,visibilityProperty:true}) ||
        !el.getClientRects().length) return '';
    const masking=getComputedStyle(el).webkitTextSecurity;
    if (masking && masking!=='none') return '';
    const path = location.hostname+' '+location.pathname+' '+location.hash;
    let locationName = path;
    try { locationName=decodeURIComponent(path); } catch {}
    const form = el.form || el.closest('form');
    const region = el.closest('[role="form"],[role="dialog"]');
    if (sensitive.test(locationName) || sensitiveMetadata(el) ||
        sensitiveMetadata(form) || region?.querySelector(privateControl) ||
        form && [...form.elements].some(control=>control.matches(privateControl))) return '';
    for (let parent=el.parentElement; parent && parent!==document.body; parent=parent.parentElement) {
      if (sensitiveMetadata(parent,true)) return '';
    }
    if (el instanceof HTMLInputElement || el instanceof HTMLTextAreaElement) {
      if (el.matches(':disabled,[readonly],[inputmode="numeric" i],[inputmode="decimal" i],[inputmode="tel" i]') ||
          el.getAttribute('aria-autocomplete') && el.getAttribute('aria-autocomplete')!=='none') return '';
      if (el instanceof HTMLInputElement &&
          !['','text','search'].includes((el.getAttribute('type') || '').trim().toLowerCase())) return '';
      // 搜索框输入可能立即触发站点联想或搜索，原型仅预览。
      return el.type==='search' ? 'search' : 'native';
    }
    const editable = el.getAttribute('contenteditable')?.toLowerCase();
    return el.isContentEditable && ['','true','plaintext-only'].includes(editable) &&
      !el.parentElement?.isContentEditable && el.childNodes.length===1 &&
      el.firstChild.nodeType===Node.TEXT_NODE ? 'plain' : '';
  }

  function selection(el,kind) {
    if (!kind) return null;
    if (kind!=='plain') {
      const start=el.selectionStart, end=el.selectionEnd;
      return Number.isInteger(start) && start<end ?
        {start,end,raw:el.value,direction:el.selectionDirection,node:null} : null;
    }
    const selected=window.getSelection(), node=el.firstChild;
    if (selected?.rangeCount!==1 || selected.isCollapsed || selected.anchorNode!==node ||
        selected.focusNode!==node) return null;
    const range=selected.getRangeAt(0);
    return {start:range.startOffset,end:range.endOffset,raw:node.data,
      direction:selected.anchorOffset===range.startOffset?'forward':'backward',node};
  }

  function clear(t,restore=false) {
    const op=t.operation,card=t.card;
    t.operation=t.card=null;
    op?.events.abort();
    if (restore && card?.focused() && op?.el.isConnected) op.el.focus({preventScroll:true});
    card?.remove();
    if (op?.pending) void send({op:'input-cancel',id:t.id,request:op.request}).catch(()=>{});
  }

  function end(t,notify=false) {
    if (session!==t) return;
    clear(t);
    t.events.abort();
    t.cache.clear();
    session=null;
    if (notify) void send({op:'ended',id:t.id}).catch(()=>{});
  }

  function currentRoute(t) {
    if(session!==t)return false;
    if(!chrome.runtime?.id){end(t);return false;}
    if(FTCore.pageKey(location.href,true)!==t.route){
      end(t,true);return false;
    }
    return true;
  }

  function valid(t,op) {
    if (!currentRoute(t) || t.operation!==op || !document.hasFocus() || document.hidden ||
        document.activeElement!==op.el && !t.card?.focused() || t.composing.has(op.el) ||
        (op.kind!==editorKind(op.el))) return false;
    const now=selection(op.el,op.kind), before=op.before;
    return now && now.raw===before.raw && now.node===before.node && now.start===before.start &&
      now.end===before.end && now.direction===before.direction;
  }

  function notice(t,el,message){
    clear(t);
    const card=t.card=FTResultCard.notice({grant:t,kind:'input',rect:()=>el.getBoundingClientRect(),message,close:()=>clear(t)});
    for(const event of ['input','blur'])el.addEventListener(event,()=>clear(t),{signal:card.signal});
  }

  // 只在选区工具存在时替代 Chromium 原生黑框。作者设置、强制色及编辑区内容均不改动。
  function focusRing(el,frame,signal){
    if(!el.matches('input:focus,textarea:focus')||matchMedia('(forced-colors: active)').matches)return;
    const css=getComputedStyle(el);
    if(css.outlineStyle!=='auto'||css.outlineWidth!=='1px')return;
    const probe=document.createElement('span');
    probe.style.cssText='position:absolute;visibility:hidden;outline:1px auto -webkit-focus-ring-color';
    probe.style.colorScheme=css.colorScheme;
    frame.append(probe);
    const native=css.outlineColor===getComputedStyle(probe).outlineColor;
    probe.remove();
    if(!native)return;
    const sheet=new CSSStyleSheet();
    // 使用最低选择器优先级，不写原输入框的 style、class 或属性。
    sheet.replaceSync('@layer { @media (forced-colors:none) { :where(input:focus,textarea:focus) {'+
      'outline:1px solid light-dark(#7294fa,#90afff);outline-offset:0;'+
      (css.boxShadow==='none'?'box-shadow:0 0 0 3px #3669ef16;':'')+'} } }');
    document.adoptedStyleSheets=[...document.adoptedStyleSheets,sheet];
    signal.addEventListener('abort',()=>{
      document.adoptedStyleSheets=document.adoptedStyleSheets.filter(item=>item!==sheet);
    },{once:true});
  }

  function replace(t,op) {
    if (!valid(t,op)) {clear(t);return;}
    if (t.previewOnly || !op.out || op.kind!=='native') return;
    const {start,end,raw}=op.before, {el,out}=op;
    // Tab 可进入结果卡。重新聚焦若触发页面自己的改写，必须再次检查选区。
    if (document.activeElement!==el) el.focus({preventScroll:true});
    if (document.activeElement!==el||!valid(t,op)) {clear(t);return;}
    const expected=raw.slice(0,start)+out+raw.slice(end);
    if ((el.maxLength>=0 && expected.length>el.maxLength) ||
        (el instanceof HTMLInputElement && /[\r\n]/.test(out))) {
      t.card.blocked('译文超出当前输入框的长度或格式限制。');
      op.out='';
      return;
    }
    clear(t);
    // 用浏览器原生文本编辑保留撤销历史。失败时不强改 value 或派发合成输入。
    try { document.execCommand('insertText',false,out); } catch {}
    if (!currentRoute(t)||!el.isConnected) return;
    if (el.value!==expected) {
      notice(t,el,'页面未接受替换，请检查输入内容。');
      return;
    }
    notice(t,el,'已替换选区。按 Ctrl+Z（Mac 为 ⌘Z）可撤销。');
  }

  function inputPieces(text){
    const pieces=[];
    let start=0;
    while(text.length-start>1200){
      let end=start+1200;
      const space=text.slice(start,end).search(/\s+\S*$/u);
      if(space>=600)end=start+space;
      if(/[\uDC00-\uDFFF]/.test(text[end]))end--;
      pieces.push(text.slice(start,end));
      start=end;
    }
    pieces.push(text.slice(start));
    return pieces;
  }

  // 只覆盖普通单行控件内可确认的空白。不改编辑器布局，缩放、滚动、悬浮控件等情况宁可贴在框外。
  function inlineAction(el,host){
    if(!(el instanceof HTMLInputElement)||el.type!=='text'||el.list||el.scrollLeft||
       el.scrollWidth>el.clientWidth||el.value.length>240||!el.isConnected)return;
    const box=el.getBoundingClientRect(),width=host.offsetWidth,height=host.offsetHeight;
    if(box.width<Math.max(280,width*3)||box.height<height+12||box.right>innerWidth||box.bottom>innerHeight||
       box.left<0||box.top<0||Math.abs(box.width-el.offsetWidth)>1||Math.abs(box.height-el.offsetHeight)>1)return;
    const css=getComputedStyle(el);
    if(css.direction!=='ltr'||css.writingMode!=='horizontal-tb'||!['start','left'].includes(css.textAlign)||
       css.backgroundImage!=='none'||css.textTransform!=='none'||css.textIndent!=='0px'||!css.font||
       css.letterSpacing!=='normal'||!['normal','0px'].includes(css.wordSpacing)||css.textShadow!=='none')return;
    const ctx=document.createElement('canvas').getContext('2d');
    if(!ctx)return;
    ctx.font=css.font;
    if(ctx.font==='10px sans-serif')return;
    const measured=ctx.measureText(el.value);
    const end=box.left+el.clientLeft+parseFloat(css.paddingLeft)+Math.max(measured.width,measured.actualBoundingBoxRight);
    const left=box.right-12-width,top=box.top+(box.height-height)/2;
    if(!Number.isFinite(end)||end+32>left)return;
    // 在入口的实际范围内检查原网页的命中对象，避开清除、展开和发送等按钮。
    for(let x=left+3;x<left+width;x+=10)for(let y=top+3;y<top+height;y+=9){
      if(document.elementsFromPoint(x,y).find(item=>item!==host)!==el)return;
    }
    return {left,top};
  }

  function prepare(t,el,kind,before,immediate=false,point=null){
    const text=before.raw.slice(before.start,before.end);
    if(!text.trim()||!text.isWellFormed()||/[\u0000-\u0008\u000b-\u001f\u007f]/.test(text)||
       !FTCore.matchesSource(text,t.source)){
      clear(t);
      if(immediate)notice(t,el,'请选择符合当前语向的普通文本。');
      return;
    }
    const current=t.operation;
    if(current?.el===el&&current.text===text&&valid(t,current)){
      if(immediate&&(!current.started||current.retry))void t.card.start(current.target);
      return;
    }
    clear(t);
    const events=new AbortController(),signal=events.signal;
    const op=t.operation={el,kind,before,text,events,pending:false,out:'',nextPart:0,translated:'',target:t.target};
    const invalidate=()=>{if(t.operation===op)clear(t);};
    const check=()=>{if(!valid(t,op))invalidate();};
    for(const event of ['input','compositionstart'])el.addEventListener(event,invalidate,{capture:true,signal});
    const leave=event=>{
      if(event.relatedTarget!==t.card?.host&&event.relatedTarget!==el)invalidate();
    };
    el.addEventListener('blur',leave,{signal});
    document.addEventListener('selectionchange',check,{signal});
    const bounds=el.getBoundingClientRect();
    const offset=point?{x:point.clientX-bounds.left,y:point.clientY-bounds.top}:null;
    const rect=()=>{
      if(kind==='plain'&&getSelection()?.rangeCount)return getSelection().getRangeAt(0).getBoundingClientRect();
      const box=el.getBoundingClientRect();
      // 普通短输入框对齐字段底边。高编辑区按释放位置贴近光标，避免把卡片放到视口外。
      if(!offset)return box;
      const x=box.left+Math.max(0,Math.min(box.width,offset.x));
      const y=box.top+Math.max(0,Math.min(box.height,offset.y));
      return {left:x,top:Math.max(box.top,y-15),bottom:Math.min(box.bottom,y+15)};
    };
    const editable=!t.previewOnly&&kind==='native';
    t.card=FTResultCard.create({kind:'input',grant:t,text,rect,valid:()=>valid(t,op),close:()=>clear(t,true),
      inline:host=>inlineAction(el,host),request:target=>translate(t,op,target),replace:editable?()=>replace(t,op):null});
    t.card.host.addEventListener('blur',leave,{signal});
    focusRing(el,t.card.frame,signal);
    const resize=new ResizeObserver(t.card.place);
    resize.observe(el);signal.addEventListener('abort',()=>resize.disconnect(),{once:true});
    document.addEventListener('scroll',()=>{
      const box=el.getBoundingClientRect();
      if(box.bottom<0||box.top>=innerHeight||box.left>=innerWidth||box.right<0)invalidate();
      else t.card?.place();
    },{capture:true,passive:true,signal});
    if(immediate)void t.card.start();
  }

  async function translatePieces(t,op){
    const pieces=op.pieces??=inputPieces(op.text);
    const spaced=!/^(zh|ja|yue|wuu|hak)(?:-|$)/i.test(FTCore.languageTag(op.target));
    for(;op.nextPart<pieces.length;op.nextPart++){
      const piece=pieces[op.nextPart];
      const body=pieces.length===1?piece:piece.trim();
      if(!body||!FTCore.matchesSource(body,t.source)){op.translated+=piece;continue;}
      op.request=++t.seq;
      op.pending=true;
      const result=await send({op:'translate',id:t.id,request:op.request,lines:[body],target:op.target})
        .catch(()=>({error:'transport'}));
      op.pending=false;
      if(!valid(t,op))return 'off';
      if(!result?.ok||!result.out?.[0])return result?.error||'format';
      const start=piece.indexOf(body);
      if(spaced&&op.translated&&!/\s$/u.test(op.translated)&&start===0)op.translated+=' ';
      op.translated+=piece.slice(0,start)+result.out[0]+piece.slice(start+body.length);
    }
    return null;
  }

  async function translate(t,op,target){
    op.started=true;op.retry=false;op.out='';
    if(op.target!==target){
      op.target=target;op.nextPart=0;op.translated='';
    }
    const key=target+'\0'+op.text;
    let out=t.cache.get(key);
    if(out===undefined){
      const error=await translatePieces(t,op);
      if(!valid(t,op)||error==='off'){
        if(t.operation===op)clear(t);
        return;
      }
      if(error){
        // 同一语向重试只继续失败批次，翻译完成前不提供替换。
        op.retry=!FTCore.accountErrors[error]&&!['limit','provider-denied','provider-http'].includes(error);
        return {error:errors[error]||'本次翻译未完成，原文已保留。',retry:op.retry};
      }
      out=op.translated;
      op.pieces=null;op.translated='';
      t.cache.set(key,out);
    }
    op.out=!t.previewOnly&&op.kind==='native'?out:'';
    return {translation:out};
  }

  function offer(t,event){
    if(!event.isTrusted||event.defaultPrevented||!currentRoute(t)||document.hidden||!document.hasFocus()||
       event.isComposing||t.composing.has(event.target)||event.target!==document.activeElement||
       !event.target.matches?.('input,textarea,[contenteditable]'))return;
    const el=event.target,kind=editorKind(el),before=selection(el,kind);
    if(before)prepare(t,el,kind,before,false,event.type==='pointerup'?event:null);
  }

  function onKey(t,event) {
    if (!event.isTrusted || event.defaultPrevented || !currentRoute(t) || event.isComposing || event.keyCode===229 ||
        t.composing.has(event.target) || t.composing.has(document.activeElement)) return;
    if (t.card?.key?.(event)) {
      event.preventDefault();event.stopImmediatePropagation();return;
    }
    const altShift=event.altKey && event.shiftKey && !event.ctrlKey && !event.metaKey;
    if (event.code==='Escape' && t.card) {
      event.preventDefault();event.stopImmediatePropagation();
      clear(t,true);
    } else if (altShift && event.code==='KeyR' && t.operation?.out) {
      event.preventDefault();event.stopImmediatePropagation();
      if (!event.repeat) replace(t,t.operation);
    } else if (altShift && event.code==='KeyI' && document.hasFocus() && !document.hidden) {
      const el=document.activeElement,kind=editorKind(el),before=selection(el,kind);
      if (!before) return;
      event.preventDefault();event.stopImmediatePropagation();
      if (!event.repeat)prepare(t,el,kind,before,true);
    }
  }

  chrome.runtime.onMessage.addListener((message,sender,reply)=>{
    if (sender.id!==chrome.runtime.id) return;
    const t=session;
    if (message.op==='clear-input' && t?.id===message.id) {end(t);reply({ok:true});}
    if (message.op==='reading-theme' && t && t.id===message.id && currentRoute(t)) {
      t.theme=message.theme;t.card?.theme(message.theme);reply({ok:true});
    }
    if (message.op==='input-stats') {
      reply({active:!!t && currentRoute(t),source:t?.source,target:t?.target});
    }
    if (message.op==='input-valid') {
      const op=t?.operation;
      reply({ok:t?.id===message.id && op?.pending && op.request===message.request && !!valid(t,op)});
    }
    if (message.op==='read-input') {
      const {grant}=message;
      const pair=FTCore.pair(grant?.source,grant?.target);
      const route=FTCore.pageKey(location.href,true);
      if (!grant?.ok||!pair||grant.route&&grant.route!==route) return reply({ok:false});
      if (session) end(session);
      const events=new AbortController(), signal=events.signal;
      const current=session={...grant,...pair,events,route,
        composing:new WeakSet(),cache:FTCore.translationCache(12,65536),operation:null,card:null,seq:0};
      // 只记录组合输入是否正在进行，不读取 composition 或键盘中的正文。
      document.addEventListener('compositionstart',e=>{if(e.isTrusted) current.composing.add(e.target);},{capture:true,signal});
      // Chromium 的组合结束可标为非可信。翻译仍要求可信按键且 isComposing 为 false。
      for(const type of ['compositionend','focusout']){
        document.addEventListener(type,e=>current.composing.delete(e.target),{capture:true,signal});
      }
      window.addEventListener('keydown',e=>onKey(current,e),{capture:true,signal});
      // 仅真实鼠标或键盘选区显示入口，脚本 setSelectionRange 和普通输入不会送译。
      document.addEventListener('pointerup',e=>{if(e.button===0)offer(current,e);},{signal});
      document.addEventListener('keyup',e=>{
        if(e.shiftKey&&/^(Arrow|Home|End|Page)/.test(e.key)||(e.metaKey||e.ctrlKey)&&e.code==='KeyA')
          offer(current,e);
      },{signal});
      window.navigation?.addEventListener('currententrychange',()=>currentRoute(current),{signal});
      window.addEventListener('blur',()=>clear(current),{signal});
      window.addEventListener('pagehide',()=>end(current,true),{signal});
      window.addEventListener('hashchange',()=>currentRoute(current),{signal});
      document.addEventListener('visibilitychange',()=>{if(document.hidden) clear(current);},{signal});
      reply({ok:true});
    }
  });
})();
