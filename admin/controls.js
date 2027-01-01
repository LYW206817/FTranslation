'use strict';
const ic = (k) => '<svg class="ic" aria-hidden="true"><use href="#i-' + k + '"/></svg>';
const fmt = (n) => (n == null ? '—' : n.toLocaleString('en-US'));
const pct = (n, d = 1) => (n == null ? '—' : n.toFixed(d) + '%');
const part = (n, d) => (d ? pct((n / d) * 100) : '—');
const dot = (color) => '<i class="dot" data-css="--tone:' + color + '"></i>';
const btnHelp = (key, name) =>
  '<button class="info" data-help="' + key + '" aria-label="' + name + '说明">' + ic('info') + '</button>';
const minute = 60000;
const DAY = 86400000,
  ZONE = 8 * 3600000;
let initialTime = 0,
  clockLabel = '';
const planKeys = ['free', 'light', 'standard', 'max'];
const tierNames = ['免费', 'Lite', 'Pro', 'Max'];
const statusKeys = { review: 'pending_review', wait: 'pending_payment', done: 'fulfilled', void: 'cancelled', any: 'all' };
const methodKeys = { wx: 'wechat', ali: 'alipay' };
const millis = (v) => (v == null ? null : v * 1000);
const dt = (t) => (t == null || !Number.isFinite(t) ? '—' : new Date(t + ZONE).toISOString().slice(0, 16).replace('T', ' '));
const day = (t) => dt(t).slice(0, 10);
function setClock(seconds) {
  if (!Number.isFinite(seconds)) throw failure('快照时间不可用。');
  initialTime = millis(seconds);
  clockLabel = ic('clock') + '北京时间　' + dt(initialTime).slice(5).replace('-', '/');
}
const prior = (n = 0) => day(initialTime - DAY * n);
const stages = { review: '待审核', wait: '待支付', done: '已开通', void: '已取消', any: '全部' };
const typeName = { paid: '已核实实收', test: '测试单', unknown: '未分类' };
const methods = { wx: '微信', ali: '支付宝' };
const tones = ['#2c65ec', '#058678', '#8654ce', '#d67c27', '#3f7995', '#b84a86'];
const money = (v) => '¥' + (v / 100).toFixed(2);
const fm = (t) => (!t ? '—' : day(t) === day(initialTime) ? '今天 ' + dt(t).slice(11) : dt(t).slice(5));
const elapsed = (m) => (m > 1439 ? Math.floor(m / 1440) + ' 天' : (m >= 60 ? Math.floor(m / 60) + ' 小时 ' : '') + (m % 60) + ' 分钟');
const sanitize = (s) => String(s).replaceAll('&', '&amp;').replaceAll('"', '&quot;').replaceAll('<', '&lt;').replaceAll('>', '&gt;');
const kind = (a) => a.effective;
const ends = (a) => (a.expires ? day(a.expires) : a.tier ? '永久' : '—');
const expiring = (a) => kind(a) > 0 && a.expires && a.expires <= initialTime + 7 * DAY;
const lengthText = (o) => (o.cycle === 'monthly' ? '月付' : o.cycle === 'quarterly' ? '季付' : o.days + ' 天');
const initials = (a) =>
  sanitize(
    a.email
      .split('@')[0]
      .split('.')
      .map((k) => k[0])
      .join('')
      .slice(0, 2)
      .toUpperCase(),
  );
const badge = (a) => `<span class="accountIcon" data-css="--c:${tones[a.id % tones.length]}">${initials(a)}</span>`;
const tier = (t) => `<span class="tier t${t}">${tierNames[t]}</span>`;
const status = (k) => `<span class="stage ${k}">${stages[k] || { off: '已禁用', on: '正常' }[k]}</span>`;
const stat = (icon, desc, val, note, i, attr = '') =>
  `<${attr ? 'button' : 'div'} class="statBox tone${i}" ${attr}><div class="metricTop"><span class="tile">${ic(icon)}</span>${desc}</div><div class="amount"><b>${val}</b>${note ? `<small>${note}</small>` : ''}</div></${attr ? 'button' : 'div'}>`;
const search = (key, value, placeholder) =>
  `<label class="search">${ic('search')}<input id="${key}" type="search" value="${sanitize(value)}" placeholder="${placeholder}" aria-label="${placeholder}" autocomplete="off" maxlength="320"></label>`;
const options = (data, selected) =>
  Object.entries(data)
    .map(([v, name]) => `<option value="${v}" ${v === String(selected) ? 'selected' : ''}>${name}</option>`)
    .join('');
function pagination(n, count, current) {
  const max = Math.max(1, Math.ceil(n / count));
  return `<div class="bizPager"><span>共 ${n} 条</span><div><button data-b="prev" aria-label="上一页" ${current <= 1 ? 'disabled' : ''}>${ic('arrow')}</button><span>${current} / ${max}</span><button data-b="next" aria-label="下一页" ${current >= max ? 'disabled' : ''}>${ic('arrow')}</button></div></div>`;
}
const empty = (desc, action) =>
  `<div class="bizEmpty">${ic('search')}<b>${desc}</b><button class="textBtn" data-b="${action}">清除筛选</button></div>`;
const kv = (key, value) => `<div class="kv"><span>${key}</span><div>${value}</div></div>`;
const hint = (msg) => `<p class="hint">${msg}</p>`;
const actions = (label, disabled = false, red = false) =>
  `<div class="dialogActions"><button class="outline" data-close>返回</button><button class="primary ${red ? 'redBtn' : ''}" id="agree" ${disabled ? 'disabled' : ''}>${label}</button></div>`;
