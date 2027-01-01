"""原版对照阅读。合成 PDF、隔离 Chrome、拦截式模拟翻译，全程不使用个人文件。"""
import importlib.util
from pathlib import Path
from urllib.parse import parse_qs

import fitz
from playwright.sync_api import expect

spec = importlib.util.spec_from_file_location('pdf', Path(__file__).with_name('test-pdf.py'))
pdf = importlib.util.module_from_spec(spec)
spec.loader.exec_module(pdf)

# 英文段内故意折行。图像、页眉和译文都属于测试数据。
PARAGRAPHS = [
    ('The rhythm of the coast', '海岸的节律'),
    ('At low tide, the sea pulls back and a second landscape comes into view.',
     '退潮时，海水渐渐退去，另一片风景随之浮现。'),
    ('A world between tides', '潮汐之间的世界'),
    ('For a few quiet hours, shallow pools hold a little of the ocean.\n'
     'Small crabs find shelter under stones, while anemones wait for\n'
     'the water to return.',
     '在短暂的宁静里，浅浅的潮池留住了一小片海。小螃蟹躲在石头下，海葵静候潮水归来。'),
    ('Reading the shoreline', '读懂海岸线'),
    ('A dark line on the rocks marks the reach of the last high tide.\n'
     'Below it, bands of seaweed trace the changing water level.',
     '岩石上的深色痕迹标记着上一次涨潮的位置。下方一带带海藻勾勒出水位的变化。'),
    ('Walk slowly and leave the stones where you found them.',
     '请放慢脚步，让石头留在原处。'),
]
SOURCE = [a.replace('\n', ' ') for a, _ in PARAGRAPHS]
TARGET = [b for _, b in PARAGRAPHS]
REPEAT = 'The same sentence appears twice.'
NAVY = (.07, .19, .25)
TEAL = (.01, .44, .43)


def fixture(illustrate=None):
    with fitz.open() as book:
        first = book.new_page(width=600, height=810)
        if illustrate:
            illustrate(first)
        for (body, _), (baseline, size, face, color) in zip(PARAGRAPHS, [
                (82, 34, 'tibo', NAVY), (115, 14, 'tiit', TEAL), (414, 21, 'tibo', NAVY),
                (447, 15, 'helv', NAVY), (568, 21, 'tibo', NAVY), (601, 15, 'helv', NAVY),
                (705, 15, 'tiit', TEAL)]):
            for i, line in enumerate(body.split('\n')):
                first.insert_text((48, baseline + 23*i), line, fontsize=size, fontname=face, color=color)
        second = book.new_page(width=600, height=810)
        second.insert_text((52, 68), 'Field observations', fontsize=25, fontname='tibo')
        second.insert_text((52, 122), REPEAT, fontsize=14)
        second.insert_text((52, 444), REPEAT, fontsize=14)
        second.insert_text((52, 750), SOURCE[6], fontsize=14)
        for angle in (90, 270):
            page = book.new_page(width=640, height=880)
            page.insert_text((100, 158), 'A rotated page.', fontsize=20)
            page.set_cropbox(fitz.Rect(40, 60, 600, 820))
            page.set_rotation(angle)
        last = book.new_page(width=600, height=810)
        last.insert_text((52, 80), 'At the water line', fontsize=27, fontname='tibo')
        for i in range(18):
            last.insert_text((52, 126+36*i), f'Observation {i+1} records the height of the tide.', fontsize=13)
        return book.tobytes(deflate=True)


class LocalTranslation(pdf.Mock):
    def reply(self, route, lines, query):
        target = parse_qs(query)['to'][0]
        pairs = dict(zip(SOURCE, TARGET))
        pairs.update({REPEAT: '同一句话出现了两次。', 'Field observations': '实地观察'})
        route.fulfill(json=[{'translations': [{'text': pairs.get(line, '本机测试译文'), 'to': target}]}
                            for line in lines])


