/* 快捷栏只打开一层设置。点击背景关闭时，不能连带启动翻译或改变一个开关。 */
(() => {
  'use strict';
  const $=id=>document.getElementById(id);
  let layer=null,owner=null,action=null;
  function dismiss(restore=true){
    if(!layer)return false;
    const focus=owner;
    if(owner?.hasAttribute('aria-expanded'))owner.setAttribute('aria-expanded','false');
    layer.hidden=true;
    layer=owner=action=null;
    if(restore&&focus?.isConnected)focus.focus({preventScroll:true});
    return true;
  }
  function show(id,trigger){
    const next=$(id),same=layer===next;
    dismiss(false);
    if(same){trigger?.focus({preventScroll:true});return;}
    layer=next;
    owner=trigger;
    layer.hidden=false;
    layer.scrollTop=0;
    if(trigger?.hasAttribute('aria-expanded'))trigger.setAttribute('aria-expanded','true');
    const focus=layer.querySelector('#cancelChange,#visualCancel,button[aria-pressed=true]')||layer.querySelector('[data-dismiss]');
    focus?.focus({preventScroll:true});
  }
  function confirm({title,hint,label,trigger,apply}){
    $('changeTitle').textContent=title;
    $('changeHint').textContent=hint;
    $('applyChange').textContent=label;
    show('confirmChange',trigger);
    action=apply;
  }
  for(const el of document.querySelectorAll('[data-dismiss]'))el.onclick=()=>dismiss();
  $('applyChange').onclick=()=>{
    const apply=action;
    dismiss();
    if(apply)void apply();
  };
  function outside(event){
    // 原生选项触发 change 后还会派发同一次 click。这次点击不能把刚打开的确认层关掉。
    if(!layer||layer.contains(event.target)||event.target.closest('option'))return false;
    if(layer!==$('confirmChange')&&event.target.closest('#settings,#shortcuts'))return false;
    return true;
  }
  document.addEventListener('pointerdown',event=>{
    if(outside(event)){event.preventDefault();event.stopImmediatePropagation();}
  },true);
  document.addEventListener('click',event=>{
    if(!outside(event))return;
    event.preventDefault();
    event.stopImmediatePropagation();
    dismiss();
  },true);
  document.addEventListener('keydown',event=>{
    if(!layer)return;
    if(event.key==='Escape'){
      event.preventDefault();event.stopImmediatePropagation();dismiss();
    }else if(event.key==='Tab'){
      const items=[...layer.querySelectorAll('button:enabled,a[href]')].filter(item=>item.offsetWidth);
      if(!items.length)return;
      const edge=event.shiftKey?items[0]:items.at(-1);
      if(edge===document.activeElement||!layer.contains(document.activeElement)){
        event.preventDefault();
        (event.shiftKey?items.at(-1):items[0]).focus();
      }
    }
  },true);
  function draw(values){
    for(const group of document.querySelectorAll('.segments')){
      const current=values[group.dataset.group];
      for(const button of group.children){
        const pressed=String(button.dataset.value===current);
        if(button.getAttribute('aria-pressed')!==pressed)button.setAttribute('aria-pressed',pressed);
      }
    }
  }
  function bind(change){
    for(const group of document.querySelectorAll('.segments')){
      group.onclick=event=>{
        const button=event.target.closest('button');
        if(button&&button.getAttribute('aria-pressed')!=='true')change(group.dataset.group,button.dataset.value);
      };
    }
  }
  // 只应用户打开收藏时读取。每次分批构建，不把选区拼进 HTML。
  async function saved(send){
    const panel=$('readingSaved');
    const status=document.createElement('p');
    status.role='status';
    status.textContent='正在读取本机收藏…';
    panel.replaceChildren(status);
    const result=await send('reading-list').catch(()=>null);
    if(!status.isConnected)return;
    if(!result?.ok){
      status.textContent=result?.error==='private'?'隐身窗口不使用收藏。':'未能读取本机收藏。';
      return;
    }
    const rows=result.rows;
    const empty=()=>{status.textContent='点击结果卡上的书签，可在本机收藏原文和译文。';};
    if(!rows.length){empty();return;}
    status.textContent='';
    const more=document.createElement('button');
    more.className='more-saved';
    more.textContent='查看更多';
    panel.append(more);
    function entry(row){
      const article=document.createElement('article');
      const bar=document.createElement('div');
      bar.className='row';
      bar.textContent=FTCore.languageLabel(row.source)+' → '+FTCore.languageLabel(row.target);
      const remove=document.createElement('button');
      remove.textContent='取消收藏';
      remove.onclick=async()=>{
        if(remove.dataset.confirm!=='true'){
          remove.dataset.confirm='true';remove.textContent='确认移除';return;
        }
        remove.disabled=true;
        const r=await send('reading-remove',{key:row.key}).catch(()=>null);
        if(!r?.ok){status.textContent='未能移除，请重试。';remove.disabled=false;return;}
        article.remove();
        if(!panel.querySelector('article'))more.hidden?empty():more.click();
      };
      remove.onblur=()=>{delete remove.dataset.confirm;remove.textContent='取消收藏';};
      bar.append(remove);
      const content=document.createElement('div');
      content.className='saved-text';
      for(const [key,lang] of [['translation',row.target],['text',row.source]]){
        const p=document.createElement('p');
        p.dir='auto';p.lang=FTCore.languageTag(lang);p.textContent=row[key];
        if(key==='translation')p.className='saved-translation';
        content.append(p);
      }
      article.append(bar,content);
      more.before(article);
    }
    more.onclick=()=>{
      for(const item of rows.splice(0,12))entry(item);
      more.hidden=!rows.length;
    };
    more.click();
  }
  globalThis.FTPopupQuick=Object.freeze({show,dismiss,draw,bind,confirm,saved,get visible(){return !!layer;}});
})();
