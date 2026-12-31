/* 用户维护的网页固定译法。复用网页的空白规范化，保留大小写和术语内部标点。 */
(() => {
  'use strict';
  const key='ftPageGlossary.v1';
  const sources=['en','zh'];
  const empty=()=>({version:'',enabled:false,entries:[]});

  function parse(source,text){
    if(!sources.includes(source)||typeof text!=='string'||!text.isWellFormed()||text.length>25000)
      return {error:'bad'};
    const entries=new Map();
    for(const [index,line] of text.split(/\r?\n/).entries()){
      if(!line.trim())continue;
      const separator=line.indexOf('=>');
      const term=FTCore.clean(line.slice(0,separator));
      const target=FTCore.clean(line.slice(separator+2));
      if(separator<1||term.length<2||term.length>120||!target||target.length>120||
         /[\u0000-\u0008\u000b-\u001f\u007f]/.test(line)||FTCore.language(term)!==source||
         /https?:\/\/|[\w.+-]+@[\w-]+\.[a-z]{2,}/i.test(term)||entries.size===100||entries.has(term))
        return {error:'bad',line:index+1};
      entries.set(term,target);
    }
    return {entries:[...entries]};
  }

  // 只在后台匹配原文，不把整张词表交给网页。逐字扫描，同一位置先试最长的词。
  const word=/[\p{Script=Latin}\p{M}\p{N}_]/u;
  function matcher(entries){
    const first=new Map();
    for(const pair of entries){
      const key=pair[0][0];
      if(!first.has(key))first.set(key,[]);
      first.get(key).push(pair);
    }
    for(const bucket of first.values())bucket.sort(([a],[b])=>b.length-a.length);
    return line=>{
      const parts=[];
      let start=0;
      for(let at=0;at<line.length;){
        const hit=first.get(line[at])?.find(([term])=>{
          if(!line.startsWith(term,at))return false;
          // 不把 AI 匹配到 MAIL 里。中文词语之间没有空格，可以直接连写。
          if(at&&word.test(term[0])&&word.test(line[at-1]))return false;
          const next=at+term.length;
          return next===line.length||!word.test(term.at(-1))||!word.test(line[next]);
        });
        if(!hit){at++;continue;}
        parts.push(line.slice(start,at),hit);
        at+=hit[0].length;
        start=at;
      }
      parts.push(line.slice(start));
      return parts;
    };
  }

  const brackets=['⟦⟧','⟪⟫','⟬⟭','〖〗'];
  function markers(lines,compact){
    const raw=lines.join('');
    const pair=!compact&&brackets.find(([a,b])=>!raw.includes(a)&&!raw.includes(b));
    if(pair){
      const [open,close]=pair;
      let id=0;
      return {make:()=>open+(++id)+close,pattern:new RegExp(open+' *[0-9]+ *'+close+'|['+pair+']','gu')};
    }
    // 大量两字符缩写可能使普通编号超过 1200/1600 上限。此时每个词用两个字符，
    // 最多 100 个不同词。选择原文中没有的前缀，按词核对每一行的出现次数。
    const signs=[...'§¶※¤†‡⊕⊗⊙◊'].filter(ch=>!raw.includes(ch)).slice(0,3);
    if(signs.length!==3)return null;
    const ids=new Map();
    return {
      make:term=>{
        if(!ids.has(term)){
          const n=ids.size;
          ids.set(term,signs[Math.floor(n/36)]+(n%36).toString(36).toUpperCase());
        }
        return ids.get(term);
      },
      pattern:new RegExp('['+signs.join('')+'][0-9A-Z]?','gu')
    };
  }

  function append(left,right,source){
    // 服务可能在占位处增删空格。只调整术语两侧，不改用户指定的译文内部。
    if(source==='en'&&/\p{Script=Han} $/u.test(left)&&/^\p{Script=Han}/u.test(right))return left.trimEnd()+right;
    if(source==='en'&&/\p{Script=Han}$/u.test(left)&&/^ \p{Script=Han}/u.test(right))return left+right.trimStart();
    if(source==='zh'&&/[a-z0-9]$/i.test(left)&&/^[a-z0-9]/i.test(right))return left+' '+right;
    return left+right;
  }
  function restore(value,expected,pattern,source){
    if(!value)return null;
    // 允许语序调整，禁止缺失、重复或跨行串用标记。逐段拼回，译文中的 $、编号等保持字面值。
    const remaining=new Map(expected);
    let start=0,result='';
    for(const token of value.matchAll(pattern)){
      const label=token[0].replaceAll(' ','');
      const item=remaining.get(label);
      if(!item)return null;
      if(item.count===1)remaining.delete(label);
      else remaining.set(label,{...item,count:item.count-1});
      result=append(result,value.slice(start,token.index),source);
      result=append(result,item.target,source);
      start=token.index+token[0].length;
    }
    return remaining.size?null:append(result,value.slice(start),source);
  }

  function prepare(lines,profile,source){
    if(!profile.enabled||!profile.entries.length)return lines.map(text=>({remote:text,hits:0}));
    const split=matcher(profile.entries);
    const rows=lines.map(text=>{
      const parts=split(text),hits=(parts.length-1)/2;
      if(!hits)return {remote:text,hits:0};
      // 整段命中，或只剩标点、数字和空白时，无需请求在线服务。
      if(!parts.some(p=>typeof p==='string'&&/[\p{L}\p{M}]/u.test(p))){
        const local=parts.reduce((out,p)=>append(out,typeof p==='string'?p:p[1],source),'');
        return {local,hits};
      }
      return {parts,hits};
    });
    if(!rows.some(row=>row.parts))return rows;
    function encode(compact){
      const format=markers(lines,compact);
      return rows.map(row=>{
        if(!row.parts)return row.remote&&format?{...row,restore:value=>value?.match(format.pattern)?null:value}:row;
        if(!format)return {local:null,hits:0};
        const expected=new Map();
        const remote=row.parts.map(p=>{
          if(typeof p==='string')return p;
          const label=format.make(p[0]);
          expected.set(label,{target:p[1],count:(expected.get(label)?.count||0)+1});
          return label;
        }).join('');
        return {remote,hits:row.hits,restore:value=>restore(value,expected,format.pattern,source)};
      });
    }
    const result=encode(false);
    return result.some(r=>r.remote?.length>1200)||result.reduce((n,r)=>n+(r.remote?.length||0),0)>1600?
      encode(true):result;
  }
  globalThis.FTGlossary=Object.freeze({key,sources,empty,parse,prepare});
})();
