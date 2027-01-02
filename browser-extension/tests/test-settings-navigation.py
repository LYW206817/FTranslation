"""用真实的扩展页面检查设置中心的导航。只用合成账号、临时浏览器和本机响应。"""
import importlib.util
from pathlib import Path
from playwright.sync_api import expect

spec = importlib.util.spec_from_file_location('pub', Path(__file__).with_name('test-public.py'))
pub = importlib.util.module_from_spec(spec)
spec.loader.exec_module(pub)

ACCOUNT = ('usage', 'devices', 'privacy')
TOOLS = ('general', 'services', 'video', 'pageFloat', 'sites', 'glossary', 'saved', 'shortcuts')


def check(page, target, start):
    active = page.locator('nav a[aria-current="page"]')
    expect(active).to_have_count(1)
    expect(active).to_have_attribute('href', '#'+target)
    expect(page.locator('#'+target)).to_be_visible()
    assert page.evaluate('performance.timeOrigin') == start, 'reloaded when switching to '+target
    assert page.evaluate("""id=>{
      const panel=document.getElementById(id), rail=document.querySelector('.settings-rail');
      const link=rail.querySelector('a[aria-current=page]');
      const heading=panel.closest('.settings-main').querySelector('h1');
      return document.querySelector('.settings-rail')===window.firstRail &&
             document.querySelectorAll('.settings-rail').length===1 &&
             getComputedStyle(link).transitionDuration==='0s' &&
             heading.textContent===link.getAttribute('aria-label') &&
             Math.abs(heading.getBoundingClientRect().left-window.startLeft)<1 &&
             getComputedStyle(panel).animationName==='none' &&
             document.querySelectorAll('.settings-main:not([hidden])').length===1;
    }""",target), target


def delayed_sign_out(ctx,sw,root):
    # A 标签初次打开，后台已返回快照，但 A 还没处理。B 标签在这段间隙退出。
    page=ctx.new_page()
    page.set_default_timeout(4800)
    page.add_init_script("""(()=>{
      if(sessionStorage.getItem('held'))return;
      const send=chrome.runtime.sendMessage;
      chrome.runtime.sendMessage=async(...args)=>{
        const result=await send.call(chrome.runtime,...args);
        if(args[0]?.op==='account-view'&&result.signedIn&&!sessionStorage.getItem('held')){
          sessionStorage.setItem('held','1');
          await new Promise(done=>{
            chrome.storage.onChanged.addListener((changes,area)=>{
              if(area==='session'&&changes.ftAccount&&!changes.ftAccount.newValue)done();
            });
            window.held=true;
          });
        }
        return result;
      };
      new MutationObserver(()=>{
        if(document.getElementById('address')?.textContent)sessionStorage.setItem('leaked','1');
      }).observe(document,{subtree:true,childList:true});
    })()""")
    page.goto(root+'account.html#usage')
    page.wait_for_function('()=>window.held')
    sw.evaluate("fixtureLogout()")
    page.wait_for_selector('#signInForm')
    assert page.evaluate("sessionStorage.getItem('leaked')") is None
    page.close()
    print('Sign-out invalidates an unmounted account response',flush=True)


