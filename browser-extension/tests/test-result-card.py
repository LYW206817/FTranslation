"""扩展结果卡的 Chrome 实测。全部为合成网页、模拟直连，拒绝其它网络请求。"""
import argparse
import importlib.util
import json
from pathlib import Path
from urllib.parse import urlsplit

base = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location('inputs',base/'test-input.py')
inputs = importlib.util.module_from_spec(spec)
spec.loader.exec_module(inputs)
public = inputs.public
ACTION='data-ft-input-action'
READER='[data-ft-reader-tool]'
ASK='Could we move the meeting to Friday?'
ANSWER='我们能把会议改到周五吗？'
PARAGRAPHS=[
    'The first train leaves before sunrise. From the window, I watch the lights along the river go out one by one.',
    'At the last stop, the path turns toward the lake. By the time I reach the shore, the water has taken on the color of the sky.'
]
MOCK={
    ASK:ANSWER,
    ANSWER:ASK,
    PARAGRAPHS[0]:'第一班列车在日出前发车。隔着车窗，我看见河边的灯一盏盏熄灭。',
    PARAGRAPHS[1]:'到了终点，脚下的小路转向湖边。等我走到岸边，湖水已经染上了天空的颜色。'
}
PAGE="""<!doctype html><html lang="zh-CN"><meta charset="utf-8">
<style>
:root {color-scheme:light dark}
body {font:16px/1.65 "Segoe UI","Microsoft YaHei UI",sans-serif;color:light-dark(#16223b,#eceff5);
      background:light-dark(#f7f9fd,#191e27);margin:40px auto;max-width:680px;padding:0 16px}
::selection {background:light-dark(#dbe9ff,#314e75)}
p {margin:0 0 14px}
textarea,input {border:1px solid #d9e3ef;background:light-dark(white,#202635);border-radius:12px;
      padding:14px 16px;width:100%;box-sizing:border-box;resize:none;font:inherit;color:inherit}
.custom:focus {outline:3px dashed rgb(10, 100, 150)}
</style><main>"""
FIXTURES={
    '/short':f'<p id="short">{ASK}</p>',
    '/long':''.join(f'<p id="p{i}">{text}</p>' for i,text in enumerate(PARAGRAPHS)),
    '/blocked':f'<p id="p0">{ASK}</p><p translate="no">PrivateMarker</p><p id="p1">{ASK}</p>',
    '/editor':'<input id="editor" type="text" spellcheck="false">'
}


class Lab(inputs.Lab):
    def route(self,route):
        url=urlsplit(route.request.url)
        if url.hostname=='input.ft-lab.test' and url.path in FIXTURES:
            return route.fulfill(content_type='text/html;charset=UTF-8',body=PAGE+FIXTURES[url.path]+'</main></html>')
        return super().route(route)

    def release(self):
        while self.pending and not self.hold:
            route,microsoft,target=self.pending.pop(0)
            assert microsoft
            value='会議を金曜日に変更できますか？' if target=='ja' else MOCK[route.request.post_data_json[0]]
            route.fulfill(json=[{'translations':[{'text':value,'to':target}]}])

    def reading(self,path):
        page,cdp=self.fresh_page(path)
        page.set_viewport_size({'width':800,'height':660})
        self.audit.engine='microsoft'
        pop=public.popup(self.ctx,page,self.worker)
        pop.direction('en')
        assert pop.press('#lookup[aria-checked=false]')
        self.wait(page,lambda:pop.eval('!lock && !!document.querySelector("#lookup[aria-checked=true]")'),'lookup enabled')
        pop.close()
        self.wait(page,lambda:page.evaluate('document.hasFocus()'),'page active')
        return page,cdp

    def saved(self):
        return self.worker.evaluate("async()=>{const key=readingKey();return (await chrome.storage.local.get(key))[key]||[]}")


def capture(page,folder,name,height=340):
    if folder:
        page.wait_for_timeout(160)
        page.screenshot(path=str(folder/(name+'.png')),clip={
            'x':0,'y':0,'width':page.viewport_size['width'],'height':min(height,page.viewport_size['height'])})


def choose(page,multiple=False):
    page.evaluate("""multi=>{
        const first=document.querySelector(multi?'#p0':'#short').firstChild;
        const last=multi?document.querySelector('#p1').firstChild:first;
        getSelection().setBaseAndExtent(first,0,last,last.length);
    }""",multiple)
    page.keyboard.press('Shift')


def bounds(host,width=None):
    box=host.bounding_box()
    assert box and box['x']>=0 and box['y']>=0
    if width:
        assert box['width']==width,box
    size=host.page.viewport_size
    assert box['x']+box['width']<=size['width'] and box['y']+box['height']<=size['height'],box
    return box


