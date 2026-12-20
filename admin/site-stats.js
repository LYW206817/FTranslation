'use strict';

const siteStats = (() => {
  const sources = {
    direct: '直接或未知', baidu: '百度', bing: '必应', google: 'Google', sogou: '搜狗',
    github: 'GitHub', bilibili: '哔哩哔哩', wechat: '微信', zhihu: '知乎', douyin: '抖音',
    xiaohongshu: '小红书', weibo: '微博', qq: 'QQ', other: '其他外站',
  };
  const devices = { windows: 'Windows', android: 'Android', ios: 'iOS / iPadOS', mac: 'macOS', linux: 'Linux', other: '其他系统' };
  const actions = { intents: '前往下载区', downloads: '点击安装包', speech: '看实时同传', full: '展开全文', copy: '复制链接按钮' };
  const number = value => value == null ? '—' : formatNumber(value);
  const percent = totals => totals?.visitors ? (totals.downloaders * 100 / totals.visitors).toFixed(1) + '%' : '—';
  let span = 7;
  let controller;
  let days = [];

  function stop() {
    controller?.abort();
  }

  function reset() {
    stop();
    days = [];
    span = 7;
    setHidden($('site-data'), true);
    for (const id of ['today', 'rows', 'day', 'chart', 'actions', 'sources', 'devices', 'status', 'coverage']) {
      $('site-' + id).replaceChildren();
    }
  }

  function bind() {
    for (const button of $('site-range').children) {
      button.addEventListener('click', () => {
        span = Number(button.dataset.siteDays);
        load();
      });
    }
    $('site-day').addEventListener('change', renderBreakdown);
    if ('ResizeObserver' in window) {
      new ResizeObserver(() => {
        if (days.length && $('site-chart').clientWidth) renderChart();
      }).observe($('site-chart'));
    }
  }

  async function load() {
    // 切换日期或退出后，旧请求不能覆盖更新的结果，也不能把下一次登录踢回登录页。
    stop();
    controller = new AbortController();
    const { signal } = controller;
    for (const button of $('site-range').children) {
      const active = Number(button.dataset.siteDays) === span;
      button.classList.toggle('active', active);
      button.setAttribute('aria-pressed', active);
    }
    const status = $('site-status');
    status.textContent = '正在读取官网统计…';
    setHidden($('site-data'), true);
    try {
      const report = await api('/api/v1/admin/site-stats?days=' + span, { signal });
      if (signal.aborted) return;
      if (report.days.length !== span || !Number.isInteger(report.asOfUnix)) throw new Error('site_data_invalid');
      days = report.days;
      const hasData = report.firstEventUnix != null;
      if (!hasData && report.firstEventUnix !== null) throw new Error('site_data_invalid');
      status.textContent = '北京时间 · 更新于 ' + beijingTime(report.asOfUnix);
      $('site-coverage').textContent = hasData
        ? '自 ' + beijingTime(report.firstEventUnix) + ' 开始记录。首日和今天仅含已记录时段，— 表示尚未采集。'
        : '尚未收到官网访问数据。开始采集之前的日期无法回填。';
      renderToday();
      renderTable();
      const select = $('site-day');
      // 刷新跨过北京零点时，“今天”随新日期走，手选的历史日保持不变。
      const previous = select.selectedIndex === 0 ? '' : select.value;
      const dates = days.filter(d => d.totals).reverse();
      select.replaceChildren(...dates.map(({ day }, i) => new Option(i ? day : '今天 · ' + day, day)),
        new Option('近 ' + span + ' 天 · 按日累加', 'all'));
      if (previous === 'all' || dates.some(d => d.day === previous)) select.value = previous;
      select.disabled = !dates.length;
      renderBreakdown();
      setHidden($('site-data'), false);
      renderChart();
    } catch {
      if (signal.aborted) return;
      days = [];
      setHidden($('site-data'), true);
      status.textContent = '官网统计暂不可用，请稍后刷新。';
    }
  }

  function renderToday() {
    const today = days.at(-1).totals;
    const yesterday = days.at(-2).totals;
    const fields = [
      ['今日访客', 'visitors'], ['今日浏览', 'views'], ['点击下载人数', 'downloaders'],
      ['安装包点击', 'downloads'], ['下载点击率', 'rate'],
    ];
    $('site-today').replaceChildren(...fields.map(([name, key]) => {
      const stat = create('div', 'stat');
      const value = totals => key === 'rate' ? percent(totals) : number(totals?.[key]);
      stat.append(create('span', '', name), create('strong', '', value(today)), create('small', 'muted', '昨日 ' + value(yesterday)));
      return stat;
    }));
  }

  function renderTable() {
    $('site-rows').replaceChildren(...days.slice().reverse().map(({ day, totals }) => {
      const row = create('tr');
      row.append(labeledCell('日期', '', day), labeledCell('访客 UV', '', number(totals?.visitors)),
        labeledCell('浏览 PV', '', number(totals?.views)), labeledCell('点击下载人数', '', number(totals?.downloaders)),
        labeledCell('安装包点击', '', number(totals?.downloads)), labeledCell('点击率', '', percent(totals)));
      return row;
    }));
  }

  function renderBreakdown() {
    const choice = $('site-day').value;
    const selected = days.filter(d => d.totals && (choice === 'all' || d.day === choice));
    const plural = selected.length > 1;
    for (const [name, labels] of [['sources', sources], ['devices', devices]]) {
      const groups = new Map();
      for (const item of selected.flatMap(d => d[name])) {
        const group = groups.get(item.key) || { key: item.key, visitors: 0, downloaders: 0 };
        group.visitors += item.visitors;
        group.downloaders += item.downloaders;
        groups.set(item.key, group);
      }
      const items = [...groups.values()].sort((a, b) => b.visitors - a.visitors || b.downloaders - a.downloaders);
      const box = $('site-' + name);
      if (!items.length) {
        box.replaceChildren(create('span', 'muted', selected.length ? '没有收到访问' : '尚未采集'));
        continue;
      }
      const header = create('div', 'site-rank muted');
      header.append(create('span', '', '占访客比例'), create('span', '', plural ? '访客人次' : '访客'),
        create('span', '', plural ? '点击人次' : '点下载人数'));
      const sum = items.reduce((total, row) => total + row.visitors, 0);
      box.replaceChildren(header, ...items.map(row => {
        const line = create('div', 'site-rank');
        const group = create('div');
        const progress = create('progress');
        progress.max = sum;
        progress.value = row.visitors;
        progress.setAttribute('aria-label', labels[row.key]);
        group.append(create('span', '', labels[row.key]), create('small', 'muted', (100 * row.visitors / sum).toFixed(1) + '%'), progress);
        line.append(group, create('b', '', number(row.visitors)), create('b', '', number(row.downloaders)));
        return line;
      }));
    }
    $('site-actions').replaceChildren(...Object.entries(actions).map(([key, label]) => {
      const value = selected.length ? selected.reduce((sum, d) => sum + d.totals[key], 0) : null;
      return summary(label, number(value));
    }));
  }

  function renderChart() {
    const box = $('site-chart');
    if (!days.some(d => d.totals)) {
      box.replaceChildren(emptyState('等待首次访问', '收到上报后，这里会显示每天的访客和下载趋势。'));
      return;
    }
    const width = Math.max(260, box.clientWidth);
    const svg = svgNode('svg', { viewBox: '0 0 ' + width + ' 205', role: 'img', 'aria-label': '每日访客与点击下载人数，具体数值见每日明细' });
    const step = Math.max(1, Math.ceil(Math.max(...days.map(d => d.totals?.visitors || 0)) / 4));
    const y = count => 173 - 40 * count / step;
    const slot = (width - 64) / days.length;
    const bar = Math.min(40, slot * 0.55);
    const every = Math.ceil(50 / slot);
    const label = (x, top, anchor, text) => {
      const node = svgNode('text', { x, y: top, 'text-anchor': anchor });
      node.textContent = text;
      svg.append(node);
    };
    for (let i = 0; i <= 4; i++) {
      const top = y(step * i);
      label(34, top + 4, 'end', (step * i).toLocaleString('zh-CN', { notation: 'compact' }));
      svg.append(svgNode('line', { x1: 40, x2: width - 8, y1: top, y2: top }));
    }
    const points = [];
    const targets = svgNode('g', { fill: 'transparent' });
    days.forEach(({ day, totals }, i) => {
      const x = 40 + (i + .5) * slot;
      if ((days.length - i - 1) % every === 0) label(x, 197, 'middle', day.slice(5));
      if (!totals) {
        if (slot >= 18) label(x, 164, 'middle', '—');
        return;
      }
      const top = y(totals.visitors);
      svg.append(svgNode('rect', { x: x - bar / 2, y: top, width: bar, height: 173 - top, rx: Math.min(5, bar / 3), class: 'site-bar' }));
      points.push(x + ',' + y(totals.downloaders));
      if (slot >= 8 || points.length === 1) svg.append(svgNode('circle', { cx: x, cy: y(totals.downloaders), r: 3.5 }));
      const target = svgNode('rect', { x: x - slot / 2, y: 0, width: slot, height: 180 });
      const title = createSvg('title');
      title.textContent = day + '　访客 ' + totals.visitors + '　点下载 ' + totals.downloaders + ' 人';
      target.append(title);
      targets.append(target);
    });
    svg.append(svgNode('polyline', { points: points.join(' ') }), targets);
    box.replaceChildren(svg);
  }

  return { bind, load, stop, reset };
})();
