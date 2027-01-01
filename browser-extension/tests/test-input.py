"""独立 Chrome 中的输入框翻译回归。自制页面和模拟直连，拒绝其它网络请求。"""
import argparse
import importlib.util
import json
import time
from pathlib import Path
from urllib.parse import parse_qs, urlsplit

BASE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location('public', BASE / 'test-public.py')
public = importlib.util.module_from_spec(spec)
spec.loader.exec_module(public)
HOST = 'https://input.ft-lab.test'
SHORTCUT = 'Alt+Shift+KeyI'
CONFIRM = 'Alt+Shift+KeyR'
SHEET = """<!doctype html><meta charset="utf-8"><style>
body{font:16px system-ui;margin:16px}textarea,input,[contenteditable]{display:block;margin:5px 0}
[contenteditable]{border:1px solid #888;width:300px;min-height:25px}
</style>
<main>
<form id="message"><textarea id="draft" rows="3" cols="60"></textarea><button id="submit">站点提交</button></form>
<input id="native"><input id="limited" maxlength="16"><input id="search" type="search">
<div id="plain" contenteditable="true">Keep Plain sample 🪴 outside</div>
<div id="rich" contenteditable="true"><b>PrivateMarker rich</b></div>
<div id="framework" class="ProseMirror" contenteditable="true">PrivateMarker framework</div>
<input id="pass" type="password" value="PrivateMarker password">
<input id="masked" style="-webkit-text-security:disc" value="PrivateMarker masked">
<input id="twoFactor" autocomplete="one-time-code" value="PrivateMarker OTP">
<label for="cc-value">银行卡号</label><input id="cc-value" value="PrivateMarker payment">
<input id="autocomplete-card" autocomplete="section-checkout cc-exp" value="PrivateMarker card">
<input id="challenge" placeholder="CAPTCHA" value="PrivateMarker captcha">
<input id="email-field" type="email" value="fake@example.invalid">
<input id="hidden-test" type="hidden" value="PrivateMarker hidden">
<input id="css-hidden" style="opacity:0" value="PrivateMarker hidden styling">
<input id="numeric" inputmode="numeric" value="PrivateMarker numeric">
<input id="readonly" readonly value="PrivateMarker readonly">
<input id="member" form="membership" value="PrivateMarker account">
<form id="membership"><input type="password"></form>
<div role="dialog" aria-label="登录"><textarea id="generic">PrivateMarker credentials</textarea></div>
<iframe src="/frame" title="编辑区子帧"></iframe>
<div id="spa"></div><p id="outside" tabindex="0">Outside paragraph.</p>
</main><script>
window.submissions=0;window.edits=0;
document.addEventListener('submit',e=>{e.preventDefault();submissions++});
document.querySelector('#message').addEventListener('input',()=>edits++);
</script>"""

def utf16(text):
    return len(text.encode('utf-16-le')) // 2


