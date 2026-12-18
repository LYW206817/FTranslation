'use strict';

// 日期取自服务端，不把浏览器本地时区的午夜当成北京日界。
let overviewRange = '';
let overviewRequest = 0;
// v224：心跳确认后原来还要等近半分钟。用 4 秒间隔兼顾可见延迟和服务端查询成本。
const presenceIntervalMs = 4000;
const presenceMaxRetryMs = 30000;
const presenceLock = 'ft-admin-presence-v1';
let presenceReady = false;
let presenceController;
let presenceDelayMs = presenceIntervalMs;
let presenceRetryAt = 0;
const receiptReasons = {
  before_coverage: '早于完整记录起点',
  unclassified: '存在未分类确认单',
  empty: '这批没有新增账号',
};

function resetOverview() {
  presenceReady = false;
  stopPresence();
  presenceDelayMs = presenceIntervalMs;
  presenceRetryAt = 0;
  overviewRequest++;
  overviewRange = '';
  setHidden($('overview-data'), true);
  setOrderBadge(0);
}

function bindOverview() {
  document.addEventListener('visibilitychange', () => {
    if (document.hidden) stopPresence();
    else startPresence();
  });
  window.addEventListener('pagehide', stopPresence);
  window.addEventListener('pageshow', startPresence);
  $('trend-range').addEventListener('submit', (event) => {
    event.preventDefault();
    const from = $('trend-from').value;
    const to = $('trend-to').value;
    const span = $('trend-to').valueAsNumber - $('trend-from').valueAsNumber;
    if (span < 0 || span >= 90 * 86400000) return toast('请选择先后有序、最多 90 天的日期范围', true);
    overviewRange = '?' + new URLSearchParams({ from, to });
    refresh(loadOverview);
  });
  $('trend-reset').addEventListener('click', () => {
    overviewRange = '';
    refresh(loadOverview);
  });
  document.querySelector('.tier-panel').addEventListener('click', (event) => {
    const button = event.target.closest('[data-tier]');
    if (!button) return;
    $('account-query').value = state.accounts.query = '';
    state.accounts.offset = 0;
    $('account-plan').value = state.accounts.plan = button.dataset.tier;
    $('account-plan').dispatchEvent(new Event('change'));
    showView('accounts');
  });
}

async function loadOverview(initial) {
  // v222：慢查询中切回标签页会启动第二条轮询；只有最新概览渲染完才允许恢复。
  presenceReady = false;
  stopPresence();
  // 连续换日期或退出后，较旧的响应不能覆盖新的查询范围。
  const request = ++overviewRequest;
  const status = $('overview-status');
  $('presence-status').textContent = '';
  status.textContent = '正在更新概览…';
  try {
    const data = initial || await api('/api/v1/admin/overview' + overviewRange);
    if (request !== overviewRequest) return;
    const { days, today, asOfUnix } = data;
    $('trend-from').max = $('trend-to').max = today;
    $('trend-from').value = days[0].day;
    $('trend-to').value = days.at(-1).day;
    const time = new Date(asOfUnix * 1000).toLocaleTimeString('zh-CN', { timeZone: 'Asia/Shanghai', hour12: false });
    status.textContent = `概览更新于 ${today} ${time}（北京时间） · 账号指标不含已注销账号`;
    renderSnapshot(data);
    renderTiers(data);
    renderTrend(days);
    renderReceipts(days, data.firstReceiptDay);
    renderCohort(data.cohort);
    setOrderBadge(data.pendingReview);
    setHidden($('overview-data'), false);
    presenceReady = Number.isInteger(data.onlineUsers);
    renderPresence(data);
    startPresence();
  } catch (error) {
    if (request !== overviewRequest) return;
    setHidden($('overview-data'), true);
    overviewRange = '';
    status.textContent = '概览暂不可用，请刷新重试';
    throw error;
  }
}

function canPollPresence() {
  return presenceReady && state.token && state.view === 'overview' && !document.hidden;
}

function stopPresence() {
  presenceController?.abort();
  presenceController = undefined;
}

async function startPresence() {
  if (!canPollPresence() || presenceController) return;
  const controller = new AbortController();
  presenceController = controller;
  const { signal } = controller;
  try {
    // v225：锁只用于人数轮询。只有已获服务端授权的同令牌概览知道订阅名；不传输或存储令牌。
    const key = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(presenceLock + ':' + state.token));
    if (signal.aborted) return;
    const name = Array.from(new Uint8Array(key), (byte) => byte.toString(16).padStart(2, '0')).join('');
    const channel = new BroadcastChannel(presenceLock + ':' + name);
    signal.addEventListener('abort', () => channel.close(), { once: true });
    channel.onmessage = ({ data }) => {
      if (signal.aborted || !canPollPresence()) return;
      if (data.forbidden === true) showLogin('令牌无效或后台未开启');
      else acceptPresence(data);
    };
    await navigator.locks.request(presenceLock, { signal }, () => pollPresence(channel, signal));
  } catch {
    if (signal.aborted) return;
    // 缺协调能力时宁可保留手动刷新，也不让每个窗口重新打满接口。
    stopPresence();
    $('presence-status').textContent = '人数不自动刷新 · 请使用刷新按钮';
  }
}

