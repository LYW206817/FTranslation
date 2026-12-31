/* 本机声明式规则。路径按段匹配，容器由页面中的 FT 脚本使用 CSS 选择器核对。 */
(() => {
  'use strict';
  const key='ftPageSiteRules';
  const empty=Object.freeze([]);
  const defaults=Object.freeze({mode:'manual',scope:'main',input:'replace',
    allowPaths:empty,denyPaths:empty,bodySelectors:empty,excludeSelectors:empty});

  function host(value){
    if(typeof value!=='string')return '';
    const name=value.trim();
    if(!name || /[\s\\/@?#%]/u.test(name) ||
       (name.includes(':')&&!/^\[[a-fA-F0-9:.]+\]$/.test(name)))return '';
    try{
      const normalized=new URL('https://'+name).hostname.replace(/\.$/,'');
      if(normalized.startsWith('['))return normalized;
      return normalized.length<=253 && normalized.split('.').every(label=>
        /^[a-z0-9](?:[a-z0-9-]{0,61}[a-z0-9])?$/.test(label))?normalized:'';
    }catch{return '';}
  }
  function fromUrl(value){
    try{
      const url=new URL(value);
      return ['http:','https:'].includes(url.protocol)&&!url.username&&!url.password?host(url.hostname):'';
    }catch{return '';}
  }
  const canIncludeSubdomains=name=>name.includes('.')&&!name.startsWith('[')&&!/^[\d.]+$/.test(name);
  function canonicalPath(value){
    try{
      const decoded=decodeURIComponent(value).replaceAll('\\','/');
      if(!decoded.isWellFormed()||/[%?#*\x00-\x1f\x7f]/.test(decoded))return '';
      const segments=[];
      for(const segment of decoded.split('/')){
        if(segment==='..')segments.pop();
        else if(segment && segment!=='.')segments.push(segment);
      }
      return '/'+segments.join('/');
    }catch{return '';}
  }
  function pathPrefix(value){
    if(!value.startsWith('/')||/[\s?#*\\]/u.test(value))return '';
    const path=canonicalPath(value);
    // 存储可往返的 URL 路径，兼容中文和编码空格。
    return path?encodeURI(path):'';
  }
  const compound=String.raw`(?:[a-zA-Z][\w-]*(?:[.#][a-zA-Z_][\w-]*)*|(?:[.#][a-zA-Z_][\w-]*)+)`;
  const selectorPattern=new RegExp('^'+compound+'(?:(?: +| *> *)'+compound+')*$');
  const cssSelector=value=>selectorPattern.test(value)?value.replace(/ *> */g,' > ').replace(/ +/g,' '):'';
  function list(values,parse){
    if(values===undefined)return [];
    if(!Array.isArray(values)||values.length>12||
       values.some(value=>typeof value!=='string'||!value.length||value.length>240))return null;
    const parsed=values.map(parse);
    return parsed.every(Boolean)&&parsed.every(value=>value.length<=240)?[...new Set(parsed)].sort():null;
  }
  function normalize(rule){
    const name=host(rule?.host);
    if(!name || !['manual','off'].includes(rule.mode) || !['main','all'].includes(rule.scope) ||
       !['replace','preview'].includes(rule.input) || typeof rule.subdomains!=='boolean' ||
       rule.subdomains&&!canIncludeSubdomains(name))return null;
    const allowPaths=list(rule.allowPaths,pathPrefix),denyPaths=list(rule.denyPaths,pathPrefix);
    const bodySelectors=list(rule.bodySelectors,cssSelector),excludeSelectors=list(rule.excludeSelectors,cssSelector);
    if(!allowPaths||!denyPaths||!bodySelectors||!excludeSelectors)return null;
    return {host:name,subdomains:rule.subdomains,mode:rule.mode,scope:rule.scope,input:rule.input,
      allowPaths,denyPaths,bodySelectors,excludeSelectors};
  }
  const applies=(rule,name)=>name===rule.host||rule.subdomains&&name.endsWith('.'+rule.host);
  function resolve(rules,name){
    let best=null;
    for(const rule of rules){
      if(name===rule.host)return rule;
      if(applies(rule,name)&&(!best||rule.host.length>best.host.length))best=rule;
    }
    return best||defaults;
  }
  function policy(rules,raw){
    const host=fromUrl(raw);
    if(!host)return null;
    const rule=resolve(rules,host);
    const denyPaths=rules.filter(entry=>applies(entry,host)).flatMap(entry=>entry.denyPaths);
    const allowPaths=rule.allowPaths;
    if(!allowPaths.length&&!denyPaths.length)return {host,rule,pathBlocked:false};
    const {pathname,hash}=new URL(raw);
    const paths=[canonicalPath(pathname)];
    if(/^#!?\//.test(hash))paths.push(canonicalPath(hash.replace(/^#!?/,'').split(/[?#]/,1)[0]));
    function matches(value,prefix){
      const path=decodeURI(prefix);
      return path==='/'||value===path||value.startsWith(path+'/');
    }
    // Hash 路由代表当前内容。物理路径上的排除仍受保护，例如 /account/#/docs。
    const denied=denyPaths.some(prefix=>paths.some(value=>matches(value,prefix)));
    const pathBlocked=paths.includes('')||denied||
      allowPaths.length>0&&!allowPaths.some(prefix=>matches(paths.at(-1),prefix));
    return {host,rule,pathBlocked};
  }

  globalThis.FTSiteRules=Object.freeze({key,defaults,host,fromUrl,canIncludeSubdomains,normalize,resolve,policy});
})();
