"""网页术语与重复送译，从隔离 Chrome 的实际扩展弹窗和设置页操作。"""
import importlib.util
import json
from pathlib import Path
from urllib.parse import parse_qs, urlsplit

spec = importlib.util.spec_from_file_location('paths', Path(__file__).with_name('test-path-rules.py'))
paths = importlib.util.module_from_spec(spec)
spec.loader.exec_module(paths)
site = paths.site
public = paths.public
MARK = paths.MARK
TERM = 'Cold start'
ONLINE = ['Cold starter', 'cold start', 'Cold start.', 'A Cold start can take time 🪴.']
MASKED = ['Cold starter', 'cold start', 'A ⟦1⟧ can take time 🪴.']
DELAYED = 'Deferred request specimen'
FAULT = 'Reply missing specimen'
CACHE_ROWS = 520


class Lab(paths.Lab):
    def __init__(self, ctx, worker, audit):
        super().__init__(ctx, worker, audit)
        self.docs = {}
        self.outputs = {}
        self.fault = False
        self.reject_batches = False
        self.http_error = False

    def route(self, route):
        req = route.request
        url = urlsplit(req.url)
        if url.hostname in (site.CHILD, site.SIBLING):
            body = self.docs.get((url.hostname, url.path), '')
            return route.fulfill(content_type='text/html;charset=UTF-8',
                                 body='<!doctype html><meta charset="utf-8"><main>'+body+'</main>')
        if url.hostname in ('edge.microsoft.com', 'translate.googleapis.com') and req.service_worker:
            microsoft = url.hostname == 'edge.microsoft.com'
            params = parse_qs(url.query)
            target = params['to' if microsoft else 'tl'][0]
            lines = req.post_data_json if microsoft else parse_qs(req.post_data)['q']
            assert req.method == 'POST'
            assert not any(req.all_headers().get(key) for key in ('cookie','authorization','referer'))
            assert not any('PrivateMarker' in text or '指定译法' in text for text in lines)
            self.calls.append({'provider':'microsoft' if microsoft else 'google','to':target,
                               'texts':lines,'chars':sum(map(site.input_lab.utf16,lines))})
            self.pending.append((route, microsoft, target, lines))
            return
        return super().route(route)

    def release(self):
        while self.pending and not self.hold:
            route, microsoft, target, lines = self.pending.pop(0)
            prefix = 'Microsoft: ' if microsoft else 'Google: '
            outputs = [self.outputs.get(text,prefix+text) for text in lines]
            reply = [{'translations':[{'text':text,'to':target}]} for text in outputs] if microsoft else outputs
            if self.fault and FAULT in lines:
                reply[lines.index(FAULT)] = {'translations': []}
            try:
                if self.http_error:
                    route.fulfill(status=503,json={})
                elif self.reject_batches and len(lines)>1:
                    route.fulfill(status=413,json={})
                else:
                    route.fulfill(json=reply)
            except Exception as exc:
                if not any(code in str(exc) for code in ('Fetch.fulfillRequest','Invalid InterceptionId','Invalid requestId')):
                    raise

    def flat(self, since=0):
        return [text for call in self.calls[since:] for text in call['texts']]


def options(lab, page):
    pop = site.popup(lab, page, 'page')
    with lab.ctx.expect_page() as result:
        assert pop.press('#more') and pop.press('#glossarySettings') and pop.press('#openFullTool')
    settings = result.value
    settings.wait_for_url('**/options.html#glossary')
    pop.close()
    return settings


def edit(settings, text, source='en', enabled=True, valid=True):
    settings.bring_to_front()
    if settings.locator('#glossary').is_hidden():
        settings.locator('nav [href="#glossary"]').click()
    settings.locator('#glossarySource').select_option(source)
    if settings.locator('#glossaryEntries').is_hidden():
        settings.locator('#bulkEdit').click()
    settings.locator('#glossaryEntries').fill(text)
    settings.locator('#glossaryEnabled').set_checked(enabled)
    settings.locator('#glossarySave').click()
    expected = '已保存当前语向的术语。' if valid else '请检查第 3 行'
    settings.get_by_text(expected,exact=valid).wait_for()


