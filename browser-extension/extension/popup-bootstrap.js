(() => {
  'use strict';

  async function openPopup(){
    const notice=document.getElementById('startup');
    const feedback=setTimeout(()=>{notice.hidden=false;},300);
    try{
      const active=chrome.tabs.query({active:true,currentWindow:true}).then(([tab])=>tab).catch(()=>null);
      const signedIn=await FTPopupAccount.start();
      if(!signedIn){
        notice.hidden=signedIn===false;
        return;
      }
      // 唤醒后台与本地脚本加载可以同时进行。首屏仍以后台确认的当前标签状态为准。
      const statuses=active.then(tab=>tab?Promise.all(['page','input','video'].map(kind=>
        chrome.runtime.sendMessage({op:'status',tab:tab.id,kind,summary:true}))):null).catch(()=>null);
      const scripts=document.getElementById('popupScripts').content.querySelectorAll('script[src]');
      const loading=Array.from(scripts,entry=>new Promise((resolve,reject)=>{
        const script=document.createElement('script');
        script.async=false;
        script.src=entry.getAttribute('src');
        script.onload=resolve;
        script.onerror=reject;
        document.body.append(script);
      }));
      await Promise.all(loading);
      await init({active,statuses});
    }catch{
      document.getElementById('startupStatus').textContent='暂时无法加载扩展界面，请重试。';
      const retry=document.getElementById('retryStartup');
      retry.hidden=false;
      retry.onclick=()=>location.reload();
      document.getElementById('home').removeAttribute('aria-busy');
      notice.hidden=false;
    }finally{
      clearTimeout(feedback);
    }
  }

  let started=false,fallback;
  function start(){
    if(started)return;
    started=true;
    clearTimeout(fallback);
    void openPopup();
  }
  // 先以完整面板的尺寸展示。图标等资源晚到时，仍继续初始化已经解析好的面板。
  window.addEventListener('load',()=>setTimeout(start,0),{once:true});
  document.addEventListener('DOMContentLoaded',()=>{fallback=setTimeout(start,120);},{once:true});
})();