async function pollPresence(channel, signal) {
  while (!signal.aborted && canPollPresence()) {
    // 交接也至少等 4 秒，上一窗口即使取消，服务器仍可能已记一次限额。
    await waitForPresence(Math.max(presenceIntervalMs, presenceRetryAt - performance.now()), signal);
    if (signal.aborted || !canPollPresence()) return;
    let data = null;
    try {
      data = await api('/api/v1/admin/presence', {
        signal: AbortSignal.any([signal, AbortSignal.timeout(10000)]),
        cache: 'no-store',
        onForbidden: () => channel.postMessage({ forbidden: true }),
      });
    } catch {
      // 限流或断网不是无人在线；让所有窗口显示缺数并共享退避。
    }
    if (signal.aborted) return;
    const onlineUsers = Number.isInteger(data?.onlineUsers) ? data.onlineUsers : null;
    const active5m = Number.isInteger(data?.active5m) ? data.active5m : null;
    const asOfUnix = Number.isInteger(data?.asOfUnix) ? data.asOfUnix : null;
    const retryMs = (onlineUsers === null || active5m === null || !asOfUnix)
      ? Math.min(presenceDelayMs * 2, presenceMaxRetryMs) : 0;
    const snapshot = { onlineUsers, active5m, asOfUnix, retryMs };
    acceptPresence(snapshot);
    channel.postMessage(snapshot);
  }
}

function waitForPresence(ms, signal) {
  return new Promise((resolve) => {
    const timer = setTimeout(() => {
      signal.removeEventListener('abort', cancel);
      resolve();
    }, ms);
    function cancel() {
      clearTimeout(timer);
      resolve();
    }
    signal.addEventListener('abort', cancel, { once: true });
  });
}

function acceptPresence(data) {
  presenceDelayMs = data.retryMs || presenceIntervalMs;
  presenceRetryAt = performance.now() + presenceDelayMs;
  renderPresence(data);
}

function renderPresence(data) {
  const keys = ['onlineUsers', 'active5m'];
  for (const key of keys) {
    const node = $(key);
    const value = Number.isInteger(data?.[key]) ? formatNumber(data[key]) : '暂不可用';
    if (node.textContent !== value) node.textContent = value;
  }
  const status = $('presence-status');
  if (data.retryMs) {
    status.textContent = `人数刷新失败 · ${data.retryMs / 1000} 秒后重试`;
  } else if (data.asOfUnix && keys.every((key) => Number.isInteger(data[key]))) {
    const time = new Date(data.asOfUnix * 1000)
      .toLocaleTimeString('zh-CN', { timeZone: 'Asia/Shanghai', hour12: false });
    status.textContent = `在线与 5 分钟活跃 · ${time} 更新 · 每 ${presenceIntervalMs / 1000} 秒刷新`;
  } else {
    status.textContent = '在线数据暂不可用';
  }
}

function renderSnapshot(data) {
  const stats = [
    ['当前在线', data.onlineUsers, '2 分钟内有心跳的登录账号', 'M4 4h16v12H4zM12 16v4M8 20h8M8 10h2l1.5-3 2 6 1.5-3h2', 'onlineUsers'],
    ['近 5 分钟活跃', data.active5m, '按网关记账账号去重', 'M2 12h5l3-8 4 16 3-8h5', 'active5m'],
    ['今日新增', data.todayNew, '按账号创建时间', 'M15 8a4 4 0 1 1-8 0 4 4 0 1 1 8 0M3 20v-1a5 5 0 0 1 5-5h5a5 5 0 0 1 5 5v1M19 5v6M16 8h6'],
    ['近 30 天活跃', data.active30d, '跨天、跨端按账号去重', 'M4 20V4M4 20h16M9 16v-5M14 16V6M19 16V9'],
    ['待审核订单', data.pendingReview, '前往订单处理 ›', 'M6 3h12a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2M8 8h8M8 13h5M8 17h3', 'pendingReview'],
  ];
  $('snapshot').replaceChildren(...stats.map(([label, count, hint, path, key]) => {
    const orders = key === 'pendingReview';
    const node = create(orders ? 'button' : 'div', 'stat');
    if (orders) node.addEventListener('click', () => {
      selectOrderStatus('pending_review');
      showView('orders');
    });
    const icon = svgNode('svg', { viewBox: '0 0 24 24', 'aria-hidden': true });
    icon.append(svgNode('path', { d: path }));
    const value = create('strong', '', count == null ? '暂不可用' : formatNumber(count));
    if (key) value.id = key;
    node.append(icon, create('span', '', label), value, create('small', 'muted', hint));
    return node;
  }));
}

function svgNode(tag, attrs) {
  const element = createSvg(tag);
  for (const [name, value] of Object.entries(attrs)) element.setAttribute(name, value);
  return element;
}

