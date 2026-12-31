import {getDocument, GlobalWorkerOptions, PasswordResponses} from './vendor/pdfjs/pdf.min.mjs';
import {paragraphs,segments,batches} from './pdf-layout.mjs';
import {imageRaster,minimumConfidence,rasterSize,recognize} from './ocr.mjs';

const assets=new URL('./vendor/pdfjs/',import.meta.url);
GlobalWorkerOptions.workerSrc=new URL('pdf.worker.min.mjs',assets).href;

const el=id=>document.getElementById(id);
const send=(op,data={})=>chrome.runtime.sendMessage({op,...data}).catch(()=>({ok:false,error:'off'}));
const say=(text,error=false)=>{el('status').textContent=text;el('status').classList.toggle('error',error);};
const maxBytes=16*1024*1024;
const query=new URL(location.href).searchParams;
const imageMode=query.get('image')==='1'&&!query.has('import');
const canvas=el('raster');
let previewJob=null,ocrJob=null,selection=null,drag=null;
let imageDecode=Promise.resolve();
const messages={
  'too-large':'此入口支持 16 MiB 及以内的 PDF。',
  'invalid':'PDF 无法读取，请确认文件完整且格式正确。',
  'web-unavailable':'无法从当前网页读取 PDF。请在浏览器中保存该文件，再选择本地文件。',
  'web-multiple':'当前网页有多个 PDF。请将所需 PDF 保存后，再选择本地文件。',
  'off':'当前翻译授权已失效，请重新选择文件后再译。',
  'limit':'服务已限流。本次停止发送，已译内容保留。',
  'provider-denied':'服务拒绝了请求。本次停止发送，已译内容保留。',
  'provider-http':'服务返回错误。本次停止发送，已译内容保留。',
  'direct-budget':'本次翻译已达到 24,000 字符上限，已译内容保留。',
  'busy':'其他 PDF 正在翻译，请稍后重试本页。'
};
let doc=null,view=null,job=null,seq=0,pageRevision=0,docRevision=0,unlock=null;

function updateControls(){
  const mode=el('display').value;
  const source=doc?.source||el('source').value;
  const has=part=>doc?.cache.has(part);
  const waiting=view?.pieces.some(parts=>parts.some(part=>globalThis.FTCore.language(part)===source&&!has(part)));
  el('translate').disabled=!waiting||!!job||!!ocrJob||!!doc?.failure;
  el('cancel').hidden=!job || job.cancelled;
  el('provider').disabled=!!doc?.id||!!job;
  el('source').disabled=imageMode||!!doc?.id||!!job;
  updateOcrControls();
  el('prev').disabled=!view||view.number<=1;
  el('next').disabled=!view||view.number>=doc?.pdf?.numPages;
  el('meter').textContent=doc?'发送批次 '+doc.batches+' · 字符 '+doc.sent+' / 24,000':'';
  el('paper').hidden=!view?.texts.length;
  el('paper').replaceChildren();
  if(!view)return;
  const fragment=document.createDocumentFragment();
  view.texts.forEach((text,i)=>{
    const row=document.createElement('section');
    const parts=view.pieces[i];
    const translated=parts.some(has)&&parts.every(part=>has(part)||globalThis.FTCore.language(part)!==source);
    const line=view.lines?.[i];
    if(line){
      const locate=document.createElement('button');
      locate.className='location';
      locate.textContent='定位第 '+(i+1)+' 行'+(line.confidence<minimumConfidence
        ?' · 低置信度（'+line.confidence+'）':'');
      locate.addEventListener('click',()=>{
        outline('lineBox',line);
        el('preview').scrollIntoView({block:'nearest'});
      });
      row.append(locate);
    }
    if(mode!=='target'||!translated){
      const p=document.createElement('p');
      p.className='source';
      p.textContent=text;
      row.append(p);
    }
    if(mode!=='source'&&translated){
      const p=document.createElement('p');
      p.className='target';
      p.lang=source==='en'?'zh-CN':'en';
      p.textContent=parts.map(part=>doc.cache.get(part)||part).join(source==='en'?'':' ');
      row.append(p);
    }
    fragment.append(row);
  });
  el('paper').append(fragment);
}
function pageStatus(){
  if(!view)return;
  const label=imageMode?'图像':'第 '+view.number+' 页';
  if(view.lines){
    const low=view.lines.filter(line=>line.confidence<minimumConfidence).length;
    const count=view.lines.length;
    say(label+' · '+(count?'识别到 '+count+' 行'+(low?'，'+low+' 行低置信度，仅供核对':'')
      :'未识别到英语印刷体文字。'));
  }
  else if(view.error==='dense')say(label+'的文字量超过读取上限，可以跳到其他页。');
  else if(view.error)say(label+'读取失败，可以跳到其他页。');
  else if(!view.texts.length)say(label+'没有可提取的文字。扫描件和图像文字需要 OCR。');
  else say(label+' · '+view.texts.length+' 个段落');
}

