"""普通网页翻译的 Chrome MV3 回归与可选版本基准。默认不访问在线翻译服务。"""
import argparse
import importlib.util
import json
import math
import re
import statistics
import time
from collections import Counter
from pathlib import Path
from urllib.parse import urlsplit

BASE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location('public', BASE / 'test-public.py')
public = importlib.util.module_from_spec(spec)
spec.loader.exec_module(public)
d = public.d
LOCAL = 'https://reader.ft-lab.test'
PUBLIC = 'https://www.iana.org/help/example-domains'
MARK = '[data-ft-translation]'


def paragraph(number, more='', attrs=''):
    return f'<p id="p{number}" {attrs}>Sample {number} describes a public garden{more}.</p>'


def sheet(content):
    return ('<!doctype html><html lang="en"><meta charset="utf-8">'
            '<style>body{margin:8px;font:16px/1.35 system-ui} p{margin:3px 0}'
            '.spacer{height:3850px}.filler{height:24px;overflow:hidden}</style><body>'
            + content + '</body></html>')


class Mock:
    def __init__(self, ctx):
        self.docs = {}
        self.queue = []
        self.batches = []
        self.peak = 0
        self.page_peaks = Counter()
        self.failures = Counter()
        self.blocked = 0
        self.fault = False
        self.release = True
        self.long_replies = False
        ctx.route('**/*', self.route)

    def route(self, route):
        r = route.request
        host = urlsplit(r.url).hostname
        if r.url in self.docs:
            return route.fulfill(content_type='text/html;charset=UTF-8', body=self.docs[r.url])
        if host == 'edge.microsoft.com' and r.service_worker and r.method == 'POST':
            assert not any(r.headers.get(name) for name in ('cookie', 'authorization', 'referer'))
            values = r.post_data_json
            assert not any('privateMarker' in value for value in values), 'excluded content sent'
            self.batches.append(values)
            self.queue.append((route, values, time.monotonic() + .100))
            self.peak = max(self.peak, len(self.queue))
            for label, count in Counter(re.findall(r'tab (\d)', rows[0])[0]
                                        for _, rows, _ in self.queue if ' tab ' in rows[0]).items():
                self.page_peaks[label] = max(self.page_peaks[label], count)
            return
        if r.service_worker and host in ('127.0.0.1', 'localhost'):
            self.blocked += 1
        return route.abort()

    def flush(self):
        if not self.release:
            return
        while self.queue and self.queue[0][2] <= time.monotonic():
            route, values, _ = self.queue.pop(0)
            ids = [re.search(r'\b\d+\b', value).group() if re.search(r'\b\d+\b', value) else '0'
                   for value in values]
            if self.fault and '410' in ids and self.failures['withMissingItem']:
                self.failures['missingRetried'] += 1
            if self.fault and '407' in ids:
                status = 413 if len(ids) > 1 else 422
                self.failures[str(status)] += 1
                route.fulfill(status=status, json={})
            elif self.fault and '410' in ids and len(ids) > 1:
                self.failures['withMissingItem'] += 1
                route.fulfill(json=[{'translations': []} if i == '410' else translated(i) for i in ids])
            else:
                answers = [translated(i) for i in ids]
                if self.long_replies:
                    for answer in answers:
                        answer['translations'][0]['text'] += '译' * 3800
                route.fulfill(json=answers)

    def wait(self, page, condition, label, timeout=5500):
        deadline = time.monotonic() + timeout / 1000
        while time.monotonic() < deadline:
            self.flush()
            if condition():
                return
            page.wait_for_timeout(16)
        raise AssertionError(label)

    def summary(self, start=0):
        lines = [item for batch in self.batches[start:] for item in batch]
        return dict(requests=len(self.batches)-start, lines=len(lines),
                    chars=sum(len(item.encode('utf-16-le')) // 2 for item in lines),
                    repeated=len(lines)-len(set(lines)), ftRequests=self.blocked)


def translated(number):
    return {'translations': [{'text': '译文编号 ' + number, 'to': 'zh-Hans'}]}


def target(page, number):
    return page.locator(f'#p{number} > {MARK}')


def mapping(page, prefix='main'):
    return page.evaluate("""prefix => [...document.querySelectorAll(prefix+' [data-ft-translation]')]
        .map(n=>[n.parentElement.id,n.shadowRoot.textContent])""", prefix)


def popup_start(ctx, page, worker, scope='main'):
    page.bring_to_front()
    pop = public.popup(ctx, page, worker)
    if scope != 'tools' and pop.eval('settings.scope') != scope:
        pop.scope(scope)
    t0 = time.monotonic()
    assert pop.press('#lookup' if scope=='tools' else '#run')
    return pop, t0


def grant(worker, page):
    return worker.evaluate("""async (href)=> {
       const tabs=await chrome.tabs.query({});
       const tab=tabs.find(t=>t.url===href);
       if(!tab)return null;
       const key='ftPage.'+tab.id;
       return (await chrome.storage.session.get(key))[key] ?? null;
    }""", page.url)


def count_request_ms(start):
    return round(1000 * (time.monotonic() - start))


def bench(ctx, worker, mock, version, samples):
    body = '<main>' + ''.join(paragraph(i) for i in range(101, 109))
    body += paragraph(101, attrs='data-copy=true').replace('id="p101"', 'id="copy"')
    body += '<div style="position:absolute;top:885px;left:8px;width:750px">' + paragraph(118) + '</div>'
    body += '<div class="spacer"></div>' + paragraph(119) + '</main>'
    results = []
    for index in range(samples):
        url = f'{LOCAL}/benchmark/{index}'
        mock.docs[url] = sheet(body)
        page = ctx.new_page()
        page.goto(url)
        before = page.locator('body').inner_html()
        n = len(mock.batches)
        pop, started = popup_start(ctx, page, worker)
        mock.wait(page, lambda: bool(target(page, 101).count()), 'first paragraph')
        first = count_request_ms(started)
        mock.wait(page, lambda: page.locator('#copy > '+MARK).count()==1 and target(page, 118).count()==1,
                  'identical text and prefetch')
        assert not target(page, 119).count()
        started = time.monotonic()
        page.locator('#p119').scroll_into_view_if_needed()
        mock.wait(page, lambda: bool(target(page, 119).count()), 'scroll translation')
        scroll = count_request_ms(started)
        found = mapping(page)
        mismatch = sum(text != '译文编号 ' + ('101' if el == 'copy' else el[1:]) for el, text in found)
        assert len(found)==11 and mismatch==0, (len(found), mismatch)
        stats = d.info(worker)
        counts = mock.summary(n)
        assert counts['repeated']==0 and counts['chars']==grant(worker, page)['sent']
        assert public.stop(ctx, page, worker, pop)
        assert page.locator('body').inner_html()==before
        results.append(dict(firstMs=first,scrollMs=scroll,prefetched=1,cacheHits=stats['hits'],
                            mismatch=mismatch,failed=11-len(found),**counts))
        page.close()
    return dict(version=version,cold=distribution(r['firstMs'] for r in results),
                scroll=distribution(r['scrollMs'] for r in results),runs=results)


def distribution(values):
    ordered = sorted(values)
    return dict(n=len(ordered),p50=statistics.median(ordered),p95=ordered[math.ceil(.95*len(ordered))-1])


def regress_scope(ctx, worker, mock):
    url = LOCAL+'/scopes'
    body = '<nav>'+paragraph(201)+'</nav><main><article><header>'+paragraph(202)+'</header>'
    body += paragraph(203,' near the <em>river</em>')+paragraph(204,attrs='translate=no')
    body += '<aside>'+paragraph(205)+'</aside><div>'+paragraph(206,' privateMarker',attrs='contenteditable')+'</div>'
    body += ''.join('<p class=filler>The archive keeps the sample notes.</p>' for _ in range(3550))
    body += paragraph(207)+'</article></main><footer>'+paragraph(208)+'</footer>'
    mock.docs[url] = sheet(body)
    page = ctx.new_page()
    page.goto(url)
    original = page.locator('body').inner_html()
    pop, _ = popup_start(ctx, page, worker)
    mock.wait(page,lambda:target(page,203).count() and target(page,202).count(),'semantic content')
    assert not any(target(page,i).count() for i in (201,204,205,206,207))
    n = len(mock.batches)
    assert pop.set('#pageDisplay','target')=='target'
    mock.wait(page,lambda:page.eval_on_selector('#p203','el=>getComputedStyle(el).fontSize')=='0px','target display')
    assert not page.locator('#p203 > em').is_visible()
    assert target(page,203).is_visible()
    assert pop.set('#pageDisplay','source')=='source'
    mock.wait(page,lambda:page.locator('#p203 > em').is_visible() and not target(page,203).is_visible(),'source display')
    assert pop.set('#pageDisplay','dual')=='dual'
    mock.wait(page,lambda:target(page,203).is_visible(),'warm dual')
    assert n==len(mock.batches)
    page.evaluate("history.pushState({}, '', '#p203')")
    page.wait_for_timeout(900)
    assert grant(worker,page) and target(page,203).is_visible()
    page.locator('#p207').scroll_into_view_if_needed()
    mock.wait(page,lambda:target(page,207).count()==1,'3,551st+ paragraph')
    assert not target(page,208).count()
    assert public.stop(ctx,page,worker,pop)
    assert page.locator('body').inner_html()==original
    page.evaluate('scrollTo(0,0)')
    pop, _ = popup_start(ctx,page,worker,'all')
    mock.wait(page,lambda:all(target(page,i).count() for i in (201,202,203,205)),'all-page navigation and aside')
    assert not target(page,204).count() and not target(page,206).count()
    page.locator('#p208').scroll_into_view_if_needed()
    mock.wait(page,lambda:target(page,208).count()==1,'all-page footer')
    assert public.stop(ctx,page,worker,pop)
    page.close()
    return dict(main=True,all=True,target=True,original=True,warmRequests=0,longRows=3550,anchor=True)


def regress_mutations(ctx, worker, mock):
    url = LOCAL+'/dynamic'
    mock.docs[url] = sheet('<main>'+paragraph(401)+'</main>')
    page = ctx.new_page()
    page.goto(url)
    mock.release = False
    n = len(mock.batches)
    pop,_ = popup_start(ctx,page,worker)
    mock.wait(page,lambda:len(mock.batches)==n+1,'old text in flight')
    page.eval_on_selector('#p401',"""p=>{p.firstChild.data=p.firstChild.data.replace('401','402');p.id='p402';}""")
    mock.wait(page,lambda:len(mock.batches)==n+2,'new text in flight')
    mock.release = True
    mock.wait(page,lambda:target(page,402).count()==1,'updated same-size row')
    assert mapping(page)==[['p402','译文编号 402']]
    page.eval_on_selector('#p402',"""p=>p.replaceChildren(Object.assign(document.createElement('p'),
        {id:'p403',textContent:'Sample 403 describes a second public garden.'}))""")
    mock.wait(page,lambda:target(page,403).count()==1,'parent now contains a new block')
    assert target(page,402).count()==0
    page.eval_on_selector('#p402',"""p=>{p.textContent='Sample 402 describes a public garden.'}""")
    mock.wait(page,lambda:target(page,402).count()==1,'former leaf observed again')
    assert sum('402' in v for rows in mock.batches[n:] for v in rows)==1
    mock.fault = True
    page.locator('main').evaluate("(el,html)=>el.insertAdjacentHTML('beforeend',html)",
        ''.join(paragraph(i) for i in range(405,413)))
    mock.wait(page,lambda:all(target(page,i).count() for i in range(405,413) if i not in (407,410)),'isolated partial and format failure')
    mock.wait(page,lambda:d.info(worker)['skipped']==2,'rejections and missing row kept as source')
    assert not target(page,407).count() and not target(page,410).count()
    assert not mock.failures['missingRetried'], mock.failures
    assert mock.failures['413'] and mock.failures['422'] and mock.failures['withMissingItem'], mock.failures
    for el, text in mapping(page):
        assert text=='译文编号 '+el[1:], (el,text)
    mock.fault = False
    mock.release = False
    page.locator('main').evaluate("(el,html)=>el.insertAdjacentHTML('beforeend',html)",paragraph(414))
    mock.wait(page,lambda:any('414' in v for rows in mock.batches[n:] for v in rows),'route-change request in flight')
    page.evaluate("history.pushState({}, '', '/next-route'); document.querySelector('main').innerHTML='<p id=new>New route text.</p>';")
    d.tick(page,lambda:not d.status(worker)['running'],'revoke on SPA route')
    assert not page.locator(MARK).count()
    for route,_,_ in mock.queue:
        try:
            route.abort()
        except Exception as error:
            if 'Invalid' not in str(error) and 'closed' not in str(error):
                raise
    mock.queue.clear()
    mock.release = True
    pop.close()
    page.close()
    return dict(stalePaints=0,cacheHits=1,localFailures=2,httpAndMissingItem=dict(mock.failures),routeRevoked=True)


def regress_long_page(ctx, worker, mock):
    url = LOCAL+'/long-article'
    numbers = range(501, 531)
    details = ' and the volunteers care for the flowers in the public garden' * 15
    mock.docs[url] = sheet('<main>'+''.join(paragraph(i, details) for i in numbers)+'</main>')
    page = ctx.new_page()
    page.goto(url)
    start = len(mock.batches)
    popup, _ = popup_start(ctx, page, worker)
    popup.close()
    mock.wait(page, lambda: target(page, numbers[0]).count() == 1, 'long article begins')
    with d.after_half_hour(worker):
        for number in numbers:
            page.locator(f'#p{number}').scroll_into_view_if_needed()
            mock.wait(page, lambda: target(page, number).count() == 1, f'long article paragraph {number}')
    summary = mock.summary(start)
    assert summary['chars'] > 24_000 and summary['lines'] == len(numbers)
    assert summary['repeated'] == summary['ftRequests'] == 0
    start = len(mock.batches)
    passage = ' '.join(f'Sample {i} records the growth of plants in the public garden.' for i in range(600,1100))
    page.locator('main').evaluate("(el, text) => el.append(Object.assign(document.createElement('p'), {id:'transcript', textContent:text}))",passage)
    page.locator('#transcript').scroll_into_view_if_needed()
    mock.wait(page, lambda: page.locator('#transcript > '+MARK).count()==1, 'single long paragraph',10000)
    single = mock.summary(start)
    assert single['chars']>24_000 and single['repeated']==single['ftRequests']==0,single
    page.close()
    return {**summary,'singleParagraphChars':single['chars']}


def regress_cache(ctx, worker, mock):
    url=LOCAL+'/long-cache'
    passage=' '.join(f'Sample {i} records the growth of plants in the public garden.' for i in range(1200,2600))
    earlier=' '.join(f'Sample {i} records the previous garden inspection.' for i in range(601,800))
    mock.docs[url]=sheet('<main><div style="height:725px"></div>'
        f'<p id="earlier" style="height:40px;white-space:nowrap">{earlier}</p>'
        '<div style="height:130px"></div><p id="manuscript">'+passage+'</p></main>')
    page=ctx.new_page()
    page.goto(url)
    start=len(mock.batches)
    mock.long_replies=True
    pop,_=popup_start(ctx,page,worker)
    pop.close()
    mock.wait(page,lambda:d.info(worker).get('assemblyParts',0)>0,'first paragraph assembly has active results')
    assert not page.locator('#earlier > '+MARK).count()
    page.locator('#earlier').evaluate('p=>scrollTo(0,scrollY+p.getBoundingClientRect().bottom+20)')
    assert page.locator('#earlier').evaluate('p=>p.getBoundingClientRect().bottom')<0
    mock.wait(page,lambda:page.locator('#manuscript > '+MARK).count()==1,'assembled paragraph exceeds reusable cache',20000)
    active_lines=[line for batch in mock.batches[start:] for line in batch if 'growth of plants' in line]
    page.evaluate('scrollBy(0,2400)')
    mock.wait(page,lambda:d.info(worker).get('assemblyParts')==0,'released paragraph assembly')
    stats=d.info(worker)
    assert len(set(active_lines))==len(active_lines) and len(active_lines)*3800>262144,len(active_lines)
    assert stats['cacheUnits']<=262144 and stats['assemblyParts']==0,stats
    mock.wait(page,lambda:not mock.queue and not d.info(worker).get('busy'),'finish isolated provider routes')
    page.close()
    mock.long_replies=False
    return dict(chars=sum(map(len,active_lines)),lines=len(active_lines),repeated=0,
                retainedCacheUnits=stats['cacheUnits'],handoffToVisibleParagraph=True)


def regress_tools(ctx, worker, mock):
    url=LOCAL+'/quick'
    mock.docs[url]=sheet('<main>'+paragraph(501)+paragraph(502)+
        '<div contenteditable=true>'+paragraph(503,' privateMarker')+'</div>'+paragraph(504,' and meets the volunteers'*80)+'</main>')
    page=ctx.new_page()
    page.goto(url)
    n=len(mock.batches)
    pop,_=popup_start(ctx,page,worker,'tools')
    d.tick(page,lambda:d.info(worker).get('scope')=='tools','tools grant')
    pop.close()
    p=page.locator('#p501')
    p.hover()
    page.wait_for_timeout(480)
    assert len(mock.batches)==n and not page.locator(MARK).count()
    points=p.evaluate("""p=>{const r=new Range();r.selectNodeContents(p);const box=r.getBoundingClientRect();
        return [box.left+1,box.right-1,box.top+box.height/2];}""")
    page.mouse.move(points[0],points[2])
    page.mouse.down()
    page.mouse.move(points[1],points[2],steps=12)
    page.mouse.up()
    quick=page.locator('[data-ft-reader-tool]')
    run=quick.get_by_role('button',name='翻译选中文字')
    run.wait_for()
    assert len(mock.batches)==n
    run.evaluate('button=>button.click()')
    assert len(mock.batches)==n
    run.click()
    mock.wait(page,lambda:quick.locator('output').text_content()=='译文编号 501','trusted selection')
    page.keyboard.press('Escape')
    assert not quick.count()
    page.evaluate('getSelection().removeAllRanges()')
    page.locator('#p502').hover()
    page.keyboard.down('Alt')
    page.wait_for_timeout(110)
    page.keyboard.up('Alt')
    page.wait_for_timeout(480)
    assert len(mock.batches)==n+1,'released hover key should not send'
    page.keyboard.down('Alt')
    mock.wait(page,lambda:quick.count()==1 and quick.locator('output').text_content()=='译文编号 502','modifier hover')
    page.keyboard.up('Alt')
    page.keyboard.press('Escape')
    page.keyboard.down('Alt')
    mock.wait(page,lambda:quick.count()==1 and quick.locator('output').text_content()=='译文编号 502','cached hover')
    page.keyboard.up('Alt')
    assert len(mock.batches)==n+2 and not page.locator(MARK).count()
    page.locator('#p503').hover()
    page.keyboard.down('Alt')
    page.wait_for_timeout(570)
    page.keyboard.up('Alt')
    assert len(mock.batches)==n+2 and not quick.count()
    points=page.locator('#p504').evaluate("""p=>{
        const range=new Range();range.setStart(p.firstChild,0);range.setEnd(p.firstChild,10);
        const box=range.getBoundingClientRect();return [box.left,box.right,box.top+box.height/2];
    }""")
    page.mouse.move(points[0],points[2]);page.mouse.down()
    page.mouse.move(points[1],points[2],steps=10);page.mouse.up()
    assert page.evaluate('getSelection().toString()')=='Sample 504'
    run.click()
    mock.wait(page,lambda:quick.locator('output').text_content()=='译文编号 504','short selection in a long paragraph')
    assert mock.batches[-1]==['Sample 504']
    page.keyboard.press('Escape')
    pop=public.popup(ctx,page,worker)
    assert public.stop(ctx,page,worker,pop)
    assert not quick.count()
    keys=worker.evaluate("chrome.commands.getAll()")
    assert any(c['name']=='_execute_action' and c.get('shortcut')=='Alt+Shift+F' for c in keys), keys
    page.close()
    return dict(beforeClick=0,syntheticClick=0,releasedAlt=0,editorRequests=0,selection=2,hover=1,
                cachedHoverRequests=0,shortcutRegistered=True,**mock.summary(n))


def regress_tabs(ctx, worker, mock):
    pages=[]
    start=len(mock.batches)
    mock.peak=0
    mock.release=False
    for i in range(3):
        url=f'{LOCAL}/tabs/{i}'
        mock.docs[url]=sheet('<style>main p{font-size:13px;line-height:1.2}</style><main></main>')
        page=ctx.new_page()
        page.goto(url)
        pop,_=popup_start(ctx,page,worker)
        pop.close()
        pages.append(page)
    for i,page in enumerate(pages):
        page.locator('main').evaluate('(el,html)=>el.innerHTML=html',
            ''.join(paragraph(600+i*20+j,f' in tab {i}') for j in range(20)))
    mock.wait(pages[-1],lambda:len(mock.queue)==4,'four page slots')
    mock.release=True
    for page in pages:
        mock.wait(page,lambda:page.locator(MARK).count()==20,'all unique rows across tabs')
    assert mock.peak==4 and max(mock.page_peaks.values())==2
    for page in pages:
        page.locator('main').evaluate("""el=>{const p=document.createElement('p');p.id='repeat';
            p.textContent=el.querySelector('p').firstChild.data;el.prepend(p);}""")
        mock.wait(page,lambda:page.locator('#repeat > '+MARK).count()==1,'cache in the same tab')
    assert mock.summary(start)['repeated']==0 and mock.summary(start)['lines']==60
    metered=sum(grant(worker,page)['sent'] for page in pages)
    assert metered==mock.summary(start)['chars']
    for page in pages:
        page.close()
    d.tick(ctx.pages[0],lambda:not d.status(worker)['running'],'all tab grants released')
    return dict(peak=mock.peak,perTab=dict(mock.page_peaks),cacheHits=3,metered=metered,**mock.summary(start))


def online(ctx, worker, audit, version, samples, scope='all'):
    audit.engine='microsoft'
    results=[]
    for _ in range(samples):
        page=ctx.new_page()
        response=page.goto(PUBLIC,wait_until='domcontentloaded',timeout=20000)
        assert page.url==PUBLIC and response.status==200 and page.locator('h1').first.inner_text()=='Example Domains'
        before=page.locator('body').inner_html()
        n=len(audit.calls)
        pop,started=popup_start(ctx,page,worker,scope)
        page.wait_for_function("""()=>document.querySelector('h1 > [data-ft-translation]')?.shadowRoot.textContent
            .match(/[\\u4e00-\\u9fff]/)""",timeout=13000)
        first=count_request_ms(started)
        d.tick(page,lambda:d.info(worker).get('paints',0)>=3 and not d.info(worker).get('busy'),'online page rendering')
        stats=d.info(worker)
        calls=audit.calls[n:]
        budget=grant(worker,page)['sent']
        assert calls and all(c['http']==200 and not c['sensitiveHeaderValue'] for c in calls),calls
        assert not (audit.ft or audit.violation) and budget==sum(c['chars'] for c in calls)
        assert public.stop(ctx,page,worker,pop)
        assert page.locator('body').inner_html()==before
        results.append(dict(firstMs=first,requests=len(calls),chars=budget,lines=sum(c['lines'] for c in calls),
                            providerMs=[c['ms'] for c in calls],painted=stats['paints'],cacheHits=stats['hits'],
                            skipped=stats['skipped'],ftRequests=audit.ft))
        page.close()
    return dict(version=version,scope=scope,cold=distribution(r['firstMs'] for r in results),runs=results)


def main():
    parser=argparse.ArgumentParser()
    parser.add_argument('--baseline',type=Path)
    parser.add_argument('--samples',type=int,default=6)
    parser.add_argument('--online',action='store_true',help='use Microsoft for the public IANA example page')
    parser.add_argument('--only',choices=['scope','mutations','long','cache','tools','tabs','bench','online-main'])
    opts=parser.parse_args()
    assert 1<=opts.samples<=12
    if opts.online:
        assert opts.samples<=3 and opts.only in ('bench','online-main')
    versions=[('before',str(opts.baseline.resolve()))] if opts.baseline else []
    versions.append(('current',d.EXT))
    for version,extension in versions:
        public.d.EXT=extension
        with public.session() as (ctx,worker,audit):
            if opts.online:
                result=online(ctx,worker,audit,version,opts.samples,'main' if opts.only=='online-main' else 'all')
                print(json.dumps({'public':result}),flush=True)
                continue
            mock=Mock(ctx)
            checks={
                'scope':regress_scope,'mutations':regress_mutations,'long':regress_long_page,
                 'cache':regress_cache,'tools':regress_tools,'tabs':regress_tabs
            }
            if version=='current':
                for key, check in checks.items():
                    if opts.only in (None,key):
                        print(json.dumps({key:check(ctx,worker,mock)}),flush=True)
            if opts.only in (None,'bench'):
                print(json.dumps({'controlled':bench(ctx,worker,mock,version,opts.samples)}),flush=True)


if __name__ == '__main__':
    main()
