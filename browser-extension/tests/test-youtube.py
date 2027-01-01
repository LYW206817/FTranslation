"""Run YouTube's normal FT player controls with numbered, locally generated subtitles."""
import argparse
import importlib.util
import json
import tempfile
from pathlib import Path
from urllib.parse import parse_qs, urlsplit

from playwright.sync_api import Error

spec = importlib.util.spec_from_file_location('auto', Path(__file__).with_name('test-autoload.py'))
auto = importlib.util.module_from_spec(spec)
spec.loader.exec_module(auto)
d, fx = auto.d, auto.fx


class YouTube(auto.Audit):
    def __init__(self, ctx, scenario):
        super().__init__(ctx, False)
        self.engine = 'microsoft'
        self.scenario = scenario
        self.track_reads = []
        self.rejected = []
        self.held = None

    def route(self, route):
        request = route.request
        url = urlsplit(request.url)
        params = parse_qs(url.query)
        if url.path == '/api/timedtext' and self.scenario == 'locale':
            locale = params['lang'][0]
            self.track_reads.append(locale)
            number = 501 if locale == 'zh' else 701
            events = [
                dict(tStartMs=2000*i, dDurationMs=1800, segs=[dict(utf8=f'此處是測試隔間 {i+number}')])
                for i in range(12)
            ]
            return route.fulfill(json={'events': events})
        if url.hostname == d.HOSTS['microsoft']:
            lines = self.read(request)
            numbers = [int(d.re.search(r'\d+', line).group()) for line in lines]
            if self.scenario == 'ad' and self.held is None:
                self.held = route
                return
            if self.scenario == 'batch' and not self.rejected and len(lines) >= 3:
                self.rejected.append([413, len(lines)])
                return route.fulfill(status=413, body='')
            if self.scenario == 'batch' and numbers == [103]:
                self.rejected.append([422, 1])
                return route.fulfill(status=422, body='')
            to = params['to'][0]
            def output(number):
                if self.scenario == 'batch' and number == 103:
                    return {'translations': []}
                text = f'Test cabin {number}' if to == 'en' else f'測試翻譯 {number}'
                return {'translations': [dict(text=text, to=to)]}
            return route.fulfill(json=[output(number) for number in numbers])
        return super().route(route)


