"""本机 MV3 端到端验证。默认离线，用 --online 才把自拟样本发给选择的翻译服务。
页面、播放器、媒体和字幕全部由本机提供。用浏览器 action 打开真正的 popup，
不扩充被测扩展权限，不替换生产请求函数，不使用账号或读取现有 Chrome 配置。
"""
from pathlib import Path
from contextlib import contextmanager
from urllib.parse import urlsplit, parse_qs
from playwright.sync_api import sync_playwright
import argparse,base64,importlib.util,json,tempfile,time,statistics,re,os
BASE=Path(__file__).resolve().parent
EXT=str(BASE.parent/'extension')
spec=importlib.util.spec_from_file_location("fixture",BASE/'test-browser.py')
fx=importlib.util.module_from_spec(spec)
spec.loader.exec_module(fx)
READER='https://reader.ft-lab.test/page'
LEAVE='https://elsewhere.ft-lab.test/empty'
HOSTS={'microsoft':'edge.microsoft.com','google':'translate.googleapis.com'}
Y2=fx.Y.replace('sampleFT123','sampleFT124')
R='https://www.youtube.com/api/timedtext?fixture=latest'
BFILE='https://aisubtitle.hdslb.com/bfs/subtitle/fixture.json'
LONG_SUFFIX=' Garden staff open the public walking path early each morning.'*5
ARTICLE="""<!doctype html><html lang="en"><head><meta charset="utf-8"><title>Field notes</title>
<style>body{background:#f9f8f2;color:#203a3c;max-width:720px;margin:42px auto;font:18px/1.5 Georgia,serif}
h1{font:700 34px/1.25 Georgia,serif}small{font:600 12px system-ui;letter-spacing:3px;color:#177762}p{margin-top:23px}
pre,.demo{font:14px/1.5 ui-monospace;border-radius:5px;padding:10px;background:#e8eee9}</style></head>
<body><main><article><small>FIELD NOTES &nbsp; / &nbsp; NO. 04</small>
<h1 id="title">A morning at the city garden</h1>
<p id="one">The first train leaves at <em>seven thirty</em> on Friday morning.</p>
<p id="two">The old garden is open to visitors every day.</p>
<p id="duplicate">The old garden is open to visitors every day.</p>
<pre>const protectedBranch = true;</pre>
<p translate="no" class="demo">protectedBranch Leave this paragraph unchanged.</p>
<div hidden><p>protectedBranch This is hidden text.</p></div>
<div style="opacity:0"><p>protectedBranch Transparent parent.</p></div>
<p style="color:transparent">protectedBranch Transparent root.</p>
<p style="color:rgba(120,15,10,0)">protectedBranch Alpha zero.</p>
<p style="-webkit-text-fill-color:transparent">protectedBranch Transparent fill.</p>
<p style="clip-path:inset(50%)">protectedBranch Clipped text.</p>
<p style="font-size:1px">protectedBranch Tiny label.</p>
<p style="opacity:0">Words visible to scripts <span style="opacity:0">protectedBranch</span></p>
<p>Visible label <span style="opacity:0">protectedBranch</span></p>
<p>Offscreen label <span style="position:absolute;left:-4000px;">protectedBranch</span></p>
<p>Label <span data-ft-translation translate="no">protectedBranch</span></p>
<form><p>protectedBranch form label</p><input value="protectedBranch"></form>
<div contenteditable="true"><p>protectedBranch private input</p></div>
<ytd-transcript-renderer><p>protectedBranch transcript</p></ytd-transcript-renderer>
<div style="height:5500px;"></div><p id="tail">When the sun sets, the last train heads home.</p>
</article></main></body></html>"""
# 数字作为对齐检查项。以下合成素材没有任何真实字幕。
def line(i):
 return f'Room {101+i} is ready for the next meeting.'
def vdata():
 return [dict(content=line(i),**{'from':i*2,'to':i*2+1.8}) for i in range(12)]
