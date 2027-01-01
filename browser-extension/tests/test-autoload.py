"""Headless MV3. Synthetic videos and catalogs only, CC off and transcript closed.
--online permits only the generated room-number sentences to reach the selected service.
"""
import argparse
import importlib.util
import json
import tempfile
import time
from pathlib import Path
import account_fixture
from urllib.parse import parse_qs, urlsplit

spec=importlib.util.spec_from_file_location('controls',Path(__file__).with_name('test-controls.py'))
ui=importlib.util.module_from_spec(spec)
spec.loader.exec_module(ui)
d,fx=ui.d,ui.fx
API='https://api.bilibili.com/x/player/wbi/v2?aid=456&cid=3'
YT='https://www.youtube.com/api/timedtext?v=sampleFT123&lang=en'
HEAD={'Access-Control-Allow-Origin':'*'}
BVID='BVqa12345678'


class Audit(d.Audit):
    def __init__(self,ctx,online):
        super().__init__(ctx,online)
        self.tracks=[]
        self.catalogs=0
        self.offset=0
        self.track_fault=''
        self.cid=3
        self.pending=None
        self.api_url=d.BFILE
        self.count=12
        self.sequences=[]
        self.hold_translation=False
        self.held_translation=None

    def sent(self,r):
        super().sent(r)
        if urlsplit(r.url).hostname in d.HOSTS.values():
            self.sequences.append([int(d.re.search(r'\d+',t).group())-101 for t in self.read(r)])

    def route(self,route):
        r=route.request
        url=urlsplit(r.url)
        if self.hold_translation and url.hostname==d.HOSTS[self.engine]:
            self.hold_translation=False
            self.held_translation=route
            return
        if r.url==API:
            self.catalogs+=1
            return route.fulfill(headers=HEAD,json={'data':{'bvid':BVID,'cid':self.cid,'aid':456,
              'subtitle':{'subtitles':[{'lan':'en','subtitle_url':self.api_url}]}}})
        if r.url.startswith('https://www.youtube.com/api/timedtext?') or r.url==d.BFILE:
            b=r.url==d.BFILE
            params=parse_qs(url.query)
            self.tracks.append('b' if b else 'asr' if 'kind' in params else 'y')
            if self.track_fault=='delay':
                self.pending=route
                return
            if self.track_fault in ('403','429'):
                return route.fulfill(status=int(self.track_fault),headers=HEAD,body='')
            if self.track_fault=='empty' or self.track_fault=='native' and 'fmt' not in params:
                return route.fulfill(status=200,body='',headers=HEAD)
            if b:
                rows=[{'from':i*2,'to':i*2+1.8,'content':d.line(i)} for i in range(self.count)]
                return route.fulfill(json={'body':rows},headers=HEAD)
            events=[dict(tStartMs=(self.offset+2*i)*1000,dDurationMs=1800,
                         segs=[{'utf8':d.line(i)}]) for i in range(self.count)]
            return route.fulfill(json={'events':events})
        if r.url==fx.B+'?p=2':
            return route.fulfill(content_type='text/html;charset=utf-8',body=d.scene(True))
        return super().route(route)


def prepare(p,url=fx.Y,wait_until="load"):
    p.goto(url,wait_until=wait_until)
    kind='b' if url.startswith(fx.B) else 't' if url==fx.T else 'y'
    p.wait_for_function("typeof v!=='undefined' && v.readyState>=2",timeout=7000)
    ui.decorate(p,kind)
    if kind=='t':return
    p.evaluate("""kind=>{
        window.silence=true;
        document.querySelector('.ytp-caption-segment').textContent='';
        const cc=document.querySelector('.ytp-subtitles-button');
        if(cc)cc.setAttribute('aria-pressed','false');
        if(kind==='b'){
          document.querySelector('.bpx-player-ctrl-subtitle').innerHTML=
            '<div class="bpx-player-ctrl-subtitle-close-switch bpx-state-active"></div>';
          window.__INITIAL_STATE__={videoData:{bvid:'BVqa12345678',aid:456,cid:3,pages:[{cid:3},{cid:4}]}};
        }
        window.platformActions=0;
        const node=document.createElement('ytd-video-description-transcript-section-renderer');
        node.innerHTML='<button>Transcript</button>';document.body.append(node);
        for(const el of [cc,node,document.querySelector('.bpx-player-ctrl-subtitle')]){
          el?.addEventListener('click',()=>window.platformActions++);
        }
    }""",kind)


