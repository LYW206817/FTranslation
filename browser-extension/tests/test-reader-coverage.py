"""混排正文、长段和首屏调度。通过 Chrome 实际 FT 弹窗走，服务仅为 mock。"""
import importlib.util
import json
import re
import time
from pathlib import Path

spec = importlib.util.spec_from_file_location('reader_checks', Path(__file__).with_name('test-page.py'))
reader = importlib.util.module_from_spec(spec)
spec.loader.exec_module(reader)
public = reader.public
MARK = reader.MARK

PHRASE = 'The public garden showcases a collection of local flowers in the morning 🪴.'
LONG = ' '.join(f'Part {i:03d}. {PHRASE}' for i in range(36))
MIXED = (
    'Public opening with an <strong id="original-strong">emphasized phrase</strong>.'
    '<p id="child">Visible child paragraph.</p>Public closing after the child.'
    '<p id="second-child">Second child paragraph.</p>'
    'An unsafe fragment with <span hidden>privateMarker invisible span</span>.'
    '<p id="third-child">Third child paragraph.</p>'
    'An excluded suffix with <span class="skip-inline">privateMarker excluded span</span>.'
    '<p id="fourth-child">Fourth child paragraph.</p>'
    'An offscreen span <span style="position:absolute;left:-10000px">privateMarker offscreen</span>.'
)

def units(text):
    return len(text.encode('utf-16-le')) // 2


class Lab(reader.Mock):
    def flush(self):
        if not self.release:
            return
        while self.queue and self.queue[0][2] <= time.monotonic():
            route, values, _ = self.queue.pop(0)
            try:
                route.fulfill(json=[{'translations':[{'to':'zh-Hans','text':'译文 '+text}]} for text in values])
            except Exception as exc:
                if not any(msg in str(exc) for msg in ('Fetch.fulfillRequest','Invalid InterceptionId','Invalid requestId')):
                    raise

    def flattened(self):
        return [line for group in self.batches for line in group]


def create(ctx, mock, key, html):
    url = reader.LOCAL+'/'+key
    mock.docs[url] = reader.sheet(html)
    page = ctx.new_page()
    page.goto(url)
    return page


def begin(ctx, page, worker, mock):
    pop, entered = reader.popup_start(ctx,page,worker,'all')
    mock.wait(page,lambda:pop.eval('!lock && page.running && !document.querySelector("#stop").hidden'),'page grant')
    pop.close()
    return entered


def shadow(handle):
    return handle.evaluate('(host)=>host.shadowRoot.textContent')


def stop(ctx, page, worker):
    pop = public.popup(ctx,page,worker)
    assert pop.press('#stop')
    public.d.tick(page,lambda:page.locator(MARK).count()==0,'clean restore')
    pop.close()


def allow_config(worker,scope='all'):
    worker.evaluate("""scope=>{
        const rule=FTSiteRules.normalize({...FTSiteRules.defaults,host:'reader.ft-lab.test',
          subdomains:false,scope,denyPaths:['/private'],excludeSelectors:['.skip-inline']});
        if(!rule)throw Error('invalid fixture policy');
        return chrome.storage.local.set({[FTSiteRules.key]:[rule]});
    }""",scope)


