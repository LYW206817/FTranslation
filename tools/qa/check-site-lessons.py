"""本地官网交互回归。用已安装的 Playwright、Pillow 和浏览器运行，不启服务、不访问生产地址。"""

import argparse
from concurrent.futures import ThreadPoolExecutor
import hashlib
from io import BytesIO
from itertools import combinations
from pathlib import Path
import re

import ft_release_local as local
from ft_release_site import modern, render
import check_site_current
from PIL import Image, ImageChops
from playwright.sync_api import expect, sync_playwright


ROOT = Path(__file__).resolve().parents[2]
SITE = ROOT / "site"
URL = (SITE / "index.html").as_uri()
STATIC = "https://static.ftranslation.cn/"
IMAGE_URL = re.compile(re.escape(STATIC) + r"assets/img/[\w.-]+\?v=[0-9a-f]{12}")


def check_resources():
    html = (SITE / "index.html").read_text(encoding="utf-8")
    _, images = local.website()
    assert len(images) == (38 if modern(html) else 39)
    for path, digest in re.findall(r'["\']((?:assets/|favicon\.ico)[^?\s"\']*)\?v=([0-9a-f]+)', html):
        if path == "assets/centered/first-light.mp3":
            continue  # 独立交付的音频不进入桌面发布仓，也不联网拉取。
        asset = SITE / path
        assert asset.resolve() == asset and asset.is_relative_to(SITE)
        assert hashlib.sha256(asset.read_bytes()).hexdigest()[:12] == digest, path
    shots = re.findall(r'data-(?:electro|lake|violet)="(assets/img/main-[^?]+)\?v=', html.replace(STATIC, ""))
    assert len(shots) == len(set(shots)) == 33
    for shot in shots:
        with Image.open(SITE / shot) as image:
            assert image.size == (1750, 1140), shot
    version = re.search(r"<Version>([^<]+)</Version>", (ROOT / "Directory.Build.props").read_text(encoding="utf-8"))[1]
    assert f'href="https://pkg.ftranslation.cn/dl/FastTranslation-{version}-Setup.exe"' in html
    assert render(html, version, version) == html


def local_image(url):
    assert IMAGE_URL.fullmatch(url), url
    return SITE / url.removeprefix(STATIC).split("?")[0]


def use_local_images(page, remote):
    """离线回归只用本地同名图片响应 CDN 请求，其他网络访问仍然报错。"""
    page.route(IMAGE_URL, lambda route: route.fulfill(path=local_image(route.request.url)))
    page.on("request", lambda r: remote.append(r.url)
            if r.url.startswith(("http:", "https:")) and not IMAGE_URL.fullmatch(r.url) else None)


def check_palettes(page):
    """切换配色时导航和正文背景随之变化，照片保持原色。"""
    q = page.locator
    colors = ["classic", "bolt-lake", "blue"]
    assert q("[data-palette-option]").evaluate_all("buttons => buttons.map(b => b.dataset.paletteOption)") == colors
    backgrounds = {selector: [] for selector in ("#top", "#features", "#words", "#look", "#plans", "#faq")}
    nav_height = q(".nav").evaluate("e => Math.ceil(e.getBoundingClientRect().height)")
    clip = {"x": 8, "y": 16, "width": page.viewport_size["width"] - 16, "height": 8}

    def pixels(area):
        with Image.open(BytesIO(page.screenshot(clip=area))) as image:
            return image.convert("RGB")

    nav_samples = []
    for color in colors:
        q("#top").evaluate("e => e.scrollIntoView({block:'start', behavior:'instant'})")
        q(".site-palette summary").click()
        q(f"[data-palette-option='{color}']").click()
        expect(q("html")).to_have_attribute("data-site-tone", color)
        expect(q("[data-palette-option][aria-pressed=true]")).to_have_attribute("data-palette-option", color)
        expect(q("#accent-preview")).to_have_attribute("data-accent", "electro")
        nav_samples.append(pixels({**clip, "y": 1, "height": 3}))
        for selector, samples in backgrounds.items():
            q(selector).evaluate("e => e.scrollIntoView({block:'start', behavior:'instant'})")
            # 首屏取导航下的天空，其余章节取章首留白。
            samples.append(pixels({**clip, "y": nav_height + 16} if selector == "#top" else clip))
    # Chrome 在滚动后重绘缩放的照片时，少量像素可能有 1 级取整误差。
    # 逐像素比较三个通道，避免误判，也不把取整噪声算成切换了配色。
    for selector, samples in {".nav": nav_samples, **backgrounds}.items():
        for a, b in combinations(samples, 2):
            delta = max(high for low, high in ImageChops.difference(a, b).getextrema())
            if selector == "#top":
                assert delta <= 1, (selector, "图片色差", delta)
            else:
                assert delta > 1, (selector, "背景色差", delta)
    # 常规浏览器上下文允许本地存储。刷新后须恢复最后一次手选的非默认配色。
    page.reload()
    expect(q("html")).to_have_attribute("data-site-tone", colors[-1])
    # 旧官网主题与软件截图的同名强调色是两套独立选项。
    for retired in ("lake", "violet"):
        page.evaluate("tone => localStorage.setItem('ft-site-palette', tone)", retired)
        page.reload()
        expect(q("html")).to_have_attribute("data-site-tone", "classic")
        expect(q("[data-palette-option][aria-pressed=true]")).to_have_attribute("data-palette-option", "classic")


