
"""TikTok platform-only startup, late companion, and explicit online handoff in Chrome MV3."""
import importlib.util
import json
from pathlib import Path
import sys
from time import monotonic

BASE = Path(__file__).resolve().parent


def module(name, script):
    spec = importlib.util.spec_from_file_location(name, BASE / script)
    result = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(result)
    return result


public = module('public', 'test-public.py')
feed = module('feed', 'test-feed.py')
controls = module('controls', 'test-controls.py')
d = public.d


def begin_pair(ctx, worker, page):
    ctl = controls.Controls(ctx, page)
    d.tick(page, lambda: ctl.visible('open'), 'FT playback entry', 6000)
    ctl.click('open')
    node = ctl.find('provider')
    assert node
    obj = ctl.cdp.send('DOM.resolveNode', {'backendNodeId': node['backendNodeId']})['object']['objectId']
    ctl.cdp.send('Runtime.callFunctionOn', {
        'objectId': obj,
        'functionDeclaration': "function(){this.value='pair';this.dispatchEvent(new Event('change',{bubbles:true}));}"
    })
    ctl.click('start')
    d.tick(page, lambda: d.info(worker).get('site'), 'platform-only grant', 4000)
    return ctl


def overlay(page):
    return page.evaluate("""() => {
      const layer=document.querySelector('[data-ft-bilingual][data-show]'),root=layer?.shadowRoot;
      return {card:layer?.closest('[data-card]')?.dataset.card ?? null,
        source:root?.querySelector('.src')?.textContent||'',target:root?.querySelector('.out')?.textContent||''};
    }""")


def add_target(page):
    page.evaluate("""url=>items[0].video.claInfo.captionInfos.push(
       {captionFormat:'webvtt',languageCode:'zh-Hans',url})""",feed.CDN+'late-target')


def video_grant(worker):
    return worker.evaluate("""async()=>{
      const [tab]=await chrome.tabs.query({active:true,currentWindow:true});
      const {run}=await videoState(tab.id);
      return {id:run.id,doc:run.doc,until:run.until,provider:run.provider,sent:run.sent};
    }""")


def run(extension=None):
    if extension:
        d.EXT = extension
    with public.session() as (ctx, worker, audit):
        cdn = []
        sent = []
        audit.engine = 'microsoft'

        def route(r):
            url = r.request.url
            if url == feed.FEED:
                native = [[(0,30,f'Public sample {i} is ready for reading.')] if i!=2 else [] for i in range(len(feed.IDS))]
                return r.fulfill(content_type='text/html', body=feed.feed(native))
            if url.endswith('/local.webm'):
                return feed.d.fx.serve(r)
            if url.startswith(feed.CDN):
                path = url[len(feed.CDN):]
                cdn.append(path)
                text = '平台补到的字幕' if path == 'late-target' else 'Public sample '+path+' is ready for reading.'
                vtt = 'WEBVTT\n\n00:00:00.000 --> 00:00:30.000\n'+text+'\n'
                return r.fulfill(content_type='text/vtt', body=vtt, headers={'Access-Control-Allow-Origin': '*'})
            if url.startswith('https://edge.microsoft.com/translate/') and r.request.service_worker:
                lines = r.request.post_data_json
                sent.extend(lines)
                return r.fulfill(json=[{'translations': [{'text': '在线补译结果', 'to': 'zh-Hans'}]} for _ in lines])
            return r.abort()

        ctx.route('**/*', route)
        page = ctx.pages[0]
        page.goto(feed.FEED)
        page.bring_to_front()
        page.evaluate("() => { go(0).catch(()=>{}); }")
        ctl = begin_pair(ctx, worker, page)

        if extension:
            d.tick(page, lambda: d.info(worker).get('error')=='no-pair', 'baseline rejects early single track', 3000)
            add_target(page)
            page.wait_for_timeout(1600)
            assert 'late-target' not in cdn and not overlay(page)['source'] and not sent
            print(json.dumps({'beforeStayedBlankAfterLateMetadata': True}),flush=True)
            return

        d.tick(page, lambda: overlay(page)['source'].startswith('Public sample 0'), 'primary displays before target', 3500)
        assert not overlay(page)['target'] and not sent
        started = monotonic()
        add_target(page)
        d.tick(page, lambda: overlay(page)['target']=='平台补到的字幕', 'late target joins on the same card', 3100)
        late_ms = round((monotonic()-started)*1000)
        assert d.info(worker)['pairState']=='ready' and d.info(worker)['targetRows']==1
        assert cdn.count('0')==1 and cdn.count('late-target')==1 and not sent

        page.evaluate("() => { go(1).catch(()=>{}); }")
        d.tick(page, lambda:overlay(page)['source'].startswith('Public sample 1'), 'neighbor primary survives missing peer', 4500)
        d.tick(page, lambda:d.info(worker).get('pairState')=='missing', 'bounded same-card retry ends', 3500)
        assert not overlay(page)['target'] and not sent
        before = video_grant(worker)
        native_reads = cdn.count('1')
        d.tick(page, lambda:ctl.visible('open'), 'current card toolbar reached', 3500)
        ctl.click('open')
        assert ctl.visible('supplement-microsoft')
        ctl.click('supplement-microsoft')
        d.tick(page, lambda:overlay(page)['target']=='在线补译结果', 'explicit online supplement appears', 5500)
        after = video_grant(worker)
        assert all(before[name]==after[name] for name in ['id','doc','until'])
        assert after['provider']=='microsoft' and before['sent']==0 and after['sent']==sum(map(len,sent))
        assert sent==['Public sample 1 is ready for reading.'] and cdn.count('1')==native_reads
        assert audit.ft==0 and audit.violation==0 and all(r['http']==200 for r in audit.calls)
        print(json.dumps(dict(lateTargetMs=late_ms,sourceFirst=True,platformOnlySent=0,
            onlineRequests=len(audit.calls),retainedGrant=True,retainedPrimary=True,ftRequests=audit.ft)),flush=True)


if __name__=='__main__':
    run(sys.argv[1] if len(sys.argv)>1 else None)
