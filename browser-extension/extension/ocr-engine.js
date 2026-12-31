'use strict';

importScripts('vendor/ocr/tesseract-core-lstm.js');

async function asset(name){
  const response=await fetch(new URL('vendor/ocr/'+name,location.href),
    {credentials:'omit',redirect:'error'});
  if(!response.ok || !response.body)throw Error('asset');
  return response;
}

function readLines(tsv){
  const lines=new Map();
  for(const row of tsv.split('\n')){
    const [level,,block,paragraph,line,,left,top,width,height,score,...tail]=row.split('\t');
    if(level!=='5' || !tail.length)continue;
    const text=tail.join(' ').trim();
    const [x,y,w,h,confidence]=[left,top,width,height,score].map(Number);
    if(!text || ![x,y,w,h,confidence].every(Number.isFinite) || w<1 || h<1)continue;
    const key=[block,paragraph,line].join('/');
    if(!lines.has(key))lines.set(key,{words:[],x,y,right:x+w,bottom:y+h,score:0});
    const item=lines.get(key);
    item.words.push(text);
    item.x=Math.min(item.x,x);
    item.y=Math.min(item.y,y);
    item.right=Math.max(item.right,x+w);
    item.bottom=Math.max(item.bottom,y+h);
    item.score+=confidence;
    if(lines.size>160)throw Error('dense');
  }
  return Array.from(lines.values(),({words,x,y,right,bottom,score})=>{
    const text=words.join(' ');
    if(text.length>500)throw Error('dense');
    return {text,x,y,width:right-x,height:bottom-y,confidence:Math.round(score/words.length)};
  });
}

// 每次任务使用一个专用 Worker。结束或取消后释放 WASM 堆和虚拟文件系统。
self.onmessage=async ({data})=>{
  self.onmessage=null;
  let api;
  try{
    const [wasmBinary,model]=await Promise.all([
      asset('tesseract-core-lstm.wasm').then(response=>response.arrayBuffer()),
      asset('eng.traineddata.gz').then(response=>
        new Response(response.body.pipeThrough(new DecompressionStream('gzip'))).arrayBuffer())
    ]);
    const core=await TesseractCore({wasmBinary,print:()=>{},printErr:()=>{},TesseractProgress:()=>{}});
    core.FS.writeFile('/eng.traineddata',new Uint8Array(model));
    core.FS.writeFile('/input',new Uint8Array(data));
    api=new core.TessBaseAPI();
    if(api.Init('/','eng',1)!==0 || api.SetImageFile(1,0)!==0 || api.Recognize(null)!==0)
      throw Error('recognition');
    self.postMessage({lines:readLines(api.GetTSVText())});
  }catch(error){
    self.postMessage({error:error.message==='dense'?'dense':'engine'});
  }finally{
    if(api){api.End();api.delete();}
  }
};
