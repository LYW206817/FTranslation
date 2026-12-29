'use strict';
function area(points, floor, color, id, width, opacity) {
  const d = path(points),
    g = 'shade-' + id;
  const partial = state.end === TODAY && points.length > 1;
  const line = (d, extra = '') =>
    '<path d="' +
    d +
    '" fill="none" stroke="' +
    color +
    '" vector-effect="non-scaling-stroke" stroke-width="' +
    width +
    '" stroke-linecap="round" stroke-linejoin="round" ' +
    extra +
    '/>';
  const tail = partial
    ? line(path(points.slice(-2)), 'stroke-dasharray="' + (id.startsWith('s-') ? '1 2' : '4 5') + '" opacity=".82"')
    : '';
  return (
    '<defs><linearGradient id="' +
    g +
    '" x1="0" y1="0" x2="0" y2="1"><stop offset="0%" stop-color="' +
    color +
    '" stop-opacity="' +
    opacity +
    '"/><stop offset="100%" stop-color="' +
    color +
    '" stop-opacity=".012"/></linearGradient></defs>' +
    '<path d="' +
    d +
    'L' +
    points.at(-1)[0] +
    ',' +
    floor +
    'L' +
    points[0][0] +
    ',' +
    floor +
    'Z" fill="url(#' +
    g +
    ')"/>' +
    line(partial ? path(points.slice(0, -1)) : d) +
    tail
  );
}
function spark(k) {
  if (rows.length < 3) return '';
  const points = rows.map((v) => v[k]).filter((n) => n != null);
  if (points.length < 3) return '';
  const max = Math.max(...points),
    min = Math.min(...points);
  const pairs = points.map((n, i) => [1 + (98 * i) / (points.length - 1), 39 - ((n - min) * 33) / (max - min || 1)]);
  return (
    '<svg class="spark" viewBox="0 0 100 50" preserveAspectRatio="none" aria-hidden="true">' +
    area(pairs, 50, colors[k], 's-' + k, 1.65, 0.2) +
    '</svg>'
  );
}
function renderRing() {
  const p = rate(total),
    r = delta('rate');
  $('delta').innerHTML =
    periods() === 1 && state.end === TODAY && previous ? '昨日全天 ' + pct(rate(previous), 2) : r ? vsText() + r : '';
  const gap = p > 0 && p < 100 ? 0.72 : 0;
  const arc = (tone, length, off) =>
    '<circle cx="90" cy="90" r="76" pathLength="100" stroke="' +
    tone +
    '" stroke-width="17" fill="none" stroke-dasharray="' +
    length +
    ' 100" stroke-dashoffset="' +
    off +
    '" transform="rotate(-90 90 90)"/>';
  const chart =
    arc('#dfe8fa', Math.max(0, 100 - p - gap), -(p + gap / 2)) +
    (p ? arc(colors.downloaders, Math.max(p - gap, p / 2), -gap / 2) : '');
  $('ringBox').innerHTML =
    '<svg aria-hidden="true" viewBox="0 0 180 180">' +
    chart +
    '</svg><div class="center"><b>' +
    pct(p, 2) +
    '</b><small>下载点击率</small></div>';
  const item = (name, val, color) => '<div><span>' + dot(color) + name + '</span><b>' + fmt(val) + '</b></div>';
  $('split').innerHTML =
    item('已点下载', total.downloaders, colors.downloaders) +
    item('未点下载', total.count ? total.visitors - total.downloaders : null, '#aec4ec');
}
const series = { audience: ['visitors', 'downloaders'], times: ['views', 'downloads'], rate: ['rate'] };
let layout,
  hover = -1;
