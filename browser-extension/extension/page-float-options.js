(() => {
  'use strict';
  const root=document.getElementById('pageFloat');
  root.innerHTML=`
    <div class="floating-example" aria-hidden="true">
      <div class="demo-article"><i></i><i></i><i></i><i></i></div>
      <span>FT</span>
    </div>
    <p class="tool-lead">在网页右侧显示 FT 按钮。点击翻译，再点查看原文。</p>
    <label class="direction-row">翻译方向<select id="floatDirection" disabled>
      <option value="en">英语 → 简体中文</option><option value="zh">简体中文 → 英语</option>
    </select></label>
    <p class="tool-footnote">开启时，Chrome 会请求读取和更改 HTTP、HTTPS 网站内容的权限。点击浮标后才会翻译，仍遵守站点规则。</p>
    <button class="commit" id="floatEnable" type="button" aria-pressed="false" disabled>开启浮标</button>
    <p id="floatStatus" role="status"></p>`;
  const toggle=document.getElementById('floatEnable');
  const direction=document.getElementById('floatDirection');
  const status=document.getElementById('floatStatus');
  const send=(op,data={})=>chrome.runtime.sendMessage({op,...data});
  let settings,busy=false;
  function render(note){
    toggle.disabled=direction.disabled=busy||!settings;
    root.classList.toggle('is-on',!!settings?.enabled);
    toggle.textContent=settings?.enabled?'关闭浮标':'开启浮标';
    toggle.setAttribute('aria-pressed',String(!!settings?.enabled));
    if(settings)direction.value=settings.source;
    status.textContent=note||(settings?.enabled?'已开启。使用已保存的网页翻译服务。':'');
  }
  async function refresh(){
    if(busy)return;
    try{
      const result=await send('float-settings');
      if(!result?.ok)throw Error();
      settings=result;
      render();
    }catch{render('无法读取浮标设置，请重新打开此页。');}
  }
  async function save(enabled,source,request){
    busy=true;
    render('正在更新浮标设置。');
    let note='';
    try{
      if(request&&document.body.dataset.surface==='popup'){
        // 原生授权会让弹窗失焦，交由原有后台入口完成开启。
        const result=await send('float-toggle-popup',{enabled:true});
        if(result?.error==='float-denied'){note='未授予站点访问权限，浮标保持关闭。';return;}
        if(!result?.ok)throw Error();
        settings=result;
        return;
      }
      if(request){
        // permissions.request 必须在开启按钮的点击调用中发起。
        const granted=await chrome.permissions.request({origins:['http://*/*','https://*/*']});
        if(!granted){note='未授予站点访问权限，浮标保持关闭。';return;}
      }
      const result=await send('float-save',{enabled,source});
      if(!result?.ok)throw Error();
      settings=result;
    }catch{
      const current=await send('float-settings').catch(()=>null);
      if(current?.ok)settings=current;
      note='更新失败，请检查浏览器的扩展站点访问设置。';
    }finally{
      busy=false;
      render(note);
    }
  }
  toggle.addEventListener('click',()=>{
    if(busy||!settings)return;
    if(!settings.enabled&&document.body.dataset.surface==='popup'&&!inlineTools.canLeave())return;
    void save(!settings.enabled,direction.value,!settings.enabled);
  });
  direction.addEventListener('change',()=>{if(!busy&&settings)void save(settings.enabled,direction.value,false);});
  const visible=()=>!root.closest('[hidden]')&&!document.hidden;
  chrome.storage.onChanged.addListener((changes,area)=>{if(visible()&&area==='local'&&changes.ftPageFloat)void refresh();});
  document.addEventListener('visibilitychange',()=>{if(visible())void refresh();});
  globalThis.FTFloatPanel={refresh};
  if(document.body.dataset.surface!=='popup')void refresh();
})();
