"""主浏览器问题的离线回归。真实 Chrome MV3，所有媒体、目录和服务响应由测试自建。"""
import importlib.util
import json
import tempfile
import time
from pathlib import Path
from urllib.parse import urlsplit

spec = importlib.util.spec_from_file_location('auto', Path(__file__).with_name('test-autoload.py'))
auto = importlib.util.module_from_spec(spec)
spec.loader.exec_module(auto)
d, fx = auto.d, auto.fx


class Faults(auto.Audit):
    def __init__(self, ctx):
        self.plan = []
        self.held = []
        self.stamps = []
        super().__init__(ctx, False)
        self.engine = 'microsoft'
        self.count = 128
        self.stale_hits = 0
        self.stale = False

    def route(self, route):
        url = urlsplit(route.request.url)
        if url.hostname in d.HOSTS.values():
            self.stamps.append(time.monotonic())
            fault = self.plan.pop(0) if self.plan else 'ok'
            if fault == 'hold':
                self.held.append(route)
                return
            if fault=='invalid':
                return route.fulfill(status=200,body=b'\xff')
            if fault=='partial':
                return route.fulfill(status=200,body=b'\xe4\xb8')
            if fault == 'network':
                return route.abort()
            if isinstance(fault, int):
                return route.fulfill(status=fault, json={})
        if url.hostname=='www.youtube.com' and url.path=='/api/timedtext':
            if self.stale and 'fmt=json3' in url.query:
                self.stale_hits+=1
                return route.fulfill(status=403,body='')
            if 'lang=zh-CN' in url.query:
                return route.fulfill(json={'events':[dict(tStartMs=i*2000,dDurationMs=1800,
                     segs=[{'utf8':f'第{101+i}号房间已准备好了'}]) for i in range(128)]})
        if route.request.url==d.BFILE:
            self.tracks.append('b')
            return route.fulfill(headers=auto.HEAD,json={'body':[
                {'from':i*2, 'to':i*2+1.9, 'content':'本句已经是中文 104' if i==3 else d.line(i)}
                for i in range(self.count)]})
        if url.hostname == 'aisubtitle.hdslb.com' and 'zh.json' in url.path:
            return route.fulfill(headers=auto.HEAD, json={'body':[
                {'from':i*2, 'to':i*2+1.9, 'content':f'第{101+i}号房间已准备好了'} for i in range(128)]})
        return super().route(route)

    def release(self):
        for route in self.held:
            try:
                route.fulfill(status=504, json={})
            except Exception:
                pass  # Chrome 已取消的请求可能不再接受响应。
        self.held.clear()


