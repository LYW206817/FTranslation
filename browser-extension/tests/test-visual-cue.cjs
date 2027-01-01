'use strict';
const test=require('node:test');
const assert=require('node:assert/strict');
require('../extension/visual-cue.js');
const {create,observe}=globalThis.FTVisualCue;
const line=(text,confidence=96,y=12,x=12)=>({text,confidence,y,x,width:180,height:24});

test('an animated sentence releases only after its final visible word',()=>{
  const cue=create('It was very strange and very funny.');
  const centered=text=>({...line(text,96,12,210-text.length*8),width:text.length*16});
  for(const text of ['It','was','very','strange','and','very'])assert.equal(observe(cue,[centered(text)]),false);
  assert.equal(observe(cue,[centered('funny')]),true);
});

test('a suffix, a skipped word or an uncertain reading cannot release the translation',()=>{
  const cue=create('The garden opens at sunrise.');
  assert.equal(observe(cue,[line('opens at sunrise')]),false);
  assert.equal(observe(cue,[line('The garden')]),false);
  assert.equal(observe(cue,[line('at sunrise')]),false);
  assert.equal(observe(cue,[line('opens at sunrise',84)]),false);
  assert.equal(observe(cue,[line('garden opens')]),false);
  assert.equal(observe(cue,[line('at sunrise')]),true);
});

test('the end of a stale word sequence cannot confirm the whole sentence',()=>{
  const cue=create('You found a great answer.');
  assert.equal(observe(cue,[line('You found')],0),false);
  assert.equal(observe(cue,[line('a great answer')],2500),false);
  assert.equal(observe(cue,[line('You found a great answer.')],2750),true);
});

test('sampling the same rendered word twice does not count it twice',()=>{
  const cue=create('Go go now');
  assert.equal(observe(cue,[line('Go')]),false);
  assert.equal(observe(cue,[line('go!')]),false);
  assert.equal(observe(cue,[line('now')]),false);
  assert.equal(observe(cue,[line('Go, go now!')]),true);
});

test('matched lines can overlap or wrap, and distant words never become a single sample',()=>{
  const cue=create('We’re having a good morning.');
  const top=line("We're having");
  const bottom=line('a good morning',97,40);
  assert.equal(observe(create('We’re having a good morning.'),[top,{...bottom,x:270}]),false);
  assert.equal(observe(cue,[top,bottom]),true);
  const fresh=create('We’re having a good morning.');
  assert.equal(observe(fresh,[bottom]),false);
});

test('partial observations cannot stitch together captions from different rows or columns',()=>{
  const cue=create('The garden opens at sunrise.');
  assert.equal(observe(cue,[line('The garden opens')]),false);
  assert.equal(observe(cue,[line('at sunrise',96,120)]),false);
  assert.equal(observe(cue,[line('at sunrise',96,12,310)]),false);
  assert.equal(observe(cue,[line('at sunrise',96,14,32)]),true);
  const full=create('The garden opens at sunrise.');
  assert.equal(observe(full,[line('The garden')]),false);
  assert.equal(observe(full,[line('The garden opens at sunrise.',96,120,310)]),true);
});

test('only identifiable English cues are eligible and token boundaries remain exact',()=>{
  for(const text of ['2','a','你好','hola señor'])assert.equal(create(text),null);
  const cue=create('Start');
  assert.equal(observe(cue,[line('Starter')]),false);
  assert.equal(observe(cue,[line('Start',93)]),false);
  assert.equal(observe(cue,[line('Start',94)]),true);
});
