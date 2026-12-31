/* MAIN world. Observe only an existing successful, readable caption response.
 * An enabled track may also expose the native player's captions.reload option.
 * Never construct/replay a track URL, change a response or read credentials. */
(() => {
  'use strict';
  const bili=location.hostname==='www.bilibili.com';
  let unhook=null,pending=null,expiry=0;
  function discard(){
    clearTimeout(expiry);pending=null;
  }
  // The event carries only an ordinal. A real observed response can be consumed
  // once, on its original page, via a document-bound call from the worker.
  Object.defineProperty(window,Symbol.for('ft.captionResponse.v2'),{value:order=>{
    if(!pending || pending.order!==order || !pending.current())return null;
    const {raw,url}=pending;discard();return {raw,url};
  }});
  const MAX=2400000;
  function allowed(src) {
    try {
      const u=new URL(src,location.href);
      if(u.username || u.password)return false;
      if(bili)return u.origin==='https://aisubtitle.hdslb.com' && u.pathname.startsWith('/bfs/');
      const id=u.searchParams.get('v');
      return u.origin==='https://www.youtube.com' && u.pathname==='/api/timedtext' &&
        (!id || id===new URL(location.href).searchParams.get('v'));
    } catch { return false; }
  }

  function start() {
    if (unhook) return;
    let alive=true,seq=0,accepted=0;
    const current=()=>{
      const u=new URL(location.href);
      return bili ? u.pathname.replace(/\/$/,'')+'?p='+(+(u.searchParams.get('p')||1)) :
                    u.pathname+'?v='+u.searchParams.get('v');
    };
    const origin=current(), xhr=XMLHttpRequest.prototype, open=xhr.open, previous=window.fetch;
    function submit(data,order,url) {
      try {
        if (!alive || origin!==current() || order<accepted) return;
        const detail=typeof data==='string'?data:JSON.stringify(data);
        if (!detail || detail.length>MAX) return;
        accepted=order;
        discard();
        pending={order,url,raw:detail,current:()=>alive && origin===current()};
        expiry=setTimeout(discard,2200);
        document.dispatchEvent(new CustomEvent('ft-cc-track-v1',{detail:order}));
      } catch { /* invalid or unsupported body */ }
    }
    function observedOpen(method,src) {
      const ret=Reflect.apply(open,this,arguments);
      try {
        if (!alive || String(method).toUpperCase()!=='GET' || !allowed(src)) return ret;
        const id=++seq;
        this.addEventListener('load',function(event){
          try {
            if (!event.isTrusted || !alive || !allowed(this.responseURL) || this.status!==200) return;
            if (!['','json','text'].includes(this.responseType)) return;
            if (bili && !/application\/json/i.test(this.getResponseHeader('Content-Type')||'')) return;
            submit(this.responseType==='json' ? this.response : this.responseText,id,this.responseURL);
          } catch {}
        },{once:true});
      } catch {}
      return ret;
    }
    function observedFetch(input,init) {
      const original=Reflect.apply(previous,this,arguments);
      try {
        if (alive && String(init?.method||input?.method||'GET').toUpperCase()==='GET' && allowed(input?.url||input)) {
          const id=++seq;
          original.then(res=>{
            if (!alive || !res.ok || !allowed(res.url) || +(res.headers.get('content-length')||0)>MAX) return;
            if (bili && !/application\/json/i.test(res.headers.get('content-type')||'')) return;
            return res.clone().text().then(t=>submit(t,id,res.url));
          }).catch(()=>{});
        }
      } catch {}
      return original;
    }
    let refreshed=false;
    function refreshCaptions(){
      if(!alive||bili||refreshed||accepted||origin!==current()||document.hidden)return;
      const p=document.getElementById('movie_player');
      if(!p || p.matches('.ad-showing,.ad-interrupting') ||
         p.querySelector('.ytp-subtitles-button')?.getAttribute('aria-pressed')!=='true')return;
      try{
        if(!p.getOptions?.('captions')?.includes('reload') || typeof p.setOption!=='function')return;
        refreshed=true;p.setOption('captions','reload',true);
      }catch{/* Native capability absent. Keep following the current line. */}
    }
    if(!bili)document.addEventListener('ft-cc-refresh-v1',refreshCaptions);
    unhook=()=>{
      document.removeEventListener('ft-cc-refresh-v1',refreshCaptions);
      alive=false;discard();
      if (xhr.open===observedOpen) xhr.open=open;
      if (window.fetch===observedFetch) window.fetch=previous;
      unhook=null;
    };
    try { xhr.open=observedOpen; window.fetch=observedFetch; } catch { unhook(); }
  }
  document.addEventListener('ft-cc-read-v1',start);
  document.addEventListener('ft-cc-release-v1',()=>unhook?.());
  window.addEventListener('pagehide',()=>unhook?.());
})();