def coverage(ctx, worker, mock):
    allow_config(worker)
    clipped = ('<div style="height:32px;overflow:hidden">'
               '<p style="height:120px;margin:0">Visible before clipped content.</p>'
               'privateMarker clipped direct text.</div>')
    page = create(ctx,mock,'coverage','<main><div id="mixed">'+MIXED+'</div>'+clipped+
                  '<p id="long">'+LONG+'</p></main>')
    baseline = page.locator('main').inner_html()
    stamp = begin(ctx,page,worker,mock)
    opening = page.locator('#mixed > [data-ft-mixed]')
    long_out = page.locator('#long > '+MARK)
    mock.wait(page,lambda:opening.count()==2 and page.locator('#child > '+MARK).count()==1,
              'both inline runs and child translated')
    first_ms = reader.count_request_ms(stamp)
    assert [shadow(row) for row in opening.all()]==[
        '译文 Public opening with an emphasized phrase.',
        '译文 Public closing after the child.'
    ]
    assert page.locator('#original-strong').inner_text() == 'emphasized phrase'
    assert page.locator('#mixed > p > '+MARK).count()==4
    page.locator('#long').scroll_into_view_if_needed()
    mock.wait(page,lambda:long_out.count()==1,'full long passage')
    chunks = [line for line in mock.flattened() if 'Part ' in line or 'collection of local flowers' in line]
    assert len(chunks)>=3 and all(units(chunk)<=1200 for chunk in chunks)
    assert all('privateMarker' not in line and 'unsafe fragment' not in line and
               'excluded suffix' not in line and 'offscreen span' not in line for line in mock.flattened())
    assert re.findall(r'Part \d{3}', shadow(long_out)) == [f'Part {i:03d}' for i in range(36)]
    assert all(len(rows)<=8 and sum(map(units,rows))<=1600 for rows in mock.batches)
    pop = public.popup(ctx,page,worker)
    assert pop.set('#pageDisplay','target')=='target'
    assert page.locator('#original-strong').count()==1
    assert 'emphasized phrase' in page.locator('#original-strong').text_content()
    assert not page.locator('#original-strong').is_visible()
    assert pop.set('#pageDisplay','source')=='source'
    public.d.tick(page,lambda:not opening.first.is_visible(),'source hides mixed translations')
    assert pop.set('#pageDisplay','dual')=='dual'
    pop.close()
    stop(ctx,page,worker)
    assert page.locator('main').inner_html()==baseline
    page.close()
    return {'firstFixtureMs':first_ms,'mixedRuns':2,'separateChildren':4,
            'longSourceUtf16':units(LONG),'matchedChunkCount':len(chunks),'maxChunkUtf16':max(map(units,chunks)),
            'protectedSourcePostCount':0,'restoredSourceDom':True}


def clamped_descriptions(ctx,worker,mock):
    allow_config(worker)
    start = len(mock.batches)
    descriptions = {
        'long-card': 'Browse seasonal produce, discover nearby farms and reserve a basket for the weekend.',
        'short-card': 'Browse local farms',
    }
    cards = ''.join(f'<article><h2>Local food directory</h2><div class="card-copy">'
                    f'<div class="line-clamp" id="{key}">{text}</div></div></article>'
                    for key, text in descriptions.items())
    page = create(ctx,mock,'clamped-descriptions', '''<style>
        .card-copy {width:230px;display:flex;flex-direction:column}
        .line-clamp {display:-webkit-box;-webkit-box-orient:vertical;-webkit-line-clamp:1;overflow:hidden}
        </style><main>'''+cards+
        '<div class="line-clamp" hidden>privateMarker hidden card description</div></main>')
    baseline = page.locator('main').inner_html()

    def bounds(key):
        return page.locator('#'+key).evaluate('''el=>{
            const host=el.querySelector('[data-ft-translation]');
            return {clamp:getComputedStyle(el).webkitLineClamp, height:el.clientHeight, scroll:el.scrollHeight,
              text:host?.shadowRoot.textContent, fits:host?.getBoundingClientRect().height>0&&
                host.getBoundingClientRect().bottom<=el.getBoundingClientRect().bottom+1};
        }''')

    clipped = bounds('long-card')
    assert clipped['clamp']=='1' and clipped['scroll']>clipped['height']
    pop, _ = reader.popup_start(ctx,page,worker,'all')
    mock.wait(page,lambda:all(bounds(key).get('text')=='译文 '+text for key,text in descriptions.items()),
              'complete clamped descriptions reached the extension output')
    sent = [line for batch in mock.batches[start:] for line in batch]
    assert all(sent.count(text)==1 for text in descriptions.values()), sent
    dual = {key:bounds(key) for key in descriptions}
    assert all(row['fits'] and row['clamp']=='none' for row in dual.values()), dual
    assert pop.set('#pageDisplay','source')=='source'
    mock.wait(page,lambda:bounds('long-card')['height']==clipped['height'] and
              bounds('long-card')['clamp']=='1','source mode restores the original line clamp')
    assert not bounds('long-card')['fits']
    assert pop.set('#pageDisplay','target')=='target'
    mock.wait(page,lambda:all(bounds(key)['fits'] for key in descriptions),'target mode shows full translations')
    assert pop.set('#pageDisplay','dual')=='dual'
    mock.wait(page,lambda:all(bounds(key)['fits'] for key in descriptions),'dual mode restores full descriptions')
    assert [line for batch in mock.batches[start:] for line in batch]==sent
    pop.close()
    stop(ctx,page,worker)
    assert page.locator('main').inner_html()==baseline
    assert bounds('long-card')==clipped
    page.close()
    return {'completeDescriptions':len(descriptions),'fullTranslationFits':True,'restoredLineClamp':True,
            'displaySwitchPosts':0,'restoredDom':True}


