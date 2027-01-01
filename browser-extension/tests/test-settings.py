"""统一设置中心。真实 Chrome 扩展配合本机合成账号，拒绝所有外部网络。"""
import argparse
import importlib.util
from pathlib import Path

from playwright.sync_api import expect

spec = importlib.util.spec_from_file_location('public', Path(__file__).with_name('test-public.py'))
pub = importlib.util.module_from_spec(spec)
spec.loader.exec_module(pub)


def screenshot(page, output, name, width=1360, height=880):
    page.set_viewport_size(dict(width=width, height=height))
    page.evaluate('document.fonts.ready')
    page.wait_for_timeout(110)
    assert page.evaluate('document.documentElement.scrollWidth<=innerWidth'), name
    if output:
        page.screenshot(path=output/(name+'.png'), full_page=True, animations='disabled')


def choice(page, field, value, confirm=False):
    button = page.locator(f'[data-choice="{field}"] [data-pick="{value}"]')
    button.click()
    if confirm:
        expect(page.locator('#confirmSetting')).to_be_visible()
        page.click('#applySetting')
    expect(button).to_have_attribute('aria-pressed', 'true')


def visit(page, target):
    entry = page.locator(f'nav a[href="#{target}"]')
    entry.click()
    expect(entry).to_have_attribute('aria-current', 'page')
    expect(page.locator('#'+target)).to_be_visible()


def change_language(page, selector, query, code):
    page.click(selector)
    menu = page.locator('.ft-language-menu:popover-open')
    menu.locator('input').fill(query)
    menu.locator('[data-highlight]').click()
    expect(page.locator(selector)).to_have_value(code)
    expect(page.locator('#localStatus')).to_contain_text('已保存')


