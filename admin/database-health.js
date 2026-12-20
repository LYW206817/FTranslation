'use strict';

const databaseHealth = (() => {
  const labels = {
    users: '用户账号', devices: '登录设备', notes: '单词与笔记', orders: '订阅订单',
    usage_events: '用量流水', usage_daily: '设备日用量', usage_monthly: '账号月用量',
    gateway_dispatches: '网关结算', gateway_daily_costs: '每日成本', quota_reservations: '额度预留',
    refresh_tokens: '登录会话', email_verifications: '邮箱验证', redeem_codes: '激活码',
    site_visitors: '当日访客去重', site_daily: '官网日统计', order_receipt_daily: '每日收款',
    order_receipt_coverage: '收款覆盖期', order_payment_identity: '支付标识', order_payment_references: '支付凭证摘要',
  };
  const count = value => Number.isFinite(value) ? formatNumber(value) : '—';

  function size(bytes) {
    if (!Number.isFinite(bytes)) return '—';
    if (Math.abs(bytes) < 1024) return bytes + ' B';
    const unit = Math.min(4, Math.floor(Math.log2(Math.abs(bytes)) / 10));
    return (bytes / 1024 ** unit).toFixed(unit === 1 ? 1 : 2) + ' ' + ['B', 'KiB', 'MiB', 'GiB', 'TiB'][unit];
  }

  function delta(value) {
    return (value > 0 ? '+' : '') + size(value);
  }

  function stat(name, value, note) {
    const item = create('div', 'db-stat');
    item.append(create('span', '', name), create('strong', '', value), create('small', 'muted', note));
    return item;
  }

  function reset() {
    setHidden($('db-health'), true);
    for (const id of ['notice', 'summary', 'activity', 'asof', 'table-note', 'tables', 'backup', 'history-note', 'history']) {
      $('db-' + id).replaceChildren();
    }
  }

  function render(database) {
    const info = database?.health;
    const history = info?.backups || [];
    const last = history.at(-1);
    const main = database?.sizeBytes;
    const wal = database?.walBytes;
    const total = Number.isFinite(main) && main > 0 && Number.isFinite(wal) ? main + wal : null;
    const free = info?.freeBytes;
    const capacity = info?.capacityBytes;
    const used = capacity > 0 && Number.isFinite(free) ? (1 - free / capacity) * 100 : null;
    const warnings = [];
    if (!info) warnings.push('当前服务端未提供扩展指标');
    if (info?.backupOverdue) warnings.push('本地备份已超过 36 小时');
    if (used >= 85) warnings.push('数据库所在磁盘已用 ≥ 85%');
    $('db-notice').textContent = warnings.join(' · ') || '容量实时读取 · 表空间按备份快照统计';
    $('db-notice').classList.toggle('db-alert', warnings.length > 0);
    $('db-summary').replaceChildren(
      stat('数据库占用', size(total), '主库 ' + size(main) + ' + WAL'),
      stat('WAL 日志', size(wal), '已计入数据库占用'),
      stat('所在磁盘可用', size(free), used == null ? '容量不可用' : '共 ' + size(capacity) + ' · 已用 ' + used.toFixed(1) + '%'),
      stat('最近日增长', delta(last?.growthBytes), last?.growthBytes == null ? '需要相邻两日备份' : last.day + ' 较前一日'),
    );
    renderActivity(info?.writes);
    renderBackups(history, last, info?.backupOverdue);
    renderTables(info?.tables, last);
    setHidden($('db-health'), false);
  }

  function renderActivity(writes) {
    const rate = writes?.writesPerSecond;
    const latency = writes?.p95Milliseconds;
    const range = writes ? '近 ' + writes.windowSeconds + ' 秒' : '未采集';
    const since = '服务启动至今';
    $('db-activity').replaceChildren(
      stat('每秒写入', Number.isFinite(rate) ? rate.toFixed(2) + ' 次' : '—',
        writes ? range + ' · 成功 ' + count(writes.writeCount) + ' 次' : range),
      stat('写入延迟 P95', !Number.isFinite(latency) ? '—' : latency < 0.01 ? '< 0.01 ms' : latency.toFixed(2) + ' ms',
        writes?.samples ? range + ' · ' + count(writes.samples) + ' 个样本' : '暂无成功写入样本'),
      stat('锁等待', count(writes?.lockWaits), since + ' · 按命令计'),
      stat('SQL 执行失败', count(writes?.failures), since + ' · 其中锁失败 ' + count(writes?.lockFailures)),
    );
  }

  function renderTables(tables, last) {
    $('db-asof').textContent = last?.day || '';
    $('db-table-note').textContent = tables?.length
      ? '共 ' + tables.length + ' 张表，含索引，不含空闲页和 WAL。滚动查看更多。'
      : last ? '本次备份未取得表空间数据。' : '首次备份后显示各表占用。';
    const rows = $('db-tables');
    setHidden(rows.closest('.db-scroll'), !tables?.length);
    if (!tables?.length) return;
    const total = tables.reduce((sum, table) => sum + table.bytes, 0);
    rows.replaceChildren(...tables.map(({ name, bytes }) => {
      const tr = create('tr');
      const cell = create('td');
      const label = labels[name];
      cell.append(create('span', '', label || name));
      if (label) cell.append(create('small', 'muted', name));
      const bar = create('progress');
      bar.max = total;
      bar.value = bytes;
      bar.setAttribute('aria-label', name + ' 占比');
      const ratio = create('td', '', total ? (bytes * 100 / total).toFixed(1) + '%' : '—');
      ratio.append(bar);
      tr.append(cell, ratio, create('td', '', size(bytes)));
      return tr;
    }));
  }

  function renderBackups(history, last, overdue) {
    const stamp = last ? beijingTime(last.unix) : '暂无备份摘要';
    $('db-backup').replaceChildren(create('span', '', '最近成功备份'), create('strong', '', stamp));
    $('db-backup').classList.toggle('db-alert', !!overdue);
    $('db-history-note').textContent = last
      ? '比较相邻两天的未压缩快照。最多显示 14 天，缺少前一天时不计算增长。'
      : '等待备份任务生成摘要。没有摘要不代表没有备份。';
    const rows = $('db-history');
    setHidden(rows.closest('.db-scroll'), !last);
    rows.replaceChildren(...history.slice().reverse().map(({ day, bytes, growthBytes }) => {
      const tr = create('tr');
      tr.append(create('td', '', day), create('td', '', size(bytes)), create('td', '', delta(growthBytes)));
      return tr;
    }));
  }

  return { reset, render };
})();
