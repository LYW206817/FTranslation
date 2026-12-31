'use strict';

function conversionModel() {
  const { days, distribution, firstDistribution, firstTicket, today } = growthData;
  const byDay = new Map(days.map((d) => [d.day, new Map()]));
  for (const row of distribution) {
    const map = byDay.get(row.day),
      key = row.channel + '.' + row.key;
    map.set(key, (map.get(key) || 0) + row.count);
  }
  const daily = days.map((d) => {
    const map = byDay.get(d.day);
    const age = Math.round((Date.parse(today) - Date.parse(d.day)) / DAY);
    const desktop = firstDistribution && d.day >= firstDistribution;
    const tickets = firstTicket && d.day >= firstTicket;
    const native = (key) => (desktop ? map.get(key) || 0 : null);
    const tracked = tickets ? map.get('web.click') || 0 : null;
    const started = map.get('web.started') || null;
    return {
      ...d,
      age,
      tracked,
      started,
      complete: started ? map.get('web.complete') || 0 : null,
      completedVisitors: started ? map.get('web.completedVisitors') || 0 : null,
      visitors: d.web?.visitors ?? null,
      downloaders: d.web?.downloaders ?? null,
      clicks: d.web?.clicks ?? null,
      installed: native('new.installed'),
      opened: native('new.firstOpen'),
      setup: native('new.setup'),
      success: native('new.succeeded24h'),
      matched: native('new.opened7d'),
      verified: native('upgrade.verified'),
      upgraded: native('upgrade.installed'),
      upgradedOpen: native('upgrade.firstOpen'),
    };
  });
  const nativeKnown = firstDistribution && growthData.to >= firstDistribution;
  const amount = (channel, key) =>
    nativeKnown ? distribution.reduce((sum, e) => sum + (e.channel === channel && e.key === key ? e.count : 0), 0) : null;
  const total = (key, rows = daily) =>
    rows.some((r) => r[key] != null) ? rows.reduce((sum, r) => sum + (r[key] ?? 0), 0) : null;
  const setup = daily.filter((d) => d.age > 1 && d.setup != null);
  const open = daily.filter((d) => d.age > 7 && d.installed != null);
  const used = daily.filter((d) => d.used24h != null),
    paid = daily.filter((d) => d.paid7d != null);
  const rates = [
    ['访客点击下载', total('downloaders'), total('visitors'), '官网', 0],
    ['开始传输后完成', total('complete'), total('started'), '下载', 0],
    ['新装向导后 24 小时内成功', total('success', setup), total('setup', setup), '安装', 1],
    ['新装后 7 天内打开', total('matched', open), total('installed', open), '安装', 1],
    ['注册后 24 小时内首次使用', total('used24h', used), total('registered', used), '账号', 2],
    ['注册后 7 天内首次实付', total('paid7d', paid), total('registered', paid), '账号', 2],
  ];
  return { daily, amount, total, rates };
}

