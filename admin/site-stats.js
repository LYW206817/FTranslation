'use strict';
let BASE = 0,
  TODAY = 0,
  firstDay = 0,
  siteReport = null,
  siteDays = [];
const iso = (i) => new Date(BASE + i * DAY).toISOString().slice(0, 10);
const dateIndex = (s) => Math.round((Date.parse(s) - BASE) / DAY);
const mmdd = (i) => iso(i).slice(5).replace('-', '/');
const labelDate = (i) => new Date(BASE + i * DAY).getUTCMonth() + 1 + '月' + new Date(BASE + i * DAY).getUTCDate() + '日';
const sourceNames = {
  direct: '直接或未知',
  github: 'GitHub',
  baidu: '百度',
  bilibili: '哔哩哔哩',
  wechat: '微信',
  bing: '必应',
  google: 'Google',
  sogou: '搜狗',
  zhihu: '知乎',
  douyin: '抖音',
  xiaohongshu: '小红书',
  weibo: '微博',
  qq: 'QQ',
  other: '其他外站',
};
const deviceNames = { windows: 'Windows', android: 'Android', ios: 'iOS / iPadOS', mac: 'macOS', linux: 'Linux', other: '其他系统' };
const actNames = {
  intents: '前往下载区',
  downloads: '点击安装包',
  speech: '查看实时同传',
  full: '展开同传全文',
  copy: '复制官网链接',
};
const deviceColors = ['#3468f4', '#06ad98', '#8c78e8', '#f3ac42', '#6188ba', '#adbed5'];
const sumKeys = ['visitors', 'downloaders', 'views', ...Object.keys(actNames)];
const transferLabels = {
  tracked: '带编号点击',
  started: '开始传输次数',
  complete: '完整传输次数',
  completedVisitors: '完成下载人数（估算）',
};
function sumGroups(list, key) {
  const map = new Map();
  for (const day of list) {
    for (const g of day[key]) {
      const entry = map.get(g.key) || { key: g.key, visitors: 0, downloaders: 0 };
      entry.visitors += g.visitors;
      entry.downloaders += g.downloaders;
      map.set(g.key, entry);
    }
  }
  return [...map.values()].sort((a, b) => b.visitors - a.visitors);
}
function aggregate(list) {
  const known = list.filter((row) => row.visitors != null);
  const values = Object.fromEntries(sumKeys.map((k) => [k, known.length ? sumItems(known, k) : null]));
  for (const k of Object.keys(transferLabels)) {
    const matched = known.filter((d) => d[k] != null);
    values[k] = matched.length ? sumItems(matched, k) : null;
  }
  return { ...values, count: known.length, sources: sumGroups(known, 'sources'), devices: sumGroups(known, 'devices') };
}
function sitePreset(value) {
  const end = value === '-1' ? TODAY - 1 : TODAY;
  return { start: value === 'all' ? firstDay : end - Math.abs(Number(value)) + 1, end, preset: value };
}
function loadSite(report, period) {
  const { days, asOfUnix, firstEventUnix } = report;
  if (!days.length) throw failure('官网统计未返回日期。');
  siteReport = report;
  const today = Date.parse(day(millis(asOfUnix)));
  BASE = Math.min(Date.parse(days[0].day), today - 89 * DAY, period?.from ? Date.parse(period.from) : today);
  TODAY = dateIndex(day(millis(asOfUnix)));
  firstDay = firstEventUnix == null ? TODAY : dateIndex(day(millis(firstEventUnix)));
  const map = new Map(days.map((row) => [row.day, row]));
  const empty = Object.fromEntries(sumKeys.map((k) => [k, null]));
  siteDays = Array.from({ length: TODAY + 1 }, (_, i) => {
    const row = map.get(iso(i));
    return { i, ...(row?.totals ?? empty), ...row?.transfer, sources: row?.sources || [], devices: row?.devices || [] };
  });
  if (period?.from && dateIndex(period.from) >= 0 && dateIndex(period.to) <= TODAY) {
    Object.assign(state, { start: dateIndex(period.from), end: dateIndex(period.to), preset: period.preset || '' });
  } else Object.assign(state, sitePreset(period?.preset || '30'));
  $('siteFooter').innerHTML = `<span>${clockLabel}</span><span>${
    firstEventUnix == null
      ? '暂无上报记录。'
      : '自 ' + dt(millis(firstEventUnix)) + ' 起采集。采集前显示“—”，首日和今天仅含已记录时段。'
  }</span>`;
  refresh();
}
const siteTime = () => dt(millis(siteReport.asOfUnix)).slice(11);
const coverage = () =>
  !total.count
    ? '此时段尚无采集记录'
    : total.count < periods()
      ? `仅覆盖 ${total.count} 天，从 ${iso(firstDay)} 起`
      : state.end === TODAY
        ? '今天截至 ' + siteTime()
        : state.start === firstDay
          ? '包含采集首日'
          : '按自然日统计';
