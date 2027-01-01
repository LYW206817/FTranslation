/* 账号页只使用后台返回的资料和用量快照。导航、异步回包和切号分别检查有效性。 */
const FTAccountPage = (() => {
  'use strict';
  const el = id => document.getElementById(id);
  const ui = FTAccountUI;
  const freshFor = 20000;
  const updated = new Map(), loading = new Set();
  const date = new Intl.DateTimeFormat('zh-CN',{year:'numeric',month:'long',day:'numeric',timeZone:'Asia/Shanghai'});
  const time = new Intl.DateTimeFormat('zh-CN',{month:'numeric',day:'numeric',hour:'2-digit',minute:'2-digit',hour12:false});
  const text = (id,value) => {el(id).textContent = value;};
  let view, section, changingLogin = false;
  const generation = () => globalThis.FTToolSession?.generation;
  const call = (op, data = {}) => ui.send(op,{generation:generation(),...data});
  function feedback(message, problem = false) {
    text('feedback',message);
    el('feedback').hidden = !message;
    el('feedback').classList.toggle('error',problem);
  }
  function confirmAction(title, hint, label) {
    const dialog = el('confirmAccount');
    text('dialogTitle',title);
    text('dialogHint',hint);
    text('approve',label);
    dialog.returnValue = '';
    dialog.showModal();
    return new Promise(resolve => dialog.addEventListener('close',
      () => resolve(dialog.returnValue === 'confirm'),{once:true}));
  }
  function usageItem(prefix, left, total, used) {
    const bar = el(prefix+'Bar');
    bar.max = Math.max(1,total);
    bar.value = left;
    bar.parentElement.classList.toggle('empty',left === 0);
    text(prefix+'Left',ui.number.format(left));
    text(prefix+'Total','已用 ' + ui.number.format(used) + ' / ' + ui.number.format(total));
  }
  function showAccount(next) {
    if (!next?.signedIn || next.generation !== generation()) return;
    view = next;
    el('usage').inert = el('privacy').inert = false;
    const {account,usage,updatedAt} = view;
    const name = account.displayName || account.email;
    text('avatar',Array.from(name)[0]?.toUpperCase() || 'FT');
    text('tier',ui.planName(account.plan));
    text('address',account.email);
    text('profileName',account.displayName || account.email.split('@')[0]);
    text('expiry',account.plan === 'free' ? '按月更新额度' : account.planExpiresAt ?
      date.format(new Date(account.planExpiresAt * 1000)) + ' 到期' : '长期有效');
    usageItem('month',usage.remainingMonthlyChars,usage.quotaMonthlyChars,usage.usedMonthlyChars);
    const daily = usage.quotaDailyChars != null;
    el('dayGroup').hidden = !daily;
    if (daily) usageItem('day',usage.remainingDailyChars,usage.quotaDailyChars,usage.usedDailyChars);
    text('period','本期从 ' + usage.periodStart + ' 开始。' + (daily ? '设备日额度在北京时间每天 08:00 更新。' : ''));
    text('lastSync','上次更新 ' + time.format(new Date(updatedAt)));
    el('statistics').checked = view.statistics;
  }
  function deviceRow(device) {
    const row = document.createElement('div');
    row.className = 'device';
    row.innerHTML = '<div class="device-id"><svg class="ticon" aria-hidden="true"><use href="tool-icons.svg#system"/></svg>' +
      '<div><strong></strong><p></p></div></div>';
    row.querySelector('strong').textContent = device.name || '未命名设备';
    row.querySelector('p').textContent = '最近使用 ' + time.format(new Date(device.lastSeenAt * 1000));
    if (device.isCurrent) {
      const status = document.createElement('span');
      status.textContent = '当前设备';
      row.append(status);
    } else {
      const remove = document.createElement('button');
      remove.textContent = '移除';
      remove.setAttribute('aria-label','移除 ' + (device.name || '未命名设备'));
      remove.onclick = async () => {
        if (!await confirmAction('移除设备？','将结束「' + (device.name || '未命名设备') + '」上的所有登录。','移除')) return;
        loading.add('devices');
        updateButton();
        const result = await call('account-remove',{id:device.id});
        loading.delete('devices');
        updateButton();
        if (!result.ok) {
          if (section === 'devices') feedback(ui.error(result),true);
          return;
        }
        updated.delete('devices');
        row.remove();
        if (section === 'devices') void refresh('devices');
      };
      row.append(remove);
    }
    return row;
  }
  function updateButton() {
    const button = el('updateAccount');
    el('deviceList').inert = loading.has('devices');
    button.hidden = section === 'privacy';
    button.disabled = loading.has(section) || section !== 'devices' && loading.has('view');
    if (button.disabled) button.setAttribute('aria-busy','true');
    else button.removeAttribute('aria-busy');
  }
  // 同一个面板只保留一个在途请求。切换不清空旧数据，迟到的回包只能更新对应面板。
  async function refresh(id) {
    if (loading.has(id) || changingLogin) return;
    loading.add(id);
    updateButton();
    feedback('');
    const devices = id === 'devices';
    if (devices && el('deviceList').hidden) text('deviceSummary','正在读取登录设备…');
    try {
      const result = await call(devices ? 'account-devices' : 'account-sync');
      if (!result.ok) {
        if (devices && el('deviceList').hidden) text('deviceSummary','');
        if (section === id) feedback(ui.error(result) + (!devices && view ? ' 当前显示上次更新的数据。' : ''),true);
        return;
      }
      if (devices) {
        const {devices,maxDevices} = result.data;
        text('deviceSummary','已用 ' + devices.length + ' / ' + maxDevices + ' 个设备名额');
        el('deviceList').replaceChildren(...devices.map(deviceRow));
        el('deviceList').hidden = false;
      } else showAccount(result);
      updated.set(id,Date.now());
    } finally {
      loading.delete(id);
      updateButton();
    }
  }
  async function legacyCount() {
    const saved = await chrome.storage.local.get('ftReadingSaved');
    const count = saved.ftReadingSaved?.length || 0;
    el('legacy').hidden = !count || !view?.signedIn;
    if (count) text('legacyCount','有 ' + count + ' 条早期收藏可导入');
  }
  async function open(id) {
    section = id;
    feedback('');
    if (!id) return;
    updateButton();
    // 设备只需本次登录的标识，可独立加载，不必先取用户资料。
    if (section !== 'devices' && !view) {
      if (loading.has('view')) return;
      loading.add('view');
      updateButton();
      const result = await call('account-view');
      loading.delete('view');
      updateButton();
      if (!result.signedIn || result.generation !== generation()) {
        if (section && section !== 'devices') {
          feedback(ui.error(result),true);
          el('updateAccount').hidden = false;
        }
        return;
      }
      showAccount(result);
      if (!section || section === 'devices') return;
    }
    if (section === 'privacy') void legacyCount();
    else if (Date.now() - (updated.get(section) || 0) >= freshFor) void refresh(section);
  }
  function mount(initial) {
    if (initial.signedIn) showAccount(initial);
    else el('usage').inert = el('privacy').inert = true;
    el('signOut').onclick = signOut;
    el('updateAccount').onclick = () => section === 'devices' || view ? refresh(section) : open(section);
    el('rename').onclick = () => {
      el('nickname').value = view.account.displayName || '';
      el('display').hidden = true;
      el('nameForm').hidden = false;
      el('nickname').focus();
    };
    el('cancelRename').onclick = () => {
      el('nameForm').hidden = true;
      el('display').hidden = false;
      el('rename').focus();
    };
    el('nameForm').onsubmit = async event => {
      event.preventDefault();
      el('nameForm').inert = true;
      const result = await call('account-profile',{name:el('nickname').value.trim()});
      el('nameForm').inert = false;
      if (!result.ok) {
        if (section === 'usage') feedback(ui.error(result),true);
        return;
      }
      showAccount(result);
      el('cancelRename').click();
      if (section === 'usage') feedback('昵称已保存。');
    };
    el('statistics').onchange = async () => {
      const control = el('statistics');
      control.disabled = true;
      const result = await call('account-statistics',{enabled:control.checked});
      control.disabled = false;
      if (!result.ok) {
        control.checked = view.statistics;
        if (section === 'privacy') feedback(ui.error(result),true);
        return;
      }
      showAccount(result);
      if (section === 'privacy') feedback(result.statistics ? '已开启使用统计。' : '已关闭使用统计。');
    };
    el('importSaved').onclick = async () => {
      if (!await confirmAction('导入本机收藏？','早期收藏将归入 ' + view.account.email + '，仅在本浏览器中可见。','导入')) return;
      const result = await call('reading-import');
      if (!result.ok) {
        if (section === 'privacy') feedback(ui.error(result),true);
        return;
      }
      await legacyCount();
      if (section === 'privacy') feedback('已导入 ' + result.count + ' 条收藏。');
    };
    ui.watchUsage(generation,refreshUsage);
    function wake() {
      if (document.hidden || changingLogin) return;
      void call('account-pulse');
      refreshUsage();
    }
    document.addEventListener('visibilitychange',wake);
    setInterval(wake,60000);
    if (!initial.signedIn) void call('account-pulse');
  }
  async function signOut() {
    if (!await confirmAction('要退出这个浏览器吗？','正在翻译的页面和字幕将停止。请先保存需要的内容。','退出登录')) return;
    changingLogin = true;
    el('center').inert = true;
    const result = await call('logout');
    if (!result.ok && result.error !== 'logout') {
      changingLogin = false;
      el('center').inert = false;
      feedback(ui.error(result),true);
      return;
    }
    history.replaceState(null,'','account.html#login');
    location.reload();
  }
  function changed({account,usage,statistics,updatedAt}) {
    if (view) showAccount({...view,account,usage,statistics,updatedAt});
  }
  function refreshUsage() {
    updated.delete('usage');
    if (section === 'usage' && el('nameForm').hidden && view) void refresh('usage');
  }
  return Object.freeze({mount,open,changed,signOut,get signingOut() {return changingLogin;}});
})();
