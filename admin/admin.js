'use strict';

// 管理令牌只放 sessionStorage：关闭标签即失效；不写 localStorage，也不进 URL。
const TOKEN_KEY = 'ft-admin-token';
const SVG_NS = 'http://www.w3.org/2000/svg';
const state = {
  token: sessionStorage.getItem(TOKEN_KEY) || '',
  view: 'overview',
  usageDays: 7,
  accounts: { offset: 0, limit: 20, query: '', plan: '' },
  orders: { status: 'pending_review', offset: 0, limit: 20 },
  codes: { status: 'open', offset: 0, limit: 20 },
};

let authRequest = 0;
let orderBadgeRequest = 0;
let orderBadgeApplied = 0;

const $ = (id) => document.getElementById(id);

function setHidden(element, hidden) {
  element.classList.toggle('hidden', hidden);
}

function toast(message, isError = false) {
  const el = $('toast');
  el.textContent = message;
  el.classList.toggle('error', isError);
  el.classList.remove('hidden');
  clearTimeout(toast.timer);
  toast.timer = setTimeout(() => el.classList.add('hidden'), 3200);
}

function showLogin(message = '') {
  authRequest++;
  controls.closeSelectMenu();
  controls.closeDialog(null);
  state.token = '';
  state.view = 'overview';
  resetOverview();
  siteStats.reset();
  resetDiagnostics();
  lists.reset();
  sessionStorage.removeItem(TOKEN_KEY);
  setHidden($('app'), true);
  setHidden($('login'), false);
  $('login-error').textContent = message;
  $('token-input').value = '';
  $('token-input').focus();
}

function showApp() {
  setHidden($('login'), true);
  setHidden($('app'), false);
  $('token-state').textContent = '令牌仅保存在本标签页';
}

function refresh(task) {
  return task().catch((error) => {
    if (error.message !== 'admin_forbidden') toast(error.message, true);
  });
}

async function api(path, { onForbidden, stream, ...options } = {}) {
  const requestAuth = authRequest;
  const headers = new Headers(options.headers || {});
  headers.set('X-Admin-Token', state.token);
  if (options.body && !headers.has('Content-Type')) headers.set('Content-Type', 'application/json');
  const response = await fetch(path, { ...options, headers });
  // 403 是管理面统一关闭或令牌错误；回到登录页，避免每个调用点各写一遍。
  if (response.status === 403) {
    // 轮询窗口先通知同组窗口，再关闭自己的订阅；其他接口不进入该通道。
    if (options.signal?.aborted) throw options.signal.reason;
    if (requestAuth === authRequest) {
      onForbidden?.();
      showLogin('令牌无效或后台未开启');
    }
    throw new Error('admin_forbidden');
  }
  // 事件流逐帧读取，不能等到连接关闭才解码整个响应。
  if (stream && response.ok) return response;
  const data = await response.json().catch(() => null);
  if (!response.ok) {
    const error = new Error((data && data.error) || `HTTP ${response.status}`);
    error.status = response.status;
    throw error;
  }
  return data;
}

function create(tag, className, text) {
  const el = document.createElement(tag);
  if (className) el.className = className;
  if (text !== undefined) el.textContent = text;
  return el;
}

function createSvg(tag) {
  return document.createElementNS(SVG_NS, tag);
}

// 手机宽度下数据表的每一行会变成「标签 + 值」卡片，标签取自 data-label；
// 桌面端表头可见，data-label 不渲染。
function labeledCell(label, className, text) {
  const td = create('td', className, text);
  td.dataset.label = label;
  return td;
}

function dataTable(columns, items, renderRow, emptyText, className) {
  const head = create('tr');
  columns.forEach((text) => head.append(create('th', '', text)));
  const thead = create('thead');
  thead.append(head);
  const tbody = create('tbody');
  if (items.length === 0) {
    const row = create('tr');
    const cell = create('td', 'muted', emptyText);
    cell.colSpan = columns.length;
    row.append(cell);
    tbody.append(row);
  } else {
    items.forEach((item) => tbody.append(renderRow(item)));
  }
  const table = create('table', className);
  table.append(thead, tbody);
  return table;
}