def run(output):
    errors, outside = [], []

    def intercept(route):
        url = route.request.url
        if url.startswith('chrome-extension://'):
            return route.continue_()
        if url == 'https://example.com/':
            return route.fulfill(content_type='text/html', body='<html lang="en"><body><p>A sample article.</p></body></html>')
        if url.startswith(('http://','https://')):
            outside.append(route.request.resource_type)
        return route.abort()

    with pub.session() as (ctx, sw, audit):
        ctx.route('**/*', intercept)
        ctx.on('weberror', lambda error: errors.append(str(error.error)[:160]))
        root = sw.url.rsplit('/', 1)[0]+'/'
        web = ctx.pages[0]
        web.goto('https://example.com/')
        profile = dict(name='Reading', protocol='deepl', model='', address='https://example.test/')
        sw.evaluate("""async profile=>{
           const prefs=FTServices.defaults();prefs.profiles.push(profile);
           await chrome.storage.local.set({[FTServices.key]:prefs,ftVideoLanguages:{source:'ja'}});
        }""", profile)
        pop = pub.d.Popup(ctx, web, sw)
        assert pop.eval("send('settings-state').then(x=>x.error)") == 'denied'
        assert pop.press('#settings')
        if output:
            web.wait_for_timeout(210)
            pop.image(output/'settings-popup.png')
        with ctx.expect_page(timeout=6000) as event:
            assert pop.press('#allSettings')
        page = event.value
        pop.engine.detach()
        page.set_default_timeout(5300)
        page.emulate_media(reduced_motion='reduce', color_scheme='light')
        page.wait_for_url(root+'options.html#general')
        expect(page.locator('#accountLabel')).to_have_text('t•••')
        expect(page.locator('#returnTab')).to_be_visible()
        expect(page.locator('#webSource')).to_have_value('en')
        expect(page.locator('#webTarget')).to_have_value('zh')
        assert page.locator('nav a').count() == 11
        assert len(ctx.pages)==2
        snapshot = page.evaluate("send('settings-state')")
        assert set(snapshot) == {'ok','summary','sites','prefs'} and set(snapshot['summary']) == {'name','plan'}
        assert 'profiles' not in snapshot['prefs'] and '@' not in str(snapshot)
        assert page.evaluate("send('account-view').then(r=>r.error)") == 'denied'
        assert page.evaluate("chrome.runtime.sendMessage({op:'settings-state'}).then(r=>r.error)") == 'off'
        for field, value, error in [('page','ft','confirm'), ('theme','unknown','bad'),
                                    ('videoDisplay','auto','bad'), ('reading',{},'bad'),
                                    ('pageLanguages',{'source':'zh','target':'zh'},'bad')]:
            result = page.evaluate("m=>send('settings-save',m)", dict(field=field, value=value, previous=snapshot['prefs'][field]))
            assert result['error']==error, field
        assert page.evaluate("send('settings-save',{field:['theme'],value:'dark',previous:'system'}).then(r=>r.error)")=='bad'
        print('Toolbar, minimal account summary, invalid settings and session boundary passed', flush=True)

        page.click('#railToggle')
        expect(page.locator('#railToggle')).to_have_attribute('aria-expanded','false')
        page.keyboard.press('Control+k')
        search = page.locator('.nav-search input')
        expect(search).to_be_focused()
        search.fill('待译文本')
        expect(page.locator('nav a:visible')).to_have_count(0)
        expect(page.locator('nav [role=status]')).to_contain_text('没有匹配')
        page.keyboard.press('Escape')
        expect(search).to_have_value('')
        search.fill('默认翻译范围')
        expect(page.locator('nav a:visible')).to_have_text('通用设置')
        search.fill('自动开启')
        page.keyboard.press('ArrowDown')
        expect(page.locator('nav a[href="#video"]')).to_be_focused()
        page.keyboard.press('Enter')
        expect(page.locator('#panelTitle')).to_have_text('视频字幕')
        expect(page.locator('#captionTarget')).to_have_value('')
        expect(search).to_have_value('')
        page.go_back()
        expect(page.locator('#general')).to_be_visible()
        page.go_forward()
        expect(page.locator('#video')).to_be_visible()
        page.keyboard.press('Control+k')
        search.fill('翻译服务')
        page.keyboard.press('Enter')
        expect(page.locator('#services')).to_be_visible()
        assert '服务' not in page.url
        page.click('nav a[href="account.html#usage"]')
        page.wait_for_url(root+'account.html#usage')
        expect(page.locator('#usage')).to_be_visible()
        page.click('nav a[href="options.html#general"]')
        expect(page.locator('#accountLabel')).to_have_text('t•••')
        assert len(ctx.pages)==2
        print('Search, keyboard, history, same-tab navigation and optional subtitle target passed',flush=True)

        change_language(page,'#webSource','Japanese','ja')
        page.click('[data-languages=page] > button')
        expect(page.locator('#webSource')).to_have_value('zh')
        expect(page.locator('#webTarget')).to_have_value('ja')
        page.click('[data-languages=page] > button')
        expect(page.locator('#webSource')).to_have_value('ja')
        sw.evaluate("""()=>{void serial(()=>new Promise(done=>{globalThis.completeTestWrite=done;}))}""")
        try:
            page.click('[data-choice=display] [data-pick=target]')
            expect(page.locator('#webSource')).to_be_disabled()
            expect(page.locator('[data-pick=all]')).to_be_disabled()
        finally:
            sw.evaluate("()=>globalThis.completeTestWrite()")
        expect(page.locator('[data-pick=target]').first).to_have_attribute('aria-pressed','true')
        choice(page,'scope','all')
        choice(page,'theme','dark')
        expect(page.locator('html')).to_have_attribute('data-tone','dark')
        screenshot(page, output, 'reading-dark')
        choice(page,'theme','system')
        page.emulate_media(color_scheme='dark')
        expect(page.locator('html')).to_have_attribute('data-tone','dark')
        page.emulate_media(color_scheme='light')
        expect(page.locator('html')).to_have_attribute('data-tone','light')
        visit(page,'services')
        page.click('[data-choice=page] [data-pick=ft]')
        expect(page.locator('#confirmSetting [value=cancel]')).to_be_focused()
        expect(page.locator('#confirmDetail')).to_contain_text('共享')
        screenshot(page, output, 'service-confirm')
        page.keyboard.press('Escape')
        assert page.evaluate("send('settings-state').then(r=>r.prefs.page)")=='microsoft'
        choice(page,'page','ft',True)
        choice(page,'input','google')
        choice(page,'video','google')
        screenshot(page,output,'services')
        visit(page,'video')
        choice(page,'videoDisplay','target')
        assert page.evaluate("send('settings-state').then(r=>r.prefs.videoLanguages)")=={'source':'ja'}
        change_language(page,'#captionTarget','English','en')
        expect(page.locator('#captionService')).to_have_text('谷歌翻译')
        screenshot(page,output,'subtitles')
        assert sw.evaluate("async()=> (await chrome.storage.local.get(FTServices.key))[FTServices.key].profiles")==[profile]
        print('Themes, reading mode, language search and swap, FT confirmation and profile preservation passed',flush=True)

        web.bring_to_front()
        pop = pub.d.Popup(ctx,web,sw)
        assert pop.eval("""$('pageSource').value==='ja' && $('pageTarget').value==='zh' &&
          $('pageScope').value==='all' && $('pageDisplay').value==='target' &&
          videoSource.value==='ja' && videoTarget.value==='en' && videoDisplay==='target' &&
          provider('input')==='google' && provider('page')==='ft' && provider('video')==='google'""")
        assert pop.set('#pageSource','en')=='en'
        assert pop.press('#settings') and pop.press('[data-group=theme] [data-value=dark]')
        pub.d.tick(web,lambda:pop.eval("settings.theme==='dark'"),'theme saved by toolbar')
        pop.close()
        page.bring_to_front()
        visit(page,'general')
        expect(page.locator('#webSource')).to_have_value('en')
        expect(page.locator('[data-pick=dark]')).to_have_attribute('aria-pressed','true')
        choice(page,'theme','system')
        visit(page,'sites')
        page.fill('#host','example.com')
        page.select_option('#scope','main')
        page.click('nav a[href="account.html#usage"]')
        expect(page.locator('#usage')).to_be_visible()
        page.click('nav a[href="options.html#sites"]')
        expect(page.locator('#host')).to_have_value('example.com')
        expect(page.locator('#scope')).to_have_value('main')
        page.click('#ruleForm button[type=submit]')
        expect(page.locator('#status')).to_contain_text('已保存')
        web.bring_to_front()
        pop = pub.d.Popup(ctx,web,sw)
        assert pop.eval("$('pageScope').value==='site' && page.pageSite.rule.scope==='main'")
        pop.close()
        page.bring_to_front()
        visit(page,'services')
        page.click('[data-choice=input] [data-pick=ft]')
        second = ctx.new_page()
        second.goto(root+'options.html#services')
        choice(second,'input','microsoft')
        page.bring_to_front()
        page.click('#applySetting')
        expect(page.locator('#settingError')).to_contain_text('其他窗口')
        expect(page.locator('[data-choice=input] [data-pick=microsoft]')).to_have_attribute('aria-pressed','true')
        page.click('#loadSettings')
        second.close()
        visit(page,'video')
        page.select_option('#captionSource','auto')
        expect(page.locator('#localStatus')).to_contain_text('已保存')
        visit(page,'services')
        choice(page,'video','ft',True)
        expect(page.locator('#providerChoices')).to_contain_text('当前语言不受支持')
        page.click('#providerChoices a[href="#video"]')
        expect(page.locator('#captionSource')).to_have_value('auto')
        expect(page.locator('[data-languages=video] > button')).to_be_disabled()
        expect(page.locator('#videoLanguageHint')).to_contain_text('手动选择')
        change_language(page,'#captionSource','Japanese','ja')
        expect(page.locator('#videoLanguageHint')).to_be_hidden()
        print('Bidirectional preferences, explicit site priority, two-tab conflict and unsupported language hint passed',flush=True)

        sw.evaluate("""async()=>{
          const rule={source:'en',target:'zh',provider:'microsoft',display:'dual',ruleRevision:'rev1'};
          await chrome.storage.local.set({[siteKey('y')]:rule,
            'ftVideoAuto.other.t':rule,[siteKey('b')]:{...rule,provider:'google'}});
          // 另一个标签可以在站点换服务前就已获授权。撤销时必须一并停止旧版本和当前版本。
          for(const [tab,revision,site] of [[80001,'older','y'],[80002,'rev1','y'],[80003,'rev1','b']]){
            const grant={...rule,tab,rule:siteKey(site),ruleRevision:revision,account:FTAccount.generation()};
            await store.set({[automaticSlot(tab)]:grant,[videoSlot(tab)]:{...grant,id:'synthetic-'+tab,automatic:true}});
          }
        }""")
        expect(page.locator('#autoVideoSites button')).to_have_count(2)
        expect(page.locator('#autoVideoSites')).not_to_contain_text('TikTok')
        screenshot(page,output,'video-permissions')
        remove=page.locator('#autoVideoSites button').first
        expect(remove).to_have_accessible_name('取消YouTube的自动翻译授权')
        remove.click()
        page.keyboard.press('Escape')
        expect(page.locator('#autoVideoSites button')).to_have_count(2)
        assert sw.evaluate("async()=>!!(await videoState(80001)).run")
        remove.click()
        page.click('#applySetting')
        expect(page.locator('#autoVideoSites button')).to_have_count(1)
        assert sw.evaluate("""async()=>{
          const states=await Promise.all([80001,80002,80003].map(videoState));
          const [old,current,other]=states;
          return !old.run&&!old.automatic&&!current.run&&!current.automatic&&!!other.run&&!!other.automatic;
        }"""), 'revoking a site must stop all its generations, including an older active tab'
        assert sw.evaluate("""async()=>{
          const prefs=await chrome.storage.local.get(null);
          return !prefs[siteKey('y')] && !!prefs[siteKey('b')] && !!prefs['ftVideoAuto.other.t'];
        }""")
        assert page.evaluate("send('settings-revoke',{site:'b',revision:'old'}).then(r=>r.error)")=='stale'
        assert page.evaluate("send('settings-revoke',{site:'t',revision:'rev1'}).then(r=>r.error)")=='stale'
        visit(page,'saved')
        expect(page.locator('#savedPlaceholder')).to_contain_text('还没有收藏')
        items = [('There is time to read.', '有时间读书。'),('A quiet morning.', '一个安静的早晨。'),
                 ('<b>example</b>', '示例')]
        sw.evaluate("""async items=>{
          const rows=Array.from({length:21},(_,i)=>{
            const [text,translation]=items[i]||['Phrase '+i,'Word '+i];
            return {key:String(i),source:'en',target:'zh',text,translation};
          });
          await chrome.storage.local.set({[readingKey()]:rows,
            'ftReadingSaved.other':[{...rows[0],text:'foreign account'}]});
        }""",items)
        expect(page.locator('#savedRows li')).to_have_count(20)
        assert not page.locator('#savedRows b').count()
        page.click('#moreSaved')
        expect(page.locator('#savedRows li')).to_have_count(21)
        expect(page.locator('#savedRows')).not_to_contain_text('foreign account')
        page.fill('#savedSearch','安静')
        expect(page.locator('#savedRows li')).to_have_count(1)
        screenshot(page,output,'saved')
        page.keyboard.press('Control+k')
        search.fill('安静')
        expect(page.locator('nav a:visible')).to_have_count(0)
        page.keyboard.press('Escape')
        page.click('#savedRows button')
        page.keyboard.press('Escape')
        expect(page.locator('#savedRows li')).to_have_count(1)
        page.click('#savedRows button')
        page.click('#applySetting')
        expect(page.locator('#savedPlaceholder')).to_contain_text('没有匹配')
        page.reload()
        expect(page.locator('#savedCount')).to_contain_text('20')
        expect(page.locator('#savedRows')).not_to_contain_text('安静')
        assert sw.evaluate("async()=> (await chrome.storage.local.get('ftReadingSaved.other'))['ftReadingSaved.other'].length")==1
        page.fill('#savedSearch','Phrase')
        visit(page,'shortcuts')
        expect(page.locator('#savedRows li')).to_have_count(0)
        expect(page.locator('#savedSearch')).to_have_value('')
        # 两次访问之间若收藏已在别处被修改，不再显示上一次的数据。
        sw.evaluate("""async()=>{
            const key=readingKey();
            const rows=(await chrome.storage.local.get(key))[key];
            rows[0].translation='Changed in another window';
            await chrome.storage.local.set({[key]:rows});
        }""")
        visit(page,'saved')
        expect(page.locator('#savedRows')).to_contain_text('Changed in another window')
        print('Subtitle grants, owner separation, local search, escaped text, pagination and persistent removal passed',flush=True)

        for target in ['shortcuts','sites','pageFloat','glossary']:
            visit(page,target)
            screenshot(page,output,target)
        page.fill('#termText','Cold start')
        visit(page,'general')
        page.click('#general a[href="account.html#usage"]')
        expect(page.locator('#usage')).to_be_visible()
        page.click('nav a[href="options.html#glossary"]')
        expect(page.locator('#termText')).to_have_value('Cold start')
        page.click('#termCancel')
        print('Site and glossary drafts preserved across account navigation',flush=True)
        for width in [320,390,768,900,1024,1440]:
            page.set_viewport_size(dict(width=width,height=820))
            for target in ['shortcuts','general','services','video','saved','sites','pageFloat','glossary']:
                visit(page,target)
                assert page.evaluate("document.documentElement.scrollWidth<=innerWidth"), (width,target)
                assert page.locator('nav [aria-current=page]').evaluate("""el=>{
                  const r=el.getBoundingClientRect();return r.left>=-1&&r.right<=innerWidth+1;
                }"""), (width,target)
        visit(page,'shortcuts')
        expect(page.locator('#openKeyboard')).to_contain_text('Shift')
        page.keyboard.press('Control+k')
        search.fill('语言')
        screenshot(page,output,'navigation-search')
        page.keyboard.press('Escape')
        assert not sw.evaluate("()=>chrome.permissions.contains({origins:['http://*/*','https://*/*']})")
        visit(page,'saved')
        expect(page.locator('#savedRows li')).to_have_count(20)
        # 用隐身来源调用真实后台分发，不更改真实浏览器的隐身扩展权限。
        assert sw.evaluate("""async()=>{
           const sender={id:chrome.runtime.id,url:optionsUrl,frameId:0,tab:{incognito:true}};
           const generation=FTAccount.generation();
           for(const op of ['reading-list','reading-remove']){
             const result=await authorizedMessage({op,generation,key:'0'},sender);
             if(result?.error!=='private')return false;
           }
           return (await readingEntries(readingKey())).length===20;
        }""")
        old=page.evaluate("FTToolSession.generation")
        sw.evaluate("fixtureLogout()")
        expect(page.locator('#sessionGate')).to_be_visible()
        assert not page.locator('#savedRows li').count()
        assert sw.evaluate("fixtureLogin('00000000-0000-4000-b000-000000000099')")
        expect(page.locator('#savedPlaceholder')).to_contain_text('还没有收藏')
        assert page.evaluate("g=>chrome.runtime.sendMessage({op:'settings-state',generation:g}).then(r=>r.error)",old)=='off'
        page.close()
        with ctx.expect_page(timeout=5500) as opened:
            sw.evaluate("chrome.runtime.openOptionsPage()")
        options=opened.value
        expect(options.locator('#general:not([inert])')).to_be_visible()
        assert options.url==root+'options.html'
        opener=options.evaluate("chrome.tabs.getCurrent().then(t=>t.openerTabId)")
        if opener is None:
            expect(options.locator('#returnTab')).to_be_hidden()
        else:
            options.click('#returnTab')
            pub.d.tick(options,lambda:sw.evaluate(
                "async()=> (await chrome.tabs.query({active:true,currentWindow:true}))[0].id")==opener,
                'Chrome may associate the options tab with the previous active tab')
        assert not errors,errors
        assert not audit.calls and not audit.ft and not audit.violation and not outside, outside
        print('Narrow to desktop layouts, logout lock, account switch and zero external requests passed',flush=True)


if __name__ == '__main__':
    parser=argparse.ArgumentParser()
    parser.add_argument('--output',type=Path)
    run(parser.parse_args().output)
