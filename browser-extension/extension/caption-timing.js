/* Playback policy. Only the media clock selects cues; a late response never advances the playhead. */
(() => {
  'use strict';
  const C=FTCore;
  function track(raw) {
    const rows=C.normalize(raw);
    const speech=Array.isArray(raw)&&raw.some(row=>Array.isArray(row)&&row[3]===true);
    if(!speech)return {rows,speech};
    const result=[];
    for(const row of rows){
      const prev=result.at(-1);
      if(!prev){result.push(row);continue;}
      const gap=row.start-prev.end, stop=/[.!?。！？]$/u.test(prev.text);
      const short=prev.end-prev.start<1.15 || row.end-row.start<.65;
      const limit=C.language(prev.text)==='zh'?44:108;
      if(gap>=-.24 && gap<=.28 && short && !stop && row.end-prev.start<=5 &&
         row.text.length+prev.text.length<limit && C.language(prev.text)===C.language(row.text)){
        const join=/[\p{Script=Han}]$/u.test(prev.text)&&/^[\p{Script=Han}]/u.test(row.text)?'':' ';
        prev.text+=join+row.text;prev.end=Math.max(prev.end,row.end);
      } else {
        if(row.start>prev.start && row.start<prev.end)prev.end=row.start;
        result.push(row);
      }
    }
    return {rows:result,speech};
  }

  // A rolling caption may consist of the trailing words of A and the beginning of B.
  // Prefer an exact match, and require a meaningful shared phrase for partial matches.
  function overlap(left,right) {
    if(!left || !right)return false;
    const min=/[\p{Script=Han}]/u.test(right)?3:7;
    for(let n=Math.min(left.length,right.length);n>=min;n--){
      if(left.endsWith(right.slice(0,n)))return true;
    }
    return false;
  }
  function matches(current,expected,rolling=false){
    const a=C.key(current),b=C.key(expected);
    if(!a||!b)return false;
    if(a===b)return true;
    if(!rolling)return Math.min(a.length,b.length)>=2 && (a.includes(b)||b.includes(a));
    const min=/[\p{Script=Han}]/u.test(b)?2:4;
    return Math.min(a.length,b.length)>=min && (a.includes(b)||b.startsWith(a)||overlap(a,b));
  }
  // A leading "I", "it" or "we" cannot identify a new cue on its own. Only allow
  // an exact start following the tail of the already verified adjacent cue.
  function follows(current,before,after) {
    const text=C.key(current),prev=C.key(before),next=C.key(after);
    if(!text||!prev||!next||prev.endsWith(text))return false;
    for(let n=Math.min(6,next.length,text.length);n>0;n--){
      if(text.endsWith(next.slice(0,n)) && prev.endsWith(text.slice(0,-n)))return true;
    }
    return false;
  }
  // After a new row rolls in, sites briefly keep the tail of the preceding sentence.
  // Trim only a verbatim, complete suffix. A partial word or a new occurrence is left alone.
  function carriedSuffix(before,raw){
    // Unpunctuated ASR can roll over the last line verbatim. Only trim a *proper*
    // suffix with word boundaries and new words after it. A growing sentence stays intact.
    if(raw.startsWith(before))return '';
    const max=Math.min(before.length-1,raw.length-1,150);
    for(let n=max;n>=4;n--){
      if(before.at(-n)!==raw[0])continue;
      const han=/[\p{Script=Han}]/u.test(raw[0]);
      if(!han && (n<7 || before.at(-n-1)!==' ' || raw[n]!==' '))continue;
      const tail=raw.slice(0,n);
      if(!han && !tail.includes(' '))continue;
      if(before.endsWith(tail))return raw.slice(0,n+(raw[n]===' '?1:0));
    }
    return '';
  }
  function rollingLine(t,raw,clock){
    if(!raw)return '';
    const prev=t.rolling;
    if(prev && clock-prev.last<520){
      if(prev.raw===raw){prev.last=clock;return prev.clean;}
      const carry=prev.carry && raw.startsWith(prev.carry)?prev.carry:'';
      const first=raw.match(/^(.{4,150}[.!?。！？])\s*(?=\S)/u);
      const prefix=carry || (first && prev.clean.endsWith(first[1]) ? first[0] : carriedSuffix(prev.clean,raw));
      const clean=prefix?raw.slice(prefix.length).trim()||raw:raw;
      t.rolling={raw,clean,carry:prefix,last:clock};return clean;
    }
    t.rolling={raw,clean:raw,carry:'',last:clock};return raw;
  }
  function stable(t,txt,clock) {
    if(t.latest!==txt){
      const previous=t.latest;
      if(txt && (!previous || !matches(txt,previous,true)))t.phraseAt=clock;
      t.stable=clock;t.latest=txt;
    }
    if(!txt)return false;
    if(!t.direct)return clock-t.born>2600 && clock-t.stable>(t.rows.length?550:175);
    const age=clock-t.stable;
    if(t.rows.length)return age>480;
    // Avoid a 2.6 s startup penalty on direct services. Don't starve a continuously growing line.
    const complete=/[.?!。？！]$/u.test(txt);
    const speed=Math.max(1,Math.min(2,t.video.playbackRate));
    return age>=(complete?65:105)/speed || (txt.length>=10 && clock-(t.phraseAt||clock)>=440/speed);
  }
  function currentTranslation(t,txt,now) {
    const exact=t.cache.get(txt);
    if(exact?.text)return {line:txt,out:exact.text};
    if(!txt)return null;
    // Keep a translated prefix only while it really belongs to the current rolling line.
    // Never put an older translation underneath a different source sentence.
    const key=C.key(txt);
    for(const entry of t.recent||[]){
      if(entry.move!==t.move||now-entry.ready>2.8||now<entry.ready-.06)continue;
      const prefix=C.key(entry.line);
      if(prefix.length>=4 && (key.startsWith(prefix)||overlap(prefix,key)))return entry;
    }
    return null;
  }
  function waitForWords(t,text,now){
    const last=t.recent?.[0];
    if(!last || t.move!==last.move || now<last.ready || /[.?!。！？]$/u.test(text))return false;
    const elapsed=now-last.ready;
    if(elapsed>=.98)return false;
    const key=C.key(last.line),current=C.key(text),han=C.language(last.line)==='zh';
    if(key.length<(han?2:4) || !current.startsWith(key))return false;
    // A small fragment just before punctuation would consume the next request slot
    // and display for only a few frames. Wait for substance or a sentence boundary.
    return elapsed<.45 || key.length>=(han?5:12) && current.length-key.length<(han?5:14);
  }
  function present(t,now,clock,source,target,index,live) {
    const previous=t.lastPaint;
    if(source && target){
      // The audio is about to move on. Keep the original steady instead of flashing
      // a late second line. A pause, a fresh landing or an already visible pair wins.
      if(!live && t.kind==='catalog' && !t.video.paused && previous?.index===index &&
          previous.source===source && !previous.target && t.rows[index]){
        const end=Math.min(t.rows[index].end,t.rows[index+1]?.start??Infinity);
        if(end-now<.16*(t.video.playbackRate||1)){
          previous.last=clock;previous.at=now;return previous;
        }
      }
      // Coalesce tiny word-by-word revisions. A different cue or seek takes effect immediately.
      if(live && previous?.live && previous.target && clock-previous.since<520 &&
         source!==previous.source && matches(source,previous.source,true)){
        previous.last=clock;previous.at=now;return previous;
      }
      if(previous?.source===source && previous.target===target && previous.index===index){
        previous.last=clock;previous.at=now;return previous;
      }
      return t.lastPaint={source,target,index,since:clock,last:clock,at:now,live};
    }
    if(previous && !t.problem && t.direct && !t.video.seeking && !t.video.ended){
      const since=clock-previous.last;
      const row=t.rows[previous.index],next=t.rows[previous.index+1];
      // A video-frame callback can precede the site's next DOM paint by a frame.
      const repaint=Math.min(.08,.044*(t.video.playbackRate||1));
      const bridge=t.kind!=='vtt' && row && next && next.start-row.end<=.32 && now>=row.end && now<next.start+repaint;
      // Swapping spans transiently empties the native container. Bridge that repaint only.
      const transient=(!row||now<row.end) && since<=220 && now-previous.at<=.46 && now>=previous.at;
      if(!source && (bridge || transient))return previous;
      if(live && source && previous.live && previous.target && since<750 && matches(source,previous.source,true))return previous;
    }
    if(source && !t.problem && t.direct){
      if(previous && !previous.target && previous.source===source && previous.index===index){
        previous.last=clock;previous.at=now;return previous;
      }
      return t.lastPaint={source,target:'',index,since:clock,last:clock,at:now,live};
    }
    t.lastPaint=null;
    return source?{source,target,index}:null;
  }
  globalThis.FTCaptionTiming=Object.freeze({track,matches,follows,rollingLine,stable,currentTranslation,waitForWords,present});
})();
