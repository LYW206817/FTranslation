"""Off-line browser integration for non-default webpage, selection, input and float language pairs."""
import importlib.util
import json
from pathlib import Path
import shutil
import tempfile
from urllib.parse import parse_qs, urlsplit


BASE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location('public', BASE / 'test-public.py')
public = importlib.util.module_from_spec(spec)
spec.loader.exec_module(public)
d = public.d
HOST = 'https://languages.ft-lab.test'
EN = 'The campus map lists the studio and the library.'
FR = 'Le quartier prépare une fête pour les familles.'
KO = '한글 문장으로 연습을 합니다.'
JA = '図書館の前でみんなに会います。'
ES_MX = 'Qué padre, vamos por unos elotes en la plaza.'
TEXT = {'body': EN, 'selection': FR, 'float': JA, 'rtl': ES_MX}
TARGET = {'ja': '地図には工房と図書館が載っています。', 'de': 'Das Viertel bereitet ein Familienfest vor.',
          'es': 'Practicamos con una oración en coreano.', 'ru': 'Мы встретимся перед библиотекой.',
          'ar': 'هذا رائع، لنذهب لشراء الذرة في الساحة.'}


def fixture(folder):
    root = Path(folder) / 'extension'
    shutil.copytree(d.EXT, root)
    manifest = root / 'manifest.json'
    data = json.loads(manifest.read_text(encoding='utf-8-sig'))
    # Native permission approval is unavailable headlessly. Only this disposable copy has it granted.
    data['host_permissions'].extend(data['optional_host_permissions'])
    manifest.write_text(json.dumps(data, ensure_ascii=False), encoding='utf-8')
    return root


