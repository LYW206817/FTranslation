"""Chrome action/player regression for independent video grants and mixed request scheduling."""
import importlib.util
import json
import sys
from pathlib import Path
from urllib.parse import urlsplit
BASE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location('public', BASE / 'test-public.py')
public = importlib.util.module_from_spec(spec)
spec.loader.exec_module(public)
d = public.d
spec = importlib.util.spec_from_file_location('controls', BASE / 'test-controls.py')
controls = importlib.util.module_from_spec(spec)
spec.loader.exec_module(controls)

WEB = 'https://reader.ft-lab.test/mixed/'
MARK = '[data-ft-translation]'


class Mixed(d.Audit):
    def __init__(self, ctx):
        self.hold = False
        self.queued = []
        super().__init__(ctx, False)
        self.engine = 'microsoft'

    def route(self, route):
        r = route.request
        if r.url.startswith(WEB) and r.is_navigation_request():
            return route.fulfill(content_type='text/html',
                body='<html><style>p{margin:2px}textarea{display:block}</style><main></main>'
                     '<textarea id="draft">Public notice 80 is ready for review.</textarea></html>')
        if r.url in (d.fx.Y,d.fx.B):
            body=d.scene(r.url==d.fx.B)
            if r.url==d.fx.B:body=body.replace('(101+i)','(201+i)')
            return route.fulfill(content_type='text/html',body=body)
        if r.url==d.BFILE:
            rows=d.vdata()
            for i,row in enumerate(rows):row['content']=f'Room {201+i} is ready for the next meeting.'
            return route.fulfill(json={'body':rows},headers={'Access-Control-Allow-Origin':'*'})
        if self.hold and urlsplit(r.url).hostname == d.HOSTS[self.engine] and r.service_worker:
            self.queued.append(route)
            return
        return super().route(route)

    def deliver(self):
        self.hold = False
        for route in self.queued:
            super().route(route)


def status(worker, page, kind='video'):
    return worker.evaluate("""async ({url,kind})=>{
      const tab=(await chrome.tabs.query({})).find(t=>t.url===url);
      const saved=await chrome.storage.session.get(null);
      const run=kind==='video'?(saved['ftVideo.'+tab?.id]||saved.run):saved['ftPage.'+tab?.id];
      if(run?.tab!==tab?.id||!run?.doc)return null;
      try{
        const info=await chrome.tabs.sendMessage(tab.id,{op:kind==='video'?'stats':'page-stats'},{documentId:run.doc});
        return {id:run.id,doc:run.doc,tab:run.tab,sent:run.sent,until:run.until,info};
      }catch{return null;}
    }""", dict(url=page.url,kind=kind))


def video(ctx, sw, url, platform):
    page=ctx.new_page()
    page.goto(url,wait_until='domcontentloaded')
    page.bring_to_front()
    sw.evaluate("async url=>{const t=(await chrome.tabs.query({})).find(t=>t.url===url);await chrome.tabs.update(t.id,{active:true});}",url)
    controls.decorate(page,platform)
    page.evaluate("() => { v.play().catch(()=>{}); }")
    page.wait_for_function("v.readyState>=2",timeout=6000)
    ctl=controls.Controls(ctx,page)
    ctl.click('open')
    if platform=='y':ctl.click('always')
    ctl.click('start')
    page.evaluate("() => { track(); v.play().catch(()=>{}); }")
    return page,ctl


def enable(ctx, sw, page, mode='page'):
    page.bring_to_front()
    popup=public.popup(ctx,page,sw)
    popup.service(mode,'microsoft')
    assert popup.press('#inputMode[aria-checked=false]' if mode=='input' else '#run')
    popup.close()


def painted(page, n):
    return page.locator(MARK).count()>=n


def fill(page, start, count):
    page.locator('main').evaluate("(e, rows)=>e.innerHTML=rows.map(i=>'<p>Public exhibit '+i+' is ready today.</p>').join('')",
                                 list(range(start,start+count)))


