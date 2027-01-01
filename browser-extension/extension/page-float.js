/* 启用的浮标只查询本地规则，用户点击前不启动正文脚本或读取正文。 */
(() => {
  'use strict';
  const hasContext=()=>!!globalThis.chrome?.runtime?.id;
  const contextLost=error=>!hasContext()||error?.message==='Extension context invalidated.';
  if(window!==window.top||globalThis.__ftPageFloatV1||!hasContext()||!chrome.storage?.onChanged)return;
  globalThis.__ftPageFloatV1=true;
  const lifetime=new AbortController(),{signal}=lifetime;
  // 同一页的两个脚本都运行在扩展隔离环境，加载顺序取决于可选浮标权限。
  const overlays=globalThis.FTOverlays??={};
  const host=document.createElement('div');
  host.dataset.ftPageFloat='';
  overlays.float=host;
  host.toggleAttribute('data-covered',!!overlays.panel);
  const root=host.attachShadow({mode:'closed'});
  const style=new CSSStyleSheet();
  style.replaceSync(`
    :host{all:initial!important;position:fixed!important;inset:clamp(8px,45%,100% - 46px) 0 auto auto!important;
      z-index:2147483646!important;display:block!important}
    :host([data-video]){inset:clamp(60px,28%,100% - 54px) 0 auto auto!important}
    :host([data-positioned]){inset:var(--ft-inset)!important}
    :host([data-covered]){display:none!important}
    button{box-sizing:border-box;cursor:pointer;touch-action:none;user-select:none;display:grid;place-items:center;width:42px;height:38px;padding:0;
      border:1px solid #1027561a;border-right-color:transparent;border-radius:20px 0 0 20px;background:#fff;position:relative;
      box-shadow:0 3px 14px #101e3b24,0 1px 3px #101e3b15;transition:background .16s,box-shadow .16s}
    :host([data-edge=left]) button{border-radius:0 20px 20px 0;border-color:#1027561a;border-left-color:transparent}
    :host([data-dragging]) button{cursor:grabbing;border-radius:20px;border-color:#1027561a;box-shadow:0 6px 16px #0c235942,0 0 0 2px #82a6ff}
    svg{width:24px;height:24px;display:block;pointer-events:none}
    button:hover{background:#f2f6ff;box-shadow:0 4px 18px #112d6e35,0 2px 5px #101e3b14}
    button:focus-visible{outline:2px solid #3564fa;outline-offset:-3px}
    button::after,button::before{content:"";display:none;position:absolute;box-sizing:border-box}
    :host([data-state=translated]) button[aria-disabled=false]::before,:host([data-state=paused]) button[aria-disabled=false]::before{
      display:block;left:-4px;bottom:-3px;width:15px;height:15px;border:1.5px solid white;border-radius:50%;background:#285bea}
    :host([data-state=translated]) button[aria-disabled=false]::after{display:block;left:2px;bottom:1.5px;width:4px;height:7px;
      border:solid white;border-width:0 1.6px 1.6px 0;transform:rotate(45deg)}
    :host([data-state=paused]) button[aria-disabled=false]::before{background:#52627e}
    :host([data-state=paused]) button[aria-disabled=false]::after{display:block;left:1px;bottom:1.5px;width:5px;height:6px;
      border:solid white;border-width:0 1.5px}
    :host([data-edge=left]) button[aria-disabled=false]::before{left:auto;right:-4px}
    :host([data-edge=left][data-state=translated]) button[aria-disabled=false]::after{left:auto;right:2px}
    :host([data-edge=left][data-state=paused]) button[aria-disabled=false]::after{left:auto;right:1px}
    button[aria-disabled=true]{cursor:progress}
    button[aria-disabled=true] svg{opacity:.24}
    button[aria-disabled=true]::after{display:block;width:18px;height:18px;
      border-radius:50%;border:2px solid #285bea;border-right-color:transparent;animation:spin .8s linear infinite}
    @keyframes spin{to{transform:rotate(360deg)}}
    @media(prefers-reduced-motion:reduce){button,button::after{animation:none!important;transition:none}}
    @media(forced-colors:active){button{border-color:ButtonText}button::before,svg{forced-color-adjust:none}}
  `);
  root.adoptedStyleSheets=[style];
  const button=document.createElement('button');
  button.type='button';
  FTFloatBrand.logo(button);root.append(button);
  button.setAttribute('aria-description','拖动后自动贴边，左右键换边，上下键微调高度，Home 恢复默认位置');
  const placement=globalThis.FTFloatPosition?.attach(host,button,'ftPageFloatPosition');

  let epoch=0,busy=false,timer,visibleStatus;
  async function send(op,timeout){
    if(signal.aborted||!hasContext())return {ok:false,error:'context-lost'};
    const until=Date.now()+timeout;
    let deadline;
    try{
      const response=chrome.runtime.sendMessage({op,url:location.href,until,videoKey:overlays.videoShortcutKey});
      return await Promise.race([response,new Promise(resolve=>{
        deadline=setTimeout(()=>resolve({ok:false,error:'timeout'}),timeout);
      })]);
    }catch(error){return {ok:false,error:contextLost(error)?'context-lost':'connection'};}
    finally{clearTimeout(deadline);}
  }
  const updateBusy=()=>button.setAttribute('aria-disabled',String(busy||host.dataset.state==='pending'));
  function hide(){visibleStatus=undefined;placement?.cancel();host.remove();}
  function retire(){
    if(signal.aborted)return;
    epoch++;
    clearTimeout(timer);
    lifetime.abort();
    hide();
    if(overlays.float===host)delete overlays.float;
    if(overlays.refreshFloat===schedule)delete overlays.refreshFloat;
    // 重载时 Chrome 可能先撤销 API，再移除旧脚本仍能读到的运行时 ID。
    try{placement?.dispose();}
    catch(error){if(!contextLost(error))throw error;}
  }
  const readerFor=status=>!overlays.videoShortcutKey&&status?.pageRunId&&status.url===location.href?globalThis.FTReaderDisplay:undefined;
  function showDisplay(status,display){
    show(display?{...status,state:display==='source'?'paused':'translated'}:status);
  }
  function showFailure(note){
    button.title=note;
    button.setAttribute('aria-label',note);
  }
  function show({state,source,direction,provider,video,combined}){
    const action=video?{translated:'关闭字幕翻译',pending:'正在开启字幕翻译',ready:'开启字幕翻译'}[state]:
      combined&&state==='translated'?'暂停网页翻译并关闭视频字幕':
      combined&&['ready','paused','pending'].includes(state)?(state==='pending'?'正在开启网页和视频字幕翻译':'开启网页和视频字幕翻译'):
      {translated:'暂停网页翻译，显示原文',paused:'显示网页译文',pending:'正在开启网页翻译',ready:'立即翻译网页',
        'language-provider':'当前服务不支持此语向，请在网页浮标设置中调整'}[state];
    const label=[action,direction||(source==='auto'?'自动识别':source==='zh'?'中译英':'英译中'),provider].filter(Boolean).join(' · ');
    host.dataset.state=state;
    host.toggleAttribute('data-video',!!video);
    host.toggleAttribute('data-combined',!!combined);
    button.title=label+' · 拖动后自动贴边';
    button.setAttribute('aria-label',label);
    updateBusy();
    if(!host.isConnected){
      // 扩展重新加载后，Chrome 可能仍保留旧脚本创建的浮标。
      for(const stale of document.documentElement.querySelectorAll(':scope > div[data-ft-page-float]'))stale.remove();
      document.documentElement.append(host);
    }
  }
  async function refresh(){
    if(signal.aborted)return false;
    const token=++epoch,url=location.href;
    const status=await send('float-status',2000);
    if(status?.error==='context-lost'||!hasContext()){retire();return false;}
    if(token!==epoch||location.href!==url)return false;
    if(!status?.ok){
      if(['auth','reload'].includes(status?.error))hide();
      else if(host.isConnected&&!busy){
        if(host.dataset.state==='pending')host.dataset.state='ready';
        updateBusy();
        showFailure('暂时无法确认翻译状态，请重试');
      }
      return false;
    }
    if(status.visible&&document.documentElement){
      visibleStatus={...status,url};
      showDisplay(visibleStatus,readerFor(visibleStatus)?.state(status.pageRunId));
      if(status.state==='pending'&&!busy&&!document.hidden)schedule(500);
    }else hide();
    return true;
  }
  function schedule(delay=0){
    if(signal.aborted)return;
    clearTimeout(timer);
    timer=setTimeout(refresh,delay);
  }
  overlays.refreshFloat=schedule;
  button.addEventListener('click',async event=>{
    if(!event.isTrusted||!navigator.userActivation.isActive||document.hidden||busy||button.getAttribute('aria-disabled')==='true')return;
    if(!hasContext()){retire();return;}
    const status=visibleStatus;
    const display=readerFor(status)?.toggle(status.pageRunId);
    if(display){showDisplay(status,display);return;}
    busy=true;
    updateBusy();
    let result;
    try{result=await send('float-toggle',12000);}
    finally{busy=false;updateBusy();}
    if(result?.error==='context-lost'||!hasContext()){retire();return;}
    if(await refresh()&&host.isConnected&&!busy&&!result?.ok&&!['busy','language-provider'].includes(result?.error)){
      const feature=host.hasAttribute('data-video')?'字幕翻译':'网页翻译';
      showFailure(result?.error==='reload'?feature+'入口已断开，请刷新本页':feature+'未能确认切换，请重试');
    }
  },{signal});
  chrome.runtime.onMessage.addListener((m,s)=>{
    if(signal.aborted||s.id!==chrome.runtime?.id)return;
    if(m.op==='account-ended'){epoch++;visibleStatus=undefined;hide();return;}
    if(m.op==='account-started'){epoch++;visibleStatus=undefined;schedule();return;}
    if(m.op==='float-permission-lost'){epoch++;hide();schedule();return;}
    if(m.op==='clear'&&m.id===visibleStatus?.pageRunId){epoch++;visibleStatus=undefined;}
    if(['read-page','page-display','activate','clear'].includes(m.op))schedule(100);
  });
  chrome.storage.onChanged.addListener((changes,area)=>{
    if(!signal.aborted&&area==='local'&&(changes.ftPageFloat||changes.ftPageSiteRules||changes.ftPopupPreferences)){
      epoch++;visibleStatus=undefined;schedule();
    }
  });
  for(const event of ['hashchange','popstate','pageshow'])window.addEventListener(event,()=>schedule(),{signal});
  window.navigation?.addEventListener('currententrychange',()=>schedule(),{signal});
  document.addEventListener('visibilitychange',()=>{if(!document.hidden)schedule();},{signal});
  if(document.documentElement)void refresh();
  else{
    const waitForRoot=new MutationObserver(()=>{
      if(!document.documentElement)return;
      waitForRoot.disconnect();
      void refresh();
    });
    waitForRoot.observe(document,{childList:true});
    signal.addEventListener('abort',()=>waitForRoot.disconnect(),{once:true});
  }
})();
