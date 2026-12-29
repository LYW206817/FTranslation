'use strict';
const receiptReasons = {
  before_coverage: '早于完整记录起点',
  unclassified: '存在未分类确认单',
  empty: '这批没有新增账号',
};
// 预算桶的来源名同时是 usage_events.source；名字来自服务端网关契约，这里只做展示翻译。
const SOURCE_LABELS = {
  gateway: '免费非语音',
  gateway_paid: '会员非语音',
  speech_free: '免费语音',
  speech_paid: '会员语音',
  speech: '语音（历史未拆分）',
};

function sourceLabel(source) {
  return Object.hasOwn(SOURCE_LABELS, source) ? SOURCE_LABELS[source] : '其他来源';
}
const overview = { from: '', to: '', chart: 'activity', usage: 7 };
let report = null,
  usageReport = null,
  webReport = null;
const fullAmount = (days) => (days.every((d) => Number.isFinite(d.amount)) ? sumItems(days, 'amount') : null);
const amountText = (cents) => (cents == null ? '—' : money(cents));
const costText = (micros) =>
  micros == null ? '—' : '¥' + (micros / 1000000).toLocaleString('zh-CN', { minimumFractionDigits: 2, maximumFractionDigits: 6 });
const shortReason = (r) => receiptReasons[r] || '暂无数据';
const overviewDays = () =>
  report.days.map((d) => ({ stamp: d.day, added: d.newUsers, active: d.activeUsers, amount: d.paidCents, reason: d.reason }));
function webSummary() {
  if (!webReport) return null;
  return aggregate(
    webReport.days
      .filter((d) => d.day >= overview.from && d.day <= overview.to && d.totals)
      .map((d) => ({ ...d.totals, ...d.transfer, sources: d.sources, devices: d.devices })),
  );
}
async function loadOverview(signal, snapshot, refreshAll) {
  const dates = overview.from ? `?from=${overview.from}&to=${overview.to}` : '';
  const [current, usage, website] = await Promise.all([
    snapshot || api('/overview' + dates, { signal }),
    !refreshAll && usageReport?.days === overview.usage
      ? usageReport
      : api('/usage?days=' + overview.usage, { signal }).catch(() => null),
    !refreshAll && webReport ? webReport : api('/site-stats?all=true', { signal }).catch(() => null),
  ]);
  if (signal.aborted) throw aborted();
  setClock(current.asOfUnix);
  report = current;
  latestPresence = current;
  overview.from = current.days[0].day;
  overview.to = current.days.at(-1).day;
  usageReport = usage;
  webReport = website;
  setPending(current.pendingReview);
}

