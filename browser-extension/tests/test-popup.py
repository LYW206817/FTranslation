"""真实 Chrome 工具栏弹窗，临时用户目录。所有页面、字幕和翻译响应均由本地模拟。"""
import argparse
import importlib.util
import json
from pathlib import Path
import account_fixture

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
    wait(pop, "typeof lock!=='undefined' && !lock && !$('home').inert && !$('home').hidden && !$('settings').disabled", 'popup ready')
    assert pop.eval("$('alert').hidden"), pop.eval("$('alert').innerText")


def startup(ctx, page, sw, shots):
    # 暂缓字幕状态所依赖的会话存储回复，保留真实扩展入口和其余消息处理。
    sw.evaluate("""()=>{
      const storage=chrome.storage.session, get=storage.get.bind(storage);
      globalThis.ftTestStatusWaiting=0;
      globalThis.ftTestReleaseStatus=new Promise(resolve=>{globalThis.ftTestResumeStatus=resolve;});
      storage.get=async(keys)=>{
        if(Array.isArray(keys)&&keys.some(key=>key.startsWith('ftVideo.'))){
          ftTestStatusWaiting++;
          await ftTestReleaseStatus;
        }
        return get(keys);
      };
      globalThis.ftTestRestoreGet=()=>{storage.get=get;};
    }""")
    pop=d.Popup(ctx,page,sw,wait_ready=False)
    try:
        d.tick(page,lambda:sw.evaluate('ftTestStatusWaiting>0'),'video status waiting for storage',4000)
        assert pop.eval("!document.querySelector('#home').hidden && document.querySelector('#home').inert && document.querySelector('#settings').disabled"), \
            'commands wait for current tab status'
        initial_layout=pop.eval("""[document.body.getBoundingClientRect().height,
          document.querySelector('#run').getBoundingClientRect().top]""")
        if shots:
            pop.image(str(shots/'startup.png'))
        assert pop.eval("document.querySelector('#startupStatus')?.textContent.includes('正在连接')"), 'loading feedback'
        wait(pop,"!document.querySelector('#retryStartup').hidden",'startup timeout shows in-place retry')
        assert pop.eval("!$('home').hidden && $('home').inert && $('settings').disabled"), 'commands remain disabled after timeout'
        if shots:
            pop.image(str(shots/'startup-retry.png'))
        sw.evaluate('()=>ftTestResumeStatus()')
        assert pop.eval("!$('retryStartup').hidden && $('home').inert"), 'late response does not finish expired startup'
        click(pop,'#retryStartup')
        settled(pop)
        assert pop.eval("$('startup').hidden && !$('run').disabled"), 'retry restores the home view'
        ready_layout=pop.eval("[document.body.getBoundingClientRect().height,$('run').getBoundingClientRect().top]")
        assert all(abs(first-ready)<=2 for first,ready in zip(initial_layout,ready_layout)), (initial_layout,ready_layout)
    finally:
        sw.evaluate('()=>{ftTestResumeStatus();ftTestRestoreGet();}')
        pop.close()


def startup_without_video_details(ctx, page, sw):
    sw.evaluate("""()=>{
      const receive=handle;
      const pending=new Promise(resolve=>{globalThis.ftTestResumeDetails=resolve;});
      globalThis.ftTestDetailsWaiting=false;
      handle=async (message,sender)=>{
        if(message.op==='status'&&message.kind==='video'&&!message.summary){
          ftTestDetailsWaiting=true;
          await pending;
        }
        return receive(message,sender);
      };
      globalThis.ftTestRestoreDetails=()=>{handle=receive;ftTestResumeDetails();};
    }""")
    pop=d.Popup(ctx,page,sw,wait_ready=False)
    try:
        d.tick(page,lambda:sw.evaluate('ftTestDetailsWaiting'),'background detail refresh',2400)
        assert pop.eval("!$('home').hidden && !$('settings').disabled && !$('run').disabled"), \
            'initial controls must not wait for detailed video status'
    finally:
        sw.evaluate('()=>ftTestRestoreDetails()')
        pop.close()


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
    return sw.evaluate('async()=>{const {installation,...preferences}=await chrome.storage.local.get(null);return preferences}')