def scene(b,long_track=False):
 src=fx.fixture('b' if b else 'y').replace("Demo line '+i","Room '+(101+i)+' is ready for the next meeting.'").replace('length:16','length:12')
 if long_track:
  rows=json.dumps([dict(content=line(i)+LONG_SUFFIX,**{'from':i,'to':i+.85}) for i in range(24)])
  src=re.sub(r'const rows=Array\.from\([^\n]+;',lambda _: 'const rows='+rows+';',src,count=1)
  src=src.replace('Math.floor(t/2)','Math.floor(t)').replace('t%2<1.8','t%1<.85')
 if not b:src=src.replace(BFILE,R)
 return src
def view(page):
 return page.evaluate("""()=>{const v=[...document.querySelectorAll('video')].find(el=>!el.closest('.bpx-player-video-ad'));
 const e=document.querySelector('[data-ft-bilingual]'),r=e?.shadowRoot;
 const id=k=>Number((r?.querySelector(k)?.textContent||'').match(/[0-9]{3}/)?.[0]??-1);
 const translated=/[\\u4e00-\\u9fff]/.test(r?.querySelector('.out')?.textContent||'');
 return {at:Math.round(v.currentTime*1000),rate:v.playbackRate,active:!!e?.hasAttribute('data-show'),
 source:id('.src'),target:id('.out'),translated};}""")
def tick(p,fn,reason,ms=14500):
 deadline=time.monotonic()+ms/1000
 while time.monotonic()<deadline:
  if fn():return
  p.wait_for_timeout(70)
 raise AssertionError(reason)

@contextmanager
def after_half_hour(worker):
 # Advance only the worker clock, without editing saved grants or waiting in real time.
 worker.evaluate("()=>{globalThis.ftTestDateNow=Date.now;Date.now=()=>ftTestDateNow()+31*60*1000;}")
 try:
  yield
 finally:
  worker.evaluate("()=>{Date.now=ftTestDateNow;delete globalThis.ftTestDateNow;}")

class Popup:
 def __init__(self,ctx,page,sw,*,wait_ready=True):
  self.engine=ctx.browser.new_browser_cdp_session()
  c=self.engine
  self.source=page
  self.data={}
  self.index=0
  tabs=c.send('Target.getTargets',{'filter':[{'type':'tab'},{'exclude':True}]})['targetInfos']
  target=next(t['targetId'] for t in tabs if t['url']==page.url)
  c.send('Extensions.triggerAction',{'id':sw.url.split('/')[2],'targetId':target})
  # 在部分 Chromium 版本，弹窗预备页和实际页会短暂交替。只连接已就绪的实际页。
  page.wait_for_timeout(820)
  for i in range(60):
   found=[t['targetId'] for t in c.send('Target.getTargets')['targetInfos'] if t['url']==sw.url.rsplit('/',1)[0]+'/popup.html']
   if found:break
   page.wait_for_timeout(100)
  assert found,'no popup'
  self.target=found[-1]
  self.sid=c.send("Target.attachToTarget",{'targetId':self.target,'flatten':False})["sessionId"]
  def callback(evt):
   if evt['sessionId']==self.sid:
    record=json.loads(evt['message'])
    if record.get('id'):self.data[record['id']]=record
  c.on('Target.receivedMessageFromTarget',callback)
  if not wait_ready:return
  for _ in range(65):
   if self.eval("!!document.querySelector('#home:not([hidden]):not([inert])') && typeof tab!=='undefined' && !!tab") :break
   page.wait_for_timeout(70)
 def call(self,method,params={}):
  self.index+=1
  self.engine.send('Target.sendMessageToTarget',{'sessionId':self.sid,'message':json.dumps({'id':self.index,'method':method,'params':params})})
  for j in range(150):
   if self.index in self.data:break
   self.source.wait_for_timeout(25)
  rec=self.data.pop(self.index,None);assert rec and not rec.get('error'),str(rec)[:120]
  return rec['result']
 def eval(self,s):
  d=self.call("Runtime.evaluate",{'expression':s,'returnByValue':True,'awaitPromise':True,'userGesture':True})
  if d.get('exceptionDetails'):raise RuntimeError(d.get('exceptionDetails',{}).get('text'))
  return d.get("result",{}).get("value")
 def press(self,selector):
  return self.eval("(()=>{const q=document.querySelector("+json.dumps(selector)+");if(q&&q.offsetWidth&&!q.disabled){q.click();return true}return false})()")
 def set(self,sel,value):
  return self.eval("(()=>{const q=document.querySelector("+json.dumps(sel)+");if(!q?.offsetWidth||q.disabled)return null;q.value="+json.dumps(value)+";q.dispatchEvent(new Event('change',{bubbles:true}));return q.value})()")
 def service(self,scene,provider):
  assert self.press('#settings') and self.press('#advanced') and self.press('#services')
  assert self.set('#scene',scene)==scene
  pick=f'[data-provider="{provider}"]'
  assert self.press(pick)
  assert self.eval("document.querySelector("+json.dumps(pick)+").getAttribute('aria-pressed')")=='true'
  assert self.press('#useOnce')
  assert self.eval("settings.provider("+json.dumps(scene)+")")==provider
 def scope(self,value):
  assert self.set('#pageScope',value)==value
  tick(self.source,lambda:self.eval("!document.querySelector('#home').hidden && settings.scope==="+json.dumps(value)),'apply scope',3500)
 def direction(self,value):
  current="document.querySelector('#swap').dataset.source"
  if self.eval(current)!=value:assert self.press('#swap')
  assert self.eval(current)==value
 def enable_site(self):
  assert self.press('#videoOptions summary')
  assert self.press('#videoAuto') and self.press('#applyChange')
 def close(self):
  try:self.eval('setTimeout(()=>window.close(),10);true')
  except:pass
  self.source.wait_for_timeout(340)
  if any(r['targetId']==self.target for r in self.engine.send('Target.getTargets')['targetInfos']):
   try:self.engine.send('Target.closeTarget',{'targetId':self.target})
   except:pass
  self.engine.detach()
 def image(self,path):
  if path:
   snap=self.call('Page.captureScreenshot',{'format':'png','captureBeyondViewport':True})
   Path(path).write_bytes(base64.b64decode(snap['data']))