def check_marker(page, index):
    page.locator('#paper .location').nth(index-1).click()
    marker = page.locator('#lineBox')
    expect(marker).to_be_visible()
    expect(marker).to_have_attribute('data-number', str(index).zfill(2))
    # 检查实际光栅区域里确有字形，避免只看右栏的编号而漏掉裁剪框和旋转偏移。
    box = marker.evaluate("""el=>{
        const canvas=document.querySelector('#raster'), rect=canvas.getBoundingClientRect();
        const line=el.firstElementChild.getBoundingClientRect();
        const x=(line.left-rect.left)/rect.width, y=(line.top-rect.top)/rect.height;
        const w=line.width/rect.width, h=line.height/rect.height;
        const pixels=canvas.getContext('2d').getImageData(x*canvas.width,y*canvas.height,
            Math.max(1,w*canvas.width),Math.max(1,h*canvas.height)).data;
        let ink=0;
        for(let i=0;i<pixels.length;i+=4)if(pixels[i]<120)ink++;
        return [x,y,w,h,ink];
    }""")
    assert box[4] > 35, box
    return box


def check_reading(page, service):
    assert pdf.originals(page) == SOURCE, pdf.originals(page)
    expect(page.locator('#preview')).to_be_visible()
    expect(page.locator('#fitWidth')).to_have_attribute('aria-pressed', 'true')
    expect(page.locator('#prev')).to_be_disabled()
    expect(page.locator('#paper .heading')).to_have_count(3)
    page.click('#fitImage')
    assert page.locator('#imageStage').evaluate('e=>e.scrollHeight<=e.clientHeight+1')
    check_marker(page, 4)
    expect(page.locator('#lineBox span')).to_have_count(3)
    area = page.locator('#raster').bounding_box()
    page.mouse.click(area['x']+area['width']*.14, area['y']+area['height']*.69)
    expect(page.locator('.image-block[data-active] .location')).to_have_text('05')
    page.click('#zoomLevel')
    expect(page.locator('#zoomLevel')).to_have_text('100%')
    assert abs(page.locator('#raster').bounding_box()['width']-800)<1
    page.click('#fitWidth')
    page.locator('#imageDivider').press('ArrowLeft')
    expect(page.locator('#imageDivider')).to_have_attribute('aria-valuenow', '53')
    page.locator('#imageDivider').press('Enter')
    page.click('#copyText')
    assert page.evaluate('window.lastCopy') == '\n\n'.join(SOURCE)
    assert not service.lines
    page.click('#translate')
    pdf.status(page, '本页翻译完成')
    expect(page.locator('#paper .target')).to_have_text(TARGET)
    assert service.lines == [SOURCE]
    page.click('button[data-mode=target]')
    page.click('#toggleOriginal')
    expect(page.locator('#imageStage')).to_be_hidden()
    expect(page.locator('#navigation')).to_be_visible()
    page.click('#copyText')
    assert page.evaluate('window.lastCopy') == '\n\n'.join(TARGET)
    page.click('#toggleOriginal')
    page.click('button[data-mode=dual]')
    page.locator('.image-block .copy-one').nth(3).press('Enter')
    assert page.evaluate('window.lastCopy') == TARGET[3]
    assert service.lines == [SOURCE]


def check_pages(page, service):
    page.locator('#page').fill('2')
    page.keyboard.press('Enter')
    pdf.status(page, '第 2 页')
    expect(page.locator('#paper .target')).to_have_text([TARGET[-1]])
    assert check_marker(page, 2)[1] < .18
    assert check_marker(page, 3)[1] > .48
    page.keyboard.press('ArrowRight')
    pdf.status(page, '第 3 页')
    a = check_marker(page, 1)
    assert .81<a[0]<.92 and .08<a[1]<.14 and a[2]<a[3], a
    pdf.page(page, 4)
    b = check_marker(page, 1)
    assert .06<b[0]<.15 and .55<b[1]<.8 and b[2]<b[3], b
    page.keyboard.press('ArrowLeft')
    pdf.status(page, '第 3 页')
    # 同一帧内触发四次跨页跳转，旧页提取与原版绘制都应作废。
    page.evaluate("""()=>{for(const number of [4,2,3,5]){
        document.querySelector('#page').value=number;
        document.querySelector('#jump').requestSubmit();
    }}""")
    pdf.status(page, '第 5 页')
    expect(page.locator('#next')).to_be_disabled()
    expect(page.locator('#paper .source')).to_have_count(19)
    expect(page.locator('#paper .source').first).to_have_text('At the water line')
    assert check_marker(page, 19)[1]>.86
    expect(page.locator('#paper .target')).to_have_count(0)
    assert page.locator('#raster').evaluate('c=>c.width<c.height')
    assert service.lines == [SOURCE]
    stage = page.locator('#imageStage')
    before = stage.evaluate('e=>[e.scrollLeft,e.scrollTop]')
    page.locator('#imageResults').evaluate('e=>{e.scrollTop=0;}')
    assert stage.evaluate('e=>[e.scrollLeft,e.scrollTop]') == before
    assert page.evaluate('scrollY') == 0
    pdf.page(page, 1)
    expect(page.locator('#paper .target')).to_have_text(TARGET)
    expect(page.locator('#translate')).to_be_disabled()
    assert service.lines == [SOURCE]