function applyMeter(owner,result){
  if(Number.isInteger(result.sent))owner.sent=Math.max(owner.sent,result.sent);
  if(Number.isInteger(result.batches))owner.batches=Math.max(owner.batches,result.batches);
}
function cancelTranslation(){
  if(!job||job.cancelled)return;
  const running=job;
  running.cancelled=true;
  if(running.owner.id){
    void send('pdf-cancel',{id:running.owner.id,seq:running.seq}).then(result=>{
      applyMeter(running.owner,result);
      if(doc===running.owner)updateControls();
    });
  }
}
async function readParagraphs(page){
  const reader=page.streamTextContent().getReader();
  const items=[];
  let chars=0;
  for(;;){
    const {done,value}=await reader.read();
    if(done)return paragraphs(items,page.getViewport({scale:1}));
    chars+=value.items.reduce((sum,item)=>sum+(item.str?.length||0),0);
    if(items.length+value.items.length>12000 || chars>200000){
      await reader.cancel();
      throw Error('dense');
    }
    items.push(...value.items);
  }
}
async function showPage(number){
  if(!doc?.pdf||!Number.isInteger(number)||number<1||number>doc.pdf.numPages)return;
  cancelTranslation();
  clearPreview();
  const owner=doc, revision=++pageRevision;
  view=null;
  el('page').value=number;
  say('正在读取第 '+number+' 页…');
  updateControls();
  let texts=[],error='';
  try{
    const page=await owner.pdf.getPage(number);
    try{
      texts=await readParagraphs(page);
    }finally{page.cleanup();}
  }catch(e){error=e.message==='dense'?'dense':'page';}
  if(doc!==owner||revision!==pageRevision)return;
  view={number,texts,pieces:texts.map(segments),native:texts,error};
  pageStatus();
  updateControls();
}
async function replaceDocument(status){
  const revision=++docRevision;
  const prior=doc;
  const pending=job?.done;
  cancelTranslation();
  clearPreview();
  doc=null;view=null;unlock=null;
  el('passwordForm').hidden=true;
  el('password').value='';
  el('controls').hidden=true;
  idle();
  updateControls();
  say(status);
  if(prior?.task)void prior.task.destroy().catch(()=>{});
  await pending;
  if(prior?.id)await send('pdf-close',{id:prior.id});
  if(revision!==docRevision)return null;
  const owner={cache:new Map(),ocrCache:new Map(),sent:0,batches:0};
  doc=owner;
  return owner;
}
async function openDocument(read,name){
  const owner=await replaceDocument('正在打开 PDF…');
  if(!owner || doc!==owner)return;
  try{
    const data=await read();
    if(doc!==owner)return;
    if(data.length>maxBytes)throw Error('too-large');
    const task=getDocument({data,cMapUrl:new URL('cmaps/',assets).href,cMapPacked:true,
      standardFontDataUrl:new URL('standard_fonts/',assets).href,useWorkerFetch:true,
      useSystemFonts:true,useWasm:false,isEvalSupported:false,enableXfa:false,maxImageSize:16_000_000,
      canvasMaxAreaInBytes:48_000_000});
    owner.task=task;
    task.onPassword=(callback,reason)=>{
      if(doc!==owner)return;
      unlock=callback;
      el('passwordForm').hidden=false;
      el('passwordLabel').textContent=reason===PasswordResponses.INCORRECT_PASSWORD?'密码有误，请重试':'输入 PDF 密码';
      say('密码仅在本机用于打开 PDF。');
      el('password').focus();
    };
    owner.pdf=await task.promise;
    if(doc!==owner)return;
    unlock=null;
    el('passwordForm').hidden=true;
    document.title=name+' · PDF 双语阅读';
    el('page').max=owner.pdf.numPages;
    el('total').textContent='/ '+owner.pdf.numPages;
    el('display').value='source';
    ready(name);
    await showPage(1);
  }catch(e){
    if(doc!==owner)return;
    unlock=null;
    el('passwordForm').hidden=true;
    if(owner.task)void owner.task.destroy().catch(()=>{});
    say(messages[e.message]||messages.invalid,true);
  }
}
function fullImage(){
  return {x:0,y:0,width:canvas.width,height:canvas.height};
}
function updateOcrControls(){
  const ready=!el('preview').hidden;
  el('previewPage').hidden=imageMode||ready;
  el('previewPage').disabled=!!previewJob||!!job;
  el('recognize').hidden=!ready;
  el('recognize').disabled=!!ocrJob||!!job;
  el('recognize').textContent=selection?'识别选区':'识别整张图像';
  el('cancelOcr').hidden=!ocrJob;
  el('whole').hidden=!selection;
  el('whole').disabled=!!ocrJob;
  el('nativeText').hidden=imageMode||!view?.lines;
  el('nativeText').disabled=!!ocrJob;
  el('regionNote').hidden=!ready;
}
function outline(id,box){
  const marker=el(id);
  marker.hidden=!box;
  if(!box)return;
  const pct=(value,dimension)=>100*value/dimension+'%';
  marker.style.left=pct(box.x,canvas.width);
  marker.style.top=pct(box.y,canvas.height);
  marker.style.width=pct(box.width,canvas.width);
  marker.style.height=pct(box.height,canvas.height);
}
function imagePoint(event){
  const rect=canvas.getBoundingClientRect();
  return {
    x:Math.round(Math.min(1,Math.max(0,(event.clientX-rect.left)/rect.width))*canvas.width),
    y:Math.round(Math.min(1,Math.max(0,(event.clientY-rect.top)/rect.height))*canvas.height)
  };
}
function dragBox(from,to){
  return {x:Math.min(from.x,to.x),y:Math.min(from.y,to.y),
    width:Math.abs(from.x-to.x),height:Math.abs(from.y-to.y)};
}
function cancelOcr(){
  ocrJob?.abort();
  ocrJob=null;
}
function clearPreview(){
  previewJob?.abort();
  previewJob=null;
  cancelOcr();
  selection=drag=null;
  el('preview').hidden=true;
  outline('region',null);
  outline('lineBox',null);
  canvas.width=canvas.height=0;
}
function showRaster(raster){
  canvas.width=raster.width;
  canvas.height=raster.height;
  canvas.getContext('2d',{alpha:false}).drawImage(raster,0,0);
  el('preview').hidden=false;
}
async function openImage(file){
  const owner=await replaceDocument('正在打开图片…');
  if(!owner || doc!==owner)return;
  const controller=new AbortController();
  previewJob=controller;
  try{
    const decoding=imageDecode.then(()=>imageRaster(file,controller.signal));
    // 解码不能中断，换图时让失效的解码先释放 Bitmap，再开始下一张。
    imageDecode=decoding.then(()=>{},()=>{});
    const raster=await decoding;
    try{
      if(controller.signal.aborted||doc!==owner)return;
      view={number:1,texts:[],pieces:[],native:[]};
      showRaster(raster);
    }finally{raster.width=raster.height=0;}
    document.title=file.name+' · 本地图片识别';
    el('display').value='source';
    ready(file.name);
    say('图片已打开。可识别整张图像或先拖动选区。');
  }catch(error){
    if(controller.signal.aborted||doc!==owner)return;
    const hint={'too-large':'图片超过 16 MiB。','image-size':'图片像素尺寸超过上限。'};
    say(hint[error.message]||'图片无法读取，请选择有效的 PNG 或 JPEG。',true);
  }finally{
    if(previewJob===controller){previewJob=null;updateControls();}
  }
}
async function previewPage(){
  if(!view || !doc?.pdf || previewJob)return;
  const current=view;
  const controller=new AbortController();
  previewJob=controller;
  updateOcrControls();
  const raster=document.createElement('canvas');
  let page;
  try{
    page=await doc.pdf.getPage(current.number);
    controller.signal.throwIfAborted();
    const base=page.getViewport({scale:1});
    const size=rasterSize(base.width,base.height);
    const viewport=page.getViewport({scale:size.scale});
    raster.width=size.width;
    raster.height=size.height;
    const task=page.render({canvas:raster,viewport,background:'#fff',annotationMode:0});
    controller.signal.addEventListener('abort',()=>task.cancel(),{once:true});
    await task.promise;
    if(controller.signal.aborted||view!==current)return;
    showRaster(raster);
    say('第 '+current.number+' 页图像已就绪。可识别整页或先拖动选区。');
  }catch{
    if(!controller.signal.aborted&&view===current)say('本页图像无法预览，可以跳到其他页。');
  }finally{
    page?.cleanup();
    raster.width=raster.height=0;
    if(previewJob===controller){previewJob=null;updateOcrControls();}
  }
}
function restoreText(){
  cancelTranslation();
  view.lines=null;
  view.texts=view.native;
  view.pieces=view.native.map(segments);
  outline('lineBox',null);
  if(imageMode)say(selection?'已选择识别区域。':'可识别整张图像。');
  else pageStatus();
}
async function recognizeView(){
  if(!view || !doc || el('preview').hidden || ocrJob || job)return;
  const current=view,owner=doc,box=selection||fullImage();
  const key=[view.number,box.x,box.y,box.width,box.height].join('/');
  const controller=new AbortController();
  ocrJob=controller;
  outline('lineBox',null);
  say('正在本机识别英语文字…');
  updateControls();
  try{
    const cached=owner.ocrCache.get(key);
    const lines=cached||await recognize(canvas,box,controller.signal);
    if(controller.signal.aborted||view!==current||doc!==owner)return;
    owner.ocrCache.delete(key);
    owner.ocrCache.set(key,lines);
    if(owner.ocrCache.size>8)owner.ocrCache.delete(owner.ocrCache.keys().next().value);
    current.lines=lines;
    current.texts=lines.map(line=>line.text);
    current.pieces=lines.map(line=>line.confidence<minimumConfidence?[]:segments(globalThis.FTCore.clean(line.text)));
    pageStatus();
  }catch(error){
    if(controller.signal.aborted||view!==current)return;
    const hint={'busy':'另一个 FT 标签页正在识别，请稍后重试。',
      'dense':'识别行过多或过长，请缩小选区。'};
    say(hint[error.message]||(error.name==='TimeoutError'?'识别超时，请缩小选区。'
      :'本机 OCR 无法完成，可重试或选择其他图像。'));
  }finally{
    if(ocrJob===controller){ocrJob=null;updateControls();}
  }
}