def services(pop, scene='page'):
    click(pop,'#settings')
    click(pop,'#advanced')
    click(pop, '#services')
    assert pop.set('#scene',scene)==scene


def pick(pop, provider):
    click(pop, f'#providers [data-provider="{provider}"]')
    assert pop.eval("$('providers').querySelector('[aria-pressed=true]').dataset.provider")==provider


def choose_page_service(pop, provider, shots=None):
    # 快捷切换只弹出服务菜单，整个过程保留同一块操作面板。
    layout="[innerWidth,innerHeight,$('pageService').getBoundingClientRect().top,$('home').scrollTop]"
    before=pop.eval(layout)
    click(pop,'#pageService')
    wait(pop,"$('pageService').matches(':open')",'open page service menu')
    assert pop.eval("""!$('home').hidden && $('preferences').hidden && !$('settings').disabled &&
        [...$('pageService').options].map(o=>o.value).join(',')==='microsoft,google,ft'""")
    assert pop.eval(layout)==before
    if shots:
        capture(pop,shots,'quick-service')
    click(pop,f'#pageService option[value="{provider}"]')
    settled(pop)
    assert pop.eval("""!$('pageService').matches(':open') && $('preferences').hidden &&
        $('pageService').value===settings.provider('page') && document.activeElement===$('pageService')""")
    assert pop.eval("settings.provider('page')")==provider
    assert pop.eval(layout)==before


def language_search(pop, selector, query, first, *, commit=False):
    click(pop, selector)
    menu = '.ft-language-menu:popover-open'
    wait(pop, f"document.activeElement===document.querySelector('{menu} input')", 'focus language search')
    pop.call('Input.insertText', {'text':query})
    if first:
        assert pop.eval(f"document.querySelector('{menu} [data-highlight]')?.textContent.includes({json.dumps(first)})===true")
    else:
        assert pop.eval(f"!!document.querySelector('{menu} .ft-language-empty:not([hidden])')")
    if commit:
        for kind in ('rawKeyDown','keyUp'):
            pop.call('Input.dispatchKeyEvent', dict(type=kind,key='Enter',code='Enter',windowsVirtualKeyCode=13))
    else:
        escape(pop, 'home')
    wait(pop, f"!document.querySelector('{menu}') && document.activeElement===document.querySelector('{selector}')",
         'language menu closes and restores focus')


