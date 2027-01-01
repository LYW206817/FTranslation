'use strict';

const visualDocument='visual-offscreen.html';
const visualDocumentUrl=chrome.runtime.getURL(visualDocument);
const visualPermissions=['tabCapture','offscreen'];
let visualGrant=null;

function visualRunning(tabId){
  return !!visualGrant && visualGrant.tab===tabId && visualGrant.ready && !visualGrant.revoked;
}

function visualMessage(grant,op,data={},ms=1500){
  return withDeadline(chrome.runtime.sendMessage({target:'ft-visual-offscreen',op,token:grant.token,...data}),ms);
}

async function closeVisualDocument(){
  // Revocation can remove this API before the document finishes shutting down.
  if(!chrome.offscreen||!chrome.runtime.getContexts)return;
  const contexts=await chrome.runtime.getContexts({contextTypes:['OFFSCREEN_DOCUMENT'],documentUrls:[visualDocumentUrl]}).catch(()=>[]);
  if(contexts.length)await chrome.offscreen.closeDocument().catch(()=>{});
}

async function stopTikTokVisual(tabId){
  const grant=visualGrant;
  if(!grant||grant.tab!==tabId)return;
  visualGrant=null;
  void chrome.tabs.sendMessage(grant.tab,{op:'visual-lost',id:grant.id,token:grant.token},
    {documentId:grant.doc}).catch(()=>{});
  await visualMessage(grant,'stop',{},500).catch(()=>{});
  await closeVisualDocument();
}

function revokeVisual(grant){
  if(!grant||grant.revoked)return;
  // Block new work immediately, including while a permission change interrupts startup.
  grant.revoked=true;
  void visualMessage(grant,'stop',{},500).catch(()=>{});
  void serial(()=>visualGrant===grant?stopTikTokVisual(grant.tab):null).catch(()=>{});
}

async function visualTarget(tabId){
  const tab=await chrome.tabs.get(tabId).catch(()=>null);
  const key=core.locationKey(tab?.url);
  if(!tab?.active||tab.incognito||!key.startsWith('t/'))return null;
  const window=await chrome.windows.get(tab.windowId).catch(()=>null);
  if(!window?.focused||window.state==='minimized')return null;
  return {tab,key};
}

async function setTikTokVisual(tabId,enabled){
  if(!Number.isInteger(tabId)||typeof enabled!=='boolean')return fail('bad');
  const target=await visualTarget(tabId);
  if(!target)return fail('capture-page');
  const {run}=await videoState(tabId);
  if(run?.kind!=='video'||!run.doc||!grantActive(run)||run.digest!==await pageHash(target.tab.url))return fail('capture-page');
  if(enabled && (run.site||!FTDirect.known(run.provider)||run.source==='zh'))return fail('capture-page');
  if(enabled && !await chrome.permissions.contains({permissions:visualPermissions}))return fail('capture-permission');
  if(!enabled)await stopTikTokVisual(tabId);
  if(enabled && visualGrant?.tab===tabId && visualGrant.id===run.id && visualRunning(tabId))return {ok:true};
  const token=enabled?crypto.randomUUID():null;
  const gate=await withDeadline(chrome.tabs.sendMessage(tabId,{op:'visual-mode',id:run.id,enabled,token},
    {documentId:run.doc}),1000).catch(()=>null);
  if(!gate?.ok)return fail('capture-page');
  if(!enabled)return {ok:true};

  if(visualGrant)await stopTikTokVisual(visualGrant.tab);
  const grant={tab:tabId,window:target.tab.windowId,doc:run.doc,id:run.id,key:target.key,token,
    ready:false,revoked:false,sampling:false,lastSample:-Infinity};
  visualGrant=grant;
  try{
    await closeVisualDocument();
    await chrome.offscreen.createDocument({url:visualDocument,reasons:['USER_MEDIA','WORKERS'],
      justification:'在本机识别已授权 TikTok 标签页的视频字幕区域'});
    const active=await visualTarget(tabId);
    if(grant.revoked||active?.key!==grant.key||active.tab.windowId!==grant.window)throw Error();
    const status=await withDeadline(chrome.tabs.sendMessage(tabId,{op:'stats'},{documentId:grant.doc}),1000);
    if(!status?.active||grant.revoked)throw Error();
    const streamId=await chrome.tabCapture.getMediaStreamId({targetTabId:tabId});
    if(grant.revoked)throw Error();
    const result=await visualMessage(grant,'start',{streamId},6500);
    if(!result?.ok||grant.revoked||visualGrant!==grant)throw Error();
    grant.ready=true;
    return {ok:true};
  }catch{
    if(visualGrant===grant)await stopTikTokVisual(tabId);
    // 保留页面的画面确认开关，失败时不能按原轨时间提前显示。
    return fail('capture-start');
  }
}