function formatNumber(value) {
  return Number(value || 0).toLocaleString('zh-CN');
}

function formatYuan(micros) {
  return `${(Number(micros || 0) / 1_000_000).toFixed(2)} 元`;
}

function formatTime(unix) {
  if (!unix) return '—';
  return new Date(unix * 1000).toLocaleString('zh-CN', { hour12: false });
}

function formatDuration(seconds) {
  const value = Number(seconds || 0);
  const days = Math.floor(value / 86400);
  const hours = Math.floor((value % 86400) / 3600);
  const minutes = Math.floor((value % 3600) / 60);
  if (days > 0) return `${days} 天 ${hours} 小时`;
  if (hours > 0) return `${hours} 小时 ${minutes} 分`;
  return `${minutes} 分`;
}

function planName(plan) {
  return { free: '免费', light: 'Lite', standard: 'Pro', max: 'Max' }[plan] || plan || '—';
}

function beijingTime(unix) {
  return unix ? new Date(unix * 1000).toLocaleString('zh-CN', { timeZone: 'Asia/Shanghai', hour12: false }) : '—';
}

// 预算桶的来源名同时是 usage_events.source；名字来自服务端网关契约，这里只做展示翻译。
const SOURCE_LABELS = {
  gateway: '免费非语音',
  gateway_paid: '会员非语音',
  speech_free: '免费语音',
  speech_paid: '会员语音',
  speech: '语音（历史未拆分）',
};

function sourceLabel(source) {
  return SOURCE_LABELS[source] || source;
}

// 每个桶的今日已用 / 上限；上限为 0 表示这一桶没设熔断（服务端视为不限）。
function bucketText(bucket) {
  const spent = (Number(bucket.costMicros || 0) / 1_000_000).toFixed(2);
  const budget = Number(bucket.budgetMicros || 0);
  return budget > 0 ? `${spent} / ${(budget / 1_000_000).toFixed(2)} 元` : `${spent} 元 / 不限`;
}

function card(label, value, hint) {
  const el = create('div', 'card');
  el.append(create('div', 'label', label), create('div', 'value', value), create('div', 'hint', hint || ''));
  return el;
}

function summary(label, value, hint) {
  const el = create('div');
  el.append(create('div', 'label', label), create('div', 'value', value));
  if (hint) el.append(create('div', 'label', hint));
  return el;
}

const VIEW_META = {
  orders: {
    title: '订单处理', subtitle: '核对到账后直接开通，交易单号全局唯一',
    load: lists.loadOrderView,
  },
  overview: {
    title: '运营概览', subtitle: '增长、订阅与网关用量',
    load: (initial) => Promise.all([loadOverview(initial), loadUsage()]),
  },
  site: {
    title: '官网统计', subtitle: 'ftranslation.cn · 按北京时间统计，不含软件更新',
    load: siteStats.load,
  },
  accounts: {
    title: '账号', subtitle: '按当前权益筛选 · 已过期的套餐归免费，禁用状态单独列出',
    load: lists.loadAccounts,
  },
  codes: {
    title: '激活码', subtitle: '生成、兑换与作废',
    load: lists.loadCodes,
  },
  gateway: {
    title: '网关健康', subtitle: '请求、失败与 SQLite 数据库健康',
    load: loadDiagnostics,
  },
};

function emptyState(title, hint) {
  const box = create('div', 'empty');
  box.append(
    create('div', 'icon', '—'),
    create('strong', '', title),
    create('span', '', hint),
  );
  return box;
}

