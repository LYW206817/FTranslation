'use strict';

const visualWorkerUrl=chrome.runtime.getURL('worker.js');
const visualTimeout=5200;
let current=null;

function stop(session,notify=false){
  if(current!==session)return;
  current=null;
  clearTimeout(session.timer);
  session.cancelFrame?.();
  session.pending?.({error:'off'});
  void session.reader?.cancel().catch(()=>{});
  session.ocr?.terminate();
  session.stream?.getTracks().forEach(track=>track.stop());
  session.cue=null;
  if(notify)void chrome.runtime.sendMessage({op:'visual-offscreen-ended',token:session.token}).catch(()=>{});
}

function heartbeat(session){
  clearTimeout(session.timer);
  session.timer=setTimeout(()=>stop(session,true),visualTimeout);
}

function recognize(session,message,timeout,transfer=[]){
  return new Promise(resolve=>{
    const timer=setTimeout(()=>stop(session,true),timeout);
    session.pending=result=>{
      clearTimeout(timer);
      session.pending=null;
      resolve(result);
    };
    try{session.ocr.postMessage(message,transfer);}
    catch{stop(session,true);}
  });
}

async function start({token,streamId}){
  if(current||typeof token!=='string'||typeof streamId!=='string')return {ok:false};
  const session=current={token,stream:null,reader:null,ocr:null,processing:false,sequence:-1,cue:null,lastFrame:-Infinity};
  heartbeat(session);
  try{
    const stream=await navigator.mediaDevices.getUserMedia({audio:false,video:{
      // 不同的最小、最大宽高比允许 Chrome 保留标签页本身的宽高比，避免固定分辨率带来黑边。
      mandatory:{chromeMediaSource:'tab',chromeMediaSourceId:streamId,
        minWidth:64,minHeight:64,maxWidth:1920,maxHeight:1440,minFrameRate:4,maxFrameRate:8}
    }});
    if(current!==session||stream.getAudioTracks().length||stream.getVideoTracks().length!==1){
      stream.getTracks().forEach(track=>track.stop());
      stop(session,true);
      return {ok:false};
    }
    session.stream=stream;
    const [track]=stream.getVideoTracks();
    track.addEventListener('ended',()=>stop(session,true),{once:true});
    session.reader=new MediaStreamTrackProcessor({track,maxBufferSize:1}).readable.getReader();
    void readFrames(session);
    session.ocr=new Worker('ocr-engine.js');
    session.ocr.onmessage=e=>session.pending?.(e.data);
    session.ocr.onerror=()=>stop(session,true);
    session.initialized=recognize(session,{op:'visual-init'},7500);
    heartbeat(session);
    return {ok:true};
  }catch{
    stop(session,true);
    return {ok:false};
  }
}

async function readFrames(session){
  const {reader}=session;
  try{
    for(;;){
      const {value,done}=await reader.read();
      if(done)break;
      if(current!==session||!session.acceptFrame?.(value))value.close();
    }
  }catch{}finally{
    reader.releaseLock();
    session.reader=null;
    stop(session,true);
  }
}

async function pixels(frame,crop,aspect){
  const vw=frame.displayWidth,vh=frame.displayHeight;
  if(!vw||!vh||Math.abs(vw/vh/aspect-1)>.06)return null;
  const x=Math.max(0,Math.floor(crop.x*vw)),y=Math.max(0,Math.floor(crop.y*vh));
  const w=Math.min(vw-x,Math.round(crop.width*vw)),h=Math.min(vh-y,Math.round(crop.height*vh));
  if(w<50||h<24)return null;
  const scale=Math.min(2,880/w,360/h);
  const canvas=new OffscreenCanvas(Math.round(w*scale),Math.round(h*scale));
  try{
    const ctx=canvas.getContext('2d',{alpha:false});
    ctx.drawImage(frame,x,y,w,h,0,0,canvas.width,canvas.height);
    // The crop is transferred to the local OCR worker in memory. The full frame is never encoded.
    return await (await canvas.convertToBlob({type:'image/png'})).arrayBuffer();
  }finally{canvas.width=1;canvas.height=1;}
}

function nextCapturedFrame(session,after){
  return new Promise(resolve=>{
    function done(frame){
      clearTimeout(timer);
      session.acceptFrame=null;
      session.cancelFrame=null;
      resolve(frame);
    }
    const timer=setTimeout(()=>done(null),700);
    session.cancelFrame=()=>done(null);
    session.acceptFrame=frame=>{
      if(performance.now()<after||frame.timestamp<=session.lastFrame)return false;
      session.lastFrame=frame.timestamp;
      done(frame);
      return true;
    };
  });
}

async function sample(session,{seq,text,crop,aspect}){
  if(session.processing||seq<session.sequence)return {ok:true,confirmed:false};
  if(seq===session.sequence && text!==session.text)return {ok:true,confirmed:false};
  const changed=seq!==session.sequence||!session.crop||Object.keys(crop).some(key=>Math.abs(crop[key]-session.crop[key])>.008);
  if(changed){
    session.sequence=seq;
    session.text=text;
    session.crop=crop;
    session.cue=FTVisualCue.create(text);
  }
  if(!session.cue)return {ok:true,confirmed:false};
  session.processing=true;
  try{
    if(!(await session.initialized)?.ok||current!==session){stop(session,true);return {ok:false};}
    // 不复用上一帧验证跳播后的新句。离屏页无需渲染视频，只等捕获轨道送来下一帧。
    const frame=await nextCapturedFrame(session,performance.now()+(changed?75:0));
    if(!frame)return {ok:true,confirmed:false};
    const sampledAt=performance.now();
    let image;
    try{
      if(current!==session)return {ok:false};
      image=await pixels(frame,crop,aspect);
    }finally{frame.close();}
    if(current!==session)return {ok:false};
    if(!image)return {ok:true,confirmed:false};
    const result=await recognize(session,{op:'visual-frame',image},2600,[image]);
    if(current!==session)return {ok:false};
    return {ok:true,confirmed:FTVisualCue.observe(session.cue,result?.lines||[],sampledAt)===true};
  }catch{
    stop(session,true);
    return {ok:false};
  }finally{session.processing=false;}
}

chrome.runtime.onMessage.addListener((m,s,reply)=>{
  if(m?.target!=='ft-visual-offscreen'||s.id!==chrome.runtime.id||s.url!==visualWorkerUrl||s.tab)return;
  if(m.op==='start'){
    start(m).then(reply,()=>reply({ok:false}));
    return true;
  }
  const session=current;
  if(!session||session.token!==m.token){reply({ok:false});return;}
  if(m.op==='stop'){stop(session);reply({ok:true});return;}
  heartbeat(session);
  if(m.op==='heartbeat'){reply({ok:true});return;}
  if(m.op==='sample'){
    sample(session,m).then(reply,()=>reply({ok:false}));
    return true;
  }
});
