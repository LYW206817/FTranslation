"""网页浮标的离线浏览器验收。默认运行原包无权和隔离预授权夹具两组。"""
import importlib.util
import json
from pathlib import Path
import shutil
import tempfile
from time import monotonic
from urllib.parse import urlsplit

BASE = Path(__file__).resolve().parent
EXTENSION = BASE.parent / 'extension'
spec = importlib.util.spec_from_file_location('page_checks', BASE / 'test-page.py')
checks = importlib.util.module_from_spec(spec)
spec.loader.exec_module(checks)
public = checks.public
d = checks.d
HOST = 'float.ft-lab.test'
OFF = 'off.float-lab.test'
ORIGINS = ['http://*/*', 'https://*/*']
FLOAT = '[data-ft-page-float]'
MAIN = '[data-ft-translation]'
KEY = 'ftPageFloat'


class Lab(checks.Mock):
    def __init__(self, ctx):
        super().__init__(ctx)
        self.held_scripts = {}

    def route(self, route):
        req = route.request
        url = urlsplit(req.url)
        if url.scheme == 'chrome-extension':
            return route.continue_()
        if url.hostname == HOST and url.path == '/pause-parser.js':
            self.held_scripts[req.url] = route
            return
        return super().route(route)


def open_doc(ctx, lab, url, body, *, page=None, commit=False):
    lab.docs[url] = checks.sheet(body)
    page = page or ctx.new_page()
    page.bring_to_front()
    response = page.goto(url, wait_until='commit' if commit else 'domcontentloaded')
    assert response and response.status == 200, url
    return page


def settings_page(ctx, worker):
    page = ctx.new_page()
    page.goto(worker.url.rsplit('/', 1)[0]+'/options.html#pageFloat')
    page.locator('#floatEnable:enabled').wait_for(timeout=5500)
    return page


def host_permission(worker):
    return worker.evaluate('origins=>chrome.permissions.contains({origins})',ORIGINS)


def float_setting(worker):
    return worker.evaluate('(async key=>(await chrome.storage.local.get(key))[key]??null)',KEY)


def registration(worker):
    return worker.evaluate("""async()=> (await chrome.scripting.getRegisteredContentScripts())
        .find(script=>script.id==='ft-page-float')??null""")


def active_pages(worker):
    return worker.evaluate("""async()=>Object.entries(await chrome.storage.session.get(null))
        .filter(([key])=>/^ftPage\\.\\d+$/.test(key)).map(([,run])=>run)""")


def set_rule(settings, host, *, deny='', disabled=False):
    settings.bring_to_front()
    settings.locator('nav [href="#sites"]').click()
    if not settings.locator('#rangeOptions').evaluate('node=>node.open'):
        settings.locator('#rangeOptions summary').click()
    settings.locator('#host').fill(host)
    # 切换域名时先恢复可编辑状态，避免上一个停用选项留下 disabled。
    settings.locator('#mode').select_option('manual')
    settings.locator('#scope').select_option('main')
    settings.locator('#input').select_option('replace')
    settings.locator('#subdomains').set_checked(False)
    settings.locator('#allowPaths').fill('')
    settings.locator('#denyPaths').fill(deny)
    settings.locator('#bodySelectors').fill('')
    settings.locator('#excludeSelectors').fill('')
    if disabled:
        settings.locator('#mode').select_option('off')
    settings.get_by_role('button',name='保存规则').click()
    settings.get_by_text('已保存 '+host+' 的规则。',exact=True).wait_for()


def trusted_click(page):
    page.bring_to_front()
    host=page.locator(FLOAT)
    host.wait_for(state='visible')
    box=host.bounding_box()
    assert box and box['width']>4 and box['height']>4, box
    page.mouse.click(box['x']+box['width']/2,box['y']+box['height']/2)


def float_state(page):
    host=page.locator(FLOAT)
    return host.get_attribute('data-state') if host.count() else None


