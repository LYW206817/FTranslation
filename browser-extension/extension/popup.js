'use strict';
const $=id=>document.getElementById(id);
document.documentElement.toggleAttribute('data-compact',screen.availHeight<690);

const errors={
 auth:'请核对账号或重新登录。',quota:'FT 翻译额度不足。',denied:'当前操作未获授权。',limit:'服务请求受限，已停止发送。',conflict:'请求冲突，已停发。',
 format:'服务回包无法读取，已保留原文。',off:'本次授权已失效。',...FTCore.accountErrors,
 reload:'未连接到播放器，请刷新视频页再试。',page:'请在支持的页面操作。',injection:'这个页面不允许扩展读取，或当前标签授权已失效。',
 'site-off':'站点规则已停用网页与输入框翻译，可在站点规则中修改。',
 'site-path':'当前路径不在翻译范围内，可在站点规则中修改。',
 'no-web-pdf':'网页内没有可读取的 PDF，可选「本地 PDF」。',
 'float-denied':'未授予站点访问权限，网页浮标保持关闭。',
 'float-permission':'Chrome 未能打开站点访问授权，请重试。',
 'visual-denied':'请授权读取当前 TikTok 标签页画面。',
 'capture-start':'暂时无法读取当前标签页画面。可重新授权或关闭画面同步。',
 'capture-permission':'请授权读取当前 TikTok 标签页画面。',
 'capture-page':'请在当前 TikTok 标签页开启微软或谷歌视频字幕翻译。',
 'capture-off':'画面读取已结束，可重新授权当前标签页。',
 'language-provider':'当前服务不支持所选语向。请更换语言，或在翻译服务设置里选择支持的服务。',
 'video-language-provider':'当前字幕语向超出所选服务范围。请选择该服务支持的源语言和译文语言。',
 'page-connection':'网页脚本未能确认连接，请刷新这一个标签页后重试。',
 'page-changed':'页面或视频已切换，请重新打开扩展并确认翻译。',
 'provider-temporary':'翻译服务暂时未完成请求，请稍后重试。',
 logout:'已在本机退出，服务端状态未确认。',bad:'内容超出支持范围，已保留原文。',unknown:'请求未完成，请核对当前状态。',network:'所选服务暂不可达，已保留原文。',
 'provider-denied':'所选翻译服务拒绝了请求，已停止发送。','provider-http':'翻译服务暂不可用，已停止发送。',timeout:'翻译请求超时，已停发。',
 'no-track':'暂未读到字幕，可等待播放器加载或稍后重试。','track-read':'读取字幕文件失败，请核对网络或播放权限。','unsupported':'暂不支持这个字幕格式或语种。','no-pair':'所选语向没有匹配的平台双轨，可改用在线字幕翻译。',
 language:'原字幕与所选语向不符。',changed:'正在重新识别当前视频。'
};
const LANG=FTCore;
const pageLanguageKey='ftPageLanguages',videoLanguageKey='ftVideoLanguages';
const startupTimeout=3000;
let tab,openedTarget,videoKey='',lock=false,epoch=0,source='en',target='zh',display='dual';
let readingDefault=FTServices.reading();
let page={},input={},video={};
function fillLanguageSelect(id,role,defaultOption,engine){
  const select=$(id);
  select.querySelector('option[data-startup]')?.remove();
  const options=document.createDocumentFragment();
  if(defaultOption)options.append(new Option(defaultOption.label,defaultOption.value));
  for(const [code,language] of LANG.languageOptions(engine,role))options.append(new Option(language.label,code));
  select.append(options);
  FTLanguagePicker.attach(select);
}
fillLanguageSelect('pageSource','source',{label:'自动识别',value:'auto'});
fillLanguageSelect('pageTarget','target');
fillLanguageSelect('videoDirection','source',{label:'自动识别',value:'auto'});
fillLanguageSelect('videoTarget','target',{label:'按原字幕选择',value:''});
function filterLanguages(select,providers,role,selected,excluded=''){
  const signature=providers.join(',')+'|'+selected+'|'+excluded;
  if(select.dataset.languageFilter===signature)return;
  select.dataset.languageFilter=signature;
  const allowed=new Set(providers.flatMap(id=>LANG.languageOptions(id,role).map(([code])=>code)));
  for(const option of select.options){
    const code=option.value;
    const supported=code===''||allowed.has(code)||code==='auto'&&providers.some(id=>LANG.supportsLanguage(id,code,role));
    // 切换服务后保留已选语向，等用户主动选择支持的项，当前入口不会悄悄换语种。
    option.hidden=!supported&&code!==selected;
    option.disabled=!supported||!!excluded&&code===excluded;
  }
  if(select.value!==selected)select.value=selected;
}
const directionLabel=(from,to=LANG.defaultTarget(from))=>from==='en'&&to==='zh'?'英译中':
  from==='zh'&&to==='en'?'中译英':LANG.languageLabel(from)+' → '+LANG.languageLabel(to);