class Audit:
 def __init__(self,ctx,real):
  self.real=real;self.engine=None;self.calls=[];self.ft=0;self.other=0;self.breach=0;self.errors=[];self.fault=''
  self.stage='init';self.blocked=0;self.urlBody=False;self.requests={}
  ctx.on('request',self.sent)
  ctx.on('response',self.received)
  ctx.route('**/*',self.route)
 def sent(self,r):
  u=urlsplit(r.url);host=u.hostname
  if host in ['127.0.0.1','localhost'] or u.port==5214:self.ft+=1
  if host not in HOSTS.values():return
  prm=parse_qs(u.query)
  if not (host==HOSTS.get(self.engine) and r.method=='POST'):self.breach+=1
  # A restarted service worker can report an empty Referer before the network stack
  # removes it. Check the actual value and keep all credential headers forbidden.
  if r.headers.get('referer') or set(r.headers)&{'cookie','authorization','x-goog-api-key','ocp-apim-subscription-key'}:self.breach+=1
  if not set(prm)<=set(['client','dt','sl','tl','from','to','isEnterpriseClient']):self.urlBody=True
  if host==HOSTS['google'] and prm.get('client')!=['ft-translation']:self.breach+=1
  lines=self.read(r)
  if any('protectedBranch' in t for t in lines):self.breach+=1
  rec={'phase':self.stage,'provider':self.engine,'batch':len(lines),'chars':sum(map(len,lines)),'distinct':len(set(lines)),
       'near':sum('garden is open' in t for t in lines),'far':sum('sun sets' in t for t in lines),'status':None}
  self.calls.append(rec);self.requests[r]=(rec,time.monotonic())
 def received(self,r):
  pair=self.requests.pop(r.request,None)
  if pair:
   rec,t=pair;rec.update(status=r.status,ms=round(1000*(time.monotonic()-t)))
 def read(self,r):
  return parse_qs(r.post_data or '').get('q',[]) if urlsplit(r.url).hostname==HOSTS['google'] else json.loads(r.post_data or '[]')
 def route(self,route):
  r=route.request;u=urlsplit(r.url)
  if u.hostname in HOSTS.values():
   if self.breach or self.urlBody or len(self.calls)>(42 if self.real else 90):
    self.blocked+=1;return route.abort()
   if self.fault=='refused':return route.fulfill(status=403,json={'error':'denied'})
   if self.fault=='limit':return route.fulfill(status=429,json={'error':'rate'})
   if self.fault=='format':return route.fulfill(status=200,json=[])
   if self.fault=='network':return route.abort()
   if self.real:return route.continue_()
   translated=['测试译文 '+''.join(re.findall(r'[0-9]+',t)) for t in self.read(r)]
   if self.engine=='microsoft':translated=[{'translations':[{'text':s,'to':'zh-Hans'}]} for s in translated]
   return route.fulfill(status=200,json=translated)
  if r.url==READER:return route.fulfill(content_type='text/html;charset=utf-8',body=ARTICLE)
  if r.url==LEAVE:return route.fulfill(content_type='text/html',body='<html><body>Left the site.</body></html>')
  if r.url in [fx.Y,fx.B,Y2]:
   return route.fulfill(content_type='text/html;charset=utf-8',body=scene(r.url==fx.B,self.stage=='automatic-continuation'))
  if r.url==BFILE:return route.fulfill(json={'body':vdata()},headers={'Access-Control-Allow-Origin':'*'})
  if r.url==R:
   long_track=self.stage=='automatic-continuation'
   extra=LONG_SUFFIX if long_track else ''
   return route.fulfill(json={'events':[{'tStartMs':i*(1000 if long_track else 2000),
       'dDurationMs':850 if long_track else 1800,'segs':[{'utf8':line(i)+extra}]}
       for i in range(24 if long_track else 12)]})
  if r.url==fx.T:
   native=fx.with_tiktok_native(fx.tik(),[(i*2,i*2+1.8,line(i)) for i in range(12)])
   return route.fulfill(content_type='text/html;charset=UTF-8',body=native)
  if r.url.startswith('https://v10-webapp.tiktok.com/demo/video/tos/'):
   data='WEBVTT\n\n'+'\n\n'.join(f"00:{i*2:02}.000 --> 00:{i*2+1:02}.800\n"+line(i) for i in range(12))+'\n'
   return route.fulfill(content_type='text/vtt',body=data,headers={'Access-Control-Allow-Origin':'*'})
  if r.url.endswith('/local.webm'):return fx.serve(route)
  if r.url.startswith(('http://','https://')) and u.path!='/favicon.ico':self.other+=1
  return route.abort()
 def totals(self):
  return dict(ftRequests=self.ft,unexpectedNetwork=self.other,policyErrors=self.breach,urlContainsPayload=self.urlBody,blocked=self.blocked,requests=self.calls)

