/* Search the options already allowed by the current translation form. */
(() => {
  'use strict';
  const aliases={
    alz:'Alur',bci:'Baoulé',ber:'Tamazight Tifinagh','ber-Latn':'Tamazight Latin',
    'bm-Nkoo':"N’Ko",bts:'Batak Simalungun',btx:'Batak Karo',cnh:'Hakha Chin',dov:'Dombe',
    'es-MX':'Spanish Mexico 西班牙语 墨西哥',fa:'Farsi','fr-CA':'French Canada',
    hne:'Chhattisgarhi',hrx:'Hunsrik',ktu:'Kituba',lg:'Luganda Ganda',mam:'Mam',
    'mn-Cyrl':'Mongolian Cyrillic 蒙古语 西里尔文','mn-Mong':'Mongolian Traditional 蒙古语 传统蒙古文',
    mww:'Hmong Daw White Hmong','ndc-ZW':'Ndau',nhe:'Eastern Huasteca Nahuatl',
    ny:'Nyanja Chichewa Chewa 尼昂加语 尼扬贾语',otq:'Querétaro Otomi',
    pt:'Brazilian Portuguese','pt-PT':'Portuguese Portugal',rn:'Rundi Kirundi',
    'tlh-Piqd':'Klingon pIqaD',trp:'Kokborok',
    yua:'Yucatec Maya','zh-Hant':'Chinese 繁体中文 中文',zh:'Chinese 中文 簡體中文'
  };
  const normalize=text=>text.normalize('NFKD').toLowerCase().replace(/\p{Mark}/gu,'')
    .replace(/[^\p{Letter}\p{Number}]/gu,'');
  let catalog;
  function searchCatalog(){
    if(catalog)return catalog;
    const names=new Intl.DisplayNames('en',{type:'language',fallback:'none'});
    const chineseNames=new Intl.DisplayNames('zh-Hans',{type:'language',fallback:'none'});
    catalog=new Map(Object.entries(FTCore.languages).map(([id,lang])=>{
      const english=names.of(lang.tag)||aliases[id]||lang.label;
      const codes=[lang.tag,lang.google,lang.microsoft,id].filter(Boolean);
      const terms=[lang.label,chineseNames.of(lang.tag),english,aliases[id],...codes].filter(Boolean).map(normalize);
      return [id,{english,code:lang.tag,codes:codes.map(normalize),terms}];
    }));
    catalog.set('auto',{english:'Auto detect',code:'',codes:['auto'],terms:['autodetect','auto']});
    catalog.set('',{english:'',code:'',codes:[],terms:['default','matchsource']});
    return catalog;
  }

  const styles=`
    .ft-language-menu{
      --surface:var(--raised,light-dark(#fff,#293343));
      position:fixed;inset:auto;margin:0;box-sizing:border-box;padding:5px;pointer-events:auto;
      width:min(202px,calc(100vw - 12px));overflow:hidden;color:var(--ink);
      background:var(--surface);border:1px solid var(--line);border-radius:13px;
      box-shadow:0 2px 5px #07194010,0 9px 26px light-dark(#0d285224,#03091366);
      font:inherit;font-size:14px;font-weight:400;line-height:1.4;text-align:left;
    }
    .ft-language-menu:popover-open{display:flex;flex-direction:column;gap:5px}
    .ft-language-search{
      display:flex;align-items:center;gap:7px;min-height:36px;padding:0 10px;margin:0;
      background:var(--quiet);color:var(--muted);border-radius:9px;cursor:text;
    }
    .ft-language-search:focus-within{
      color:var(--action);background:color-mix(in srgb,var(--blue) 4%,var(--surface));
      box-shadow:inset 0 0 0 1.25px color-mix(in srgb,var(--blue) 72%,var(--line)),
        0 0 0 2px color-mix(in srgb,var(--blue) 9%,transparent);
    }
    .ft-language-search svg{
      width:16px;height:16px;flex:none;fill:none;stroke:currentColor;stroke-width:1.8;stroke-linecap:round;
    }
    .ft-language-search input[type=search]{
      appearance:none;box-sizing:border-box;width:100%;min-width:0;min-height:34px;padding:4px 0;
      margin:0;border:none;border-radius:0;background:transparent;color:var(--ink);font:inherit;
    }
    .ft-language-search input[type=search]:focus{outline:none;box-shadow:none;caret-color:var(--blue)}
    .ft-language-search input::selection{color:var(--ink);background:color-mix(in srgb,var(--blue) 20%,var(--surface))}
    .ft-language-search input::placeholder{color:var(--muted);opacity:1}
    .ft-language-matches{
      position:relative;min-height:0;max-height:193px;overflow:auto;overscroll-behavior:contain;
      scrollbar-width:thin;scrollbar-color:var(--off) transparent;
    }
    .ft-language-result{
      display:flex;align-items:center;gap:8px;box-sizing:border-box;min-height:37px;
      padding:6px 10px;cursor:pointer;border-radius:8px;
    }
    .ft-language-result+.ft-language-result{margin-top:2px}
    .ft-language-result span{overflow:hidden;white-space:nowrap;text-overflow:ellipsis}
    /* 单行列表仍向读屏工具提供英文名和代码。 */
    .ft-language-result small{position:absolute;width:1px;height:1px;overflow:hidden;clip-path:inset(50%);white-space:nowrap}
    .ft-language-result[aria-selected=true]{background:var(--soft);color:var(--action);font-weight:600}
    .ft-language-result[aria-selected=true]::after{
      content:"";flex:none;margin-left:auto;margin-right:2px;width:10px;height:5px;
      border:solid currentColor;border-width:0 0 1.6px 1.6px;transform:translateY(-2px) rotate(-45deg);
    }
    .ft-language-result[aria-selected=false]:hover{background:var(--quiet);color:var(--action)}
    .ft-language-result[aria-selected=false][data-highlight]{box-shadow:inset 0 0 0 1.5px var(--blue)}
    .ft-language-empty{padding:10px;text-align:center;color:var(--muted)}
    .ft-language-empty[hidden]{display:none}
    select[aria-haspopup=dialog][aria-expanded=true]{background:var(--soft);color:var(--action)}
    .field select[aria-expanded=true]>button>svg{transform:rotate(180deg)}
    @media(pointer:coarse){
      .ft-language-search input[type=search]{min-height:44px;font-size:16px}
      .ft-language-matches{max-height:228px}
      .ft-language-result{min-height:44px}
    }
    @media(forced-colors:active){
      .ft-language-menu{border-color:CanvasText}
      .ft-language-search:focus-within{outline:2px solid Highlight;outline-offset:1px}
      .ft-language-result[data-highlight]{outline:2px solid Highlight;outline-offset:-2px}
    }
  `;
  // 主面板、设置和阅读器在扩展页内处理，播放器只监听自己的影子树。
  const guarded=new WeakSet();
  function guardDismissal(root){
    if(guarded.has(root))return;
    guarded.add(root);
    const customSelect=CSS.supports('appearance','base-select');
    let blocked=null;
    root.addEventListener('pointerdown',event=>{
      if(!event.isTrusted||event.button!==0)return;
      blocked=null;
      const menu=root.querySelector('.ft-language-menu:popover-open');
      const owner=menu?root.querySelector('select[aria-haspopup=dialog][aria-expanded=true]'):
        customSelect&&root.querySelector('select:open');
      if(!owner||menu?.contains(event.target))return;
      // 原生菜单自行处理选项/触发器；直接点另一个下拉，仍用这次手势切换。
      const select=event.target.closest('select:not([multiple])');
      if(select&&(!menu||select!==owner))return;
      // Chrome 在 pointerup 和 click 之间自动收起。先记住这次手势，
      // 否则点击原入口或它的 label 会立刻重开，点到底下的开关则会顺带启用。
      blocked={id:event.pointerId,owner};
      event.preventDefault();event.stopImmediatePropagation();
    },true);
    root.addEventListener('pointercancel',()=>{blocked=null;},true);
    root.addEventListener('click',event=>{
      if(!event.isTrusted||!blocked||event.pointerId!==blocked.id)return;
      event.preventDefault();event.stopImmediatePropagation();
      blocked.owner.focus({preventScroll:true});blocked=null;
    },true);
  }

  // 扩展设置保存时会暂时禁用控件。Chrome 此时把焦点丢到 body，
  // 等本次保存结束再交回入口。用户已离开或开始下一次操作时不抢焦点。
  function restoreAfterSave(select){
    if(!select.disabled||select.getRootNode()!==document||
       (document.activeElement!==select&&document.activeElement!==document.body))return;
    const pending=new AbortController();
    const observer=new MutationObserver(()=>{
      if(select.disabled)return;
      release();
      if(document.hasFocus()&&document.activeElement===document.body)select.focus({preventScroll:true});
    });
    const timer=setTimeout(release,3000);
    function release(){observer.disconnect();pending.abort();clearTimeout(timer);}
    observer.observe(select,{attributes:true,attributeFilter:['disabled']});
    for(const type of ['pointerdown','keydown','focusin','visibilitychange'])
      document.addEventListener(type,release,{capture:true,signal:pending.signal});
  }

  let sheet,count=0;
  const mounted=new WeakSet();
  function attach(select,container=document.body){
    if(!select||mounted.has(select)||typeof HTMLElement.prototype.showPopover!=='function')return;
    mounted.add(select);
    const root=select.getRootNode();
    guardDismissal(root);
    if(!sheet){sheet=new CSSStyleSheet();sheet.replaceSync(styles);}
    if(!root.adoptedStyleSheets.includes(sheet))root.adoptedStyleSheets.push(sheet);
    const menu=document.createElement('div'),input=document.createElement('input');
    const list=document.createElement('div'),empty=document.createElement('div');
    const id='ft-language-'+(++count);
    const label=select.getAttribute('aria-label')||select.labels?.[0]?.firstChild?.textContent.trim()||'语言';
    menu.id=id;menu.className='ft-language-menu';menu.popover='auto';
    menu.setAttribute('role','dialog');menu.setAttribute('aria-label',label);
    const search=document.createElement('label');
    search.className='ft-language-search';
    const icon=document.createElementNS('http://www.w3.org/2000/svg','svg');
    const lens=document.createElementNS(icon.namespaceURI,'path');
    icon.setAttribute('viewBox','0 0 24 24');icon.setAttribute('aria-hidden','true');
    lens.setAttribute('d','M17 10.5a6.5 6.5 0 1 1-13 0 6.5 6.5 0 1 1 13 0Zm-2 4.5 5.5 5.5');
    icon.append(lens);search.append(icon,input);
    input.type='search';input.placeholder='搜索语言或代码';
    input.autocomplete='off';input.spellcheck=false;input.autofocus=true;
    input.setAttribute('aria-label','搜索'+label);
    input.setAttribute('role','combobox');input.setAttribute('aria-autocomplete','list');
    input.setAttribute('aria-expanded','true');input.setAttribute('aria-controls',id+'-list');
    list.id=id+'-list';list.className='ft-language-matches';
    list.setAttribute('role','listbox');list.setAttribute('aria-label',label);
    empty.className='ft-language-empty';empty.setAttribute('role','status');empty.textContent='没有匹配的语言';
    menu.append(search,list,empty);container.append(menu);
    select.setAttribute('aria-haspopup','dialog');select.setAttribute('aria-controls',id);
    select.setAttribute('aria-expanded','false');
    let matches=[],active=-1,composition=false;
    const open=()=>menu.matches(':popover-open');
    function position(){
      const rect=select.getBoundingClientRect();
      if(!rect.width||!rect.height||select.matches(':disabled')){close(false);return;}
      const below=innerHeight-rect.bottom-10,above=rect.top-10;
      const topSide=below<246&&above>below;
      menu.style.maxHeight=Math.min(innerHeight-12,Math.max(94,topSide?above:below))+'px';
      const left=rect.left+rect.width/2>innerWidth/2?rect.right-menu.offsetWidth:rect.left;
      menu.style.left=Math.max(6,Math.min(left,innerWidth-menu.offsetWidth-6))+'px';
      menu.style.top=Math.max(6,Math.min(topSide?rect.top-menu.offsetHeight-4:rect.bottom+4,
        innerHeight-menu.offsetHeight-6))+'px';
    }
    function highlight(index){
      list.children[active]?.removeAttribute('data-highlight');
      active=index;
      const row=list.children[active];
      if(!row){input.removeAttribute('aria-activedescendant');return;}
      row.dataset.highlight='';
      input.setAttribute('aria-activedescendant',row.id);
      if(row.offsetTop<list.scrollTop)list.scrollTop=row.offsetTop;
      else if(row.offsetTop+row.offsetHeight>list.scrollTop+list.clientHeight)
        list.scrollTop=row.offsetTop+row.offsetHeight-list.clientHeight;
    }
    function render(){
      const catalog=searchCatalog();
      const query=normalize(input.value);
      const code=FTCore.languageOfTag(input.value);
      const words=input.value.trim().split(/\s+/).map(normalize).filter(Boolean);
      matches=[];
      const exact=[];
      for(const option of select.options){
        if(option.hidden||option.disabled)continue;
        const entry=catalog.get(option.value);
        const terms=[normalize(option.text),...(entry?.terms||[])];
        if(code&&option.value===code || query&&entry?.codes.includes(query))exact.push(option);
        else if(!query||terms.some(term=>term.includes(query))||
          words.every(word=>terms.some(term=>term.includes(word))))matches.push(option);
      }
      matches=exact.concat(matches);
      const rows=document.createDocumentFragment();
      for(const [i,option] of matches.entries()){
        const row=document.createElement('div'),meta=document.createElement('small');
        const entry=catalog.get(option.value);
        row.className='ft-language-result';row.id=id+'-'+i;row.dataset.result=i;
        row.setAttribute('role','option');row.setAttribute('aria-selected',String(option.selected));
        const name=document.createElement('span');
        name.textContent=option.text;
        row.append(name);
        meta.textContent=[entry?.english!==option.text?entry?.english:'',entry?.code].filter(Boolean).join(' · ');
        if(meta.textContent)row.append(meta);
        rows.append(row);
      }
      active=-1;list.replaceChildren(rows);list.scrollTop=0;
      empty.hidden=matches.length>0;
      if(open())position();
      const selected=matches.findIndex(option=>option.selected);
      highlight(matches.length?query?0:Math.max(selected,0):-1);
    }
    const observer=new MutationObserver(()=>{if(open())render();});
    function close(focus){
      if(open())menu.hidePopover();
      if(focus)select.focus({preventScroll:true});
    }
    function show(){
      if(open()){close(true);return;}
      if(select.matches(':disabled'))return;
      input.value='';composition=false;
      menu.showPopover({source:select});render();
      input.focus({preventScroll:true});
    }
    menu.addEventListener('beforetoggle',event=>{
      const expanded=event.newState==='open';
      select.setAttribute('aria-expanded',String(expanded));
      if(expanded){
        observer.observe(select,{attributes:true,attributeFilter:['disabled','hidden'],subtree:true,childList:true});
        window.addEventListener('resize',position);
        window.addEventListener('scroll',position,true);
        if(root!==document)root.addEventListener('scroll',position,true);
      }else{
        observer.disconnect();
        window.removeEventListener('resize',position);
        window.removeEventListener('scroll',position,true);
        if(root!==document)root.removeEventListener('scroll',position,true);
      }
    });
    function choose(index){
      const option=matches[index];
      if(!option||option.hidden||option.disabled||select.matches(':disabled')||!select.contains(option))return;
      const changed=!option.selected;
      option.selected=true;
      close(true);
      if(changed){
        select.dispatchEvent(new Event('input',{bubbles:true,composed:true}));
        select.dispatchEvent(new Event('change',{bubbles:true}));
        restoreAfterSave(select);
      }
    }
    // 保留实际 select 的值和各入口现有的 change 处理。
    select.addEventListener('pointerdown',event=>{
      if(event.isTrusted&&event.button===0)event.preventDefault();
    });
    select.addEventListener('click',event=>{
      if(!event.isTrusted)return;
      event.preventDefault();show();
    });
    select.addEventListener('keydown',event=>{
      if(!event.isTrusted||event.isComposing||event.ctrlKey||event.metaKey)return;
      if(['Enter',' ','ArrowDown','ArrowUp','Home','End','F4'].includes(event.key)){
        event.preventDefault();show();
      }else if(event.key.length===1&&!event.altKey){
        event.preventDefault();show();
        input.value=event.key;render();
      }
    });
    input.addEventListener('input',render);
    input.addEventListener('compositionstart',()=>{composition=true;});
    input.addEventListener('compositionend',()=>{composition=false;render();});
    input.addEventListener('keydown',event=>{
      if(!event.isTrusted||event.isComposing||composition||event.keyCode===229)return;
      if(event.key==='Escape'){
        event.preventDefault();event.stopPropagation();close(true);
      }else if(event.key==='Enter'){
        event.preventDefault();choose(active);
      }else if(event.key==='ArrowDown'||event.key==='ArrowUp'){
        event.preventDefault();
        if(matches.length)highlight((active+(event.key==='ArrowDown'?1:-1)+matches.length)%matches.length);
      }else if(event.key==='Tab'){
        close(true);
      }
    });
    list.addEventListener('pointerover',event=>{
      const name=event.target.closest('[data-result]')?.querySelector('span');
      if(name)name.title=name.scrollWidth>name.clientWidth?name.textContent:'';
    });
    list.addEventListener('click',event=>{
      const row=event.target.closest('[data-result]');
      if(event.isTrusted&&row)choose(Number(row.dataset.result));
    });
  }
  globalThis.FTLanguagePicker=Object.freeze({attach});
})();
