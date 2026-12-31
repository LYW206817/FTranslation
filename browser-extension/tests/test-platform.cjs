'use strict';
const test=require('node:test');
const assert=require('node:assert/strict');
require('../extension/core.js');
require('../extension/caption-data.js');
require('../extension/caption-timing.js');
require('../extension/caption-pair.js');
require('../extension/track-source.js');
const {align,companion}=global.FTCaptionPair;
const C=global.FTCore;
const cue=(start,end,text)=>({start,end,text});
const src=(a,b)=>cue(a,b,'A room is ready.');
const dst=(a,b)=>cue(a,b,'房间已备好。');

test('仅对字幕文本做单次转义还原，非 XML/字幕标记原样保留',()=>{
  const raw='It&#x27;s &quot;safe&quot; &lt;img&gt; &amp;lt; &#0; &#55296; &#x110000;';
  assert.equal(FTCaptionData.vtt('WEBVTT\n\n00:00.000 --> 00:02.000\n'+raw)[0].text,
    'It\'s "safe" <img> &lt; &#0; &#55296; &#x110000;');
  assert.equal(FTCaptionData.parse({events:[{tStartMs:0,dDurationMs:1000,segs:[{utf8:raw}]}]},false)[0][2],raw);
});

test('迟来的翻译不在句末闪现，暂停、回看、已显示和预译短句不受影响',()=>{
  const t={kind:'catalog',direct:true,rows:[src(0,2),src(1.85,3)],video:{paused:false,playbackRate:2}};
  const emit=(at,out='',idx=0)=>FTCaptionTiming.present(t,at,at*1000,'Ready',out,idx,false);
  assert.equal(emit(1.2).target,'');
  assert.equal(emit(1.6,'好').target,'');
  assert.equal(emit(1.81,'好').target,'');
  t.video.paused=true;
  assert.equal(emit(1.82,'好').target,'好');
  t.video.paused=false;
  assert.equal(emit(1.83,'好').target,'好');
  t.lastPaint=null;
  assert.equal(emit(1.84,'好').target,'好');
  t.lastPaint=null;
  emit(1.2);
  assert.equal(emit(1.45,'好').target,'好');
  assert.equal(emit(1.84,'好').target,'好');
  emit(1.84);
  assert.equal(emit(1.86,'',1).index,1);
  t.video.playbackRate=1;
  assert.equal(emit(2.974,'好',1).target,'');
  assert.equal(emit(2.981,'好',1).target,'');
  t.lastPaint=null;
  assert.equal(emit(2.981,'好',1).target,'好');
});

test('同一站点只接受真实简中对轨，优先人工轨，排除来源重复和自动派生',()=>{
  const from={url:'a',locale:'en',lang:'en'};
  const main={url:'b',locale:'zh-cn',lang:'zh',asr:false};
  const auto={...main,asr:true,url:'c'};
  const tw={...main,url:'d',locale:'zh-tw'};
  const repeated={...main,url:'a'};
  assert.equal(companion([tw,repeated,auto],from,false),undefined);
  assert.equal(companion([tw,repeated,auto],from,true),auto);
  assert.equal(companion([tw,repeated,auto,main],from,true),main);
  assert.equal(companion([main,from],main,false),from);
  assert.equal(companion([main],{lang:'en'},false),undefined);
  const target=url=>global.FTTrackSource.candidate({lang:'zh-CN',url},'y','sampleFT123');
  const base='https://www.youtube.com/api/timedtext?v=sampleFT123&lang=zh-CN';
  assert.ok(!target(base+'&tlang=en'));
  assert.ok(!target(base.replace('123','124')));
  assert.ok(!target(base+'&v=sampleFT123'));
  assert.ok(!target(base.replace('www.youtube.com','example.net')));
  assert.ok(target(base+'&kind=asr').asr);
});

test('条数相同但时码漂移不复用，轻微偏差仍能匹配',()=>{
  const rows=[src(0,2),src(2,4),src(4,6)];
  assert.equal(align(rows,[dst(.8,2.8),dst(2.8,4.8),dst(4.8,6.8)],'en').count,0);
  assert.equal(align(rows,[dst(.1,1.9),dst(2,4.01),dst(4.02,6.1)],'en').count,3);
  assert.equal(align([src(0,4)],[dst(.45,4.45)],'en',true).count,0);
  assert.equal(align([src(0,4)],[dst(.45,4.45)],'en',false).count,1);
  assert.equal(align([src(0,.5)],[dst(.3,.8)],'en').count,0);
});

