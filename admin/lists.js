'use strict';

let ordersState, accountsState, ledger;
let customers = [],
  bills = [],
  coupons = [],
  limits = [];
let pageData = null,
  writing = false,
  exporting = false,
  queryTimer,
  profileAccount = null;
const listState = (type) => ({ orders: ordersState, accounts: accountsState, codes: ledger })[type];
const listSize = { orders: 7, accounts: 8, codes: 8 };

function resetFilters() {
  ordersState = { tab: 'review', method: '', query: '', order: -1, page: 1 };
  accountsState = { tile: 'all', plan: '', query: '', page: 1 };
  ledger = { status: 'all', plan: '', query: '', page: 1, batch: [] };
  Object.assign(overview, { from: '', to: '', chart: 'activity', usage: 7 });
}
function listFilter(type, s) {
  const match = { query: s.query.trim() || undefined, email: s.email };
  if (type === 'orders') return { ...match, status: statusKeys[s.tab], method: methodKeys[s.method] };
  const status = type === 'accounts' ? s.tile : s.status === 'void' ? 'revoked' : s.status;
  return { ...match, status, plan: s.plan === '' ? undefined : planKeys[Number(s.plan)] };
}
function queryList(type, body, signal) {
  return api('/console/' + type, { body, signal });
}
function accountRow(row, id) {
  return {
    id,
    email: row.email,
    tier: planKeys.indexOf(row.plan),
    effective: planKeys.indexOf(row.effectivePlan),
    expires: millis(row.planExpiresAt),
    off: row.disabled,
    used: row.monthlyChars,
    joined: millis(row.createdAt),
    seen: row.lastSeenAt ? millis(row.lastSeenAt) : null,
  };
}
function orderRow(row, idx) {
  const stage = Object.keys(statusKeys).find((k) => statusKeys[k] === row.status);
  const method = Object.keys(methodKeys).find((k) => methodKeys[k] === row.paymentMethod);
  const owner = {
    email: row.email,
    id: idx,
    effective: planKeys.indexOf(row.effectivePlan),
    off: row.disabled,
    expires: millis(row.planExpiresAt),
  };
  return {
    idx,
    number: row.id,
    owner,
    plan: planKeys.indexOf(row.plan),
    cycle: row.cycle,
    days: row.days,
    amount: row.amountCents,
    stage,
    method,
    ref: row.paymentRef,
    created: millis(row.createdAt),
    submitted: millis(row.submittedAt),
    closed: millis(row.confirmedAt ?? row.cancelledAt),
    reason: row.cancelReason,
    receipt: row.receipt ?? 'unknown',
  };
}
function codeRow(row, id) {
  return {
    id,
    text: row.code,
    plan: planKeys.indexOf(row.plan),
    days: row.days,
    note: row.note,
    created: millis(row.createdAt),
    email: row.redeemedEmail,
    closed: millis(row.redeemedAt ?? row.revokedAt),
    state: row.redeemedAt ? 'used' : row.revokedAt ? 'void' : 'open',
  };
}
async function loadList(type, signal) {
  const s = listState(type),
    limit = listSize[type];
  const body = { ...listFilter(type, s), limit, offset: (s.page - 1) * limit };
  let data = await queryList(type, body, signal);
  if (body.offset > 0 && body.offset >= data.total) {
    body.offset = Math.max(0, Math.ceil(data.total / limit) - 1) * limit;
    data = await queryList(type, body, signal);
  }
  if (signal.aborted) throw aborted();
  s.page = 1 + body.offset / limit;
  setClock(data.asOfUnix);
  pageData = data;
  if (type === 'orders') {
    const selected = bills[s.order]?.number;
    bills = data.items.map(orderRow);
    s.order = bills.findIndex((o) => o.number === selected);
    setPending(data.summary.pendingReview);
  } else if (type === 'accounts') {
    customers = data.items.map(accountRow);
    limits = planKeys.map((k) => data.summary.quotas[k]);
  } else coupons = data.items.map(codeRow);
}
function searchPage(event) {
  const s = listState(pageType);
  Object.assign(s, { page: 1, query: event.target.value, email: undefined, order: -1 });
  clearTimeout(queryTimer);
  if ($('business').getAttribute('aria-busy') === 'true') pageController?.abort();
  if (event.isComposing) return;
  queryTimer = setTimeout(() => reload(false, true), 350);
}
function setWriting(value) {
  writing = value;
  $('dialog').inert = value;
  $('customer').inert = value;
  $('business').inert = value;
  $('dialog').setAttribute('aria-busy', String(value));
}
for (const dialog of [$('customer'), $('dialog')]) {
  dialog.addEventListener('cancel', (e) => {
    if (writing) e.preventDefault();
  });
}

