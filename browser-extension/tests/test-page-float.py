"""网页浮标的离线浏览器验收。默认运行原包无权和隔离预授权夹具两组。"""
import importlib.util
import json
from pathlib import Path
import shutil
import tempfile
from time import monotonic
from urllib.parse import urlsplit

import account_fixture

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
    assert pop.press('#settings') and pop.press('#more')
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
    assert pop.press('#shortcuts') and pop.press('#runFast')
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
    # 浮标只在当前页切换显示，也要把暂停状态带到下一文档。
    pop=public.popup(ctx,page,worker)
    assert pop.set('#pageDisplay','target')=='target'
    lab.wait(page,lambda:any(r['display']=='target' for r in active_pages(worker)),'target mode before using float')
    pop.close()
    lab.wait(page,lambda:float_state(page)=='translated','float before pausing for navigation')
    trusted_click(page)
    assert float_state(page)=='paused'
    before_follow=len(lab.batches)
    page=open_doc(ctx,lab,'https://'+HOST+'/docs/next',
                  '<main><p id="followed">This second public page follows the paused reading mode.</p></main>',page=page)
    lab.wait(page,lambda:float_state(page)=='paused','same-tab navigation keeps float paused')
    quiet(lab,page,before_follow)
    assert not page.locator(MAIN).count()
    trusted_click(page)
    lab.wait(page,lambda:page.locator('#followed '+MAIN).is_visible(),'float resumes translation on next page')
    assert page.locator('#followed').evaluate('node=>getComputedStyle(node).fontSize')=='0px'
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
            'ordinaryMainWithoutNavigation':True,'sameTabFloatPause':True,
            'newHttpDocumentPosts':0,'blockedPathAndDisabledSitePosts':0,'translation':measured}



def drag(page,start,dx,dy,cancel=False):
    x,y=start
    page.mouse.move(x,y)
    page.mouse.down()
    page.mouse.move(x+dx,y+dy,steps=8)
    if cancel:
        page.keyboard.press('Escape')
    page.mouse.up()
    page.wait_for_timeout(160)


def verify_float_position(ctx,worker,lab):
    before=len(lab.batches)
    page=open_doc(ctx,lab,'https://'+HOST+'/position','<main><p>This example must stay untranslated.</p></main>')
    lab.wait(page,lambda:float_state(page)=='ready','float ready for drag')
    box=lambda:page.locator(FLOAT).bounding_box()
    center=lambda b:(b['x']+b['width']/2,b['y']+b['height']/2)
    def at_right(b):
        return abs(b['x']+b['width']-page.evaluate("document.documentElement.clientWidth"))<1

    start=box()
    assert at_right(start)
    drag(page,center(start),-233,103)
    moved=box()
    assert at_right(moved) and abs(moved['y']-start['y']-103)<2
    # 取消跨边拖动时留在原侧，放手后才保存新一侧。
    across=80-moved['x']
    drag(page,center(moved),across,-140,cancel=True)
    assert box()==moved and float_state(page)=='ready'
    drag(page,center(moved),across,-140)
    left=box()
    assert left['x']==0 and abs(left['y']-moved['y']+140)<2
    saved=worker.evaluate("async()=>(await chrome.storage.local.get('ftPageFloatPosition')).ftPageFloatPosition")
    assert set(saved)=={'x','y'} and saved['x']==0 and 0<=saved['y']<=1
    page.reload()
    lab.wait(page,lambda:float_state(page)=='ready' and box()==left,'float dock survives reload')
    page.set_viewport_size({'width':360,'height':300})
    small=box()
    assert small['x']==0 and abs(small['y']-(8+saved['y']*(300-16-small['height'])))<1
    drag(page,center(small),32,15)
    assert box()['x']==0 and abs(box()['y']-small['y']-15)<2
    page.keyboard.press('ArrowRight')
    assert at_right(box())
    y=box()['y']
    page.keyboard.press('ArrowUp')
    assert at_right(box()) and abs(box()['y']-y+10)<2
    page.keyboard.press('ArrowLeft')
    assert box()['x']==0
    # 先前版本的自由坐标按最近一侧恢复，避免旧浮标停在正文里。
    worker.evaluate("()=>chrome.storage.local.set({ftPageFloatPosition:{x:0.71,y:0.5}})")
    lab.wait(page,lambda:at_right(box()) and abs(box()['y']+box()['height']/2-150)<1,'previous coordinates docked')
    page.keyboard.press('Home')
    assert at_right(box()) and abs(box()['y']-135)<1
    quiet(lab,page,before)
    assert float_state(page)=='ready' and not active_pages(worker)
    page.close()
    return {'noToggleOnDrag':True,'dockBothEdges':True,'restoreLegacy':True,'restored':True,'keyboardMove':True,'escapeCancelled':True}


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


