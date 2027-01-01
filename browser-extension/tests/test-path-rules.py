"""路径边界与正文选择器，使用实际扩展入口和受控直连。"""
import importlib.util
import json
import tempfile
from pathlib import Path

spec = importlib.util.spec_from_file_location('site_lab', Path(__file__).with_name('test-site-rules.py'))
site = importlib.util.module_from_spec(spec)
spec.loader.exec_module(site)
public = site.public
MARK = site.MARK
TOOL = '[data-ft-reader-tool]'
PATH = '/docs/chapter'
TEXT = 'The archive contains a public field guide 🪴.'
OLD = 'The public archive reports an upcoming exhibition.'
FIXTURE = """
<nav><p id="nav">PrivateMarker navigation entry</p></nav>
<main><p id="decoy">PrivateMarker outside the chosen container</p></main>
<section id="story">
  <p id="public">The archive contains a public field guide 🪴.</p>
  <p id="ad" class="ad">PrivateMarker sponsored sidebar</p>
  <p id="inline">Mixed paragraph with an <span class="ad">PrivateMarker inline ad</span>.</p>
  <form><p id="form">PrivateMarker password instructions</p><input type="password"></form>
  <p id="editable" contenteditable="true">PrivateMarker editable draft</p>
  <p id="hidden" hidden>PrivateMarker hidden text</p>
  <textarea id="draft"></textarea>
</section>
"""


class Lab(site.Lab):
    def route(self, route):
        if route.request.url.startswith('https://' + site.CHILD + '/'):
            return route.fulfill(content_type='text/html;charset=UTF-8',
                                 body='<!doctype html><meta charset=UTF-8>' + FIXTURE)
        return super().route(route)

    def totals(self, first=0):
        rows = self.calls[first:]
        return {'requests': len(rows), 'chars': sum(row['chars'] for row in rows)}


def settings_from_popup(lab, page):
    pop = site.popup(lab, page, 'page')
    with lab.ctx.expect_page() as result:
        assert pop.press('#settings') and pop.press('#more') and pop.press('#siteSettings') and pop.press('#openFullTool')
    settings = result.value
    settings.wait_for_url('**/options.html?host=' + site.CHILD)
    settings.locator('#host').wait_for()
    return settings


def set_rules(settings, host, allow='', deny='', body='', exclude='', inherit=False):
    settings.bring_to_front()
    settings.locator('#host').fill(host)
    if not settings.locator('#rangeOptions').evaluate('node=>node.open'):
        settings.locator('#rangeOptions summary').click()
    settings.locator('#allowPaths').fill(allow)
    settings.locator('#denyPaths').fill(deny)
    settings.locator('#bodySelectors').fill(body)
    settings.locator('#excludeSelectors').fill(exclude)
    settings.locator('#subdomains').set_checked(inherit)
    settings.get_by_role('button', name='保存规则').click()


def saved(settings, host):
    settings.get_by_text('已保存 ' + host + ' 的规则。', exact=True).wait_for()


def path_blocked(lab, page, mode='page'):
    pop = site.popup(lab, page, mode)
    assert pop.eval('document.querySelector("#run").disabled && document.querySelector("#inputMode").disabled && document.querySelector("#lookup").disabled')
    assert '路径' in pop.eval('document.querySelector("#help").textContent')
    op = 'input-begin' if mode == 'input' else 'begin'
    reply = pop.eval('send(' + json.dumps(op) +
                     ',{kind:' + json.dumps(mode) + ',source:"en",provider:"microsoft",scope:"all"})')
    assert reply == {'ok': False, 'error': 'site-path'}, reply
    pop.close()


def run_info(lab, page):
    return lab.worker.evaluate("""async href=>{
      const tab=(await chrome.tabs.query({})).find(t=>t.url===href);
      const key='ftPage.'+tab.id;
      const run=(await chrome.storage.session.get(key))[key];
      if(!run?.doc)return null;
      const stats=await chrome.tabs.sendMessage(tab.id,{op:'page-stats'},{documentId:run.doc});
      return {...stats,metered:run.sent,reserved:reservedChars(run.id)};
    }""", page.url)


def assert_meter(lab, page, start):
    totals = lab.totals(start)
    info = run_info(lab, page)
    assert info['metered'] == totals['chars'], (info, totals)
    return info


