/* 账号只由扩展后台持有。访问令牌留在本次浏览器会话，记住登录仅保存轮换凭据。 */
const FTAccount = (() => {
  'use strict';
  const origin = 'https://ftranslation.cn';
  const sessionKey = 'ftAccount';
  const authPath = '/api/v1/auth/';
  const accountPath = '/api/v1/account/';
  const clientKind = 'browser-extension';
  let session = null, loaded = false, refreshing = null, synchronizing = null;
  let updates = Promise.resolve();
  const generation = () => session?.generation;
  const matches = key => !!key && generation() === key;

  // 内容脚本也要用 storage.local 保存样式。轮换凭据单独留在扩展来源的数据库中。
  async function remembered(mode, value) {
    const db = await new Promise((resolve, reject) => {
      const open = indexedDB.open('ft-account', 1);
      open.onupgradeneeded = () => open.result.createObjectStore('login');
      open.onerror = () => reject(open.error);
      open.onsuccess = () => resolve(open.result);
    });
    try {
      return await new Promise((resolve, reject) => {
        const tx = db.transaction('login', mode === 'read' ? 'readonly' : 'readwrite');
        const login = tx.objectStore('login');
        const request = mode === 'read' ? login.get('current') :
          value ? login.put(value, 'current') : login.delete('current');
        tx.oncomplete = () => resolve(request.result);
        tx.onabort = () => reject(tx.error || Error('account-storage'));
      });
    } finally {
      db.close();
    }
  }
  // 更新凭据、撤销和换号严格串行。网络请求不占用翻译和播放控制的队列。
  function change(work) {
    const result = updates.then(work);
    updates = result.catch(() => {});
    return result;
  }
  async function restore() {
    if (loaded) return;
    await change(async () => {
      if (loaded) return;
      const saved = await chrome.storage.session.get(sessionKey);
      session = saved[sessionKey] || null;
      if (!session) {
        const login = await remembered('read');
        if (login?.refreshToken && login.generation) session = {...login, remember: true};
      }
      loaded = true;
    });
  }
  async function save(next, persist = true) {
    if (persist) {
      const {generation, refreshToken, statistics} = next;
      await remembered('write', next.remember ? {generation, refreshToken, statistics} : null);
    }
    await chrome.storage.session.set({[sessionKey]:next});
    session = next;
  }
  async function retire(key) {
    if (!matches(key)) return;
    session = null;
    await Promise.all([
      remembered('write', null),
      chrome.storage.session.remove([sessionKey, 'token', 'nextAt']),
      serial(endAccountTasks)
    ]);
  }
  async function fingerprint() {
    const {installation} = await chrome.storage.local.get('installation');
    if (installation) return installation;
    const id = crypto.randomUUID();
    await chrome.storage.local.set({installation:id});
    return id;
  }
  async function fetchJson(path, {method = 'GET', body, token, signal, requestId, workload} = {}) {
    const headers = {};
    if (body) headers['Content-Type'] = 'application/json';
    if (token) headers.Authorization = 'Bearer ' + token;
    if (requestId) {
      headers['X-FT-Request-Id'] = requestId;
      headers['X-FT-Workload'] = workload;
    }
    const timeout = AbortSignal.timeout(requestId ? 24000 : 12000);
    try {
      const response = await fetch(origin + path, {
        method, headers, credentials:'omit', redirect:'error', referrerPolicy:'no-referrer', cache:'no-store',
        body:body ? JSON.stringify(body) : undefined, signal:signal ? AbortSignal.any([signal,timeout]) : timeout
      });
      const data = response.status === 204 ? null : await response.json().catch(() => null);
      const outcome = response.headers.get('X-FT-Request-Outcome');
      if (outcome === 'pending') return fail('pending');
      if (outcome === 'already_processed') return fail('already-processed');
      if (requestId && response.status === 429 && outcome === 'not_started')
        return {ok:false,status:429,error:'gateway-busy'};
      if (response.ok) return {ok:true, data};
      if (requestId && response.headers.get('X-FT-Error-Origin') === 'upstream' &&
          [401,403].includes(response.status)) return fail('provider-denied');
      const reason = response.headers.get('X-FT-Quota-Reason') || data?.error;
      const retry = /^retry_after_(\d+)$/.exec(data?.message);
      return {ok:false, status:response.status, error:reason || (response.status === 429 ? 'limit' : 'server'),
        retryAfter:retry ? Number(retry[1]) : undefined};
    } catch {
      if (signal?.aborted) return fail('off');
      return fail(requestId ? 'pending' : timeout.aborted ? 'timeout' : 'network');
    }
  }
  function credentials(data, previous) {
    if (!data?.account?.id || !data.account.email || !data.usage ||
        !Number.isFinite(data.expiresInSeconds) || !data.accessToken || !data.refreshToken) return null;
    const now = Date.now();
    return {
      generation:previous.generation || crypto.randomUUID(), remember:previous.remember,
      statistics:previous.statistics, accessToken:data.accessToken, refreshToken:data.refreshToken,
      expires:now + data.expiresInSeconds * 1000, updatedAt:now, validatedAt:now,
      account:data.account, usage:data.usage
    };
  }
  function snapshot() {
    if (!session?.account) return {ok:true, signedIn:false};
    const {account, usage, generation, statistics, updatedAt} = session;
    return {ok:true, signedIn:true, account, usage, generation, statistics, updatedAt};
  }
  async function signIn(message) {
    await restore();
    return change(async () => {
      if (session) return fail('active');
      const register = message.op === 'register';
      if (typeof message.email !== 'string' || typeof message.password !== 'string') return fail('credentials_invalid');
      const body = {email:message.email.trim(), password:message.password, deviceName:'Fast Translation · 浏览器扩展',
        deviceFingerprint:await fingerprint(), clientKind};
      if (register) body.code = message.code;
      const result = await fetchJson(authPath + (register ? 'register' : 'login'), {method:'POST', body});
      if (!result.ok) return result;
      const next = credentials(result.data, {remember:message.remember === true, statistics:message.statistics === true});
      if (!next) return fail('server');
      await serial(endAccountTasks);
      await save(next);
      queueFloatSync(true);
      return snapshot();
    });
  }
  async function renew(key, oldToken) {
    if (!matches(key)) return fail('auth');
    if (session.accessToken && session.accessToken !== oldToken) return {ok:true};
    if (refreshing?.key === key) return refreshing.result;
    const refreshToken = session.refreshToken;
    const job = {key};
    job.result = (async () => {
      const result = await fetchJson(authPath + 'refresh', {method:'POST', body:{refreshToken}});
      return change(async () => {
        if (!matches(key)) return fail('auth');
        if (!result.ok) {
          if (![400,401,403].includes(result.status)) return result;
          await retire(key);
          return fail('auth');
        }
        const next = credentials(result.data, session);
        if (!next || session.account && next.account.id !== session.account.id) {
          await retire(key);
          return fail('auth');
        }
        await save(next);
        return {ok:true};
      });
    })().finally(() => { if (refreshing === job) refreshing = null; });
    refreshing = job;
    return job.result;
  }
  async function ensure() {
    await restore();
    if (!session) return fail('auth');
    const key = generation();
    if (!session.accessToken || session.expires <= Date.now() + 15000) {
      const result = await renew(key, session.accessToken);
      if (!result.ok) return result;
    }
    return matches(key) ? {ok:true, key} : fail('auth');
  }
  // 只在服务端明确拒绝旧凭据时续签并重发一次。原操作和翻译请求标识必须一起保留。
  async function request(key, path, options = {}) {
    if (!matches(key)) return fail('auth');
    const accessToken = session.accessToken;
    let result = await fetchJson(path, {...options, token:accessToken});
    if (!matches(key)) return fail('off');
    async function knownAccountRejection(response, token) {
      if (response.status !== 401 && response.error !== 'account_disabled') return false;
      if (!options.requestId) return true;
      // 兼容尚未部署错误来源标记的网关。只查询账号接口，不向供应商重放译文。
      const me = await fetchJson(accountPath + 'me', {token,signal:options.signal});
      return me.status === 401 || me.error === 'account_disabled';
    }
    let rejected = await knownAccountRejection(result,accessToken);
    if (result.status === 401 && rejected) {
      const renewed = await renew(key, accessToken);
      if (!renewed.ok || !matches(key)) return renewed.ok ? fail('off') : renewed;
      result = await fetchJson(path, {...options, token:session.accessToken});
      rejected = await knownAccountRejection(result,session.accessToken);
    }
    if (!matches(key)) return fail('off');
    if (result.status === 401 || result.error === 'account_disabled') {
      if (rejected) {
        await change(() => retire(key));
        return fail('auth');
      }
      return matches(key) && !options.signal?.aborted ? fail('provider-denied') : fail('off');
    }
    return result;
  }
  async function signOut(key) {
    await restore();
    const frozen = await change(async () => {
      const current = session;
      if (current && (key ? current.generation !== key : !!current.account)) return false;
      if (current) await retire(current.generation);
      return current;
    });
    if (frozen === false) return fail('off');
    if (!frozen) return {ok:true};
    let token = frozen.accessToken;
    if (!token || frozen.expires <= Date.now()) {
      const result = await fetchJson(authPath + 'refresh', {method:'POST', body:{refreshToken:frozen.refreshToken}});
      if (result.status === 401) return {ok:true};
      token = result.data?.accessToken;
    }
    if (!token) return fail('logout');
    const result = await fetchJson(authPath + 'logout', {method:'POST', token});
    return result.ok || result.status === 401 ? {ok:true} : fail('logout');
  }
  async function synchronize(key) {
    if (synchronizing?.key === key) return synchronizing.result;
    const job = {key};
    job.result = (async () => {
      const [me, usage] = await Promise.all([
        request(key, accountPath + 'me'),
        request(key, accountPath + 'usage')
      ]);
      if (!me.ok || !usage.ok) return me.ok ? usage : me;
      return change(async () => {
        if (!matches(key)) return fail('off');
        if (!usage.data || me.data?.id !== session.account.id) return fail('server');
        await save({...session, account:me.data, usage:usage.data, updatedAt:Date.now(), validatedAt:Date.now()}, false);
        return snapshot();
      });
    })().finally(() => { if (synchronizing === job) synchronizing = null; });
    synchronizing = job;
    return job.result;
  }
  async function accountMessage(message, full) {
    const {op} = message;
    if (op === 'login' || full && op === 'register') return signIn(message);
    if (op === 'logout') return signOut(message.generation);
    if (full && ['register-code','reset-code','reset-password'].includes(op)) {
      const path = {'register-code':'code','reset-code':'password/reset/code','reset-password':'password/reset'}[op];
      const body = {email:message.email};
      if (op === 'reset-password') Object.assign(body, {code:message.code, newPassword:message.password});
      return fetchJson(authPath + path, {method:'POST', body});
    }
    await restore();
    const requestedGeneration = generation();
    const gate = await ensure();
    if (!gate.ok) {
      if (op !== 'account-view') return gate;
      if (!generation()) return snapshot();
      // 仅可信账号页可在联网失败时拿到这次尝试的代次，用于退出本机。
      return full && matches(requestedGeneration) ? {...gate,localGeneration:requestedGeneration} : gate;
    }
    const key = gate.key;
    if (op === 'account-view') return snapshot();
    if (message.generation !== key) return fail('off');
    if (op === 'account-sync') return synchronize(key);
    if (!full) return fail('denied');
    if (op === 'account-statistics') return change(async () => {
      if (!matches(key)) return fail('off');
      await save({...session, statistics:message.enabled === true});
      return snapshot();
    });
    if (op === 'account-devices') return request(key, accountPath + 'devices');
    if (op === 'account-remove' && /^[0-9a-f-]{36}$/i.test(message.id))
      return request(key, accountPath + 'devices/' + message.id, {method:'DELETE'});
    if (op === 'account-profile') {
      const changed = await request(key, accountPath + 'profile', {method:'PATCH', body:{displayName:message.name}});
      if (!changed.ok) return changed;
      return change(async () => {
        if (!matches(key)) return fail('off');
        if (changed.data?.id !== session.account.id) return fail('server');
        await save({...session, account:changed.data}, false);
        return snapshot();
      });
    }
    return fail('bad');
  }
  return Object.freeze({restore, ensure, matches, generation, snapshot, request, accountMessage,
    get owner() {return session?.account?.id;},
    get statistics() {return session?.statistics === true;},
    get validatedAt() {return session?.validatedAt || 0;},
    markValid(key) {if (matches(key)) session.validatedAt = Date.now();}
  });
})();