def recovery_tabs(ctx, worker, lab):
    first, second = [open_doc(ctx, lab, f'https://{HOST}/recovery-{tag}',
                              f'<main><p id="sample">Public recovery sample {tag} about a garden.</p></main>')
                     for tag in ('first', 'second')]
    enable_fixture(settings_page(ctx, worker), worker, first)
    return first, second


def verify_switch_recovery(ctx, worker, lab):
    first, second = recovery_tabs(ctx, worker, lab)
    for page in (first, second):
        trusted_click(page)
        lab.wait(page, lambda: float_state(page) == 'translated' and page.locator(MAIN).is_visible(),
                 'translate each tab through the float')
        page.evaluate("globalThis.ftTestSwitchNode=document.querySelector('#sample')")
    sent = len(lab.batches)
    first.bring_to_front()
    popup=public.popup(ctx,first,worker)
    assert popup.set('#pageDisplay','target')=='target'
    font=lambda: first.locator('#sample').evaluate('node=>getComputedStyle(node).fontSize')
    lab.wait(first, lambda: font()=='0px', 'toolbar starts with target-only display')
    worker.evaluate('''() => {
        const send=chrome.tabs.sendMessage.bind(chrome.tabs);
        globalThis.ftTestFloatToggles=0;
        chrome.runtime.onMessage.addListener(message=>{
            if(message.op==='float-toggle')globalThis.ftTestFloatToggles++;
        });
        chrome.tabs.sendMessage=(tab,message,...args)=>{
            if(message.op!=='page-display')return send(tab,message,...args);
            chrome.tabs.sendMessage=send;
            globalThis.ftTestHeldDisplayDeadline=message.deadline;
            globalThis.ftTestProbeHeldDisplay=()=>send(tab,message,...args);
            return new Promise((resolve,reject)=>{
                globalThis.ftTestDeliverFloat=()=>send(tab,message,...args).then(value=>{
                    resolve(value);return value;
                },reject);
            });
        };
    }''')
    assert popup.set('#pageDisplay','dual')=='dual'
    lab.wait(first, lambda: worker.evaluate("typeof globalThis.ftTestDeliverFloat==='function'"),
             'toolbar display command holds the shared queue')
    popup.close()
    for state in ('paused','translated'):
        for page in (second,first):
            trusted_click(page)
            lab.wait(page, lambda: float_state(page)==state and page.locator(MAIN).is_visible()==(state=='translated'),
                     'each float switches while the shared queue is still waiting', 1400)
            if page is first:
                assert (font()=='0px')==(state=='translated')
    assert worker.evaluate('Date.now()<ftTestHeldDisplayDeadline')
    assert worker.evaluate('ftTestFloatToggles')==0, 'cached display changes go directly to the reader'
    assert worker.evaluate('globalThis.ftTestProbeHeldDisplay()')=={'ok': False}, 'a newer local click wins before timeout'
    assert worker.evaluate('Date.now()<ftTestHeldDisplayDeadline')
    lab.wait(first, lambda: worker.evaluate('Date.now()>=ftTestHeldDisplayDeadline'), 'toolbar fallback expires')
    assert worker.evaluate('globalThis.ftTestDeliverFloat()')=={'ok': False}
    assert font()=='0px', 'late toolbar command cannot replace the restored target-only mode'
    for page in (first,second):
        assert page.evaluate("ftTestSwitchNode===document.querySelector('#sample')")
    first.bring_to_front()
    popup=public.popup(ctx,first,worker)
    assert popup.eval("$('pageDisplay').value")=='target'
    popup.close()
    quiet(lab, first, sent)
    return {'tabs': 2, 'localSwitchesWhileQueueHeld': 4, 'floatToggleMessages': 0,
            'restoredTargetOnly': True, 'lateDisplayIgnored': True, 'pageReloads': 0, 'additionalPosts': 0}