function renderUsageChart(byDay) {
  // 用 SVG 而不是给 DOM 设 style.height：Caddy 的 CSP 是 style-src 'self'，
  // 内联样式会被拦；SVG 的 presentation attribute 不受这条限制。
  const width = 600;
  const height = 120;
  const plot = 100;
  const gap = 4;
  const svg = createSvg('svg');
  svg.setAttribute('viewBox', `0 0 ${width} ${height}`);
  svg.setAttribute('role', 'img');
  svg.setAttribute('aria-label', '按日用量柱状图');
  const max = Math.max(1, ...byDay.map((row) => Number(row.chars || 0)));
  const slot = width / Math.max(1, byDay.length);
  byDay.forEach((row, index) => {
    const chars = Number(row.chars || 0);
    // 0 用量不画 1px 柱：30 天窗口里会变成一条误导的虚线。
    if (chars > 0) {
      const barHeight = Math.max(2, Math.round((chars / max) * plot));
      const rect = createSvg('rect');
      rect.setAttribute('x', String(Math.round(index * slot + 2)));
      rect.setAttribute('y', String(plot - barHeight));
      rect.setAttribute('width', String(Math.max(2, Math.round(slot - gap))));
      rect.setAttribute('height', String(barHeight));
      rect.setAttribute('class', 'bar');
      const title = createSvg('title');
      title.textContent = `${row.day}：${formatNumber(row.chars)} 字符 / ${formatNumber(row.requests)} 次`;
      rect.append(title);
      svg.append(rect);
    }
    if (byDay.length <= 7 || index % 5 === 0 || index === byDay.length - 1) {
      const text = createSvg('text');
      text.setAttribute('x', String(Math.round(index * slot + slot / 2)));
      text.setAttribute('y', '116');
      text.setAttribute('text-anchor', 'middle');
      text.setAttribute('class', 'day');
      text.textContent = String(row.day).slice(5);
      svg.append(text);
    }
  });
  $('usage-chart').replaceChildren(svg);
}

async function loadUsage() {
  const data = await api(`/api/v1/admin/usage?days=${state.usageDays}`);
  $('usage-summary').replaceChildren(
    summary('请求', formatNumber(data.total.requests)),
    summary('字符', formatNumber(data.total.chars)),
    summary('网关成本估算', formatYuan(data.total.costMicros), '非百炼账单'),
  );
  const hasSharedSpeech = data.buckets.some((bucket) => bucket.source === 'speech');
  const paidMonthlyOnly = data.buckets.some((b) => b.source === 'gateway_paid' && b.budgetMicros === 0);
  $('usage-budget-note').textContent = hasSharedSpeech
    ? '内部预算，不是百炼账单；旧网关仍共享语音预算'
    : paidMonthlyOnly
      ? '内部预算，不是百炼账单；会员按套餐月额度使用，无日预算限制'
      : '内部预算，不是百炼账单；会员语音按套餐月额度使用';
  $('usage-budgets').replaceChildren(
    ...data.buckets.map((bucket) => {
      const pending = Number(bucket.pendingCostMicros || 0) / 1_000_000;
      const hint = pending > 0
        ? `待核对 ${pending.toLocaleString('zh-CN', { minimumFractionDigits: 2, maximumFractionDigits: 6 })}\u00a0元`
        : '';
      const name = bucket.source === 'speech' ? '语音（旧版共享预算）' : sourceLabel(bucket.source);
      return summary(name, bucketText(bucket), hint);
    }),
  );
  renderUsageChart(data.byDay);

  $('usage-sources').replaceChildren(dataTable(
    ['来源', '请求', '字符', '成本估算'], data.bySource, usageRow, '窗口内没有用量'));
}

function usageRow(item) {
  const row = create('tr');
  row.append(
    create('td', '', sourceLabel(item.source)),
    create('td', '', formatNumber(item.requests)),
    create('td', '', formatNumber(item.chars)),
    create('td', '', formatYuan(item.costMicros)),
  );
  return row;
}

function selectOrderStatus(status) {
  state.orders.status = status;
  state.orders.offset = 0;
  document.querySelectorAll('#order-tabs button').forEach(item =>
    item.classList.toggle('active', item.dataset.status === status));
}

function setOrderBadge(total, request) {
  // 概览、订单表和独立计数共用一个版本。旧请求晚到也不能覆盖已显示的较新快照。
  if (!Number.isInteger(total) || request <= orderBadgeApplied) return;
  orderBadgeApplied = request;
  const badge = $('orders-badge');
  if (!badge) return;
  badge.textContent = total > 99 ? '99+' : String(total);
  setHidden(badge, total === 0);
}

let diagnosticRequest;

function resetDiagnostics() {
  diagnosticRequest?.abort();
  $('diag-updated').textContent = '';
  $('diagnostics').replaceChildren();
  databaseHealth.reset();
}