def check_page(page, width, height, scripted=True):
    errors, remote = [], []
    page.on("pageerror", lambda error: errors.append(str(error)))
    use_local_images(page, remote)
    page.set_default_timeout(5000)
    page.goto(URL)
    q = page.locator
    assert q(".scene").count() == 4
    cards = q("#plan-cards .plan")
    expect(cards).to_have_count(4)
    expect(q(".featured-plan .plan-recommend")).to_have_text("进阶之选")
    assert cards.evaluate_all("""cards => cards.every(card => {
        const symbol = card.querySelector('.plan-emblem use').getAttribute('href');
        return document.getElementById(symbol.slice(1)) && card.querySelector('.plan-button').hash === '#download'
            && getComputedStyle(card).transform === 'none' && getComputedStyle(card).animationName === 'none';
    })""")
    assert "项目公钥指纹" not in q("#download").inner_text()
    assert q(".download-option").get_attribute("href").endswith(q(".download-filename").text_content())
    assert page.evaluate("""() => {
        const ids = Array.from(document.querySelectorAll('[id]'), e => e.id);
        const refs = document.querySelectorAll('a[href^="#"], [aria-controls], [aria-labelledby], [aria-describedby]');
        return new Set(ids).size === ids.length && [...refs].every(e =>
            ['href','aria-controls','aria-labelledby','aria-describedby'].every(name => {
                const value = e.getAttribute(name);
                if (!value || (name === 'href' && !value.startsWith('#'))) return true;
                return value.replace(/^#/, '').split(' ').every(id => document.getElementById(id));
            }));
    }""")
    # 顶栏只在首屏出现，普通锚点和无脚本的返回首页都应生效。
    expect(q(".nav")).to_be_in_viewport(ratio=1)
    q('.nav a[href="#features"]').click()
    expect(q("#features-title")).to_be_in_viewport()
    expect(q(".nav")).not_to_be_in_viewport()
    q('.footer a[href="#top"]').click()
    expect(q(".nav")).to_be_in_viewport(ratio=1)
    if not scripted:
        for target in ("#lesson-history", "#selection-result", "#prism [data-translated]", "#handout [data-translated]", "#review-answer", ".download-option"):
            expect(q(target).first).to_be_visible()
        assert q(".enhanced-only:visible").count() == 0
        assert q("#accent-preview a").get_attribute("href") == q("#accent-preview img").get_attribute("src")
        assert not errors and not remote, (errors, remote)
        return

    expect(q("#app-playback")).to_have_accessible_name("播放轮播")
    for selector in (".interface-toolbar", ".accent-switch", ".app-pager", "#app-page"):
        assert q(selector).evaluate("el => el.scrollWidth <= el.clientWidth + 1"), (width, selector)
    q("#play-captions").click()
    expect(q("#lake-current")).to_contain_text("湖面一片平静")
    q("#play-captions").click()
    expect(q("#play-captions")).to_contain_text("继续")
    for stage, history in (("#how", "#lake-history"), ("#speech", "#lesson-history")):
        if stage == "#speech":
            q("#tab-speech").click()
        toggle = q(stage + " .history-toggle")
        toggle.click()
        expect(q(history)).to_be_visible()
        expect(toggle).to_have_text("字幕")
        toggle.click()
        expect(q(history)).to_be_hidden()

    q("#tab-speech").press("ArrowRight")
    expect(q("#tab-capture")).to_be_focused()
    q("#tab-capture").press("End")
    expect(q("#doc")).to_be_visible()
    q("#tab-doc").press("Home")
    expect(q("#tab-selection")).to_be_focused()
    expect(q(".scene:visible")).to_have_count(1)
    q('.hero [href="#selection"]').click()
    expect(page).to_have_url(URL + "#selection")
    expect(q("#selection")).to_be_visible()
    first = q("#selection-result").inner_text()
    q("#change-sentence").click()
    expect(q("#selection-copy")).to_be_hidden()
    q("#selection-translate").click()
    expect(q("#selection-result")).not_to_have_text(first)
    for line in q("#passage button").all():
        line.click()
        q("#selection-translate").click()
        expect(q("#selection-result")).to_have_text(line.get_attribute("data-translation"))
    for stage in ("#capture", "#doc"):
        q("#tab-" + stage[1:]).click()
        for view in ("original", "translated"):
            q(f"{stage} [data-view={view}]").click()
            expect(q(f"{stage} [data-{view}]").first).to_be_visible()
            expect(q(f"{stage} [data-view={view}]")).to_have_attribute("aria-pressed", "true")

    q("#tab-selection").click()
    q('#selection [href="#words"]').click()
    q("#save-entry").click()
    expect(q("#saved-entry")).to_be_visible()
    q("#words [data-preview]").click()
    expect(q("#preview-dialog")).to_be_visible()
    expect(q("#preview-title")).to_contain_text("charge")
    page.keyboard.press("Escape")
    expect(q("#words [data-preview]")).to_be_focused()
    q("#save-entry").click()
    expect(q("#notebook li:visible")).to_have_count(4)
    expect(q("#review-prompt")).to_have_text("scatter")
    for i, interval in enumerate(("10 分钟后", "1 天后", "3 天后", "7 天后")):
        expect(q("#review-answer")).to_be_hidden()
        expect(q("#reveal-answer")).to_be_focused()
        page.keyboard.press("Space")
        expect(q("#review-answer")).to_be_visible()
        if i % 2:
            q("#review-ratings button").nth(i).click()
        else:
            page.keyboard.press(str(i + 1))
        expect(q("#review-feedback")).to_contain_text(interval)
        q("#next-entry").click()
    expect(q("#review-prompt")).to_have_text("scatter")
    for entry in q("#notebook a").all():
        entry.click()
        expect(q("#review-prompt")).to_have_text(entry.locator("strong").inner_text())
        q("#reveal-answer").click()
        expect(q("#review-answer")).to_have_text(entry.locator("small").inner_text())
    assert page.evaluate("""() => {
        const selectors = '.nav-inner, .scene, .lookup, .scene-tabs, .lesson-stage, .nav nav, .plan, .practice, #notebook a, .flashcard, #review-ratings button, .lesson-tools, #handout th';
        return [...document.querySelectorAll(selectors)].every(e =>
            e.scrollWidth <= e.clientWidth + 1 && e.getBoundingClientRect().right <= window.innerWidth + 1);
    }"""), (width, height)
    if width in (1366, 390):
        check_palettes(page)
        for link in q("#plan-cards .plan-button").all():
            link.click()
            expect(q("#download-title")).to_be_in_viewport()
        q("#app-previous").click()
        expect(q("#accent-preview")).to_have_attribute("data-page", "settings")
        q("#app-next").click()
        expect(q("#accent-preview")).to_have_attribute("data-page", "home")
        q("#app-page").select_option("speechhistory")
        expect(q("#accent-preview")).to_have_attribute("data-page", "speechhistory")
        for accent in ("lake", "violet", "electro"):
            q(f"button[data-accent='{accent}']").click()
            expect(q("#accent-preview")).to_have_attribute("data-accent", accent)
            expect(q("#app-page")).to_have_value("speechhistory")
            assert f"main-speechhistory-{accent}.webp" in q("#accent-preview a").get_attribute("href")
            q("#look [data-preview]").click()
            img = q("#preview-dialog img")
            expect(img).to_be_visible()
            assert img.get_attribute("src").endswith(q("#accent-preview img:not([inert])").get_attribute("src"))
            assert img.evaluate("async image => { await image.decode(); return image.naturalWidth > 0; }")
            q("#preview-dialog button").click()
        q(".nav [data-contact]").click()
        expect(q("#contact-dialog")).to_be_visible()
        page.keyboard.press("Escape")
        expect(q("#contact-dialog")).to_be_hidden()
        q("#faq summary").first.click()
        expect(q("#faq details p").first).to_be_visible()
    page.reload()
    expect(q("#saved-entry")).to_be_hidden()
    assert not errors and not remote, (errors, remote)


