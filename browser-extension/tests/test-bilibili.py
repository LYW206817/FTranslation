"""Bilibili catalog races and part changes through the Chrome MV3 player controls."""
import argparse
import importlib.util
import json
import tempfile
from pathlib import Path
from urllib.parse import parse_qs, urlsplit

from playwright.sync_api import Error as PlaywrightError

spec = importlib.util.spec_from_file_location('auto', Path(__file__).with_name('test-autoload.py'))
auto = importlib.util.module_from_spec(spec)
spec.loader.exec_module(auto)
d, fx = auto.d, auto.fx
NEXT_BVID = 'BVqa87654321'
BASE = 'https://aisubtitle.hdslb.com/bfs/subtitle/'
MARKERS = {'old': 201, 'current': 301, 'wrong': 401, 'part': 501, 'next': 601, 'auto': 701}


def descriptor(name, lang='en'):
    return {'lan': lang, 'ai_type': int(lang.startswith('ai-')), 'subtitle_url': BASE + name + '.json'}


class Audit(auto.Audit):
    def __init__(self, ctx):
        super().__init__(ctx, False)
        self.engine = 'microsoft'
        self.held = None
        self.held_provider = None
        self.pending_provider = set()
        self.peak = 0
        self.files = []
        self.hold_provider = False
        ctx.on('requestfinished', lambda r: self.pending_provider.discard(r))
        ctx.on('requestfailed', lambda r: self.pending_provider.discard(r))

    def sent(self, request):
        super().sent(request)
        if urlsplit(request.url).hostname in d.HOSTS.values():
            self.pending_provider.add(request)
            self.peak = max(self.peak, len(self.pending_provider))

    def route(self, route):
        url = urlsplit(route.request.url)
        if url.hostname == 'www.bilibili.com' and url.path.startswith('/video/'):
            return route.fulfill(content_type='text/html;charset=utf-8', body=d.scene(True))
        if url.hostname == 'api.bilibili.com' and url.path == '/x/player/wbi/v2':
            args = {k: v[0] for k, v in parse_qs(url.query).items()}
            name, cid = args['fixture'], int(args['cid'])
            bvid = NEXT_BVID if name == 'next' else auto.BVID
            tracks = [] if name == 'guest' else [descriptor(name)]
            if name in ('current', 'part', 'next'):
                tracks = [descriptor('auto', 'ai-en'), descriptor('fr', 'fr-FR'), *tracks,
                          descriptor(name + '-zh', 'ai-zh')]
            data = {'code': 0, 'data': {'bvid': bvid, 'cid': cid, 'aid': 456,
                    'login_mid': 0 if name == 'guest' else 7, 'subtitle': {'subtitles': tracks}}}
            if name == 'old':
                self.held = (route, data)
                return
            return route.fulfill(headers=auto.HEAD, json=data)
        if route.request.url.startswith(BASE):
            name = Path(url.path).stem
            self.files.append(name)
            assert not {'cookie', 'referer', 'authorization'} & set(route.request.headers)
            if name == 'unreadable':
                return route.fulfill(headers=auto.HEAD, status=403, body='')
            stem = name.removesuffix('-zh')
            start = MARKERS[stem]
            text = (lambda n: f'平台字幕第 {n} 句') if stem != name else (
                lambda n: f'Room {n} is ready for the next meeting.')
            return route.fulfill(headers=auto.HEAD, json={'body': [
                {'from': i * 2, 'to': i * 2 + 1.8, 'content': text(start + i)} for i in range(12)]})
        if self.hold_provider and url.hostname in d.HOSTS.values():
            assert self.held_provider is None
            self.held_provider = route
            return
        return super().route(route)

    def respond(self):
        route, data = self.held
        self.held = None
        route.fulfill(headers=auto.HEAD, json=data)


def catalog(page, fixture, cid=3, *, wait=True, xhr=False):
    page.evaluate("""([url,wait,xhr])=>{
      if(xhr){
        const request=new XMLHttpRequest();
        request.open('GET',url);request.responseType='json';request.send();
        return;
      }
      const pending=fetch(url).then(r=>r.json());
      if(wait)return pending.then(()=>true);
    }""", [f'{auto.API.split("?")[0]}?aid=456&cid={cid}&fixture={fixture}', wait, xhr])


