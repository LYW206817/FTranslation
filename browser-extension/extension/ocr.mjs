const maxPixels=3_000_000;
const maxSide=2400;
const inputPixels=16_000_000;
const imageBytes=16*1024*1024;
export const minimumConfidence=65;

export function rasterSize(width,height){
  if(!Number.isFinite(width*height) || width<1 || height<1)throw Error('image');
  const scale=Math.min(3,maxSide/Math.max(width,height),Math.sqrt(maxPixels/(width*height)));
  return {scale,width:Math.max(1,Math.floor(width*scale)),height:Math.max(1,Math.floor(height*scale))};
}

function imageHeader(bytes){
  const view=new DataView(bytes);
  if(view.byteLength<24)throw Error('image');
  if(view.getUint32(0)===0x89504e47 && view.getUint32(4)===0x0d0a1a0a &&
      view.getUint32(8)===13 && view.getUint32(12)===0x49484452){
    return ['image/png',view.getUint32(16),view.getUint32(20)];
  }
  if(view.getUint16(0)!==0xffd8)throw Error('image');
  // 先检查 JPEG 帧尺寸，再交给浏览器解码，避免按异常像素尺寸分配画布。
  for(let offset=2;offset+4<=view.byteLength;){
    if(view.getUint8(offset++)!==0xff)break;
    while(offset<view.byteLength && view.getUint8(offset)===0xff)offset++;
    if(offset+3>view.byteLength)break;
    const marker=view.getUint8(offset++);
    if(marker===0xda || marker===0xd9)break;
    const length=view.getUint16(offset);
    if(length<2 || offset+length>view.byteLength)break;
    if([0xc0,0xc1,0xc2].includes(marker) && length>=8)
      return ['image/jpeg',view.getUint16(offset+5),view.getUint16(offset+3)];
    offset+=length;
  }
  throw Error('image');
}

export async function imageRaster(file,signal){
  signal.throwIfAborted();
  if(file.size>imageBytes)throw Error('too-large');
  const bytes=await file.arrayBuffer();
  signal.throwIfAborted();
  const [type,width,height]=imageHeader(bytes);
  if(width<1 || height<1 || width*height>inputPixels || Math.max(width,height)>8192)
    throw Error('image-size');
  const image=await createImageBitmap(new Blob([bytes],{type}));
  try{
    signal.throwIfAborted();
    const size=rasterSize(image.width,image.height);
    const canvas=document.createElement('canvas');
    canvas.width=Math.min(size.width,image.width);
    canvas.height=Math.min(size.height,image.height);
    const context=canvas.getContext('2d',{alpha:false});
    context.fillStyle='#fff';
    context.fillRect(0,0,canvas.width,canvas.height);
    context.drawImage(image,0,0,canvas.width,canvas.height);
    return canvas;
  }finally{image.close();}
}

async function rasterBytes(source,box){
  const tile=document.createElement('canvas');
  tile.width=box.width;
  tile.height=box.height;
  try{
    tile.getContext('2d',{alpha:false}).drawImage(source,box.x,box.y,box.width,box.height,
      0,0,tile.width,tile.height);
    const png=await new Promise(resolve=>tile.toBlob(resolve,'image/png'));
    if(!png)throw Error('image');
    return await png.arrayBuffer();
  }finally{tile.width=tile.height=0;}
}

async function runWorker(bytes,signal,area){
  signal.throwIfAborted();
  const worker=new Worker(new URL('ocr-engine.js',import.meta.url));
  let onAbort;
  try{
    return await new Promise((resolve,reject)=>{
      onAbort=()=>reject(signal.reason);
      signal.addEventListener('abort',onAbort,{once:true});
      worker.onmessage=({data})=>data.error?reject(Error(data.error)):resolve(data.lines);
      worker.onerror=event=>{event.preventDefault();reject(Error('engine'));};
      worker.onmessageerror=()=>reject(Error('engine'));
      worker.postMessage(area?{op:'image-layout',image:bytes,width:area.width,height:area.height,
        limit:rasterSize(area.width,area.height).scale,minimum:minimumConfidence}:bytes,[bytes]);
    });
  }finally{
    signal.removeEventListener('abort',onAbort);
    worker.terminate();
  }
}

export function recognize(source,box,signal,imageMode=false){
  return navigator.locks.request('ft-local-ocr',{ifAvailable:true},async lock=>{
    if(!lock)throw Error('busy');
    signal.throwIfAborted();
    const bytes=await rasterBytes(source,box);
    const lines=await runWorker(bytes,AbortSignal.any([signal,AbortSignal.timeout(20_000)]),imageMode?box:null);
    // 段落和每个行框都从裁剪区域坐标换算到预览像素。缩放仅影响显示。
    const offset=line=>({...line,x:line.x+box.x,y:line.y+box.y});
    return lines.map(line=>line.boxes?{...offset(line),boxes:line.boxes.map(offset)}:offset(line));
  });
}
