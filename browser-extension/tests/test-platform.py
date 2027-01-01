"""平台配轨和首句回归。独立无头 Chrome，所有站点、字幕和视频均为自制。
默认拦截网络。--online 只允许 test-direct 的模拟会议室样本进入微软直连。
"""
import argparse
import importlib.util
import json
import tempfile
from pathlib import Path
from urllib.parse import parse_qs, urlsplit

spec=importlib.util.spec_from_file_location('auto',Path(__file__).with_name('test-autoload.py'))
auto=importlib.util.module_from_spec(spec)
spec.loader.exec_module(auto)
d,fx=auto.d,auto.fx
B_ZH='https://aisubtitle.hdslb.com/bfs/subtitle/zh.json'


class Tracks(auto.Audit):
    def __init__(self,ctx,online):
        super().__init__(ctx,online)
        self.engine='microsoft'
        self.scenario='complete'
        self.held=[]
        self.reads=[]
        self.sidebar=None
        self.held_translation=None

    def route(self,route):
        request=route.request
        url=urlsplit(request.url)
        if self.scenario=='loading':
            if request.url in (fx.Y,fx.B):
                html=d.scene(request.url==fx.B).replace('</body>','<script src="/sidebar.js"></script></body>')
                return route.fulfill(content_type='text/html;charset=utf-8',body=html)
            if url.path=='/sidebar.js':
                self.sidebar=route
                return
        if request.url==auto.API:
            descriptors=[{'lan':'en','subtitle_url':d.BFILE}]
            if self.scenario not in ('solo','tail'):
                descriptors.insert(0,{'lan':'ai-zh','ai_type':1,'subtitle_url':B_ZH})
            return route.fulfill(headers=auto.HEAD,json={'data':{'bvid':auto.BVID,'cid':3,'aid':456,
                'subtitle':{'subtitles':descriptors}}})
        if request.url in (d.BFILE,B_ZH) or url.path=='/api/timedtext':
            b=request.url in (d.BFILE,B_ZH)
            zh=request.url==B_ZH or parse_qs(url.query).get('lang')==['zh-CN']
            self.reads.append('target' if zh else 'source')
            assert 'cookie' not in request.headers and 'referer' not in request.headers
            if zh and self.scenario=='failed':
                return route.fulfill(status=403,headers=auto.HEAD,body='')
            if zh and self.scenario=='slow':
                self.held.append((route,b))
                return
            return self.supply(route,b,zh)
        if self.scenario=='tail' and url.hostname in d.HOSTS.values() and self.held_translation is None:
            self.held_translation=route
            return
        if url.hostname in d.HOSTS.values() and self.real:
            if any(line not in [d.line(i) for i in range(12)] for line in self.read(request)):
                self.breach+=1
        return super().route(route)

    def supply(self,route,b,zh):
        cues=[]
        for i in range(self.count):
            s,e=i*2,i*2+1.8
            original=d.line(i)
            line=f'平台提供的中文字幕 {101+i}' if zh else original
            if self.scenario=='partial':
                if i==3 and zh:continue
                if i==5 and zh:line=original
                if i==7 and zh:continue
                if i in (6,7) and not zh:line=d.line(7)
            if self.scenario=='padded':
                if i==2:e=s+(1.97 if zh else 1.35)  # same start, subtitle held into a pause
                if i==5 and zh:e=s+2.48  # spills into the next line
            if self.scenario=='shifted' and zh:s+=.9;e+=.9
            if self.scenario=='split' and zh:
                if i==1:
                    cues.extend([(2,2.9,'平台上半句 102'),(2.9,3.8,'平台下半句 102')])
                    continue
                if i==2:e=7.8;line='平台共同译文 103 和 104'
                if i==3:continue
            cues.append((s,e,line))
        if self.scenario=='escaped' and not zh and not b:
            xml=''.join(f'<text start="{s}" dur="1.8">It&amp;#39;s &amp;quot;Room {101+i}&amp;quot; '
                        f'&amp;amp; Co. &amp;lt;b&amp;gt; &amp;amp;lt; &amp;#x110000;</text>'
                        for i,(s,e,_) in enumerate(cues))
            return route.fulfill(content_type='application/xml',body='<transcript>'+xml+'</transcript>')
        if b:
            return route.fulfill(headers=auto.HEAD,json={'body':[
                {'from':s,'to':e,'content':line} for s,e,line in cues]})
        return route.fulfill(json={'events':[dict(tStartMs=round(s*1000),dDurationMs=round((e-s)*1000),
            segs=[{'utf8':line}]) for s,e,line in cues]})

    def release(self):
        for route,b in self.held:
            try:self.supply(route,b,True)
            except Exception:pass
        self.held.clear()


