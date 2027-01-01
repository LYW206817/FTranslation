/* Owns the player's subtitle controls, authorization actions and session lifecycle. */
(() => {
  'use strict';
  const V=FTCaptionView;
  const {node,pressed,button,makeRoot,icon,customPicker}=FTVideoUIElements;
  const {createPanel,createNotice,renderLauncher,renderNotice,renderSettings,createPreferences,errors}=FTVideoUIPanel;
  const overlays=globalThis.FTOverlays??={};

  function controls({get,command}) {
    const launcher=makeRoot('data-ft-launcher'),layer=makeRoot('data-ft-controls');
    let key='',video=null,expanded=false,styling=false,locked=false,failure='',dismissed=false;
    let advice=false,details=false,recovered=false,noticeTimer,lastTask=null;
    const launchBar=node(launcher.tree,'div','launcher');
    const quick=button(launchBar,'quick','open','',e=>{if(navigator.userActivation.isActive)void shortcut(key);});
    FTFloatBrand.logo(quick);
    const open=button(launchBar,'open','settings','',()=>toggle(!expanded));
    icon(open,'down');
    open.title='Fast Translation · 字幕设置';
    open.setAttribute('aria-label',open.title);open.setAttribute('aria-haspopup','dialog');
    open.setAttribute('aria-expanded','false');

    const view=createPanel(layer.tree,{
      get,run,selectMode,show,close:()=>toggle(false,true),collapse:()=>toggle(false),
      helpDetails:()=>{details=!details;render();}
    },render);
    const {panel,flyout,general,customize,x,main,styles,refreshStyle,source,destination,provider,always}=view;
    const noticeView=createNotice(layer.tree,{
      dismiss,run,more:()=>{details=!details;clearTimeout(noticeTimer);render();}
    });
    const {notice}=noticeView;
    const launcherView={launcher,launchBar,quick};
    layer.host.style.cssText='position:absolute!important;inset:0!important;pointer-events:none!important;z-index:2147483601!important;display:block!important;';

    // 快速启动、面板与浮标共用 View.mode。正在播放的会话和站点授权保留本次显示方式。
    let defaultDisplay='';
    function applyDefault(value=defaultDisplay){
      if(!['dual','target','source'].includes(value))return;
      defaultDisplay=value;
      if(!get().active&&V.mode!==value)V.display(value);
    }
    const preferences=createPreferences(view,[launchBar,panel,notice],render,()=>{failure='';},applyDefault);
    const layout=FTVideoUILayout.create({...launcherView,layer,panel,notice,flyout},()=>expanded);

    // 面板与无字幕提示占用同一区域，收起重叠的浮标，关闭后保留原来的授权和交互。
    function syncFloat(){
      const covered=expanded||!notice.hidden;
      if(overlays.panel===covered)return;
      overlays.panel=covered;
      overlays.float?.toggleAttribute('data-covered',covered);
    }
    function dismiss(){
      dismissed=true;advice=false;details=false;clearTimeout(noticeTimer);notice.hidden=true;syncFloat();
    }
    function toggle(on,focus=false) {
      expanded=on;panel.hidden=!on;open.setAttribute('aria-expanded',String(on));
      if(flyout?.isConnected){
        if(on&&!flyout.matches(':popover-open'))flyout.showPopover();
        else if(!on&&flyout.matches(':popover-open'))flyout.hidePopover();
      }
      layout.reserve();syncFloat();
      if(on){
        if(advice)dismiss();
        failure='';show(false);x.focus({preventScroll:true});
      } else {
        details=false;if(focus)open.focus({preventScroll:true});
      }
    }
    function show(value){
      styling=value;main.hidden=value;styles.hidden=!value;
      pressed(general,!value);pressed(customize,value);
      panel.scrollTop=0;render();layout.reserve();
    }
    async function selectMode(display,e) {
      if(locked || !e.isTrusted || !navigator.userActivation.isActive)return;
      if(!get().active){V.display(display);return;}
      locked=true;failure='';
      try {
        const result=await command({op:'video-display',key,display});
        if(!result?.ok)failure='未能切换显示方式，请停止后重试。';
      } catch {failure='扩展已断开，请刷新视频页。';}
      finally {locked=false;render();}
    }
    async function run(e,op,direction=source.value,engine=provider.value) {
      if(!e.isTrusted || !navigator.userActivation.isActive)return;
      return perform(op,direction,engine);
    }
    function shortcut(expected,enabled){
      if(document.hidden || !expected || key!==expected || key!==FTCore.locationKey(location.href) || !video?.isConnected)
        return Promise.resolve({ok:false,error:'off'});
      if(locked)return Promise.resolve({ok:false,error:'busy'});
      const active=!!get().active;
      const start=enabled??!active;
      if(start&&active)return Promise.resolve({ok:true});
      return perform(start?'video-quick-start':'video-quick-stop');
    }
    async function perform(op,direction,engine) {
      if(locked || !key || key!==FTCore.locationKey(location.href) || !video?.isConnected || !layer.host.isConnected)
        return {ok:false,error:'off'};
      const initial=key;
      locked=true;failure='';render();
      try {
        const r=await command({op,key,provider:engine,source:direction,
          target:op==='video-start'?destination.value||undefined:undefined,
          always:op==='video-start'&&engine!=='pair'&&always.checked});
        if(initial!==key)return {ok:false,error:'changed'};
        if(!r?.ok){
          if(op==='video-quick-start'&&!expanded)toggle(true);
          failure=errors[r?.error]||'操作未完成，请重新打开播放器面板。';
        }
        else{
          const stopping=op==='video-stop'||op==='video-quick-stop';
          if(op==='resume'||stopping)dismiss();
          if(op==='video-direction')source.value='auto';
          if(stopping)always.checked=false;
          if(op==='video-provider'){provider.value=engine;preferences.refreshLanguages();}
          else toggle(false);
        }
        return r;
      } catch {
        if(op==='video-quick-start'&&!expanded)toggle(true);
        failure='扩展连接已断开，请刷新视频页。';
        return {ok:false,error:'reload'};
      }
      finally {locked=false;render();}
    }

    function updateNotice(active,state){
      const restored=state==='resume';
      if(!active || state!=='absent' && !restored){advice=false;details=false;clearTimeout(noticeTimer);}
      if(!V.prefs.desktopHint){advice=false;clearTimeout(noticeTimer);}
      if(active && V.prefs.desktopHint && !document.hidden && !expanded && !advice &&
          (state==='absent'&&!dismissed || restored&&!recovered)){
        advice=true;details=false;
        if(restored)recovered=true;else dismissed=true;
        clearTimeout(noticeTimer);noticeTimer=setTimeout(dismiss,12000);
      }
      if(restored&&advice&&!recovered){recovered=true;details=false;clearTimeout(noticeTimer);noticeTimer=setTimeout(dismiss,12000);}
      notice.hidden=!advice||expanded;syncFloat();
      if(!notice.hidden)layout.reserve();
      renderNotice(noticeView,restored,details,locked);
    }

    function render() {
      const info=get(),active=info.active,state=info.availability;
      if(!active&&lastTask){
        advice=false;details=false;recovered=false;clearTimeout(noticeTimer);
        queueMicrotask(()=>applyDefault());
      }
      lastTask=active;
      renderLauncher(launcherView,active,locked);
      updateNotice(active,state);
      if(!expanded)return;
      if(styling){refreshStyle(info.visible&&!info.visualSync);return;}
      renderSettings(view,info,locked,details,failure);
    }

    function publishShortcutKey(value){
      if((overlays.videoShortcutKey||'')===value)return;
      overlays.videoShortcutKey=value;
      overlays.refreshFloat?.();
    }
    function detach() {
      layout.cancel();
      launcher.host.remove();layer.host.remove();video=null;toggle(false);advice=false;notice.hidden=true;syncFloat();
      publishShortcutKey('');
      clearTimeout(noticeTimer);
    }
    function sync(v) {
      const next=FTCore.locationKey(location.href);
      if(next!==key){
        detach();key=next;dismissed=false;recovered=false;always.checked=false;
        if(V.moving)V.move(false);
      }
      const surface=next&&v&&FTCaptionState.surface(v);
      if(!surface){if(video)detach();return;}
      video=v;
      layout.mount(v,surface);
      if(next.startsWith('t/'))publishShortcutKey(next);
      render();
    }

    const lifecycle=new AbortController();
    // player.js 先创建控件再初始化字幕会话，首次渲染从异步偏好回读或播放器挂载触发。
    preferences.observe();
    document.addEventListener('pointerdown',e=>{
      if(!expanded || e.composedPath().some(n=>n===layer.host||n===launcher.host))return;
      toggle(false);
    },{capture:true,passive:true,signal:lifecycle.signal});
    document.addEventListener('keydown',e=>{
      if(!e.isTrusted||e.key!=='Escape'||!expanded&&!advice&&!V.moving)return;
      // Esc 先交给弹出的原生选择器。再次按下才关闭设置面板。
      if(panel.querySelector('.ft-language-menu:popover-open') ||
         customPicker&&panel.querySelector('select:open'))return;
      e.preventDefault();e.stopImmediatePropagation();
      if(expanded)toggle(false,true);else if(advice)dismiss();
      if(V.moving)V.move(false);
    },{capture:true,signal:lifecycle.signal});
    const unwatch=V.watch(render);
    function videoChanged(){
      dismissed=false;recovered=false;advice=false;details=false;clearTimeout(noticeTimer);
      if(V.moving)V.move(false);
    }
    return {sync,render,detach,shortcut,videoChanged,get expanded(){return expanded;},dispose(){
      detach();layout.dispose();unwatch();lifecycle.abort();preferences.dispose();
    }};
  }
  globalThis.FTVideoUI=Object.freeze({controls});
})();
