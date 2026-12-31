'use strict';
const $=id=>document.getElementById(id);

const errors={
 auth:'请核对账号或重新登录。',quota:'FT 翻译额度不足。',denied:'当前操作未获授权。',limit:'服务请求受限，已停止发送。',conflict:'请求冲突，已停发。',
 format:'服务回包无法读取，已保留原文。',off:'本次授权已失效。',budget:'本机 FT 预览达到 1,800 字符上限。',
 'direct-budget':'本次直连已达到 24,000 字符的实验上限。',reload:'未连接到播放器，请刷新视频页再试。',page:'请在支持的页面操作。',injection:'这个页面不允许扩展读取，或当前标签授权已失效。',
 'site-off':'站点规则已停用网页与输入框翻译，可在站点规则中修改。',
 'site-path':'当前路径不在翻译范围内，可在站点规则中修改。',
 'no-web-pdf':'网页内没有可读取的 PDF，可选「本地 PDF」。',
 'float-denied':'未授予站点访问权限，网页浮标保持关闭。',
 'float-permission':'Chrome 未能打开站点访问授权，请重试。',
 'page-connection':'网页脚本未能确认连接，请刷新这一个标签页后重试。',
 'provider-temporary':'翻译服务暂时未完成请求，请稍后重试。',
 logout:'已在本机退出，服务端状态未确认。',bad:'内容超出支持范围，已保留原文。',unknown:'请求未完成，请核对当前状态。',network:'所选服务暂不可达，已保留原文。',
 'provider-denied':'服务拒绝了本次直连，已停止发送。','provider-http':'翻译服务暂不可用，已停止发送。',timeout:'翻译请求超时，已停发。',
 'no-track':'暂未读到字幕，可等待播放器加载或稍后重试。','track-read':'读取字幕文件失败，请核对网络或播放权限。','unsupported':'暂不支持这个字幕格式。','no-pair':'没有匹配的中英双轨，可改用字幕翻译。',
 language:'原字幕与所选语向不符。',changed:'正在重新识别当前视频。'
};
const kinds={waiting:'正在查找已有字幕',catalog:'已读取字幕时间轴',file:'播放器字幕文件',panel:'转写面板 · 段级同步',native:'原生字幕轨',line:'当前行 · 无法提前翻译',
 short:'字幕轨只有开头一项',vtt:'TikTok · 原轨预译',pair:'TikTok · 平台双轨',page:'网页翻译已开启'};
