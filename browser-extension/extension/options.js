'use strict';
const $=id=>document.getElementById(id);
const form=$('ruleForm'),host=$('host'),subdomains=$('subdomains'),mode=$('mode'),scope=$('scope'),input=$('input');
const fields=['allowPaths','denyPaths','bodySelectors','excludeSelectors'];
const send=(op,data={})=>chrome.runtime.sendMessage({op,generation:FTToolSession.generation,...data});
let revision=0, busy=false, latest=[], baseline=null;
let sitesDirty=true, openingSites=false, initialSites=true;
// 站点面板按需读取。跨组切换仅隐藏表单，保留主机名、规则版本和未提交的内容。
const linkedHost=FTSiteRules.host(new URLSearchParams(location.search).get('host'));

function status(message,error=false){
  $('status').textContent=message;
  $('status').classList.toggle('error',error);
}
function updateForm(){
  subdomains.disabled=!FTSiteRules.canIncludeSubdomains(FTSiteRules.host(host.value));
  if(subdomains.disabled)subdomains.checked=false;
  scope.disabled=input.disabled=mode.value==='off';
}
function fill(rule,before=rule,keepHost=false){
  baseline=rule.host?{host:rule.host,rule:before}:null;
  const parent=before.host&&before.host!==rule.host?before.host:'';
  $('inheritance').hidden=!parent;
  $('inheritance').textContent=parent?'沿用 '+parent+' 的翻译范围。保存将为此子域建立独立规则，父域排除的路径仍然有效。':'';
  $('reloadRule').hidden=true;
  if(!keepHost)host.value=rule.host;
  subdomains.checked=!!rule.subdomains;
  mode.value=rule.mode;scope.value=rule.scope;input.value=rule.input;
  for(const id of fields)$(id).value=(rule[id]||[]).join('\n');
  $('rangeOptions').open=fields.some(id=>!!rule[id]?.length);
  updateForm();
}
function editHost(name,keepHost=false){
  const rule=FTSiteRules.resolve(latest,name);
  // 保留继承的路径和区域限制，避免只改一个开关就意外扩大可译范围。
  fill(rule.host===name?rule:{...rule,host:name,subdomains:false},rule,keepHost);
}
function list(rules){
  latest=rules;
  $('empty').hidden=!!rules.length;
  $('rules').replaceChildren(...rules.map(rule=>{
    const row=document.createElement('li'),description=document.createElement('div'),actions=document.createElement('div');
    const name=document.createElement('strong'),details=document.createElement('small');
    name.textContent=rule.host+(rule.subdomains?' 及其子域名':'');
    details.textContent=rule.mode==='off'?'网页与输入框翻译已停用':
      '手动开启 · '+(rule.scope==='all'?'整页':'正文')+' · 输入框'+(rule.input==='preview'?'仅预览':'可确认替换');
    const ranges=[];
    if(rule.allowPaths.length)ranges.push(rule.allowPaths.length+' 条允许路径');
    if(rule.denyPaths.length)ranges.push(rule.denyPaths.length+' 条排除路径');
    if(rule.bodySelectors.length)ranges.push(rule.bodySelectors.length+' 个正文选择器');
    if(rule.excludeSelectors.length)ranges.push(rule.excludeSelectors.length+' 个排除选择器');
    if(ranges.length)details.textContent+=' · '+ranges.join(' · ');
    const edit=document.createElement('button'),remove=document.createElement('button');
    edit.textContent='编辑';remove.textContent='删除';
    edit.setAttribute('aria-label','编辑 '+rule.host);remove.setAttribute('aria-label','删除 '+rule.host);
    edit.onclick=()=>{fill(rule);status('正在编辑 '+rule.host);host.focus();};
    remove.onclick=()=>void change('site-remove',{host:rule.host,before:rule},'已删除 '+rule.host+' 的规则。');
    description.append(name,details);actions.append(edit,remove);row.append(description,actions);
    return row;
  }));
}
async function refresh(){
  sitesDirty=false;
  const stamp=++revision;
  const result=await send('site-list').catch(()=>null);
  if(stamp!==revision)return;
  if(result?.ok){list(result.rules);return true;}
  sitesDirty=true;
  status('暂时无法读取站点规则。',true);
}
async function change(op,data,message){
  if(busy)return;
  busy=true;
  try{
    const result=await send(op,data);
    if(result?.error==='stale'){
      $('reloadRule').hidden=op!=='site-save';
      status('规则已在其他窗口修改，本次未覆盖。请核对最新规则。',true);
      if($('sites').hidden)sitesDirty=true;
      else await refresh();
      return;
    }
    if(!result?.ok){status('未能保存站点规则，请检查域名或稍后重试。',true);return;}
    if(data.rule&&FTSiteRules.host(host.value)===data.rule.host){
      baseline={host:data.rule.host,rule:data.rule};
      $('inheritance').hidden=$('reloadRule').hidden=true;
    }
    status(message);
    if($('sites').hidden){
      sitesDirty=true;
      if(op==='site-remove'&&baseline?.host===data.host){
        latest=latest.filter(rule=>rule.host!==data.host);
        editHost(data.host);
      }
    }else if(await refresh()&&op==='site-remove'&&baseline?.host===data.host)editHost(data.host);
  }catch{status('扩展连接中断，请重新打开设置。',true);}
  finally{busy=false;}
}
form.onsubmit=event=>{
  event.preventDefault();
  if(!FTSiteRules.host(host.value)){status('请输入有效的域名或 IP 地址，例如 example.com。',true);return;}
  const ranges=Object.fromEntries(fields.map(id=>[id,$(id).value.split(/\r?\n/).map(value=>value.trim()).filter(Boolean)]));
  const rule=FTSiteRules.normalize({host:host.value,subdomains:subdomains.checked,
    mode:mode.value,scope:scope.value,input:input.value,...ranges});
  if(!rule){status('请检查路径和选择器。每个字段最多 12 行，每行最多 240 字符。路径以 / 开头，选择器示例为 #article 或 main > .story。',true);return;}
  const before=baseline?.host===rule.host?baseline.rule:FTSiteRules.defaults;
  void change('site-save',{rule,before},'已保存 '+rule.host+' 的规则。');
};
$('reset').onclick=()=>{fill({host:'',...FTSiteRules.defaults});status('');host.focus();};
$('reloadRule').onclick=async()=>{
  const name=FTSiteRules.host(host.value);
  if(name&&await refresh()){editHost(name);status('已载入最新规则。');host.focus();}
};
host.oninput=()=>{
  const name=FTSiteRules.host(host.value);
  if(baseline?.host!==name){
    status('');
    if(name&&FTSiteRules.resolve(latest,name).host){
      // 手动输入已有域名也先展示实际生效的规则，保留光标和用户输入的域名写法。
      editHost(name,true);
      return;
    }
    baseline=name?{host:name,rule:FTSiteRules.defaults}:null;
    $('inheritance').hidden=$('reloadRule').hidden=true;
  }
  updateForm();
};
mode.onchange=updateForm;
async function openSites(){
  if(!sitesDirty||openingSites||busy)return;
  openingSites=true;
  try{
    if(!await refresh())return;
    if(initialSites&&linkedHost&&!host.value)editHost(linkedHost);
    initialSites=false;
    updateForm();
  }finally{openingSites=false;}
  if(sitesDirty&&!$('sites').hidden)void openSites();
}
chrome.storage.onChanged.addListener((changes,area)=>{
  if(area!=='local'||!(FTSiteRules.key in changes))return;
  sitesDirty=true;
  if(!$('sites').hidden&&!busy)void openSites();
});
globalThis.FTSitePanel=Object.freeze({open:openSites});
