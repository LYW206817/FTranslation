(() => {
  'use strict';

  if (!['/', '/index.html'].includes(location.pathname) || !['http:', 'https:'].includes(location.protocol) ||
      navigator.doNotTrack === '1' || navigator.globalPrivacyControl || !crypto.randomUUID) return;

  const channels = {
    baidu: ['baidu.com'], bing: ['bing.com'], google: ['google.com', 'google.com.hk', 'google.cn'],
    sogou: ['sogou.com'], github: ['github.com'], bilibili: ['bilibili.com', 'b23.tv'],
    wechat: ['weixin.qq.com', 'wechat.com'], zhihu: ['zhihu.com'], douyin: ['douyin.com'],
    xiaohongshu: ['xiaohongshu.com', 'xhslink.com'], weibo: ['weibo.com', 'weibo.cn'], qq: ['qq.com'],
  };

  // 在浏览器内归类，引荐路径、搜索词和自定义参数值都不进入统计请求。
  function channel() {
    const tag = new URLSearchParams(location.search).get('utm_source')?.toLowerCase();
    if (Object.hasOwn(channels, tag)) return tag;
    if (!document.referrer) return 'direct';
    const host = new URL(document.referrer).hostname;
    const matches = (name) => host === name || host.endsWith('.' + name);
    if (host === location.hostname || matches('ftranslation.cn')) return 'direct';
    return Object.keys(channels).find((name) => channels[name].some(matches)) || 'other';
  }

  function system() {
    const ua = navigator.userAgent;
    if (/Android/.test(ua)) return 'android';
    if (/iPhone|iPad|iPod/.test(ua) || (/Macintosh/.test(ua) && navigator.maxTouchPoints > 1)) return 'ios';
    if (/Windows/.test(ua)) return 'windows';
    if (/Macintosh/.test(ua)) return 'mac';
    if (/Linux/.test(ua)) return 'linux';
    return 'other';
  }

  const source = channel();
  const device = system();
  const key = 'ft-site-day';
  function record(kind) {
    try {
      // 多标签共用当日随机值，不可用时宁可漏计，也不把每次点击当成新访客。
      const day = Math.floor((Date.now() + 8 * 3600000) / 86400000);
      const saved = localStorage.getItem(key);
      let visitor;
      if (saved?.startsWith(day + ':')) visitor = saved.split(':')[1];
      else {
        visitor = crypto.randomUUID();
        localStorage.setItem(key, day + ':' + visitor);
      }
      // 下载会离开页面，异步发送且不重试；不携带 Cookie 或本页查询参数。
      fetch('/api/v1/site/events', {
        method: 'POST', credentials: 'omit', mode: 'same-origin', referrerPolicy: 'origin',
        keepalive: true, headers: { 'Content-Type': 'application/json' },
        body: JSON.stringify({ visitor, source, device, kind }),
      }).catch(() => {});
    } catch {
      // 浏览器隐私模式可能禁止读写存储，不能影响演示、复制或安装包原始链接。
    }
  }

  function viewed() {
    if (document.visibilityState !== 'visible') return;
    document.removeEventListener('visibilitychange', viewed);
    record('view');
  }
  document.addEventListener('visibilitychange', viewed);
  viewed();

  function clicked(event) {
    if (!event.isTrusted || event.defaultPrevented || (event.type === 'auxclick' && event.button !== 1)) return;
    const target = event.target.closest('a, button');
    if (!target) return;
    if (target.matches('a.download-option[href$=".exe"]')) record('download');
    else if (target.matches('a[href="#download"]')) record('intent');
    else if (target.matches('a[href="#speech"]')) record('speech');
    else if (target.matches('.history-toggle[aria-expanded="true"]')) record('full');
    else if (target.matches('.copy-site')) record('copy');
  }
  document.addEventListener('click', clicked);
  document.addEventListener('auxclick', clicked);
})();