def metadata(p,url=YT,status='OK'):
    p.evaluate("""([url,status])=>{
        const id=new URL(location.href).searchParams.get('v');
        const track={languageCode:'en',vssId:'.en',baseUrl:url};
        const data={videoDetails:{videoId:id,lengthSeconds:String(Math.round(v.duration))},playabilityStatus:{status},
          captions:{playerCaptionsTracklistRenderer:{captionTracks:[
            {...track,kind:'asr',vssId:'a.en',baseUrl:url+'&kind=asr'},track]}}};
        player.getVideoData=()=>({video_id:id});
        player.getPlayerResponse=()=>data;
        window.ytInitialPlayerResponse=data;
    }""",[url,status])


def run(ctx,p,sw,a,online):
    controls=ui.Controls(ctx,p)
    errors=[]
    p.on('pageerror',lambda e:errors.append(e.name))
    def begin(always=False):
        p.evaluate('v.play()')
        controls.click('open')
        if a.engine=='google':
            p.mouse.click(*controls.point('provider'))
            p.keyboard.press('ArrowDown')
            p.keyboard.press('Enter')
        if always:controls.click('always')
        controls.click('start')
        d.tick(p,lambda:d.info(sw).get('active'),'start',4200)
    def end():
        if not controls.visible('close'):controls.click('open')
        controls.click('stop')
        d.empty(p,sw)
    def loaded(label,prior,expect='y',actions=0):
        d.tick(p,lambda:d.info(sw).get('cache')==12,label+' prefetch',12500 if online else 4100)
        info=d.info(sw)
        assert info['rows']==12 and info['kind'] in ('catalog','vtt') and info['sent']==12,info
        assert info['futureReady']>=8 and info['unusable']==0,info
        assert len(a.calls)-prior==2 and sum(rec['batch'] for rec in a.calls[prior:])==12
        assert p.evaluate('n=>(window.platformActions||0)===n && !document.querySelector("transcript-segment-view-model")',actions)
        print(label,json.dumps({k:info[k] for k in ('rows','trackMs','sent','futureReady','lastEnd','apiMs','cache')}),flush=True)
        if expect!='t':assert a.tracks[-1]==expect
    def seek(offset=0):
        before=len(a.calls)
        latencies=[]
        for i,rate in [(9,2),(2,1.5),(6,1)]:
            t=time.monotonic()
            p.evaluate('([i,rate])=>{v.playbackRate=rate;v.currentTime=i+.12}',[offset+i*2,rate])
            p.wait_for_function('!v.seeking')
            d.tick(p,lambda:p.evaluate("""i=>{const e=document.querySelector('[data-ft-bilingual][data-show]'),r=e?.shadowRoot;
                return ['.src','.out'].every(s=>r?.querySelector(s)?.textContent.includes(String(101+i)))}""",i),
                   'dual caption at requested time',1200)
            latencies.append(round(1000*(time.monotonic()-t)))
        assert len(a.calls)==before
        print('seek ms incl decode at 2x/1.5x/1x',latencies,flush=True)
    prepare(p);metadata(p);a.offset=4
    p.wait_for_timeout(500)
    assert not a.calls and not a.tracks
    begin()
    loaded('YouTube CC off',0)
    assert a.tracks==['y'] and p.evaluate("document.querySelector('.ytp-subtitles-button').getAttribute('aria-pressed')==='false'")
    if not online:assert p.evaluate('v.currentTime<4 && !document.querySelector("[data-ft-bilingual][data-show]")')
    seek(4);end();a.offset=0
    prepare(p,fx.B)
    p.evaluate('u=>fetch(u).then(r=>r.json()).then(()=>true)',API)
    p.wait_for_timeout(240)
    assert a.tracks==['y']
    before=len(a.calls)
    begin();loaded('Bilibili early catalog',before,'b')
    assert a.tracks==['y','b'] and a.catalogs==1
    seek();end()
    if not online:
        extra(p,sw,a,prepare,begin,loaded,seek,end,controls)
        rule_revision_race(p,sw,a,begin,end)
    assert not (a.ft or a.other or a.breach or a.urlBody or a.blocked or errors),[a.totals(),errors]
    report=a.totals()
    if not online:report['requests']=len(a.calls)
    print(json.dumps(report),flush=True)


