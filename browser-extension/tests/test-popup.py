"""真实 Chrome 工具栏弹窗，临时用户目录。所有页面、字幕和翻译响应均由本地模拟。"""
import argparse
import importlib.util
import json
from pathlib import Path

spec = importlib.util.spec_from_file_location('public', Path(__file__).with_name('test-public.py'))
public = importlib.util.module_from_spec(spec)
spec.loader.exec_module(public)
d = public.d
PREF = 'ftPopupPreferences'
RULES = 'ftPageSiteRules'
HOST = 'reader.ft-lab.test'
DEFAULTS = dict(page='microsoft', input='microsoft', video='microsoft')
EXAMPLE = dict(protocol='openai-compatible', name='我的翻译服务',
               address='https://api.example.test/v1', model='translator')


def click(pop, selector):
    # Use real mouse events in the isolated headless popup so focus and layout match a toolbar click.
    point = pop.eval("""(()=>{
      const e=document.querySelector("""+json.dumps(selector)+""");
      if(!e?.offsetWidth || e.disabled || e.closest('[inert]'))return null;
      e.scrollIntoView({block:'nearest'});
      const r=e.getBoundingClientRect();
      return {x:r.left+r.width/2,y:r.top+r.height/2};
    })()""")
    assert point, selector
    for kind in ('mousePressed', 'mouseReleased'):
        pop.call('Input.dispatchMouseEvent', dict(type=kind, button='left', clickCount=1, **point))


def wait(pop, expression, label):
    d.tick(pop.source, lambda:pop.eval(expression), label, 5200)


def settled(pop):
    wait(pop, "!lock && !$('home').inert && !$('home').hidden && !$('settings').disabled", 'popup ready')
    assert pop.eval("$('alert').hidden"), pop.eval("$('alert').innerText")


def escape(pop, target):
    for kind in ('keyDown','keyUp'):
        pop.call('Input.dispatchKeyEvent',dict(type=kind,key='Escape',code='Escape',windowsVirtualKeyCode=27))
    wait(pop, f"!$('{target}').hidden", f'Escape to {target}')


def save(pop):
    click(pop, '#saveSettings')
    wait(pop, "!$('home').hidden || !$('alert').hidden", 'settings saved')
    assert pop.eval("$('alert').hidden"), pop.eval("$('alert').innerText")
    settled(pop)
    pop.eval('refresh()')


def capture(pop, shots, name):
    pop.source.wait_for_timeout(230)
    dim=pop.eval("""({width:innerWidth, height:innerHeight, overflow:document.documentElement.scrollWidth>innerWidth,
      loaded:[...document.images].every(e=>e.complete && e.naturalWidth>0)})""")
    assert dim['width']==360 and not dim['overflow'] and dim['loaded'], (name,dim)
    if shots:
        pop.image(str(shots/(name+'.png')))


def read(sw):
    return sw.evaluate('()=>chrome.storage.local.get(null)')


def services(pop, scene='page'):
    click(pop, '#settings')
    click(pop, '#services')
    assert pop.set('#scene',scene)==scene


def pick(pop, provider):
    click(pop, f'#providers [data-provider="{provider}"]')
    assert pop.eval("$('providers').querySelector('[aria-pressed=true]').dataset.provider")==provider


