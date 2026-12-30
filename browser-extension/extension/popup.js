'use strict';
const $=id=>document.getElementById(id);
const names={google:'谷歌在线翻译',microsoft:'微软在线翻译',ft:'FT 文本翻译',pair:'TikTok 双轨'};
const errors={
 auth:'请核对账号或重新登录。',quota:'FT 翻译额度不足。',denied:'当前操作未获授权。',limit:'服务请求受限，已停止发送。',conflict:'请求冲突，已停发。',
 format:'返回的条目与原文无法匹配，已保留原文并停发。',off:'本次授权已失效。',budget:'本机 FT 预览达到 1,800 字符上限。',
 'direct-budget':'本次直连已达到 24,000 字符的实验上限。',reload:'未连接到播放器，请刷新视频页再试。',page:'请在支持的页面操作。',injection:'这个页面不允许扩展读取，或当前标签授权已失效。',
 logout:'已在本机退出，服务端状态未确认。',bad:'内容超出支持范围，已保留原文。',unknown:'请求未完成，请核对当前状态。',network:'所选服务暂不可达，已保留原文。',
 'provider-denied':'服务拒绝了本次直连，已停止发送。','provider-http':'翻译服务暂不可用，已停止发送。',timeout:'翻译请求超时，已停发。',
 'no-track':'没有找到可读字幕。可在 Windows 客户端启用同传。','no-pair':'没有匹配的中英双轨，可改用字幕翻译。',
 language:'原字幕与所选语向不符。',changed:'视频已切换，请重新开启。'
};
const kinds={waiting:'正在等待原字幕',file:'播放器字幕文件',panel:'转写面板 · 段级同步',native:'原生字幕轨',line:'当前行 · 无法提前翻译',
 short:'字幕轨只有开头一项',vtt:'TikTok · 原轨预译',pair:'TikTok · 平台双轨',page:'网页双语已开启'};