function renderChart() {
  const keys = series[state.series];
  selectButtons('data-series', 'series', state.series);
  $('chartTitle').textContent = periods() === 1 ? '单日数据' : '访问与下载趋势';
  $('legend').innerHTML =
    keys
      .map(
        (k) =>
          '<button data-line="' +
          k +
          '" ' +
          (keys.length === 1 ? 'disabled ' : '') +
          'aria-pressed="' +
          (state.hidden !== k) +
          '" data-css="--tone:' +
          colors[k] +
          '"><i></i>' +
          names[k] +
          '</button>',
      )
      .join('') +
    '<small>' +
    (periods() === 1 ? labelDate(state.start) : state.end === TODAY ? '<span class="dash"></span>今天未结束' : '按日统计') +
    '</small>';
  draw();
}
function draw() {
  hidePoint();
  const w = $('plot').clientWidth,
    h = $('plot').clientHeight;
  if (!w || !h || !siteReport || !rows?.length) return;
  const ks = series[state.series].filter((k) => state.hidden !== k);
  const values = rows.flatMap((r) => ks.map((k) => metric(r, k))).filter((n) => n != null);
  const biggest = Math.max(1, ...values);
  const step =
    [1, 2, 4, 5, 10, 15, 20, 25, 30, 40, 50, 75, 100, 125, 150, 200, 250, 300, 400, 500, 750, 1000].find((s) => s * 4 >= biggest) ||
    Math.ceil(biggest / 4);
  const left = state.series === 'rate' ? 38 : biggest > 990 ? 41 : 34,
    right = w - 22,
    top = 18,
    floor = h - 30,
    n = rows.length;
  const x = (i) => (n === 1 ? (left + right) / 2 : left + (i * (right - left)) / (n - 1));
  const y = (v) => floor - (v * (floor - top)) / (step * 4);
  layout = { x, y, left, right, top, floor, ks, w, h };
  let svg = '<svg width="100%" height="100%" viewBox="0 0 ' + w + ' ' + h + '" role="img" aria-label="按北京日统计，详见每日明细">';
  for (let i = 0; i <= 4; i++) {
    const v = step * i;
    svg +=
      '<text x="' +
      (left - 10) +
      '" y="' +
      (y(v) + 4) +
      '" text-anchor="end">' +
      fmt(v) +
      (state.series === 'rate' ? '%' : '') +
      '</text>' +
      '<path d="M' +
      left +
      ',' +
      y(v) +
      'H' +
      right +
      '" stroke="#dfe6ef" ' +
      (i ? 'stroke-dasharray="4 4"' : '') +
      '/>';
  }
  // 采集开始之前保留横轴范围和空白，不补零、不画穿缺口的折线。
  const unavailableCount = rows.findIndex((r) => r.visitors != null);
  if (unavailableCount > 0) {
    const stop = x(unavailableCount),
      span = stop - left;
    svg += `<rect class="untracked" x="${left}" y="${top}" width="${span}" height="${floor - top}" opacity=".76"/>`;
    if (span > 92)
      svg += `<text x="${left + span / 2}" y="${(floor + top) / 2}" class="untrackedLabel" text-anchor="middle">此时段未采集</text>`;
  }
  let ticks = Math.min(n, Math.max(2, Math.floor((right - left) / 68) + 1), 8);
  for (let i = 0; i < ticks; i++) {
    const j = Math.round(((n - 1) * i) / Math.max(1, ticks - 1));
    svg +=
      '<text x="' +
      x(j) +
      '" y="' +
      (h - 6) +
      '" text-anchor="middle">' +
      (n > 1 && rows[j].i === TODAY ? '今天' : mmdd(rows[j].i)) +
      '</text>';
  }
  ks.forEach((k, t) => {
    let points = [];
    rows.forEach((r, i) => {
      const v = metric(r, k);
      if (v != null) points.push([x(i), y(v)]);
      if (v == null || i === n - 1) {
        svg += seriesShape(points, k, t);
        points = [];
      }
    });
  });
  if (!values.length)
    svg +=
      '<text x="' +
      w / 2 +
      '" y="' +
      h / 2 +
      '" text-anchor="middle">' +
      (total.count ? '没有访客，暂无点击率' : '此时段尚未采集') +
      '</text>';
  $('chart').innerHTML = svg + '</svg>';
}
function seriesShape(pts, k, t) {
  if (!pts.length) return '';
  const { ks, floor } = layout,
    color = colors[k];
  if (periods() === 1) {
    const off = (t - (ks.length - 1) / 2) * 64,
      x = pts[0][0] + off,
      top = pts[0][1];
    return (
      '<rect x="' +
      (x - 22) +
      '" y="' +
      top +
      '" width="44" height="' +
      (floor - top) +
      '" rx="5" fill="' +
      color +
      '"/><text x="' +
      x +
      '" y="' +
      (top - 6) +
      '" text-anchor="middle">' +
      (k === 'rate' ? pct(rate(total)) : fmt(total[k])) +
      '</text>'
    );
  }
  let html = pts.length > 1 ? area(pts, floor, color, 'plot-' + k, 2.6, 0.17) : '';
  pts.forEach(([x, y], i) => {
    if (periods() <= 9 || i === pts.length - 1)
      html += '<circle cx="' + x + '" cy="' + y + '" r="4" stroke="white" stroke-width="1.8" fill="' + color + '"/>';
  });
  return html;
}
function hidePoint() {
  $('tooltip').hidden = true;
  $('cursor').hidden = true;
  hover = -1;
}
function pointAt(i) {
  if (periods() === 1 || !layout || !rows.length) return;
  hover = Math.min(periods() - 1, Math.max(0, i));
  const r = rows[hover],
    tip = $('tooltip'),
    line = $('cursor'),
    { w, x, y, floor, ks, top } = layout;
  const left = x(hover),
    fields = ks.includes('rate') ? ks : [...ks, 'rate'];
  tip.innerHTML =
    '<strong>' +
    labelDate(r.i) +
    (r.i === TODAY ? '　截至 ' + siteTime() : '') +
    '</strong>' +
    fields
      .map(
        (k) =>
          '<div>' +
          dot(k === 'rate' ? '#96a4c5' : colors[k]) +
          names[k] +
          '<b>' +
          (k === 'rate' ? pct(rate(r), 2) : fmt(r[k])) +
          '</b></div>',
      )
      .join('');
  tip.style.left = Math.max(0, Math.min(w - 177, left + (left > w / 2 ? -191 : 14))) + 'px';
  tip.style.top = '12px';
  line.style.cssText = 'left:' + left + 'px;top:' + top + 'px;height:' + (floor - top) + 'px';
  line.innerHTML = ks
    .filter((k) => metric(r, k) != null)
    .map((k) => '<i data-css="top:' + (y(metric(r, k)) - top - 5) + 'px;--tone:' + colors[k] + '"></i>')
    .join('');
  tip.hidden = line.hidden = false;
}
function matchPoint(e) {
  let { left, right } = layout;
  return Math.round(((e.clientX - $('plot').getBoundingClientRect().left - left) / (right - left)) * (periods() - 1));
}
