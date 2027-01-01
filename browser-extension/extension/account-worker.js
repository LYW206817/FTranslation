/* 快捷栏、工具页和内容脚本共用同一登录边界。账号详情只发给账号页和快捷栏。 */
const accountUrl = chrome.runtime.getURL('account.html');
const guestCommands = new Set(['login','register','register-code','reset-code','reset-password']);
const settingsCommands = new Set(['settings-state','settings-save','settings-revoke']);
const accountAlarm = 'ft-account-presence';
const accountCommands = new Set(['account-view','account-sync','account-devices','account-remove',
  'account-profile','account-statistics',...guestCommands,'logout']);
const checkedActions = new Set(['begin','input-begin','video-start','video-quick-start','float-toggle',
  'pdf-open','ocr-open','pdf-begin','pdf-read-web','pdf-translate','visual-sync','translate','reading-save',
  'reading-remove','reading-list','account-check','account-ocr','account-pair',
  ...settingsCommands]);
let heartbeat, lastBeat = 0;

async function endAccountTasks() {
  if (visualGrant) revokeVisual(visualGrant);
  pdfImports.clear();
  floatStarting.clear();
  lastBeat = 0;
  await chrome.alarms.clear(accountAlarm);
  const entries = Object.entries(await store.get(null));
  const videos = new Set();
  for (const [key, run] of entries) {
    if (/^ftVideo(?:Grant)?\.\d+$/.test(key)) videos.add(run.tab);
    if (/^ftPdf\.\d+$/.test(key)) await closePdf(run.tab);
  }
  for (const tab of videos) await stopVideoTab(tab);
  await revokePageRuns(() => true);
  await syncFloatScript(false).catch(() => {});
  await store.remove(['nextAt','token']);
  const tabs = await chrome.tabs.query({});
  for (const tab of tabs) {
    if (core.pageKey(tab.url)) void chrome.tabs.sendMessage(tab.id,{op:'account-ended'}).catch(() => {});
  }
}
async function pulseAccount(key) {
  if (!FTAccount.matches(key)) return fail('auth');
  if (heartbeat?.key === key) return heartbeat.promise;
  const now = Date.now();
  if (now >= lastBeat && now - lastBeat < 45000) return {ok:true};
  const job = {key};
  job.promise = FTAccount.request(key, '/api/v1/account/heartbeat', {method:'POST'}).then(result => {
    if (result.ok && FTAccount.matches(key)) {
      lastBeat = Date.now();
      FTAccount.markValid(key);
    }
    return result;
  }).finally(() => { if (heartbeat === job) heartbeat = null; });
  heartbeat = job;
  return job.promise;
}
async function hasAccountTasks() {
  const entries = Object.entries(await store.get(null));
  // 网页接续失败会保留标签意图，只有已绑定文档的有效授权才算活跃任务。
  return entries.some(([key, run]) => /^ft(?:Input|Video|Pdf)\.\d+$/.test(key) ||
    /^ftPage\.\d+$/.test(key) && !!run?.doc && grantActive(run));
}
async function clearIdleAccountAlarm() {
  if (await hasAccountTasks()) return false;
  await chrome.alarms.clear(accountAlarm);
  return true;
}
async function monitorAccount(key, {pulseNow = true} = {}) {
  const active = await serial(async () => {
    if (!FTAccount.matches(key) || !await hasAccountTasks()) return false;
    if (!await chrome.alarms.get(accountAlarm)) await chrome.alarms.create(accountAlarm, {periodInMinutes:1});
    return true;
  });
  if (active && pulseNow) await pulseAccount(key);
}
chrome.alarms.onAlarm.addListener(alarm => {
  if (alarm.name !== accountAlarm) return;
  void (async () => {
    await FTAccount.restore();
    if (await serial(clearIdleAccountAlarm)) return;
    const gate = await FTAccount.ensure();
    // 续签等待期间，最后一个文档也可能结束。
    if (gate.ok && !await serial(clearIdleAccountAlarm)) await pulseAccount(gate.key);
  })().catch(() => {});
});

// 只传枚举、耗时、版本和随机去重号。每批完成后异步报告，任何失败均不阻塞翻译。
function recordFeature(key, feature, provider, success, durationMs) {
  if (!FTAccount.matches(key) || !FTAccount.statistics) return;
  const body = {eventId:crypto.randomUUID(), feature, provider, result:success ? 'success' : 'failure',
    version:chrome.runtime.getManifest().version, durationMs:Math.max(0,Math.min(600000,Math.round(durationMs)))};
  void FTAccount.request(key, '/api/v1/account/extension-events', {method:'POST',body}).catch(() => {});
}