def extra(p,sw,a,prepare,begin,loaded,seek,end,controls):
    # A permanent per-site preference is explicit. Crossing origins, even within the
    # same tab, may not reuse it. A new document on the original site needs no gesture.
    prepare(p);metadata(p);before=len(a.calls)
    begin(True);loaded('Remember YT',before)
    assert d.info(sw)['always']
    assert d.storage(sw)['local']==[account_fixture.rule_key('y')]
    saved=sw.evaluate("async()=>await chrome.storage.local.get(null)")
    assert saved[account_fixture.rule_key('y')].pop('ruleRevision') and saved[account_fixture.rule_key('y')]=={
        'provider':a.engine,'source':'auto','display':'dual'},saved
    before=len(a.calls)
    prepare(p,fx.B);p.evaluate('v.play()');p.wait_for_timeout(840)
    assert not d.status(sw)['running'] and len(a.calls)==before
    prepare(p,d.Y2)
    p.evaluate('v.play()');p.wait_for_timeout(480)
    metadata(p,YT.replace('123','124'))
    loaded('Remembered YT, delayed metadata',before)
    assert p.evaluate('window.platformActions===0')
    assert sum(call['chars'] for call in a.calls[before:])==468
    before=len(a.calls)
    p.evaluate("""url=>{history.pushState({},'',url);window.dispatchEvent(new Event('yt-navigate-finish'));v.currentTime=.1;}""",fx.Y)
    p.wait_for_timeout(900)
    assert len(a.calls)==before
    metadata(p)
    loaded('YT SPA',before);seek()
    assert sum(call['chars'] for call in a.calls[before:])==468
    other=p.context.new_page()
    try:
        with d.after_half_hour(sw):
            prepare(other,d.Y2);metadata(other,YT.replace('123','124'))
            before=len(a.calls)
            other.evaluate('v.play()')
            d.tick(other,lambda:len(a.calls)==before+2,'remembered site in a second tab')
        p.bring_to_front();end()
        assert not other.locator('[data-ft-bilingual]').count()
    finally:
        other.close()
    before=len(a.calls)
    prepare(p);metadata(p);p.evaluate('v.play()');p.wait_for_timeout(800)
    assert len(a.calls)==before and not d.status(sw)['running']
    print('New document, cross-site, SPA, explicit revoke OK',flush=True)

    # Late player XHR, no artificial call to the catalog by the extension.
    prepare(p,fx.B);begin()
    p.evaluate("""url=>{const r=new XMLHttpRequest();r.open('GET',url);r.responseType='json';r.send()}""",API)
    loaded('Bilibili late XHR',before,'b');end()
    assert a.catalogs==2
    prepare(p,fx.B)
    p.evaluate("""url=>{__INITIAL_STATE__.videoData.subtitle={list:[{lan:'en-US',subtitle_url:url.slice(6)}]}}""",d.BFILE)
    before=len(a.calls);begin();loaded('Bilibili page catalog',before,'b');end()

    # Neither the page nor a passive fake event can provide a billable track when CC is closed.
    before=len(a.calls);reads=len(a.tracks)
    prepare(p,fx.B+'?p=2')
    p.evaluate('u=>fetch(u).then(r=>r.json()).then(()=>true)',API)
    begin();p.wait_for_timeout(1080)
    assert len(a.tracks)==reads and len(a.calls)==before
    end()
    prepare(p);metadata(p,YT.replace('123','124'));begin()
    p.evaluate("""()=>document.dispatchEvent(new CustomEvent('ft-cc-track-v1',{detail:JSON.stringify({
       events:[{tStartMs:0,dDurationMs:6000,segs:[{utf8:'protectedBranch'}]}]})}))""")
    p.wait_for_timeout(1010)
    assert len(a.tracks)==reads and len(a.calls)==before
    metadata(p,'https://localhost/api/timedtext?v=sampleFT123&lang=en')
    p.wait_for_timeout(780)
    assert len(a.tracks)==reads and len(a.calls)==before and not a.ft
    metadata(p,YT,'LOGIN_REQUIRED')
    d.tick(p,lambda:d.info(sw).get('availability')=='login','login')
    assert len(a.tracks)==reads and len(a.calls)==before
    end()
    for fault in ['403','429']:
        a.track_fault=fault
        prepare(p);metadata(p);begin();p.wait_for_timeout(1700)
        reads+=1
        assert len(a.tracks)==reads and len(a.calls)==before and d.info(sw)['availability']=='unreadable'
        assert not p.evaluate('window.platformActions')
        end()
    a.track_fault=''
    print('Denied, wrong video/part, synthetic payload, disallowed host, login OK',flush=True)

    # A catalog event cannot override the installed reader, even with a matching
    # site URL, a plausible cid and a valid CDN filename from a different part.
    before=len(a.calls);reads=len(a.tracks)
    prepare(p,fx.B)
    p.evaluate("""url=>{
      const fake=()=>document.dispatchEvent(new CustomEvent('ft-cc-catalog-v1',{detail:JSON.stringify({
         id:'BVqa12345678',cid:'3',p:'1',tracks:[{url,lang:'en'}]})}));
      document.addEventListener('ft-cc-query-v1',fake);
      setInterval(fake,60);
      document.querySelector('#bilibili-player').dataset.cid='4';
      __INITIAL_STATE__.videoData.subtitle={list:[{lan:'en',subtitle_url:url}]};
    }""",d.BFILE)
    begin();p.wait_for_timeout(1090)
    assert len(a.calls)==before and len(a.tracks)==reads
    end()
    # Never send a five-second placeholder as the whole video.
    prepare(p);metadata(p);a.count=1;begin()
    d.tick(p,lambda:d.info(sw).get('availability')=='short','placeholder')
    assert len(a.calls)==before
    end();a.count=12
    # Valid descriptors take precedence over stale "unavailable" control labels.
    def placeholder():
        p.evaluate("""()=>{const cc=document.querySelector('.ytp-subtitles-button');
          cc.title='No subtitles available';cc.setAttribute('aria-disabled','true')}""")
    prepare(p);metadata(p);placeholder();a.track_fault='delay';begin()
    d.tick(p,lambda:bool(a.pending),'slow catalog file')
    p.wait_for_timeout(1640)
    assert not controls.visible('continue') and d.info(sw)['availability']=='waiting'
    a.pending.fulfill(json={'events':[dict(tStartMs=i*2000,dDurationMs=1800,
                            segs=[{'utf8':d.line(i)}]) for i in range(12)]})
    a.pending=None;a.track_fault=''
    loaded('Slow file, no false absence',before);end()
    prepare(p);placeholder();before=len(a.calls);begin()
    d.tick(p,lambda:d.info(sw).get('availability')=='absent','confirmed absent')
    metadata(p)
    d.tick(p,lambda:d.info(sw).get('availability')=='resume','late catalog recovery')
    p.wait_for_timeout(520)
    assert len(a.calls)==before
    controls.click('recover')
    loaded('Confirmed absent then rescued by catalog',before);end()
    print('Catalog provenance, stale UI, short track and deferred recovery OK',flush=True)
    # A completed platform response may precede FT activation. Its current-video,
    # same-language timing entry is useful even when the listed URL is empty.
    def listed_only():
        p.evaluate("""()=>{for(const tr of player.getPlayerResponse().captions.playerCaptionsTracklistRenderer.captionTracks)
          delete tr.baseUrl}""")
    prepare(p);metadata(p);listed_only()
    before=len(a.calls)
    p.evaluate("u=>fetch(u+'&fmt=json3').then(r=>r.json()).then(()=>true)",YT)
    p.wait_for_timeout(180)
    begin();loaded('YouTube existing browser resource',before)
    assert p.evaluate('platformActions')==0
    end()
    # A bare 200 can be empty. Only the player's own request is populated here.
    # The extension must put CC back the way it found it, even on cancellation.
    def allow_once():
        d.tick(p,lambda:d.info(sw).get('canLoadNative'),'manual native control')
        p.wait_for_timeout(600)
        assert not p.evaluate('platformActions')
        if not controls.visible('close'):controls.click('open')
        controls.click('native')
    def native(mode,late=False,listed=False):
        a.track_fault=mode
        prepare(p)
        if late:placeholder()
        else:metadata(p)
        if listed:listed_only()
        p.evaluate("""url=>{
           const cc=document.querySelector('.ytp-subtitles-button');
           cc.addEventListener('click',()=>{
             const enable=cc.getAttribute('aria-pressed')==='false';
             cc.setAttribute('aria-pressed',String(enable));
             if(enable){
               const x=new XMLHttpRequest();x.open('GET',url+'&fmt=json3');
               x.addEventListener('load',()=>document.dispatchEvent(new CustomEvent('ft-cc-track-v1',
                  {detail:JSON.stringify({events:[{tStartMs:0,dDurationMs:6200,segs:[{utf8:'protectedBranch'}]}]})})));
               x.send();
             }
           });
        }""",YT)
        begin()
        if not late:allow_once()
    state="document.querySelector('.ytp-subtitles-button').getAttribute('aria-pressed')"
    before=len(a.calls)
    downloads=len(a.tracks)
    native('native')
    loaded('Empty response / native fallback / CC restored',before,actions=2)
    assert p.evaluate(state)=='false' and len(a.tracks)-downloads==2  # empty descriptor + one native file
    seek();end()
    before=len(a.calls)
    downloads=len(a.tracks)
    native('native',listed=True)
    loaded('YouTube language listed, native resource',before,actions=2)
    assert len(a.tracks)-downloads==1  # the player's response is already the entire file
    end();before=len(a.calls)
    native('native',True)
    d.tick(p,lambda:d.info(sw).get('availability')=='absent','absence before native fallback')
    p.evaluate("""()=>{const cc=document.querySelector('.ytp-subtitles-button');
                 cc.title='CC';cc.removeAttribute('aria-disabled')}""")
    metadata(p)
    d.tick(p,lambda:d.info(sw).get('availability')=='resume','explicit resume before native fallback')
    assert len(a.calls)==before and not p.evaluate('platformActions')
    controls.click('recover')
    allow_once()
    loaded('Late empty response with explicit native recovery',before,actions=2)
    end();before=len(a.calls)
    native('empty');d.tick(p,lambda:p.evaluate(state)=='true','temporary native start')
    end()
    assert p.evaluate(state)=='false' and p.evaluate('platformActions')==2
    native('empty');d.tick(p,lambda:p.evaluate(state)=='true','timeout fallback')
    p.keyboard.press('Control+c')
    d.tick(p,lambda:p.evaluate(state)=='false','CC restored after timeout',4800)
    assert p.evaluate('platformActions')==2 and len(a.calls)==before
    end()
    print('Native CC restored on cancel and timeout OK',flush=True)
    prepare(p);a.track_fault=''
    p.evaluate("""()=>{const tr=v.addTextTrack('subtitles','hidden','en');tr.mode='hidden';
      tr.addCue(new VTTCue(0,6,'Room 101 is ready for the next meeting.'));
      tr.addCue(new VTTCue(6,12,'protectedBranch 102'));}""")
    begin();p.wait_for_timeout(760)
    assert len(a.calls)==before and not d.info(sw).get('rows')
    p.evaluate("""()=>{document.querySelector('.ytp-subtitles-button').setAttribute('aria-pressed','true');
      window.silence=false;
      for(const detail of [1,JSON.stringify({events:[{tStartMs:0,dDurationMs:2000,segs:[{utf8:rows[0].content}]},
         {tStartMs:2000,dDurationMs:2000,segs:[{utf8:'protectedBranch 102'}]}]})]){
        document.dispatchEvent(new CustomEvent('ft-cc-track-v1',{detail}));}}""")
    d.tick(p,lambda:len(a.calls)>before,'visible line only')
    assert not d.info(sw).get('rows') and not a.breach and a.calls[-1]['batch']==1
    end();before=len(a.calls)
    print('Hidden track and fabricated future text blocked',flush=True)
    # Complete a late request only after a page change. There must be no stale paint or send.
    a.track_fault='delay';prepare(p);metadata(p);begin()
    d.tick(p,lambda:bool(a.pending),'pending track')
    p.evaluate("u=>{history.pushState({},'',u);window.dispatchEvent(new Event('yt-navigate-finish'))}",d.Y2)
    p.wait_for_timeout(300)
    try:a.pending.fulfill(json={'events':[{'tStartMs':0,'dDurationMs':8000,'segs':[{'utf8':d.line(0)}]}]})
    except Exception:pass  # The stale fetch may already be aborted.
    a.pending=None;a.track_fault=''
    p.wait_for_timeout(680)
    assert len(a.calls)==before
    d.empty(p,sw)
    prepare(p,fx.T)
    begin(True);loaded('TikTok VTT',before,'t')
    before=len(a.calls)
    prepare(p,fx.T);p.evaluate('v.play()')
    loaded('Remembered TikTok',before,'t');end()
    print('Stale in-flight response and TikTok detail reload OK',flush=True)
    prepare(p);metadata(p);before=len(a.calls);begin(True);loaded('Saved rule revocation',before)
    p.goto(d.READER)
    d.tick(p,lambda:not d.status(sw)['running'],'leave site')
    assert d.storage(sw)['local']==[account_fixture.rule_key('y')]
    popup=d.Popup(p.context,p,sw)
    assert popup.press('#settings') and popup.press('#more') and popup.press('#forget-y') and popup.press('#applyChange')
    d.tick(p,lambda:not d.storage(sw)['local'],'revoke without resuming playback')
    popup.close()
    d.empty(p,sw)
    print('Removed remembered site from another page OK',flush=True)
    prepare(p);metadata(p);before=len(a.calls);begin(True);loaded('Remembered site before mocked rate limit',before)
    sibling=p.context.new_page()
    try:
        prepare(sibling);metadata(sibling)
        before=len(a.calls)
        sibling.evaluate('v.play()')
        d.tick(sibling,lambda:len(a.calls)==before+2,'second remembered tab sends')
        p.bring_to_front()
        a.fault='limit';prepare(p,d.Y2);metadata(p,YT.replace('123','124'));p.evaluate('v.play()')
        d.tick(p,lambda:d.info(sw).get('error')=='limit','limit')
        assert not d.storage(sw)['local'] and not d.status(sw)['armed']
        assert not any(key.startswith('ftVideoGrant.') for key in d.storage(sw)['session'])
        end();a.fault=''
        sibling.bring_to_front();prepare(sibling);metadata(sibling)
        before=len(a.calls)
        sibling.evaluate('v.play()');sibling.wait_for_timeout(1100)
        assert len(a.calls)==before and not d.status(sw)['running'],d.status(sw)
    finally:
        sibling.close()
    print('Provider denial revoked both remembered tabs and blocked delivery after reload',flush=True)