def start(lab, page, provider='microsoft', source='en', scope='all', keep=False):
    lab.audit.engine = provider
    pop = site.popup(lab, page, 'page')
    if scope!='tools':
        pop.scope(scope)
    pop.direction(source)
    pop.service('page',provider)
    assert pop.press('#lookup' if scope=='tools' else '#run')
    lab.wait(page,lambda:pop.eval('!lock && !document.querySelector("#progress").hidden'),
             'page authorization missing')
    if keep:
        return pop
    pop.close()


def stop(lab, page):
    pop = site.popup(lab, page, 'page')
    assert pop.press('#lookup[aria-pressed=true]' if pop.eval('toolsOnly()') else '#stop')
    lab.wait(page,lambda:pop.eval('!lock && document.querySelector("#progress").hidden'),'stop page')
    pop.close()


def paint(lab, page, element, expected):
    target = page.locator(element+' '+MARK)
    lab.wait(page,lambda:target.count() and target.evaluate('(host)=>host.shadowRoot.textContent')==expected,'wrong translation for '+element)


def add(page, identifier, text):
    page.evaluate("""([id,text])=>{
        const p=document.createElement('p');
        p.id=id;p.textContent=text;document.querySelector('main').append(p);
    }""",[identifier,text])


def totals_at(lab, page, begin):
    state = paths.run_info(lab, page)
    total = lab.totals(begin)
    assert state['metered']==total['chars'] and state['reserved']==0, (state,total)
    return total


def check_sentences(lab, page, provider, target, begin):
    # 整词、大小写、标点和句中术语都走真实的页面提取与渲染链路。
    prefix = provider + ': '
    paint(lab, page, '#online0', prefix+'Cold starter')
    paint(lab, page, '#online1', prefix+'cold start')
    paint(lab, page, '#online2', target+'.')
    paint(lab, page, '#online3', prefix+'A '+target+' can take time 🪴.')
    assert sorted(lab.flat(begin)) == sorted(MASKED)


