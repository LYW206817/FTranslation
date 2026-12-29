'use strict';
const presenceConnectDelayMs = 4000;
const presenceMaxRetryMs = 30000;
const presenceIdleTimeoutMs = 12000;
const presenceMaxFrameChars = 4096;
const presenceLock = 'ft-admin-presence-v1';
let latestPresence = null;
let presenceReady = false;
let presenceController;
let presenceDelayMs = presenceConnectDelayMs;
let presenceRetryAt = 0;
function canPollPresence() {
  return presenceReady && session.token && pageType === 'overview' && session.active && !document.hidden;
}

function stopPresence() {
  presenceController?.abort();
  presenceController = undefined;
}

async function startPresence() {
  if (!canPollPresence() || presenceController) return;
  // 缺少共享连接所需的能力才降为手动刷新；不让每个标签页独自请求。
  if (
    !globalThis.AbortController ||
    !globalThis.TextDecoderStream ||
    !globalThis.BroadcastChannel ||
    !globalThis.crypto?.subtle ||
    !navigator.locks?.request
  ) {
    acceptPresence({ manual: true });
    return;
  }
  const controller = new AbortController();
  presenceController = controller;
  const { signal } = controller;
  try {
    // 同组窗口共享这一条人数连接；订阅名仅由已获授权的页面计算，不传输或存储令牌。
    const key = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(presenceLock + ':' + session.token));
    if (signal.aborted) return;
    const name = Array.from(new Uint8Array(key), (byte) => byte.toString(16).padStart(2, '0')).join('');
    const channel = new BroadcastChannel(presenceLock + ':' + name);
    signal.addEventListener('abort', () => channel.close(), { once: true });
    channel.onmessage = ({ data }) => {
      if (signal.aborted || !canPollPresence()) return;
      if (data.forbidden === true) showLogin('令牌无效或后台未开启');
      else acceptPresence(data);
    };
    await navigator.locks.request(presenceLock, { signal }, () => followPresence(channel, signal));
  } catch {
    if (signal.aborted) return;
    // 缺协调能力时宁可保留手动刷新，也不让每个窗口重新打满接口。
    acceptPresence({ manual: true });
  }
}

async function followPresence(channel, signal) {
  while (!signal.aborted && canPollPresence()) {
    // v226：切页和交接也稍候再连接，不用刚释放的窗口反复消耗建立连接的额度。
    await waitForPresence(Math.max(presenceConnectDelayMs, presenceRetryAt - performance.now()), signal);
    if (signal.aborted || !canPollPresence()) return;
    try {
      await readPresenceStream(channel, signal);
    } catch (error) {
      if (signal.aborted) return;
      if (error.status === 404) {
        // 旧服务端没有事件流；只留手动刷新，避免恢复到跨浏览器各自轮询。
        channel.postMessage({ manual: true });
        acceptPresence({ manual: true });
        return;
      }
    }
    if (signal.aborted) return;
    // 断流或静默过久不是无人在线；所有窗口一起标记暂不可用，共享重连退避。
    const snapshot = { retryMs: Math.min(presenceDelayMs * 2, presenceMaxRetryMs) };
    acceptPresence(snapshot);
    channel.postMessage(snapshot);
  }
}

async function readPresenceStream(channel, signal) {
  if (signal.aborted) return;
  const controller = new AbortController();
  // 离开页面、登录失效或流超时时取消请求。
  const abort = () => controller.abort();
  signal.addEventListener('abort', abort, { once: true });
  let reader;
  let timer;
  const resetTimeout = () => {
    clearTimeout(timer);
    timer = setTimeout(() => controller.abort(), presenceIdleTimeoutMs);
  };
  try {
    resetTimeout();
    // 用 fetch 保留已有授权请求头，不把令牌放进 EventSource 的 URL。
    const response = await api('/presence/stream', {
      headers: { Accept: 'text/event-stream' },
      signal: controller.signal,
      stream: true,
      cache: 'no-store',
      onForbidden: () => channel.postMessage({ forbidden: true }),
    });
    if (!response.headers.get('Content-Type')?.startsWith('text/event-stream') || !response.body) {
      throw new Error('Invalid presence stream response.');
    }
    reader = response.body.pipeThrough(new TextDecoderStream()).getReader();
    let pending = '';
    while (!controller.signal.aborted) {
      const { value, done } = await reader.read();
      if (done || controller.signal.aborted) return;
      const frames = (pending + value).split(/\r?\n\r?\n/);
      pending = frames.pop();
      if (pending.length > presenceMaxFrameChars) throw new Error('Presence frame too large.');
      for (const frame of frames) {
        if (frame.length > presenceMaxFrameChars) throw new Error('Presence frame too large.');
        // 服务端每个事件只发一行紧凑 JSON；一个事件可以跨多个网络分片。
        const payload = frame.split(/\r?\n/).find((line) => line.startsWith('data:'));
        if (!payload) continue;
        const { onlineUsers, active5m, asOfUnix } = JSON.parse(payload.slice(5));
        if (![onlineUsers, active5m, asOfUnix].every(Number.isInteger)) throw new Error('Invalid presence snapshot.');
        const snapshot = { onlineUsers, active5m, asOfUnix };
        resetTimeout();
        acceptPresence(snapshot);
        channel.postMessage(snapshot);
      }
    }
  } finally {
    signal.removeEventListener('abort', abort);
    clearTimeout(timer);
    controller.abort();
    reader?.releaseLock();
  }
}

function waitForPresence(ms, signal) {
  return new Promise((resolve) => {
    const timer = setTimeout(() => {
      signal.removeEventListener('abort', cancel);
      resolve();
    }, ms);
    function cancel() {
      clearTimeout(timer);
      resolve();
    }
    signal.addEventListener('abort', cancel, { once: true });
  });
}

function acceptPresence(data) {
  if (!canPollPresence() || !$('presence-status')) return;
  if (data.manual) {
    stopPresence();
    $('presence-status').textContent = '人数不自动刷新 · 请使用刷新按钮';
    return;
  }
  presenceDelayMs = data.retryMs || presenceConnectDelayMs;
  presenceRetryAt = performance.now() + presenceDelayMs;
  latestPresence = data;
  renderPresence(data);
}

function renderPresence(data) {
  if (!canPollPresence() || !$('presence-status')) return;
  const keys = ['onlineUsers', 'active5m'];
  for (const key of keys) {
    const node = $(key);
    const value = Number.isInteger(data?.[key]) ? fmt(data[key]) : '暂不可用';
    if (node.textContent !== value) node.textContent = value;
  }
  const status = $('presence-status');
  if (data.retryMs) {
    status.textContent = `人数刷新失败 · ${data.retryMs / 1000} 秒后重试`;
  } else if (data.asOfUnix && keys.every((key) => Number.isInteger(data[key]))) {
    const time = new Date(data.asOfUnix * 1000).toLocaleTimeString('zh-CN', { timeZone: 'Asia/Shanghai', hour12: false });
    status.textContent = `在线与 5 分钟活跃 · ${time} 更新 · 实时同步`;
  } else {
    status.textContent = '在线数据暂不可用';
  }
}
document.addEventListener('visibilitychange', () => (document.hidden ? stopPresence() : startPresence()));
window.addEventListener('pagehide', stopPresence);
window.addEventListener('pageshow', startPresence);
