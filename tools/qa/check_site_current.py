"""新版官网在独立滚动层内展示，标题可供读屏，导航应落到可见的内容区域。"""
import re

from playwright.sync_api import expect

import ft_release_local as local


def download_page(page, js):
    q = page.locator
    links = q("a.download-option")
    filename = local.setup_name(local.current_version())
    assert links.evaluate_all("els => els.map(a => a.getAttribute('href'))") == [local.CDN + filename] * 3
    expect(q(".download-filename")).to_have_text(filename)
    expect(links.last).to_have_attribute("title", filename)
    expect(links.last).to_be_visible()
    for link in q("#plan-cards .plan-button").all():
        expect(link).to_have_attribute("href", "#download")
    expect(q("#plan-cards .plan")).to_have_count(4)
    assert page.evaluate("""()=> {
        const ids = [...document.querySelectorAll('[id]')].map(e=>e.id);
        return ids.length===new Set(ids).size && [...document.querySelectorAll('a[href^="#"]')]
          .every(a=>!a.hash || document.getElementById(a.hash.slice(1)));
    }""")
    if js and q("#menu-toggle").is_visible():
        q("#menu-toggle").click()
    q('.nav a[href="#features"]').click()
    expect(q(".scene-tabs")).to_be_in_viewport()
    expect(q(".nav")).not_to_be_in_viewport()
    q('.footer a[href="#top"]').click()
    expect(q(".nav")).to_be_in_viewport()
    q(".featured-plan .plan-button").click()
    expect(links.last).to_be_in_viewport()
    assert links.last.evaluate("""a=>{const r=a.getBoundingClientRect();
        return r.width>0 && r.left>=-1 && r.right<=innerWidth+1;}""")
    if not js:
        for sel in ("#lesson-history", "#selection-result", "#handout [data-translated]", "#review-answer"):
            expect(q(sel).first).to_be_visible()
        assert q(".enhanced-only:visible").count() == 0


def check_scenes(page):
    q = page.locator
    for stage, history in (("#how", "#lake-history"), ("#speech", "#lesson-history")):
        if stage == "#speech":
            q("#tab-speech").click()
        toggle = q(stage + " .history-toggle")
        toggle.click()
        expect(q(history)).to_be_visible()
        toggle.click()
        expect(q(history)).to_be_hidden()
    q("#tab-speech").press("ArrowRight")
    expect(q("#tab-capture")).to_be_focused()
    for scene in ("capture", "doc"):
        q("#tab-" + scene).click()
        for view in ("original", "translated"):
            switch = q(f"#{scene} [data-view={view}]")
            switch.click()
            expect(switch).to_have_attribute("aria-pressed", "true")
    q("#tab-selection").click()
    q("#change-sentence").click()
    for line in q("#passage button").all():
        line.click()
        q("#selection-translate").click()
        expect(q("#selection-result")).to_have_text(line.get_attribute("data-translation"))


def check_study(page):
    q = page.locator
    q("#save-entry").click()
    expect(q("#saved-entry")).to_be_visible()
    q("#words [data-preview]").click()
    expect(q("#preview-dialog")).to_be_visible()
    page.keyboard.press("Escape")
    expect(q("#words [data-preview]")).to_be_focused()
    q("#reveal-answer").click()
    expect(q("#review-answer")).to_be_visible()
    q("#review-ratings button").last.click()
    expect(q("#review-feedback")).to_contain_text("7 天后")
    q("#next-entry").click()
    expect(q("#reveal-answer")).to_be_visible()


def check_gallery(page):
    q = page.locator
    q("#app-next").click()
    expect(q("#accent-preview")).to_have_attribute("data-page", "speech")
    q("#app-previous").click()
    expect(q("#accent-preview")).to_have_attribute("data-page", "home")
    for accent in ("lake", "violet", "electro"):
        q(f"button[data-accent={accent}]").click()
        expect(q("#accent-preview")).to_have_attribute("data-accent", accent)
    q("#look [data-preview]").first.click()
    expect(q("#preview-dialog")).to_be_visible()
    assert q("#preview-dialog img").evaluate("async img => {await img.decode(); return img.naturalWidth>0}")
    page.keyboard.press("Escape")
    expect(q("#preview-dialog")).to_be_hidden()
    q("#faq summary").first.click()
    expect(q("#faq details p").first).to_be_visible()


def check(page, js, motion):
    q = page.locator
    assert page.evaluate("matchMedia('(prefers-reduced-motion: reduce)').matches") != motion
    if motion:
        expect(q("html")).not_to_have_class(re.compile(r"\bopening\b"), timeout=7000)
        q(".replay-show").click()
        expect(q("html")).to_have_class(re.compile(r"\bopening\b"))
        page.keyboard.press("Escape")
        expect(q(".replay-show")).to_be_focused()
    download_page(page, js)
    if not js:
        return
    if motion:
        q(".featured-plan .plan-button").focus()
        page.keyboard.press("Enter")
        expect(q("a.download-option").last).to_be_in_viewport()
        return
    check_scenes(page)
    check_study(page)
    check_gallery(page)
    q('.footer a[href="#top"]').click()
    for color in ("bolt-lake", "blue", "classic"):
        q(".site-palette summary").click()
        q(f"[data-palette-option={color}]").click()
        expect(q("html")).to_have_attribute("data-site-tone", color)
    page.reload()
    expect(q("#saved-entry")).to_be_hidden()
