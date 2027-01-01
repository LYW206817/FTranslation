/* 仅限本机验证的在线通道。未承诺厂商的稳定性、免费额度或商用授权。 */
(() => {
  'use strict';
  // 只有扩展代码注册的适配器可以发请求。配置草稿不能提供 URL、请求头或执行代码。
  // 每个适配器提供 encode(from,to,lines) 和 decode(row,to)，逐行对齐及超时等由公共层处理。
  const adapters = new Map([
    ['microsoft',{
      encode(from,to,lines){
        return {endpoint:'https://edge.microsoft.com/translate/translatetext',
          query:{...(from==='auto'?{}:{from}),to,isEnterpriseClient:'false'},contentType:'application/json',body:JSON.stringify(lines)};
      },
      decode(row,to){
        const item=row?.translations?.[0];
        if(item?.to && (typeof item.to!=='string'||item.to.toLowerCase()!==to.toLowerCase()))return null;
        return item?.text;
      }
    }],
    ['google',{
      encode(from,to,lines){
        return {endpoint:'https://translate.googleapis.com/translate_a/t',
          query:{client:'ft-translation',dt:'t',sl:from,tl:to},contentType:'application/x-www-form-urlencoded;charset=UTF-8',
          body:new URLSearchParams(lines.map(line=>['q',line]))};
      },
      decode(row,to,source){
        // 自动识别时谷歌为每条译文附带源语种，仍须保留逐条位置对应。
        if(source==='auto' && Array.isArray(row) && row.length===2 &&
           typeof row[1]==='string' && /^[a-z]{2,8}(?:-[a-z\d]{1,8})*$/i.test(row[1]))return row[0];
        return row;
      }
    }]
  ]);
  const known = name => adapters.has(name);
  const error = code => ({ok:false,error:code});
  // 来源、路径、语言与请求头只由扩展选择。网页无权提供 URL、凭证或代理参数。
  function build(provider,source,lines,target) {
    const pair=FTCore.pair(source,target);
    if (!known(provider)||!pair||!FTCore.supportsPair(provider,source,target))throw new TypeError('provider or language');
    const adapter=adapters.get(provider);
    const from=FTCore.providerLanguage(provider,source,'source'),to=FTCore.providerLanguage(provider,pair.target);
    const {endpoint,query,contentType,body}=adapter.encode(from,to,lines);
    const url=new URL(endpoint);
    url.search=new URLSearchParams(query);
    const headers={'Content-Type':contentType};
    return {url:url.href,to,init:{method:'POST',headers,body,cache:'no-store',redirect:'error',
      referrerPolicy:'no-referrer',credentials:'omit'}};
  }
  function parse(provider,data,count,to,keepAligned=false,source) {
    if (!known(provider)||!Array.isArray(data)||data.length!==count) return null;
    const adapter=adapters.get(provider);
    const out=data.map(row=>{
      const value=adapter.decode(row,to,source);
      return typeof value==='string' && value.length<=4200 ? FTCore.clean(value)||null : null;
    });
    return (keepAligned?out.some(Boolean):out.every(Boolean))?out:null;
  }
  async function request(provider,source,lines,signal,timeoutMs=14000,keepAligned=false,recovery=false,target) {
    if (!known(provider)||!FTCore.pair(source,target))return error('bad');
    if(!FTCore.supportsPair(provider,source,target))return error('language-provider');
    const started=performance.now();
    try {
      const {url,to,init}=build(provider,source,lines,target);
      const deadline=AbortSignal.timeout(timeoutMs);
      const res=await fetch(url,{...init,signal:AbortSignal.any([signal,deadline])});
      if (!res.ok) {
        if(res.status===429)return error('limit');
        if([401,403].includes(res.status))return error('provider-denied');
        if(recovery&&[413,422].includes(res.status))return error(recovery==='page'?'page-rejected':'cue-rejected');
        if(keepAligned&&!recovery&&[400,413,422].includes(res.status))return error('format');
        if(recovery==='page'&&res.status===400)return error('format');
        return error([408,500,502,503,504].includes(res.status)?'provider-temporary':'provider-http');
      }
      if (!res.body||Number(res.headers.get('content-length'))>131072) return error('format');
      const rd=res.body.getReader(),decoder=new TextDecoder('utf-8',{fatal:true});
      let length=0,text='';
      for (;;) {
        const part=await rd.read();
        if(part.done)break;
        length+=part.value.byteLength;
        if(length>131072){void rd.cancel().catch(()=>{});return error('format');}
        try{text+=decoder.decode(part.value,{stream:true});}
        catch{void rd.cancel().catch(()=>{});return error('format');}
      }
      try{text+=decoder.decode();}catch{return error('format');}
      let out;
      try {out=parse(provider,JSON.parse(text),lines.length,to,keepAligned,source);} catch {}
      if (!out) return error('format');
      return {ok:true,out,ms:Math.round(performance.now()-started),chars:lines.reduce((n,t)=>n+t.length,0),
              inTokens:0,outTokens:0,wrapped:false};
    } catch (e) {
      return error(signal.aborted?'off':e?.name==='TimeoutError'?'timeout':'network');
    }
  }
  globalThis.FTDirect=Object.freeze({known,build,parse,request});
})();
