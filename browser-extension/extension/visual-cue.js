/* Only the authorized capture session keeps a current cue, in memory. */
(() => {
  'use strict';
  const minimumConfidence=85;
  const maxWordGap=1800;

  function words(text){
    if(typeof text!=='string'||text.length>500)return [];
    const clean=text.normalize('NFKC').replace(/[‘’]/gu,"'").toLowerCase();
    if(/\p{Letter}/u.test(clean.replace(/[a-z]/g,'')))return [];
    return clean.match(/[a-z0-9]+(?:'[a-z0-9]+)*/g)||[];
  }

  function create(text){
    const expected=words(text);
    // 数字、单个常见短词都不足以证明画面已经切到这一句。
    if(!expected.length || expected.length>48 || !expected.some(word=>/[a-z]/.test(word)) ||
       expected.length===1 && expected[0].length<4)return null;
    return {expected,matched:0,lastSample:'',anchor:null,matchedAt:-Infinity};
  }

  function bounds(line){
    const {x,y,width,height}=line;
    return [x,y,width,height].every(Number.isFinite) && width>0 && height>0?{x,y,width,height}:null;
  }

  function adjacent(first,next){
    const gap=next.y-first.y-first.height;
    const overlap=Math.min(first.x+first.width,next.x+next.width)-Math.max(first.x,next.x);
    return gap>=-2 && gap<=Math.max(first.height,next.height)*.85 &&
      overlap>=.55*Math.min(first.width,next.width);
  }

  function union(first,next){
    const x=Math.min(first.x,next.x),y=Math.min(first.y,next.y);
    return {x,y,width:Math.max(first.x+first.width,next.x+next.width)-x,
      height:Math.max(first.y+first.height,next.y+next.height)-y};
  }

  function compatible(first,next){
    const height=Math.max(first.height,next.height);
    const centerY=Math.abs(first.y+first.height/2-next.y-next.height/2);
    if(Math.min(first.height,next.height)<.55*height || centerY>.65*height)return false;
    const centerX=Math.abs(first.x+first.width/2-next.x-next.width/2);
    const overlap=Math.min(first.x+first.width,next.x+next.width)-Math.max(first.x,next.x);
    return centerX<=1.5*height || overlap>=.45*Math.min(first.width,next.width);
  }

  function observe(state,lines,now=performance.now()){
    if(!state || !Array.isArray(lines))return false;
    const {expected}=state;
    if(now-state.matchedAt>maxWordGap){state.matched=0;state.lastSample='';state.anchor=null;}
    const {matched}=state;
    if(matched===expected.length)return true;
    const threshold=expected.length===1?94:minimumConfidence;
    const samples=lines.slice(0,24).map(line=>{
      const tokens=words(line?.text);
      return tokens.length && Number.isFinite(line?.confidence) && line.confidence>=threshold?{box:bounds(line),tokens}:null;
    });
    let confirmed=matched,sampleKey='',sampleBox=null;
    function compare(sample,box){
      if(sample.length===expected.length && sample.every((word,i)=>word===expected[i])){
        confirmed=expected.length;
        return;
      }
      const key=sample.join(' ');
      // 重复取到同一画面不能证明重复的单词又出现了一次。
      // 分帧显示的词应来自同一位置，固定首个原文片段防止匹配逐步漂到别处。
      if(key===state.lastSample || !box || state.anchor && !compatible(state.anchor,box))return;
      for(let start=Math.max(0,matched-sample.length+1);start<=matched;start++){
        const end=start+sample.length;
        if(end>expected.length || end<=confirmed || !sample.every((word,i)=>word===expected[start+i]))continue;
        confirmed=end;
        sampleKey=key;
        sampleBox=box;
      }
    }
    for(let i=0;i<samples.length;i++){
      if(!samples[i])continue;
      let {tokens:phrase,box}=samples[i];
      compare(phrase,box);
      // 折行的字幕可以在同一帧证明完整顺序，只拼接位置相邻的识别行。
      for(let j=i+1;j<=i+2 && samples[j-1]?.box && samples[j]?.box && adjacent(samples[j-1].box,samples[j].box);j++){
        phrase=phrase.concat(samples[j].tokens);
        box=union(box,samples[j].box);
        compare(phrase,box);
      }
    }
    if(confirmed>matched){
      state.matched=confirmed;
      state.matchedAt=now;
      state.lastSample=sampleKey;
      state.anchor??=sampleBox;
    }
    return confirmed===expected.length;
  }

  globalThis.FTVisualCue=Object.freeze({create,observe});
})();