def preferences(ctx, page, sw, shots):
    pop=public.popup(ctx,page,sw)
    settled(pop)
    capture(pop,shots,'first')
    assert pop.eval("$('from').textContent==='英语' && $('to').textContent==='简体中文'")
    assert pop.eval("document.querySelectorAll('.quick button').length===4")
    click(pop,'#more')
    assert pop.eval("!$('tools').hidden && !!$('pdfLocal').offsetWidth && !!$('glossarySettings').offsetWidth")
    capture(pop,shots,'tools')
    click(pop,'#more')
    click(pop,'#settings')
    capture(pop,shots,'settings')
    click(pop,'#services')
    assert pop.eval("Array.from($('providers').children,n=>n.dataset.provider)")==['microsoft','google']
    capture(pop,shots,'services')
    pick(pop,'google')
    click(pop,'#useOnce')
    settled(pop)
    assert pop.eval("$('privacy').textContent.includes('谷歌')")
    services(pop)
    assert pop.eval("$('providers').querySelector('[aria-pressed=true]').dataset.provider")=='google'
    pick(pop,'microsoft')
    click(pop,'#services')
    assert pop.eval("$('useOnce').hidden")
    save(pop)
    assert pop.eval("$('privacy').textContent.includes('微软')")
    assert read(sw)=={}
    services(pop)
    click(pop,'#addService')
    escape(pop,'serviceList')
    escape(pop,'options')
    escape(pop,'home')
    pop.service('page','google')
    click(pop,'#settings')
    assert pop.set('#theme','dark')=='dark'
    save(pop)
    assert read(sw)[PREF]['providers']==DEFAULTS
    assert pop.eval("$('privacy').textContent.includes('谷歌')")
    pop.close()

    pop=public.popup(ctx,page,sw)
    assert pop.eval("document.documentElement.dataset.tone==='dark' && $('privacy').textContent.includes('微软')")
    capture(pop,shots,'dark')
    click(pop,'#settings')
    assert pop.set('#theme','light')=='light'
    click(pop,'#services')
    assert pop.set('#scene','input')=='input'
    pick(pop,'google')
    assert pop.set('#scene','video')=='video'
    assert pop.eval("Array.from($('providers').children,n=>n.dataset.provider)")==['microsoft','google','ft']
    pick(pop,'ft')
    capture(pop,shots,'video-services')
    assert pop.set('#scene','page')=='page'
    click(pop,'#addService')
    capture(pop,shots,'editor')
    for selector,key in [('#profileName','name'),('#model','model')]:
        assert pop.set(selector,EXAMPLE[key])==EXAMPLE[key]
    for address in ['https://name:pass@api.example.test','https://api.example.test/?token=test']:
        assert pop.set('#address',address)==address
        click(pop,'#saveProfile')
        assert pop.eval("!$('editor').hidden && $('address').getAttribute('aria-invalid')==='true'")
    assert pop.set('#address',EXAMPLE['address'])==EXAMPLE['address']
    click(pop,'#validate')
    assert pop.eval("$('profileHint').classList.contains('valid')")
    click(pop,'#saveProfile')
    assert pop.eval("$('useOnce').hidden && $('profiles').children.length===1")
    assert not read(sw)[PREF]['profiles']
    capture(pop,shots,'profile')
    save(pop)
    expected=dict(theme='light',providers=dict(DEFAULTS,input='google',video='ft'),profiles=[EXAMPLE])
    assert read(sw)=={PREF:expected}
    # A second window still holding the original defaults cannot replace the new settings.
    assert pop.eval("send('popup-settings',{preferences:FTServices.defaults(),previous:FTServices.defaults()})")==dict(ok=False,error='stale')
    assert read(sw)=={PREF:expected}
    pop.close()

    pop=public.popup(ctx,page,sw)
    assert pop.eval("FTServices.scenes.map(s=>settings.provider(s))")==['microsoft','google','ft']
    services(pop)
    assert pop.eval("!$('profiles').querySelector('[data-provider]') && $('profiles').innerText.includes('未接入')")
    click(pop,'[data-profile="0"]')
    assert pop.set('#protocol','deepl')=='deepl'
    assert pop.eval("$('modelField').hidden")
    click(pop,'#saveProfile')
    save(pop)
    expected['profiles'][0]=dict(EXAMPLE,protocol='deepl',model='')
    assert read(sw)=={PREF:expected}
    services(pop)
    click(pop,'[data-profile="0"]')
    click(pop,'#remove')
    click(pop,'#keep')
    click(pop,'#remove')
    click(pop,'#confirm')
    click(pop,'#settings')
    assert read(sw)=={PREF:expected}
    services(pop)
    click(pop,'[data-profile="0"]')
    click(pop,'#remove')
    click(pop,'#confirm')
    save(pop)
    assert read(sw)[PREF]['profiles']==[]
    # A reserved protocol must fail closed even on a direct message from the popup.
    for op,kind in [('begin','page'), ('input-begin','input'), ('begin','video')]:
        result=pop.eval("send("+json.dumps(op)+","+json.dumps(dict(kind=kind,provider='deepl',source='en',scope='site'))+")")
        assert result==dict(ok=False,error='bad'), (op,kind,result)
    assert not d.status(sw)['running']
    pop.close()


