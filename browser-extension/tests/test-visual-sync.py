"""Headless Chrome MV3 with a synthetic video containing actual burned-in text."""
import importlib.util
import json
from pathlib import Path
import re
import shutil
import tempfile

import cv2
import numpy as np
from PIL import Image, ImageDraw, ImageFont


BASE = Path(__file__).resolve().parent


def load(name, file):
    spec = importlib.util.spec_from_file_location(name, BASE / file)
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


public = load('visual_public', 'test-public.py')
popup_controls = load('visual_popup_controls', 'test-popup.py')
d = public.d
FIRST = 'Please open the green door.'
SECOND = 'The small room is ready.'
TRANSLATIONS = {FIRST: '请打开绿门。', SECOND: '小房间已经准备好了。'}
PERMISSIONS = ['tabCapture', 'offscreen']


def synthetic_media(folder):
    size = (640, 360)
    font = ImageFont.truetype('arial.ttf', 32)
    shown = ['', 'Please open', FIRST, 'Unrelated words on screen.']
    path = folder / 'synthetic.webm'
    frames = []
    for text in shown:
        image = Image.new('RGB', size, '#18242d')
        ImageDraw.Draw(image).text((320, 278), text, font=font, fill='white', anchor='mm')
        frames.append(cv2.cvtColor(np.asarray(image), cv2.COLOR_RGB2BGR))
    writer = cv2.VideoWriter(str(path), cv2.VideoWriter_fourcc(*'VP80'), 12, size)
    assert writer.isOpened()
    try:
        index = 0
        for seconds, frame in zip([3, 3, 4, 12], frames):
            for _ in range(seconds * 12):
                picture = frame.copy()
                # Keep the compositor producing frames independently of the static subtitle line.
                cv2.circle(picture, (60+index % 360, 70), 18, (120, 180, 100), -1)
                writer.write(picture)
                index += 1
    finally:
        writer.release()
    return path.read_bytes()


def fixture(folder):
    root = folder / 'extension'
    shutil.copytree(d.EXT, root)
    manifest = root / 'manifest.json'
    data = json.loads(manifest.read_text(encoding='utf-8-sig'))
    assert set(data['optional_permissions']) == set(PERMISSIONS)
    # Native permission confirmation is outside the headless popup. Promote the
    # permissions only in this disposable copy. The real toolbar click and tab stream still run.
    data['permissions'].extend(data.pop('optional_permissions'))
    manifest.write_text(json.dumps(data, ensure_ascii=False), encoding='utf-8')
    return root