let tab,lock=false,mode='page',latest=null,videoKey='',epoch=0;
const msg=key=>errors[key]||'服务未能完成本次翻译，已停发。';
const notice=s=>{$('alert').textContent=s||'';$('alert').hidden=!s;};
const send=(op,data={})=>chrome.runtime.sendMessage({op,tab:tab?.id,...data});
function setup(){
  const video=mode==='video',tt=videoKey.startsWith('t/');
  $('videoMode').disabled=lock||!videoKey;
  $('pageMode').setAttribute('aria-pressed',String(!video));
  $('videoMode').setAttribute('aria-pressed',String(video));
  const ftOption=$('provider').querySelector('[value="ft"]');
  ftOption.disabled=ftOption.hidden=!video;
  if(!video&&$('provider').value==='ft')$('provider').value='microsoft';
  const key=$('provider').value,direct=key!=='ft';
  const loginRequired=!direct&&!latest?.login;
  $('cost').textContent=direct?'直连 · 无需 FT 账号':'使用 FT 额度';
  $('privacy').textContent=direct?'将'+(video?'视频已有字幕':'屏幕及附近的网页正文')+'发送至'+names[key]+'，不经 FT 服务器。仅限测试，请勿处理敏感内容。':'使用本机 FT 预览网关，按文本额度计量，最多 1,800 个等价字符。';
  $('auth').hidden=!loginRequired;$('start').hidden=loginRequired;
  $('autoRow').hidden=!video||!direct;
  $('pairRun').hidden=!video||!tt;
  $('reload').hidden=!video||tt;
  $('run').textContent=video?'开启双语字幕':'翻译这个网页';
  $('run').disabled=lock||!FTCore.pageKey(tab?.url);
  $('help').textContent=!FTCore.pageKey(tab?.url)?'请打开普通网页。':video?
    (tt?'请在视频详情页使用。平台已有中英双轨时，可直接显示，无需在线翻译。':'请打开播放器原字幕。若只翻译当前行，可刷新重取字幕文件。'):
    '滚动时按需翻译。可一键还原正文，停发后不会自动转到其他服务。';
}
function render(a){
  latest=a;
  const ongoing=a.running||a.other||a.armed,info=a.info;
  $('choose').hidden=!!ongoing;$('progress').hidden=!ongoing;
  $('account').hidden=!a.login;
  if(!ongoing){setup();return;}
  const page=a.kind==='page';
  $('site').textContent=page?'网页双语':a.other?'另一标签页':videoKey.startsWith('b/')?'哔哩哔哩':videoKey.startsWith('t/')?'TikTok':videoKey.startsWith('y/')?'YouTube':'视频字幕';
  $('service').textContent=names[a.provider]||'翻译';
  $('live').className=info?.error?'problem':info?.active?'on':'';
  $('status').textContent=info?.error?'已停止发送':a.other||a.armed&&!a.autoHere?'其他标签页已授权':
    info?.active?(info.busy?'正在翻译':kinds[info.kind]||'等待字幕'):a.armed?'等待本站视频':'正在连接当前页面';
  $('figures').hidden=!info?.active;
  if(info?.active){
    $('rows').textContent=page?info.paints:info.rows;$('rowsLabel').textContent=page?'已显示段落':'时间项';
    $('pref').textContent=page?info.hits:info.site?info.targetRows:info.futureReady;
    $('prefLabel').textContent=page?'复用次数':info.site?'译文轨条目':'已预译条目';
    $('billed').textContent=a.provider==='ft'?info.chars:info.requests;
    $('billedLabel').textContent=a.provider==='ft'?'成功批字符':'成功批次';
  }
  $('hint').textContent=info?.error?msg(info.error):a.other||a.armed&&!a.autoHere?'一次只处理一个标签页。停止后再开启本页。':
    page?'只翻译原文区域，滚动时继续。还原后删除本页译文。':
    info?.kind==='waiting'&&!videoKey.startsWith('t/')?'请播放视频并打开原字幕。若网站要求登录，请先登录。无字幕时可用 Windows 客户端同传。':
    a.armed?'此标签页将在本站后续视频中自动开启。停止后撤销授权。':
    a.provider==='pair'?'仅使用平台提供的中英字幕。':'请打开原字幕。无字幕时可在 Windows 客户端启用同传。';
  $('stop').textContent=page?'还原网页并停止':'停止并清空字幕';
}
async function refresh(){
  if(lock||!tab)return;
  const stamp=++epoch;
  try {
    const a=await send('status');
    if(!lock&&stamp===epoch){if(!a?.ok)notice(msg(a?.error));else render(a);}
  } catch {notice('扩展连接中断，请重新打开弹窗。');}
}
async function command(op,params){
  if(lock)return;
  lock=true;epoch++;notice('');
  document.querySelectorAll('button,input,select').forEach(el=>el.disabled=true);
  try{const r=await send(op,params);if(!r?.ok)notice(msg(r?.error));}
  catch{notice(msg('unknown'));}
  finally{
    $('password').value='';lock=false;document.querySelectorAll('button,input,select').forEach(el=>el.disabled=false);
    await refresh();
  }
}
function begin(reload=false){
  const provider=$('provider').value;
  return command('begin',{source:$('direction').value,provider,kind:mode,reload,
      automatic:mode==='video' && provider!=='ft' && $('automatic').checked});
}
$('auth').onsubmit=e=>{e.preventDefault();void command('login',{email:$('email').value,password:$('password').value});};
$('pageMode').onclick=()=>{mode='page';notice('');setup();};
$('videoMode').onclick=()=>{if(videoKey){mode='video';notice('');setup();}};
$('provider').onchange=()=>{notice('');setup();};
$('logout').onclick=()=>command('logout');
$('pairRun').onclick=()=>command('begin',{source:'en',site:true});
$('stop').onclick=()=>{$('automatic').checked=false;return command('stop');};
$('run').onclick=()=>begin();
$('reload').onclick=()=>begin(true);
document.querySelector('main').hidden=true;
chrome.tabs.query({active:true,currentWindow:true}).then(async ([t])=>{
  tab=t;videoKey=FTCore.locationKey(tab?.url);mode=videoKey?'video':'page';
  await refresh();document.querySelector('main').hidden=false;
});
setInterval(refresh,1000);