def quiet(lab, page, before, ms=440):
    page.wait_for_timeout(ms)
    lab.flush()
    assert len(lab.batches)==before, lab.summary(before)


def open_float_toggle(ctx, worker, page, enabled):
    page.bring_to_front()
    pop=public.popup(ctx,page,worker)
    assert pop.press('#more')
    assert pop.eval(f"document.querySelector('button#floatToggle').getAttribute('aria-pressed')==='{str(enabled).lower()}'")
    return pop


def default_without_permission(ctx, worker, lab):
    assert not host_permission(worker)
    assert not (float_setting(worker) or {}).get('enabled')
    assert registration(worker) is None
    page=open_doc(ctx,lab,'https://'+HOST+'/ungranted',
                  '<main><p>Unapproved test text should not leave.</p></main>')
    quiet(lab,page,0)
    assert not page.locator(FLOAT).count() and active_pages(worker)==[]
    # 原包仍能沿工具栏 activeTab 授权进入当前页的立即翻译。
    pop=public.popup(ctx,page,worker)
    assert pop.press('#runFast')
    lab.wait(page,lambda:page.locator(MAIN).count()==1,'ungranted package popup fast translation')
    assert not host_permission(worker)
    fast=lab.summary()
    assert fast['requests']==1
    assert pop.press('#stop')
    lab.wait(page,lambda:not page.locator(MAIN).count() and active_pages(worker)==[],
             'restore popup-started translation')
    pop.close()
    worker.evaluate('''() => {
        const request=chrome.permissions.request.bind(chrome.permissions);
        chrome.permissions.request=async ({origins})=>{
            globalThis.ftTestFloatPrompt={origins,state:'pending'};
            try {
                const granted=await request({origins});
                ftTestFloatPrompt.state=granted?'granted':'denied';
                return granted;
            }catch(error){
                ftTestFloatPrompt.state=String(error);
                throw error;
            }
        };
    }''')
    toggle=open_float_toggle(ctx,worker,page,False)
    tabs_before=len(ctx.pages)
    assert toggle.press('#floatToggle')
    page.wait_for_timeout(950)
    granted=host_permission(worker)
    prompt=worker.evaluate('globalThis.ftTestFloatPrompt')
    assert prompt and prompt['origins']==ORIGINS and prompt['state'] in ('pending','granted','denied'), prompt
    assert len(ctx.pages)==tabs_before, [p.url for p in ctx.pages]
    assert not any(p.url.endswith('/options.html') for p in ctx.pages)
    return {'manifest':'production','initialOptionalHostGranted':False,
            'initialPosts':0,'initialFloat':False,'nativeGranted':granted,
            'fastPopupWithoutOptionalHosts':fast,
            'nativeRequestState':prompt['state'],'settingsTabsOpened':0}


def enable_fixture(options, worker, page):
    options.bring_to_front()
    options.locator('nav [href="#pageFloat"]').click()
    assert options.locator('#floatDirection').input_value()=='en'
    if not (float_setting(worker) or {}).get('enabled'):
        options.locator('#floatEnable').click()
    d.tick(page,lambda:(float_setting(worker) or {}).get('enabled') is True and
           registration(worker) is not None,'enable float with fixture permission',4500)
    script=registration(worker)
    assert script['runAt']=='document_start' and not script.get('allFrames'), script
    assert 'page-float.js' in script['js']
    return script


