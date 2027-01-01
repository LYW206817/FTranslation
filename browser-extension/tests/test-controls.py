"""Real MV3 player controls in a disposable Chrome. All fixtures, tracks and replies are local.
Use --shots <existing directory> only with generated media. Never capture real subtitle text.
"""
import argparse
import importlib.util
import json
import tempfile
import time
from pathlib import Path

BASE=Path(__file__).resolve().parent
spec=importlib.util.spec_from_file_location('direct',BASE/'test-direct.py')
d=importlib.util.module_from_spec(spec)
spec.loader.exec_module(d)
fx=d.fx


class Controls:
    """Locate controls within our two closed shadow trees, then use trusted mouse and keyboard events."""
    def __init__(self,ctx,p):
        self.page=p
        self.cdp=ctx.new_cdp_session(p)

    def tree(self,launcher=False):
        dom=self.cdp.send('DOM.getDocument',{'depth':1})['root']['nodeId']
        selector='[data-ft-launcher]' if launcher else '[data-ft-controls]'
        node=self.cdp.send('DOM.querySelector',{'nodeId':dom,'selector':selector})['nodeId']
        if not node:return {}
        host=self.cdp.send('DOM.describeNode',{'nodeId':node,'pierce':True,'depth':-1})['node']
        return host['shadowRoots'][0]

    def find(self,name):
        def walk(tree):
            attrs=tree.get('attributes',[])
            if dict(zip(attrs[::2],attrs[1::2])).get('data-ft-ui')==name:return tree
            for child in tree.get('children',[]):
                val=walk(child)
                if val:return val
        return walk(self.tree(name in ('open','quick')))

    def inspect(self,name,expression):
        """Read the rendered extension control. All writes still go through the user-facing inputs."""
        node=self.find(name)
        remote=self.cdp.send('DOM.resolveNode',{'backendNodeId':node['backendNodeId']})['object']['objectId']
        try:
            value=self.cdp.send('Runtime.callFunctionOn',{'objectId':remote,
                'functionDeclaration':'function(){return ('+expression+')}','returnByValue':True})
            assert 'exceptionDetails' not in value
            return value['result']['value']
        finally:
            self.cdp.send('Runtime.releaseObject',{'objectId':remote})

    def visible(self,name):
        tree=self.find(name)
        if not tree:return False
        try:
            model=self.cdp.send('DOM.getBoxModel',{'backendNodeId':tree['backendNodeId']})['model']
            return model['width']>0 and model['height']>0
        except Exception:return False

    def point(self,name,frac=.5):
        node=self.find(name)
        assert node,'missing control '+name
        arg={'backendNodeId':node['backendNodeId']}
        self.cdp.send('DOM.scrollIntoViewIfNeeded',arg)
        self.page.wait_for_timeout(75)
        box=self.cdp.send('DOM.getBoxModel',arg)['model']['border']
        return (box[0]+(box[2]-box[0])*frac,(box[1]+box[5])/2)

    def click(self,name,frac=.5):
        self.page.mouse.click(*self.point(name,frac))
        self.page.wait_for_timeout(110)


