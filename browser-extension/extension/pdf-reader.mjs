import {getDocument, GlobalWorkerOptions, PasswordResponses} from './vendor/pdfjs/pdf.min.mjs';
import {paragraphs,segments,batches} from './pdf-layout.mjs';
import {imageRaster,minimumConfidence,rasterSize,recognize} from './ocr.mjs';
import {mountReader} from './image-reader.mjs';

const assets=new URL('./vendor/pdfjs/',import.meta.url);
GlobalWorkerOptions.workerSrc=new URL('pdf.worker.min.mjs',assets).href;

const el=id=>document.getElementById(id);
const C=globalThis.FTCore;
const send=(op,data={})=>chrome.runtime.sendMessage({op,generation:FTToolSession.generation,...data}).catch(()=>({ok:false,error:'off'}));
const say=(text,error=false)=>{el('status').textContent=text;el('status').classList.toggle('error',error);};
const maxBytes=16*1024*1024;
const query=new URL(location.href).searchParams;
const imageMode=query.get('image')==='1'&&!query.has('import');
const canvas=el('raster');
let previewJob=null,ocrJob=null,selection=null,drag=null;
let imageDecode=Promise.resolve();
const messages={
  ...C.accountErrors,
  'too-large':'此入口支持 16 MiB 及以内的 PDF。',
  'invalid':'PDF 无法读取，请确认文件完整且格式正确。',
  'web-unavailable':'无法从当前网页读取 PDF。请在浏览器中保存该文件，再选择本地文件。',
  'web-multiple':'当前网页有多个 PDF。请将所需 PDF 保存后，再选择本地文件。',
  'off':'当前翻译授权已失效，请重新选择文件后再译。',
  'occupied':'当前文件已授权其他翻译设置，请重新选择文件。',
  'limit':'服务已限流。本次停止发送，已译内容保留。',
  'provider-denied':'服务拒绝了请求。本次停止发送，已译内容保留。',
  'provider-http':'服务返回错误。本次停止发送，已译内容保留。',
  'busy':'其他 PDF 正在翻译，请稍后重试本页。'
};
let doc=null,view=null,job=null,seq=0,docRevision=0,unlock=null;

const providerMenu=el('provider'),sourceMenu=el('source'),targetMenu=el('target');
function fillLanguages(menu,options){
  menu.replaceChildren(...options.map(([code,entry])=>new Option(entry.label,code)));
}
function updateTargets(preferred=targetMenu.value){
  const source=sourceMenu.value;
  for(const option of targetMenu.options)option.disabled=option.value===source;
  const fallback=C.defaultTarget(source);
  targetMenu.value=C.supportsPair(providerMenu.value,source,preferred)?preferred:
    C.supportsPair(providerMenu.value,source,fallback)?fallback:
    Array.from(targetMenu.options).find(option=>!option.disabled)?.value||'';
}
function updateLanguageMenus(){
  const provider=providerMenu.value;
  const chosenSource=sourceMenu.value||'en',chosenTarget=targetMenu.value;
  const available=C.languageOptions(provider,'source').filter(([code])=>!imageMode||code==='en');
  if(!imageMode&&C.supportsLanguage(provider,'auto','source')&&!available.some(([code])=>code==='auto'))
    available.unshift(['auto',{label:C.languageLabel('auto')}]);
  const keptTarget=C.supportsLanguage(provider,chosenTarget,'target')?chosenTarget:'';
  const fallback=available.find(([code])=>code==='en'&&code!==keptTarget)||
    available.find(([code])=>code==='auto')||available.find(([code])=>code!==keptTarget)||available[0];
  const source=available.some(([code])=>code===chosenSource)?chosenSource:
    fallback?.[0]||'';
  fillLanguages(sourceMenu,available);
  sourceMenu.value=source;
  fillLanguages(targetMenu,C.languageOptions(provider,'target'));
  updateTargets(keptTarget);
}
updateLanguageMenus();
FTLanguagePicker.attach(sourceMenu);
FTLanguagePicker.attach(targetMenu);
let mode='source';
const workspace=mountReader({imageMode,minimumConfidence,outline,setMode});

