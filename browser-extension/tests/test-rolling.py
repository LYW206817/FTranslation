"""Continuous-playback regression with synthetic ASR word timing, DOM gaps and a delayed translator.
A disposable Chrome uses local video, captions and responses. --online sends only the synthetic
fixture phrases to the selected direct service. It never uses a personal browser or external video.
"""
import argparse
import importlib.util
import json
import tempfile
import time
from pathlib import Path

BASE=Path(__file__).resolve().parent
spec=importlib.util.spec_from_file_location('direct',BASE/'test-direct.py')
d=importlib.util.module_from_spec(spec)
spec.loader.exec_module(d)

WORDS=['Room {}',' is',' ready',' for',' the',' morning',' meeting.']
OFFSETS=[0,290,590,860,1110,1510,1810]


def wording(mode):
    if mode=='no-period':return [s.rstrip('.') for s in WORDS]
    if mode=='short-start':return ['It',' is',' room {}',' for',' the',' morning',' meeting.']
    return WORDS


def track(mode):
    events=[]
    for i in range(10):
        parts=[dict(utf8=w.format(i+101),tOffsetMs=t) for w,t in zip(wording(mode),OFFSETS)]
        events.append(dict(tStartMs=i*2500,dDurationMs=4700,segs=parts))
        events.append(dict(tStartMs=i*2500+2440,dDurationMs=2000,aAppend=1,segs=[dict(utf8='\n')]))
    return {'events':events}


class Audit(d.Audit):
    def route(self,route):
        if route.request.url==d.R:return route.fulfill(json=track(self.stage))
        if not self.real and route.request.url.startswith('https://edge.microsoft.com/'):
            time.sleep(.28)
        return super().route(route)


SCENE=r"""([mode,words,offsets])=>{
  const useTrack=mode==='asr'||mode==='short-start',delayed=mode==='delayed';
  window.freeze=true;
  const player=document.getElementById('movie_player'),cc=document.createElement('button');
  cc.className='ytp-subtitles-button';cc.setAttribute('aria-pressed','true');player.append(cc);
  window.refreshes=0;
  if(useTrack){
    player.getOptions=module=>module==='captions'?['reload']:[];
    player.setOption=(mod,key,val)=>{
      if(mod==='captions'&&key==='reload'&&val){window.refreshes++;track();}
    };
  }
  const span=document.querySelector('.ytp-caption-segment');
  const stats={frames:0,afterWarmup:0,covered:0,firstMs:null,dropouts:0,midCueDropouts:0,mismatch:0,visibleCues:[],
    heightShifts:0,untranslatedFrames:0,changes:0,
    wrongAfterSeek:0,dualAfterSeek:0,checksAfterSeek:0,seekFirstMs:null,earlyDual:0,shortestRunMs:null,blanks:0,bridged:0};
  window.check=stats;
  let first,priorHeight=0,priorVisible=false,priorTarget='',started=0;
  const render=()=>{
    const at=v.currentTime*1000,index=Math.floor(at/2500),within=at%2500;
    if(delayed&&at>=590&&!window.delivered){window.delivered=true;track();}
    const swapping=[650,1200,1960].some(t=>within>=t&&within<t+80)||within>=2440||
      delayed&&within>1420&&within<1800;
    const roll=index>0&&within<600?'morning'+words.at(-1)+' ':'';
    const live=roll+words.filter((_,n)=>delayed&&index===0||offsets[n]<=within).join('').replace('{}',String(101+index));
    const text=swapping?'':live;
    if(span.textContent!==text)span.textContent=text;
    if(!v.paused&&!v.seeking&&v.readyState>=2){
      first??=at;
      const host=document.querySelector('[data-ft-bilingual]'),src=host?.shadowRoot?.querySelector('.src'),out=host?.shadowRoot?.querySelector('.out');
      const id=n=>Number(n?.textContent.match(/[0-9]{3}/)?.[0]||-1);
      const height=host?.offsetHeight||0;
      const dual=!!(height&&src?.offsetHeight&&out?.offsetHeight&&out.textContent&&src.textContent);
      if(at<9850){
        if(height&&priorHeight&&Math.abs(height-priorHeight)>3)stats.heightShifts++;
        if(height&&!dual)stats.untranslatedFrames++;
        if(dual&&out.textContent!==priorTarget)stats.changes++;
        priorHeight=height;priorTarget=dual?out.textContent:'';
      }
      if(at<10100){
        stats.frames++;
        if(dual&&stats.firstMs===null)stats.firstMs=Math.round(at-first);
        if(at>=1000){
          stats.afterWarmup++;
          if(dual)stats.covered++;
          if(swapping){stats.blanks++;if(dual)stats.bridged++;}
          if(dual&&within>300&&within<2400&&(id(src)!==101+index||id(out)!==101+index))stats.mismatch++;
        }
        if(dual&&!priorVisible)started=at;
        if(!dual&&priorVisible){
          stats.dropouts++;
          if(within>260&&within<2400)stats.midCueDropouts++;
          const run=Math.round(at-started);
          stats.shortestRunMs=Math.min(stats.shortestRunMs??Infinity,run);
        }
        if(dual && !stats.visibleCues.includes(id(out)))stats.visibleCues.push(id(out));
        priorVisible=dual;
        // The simulated network delay blocks the Python event loop, not playback.
        // Pause on this frame so a late fourth response cannot enter a fifth cue.
        if(at>=9860)v.pause();
      }else if(at>=16500&&within>120&&within<2400){
        stats.checksAfterSeek++;
        if(dual){
          stats.dualAfterSeek++;
          if(at<18850)stats.earlyDual++;
          stats.seekFirstMs??=Math.round((at-16600)/v.playbackRate);
        }
        if(dual&&(id(out)!==101+index||id(src)!==101+index))stats.wrongAfterSeek++;
      }
    }
    requestAnimationFrame(render);
  };
  render();
}"""