def verify_extension_reload(ctx, worker, lab):
    first, second = recovery_tabs(ctx, worker, lab)
    for page in (first, second):
        lab.wait(page, lambda: float_state(page) == 'ready', 'float attached before reload')
        page.evaluate("globalThis.ftTestOldFloat=document.querySelector('[data-ft-page-float]')")
    manager=ctx.new_page()
    manager.goto('chrome://extensions/')
    developer=manager.locator('#devMode')
    # CDP 可在开发者模式关闭时加载副本，管理页重新加载则仍检查该开关。
    if not developer.evaluate('toggle=>toggle.checked'):
        developer.click()
    assert developer.evaluate('toggle=>toggle.checked')
    extension_id = worker.url.split('/')[2]
    with ctx.expect_event('serviceworker',timeout=9500) as restarted:
        manager.locator('extensions-item #dev-reload-button').click()
    worker = restarted.value
    assert not worker.evaluate('async()=>{await FTAccount.restore();return !!FTAccount.generation()}')
    for page in (first, second):
        lab.wait(page, lambda: page.evaluate('!ftTestOldFloat.isConnected') and page.locator(FLOAT).count() == 0,
                 'reload removes the signed-out float from the existing document', 9500)
    assert not lab.batches
    account_fixture.sign_in(ctx,worker)
    for page in (first, second):
        lab.wait(page, lambda: page.locator(FLOAT).count() == 1 and float_state(page)=='ready',
                 'signing back in attaches one float to the existing document', 9500)
    for page in (first, second, first):
        lab.wait(page, lambda: page.locator(FLOAT).count() == 1 and float_state(page) != 'pending',
                 'one float on the existing document after extension reload')
        page.bring_to_front()
        assert page.evaluate('!!globalThis.ftTestOldFloat')
        was_translated = float_state(page) == 'translated'
        trusted_click(page)
        lab.wait(page, lambda: float_state(page) == ('paused' if was_translated else 'translated') and
                 page.locator(MAIN).is_visible() != was_translated, 'reloaded extension handles float click')
    assert len(lab.batches) == 2, lab.summary(0)
    float_errors = manager.evaluate("""async id=>{
      const info=await new Promise(resolve=>chrome.developerPrivate.getExtensionInfo(id,resolve));
      if(info?.id!==id)throw Error('Extension error list unavailable');
      return (info.runtimeErrors||[]).filter(error=>[error.source,...(error.stackTrace||[]).map(frame=>frame.source)]
        .some(source=>/(?:page-float|float-position)\\.js$/.test(source))).map(error=>error.message);
    }""", extension_id)
    assert not float_errors, float_errors
    return {'tabs': 2, 'extensionReloads': 1, 'pageReloads': 0, 'signedOutFloatsRemoved': 2,
            'translationPosts': 2, 'floatErrors': 0}


def verify_invalidated_context(ctx, worker, lab):
    url = f'https://{HOST}/invalidated'
    page = open_doc(ctx, lab, url, '<main><p>A public sample about a garden.</p></main>')
    enable_fixture(settings_page(ctx, worker), worker, page)
    page.bring_to_front()
    lab.wait(page, lambda: float_state(page) == 'ready', 'float attached before invalidation')
    tab = worker.evaluate('async url=>(await chrome.tabs.query({url}))[0].id', url)
    assert worker.evaluate("""async tab=>{
      const [{result}]=await chrome.scripting.executeScript({target:{tabId:tab},func:()=>{
        const send=chrome.runtime.sendMessage.bind(chrome.runtime);
        globalThis.ftTestFloatLostCalls=0;
        chrome.runtime.sendMessage=(message,...args)=>{
          if(message?.op==='float-status'){
            ftTestFloatLostCalls++;
            throw Error('Extension context invalidated.');
          }
          return send(message,...args);
        };
        return !!chrome.runtime.id;
      }});
      return result;
    }""", tab)
    page.evaluate("window.dispatchEvent(new Event('pageshow'))")
    lab.wait(page, lambda: page.locator(FLOAT).count() == 0, 'invalidated float is removed')
    page.evaluate("""()=>{for(const type of ['pageshow','popstate','hashchange'])window.dispatchEvent(new Event(type));}""")
    quiet(lab, page, 0)
    calls = worker.evaluate("""async tab=>{
      const [{result}]=await chrome.scripting.executeScript({target:{tabId:tab},func:()=>ftTestFloatLostCalls});
      return result;
    }""", tab)
    assert calls == 1, calls
    return {'floatRemoved': True, 'statusCallsAfterContextLoss': calls, 'translationPosts': 0}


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
    placement=verify_float_position(ctx,worker,lab)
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
            'concurrency':concurrency,'placement':placement,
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