const rate = (a) => (a.visitors ? (a.downloaders / a.visitors) * 100 : null);
const metric = (a, key) => (key === 'rate' ? rate(a) : a[key]);

const state = {
  start: TODAY - 29,
  end: TODAY,
  preset: '30',
  series: 'audience',
  hidden: null,
  page: 1,
  sort: 'i',
  dir: -1,
  sourceSort: 'visitors',
  sourceDir: -1,
};
const colors = { visitors: '#2c63f1', downloaders: '#00a18c', views: '#8361e7', downloads: '#e88b30', rate: '#009e8a' };
const palette = { visitors: '#e9f0ff', downloaders: '#e1f7f3', views: '#f1ebff', downloads: '#fff2e2' };
const tiles = { visitors: 'people', downloaders: 'customer', views: 'eye', downloads: 'click' };
const names = {
  visitors: '访客人数',
  downloaders: '点击下载人数',
  views: '浏览次数',
  downloads: '安装包点击次数',
  rate: '下载点击率',
};
const periods = () => state.end - state.start + 1;
const isUV = () => periods() === 1;
function nameOf(k) {
  if (!isUV() && k === 'visitors') return '访客人次';
  if (!isUV() && k === 'downloaders') return '点击下载人次';
  if (!isUV() && k === 'completedVisitors') return '完成下载人次（估算）';
  return names[k] || transferLabels[k];
}
let rows, total, previous;
const dates = () =>
  iso(state.start).replaceAll('-', '/') + (state.start === state.end ? '' : ' – ' + iso(state.end).replaceAll('-', '/'));
