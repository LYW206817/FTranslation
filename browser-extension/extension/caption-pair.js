/* 同一视频的两条字幕保留各自的时码。按原轨下标存映射，不能用原文当键。
 * 相同的一句口头禅在不同语境下可能有不同译法。缺口由现有翻译队列处理。 */
(() => {
  'use strict';
  const C=FTCore;
  const shapes=[[1,1],[1,2],[2,1],[1,3],[3,1]];
  const maxPadding=.9;

  function companion(list,source,bili,target) {
    if(!source?.url)return;
    const from=C.languageOfTag(source.locale)||C.languageOfTag(source.lang);
    const lang=target===undefined?C.defaultTarget(from):C.languageOfTag(target);
    if(!lang||lang===from)return;
    const valid=list.filter(t=>(C.languageOfTag(t.locale)||C.languageOfTag(t.lang))===lang &&
      t.url && t.url!==source.url && (bili || !t.asr));
    return valid.sort((a,b)=>Number(a.asr)-Number(b.asr) ||
      Number(b.locale==='zh-cn')-Number(a.locale==='zh-cn') ||
      Number(b.locale===lang)-Number(a.locale===lang))[0];
  }

  function contiguous(rows,i,count) {
    for(let j=i+1;j<i+count;j++){
      const gap=rows[j].start-rows[j-1].end;
      if(gap<-.12 || gap>.42 || rows[j].end<=rows[j-1].end)return false;
    }
    return true;
  }

  // 只允许一对一、整句拆开或几句共用一个译句。两端都要贴合，不能只看是否重叠。
  // 相邻句重叠时宁可在线补译。自动字幕切分更杂，收紧允许的偏差。
  function score(a,i,n,b,j,m,machine) {
    if(i+n>a.length || j+m>b.length)return Infinity;
    const start=a[i].start,end=a[i+n-1].end,from=b[j].start,to=b[j+m-1].end;
    const left=Math.abs(start-from),right=Math.abs(end-to),span=Math.max(end-start,to-from);
    if(span>10 || !contiguous(a,i,n) || !contiguous(b,j,m))return Infinity;
    const overlap=Math.min(end,to)-Math.max(start,from);
    const leak=Math.max((a[i-1]?.end??0)-from,(b[j-1]?.end??0)-start,
      to-(a[i+n]?.start??Infinity),end-(b[j+m]?.start??Infinity));
    if(leak>Math.min(machine ? .34 : .42,.23*span))return Infinity;
    if(Math.max(left,right)>(machine ? .4 : .52) || overlap<span*(machine ? .78 : .72)){
      // One track may hold a line through silence until the next speaker. Only relax
      // one edge of a single pair, with close starts or ends and no competing speech.
      const shorter=Math.min(end-start,to-from);
      if(n!==1 || m!==1 || Math.min(left,right)>.2 || Math.max(left,right)>maxPadding ||
        shorter<.65*span || overlap<.9*shorter || leak>Math.min(.15,.1*shorter))return Infinity;
    }
    return left+right+.04*(n+m-2);
  }

  function align(rows,other,source,machine=false,target=C.defaultTarget(source)) {
    const byIndex=new Array(rows.length);
    let count=0,groups=0,split=0,j=0;
    if(target===source)return {byIndex,count,groups,split};
    const usable=(t,lang)=>C.isLine(t) && C.matchesSource(t,lang);
    // 两个指针仅向前走。每行最多看四个可能起点，异常密集或重叠的时码直接放弃。
    for(let i=0;i<rows.length && j<other.length;i++){
      const at=rows[i].start;
      while(j<other.length && other[j].start<at-maxPadding)j++;
      if(j===other.length || other[j+4]?.start<=at+maxPadding)continue;
      let best=Infinity,next=Infinity,hit;
      for(let k=j;k<other.length && other[k].start<=at+maxPadding;k++){
        for(const [n,m] of shapes) {
          const diff=score(rows,i,n,other,k,m,machine);
          if(diff<best){next=best;best=diff;hit={k,n,m};}
          else if(diff<next)next=diff;
        }
      }
      if(!hit || next-best<.08)continue;
      const {k,n,m}=hit;
      const src=rows.slice(i,i+n),dst=other.slice(k,k+m);
      if(src.some(r=>!usable(r.text,source)) || dst.some(r=>!usable(r.text,target)))continue;
      const translation=dst.map(r=>r.text).join(/^zh(?:-|$)/i.test(target)||target==='ja'?'':' ');
      if(translation.length>180 || src.some(r=>C.key(r.text)===C.key(translation) ||
          r.text.length+translation.length>260))continue;
      for(let u=0;u<n;u++)byIndex[i+u]=translation;
      groups++;count+=n;if(n+m>2)split++;
      j=k+m;i+=n-1;
    }
    return {byIndex,count,groups,split};
  }
  globalThis.FTCaptionPair=Object.freeze({companion,align});
})();