def run():
    with pub.session() as (ctx, sw, audit):
        failures = []
        ctx.on('weberror', lambda e:failures.append(str(e.error)[:100]))
        ctx.route('**/*',lambda route:route.continue_() if route.request.url.startswith('chrome-extension://') else route.abort())
        sw.evaluate("""()=>{
          const original=globalThis.fetch;
          globalThis.fetch=async(input,...rest)=>{
            if(new URL(input?.url??input).pathname==='/api/v1/account/devices'){
              if(globalThis.holdDevices)await new Promise(done=>{globalThis.releaseDevices=done;});
              else await new Promise(done=>setTimeout(done,120));
              return Response.json({devices:[{name:'Test',isCurrent:true,lastSeenAt:1798772019}],maxDevices:5});
            }
            return original(input,...rest);
          };
          globalThis.ops={};
          chrome.runtime.onMessage.addListener(m=>{ops[m.op]=(ops[m.op]||0)+1;});
        }""")
        root=sw.url.rsplit('/',1)[0]+'/'
        for entry, first, order in [('options.html?host=example.com','sites',ACCOUNT+TOOLS),
                                    ('account.html#usage','usage',TOOLS+ACCOUNT)]:
            page=ctx.new_page()
            page.set_default_timeout(4500)
            page.goto(root+entry)
            page.wait_for_selector('nav [aria-current=page]')
            start=page.evaluate("""()=>{
              window.firstRail=document.querySelector('.settings-rail');
              const ids=[...document.querySelectorAll('[id]')].map(el=>el.id);
              if(ids.length!==new Set(ids).size)throw new Error('Duplicate settings element');
              window.startLeft=document.querySelector('.settings-main:not([hidden]) h1').getBoundingClientRect().left;
              return performance.timeOrigin;
            }""")
            check(page,first,start)
            if first=='sites':
                # 挂起设备响应。切换时不等网络，返回同一面板也不再发第二次请求。
                sw.evaluate("()=>{globalThis.holdDevices=true;globalThis.ops={}}")
                page.locator('nav a[href$="#devices"]').click()
                check(page,'devices',start)
                expect(page.locator('#deviceSummary')).to_contain_text('正在读取')
                page.locator('nav a[href$="#shortcuts"]').click()
                page.locator('nav a[href$="#devices"]').click()
                page.locator('nav a[href$="#general"]').click()
                check(page,'general',start)
                counts=sw.evaluate('ops')
                assert counts.get('account-devices')==1 and 'account-view' not in counts,counts
                sw.evaluate("()=>{globalThis.holdDevices=false;globalThis.releaseDevices()}")
                expect(page.locator('.device')).to_have_count(1)
                check(page,'general',start)
                assert not page.locator('#deviceList').is_visible()
            for target in order:
                page.locator('nav a[href$="#'+target+'"]').click()
                check(page,target,start)
                assert page.url.split('#')[0].split('?')[0] == root+('account.html' if target in ACCOUNT else 'options.html')
                if target=='devices':
                    expect(page.locator('.device')).to_have_count(1)
                    expect(page.locator('#deviceSummary')).to_have_text('已用 1 / 5 个设备名额')
                if target=='general':
                    expect(page.locator('#accountLabel')).to_have_text('t•••')
                if target=='usage':
                    expect(page.locator('#address')).to_have_text('test@example.test')
                if target=='glossary':
                    expect(page.locator('#glossarySource')).to_be_enabled()
                if target=='saved':
                    expect(page.locator('#savedPlaceholder')).to_contain_text('还没有收藏')
                if target=='sites':
                    expect(page.locator('#host')).to_have_value('example.com' if first=='sites' else '')
            page.go_back()
            check(page,order[-2],start)
            page.go_forward()
            check(page,order[-1],start)
            page.locator('nav a[href$="#general"]').click()
            expect(page.locator('#webSource')).to_be_enabled()
            assert page.evaluate("send('account-view').then(r=>r.error)")=='denied'
            assert page.evaluate("send('account-devices').then(r=>r.error)")=='denied'
            page.locator('nav a[href$="#devices"]').click()
            check(page,'devices',start)
            assert page.locator('.device').is_visible(), 'device list flashed empty'
            assert page.evaluate("send('settings-state').then(r=>r.error)")=='denied'
            assert page.evaluate("send('site-list').then(r=>r.ok)") is False
            assert page.evaluate("send('account-devices',{generation:'old'}).then(r=>r.error)")=='off'
            # 同一帧内连续点击。无需等待任一网络响应，选中的栏目和标题应立即一致。
            sw.evaluate('()=>{globalThis.ops={}}')
            assert page.evaluate("""()=>{
              const click=id=>document.querySelector('nav a[href$="#'+id+'"]').click();
              for(let n=0;n<3;n++){
                for(const id of ['general','services','video','pageFloat','sites','glossary','saved','shortcuts','usage','devices','privacy']){
                  click(id);
                  if(document.getElementById(id).hidden||
                     document.querySelector('nav [aria-current=page]').hash!=='#'+id)return false;
                }
              }
              return true;
            }""")
            check(page,'privacy',start)
            page.wait_for_timeout(220)
            assert not page.locator('#deviceList').is_visible()
            counts=sw.evaluate('ops')
            for name in ['settings-state','account-devices','account-sync','account-view','site-list','glossary-list','float-settings','reading-list']:
                assert counts.get(name,0)==0,(entry,counts)
            page.locator('nav a[href$="#general"]').click()
            check(page,'general',start)
            page.locator('#general a[href="account.html#usage"]').click()
            page.click('#signOut')
            expect(page.locator('#confirmAccount')).to_be_visible()
            page.go_back()
            check(page,'general',start)
            expect(page.locator('dialog[open]')).to_have_count(0)
            assert sw.evaluate("ops.logout||0")==0
            page.reload()
            expect(page.locator('#general:not([inert])')).to_be_visible()
            page.close()
            print(entry,'all routes, history, session, device cache, rapid switching passed',flush=True)
        delayed_sign_out(ctx,sw,root)
        assert not failures,failures
        assert not(audit.ft or audit.calls or audit.violation)


if __name__=='__main__':
    run()
