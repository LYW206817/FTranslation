/* 仅限本机验证的在线通道。未承诺厂商的稳定性、免费额度或商用授权。 */
(() => {
  'use strict';
  const known = name => name === 'google' || name === 'microsoft';
  const error = code => ({ok:false,error:code});
  // 来源、路径、语言与请求头只由扩展选择。网页无权提供 URL、凭证或代理参数。
  function build(provider,source,lines) {
    if (!known(provider) || !['en','zh'].includes(source)) throw new TypeError('provider');
    const google=provider==='google', chinese=google?'zh-CN':'zh-Hans';
    const from=source==='en'?'en':chinese, to=source==='en'?chinese:'en';
    const url=google ? new URL('https://translate.googleapis.com/translate_a/t') :
                      new URL('https://edge.microsoft.com/translate/translatetext');
    url.search=new URLSearchParams(google ? {client:'ft-translation',dt:'t',sl:from,tl:to} :
                                           {from,to,isEnterpriseClient:'false'});
    // 每条各占一项。正文只在 POST 请求体中，不把多条拼成字符串再猜换行。
    const body=google?new URLSearchParams(lines.map(line=>['q',line])):JSON.stringify(lines);
    const headers={'Content-Type':google?'application/x-www-form-urlencoded;charset=UTF-8':'application/json'};
    return {url:url.href,to,init:{method:'POST',headers,body,cache:'no-store',redirect:'error',
      referrerPolicy:'no-referrer',credentials:'omit'}};
  }
  function parse(provider,data,count,to) {
    if (!known(provider)||!Array.isArray(data)||data.length!==count) return null;
    const out=[];
    for(const row of data) {
      const item=provider==='microsoft'?row?.translations?.[0]:null;
      if (item?.to && item.to.toLowerCase()!==to.toLowerCase()) return null;
      const value=provider==='google'?row:item?.text;
      if (typeof value!=='string'||value.length>4200||!FTCore.clean(value)) return null;
      out.push(FTCore.clean(value));
    }
    return out;
  }
  async function request(provider,source,lines,signal) {
    if (!known(provider))return error('bad');
    const started=performance.now();
    try {
      const {url,to,init}=build(provider,source,lines);
      const deadline=AbortSignal.timeout(14000);
      const res=await fetch(url,{...init,signal:AbortSignal.any([signal,deadline])});
      if (!res.ok) return error(res.status===429?'limit':[401,403].includes(res.status)?'provider-denied':'provider-http');
      if (!res.body||Number(res.headers.get('content-length'))>131072) return error('format');
      const rd=res.body.getReader(),decoder=new TextDecoder('utf-8',{fatal:true});
      let length=0,text='';
      for (;;) {
        const part=await rd.read();
        if(part.done)break;
        length+=part.value.byteLength;
        if(length>131072){await rd.cancel();return error('format');}
        text+=decoder.decode(part.value,{stream:true});
      }
      text+=decoder.decode();
      let out;
      try {out=parse(provider,JSON.parse(text),lines.length,to);} catch {}
      if (!out) return error('format');
      return {ok:true,out,ms:Math.round(performance.now()-started),chars:lines.reduce((n,t)=>n+t.length,0),
              inTokens:0,outTokens:0,wrapped:false};
    } catch (e) {
      return error(signal.aborted?'off':e?.name==='TimeoutError'?'timeout':'network');
    }
  }
  globalThis.FTDirect=Object.freeze({known,build,parse,request});
})();
