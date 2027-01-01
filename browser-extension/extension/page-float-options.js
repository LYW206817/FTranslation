(() => {
  'use strict';
  const root=document.getElementById('pageFloat');
  root.innerHTML=`
    <div class="floating-example" aria-hidden="true">
      <div class="demo-article"><i></i><i></i><i></i><i></i></div>
      <span><img src="icon-64.png" alt=""></span>
    </div>
    <p class="tool-lead">点击浮标切换网页译文或视频字幕。在 TikTok，网页浮标翻译页面文字，播放器内的按钮控制字幕。拖动调整高度，松手后自动贴到较近的一侧。</p>
    <label class="direction-row">原文语言<select id="floatDirection" disabled></select></label>
    <label class="direction-row">译文语言<select id="floatTarget" disabled></select></label>
    <p class="tool-footnote">开启时，Chrome 会请求读取和更改 HTTP、HTTPS 网站内容的权限。点击浮标后才会翻译，仍遵守站点规则。</p>
    <button class="commit" id="floatEnable" type="button" aria-pressed="false" disabled>开启浮标</button>
    <p id="floatStatus" role="status"></p>`;
  const example=root.querySelector('.floating-example');
  function preview(position){
    const valid=Number.isFinite(position?.x)&&Number.isFinite(position?.y);
    example.dataset.edge=valid&&position.x<.5?'left':'right';
    example.style.setProperty('--float-y',(valid?position.y*100:45)+'%');
  }
  const toggle=document.getElementById('floatEnable');
  const direction=document.getElementById('floatDirection');
  const target=document.getElementById('floatTarget');
  const status=document.getElementById('floatStatus');
  const send=(op,data={})=>chrome.runtime.sendMessage({op,generation:FTToolSession.generation,...data});
  for(const [select,role] of [[direction,'source'],[target,'target']]){
    if(role==='source')select.add(new Option(FTCore.languageLabel('auto'),'auto'));
    for(const [code,entry] of FTCore.languageOptions(undefined,role))
      if(code!=='auto')select.add(new Option(entry.label,code));
    FTLanguagePicker.attach(select);
  }
  let settings,draft,busy=false,refreshPending=false,refreshId=0,dirty=true;
  function setSettings(result){
    if(settings?.provider!==result.provider||settings?.source!==result.source||settings?.target!==result.target)draft=null;
    settings=result;
  }
  function renderOptions(select,role,value,source){
    for(const option of select.options){
      const supported=FTCore.supportsLanguage(settings.provider,option.value,role);
      // 已保存的语向在更换服务后可能不可用。只有当前值仍可见，其余只展示当前服务提供的语种。
      option.hidden=!supported&&option.value!==value;
      option.disabled=!supported||role==='target'&&option.value===source;
    }
    select.value=value;
  }
  function render(note){
    toggle.disabled=direction.disabled=target.disabled=busy||!settings;
    root.classList.toggle('is-on',!!settings?.enabled);
    toggle.textContent=settings?.enabled?'关闭浮标':'开启浮标';
    toggle.setAttribute('aria-pressed',String(!!settings?.enabled));
    if(settings){
      const pair=draft||settings;
      renderOptions(direction,'source',pair.source,pair.source);
      renderOptions(target,'target',pair.target,pair.source);
    }
    status.textContent=note||(settings&&!settings.supported?'当前服务不支持已保存的语向，请重新选择。':
      settings?.providerName?'使用'+settings.providerName+'。':'');
  }
  async function refresh(){
    dirty=false;
    const id=++refreshId;
    if(busy){refreshPending=true;return;}
    try{
      const result=await send('float-settings');
      if(id!==refreshId)return;
      if(!result?.ok)throw Error();
      setSettings(result);
      render();
    }catch{
      if(id===refreshId){dirty=true;render('无法读取浮标设置，请重新打开此页。');}
    }
  }
  async function save(enabled,source,output,request){
    refreshId++;
    busy=true;
    render('正在更新浮标设置。');
    let note='';
    try{
      if(request&&document.body.dataset.surface==='popup'){
        // 原生授权会让弹窗失焦，交由原有后台入口完成开启。
        const result=await send('float-toggle-popup',{enabled:true});
        if(result?.error==='float-denied'){note='未授予站点访问权限，浮标保持关闭。';return;}
        if(!result?.ok)throw Error();
        setSettings(result);
        return;
      }
      if(request){
        // permissions.request 必须在开启按钮的点击调用中发起。
        const granted=await chrome.permissions.request({origins:['http://*/*','https://*/*']});
        if(!granted){note='未授予站点访问权限，浮标保持关闭。';return;}
      }
      const result=await send('float-save',{enabled,source,target:output});
      if(result?.error==='language-provider'){note='当前网页翻译服务不支持此语向，请重新选择。';refreshPending=true;return;}
      if(!result?.ok)throw Error();
      setSettings(result);
    }catch{
      const current=await send('float-settings').catch(()=>null);
      if(current?.ok)setSettings(current);
      note='更新失败，请检查浏览器的扩展站点访问设置。';
    }finally{
      busy=false;
      render(note);
      if(refreshPending){refreshPending=false;void refresh();}
    }
  }
  toggle.addEventListener('click',()=>{
    if(busy||!settings)return;
    if(!settings.enabled&&document.body.dataset.surface==='popup'&&!inlineTools.canLeave())return;
    void save(!settings.enabled,settings.source,settings.target,!settings.enabled);
  });
  function changePair(source,output){
    draft={source,target:output};
    if(!FTCore.supportsPair(settings.provider,source,output)){
      render('请选择当前网页翻译服务支持的原文语言和译文语言。');
      return;
    }
    void save(settings.enabled,source,output,false);
  }
  direction.addEventListener('change',()=>{
    if(busy||!settings)return;
    const source=direction.value,output=source===target.value?FTCore.defaultTarget(source):target.value;
    changePair(source,output);
  });
  target.addEventListener('change',()=>{
    if(!busy&&settings)changePair(direction.value,target.value);
  });
  const visible=()=>!root.closest('[hidden]')&&!document.hidden;
  function invalidate(){
    dirty=true;
    if(visible())void refresh();
  }
  chrome.storage.onChanged.addListener((changes,area)=>{
    if(area!=='local')return;
    if(changes.ftPageFloatPosition)preview(changes.ftPageFloatPosition.newValue);
    if(changes.ftPageFloat||changes.ftPopupPreferences)invalidate();
  });
  chrome.permissions.onAdded.addListener(invalidate);
  chrome.permissions.onRemoved.addListener(invalidate);
  chrome.storage.local.get('ftPageFloatPosition').then(data=>{
    if(!example.dataset.edge)preview(data.ftPageFloatPosition);
  }).catch(()=>{});
  document.addEventListener('visibilitychange',()=>{if(visible())void refresh();});
  globalThis.FTFloatPanel={refresh,open:()=>{if(dirty)return refresh();}};
})();
