"""验证站点规则，从 Chrome 实际扩展弹窗打开设置，使用自制网页与模拟微软。"""
import importlib.util
import json
from pathlib import Path
from urllib.parse import urlsplit


base = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location('input_lab', base / 'test-input.py')
input_lab = importlib.util.module_from_spec(spec)
spec.loader.exec_module(input_lab)
public = input_lab.public
ROOT = 'policy.ft-lab.test'
CHILD = 'shop.' + ROOT
SIBLING = 'support.' + ROOT
OUTSIDE = 'fakepolicy.ft-lab.test'
DOC = """<!doctype html><html lang="en"><meta charset="utf-8">
<nav><p id="nav">Navigation links in the public archive.</p></nav>
<main><p id="first">The public garden opens on Saturday.</p>
<label>Draft<textarea id="draft"></textarea></label>
<input id="secret" type="password" value="PrivateMarker example">
<p id="anchor">The garden has a special exhibit.</p></main></html>"""
MARK = '[data-ft-translation]'


class Lab(input_lab.Lab):
    def route(self, route):
        req = route.request
        url = urlsplit(req.url)
        if url.scheme == "chrome-extension":
            return route.continue_()
        if url.hostname in (ROOT, CHILD, SIBLING, OUTSIDE):
            return route.fulfill(content_type='text/html;charset=UTF-8', body=DOC)
        if url.hostname == 'edge.microsoft.com' and req.service_worker:
            assert req.method == 'POST'
            assert not any(req.all_headers().get(key) for key in ('cookie','authorization','referer'))
            texts = req.post_data_json
            assert not any('PrivateMarker' in text for text in texts)
            self.calls.append({'texts':texts, 'chars':sum(map(input_lab.utf16,texts))})
            self.pending.append((route, texts))
            return
        if req.service_worker:
            self.blocked += 1
        route.abort()

    def release(self):
        while self.pending and not self.hold:
            route,texts = self.pending.pop(0)
            try:
                route.fulfill(json=[{'translations':[{'text':'译文样例','to':'zh-Hans'}]} for _ in texts])
            except Exception as exc:
                if not any(name in str(exc) for name in ('Invalid InterceptionId','Invalid requestId','Fetch.fulfillRequest')):
                    raise

    def active(self):
        return self.worker.evaluate("""async()=>{
            const runs=Object.entries(await chrome.storage.session.get())
              .filter(([key])=>key.startsWith('ftPage.')||key.startsWith('ftInput.')).map(([,value])=>value);
            return (await Promise.all(runs.map(async value=>
              [new URL((await chrome.tabs.get(value.tab)).url).hostname,value.kind]))).sort();
        }""")


def open_site(ctx, host, path='/page'):
    page = ctx.new_page()
    page.goto('https://'+host+path)
    return page


def popup(lab, page, mode):
    page.bring_to_front()
    pop = public.popup(lab.ctx,page,lab.worker)
    selector = '#inputMode' if mode=='input' else '#stop:not([hidden]),#run:not([hidden])'
    assert pop.eval('!!document.querySelector('+json.dumps(selector)+')?.offsetWidth')
    pop.eval('refresh()')
    return pop


def begin_web(lab, page, scope='site'):
    pop = popup(lab,page,'page')
    if scope is None:
        # 无继承规则的新站点直接使用快捷栏默认范围。
        assert pop.eval("!page.pageSite.rule.host && settings.scope==='main'")
    else:pop.scope(scope)
    assert pop.press('#run')
    lab.wait(page,lambda:pop.eval('!lock && page.running && !document.querySelector("#stop").hidden'),
             'page authorization missing')
    pop.close()
    lab.wait(page,lambda:page.locator(MARK).count()>0,'page translation missing')


def save(settings, host, mode='manual', scope='main', input_mode='replace', subdomains=False):
    settings.bring_to_front()
    settings.locator('#host').fill(host)
    if not settings.locator('#subdomains').is_disabled():
        settings.locator('#subdomains').set_checked(subdomains)
    settings.locator('#mode').select_option('manual')
    settings.locator('#scope').select_option(scope)
    settings.locator('#input').select_option(input_mode)
    settings.locator('#mode').select_option(mode)
    settings.get_by_role('button',name='保存规则').click()
    expected = "已保存 "+host.lower().rstrip(".")+" 的规则。"
    public.d.tick(settings,lambda:settings.locator('#status').inner_text()==expected,
                  'rule save result: '+settings.locator('#status').inner_text())