def check_motion(page):
    """使用普通动效，逐帧检查打开弹窗、切换后再次点击和焦点离开。"""
    errors, remote = [], []
    page.on("pageerror", lambda error: errors.append(str(error)))
    use_local_images(page, remote)
    page.set_default_timeout(5000)
    page.goto(URL)
    q = page.locator
    assert not page.evaluate("matchMedia('(prefers-reduced-motion: reduce)').matches")

    def center(selector):
        q(selector).evaluate("el => el.scrollIntoView({block:'center', behavior:'instant'})")
        page.evaluate("() => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done)))")

    def record(selector):
        # 只检查当前展示内容和祖先。不要把弹窗本身或用户选择的另一张图算作页面闪动。
        q(selector).evaluate("""el => {
            const chain = [];
            for (let node = el; node; node = node.parentElement) chain.push(node);
            const start = el.getBoundingClientRect();
            const frames = [];
            function sample() {
                const box = el.getBoundingClientRect();
                const opacity = chain.reduce((acc, node) => {
                    const css = getComputedStyle(node);
                    return css.visibility === 'visible' ? acc * Number(css.opacity) : 0;
                }, 1);
                frames.push([opacity, Math.abs(box.top - start.top), Math.abs(box.left - start.left)]);
                window.recording = requestAnimationFrame(sample);
            }
            window.samples = frames;
            sample();
        }""")

    def verify(selector):
        opacity, jump, count = page.evaluate("""async () => {
            for (let i = 0; i < 12; i++) await new Promise(requestAnimationFrame);
            cancelAnimationFrame(window.recording);
            return [Math.min(...samples.map(f => f[0])), Math.max(...samples.flatMap(f => f.slice(1))), samples.length];
        }""")
        assert count >= 12 and opacity == 1 and jump < 0.5, (selector, opacity, jump, count)
        return count

    frames = 0
    center(".lookup")
    record(".dictionary-sheet")
    q("#words [data-preview]").click()
    expect(q("#preview-dialog")).to_be_visible()
    frames += verify("打开词典图")
    record(".dictionary-sheet")
    page.keyboard.press("Escape")
    expect(q("#words [data-preview]")).to_be_focused()
    q("#lookup-title").click()
    frames += verify("关闭词典图，再点击标题")
    center(".scenes")
    # 变换的是内容，不应带动标题、操作区和后面的词本。
    def geometry():
        return page.evaluate("""() => ['.scene-tabs', '.scene:not([inert]) .lesson-stage', '#words']
            .map(key => document.querySelector(key).getBoundingClientRect().top)""")

    start = geometry()
    for scene in ("capture", "doc", "speech", "selection"):
        q("#tab-" + scene).click()
        root = "#" + scene
        assert geometry() == start, (scene, start, geometry())
        record(".sky-captions > .cue" if scene == "speech" else root + " .lesson-stage")
        if scene in ("capture", "doc"):
            for view in ("original", "original", "translated"):
                q(f"{root} [data-view={view}]").click()
                q("#prism svg" if scene == "capture" else "#handout strong:visible").click()
        elif scene == "speech":
            q("#speech .history-toggle").click()
            q("#lesson-history .cue").first.click()
            q("#speech .history-toggle").click()
        else:
            q("#change-sentence").click()
            q("#selection-translate").click()
        q(root + " h3").click()
        frames += verify(root)
    center("#review")
    record("#review-prompt")
    q("#reveal-answer").click()
    q("#review-ratings button").last.click()
    frames += verify("翻答案和打分")
    center(".interface-toolbar")
    page.evaluate("document.querySelector('#accent-preview img:not([inert])').decode()")
    record("#accent-preview")
    expect(q("#app-playback")).to_have_accessible_name("暂停轮播")
    expect(q("#accent-preview")).to_have_attribute("data-page", "speech", timeout=9000)
    expect(q("#app-page")).to_have_value("speech")
    expect(q("#accent-caption")).to_have_text("语音翻译 · 湖蓝")
    expect(q("#accent-preview img")).to_have_count(1)
    q("#app-playback").click()
    expect(q("#app-playback")).to_have_accessible_name("播放轮播")
    q("#app-playback").click()
    # 快速连点不丢步，手选配色不跳回首页。
    q("#app-next").evaluate("b => { b.click(); b.click(); }")
    expect(q("#accent-preview")).to_have_attribute("data-page", "document")
    expect(q("#app-playback")).to_have_accessible_name("播放轮播")
    for color in ("violet", "lake", "electro"):
        q(f"button[data-accent={color}]").click()
        expect(q("#accent-preview")).to_have_attribute("data-accent", color)
        q(".interface-toolbar").click(position={"x": 1, "y": 1})
    expect(q("#accent-caption")).to_have_text("文档翻译 · 电光蓝")
    frames += verify("切换软件界面")
    center("#accent-preview")
    record("#accent-preview")
    q("#look [data-preview]").click()
    expect(q("#preview-dialog")).to_be_visible()
    q("#preview-dialog button").click()
    expect(q("#preview-dialog")).to_be_hidden()
    frames += verify("放大和关闭软件界面")
    center(".featured-plan")
    expect(q(".featured-plan")).to_have_css("animation-name", "plan-drift")
    q(".featured-plan .plan-button").focus()
    expect(q(".featured-plan")).to_have_css("animation-name", "none")
    page.keyboard.press("Enter")
    expect(q("#download-title")).to_be_in_viewport()
    assert not errors and not remote, (errors, remote)
    print(f"普通动效 {page.viewport_size['width']}px，采样 {frames} 帧，正文最低不透明度 1，位移 < 0.5px")