const modeLabel = () => (isUV() ? '单日去重' : '按日累加');
function selectButtons(selector, key, active) {
  all('[' + selector + ']').forEach((b) => b.setAttribute('aria-pressed', String(b.dataset[key] === String(active))));
}
function refresh() {
  rows = siteDays.slice(state.start, state.end + 1);
  total = aggregate(rows);
  previous = state.start - periods() > firstDay ? aggregate(siteDays.slice(state.start - periods(), state.start)) : null;
  state.page = 1;
  selectButtons('data-range', 'range', state.preset);
  $('rangeLabel').textContent = dates();
  $('calendar').setAttribute('aria-label', '自定义日期，' + dates());
  $('calendar').classList.toggle('custom', !state.preset);
  $('how').textContent = modeLabel();
  const span =
    periods() === 1
      ? state.end === TODAY
        ? '今日'
        : state.end === TODAY - 1
          ? '昨日'
          : labelDate(state.end)
      : state.preset === 'all'
        ? '全部时段'
        : state.preset
          ? '近 ' + periods() + ' 天'
          : '所选 ' + periods() + ' 天';
  $('sumTitle').textContent = span + '总计';
  $('basis').textContent = isUV() ? '同一浏览器只计一次' : '同一浏览器每天计一次';
  $('finishLabel').textContent = nameOf('completedVisitors');
  $('finishCount').textContent = fmt(total.completedVisitors);
  $('asof').innerHTML = ic('clock') + '<span>北京时间，</span>' + coverage();
  renderMetrics();
  renderRing();
  renderChart();
  renderSources();
  renderDevices();
  renderActions();
  renderDaily();
}
function delta(k) {
  if (periods() === 1 && state.end === TODAY) return '';
  const before = previous && metric(previous, k),
    now = metric(total, k);
  if (before === null || now === null || (!before && k !== 'rate')) return '';
  const v = k === 'rate' ? now - before : ((now - before) / before) * 100;
  if (Math.abs(v) < 0.05) return '<span>持平</span>';
  return (
    '<span class="delta ' +
    (v < 0 ? 'negative' : '') +
    '" aria-label="' +
    (v < 0 ? '降低' : '增长') +
    Math.abs(v).toFixed(1) +
    (k === 'rate' ? ' 个百分点' : '%') +
    '">' +
    ic('upRight') +
    Math.abs(v).toFixed(1) +
    (k === 'rate' ? ' 个百分点' : '%') +
    '</span>'
  );
}
const vsText = () => (periods() === 1 ? '较 ' + mmdd(state.start - 1) : '较前 ' + periods() + ' 天');
function renderMetrics() {
  $('metrics').innerHTML = Object.keys(tiles)
    .map((k) => {
      const d = delta(k);
      const meta =
        periods() === 1 && state.end === TODAY && previous
          ? '昨日全天 ' + fmt(previous[k])
          : d
            ? '<span>' + vsText() + '</span>' + d
            : '<span>暂无可比数据</span>';
      const title =
        previous && metric(previous, k) != null
          ? '上期 ' + iso(state.start - periods()) + ' 至 ' + iso(state.start - 1) + '，共 ' + fmt(previous[k])
          : '没有完整上期';
      return (
        '<article class="kpi" data-css="--tone:' +
        colors[k] +
        ';--tint:' +
        palette[k] +
        '"><div class="metricTop"><span class="tile">' +
        ic(tiles[k]) +
        '</span>' +
        nameOf(k) +
        btnHelp(k, nameOf(k)) +
        '</div><b class="num">' +
        fmt(total[k]) +
        '</b><div class="change" title="' +
        title +
        '">' +
        meta +
        '</div>' +
        spark(k) +
        '</article>'
      );
    })
    .join('');
}
function sortHead(k, label, src = false) {
  const sorted = state[src ? 'sourceSort' : 'sort'] === k,
    dir = state[src ? 'sourceDir' : 'dir'];
  return (
    '<th scope="col" ' +
    (sorted ? 'aria-sort="' + (dir === 1 ? 'ascending' : 'descending') + '"' : '') +
    '><button data-' +
    (src ? 'source' : 'sort') +
    '="' +
    k +
    '">' +
    label +
    ic(sorted ? 'down' : 'sort') +
    '</button></th>'
  );
}
function sortedRows(data, key, direction) {
  return [...data].sort((a, b) => {
    const x = metric(a, key),
      y = metric(b, key);
    if (x == null || y == null) return x == null ? (y == null ? 0 : 1) : -1;
    return (x - y) * direction;
  });
}
function sourceIcon(key) {
  const style = {
    direct: ['#3968d9', '#eaf2ff', ic('direct')],
    github: ['#fff', '#223042', ic('github')],
    baidu: ['#fff', '#355cff', '百'],
    bilibili: ['#f06493', '#fff0f7', ic('bilibili')],
    wechat: ['#07ab56', '#e6f9ee', ic('wechat')],
    bing: ['#078c8b', '#ddf8f8', 'b'],
    other: ['#7585a2', '#eef2fc', ic('globe')],
  };
  const [fg, bg, sign] = Object.hasOwn(style, key) ? style[key] : style.other;
  return '<span class="sicon" data-css="--tone:' + fg + ';--tint:' + bg + '">' + sign + '</span>';
}
function renderSources() {
  $('attrib').textContent = isUV() ? '按首次访问归因' : '按每日首次访问归因';
  const data = sortedRows(total.sources, state.sourceSort, state.sourceDir);
  const body = data
    .map(
      (r) =>
        '<tr><td><span class="place">' +
        sourceIcon(r.key) +
        (sourceNames[r.key] || '其他外站') +
        '</span></td><td>' +
        fmt(r.visitors) +
        '</td><td><div class="barline"><i class="track"><i data-css="--ratio:' +
        part(r.visitors, total.visitors) +
        '"></i></i><span>' +
        part(r.visitors, total.visitors) +
        '</span></div></td><td>' +
        fmt(r.downloaders) +
        '</td><td>' +
        pct(rate(r)) +
        '</td></tr>',
    )
    .join('');
  const head =
    '<thead><tr><th>来源</th>' +
    sortHead('visitors', nameOf('visitors'), true) +
    '<th>访客占比</th>' +
    sortHead('downloaders', nameOf('downloaders'), true) +
    sortHead('rate', '点击率', true) +
    '</tr></thead>';
  $('sourceData').innerHTML = body
    ? '<table>' + head + '<tbody>' + body + '</tbody></table>'
    : '<div class="empty">' + (total.count ? '此时段没有访客' : '此时段尚未采集') + '</div>';
}
function renderDevices() {
  const dev = total.devices;
  const bars = dev
    .map(
      (r) =>
        '<i title="' +
        deviceNames[r.key] +
        ' ' +
        part(r.visitors, total.visitors) +
        '" data-css="--v:' +
        r.visitors +
        ';--tone:' +
        deviceColors[Object.keys(deviceNames).indexOf(r.key)] +
        '"></i>',
    )
    .join('');
  const list = dev
    .map(
      (r) =>
        '<div class="device-row">' +
        dot(deviceColors[Object.keys(deviceNames).indexOf(r.key)]) +
        deviceNames[r.key] +
        '<b>' +
        fmt(r.visitors) +
        '</b><span>' +
        part(r.visitors, total.visitors) +
        '</span></div>',
    )
    .join('');
  const windows = dev.find((d) => d.key === 'windows');
  const note =
    windows && total.downloaders
      ? '<div class="device-note">' +
        ic('customer') +
        '<span>点击下载的访客中，<b>' +
        part(windows.downloaders, total.downloaders) +
        '</b> 来自 Windows。</span></div>'
      : '';
  $('deviceData').innerHTML = list
    ? '<div class="stack">' + bars + '</div><div class="device-list">' + list + '</div>' + note
    : '<div class="empty">' + (total.count ? '此时段没有访客' : '此时段尚未采集') + '</div>';
}
function renderActions() {
  const icons = ['direct', 'download', 'speech', 'export', 'copy'];
  $('actData').innerHTML = Object.entries(actNames)
    .map(([k, label], i) => '<div><span>' + ic(icons[i]) + label + '</span><b>' + fmt(total[k]) + '</b></div>')
    .join('');
}
function cells(r) {
  return (
    '<td>' +
    fmt(r.visitors) +
    '</td><td>' +
    fmt(r.downloaders) +
    '</td><td>' +
    pct(rate(r), 2) +
    '</td><td>' +
    fmt(r.views) +
    '</td><td>' +
    fmt(r.downloads) +
    '</td><td>' +
    fmt(r.completedVisitors) +
    '</td>'
  );
}
const size = 10;
function renderDaily() {
  const n = periods(),
    last = Math.ceil(n / size);
  $('daysN').textContent = '共 ' + n + ' 天，按北京时间统计';
  const data = sortedRows(rows, state.sort, state.dir).slice((state.page - 1) * size, state.page * size);
  const head =
    '<thead><tr>' +
    [
      ['i', '日期'],
      ['visitors', '访客人数'],
      ['downloaders', '点击下载人数'],
      ['rate', '点击率'],
      ['views', '浏览次数'],
      ['downloads', '安装包点击次数'],
      ['completedVisitors', '完成下载（估）'],
    ]
      .map(([k, label]) => sortHead(k, label))
      .join('') +
    '</tr></thead>';
  const body = data
    .map(
      (r) =>
        '<tr data-row="' +
        r.i +
        '"><td><button>' +
        iso(r.i) +
        '</button>' +
        (r.i === TODAY || r.i === firstDay ? '<span class="today">' + (r.i === TODAY ? '今天' : '首日') + '</span>' : '') +
        '</td>' +
        cells(r) +
        '</tr>',
    )
    .join('');
  const foot = '<tfoot><tr><td>' + modeLabel() + '总计</td>' + cells(total) + '</tr></tfoot>';
  $('dayData').innerHTML = '<table>' + head + '<tbody>' + body + '</tbody>' + foot + '</table>';
  const pageBtn = (i, label, extra = '') =>
    '<button ' +
    (i === state.page ? 'aria-current="page" ' : '') +
    (i < 1 || i > last ? 'disabled ' : '') +
    'data-page="' +
    i +
    '" ' +
    extra +
    '>' +
    label +
    '</button>';
  const pages = Array.from({ length: last }, (_, i) => i + 1).filter((i) => Math.abs(i - state.page) <= 1 || i === 1 || i === last);
  const controls =
    pageBtn(state.page - 1, ic('arrow'), 'class="prev" aria-label="上一页"') +
    pages.map((i, j) => (j && i > pages[j - 1] + 1 ? '…' : '') + pageBtn(i, i)).join('') +
    pageBtn(state.page + 1, ic('arrow'), 'aria-label="下一页"');
  $('pager').innerHTML =
    '<span>' +
    (isUV() ? '同一浏览器在北京自然日内只计一次。' : '按日去重后相加，区间总计的单位为人次。') +
    '</span>' +
    (last > 1 ? '<div>' + controls + '</div>' : '');
}