function validVisualCrop(crop,aspect){
  if(!crop||!Number.isFinite(aspect)||aspect<.2||aspect>8)return false;
  const {x,y,width,height}=crop;
  return [x,y,width,height].every(Number.isFinite)&&x>=0&&y>=0&&width>=.04&&height>=.035&&
    x+width<=1.000001&&y+height<=1.000001&&height<=.62&&width*height<=.56;
}

async function sampleTikTokVisual(m,s){
  const grant=visualGrant;
  if(!grant||grant.id!==m.id||grant.token!==m.token||grant.doc!==s.documentId||
     grant.tab!==s.tab.id||grant.window!==s.tab.windowId||grant.revoked)return fail('capture-off');
  if(!grant.ready)return fail('busy');
  const heartbeat=m.op==='visual-heartbeat';
  if(!heartbeat && (!Number.isSafeInteger(m.seq)||m.seq<0||typeof m.text!=='string'||
     !core.isLine(m.text)||core.language(m.text)!=='en'||!validVisualCrop(m.crop,m.aspect)))return fail('capture-shape');
  const target=await visualTarget(grant.tab);
  const {run}=await videoState(grant.tab);
  if(!target||target.key!==grant.key||target.tab.windowId!==grant.window||run?.id!==grant.id||
     run.doc!==grant.doc||!grantActive(run)||!await match(run,s,target.tab)){
    revokeVisual(grant);
    return fail('capture-off');
  }
  if(grant!==visualGrant||grant.revoked)return fail('capture-off');
  if(!heartbeat && (grant.sampling||performance.now()-grant.lastSample<335))return fail('busy');
  if(!heartbeat){grant.sampling=true;grant.lastSample=performance.now();}
  try{
    const data=heartbeat?{}:{seq:m.seq,crop:m.crop,aspect:m.aspect,text:m.text};
    const r=await visualMessage(grant,heartbeat?'heartbeat':'sample',data,heartbeat?1000:10500);
    if(grant!==visualGrant||grant.revoked)return fail('capture-off');
    if(!r?.ok){revokeVisual(grant);return fail('capture-off');}
    return {ok:true,confirmed:!heartbeat&&r.confirmed===true};
  }catch{
    revokeVisual(grant);
    return fail('capture-off');
  }finally{
    if(!heartbeat)grant.sampling=false;
  }
}

chrome.tabs.onActivated.addListener(({tabId,windowId})=>{
  if(visualGrant?.window===windowId&&visualGrant.tab!==tabId)revokeVisual(visualGrant);
});
chrome.tabs.onUpdated.addListener((tabId,{status,url})=>{
  if(visualGrant?.tab===tabId && (status==='loading'||url&&core.locationKey(url)!==visualGrant.key))revokeVisual(visualGrant);
});
chrome.windows.onFocusChanged.addListener(windowId=>{
  if(visualGrant&&visualGrant.window!==windowId)revokeVisual(visualGrant);
});
chrome.permissions.onRemoved.addListener(({permissions=[]})=>{
  if(visualPermissions.some(name=>permissions.includes(name)))revokeVisual(visualGrant);
});
chrome.runtime.onMessage.addListener((m,s)=>{
  if(m?.op!=='visual-offscreen-ended'||s.id!==chrome.runtime.id||s.url!==visualDocumentUrl||s.tab)return;
  if(visualGrant?.token===m.token)revokeVisual(visualGrant);
});
