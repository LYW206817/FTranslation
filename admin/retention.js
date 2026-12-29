'use strict';
const retentionFields = [
  ['d1', '次日'],
  ['d7', '第 7 天'],
  ['d30', '第 30 天'],
];
const retentionHeader = ['首用日期', '首次使用', '次日留存', '第 7 天留存', '第 30 天留存'];
function retentionCohorts() {
  return retentionFields.map(([key, label]) => {
    const rows = growthData.days.filter((row) => row[key] != null);
    return { key, label, total: sumItems(rows, 'firstUse'), back: sumItems(rows, key), count: rows.length };
  });
}
function retentionCell(n, d) {
  if (!d) return '<span class="cohortEmpty" title="当天无首用账号">—</span>';
  if (n == null) return '<span class="cohortPending">待观察</span>';
  const level = Math.min(5, Math.ceil((n * 5) / d));
  return `<div class="cohortHeat level${level}" aria-label="${n} 人回访，共 ${d} 人">
    <strong>${part(n, d)}</strong><small>${fmt(n)} / ${fmt(d)}</small></div>`;
}
function retentionSummary(stats) {
  const total = sumItems(growthData.days, 'firstUse');
  const markup = stats
    .map(({ label, total: d, back: n, count }) => {
      const note = !d ? (total && count < growthData.days.length ? '待观察' : '暂无首用账号') : fmt(n) + ' / ' + fmt(d) + ' 人';
      return `<div class="retentionStrip"><span>${label}留存</span><b>${part(n, d)}</b>
      <small>${note}</small>${tinyBar(d ? (100 * n) / d : 0, '#009e8a')}</div>`;
    })
    .join('');
  const earlier = stats[2].count === 0 ? smallAction('growthEarlier', '查看近 90 天') : '';
  return growthPanel(
    '留存率',
    `<div class="retentionBands">${markup}</div>
    <p class="cohortNote">仅统计回访日已经结束的首用账号。第 30 天留存需要完整的 30 天观察期。</p>`,
    earlier
  );
}
function renderRetention() {
  const { activity, days, to } = growthData;
  const labels = to === growthData.today ? '今天' : to.slice(5).replace('-', '/');
  const stats = retentionCohorts();
  const rows = days.map((row) => [
    row.day,
    fmt(row.firstUse),
    ...retentionFields.map(([key]) => retentionCell(row[key], row.firstUse)),
  ]);
  const sets = [
    { name: '当日活跃', color: growthColors[0], data: days.map((d) => d.active) },
    { name: '首次使用', color: growthColors[1], data: days.map((d) => d.firstUse) },
  ];
  const heatKey =
    '<div class="heatKey" aria-hidden="true">低' +
    Array.from({ length: 6 }, (_, i) => '<i class="level' + i + '"></i>').join('') +
    '高</div>';
  const view = growthDaily(
    '首用日留存表',
    '按行查看同一天首次使用的账号，格内显示回访人数 / 首用人数。',
    retentionHeader,
    rows,
    'heatGrid'
  );
  $('business').innerHTML =
    growthHeader() +
    `<div class="growthView"><div class="statsRow">
    ${growthCard('日活跃账号', activity.daily, '人', labels + '产生网关用量', 0)}
    ${growthCard('周活跃账号', activity.weekly, '人', '截至' + labels + '的近 7 天', 1)}
    ${growthCard('月活跃账号', activity.monthly, '人', '截至' + labels + '的近 30 天', 2)}
    ${growthCard('区间活跃账号', activity.period, '人', '其中首次使用 ' + fmt(sumItems(days, 'firstUse')) + ' 人', 3)}</div>
    <div class="growthSplit retentionSplit">
    ${growthPanel('活跃与首用', chartLegend(sets) + canvasFor('cohortPlot', '活跃与首用趋势'), '', 'growthTrend')}
    ${retentionSummary(stats)}</div>
    <div class="retentionTable">${view}${heatKey}</div>
    </div>` +
    stamped('按网关实际记账账号去重，仅登录或托盘驻留不计。');
  plotGrowth(sets);
}
function exportRetention() {
  const { activity, days, from, to } = growthData;
  const lines = days.map((r) => {
    const measures = retentionFields.flatMap(([key]) => [r[key], r[key] != null && r.firstUse ? part(r[key], r.firstUse) : '']);
    return [r.day, r.registered, r.active, r.firstUse, ...measures];
  });
  saveCSV(
    '用户留存_' + from + '_' + to,
    [
      ['按网关用量账号去重。未完成观察的回访人数留空，无首用账号时不计算留存率。'],
      ['区间末日', '日活跃', '周活跃', '月活跃', '区间去重'],
      [to, activity.daily, activity.weekly, activity.monthly, activity.period],
      [],
      ['窗口', '已观察首用人数', '回访人数', '留存率'],
      ...retentionCohorts().map((r) => [r.label, r.total, r.total ? r.back : '', r.total ? part(r.back, r.total) : '']),
      [],
      ['日期', '当天注册', '当天活跃', '首次使用', '次日回访', '次日留存', '第7天回访', '第7天留存', '第30天回访', '第30天留存'],
      ...lines,
    ],
    false
  );
}