async function sendBatch(lines,running){
  const owner=running.owner;
  const result=await send('pdf-translate',{id:owner.id,seq:running.seq,lines});
  applyMeter(owner,result);
  if(running.cancelled)return null;
  if(result.ok){
    result.out.forEach((text,i)=>{if(text)owner.cache.set(lines[i],text);});
    return null;
  }
  // 无法定位的格式错误仅拆一层，用逐项重试隔离坏段。服务拒绝和限流立即停发。
  if(result.error==='format'&&lines.length>1){
    for(const line of lines){
      if(running.cancelled)break;
      const error=await sendBatch([line],running);
      if(error)return error;
    }
    return null;
  }
  return result.error==='format'?null:result.error;
}
async function translatePage(running){
  const {owner,page}=running;
  let error=null;
  if(!owner.id){
    const result=await send('pdf-begin',{provider:running.provider,source:running.source});
    if(result.ok){owner.id=result.id;owner.source=running.source;}
    else error=result.error;
  }
  if(!error&&!running.cancelled){
    for(const lines of batches(page.pieces.flat(),owner.source,part=>owner.cache.has(part))){
      if(running.cancelled)break;
      error=await sendBatch(lines,running);
      if(error)break;
      if(!running.cancelled && doc===owner && view===page)updateControls();
    }
  }
  if(['off','limit','provider-denied','provider-http','direct-budget'].includes(error))owner.failure=error;
  if(doc!==owner||view!==page||running.cancelled)return;
  const missing=page.pieces.some(parts=>parts.some(part=>
    globalThis.FTCore.language(part)===owner.source&&!owner.cache.has(part)));
  if(error)say(messages[error]||'本页翻译中断，未完成的段落保留原文，可以重试。');
  else if(missing)say('部分段落未得到译文，保留原文，可以重试。');
  else say(imageMode?'识别结果翻译完成。':'本页翻译完成。');
}
if(imageMode){
  el('heading').textContent='拖入或粘贴图片';
  el('pickLabel').textContent='选择图片';
  el('formatNote').textContent='支持 PNG 和 JPEG，最大 16 MiB，可识别英语印刷体';
  el('file').accept='image/png,image/jpeg';
  el('navigation').hidden=true;
  el('translate').textContent='翻译识别结果';
  el('translationNote').textContent='点击「翻译识别结果」才会把待译文字发送给所选服务。';
  el('regionNote').textContent='可拖动选择识别区域，或直接识别整张图像。';
}
el('previewPage').addEventListener('click',()=>void previewPage());
el('recognize').addEventListener('click',()=>void recognizeView());
el('cancelOcr').addEventListener('click',()=>{
  cancelOcr();
  say('已取消本机识别。');
  updateControls();
});
el('nativeText').addEventListener('click',()=>{
  restoreText();
  updateControls();
});
el('whole').addEventListener('click',()=>{
  selection=null;
  outline('region',null);
  restoreText();
  updateControls();
});
canvas.addEventListener('pointerdown',event=>{
  if(event.button!==0 || drag || ocrJob || job)return;
  drag={pointer:event.pointerId,start:imagePoint(event)};
  canvas.setPointerCapture(event.pointerId);
});
canvas.addEventListener('pointermove',event=>{
  if(drag?.pointer!==event.pointerId)return;
  outline('region',dragBox(drag.start,imagePoint(event)));
});
canvas.addEventListener('pointerup',event=>{
  if(drag?.pointer!==event.pointerId)return;
  const box=dragBox(drag.start,imagePoint(event));
  drag=null;
  if(box.width>=12 && box.height>=12){
    selection=box;
    restoreText();
    updateControls();
  }
  outline('region',selection);
});
canvas.addEventListener('lostpointercapture',()=>{
  if(!drag)return;
  drag=null;
  outline('region',selection);
});
window.addEventListener('pagehide',clearPreview);
const idleTitle=imageMode?'图片识别 · Fast Translation':'PDF 双语阅读 · Fast Translation';
const zone=el('dropzone');
const picker=el('file');
const choose=el('chooseFile');
const fileRequest=()=>picker.click();
function idle(){
  document.title=idleTitle;
  el('docName').textContent='';
  el('startStatus').append(el('status'));
  el('status').classList.remove('error');
}
function ready(name){
  el('docName').textContent=name;
  el('meter').before(el('status'));
  el('controls').hidden=false;
  window.scrollTo(0,0);
}
async function closeFile(){
  const owner=await replaceDocument('');
  if(!owner||doc!==owner)return;
  doc=null;
  choose.focus();
}
function acceptFile(file){
  if(!file)return;
  if(imageMode){void openImage(file);return;}
  void openDocument(async()=>{
    if(file.size>maxBytes)throw Error('too-large');
    return new Uint8Array(await file.arrayBuffer());
  },file.name);
}
idle();
el(imageMode?'imageTab':'pdfTab').setAttribute('aria-current','page');
choose.disabled=false;
choose.onclick=el('changeFile').onclick=fileRequest;
el('cancelUnlock').onclick=el('closeFile').onclick=closeFile;
picker.addEventListener('change',()=>{
  const file=picker.files[0];
  picker.value='';
  acceptFile(file);
});
// 只处理用户在选文件界面主动拖来的单个文件，避免覆盖正在阅读的文档。
function canImport(){
  return el('controls').hidden&&el('passwordForm').hidden;
}
function fileDrag(e){
  if(!e.dataTransfer.types.includes('Files'))return;
  e.preventDefault();
  const over=canImport()&&zone.contains(e.target);
  e.dataTransfer.dropEffect=over?'copy':'none';
  zone.classList.toggle('is-over',over);
}
document.addEventListener('dragover',fileDrag);
document.addEventListener('dragleave',e=>{
  if(!zone.contains(e.relatedTarget))zone.classList.remove('is-over');
});
document.addEventListener('drop',e=>{
  e.preventDefault();
  zone.classList.remove('is-over');
  if(!canImport()||!zone.contains(e.target))return;
  if(e.dataTransfer.files.length!==1){say('请每次拖入一个文件。',true);return;}
  acceptFile(e.dataTransfer.files[0]);
});
if(imageMode)document.addEventListener('paste',e=>{
  if(!canImport()||!e.clipboardData?.files.length)return;
  e.preventDefault();
  if(e.clipboardData.files.length!==1){say('请每次粘贴一张图片。',true);return;}
  acceptFile(e.clipboardData.files[0]);
});
el('passwordForm').addEventListener('submit',event=>{
  event.preventDefault();
  const value=el('password').value;
  el('password').value='';
  const callback=unlock;unlock=null;
  callback?.(value);
});
el('prev').addEventListener('click',()=>void showPage(view.number-1));
el('next').addEventListener('click',()=>void showPage(view.number+1));
el('jump').addEventListener('submit',event=>{
  event.preventDefault();
  void showPage(el('page').valueAsNumber);
});
el('source').addEventListener('change',updateControls);
el('display').addEventListener('change',()=>{
  if(el('display').value==='source'&&job&&!job.cancelled){
    cancelTranslation();
    say('已暂停本页翻译。已经发出的请求仍计入字符数。');
  }
  updateControls();
});
el('cancel').addEventListener('click',()=>{
  cancelTranslation();
  say('已取消本页翻译。已经发出的请求仍计入字符数。');
  updateControls();
});
el('translate').addEventListener('click',()=>{
  if(job||!view?.texts.length||!doc||doc.failure)return;
  if(el('display').value==='source')el('display').value='dual';
  const running={owner:doc,page:view,seq:++seq,provider:el('provider').value,source:el('source').value};
  job=running;
  say(imageMode?'正在翻译识别结果…':'正在翻译第 '+view.number+' 页…');
  updateControls();
  running.done=translatePage(running).catch(()=>{
    if(!running.cancelled && doc===running.owner && view===running.page)
      say('本页翻译中断，未完成的段落保留原文，可以重试。');
  }).finally(()=>{
    if(job===running)job=null;
    updateControls();
  });
});
if(query.has('import')){
  void openDocument(async()=>{
    const result=await send('pdf-read-web');
    history.replaceState(null,'',location.pathname);
    if(!result.ok)throw Error(result.error);
    return Uint8Array.fromBase64(result.data);
  },'网页 PDF');
}
