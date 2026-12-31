/* 启用的浮标只查询本地规则，用户点击前不启动正文脚本或读取正文。 */
(() => {
  'use strict';
  if(window!==window.top||globalThis.__ftPageFloatV1)return;
  globalThis.__ftPageFloatV1=true;
  const host=document.createElement('div');
  host.dataset.ftPageFloat='';
  const root=host.attachShadow({mode:'closed'});
  const style=new CSSStyleSheet();
  style.replaceSync(`
    :host{all:initial!important;position:fixed!important;inset:45% 12px auto auto!important;z-index:2147483646!important;display:block!important}
    button{box-sizing:border-box;cursor:pointer;display:grid;place-items:center;width:40px;height:40px;padding:0;
      border:1px solid #fff9;border-radius:50%;background:#155e57;color:white;font:bold 15px/1 system-ui,sans-serif;
      box-shadow:0 2px 8px #0004;position:relative}
    button:hover{background:#0e4c48}
    button:focus-visible{outline:3px solid #33998b;outline-offset:3px}
    button[aria-disabled="true"]{opacity:.75;cursor:progress}
    :host([data-state=translated]) button::after{content:"";position:absolute;right:5px;top:5px;
      width:7px;height:7px;border-radius:50%;background:#96f2c8}
    @media(forced-colors:active){button{border-color:ButtonText}}
  `);
  root.adoptedStyleSheets=[style];
  const button=document.createElement('button');
  button.type='button';
  button.textContent='FT';
  root.append(button);

  let epoch=0,busy=false,timer;
  const send=op=>chrome.runtime.sendMessage({op,url:location.href});
  function show({state,source,provider}){
    const action={translated:'暂停翻译，显示原文',paused:'显示译文',pending:'正在开启网页翻译',ready:'立即翻译'}[state];
    const label=action+' · '+(source==='zh'?'中译英':'英译中')+' · '+provider;
    host.dataset.state=state;
    button.title=label;
    button.setAttribute('aria-label',label);
    button.setAttribute('aria-disabled',String(busy||state==='pending'));
    if(!host.isConnected)document.documentElement.append(host);
  }
  async function refresh(){
    const token=++epoch;
    const status=await send('float-status').catch(()=>null);
    if(token!==epoch)return;
    if(status?.visible&&document.documentElement)show(status);
    else host.remove();
  }
  function schedule(delay=0){
    clearTimeout(timer);
    timer=setTimeout(refresh,delay);
  }
  button.addEventListener('click',async event=>{
    if(!event.isTrusted||document.hidden||busy||button.getAttribute('aria-disabled')==='true')return;
    busy=true;
    button.setAttribute('aria-disabled','true');
    const result=await send('float-toggle').catch(()=>null);
    busy=false;
    await refresh();
    if(host.isConnected&&!result?.ok&&result?.error!=='busy'){
      const note='网页翻译未能开启，请在扩展弹窗查看当前状态';
      button.title=note;
      button.setAttribute('aria-label',note);
    }
  });
  chrome.runtime.onMessage.addListener((m,s)=>{
    if(s.id===chrome.runtime.id&&['read-page','page-display','clear'].includes(m.op))schedule(100);
  });
  chrome.storage.onChanged.addListener((changes,area)=>{
    if(area==='local'&&(changes.ftPageFloat||changes.ftPageSiteRules||changes.ftPopupPreferences))schedule();
  });
  for(const event of ['hashchange','popstate','pageshow'])window.addEventListener(event,()=>schedule());
  window.navigation?.addEventListener('currententrychange',()=>schedule());
  document.addEventListener('visibilitychange',()=>{if(!document.hidden)schedule();});
  if(document.documentElement)void refresh();
  else{
    const waitForRoot=new MutationObserver(()=>{
      if(!document.documentElement)return;
      waitForRoot.disconnect();
      void refresh();
    });
    waitForRoot.observe(document,{childList:true});
  }
})();
