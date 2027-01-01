"""图片翻译页。真实 Chrome 和本地识别，使用三栏合成样张与本地模拟的翻译响应。"""
import argparse
import importlib.util
import re
from pathlib import Path
from urllib.parse import parse_qs

from PIL import Image, ImageDraw, ImageFont
from playwright.sync_api import expect

spec = importlib.util.spec_from_file_location('ocr', Path(__file__).with_name('test-ocr.py'))
ocr = importlib.util.module_from_spec(spec)
spec.loader.exec_module(ocr)
pdf = ocr.pdf

HEAD = 'A day in the mountains'
COLUMNS = [
    ('Morning light', ['The first light reaches the', 'valley and turns the distant', 'mountain peaks gold.']),
    ('A forest trail', ['A narrow path winds through', 'the tall trees and leads to', 'a quiet clearing.']),
    ('Sunset by the lake', ['As the sun goes down, the', 'still water reflects the soft', 'colors of the sky.']),
]
SOURCE = [HEAD] + [s for heading, lines in COLUMNS for s in (heading, ' '.join(lines))]
TARGET = [
    '山间的一天',
    '晨光', '第一缕阳光照进山谷，把远处的山峰染成金色。',
    '林间小径', '小径在高大的树木间蜿蜒，通往一片宁静的空地。',
    '湖畔日落', '夕阳西下，平静的湖面映出天空柔和的色彩。',
]


def columns():
    image = Image.new('RGB', (1500, 840), 'white')
    draw = ImageDraw.Draw(image)
    def write(x, y, text, size, bold=False):
        path = ocr.FONT.with_name('arialbd.ttf') if bold else ocr.FONT
        draw.text((x, y), text, fill='#17283c' if bold else '#344255', font=ImageFont.truetype(str(path), size))
    write(54, 45, HEAD, 55, True)
    for index, (title, lines) in enumerate(COLUMNS):
        x = 56 + index * 474
        write(x, 166, title, 34, True)
        for n, line in enumerate(lines):
            write(x, 230 + n * 41, line, 28)
    return image


class LocalTranslation(pdf.Mock):
    def reply(self, route, lines, query):
        target = parse_qs(query)['to'][0]
        pairs = dict(zip(SOURCE, TARGET))
        route.fulfill(json=[{'translations': [{'text': pairs.get(text, '合成测试译文'), 'to': target}]}
                            for text in lines])


def shot(page, output, name):
    if output:
        output.mkdir(parents=True, exist_ok=True)
        page.screenshot(path=output / (name+'.png'), animations='disabled')


def check_navigation(page):
    locations = page.locator('#paper .location')
    marker = page.locator('#lineBox')
    stage = page.locator('#imageStage')
    locations.nth(2).click()
    expect(marker).to_have_attribute('data-number', '03')
    expect(marker.locator('span')).to_have_count(3)
    x, _, width, _ = ocr.check_box(page, (26, 33))
    assert 3 < x < 5 and 18 < width < 30
    page.click('#recognize')
    expect(marker).to_be_visible()
    expect(marker).to_have_attribute('data-number', '03')
    expect(page.locator('#paper .target')).to_have_text(TARGET)
    page.click('#zoomLevel')
    expect(page.locator('#zoomLevel')).to_have_text('100%')
    locations.nth(5).click()
    assert stage.evaluate('e=>e.scrollLeft>100')
    page.click('#fitImage')
    raster = page.locator('#raster')
    area = raster.bounding_box()
    page.mouse.click(area['x'] + area['width']*.38, area['y'] + area['height']*.22)
    expect(page.locator('#paper [data-active] .location')).to_have_text('04')
    expect(marker).to_have_attribute('data-number', '04')
    for _ in range(4):
        if page.locator('#zoomOut').is_enabled():
            page.click('#zoomOut')
    expect(page.locator('#zoomLevel')).to_have_text('25%')
    # 25% 下四个屏幕像素就超过十二个原图像素。轻微抖动不能清除翻译。
    area = raster.bounding_box()
    page.mouse.move(area['x']+10, area['y']+20)
    page.mouse.down()
    page.mouse.move(area['x']+14, area['y']+24)
    page.mouse.up()
    expect(page.locator('#region')).to_be_hidden()
    expect(page.locator('#paper .target')).to_have_count(7)
    page.click('#zoomLevel')
    for _ in range(7):
        page.click('#zoomIn')
    expect(page.locator('#zoomLevel')).to_have_text('400%')
    expect(page.locator('#zoomIn')).to_be_disabled()
    page.click('#fitImage')