def glossary(lab):
    lab.docs[(site.CHILD,paths.PATH)] = (
        '<h2 id="short">'+TERM+'</h2><p id="long">Cold start delay</p>'+
        ''.join(f'<p id="online{i}">{text}</p>' for i,text in enumerate(ONLINE))+
        '<p id="chinese">冷启动</p>')
    page = site.open_site(lab.ctx,site.CHILD,paths.PATH)
    settings = options(lab,page)
    entries = 'Cold start => 指定译法甲\nCold start delay => 指定译法乙'
    edit(settings,entries+'\nCold start => 冲突',valid=False)
    edit(settings,entries)
    edit(settings,'冷启动 => Local startup label','zh')
    settings.reload()
    settings.locator('#glossarySource').select_option('en')
    assert settings.locator('#glossaryEntries').input_value()==entries

    initial = len(lab.calls)
    lab.hold = True
    pop = start(lab,page,keep=True)
    lab.wait(page,lambda:len(lab.calls)>initial,'initial request')
    add(page,'duplicate',ONLINE[0])
    add(page,'duplicateTerm',TERM)
    site.request_free(lab,page,initial+1)
    lab.hold = False
    paint(lab,page,'#short','指定译法甲')
    paint(lab,page,'#long','指定译法乙')
    paint(lab,page,'#duplicateTerm','指定译法甲')
    check_sentences(lab,page,'Microsoft','指定译法甲',initial)
    paint(lab,page,'#duplicate','Microsoft: '+ONLINE[0])
    pop.eval('refresh()')
    lab.wait(page,lambda:'固定译法命中 4 次' in pop.eval('document.querySelector("#pageSending").textContent'),
             'popup terminology counter')
    assert pop.eval('document.querySelector("#billed").textContent')=='1'
    pop.close()
    initial_totals = totals_at(lab,page,initial)
    stats = paths.run_info(lab,page)
    assert stats['terms']==4 and stats['hits']>=2

    lab.hold = True
    add(page,'delayed',DELAYED)
    lab.wait(page,lambda:DELAYED in lab.flat(initial),'delayed request sent')
    edit(settings,entries.replace('指定译法甲','指定译法新版'))
    lab.hold = False
    site.request_free(lab,page,initial+2)
    assert paths.run_info(lab,page) is None and not page.locator(MARK).count()
    page.evaluate("['delayed','duplicate','duplicateTerm'].forEach(id=>document.getElementById(id).remove())")

    pos = len(lab.calls)
    start(lab,page,'google')
    paint(lab,page,'#short','指定译法新版')
    check_sentences(lab,page,'Google','指定译法新版',pos)
    google = totals_at(lab,page,pos)
    stop(lab,page)

    pos = len(lab.calls)
    start(lab,page,'google','zh')
    paint(lab,page,'#chinese','Local startup label')
    site.request_free(lab,page,pos)
    assert not page.locator('#short '+MARK).count()

    edit(settings,entries,enabled=False)
    assert paths.run_info(lab,page)['source']=='zh'
    stop(lab,page)
    pos = len(lab.calls)
    start(lab,page)
    paint(lab,page,'#short','Microsoft: '+TERM)
    paint(lab,page,'#long','Microsoft: Cold start delay')
    paint(lab,page,'#online3','Microsoft: '+ONLINE[3])
    assert sorted(lab.flat(pos))==sorted([TERM,'Cold start delay',*ONLINE])
    disabled = totals_at(lab,page,pos)

    edit(settings,'Cold start delay => 指定译法乙')
    pos = len(lab.calls)
    start(lab,page)
    paint(lab,page,'#short','Microsoft: '+TERM)
    paint(lab,page,'#long','指定译法乙')
    deleted = totals_at(lab,page,pos)
    settings.bring_to_front()
    settings.locator('#bulkEdit').click()
    settings.locator('#glossaryClear').click()
    assert not settings.locator('#glossaryEntries').input_value()
    settings.locator('#glossarySave').click()
    settings.get_by_text('已保存当前语向的术语。',exact=True).wait_for()
    pos = len(lab.calls)
    start(lab,page)
    paint(lab,page,'#long','Microsoft: Cold start delay')
    cleared = totals_at(lab,page,pos)

    edit(settings,entries)
    pos = len(lab.calls)
    start(lab,page,scope='tools')
    page.locator('#short').hover()
    page.keyboard.down('Alt')
    card = page.locator('[data-ft-reader-tool]')
    lab.wait(page,lambda:card.count() and card.locator('output').text_content()=='指定译法甲','standalone quick lookup')
    page.keyboard.up('Alt')
    site.request_free(lab,page,pos)
    stop(lab,page)
    settings.bring_to_front()
    settings.locator('nav [href="#sites"]').click()
    paths.set_rules(settings,site.CHILD,allow='/docs',deny='/docs/private')
    paths.saved(settings,site.CHILD)
    page.evaluate("history.pushState({},'', '/docs/private/note')")
    paths.path_blocked(lab,page)
    site.request_free(lab,page,pos)
    assert not page.locator(MARK).count() and paths.run_info(lab,page) is None

    lab.docs[(site.SIBLING,'/base')] = '<p id="different">'+ONLINE[0]+'</p>'
    cross = site.open_site(lab.ctx,site.SIBLING,'/base')
    start(lab,cross)
    paint(lab,cross,'#different','Microsoft: '+ONLINE[0])
    other_site = totals_at(lab,cross,pos)
    stop(lab,cross)

    edit(settings,entries+'\nFFT => fft\nParse tree => 语法树')
    lab.docs[(site.SIBLING,'/mixed')] = (
        '<p id="term1">Cold start</p><p id="term2">Cold start delay</p>'
        '<p id="term3">FFT</p><p id="term4">Parse tree</p>'
        '<p id="remote1">Remote first</p><p id="remote2">Remote second</p>')
    mixed = site.open_site(lab.ctx,site.SIBLING,'/mixed')
    pos = len(lab.calls)
    lab.reject_batches = lab.hold = True
    start(lab,mixed)
    lab.wait(mixed,lambda:len(lab.calls)==pos+1,'mixed batch reached provider')
    # 两个拆分批次均在送译前失效一次，恢复时必须继续分开送。
    lab.worker.evaluate("""() => {
      const before=chrome.tabs.sendMessage;
      const fence=globalThis.splitFence={drops:0,restore:()=>{chrome.tabs.sendMessage=before;}};
      chrome.tabs.sendMessage=(tab,message,options)=>{
        if(message.op==='page-valid'&&fence.drops<2){
          fence.drops++;
          return Promise.resolve({ok:false});
        }
        return before.call(chrome.tabs,tab,message,options);
      };
    }""")
    try:
        lab.hold = False
        paint(lab,mixed,'#term3','fft')
        paint(lab,mixed,'#remote1','Microsoft: Remote first')
        paint(lab,mixed,'#remote2','Microsoft: Remote second')
        assert lab.worker.evaluate('splitFence.drops')==2
    finally:
        lab.worker.evaluate('splitFence.restore()')
    batches = [call['texts'] for call in lab.calls[pos:]]
    assert batches[0]==['Remote first','Remote second']
    assert sorted(batches[1:])==[['Remote first'],['Remote second']], batches
    rejected_split = totals_at(lab,mixed,pos)
    lab.reject_batches = False
    stop(lab,mixed)
    mixed.close()

    storage = lab.worker.evaluate("""async()=>Object.fromEntries(await Promise.all(
        ['local','session','sync'].map(async area=>[area,JSON.stringify(await chrome.storage[area].get(null))])))""")
    for value in storage.values():
        assert not any(text in value for text in ONLINE+MASKED+[DELAYED])
    assert '指定译法甲' in storage['local'] and not any('指定译法甲' in storage[x] for x in ('session','sync'))
    settings.close()
    page.close()
    cross.close()
    return dict(initial=initial_totals,glossaryMatches=stats['terms'],sameGrantReuse=stats['hits'],
                google=google,otherSite=other_site,rejectedSplit=rejected_split,disabled=disabled,deleted=deleted,cleared=cleared,
                termOnlyDirectionRequests=0,quickLookupRequests=0,excludedRequests=0,oldVersionPaints=0)


