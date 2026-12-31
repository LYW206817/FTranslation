/* 只在当前文档明确开启后处理快捷键，选区及撤销所需信息仅留在本页内存。 */
(() => {
  'use strict';
  if (globalThis.ftInputInstalled) return;
  globalThis.ftInputInstalled = true;

  const send = message => chrome.runtime.sendMessage({kind:'input', ...message});
  const sensitive = /(?:^|[^a-z0-9])(?:pass(?:word|wd|code)?|pwd|credential|user(?:name|id)|login|log[-_ ]?in|sign[-_ ]?in|email|phone|otp|totp|2fa|mfa|pin|captcha|verification|verify|auth(?:entication)?|security[-_ ]?code|one[-_ ]?time|cv[cv]|csc|iban|ssn|card(?:[-_ ]?(?:number|no|holder))?|cc|pay(?:ment)?|billing|checkout|account[-_ ]?number)(?:$|[^a-z0-9])|密码|口令|凭据|验证码|验证代码|安全码|登录|用户名|银行卡|信用卡|卡号|支付|付款|账单|身份证|邮箱|手机号/i;
  const privateControl = 'input[type="password" i],input[autocomplete~="username" i],'+
    'input[autocomplete~="current-password" i],input[autocomplete~="new-password" i],'+
    'input[autocomplete~="one-time-code" i],input[autocomplete*="cc-" i]';
  const blocked = '[hidden],[inert],[data-private],[aria-hidden="true" i],[aria-disabled="true" i],'+
    '[aria-readonly="true" i],[translate="no"],.notranslate,[role="combobox"],'+
    '.ProseMirror,.ql-editor,.CodeMirror,.cm-editor,.monaco-editor,'+
    '[data-lexical-editor],[data-slate-editor],[data-grammarly-shadow-root]';
  const errors = {
    timeout:'翻译超时，原文已保留。', busy:'翻译队列正忙，请稍后重新触发。',
    'direct-budget':'本次输入框翻译已达到字符上限。',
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

  function clear(t) {
    const op=t.operation;
    t.operation=null;
    t.card?.remove();
    t.card=null;
    op?.events.abort();
    if (op?.pending) void send({op:'input-cancel',id:t.id,request:op.request}).catch(()=>{});
  }

  function end(t,notify=false) {
    if (session!==t) return;
    clear(t);
    t.events.abort();
    clearTimeout(t.expiry);
    t.cache.clear();
    session=null;
    if (notify) void send({op:'ended',id:t.id}).catch(()=>{});
  }

  function currentRoute(t) {
    if(session!==t)return false;
    if(FTCore.pageKey(location.href,true)!==t.route){
      end(t,true);return false;
    }
    return true;
  }

  function valid(t,op) {
    if (!currentRoute(t) || t.operation!==op || !document.hasFocus() || document.hidden ||
        Date.now()>=t.until ||
        document.activeElement!==op.el || t.composing.has(op.el) ||
        (op.kind!==editorKind(op.el))) return false;
    const now=selection(op.el,op.kind), before=op.before;
    return now && now.raw===before.raw && now.node===before.node && now.start===before.start &&
      now.end===before.end && now.direction===before.direction;
  }

  function card(t,message,action=null,translation='') {
    t.card?.remove();
    const host=document.createElement('div');
    host.dataset.ftInputPreview='';
    host.setAttribute('translate','no');
    host.style.cssText='all:initial;position:fixed!important;z-index:2147483647!important;'+
      'inset:auto 16px 16px auto!important;display:block!important;';
    const root=host.attachShadow({mode:'closed'});
    const style=new CSSStyleSheet();
    style.replaceSync(':host{color-scheme:light dark} section{box-sizing:border-box;'+
      'width:min(350px,calc(100vw - 32px));max-height:50vh;overflow:auto;'+
      'padding:12px 14px;background:Canvas;color:CanvasText;border:1px solid #718298;'+
      'border-radius:9px;box-shadow:0 6px 22px #17263a40;font:14px/1.5 system-ui}'+
      'p{margin:6px 0 10px;white-space:pre-wrap;overflow-wrap:anywhere}'+
      'button{font:inherit;margin:8px 8px 0 0;padding:3px 9px;cursor:pointer}');
    root.adoptedStyleSheets=[style];
    const panel=document.createElement('section');
    panel.setAttribute('aria-label','Fast Translation 输入框翻译');
    const status=document.createElement('div');
    status.setAttribute('role','status');
    status.textContent=message;
    panel.append(status);
    if (translation) {
      const body=document.createElement('p');
      body.textContent=translation;
      panel.append(body);
    }
    const button=(label,callback)=>{
      const el=document.createElement('button');
      el.type='button';
      el.tabIndex=-1;
      el.textContent=label;
      el.addEventListener('mousedown',event=>event.preventDefault());
      el.addEventListener('click',event=>{
        event.stopPropagation();
        if (event.isTrusted && t.card===host) callback();
      });
      panel.append(el);
    };
    if (action) button('替换选区',action);
    button(action?'取消':'关闭',()=>clear(t));
    root.append(panel);
    t.card=host;
    document.documentElement.append(host);
  }

  function replace(t,op) {
    if (!valid(t,op)) {clear(t);return;}
    if (t.previewOnly || !op.out || op.kind!=='native') return;
    const {start,end,raw}=op.before, {el,out}=op;
    const expected=raw.slice(0,start)+out+raw.slice(end);
    if ((el.maxLength>=0 && expected.length>el.maxLength) ||
        (el instanceof HTMLInputElement && /[\r\n]/.test(out))) {
      card(t,'译文超出当前输入框的长度或格式限制。',null,out);
      op.out='';
      return;
    }
    clear(t);
    // 用浏览器原生文本编辑保留撤销历史。失败时只预览，不强改 value 或派发合成输入。
    try { document.execCommand('insertText',false,out); } catch {}
    if (el.value!==expected) {
      card(t,'页面未按预期接受替换，可查看译文，或撤销刚才的编辑。',null,out);
      return;
    }
    card(t,'已替换选区。按 Ctrl+Z（Mac 为 ⌘Z）可撤销。');
  }

  function show(t,op,out) {
    if (!valid(t,op)) return;
    op.out=!t.previewOnly&&op.kind==='native'?out:'';
    if (op.out) card(t,'译文预览 · Alt+Shift+R 确认，Esc 取消',()=>replace(t,op),out);
    else card(t,'译文预览 · 原文已保留，Esc 关闭',null,out);
  }

  async function translate(t,el,kind,before) {
    const text=before.raw.slice(before.start,before.end);
    if (!text.trim() || text.length>1200 || !text.isWellFormed() || /[\u0000-\u0008\u000b-\u001f\u007f]/.test(text) ||
        FTCore.language(text)!==t.source) {
      clear(t);
      card(t,'请选择符合当前语向的普通文本，最多 1,200 字符。');
      return;
    }
    if (t.operation?.text===text && valid(t,t.operation)) return;
    clear(t);
    const events=new AbortController();
    const op=t.operation={el,kind,before,text,events,request:++t.seq,pending:false,out:''};
    const invalidate=()=>{if (t.operation===op) clear(t);};
    const check=()=>{if (!valid(t,op)) invalidate();};
    for (const event of ['input','blur','compositionstart']) {
      el.addEventListener(event,invalidate,{capture:true,signal:events.signal});
    }
    document.addEventListener('selectionchange',check,{signal:events.signal});
    if (t.cache.has(text)) {
      const out=t.cache.get(text);
      t.cache.delete(text);
      t.cache.set(text,out);
      show(t,op,out);
      return;
    }
    card(t,'正在翻译选区 · Esc 取消');
    if (!valid(t,op)) {invalidate();return;}
    op.pending=true;
    const result=await send({op:'translate',id:t.id,request:op.request,lines:[text]})
      .catch(()=>({error:'off'}));
    op.pending=false;
    if (!valid(t,op)) {
      if (t.operation===op) clear(t);
      return;
    }
    if (result?.error==='off') {clear(t);return;}
    if (!result?.ok || !result.out?.[0]) {
      card(t,errors[result?.error] || '本次翻译未完成，原文已保留。');
      // 允许在同一选区手动重试，避免失败卡片吞掉下一次主动请求。
      op.text=null;
      return;
    }
    const out=result.out[0];
    if (t.cache.size>=12) t.cache.delete(t.cache.keys().next().value);
    t.cache.set(text,out);
    show(t,op,out);
  }

  function onKey(t,event) {
    if (!event.isTrusted || event.defaultPrevented || !currentRoute(t) || event.isComposing || event.keyCode===229 ||
        t.composing.has(event.target) || t.composing.has(document.activeElement)) return;
    const altShift=event.altKey && event.shiftKey && !event.ctrlKey && !event.metaKey;
    if (event.code==='Escape' && t.card) {
      event.preventDefault();event.stopImmediatePropagation();
      clear(t);
    } else if (altShift && event.code==='KeyR' && t.operation?.out) {
      event.preventDefault();event.stopImmediatePropagation();
      if (!event.repeat) replace(t,t.operation);
    } else if (altShift && event.code==='KeyI' && document.hasFocus() && !document.hidden &&
        Date.now()<t.until) {
      const el=document.activeElement,kind=editorKind(el),before=selection(el,kind);
      if (!before) return;
      event.preventDefault();event.stopImmediatePropagation();
      if (!event.repeat) void translate(t,el,kind,before);
    }
  }

  chrome.runtime.onMessage.addListener((message,sender,reply)=>{
    if (sender.id!==chrome.runtime.id) return;
    const t=session;
    if (message.op==='clear-input' && t?.id===message.id) {end(t);reply({ok:true});}
    if (message.op==='input-stats') {
      reply({active:!!t && Date.now()<t.until && currentRoute(t)});
    }
    if (message.op==='input-valid') {
      const op=t?.operation;
      reply({ok:t?.id===message.id && op?.pending && op.request===message.request && !!valid(t,op)});
    }
    if (message.op==='read-input') {
      const {grant}=message;
      if (!grant?.ok) return reply({ok:false});
      if (session) end(session);
      const events=new AbortController(), signal=events.signal;
      const current=session={...grant,events,route:FTCore.pageKey(location.href,true),
        composing:new WeakSet(),cache:new Map(),operation:null,card:null,seq:0};
      // 只记录组合输入是否正在进行，不读取 composition 或键盘中的正文。
      document.addEventListener('compositionstart',e=>{if(e.isTrusted) current.composing.add(e.target);},{capture:true,signal});
      // Chromium 的组合结束可标为非可信。翻译仍要求可信按键且 isComposing 为 false。
      for(const type of ['compositionend','focusout']){
        document.addEventListener(type,e=>current.composing.delete(e.target),{capture:true,signal});
      }
      window.addEventListener('keydown',e=>onKey(current,e),{capture:true,signal});
      window.addEventListener('blur',()=>clear(current),{signal});
      window.addEventListener('pagehide',()=>end(current,true),{signal});
      window.addEventListener('hashchange',()=>currentRoute(current),{signal});
      document.addEventListener('visibilitychange',()=>{if(document.hidden) clear(current);},{signal});
      current.expiry=setTimeout(()=>end(current,true),Math.max(0,grant.until-Date.now()));
      reply({ok:true});
    }
  });
})();