def remove(settings, host):
    settings.bring_to_front()
    settings.get_by_role('button',name='删除 '+host,exact=True).click()
    settings.get_by_text("已删除 "+host+" 的规则。",exact=True).wait_for()


def blocked(lab, page, mode):
    pop = popup(lab,page,mode)
    assert pop.eval('document.querySelector("#run").disabled && document.querySelector("#inputMode").disabled && document.querySelector("#lookup").disabled')
    op = 'input-begin' if mode=='input' else 'begin'
    reply = pop.eval("send("+json.dumps(op)+",{kind:"+json.dumps(mode)+",source:'en',provider:'microsoft'})")
    assert reply == {'ok':False,'error':'site-off'}, reply
    pop.close()


def request_free(lab,page,expected):
    page.wait_for_timeout(450)
    lab.release()
    assert len(lab.calls)==expected, lab.calls[expected:]


def enter_input(lab,page,text):
    draft = input_lab.selected(page,'#draft',text)
    page.keyboard.press(input_lab.SHORTCUT)
    return draft


def exercise(ctx,worker,audit):
    audit.engine='microsoft'
    lab=Lab(ctx,worker,audit)
    page=open_site(ctx,CHILD)
    child_cdp=ctx.new_cdp_session(page)
    pop=popup(lab,page,'page')
    with ctx.expect_page() as result:
        assert pop.press('#settings') and pop.press('#more') and pop.press('#siteSettings') and pop.press('#openFullTool')
    settings=result.value
    settings.wait_for_url('**/options.html?host='+CHILD)
    public.d.tick(settings,lambda:settings.locator('#host').input_value()==CHILD,'current host did not prefill')
    settings.locator('#host').fill('https://invalid.example/path')
    settings.get_by_role('button',name='保存规则').click()
    assert '有效的域名' in settings.locator('#status').inner_text()
    worker.evaluate("""()=>chrome.storage.local.set({'ftVideoAuto.y':{testMarker:'legacy'}})""")
    save(settings,ROOT.upper()+'.','manual','all','preview',True)
    assert settings.get_by_text(ROOT+' 及其子域名').is_visible()
    request_free(lab,page,0)
    assert lab.active()==[]

    sibling=open_site(ctx,SIBLING)
    begin_web(lab,sibling)
    lab.wait(sibling,lambda:sibling.locator('#nav '+MARK).count()==1,'inherited whole-page range')
    begin_web(lab,page)
    lab.wait(page,lambda:page.locator('#nav '+MARK).count()==1,'whole-page child range')
    lab.begin(page)
    draft=enter_input(lab,page,'Keep the original draft here.')
    input_lab.assert_view(lab,page,child_cdp,'原文已保留')
    preview,buttons=input_lab.status(child_cdp)
    assert '关闭' in preview and '替换选区' not in preview and 'replace' not in buttons
    page.keyboard.press(input_lab.CONFIRM)
    assert draft.input_value()=='Keep the original draft here.'
    before=len(lab.calls)
    page.keyboard.press('Escape')
    input_lab.selected(page,'#secret')
    page.keyboard.press(input_lab.SHORTCUT)
    request_free(lab,page,before)

    save(settings,CHILD,'manual','main','replace')
    lab.wait(page,lambda:lab.active()==[[SIBLING,'page']],'exact rule must revoke both child authorizations only')
    assert page.locator(MARK).count()==0 and sibling.locator(MARK).count()>0
    request_free(lab,page,before)
    begin_web(lab,page)
    assert page.locator('#nav '+MARK).count()==0
    lab.begin(page)
    draft=enter_input(lab,page,'Confirm the edited draft.')
    input_lab.assert_view(lab,page,child_cdp,'替换选区')
    assert {'replace','close'}<=input_lab.status(child_cdp)[1].keys()
    page.keyboard.press(input_lab.CONFIRM)
    assert draft.input_value()=='译文样例'
    page.keyboard.press('Control+z')
    assert draft.input_value()=='Confirm the edited draft.'

    # 保持另一标签授权，挂起正在更新的两类请求，再从设置停用此站。
    lab.hold=True
    before=len(lab.calls)
    page.evaluate("document.querySelector('#first').textContent='A different paragraph is waiting for a reply.'")
    lab.wait(page,lambda:len(lab.calls)==before+1,'page old request did not reach fixture')
    enter_input(lab,page,'An old editor reply is pending.')
    lab.wait(page,lambda:len(lab.calls)==before+2,'input old request did not reach fixture')
    save(settings,CHILD,'off')
    lab.wait(page,lambda:lab.active()==[[SIBLING,'page']],'disable did not revoke both child grants')
    lab.hold=False
    request_free(lab,page,before+2)
    assert page.locator(MARK).count()==0 and input_lab.status(child_cdp)==('',{})
    assert draft.input_value()=='An old editor reply is pending.'
    assert sibling.locator(MARK).count()>0
    blocked(lab,page,'page')
    blocked(lab,page,'input')
    page.reload()
    blocked(lab,page,'page')
    request_free(lab,page,before+2)

    # 删除精确规则后重新继承，当前标签仍需要点击开启。
    remove(settings,CHILD)
    request_free(lab,page,before+2)
    begin_web(lab,page,'main')
    assert page.locator('#nav '+MARK).count()==0
    lab.begin(page)
    before=len(lab.calls)
    page.evaluate("location.hash='anchor'")
    page.wait_for_timeout(260)
    assert sorted(lab.active())==sorted([[CHILD,'input'],[CHILD,'page'],[SIBLING,'page']])
    request_free(lab,page,before)
    reading = [[CHILD,'page'],[SIBLING,'page']]
    page.evaluate("""history.pushState({},'', '/next');
        document.querySelector('#first').textContent='This public chapter continues on a new route.';""")
    lab.wait(page,lambda:lab.active()==reading and len(lab.calls)>before and
             page.locator('#first '+MARK).is_visible(),'SPA keeps page reading and clears input authorization')
    assert page.locator('#nav '+MARK).count()==0
    before=len(lab.calls)
    enter_input(lab,page,'Input translation needs a new authorization.')
    request_free(lab,page,before)

    lab.begin(page)
    before=len(lab.calls)
    page.evaluate("""location.hash='/client-route';
        document.querySelector('#first').textContent='Reading continues on the fragment route.';""")
    lab.wait(page,lambda:lab.active()==reading and len(lab.calls)>before and
             page.locator('#first '+MARK).is_visible(),'hash route keeps page reading and clears input authorization')
    assert page.locator('#nav '+MARK).count()==0

    page.goto('https://'+OUTSIDE+'/page')
    begin_web(lab,page,None)
    assert page.locator('#nav '+MARK).count()==0
    before=len(lab.calls)
    page.goto('https://'+CHILD+'/load-again')
    request_free(lab,page,before)
    save(settings,CHILD,'off')
    settings.reload()
    settings.get_by_role('button',name='编辑 '+CHILD).wait_for()
    blocked(lab,page,'page')
    request_free(lab,page,before)
    snapshot=lab.worker.evaluate("""()=>chrome.storage.local.get(['ftPageSiteRules','ftVideoAuto.y'])""")
    assert snapshot['ftVideoAuto.y']=={'testMarker':'legacy'}
    assert len(snapshot['ftPageSiteRules'])==2
    assert audit.ft==audit.violation==lab.blocked==0
    return {'requests':len(lab.calls),'chars':sum(row['chars'] for row in lab.calls),
            'noUnexpectedWorkerRequests':True,'noFtGatewayRequests':True,
            'savedRuleCount':len(snapshot['ftPageSiteRules']),
            'checked':['popup settings','domain precedence','whole page and temporary body scope',
                       'preview, replacement and undo','password exclusion','stale page and input replies',
                       'multi-tab revocation','page continuity and input revocation on path and fragment routes',
                       'site change','document and options page reload','legacy video storage']}


if __name__=='__main__':
    with public.session() as (ctx,worker,audit):
        print(json.dumps(exercise(ctx,worker,audit),ensure_ascii=False,indent=2))