def storage(sw):
 return sw.evaluate("""async()=>{const r={};for(const a of ['local','sync','session']){const z=await chrome.storage[a].get(null);
 const shared=a==='local'?'installation':a==='session'?'ftAccount':null;
 if(a==='session' && z.ftAccount && z.ftAccount.account?.email!=='test@example.test')throw Error('unexpected user');
 r[a]=Object.keys(z).filter(k=>k!==shared).sort();r[a+'Fields']=Object.keys(Object.entries(z).find(([k])=>k.startsWith('ftVideo.'))?.[1]||{}).sort();
 const p=JSON.stringify(z);if(/Room 10|测试译文|火车|protectedBranch|garden is open|train heads|\\.ft-lab\\.test|sampleFT/.test(p))throw Error('retained payload');}return r}""")
def status(sw):
 return sw.evaluate("""async()=>{const saved=await chrome.storage.session.get(null);const entries=Object.entries(saved);const run=entries.find(([k])=>k.startsWith('ftVideo.'))?.[1]||entries.find(([k])=>k.startsWith('ftPage.'))?.[1];const automatic=entries.some(([k])=>k.startsWith('ftVideoGrant.'));let info;try{if(run)info=await chrome.tabs.sendMessage(run.tab,{op:run.kind==='page'?'page-stats':'stats'},{frameId:0});}catch{}
  return {running:!!run,armed:!!automatic,granted:!!run?.doc,issue:run?.failure,info};}""")
def info(sw):return status(sw).get('info') or {}
def marked(p):
 return p.evaluate("""()=>Object.fromEntries([...document.querySelectorAll('[data-ft-translation]')].filter(n=>n.shadowRoot).map(n=>[n.parentElement.id,/[\\u4e00-\\u9fff]/.test(n.shadowRoot.textContent)]))""")