// 原生权限框必须跟随用户点击打开。已登录的弹窗先发起权限请求，完成后仍须重新核对会话、标签和登录有效性。
async function popupPermission(m) {
  if (m.op === 'visual-sync') {
    if (!Number.isInteger(m.tab)) return fail('bad');
    try {
      if (await chrome.permissions.request({permissions:visualPermissions})) return {ok:true};
    } catch { /* 权限被浏览器拒绝。 */ }
    return fail('visual-denied');
  }
  try {
    return await chrome.permissions.request({origins:floatOrigins}) ? {ok:true} : fail('float-denied');
  } catch {
    return fail('float-permission');
  }
}

async function authorizedMessage(m, sender) {
  if (!m || typeof m.op !== 'string' || sender.id !== chrome.runtime.id) return fail('denied');
  if (m.op === 'page-display-state') {
    if (!asTop(sender)) return fail('denied');
    // 浮标已在本页切换显示。先排入与导航共用的队列，只检查本机账号和文档授权。
    return serial(async () => {
      await FTAccount.restore();
      return rememberPageDisplay(m,sender);
    });
  }
  const url = sender.url?.split(/[?#]/,1)[0];
  const popup = asPopup(sender);
  // pushState 后 Chrome 仍可能报告初始文档地址。仅这两个扩展顶层文档共用已登录页面，
  // 浏览器提供的当前标签地址进一步限定可调用的命令，消息参数不能指定页面身份。
  const center = sender.frameId === 0 && (url === accountUrl || url === optionsUrl);
  const current = center && (sender.tab?.url?.split(/[?#]/,1)[0] || url);
  const account = current === accountUrl;
  const options = current === optionsUrl;
  const tool = options || sender.frameId === 0 && asPdf(sender);
  if (center && current !== url) {
    if ((!account && !options) || guestCommands.has(m.op) || !m.generation) return fail('denied');
    await FTAccount.restore();
    if (!FTAccount.matches(m.generation)) return fail('off');
  }
  if (settingsCommands.has(m.op) && !options) return fail('denied');
  if (accountCommands.has(m.op)) {
    if (!popup && !account) return fail('denied');
    const view = await FTAccount.accountMessage(m, account);
    if (view.signedIn) void pulseAccount(view.generation).catch(() => {});
    return view;
  }
  if (!popup && !account && !tool && !asTop(sender)) return fail('denied');
  if (popup && m.enabled === true && (m.op === 'visual-sync' || m.op === 'float-toggle-popup')) {
    // 后台可能在弹窗打开期间休眠，冷启动只恢复本机状态，不在授权框前发网络请求。
    if (!FTAccount.generation()) await FTAccount.restore();
    if (!FTAccount.matches(m.generation)) return fail('auth');
    const permission = await popupPermission(m);
    if (!permission.ok) return permission;
  }
  const gate = await FTAccount.ensure();
  if (!gate.ok) return gate;
  const {key} = gate;
  if (m.generation && m.generation !== key) return fail('off');
  if (m.op === 'account-pulse' && (popup || account || tool)) return pulseAccount(key);
  if (checkedActions.has(m.op) && Date.now() - FTAccount.validatedAt >= 60000) {
    const check = await pulseAccount(key);
    if (!check.ok) return check;
  }
  if (!FTAccount.matches(key) || m.generation && m.generation !== key) return fail('off');
  if (tool && m.op === 'account-check') return {ok:true,generation:key};
  if (settingsCommands.has(m.op)) {
    if (m.generation !== key) return fail('off');
    return serial(() => handleSettings(m,key));
  }
  if (account && m.op === 'reading-import') return serial(() => importReading(key));
  if (asPdf(sender) && m.op === 'account-ocr' && typeof m.success === 'boolean' && Number.isFinite(m.ms)) {
    if (!sender.tab.incognito) recordFeature(key,'ocr','local',m.success,m.ms);
    return {ok:true};
  }
  if (asTop(sender) && m.op === 'account-pair') {
    const {run} = await videoState(sender.tab.id);
    if (!run?.site || !grantActive(run) || run.id !== m.id || !await match(run,sender)) return fail('off');
    if (!sender.tab.incognito) recordFeature(key,'pair','pair',m.success === true,Number.isFinite(m.ms) ? m.ms : 0);
    return {ok:true};
  }
  const start = performance.now();
  const result = await handle(m,sender,options);
  if (!FTAccount.matches(key)) return fail('off');
  if (result?.ok && ['begin','input-begin','float-toggle','pdf-begin','claim'].includes(m.op))
    void monitorAccount(key).catch(() => {});
  if (m.op === 'visual-sync' && m.enabled && popup && Number.isInteger(m.tab)) {
    const target = await chrome.tabs.get(m.tab).catch(() => null);
    if (target?.incognito === false) recordFeature(key,'visual','local',!!result?.ok,performance.now() - start);
  }
  return result;
}
