"""验证更多工具的弹窗流程、独立阅读页和返回路径。临时 Chrome 配置，合成网页与文件。"""
import argparse
import base64
import importlib.util
import json
from pathlib import Path

from playwright.sync_api import expect


def suite(name):
    spec = importlib.util.spec_from_file_location(name, Path(__file__).with_name('test-' + name + '.py'))
    module = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(module)
    return module


checks = suite('popup')
ocr = suite('ocr')
public, d = checks.public, checks.d
click, wait, capture = checks.click, checks.wait, checks.capture


def menu(ctx, source, sw):
    source.bring_to_front()
    pop = public.popup(ctx, source, sw)
    checks.settled(pop)
    click(pop, '#settings')
    click(pop, '#more')
    wait(pop, "!$('tools').hidden", 'tools')
    return pop


def opens(ctx, pop, selector):
    with ctx.expect_page(timeout=8000) as event:
        assert pop.press(selector)
    page = event.value
    pop.engine.detach()
    page.wait_for_load_state()
    return page


def shot(page, shots, name, width=1240, tone='light'):
    page.set_viewport_size({'width': width, 'height': 810})
    page.emulate_media(color_scheme=tone, reduced_motion='reduce')
    expect(page.locator('html')).to_have_attribute('data-tone', tone)
    page.evaluate("document.fonts.ready")
    assert page.evaluate("document.documentElement.scrollWidth<=innerWidth"), name
    if shots:
        page.screenshot(path=str(shots/(name+'.png')), animations='disabled', full_page=True)


def put(pop, selector, value):
    click(pop, selector)
    pop.eval('document.activeElement.select()')
    pop.call('Input.insertText', {'text': value})


def return_to(page, sw, origin):
    page.locator('#returnTab').click()
    d.tick(page, lambda: sw.evaluate("async()=> (await chrome.tabs.query({active:true,currentWindow:true}))[0].id") == origin,
           'return to the original tab', 4200)


def terms(ctx, pop, shots):
    checks.escape(pop,'home')
    click(pop, '#glossarySettings')
    wait(pop, "!$('termEditor').hidden", 'inline terms')
    assert pop.eval("$('glossaryHelp').textContent.includes('句中') && $('termText').placeholder==='cold start'")
    capture(pop, shots, 'panel-glossary')
    put(pop, '#termText', 'cold start')
    put(pop, '#termTarget', '冷启动')
    pop.set('#glossarySource', 'zh')
    assert pop.eval("!$('termText').value")
    checks.escape(pop, 'home')
    assert pop.eval("document.activeElement.id==='glossarySettings' && $('tools').hidden")
    before = len(ctx.pages)
    for button in ['#pdfLocal', '#imageOcr', '#pdfWeb', '#floatToggle']:
        if button in ('#pdfWeb','#floatToggle'):
            click(pop, '#settings')
            click(pop, '#more')
        click(pop, button)
        assert pop.eval("$('alert').textContent.includes('英译中')")
    click(pop, '#floatSettings')
    click(pop, '#openFullTool')
    assert pop.eval("$('alert').textContent.includes('固定译法')")
    assert len(ctx.pages) == before
    click(pop, '#toolBack')
    checks.escape(pop,'home')
    click(pop, '#glossarySettings')
    pop.set('#glossarySource', 'en')
    assert pop.eval("[$('termText').value,$('termTarget').value]") == ['cold start', '冷启动']
    click(pop, '#termSave')
    wait(pop, "$('termRows').children.length===1 && $('glossaryEnabled').checked", 'save and enable')
    capture(pop, shots, 'panel-saved')
    edit = '#termRows [aria-label="编辑 cold start"]'
    click(pop, edit)
    put(pop, '#termTarget', '冷启动过程')
    click(pop, edit)
    assert pop.eval("$('termTarget').value") == '冷启动过程'
    click(pop, '#termSave')
    wait(pop, "$('termRows').textContent.includes('冷启动过程')", 'edit')
    click(pop, '#termRows [aria-label="删除 cold start"]')
    assert pop.eval("$('termRows').children.length===1")
    click(pop, '#termRows button.remove')
    wait(pop, "!$('termRows').children.length", 'confirm removal')
    click(pop, '#toolBack')
    click(pop, '#settings')
    click(pop, '#more')
    click(pop, '#floatSettings')
    wait(pop, "!$('floatEnable').disabled", 'load float')
    capture(pop, shots, 'panel-float')
    checks.escape(pop, 'home')
    assert pop.eval("document.activeElement.id==='floatSettings'")
    assert len(ctx.pages) == before