def empty(p,sw):
 tick(p,lambda:not status(sw)['running'] and not status(sw)['armed'],'session cleanup',4000)
 assert not p.locator('[data-ft-bilingual]').count() and not marked(p)
 st=storage(sw)
 assert not st['local'] and not st['session'] and not st['sync'],st
 return True
def start(ctx,p,sw,a,action,kind,auto=False,shot=None):
 old=len(a.calls)
 p.wait_for_timeout(290)
 # 仅允许在尚未按下翻译按钮、零请求时重新打开失焦的弹窗。
 for attempt in range(3):
  try:
   pop=Popup(ctx,p,sw)
   assert pop.eval("!!videoKey")== (kind=='video')
   break
  except Exception:
   if attempt==2 or len(a.calls)!=old or status(sw)['running']:raise
   print('popup lost focus before action, reopen',flush=True)
   p.bring_to_front();p.wait_for_timeout(820)
 pop.service(kind,a.engine)
 assert len(a.calls)==old,'unexpected request before click'
 if shot:pop.image(shot)
 t=time.monotonic()
 if auto:pop.enable_site()
 else:assert pop.press(action)
 tick(p,lambda:info(sw).get('active'),'no content acknowledgement',5000)
 return pop,t
def webpage(ctx,p,sw,a,shots):
 p.goto(READER);p.bring_to_front();a.stage='page'
 startN=len(a.calls)
 before=p.evaluate("document.body.innerHTML")
 pop,started=start(ctx,p,sw,a,'#run','page',shot=str(BASE/'preview-popup.png') if shots else None)
 tick(p,lambda:len(marked(p))>=4 or info(sw).get('error'),'first paragraphs',18000)
 stats=info(sw);initial=marked(p)
 assert not stats.get('error'),stats.get('error')
 assert stats.get('hits',0)>=1,'duplicate should be counted once as reuse'
 assert all(initial.get(k) for k in ['title','one','two','duplicate']) and 'tail' not in initial,initial
 assert p.locator('#one > em').count()==1
 firstDone=round((time.monotonic()-started)*1000)
 assert sum(r['near'] for r in a.calls[startN:])==1 and not any(r['far'] for r in a.calls[startN:]),'batch dedup or viewport'
 assert not a.breach and not a.ft
 key=storage(sw);assert len(key['session'])==1 and key['session'][0].startswith('ftPage.'),key
 if shots:
  pop.eval('refresh()')
  pop.image(str(BASE/'preview-status.png'))
 a.stage='append'
 p.evaluate("""()=>{let n=document.createElement('p');n.id='added';n.textContent='After lunch we walked home across the bridge.';document.querySelector('#two').after(n);}""")
 tick(p,lambda:marked(p).get('added'),'new content')
 a.stage='replace'
 p.evaluate("""()=>{document.getElementById('added').firstChild.data='In the evening we went to the railway station.';}""")
 tick(p,lambda:any(e['phase']=='replace' and e['status']==200 for e in a.calls) and marked(p).get('added'),'dynamic update')
 p.evaluate("document.getElementById('added').remove()")
 if shots:
  # Playwright 默认截图会临时改写编辑区的内联样式，移除光标样式后仍会留下空 style。
  p.screenshot(path=str(BASE/'preview-page.png'),caret='initial',clip={'x':0,'y':0,'width':1180,'height':630})
 a.stage='scroll'
 p.evaluate("document.getElementById('tail').scrollIntoView()")
 tick(p,lambda:marked(p).get('tail'),'far on demand')
 assert sum(r['far'] for r in a.calls[startN:])==1
 final=info(sw);pop.eval('refresh()')
 assert pop.press('#stop');tick(p,lambda:not marked(p),'restore')
 after=p.evaluate("document.body.innerHTML")
 restored=after==before
 if not restored:
  import difflib
  print('fixture diff', [q[:135] for q in difflib.unified_diff(before.splitlines(),after.splitlines(),n=0)][:9],flush=True)
 assert restored,'original DOM not recovered'
 assert empty(p,sw);pop.close()
 return {'provider':a.engine,'firstDisplayMs':firstDone,'initialNodes':len(initial),'stats':final,'unchangedAfterRestore':restored,'requests':len(a.calls)-startN}
