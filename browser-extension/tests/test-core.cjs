'use strict';
const test=require('node:test');
const assert=require('node:assert/strict');
require('../extension/core.js');
const c=global.FTCore;
require('../extension/tiktok.js');
const tt=global.FTTikTok;
test('TikTok detail authorization and plain VTT allowlist',()=>{
  assert.equal(c.locationKey('https://www.tiktok.com/@unit_test/video/1234567890123456789?foo=1'),'t/1234567890123456789');
  assert.equal(c.locationKey('https://www.tiktok.com/foryou'),'');
  assert.equal(c.locationKey('https://www.tiktok.com/@unit_test'),'');
  assert.ok(tt.permitted('https://v10-webapp.tiktok.com/xyz/video/tos/sub'));
  for(const u of ['http://v10-webapp.tiktok.com/video/tos/a','https://v10-webapp.tiktok.com.evil.invalid/video/tos/a','https://u@v10-webapp.tiktok.com/video/tos/a','https://v10-webapp.tiktok.com/media/clip'])assert.equal(tt.permitted(u),false);
  const a={url:'a',original:false,lang:'zh-hans'},b={url:'b',original:true,lang:'en'};
  assert.deepEqual(tt.choose([a,b],'en'),{target:a,original:b});
  assert.ok(tt.choose([a,b],'zh').wrong);
  assert.ok(!tt.choose([a,{...b,original:false}],'en').original);
});
test('TikTok VTT only, cue settings, notes, malformed times and independently timed translations',()=>{
  const a=tt.parse('\ufeffWEBVTT\r\n\r\nNOTE skip\r\n\r\nk1\r\n00:00:00.100 --> 00:00:03.005 align:start\r\n<i>Test</i> &amp; demo\r\n\r\n00:63.000 --> 01:10.000\r\ninvalid');
  assert.deepEqual(a,[{start:.1,end:3.005,text:'Test & demo'}]);
  assert.equal(tt.parse('invalid text').length,0);
  const b=tt.parse('WEBVTT\n\n00:00.120 --> 00:01.250\n甲\n\n00:01.250 --> 00:03.000\n乙');
  assert.equal(c.find(a,1.5),0);assert.equal(c.find(b,1.5),1);
  assert.equal(c.find(b,.1),-1);
});
test('Bilibili pair cap for model alignment',()=>{
  const q=Array.from({length:8},(_,i)=>({start:i*2,end:i*2+2,text:'Example '+i}));
  assert.deepEqual(c.batch(q,0,0,2,'en',()=>false,2),['Example 0','Example 1']);
});
const rows=c.normalize([[3,6,'Another cue'],[0,3,'One cue'],[4,5,'Overlap'],[4,5,'Overlap'],[2,1,'invalid'],[-1,1,'early'],[8,9,'ok'],[1,NaN,'bad']]);
test('bounds, overlaps, gaps and exact cuts',()=>{
  assert.equal(rows.length,4);
  assert.deepEqual([0,2.999,3,4,5,6,7.9,8,9].map(t=>c.find(rows,t)),[0,0,1,2,1,-1,-1,3,-1]);
});
test('normalization and default deny on non-video pages',()=>{
  assert.equal(c.locationKey('https://www.bilibili.com/video/BV123X?p=02&spm=abc'),'b/BV123X/2');
  assert.notEqual(c.locationKey('https://www.bilibili.com/video/BV123X?p=2'),c.locationKey('https://www.bilibili.com/video/BV123X/'));
  for(const s of ['https://www.youtube.com.example/watch?v=abcd1234567','https://www.youtube.com/','https://www.bilibili.com/video/','http://www.bilibili.com/video/av123/','https://www.youtube.com:9444/watch?v=abcd1234567']) assert.equal(c.locationKey(s),'');
});
test('translation fencing rejects swaps, missing, extra or empty translations',()=>{
  assert.equal(c.numbered(['alpha','beta']),'[01] alpha\n\n[02] beta');
  assert.deepEqual(c.split('[01] 第一行\n[02] 第二行',2),['第一行','第二行']);
  assert.deepEqual(c.split('[01] 第一行 [02] 第二行',2),['第一行','第二行']);
  assert.deepEqual(c.split('［01］ 第一行\n ［02］\n第二行',2),['第一行','第二行']);
  assert.equal(c.split('说明 [01] 第一行 [02] 第二行',2),null);
  assert.equal(c.split('[01] 第一行 [02] 第二行 [12] 第三行',2),null);
  for(const t of ['[02] a\n[01] b','[01] a','[01] a\n[02]   ','[01] a\n[02] b\n[03] c','[01] a [02] c\n[02] b','[01] a\n[01] b']) assert.equal(c.split(t,2),null);
  assert.deepEqual(c.split('单行',1),['单行']);
});
test('group of four, bounded time, exclude cached/duplicate or wrong direction',()=>{
  const q=Array.from({length:12},(_,i)=>({start:i*3,end:i*3+2,text:'Group '+i}));
  q[1].text=q[2].text;q[3].text='中文示例';
  assert.deepEqual(c.batch(q,0,0,1,'en',s=>s==='Group 0'),['Group 2','Group 4','Group 5']);
  assert.deepEqual(c.batch(q,0,0,2,'en',s=>s==='Group 0'),['Group 2','Group 4','Group 5','Group 6']);
  assert.deepEqual(c.batch(q,3,9,2,'zh',()=>false),['中文示例']);
});
test('panel time and source policy',()=>{
  assert.deepEqual(['0:12','01:02:03','12:61','2','n/a'].map(c.panelTime),[12,3723,-1,-1,-1]);
  assert.ok(!c.isLine('登录可享完整字幕'));
  assert.ok(!c.isLine('a'.repeat(361)));
  assert.equal(c.language('今天一起来测试 Chrome。'),'zh');
  assert.equal(c.language('Try another line.'),'en');
});
