'use strict';
const pdfSlot=tab=>'ftPdf.'+tab;
const pdfRun=async tab=>(await store.get(pdfSlot(tab)))[pdfSlot(tab)];
const savePdf=run=>store.set({[pdfSlot(run.tab)]:run});
const pdfFlights=new Map();
const pdfImports=new Map();
const pdfBytes=16*1024*1024;

function asPdf(s){
  return s.id===chrome.runtime.id && s.frameId===0 && s.documentId &&
    Number.isInteger(s.tab?.id) && s.url?.split('?')[0]===pdfUrl;
}
async function openPdf(tab,opener){
  if(tab===undefined){
    await chrome.tabs.create({url:pdfUrl,openerTabId:opener});
    return {ok:true};
  }
  if(!Number.isInteger(tab))return fail('page');
  const live=await chrome.tabs.get(tab);
  if(!live.active || !/^https?:\/\//.test(live.url||''))return fail('page');
  // 用户点击「网页 PDF」后先判断当前页是否有候选。不取文件内容，也不为普通网页打开空白阅读页。
  try{
    const [probe]=await chrome.scripting.executeScript({
      target:{tabId:tab,frameIds:[0]},args:[live.url,0],func:inspectPagePdf
    });
    if(probe?.result?.found===false)return fail('no-web-pdf');
    if(probe?.result?.error)return fail('page');
  }catch{
    // Chrome 内置 PDF 阅读器可能拒绝注入，保留原有导入与本地选择入口。
  }
  const current=await chrome.tabs.get(tab);
  if(!current.active||current.url!==live.url)return fail('page');
  const now=Date.now();
  for(const [key,intent] of pdfImports)if(intent.until<=now)pdfImports.delete(key);
  const key=crypto.randomUUID();
  pdfImports.set(key,{tab,url:live.url,until:now+30000});
  try{await chrome.tabs.create({url:pdfUrl+'?import='+key,openerTabId:tab});}
  catch(e){pdfImports.delete(key);throw e;}
  return {ok:true};
}
// 由 Chrome 在源页面的隔离环境内执行，不能引用后台变量。读取时再次验证页面和候选。
async function inspectPagePdf(expected,limit){
  const fail=error=>({ok:false,error});
  if(location.href!==expected)return fail('web-unavailable');
  const candidates=new Set();
  const isPdfType=type=>type?.split(';')[0].trim().toLowerCase()==='application/pdf';
  if(isPdfType(document.contentType))candidates.add(location.href);
  else for(const el of document.querySelectorAll('iframe[src], embed[src], object[data]')){
    const raw=el.getAttribute('src')||el.getAttribute('data');
    if(!raw?.trim())continue;
    try{
      const url=new URL(raw,document.baseURI);
      if(!isPdfType(el.getAttribute('type')) && !/\.pdf$/i.test(url.pathname))continue;
      url.hash='';
      candidates.add(url.href);
    }catch{}
  }
  if(limit===0)return {ok:true,found:candidates.size>0};
  if(candidates.size!==1)return fail(candidates.size?'web-multiple':'web-unavailable');
  const url=new URL(candidates.values().next().value);
  if(!/^https?:$/.test(url.protocol) || url.origin!==location.origin || url.username || url.password)
    return fail('web-unavailable');
  // 只在原网页权限内读取明确的同源资源。跳转、凭据和大文件交由浏览器保存后再选择。
  const response=await fetch(url,{signal:AbortSignal.timeout(12000),cache:'no-store',
    credentials:'omit',redirect:'error',referrerPolicy:'no-referrer'});
  if(response.status!==200 || !response.body)return fail('web-unavailable');
  if(Number(response.headers.get('content-length'))>limit)return fail('too-large');
  const reader=response.body.getReader();
  const chunks=[];
  let size=0;
  for(;;){
    const part=await reader.read();
    if(part.done)break;
    size+=part.value.length;
    if(size>limit){
      void reader.cancel().catch(()=>{});
      return fail('too-large');
    }
    chunks.push(part.value);
  }
  const blob=new Blob(chunks,{type:'application/pdf'});
  const prefix=new TextDecoder().decode(await blob.slice(0,1024).arrayBuffer());
  if(!prefix.includes('%PDF-'))return fail('invalid');
  const data=await new Promise((resolve,reject)=>{
    const file=new FileReader();
    file.onload=()=>resolve(file.result.split(',')[1]);
    file.onerror=()=>reject(file.error);
    file.readAsDataURL(blob);
  });
  return {ok:true,data};
}
async function readWebPdf(s){
  const key=new URL(s.url).searchParams.get('import');
  const intent=pdfImports.get(key);
  pdfImports.delete(key);
  if(!intent || intent.until<=Date.now())return fail('web-unavailable');
  try{
    const [reply]=await chrome.scripting.executeScript({
      target:{tabId:intent.tab,frameIds:[0]},args:[intent.url,pdfBytes],
      func:inspectPagePdf
    });
    return reply?.result||fail('web-unavailable');
  }catch{return fail('web-unavailable');}
}
async function closePdf(tab,doc,id){
  const run=await pdfRun(tab);
  if(!run || doc && run.doc!==doc || id && run.id!==id)return {ok:true};
  pdfFlights.get(tab)?.abort.abort();
  await store.remove(pdfSlot(tab));
  return {ok:true};
}
async function beginPdf(m,s){
  const direction=core.pair(m.source,m.target);
  if(!Number.isSafeInteger(m.fileGeneration)||m.fileGeneration<1||!FTServices.resolve('page',m.provider)||!direction||
     !core.supportsPair(m.provider,direction.source,direction.target))return fail('bad');
  const tab=s.tab.id;
  const previous=await pdfRun(tab);
  if(previous?.doc===s.documentId){
    if(previous.fileGeneration>m.fileGeneration)return fail('off');
    if(previous.fileGeneration===m.fileGeneration){
      const target=previous.target??core.defaultTarget(previous.source);
      if(previous.provider===m.provider&&previous.source===direction.source&&target===direction.target)
        return {ok:true,id:previous.id,...direction};
      if(previous.batches)return fail('occupied');
    }
  }
  // 新文件只能替换同一阅读器较旧的授权。重发同代授权可找回丢失的回执。
  await closePdf(tab);
  const run={tab,doc:s.documentId,id:crypto.randomUUID(),provider:m.provider,source:direction.source,
    account:FTAccount.generation(),private:s.tab.incognito,
    fileGeneration:m.fileGeneration,sent:0,batches:0};
  // 缓存和授权沿用首次送译时的语向。旧会话没有目标语言字段时按原默认规则解析。
  if(direction.target!==core.defaultTarget(direction.source))run.target=direction.target;
  await savePdf(run);
  return {ok:true,id:run.id,...direction};
}
async function translatePdf(m,s){
  const {lines}=m;
  if(!Array.isArray(lines)||!lines.length||lines.length>8||new Set(lines).size!==lines.length||
     lines.some(t=>typeof t!=='string'||!t||t.length>1200||core.clean(t)!==t)||
     !Number.isSafeInteger(m.seq)||m.seq<1)return fail('bad');
  const chars=lines.reduce((sum,text)=>sum+text.length,0);
  if(chars>1600)return fail('bad');
  const tab=s.tab.id;
  const permit=await serial(async()=>{
    const run=await pdfRun(tab);
    if(run?.doc!==s.documentId||run.id!==m.id||!grantActive(run))return fail('off');
    if(run.failure)return fail(run.failure);
    if(!core.supportsPair(run.provider,run.source,run.target??core.defaultTarget(run.source)))return fail('bad');
    if(lines.some(t=>!core.matchesSource(t,run.source)))return fail('bad');
    if(pdfFlights.has(tab)||pdfFlights.size>=2)return fail('busy');
    run.sent+=chars;
    run.batches++;
    await savePdf(run);
    const abort=new AbortController();
    const flight={abort,seq:m.seq,id:run.id};
    pdfFlights.set(tab,flight);
    const target=run.target??core.defaultTarget(run.source);
    const response=translateBatch(run,m.ocr===true?'ocr-translation':'pdf',lines,m.seq,target,abort.signal,()=>
      FTDirect.request(run.provider,run.source,lines,abort.signal,9000,true,false,target));
    return {run,flight,response};
  });
  if(!permit.run)return permit;
  const {run,flight}=permit;
  try{
    const result=await permit.response;
    return await serial(async()=>{
      const live=await pdfRun(tab);
      if(live?.id!==run.id)return fail('off');
      if(core.accountErrors[result.error]||['limit','provider-denied','provider-http'].includes(result.error)){
        live.failure=result.error;
        await savePdf(live);
      }
      const meter={sent:run.sent,batches:run.batches};
      return flight.abort.signal.aborted?{...fail('off'),...meter}:{...result,...meter};
    });
  }finally{if(pdfFlights.get(tab)===flight)pdfFlights.delete(tab);}
}
function handlePdf(m,s){
  if(m.op==='pdf-read-web')return readWebPdf(s);
  if(m.op==='pdf-begin')return serial(()=>beginPdf(m,s));
  if(m.op==='pdf-translate')return translatePdf(m,s);
  return serial(async()=>{
    if(m.op==='pdf-close')return closePdf(s.tab.id,s.documentId,m.id);
    const run=await pdfRun(s.tab.id);
    if(run?.doc!==s.documentId || run.id!==m.id)return fail('off');
    if(m.op==='pdf-cancel'){
      const flight=pdfFlights.get(s.tab.id);
      if(flight?.id===run.id && flight.seq===m.seq)flight.abort.abort();
      return {ok:true,sent:run.sent,batches:run.batches};
    }
    return fail('bad');
  });
}