function pageTranslation(owner,page,part){
  if(page.results.has(part))return page.results.get(part);
  const text=owner.cache.get(part);
  if(text!==undefined)page.results.set(part,text);
  return text;
}
function updateControls(){
  const source=doc?.source||sourceMenu.value,target=doc?.target||targetMenu.value;
  const eligible=part=>C.matchesSource(part,source);
  const has=part=>pageTranslation(doc,view,part)!==undefined;
  const pendingSelection=!!selection&&!view?.lines;
  const waiting=!pendingSelection&&view?.pieces.some(parts=>parts.some(part=>eligible(part)&&!has(part)));
  el('translate').disabled=!C.supportsPair(providerMenu.value,source,target)||!waiting||!!job||!!ocrJob||!!doc?.failure;
  el('cancel').hidden=!job || job.cancelled;
  providerMenu.disabled=!!doc?.id||!!job;
  sourceMenu.disabled=imageMode||!!doc?.id||!!job;
  targetMenu.disabled=!!doc?.id||!!job;
  el('cancelOcr').hidden=!ocrJob;
  el('prev').disabled=!doc?.pdf||doc.current<=1;
  el('next').disabled=!doc?.pdf||doc.current>=doc.pdf.numPages;
  el('meter').textContent=!doc?.batches?'':imageMode?
    doc.sent.toLocaleString('zh-CN')+' 字符 · '+doc.batches+' 批':
    '字符 '+doc.sent+' · '+doc.batches+' 批';
  const lang=C.languageTag(target);
  const translation=parts=>parts.some(has)&&parts.every(part=>has(part)||!eligible(part))?
    parts.map(part=>pageTranslation(doc,view,part)??part).join(/^(zh|ja)(?:-|$)/i.test(lang)?'':' '):null;
  if(!view)return;
  workspace.render({items:view.lines||view.blocks,translations:view.pieces.map(translation),mode,lang,
    sourceLang:view.lines?'en':source==='auto'?'':C.languageTag(source),ocr:!!view.lines,
    hasNative:!!view.native.length,error:view.error,previewPending:view.previewPending,
    recognizing:!!ocrJob,translating:!!job,
    selected:selection,locked:!!doc.id,waiting});
}
function pageStatus(){
  if(!view)return;
  const label=imageMode?'图像':'第 '+view.number+' 页';
  if(view.lines){
    const low=view.lines.filter(line=>line.confidence<minimumConfidence).length;
    const count=view.lines.length;
    if(imageMode&&count){
      const rows=view.lines.reduce((total,line)=>total+line.boxes.length,0);
      say('识别到 '+rows+' 行，整理为 '+count+' 段'+(low?'，其中 '+low+' 段待核对':'。'));
      return;
    }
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
async function readParagraphs(page,display,signal){
  const reader=page.streamTextContent().getReader();
  const items=[],styles=Object.create(null);
  let chars=0;
  try{
    for(;;){
      const {done,value}=await reader.read();
      // PDF.js 可能已有文字块在发往主线程。翻页直接 cancel 会让这些块写入已关闭的流。
      // 立即释放已收集的内容，丢弃迟到块，不再解析或显示；绘制任务单独取消。
      if(signal.aborted){
        if(done)return [];
        items.length=0;
        continue;
      }
      if(done)return paragraphs(items,page.getViewport({scale:1,rotation:0}),display,styles);
      chars+=value.items.reduce((sum,item)=>sum+(item.str?.length||0),0);
      if(items.length+value.items.length>12000||chars>200000){
        await reader.cancel();
        throw Error('dense');
      }
      Object.assign(styles,value.styles);
      items.push(...value.items);
    }
  }finally{reader.releaseLock();}
}

async function renderPage(page,raster,viewport,signal){
  const task=page.render({canvas:raster,viewport,background:'#fff',annotationMode:0});
  const cancel=()=>task.cancel();
  signal.addEventListener('abort',cancel,{once:true});
  try{await task.promise;}
  finally{signal.removeEventListener('abort',cancel);}
}

async function showPage(number){
  if(!doc?.pdf||!Number.isInteger(number)||number<1||number>doc.pdf.numPages)return;
  if(number===doc.current&&view&&!view.error&&canvas.width){
    el('page').value=number;
    delete el('jump').dataset.editing;
    return;
  }
  cancelTranslation();
  clearPreview(true);
  const owner=doc,controller=new AbortController();
  const {signal}=controller;
  previewJob=controller;
  owner.current=number;
  view=null;
  el('page').value=number;
  delete el('jump').dataset.editing;
  say('正在读取第 '+number+' 页…');
  updateControls();
  const raster=document.createElement('canvas');
  let page,previewPending=true;
  const current=()=>!signal.aborted&&doc===owner&&previewJob===controller;
  function publishText(blocks,error=''){
    if(!current())return;
    const texts=blocks.map(block=>block.text);
    view={number,texts,pieces:texts.map(segments),native:texts,blocks,error,previewPending,results:new Map()};
    pageStatus();
    updateControls();
  }
  try{
    page=await owner.pdf.getPage(number);
    signal.throwIfAborted();
    const base=page.getViewport({scale:1});
    const size=rasterSize(base.width,base.height);
    const viewport=page.getViewport({scale:size.scale});
    raster.width=size.width;
    raster.height=size.height;
    // 两栏各自显示，复杂插图不会阻塞阅读。只在两项都结束后释放同一个 PDF.js 页面。
    const text=readParagraphs(page,viewport,signal).then(
      blocks=>publishText(blocks),
      cause=>publishText([],cause?.message==='dense'?'dense':'page')
    );
    const original=renderPage(page,raster,viewport,signal).then(()=>{
      if(current())showRaster(raster,base.width*96/72);
    }).finally(()=>{
      previewPending=false;
      if(!current()||!view)return;
      view.previewPending=false;
      updateControls();
    });
    await Promise.allSettled([text,original]);
  }catch{
    previewPending=false;
    publishText([],'page');
  }finally{
    page?.cleanup();
    raster.width=raster.height=0;
    if(previewJob===controller)previewJob=null;
  }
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
  const owner={fileGeneration:revision,cache:C.translationCache(),ocrCache:new Map(),sent:0,batches:0};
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
    mode='source';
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
function clearPreview(turning=false){
  previewJob?.abort();
  previewJob=null;
  cancelOcr();
  selection=drag=null;
  workspace.reset(turning);
  el('preview').hidden=true;
  outline('region',null);
  outline('lineBox',null);
  canvas.width=canvas.height=0;
}
function showRaster(raster,pageWidth){
  canvas.width=raster.width;
  canvas.height=raster.height;
  canvas.getContext('2d',{alpha:false}).drawImage(raster,0,0);
  el('preview').hidden=false;
  workspace.ready(pageWidth);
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
      view={number:1,texts:[],pieces:[],native:[],results:new Map()};
      showRaster(raster);
    }finally{raster.width=raster.height=0;}
    document.title=file.name+' · 本地图片识别';
    mode='source';
    ready(file.name);
    say('图片已打开，尚未识别。');
  }catch(error){
    if(controller.signal.aborted||doc!==owner)return;
    const hint={'too-large':'图片超过 16 MiB。','image-size':'图片像素尺寸超过上限。'};
    say(hint[error.message]||'图片无法读取，请选择有效的 PNG 或 JPEG。',true);
  }finally{
    if(previewJob===controller){previewJob=null;updateControls();}
  }
}
function restoreText(){
  cancelTranslation();
  view.lines=null;
  view.texts=view.native;
  view.pieces=view.native.map(segments);
  view.results.clear();
  outline('lineBox',null);
  if(imageMode)say(selection?'已选择识别区域。':'可识别整张图像。');
  else pageStatus();
}
async function recognizeView(){
  if(!view || !doc || el('preview').hidden || ocrJob || job)return;
  const current=view,owner=doc,region=selection,box=region||fullImage();
  const check=await send('account-check');
  if(current!==view||owner!==doc||region!==selection||ocrJob||job||drag)return;
  if(!check.ok){say(messages[check.error]||'暂时无法确认登录状态，请重试。',true);return;}
  const started=performance.now();
  const key=[view.number,box.x,box.y,box.width,box.height].join('/');
  const controller=new AbortController();
  ocrJob=controller;
  outline('lineBox',null);
  say('正在本机识别英语文字…');
  updateControls();
  try{
    const cached=owner.ocrCache.get(key);
    const lines=cached||await recognize(canvas,box,controller.signal,imageMode);
    if(controller.signal.aborted||view!==current||doc!==owner)return;
    owner.ocrCache.delete(key);
    owner.ocrCache.set(key,lines);
    if(owner.ocrCache.size>8)owner.ocrCache.delete(owner.ocrCache.keys().next().value);
    current.lines=lines;
    current.texts=lines.map(line=>line.text);
    current.pieces=lines.map(line=>line.confidence<minimumConfidence?[]:segments(globalThis.FTCore.clean(line.text)));
    current.results.clear();
    pageStatus();
    if(!cached)void send('account-ocr',{generation:check.generation,success:lines.length>0,ms:performance.now()-started});
  }catch(error){
    if(controller.signal.aborted||view!==current)return;
    void send('account-ocr',{generation:check.generation,success:false,ms:performance.now()-started});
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
  // 一页可以有多批。每批独立结算，取消只中断正在发送的那一批。
  running.seq=++seq;
  const result=await send('pdf-translate',{id:owner.id,seq:running.seq,lines,ocr:!!running.page.lines});
  applyMeter(owner,result);
  if(running.cancelled)return null;
  if(result.ok){
    result.out.forEach((text,i)=>{
      if(!text)return;
      // 当前页组装完整译文，跨页仅通过有界缓存复用。
      running.page.results.set(lines[i],text);
      owner.cache.set(lines[i],text);
    });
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
    const result=await send('pdf-begin',{fileGeneration:owner.fileGeneration,provider:running.provider,
      source:running.source,target:running.target});
    if(!result.ok){
      if(!running.cancelled&&doc===owner&&view===page)
        say(result.error==='off'?'未取得翻译授权，可重试本页。':messages[result.error]||'无法开启本页翻译，可以重试。');
      return;
    }
    owner.id=result.id;owner.source=result.source;owner.target=result.target;
  }
  if(!running.cancelled){
    for(const lines of batches(page.pieces.flat(),owner.source,part=>pageTranslation(owner,page,part)!==undefined)){
      if(running.cancelled)break;
      error=await sendBatch(lines,running);
      if(error)break;
      if(!running.cancelled && doc===owner && view===page)updateControls();
    }
  }
  if(C.accountErrors[error]||['off','limit','provider-denied','provider-http','format'].includes(error))owner.failure=error;
  if(doc!==owner||view!==page||running.cancelled)return;
  const missing=page.pieces.some(parts=>parts.some(part=>
    C.matchesSource(part,owner.source)&&pageTranslation(owner,page,part)===undefined));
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
}
el('recognize').addEventListener('click',()=>void recognizeView());
el('cancelOcr').addEventListener('click',()=>{
  cancelOcr();
  say('已取消本机识别。');
  updateControls();
});
el('nativeText').addEventListener('click',()=>{
  selection=null;
  outline('region',null);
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
  if(!view || event.button!==0 || drag || ocrJob || job || !event.isPrimary)return;
  drag={pointer:event.pointerId,start:imagePoint(event),x:event.clientX,y:event.clientY,
    crop:workspace.canCrop(event)};
  canvas.setPointerCapture(event.pointerId);
});
// 屏幕上的点击容差不随缩放变化。确认拖动后，仍按原图像素检查选区大小。
function isImageClick(event){
  return Math.max(Math.abs(event.clientX-drag.x),Math.abs(event.clientY-drag.y))<6;
}
canvas.addEventListener('pointermove',event=>{
  if(drag?.pointer!==event.pointerId||!drag.crop)return;
  outline('region',isImageClick(event)?selection:dragBox(drag.start,imagePoint(event)));
});
canvas.addEventListener('pointerup',event=>{
  if(drag?.pointer!==event.pointerId)return;
  const point=imagePoint(event),box=dragBox(drag.start,point);
  const clicked=isImageClick(event),crop=drag.crop;
  drag=null;
  if(clicked)workspace.locate(point);
  else if(crop&&box.width>=12 && box.height>=12){
    selection=box;
    if(imageMode||view.lines)restoreText();
    if(!imageMode)say('已框选局部，点击「识别选区」提取文字。');
    updateControls();
  }
  outline('region',selection);
});
canvas.addEventListener('lostpointercapture',event=>{
  if(drag?.pointer!==event.pointerId)return;
  drag=null;
  outline('region',selection);
});
window.addEventListener('pagehide',()=>clearPreview());
const idleTitle=imageMode?'图片识别 · Fast Translation':'PDF 双语阅读 · Fast Translation';
const zone=el('dropzone');
const picker=el('file');
const choose=el('chooseFile');
const fileRequest=()=>picker.click();
function idle(){
  document.title=idleTitle;
  el('docName').textContent='';
  el('docName').removeAttribute('title');
  el('startStatus').append(el('status'));
  el('status').classList.remove('error');
}
function ready(name){
  el('docName').textContent=name;
  el('docName').title=name;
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
const pageField=el('page'),jump=el('jump');
function turnPage(delta){
  if(doc?.pdf)void showPage(doc.current+delta);
}
el('prev').addEventListener('click',()=>turnPage(-1));
el('next').addEventListener('click',()=>turnPage(1));
jump.addEventListener('submit',event=>{
  event.preventDefault();
  void showPage(pageField.valueAsNumber);
  pageField.blur();
});
pageField.addEventListener('focus',()=>pageField.select());
pageField.addEventListener('input',()=>{jump.dataset.editing='true';});
jump.addEventListener('focusout',event=>{
  if(jump.contains(event.relatedTarget)||!doc?.pdf)return;
  // 离开输入框时恢复真实页码，避免把尚未跳转的数字误当作当前送译范围。
  pageField.value=doc.current;
  delete jump.dataset.editing;
});
pageField.addEventListener('keydown',event=>{
  if(event.key==='Escape'){
    pageField.value=doc.current;
    delete jump.dataset.editing;
    pageField.blur();
  }
});
document.addEventListener('keydown',event=>{
  if(!doc?.pdf||event.defaultPrevented||event.ctrlKey||event.metaKey||event.altKey||event.shiftKey||
    event.target.closest('input,select,textarea,[role=separator],#imageStage,[contenteditable]')||
    document.querySelector(':popover-open')||!window.getSelection()?.isCollapsed)return;
  if(event.key!=='ArrowLeft'&&event.key!=='ArrowRight')return;
  event.preventDefault();
  turnPage(event.key==='ArrowLeft'?-1:1);
});
providerMenu.addEventListener('change',()=>{updateLanguageMenus();updateControls();});
sourceMenu.addEventListener('change',()=>{updateTargets();updateControls();});
targetMenu.addEventListener('change',updateControls);
function setMode(next){
  mode=next;
  if(mode==='source'&&job&&!job.cancelled){
    cancelTranslation();
    say('已暂停本页翻译。已经发出的请求仍计入字符数。');
  }
  updateControls();
}
el('cancel').addEventListener('click',()=>{
  cancelTranslation();
  say('已取消本页翻译。已经发出的请求仍计入字符数。');
  updateControls();
});
el('translate').addEventListener('click',()=>{
  if(job||ocrJob||!view?.texts.length||!doc||doc.failure||selection&&!view.lines)return;
  const direction=C.pair(doc.source||sourceMenu.value,doc.target||targetMenu.value);
  const provider=providerMenu.value;
  if(!direction||!C.supportsPair(provider,direction.source,direction.target))return;
  if(mode==='source')mode='dual';
  const running={owner:doc,page:view,seq:0,provider,...direction};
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
    if (typeof Uint8Array.fromBase64 === 'function') return Uint8Array.fromBase64(result.data);
    const binary = atob(result.data);
    const bytes = new Uint8Array(binary.length);
    for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i);
    return bytes;
  },'网页 PDF');
}