def check_modes_and_copy(page):
    for mode, labels, selector, absent in [('target', TARGET, '.target', '.source'),
                                           ('source', SOURCE, '.source', '.target')]:
        page.locator(f'button[data-mode={mode}]').click()
        expect(page.locator('#paper '+selector)).to_have_text(labels)
        expect(page.locator('#paper '+absent)).to_have_count(0)
        page.click('#copyText')
        assert page.evaluate('window.lastCopy') == '\n\n'.join(labels)
        page.locator('#paper .copy-one').nth(4).focus()
        page.keyboard.press('Enter')
        assert page.evaluate('window.lastCopy') == labels[4]
    page.locator('button[data-mode=dual]').click()
    expect(page.locator('#paper .target')).to_have_text(TARGET)


def check_layout(page):
    divider = page.locator('#imageDivider')
    divider.press('ArrowRight')
    expect(divider).to_have_attribute('aria-valuenow', '57')
    initial = divider.bounding_box()
    page.mouse.move(initial['x']+6, initial['y']+100)
    page.mouse.down()
    page.mouse.move(initial['x']+260, initial['y']+100, steps=6)
    page.mouse.up()
    expect(divider).to_have_attribute('aria-valuenow', '70')
    divider.dblclick()
    expect(divider).to_have_attribute('aria-valuenow', '55')
    for width, height in [(320,700),(390,844),(768,720),(850,550),(1024,680),(1920,1080),(1440,900)]:
        page.set_viewport_size({'width': width, 'height': height})
        page.evaluate('()=>new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(resolve)))')
        measures = page.evaluate("""()=>[document.documentElement.scrollWidth,
            document.documentElement.scrollHeight,...['#provider','#target','#source'].map(
                selector=>document.querySelector(selector).offsetHeight)]""")
        assert measures[0] == width and max(measures[2:]) <= 38, (width, measures)
        if width > 840:
            assert measures[1] == height, (width, measures)
        assert divider.is_visible() == (width > 840)


def run(output=None):
    with pdf.public.session() as (ctx, worker, audit):
        audit.engine = 'microsoft'
        service = LocalTranslation(ctx, None)
        root = worker.url.rsplit('/', 1)[0]+'/'
        page = ctx.new_page()
        # 只验证写入内容，测试不接触系统剪贴板。
        page.add_init_script("""Object.defineProperty(navigator,'clipboard',{
          value:{writeText:async value=>{window.lastCopy=value;}}
        })""")
        page.set_default_timeout(6000)
        page.set_viewport_size({'width': 1440, 'height': 900})
        errors = []
        page.on('pageerror', lambda error: errors.append(str(error)[:140]))
        page.goto(root+'pdf.html?image=1')
        page.wait_for_selector('#chooseFile:enabled')
        image = ocr.png(columns())
        ocr.image_upload(page, image, 'mountains.png')
        pdf.status(page, '图片已打开')
        shot(page, output, 'opened')
        page.click('#recognize')
        expect(page.locator('#status')).to_contain_text(re.compile('识别到|未识别到|已识别'), timeout=23000)
        shot(page, output, 'recognized')
        observed = ocr.source_lines(page)
        assert observed == SOURCE, observed
        assert not service.lines
        page.click('#translate')
        pdf.status(page, '识别结果翻译完成')
        assert service.lines == [SOURCE], service.lines
        expect(page.locator('#paper .target')).to_have_text(TARGET)
        shot(page, output, 'result')
        check_navigation(page)
        check_modes_and_copy(page)
        check_layout(page)
        ocr.select_region(page, (.02, .17, .31, .44))
        expect(page.locator('#paper .target')).to_have_count(0)
        expect(page.locator('#lineBox')).to_be_hidden()
        page.click('#recognize')
        expect(page.locator('#status')).to_contain_text('识别到', timeout=23000)
        expect(page.locator('#paper .source')).to_have_text(SOURCE[1:3])
        ocr.check_box(page, (19, 24))
        page.click('#whole')
        expect(page.locator('#region')).to_be_hidden()
        page.click('#closeFile')
        expect(page.locator('#chooseFile')).to_be_visible()
        expect(page.locator('#paper .image-block')).to_have_count(0)
        assert service.lines == [SOURCE]
        assert not errors and not service.unexpected and not audit.violation and not audit.ft, errors
        print('PASS · 7 paragraphs · 1 batch · zoom and selection · linked markers · 3 modes and copy · 7 sizes')


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--output', type=Path)
    run(parser.parse_args().output)