def preferences(ctx, page, sw, shots):
    pop=public.popup(ctx,page,sw)
    settled(pop)
    capture(pop,shots,'first')
    assert pop.eval("$('pageSource').selectedOptions[0].textContent==='英语' && "
                    "$('pageTarget').selectedOptions[0].textContent==='简体中文'")
    language_search(pop, '#pageSource', '日语', 'Japanese')
    language_search(pop, '#pageTarget', 'FRENCH', '法语')
    language_search(pop, '#pageTarget', 'zh_tw', '繁體中文')
    assert pop.eval("$('pageSource').value==='en' && $('pageTarget').value==='zh'")
    # 最长的语言名称不能越过按钮遮住音浪，选项文字仍应完整保留。
    assert pop.eval("""(()=>{
        const s=$('pageSource'), previous=s.value;
        const longest=[...s.options].filter(o=>!o.hidden&&!o.disabled).sort((a,b)=>b.text.length-a.text.length)[0];
        try {
            s.value=longest.value;
            const label=s.querySelector('selectedcontent');
            return label.textContent===longest.text && s.scrollWidth<=s.clientWidth &&
                   label.getBoundingClientRect().right<=$('swap').getBoundingClientRect().left;
        } finally { s.value=previous; }
    })()""")
    assert pop.eval("document.querySelectorAll('.quick button[role=switch]').length===3 && $('pageScope').value==='main'")
    assert pop.eval("!!$('pdfLocal').offsetWidth && !!$('glossarySettings').offsetWidth && !!$('imageOcr').offsetWidth")
    click(pop,'#settings')
    assert pop.eval("!$('quickSettings').hidden && !$('home').hidden && $('preferences').hidden")
    capture(pop,shots,'settings')
    click(pop,'#more')
    assert pop.eval("!$('tools').hidden && $('quickSettings').hidden")
    capture(pop,shots,'tools')
    escape(pop,'home')
    click(pop,'#settings')
    click(pop,'#advanced')
    # 下拉菜单先处理 Esc，不应提交刚高亮的外观，也不能把用户带离设置页。
    click(pop,'#theme')
    wait(pop,"$('theme').matches(':open')",'open theme picker')
    for key,code in [('ArrowDown',40),('Escape',27)]:
        for kind in ('rawKeyDown','keyUp'):
            pop.call('Input.dispatchKeyEvent',dict(type=kind,key=key,code=key,windowsVirtualKeyCode=code))
    wait(pop,"!$('theme').matches(':open')",'dismiss theme picker')
    assert pop.eval("!$('preferences').hidden && document.activeElement===$('theme') && $('theme').value==='system'")
    click(pop,'#services')
    assert pop.eval("Array.from($('providers').children,n=>n.dataset.provider)")==['microsoft','google','ft']
    assert pop.eval("$('serviceList').offsetWidth && $('options').offsetWidth && $('scope').offsetWidth")
    assert pop.set('#scope','all')=='all'
    assert pop.eval("$('useOnce').hidden")
    assert pop.set('#scope','main')=='main'
    assert pop.eval("!$('useOnce').hidden")
    capture(pop,shots,'services')
    pick(pop,'google')
    click(pop,'#useOnce')
    settled(pop)
    assert pop.eval("$('privacy').textContent.includes('谷歌')")
    services(pop)
    assert pop.eval("$('providers').querySelector('[aria-pressed=true]').dataset.provider")=='google'
    pick(pop,'microsoft')
    click(pop,'#services')
    assert pop.eval("$('useOnce').hidden && $('serviceList').hidden && $('scope').offsetWidth")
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
    click(pop,'#advanced')
    assert pop.set('#theme','dark')=='dark'
    save(pop)
    assert read(sw)[PREF]['providers']==DEFAULTS
    assert pop.eval("$('privacy').textContent.includes('谷歌')")
    pop.close()

    pop=public.popup(ctx,page,sw)
    assert pop.eval("document.documentElement.dataset.tone==='dark' && $('privacy').textContent.includes('微软')")
    capture(pop,shots,'dark')
    click(pop,'#settings')
    click(pop,'#advanced')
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
    choose_page_service(pop,'google',shots)
    assert read(sw)=={PREF:dict(expected,providers=dict(expected['providers'],page='google'))}
    pop.close()

    pop=public.popup(ctx,page,sw)
    settled(pop)
    assert pop.eval("$('pageService').value==='google' && !!document.querySelector('#pageService selectedcontent .google')")
    choose_page_service(pop,'microsoft')
    assert read(sw)=={PREF:expected}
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
    click(pop,'#pageService')
    click(pop,'#pageService option[value=google]')
    assert pop.eval("!$('confirmChange').hidden && $('changeHint').textContent.includes('谷歌')")
    click(pop,'#applyChange')
    settled(pop)
    assert pop.eval("page.provider==='google' && toolsOnly() && $('privacy').textContent.includes('谷歌')")
    assert not mock.calls and not audit.calls
    audit.engine=mock.engine='google'
    original=page.locator('#two').evaluate("n=>getComputedStyle(n).fontSize")
    click(pop,'#pageDisplay')
    wait(pop,"$('pageDisplay').matches(':open')",'FT display menu opens')
    assert pop.eval("getComputedStyle($('pageDisplay')).appearance==='base-select' && "
                    "getComputedStyle($('pageDisplay').selectedOptions[0]).borderRadius==='8px'")
    capture(pop,shots,'display-menu')
    click(pop,'#pageDisplay option[value=target]')
    assert pop.eval("$('pageDisplay').value==='target' && !$('pageDisplay').matches(':open')")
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
    assert pop.eval("page.lookup && $('lookup').ariaChecked==='true'")
    click(pop,'#lookup')
    settled(pop)
    assert pop.eval("!page.lookup && page.running") and d.marked(page).get('two')
    click(pop,'#lookup')
    settled(pop)
    before=len(mock.calls)
    click(pop,'#pageService')
    click(pop,'#pageService option[value=microsoft]')
    assert pop.eval("!$('confirmChange').hidden && $('applyChange').innerText==='切换并重译'")
    capture(pop,shots,'switch-confirm')
    click(pop,'#cancelChange')
    assert pop.eval("page.provider==='google' && $('pageService').value==='google' && $('stop').title.includes('谷歌')")
    assert len(mock.calls)==before and d.marked(page).get('two')
    click(pop,'#pageService')
    click(pop,'#pageService option[value=microsoft]')
    audit.engine=mock.engine='microsoft'
    click(pop,'#applyChange')
    settled(pop)
    d.tick(page,lambda:len(mock.calls)>before and d.marked(page).get('two'),'confirmed provider retranslated page')
    assert pop.eval("settings.provider('page')==='microsoft' && page.provider==='microsoft'")
    click(pop,'#stop')
    settled(pop)
    assert not d.marked(page) and pop.eval("toolsOnly() && page.lookup")
    click(pop,'#lookup')
    settled(pop)
    assert not d.status(sw)['running']
    assert page.locator('#two').evaluate("n=>getComputedStyle(n).fontSize")==original
    assert pop.eval("$('privacy').textContent.includes('微软')")
    audit.engine=mock.engine='microsoft'
    click(pop,'#shortcuts')
    click(pop,'#runFast')
    settled(pop)
    d.tick(page,lambda:d.marked(page).get('two'),'fast reading')
    click(pop,'#stop')
    settled(pop)
    assert pop.eval("$('runFast').querySelector('use').getAttribute('href')==='#i-bolt'")
    assert not d.marked(page) and not d.status(sw)['running']
    pop.close()
    assert sorted(d.storage(sw)['local'])==sorted([PREF,'ftPageLanguages'])
    assert read(sw)['ftPageLanguages']==dict(source='en',target='zh')


