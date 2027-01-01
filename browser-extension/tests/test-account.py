"""真实无头 Chrome + 本机 Release 服务。默认只访问回环地址，使用临时账号与合成页面。"""
import argparse
import importlib.util
from pathlib import Path
import secrets
import sys
import tempfile
import time

sys.dont_write_bytecode = True
from account_server import Isolated
import account_client

spec = importlib.util.spec_from_file_location('public', Path(__file__).with_name('test-public.py'))
pub = importlib.util.module_from_spec(spec)
spec.loader.exec_module(pub)

def until(page, test, label, seconds=8):
    end = time.monotonic() + seconds
    while time.monotonic() < end:
        if test():
            return
        page.wait_for_timeout(100)
    raise AssertionError(label)

def run(service, output):
    pub.d.EXT = str(service.extension)
    profile = service.temp / 'profile'
    email = 'reader@example.test'
    password = secrets.token_urlsafe(24)
    fingerprint = secrets.token_hex(16)
    probe = account_client.build(service.temp)
    errors = []
    def page_error(exception):
        errors.append(type(exception).__name__)
    def shot(page, name):
        if not output:
            return
        if isinstance(page, pub.d.Popup):
            page.image(output / (name + '.png'))
        else:
            page.wait_for_timeout(230)
            page.screenshot(path=output / (name + '.png'), full_page=True)
    def local(route):
        url = route.request.url
        if url.startswith(('chrome-extension://',service.url + '/')):
            return route.continue_()
        if url == 'https://example.com/':
            return route.fulfill(content_type='text/html', body='''<!doctype html><html lang="en"><body><article>
              <p>People read books in the garden every summer, under the branches of a large tree.</p>
              <p>We can see the birds through the window and hear them singing on the first day of spring.</p>
              </article></body></html>''')
        return route.abort()

    with pub.session(profile=str(profile), signed_in=False) as (ctx, sw, audit):
        ctx.route('**/*', local)
        root = sw.url.rsplit('/', 1)[0] + '/'
        p = ctx.pages[0]
        p.set_default_timeout(7000)
        p.on('pageerror', page_error)
        p.goto('https://example.com/')
        pop = pub.d.Popup(ctx, p, sw, wait_ready=False)
        shot(pop, 'popup-login')
        assert pop.eval('document.body.dataset.account') == 'guest'
        assert not pop.press('#run')
        for op in ['begin','input-begin','reading-list','pdf-open','ocr-open','video-start','float-toggle','translate']:
            assert pop.eval("chrome.runtime.sendMessage({op:'" + op + "'}).then(r=>r.error)") == 'auth', op
        pop.close()
        for path in ['options.html', 'pdf.html']:
            p.goto(root + path)
            p.wait_for_timeout(400)
            p.wait_for_selector('#sessionGate')
            assert not p.locator('main').is_visible()
            if path=='options.html':
                assert p.evaluate("chrome.runtime.sendMessage({op:'settings-state'}).then(r=>r.error)")=='auth'
                assert not p.locator('.nav-search').count()
        print('guest gate passed', flush=True)
        p.goto(root + 'account.html#register')
        p.wait_for_selector('#requestCode')
        shot(p, 'register')
        p.set_viewport_size({'width':360,'height':740})
        assert p.evaluate('document.documentElement.scrollWidth <= innerWidth')
        shot(p, 'register-narrow')
        p.set_viewport_size({'width':1240,'height':810})
        p.locator('#email').fill(email)
        p.locator('#requestCode').click()
        p.wait_for_selector('#authNote')
        assert not p.locator('#authNote').evaluate('e=>e.classList.contains("error")'), p.locator('#authNote').inner_text()
        p.locator('#verifyCode').fill(service.codes.get(timeout=4))
        p.locator('#password').fill(password)
        assert not p.locator('#shareMetrics').is_checked()
        p.locator('#shareMetrics').check()
        p.locator('.auth-submit').click()
        until(p, lambda: p.locator('#usage').is_visible() or p.locator('#authNote.error').is_visible(), 'account activation')
        assert p.locator('#usage').is_visible(), p.locator('#authNote').inner_text()
        p.locator('#rename').click()
        p.locator('#nickname').fill('林晓')
        p.locator('#saveName, #nameForm button[type=submit]').first.click()
        until(p, lambda: p.locator('#profileName').inner_text() == '林晓', 'rename')
        print('registration and profile passed', flush=True)
        def desktop(source=''):
            return account_client.verify(probe, service.url, email, password, fingerprint, source)
        first = desktop()
        assert first['name'] == '林晓' and first['used'] == 0
        desktop_id = first['id']
        def snapshot():
            return p.evaluate("chrome.runtime.sendMessage({op:'account-view'})")
        assert snapshot()['account']['id'] == desktop_id
        assert set(snapshot()) == {'ok','signedIn','account','usage','generation','updatedAt','statistics'}
        shot(p, 'account-before-charge')
        p.click('#rename')
        p.fill('#nickname','待保存昵称')
        p.click('nav a[href="#privacy"]')
        p.click('nav a[href="#usage"]')
        assert p.locator('#nickname').input_value()=='待保存昵称'
        p.click('nav a[href="options.html#general"]')
        p.wait_for_selector('#general')
        p.click('nav a[href="account.html#usage"]')
        p.wait_for_selector('#usage')
        assert p.locator('#nickname').input_value()=='待保存昵称'
        p.click('#cancelRename')
        p.locator('a[href="options.html#general"]').click()
        p.wait_for_selector('#general:not([inert]) #accountLabel')
        assert p.locator('#accountLabel').inner_text() == '林晓'
        assert p.locator('#memberPlan').inner_text().startswith('免费版')
        assert p.evaluate("send('settings-state').then(r=>r.summary)") == {'name':'林晓','plan':'free'}
        p.set_viewport_size({'width':1440,'height':900})
        shot(p,'general')
        p.emulate_media(color_scheme='dark')
        shot(p,'general-dark')
        p.emulate_media(color_scheme='light')
        p.set_viewport_size({'width':390,'height':844})
        shot(p,'general-mobile')
        assert p.evaluate("document.documentElement.scrollWidth<=innerWidth")
        assert p.locator('nav a[aria-current=page]').evaluate(
            "e => e.getBoundingClientRect().right<=innerWidth && e.getBoundingClientRect().left>=0")
        p.locator('#general a[href="account.html#usage"]').click()
        p.wait_for_selector('#usage')
        assert snapshot()['account']['id']==desktop_id and len(service.batches)==0
        p.set_viewport_size({'width':1240,'height':810})
        print('shared settings navigation and account summary passed',flush=True)
        p.locator('a[href="#devices"]').click()
        p.wait_for_selector('.device')
        assert p.locator('.device').count() == 2
        shot(p, 'devices')
        p.locator('a[href="#privacy"]').click()
        shot(p, 'privacy')
        assert p.locator('#statistics').is_checked()
        p.goto('https://example.com/')
        pop = pub.d.Popup(ctx,p,sw)
        shot(pop,'popup-home')
        assert pop.eval("document.body.dataset.account") == 'ready'
        blocked = sw.evaluate("""async () => {
          const [tab] = await chrome.tabs.query({active:true,currentWindow:true});
          const [result] = await chrome.scripting.executeScript({target:{tabId:tab.id},func:async () => {
            const reply = await chrome.runtime.sendMessage({op:'account-view'});
            let readable = false;
            try {
              const state = await chrome.storage.session.get('ftAccount');
              readable = !!state.ftAccount;
            } catch { /* Chrome may expose the namespace but deny access. */ }
            return [reply.error,readable];
          }});
          return result.result;
        }""")
        assert blocked == ['denied',False], blocked
        pop.set('#pageService','ft')
        until(p,lambda:pop.eval("document.querySelector('#pageService').value")=='ft','service selected')
        shot(pop,'popup-ft')
        assert pop.press('#run')
        until(p,lambda: bool(service.batches),'FT gateway reached')
        until(p,lambda: service.stats()['totals']['successes'] >= 1,'event received')
        balance = format(first['available']-sum(service.batches), ',')
        until(p,lambda:balance in pop.eval("document.getElementById('balanceText').textContent"),'automatic balance refresh')
        shot(pop,'popup-settled')
        pop.close()
        p.goto(root + 'account.html')
        p.wait_for_selector('#usage')
        until(p,lambda: snapshot()['usage']['usedMonthlyChars'] > 0,'usage refreshed')
        user = snapshot()
        meter = desktop()
        assert user['usage']['usedMonthlyChars'] == meter['used'] == sum(service.batches)
        assert user['usage']['usedDailyChars'] == sum(service.batches)
        assert meter['daily'] == 0
        stats = service.stats()
        assert stats['totals']['billedChars'] == sum(service.batches)
        assert stats['totals']['registrations'] == stats['totals']['logins'] == stats['onlineUsers'] == 1
        assert stats['features'][0]['feature'] == 'page'
        assert stats['providers'][0]['provider'] == 'ft'
        print('shared usage and attribution passed',stats['totals'],flush=True)
        shot(p,'account')
        p.set_viewport_size({'width':390,'height':844})
        shot(p,'account-mobile')
        assert p.evaluate('document.documentElement.scrollWidth <= innerWidth')
        p.emulate_media(color_scheme='dark')
        p.set_viewport_size({'width':1280,'height':820})
        shot(p,'account-dark')
        source = 'Another short translation in the desktop client.'
        meter = desktop(source)
        assert meter['daily'] == len(source) and meter['used'] == sum(service.batches)
        p.locator('#updateAccount').click()
        until(p,lambda: snapshot()['usage']['usedMonthlyChars'] == meter['used'],'desktop payment visible in extension')
        assert snapshot()['usage']['usedDailyChars'] == meter['used']-len(source)
        assert service.stats()['totals'] == stats['totals']
        print('desktop AccountApiClient, reverse settlement and separate ledgers passed',flush=True)
        p.emulate_media(color_scheme='light')
        shot(p,'account-desktop-usage')
        p.locator('a[href="#devices"]').click()
        p.locator('.device button').click()
        shot(p,'devices-confirm')
        p.locator('#approve').click()
        until(p,lambda:p.locator('.device').count()==1,'remove old client')
        assert p.locator('.device span').inner_text()=='当前设备'
        sw.evaluate("""async () => chrome.storage.local.set({
            ftReadingSaved:[{key:'legacy',text:'Reading sample',translation:'测试',source:'en',target:'zh'}],
            [siteKey('y')]:{provider:'microsoft',source:'en',display:'dual'}
        })""")
        p.locator('a[href="#privacy"]').click()
        p.locator('#importSaved').click()
        p.locator('#approve').click()
        p.locator('#legacy').wait_for(state='hidden')
        assert sw.evaluate("async()=> (await readingEntries(readingKey())).length") == 1
        assert account_message(p,'reading-import',user['generation'])['count']==0
        p.locator('#statistics').uncheck()
        until(p,lambda:not snapshot()['statistics'],'disable metrics')
        assert not errors, errors
        assert audit.violation == 0
    with pub.session(profile=str(profile), signed_in=False) as (ctx,sw,audit):
        ctx.route('**/*',local)
        root = sw.url.rsplit('/',1)[0] + '/'
        p = ctx.pages[0]
        p.set_default_timeout(7000)
        p.on('pageerror',page_error)
        p.goto(root+'account.html#usage')
        p.wait_for_selector('#usage')
        assert snapshot()['generation']==user['generation'] and not snapshot()['statistics']
        assert service.stats()['totals']['logins']==1
        print('remembered refresh, device removal and legacy import passed',flush=True)
        tool = ctx.new_page()
        tool.goto(root+'options.html')
        tool.wait_for_selector('main:not([hidden])')
        tool.wait_for_selector('#general:not([inert])')
        assert tool.locator('#accountLabel').inner_text()=='林晓'
        web = ctx.new_page()
        web.goto('https://example.com/')
        pop = pub.d.Popup(ctx,web,sw)
        assert pop.press('#run')
        until(web,lambda: len(service.batches)==3,'second browser translation')
        web.wait_for_selector('[data-ft-translation]')
        pop.close()
        assert service.stats()['totals']['events']==1
        assert service.stats()['totals']['billedRequests']==2
        p.bring_to_front()
        def logout():
            p.locator('#signOut').click()
            p.locator('#approve').click()
            p.wait_for_selector('#signInForm')
        logout()
        tool.wait_for_selector('#sessionGate')
        web.locator('[data-ft-translation]').first.wait_for(state='detached')
        assert not snapshot()['signedIn'] and service.stats()['onlineUsers']==0
        assert sw.evaluate("""async()=> {
          const state = await chrome.storage.session.get(null);
          const local = JSON.stringify(await chrome.storage.local.get(null));
          return !state.ftAccount && !Object.keys(state).some(k=>/^ft(Page|Pdf|Input|Video)/.test(k))
            && !/refreshToken|accessToken|password/.test(local);
        }""")
        print('telemetry disabled, active page and tools stopped on logout',flush=True)
        other = 'another@example.test'
        p.locator('#accountMode').click()
        p.locator('#email').fill(other)
        p.locator('#requestCode').click()
        p.locator('#verifyCode').fill(service.codes.get(timeout=4))
        p.locator('#password').fill(secrets.token_urlsafe(24))
        p.locator('.auth-submit').click()
        p.wait_for_selector('#usage')
        assert snapshot()['account']['id'] != desktop_id
        assert sw.evaluate("async()=> (await readingEntries(readingKey())).length")==0
        assert sw.evaluate("async()=>!(await chrome.storage.local.get(siteKey('y')))[siteKey('y')]")
        assert account_message(p,'logout',user['generation'])['error']=='off'
        assert snapshot()['account']['email']==other
        logout()
        p.locator('#forgotPassword').click()
        p.wait_for_selector('#requestCode')
        shot(p,'reset')
        p.locator('#email').fill(email)
        p.locator('#requestCode').click()
        p.locator('#verifyCode').fill(service.codes.get(timeout=4))
        password = secrets.token_urlsafe(24)
        p.locator('#password').fill(password)
        p.locator('.auth-submit').click()
        p.wait_for_selector('#forgotPassword')
        assert p.locator('#email').input_value()==email
        p.locator('#password').fill('wrong-password')
        p.locator('.auth-submit').click()
        p.wait_for_selector('#authNote.error')
        assert '密码' in p.locator('#authNote').inner_text()
        p.locator('#password').fill(password)
        p.locator('#keepLogin').uncheck()
        p.locator('.auth-submit').click()
        p.wait_for_selector('#usage')
        assert snapshot()['account']['id']==desktop_id and snapshot()['generation']!=user['generation']
        assert sw.evaluate("async()=> (await readingEntries(readingKey())).length")==1
        assert sw.evaluate("async()=>!!(await chrome.storage.local.get(siteKey('y')))[siteKey('y')]")
        assert not errors,errors
        print('account switch, stale logout, preference isolation and password reset passed',flush=True)
    with pub.session(profile=str(profile), signed_in=False) as (ctx,sw,audit):
        ctx.route('**/*',local)
        p = ctx.pages[0]
        p.goto(sw.url.rsplit('/',1)[0]+'/account.html#usage')
        p.wait_for_selector('#signInForm', timeout=6000)
        assert not snapshot()['signedIn']
        print('do not remember after browser restart passed',flush=True)
        root = sw.url.rsplit('/',1)[0]+'/'
        p.goto('https://example.com/')
        pop = pub.d.Popup(ctx,p,sw,wait_ready=False)
        pop.set('#email',email)
        pop.set('#password',password)
        assert pop.press('.auth-submit')
        p.wait_for_timeout(1100)
        until(p,lambda:pop.eval("document.body.dataset.account")=='ready','popup login')
        assert not pop.eval("document.getElementById('popupLogin').offsetHeight")
        pop.close()
        p.goto(root+'account.html')
        p.wait_for_selector('#usage')
        amount = snapshot()['usage']['remainingDailyChars']-2
        result = sw.evaluate("""async count=>{
          const key = FTAccount.generation();
          const requestId = await operationId(crypto.randomUUID(),1);
          const body = {model:'qwen-mt-flash',messages:[{role:'user',content:'x'.repeat(count)}]};
          const send = () => FTAccount.request(key,'/v1/chat/completions',{method:'POST',body,requestId,workload:'text'});
          const first = await send(), again = await send();
          return [first.ok, again.error];
        }""",amount)
        assert result==[True,'already-processed'], result
        count = len(service.batches)
        before = service.stats()['totals']
        p.goto('https://example.com/')
        pop = pub.d.Popup(ctx,p,sw)
        assert pop.press('#run')
        until(p,lambda:service.stats()['totals']['quotaRefusals']>before['quotaRefusals'],'quota refusal')
        until(p,lambda:'今日额度' in pop.eval("document.getElementById('pageHint').textContent"),'daily quota alert')
        assert pop.eval("document.getElementById('pageHint').offsetHeight <= 22")
        shot(pop,'popup-quota')
        assert count==len(service.batches)
        assert before['billedChars']==service.stats()['totals']['billedChars']
        with ctx.expect_page() as new_tab:
            assert pop.press('#checkUsage')
        pop.close()
        p = new_tab.value
        p.wait_for_selector('#usage')
        assert p.url==root+'account.html#usage'
        assert snapshot()['usage']['remainingDailyChars']==2
        used = snapshot()['usage']['usedMonthlyChars']
        service.api('/api/v1/admin/accounts/'+email+'/plan',{'plan':'standard','days':30},admin=True)
        p.locator('#updateAccount').click()
        until(p,lambda:p.locator('#tier').inner_text()=='Pro','paid account refresh')
        paid = snapshot()
        assert paid['usage']['usedMonthlyChars']==used
        assert paid['usage']['remainingMonthlyChars']==paid['usage']['quotaMonthlyChars']-used
        assert paid['usage'].get('remainingDailyChars') is None and not p.locator('#dayGroup').is_visible()
        assert '到期' in p.locator('#expiry').inner_text()
        assert p.locator('#monthLeft').inner_text()==format(paid['usage']['remainingMonthlyChars'],',')
        shot(p,'account-pro')
        print('plan change, preserved usage and hidden daily cap passed',flush=True)
        session = service.api('/api/v1/auth/login',{'email':email,'password':password,
            'deviceName':'Second device','deviceFingerprint':fingerprint})
        token = session['accessToken']
        devices = service.api('/api/v1/account/devices',token=token)['devices']
        ext_device = next(x['id'] for x in devices if not x['isCurrent'])
        service.api('/api/v1/account/devices/'+ext_device,token=token,method='DELETE')
        p.locator('#updateAccount').click()
        p.wait_for_selector('#signInForm',timeout=8000)
        assert not snapshot()['signedIn']
        print('popup login, idempotent replay, quota refusal, remote revocation passed',flush=True)

def account_message(page,operation,generation):
    return page.evaluate('msg=>chrome.runtime.sendMessage(msg)',{'op':operation,'generation':generation})

if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--output',type=Path)
    args = parser.parse_args()
    if args.output:
        args.output.mkdir(parents=True,exist_ok=True)
    with tempfile.TemporaryDirectory(prefix='ft-account-test-') as folder, Isolated(folder).running() as service:
        run(service,args.output)
