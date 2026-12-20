'use strict';

// 管理令牌只放 sessionStorage：关闭标签即失效；不写 localStorage，也不进 URL。
const TOKEN_KEY = 'ft-admin-token';
const SVG_NS = 'http://www.w3.org/2000/svg';
const state = {
  token: sessionStorage.getItem(TOKEN_KEY) || '',
  view: 'overview',
  usageDays: 7,
  accounts: { offset: 0, limit: 20, total: 0, query: '', plan: '' },
  orders: { status: 'pending_review', offset: 0, limit: 20, total: 0 },
  codes: { status: 'open', offset: 0, limit: 20, total: 0 },
};

let authRequest = 0;
let ordersRequest = 0;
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
  closeSelectMenu();
  closeDialog(null);
  state.token = '';
  state.view = 'overview';
  resetOverview();
  siteStats.reset();
  resetDiagnostics();
  ordersRequest++;
  setOrderBadge(0, ++orderBadgeRequest);
  accountRequest++;
  $('accounts').replaceChildren();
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

let openSelect = null;
let openTrigger = null;

function selectedLabel(select) {
  return select.selectedOptions[0]?.textContent ?? select.options[0]?.textContent ?? '';
}

function closeSelectMenu(restoreFocus = false) {
  const menu = $('select-menu');
  if (!menu) return;
  const trigger = openTrigger;
  menu.classList.add('hidden');
  trigger?.classList.remove('open');
  trigger?.setAttribute('aria-expanded', 'false');
  openSelect = null;
  openTrigger = null;
  if (restoreFocus) trigger?.focus({ preventScroll: true });
}

function selectMenu() {
  let menu = $('select-menu');
  if (menu) return menu;
  menu = create('div', 'ft-select-menu hidden');
  menu.id = 'select-menu';
  menu.setAttribute('role', 'listbox');
  // 共享一个弹出层，账号表翻页重建行时不用为每个 select 留一个 body 子节点。
  menu.addEventListener('keydown', (event) => {
    const items = [...menu.querySelectorAll('.ft-select-option')];
    const index = items.indexOf(document.activeElement);
    if (event.key === 'ArrowDown' || event.key === 'ArrowUp') {
      event.preventDefault();
      const step = event.key === 'ArrowDown' ? 1 : -1;
      const next = items[(index + step + items.length) % items.length];
      next?.focus({ preventScroll: true });
    } else if (event.key === 'Home' || event.key === 'End') {
      event.preventDefault();
      items[event.key === 'Home' ? 0 : items.length - 1]?.focus({ preventScroll: true });
    } else if (event.key === 'Escape') {
      event.preventDefault();
      event.stopPropagation();
      closeSelectMenu(true);
    }
  });
  document.body.append(menu);
  return menu;
}

function openSelectMenu(select, trigger) {
  const menu = selectMenu();
  if (openSelect === select && !menu.classList.contains('hidden')) {
    closeSelectMenu();
    return;
  }
  closeSelectMenu();

  openSelect = select;
  openTrigger = trigger;
  menu.replaceChildren();
  [...select.options].forEach((option) => {
    const item = create('button', 'ft-select-option', option.textContent);
    item.type = 'button';
    item.setAttribute('role', 'option');
    item.setAttribute('aria-selected', option.selected ? 'true' : 'false');
    if (option.selected) item.classList.add('selected');
    const check = create('span', 'ft-select-check', '✓');
    item.append(check);
    item.addEventListener('click', () => {
      select.value = option.value;
      select.dispatchEvent(new Event('change', { bubbles: true }));
      closeSelectMenu(true);
    });
    menu.append(item);
  });

  const rect = trigger.getBoundingClientRect();
  // 弹出层挂 body、fixed 定位，避免被 .table-wrap 的横向滚动裁剪；下方放不下时翻到上方。
  const width = Math.min(Math.max(rect.width, 136), window.innerWidth - 16);
  menu.style.width = `${width}px`;
  menu.classList.remove('hidden');
  const height = menu.getBoundingClientRect().height;
  menu.style.left = `${Math.max(8, Math.min(rect.left, window.innerWidth - width - 8))}px`;
  menu.style.top = `${rect.bottom + 4 + height > window.innerHeight - 8 ? Math.max(8, rect.top - height - 4) : rect.bottom + 4}px`;
  trigger.classList.add('open');
  trigger.setAttribute('aria-expanded', 'true');
  const selected = menu.querySelector('.ft-select-option.selected') ?? menu.firstElementChild;
  selected?.focus({ preventScroll: true });
}

