'use strict';
const test=require('node:test'),assert=require('node:assert/strict');
require('../extension/core.js');
require('../extension/direct.js');
const D=globalThis.FTDirect,C=globalThis.FTCore;
test('固定服务、真实客户端标签、POST 正文、禁用凭证和跳转',()=>{
  const lines=['Coffee & tea 3+2','Morning % coffee?'];
  for(const provider of ['microsoft','google']){
    const {url,init}=D.build(provider,'en',lines),u=new URL(url);
    assert.equal(init.credentials,'omit');assert.equal(init.redirect,'error');
    assert.equal(init.cache,'no-store');assert.equal(init.referrerPolicy,'no-referrer');assert.equal(init.method,'POST');
    assert.deepEqual(Object.keys(init.headers),['Content-Type']);
    assert.equal(url.includes('coffee'),false);assert.equal(u.protocol,'https:');
    if(provider==='google'){
      assert.equal(u.host,'translate.googleapis.com');assert.equal(u.searchParams.get('client'),'ft-translation');
      assert.deepEqual(init.body.getAll('q'),lines);
    } else {
      assert.equal(u.host,'edge.microsoft.com');assert.deepEqual(JSON.parse(init.body),lines);
    }
    assert.equal(D.build(provider,'zh',lines).to,'en');
  }
  for(const bad of ['unknown','ft','http://127.0.0.1','google-free','constructor','__proto__'])assert.throws(()=>D.build(bad,'en',lines));
});
test('数组严格对齐，无需编号或换行分隔，缺项与语向不符停发',()=>{
  const s=['火车','火车票'];
  assert.deepEqual(D.parse('google',s,2,'zh-CN'),s);
  for(const reply of [[],['a','b','c'],['a',''],['a',null],null,{},[3,42]])assert.equal(D.parse('google',reply,2,'zh-CN'),null);
  const a=s.map(text=>({translations:[{text,to:'zh-Hans'}]}));
  assert.deepEqual(D.parse('microsoft',a,2,'zh-Hans'),s);
  assert.equal(D.parse('microsoft',a,2,'en'),null);
  assert.equal(D.parse('microsoft',s,2,'zh-Hans'),null);
  const partial=[a[0],{translations:[]},a[1]];
  assert.deepEqual(D.parse('microsoft',partial,3,'zh-Hans',true),['火车',null,'火车票']);
  assert.equal(D.parse('microsoft',partial.slice(1),3,'zh-Hans',true),null);
});
test('两个直连服务区分源和目标，自动识别逐项解析',()=>{
  const lines=['La gare ouvre demain.'];
  const google=new URL(D.build('google','fr',lines,'ja').url).searchParams;
  assert.equal(google.get('sl'),'fr');
  assert.equal(google.get('tl'),'ja');
  const microsoft=new URL(D.build('microsoft','auto',lines,'de').url).searchParams;
  assert.equal(microsoft.has('from'),false);
  assert.equal(microsoft.get('to'),'de');
  assert.deepEqual(D.parse('google',[['Der Bahnhof öffnet morgen.','fr']],1,'de',false,'auto'),
    ['Der Bahnhof öffnet morgen.']);
  assert.equal(D.parse('google',[['Der Bahnhof öffnet morgen.','fr']],1,'de'),null);
  assert.equal(D.parse('google',[['Der Bahnhof öffnet morgen.','invalid code']],1,'de',false,'auto'),null);
  assert.deepEqual(C.pair('zh'),{source:'zh',target:'en'});
  assert.equal(C.pair('en','en'),null);
  assert.equal(C.pair('en','constructor'),null);
  assert.equal(C.language('駅に行きます。'),'ja');
  assert.equal(C.matchesSource('La gare ouvre demain.','fr'),true);
});
test('完整服务语种目录按提供商隔离，并保留语言变体和旧语向',()=>{
  for(const role of ['source','target']){
    assert.equal(C.languageOptions('google',role).length,249);
    assert.equal(C.languageOptions('microsoft',role).length,156);
    assert.equal(C.languageOptions(undefined,role).length,268);
  }
  assert.equal(C.languageOfTag('ZH_hant_TW'),'zh-Hant');
  assert.deepEqual(C.pair('zh-Hant'),{source:'zh-Hant',target:'en'});
  assert.equal(C.languageOfTag('iw-IL'),'he');
  assert.equal(C.languageOfTag('pt-pt'),'pt-PT');
  assert.equal(C.languageOfTag('es_MX'),'es-MX');
  assert.equal(C.languageOfTag('sr-Latn-RS'),'sr-Latn');
  assert.equal(C.languageOfTag('zh-yue'),'yue');
  assert.equal(C.languageOfTag('x-madeup'),'');
  const line=['The library opens today.'];
  assert.equal(new URL(D.build('google','zh-Hant',['這是測試。'],'en').url).searchParams.get('sl'),'zh-TW');
  assert.equal(D.build('google','en',line,'he').to,'iw');
  assert.equal(D.build('microsoft','en',line,'tlh-Latn').to,'tlh-Latn');
  assert.equal(D.build('microsoft','en',line,'es-MX').to,'es-MX');
  assert.equal(D.build('google','en',line,'kmr').to,'ku');
  assert.equal(D.build('microsoft','en',line,'kmr').to,'kmr');
  assert.equal(D.build('google','en',line,'ckb').to,'ckb');
  assert.equal(D.build('microsoft','en',line,'ckb').to,'ku');
  assert.equal(C.languageOfTag('ku'),'');
  assert.throws(()=>D.build('google','en',line,'mn-Mong'));
  assert.throws(()=>D.build('microsoft','en',line,'br'));
  assert.equal(C.supportsPair('google','auto','zh'),true);
  assert.equal(C.supportsPair('ft','auto','zh'),false);
  assert.equal(C.matchesSource('د کتابتون دروازه','ps'),true);
  assert.equal(C.matchesSource('Η βιβλιοθήκη είναι ανοιχτή.','el'),true);
  assert.equal(C.matchesSource('ꯃꯩꯇꯩꯂꯣꯟ','mni'),true);
});
test('同语种的旧代码、标准别名和厂商发送代码共用一个语言项',()=>{
  const lines=['The library opens today.'];
  for(const [code,alias,label] of [['lg','lug','卢干达语'],['ny','nya','齐切瓦语'],['rn','run','隆迪语']]){
    assert.equal(C.languageOfTag(alias),code);
    assert.equal(C.languageLabel(alias),label);
    assert.deepEqual(C.pair(alias,'en'),{source:code,target:'en'});
    assert.equal(C.pair(code,alias),null);
    assert.equal(D.build('google','en',lines,alias).to,code);
    assert.equal(D.build('microsoft','en',lines,code).to,alias);
    const from=new URL(D.build('microsoft',alias,lines,'en').url).searchParams;
    assert.equal(from.get('from'),alias);
  }
  assert.equal(C.languageOfTag('fre-CA'),'fr-CA');
  assert.equal(C.languageOfTag('lug-UG'),'lg');
  assert.equal(C.languageOfTag('ku-Latn'),'');
  for(const provider of ['google','microsoft']){
    assert.ok(C.languageOptions(provider).some(([code])=>code==='lg'));
    assert.ok(C.languageOptions(provider).every(([code,entry])=>/\p{Script=Han}/u.test(entry.label)),provider);
  }
});
test('短轨合并、在途复用、长片限制预取和批量上限',()=>{
  const make=(n,step)=>Array.from({length:n},(_,i)=>({start:i*step,end:i*step+1,text:'Walk to the bridge '+i}));
  const q=make(12,10);q[2].text=q[1].text;
  const seen=new Set(),get=(rows,rate=1)=>C.directBatch(rows,0,0,rate,'en',s=>seen.has(s));
  const first=get(q);
  assert.equal(first.length,8);assert.equal(new Set(first).size,8);
  first.forEach(s=>seen.add(s));assert.equal(get(q).length,3);
  get(q).forEach(s=>seen.add(s));assert.equal(get(q).length,0);
  seen.clear();
  const long=make(500,10);
  assert.equal(get(long).length,3);assert.equal(get(long,2).length,6);
  const huge=q.map((v,i)=>({...v,text:'Some words'.repeat(33)+i}));
  assert.ok(get(huge).join('').length<=1600);
});
test('中途点击先译当前句与后文，短片补开头且去重，长片不补整段历史',()=>{
  const rows=Array.from({length:10},(_,i)=>({start:4*i,end:4*i+3,text:'The train station '+i}));
  const run=(list,seen=[])=>C.directBatch(list,7,28,1,'en',s=>seen.includes(s));
  const first=run(rows);
  assert.deepEqual(first,[7,8,9,0,1,2,3,4].map(i=>rows[i].text));
  assert.deepEqual(run(rows,first),[rows[5].text,rows[6].text]);
  const long=rows.map(v=>({...v}));long[9].end=151;
  assert.deepEqual(run(long),rows.slice(7).map(v=>v.text));
  assert.deepEqual(C.directBatch(rows,-1,0,1,'en',()=>false),[]);
});
test('明确的普通页面边界',()=>{
  for(const url of ['file:///C:/test','chrome://settings','javascript:alert(1)','data:,hello','https://secret@ex.test/','https://chromewebstore.google.com/'])assert.equal(C.pageKey(url),'');
  assert.notEqual(C.pageKey('https://abc.test/1'),C.pageKey('https://abc.test/2'));
  assert.notEqual(C.pageKey('https://abc.test/1'),C.pageKey('https://abc.test/1#next'));
  assert.equal(C.pageKey('https://abc.test/1',true),C.pageKey('https://abc.test/1#next',true));
  for(const suffix of ['#/next','#!/next','?item=2']){
    assert.notEqual(C.pageKey('https://abc.test/1',true),C.pageKey('https://abc.test/1'+suffix,true));
  }
});