def check_current(page, scripted, motion):
    errors, remote = [], []
    page.on("pageerror", lambda error: errors.append(str(error)))
    use_local_images(page, remote)
    page.set_default_timeout(5000)
    page.goto(URL)
    check_site_current.check(page, scripted, motion)
    assert not errors and not remote, (errors, remote)
    if motion:
        print(f"普通动效 {page.viewport_size['width']}px OK")


def check_browser(name, layouts, motions):
    # Playwright 对象不跨线程共享，每组单独启动无界面浏览器。
    current = modern((SITE / "index.html").read_text("utf-8"))
    with sync_playwright() as tools:
        browser = tools.chromium.launch(channel="chrome", headless=True, args=["--mute-audio"]) if name == "chrome" else getattr(tools, name).launch()
        for w, h, js in layouts:
            page = browser.new_page(viewport={"width": w, "height": h}, reduced_motion="reduce",
                                    offline=True, java_script_enabled=js, has_touch=w <= 390)
            if current:
                check_current(page, js, False)
            else:
                check_page(page, w, h, js)
            page.close()
            print(f"{name} {w}x{h} JS={js} OK")
        for width, height in motions:
            page = browser.new_page(viewport={"width": width, "height": height}, reduced_motion="no-preference",
                                    offline=True, has_touch=width <= 390)
            if current:
                check_current(page, True, True)
            else:
                check_motion(page)
            page.close()
        browser.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--browser", choices=("chromium", "chrome", "firefox"), default="chromium")
    parser.add_argument("--parallel", action="store_true", help="使用独立的无界面浏览器并行执行全部场景")
    args = parser.parse_args()
    check_resources()
    layouts = [(1366, 864, True), (1024, 768, True), (390, 844, True), (320, 740, True), (390, 844, False)]
    motions = [(1366, 860), (390, 844)]
    if not args.parallel:
        check_browser(args.browser, layouts, motions)
        return
    # 新版两组动效各有完整片头等待，分开跑。旧版维持原来的两组布局组合。
    if modern((SITE / "index.html").read_text("utf-8")):
        groups = ((layouts[:1] + layouts[3:], ()), (layouts[1:2], motions[:1]), (layouts[2:3], motions[1:]))
    else:
        groups = ((layouts[:3], ()), (layouts[3:], motions))
    with ThreadPoolExecutor(max_workers=len(groups)) as pool:
        jobs = [pool.submit(check_browser, args.browser, *group) for group in groups]
        for job in jobs:
            job.result()


if __name__ == "__main__":
    main()