def inline_preservation(ctx,worker,mock):
    html = """<main>
      <h1 id="heading"><code id="code">privateMarker code-token</code> Explaining the division element
        <a id="anchor" href="#heading" style="visibility:hidden">privateMarker anchor-token</a></h1>
      <p id="body">Examples include <code>privateMarker code-example</code> and
        <mark class="notranslate" id="literal">privateMarker untranslated</mark>.
        They are kept for reference <span translate="no">privateMarker opt-out</span>.</p>
      <div id="mixed-inline">Public mixed opening <code>privateMarker mixed-code</code> becomes readable.
        <p>Independent child line.</p></div>
      <p id="hidden">Do not send hidden neighbor <code>FIRST</code><span hidden>privateMarker hidden</span>.</p>
      <p id="rule">Do not send excluded neighbor <code class="skip-inline">privateMarker excluded code</code>.</p>
      <p id="rule-anchor">Do not send excluded anchor neighbor
        <a href="#heading" hidden><span class="skip-inline">privateMarker excluded anchor</span></a>.</p>
      <p id="form">Do not send editor neighbor
        <span class="notranslate"><span contenteditable>privateMarker editor</span></span>.</p>
      <p id="url">Do not send link neighbor <code>SECOND</code> https://example.invalid/path</p>
      <p id="external-anchor">Do not send unrelated hidden link neighbor
        <a href="/account" hidden>privateMarker hidden link</a>.</p>
      <p id="unprojected">Do not send unprojected neighbor <code>THIRD</code>
        <span id="shadow-host">privateMarker unprojected text</span>.</p>
      <nav class="reference-toc"><h2 id="toc">In this article</h2></nav>
    </main>"""
    allow_config(worker,'main')
    page=create(ctx,mock,'inline-preservation',html)
    page.locator('#shadow-host').evaluate("""node=>{
        node.attachShadow({mode:'open'}).textContent='Visible component content';
    }""")
    snapshot=page.locator('main').inner_html()
    start=len(mock.batches)
    pop, _=reader.popup_start(ctx,page,worker,'main')
    mock.wait(page,lambda:pop.eval('!lock && page.running && !document.querySelector("#stop").hidden'),'main scope changed')
    selectors=['#heading > '+MARK,'#body > '+MARK,'#mixed-inline > [data-ft-mixed]']
    mock.wait(page,lambda:all(page.locator(sel).count()==1 for sel in selectors),'surrounding text restored')
    texts=[text for batch in mock.batches[start:] for text in batch]
    for phrase in ['Explaining the division element','Examples include','and','. They are kept for reference',
                   'Public mixed opening','becomes readable.','Independent child line.']:
        assert phrase in texts, (phrase,texts)
    assert not any('privateMarker' in line or 'Do not send' in line or 'In this article' in line for line in texts)
    heading=page.locator(selectors[0])
    assert 'privateMarker code-token' in shadow(heading)
    assert 'privateMarker anchor-token' not in shadow(heading)
    assert 'privateMarker untranslated' not in shadow(page.locator(selectors[1]))
    assert page.locator('#literal').inner_text()=='privateMarker untranslated'
    assert not page.locator('#anchor').is_visible()
    assert page.locator('#toc '+MARK).count()==0
    assert pop.set('#pageDisplay','target')=='target'
    assert page.locator('#code').is_visible() and page.locator('#literal').is_visible()
    assert not page.locator('#anchor').is_visible()
    assert not page.locator('#heading > '+MARK+'[style*="display: none"]').first.is_visible()
    assert page.locator('#heading').inner_text().count('privateMarker code-token')==1
    assert page.locator('#heading').locator('span[lang="zh-Hans"]:visible').count()==1
    pop.close()
    stop(ctx,page,worker)
    assert page.locator('main').inner_html()==snapshot
    page.close()
    return {'protectedPosts':0,'translatedAround':3,'tocPosts':0,'savedOriginalNodes':True,
            'requests':len(mock.batches)-start}