def verify_navigation(ctx,worker,lab):
    baseline=len(lab.batches)
    gate='https://'+HOST+'/pause-parser.js'
    top='<nav><p>privateMarker navigation outside main.</p></nav>'
    body=('<main><p id="first">The first public paragraph of this isolated fixture.</p>'
          '<div style="height:1000px"></div>'
          '<p id="second">The second public paragraph of this isolated fixture.</p>'
          '<div style="height:800px"></div>'
          '<p id="third">The third public paragraph of this isolated fixture.</p>'
          '<div style="height:1300px"></div>'
          '<p id="far">Far public paragraph beyond the initial three screens.</p></main>')
    page=open_doc(ctx,lab,'https://'+HOST+'/docs/open',
                  '<script src="'+gate+'"></script>'+top+body,commit=True)
    lab.wait(page,lambda:gate in lab.held_scripts,'html parser is held')
    try:
        lab.wait(page,lambda:float_state(page)=='ready','document-start float while parser is held')
        initial_state=page.evaluate('document.readyState')
        assert initial_state=='loading'
        assert page.locator(MAIN).count()==0 and len(lab.batches)==baseline and active_pages(worker)==[]
    finally:
        lab.held_scripts.pop(gate).fulfill(status=200,content_type='application/javascript',body='')
    page.wait_for_load_state('domcontentloaded')

    # 网页即使实例化鼠标事件，事件也不能成为用户授权。
    assert page.locator(FLOAT).evaluate('host=>host.shadowRoot===null')
    page.locator(FLOAT).evaluate("""host=>{
        host.click();
        host.dispatchEvent(new MouseEvent('click',{bubbles:true,composed:true,view:window}));
    }""")
    quiet(lab,page,baseline)
    assert float_state(page)=='ready' and active_pages(worker)==[]
    positions=page.evaluate("""()=>({height:innerHeight,...Object.fromEntries(
      ['first','second','third','far'].map(id=>[id,Math.round(document.getElementById(id).getBoundingClientRect().top)]))})""")
    assert positions['first']<positions['height']<positions['second']
    assert positions['height']+560<positions['third']<3*positions['height']<positions['far']
    started=monotonic()
    trusted_click(page)
    lab.wait(page,lambda:page.locator('#first '+MAIN).count()==1,'first visible translation after trusted click')
    first_ms=round((monotonic()-started)*1000)
    assert float_state(page)=='translated'
    assert any(run['scope']=='main' for run in active_pages(worker))
    assert not page.locator('nav '+MAIN).count()
    assert 'first public paragraph' in lab.batches[baseline][0]
    lab.wait(page,lambda:all(page.locator('#'+name+' '+MAIN).count() for name in ('second','third')),
             'next two screens translated ahead of any scroll')
    warm=lab.summary(baseline)
    assert not page.locator('#far '+MAIN).count()
    assert not any('Far public paragraph' in line for batch in lab.batches[baseline:] for line in batch)
    assert 1<=sum(any('third public paragraph' in line for line in batch) for batch in lab.batches[baseline:])<=2
    for target in ('#second','#third'):
        page.locator(target).scroll_into_view_if_needed()
        assert page.locator(target+' '+MAIN).count()==1
    quiet(lab,page,baseline+warm['requests'])
    far_baseline=len(lab.batches)
    page.locator('#far').scroll_into_view_if_needed()
    lab.wait(page,lambda:page.locator('#far '+MAIN).count()==1,'translate after scrolling beyond initial three screens')
    far_sent=lab.summary(far_baseline)
    assert far_sent['requests']==1 and far_sent['lines']==1
    assert 'Far public paragraph' in lab.batches[far_baseline][0]
    measured=lab.summary(baseline)
    prior=len(lab.batches)
    # 两种协议都通过真实注册，新导航后仍须有本次显式点击。
    http=open_doc(ctx,lab,'http://'+HOST+'/docs/fresh',
                  '<main><p>Unclicked HTTP document remains original.</p></main>')
    lab.wait(http,lambda:float_state(http)=='ready','float on new HTTP document')
    quiet(lab,http,prior)
    http.close()
    # 从已有网页跳到排除路径，不得沿用旧授权。
    old_id=next(run['id'] for run in active_pages(worker))
    blocked=open_doc(ctx,lab,'https://'+HOST+'/docs/private/entry',
                     '<main><p>privateMarker forbidden under the excluded path.</p></main>',page=page)
    quiet(lab,blocked,prior)
    assert not blocked.locator(FLOAT).count() and not blocked.locator(MAIN).count()
    assert all(run['id']!=old_id for run in active_pages(worker))
    disabled=open_doc(ctx,lab,'https://'+OFF+'/docs',
                      '<main><p>privateMarker disabled site remains original.</p></main>')
    quiet(lab,disabled,prior)
    assert not disabled.locator(FLOAT).count()
    disabled.close()
    blocked.close()
    return {'readyStateOnFirstMount':initial_state,'preGesturePosts':0,'syntheticGesturePosts':0,
            'firstMockMs':first_ms,'sourceTopPixels':positions,'firstAndNextTwoScreensTranslated':True,
            'beforeScrolling':warm,'scrollingWithinPrefetchAdditionalPosts':0,
            'beyondInitialRangePostsBeforeScroll':0,'beyondInitialRangeAfterScroll':far_sent,
            'ordinaryMainWithoutNavigation':True,
            'newHttpDocumentPosts':0,'blockedPathAndDisabledSitePosts':0,'translation':measured}



