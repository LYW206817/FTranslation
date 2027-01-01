/* 浮动入口共用同一套拖动手势。只保存相对位置，不保存站点、视频或页面信息。 */
(() => {
  'use strict';
  if(globalThis.FTFloatPosition)return;
  const pad=8;
  const clamp=n=>Math.max(0,Math.min(1,n));
  const valid=p=>Number.isFinite(p?.x)&&Number.isFinite(p?.y)?{x:clamp(p.x),y:clamp(p.y)}:null;
  const axis=(ratio,size)=>'calc('+ratio*100+'% + '+(pad-ratio*(size+2*pad))+'px)';
  function attach(host,handle,key,{player=false,onMove}={}){
    const enabled=()=>!player||host.dataset.placement==='corner';
    // 网页浮标只记住左右侧和相对高度。旧的自由坐标按最近一侧显示，播放器按钮仍能自由移动。
    const dock=p=>p&&!player?{x:p.x<.5?0:1,y:p.y}:p;
    const margin=player?pad:0;
    let position=null,drag=null,skipClick=false,revision=0,snap;
    function paint(point=position){
      const active=!!point&&enabled();
      host.toggleAttribute('data-positioned',active);
      if(!player)host.dataset.edge=point&&point.x<.5?'left':'right';
      if(active){
        // 使用容器百分比，窗口缩放、全屏和换播放器时仍落在可见区域内。
        // 播放器按钮的宽高由入口自身定义，拖动和恢复时沿用同一尺寸，避免换图标后偏离指针。
        const y=axis(point.y,player?parseFloat(host.style.height):38);
        let inset;
        if(player)inset=' auto auto '+axis(point.x,parseFloat(host.style.width));
        else if(drag?.point)inset=' auto auto '+point.x*drag.box.dx+'px';
        else inset=point.x===1?' 0 auto auto':' auto auto 0';
        host.style.setProperty('--ft-inset',y+inset);
      }else host.style.removeProperty('--ft-inset');
      onMove?.();
    }
    function save(point){
      position=dock(point);revision++;paint();
      const storage=chrome.storage?.local;
      if(!chrome.runtime?.id||!storage)return;
      const op=position?storage.set({[key]:position}):storage.remove(key);
      void op.catch(()=>{});
    }
    function bounds(){
      const frame=player?host.offsetParent:document.compatMode==='BackCompat'?document.body:document.documentElement;
      const {left,top,width,height}=host.getBoundingClientRect();
      const outer=player?frame.getBoundingClientRect():{left:0,top:0};
      return {left:left-outer.left-margin,top:top-outer.top-pad,
        dx:Math.max(1,frame.clientWidth-width-2*margin),dy:Math.max(1,frame.clientHeight-height-2*pad)};
    }
    function point(box,dx,dy){
      return {x:clamp((box.left+dx)/box.dx),y:clamp((box.top+dy)/box.dy)};
    }
    function cancel(){
      if(!drag)return;
      // Esc 后保留指针捕获至松手，避免取消操作穿透到视频或网页。
      drag=null;skipClick=true;host.removeAttribute('data-dragging');paint();
    }
    handle.addEventListener('pointerdown',e=>{
      if(!e.isTrusted||!e.isPrimary||e.button!==0)return;
      skipClick=false;
      if(!enabled()||document.hidden)return;
      e.stopPropagation();
      snap?.cancel();
      handle.setPointerCapture(e.pointerId);
      drag={id:e.pointerId,x:e.clientX,y:e.clientY,box:bounds()};
    });
    function move(e){
      if(!drag||drag.id!==e.pointerId||!e.isTrusted)return;
      e.stopPropagation();
      if(!enabled()||document.hidden){cancel();return;}
      const dx=e.clientX-drag.x,dy=e.clientY-drag.y;
      if(!drag.point&&Math.hypot(dx,dy)<5)return;
      skipClick=true;host.setAttribute('data-dragging','');
      drag.point=point(drag.box,dx,dy);paint(drag.point);
    }
    handle.addEventListener('pointermove',move);
    handle.addEventListener('pointerup',e=>{
      if(!e.isTrusted||drag?.id!==e.pointerId)return;
      move(e);
      const next=drag?.point;
      const offset=next&&!player?(next.x-dock(next).x)*drag.box.dx:0;
      drag=null;host.removeAttribute('data-dragging');
      if(!next)return;
      save(next);
      // 只在松手时过渡，位置立即落在边缘。拖动期间不加缓动，也不写入中间位置。
      if(Math.abs(offset)>1&&!matchMedia('(prefers-reduced-motion: reduce)').matches){
        snap=handle.animate([{translate:offset+'px'},{translate:'0px'}],
          {duration:140,easing:'cubic-bezier(.2,.75,.25,1)'});
      }
    });
    for(const type of ['pointercancel','lostpointercapture'])handle.addEventListener(type,e=>{
      if(e.isTrusted&&drag?.id===e.pointerId)cancel();
    });
    // Chrome 会在 pointerup 后补发 click。拖动只移动按钮，下一次真实按下才重新允许点击。
    handle.addEventListener('click',e=>{
      if(skipClick&&e.isTrusted&&e.detail!==0){e.stopImmediatePropagation();e.preventDefault();}
    },true);
    handle.addEventListener('click',e=>e.stopPropagation());
    handle.addEventListener('keydown',e=>{
      if(!e.isTrusted||!enabled()||drag||e.altKey||e.ctrlKey||e.metaKey)return;
      const directions={ArrowLeft:[-1,0],ArrowRight:[1,0],ArrowUp:[0,-1],ArrowDown:[0,1]};
      const delta=directions[e.key];
      if(!delta&&e.key!=='Home')return;
      e.preventDefault();e.stopPropagation();
      const step=e.shiftKey?32:10;
      snap?.cancel();
      if(!delta){save(null);return;}
      const next=point(bounds(),delta[0]*step,delta[1]*step);
      if(!player&&delta[0])next.x=delta[0]<0?0:1;
      save(next);
    });
    function escape(e){
      if(!drag||!e.isTrusted||e.key!=='Escape')return;
      e.preventDefault();e.stopImmediatePropagation();cancel();
    }
    function changed(changes,area){
      if(area!=='local'||!changes[key])return;
      revision++;position=dock(valid(changes[key].newValue));
      if(!drag)paint();
    }
    window.addEventListener('keydown',escape,true);
    window.addEventListener('blur',cancel);
    chrome.storage.onChanged.addListener(changed);
    chrome.storage.local.get(key).then(data=>{
      if(revision)return;
      position=dock(valid(data[key]));if(!drag)paint();
    }).catch(()=>{});
    return {refresh(){cancel();paint();},cancel,dispose(){
      snap?.cancel();
      window.removeEventListener('keydown',escape,true);
      window.removeEventListener('blur',cancel);
      if(chrome.runtime?.id)chrome.storage?.onChanged?.removeListener(changed);
    }};
  }
  globalThis.FTFloatPosition=Object.freeze({attach});
})();