def rule_revision_race(old,sw,a,begin,end):
    def preference():
        return sw.evaluate("async()=> (await chrome.storage.local.get(siteKey('y')))[siteKey('y')]") or {}

    old.bring_to_front();prepare(old);metadata(old);begin(True)
    tab=sw.evaluate("async()=> (await chrome.tabs.query({active:true,currentWindow:true}))[0].id")
    revision=preference()['ruleRevision']
    new=old.context.new_page()
    try:
        prepare(new,d.Y2);metadata(new,YT.replace('123','124'));new.evaluate('v.play()')
        controls=ui.Controls(new.context,new)
        d.tick(new,lambda:controls.visible('quick'),'second tab automatic controls')
        new.evaluate('v.pause()');controls.click('quick')
        controls.click('open')
        d.tick(new,lambda:controls.visible('start'),'ready to reauthorize in second tab')
        if a.engine=='google':
            new.mouse.click(*controls.point('provider'))
            new.keyboard.press('ArrowDown');new.keyboard.press('Enter')
        controls.click('always')

        old.bring_to_front();prepare(old);metadata(old)
        a.hold_translation=True
        old.evaluate('v.play()')
        d.tick(old,lambda:a.held_translation is not None,'older request waits for 429')
        new.bring_to_front();controls.click('start')
        d.tick(new,lambda:bool(preference().get('ruleRevision')) and preference()['ruleRevision']!=revision,
               'new always rule saved while first request waits',1800)
        new_revision=preference()['ruleRevision']
        a.held_translation.fulfill(status=429,json={'error':'rate'});a.held_translation=None
        d.tick(new,lambda:sw.evaluate("async tab=> (await chrome.storage.session.get('ftVideo.'+tab))"
               "['ftVideo.'+tab]?.failure",tab)=='limit','older request actually stopped on the late 429')

        before=len(a.calls)
        new.evaluate('v.play()')
        d.tick(new,lambda:len(a.calls)>=before+2,'newly authorized second tab still translates')
        if not controls.visible('mode-target'):controls.click('open')
        controls.click('mode-target')
        d.tick(new,lambda:preference().get('display')=='target','current rule saves display preference')
        assert preference()['ruleRevision']==new_revision
    finally:
        new.close()
    old.bring_to_front();end()
    assert not preference()
    print('Late 429 stopped the old tab, new rule translated and retained its revision',flush=True)


