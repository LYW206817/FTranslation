// 使用合成的 OCR 词框，不依赖图片、网络和字体。
const test=require('node:test');
const assert=require('node:assert/strict');
require('../extension/image-layout.js');
const {read,paragraphs,preferDetail}=globalThis.FTImageLayout;
const box=(text,x,y,width,height,confidence=94)=>({text,x,y,width,height,confidence});

test('空白较宽时逐栏读完标题和正文，保留每行定位框',()=>{
  const lines=[box('Title',10,10,650,32)];
  for(let i=0;i<3;i++){
    const x=10+i*240;
    lines.push(box('Heading '+i,x,80,166,20),box('Body '+i,x,170,200,14),box('continued.',x,190,168,14));
  }
  const output=paragraphs(lines,65);
  assert.deepEqual(output.map(row=>row.text),['Title','Heading 0','Body 0 continued.',
    'Heading 1','Body 1 continued.','Heading 2','Body 2 continued.']);
  assert.deepEqual(output[4].boxes,[{x:250,y:170,width:200,height:14},{x:250,y:190,width:168,height:14}]);
  const centered=paragraphs([box('Title',255,10,120,32),...lines.slice(1)],65);
  assert.deepEqual(centered.map(row=>row.text),output.map(row=>row.text));
});

test('紧邻的标题与小字另起段落，短尾行仍然属于上文',()=>{
  const output=paragraphs([box('Heading',0,0,120,25),box('The first sentence',0,28,180,14),
    box('continues.',0,47,83,12)],65);
  assert.deepEqual(output.map(row=>row.text),['Heading','The first sentence continues.']);
});

test('两行标题的短尾行不会被正文的较小行高拆开',()=>{
  const parts=paragraphs([box('A journey through the',45,92,181,13),box('forest',45,114,42,7),
    box('We walked all morning',45,136,211,9),box('to a lake in the woods',45,151,190,9),
    box('and came back at noon.',45,166,165,9)],65);
  assert.deepEqual(parts.map(row=>row.text),['A journey through the forest',
    'We walked all morning to a lake in the woods and came back at noon.']);
});

test('同一行里的大空隙按列拆分，低分行独立保留',()=>{
  const words=['5\t1\t1\t1\t1\t1\t10\t10\t50\t14\t96\tFirst','5\t1\t1\t1\t1\t2\t74\t10\t48\t14\t92\tpart',
    '5\t1\t1\t1\t1\t3\t200\t10\t70\t14\t90\tNext'].join('\n');
  const lines=read(words);
  assert.deepEqual(lines.map(line=>line.text),['First part','Next']);
  const groups=paragraphs([lines[0],box('error',10,30,52,14,20),box('Another line.',10,50,103,14)],65);
  assert.deepEqual(groups.map(l=>l.confidence),[94,20,94]);
  assert.deepEqual(paragraphs([],65),[]);
});

test('保留首次识别的完整内容，复扫质量提高时才替换',()=>{
  const rows=['One','Two','Three'].map((s,i)=>box(s,5,i*20,70,14,80));
  const revised=rows.map(row=>({...row,confidence:95}));
  assert.equal(preferDetail(rows,[revised[0]],65),false);
  assert.equal(preferDetail(rows,[],65),false);
  assert.equal(preferDetail(rows,rows.map(row=>({...row,confidence:55})),65),false);
  assert.equal(preferDetail(rows,revised,65),true);
  assert.equal(preferDetail(rows,[...rows,box('Four',5,60,70,14)],65),true);
  const main=box('Text '.repeat(24),0,60,300,14,81);
  const title=box('Lake',135,10,40,24,96);
  assert.equal(preferDetail([title,main],[{...main,confidence:98}],65),false);
});

test('单行、行数和识别结果大小继续受限',()=>{
  const start='5\t1\t1\t1\t';
  const row=(i,text)=>start+i+'\t1\t10\t10\t50\t14\t96\t'+text;
  assert.throws(()=>read(row(1,'x'.repeat(501))),/dense/);
  assert.throws(()=>read(Array.from({length:161},(_,i)=>row(i,'Hi')).join('\n')),/dense/);
  assert.throws(()=>read(' '.repeat(2000001)),/dense/);
});