let tab,videoKey='',lock=false,epoch=0,source='en',display='dual',lookupHint=false;
let page={},input={},video={};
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
const send=(op,data={})=>chrome.runtime.sendMessage({op,tab:tab?.id,...data});
const settings=FTPopupSettings.create({send,notify:notice,onClose:()=>{render();void refresh();}});
const provider=kind=>settings.provider(kind);
const name=(kind,id=provider(kind))=>id==='pair'?'TikTok 双轨':settings.serviceName(kind,id);
const toolsOnly=()=>page.running&&(page.info?.scope||page.scope)==='tools';
const videoOn=()=>!!(video.running||video.armed);
const toggle=(id,on)=>$(id).setAttribute('aria-pressed',String(!!on));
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
  $('from').textContent=source==='en'?'英语':'简体中文';
  $('to').textContent=source==='en'?'简体中文':'英语';
  $('swap').dataset.source=source;
  $('swap').disabled=!!page.running;
  $('swap').setAttribute('aria-label',page.running?'停止当前网页翻译后可更换方向':
    '交换翻译方向，当前为'+$('from').textContent+'翻译成'+$('to').textContent);
  $('run').hidden=!!full;
  $('run').disabled=!!blocked;
  $('runFast').hidden=!!full;
  $('runFast').disabled=!!blocked;
  $('stop').hidden=!full;
  $('lookup').disabled=!!blocked&&!page.running;
  toggle('lookup',page.running);
  $('lookup').setAttribute('aria-label',full?'查看随网页开启的划词翻译说明':tools?'关闭划词翻译':'开启划词翻译');
  message('help',blocked);
  const paused=$('pageDisplay').querySelector('[value=source]');
  paused.disabled=paused.hidden=!full;
  $('pageDisplay').disabled=!!blocked||!!full&&!info?.active;
  if(info?.active&&full)display=info.display||'dual';
  if(!full&&display==='source')display='dual';
  if($('pageDisplay').value!==display)$('pageDisplay').value=display;
  $('progress').hidden=!page.running;
  $('pageDetails').hidden=!page.running;
  const selected=name('page',page.running?page.provider:provider('page'));
  const next=name('page');
  message('privacy',blocked||full?'':tools?'划词使用'+selected+'，翻译此页将授权'+next+'。':
    '网页文字将发送至'+next);
  if(!page.running)return;
  const state=info?.error?'已停止发送':page.connection==='lost'?'网页连接未确认':
    !info?.active?'连接中':info.display==='source'?'仅原文，已暂停':info.busy?'翻译中':
    tools?'划词翻译已开启':'已显示 '+info.paints+' 段';
  message('pageStatus',selected+' · '+state);
  $('rows').textContent=info?.paints??0;
  $('hits').textContent=info?.hits??0;
  $('billed').textContent=info?.sentRequests??0;
  message('pageSending',info?.active?'固定译法命中 '+info.terms+' 次 · 已发送 '+info.sentUtf16+' 字符'+
    (info.reservedUtf16?' · 待发送 '+info.reservedUtf16+' 字符':''):'');
  message('pageHint',info?.error?msg(info.error):page.connection==='lost'?msg('page-connection'):
    info?.bodyMissing?'当前页面没有匹配的正文容器。':
    info?.skipped?info.skipped+' 段暂保留原文，其余段落继续翻译。':
    tools||lookupHint?'选中文字点「翻译」，或按住 Alt 指向段落。'+(full?'还原网页时一并关闭。':''):'');
}
function renderInput(){
  const on=!!input.running;
  toggle('inputMode',on);
  $('inputMode').disabled=!on&&!!siteBlock();
  $('inputMode').setAttribute('aria-label',on?'关闭输入翻译':'开启输入翻译，按快捷键后发送选区至'+name('input'));
  $('inputStatus').hidden=!on;
  if(!on)return;
  $('status').textContent=input.info?.error?'已停止送译':'当前标签已开启';
  const direction=input.source==='zh'?'中译英':'英译中';
  $('inputHint').textContent=' · '+name('input',input.provider)+' · '+direction+'。'+
    (input.info?.error?msg(input.info.error):(input.info?.previewOnly?'仅预览。':'')+
    '选中文字后按 Alt + Shift + I 预览，Esc 取消。');
}
function renderVideo(){
  const on=videoOn(),info=video.info,tt=videoKey.startsWith('t/');
  const id=on?video.provider:provider('video'),local=id==='ft';
  const supported=!!videoKey||on;
  toggle('videoMode',on);
  $('videoMode').classList.toggle('unavailable',!supported);
  const stopLabel=video.always?'停止并取消本站自动翻译':video.armed?'停止并取消本标签自动翻译':'停止视频字幕';
  const activeLabel=video.always?'管理本站自动字幕':stopLabel;
  $('videoMode').setAttribute('aria-label',on?activeLabel:supported?'开启视频字幕，使用'+name('video',id):'查看视频字幕支持范围');
  $('videoMode').title=on?activeLabel:'';
  $('videoOptions').hidden=!supported;
  $('videoSetup').hidden=on;
  $('videoProgress').hidden=!on;
  $('account').hidden=!page.login;
  const sites=on?video.sites:page.sites;
  $('siteRules').hidden=!sites?.length;
  for(const code of ['y','b','t'])$('forget-'+code).hidden=!sites?.includes(code);
  if(!supported)return;
  if(!on){
    const auto=$('videoDirection').options[0];
    auto.disabled=auto.hidden=local;
    if(local&&$('videoDirection').value==='auto')$('videoDirection').value=source;
    if(local)$('automatic').checked=$('always').checked=false;
    $('autoRow').hidden=local;
    $('autoLimit').hidden=!$('always').checked;
    $('start').hidden=local&&!page.login;
    $('auth').hidden=!$('start').hidden;
    $('pairRun').hidden=!tt;
    $('reload').hidden=tt;
    const count=$('always').checked?'本站自动':$('automatic').checked?'本标签 30 分钟':'当前视频';
    message('videoStatus','字幕选项 · '+name('video',id)+' · '+count);
    message('videoHint',local?'使用 FT 本机预览，按文本额度计量，最多 1,800 个等价字符。需播放器显示原字幕。':
      '仅将需要翻译的已有字幕发送至'+name('video',id)+'，不采集音频，不保存字幕历史。');
    return;
  }
  const availability=info?.availability;
  const runningState=({absent:'当前视频没有可用字幕',resume:'已重新读到字幕',disabled:'正在查找字幕轨道',
    login:'需要登录网站',ad:'广告期间暂停',playback:'视频无法播放',fullscreen:'全屏不支持自定义字幕',
    pip:'画中画期间暂停',language:'原字幕与语向不符',unsupported:'暂不支持该格式',unreadable:'暂未读到字幕'})[availability];
  const summary=runningState||(info?.error?'已停止发送':info?.display==='source'?'仅显示原文':
    info?.active?(info.busy?'正在翻译':kinds[info.kind]||'等待字幕'):video.armed?'等待本站视频':'正在连接播放器');
  const service=info?.platformRows&&info.platformRows===info.rows?'平台双轨':name('video',id);
  message('videoStatus',service+(video.always?' · 本站自动':video.armed?' · 本标签自动':'')+' · '+summary);
  message('videoHint',availability==='absent'?'可在 Windows 客户端选择「标准翻译」或「实时同传」。':
    availability==='resume'?'可在播放器 FT 面板恢复字幕翻译。':
    availability==='fullscreen'?'退出原生全屏后重试。':
    availability==='pip'?'回到网页后继续翻译。':
    availability==='language'&&info?.detected&&!local?'在播放器 FT 面板切换为'+(info.detected==='en'?'英译中':'中译英')+'。':
    info?.error?msg(info.error):info?.display==='source'?'已暂停新请求，可在播放器内切换显示方式。':
    info?.kind==='waiting'&&!tt?'请播放视频，并检查登录状态。':
    video.always?'停止后会取消本站自动翻译。':video.armed?'停止后会撤销本标签自动授权。':
    id==='pair'?'只显示平台提供的中英字幕。':'在播放器内点击 FT 可调整显示和字幕样式。');
  message('videoFigures',info?.active?'时间项 '+info.rows+' · '+
    (info.site?'译文轨 '+info.targetRows:info.platformRows?'平台匹配 '+info.platformRows:'已预译 '+info.futureReady)+
    ' · '+(local?'成功批字符 '+info.chars:'成功批次 '+info.requests):'');
  $('videoStop').textContent=stopLabel;
}
function render(){
  renderPage();
  renderInput();
  renderVideo();
}
async function refresh(){
  if(lock||!tab)return;
  const stamp=++epoch;
  try{
    const all=await Promise.all(FTServices.scenes.map(kind=>send('status',{kind})));
    if(lock||stamp!==epoch)return;
    const failed=all.find(item=>!item?.ok);
    if(!all.every(item=>item?.ok)){notice(msg(failed?.error));return;}
    const initial=!page.ok;
    [page,input,video]=all;
    if(page.running&&page.source)source=page.source;
    else if(initial&&input.running&&input.source)source=input.source;
    if(!page.running)lookupHint=false;
    render();
  }catch{
    if(stamp===epoch)notice('扩展连接中断，请重新打开弹窗。');
  }
}
async function command(op,params={},done){
  if(lock||settings.visible)return;
  lock=true;
  epoch++;
  notice('');
  $('home').inert=$('settings').disabled=$('pageDisplay').disabled=true;
  try{
    const result=await send(op,params);
    if(!result?.ok)notice(msg(result?.error),result?.error==='no-web-pdf');
    else done?.();
  }catch{notice(msg('unknown'));}
  finally{
    $('password').value='';
    lock=false;
    await refresh();
    $('home').inert=$('settings').disabled=false;
  }
}
function beginPage(scope,fast=false){
  const params={kind:'page',provider:provider('page'),source,scope,fast,display:scope==='tools'?'dual':display};
  const button=$(fast?'runFast':'run'),icon=button.querySelector('use');
  button.setAttribute('aria-busy','true');
  icon?.setAttribute('href','#i-loading');
  return command('begin',params).finally(()=>{
    button.setAttribute('aria-busy','false');
    icon?.setAttribute('href',fast?'#i-bolt':'#i-language');
  });
}
function beginVideo(reload=false){
  const id=provider('video');
  return command('begin',{kind:'video',source:$('videoDirection').value,provider:id,reload,
    automatic:id!=='ft'&&$('automatic').checked,always:id!=='ft'&&$('always').checked},
    ()=>{$('automatic').checked=$('always').checked=false;$('videoOptions').open=false;});
}
function stopVideo(){
  return command('stop',{kind:'video'},()=>{$('videoOptions').open=false;});
}
function more(show){
  if(show)$('videoOptions').open=false;
  $('tools').hidden=!show;
  $('more').setAttribute('aria-expanded',String(show));
}
$('more').onclick=()=>{notice('');more($('tools').hidden);};
$('settings').onclick=()=>{if(!lock)settings.open(page.pageSite);};
$('swap').onclick=()=>{
  source=source==='en'?'zh':'en';
  notice('');
  render();
};
$('pageDisplay').onchange=()=>{
  display=$('pageDisplay').value;
  if(page.running&&!toolsOnly())void command('page-display',{display});
};
$('run').onclick=()=>beginPage(settings.scope);
$('runFast').onclick=()=>beginPage(settings.scope,true);
$('stop').onclick=()=>command('stop',{kind:'page'});
$('floatToggle').onclick=()=>{
  if(page.floatEnabled||inlineTools.canLeave())void command('float-toggle-popup',{enabled:!page.floatEnabled});
};
$('lookup').onclick=()=>{
  if(!page.running)return beginPage('tools');
  if(toolsOnly())return command('stop',{kind:'page'});
  lookupHint=!lookupHint;
  renderPage();
};
$('inputMode').onclick=()=>input.running?command('input-stop'):
  command('input-begin',{source,provider:provider('input')});