def target_display(ctx,worker,mock):
    html="""<main>
      <p id="line">Read the handbook <a id="normal-link" href="#privateMarker-public-target">Original manual label</a>
        before continuing <a id="code-link" href="#privateMarker-public-target"><code>privateMarker literal code</code></a>
        with <span id="original-brand" class="notranslate">privateMarker original brand</span> after the example.</p>
      <div id="mixed">Public text before <a id="mixed-link" href="#privateMarker-public-target">Original mixed label</a>
        between items. <p>Child paragraph stays independent.</p>Public text after
        <code id="mixed-code">privateMarker mixed literal</code> keeps the node.</div>
      <h2 id="privateMarker-public-target">Documented destination</h2>
    </main>"""
    allow_config(worker,'main')
    page=create(ctx,mock,'target-display',html)
    before=page.locator('main').inner_html()
    page.evaluate("""()=>{
        window.originalLinks=[...document.querySelectorAll('main a')];
        window.linkActivations=[];
        for(const link of originalLinks)link.addEventListener('click',event=>{
          if(event.isTrusted)linkActivations.push(link.id);
        });
    }""")
    initial=len(mock.batches)
    begin(ctx,page,worker,mock)
    mock.wait(page,lambda:page.locator('#line > '+MARK).count()==1 and
              page.locator('#mixed > [data-ft-mixed]').count()==2 and
              page.locator('#privateMarker-public-target > '+MARK).count()==1,'dual translations ready')
    texts=[text for batch in mock.batches[initial:] for text in batch]
    assert 'Original manual label' in texts and 'Original mixed label' in texts
    assert not any('privateMarker' in line for line in texts)
    sent=len(mock.batches)

    def mode(next_mode):
        pop=public.popup(ctx,page,worker)
        assert pop.set('#pageDisplay',next_mode)==next_mode
        pop.close()
        page.wait_for_timeout(90)
        mock.flush()
        assert len(mock.batches)==sent,(next_mode,mock.batches[sent:])

    def target_view():
        mode('target')
        page_text=page.locator('#line').inner_text()
        mixed=page.locator('#mixed').inner_text()
        assert page_text.count('privateMarker literal code')==1
        assert page_text.count('privateMarker original brand')==1
        assert mixed.count('privateMarker mixed literal')==1
        assert '译文 Read the handbook' in page_text and '译文 after the example.' in page_text
        assert '译文 Public text before' in mixed and '译文 keeps the node.' in mixed
        assert page.locator('#normal-link').inner_text()=='译文 Original manual label'
        assert page.locator('#mixed-link').inner_text()=='译文 Original mixed label'
        assert page.evaluate("""()=>originalLinks.every(link=>link===document.getElementById(link.id)&&
            link.getAttribute('href')==='#privateMarker-public-target')""")
        visible=page.locator('#line span[lang="zh-Hans"]:visible').all_inner_texts()
        assert len(visible)>=4
        assert page.locator('#line > '+MARK+'[style*="display: none"]').count()==1

    target_view()
    # 真实用户动作保留原链接事件和默认同页导航。
    page.locator('#normal-link').click()
    page.wait_for_url('**#privateMarker-public-target')
    page.evaluate("history.replaceState({},'',location.pathname)")
    page.locator('#normal-link').focus()
    page.keyboard.press('Tab')
    assert page.evaluate('document.activeElement===originalLinks[1]')
    page.keyboard.press('Enter')
    page.wait_for_url('**#privateMarker-public-target')
    assert page.evaluate('linkActivations')==['normal-link','code-link']
    page.evaluate("history.replaceState({},'',location.pathname)")
    mode('source')
    original_text=page.locator('#line').inner_text()
    assert 'Read the handbook' in original_text and '译文' not in original_text
    assert page.locator('#normal-link').inner_text()=='Original manual label'
    assert not page.locator('#line').evaluate("""node=>node.querySelectorAll('[data-ft-translation][lang]').length""")
    mode('dual')
    target_view()
    mode('source')
    stop(ctx,page,worker)
    assert page.locator('main').inner_html()==before
    assert page.evaluate('originalLinks.every(link=>link===document.getElementById(link.id))')
    assert len(mock.batches)==sent
    page.close()
    return {'ordinaryClick':True,'protectedEnter':True,'originalLinkNodes':3,'restoredHtml':True,
            'newRequestsOnModeSwitch':0,'protectedTextOrHrefPosts':0}