def verify_video_shortcuts(ctx, worker, audit):
    spec = importlib.util.spec_from_file_location('controls', BASE / 'test-controls.py')
    controls = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(controls)
    network = d.Audit(ctx, False)
    ctx.route('chrome-extension://**', lambda route: route.continue_())
    page = ctx.new_page()
    page.add_init_script("""window.fixtureCaptionReads=0;
        document.addEventListener('ft-cc-read-v1',()=>window.fixtureCaptionReads++);""")
    page.goto(d.fx.B)
    options = settings_page(ctx, worker)
    enable_fixture(options, worker, page)
    page.bring_to_front()
    page.wait_for_function('v.readyState>=2')
    controls.decorate(page, 'b')
    ui = controls.Controls(ctx, page)

    def grant_id():
        return worker.evaluate("""async()=>Object.entries(await chrome.storage.session.get(null))
            .find(([key])=>key.startsWith('ftVideo.'))?.[1]?.id""")

    def choose(provider):
        popup = public.popup(ctx, page, worker)
        assert popup.press('#settings') and popup.press('#advanced') and popup.press('#services')
        assert popup.set('#scene', 'video') == 'video'
        assert popup.press(f'[data-provider="{provider}"]') and popup.press('#saveSettings')
        d.tick(page, lambda: worker.evaluate("""async id=>
            (await chrome.storage.local.get('ftPopupPreferences')).ftPopupPreferences?.providers.video===id""",
            provider), 'saved subtitle provider from the toolbar')
        popup.close()
        page.bring_to_front()

    def set_display(mode):
        options.bring_to_front()
        options.locator('nav a[href="#video"]').click()
        button = options.locator(f'[data-choice=videoDisplay] [data-pick="{mode}"]')
        button.click()
        d.tick(options,lambda: button.get_attribute('aria-pressed')=='true','saved subtitle mode')
        page.bring_to_front()

    def verify(first, second, provider, display):
        audit.engine = network.engine = provider
        d.tick(page, lambda: float_state(page) == 'ready', 'video float ready')
        assert page.locator(FLOAT+'[data-video]').count() == 1
        assert page.locator(FLOAT).is_visible()
        assert not grant_id() and not ui.visible('close')
        start = len(network.calls)
        page.evaluate('v.pause();v.currentTime=0.2')
        page.wait_for_function('!v.seeking')
        reads = page.evaluate('window.fixtureCaptionReads')
        first()
        page.wait_for_function('count=>window.fixtureCaptionReads>count', arg=reads)
        page.evaluate('track()')
        d.tick(page, lambda:d.info(worker).get('rows')==12, 'test subtitle track parsed before starting the clip')
        page.evaluate('v.play()')
        d.tick(page, lambda: d.view(page)['translated'], 'one trusted click shows a translated subtitle')
        assert not ui.visible('close') and d.info(worker)['provider'] == provider
        assert d.info(worker)['display'] == display
        active = grant_id()
        assert active and not active_pages(worker)
        d.tick(page, lambda: float_state(page) == 'translated', 'both shortcuts indicate the same video session')
        # 设置仅通过箭头开启，面板展开时浮标避让，关闭面板不停止当前翻译。
        ui.click('open')
        assert ui.visible('close') and grant_id() == active
        assert not page.locator(FLOAT).is_visible(), 'the page shortcut must not cover the caption panel'
        ui.click('styleTab')
        assert ui.visible('targetSize') and not page.locator(FLOAT).is_visible()
        page.keyboard.press('Escape')
        assert not ui.visible('close') and page.locator(FLOAT).is_visible()
        ui.click('open')
        assert ui.visible('stop') and not page.locator(FLOAT).is_visible() and grant_id() == active
        assert page.locator('[data-ft-bilingual]').count() == 1 and not page.locator(MAIN).count()
        d.tick(page, lambda: d.info(worker).get('cache') == 12, 'all subtitle batches resolved')
        assert len(network.calls) - start == 2
        page.evaluate('v.pause()')
        ui.click('close')
        if display=='target':
            set_display('dual')
            assert d.info(worker)['display']=='target', 'changing a default must not change an active subtitle'
        assert page.locator(FLOAT).is_visible() and grant_id() == active
        second()
        d.tick(page, lambda: not grant_id() and not page.locator('[data-ft-bilingual]').count(), 'shared session stops once')
        d.tick(page, lambda: float_state(page)=='ready', 'float reports stopped')
        assert page.locator(FLOAT).is_visible() and not ui.visible('close')
        assert len(network.calls) - start == 2

    choose('google')
    set_display('target')
    verify(lambda: ui.click('quick'), lambda: trusted_click(page), 'google','target')
    choose('microsoft')
    verify(lambda: trusted_click(page), lambda: ui.click('quick'), 'microsoft','dual')
    for toggle in [lambda:trusted_click(page), lambda:ui.click('quick')]:
        toggle()
        d.tick(page, lambda: float_state(page)=='translated' and bool(grant_id()), 'one click enables')
        toggle()
        d.tick(page, lambda: float_state(page)=='ready' and not grant_id(), 'second click stops without settings')
        assert not ui.visible('close')
    ui.click('open');ui.click('always');ui.click('start')
    d.tick(page, lambda: d.info(worker).get('always') and float_state(page)=='translated','site automatic active')
    trusted_click(page)
    d.tick(page, lambda: not grant_id() and float_state(page)=='ready','quick stop of automatic session')
    assert worker.evaluate("async()=>(await chrome.storage.local.get(siteKey('b')))[siteKey('b')]?.provider")=='microsoft'
    page.evaluate('v.play()')
    page.wait_for_timeout(900)
    assert not grant_id() and not ui.visible('close')
    page.evaluate('v.pause()')
    ui.click('quick')
    d.tick(page, lambda: bool(grant_id()), 'explicit restart after a quick stop')
    ui.click('quick')
    d.tick(page, lambda: not grant_id(), 'explicit stop after restarting')
    assert not (network.ft or network.breach or network.blocked or audit.violation)
    page.close()
    return {'firstClickProviders': ['google', 'microsoft'], 'displayDefaults':['target','dual'], 'oneSubtitleLayer': True, 'pageGrants': 0,
            'directStop':True, 'keptSitePreference':True}