test('同一句只有一端多留停顿可复用，不能挤占相邻对白或把短语拉成长句',()=>{
  const rows=[src(0,2),src(2.04,4),src(4.72,7.72)];
  const extra=[dst(0,1.87),dst(1.87,4.85),dst(4.86,7.72)];
  assert.equal(align(rows,extra,'en',true).byIndex[1],'房间已备好。');
  assert.equal(align([src(0,3.4)],[dst(0,4.2)],'en').count,1);
  assert.equal(align([src(1,3.8)],[dst(.25,3.824)],'en').count,1);
  assert.equal(align([src(1,3.8)],[dst(1.75,3.824)],'en').count,1);
  assert.equal(align([src(0,2),src(2.05,4)],[dst(0,2.8)],'en').count,0);
  assert.equal(align([src(0,2.8)],[dst(0,2),dst(2.01,5)],'en').count,0);
  assert.equal(align([src(0,1)],[dst(0,1.8)],'en').count,0);
  assert.equal(align([src(0,2)],[dst(.61,2.61)],'en').count,0);
  assert.equal(align([src(0,4)],[dst(0,5.2)],'en').count,0);
  assert.equal(align([src(0,3.4)],[dst(0,4.2),dst(0,4.2)],'en').count,0);
});

test('一拆多、多合一、反向翻译和时间轴空洞分别处理',()=>{
  const a=[src(0,3),src(3,4),src(4,6),src(9,12)];
  const b=[cue(0,1,'第一段'),cue(1,2,'第二段'),cue(2,3,'第三段'),cue(3,6,'共同译句')];
  const out=align(a,b,'en');
  assert.equal(out.count,3);
  assert.equal(out.groups,2);
  assert.equal(out.split,2);
  assert.equal(out.byIndex[0],'第一段第二段第三段');
  assert.equal(out.byIndex[1],out.byIndex[2]);
  assert.equal(out.byIndex[3],undefined);
  assert.equal(align([dst(0,4)],[src(0,2),src(2,4)],'zh').byIndex[0],'A room is ready. A room is ready.');
  assert.equal(align([src(0,5)],[dst(0,1),dst(4,5)],'en').count,0);
  assert.equal(align([src(0,4)],[dst(0,3.9),dst(0,3.9)],'en').count,0);
});

test('错误语种、混排、疑似重复和超长字幕不会挤掉正常补译',()=>{
  const source=[src(0,2),dst(2,4),src(4,6),src(6,8)];
  const target=[src(0,2),dst(2,4),cue(4,6,'あの人'),cue(6,8,'字'.repeat(190))];
  assert.equal(align(source,target,'en').count,0);
  assert.equal(align([],target,'en').count,0);
  assert.equal(align(source,[],'en').count,0);
});

test('重复原句按位置取不同译文，只有缺失的那次参与去重',()=>{
  const rows=[src(0,2),src(2,4),src(4,6)];
  const {byIndex}=align(rows,[cue(0,2,'房间好了'),cue(4,6,'会议室准备好了')],'en');
  assert.deepEqual([byIndex[0],byIndex[1],byIndex[2]],['房间好了',undefined,'会议室准备好了']);
  const batch=C.directBatch(rows,0,0,1,'en',(_,i)=>byIndex[i]);
  assert.deepEqual(batch,['A room is ready.']);
});

test('整轨索引不受 128 项在线缓存限制，重叠异常不会无限扫描',()=>{
  const many=Array.from({length:15000},(_,i)=>src(i*2,i*2+1.8));
  const targets=many.map((r,i)=>cue(r.start,r.end,'译句 '+i));
  const pairs=align(many,targets,'en');
  assert.equal(pairs.count,15000);
  assert.equal(pairs.byIndex.at(-1),'译句 14999');
  assert.equal(align(many,[...targets].map(()=>dst(0,2)),'en').count,0);
});