def target_source_mutation(ctx,worker,mock):
    page=create(ctx,mock,'target-mutation',
                '<main><p id="changing"><code id="untouched">privateMarker retained</code> '
                'Initial public wording.</p></main>')
    page.locator('#changing').evaluate("""el=>{
        window.sourceNode=[...el.childNodes].find(node=>node.nodeType===3&&node.data.trim());
    }""")
    begin(ctx,page,worker,mock)
    mock.wait(page,lambda:page.locator('#changing > '+MARK).count()==1,'initial source translated')
    pop=public.popup(ctx,page,worker)
    assert pop.set('#pageDisplay','target')=='target'
    pop.close()
    mock.wait(page,lambda:'译文 Initial public wording.' in page.locator('#changing').inner_text(),'target projected')
    first=len(mock.batches)
    page.evaluate("sourceNode.data=' New wording from the website.'")
    mock.wait(page,lambda:'译文 New wording from the website.' in page.locator('#changing').inner_text(),
              'live edited wording translated')
    assert mock.batches[first:]==[['New wording from the website.']]
    pop=public.popup(ctx,page,worker)
    assert pop.set('#pageDisplay','source')=='source'
    pop.close()
    assert page.evaluate("""()=>sourceNode.parentNode.id==='changing'&&
        sourceNode.data===' New wording from the website.'""")
    assert 'Initial public wording.' not in page.locator('#changing').inner_text()
    stop(ctx,page,worker)
    page.close()
    return {'siteTextIdentityRestored':True,'userEditPreserved':True,'requestsForNewWording':1}


def scroll_lane(ctx, worker, mock):
    start = len(mock.batches)
    body = ('<main style="min-height:5600px"><p id="ahead" style="position:absolute;top:1140px">'
            'Near scroll specimen.</p>'
            '<p id="jump" style="position:absolute;top:3500px">Newly visible jump specimen.</p></main>')
    page = create(ctx,mock,'prefetch',body)
    mock.release = False
    begin(ctx,page,worker,mock)
    mock.wait(page,lambda:len(mock.batches)>start,'prefetch beyond old margin')
    assert mock.batches[start] == ['Near scroll specimen.']
    # 第一个网络槽挂起时，滚入视口的正文仍能拿到剩下的请求槽。
    page.evaluate('window.scrollTo(0,3200)')
    mock.wait(page,lambda:len(mock.batches)==start+2,'visible row uses second slot')
    assert mock.batches[start+1] == ['Newly visible jump specimen.']
    mock.release = True
    mock.wait(page,lambda:page.locator('#jump > '+MARK).count()==1,'scrolled result painted')
    first_scroll = len(mock.batches)
    page.evaluate('window.scrollTo(0,900)')
    mock.wait(page,lambda:page.locator('#ahead > '+MARK).count()==1,'prefetch reused on reverse scroll')
    assert len(mock.batches)==first_scroll
    stop(ctx,page,worker)
    page.close()
    return {'firstPrefetchDistanceApproxPx':330,'foregroundRequestWhilePrefetchPending':True,
            'repeatOnRevisit':0}