def send_file(reader, name, mime, data, event):
    reader.evaluate("""({name,type,data,event})=>{
      const f=new File([Uint8Array.fromBase64(data)],name,{type});
      const dt=new DataTransfer();
      dt.items.add(f);
      const props={bubbles:true,cancelable:true};
      const e=event==='drop'?new DragEvent('drop',{...props,dataTransfer:dt}):
        new ClipboardEvent('paste',{...props,clipboardData:dt});
      document.getElementById('dropzone').dispatchEvent(e);
    }""", dict(name=name, type=mime, data=base64.b64encode(data).decode('ascii'), event=event))


def files(ctx, sw, source, shots):
    pop = menu(ctx, source, sw)
    origin = pop.eval('tab.id')
    before = len(ctx.pages)
    click(pop, '#pdfWeb')
    wait(pop, "!lock && $('alert').textContent.includes('没有可读取')", 'no PDF on this page')
    assert len(ctx.pages) == before
    capture(pop, shots, 'menu-no-pdf')
    reader = opens(ctx, pop, '#pdfLocal')
    expect(reader.locator('#chooseFile')).to_be_enabled()
    expect(reader.locator('#pdfTab')).to_have_attribute('aria-current', 'page')
    expect(reader.locator('#returnTab')).to_be_visible()
    shot(reader, shots, 'files-pdf')
    shot(reader, shots, 'files-pdf-dark', tone='dark')
    shot(reader, shots, 'files-pdf-phone', 375)
    with ocr.pdf.fixture() as doc:
        send_file(reader, 'Field notes.pdf', 'application/pdf', doc.tobytes(), 'drop')
    expect(reader.locator('#paper .source').first).to_be_visible()
    expect(reader.locator('#docName')).to_have_text('Field notes.pdf')
    shot(reader, shots, 'files-reading')
    shot(reader, shots, 'files-reading-phone', 375)
    reader.locator('#closeFile').click()
    expect(reader.locator('#chooseFile')).to_be_visible()
    reader.locator('#imageTab').click()
    expect(reader.locator('#imageTab')).to_have_attribute('aria-current', 'page')
    expect(reader.locator('#file')).to_have_attribute('accept', 'image/png,image/jpeg')
    assert len(ctx.pages) == before+1
    return_to(reader, sw, origin)
    reader.close()
    pop = menu(ctx, source, sw)
    checks.escape(pop,'home')
    reader = opens(ctx, pop, '#imageOcr')
    expect(reader.locator('#chooseFile')).to_be_enabled()
    expect(reader.locator('#imageTab')).to_have_attribute('aria-current', 'page')
    shot(reader, shots, 'files-image')
    shot(reader, shots, 'files-image-dark', tone='dark')
    shot(reader, shots, 'files-image-phone', 375)
    image = ocr.png(ocr.scan('The city garden', 'The gate opens at seven.', 'Please stay on the path.'))
    send_file(reader, 'Garden.png', 'image/png', image, 'paste')
    expect(reader.locator('#preview')).to_be_visible()
    expect(reader.locator('#recognize')).to_be_enabled()
    shot(reader, shots, 'files-preview')
    shot(reader, shots, 'files-preview-phone', 375)
    reader.locator('#closeFile').click()
    expect(reader.locator('#chooseFile')).to_be_visible()
    pop = menu(ctx, reader, sw)
    assert pop.eval("$('pdfWeb').hidden && document.querySelectorAll('.file-tools button:not([hidden])').length===2")
    capture(pop, shots, 'menu-two')
    pop.close()
    reader.bring_to_front()
    return_to(reader, sw, origin)
    reader.close()


