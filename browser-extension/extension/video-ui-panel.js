/* Subtitle settings and notices rendered in the player's closed shadow tree. */
(() => {
  'use strict';
  const V=FTCaptionView,TT=!!globalThis.FTTikTok;
  const {node,put,pressed,button,icon,wave,actionButton,check,select,selectOptions,closeButton}=FTVideoUIElements;

  function addRange(container,sync,key,label,min,max,step,track=false){
    const row=node(container,'label',track?'':'range'),legend=track?node(row,'div','legend'):row;
    node(legend,'span','',label);
    const slider=node(track?node(row,'div','range'):row,'input'),value=node(legend,'output');
    slider.type='range';slider.min=min;slider.max=max;slider.step=step;slider.dataset.ftUi=key;
    row.htmlFor=slider.id=key;slider.setAttribute('aria-label',label);
    slider.oninput=e=>{if(e.isTrusted)V.set({[key]:Number(slider.value)},false);};
    slider.onchange=e=>{if(e.isTrusted)V.set({[key]:Number(slider.value)});};
    sync.push(p=>{
      slider.value=p[key];put(value,p[key]+'%');
      slider.setAttribute('aria-valuetext',value.textContent);
      slider.style.setProperty('--fill',(p[key]-min)*100/(max-min)+'%');
    });
  }

  function addColors(container,sync,key,label){
    const row=node(container,'div','palette');row.setAttribute('role','group');row.setAttribute('aria-label',label);
    const names={white:'白色',mint:'薄荷绿',yellow:'浅黄',blue:'浅蓝',peach:'珊瑚色'};
    for(const [value,color] of Object.entries(V.palette)){
      const el=button(row,key+'-'+value,'','',()=>V.set({[key]:value}));
      el.style.setProperty('--swatch',color);el.title=label+' · '+names[value];el.setAttribute('aria-label',el.title);
      sync.push(p=>pressed(el,p[key]===value));
    }
  }

  function appearance(parent,collapse) {
    const stage=node(parent,'div','preview');wave(stage);
    const preview=node(stage,'div','box');
    const src=node(preview,'span','src','A quiet morning.'),out=node(preview,'span','out','安静的清晨。');
    const sync=[];
    const tracks=node(parent,'div','tracks');
    for(const [key,label] of [['source','原文'],['target','译文']]){
      const track=node(tracks,'div');
      addRange(track,sync,key+'Size',label+'字号',70,170,5,true);
      addColors(track,sync,key+'Color',label+'颜色');
    }
    node(parent,'div','sep');
    addRange(parent,sync,'opacity','背景浓度',0,100,5);
    addRange(parent,sync,'position','字幕高度',5,85,1);
    const checks=node(parent,'div','checks');
    const reverse=check(checks,'reverse','译文在上',reverse=>V.set({reverse}));
    const outline=check(checks,'outline','文字阴影',outline=>V.set({outline}));
    const buttons=node(parent,'div','buttons');
    const move=actionButton(buttons,'move','move','move','移动字幕',()=>{
      V.move(!V.moving);if(V.moving)collapse();
    });
    actionButton(buttons,'reset','link','reset','恢复默认',V.reset);
    let lastPrefs,lastShown,lastMoving;
    return shown=>{
      const p=V.prefs;
      if(lastPrefs===p&&lastShown===shown&&lastMoving===V.moving)return;
      lastPrefs=p;lastShown=shown;lastMoving=V.moving;
      for(const update of sync)update(p);
      reverse.checked=p.reverse;outline.checked=p.outline;
      move.disabled=!shown&&!V.moving;pressed(move,V.moving);
      move.title=move.disabled?'有字幕显示时可移动':'开启后拖动字幕，松手即锁定，Esc 取消';
      put(move.lastElementChild,V.moving?'锁定字幕':'移动字幕');
      V.styleCaption(preview,src,out);
    };
  }

  const providers={microsoft:'微软翻译',google:'谷歌翻译',pair:'TikTok 平台双轨',ft:'FT 文本翻译'};
  const errors={
    'occupied':'当前播放器的字幕翻译已开启。',
    'video-use-popup':'当前选用 FT 官方翻译。请从扩展弹窗手动开启，或在这里选择微软或谷歌。',
    'transcript':'文字稿入口已变化，可尝试重新开启播放器原字幕。',
    'denied':'请回到视频所在的前台标签，重新选择服务。','page':'请打开视频详情页。',
    'off':'本次授权已失效，请重新开启。','reload':'请刷新视频页再试。',
    'language':'原字幕与所选语向不符，请停止后更换语向。','changed':'正在重新识别当前视频。',
    'video-language-provider':'所选服务不支持当前语向，请重新选择语言或翻译服务。',
    'no-track':'暂未读到可用字幕，可等待字幕加载或停止后重试。',
    'no-pair':'没有所选语言的双轨。可停止后选择在线翻译。','unsupported':'暂不支持这个字幕格式。',
    'track-read':'字幕文件读取失败，请检查网络和播放权限后重试。',
    'auth':'请从扩展图标重新登录 FT。','quota':'FT 翻译额度不足。','limit':'服务限流，已停止发送。',
    ...FTCore.accountErrors,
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
  const playbackPaused='已暂停播放';
  const languageName=code=>FTCore.languageLabel(code)||'自动识别';
  function status(info) {
    if((info.availability==='language'||info.error==='language')&&info.detected)
      return '检测到'+languageName(info.detected)+'字幕，当前原文为'+languageName(info.source);
    if(info.error&&info.error!=='no-track')return errors[info.error]||'翻译失败，已保留原文。';
    if(info.site&&info.rows&&info.display!=='source'){
      if(info.pairState==='checking')return '正在查找平台译轨';
      if(info.pairState==='missing')return '只有平台原轨';
      if(info.pairState==='unreadable')return '暂时无法读取平台译轨';
    }
    if(messages[info.availability])return messages[info.availability];
    if(info.source==='auto'&&!info.visible)return '正在识别原字幕语言';
    if(info.source&&info.source===info.target)return '原字幕已是所选语言';
    if(info.display==='source')return '仅显示原文';
    if(info.retrying)return '连接暂时中断，正在自动重试（'+info.retrying+'/2）';
    if(info.kind==='line')return '跟随当前字幕，译文可能稍迟';
    if(info.checkingPeer&&!info.busy&&!info.platformRows)return '正在核对平台双语字幕';
    if(info.busy)return '正在翻译字幕';
    if(info.paused)return playbackPaused;
    if(info.visible)return info.site||info.platformRows===info.rows&&info.rows?'正在显示平台双轨':'正在显示字幕';
    if(info.rows && info.index<0)return '当前没有对白';
    return '正在等待原字幕';
  }
  const desktop=FTCore.desktopCaptionHint;
  const guide='打开 Windows 客户端的「语音」页，选择系统声音。\n标准翻译先显示识别原文，一句话结束后给出译文。实时同传会边听边更新双语字幕。\n两种模式共用语音额度。「自动保存语音记录」默认开启，只在本机保存文本，不保存音频。不想留记录可先关闭开关，再自行点击开始。';

  function panelFrame(tree,{show,close,collapse}){
    // TikTok 的翻页按钮可位于播放器之外。只抬高用户主动打开的面板，保留站点按钮的位置和原有事件。
    const lift=TT&&typeof HTMLElement.prototype.showPopover==='function'&&CSS.supports('top:anchor(top)');
    let flyout;
    if(lift){
      node(tree,'div','bounds');
      flyout=node(tree,'div','flyout');flyout.popover='manual';
    }
    const panel=node(flyout||tree,'section','card');panel.hidden=true;
    panel.setAttribute('role','dialog');panel.setAttribute('aria-label','Fast Translation 视频字幕');
    const head=node(panel,'div','head');FTFloatBrand.logo(head);
    const nav=node(head,'div','nav');
    const general=button(nav,'translateTab','','',()=>show(false));
    general.setAttribute('aria-label','字幕翻译');
    node(general,'span','prefix','字幕');node(general,'span','','翻译');
    const customize=button(nav,'styleTab','','字幕样式',()=>show(true));
    wave(head,true);
    const theme=select(head,'theme','面板外观',{follow:'跟随扩展',light:'浅色',dark:'深色'});
    const x=closeButton(head,'close',close);
    const main=node(panel,'div','body'),styles=node(panel,'div','body');
    const refreshStyle=appearance(styles,collapse);
    return {panel,flyout,general,customize,theme,x,main,styles,refreshStyle};
  }

  function createForm(main,render){
    const form=node(main,'div','form');
    const source=select(form,'source','原文语言',{});
    const destination=select(form,'target','译文语言',{});
    FTLanguagePicker.attach(source,main);
    FTLanguagePicker.attach(destination,main);
    const options={microsoft:providers.microsoft,google:providers.google};
    if(TT)options.pair=providers.pair;
    const provider=select(form,'provider','翻译服务',options);
    const always=check(form,'always','自动翻译本站视频',render);
    const privacy=node(form,'div','sub');
    return {form,source,destination,provider,always,privacy};
  }

  function createActions(main,source,{get,run,selectMode,helpDetails}){
    const modes=node(main,'div','choices');modes.setAttribute('role','group');modes.setAttribute('aria-label','显示方式');
    const choices=Object.entries({dual:'双语',target:'仅译文',source:'仅原文'}).map(([id,name])=>
      [id,actionButton(modes,'mode-'+id,'','check',name,e=>selectMode(id,e))]);
    const extra=node(main,'div','detail'),alert=node(main,'div','detail error');alert.setAttribute('role','alert');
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
    const help=button(main,'help','link','查看使用方法',helpDetails);
    const desktopHint=check(main,'desktopHint','无字幕时提示桌面同传',desktopHint=>V.set({desktopHint}));
    desktopHint.parentElement.classList.add('desktop');
    const start=button(main,'start','primary','开启字幕翻译',e=>run(e,'video-start'));
    const instruction=node(main,'div','detail',guide);
    const stop=actionButton(main,'stop','secondary stop','stop','停止并清空字幕',e=>run(e,'video-stop'));
    return {choices,extra,alert,correct,native,transcript,resume,retry,supplement,supplementButtons,help,desktopHint,start,instruction,stop};
  }

  function createPanel(tree,actions,render){
    const frame=panelFrame(tree,actions);
    const {main}=frame;
    const summary=node(main,'div','summary');
    const label=node(summary,'div','status');label.setAttribute('role','status');
    const detail=node(summary,'div','sub');
    const form=createForm(main,render);
    return {...frame,summary,label,detail,...form,...createActions(main,form.source,actions)};
  }

  function createNotice(tree,{dismiss,more:showMore,run}){
    const notice=node(tree,'aside','card notice');notice.hidden=true;notice.setAttribute('aria-live','polite');
    const noticeHead=node(notice,'div','head');FTFloatBrand.logo(noticeHead);
    const heading=node(noticeHead,'div','brand',messages.absent);
    wave(noticeHead,true);
    closeButton(noticeHead,'dismiss',dismiss);
    const message=node(notice,'div','body');
    const note=node(message,'div','sub',desktop);
    const steps=node(message,'div','detail',guide);
    const actions=node(message,'div','buttons');
    const more=button(actions,'how','link','查看使用方法',showMore);
    const keep=button(actions,'continue','quiet','继续观看',()=>dismiss());
    const recover=button(actions,'recover','link','恢复字幕翻译',e=>run(e,'resume'));
    return {notice,heading,note,steps,more,keep,recover};
  }

  function renderLauncher({quick,launchBar},active,locked){
    quick.classList.toggle('on',active);
    quick.disabled=locked;
    const action=active?'关闭字幕翻译':'开启字幕翻译';
    const tip='Fast Translation · '+action+(launchBar.classList.contains('float')?' · 拖动可移动':'');
    if(quick.title!==tip){quick.title=tip;quick.setAttribute('aria-label','Fast Translation · '+action);}
  }

  function renderNotice({notice,heading,note,steps,more,keep,recover},restored,details,locked){
    if(!notice.hidden){
      put(heading,restored?messages.resume:messages.absent);
      put(note,restored?'若已在客户端开始语音翻译，建议先自行停止，以免重复翻译。':desktop);
      steps.hidden=restored||!details;more.hidden=restored;recover.hidden=!restored;
      put(more,details?'收起说明':'查看使用方法');put(keep,restored?'暂不恢复':'继续观看');
    }
    recover.disabled=locked;
  }

  function renderActions(view,info,locked,restored){
    const {form,source,destination,provider,always,stop,start,resume,retry,correct,
      native,transcript,supplement,supplementButtons,desktopHint}=view;
    const {active,availability:state}=info;
    desktopHint.checked=V.prefs.desktopHint;
    const pair=provider.value==='pair';
    form.hidden=active;stop.hidden=!active;start.hidden=active;resume.hidden=!restored;
    always.parentElement.hidden=pair;
    if(pair)always.checked=false;
    put(stop.lastElementChild,info.always?'停止并取消本站自动翻译':'停止并清空字幕');
    retry.hidden=!active||info.error!=='retry-paused'||V.mode==='source';
    const mismatch=state==='language'||info.error==='language';
    correct.hidden=!active||!mismatch||!info.detected||info.detected===info.source||info.provider==='ft'||
      !FTCore.supportsPair(info.provider,info.detected,info.targetExplicit?info.target:undefined);
    put(correct,'改用'+languageName(info.detected)+'原文');
    native.hidden=!active||!info.canLoadNative;
    transcript.hidden=!active||!info.canOpenTranscript||V.mode==='source';
    for(const [i,engine] of ['microsoft','google'].entries())
      supplementButtons[i].hidden=!FTCore.supportsPair(engine,info.source,info.target);
    supplement.hidden=!active||!info.site||!info.rows||V.mode==='source'||info.source===info.target||
      supplementButtons.every(button=>button.hidden)||
      !['missing','unreadable'].includes(info.pairState);
    for(const el of [stop,start,source,destination,provider,always,resume,retry,correct,native,transcript,...supplementButtons])
      el.disabled=locked;
    return {pair,mismatch};
  }

  function renderSettings(view,info,locked,details,failure){
    const {summary,label,detail,privacy,always,provider,start,choices,extra,transcript,help,instruction,alert}=view;
    const {active,availability:state}=info,restored=state==='resume';
    const {pair,mismatch}=renderActions(view,info,locked,restored);
    summary.hidden=!active;
    put(label,active?status(info):'');
    const warning=info.error||['absent','disabled','login','unreadable','language'].includes(state);
    label.dataset.state=warning?'warn':label.textContent===playbackPaused?'paused':'on';
    const service=info.platformRows?(info.platformAuto?'平台自动译轨':'平台人工译轨')+
      (info.platformRows<info.rows?' + '+(info.provider==='microsoft'?'微软':'谷歌')+'补译':''):providers[info.provider]||'字幕';
    const direction=languageName(info.source)+' → '+languageName(info.target);
    const scope=info.always?' · 本站自动':'';
    put(detail,active?service+' · '+direction+scope:'');
    detail.title=info.trackLocale&&!info.platformRows?(info.machine?'自动字幕':'人工字幕'):'';
    put(privacy,pair?'使用平台提供的原轨和所选语言的字幕。':
      V.mode==='source'?'当前仅显示原文，切回双语或仅译文后可使用所选服务。':
      (always.checked?'本机记住选择。':'')+(TT?'仅向'+providers[provider.value]+'发送已有字幕。':
        '优先用平台译轨，缺失或迟到时由'+providers[provider.value]+'补译。')+
      '\n不经 FT 后端，不保存字幕记录。');
    put(start,pair?'显示平台字幕':V.mode==='source'?'显示原文字幕':'开启字幕翻译');
    for(const [id,el] of choices)pressed(el,V.mode===id);
    const fallback=FTCore.videoDesktopFallback(info);
    put(extra,restored?'使用桌面语音翻译时，建议先在客户端停止，再恢复字幕。':fallback||(
      mismatch&&info.provider==='ft'?'请停止后从扩展弹窗选择正确的翻译方向。':
      active&&V.mode==='source'?'已暂停发送新的翻译请求。':
      info.tiktokCuePending?(info.visualSync?'正在等画面字幕出齐。':'正在等播放器的原字幕出齐。'):
      !transcript.hidden?'只读到当前行。可用视频文字稿提前翻译后面的字幕。':
      active&&info.kind==='line'&&state==='ready'?'暂时只有当前行，正在查找完整时间轴。':''));
    help.hidden=!fallback;instruction.hidden=help.hidden||!details;put(help,details?'收起说明':'查看使用方法');
    put(alert,failure);
  }

  function createPreferences({source,destination,provider,theme},themeTargets,render,clearFailure,applyDisplay){
    const preferencesKey='ftPopupPreferences';
    const languagesKey='ftVideoLanguages';
    const displayKey='ftPopupVideoDisplay';
    let providerRevision=0,languageRevision=0,displayRevision=0,listedProvider='';
    function refreshLanguages(requested=source.value,target=destination.value){
      if(provider.value!==listedProvider){
        listedProvider=provider.value;
        const sources=FTCore.languageOptions(listedProvider,'source').filter(([code])=>code!=='auto'&&code!=='zh');
        if(FTCore.supportsLanguage(listedProvider,'zh','source'))sources.push(['zh',FTCore.languages.zh]);
        selectOptions(source,[['auto','自动识别'],...sources.map(([code,lang])=>[code,lang.label])]);
        selectOptions(destination,[['','按原文匹配'],...FTCore.languageOptions(listedProvider,'target').map(([code,lang])=>[code,lang.label])]);
      }
      source.value=[...source.options].some(option=>option.value===requested)?requested:'auto';
      destination.value=target&&FTCore.supportsPair(listedProvider,source.value,target)?target:'';
      for(const option of destination.options)option.disabled=option.value===source.value;
    }
    function loadPreferred(raw){
      const id=raw?.providers?.video;
      provider.value=id==='google'?'google':'microsoft';
      refreshLanguages();
      render();
    }
    function loadLanguages(raw){
      const saved=FTCore.pair(raw?.source,raw?.target);
      refreshLanguages(saved?.source||'auto',raw?.target?saved?.target||'':'');render();
    }
    refreshLanguages('auto','');
    // 显式选择只影响播放器，不覆盖扩展的翻译服务和全局外观。跟随时交给 color-scheme 响应系统切换。
    const panelThemeKey='ftVideoPanelTheme';
    let appTheme='system',panelTheme='follow',themeRevision=0;
    function applyTheme(outer,value){
      appTheme=outer==='light'||outer==='dark'?outer:'system';
      panelTheme=value==='light'||value==='dark'?value:'follow';
      const resolved=panelTheme==='follow'?appTheme:panelTheme;
      for(const el of themeTargets)el.dataset.theme=resolved;
      theme.value=panelTheme;
      theme.title='面板外观 · '+theme.selectedOptions[0].textContent;
    }
    theme.onchange=e=>{
      const storage=chrome.storage?.local;
      if(!e.isTrusted||!chrome.runtime?.id||!storage)return;
      themeRevision++;
      applyTheme(appTheme,theme.value);
      const saving=panelTheme==='follow'?storage.remove(panelThemeKey):storage.set({[panelThemeKey]:panelTheme});
      saving.catch(()=>{theme.title='仅本次有效，外观未能保存';});
    };
    applyTheme();
    source.onchange=()=>{languageRevision++;clearFailure();refreshLanguages();render();};
    destination.onchange=()=>{languageRevision++;clearFailure();render();};
    provider.onchange=()=>{providerRevision++;clearFailure();refreshLanguages();render();};

    function observe(){
      chrome.storage.local.get([preferencesKey,panelThemeKey,languagesKey,displayKey]).then(values=>{
        if(!themeRevision)applyTheme(values[preferencesKey]?.theme,values[panelThemeKey]);
        if(!providerRevision)loadPreferred(values[preferencesKey]);
        if(!languageRevision)loadLanguages(values[languagesKey]);
        if(!displayRevision)applyDisplay(values[displayKey]);
      }).catch(()=>{});

      chrome.storage.onChanged.addListener(syncPreferences);
    }
    function syncPreferences(changes,area){
      if(area!=='local')return;
      const prefs=changes[preferencesKey],appearance=changes[panelThemeKey];
      if(appearance||prefs&&prefs.oldValue?.theme!==prefs.newValue?.theme){
        themeRevision++;
        applyTheme(prefs?prefs.newValue?.theme:appTheme,appearance?appearance.newValue:panelTheme);
      }
      if(prefs&&prefs.oldValue?.providers?.video!==prefs.newValue?.providers?.video){
        providerRevision++;loadPreferred(prefs.newValue);
      }
      if(changes[languagesKey]){languageRevision++;loadLanguages(changes[languagesKey].newValue);}
      if(changes[displayKey]){displayRevision++;applyDisplay(changes[displayKey].newValue||'dual');}
    }

    return {refreshLanguages,observe,dispose(){
      if(chrome.runtime?.id)chrome.storage?.onChanged?.removeListener(syncPreferences);
    }};
  }

  globalThis.FTVideoUIPanel=Object.freeze({createPanel,createNotice,renderLauncher,renderNotice,renderSettings,createPreferences,errors});
})();
