/* 划词和悬停共用当前文档授权。网页脚本触发的 DOM 事件不能发出点译。 */
globalThis.FTPageTools=({signal,own,active,blockFor,text,clean,request,lang})=>{
  let card=null,operation=null,timer=0,hovered=null,alt=false;
  function close(){
    clearTimeout(timer);timer=0;
    card?.remove();card=null;operation=null;
  }
  function check(){
    if(operation&&!operation.valid())close();
  }
  function open(rect,task,selection){
    close();
    operation=task;
    const host=card=document.createElement('span');
    own(host);
    host.dataset.ftReaderTool='';
    host.setAttribute('translate','no');
    host.style.cssText='all:initial;position:fixed!important;z-index:2147483647!important;'+
      'max-width:calc(100vw - 16px);max-height:70vh;display:block!important;';
    const root=host.attachShadow({mode:'open'});
    const style=new CSSStyleSheet();
    style.replaceSync(':host{color-scheme:light dark} section{box-sizing:border-box;display:flex;align-items:flex-start;gap:8px;'+
      'max-width:min(320px,calc(100vw - 16px));max-height:65vh;overflow:auto;padding:8px;'+
      'border:1px solid #718298;border-radius:8px;background:Canvas;color:CanvasText;'+
      'box-shadow:0 6px 22px #17263a40;font:14px/1.5 system-ui} button{flex:none;padding:3px 8px;cursor:pointer;'+
      'font:inherit;color:CanvasText;background:Canvas;border:1px solid #718298;border-radius:5px}'+
      'output{min-width:0;overflow-wrap:anywhere;padding:2px 0}');
    root.adoptedStyleSheets=[style];
    const panel=document.createElement('section');
    panel.setAttribute('aria-label','Fast Translation 点译');
    const body=document.createElement('output');
    body.setAttribute('aria-live','polite');
    body.hidden=selection;
    const run=document.createElement('button');
    run.textContent='翻译选中文字';run.hidden=!selection;
    const dismiss=document.createElement('button');
    dismiss.setAttribute('aria-label','关闭译文');dismiss.textContent='×';
    const place=()=>{
      host.style.left=Math.max(8,Math.min(rect.left,innerWidth-host.offsetWidth-8))+'px';
      const below=rect.bottom+6,above=rect.top-host.offsetHeight-6;
      host.style.top=Math.max(8,below+host.offsetHeight<=innerHeight-8?below:above)+'px';
    };
    const submit=()=>{
      if(card!==host||!task.valid())return;
      run.disabled=true;
      body.hidden=false;body.textContent='正在翻译…';place();
      request({text:task.text,
        valid:()=>card===host&&task.valid(),
        show:(value,error)=>{
          if(card!==host||!task.valid())return;
          run.hidden=true;
          if(value){body.lang=lang;body.textContent=value;}
          else {body.textContent=error?'翻译服务暂不可用。':'本段暂时无法翻译，已保留原文。';}
          place();
        }});
    };
    // 保留用户选区。收到页面脚本合成的 click 时不提交。
    run.addEventListener('pointerdown',event=>event.preventDefault());
    run.addEventListener('click',event=>{if(event.isTrusted)submit();});
    dismiss.addEventListener('click',event=>{if(event.isTrusted)close();});
    panel.append(run,body,dismiss);root.append(panel);
    document.documentElement.append(host);place();
    if(!selection)submit();
  }
  function selected(){
    if(!active())return;
    const sel=getSelection();
    if(!sel||sel.isCollapsed||sel.rangeCount!==1)return;
    const range=sel.getRangeAt(0),node=range.commonAncestorContainer;
    const container=node.nodeType===1?node:node.parentElement;
    if(!container||container.closest('[data-ft-translation],[data-ft-reader-tool],.notranslate,[translate="no"]'))return;
    const el=blockFor(container);
    if(!el||!text(el))return;
    const value=clean(range.toString());
    const rect=range.getBoundingClientRect();
    if(!value||rect.width<=0||rect.height<=0||rect.bottom<=0||rect.top>=innerHeight)return;
    return {rect,text:value,valid:()=>{
      const live=getSelection();
      if(!active()||!live||live.isCollapsed||live.rangeCount!==1||!text(el))return false;
      const now=live.getRangeAt(0);
      return now.startContainer===range.startContainer&&now.endContainer===range.endContainer&&
        now.startOffset===range.startOffset&&now.endOffset===range.endOffset&&clean(now.toString())===value;
    }};
  }
  function select(){
    const task=selected();
    if(task)open(task.rect,task,true);else close();
  }
  function aim(){
    clearTimeout(timer);timer=0;
    if(!alt||!hovered||!getSelection()?.isCollapsed)return;
    const el=hovered;
    timer=setTimeout(()=>{
      if(!active()||!alt||hovered!==el||!getSelection()?.isCollapsed)return;
      // 读取发生在定时结束时，复用同一节点的虚拟列表也以当前段落为准。
      const value=clean(text(el));
      if(value)open(el.getBoundingClientRect(),{text:value,valid:()=>active()&&hovered===el&&clean(text(el))===value},false);
    },400);
  }
  document.addEventListener('pointerup',e=>{if(e.isTrusted&&!e.composedPath().includes(card))select();},{signal});
  document.addEventListener('selectionchange',check,{signal});
  document.addEventListener('pointermove',e=>{
    if(!e.isTrusted||e.composedPath().includes(card))return;
    const next=blockFor(e.target instanceof Element?e.target:null);
    if(next===hovered)return;
    hovered=next;
    check();if(alt)aim();
  },{signal,passive:true});
  window.addEventListener('keydown',e=>{
    if(!e.isTrusted)return;
    if(e.key==='Escape'){close();return;}
    if(e.key==='Alt'&&!e.repeat&&!e.ctrlKey&&!e.metaKey&&!e.shiftKey){alt=true;aim();}
  },{signal});
  window.addEventListener('keyup',e=>{
    if(!e.isTrusted)return;
    if(e.key==='Alt'){alt=false;clearTimeout(timer);timer=0;}
    if(e.key==='Shift'||e.shiftKey&&e.key.startsWith('Arrow'))select();
  },{signal});
  const reset=()=>{alt=false;hovered=null;close();};
  window.addEventListener('blur',reset,{signal});
  window.addEventListener('scroll',reset,{capture:true,passive:true,signal});
  document.addEventListener('visibilitychange',()=>{if(document.hidden)reset();},{signal});
  signal.addEventListener('abort',reset,{once:true});
  return {close,check};
};
