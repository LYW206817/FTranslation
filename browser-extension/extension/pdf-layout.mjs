const {clean,language}=globalThis.FTCore;

function append(text,tail){
  if(!text || !tail)return text+tail;
  const east=/[\p{Script=Han}\p{Script=Hiragana}\p{Script=Katakana}]/u;
  return text+(east.test(text.at(-1))&&east.test(tail[0])?'':' ')+tail;
}

// 沿 PDF 文本流顺序重排。基线、行距和首行缩进用于识别普通单栏段落。
export function paragraphs(items,viewport){
  const lines=[];
  let line=null;
  for(const item of items){
    if(typeof item.str!=='string' || !item.transform)continue;
    const text=clean(item.str);
    if(text){
      const [x,y]=viewport.convertToViewportPoint(item.transform[4],item.transform[5]);
      const size=Math.max(4,item.height||Math.hypot(item.transform[0],item.transform[1]));
      const tolerance=Math.min(size,line?.size||size)*0.38;
      if(!line || Math.abs(y-line.y)>tolerance){
        line={x,y,size,end:x,text:'',space:false};
        lines.push(line);
      }
      const gap=x-line.end;
      const spaced=gap>size*0.18 || line.space || /^\s/u.test(item.str);
      line.text=spaced?append(line.text,text):line.text+text;
      line.end=x+Math.abs(item.width);
      line.space=/\s$/u.test(item.str);
    }else if(line && /\s/u.test(item.str)){
      line.space=true;
    }
    if(item.hasEOL)line=null;
  }
  const groups=[];
  let previous=null;
  for(const row of lines){
    const step=previous?row.y-previous.y:0;
    const size=Math.max(row.size,previous?.size||0);
    if(!previous || step<row.size*0.35 || step>size*1.65 ||
       Math.abs(row.size-previous.size)>size*0.28 || row.x-previous.x>size*0.9){
      groups.push(row.text);
    }else{
      groups[groups.length-1]=append(groups.at(-1),row.text);
    }
    previous=row;
  }
  return groups;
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
  const unique=new Set(pieces.filter(part=>language(part)===source&&!has(part)));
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
