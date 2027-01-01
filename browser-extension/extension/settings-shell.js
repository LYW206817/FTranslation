/* 登录后，两条公开入口共用当前文档和侧栏。只装入扩展包内的固定模板，地址仅用于选栏目。 */
(() => {
  'use strict';
  const el = id => document.getElementById(id);
  const root = el('center');
  const accountEntry = location.pathname === '/account.html';
  const ui = FTAccountUI;
  let generation, observedGeneration, guest = false, locked = false, initial = {};

  function lock() {
    locked = true;
    root.hidden = root.inert = true;
    location.reload();
  }

  function installNavigation() {
    const nav = FTSettingsNav.mount(root);
    const account = root.querySelector('.details');
    const preferences = root.querySelector('.preference-page');
    let current;
    history.scrollRestoration = 'manual';
    function route(focus = false) {
      const onAccount = location.pathname === '/account.html';
      const fallback = onAccount ? 'usage' : new URLSearchParams(location.search).has('host') ? 'sites' : 'general';
      const item = nav.find(location.hash.slice(1));
      const next = item?.account === onAccount ? item : nav.find(fallback);
      if (locked || next === current) return;
      // 后退与前进不经过点击处理。上个面板的确认框不能带到新栏目。
      for (const dialog of document.querySelectorAll('dialog[open]')) dialog.close('cancel');
      for (const menu of document.querySelectorAll('.ft-language-menu:popover-open')) menu.hidePopover();
      const scrolled = window.scrollY !== 0;
      nav.select(next.id);
      if (current) el(current.id).hidden = true;
      current = next;
      account.hidden = !next.account;
      preferences.hidden = next.account;
      el(next.id).hidden = false;
      const title = el(next.account ? 'accountTitle' : 'panelTitle');
      title.textContent = next.label;
      document.title = next.label + ' · Fast Translation';
      void FTAccountPage.open(next.account ? next.id : null);
      FTSettingsPanels.open(next.account ? null : next.id);
      if (next.id === 'sites') void FTSitePanel.open();
      if (next.id === 'glossary') void FTTerms.load();
      if (next.id === 'pageFloat') void FTFloatPanel.open();
      if (scrolled) window.scrollTo(0,0);
      if (focus) title.focus({preventScroll:true});
    }
    root.addEventListener('click',event => {
      if (event.defaultPrevented || event.button || event.ctrlKey || event.metaKey || event.altKey || event.shiftKey) return;
      const link = event.target.closest('a[href]');
      if (!link || link.target || link.hasAttribute('download')) return;
      const next = nav.find(link.hash.slice(1));
      if (!next || link.href.split(/[?#]/,1)[0] !== chrome.runtime.getURL(next.account ? 'account.html' : 'options.html')) return;
      event.preventDefault();
      if (current === next) {
        nav.select(next.id);
        el(next.account ? 'accountTitle' : 'panelTitle').focus({preventScroll:true});
        window.scrollTo(0,0);
        return;
      }
      history.pushState(null,'',link.href);
      route(event.detail === 0 || !link.closest('nav'));
    });
    window.addEventListener('popstate',() => route(true));
    window.addEventListener('hashchange',() => route(true));
    root.hidden = root.inert = false;
    route();
  }

  async function mount(result) {
    // 初次核验或登录回包可能晚于另一个标签的退出或换号。
    if (observedGeneration !== undefined && observedGeneration !== result.generation) return lock();
    guest = false;
    generation = result.generation;
    globalThis.FTToolSession = Object.freeze({generation});
    if (accountEntry) {
      el('entry').hidden = true;
      el('accountForm').replaceChildren();
      root.classList.remove('guest');
      el('privacy').hidden = true;
      el('accountLoading').hidden = false;
    }
    root.hidden = root.inert = true;
    const other = accountEntry ? 'options.html' : 'account.html';
    const response = await fetch(chrome.runtime.getURL(other));
    if (!response.ok) throw Error('Missing settings template');
    const source = new DOMParser().parseFromString(await response.text(),'text/html');
    if (locked) return;
    const panel = source.querySelector(accountEntry ? '.preference-page' : '.details');
    root.append(document.importNode(panel,true));
    root.append(document.importNode(source.querySelector('dialog'),true));
    const template = (accountEntry ? source : document).getElementById('toolScripts');
    // 按声明顺序执行，同步发起资源读取。面板只在第一次进入时查询各自的数据。
    await Promise.all([...template.content.querySelectorAll('script[src]')].map(tag =>
      new Promise((resolve,reject) => {
        const script = document.createElement('script');
        script.async = false;
        script.src = chrome.runtime.getURL(tag.getAttribute('src'));
        script.onload = resolve;
        script.onerror = reject;
        document.body.append(script);
      })
    ));
    if (locked) return;
    if (accountEntry) el('accountLoading').hidden = true;
    FTAccountPage.mount(result);
    installNavigation();
  }

  function showGuest() {
    const hash = location.hash.slice(1);
    const privacy = hash === 'privacy';
    el('accountLoading').hidden = true;
    el('entry').hidden = privacy;
    root.hidden = !privacy;
    root.classList.toggle('guest',privacy);
    el('accountForm').replaceChildren();
    if (privacy) {
      document.title = '数据与隐私 · Fast Translation';
      el('accountTitle').textContent = '数据与隐私';
      el('privacy').hidden = false;
      return;
    }
    const mode = ['register','reset'].includes(hash) ? hash : 'login';
    ui.form(el('accountForm'),mode,(result,email) => {
      if (mode === 'reset') {
        initial = {email,note:'密码已重设，请使用新密码登录。'};
        location.hash = 'login';
        return;
      }
      history.replaceState(null,'','#usage');
      void mount(result).catch(() => failed());
    },initial);
    initial = {};
    document.title = el('accountForm').querySelector('h2').textContent + ' · Fast Translation';
  }
  function failed(result) {
    const gate = el(accountEntry ? 'accountLoading' : 'sessionGate');
    gate.hidden = false;
    if (accountEntry) {
      el('retryAccount').hidden = false;
      el('retryAccount').onclick = () => location.reload();
      const button = el('forgetAccount');
      const key = result?.localGeneration || generation;
      button.hidden = !key;
      button.onclick = async () => {
        button.disabled = el('retryAccount').disabled = true;
        const status = gate.querySelector('p');
        status.textContent = '正在退出本机登录…';
        const answer = await ui.send('logout',{generation:key});
        if (locked) return;
        if (answer.ok || answer.error === 'logout') {
          generation = undefined;
          guest = true;
          // 已清除本机凭据。远端未确认时保留提示，方便用户在其他设备管理会话。
          initial = answer.ok ? {} : {note:ui.error(answer)};
          history.replaceState(null,'','#login');
          showGuest();
        } else {
          status.textContent = answer.error === 'off' ? '账号状态已变更，请重试。' : ui.error(answer);
        }
        button.disabled = el('retryAccount').disabled = false;
      };
    }
    if (!accountEntry && result?.error === 'auth') return;
    gate.querySelector('p').textContent = result ? ui.error(result) : '连接失败，请刷新页面重试。';
  }
  chrome.storage.onChanged.addListener((changes,area) => {
    if (locked || area !== 'session' || !changes.ftAccount) return;
    const next = changes.ftAccount.newValue;
    observedGeneration = next?.generation ?? null;
    if (FTAccountPage.signingOut && !next) {
      root.hidden = root.inert = true;
      return;
    }
    if (generation) {
      if (generation === next?.generation) {
        FTAccountPage.changed(next);
        return;
      }
    } else if (!guest || !next || el('accountForm')?.querySelector('button[type=submit]:disabled')) return;
    // 换号与退出仍然销毁文档，不能跨身份复用已加载的数据和未提交的内容。
    lock();
  });
  window.addEventListener('hashchange',() => { if (guest && accountEntry) showGuest(); });
  async function start() {
    const result = await ui.send(accountEntry ? 'account-view' : 'account-check');
    if (observedGeneration && (result.error === 'auth' || result.signedIn === false)) return lock();
    if (!result.ok) {
      guest = result.error === 'auth';
      return failed(result);
    }
    if (!accountEntry || result.signedIn) return mount(result);
    guest = true;
    showGuest();
  }
  void start().catch(() => failed());
})();