function enhanceSelect(select) {
  if (select.dataset.enhanced === 'true') return;
  select.dataset.enhanced = 'true';

  // 保留原生 select 作为状态容器，只隐藏、不移除：表单提交、.value 和现有 change 事件路径都不变。
  const wrapper = create('div', 'ft-select');
  const trigger = create('button', 'ft-select-trigger');
  trigger.type = 'button';
  trigger.setAttribute('aria-haspopup', 'listbox');
  trigger.setAttribute('aria-expanded', 'false');
  trigger.setAttribute('aria-controls', 'select-menu');
  const label = create('span', 'ft-select-label', selectedLabel(select));
  trigger.append(label, create('span', 'ft-select-chevron'));

  select.parentNode.insertBefore(wrapper, select);
  wrapper.append(select, trigger);
  select.classList.add('ft-select-native');
  select.tabIndex = -1;
  select.setAttribute('aria-hidden', 'true');
  if (select.getAttribute('aria-label')) {
    trigger.setAttribute('aria-label', select.getAttribute('aria-label'));
  }

  trigger.addEventListener('click', (event) => {
    event.stopPropagation();
    openSelectMenu(select, trigger);
  });
  trigger.addEventListener('keydown', (event) => {
    if (event.key !== 'ArrowDown' && event.key !== 'ArrowUp') return;
    event.preventDefault();
    openSelectMenu(select, trigger);
  });
  select.addEventListener('change', () => {
    label.textContent = selectedLabel(select);
  });
}

document.addEventListener('pointerdown', (event) => {
  if (!openSelect && !openTrigger) return;
  const menu = $('select-menu');
  if (menu?.contains(event.target) || openTrigger?.contains(event.target)) return;
  closeSelectMenu();
});
document.addEventListener('keydown', (event) => {
  if (event.key === 'Escape') closeSelectMenu(true);
});
window.addEventListener('resize', () => closeSelectMenu());
window.addEventListener('scroll', () => closeSelectMenu(), true);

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