class Lab:
    def __init__(self, ctx, worker, audit):
        self.ctx = ctx
        self.audit = audit
        self.worker = worker
        self.calls = []
        self.pending = []
        self.hold = False
        self.blocked = 0
        ctx.route('**/*', self.route)

    def route(self, route):
        r = route.request
        url = urlsplit(r.url)
        if url.hostname == 'input.ft-lab.test':
            body = '<textarea>PrivateMarker iframe</textarea>' if url.path == '/frame' else SHEET
            return route.fulfill(content_type='text/html;charset=UTF-8', body=body)
        if url.hostname in ('edge.microsoft.com','translate.googleapis.com') and r.service_worker:
            assert r.method == 'POST'
            headers = r.all_headers()
            assert not any(headers.get(k) for k in ('cookie','authorization','referer'))
            microsoft = url.hostname == 'edge.microsoft.com'
            from_to = parse_qs(url.query)
            batch = r.post_data_json if microsoft else parse_qs(r.post_data)['q']
            assert len(batch) == 1 and 'PrivateMarker' not in batch[0], batch
            target = from_to['to' if microsoft else 'tl'][0]
            self.calls.append(dict(provider='microsoft' if microsoft else 'google',
                                   target=target,text=batch[0],chars=utf16(batch[0])))
            self.pending.append((route, microsoft, target))
            return
        if r.service_worker:
            self.blocked += 1
        route.abort()

    def release(self):
        while self.pending and not self.hold:
            route,microsoft,target = self.pending.pop(0)
            token = 'translated' if target == 'en' else '译文🪴'
            try:
                route.fulfill(json=[{'translations':[{'text':token,'to':target}]}] if microsoft else [token])
            except Exception as exc:
                # 已取消的请求可能在 Chrome 中已被移除。
                if not any(s in str(exc) for s in ('Invalid InterceptionId','Invalid requestId','Fetch.fulfillRequest')):
                    raise

    def wait(self,page,predicate,label,ms=4500):
        deadline = time.monotonic() + ms / 1000
        while time.monotonic() < deadline:
            self.release()
            if predicate():
                return
            page.wait_for_timeout(24)
        raise AssertionError(label)

    def begin(self,page,provider='microsoft',source='en'):
        page.bring_to_front()
        self.audit.engine=provider
        popup=public.popup(self.ctx,page,self.worker)
        popup.service('input',provider)
        popup.direction(source)
        assert popup.press('#inputMode[aria-checked=false]')
        self.wait(page,lambda:popup.eval('!lock && !!document.querySelector("#inputMode[aria-checked=true]")'),
                  'popup did not activate: '+str(popup.eval('document.querySelector("#alert").textContent')))
        self.wait(page,lambda:any(g['provider']==provider and g['source']==source for g in self.grants()),
                  'missing authorized input grant')
        popup.close()
        self.wait(page,lambda:page.evaluate('document.hasFocus()'),'page focus after popup')

    def stop(self,page):
        popup=public.popup(self.ctx,page,self.worker)
        assert popup.press('#inputMode[aria-checked=true]')
        self.wait(page,lambda:popup.eval('!lock && !!document.querySelector("#inputMode[aria-checked=false]")'),'stop input')
        popup.close()

    def grants(self):
        return self.worker.evaluate("""async()=>Object.values(await chrome.storage.session.get())
            .filter(x=>x?.kind==='input')""")

    def fresh_page(self,name):
        page=self.ctx.new_page()
        page.goto(HOST+'/'+name)
        page.bring_to_front()
        return page,self.ctx.new_cdp_session(page)


def selected(page,selector,value=None,start=0,end=None):
    node=page.locator(selector)
    node.focus()
    if value is not None:
        node.evaluate('(el,text)=>el.value=text',value)
    node.evaluate("""(el,[start,end])=>{
      if(el.setSelectionRange){
        try{el.setSelectionRange(start,end??el.value.length);}catch{}
      }else{
        const target=el.firstElementChild?.firstChild || el.firstChild;
        window.getSelection().setBaseAndExtent(target,start,target,end??target.length);
      }
    }""",[start,end])
    return node


def status(cdp,marker='data-ft-input-preview'):
    tree=cdp.send('DOM.getDocument',{'depth':-1,'pierce':True})['root']

    def host(node):
        if marker in node.get('attributes',[]):
            return node
        return next((found for ch in node.get('children',[]) if (found:=host(ch))),None)

    def content(node):
        attrs=node.get('attributes',[])
        props=dict(zip(attrs[::2],attrs[1::2]))
        if 'hidden' in props:
            return
        if node['nodeName']=='BUTTON':
            key=props.get('data-lang') or props['data-do']
            buttons[key]=node['nodeId']
        if node['nodeValue']:
            data.append(node['nodeValue'])
        if 'aria-label' in props:
            data.append(props['aria-label'])
        for key in ('children','shadowRoots'):
            for child in node.get(key,[]):
                content(child)

    found=host(tree)
    data,buttons=[],{}
    if found:
        content(found)
    return ' '.join(data),buttons


def click_card(page,cdp,key,marker='data-ft-input-preview'):
    _,buttons=status(cdp,marker)
    assert key in buttons,(key,list(buttons))
    box=cdp.send('DOM.getBoxModel',{'nodeId':buttons[key]})['model']['content']
    page.mouse.click((box[0]+box[4])/2,(box[1]+box[5])/2)


def assert_view(lab,page,cdp,text):
    lab.wait(page,lambda:text in status(cdp)[0],'missing preview/status: '+text)


def state(node):
    return node.evaluate('el=>[el.value,el.selectionStart,el.selectionEnd,document.activeElement===el]')


def zero_delta(lab,page,before):
    page.wait_for_timeout(130)
    lab.release()
    assert len(lab.calls)==before,lab.calls[before:]


