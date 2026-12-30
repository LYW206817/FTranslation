/* Shared by the isolated player and the extension worker. No I/O. */
(() => {
  'use strict';
  const clean = s => typeof s === 'string' ? s.replace(/[\u0000-\u001f\u007f\u200b]+/g, ' ').replace(/\s+/g, ' ').trim() : '';
  const key = s => clean(s).normalize('NFKC').replace(/[\s\p{P}\p{S}]/gu, '').toLowerCase();
  function locationKey(href) {
    try {
      const u = new URL(href);
      if (u.protocol !== 'https:' || u.port) return '';
      if (u.hostname === 'www.tiktok.com') {
        const m=u.pathname.match(/^\/(?:[a-z]{2}(?:-[A-Za-z]{2,4})?\/)?@[\w.]{1,48}\/video\/([0-9]{12,24})\/?$/);
        return m?'t/'+m[1]:'';
      }
      if (u.hostname === 'www.youtube.com' && u.pathname === '/watch') {
        const id = u.searchParams.get('v');
        return /^[\w-]{11}$/.test(id) ? 'y/' + id : '';
      }
      if (u.hostname === 'www.bilibili.com') {
        const id = u.pathname.match(/^\/(?:[a-z]{2}(?:-[A-Za-z]+)?\/)?video\/(BV\w+|av\d+)\/?$/)?.[1];
        const p = u.searchParams.get('p') || '1';
        return id && /^\d{1,6}$/.test(p) && +p > 0 ? 'b/' + id + '/' + (+p) : '';
      }
    } catch {}
    return '';
  }
  function language(text) {
    const han = (text.match(/\p{Script=Han}/gu) || []).length;
    const latin = (text.match(/[a-z]/gi) || []).length;
    if (han && han * 6 >= latin) return 'zh';
    if (latin >= 2) return 'en';
    return '';
  }
  const isLine = t => !!t && t.length <= 360 && !/(登录.{0,8}(享|字幕)|解锁.{0,5}字幕|log ?in to (watch|view)|sign in to (watch|view)|[\[［]\d{2}[\]］])/i.test(t);
  function normalize(rows) {
    if (!Array.isArray(rows) || rows.length > 15000) return [];
    const out = [];
    for (const row of rows) {
      if (!Array.isArray(row)) continue;
      let [start, end, text] = row;
      text = clean(text);
      if (!Number.isFinite(start) || !Number.isFinite(end) || start < 0 ||
          end <= start || end - start > 90 || end > 86400 || !isLine(text)) continue;
      out.push({ start, end, text });
    }
    out.sort((a,b) => a.start - b.start || a.end - b.end);
    return out.filter((r,i) => !i || r.start !== out[i-1].start || r.text !== out[i-1].text);
  }
  function find(rows, now) {
    let l=0, r=rows.length;
    while (l<r) {
      const m=(l+r)>>>1;
      if (rows[m].start<=now) l=m+1; else r=m;
    }
    // In an overlap, prefer the most recently started line.
    for (let j=l-1;j>=0 && rows[j].start >= now-90;j--) if (rows[j].end>now) return j;
    return -1;
  }
  function panelTime(label) {
    const parts = String(label).trim().split(':');
    if (parts.length<2 || parts.length>3 || !parts.every(p => /^\d{1,3}$/.test(p)) ||
        parts.slice(1).some(p => +p>=60)) return -1;
    return parts.reduce((s,p) => s*60 + Number(p),0);
  }
  function numbered(lines) {
    return lines.length===1 ? lines[0] : lines.map((t,i) => '[0'+(i+1)+'] '+t).join('\n\n');
  }
  function split(raw, n) {
    if (typeof raw!=='string' || raw.length>12000 || !n || n>4) return null;
    if (n===1) return clean(raw) ? [clean(raw)] : null;
    // FT's MT service may fold line breaks. Require exactly one ordered numeric tag per input.
    const tags=Array.from(raw.matchAll(/[\[［]([0-9]{2})[\]］]/gu));
    if (tags.length!==n || clean(raw.slice(0,tags[0].index)) || tags.some((m,i)=>+m[1]!==i+1)) return null;
    const parts=tags.map((m,i)=>clean(raw.slice(m.index+m[0].length,tags[i+1]?.index??raw.length)));
    return parts.every(p=>p && !/[\[［]\d{1,4}[\]］]/u.test(p)) ? parts : null;
  }
  // At most one request is built at a time. Keep repeated positions separate.
  function batch(rows,index,at,rate,source,seen,width=4) {
    const out=[], unique=new Set();
    const horizon = at + Math.min(32, Math.max(14, 16*rate));
    for (let j=index;j>=0 && j<Math.min(index+8,rows.length);j++) {
      const row=rows[j];
      if (row.start>horizon) break;
      const t=row.text;
      if (seen(t) || unique.has(t) || !isLine(t) || language(t)!==source) continue;
      if (numbered([...out,t]).length>660) break;
      unique.add(t); out.push(t);
      if (out.length>=Math.max(1,Math.min(4,width))) break;
    }
    return out;
  }
  // 直连数组不需要编号。仅短轨预读全文件，长轨随播放速度扩大前瞻窗口。
  function directBatch(rows,index,at,rate,source,seen) {
    const out=[], pending=new Set();
    const short=rows.length<=24 && rows.at(-1)?.end<=150;
    const horizon=short?Infinity:at+Math.min(60,Math.max(25,28*rate));
    let size=0;
    if(!Number.isInteger(index)||index<0||index>=rows.length)return out;
    // 先取当前句及后文。用户在短片中途开启时再补片头，回拖无需额外请求。
    const count=short?rows.length:Math.min(48,rows.length-index);
    for(let step=0;step<count;step++) {
      const i=(index+step)%rows.length;
      const r=rows[i],t=r.text;
      if(r.start>horizon)break;
      if(!isLine(t)||language(t)!==source||pending.has(t)||seen(t))continue;
      if(size+t.length>1600)break;
      out.push(t);pending.add(t);size+=t.length;
      if(out.length>=8)break;
    }
    return out;
  }
  function pageKey(raw) {
    try {
      const u=new URL(raw);
      if(!['http:','https:'].includes(u.protocol)||u.username||u.password||u.hostname==='chromewebstore.google.com')return '';
      return 'page/'+u.origin+u.pathname+u.search+u.hash;
    } catch{return '';}
  }
  globalThis.FTCore=Object.freeze({clean,key,locationKey,language,isLine,normalize,find,panelTime,numbered,split,batch,directBatch,pageKey});
})();