def run(ctx, worker, audit, media):
    sent = []
    audit.engine = 'microsoft'
    scene = d.fx.tik().replace('width:700px', 'width:min(700px,100%);margin:24px auto')
    track = f'WEBVTT\n\n00:00.000 --> 00:09.900\n{FIRST}\n\n00:10.000 --> 00:21.900\n{SECOND}\n'

    def route(request):
        url = request.request.url
        if url == d.fx.T:
            return request.fulfill(content_type='text/html', body=scene)
        if url.endswith('/local.webm'):
            bounds = re.match(r'bytes=(\d+)-(\d*)', request.request.headers.get('range', ''))
            if bounds:
                begin = int(bounds[1])
                end = min(len(media) - 1, int(bounds[2])) if bounds[2] else len(media) - 1
                return request.fulfill(status=206, content_type='video/webm', body=media[begin:end + 1],
                                       headers={'Content-Range': f'bytes {begin}-{end}/{len(media)}', 'Accept-Ranges': 'bytes'})
            return request.fulfill(content_type='video/webm', body=media, headers={'Accept-Ranges': 'bytes'})
        if url.startswith('https://v10-webapp.tiktok.com/demo/video/tos/'):
            return request.fulfill(content_type='text/vtt', body=track if url.endswith('/en') else 'WEBVTT\n\n',
                                   headers={'Access-Control-Allow-Origin': '*'})
        if url.startswith('https://edge.microsoft.com/translate/') and request.request.service_worker:
            lines = request.request.post_data_json
            assert all(line in TRANSLATIONS for line in lines)
            sent.extend(lines)
            return request.fulfill(json=[{'translations': [{'text': TRANSLATIONS[line], 'to': 'zh-Hans'}]} for line in lines])
        if url.startswith('chrome-extension://'):
            return request.continue_()
        return request.abort()

    ctx.route('**/*', route)
    page = ctx.pages[0]
    page.goto(d.fx.T)
    page.bring_to_front()
    page.wait_for_function('v.readyState>=2', timeout=5000)

    def overlay():
        return page.evaluate("""()=>document.querySelector('[data-ft-bilingual][data-show]')
            ?.shadowRoot.querySelector('.out').textContent||''""")

    def offscreen_count():
        return worker.evaluate("""async()=> (await chrome.runtime.getContexts({contextTypes:['OFFSCREEN_DOCUMENT']})).length""")

    def seek(at):
        page.evaluate('at=>{v.pause();v.currentTime=at}', at)
        page.wait_for_function('at=>!v.seeking && Math.abs(v.currentTime-at)<0.1', arg=at)

    def deny_reveal(ms):
        start = page.evaluate('performance.now()')
        while page.evaluate('performance.now()') - start < ms:
            assert not page.locator('[data-ft-bilingual][data-show]').count(), 'a timed caption leaked before confirmation'
            page.wait_for_timeout(65)

    popup = public.popup(ctx, page, worker)
    popup_controls.click(popup, '#videoMode')
    d.tick(page, lambda:d.info(worker).get('active'), 'ordinary subtitles running')
    popup.close()
    assert offscreen_count() == 0
    page.evaluate('v.play()')
    d.tick(page, lambda:overlay()==TRANSLATIONS[FIRST] and sent.count(SECOND)==1,
           'official subtitle track renders automatically without visible native captions or capture')
    assert not d.info(worker).get('tiktokCuePending') and offscreen_count() == 0
    seek(11.5)
    d.tick(page, lambda:overlay()==TRANSLATIONS[SECOND], 'ordinary mode follows the official track after seeking')
    page.evaluate("""()=>{
      const caption=document.createElement('div');caption.dataset.e2e='video-closed-caption';
      caption.style='position:absolute;top:73%;left:25%;background:black;color:white;font-size:32px';
      caption.innerHTML='Please open <span style="opacity:0">the green door.</span>';
      v.closest('section').append(caption);
    }""")
    seek(4)
    d.tick(page, lambda:d.info(worker).get('tiktokCuePending') and not overlay(), 'a partial native cue takes precedence over the track clock')
    deny_reveal(350)
    native_caption = page.locator('[data-e2e="video-closed-caption"]')
    native_caption.evaluate("""node=>{
      node.innerHTML='<span style="display:block;width:180px;overflow:hidden;white-space:nowrap">'
        +'Please open <span>the green door.</span></span>';
    }""")
    clip = native_caption.locator(':scope > span')
    assert clip.evaluate('node=>node.scrollWidth>node.clientWidth+150'), 'fixture clips the end of the cue'
    deny_reveal(350)
    clip.evaluate("node=>node.style.width='auto'")
    d.tick(page,lambda:overlay()==TRANSLATIONS[FIRST], 'the complete visible native cue releases the cached result')
    assert page.locator('[data-ft-bilingual][data-show] .src').evaluate('node=>!node.hidden')
    clip.locator('span').evaluate("node=>node.textContent='the green'")
    d.tick(page,lambda:d.info(worker).get('tiktokCuePending') and not overlay(), 'edited native cue invalidates the hidden source proof')
    deny_reveal(350)
    clip.locator('span').evaluate("node=>node.textContent='the green door.'")

    native_caption.evaluate("""node=>{
      window.nativeCaptionFixture=node;node.remove();
      const track=window.browserCaptionFixture=v.addTextTrack('captions','Fixture','en');
      track.mode='hidden';
      track.addCue(new VTTCue(0,9.9,'Please open the green door.'));
    }""")
    d.tick(page,lambda:page.evaluate('browserCaptionFixture.activeCues.length===1'), 'hidden native track is loaded')
    deny_reveal(350)
    page.evaluate("browserCaptionFixture.mode='showing'")
    d.tick(page,lambda:overlay()==TRANSLATIONS[FIRST], 'showing TextTrack without a DOM caption releases the cached cue')
    page.evaluate("""()=>{
      browserCaptionFixture.cues[0].text='Please open <00:05.000><b>the green door.</b>';
    }""")
    d.tick(page,lambda:not overlay() and d.info(worker).get('tiktokCuePending'), 'future words invalidate native track proof')
    deny_reveal(350)
    seek(5.5)
    d.tick(page,lambda:overlay()==TRANSLATIONS[FIRST], 'native track releases after its last inline timestamp')
    page.evaluate("browserCaptionFixture.mode='hidden'")
    d.tick(page,lambda:not overlay(), 'hidden track no longer proves visibility')
    page.evaluate("""()=>{
      browserCaptionFixture.mode='disabled';v.closest('section').append(nativeCaptionFixture);
    }""")
    assert offscreen_count() == 0
    seek(0.8)
    popup = public.popup(ctx, page, worker)
    d.tick(page, lambda:popup.eval("!$('visualTools').hidden && $('visualSync').getAttribute('aria-pressed')==='false'"),
           'opt-in visible and initially disabled')
    assert popup.press('#visualSync')
    assert offscreen_count() == 0 and not worker.evaluate('()=>!!visualGrant'), 'synthetic clicks cannot authorize capture'
    assert popup.eval("$('visualConsent').hidden")
    popup_controls.click(popup, '#visualSync')
    assert popup.eval("!$('visualConsent').hidden && $('visualHint').innerText.includes('当前标签页')")
    assert popup.press('#visualAllow')
    assert offscreen_count() == 0 and not worker.evaluate('()=>!!visualGrant'), 'opening or an untrusted confirmation cannot capture'
    popup_controls.click(popup, '#visualCancel')
    assert popup.eval("$('visualConsent').hidden && document.activeElement===$('visualSync')")
    popup_controls.click(popup, '#visualSync')
    popup_controls.click(popup, '#visualAllow')
    d.tick(page, lambda:worker.evaluate("()=>!!visualGrant?.ready") or popup.eval("!$('alert').hidden"),
           'toolbar authorizes this tab capture', 8500)
    assert worker.evaluate('()=>!!visualGrant?.ready'), popup.eval("$('alert').textContent")
    popup.close()
    d.tick(page, lambda:d.info(worker).get('visualSync') and not overlay(),'gate active before full text')
    assert offscreen_count() == 1
    assert page.locator('[data-e2e="video-closed-caption"]').evaluate('e=>getComputedStyle(e).visibility') == 'hidden'
    deny_reveal(850)
    seek(4)
    deny_reveal(950)
    seek(5.1)
    page.evaluate("""()=>{
      window.visualFirstPaint=null;
      new MutationObserver(()=>{
        if(visualFirstPaint===null&&document.querySelector('[data-ft-bilingual][data-show]'))visualFirstPaint=v.currentTime;
      }).observe(document.querySelector('[data-ft-bilingual]'),{attributes:true,attributeFilter:['data-show']});
      return v.play();
    }""")
    d.tick(page, lambda:overlay()==TRANSLATIONS[FIRST], 'actual full burned-in text releases cached translation', 5200)
    assert 6 <= page.evaluate('visualFirstPaint') < 9.9
    seek(0.9)
    page.evaluate('v.play()')
    deny_reveal(800)
    seek(11.5)
    page.evaluate('v.play()')
    deny_reveal(1000)
    assert sent == [FIRST, SECOND]
    assert offscreen_count() == 1 and worker.evaluate('()=>!!visualGrant?.ready')

    other = ctx.new_page()
    other.bring_to_front()
    d.tick(other, lambda:offscreen_count()==0, 'switching tabs releases the media stream')
    page.bring_to_front()
    seek(6.75)
    deny_reveal(600)
    assert d.info(worker)['visualSync']
    assert not worker.evaluate('()=>!!visualGrant')
    assert native_caption.evaluate('e=>getComputedStyle(e).visibility') == 'visible', 'revoking capture restores site captions'
    popup = public.popup(ctx, page, worker)
    d.tick(page, lambda:popup.eval("!$('visualRetry').hidden"), 'explicit reauthorization is offered after a tab switch')
    popup_controls.click(popup, '#visualRetry')
    assert popup.eval("!$('visualConsent').hidden")
    popup_controls.escape(popup, 'home')
    assert popup.eval("$('visualConsent').hidden && document.activeElement===$('visualRetry')")
    assert not worker.evaluate('()=>!!visualGrant'), 'cancelled retry must leave capture stopped'
    popup_controls.click(popup, '#visualSync')
    d.tick(page, lambda:not d.info(worker).get('visualSync'), 'the user can stop the tab capture')
    popup.close()
    page.locator('[data-e2e="video-closed-caption"]').evaluate("""node=>new Promise(resolve=>{
      node.remove();requestAnimationFrame(resolve);
    })""")
    d.tick(page, lambda:overlay()==TRANSLATIONS[FIRST], 'ordinary track display resumes after ending visual sync')
    assert offscreen_count() == 0
    assert not audit.ft and not audit.violation
    storage = worker.evaluate("async()=>JSON.stringify([await chrome.storage.local.get(null),await chrome.storage.session.get(null)])")
    assert not any(line in storage for line in [FIRST, SECOND, *TRANSLATIONS.values(), 'data:image/'])
    print('TikTok: ordinary track timing, clipped captions, visible native TextTrack, local tab OCR, cached reveal and source restored', flush=True)


if __name__ == '__main__':
    with tempfile.TemporaryDirectory(prefix='ft-visual-test-') as td:
        folder = Path(td)
        media = synthetic_media(folder)
        d.EXT = str(fixture(folder))
        with public.session(native_viewport=True) as (ctx, worker, audit):
            run(ctx, worker, audit, media)