const msg=key=>errors[key]||'服务未能完成本次翻译，已停发。';
function message(id,text){
  const el=$(id);
  if(el.textContent!==text)el.textContent=text;
  el.hidden=!text;
}
function notice(text,hint=false){
  $('alert').classList.toggle('hint-only',hint);
  message('alert',text||'');
}
async function snapshotTarget(active) {
  const route=FTCore.pageKey(active.url,true);
  if(!route)return null;
  try {
    const [document]=await chrome.scripting.executeScript({target:{tabId:active.id,frameIds:[0]},
      injectImmediately:true,func:()=>location.href});
    if(!document?.documentId||FTCore.pageKey(document.result,true)!==route)return null;
    const key=FTCore.locationKey(document.result);
    const player=key?await chrome.tabs.sendMessage(active.id,{op:'popup-media'},
      {documentId:document.documentId}).catch(()=>null):null;
    return {documentId:document.documentId,route,key,media:player?.media};
  }catch{return null;}
}
async function send(op,data={}){
  const message={op,tab:tab?.id,generation:FTPopupAccount.generation,...data};
  if(op==='begin'||op==='input-begin')
    message.opened=openedTarget;
  return chrome.runtime.sendMessage(message);
}
const settings=FTPopupSettings.create({send,notify:notice,onClose:()=>{render();void refresh();}});
const provider=kind=>settings.provider(kind);
const name=(kind,id=provider(kind))=>id==='pair'?'TikTok 双轨':settings.serviceName(kind,id);
const pageService=$('pageService');
for(const kind of ['page','video']){
  const select=$(kind+'Service');
  const choices=FTServices.choices(kind);
  if(kind==='video')choices.push({id:'pair',name:'TikTok 平台双轨'});
  for(const item of choices){
    const option=new Option(kind==='page'&&item.id==='ft'?'FT 官方翻译 · 共享额度':item.name,item.id);
    if(CSS.supports('appearance','base-select')&&item.id!=='pair')option.prepend(FTPopupSettings.mark(item.id));
    select.add(option);
  }
}
const toolsOnly=()=>page.running&&(page.info?.scope||page.scope)==='tools';
const videoOn=()=>!!(video.running||video.armed);
const toggle=(id,on)=>$(id).setAttribute($(id).role==='switch'?'aria-checked':'aria-pressed',String(!!on));
function siteBlock(){
  if(!FTCore.pageKey(tab?.url))return '请打开普通网页。';
  if(page.pageSite?.rule.mode==='off')return msg('site-off');
  if(page.pageSite?.pathBlocked)return msg('site-path');
  return '';
}
function renderPage(){
  const blocked=siteBlock(),tools=toolsOnly(),full=page.running&&!tools,info=page.info;
  const site=page.pageSite;
  $('siteName').textContent=site?.host||'全部站点';
  $('siteSettings').href=site?'options.html?host='+encodeURIComponent(site.host):'options.html';
  $('pdfWeb').hidden=!/^https?:\/\//.test(tab?.url||'');
  $('floatToggle').disabled=!page.ok;
  toggle('floatToggle',page.floatEnabled);
  const pageProviders=[...new Set([activeProvider('page'),activeProvider('input')])];
  filterLanguages($('pageSource'),pageProviders,'source',source);
  filterLanguages($('pageTarget'),pageProviders,'target',target);
  if($('pageSource').value!==source)$('pageSource').value=source;
  if($('pageTarget').value!==target)$('pageTarget').value=target;
  $('swap').dataset.source=source;
  $('swap').disabled=source==='auto';
  $('swap').setAttribute('aria-label',
    source==='auto'?'手动选择原文语言后可交换':'交换翻译方向，当前为'+directionLabel(source,target));
  $('run').hidden=!!full;
  $('run').disabled=!!blocked;
  $('runFast').hidden=!!full;
  $('runFast').disabled=!!blocked;
  $('stop').hidden=!full;
  $('lookup').disabled=!!blocked&&!page.running;
  toggle('lookup',page.lookup);
  $('lookup').setAttribute('aria-label',page.lookup?'关闭划词翻译':'开启划词翻译');
  message('help',blocked);
  if($('pageScope').value!==settings.scope)$('pageScope').value=settings.scope;
  $('pageScope').title=settings.scope==='site'?'站点默认 · '+(site?.rule.scope==='main'?'正文优先':'整页翻译'):'网页翻译范围';
  const paused=$('pageDisplay').querySelector('[value=source]');
  paused.disabled=paused.hidden=!full;
  $('pageDisplay').disabled=!!blocked||!!full&&!info?.active;
  if(full)display=info?.display||page.display||'dual';
  if(!full&&display==='source')display='dual';
  if($('pageDisplay').value!==display)$('pageDisplay').value=display;
  const selected=name('page',page.running?page.provider:provider('page'));
  $('stop').title=full?'还原网页，停止使用'+selected:'';
  const service=activeProvider('page');
  if(pageService.value!==service)pageService.value=service;
  message('privacy',blocked?'':(full?'本页使用':'网页文字将发送至')+name('page',service)+
    (service==='ft'?'，使用账号共享额度。':'，不消耗 FT 额度。'));
  pageService.title=$('privacy').textContent;
  $('lookup').title=(page.lookup?'关闭':'开启')+'划词翻译 · '+selected;
  const readingHint=!page.running?'':info?.error?msg(info.error):page.connection==='lost'?msg('page-connection'):
    info?.bodyMissing?'当前页面没有匹配的正文容器。':
    info?.skipped?'部分段落未能翻译，已保留原文。':'';
  const canUseScreenshot=full&&!blocked&&info?.active&&display!=='source'&&!info.bodyMissing&&
    (info.error?LANG.translationUnavailable(info.error):info.skipped>0);
  const quotaIssue=page.running&&['quota-day','quota-month','quota'].includes(info?.error);
  const anchor=full?$('help'):$('lookup');
  if(anchor.nextElementSibling!==$('pageNotice'))anchor.after($('pageNotice'));
  $('pageNotice').hidden=!readingHint;
  $('checkUsage').hidden=!quotaIssue;
  const summary=info?.error==='quota-day'?'本设备今日额度不足。':
    info?.error==='quota-month'?'本期共享额度不足。':'FT 翻译额度不足。';
  message('pageHint',quotaIssue?summary+'已保留原文。':
    canUseScreenshot?readingHint+'可在 Windows 客户端手动使用「截图翻译」。':readingHint);
}
function renderInput(){
  const on=!!input.running;
  toggle('inputMode',on);
  $('inputMode').disabled=!on&&!!siteBlock();
  $('inputMode').setAttribute('aria-label',on?'关闭输入框翻译':'开启输入框翻译，点翻译或按快捷键后发送选区至'+name('input'));
  $('inputStatus').hidden=!on;
  message('inputError',on&&input.info?.error?'输入框翻译已停止。'+msg(input.info.error):'');
  if(!on){
    $('inputMode').title='开启输入框翻译 · '+name('input');
    $('inputMode').removeAttribute('aria-describedby');
    return;
  }
  const detail=' · '+name('input',input.provider)+' · '+directionLabel(input.source,input.target)+
    (input.info?.previewOnly?' · 仅预览':'');
  $('inputMode').title='关闭输入框翻译'+detail;
  $('inputMode').setAttribute('aria-describedby','inputStatus');
  message('status',input.info?.error?'已停止送译':'当前标签已开启');
  message('inputHint',detail);
}
function subtitleIssue(info,local){
  if(info?.error&&info.error!=='no-track')return msg(info.error);
  if(info?.availability==='language'&&info.detected&&!local)
    return '请在播放器的字幕设置里将原字幕语言改为'+LANG.languageLabel(info.detected)+'。';
  return ({
    absent:'当前视频没有可用字幕。',resume:'原字幕已恢复，可在播放器的字幕设置里继续翻译。',
    login:'请先登录视频网站再试。',playback:'视频暂时无法播放。',fullscreen:'请退出原生全屏后重试。',
    pip:'请回到网页后继续翻译。',language:'原字幕与所选语向不符。',
    unsupported:'暂不支持这个字幕格式。',unreadable:'暂未读到字幕，请检查播放权限。'
  })[info?.availability]||(info?.error?msg(info.error):'');
}
function render(){
  renderPage();
  renderInput();
  renderVideo();
  renderSegments();
  const quota=[page,input,video].some(item=>['quota-day','quota-month','quota'].includes(item.info?.error));
  $('openBalance').toggleAttribute('data-refused',quota);
}
async function withStartupDeadline(work){
  let timer;
  try{
    return await Promise.race([work,new Promise((_,reject)=>{
      timer=setTimeout(()=>reject(Error('startup-timeout')),startupTimeout);
    })]);
  }finally{clearTimeout(timer);}
}
async function refresh(startup=false,prefetched,locked=false){
  if(lock&&!locked||!tab)return false;
  const stamp=++epoch;
  try{
    const statuses=prefetched??Promise.all(FTServices.scenes.map(kind=>send('status',{kind,summary:startup})));
    const all=await (startup?withStartupDeadline(statuses):statuses);
    if(lock&&!locked||stamp!==epoch||!all)return false;
    const failed=all.findIndex(item=>!item?.ok);
    if(failed!==-1){
      if(!startup)notice(msg(all[failed]?.error));
      return false;
    }
    const initial=startup||!page.ok;
    [page,input,video]=all;
    if(initial)settings.scope=page.running&&page.scope!=='tools'?page.scope:page.pageSite?.rule.host?'site':readingDefault.scope;
    const current=page.running?page:initial&&input.running?input:null;
    const activePair=current&&LANG.pair(current.source,current.target);
    if(activePair)({source,target}=activePair);
    render();
    return true;
  }catch{
    if(!startup&&stamp===epoch)notice('扩展连接中断，请重新打开弹窗。');
    return false;
  }
}
function blockActions(value){
  lock=value;
  $('home').inert=$('settings').disabled=$('shortcuts').disabled=value;
  // 已打开的快捷设置保持原位。等待写入时禁止重复切换。
  for(const sheet of document.querySelectorAll('.sheet'))sheet.inert=value;
  if(value){epoch++;notice('');}
}
async function command(op,params={},done){
  if(lock||settings.visible)return false;
  blockActions(true);
  try{
    const result=await send(op,params);
    if(!result?.ok){
      if(result?.error==='reload')reloadAvailable=true;
      notice(msg(result?.error),result?.error==='no-web-pdf');
      return false;
    }
    done?.();
    return true;
  }catch{notice(msg('unknown'));return false;}
  finally{
    await refresh(false,null,true);
    blockActions(false);
  }
}
function beginPage(scope,fast=false,id=page.running?page.provider:provider('page')){
  if(!LANG.supportsPair(id,source,target)){notice(msg('language-provider'));return;}
  const params={kind:'page',provider:id,source,target,scope,fast,display:scope==='tools'?'dual':display,
    lookup:scope==='tools'||!!page.lookup};
  const button=$(fast?'runFast':'run'),icon=button.querySelector('use');
  button.setAttribute('aria-busy','true');
  icon?.setAttribute('href','#i-loading');
  return command('begin',params).finally(()=>{
    button.setAttribute('aria-busy','false');
    icon?.setAttribute('href',fast?'#i-bolt':'#i-language');
  });
}
function beginInput(id=provider('input'),from=source,to=target){
  if(!LANG.supportsPair(id,from,to)){notice(msg('language-provider'));return;}
  return command('input-begin',{source:from,target:to,provider:id});
}
function closeExtra(restore=false){
  if(!$('visualConsent').hidden)quick.dismiss(restore);
}
function showConsent(trigger){quick.show('visualConsent',trigger);}
const quick=FTPopupQuick;
$('shortcuts').onclick=()=>{closeExtra();quick.show('shortcutGuide',$('shortcuts'));};
$('settings').onclick=()=>{
  if(lock)return;
  if(settings.visible){settings.open();return;}
  closeExtra();notice('');
  quick.show('quickSettings',$('settings'));
};
$('advanced').onclick=()=>{quick.dismiss();settings.open(page.pageSite);};
$('more').onclick=()=>quick.show('tools',$('settings'));
function activeProvider(kind){
  if(kind==='video')return selectedVideo();
  const state=kind==='page'?page:input;
  return state.running?state.provider:provider(kind);
}
function renderSegments(){
  quick.draw({page:activeProvider('page'),input:activeProvider('input'),video:activeProvider('video'),
    theme:settings.theme,display:videoDisplay});
}
async function savePreference(kind,id){
  const focus=document.activeElement.closest('select')||document.activeElement;
  blockActions(true);
  try{return await settings.choose(kind,id);}
  catch{notice('未能保存设置，请重试。');return false;}
  finally{
    blockActions(false);render();
    if(focus?.offsetWidth&&(document.activeElement===document.body||focus.contains(document.activeElement)))
      focus.focus({preventScroll:true});
  }
}
function changeProvider(kind,id,trigger){
  if(lock||settings.visible)return;
  const prior=activeProvider(kind);
  if(trigger?.tagName==='SELECT')trigger.value=prior;
  if(prior===id)return;
  const caption=kind==='video',writing=kind==='input';
  const current=caption?video:writing?input:page;
  const active=caption?videoOn():current.running;
  const from=caption?videoSource.value:current.source;
  const to=caption?videoTarget.value||undefined:current.target;
  const local=id==='ft',platform=id==='pair';
  const savedSite=caption&&siteProvider();
  const updateSite=savedSite&&!local&&!platform&&id!==savedSite;
  if(active&&!LANG.supportsPair(id,from,to)){
    notice(msg(caption?'video-language-provider':'language-provider'));
    return;
  }
  const apply=async()=>{
    if(!active&&updateSite&&!await command('popup-site-provider',{site:videoSite(),previous:savedSite,provider:id}))return;
    if(!platform&&!await savePreference(kind,id))return;
    if(caption){
      localPreview=local&&!!savedSite;
      switchVideoMode(platform);
    }
    if(!active){render();return;}
    // 用户确认后才重新发出当前入口的授权，不重启其余入口。
    if(caption)return beginVideo(false,id);
    if(writing)return beginInput(id,from,to);
    return beginPage(current.scope||settings.scope,false,id);
  };
  if(!active){
    if(updateSite)quick.confirm({trigger:trigger||$('settings'),title:'更改本站字幕服务？',
      hint:'以后打开本站视频时，将使用'+name(kind,id)+'翻译字幕。',label:'切换服务',apply});
    else void apply();
    return;
  }
  const paused=!writing&&!caption&&display==='source';
  const retranslating=caption||!writing&&!toolsOnly()&&!paused;
  const receiving=name(kind,id);
  let hint=paused?'网页将保持仅原文。恢复翻译后，待译内容将发送至'+receiving+'。':platform?'将停用在线字幕翻译，仅显示视频平台已有的双语字幕。':
    retranslating?(caption?'当前视频的已有字幕':'当前页待译内容')+'将发送至'+receiving+'重新翻译。':
      '只在下次点「翻译」时，将选中文字发送至'+receiving+'。';
  if(local)hint+='将使用 FT 账号的共享额度。';
  if(savedSite)hint+=local||platform?'本站原有的自动翻译设置将保留。':
    '以后本站自动开启的字幕也将使用'+receiving+'。';
  quick.confirm({trigger:trigger||$('settings'),title:'改用'+receiving+'？',hint,
    label:retranslating&&!platform?'切换并重译':'切换服务',apply});
}
pageService.onchange=()=>changeProvider('page',pageService.value,pageService);
quick.bind((kind,value)=>{
  if(kind==='display')void changeVideoDisplay(value);
  else if(kind==='theme')void savePreference(kind,value);
  else changeProvider(kind,value);
});
$('pageScope').onchange=()=>{
  settings.scope=$('pageScope').value;
  if(page.running&&!toolsOnly())void beginPage(settings.scope);
  else renderPage();
};
$('swap').onclick=()=>{
  [source,target]=[target,source];
  savePageLanguages();
};
function savePageLanguages(){
  if(page.running&&!LANG.supportsPair(page.provider,source,target)){
    source=page.source;target=page.target;render();notice(msg('language-provider'));return;
  }
  notice('');
  void chrome.storage.local.set({[pageLanguageKey]:{source,target}}).catch(()=>notice('无法保存翻译语向。'));
  render();
  if(page.running)void beginPage(page.scope);
}
$('pageSource').onchange=()=>{
  const next=$('pageSource').value;
  if(next===target)target=source==='auto'?LANG.defaultTarget(next):source;
  source=next;savePageLanguages();
};
$('pageTarget').onchange=()=>{
  const next=$('pageTarget').value;
  if(next===source)source=target;
  target=next;savePageLanguages();
};
$('pageDisplay').onchange=()=>{
  display=$('pageDisplay').value;
  if(page.running&&!toolsOnly())void command('page-display',{display});
};
$('run').onclick=e=>beginPage(settings.scope,e.shiftKey);
$('runFast').onclick=()=>{quick.dismiss();void beginPage(settings.scope,true);};
$('stop').onclick=()=>page.lookup?beginPage('tools'):command('stop',{kind:'page'});
$('floatToggle').onclick=()=>{
  if(page.floatEnabled||inlineTools.canLeave())void command('float-toggle-popup',{enabled:!page.floatEnabled});
};
$('lookup').onclick=()=>{
  if(!page.running)return beginPage('tools');
  if(toolsOnly())return command('stop',{kind:'page'});
  return command('page-lookup',{enabled:!page.lookup});
};
$('inputMode').onclick=()=>input.running?command('input-stop'):beginInput();
$('pdfLocal').onclick=()=>inlineTools.canLeave()&&command('pdf-open',{tab:undefined,opener:tab.id});
$('pdfWeb').onclick=()=>{quick.dismiss();if(inlineTools.canLeave())void command('pdf-open');};
$('imageOcr').onclick=()=>inlineTools.canLeave()&&command('ocr-open');
document.addEventListener('keydown',event=>{
  if(event.defaultPrevented||event.key!=='Escape'||lock)return;
  // Chrome 工具栏会把未消费的 Esc 交给宿主窗口。先取消当前选择，保留表单和焦点。
  const picker=CSS.supports('appearance','base-select')&&document.querySelector('select:open');
  if(picker){
    event.preventDefault();
    // 原生选择层没有 hidePicker。把同一控件放回原位会关闭选择层，不会提交选项。
    picker.after(picker);
    picker.focus({preventScroll:true});
    return;
  }
  if(!inlineTools.back()&&!settings.escape()){
    if($('videoOptions').open){$('videoOptions').open=false;$('videoOptions').querySelector('summary').focus();}
    else return;
  }
  event.preventDefault();
});
async function init(prefetched){
  $('home').setAttribute('aria-busy','true');
  $('startupStatus').textContent='正在连接 Fast Translation…';
  $('retryStartup').hidden=true;
  try{
    const [active,prefs]=await withStartupDeadline(Promise.all([
      prefetched?.active??chrome.tabs.query({active:true,currentWindow:true}).then(([tab])=>tab),
      chrome.storage.local.get([FTServices.key,FTServices.readingKey,pageLanguageKey,videoLanguageKey,videoDisplayKey,...['t','b','y'].map(FTPopupAccount.siteKey)])
    ]));
    tab=active;
    if(!tab)throw Error('tab');
    // 记录弹窗打开时的文档和当前播放器。轮询状态不替换本次操作的目标。
    const snapshot=withStartupDeadline(snapshotTarget(tab)).catch(()=>null);
    videoKey=FTCore.locationKey(tab.url);
    settings.load(prefs[FTServices.key]);
    readingDefault=FTServices.reading(prefs[FTServices.readingKey]);
    display=readingDefault.display;
    const pagePrefs=prefs[pageLanguageKey];
    const pagePair=pagePrefs&&LANG.pair(pagePrefs.source,pagePrefs.target);
    ({source,target}=pagePair||{source:'en',target:'zh'});
    videoDefaults(prefs);
    // 网页脚本或后台启动较慢时仍显示弹窗，并在首轮状态超时后允许原处重试。
    if(!await refresh(true,prefetched?.statuses))throw Error('status');
    openedTarget=await snapshot;
    $('settings').disabled=$('shortcuts').disabled=false;
    $('home').inert=false;
    $('home').removeAttribute('aria-busy');
    $('startup').hidden=true;
    const poll=async()=>{
      if(!settings.visible&&!inlineTools.visible&&!lock)await refresh();
      setTimeout(poll,1000);
    };
    // 主界面先按后台的授权状态显示，详细计数和播放器信息后台补齐。
    setTimeout(poll,0);
  }catch{
    $('home').removeAttribute('aria-busy');
    $('startupStatus').textContent='暂时无法加载扩展，请重试。';
    $('retryStartup').hidden=false;
    $('startup').hidden=false;
  }
}
$('retryStartup').onclick=()=>{void init();};
/* 同一个弹窗里的工具详情。关闭详情后回到触发条目，不丢掉尚未提交的译法。 */
const inlineTools=(()=>{
  let trigger=null,context=null,position=0,busy=false;
  const inherited=()=>!!context?.rule.host&&context.rule.host!==context.host;
  function siteChanged(){
    if(!context||inherited())return false;
    const rule=context.rule;
    return $('quickAllow').checked!==(rule.mode!=='off')||$('quickPreview').checked!==(rule.input==='preview')||
      $('quickScope').value!==rule.scope;
  }
  function siteCanLeave(){
    if(busy)return false;
    if(!siteChanged())return true;
    $('quickStatus').className='error';
    $('quickStatus').textContent='本站规则有改动，请先保存或撤销。';
    return false;
  }
  function canLeave(){
    if(!siteCanLeave())return false;
    const pending=FTTerms.pending();
    if(!pending)return true;
    notice('请先在「固定译法」保存或取消'+(pending==='en'?'英译中':'中译英')+'草稿。');
    return false;
  }
  function siteControls(){
    const locked=inherited()||!$('quickAllow').checked;
    $('quickScope').disabled=$('quickPreview').disabled=locked;
    $('quickReset').hidden=!siteChanged();
    $('quickStatus').textContent='';
  }
  function showSite(){
    context=page.pageSite;
    const rule=context.rule;
    $('quickHost').textContent=context.host;
    $('quickStatus').textContent='';
    $('quickAllow').checked=rule.mode!=='off';
    $('quickPreview').checked=rule.input==='preview';
    $('quickScope').value=rule.scope;
    $('quickSave').hidden=$('quickAllow').disabled=inherited();
    $('quickNote').textContent=inherited()?'此处沿用 '+rule.host+' 的规则。请在完整设置中管理。':
      (context.pathBlocked?'当前路径已被排除。':rule.bodySelectors?.length?'已指定正文区域。':'')+
      '完整设置可以限定路径与页面区域。修改规则会停止受影响的翻译。';
    siteControls();
  }
  function present(link){
    if(lock||trigger||settings.visible)return;
    const pane=link.dataset.pane;
    if(pane==='siteQuick'&&!page.pageSite){void expand(link);return;}
    if(quick.visible)quick.dismiss(false);
    trigger=link;
    position=$('home').scrollTop;
    $('popupHeader').hidden=$('home').hidden=true;
    $('toolView').hidden=false;
    $('openFullTool').hidden=pane==='readingSaved';
    if(link.href)$('openFullTool').href=link.href;
    $('toolTitle').textContent={glossary:'固定译法',pageFloat:'网页浮标',siteQuick:'站点规则',readingSaved:'本机收藏'}[pane];
    for(const section of document.querySelectorAll('.tool-content>section'))section.hidden=section.id!==pane;
    if(pane==='siteQuick')showSite();
    if(pane==='readingSaved')void quick.saved(send);
    if(pane==='glossary')void FTTerms.load(source);
    if(pane==='pageFloat')void FTFloatPanel.refresh();
    $('toolTitle').focus({preventScroll:true});
    document.querySelector('.tool-content').scrollTop=0;
    notice('');
  }
  function back(){
    if(!trigger)return false;
    if(!siteCanLeave())return true;
    const link=trigger;
    trigger=context=null;
    $('toolView').hidden=true;
    $('home').hidden=$('popupHeader').hidden=false;
    $('home').scrollTop=position;
    $('readingSaved').replaceChildren();
    if(link.closest('#tools'))quick.show('tools',$('settings'));
    (link.offsetWidth?link:$('settings')).focus({preventScroll:true});
    notice('');
    void refresh();
    return true;
  }
  async function expand(link){
    if(!canLeave())return;
    const target=new URL(link.href);
    if(target.origin!==location.origin||target.pathname!=='/options.html')return;
    try{
      await chrome.tabs.create({url:target.href,openerTabId:tab.id});
      window.close();
    }catch{notice('未能打开完整设置，请重新打开弹窗。');}
  }
  for(const link of document.querySelectorAll('[data-pane]')){
    link.onclick=e=>{e.preventDefault();present(link);};
  }
  for(const link of [$('openFullTool'),$('advancedSite'),$('allSettings')]){
    link.onclick=e=>{e.preventDefault();void expand(link);};
  }
  $('toolBack').onclick=back;
  $('quickRule').onchange=siteControls;
  $('quickReset').onclick=()=>{showSite();$('quickAllow').focus();};
  $('quickRule').onsubmit=async e=>{
    e.preventDefault();
    if(busy||!context||inherited())return;
    busy=$('quickRule').inert=$('toolBack').disabled=true;
    const site={host:context.host,before:context.rule,mode:$('quickAllow').checked?'manual':'off',
      scope:$('quickScope').value,input:$('quickPreview').checked?'preview':'replace'};
    let result;
    try{
      result=await settings.saveSite(site);
      if(result?.ok)await refresh();
    }
    catch{result=null;}
    finally{busy=$('quickRule').inert=$('toolBack').disabled=false;}
    if(!result?.ok){
      $('quickStatus').className='error';
      $('quickStatus').textContent=result?.error==='stale'?'规则已更新，返回后再试。':'未能保存规则，请重试。';
      return;
    }
    if(page.pageSite?.host===site.host)showSite();
    $('quickStatus').className='saved';
    $('quickStatus').textContent='已保存本站规则。';
  };
  $('glossary').addEventListener('input',()=>notice(''));
  $('glossary').addEventListener('click',()=>notice(''));
  return {back,canLeave,get visible(){return !!trigger;}};
})();