def decorate(p,kind):
    p.evaluate("""kind=>{
      const yt=kind==='y',b=kind==='b';
      const player=document.querySelector(yt?'#movie_player':b?'#bilibili-player .bpx-player-video-area':'[data-e2e=feed-video]');
      window.player=player;
      document.body.style='margin:0;background:#14212a;display:grid;place-items:center;min-height:100vh';
      player.style.cssText='position:relative;overflow:hidden;isolation:isolate;background:#111b22;'+
         (yt||b?'width:100%;aspect-ratio:16/9':'width:346px;height:620px');
      if(yt){player.style.width='960px';player.querySelector('.bpx-player-video-area').style.position='static';}
      const v=document.querySelector('video');
      v.style.cssText='width:100%;height:100%;position:absolute;inset:0;display:block;object-fit:cover';
      const wrap=document.querySelector('.ytp-caption-window-container');
      if(wrap)wrap.style='position:absolute;bottom:80px;left:50%;color:white;transform:translateX(-50%)';
      const bar=document.createElement('div');bar.id='bar';
      bar.style.cssText='display:flex;justify-content:space-between;align-items:center;position:absolute;bottom:0;left:0;right:0;height:48px;background:linear-gradient(transparent,#0d1821e8);padding:0 18px;color:#f6f8fa;font:14px Segoe UI';
      const left=document.createElement('div');left.textContent='Ⅱ     ┃    0:00  /  0:32';bar.append(left);
      const right=document.createElement('div');right.style.cssText='height:100%;display:flex;align-items:center;gap:9px';
      if(b||yt){
        right.className=yt?'ytp-right-controls':'bpx-player-control-bottom-right';
        const inner=yt?right.appendChild(document.createElement('div')):right;
        if(yt){inner.className='ytp-right-controls-left';inner.style=right.style.cssText;}
        const ref=document.createElement('button');ref.className=yt?'ytp-subtitles-button':'bpx-player-ctrl-quality';
        ref.textContent=yt?'CC':'高清';ref.style='font:600 14px Segoe UI;border:1px solid #fff9;color:white;background:none;border-radius:4px';
        if(yt)ref.setAttribute('aria-pressed','true');
        if(b){
          right.style.cssText+=';height:35px;align-self:flex-start;align-items:flex-start';
          ref.style.cssText+=';padding:0;border:0;height:var(--native-button-height,22px);display:flex;align-items:flex-start';
          const quality=document.createElement('span');quality.className='bpx-player-ctrl-quality-result';
          quality.style='display:block;line-height:var(--native-row-height,22px)';quality.textContent=ref.textContent;
          ref.replaceChildren(quality);
        }
        inner.append(ref);
        const sub=document.createElement('div');
        if(b)sub.className='bpx-player-ctrl-subtitle';
        sub.textContent=b?'字幕':'1×';inner.append(sub);
      }
      bar.append(right);player.append(bar);
      if(b){
        const ad=document.createElement('div');ad.className='bpx-player-video-ad';
        ad.hidden=true;ad.append(document.createElement('video'));player.prepend(ad);
        const other=document.createElement('div');other.id='immersive-translate-caption-window';player.append(other);
      }
      if(kind==='t'){
        player.querySelector('[data-e2e="video-closed-caption"]')?.remove();
        const chrome=player.appendChild(document.createElement('div'));
        chrome.dataset.e2e='anchoring-chrome-host';
        const description=chrome.appendChild(document.createElement('div'));
        description.dataset.e2e='anchoring-description-layer';
        const caption=description.appendChild(document.createElement('div'));
        caption.dataset.e2e='video-closed-caption';
        caption.style.cssText='position:absolute;left:10%;bottom:8%;color:white';
        caption.textContent='Platform caption';
        const overlay=player.appendChild(document.createElement('div'));
        overlay.className='imt-caption-container';
        overlay.textContent='Existing subtitle overlay';
        const adjacent=document.createElement('div');
        adjacent.dataset.e2e='anchoring-player-column';
        adjacent.style.cssText='position:fixed;top:0;left:0;pointer-events:none';
        adjacent.append(caption.cloneNode(true));
        player.after(adjacent);
      }
      window.clicks=0;player.addEventListener('click',()=>window.clicks++);
    }""",kind)
    d.tick(p,lambda:p.locator('[data-ft-launcher]').count()==1,'one entry',3300)
    if kind!='t':
        d.tick(p,lambda:p.locator('[data-ft-launcher][data-placement=bar]').count()==1,'control bar',3300)
        cls='ytp-subtitles-button' if kind=='y' else 'bpx-player-ctrl-quality'
        assert p.eval_on_selector('[data-ft-launcher]','el=>el.nextElementSibling.className')==cls
    else:
        assert p.locator('[data-ft-launcher][data-placement=corner]').count()==1
    assert p.evaluate("document.querySelector('[data-ft-controls]').shadowRoot===null")


def check_bilibili_alignment(page,ui):
    toolbar=page.locator('.bpx-player-control-bottom-right')
    svg_center="((r)=>r.top+r.height/2)(this.querySelector('svg').getBoundingClientRect())"
    for toolbar_height,button_height,row_height in ((35,22,22),(45,43,32),(35,22,22)):
        toolbar.evaluate("""(el,[bar,button,row])=>{
          el.style.height=bar+'px';el.style.setProperty('--native-button-height',button+'px');
          el.style.setProperty('--native-row-height',row+'px');
        }""",[toolbar_height,button_height,row_height])
        native=toolbar.locator('.bpx-player-ctrl-quality-result').bounding_box()
        center=native['y']+native['height']/2
        d.tick(page,lambda:all(abs(ui.inspect(name,svg_center)-center)<1 for name in ('quick','open')),
               f'Bilibili FT controls center in the {row_height}px row',2400)


