/* 快捷选择即时保存。高级设置保留显式保存、仅本次和多窗口冲突检查。 */
(() => {
  'use strict';
  const $=id=>document.getElementById(id);
  const S=FTServices;
  const equal=(a,b)=>JSON.stringify(a)===JSON.stringify(b);
  const colors=matchMedia('(prefers-color-scheme: dark)');
  function theme(value){
    const root=document.documentElement;
    root.dataset.theme=value;
    root.dataset.tone=value==='system'?(colors.matches?'dark':'light'):value;
  }
  function icon(id){
    const svg=document.createElementNS('http://www.w3.org/2000/svg','svg');
    const use=document.createElementNS(svg.namespaceURI,'use');
    use.setAttribute('href',id==='google'?'tool-icons.svg#google':'#i-'+id);
    svg.setAttribute('aria-hidden','true');
    svg.append(use);
    return svg;
  }
  function mark(id){
    if(id==='microsoft'){
      const grid=document.createElement('span');
      grid.className='mark ms';
      for(let i=0;i<4;i++)grid.append(document.createElement('i'));
      return grid;
    }
    if(id==='ft'){
      const logo=document.createElement('img');
      logo.src='icon-32.png';
      logo.className='mark';
      logo.alt='';
      return logo;
    }
    const logo=icon(id==='google'?'google':'connector');
    logo.classList.add('mark',id);
    return logo;
  }
  function create({send,notify,onClose}){
    let saved=S.defaults(),draft=null,site=null,scope='site';
    const overrides={},picked=new Set();
    let view='home',editing=-1,busy=false;
    const provider=scene=>overrides[scene]||saved.providers[scene];
    const selection=kind=>picked.has(kind)?draft.providers[kind]:provider(kind);
    const serviceName=(scene,id)=>S.resolve(scene,id)?.name||'不可用';
    const hasParent=()=>!!site?.rule.host&&site.rule.host!==site.host;
    const scene=()=>$('scene').value;
    function load(record){
      const preferences=record===undefined?S.defaults():S.normalize(record);
      if(!preferences)throw new Error('preferences');
      saved=preferences;
      theme(saved.theme);
    }
    colors.addEventListener('change',()=>theme(draft?.theme||saved.theme));
    function show(next){
      view=next;
      const home=view==='home',editor=view==='editor',list=view==='services';
      $('home').hidden=$('shortcuts').hidden=!home;
      $('settings').setAttribute('aria-controls',home?'quickSettings':'preferences');
      $('preferences').hidden=home;
      $('settings').setAttribute('aria-expanded',String(!home));
      $('settings').setAttribute('aria-label',home?'翻译设置':'取消设置');
      $('settings').querySelector('use').setAttribute('href',home?'#i-gear':'#i-close');
      $('editor').hidden=!editor;
      $('services').hidden=$('saveBar').hidden=editor;
      $('services').setAttribute('aria-expanded',String(list));
      $('serviceList').hidden=!list;
      $('useOnce').hidden=true;
      $('settingsBody').hidden=editor;
      notify('');
      if(home)return;
      $('currentService').hidden=list;
      $('currentService').textContent=serviceName('page',selection('page'))+
        (overrides.page&&!picked.has('page')?' · 仅本次':'');
      if(list)renderList();
      $('settingsBody').scrollTop=0;
    }
    function open(context){
      if(busy)return;
      if(view!=='home'){close();return;}
      site=context;
      draft=structuredClone(saved);
      picked.clear();
      $('scene').value='page';
      $('scope').value=scope;
      $('theme').value=draft.theme;
      $('siteSection').hidden=!site;
      if(site){
        const rule=site.rule;
        $('allowSite').checked=rule.mode!=='off';
        $('previewOnly').checked=rule.input==='preview';
        $('allowSite').disabled=hasParent();
        $('previewOnly').disabled=hasParent()||!$('allowSite').checked;
        $('sitePolicy').textContent=hasParent()?'继承 '+rule.host+'，请在站点规则中编辑':site.host;
        $('advancedSite').href=$('siteSettings').href;
        const siteOption=$('scope').options[0];
        (siteOption.querySelector('span')||siteOption).textContent='站点默认 · '+(rule.bodySelectors?.length?'指定正文':rule.scope==='all'?'整页':'正文优先');
      }
      show('options');
      $('services').focus({preventScroll:true});
    }
    function close(){
      if(busy)return;
      draft=null;
      site=null;
      clearEditor();
      theme(saved.theme);
      show('home');
      onClose();
      $('settings').focus({preventScroll:true});
    }
    function sitePatch(){
      if(!site||hasParent())return null;
      const mode=$('allowSite').checked?'manual':'off';
      const input=$('previewOnly').checked?'preview':'replace';
      if(mode===site.rule.mode&&input===site.rule.input)return null;
      return {host:site.host,before:site.rule,mode,input};
    }
    async function choose(kind,id){
      const appearance=kind==='theme';
      if(!appearance&&!S.resolve(kind,id))return false;
      if(id===(appearance?saved.theme:provider(kind))&&!overrides[kind])return true;
      const preferences=S.normalize(appearance?{...saved,theme:id}:{...saved,providers:{...saved.providers,[kind]:id}});
      if(!preferences)return false;
      const result=await send('popup-settings',{preferences,previous:saved});
      if(result?.ok){
        saved=preferences;
        delete overrides[kind];
        if(appearance)theme(saved.theme);
        return true;
      }
      if(result?.error==='stale'){
        load((await chrome.storage.local.get(S.key))[S.key]);
        notify('设置已更新，请重新选择。');
      }else notify('未能保存设置，请重试。');
      return false;
    }
    async function save(){
      if(busy||!draft||view==='editor')return;
      // 只把明确选择的场景设为默认，编辑其他选项时保留临时服务。
      if(view==='services'&&!$('useOnce').hidden){
        draft.providers[scene()]=selection(scene());
        picked.add(scene());
      }
      const checked=S.normalize(draft);
      if(!checked){notify('请检查服务配置后重试。');return;}
      busy=true;
      $('preferences').inert=$('settings').disabled=true;
      notify('');
      let result;
      try{
        result=await send('popup-settings',{preferences:checked,previous:saved,site:sitePatch()});
      }catch{result=null;}
      finally{
        busy=false;
        $('preferences').inert=$('settings').disabled=false;
      }
      if(!result?.ok){
        notify(result?.error==='stale'?'设置已更新，请重新打开弹窗再修改。':'未能保存，请检查站点和配置后重试。');
        return;
      }
      for(const kind of picked)delete overrides[kind];
      saved=checked;
      scope=$('scope').value;
      close();
    }
    function renderList(){
      const kind=scene();
      const list=$('providers');
      list.replaceChildren();
      for(const item of S.choices(kind)){
        const button=document.createElement('button');
        button.type='button';
        button.className='pick';
        button.dataset.provider=item.id;
        const selected=selection(kind)===item.id;
        button.setAttribute('aria-pressed',String(selected));
        const title=document.createElement('span');
        title.textContent=item.name;
        if(item.channel==='account'){
          const cost=document.createElement('small');
          cost.textContent='使用账号共享额度';
          title.append(cost);
        }
        button.append(mark(item.id),title);
        if(selected)button.append(icon('check'));
        button.onclick=()=>{
          picked.add(kind);
          draft.providers[kind]=item.id;
          renderList();
          list.querySelector('[aria-pressed=true]').focus({preventScroll:true});
        };
        list.append(button);
      }
      const profiles=$('profiles');
      profiles.replaceChildren();
      draft.profiles.forEach((item,index)=>{
        const button=document.createElement('button');
        button.type='button';
        button.className='pick';
        button.dataset.profile=String(index);
        const title=document.createElement('span'),note=document.createElement('small');
        title.textContent=item.name;
        note.textContent=S.protocols.find(p=>p.id===item.protocol).name+' · 未接入';
        title.append(note);
        button.append(icon('connector'),title,icon('pen'));
        button.onclick=()=>edit(index);
        profiles.append(button);
      });
      updateSaveBar();
    }
    function updateSaveBar(){
      $('useOnce').hidden=!equal(saved.profiles,draft.profiles)||saved.theme!==draft.theme||
        !!sitePatch()||scope!==$('scope').value;
      $('serviceNote').textContent=$('useOnce').hidden?'点击「完成」保存到本机。预留配置不会发送请求。':
        '「仅本次」关闭弹窗后失效。「完成」设为默认服务。';
    }
    function clearEditor(){
      editing=-1;
      $('editor').reset();
      $('confirmRemoval').hidden=true;
      $('fields').hidden=false;
      for(const input of $('editor').querySelectorAll('input'))input.removeAttribute('aria-invalid');
      $('profileHint').className='subtle';
      $('profileHint').textContent='暂未接入。请勿填写密钥或带凭据的地址。点击「完成」后保存在本机。';
    }
    function syncProtocol(){
      const spec=S.protocols.find(p=>p.id===$('protocol').value);
      $('modelField').hidden=!spec.requiresModel;
      $('address').placeholder=spec.requiresModel?'https://api.example.com/v1':'https://api.example.com';
    }
    function edit(index=-1){
      clearEditor();
      editing=index;
      const item=draft.profiles[index];
      $('editorTitle').textContent=item?'编辑预留配置':'添加自定义 API';
      $('remove').hidden=!item;
      $('protocol').value=item?.protocol||S.protocols[0].id;
      $('profileName').value=item?.name||'';
      $('address').value=item?.address||'';
      $('model').value=item?.model||'';
      syncProtocol();
      show('editor');
      $('protocol').focus({preventScroll:true});
    }
    function validate(){
      const raw={protocol:$('protocol').value,name:$('profileName').value.trim(),
        address:$('address').value.trim(),model:$('modelField').hidden?'':$('model').value.trim()};
      function reject(id,message){
        $(id).setAttribute('aria-invalid','true');
        $(id).focus();
        $('profileHint').className='subtle error';
        $('profileHint').textContent=message;
        return null;
      }
      if(!raw.name||S.choices('video').some(s=>s.name===raw.name)||
         draft.profiles.some((s,i)=>i!==editing&&s.name.toLowerCase()===raw.name.toLowerCase()))
        return reject('profileName','请填写未被使用的服务名称。');
      if(!$('modelField').hidden&&!raw.model)return reject('model','请输入模型名称。');
      const item=S.profile(raw);
      if(!item)return reject('address','请检查服务名称与 HTTPS 地址，移除密钥、账号和查询参数。');
      $('profileHint').className='subtle valid';
      $('profileHint').textContent='格式正确。仅预留配置，未连接服务。';
      return item;
    }
    function back(){
      clearEditor();
      show('services');
      $('addService').focus({preventScroll:true});
    }
    function cancelRemoval(){
      $('fields').hidden=false;
      $('confirmRemoval').hidden=true;
      $('remove').hidden=false;
      $('remove').focus();
    }
    function escape(){
      if(busy)return true;
      if(view==='home')return false;
      if(view==='editor'){
        if(!$('confirmRemoval').hidden)cancelRemoval();
        else back();
      }else if(view==='services'){show('options');$('services').focus();}
      else close();
      return true;
    }
    $('scene').onchange=renderList;
    $('services').onclick=()=>show(view==='services'?'options':'services');
    $('theme').onchange=()=>{draft.theme=$('theme').value;theme(draft.theme);};
    $('allowSite').onchange=()=>$('previewOnly').disabled=!$('allowSite').checked;
    $('options').onchange=()=>{if(view==='services')updateSaveBar();};
    $('saveSettings').onclick=save;
    $('useOnce').onclick=()=>{
      if(view!=='services'||$('useOnce').hidden)return;
      for(const kind of picked){
        if(draft.providers[kind]===saved.providers[kind])delete overrides[kind];
        else overrides[kind]=draft.providers[kind];
      }
      close();
    };
    for(const item of S.protocols)$('protocol').add(new Option(item.name,item.id));
    $('addService').onclick=()=>edit();
    $('back').onclick=back;
    $('protocol').onchange=syncProtocol;
    $('editor').oninput=e=>{
      e.target.removeAttribute('aria-invalid');
      $('profileHint').className='subtle';
      $('profileHint').textContent='仅预留配置，不连接服务。请勿填写密钥。';
    };
    $('validate').onclick=validate;
    $('editor').onsubmit=e=>{
      e.preventDefault();
      const item=validate();
      if(!item)return;
      if(editing<0)draft.profiles.push(item);
      else draft.profiles[editing]=item;
      back();
    };
    $('remove').onclick=()=>{
      $('confirmRemoval').hidden=false;
      $('remove').hidden=$('fields').hidden=true;
      $('keep').focus();
    };
    $('keep').onclick=cancelRemoval;
    $('confirm').onclick=()=>{
      if(editing<0)return;
      draft.profiles.splice(editing,1);
      back();
    };
    const saveSite=site=>send('popup-settings',{site,preferences:saved,previous:saved});
    return {load,open,escape,provider,serviceName,choose,saveSite,get theme(){return saved.theme;},
      get scope(){return scope;},set scope(value){scope=value;},get visible(){return view!=='home';}};
  }
  globalThis.FTPopupSettings=Object.freeze({create,mark});
})();
