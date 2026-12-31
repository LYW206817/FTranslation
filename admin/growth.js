'use strict';

const growthFilter = { days: 30, from: '', to: '', trend: 'new', page: 0 };
let growthData = null;
const distributionNames = {
  new: '首次安装',
  upgrade: '老用户升级',
  repair: '同版本覆盖',
  reinstall: '卸载后重装',
  unknown: '类型未确认',
};
const launchNames = { setup: '安装后启动', manual: '手动打开', auto: '开机启动', update: '升级后重启' };
const growthColors = ['#2d61ee', '#009e8a', '#8365d4', '#e39436', '#64738a'];
const growthPageSize = 10;

function resetGrowth() {
  growthData = null;
  Object.assign(growthFilter, { days: 30, from: '', to: '', trend: 'new', page: 0 });
}
async function loadGrowth(signal) {
  const { days, from, to } = growthFilter;
  const query = days ? 'days=' + days : new URLSearchParams({ from, to }).toString();
  const data = await api('/growth?' + query, { signal });
  if (signal.aborted) throw aborted();
  if (!data.days?.length || !data.activity || !Array.isArray(data.distribution)) throw failure('用户统计尚不可用。');
  setClock(data.asOfUnix);
  growthData = data;
  Object.assign(growthFilter, { from: data.from, to: data.to, page: 0 });
}
function growthHeader() {
  const { from, to } = growthData;
  const dates = from === to ? from : from + ' 至 ' + to;
  const other = pageType === 'conversion' ? 'retention' : 'conversion';
  return (
    extHeader(pageType, tool('growthHelp', '统计口径', 'help') + tool('growthExport', '导出报表', 'download', true)) +
    `<div class="growthFilters">
      ${pills('growthDays', { 1: '今天', 7: '7 天', 30: '30 天', 90: '90 天' }, growthFilter.days, '统计时间')}
      ${smallAction('growthDate', ic('date') + '<span>' + dates + '</span>' + ic('down'), '', 'rangeChoice')}
      ${jump('growthJump', '查看' + pages[other], other)}
    </div>`
  );
}
function growthCard(title, value, unit, note, tone) {
  return `<div class="statBox tone${tone}">
    <span class="metricTop"><i class="growthMark"></i>${title}</span>
    <div class="amount"><b>${fmt(value)}</b><small>${unit}</small></div>
    <div class="fixedNote">${note}</div></div>`;
}
function growthTable(columns, rows, name, css = '') {
  return `<div class="cohortScroll" role="region" tabindex="0" aria-label="${name}">
    <table class="cohortTable ${css}"><thead><tr>${columns.map((c) => '<th scope="col">' + c + '</th>').join('')}</tr></thead>
    <tbody>${rows
      .map(
        (row) =>
          '<tr><th scope="row">' +
          row[0] +
          '</th>' +
          row
            .slice(1)
            .map((v) => '<td>' + v + '</td>')
            .join('') +
          '</tr>'
      )
      .join('')}</tbody></table></div>`;
}
function growthDaily(title, description, fields, records, css) {
  const count = records.length,
    n = Math.ceil(count / growthPageSize);
  const i = Math.max(0, Math.min(growthFilter.page, n - 1));
  const chunk = [...records].reverse().slice(i * growthPageSize, (i + 1) * growthPageSize);
  return `<section class="panel cohortPanel" id="growthDaily"><div class="pad">${statCap(title, '<small class="fixedNote">共 ' + count + ' 天</small>')}
    <div class="fixedNote">${description}</div></div>${growthTable(fields, chunk, title, css)}
    <div class="cohortPager"><button class="outline" data-x="growthPage" data-value="-1" ${i === 0 ? 'disabled' : ''}>上一页</button>
    <span>${i + 1} / ${n}</span><button class="outline" data-x="growthPage" data-value="1" ${i + 1 >= n ? 'disabled' : ''}>下一页</button></div></section>`;
}
function growthPanel(title, body, extra = '', css = '') {
  return `<section class="panel pad cohortPanel ${css}">${statCap(title, extra)}${body}</section>`;
}
function plotGrowth(sets) {
  const marks = growthData.days.map((d) => ({ short: d.day.slice(5).replace('-', '/'), long: d.day }));
  chartHost(
    'cohortPlot',
    marks,
    sets.map((s) => ({ ...s, partial: growthData.to === growthData.today, format: fmt }))
  );
}
function growthHelp() {
  const conversion = pageType === 'conversion';
  const body = conversion
    ? [
        ['官网访问与下载', '单日以匿名浏览器去重，多日累计每日人次。原始安装包点击包括未取得下载编号的请求。'],
        [
          '下载完成估算',
          '按点击日期归属。合并同一下载编号的续传和重叠分段，覆盖完整安装包才算一次。同一浏览器一天多次完成只算一人，多日累计人次。无法确认文件是否已保存。未收到对应传输日志时显示“—”。',
        ],
        [
          '安装与首次打开',
          '只计入开启统计的安装。安装向导进入准备阶段时计一次，首次打开以登录窗口或主界面显示为准。官网、安装及账号互不关联，不能直接相除。',
        ],
        [
          '安装转化',
          '按向导记录日观察 24 小时内成功安装，按安装日观察 7 天内首次打开。仅纳入观察期完整的日期。上报可延迟 7 天，近期数字可能更新。',
        ],
        [
          '老用户升级',
          '应用内更新和已登记旧版本的升级归在一起。升级包校验只计应用内通过大小与 SHA-256 校验的包。覆盖、重装、未确认类型分列。',
        ],
        [
          '注册与实收',
          '按注册日统计 24 小时内产生网关用量、168 小时内有实收的账号。排除测试单，收款未覆盖或存在未分类确认的日期不参与首付率。',
        ],
      ]
    : [
        [
          '活跃账号',
          '按实际网关记账账号去重。仅登录、客户端驻留和未产生网关用量的使用不计入。日、周、月分别取区间末日及截至末日的 7 或 30 个北京自然日。',
        ],
        [
          '首用与回访',
          '首用日取账号最早的网关记账日期。同一账号多台设备或多次使用只算一次。次日、第 7 天、第 30 天分别判断对应自然日有无记账。',
        ],
        [
          '留存率',
          '先按首用日选人，再统计回访。回访日可以晚于所选日期。整天结束后才参与计算，未到期的日期不进入分母。汇总按总回访人数除以已观察账号总数。',
        ],
        ['数据边界', '排除网关专用探测账号，以仍保留的用量记录为准。注销或清理历史记录可能改变结果。'],
      ];
  openDialog(
    pages[pageType] + '统计口径',
    body.map(([title, text]) => '<h3>' + title + '</h3><p>' + text + '</p>').join('') + closeModal()
  );
}
function growthAction(action, value) {
  switch (action) {
    case 'growthDays':
      growthFilter.days = Number(value);
      reload();
      break;
    case 'growthEarlier':
      growthFilter.days = 90;
      reload();
      break;
    case 'growthDate':
      pickPeriod(growthFilter, () => {
        growthFilter.days = 0;
      });
      break;
    case 'growthJump':
      goto(value);
      break;
    case 'growthHelp':
      growthHelp();
      break;
    case 'growthStages':
      if (pageType === 'conversion') stageDetails();
      break;
    case 'growthExport':
      if (pageType === 'conversion') exportConversion();
      else exportRetention();
      break;
    case 'growthTrend':
      growthFilter.trend = value;
      paint();
      break;
    case 'growthPage': {
      const top = $('growthDaily').getBoundingClientRect().top;
      growthFilter.page += Number(value);
      paint();
      const anchor = $('growthDaily');
      window.scrollBy(0, anchor.getBoundingClientRect().top - top);
      anchor.querySelector('.cohortScroll').focus({ preventScroll: true });
      break;
    }
  }
}