async function loadDiagnostics() {
  resetDiagnostics();
  diagnosticRequest = new AbortController();
  const { signal } = diagnosticRequest;
  $('diag-updated').textContent = '正在读取诊断数据…';
  let data;
  try {
    data = await api('/api/v1/admin/diagnostics', { signal });
  } catch {
    if (!signal.aborted) $('diag-updated').textContent = '诊断数据暂不可用，请稍后刷新。';
    return;
  }
  if (signal.aborted) return;
  const reasons = Object.entries(data.gateway.byReason)
    .sort((a, b) => b[1] - a[1])
    .slice(0, 3)
    .map(([key, value]) => `${key} ${formatNumber(value)}`)
    .join(' · ') || '无';
  $('diagnostics').replaceChildren(
    card('运行时长', formatDuration(data.uptimeSeconds), `自 ${formatTime(data.startedAtUnix)}`),
    card('网关请求', formatNumber(data.gateway.requests), `失败 ${formatNumber(data.gateway.failures)}`),
    card('失败原因', reasons, data.gateway.lastFailureReason
      ? `最后 ${data.gateway.lastFailureReason} · ${formatTime(data.gateway.lastFailureAtUnix)}`
      : '还没有失败'),
    card('语音请求', formatNumber(data.speech.requests), `失败 ${formatNumber(data.speech.failures)}`),
  );
  databaseHealth.render(data.database);
  $('diag-updated').textContent = `更新于 ${new Date().toLocaleTimeString('zh-CN', { hour12: false })}`;
}

function showView(view, initialOverview) {
  stopPresence();
  if (state.view === 'site') siteStats.stop();
  if (state.view === 'gateway') resetDiagnostics();
  state.view = view;
  document.querySelector('.workspace').scrollTop = 0;
  document.querySelectorAll('.nav-item').forEach((item) =>
    item.classList.toggle('active', item.dataset.view === view));
  document.querySelectorAll('.view').forEach((section) =>
    setHidden(section, section.dataset.view !== view));

  const meta = VIEW_META[view] || VIEW_META.orders;
  $('view-title').textContent = meta.title;
  $('view-subtitle').textContent = meta.subtitle;
  return loadView(view, initialOverview);
}

function loadView(view, initialOverview) {
  // 每块视图独立加载：切到哪一块才拉哪一块的数据，不再登录后一次打六个接口。
  const load = VIEW_META[view]?.load;
  return refresh(() => load ? load(initialOverview) : Promise.resolve());
}

async function login(event) {
  event.preventDefault();
  const token = $('token-input').value.trim();
  if (!token) return;
  state.token = token;
  // 登录代次只随认证动作改变，后台旧请求不能用角标刷新的序号作废一次合法登录。
  const requestAuth = ++authRequest;
  const badgeRequest = ++orderBadgeRequest;
  let data;
  try {
    data = await api('/api/v1/admin/overview');
  } catch (error) {
    if (requestAuth === authRequest && error.message !== 'admin_forbidden') showLogin(`连接失败：${error.message}`);
    return;
  }
  if (requestAuth !== authRequest) return;
  sessionStorage.setItem(TOKEN_KEY, token);
  showApp();
  await showView(state.view, { data, badgeRequest });
}

function bind() {
  controls.bindSelectMenu();
  bindOverview();
  siteStats.bind();
  $('login-form').addEventListener('submit', login);
  $('logout').addEventListener('click', () => showLogin());
  $('refresh').addEventListener('click', () => loadView(state.view));

  document.querySelectorAll('.nav-item').forEach((item) => {
    item.addEventListener('click', () => showView(item.dataset.view));
  });

  controls.bindDialog();
  document.querySelectorAll('[data-days]').forEach((button) => {
    button.addEventListener('click', () => {
      state.usageDays = Number(button.dataset.days);
      document.querySelectorAll('[data-days]').forEach((item) =>
        item.classList.toggle('active', item === button));
      refresh(loadUsage);
    });
  });
  lists.bind();
}

bind();
['account-plan', 'code-plan', 'code-status'].forEach((id) => controls.enhanceSelect($(id)));
if (state.token) {
  showApp();
  showView(state.view);
} else {
  showLogin();
}