function conversionRates({ rates }) {
  const content = rates
    .map(([label, n, d, , tone]) => {
      const fraction = d ? Math.min(100, (n * 100) / d) : 0;
      return `<div class="rateRow"><span class="rateLabel">${dot(growthColors[tone])}${label}</span>
      <div class="rateMeter" aria-hidden="true"><i data-css="width:${fraction.toFixed(3)}%;background:${growthColors[tone]}"></i></div>
      <span class="rateCounts">${fmt(n)} / ${fmt(d)}</span><b>${part(n, d)}</b></div>`;
    })
    .join('');
  return growthPanel(
    '各阶段转化率',
    `<div class="rateGroup">${content}</div>
    <p class="cohortNote">每行显示达成数 / 参与数。安装与注册仅统计已满观察期的日期，分母为零时不计算比率。</p>`,
    smallAction('growthStages', '转化明细')
  );
}
function stageDetails() {
  const { rates, daily } = conversionModel();
  const rows = rates
    .map(
      ([label, n, d, segment]) => `<div class="stageDetail">
    <h3>${segment} · ${label}</h3>
    <p>参与 ${fmt(d)}　达成 ${fmt(n)}　未观测到达成 ${fmt(remainder(n, d))}</p></div>`
    )
    .join('');
  const omitted = daily.filter((d) => d.age > 7 && !d.paidCovered && d.registered > 0).length;
  const note = omitted ? `<p>实收记录未覆盖或有未分类订单的 ${omitted} 个注册日已排除。</p>` : '';
  openDialog(
    '转化明细',
    `<p>官网按日去重，传输和安装按次，注册按账号。各行独立计算，不能把上下两行直接相减。</p>
    ${rows}${note}<p>未观测到达成包括未完成、离线和回执延迟等情况，不能全部算作流失。</p>` + closeModal()
  );
}
function remainder(n, d) {
  return n == null || d == null ? null : d - n;
}
function versionSummary() {
  const versions = new Map();
  for (const row of growthData.distribution) {
    if (row.channel === 'client' && row.key === 'active') versions.set(row.version, (versions.get(row.version) || 0) + row.count);
  }
  const all = [...versions.entries()].sort((a, b) => b[1] - a[1]);
  const shown = all.length > 5 ? [...all.slice(0, 4), ['其他版本', all.slice(4).reduce((t, e) => t + e[1], 0)]] : all;
  const counts = shown.map((e) => e[1]);
  const total = counts.reduce((s, n) => s + n, 0);
  const list = shown
    .map(
      ([version, n], i) => `<div class="cohortLine">${dot(growthColors[i])}<span>${sanitize(version)}</span>
    <b>${fmt(n)}</b><small>${part(n, total)}</small></div>`
    )
    .join('');
  const ring = `<div class="versionRing">${bands(counts, growthColors, 132, 19)}<div><b>${total ? fmt(total) : '—'}</b><small>启动样本</small></div></div>`;
  return growthPanel(
    '版本分布',
    `<div class="versionSummary">${ring}
    <div class="growthList">${list || '<p class="cohortNote">尚未收到客户端启动记录</p>'}</div></div>
    <p class="cohortNote">每个安装副本按版本每天记录首次启动。多日累计样本，常驻托盘不会重复上报。</p>`,
    '',
    'versionPanel'
  );
}
const installKeys = ['setup', 'start', 'installed', 'firstOpen', 'cancelled', 'failed'];
const installHead = ['安装类型', '运行向导', '开始安装', '安装成功', '首次打开', '取消', '失败'];
function installRows(m) {
  return Object.entries(distributionNames).map(([key, label]) => [label, ...installKeys.map((k) => m.amount(key, k))]);
}
function installSummary(m) {
  const rows = installRows(m).map(([label, ...v]) => [label, ...v.map(fmt)]);
  return `<section class="panel cohortPanel"><div class="pad">${statCap('安装结果', smallAction('growthHelp', '统计口径'))}
    <p class="fixedNote">按事件发生日统计。首次打开可以晚于安装日，老用户升级、覆盖与重装单列。</p></div>
    ${growthTable(installHead, rows, '按安装类型统计', 'installTable')}</section>`;
}
function launchSummary(m) {
  const content = Object.entries(launchNames)
    .map(([k, label], i) => {
      const n = m.amount('client', 'active.' + k),
        all = m.amount('client', 'active');
      return `<div class="launchDetail"><div class="cohortLine">${dot(growthColors[i])}<span>${label}</span>
      <b>${fmt(n)}</b><small>${part(n, all)}</small></div>${tinyBar(all ? (100 * n) / all : 0, growthColors[i])}</div>`;
    })
    .join('');
  return growthPanel(
    '启动方式',
    `<div class="launches">${content}</div>
    <p class="cohortNote">按每天每版本的首次启动统计。新装后第一次进入界面的来源见下方明细。</p>`
  );
}
const trendDefs = {
  new: [
    ['installed', '新装成功'],
    ['opened', '新装首次打开'],
  ],
  upgrade: [
    ['verified', '升级包校验完成'],
    ['upgraded', '升级成功'],
    ['upgradedOpen', '升级首次打开'],
  ],
  web: [
    ['clicks', '安装包点击'],
    ['started', '开始传输'],
    ['complete', '下载完成（估算）'],
  ],
  sign: [
    ['registered', '注册账号'],
    ['firstUse', '首次网关用量'],
  ],
};
function conversionTrend(m) {
  return trendDefs[growthFilter.trend].map(([key, name], i) => ({
    name,
    color: growthColors[i],
    data: m.daily.map((d) => d[key]),
  }));
}
const conversionDailyHeader = [
  '日期',
  '点击安装包',
  '开始传输',
  '完整传输次数',
  '完成下载人数（估）',
  '新装成功',
  '新装首开',
  '升级包校验',
  '升级成功',
  '注册',
  '首用',
];
function conversionDay(d) {
  return [
    d.day,
    d.clicks,
    d.started,
    d.complete,
    d.completedVisitors,
    d.installed,
    d.opened,
    d.verified,
    d.upgraded,
    d.registered,
    d.firstUse,
  ];
}
function downloadStatus(m) {
  const { firstTicket, firstDistribution } = growthData;
  const n = m.total('tracked'),
    started = m.total('started'),
    complete = m.total('complete');
  const note = !n
    ? '区间内暂无带下载编号的点击，无法估算传输完成数。'
    : !started
      ? '尚未匹配到 CDN 日志，下载完成数暂不可用。'
      : `${fmt(n)} 次带编号的点击中，${fmt(started)} 次有传输记录，${fmt(complete)} 次覆盖全部字节。未匹配的点击不判定为失败。`;
  const coverage =
    firstDistribution && firstDistribution <= growthData.to
      ? '匿名安装与启动数据从 ' + firstDistribution + ' 起，仅包含开启统计的副本。'
      : '区间内没有安装或启动数据，旧版本未采集的记录无法补回。';
  const from =
    firstTicket && firstTicket > growthData.from && firstTicket <= growthData.to ? '下载编号从 ' + firstTicket + ' 起。' : '';
  return `<div class="growthFootnote">${ic('info')}<div>${from}${note} ${coverage}</div></div>`;
}
function renderConversion() {
  const m = conversionModel(),
    t = m.total;
  const sets = conversionTrend(m);
  const tabs = pills('growthTrend', { new: '新装', upgrade: '升级', web: '下载', sign: '账号' }, growthFilter.trend, '趋势指标');
  const daily = m.daily.map((d) => [d.day, ...conversionDay(d).slice(1).map(fmt)]);
  const first = Object.entries(launchNames)
    .map(([k, label]) => label + ' ' + fmt(m.amount('new', 'firstOpen.' + k)))
    .join('　');
  $('business').innerHTML =
    growthHeader() +
    `<div class="growthView"><div class="statsRow">
      ${growthCard('下载完成（估算）', t('completedVisitors'), m.daily.length === 1 ? '人' : '人次', '完整传输 ' + fmt(t('complete')) + ' 次', 0)}
      ${growthCard('新装成功', t('installed'), '次', '运行安装向导 ' + fmt(t('setup')) + ' 次', 1)}
      ${growthCard('新装首次打开', t('opened'), '次', '手动打开 ' + fmt(m.amount('new', 'firstOpen.manual')) + ' 次', 2)}
      ${growthCard('老用户升级成功', t('upgraded'), '次', '升级包校验完成 ' + fmt(t('verified')) + ' 次', 3)}</div>
      ${downloadStatus(m)}
      <div class="growthSplit">${conversionRates(m)}${versionSummary()}</div>
      <div class="growthSplit">${growthPanel('每日趋势', chartLegend(sets) + canvasFor('cohortPlot', '每日趋势'), tabs, 'growthTrend')}
      ${launchSummary(m)}</div>
      ${installSummary(m)}
      ${growthDaily('每日明细', '新装首次打开来源　' + first, conversionDailyHeader, daily, 'conversionDaily')}
    </div>` +
    stamped('下载完成仅表示完整传输估算，无法确认本地保存。');
  plotGrowth(sets);
}
function exportConversion() {
  const m = conversionModel();
  const metricNames = {
    setup: '运行向导',
    start: '开始安装',
    installed: '安装成功',
    cancelled: '取消',
    failed: '失败',
    firstOpen: '首次打开',
    verified: '升级包校验',
    active: '启动样本',
    succeeded24h: '向导后24小时内安装',
    opened7d: '安装后7天内打开',
    click: '有编号点击',
    started: '开始传输',
    complete: '下载完成估算',
    completedVisitors: '完成下载人数（按日去重估算）',
  };
  const sources = { ...distributionNames, web: '官网下载', client: '客户端' };
  const perVersion = growthData.distribution.map((e) => {
    const [kind, mode] = e.key.split('.');
    return [e.day, sources[e.channel], e.version, metricNames[kind], launchNames[mode] || '', e.count];
  });
  saveCSV(
    '用户转化_' + growthData.from + '_' + growthData.to,
    [
      ['下载完成为完整传输估算。空白表示缺少记录，不能确认保存。安装与启动仅计入开启统计的副本。'],
      [...conversionDailyHeader, '访客（按日去重）', '点击下载（按日去重）', '带编号点击', '注册24小时首用', '注册7天首付'],
      ...m.daily.map((d) => [...conversionDay(d), d.visitors, d.downloaders, d.tracked, d.used24h, d.paid7d]),
      [],
      ['转化阶段', '达成数', '参与数', '未观测到达成', '转化率'],
      ...m.rates.map(([name, n, d]) => [name, n, d, remainder(n, d), d ? part(n, d) : '']),
      [],
      installHead,
      ...installRows(m),
      [],
      ['日期', '类别', '版本', '指标', '首次启动来源', '次数'],
      ...perVersion,
    ],
    false
  );
}