def reading(ctx, page, sw, audit, mock, shots):
    pop=public.popup(ctx,page,sw)
    click(pop,'#swap')
    click(pop,'#inputMode')
    settled(pop)
    assert pop.eval("input.running && input.source==='zh' && input.provider==='google'")
    pop.close()
    pop=public.popup(ctx,page,sw)
    assert pop.eval("$('swap').dataset.source==='zh' && $('inputHint').textContent.includes('中译英')")
    capture(pop,shots,'input')
    click(pop,'#inputMode')
    settled(pop)
    click(pop,'#swap')
    click(pop,'#lookup')
    settled(pop)
    assert pop.eval("toolsOnly() && page.provider==='microsoft'")
    services(pop)
    pick(pop,'google')
    save(pop)
    assert pop.eval("page.provider==='microsoft' && $('privacy').textContent.includes('谷歌') && $('privacy').textContent.includes('微软')")
    assert not mock.calls and not audit.calls
    audit.engine=mock.engine='google'
    original=page.locator('#two').evaluate("n=>getComputedStyle(n).fontSize")
    assert pop.set('#pageDisplay','target')=='target'
    click(pop,'#run')
    settled(pop)
    d.tick(page,lambda:d.marked(page).get('two'),'initial target-only reading')
    pop.eval('refresh()')
    assert pop.eval("page.provider==='google' && $('pageDisplay').value==='target'")
    assert page.locator('#two').evaluate("n=>getComputedStyle(n).fontSize")=='0px'
    assert len(mock.calls)>0
    assert pop.set('#pageDisplay','dual')=='dual'
    settled(pop)
    assert page.locator('#two').evaluate("n=>getComputedStyle(n).fontSize")==original
    capture(pop,shots,'running')
    services(pop)
    pick(pop,'microsoft')
    save(pop)
    assert pop.eval("settings.provider('page')==='microsoft' && page.provider==='google' && $('pageStatus').textContent.includes('谷歌')")
    click(pop,'#stop')
    settled(pop)
    assert not d.marked(page) and not d.status(sw)['running']
    assert page.locator('#two').evaluate("n=>getComputedStyle(n).fontSize")==original
    assert pop.eval("$('privacy').textContent.includes('微软')")
    audit.engine=mock.engine='microsoft'
    click(pop,'#runFast')
    settled(pop)
    d.tick(page,lambda:d.marked(page).get('two'),'fast reading')
    click(pop,'#stop')
    settled(pop)
    assert pop.eval("$('runFast').querySelector('use').getAttribute('href')==='#i-bolt'")
    assert not d.marked(page) and not d.status(sw)['running']
    pop.close()
    assert d.storage(sw)['local']==[PREF]


