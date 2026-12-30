/* TikTok video-detail adapter, isolated world. Never reads a feed of arbitrary posts.
 * Only the current page's public caption descriptors enter this module.
 * CDN URLs are used verbatim in the current document and do not cross the worker boundary. */
(() => {
  'use strict';
  const C=FTCore;
  const cardOf=v=>v?.closest('[data-e2e="feed-video"],[data-e2e="browse-video"],#tiktok-webapp-mobile-player-container');
  const idNow=()=>C.locationKey(location.href).split('/')[1]||'';
  function same(v,id,src) {
    if (!v?.isConnected || !src || v.currentSrc!==src || !id || idNow()!==id) return false;
    const wrapper=v.closest('.xgplayer-container')?.id||'';
    return wrapper.endsWith('-'+id) && !!cardOf(v);
  }
  function pick(){
    const id=idNow();
    if(!id)return null;
    let area=0,most=null;
    for(const v of document.querySelectorAll('[data-e2e="feed-video"] video,[data-e2e="browse-video"] video,#tiktok-webapp-mobile-player-container video')){
      if(v.readyState<1 || !v.currentSrc)continue;
      const q=v.getBoundingClientRect();
      const a=Math.max(0,Math.min(innerWidth,q.right)-Math.max(0,q.left))*
              Math.max(0,Math.min(innerHeight,q.bottom)-Math.max(0,q.top));
      if(a>area){area=a;most=v;}
    }
    return same(most,id,most?.currentSrc)?most:null;
  }
  function permitted(url){
    if (typeof url!=='string'||url.length>8192)return false;
    try {
      const u=new URL(url);
      return u.protocol==='https:'&&!u.username&&!u.password&&!u.port&&
        /^v[0-9]+m?-webapp\.(?:tiktok|tiktokcdn(?:-[a-z0-9]+)?)\.com$/.test(u.hostname)&&
        u.pathname.includes('/video/tos/');
    }catch{return false;}
  }
  function descriptors(id){
    const tag=document.getElementById('__UNIVERSAL_DATA_FOR_REHYDRATION__');
    if (!tag || tag.tagName!=='SCRIPT')return null;
    try {
      const item=JSON.parse(tag.textContent)?.__DEFAULT_SCOPE__?.['webapp.video-detail']?.itemInfo?.itemStruct;
      if(item?.id!==id)return null;
      const cs=item.video?.claInfo?.captionInfos;
      if(!Array.isArray(cs))return [];
      return cs.filter(c=>c?.captionFormat==='webvtt'&&permitted(c.url)).slice(0,50)
        .map(c=>({url:c.url,lang:String(c.languageCode||'').toLowerCase(),original:c.isOriginalCaption===true}));
    } catch{return null;}
  }
  function choose(list,source) {
    const original=list.find(c=>c.original) || (list.length===1?list[0]:null);
    if(!original)return {};
    const matches=(c,lang)=>c.lang===lang||c.lang.startsWith(lang+'-');
    if(original.lang && !matches(original,source))return {wrong:true};
    const dest=source==='en'?'zh':'en',targets=list.filter(c=>c.url!==original.url&&matches(c,dest));
    const target=targets.find(c=>c.lang===(dest==='zh'?'zh-hans':'en'))||targets[0];
    return {original,target};
  }
  function stamp(s) {
    const x=s?.match(/^(?:(\d{2,}):)?([0-5]\d):([0-5]\d)\.(\d{3})$/);
    return x?Number(x[1]||0)*3600+Number(x[2])*60+Number(x[3])+Number(x[4])/1000:NaN;
  }
  function parse(raw){
    if (typeof raw!=='string'||raw.length>1800000)return [];
    const body=raw.replace(/^\uFEFF/,'').replace(/\r\n?/g,'\n');
    if(!/^WEBVTT(?:[ \t].*)?\n/.test(body))return [];
    const result=[];
    for(const block of body.split(/\n[ \t]*\n+/)){
      if(/^(NOTE(?:\s|$)|STYLE(?:\s|$)|REGION(?:\s|$)|WEBVTT(?:\s|$))/.test(block))continue;
      const lines=block.split('\n');
      const i=lines[0]?.includes('-->')?0:1;
      const fields=lines[i]?.trim().match(/^(\S+)\s+-->\s+(\S+)(?:\s|$)/);
      if(!fields)continue;
      const text=lines.slice(i+1).join(' ').replace(/<[^>]{0,100}>/g,'').replace(/&nbsp;/g,' ')
          .replace(/&lt;/g,'<').replace(/&gt;/g,'>').replace(/&amp;/g,'&').replace(/&quot;/g,'"').replace(/&#39;/g,"'");
      result.push([stamp(fields[1]),stamp(fields[2]),text]);
    }
    return C.normalize(result);
  }
  function delay(signal,ms) {
    return new Promise((resolve,reject)=>{
      const finish=()=>{signal.removeEventListener('abort',abort);resolve();};
      const timer=setTimeout(finish,ms);
      function abort(){clearTimeout(timer);reject(new DOMException('','AbortError'));}
      if(signal.aborted)abort();else signal.addEventListener('abort',abort,{once:true});
    });
  }
  async function download(desc,signal){
    const limit=1800000;
    for(const wait of [0,1000,3000]){
      if(signal.aborted)return [];
      if(wait)await delay(signal,wait);
      try{
        const res=await fetch(desc.url,{credentials:'omit',referrerPolicy:'no-referrer',redirect:'error',cache:'no-store',
                       signal:AbortSignal.any([signal,AbortSignal.timeout(8500)])});
        if(!res.ok){if(res.status>=500)continue;return [];}
        if(!res.body || +(res.headers.get('content-length')||0)>limit)return [];
        const reader=res.body.getReader(),decoder=new TextDecoder('utf-8',{fatal:true});
        let raw='',length=0;
        try{
          for(;;){
            const q=await reader.read();if(q.done)break;
            length+=q.value.length;
            if(length>limit)return [];
            raw+=decoder.decode(q.value,{stream:true});
            if(raw.length>=7 && !raw.startsWith('WEBVTT'))return [];
          }
        }finally{await reader.cancel().catch(()=>{});}
        const list=parse(raw+decoder.decode());
        if(list.length)return list;
      }catch(e){if(signal.aborted||e?.name==='AbortError')return [];}
    }
    return [];
  }
  async function read(v,source,site,signal){
    const id=idNow(),src=v.currentSrc;
    const current=()=>!signal.aborted&&same(v,id,src)&&pick()===v;
    let list;
    for (const n of [0,250,750]){
      if(n)await delay(signal,n);
      if(!current())return {error:'changed'};
      list=descriptors(id);
      if(list?.length)break;
    }
    const {original,target,wrong}=choose(list||[],source);
    if(wrong)return {error:'language'};
    if(!original)return {error:'no-track'};
    if(site&&!target)return {error:'no-pair'};
    const [rows,paired]=await Promise.all([download(original,signal),site?download(target,signal):[]]);
    if(!current())return {error:'changed'};
    const fresh=choose(descriptors(id)||[],source);
    if(fresh.original?.url!==original.url||site&&fresh.target?.url!==target.url)return {error:'changed'};
    if(!rows.length||site&&!paired.length)return {error:'no-track'};
    return {rows,paired};
  }
  globalThis.FTTikTok=Object.freeze({pick,cardOf,same,read,choose,parse,permitted});
})();
