/* 划词和悬停共用当前文档授权。仅真实点击、键盘操作或明确的 Alt 悬停触发点译。 */
globalThis.FTPageTools=({grant,signal,own,active,blockFor,text,clean,split,request})=>{
  let card=null,operation=null,timer=0,hovered=null,alt=false;
  function close(){
    clearTimeout(timer);timer=0;
    card?.remove();card=null;operation=null;
  }
  const enabled=()=>grant.lookup!==false&&active();
  function check(){
    if(operation&&!operation.valid())close();
  }
  function open(task,immediate=false){
    close();operation=task;
    const valid=()=>task===operation&&task.valid();
    const translate=async target=>{
      const lines=[],space=/^(zh|ja|yue|wuu|hak)(-|$)/i.test(FTCore.languageTag(target))?'':' ';
      // 保留段界用于对照。每片沿用现有正文调度、术语匹配、授权复核和去重。
      for(const row of task.text.split('\n')){
        const parts=[];
        for(const piece of split(row)){
          if(!valid())return;
          if(!FTCore.matchesSource(piece,grant.source)){parts.push(piece);continue;}
          const {value,error}=await new Promise(resolve=>request({text:piece,target,valid,
            show:(value,error)=>resolve({value,error})}));
          if(!valid())return;
          if(!value)return {
            error:FTCore.accountErrors[error]||(error==='language-provider'?'当前服务不支持此语向。':
              error==='gateway-busy'?'当前账号正在处理其他翻译，请稍后重试。':
              error?'翻译服务暂不可用。':'本段暂时无法翻译，已保留原文。'),
            retry:!FTCore.accountErrors[error]&&!['language-provider','limit','provider-denied','provider-http'].includes(error)
          };
          parts.push(value);
        }
        lines.push(parts.join(space));
      }
      return {translation:lines.join('\n')};
    };
    card=FTResultCard.create({kind:'page',grant,text:task.text,rect:task.rect,own,close,valid,request:translate});
    if(immediate)void card.start();
  }
  function selected(){
    if(!enabled())return;
    const sel=getSelection();
    if(!sel||sel.isCollapsed||sel.rangeCount!==1)return;
    const range=sel.getRangeAt(0);
    const {startContainer,endContainer,startOffset,endOffset}=range;
    const parent=node=>node.nodeType===1?node:node.parentElement;
    const first=blockFor(parent(startContainer)),last=blockFor(parent(endContainer));
    if(!first||!last)return;
    // 跨段只接收同一正文容器内连续、逐段通过免译和站点规则检查的块。
    // 不直接读取共同祖先，以免把表单、隐藏节点或其它无关区域夹进请求。
    function readable(){
      if(!first.isConnected||!last.isConnected||!text(first))return false;
      if(first===last)return true;
      if(first.parentElement!==last.parentElement)return false;
      for(let sibling=first.nextSibling;sibling;sibling=sibling.nextSibling){
        if(sibling.nodeType===Node.TEXT_NODE&&sibling.data.trim())return false;
        if(sibling.nodeType!==Node.ELEMENT_NODE)continue;
        if(blockFor(sibling)!==sibling||!text(sibling))return false;
        if(sibling===last)return true;
      }
      return false;
    }
    if(!readable())return;
    const value=clean(sel.toString());
    const rect=range.getBoundingClientRect();
    if(!value||rect.width<=0||rect.height<=0||rect.bottom<=0||rect.top>=innerHeight)return;
    return {rect,text:value,valid:()=>{
      const live=getSelection();
      if(!enabled()||!live||live.isCollapsed||live.rangeCount!==1)return false;
      const now=live.getRangeAt(0);
      return now.startContainer===startContainer&&now.endContainer===endContainer&&
        now.startOffset===startOffset&&now.endOffset===endOffset&&readable()&&clean(live.toString())===value;
    }};
  }
  function select(){
    const task=selected();
    if(task)open(task);else close();
  }
  function aim(){
    clearTimeout(timer);timer=0;
    if(!alt||!hovered||!getSelection()?.isCollapsed)return;
    const el=hovered;
    timer=setTimeout(()=>{
      if(!enabled()||!alt||hovered!==el||!getSelection()?.isCollapsed)return;
      // 复用同一节点的虚拟列表必须以计时结束时的文字为准。
      const value=clean(text(el));
      if(value)open({rect:el.getBoundingClientRect(),text:value,
        valid:()=>enabled()&&hovered===el&&clean(text(el))===value},true);
    },400);
  }
  const inside=event=>card&&event.composedPath().includes(card.host);
  document.addEventListener('pointerup',event=>{
    if(!event.isTrusted||inside(event)||event.button!==0||!enabled())return;
    if(event.target.closest?.('input,textarea,[contenteditable],[data-ft-input-action],[data-ft-input-preview]')){
      close();return;
    }
    select();
  },{signal});
  document.addEventListener('selectionchange',check,{signal});
  document.addEventListener('pointermove',event=>{
    if(!event.isTrusted||!enabled()||inside(event))return;
    const next=blockFor(event.target instanceof Element?event.target:null);
    if(next===hovered)return;
    if(card&&getSelection()?.isCollapsed){
      const box=card.host.getBoundingClientRect();
      if(event.clientX>=box.left-8&&event.clientX<=box.right+8&&
         event.clientY>=box.top-8&&event.clientY<=box.bottom+8)return;
    }
    hovered=next;
    check();if(alt)aim();
  },{signal,passive:true});
  window.addEventListener('keydown',event=>{
    if(!event.isTrusted||event.defaultPrevented||!enabled())return;
    const handled=card?.key(event);
    if(handled||event.key==='Escape'&&card){
      if(!handled)close();
      event.preventDefault();event.stopImmediatePropagation();return;
    }
    if(event.key==='Alt'&&!event.repeat&&!event.ctrlKey&&!event.metaKey&&!event.shiftKey){
      alt=true;aim();
    }
  },{signal,capture:true});
  window.addEventListener('keyup',event=>{
    if(!event.isTrusted||!enabled()||inside(event))return;
    if(event.key==='Alt'){alt=false;clearTimeout(timer);timer=0;}
    if(event.key==='Shift'||event.shiftKey&&event.key.startsWith('Arrow'))select();
  },{signal});
  const reset=()=>{alt=false;hovered=null;close();};
  window.addEventListener('blur',reset,{signal});
  window.addEventListener('scroll',reset,{capture:true,passive:true,signal});
  document.addEventListener('visibilitychange',()=>{if(document.hidden)reset();},{signal});
  signal.addEventListener('abort',reset,{once:true});
  return {close,check,reset,theme:value=>card?.theme(value)};
};