def rules(ctx, page, sw):
    # Quick switches may not erase rules configured on the full options page.
    existing=dict(host=HOST, subdomains=False, mode='manual', scope='all', input='replace',
                  allowPaths=['/page'], denyPaths=['/private'], bodySelectors=['article'], excludeSelectors=['.demo'])
    sw.evaluate('v=>chrome.storage.local.set(v)', {RULES:[existing]})
    pop=public.popup(ctx,page,sw)
    click(pop,'#settings')
    click(pop,'#advanced')
    click(pop,'#previewOnly')
    save(pop)
    assert read(sw)[RULES]==[dict(existing,input='preview')]
    click(pop,'#inputMode')
    settled(pop)
    assert pop.eval("input.running && input.info.previewOnly")
    click(pop,'#settings')
    click(pop,'#advanced')
    click(pop,'#allowSite')
    assert pop.eval("$('previewOnly').disabled")
    save(pop)
    assert read(sw)[RULES]==[dict(existing,input='preview',mode='off')]
    assert pop.eval("!input.running && $('run').disabled && $('lookup').disabled && $('inputMode').disabled")
    click(pop,'#settings')
    click(pop,'#advanced')
    click(pop,'#allowSite')
    save(pop)
    assert pop.eval("!$('run').disabled && !$('inputMode').disabled")
    click(pop,'#settings')
    click(pop,'#advanced')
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
    click(pop,'#advanced')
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
    click(pop,'#videoOptions summary')
    assert pop.eval("$('videoOptions').open && $('videoService').value==='ft' && $('autoRow').hidden")
    assert not d.status(sw)['running'] and len(mock.calls)==before and mock.ft==0
    capture(pop,shots,'ft-video')
    pop.service('video','microsoft')
    assert pop.eval("!$('autoRow').hidden && $('popupLogin').hidden")
    assert pop.eval("$('videoHint').hidden && !$('home').innerText.includes('仅将需要翻译')")
    assert pop.eval("$('videoAuto').type==='checkbox' && !$('videoOptions').innerText.includes('本标签') && !document.querySelector('#videoAuto option')")
    capture(pop,shots,'video-options')
    click(pop,'#videoAuto')
    capture(pop,shots,'always')
    assert pop.eval("!$('confirmChange').hidden && !$('videoAuto').checked && !videoOn()")
    click(pop,'#cancelChange')
    assert account_fixture.rule_key('y') not in read(sw) and not d.status(sw)['running']
    click(pop,'#videoAuto')
    click(pop,'#applyChange')
    settled(pop)
    assert pop.eval("video.always && $('videoOptions').open && $('videoMode').title.includes('本站自动')")
    assert account_fixture.rule_key('y') in read(sw)
    wait(pop,"video.info?.active",'connected captions')
    click(pop,'#videoMode')
    settled(pop)
    assert pop.eval("!videoOn() && $('videoAuto').checked && selectedVideo()==='microsoft'") and account_fixture.rule_key('y') in read(sw)
    pop.close()
    pop=public.popup(ctx,page,sw)
    click(pop,'#videoOptions summary')
    assert pop.eval("!videoOn() && $('videoAuto').checked && selectedVideo()==='microsoft'")
    pop.set('#videoService','google')
    assert pop.eval("!$('confirmChange').hidden && $('changeHint').textContent.includes('本站')")
    click(pop,'#cancelChange')
    assert read(sw)[account_fixture.rule_key('y')]['provider']=='microsoft'
    pop.set('#videoService','google')
    click(pop,'#applyChange')
    wait(pop,"!lock && !videoOn() && selectedVideo()==='google'",'update site provider while paused')
    assert read(sw)[account_fixture.rule_key('y')]['provider']=='google'
    click(pop,'#videoAuto')
    escape(pop,'home')
    assert pop.eval("$('confirmChange').hidden && $('videoOptions').open && document.activeElement===$('videoAuto')")
    assert account_fixture.rule_key('y') in read(sw)
    click(pop,'#videoAuto')
    click(pop,'#applyChange')
    settled(pop)
    assert not d.status(sw)['running'] and not d.status(sw)['armed']
    assert account_fixture.rule_key('y') not in read(sw)
    pop.close()


