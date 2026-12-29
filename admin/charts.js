'use strict';

function path(points) {
  let result = 'M' + points[0].join(',');
  for (let i = 1; i < points.length; i++) {
    const [x0, y0] = points[i - 1],
      [x, y] = points[i],
      w = (x - x0) / 3;
    const slope = (a, b, c) =>
      (b - a) * (c - b) > 0 ? Math.sign(c - a) * Math.min(Math.abs((c - a) / 2), Math.abs(b - a) * 1.8, Math.abs(c - b) * 1.8) : 0;
    const p = i > 1 ? slope(points[i - 2][1], y0, y) : y - y0;
    const q = i < points.length - 1 ? slope(y0, y, points[i + 1][1]) : y - y0;
    result += 'C' + [x0 + w, y0 + p / 3, x - w, y - q / 3, x, y].join(',');
  }
  return result;
}
let chartHosts = [];
const canvasFor = (key, access) =>
  `<div class="dataPlot" id="${key}" role="group" tabindex="0" aria-label="${access}，左右键查看相邻日期"><div class="plotBody"></div><div class="plotGuide" hidden></div><div class="plotTip" hidden></div></div>`;
function chartHost(id, labels, sets, limit = 0, unit = '') {
  const root = $(id);
  if (!root) return;
  const body = root.querySelector('.plotBody'),
    tip = root.querySelector('.plotTip'),
    guide = root.querySelector('.plotGuide');
  const n = labels.length;
  let cursor = -1,
    geo;
  function reset() {
    cursor = -1;
    tip.hidden = true;
    guide.hidden = true;
  }
  function drawChart() {
    reset();
    const w = root.clientWidth,
      h = root.clientHeight;
    if (w < 25 || h < 25 || !n) return;
    if (!sets.some((s) => s.data.some(Number.isFinite))) {
      geo = null;
      body.innerHTML = '<div class="plotMissing">此时段暂无可用记录</div>';
      return;
    }
    const high = Math.max(1, ...sets.flatMap((s) => s.data));
    const step = limit
      ? limit / 4
      : [0.25, 0.5, 1, 2, 3, 4, 5, 6, 8, 10, 12, 15, 20, 25, 30, 40, 50, 60, 75, 100, 125, 150, 200, 250, 350, 500].find(
          (v) => v * 4 >= high,
        ) || Math.ceil(high / 400) * 100;
    const left = Math.max(36, String(4 * step).length * 7 + unit.length * 12 + 16),
      bot = h - 27,
      top = 14,
      right = w - 22,
      bars = sets.some((s) => s.bars) || n === 1;
    const full = right - left,
      slot = full / Math.max(1, bars ? n : n - 1),
      x = (i) => left + slot * (i + (bars ? 0.5 : 0)),
      y = (v) => bot - (v * (bot - top)) / (4 * step);
    geo = { left, bot, top, right, slot, w, h, x, y, bars };
    let svg = `<svg width="${w}" height="${h}" viewBox="0 0 ${w} ${h}" aria-hidden="true">`;
    for (let i = 0; i < 5; i++) {
      const v = i * step;
      svg += `<text x="${left - 8}" y="${y(v) + 4}" text-anchor="end">${+v.toFixed(2)}${unit}</text><path d="M${left} ${y(v)}H${right}" stroke="#dfe7f2" stroke-dasharray="${i ? '4 4' : '0'}"/>`;
    }
    const count = Math.max(1, Math.min(n, 8, Math.floor(full / 65) + 1));
    for (let i = 0; i < count; i++) {
      const j = Math.round((i * (n - 1)) / Math.max(1, count - 1));
      svg += `<text text-anchor="middle" x="${x(j)}" y="${h - 5}">${labels[j].short}</text>`;
    }
    for (const [sid, s] of sets.entries()) {
      const segment = [];
      // 缺测值必须断开折线，同时保留整个日期轴。
      for (let i = 0; i < n; i++) {
        const v = s.data[i];
        if (!Number.isFinite(v)) continue;
        if (s.bars || n === 1) {
          const width = Math.min(30, (slot * 0.56) / sets.length);
          const cx = x(i) + (sid - (sets.length - 1) / 2) * width,
            cy = y(v);
          svg += `<rect x="${cx - width / 2}" y="${cy}" width="${width}" height="${bot - cy}" rx="${Math.min(4, width * 0.3)}" fill="${s.color}" opacity="${i === n - 1 && s.partial ? '.55' : '.85'}"/>`;
          continue;
        }
        segment.push([x(i), y(v)]);
        if (i === n - 1 || !Number.isFinite(s.data[i + 1])) {
          svg += curveSegment(segment, id + 'shade' + sid + '-' + i, s.color, bot, n, s.partial && i === n - 1);
          segment.length = 0;
        }
      }
    }
    body.innerHTML = svg + '</svg>';
  }
  function detail(i) {
    if (!geo) return;
    cursor = Math.min(n - 1, Math.max(0, i));
    const x = geo.x(cursor);
    guide.hidden = tip.hidden = false;
    guide.style.cssText = `left:${x}px;top:${geo.top}px;height:${geo.bot - geo.top}px`;
    tip.innerHTML =
      `<b>${labels[cursor].long}</b>` +
      sets
        .map(
          (s) =>
            `<div>${dot(s.color)}${s.name}<strong>${Number.isFinite(s.data[cursor]) ? s.format(s.data[cursor]) : '—'}</strong></div>`,
        )
        .join('');
    tip.style.left = Math.max(0, Math.min(x > geo.w / 2 ? x - tip.offsetWidth - 10 : x + 10, geo.w - tip.offsetWidth)) + 'px';
    tip.style.top = '4px';
  }
  const pointer = (e) => {
    if (geo) detail(Math.round((e.clientX - root.getBoundingClientRect().left - geo.left) / geo.slot - (geo.bars ? 0.5 : 0)));
  };
  root.onpointermove = pointer;
  root.onclick = pointer;
  root.onpointerleave = (e) => {
    if (e.pointerType !== 'touch') reset();
  };
  root.onblur = reset;
  root.onkeydown = (e) => {
    if (e.key === 'Escape') reset();
    if (e.key === 'ArrowRight' || e.key === 'ArrowLeft') {
      e.preventDefault();
      const prev = e.key === 'ArrowLeft';
      detail(cursor < 0 ? (prev ? n - 1 : 0) : cursor + (prev ? -1 : 1));
    }
  };
  drawChart();
  const observer = new ResizeObserver(drawChart);
  observer.observe(root);
  chartHosts.push(observer);
}
function resetCharts() {
  chartHosts.forEach((o) => o.disconnect());
  chartHosts = [];
}
const dateMarks = (arr) => arr.map((r) => ({ short: r.stamp.slice(5).replace('-', '/'), long: r.stamp }));
const chartLegend = (sets) => `<div class="dataLegend">${sets.map((s) => `<span>${dot(s.color)}${s.name}</span>`).join('')}</div>`;
function bands(values, colors, size = 150, stroke = 16) {
  const sum = values.reduce((a, b) => a + b, 0);
  let offset = 0;
  const segments = !sum
    ? '<circle cx="90" cy="90" r="77" fill="none" stroke="#edf1f8" stroke-width="16"/>'
    : values
        .map((v, i) => {
          if (!v) return '';
          const percent = (v * 100) / sum;
          const result = `<circle cx="90" cy="90" r="77" transform="rotate(-90 90 90)" pathLength="100" stroke="${colors[i]}" stroke-width="${stroke}" stroke-dasharray="${Math.max(percent - 0.63, percent * 0.8)} 100" stroke-dashoffset="${-offset}" fill="none"/>`;
          offset += percent;
          return result;
        })
        .join('');
  return `<svg aria-hidden="true" viewBox="0 0 180 180" width="${size}" height="${size}">${segments}</svg>`;
}