def long_video(ctx,p,sw,a):
    """Long timeline, cold jump and rewind. Only generated IDs enter the assertions."""
    ctl=ui.Controls(ctx,p)
    a.count=128
    for link,site in [(fx.Y,'yt'),(fx.B,'b')]:
        call_start=len(a.calls)
        prepare(p,link)
        if site=='yt':metadata(p)
        else:p.evaluate('u=>fetch(u).then(r=>r.json()).then(()=>true)',API)
        p.wait_for_timeout(180)
        prior=len(a.sequences);files=len(a.tracks)
        p.evaluate('v.play()')
        ctl.click('open')
        if a.engine=='google':
            p.mouse.click(*ctl.point('provider'));p.keyboard.press('ArrowDown');p.keyboard.press('Enter')
        ctl.click('start')
        d.tick(p,lambda:d.info(sw).get('cache',0)>=14,'initial window')
        first=d.info(sw)
        assert first['rows']==128 and 0<first['futureReady']<28 and first['lastEnd']==256,first
        assert first['cache']<25 and first['kind']=='catalog'
        assert a.sequences[prior][0] in (0,1)
        number=len(a.sequences)
        t=time.monotonic()
        p.evaluate("()=>{v.playbackRate=2;v.currentTime=184.08}")
        def pair(i):
            return p.evaluate("""i=>{const r=document.querySelector('[data-ft-bilingual][data-show]')?.shadowRoot;
                return ['.src','.out'].every(s=>r?.querySelector(s)?.textContent.includes(String(101+i)))}""",i)
        d.tick(p,lambda:pair(92),'jump to cue 92',2000)
        cold=round((time.monotonic()-t)*1000)
        assert a.sequences[number][0]==92 and a.sequences[number][-1]==99,a.sequences[number]
        frames=p.evaluate("""()=>new Promise(resolve=>{
          const el=document.querySelector('[data-ft-bilingual]'),r=el.shadowRoot;
          const result={samples:0,blank:0,mismatch:0,hidden:0};
          const watcher=new MutationObserver(()=>{if(!el.hasAttribute('data-show'))result.hidden++});
          watcher.observe(el,{attributes:true,attributeFilter:['data-show']});
          const start=performance.now();
          function sample(){
            const now=v.currentTime,i=Math.floor(now/2);
            if(!v.seeking && now%2>.12 && now%2<1.72){
              result.samples++;
              if(!el.hasAttribute('data-show') || !r.querySelector('.out')?.textContent)result.blank++;
              else if(!['.src','.out'].every(s=>r.querySelector(s).textContent.includes(String(i+101))))result.mismatch++;
            }
            if(performance.now()-start<4500)requestAnimationFrame(sample);
            else{watcher.disconnect();resolve(result);}
          }
          sample();
        })""")
        assert frames['samples']>=40 and not (frames['blank'] or frames['mismatch'] or frames['hidden']),frames
        # Verify the actual last cue after several media windows, then rewind into cache.
        t=time.monotonic()
        p.evaluate("()=>{v.playbackRate=0;v.currentTime=254.25}")
        d.tick(p,lambda:pair(127),f'last {site} cue',2000)
        tail=round((time.monotonic()-t)*1000)
        t=time.monotonic()
        p.evaluate("()=>{v.playbackRate=1.5;v.currentTime=2.12}")
        d.tick(p,lambda:pair(1),'back to cached cue 1',1000)
        warm=round((time.monotonic()-t)*1000)
        p.evaluate('v.pause()')
        d.tick(p,lambda:not d.info(sw).get('busy'),'settle')
        sent=[item for group in a.sequences[prior:] for item in group]
        assert len(set(sent))==len(sent)<80 and len(a.tracks)==files+1 and not p.evaluate('platformActions')
        chars=sum(row['chars'] for row in a.calls[call_start:])
        budget=sw.evaluate("async()=> (Object.entries(await chrome.storage.session.get(null)).find(([key])=>key.startsWith('ftVideo.'))?.[1]).sent")
        assert budget==chars,(budget,chars)
        print('LONG',json.dumps(dict(site=site,rows=first['rows'],trackMs=first['trackMs'],
            prepared=first['futureReady'],jumpMs=cold,tailMs=tail,rewindMs=warm,
            startGroups=a.sequences[prior:number],jumpGroup=a.sequences[number],
            sent=len(sent),chars=chars,budget=budget,frames=frames)),flush=True)
        ctl.click('open');ctl.click('stop');d.empty(p,sw)
    assert not (a.breach or a.other or a.ft or a.blocked or a.urlBody)
    print('LONG_NET',json.dumps(dict(total=len(a.calls),ft=a.ft,ok=sum(x['status']==200 for x in a.calls),
          policy=a.breach,unexpected=a.other)),flush=True)
    assert all(x['status']==200 for x in a.calls)