def movie(ctx,p,sw,a,url,auto,shots):
 tag='bilibili' if url==fx.B else 'tiktok' if url==fx.T else 'youtube'
 a.stage=tag;firstN=len(a.calls)
 p.goto(url);p.bring_to_front()
 p.wait_for_function("document.querySelector('video')?.readyState>=2",timeout=6000)
 # 激活时播放器可以已经位于片头。不要在首批发出之后制造与实际验收无关的 seek。
 p.evaluate('v.currentTime=.22');p.wait_for_function('!v.seeking')
 pop,t=start(ctx,p,sw,a,'#videoMode','video',auto,str(BASE/'preview-video.png') if shots else None)
 if url!=fx.T:p.evaluate('track()')
 p.evaluate('v.play()')
 tick(p,lambda:info(sw).get('rows')==12 or info(sw).get('error'),'full track',6500)
 tick(p,lambda:view(p)['translated'] or info(sw).get('error'),'first dual')
 first=round((time.monotonic()-t)*1000)
 assert not info(sw).get('error'),info(sw).get('error')
 tick(p,lambda:info(sw).get('cache')==12 or info(sw).get('error'),'complete 12 cues',19000)
 ready=round((time.monotonic()-t)*1000);loaded=info(sw)
 assert loaded['sent']==12 and loaded['requests']==2 and loaded['cache']==12 and loaded['futureReady']>=6,loaded
 assert not a.ft and not a.breach and not a.urlBody
 sessions=storage(sw)['session']
 assert len(sessions)==(2 if auto else 1) and sessions[0].startswith('ftVideo.'),sessions
 if auto:assert sessions[1].startswith('ftVideoGrant.'),sessions
 if url!=fx.T:p.evaluate('track()');p.wait_for_timeout(350)
 assert len(a.calls)-firstN==2,'duplicate track triggered requests'
 tests=[]
 for name,at,rate in [('normal',.34,1),('forward',16.2,1),('back',2.32,1.5),('twice',20.2,2)]:
  t0=time.monotonic()
  p.evaluate("([to,rate])=>{v.playbackRate=rate;v.currentTime=to;return v.play()}",[at,rate])
  target=101+int(at//2)
  def aligned():
   q=view(p)
   return q['active'] and q['translated'] and q['source']==q['target']==target and abs(q['at']/1000-at)<1.58
  tick(p,aligned,'seek '+name,2800)
  lag=round((time.monotonic()-t0)*1000);p.evaluate('v.pause()')
  tests.append({'operation':name,'rate':rate,'untilVisibleMs':lag,'matched':True})
 if tag=='youtube':
  p.evaluate("v.currentTime=7.91");p.wait_for_timeout(350)
  assert not view(p)['active'],'stale in gap'
  p.evaluate("v.currentTime=8.24;v.playbackRate=2;v.play()")
  ticks=bad=boundary=0;last=-1
  for _ in range(58):
   q=view(p);at=q['at'];m=at%2000
   if 100<m<1650:
    ticks+=1;idx=at//2000+101
    if idx!=last:boundary+=1;last=idx
    if not q['active'] or not q['translated'] or q['source']!=idx or q['target']!=idx:bad+=1
   p.wait_for_timeout(45)
  p.evaluate('v.pause()')
  tests.append({'operation':'2x continuous','samples':ticks,'notAligned':bad,'seen':boundary})
  assert ticks>15 and boundary>=3 and bad==0,tests[-1]
 assert len(a.calls)-firstN==2,'sent again after seeking'
 summary={'site':tag,'provider':a.engine,'firstDisplayMs':first,'fullBatchMs':ready,'rows':loaded['rows'],
          'futureReady':loaded['futureReady'],'initialBatches':len(a.calls)-firstN,'seekRequests':0,'sync':tests}
 if not auto:
  pop.eval("refresh()");assert pop.press('#videoMode[aria-checked=true]');empty(p,sw);pop.close()
  return summary
 pop.close()
 a.stage='same-site-auto'
 p.goto(Y2);p.bring_to_front();p.wait_for_function('v.readyState>=2')
 tick(p,lambda:info(sw).get('active'),'automatic listener not ready',5000)
 print('listener before track',p.evaluate("window.__ccEvents"),flush=True)
 p.evaluate('track()');p.wait_for_timeout(630)
 print('receiver after track',p.evaluate("window.__ccEvents"),info(sw).get('rows'),flush=True)
 assert len(a.calls)-firstN==2,'sent before playback'
 p.evaluate('v.play()');tick(p,lambda:info(sw).get('cache')==12,'same-site auto')
 assert info(sw)['automatic'] and len(a.calls)-firstN==4
 summary['autoNextVideo']=True
 p.goto(LEAVE);p.wait_for_timeout(660)
 assert not status(sw)['running'] and not status(sw)['armed']
 revoke=Popup(ctx,p,sw)
 assert revoke.press('#settings') and revoke.press('#more') and revoke.press('#forget-y') and revoke.press('#applyChange')
 tick(p,lambda:not storage(sw)['local'],'site rule revoked')
 revoke.close();empty(p,sw)
 p.goto(fx.Y);p.wait_for_function('v.readyState>=2')
 p.evaluate("track();v.play()");p.wait_for_timeout(1100)
 assert not status(sw)['running'] and len(a.calls)-firstN==4,'auto not revoked'
 summary['crossSiteRevoked']=True
 return summary
def faults(ctx,p,sw,a):
 results=[]
 for problem,expected in [('refused','provider-denied'),('limit','limit'),('format','format'),('network','network')]:
  p.goto(READER);p.bring_to_front();a.stage=problem;a.fault=problem
  n=len(a.calls)
  pop,_=start(ctx,p,sw,a,'#run','page')
  if problem=='format':
   tick(p,lambda:info(sw).get('skipped',0)>=3,'bad paragraphs isolated')
   assert not info(sw)['error'] and not marked(p)
  else:
   tick(p,lambda:info(sw).get('error'),'error not exposed')
   assert info(sw)['error']==expected and not marked(p)
  count=len(a.calls)
  p.wait_for_timeout(1150)
  assert len(a.calls)==count and count>n,'requests failed to settle'
  pop.eval('refresh()');assert pop.press('#stop');empty(p,sw);pop.close();results.append(expected)
 a.fault=''
 a.stage='automatic-site'
 n=len(a.calls)
 p.goto(fx.Y);p.bring_to_front();p.wait_for_function('v.readyState>=2')
 pop,_=start(ctx,p,sw,a,'#videoMode','video',True)
 pop.close()
 spare=ctx.new_page();spare.bring_to_front()
 try:
  tick(p,lambda:sw.evaluate("async()=>!(await chrome.tabs.get((Object.entries(await chrome.storage.session.get(null)).find(([key])=>key.startsWith('ftVideo.'))?.[1]).tab)).active"),'inactive tab')
  p.evaluate('()=>{track();v.play().catch(()=>{});}');p.wait_for_timeout(1300)
  assert len(a.calls)==n,'translation while tab inactive'
  p.evaluate('v.pause();v.currentTime=.22')
 finally:spare.close()
 p.bring_to_front();p.wait_for_function('!v.seeking');p.evaluate('v.play()')
 tick(p,lambda:info(sw).get('cache')==12,'playback after reactivation')
 p.evaluate('v.pause()')
 assert len(a.calls)==n+2
 a.stage='automatic-continuation'
 with after_half_hour(sw):
  for url in (Y2,fx.Y,Y2):
   p.goto(url);p.wait_for_function('v.readyState>=2')
   tick(p,lambda:info(sw).get('active'),'automatic grant')
   p.evaluate('track();v.play()')
   tick(p,lambda:info(sw).get('cache')==24 or info(sw).get('error'),'complete long subtitle track')
   assert info(sw).get('cache')==24 and status(sw)['armed'],info(sw)
   p.evaluate('v.pause()')
 continued=sum(call['chars'] for call in a.calls[n:] if call['status']==200)
 assert continued>24000,continued
 pop=Popup(ctx,p,sw);pop.eval('refresh()')
 assert pop.press('#videoMode')
 tick(p,lambda:not status(sw)['armed'] and pop.eval('!lock'),'current stopped')
 assert pop.press('#videoOptions summary') and pop.press('#videoAuto') and pop.press('#applyChange')
 tick(p,lambda:not storage(sw)['local'],'site rule revoked')
 empty(p,sw);pop.close()
 final_count=len(a.calls)
 p.goto(fx.Y);p.wait_for_function('v.readyState>=2');p.evaluate('track();v.play()')
 p.wait_for_timeout(1050)
 assert len(a.calls)==final_count and empty(p,sw)
 results.extend(['inactive-tab','automatic-continuation','automatic-revoked'])
 return results
def main():
 parser=argparse.ArgumentParser()
 parser.add_argument('--online',action='store_true')
 parser.add_argument('--shots',action='store_true')
 parser.add_argument('--only',choices=['page','video','faults','auto','tt','b'])
 parser.add_argument('--provider',choices=list(HOSTS))
 parser.add_argument('--channel',choices=['chromium','chrome','msedge'],default='chromium')
 parser.add_argument('--report',choices=['direct-online.json','direct-offline.json'])
 opts=parser.parse_args()
 if opts.report:assert opts.online==(opts.report=='direct-online.json') and not opts.only and not opts.provider
 data={'realProviders':opts.online,'fixtureOnly':True,'pages':[],'videos':[]}
 with sync_playwright() as pw,tempfile.TemporaryDirectory(prefix='ft-direct-browser-') as td:
  args=['--no-first-run','--mute-audio','--disable-breakpad','--enable-unsafe-extension-debugging']
  if opts.channel=='chromium':args+=['--disable-extensions-except='+EXT,'--load-extension='+EXT]
  if not opts.online:args+=['--host-resolver-rules=MAP * ~NOTFOUND']
  ctx=pw.chromium.launch_persistent_context(td,channel=opts.channel,headless=True,locale='zh-CN',
    viewport={'width':1180,'height':780},args=args,ignore_default_args=['--disable-extensions'])
  try:
   if opts.channel!='chromium':
    b=ctx.browser.new_browser_cdp_session();b.send('Extensions.loadUnpacked',{'path':EXT});b.detach()
   sw=ctx.service_workers[0] if ctx.service_workers else ctx.wait_for_event("serviceworker",timeout=12000)
   import account_fixture
   account_fixture.sign_in(ctx, sw)
   a=Audit(ctx,opts.online);p=ctx.new_page()
   p.add_init_script("""window.__ccEvents=[];for(const n of ['ft-cc-read-v1','ft-cc-release-v1','ft-cc-track-v1'])document.addEventListener(n,()=>window.__ccEvents.push(n.split('-')[2]));""")
   data['browser']=ctx.browser.version
   print('start',data['browser'],'live' if opts.online else 'simulated',flush=True)
   for engine in [opts.provider] if opts.provider else HOSTS:
    a.engine=engine
    capture=opts.shots and engine=='microsoft'
    if opts.only in (None,'page'):
     result=webpage(ctx,p,sw,a,capture);data['pages'].append(result)
     print('page',engine,result['firstDisplayMs'],result['requests'],flush=True)
    for tag,url in [('auto',fx.Y),('b',fx.B),('tt',fx.T)]:
     if opts.only in (None,'video',tag):
      result=movie(ctx,p,sw,a,url,tag=='auto',capture and tag=='auto');data['videos'].append(result)
      print('video',engine,result['site'],result['firstDisplayMs'],result['fullBatchMs'],result['futureReady'],flush=True)
   if not opts.online and opts.only in (None,'faults'):
    data['failuresTested']=faults(ctx,p,sw,a)
   data.update(a.totals());data['remainingStorage']=storage(sw)
   assert not (a.ft or a.breach or a.other or a.blocked or a.urlBody)
   assert len(a.calls)>0
   if opts.online:assert all(q['status']==200 and q['batch']==q['distinct'] for q in a.calls)
   if opts.report:
    (BASE/opts.report).write_text(json.dumps(data,ensure_ascii=False,indent=2)+'\n',encoding='utf8')
   print('OK',len(a.calls),'requests, 0 FT, no stored session data',flush=True)
  except Exception:
   print('summary only',json.dumps([a.stage,a.ft,a.blocked,a.breach,a.other,a.calls[-5:],status(sw)],ensure_ascii=False)[:1340],flush=True)
   raise
  finally:ctx.close()
if __name__=='__main__':main()