def run(ctx,p,sw,a,bench):
    ctl=auto.ui.Controls(ctx,p)
    errors=[]
    p.on('pageerror',lambda e:errors.append(e.name))
    def info():return d.info(sw)
    def wait(fn,label,ms=5500):
        try:d.tick(p,fn,label,ms)
        except AssertionError:
            print('failure',label,info(),d.view(p),a.reads,a.sequences[-3:],flush=True)
            raise

    def catalog(site,two=True):
        p.evaluate('window.catalogAt=performance.now()')
        if site=='b':
            p.evaluate('u=>fetch(u).then(r=>r.json()).then(()=>true)',auto.API)
        else:
            auto.metadata(p)
            if two:
                p.evaluate("""()=>{const list=player.getPlayerResponse().captions.playerCaptionsTracklistRenderer.captionTracks;
                  list.push({languageCode:'zh-CN',baseUrl:list[1].baseUrl.replace('lang=en','lang=zh-CN')});}""")
            p.evaluate("document.dispatchEvent(new Event('yt-player-updated'))")

    def start(site,scenario,late=False,source=False):
        a.reads.clear()
        a.scenario=scenario
        before=len(a.sequences)
        auto.prepare(p,fx.B if site=='b' else fx.Y,'commit' if scenario=='loading' else 'load')
        p.evaluate('v.currentTime=4.05')
        p.wait_for_function('!v.seeking')
        if scenario=='tail':
            # 播放状态下把真实媒体时钟钉在句尾，避免测试进程调度耗尽最后 26 毫秒。
            p.evaluate('v.playbackRate=0')
        if not late:catalog(site,scenario!='solo')
        p.wait_for_timeout(140)
        assert not a.reads and len(a.sequences)==before
        ctl.click('open')
        if source:ctl.click('mode-source')
        p.evaluate("""()=>{window.seenAt=null;window.firstAt=null;
        function sample(){
          const host=document.querySelector('[data-ft-bilingual][data-show]'),root=host?.shadowRoot;
          if(root?.querySelector('.src')?.textContent)window.seenAt??=performance.now();
          if(root?.querySelector('.out')?.textContent)window.firstAt??=performance.now();
          if(!window.firstAt)requestAnimationFrame(sample);
        }requestAnimationFrame(sample);}""")
        x,y=ctl.point('start')
        p.evaluate('()=>{window.goAt=performance.now();return v.play()}')
        p.mouse.click(x,y)
        wait(lambda:info().get('active'),'grant')
        if late:
            p.wait_for_timeout(72)
            catalog(site,scenario!='solo')
        return before

    def elapsed(late=False):
        return p.evaluate("""late=>[seenAt,firstAt].map(t=>t===null?null:Math.round(t-(late?catalogAt:goAt)))""",late)
    def stop():
        if not ctl.visible('close'):ctl.click('open')
        # 定位按钮会等待渲染，在真正按下之前记录请求边界。
        point=ctl.point('stop')
        at_click=len(a.sequences)
        p.mouse.click(*point)
        d.empty(p,sw)
        a.release()
        assert not p.evaluate('platformActions') and not errors,errors
        assert not (a.ft or a.other or a.breach or a.urlBody or a.blocked),a.totals()
        return at_click
    def read_target():
        return p.evaluate("""()=>document.querySelector('[data-ft-bilingual][data-show]')?.shadowRoot
            .querySelector('.out')?.textContent||''""")
    def land(n,rate=2):
        p.evaluate('([n,r])=>{v.playbackRate=r;v.currentTime=2*n+.25}',[n,rate])
        p.wait_for_function('!v.seeking')
        wait(lambda:str(101+n) in read_target(),'landing '+str(n),1200)

    if bench:
        for i in range(bench):
            for site in ('y','b'):
                for scenario,late in [('complete',False),('solo',True),('solo',False)]:
                    k=start(site,scenario,late)
                    wait(lambda:p.evaluate('!!firstAt'),'first bilingual',9000)
                    print('BENCH',json.dumps(dict(site=site,scenario=scenario,late=late,
                          times=elapsed(late),requests=len(a.sequences)-k,tracks=a.reads)),flush=True)
                    stop()
        return

    # 播放器已运行，页面末尾的无关脚本仍在下载。取轨不能卡在 document_idle。
    stalled=[]
    for site in ('y','b'):
        k=start(site,'loading')
        assert a.sidebar and p.evaluate('document.readyState')=='loading'
        try:
            d.tick(p,lambda:p.evaluate('!!firstAt'),'translation while loading',1300)
        except AssertionError:
            stalled.append(site)
        finally:
            a.sidebar.fulfill(content_type='application/javascript',body='/* sidebar */')
            a.sidebar=None
        wait(lambda:info().get('platformRows')==12 and d.view(p)['translated'],'pending page')
        assert len(a.sequences)==k
        print('LOADING',site,'ready before sidebar',site not in stalled,'first',elapsed(),flush=True)
        stop()
    assert not stalled,('waited for document_idle',stalled)
    for site in ('y','b'):
        k=start(site,'complete')
        wait(lambda:info().get('rows')==12 and d.view(p)['translated'],'full timeline')
        p.wait_for_timeout(700)
        meta=info()
        assert len(a.sequences)==k and meta.get('platformRows')==12,(meta,a.reads,a.sequences[k:])
        assert sorted(a.reads)==['source','target'] and meta['sent']==meta['chars']==0
        assert sw.evaluate("async()=> (Object.entries(await chrome.storage.session.get(null)).find(([key])=>key.startsWith('ftVideo.'))?.[1]).sent")==0
        assert '平台' in read_target()
        for n,rate in [(8,2),(1,1.5),(9,1),(5,2)]:land(n,rate)
        assert len(a.sequences)==k
        print('PAIR',site,'all 12, zero sends, first',elapsed(),'seek and rate OK',flush=True)
        stop()

    k=start('y','escaped')
    wait(lambda:info().get('platformRows')==12 and d.view(p)['translated'],'YouTube XML')
    source_text=p.evaluate("""()=>document.querySelector('[data-ft-bilingual][data-show]').shadowRoot
        .querySelector('.src').textContent""")
    assert source_text=='It\'s "Room 103" & Co. <b> &lt; &#x110000;',source_text
    assert len(a.sequences)==k
    stop()
    print('XML apostrophes and quotes decoded once, markup stays text',flush=True)
    k=start('b','tail')
    wait(lambda:a.held_translation and d.view(p)['source']==103,'waiting for first translation')
    p.evaluate('v.currentTime=5.774')
    p.wait_for_function('!v.paused && !v.seeking && v.readyState>=2')
    wait(lambda:d.view(p)['source']==103,'late landing')
    d.Audit.route(a,a.held_translation)
    wait(lambda:info().get('cache',0)>0,'cached near end')
    p.wait_for_timeout(135)
    assert d.view(p)['source']==103 and not read_target() and p.evaluate('!firstAt'),(d.view(p),info(),elapsed())
    p.evaluate('v.pause()')
    wait(lambda:d.view(p)['target']==103,'still readable on pause')
    p.evaluate('v.currentTime=6.01')
    wait(lambda:d.view(p)['target']==104,'next cue ready')
    assert len(a.sequences)==k+1
    stop()
    print('TAIL 26ms left, original stable, pause reveals cached target, next cue ready',flush=True)
    k=start('y','partial')
    wait(lambda:info().get('sent')==3,'only missing rows')
    assert a.sequences[k:]==[[3,5,7]] and info()['platformRows']==9,(a.sequences[k:],info())
    land(6)
    assert '107' in read_target() and '平台' in read_target()
    land(7)
    assert '平台' not in read_target()
    land(6)
    assert '平台' in read_target()
    stop()
    print('PARTIAL only 3 gaps sent, same original in different cues kept separate',flush=True)
    for site in ('y','b'):
        k=start(site,'padded')
        # 第六条译文越过第七条原文起点，交界处的两条都需补译，不能争抢同一段对白。
        wait(lambda:info().get('sent')==2,'ambiguous overlap needs translation on both sides')
        assert info()['platformRows']==10 and a.sequences[k:]==[[5,6]],(info(),a.sequences[k:])
        land(2)
        assert '平台' in read_target()
        for n in (5,6):
            land(n)
            assert '平台' not in read_target()
        stop()
        print('PADDING',site,'held into silence reused, both sides of overlap sent',flush=True)
    k=start('y','split')
    wait(lambda:info().get('platformRows')==12,'different splits')
    land(1)
    assert '上半句' in read_target() and '下半句' in read_target()
    land(2)
    assert '共同' in read_target()
    land(3)
    assert '共同' in read_target() and len(a.sequences)==k
    stop()
    print('SPLIT one to two and two to one, no extra requests',flush=True)
    for scenario in ('shifted','failed'):
        k=start('b',scenario)
        wait(lambda:info().get('sent')==12,scenario)
        assert info()['platformRows']==0 and len(a.sequences)==k+2
        assert '平台' not in read_target()
        stop()
    print('REJECT displaced timeline and HTTP 403; direct fallback OK',flush=True)
    k=start('y','slow')
    wait(lambda:len(a.held)==1 and d.view(p)['translated'],'target timeout should not block')
    assert elapsed()[1]<1000 and len(a.sequences)==k+1,(elapsed(),a.sequences[k:])
    saved=read_target()
    a.release()
    wait(lambda:info().get('platformRows')==12,'late track')
    assert read_target()==saved
    land(9)
    assert '平台' in read_target()
    stop()
    k=start('b','slow')
    wait(lambda:len(a.held)==1,'late stale target')
    # UI 自动点击也需要数百毫秒。记录停止操作前的请求，区分已授权的补译与停止后偷跑。
    p.evaluate('v.pause()')
    pre_stop=len(a.sequences)
    stop()
    p.wait_for_timeout(360)
    assert not info().get('active') and not d.view(p)['active'] and len(a.sequences)==pre_stop,(k,pre_stop,a.sequences[k:],info(),d.view(p))
    print('SLOW late arrival, stale and no mid-line replacement OK',flush=True)
    # 保留慢译轨，实测一次正常的播放中停止，按实际点击的边界分开统计。
    k=start('y','slow')
    wait(lambda:len(a.held)==1,'stop while playing')
    ctl.click('open')
    wait(lambda:len(a.sequences)>k,'fallback issued while still playing')
    at_stop=stop()
    p.wait_for_timeout(820)
    assert not info().get('active') and not d.view(p)['active'] and len(a.sequences)==at_stop
    print('STOP with pending target. Before stop',at_stop-k,'after stop',len(a.sequences)-at_stop,flush=True)
    # 页面提供的新目录替换了旧的译轨。已下载的旧响应不得回填。
    k=start('y','slow')
    wait(lambda:len(a.held)==1,'stale metadata')
    p.evaluate("""()=>{const list=player.getPlayerResponse().captions.playerCaptionsTracklistRenderer.captionTracks;
        list.pop();document.dispatchEvent(new Event('yt-player-updated'))}""")
    a.release()
    wait(lambda:info().get('sent')==12,'discard stale target after catalog changed')
    assert not info()['platformRows'] and '平台' not in read_target()
    stop()
    print('STALE late target rejected when descriptor gone',flush=True)
    # 目录先只提供原轨，译轨出现时不重取原文。已显示的在线译文保留到下一句。
    k=start('b','solo')
    wait(lambda:info().get('rows')==12 and d.view(p)['translated'],'source first')
    p.evaluate('v.pause()')
    saved=read_target()
    a.scenario='complete'
    catalog('b')
    wait(lambda:info().get('platformRows')==12,'B late catalog')
    assert read_target()==saved and a.reads==['source','target'],(a.reads,info())
    before=len(a.sequences)
    land(8)
    assert '平台' in read_target() and len(a.sequences)==before
    stop()
    print('LATE B target added after playback, original only downloaded once',flush=True)
    k=start('y','complete',source=True)
    wait(lambda:info().get('rows')==12,'source only')
    p.wait_for_timeout(470)
    assert a.reads==['source'] and len(a.sequences)==k and not read_target()
    ctl.click('open')
    ctl.click('mode-dual')
    wait(lambda:info().get('platformRows')==12 and '平台' in read_target(),'mode switch')
    assert len(a.sequences)==k
    stop()
    print('DISPLAY original only to dual, no automatic provider request',flush=True)
    print(json.dumps(dict(backend=a.ft,other=a.other,providerCalls=len(a.calls),
                          chars=sum(q['chars'] for q in a.calls),breach=a.breach)),flush=True)