function formatBytes(bytes) {
  const value = Number(bytes || 0);
  if (value < 1024) return `${value} B`;
  if (value < 1024 * 1024) return `${(value / 1024).toFixed(1)} KB`;
  return `${(value / 1024 / 1024).toFixed(2)} MB`;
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

// yearly 是 v141 停售年付前的历史订单，后台仍要能读懂；新订单只有 monthly / quarterly。
function cycleName(cycle) {
  return { monthly: '月付', quarterly: '季付', yearly: '年付' }[cycle] || cycle || '—';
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

// 升级只升一档：Lite→Pro、Pro→Max；Max 已是最高档，没有升级入口。
const UPGRADE_TARGETS = { light: 'standard', standard: 'max' };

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
  orders: { title: '订单处理', subtitle: '核对到账后直接开通，交易单号全局唯一' },
  overview: { title: '运营概览', subtitle: '增长、订阅与网关用量' },
  site: { title: '官网统计', subtitle: 'ftranslation.cn · 按北京时间统计，不含软件更新' },
  accounts: { title: '账号', subtitle: '按当前权益筛选 · 已过期的套餐归免费，禁用状态单独列出' },
  codes: { title: '激活码', subtitle: '生成、兑换与作废' },
  gateway: { title: '网关健康', subtitle: '请求、失败与 SQLite 数据库健康' },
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

function formatShortTime(unix) {
  if (!unix) return '—';
  const date = new Date(unix * 1000);
  const pad = (value) => String(value).padStart(2, '0');
  return `${pad(date.getMonth() + 1)}-${pad(date.getDate())} ${pad(date.getHours())}:${pad(date.getMinutes())}`;
}

// ---------- 对话框 ----------
// 后台的确认/取消原来用 window.confirm/prompt，样式和页面完全脱节；
// 这里用同一套卡片样式，并把订单摘要放进确认框，减少点错的可能。
let dialogClose = null;

function openDialog(options) {
  if (dialogClose) return Promise.resolve(null);
  return new Promise((resolve) => {
    const backdrop = $('dialog');
    $('dialog-title').textContent = options.title || '';
    $('dialog-body').replaceChildren(...(options.body || []));

    const actions = $('dialog-actions');
    actions.replaceChildren();
    const cancel = create('button', 'ghost', options.cancelText || '取消');
    const confirm = create('button', options.danger ? 'danger' : 'primary',
      options.confirmText || '确定');
    cancel.type = 'button';
    confirm.type = 'button';
    if (options.validate) {
      confirm.disabled = true;
      $('dialog-body').onchange = () => { confirm.disabled = !options.validate(); };
    }

    const previous = document.activeElement;
    // aria-modal 只是告知读屏，浏览器不会真的把背景隔开。对话框打开期间给两个
    // 顶层容器加 inert，Tab 与指针都进不去背景；关闭时按原值恢复。
    const background = [$('app'), $('login')].filter(Boolean);
    const previousInert = background.map((element) => element.inert);
    background.forEach((element) => { element.inert = true; });

    // 焦点陷阱：Tab / Shift+Tab 在对话框内部循环，不能跑到被 inert 的背景里。
    const trapFocus = (event) => {
      if (event.key !== 'Tab') return;
      const items = [...backdrop.querySelectorAll(
        'button, [href], input, select, textarea, [tabindex]:not([tabindex="-1"])',
      )].filter((element) => !element.disabled && !element.hidden);
      if (!items.length) {
        event.preventDefault();
        return;
      }
      const first = items[0];
      const last = items[items.length - 1];
      if (!backdrop.contains(document.activeElement)) {
        event.preventDefault();
        (event.shiftKey ? last : first).focus();
      } else if (event.shiftKey && document.activeElement === first) {
        event.preventDefault();
        last.focus();
      } else if (!event.shiftKey && document.activeElement === last) {
        event.preventDefault();
        first.focus();
      }
    };

    const finish = (value) => {
      if (dialogClose !== finish) return;
      dialogClose = null;
      document.removeEventListener('keydown', trapFocus, true);
      background.forEach((element, index) => { element.inert = previousInert[index]; });
      setHidden(backdrop, true);
      $('dialog-body').onchange = null;
      $('dialog-body').replaceChildren();
      $('dialog-actions').replaceChildren();
      previous?.focus?.({ preventScroll: true });
      resolve(value);
    };

    cancel.addEventListener('click', () => finish(null));
    confirm.addEventListener('click', () => {
      const value = options.read ? options.read() : true;
      finish(value === undefined ? true : value);
    });
    actions.append(cancel, confirm);

    dialogClose = finish;
    setHidden(backdrop, false);
    document.addEventListener('keydown', trapFocus, true);
    (options.focus || cancel).focus({ preventScroll: true });
    if (options.focus?.select) options.focus.select();
  });
}

function closeDialog(value = null) {
  if (dialogClose) dialogClose(value);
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
  $('usage-budget-note').textContent = hasSharedSpeech
    ? '内部预算，不是百炼账单；旧网关仍共享语音预算'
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

  const head = create('tr');
  ['来源', '请求', '字符', '成本估算'].forEach((text) => head.append(create('th', '', text)));
  const thead = create('thead');
  thead.append(head);
  const tbody = create('tbody');
  if (data.bySource.length === 0) {
    const row = create('tr');
    const cell = create('td', 'muted', '窗口内没有用量');
    cell.colSpan = 4;
    row.append(cell);
    tbody.append(row);
  } else {
    data.bySource.forEach((item) => {
      const row = create('tr');
      row.append(
        create('td', '', sourceLabel(item.source)),
        create('td', '', formatNumber(item.requests)),
        create('td', '', formatNumber(item.chars)),
        create('td', '', formatYuan(item.costMicros)),
      );
      tbody.append(row);
    });
  }
  const table = create('table');
  table.append(thead, tbody);
  $('usage-sources').replaceChildren(table);
}

let accountRequest = 0;
async function loadAccounts() {
  closeSelectMenu();
  const request = ++accountRequest;
  $('accounts-prev').disabled = $('accounts-next').disabled = true;
  $('account-summary').textContent = $('accounts-page').textContent = '';
  $('accounts').replaceChildren(create('p', 'muted', '正在查询账号…'));
  const params = new URLSearchParams({
    limit: String(state.accounts.limit),
    offset: String(state.accounts.offset),
  });
  if (state.accounts.query) params.set('query', state.accounts.query);
  if (state.accounts.plan) params.set('effectivePlan', state.accounts.plan);
  let data;
  try {
    data = await api(`/api/v1/admin/accounts?${params.toString()}`);
  } catch (error) {
    if (request !== accountRequest) return;
    $('accounts').replaceChildren(create('p', 'error', '账号查询失败，请刷新重试'));
    throw error;
  }
  if (request !== accountRequest) return;
  // 改套餐可能把最后一行移出当前筛选，不能停在末页之后。
  if (!data.items.length && state.accounts.offset > 0) {
    state.accounts.offset = Math.max(0, Math.ceil(data.total / state.accounts.limit) - 1) * state.accounts.limit;
    return loadAccounts();
  }

  const head = create('tr');
  ['邮箱', '有效套餐', '到期', '最近设备登记', '本周期字符', '状态', '操作'].forEach((text) =>
    head.append(create('th', '', text)));
  const thead = create('thead');
  thead.append(head);
  const tbody = create('tbody');
  if (data.items.length === 0) {
    const row = create('tr');
    const cell = create('td', 'muted', '没有匹配的账号');
    cell.colSpan = 7;
    row.append(cell);
    tbody.append(row);
  } else {
    data.items.forEach((item) => {
      const row = create('tr');
      const tier = labeledCell('有效套餐');
      const label = create('div', 'cell-stack');
      label.append(create('strong', '', planName(item.effectivePlan)));
      if (item.effectivePlan !== item.plan) label.append(create('span', 'sub', `${planName(item.plan)} 已过期`));
      tier.append(label);
      const emailCell = labeledCell('邮箱', 'account-email', item.email);
      emailCell.title = item.email;
      row.append(emailCell);
      row.append(tier);
      row.append(labeledCell('到期', '', item.plan !== 'free' && item.planExpiresAt == null ? '永久' : beijingTime(item.planExpiresAt)));
      row.append(labeledCell('最近设备登记', '', beijingTime(item.lastSeenAt)));
      row.append(labeledCell('本周期字符', '', formatNumber(item.monthlyChars)));
      const statusCell = labeledCell('状态');
      statusCell.append(create('span', item.disabled ? 'badge disabled' : 'badge ok', item.disabled ? '已禁用' : '正常'));
      row.append(statusCell);

      const actions = create('div', 'row-actions');
      const select = create('select');
      select.setAttribute('aria-label', '套餐');
      ['free', 'light', 'standard', 'max'].forEach((plan) => {
        const option = create('option', '', planName(plan));
        option.value = plan;
        option.selected = item.plan === plan;
        select.append(option);
      });
      const days = create('input');
      days.type = 'number';
      days.min = '0';
      days.max = '3650';
      days.value = '30';
      days.required = true;
      days.title = '必填；0 = 永久，正数 = 相对天数';
      days.setAttribute('aria-label', '开通天数');
      const apply = create('button', 'ghost', '改套餐');
      apply.type = 'button';
      apply.addEventListener('click', () => changePlan(item.email, select.value, days.value, apply));
      const toggle = create('button', item.disabled ? 'ghost' : 'danger', item.disabled ? '解禁' : '禁用');
      toggle.type = 'button';
      toggle.addEventListener('click', () => toggleAccount(item.email, !item.disabled, toggle));
      actions.append(select, days, apply);
      enhanceSelect(select);
      // 生效中的 Lite / Pro 各显示一档升级：升级不重新发额度，也不顺延天数。
      const upgradeTarget = item.disabled ? null : UPGRADE_TARGETS[item.effectivePlan];
      if (upgradeTarget) {
        const upgrade = create('button', 'primary', `升级 ${planName(upgradeTarget)}`);
        upgrade.type = 'button';
        upgrade.title = '补差价升级，保留到期时间和本周期已用字符';
        upgrade.addEventListener('click', () => upgradeAccount(item.email, upgradeTarget, upgrade));
        actions.append(upgrade);
      }
      actions.append(toggle);
      const actionsCell = labeledCell('操作', 'cell-actions');
      actionsCell.append(actions);
      row.append(actionsCell);
      tbody.append(row);
    });
  }

  const table = create('table');
  table.append(thead, tbody);
  $('accounts').replaceChildren(table);

  const page = Math.floor(state.accounts.offset / state.accounts.limit) + 1;
  const pages = Math.max(1, Math.ceil(data.total / state.accounts.limit));
  $('account-summary').textContent = `共 ${formatNumber(data.total)} 个账号 · 含禁用账号 · 北京时间`;
  $('accounts-page').textContent = `第 ${page} / ${pages} 页 · 共 ${formatNumber(data.total)} 个`;
  $('accounts-prev').disabled = state.accounts.offset === 0;
  $('accounts-next').disabled = state.accounts.offset + state.accounts.limit >= data.total;
}

function beijingTime(unix) {
  return unix ? new Date(unix * 1000).toLocaleString('zh-CN', { timeZone: 'Asia/Shanghai', hour12: false }) : '—';
}

async function changePlan(email, plan, rawDays, button) {
  // 普通改套餐不发送 days=null；升级按钮是例外，见 upgradeAccount。
  const text = String(rawDays ?? '').trim();
  const isFree = plan === 'free';
  if (!isFree && text === '') {
    toast('请填写天数：0 = 永久，正数 = 相对天数', true);
    return;
  }
  const days = isFree ? 0 : Number(text);
  if (!isFree && (!Number.isInteger(days) || days < 0 || days > 3650)) {
    toast('天数必须是 0–3650 的整数', true);
    return;
  }
  const duration = isFree ? '清除到期时间' : days === 0 ? '永久' : `${days} 天`;
  const ok = await openDialog({
    title: '修改套餐',
    body: [create('p', 'muted', `把 ${email} 改为 ${planName(plan)}（${duration}）？`)],
    confirmText: '确认修改',
    danger: isFree,
  });
  if (!ok) return;
  button.disabled = true;
  try {
    // 邮箱里的 @ 走 URL 编码，避免被当成路径分段。
    await api(`/api/v1/admin/accounts/${encodeURIComponent(email)}/plan`, {
      method: 'POST',
      body: JSON.stringify({ plan, days }),
    });
    toast(`${email} 已改为 ${planName(plan)}`);
    await loadAccounts();
  } catch (error) {
    toast(error.message, true);
  } finally {
    button.disabled = false;
  }
}

async function upgradeAccount(email, targetPlan, button) {
  // days=null 让服务端保留原到期时间；用量表不动，所以本周期已用字符继续计入新档额度。
  // 套餐的传输名仍是 light/standard/max，显示名才是 Lite/Pro/Max；改传输名要连客户端和存量令牌一起迁移。
  const ok = await openDialog({
    title: '补差价升级',
    body: [create('p', 'muted',
      `确认已收到差价，把 ${email} 升级到 ${planName(targetPlan)}？到期日不变，本周期已用字符继续计入，不重置额度。`)],
    confirmText: '确认升级',
  });
  if (!ok) return;
  button.disabled = true;
  try {
    await api(`/api/v1/admin/accounts/${encodeURIComponent(email)}/plan`, {
      method: 'POST',
      body: JSON.stringify({ plan: targetPlan, days: null }),
    });
    toast(`${email} 已升级 ${planName(targetPlan)}，到期时间不变`);
    await loadAccounts();
  } catch (error) {
    toast(error.message, true);
  } finally {
    button.disabled = false;
  }
}

async function toggleAccount(email, disable, button) {
  if (disable) {
    const ok = await openDialog({
      title: '禁用账号',
      body: [create('p', 'muted', `禁用 ${email}？现有登录会立即失效。`)],
      confirmText: '禁用',
      danger: true,
    });
    if (!ok) return;
  }
  button.disabled = true;
  try {
    await api(`/api/v1/admin/accounts/${encodeURIComponent(email)}/${disable ? 'disable' : 'enable'}`, {
      method: 'POST',
    });
    toast(`${email} 已${disable ? '禁用' : '解禁'}`);
    await loadAccounts();
  } catch (error) {
    toast(error.message, true);
  } finally {
    button.disabled = false;
  }
}

function selectOrderStatus(status) {
  state.orders.status = status;
  state.orders.offset = 0;
  document.querySelectorAll('#order-tabs button').forEach(item =>
    item.classList.toggle('active', item.dataset.status === status));
}

async function loadOrders() {
  closeSelectMenu();
  const { status, limit, offset } = state.orders;
  const request = ++ordersRequest;
  const badgeRequest = status === 'pending_review' ? ++orderBadgeRequest : null;
  const params = new URLSearchParams({ status, limit: String(limit), offset: String(offset) });
  const data = await api(`/api/v1/admin/orders?${params.toString()}`);
  if (badgeRequest !== null) setOrderBadge(data.total, badgeRequest);
  if (request !== ordersRequest) return;

  if (data.items.length === 0) {
    $('orders').replaceChildren(emptyState(
      '暂无订单',
      status === 'pending_review'
        ? '新的付款提交后会出现在这里。'
        : '换一个状态看看，或等待新的订单。'));
  } else {
    $('orders').replaceChildren(renderOrdersTable(data.items));
  }

  const page = Math.floor(offset / limit) + 1;
  const pages = Math.max(1, Math.ceil(data.total / limit));
  $('orders-page').textContent = `第 ${page} / ${pages} 页 · 共 ${formatNumber(data.total)} 笔`;
  $('orders-prev').disabled = offset === 0;
  $('orders-next').disabled = offset + limit >= data.total;
}

function renderOrdersTable(items) {
  const head = create('tr');
  ['订单', '账号', '套餐', '金额', '收款', '交易单号', '状态', '操作']
    .forEach((text) => head.append(create('th', '', text)));
  const thead = create('thead');
  thead.append(head);
  const tbody = create('tbody');

  items.forEach((item) => {
    const row = create('tr');

    const orderCell = labeledCell('订单');
    const orderStack = create('div', 'cell-stack');
    orderStack.title = formatTime(item.submittedAt || item.createdAt);
    orderStack.append(
      create('span', 'order-id', '#' + item.id.slice(0, 8).toUpperCase()),
      create('span', 'sub', formatShortTime(item.submittedAt || item.createdAt)));
    orderCell.append(orderStack);
    row.append(orderCell);

    const emailCell = labeledCell('账号', 'account-email', item.email);
    emailCell.title = item.email;
    row.append(emailCell);

    const planCell = labeledCell('套餐');
    const planStack = create('div', 'cell-stack');
    planStack.append(
      create('span', 'cell-strong', planName(item.plan)),
      create('span', 'sub', `${cycleName(item.cycle)} · ${item.days} 天`));
    planCell.append(planStack);
    row.append(planCell);

    row.append(labeledCell('金额', 'cell-amount', `¥${(item.amountCents / 100).toFixed(2)}`));

    const methodCell = labeledCell('收款');
    if (item.paymentMethod) {
      methodCell.append(create('span', 'method ' + item.paymentMethod,
        item.paymentMethod === 'wechat' ? '微信'
          : item.paymentMethod === 'alipay' ? '支付宝' : item.paymentMethod));
    } else {
      methodCell.append(create('span', 'muted', '—'));
    }
    row.append(methodCell);

    const refCell = labeledCell('交易单号');
    if (item.paymentRef) {
      const refWrap = create('div', 'ref-cell');
      const text = create('span', 'ref-text', item.paymentRef);
      text.title = item.paymentRef;
      const copy = create('button', 'ghost small', '复制');
      copy.type = 'button';
      copy.addEventListener('click', async () => {
        try {
          await navigator.clipboard.writeText(item.paymentRef);
          toast('交易单号已复制');
        } catch {
          toast('复制失败，请手动选择', true);
        }
      });
      refWrap.append(text, copy);
      refCell.append(refWrap);
    } else {
      refCell.append(create('span', 'muted', '—'));
    }
    row.append(refCell);

    const statusCell = labeledCell('状态');
    statusCell.append(create('span', 'status-pill ' + item.status, orderStatusText(item.status)));
    row.append(statusCell);

    const actions = create('div', 'row-actions');
    if (item.status === 'pending_review') {
      const confirmButton = create('button', 'primary small', '确认开通');
      confirmButton.type = 'button';
      confirmButton.addEventListener('click', () => confirmOrder(item));
      const cancelButton = create('button', 'danger small', '取消');
      cancelButton.type = 'button';
      cancelButton.addEventListener('click', () => cancelOrder(item));
      actions.append(confirmButton, cancelButton);
    } else if (item.status === 'pending_payment') {
      const cancelButton = create('button', 'danger small', '取消');
      cancelButton.type = 'button';
      cancelButton.addEventListener('click', () => cancelOrder(item));
      actions.append(cancelButton);
    } else {
      actions.append(create('span', 'muted', '—'));
    }
    const actionCell = labeledCell('操作', 'cell-actions');
    actionCell.append(actions);
    row.append(actionCell);
    tbody.append(row);
  });

  const table = create('table', 'orders-table');
  table.append(thead, tbody);
  return table;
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

async function loadOrdersBadge() {
  const request = ++orderBadgeRequest;
  const data = await api('/api/v1/admin/orders?status=pending_review&limit=1');
  setOrderBadge(data.total, request);
}

function orderStatusText(status) {
  return { pending_payment: '待支付', pending_review: '待审核', fulfilled: '已开通', cancelled: '已取消' }[status] || status;
}

async function confirmOrder(item) {
  const summary = create('dl', 'dialog-summary');
  [
    ['账号', item.email],
    ['套餐', `${planName(item.plan)} · ${cycleName(item.cycle)} · ${item.days} 天`],
    ['金额', `¥${(item.amountCents / 100).toFixed(2)}`],
    ['交易单号', item.paymentRef || '—'],
  ].forEach(([label, value]) => summary.append(create('dt', '', label), create('dd', '', value)));

  const classification = create('select', 'dialog-input');
  classification.setAttribute('aria-label', '收款分类');
  classification.append(new Option('请选择收款分类', ''), new Option('已核实足额到账 · 计入实收', 'paid'),
    new Option('测试订单 · 不计入实收', 'test'));
  const receipt = await openDialog({
    title: '确认到账并开通',
    body: [
      create('p', 'muted', '请核对交易单号和实际到账金额。金额不符时请取消操作。'),
      summary,
      classification,
      create('p', 'dialog-warning', '两种分类都会立即开通套餐，确认后不可撤销。'),
    ],
    validate: () => Boolean(classification.value),
    read: () => classification.value,
    confirmText: '确认开通',
  });
  if (!receipt) return;

  const requestAuth = authRequest;

  try {
    await api(`/api/v1/admin/orders/${item.id}/confirm?receipt=${receipt}`, { method: 'POST' });
    if (requestAuth !== authRequest) return;
    toast(receipt === 'paid' ? '已确认到账并开通' : '测试订单已开通，不计入实收');
    await loadView('orders');
  } catch (error) {
    if (requestAuth !== authRequest) return;
    // 账号在待审核期间被手工改过套餐时，直接确认旧订单会把用户降档。
    const message = error.message === 'order_plan_mismatch'
      ? '账号当前套餐与订单档位不一致：先改回订单档位，或取消订单改走补差价流程'
      : error.message;
    toast(message, true);
  }
}

async function cancelOrder(item) {
  const input = create('input', 'dialog-input');
  input.type = 'text';
  input.value = '未收到款项';
  input.maxLength = 80;

  const reason = await openDialog({
    title: '取消订单',
    body: [
      create('p', 'muted', `取消 ${item.email} 的这笔订单？原因会显示给用户并留档。`),
      input,
    ],
    confirmText: '取消订单',
    danger: true,
    focus: input,
    read: () => input.value.trim(),
  });
  if (reason === null) return;

  const requestAuth = authRequest;

  try {
    await api(`/api/v1/admin/orders/${item.id}/cancel`, {
      method: 'POST',
      body: JSON.stringify({ reason: reason || 'admin_cancelled' }),
    });
    if (requestAuth !== authRequest) return;
    toast('订单已取消');
    await loadView('orders');
  } catch (error) {
    if (requestAuth !== authRequest) return;
    toast(error.message, true);
  }
}

async function loadCodes() {
  const params = new URLSearchParams({
    status: state.codes.status,
    limit: String(state.codes.limit),
    offset: String(state.codes.offset),
  });
  const data = await api(`/api/v1/admin/codes?${params.toString()}`);
  const head = create('tr');
  ['码', '套餐', '天数', '备注', '创建时间', '兑换人', '状态', '操作'].forEach((text) =>
    head.append(create('th', '', text)));
  const thead = create('thead');
  thead.append(head);
  const tbody = create('tbody');
  if (data.items.length === 0) {
    const row = create('tr');
    const cell = create('td', 'muted', '没有匹配的激活码');
    cell.colSpan = 8;
    row.append(cell);
    tbody.append(row);
  } else {
    data.items.forEach((item) => {
      const statusText = item.revokedAt ? '已作废' : item.redeemedAt ? '已兑换' : '未兑换';
      const statusClass = item.revokedAt ? 'badge disabled' : item.redeemedAt ? 'badge' : 'badge ok';
      const row = create('tr');
      row.append(labeledCell('码', '', item.code));
      row.append(labeledCell('套餐', '', planName(item.plan)));
      row.append(labeledCell('天数', '', formatNumber(item.days)));
      row.append(labeledCell('备注', '', item.note || '—'));
      row.append(labeledCell('创建时间', '', formatTime(item.createdAt)));
      row.append(labeledCell('兑换人', '', item.redeemedEmail || '—'));
      const statusCell = labeledCell('状态');
      statusCell.append(create('span', statusClass, statusText));
      row.append(statusCell);
      const actionCell = labeledCell('操作', 'cell-actions');
      if (!item.redeemedAt && !item.revokedAt) {
        const revoke = create('button', 'danger', '作废');
        revoke.type = 'button';
        revoke.addEventListener('click', () => revokeCode(item.code, revoke));
        actionCell.append(revoke);
      } else {
        actionCell.append(create('span', 'muted', '—'));
      }
      row.append(actionCell);
      tbody.append(row);
    });
  }
  const table = create('table');
  table.append(thead, tbody);
  $('codes').replaceChildren(table);

  const page = Math.floor(state.codes.offset / state.codes.limit) + 1;
  const pages = Math.max(1, Math.ceil(data.total / state.codes.limit));
  $('codes-page').textContent = `第 ${page} / ${pages} 页 · 共 ${formatNumber(data.total)} 张`;
  $('codes-prev').disabled = state.codes.offset === 0;
  $('codes-next').disabled = state.codes.offset + state.codes.limit >= data.total;
}

async function createCodes(event) {
  event.preventDefault();
  const button = event.currentTarget.querySelector('button[type="submit"]');
  button.disabled = true;
  try {
    const note = $('code-note').value.trim();
    const data = await api('/api/v1/admin/codes', {
      method: 'POST',
      body: JSON.stringify({
        plan: $('code-plan').value,
        days: Number($('code-days').value),
        count: Number($('code-count').value),
        note: note || null,
      }),
    });
    showCodeResult(data);
    await loadCodes();
  } catch (error) {
    toast(error.message, true);
  } finally {
    button.disabled = false;
  }
}

function showCodeResult(data) {
  const box = $('code-result');
  const head = create('div', 'section-head');
  head.append(create('strong', '', `已生成 ${data.codes.length} 张 ${planName(data.plan)} ${data.days} 天`));
  const copy = create('button', 'ghost', '复制全部');
  copy.type = 'button';
  copy.addEventListener('click', async () => {
    try {
      await navigator.clipboard.writeText(data.codes.join('\n'));
      toast('已复制');
    } catch {
      toast('复制失败，请手动选择', true);
    }
  });
  head.append(copy);
  box.replaceChildren(
    head,
    create('pre', '', data.codes.join('\n')),
    create('div', 'muted', '这批码已写入账本；把上方状态切到「未兑换」可在列表中找回。'),
  );
  box.classList.remove('hidden');
}

async function revokeCode(code, button) {
  const ok = await openDialog({
    title: '作废激活码',
    body: [create('p', 'muted', `作废 ${code}？作废后不能兑换。`)],
    confirmText: '作废',
    danger: true,
  });
  if (!ok) return;
  button.disabled = true;
  try {
    await api(`/api/v1/admin/codes/${encodeURIComponent(code)}/revoke`, { method: 'POST' });
    toast('已作废');
    await loadCodes();
  } catch (error) {
    toast(error.message, true);
  } finally {
    button.disabled = false;
  }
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
  const loaders = {
    orders: () => state.orders.status === 'pending_review' ? loadOrders() : Promise.all([loadOrders(), loadOrdersBadge()]),
    overview: () => Promise.all([loadOverview(initialOverview), loadUsage()]),
    site: siteStats.load,
    accounts: loadAccounts,
    codes: loadCodes,
    gateway: loadDiagnostics,
  };
  return refresh(loaders[view] || (() => Promise.resolve()));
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
  bindOverview();
  siteStats.bind();
  $('login-form').addEventListener('submit', login);
  $('logout').addEventListener('click', () => showLogin());
  $('refresh').addEventListener('click', () => loadView(state.view));

  document.querySelectorAll('.nav-item').forEach((item) => {
    item.addEventListener('click', () => showView(item.dataset.view));
  });

  $('dialog-close').addEventListener('click', () => closeDialog(null));
  $('dialog').addEventListener('pointerdown', (event) => {
    if (event.target === $('dialog')) closeDialog(null);
  });
  document.addEventListener('keydown', (event) => {
    if (event.key === 'Escape' && dialogClose) {
      event.preventDefault();
      closeDialog(null);
    }
  });
  document.querySelectorAll('[data-days]').forEach((button) => {
    button.addEventListener('click', () => {
      state.usageDays = Number(button.dataset.days);
      document.querySelectorAll('[data-days]').forEach((item) =>
        item.classList.toggle('active', item === button));
      refresh(loadUsage);
    });
  });
  $('account-plan').addEventListener('change', () => {
    if (state.view === 'accounts') $('account-search').requestSubmit();
  });
  $('account-search').addEventListener('submit', (event) => {
    event.preventDefault();
    state.accounts.query = $('account-query').value.trim();
    state.accounts.plan = $('account-plan').value;
    state.accounts.offset = 0;
    refresh(loadAccounts);
  });
  $('accounts-prev').addEventListener('click', () => {
    state.accounts.offset = Math.max(0, state.accounts.offset - state.accounts.limit);
    refresh(loadAccounts);
  });
  $('accounts-next').addEventListener('click', () => {
    state.accounts.offset += state.accounts.limit;
    refresh(loadAccounts);
  });
  $('order-tabs').addEventListener('click', (event) => {
    const button = event.target.closest('button[data-status]');
    if (!button) return;
    selectOrderStatus(button.dataset.status);
    refresh(loadOrders);
  });
  $('orders-prev').addEventListener('click', () => {
    state.orders.offset = Math.max(0, state.orders.offset - state.orders.limit);
    refresh(loadOrders);
  });
  $('orders-next').addEventListener('click', () => {
    state.orders.offset += state.orders.limit;
    refresh(loadOrders);
  });
  $('order-refresh').addEventListener('click', () => loadView('orders'));
  $('code-form').addEventListener('submit', createCodes);
  $('code-status').addEventListener('change', () => {
    state.codes.status = $('code-status').value;
    state.codes.offset = 0;
    refresh(loadCodes);
  });
  $('codes-prev').addEventListener('click', () => {
    state.codes.offset = Math.max(0, state.codes.offset - state.codes.limit);
    refresh(loadCodes);
  });
  $('codes-next').addEventListener('click', () => {
    state.codes.offset += state.codes.limit;
    refresh(loadCodes);
  });
  $('code-refresh').addEventListener('click', () => refresh(loadCodes));
}

bind();
['account-plan', 'code-plan', 'code-status'].forEach((id) => enhanceSelect($(id)));
if (state.token) {
  showApp();
  showView(state.view);
} else {
  showLogin();
}
