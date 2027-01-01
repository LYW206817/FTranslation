"""Four release regressions through an isolated Chrome action and a loopback gateway."""
import argparse
from concurrent.futures import ThreadPoolExecutor
import importlib.util
import json
from pathlib import Path
import secrets
import tempfile
from threading import Event
import time

from account_server import Isolated, Upstream


def load_test(name):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(f'test-{name}.py'))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


public = load_test('public')
feed = load_test('feed')
WEB = 'https://example.com/'
ORIGINAL_POST = Upstream.do_POST


def provider(self):
    if self.server.scenario == 'desktop-busy' and not self.server.desktop_entered.is_set():
        self.server.desktop_entered.set()
        self.server.release_desktop.wait(timeout=12)
    if self.server.scenario == 'long-page':
        time.sleep(1.8)
        return ORIGINAL_POST(self)
    if self.server.scenario != 'provider-401':
        return ORIGINAL_POST(self)
    size = int(self.headers['Content-Length'])
    self.rfile.read(size)
    self.server.batches.append(size)
    body = b'{"error":{"message":"Synthetic upstream authentication rejection","code":"invalid_api_key"}}'
    self.send_response(401)
    self.send_header('Content-Type', 'application/json')
    self.send_header('Content-Length', str(len(body)))
    self.end_headers()
    self.wfile.write(body)


def register(page, worker, service, remember=False):
    page.goto(worker.url.rsplit('/', 1)[0] + '/account.html#register')
    page.wait_for_selector('#requestCode')
    email = 'release-regression@example.test'
    page.locator('#email').fill(email)
    page.locator('#requestCode').click()
    page.locator('#verifyCode').fill(service.codes.get(timeout=8))
    password = secrets.token_urlsafe(25)
    page.locator('#password').fill(password)
    if remember:
        page.get_by_label('保持登录').check()
    page.locator('.auth-submit').click()
    page.wait_for_selector('#usage')
    return email,password