def run():
    if len(sys.argv)>1:
        d.EXT=sys.argv[1]
    with public.session() as (ctx, worker, _):
        audit=Mixed(ctx)
        print('starting first video',flush=True)
        video1,ctl1=video(ctx,worker,d.fx.Y,'y')
        d.tick(video1,lambda:(status(worker,video1) or {}).get('info',{}).get('requests',0)>0,'first video response',5000)
        first=status(worker,video1)
        print('first video translated',flush=True)
        video2,ctl2=video(ctx,worker,d.fx.B,'b')
        try:
            d.tick(video2,lambda:(status(worker,video2) or {}).get('info',{}).get('requests',0)>0,
                   'second player did not translate while the first was authorized',6500)
        except AssertionError:
            print(json.dumps(dict(second=status(worker,video2),
              player=video2.evaluate("(()=>{return [document.visibilityState,v.error?.code,v.readyState,v.paused,v.currentTime]})()"),
              requests=len(audit.calls))),flush=True)
            raise
        second=status(worker,video2)
        print('two video grants translated',flush=True)
        assert status(worker,video1)['id']==first['id']!=second['id']
        assert first['sent']>0 and second['sent']>0
        d.tick(video2,lambda:d.view(video2)['source']>=201 and d.view(video2)['translated'],
               'second video renders the second track',4500)
        web1=ctx.new_page()
        web1.goto(WEB+'1')
        fill(web1,100,8)
        enable(ctx,worker,web1)
        d.tick(web1,lambda:painted(web1,8),'web translation with two live video grants',5000)
        assert status(worker,video1)['id']==first['id'] and status(worker,video2)['id']==second['id']

        # A same-document route change gets a fresh video ID. The checked old ID cannot send.
        video1.bring_to_front()
        video1.evaluate("url=>{history.pushState({},'',url);window.dispatchEvent(new Event('yt-navigate-finish'));}",d.Y2)
        def fresh_video():
            current=status(worker,video1)
            return current and current['id']!=first['id']
        d.tick(video1,fresh_video,'same tab renewed its video session after routing',5000)
        renewed=status(worker,video1)
        late=worker.evaluate("""async ({tab,doc,id})=>{
          const [r]=await chrome.scripting.executeScript({target:{tabId:tab,documentIds:[doc]},
            args:[id],func:id=>chrome.runtime.sendMessage({op:'translate',id,seq:99,lines:['Public cue is ready.']})});
          return r.result;
        }""",dict(tab=renewed['tab'],doc=renewed['doc'],id=first['id']))
        assert late=={'ok':False,'error':'off'}
        assert status(worker,video2)['id']==second['id']

        # Pause and same-tab stop leave the other video's grant and the already painted page usable.
        video1.evaluate("v.pause()")
        d.tick(video1,lambda:status(worker,video1)['info']['paused'],'first paused',3000)
        assert status(worker,video2)['id']==second['id']
        if not ctl1.visible('stop'):ctl1.click('open')
        ctl1.click('stop')
        d.tick(video1,lambda:status(worker,video1) is None,'first stopped',3000)
        assert status(worker,video2)['id']==second['id'] and painted(web1,8)
        video1.close()
        video2.bring_to_front()
        video2.evaluate("() => { v.currentTime=16.24; v.play().catch(()=>{}); }")
        d.tick(video2,lambda:d.view(video2)['source']==209 and d.view(video2)['target']==209,
               'after closing video one, video two still renders its own cue',5000)

        web2=ctx.new_page()
        web2.goto(WEB+'2')
        enable(ctx,worker,web2)
        enable(ctx,worker,web2,'input')
        web2.locator('#draft').click()
        web2.keyboard.press('Control+a')
        web2.keyboard.press('Alt+Shift+I')
        d.tick(web2,lambda:any(item['batch']==1 for item in audit.calls if item['chars']==37),'input selection reached the engine',4000)
        web2.keyboard.press('Escape')
        audit.hold=True
        fill(web1,200,20)
        fill(web2,300,20)
        d.tick(web2,lambda:len(audit.queued)==4,'mixed global limit reaches four',5000)
        video2.close()
        video2,ctl2=video(ctx,worker,d.fx.B,'b')
        d.tick(web2,lambda:worker.evaluate("()=>videoFlights.size===1&&translationQueues.size>=1"),
               'video waits behind the four occupied shared slots',3500)
        assert len(audit.queued)==4
        audit.deliver()
        try:
            d.tick(web1,lambda:painted(web1,8) and painted(web2,8),'two ordinary pages both render their first viewport',6500)
        except AssertionError:
            print(json.dumps(dict(pagePaints=[web1.locator(MARK).count(),web2.locator(MARK).count()],
                pageErrors=[(status(worker,p,'page') or {}).get('info',{}).get('error') for p in (web1,web2)],
                sent=[row['status'] for row in audit.calls])),flush=True)
            raise
        d.tick(video2,lambda:(status(worker,video2) or {}).get('info',{}).get('requests',0)>0,
               'queued video eventually translates with both ordinary pages',5000)
        active=status(worker,video2)
        assert active['id']!=second['id'] and active['sent']>0
        # Both first viewports can paint before the final mock response event is delivered.
        d.tick(web2,lambda:all(r['status'] is not None for r in audit.calls),
               'all mixed requests received responses',3500)
        assert all(r['status']==200 for r in audit.calls) and not (audit.breach or audit.ft or audit.urlBody)
        video2.close()
        d.tick(web2,lambda:status(worker,web1,'page')['info']['active'] and status(worker,web2,'page')['info']['active'],
               'closing video leaves both page sessions',2500)
        print(json.dumps(dict(twoVideos=True,twoVideosOnePage=True,twoPagesOneVideo=True,stoppedOtherContinued=True,
                              oldGenerationRejected=True,distinctBudgets=[first['sent'],second['sent']],fourConcurrent=len(audit.queued),
                              input=True,webPaints=[web1.locator(MARK).count(),web2.locator(MARK).count()],
                              requests=len(audit.calls),ftRequests=audit.ft)),flush=True)


if __name__=='__main__':
    run()