// 所有写请求只提交一次。超时或断线时提示先核实当前状态，不能自动重放授权或生成操作。
async function mutate(path, body, success, after) {
  if (writing || !session.active) return;
  const auth = session.id,
    button = $('agree');
  const caption = button?.textContent;
  if (button) {
    button.disabled = true;
    button.textContent = '正在提交…';
  }
  setWriting(true);
  let result;
  try {
    result = await api(path, { method: 'POST', body });
  } catch (error) {
    if (auth !== session.id) return;
    const unknown = !error.status || error.status >= 500;
    if (button) {
      button.disabled = unknown || error.status === 409;
      button.textContent = caption;
    }
    const note = unknown ? '请求结果暂时无法确认，请关闭窗口并刷新列表核对，请勿重复提交。' : message(error);
    let box = $('dialogBody').querySelector('.actionError');
    if (!box) {
      box = document.createElement('p');
      box.className = 'actionError';
      box.setAttribute('role', 'alert');
      $('dialogBody').append(box);
    }
    box.textContent = note;
    return;
  } finally {
    if (auth === session.id) setWriting(false);
  }
  if (auth !== session.id) return;
  $('dialog').close();
  $('customer').close();
  if (after?.beforeRefresh) after.beforeRefresh(result);
  const loaded = await reload();
  if (auth !== session.id) return;
  if (after?.show) await after.show(result, loaded);
  toast(success + (loaded ? '' : '，列表刷新失败，请手动刷新'));
}

async function exportList() {
  const view = pageType,
    s = listState(view);
  if (!s || exporting) return;
  const auth = session.id,
    filter = listFilter(view, s),
    signal = pageController.signal;
  const records = [];
  exporting = true;
  try {
    const limit = 200;
    let expected;
    do {
      const data = await queryList(view, { ...filter, limit, offset: records.length }, signal);
      if (auth !== session.id || signal.aborted) return;
      expected ??= data.total;
      if (data.total !== expected || (!data.items.length && records.length !== expected))
        throw failure('导出时列表已发生变化，请刷新后重试。');
      records.push(...data.items);
    } while (records.length < expected);
    if (!records.length) {
      toast('当前筛选下没有可导出的记录');
      return;
    }
    if (new Set(records.map((r) => r.id || r.code || r.email)).size !== expected) throw failure('列表已发生变化，请刷新重试。');
    const sheet = { orders: orderSheet, accounts: accountSheet, codes: codeSheet }[view](records);
    saveCSV(pages[view], sheet);
    if ($('dialog').open) $('dialog').close();
  } catch (error) {
    if (auth === session.id && !signal.aborted) toast(message(error));
  } finally {
    exporting = false;
  }
}
function orderSheet(records) {
  const head = [
    '订单号',
    '账号邮箱',
    '套餐',
    '天数',
    '金额（元）',
    '渠道',
    '交易单号',
    '状态',
    '收款分类',
    '下单时间',
    '提交时间',
    '处理时间',
    '取消原因',
  ];
  return [
    head,
    ...records
      .map(orderRow)
      .map((o) => [
        o.number,
        o.owner.email,
        tierNames[o.plan],
        o.days,
        (o.amount / 100).toFixed(2),
        methods[o.method] || '—',
        o.ref ? "'" + o.ref : '—',
        stages[o.stage],
        o.stage === 'done' ? typeName[o.receipt] : '—',
        dt(o.created),
        dt(o.submitted),
        dt(o.closed),
        o.reason,
      ]),
  ];
}
const header = (title) =>
  `<header class="bizHeader"><div class="heading"><button class="iconbtn mobile" data-b="nav" aria-label="展开导航">${ic('menu')}</button><h1>${title}</h1></div><div class="tools"><span class="stamp">${clockLabel}</span><button class="help" data-x="refresh" aria-label="刷新" title="刷新">${ic('restore')}<span>刷新</span></button><button class="primary" data-b="download" aria-label="导出列表" title="导出筛选后的列表">${ic('download')}<span>导出列表</span></button></div></header>`;