def short(lab,shots):
    page,cdp=lab.reading('short')
    host=page.locator(READER)
    choose(page)
    trigger=host.get_by_role('button',name='翻译选中文字')
    trigger.wait_for(timeout=3000)
    assert not lab.calls
    trigger.evaluate('node=>node.click()')
    inputs.zero_delta(lab,page,0)
    capture(page,shots,'selection-trigger',182)
    trigger.click()
    lab.wait(page,lambda:host.locator('output').text_content()==ANSWER,'source to translation')
    bounds(host,420)
    for part in ('.ft-logo','.rd-voice','.rd-ribbon','.rd-target','[data-do=save]','[data-do=copy]'):
        assert host.locator(part).first.is_visible(),part
    assert not host.locator('[data-do=replace]').is_visible()
    assert host.locator('.rd-dir span').evaluate_all('els=>els.every(el=>el.scrollWidth===el.clientWidth)')
    capture(page,shots,'selection-short',284)
    host.locator('[data-do=source]').first.click()
    assert host.locator('.rd-source').inner_text()==ASK
    capture(page,shots,'selection-source',320)
    host.locator('[data-do=source]').first.click()
    save=host.locator('[data-do=save]')
    assert not lab.saved()
    save.evaluate('el=>el.click()')
    assert not lab.saved()
    save.click()
    lab.wait(page,lambda:save.get_attribute('aria-pressed')=='true','explicit favorite')
    assert [(row['text'],row['translation']) for row in lab.saved()]==[(ASK,ANSWER)]

    change=host.locator('[data-do=language]')
    change.click()
    menu=host.locator('.rd-pop')
    assert menu.is_visible()
    capture(page,shots,'selection-languages',404)
    change.click()
    assert not menu.is_visible()
    change.click()
    page.keyboard.press('Escape')
    assert not menu.is_visible() and host.is_visible()
    lab.hold=True
    change.click()
    page.keyboard.press('ArrowDown')
    page.keyboard.press('Enter')
    lab.wait(page,lambda:len(lab.pending)==1,'translation loading')
    assert not save.is_visible() and save.get_attribute('aria-pressed')=='false'
    lab.pending.pop(0)[0].fulfill(json=[])
    lab.wait(page,lambda:host.locator('[data-do=retry]').is_visible(),'target failure')
    assert not save.is_visible() and save.get_attribute('aria-pressed')=='false'
    lab.hold=False
    host.locator('[data-do=retry]').click()
    lab.wait(page,lambda:host.locator('output[lang=ja]').count()==1,'temporary target')
    assert save.get_attribute('aria-pressed')=='false'
    assert [r['target'] for r in lab.calls]==['zh-Hans','ja','ja']
    change.click()
    host.locator('[data-lang=zh]').click()
    lab.wait(page,lambda:host.locator('output').text_content()==ANSWER,'original cache')
    lab.wait(page,lambda:save.get_attribute('aria-pressed')=='true','original favorite')
    save.click()
    lab.wait(page,lambda:save.get_attribute('aria-pressed')=='false','remove favorite')
    assert not lab.saved()
    inputs.zero_delta(lab,page,3)
    page.emulate_media(color_scheme='dark')
    capture(page,shots,'selection-dark',284)
    page.set_viewport_size({'width':320,'height':370})
    bounds(host)
    assert host.locator('.rd-head').evaluate('el=>el.scrollWidth<=el.clientWidth')
    capture(page,shots,'selection-narrow',370)
    page.keyboard.press('Escape')
    assert not host.count()
    page.close()


def compare(lab,shots):
    page,_=lab.reading('blocked')
    choose(page,True)
    assert not page.locator(READER).count()
    inputs.zero_delta(lab,page,3)
    page.close()
    page,_=lab.reading('long')
    choose(page,True)
    host=page.locator(READER)
    host.get_by_role('button',name='翻译选中文字').click(timeout=3000)
    lab.wait(page,lambda:host.locator('[data-do=dual]').is_visible(),'long reading')
    assert [row['text'] for row in lab.calls[3:]]==PARAGRAPHS
    bounds(host,544)
    host.locator('[data-do=dual]').click()
    rows=host.locator('.rd-pair').evaluate_all('rows=>rows.map(row=>[...row.children].map(el=>el.textContent))')
    assert rows==[[line,MOCK[line]] for line in PARAGRAPHS]
    capture(page,shots,'selection-compare',618)
    host.locator('[data-do=expand]').click()
    bounds(host,692)
    capture(page,shots,'selection-expanded',630)
    host.locator('.rd-views [data-do=source]').click()
    assert host.locator('.rd-source').text_content()=='\n'.join(PARAGRAPHS)
    host.locator('[data-do=translated]').click()
    assert host.locator('output').text_content()=='\n'.join(MOCK[row] for row in PARAGRAPHS)
    host.locator('[data-do=close]').click()
    assert not host.count()
    page.close()

