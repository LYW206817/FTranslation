'use strict';
const codeMark = (s) => mark(codeStatus[s], { open: 'ok', used: 'ink', void: 'gray' }[s]);
function codeSummary() {
  const fields = [
    ['all', 'code', '激活码总数', 0],
    ['open', 'ticket', '未兑换', 1],
    ['used', 'check', '已兑换', 2],
    ['void', 'ban', '已作废', 4],
  ];
  return fields
    .map(([k, icon, label, i]) =>
      stat(
        icon,
        label,
        pageData.summary[k === 'void' ? 'revoked' : k],
        '',
        i,
        `data-x="couponStatus" data-value="${k}" aria-pressed="${ledger.status === k}"`,
      ),
    )
    .join('');
}
function cardSample(plan, days) {
  return `<div class="couponArt pack${plan}"><div><span>Fast Translation</span>${ic('code')}</div>
    <div class="couponMain"><b>${tierNames[plan]}</b><span>${days} 天会员</span></div>
    <div class="cutLine"></div><div><span>•••• – •••• – ••••</span><small>套餐预览</small></div></div>`;
}
function codeCreator() {
  return `<section class="panel pad createPane">${statCap('生成激活码', subtle('单次最多 200 张'))}
    <div id="previewCard">${cardSample(2, 30)}</div>
    <form id="buildCoupons"><label class="bizField">会员套餐<select id="codePlan">${options({ 1: 'Lite', 2: 'Pro', 3: 'Max' }, 2)}</select></label>
    <div class="codeParams"><label class="bizField">会员天数<input id="codeDays" type="number" required min="1" max="3650" step="1" value="30"></label>
    <label class="bizField">生成数量<input id="codeCount" type="number" required min="1" max="200" step="1" value="1"></label></div>
    <label class="bizField">备注（选填）<input id="codeNote" type="text" maxlength="80" autocomplete="off" placeholder="例如，社区活动赠送"></label>
    <p id="codeError" role="alert"></p><button class="primary makeButton" type="submit">${ic('plus')}生成激活码</button></form>
    <p class="fixedNote">生成后即可在客户端兑换。请妥善保管，避免重复发放。</p></section>`;
}
function renderCodes() {
  $('business').innerHTML =
    extHeader('codes', tool('couponExport', '导出列表', 'download', true)) +
    `<div class="statsRow" id="codeSummary">${codeSummary()}</div>
   <div class="couponLayout">${codeCreator()}<section class="panel pad ledgerPane">
    ${statCap('激活码记录', '<span id="ledgerFilter"></span>')}
    <div class="bizFilters">${search('codeSearch', ledger.query, '搜索激活码、备注或兑换邮箱')}<select aria-label="筛选套餐" id="codeTier">${options({ '': '全部套餐', 1: 'Lite', 2: 'Pro', 3: 'Max' }, ledger.plan)}</select></div>
    <div id="ledgerRows"></div></section></div>` +
    stamped('激活码可直接兑换会员权益。仅未兑换的激活码可以作废。');
  renderLedger();
  if (ledger.draft) {
    for (const [key, v] of Object.entries(ledger.draft)) $(key).value = v;
    $('previewCard').innerHTML = cardSample(Number(ledger.draft.codePlan), Number(ledger.draft.codeDays) || '—');
  }
  $('codeSearch').oninput = searchPage;
  $('codeTier').onchange = (e) => {
    ledger.plan = e.target.value;
    ledger.page = 1;
    reload(false);
  };
  $('buildCoupons').oninput = () => {
    ledger.draft = Object.fromEntries(['codePlan', 'codeDays', 'codeNote', 'codeCount'].map((key) => [key, $(key).value]));
    const d = $('codeDays').valueAsNumber;
    $('previewCard').innerHTML = cardSample(+$('codePlan').value, d >= 1 && d <= 3650 && Number.isInteger(d) ? d : '—');
    $('codeError').textContent = '';
  };
  $('buildCoupons').onsubmit = (e) => {
    e.preventDefault();
    makeCodes();
  };
}
function renderLedger() {
  const entries = coupons,
    take = listSize.codes;
  $('ledgerFilter').innerHTML = ledger.batch.length
    ? smallAction('latest', '查看刚生成的 ' + ledger.batch.length + ' 张')
    : subtle('点击码值查看详情');
  $('codeSummary').innerHTML = codeSummary();
  const head =
    '<div class="codeLine codeHead"><span>激活码 / 创建时间</span><span>套餐</span><span>备注 / 兑换人</span><span>状态</span><span>操作</span></div>';
  const rows = entries
    .map(
      (c) => `<div class="codeLine">
    <div class="codeValue"><div>${smallAction('coupon', sanitize(c.text), c.id, 'codeLink')}<button aria-label="复制 ${sanitize(c.text)}" data-x="copyOne" title="复制" data-value="${c.id}">${ic('copy')}</button></div><small>${dt(c.created).slice(5)}</small></div>
    <div class="packCol">${tier(c.plan)}<small>${c.days} 天</small></div>
    <div class="codeMemo"><span title="${sanitize(c.note)}">${sanitize(c.note) || '—'}</span>${c.email ? smallAction('codeOwner', sanitize(c.email), c.id, 'userLink') : ''}</div>
    ${codeMark(c.state)}${c.state === 'open' ? smallAction('revoke', '作废', c.id, 'voidBtn') : smallAction('coupon', '详情', c.id, 'textBtn')}</div>`,
    )
    .join('');
  $('ledgerRows').innerHTML = entries.length
    ? head +
      rows +
      pagination(pageData.total, take, ledger.page)
        .replaceAll('data-b="prev"', 'data-x="codePrev"')
        .replaceAll('data-b="next"', 'data-x="codeNext"')
    : '<div class="bizEmpty">' + ic('code') + '<b>暂无符合条件的激活码</b>' + smallAction('clearCode', '清除筛选') + '</div>';
}
function makeCodes() {
  const plan = +$('codePlan').value,
    days = $('codeDays').valueAsNumber,
    count = $('codeCount').valueAsNumber;
  if (
    !Number.isInteger(count) ||
    !Number.isInteger(days) ||
    days < 1 ||
    days > 3650 ||
    count < 1 ||
    count > 200 ||
    ![1, 2, 3].includes(plan)
  ) {
    $('codeError').textContent = '天数须为 1 至 3650，数量须为 1 至 200。';
    return;
  }
  const note = $('codeNote').value.trim();
  openDialog(
    '确认生成激活码',
    kv('会员套餐', tier(plan)) +
      kv('有效天数', days + ' 天') +
      kv('生成数量', count + ' 张') +
      kv('备注', sanitize(note) || '—') +
      hint('生成后即可兑换，请确认套餐、有效期和数量。') +
      actions('确认生成'),
  );
  $('agree').onclick = () =>
    mutate('/codes', { plan: planKeys[plan], days, count, note }, '已生成 ' + count + ' 张激活码', {
      beforeRefresh: (result) => {
        const batch = result.codes.map((text) => ({ text, plan, days }));
        Object.assign(ledger, { batch, status: 'open', plan: '', page: 1, query: '', email: undefined, draft: null });
      },
      show: () => showBatch(),
    });
}
function showBatch() {
  const list = ledger.batch;
  if (!list.length) return;
  openDialog(
    '本次生成的激活码',
    hint(`${tierNames[list[0].plan]} 会员 ${list[0].days} 天，共 ${list.length} 张。这是生成记录，发放前请核对最新兑换状态。`) +
      `<div class="batchBox">${list.map((c) => `<div><b>${sanitize(c.text)}</b></div>`).join('')}</div>
    <div class="dialogActions"><button class="outline" data-close>关闭</button>
      <button data-x="copyBatch" class="primary">${ic('copy')}复制本批次</button></div>`,
  );
}
async function copyCodes(list) {
  if (!list.length) return;
  const value = list.map((c) => c.text).join('\n');
  const output = $('dialog').open ? $('dialogBody') : $('customer').open ? $('customerBody') : null;
  try {
    await navigator.clipboard.writeText(value);
    if (!output) {
      toast('已复制激活码');
      return;
    }
    let label = output.querySelector('.copyFeedback');
    if (!label) {
      label = document.createElement('p');
      label.className = 'copyFeedback';
      label.setAttribute('role', 'status');
      output.append(label);
    }
    label.textContent = '已复制 ' + list.length + ' 张激活码';
    label.scrollIntoView({ block: 'nearest' });
  } catch {
    openDialog('手动复制激活码', '<p>请选中下方内容复制。</p><textarea readonly id="manualCopy"></textarea>' + closeModal());
    $('manualCopy').value = value;
    $('manualCopy').focus();
    $('manualCopy').select();
  }
}
function codeDetails(c) {
  const who = c.email ? smallAction('codeOwner', sanitize(c.email), c.id) : '账号已注销或不可用';
  const extra =
    c.state === 'used' ? kv('兑换人', who) + kv('兑换时间', dt(c.closed)) : c.state === 'void' ? kv('作废时间', dt(c.closed)) : '';
  openDialog(
    '激活码详情',
    kv('激活码', sanitize(c.text)) +
      kv('状态', codeMark(c.state)) +
      kv('套餐', tier(c.plan) + '　' + c.days + ' 天') +
      kv('备注', sanitize(c.note) || '—') +
      kv('创建时间', dt(c.created)) +
      extra +
      `<div class="dialogActions"><button class="outline" data-close>关闭</button>
    ${c.state === 'open' ? smallAction('revoke', '作废', c.id, 'outline caution') + smallAction('copyOne', '复制激活码', c.id, 'primary') : ''}</div>`,
  );
}
function revoke(c) {
  if (c.state !== 'open') return;
  openDialog(
    '作废激活码',
    kv('激活码', sanitize(c.text)) +
      kv('套餐', tierNames[c.plan] + ' ' + c.days + ' 天') +
      hint('作废后这张激活码不能再兑换。') +
      actions('确认作废', false, true),
  );
  $('agree').onclick = () =>
    mutate('/codes/' + encodeURIComponent(c.text) + '/revoke', undefined, '激活码已作废', {
      beforeRefresh: () => {
        ledger.batch = [];
      },
    });
}
function codeSheet(records) {
  const head = ['激活码', '套餐', '天数', '创建时间', '状态', '备注', '兑换人', '处理时间'];
  return [
    head,
    ...records
      .map(codeRow)
      .map((r) => [r.text, tierNames[r.plan], r.days, dt(r.created), codeStatus[r.state], r.note, r.email || '—', dt(r.closed)]),
  ];
}
function codeAction(cmd, v) {
  const c = coupons[Number(v)];
  switch (cmd) {
    case 'couponStatus':
      ledger.status = v;
      ledger.page = 1;
      reload(false);
      break;
    case 'codePrev':
    case 'codeNext':
      ledger.page += cmd === 'codePrev' ? -1 : 1;
      reload(false);
      break;
    case 'coupon':
      codeDetails(c);
      break;
    case 'revoke':
      revoke(c);
      break;
    case 'codeOwner':
      $('dialog').close();
      showProfile(c.email);
      break;
    case 'latest':
      showBatch();
      break;
    case 'copyOne':
      copyCodes([c]);
      break;
    case 'copyBatch':
      copyCodes(ledger.batch);
      break;
    case 'clearCode':
      Object.assign(ledger, { status: 'all', plan: '', query: '', page: 1, email: undefined });
      reload(false);
      break;
    case 'couponExport':
      exportList();
      break;
  }
}
