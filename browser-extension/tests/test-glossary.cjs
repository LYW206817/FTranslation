'use strict';
const test=require('node:test'),assert=require('node:assert/strict');
require('../extension/core.js');
require('../extension/glossary.js');
const G=globalThis.FTGlossary;

function rows(lines,raw,source='en'){
  const parsed=G.parse(source,raw);
  assert.ok(!parsed.error);
  return G.prepare(lines,{enabled:true,...parsed},source);
}
const en='Cold => 冷\nCold start => 冷启动\nCold start delay => 冷启动延迟\nAPI => 接口';
const zh='冷启动 => cold start\n冷启动延迟 => startup delay\n接口 => API';

test('同一位置长词优先，原文与标点原样保留，只有术语时不请求服务',()=>{
  const r=rows(['Cold start delay','Cold start!','Cold start & API 2.0','Cold start / Cold start','Cold'],en);
  assert.deepEqual(r.map(x=>x.local),['冷启动延迟','冷启动!','冷启动 & 接口 2.0','冷启动 / 冷启动','冷']);
  assert.deepEqual(r.map(x=>x.hits),[1,1,2,2,1]);
  assert.equal(r.some(x=>x.remote),false);
  assert.equal(rows(['冷启动接口'],zh,'zh')[0].local,'cold start API');
});

test('英文按单词边界且区分大小写，技术词和替换值只作文字处理',()=>{
  const plain=['Cold starter','cold start','myCold start','APIv2','OPENAPI','API_KEY','API7','áAPI','APÍ'];
  const result=rows(plain,'Cold start => 冷启动\nAPI => 接口');
  assert.deepEqual(result,plain.map(remote=>({remote,hits:0})));
  const [row]=rows(['Install Node.js, (beta) today.'],'Node.js => $&<示例>\n(beta) => ⟦1⟧');
  assert.equal(row.remote,'Install ⟦1⟧, ⟦2⟧ today.');
  assert.equal(row.restore('请安装 ⟦1⟧ 与 ⟦2⟧。'),'请安装 $&<示例> 与 ⟦1⟧。');
});

test('整句送译并按编号恢复，不依赖服务返回的语序',()=>{
  const [a,b]=rows(['The API reduces Cold start delay.','Cold start and Cold start are equal.'],en);
  assert.equal(a.remote,'The ⟦1⟧ reduces ⟦2⟧.');
  assert.equal(b.remote,'⟦3⟧ and ⟦4⟧ are equal.');
  assert.equal(a.restore('通过 ⟦2⟧ 衡量 ⟦1⟧。'),'通过冷启动延迟衡量接口。');
  assert.equal(b.restore('⟦ 3 ⟧ 和 ⟦4⟧ 相同。'),'冷启动和冷启动相同。');
  assert.equal(a.hits+b.hits,4);
  assert.equal(b.restore('⟦3⟧和⟦3⟧相同。'),null);
});

test('中译英能匹配连续中文，不改术语内的空格，必要时补上英文之间的空格',()=>{
  const [row]=rows(['这个接口能降低冷启动延迟，也能处理冷启动。'],zh,'zh');
  assert.equal(row.remote,'这个⟦1⟧能降低⟦2⟧，也能处理⟦3⟧。');
  assert.equal(row.restore('This⟦1⟧can reduce ⟦2⟧ and handle a ⟦3⟧.'),'This API can reduce startup delay and handle a cold start.');
  assert.equal(row.hits,3);
});

test('缺标、重复、损坏、错行和混入无术语行的标记一律不展示',()=>{
  const [a,b,c]=rows(['The API is ready.','A Cold start is normal.','An unaffected sentence.'],en);
  for(const bad of [null,undefined,'','漏掉标记','⟦1⟧⟦1⟧','⟦2⟧','⟦01⟧','⟦A⟧','⟦1⟧⟦XX','⟦1⟧⟧']){
    assert.equal(a.restore(bad),null);
  }
  assert.equal(c.restore('错行的 ⟦1⟧。'),null);
  assert.equal(c.restore('正常。'),'正常。');
  assert.equal(b.restore('⟦2⟧正常。'),'冷启动正常。');
  assert.equal(a.restore('⟦1⟧已准备好。'),'接口已准备好。');
});

test('原文自带占位外观时使用不同的标记，保留原文中的字面值',()=>{
  const [r]=rows(['See ⟦1⟧ for this API.'],en);
  assert.equal(r.remote,'See ⟦1⟧ for this ⟪1⟫.');
  assert.equal(r.restore('此 ⟪1⟫ 参见 ⟦1⟧。'),'此接口参见 ⟦1⟧。');
});

test('密集短词仍满足单行和批次预算并检查重复数量',()=>{
  const one='AI '.repeat(398)+'works.';
  const [a]=rows([one],'AI => 算法');
  assert.equal(one.length,1200);
  assert.equal(a.remote.length,1200);
  assert.equal(a.hits,398);
  assert.equal(a.restore(a.remote.slice(3)),null);
  assert.equal(a.restore(a.remote).match(/算法/g).length,398);
  assert.equal(a.restore(a.remote+'§0'),null);
  const lines=['AI '.repeat(265)+'one','AI '.repeat(265)+'two'];
  const batch=rows(lines,'AI => 智能');
  assert.ok(batch.reduce((n,r)=>n+r.remote.length,0)<=1600);
  assert.ok(batch.every(r=>!r.remote.includes('AI')&&!r.remote.includes('智能')));
});

test('停用、清空或语向无关时原文直接交由现有服务',()=>{
  const lines=['A Cold start.','API'];
  const untouched=lines.map(remote=>({remote,hits:0}));
  assert.deepEqual(G.prepare(lines,{enabled:false,entries:[['API','接口']]},'en'),untouched);
  assert.deepEqual(G.prepare(lines,{enabled:true,entries:[]},'en'),untouched);
  assert.deepEqual(rows(lines,zh,'zh'),untouched);
});