def placement(lab,page,draft):
    for case in ('narrow','long','rtl','other control','multiline','search'):
        draft.evaluate("""(el,kind)=>{
          el.style.width=kind==='narrow'?'220px':'100%';
          el.dir=kind==='rtl'?'rtl':'ltr';
          el.type=kind==='search'?'search':'text';
          document.querySelector('#beside')?.remove();
          if(kind==='other control'){
            const other=document.createElement('button');
            const box=el.getBoundingClientRect();
            other.id='beside';
            other.style.cssText='position:fixed;top:'+(box.top+8)+'px;left:'+(box.right-54)+'px;width:42px;height:36px';
            document.body.append(other);
          }
        }""",case)
        if case=='multiline':
            page.evaluate("document.querySelector('main').insertAdjacentHTML('beforeend','<textarea id=multi></textarea>')")
        field=page.locator('#multi') if case=='multiline' else draft
        field.fill(ANSWER*(8 if case=='long' else 1))
        page.keyboard.press('Control+a')
        button=bounds(page.locator('['+ACTION+']'))
        box=field.bounding_box()
        assert button['y']>=box['y']+box['height'],(case,button,box)
        page.keyboard.press('Escape')
    assert not lab.saved()


def input_card(lab,shots):
    page,cdp=lab.fresh_page('editor')
    page.set_viewport_size({'width':570,'height':550})
    lab.begin(page,source='zh')
    draft=page.locator('#editor')
    draft.fill(ANSWER)
    original=draft.evaluate('el=>getComputedStyle(el).outline')
    page.keyboard.press('Control+a')
    assert 'translate' in inputs.status(cdp,ACTION)[1]
    assert draft.evaluate('el=>getComputedStyle(el).outlineStyle')=='solid'
    inputs.zero_delta(lab,page,5)
    field=draft.bounding_box()
    button=bounds(page.locator('['+ACTION+']'))
    assert button['x']+button['width']>field['x']+field['width']-17 and button['y']>field['y'],button
    assert button['y']+button['height']<field['y']+field['height']
    capture(page,shots,'input-trigger',145)
    inputs.click_card(page,cdp,'translate',ACTION)
    inputs.assert_view(lab,page,cdp,ASK)
    assert inputs.state(draft)==[ANSWER,0,len(ANSWER),True]
    capture(page,shots,'input-preview',320)
    _,buttons=inputs.status(cdp)
    assert {'replace','copy','source','save','speak-source','speak-target'}<=buttons.keys()
    inputs.click_card(page,cdp,'language')
    assert 'ja' in inputs.status(cdp)[1]
    inputs.click_card(page,cdp,'close')
    assert 'ja' not in inputs.status(cdp)[1] and draft.input_value()==ANSWER
    inputs.click_card(page,cdp,'replace')
    assert draft.input_value()==ASK
    page.keyboard.press('Control+z')
    assert draft.input_value()==ANSWER and not inputs.status(cdp)[0]
    assert draft.evaluate('el=>getComputedStyle(el).outline')==original
    draft.focus()
    page.keyboard.press('Control+a')
    page.keyboard.press('Tab')
    page.keyboard.press('Enter')
    inputs.assert_view(lab,page,cdp,ASK)
    page.keyboard.press('Enter')
    assert 'ja' in inputs.status(cdp)[1]
    page.keyboard.press('Escape')
    assert 'ja' not in inputs.status(cdp)[1]
    page.keyboard.press('Escape')
    assert inputs.state(draft)==[ANSWER,0,len(ANSWER),True]
    inputs.zero_delta(lab,page,6)
    draft.evaluate("el=>el.className='custom'")
    page.keyboard.press('Control+a')
    assert draft.evaluate('el=>getComputedStyle(el).outlineStyle')=='dashed'
    page.keyboard.press('Escape')
    draft.evaluate("el=>el.className=''")
    page.emulate_media(forced_colors='active')
    page.keyboard.press('Control+a')
    assert draft.evaluate('el=>getComputedStyle(el).outlineStyle')=='auto'
    page.keyboard.press('Escape')
    page.emulate_media(forced_colors='none')
    placement(lab,page,draft)
    draft.evaluate("el=>{el.type='text';el.setAttribute('autocomplete','one-time-code')}")
    page.keyboard.press('Control+a')
    assert not inputs.status(cdp,ACTION)[1]
    inputs.zero_delta(lab,page,6)
    assert not lab.saved()
    lab.stop(page)
    page.close()


def main():
    parser=argparse.ArgumentParser()
    parser.add_argument('--shots',type=Path)
    args=parser.parse_args()
    if args.shots:
        args.shots.mkdir(exist_ok=True,parents=True)
    with public.session() as (ctx,worker,audit):
        lab=Lab(ctx,worker,audit)
        short(lab,args.shots)
        compare(lab,args.shots)
        input_card(lab,args.shots)
        assert not lab.blocked and audit.ft==audit.violation==0
        print(json.dumps(dict(requests=len(lab.calls),unexpectedNetwork=0,automaticSaves=0,
                         checks=['selection','no synthetic trigger','saved/removed','target cache',
                                 'narrow','dark','aligned paragraphs','expanded','replace/undo',
                                 'keyboard focus','form styles','forced colors','sensitive field',
                                 'inline action','six external placements','favorite after failed retranslation'])))


if __name__=='__main__':
    main()