def check_sizes(page):
    for width, height in [(320,700),(390,844),(768,900),(850,550),(1024,680),(1440,900),(1920,1080)]:
        page.set_viewport_size(dict(width=width,height=height))
        page.evaluate('()=>new Promise(r=>requestAnimationFrame(()=>requestAnimationFrame(r)))')
        measures = page.evaluate("""()=>[document.documentElement.scrollWidth,document.documentElement.scrollHeight,
            document.querySelector('#imageResults').clientWidth, document.querySelector('#imageResults').scrollWidth]""")
        assert measures[0] == width and measures[2] == measures[3], (width, measures)
        if width>840:
            assert measures[1] == height, (width, measures)
        assert page.locator('#imageDivider').is_visible() == (width>840)
    page.click('#closeFile')
    expect(page.locator('#chooseFile')).to_be_visible()
    expect(page.locator('#paper section')).to_have_count(0)
    assert page.locator('#raster').evaluate('e=>!e.width && !e.height')


def check_independent_loading(ctx, url, data, errors):
    # 只在测试页延迟 PDF.js 的绘图或文本数据包。另一栏不应等待被暂停的一栏。
    for key in ('fnArray', 'items'):
        study = ctx.new_page()
        study.on('pageerror', lambda e: errors.append(str(e)[:160]))
        study.set_default_timeout(6000)
        study.add_init_script("""{
            let unblock, notify;
            const wait=new Promise(resolve=>unblock=resolve);
            window.reached=new Promise(resolve=>notify=resolve);
            window.release=()=>unblock();
            const read=ReadableStreamDefaultReader.prototype.read;
            ReadableStreamDefaultReader.prototype.read=async function(...args){
                const packet=await read.apply(this,args);
                if(packet.value?.FIELD){
                    notify(true);
                    await wait;
                }
                return packet;
            };
        }""".replace('FIELD', key))
        study.goto(url)
        study.wait_for_selector('#chooseFile:enabled')
        pdf.upload(study, data)
        assert study.evaluate("""()=>Promise.race([window.reached,
            new Promise(resolve=>setTimeout(()=>resolve(false),5000))])""")
        if key == 'fnArray':
            expect(study.locator('#paper .source')).to_have_text(SOURCE)
            expect(study.locator('#preview')).to_be_hidden()
            expect(study.locator('.location').first).to_be_disabled()
        else:
            expect(study.locator('#preview')).to_be_visible()
            expect(study.locator('#paper .source')).to_have_count(0)
            expect(study.locator('#translate')).to_be_disabled()
        study.evaluate('window.release()')
        expect(study.locator('#preview')).to_be_visible()
        expect(study.locator('.location').first).to_be_enabled()
        check_marker(study, 4)
        study.close()


def run():
    with pdf.public.session() as (ctx, sw, audit):
        audit.engine = 'microsoft'
        service = LocalTranslation(ctx, None)
        page = ctx.new_page()
        errors = []
        page.on('pageerror', lambda e: errors.append(str(e)[:160]))
        page.add_init_script("""Object.defineProperty(navigator,'clipboard',{
          value:{writeText:async text=>{window.lastCopy=text;}}
        })""")
        page.set_viewport_size({'width': 1440, 'height': 900})
        page.set_default_timeout(6000)
        url = sw.url.rsplit('/', 1)[0]+'/pdf.html'
        data = fixture()
        check_independent_loading(ctx, url, data, errors)
        page.goto(url)
        page.wait_for_selector('#chooseFile:enabled')
        pdf.upload(page, data, 'Coastal notes.pdf')
        check_reading(page, service)
        check_pages(page, service)
        check_sizes(page)
        assert service.lines == [SOURCE]
        assert not errors and not service.unexpected and not audit.ft and not audit.violation, errors
        print('PASS · 5 pages · linked text · cropped 90/270 · rapid page jumps · 7 widths · 1 mock request')


if __name__ == '__main__':
    run()
