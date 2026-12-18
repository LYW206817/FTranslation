'use strict';

// 日期取自服务端，不把浏览器本地时区的午夜当成北京日界。
let overviewRange = '';
let overviewRequest = 0;
const presenceConnectDelayMs = 4000;
const presenceMaxRetryMs = 30000;
const presenceIdleTimeoutMs = 12000;
const presenceMaxFrameChars = 4096;
const presenceLock = 'ft-admin-presence-v1';
let presenceReady = false;
let presenceController;
let presenceDelayMs = presenceConnectDelayMs;
let presenceRetryAt = 0;
const receiptReasons = {
  before_coverage: '早于完整记录起点',
  unclassified: '存在未分类确认单',
  empty: '这批没有新增账号',
};

function resetOverview() {
  presenceReady = false;
  stopPresence();
  presenceDelayMs = presenceConnectDelayMs;
  presenceRetryAt = 0;
  overviewRequest++;
  overviewRange = '';
  setHidden($('overview-data'), true);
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
  const badgeRequest = initial?.badgeRequest ?? ++orderBadgeRequest;
  const status = $('overview-status');
  $('presence-status').textContent = '';
  status.textContent = '正在更新概览…';
  try {
    const data = initial?.data ?? await api('/api/v1/admin/overview' + overviewRange);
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
    setOrderBadge(data.pendingReview, badgeRequest);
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
  // 缺少共享连接所需的能力才降为手动刷新；不让每个标签页独自请求。
  if (!globalThis.AbortController || !globalThis.TextDecoderStream || !globalThis.BroadcastChannel
      || !globalThis.crypto?.subtle || !navigator.locks?.request) {
    acceptPresence({ manual: true });
    return;
  }
  const controller = new AbortController();
  presenceController = controller;
  const { signal } = controller;
  try {
    // 同组窗口共享这一条人数连接；订阅名仅由已获授权的页面计算，不传输或存储令牌。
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
    await navigator.locks.request(presenceLock, { signal }, () => followPresence(channel, signal));
  } catch {
    if (signal.aborted) return;
    // 缺协调能力时宁可保留手动刷新，也不让每个窗口重新打满接口。
    acceptPresence({ manual: true });
  }
}

async function followPresence(channel, signal) {
  while (!signal.aborted && canPollPresence()) {
    // v226：切页和交接也稍候再连接，不用刚释放的窗口反复消耗建立连接的额度。
    await waitForPresence(Math.max(presenceConnectDelayMs, presenceRetryAt - performance.now()), signal);
    if (signal.aborted || !canPollPresence()) return;
    try {
      await readPresenceStream(channel, signal);
    } catch (error) {
      if (signal.aborted) return;
      if (error.status === 404) {
        // 旧服务端没有事件流；只留手动刷新，避免恢复到跨浏览器各自轮询。
        channel.postMessage({ manual: true });
        acceptPresence({ manual: true });
        return;
      }
    }
    if (signal.aborted) return;
    // 断流或静默过久不是无人在线；所有窗口一起标记暂不可用，共享重连退避。
    const snapshot = { retryMs: Math.min(presenceDelayMs * 2, presenceMaxRetryMs) };
    acceptPresence(snapshot);
    channel.postMessage(snapshot);
  }
}

async function readPresenceStream(channel, signal) {
  if (signal.aborted) return;
  const controller = new AbortController();
  // 较旧浏览器仍能共享事件流。页面离开和空闲超时都取消本次请求，不依赖较新的 AbortSignal.any。
  const abort = () => controller.abort();
  signal.addEventListener('abort', abort, { once: true });
  let reader;
  let timer;
  const resetTimeout = () => {
    clearTimeout(timer);
    timer = setTimeout(() => controller.abort(), presenceIdleTimeoutMs);
  };
  try {
    resetTimeout();
    // 用 fetch 保留已有授权请求头，不把令牌放进 EventSource 的 URL。
    const response = await api('/api/v1/admin/presence/stream', {
      headers: { Accept: 'text/event-stream' },
      signal: controller.signal,
      stream: true,
      cache: 'no-store',
      onForbidden: () => channel.postMessage({ forbidden: true }),
    });
    if (!response.headers.get('Content-Type')?.startsWith('text/event-stream') || !response.body) {
      throw new Error('Invalid presence stream response.');
    }
    reader = response.body.pipeThrough(new TextDecoderStream()).getReader();
    let pending = '';
    while (!controller.signal.aborted) {
      const { value, done } = await reader.read();
      if (done || controller.signal.aborted) return;
      const frames = (pending + value).split(/\r?\n\r?\n/);
      pending = frames.pop();
      if (pending.length > presenceMaxFrameChars) throw new Error('Presence frame too large.');
      for (const frame of frames) {
        if (frame.length > presenceMaxFrameChars) throw new Error('Presence frame too large.');
        // 服务端每个事件只发一行紧凑 JSON；一个事件可以跨多个网络分片。
        const payload = frame.split(/\r?\n/).find((line) => line.startsWith('data:'));
        if (!payload) continue;
        const { onlineUsers, active5m, asOfUnix } = JSON.parse(payload.slice(5));
        if (![onlineUsers, active5m, asOfUnix].every(Number.isInteger)) throw new Error('Invalid presence snapshot.');
        const snapshot = { onlineUsers, active5m, asOfUnix };
        resetTimeout();
        acceptPresence(snapshot);
        channel.postMessage(snapshot);
      }
    }
  } finally {
    signal.removeEventListener('abort', abort);
    clearTimeout(timer);
    controller.abort();
    reader?.releaseLock();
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
  if (data.manual) {
    stopPresence();
    $('presence-status').textContent = '人数不自动刷新 · 请使用刷新按钮';
    return;
  }
  presenceDelayMs = data.retryMs || presenceConnectDelayMs;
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
    status.textContent = `在线与 5 分钟活跃 · ${time} 更新 · 实时同步`;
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