def run(ctx,p,sw,a,shots):
    ui=Controls(ctx,p)
    errors=[]
    p.on('pageerror',lambda e:errors.append(e.name))
    def photo(tag):
        if shots:p.locator('#movie_player,.bpx-player-video-area,[data-e2e="feed-video"]').first.screenshot(path=shots/('player-'+tag+'.png'))
    def load(kind):
        p.goto({'y':fx.Y,'b':fx.B,'t':fx.T}[kind]);p.bring_to_front()
        p.wait_for_function('v.readyState>=2',timeout=6000);decorate(p,kind)
    def open_menu():
        if not ui.visible('close'):ui.click('open')
        assert ui.visible('close')
    def begin():
        open_menu();ui.click('start')
        d.tick(p,lambda:d.info(sw).get('active'),'player activation',4000)
    def end():
        open_menu();ui.click('stop')
        d.tick(p,lambda:not d.status(sw)['running'],'trusted stop',4500)
        assert not p.locator('[data-ft-bilingual]').count() and not d.status(sw)['armed']
    def wait_state(state):
        d.tick(p,lambda:d.info(sw).get('availability')==state,'state '+state,5400)
    def caption_style():
        return p.locator('[data-ft-bilingual] .box').evaluate("""box=>{
          const src=getComputedStyle(box.querySelector('.src')),out=getComputedStyle(box.querySelector('.out'));
          return {source:parseFloat(src.fontSize),target:parseFloat(out.fontSize),sourceWeight:+src.fontWeight,
            targetWeight:+out.fontWeight,sourceColor:src.color,targetColor:out.color,
            flow:getComputedStyle(box).flexDirection,wrap:getComputedStyle(box).textWrapStyle,
            shade:Number(box.style.getPropertyValue('--shade')),overflow:box.scrollWidth>box.clientWidth+1};
        }""")
    def tiktok_cc_visibility():
        return p.locator('[data-e2e="video-closed-caption"]').evaluate_all(
            'nodes=>nodes.map(node=>getComputedStyle(node).visibility)')
    def sync_tiktok_native():
        p.evaluate("""text=>{
          const caption=player.querySelector('[data-e2e="video-closed-caption"]');
          const sync=()=>{const line=v.currentTime%2<1.8?text[Math.floor(v.currentTime/2)]||'':'';
            if(caption.textContent!==line)caption.textContent=line;};
          v.addEventListener('timeupdate',sync);v.addEventListener('seeked',sync);sync();
        }""",[d.line(i) for i in range(12)])
    def test_media(kind):
        start_n=len(a.calls)
        load(kind)
        if kind=='b':check_bilibili_alignment(p,ui)
        if kind=='t':
            assert tiktok_cc_visibility()==['visible','visible']
            sync_tiktok_native()
        p.evaluate("""()=>{document.querySelector('[data-ft-launcher]').click();
          document.dispatchEvent(new CustomEvent('video-start'));document.querySelector('[data-ft-controls]').click();}""")
        p.wait_for_timeout(180)
        assert not ui.visible('close') and not d.status(sw)['running']
        p.evaluate('window.clicks=0')
        open_menu();photo(kind+'-start')
        assert len(a.calls)==start_n
        ui.click('start')
        d.tick(p,lambda:d.info(sw).get('active'),'player authorization')
        if kind!='t':p.evaluate('track()')
        d.tick(p,lambda:d.info(sw).get('rows')==12,'track read')
        p.wait_for_timeout(390)
        assert len(a.calls)==start_n,'sent while paused'
        p.evaluate('v.play()')
        d.tick(p,lambda:d.info(sw).get('cache')==12 and d.view(p)['translated'],'dual prefetch')
        p.evaluate('v.pause()')
        assert len(a.calls)==start_n+2
        if kind=='b':
            assert p.eval_on_selector('#immersive-translate-caption-window','e=>getComputedStyle(e).visibility')=='hidden'
        if kind=='t':
            assert tiktok_cc_visibility()==['hidden','visible']
            assert p.eval_on_selector('.imt-caption-container','e=>getComputedStyle(e).visibility')=='hidden'
        default=caption_style()
        assert default['target']>default['source'] and default['targetWeight']>default['sourceWeight']
        assert default['targetColor']=='rgb(255, 255, 255)' and 0<default['shade']<.7
        assert not default['overflow'] and default['wrap']=='balance'
        photo(kind+'-dual')
        open_menu()
        ui.click('mode-target')
        get_lines="""()=>{const sr=document.querySelector('[data-ft-bilingual]').shadowRoot;
          return ['.src','.out'].map(cls=>sr.querySelector(cls).hidden)}"""
        assert p.evaluate(get_lines)==[True,False]
        ui.click('mode-source');assert p.evaluate(get_lines)==[False,True]
        ui.click('mode-dual');assert p.evaluate(get_lines)==[False,False]
        photo(kind+'-active')
        ui.click('styleTab')
        ui.click('targetColor-yellow');ui.click('sourceColor-blue')
        ui.click('sourceSize',.25);ui.click('targetSize',.78)
        ui.click('reverse');ui.click('opacity',.57);ui.click('position',.36)
        values=sw.evaluate("async()=>(await chrome.storage.local.get('ftCaptionStyle')).ftCaptionStyle")
        assert values['targetColor']=='yellow' and values['sourceColor']=='blue' and values['reverse']
        assert values['targetSize']>values['sourceSize'] and 42<=values['opacity']<=68
        painted=caption_style()
        assert painted['flow']=='column-reverse' and painted['shade']==values['opacity']/100
        assert painted['targetColor']!=default['targetColor'] and painted['sourceColor']!=default['sourceColor']
        assert set(values)=={'sourceSize','targetSize','sourceColor','targetColor','opacity','position','horizontal','reverse','outline','desktopHint'}
        assert d.storage(sw)['local']==['ftCaptionStyle']
        photo(kind+'-style')
        ui.click('move')
        box=p.locator('[data-ft-bilingual] .box')
        bb=box.bounding_box();assert bb
        x=bb['x']+bb['width']/2;y=bb['y']+bb['height']/2
        if kind=='y':
            p.mouse.move(x,y);p.mouse.down();p.mouse.move(x,y-32,steps=4)
            p.keyboard.press('Escape');p.mouse.move(x,y-50);p.mouse.up();p.wait_for_timeout(140)
            assert abs(box.bounding_box()['y']-bb['y'])<2
            assert sw.evaluate("async()=>(await chrome.storage.local.get('ftCaptionStyle')).ftCaptionStyle.position")==values['position']
            open_menu();ui.click('styleTab');ui.click('move')
        p.mouse.move(x,y);p.mouse.down();p.mouse.move(x+42,y-57,steps=6);p.mouse.up();p.wait_for_timeout(170)
        assert box.bounding_box()['y']<bb['y']-42,'caption drag'
        assert box.bounding_box()['x']>bb['x']+25,'horizontal caption drag'
        assert len(a.calls)==start_n+2
        open_menu();ui.click('styleTab');ui.click('reset');p.keyboard.press('Escape')
        assert not ui.visible('close') and not d.storage(sw)['local']
        assert caption_style()==default
        if kind!='t':
            p.evaluate("""()=>{const bar=document.getElementById('bar');const copy=bar.cloneNode(true);
              copy.querySelector('[data-ft-launcher]').remove();bar.replaceWith(copy);}""")
            p.wait_for_timeout(920)
            assert p.locator('[data-ft-launcher]').count()==1 and ui.visible('open')
        assert p.evaluate('clicks')==0,'player click leaked from UI'
        p.evaluate('player.requestFullscreen()')
        p.wait_for_function("document.fullscreenElement===player")
        open_menu()
        assert p.evaluate("player.contains(document.querySelector('[data-ft-controls]')) && player.contains(document.querySelector('[data-ft-bilingual]'))")
        photo(kind+'-fullscreen')
        ui.click('close');p.evaluate('document.exitFullscreen()')
        p.evaluate('v.currentTime=12.35;v.playbackRate=2;v.play()')
        d.tick(p,lambda:d.view(p)['target']==107,'seek cache')
        p.evaluate('v.pause()')
        assert len(a.calls)==start_n+2
        end();assert d.empty(p,sw)
        assert p.evaluate("!document.querySelector('.ytp-caption-window-container') || getComputedStyle(document.querySelector('.ytp-caption-window-container')).visibility==='visible'")
        if kind=='b':
            assert p.eval_on_selector('#immersive-translate-caption-window','e=>getComputedStyle(e).visibility')=='visible'
        if kind=='t':
            assert tiktok_cc_visibility()==['visible','visible']
            assert p.eval_on_selector('.imt-caption-container','e=>getComputedStyle(e).visibility')=='visible'
        print(kind,'toolbar + trusted start + full track + two batches + modes + styling + drag + rebuild + fullscreen + seek + stop',flush=True)

    def test_panel():
        load('t')
        p.emulate_media(color_scheme='light')
        open_menu()
        def surface():
            return ui.inspect('theme',"getComputedStyle(this.closest('section')).backgroundColor")
        def change(key,*keys):
            ui.click(key)
            assert ui.inspect(key,"this.matches(':open')"),key
            for stroke in keys:p.keyboard.press(stroke)
            p.keyboard.press('Enter')
            d.tick(p,lambda:not ui.inspect(key,"this.matches(':open')"),key+' committed')
        white,night='rgb(255, 255, 255)','rgb(30, 36, 46)'
        assert surface()==white
        assert ui.inspect('quick',"this.querySelectorAll('svg.ft-logo path').length")==2
        assert ui.inspect('styleTab',"""this.parentElement.previousElementSibling.matches('svg.ft-logo') &&
            this.parentElement.nextElementSibling.matches('svg.mark') &&
            this.parentElement.nextElementSibling.getBoundingClientRect().width>30""")
        # The feed navigation sits outside the player's own stacking context.
        x,y=ui.point('desktopHint')
        p.evaluate("""([x,y])=>{const n=document.createElement('button'); n.id='feed-nav';
            n.style='position:fixed;width:40px;height:40px;z-index:100;top:'+(y-20)+'px;left:'+(x-20)+'px';
            document.body.append(n)}""",[x,y])
        hit=lambda:p.evaluate("([x,y])=>document.elementFromPoint(x,y)===document.querySelector('[data-ft-controls]')",[x,y])
        assert hit(),'the site control must not cover FT controls'
        ui.click('provider')
        assert ui.inspect('provider',"""this.matches(':open') && this.options.length===3 &&
            [...this.options].every(o=>o.querySelector('svg')&&o.getBoundingClientRect().height>=32)""")
        p.keyboard.press('ArrowDown');p.keyboard.press('Escape')
        assert ui.visible('close') and ui.inspect('provider',"this.value")=='microsoft'
        change('provider','ArrowDown')
        assert ui.inspect('provider','this.value')=='google'
        change('provider','End')
        assert ui.inspect('provider','this.value')=='pair' and not ui.visible('always')
        change('provider','Home')
        assert ui.visible('always')
        p.emulate_media(color_scheme='dark')
        d.tick(p,lambda:surface()==night,'system appearance')
        change('theme','Home','ArrowDown')
        d.tick(p,lambda:surface()==white,'light override')
        assert sw.evaluate("async()=>(await chrome.storage.local.get('ftVideoPanelTheme')).ftVideoPanelTheme")=='light'
        ui.click('styleTab')
        assert surface()==white and ui.visible('targetSize')
        p.keyboard.press('Escape')
        assert not ui.visible('close') and not hit()
        p.evaluate("document.getElementById('feed-nav').remove()")
        load('t');open_menu()
        assert surface()==white and ui.inspect('theme','this.value')=='light'
        change('theme','End')
        assert surface()==night
        # Global provider changes and panel theme changes must remain independent.
        sw.evaluate("""async()=>chrome.storage.local.set({ftPopupPreferences:{theme:'light',profiles:[],
          providers:{page:'microsoft',input:'microsoft',video:'google'}}})""")
        d.tick(p,lambda:ui.inspect('provider','this.value')=='google','provider sync')
        assert surface()==night
        change('theme','Home')
        d.tick(p,lambda:surface()==white,'follow extension')
        assert d.storage(sw)['local']==['ftPopupPreferences']
        assert sw.evaluate("async()=>(await chrome.storage.local.get('ftPopupPreferences')).ftPopupPreferences.providers.video")=='google'
        sw.evaluate("async()=>chrome.storage.local.remove('ftPopupPreferences')")
        d.tick(p,lambda:surface()==night,'follow system after reset')
        p.emulate_media(color_scheme='light')
        # Even the 212px player must keep the brand and offer the first and last menu choices.
        viewport=p.viewport_size
        p.set_viewport_size({'width':212,'height':222})
        p.evaluate("()=>{player.style.width='212px';player.style.height='222px'}")
        d.tick(p,lambda:ui.inspect('theme',"this.closest('section').classList.contains('slim')"),'narrow player')
        assert ui.inspect('close',"""this.closest('section').scrollWidth===this.closest('section').clientWidth &&
            this.parentElement.querySelector('.mark').getBoundingClientRect().width>=16""")
        for key in ('source','target'):
            ui.click(key)
            assert ui.inspect(key,"""(()=>{
                const menu=this.getRootNode().querySelector('.ft-language-menu:popover-open');
                if(!menu)return false;
                const r=menu.getBoundingClientRect();
                return r.left>=0 && r.right<=innerWidth && r.top>=0 && r.bottom<=innerHeight &&
                    this.getRootNode().activeElement===menu.querySelector('input');
            })()"""),key
            p.keyboard.insert_text('日语')
            assert ui.inspect(key,"""this.getRootNode().querySelector(
                '.ft-language-menu:popover-open [data-highlight]').textContent.includes('Japanese')""")
            p.keyboard.press('Escape')
            assert ui.visible('close') and ui.inspect(key,"this.getRootNode().activeElement===this")
        for key in ('provider','theme'):
            ui.click(key)
            assert ui.inspect(key,"""this.matches(':open') && [...this.options].every(o=>{
                const r=o.getBoundingClientRect();return r.x>=0 && r.right<=innerWidth && r.height>=28;
            })"""),key
            for press,edge in [('Home',0),('End',-1)]:
                p.keyboard.press(press)
                d.tick(p,lambda:ui.inspect(key,f"""(()=>{{
                    const r=[...this.options].at({edge}).getBoundingClientRect();
                    return r.y>=0 && r.bottom<=innerHeight;
                }})()"""),f'{key} {press} option visible')
            p.keyboard.press('Escape')
            assert ui.visible('close')
        p.set_viewport_size(viewport)
        ui.click('close')
        assert not d.status(sw)['running'] and not a.calls and not d.storage(sw)['local']
        print('brand order, picker keyboard and escape, appearance sync and persistence, feed overlap, no grant',flush=True)

    test_panel()
    load('t')
    caption=p.locator('[data-e2e="feed-video"] [data-e2e="video-closed-caption"]')
    set_native=lambda text:caption.evaluate('(node,text)=>node.textContent=text',text)
    set_native(d.line(0))
    start_n=len(a.calls)
    begin();p.evaluate('v.play()')
    d.tick(p,lambda:d.info(sw).get('cache')==12 and d.view(p)['target']==101,'future cues cached, first cue visible')
    p.wait_for_function('v.currentTime>=2.25');p.evaluate('v.pause()')
    d.tick(p,lambda:d.info(sw).get('index')==1,'media clock enters the second cue')
    assert 102 not in (d.view(p)['source'],d.view(p)['target']),'next cue visible while the site still shows the previous line'
    set_native('Room 102 is ready')
    p.wait_for_timeout(200)
    assert d.view(p)['target']!=102,'complete translation visible while the source still has a partial line'
    set_native(d.line(1))
    d.tick(p,lambda:d.view(p)['target']==102,'cached second cue appears with its native line')
    p.evaluate('v.currentTime=4.25')
    d.tick(p,lambda:d.info(sw).get('index')==2,'seek into the third cached cue')
    assert 103 not in (d.view(p)['source'],d.view(p)['target'])
    set_native(d.line(2))
    d.tick(p,lambda:d.view(p)['target']==103,'seek landing waits for the native subtitle too')
    assert len(a.calls)==start_n+2,'waiting for display must not resend cached lines'
    end();assert d.empty(p,sw)
    print('TikTok pretranslated cues wait for the full native cue during playback and after seek',flush=True)

    for kind in ('y','b','t'):test_media(kind)
    n=len(a.calls)

    # Reproduce a Chinese-to-English selection against English subtitles before any cache exists.
    load('y');open_menu();ui.click('source');p.keyboard.insert_text('zh-CN');p.keyboard.press('Enter')
    ui.click('start');d.tick(p,lambda:d.info(sw).get('source')=='zh','explicit direction')
    p.evaluate('track();v.play()');wait_state('language');p.wait_for_timeout(780)
    assert not d.view(p)['translated'] and len(a.calls)==n
    open_menu();assert ui.visible('correct');photo('switch-direction')
    before=sw.evaluate("async()=>{const r=Object.entries(await chrome.storage.session.get(null)).find(([key])=>key.startsWith('ftVideo.'))?.[1];return [r.id,r.until,r.sent]}")
    ui.click('correct')
    d.tick(p,lambda:d.view(p)['translated'],'one-click direction correction')
    after=sw.evaluate("async()=>{const r=Object.entries(await chrome.storage.session.get(null)).find(([key])=>key.startsWith('ftVideo.'))?.[1];return [r.id,r.until,r.sent]}")
    assert before[:2]==after[:2] and after[2]>before[2] and d.info(sw)['source']=='en'
    end();d.empty(p,sw)
    print('wrong direction blocked, one-click correction reuses original grant and deadline',flush=True)
    n=len(a.calls)

    # Existing transcripts are a user-initiated way out of current-line mode. Reuse the
    # initial translation on promotion rather than dispatching the same text twice.
    load('y')
    p.evaluate("""()=>{const section=document.createElement('ytd-video-description-transcript-section-renderer');
      const b=document.createElement('button');b.textContent='Transcript';section.append(b);document.body.append(section);
      window.opens=0;b.onclick=()=>{opens++;panel()};}""")
    begin();p.evaluate('v.play()')
    d.tick(p,lambda:d.view(p)['translated'],'line before transcript')
    p.evaluate('v.pause()');open_menu()
    d.tick(p,lambda:ui.visible('transcript'),'user-initiated transcript option')
    assert p.evaluate('opens')==0 and len(a.calls)==n+1
    photo('line')
    ui.click('transcript')
    d.tick(p,lambda:d.info(sw).get('rows')==12 and d.info(sw).get('kind')=='panel','transcript ready')
    assert p.evaluate('opens')==1 and d.view(p)['translated']
    p.evaluate('v.play()')
    d.tick(p,lambda:d.info(sw).get('cache')==12,'transcript prefetch')
    assert d.info(sw)['sent']==12 and sum(call['batch'] for call in a.calls[n:])==12
    p.evaluate('v.pause()');open_menu();assert not ui.visible('transcript')
    end();d.empty(p,sw)
    print('explicit transcript opens once, current-line cache reused, 12 distinct lines',flush=True)
    n=len(a.calls)

    # A display preference must not quietly enable translation when resetting styles or changing video.
    load('y');open_menu();assert not ui.find('automatic')
    ui.click('mode-source');ui.click('always');ui.click('start')
    d.tick(p,lambda:d.info(sw).get('automatic'),'armed for original only')
    p.evaluate('track();v.play()')
    d.tick(p,lambda:d.info(sw).get('visible'),'original displayed')
    open_menu();ui.click('styleTab');ui.click('reset');ui.click('close')
    p.wait_for_timeout(1000)
    assert d.info(sw)['display']=='source' and len(a.calls)==n
    p.goto(d.Y2);p.bring_to_front();p.wait_for_function('v.readyState>=2')
    decorate(p,'y');d.tick(p,lambda:d.info(sw).get('automatic'),'auto regrant')
    p.evaluate('track();v.play()');p.wait_for_timeout(1300)
    assert d.info(sw)['display']=='source' and len(a.calls)==n
    open_menu();ui.click('mode-dual')
    d.tick(p,lambda:d.view(p)['translated'],'explicit switch to dual')
    end();assert d.empty(p,sw)
    print('source only across style reset + automatic navigation, no translation before consent',flush=True)
    n=len(a.calls)

    # Empty time alone is not evidence. Explicit unavailability must survive the debounce.
    load('y')
    p.evaluate("""()=>{window.silence=true;const cc=document.querySelector('.ytp-subtitles-button');
      cc.setAttribute('aria-pressed','false');v.play();}""")
    begin();wait_state('disabled');p.wait_for_timeout(1250)
    assert not ui.visible('continue')
    p.evaluate("""()=>{const cc=document.querySelector('.ytp-subtitles-button');cc.setAttribute('aria-disabled','true');
      cc.title='Subtitles/closed captions unavailable';player.classList.add('ad-showing');}""")
    wait_state('ad');p.wait_for_timeout(1250);assert not ui.visible('continue')
    p.evaluate("player.classList.remove('ad-showing')")
    wait_state('absent');d.tick(p,lambda:ui.visible('continue'),'no track prompt')
    photo('none');ui.click('how');photo('guide')
    assert not p.evaluate('v.paused') and not d.storage(sw)['local'] and len(a.calls)==n
    ui.click('continue');p.wait_for_timeout(1450);assert not ui.visible('continue')
    p.evaluate("""()=>{window.silence=false;const cc=document.querySelector('.ytp-subtitles-button');
      cc.setAttribute('aria-pressed','true');cc.removeAttribute('aria-disabled');cc.title='CC';track();}""")
    wait_state('resume');p.wait_for_timeout(640)
    assert len(a.calls)==n and ui.visible('recover') and not ui.visible('how')
    ui.click('recover');d.tick(p,lambda:d.view(p)['translated'],'late track recovery')
    assert d.view(p)['source']==d.view(p)['target']
    end();d.empty(p,sw)
    print('YT off + ad + explicit absence + guide + dismiss + late captions + manual resume',flush=True)

    load('b');n=len(a.calls)
    p.evaluate("""()=>{window.silence=true;const cc=player.querySelector('.bpx-player-ctrl-subtitle');
        const msg=document.createElement('div');msg.className='bpx-player-ctrl-subtitle-nolan';
        msg.textContent='暂无字幕';cc.append(msg);
        const login=document.createElement('div');login.className='bpx-player-ctrl-subtitle-language-unlogin-content';
        login.textContent='请先登录';cc.append(login);v.play();}""")
    begin();wait_state('login');p.wait_for_timeout(1350)
    assert not ui.visible('continue')
    p.evaluate("""()=>{document.querySelector('.bpx-player-ctrl-subtitle-language-unlogin-content').remove();
      document.querySelector('.bpx-player-ctrl-subtitle-nolan').style.display='none'}""")
    wait_state('waiting');p.wait_for_timeout(1200)
    assert not ui.visible('continue')
    p.evaluate("document.querySelector('.bpx-player-ctrl-subtitle-nolan').style.display=''")
    wait_state('absent');assert ui.visible('continue')
    ui.click('dismiss');end()
    begin();wait_state('absent');assert not ui.visible('continue')
    end()
    p.evaluate("history.pushState({},'',location.pathname+'?p=2')")
    p.wait_for_timeout(900);begin();wait_state('absent');assert ui.visible('continue')
    ui.click('continue');end();d.empty(p,sw)
    assert len(a.calls)==n
    print('B login + hidden placeholder + once per part + no calls',flush=True)

    load('t')
    p.evaluate("""()=>{const tag=document.querySelector('script#__UNIVERSAL_DATA_FOR_REHYDRATION__');
        window.backup=tag.textContent;tag.textContent='{}';v.play();}""")
    begin();wait_state('unreadable');p.wait_for_timeout(1400)
    assert not ui.visible('continue')
    open_menu();assert ui.visible('help')
    assert ui.inspect('help',"this.closest('.body').innerText.includes('实时同传')")
    ui.click('close')
    p.evaluate("""()=>{const data=JSON.parse(window.backup);
        data.__DEFAULT_SCOPE__['webapp.video-detail'].itemInfo.itemStruct.video.claInfo.captionInfos=[];
        document.querySelector('script#__UNIVERSAL_DATA_FOR_REHYDRATION__').textContent=JSON.stringify(data);}""")
    wait_state('absent');assert ui.visible('continue')
    p.evaluate("document.querySelector('script#__UNIVERSAL_DATA_FOR_REHYDRATION__').textContent=window.backup")
    wait_state('resume');assert len(a.calls)==n
    sync_tiktok_native()
    ui.click('recover');d.tick(p,lambda:d.view(p)['translated'],'late vtt')
    end();d.empty(p,sw)
    print('TT missing metadata + explicit empty descriptors + delayed VTT + recovery',flush=True)
    load('y');a.fault='limit';begin();p.evaluate('track();v.play()')
    d.tick(p,lambda:d.info(sw).get('error')=='limit','service limitation')
    p.wait_for_timeout(1600)
    assert not ui.visible('continue')
    open_menu();assert ui.visible('help')
    assert ui.inspect('help',"this.closest('.body').innerText.includes('Windows 客户端')")
    end();d.empty(p,sw);a.fault=''
    assert not (a.breach or a.other or a.ft or a.blocked or a.urlBody or errors),[a.totals(),errors]
    print('service errors not misreported as absence, clean storage, no FT traffic or unexpected requests',flush=True)


