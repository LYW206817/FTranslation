"""Chrome 实测管理台，使用同源的本机服务和单独标注的历史趋势样例。"""
from pathlib import Path
import argparse
import secrets
import tempfile
import uuid
from urllib.parse import urlsplit

from playwright.sync_api import sync_playwright
from account_server import Isolated, ROOT

def sample(stats):
    # 只用于多天曲线的样式验收。单日账本、登录和空态都直接读取隔离服务。
    stats.update(onlineUsers=16, coverageStartUnix=stats['asOfUnix']-45*86400)
    values = [(18,3),(24,6),(21,5),(35,8),(39,6),(33,7),(43,9)]
    for day, (active, first) in zip(stats['daily'],values):
        day.update(activeUsers=active,firstUsers=first,events=active*12,successes=active*12-5,
                   registrations=first-1,logins=active+1,billedRequests=active*2,billedChars=active*412,quotaRefusals=1)
    t = stats['totals']
    for key in t:
        t[key] = sum(day[key] for day in stats['daily'])
    t.update(activeUsers=79)
    stats['features'] = [dict(feature=key, events=count,successes=count-failed,users=people,avgDurationMs=elapsed)
        for key,count,failed,people,elapsed in [
            ('page',1068,10,62,485), ('video',706,12,39,374), ('selection',417,3,32,251),
            ('pdf',242,6,23,569), ('input',76,3,17,245),('ocr',47,1,16,850)]]
    return stats


def run(service, output):
    def capture(name):
        if output:
            page.screenshot(path=output / (name+'.png'),full_page=True)
    def layout(width):
        page.set_viewport_size(dict(width=width,height=850))
        page.wait_for_timeout(200)
        assert page.evaluate('document.documentElement.scrollWidth <= innerWidth'), width
    def route(req):
        url = req.request.url
        if not url.startswith(service.url + '/'):
            return req.abort()
        path = urlsplit(url).path
        if path.startswith('/admin/'):
            file = ROOT / 'admin' / (path[len('/admin/'):] or 'index.html')
            if file.is_file() and file.resolve().is_relative_to(ROOT / 'admin'):
                return req.fulfill(path=file)
            return req.fulfill(status=404)
        if path.endswith('/extension-stats'):
            if mode == 'sample':
                return req.fulfill(json=sample(service.stats()))
            if mode == 'error':
                return req.fulfill(status=503,json={})
        return req.continue_()
    mode = 'local'
    errors = []
    with sync_playwright() as pw:
        browser = pw.chromium.launch(channel='chrome',headless=True)
        context = browser.new_context(viewport={'width':1440,'height':900},locale='zh-CN')
        context.route('**/*',route)
        page = context.new_page()
        page.on('pageerror',lambda exc:errors.append(type(exc).__name__))
        page.on('console',lambda msg:errors.append('CSP') if 'Content Security Policy' in msg.text else None)
        page.set_default_timeout(7000)
        page.goto(service.url+'/admin/#extension')
        page.locator('#token-input').fill(service.key)
        page.locator('#loginButton').click()
        page.wait_for_selector('.extEmpty')
        assert page.locator('#extensionLink').get_attribute('aria-current')=='page'
        capture('admin-empty')
        email = 'admin-check@example.test'
        service.api('/api/v1/auth/code',{'email':email})
        auth = service.api('/api/v1/auth/register',{'email':email,'clientKind':'browser-extension',
            'deviceName':'Synthetic extension', 'deviceFingerprint':secrets.token_hex(16),
            'password':secrets.token_urlsafe(24),'code':service.codes.get(timeout=5)})
        token = auth['accessToken']
        service.api('/api/v1/account/heartbeat',{},token)
        for i,(feature,provider) in enumerate([('page','ft'),('selection','microsoft'),('video','google'),('ocr','local')]):
            service.api('/api/v1/account/extension-events',{'eventId':str(uuid.uuid4()),'feature':feature,
                'provider':provider,'result':'failure' if i==2 else 'success','durationMs':210+i*68,'version':'0.7.3'},token)
        service.api('/v1/chat/completions',{'model':'qwen-mt-flash','messages':[{'role':'user','content':'A sample text to be translated for administration.'}]},token)
        def press(x, value=''):
            target = '[data-x="'+x+'"]' + ('[data-value="'+value+'"]' if value else '')
            page.locator('#business '+target).click()
            page.wait_for_selector('#business[aria-busy=false]')
        press('refresh')
        page.wait_for_selector('.extTable')
        assert page.locator('.extTable tbody tr').count() == 4
        assert page.locator('.extTiles .amount b').all_inner_texts() == ['1','1','75.0%',str(sum(service.batches))]
        capture('admin-local')
        print('local admin overview OK',flush=True)
        for period in ('30','90','7'):
            press('extDays',period)
            assert page.locator('[data-x=extDays][aria-pressed=true]').get_attribute('data-value') == period
        press('extGroup','provider')
        assert '微软翻译' in page.locator('.extTable').inner_text()
        press('extGroup','version')
        assert 'v0.7.3' in page.locator('.extTable').inner_text()
        press('extTrend','charges')
        page.locator('#extTrend').focus()
        page.keyboard.press('ArrowLeft')
        page.wait_for_selector('#extTrend .plotTip')
        page.keyboard.press('Escape')
        press('extTrend','results')
        press('extInfo')
        assert page.locator('#dialog').is_visible()
        page.keyboard.press('Escape')
        with page.expect_download() as download:
            press('extExport')
        content = download.value.path().read_text(encoding='utf-8-sig')
        assert 'v0.7.3' in content and '75.0%' in content and email not in content
        mode = 'error'
        press('refresh')
        page.wait_for_selector('[role=alert].waitingView')
        mode = 'local'
        page.locator('.waitingView button').click()
        page.wait_for_selector('.extTable')
        press('extTrend','users')
        press('extGroup','feature')
        mode = 'sample'
        press('refresh')
        page.locator('#toast').wait_for(state='hidden')
        layout(1440)
        capture('admin-trend-sample')
        for width in (1280,1040,860,680,390,320):
            layout(width)
            if width==390:
                capture('admin-mobile-sample')
        layout(1410)
        mode = 'local'
        page.locator('#overviewLink').click()
        page.wait_for_selector('.liveStats')
        page.locator('#extensionLink').click()
        page.wait_for_selector('.extTable')
        page.locator('#logout').click()
        page.wait_for_selector('#login-form')
        assert page.locator('.extTable').count()==0
        assert not errors,errors
        print('filters, chart, keyboard, export, recovery, navigation and logout OK',flush=True)
        context.close()
        browser.close()

if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--output',type=Path)
    args = parser.parse_args()
    if args.output:
        args.output.mkdir(parents=True,exist_ok=True)
    with tempfile.TemporaryDirectory(prefix='ft-admin-test-') as temp, Isolated(temp).running() as s:
        run(s,args.output)
