'use strict';

const lists = (() => {
  let accountRequest = 0;
  let ordersRequest = 0;

  // 账号、订单和待审核角标各有独立请求序号，退出时须一起作废。
  function reset() {
    ordersRequest++;
    setOrderBadge(0, ++orderBadgeRequest);
    accountRequest++;
    $('accounts').replaceChildren();
  }

  function bindPager(view, load) {
    $(`${view}-prev`).addEventListener('click', () => {
      const page = state[view];
      page.offset = Math.max(0, page.offset - page.limit);
      refresh(load);
    });
    $(`${view}-next`).addEventListener('click', () => {
      const page = state[view];
      page.offset += page.limit;
      refresh(load);
    });
  }

  function renderPager(view, { offset, limit }, total, unit) {
    const page = Math.floor(offset / limit) + 1;
    const pages = Math.max(1, Math.ceil(total / limit));
    $(`${view}-page`).textContent = `第 ${page} / ${pages} 页 · 共 ${formatNumber(total)} ${unit}`;
    $(`${view}-prev`).disabled = offset === 0;
    $(`${view}-next`).disabled = offset + limit >= total;
  }

  function emailCell(label, email) {
    const cell = labeledCell(label, 'account-email', email);
    cell.title = email;
    return cell;
  }

  function actionButton(className, label, onClick) {
    const button = create('button', className, label);
    button.type = 'button';
    button.addEventListener('click', onClick);
    return button;
  }

  function copyButton(className, label, read, success) {
    return actionButton(className, label, async () => {
      try {
        // 剪贴板授权依赖当前点击手势，取值后直接写入，不延迟到下一轮事件。
        await navigator.clipboard.writeText(read());
        toast(success);
      } catch {
        toast('复制失败，请手动选择', true);
      }
    });
  }

  // 升级只升一档：Lite→Pro、Pro→Max；Max 已是最高档，没有升级入口。
  const UPGRADE_TARGETS = { light: 'standard', standard: 'max' };

  async function loadAccounts() {
    controls.closeSelectMenu();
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

    $('accounts').replaceChildren(dataTable(
      ['邮箱', '有效套餐', '到期', '最近设备登记', '本周期字符', '状态', '操作'],
      data.items, accountRow, '没有匹配的账号'));
    $('account-summary').textContent = `共 ${formatNumber(data.total)} 个账号 · 含禁用账号 · 北京时间`;
    renderPager('accounts', state.accounts, data.total, '个');
  }

  function accountRow(item) {
    const row = create('tr');
    const tier = labeledCell('有效套餐');
    const label = create('div', 'cell-stack');
    label.append(create('strong', '', planName(item.effectivePlan)));
    if (item.effectivePlan !== item.plan) label.append(create('span', 'sub', `${planName(item.plan)} 已过期`));
    tier.append(label);
    row.append(emailCell('邮箱', item.email));
    row.append(tier);
    row.append(labeledCell('到期', '', item.plan !== 'free' && item.planExpiresAt == null ? '永久' : beijingTime(item.planExpiresAt)));
    row.append(labeledCell('最近设备登记', '', beijingTime(item.lastSeenAt)));
    row.append(labeledCell('本周期字符', '', formatNumber(item.monthlyChars)));
    const statusCell = labeledCell('状态');
    statusCell.append(create('span', item.disabled ? 'badge disabled' : 'badge ok', item.disabled ? '已禁用' : '正常'));
    row.append(statusCell);
    row.append(accountActions(item));
    return row;
  }

  function accountActions(item) {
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
    const apply = actionButton('ghost', '改套餐',
      (event) => changePlan(item.email, select.value, days.value, event.currentTarget));
    const toggle = actionButton(item.disabled ? 'ghost' : 'danger', item.disabled ? '解禁' : '禁用',
      (event) => toggleAccount(item.email, !item.disabled, event.currentTarget));
    actions.append(select, days, apply);
    controls.enhanceSelect(select);
    // 生效中的 Lite / Pro 各显示一档升级：升级不重新发额度，也不顺延天数。
    const upgradeTarget = item.disabled ? null : UPGRADE_TARGETS[item.effectivePlan];
    if (upgradeTarget) {
      const upgrade = actionButton('primary', `升级 ${planName(upgradeTarget)}`,
        (event) => upgradeAccount(item.email, upgradeTarget, event.currentTarget));
      upgrade.title = '补差价升级，保留到期时间和本周期已用字符';
      actions.append(upgrade);
    }
    actions.append(toggle);
    const actionsCell = labeledCell('操作', 'cell-actions');
    actionsCell.append(actions);
    return actionsCell;
  }

  async function updateAccount(email, button, action, success, planChange) {
    button.disabled = true;
    try {
      // 禁用和解禁只发 POST，不能给它们补空对象或 JSON 请求头。
      const options = { method: 'POST' };
      if (planChange) options.body = JSON.stringify(planChange);
      await api(`/api/v1/admin/accounts/${encodeURIComponent(email)}/${action}`, options);
      toast(success);
      await loadAccounts();
    } catch (error) {
      toast(error.message, true);
    } finally {
      button.disabled = false;
    }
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
    const ok = await controls.openDialog({
      title: '修改套餐',
      body: [create('p', 'muted', `把 ${email} 改为 ${planName(plan)}（${duration}）？`)],
      confirmText: '确认修改',
      danger: isFree,
    });
    if (!ok) return;
    return updateAccount(email, button, 'plan', `${email} 已改为 ${planName(plan)}`, { plan, days });
  }

  async function upgradeAccount(email, targetPlan, button) {
    // days=null 让服务端保留原到期时间；用量表不动，所以本周期已用字符继续计入新档额度。
    // 套餐的传输名仍是 light/standard/max，显示名才是 Lite/Pro/Max；改传输名要连客户端和存量令牌一起迁移。
    const ok = await controls.openDialog({
      title: '补差价升级',
      body: [create('p', 'muted',
        `确认已收到差价，把 ${email} 升级到 ${planName(targetPlan)}？到期日不变，本周期已用字符继续计入，不重置额度。`)],
      confirmText: '确认升级',
    });
    if (!ok) return;
    return updateAccount(email, button, 'plan', `${email} 已升级 ${planName(targetPlan)}，到期时间不变`,
      { plan: targetPlan, days: null });
  }

  async function toggleAccount(email, disable, button) {
    if (disable) {
      const ok = await controls.openDialog({
        title: '禁用账号',
        body: [create('p', 'muted', `禁用 ${email}？现有登录会立即失效。`)],
        confirmText: '禁用',
        danger: true,
      });
      if (!ok) return;
    }
    return updateAccount(email, button, disable ? 'disable' : 'enable', `${email} 已${disable ? '禁用' : '解禁'}`);
  }

  // yearly 是 v141 停售年付前的历史订单，后台仍要能读懂；新订单只有 monthly / quarterly。
  function cycleName(cycle) {
    return { monthly: '月付', quarterly: '季付', yearly: '年付' }[cycle] || cycle || '—';
  }

  function formatShortTime(unix) {
    if (!unix) return '—';
    const date = new Date(unix * 1000);
    const pad = (value) => String(value).padStart(2, '0');
    return `${pad(date.getMonth() + 1)}-${pad(date.getDate())} ${pad(date.getHours())}:${pad(date.getMinutes())}`;
  }

  function statusQuery({ status, limit, offset }) {
    return new URLSearchParams({ status, limit: String(limit), offset: String(offset) });
  }

  function loadOrderView() {
    return state.orders.status === 'pending_review' ? loadOrders() : Promise.all([loadOrders(), loadOrdersBadge()]);
  }

  async function loadOrders() {
    controls.closeSelectMenu();
    const { status, limit, offset } = state.orders;
    const request = ++ordersRequest;
    const badgeRequest = status === 'pending_review' ? ++orderBadgeRequest : null;
    const params = statusQuery(state.orders);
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
      $('orders').replaceChildren(dataTable(
        ['订单', '账号', '套餐', '金额', '收款', '交易单号', '状态', '操作'],
        data.items, orderRow, null, 'orders-table'));
    }
    renderPager('orders', { offset, limit }, data.total, '笔');
  }

  function orderAmount(item) {
    return `¥${(item.amountCents / 100).toFixed(2)}`;
  }

  function orderRow(item) {
    const row = create('tr');

    const orderCell = labeledCell('订单');
    const orderStack = create('div', 'cell-stack');
    orderStack.title = formatTime(item.submittedAt || item.createdAt);
    orderStack.append(
      create('span', 'order-id', '#' + item.id.slice(0, 8).toUpperCase()),
      create('span', 'sub', formatShortTime(item.submittedAt || item.createdAt)));
    orderCell.append(orderStack);
    row.append(orderCell);

    row.append(emailCell('账号', item.email));

    const planCell = labeledCell('套餐');
    const planStack = create('div', 'cell-stack');
    planStack.append(
      create('span', 'cell-strong', planName(item.plan)),
      create('span', 'sub', `${cycleName(item.cycle)} · ${item.days} 天`));
    planCell.append(planStack);
    row.append(planCell);
    row.append(labeledCell('金额', 'cell-amount', orderAmount(item)));
    row.append(orderMethod(item.paymentMethod), orderReference(item));

    const statusCell = labeledCell('状态');
    statusCell.append(create('span', 'status-pill ' + item.status, orderStatusText(item.status)));
    row.append(statusCell);
    row.append(orderActions(item));
    return row;
  }

  function orderMethod(method) {
    const cell = labeledCell('收款');
    if (method) {
      cell.append(create('span', 'method ' + method,
        method === 'wechat' ? '微信' : method === 'alipay' ? '支付宝' : method));
    } else {
      cell.append(create('span', 'muted', '—'));
    }
    return cell;
  }

  function orderReference(item) {
    const cell = labeledCell('交易单号');
    if (item.paymentRef) {
      const wrap = create('div', 'ref-cell');
      const text = create('span', 'ref-text', item.paymentRef);
      text.title = item.paymentRef;
      wrap.append(text, copyButton('ghost small', '复制', () => item.paymentRef, '交易单号已复制'));
      cell.append(wrap);
    } else {
      cell.append(create('span', 'muted', '—'));
    }
    return cell;
  }

  function orderActions(item) {
    const actions = create('div', 'row-actions');
    if (item.status === 'pending_review') {
      actions.append(actionButton('primary small', '确认开通', () => confirmOrder(item)));
    }
    if (item.status === 'pending_review' || item.status === 'pending_payment') {
      actions.append(actionButton('danger small', '取消', () => cancelOrder(item)));
    } else {
      actions.append(create('span', 'muted', '—'));
    }
    const cell = labeledCell('操作', 'cell-actions');
    cell.append(actions);
    return cell;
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
      ['金额', orderAmount(item)],
      ['交易单号', item.paymentRef || '—'],
    ].forEach(([label, value]) => summary.append(create('dt', '', label), create('dd', '', value)));

    const classification = create('select', 'dialog-input');
    classification.setAttribute('aria-label', '收款分类');
    classification.append(new Option('请选择收款分类', ''), new Option('已核实足额到账 · 计入实收', 'paid'),
      new Option('测试订单 · 不计入实收', 'test'));
    const receipt = await controls.openDialog({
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

    const reason = await controls.openDialog({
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
    const params = statusQuery(state.codes);
    const data = await api(`/api/v1/admin/codes?${params.toString()}`);
    $('codes').replaceChildren(dataTable(
      ['码', '套餐', '天数', '备注', '创建时间', '兑换人', '状态', '操作'],
      data.items, codeRow, '没有匹配的激活码'));
    renderPager('codes', state.codes, data.total, '张');
  }

  function codeRow(item) {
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
      actionCell.append(actionButton('danger', '作废', (event) => revokeCode(item.code, event.currentTarget)));
    } else {
      actionCell.append(create('span', 'muted', '—'));
    }
    row.append(actionCell);
    return row;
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
    head.append(copyButton('ghost', '复制全部', () => data.codes.join('\n'), '已复制'));
    box.replaceChildren(
      head,
      create('pre', '', data.codes.join('\n')),
      create('div', 'muted', '这批码已写入账本；把上方状态切到「未兑换」可在列表中找回。'),
    );
    box.classList.remove('hidden');
  }

  async function revokeCode(code, button) {
    const ok = await controls.openDialog({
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

  function bind() {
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
    bindPager('accounts', loadAccounts);
    $('order-tabs').addEventListener('click', (event) => {
      const button = event.target.closest('button[data-status]');
      if (!button) return;
      selectOrderStatus(button.dataset.status);
      refresh(loadOrders);
    });
    bindPager('orders', loadOrders);
    $('order-refresh').addEventListener('click', () => loadView('orders'));
    $('code-form').addEventListener('submit', createCodes);
    $('code-status').addEventListener('change', () => {
      state.codes.status = $('code-status').value;
      state.codes.offset = 0;
      refresh(loadCodes);
    });
    bindPager('codes', loadCodes);
    $('code-refresh').addEventListener('click', () => refresh(loadCodes));
  }

  return { bind, reset, loadAccounts, loadOrderView, loadCodes };
})();
