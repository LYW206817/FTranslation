/* Only included in the transient browser-test copy. QA_PLAN is generated locally. */
'use strict';
importScripts('worker.js','qa-plan.js');
const pause=n=>new Promise(r=>setTimeout(r,n));
const cleanErr=e=>String(e?.message||'').match(/^check-[a-z0-9-]+$/)?.[0]||'check-aborted';
const check=(b,k)=>{if(!b)throw Error('check-'+k);};
async function report(part,data) {
  const res=await fetch('http://127.0.0.1:'+QA_PLAN.port+'/aggregate',{
    method:'POST',cache:'no-store',redirect:'error',credentials:'omit',signal:AbortSignal.timeout(5500),
    headers:{'Content-Type':'application/json','X-FT-Test':QA_PLAN.nonce},body:JSON.stringify({part,data})});
  check(res.ok,'collector');
}
const quiet=(name,a)=>report(name,a).catch(()=>{});
const inspect=(tab,what,data={})=>chrome.tabs.sendMessage(tab,{op:'qa',what,...data},{frameId:0});
const stats=tab=>chrome.tabs.sendMessage(tab,{op:'stats'},{frameId:0});
async function waitFor(tab,fn,limit=19200){
  let start=Date.now(),v;
  do {try {v=await inspect(tab,'summary');if(fn(v))return v;}catch{}await pause(450);}while(Date.now()-start<limit);
  return v||{};
}
async function account(){
  const email='ft-cc-'+crypto.randomUUID().slice(0,12)+'@example.com';
  const password=crypto.randomUUID()+'9Az!';
  check(chrome.runtime.getManifest().host_permissions.includes('http://127.0.0.1/*'),'loopback');
  const data=await FTAccount.accountMessage({op:'register',email,password},true);
  check(data.ok && data.signedIn,'register');
  check(data.account.plan==='free' && data.usage.usedMonthlyChars===0,'free-account');
  await report('registered',{owner:data.account.id,available:data.usage.remainingDailyChars});
  check((await FTAccount.accountMessage({op:'logout',generation:data.generation},true)).ok,'register-out');
  const r=await FTAccount.accountMessage({op:'login',email,password},true);
  check(r.ok,'login-'+(r.error||'error'));
  await report('login',{ok:true});
}
async function exercise(vid,test) {
  const label=test.id;
  const send=(stage,body)=>report(label+'-'+stage,body);
  const t=await chrome.tabs.update(vid,{muted:true});
  check(t.mutedInfo?.muted,'mute');
  await chrome.tabs.update(vid,{url:test.url,active:true});
  let pre=await waitFor(vid,v=>v.video&&v.loaded>0&&!v.ad,32000);
  await send('open',pre);
  check(pre.video&&pre.loaded>0&&!pre.ad && Math.abs(pre.dur-test.duration*1000)<4500,'player');
  const before=await inspect(vid,'prepare');
  if(before.hidden || before.capture?.hidden) await chrome.windows.update(t.windowId,{focused:true});
  const old=await chrome.tabs.get(vid);
  check(core.locationKey(old.url)===core.locationKey(test.url),'video');
  const activated=await serial(()=>begin(vid,test.source,!test.tiktok,!!test.site));
  check(activated.ok,'activate-'+(activated.error||'failed'));
  await pause(700);
  let s=await waitFor(vid,v=>v.read&&v.video&&v.loaded>=2&&!v.ad,22500);
  await send('reload',s);
  if (!s.read)await send('diag',{ft:await stats(vid)});
  check(s.read&&s.video&&s.loaded>=2&&!s.ad,'reload');
  await inspect(vid,'prepare');
  await waitFor(vid,v=>v.valid>0 || v.panel>0,6800);
  const ready=await inspect(vid,'summary');
  await send('track',{meta:ready,ft:await stats(vid)});
  if (ready.capture.hidden) {await chrome.windows.update(t.windowId,{focused:true});await pause(600);}
  const first=await inspect(vid,'seek',{to:test.start});
  const firstStats=await stats(vid);
  await send('first',{first,ft:firstStats});
  if (!first.after?.same || first.after?.hidden || !first.after?.different) return;
  if (!test.short) for (const rate of [1,1.5,2]){
    if (rate!==1) {
      const jump=await inspect(vid,'seek',{to:test.start,fast:true});
      await send('back-'+rate,{jump,ft:await stats(vid)});
    }
    const data=await inspect(vid,'play',{rate,seconds:test.seconds});
    const ft=await stats(vid);
    await send('speed-'+rate,{data,ft});
    if (data.error || data.hidden>data.n/2) return;
  }
  const cold=await inspect(vid,'drag',{to:test.far});
  await send('far',{jump:cold,ft:await stats(vid)});
  const warm=await inspect(vid,'drag',{to:test.start});
  await send('warm',{jump:warm,ft:await stats(vid)});
  if(test.tiktok)await send('jumpcheck',{jump:await inspect(vid,'seek',{to:test.far}),ft:await stats(vid)});
  const sweep=await inspect(vid,'sweep',{a:test.far,b:test.start+27,c:test.start});
  await send('sweep',{jump:sweep,ft:await stats(vid)});
}
async function runTest() {
  let tab=null,windowId=null;
  const keep=setInterval(()=>chrome.runtime.getPlatformInfo().catch(()=>{}),15000);
  try {
    await report('start',{version:chrome.runtime.getManifest().version});
    if(QA_PLAN.tests.some(t=>!t.site))await account();
    for(const test of QA_PLAN.tests) {
      try {
        const w=await chrome.windows.create({url:'about:blank',type:'normal',focused:false,width:1100,height:780});
        tab=w.tabs[0].id;windowId=w.id;
        await exercise(tab,test);
      } catch(e) { await quiet(test.id+'-error',{error:cleanErr(e)}); }
      finally {
        await serial(()=>stop()).catch(()=>{});
        if(tab!==null){
          await pause(260);
          try {await quiet(test.id+'-restore',await inspect(tab,'restore'));}catch{}
          try {if ((await chrome.tabs.get(tab)).windowId===windowId) await chrome.tabs.remove(tab);}catch{}
          tab=null;
        }
      }
      await pause(900);
    }
  } catch(e) {await quiet('abort',{error:cleanErr(e)});}
  finally {
    const result=await FTAccount.accountMessage({op:'logout',generation:FTAccount.generation()},true).catch(()=>({ok:false}));
    let local=Object.keys(await chrome.storage.local.get(null)),sess=Object.keys(await chrome.storage.session.get(null));
    await quiet('finished',{logout:result.ok,localOnlyInstall:local.every(k=>k==='installation'),sessionOnlyTimer:sess.every(k=>k==='nextAt'),token:sess.includes('token')});
    clearInterval(keep);
  }
}
chrome.runtime.onInstalled.addListener(e=>{if(e.reason==='install'||e.reason==='update')void runTest();});
