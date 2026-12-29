'use strict';
const tableNames = {
  users: '用户账号',
  devices: '登录设备',
  notes: '单词与笔记',
  orders: '订阅订单',
  usage_events: '用量流水',
  usage_daily: '设备日用量',
  usage_monthly: '账号月用量',
  gateway_dispatches: '网关结算',
  gateway_daily_costs: '每日成本',
  quota_reservations: '额度预留',
  refresh_tokens: '登录会话',
  email_verifications: '邮箱验证',
  redeem_codes: '激活码',
  site_visitors: '当日访客去重',
  site_daily: '官网日统计',
  order_receipt_daily: '每日收款',
  order_receipt_coverage: '收款覆盖期',
  order_payment_identity: '支付标识',
  order_payment_references: '支付凭证摘要',
};
function bytes(n) {
  if (!Number.isFinite(n)) return '—';
  const scale = n === 0 ? 0 : Math.max(0, Math.min(4, Math.floor(Math.log(Math.abs(n)) / Math.log(1024))));
  return Number((n / 1024 ** scale).toFixed(2)) + ' ' + ['B', 'KiB', 'MiB', 'GiB', 'TiB'][scale];
}
const growthText = (n) => (n > 0 ? '+' + bytes(n) : bytes(n));
const overdue = (h) =>
  h?.backupOverdue == null ? mark('暂无摘要', 'gray') : h.backupOverdue ? mark('超过 36 小时', 'orange') : mark('备份成功');
function dbActivity(w) {
  const rolling = w ? `近 ${w.windowSeconds} 秒` : '暂无采样';
  const writes = [
    ['每秒写入', w ? w.writesPerSecond.toFixed(2) + ' 次' : '—', w ? `${rolling}成功 ${fmt(w.writeCount)} 次` : rolling],
    ['写入延迟 P95', w?.p95Milliseconds != null ? w.p95Milliseconds.toFixed(2) + ' ms' : '—', w ? `${w.samples} 条样本` : rolling],
    ['锁等待', fmt(w?.lockWaits), '服务启动以来'],
    ['写入失败', fmt(w?.failures), w ? '含锁失败 ' + fmt(w.lockFailures) + ' 次' : '服务启动以来'],
  ];
  return `<section class="panel pad">${statCap('写入与锁等待', subtle('仅当前服务进程'))}
    <div class="even four">${writes.map((r) => pair(...r)).join('')}</div></section>`;
}
function dbTables(tables) {
  if (!tables?.length) return '<div class="plotMissing">暂无表空间摘要</div>';
  const total = sumItems(tables, 'bytes');
  return [...tables]
    .sort((a, b) => b.bytes - a.bytes)
    .map((r) => {
      const label = Object.hasOwn(tableNames, r.name) ? tableNames[r.name] : sanitize(r.name);
      return `<div class="hbar"><span title="${sanitize(r.name)}">${label}</span>
      ${tinyBar(total ? (r.bytes / total) * 100 : 0)}<em>${part(r.bytes, total)}</em><b>${bytes(r.bytes)}</b></div>`;
    })
    .join('');
}
function backupTable(rows) {
  if (!rows.length) return '<div class="plotMissing">暂无本地备份摘要</div>';
  return `<div class="spaceFrame"><table><thead><tr><th>日期</th><th>快照大小</th><th>日增长</th></tr></thead>
    <tbody>${[...rows]
      .reverse()
      .map((r) => `<tr><td>${r.day}</td><td>${bytes(r.bytes)}</td><td>${growthText(r.growthBytes)}</td></tr>`)
      .join('')}</tbody></table></div>`;
}
function dbPanel() {
  const db = diagnosticReport?.database;
  if (!db) return unavailable('数据库快照暂不可用');
  const h = db.health,
    rows = h?.backups || [],
    last = rows.at(-1),
    space = health.dbView === 'space';
  const free = h?.freeBytes,
    cap = h?.capacityBytes;
  const stats = [
    ['disk', '数据库占用', bytes(db.sizeBytes + db.walBytes), '含主库和 WAL', 0],
    ['export', 'WAL 日志', bytes(db.walBytes), '主库 ' + bytes(db.sizeBytes), 2],
    [
      'meter',
      '磁盘可用',
      bytes(free),
      free != null && cap ? '共 ' + bytes(cap) + '，已用 ' + part(cap - free, cap) : '暂无容量摘要',
      free != null && cap && free / cap <= 0.15 ? 3 : 1,
    ],
    ['bars', '最近日增长', growthText(last?.growthBytes), last?.growthBytes != null ? '截至 ' + last.day : '缺少相邻备份', 0],
  ];
  const summary = `<section class="panel pad dbSpan"><div class="panelHead"><h2>本地备份</h2>${overdue(h)}</div>
    ${kv('最近成功时间', dt(millis(last?.unix)))}${kv('快照大小', bytes(last?.bytes))}
    ${last ? canvasFor('backupPlot', '备份大小趋势') : '<div class="plotMissing">等待备份摘要</div>'}
    <div class="segmentFoot">本地摘要仅说明备份生成情况，异地存储和恢复结果需另行核对。</div></section>`;
  return `<div class="statsRow diagnostics">${stats.map((r) => stat(...r)).join('')}</div>${dbActivity(h?.writes)}
    <div class="splitOverview databaseSplit"><section class="panel pad">
    ${statCap('空间分析', pills('dbTab', { space: '表占用', backup: '备份历史' }, health.dbView, '数据库明细'))}
    <p class="fixedNote">${space ? '取自备份副本，包含索引，不含空闲页和 WAL。' : '相邻两日按未压缩快照计算增长，按北京时间显示。'}</p>
    <div class="dbTables">${space ? dbTables(h?.tables) : backupTable(rows)}</div></section>${summary}</div>`;
}
function backupChart() {
  const days = diagnosticReport?.database?.health?.backups;
  if (!days?.length) return;
  chartHost(
    'backupPlot',
    dateMarks(days.map((r) => ({ stamp: r.day }))),
    [
      {
        name: '快照',
        data: days.map((d) => d.bytes / 1024 / 1024),
        bars: true,
        color: '#5482f5',
        format: (n) => bytes(n * 1024 * 1024),
      },
    ],
    0,
    ' MiB',
  );
}
