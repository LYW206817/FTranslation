/* All parsing and size checks for complete caption resources run in the isolated world. */
(() => {
  'use strict';
  const C=FTCore,MAX=2400000;
  // YouTube XML can wrap a second layer of character references. Decode text once,
  // never parse it as HTML. JSON3 already supplies plain Unicode.
  const named={amp:'&',lt:'<',gt:'>',quot:'"',apos:"'",nbsp:' '};
  function decodeText(text) {
    return text.replace(/&(amp|lt|gt|quot|apos|nbsp|#\d{1,7}|#[xX][\da-fA-F]{1,6});/g,(raw,key)=>{
      if(key[0]!=='#')return named[key];
      const n=key[1]==='x'||key[1]==='X'?parseInt(key.slice(2),16):Number(key.slice(1));
      return n>0 && n<=0x10ffff && !(n>=0xd800 && n<=0xdfff)?String.fromCodePoint(n):raw;
    });
  }
  function stamp(s) {
    const x=s?.match(/^(?:(\d{2,}):)?([0-5]\d):([0-5]\d)\.(\d{3})$/);
    return x?Number(x[1]||0)*3600+Number(x[2])*60+Number(x[3])+Number(x[4])/1000:NaN;
  }
  function vtt(raw){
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
      const text=decodeText(lines.slice(i+1).join(' ').replace(/<[^>]{0,100}>/g,''));
      result.push([stamp(fields[1]),stamp(fields[2]),text]);
    }
    return C.normalize(result);
  }
  function youtubeRows(events) {
    // ASR is often a stream of append operations. Word offsets and newlines are timing data,
    // not standalone captions to translate. Hand-authored cues keep their original boundaries.
    const source=events.filter(row=>row&&Number.isFinite(row.tStartMs)&&Array.isArray(row.segs));
    const automatic=source.some(row=>row.aAppend===1||row.segs.some(s=>s?.tOffsetMs>0));
    if(!automatic)return source.map(row=>[row.tStartMs/1000,(row.tStartMs+row.dDurationMs)/1000,
      row.segs.map(s=>s?.utf8||'').join('')]);
    const rows=[];
    for(let i=0;i<source.length;i++){
      const event=source[i],base=event.tStartMs;
      const next=source[i+1]?.tStartMs;
      let start=base,body='';
      const finish=until=>{
        const value=body.trim();
        if(value && until>start)rows.push([start/1000,until/1000,value,true]);
        body='';start=until;
      };
      let last=base;
      for(const part of event.segs){
        if(typeof part?.utf8!=='string')continue;
        const stamp=base+Math.max(0,Number(part.tOffsetMs)||0);
        if(!body)start=stamp;
        if(body && stamp>start+800 && (stamp-start>=4400 || body.length>=94 ||
           /[。！？.!?]$/.test(body.trimEnd()) || stamp-last>960))finish(stamp-last>960?last+600:stamp);
        if(!body)start=stamp;
        body+=part.utf8;last=stamp;
      }
      let end=event.dDurationMs>0?base+event.dDurationMs:last+1800;
      if(next>start)end=Math.min(end,next);
      finish(end);
    }
    return rows;
  }
  function parse(data,bili) {
    if (typeof data==='string') {
      if (!data || data.length>MAX) return [];
      if(!bili && data.trimStart().startsWith('WEBVTT'))return vtt(data).map(r=>[r.start,r.end,r.text]);
      if (!bili && data.trim().startsWith('<') && !/<!DOCTYPE|<!ENTITY/i.test(data)) {
        const doc=new DOMParser().parseFromString(data,'application/xml');
        return [...doc.querySelectorAll('text[start][dur],p[t][d]')].map(el=>{
          const p=el.hasAttribute('t');
          const start=p ? +el.getAttribute('t')/1000 : +el.getAttribute('start');
          const len=p ? +el.getAttribute('d')/1000 : +el.getAttribute('dur');
          return [start,start+len,decodeText(el.textContent)];
        });
      }
      data=JSON.parse(data);
    }
    if (bili && Array.isArray(data?.body) && data.body.length<=15000) {
      return data.body.map(r=>[r?.from,r?.to,r?.content]);
    }
    if (!bili && Array.isArray(data?.events) && data.events.length<=15000) {
      return youtubeRows(data.events);
    }
    return [];
  }
  async function body(response,limit=MAX,webvtt=false) {
    if(!response.body || +(response.headers.get('content-length')||0)>limit)return null;
    const reader=response.body.getReader(),decoder=new TextDecoder('utf-8',{fatal:true});
    let raw='',length=0;
    try{
      for(;;){
        const q=await reader.read();if(q.done)break;
        length+=q.value.length;
        if(length>limit)return null;
        raw+=decoder.decode(q.value,{stream:true});
        if(webvtt && raw.length>=7 && !raw.startsWith('WEBVTT'))return '';
      }
      return raw+decoder.decode();
    }finally{await reader.cancel().catch(()=>{});}
  }
  globalThis.FTCaptionData=Object.freeze({parse,vtt,body});
})();
