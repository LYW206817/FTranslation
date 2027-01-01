"""Chrome MV3 multilingual video routes with self-made captions and mocked translation."""
import importlib.util
import json
from pathlib import Path
from urllib.parse import parse_qs, urlsplit


def load(name, file):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name(file))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


public = load('video_language_public', 'test-public.py')
controls = load('video_language_controls', 'test-controls.py')
popups = load('video_language_popup', 'test-popup.py')
d = public.d
source = '庭の窓をゆっくり開けてください。'
online_caption = 'Ouvrez lentement la fenêtre du jardin.'
platform_caption = '정원의 창문을 천천히 열어 주세요.'
youtube_caption = 'Ouvrez la fenêtre donnant sur le jardin.'
live_caption = "Bonjour, je suis arrivé."
live_translation = 'Buongiorno, sono arrivato.'
portuguese = 'Abra devagar a janela que dá para o jardim.'
traditional = '請慢慢打開通往花園的窗戶。'
arabic = 'افتح النافذة المؤدية إلى الحديقة ببطء.'
breton = 'Ur prenestr zo er jardin.'
luganda = 'Oluggi lw’ennimiro lugule.'


def tiktok_fixture(video_id, from_tag, to_tag, text):
    original_id = d.fx.T.rsplit('/',1)[1]
    body = d.fx.tik().replace(original_id,video_id)
    body = body.replace('/tos/en','/tos/'+from_tag).replace('/tos/zh','/tos/'+to_tag)
    body = body.replace('"languageCode": "en"','"languageCode": "'+from_tag+'"')
    body = body.replace('"languageCode": "zh-Hans"','"languageCode": "'+to_tag+'"')
    return d.fx.T.replace(original_id,video_id),d.fx.with_tiktok_native(body,[(0,29,text)])


def choose(player, name, code):
    player.click(name)
    if name in ('source', 'target'):
        assert player.inspect(name, "this.getAttribute('aria-expanded')==='true'")
        player.page.keyboard.insert_text(code)
        player.page.keyboard.press('Enter')
        assert player.inspect(name, 'this.value') == code
        return
    assert player.inspect(name, "this.matches(':open')")
    center = player.inspect(name, f"""(()=>{{
      const option=[...this.options].find(item=>item.value==='{code}'&&!item.disabled);
      if(!option)return null;
      option.scrollIntoView({{block:'nearest'}});
      const rect=option.getBoundingClientRect();
      return [rect.x+rect.width/2,rect.y+rect.height/2];
    }})()""")
    assert center, (name, code)
    player.page.mouse.click(*center)
    assert player.inspect(name, 'this.value') == code