def journal_navigation(ctx,worker,mock):
    html = '''<header><h1>Example journal</h1><p id="badge">Open access</p></header>
    <nav id="journal-nav">
      <button type="button">Articles and issues</button>
      <form role="search"><input type="search" placeholder="Search in this journal" value="privateMarker query">
        <button>Search this journal</button></form>
      <a id="submit" href="#journal-destination">Submit your article
        <svg id="arrow" aria-hidden="true" width="12" height="12"><title>privateMarker icon label</title>
          <path d="M0 0 L10 10"></path></svg></a>
      <a id="guide" href="#journal-destination">Guide for authors</a>
      <a id="hidden-link" hidden href="#journal-destination">privateMarker hidden link</a>
      <a class="skip-inline" href="#journal-destination">privateMarker excluded link</a>
      <a id="complex" href="#journal-destination">Do not send complex icon label
        <svg aria-hidden="true" width="12" height="12"><foreignObject width="12" height="12">
          <input value="privateMarker embedded value"></foreignObject></svg></a>
    </nav>
    <main><h2 id="journal-destination">Journal description</h2>
      <nav><a href="#journal-destination">Article contents menu</a></nav>
      <p id="outside"><a href="#journal-destination">In-body author guidance
        <svg aria-hidden="true" width="12" height="12"><title>privateMarker body icon</title></svg></a></p></main>'''
    allow_config(worker,'main')
    page=create(ctx,mock,'journal-navigation',html)
    snapshot=page.locator('body').inner_html()
    page.evaluate("""()=>{
        const link=document.getElementById('submit'),icon=document.getElementById('arrow');
        window.journalLink=link;
        window.journalIcon=icon;
        window.journalClicks=0;
        link.addEventListener('click',event=>{if(event.isTrusted)window.journalClicks++;});
    }""")
    start=len(mock.batches)
    pop,_=reader.popup_start(ctx,page,worker,'main')
    mock.wait(page,lambda:page.locator('#outside > '+MARK).count()==1,'body link with decorative icon')
    default_text=[line for rows in mock.batches[start:] for line in rows]
    assert 'In-body author guidance' in default_text
    assert not any(line in default_text for line in (
        'Open access','Submit your article','Guide for authors','Article contents menu'))
    assert not page.locator('#badge > '+MARK).count() and not page.locator('#journal-nav '+MARK).count()
    pop.close()
    stop(ctx,page,worker)

    start=len(mock.batches)
    begin(ctx,page,worker,mock)
    mock.wait(page,lambda:all(page.locator(sel+' > '+MARK).count()==1 for sel in ('#badge','#submit','#guide')),
              'whole-page masthead and navigation links')
    pop=public.popup(ctx,page,worker)
    assert pop.set('#pageDisplay','target')=='target'
    mock.wait(page,lambda:page.locator('#submit > span[lang="zh-Hans"]:visible').count()==1,'translated link text')
    assert page.evaluate("journalLink===document.getElementById('submit') && journalIcon===document.getElementById('arrow')")
    assert page.locator('#submit').get_attribute('href')=='#journal-destination'
    pop.close()
    page.locator('#submit').press('Enter')
    mock.wait(page,lambda:page.evaluate('journalClicks')==1,'original link still activates via Enter')
    sent=[line for rows in mock.batches[start:] for line in rows]
    assert all(sent.count(label)==1 for label in ('Open access','Submit your article','Guide for authors')),sent
    assert sent.count('Articles and issues')==1 and sent.count('Search this journal')==1
    protected=('Search in this journal','privateMarker','Do not send complex icon label')
    assert not any(label in line for label in protected for line in default_text+sent)
    assert page.locator('input[type=search]').input_value()=='privateMarker query'
    assert page.locator('input[type=search]').get_attribute('placeholder')=='Search in this journal'
    stop(ctx,page,worker)
    assert page.locator('body').inner_html()==snapshot
    page.close()
    return {'bodyNavigationPosts':0,'wholePageMastheadAndLinks':3,
            'protectedPosts':0,'originalIconAndKeyboardLink':True,'restoredDom':True}