def sentence_cases(lab):
    path = '/sentences'
    lab.docs[(site.SIBLING,path)] = (
        '<p id="multi">A Cold <em>start delay</em> affects every API and API.</p>'
        '<p id="bad">A Cold start can be slow.</p>'
        '<p id="rest">The other sentence works.</p>'
        '<p id="literal">API / Cold start delay!</p>'
        '<p id="reverse">用这个接口缩短冷启动时间。</p>')
    page = site.open_site(lab.ctx,site.SIBLING,path)
    settings = options(lab,page)
    edit(settings,'Cold start => 冷启动\nCold start delay => 冷启动延迟\nAPI => 接口')
    edit(settings,'接口 => API\n冷启动 => cold start','zh')
    before = len(lab.calls)
    # 同一批中译文可以改变语序。丢掉标记的行必须保留原文，不能丢失正常行或重复送译。
    lab.outputs = {
        'A ⟦1⟧ affects every ⟦2⟧ and ⟦3⟧.':'两个 ⟦3⟧ 和 ⟦2⟧ 都受 ⟦1⟧ 影响。',
        'A ⟦4⟧ can be slow.':'标记丢失的错误译文',
        'The other sentence works.':'另一句也能翻译。'
    }
    start(lab,page)
    paint(lab,page,'#multi','两个接口和接口都受冷启动延迟影响。')
    paint(lab,page,'#rest','另一句也能翻译。')
    paint(lab,page,'#literal','接口 / 冷启动延迟!')
    state = paths.run_info(lab,page)
    assert state['skipped']==1 and state['terms']==5 and not page.locator('#bad '+MARK).count()
    assert sorted(lab.flat(before))==sorted(lab.outputs)
    assert not any('Cold start' in text or 'API' in text for text in lab.flat(before))
    site.request_free(lab,page,before+1)
    masked = totals_at(lab,page,before)
    stop(lab,page)

    before = len(lab.calls)
    lab.outputs = {'用这个⟦1⟧缩短⟦2⟧时间。':'Reduce ⟦2⟧ time with this ⟦1⟧.'}
    start(lab,page,'google','zh')
    paint(lab,page,'#reverse','Reduce cold start time with this API.')
    assert lab.flat(before)==list(lab.outputs)
    assert paths.run_info(lab,page)['terms']==2
    reverse = totals_at(lab,page,before)
    stop(lab,page)
    lab.outputs = {}

    # 浏览器真选区和 Alt 悬停复用同一次译文，不能沿用已失效的规则。
    before = len(lab.calls)
    start(lab,page,scope='tools')
    item=page.locator('#bad')
    points=item.evaluate("""p=>{
        const r=new Range();r.selectNodeContents(p);const box=r.getBoundingClientRect();
        return [box.left+1,box.right-1,box.top+box.height/2];
    }""")
    page.mouse.move(points[0],points[2])
    page.mouse.down()
    page.mouse.move(points[1],points[2],steps=10)
    page.mouse.up()
    quick=page.locator('[data-ft-reader-tool]')
    quick.get_by_role('button',name='翻译选中文字').click()
    result='Microsoft: A 冷启动 can be slow.'
    lab.wait(page,lambda:quick.locator('output').text_content()==result,'inline selection result')
    page.keyboard.press('Escape')
    page.evaluate('getSelection().removeAllRanges()')
    item.hover()
    page.keyboard.down('Alt')
    lab.wait(page,lambda:quick.count() and quick.locator('output').text_content()==result,'cached sentence hover')
    page.keyboard.up('Alt')
    assert lab.flat(before)==['A ⟦1⟧ can be slow.'] and paths.run_info(lab,page)['hits']>=1
    quick_totals=totals_at(lab,page,before)
    stop(lab,page)

    # 413 的拆分重试必须仍按原文重新配对，不能把临时标记当原文写入缓存。
    before=len(lab.calls)
    lab.reject_batches=True
    start(lab,page)
    paint(lab,page,'#multi','Microsoft: A 冷启动延迟 affects every 接口 and 接口.')
    paint(lab,page,'#bad',result)
    paint(lab,page,'#rest','Microsoft: The other sentence works.')
    assert paths.run_info(lab,page)['terms']==6
    assert len(lab.calls)-before==5 and not any('Cold start' in text or 'API' in text for text in lab.flat(before))
    split=totals_at(lab,page,before)
    lab.reject_batches=False
    stop(lab,page)

    # 旧译文在途中变更固定译法，不得在旧授权内回填，也不能自动发起新请求。
    before=len(lab.calls)
    lab.hold=True
    start(lab,page)
    lab.wait(page,lambda:len(lab.calls)>before,'pending masked request')
    edit(settings,'Cold start => 新版冷启动')
    lab.hold=False
    site.request_free(lab,page,before+1)
    assert not page.locator(MARK).count() and paths.run_info(lab,page) is None
    storage=lab.worker.evaluate("async()=>JSON.stringify(await chrome.storage.session.get(null))")
    assert '⟦' not in storage and '冷启动' not in storage and 'can be slow' not in storage
    page.close()
    settings.close()
    return dict(masked=masked,missingKeptOriginal=1,reverse=reverse,selectionAndHover=quick_totals,
                rejectedSplit=split,latePaints=0)


