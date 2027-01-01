/* 弹窗和后台共享服务能力。预留的协议只有配置格式，不参与授权、请求或自动降级。 */
(() => {
  'use strict';
  const key='ftPopupPreferences';
  const readingKey='ftReadingDefaults';
  const reading=value=>({scope:value?.scope==='all'?'all':'main',display:value?.display==='target'?'target':'dual'});
  const scenes=Object.freeze(['page','input','video']);
  const catalog=[
    {id:'microsoft',name:'微软翻译',channel:'direct',scenes},
    {id:'google',name:'谷歌翻译',channel:'direct',scenes},
    {id:'ft',name:'FT 官方翻译',channel:'account',scenes}
  ];
  const protocols=Object.freeze([
    {id:'openai-compatible',name:'OpenAI 兼容接口',requiresModel:true},
    {id:'deepl',name:'DeepL API',requiresModel:false}
  ]);
  function choices(scene){
    return catalog.filter(item=>item.scenes.includes(scene) &&
      (item.channel==='account'||FTDirect.known(item.id)));
  }
  const resolve=(scene,id)=>choices(scene).find(item=>item.id===id)||null;
  // 自动向第三方发送字幕需要当前账号单独同意。旧版未署名的授权不自动继承。
  const videoRuleKey=(owner,site)=>owner&&['y','b','t'].includes(site)?'ftVideoAuto.'+owner+'.'+site:'';
  const defaults=()=>({providers:{page:'microsoft',input:'microsoft',video:'microsoft'},theme:'system',profiles:[]});
  const fields=(record,keys)=>record && typeof record==='object' && !Array.isArray(record) &&
    Object.keys(record).length===keys.length && keys.every(key=>Object.hasOwn(record,key));
  function text(value,max){
    if(typeof value!=='string'||value.length>max||/[\u0000-\u001f\u007f]|(?:sk-|Bearer\s)[a-z\d_-]{12,}/i.test(value))return '';
    return value.trim();
  }
  function profile(data){
    if(!fields(data,['protocol','name','address','model']))return null;
    const spec=protocols.find(item=>item.id===data.protocol);
    const name=text(data.name,36),model=text(data.model,96),raw=text(data.address,250);
    if(!spec||!name||catalog.some(item=>item.name===name)||
      (spec.requiresModel?!model:data.model!==''))return null;
    if(!/^https:\/\//i.test(raw)||/[\s?#@\\]/.test(raw))return null;
    let url;
    try{url=new URL(raw);}catch{return null;}
    if(!url.hostname||url.username||url.password||url.href.length>250)return null;
    return {protocol:spec.id,name,address:url.href,model};
  }
  function normalize(data){
    if(!fields(data,['providers','theme','profiles'])||!fields(data.providers,scenes)||
      !['system','light','dark'].includes(data.theme)||!Array.isArray(data.profiles))return null;
    const providers={};
    for(const scene of scenes){
      const entry=resolve(scene,data.providers[scene]);
      if(!entry)return null;
      providers[scene]=entry.id;
    }
    const profiles=[],names=new Set();
    for(const raw of data.profiles){
      const item=profile(raw);
      if(!item||names.has(item.name.toLowerCase()))return null;
      names.add(item.name.toLowerCase());
      profiles.push(item);
    }
    return {providers,theme:data.theme,profiles};
  }
  globalThis.FTServices=Object.freeze({key,readingKey,reading,scenes,protocols,choices,resolve,defaults,profile,normalize,videoRuleKey});
})();
