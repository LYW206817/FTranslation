/* 保留原生 select 的选择行为和键盘导航。设置表单和预留协议的选项均在本脚本之前创建。 */
(() => {
  'use strict';
  if(!CSS.supports('appearance','base-select'))return;
  const symbols={
    dual:'dual',target:'translation',source:'original',auto:'swap','':'swap',en:'english',zh:'chinese',
    main:'article',all:'whole',site:'rules',page:'page',input:'pen',video:'captions',
    pair:'captions',
    system:'system',light:'sun',dark:'moon',manual:'pointer',off:'off',replace:'replace',preview:'preview',
    'openai-compatible':'connector',deepl:'terms'
  };
  // 语言名有时比快捷栏长。只裁切收起时的文字，菜单和原生选择值保留全名。
  for(const select of document.querySelectorAll('.pair select,.setting-languages select,#videoDirection,#videoTarget,#pairDirection,#pairTarget,#floatDirection,#floatTarget')){
    select.classList.add('language-select');
    const button=document.createElement('button');
    button.type='button';
    const value=document.createElement('selectedcontent');
    button.append(value);
    select.prepend(button);
    select.addEventListener('pointerenter',()=>{
      select.title=value.scrollWidth>value.clientWidth?select.selectedOptions[0]?.text||'':'';
    });
  }
  for(const option of document.querySelectorAll('select:not([multiple]) option')){
    const id=symbols[option.value];
    if(!id)continue;
    const svg=document.createElementNS('http://www.w3.org/2000/svg','svg');
    const use=document.createElementNS(svg.namespaceURI,'use');
    use.setAttribute('href','tool-icons.svg#'+id);
    svg.setAttribute('aria-hidden','true');
    svg.setAttribute('class','ticon');
    svg.append(use);
    const label=document.createElement('span');
    label.textContent=option.textContent;
    option.replaceChildren(svg,label);
  }
})();