def cache_and_failures(lab):
    units = [f'Index {i:03}' for i in range(CACHE_ROWS)]
    lab.docs[(site.SIBLING,'/cache')] = (
        '<div id="grid" style="display:grid;grid-template-columns:repeat(20,minmax(0,1fr))">'+
        ''.join(f'<p id="n{i}" style="margin:0;height:23px;font:11px/1.2 sans-serif">{text}</p>'
                for i,text in enumerate(units))+'</div>')
    page = site.open_site(lab.ctx,site.SIBLING,'/cache')
    start_at = len(lab.calls)
    start(lab,page)
    lab.wait(page,lambda:paths.run_info(lab,page)['paints']==CACHE_ROWS,'bulk cache fixture',ms=22000)
    fill = totals_at(lab,page,start_at)
    assert sorted(lab.flat(start_at))==sorted(units)
    old_grant = paths.run_info(lab,page)
    assert old_grant['cache']==CACHE_ROWS
    before = len(lab.calls)
    page.locator('#n0').evaluate("""p=>{
        const copy=document.createElement('p');copy.id='revisited';copy.textContent='Index 000';
        copy.style.cssText=p.style.cssText;p.replaceWith(copy);
    }""")
    paint(lab,page,'#revisited','Microsoft: Index 000')
    site.request_free(lab,page,before)
    assert paths.run_info(lab,page)['hits']>=1
    stop(lab,page)
    page.close()

    lab.docs[(site.SIBLING,'/bad')] = '<p id="bad">'+FAULT+'</p><p id="good">Good specimen</p>'
    page = site.open_site(lab.ctx,site.SIBLING,'/bad')
    lab.fault = True
    before = len(lab.calls)
    start(lab,page)
    paint(lab,page,'#good','Microsoft: Good specimen')
    lab.wait(page,lambda:paths.run_info(lab,page)['skipped']==1,'missing row kept as original')
    site.request_free(lab,page,before+1)
    assert not page.locator('#bad '+MARK).count()
    assert lab.flat(before).count(FAULT)==1
    malformed = totals_at(lab,page,before)
    stop(lab,page)
    page.close()
    lab.fault = False

    lab.docs[(site.SIBLING,'/busy')] = '<p id="temporary">Temporary failure specimen</p>'
    page = site.open_site(lab.ctx,site.SIBLING,'/busy')
    lab.http_error = True
    before = len(lab.calls)
    start(lab,page)
    lab.wait(page,lambda:paths.run_info(lab,page)['error']=='provider-temporary','upstream error stops automatic translation')
    site.request_free(lab,page,before+1)
    assert not page.locator(MARK).count()
    temporary = totals_at(lab,page,before)
    lab.http_error = False
    stop(lab,page)
    page.close()
    return dict(cacheFill=fill,retained=old_grant['cache'],revisitRequests=0,revisitUtf16=0,
                missingRow=malformed,temporaryFailure=temporary)