def rules(ctx, page, sw):
    # Quick switches may not erase rules configured on the full options page.
    existing=dict(host=HOST, subdomains=False, mode='manual', scope='all', input='replace',
                  allowPaths=['/page'], denyPaths=['/private'], bodySelectors=['article'], excludeSelectors=['.demo'])
    sw.evaluate('v=>chrome.storage.local.set(v)', {RULES:[existing]})
    pop=public.popup(ctx,page,sw)
    click(pop,'#settings')
    click(pop,'#previewOnly')
    save(pop)
    assert read(sw)[RULES]==[dict(existing,input='preview')]
    click(pop,'#inputMode')
    settled(pop)
    assert pop.eval("input.running && input.info.previewOnly")
    click(pop,'#settings')
    click(pop,'#allowSite')
    assert pop.eval("$('previewOnly').disabled")
    save(pop)
    assert read(sw)[RULES]==[dict(existing,input='preview',mode='off')]
    assert pop.eval("!input.running && $('run').disabled && $('lookup').disabled && $('inputMode').disabled")
    click(pop,'#settings')
    click(pop,'#allowSite')
    save(pop)
    assert pop.eval("!$('run').disabled && !$('inputMode').disabled")
    click(pop,'#settings')
    click(pop,'#allowSite')
    assert pop.set('#theme','dark')=='dark'
    sw.evaluate('v=>chrome.storage.local.set(v)', {RULES:[existing]})
    click(pop,'#saveSettings')
    wait(pop,"!$('alert').hidden && $('alert').textContent.includes('已更新')",'stale rule prevented')
    assert read(sw)[RULES]==[existing] and read(sw)[PREF]['theme']=='light'
    pop.close()

    parent=dict(existing,host='ft-lab.test',subdomains=True)
    sw.evaluate('v=>chrome.storage.local.set(v)',{RULES:[parent]})
    pop=public.popup(ctx,page,sw)
    click(pop,'#settings')
    assert pop.eval("$('allowSite').disabled && $('previewOnly').disabled && $('sitePolicy').textContent.includes('继承')")
    save(pop)
    assert read(sw)[RULES]==[parent]
    pop.close()
    sw.evaluate('key=>chrome.storage.local.remove(key)',RULES)


def video(ctx, page, sw, mock, shots):
    page.goto(d.fx.Y)
    page.bring_to_front()
    pop=public.popup(ctx,page,sw)
    before=len(mock.calls)
    capture(pop,shots,'video-home')
    click(pop,'#videoMode')
    assert pop.eval("$('videoOptions').open && !$('auth').hidden && $('autoRow').hidden && $('start').hidden")
    assert not d.status(sw)['running'] and len(mock.calls)==before and mock.ft==0
    capture(pop,shots,'login')
    pop.service('video','microsoft')
    assert pop.eval("!$('autoRow').hidden && $('auth').hidden")
    capture(pop,shots,'direct-options')
    click(pop,'#always')
    capture(pop,shots,'always')
    click(pop,'#videoMode')
    settled(pop)
    assert pop.eval("video.always && $('videoStatus').textContent.includes('本站自动')")
    assert 'ftVideoAuto.y' in read(sw)
    click(pop,'#videoMode')
    assert pop.eval("$('videoOptions').open && $('videoStop').innerText.includes('取消本站自动')")
    assert 'ftVideoAuto.y' in read(sw)
    click(pop,'#videoStop')
    settled(pop)
    assert not d.status(sw)['running'] and not d.status(sw)['armed']
    assert 'ftVideoAuto.y' not in read(sw)
    pop.close()


def main():
    parser=argparse.ArgumentParser()
    parser.add_argument('--shots',type=Path,help='将合成页面的弹窗截图存入已存在的目录')
    shots=parser.parse_args().shots
    if shots:
        assert shots.is_dir()
    with public.session() as (ctx,sw,audit):
        mock=d.Audit(ctx,False)
        page=ctx.new_page()
        page.goto(d.READER)
        page.bring_to_front()
        preferences(ctx,page,sw,shots)
        assert not mock.calls and not audit.calls and not mock.other
        assert not sw.evaluate("()=>chrome.permissions.contains({origins:['http://*/*','https://*/*']})")
        print('preferences, temporary choices and reserved API profiles passed',flush=True)
        reading(ctx,page,sw,audit,mock,shots)
        print('input, selection, reading, restore and active providers passed',flush=True)
        rules(ctx,page,sw)
        print('site controls, stale edits and inherited rules passed',flush=True)
        video(ctx,page,sw,mock,shots)
        saved=d.storage(sw)
        assert saved['local']==[PREF] and not saved['sync']
        assert all(k.endswith('.budget') for k in saved['session']), saved['session']
        assert not (mock.breach or mock.ft or mock.urlBody or mock.other or mock.blocked or audit.violation or audit.ft)
        print(json.dumps(dict(popup=True,realServiceRequests=0,mockBatches=len(mock.calls),
                              accountRequests=0,reservedServiceRequests=0,autoRevoked=True)))


if __name__=='__main__':
    main()