def move_out_before_delivery(lab, page):
    # 延迟后台的文档复核，确定候选已入队，再移入排除区域。
    lab.worker.evaluate("""()=>{
      const original=chrome.tabs.sendMessage;
      const gate=globalThis.testDispatchGate={};
      gate.restore=()=>{chrome.tabs.sendMessage=original;delete globalThis.testDispatchGate;};
      chrome.tabs.sendMessage=(tab,message,options)=>{
        const send=()=>original.call(chrome.tabs,tab,message,options);
        if(message.op!=='page-valid'||gate.resume)return send();
        return new Promise(resolve=>{gate.resume=()=>resolve(send());});
      };
    }""")
    try:
        page.locator('#story').evaluate("""root=>{
          const p=document.createElement('p');p.id='moving';p.textContent='A public candidate waiting for a scope check.';
          root.append(p);
        }""")
        lab.wait(page, lambda: lab.worker.evaluate('!!testDispatchGate.resume'), 'candidate reached dispatch guard')
        during = run_info(lab, page)
        assert during['metered'] == lab.totals()['chars'] and during['reserved'] > 0
        page.locator('#moving').evaluate("""p=>{
          const region=document.createElement('section');region.className='ad';
          p.parentElement.append(region);region.append(p);
          p.textContent='PrivateMarker moved into a blocked region';
        }""")
        lab.worker.evaluate('testDispatchGate.resume()')
        lab.wait(page, lambda: run_info(lab, page)['reserved'] == 0, 'unsent reservation released')
        site.request_free(lab, page, 1)
        assert page.locator('#moving ' + MARK).count() == 0
    finally:
        lab.worker.evaluate('testDispatchGate.restore()')


def exercise(ctx, worker, audit):
    audit.engine = 'microsoft'
    lab = Lab(ctx, worker, audit)
    page = site.open_site(ctx, site.CHILD, PATH)
    settings = settings_from_popup(lab, page)
    set_rules(settings, site.ROOT, deny='/docs/private', inherit=True)
    saved(settings, site.ROOT)
    set_rules(settings, site.CHILD, allow='/docs', deny='/docs/drafts', body='#story:has(p)')
    settings.get_by_text('请检查路径和选择器。', exact=False).wait_for()
    set_rules(settings, site.CHILD, allow='/docs/', deny='/docs/drafts', body='#story', exclude='nav\n.ad')
    saved(settings, site.CHILD)
    site.request_free(lab, page, 0)
    assert lab.active() == []

    site.begin_web(lab, page, 'all')
    assert page.locator(MARK).count() == page.locator('#public ' + MARK).count() == 1
    assert lab.calls[0]['texts'] == [TEXT]
    initial = lab.totals()
    assert initial == {'requests': 1, 'chars': site.input_lab.utf16(TEXT)}, initial
    assert assert_meter(lab, page, 0)['hits'] == 0

    # 同一授权回看时复用缓存，新增的相同段落也不重复送译。
    pop = site.popup(lab, page, 'page')
    assert pop.set('#pageDisplay', 'source') == 'source'
    pop.close()
    page.evaluate("""text=>{
      const p=document.createElement('p');p.id='repeat';p.textContent=text;
      document.querySelector('#story').append(p);
    }""", TEXT)
    site.request_free(lab, page, 1)
    pop = site.popup(lab, page, 'page')
    assert pop.set('#pageDisplay', 'dual') == 'dual'
    pop.close()
    lab.wait(page, lambda: page.locator('#repeat ' + MARK).count() == 1, 'cached paragraph')
    cache = assert_meter(lab, page, 0)
    assert cache['hits'] == 1 and cache['requests'] == 1 and cache['cache'] == 1

    move_out_before_delivery(lab, page)
    page.locator('#story').evaluate("root=>root.id='no-match'")
    lab.wait(page, lambda: run_info(lab, page)['bodyMissing'] and page.locator(MARK).count() == 0,
             'missing selector retains originals')
    site.request_free(lab, page, 1)
    page.locator('#no-match').evaluate("root=>root.id='story'")
    lab.wait(page, lambda: page.locator('#public ' + MARK).count() == 1, 'matching selector restored from cache')

    lab.begin(page)
    lab.hold = True
    page.locator('#public').evaluate('(p,text)=>p.textContent=text', OLD)
    lab.wait(page, lambda: len(lab.calls) == 2, 'delayed request reached mock')
    assert lab.calls[-1]['texts'] == [OLD]
    old = assert_meter(lab, page, 0)
    assert old['requests'] == 1 and old['metered'] > old['chars']

    page.evaluate("""()=>{
      history.pushState({},'', '/docs/private/note');
      document.querySelector('#public').textContent='PrivateMarker protected route';
    }""")
    lab.wait(page, lambda: lab.active() == [], 'old route grants revoked')
    lab.hold = False
    site.request_free(lab, page, 2)
    assert page.locator(MARK).count() == 0
    path_blocked(lab, page)
    path_blocked(lab, page, 'input')
    site.enter_input(lab, page, 'PrivateMarker protected draft')
    page.evaluate("document.querySelector('#public').textContent='PrivateMarker newly mounted'")
    site.request_free(lab, page, 2)

    # 同源返回不会重开，也不会把跨路由缓存当作新授权使用。
    page.evaluate('history.back()')
    page.wait_for_url('**' + PATH)
    page.locator('#public').evaluate('(p,text)=>p.textContent=text', TEXT)
    site.request_free(lab, page, 2)
    assert page.locator(MARK).count() == 0
    site.begin_web(lab, page)
    assert assert_meter(lab, page, 2)['hits'] == 1
    assert lab.totals(2) == initial

    # 修改规则将当前路径排除，撤销后异步 DOM 和输入快捷键都不能送译。
    set_rules(settings, site.CHILD, allow='/docs', deny='/docs/drafts\n/docs/chapter', body='#story', exclude='nav\n.ad')
    saved(settings, site.CHILD)
    lab.wait(page, lambda: lab.active() == [], 'rule update revoked current path')
    page.bring_to_front()
    page.locator('#public').evaluate("p=>p.textContent='PrivateMarker changed after revocation'")
    path_blocked(lab, page)
    site.request_free(lab, page, 3)
    assert page.locator(MARK).count() == 0

    for route in ('/docset', '/docs/drafts/1', '/docs/private', '/docs/#/docs/private', '/docs/%70rivate'):
        page.evaluate('(route)=>history.replaceState({},"",route)', route)
        path_blocked(lab, page)
    page.evaluate("history.replaceState({},'', '/docs/privateer')")
    # 同前缀的相邻段允许开启，点译也遵守正文和排除区。
    page.locator('#public').evaluate('(p,text)=>p.textContent=text', TEXT)
    pop = site.popup(lab, page, 'page')
    assert pop.press('#lookup[aria-checked=false]')
    lab.wait(page, lambda: (run_info(lab, page) or {}).get('scope') == 'tools', 'point translation activation')
    pop.close()
    for selector in ('#nav', '#ad', '#form', '#inline'):
        page.locator(selector).hover()
        page.keyboard.down('Alt')
        page.wait_for_timeout(480)
        page.keyboard.up('Alt')
        assert page.locator(TOOL).count() == 0
    site.request_free(lab, page, 3)
    page.locator('#public').hover()
    page.keyboard.down('Alt')
    lab.wait(page, lambda: page.locator(TOOL + ' output').count() == 1 and
             page.locator(TOOL + ' output').text_content() == '译文样例', 'allowed point translation')
    page.keyboard.up('Alt')
    assert assert_meter(lab, page, 3)['requests'] == 1
    assert lab.totals(3) == initial
    assert audit.ft == audit.violation == lab.blocked == 0
    return {'initial': initial, 'cacheHits': cache['hits'], 'cacheExtraRequests': 0, 'cacheExtraChars': 0,
            'oldSent': old['metered'] - initial['chars'], 'preflightDrops': 1, 'missingContainerRequests': 0,
            'latePaints': 0, 'excludedOrRevokedRequests': 0, 'afterReturnManual': initial,
            'point': initial, 'total': lab.totals(), 'realProviderRequests': 0, 'ftGatewayRequests': 0}


