"""Chrome MV3 regression for mounted TikTok cards and concurrent web grants."""
import importlib.util
import json
from pathlib import Path
import tempfile
import time
from urllib.parse import urlsplit
from playwright.sync_api import Error as PlaywrightError

spec = importlib.util.spec_from_file_location("direct", Path(__file__).with_name("test-direct.py"))
d = importlib.util.module_from_spec(spec)
spec.loader.exec_module(d)
FEED = "https://www.tiktok.com/foryou"
CDN = "https://v16m-webapp.tiktokcdn-us.com/demo/video/tos/"
READERS = ["https://reader.ft-lab.test/a", "https://reader.ft-lab.test/b"]
IDS = ["1234567890123456701", "1234567890123456702", "1234567890123456703", "1234567890123456704"]


def feed(native_rows=None, page_text=False):
    if native_rows is None:
        native_rows = [[(j*width,j*width+width-.2,f'Sample {100*(i+1)+j} cue.')
                        for j in range(24 if i==3 else 8)] if i!=2 else []
                       for i,width in enumerate([2,2,2,1])]
    info = ('<div class="video-info"><div data-page-text="author"><a href="/@creator">Creator label 601.</a></div>'
            '<p data-page-text="description">Video description 602.</p>'
            '<button type="button" data-page-text="follow">Follow creator 603.</button></div>')
    navigation = '<nav><a data-page-text="navigation" href="/explore">Explore feed 604.</a></nav>'
    cards = "".join(
        f'<section data-e2e="feed-video" data-card="{i}"><div id="xgwrapper-0-{identity}">'
        f'<video muted src="/{i}/local.webm"></video></div>{info if page_text and i==0 else ""}</section>'
        for i, identity in enumerate(IDS)
    )
    items = [
        dict(id=identity, video=dict(claInfo=dict(captionInfos=[
            dict(captionFormat="webvtt", languageCode="en", isOriginalCaption=i != 3, url=CDN + str(i))
        ] if i != 2 else [])))
        for i, identity in enumerate(IDS)
    ]
    items[3]["video"]["claInfo"]["originalLanguageCode"] = "en-US"
    items[3]["video"]["claInfo"]["captionInfos"].append(
        dict(captionFormat="webvtt", languageCode="fr", url=CDN + "9"))
    return f"""<!doctype html><meta charset=utf-8>
    <style>body{{margin:0}}section{{height:100vh;position:relative;width:660px;margin:auto}}
    video{{width:660px;height:380px;margin-top:18vh}}[data-e2e="video-closed-caption"]{{position:absolute;top:calc(18vh + 300px);left:15%;color:white}}
    nav{{position:fixed;top:25px;left:20px}}.video-info{{margin-left:30px}}</style>{navigation if page_text else ""}{cards}
    <script>
      const videos=[...document.querySelectorAll('video')], items={json.dumps(items)};
      const native={json.dumps(native_rows)};
      function inject(i){{
        const live={{memoizedProps:{{item:items[i]}}}}, stale={{memoizedProps:{{}}}};
        const root={{child:live,stateNode:{{}}}},previous={{child:stale,stateNode:root.stateNode}};
        root.stateNode.current=root;
        live.return=root;stale.return=previous;stale.alternate=live;live.alternate=stale;
        videos[i].parentElement.__reactFiber$fixture=stale;
      }}
      videos.forEach((_,i)=>inject(i));
      videos.forEach((video,i)=>{{
        const caption=document.createElement('div');caption.dataset.e2e='video-closed-caption';
        video.closest('section').append(caption);
        const sync=()=>{{
          const text=native[i].find(([start,end])=>video.currentTime>=start&&video.currentTime<end)?.[2]||'';
          if(caption.textContent!==text)caption.textContent=text;
        }};
        video.addEventListener('timeupdate',sync);video.addEventListener('seeked',sync);sync();
      }});
      window.preloadNative=(i=0)=>new Promise((resolve,reject)=>{{
        const request=window.fixtureXhr=new XMLHttpRequest();
        request.open('GET',items[i].video.claInfo.captionInfos[0].url);
        request.responseType='text';
        request.onload=()=>request.status===200?resolve():reject(Error('native load'));
        request.onerror=reject;
        request.send();
      }});
      window.go=i=>{{
        videos.forEach(v=>v.pause());
        const v=videos[i];v.closest('section').scrollIntoView();
        v.currentTime=0.3;return v.play();
      }};
    </script>"""


