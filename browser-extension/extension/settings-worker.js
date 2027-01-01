/* 设置中心不接收令牌、完整账号对象或站点内容。沿用旧存储键与快捷栏的串行写入。 */
const settingsFields = Object.freeze({
  pageLanguages:'ftPageLanguages', videoLanguages:'ftVideoLanguages',
  videoDisplay:'ftPopupVideoDisplay', reading:FTServices.readingKey
});
const settingsSites = ['y','b','t'];
function languagePreference(value,video) {
  const pair=value && FTCore.pair(value.source,value.target);
  if(!pair)return video?{source:'auto',target:'zh'}:{source:'en',target:'zh'};
  // 旧字幕设置可以没有固定译文语言。保留「跟随原文」而不固化成当前默认值。
  return video && value.target===undefined?{source:pair.source}:pair;
}
async function readSettings(key) {
  const saved=await chrome.storage.local.get([FTServices.key,...Object.values(settingsFields),...settingsSites.map(siteKey)]);
  if(!FTAccount.matches(key))return null;
  const services=FTServices.normalize(saved[FTServices.key])||FTServices.defaults();
  const prefs={theme:services.theme,...services.providers,
    pageLanguages:languagePreference(saved.ftPageLanguages,false),
    videoLanguages:languagePreference(saved.ftVideoLanguages,true),
    videoDisplay:['dual','source','target'].includes(saved.ftPopupVideoDisplay)?saved.ftPopupVideoDisplay:'dual',
    reading:FTServices.reading(saved[FTServices.readingKey])
  };
  const sites=[];
  for(const site of settingsSites) {
    const rule=saved[siteKey(site)];
    if(FTDirect.known(rule?.provider))sites.push({site,provider:rule.provider,revision:siteRuleRevision(rule)});
  }
  return {prefs,sites,services};
}
function settingsPayload(state) {
  const {account}=FTAccount.snapshot();
  const name=account.displayName||Array.from(account.email)[0]+'•••';
  return {ok:true,prefs:state.prefs,sites:state.sites,summary:{name,plan:account.plan}};
}
function checkedSetting(field,value) {
  if(field==='videoDisplay')return ['dual','target','source'].includes(value)?value:null;
  if(field==='reading')return ['dual','target'].includes(value?.display)&&['main','all'].includes(value?.scope)
    ?FTServices.reading(value):null;
  if(!['pageLanguages','videoLanguages'].includes(field)||typeof value?.source!=='string'||
     (field==='pageLanguages'||value.target!==undefined)&&typeof value.target!=='string')return null;
  if(!FTCore.pair(value.source,value.target))return null;
  return languagePreference(value,field==='videoLanguages');
}
async function updateSetting(m,state) {
  const {field,value,previous}=m;
  if(typeof field!=='string'||!Object.hasOwn(state.prefs,field))return fail('bad');
  if(JSON.stringify(previous)!==JSON.stringify(state.prefs[field]))return fail('stale');
  if(field==='theme'||FTServices.scenes.includes(field)) {
    if(field!=='theme'&&!FTServices.resolve(field,value))return fail('bad');
    if(field!=='theme'&&value==='ft'&&m.confirmCharge!==true)return fail('confirm');
    const preferences=structuredClone(state.services);
    if(field==='theme')preferences.theme=value;
    else preferences.providers[field]=value;
    // 不允许选项页附带快捷栏的站点变更，也不接收由页面拼装的整包配置。
    return savePopupSettings({preferences,previous:state.services,generation:m.generation});
  }
  const next=checkedSetting(field,value);
  if(!next||!Object.hasOwn(settingsFields,field))return fail('bad');
  await chrome.storage.local.set({[settingsFields[field]]:next});
  return {ok:true};
}
async function handleSettings(m,key) {
  if(!FTAccount.matches(key))return fail('off');
  const state=await readSettings(key);
  if(!state)return fail('off');
  if(m.op==='settings-state')return settingsPayload(state);
  if(m.op==='settings-revoke'){
    const site=state.sites.find(x=>x.site===m.site);
    if(!site||site.revision!==m.revision)return fail('stale');
    // 版本只用来校验用户看到的规则。撤销范围包括同一账号、同一站点仍在运行的旧版本授权。
    await revokeSiteRule(siteKey(site.site));
  }else{
    const result=await updateSetting(m,state);
    if(!result.ok)return result;
  }
  const next=await readSettings(key);
  return next?settingsPayload(next):fail('off');
}