def verify_tiktok_page_float(ctx, worker, audit):
    spec = importlib.util.spec_from_file_location('controls', BASE / 'test-controls.py')
    controls = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(controls)
    network = d.Audit(ctx, False)
    audit.engine = network.engine = 'microsoft'
    ctx.route('chrome-extension://**', lambda route: route.continue_())
    feed = 'https://www.tiktok.com/en/'
    scene = d.fx.tik().replace('</section>', '''<div style="position:absolute;left:8px;bottom:46px">
        <p id="description" style="color:white">Video description 602.</p>
        <button type="button" id="follow">Follow creator 603.</button></div></section>''')
    scene += '''<div style="position:fixed;right:80px;top:25px">
        <a id="exploreLink" data-e2e="nav-explore" href="/explore"><button id="explore" role="listitem" type="button">
            <div><svg width="20" height="20" viewBox="0 0 20 20"><path d="M1 2L19 2L10 18Z"/></svg></div>
            <div style="overflow:hidden"><span id="exploreLabel">Explore feed 604.</span></div>
        </button></a>
        <input id="privateSearch" type="search" value="Private search 996">
        <span class="notranslate">Excluded sidebar 997</span>
        <div inert><button>Inactive sidebar 998.</button></div></div>
        <script>
          const item=JSON.parse(document.querySelector('script[type="application/json"]').textContent)
            .__DEFAULT_SCOPE__['webapp.video-detail'].itemInfo.itemStruct;
          v.parentElement.__reactFiber$fixture={memoizedProps:{item}};
          window.exploreClicks=0;
          document.getElementById('exploreLink').onclick=e=>{e.preventDefault();exploreClicks++;};
        </script>'''
    ctx.route(feed, lambda route: route.fulfill(content_type='text/html; charset=UTF-8', body=scene))
    page = ctx.new_page()
    page.goto(feed)
    options = settings_page(ctx, worker)
    enable_fixture(options, worker, page)
    page.bring_to_front()
    page.wait_for_function('v.readyState>=2')
    ui = controls.Controls(ctx, page)
    sent = []
    def track_requests(request):
        if request.service_worker and request.method=='POST' and urlsplit(request.url).hostname==d.HOSTS['microsoft']:
            sent.extend(network.read(request))
    ctx.on('request',track_requests)
    def video_grant():
        return worker.evaluate("async()=>Object.entries(await chrome.storage.session.get(null)).find(([key])=>key.startsWith('ftVideo.'))?.[1].id")
    d.tick(page, lambda: page.locator(FLOAT+'[data-combined]').count(), 'TikTok float recognizes the current player')
    corner = page.locator('[data-ft-launcher]')
    origin = corner.bounding_box()
    drag(page, ui.point('quick'), -130, 250)
    moved = corner.bounding_box()
    assert abs(moved['x']-origin['x']+130)<2 and abs(moved['y']-origin['y']-250)<2
    drag(page, ui.point('quick'), 90, -90, cancel=True)
    assert corner.bounding_box()==moved and not d.status(worker)['running'] and not ui.visible('close')

    assert not sent and not active_pages(worker)
    trusted_click(page)
    page.evaluate('v.play()')
    d.tick(page, lambda:float_state(page)=='translated' and page.locator('#follow').inner_text()=='测试译文 603' and
           page.locator('#description '+MAIN).count() and page.locator('#exploreLabel').inner_text()=='测试译文 604' and
           d.view(page)['translated'], 'one float click translates the web page, sidebar and video subtitles')
    assert len(active_pages(worker))==1 and active_pages(worker)[0]['scope']=='all'
    assert video_grant() and page.locator('[data-ft-bilingual]').count()==1
    assert page.locator('#explore svg path').count()==1
    assert page.locator('#privateSearch').input_value()=='Private search 996'
    assert not any(any(marker in line for marker in ('996','997','998')) for line in sent)
    page.locator('#exploreLink').focus();page.keyboard.press('Enter')
    assert page.evaluate('exploreClicks')==1 and page.locator('#exploreLink').get_attribute('href')=='/explore'

    ui.click('quick')
    d.tick(page, lambda:not page.locator('[data-ft-bilingual]').count(), 'player icon stops subtitles only')
    assert float_state(page)=='translated' and page.locator('#exploreLabel').inner_text()=='测试译文 604'
    ui.click('quick')
    d.tick(page, video_grant, 'player icon restarts subtitles only')

    ui.click('open')
    assert not page.locator(FLOAT).is_visible()
    ui.click('stop')
    d.tick(page, lambda:not video_grant(), 'player panel stops subtitles only')
    assert float_state(page)=='translated' and page.locator('#follow').inner_text()=='测试译文 603'

    trusted_click(page)
    d.tick(page, lambda:float_state(page)=='paused' and page.locator('#exploreLabel').inner_text()=='Explore feed 604.',
           'float restores sidebar text after subtitles were independently stopped')
    trusted_click(page)
    d.tick(page, lambda:float_state(page)=='translated' and page.locator('#exploreLabel').inner_text()=='测试译文 604' and
           video_grant(), 'one float click restores both kinds of translation')
    trusted_click(page)
    d.tick(page, lambda:float_state(page)=='paused' and not video_grant() and
           page.locator('#exploreLabel').inner_text()=='Explore feed 604.', 'float pauses both kinds of translation')
    ui.click('quick');d.tick(page,video_grant,'start subtitles separately while the page is paused')
    grant=video_grant()
    trusted_click(page)
    d.tick(page,lambda:float_state(page)=='translated' and page.locator('#exploreLabel').inner_text()=='测试译文 604',
           'float resumes the page when subtitles are already running')
    assert grant and video_grant()==grant
    assert sum('604' in line for line in sent)==1

    explore='https://www.tiktok.com/explore'
    ctx.route(explore, lambda route: route.fulfill(content_type='text/html; charset=UTF-8',
                  body='<main><p id="exploreText">Public explore article 605.</p></main>'))
    page.goto(explore)
    d.tick(page,lambda:float_state(page)=='ready' and not page.locator(FLOAT+'[data-combined]').count(),
           'a TikTok page without a current player keeps the webpage float')
    trusted_click(page)
    d.tick(page,lambda:page.locator('#exploreText '+MAIN).count(),'a TikTok page without media still translates')
    assert not video_grant()
    assert not (network.ft or network.breach or network.blocked or audit.violation)
    page.close()
    return {'localizedFeed': True, 'combinedFloat': True, 'independentCaptionStop': True, 'movableCorner': True}