def main():
    parser=argparse.ArgumentParser()
    parser.add_argument('--shots',type=Path)
    parser.add_argument('--channel',default='chrome',choices=['chrome','chromium'])
    opts=parser.parse_args()
    if opts.shots:assert opts.shots.is_dir()
    args=['--no-first-run','--mute-audio','--disable-breakpad','--enable-unsafe-extension-debugging','--host-resolver-rules=MAP * ~NOTFOUND']
    if opts.channel=='chromium':args+=['--disable-extensions-except='+d.EXT,'--load-extension='+d.EXT]
    with d.sync_playwright() as pw,tempfile.TemporaryDirectory(prefix='ft-player-check-') as td:
        ctx=pw.chromium.launch_persistent_context(td,channel=opts.channel,headless=True,locale='zh-CN',
            viewport={'width':1190,'height':790},args=args,ignore_default_args=['--disable-extensions'])
        try:
            if opts.channel!='chromium':
                c=ctx.browser.new_browser_cdp_session()
                c.send('Extensions.loadUnpacked',{'path':d.EXT});c.detach()
            sw=ctx.service_workers[0] if ctx.service_workers else ctx.wait_for_event('serviceworker',timeout=14000)
            import account_fixture
            account_fixture.sign_in(ctx, sw)
            print('Chrome',ctx.browser.version,flush=True)
            a=d.Audit(ctx,False);a.engine='microsoft'
            run(ctx,ctx.new_page(),sw,a,opts.shots)
        finally:ctx.close()


if __name__=='__main__':main()