def run(ctx, page, sw, audit, scenario):
    controls = auto.ui.Controls(ctx, page)

    def start(remember=False, chinese=False):
        controls.click('open')
        if chinese:
            page.mouse.click(*controls.point('source'))
            page.keyboard.press('End')
            page.keyboard.press('Enter')
        if remember:
            controls.click('always')
        page.evaluate('()=>{v.playbackRate=0;v.currentTime=.24;return v.play()}')
        controls.click('start')

    def stop():
        if not controls.visible('close'):
            controls.click('open')
        controls.click('stop')
        d.empty(page, sw)

    def state(expected):
        try:
            d.tick(page, lambda: d.info(sw).get('availability') == expected, expected, 2500)
        except AssertionError as error:
            raise AssertionError((expected, d.info(sw).get('availability'), audit.files)) from error

    def pair(marker):
        def matches():
            frame = d.view(page)
            return frame['active'] and frame['source'] == frame['target'] == marker

        try:
            d.tick(page, matches, f'bilingual cue {marker}', 3200)
        except AssertionError as error:
            raise AssertionError((marker, d.view(page), audit.files)) from error

    auto.prepare(page, fx.B)
    if scenario in ('order', 'cid'):
        if scenario == 'order':
            catalog(page, 'old', xhr=True)
            d.tick(page, lambda: audit.held is not None, 'old directory inflight', 1200)
        catalog(page, 'current')
        if scenario == 'order':
            audit.respond()
        else:
            catalog(page, 'wrong', 4)
        # Let both site requests finish before authorizing the extension.
        page.wait_for_timeout(240)
        assert not audit.files
        start()
        pair(301)
        assert sorted(audit.files) == ['current', 'current-zh'], audit.files
        assert d.info(sw)['platformRows'] == 12 and not audit.calls
        stop()
    elif scenario == 'language':
        catalog(page, 'current')
        start(chinese=True)
        pair(301)
        info = d.info(sw)
        assert info['source'] == 'zh' and info['platformRows'] == 12 and not audit.calls, info
        assert sorted(audit.files) == ['current', 'current-zh'], audit.files
        stop()
    elif scenario == 'switch':
        audit.hold_provider = True
        catalog(page, 'wrong')
        catalog(page, 'old', xhr=True)
        d.tick(page, lambda: audit.held is not None, 'old directory inflight', 1200)
        start(remember=True)
        d.tick(page, lambda: audit.held_provider is not None, 'old provider inflight', 2500)

        def switch(url, cid, bvid):
            page.evaluate("""([url,cid,bvid])=>{
              const player=document.getElementById('bilibili-player');
              player.dataset.cid=String(cid);player.dataset.bvid=bvid;
              window.__INITIAL_STATE__.videoData.bvid=bvid;
              if(cid===5)window.__INITIAL_STATE__.videoData={bvid,aid:456,cid,pages:[{cid}]};
              history.pushState({},'',url);v.currentTime=.24;
            }""", [url, cid, bvid])

        switch(fx.B + '?p=2', 4, auto.BVID)
        catalog(page, 'part', 4)
        pair(501)
        audit.respond()
        # Release the completed service response, if Chrome has not already cancelled it.
        route = audit.held_provider
        try:
            d.Audit.route(audit, route)
        except PlaywrightError:
            pass
        page.wait_for_timeout(420)
        assert d.view(page)['source'] == d.view(page)['target'] == 501, d.view(page)
        switch(fx.B.replace(auto.BVID, NEXT_BVID), 5, NEXT_BVID)
        catalog(page, 'next', 5)
        pair(601)
        assert audit.files[0] == 'wrong' and set(audit.files[1:]) == {'part', 'part-zh', 'next', 'next-zh'}, audit.files
        assert len(audit.calls) == 1 and d.info(sw)['platformRows'] == 12 and audit.peak == 1
        budget = sw.evaluate("async()=> Object.entries(await chrome.storage.session.get(null)).find(([key])=>key.startsWith('ftVideoGrant.'))?.[1].sent")
        assert budget == sum(r['chars'] for r in audit.calls)
        stop()
    else:
        def notice(kind):
            page.evaluate("""kind=>{
              const cc=document.querySelector('.bpx-player-ctrl-subtitle');
              cc.insertAdjacentHTML('beforeend',
                '<div class="bpx-player-ctrl-subtitle-language-unlogin-content" '+
                (kind==='login'?'':'hidden')+'>登录后查看字幕</div>');
              if(kind!=='login')cc.insertAdjacentHTML('beforeend',
                '<div class="bpx-player-ctrl-subtitle-nolan">暂无字幕</div>');
            }""", kind)

        for name, expected in [('guest', 'absent'), ('guest', 'login'), ('unreadable', 'unreadable')]:
            auto.prepare(page, fx.B)
            notice(expected)
            catalog(page, name)
            start()
            state(expected)
            assert controls.visible('continue') == (expected == 'absent')
            assert not audit.calls
            stop()
        assert audit.files == ['unreadable'], audit.files

    assert not page.evaluate('platformActions')
    assert not (audit.ft or audit.other or audit.breach or audit.blocked or audit.urlBody), audit.totals()
    print(json.dumps(dict(scenario=scenario, files=audit.files, providerCalls=len(audit.calls),
                          chars=sum(r['chars'] for r in audit.calls), peak=audit.peak)), flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('scenario', choices=['order', 'cid', 'language', 'switch', 'status'])
    parser.add_argument('--extension', default=d.EXT)
    opts = parser.parse_args()
    with d.sync_playwright() as pw, tempfile.TemporaryDirectory(prefix='ft-bili-') as td:
        ctx = pw.chromium.launch_persistent_context(td, channel='chrome', headless=True, locale='zh-CN',
            viewport={'width':1190,'height':790}, ignore_default_args=['--disable-extensions'],
            args=['--mute-audio','--enable-unsafe-extension-debugging','--host-resolver-rules=MAP * ~NOTFOUND'])
        try:
            cdp = ctx.browser.new_browser_cdp_session()
            cdp.send('Extensions.loadUnpacked', {'path': str(Path(opts.extension).resolve())})
            cdp.detach()
            sw = ctx.service_workers[0] if ctx.service_workers else ctx.wait_for_event('serviceworker', timeout=14000)
            import account_fixture
            account_fixture.sign_in(ctx, sw)
            print('Chrome', ctx.browser.version, sw.evaluate('chrome.runtime.getManifest().version'), flush=True)
            run(ctx, ctx.new_page(), sw, Audit(ctx), opts.scenario)
        finally:
            ctx.close()
