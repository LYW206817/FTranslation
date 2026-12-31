/* Session controls live in isolated, closed shadow trees. Nothing in the page can call the action handlers. */
(() => {
  'use strict';
  const V=FTCaptionView,TT=!!globalThis.FTTikTok,B=location.hostname==='www.bilibili.com';
  const css=`
    :host{all:initial;color-scheme:dark;--ft-accent:#78edcc;--ft-soft:#a9b9bc;--ft-hair:#ffffff20;
      font:13px/1.5 "Segoe UI Variable","Microsoft YaHei UI","PingFang SC",system-ui,sans-serif;
      color:#f2f9f8;text-align:left;letter-spacing:normal;direction:ltr}
    *{box-sizing:border-box}
    button,input,select{color:inherit;font:inherit;margin:0;min-width:0;accent-color:var(--ft-accent)}
    button,select{cursor:pointer}
    button{border:none;background:none;border-radius:7px;padding:5px 9px;line-height:1.45}
    button:hover{background:#ffffff16}
    button:disabled,select:disabled,input:disabled{cursor:default;opacity:.65}
    :focus-visible{outline:2px solid var(--ft-accent);outline-offset:1px}
    [hidden]{display:none!important}
    .open{height:100%;min-height:28px;width:100%;display:grid;place-items:center;position:relative;color:#fff;padding:0}
    .open svg{width:25px;height:24px;filter:drop-shadow(0 1px 2px #0006);overflow:visible}
    .open[aria-expanded=true],.open.on{color:var(--ft-accent)}
    .open.on:after{content:"";background:currentColor;position:absolute;bottom:2px;width:17px;height:2px;border-radius:2px}
    .open.float{border:1px solid #ffffff42;background:rgba(9,18,22,.78);box-shadow:0 2px 9px #0003;border-radius:10px;transition:background .15s}
    .open.float:hover{background:#0e252a}
    .card{position:absolute;pointer-events:auto;overflow-y:auto;overscroll-behavior:contain;
      width:min(314px,calc(100% - 20px));max-height:calc(100% - 74px);right:12px;bottom:64px;
      padding:14px 16px 15px;border-radius:15px;border:1px solid #c1eeea30;
      background:linear-gradient(145deg,#1c3235fa 0%,#142326fc 52%,#101c1ffc 100%);
      color:#f2f9f8;box-shadow:0 9px 30px #02090f47,0 1px 5px #0004;scrollbar-width:thin;scrollbar-color:#627778 transparent}
    .card.corner{bottom:auto;top:58px;max-height:calc(100% - 70px)}
    .card.slim{padding:10px 12px;width:min(307px,calc(100% - 14px));right:7px}
    .flex,.field,.choices,.head,.buttons,.nav,.range,.palette{display:flex;align-items:center;gap:8px}
    .head{justify-content:space-between;margin-bottom:10px}
    .brand{font-size:15px;font-weight:650;letter-spacing:-.15px}
    .mark{color:var(--ft-accent);font:italic 850 16px/1.1 "Segoe UI",system-ui,sans-serif;letter-spacing:-1.5px;margin-right:1px}
    .close{width:27px;height:27px;font:300 22px/20px Arial;padding:0;color:#cad9d9}
    .nav{border-bottom:1px solid var(--ft-hair);gap:22px;margin-bottom:12px}
    .nav button{color:var(--ft-soft);padding:0 0 9px;border-radius:0;position:relative}
    .nav button:hover{background:none;color:white}
    .nav button[aria-pressed=true]{color:var(--ft-accent);font-weight:600}
    .nav button[aria-pressed=true]:after{content:"";display:block;position:absolute;bottom:-1px;height:2px;background:var(--ft-accent);width:100%}
    .status{display:flex;align-items:center;gap:7px;min-height:21px;font-weight:600;margin:0 0 3px}
    .status:before{content:"";border-radius:50%;width:7px;height:7px;background:#8d9da2;flex:none}
    .status[data-state=on]:before{background:var(--ft-accent);box-shadow:0 0 6px #6bffd670}
    .status[data-state=warn]:before{background:#f7cd78}
    .sub,.detail{color:var(--ft-soft);font-size:12px;line-height:1.6;overflow-wrap:anywhere;white-space:normal}
    .detail{color:#c8d5d6;white-space:pre-line}
    .detail:not(:empty){margin:6px 0}
    .error{color:#ffd999}
    .field{margin:9px 0;justify-content:space-between;white-space:nowrap}
    select{background:#ffffff0c;border:1px solid var(--ft-hair);border-radius:7px;height:30px;max-width:70%;width:170px;padding:2px 6px}
    option{background:#152629}
    .scope{display:flex;gap:8px;align-items:center;cursor:pointer;margin:10px 0 4px;font-size:12px}
    .scope input{height:15px;width:15px;flex:none}
    .choices{gap:2px;padding:3px;background:#030b0f68;border-radius:9px;margin:10px 0 8px}
    .choices button{flex:1;padding:5px 0;font-size:12px;color:#bacece}
    .choices button[aria-pressed=true]{background:#294e4b;color:#a7ffe3;font-weight:600;box-shadow:0 1px 4px #0003}
    .primary{display:block;width:100%;background:var(--ft-accent);color:#092a25;font-weight:650;padding:8px 10px;margin-top:12px;border-radius:8px}
    .primary:hover{background:#91f5d8}
    .secondary{display:block;width:100%;border:1px solid #ffffff38;padding:7px 10px;margin-top:10px}
    .link{color:var(--ft-accent);font-size:12px}
    .buttons{justify-content:space-between;margin-top:8px;gap:4px;flex-wrap:wrap}
    .buttons button{font-size:12px;padding:5px 7px}
    .notice{width:min(320px,calc(100% - 24px));bottom:auto;right:12px;top:12px;max-height:calc(100% - 24px)}
    .notice.corner{top:58px}
    .notice .head{margin-bottom:4px}
    .notice .detail{margin:8px 0 0}
    .notice .buttons{justify-content:flex-end}
    .notice .quiet{border:1px solid #ffffff30}
    .preview{display:flex;align-items:center;justify-content:center;border-radius:8px;min-height:70px;
      background:linear-gradient(160deg,#748e9c,#32575c 54%,#193632 54%,#386055);padding:8px;text-align:center;margin-bottom:10px}
    .sample{line-height:1.3;display:flex;border-radius:5px;flex-direction:column;align-items:center;gap:2px;padding:4px 10px;font-size:13px}
    .sample b{font-weight:650}
    .range{margin:7px 0;gap:6px}
    .range span{min-width:54px;font-size:12px}
    .range output{font-size:12px;color:var(--ft-soft);text-align:right;min-width:36px;font-variant-numeric:tabular-nums}
    input[type=range]{height:17px;flex:1;cursor:pointer}
    .palette{justify-content:flex-end;gap:9px;margin:5px 0 10px}
    .palette button{border-radius:50%;width:17px;height:17px;padding:0;border:2px solid #14272a}
    .palette button[aria-pressed=true]{box-shadow:0 0 0 1.5px var(--ft-accent)}
    .checks{display:flex;align-items:center;justify-content:space-between;flex-wrap:wrap}
    .checks label{margin:5px 0}
    .sep{border-bottom:1px solid var(--ft-hair);margin:10px 0 8px}
    .buttons .move{border:1px solid #ffffff33}
    .buttons .move[aria-pressed=true]{color:var(--ft-accent);border-color:currentColor}
    .slim .field,.slim .range,.slim .choices{margin:6px 0}
    .slim .head,.slim .nav{margin-bottom:6px}
    .slim .preview{min-height:54px;padding:4px;margin-bottom:6px}
    .slim .palette{margin:4px 0}
    .short .preview{display:none}
    .slim .primary{margin-top:7px;padding:6px}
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
  function logo(el){
    const svg=document.createElementNS('http://www.w3.org/2000/svg','svg');
    svg.setAttribute('viewBox','0 0 28 24');svg.setAttribute('aria-hidden','true');
    const path=document.createElementNS(svg.namespaceURI,'path');
    path.setAttribute('d','M4 2.8h20a2.4 2.4 0 0 1 2.4 2.4v12a2.4 2.4 0 0 1-2.4 2.4H12L7.2 22v-2.4H4a2.4 2.4 0 0 1-2.4-2.4v-12A2.4 2.4 0 0 1 4 2.8ZM7 15.4V7.3h5.4M7.1 11.1h4m4-3.8H22m-3.5.2v8');
    path.setAttribute('stroke','currentColor');path.setAttribute('stroke-width','2');
    path.setAttribute('stroke-linecap','round');path.setAttribute('stroke-linejoin','round');path.setAttribute('fill','none');
    svg.append(path);el.append(svg);
  }
  function check(parent,id,label,handler){
    const el=node(parent,'label','scope'),input=node(el,'input');input.type='checkbox';input.dataset.ftUi=id;
    el.append(document.createTextNode(label));
    input.addEventListener('change',e=>{if(e.isTrusted)handler(input.checked);});
    return input;
  }
  function select(parent,id,label,options){
    const el=node(parent,'label','field',label),input=node(el,'select');
    input.dataset.ftUi=id;
    for(const [value,text] of Object.entries(options))node(input,'option','',text).value=value;
    return input;
  }
  function title(parent,text,close,id){
    const head=node(parent,'div','head'),brand=node(head,'div','flex brand');
    node(brand,'span','mark','FT');node(brand,'span','',text);
    const x=button(head,id,'close','×',close);x.setAttribute('aria-label','关闭');return x;
  }

  function appearance(parent,collapse) {
    const preview=node(node(parent,'div','preview'),'div','sample');
    const src=node(preview,'span','','A quiet morning.'),out=node(preview,'b','','安静的清晨。');
    const sync=[];
    function range(key,label,min,max,step){
      const row=node(parent,'label','range');node(row,'span','',label);
      const slider=node(row,'input'),value=node(row,'output');
      slider.type='range';slider.min=min;slider.max=max;slider.step=step;slider.dataset.ftUi=key;
      slider.oninput=e=>{if(e.isTrusted)V.set({[key]:Number(slider.value)},false);};
      slider.onchange=e=>{if(e.isTrusted)V.set({[key]:Number(slider.value)});};
      sync.push(p=>{slider.value=p[key];put(value,p[key]+'%');});
    }
    function colors(key,label){
      const row=node(parent,'div','palette');row.setAttribute('role','group');row.setAttribute('aria-label',label);
      const names={white:'白色',mint:'薄荷绿',yellow:'浅黄',blue:'浅蓝',peach:'珊瑚色'};
      for(const [value,color] of Object.entries(V.palette)){
        const el=button(row,key+'-'+value,'','',()=>V.set({[key]:value}));
        el.style.backgroundColor=color;el.title=label+' · '+names[value];el.setAttribute('aria-label',el.title);
        sync.push(p=>pressed(el,p[key]===value));
      }
    }
    range('sourceSize','原文字号',70,170,5);colors('sourceColor','原文颜色');
    range('targetSize','译文字号',70,170,5);colors('targetColor','译文颜色');
    node(parent,'div','sep');
    range('opacity','背景浓度',0,100,5);
    range('position','字幕高度',5,85,1);
    const checks=node(parent,'div','checks');
    const reverse=check(checks,'reverse','译文在上',reverse=>V.set({reverse}));
    const outline=check(checks,'outline','文字阴影',outline=>V.set({outline}));
    const buttons=node(parent,'div','buttons');
    const move=button(buttons,'move','move','移动字幕',()=>{
      V.move(!V.moving);if(V.moving)collapse();
    });
    move.title='开启后拖动字幕，松手即锁定，Esc 取消';
    button(buttons,'reset','link','恢复默认',V.reset);
    return shown=>{
      const p=V.prefs;
      for(const update of sync)update(p);
      reverse.checked=p.reverse;outline.checked=p.outline;
      move.disabled=!shown&&!V.moving;pressed(move,V.moving);
      put(move,V.moving?'锁定字幕':'移动字幕');
      src.style.fontSize=p.sourceSize+'%';out.style.fontSize=p.targetSize+'%';
      src.style.color=V.palette[p.sourceColor];out.style.color=V.palette[p.targetColor];
      preview.style.backgroundColor='rgba(7,13,18,'+p.opacity/100+')';
      preview.style.flexDirection=p.reverse?'column-reverse':'column';
      preview.style.textShadow=p.outline?'0 1px 2px #000':'none';
    };
  }

  const providers={microsoft:'微软在线翻译',google:'谷歌在线翻译',pair:'TikTok 平台双轨',ft:'FT 文本翻译'};
  const errors={
    'occupied':'当前播放器的字幕翻译已开启。',
    'transcript':'文字稿入口已变化，可尝试重新开启播放器原字幕。',
    'denied':'请回到视频所在的前台标签，重新选择服务。','page':'请打开视频详情页。',
    'off':'本次授权已失效，请重新开启。','reload':'请刷新视频页再试。',
    'language':'原字幕与所选语向不符，请停止后更换语向。','changed':'正在重新识别当前视频。',
    'no-track':'暂未读到可用字幕，可等待字幕加载或停止后重试。',
    'no-pair':'没有匹配的中英双轨。可停止后选择在线翻译。','unsupported':'暂不支持这个字幕格式。',
    'track-read':'字幕文件读取失败，请检查网络和播放权限后重试。',
    'auth':'请从扩展图标重新登录 FT。','quota':'FT 翻译额度不足。','limit':'服务限流，已停止发送。',
    'budget':'本次 FT 预览已达字符上限。','direct-budget':'本次直连已达 24,000 字符上限。',
    'retry-paused':'多次连接失败，已暂停翻译。原文和缓存仍可用。',
    'network':'翻译服务暂不可达，已停止发送。','timeout':'翻译超时，已停止发送。',
    'provider-denied':'所选服务拒绝请求，已停止发送。','provider-http':'所选服务暂不可用，已停止发送。',
    'format':'译文无法与原文匹配，已停止发送。','bad':'内容超出支持范围，已停止发送。'
  };
  const messages={
    waiting:'正在查找已有字幕',disabled:'正在查找可用的字幕轨道',login:'请先登录网站查看字幕',
    ad:'广告期间暂停字幕翻译',playback:'播放器暂时无法播放',language:'请检查原字幕语言与翻译方向',
    unsupported:'暂不支持这个字幕格式',short:'轨道只有片头一项，等待完整字幕',
    unreadable:'暂时无法读取平台字幕',fullscreen:'当前全屏只支持原生字幕',pip:'画中画期间暂停 FT 字幕',
    absent:'这个视频没有可用字幕',resume:'已重新读到字幕'
  };
  function status(info) {
    if((info.availability==='language'||info.error==='language')&&info.detected)
      return info.detected==='en'?'检测到英文字幕，当前方向是中译英':'检测到中文字幕，当前方向是英译中';
    if(info.error&&info.error!=='no-track')return errors[info.error]||'翻译失败，已保留原文。';
    if(info.site&&info.rows&&info.display!=='source'){
      if(info.pairState==='checking')return '正在查找平台译轨';
      if(info.pairState==='missing')return '只有平台原轨';
      if(info.pairState==='unreadable')return '暂时无法读取平台译轨';
    }
    if(messages[info.availability])return messages[info.availability];
    if(info.source==='auto')return '正在识别原字幕语言';
    if(info.display==='source')return '仅显示原文';
    if(info.retrying)return '连接暂时中断，正在自动重试（'+info.retrying+'/2）';
    if(info.kind==='line')return '跟随当前字幕，译文可能稍迟';
    if(info.checkingPeer&&!info.busy&&!info.platformRows)return '正在核对平台双语字幕';
    if(info.busy)return '正在翻译字幕';
    if(info.paused)return '已暂停播放';
    if(info.visible)return info.site||info.platformRows===info.rows&&info.rows?'正在显示平台双轨':'正在显示字幕';
    if(info.rows && info.index<0)return '当前没有对白';
    return '正在等待原字幕';
  }
  const desktop='需要翻译时，可在 Windows 客户端选择「标准翻译」或「实时同传」。';
  const guide='打开 Windows 客户端的「语音」页，选择系统声音。\n标准翻译先显示识别原文，一句话结束后给出译文。实时同传会边听边更新双语字幕。\n两种模式共用语音额度。「自动保存语音记录」默认开启，只在本机保存文本，不保存音频。不想留记录可先关闭开关，再自行点击开始。';
  function controls({get,command}) {
    const launcher=makeRoot('data-ft-launcher'),layer=makeRoot('data-ft-controls');
    let key='',video=null,expanded=false,styling=false,locked=false,failure='',dismissed=false;
    let advice=false,details=false,recovered=false,noticeTimer,lastTask=null;
    const open=button(launcher.tree,'open','open','',()=>toggle(!expanded));logo(open);
    open.title='Fast Translation · 字幕翻译与样式';
    open.setAttribute('aria-label',open.title);open.setAttribute('aria-haspopup','dialog');
    open.setAttribute('aria-expanded','false');
    const panel=node(layer.tree,'section','card');panel.hidden=true;
    panel.setAttribute('role','dialog');panel.setAttribute('aria-label','Fast Translation 视频字幕');
    const x=title(panel,'视频字幕',()=>toggle(false,true),'close');
    const nav=node(panel,'div','nav');
    const general=button(nav,'translateTab','','字幕翻译',()=>show(false));
    const customize=button(nav,'styleTab','','字幕样式',()=>show(true));
    const main=node(panel,'div'),styles=node(panel,'div');
    const refreshStyle=appearance(styles,()=>toggle(false));
    const label=node(main,'div','status');label.setAttribute('role','status');
    const detail=node(main,'div','sub');
    const form=node(main,'div');
    const source=select(form,'source','翻译方向',{auto:'自动识别 · 中英互译',en:'英语 → 简体中文',zh:'中文 → 英语'});
    const options={microsoft:providers.microsoft,google:providers.google};
    if(TT)options.pair=providers.pair;
    const provider=select(form,'provider','翻译服务',options);
    const auto=check(form,'automatic','本标签自动翻译 30 分钟',()=>{if(auto.checked)always.checked=false;render();});
    const always=check(form,'always','以后打开本站视频自动翻译',()=>{if(always.checked)auto.checked=false;render();});
    const privacy=node(form,'div','sub');
    const modes=node(main,'div','choices');modes.setAttribute('role','group');modes.setAttribute('aria-label','显示方式');
    const choices=Object.entries({dual:'双语',target:'仅译文',source:'仅原文'}).map(([id,name])=>
      [id,button(modes,'mode-'+id,'',name,e=>selectMode(id,e))]);
    const extra=node(main,'div','detail'),alert=node(main,'div','detail error');alert.setAttribute('role','alert');
    const start=button(main,'start','primary','开启字幕翻译',e=>run(e,'video-start'));
    const correct=button(main,'correct','primary','切换翻译方向',e=>{
      const info=get();
      if(info.detected && info.source!==info.detected)void run(e,'video-direction',info.detected);
    });
    const native=button(main,'native','primary','仅本次允许短暂开启 CC 取字幕',e=>run(e,'video-native'));
    const transcript=button(main,'transcript','primary','打开 YouTube 文字稿预加载',e=>run(e,'video-transcript'));
    const resume=button(main,'resume','primary','恢复字幕翻译',e=>run(e,'resume'));
    const retry=button(main,'retry','primary','重新连接并翻译当前字幕',e=>run(e,'video-retry'));
    const supplement=node(main,'div');
    node(supplement,'div','sub','选择后将本次会话的已有字幕发给所选服务。');
    const engines=node(supplement,'div','buttons');
    const supplementButtons=['microsoft','google'].map(engine=>
      button(engines,'supplement-'+engine,'secondary',engine==='microsoft'?'用微软补译':'用谷歌补译',
        e=>run(e,'video-provider',source.value,engine)));
    const help=button(main,'help','link','查看使用方法',()=>{details=!details;render();});
    const desktopHint=check(main,'desktopHint','无字幕时显示桌面同传提示',desktopHint=>V.set({desktopHint}));
    const instruction=node(main,'div','detail',guide);
    const stop=button(main,'stop','secondary','停止并清空字幕',e=>run(e,'video-stop'));
    const notice=node(layer.tree,'aside','card notice');notice.hidden=true;notice.setAttribute('aria-live','polite');
    const heading=title(notice,messages.absent,()=>dismiss(),'dismiss').parentElement.querySelector('.brand span:last-child');
    const note=node(notice,'div','sub',desktop);
    const steps=node(notice,'div','detail',guide);
    const actions=node(notice,'div','buttons');
    const more=button(actions,'how','link','查看使用方法',()=>{details=!details;clearTimeout(noticeTimer);render();});
    const keep=button(actions,'continue','quiet','继续观看',()=>dismiss());
    const recover=button(actions,'recover','link','恢复字幕翻译',e=>run(e,'resume'));
    layer.host.style.cssText='position:absolute!important;inset:0!important;pointer-events:none!important;z-index:2147483601!important;display:block!important;';
    function dismiss(){
      dismissed=true;advice=false;details=false;clearTimeout(noticeTimer);notice.hidden=true;
    }
    function toggle(on,focus=false) {
      expanded=on;panel.hidden=!on;open.setAttribute('aria-expanded',String(on));
      reserve();
      if(on){
        if(advice)dismiss();
        failure='';show(false);x.focus({preventScroll:true});
      } else {
        details=false;if(focus)open.focus({preventScroll:true});
      }
    }
    function show(value){
      styling=value;main.hidden=value;styles.hidden=!value;
      pressed(general,!value);pressed(customize,value);
      panel.scrollTop=0;render();
    }
    async function selectMode(display,e) {
      if(locked || !e.isTrusted || !navigator.userActivation.isActive)return;
      if(!get().active){V.display(display);return;}
      locked=true;failure='';
      try {
        const result=await command({op:'video-display',key,display});
        if(!result?.ok)failure='未能切换显示方式，请停止后重试。';
      } catch {failure='扩展已断开，请刷新视频页。';}
      finally {locked=false;render();}
    }
    async function run(e,op,direction=source.value,engine=provider.value) {
      if(locked || !e.isTrusted || !navigator.userActivation.isActive || !key ||
         key!==FTCore.locationKey(location.href) || !video?.isConnected || !layer.host.isConnected)return;
      const initial=key;
      locked=true;failure='';render();
      try {
        const r=await command({op,key,provider:engine,source:direction,
          automatic:op==='video-start'&&engine!=='pair'&&auto.checked,
          always:op==='video-start'&&engine!=='pair'&&always.checked});
        if(initial!==key)return;
        if(!r?.ok)failure=errors[r?.error]||'操作未完成，请重新打开播放器面板。';
        else{
          if(op==='resume'||op==='video-stop')dismiss();
          if(op==='video-direction')source.value='auto';
          if(op==='video-stop')auto.checked=always.checked=false;
          if(op==='video-provider')provider.value=engine;
          else toggle(false);
        }
      } catch {failure='扩展连接已断开，请刷新视频页。';}
      finally {locked=false;render();}
    }
    provider.onchange=source.onchange=()=>{failure='';render();};
    function render() {
      const info=get(),active=info.active,state=info.availability;
      if(!active&&lastTask){advice=false;details=false;recovered=false;clearTimeout(noticeTimer);}
      lastTask=active;
      open.classList.toggle('on',active);
      const restored=state==='resume';
      if(!active || state!=='absent' && !restored){advice=false;details=false;clearTimeout(noticeTimer);}
      if(!V.prefs.desktopHint){advice=false;clearTimeout(noticeTimer);}
      if(active && V.prefs.desktopHint && !document.hidden && !expanded && !advice &&
          (state==='absent'&&!dismissed || restored&&!recovered)){
        advice=true;details=false;
        if(restored)recovered=true;else dismissed=true;
        clearTimeout(noticeTimer);noticeTimer=setTimeout(dismiss,12000);
      }
      if(restored&&advice&&!recovered){recovered=true;details=false;clearTimeout(noticeTimer);noticeTimer=setTimeout(dismiss,12000);}
      notice.hidden=!advice||expanded;
      if(!notice.hidden){
        put(heading,restored?messages.resume:messages.absent);
        put(note,restored?'若已在客户端开始语音翻译，建议先自行停止，以免重复翻译。':desktop);
        steps.hidden=restored||!details;more.hidden=restored;recover.hidden=!restored;
        put(more,details?'收起说明':'查看使用方法');put(keep,restored?'暂不恢复':'继续观看');
      }
      recover.disabled=locked;
      if(!expanded)return;
      if(styling){refreshStyle(info.visible);return;}
      desktopHint.checked=V.prefs.desktopHint;
      const pair=provider.value==='pair';
      form.hidden=active;stop.hidden=!active;start.hidden=active;resume.hidden=!restored;
      auto.parentElement.hidden=always.parentElement.hidden=pair;
      if(pair)auto.checked=always.checked=false;
      put(stop,info.always?'停止并取消本站自动翻译':'停止并清空字幕');
      retry.hidden=!active||info.error!=='retry-paused'||V.mode==='source';
      const mismatch=state==='language'||info.error==='language';
      correct.hidden=!active||!mismatch||!info.detected||info.detected===info.source||info.provider==='ft';
      put(correct,info.detected==='zh'?'切换为中译英':'切换为英译中');
      native.hidden=!active||!info.canLoadNative;
      transcript.hidden=!active||!info.canOpenTranscript||V.mode==='source';
      supplement.hidden=!active||!info.site||!info.rows||V.mode==='source'||
        !['missing','unreadable'].includes(info.pairState);
      for(const el of [stop,start,source,provider,auto,always,resume,retry,correct,native,transcript,...supplementButtons])
        el.disabled=locked;
      put(label,active?status(info):'准备开启字幕');
      label.dataset.state=!active?'':info.error||['absent','disabled','login','unreadable','language'].includes(state)?'warn':'on';
      const service=info.platformRows?(info.platformAuto?'平台自动译轨':'平台人工译轨')+
        (info.platformRows<info.rows?' + '+(info.provider==='microsoft'?'微软':'谷歌')+'补译':''):providers[info.provider]||'字幕';
      put(detail,active?service+' · '+(info.source==='auto'?'自动识别':info.source==='zh'?'中译英':'英译中')+
        (info.trackLocale&&!info.platformRows?' · '+(info.machine?'自动字幕':'人工字幕'):'')+
        (info.always?' · 本站自动':info.automatic?' · 本标签自动':''):'自动查找视频已有字幕并预译。');
      put(privacy,pair?'只使用平台已有的中英字幕，无需请求翻译服务。':
        V.mode==='source'?'当前仅显示原文，切回双语或仅译文后可使用所选服务。':
        (always.checked?'本机记住选择。':'')+(TT?'仅将已有字幕发给':'优先用平台译轨，未匹配或迟到的字幕发给')+
        providers[provider.value]+'，不经 FT 后端，不保存字幕记录。');
      put(start,pair?'显示平台字幕':V.mode==='source'?'显示原文字幕':'开启字幕翻译');
      for(const [id,el] of choices)pressed(el,V.mode===id);
      const metrics=info.site?'平台译轨 '+info.targetRows+' 条':
        (info.platformRows?'平台匹配 '+info.platformRows+' 条 · 在线 '+info.sent+' 条':'提前译好 '+info.futureReady+' 条')+
        (info.restored?' · 已恢复 '+info.restored+' 次':'');
      put(extra,restored?'使用桌面语音翻译时，建议先在客户端停止，再恢复字幕。':
        state==='absent'?desktop:mismatch&&info.provider==='ft'?'请停止后从扩展弹窗选择正确的翻译方向。':
        V.mode==='source'?'仅显示原文，暂停发送新翻译请求。':
        active&&info.rows?'时间轴 '+info.rows+' 条 · '+metrics:!transcript.hidden?'只读到当前行。可用视频文字稿提前翻译后面的字幕。':
        active&&info.kind==='line'&&state==='ready'?'暂时只有当前行，正在查找完整时间轴。':'');
      help.hidden=state!=='absent';instruction.hidden=help.hidden||!details;put(help,details?'收起说明':'查看使用方法');
      put(alert,failure);
    }

    function reserve(){
      const width=layer.host.clientWidth;
      V.inset(expanded&&width>=680?panel.offsetWidth+14:0);
    }
    function anchor(v,surface){
      const player=FTCaptionState.root(v);
      const toolbar=TT?null:player.querySelector(B?'.bpx-player-control-bottom-right':
        '.ytp-right-controls-left')||(!B&&player.querySelector('.ytp-right-controls'));
      const fs=document.fullscreenElement;
      if(toolbar && (!fs||fs.contains(toolbar)) && toolbar.offsetHeight &&
         !player.matches('.ad-showing,.ad-interrupting')){
        const ref=toolbar.querySelector(B?':scope > .bpx-player-ctrl-quality':':scope > .ytp-subtitles-button');
        return {target:toolbar,ref,corner:false};
      }
      return {target:surface,ref:null,corner:true};
    }
    function detach() {
      launcher.host.remove();layer.host.remove();video=null;toggle(false);advice=false;
      clearTimeout(noticeTimer);
    }
    function sync(v) {
      const next=FTCore.locationKey(location.href);
      if(next!==key){
        detach();key=next;dismissed=false;recovered=false;auto.checked=always.checked=false;
        if(V.moving)V.move(false);
      }
      const surface=next&&v&&FTCaptionState.surface(v);
      if(!surface){if(video)detach();return;}
      video=v;
      if(layer.host.parentElement!==surface)surface.append(layer.host);
      const {target,ref,corner}=anchor(v,surface),host=launcher.host;
      if(host.parentElement!==target || ref && host.nextElementSibling!==ref)target.insertBefore(host,ref);
      if(host.dataset.placement!==(corner?'corner':'bar')){
        host.dataset.placement=corner?'corner':'bar';
        host.style.cssText=corner?
          'position:absolute!important;top:12px!important;right:14px!important;z-index:2147483602!important;display:block!important;width:38px!important;height:34px!important;pointer-events:auto!important;':
          'display:inline-flex!important;position:relative!important;align-items:center!important;justify-content:center!important;vertical-align:top!important;flex:0 0 auto!important;height:100%!important;min-height:28px!important;width:'+(B?'36':'42')+'px!important;pointer-events:auto!important;';
        open.classList.toggle('float',corner);
        for(const el of [panel,notice])el.classList.toggle('corner',corner);
      }
      panel.classList.toggle('slim',surface.clientHeight<500||surface.clientWidth<345);
      panel.classList.toggle('short',surface.clientHeight<440);
      reserve();
      render();
    }
    const lifecycle=new AbortController();
    document.addEventListener('pointerdown',e=>{
      if(!expanded || e.composedPath().some(n=>n===layer.host||n===launcher.host))return;
      toggle(false);
    },{capture:true,passive:true,signal:lifecycle.signal});
    document.addEventListener('keydown',e=>{
      if(!e.isTrusted||e.key!=='Escape'||!expanded&&!advice&&!V.moving)return;
      e.preventDefault();e.stopImmediatePropagation();
      if(expanded)toggle(false,true);else if(advice)dismiss();
      if(V.moving)V.move(false);
    },{capture:true,signal:lifecycle.signal});
    const unwatch=V.watch(render);
    function videoChanged(){
      dismissed=false;recovered=false;advice=false;details=false;clearTimeout(noticeTimer);
      if(V.moving)V.move(false);
    }
    return {sync,render,detach,videoChanged,dispose(){detach();unwatch();lifecycle.abort();}};
  }
  globalThis.FTVideoUI=Object.freeze({controls});
})();
