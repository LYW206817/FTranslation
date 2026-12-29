'use strict';

let profileController;
function accountSummary() {
  const rows = [
    ['all', 'people', '全部账号', 0],
    ['member', 'award', '有效会员', 2],
    ['expire', 'clock', '7 天内到期', 3],
    ['off', 'ban', '已禁用', 4],
  ];
  return rows
    .map(([key, icon, label, color]) =>
      stat(
        icon,
        label,
        pageData.summary[key],
        '',
        color,
        `data-b="tile" data-v="${key}" aria-pressed="${key === accountsState.tile}"`,
      ),
    )
    .join('');
}
function accountSheet(records) {
  const head = ['邮箱', '有效套餐', '原套餐', '到期日期', '本周期用量', '额度', '最近设备登记', '注册时间', '状态'];
  return [
    head,
    ...records
      .map(accountRow)
      .map((a) => [
        a.email,
        tierNames[kind(a)],
        tierNames[a.tier],
        ends(a),
        a.used,
        limits[kind(a)],
        dt(a.seen),
        dt(a.joined),
        a.off ? '已禁用' : '正常',
      ]),
  ];
}
function renderAccounts() {
  const s = accountsState;
  $('business').innerHTML =
    header('账号管理') +
    `<div class="statsRow">${accountSummary()}</div>
    <section class="panel userPanel"><div class="bizFilters">
      <div class="queueTabs" aria-label="有效套餐" role="group">${['全部套餐', ...tierNames].map((label, i) => `<button data-b="plan" data-v="${i === 0 ? '' : i - 1}" aria-pressed="${s.plan === (i === 0 ? '' : String(i - 1))}">${label}</button>`).join('')}</div>
      ${search('accountQuery', s.query, '搜索账号邮箱')}</div><div id="accountRows"></div></section>
      <footer><span>${clockLabel}</span><span>过期套餐按免费统计。设备登记时间不代表当前在线。</span></footer>`;
  $('accountQuery').oninput = searchPage;
  renderUsers();
}
function usage(a) {
  const limit = limits[kind(a)],
    ratio = Math.round((a.used / limit) * 100);
  return `<div class="meterUsage"><div><span>${fmt(a.used)}</span><small>${a.used > 0 && ratio === 0 ? '&lt;1' : ratio}%</small></div><div class="rail"><i data-css="width:${Math.min(ratio, 100)}%;background:${ratio >= 90 ? '#eb9c35' : '#4e7cf0'}"></i></div></div>`;
}
function renderUsers() {
  const data = customers,
    s = accountsState;
  const body = data
    .map(
      (a) => `<button class="userLine" data-b="person" data-v="${a.id}">
    <span class="personName">${badge(a)}<span class="email"><b>${sanitize(a.email)}</b><small>注册于 ${day(a.joined)}</small></span></span>
    <span class="memTier">${tier(kind(a))}${a.tier !== kind(a) ? `<small>${tierNames[a.tier]} 已过期</small>` : ''}</span>
    <span class="expireCol ${expiring(a) ? 'near' : ''}">${ends(a)}${expiring(a) ? `<small>${Math.ceil((a.expires - initialTime) / DAY)} 天后到期</small>` : ''}</span>
    ${usage(a)}<span class="seenAt">${fm(a.seen)}</span>${status(a.off ? 'off' : 'on')}<span class="manage">管理 ${ic('arrow')}</span>
    </button>`,
    )
    .join('');
  const head =
    '<div class="userLine userHead"><span>账号</span><span>有效套餐</span><span>到期日期</span><span>本周期已用字符</span><span>最近设备登记</span><span>账号状态</span><span>操作</span></div>';
  $('accountRows').innerHTML = data.length
    ? head + body + pagination(pageData.total, listSize.accounts, s.page)
    : empty('没有符合条件的账号', 'clearAccounts');
}
$('customerClose').onclick = () => $('customer').close();
$('customer').addEventListener('click', (e) => {
  if (!writing && e.target === $('customer') && e.clientX < $('customer').getBoundingClientRect().left) $('customer').close();
});
$('customer').addEventListener('close', () => {
  if (!$('customer').open) {
    profileController?.abort();
    profileAccount = null;
  }
});

async function showProfile(email, id = 0) {
  profileController?.abort();
  profileController = new AbortController();
  const signal = profileController.signal;
  $('customerBody').innerHTML = '<div class="empty">正在读取账号资料…</div>';
  if (!$('customer').open) $('customer').showModal();
  try {
    const [accounts, orders, codes] = await Promise.all([
      queryList('accounts', { email, limit: 1 }, signal),
      queryList('orders', { email, limit: 5 }, signal).catch(() => null),
      queryList('codes', { email, status: 'used', limit: 5 }, signal).catch(() => null),
    ]);
    if (signal.aborted || !$('customer').open) return;
    if (!accounts.items.length) throw failure('账号已不存在，请刷新列表。');
    profileAccount = accountRow(accounts.items[0], id);
    limits = planKeys.map((k) => accounts.summary.quotas[k]);
    profile(profileAccount, orders, codes);
  } catch (error) {
    if (signal.aborted || !$('customer').open) return;
    $('customerBody').innerHTML = `<div class="empty">${sanitize(message(error))}</div>`;
  }
}

