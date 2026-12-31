/* Evidence from the selected player only. Missing controls and timeouts never assert absence. */
(() => {
  'use strict';
  const B=location.hostname==='www.bilibili.com',TT=globalThis.FTTikTok;
  const q=(el,s)=>el?.querySelector(s);
  const visible=n=>n?.checkVisibility({opacityProperty:true,visibilityProperty:true}) && n.offsetWidth>0 && n.offsetHeight>0;
  const hint=n=>[n?.getAttribute('aria-label'),n?.title,n?.getAttribute('data-title-no-tooltip'),n?.textContent].filter(Boolean).join(' ');
  const unavailable=/(?:no (?:subtitles|captions)(?: available)?|(?:subtitles|closed captions|captions)(?: are)? (?:unavailable|not available)|(?:暂无|没有|无)(?:可用的?)?字幕|字幕(?:暂不提供|不可用)|沒有可用字幕|無字幕)/i;
  const requiresLogin=/(?:sign in to (?:confirm|watch)|please log in|登录后|请先登录|登入後|請先登入)/i;
  const hasTextTrack=v=>Array.from(v.textTracks||[]).some(t=>['subtitles','captions'].includes(t.kind));
  const root=v=>TT?TT.cardOf(v):v?.closest(B?'#bilibili-player':'#movie_player');
  function interruption(v) {
    if(!v || B || TT)return '';
    if(root(v)?.matches('.ad-showing,.ad-interrupting'))return 'ad';
    return document.pictureInPictureElement===v?'pip':'';
  }
  function surface(v) {
    const player=root(v);
    const el=B?v?.closest('.bpx-player-video-area')||player:player;
    const fs=document.fullscreenElement;
    if (!el || fs===v || fs && !fs.contains(v))return null;
    return fs && el.contains(fs)?fs:el;
  }
  // Bilibili can portal the menu outside the player. Only use that fallback if no local switch exists.
  const disabled=v=>TT?false:B?!!q(q(root(v),'.bpx-player-ctrl-subtitle-close-switch')?root(v):document,
    '.bpx-player-ctrl-subtitle-close-switch.bpx-state-active'):
    q(root(v),'.ytp-subtitles-button')?.getAttribute('aria-pressed')==='false';

  function state(t,text) {
    const v=t.video,p=root(v);
    if (!p || document.hidden)return 'waiting';
    const ad=q(p,'.bpx-player-video-ad video');
    if (p.matches('.ad-showing,.ad-interrupting') || visible(ad)&&!ad.ended&&!ad.paused)return 'ad';
    const fault=q(p,B?'.bpx-player-error-action,.bpx-player-error-wrap':'.ytp-error,.yt-playability-error-supported-renderers');
    if (visible(fault))return requiresLogin.test(hint(fault))?'login':'playback';
    if (v.error)return 'playback';
    if(['login','playback'].includes(t.catalogState))return t.catalogState;
    if (v.readyState<2 || v.seeking || v.ended)return 'waiting';
    if (!surface(v))return 'fullscreen';
    if (t.problem && t.problem!=='no-track')return 'error';
    if (TT) {
      if(t.source!=='auto' && t.trackLanguage && t.source!==t.trackLanguage)return 'language';
      if (t.rows.length)return 'ready';
      if(text)return 'ready';
      if(!t.ttError)return 'waiting';
      if(hasTextTrack(v))return 'unreadable';
      if (t.ttAvailability==='absent')return 'absent';
      return t.ttError==='unsupported'?'unsupported':'unreadable';
    }
    const cc=q(p,B?'.bpx-player-ctrl-subtitle':'.ytp-subtitles-button');
    const none=B?q(cc,'.bpx-player-ctrl-subtitle-nolan'):cc;
    const unlogin=q(cc,'.bpx-player-ctrl-subtitle-language-unlogin-content');
    if (visible(unlogin))t.loginNotice=unlogin;
    if (t.rows.length || !t.loginNotice?.isConnected || !disabled(v) && text)t.loginNotice=null;
    const readable=t.rows.length || text || hasTextTrack(v) || t.kind==='short' ||
      q(p,'track[kind="captions"],track[kind="subtitles"]') ||
      (B?Array.from(cc?.querySelectorAll('.bpx-player-ctrl-subtitle-language-item:not(.bpx-player-ctrl-subtitle-close-switch)')||[]).some(visible):
        document.querySelector('transcript-segment-view-model,ytd-transcript-segment-renderer'));
    if (!t.rows.length && (visible(unlogin) || unlogin && t.loginNotice===unlogin ||
      !B && requiresLogin.test(hint(cc)) && !text))return 'login';
    // Hidden Bilibili placeholder elements are present even on videos with captions.
    // YouTube can hide the CC button when its label explicitly says captions are unavailable.
    const explicit=none && unavailable.test(hint(none)) &&
      (B?visible(none):none.getAttribute('aria-disabled')==='true'||none.disabled||visible(none));
    if (t.catalogState==='loading' && !readable)return 'waiting';
    if (t.kind==='short')return 'short';
    if (explicit && !readable && !t.catalogState)return 'absent';
    if (disabled(v) && !(t.direct && t.kind==='catalog')){
      if(['unreadable','empty'].includes(t.catalogState))return 'unreadable';
      return t.catalogState==='loading'?'waiting':'disabled';
    }
    if (t.source!=='auto' && t.detected && t.detected!==t.source)return 'language';
    if (t.rows.length || text)return 'ready';
    return performance.now()-t.born>10000?'unreadable':'waiting';
  }

  // Confirm the same signal twice, with enough separation to outlive control replacement.
  // Once confirmed, require a fresh user gesture to resume even when a track arrives late.
  function update(t,text) {
    const result=state(t,text);
    if (result==='absent') {
      t.absentSince??=performance.now();
      if (performance.now()-t.absentSince>=900)t.suspended=true;
    } else t.absentSince=null;
    if (t.suspended && (result==='ready' || !B && !TT && result==='unreadable' &&
      t.catalogState==='empty' && !t.nativeTried))return 'resume';
    if (result==='absent')return t.suspended?'absent':'waiting';
    return result;
  }
  globalThis.FTCaptionState=Object.freeze({root,surface,disabled,update,interruption});
})();
