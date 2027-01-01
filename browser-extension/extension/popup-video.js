'use strict';
/* 字幕开关只管启停。展开、收起和选择默认显示方式都不会主动请求字幕。 */
const videoSource=$('videoDirection'),videoTarget=$('videoTarget');
const videoDisplayKey='ftPopupVideoDisplay';
const videoService=$('videoService');
let onlineLanguages=null,videoDisplay='dual',localPreview=false,platformPair=false,videoSession='';
const videoSite=()=>videoKey.split('/')[0];
const siteProvider=()=>video.siteProviders?.[videoSite()];
const selectedVideo=()=>videoOn()?video.provider:platformPair?'pair':localPreview?'ft':siteProvider()||provider('video');
function videoDefaults(prefs){
  const saved=prefs[videoLanguageKey],pair=saved&&LANG.pair(saved.source,saved.target);
  videoSource.value=pair?.source||'auto';
  videoTarget.value=pair?saved.target===undefined?'':pair.target:'zh';
  if(['dual','source','target'].includes(prefs[videoDisplayKey]))videoDisplay=prefs[videoDisplayKey];
  const site=videoKey.split('/')[0];
  if(['t','b','y'].includes(site)){
    const pref=prefs[FTPopupAccount.siteKey(site)];
    if(pref&&LANG.supportsPair(pref.provider,pref.source,pref.target)){
      videoSource.value=pref.source;videoTarget.value=pref.target||'';
      videoDisplay=pref.display;
    }
  }
}
function renderVideo(){
  const on=videoOn(),info=video.info,tt=videoKey.startsWith('t/');
  const id=selectedVideo(),local=id==='ft',pair=id==='pair';
  const supported=!!videoKey||on;
  toggle('videoMode',on);
  const hint=on?video.always?'停止当前字幕，保留本站自动开启':'停止视频字幕':
    supported?'开启视频字幕，使用'+name('video',id):'查看视频字幕支持范围';
  $('videoMode').title=hint;
  $('videoMode').setAttribute('aria-label',hint);
  const signature=on?[video.provider,video.source,video.target,video.followTarget,video.always,video.armed].join('|'):'';
  if(signature!==videoSession){
    videoSession=signature;
    if(on){
      videoSource.value=video.detectedAuto?'auto':video.source||'auto';
      videoTarget.value=video.followTarget?'':video.target;
    }
  }
  if(on)videoDisplay=info?.display||video.display||'dual';
  const platform=videoService.querySelector('option[value=pair]');
  platform.hidden=platform.disabled=!tt;
  if(videoService.value!==id)videoService.value=id;
  filterLanguages(videoSource,[id],'source',videoSource.value);
  if(videoTarget.value===videoSource.value)videoTarget.value='';
  filterLanguages(videoTarget,[id],'target',videoTarget.value,videoSource.value);
  $('autoRow').hidden=local||pair||!supported;
  $('videoAuto').checked=!!siteProvider();
  $('reload').hidden=tt||!videoKey||on||!reloadAvailable;
  message('videoHint',local?'FT 官方翻译使用共享额度。请指定原字幕语言，手动开启本次翻译。':'');
  const visual=!!info?.visualSync;
  const issue=on?subtitleIssue(info,local):'';
  const fallback=on?LANG.videoDesktopFallback(info,tt&&visual&&!video.visualRunning):'';
  message('videoIssue',[issue,fallback].filter(Boolean).join(' '));
  $('visualTools').hidden=!tt||!info?.active||!['google','microsoft'].includes(id)||info.site;
  const otherVisualSource=!!info?.source&&!['auto','en'].includes(info.source);
  const paused=visual&&!video.visualRunning;
  const unavailable=!visual&&otherVisualSource;
  $('visualSync').disabled=unavailable;
  const label=visual?'停止识别':'画面字幕';
  message('visualLabel',label);
  $('visualSync').title=unavailable?'仅支持英文画面字幕':visual?'关闭画面字幕识别':'识别视频画面中的英文字幕';
  $('visualSync').setAttribute('aria-label',$('visualSync').title);
  $('visualSync').querySelector('use').setAttribute('href',paused?'#i-close':'#i-scan');
  toggle('visualSync',visual);
  $('visualRetry').hidden=!paused||otherVisualSource;
  if(!$('visualConsent').hidden&&($('visualTools').hidden||otherVisualSource||visual&&!paused))closeExtra();
  const sites=page.sites;
  $('siteRules').hidden=!sites?.length;
  for(const code of ['y','b','t'])$('forget-'+code).hidden=!sites?.includes(code);
}
// 平台双轨可以使用在线服务不支持的语种。退出时恢复原服务的语向。
function switchVideoMode(enabled){
  if(enabled===platformPair)return;
  if(enabled)onlineLanguages=[videoSource.value,videoTarget.value];
  else if(onlineLanguages)[videoSource.value,videoTarget.value]=onlineLanguages;
  platformPair=enabled;
}
function saveVideoLanguages(){
  if(selectedVideo()==='pair')return;
  const value={source:videoSource.value};
  if(videoTarget.value)value.target=videoTarget.value;
  void chrome.storage.local.set({[videoLanguageKey]:value}).catch(()=>notice('无法保存字幕语向。'));
}
let reloadAvailable=false;
function beginVideo(reload=false,id=selectedVideo(),always=!!siteProvider(),revokeSite=false){
  const from=videoSource.value,to=videoTarget.value||undefined;
  if(!videoKey){
    notice('视频字幕支持 YouTube、哔哩哔哩和 TikTok。'+LANG.desktopCaptionHint,true);
    return;
  }
  if(id==='ft'&&from==='auto'){
    $('videoOptions').open=true;
    videoSource.focus();
    notice('请选择原字幕语言。',true);
    return;
  }
  if(!LANG.supportsPair(id,from,to)){notice(msg('video-language-provider'));return;}
  const direct=id!=='pair'&&id!=='ft';
  const params={kind:'video',source:from,target:to,site:id==='pair',provider:id==='pair'?'ft':id,reload,
    display:videoDisplay,always:direct&&always,revokeSite};
  reloadAvailable=false;
  return command('begin',params,()=>{
    videoSession='';
    localPreview=id==='ft'&&!!siteProvider();
    platformPair=id==='pair';
  });
}
async function changeVideoDisplay(mode){
  if(videoOn()&&!await command('popup-video-display',{display:mode}))return;
  videoDisplay=mode;
  renderSegments();
  void chrome.storage.local.set({[videoDisplayKey]:mode}).catch(()=>notice('无法保存字幕显示方式。'));
}
function changeSiteAuto(){
  const control=$('videoAuto'),enable=control.checked;
  control.checked=!!siteProvider();
  if(enable===control.checked||!videoKey)return;
  const id=selectedVideo(),active=videoOn();
  quick.confirm({trigger:control,title:enable?'自动翻译本站视频？':'关闭本站自动字幕？',
    hint:enable?'使用'+name('video',id)+'翻译'+(active?'以后打开的本站视频字幕。':'当前视频和以后打开的本站视频字幕。'):
      '移除本站自动开启记录，同时停止其他标签页由这条规则开启的字幕。',
    label:enable?'允许本站自动开启':'确认关闭',
    apply:()=>!active&&!enable?command('forget-site',{site:videoSite()}):beginVideo(false,id,enable,!enable)});
}
function changeVideoLanguage(){
  if(videoSource.value===videoTarget.value)videoTarget.value='';
  const id=selectedVideo();
  if(videoOn()&&!LANG.supportsPair(id,videoSource.value,videoTarget.value||undefined)){
    videoSession='';renderVideo();notice(msg('video-language-provider'));return;
  }
  notice('');saveVideoLanguages();
  if(videoOn())void beginVideo();
  else renderVideo();
}
videoSource.onchange=videoTarget.onchange=changeVideoLanguage;
$('videoAuto').onchange=changeSiteAuto;
videoService.onchange=()=>changeProvider('video',videoService.value,videoService);
$('videoMode').onclick=()=>{
  closeExtra();
  if(videoOn())return command(video.always?'popup-video-pause':'stop',{kind:'video'});
  return beginVideo();
};
$('reload').onclick=()=>beginVideo(true);
$('videoOptions').ontoggle=()=>{if($('videoOptions').open)closeExtra();};
$('visualSync').onclick=e=>{
  if(!e.isTrusted)return;
  if(!video.info?.visualSync){showConsent(e.currentTarget);return;}
  closeExtra();void command('visual-sync',{enabled:false});
};
$('visualRetry').onclick=e=>{if(e.isTrusted)showConsent(e.currentTarget);};
$('visualCancel').onclick=()=>closeExtra(true);
$('visualAllow').onclick=e=>{
  if(!e.isTrusted||$('visualConsent').hidden||$('visualTools').hidden)return;
  closeExtra();void command('visual-sync',{enabled:true});
};
for(const code of ['y','b','t']){
  $('forget-'+code).onclick=()=>{
    quick.dismiss();
    quick.confirm({trigger:$('settings'),title:'关闭本站自动字幕？',
      hint:'将移除 '+$('forget-'+code).textContent+' 的自动开启记录，并停止由此开启的字幕。',label:'确认关闭',
      apply:()=>command('forget-site',{site:code})});
  };
}
