'use strict';

let pageController = null,
  sitePeriod = null;
const unavailable = (msg) => `<div class="dataMissing">${sanitize(msg)}${smallAction('refresh', '重新读取')}</div>`;

function stopPage() {
  extensionStats.stop();
  clearTimeout(hostTimer);
  clearTimeout(queryTimer);
  healthRequest++;
  pageController?.abort();
  profileController?.abort();
  presenceReady = false;
  stopPresence();
  resetCharts();
  document.body.classList.remove('fetching');
  $('business').inert = false;
  // 退出或权限失效会中断读取，请求的 finally 不再负责清理旧页面。
  $('business').setAttribute('aria-busy', 'false');
}
function resetConsole() {
  pageType = '';
  resetFilters();
  resetGrowth();
  extensionStats.reset();
  latestPresence = report = usageReport = webReport = siteReport = sitePeriod = null;
  hostReport = diagnosticReport = pageData = profileAccount = null;
  bills = [];
  customers = [];
  coupons = [];
  limits = [];
  rows = [];
  siteDays = [];
  total = previous = layout = null;
  setWriting(false);
  for (const id of [
    'metrics',
    'dayData',
    'sourceData',
    'deviceData',
    'actData',
    'legend',
    'chart',
    'split',
    'ringBox',
    'siteFooter',
    'tooltip',
    'pager',
  ])
    $(id).replaceChildren();
}
function routeTarget() {
  const name = location.hash.slice(1);
  if (Object.hasOwn(pages, name)) return name;
  if (['summary', 'breakdown', 'events', 'daily'].includes(name)) return 'site';
  return name === 'diagnostics' ? 'gateway' : 'overview';
}
function route(snapshot) {
  if (!session.active || writing) return;
  const type = routeTarget();
  if (type === pageType && type === 'site' && siteReport) {
    scrollToSection();
    return;
  }
  show(type, snapshot);
}
function goto(type) {
  if (writing || !session.active) return;
  const hash = '#' + (type === 'site' ? 'summary' : type);
  if (location.hash !== hash) history.pushState(null, '', hash);
  show(type);
}
function scrollToSection() {
  const section = location.hash.slice(1);
  if (pageType === 'site' && ['breakdown', 'events', 'daily'].includes(section)) $(section).scrollIntoView();
  else window.scrollTo(0, 0);
}
async function show(type, snapshot) {
  if (!session.active || writing) return;
  setNav(false);
  $('dialog').close();
  $('customer').close();
  $('toast').hidden = true;
  if (pageType !== type) {
    pageData = profileAccount = null;
    customers = [];
    bills = [];
    coupons = [];
    if (pageType === 'codes') ledger.batch = [];
  }
  pageType = type;
  for (const id of Object.keys(pages)) {
    const button = $(id + 'Link') || $(id);
    button.classList.toggle('active', id === type);
    if (id === type) button.setAttribute('aria-current', 'page');
    else button.removeAttribute('aria-current');
  }
  $('subnav').hidden = type !== 'site';
  $('site').setAttribute('aria-expanded', String(type === 'site'));
  document.title = pages[type] + ' · Fast Translation 运营控制台';
  document.body.classList.add('biz');
  $('business').hidden = false;
  $('business').innerHTML = '<div class="waitingView" role="status"><i class="busyDot"></i>正在读取' + pages[type] + '…</div>';
  window.scrollTo(0, 0);
  if (await reload(true, false, snapshot)) scrollToSection();
}
function paint() {
  resetCharts();
  const siteMode = pageType === 'site';
  document.body.classList.toggle('biz', !siteMode);
  $('business').hidden = siteMode;
  if (siteMode) {
    $('business').replaceChildren();
    draw();
    trackNav();
    return;
  }
  const renderer = {
    overview: renderOverview,
    extension: extensionStats.render,
    conversion: renderConversion,
    retention: renderRetention,
    orders: renderOrders,
    accounts: renderAccounts,
    codes: renderCodes,
    gateway: renderHealth,
  };
  renderer[pageType]();
}
function describeError(error) {
  document.body.classList.add('biz');
  $('business').hidden = false;
  $('business').innerHTML =
    extHeader(pageType, '') +
    `<div class="waitingView" role="alert">
    <strong>未能加载${pages[pageType]}</strong><small>${sanitize(message(error))}</small>
    ${smallAction('refresh', '重新读取', '', 'primary')}</div>`;
}
async function fetchPage(type, signal, snapshot, force) {
  if (type === 'extension') return extensionStats.load(signal);
  if (type === 'overview') return loadOverview(signal, snapshot, force);
  if (type === 'gateway') return loadHealth(signal, force);
  if (type === 'conversion' || type === 'retention') return loadGrowth(signal);
  if (type !== 'site') return loadList(type, signal);
  const period =
    sitePeriod || (siteReport ? (state.preset ? { preset: state.preset } : { from: iso(state.start), to: iso(state.end) }) : null);
  const data = await api('/site-stats?all=true', { signal });
  if (signal.aborted) throw aborted();
  setClock(data.asOfUnix);
  loadSite(data, period);
  sitePeriod = null;
}
async function reload(force = true, keepSearch = false, snapshot = null) {
  if (!session.active || writing) return false;
  stopPage();
  pageController = new AbortController();
  const { signal } = pageController,
    type = pageType;
  const box = $('business');
  box.inert = !keepSearch;
  box.setAttribute('aria-busy', 'true');
  if (!keepSearch) document.body.classList.add('fetching');
  try {
    await fetchPage(type, signal, snapshot, force);
    if (signal.aborted || !session.active) return false;
    const focus = keepSearch && document.activeElement?.type === 'search' ? document.activeElement : null;
    const selection = focus && [focus.id, focus.selectionStart, focus.selectionEnd];
    paint();
    if (selection) {
      const input = $(selection[0]);
      input?.focus({ preventScroll: true });
      input?.setSelectionRange(selection[1], selection[2]);
    }
    return true;
  } catch (error) {
    if (!signal.aborted && session.active && error.name !== 'AbortError') describeError(error);
    return false;
  } finally {
    if (!signal.aborted) {
      box.setAttribute('aria-busy', 'false');
      document.body.classList.remove('fetching');
      box.inert = false;
    }
  }
}

const toggleSite = $('site').onclick;
$('site').onclick = () => {
  if (pageType === 'site' && !document.body.classList.contains('biz')) toggleSite();
  else goto('site');
};
$('logout').onclick = () => {
  if (!writing) showLogin();
};
document.addEventListener('click', (e) => {
  if (!session.active || writing) return;
  const button = e.target.closest('button[data-b],button[data-x]');
  if (!button || button.disabled) return;
  const action = button.dataset.x,
    value = button.dataset.value;
  if (button.closest('#side')) {
    if (action) goto(action);
    else businessAction(button);
    return;
  }
  if (action === 'refresh') {
    reload();
    return;
  }
  if ($('business').getAttribute('aria-busy') === 'true') return;
  if (button.dataset.b) {
    businessAction(button);
    return;
  }
  if (pageType === 'overview') overviewAction(action, value);
  if (pageType === 'extension') extensionStats.action(action, value);
  if (pageType === 'conversion' || pageType === 'retention') growthAction(action, value);
  if (pageType === 'codes') codeAction(action, value);
  if (pageType === 'gateway') healthAction(action, value);
});
window.addEventListener('hashchange', () => route());
start();