def verify_pause_during_renewal(ctx,worker,lab):
    options=settings_page(ctx,worker)
    enable_fixture(options,worker,options)
    first='https://'+HOST+'/pause-before-renewal'
    second='https://'+HOST+'/continue-while-paused'
    page=open_doc(ctx,lab,first,'<main><p id="old">An initial public paragraph starts a reading session.</p></main>')
    lab.wait(page,lambda:float_state(page)=='ready','float before renewal regression')
    trusted_click(page)
    lab.wait(page,lambda:page.locator('#old '+MAIN).is_visible() and float_state(page)=='translated',
             'original page is translated before renewal')
    old=active_pages(worker)[0]
    before=len(lab.batches)
    worker.evaluate('''async () => {
        const realNow=Date.now;
        const expires=(await chrome.storage.session.get('ftAccount')).ftAccount.expires;
        const offset=expires-realNow()-5000;
        Date.now=()=>realNow()+offset;
        const fetch=globalThis.fetch;
        globalThis.fetch=async (input,options)=>{
            if(new URL(input?.url??input).pathname==='/api/v1/auth/refresh')
                await new Promise(resolve=>globalThis.releaseFloatRenewal=resolve);
            return fetch(input,options);
        };
        globalThis.floatRenewal=FTAccount.ensure();
    }''')
    lab.wait(page,lambda:worker.evaluate("typeof globalThis.releaseFloatRenewal==='function'"),'mock renewal is held')
    trusted_click(page)
    assert float_state(page)=='paused'
    page=open_doc(ctx,lab,second,'<main><p id="new">This public paragraph should remain in its original language.</p></main>',
                  page=page)
    lab.wait(page,lambda:any(r.get('doc') and r['doc']!=old['doc'] for r in active_pages(worker)),
             'new reader is connected while renewal is pending')
    assert active_pages(worker)[0]['display']=='source'
    worker.evaluate('async()=>{releaseFloatRenewal();return floatRenewal;}')
    lab.wait(page,lambda:float_state(page)=='paused','same-tab float stays paused after renewal')
    quiet(lab,page,before)
    assert not page.locator('#new '+MAIN).count()
    trusted_click(page)
    lab.wait(page,lambda:page.locator('#new '+MAIN).is_visible(),'user resumes translation after renewal')
    assert len(lab.batches)==before+1
    return {'pauseRetained':True,'newDocument':True,'requestsWhilePaused':0,'requestsAfterResume':1}


