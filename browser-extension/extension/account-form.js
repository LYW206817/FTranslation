// 弹窗登录和完整账号页共用认证表单。密码、验证码只在本次提交时交给后台。
const FTAccountUI = (() => {
  'use strict';
  const number = new Intl.NumberFormat('zh-CN');
  const planName = plan => ({free:'免费版',light:'Lite',standard:'Pro',max:'Max'})[plan] || '当前套餐';
  const send = (op, data = {}) => chrome.runtime.sendMessage({op,...data}).catch(() => ({ok:false,error:'network'}));
  const errors = {
    email_invalid:'请检查邮箱地址。', email_too_long:'邮箱地址过长。', email_required:'请填写邮箱。',
    credentials_invalid:'邮箱或密码有误，请重新输入。', password_required:'请填写密码。',
    password_too_short:'密码至少需要 8 个字符。', password_too_long:'密码最多 128 个字符。',
    code_missing:'请先获取验证码。', code_invalid:'验证码有误，请核对邮件。', code_expired:'验证码已过期，请重新获取。',
    code_attempts_exceeded:'验证次数已用完，请重新获取验证码。', code_recently_sent:'验证码已发送，请稍后再试。',
    email_taken:'这个邮箱已经注册，可直接登录。', reset_invalid:'验证未通过，请检查邮箱与验证码。',
    account_disabled:'账号已停用，请联系 Fast Translation 支持。', display_name_too_long:'昵称最多 24 个字符。',
    display_name_invalid:'昵称包含不可用的字符。', mail_unavailable:'邮件服务暂不可用，请稍后再试。',
    device_limit_reached:'设备已满。请在已登录的客户端移除一台旧设备，再重新登录。',
    device_is_current:'请用退出登录来结束本机会话。', device_missing:'这台设备已经移除，请刷新列表。',
    rate_limited:'操作频繁，请稍后再试。', limit:'操作频繁，请稍后再试。', active:'账号状态已改变，请刷新页面。',
    full:'收藏空间不足，请整理后再导入。', logout:'已退出本机，暂时无法确认服务器会话状态。',
    off:'登录状态已变化，请刷新页面。', auth:'登录已过期，请重新登录。',
    timeout:'连接超时，请重试。', network:'无法连接 FT 账号服务，请检查网络。'
  };
  function error(result) {
    return errors[result?.error] || (result?.status === 429 ? errors.limit : '账号服务暂时不可用，请稍后再试。');
  }
  function form(root, mode, onSuccess, initial = {}) {
    const login = mode === 'login', reset = mode === 'reset', popup = document.body.dataset.surface === 'popup';
    const title = login ? '登录账号' : reset ? '找回密码' : '创建账号';
    const label = login ? '登录' : reset ? '重设密码' : '注册并登录';
    root.innerHTML = '<div class="auth-heading"><h2></h2><a class="auth-link" id="accountMode"></a></div>' +
      '<p class="auth-intro"></p>' +
      '<form id="signInForm">' +
      '<label for="email">邮箱</label>' +
      '<input id="email" type="email" autocomplete="username" spellcheck="false" required maxlength="254" placeholder="请输入邮箱地址">' +
      '<div id="verifyGroup"><label for="verifyCode">邮箱验证码</label><div class="auth-verify">' +
      '<input id="verifyCode" autocomplete="one-time-code" inputmode="numeric" maxlength="6" pattern="[0-9]{6}" placeholder="6 位验证码">' +
      '<button id="requestCode" type="button">获取验证码</button></div></div>' +
      '<div class="auth-password-label"><label for="password"></label><a class="auth-link" id="forgotPassword" href="account.html#reset">忘记密码？</a></div>' +
      '<div class="auth-password"><input id="password" type="password" required maxlength="128">' +
      '<button type="button" id="showPassword" aria-label="显示密码" aria-pressed="false">' +
      '<svg class="ticon" aria-hidden="true"><use href="tool-icons.svg#preview"/></svg></button></div>' +
      '<div id="loginChoices"><label><input type="checkbox" id="keepLogin" checked>在此浏览器保持登录</label>' +
      '<label><input type="checkbox" id="shareMetrics">分享功能使用统计</label>' +
      '<a id="metricsDetails" class="auth-link" href="account.html#privacy" target="_blank" rel="noreferrer">了解详情</a></div>' +
      '<p class="auth-note" role="status" id="authNote" hidden></p>' +
      '<button class="auth-submit" type="submit"></button></form>';
    const find = selector => root.querySelector(selector);
    const email = find('#email'), password = find('#password'), code = find('#verifyCode');
    const submit = find('.auth-submit'), modeLink = find('#accountMode'), request = find('#requestCode');
    const status = find('#authNote'), toggle = find('#showPassword');
    const note = (text, problem = false) => {
      status.hidden = !text;
      status.textContent = text;
      status.classList.toggle('error',problem);
    };
    find('h2').textContent = title;
    modeLink.textContent = login ? '注册新账号' : '返回登录';
    modeLink.href = 'account.html#' + (login ? 'register' : 'login');
    find('.auth-intro').textContent = login ? '与 Fast Translation 客户端共享账号和翻译额度。' :
      reset ? '使用注册邮箱验证身份，重设后请在各设备重新登录。' : '注册后也可以在客户端使用这个账号。';
    if (popup) {
      for (const link of root.querySelectorAll('a')) {
        link.addEventListener('click', event => {
          event.preventDefault();
          void open(link.hash);
        });
      }
    }
    email.value = initial.email || '';
    find('#verifyGroup').hidden = login;
    code.disabled = login;
    code.required = reset;
    find('#forgotPassword').hidden = !login;
    find('#loginChoices').hidden = reset;
    find('label[for=password]').textContent = reset ? '新密码' : '密码';
    password.autocomplete = login ? 'current-password' : 'new-password';
    password.placeholder = login ? '请输入密码' : '8 至 128 个字符';
    if (!login) password.minLength = 8;
    submit.textContent = label;
    if (initial.note) note(initial.note);
    toggle.onclick = () => {
      const show = password.type === 'password';
      password.type = show ? 'text' : 'password';
      toggle.setAttribute('aria-pressed',String(show));
      toggle.setAttribute('aria-label',show ? '隐藏密码' : '显示密码');
      password.focus();
    };
    let until = 0, waiting = false, sending = false;
    function update() {
      const seconds = Math.max(0,Math.ceil((until - Date.now()) / 1000));
      request.disabled = sending || seconds > 0 || waiting;
      request.textContent = sending ? '发送中…' : seconds ? seconds + ' 秒后重发' : '获取验证码';
      submit.disabled = waiting || sending;
      submit.textContent = waiting ? '请稍候…' : label;
    }
    const cooldown = seconds => {
      until = Date.now() + seconds * 1000;
      const timer = setInterval(() => {
        if (!request.isConnected || Date.now() >= until) clearInterval(timer);
        update();
      },1000);
    };
    email.oninput = () => {code.value = ''; note('');};
    request.onclick = async () => {
      if (request.disabled || !email.reportValidity()) return;
      sending = true;
      email.readOnly = true;
      update();
      const response = await send(reset ? 'reset-code' : 'register-code',{email:email.value.trim()});
      email.readOnly = sending = false;
      if (!response.ok) {
        if (response.retryAfter) cooldown(response.retryAfter);
        note(error(response),true);
      } else if (response.data?.message === 'verification_disabled') {
        find('#verifyGroup').hidden = true;
        code.disabled = true;
        password.focus();
      } else {
        cooldown(60);
        note(reset ? '若邮箱已注册，验证码将发到该邮箱。' : '验证码已发送，请查看邮箱。');
        code.focus();
      }
      update();
    };
    find('form').onsubmit = async event => {
      event.preventDefault();
      if (waiting || sending) return;
      waiting = true;
      note('');
      update();
      const response = await send(reset ? 'reset-password' : mode, {
        email:email.value.trim(),password:password.value,code:code.value.trim(),
        remember:find('#keepLogin').checked,statistics:find('#shareMetrics').checked
      });
      waiting = false;
      update();
      if (!response.ok) {
        note(error(response),true);
        if (response.error === 'credentials_invalid') password.select();
        return;
      }
      password.value = code.value = '';
      onSuccess(response,email.value);
    };
  }
  async function open(hash = '') {
    const [tab] = await chrome.tabs.query({active:true,currentWindow:true});
    await chrome.tabs.create({url:chrome.runtime.getURL('account.html') + hash,openerTabId:tab?.id});
    if (document.body.dataset.surface === 'popup') window.close();
  }
  function watchUsage(generation, refresh) {
    let timer, last = 0;
    chrome.runtime.onMessage.addListener((message, sender) => {
      if (sender.id !== chrome.runtime.id || sender.tab || message?.op !== 'account-usage-changed' ||
          !generation() || generation() !== message.generation || timer || document.hidden) return;
      timer = setTimeout(() => {
        timer = null;
        if (generation() === message.generation && !document.hidden) {
          last = Date.now();
          void refresh();
        }
      },Math.max(300,last + 5000 - Date.now()));
    });
  }
  return Object.freeze({form, send, open, error, planName, number, watchUsage});
})();