def sites(ctx, pop, sw, page, shots):
    origin = pop.eval('tab.id')
    before = len(ctx.pages)
    click(pop, '#siteSettings')
    assert pop.eval("$('quickHost').textContent") == checks.HOST
    capture(pop, shots, 'panel-sites')
    # 从站点实际规则切换到另一项，确认重置与保存都能改变选中行。
    original_scope = pop.eval("page.pageSite.rule.scope")
    changed_scope = {'all': 'main', 'main': 'all'}[original_scope]
    assert pop.eval("$('quickScope').value") == original_scope
    click(pop, '#quickScope')
    wait(pop, "$('quickScope').matches(':open')", 'open site scope picker')
    click(pop, f'#quickScope option[value="{changed_scope}"]')
    assert pop.eval("$('quickScope').value") == changed_scope
    click(pop, '#quickPreview')
    click(pop, '#openFullTool')
    assert len(ctx.pages) == before and pop.eval("!$('quickReset').hidden && !$('siteQuick').hidden")
    click(pop, '#quickReset')
    assert pop.eval("$('quickScope').value") == original_scope and not pop.eval("$('quickPreview').checked")
    assert pop.set('#quickScope', changed_scope) == changed_scope
    click(pop, '#quickPreview')
    click(pop, '#quickSave')
    wait(pop, "$('quickStatus').className==='saved' && $('quickReset').hidden", 'quick site save')
    rules = checks.read(sw)[checks.RULES]
    assert len(rules) == 1 and rules[0]['scope'] == changed_scope and rules[0]['input'] == 'preview'
    options = opens(ctx, pop, '#openFullTool')
    expect(options.locator('#host')).to_have_value(checks.HOST)
    expect(options.locator('#scope')).to_have_value(changed_scope)
    expect(options.locator('#input')).to_have_value('preview')
    expect(options.locator('#glossary')).not_to_be_visible()
    shot(options, shots, 'full-sites')
    shot(options, shots, 'narrow-sites', 375)
    options.locator('#input').click()
    expect(options.locator('#input:open')).to_be_visible()
    assert options.locator('#input option:checked').evaluate("""e=>e.querySelector('svg')!==null &&
        getComputedStyle(e).borderRadius==='8px' && e.getBoundingClientRect().right<=innerWidth""")
    options.keyboard.press('Escape')
    expect(options.locator('#input:open')).to_have_count(0)
    expect(options.locator('#input')).to_have_value('preview')
    options.locator('nav a[href="#glossary"]').click()
    expect(options.locator('#termText')).to_be_visible()
    shot(options, shots, 'full-glossary')
    shot(options, shots, 'narrow-glossary', 375)
    options.locator('#termText').fill('Cold start')
    options.locator('nav a[href="#pageFloat"]').click()
    expect(options.locator('#floatEnable')).to_be_enabled()
    shot(options, shots, 'full-float')
    shot(options, shots, 'narrow-float', 375)
    shot(options, shots, 'full-float-dark', tone='dark')
    options.go_back()
    expect(options.locator('#termText')).to_have_value('Cold start')
    options.locator('#termCancel').click()
    options.go_back()
    expect(options.locator('#host')).to_be_visible()
    return_to(options, sw, origin)
    # A stale full-settings tab must not silently undo a decision in the toolbar.
    pop = menu(ctx, page, sw)
    click(pop, '#siteSettings')
    click(pop, '#quickAllow')
    click(pop, '#quickSave')
    wait(pop, "$('quickStatus').className==='saved' && $('quickScope').disabled", 'disable from popup')
    pop.close()
    options.bring_to_front()
    options.select_option('#scope', original_scope)
    options.locator('#ruleForm button[type="submit"]').click()
    expect(options.locator('#status')).to_contain_text('未覆盖')
    assert checks.read(sw)[checks.RULES][0]['mode'] == 'off'
    options.locator('#reloadRule').click()
    expect(options.locator('#mode')).to_have_value('off')
    options.close()

    # Directly opened inherited rules retain both path and area restrictions.
    inherited = dict(host='ft-lab.test', subdomains=True, mode='manual', input='replace', scope='main',
                     allowPaths=['/page'], denyPaths=['/page/billing'], bodySelectors=['article'],
                     excludeSelectors=['.hidden'])
    sw.evaluate('(rule)=>chrome.storage.local.set({ftPageSiteRules:[rule]})', inherited)
    pop = menu(ctx, page, sw)
    click(pop, '#siteSettings')
    assert pop.eval("$('quickAllow').disabled && $('quickSave').hidden")
    options = opens(ctx, pop, '#openFullTool')
    expect(options.locator('#inheritance')).to_contain_text(inherited['host'])
    expect(options.locator('#subdomains')).not_to_be_checked()
    for key in ('allowPaths', 'denyPaths', 'bodySelectors', 'excludeSelectors'):
        expect(options.locator('#'+key)).to_have_value(inherited[key][0])
    options.select_option('#input', 'preview')
    options.locator('#ruleForm button[type="submit"]').click()
    expect(options.locator('#status')).to_contain_text('已保存')
    rules = checks.read(sw)[checks.RULES]
    assert len(rules) == 2 and inherited in rules
    assert dict(inherited, host=checks.HOST, input='preview', subdomains=False) in rules
    # Typing a host by hand must have the same safeguards as the popup link.
    for host in (checks.HOST, 'another.ft-lab.test'):
        options.locator('#reset').click()
        options.locator('#host').fill(host.upper()+'.')
        expect(options.locator('#host')).to_have_value(host.upper()+'.')
        for key in ('allowPaths', 'denyPaths', 'bodySelectors', 'excludeSelectors'):
            expect(options.locator('#'+key)).to_have_value(inherited[key][0])
        options.select_option('#input', 'replace' if host == checks.HOST else 'preview')
        options.locator('#ruleForm button[type="submit"]').click()
        expect(options.locator('#status')).to_contain_text('已保存 '+host)
        saved = next(r for r in checks.read(sw)[checks.RULES] if r['host'] == host)
        assert saved['allowPaths'] == inherited['allowPaths'] and not saved['subdomains']
        assert saved['excludeSelectors'] == inherited['excludeSelectors']
    options.close()