def main():
    parser=argparse.ArgumentParser()
    parser.add_argument('--bench',type=int,choices=range(1,6),default=0)
    parser.add_argument('--online',action='store_true')
    opts=parser.parse_args()
    if opts.online and not opts.bench:parser.error('--online requires --bench')
    args=['--mute-audio','--disable-breakpad','--no-first-run','--enable-unsafe-extension-debugging']
    if not opts.online:args.append('--host-resolver-rules=MAP * ~NOTFOUND')
    with d.sync_playwright() as pw,tempfile.TemporaryDirectory(prefix='ft-pair-') as td:
        ctx=pw.chromium.launch_persistent_context(td,channel='chrome',headless=True,locale='zh-CN',
            viewport={'width':1190,'height':790},ignore_default_args=['--disable-extensions'],args=args)
        try:
            c=ctx.browser.new_browser_cdp_session()
            c.send('Extensions.loadUnpacked',{'path':d.EXT})
            c.detach()
            sw=ctx.service_workers[0] if ctx.service_workers else ctx.wait_for_event('serviceworker',timeout=14000)
            import account_fixture
            account_fixture.sign_in(ctx, sw)
            print('Chrome',ctx.browser.version,sw.evaluate('chrome.runtime.getManifest().version'),
                  'online' if opts.online else 'offline',flush=True)
            run(ctx,ctx.new_page(),sw,Tracks(ctx,opts.online),opts.bench)
        finally:
            ctx.close()


if __name__=='__main__':
    main()