def run(ctx, p, sw, a):
    ctl = auto.ui.Controls(ctx, p)
    def info():
        return d.info(sw)

    def until(fn, label, ms=6000):
        try:
            d.tick(p, fn, label, ms)
        except AssertionError:
            print(label, info(), 'view', d.view(p), 'last batches', a.sequences[-4:], flush=True)
            raise

    def begin(plan=(), site='y', multi=False, remember=True, delayed=False, stale=False):
        a.plan = list(plan)
        before = len(a.sequences)
        auto.prepare(p, fx.B if site == 'b' else fx.Y)
        if site == 'b':
            p.evaluate("""url=>{window.__INITIAL_STATE__.videoData.subtitle={list:[
                {lan:'ai-zh',ai_type:1,subtitle_url:'https://aisubtitle.hdslb.com/bfs/subtitle/zh.json'},
                {lan:'en-US',subtitle_url:url}]}}""",d.BFILE)
        else:
            auto.metadata(p)
            if stale:
                p.evaluate("u=>fetch(u+'&fmt=json3').then(r=>r.json()).then(()=>true)",auto.YT)
                p.wait_for_timeout(130)
                a.stale=True
                if stale=='late':
                    p.evaluate("""()=>{for(const t of player.getPlayerResponse().captions.playerCaptionsTracklistRenderer.captionTracks)
                      delete t.baseUrl}""")
            if delayed:
                p.evaluate("""()=>{
                  player.getAudioTrack=()=>({languageCode:'zh-CN'});
                  const c=player.getPlayerResponse().captions.playerCaptionsTracklistRenderer;
                  c.captionTracks.unshift({languageCode:'zh-CN'});
                }""")
            if multi:
                p.evaluate("""()=>{
                  const c=player.getPlayerResponse().captions.playerCaptionsTracklistRenderer;
                  const q=c.captionTracks[1].baseUrl;
                  const input=languageCode=>({languageCode,baseUrl:q.replace('lang=en','lang='+languageCode)});
                  c.captionTracks.unshift(input('zh-TW'),input('zh-CN'));
                  c.audioTracks=[{defaultCaptionTrackIndex:1}];
                  document.querySelector('.ytp-caption-segment').textContent='中文默认轨道不能先抢占方向';
                }""")
        p.evaluate('v.play()')
        ctl.click('open')
        if stale or delayed:ctl.click('mode-source')
        if remember:ctl.click('always')
        ctl.click('start')
        if stale=='late':
            until(lambda:a.stale_hits==2,'expired history with no current URL')
            p.wait_for_timeout(600)
            auto.metadata(p)
        until(lambda: info().get('kind') == 'catalog' and info()['source']=='en', 'no catalog')
        assert info()['source'] == 'en' and not info()['machine'], info()
        assert not p.evaluate('platformActions')
        return before

    def stop():
        if not ctl.visible('close'):
            ctl.click('open')
        ctl.click('stop')
        d.empty(p,sw)
        a.release()
        assert not p.evaluate('platformActions')

    def aligned():
        z=d.view(p)
        return z['active'] and z['translated'] and z['target']==z['source']==101+z['at']//2000

    for site in ['y', 'b']:
        k=begin(site=site,multi=True)
        # 两个目录都已有匹配译轨。除了 B 站的单行插句外，每条均应直接复用。
        until(lambda:info().get('platformRows')==(128 if site=='y' else 127) and aligned(), 'wrong track')
        assert info()['trackLocale']==('en' if site=='y' else 'en-us')
        assert not a.breach and len(a.sequences)==k and info()['sent']==0
        if site=='y':
            p.evaluate("player.getAudioTrack=()=>({languageCode:'zh-CN'})")
            until(lambda:info().get('source')=='zh' and info()['trackLocale']=='zh-cn','late audio metadata')
            until(lambda:info().get('platformRows')==128 and info()['trackLocale']=='zh-cn', 'reverse platform track')
            assert info()['tracks']==2 and len(a.sequences)==k
        else:
            # 已经是目标语言的插句只显示一行，不发翻译、不空屏，后文仍可提前命中。
            p.evaluate('()=>{v.pause();v.currentTime=6.35}')
            until(lambda:d.view(p)['active'] and d.view(p)['source']==104,'target-language insert hidden',1300)
            assert d.view(p)['target']==-1 and not d.view(p)['translated']
            assert all(3 not in batch for batch in a.sequences[k:])
            p.evaluate('v.currentTime=8.24')
            until(lambda:aligned() and d.view(p)['source']==105,'missed after insert',1300)
            print('mixed-language insert shown once, never sent, next line ready',flush=True)
        stop()
    print('realistic bilingual catalogs, no CC/transcript, manual English OK',flush=True)

    begin(delayed=True)
    p.evaluate("""()=>{
        const c=player.getPlayerResponse().captions.playerCaptionsTracklistRenderer;
        c.captionTracks[0].baseUrl=c.captionTracks[2].baseUrl.replace('lang=en','lang=zh-CN');
    }""")
    until(lambda:info().get('source')=='zh' and info()['trackLocale']=='zh-cn','late preferred track')
    assert info()['tracks']==2
    stop()
    begin(stale=True)
    assert a.stale_hits==1 and info()['rows']==128
    a.stale=False
    stop()
    begin(stale='late')
    assert a.stale_hits==2 and info()['rows']==128
    a.stale=False
    stop()
    print('late audio language and expired previous resource recovered OK',flush=True)

    # 不伪造计时器。让 Chrome 自己触发扩展的 AbortSignal 超时。
    k=begin(['hold'])
    until(lambda:info().get('retries')==1, 'request timeout', 6500)
    initial=d.view(p)
    assert initial['active'] and initial['source']>=101 and not initial['translated'],initial
    until(lambda:info().get('restored')==1 and aligned(),'recovery')
    assert a.sequences[k+1][0]>=1 and info()['retries']==1
    assert d.status(sw)['armed']
    print('real timeout recovery ms', round((a.stamps[k+1]-a.stamps[k])*1000), 'new head',a.sequences[k+1][0],flush=True)
    stop()

    k=begin([504,'network'])
    until(lambda:info().get('restored')==1 and aligned(),'504 then network')
    assert info()['retries']==2 and a.stamps[k+1]-a.stamps[k]>=.47 and a.stamps[k+2]-a.stamps[k+1]>=1.45
    stop()
    for remember in [False,True]:
        k=begin([503,503,503],remember=remember)
        until(lambda:info().get('error')=='retry-paused','retry ceiling')
        assert len(a.sequences)==k+3 and info()['rows']==128
        assert d.status(sw)['armed']==remember
        if remember:
            auto.prepare(p)
            auto.metadata(p)
            p.evaluate('v.play()')
        until(lambda:info().get('rows')==128 and info().get('error')=='retry-paused','ceiling after reclaim')
        p.wait_for_timeout(940)
        assert len(a.sequences)==k+3 and info()['always']==remember
        until(lambda:d.view(p)['source']>=101,'original retained')
        ctl.click('open')
        assert ctl.visible('retry')
        ctl.click('retry')
        until(lambda:aligned() and not info().get('error'),'manual retry')
        assert info()['tracks']==1 and info()['rows']==128
        print('bounded retry, reload with persistent rule',remember,flush=True)
        stop()

    k=begin(['hold'])
    until(lambda:bool(a.held),'hold first')
    stamp=time.monotonic()
    p.evaluate('()=>{v.playbackRate=2;v.currentTime=184.08}')
    until(lambda:aligned() and d.view(p)['source']==193,'obsolete batch blocks current',2500)
    assert info()['cancelled']>=1 and a.sequences[k+1][0]==92
    print('cancelled stale request to first pair ms',round((time.monotonic()-stamp)*1000),flush=True)
    a.release()
    p.wait_for_timeout(350)
    assert not info()['error'] and not info()['retries']
    stop()

    k=begin(['ok','hold'])
    until(lambda:info().get('cache')==8,'first batch')
    p.evaluate('v.currentTime=184.08')
    until(lambda:bool(a.held),'hold distant batch')
    assert a.sequences[k+1][0]==92
    p.evaluate('v.currentTime=14.14')
    until(lambda:info().get('cancelled') and info()['cache']>=16,'cache boundary recovery',1700)
    assert a.sequences[k+2][0]==8 and aligned()
    print('cancel distant request on cached last row, next batch aligned',flush=True)
    stop()

    k=begin()
    until(lambda:info().get('cache',0)>=56,'buffered ahead',9200)
    p.evaluate('v.currentTime=110.44')
    until(lambda:aligned() and d.view(p)['source']==156,'buffered seek',1000)
    assert sum(55 in batch for batch in a.sequences[k:])==1
    print('110s buffered seek hit without second translation',flush=True)
    stop()

    k=begin([504])
    until(lambda:info().get('retrying')==1,'first failure')
    p.evaluate('v.pause()')
    p.wait_for_timeout(850)
    assert len(a.sequences)==k+1
    p.evaluate('()=>{v.currentTime=110.26;v.play()}')
    until(aligned,'resume after pause')
    assert a.sequences[k+1][0]==55
    stop()
    for fault,reason in [(429,'limit'),(403,'provider-denied'),(400,'provider-http'),('invalid','format'),('partial','format')]:
        k=begin([fault])
        until(lambda:info().get('error')==reason,'permanent '+reason)
        p.wait_for_timeout(650)
        assert len(a.sequences)==k+1 and not d.status(sw)['armed']
        stop()
    # 先打开停止按钮，再让模拟请求返回 504，避免菜单定位占用退避窗口。
    k=begin(['hold'])
    until(lambda:bool(a.held),'response pending before stop')
    ctl.click('open')
    stop_point=ctl.point('stop')
    a.release()
    until(lambda:info().get('retrying')==1,'stop during backoff')
    p.mouse.click(*stop_point)
    d.empty(p,sw)
    assert not p.evaluate('platformActions')
    p.wait_for_timeout(850)
    assert len(a.sequences)==k+1
    print('pause and seek, no retry after stop, 400/403/429/invalid UTF-8 terminal OK',flush=True)
    assert not (a.ft or a.other or a.breach or a.urlBody or a.blocked)
    print(json.dumps({'directCalls':len(a.calls),'ftCalls':a.ft,'policyErrors':a.breach}),flush=True)


def main():
    with d.sync_playwright() as pw, tempfile.TemporaryDirectory(prefix='ft-resilience-') as td:
        auto.make_long_media(td)
        ctx=pw.chromium.launch_persistent_context(td,channel='chrome',headless=True,locale='zh-CN',
            viewport={'width':1190,'height':790},ignore_default_args=['--disable-extensions'],
            args=['--host-resolver-rules=MAP * ~NOTFOUND','--no-first-run','--mute-audio',
                  '--disable-breakpad','--enable-unsafe-extension-debugging'])
        try:
            c=ctx.browser.new_browser_cdp_session()
            c.send('Extensions.loadUnpacked',{'path':d.EXT})
            c.detach()
            sw=ctx.service_workers[0] if ctx.service_workers else ctx.wait_for_event('serviceworker',timeout=14000)
            import account_fixture
            account_fixture.sign_in(ctx, sw)
            print('Chrome',ctx.browser.version,flush=True)
            a=Faults(ctx)
            run(ctx,ctx.new_page(),sw,a)
        finally:
            ctx.close()


if __name__=='__main__':
    main()