function orderSummary() {
  const s = pageData.summary;
  const oldest = s.oldestSubmittedAt;
  const wait = oldest == null ? '已全部处理' : '最长等待 ' + elapsed(Math.max(0, Math.floor((initialTime - millis(oldest)) / minute)));
  return (
    stat('clock', '待审核', s.pendingReview, wait, 3) +
    stat('receipt', '待支付', s.pendingPayment, '笔订单', 0) +
    stat('check', '今日开通', s.todayFulfilled, `含 ${s.todayTest} 笔测试单`, 2) +
    stat('cash', '今日实收', amountText(s.todayPaidCents), s.todayPaidCents == null ? '账目不完整' : '按确认日', 1)
  );
}
function openOrderGroup(tab, query = '', email) {
  Object.assign(ordersState, { tab, query, method: '', order: -1, page: 1, email });
  goto('orders');
}
function channel(o) {
  return o.method
    ? `<span class="channel ${o.method}">${o.method === 'wx' ? ic('wechat') : '<i>支</i>'}${methods[o.method]}</span>`
    : '—';
}
function orderTabs() {
  return `<div class="queueTabs" role="group" aria-label="订单状态">${Object.entries(stages)
    .map(
      ([k, label]) =>
        `<button data-b="tab" data-v="${k}" aria-pressed="${ordersState.tab === k}">${label}<small>${pageData.summary[{ any: 'all', review: 'pendingReview', wait: 'pendingPayment', done: 'fulfilled', void: 'cancelled' }[k]]}</small></button>`,
    )
    .join('')}</div>`;
}
function renderOrders() {
  $('business').innerHTML =
    header('订单处理') +
    `<div class="statsRow">${orderSummary()}</div><div class="orderSplit">
    <section class="panel orderLeft">${orderTabs()}<div class="bizFilters">${search('orderQuery', ordersState.query, '搜索订单号、邮箱或交易单号')}
      <select id="payChannel" aria-label="收款渠道">${options({ '': '全部渠道', ...methods }, ordersState.method)}</select></div><div id="orderRows"></div></section>
    <aside-panel class="panel orderRight" id="ticket"></aside-panel></div>
    <footer><span>${clockLabel}</span><span>按确认日期统计实收，仅计入已核实足额到账的订单。</span></footer>`;
  $('orderQuery').oninput = searchPage;
  $('payChannel').onchange = (e) => {
    ordersState.method = e.target.value;
    ordersState.page = 1;
    reload(false);
  };
  renderQueue();
}
function renderQueue() {
  const visible = bills,
    s = ordersState;
  if (!visible.some((o) => o.idx === s.order)) s.order = visible[0]?.idx ?? -1;
  const head = `<div class="billLine billHead"><span>订单 / 账号</span><span>套餐</span><span>金额</span><span>渠道</span><span>${s.tab === 'review' ? '等待时长' : '状态'}</span></div>`;
  const items = visible
    .map((o) => {
      const age = Math.max(0, Math.floor((initialTime - o.submitted) / minute));
      const wait = `<span class="waiting ${age >= 60 ? 'long' : ''}">${ic('clock')}${age >= 60 ? Math.floor(age / 60) + '时' : ''}${age % 60}分</span>`;
      return `<button class="billLine" data-b="bill" data-v="${o.idx}" aria-pressed="${o.idx === s.order}">
      <span class="email"><b>${sanitize(o.owner.email)}</b><small>#${sanitize(o.number)}</small></span><span class="purchase">${tier(o.plan)}<small>${lengthText(o)}</small></span><b class="price">${money(o.amount)}</b>
      <span class="method">${channel(o)}</span><span class="billState">${s.tab === 'review' ? wait : status(o.stage)}</span></button>`;
    })
    .join('');
  $('orderRows').innerHTML = visible.length
    ? head + items + pagination(pageData.total, listSize.orders, s.page)
    : empty(s.tab === 'review' && !pageData.summary.pendingReview ? '待审核订单已处理完毕' : '未找到匹配的订单', 'clearOrders');
  $('ticket').innerHTML = s.order < 0 ? '<div class="bizEmpty">选择订单后查看详情</div>' : ticket(bills[s.order]);
}
const mismatch = (o) => !!kind(o.owner) && kind(o.owner) !== o.plan;
const expireAfter = (o) => dt(Math.max(o.owner.expires || 0, initialTime) + o.days * DAY);
function ticket(o) {
  const a = o.owner,
    review = o.stage === 'review',
    waiting = o.stage === 'wait';
  const timing =
    review || waiting
      ? ''
      : kv(o.stage === 'done' ? '开通时间' : '取消时间', dt(o.closed)) +
        kv(o.stage === 'done' ? '收款分类' : '取消原因', o.stage === 'done' ? typeName[o.receipt] : sanitize(o.reason));
  const hint = mismatch(o)
    ? '<p class="alertText">当前套餐与订单档位不同，无法直接开通。请先核对账号权益。</p>'
    : `<p class="afterPlan">${kind(a) ? '续费' : '开通'}后有效至 <b>${expireAfter(o)}</b></p>`;
  return `<div class="ticketTitle"><h2>${review ? '核对订单' : '订单详情'}</h2>${status(o.stage)}</div>
    <div class="billHero"><div><small>#${sanitize(o.number)}</small><b>${money(o.amount)}</b></div><div>${tier(o.plan)}<span>${lengthText(o)} · ${o.days} 天</span></div></div>
    <button class="customerJump" data-b="person" data-v="${a.id}">${badge(a)}<span class="email"><b>${sanitize(a.email)}</b><small>当前套餐　${tierNames[kind(a)]}${a.off ? '　已禁用' : ''}</small></span>${ic('arrow')}</button>
    <div class="billDates">${kv('下单时间', dt(o.created))}${o.submitted ? kv('提交时间', dt(o.submitted)) : ''}${timing}${o.method ? kv('收款渠道', channel(o)) : ''}</div>
    ${o.ref ? `<div class="reference"><span>交易单号</span><div><b>${sanitize(o.ref)}</b><button data-b="copy" data-v="${o.idx}" title="复制交易单号" aria-label="复制交易单号">${ic('copy')}</button></div></div>` : ''}
    ${review ? hint : ''}
    ${waiting ? '<p class="afterPlan">尚未提交付款信息，暂时不能开通。</p>' : ''}
    ${review || waiting ? `<div class="actionBar"><button class="outline caution" data-b="cancel" data-v="${o.idx}">取消订单</button>${review ? `<button class="primary" data-b="review" data-v="${o.idx}" ${mismatch(o) ? 'disabled' : ''}>核实到账并开通</button>` : ''}</div>` : ''}`;
}
function reviewOrder(o) {
  if (o.stage !== 'review' || mismatch(o)) return;
  const a = o.owner;
  openDialog(
    '确认到账并开通',
    hint('请核对收款记录中的交易单号与到账金额。两种分类都会开通真实套餐，仅足额实收计入收入。') +
      kv('订单号', '#' + sanitize(o.number)) +
      kv('账号', sanitize(a.email)) +
      kv('开通套餐', tier(o.plan) + '　' + o.days + ' 天') +
      kv('订单金额', money(o.amount)) +
      kv('交易单号', sanitize(o.ref)) +
      kv('预计到期', expireAfter(o)) +
      (kind(a) && a.expires == null ? hint('当前为永久权益。确认后将改为有到期日的套餐，请先核对。') : '') +
      (a.off ? hint('该账号已禁用。开通套餐不会解除禁用。') : '') +
      `<div class="choices"><label><input type="radio" name="receipt" value="paid">已核实足额到账，计入实收</label><label><input type="radio" name="receipt" value="test">测试订单，不计入实收</label></div>` +
      actions('确认开通', true),
  );
  all('input[name=receipt]').forEach((r) => (r.onchange = () => ($('agree').disabled = false)));
  $('agree').onclick = () => {
    const type = document.querySelector('input[name=receipt]:checked')?.value;
    if (!type || o.stage !== 'review' || mismatch(o)) return;
    mutate(
      '/orders/' + encodeURIComponent(o.number) + '/confirm?receipt=' + type,
      undefined,
      type === 'paid' ? '订单已开通，已计入实收' : '测试单已开通，未计入实收',
    );
  };
}
function cancelOrder(o) {
  if (!['review', 'wait'].includes(o.stage)) return;
  openDialog(
    '取消订单',
    kv('订单号', '#' + sanitize(o.number)) +
      kv('账号', sanitize(o.owner.email)) +
      '<label class="bizField">取消原因<input id="why" placeholder="填写用户可见的取消原因" required maxlength="80"></label>' +
      '<p>用户将看到该原因。取消订单不会发起退款。</p>' +
      actions('确认取消订单', true, true),
  );
  $('why').oninput = () => ($('agree').disabled = !$('why').value.trim());
  $('agree').onclick = () => {
    if (!['review', 'wait'].includes(o.stage) || !$('why').value.trim()) return;
    mutate('/orders/' + encodeURIComponent(o.number) + '/cancel', { reason: $('why').value.trim() }, '订单已取消');
  };
}
async function copyRef(o) {
  try {
    await navigator.clipboard.writeText(o.ref);
    toast('交易单号已复制');
  } catch {
    const range = document.createRange();
    range.selectNodeContents(document.querySelector('.reference b'));
    getSelection().removeAllRanges();
    getSelection().addRange(range);
    toast('已选中单号，可手动复制');
  }
}
function businessAction(button) {
  const cmd = button.dataset.b,
    v = button.dataset.v,
    id = Number(v),
    o = bills[id],
    s = listState(pageType);
  if (cmd === 'nav') {
    setNav(true);
    return;
  }
  if (cmd === 'orders' || cmd === 'accounts') {
    goto(cmd);
    return;
  }
  if (!s || !pageData) return;
  switch (cmd) {
    case 'tab':
      Object.assign(s, { tab: v, page: 1, order: -1 });
      reload(false);
      break;
    case 'plan':
      Object.assign(s, { plan: v, page: 1 });
      reload(false);
      break;
    case 'tile':
      Object.assign(s, { tile: s.tile === v ? 'all' : v, plan: '', query: '', page: 1 });
      reload(false);
      break;
    case 'prev':
    case 'next':
      s.page += cmd === 'prev' ? -1 : 1;
      reload(false);
      break;
    case 'clearOrders':
      openOrderGroup('any');
      break;
    case 'clearAccounts':
      Object.assign(s, { tile: 'all', plan: '', query: '', page: 1 });
      reload(false);
      break;
    case 'bill':
      ordersState.order = id;
      renderQueue();
      if (innerWidth <= 1130) $('ticket').scrollIntoView({ block: 'start' });
      break;
    case 'locate':
      openOrderGroup('any', v);
      break;
    case 'history':
      openOrderGroup('any', profileAccount.email, profileAccount.email);
      break;
    case 'redemptions':
      Object.assign(ledger, { page: 1, query: profileAccount.email, email: profileAccount.email, plan: '', status: 'used' });
      goto('codes');
      break;
    case 'person':
      showProfile(pageType === 'orders' ? o.owner.email : customers[id].email, id);
      break;
    case 'copy':
      copyRef(o);
      break;
    case 'cancel':
      cancelOrder(o);
      break;
    case 'review':
      reviewOrder(o);
      break;
    case 'disable':
      toggleUser(profileAccount);
      break;
    case 'alter':
      changePlan(profileAccount);
      break;
    case 'upgrade':
      upgrade(profileAccount);
      break;
    case 'download':
      exportList();
      break;
  }
}