function renderTiers({ totalUsers, plans }) {
  const summary = $('tier-summary');
  const bar = svgNode('svg', { viewBox: '0 0 100 1', preserveAspectRatio: 'none', 'aria-hidden': true });
  let left = 0;
  const rows = Object.entries(plans).map(([tier, count]) => {
    const percent = totalUsers ? 100 * count / totalUsers : 0;
    bar.append(svgNode('rect', { x: left, y: 0, width: percent, height: 1, class: tier }));
    left += percent;
    const row = create('button', tier);
    row.dataset.tier = tier;
    row.append(create('span', '', planName(tier)), create('strong', '', formatNumber(count)),
      create('span', 'muted', totalUsers ? percent.toFixed(1) + '%' : '—'), create('span', 'muted', '›'));
    return row;
  });
  summary.replaceChildren(create('strong', '', formatNumber(totalUsers)), create('span', 'muted', ' 个账号'), bar);
  $('tier-list').replaceChildren(...rows);
}

function money(cents) {
  return cents == null ? '暂不可用' : '¥' + (cents / 100).toLocaleString('zh-CN', {
    minimumFractionDigits: 2, maximumFractionDigits: 2,
  });
}

function renderReceipts(days, first) {
  $('receipt-period').textContent = `${days[0].day} 至 ${days.at(-1).day} · 人民币`;
  // 存在未知日时不能将其当成 0 元相加；明细仍可查看其他完整日期。
  const missing = days.find(row => row.paidCents == null);
  const total = missing ? null : days.reduce((sum, row) => sum + row.paidCents, 0);
  $('receipts').replaceChildren(summary('区间实收', money(total)), summary('退款', '暂不可用'), summary('净额', '暂不可用'));
  const hint = missing ? `${receiptReasons[missing.reason]}（完整记录起于 ${first}）。` : '';
  $('receipt-note').textContent = hint + '按足额到账确认日统计，不含测试和站外收款。未接入退款记录。';
}

function renderCohort({ from, to, registered, converted, reason }) {
  const available = registered > 0 && converted != null;
  const ratio = available ? (converted * 100 / registered).toFixed(1) + '%' : '暂不可用';
  const caption = available ? `${formatNumber(converted)} 人首付 / ${formatNumber(registered)} 人注册` : receiptReasons[reason];
  $('cohort').replaceChildren(create('strong', '', ratio), create('span', '', caption),
    create('div', 'muted', `${from} 至 ${to} 注册，168 小时内首次实付`));
}

function renderTrend(days) {
  const added = days.reduce((sum, row) => sum + row.newUsers, 0);
  $('trend-total').textContent = `区间新增 ${formatNumber(added)} 人`;
  $('trend-table').replaceChildren(...days.map(row => {
    const tr = create('tr');
    for (const value of [row.day, formatNumber(row.newUsers), formatNumber(row.activeUsers), money(row.paidCents)]) {
      tr.append(create('td', '', value));
    }
    if (row.reason) tr.lastChild.title = receiptReasons[row.reason];
    return tr;
  }));
  const chart = $('trend-chart');
  const max = Math.max(...days.map(row => Math.max(row.newUsers, row.activeUsers)));
  if (!max) {
    chart.replaceChildren(create('div', 'muted', '所选日期没有新增或记账活跃'));
    return;
  }
  const svg = svgNode('svg', { viewBox: '0 0 700 208', role: 'img', 'aria-label': '新增账号柱状图与日活折线图，具体数值见每日明细' });
  const scale = Math.ceil(max / 4);
  const slot = 634 / days.length;
  const y = n => 176 - n / scale * 39;
  for (let i = 0; i <= 4; i++) {
    const top = y(i * scale);
    const label = svgNode('text', { x: 35, y: top + 4, 'text-anchor': 'end' });
    label.textContent = (i * scale).toLocaleString('zh-CN', { notation: 'compact' });
    svg.append(label, svgNode('line', { x1: 45, x2: 680, y1: top, y2: top }));
  }
  const width = Math.min(32, slot * 0.56);
  const points = [];
  const labelEvery = Math.ceil(days.length / 8);
  const targets = svgNode('g', { class: 'targets' });
  days.forEach((row, i) => {
    const x = 45 + (i + 0.5) * slot;
    points.push(x + ',' + y(row.activeUsers));
    svg.append(svgNode('rect', { x: x - width / 2, y: y(row.newUsers), width, height: 176 - y(row.newUsers), rx: 3 }));
    if (days.length <= 31) svg.append(svgNode('circle', { cx: x, cy: y(row.activeUsers), r: 3.5 }));
    if (i === days.length - 1 || (i % labelEvery === 0 && days.length - 1 - i >= labelEvery)) {
      const label = svgNode('text', { x, y: 199, 'text-anchor': 'middle' });
      label.textContent = row.day.slice(5);
      svg.append(label);
    }
    const target = svgNode('rect', { x: x - slot / 2, y: 0, width: slot, height: 180 });
    const title = createSvg('title');
    title.textContent = `${row.day}　新增 ${row.newUsers}　日活 ${row.activeUsers}　实收 ${money(row.paidCents)}`;
    target.append(title);
    targets.append(target);
  });
  svg.append(svgNode('polyline', { points: points.join(' ') }), targets);
  chart.replaceChildren(svg);
}