def run(ctx, page, sw, audit, scenario):
    auto.prepare(page)
    auto.metadata(page)
    ctl = auto.ui.Controls(ctx, page)
    if scenario == 'locale':
        page.evaluate("""async url => {
          const r = await fetch(url);
          await r.text();
          const catalog = player.getPlayerResponse().captions.playerCaptionsTracklistRenderer;
          catalog.captionTracks = [{languageCode:'zh',baseUrl:url.replace('zh-TW','zh')}];
          player.getAudioTrack = () => ({languageCode:'zh'});
        }""", auto.YT.replace('lang=en', 'lang=zh-TW'))
        page.wait_for_function("""() => performance.getEntriesByType('resource').some(e =>
          e.name.includes('lang=zh-TW') && e.responseStatus===200 && e.decodedBodySize>0)""")
    page.evaluate('v.playbackRate=0')
    ctl.click('open')
    ctl.click('start')
    page.evaluate('v.play()')

    def info():
        return d.info(sw)

    def wait(fn, label):
        d.tick(page, fn, label, 5500)

    def pair(number):
        return page.evaluate("""number => {
          const root=document.querySelector('[data-ft-bilingual][data-show]')?.shadowRoot;
          return ['.src','.out'].every(s=>root?.querySelector(s)?.textContent.includes(String(number)));
        }""", number)

    def seek(time):
        page.evaluate('time => { v.currentTime=time; }', time)
        page.wait_for_function('!v.seeking')

    result = {'scenario': scenario}
    if scenario == 'locale':
        wait(lambda: pair(501) or pair(701), 'Chinese source and English translation')
        assert pair(501) and audit.track_reads == ['zh-TW', 'zh'], audit.track_reads
        result.update(trackReads=audit.track_reads, correctlyPaired=1)
    elif scenario == 'batch':
        wait(lambda: pair(101), 'first line recovers after HTTP 413')
        seek(4.25)
        wait(lambda: info().get('unusable') == 1, 'individual failure is bounded')
        assert [422, 1] in audit.rejected
        assert not pair(103) and info()['unusable'] == 1
        seek(10.25)
        wait(lambda: pair(106), 'subsequent line survives rejection')
        seek(22.25)
        wait(lambda: pair(112), 'last line survives rejection')
        wait(lambda: not info().get('busy'), 'settle previous request')
        sent_first=sum(group.count(0) for group in audit.sequences)
        seek(0.25)
        wait(lambda: pair(101), 'replay after final line')
        page.wait_for_timeout(530)
        first_resends=sum(group.count(0) for group in audit.sequences)-sent_first
        assert first_resends==0
        result.update(rejected=audit.rejected, unusable=info()['unusable'],
                      correctlyPaired=3, firstCueResendsOnReplay=first_resends)
    else:
        if scenario == 'ad':
            wait(lambda: audit.held is not None, 'first request pending')
            page.evaluate("player.classList.add('ad-interrupting')")
            wait(lambda: info().get('availability') == 'ad', 'ad entered')
            wait(lambda: info().get('cancelled', 0) == 1, 'ad cancels pending request')
            try:
                audit.held.fulfill(json=[{'translations': [{'text': '上一段測試譯文', 'to': 'zh-Hans'}]}] * 8)
            except Error:
                pass
            result['cancelled'] = 1
        else:
            wait(lambda: pair(101), 'before picture-in-picture')
            actual = page.evaluate("""async () => {
              try {await v.requestPictureInPicture();return document.pictureInPictureElement===v;}
              catch {return false;}
            }""")
            if not actual:
                page.evaluate("""() => {
                  Object.defineProperty(document,'pictureInPictureElement',{configurable:true,value:v});
                  v.dispatchEvent(new Event('enterpictureinpicture'));
                }""")
            wait(lambda: info().get('availability') == 'pip', 'picture-in-picture entered')
            result['nativePiP'] = actual
        count = len(audit.calls)
        seek(22.25)
        page.wait_for_timeout(550)
        assert len(audit.calls) == count and not info()['visible'] and info()['rows'] == 12
        result['batchesWhilePaused'] = len(audit.calls) - count
        if scenario == 'ad':
            page.evaluate("player.classList.remove('ad-interrupting')")
        elif result['nativePiP']:
            page.evaluate('document.exitPictureInPicture()')
        else:
            page.evaluate("""() => {
              delete document.pictureInPictureElement;
              v.dispatchEvent(new Event('leavepictureinpicture'));
            }""")
        wait(lambda: pair(112), 'resume on final cue')
        assert audit.tracks == ['y'] and not info()['error'], info()
        result['correctlyPaired'] = 1
        if scenario=='pip':
            sent_first=sum(group.count(0) for group in audit.sequences)
            seek(0.25)
            wait(lambda: pair(101), 'pre-PiP cue stays cached')
            assert sum(group.count(0) for group in audit.sequences)==sent_first
            result['cacheHitAfterPiP']=True

    page.evaluate('v.pause()')
    wait(lambda: not info().get('busy'), 'settle last batch')
    counted = sw.evaluate("async()=> (Object.entries(await chrome.storage.session.get(null)).find(([key])=>key.startsWith('ftVideo.'))?.[1]).sent")
    sent = sum(call['chars'] for call in audit.calls)
    assert counted == sent and not (audit.ft or audit.breach or audit.other or audit.blocked), audit.totals()
    result.update(batches=len(audit.calls), sent=sent, authorized=counted, ft=audit.ft)
    ctl.click('open')
    ctl.click('stop')
    assert d.empty(page, sw)
    print(json.dumps(result), flush=True)


def main():
    choices = ('locale', 'batch', 'ad', 'pip')
    parser = argparse.ArgumentParser()
    parser.add_argument('--only', choices=choices)
    options = parser.parse_args()
    with d.sync_playwright() as pw:
        for scenario in (options.only,) if options.only else choices:
            with tempfile.TemporaryDirectory(prefix='ft-youtube-') as profile:
                args = ['--mute-audio', '--enable-unsafe-extension-debugging',
                        '--host-resolver-rules=MAP * ~NOTFOUND', '--no-first-run']
                ctx = pw.chromium.launch_persistent_context(profile, channel='chrome', headless=True,
                    ignore_default_args=['--disable-extensions'], args=args)
                try:
                    cdp = ctx.browser.new_browser_cdp_session()
                    cdp.send('Extensions.loadUnpacked', {'path': d.EXT})
                    cdp.detach()
                    sw = ctx.service_workers[0] if ctx.service_workers else ctx.wait_for_event('serviceworker')
                    import account_fixture
                    account_fixture.sign_in(ctx, sw)
                    run(ctx, ctx.new_page(), sw, YouTube(ctx, scenario), scenario)
                finally:
                    ctx.close()


if __name__ == '__main__':
    main()