def full(ctx,worker,audit):
    lab=Lab(ctx,worker,audit)
    page,cdp=lab.fresh_page('letters')
    textarea=page.locator('#draft')
    textarea.click()
    page.keyboard.type('Draft before activation')
    page.keyboard.press('Control+a')
    page.keyboard.press(SHORTCUT)
    zero_delta(lab,page,0)
    assert not status(cdp)[0]

    lab.begin(page)
    first_tab=lab.grants()[0]['tab']
    prefix='left|'
    chosen='  Public  sample 🪴\n second line\t '
    original=prefix+chosen+'|right'
    start,end=utf16(prefix),utf16(prefix+chosen)
    selected(page,'#draft',original,start,end)
    page.evaluate("document.activeElement.dispatchEvent(new KeyboardEvent('keydown',{code:'KeyI',altKey:true,shiftKey:true,bubbles:true}))")
    zero_delta(lab,page,0)
    lab.hold=True
    with public.d.after_half_hour(worker):
        page.keyboard.press(SHORTCUT)
        lab.wait(page,lambda:len(lab.calls)==1,'first draft after half an hour')
    assert lab.calls[0]['text']==chosen and lab.calls[0]['chars']==utf16(chosen)
    assert state(textarea)==[original,start,end,True]
    for _ in range(4):
        page.keyboard.press(SHORTCUT)
    zero_delta(lab,page,1)
    lab.hold=False
    assert_view(lab,page,cdp,'译文🪴')
    assert state(textarea)==[original,start,end,True]
    page.keyboard.press('Escape')
    assert not status(cdp)[0] and state(textarea)==[original,start,end,True]

    page.keyboard.press(SHORTCUT)
    assert_view(lab,page,cdp,'替换选区')
    zero_delta(lab,page,1)
    count=page.evaluate('edits')
    page.keyboard.press(CONFIRM)
    assert_view(lab,page,cdp,'Ctrl+Z')
    expected=prefix+'译文🪴|right'
    caret=utf16(prefix+'译文🪴')
    assert state(textarea)==[expected,caret,caret,True],state(textarea)
    assert page.evaluate('[submissions,edits]')==[0,count+1]
    page.keyboard.press('Control+z')
    assert textarea.input_value()==original
    page.keyboard.press('Escape')

    native=selected(page,'#native','prefix Public native suffix',7,20)
    page.keyboard.press(SHORTCUT)
    assert_view(lab,page,cdp,'替换选区')
    click_card(page,cdp,'replace')
    assert state(native)==['prefix 译文🪴 suffix',11,11,True],state(native)
    page.keyboard.press('Control+z')
    assert native.input_value()=='prefix Public native suffix'
    page.keyboard.press('Escape')

    limited=selected(page,'#limited','prefix hi suffix',7,9)
    page.keyboard.press(SHORTCUT)
    assert_view(lab,page,cdp,'替换选区')
    page.keyboard.press(CONFIRM)
    assert_view(lab,page,cdp,'长度或格式限制')
    assert state(limited)==['prefix hi suffix',7,9,True]
    page.keyboard.press('Escape')

    selected(page,'#plain',start=5,end=20)
    page.keyboard.press(SHORTCUT)
    assert_view(lab,page,cdp,'原文已保留')
    assert '替换选区' not in status(cdp)[0]
    assert page.locator('#plain').inner_text()=='Keep Plain sample 🪴 outside'
    page.keyboard.press('Escape')
    selected(page,'#search','Public search')
    page.keyboard.press(SHORTCUT)
    assert_view(lab,page,cdp,'原文已保留')
    assert page.locator('#search').input_value()=='Public search'
    page.keyboard.press('Escape')

    protected=['#pass','#masked','#twoFactor','#cc-value','#autocomplete-card','#challenge',
               '#email-field','#hidden-test','#css-hidden','#numeric','#readonly',
               '#member','#generic','#rich','#framework']
    before=len(lab.calls)
    for name in protected:
        if name=='#hidden-test':
            page.evaluate("document.activeElement.blur();document.querySelector('#hidden-test').focus()")
        else:
            selected(page,name)
        page.keyboard.press(SHORTCUT)
    frame=page.frame_locator('iframe').locator('textarea')
    frame.focus()
    frame.evaluate('el=>el.select()')
    frame.press(SHORTCUT)
    zero_delta(lab,page,before)
    assert not status(cdp)[0]

    selected(page,'#draft','Test ordinary typing')
    page.keyboard.press('End')
    for _ in range(3):
        page.keyboard.press('Space')
    page.keyboard.press(SHORTCUT)
    zero_delta(lab,page,before)

    # 用 Chromium DevTools 驱动真实 composition 事件，不读系统输入法候选。
    selected(page,'#draft','Public IME guard')
    page.evaluate("""()=>{
      window.comp=[];
      for(const type of ['compositionstart','compositionend'])
        document.querySelector('#draft').addEventListener(type,e=>comp.push([type,e.isTrusted]));
      document.querySelector('#draft').addEventListener('keydown',e=>{
        if(e.code==='KeyI')comp.push([e.code,e.isTrusted,e.isComposing]);
      });
    }""")
    cdp.send('Input.imeSetComposition',{'text':'gongkai','selectionStart':0,'selectionEnd':7,
                                      'replacementStart':0,'replacementEnd':0})
    assert page.evaluate('comp[0]')==['compositionstart',True],page.evaluate('comp')
    page.keyboard.press(SHORTCUT)
    assert page.evaluate("comp.some(e=>e[0]==='KeyI'&&e[1]&&e[2])"),page.evaluate('comp')
    zero_delta(lab,page,before)
    assert not status(cdp)[0]
    cdp.send('Input.insertText',{'text':'中文'})
    lab.wait(page,lambda:page.evaluate("comp.some(e=>e[0]==='compositionend')"),'composition end')

    stale=0
    for label in ('typing','focus','programmatic','selection','cancel','remount','tab switch'):
        next_tab=None
        if label=='remount':
            page.locator('#spa').evaluate("el=>{el.innerHTML='<textarea id=dynamic></textarea>'}")
        field='#dynamic' if label=='remount' else '#draft'
        value='Public stale '+label
        selected(page,field,value)
        lab.hold=True
        page.keyboard.press(SHORTCUT)
        lab.wait(page,lambda:len(lab.calls)==before+1,'stale '+label)
        if label=='typing':
            page.keyboard.insert_text('Fresh user input')
        elif label=='focus':
            page.locator('#outside').focus()
        elif label=='programmatic':
            page.locator(field).evaluate("el=>el.value='X'+el.value.slice(1)")
        elif label=='selection':
            page.keyboard.press('ArrowRight')
        elif label=='remount':
            page.locator(field).evaluate('el=>el.replaceWith(el.cloneNode(true))')
            page.locator(field).focus()
        elif label=='tab switch':
            next_tab,_=lab.fresh_page('focus-switch')
            lab.wait(page,lambda:worker.evaluate('async tab=>!(await chrome.tabs.get(tab)).active',first_tab),
                'Chrome accepted tab switch')
        else:
            page.keyboard.press('Escape')
        lab.hold=False
        before+=1
        zero_delta(lab,page,before)
        assert not status(cdp)[0],(label,status(cdp)[0])
        if next_tab:
            next_tab.close()
            page.bring_to_front()
        stale+=1

    original='Public delayed test'
    selected(page,'#draft',original)
    lab.hold=True
    started=time.monotonic()
    page.keyboard.press(SHORTCUT)
    lab.wait(page,lambda:len(lab.calls)==before+1,'timeout request')
    lab.wait(page,lambda:'翻译超时' in status(cdp)[0],'timeout message',ms=11500)
    elapsed=round((time.monotonic()-started)*1000)
    before+=1
    lab.hold=False
    zero_delta(lab,page,before)
    assert state(textarea)==[original,0,len(original),True]
    page.keyboard.press('Escape')

    twin,twin_cdp=lab.fresh_page('second-tab')
    selected(twin,'#native','prefix Public native suffix',7,20)
    twin.keyboard.press(SHORTCUT)
    zero_delta(lab,twin,before)
    lab.begin(twin)
    selected(twin,'#native','prefix Public native suffix',7,20)
    twin.keyboard.press(SHORTCUT)
    assert_view(lab,twin,twin_cdp,'译文🪴')
    assert len(lab.calls)==before+1
    totals=sorted(grant['sent'] for grant in lab.grants())
    assert totals==sorted([sum(call['chars'] for call in lab.calls[:-1]),lab.calls[-1]['chars']]),totals
    assert chosen not in json.dumps(public.d.storage(worker),ensure_ascii=False)
    assert not public.d.storage(worker)['local']
    twin.close()
    page.bring_to_front()
    lab.wait(page,lambda:len(lab.grants())==1,'release tab grant')
    selected(page,'#native','prefix Public native suffix',7,20)
    page.keyboard.press(SHORTCUT)
    assert_view(lab,page,cdp,'译文🪴')
    before+=1
    zero_delta(lab,page,before)
    page.keyboard.press('Escape')

    page.evaluate("location.hash='ordinary-anchor'")
    selected(page,'#native','prefix Public native suffix',7,20)
    page.keyboard.press(SHORTCUT)
    assert_view(lab,page,cdp,'译文🪴')
    zero_delta(lab,page,before)
    page.keyboard.press('Escape')
    page.evaluate("history.pushState({},'', '/new-route')")
    lab.wait(page,lambda:not lab.grants(),'release SPA authorization')
    selected(page,'#native','prefix Public native suffix',7,20)
    page.keyboard.press(SHORTCUT)
    zero_delta(lab,page,before)
    assert not status(cdp)[0]

    # 换引擎与语向，验证同一入口只向新选择的服务送译。
    lab.begin(page,'google','zh')
    chinese='这是公开的测试草稿。'
    selected(page,'#draft',chinese)
    page.keyboard.press(SHORTCUT)
    assert_view(lab,page,cdp,'translated')
    assert lab.calls[-1]==dict(provider='google',target='en',text=chinese,chars=utf16(chinese))
    lab.stop(page)
    selected(page,'#draft',chinese)
    page.keyboard.press(SHORTCUT)
    zero_delta(lab,page,before+1)
    assert not status(cdp)[0] and not lab.grants()
    lab.begin(page,'google','zh')
    page.reload()
    lab.wait(page,lambda:not lab.grants(),'release reloaded document')
    selected(page,'#draft',chinese)
    page.keyboard.press(SHORTCUT)
    zero_delta(lab,page,before+1)
    assert not status(cdp)[0]
    lab.begin(page,'google','zh')
    long_draft=chinese*130
    selected(page,'#draft',long_draft)
    start=len(lab.calls)
    lab.hold=True
    page.keyboard.press(SHORTCUT)
    lab.wait(page,lambda:len(lab.pending)==1,'first long selection batch')
    lab.pending.pop(0)[0].fulfill(json=['First part'])
    lab.wait(page,lambda:len(lab.pending)==1,'second long selection batch')
    lab.pending.pop(0)[0].fulfill(json=[])
    assert_view(lab,page,cdp,'原文已保留')
    page.keyboard.press(SHORTCUT)
    lab.wait(page,lambda:len(lab.pending)==1,'retry failed batch only')
    lab.pending.pop(0)[0].fulfill(json=['Second part'])
    assert_view(lab,page,cdp,'First part Second part')
    lab.hold=False
    long_calls=lab.calls[start:]
    assert len(long_calls)==3 and all(call['chars']<=1200 for call in long_calls)
    assert ''.join(call['text'] for call in long_calls[:2])==long_draft
    assert long_calls[-1]['text']==long_calls[1]['text']
    assert textarea.input_value()==long_draft
    lab.stop(page)
    assert page.evaluate('submissions')==0 and not lab.blocked
    assert audit.ft==audit.violation==0
    return dict(chrome=ctx.browser.version,requests=len(lab.calls),sentUtf16=sum(c['chars'] for c in lab.calls),
                calls=lab.calls,tabGrantUtf16=totals,staleDiscarded=stale,timeoutMs=elapsed,
                noRequestCases=['inactive','selection only','script key','rapid duplicate','cancelled preview cache',
                    'ordinary spaces','composition','second tab before consent','same-tab cache',
                    'anchor navigation cache','new SPA route','explicit stop','document reload',*protected,'iframe'],
                longDraftBatches=2,longDraftRetryBatches=1,nativeUndo=2,siteSubmits=0,ftRequests=0,unexpectedRequests=0)


def main():
    parser=argparse.ArgumentParser()
    parser.add_argument('--json',type=Path,help='写入自制请求样本及验收计数')
    args=parser.parse_args()
    with public.session() as (ctx,worker,audit):
        report=full(ctx,worker,audit)
    output=json.dumps(report,ensure_ascii=False,indent=2)
    if args.json:
        with args.json.open('x',encoding='utf-8') as stream:
            stream.write(output+'\n')
    print(output)


if __name__=='__main__':
    main()