const pages = {
  overview: '运营概览',
  site: '官网统计',
  extension: '浏览器扩展',
  conversion: '用户转化',
  retention: '用户留存',
  orders: '订单处理',
  accounts: '账号管理',
  codes: '激活码',
  gateway: '网关健康',
};
const rankColors = ['#5882f9', '#14b59d', '#956ce2', '#eea54a'];
const codeStatus = { all: '全部', open: '未兑换', used: '已兑换', void: '已作废' };
const sumItems = (arr, k) => arr.reduce((s, item) => s + item[k], 0);
const scopedNames = { ...pages, overview: '运营概览', codes: '激活码管理', gateway: '网关健康' };
const smallAction = (name, label, value = '', css = 'textBtn') =>
  `<button class="${css}" data-x="${name}" data-value="${value}">${label}</button>`;
const jump = (name, label, v = '') => smallAction(name, label + ic('arrow'), v);
const statCap = (label, help = '') => `<div class="panelHead"><h2>${label}</h2>${help}</div>`;
const subtle = (s) => `<span class="sub">${s}</span>`;
const pills = (act, opts, selected, label) =>
  `<div class="seg compact" role="group" aria-label="${label}">${Object.entries(opts)
    .map(
      ([value, txt]) => `<button data-x="${act}" data-value="${value}" aria-pressed="${value === String(selected)}">${txt}</button>`,
    )
    .join('')}</div>`;
const extHeader = (type, actions) =>
  `<header class="bizHeader"><div class="heading"><button class="iconbtn mobile" data-b="nav" aria-label="展开导航">${ic('menu')}</button><h1>${scopedNames[type]}</h1></div><div class="tools"><span class="stamp">${clockLabel}</span>${tool('refresh', '刷新', 'restore')}${actions}</div></header>`;
const tool = (name, txt, icon, primary = false) =>
  `<button class="${primary ? 'primary' : 'help'}" data-x="${name}" title="${txt}" aria-label="${txt}">${ic(icon)}<span>${txt}</span></button>`;
const mark = (s, mode = 'ok') => `<span class="highlight ${mode}">${s}</span>`;
const tinyBar = (v, color = '#3868ea') =>
  `<div class="rail"><i data-css="width:${Math.max(0, Math.min(100, v))}%;background:${color}"></i></div>`;
const pair = (l, v, note = '') => `<div class="entry"><span>${l}</span><b>${v}</b>${note ? `<small>${note}</small>` : ''}</div>`;
const stamped = (txt) => `<footer><span>${clockLabel}</span><span>${txt}</span></footer>`;
const closeModal = () => '<div class="dialogActions"><button class="primary" data-close>知道了</button></div>';
function openDialog(title, body) {
  $('dialogTitle').textContent = title;
  $('dialogBody').innerHTML = body;
  if (!$('dialog').open) $('dialog').showModal();
  $('dialog').scrollTop = 0;
}
function saveCSV(name, lines, appendDate = true) {
  const encode = (v) => {
    const str = String(v ?? '');
    const clean = typeof v === 'string' && /^\s*[=\-+@\t\r]/.test(str) ? "'" + str : str;
    return '"' + clean.replaceAll('"', '""') + '"';
  };
  const raw = [['Fast Translation', name, dt(initialTime) + ' 北京时间'], ...lines].map((r) => r.map(encode).join(',')).join('\r\n');
  const a = document.createElement('a');
  a.href = URL.createObjectURL(new Blob(['\ufeff' + raw], { type: 'text/csv;charset=utf-8' }));
  a.download = 'FastTranslation_' + name + (appendDate ? '_' + day(initialTime) : '') + '.csv';
  a.click();
  setTimeout(() => URL.revokeObjectURL(a.href), 8000);
  toast('报表已导出');
}
function setPending(n) {
  $('pendingN').hidden = !n;
  $('pendingN').textContent = n ? fmt(n) : '';
}
function toast(msg) {
  const target = $('dialog').open ? $('dialog') : $('customer').open ? $('customer') : document.body;
  const bar = $('toast');
  target.append(bar);
  bar.textContent = msg;
  bar.hidden = false;
  clearTimeout(toast.timer);
  toast.timer = setTimeout(() => (bar.hidden = true), 3000);
}
for (const modal of [$('dialog'), $('customer')]) {
  modal.addEventListener('close', () => {
    if (!modal.open) modal.querySelector('div[id$="Body"]')?.replaceChildren();
    const bar = modal.querySelector('#toast');
    if (bar) {
      bar.hidden = true;
      document.body.append(bar);
    }
  });
}

// CSP 禁止内联样式。图表只接受受限的颜色、坐标和百分比，逐项通过 CSSOM 设置。
function applyColors(node) {
  if (node.nodeType !== 1) return;
  const targets = [...node.querySelectorAll('[data-css]')];
  if (node.hasAttribute('data-css')) targets.push(node);
  for (const target of targets) {
    for (const pair of target.dataset.css.split(';')) {
      const [key, value] = pair.split(':');
      if (
        /^(?:--(?:tone|tint|ratio|v|c)|width|top|background)$/.test(key) &&
        /^(?:#[a-f\d]{3,8}|-?\d+(?:\.\d+)?(?:px|%)?)$/i.test(value)
      )
        target.style.setProperty(key, value);
    }
    target.removeAttribute('data-css');
  }
}
new MutationObserver((changes) => {
  for (const change of changes) change.addedNodes.forEach(applyColors);
}).observe(document.body, { subtree: true, childList: true });