def exercise(ctx,sw,p,a,mode,baseline):
    a.stage=mode
    with_track=mode in ['asr','delayed','short-start']
    words=wording(mode)
    n=len(a.calls)
    p.goto(d.fx.Y);p.bring_to_front()
    p.wait_for_function('v.readyState>=2')
    p.evaluate(SCENE,[mode,words,OFFSETS])
    start=sw.evaluate("""async ([url,engine])=>{const tab=(await chrome.tabs.query({active:true})).find(t=>t.url===url);
        return serial(()=>begin(tab.id,'en',false,false,engine,'video',true))}""",[d.fx.Y,a.engine])
    assert start['ok'],start
    d.tick(p,lambda:d.info(sw).get('active'),'active',4000)
    p.evaluate("v.play()")
    p.wait_for_function('v.paused && v.currentTime>=9.86',timeout=18000)
    p.evaluate("v.pause()")
    counts=p.evaluate('check')
    report=d.info(sw)
    p.evaluate('v.currentTime=16.6;v.playbackRate=2;v.play()')
    p.wait_for_function('v.currentTime>=23.90',timeout=8000)
    p.evaluate('v.pause()')
    after=p.evaluate('check')
    counts.update(wrongAfterSeek=after['wrongAfterSeek'],dualAfterSeek=after['dualAfterSeek'],
                  seekFirstMs=after['seekFirstMs'],earlyDual=after['earlyDual'],
                  checksAfterSeek=after['checksAfterSeek'],mode=a.stage,refreshes=p.evaluate('refreshes'),
                  coverage=round(counts['covered']/max(1,counts['afterWarmup']),4),
                  translated=report.get('sent'),tracks=report.get('tracks'),future=report.get('futureReady'),
                  requests=len(a.calls)-n,rows=report.get('rows'),error=report.get('error'),
                  provider=a.engine if a.real else 'simulated',maxMs=report.get('maxMs'))
    # 只清理本次播放的标签。旧版对照仍可能只有全局停止入口。
    sw.evaluate("""async ([url,old])=>{
      if(old&&typeof stopVideoTab!=='function')return serial(stopAll);
      const tab=(await chrome.tabs.query({active:true})).find(t=>t.url===url);
      return serial(()=>stopVideoTab(tab.id));
    }""",[d.fx.Y,baseline])
    assert d.empty(p,sw)
    print('baseline' if baseline else 'current',json.dumps(counts),flush=True)
    if not baseline:
        assert not counts['wrongAfterSeek'] and not counts['mismatch']
        assert counts['firstMs'] is not None and not counts['error']
        if a.real:return counts
        assert counts['firstMs']<1450 and not counts['midCueDropouts']
        assert counts['checksAfterSeek']>80 and counts['dualAfterSeek']>=30
        assert counts['earlyDual']>0 and counts['seekFirstMs']<1100
        assert counts['visibleCues']==[101,102,103,104]
        if with_track:
            assert counts['refreshes']==int(mode!='delayed') and counts['rows']==10 and counts['future']>=7
            assert counts['translated']==10 and not counts['heightShifts']
            assert counts['coverage']>.97 and counts['dropouts']<=1
        else:
            assert counts['coverage']>.70 and counts['dropouts']<=4 and not counts['heightShifts']
    return counts


def main():
    parser=argparse.ArgumentParser()
    parser.add_argument('--baseline',type=Path,help='可选的本机旧扩展目录，仅采样，不套用新版阈值')
    parser.add_argument('--online',choices=d.HOSTS,help='仅发送自拟测试文本到指定翻译服务')
    parser.add_argument('--mode',choices=['asr','visible-only','no-period','delayed','short-start'])
    opts=parser.parse_args()
    if opts.baseline and opts.online:parser.error('旧版对照仅支持离线测试')
    ext=str(opts.baseline.resolve()) if opts.baseline else d.EXT
    with d.sync_playwright() as pw,tempfile.TemporaryDirectory(prefix='ft-rolling-') as td:
        args=['--no-first-run','--mute-audio','--disable-breakpad','--enable-unsafe-extension-debugging']
        if not opts.online:args.append('--host-resolver-rules=MAP * ~NOTFOUND')
        ctx=pw.chromium.launch_persistent_context(td,channel='chrome',headless=True,locale='zh-CN',
          viewport={'width':1080,'height':740},args=args,ignore_default_args=['--disable-extensions'])
        try:
            c=ctx.browser.new_browser_cdp_session()
            c.send('Extensions.loadUnpacked',{'path':ext});c.detach()
            sw=ctx.service_workers[0] if ctx.service_workers else ctx.wait_for_event('serviceworker',timeout=14000)
            import account_fixture
            account_fixture.sign_in(ctx, sw)
            a=Audit(ctx,bool(opts.online));a.engine=opts.online or 'microsoft';p=ctx.new_page()
            print('Chrome',ctx.browser.version,flush=True)
            modes=['asr','visible-only'] if opts.baseline or opts.online else ['asr','visible-only','no-period','delayed','short-start']
            for mode in [opts.mode] if opts.mode else modes:
                if not a.real:a.calls.clear()
                exercise(ctx,sw,p,a,mode,bool(opts.baseline))
            assert not (a.ft or a.other or a.breach or a.blocked or a.urlBody)
        finally:ctx.close()


if __name__=='__main__':main()