def after_restart(ctx, worker, audit, extension_id):
    assert worker.url.split('/')[2] == extension_id
    audit.engine = 'microsoft'
    lab = Lab(ctx, worker, audit)
    page = site.open_site(ctx, site.CHILD, PATH)
    path_blocked(lab, page)
    settings = settings_from_popup(lab, page)
    settings.get_by_role('button', name='编辑 ' + site.CHILD, exact=True).click()
    assert settings.locator('#allowPaths').input_value() == '/docs'
    assert settings.locator('#denyPaths').input_value().splitlines() == ['/docs/chapter', '/docs/drafts']
    assert settings.locator('#bodySelectors').input_value() == '#story'
    assert settings.locator('#excludeSelectors').input_value().splitlines() == ['.ad', 'nav']
    assert lab.active() == [] and lab.calls == []
    return {'browserRestart': True, 'unpackedExtensionReattached': True, 'sameExtensionId': True,
            'pageAndInputGrants': 0, 'requests': 0}


if __name__ == '__main__':
    with tempfile.TemporaryDirectory(prefix='ft-path-rules-') as profile:
        with public.session(profile=profile) as session:
            extension_id = session[1].url.split('/')[2]
            print(json.dumps(exercise(*session), ensure_ascii=False), flush=True)
        # 自动化会在新浏览器进程重新挂载相同路径的未打包扩展，再核对同一配置目录里的规则。
        with public.session(profile=profile) as session:
            print(json.dumps(after_restart(*session, extension_id), ensure_ascii=False), flush=True)