def make_long_media(td):
    path=Path(td)/'ft-fixture.webm'
    video=fx.cv2.VideoWriter(str(path),fx.cv2.VideoWriter_fourcc(*'VP80'),12,(480,270))
    assert video.isOpened()
    frame=fx.np.full((270,480,3),(42,54,39),fx.np.uint8)
    for _ in range(260*12):video.write(frame)
    video.release()
    fx.MEDIA=path.read_bytes()


def restart(ctx,p,sw,a,iteration):
    # Reopen only this generated profile. It must not carry a video or its captions.
    if iteration:
        st=d.storage(sw)
        assert st['local']==[account_fixture.rule_key('y')] and not st['session'] and not st['sync'],st
    prepare(p,d.Y2 if iteration else fx.Y)
    metadata(p,YT.replace('123','124') if iteration else YT)
    p.evaluate('v.play()')
    ctl=ui.Controls(ctx,p)
    if not iteration:
        ctl.click('open')
        if not a.real:ctl.click('mode-source')
        ctl.click('always');ctl.click('start')
    d.tick(p,lambda:d.info(sw).get('rows')==12,'track after opt-in or restart')
    if a.real:
        d.tick(p,lambda:d.info(sw).get('cache')==12,'translation after opt-in or restart')
        # A worker restored by Chrome can predate the first Playwright network
        # event. Its own Resource Timing entries cover both requests independently.
        statuses=sw.evaluate("""host=>performance.getEntriesByType('resource')
             .filter(e=>e.initiatorType==='fetch' && new URL(e.name).hostname===host)
             .map(e=>e.responseStatus)""",d.HOSTS[a.engine])
        info=d.info(sw)
        assert statuses==[200,200] and info['requests']==2 and info['sent']==12 and not info['unusable']
        assert len(a.calls)<=2 and all(call['status']==200 for call in a.calls)
        for i in range(12):
            p.evaluate('i=>{v.pause();v.currentTime=2*i+.25}',i)
            d.tick(p,lambda:d.view(p)['source']==d.view(p)['target']==101+i and d.view(p)['translated'],
                   'bilingual replay after restart',1600)
        assert d.info(sw)['requests']==2
    else:
        # On a second launch Chrome may start the service worker before Playwright
        # can route its requests. Keep this check offline and verify original-only.
        d.tick(p,lambda:d.info(sw).get('visible'),'original after restart')
        p.wait_for_timeout(650)
        assert d.info(sw)['display']=='source' and not a.calls
    assert d.info(sw)['always'] and not p.evaluate('platformActions')
    assert not (a.ft or a.other or a.breach or a.blocked or a.urlBody)
    print('profile cycle',iteration+1,'site setting only, 12 captions, 0 CC actions, successful batches',d.info(sw)['requests'],flush=True)
    if iteration:
        ctl.click('open');ctl.click('stop')
        d.empty(p,sw)