def run(ctx, worker):
    requests = []
    tested = []

    def intercept(route):
        request = route.request
        url = urlsplit(request.url)
        if request.url.startswith(HOST + '/'):
            name = url.path[1:]
            body = f'<p id="sample">{TEXT[name]}</p>' if name in TEXT else '<textarea id="writing"></textarea>'
            return route.fulfill(content_type='text/html;charset=utf-8',
                                 body='<!doctype html><meta charset=utf-8><main>' + body + '</main>')
        if url.hostname in d.HOSTS.values() and request.service_worker:
            assert request.method == 'POST'
            assert not any(request.headers.get(name) for name in ('cookie','authorization','referer'))
            params = parse_qs(url.query)
            google = url.hostname == d.HOSTS['google']
            source = params.get('sl' if google else 'from', ['auto'])[0]
            target = params['tl' if google else 'to'][0]
            lines = parse_qs(request.post_data)['q'] if google else request.post_data_json
            requests.append(('google' if google else 'microsoft', source, target, lines))
            out = [TARGET[target] for _ in lines]
            if google:
                return route.fulfill(json=[[text, 'fr'] for text in out] if source == 'auto' else out)
            return route.fulfill(json=[{'translations':[{'text': text, 'to': target}]} for text in out])
        if url.scheme == 'chrome-extension':
            return route.continue_()
        return route.abort()

    ctx.route('**/*', intercept)

    def open_page(name):
        page = ctx.new_page()
        page.bring_to_front()
        page.route(HOST+'/**',intercept)
        response = page.goto(HOST + '/' + name, wait_until='domcontentloaded')
        assert response and response.ok, name
        return page

    def send(pop, op, **params):
        result = pop.eval(f'send({json.dumps(op)},{json.dumps(params)})')
        assert result and result['ok'], result
        return result

    def translation(page, lang):
        page.locator('#sample [data-ft-translation]').wait_for()
        actual = page.locator('#sample [data-ft-translation]').evaluate(
            "e => [e.shadowRoot.firstElementChild.lang, e.shadowRoot.textContent]")
        assert actual == [lang, TARGET[lang]], (actual, requests)

    page = open_page('body')
    pop = public.popup(ctx, page, worker)
    send(pop, 'glossary-save', source='en', version='', enabled=True, text='campus map => 校园地图')
    send(pop, 'begin', kind='page', source='en', target='ja', provider='microsoft', scope='main', display='dual')
    translation(page, 'ja')
    assert requests[-1] == ('microsoft', 'en', 'ja', [EN]), 'the existing English-Chinese glossary must not affect Japanese'
    assert send(pop, 'status', kind='page')['target'] == 'ja'
    send(pop, 'stop', kind='page')
    pop.close()
    page.close()
    tested.append('page')

    page = open_page('selection')
    pop = public.popup(ctx, page, worker)
    send(pop, 'begin', kind='page', source='auto', target='de', provider='google', scope='tools', display='dual')
    pop.close()
    page.locator('#sample').evaluate("node => getSelection().setBaseAndExtent(node.firstChild,0,node.firstChild,node.textContent.length)")
    page.keyboard.press('Shift')
    page.get_by_role('button', name='翻译选中文字').click()
    point = page.locator('[data-ft-reader-tool] output[lang=de]')
    point.wait_for()
    assert point.inner_text() == TARGET['de']
    assert requests[-1] == ('google', 'auto', 'de', [FR])
    page.close()
    tested.append('selection')

    page = open_page('input')
    pop = public.popup(ctx, page, worker)
    send(pop, 'input-begin', source='ko', target='es', provider='microsoft')
    status = send(pop, 'status', kind='input')
    assert (status['source'], status['target']) == ('ko', 'es')
    pop.close()
    box = page.locator('#writing')
    box.fill(KO)
    box.press('Control+a')
    box.press('Alt+Shift+KeyI')
    d.tick(page, lambda:requests[-1] == ('microsoft', 'ko', 'es', [KO]), 'Korean input request')
    page.wait_for_timeout(250)
    box.press('Alt+Shift+KeyR')
    d.tick(page, lambda:box.input_value()==TARGET['es'], 'selected Korean text replaced with Spanish')
    page.close()
    tested.append('input')

    page = open_page('rtl')
    pop = public.popup(ctx, page, worker)
    args = "{kind:'page',scope:'main',display:'dual',source:'es-MX',target:'ar'}"
    send(pop, 'begin', kind='page', source='es-MX', target='ar', provider='microsoft', scope='main', display='dual')
    translation(page, 'ar')
    assert requests[-1] == ('microsoft', 'es-MX', 'ar', [ES_MX])
    assert page.locator('#sample [data-ft-translation]').evaluate(
        "e => getComputedStyle(e.shadowRoot.firstElementChild).direction") == 'rtl'
    before = len(requests)
    assert pop.eval("send('begin',{..."+args+",provider:'google'})") == {'ok':False,'error':'language-provider'}
    assert pop.eval("send('input-begin',{source:'es-MX',target:'ar',provider:'google'})") == {'ok':False,'error':'language-provider'}
    assert send(pop, 'status', kind='page')['provider'] == 'microsoft'
    assert len(requests) == before
    send(pop, 'stop', kind='page')
    pop.close()
    page.close()
    tested.append('provider-specific variant and RTL')

    settings = ctx.new_page()
    settings.goto(worker.url.rsplit('/', 1)[0]+'/options.html#pageFloat')
    for control, query in (('floatDirection','Japanese'),('floatTarget','ru')):
        settings.locator('#'+control).click()
        search = settings.locator('.ft-language-menu:popover-open input')
        search.fill(query)
        settings.locator('.ft-language-menu:popover-open [data-highlight]').click()
    settings.get_by_role('button', name='开启浮标').click()
    d.tick(settings, lambda:worker.evaluate("async()=>{const {ftPageFloat:p}=await chrome.storage.local.get('ftPageFloat');"
                                             "return p?.enabled&&p.source==='ja'&&p.target==='ru'}"),'saved float pair')
    settings.locator('nav [href="#general"]').click()
    settings.locator('[data-choice=display] [data-pick=target]').click()
    settings.locator('[data-choice=display] [data-pick=target][aria-pressed=true]').wait_for()
    settings.locator('nav [href="#pageFloat"]').click()
    page = open_page('float')
    page.locator('[data-ft-page-float]').click()
    translation(page, 'ru')
    assert requests[-1] == ('microsoft', 'ja', 'ru', [JA])
    assert worker.evaluate("""async()=> Object.values(await chrome.storage.session.get(null))
        .some(run=>run?.floating && run.scope==='main' && run.display==='target')""")
    tested.append('general reading defaults with separate float language')
    tested.append('float')

    settings.bring_to_front()
    settings.locator('#floatDirection').select_option('es-MX')
    settings.locator('#floatTarget').select_option('ar')
    d.tick(settings, lambda:worker.evaluate("async()=>{const {ftPageFloat:p}=await chrome.storage.local.get('ftPageFloat');"
                                             "return p?.enabled&&p.source==='es-MX'&&p.target==='ar'}"),'saved exclusive float pair')
    page.bring_to_front()
    pop = public.popup(ctx, page, worker)
    switched = pop.eval("""(async()=>{
      const {ftPopupPreferences}=await chrome.storage.local.get('ftPopupPreferences');
      const previous=ftPopupPreferences||FTServices.defaults();
      return send('popup-settings',{previous,preferences:{...previous,providers:{...previous.providers,page:'google'}}});
    })()""")
    assert switched['ok'], switched
    pop.close()
    float_button = page.locator('[data-ft-page-float][data-state="language-provider"]')
    float_button.click()
    page.wait_for_timeout(200)
    assert len(requests) == 5
    settings.bring_to_front()
    d.tick(settings, lambda:settings.locator('#floatDirection option[value="es-MX"]').evaluate('e=>e.selected&&e.disabled'),
           'exclusive locale remains selected and visibly disabled after switching provider')
    assert settings.locator('#floatStatus').get_by_text('当前服务不支持已保存的语向，请重新选择。').is_visible()
    tested.append('float provider switch blocks unsupported pair')
    print(json.dumps({'passed': tested, 'syntheticProviderCalls': len(requests)}, ensure_ascii=False), flush=True)


if __name__ == '__main__':
    with d.sync_playwright() as playwright, tempfile.TemporaryDirectory(prefix='ft-web-languages-') as folder:
        path = Path(folder)
        extension = fixture(path)
        ctx = playwright.chromium.launch_persistent_context(path/'profile', channel='chrome', headless=True,
            viewport={'width':1100,'height':740}, ignore_default_args=['--disable-extensions'],
            args=['--enable-unsafe-extension-debugging','--no-proxy-server','--host-resolver-rules=MAP * ~NOTFOUND'])
        try:
            cdp = ctx.browser.new_browser_cdp_session()
            cdp.send('Extensions.loadUnpacked', {'path':str(extension)})
            cdp.detach()
            worker = ctx.service_workers[0] if ctx.service_workers else ctx.wait_for_event('serviceworker')
            import account_fixture
            account_fixture.sign_in(ctx, worker)
            print('Chrome', ctx.browser.version, flush=True)
            run(ctx, worker)
        finally:
            ctx.close()