function curveSegment(pts, grad, color, bot, count, partial) {
  const last = pts.at(-1);
  let svg = '';
  if (pts.length > 1) {
    svg += `<defs><linearGradient id="${grad}" x1="0" y1="0" x2="0" y2="1"><stop offset="0" stop-color="${color}" stop-opacity=".18"/><stop offset="100%" stop-color="${color}" stop-opacity=".008"/></linearGradient></defs>
      <path fill="url(#${grad})" d="${path(pts)}L${last[0]},${bot} L${pts[0][0]},${bot} Z"/>`;
    const curve = (points, extra) =>
      `<path d="${path(points)}" fill="none" stroke="${color}" stroke-width="${count > 65 ? 1.8 : 2.4}" stroke-linecap="round" ${extra}/>`;
    svg += partial ? curve(pts.slice(0, -1), '') + curve(pts.slice(-2), 'stroke-dasharray="4 5"') : curve(pts, '');
  }
  return (
    svg +
    pts
      .map(([cx, cy], i) =>
        count < 17 || i === pts.length - 1
          ? `<circle cx="${cx}" cy="${cy}" r="${count < 17 ? 3.7 : 3.3}" stroke="white" stroke-width="1.5" fill="${color}"/>`
          : '',
      )
      .join('')
  );
}
