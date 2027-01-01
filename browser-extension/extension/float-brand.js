/* 客户端与浮动入口共用同一枚双色标。内联绘制，不向网页暴露扩展资源地址。 */
(() => {
  'use strict';
  if(globalThis.FTFloatBrand)return;
  function logo(parent){
    const svg=document.createElementNS('http://www.w3.org/2000/svg','svg');
    svg.setAttribute('viewBox','0 0 256 256');svg.setAttribute('aria-hidden','true');
    svg.setAttribute('class','ft-logo');
    for(const [fill,d] of [
      ['var(--ft-mark-blue,#2961ee)','M13 155Q13 107 60 103C95 100 94 37 154 37H246Q242 85 194 85H161Q137 85 119 108H129Q108 155 56 155Z'],
      ['var(--ft-mark-mint,#00a78f)','M13 179H49C127 179 125 107 177 107H246Q243 153 192 153L181 181Q163 223 120 223L149 153H141C122 168 118 223 60 223Q16 223 13 179Z']
    ]){
      const path=document.createElementNS(svg.namespaceURI,'path');
      path.setAttribute('fill',fill);path.setAttribute('d',d);svg.append(path);
    }
    parent.append(svg);
  }
  globalThis.FTFloatBrand=Object.freeze({logo});
})();
