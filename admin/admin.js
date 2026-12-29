'use strict';

// 仅向同源管理接口发送凭据。每次登录或退出都会令前一会话的所有回包失效。
let pageType = '';
const TOKEN_KEY = 'ft-admin-token';
const $ = (id) => document.getElementById(id);
const all = (selector) => [...document.querySelectorAll(selector)];
const session = { token: '', id: 0, active: false, controller: new AbortController() };
const errors = {
  admin_forbidden: '管理令牌无效或已失效，请重新登录。',
  range_invalid: '请检查日期范围，概览最多可选 90 个自然日。',
  filter_invalid: '筛选条件无效，请检查后重试。',
  order_not_pending: '订单状态已变，请刷新列表后重新核对。',
  order_plan_mismatch: '账号权益已经变更，无法直接开通此订单。',
  order_missing: '订单已不存在，请刷新列表。',
  account_missing: '账号已不存在，请刷新列表。',
  code_missing: '找不到该激活码。',
  code_used: '激活码已兑换，无法作废。',
  code_already_redeemed: '激活码已兑换，无法作废。',
  code_revoked: '激活码已作废。',
  code_not_open: '该激活码状态已变，请刷新列表。',
  days_invalid: '请检查有效天数。',
  count_invalid: '每次可以生成 1 至 200 个激活码。',
  plan_invalid: '套餐参数无效，请重新选择。',
  receipt_invalid: '请选择明确的收款分类。',
};
const aborted = () => new DOMException('操作已取消', 'AbortError');
function message(error) {
  if (error.name === 'TimeoutError') return '连接超时，请刷新后再试。';
  return error.display || '暂时无法读取数据，请检查连接后刷新。';
}
function failure(display) {
  return Object.assign(new Error(display), { display });
}
function remember(token) {
  try {
    if (token) sessionStorage.setItem(TOKEN_KEY, token);
    else sessionStorage.removeItem(TOKEN_KEY);
  } catch {
    /* 禁用会话存储时，凭据只放内存。 */
  }
}
async function api(path, options = {}) {
  const { body, method, stream, signal, timeout = 18000 } = options;
  const auth = session.id;
  if (!session.token || !/^\/[a-z]/.test(path)) throw aborted();
  const headers = { 'X-Admin-Token': session.token };
  if (stream) headers.Accept = 'text/event-stream';
  if (body !== undefined) headers['Content-Type'] = 'application/json';
  const signals = [session.controller.signal];
  if (signal) signals.push(signal);
  if (!stream) signals.push(AbortSignal.timeout(timeout));
  const response = await fetch('/api/v1/admin' + path, {
    method: method || (body === undefined ? 'GET' : 'POST'),
    headers,
    body: JSON.stringify(body),
    signal: AbortSignal.any(signals),
    redirect: 'error',
    mode: 'same-origin',
    credentials: 'omit',
    cache: 'no-store',
  });
  if (auth !== session.id) throw aborted();
  if (response.status === 403 || response.status === 401) {
    options.onForbidden?.();
    showLogin(errors.admin_forbidden);
    throw aborted();
  }
  if (stream && response.ok) return response;
  const data = await response.json().catch(() => null);
  if (auth !== session.id) throw aborted();
  if (!response.ok) {
    const reason = Object.hasOwn(errors, data?.error) ? errors[data.error] : null;
    const display =
      reason ||
      (response.status === 429
        ? '操作较频繁，请稍后再试。'
        : response.status === 409
          ? '记录已发生变化，请先刷新核对。'
          : `服务暂时不可用（HTTP ${response.status}）。`);
    throw Object.assign(failure(display), { status: response.status });
  }
  if (!data) throw failure('服务没有返回有效的数据。');
  return data;
}

function renderWelcome(note = '') {
  $('business').innerHTML = `<div class="welcomeGrid"><div class="brandDisplay">
    <div class="welcomeBrand"><img src="assets/brand-icon.png" width="44" height="44" alt=""><strong>Fast Translation</strong></div>
    <h1>运营，<br>一目了然。</h1><p>官网访问、会员订阅与服务状态，集中查看。</p></div>
    <form class="welcomeCard" id="login-form" autocomplete="off">
      <span class="badge">Fast Translation</span><h2>登录运营控制台</h2>
      <p>仅限管理员访问</p><label class="tokenLabel" for="token-input">管理令牌</label>
      <div class="tokenField"><input type="password" id="token-input" autocomplete="off" spellcheck="false"
        autocapitalize="off" required placeholder="请输入管理令牌"><button type="button" id="reveal">显示</button></div>
      <div class="loginMessage" id="login-error" role="alert"></div>
      <button class="primary" type="submit" id="loginButton">登录控制台</button>
      <small>令牌仅保留在当前标签页。使用后请退出登录。</small>
    </form></div>`;
  $('login-error').textContent = note;
  $('reveal').onclick = () => {
    const input = $('token-input');
    input.type = input.type === 'password' ? 'text' : 'password';
    $('reveal').textContent = input.type === 'text' ? '隐藏' : '显示';
  };
  $('login-form').onsubmit = (e) => {
    e.preventDefault();
    login($('token-input').value.trim());
  };
}

function showLogin(note = '') {
  session.controller.abort();
  Object.assign(session, { id: session.id + 1, active: false, token: '', controller: new AbortController() });
  remember('');
  stopPage();
  resetConsole();
  $('dialog').close();
  $('customer').close();
  $('dialogBody').replaceChildren();
  $('customerBody').replaceChildren();
  $('toast').hidden = true;
  $('pendingN').hidden = true;
  $('business').hidden = false;
  $('business').inert = false;
  document.body.className = 'biz showWelcome';
  document.title = '登录 · Fast Translation 运营控制台';
  setNav(false);
  renderWelcome(note);
  $('token-input').focus({ preventScroll: true });
}
async function login(token) {
  if (!token) {
    $('login-error').textContent = '请输入管理令牌。';
    return;
  }
  const auth = ++session.id;
  session.token = token;
  $('loginButton').disabled = true;
  $('loginButton').textContent = '验证中…';
  try {
    const snapshot = await api('/overview');
    if (auth !== session.id) return;
    if (!Array.isArray(snapshot.days) || !Number.isFinite(snapshot.asOfUnix)) throw failure('概览接口不可用。');
    remember(token);
    session.active = true;
    setClock(snapshot.asOfUnix);
    setPending(snapshot.pendingReview);
    resetFilters();
    document.body.classList.remove('showWelcome');
    route(snapshot);
  } catch (error) {
    if (auth === session.id) showLogin(message(error));
  }
}
async function start() {
  let token = '';
  try {
    token = sessionStorage.getItem(TOKEN_KEY) || '';
  } catch {
    /* 允许无本地存储登录。 */
  }
  renderWelcome();
  if (token) await login(token);
  else $('token-input').focus({ preventScroll: true });
}
