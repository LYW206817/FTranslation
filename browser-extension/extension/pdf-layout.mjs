const {clean,matchesSource}=globalThis.FTCore;

function append(text,tail){
  if(!text || !tail)return text+tail;
  const east=/[\p{Script=Han}\p{Script=Hiragana}\p{Script=Katakana}]/u;
  return text+(east.test(text.at(-1))&&east.test(tail[0])?'':' ')+tail;
}

function bounds(boxes){
  if(!boxes.length)return null;
  const x=Math.min(...boxes.map(box=>box.x)),y=Math.min(...boxes.map(box=>box.y));
  return {x,y,width:Math.max(...boxes.map(box=>box.x+box.width))-x,
    height:Math.max(...boxes.map(box=>box.y+box.height))-y};
}

// PDF 的文本坐标是字形基线。直接用绘制本页的 viewport 处理旋转、裁剪偏移和缩放。
function itemBox(item,style,viewport){
  const [a,b,c,d,x,y]=item.transform;
  const along=Math.hypot(a,b),up=Math.hypot(c,d);
  if(!along||!up||!item.width||style?.vertical)return null;
  const dx=a/along*item.width,dy=b/along*item.width;
  const top=style?.ascent>0&&style.ascent<1.5?style.ascent:.84;
  const bottom=style?.descent<0&&style.descent>-.6?style.descent:-.18;
  const points=[];
  for(const offset of [top,bottom]){
    const left=x+c*offset,base=y+d*offset;
    points.push(viewport.convertToViewportPoint(left,base),viewport.convertToViewportPoint(left+dx,base+dy));
  }
  const xs=points.map(p=>p[0]),ys=points.map(p=>p[1]);
  const left=Math.max(0,Math.min(...xs)),upper=Math.max(0,Math.min(...ys));
  const width=Math.min(Math.floor(viewport.width),Math.max(...xs))-left;
  const height=Math.min(Math.floor(viewport.height),Math.max(...ys))-upper;
  return width>0&&height>0?{x:left,y:upper,width,height}:null;
}

// 按原文字流组段，同时保留每行的位置。重复的内容可以共用译文，但定位仍区分各自的行框。
export function paragraphs(items,viewport,display,styles){
  const lines=[];
  let line=null;
  for(const item of items){
    if(typeof item.str!=='string'||!item.transform)continue;
    const text=clean(item.str);
    if(text){
      const [x,y]=viewport.convertToViewportPoint(item.transform[4],item.transform[5]);
      const size=Math.max(4,item.height||Math.hypot(item.transform[0],item.transform[1]));
      const tolerance=Math.min(size,line?.size||size)*.38;
      if(!line||Math.abs(y-line.y)>tolerance||x-line.end>size*2.5){
        line={x,y,size,end:x,text:'',space:false,boxes:[]};
        lines.push(line);
      }
      const spaced=x-line.end>size*.18||line.space||/^\s/u.test(item.str);
      line.text=spaced?append(line.text,text):line.text+text;
      line.end=x+Math.abs(item.width);
      line.space=/\s$/u.test(item.str);
      const box=itemBox(item,styles[item.fontName],display);
      if(box)line.boxes.push(box);
    }else if(line&&/\s/u.test(item.str)){
      line.space=true;
    }
    if(item.hasEOL)line=null;
  }
  const normal=lines.map(row=>row.size).sort((a,b)=>a-b)[Math.floor(lines.length/2)];
  const groups=[];
  let previous=null;
  for(const row of lines){
    const step=previous?row.y-previous.y:0;
    const size=Math.max(row.size,previous?.size||0);
    if(!previous||step<row.size*.35||step>size*1.65||
       Math.abs(row.size-previous.size)>size*.28||row.x-previous.x>size*.9){
      groups.push({text:'',boxes:[],heading:row.size>normal*1.2});
    }
    const group=groups.at(-1);
    group.text=append(group.text,row.text);
    if(row.boxes.length)group.boxes.push(bounds(row.boxes));
    previous=row;
  }
  return groups.map(group=>({...group,...bounds(group.boxes)}));
}
export function segments(text){
  const pieces=[];
  let rest=text;
  while(rest.length>1200){
    const window=rest.slice(0,1200);
    const boundary=window.search(/[。！？.!?;； ]+[^。！？.!?;； ]{0,180}$/u);
    let end=boundary>=1000?boundary+1:1200;
    const last=rest.charCodeAt(end-1);
    if(last>=0xd800&&last<=0xdbff)end--;
    pieces.push(rest.slice(0,end).trim());
    rest=rest.slice(end).trimStart();
  }
  if(rest)pieces.push(rest);
  return pieces;
}
export function batches(pieces,source,has){
  const unique=new Set(pieces.filter(part=>matchesSource(part,source)&&!has(part)));
  const result=[];
  let lines=[],size=0;
  for(const part of unique){
    if(lines.length===8 || size+part.length>1600){
      result.push(lines);
      lines=[];size=0;
    }
    lines.push(part);
    size+=part.length;
  }
  if(lines.length)result.push(lines);
  return result;
}
