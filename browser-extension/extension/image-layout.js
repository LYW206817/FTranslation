/* 图片专用。保留词间的空白信息，先找文字栏，再合并自然换行。坐标始终相对识别区域。 */
globalThis.FTImageLayout=(()=>{
  'use strict';
  const right=r=>r.x+r.width;
  const bottom=r=>r.y+r.height;
  const middle=values=>values.sort((a,b)=>a-b)[Math.floor(values.length/2)];
  function bounds(items){
    const x=Math.min(...items.map(i=>i.x)),y=Math.min(...items.map(i=>i.y));
    return {x,y,width:Math.max(...items.map(right))-x,height:Math.max(...items.map(bottom))-y};
  }
  function read(tsv){
    if(tsv.length>2_000_000)throw Error('dense');
    const rows=new Map();
    for(const record of tsv.split('\n')){
      if(!record.startsWith('5\t'))continue;
      const [,,block,para,id,,left,top,w,h,score,...tail]=record.split('\t');
      const text=tail.join(' ').trim();
      const [x,y,width,height,confidence]=[left,top,w,h,score].map(Number);
      if(!text||![x,y,width,height,confidence].every(Number.isFinite)||width<1||height<1)continue;
      const key=block+'/'+para+'/'+id;
      if(!rows.has(key))rows.set(key,[]);
      const words=rows.get(key);
      if(rows.size>160||words.length>=800)throw Error('dense');
      words.push({x,y,width,height,confidence,text});
    }
    const lines=[];
    function add(words){
      const text=words.map(w=>w.text).join(' ');
      if(lines.length>=160||text.length>500)throw Error('dense');
      const confidence=Math.round(words.reduce((sum,w)=>sum+w.confidence,0)/words.length);
      lines.push({...bounds(words),text,confidence});
    }
    for(const words of rows.values()){
      // 即便是自动版面分析，也可能将两个等高的栏目误判为一行。
      const height=middle(words.map(w=>w.height));
      let start=0;
      for(let i=1;i<words.length;i++){
        if(words[i].x-right(words[i-1])>height*2.25){
          add(words.slice(start,i));
          start=i;
        }
      }
      add(words.slice(start));
    }
    return lines;
  }

  function columnGap(items){
    const sorted=items.slice().sort((a,b)=>a.x-b.x);
    let edge=right(sorted[0]),width=0,index=0;
    for(let i=1;i<sorted.length;i++){
      const space=sorted[i].x-edge;
      if(space>width){width=space;index=i;}
      edge=Math.max(edge,right(sorted[i]));
    }
    return {width,first:sorted.slice(0,index),last:sorted.slice(index)};
  }

  function firstBreak(items,size){
    const sorted=items.slice().sort((a,b)=>a.y-b.y);
    let edge=sorted[0];
    for(let i=1;i<sorted.length;i++){
      const next=sorted[i];
      // 同时看相邻行的实际高度，避免正文的小字号把大标题的末行单独截断。
      if(next.y-bottom(edge)>Math.max(size,edge.height,next.height)*.9)
        return {first:sorted.slice(0,i),last:sorted.slice(i)};
      if(bottom(next)>bottom(edge))edge=next;
    }
    return null;
  }

  function preferDetail(first,detail,minimum){
    function coverage(lines){
      let chars=0,score=0;
      for(const line of lines){
        if(line.confidence<minimum)continue;
        const size=line.text.replace(/\s/g,'').length;
        chars+=size;
        score+=size*line.confidence;
      }
      return {chars,score};
    }
    const before=coverage(first),after=coverage(detail);
    // 复扫有时只留下标题。按可用字数和置信度综合比较，不能因为几行字得分高就丢掉成段原文。
    if(after.chars<before.chars*.9||after.score<=before.score)return false;
    // 坐标已还原到首轮的大小。正文得分再高也不能抵消一个消失的短标题。
    return first.every(row=>row.confidence<minimum||row.text.length<3||detail.some(line=>
      line.confidence>=minimum&&
      Math.min(right(row),right(line))-Math.max(row.x,line.x)>=Math.min(row.width,line.width)*.35&&
      Math.min(bottom(row),bottom(line))-Math.max(row.y,line.y)>=Math.min(row.height,line.height)*.25));
  }

  function paragraphs(lines,minimum){
    if(!lines.length)return [];
    const normal=middle(lines.map(line=>line.height));
    const result=[];
    function emit(group){
      const text=group.map(l=>l.text).join(' ');
      const confidence=Math.min(...group.map(l=>l.confidence));
      const heading=group.length<=2&&text.length<=100&&
        (group[0].height>normal*1.23||!/[.!?;:,]$/.test(text)&&group[0].height>=normal*.8);
      result.push({...bounds(group),text,confidence,heading,boxes:group.map(({x,y,width,height})=>({x,y,width,height}))});
    }
    function flow(items){
      const ordered=items.slice().sort((a,b)=>a.y-b.y||a.x-b.x);
      let group=[];
      for(const line of ordered){
        const prior=group.at(-1);
        if(prior){
          const size=Math.max(prior.height,line.height);
          const space=line.y-bottom(prior);
          const newSize=(prior.height>line.height*1.3&&line.width>prior.width*.65&&line.text.length>14)||
            (line.height>prior.height*1.4&&line.text.length>12);
          // 不让一段中的高分文字带着低置信度行一起送译。明显缩进、列表和大行距另起段落。
          if(prior.confidence<minimum||line.confidence<minimum||newSize||
             space>size*.9||space< -size*.38||Math.abs(line.x-prior.x)>size*1.4||
             /^(?:[-•●]|\d+[.)])\s/u.test(line.text)){
            emit(group);
            group=[];
          }
        }
        group.push(line);
      }
      emit(group);
    }
    function partition(items){
      if(items.length<2)return flow(items);
      const size=middle(items.map(l=>l.height));
      const across=columnGap(items),down=firstBreak(items,size);
      // 有贯穿分区的栏间留白时先按列阅读。通栏标题挡住留白时，再横切出标题。
      const columns=across.width>=size*1.25&&
        Math.max(...across.first.map(bottom))>Math.min(...across.last.map(l=>l.y))&&
        Math.max(...across.last.map(bottom))>Math.min(...across.first.map(l=>l.y));
      // 孤立的居中标题可能只占中间一栏。多栏同行的栏目标题则跟随各自正文。
      const cut=columns&&down?.first.length!==1?across:down;
      if(!cut)return flow(items);
      partition(cut.first);
      partition(cut.last);
    }
    partition(lines);
    return result;
  }
  return Object.freeze({read,paragraphs,preferDetail});
})();