def visible_interface(ctx,worker,mock):
    url='https://interface.ft-lab.test/library'
    mock.docs[url]=reader.sheet("""<header>
    <nav><a href="#body-text">Library catalog entries</a>
      <a role="button" id="menu" href="#body-text">Browse article collections</a>
      <div id="menu-items" hidden><button role="menuitem" id="recent">Browse recent periodicals</button></div></nav>
    <form id="search-form" role="search">
      <label for="terms"><span>Find publications </span><span>by keyword</span></label>
      <input id="terms" placeholder="privateMarker filled placeholder">
      <label for="journal">Journal title query</label><input id="journal">
      <label for="author">Author name query</label><input id="author">
      <button id="search" type="submit" name="action" value="privateMarker submit value">
        <svg id="search-icon" focusable="false" width="16" height="16">
          <title>privateMarker icon</title><path d="M1 1L12 12"></path></svg>
        <span aria-hidden="true">privateMarker decorative span</span><span>Search publications</span></button>
      <input id="filter" type="search" placeholder="Filter indexed collections">
      <input hidden value="privateMarker hidden value">
      <ul role="listbox"><li role="option">privateMarker past query suggestion</li></ul>
    </form></header>
    <main>
      <img id="banner" alt="privateMarker image words">
      <button role="tab" id="carousel">Current featured collection</button>
      <button id="interactive-icon">Keep the embedded control
        <svg focusable="false" width="24" height="16"><foreignObject width="24" height="16">
          <input value="privateMarker nested entry"></foreignObject></svg></button>
      <h1 id="discover">Explore the scientific library</h1>
      <svg width="210" height="30"><title>privateMarker SVG title</title>
        <text id="chart-label" x="2" y="20">Published journals by topic</text></svg>
      <div role="tablist"><button role="tab">Research papers</button>
        <button role="tab">Reference books</button></div>
      <p id="body-text">Ordinary public research prose continues here.</p>
      <p translate="no">privateMarker protected passage</p>
      <form id="account-form"><label for="password">privateMarker credential label</label>
        <input id="password" type="password" placeholder="privateMarker password hint">
        <button>privateMarker account action</button></form>
    </main>""")
    page=ctx.new_page()
    page.goto(url)
    page.locator('#terms').fill('privateMarker query')
    page.locator('#journal').fill('privateMarker journal')
    page.locator('#author').fill('privateMarker author')
    page.evaluate("""() => {
        window.originalFields=[...document.querySelectorAll('form input')];
        window.originalSearch=document.getElementById('search');
        window.originalSearchIcon=document.getElementById('search-icon');
        window.searchSubmissions=0;
        document.getElementById('menu').addEventListener('click',event=>{
            event.preventDefault();
            const list=document.getElementById('menu-items');
            list.hidden=!list.hidden;
        });
        document.getElementById('search-form').addEventListener('submit',event=>{
            event.preventDefault();
            window.searchSubmissions++;
        });
    }""")
    snapshot=page.locator('body').inner_html()
    start=len(mock.batches)
    page.wait_for_timeout(160)
    assert len(mock.batches)==start
    pop=public.popup(ctx,page,worker)
    pop.scope('all')
    assert pop.set('#pageSource','auto')=='auto'
    assert pop.press('#run')
    translated={
        '#menu':'Browse article collections',
        'label[for=terms]':'Find publications by keyword',
        'label[for=journal]':'Journal title query',
        'label[for=author]':'Author name query',
        '#search span:last-child':'Search publications',
        '#carousel':'Current featured collection',
        '#chart-label':'Published journals by topic'
    }
    def interface_ready():
        return all(page.locator(sel).text_content().strip()=='译文 '+value for sel,value in translated.items()) and \
            page.locator('#filter').get_attribute('placeholder')=='译文 Filter indexed collections'
    mock.wait(page,lambda:interface_ready() and page.locator('#body-text > '+MARK).count()==1,
              'generic visible texts including controls, search hint and SVG')
    assert page.locator('div[role=tablist] button').all_inner_texts()==['译文 Research papers','译文 Reference books']
    assert page.locator('#discover > '+MARK).count()==1
    assert page.locator('#banner').get_attribute('alt')=='privateMarker image words'
    sent=[line for rows in mock.batches[start:] for line in rows]
    assert all(sent.count(value)==1 for value in translated.values()),sent
    assert 'Filter indexed collections' in sent and not any('privateMarker' in line for line in sent)
    assert 'Keep the embedded control' not in sent
    assert page.locator('#search-icon').evaluate('icon=>icon===window.originalSearchIcon')
    assert page.locator('#search-icon path').count()==1
    assert page.locator('#search').get_attribute('value')=='privateMarker submit value'
    assert pop.set('#pageDisplay','target')=='target'
    assert interface_ready()
    assert pop.set('#pageDisplay','source')=='source'
    mock.wait(page,lambda:page.locator('#search span:last-child').inner_text()=='Search publications' and
              page.locator('#filter').get_attribute('placeholder')=='Filter indexed collections','restore controls and hints')
    assert pop.set('#pageDisplay','dual')=='dual'
    mock.wait(page,interface_ready,'resume interface from memory')
    pop.close()
    page.locator('#search').click()
    page.locator('#terms').press('Enter')
    assert page.evaluate('searchSubmissions')==2
    assert page.evaluate("""()=>window.originalFields.every((el,i)=>el===document.querySelectorAll('form input')[i])&&
        originalSearch===document.getElementById('search')""")
    assert [page.locator('#'+key).input_value() for key in ('terms','journal','author')]==[
        'privateMarker query','privateMarker journal','privateMarker author']
    assert [line for rows in mock.batches[start:] for line in rows]==sent
    assert 'Browse recent periodicals' not in sent
    menu=page.locator('#menu')
    menu.click()
    mock.wait(page,lambda:page.locator('#recent').text_content()=='译文 Browse recent periodicals','opened menu translates')
    after_menu=[line for rows in mock.batches[start:] for line in rows]
    assert after_menu==sent+['Browse recent periodicals']
    menu.press('Enter')
    mock.wait(page,lambda:page.locator('#recent').text_content()=='Browse recent periodicals','hidden menu restores')
    menu.press('Enter')
    mock.wait(page,lambda:page.locator('#recent').text_content()=='译文 Browse recent periodicals','opened menu reuses cache')
    assert [line for rows in mock.batches[start:] for line in rows]==after_menu
    menu.press('Enter')
    stop(ctx,page,worker)
    assert page.locator('body').inner_html()==snapshot
    worker.evaluate("chrome.storage.local.remove('ftPageLanguages')")
    page.close()
    return {'wholePageScope':True,'interfaceLabelsAndHint':10,'privateOrInputValuePosts':0,
            'nativeMouseAndKeyboardSubmit':True,'sameFieldsButtonAndIcon':True,'restoredDom':True,
            'displaySwitchPosts':0,'menuReopenPosts':0}


