"""Isolated Chrome for Testing, generated silent video and stub replies. No external media or FT account."""
import json, tempfile, time, re, math
from pathlib import Path
import cv2, numpy as np
from playwright.sync_api import sync_playwright
BASE=Path(__file__).resolve().parent
EXT=str(BASE.parent/'extension')
def video():
    with tempfile.TemporaryDirectory() as tmp:
        path=Path(tmp)/'ft-test.webm'
        writer=cv2.VideoWriter(str(path),cv2.VideoWriter_fourcc(*'VP80'),24.0,(480,270))
        assert writer.isOpened()
        for i in range(24*32):
            a=np.full((270,480,3),(42,54,39),np.uint8)
            cv2.circle(a,(110+(i//2)%260,76),32,(158,216,129),-1)
            writer.write(a)
        writer.release()
        return path.read_bytes()
MEDIA=video()
B='https://www.bilibili.com/video/BVqa12345678/'
Y='https://www.youtube.com/watch?v=sampleFT123'
T='https://www.tiktok.com/@unit_test/video/1234567890123456789'
def tik():
    domain='https://v10-webapp.tiktok.com/demo/video/tos/'
    info=[dict(url=domain+'en',captionFormat='webvtt',languageCode='en',isOriginalCaption=True),dict(url=domain+'zh',captionFormat='webvtt',languageCode='zh-Hans',isOriginalCaption=False)]
    item={'id':'1234567890123456789','video':{'claInfo':{'captionInfos':info}}}
    data={'__DEFAULT_SCOPE__':{'webapp.video-detail':{'itemInfo':{'itemStruct':item}}}}
    return """<!doctype html><meta charset="utf-8"><script type="application/json" id="__UNIVERSAL_DATA_FOR_REHYDRATION__">"""+json.dumps(data)+"""</script>
    <section data-e2e="feed-video" style="position:relative;width:700px">
    <div class="xgplayer-container" id="xgwrapper-1-1234567890123456789"><video muted preload="auto" src="/local.webm" style="width:100%"></video></div>
    </section><script>const v=document.querySelector('video');</script>"""
def with_tiktok_native(html,rows):
    return html+'''<script>(()=>{
      const video=document.querySelector('video'),caption=document.createElement('div');
      caption.dataset.e2e='video-closed-caption';
      caption.style='position:absolute;left:15%;bottom:8%;color:white;background:#111';
      video.closest('section').append(caption);
      const cues='''+json.dumps(rows)+''';
      const sync=()=>{
        const text=cues.find(([start,end])=>video.currentTime>=start&&video.currentTime<end)?.[2]||'';
        if(caption.textContent!==text)caption.textContent=text;
      };
      video.addEventListener('timeupdate',sync);video.addEventListener('seeked',sync);sync();
    })()</script>'''
def fixture(site):
    b=site=='b'
    return """<!doctype html><html><meta charset="utf-8"><body style="background:#eee">
    <div id="PLAYER" style="position:relative;width:820px">
    <div class="bpx-player-video-area" style="position:relative">
    <video style="width:100%;display:block" muted preload="auto" src="/local.webm"></video>
    <div class="bpx-player-subtitle-wrap ytp-caption-window-container"><div class="bili-subtitle-x-subtitle-panel-major-group"><span class="bili-subtitle-x-subtitle-panel-text ytp-caption-segment"></span></div></div></div></div>
    <script>
    const rows=Array.from({length:16},(_,i)=>({from:i*2,to:i*2+1.8,content:'Demo line '+i}));
    const v=document.querySelector('video'),s=document.querySelector('span');
    const render=()=>{
       if(window.freeze)return;
       const t=v.currentTime, i=Math.floor(t/2);
       s.textContent=window.silence?'':t%2<1.8?rows[i]?.content||'':'';
       document.querySelectorAll('transcript-segment-view-model').forEach((e,n)=>e.classList.toggle('ytwTranscriptSegmentViewModelHostActive',n===i));
    };
    setInterval(render,25);v.addEventListener('seeked',render);
    window.track=()=>{const x=new XMLHttpRequest();x.open('GET','https://aisubtitle.hdslb.com/bfs/subtitle/fixture.json');x.send()};
    window.panel=()=>{for(const [i,r] of rows.entries()) {
        const e=document.createElement('transcript-segment-view-model');
        e.innerHTML='<div class="ytwTranscriptSegmentViewModelTimestamp">0:'+('0'+i*2).slice(-2)+'</div><div class="ytAttributedStringHost">'+r.content+'</div>';
        document.body.append(e);
    }};
    </script></body></html>""".replace('PLAYER','bilibili-player' if b else 'movie_player')
def serve(route):
    u=route.request.url
    if u==T:return route.fulfill(content_type='text/html',body=with_tiktok_native(tik(),[(0,4,'Demo line 0'),(4,8,'Demo line 1')]))
    if u.startswith('https://v10-webapp.tiktok.com/demo/video/tos/'):
        en='00:00.000 --> 00:04.000\nDemo line 0\n\n00:04.000 --> 00:08.000\nDemo line 1'
        zh='00:00.000 --> 00:02.000\n测试 0\n\n00:02.000 --> 00:04.000\n测试 1\n\n00:04.000 --> 00:08.000\n测试 2'
        return route.fulfill(content_type='video/mp4',body='WEBVTT\n\n'+(en if u.endswith('en') else zh)+'\n',headers={'Access-Control-Allow-Origin':'*'})
    if u.endswith('/local.webm'):
        data=MEDIA;headers={'Accept-Ranges':'bytes'};status=200
        m=re.match(r'bytes=(\d+)-(\d*)',route.request.headers.get('range',''))
        if m:
            a=int(m[1]);b=int(m[2]) if m[2] else len(MEDIA)-1
            data=MEDIA[a:b+1];headers['Content-Range']=f'bytes {a}-{b}/{len(MEDIA)}';status=206
        return route.fulfill(status=status,body=data,content_type='video/webm',headers=headers)
    if u=='https://aisubtitle.hdslb.com/bfs/subtitle/fixture.json':
        return route.fulfill(json={'body':[{'from':i*2,'to':i*2+1.8,'content':f'Demo line {i}'} for i in range(16)]},headers={'Access-Control-Allow-Origin':'*'})
    if u in [B,Y]:return route.fulfill(content_type='text/html',body=fixture('b' if u==B else 'y'))
    return route.abort()
MOCK="""async()=>{globalThis.ncalls=0;globalThis.bad=false;globalThis.lag=180;
    globalThis.fixtureTranslation=async body=>{
      ncalls++;
      await new Promise(r=>setTimeout(r,lag));
      const value=bad?'[03] 不匹配':body.messages[0].content.replaceAll('Demo line','测试字幕');
      return {choices:[{finish_reason:'stop',message:{content:value}}],usage:{prompt_tokens:2,completion_tokens:3}}
    };
    return FTAccount.snapshot().signedIn;
}"""
VIEW="""()=>{const h=document.querySelector('[data-ft-bilingual]'),r=h?.shadowRoot;
 const match=q=>Number((r?.querySelector(q)?.textContent||'').match(/[0-9]+/)?.[0]??-1);
 const v=document.querySelector('video');
 return [match('.src'),match('.out'),!!h?.getBoundingClientRect().height,Math.round(v.currentTime*1000),!!h];}"""
def run(pw):
    ctx=pw.chromium.launch_persistent_context('',channel='chromium',headless=True,viewport={'width':920,'height':660},args=['--mute-audio','--disable-extensions-except='+EXT,'--load-extension='+EXT,'--disable-breakpad','--disk-cache-size=1'])
    try:
        ctx.route('**/*',serve)
        sw=ctx.service_workers[0] if ctx.service_workers else ctx.wait_for_event('serviceworker',timeout=9000)
        import account_fixture
        account_fixture.sign_in(ctx, sw)
        assert sw.url.endswith('/worker.js')
        print('Chrome',ctx.browser.version,'extension active',flush=True)
        assert sw.evaluate(MOCK)
        p=ctx.new_page()
        err=[]
        p.on('pageerror',lambda e:err.append(type(e).__name__))
        def state():return sw.evaluate("async()=>{const t=Object.entries(await chrome.storage.session.get(null)).find(([key])=>key.startsWith('ftVideo.'))?.[1];return t?await chrome.tabs.sendMessage(t.tab,{op:'stats'}):null;}")
        def go(url,site=False):
            p.goto(url);p.bring_to_front()
            p.wait_for_function("document.querySelector('video')?.readyState>=2",timeout=4500)
            a=sw.evaluate("async ([u,site])=>{let t=(await chrome.tabs.query({})).find(t=>t.url===u);return await serial(()=>begin(t.id,'en',false,site));}",[url,site])
            assert a['ok'],a
            p.wait_for_timeout(320)
        def see(i):
            for _ in range(55):
                q=p.evaluate(VIEW)
                if q[:3]==[i,i,True]: return
                p.wait_for_timeout(85)
            raise Exception(('expect',i,p.evaluate(VIEW),state()))
        go(B);p.evaluate('track()')
        see(0)
        a=state();assert a['kind']=='file' and a['rows']==16 and a['futureReady']==1,a
        print('B fixture',a['rows'],'future ready',a['futureReady'],flush=True)
        p.evaluate("history.pushState({},'',location.pathname+'?t=0');track()");p.wait_for_timeout(240)
        assert state()['tracks']==1 and state()['cache']==2
        p.evaluate("window.silence=true;v.currentTime=16.2");p.wait_for_timeout(1250)
        assert not p.evaluate(VIEW)[2] and sw.evaluate('ncalls')==1,state()
        p.evaluate('window.silence=false;v.currentTime=0.4');see(0)
        print('track redelivery dedup + disabled subtitles halt',flush=True)
        p.evaluate('v.currentTime=2.22');see(1)
        assert sw.evaluate('ncalls')==1
        p.wait_for_timeout(1600)
        sw.evaluate('lag=850')
        p.evaluate('v.currentTime=20.2')
        p.wait_for_function('v.seeking===false')
        for _ in range(60):
            if sw.evaluate('ncalls')>1:break
            p.wait_for_timeout(50)
        assert sw.evaluate('ncalls')==2
        p.evaluate('v.currentTime=2.2');see(1)
        p.wait_for_timeout(1100);see(1)
        assert state()['moved']==1,state()
        print('late reply ignored for display, rewind reused cache',flush=True)
        p.evaluate('v.currentTime=5.91');p.wait_for_timeout(250)
        assert not p.evaluate(VIEW)[2]
        p.evaluate("history.pushState({},'',location.pathname+'?p=2')");p.wait_for_timeout(620)
        assert not p.evaluate(VIEW)[4] and state() is None
        print('gap + part switch cleared',flush=True)
        sw.evaluate('lag=100')
        go(Y);p.evaluate('panel()');see(0)
        assert state()['kind']=='panel'
        p.evaluate('document.querySelectorAll("transcript-segment-view-model").forEach(e=>e.replaceWith(e.cloneNode(true)))')
        p.wait_for_timeout(600)
        assert state()['tracks']==1 and state()['cache']==4
        p.evaluate('v.currentTime=1.0;v.playbackRate=2;v.play()')
        p.wait_for_timeout(1750);p.evaluate('v.pause()')
        x=p.evaluate(VIEW)
        assert x[0]==x[1]==x[3]//2000 and x[2],x
        print('YT panel fixture + 2x',x[:4],flush=True)
        sw.evaluate('bad=true')
        p.evaluate('v.currentTime=26.15')
        for _ in range(60):
            if state().get('error'):break
            p.wait_for_timeout(100)
        assert state()['error']=='charged-format' and not p.evaluate(VIEW)[2],state()
        count=sw.evaluate('ncalls');p.wait_for_timeout(1700)
        assert sw.evaluate('ncalls')==count
        print('format halted without retry',flush=True)
        sw.evaluate('async()=>stopVideoTab((await chrome.tabs.query({active:true}))[0].id)');go(B);p.evaluate("window.silence=true;document.querySelector('span').textContent=''")
        p.wait_for_timeout(3100)
        assert sw.evaluate('ncalls')==count and not p.evaluate(VIEW)[2]
        print('no captions zero requests',flush=True)
        sw.evaluate('bad=false')
        p.evaluate("window.silence=false;v.currentTime=3.2")
        see(1)
        assert state()['kind']=='line' and sw.evaluate('ncalls')==count+1
        print('current-line fallback single request',flush=True)
        p.evaluate('window.freeze=true;v.currentTime=12.3')
        p.wait_for_timeout(1250)
        assert not p.evaluate(VIEW)[2] and sw.evaluate('ncalls')==count+1
        print('held old native line after seek never repainted',flush=True)
        p.evaluate("""() => {
            const b=document.createElement('span');b.className='bpx-player-ctrl-subtitle-close-switch bpx-state-active';document.body.append(b);
            const tr=v.addTextTrack('subtitles','en','en');tr.addCue(new VTTCue(12,14,'Demo line 6'));tr.mode='showing';
        }""")
        p.wait_for_timeout(1250)
        assert state()['kind']=='native' and not p.evaluate(VIEW)[2] and sw.evaluate('ncalls')==count+1
        print('native TextTrack with disabled player controls zero send',flush=True)
        assert sw.evaluate('fixtureLogout()')['ok']
        assert not p.evaluate(VIEW)[4]
        assert sw.evaluate('fixtureLogin()')
        count=sw.evaluate('ncalls')
        go(T,True);see(0)
        p.evaluate('v.currentTime=2.6');p.wait_for_timeout(600)
        assert p.evaluate(VIEW)[:3]==[0,1,True] and state()['targetRows']==3,state()
        assert sw.evaluate('ncalls')==count
        p.evaluate("history.pushState({},'',location.pathname.slice(0,-1)+'0')")
        p.wait_for_timeout(450)
        assert state() is None and not p.evaluate(VIEW)[4]
        print('TT nonmatching cue counts, 0 translation calls in pair mode, switch clears',flush=True)
        assert sw.evaluate(MOCK)
        go(T);see(0)
        assert sw.evaluate('ncalls')==1
        p.evaluate('v.currentTime=5.5');see(1)
        assert sw.evaluate('ncalls')==1
        print('TT FT mode prefetch and seek cache',flush=True)
        assert sw.evaluate('fixtureLogout()')['ok']
        keys=sw.evaluate("async()=>[Object.keys(await chrome.storage.local.get(null)),Object.keys(await chrome.storage.session.get(null))]")
        assert keys[0]==['installation'] and set(keys[1])<=set(['nextAt']),keys
        assert not err,err
        print('logout storage keys',keys,'pass',flush=True)
    finally: ctx.close()
if __name__=='__main__':
    with sync_playwright() as pw:run(pw)