function relatedOrders(data) {
  if (!data) return '<div class="rowMessage">关联订单暂不可用，请重新打开账号。</div>';
  const history = data.items.map(orderRow);
  const related = history
    .map(
      (o) => `<button class="related" data-b="locate" data-v="${sanitize(o.number)}">
    <span>#${sanitize(o.number)}<small>${tierNames[o.plan]} ${lengthText(o)}　${money(o.amount)}</small></span>
    ${status(o.stage)}${ic('arrow')}</button>`,
    )
    .join('');
  return `<div class="relatedTitle"><h3>关联订单</h3><button class="textBtn" data-b="history">共 ${data.total} 笔 ${ic('arrow')}</button></div>
    ${related || '<div class="noOrder">该账号暂无订单</div>'}`;
}
function receiptCodes(data) {
  if (!data) return '<div class="rowMessage">激活码记录暂不可用，请重新打开账号。</div>';
  return (
    `<div class="relatedTitle"><h3>激活码兑换</h3><button class="textBtn" data-b="redemptions">共 ${data.total} 张 ${ic('arrow')}</button></div>` +
    (data.items
      .map(codeRow)
      .map(
        (c) => `<div class="related"><span>${sanitize(c.text)}
      <small>${dt(c.closed)}</small></span>${tier(c.plan)}<small>${c.days} 天</small></div>`,
      )
      .join('') || '<div class="noOrder">该账号暂无兑换记录</div>')
  );
}
function editAccount(a, action, body, msg) {
  return mutate('/accounts/' + encodeURIComponent(a.email) + '/' + action, body, msg, {
    show: (_, loaded) => loaded && showProfile(a.email, a.id),
  });
}
function profile(a, orders, codes) {
  const seen = dt(a.seen),
    current = kind(a),
    limit = limits[current],
    next = current > 0 && current < 3 && !a.off;
  $('customerBody').innerHTML =
    `<div class="personTitle">${badge(a)}<div class="email"><b>${sanitize(a.email)}</b><small>注册于 ${dt(a.joined)}</small></div>${status(a.off ? 'off' : 'on')}</div>
    <div class="memberBox"><div class="ticketTitle"><div>${tier(current)} ${a.tier !== current ? `<small>原 ${tierNames[a.tier]} 已过期</small>` : ''}</div><span>${current ? (a.expires ? ends(a) + ' 到期' : '永久有效') : '免费权益'}</span></div>
    <div class="usageIntro">本周期字符用量</div>${usage(a)}<small>周期额度 ${fmt(limit)} 字符，剩余 ${fmt(Math.max(0, limit - a.used))} 字符</small></div>
    ${kv('最近设备登记', seen)}
    <div class="actionBar"><button class="outline" data-b="alter" data-v="${a.id}">修改套餐</button>${next ? `<button class="primary" data-b="upgrade" data-v="${a.id}">补差升级 ${tierNames[current + 1]}</button>` : ''}</div>
    ${relatedOrders(orders)}
    ${receiptCodes(codes)}
    <div class="toggleBox"><span>${a.off ? '恢复后可重新登录' : '禁用后将退出已有登录'}</span><button class="outline ${a.off ? '' : 'caution'}" data-b="disable" data-v="${a.id}">${a.off ? '解禁账号' : '禁用账号'}</button></div>`;
  if (!$('customer').open) $('customer').showModal();
  $('customer').scrollTop = 0;
}
function changePlan(a) {
  openDialog(
    '修改套餐',
    kv('账号', sanitize(a.email)) +
      kv('当前套餐', tier(kind(a))) +
      `<label class="bizField">目标套餐<select id="chooseTier">${options(tierNames, kind(a))}</select></label>
    <label class="bizField" id="duration">从现在起开通天数<input type="number" id="durationN" value="30" min="0" max="3650" step="1" required></label>
    <p class="hint" id="effect"></p>` +
      actions('确认修改'),
  );
  function update() {
    const level = Number($('chooseTier').value),
      d = $('durationN').valueAsNumber;
    const ok = Number.isInteger(d) && d >= 0 && d <= 3650;
    $('duration').hidden = level === 0;
    $('agree').disabled = level !== 0 && !ok;
    $('effect').textContent =
      level === 0
        ? '恢复免费权益并清除原到期时间。'
        : !ok
          ? '请填写 0 至 3650 的整数，0 表示永久。'
          : d === 0
            ? '将改为永久有效。'
            : `新到期时间为 ${dt(initialTime + d * DAY)}，会覆盖原到期时间。填 0 表示永久。`;
  }
  $('chooseTier').onchange = update;
  $('durationN').oninput = update;
  update();
  $('agree').onclick = () => {
    if ($('agree').disabled) return;
    const d = $('durationN').valueAsNumber;
    const tier = Number($('chooseTier').value);
    editAccount(a, 'plan', { plan: planKeys[tier], days: tier ? d : 0 }, '已修改账号套餐');
  };
}
function upgrade(a) {
  const current = kind(a);
  if (![1, 2].includes(current) || a.off) return;
  openDialog(
    '补差价升级',
    kv('账号', sanitize(a.email)) +
      kv('套餐', tier(current) + '　→　' + tier(current + 1)) +
      kv('到期日期', ends(a)) +
      hint('请确认已收到差价。升级后保留原到期日，本周期已用字符不清零。') +
      actions('已收差价，确认升级'),
  );
  $('agree').onclick = () => editAccount(a, 'plan', { plan: planKeys[current + 1] }, '套餐已升级，到期日不变');
}
function toggleUser(a) {
  const label = a.off ? '解禁账号' : '禁用账号';
  openDialog(
    label,
    kv('账号', sanitize(a.email)) +
      hint(a.off ? '解禁后用户可重新登录。' : '禁用会使当前登录失效，仍保留订单和套餐记录。') +
      actions('确认' + label, false, !a.off),
  );
  $('agree').onclick = () => editAccount(a, a.off ? 'enable' : 'disable', undefined, a.off ? '账号已解禁' : '账号已禁用');
}