def invalid_path(ctx,worker,mock):
    start = len(mock.batches)
    page = create(ctx,mock,'private','<main><p>'+LONG+'</p><div>'+MIXED+'</div></main>')
    pop = public.popup(ctx,page,worker)
    assert pop.eval('document.querySelector("#run").disabled')
    assert pop.eval("send('begin',{kind:'page',source:'en',provider:'microsoft',scope:'all'})")=={
        'ok':False,'error':'site-path'}
    pop.close()
    assert len(mock.batches)==start and not page.locator(MARK).count()
    page.close()


if __name__=='__main__':
    with public.session() as (ctx,worker,audit):
        audit.engine='microsoft'
        mock=Lab(ctx)
        result={'chrome':ctx.browser.version,'clampedDescriptions':clamped_descriptions(ctx,worker,mock),
                'coverage':coverage(ctx,worker,mock),
                'inlinePreservation':inline_preservation(ctx,worker,mock),'targetDisplay':target_display(ctx,worker,mock),
                'journalNavigation':journal_navigation(ctx,worker,mock),
                'visibleInterface':visible_interface(ctx,worker,mock),
                'targetSourceMutation':target_source_mutation(ctx,worker,mock),'scheduling':scroll_lane(ctx,worker,mock)}
        invalid_path(ctx,worker,mock)
        assert audit.ft==audit.violation==mock.blocked==0
        result.update(mock=mock.summary(),excludedRouteRequests=0,realProviderRequests=0)
        print(json.dumps(result,ensure_ascii=False),flush=True)
