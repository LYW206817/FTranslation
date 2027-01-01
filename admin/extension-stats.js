'use strict';

// 登录和扣量来自服务端。自愿上报的功能事件只用来观察功能使用与质量。
const extensionStats = (() => {
  const features = {
    page: '网页翻译', selection: '划词翻译', input: '输入框翻译', video: '视频字幕',
    pdf: 'PDF 翻译', ocr: '图片识别', 'ocr-translation': '图片译文', visual: '画面同步', pair: '平台双轨',
  };
  const providers = { microsoft: '微软翻译', google: '谷歌翻译', ft: 'FT 官方翻译', local: '本机处理', pair: '平台双轨' };
  const groups = { feature: '功能', provider: '服务', version: '版本' };
  const metrics = {
    registrations: '注册账号', logins: '登录次数', activeUsers: '活跃账号', firstUsers: '首次使用',
    events: '上报次数', successes: '成功次数', billedRequests: '扣量请求', billedChars: '扣量字符', quotaRefusals: '额度不足',
  };
  const trends = { users: '账号', results: '功能', charges: '扣量' };
  const periods = { 7: '近 7 天', 30: '近 30 天', 90: '近 90 天' };
  const defaults = () => ({ days: 7, trend: 'users', group: 'feature' });
  let filter = defaults(), data, timer;
  function stop() {
    clearTimeout(timer);
  }
  function reset() {
    stop();
    filter = defaults();
    data = null;
  }
  async function load(signal) {
    const next = await api('/extension-stats?days=' + filter.days, { signal });
    if (signal.aborted) throw aborted();
    if (next.days !== filter.days || !next.totals || next.daily?.length !== filter.days ||
        !next.daily.every(row => /^\d{4}-\d{2}-\d{2}$/.test(row.day)) ||
        !Object.keys(groups).every(key => Array.isArray(next[key + 's']))) {
      throw failure('扩展统计暂时不可用。');
    }
    setClock(next.asOfUnix);
    data = next;
  }
  function schedule() {
    stop();
    timer = setTimeout(() => {
      if (pageType !== 'extension' || !session.active) return;
      // 阅读明细或键盘操作时保留当前焦点和表格位置。
      if (document.hidden || $('dialog').open || $('business').querySelector(':focus-visible') ||
          window.scrollY > 12 || $('extTrend')?.matches(':hover')) return schedule();
      reload();
    }, 60000);
  }
  const label = (key, value) => {
    if (key === 'version') return 'v' + value;
    const map = key === 'feature' ? features : providers;
    return Object.hasOwn(map, value) ? map[value] : '其他';
  };
  const names = ['使用账号', '上报次数', '失败次数', '成功率', '平均耗时'];
  const factor = row => [fmt(row.users), fmt(row.events), fmt(row.events - row.successes), part(row.successes, row.events),
    row.avgDurationMs == null ? '—' : fmt(Math.round(row.avgDurationMs)) + ' ms'];
  function tiles() {
    const t = data.totals;
    return `<div class="statsRow extTiles">
      ${growthCard('扩展在线', data.onlineUsers, '人', '最近 2 分钟有心跳', 1)}
      ${growthCard('活跃账号', t.activeUsers, '人', '其中首次使用 ' + fmt(t.firstUsers) + ' 人', 0)}
      ${growthCard('功能成功率', part(t.successes, t.events), '', '成功 ' + fmt(t.successes) + ' / 上报 ' + fmt(t.events) + ' 次', 2)}
      ${growthCard('FT 扣量', t.billedChars, '字符', fmt(t.billedRequests) + ' 笔已结算请求', 3)}
    </div>`;
  }
  function series() {
    const set = (key, name, color, bars = false) => ({
      name, color, bars, format: fmt, partial: true, data: data.daily.map(row => row[key]),
    });
    if (filter.trend === 'charges') return [set('billedChars', 'FT 扣量字符', tones[0], true)];
    if (filter.trend === 'results') return [set('events', '上报次数', tones[0]), set('successes', '成功次数', tones[1])];
    return [set('activeUsers', '活跃账号', tones[0]), set('firstUsers', '首次使用', tones[1])];
  }
  function activity(sets) {
    const t = data.totals;
    const detail = (icon, name, note, value) =>
      `<div class="extDetail">${ic(icon)}<div><strong>${name}</strong><small>${note}</small></div><b>${fmt(value)}</b></div>`;
    return `<div class="growthSplit">
      ${growthPanel('每日趋势', chartLegend(sets) + canvasFor('extTrend', '扩展每日趋势'),
        pills('extTrend', trends, filter.trend, '趋势指标'), 'growthTrend')}
      ${growthPanel('账号与额度', '<div class="extFigures">' +
        detail('newUser', '新注册', '通过扩展创建的账号', t.registrations) +
        detail('signin', '登录次数', '含注册后自动登录', t.logins) +
        detail('meter', '额度不足', '网关拒绝的请求次数', t.quotaRefusals) + '</div>',
        subtle('服务端记录'), 'extSummary')}
    </div>`;
  }
  function breakdown() {
    const key = filter.group;
    const dimension = data[key + 's'];
    const rows = dimension.map((item, i) => {
      const identity = sanitize(label(key, item[key]));
      const ratio = (100 * item.events) / Math.max(1, dimension[0].events);
      const bar = tinyBar(ratio, tones[i % tones.length]);
      return [`<span class="extDimension">${identity}${bar}</span>`, ...factor(item)];
    });
    const content = rows.length ? growthTable([groups[key], ...names], rows, '功能统计', 'extTable') :
      '<p class="extEmpty">暂无功能上报。用户开启「分享功能使用统计」并使用扩展后，这里会显示结果。</p>';
    return `<section class="panel cohortPanel"><div class="pad">
      ${statCap('功能使用', pills('extGroup', groups, key, '查看分组'))}
      <p class="fixedNote">仅统计自愿分享的使用记录。翻译按请求批次计数，使用账号按组去重。</p>
    </div>${content}</section>`;
  }
  function render() {
    const sets = series();
    const first = dt(millis(data.coverageStartUnix));
    const coverage = day(millis(data.coverageStartUnix)) >= data.daily[0].day
      ? '从 ' + first + ' 开始记录，之前的日期显示为「—」。' : '';
    $('business').innerHTML = extHeader('extension', tool('extInfo', '统计口径', 'help') +
      tool('extExport', '导出报表', 'download', true)) +
      `<div class="growthFilters extFilters">${pills('extDays', periods, filter.days, '统计时间')}
        <span>${data.daily[0].day} 至 ${data.daily.at(-1).day}</span>
        <small>${ic('clock')}北京时间 · 页首空闲时每分钟更新</small>
      </div><div class="growthView extView">
        ${tiles()}${activity(sets)}${breakdown()}
        <p class="growthFootnote">${ic('info')}<span>${coverage} 活跃账号与成功率取自功能上报。FT 扣量取自共享账本，仅包含浏览器扩展的用量。</span></p>
      </div>`;
    chartHost('extTrend', dateMarks(data.daily.map(row => ({ stamp: row.day }))), sets);
    schedule();
  }
  function help() {
    openDialog('扩展统计口径', `<h3>账号活动</h3>
      <p>扩展登录会话在过去 120 秒内有有效心跳，计入在线人数。同一账号只计一次。登录次数包含注册成功后的自动登录，续签不重复计入。</p>
      <h3>功能使用</h3>
      <p>只统计选择分享功能使用数据的账号。活跃账号在所选时段内至少上报过一次成功，首次使用取该账号最早一次成功记录。各组使用账号包括失败尝试，不能直接相加。</p>
      <p>网页、划词、输入框、字幕、PDF 和图片译文按翻译批次记录。本机图片识别按任务、画面同步按开启结果、平台双轨按首次配对记录。成功率为成功次数除以上报次数。耗时包括成功和失败的操作。</p>
      <h3>共享额度</h3>
      <p>仅汇总扩展会话通过 FT 网关结算的等价字符与请求。微软、谷歌直连、平台双轨和本机处理不扣量。额度不足只记录服务端因额度限制拒绝的请求。</p>
      <h3>统计范围</h3>
      <p>按北京自然日统计，从 ${dt(millis(data.coverageStartUnix))} 起记录。当天数据截至上次读取。无记录的历史日期显示「—」。关闭分享、网络中断或注销账号都可能影响功能指标。</p>` + closeModal());
  }
  function download() {
    const values = row => Object.keys(metrics).map(key => row[key]);
    const lines = [
      ['开始采集', dt(millis(data.coverageStartUnix))], ['当前在线', data.onlineUsers],
      ['日期', ...Object.values(metrics)], ['区间汇总', ...values(data.totals)],
      ...data.daily.map(row => [row.day, ...values(row)]),
    ];
    for (const [key, name] of Object.entries(groups)) {
      lines.push([], [name, ...names]);
      for (const row of data[key + 's']) lines.push([label(key, row[key]), row.users, row.events,
        row.events - row.successes, part(row.successes, row.events), Math.round(row.avgDurationMs) + ' ms']);
    }
    saveCSV('浏览器扩展_' + filter.days + '天', lines);
  }
  function action(name, value) {
    if (name === 'extInfo') return help();
    if (name === 'extExport') return download();
    if (name === 'extDays' && Object.hasOwn(periods, value)) {
      filter.days = Number(value);
      return reload();
    }
    if (name === 'extTrend' && Object.hasOwn(trends, value)) filter.trend = value;
    else if (name === 'extGroup' && Object.hasOwn(groups, value)) filter.group = value;
    else return;
    paint();
    document.querySelector(`[data-x="${name}"][aria-pressed=true]`)?.focus({ preventScroll: true });
  }
  return { stop, reset, load, render, action };
})();