def direct_links(ctx, sw, page, shots):
    for entry, target in (('#glossarySettings', 'glossary'), ('#floatSettings', 'pageFloat')):
        pop = menu(ctx, page, sw)
        origin = pop.eval('tab.id')
        pop.call('Emulation.setEmulatedMedia', {'features': [
            {'name': 'prefers-color-scheme', 'value': 'dark'},
            {'name': 'prefers-reduced-motion', 'value': 'reduce'}]})
        wait(pop, "document.documentElement.dataset.tone==='dark'", 'dark popup theme')
        if target == 'glossary':
            checks.escape(pop,'home')
            capture(pop, shots, 'menu-dark')
        click(pop, entry)
        wait(pop, "!$('termEditor').hidden" if target == 'glossary' else "!$('floatEnable').disabled",
             'details loaded')
        capture(pop, shots, 'panel-'+target+'-dark')
        options = opens(ctx, pop, '#openFullTool')
        expect(options.locator('#'+target)).to_be_visible()
        expect(options.locator('.preference-page>section:visible')).to_have_count(1)
        assert options.url.endswith('options.html#'+target)
        assert options.evaluate('scrollY') == 0
        return_to(options, sw, origin)
        options.close()



def main(shots):
    with public.session() as (ctx, sw, audit):
        mock = d.Audit(ctx, False)
        ctx.route('chrome-extension://**/*', lambda route: route.continue_())
        page = ctx.new_page()
        page.goto(d.READER)
        pop = menu(ctx, page, sw)
        capture(pop, shots, 'menu')
        assert pop.eval("$('home').scrollHeight<=$('home').clientHeight")
        terms(ctx, pop, shots)
        print('Inline tools and drafts passed', flush=True)
        sites(ctx, pop, sw, page, shots)
        print('Sites, navigation and permissions passed', flush=True)
        files(ctx, sw, page, shots)
        print('File tools and return passed', flush=True)
        direct_links(ctx, sw, page, shots)
        print('Focused full settings and dark menu passed', flush=True)
        assert not mock.calls and not mock.ft and not mock.other and not audit.ft and not audit.violation
        print(json.dumps(dict(translationRequests=0, accountRequests=0, outsideRequests=0)))


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--shots', type=Path)
    main(parser.parse_args().shots)
