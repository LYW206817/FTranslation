/* MAIN world. Observe only an existing successful, readable caption response.
 * Never initiate a request, construct a track URL, change a response, or read credentials. */
(() => {
  'use strict';
  const bili=location.hostname==='www.bilibili.com';
  let unhook=null;
  const MAX=2400000;
  function allowed(src) {
    try {
      const u=new URL(src,location.href);
      return bili ? u.origin==='https://aisubtitle.hdslb.com' && u.pathname.startsWith('/bfs/')
                  : u.origin==='https://www.youtube.com' && u.pathname==='/api/timedtext';
    } catch { return false; }
  }
  function parse(data) {
    if (typeof data==='string') {
      if (!data || data.length>MAX) return [];
      if (!bili && data.trim().startsWith('<') && !/<!DOCTYPE|<!ENTITY/i.test(data)) {
        const doc=new DOMParser().parseFromString(data,'application/xml');
        return [...doc.querySelectorAll('text[start][dur],p[t][d]')].map(el=>{
          const p=el.hasAttribute('t');
          const start=p ? +el.getAttribute('t')/1000 : +el.getAttribute('start');
          const len=p ? +el.getAttribute('d')/1000 : +el.getAttribute('dur');
          return [start,start+len,el.textContent];
        });
      }
      data=JSON.parse(data);
    }
    if (bili && Array.isArray(data?.body) && data.body.length<=15000) {
      return data.body.map(r=>[r?.from,r?.to,r?.content]);
    }
    if (!bili && Array.isArray(data?.events) && data.events.length<=15000) {
      return data.events.filter(r=>Array.isArray(r?.segs)).map(r=>{
        const start=r.tStartMs/1000;
        return [start,start+r.dDurationMs/1000,r.segs.map(s=>s.utf8||'').join('')];
      });
    }
    return [];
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
    function submit(data,order) {
      try {
        if (!alive || origin!==current() || order<accepted) return;
        const rows=parse(data);
        if (!rows.length || rows.length>15000) return;
        const detail=JSON.stringify(rows);
        if (detail.length>MAX) return;
        accepted=order;
        document.dispatchEvent(new CustomEvent('ft-cc-track-v1',{detail}));
      } catch { /* invalid or unsupported body */ }
    }
    function observedOpen(method,src) {
      const ret=Reflect.apply(open,this,arguments);
      try {
        if (!alive || String(method).toUpperCase()!=='GET' || !allowed(src)) return ret;
        const id=++seq;
        this.addEventListener('load',function(){
          try {
            if (!alive || !allowed(this.responseURL) || this.status!==200) return;
            if (!['','json','text'].includes(this.responseType)) return;
            if (bili && !/application\/json/i.test(this.getResponseHeader('Content-Type')||'')) return;
            submit(this.responseType==='json' ? this.response : this.responseText,id);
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
            return res.clone().text().then(t=>submit(t,id));
          }).catch(()=>{});
        }
      } catch {}
      return original;
    }
    unhook=()=>{
      alive=false;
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
