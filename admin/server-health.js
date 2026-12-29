'use strict';

const healthViews = { monitor: '运行与资源', security: '安全巡检', db: '数据库健康' };
const health = { view: 'monitor', range: 'hour', metric: 'usage', dbView: 'space', failures: 'gateway' };
let hostReport = null,
  diagnosticReport = null,
  hostTimer,
  healthRequest = 0,
  diagnosticAt = 0;
const clockTime = (unix) => (unix == null ? '—' : dt(millis(unix)).slice(11));
const speed = (n) => (n == null ? '—' : bytes(n) + '/s');
function warnings() {
  const messages = { monitor: [], db: [], security: [] },
    s = hostReport?.current,
    h = diagnosticReport?.database?.health;
  if (hostReport?.security?.alert) messages.security.push('入口巡检触发告警');
  if (h?.backupOverdue) messages.db.push('最近成功备份已超过 36 小时');
  if (h?.freeBytes != null && h.capacityBytes && h.freeBytes / h.capacityBytes <= 0.15) messages.db.push('数据库磁盘空间偏低');
  if (hostReport?.memoryHigh) messages.monitor.push('整机内存使用率连续偏高');
  if (s && s.diskFree / s.diskTotal <= 0.15) messages.monitor.push('根磁盘剩余空间不高于 15%');
  return messages;
}
function healthFrame() {
  const alerts = warnings(),
    h = diagnosticReport?.database?.health;
  const incomplete = {
    monitor: !hostReport?.current || !diagnosticReport,
    security: !hostReport?.security,
    db: !h || !h.writes || !h.backups?.length || !h.tables?.length,
  }[health.view];
  const notes = { normal: '采样正常', warn: '需要关注', missing: '部分数据不可用' };
  const scene = alerts[health.view].length ? 'warn' : incomplete ? 'missing' : 'normal';
  const normal = {
    monitor: '整机资源包含同机其他服务。请求与失败计数从服务启动算起。',
    security: '仅汇总翻译站近 5 分钟的入口请求。',
    db: '容量来自当前实例，表分布取自最近一次本地备份。',
  };
  const info = alerts[health.view].join('，') || (incomplete ? '部分摘要缺失或过期，相关指标显示“—”。' : normal[health.view]);
  const fresh = { monitor: hostReport?.current?.unix, security: hostReport?.security?.unix, db: h?.asOfUnix };
  const controls = subtle(fresh[health.view] ? `采样于 ${clockTime(fresh[health.view])}` : '等待采样');
  const head = extHeader('gateway', tool('monitorHelp', '监控说明', 'help') + tool('healthCSV', '导出快照', 'download', true));
  const nav = `<div class="healthHeader"><div class="queueTabs">${Object.entries(healthViews)
    .map(
      ([key, name]) =>
        `<button data-x="healthTab" data-value="${key}" aria-pressed="${key === health.view}">${name}${alerts[key].length ? '<i></i>' : ''}</button>`,
    )
    .join('')}</div>${controls}</div>`;
  const banner = `<div class="healthInfo ${scene}">${mark(notes[scene], scene === 'missing' ? 'gray' : scene === 'warn' ? 'orange' : 'ok')}<span>${info}</span></div>`;
  return head + nav + banner;
}
function historyData() {
  if (!hostReport?.history?.length) return [];
  const count = { hour: 60, day: 144, week: 168 }[health.range];
  const step = hostReport.intervalSeconds;
  const anchor = Math.floor(hostReport.asOfUnix / step) * step;
  const byTime = new Map(hostReport.history.map((p) => [p.unix, p]));
  return Array.from({ length: count }, (_, i) => {
    const t = anchor - step * (count - 1 - i),
      p = byTime.get(t),
      long = dt(millis(t));
    const short = health.range === 'week' ? long.slice(5, 10).replace('-', '/') : long.slice(-5);
    return {
      short,
      long,
      memory: p?.memory ?? null,
      cpu: p?.cpu ?? null,
      rx: p?.rx == null ? null : p.rx / 1024,
      tx: p?.tx == null ? null : p.tx / 1024,
    };
  });
}
function hostSeries(data) {
  const traffic = health.metric === 'network';
  const item = (k, name, color) => ({ name, color, format: (n) => (traffic ? speed(n * 1024) : pct(n)), data: data.map((v) => v[k]) });
  return traffic
    ? [item('rx', '网络入站', '#3568f0'), item('tx', '网络出站', '#02a18e')]
    : [item('memory', '运行内存', '#3568f0'), item('cpu', 'CPU', '#02a18e')];
}
function uptime(seconds) {
  const days = Math.floor(seconds / 86400),
    hours = Math.floor(seconds / 3600) % 24;
  if (days) return `${days} 天 ${hours} 小时`;
  return hours ? `${hours} 小时 ${Math.floor(seconds / 60) % 60} 分` : `${Math.floor(seconds / 60)} 分 ${seconds % 60} 秒`;
}
function serviceStats() {
  const d = diagnosticReport,
    g = d?.gateway,
    s = d?.speech;
  const failures = (x) => (x ? fmt(x.failures) + ' 次失败' : '快照暂不可用');
  const fields = [
    ['clock', '服务运行时长', d ? uptime(d.uptimeSeconds) : '—', d ? dt(millis(d.startedAtUnix)).slice(5) + ' 启动' : '等待采样', 0],
    ['pulse', '网关请求', fmt(g?.requests), failures(g), 2],
    ['check', '请求成功率', g?.requests ? pct(((g.requests - g.failures) / g.requests) * 100, 2) : '—', '服务启动以来', 1],
    ['speech', '语音请求', fmt(s?.requests), failures(s), 3],
  ];
  return fields.map((r) => stat(...r)).join('');
}
function hostMonitor() {
  const s = hostReport?.current,
    history = historyData(),
    current = health.metric === 'usage',
    sets = hostSeries(history);
  const tabs = pills('hostRange', { hour: '1 小时', day: '24 小时', week: '7 天' }, health.range, '主机趋势时间');
  const used = s ? s.memoryTotal - s.memoryAvailable : null;
  const metrics = current
    ? pair('运行内存', s ? part(used, s.memoryTotal) : '—', s ? bytes(used) + ' / ' + bytes(s.memoryTotal) : '暂无数据') +
      pair('CPU 使用率', pct(s?.cpu), s ? s.cores + ' 核 · 整机平均' : '暂无数据')
    : pair('入站速率', speed(s?.rx), '累计接收 ' + bytes(s?.received)) + pair('出站速率', speed(s?.tx), '累计发送 ' + bytes(s?.sent));
  const monitor = `<section class="panel pad">${statCap('服务器资源', tabs)}<div class="hostSwitch">${pills('hostMetric', { usage: '内存与 CPU', network: '网络流量' }, health.metric, '主机趋势指标')}${chartLegend(sets)}</div>
    <div class="even two hostMetric">${metrics}</div>${!history.length ? '<div class="plotMissing">当前范围暂无趋势采样</div>' : canvasFor('hostPlot', '整机资源趋势')}
    <div class="dataHint">整机采样，含同机其他服务。${{ hour: '每分钟', day: '每 10 分钟', week: '每小时' }[health.range]}汇总一次。${current ? '' : '速率单位为 KiB/s。'}</div></section>`;
  return monitor;
}
function reasonLabel(reason) {
  const labels = {
    rate_limited: '请求限频',
    budget_exhausted: '预算用尽',
    quota_exceeded: '额度不足',
    upstream_timeout: '上游超时',
    upstream_error: '上游错误',
    gateway_busy: '网关繁忙',
    quota_exhausted: '额度用尽',
  };
  return Object.hasOwn(labels, reason) ? labels[reason] : sanitize(reason || '未分类');
}
function failurePanel() {
  const g = diagnosticReport?.[health.failures];
  const counts = Object.entries(g?.byReason || {}).sort((a, b) => b[1] - a[1]);
  const last = g?.lastFailureAtUnix ? dt(millis(g.lastFailureAtUnix)) + '，' + reasonLabel(g.lastFailureReason) : '—';
  const colors = counts.map((_, i) => rankColors[i % 4]);
  const ring = `<div class="planRing">${bands(
    counts.map((pair) => pair[1]),
    colors,
    146,
    20,
  )}
    <div class="center"><b>${fmt(g?.failures)}</b><small>失败请求</small></div></div>`;
  const legend = counts
    .map(
      ([label, n], i) => `<div class="countRow"><span>${dot(colors[i])}${reasonLabel(label)}
    </span><b>${fmt(n)} 次</b><em>${part(n, g.failures)}</em></div>`,
    )
    .join('');
  return `<section class="panel pad failureView">${statCap('失败原因', pills('failureGroup', { gateway: '网关', speech: '语音' }, health.failures, '请求类型'))}
    ${g ? ring + '<div class="legendRows">' + (legend || subtle('服务启动以来暂无失败')) + '</div>' : unavailable('请求快照不可用')}
    <div class="segmentFoot">最近一次失败　${last}</div></section>`;
}
function diagnostics() {
  const s = hostReport?.current;
  const apps = [
    ['翻译服务', s?.translation],
    ['同机考试站', s?.exam],
    ['Caddy', s?.proxy],
  ].sort((a, b) => (b[1] ?? -1) - (a[1] ?? -1));
  const resources = `<section class="panel pad">${statCap('服务内存占用', subtle('RSS，可能包含共享页'))}
    ${apps
      .map(
        ([
          name,
          v,
        ]) => `<div class="hbar"><span>${name}</span>${v == null ? '<span></span>' : tinyBar((v / Math.max(1, apps[0][1])) * 100)}
    <b>${bytes(v)}</b></div>`,
      )
      .join('')}</section>`;
  const disk = `<section class="panel pad">${statCap('主机剩余资源', jump('healthTab', '数据库健康', 'db'))}
    ${kv('可用内存', bytes(s?.memoryAvailable))}
    ${kv('交换空间', s ? (s.swapTotal ? bytes(s.swapTotal - s.swapFree) + ' / ' + bytes(s.swapTotal) : '未启用') : '—')}
    ${kv('根磁盘可用', s ? bytes(s.diskFree) + ' / ' + bytes(s.diskTotal) : '—')}</section>`;
  return `<div class="statsRow diagnostics">${serviceStats()}</div><div class="splitOverview">${hostMonitor()}${failurePanel()}</div>
    <div class="splitOverview">${resources}${disk}</div>`;
}
// 与 ft-web-watch.py 的聚合字段及阈值一致，额外展示解析失败。
function securityMetrics() {
  const s = hostReport?.security;
  return [
    ['请求被拒', s?.rejected, 0, '404、405、413'],
    ['单一来源最多被拒', s?.maxRejected, 30, '同一来源'],
    ['触发限流', s?.limited, 10, 'HTTP 429'],
    ['登录或注册失败', s?.authDenied, 20, '账号入口'],
    ['后台鉴权失败', s?.adminDenied, 5, '管理入口'],
    ['服务端错误', s?.errors, 5, 'HTTP 5xx'],
    ['日志解析失败', s?.malformed, 1, '格式异常'],
  ];
}
function securityPanel() {
  const s = hostReport?.security;
  const values = securityMetrics();
  const items = values
    .map(([label, value, limit, caption]) => {
      const hit = limit > 0 && value >= limit;
      return `<div class="checkItem"><div><b>${label}</b><small>${caption}</small></div><b>${fmt(value)}</b><span>${limit ? '≥ ' + limit + ' 次' : '仅记录'}</span>
      ${!s ? mark('未采集', 'gray') : hit ? mark('触发告警', 'orange') : limit ? mark('未触发', 'ok') : mark('统计项', 'ink')}</div>`;
    })
    .join('');
  const active = values.filter(([, v, n]) => n && v >= n);
  return `<div class="statsRow diagnostics">${stat('globe', '近 5 分钟请求', fmt(s?.total), '仅翻译站入口', 0)}
    ${stat('shield', '触发告警项', s ? active.length : '—', '按巡检阈值计', s?.alert ? 3 : 1)}
    ${stat('clock', '最近巡检', clockTime(s?.unix), '每 2 分钟一次', 2)}
    ${stat('pulse', '日志解析', s ? (s.malformed ? '异常' : '正常') : '—', s ? fmt(s.malformed) + ' 次失败' : '无巡检结果', 0)}</div>
    <div class="splitOverview securityGrid"><section class="panel pad">${statCap('入口巡检明细', subtle('近 5 分钟'))}
    <div class="checkItem checkHead"><span>指标</span><span>次数</span><span>阈值</span><span>结果</span></div>${items}</section>
    <section class="panel pad checkExplain">${statCap('巡检结论', ic('shield'))}<h3>${!s ? '等待有效样本' : s.alert ? '请核对异常时段' : '未触发巡检告警'}</h3>
    <p>${!s ? '摘要已过期或无法读取。请先确认采集恢复，再判断入口状态。' : s.alert ? (active.map((a) => a[0]).join('、') || '巡检项') + '达到阈值。可结合对应时间段的请求量和网关错误进一步排查。' : '最近一次采样中，检查项均未到达告警阈值。'}</p>
    <div class="inspectNote">${ic('info')}<p>正常访问也可能产生 404。这里只显示汇总数据，不展示来源地址，不自动封禁。</p></div>
    ${jump('healthTab', '查看网关运行情况', 'monitor')}</section></div>`;
}
async function loadHealth(signal, force = true) {
  const id = ++healthRequest;
  const updateDiagnostics = force || performance.now() - diagnosticAt > 55000 || !diagnosticReport;
  const [host, diagnostic] = await Promise.all([
    api('/server-health?range=' + health.range, { signal, timeout: 8500 }).catch(() => null),
    updateDiagnostics ? api('/diagnostics', { signal }).catch(() => null) : diagnosticReport,
  ]);
  if (signal.aborted || id !== healthRequest) throw aborted();
  if (updateDiagnostics) diagnosticAt = performance.now();
  hostReport = host;
  diagnosticReport = diagnostic;
  const asOf = host?.asOfUnix ?? diagnostic?.database?.health?.asOfUnix;
  if (asOf) setClock(asOf);
  else clockLabel = '暂无采样时间';
}
function renderHealth() {
  const content = health.view === 'security' ? securityPanel() : health.view === 'db' ? dbPanel() : diagnostics();
  $('business').innerHTML =
    healthFrame() +
    `<div class="healthContent">${content}</div>` +
    stamped('主机摘要约每 10 秒刷新一次，服务与数据库快照约每分钟刷新。');
  if (health.view === 'monitor') {
    const data = historyData(),
      cpu = health.metric === 'usage';
    if (data.length) chartHost('hostPlot', data, hostSeries(data), cpu ? 100 : 0, cpu ? '%' : '');
  }
  if (health.view === 'db') backupChart();
  scheduleHealth();
}
function healthVisible() {
  return session.active && pageType === 'gateway' && !document.hidden && !pageController?.signal.aborted;
}
function scheduleHealth() {
  clearTimeout(hostTimer);
  if (healthVisible()) hostTimer = setTimeout(tickHealth, hostReport ? 10000 : 30000);
}
async function tickHealth() {
  if (!healthVisible()) return;
  if ($('dialog').open) {
    scheduleHealth();
    return;
  }
  try {
    await loadHealth(pageController.signal, false);
    if (!healthVisible()) return;
    const focus = document.activeElement,
      attr = focus?.dataset.x,
      value = focus?.dataset.value;
    const plot = focus?.classList.contains('dataPlot') && focus.id;
    paint();
    if (attr)
      all('[data-x]')
        .find((b) => b.dataset.x === attr && b.dataset.value === value)
        ?.focus({ preventScroll: true });
    if (plot) $(plot)?.focus({ preventScroll: true });
  } catch (error) {
    if (error.name !== 'AbortError') scheduleHealth();
  }
}
document.addEventListener('visibilitychange', () => {
  clearTimeout(hostTimer);
  if (healthVisible()) tickHealth();
});
function healthAction(cmd, value) {
  switch (cmd) {
    case 'healthTab':
      health.view = value;
      paint();
      break;
    case 'hostRange':
      health.range = value;
      reload(false);
      break;
    case 'hostMetric':
      health.metric = value;
      paint();
      break;
    case 'failureGroup':
      health.failures = value;
      paint();
      break;
    case 'dbTab':
      health.dbView = value;
      paint();
      break;
    case 'monitorHelp':
      monitorHelp();
      break;
    case 'healthCSV':
      saveHealth();
      break;
  }
}
function monitorHelp() {
  openDialog(
    '监控说明',
    hint('所有时间均为北京时间。缺少或已过期的摘要会单独标记。折线中断表示对应时段缺少有效采样。') +
      '<h3>运行与资源</h3><p>网关、语音及错误次数从服务启动算起。CPU、内存与主网卡流量按整机采样，含同机其他服务。连续三分钟内存均值均达到 85% 或根磁盘剩余不高于 15% 时提示。</p>' +
      '<h3>安全巡检</h3><p>每两分钟汇总翻译站最近五分钟的入口情况。汇总超过 180 秒或资源快照超过 35 秒未更新，对应项显示暂无数据。</p>' +
      '<h3>数据库</h3><p>主库与 WAL 分开计算。表空间来自备份快照，超过 36 小时没有新备份时提醒。写入 P95 取最近一分钟成功写入的第 95 百分位耗时。</p>' +
      closeModal(),
  );
}
function saveHealth() {
  const section = document.querySelector('.healthContent');
  const info = [
    ['视图', healthViews[health.view]],
    ['指标', '数值', '说明'],
  ];
  const collect = (groups, parts) =>
    section.querySelectorAll(groups).forEach((el) => info.push(parts.map((sel) => el.querySelector(sel)?.innerText || '')));
  collect('.statBox', ['.metricTop', '.amount b', '.amount small']);
  collect('.entry', ['span', 'b', 'small']);
  collect('.kv', ['span', 'div']);
  collect('.countRow', ['span', 'b', 'em']);
  collect('.hbar', ['span', 'b', 'em']);
  if (health.view === 'security')
    info.push(['指标', '次数', '阈值'], ...securityMetrics().map(([k, v, n]) => [k, v ?? '—', n || '仅记录']));
  if (health.view === 'monitor') {
    info.push(
      ['北京时间', '内存百分比', 'CPU 百分比', '入站 KiB/s', '出站 KiB/s'],
      ...historyData().map((d) => [d.long, d.memory, d.cpu, d.rx, d.tx]),
    );
  }
  if (health.view === 'db') {
    const h = diagnosticReport?.database?.health;
    info.push(['本地备份日期', '快照字节数', '增长字节数'], ...(h?.backups || []).map((r) => [r.day, r.bytes, r.growthBytes ?? '—']));
    info.push(['表名', '字节数'], ...(h?.tables || []).map((r) => [r.name, r.bytes]));
  }
  saveCSV(healthViews[health.view], info);
}
