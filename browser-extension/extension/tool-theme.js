/* 阅读页、设置页沿用快捷栏的外观选择。页面不会在本机保存文件或正文。 */
(() => {
  const root=document.documentElement, colors=matchMedia('(prefers-color-scheme: dark)');
  const apply=value=>{
    root.dataset.theme=['light','dark'].includes(value)?value:'system';
    root.dataset.tone=root.dataset.theme==='system'?(colors.matches?'dark':'light'):root.dataset.theme;
  };
  apply();
  const key='ftPopupPreferences';
  chrome.storage.local.get(key).then(saved=>apply(saved[key]?.theme)).catch(()=>apply());
  chrome.storage.onChanged.addListener((changes,area)=>{
    if(area==='local'&&changes[key])apply(changes[key].newValue?.theme);
  });
  colors.addEventListener('change',()=>apply(root.dataset.theme));
  if(document.body?.dataset.surface==='reader'){
    const query=new URLSearchParams(location.search);
    root.dataset.mode=query.get('image')==='1'&&!query.has('import')?'image':'pdf';
  }
  const back=document.getElementById('returnTab');
  if(back)chrome.tabs.getCurrent().then(tab=>{
    if(!Number.isInteger(tab?.openerTabId))return;
    back.hidden=false;
    back.onclick=async()=>{
      try{await chrome.tabs.update(tab.openerTabId,{active:true});}
      catch{back.hidden=true;}
    };
    chrome.tabs.onRemoved.addListener(id=>{if(id===tab.openerTabId)back.hidden=true;});
  });
})();
