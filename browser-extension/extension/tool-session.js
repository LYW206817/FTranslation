/* 独立工具页由后台确认身份后再运行。换号时卸载整页，释放文件、画布与选区。 */
(() => {
  'use strict';
  let generation;
  const gate = document.getElementById('sessionGate');
  const main = document.querySelector('main');
  function lock() {
    main.hidden = true;
    main.inert = true;
    location.reload();
  }
  chrome.storage.onChanged.addListener((changes,area) => {
    if (area !== 'session' || !changes.ftAccount) return;
    if (generation !== changes.ftAccount.newValue?.generation) lock();
  });
  async function start() {
    const result = await chrome.runtime.sendMessage({op:'account-check'});
    if (!result?.ok) {
      gate.hidden = false;
      return;
    }
    generation = result.generation;
    globalThis.FTToolSession = Object.freeze({generation});
    const scripts = document.getElementById('toolScripts').content.querySelectorAll('script[src]');
    for (const source of scripts) {
      const script = document.createElement('script');
      script.async = false;
      script.type = source.type;
      script.src = source.getAttribute('src');
      await new Promise((resolve,reject) => {
        script.onload = resolve;
        script.onerror = reject;
        document.body.append(script);
      });
    }
    main.inert = false;
    main.hidden = false;
    function pulse() {
      if (!document.hidden) void chrome.runtime.sendMessage({op:'account-pulse',generation}).catch(() => {});
    }
    pulse();
    document.addEventListener('visibilitychange',pulse);
    setInterval(pulse,60000);
  }
  start().catch(() => {
    gate.hidden = false;
    gate.querySelector('p').textContent = '连接失败，请刷新页面重试。';
  });
})();
