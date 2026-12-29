'use strict';
function help(key) {
  const parts = {
    visitors: [
      '访客人数与人次',
      '按浏览器估算，无法识别同一个人用不同浏览器或设备访问。每天更换匿名标识，同一浏览器同一天内只计一次。多天累计时，一位访客连续来两天会计为两人次。',
    ],
    downloaders: [
      '点击下载人数',
      '统计点过 Windows 安装包链接的访客。同一浏览器一天点三次，只计一人，安装包点击次数记三次。跳转到下载区单独统计。',
    ],
    rate: [
      '下载点击率',
      '点击下载人数 ÷ 访客人数。按日累加时，两项都取累计人次。区间点击率由总数计算，不取每日百分比的平均值。没有访客时显示“—”。',
    ],
    views: ['浏览次数', '首页可见时记一次，刷新另计。点击页面内锚点不重复计入。'],
    downloads: [
      '安装包点击次数',
      '每次点击官网安装包链接都计入，不含软件内更新。下载完成按 CDN 发送完整包的记录估算，无法确认文件已保存。安装与首次打开见用户转化。',
    ],
    time: [
      '时间与比较',
      '按北京时间划分自然日，近 7、30、90 天均含今天。图表按日统计，点选趋势图可查看当天明细。区间对比使用紧邻的同样天数，含今天的区间可能低估增长。今天和采集首日只有部分数据。上期缺失或基数为零时不计算增长率。',
    ],
    source: [
      '来源与设备',
      '按每日首次到访归因。来源取自已知渠道标记或引荐网站，无法确认为外站时归入直接或未知。禁止跟踪、拦截上报等情况可能造成漏计。',
    ],
  };
  const order = key === 'all' ? Object.keys(parts) : [key, ...Object.keys(parts).filter((k) => k !== key)];
  const body = '<p class="hint">按北京时间统计。每天使用独立的匿名标识，不关联账号，也不跨天识别访客。</p>';
  openDialog('统计口径', body + order.map((k) => '<h3>' + parts[k][0] + '</h3><p>' + parts[k][1] + '</p>').join(''));
}
function pickDate() {
  const field = (id, label, i) =>
    '<label>' +
    label +
    '<input type="date" id="' +
    id +
    '" required min="' +
    iso(0) +
    '" max="' +
    iso(TODAY) +
    '" value="' +
    iso(i) +
    '"></label>';
  openDialog(
    '自定义日期',
    '<p>按北京时间统计，包含起止两天。</p><form id="rangeForm"><div class="days-range">' +
      field('fromDate', '开始日期', state.start) +
      field('toDate', '结束日期', state.end) +
      '</div><p id="error" role="alert"></p><small>可选日期　' +
      iso(0) +
      ' – ' +
      iso(TODAY) +
      '</small><div class="dialogActions"><button type="button" class="outline" data-close>取消</button><button class="primary" type="submit">应用日期</button></div></form>',
  );
  $('rangeForm').onsubmit = (e) => {
    e.preventDefault();
    const start = dateIndex($('fromDate').value),
      end = dateIndex($('toDate').value);
    if (!(start >= 0 && start <= end && end <= TODAY)) {
      $('error').textContent = '请选择有效区间，开始日期不能晚于结束日期。';
      return;
    }
    $('dialog').close();
    setDates(start, end, '');
  };
}
function deviceDetails() {
  const table =
    '<table><thead><tr><th>设备</th><th>访客</th><th>点下载</th><th>点击率</th></tr></thead><tbody>' +
    total.devices
      .map(
        (r) =>
          '<tr><td>' +
          deviceNames[r.key] +
          '</td><td>' +
          fmt(r.visitors) +
          '</td><td>' +
          fmt(r.downloaders) +
          '</td><td>' +
          pct(rate(r), 2) +
          '</td></tr>',
      )
      .join('') +
    '</tbody></table>';
  openDialog(
    '设备明细',
    '<p class="hint">' +
      dates() +
      '<br>' +
      modeLabel() +
      '，单位为' +
      (isUV() ? '人' : '人次') +
      '。</p>' +
      (total.visitors ? table : '<p class="empty">' + (total.count ? '此时段没有访客' : '此时段尚未采集') + '</p>'),
  );
}
function showDay(i) {
  const d = siteDays[i];
  if (d.visitors == null) {
    openDialog(iso(i) + ' 明细', hint('当天还没有开始采集官网数据。') + closeModal());
    return;
  }
  const fields = { ...names, ...transferLabels, intents: actNames.intents, speech: actNames.speech, full: actNames.full, copy: actNames.copy };
  let body =
    '<p class="hint">按当日浏览器去重。' +
    (i === TODAY
      ? '今天截至 ' + siteTime() + '。'
      : i === firstDay
        ? '从 ' + dt(millis(siteReport.firstEventUnix)).slice(11) + ' 开始采集。'
        : '') +
    '点击下载人数不代表成功下载人数。</p>';
  body += Object.entries(fields)
    .map(
      ([k, label]) =>
        '<div class="countRow"><span>' + label + '</span><b>' + (k === 'rate' ? pct(rate(d), 2) : fmt(d[k])) + '</b></div>',
    )
    .join('');
  openDialog(
    iso(i) + ' 明细',
    body +
      '<div class="dialogActions"><button class="outline" data-close>关闭</button><button class="primary" id="onlyDay">只看这一天</button></div>',
  );
  $('onlyDay').onclick = () => {
    $('dialog').close();
    setDates(i, i, i === TODAY ? '1' : i === TODAY - 1 ? '-1' : '');
    window.scrollTo(0, 0);
  };
}
function downloadCSV() {
  const columns = ['visitors', 'downloaders', 'rate', 'views', 'downloads', ...Object.keys(transferLabels), 'intents', 'speech', 'full', 'copy'];
  const pack = (name, r) => [name, ...columns.map((k) => (k === 'rate' ? pct(rate(r), 2) : (r[k] ?? '—')))];
  const data = [
    ['北京时间', dates(), modeLabel(), coverage()],
    ['当前区间', ...columns.map((k) => nameOf(k) || actNames[k])],
    pack('总计', total),
    [],
    ['日期', ...columns.map((k) => names[k] || transferLabels[k] || actNames[k])],
    ...rows.map((d) => pack(iso(d.i), d)),
  ];
  for (const [name, dataList, dict] of [
    ['来源', total.sources, sourceNames],
    ['设备', total.devices, deviceNames],
  ]) {
    data.push([], [name, nameOf('visitors'), nameOf('downloaders'), '点击率']);
    dataList.forEach((d) => data.push([dict[d.key], d.visitors, d.downloaders, pct(rate(d), 2)]));
  }
  data.push([], ['首条记录', dt(millis(siteReport.firstEventUnix))], ['完成下载按点击日的完整传输估算，无法确认本地保存。没有匹配传输时留空或显示“—”。']);
  saveCSV('官网统计_' + iso(state.start) + '_' + iso(state.end), data, false);
}
function setDates(start, end, preset) {
  Object.assign(state, { start, end, preset });
  refresh();
}
all('[data-range]').forEach(
  (button) =>
    (button.onclick = () => {
      const v = button.dataset.range,
        end = v === '-1' ? TODAY - 1 : TODAY;
      setDates(v === 'all' ? firstDay : end - Math.abs(Number(v)) + 1, end, v);
    }),
);
all('[data-series]').forEach(
  (btn) =>
    (btn.onclick = () => {
      state.series = btn.dataset.series;
      state.hidden = null;
      renderChart();
    }),
);
$('legend').onclick = (e) => {
  const b = e.target.closest('[data-line]');
  if (!b || series[state.series].length === 1) return;
  state.hidden = state.hidden === null ? b.dataset.line : null;
  renderChart();
};
$('plot').onpointermove = (e) => {
  if (e.pointerType !== 'touch') pointAt(matchPoint(e));
};
$('plot').onpointerleave = () => hidePoint();
$('plot').onblur = () => hidePoint();
$('plot').onclick = (e) => {
  hidePoint();
  showDay(state.start + Math.max(0, Math.min(periods() - 1, matchPoint(e))));
};
$('plot').onkeydown = (e) => {
  if (e.key === 'Escape') hidePoint();
  if (e.key === 'Enter') {
    e.preventDefault();
    const i = hover;
    hidePoint();
    showDay(i === -1 ? state.end : state.start + i);
  }
  if (['ArrowLeft', 'ArrowRight'].includes(e.key)) {
    e.preventDefault();
    pointAt(hover < 0 ? (e.key === 'ArrowLeft' ? periods() - 1 : 0) : hover + (e.key === 'ArrowLeft' ? -1 : 1));
  }
};
$('completion').onclick = () => {
  const body =
    hint(total.started == null ? '尚未匹配到这个时段的下载传输记录，无法估算完成量。' : '按点击日期归属。同一浏览器一天多次完成只计一人，多日累计每日人次。') +
    kv(nameOf('downloaders'), fmt(total.downloaders)) +
    kv('安装包点击次数', fmt(total.downloads)) +
    Object.keys(transferLabels).map((k) => kv(nameOf(k), fmt(total[k]))).join('') +
    '<p>分段传输和断点续传会按下载编号合并，覆盖全部字节才算完成。未匹配的点击不判定为失败。无法确认本地保存，安装与首次打开见用户转化。</p>';
  openDialog('下载完成情况', body + closeModal());
};
$('calendar').onclick = pickDate;
$('export').onclick = downloadCSV;
$('deviceDetails').onclick = deviceDetails;
$('close').onclick = () => $('dialog').close();
$('dialog').onclick = (e) => {
  const box = $('dialog').getBoundingClientRect();
  if (
    !writing &&
    (e.target.closest('[data-close]') ||
      e.clientX < box.left ||
      e.clientX > box.right ||
      e.clientY < box.top ||
      e.clientY > box.bottom)
  ) {
    if (e.detail || e.target.closest('[data-close]')) $('dialog').close();
  }
};
document.addEventListener('click', (e) => {
  const b = e.target.closest('button'),
    props = b?.dataset;
  if (props?.help) help(props.help);
  const r = e.target.closest('[data-row]');
  if (r) showDay(Number(r.dataset.row));
  if (props?.page) {
    state.page = Number(props.page);
    renderDaily();
    $('daily').scrollIntoView({ block: 'start' });
  }
  if (props?.sort || props?.source) {
    const key = props.sort || props.source,
      sort = props.source ? 'sourceSort' : 'sort',
      dir = props.source ? 'sourceDir' : 'dir';
    state[dir] = state[sort] === key ? -state[dir] : -1;
    state[sort] = key;
    if (props.source) renderSources();
    else {
      state.page = 1;
      renderDaily();
    }
  }
});
const narrow = matchMedia('(max-width: 1000px)');
function setNav(open) {
  document.body.classList.toggle('navOpen', open);
  $('showNav').setAttribute('aria-expanded', String(open));
  $('side').inert = narrow.matches && !open;
  document.querySelector('main').inert = narrow.matches && open;
  if (open) $('hideNav').focus();
}
narrow.onchange = () => setNav(false);
$('showNav').onclick = () => setNav(true);
$('hideNav').onclick = $('veil').onclick = () => {
  setNav(false);
  (document.querySelector('.bizHeader [data-b="nav"]') || $('showNav')).focus();
};
$('collapse').onclick = () => {
  const collapsed = document.body.classList.toggle('mini');
  const label = collapsed ? '展开侧栏' : '收起侧栏';
  $('collapse').title = label;
  $('collapse').setAttribute('aria-label', label);
};
$('site').onclick = () => {
  if (!narrow.matches && document.body.classList.contains('mini')) {
    $('collapse').click();
    $('subnav').hidden = false;
  } else $('subnav').hidden = !$('subnav').hidden;
  $('site').setAttribute('aria-expanded', String(!$('subnav').hidden));
};
document.addEventListener('keydown', (e) => {
  if (e.key !== 'Escape') return;
  if (document.body.classList.contains('navOpen')) $('hideNav').click();
});
const links = all('#subnav a');
links.forEach((a) => (a.onclick = () => setNav(false)));
function trackNav() {
  if (pageType !== 'site' || !session.active) return;
  const nearEnd = scrollY + innerHeight >= document.documentElement.scrollHeight - 2;
  const current = nearEnd
    ? links.at(-1)
    : links.filter((a) => $(a.hash.slice(1)).getBoundingClientRect().top < innerHeight * 0.3).at(-1) || links[0];
  for (const a of links)
    if (a === current) a.setAttribute('aria-current', 'location');
    else a.removeAttribute('aria-current');
}
window.addEventListener('scroll', trackNav, { passive: true });
window.addEventListener('resize', trackNav);
setNav(false);
new ResizeObserver(draw).observe($('plot'));