function overviewTop() {
  const { onlineUsers: online, active5m: active5, pendingReview: pendingN, todayNew: current, active30d: active30 } = report;
  const oldest = report.orders.oldestSubmittedAt;
  const waited =
    oldest == null ? '查看待审核订单' : '最久已等 ' + elapsed(Math.max(0, Math.floor((initialTime - millis(oldest)) / minute)));
  const tile = (icon, c, label, value, desc, key = '') =>
    `<${key ? 'button' : 'div'} class="liveStat tone${c}" ${key ? `data-x="${key}"` : ''}><div class="metricTop"><span class="tile">${ic(icon)}</span>${label}${key ? ic('arrow') : ''}</div><b>${value}</b><small>${desc}</small></${key ? 'button' : 'div'}>`;
  return (
    '<div class="liveStats">' +
    tile('monitor', 1, '当前在线', `<span id="onlineUsers">${fmt(online)}</span>`, '2 分钟内有心跳') +
    tile('pulse', 0, '近 5 分钟活跃', `<span id="active5m">${fmt(active5)}</span>`, '有网关用量的账号') +
    tile('newUser', 2, '今日新增', current, '今天注册的账号') +
    tile('bars', 0, '近 30 天活跃', active30, '按账号跨天去重') +
    tile('receipt', 3, '待审核订单', pendingN, pendingN ? waited : '已全部处理', 'queue') +
    '</div>'
  );
}
function currentPlans() {
  const counts = planKeys.map((k) => report.plans[k]);
  const count = report.totalUsers;
  return `<section class="panel pad currentPlans">${statCap('当前套餐分布', jump('openTier', '全部账号', 'all'))}
    <div class="planGroup"><div class="planRing">${bands(counts, rankColors, 160, 19)}<div class="center"><b>${count}</b><small>账号总数</small></div></div>
    <div class="planRows">${counts.map((n, i) => smallAction('openTier', `${dot(rankColors[i])}<span>${tierNames[i]}</span><b>${n}</b><em>${part(n, count)}</em>${ic('arrow')}`, i, 'planLine')).join('')}</div></div>
    <div class="segmentFoot">含禁用账号，过期套餐归入免费。</div></section>`;
}
function overviewMain(days) {
  const selected = overview.from === prior(days.length - 1) && overview.to === prior() ? days.length : 0;
  const dates = `${overview.from.replaceAll('-', '/')} – ${overview.to.replaceAll('-', '/')}`;
  const entries = [
    ['activity', '日均活跃账号', fmt(+(sumItems(days, 'active') / days.length).toFixed(1)), '人'],
    ['added', '区间新增', sumItems(days, 'added'), '人'],
    ['amount', '区间实收', amountText(fullAmount(days)), ''],
  ];
  return `<section class="panel pad growth">
    ${statCap('增长与收入', jump('dailyReport', '每日明细'))}
    <div class="overviewRange">${pills('ovRange', { 7: '7 天', 14: '14 天', 30: '30 天', 90: '90 天' }, selected, '运营趋势时间')}${smallAction('dateRange', ic('date') + `<span>${dates}</span>` + ic('down'), '', 'rangeChoice')}</div>
    <div class="seriesTabs">${entries.map(([key, label, val, unit], i) => `<button data-x="ovChart" data-value="${key}" aria-pressed="${key === overview.chart}" data-css="--c:${['#2f67f1', '#009e8a', '#8365d4'][i]}"><span>${label}</span><b>${val}<small>${unit}</small></b></button>`).join('')}</div>
    ${canvasFor('growthPlot', '增长与收入')}
    <div class="dataHint"><span>${dot({ activity: '#2f67f1', added: '#009e8a', amount: '#8365d4' }[overview.chart])}${{ activity: '每日活跃账号', added: '每日新增账号', amount: '每日实收（元）' }[overview.chart]}</span><span>${overview.to === prior() ? '今天截至 ' + dt(initialTime).slice(11) : '北京时间'}</span></div>
    </section>`;
}
function siteStrip() {
  const r = webSummary();
  const single = overview.from === overview.to,
    unit = single ? '人数' : '人次';
  const label = single ? overview.from : overview.from.slice(5) + ' 至 ' + overview.to.slice(5);
  const coverage = !r
    ? '官网统计暂不可用'
    : !r.count
      ? '该时段尚未采集'
      : r.count < report.days.length
        ? '覆盖 ' + r.count + ' 天'
        : single
          ? '单日去重'
          : '按日累加';
  return `<section class="panel pad webStrip"><div class="stripHead"><span class="webIcon">${ic('globe')}</span><div><h2>官网访问与下载</h2><small>${label}，${coverage}</small></div></div>
    <div class="stripKpi">${pair('访客' + unit, fmt(r?.visitors))}${pair('点击下载' + unit, fmt(r?.downloaders))}
    ${pair('安装包点击次数', fmt(r?.downloads))}${pair('下载点击率', r ? pct(rate(r), 2) : '—')}
    ${pair('完成' + unit + '（估）', fmt(r?.completedVisitors))}</div>
    ${jump('toWebsite', '查看官网统计')}</section>`;
}
function overviewMoney(days) {
  const c = report.cohort,
    ratio = c.reason ? '—' : part(c.converted, c.registered);
  const info = c.reason ? shortReason(c.reason) : `${c.registered} 人注册，${c.converted} 人首付`;
  const o = report.orders,
    total = fullAmount(days);
  const firstBad = days.find((d) => d.reason);
  const explain =
    firstBad?.reason === 'before_coverage'
      ? '自 ' + report.firstReceiptDay + ' 起整日记录'
      : firstBad
        ? shortReason(firstBad.reason)
        : o.periodPaidOrders + ' 笔明细';
  return `<div class="splitOverview">
    <section class="panel pad">${statCap('订阅订单收款', jump('fulfilled', '查看已开通订单'))}
      <div class="even three">${pair('今日实收', amountText(o.todayPaidCents), o.todayPaidCents == null ? '当日账目不完整' : o.todayPaidOrders + ' 笔明细')}
      ${pair('区间实收', amountText(total), explain)}${pair('退款及净额', '暂不可用', '未接入退款记录')}</div>
      <div class="segmentFoot">按确认日统计实收，不含测试单。笔数仅含保留的订单明细。</div></section>
    <section class="panel pad">${statCap('7 日首付转化', smallAction('ovExplain', ic('info'), '', 'info'))}
      <div class="payRate"><b>${ratio}</b><span>${info}</span></div>
      ${tinyBar(c.reason ? 0 : (c.converted / c.registered) * 100, '#08a58f')}
      <div class="segmentFoot">${c.from.slice(5)} 至 ${c.to.slice(5)} 注册，168 小时内首次付费。</div></section></div>`;
}
function usagePanels() {
  const title = `<div class="blockHead"><h2>网关用量 <small>按 UTC 自然日</small></h2>${pills('usage', { 7: '近 7 天', 30: '近 30 天' }, overview.usage, '网关用量时间')}</div>`;
  if (!usageReport) return title + unavailable('网关用量暂不可用');
  const { total, bySource, buckets } = usageReport;
  const sources = bySource
    .map(
      (g, i) => `<div>${dot(rankColors[i % 4])}<span>${sourceLabel(g.source)}
    <small>${fmt(g.chars)} 字符</small></span><span><b>${fmt(g.requests)} 次</b>
    <small>${costText(g.costMicros)}</small></span></div>`,
    )
    .join('');
  return (
    title +
    `<div class="splitOverview"><section class="panel pad">
    ${statCap('网关请求趋势', jump('toGateway', '网关健康'))}
    <div class="even three">${pair('请求次数', fmt(total.requests))}${pair('使用字符', fmt(total.chars))}${pair('成本估算', costText(total.costMicros))}</div>
    ${canvasFor('usePlot', '按日请求次数')}<div class="dataHint">内部成本估算，实际费用请以供应商账单为准。</div></section>
    <section class="panel pad">${statCap('用量来源', subtle('请求与成本估算'))}<div class="sourceRows">${sources || '<p class="empty">本期无记账请求</p>'}</div></section></div>
    <section class="panel pad budgetBox">${statCap('今日预算', subtle('内部预算，按 UTC 重置'))}
    <div class="even four">${buckets.map(budgetRow).join('')}</div></section>`
  );
}
function budgetRow(bucket, i) {
  const { source, costMicros: cost, budgetMicros: limit, pendingCostMicros: pending } = bucket;
  const bar = limit ? tinyBar(((cost + pending) / limit) * 100, rankColors[i % 4]) : '<small>无单日预算上限</small>';
  return `<div class="entry"><span>${sourceLabel(source)}</span>
    <b>${costText(cost)} <small>${limit ? '/ ' + costText(limit) : ''}</small></b>
    ${bar}${pending ? `<small>待核对 ${costText(pending)}</small>` : ''}</div>`;
}
function renderOverview() {
  const days = overviewDays();
  $('business').innerHTML =
    extHeader('overview', tool('ovExplain', '统计口径', 'help') + tool('report', '导出报表', 'download', true)) +
    overviewTop() +
    `<div class="splitOverview"><div class="overviewLeft">${overviewMain(days)}</div>${currentPlans()}</div>` +
    siteStrip() +
    overviewMoney(days) +
    usagePanels() +
    stamped('<span id="presence-status">在线与 5 分钟活跃 · 正在同步</span>');
  const k = overview.chart,
    seriesInfo = {
      activity: { name: '活跃账号', color: '#2f67f1', data: days.map((d) => d.active), format: fmt },
      added: { name: '新增账号', color: '#009e8a', data: days.map((d) => d.added), bars: true, format: fmt },
      amount: {
        name: '实收金额',
        color: '#8365d4',
        data: days.map((d) => (d.amount == null ? null : d.amount / 100)),
        bars: true,
        format: (x) => money(Math.round(x * 100)),
      },
    };
  chartHost('growthPlot', dateMarks(days), [{ ...seriesInfo[k], partial: overview.to === prior() }]);
  if (usageReport) {
    const records = usageReport.byDay;
    chartHost('usePlot', dateMarks(records.map((r) => ({ stamp: r.day }))), [
      { name: '网关请求', color: '#5883f8', bars: true, partial: true, data: records.map((r) => r.requests), format: fmt },
    ]);
  }
  presenceReady = true;
  renderPresence(latestPresence);
  startPresence();
}
function dailyReport() {
  const days = overviewDays();
  openDialog(
    '运营每日明细',
    `<p>按北京时间统计，今天截至 ${dt(initialTime).slice(11)}，实收缺失时显示原因。</p><table class="miniTable"><thead><tr><th>日期</th><th>新增</th><th>日活</th><th>实收</th></tr></thead><tbody>${days
      .reverse()
      .map(
        (d) =>
          `<tr><td>${d.stamp}</td><td>${d.added}</td><td>${d.active}</td><td>${d.reason ? shortReason(d.reason) : money(d.amount)}</td></tr>`,
      )
      .join('')}</tbody></table><div class="dialogActions">${smallAction('report', '导出报表', '', 'primary')}</div>`,
  );
}
function pickPeriod(range = overview, onSelect = null) {
  openDialog(
    '选择运营统计区间',
    `<p>按北京时间统计，包含起止日期，最多可选 90 天。</p><div class="days-range"><label>开始日期<input id="ovStart" type="date" min="1970-01-01" max="${prior()}" value="${range.from}"></label><label>结束日期<input id="ovEnd" type="date" min="1970-01-01" max="${prior()}" value="${range.to}"></label></div><p id="ovError"></p>` +
      actions('应用日期'),
  );
  $('agree').onclick = () => {
    const a = $('ovStart').value,
      b = $('ovEnd').value;
    if (!a || !b || a > b || a < '1970-01-01' || b > prior() || Date.parse(b) - Date.parse(a) >= 90 * DAY) {
      $('ovError').textContent = '请选择不晚于今天且不超过 90 天的区间。';
      return;
    }
    range.from = a;
    range.to = b;
    onSelect?.();
    $('dialog').close();
    reload(false);
  };
}
function ovExplain() {
  openDialog(
    '运营概览统计口径',
    hint('顶部指标和套餐分布来自当前快照。官网统计跟随趋势日期，单日按浏览器去重，多日累计人次。安装包链接点击无法证明下载完成。') +
      '<h3>在线与活跃</h3><p>当前在线按 2 分钟内仍有登录心跳的账号去重。近期活跃按网关记账的账号去重。仅打开客户端的用户可能在线但没有用量。</p>' +
      '<h3>新增、日活与首付</h3><p>按账号创建时间统计新增。日活按当日有网关用量的账号去重。首付转化只看已完整观察 168 小时的注册用户，以注册后 168 小时内有首次实收的账号数除以同期注册账号数。</p>' +
      '<h3>实收与成本</h3><p>仅计足额到账的订阅订单。未接入退款，无法计算净额。网关用量采用 UTC 日，估算成本与供应商账单可能有差异。</p>' +
      closeModal(),
  );
}
function saveOverview() {
  const snapshot = all('.liveStat').map((el) => [el.querySelector('.metricTop').innerText, el.querySelector('b').innerText]);
  const days = overviewDays(),
    g = report.cohort,
    r = webSummary(),
    unit = overview.from === overview.to ? '人数' : '人次';
  const data = [
    ...snapshot,
    ['套餐', '当前账号数'],
    ...tierNames.map((name, i) => [name, report.plans[planKeys[i]]]),
    ['官网访问与下载', '访客' + unit, '点击下载' + unit, '安装包点击次数', '下载点击率', '已采集天数', '完成下载' + unit + '（估算）', '完整传输次数'],
    [
      overview.from + ' 至 ' + overview.to,
      r?.visitors ?? '—',
      r?.downloaders ?? '—',
      r?.downloads ?? '—',
      r ? pct(rate(r), 2) : '—',
      r?.count ?? '—',
      r?.completedVisitors ?? '—',
      r?.complete ?? '—',
    ],
    ['日期（北京时间）', '新增账号', '日活账号', '订阅实收（元）'],
    ...days.map((d) => [d.stamp, d.added, d.active, d.reason ? shortReason(d.reason) : (d.amount / 100).toFixed(2)]),
    ['区间合计', sumItems(days, 'added'), '不跨天相加', amountText(fullAmount(days))],
    ['首付转化', g.from, g.to, g.converted ?? '—', g.registered, g.reason ? shortReason(g.reason) : part(g.converted, g.registered)],
    ['网关用量（UTC）', '请求数', '字符', '估算成本（元）'],
  ];
  if (usageReport) data.push(...usageReport.byDay.map((d) => [d.day, d.requests, d.chars, (d.costMicros / 1e6).toFixed(6)]));
  else data.push(['网关用量不可用']);
  saveCSV('运营概览', data);
  $('dialog').close();
}
function overviewAction(cmd, value) {
  switch (cmd) {
    case 'queue':
      openOrderGroup('review');
      break;
    case 'fulfilled':
      openOrderGroup('done');
      break;
    case 'openTier':
      Object.assign(accountsState, { tile: 'all', plan: value === 'all' ? '' : value, query: '', page: 1 });
      goto('accounts');
      break;
    case 'ovChart':
      overview.chart = value;
      paint();
      break;
    case 'ovRange':
      overview.from = prior(Number(value) - 1);
      overview.to = prior();
      reload(false);
      break;
    case 'usage':
      overview.usage = Number(value);
      reload(false);
      break;
    case 'toWebsite':
      sitePeriod = { from: overview.from, to: overview.to };
      goto('site');
      break;
    case 'toGateway':
      goto('gateway');
      break;
    case 'dateRange':
      pickPeriod();
      break;
    case 'ovExplain':
      ovExplain();
      break;
    case 'dailyReport':
      dailyReport();
      break;
    case 'report':
      saveOverview();
      break;
  }
}