def simultaneous(ctx, page, sw, audit, mock, shots):
    # 自制 TikTok 播放器与网页正文并存，直接核对真实快捷栏中的两个独立开关。
    audit.engine=mock.engine='microsoft'
    page.goto(d.fx.T)
    page.bring_to_front()
    page.wait_for_function('v.readyState>=2')
    page.evaluate("""()=>{
      const story=document.createElement('main');
      story.innerHTML='<p id="article">The garden opens at nine on Friday.</p>';
      document.body.prepend(story);
    }""")
    pop=public.popup(ctx,page,sw)
    pop.service('video','microsoft')
    click(pop,'#run')
    settled(pop)
    click(pop,'#videoMode')
    settled(pop)
    wait(pop,'page.info?.paints>0 && video.info?.rows>0','page and TikTok captions translated')
    assert pop.eval("""!$('stop').hidden && !$('videoOptions').hidden && !$('videoOptions').open &&
        $('videoIssue').hidden && $('pageHint').hidden &&
        $('videoMode').getAttribute('aria-checked')==='true' &&
        !document.querySelector('#pageDetails,#pageSending,#videoFigures,#videoProgress') &&
        !/已显示|固定译法命中|已发送|时间项|成功批次|原轨预译/.test($('home').innerText)""")
    capture(pop,shots,'page-and-subtitles')
    click(pop,'#videoMode')
    settled(pop)
    assert pop.eval("!videoOn() && page.running && !$('stop').hidden && !$('videoOptions').hidden")
    assert d.marked(page).get('article')
    click(pop,'#videoMode')
    settled(pop)
    wait(pop,'video.info?.active','restart video')
    click(pop,'#stop')
    settled(pop)
    assert pop.eval("videoOn() && !page.running && $('stop').hidden && !$('videoOptions').hidden")
    assert not d.marked(page)
    # 划词、输入和字幕同时开启时，主界面不应随三份使用说明一起增长。
    click(pop,'#lookup')
    settled(pop)
    click(pop,'#inputMode')
    settled(pop)
    wait(pop,"toolsOnly() && input.running && video.info?.active && !$('visualTools').hidden",'all shortcuts active')
    capture(pop,shots,'active-shortcuts')
    assert pop.eval("""$('shortcutGuide').hidden && $('visualConsent').hidden && $('pageHint').hidden &&
        document.querySelectorAll('.quick [aria-checked=true]').length===3 &&
        $('home').scrollHeight===$('home').clientHeight && innerHeight<=470 &&
        $('pageService').offsetWidth>0 && $('shortcuts').offsetWidth>0 && $('visualSync').offsetWidth>0 &&
        $('pageService').getBoundingClientRect().top>$('shortcuts').getBoundingClientRect().bottom""")
    click(pop,'#shortcuts')
    assert pop.eval("!$('shortcutGuide').hidden && $('shortcutGuide').innerText.includes('Alt + Shift + I')")
    capture(pop,shots,'shortcuts-guide')
    assert pop.eval("$('home').scrollHeight===$('home').clientHeight")
    escape(pop,'home')
    click(pop,'#visualSync')
    assert pop.eval("$('shortcutGuide').hidden && !$('visualConsent').hidden && !video.info.visualSync")
    capture(pop,shots,'capture-confirmation')
    escape(pop,'home')
    assert pop.eval("$('visualConsent').hidden && document.activeElement===$('visualSync')")
    click(pop,'#settings')
    click(pop,'#more')
    capture(pop,shots,'active-more')
    assert pop.eval("$('home').scrollHeight===$('home').clientHeight")
    escape(pop,'home')
    click(pop,'#pageService')
    wait(pop,"$('pageService').matches(':open') && !$('home').hidden && $('preferences').hidden",'inline menu')
    escape(pop,'home')
    wait(pop,"!$('pageService').matches(':open')",'close only the menu')
    settled(pop)
    assert pop.eval("document.activeElement===$('pageService') && toolsOnly() && input.running && videoOn()")
    for control in ('#inputMode','#lookup'):
        click(pop,control)
        settled(pop)
    click(pop,'#videoMode')
    settled(pop)
    assert pop.eval("!page.running && !videoOn()")
    pop.close()


