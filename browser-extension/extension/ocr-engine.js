'use strict';

importScripts('vendor/ocr/tesseract-core-lstm.js');

async function asset(name){
  const response=await fetch(new URL('vendor/ocr/'+name,location.href),
    {credentials:'omit',redirect:'error'});
  if(!response.ok || !response.body)throw Error('asset');
  return response;
}

function readLines(tsv,weakestWord=false){
  const lines=new Map();
  for(const row of tsv.split('\n')){
    const [level,,block,paragraph,line,,left,top,width,height,score,...tail]=row.split('\t');
    if(level!=='5' || !tail.length)continue;
    const text=tail.join(' ').trim();
    const [x,y,w,h,confidence]=[left,top,width,height,score].map(Number);
    if(!text || ![x,y,w,h,confidence].every(Number.isFinite) || w<1 || h<1)continue;
    const key=[block,paragraph,line].join('/');
    if(!lines.has(key))lines.set(key,{words:[],x,y,right:x+w,bottom:y+h,score:0,min:100});
    const item=lines.get(key);
    item.words.push(text);
    item.x=Math.min(item.x,x);
    item.y=Math.min(item.y,y);
    item.right=Math.max(item.right,x+w);
    item.bottom=Math.max(item.bottom,y+h);
    item.score+=confidence;
    item.min=Math.min(item.min,confidence);
    if(lines.size>160)throw Error('dense');
  }
  return Array.from(lines.values(),({words,x,y,right,bottom,score,min})=>{
    const text=words.join(' ');
    if(text.length>500)throw Error('dense');
    return {text,x,y,width:right-x,height:bottom-y,confidence:Math.round(weakestWord?min:score/words.length)};
  });
}

async function createEngine(){
  const [wasmBinary,model]=await Promise.all([
    asset('tesseract-core-lstm.wasm').then(response=>response.arrayBuffer()),
    asset('eng.traineddata.gz').then(response=>
      new Response(response.body.pipeThrough(new DecompressionStream('gzip'))).arrayBuffer())
  ]);
  const core=await TesseractCore({wasmBinary,print:()=>{},printErr:()=>{},TesseractProgress:()=>{}});
  core.FS.writeFile('/eng.traineddata',new Uint8Array(model));
  const api=new core.TessBaseAPI();
  if(api.Init('/','eng',1)===0)return {core,api};
  core.destroy(api);
  throw Error('recognition');
}

function recognize({core,api},image,visual=false,layout=false){
  core.FS.writeFile('/input',new Uint8Array(image));
  try{
    if(api.SetImageFile(1,0)!==0 || api.Recognize(null)!==0)throw Error('recognition');
    const tsv=api.GetTSVText();
    return layout?FTImageLayout.read(tsv):{lines:readLines(tsv,visual)};
  }finally{
    core.FS.unlink('/input');
    api.Clear();
  }
}

async function recognizeImage(engine,{image,width,height,limit,minimum}){
  importScripts('image-layout.js');
  engine.api.SetPageSegMode(3); // Tesseract 自动版面分析，仅用于用户主动打开的图片。
  let lines=recognize(engine,image,false,true);
  if(!lines.length){
    // 单行、字幕截取和低对比度的小片段有时会被自动分区当作空白。
    engine.api.SetPageSegMode(6);
    lines=recognize(engine,image,false,true);
  }
  const heights=lines.map(line=>line.height).sort((a,b)=>a-b);
  const small=heights[Math.floor(heights.length/3)];
  // 小字再识别一次，仍使用同一个本机引擎、像素预算和超时，预览图与选区坐标不变。
  if(lines.length>=3&&small<16&&limit>=1.25)try{
    const scale=Math.min(limit,28/small);
    const tile=new OffscreenCanvas(Math.floor(width*scale),Math.floor(height*scale));
    const context=tile.getContext('2d',{alpha:false});
    context.imageSmoothingQuality='high';
    const bitmap=await createImageBitmap(new Blob([image],{type:'image/png'}));
    try{context.drawImage(bitmap,0,0,tile.width,tile.height);}
    finally{bitmap.close();}
    const bytes=await (await tile.convertToBlob()).arrayBuffer();
    const detail=recognize(engine,bytes,false,true).map(line=>({...line,
      x:line.x*width/tile.width,y:line.y*height/tile.height,
      width:line.width*width/tile.width,height:line.height*height/tile.height}));
    if(FTImageLayout.preferDetail(lines,detail,minimum))lines=detail;
  }catch{
    // 放大扫描是可选优化。解码、内存或密度限制失败时仍可核对首轮结果。
  }
  return {lines:FTImageLayout.paragraphs(lines,minimum)};
}

let liveEngine,initializing=false;
self.onmessage=async ({data})=>{
  let oneShot;
  try{
    const layout=data?.op==='image-layout'&&data.image instanceof ArrayBuffer;
    if((layout||data instanceof ArrayBuffer) && !liveEngine && !initializing){
      self.onmessage=null;
      oneShot=await createEngine();
      self.postMessage(layout?await recognizeImage(oneShot,data):recognize(oneShot,data));
    }else if(data?.op==='visual-init' && !liveEngine && !initializing){
      initializing=true;
      try{
        liveEngine=await createEngine();
        // 字幕区域只含小块文字。保留语言模型供下一帧复用，逐帧释放图片和识别对象。
        liveEngine.api.SetPageSegMode(6);
        self.postMessage({ok:true});
      }finally{initializing=false;}
    }else if(data?.op==='visual-frame' && liveEngine && data.image instanceof ArrayBuffer &&
      data.image.byteLength>0 && data.image.byteLength<=8*1024*1024){
      self.postMessage(recognize(liveEngine,data.image,true));
    }else self.postMessage({error:'engine'});
  }catch(error){self.postMessage({error:error.message==='dense'?'dense':'engine'});}
  finally{if(oneShot){oneShot.api.End();oneShot.core.destroy(oneShot.api);}}
};
