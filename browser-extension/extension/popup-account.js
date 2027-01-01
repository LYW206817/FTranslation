/* 快捷栏先使用当前登录快照，后台核对用量。凭据轮换不会打断用户正在操作的面板。 */
const FTPopupAccount = (() => {
  'use strict';
  const el = id => document.getElementById(id);
  const ui = FTAccountUI;
  let current, pending = false;
  function show(view) {
    current = view;
    const {account,usage} = view;
    const name = (account.displayName || account.email).trim();
    const button = el('accountButton');
    button.textContent = Array.from(name)[0]?.toUpperCase() || 'FT';
    button.title = name + ' · 账号与额度';
    button.hidden = false;
    el('planLabel').textContent = ui.planName(account.plan);
    const daily = usage.remainingDailyChars;
    const monthly = usage.remainingMonthlyChars;
    el('balanceText').textContent = '本期剩余 ' + ui.number.format(monthly) +
      (daily == null ? ' 字符' : '  ·  今日剩余 ' + ui.number.format(daily));
    el('openBalance').dataset.low = String(monthly === 0 || daily === 0);
    el('openBalance').title = '查看共享额度和本设备用量';
  }
  async function sync() {
    if (pending || !current) return;
    pending = true;
    const result = await ui.send('account-sync',{generation:current.generation});
    pending = false;
    if (result.ok) show(result);
    else if (result.error === 'auth' || result.error === 'off') location.reload();
    else {
      el('balanceText').textContent = '用量更新失败，点击查看账号';
      el('openBalance').title = ui.error(result);
    }
  }
  async function start() {
    const view = await ui.send('account-view');
    if (!view.ok) {
      el('startupStatus').textContent = ui.error(view);
      el('retryStartup').hidden = false;
      el('retryStartup').onclick = () => location.reload();
      el('openAccountPage').hidden = false;
      el('openAccountPage').onclick = () => void ui.open();
      el('startup').hidden = false;
      return null;
    }
    if (!view.signedIn) {
      document.body.dataset.account = 'guest';
      el('home').hidden = true;
      el('popupLogin').hidden = false;
      ui.form(el('popupLogin'),'login',() => location.reload());
      return false;
    }
    show(view);
    // 快捷栏和独立设置页共用浮标与固定译法面板，两者都把操作绑定到打开时的账号。
    globalThis.FTToolSession = Object.freeze({generation:view.generation});
    document.body.dataset.account = 'ready';
    el('accountButton').onclick = el('openBalance').onclick = el('checkUsage').onclick = () => void ui.open('#usage');
    el('manageAccount').onclick = () => void ui.open('#devices');
    el('logout').onclick = async () => {
      el('logout').disabled = true;
      await ui.send('logout',{generation:current.generation});
      location.reload();
    };
    void sync();
    ui.watchUsage(() => current?.generation,sync);
    setInterval(sync,30000);
    return true;
  }
  chrome.storage.onChanged.addListener((changes,area) => {
    if (area !== 'session' || !changes.ftAccount || !current) return;
    if (changes.ftAccount.newValue?.generation !== current.generation) location.reload();
  });
  return {start,sync,siteKey:site=>FTServices.videoRuleKey(current?.account.id,site),
    get generation(){return current?.generation;}};
})();