def run(ctx, sw):
    captions, parked, slow_reads, rejected = [], [], [], []
    translated_lines = []
    active = set()
    peak = 0

    def request(req):
        nonlocal peak
        if req.url.startswith("https://edge.microsoft.com/translate/"):
            active.add(req)
            peak = max(peak, len(active))

    ctx.on("request", request)
    for event in ("requestfinished", "requestfailed"):
        ctx.on(event, lambda req: active.discard(req))

    def route(r):
        url = r.request.url
        if url == FEED:
            return r.fulfill(content_type="text/html", body=feed(page_text=True))
        if url in READERS:
            start = 400 if url == READERS[0] else 500
            bad = '<p id="bad">Malformed paragraph has marker 499.</p>' if start == 400 else ""
            body = "".join(f'<p id="p{i}">The reader paragraph has marker {start+i} and a short sentence.</p>'
                           for i in range(15))
            return r.fulfill(content_type="text/html", body=bad + body)
        if url.startswith(CDN):
            i = int(url[-1])
            captions.append(i)
            if i == 1 and r.request.resource_type == "fetch":
                slow_reads.append(r)
                return  # Only the site's later XHR gets a response for this card.
            if i == 3 and captions.count(i) == 1:
                slow_reads.append(r)
                return
            width = 1 if i == 3 else 2
            text = "\n\n".join(f"00:{j*width:02d}.000 --> 00:{j*width+width-1:02d}.800\nSample {100*(i+1)+j} cue."
                               for j in range(24 if i == 3 else 8))
            return r.fulfill(content_type="text/vtt", body="WEBVTT\n\n" + text,
                             headers={"Access-Control-Allow-Origin": "*"})
        if urlsplit(url).hostname == "edge.microsoft.com":
            lines = r.request.post_data_json
            translated_lines.extend(lines)
            nums = [int(''.join(filter(str.isdigit, s))) for s in lines]
            if 499 in nums and len(nums) == 1:
                return r.fulfill(status=422, json={"error": "one invalid paragraph"})
            if all(s.startswith("Sample ") for s in lines):
                if nums == [407]:
                    rejected.append(nums)
                    return r.fulfill(status=422, json={"error": "one cue rejected"})
                if len(nums) > 2 and (401 in nums or 412 in nums):
                    rejected.append(nums)
                    return r.fulfill(status=413, json={"error": "batch rejected"})
            if nums in ([478], [578]):
                parked.append((r, nums[0]))
                # Hold the first tab's response until the second tab's content
                # script sends its own request. No foreground tab switching here.
                if len(parked) == 2:
                    for pending, number in parked:
                        pending.fulfill(json=[{"translations": [{"text": f"测试译文 {number}", "to": "zh-Hans"}]}])
                return
            time.sleep(.1)
            return r.fulfill(json=[{"translations": []}
                                  if n == 499 or (n == 407 and line.startswith("Sample "))
                                  else {"translations": [{"text": f"测试译文 {n}", "to": "zh-Hans"}]}
                                  for line, n in zip(lines, nums)])
        return d.fx.serve(r)

    ctx.route("**/*", route)
    page = ctx.new_page()
    faults = []
    page.on("pageerror", lambda e: faults.append(str(e)))
    page.goto(FEED)
    page.bring_to_front()
    page.wait_for_function("videos.every(v=>v.readyState>=2)")
    page.evaluate("preloadNative()")
    page.evaluate("delete window.fixtureXhr")
    cdp = ctx.new_cdp_session(page)
    cdp.send("HeapProfiler.collectGarbage")
    cdp.detach()
    page.evaluate("go(0)")
    pop = d.Popup(ctx, page, sw)
    assert pop.eval("videoKey") == "t/feed"
    started = time.monotonic()
    pop.enable_site()

    def visible(card, index):
        return page.evaluate("""([card,index])=>{
          const cue=document.querySelector('[data-card="'+card+'"] [data-ft-bilingual][data-show]');
          const root=cue?.shadowRoot,old=document.querySelectorAll('[data-ft-bilingual][data-show]').length;
          return old===1 && root?.querySelector('.src').textContent.includes(index) &&
             root?.querySelector('.out').textContent.includes(index);
        }""", [card, str(index)])

    d.tick(page, lambda: visible(0, 100), "first feed cue")
    first = round((time.monotonic() - started) * 1000)
    assert d.info(sw).get("trackVia") == "site" and captions.count(0) == 1, captions
    d.tick(page, lambda: 1 in captions, "nearby card should prefetch")
    pop.close()
    page.evaluate("preloadNative(1)")
    switched = time.monotonic()
    page.evaluate("""()=>{
      const next=document.querySelector('[data-card="1"]'),previous=document.querySelector('[data-card="0"]');
      window.outgoingFrames=0;
      function sample(){
        if(Math.abs(next.getBoundingClientRect().top)<8 && previous.querySelector('[data-ft-bilingual][data-show]'))
          window.outgoingFrames++;
        if(!next.querySelector('[data-ft-bilingual][data-show]'))requestAnimationFrame(sample);
      }
      requestAnimationFrame(sample);
    }""")
    page.evaluate("go(1)")
    d.tick(page, lambda: visible(1, 200), "second feed cue")
    assert page.evaluate("outgoingFrames") == 0
    assert d.info(sw).get("trackVia") == "site" and captions.count(1) == 2, captions
    assert time.monotonic() - switched < 3
    page.evaluate("videos[1].currentTime=6.2")
    d.tick(page, lambda: visible(1, 203), "seek aligned to second video")
    page.evaluate("go(2)")
    d.tick(page, lambda: d.info(sw).get("availability") == "absent", "explicit no-captions state")
    assert not page.locator("[data-ft-bilingual][data-show]").count()
    switched = time.monotonic()
    page.evaluate("go(3)")
    d.tick(page, lambda: d.info(sw).get("trackVia") == "cdn-hedge", "promoted neighbor wins the cold retry")
    assert time.monotonic() - switched < 3 and captions.count(3) == 2
    assert d.info(sw)["rows"] == 24 and 9 not in captions, captions
    d.tick(page, lambda: any(len(batch)>2 and 401 in batch for batch in rejected), "large subtitle batch explicitly rejected")
    page.evaluate("videos[3].currentTime=7.1")
    d.tick(page, lambda: [407] in rejected, "isolated unavailable translation row")
    page.evaluate("videos[3].currentTime=12.1")
    d.tick(page, lambda: visible(3, 412), "oversize provider batch isolated and recovered")
    page.evaluate("videos[3].currentTime=19.1")
    d.tick(page, lambda: visible(3, 419), "long run continues beyond the rejected rows")
    for route in slow_reads:
        try:
            route.abort()
        except PlaywrightError:
            pass  # The extension has already cancelled this read.
    page.evaluate("go(0)")
    d.tick(page, lambda: visible(0, 100), "return to original card after a no-captions clip")
    assert not faults, faults

    page.evaluate("videos[0].pause()")
    popup = d.Popup(ctx, page, sw)
    start = len(translated_lines)
    # 导航和播放器按钮属于整页范围。
    popup.scope("all")
    assert popup.press("#run")
    def page_translation(name, index):
        return page.locator(f'[data-page-text="{name}"]').evaluate("""(node,index)=>{
          const text=node.querySelector('[data-ft-translation]')?.shadowRoot.textContent||node.textContent;
          return text.includes('测试译文 '+index);
        }""", index)
    d.tick(page, lambda:all(page_translation(name,index) for index,name in enumerate(
        ['author','description','follow','navigation'],601)), 'TikTok card text, button and navigation translate together')
    assert visible(0, 100) and all(not line.startswith('Sample ') for line in translated_lines[start:])
    assert not page.locator('[data-e2e="video-closed-caption"] [data-ft-translation]').count()
    assert popup.press("#stop")
    d.tick(page, lambda:page.locator('[data-page-text="follow"]').inner_text()=='Follow creator 603.' and
           not page.locator('[data-ft-translation]').count(), 'restoring webpage labels leaves the video subtitle running')
    assert visible(0, 100)
    popup.close()

    readers = [ctx.new_page(), ctx.new_page()]
    for reader, url in zip(readers, READERS):
        reader.goto(url)
        reader.bring_to_front()
        popup = d.Popup(ctx, reader, sw)
        assert popup.press("#run")
        popup.close()
    for reader, start in zip(readers, [400, 500]):
        reader.wait_for_function("""start=>[...document.querySelectorAll('[id^=p]')].every(p=>
          p.querySelector('[data-ft-translation]')?.shadowRoot.textContent.endsWith(start+Number(p.id.slice(1))))""",
          arg=start)
    assert not readers[0].locator("#bad [data-ft-translation]").count()
    for reader, marker in zip(readers, [478, 578]):
        reader.evaluate("""marker=>{
          const p=document.createElement('p');p.id='new';
          p.textContent='A new sentence has marker '+marker+'.';document.body.prepend(p);
        }""", marker)
    for reader in readers:
        reader.wait_for_function("!!document.querySelector('#new [data-ft-translation]')")
    assert {number for _,number in parked} == {478,578}
    readers[0].bring_to_front()
    popup = d.Popup(ctx, readers[0], sw)
    assert popup.press("#stop")
    readers[0].wait_for_function("!document.querySelector('[data-ft-translation]')")
    assert readers[1].locator("[data-ft-translation]").count() == 16
    popup.close()
    assert peak >= 2, peak
    print(dict(firstFeedMs=first, captions=captions, concurrentRequests=peak, visibleParagraphs=[16, 16],
               successfulTabs=2, webFormatIsolation=True, videoPageInterface=True, seek=True, noTrack=True), flush=True)


if __name__ == "__main__":
    with d.sync_playwright() as pw, tempfile.TemporaryDirectory(prefix="ft-feed-") as td:
        ctx = pw.chromium.launch_persistent_context(td, channel="chrome", headless=True,
            viewport={"width": 1180, "height": 780}, ignore_default_args=["--disable-extensions"],
            args=["--mute-audio", "--enable-unsafe-extension-debugging", "--host-resolver-rules=MAP * ~NOTFOUND"])
        try:
            c = ctx.browser.new_browser_cdp_session()
            c.send("Extensions.loadUnpacked", {"path": d.EXT})
            c.detach()
            worker = ctx.service_workers[0] if ctx.service_workers else ctx.wait_for_event("serviceworker", timeout=14000)
            import account_fixture
            account_fixture.sign_in(ctx, worker)
            run(ctx, worker)
        finally:
            ctx.close()
