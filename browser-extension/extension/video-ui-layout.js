/* Player-specific toolbar placement and space reserved for the caption overlay. */
(() => {
  'use strict';
  const V=FTCaptionView,TT=!!globalThis.FTTikTok,B=location.hostname==='www.bilibili.com';

  function anchor(v,surface){
    const player=FTCaptionState.root(v);
    const toolbar=TT?null:player.querySelector(B?'.bpx-player-control-bottom-right':
      '.ytp-right-controls-left')||(!B&&player.querySelector('.ytp-right-controls'));
    const fs=document.fullscreenElement;
    if(toolbar && (!fs||fs.contains(toolbar)) && toolbar.offsetHeight &&
       !player.matches('.ad-showing,.ad-interrupting')){
      const ref=toolbar.querySelector(B?':scope > .bpx-player-ctrl-quality':':scope > .ytp-subtitles-button');
      let rowHeight=0;
      // B 站工具栏下方留空，且全屏的原生按钮比文字和图标所在行更高。
      if(B)for(const row of toolbar.querySelectorAll(':scope > * > :is(.bpx-player-ctrl-quality-result,.bpx-player-ctrl-btn-icon)')){
        rowHeight=row.offsetHeight;if(rowHeight)break;
      }
      return {target:toolbar,ref,corner:false,rowHeight};
    }
    return {target:surface,ref:null,corner:true};
  }

  function create({launcher,layer,launchBar,quick,panel,notice,flyout},isExpanded){
    function reserve(){
      const expanded=isExpanded();
      if(!expanded&&notice.hidden){
        launcher.host.removeAttribute('data-menu-cover');V.inset(null);return;
      }
      const width=layer.host.clientWidth,height=layer.host.clientHeight;
      const button=launcher.host,card=expanded?panel:notice;
      const moved=button.dataset.placement==='corner'&&button.hasAttribute('data-positioned');
      card.classList.toggle('moved',moved);
      const left=moved&&button.offsetLeft+button.offsetWidth/2<width/2;
      let cover=false;
      if(moved){
        // 面板向空间较大的一侧展开，给拖动后的按钮留出关闭入口。
        const above=button.offsetTop+button.offsetHeight/2>height/2;
        let offset=(above?height-button.offsetTop:button.offsetTop+button.offsetHeight)+8;
        // 小窗内优先保证关闭键和一行完整控件可用，关面板后还原入口。
        cover=height-offset<140;
        if(cover)offset=8;
        card.style.setProperty('--menu-left',left?'8px':'auto');
        card.style.setProperty('--menu-right',left?'auto':'8px');
        card.style.setProperty('--menu-top',above?'auto':offset+'px');
        card.style.setProperty('--menu-bottom',above?offset+'px':'auto');
        card.style.setProperty('--menu-space',Math.max(0,height-offset-8)+'px');
      }
      button.toggleAttribute('data-menu-cover',cover);
      const x=card.offsetLeft,y=card.offsetTop;
      V.inset({left:x,top:y,right:x+card.offsetWidth,bottom:y+card.offsetHeight});
    }

    const placement=FTFloatPosition.attach(launcher.host,quick,'ftCaptionButtonPosition',{player:true,onMove:reserve});
    const cardSize=new ResizeObserver(reserve);
    cardSize.observe(panel);cardSize.observe(notice);

    function mount(v,surface){
      if(layer.host.parentElement!==surface){
        surface.append(layer.host);
        if(isExpanded()&&flyout&&!flyout.matches(':popover-open'))flyout.showPopover();
      }
      const {target,ref,corner,rowHeight}=anchor(v,surface),host=launcher.host;
      if(host.parentElement!==target || ref && host.nextElementSibling!==ref)target.insertBefore(host,ref);
      if(host.dataset.placement!==(corner?'corner':'bar')){
        host.dataset.placement=corner?'corner':'bar';
        host.style.cssText=corner?
          'position:absolute!important;top:12px!important;right:12px!important;z-index:2147483602!important;display:block!important;width:68px!important;height:36px!important;pointer-events:auto!important;':
          'display:inline-flex!important;position:relative!important;align-items:center!important;justify-content:center!important;vertical-align:top!important;flex:0 0 auto!important;pointer-events:auto!important;'+
          (B?'align-self:flex-start!important;height:var(--ft-bili-row-height,100%)!important;min-height:var(--ft-bili-row-height,28px)!important;width:53px!important;':
            'height:100%!important;min-height:28px!important;width:59px!important;');
        launchBar.classList.toggle('float',corner);
        if(corner)quick.setAttribute('aria-description','拖动或按方向键移动，Home 恢复默认位置');
        else quick.removeAttribute('aria-description');
        for(const el of [panel,notice])el.classList.toggle('corner',corner);
        placement.refresh();
      }
      if(B&&!corner){
        const rowSize=rowHeight?rowHeight+'px':'';
        if(host.style.getPropertyValue('--ft-bili-row-height')!==rowSize)host.style.setProperty('--ft-bili-row-height',rowSize);
      }
      panel.classList.toggle('slim',surface.clientHeight<500||surface.clientWidth<345);
      panel.classList.toggle('short',surface.clientHeight<398);
      reserve();
    }

    return {reserve,mount,cancel:placement.cancel,dispose(){
      cardSize.disconnect();placement.dispose();
    }};
  }

  globalThis.FTVideoUILayout=Object.freeze({create});
})();