def verify_short_page_keyboard(ctx,worker,lab):
    beginning=len(lab.batches)
    body=('<main><p id="short-first">Public short page starts with this visible line.</p>'
          '<div style="height:940px"></div>'
          '<p id="short-next">Public short page ends on the next screen.</p></main>')
    page=open_doc(ctx,lab,'https://'+HOST+'/short',body)
    lab.wait(page,lambda:float_state(page)=='ready','short page float availability')
    metrics=page.evaluate("""()=>[innerHeight,document.scrollingElement.scrollHeight,
        document.getElementById('short-next').getBoundingClientRect().top]""")
    height,scroll_height,second_top=metrics
    assert height<second_top and scroll_height<=3*height, metrics
    trusted_click(page)
    lab.wait(page,lambda:all(page.locator('#'+paragraph+' '+MAIN).count()
                            for paragraph in ('short-first','short-next')),'two short-page rows coalesced')
    assert float_state(page)=='translated'
    initial=lab.summary(beginning)
    assert initial['requests']==1 and initial['lines']==2
    assert any('this visible line' in text for text in lab.batches[beginning])
    assert any('next screen' in text for text in lab.batches[beginning])
    kept=len(lab.batches)
    focused=lambda:page.evaluate("document.activeElement===document.querySelector('[data-ft-page-float]')")
    assert focused(),'mouse start must leave focus on the float'
    page.keyboard.press('Enter')
    lab.wait(page,lambda:float_state(page)=='paused' and not page.locator('#short-first '+MAIN).is_visible(),
             'Enter pauses and shows original')
    assert focused(),'pausing must preserve keyboard focus'
    quiet(lab,page,kept)
    page.keyboard.press('Space')
    lab.wait(page,lambda:float_state(page)=='translated' and page.locator('#short-first '+MAIN).is_visible(),
             'Space restores translated display')
    assert focused(),'continuing must preserve keyboard focus'
    quiet(lab,page,kept)
    page.close()
    return {'viewportHeight':height,'documentHeight':scroll_height,'secondTop':second_top,
            'combinedInitial':initial,'mouseStarted':True,'enterPaused':True,'spaceResumed':True,
            'focusRetained':True,'keyboardAdditionalPosts':0}