def desktop_fallback(ctx,page,sw,audit,mock):
    audit.engine=mock.engine='microsoft'
    mock.fault='refused'
    page.goto(d.READER)
    page.bring_to_front()
    pop=public.popup(ctx,page,sw)
    pop.service('page','microsoft')
    click(pop,'#run')
    wait(pop,"page.info?.error==='provider-denied'",'web translation refused')
    assert pop.eval("!$('pageHint').hidden && $('pageHint').innerText.includes('拒绝') && $('pageHint').innerText.includes('截图翻译')")
    click(pop,'#stop')
    settled(pop)
    assert pop.eval("$('pageHint').hidden")
    click(pop,'#videoMode')
    assert pop.eval("$('alert').innerText.includes('YouTube') && $('alert').innerText.includes('实时同传')")
    pop.close()

    mock.fault='limit'
    page.goto(d.fx.T)
    page.bring_to_front()
    page.wait_for_function('v.readyState>=2')
    pop=public.popup(ctx,page,sw)
    pop.service('video','microsoft')
    click(pop,'#videoMode')
    page.evaluate('v.play()')
    wait(pop,"video.info?.error==='limit'",'subtitle translation limited')
    assert pop.eval("!$('videoIssue').hidden && $('videoIssue').innerText.includes('已停止发送') && $('videoIssue').innerText.includes('实时同传')"), pop.eval("$('videoIssue').innerText")
    click(pop,'#videoMode')
    settled(pop)
    assert pop.eval("$('videoIssue').hidden")
    pop.close()
    mock.fault=''


