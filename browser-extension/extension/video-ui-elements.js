/* Shared widgets and styles for the player's closed shadow trees. */
(() => {
  'use strict';
  const V=FTCaptionView;
  const css=`
    :host{all:initial;font:13px/1.5 "Segoe UI Variable Text","Segoe UI","Microsoft YaHei UI","PingFang SC",sans-serif;
      text-align:left;letter-spacing:normal;direction:ltr;white-space:normal;-webkit-font-smoothing:antialiased}
    /* 与 tool-theme.css、客户端 ThemePalette 的语义色一致。封闭影子树不能直接依赖网页的颜色。 */
    .card,.launcher{
      color-scheme:light dark;
      --paper:light-dark(#fff,#1e242e);--ink:light-dark(#192338,#edf3ff);--text:light-dark(#273449,#dce6f6);
      --muted:light-dark(#53647b,#afbdd2);--hair:light-dark(#e7edf4,#394354);--line:light-dark(#ccd7e7,#53627a);
      --blue:light-dark(#2858ed,#87acff);--hover:light-dark(#1949df,#9cbaff);--on-blue:light-dark(#fff,#101e36);
      --action:light-dark(#1e50d1,#adcaff);--soft:light-dark(#edf3ff,#273954);--quiet:light-dark(#f4f7fb,#262f3d);
      --raised:light-dark(#fff,#293343);--off:light-dark(#8495aa,#7889a1);
      --ft-mark-blue:light-dark(#2961ee,#749dff);--ft-mark-mint:light-dark(#00a78f,#43e3bd);
      --pad:16px;color:var(--ink)}
    [data-theme=light]{color-scheme:light}
    [data-theme=dark]{color-scheme:dark}
    *{box-sizing:border-box}
    button,input,select{color:inherit;font:inherit;margin:0;min-width:0;accent-color:var(--blue)}
    button,select{cursor:pointer;touch-action:manipulation}
    button{display:inline-flex;align-items:center;justify-content:center;gap:6px;border:0;
      background:none;border-radius:8px;padding:6px 9px;line-height:1.45;transition:color .15s,background-color .15s}
    button:hover:not(:disabled){background:var(--quiet);color:var(--action)}
    button:disabled,select:disabled,input:disabled{cursor:default;opacity:.52}
    :focus-visible{outline:2px solid var(--blue);outline-offset:1px}
    [hidden]{display:none!important}
    svg{display:block;flex:none;width:16px;height:16px;pointer-events:none}
    .ft-logo{width:26px;height:26px}
    .launcher{display:flex;align-items:center;height:100%;width:100%}
    :host([data-placement=corner][data-positioned]){inset:var(--ft-inset)!important}
    :host([data-menu-cover]){visibility:hidden!important}
    :host([data-dragging]) .float .open{cursor:grabbing;background:var(--soft)}
    .launcher button{padding:0;height:100%;min-height:var(--ft-bili-row-height,28px);position:relative}
    .launcher button:focus-visible{outline-offset:-3px}
    .open{flex:1}
    .open .ft-logo{width:24px;height:24px}
    .open.on:after{content:"";position:absolute;width:18px;height:2.5px;border-radius:4px;
      bottom:calc(50% - 15px);background:var(--ft-mark-blue)}
    .settings{width:24px;color:var(--muted)}
    .settings svg{width:15px;height:15px;transition:transform .16s}
    .settings[aria-expanded=true] svg{transform:rotate(180deg)}
    .settings[aria-expanded=true]{color:var(--action)}
    .launcher.float{border:1px solid light-dark(#0e29551f,#ffffff38);border-radius:12px;background:var(--paper);
      box-shadow:0 2px 4px #06163114,0 4px 16px #06163124}
    .float .open{border-radius:11px 0 0 11px;touch-action:none;user-select:none}
    .float .open.on{background:var(--soft)}
    .float .settings{border-radius:0 11px 11px 0}
    .float .settings:before{content:"";position:absolute;left:0;width:1px;height:16px;background:var(--line)}
    .launcher:not(.float){--ft-mark-blue:#749dff;--ft-mark-mint:#43e3bd;--quiet:#ffffff1c;--action:white}
    .launcher:not(.float) .settings{color:white}
    .launcher:not(.float) svg{filter:drop-shadow(0 1px 2px #0006)}
    /* 播放器可能在独立的堆叠上下文。仅用户打开的卡片升到顶层，定位、点击范围仍在播放器内。 */
    .bounds{position:absolute;inset:0;anchor-name:--ft-player;pointer-events:none}
    .flyout{position:fixed;position-anchor:--ft-player;inset:anchor(top) anchor(right) anchor(bottom) anchor(left);
      padding:0;margin:0;width:auto;height:auto;max-width:none;max-height:none;overflow:visible;
      pointer-events:none;background:none;border:0}
    .card{position:absolute;pointer-events:auto;overflow:auto;overscroll-behavior:contain;
      width:min(320px,calc(100% - 24px));max-height:calc(100% - 72px);right:12px;bottom:60px;
      border-radius:16px;border:1px solid light-dark(#122f571a,#ffffff24);background:var(--paper);
      box-shadow:0 12px 36px #08162c38,0 2px 6px #0616311a;scrollbar-width:thin;scrollbar-color:var(--off) transparent;
      container-type:inline-size;scroll-padding:56px 0 12px}
    .card.corner{bottom:auto;top:56px;max-height:calc(100% - 64px)}
    .card.corner.moved{left:var(--menu-left);right:var(--menu-right);
      top:var(--menu-top);bottom:var(--menu-bottom);max-height:var(--menu-space)}
    .body{padding:0 var(--pad) 16px}
    .head,.field,.choices,.buttons,.nav,.range,.palette,.summary,.brand,.scope,.legend{display:flex;align-items:center}
    .head{height:52px;position:sticky;top:0;z-index:2;gap:8px;padding:0 var(--pad);
      background:var(--paper);border-bottom:1px solid var(--hair)}
    .mark{flex:1;min-width:0;max-width:84px;height:18px;mask-image:linear-gradient(90deg,transparent,#000 16% 84%,transparent)}
    .brand{font-size:14px;font-weight:600;flex-shrink:0}
    .close,.theme{flex:none;width:28px;height:32px;padding:0;color:var(--muted)}
    .close{margin:0 -6px 0 -6px}
    .close svg{width:18px;height:18px}
    .nav{gap:14px;height:100%;flex:none}
    .nav button{gap:0;color:var(--muted);padding:0;border-radius:0;position:relative;height:100%;white-space:nowrap;font-size:13px}
    .nav button:hover:not(:disabled){background:none}
    .nav button:focus-visible{outline-offset:-3px;border-radius:6px}
    .nav button[aria-pressed=true]{color:var(--ink);font-weight:600}
    .nav button[aria-pressed=true]:after{content:"";position:absolute;bottom:-1px;height:3px;
      background:var(--blue);border-radius:4px;width:24px}
    .summary{gap:4px 12px;justify-content:space-between;flex-wrap:wrap;padding:16px 0 12px;font-size:12px}
    .status{display:flex;align-items:center;gap:8px;min-height:20px;color:var(--ink);font-weight:600;font-size:13px}
    .status:before{content:"";flex:none;width:7px;height:7px;background:var(--ft-mark-mint);border-radius:50%}
    .status[data-state=paused]:before{width:2px;height:10px;background:var(--muted);border-radius:1px;box-shadow:4px 0 var(--muted);margin-right:4px}
    .status[data-state=warn]:before{background:light-dark(#a65e00,#f8c775)}
    .sub,.detail{color:var(--muted);font-size:12px;line-height:1.6;overflow-wrap:anywhere;white-space:normal}
    .detail{color:var(--text);white-space:pre-line}
    .detail:not(:empty){margin:8px 0}
    .error{color:light-dark(#9b4800,#ffd999)}
    .form{padding:8px 0 12px}
    .field{min-height:40px;justify-content:space-between;gap:8px;color:var(--text)}
    .field label{flex:none;cursor:pointer}
    select{background:var(--quiet);border:0;border-radius:8px;color:var(--text);max-width:72%;cursor:pointer;
      padding:6px 8px;text-align:right;transition:background-color .15s,color .15s}
    .theme{margin-left:auto;text-align:center;background:none}
    @supports not (appearance:base-select){
      .theme{width:44px;padding-inline:0;font-size:12px}
    }
    .notice .close{margin-left:auto}
    select:hover{background:var(--soft);color:var(--action)}
    option{background:var(--paper);color:var(--ink)}
    /* 保留浏览器的选中、键盘和读屏语义，支持可定制选择器时将浮层也纳入同一套主题。 */
    @supports (appearance:base-select){
      select,select::picker(select){appearance:base-select}
      select{padding:0;display:flex;align-items:center;justify-content:flex-end;gap:0}
      .field select{margin-right:-6px;padding:0 6px 0 8px;min-height:32px;background:none}
      select>button{display:flex;align-items:center;justify-content:inherit;padding:0;width:100%;color:inherit}
      selectedcontent{display:flex;align-items:center;gap:8px;min-width:0;white-space:nowrap}
      select::picker-icon{display:none}
      .field select>button>svg{color:var(--muted);transition:transform .16s;width:14px;height:14px}
      .field select:open>button>svg{transform:rotate(180deg)}
      :is(.field,.head) select:is(:hover,:open){background:var(--soft);color:var(--action)}
      select:open:not(:focus-visible){outline:none}
      .theme{position:relative;justify-content:center}
      .theme>button{position:absolute;inset:0;display:grid;place-content:center;gap:0}
      .theme selectedcontent,.field selectedcontent .direction{display:none}
      .theme .sun,.theme .moon{width:17px;height:17px}
      .theme .moon{display:none}
      [data-theme=dark] .theme .moon{display:block}
      [data-theme=dark] .theme .sun{display:none}
      @media(prefers-color-scheme:dark){
        [data-theme=system] .theme .moon{display:block}
        [data-theme=system] .theme .sun{display:none}
      }
      select::picker(select){
        background:var(--raised);color:var(--ink);padding:4px;min-width:0;max-width:calc(100% - 6px);width:min(196px,calc(100vw - 16px));
        font:inherit;text-align:left;box-sizing:border-box;border:1px solid var(--hair);border-radius:12px;
        box-shadow:0 3px 6px #07194010,0 8px 28px light-dark(#0d28522b,#03091366);
        max-height:min(192px,calc(100% - 8px));overflow:auto;overscroll-behavior:contain;
        scrollbar-width:thin;scrollbar-color:var(--off) transparent;
        inset:auto;position-area:block-end span-inline-start;justify-self:end;margin-block:4px;
        position-try-fallbacks:flip-block,flip-inline,flip-block flip-inline;position-try-order:most-block-size}
      .theme::picker(select){width:min(156px,calc(100vw - 16px))}
      option{display:flex;align-items:center;justify-content:flex-start;min-height:36px;
        padding:8px 10px;gap:10px;border-radius:8px;background:transparent;cursor:pointer;text-align:left;white-space:nowrap}
      option+option{margin-top:2px}
      option svg{width:16px;height:16px;color:var(--muted)}
      option:checked{background:var(--soft);color:var(--action);font-weight:600}
      option:checked svg{color:inherit}
      option::checkmark{content:"";order:2;margin-left:auto;width:11px;height:6px;
        border:solid currentColor;border-width:0 0 2px 2px;transform:translateY(-2px) rotate(-45deg)}
      option:hover:not(:checked){background:var(--quiet);color:var(--action)}
      option:focus-visible{outline-width:1.5px;outline-offset:-2px}
    }
    .scope{justify-content:space-between;gap:8px;cursor:pointer;min-height:36px;font-size:13px;color:var(--text)}
    .scope input{appearance:none;flex:none;cursor:pointer;width:32px;height:18px;border-radius:20px;display:flex;
      align-items:center;padding:0 2px;background:var(--off);transition:background .16s}
    .scope input:after{content:"";height:14px;width:14px;border-radius:50%;background:white;box-shadow:0 1px 3px #0003;
      transition:transform .16s}
    .scope input:checked{background:light-dark(#2858ed,#4874ef)}
    .scope input:checked:after{transform:translateX(14px)}
    .form .field+.scope{margin-top:4px;border-top:1px solid var(--hair);padding-top:8px;min-height:44px}
    .form .sub{margin-top:6px;white-space:pre-line}
    .choices{gap:4px;padding:4px;background:light-dark(#f0f3f8,#141923);border-radius:12px}
    .choices button{flex:1;min-height:32px;padding:4px 0;color:var(--muted)}
    .choices button[aria-pressed=true]{background:var(--raised);color:var(--action);font-weight:600;
      box-shadow:0 1px 4px #0716361a}
    .choices button[aria-pressed=false] svg{display:none}
    .choices svg{width:14px;height:14px}
    .primary,.secondary{width:100%;min-height:40px;padding:8px 12px;margin-top:12px;border-radius:10px}
    .primary{background:var(--blue);color:var(--on-blue);font-size:14px;font-weight:600}
    .primary:hover:not(:disabled){background:var(--hover);color:var(--on-blue)}
    .secondary{color:var(--text);border:1px solid var(--line)}
    .desktop{min-height:44px}
    .desktop+.primary{margin-top:4px}
    .stop{margin-top:0}
    .stop svg{width:16px;height:16px;color:var(--muted)}
    .link{color:var(--action);font-size:12px}
    .buttons{justify-content:space-between;margin-top:8px;gap:8px}
    .buttons button{font-size:12px}
    .notice{width:min(320px,calc(100% - 24px));bottom:auto;top:12px;max-height:calc(100% - 24px)}
    .notice .sub{padding-top:12px}
    .notice .buttons{justify-content:flex-end}
    .notice .quiet{border:1px solid var(--line)}
    .preview{display:grid;place-items:center;position:relative;overflow:hidden;border-radius:10px;
      min-height:76px;background:linear-gradient(115deg,#22333f,#152435 50%,#232c49);padding:7px 4px;text-align:center;margin:14px 0 11px}
    .preview .wave{position:absolute;width:112%;height:66px;opacity:.52}
    ${V.captionCSS}
    .preview .box{font-size:14px}
    .tracks,.checks{display:grid;grid-template-columns:repeat(2,minmax(0,1fr));gap:20px}
    .legend{justify-content:space-between;font-weight:500}
    .range{min-height:32px;gap:10px}
    .range span{font-size:12px;white-space:nowrap}
    output{font-size:12px;color:var(--muted);text-align:right;min-width:34px;font-weight:400;font-variant-numeric:tabular-nums}
    input[type=range]{appearance:none;min-width:0;width:100%;flex:1;cursor:pointer;height:24px;background:none;padding:0}
    input[type=range]::-webkit-slider-runnable-track{height:4px;border-radius:5px;
      background:linear-gradient(to right,var(--blue) var(--fill),var(--line) var(--fill))}
    input[type=range]::-webkit-slider-thumb{appearance:none;margin-top:-4px;width:12px;height:12px;
      border-radius:50%;background:#fff;box-shadow:0 0 0 1px #0c306530,0 1px 5px #0b245845}
    .palette{justify-content:space-between;margin:0 -4px}
    .palette button{border-radius:50%;width:24px;height:24px;padding:0}
    .palette button:before{content:"";display:block;border-radius:50%;width:14px;height:14px;background:var(--swatch);box-shadow:inset 0 0 0 1px light-dark(#122f572e,transparent)}
    .palette button[aria-pressed=true]:before{box-shadow:0 0 0 2px var(--paper),0 0 0 3.5px var(--blue)}
    .palette button[aria-pressed=true]:after{content:"";position:absolute;width:6px;height:3px;
      border:solid #171c2c;border-width:0 0 1.6px 1.6px;transform:translateY(-1px) rotate(-45deg)}
    .sep{border-top:1px solid var(--hair);margin:12px 0 8px}
    .checks{margin:3px 0}
    .buttons .move{border:1px solid var(--line);color:var(--text)}
    .buttons .move[aria-pressed=true]{color:var(--action);border-color:currentColor}
    .slim{--pad:12px;right:8px;width:min(308px,calc(100% - 16px))}
    .slim .head{height:44px}
    .slim .tracks,.slim .checks{gap:12px}
    .slim .body{padding-bottom:12px}
    .slim .form{padding:4px 0 8px}
    .slim .desktop+.primary{margin-top:4px}
    .slim .preview{min-height:60px;padding:4px;margin:8px 0}
    .slim .primary{min-height:36px;margin-top:8px}
    .slim .field,.slim .scope{min-height:32px}
    .slim .form .field+.scope{min-height:40px}
    .short .preview{display:none}
    .short .tracks{margin-top:8px}
    @container (max-width:296px){
      .head{gap:6px;padding-inline:10px}
      .head .mark{height:15px}
      .theme,.close{width:26px}
      .close{margin-inline:-4px}
      .nav{gap:10px}
    }
    @container (max-width:262px){
      .tracks,.checks{grid-template-columns:1fr;gap:6px}
      .tracks>div>label{display:flex;gap:12px;align-items:center;position:relative;padding-right:40px}
      .legend{white-space:nowrap}
      .legend output{position:absolute;right:0}
      .tracks .range{flex:1;min-width:0}
      .palette{margin:0;justify-content:space-around}
      .checks{gap:0}
      .buttons{flex-wrap:wrap;gap:6px}
      .buttons button{padding-inline:6px}
      .scope{font-size:12px}
      .head{gap:4px;padding:0 8px}
      .head .ft-logo{width:22px;height:22px}
      .close,.theme{width:24px}
      .head .mark{height:14px}
      .nav{gap:8px}
      .field,.nav button,.choices button{font-size:12px}
      .choices button{gap:2px}
      .choices svg{width:12px}
    }
    @container (max-width:232px){
      .head .mark{height:12px}
      .nav .prefix{display:none}
      .close{margin:0 0 0 -4px}
      .head .ft-logo{width:20px;height:20px}
      .brand{font-size:12px;flex-shrink:1}
      .field select{padding-inline:2px;margin-right:-2px;max-width:none}
      .field selectedcontent .hint{display:none}
      .field selectedcontent{gap:4px}
    }
    @container (max-width:206px){
      .head .mark{height:10px}
      .head{flex-wrap:wrap;align-content:center;justify-content:space-between;gap:0 4px}
      .nav{gap:6px}
      .field selectedcontent svg{display:none}
    }
    @container (max-width:183px){.head .mark{display:none}}
    @media(max-height:260px) and (pointer:fine){
      option{min-height:28px;padding:4px 8px}
      option+option{margin-top:1px}
    }
    @media(pointer:coarse){
      .field,.scope,.choices button,.primary,.secondary,option{min-height:44px}
      .field select{min-height:40px}
    }
    @media(prefers-reduced-motion:reduce){*,*:after{transition:none!important}}
    @media(forced-colors:active){
      .scope input,input[type=range]{appearance:auto}
      .scope input:after{display:none}
      .palette button:before,.palette button:after,.ft-logo,.mark{forced-color-adjust:none}
      button[aria-pressed=true],option:checked{outline:1px solid Highlight}
      .card{border-color:CanvasText}
    }
  `;

  const node=(parent,tag,cls='',text='')=>{
    const el=document.createElement(tag);
    if(cls)el.className=cls;
    if(text)el.textContent=text;
    parent.append(el);return el;
  };
  function put(el,text){if(el.textContent!==text)el.textContent=text;}
  const pressed=(el,on)=>el.setAttribute('aria-pressed',String(on));
  function button(parent,id,cls,text,action){
    const el=node(parent,'button',cls,text);el.type='button';el.dataset.ftUi=id;
    el.addEventListener('click',event=>{
      if(event.isTrusted && !document.hidden && el.isConnected)action(event);
    });
    return el;
  }
  function makeRoot(tag) {
    const host=document.createElement('div');host.setAttribute(tag,'');host.lang='zh-CN';
    const tree=host.attachShadow({mode:'closed'});node(tree,'style','',css);
    // Isolate clicks and shortcuts in the menu without intercepting the rest of the player.
    for(const type of ['click','dblclick','auxclick','pointerdown','pointerup','mousedown','mouseup',
      'keydown','keyup','keypress','wheel','touchstart','touchend','contextmenu']){
      tree.addEventListener(type,e=>e.stopPropagation());
    }
    return {host,tree};
  }
  const glyphs={
    close:'M6 6l12 12M6 18L18 6',down:'m6 9 6 6 6-6',check:'m4.5 12 5 5 10-10',
    captions:'M4.8 4h14.4A2.8 2.8 0 0 1 22 6.8v10.4a2.8 2.8 0 0 1-2.8 2.8H4.8A2.8 2.8 0 0 1 2 17.2V6.8A2.8 2.8 0 0 1 4.8 4Z',
    follow:'M4 4h16a2 2 0 0 1 2 2v10H2V6a2 2 0 0 1 2-2ZM8 20h8m-4-4v4',
    light:'M16 12a4 4 0 1 1-8 0 4 4 0 0 1 8 0ZM12 2v2m0 16v2M2 12h2m16 0h2M5 5l1.4 1.4m11.2 11.2L19 19M5 19l1.4-1.4M17.6 6.4 19 5',
    dark:'M20.8 14a8.9 8.9 0 0 1-10.9-11A9.2 9.2 0 1 0 20.8 14Z',
    auto:'M3 8h17m-4-4 4 4-4 4M21 16H4m4-4-4 4 4 4',en:'M6 18 12 5l6 13M8 14h8',zh:'M4 7h16v9H4ZM12 3v18',
    move:'M12 3v18M3 12h18M9 6l3-3 3 3m0 12-3 3-3-3M6 9l-3 3 3 3m12 0 3-3-3-3',
    reset:'M3 4v6h6M3.7 9a8.5 8.5 0 1 1 .5 7',
    stop:'M22 12a10 10 0 1 1-20 0 10 10 0 1 1 20 0Z'
  };
  function vector(parent,tag,attrs){
    const el=document.createElementNS('http://www.w3.org/2000/svg',tag);
    for(const [name,value] of Object.entries(attrs))el.setAttribute(name,value);
    parent.append(el);return el;
  }
  function icon(parent,name){
    const svg=vector(parent,'svg',{viewBox:'0 0 24 24','aria-hidden':'true',fill:'none',stroke:'currentColor',
      'stroke-width':name==='check'?2.4:1.8,'stroke-linecap':'round','stroke-linejoin':'round'});
    vector(svg,'path',{d:glyphs[name]});
    if(name==='stop')vector(svg,'rect',{x:8.5,y:8.5,width:7,height:7,rx:1,stroke:'none',fill:'currentColor'});
    if(name==='captions'){
      vector(svg,'path',{d:'M6 10h3m3 0h6'});
      vector(svg,'path',{class:'text-line',d:'M6 14h7m3 0h2'});
    }
    return svg;
  }
  // 和快捷栏相同的服务标识。平台双轨只读取已有字幕，使用双行字幕图标。
  function optionIcon(parent,id,value){
    if(id!=='provider'){
      const svg=icon(parent,Object.hasOwn(glyphs,value)?value:'captions');
      if(id==='source'||id==='target')svg.setAttribute('class','direction');
      return;
    }
    if(value==='pair'){icon(parent,'captions');return;}
    const svg=vector(parent,'svg',{viewBox:'0 0 24 24','aria-hidden':'true'});
    if(value==='microsoft'){
      ['#f35325','#81bc06','#05a6f0','#ffba08'].forEach((fill,i)=>
        vector(svg,'rect',{fill,x:i%2?12.8:1,y:i>1?12.8:1,width:10.2,height:10.2}));
    }else if(value==='google'){
      for(const [fill,d] of [
        ['#4285f4','M22.6 12.3c0-.8-.1-1.5-.2-2.2H12v4.2h6a5.3 5.3 0 0 1-2.3 3.5v2.8h3.5c2.2-2 3.4-4.9 3.4-8.3Z'],
        ['#34a853','M12 23c3 0 5.5-1 7.2-2.4l-3.5-2.8a6.7 6.7 0 0 1-10-3.6H2v2.9A11 11 0 0 0 12 23Z'],
        ['#fbbc05','M5.7 14.2a6.9 6.9 0 0 1 0-4.4V7H2a11.4 11.4 0 0 0 0 10.1Z'],
        ['#ea4335','M12 5.4c1.7 0 3.2.6 4.4 1.8l3.2-3.1A10.9 10.9 0 0 0 2 7l3.7 2.8A6.7 6.7 0 0 1 12 5.4Z']
      ])vector(svg,'path',{fill,d});
    }
  }
  // 沿用客户端音浪的蓝、绿双轨和淡色边线，缩小时保留两次交汇。
  function wave(parent,compact=false){
    const svg=vector(parent,'svg',{class:compact?'mark':'wave',viewBox:'0 0 120 36',
      preserveAspectRatio:'none','aria-hidden':'true',fill:'none','stroke-linecap':'round'});
    for(const [stroke,d] of [
      ['var(--ft-mark-blue)','M0 25C20 25 33 7 51 7S83 24 98 24Q110 24 120 13'],
      ['var(--ft-mark-mint)','M0 11C20 11 33 29 51 29S83 9 98 9Q110 9 120 20']
    ]){
      vector(svg,'path',{d,stroke,'stroke-width':8,opacity:'.09'});
      vector(svg,'path',{d,stroke,'stroke-width':compact?2.8:1.3,opacity:compact?'.9':'1'});
      for(const offset of [-3.6,3.6])vector(svg,'path',{d,stroke,'stroke-width':compact?1.3:.6,
        opacity:compact?'.42':'.64',transform:'translate(0 '+offset+')'});
    }
  }
  function actionButton(parent,id,cls,glyph,text,action){
    const el=button(parent,id,cls,'',action);
    icon(el,glyph);node(el,'span','',text);return el;
  }
  function check(parent,id,label,handler){
    const el=node(parent,'label','scope',label),input=node(el,'input');input.type='checkbox';input.dataset.ftUi=id;
    input.setAttribute('role','switch');
    input.addEventListener('change',e=>{if(e.isTrusted)handler(input.checked);});
    return input;
  }
  const customPicker=CSS.supports('appearance','base-select');
  function select(parent,id,label,options){
    const theme=id==='theme',el=theme?parent:node(parent,'div','field');
    if(!theme)node(el,'label','',label).htmlFor=id;
    const input=node(el,'select',theme?'theme':'');
    input.id=input.dataset.ftUi=id;input.setAttribute('aria-label',label);
    if(customPicker){
      const face=node(input,'button');face.type='button';
      node(face,'selectedcontent');
      if(theme){
        icon(face,'light').setAttribute('class','sun');
        icon(face,'dark').setAttribute('class','moon');
      }else icon(face,'down');
    }
    selectOptions(input,Object.entries(options));
    return input;
  }
  function selectOptions(input,options){
    for(const option of [...input.options])option.remove();
    const fragment=document.createDocumentFragment();
    for(const [value,text] of options){
      const option=node(fragment,'option');option.value=value;
      if(customPicker){
        optionIcon(option,input.id,value);
        node(option,'span','',text);
      }else option.textContent=text;
    }
    input.append(fragment);
  }
  function closeButton(head,id,close){
    const x=button(head,id,'close','',close);icon(x,'close');x.setAttribute('aria-label','关闭');return x;
  }

  globalThis.FTVideoUIElements=Object.freeze({
    node,put,pressed,button,makeRoot,icon,wave,actionButton,check,select,selectOptions,closeButton,customPicker
  });
})();