def run(service, scenario):
    public.d.EXT = str(service.extension)
    service.upstream.scenario = scenario
    line = 'The tide reaches a quiet inlet and fills its rocky hollows before the shorebirds return to their winter feeding grounds.'
    count = 22 if scenario == 'long-page' else 1
    paragraphs = ''.join(f'<p style="margin:0 0 8px">Field note {i+1}. {line}</p>' for i in range(count))
    with public.session(signed_in=False) as (context, worker, _):
        offline = False
        delay_heartbeat = False
        heartbeats = []

        def route(request):
            url = request.request.url
            if offline and url.startswith(service.url + '/'):
                return request.abort()
            if delay_heartbeat and url == service.url + '/api/v1/account/heartbeat':
                heartbeats.append(request)
                return
            if url.startswith(('chrome-extension://', service.url + '/')):
                return request.continue_()
            if url.startswith(WEB):
                return request.fulfill(content_type='text/html',
                    body=f'<!doctype html><html lang=en><body><main>{paragraphs}</main></body></html>')
            if url == feed.FEED:
                return request.fulfill(content_type='text/html', body=feed.feed())
            if url == public.d.fx.Y or url.startswith('https://www.youtube.com/') and url.endswith('/local.webm'):
                return public.d.fx.serve(request)
            if url.startswith('https://www.tiktok.com/') and url.endswith('/local.webm'):
                return feed.d.fx.serve(request)
            return request.abort()

        context.route('**/*', route)
        recorded = []

        def record(response):
            path = response.url.removeprefix(service.url)
            if response.url.startswith(service.url) and path in ('/v1/chat/completions','/api/v1/auth/refresh'):
                recorded.append([path, response.status])

        context.on('response', record)
        page = context.pages[0]
        email,password = register(page, worker, service, scenario == 'offline-logout')
        if scenario == 'offline-logout':
            offline = True
            worker.evaluate("() => {const realNow=Date.now; Date.now=()=>realNow()+86400000;}")
            page.reload()
            page.get_by_role('button',name='退出本机登录').click()
            page.wait_for_selector('#signInForm')
            assert not worker.evaluate('()=>FTAccount.generation()')
            assert '无法确认服务器会话状态' in page.locator('#authNote').inner_text()
            assert not worker.evaluate("async()=>!!(await chrome.storage.session.get('ftAccount')).ftAccount")
            page.reload()
            page.wait_for_selector('#signInForm')
            return {'guest':True,'localSessionRemoved':True,'serverWarning':True}

        if scenario == 'long-page':
            # Keep the original 22 paragraphs and slow provider, with enough quota to complete all batches.
            service.api('/api/v1/admin/accounts/'+email+'/plan', {'plan':'standard','days':30}, admin=True)
        video_pages = {'video-changed':feed.FEED,'video-reload':public.d.fx.Y}
        page.goto(video_pages.get(scenario, WEB))
        page.bring_to_front()
        if scenario == 'video-changed':
            page.wait_for_function('videos.every(v=>v.readyState>=2)')
            page.evaluate('go(0)')
        popup = public.d.Popup(context, page, worker)
        opened = popup.eval('openedTarget')
        assert opened and opened.get('documentId'), opened
        if scenario == 'video-reload':
            page.evaluate('window.beforeRequestedReload = true')
            popup.eval("""void send('begin',{kind:'video',source:'en',target:'zh',
                provider:'microsoft',display:'dual',reload:true}); true""")
            page.wait_for_function('window.beforeRequestedReload===undefined')
            def claimed_in_new_document():
                return worker.evaluate("""async old => Object.entries(await chrome.storage.session.get())
                    .some(([key,run])=>key.startsWith('ftVideo.')&&run.reloadFrom===old&&run.doc&&run.doc!==old)""",
                    opened['documentId'])
            public.d.tick(page,claimed_in_new_document,'reload granted to new document')
            assert page.url == public.d.fx.Y and not service.batches
            return {'reloadedSameVideo':True,'claimedByNewDocument':True}
        if scenario in ('page-changed','video-changed'):
            if scenario == 'page-changed':
                delay_heartbeat = True
                worker.evaluate("() => {const realNow=Date.now; Date.now=()=>realNow()+61000;}")
                popup.eval("""window.pendingStart=send('begin',{kind:'page',source:'en',target:'zh',
                    provider:'ft',scope:'main',display:'dual'}); true""")
                public.d.tick(page,lambda:bool(heartbeats),'heartbeat in progress')
                page.evaluate("history.pushState({},'', '/next')")
                delay_heartbeat = False
                for heartbeat in heartbeats:
                    heartbeat.continue_()
                result = popup.eval('pendingStart')
                assert not page.locator('[data-ft-translation]').count()
            else:
                assert opened.get('media'), opened
                page.evaluate('go(1)')
                result = popup.eval("send('begin',{kind:'video',source:'en',target:'zh',provider:'ft',display:'dual'})")
            assert result == {'ok':False,'error':'page-changed'}, result
            assert not recorded and not service.batches
            assert worker.evaluate("""async()=>!Object.keys(await chrome.storage.session.get()).some(k=>/^ft(Page|Video)\\./.test(k))""")
            popup.close()
            return {'staleSelectionRejected':True,'billedRequests':0}

        popup.set('#pageService','ft')
        public.d.tick(page,lambda:popup.eval("document.querySelector('#pageService').value")=='ft','FT selected')
        popup.direction('en')
        if scenario == 'desktop-busy':
            service.upstream.desktop_entered = Event()
            service.upstream.release_desktop = Event()
            desktop = service.api('/api/v1/auth/login',{
                'email':email,'password':password,'deviceName':'Synthetic desktop',
                'deviceFingerprint':'test-desktop-' + secrets.token_hex(12)
            })
            with ThreadPoolExecutor(max_workers=1) as pool:
                body = {'model':'qwen-mt-flash','messages':[{'role':'user','content':'A desktop translation.'}]}
                pending = pool.submit(service.api,'/v1/chat/completions',body,token=desktop['accessToken'])
                try:
                    assert service.upstream.desktop_entered.wait(timeout=4)
                    assert popup.press('#run')
                    public.d.tick(page,lambda:['/v1/chat/completions',429] in recorded,'text pool busy')
                finally:
                    service.upstream.release_desktop.set()
                assert pending.result(timeout=5)['choices']
                page.wait_for_selector('[data-ft-translation]')
            assert recorded==[['/v1/chat/completions',429],['/v1/chat/completions',200]], recorded
            assert len(service.batches)==2 and service.stats()['totals']['billedRequests']==1
            return {'http':recorded,'desktopAndExtensionUpstreamCalls':2,'extensionBilledRequests':1}

        assert popup.press('#run')
        if scenario == 'provider-401':
            public.d.tick(page,lambda:bool(recorded),'upstream rejection')
            public.d.tick(page,lambda:'所选翻译服务拒绝' in popup.eval("document.querySelector('#pageHint').textContent"),
                          'provider rejection displayed')
            assert len(service.batches)==1 and service.stats()['totals']['billedRequests']==0
            assert recorded==[['/v1/chat/completions',401]] and worker.evaluate('()=>!!FTAccount.generation()'), recorded
            return {'http':recorded,'billedRequests':0,'accountActive':True}

        page.wait_for_function("document.querySelectorAll('[data-ft-translation]').length===22", timeout=18000)
        totals = service.stats()['totals']
        assert len(service.batches)>=3 and totals['billedRequests']==len(service.batches), totals
        assert totals['billedChars']==sum(service.batches)
        assert len(recorded)==len(service.batches) and all(status==200 for _,status in recorded), recorded
        return {'paragraphs':22,'billedRequests':len(service.batches),'billedChars':totals['billedChars'],'http':recorded}


if __name__ == '__main__':
    cases = ('long-page','desktop-busy','provider-401','offline-logout','page-changed','video-changed','video-reload')
    parser = argparse.ArgumentParser()
    parser.add_argument('scenario', choices=cases, nargs='*', metavar='scenario')
    args = parser.parse_args()
    Upstream.do_POST = provider
    for case in args.scenario or cases:
        with tempfile.TemporaryDirectory(prefix='ft-p1-regression-') as temporary:
            with Isolated(temporary).running() as service:
                print(json.dumps({'scenario':case,**run(service,case)},ensure_ascii=False),flush=True)
