"""Chrome 真扩展离线回归，语言弹层与原生下拉都不应重开或穿透到下一项。"""
import argparse
import importlib.util
from pathlib import Path

spec = importlib.util.spec_from_file_location("public", Path(__file__).with_name("test-public.py"))
public = importlib.util.module_from_spec(spec)
spec.loader.exec_module(public)

MENU = ".ft-language-menu:popover-open"


def run(page, shots):
    def click(selector):
        page.locator(selector).click()

    def closed(trigger):
        assert not page.locator(MENU + ",select:open").count()
        assert page.locator(trigger).evaluate("s => document.activeElement === s")

    def language(trigger):
        click(trigger)
        assert page.locator(MENU).count() == 1
        assert page.locator(trigger).get_attribute("aria-expanded") == "true"
        assert page.locator(MENU + " input").evaluate("el => el === document.activeElement")

    def check_visual(name, forced=False):
        menu = page.locator(MENU)
        assert menu.evaluate("""(el, forced) => {
            const r = el.getBoundingClientRect(), search = el.querySelector('.ft-language-search');
            const input = getComputedStyle(search.querySelector('input'));
            const field = getComputedStyle(search);
            return r.width === 202 && r.left >= 0 && r.right <= innerWidth && r.top >= 0 && r.bottom <= innerHeight &&
                input.outlineStyle === 'none' && input.borderWidth === '0px' &&
                (forced ? field.outlineStyle === 'solid' : field.boxShadow !== 'none') &&
                el.querySelector('[aria-selected=true]').offsetHeight < 44;
        }""", forced), name
        if shots:
            box = menu.bounding_box()
            page.screenshot(path=shots / (name + ".png"), animations="disabled", clip={
                'x': max(0, box['x']-14), 'y': max(0, box['y']-54),
                'width': box['width']+28, 'height': box['height']+74})

    source, target = '#floatDirection', '#floatTarget'
    page.set_viewport_size({'width': 1152, 'height': 960})
    page.wait_for_selector(source + ':enabled')
    original = page.locator(source).input_value()
    language(source)
    check_visual('light')
    page.emulate_media(color_scheme='dark')
    check_visual('dark')
    page.emulate_media(forced_colors='active')
    check_visual('forced-colors', True)
    page.emulate_media(color_scheme='light', forced_colors='none')
    click(source)
    closed(source)
    language(source)
    page.locator('label:has(#floatDirection)').click(position={'x': 16, 'y': 14})
    closed(source)
    language(target)
    language(source)
    query = page.locator(MENU + ' input')
    hit = page.locator(MENU + ' [data-highlight]')
    for text in ('日语', 'Japanese', 'ja'):
        query.fill(text)
        assert hit.locator('span').inner_text() == '日语'
    query.fill('not a language 0000')
    assert page.locator(MENU + ' .ft-language-empty').is_visible()
    query.fill('')
    page.keyboard.press('ArrowDown')
    page.keyboard.press('Escape')
    closed(source)
    assert page.locator(source).input_value() == original
    language(source)
    query.fill('Japanese')
    page.keyboard.press('Enter')
    page.wait_for_selector(source + ':enabled')
    closed(source)
    assert page.locator(source).input_value() == 'ja'
    language(source)
    page.mouse.click(5, 5)
    closed(source)
    language(source)
    link = 'nav a[href="#sites"]'
    click(link)
    closed(source)
    assert page.url.endswith('#pageFloat')
    click(link)
    page.wait_for_url('**/options.html#sites')

    for trigger in ['#mode', '#scope', '#input']:
        click(trigger)
        assert page.locator(trigger + ':open').count()
        click(trigger)
        closed(trigger)
        click(trigger)
        click(f'label[for="{trigger[1:]}"]')
        closed(trigger)
    click('#scope')
    click('#mode')
    assert page.locator('#mode:open').count() and not page.locator('#scope:open').count()
    page.keyboard.press('ArrowDown')
    page.keyboard.press('Escape')
    closed('#mode')
    assert page.locator('#mode').input_value() == 'manual'
    page.locator('#host').fill('example.test')
    click('#scope')
    click('#subdomains')
    closed('#scope')
    assert not page.locator('#subdomains').is_checked()
    click('#subdomains')
    assert page.locator('#subdomains').is_checked()
    click('#scope')
    click('#scope option[value=main]')
    assert page.locator('#scope').input_value() == 'main'

    click('nav a[href="#pageFloat"]')
    page.set_viewport_size({'width': 360, 'height': 480})
    language(source)
    check_visual('compact')
    page.keyboard.press('Escape')
    closed(source)
    print('PASS · 无重复展开 / 标签关闭 / 阻止穿透 / 下拉互切 / 搜索 / 键盘 / 明暗主题及高对比度 / 窄屏')


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('--shots', type=Path)
    args = parser.parse_args()
    if args.shots:
        assert args.shots.is_dir()
    with public.session() as (ctx, worker, audit):
        ctx.route('http*://**/*', lambda route: route.abort())
        page = ctx.new_page()
        page.set_default_timeout(3800)
        page.goto(worker.url.rsplit('/', 1)[0] + '/options.html#pageFloat')
        run(page, args.shots)
        assert not (audit.calls or audit.ft or audit.violation)


if __name__ == '__main__':
    main()