def provider_language_inventory(ctx,page,sw):
    page.goto(d.READER)
    page.bring_to_front()
    pop=public.popup(ctx,page,sw)

    def engines(provider):
        for scene in ('page','input'):
            services(pop,scene)
            pick(pop,provider)
            save(pop)

    engines('google')
    assert pop.eval("$('pageTarget').querySelectorAll('option:not([hidden],[disabled])').length") == 249
    assert pop.eval("!$('pageTarget').querySelector('[value=br]').hidden && $('pageTarget').querySelector('[value=mn-Mong]').hidden")

    services(pop,'input')
    pick(pop,'microsoft')
    save(pop)
    assert pop.eval("$('pageTarget').querySelectorAll('option:not([hidden],[disabled])').length") == 268
    for code, alias, label in [('lg','lug','卢干达语'),('ny','nya','齐切瓦语'),('rn','run','隆迪语')]:
        options = pop.eval(f"""[...$('pageTarget').options]
            .filter(o=>!o.hidden && !o.disabled && {json.dumps([code,alias])}.includes(o.value))
            .map(o=>o.value)""")
        assert options == [code], (code, alias, options)
        language_search(pop, '#pageTarget', alias, label)

    assert pop.set('#pageTarget','br') == 'br'
    engines('microsoft')
    assert pop.eval("$('pageTarget').value==='br' && $('pageTarget').selectedOptions[0].disabled")
    assert pop.eval("$('pageTarget').querySelectorAll('option:not([hidden],[disabled])').length") == 156
    assert pop.eval("!$('pageTarget').querySelector('[value=mn-Mong]').hidden")
    language_search(pop, '#pageTarget', 'Breton', None)
    click(pop,'#run')
    assert pop.eval("$('alert').textContent.includes('当前服务不支持所选语向') && !page.running")
    language_search(pop, '#pageTarget', 'mn-Mong', 'Mongolian', commit=True)
    assert pop.eval("$('pageTarget').value==='mn-Mong'")
    language_search(pop, '#pageSource', '卢干达语', '卢干达语')
    language_search(pop, '#pageTarget', '卢干达语', '卢干达语', commit=True)
    assert pop.eval("$('pageTarget').value==='lg'")
    language_search(pop, '#pageTarget', 'lug', '卢干达语')
    language_search(pop, '#pageTarget', '尼昂加语', '齐切瓦语')
    language_search(pop, '#pageTarget', '隆迪语', '隆迪语')
    language_search(pop, '#pageTarget', '博多语', '博多语')
    pop.close()

    page.goto(d.fx.Y)
    page.bring_to_front()
    pop=public.popup(ctx,page,sw)
    for service in ('microsoft','ft','microsoft'):
        services(pop,'video')
        pick(pop,service)
        save(pop)
        assert pop.eval("$('videoDirection').value==='auto'")
        assert pop.eval("$('videoDirection').selectedOptions[0].disabled") is (service=='ft')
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
        startup(ctx,page,sw,shots)
        startup_without_video_details(ctx,page,sw)
        print('toolbar startup loading, timeout and retry passed',flush=True)
        preferences(ctx,page,sw,shots)
        assert not mock.calls and not audit.calls and not mock.other
        assert not sw.evaluate("()=>chrome.permissions.contains({origins:['http://*/*','https://*/*']})")
        print('preferences, temporary choices and reserved API profiles passed',flush=True)
        reading(ctx,page,sw,audit,mock,shots)
        print('input, selection, reading, restore and active providers passed',flush=True)
        rules(ctx,page,sw)
        print('site controls, stale edits and inherited rules passed',flush=True)
        video(ctx,page,sw,mock,shots)
        simultaneous(ctx,page,sw,audit,mock,shots)
        desktop_fallback(ctx,page,sw,audit,mock)
        print('compact popup and independent controls passed',flush=True)
        saved=d.storage(sw)
        assert sorted(saved['local'])==sorted([PREF,'ftPageLanguages']) and not saved['sync']
        assert all(k.endswith('.budget') for k in saved['session']), saved['session']
        provider_language_inventory(ctx,page,sw)
        print('Google and Microsoft menus, 268-option union, language aliases and unsupported-pair guard passed',flush=True)
        assert not (mock.breach or mock.ft or mock.urlBody or mock.other or mock.blocked or audit.violation or audit.ft)
        print(json.dumps(dict(popup=True,realServiceRequests=0,mockBatches=len(mock.calls),
                              accountRequests=0,reservedServiceRequests=0,autoRevoked=True)))


if __name__=='__main__':
    main()