def verify_concurrency(ctx,worker,lab):
    count_before=len(lab.batches)
    lab.release=False
    lab.peak=0
    lab.page_peaks.clear()
    pages=[]
    for tab in (1,2):
        body=''.join(f'<p id="r{row}">Public concurrent tab {tab} paragraph {row} about a garden.</p>'
                     for row in range(12))
        page=open_doc(ctx,lab,'https://'+HOST+'/concurrency/'+str(tab),'<main>'+body+'</main>')
        lab.wait(page,lambda:float_state(page)=='ready','fresh float for tab '+str(tab))
        trusted_click(page)
        lab.wait(page,lambda:len(lab.queue)>=2*tab,'independent requests reached mock for tab '+str(tab))
        pages.append(page)
    assert lab.peak==4 and max(lab.page_peaks.values())==2, (lab.peak,lab.page_peaks)
    lab.release=True
    for page in pages:
        lab.wait(page,lambda:page.locator('#r11 '+MAIN).count()==1,'concurrent group completed')
    return pages, {'peak':lab.peak,'perTabPeak':dict(lab.page_peaks),**lab.summary(count_before)}


def authorized(ctx,worker,lab,options,revoke=False):
    set_rule(options,HOST,deny='/docs/private')
    set_rule(options,OFF,disabled=True)
    probe=open_doc(ctx,lab,'https://'+HOST+'/before-enable',
                   '<main><p>The float has not been enabled.</p></main>')
    if not (float_setting(worker) or {}).get('enabled'):
        # 保留真实授权 API，在已授权副本里延迟把结果交给后台。先关掉发起请求的弹窗。
        worker.evaluate('''() => {
            const request=chrome.permissions.request.bind(chrome.permissions);
            chrome.permissions.request=async data=>{
                chrome.permissions.request=request;
                const granted=await request(data);
                return new Promise(resolve=>{globalThis.ftTestFinishFloat=()=>resolve(granted);});
            };
        }''')
        toggle=open_float_toggle(ctx,worker,probe,False)
        assert toggle.press('#floatToggle')
        d.tick(probe,lambda:worker.evaluate("typeof globalThis.ftTestFinishFloat==='function'"),
               'Chrome authorization returned, held for popup close',4500)
        toggle.close()
        assert not (float_setting(worker) or {}).get('enabled')
        worker.evaluate('globalThis.ftTestFinishFloat()')
        lab.wait(probe,lambda:float_state(probe)=='ready','float enabled after closing toolbar popup')
        assert not active_pages(worker) and not lab.batches
    script=enable_fixture(options,worker,probe)
    navigation=verify_navigation(ctx,worker,lab)
    keyboard=verify_short_page_keyboard(ctx,worker,lab)
    pages,concurrency=verify_concurrency(ctx,worker,lab)
    sent=len(lab.batches)
    if revoke:
        removed=worker.evaluate('origins=>chrome.permissions.remove({origins})',ORIGINS)
        assert removed and not host_permission(worker)
    else:
        toggle=open_float_toggle(ctx,worker,probe,True)
        assert toggle.press('#floatToggle')
        d.tick(probe,lambda:toggle.eval("document.querySelector('#floatToggle').getAttribute('aria-pressed')==='false'"),
               'toolbar checkbox shows float turned off',4500)
        toggle.close()
    for page in pages:
        lab.wait(page,lambda:not page.locator(FLOAT).count() and not page.locator(MAIN).count(),
                 'float and its live translation cleared')
    d.tick(probe,lambda:registration(worker) is None and active_pages(worker)==[],
           'content script registration and grants cleared',4500)
    fresh=open_doc(ctx,lab,'https://'+HOST+'/after-disable',
                   '<main><p>Turning off avoids any new translation.</p></main>')
    quiet(lab,fresh,sent)
    assert not fresh.locator(FLOAT).count()
    return {'registration':script,'navigation':navigation,'shortPageKeyboard':keyboard,
            'concurrency':concurrency,
            'closure':'actual Chrome permission removal' if revoke else 'toolbar switch off',
            'requestsAfterClosure':0,'realProviderRequests':0,'ftGatewayRequests':lab.blocked}



