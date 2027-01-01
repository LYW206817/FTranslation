/* FT 官方翻译按现有网关结算。内容只用于本次请求，去重标识由授权和批次号生成。 */
async function operationId(grant, sequence) {
  const bytes = new TextEncoder().encode(grant + '/' + sequence);
  const digest = new Uint8Array(await crypto.subtle.digest('SHA-256', bytes));
  const hex = Array.from(digest.slice(0,16), n => n.toString(16).padStart(2,'0')).join('');
  return [hex.slice(0,8),hex.slice(8,12),hex.slice(12,16),hex.slice(16,20),hex.slice(20)].join('-');
}
const gatewayErrors = {
  monthly_quota_exhausted:'quota-month', daily_quota_exhausted:'quota-day',
  quota_exhausted:'quota', rate_limited:'limit', budget_exhausted:'budget', request_already_processed:'already-processed',
  gateway_disabled:'provider-http', account_disabled:'auth', model_not_allowed:'provider-denied'
};
async function officialTranslation(run, feature, lines, sequence, target, signal) {
  const from = core.providerLanguage('ft',run.source,'source');
  const to = core.providerLanguage('ft',target);
  if (!from || !to || from === to) return fail('language-provider');
  const text = core.numbered(lines);
  const requestId = await operationId(run.id,sequence);
  if (signal.aborted || !grantActive(run)) return fail('off');
  const body = {model:'qwen-mt-flash', messages:[{role:'user',content:text}],
    translation_options:{source_lang:from,target_lang:to}};
  const workload = feature === 'pdf' ? 'document' : feature === 'ocr-translation' ? 'screenshot' : 'text';
  const start = performance.now();
  const result = await FTAccount.request(run.account, '/v1/chat/completions',
    {method:'POST', body, requestId, workload, signal});
  if(workload==='text'&&FTAccount.matches(run.account))recordOfficialTextCapacity(result);
  if (FTAccount.matches(run.account) && (result.ok || result.status === 429 || result.error === 'already-processed')) {
    // 没有打开的界面时不查询余额，页面打开时统一节流刷新。只发送变更信号。
    void chrome.runtime.sendMessage({op:'account-usage-changed',generation:run.account}).catch(() => {});
  }
  if (signal.aborted || !grantActive(run)) return fail('off');
  if (!result.ok) return fail(gatewayErrors[result.error] || result.error);
  const reply = result.data?.choices?.[0];
  const raw = reply?.message?.content;
  const out = reply?.finish_reason === 'stop' && core.split(raw,lines.length,lines);
  // 网关已返回成功，即使译文无法对齐，本批也可能已扣量。所有入口都须终止自动拆批和重试。
  if (!out || out.some(t => t.length > 6000)) return fail('charged-format');
  return {ok:true, out, chars:text.length, ms:Math.round(performance.now() - start),
    wrapped:raw.split(/\r?\n/).filter(t => t.trim()).length !== lines.length,
    inTokens:+result.data?.usage?.prompt_tokens || 0, outTokens:+result.data?.usage?.completion_tokens || 0};
}
async function translateBatch(run, feature, lines, sequence, target, signal, direct) {
  if (!grantActive(run) || signal.aborted) return fail('off');
  const start = performance.now();
  const result = run.provider === 'ft'
    ? await officialTranslation(run,feature,lines,sequence,target,signal)
    : await direct();
  if (!run.private && !signal.aborted && !['off','gateway-busy'].includes(result.error))
    recordFeature(run.account,feature,run.provider,!!result.ok,performance.now() - start);
  return result;
}
