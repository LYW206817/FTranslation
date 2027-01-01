"""隔离 Chrome + 真实本机服务，核对 FT 按批扣量、跨页复用与各功能的事件归属。"""
import importlib.util
from pathlib import Path
import secrets
import tempfile
import time

from account_server import Isolated

def helpers(name):
    spec = importlib.util.spec_from_file_location(name,Path(__file__).with_name('test-'+name+'.py'))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module

ocr = helpers('ocr')
inputs = helpers('input')
pdf = ocr.pdf
pub = pdf.public

def wait(page, predicate, label):
    deadline = time.monotonic()+9
    while time.monotonic()<deadline:
        if predicate():
            return
        page.wait_for_timeout(100)
    raise AssertionError(label)

def run(service):
    pub.d.EXT = str(service.extension)
    with pub.session(signed_in=False) as (ctx, worker, _):
        def local(route):
            url = route.request.url
            if url.startswith(('chrome-extension://',service.url + '/')):
                return route.continue_()
            if url == 'https://example.com/':
                return route.fulfill(content_type='text/html',body='''<!doctype html><html lang="en"><body>
                  <p id="short">A garden in spring.</p><textarea id="draft">A draft about the garden.</textarea>
                  </body></html>''')
            # 平台地址仅供匹配内容脚本，页面、视频和双语字幕轨均为本机合成样本。
            return pub.d.fx.serve(route)
        ctx.route('**/*',local)
        page = ctx.pages[0]
        root = worker.url.rsplit('/',1)[0]+'/'
        page.set_default_timeout(8000)
        page.goto(root+'account.html#register')
        page.wait_for_selector('#requestCode')
        email = 'tools@example.test'
        page.locator('#email').fill(email)
        page.locator('#requestCode').click()
        page.locator('#authNote').wait_for()
        page.locator('#verifyCode').fill(service.codes.get(timeout=4))
        page.locator('#password').fill(secrets.token_urlsafe(24))
        page.locator('#shareMetrics').check()
        page.locator('.auth-submit').click()
        page.wait_for_selector('#usage')
        def check(feature, count, billed):
            def received():
                return any(row['feature']==feature and row['successes']==count
                           for row in service.stats()['features'])
            wait(page,received,'missing event for '+feature)
            totals = service.stats()['totals']
            assert totals['billedRequests']==len(service.batches)==billed,totals
            assert totals['billedChars']==sum(service.batches),totals
            print(feature,count,'billed requests',billed,'chars',totals['billedChars'],flush=True)
        page.goto(root+'pdf.html')
        page.wait_for_selector('main:not([hidden]):not([inert])')
        with pdf.fixture() as doc:
            pdf.upload(page,doc.tobytes())
        pdf.status(page,'第 1 页 · 3 个段落')
        page.locator('#provider').select_option('ft')
        page.locator('#source').select_option('en')
        page.locator('#translate').click()
        pdf.status(page,'本页翻译完成')
        assert page.locator('.target').count()==3
        check('pdf',1,1)
        pdf.page(page,2)
        assert page.locator('.target').count()==1
        page.locator('#translate').click()
        pdf.status(page,'本页翻译完成')
        assert page.locator('.target').count()==2
        check('pdf',2,2)
        assert len(pdf.SECOND)<=service.batches[-1]<len(pdf.SHARED)+len(pdf.SECOND)
        pdf.page(page,1)
        assert page.locator('#translate').is_disabled()

        page.goto(root+'pdf.html?image=1')
        page.wait_for_selector('main:not([hidden]):not([inert])')
        ocr.image_upload(page,ocr.png(ocr.scan(ocr.FIRST,ocr.SECOND)))
        pdf.status(page,'图片已打开')
        page.locator('#provider').select_option('ft')
        ocr.sample(page,'account',[ocr.FIRST,ocr.SECOND])
        check('ocr',1,2)
        page.locator('#translate').click()
        pdf.status(page,'识别结果翻译完成')
        check('ocr-translation',1,3)

        def enable(scene, button):
            page.bring_to_front()
            pop = pub.d.Popup(ctx,page,worker)
            pop.service(scene,'ft')
            pop.direction('en')
            assert pop.press(button+'[aria-checked=false]')
            wait(page,lambda:pop.eval('!lock && !!document.querySelector("'+button+'[aria-checked=true]")'),
                 scene+' activation')
            pop.close()
            wait(page,lambda:page.evaluate('document.hasFocus()'),'page focus')
        def translate_draft():
            enable('input','#inputMode')
            page.locator('#draft').click()
            page.keyboard.press('Control+a')
            page.keyboard.press('Alt+Shift+KeyI')
        def translate_selection():
            enable('page','#lookup')
            page.evaluate("""() => {
              const text=document.querySelector('#short').firstChild;
              getSelection().setBaseAndExtent(text,0,text,text.length);
            }""")
            page.keyboard.press('Shift')
            page.locator('[data-ft-reader-tool]').get_by_role('button',name='翻译选中文字').click()
        page.goto('https://example.com/')
        translate_draft()
        check('input',1,4)
        assert page.locator('#draft').input_value()=='A draft about the garden.'
        page.keyboard.press('Escape')
        translate_selection()
        check('selection',1,5)
        assert service.stats()['totals']['events']==6
        for provider, feature in [('ft','video'),('pair','pair')]:
            page.goto(pub.d.fx.T)
            page.bring_to_front()
            page.wait_for_function("document.querySelector('video')?.readyState>=2")
            pop = pub.d.Popup(ctx,page,worker)
            assert pop.press('#videoOptions summary')
            pop.set('#videoService',provider)
            wait(page,lambda:pop.eval("document.querySelector('#videoService').value")==provider,
                 'select subtitle service')
            if provider=='ft':
                assert pop.set('#videoDirection','en')=='en'
                assert pop.eval("document.querySelector('#autoRow').hidden")
            assert pop.press('#videoMode[aria-checked=false]')
            wait(page,lambda:pop.eval('!lock && videoOn()'),'activate subtitle translation')
            pop.close()
            check(feature,1,6)
            wait(page,lambda:page.evaluate(pub.d.fx.VIEW)[2],'translated caption displayed')
        assert service.stats()['totals']['events']==8

        # 网关已结算且上游返回 200，但译文被截断。两个结果卡都必须保留原文并禁止重试。
        page.goto('https://example.com/')
        service.upstream.truncated = True
        cdp = ctx.new_cdp_session(page)
        translate_draft()
        wait(page,lambda:'已停止重试' in inputs.status(cdp)[0],'input charge warning')
        assert 'retry' not in inputs.status(cdp)[1]
        page.keyboard.press('Alt+Shift+KeyI')
        page.wait_for_timeout(550)
        assert len(service.batches)==7 and page.locator('#draft').input_value()=='A draft about the garden.'
        page.keyboard.press('Escape')
        translate_selection()
        card = page.locator('[data-ft-reader-tool]')
        card.get_by_text('已停止重试',exact=False).wait_for()
        assert not card.locator('[data-do=retry]').is_visible()
        assert page.locator('#short').inner_text()=='A garden in spring.'
        wait(page,lambda:service.stats()['totals']['events']==10,'both incomplete results reported')
        totals = service.stats()['totals']
        assert totals['successes']==8 and totals['billedRequests']==len(service.batches)==8,totals
        assert totals['billedChars']==sum(service.batches)
        print('two incomplete results billed exactly once each, no retry and source intact',flush=True)

if __name__=='__main__':
    with tempfile.TemporaryDirectory(prefix='ft-account-tools-') as folder, Isolated(folder).running() as service:
        run(service)