def verify_webui_revocation(ctx,worker,lab,options):
    first=open_doc(ctx,lab,'https://'+HOST+'/before-revoke',
                   '<main><p>A public control for revoking optional web access.</p></main>')
    enable_fixture(options,worker,first)
    assert host_permission(worker)
    fresh=open_doc(ctx,lab,'https://'+HOST+'/on-revoke',
                   '<main><p id="latest">A visible document used for browser permission removal.</p></main>')
    lab.wait(fresh,lambda:float_state(fresh)=='ready','float before browser revocation')
    trusted_click(fresh)
    lab.wait(fresh,lambda:fresh.locator('#latest '+MAIN).count()==1,'translation before browser revocation')
    count=len(lab.batches)
    page=ctx.new_page()
    page.goto('chrome://extensions/?id='+urlsplit(worker.url).hostname)
    access=page.locator('extensions-runtime-host-permissions select')
    access.wait_for()
    assert access.input_value()=='ON_ALL_SITES'
    # Chrome 原生站点访问下拉框实际撤回本副本的广泛授权，触发 permissions.onRemoved。
    access.select_option('ON_CLICK')
    d.tick(page,lambda:not host_permission(worker) and registration(worker) is None,
           'Chrome on-click access removes broad hosts and content script',4500)
    lab.wait(fresh,lambda:not fresh.locator(FLOAT).count() and not fresh.locator(MAIN).count(),
             'browser permission removal clears live float and its translation')
    assert not active_pages(worker)
    fresh.reload(wait_until='domcontentloaded')
    quiet(lab,fresh,count)
    assert not fresh.locator(FLOAT).count()
    return {'browserSetting':'ON_ALL_SITES -> ON_CLICK','hostGrantedBefore':True,'hostGrantedAfter':False,
            'registrationAfter':None,'lateOrNewPosts':0,'liveFloatGone':True,'originalRestored':True}


def fixture_copy(directory):
    path=Path(directory)/'extension'
    shutil.copytree(EXTENSION,path)
    manifest=path/'manifest.json'
    data=json.loads(manifest.read_text(encoding='utf-8-sig'))
    assert set(data.get('optional_host_permissions',[]))==set(ORIGINS)
    assert not (set(data['host_permissions']) & set(ORIGINS))
    # 自动化不能接受浏览器原生同意框。这个短命副本只用于离线验证已授权后的路径。
    data['host_permissions'].extend(ORIGINS)
    manifest.write_text(json.dumps(data,ensure_ascii=False,indent=2),encoding='utf-8')
    return path


def run():
    original=d.EXT
    reports={}
    try:
        with public.session() as (ctx,worker,audit):
            audit.engine='microsoft'
            lab=Lab(ctx)
            production=default_without_permission(ctx,worker,lab)
            reports['production']=production
            if production['nativeGranted']:
                production['nativeRevocation']=authorized(ctx,worker,lab,settings_page(ctx,worker),revoke=True)
            else:
                assert not host_permission(worker) and len(lab.batches)==production['fastPopupWithoutOptionalHosts']['requests']
                assert not (float_setting(worker) or {}).get('enabled')
                assert registration(worker) is None
                production['nativeConsent']='headless native prompt did not grant hosts'
        with tempfile.TemporaryDirectory(prefix='ft-float-granted-') as temporary:
            d.EXT=str(fixture_copy(temporary))
            with public.session() as (ctx,worker,audit):
                audit.engine='microsoft'
                lab=Lab(ctx)
                assert host_permission(worker) and not (float_setting(worker) or {}).get('enabled')
                options=settings_page(ctx,worker)
                reports['isolatedGrantedFixture']=authorized(ctx,worker,lab,options)
                reports['isolatedGrantedFixture']['enabledAfterPopupClosed']=True
                reports['isolatedGrantedFixture']['browserRevocation']=verify_webui_revocation(ctx,worker,lab,options)
                assert not audit.ft and not audit.violation and not lab.blocked
        print(json.dumps(reports,ensure_ascii=False,indent=2),flush=True)
    finally:
        d.EXT=original


if __name__=='__main__':
    run()
