/* Test-only isolated script: no text, URLs or identifiers are included in replies. */
(() => {
'use strict';
const B=location.hostname==='www.bilibili.com';
const T=location.hostname==='www.tiktok.com';
const get=()=>T?[...document.querySelectorAll("video")].find(v=>v.closest('.xgplayer-container')?.id?.endsWith('-'+location.pathname.split('/').filter(Boolean).at(-1))):document.querySelector(B?'#bilibili-player video':'#movie_player video');
const wait=n=>new Promise(r=>setTimeout(r,n));
const now=()=>performance.now(),ms=(x=0)=>Math.round(x*1000);
let track=[],recv=0,net=0,raw=0,panel=[],prior,origCC,changedCC=false;
let paired=[],vttError=0,pairCount=0,pairMatch=0,emptyTarget=0;
if(T){
  // QA-only isolated world. Copy the public response already used by this test instance.
  const original=globalThis.fetch;
  globalThis.fetch=async (url,options)=>{
    const res=await original(url,options);
    if(!res.ok || !FTTikTok.permitted(url))return res;
    try {
      const item=JSON.parse(document.querySelector('#__UNIVERSAL_DATA_FOR_REHYDRATION__').textContent).__DEFAULT_SCOPE__['webapp.video-detail'].itemInfo.itemStruct;
      if(!location.pathname.endsWith('/'+item.id))return res;
      const meta=item.video.claInfo.captionInfos.find(r=>r.url===url && r.captionFormat==='webvtt');
      if(!meta)return res;
      recv=now();net++;
      const body=(await res.clone().text()).replace(/\r/g,'');
      const time=s=>s.split(':').reduce((a,x)=>a*60+Number(x),0);
      const list=Array.from(body.matchAll(/([\d:.]+)\s+-->\s+([\d:.]+).*?\n([\s\S]*?)(?=\n\s*\n|$)/g)).map(m=>[time(m[1]),time(m[2]),m[3].replace(/<[^>]+>/g,'').trim()]);
      if(meta.isOriginalCaption){track=list;raw=track.length;}else paired=list;
    }catch{vttError++;}
    return res;
  };
}
const ccNode=()=>document.querySelector('.ytp-subtitles-button');
function native(){
  if(T){const x=get()?.currentTime;return track.find(c=>c[0]<=x && x<c[1])?.[2]||'';}
  return [...document.querySelectorAll(B?'.bili-subtitle-x-subtitle-panel-major-group .bili-subtitle-x-subtitle-panel-text':'.ytp-caption-segment')].map(e=>e.textContent.trim()).join(' ').trim();
}
const key=s=>s.normalize('NFKC').replace(/[\p{S}\p{P}\s]/gu,'').toLowerCase();
function equal(a,b){
  const x=key(a),y=key(b);
  return !!x && !!y && (x===y || Math.min(x.length,y.length)>=2 && (x.includes(y)||y.includes(x)));
}
const lang=s=>/[\u3400-\u9fff]/.test(s)?'zh':/[A-Za-z]{2}/.test(s)?'en':'';
function resources(){
  if(T)return [{tracks:net,original:track.length,official:paired.length,parseErrors:vttError,pairCount,pairMatch,emptyTarget}];
  return performance.getEntriesByType('resource').filter(e=>{
    const u=new URL(e.name);
    return B?u.hostname==='aisubtitle.hdslb.com' && u.pathname.startsWith('/bfs/'):u.pathname==='/api/timedtext';
  }).map(e=>({xhr:e.initiatorType==='xmlhttprequest',json:e.contentType==='application/json',ms:Math.round(e.duration),status:e.responseStatus||0,size:e.decodedBodySize})).slice(-10);
}
document.addEventListener('ft-cc-track-v1',e=>{
  if(!recv)return;
  try{
    const rows=JSON.parse(e.detail);
    if(!Array.isArray(rows))return;
    raw=rows.length;net++;
    track=rows.filter(c=>Number.isFinite(c[0])&&c[0]>=0&&c[0]<c[1]&&typeof c[2]==='string'&&c[2].trim());
  }catch{}
});
document.addEventListener('ft-cc-read-v1',()=>{recv=now();});
document.addEventListener('ft-cc-release-v1',()=>{panel=[];track=[];recv=0;});
function panelRows(){
  if(B||T)return [];
  return [...document.querySelectorAll('transcript-segment-view-model, ytd-transcript-segment-renderer')].map(n=>{
    let x=n.querySelector('.ytwTranscriptSegmentViewModelTimestamp,.segment-timestamp')?.textContent?.trim();
    let start=x?.split(':').reduce((a,b)=>60*a+Number(b),0);
    const text=n.querySelector('.ytAttributedStringHost,.segment-text')?.textContent?.trim();
    return {start,text,n};
  }).filter(e=>Number.isFinite(e.start)&&!!e.text);
}
function sample(){
  const v=get(),a=native(),root=document.querySelector('[data-ft-bilingual]'),s=root?.shadowRoot;
  const left=s?.querySelector('.src')?.textContent||'',right=s?.querySelector('.out')?.textContent||'';
  const rect=root?.getBoundingClientRect(),box=s?.querySelector('.box')?.getBoundingClientRect(),bounds=v?.getBoundingClientRect();
  const painted=!!(left&&right&&rect?.height&&box?.width && root.checkVisibility({checkOpacity:true,checkVisibilityCSS:true}) && !document.hidden);
  const fit=painted && box.top>=bounds.top-2 && box.bottom<=bounds.bottom+2 && box.left>=bounds.left-3 && box.right<=bounds.right+3;
  const time=v?.currentTime||0;
  const pos=track.findIndex(c=>c[0]<=time && time<c[1]);
  const yt=panel.findIndex(r=>r.n.classList.contains('ytwTranscriptSegmentViewModelHostActive')||r.n.hasAttribute('active'));
  const selected=track.length?track[pos]?.[2]:panel[yt]?.text;
  if(T&&paired.length&&a){
    const d=paired.find(c=>c[0]<=time&&time<c[1]);
    if(!d)emptyTarget++;
    else {pairCount++;if(painted&&key(right)===key(d[2]))pairMatch++;}
  }
  const exact=a?track.filter(c=>c[0]<=time && time<c[1] && equal(c[2],a)).length:0;
  const closest=a?track.filter(c=>Math.abs(c[0]-time)<35 && equal(c[2],a)).map(c=>Math.max(0,c[0]-time,time-c[1])).sort((x,y)=>x-y)[0]:undefined;
  return {time:ms(time),native:!!a,srcLang:lang(a),painted,fit,same:painted&&equal(left,a),different:painted&&lang(right)!==lang(left)&&!!lang(right),inTrack:!!selected,trackMatch:!!selected&&!!a&&equal(a,selected),rowMatch:!!selected&&painted&&equal(left,selected),idx:track.length?pos:yt,hidden:document.hidden,exact:!!exact,gap:closest===undefined?-1:ms(closest)};
}
function summary(){
  const v=get();
  if(!v)return {video:false};
  panel=panelRows();
  const capture=sample();
  return {video:true,dur:ms(v.duration||0),loaded:v.readyState,nativeTextTracks:v.textTracks.length,net,raw,read:!!recv,valid:track.length,panel:panel.length,panelLang:lang(panel[3]?.text||''),cc:B?!!document.querySelector('.bpx-player-ctrl-subtitle'):ccNode()?.getAttribute('aria-pressed')==='true',r:resources(),competitor:!!document.querySelector('#immersive-translate-caption-window'),ad:!!document.querySelector('#movie_player.ad-showing'),capture};
}
async function prepare(){
  const v=get();
  if(!v || document.querySelector('#movie_player.ad-showing'))return summary();
  if(prior===undefined)prior=v.playbackRate;
  v.pause();
  if(!B && !T && ccNode()?.getAttribute('aria-pressed')==='false' && !ccNode().disabled && !changedCC){
    origCC=false;changedCC=true;ccNode().click();await wait(850);
  }
  return summary();
}
async function jump(to,fast){
  const v=get();v.pause();
  panel=panelRows();
  const start=now();
  let startSeeking=null,land=null,firstNative=null,firstPaint=null,firstMatch=null,stale=0,settled=0,last=0,n=0,check;
  const when=()=>Math.round(now()-start);
  const onSeek=()=>{if(startSeeking===null)startSeeking=when();};
  v.addEventListener('seeking',onSeek);
  v.currentTime=to;
  do {
    await wait(30);
    if(v.seeking || Math.abs(v.currentTime-to)>.28) continue;
    check=sample();n++;
    if(land===null)land=when();
    if(check.native && firstNative===null)firstNative=when();
    if(check.painted && firstPaint===null)firstPaint=when();
    if(check.painted && check.native && !check.same)stale++;
    if(check.painted && check.same && check.different){
      if(firstMatch===null)firstMatch=when();
      if(!settled)settled=when();
      if(when()-settled>120)break;
    }else settled=0;
    last=when();
  }while(when()<(fast?2100:6800));
  v.removeEventListener('seeking',onSeek);
  return {to:ms(to),startSeeking,land,firstNative,firstPaint,firstMatch,stale,n,after:check||sample()};
}
async function play(rate,seconds){
  const v=get();panel=panelRows();
  const begin=v.currentTime,stamp=now(),gaps=[];
  let exact=0,unmatched=0,withinHalf=0;
  let n=0,withCC=0,dual=0,aligned=0,bad=0,wrong=0,orphan=0,hidden=0,clipped=0,ref=0,independent=0,matchRef=0,boundary=0,covered=0,rateN=0,activeStamp=0,prev=-1,within=0,lastMedia=null,maxSampleGap=0,empty=0;
  let times=[],visited=new Set(),firsts=new Set(),dur=0,okWall=0,missRun=0,longest=0,currentRun=0,lastWall=null,stall=0,phase=null,readyAt=0;
  v.playbackRate=rate;
  try {
    await v.play();
    while(v.currentTime<begin+seconds && now()-stamp<seconds/rate*1000+9000 && !v.ended){
      const s=sample(),clock=now();n++;
      const step=lastWall===null?0:Math.round(clock-lastWall);
      maxSampleGap=Math.max(maxSampleGap,step);lastWall=clock;
      if(v.playbackRate===rate)rateN++;
      if(s.hidden)hidden++;
      if(v.readyState<3 || s.time===lastMedia)stall+=step;
      if(s.painted){dual++;if(!s.fit)clipped++;if(!s.different)wrong++;}
      if(s.native){
        withCC++;dur+=step;
        if(s.exact)exact++;
        if(s.gap<0)unmatched++;else{gaps.push(s.gap);if(s.gap<=500)withinHalf++;}
        if(s.same){aligned++;okWall+=step;currentRun=0;}
        else {if(s.painted)bad++;currentRun+=step;longest=Math.max(longest,currentRun);}
      }else {currentRun=0;empty++;if(s.painted)orphan++;}
      if(s.inTrack && s.native) {ref++;if(s.trackMatch)independent++;if(s.rowMatch)matchRef++;}
      if(s.idx>=0 && s.native && s.trackMatch) {
        if(prev!==s.idx){phase=s.idx;activeStamp=clock;boundary++;prev=s.idx;visited.add(s.idx);}
        if(s.same && s.different && phase!==null && s.rowMatch){
          const lag=Math.round(clock-activeStamp);times.push(lag);if(lag===0)within++;covered++;firsts.add(s.idx);phase=null;
        }
      }
      lastMedia=s.time;
      await wait(32);
    }
  } finally {v.pause();if (prior!==undefined) v.playbackRate=prior;}
  gaps.sort((a,b)=>a-b);
  return {rate,start:ms(begin),end:ms(v.currentTime),wall:Math.round(now()-stamp),n,rateN,hidden,withCC,dual,aligned,bad,orphan,wrong,clipped,ref,independent,matchRef,boundary,covered,within,times:times.slice(0,40),distinct:visited.size,seen:firsts.size,dur,okWall,longest,maxSampleGap,stall,empty,exact,unmatched,withinHalf,gap95:gaps[Math.ceil(gaps.length*.95)-1],gapMax:gaps.at(-1)};
}
async function drag(to) {
  const v=get(),p=T?v?.closest('[data-e2e="feed-video"],[data-e2e="browse-video"]'):document.querySelector(B?'#bilibili-player .bpx-player-video-area':'#movie_player');
  if(!v||!p)return {error:1};
  v.pause();
  const at=v.currentTime,area=p.getBoundingClientRect();
  p.dispatchEvent(new MouseEvent('mousemove',{bubbles:true,clientX:area.x+90,clientY:area.y+90}));
  await wait(260);
  const bar=T?p.querySelector('[role="slider"]'):document.querySelector(B?'.bpx-player-progress-area .bpx-player-progress-schedule-wrap':'.ytp-progress-bar[role="slider"]');
  if(!bar || !bar.offsetWidth)return {error:2};
  const b=(T?bar.parentElement:bar).getBoundingClientRect(),slider=T?bar:document.querySelector(B?'.bpx-player-progress-area .bpx-player-progress-schedule-current':'.ytp-progress-bar-padding')||bar;
  let seeks=0,settled=0;
  const moved=()=>seeks++,stable=()=>settled++;
  v.addEventListener('seeking',moved);v.addEventListener('seeked',stable);
  const emit=(name,position,down)=> {
    const init={view:window,bubbles:true,cancelable:true,composed:true,clientX:Math.round(b.left+b.width*position/v.duration),clientY:b.top+b.height/2,buttons:down?1:0,button:0};
    slider.dispatchEvent(new PointerEvent('pointer'+name,{...init,pointerId:1,isPrimary:true,pointerType:'mouse'}));
    slider.dispatchEvent(new MouseEvent('mouse'+name,init));
  };
  emit('move',at,false);emit('down',at,true);
  for(let j=1;j<=7;j++){await wait(43);emit('move',at+(to-at)*j/7,true);}
  const start=performance.now();emit('up',to,false);
  const stay=()=>v.pause();
  v.addEventListener('play',stay);v.pause();
  let firstMatch=null,end=null,stale=0,total=0;
  do{
    await wait(45);const t=Math.round(performance.now()-start);
    if(!v.seeking&&Math.abs(v.currentTime-to)<1.1) {
      if(end===null)end=t;
      const q=sample();total++;
      if(q.painted && q.native && !q.same)stale++;
      if(q.same && q.different && firstMatch===null)firstMatch=t;
      if(firstMatch!==null&&t>firstMatch+120||t>2200)break;
    }
  }while(performance.now()-start<3900);
  v.removeEventListener('play',stay);v.pause();v.removeEventListener('seeking',moved);v.removeEventListener('seeked',stable);
  return {from:ms(at),to:ms(to),actual:ms(v.currentTime),seeks,settled,land:end,firstMatch,stale,total,after:sample()};
}
async function action(m){
  if(m.what==='drag')return drag(m.to);
  if(m.what==='summary')return summary();
  if(m.what==='prepare')return prepare();
  if(m.what==='seek')return jump(m.to,m.fast);
  if(m.what==='play')return play(m.rate,m.seconds);
  if(m.what==='sweep'){
    const v=get();v.pause();v.currentTime=m.a;await wait(80);v.currentTime=m.b;await wait(95);return jump(m.c,true);
  }
  if(m.what==='restore'){
    const v=get();
    if(v){v.pause();if(prior!==undefined)v.playbackRate=prior;}
    if(changedCC && !origCC && ccNode()?.getAttribute('aria-pressed')==='true'){ccNode().click();await wait(350);}
    const out={cleared:!document.querySelector('[data-ft-bilingual]'),speed:!v || prior===undefined || v.playbackRate===prior,cc:!changedCC || ccNode()?.getAttribute('aria-pressed')==='false',r:resources()};
    panel=[];track=[];paired=[];return out;
  }
  return {error:1};
}
chrome.runtime.onMessage.addListener((m,s,reply)=>{
  if (m.op!=='qa' || s.id!==chrome.runtime.id) return;
  action(m).then(reply,()=>reply({error:2}));return true;
});
})();