def main():
    parser=argparse.ArgumentParser()
    parser.add_argument('--online',action='store_true')
    parser.add_argument('--long',action='store_true',help='128 cues on a 260s synthetic video')
    parser.add_argument('--restart',action='store_true',help='reopen a disposable profile (original-only offline, bilingual with --online)')
    parser.add_argument('--engine',default='microsoft',choices=['google','microsoft'])
    opts=parser.parse_args()
    if opts.restart and (opts.long or opts.engine!='microsoft'):
        parser.error('--restart uses the default Microsoft setting on the short clip')
    args=['--no-first-run','--mute-audio','--disable-breakpad','--enable-unsafe-extension-debugging']
    if not opts.online:args+=['--host-resolver-rules=MAP * ~NOTFOUND']
    with d.sync_playwright() as pw,tempfile.TemporaryDirectory(prefix='ft-autoload-') as td:
        for iteration in range(2 if opts.restart else 1):
            ctx=pw.chromium.launch_persistent_context(td,channel='chrome',headless=True,locale='zh-CN',
                  viewport={'width':1190,'height':790},args=args,ignore_default_args=['--disable-extensions'])
            try:
                c=ctx.browser.new_browser_cdp_session()
                c.send('Extensions.loadUnpacked',{'path':d.EXT});c.detach()
                sw=ctx.service_workers[0] if ctx.service_workers else ctx.wait_for_event('serviceworker',timeout=14000)
                account_fixture.sign_in(ctx, sw)
                print('Chrome',ctx.browser.version,opts.engine,'online' if opts.online else 'offline',flush=True)
                a=Audit(ctx,opts.online);a.engine=opts.engine
                if opts.restart:restart(ctx,ctx.new_page(),sw,a,iteration)
                elif opts.long:
                    make_long_media(td)
                    long_video(ctx,ctx.new_page(),sw,a)
                else:run(ctx,ctx.new_page(),sw,a,opts.online)
            finally:ctx.close()


if __name__=='__main__':main()