$('videoMode').onclick=()=>{
  if(video.always){
    $('videoOptions').open=true;
    $('videoStop').focus();
    return;
  }
  if(videoOn())return stopVideo();
  if(!videoKey){notice('请在 YouTube、哔哩哔哩或 TikTok 的视频页面使用字幕。');return;}
  if(provider('video')==='ft'){
    $('videoOptions').open=true;
    ($('auth').hidden?$('videoRun'):$('email')).focus();
    return;
  }
  return beginVideo();
};
$('videoRun').onclick=()=>beginVideo();
$('videoStop').onclick=stopVideo;
$('automatic').onchange=()=>{if($('automatic').checked)$('always').checked=false;renderVideo();};
$('always').onchange=()=>{if($('always').checked)$('automatic').checked=false;renderVideo();};
$('reload').onclick=()=>beginVideo(true);
$('pairRun').onclick=()=>command('begin',{kind:'video',source:'auto',provider:'ft',site:true});
$('auth').onsubmit=e=>{e.preventDefault();void command('login',{email:$('email').value,password:$('password').value});};
$('logout').onclick=()=>command('logout');
for(const code of ['y','b','t'])$('forget-'+code).onclick=()=>command('forget-site',{site:code});
$('pdfLocal').onclick=()=>inlineTools.canLeave()&&command('pdf-open',{tab:undefined,opener:tab.id});
$('pdfWeb').onclick=()=>inlineTools.canLeave()&&command('pdf-open');
$('imageOcr').onclick=()=>inlineTools.canLeave()&&command('ocr-open');
document.addEventListener('keydown',event=>{
  if(event.key!=='Escape'||lock)return;
  if(!inlineTools.back()&&!settings.escape()){
    if(!$('tools').hidden){more(false);$('more').focus();}
    else if($('videoOptions').open)$('videoOptions').open=false;
    else return;
  }
  event.preventDefault();
});
async function init(){
  $('settings').disabled=$('pageDisplay').disabled=true;
  try{
    [tab]=await chrome.tabs.query({active:true,currentWindow:true});
    if(!tab)throw Error('tab');
    videoKey=FTCore.locationKey(tab.url);
    await settings.load();
    await refresh();
    if(!page.ok)throw Error('status');
    $('settings').disabled=false;
    $('home').hidden=false;
    const poll=async()=>{
      if(!settings.visible&&!inlineTools.visible&&!lock)await refresh();
      setTimeout(poll,1000);
    };
    setTimeout(poll,1000);
  }catch{notice('无法加载当前标签或翻译偏好，请重新打开弹窗。');}
}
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
    trigger=link;
    position=$('home').scrollTop;
    $('popupHeader').hidden=$('home').hidden=true;
    $('toolView').hidden=false;
    $('openFullTool').href=link.href;
    $('toolTitle').textContent={glossary:'固定译法',pageFloat:'网页浮标',siteQuick:'站点规则'}[pane];
    for(const section of document.querySelectorAll('.tool-content>section'))section.hidden=section.id!==pane;
    if(pane==='siteQuick')showSite();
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
    link.focus({preventScroll:true});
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
  for(const link of [$('openFullTool'),$('advancedSite')]){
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
void init();
