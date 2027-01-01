'use strict';
const test=require('node:test');
const assert=require('node:assert/strict');
require('../extension/core.js');
const c=global.FTCore;
require('../extension/caption-data.js');
require('../extension/tiktok.js');
const tt=global.FTTikTok;
require('../extension/caption-timing.js');
const timing=global.FTCaptionTiming;
require('../extension/track-source.js');
test('扩展重载时旧页停止消息发送，其他通信错误继续交给调用方',async t=>{
  const runtime={id:'test',sendMessage:message=>Promise.resolve(message)};
  t.mock.method(runtime,'sendMessage',runtime.sendMessage);
  const previous=globalThis.chrome;
  globalThis.chrome={runtime};
  try{
    const message={op:'ended'};
    assert.equal(await c.sendContentMessage(message),message);
    assert.equal(runtime.sendMessage.mock.callCount(),1);
    runtime.id=undefined;
    assert.deepEqual(await c.sendContentMessage(message),{ok:false,error:'off'});
    assert.equal(runtime.sendMessage.mock.callCount(),1);
    runtime.id='test';
    runtime.sendMessage.mock.mockImplementationOnce(()=>{throw Error('Extension context invalidated.');});
    assert.deepEqual(await c.sendContentMessage(message),{ok:false,error:'off'});
    runtime.sendMessage.mock.mockImplementationOnce(()=>Promise.reject(Error('Extension context invalidated.')));
    assert.deepEqual(await c.sendContentMessage(message),{ok:false,error:'off'});
    runtime.sendMessage.mock.mockImplementationOnce(()=>Promise.reject(Error('message channel closed')));
    await assert.rejects(c.sendContentMessage(message),/message channel closed/);
  }finally{
    if(previous===undefined)delete globalThis.chrome;
    else globalThis.chrome=previous;
  }
});
test('译文缓存按条目和原译文长度淘汰，过大的译文可以显示但不存入复用缓存',()=>{
  const cache=c.translationCache(2,10);
  cache.set('a','one');
  cache.set('b','two');
  assert.equal(cache.get('a'),'one');
  cache.set('c','tri');
  assert.equal(cache.has('b'),false);
  cache.set('a','one two');
  assert.equal(cache.has('c'),false);
  assert.equal(cache.units,8);
  cache.set('long','unrepeatable');
  assert.equal(cache.has('long'),false);
  assert.equal(cache.get('a'),'one two');
  cache.clear();
  assert.deepEqual([cache.size,cache.units],[0,0]);
});
test('自动选轨区分音频和网站字幕偏好，英文原轨、人工字幕与地区版本都保留',()=>{
  const {choose}=global.FTTrackSource;
  const a={lang:'zh',locale:'zh-tw',asr:false},b={lang:'zh',locale:'zh-cn',original:true,asr:false};
  const ai={lang:'zh',locale:'zh',asr:true},en={lang:'en',locale:'en-us',asr:false};
  const list=[a,ai,b,{lang:'en',locale:'en',asr:true},en];
  assert.equal(choose(list,'auto'),en);
  assert.equal(choose([en,ai],'auto'),en);
  assert.equal(choose([ai,en],'auto'),en);
  assert.equal(choose([ai],'auto'),ai);
  assert.equal(choose(list,'auto','zh-CN'),b);
  assert.equal(choose(list,'auto','zh-TW'),a);
  assert.equal(choose(list,'zh','en'),b);
  assert.equal(choose(list,'en','zh-CN'),en);
  assert.equal(choose([a,b],'auto'),b);
  assert.equal(choose([a,{...b,original:false}],'zh').locale,'zh-cn');
  assert.equal(choose([en,ai],'auto','xx'),en);
});
test('缓冲区内低优先级预译有上限，预算和首个落点优先',()=>{
  const rows=Array.from({length:300},(_,i)=>({start:i*2,end:i*2+1.9,text:'Lesson '+i}));
  const ready=t=>Number(t.split(' ')[1])<=25;
  assert.equal(c.directBatch(rows,0,0,1,'en',ready).length,0);
  const extended=c.directBatch(rows,0,0,1,'en',ready,160);
  assert.equal(extended[0],'Lesson 26');
  assert.ok(extended.length<=8);
  assert.deepEqual(c.directBatch(rows,0,0,1,'en',t=>Number(t.split(' ')[1])<=60,500),[]);
  assert.equal(c.directBatch(rows,202,404,2,'en',()=>false,500)[0],'Lesson 202');
});
test('视频短暂故障可恢复，退避有界，硬拒绝和格式错误不重试',()=>{
  for(const reason of ['network','timeout','provider-temporary']){
    assert.equal(c.retryDelay(reason,1),500);
    assert.equal(c.retryDelay(reason,2),1500);
    assert.equal(c.retryDelay(reason,3),0);
  }
  for(const reason of ['limit','provider-denied','provider-http','format','bad','off'])
    assert.equal(c.retryDelay(reason,1),0);
});
test('site, resource path, video, direction and language identify the original track',()=>{
  const {candidate}=global.FTTrackSource;
  const id='sampleFT123',yt='https://www.youtube.com/api/timedtext?v='+id+'&lang=en';
  const read=url=>candidate({url,lang:'en-US'},'y',id);
  assert.equal(read(yt).url,yt);
  for(const url of [yt.replace('https:','http:'),yt.replace('www.','other.'),yt.replace('com','com.example.net'),
    yt.replace('123','124'),yt.replace('lang=en','lang=zh-CN'),yt+'&v='+id,yt+'&lang=zh',yt+'&tlang=zh',
    yt.replace('www.','user@www.'),yt.replace('.com/','.com:9000/'),yt.replace('timedtext','other'),yt+'#x'])
    assert.equal(read(url),null);
  const bili=url=>candidate({url,lang:'ai-zh'},'b','BVqa12345678');
  const valid='//aisubtitle.hdslb.com/bfs/subtitle/test.json';
  assert.equal(bili(valid).url,'https:'+valid);
  assert.equal(bili(valid).lang,'zh');
  for(const u of ['http:'+valid,valid.replace('bfs/','other/'),valid.replace('com','com.invalid'),valid.replace('/bfs/','/bfs/../')])
    assert.equal(bili(u),null);
});
test('oversize body is distinct from a real empty response; native fallback only accepts the latter',async()=>{
  const {body}=global.FTCaptionData;
  assert.equal(await body(new Response(''),32),'');
  assert.equal(await body(new Response('0123456789'),4),null);
  assert.equal(await body(new Response('abc',{headers:{'content-length':3000}}),40),null);
  assert.equal(await body(new Response('hello'),5),'hello');
});
test('caption formats and media-clock lookahead during silence',()=>{
  const parse=global.FTCaptionData.parse;
  const rows=[[4,6,'First line'],[10,11,'Last line']];
  const b={body:rows.map(([from,to,content])=>({from,to,content}))};
  const y={events:rows.map(([a,b,utf8])=>({tStartMs:a*1000,dDurationMs:(b-a)*1000,segs:[{utf8}]}))};
  assert.deepEqual(parse(JSON.stringify(b),true),rows);
  assert.deepEqual(parse(JSON.stringify(y),false),rows);
  assert.deepEqual(parse('WEBVTT\n\n00:04.000 --> 00:06.000\nFirst line\n\n00:10.000 --> 00:11.000\nLast line\n',false),rows);
  const line=c.normalize(rows);
  assert.equal(c.nextRow(line,0),0);
  assert.equal(c.nextRow(line,6.5),1);
  assert.equal(c.nextRow(line,12),2);
  assert.equal(c.find(line,6.5),-1);
  assert.deepEqual(c.directBatch(line,0,0,1,'en',()=>false),['First line','Last line']);
});
test('TikTok feed and detail authorization and plain VTT allowlist',()=>{
  assert.equal(c.locationKey('https://www.tiktok.com/@unit_test/video/1234567890123456789?foo=1'),'t/1234567890123456789');
  for(const p of ['/','/foryou','/en/foryou/','/following','/explore'])
    assert.equal(c.locationKey('https://www.tiktok.com'+p),'t/feed');
  assert.equal(c.locationKey('https://www.tiktok.com/@unit_test'),'');
  assert.ok(tt.permitted('https://v10-webapp.tiktok.com/xyz/video/tos/sub'));
  for(const u of ['http://v10-webapp.tiktok.com/video/tos/a','https://v10-webapp.tiktok.com.evil.invalid/video/tos/a','https://u@v10-webapp.tiktok.com/video/tos/a','https://v10-webapp.tiktok.com/media/clip'])assert.equal(tt.permitted(u),false);
  const a={url:'a',original:false,lang:'zh-hans'},b={url:'b',original:true,lang:'en'};
  assert.deepEqual(tt.choose([a,b],'en'),{target:a,original:b,lang:'en'});
  assert.deepEqual(tt.choose([a,b],'auto'),{target:a,original:b,lang:'en'});
  assert.ok(tt.choose([a,b],'zh').wrong);
  assert.ok(!tt.choose([a,{...b,original:false}],'en').original);
  assert.deepEqual(tt.choose([a,{...b,original:false}],'auto','EN_us'),
    {target:a,original:{...b,original:false},lang:'en'});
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
test('official batches preserve citations which resemble ordinary sequence markers',()=>{
  const input=['Alpha [01] and [12]','Beta [1]'];
  assert.equal(c.numbered(input),'[0000001] Alpha [01] and [12]\n\n[0000002] Beta [1]');
  assert.deepEqual(c.split('［0000001］甲 [01] 和 [12] [0000002] 乙 [1]',2,input),['甲 [01] 和 [12]','乙 [1]']);
  assert.equal(c.split('[0000002] 乙 [1] [0000001] 甲 [01]',2,input),null);
  assert.equal(c.split('[0000001] 甲 [01] [0000002] 乙 [1] [0000003] 丙',2,input),null);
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
test('automatic word fragments merge while authored timing and intentional pauses survive',()=>{
  const rows=[[0,.52,'When we'],[.53,2.1,'learn together.'],[2.2,3,'Wait.'],[3,4.8,'Now go.'],[6,7,'A break']];
  assert.deepEqual(timing.track(rows),{rows:c.normalize(rows),speech:false});
  const merged=timing.track(rows.map(r=>[...r,true]));
  assert.ok(merged.speech);
  assert.deepEqual(merged.rows,c.normalize([[0,2.1,'When we learn together.'],...rows.slice(2)]));
  assert.equal(c.find(merged.rows,5.5),-1);
  assert.ok(timing.matches('the old room When we learn','When we learn together.',true));
  assert.ok(!timing.matches('it','it is different',true));
  assert.ok(!timing.matches('replaced words','another sentence',true));
  const a='Room 101 is ready for the meeting.',b='It is room 102.';
  assert.ok(timing.follows('the meeting. It',a,b));
  assert.ok(timing.follows('It',a,b));
  assert.ok(!timing.follows('some other words It',a,b));
  assert.ok(!timing.follows('the meeting.',a,b));
  assert.ok(!timing.follows('We',a,b));
});
test('rollover removes only a verbatim tail, including auto captions without punctuation',()=>{
  const t={};
  for(const suffix of ['meeting.','meeting']){
    t.rolling=null;
    const old='Room 101 is ready for the morning '+suffix;
    assert.equal(timing.rollingLine(t,old,10),old);
    assert.equal(timing.rollingLine(t,'',45),'');
    assert.equal(timing.rollingLine(t,'morning '+suffix+' Room 102',135),'Room 102');
    assert.equal(timing.rollingLine(t,'morning '+suffix+' Room 102 is',180),'Room 102 is');
    assert.equal(timing.rollingLine(t,'Room 102 is ready',340),'Room 102 is ready');
  }
  const raw='today we meet at home';
  timing.rollingLine(t,raw,1500);
  assert.equal(timing.rollingLine(t,raw+' again',1660),raw+' again');
  assert.equal(timing.rollingLine(t,'at home again we meet',2320),'at home again we meet');
});
test('a translated prefix works for one growing line only, never a seek or another number',()=>{
  const recent={line:'Room 101',out:'甲',ready:1,move:2};
  const t={cache:new Map(),recent:[recent],move:2};
  assert.equal(timing.currentTranslation(t,'Room 101 is ready',1.4),recent);
  assert.equal(timing.currentTranslation(t,'Room 102 is ready',1.4),null);
  assert.ok(timing.waitForWords(t,'Room 101 is ready',1.16));
  assert.ok(!timing.waitForWords(t,'Room 101 is ready.',1.16));
  assert.ok(!timing.waitForWords(t,'Room 102 is ready',1.16));
  const more={...t,recent:[{...recent,line:'Room 101 is ready for'}]};
  assert.ok(timing.waitForWords(more,'Room 101 is ready for the morning',1.59));
  assert.ok(!timing.waitForWords(more,'Room 101 is ready for the morning meeting',1.64));
  assert.ok(!timing.waitForWords(more,'Room 101 is ready for the morning.',1.59));
  assert.ok(!timing.waitForWords(more,'Room 101 is ready for the morning',2.1));
  t.move++;
  assert.equal(timing.currentTranslation(t,'Room 101 is ready',1.4),null);
});
test('temporary span gaps do not erase a pair, genuine gaps and discontinuities do',()=>{
  const t={direct:true,video:{},rows:[{start:0,end:1},{start:1.2,end:2}]};
  const prev=timing.present(t,.76,1000,'first','甲',0,false);
  assert.equal(timing.present(t,.84,1080,'','',-1,false),prev);
  assert.equal(timing.present(t,1.08,1320,'','',-1,false),prev);
  assert.equal(timing.present(t,1.217,1457,'','',-1,false),prev);
  assert.equal(timing.present(t,1.29,1530,'','',-1,false),null);
  assert.equal(timing.present(t,1.9,2140,'','',-1,false),null);
  const tiktok={...t,kind:'vtt'};
  timing.present(tiktok,.95,2500,'first','甲',0,false);
  assert.equal(timing.present(tiktok,1.02,2570,'','',-1,false),null);
  for(const field of ['seeking','ended']){
    timing.present(t,.95,3000,'first','甲',0,false);
    t.video[field]=true;
    assert.equal(timing.present(t,1.02,3070,'','',-1,false),null);
    t.video[field]=false;
  }
});