def account_boundary(lab):
    # 替换测试环境里的 FT 认证响应，不打开实际登录页面，不请求网关，不使用真实凭据。
    lab.worker.evaluate("""() => {
      const fetchOnline=globalThis.fetch;
      globalThis.fetch=(url,init)=>{
        if(url===ORIGIN+'/api/v1/auth/login'){
          const email=JSON.parse(init.body).email;
          return Promise.resolve(Response.json({accessToken:'local-fixture:'+email}));
        }
        if(url===ORIGIN+'/api/v1/auth/logout')return Promise.resolve(new Response(null,{status:204}));
        return fetchOnline(url,init);
      };
    }""")
    sample = 'Independent account specimen'
    lab.docs[(site.SIBLING,'/account')] = '<p id="line">'+sample+'</p>'
    page = site.open_site(lab.ctx,site.SIBLING,'/account')
    pos = len(lab.calls)
    start(lab,page)
    paint(lab,page,'#line','Microsoft: '+sample)
    for user,expected in [('first',1),('second',2)]:
        pop = site.popup(lab,page,'page')
        assert pop.eval("send('login',{email:"+json.dumps(user+"@example.invalid")+",password:'fixture'})")=={'ok':True}
        pop.close()
        assert paths.run_info(lab,page) is None and page.locator(MARK).count()==0
        site.request_free(lab,page,pos+expected)
        start(lab,page)
        paint(lab,page,'#line','Microsoft: '+sample)
        pop = site.popup(lab,page,'page')
        assert pop.eval("send('logout')")=={'ok':True}
        pop.close()
        assert paths.run_info(lab,page) is None and page.locator(MARK).count()==0
    assert lab.flat(pos)==[sample,sample,sample]
    page.close()
    return dict(**lab.totals(pos),automaticRequestsOnAccountChange=0,realLogins=0)


if __name__=='__main__':
    with public.session() as (ctx,worker,audit):
        lab = Lab(ctx,worker,audit)
        result = dict(chrome=ctx.browser.version,glossary=glossary(lab),sentences=sentence_cases(lab),cost=cache_and_failures(lab),
                      account=account_boundary(lab))
        assert audit.ft==audit.violation==lab.blocked==0
        result.update(total=lab.totals(),realProviderRequests=0,ftGatewayRequests=0)
        print(json.dumps(result,ensure_ascii=False),flush=True)