def main():
    with public.session() as (ctx, worker, audit):
        audit.engine = 'microsoft'
        bodies = []
        page = ctx.pages[0]
        tiktok = d.fx.tik().replace('/tos/en', '/tos/ja').replace('/tos/zh', '/tos/ko')
        tiktok = tiktok.replace('"languageCode": "en"', '"languageCode": "ja"')
        tiktok = tiktok.replace('"languageCode": "zh-Hans"', '"languageCode": "ko"')
        tiktok = d.fx.with_tiktok_native(tiktok,[(0,29,source)])
        platform_page, platform_video = tiktok_fixture('1234567890123456790','br','lug',breton)
        alias_page, alias_video = tiktok_fixture('1234567890123456791','lg','fr',luganda)
        timed = 'https://www.youtube.com/api/timedtext?v=sampleFT123&lang='
        metadata = {'videoDetails':{'videoId':'sampleFT123','defaultAudioLanguage':'ja'},'captions':{
            'playerCaptionsTracklistRenderer':{'captionTracks':[
                {'baseUrl':timed+lang,'languageCode':lang} for lang in ['ja','fr']
            ]}
        }}
        youtube = d.fx.fixture('y')+'<script>window.ytInitialPlayerResponse='+json.dumps(metadata)+'</script>'
        visible_only = d.fx.fixture('y').replace("'Demo line '+i", json.dumps(live_caption))
        regional_page = d.fx.Y.replace('sampleFT123','sampleFT125')
        regional_timed = timed.replace('sampleFT123','sampleFT125')
        regional_metadata = {'videoDetails':{'videoId':'sampleFT125','defaultAudioLanguage':'pt_PT'},'captions':{
            'playerCaptionsTracklistRenderer':{'captionTracks':[
                {'baseUrl':regional_timed+lang,'languageCode':lang} for lang in ['pt-BR','pt-PT','zh-Hant']
            ]}
        }}
        regional_video = d.fx.fixture('y').replace('sampleFT123','sampleFT125')
        regional_video += '<script>window.ytInitialPlayerResponse='+json.dumps(regional_metadata)+'</script>'

        def route(r):
            url = urlsplit(r.request.url)
            if r.request.url == d.fx.T:
                return r.fulfill(content_type='text/html', body=tiktok)
            if r.request.url == platform_page:
                return r.fulfill(content_type='text/html', body=platform_video)
            if r.request.url == alias_page:
                return r.fulfill(content_type='text/html', body=alias_video)
            if r.request.url == d.fx.Y:
                return r.fulfill(content_type='text/html', body=youtube)
            if r.request.url == d.Y2:
                return r.fulfill(content_type='text/html', body=visible_only)
            if r.request.url == regional_page:
                return r.fulfill(content_type='text/html', body=regional_video)
            if r.request.url.startswith(regional_timed):
                captions = {'pt-BR':'Abra a janela com calma.', 'pt-PT':portuguese, 'zh-Hant':traditional}
                text = captions[parse_qs(url.query)['lang'][0]]
                return r.fulfill(json={'events':[{'tStartMs':0,'dDurationMs':9000,'segs':[{'utf8':text}]}]})
            if r.request.url.startswith(timed):
                text = source if url.query.endswith('ja') else youtube_caption
                return r.fulfill(json={'events':[{'tStartMs':0,'dDurationMs':9000,'segs':[{'utf8':text}]}]})
            if url.hostname == 'v10-webapp.tiktok.com':
                lang=url.path.rsplit('/',1)[1]
                text={'ja':source,'ko':platform_caption,'br':breton,'lug':luganda,'lg':luganda,'fr':''}[lang]
                return r.fulfill(content_type='text/vtt', headers={'Access-Control-Allow-Origin': '*'},
                                 body=f'WEBVTT\n\n00:00.000 --> 00:29.000\n{text}\n')
            if url.hostname == 'edge.microsoft.com':
                params = parse_qs(url.query)
                bodies.append((params.get('from'), params.get('to'), r.request.post_data_json))
                if params.get('to')==['it']:
                    result, dest = live_translation,'it'
                elif params.get('to')==['ar']:
                    result, dest = arabic,'ar'
                else:
                    result, dest = online_caption,'fr'
                return r.fulfill(json=[{'translations': [{'text': result, 'to': dest}]}])
            return d.fx.serve(r)

        def output():
            return page.evaluate("""()=>document.querySelector('[data-ft-bilingual][data-show]')
                ?.shadowRoot.querySelector('.out')?.textContent||''""")

        def settled_pair(target, text):
            d.tick(page, lambda: d.info(worker).get('source') == 'ja' and d.info(worker).get('target') == target,
                   'Japanese track and explicit target')
            d.tick(page, lambda: output() == text, 'correct subtitle on screen')

        ctx.route('**/*', route)
        page.goto(d.fx.T)
        page.bring_to_front()
        page.evaluate('v.play()')
        player = controls.Controls(ctx, page)
        d.tick(page, lambda:player.visible('open'), 'player entry')
        player.click('open')
        choose(player, 'target', 'fr')
        player.click('always')
        player.click('start')
        settled_pair('fr', online_caption)
        assert bodies == [(['ja'], ['fr'], [source])], bodies
        saved = worker.evaluate("async()=> (await chrome.storage.local.get(siteKey('t')))[siteKey('t')]")
        assert saved.pop('ruleRevision') and saved == {
            'source':'auto','provider':'microsoft','display':'dual','target':'fr'
        }

        page.reload()
        page.evaluate('v.play()')
        settled_pair('fr', online_caption)
        assert bodies == [(['ja'], ['fr'], [source])]*2, bodies
        player.click('open')
        player.click('stop')
        d.tick(page, lambda: not d.status(worker)['running'] and not d.status(worker)['armed'], 'site rule cleared')

        player.click('open')
        choose(player, 'target', 'ko')
        choose(player, 'provider', 'pair')
        player.click('start')
        settled_pair('ko', platform_caption)
        assert len(bodies) == 2 and d.info(worker).get('site')
        player.click('quick')
        d.tick(page, lambda:not d.status(worker)['running'], 'platform subtitles cleared')

        worker.evaluate("()=>chrome.storage.local.set({ftVideoLanguages:{source:'ja',target:'fr'}})")
        player.click('quick')
        settled_pair('fr', online_caption)
        assert bodies == [(['ja'], ['fr'], [source])]*3, bodies

        page.goto(d.fx.Y)
        page.evaluate('v.play()')
        d.tick(page, lambda:player.visible('quick') and not d.status(worker)['running'], 'YouTube player opened')
        player.click('quick')
        settled_pair('fr', youtube_caption)
        assert len(bodies) == 3 and d.info(worker).get('platformRows') == 1

        worker.evaluate("()=>chrome.storage.local.set({ftVideoLanguages:{source:'auto',target:'it'}})")
        page.goto(d.Y2)
        page.evaluate('v.play()')
        d.tick(page, lambda:player.visible('quick') and not d.status(worker)['running'], 'DOM-only player opened')
        player.click('quick')
        d.tick(page, lambda:output()==live_translation, 'provider detects Latin origin without metadata')
        assert bodies[-1] == (None, ['it'], [live_caption]), bodies

        worker.evaluate("()=>chrome.storage.local.set({ftVideoLanguages:{source:'auto',target:'zh-Hant'}})")
        page.goto(regional_page)
        page.evaluate('v.play()')
        d.tick(page, lambda:player.visible('quick') and not d.status(worker)['running'], 'regional player opened')
        previous_calls = len(bodies)
        player.click('quick')
        d.tick(page, lambda:output()==traditional, 'exact Portuguese and traditional Chinese platform tracks')
        assert d.info(worker).get('source')=='pt-PT' and d.info(worker).get('target')=='zh-Hant'
        assert d.info(worker).get('platformRows')==1 and len(bodies)==previous_calls
        player.click('quick')
        d.tick(page, lambda:not d.status(worker)['running'], 'regional tracks cleared')

        player.click('open')
        assert player.inspect('target', 'this.options.length')>100
        choose(player, 'target', 'es-MX')
        choose(player, 'provider', 'google')
        assert player.inspect('target', "this.value===''&&![...this.options].some(o=>o.value==='es-MX')")
        assert player.inspect('target', "this.options.length>240&&[...this.options].some(o=>o.value==='aa')")
        choose(player, 'provider', 'microsoft')
        assert player.inspect('target', "![...this.options].some(o=>o.value==='aa')")
        choose(player, 'target', 'ar')
        page.evaluate('v.currentTime=0')
        player.click('start')
        d.tick(page, lambda:output()==arabic, 'Microsoft translates the exact Portuguese variant to Arabic')
        assert bodies[-1] == (['pt-PT'], ['ar'], [portuguese]), bodies
        assert page.evaluate("()=>getComputedStyle(document.querySelector('[data-ft-bilingual]').shadowRoot.querySelector('.out')).direction")=='rtl'

        player.click('quick')
        d.tick(page, lambda:not d.status(worker)['running'], 'Arabic subtitles cleared')
        worker.evaluate("()=>chrome.storage.local.set({ftVideoLanguages:{source:'aa',target:'ar'}})")
        previous_calls = len(bodies)
        player.click('quick')
        d.tick(page, lambda:player.visible('start'), 'unsupported saved pair opens player settings')
        assert not d.status(worker)['running'] and len(bodies)==previous_calls

        worker.evaluate("()=>chrome.storage.local.set({ftVideoLanguages:{source:'lug',target:'fr'}})")
        page.goto(platform_page)
        page.bring_to_front()
        page.evaluate('v.play()')
        pop = public.popup(ctx,page,worker)
        popups.settled(pop)
        popups.click(pop,'#videoOptions summary')
        assert pop.eval("""provider('video')==='microsoft' && $('videoDirection').value==='lg' &&
                          $('videoDirection').querySelector('[value=br]').hidden""")
        popups.click(pop,'#videoService')
        popups.click(pop,'#videoService option[value=pair]')
        popups.wait(pop,"$('videoService').value==='pair' && !$('videoDirection').querySelector('[value=br]').hidden",'platform language picker initialized')
        popups.language_search(pop,'#videoDirection','布列塔尼语','布列塔尼语',commit=True)
        popups.language_search(pop,'#videoTarget','lug','卢干达语',commit=True)
        assert pop.eval("$('videoDirection').value==='br' && $('videoTarget').value==='lg' && $('autoRow').hidden")
        popups.click(pop,'#videoMode')
        popups.settled(pop)
        d.tick(page,lambda:output()==luganda,'popup uses platform tracks outside Microsoft inventory')
        assert d.info(worker).get('site') and len(bodies)==previous_calls
        assert worker.evaluate("async()=>(await chrome.storage.local.get('ftVideoLanguages')).ftVideoLanguages") == {
            'source':'lug','target':'fr'
        }
        pop.close()
        player.click('quick')
        d.tick(page,lambda:not d.status(worker)['running'],'platform tracks cleared before checking legacy preference')

        page.goto(alias_page)
        page.evaluate('v.play()')
        d.tick(page,lambda:player.visible('quick'),'Luganda player opened')
        player.click('quick')
        d.tick(page,lambda:output()==online_caption,'Luganda track with the standard code matches the saved alias')
        assert d.info(worker).get('source')=='lg'
        assert bodies[-1]==(['lug'],['fr'],[luganda]),bodies
        assert not audit.ft and not audit.violation
        print('Video languages: provider filtering, regional variants, Arabic RTL, site rules, popup platform pair and legacy Luganda alias', flush=True)


if __name__ == '__main__':
    main()