def run(recovery=None):
    original=d.EXT
    reports={}
    try:
        if recovery:
            with tempfile.TemporaryDirectory(prefix='ft-float-recovery-') as temporary:
                d.EXT=str(fixture_copy(temporary))
                cases={'switch':verify_switch_recovery,'reload':verify_extension_reload,
                       'invalidated':verify_invalidated_context,'pause-navigation':verify_pause_during_renewal}
                for name in cases if recovery=='all' else (recovery,):
                    with public.session() as (ctx,worker,audit):
                        audit.engine='microsoft'
                        lab=Lab(ctx)
                        reports[name]=cases[name](ctx,worker,lab)
                        assert not audit.ft and not audit.violation and not lab.blocked
            print(json.dumps(reports,ensure_ascii=False,indent=2),flush=True)
            return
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
            with public.session() as (ctx,worker,audit):
                reports['videoShortcuts']=verify_video_shortcuts(ctx,worker,audit)
            with public.session() as (ctx,worker,audit):
                reports['tiktokPageFloat']=verify_tiktok_page_float(ctx,worker,audit)
        print(json.dumps(reports,ensure_ascii=False,indent=2),flush=True)
    finally:
        d.EXT=original


if __name__=='__main__':
    from argparse import ArgumentParser
    parser=ArgumentParser()
    parser.add_argument('--recovery',choices=('switch','reload','invalidated','pause-navigation','all'))
    run(parser.parse_args().recovery)
