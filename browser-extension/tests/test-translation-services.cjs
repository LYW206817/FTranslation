'use strict';
const test = require('node:test');
const assert = require('node:assert/strict');
require('../extension/core.js');
require('../extension/direct.js');
require('../extension/translation-services.js');
const S = globalThis.FTServices;
const sample = {protocol:'openai-compatible',name:'自建翻译',address:'https://api.example.test/v1',model:'translator'};
test('网页和划词共用服务，各场景均可选择 FT 账号通道，预留服务不可使用', () => {
  assert.deepEqual(S.choices('page').map(x=>x.id), ['microsoft','google','ft']);
  assert.deepEqual(S.choices('input').map(x=>x.id), ['microsoft','google','ft']);
  assert.deepEqual(S.choices('video').map(x=>x.id), ['microsoft','google','ft']);
  assert.deepEqual(S.choices('unknown'), []);
  for(const id of ['openai-compatible','deepl','toString','__proto__','foo','https://demo.test',null]) {
    assert.equal(S.resolve('video',id),null);
    assert.equal(FTDirect.known(id),false);
    assert.throws(()=>FTDirect.build(id,'en',['Demo']));
  }
  for(const scene of S.scenes)assert.equal(S.resolve(scene,'ft').channel,'account');
  assert.equal(FTDirect.known('ft'),false);
  assert.equal(S.resolve('page','google').channel,'direct');
});
test('配置格式、类型差异和边界校验不需要也不接受凭据', () => {
  const p = S.profile(sample);
  assert.deepEqual(p,sample);
  assert.equal(S.profile({...sample,model:''}),null);
  assert.equal(S.profile({...sample,protocol:'deepl',model:''}).model,'');
  for(const address of ['http://bad.test','https://user:pass@bad.test/','https://bad.test/?key=x',
      'https://bad.test/#secret','file:///tmp','data:demo','https://bad.test/path?','https://bad.test/#']) {
    assert.equal(S.profile({...sample,address}),null);
  }
  for(const wrong of [{key:'example'},{apiKey:'example'},{headers:{}},{protocol:'constructor'},
    {name:' '},{name:'谷歌翻译'},{name:'x'.repeat(37)},{model:'\n'},{name:'sk-test12345678901234567890123'}]) {
    assert.equal(S.profile({...sample,...wrong}),null);
  }
});
test('独立场景默认服务不串用，非法设置和重名配置被拒绝', () => {
  const a=S.defaults(), b=S.defaults();
  a.providers.video='ft';
  a.providers.input='google';
  a.profiles.push(sample);
  assert.notDeepEqual(a,b);
  assert.deepEqual(S.normalize(a),a);
  assert.equal(S.normalize({...a,profiles:[sample,sample]}),null);
  assert.equal(S.normalize({...a,theme:'url()'}),null);
  for(const page of ['deepl','自建翻译','__proto__',0]) {
    assert.equal(S.normalize({...a,providers:{...a.providers,page}}),null);
  }
  assert.equal(S.normalize({...a,apiKey:'example'}),null);
});
