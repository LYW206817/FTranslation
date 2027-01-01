"""使用真实网络和临时 Chrome 实测公开页面及短视频。只输出计数、时延和通过状态。
默认拒绝联网。--online --page 打开 IANA 示例域说明。--online --tiktok 需要两个供测试的
公开视频详情页，依次从进程环境 FT_PUBLIC_CLIP_A 和 FT_PUBLIC_CLIP_B 读取。
只在当前临时进程中对照同一条官方 WebVTT 已收到的时间轴，不复取、不保留字幕或地址。
"""
import argparse
import os
import sys,contextlib,json,tempfile,time,importlib.util,re
from pathlib import Path
from urllib.parse import urlsplit
from types import SimpleNamespace
sys.dont_write_bytecode=True
base=Path(__file__).resolve().parent
spec=importlib.util.spec_from_file_location("direct",base/"test-direct.py")
d=importlib.util.module_from_spec(spec);spec.loader.exec_module(d)
@contextlib.contextmanager
def session(channel='chrome', *, profile=None, native_viewport=False, signed_in=True):
 directory=tempfile.TemporaryDirectory(prefix='ft-public-direct-') if profile is None else contextlib.nullcontext(profile)
 with d.sync_playwright() as pw,directory as td:
  args=['--no-first-run','--mute-audio','--disable-breakpad','--enable-unsafe-extension-debugging']
  if channel=='chromium':args+=['--disable-extensions-except='+d.EXT,'--load-extension='+d.EXT]
  layout={'no_viewport':True} if native_viewport else {'viewport':{'width':1240,'height':810}}
  ctx=pw.chromium.launch_persistent_context(td,channel=channel,headless=True,locale='en-US',
     **layout,args=args,ignore_default_args=['--disable-extensions'])
  try:
   if channel!='chromium':
    c=ctx.browser.new_browser_cdp_session();c.send('Extensions.loadUnpacked',{'path':d.EXT});c.detach()
   sw=ctx.service_workers[0] if ctx.service_workers else ctx.wait_for_event('serviceworker',timeout=18000)
   import account_fixture
   if signed_in: account_fixture.sign_in(ctx, sw)
   a=SimpleNamespace(engine='',calls=[],ft=0,violation=0,pending={})
   def onrequest(r):
    u=urlsplit(r.url)
    if u.hostname in ('127.0.0.1','localhost') or u.port==5214:
     a.ft+=1
     return
    if not r.service_worker or not r.service_worker.url.startswith('chrome-extension:'):return
    if u.hostname not in d.HOSTS.values():
     if u.scheme in ('http','https'):a.violation+=1
     return
    if u.hostname!=d.HOSTS.get(a.engine) or r.method!='POST' or {k for k,v in r.headers.items() if v}&{'cookie','authorization','referer','x-goog-api-key','ocp-apim-subscription-key'}:a.violation+=1
    batch=d.Audit.read(a,r)
    row={'lines':len(batch),'chars':sum(map(len,batch)),'http':0}
    a.calls.append(row)
    a.pending[r]=(row,time.monotonic())
   def onresponse(r):
    pair=a.pending.pop(r.request,None)
    if pair:
     row,t=pair
     fields=r.request.all_headers()
     row["sensitiveHeaderValue"]=bool({k for k,v in fields.items() if v}&{'cookie','authorization','referer','x-goog-api-key','ocp-apim-subscription-key'})
     row.update(http=r.status,ms=round(1000*(time.monotonic()-t)))
   ctx.on('request',onrequest);ctx.on('response',onresponse)
   print('version',ctx.browser.version,flush=True)
   yield ctx,sw,a
  finally:ctx.close()
def popup(ctx,p,sw):
 for attempt in range(3):
  try:
   popup=d.Popup(ctx,p,sw)
   assert popup.eval('!!tab')
   return popup
  except Exception:
   if attempt==2:raise
   p.bring_to_front();p.wait_for_timeout(840)
def stop(ctx,p,sw,pop=None):
 if d.status(sw)['running'] or d.status(sw)['armed']:
  info=d.info(sw)
  selector=('#lookup[aria-checked=true]' if info.get('scope')=='tools' else '#stop') if info.get('kind')=='page' else '#videoMode[aria-checked=true]'
  try:
   if not pop:pop=popup(ctx,p,sw)
   pop.eval('refresh()')
   permanent=selector.startswith('#videoMode') and pop.eval('video.always')
   if permanent:
    if not pop.eval("document.querySelector('#videoOptions').open"):assert pop.press('#videoOptions summary')
    assert pop.press('#videoAuto')
    assert pop.press('#applyChange')
    d.tick(p,lambda:pop.eval("!lock && !video.always"),'revoke saved site permission')
   assert pop.press(selector)
  except Exception:
   pop=popup(ctx,p,sw);pop.eval('refresh()');assert pop.press(selector)
  d.empty(p,sw)
 if pop:pop.close()
 st=d.storage(sw)
 return not(st['local'] or [k for k in st['session'] if not k.endswith('.budget')] or st['sync'])

def verify_network(report):
 assert report.get('empty') and not report.get('problem')
 assert report.get('calls') and not report['ft'] and not report['unexpected']
 assert all(x['http']==200 and x['lines'] and not x['sensitiveHeaderValue'] for x in report['calls'])

def iana(services):
 with session() as (ctx,sw,a):
  p=ctx.new_page()
  try:
   for engine in services:
    a.engine=engine;a.violation=0
    r=p.goto('https://www.iana.org/help/example-domains',timeout=24000,wait_until='domcontentloaded')
    p.bring_to_front();p.wait_for_timeout(720)
    assert p.url=='https://www.iana.org/help/example-domains' and r.status==200 and p.locator('h1').first.inner_text(timeout=5000)=='Example Domains'
    before=p.evaluate('document.body.innerHTML')
    n=len(a.calls)
    z,t=d.start(ctx,p,sw,a,'#run','page')
    d.tick(p,lambda:d.info(sw).get('paints',0)>=2 or d.info(sw).get('error'),'paragraphs',18500)
    tm=round((time.monotonic()-t)*1000)
    nodes=p.evaluate("()=>Array.from(document.querySelectorAll('[data-ft-translation]')).filter(n=>n.shadowRoot&&/[\\u4e00-\\u9fff]/.test(n.shadowRoot.textContent)).length")
    d.tick(p,lambda:d.info(sw).get('requests',0)>=3 or d.info(sw).get('error'),'all batches',16000);p.wait_for_timeout(400);stats=d.info(sw)
    clean=stop(ctx,p,sw,z)
    report={'site':'www.iana.org/help/example-domains','provider':engine,'status':r.status,'displayMs':tm,'nodes':nodes,'calls':a.calls[n:],'stats':stats,'restored':before==p.evaluate('document.body.innerHTML'),'empty':clean,'ft':a.ft,'unexpected':a.violation}
    print('report',json.dumps(report),flush=True)
    assert nodes>=2 and report['restored'] and not stats.get('error') and not stats.get('busy')
    verify_network(report)
  finally:p.close()

def frame(p):
 return p.evaluate(r"""()=>{const el=document.querySelector('[data-ft-bilingual][data-show]');const src=el?.shadowRoot?.querySelector('.src')?.textContent||'',t=el?.shadowRoot?.querySelector('.out')?.textContent||'';
 const native=[...document.querySelectorAll('.bili-subtitle-x-subtitle-panel-major-group .bili-subtitle-x-subtitle-panel-text,.ytp-caption-segment')].map(n=>n.textContent).join(' ');
 const v=document.querySelector('#movie_player video,#bilibili-player video,video');const key=s=>s.toLowerCase().replace(/[\s\p{P}]/gu,'');
 return {drawn:!!(src&&t&&el?.offsetHeight>1),pair:!!(src&&t&&src!==t&&(/[a-z]/i.test(src)&&/[\u4e00-\u9fff]/.test(t)||/[a-z]/i.test(t)&&/[\u4e00-\u9fff]/.test(src))),
 nativeOK:!!native&&!!src&&(key(native).includes(key(src))||key(src).includes(key(native))),at:Math.round(1000*(v?.currentTime||0)),ready:v?.readyState,paused:v?.paused,rate:v?.playbackRate}
 }""")
def run_series(links,engine,controls=False,always=False,rolling=False):
 streaming=always or rolling
 with session() as (ctx,sw,a):
  a.engine=engine
  p=ctx.new_page()
  result={'provider':engine,'browser':ctx.browser.version,'rolling':streaming};refs=[]
  def possible_cc(r):
   try:
    u=urlsplit(r.url)
    if not re.fullmatch(r'v[0-9]+m?-webapp\.(?:tiktok|tiktokcdn(?:-[a-z0-9]+)?)\.com',u.hostname or '') or '/video/tos/' not in u.path:return
    if r.status!=200 or r.request.resource_type!='fetch' or int(r.headers.get('content-length') or '0')>50000:return
    refs.append(r)

   except Exception:pass
  ctx.on('response',possible_cc)
  # 播放平台可能把 WebVTT 的 MIME 标成 video/mp4，按当前详情页官方原轨精确匹配。
  # 只解析 WebVTT 时间字段。诊断结果不包含时间轴、资源链接或字幕。
  def timelines(n):
   def num(s):
    a=s.split(':')
    return round((int(a[-3] if len(a)>2 else 0)*3600+int(a[-2])*60+float(a[-1]))*1000)
   for r in reversed(refs):
    try:
     if not p.evaluate("""observed=>{let v=JSON.parse(document.getElementById('__UNIVERSAL_DATA_FOR_REHYDRATION__').textContent).__DEFAULT_SCOPE__['webapp.video-detail'].itemInfo.itemStruct.video;
       return v.claInfo?.captionInfos?.some(c=>c.captionFormat==='webvtt'&&c.isOriginalCaption===true&&c.url===observed)}""",r.url):continue
     body=r.body()
     if not body.startswith(b'WEBVTT'):continue
     matches=re.findall(rb'(?m)^((?:\d\d:)?\d\d:\d\d\.\d\d\d)\s+-->\s+((?:\d\d:)?\d\d:\d\d\.\d\d\d)',body)
     if len(matches)==n:return [(num(x.decode()),num(y.decode())) for x,y in matches]
    except Exception as e:print('cc body not exposed',type(e).__name__);continue
   return []
  def check_gate():
   nonlocal stage
   if p.locator('[role=dialog]:visible').filter(has_text=re.compile('birth|age verification|verify your age',re.I)).count():
    stage='ageGate'
    raise AssertionError('site requires user verification')

  def ready():
   check_gate()
   q=d.info(sw)
   if q.get('error'):return True
   if streaming:return q.get('rows',0)>=3 and q.get('futureReady',0)>0 and not q.get('busy')
   return q.get('rows',0)>=3 and q.get('cache',0)>=q.get('rows') and not q.get('busy')
  def play():
   check_gate()
   p.wait_for_function("Array.from(document.querySelectorAll('video')).some(v=>v.readyState>=2&&v.getBoundingClientRect().width>100)",timeout=24500)
   check_gate()
   p.evaluate("""()=>{const v=[...document.querySelectorAll('video')].find(v=>v.readyState>=2&&v.getBoundingClientRect().width>100);
    if(v){v.muted=true;v.play().catch(()=>{})}}""")
  def verify():
   st=d.info(sw)
   result.setdefault('videos',[]);data={'rows':st.get('rows'),'error':st.get('error'),'kind':st.get('kind'),'futureReady':st.get('futureReady'),'batchCount':st.get('requests'),'automatic':st.get('automatic'),'sourceChecks':len(refs),'checks':[]}
   data.update(always=st.get('always',False),trackMs=st.get('trackMs'))
   result['videos'].append(data)
   if not st.get('rows'):return
   stamps=timelines(st['rows'])
   data.update(parsedCues=len(stamps),callsBefore=len(a.calls))
   if not stamps:return
   candidates=[i for i,(x,y) in enumerate(stamps) if y-x>950]
   if streaming:
    # Long clips have a rolling buffer. Allow for translation after a cold jump.
    longer=[i for i in candidates if stamps[i][1]-stamps[i][0]>=2200]
    if len(longer)>=3:candidates=longer
   for label,ord,rate in [('forward',-1,1),('back',0,1.5),('middle',len(candidates)//2,2)]:
    check_gate()
    i=candidates[ord]
    start,end=stamps[i]
    pos=start+min(350,(end-start)//4)
    timer=time.perf_counter()
    p.evaluate("""([pos,rate,start,end])=>{let v=document.querySelector('[data-ft-bilingual]')?.parentElement?.querySelector('video')||
       [...document.querySelectorAll('video')].find(v=>v.readyState>0&&v.offsetWidth>100);
       const el=document.querySelector('[data-ft-bilingual]');
       const metrics={start:performance.now(),waiting:0},stamp=()=>Math.round(performance.now()-metrics.start);
       const check=()=>{if(v.seeking||v.readyState<2||v.currentTime*1000<start||v.currentTime*1000>=end)return;
         if(metrics.videoReady===undefined)metrics.videoReady=stamp();
         if(metrics.dual===undefined&&el?.hasAttribute('data-show')&&el?.offsetHeight>1&&el.shadowRoot?.querySelector('.out')?.textContent?.length)metrics.dual=stamp()};
       const events=new AbortController();
       for(const name of ['seeking','seeked','playing','waiting','canplay','loadeddata','timeupdate']){
        v.addEventListener(name,()=>{if(name==='waiting')metrics.waiting++;
         if(name==='seeked'&&metrics.seeked===undefined)metrics.seeked=stamp();check();},{signal:events.signal});}
       const mo=new MutationObserver(check);if(el){mo.observe(el,{attributes:true,attributeFilter:['data-show']});mo.observe(el.shadowRoot,{subtree:true,characterData:true,childList:true});}
       let id=requestAnimationFrame(function loop(){check();if(stamp()<8000)id=requestAnimationFrame(loop);});
       window.__ftCheckFinish=()=>{check();mo.disconnect();events.abort();cancelAnimationFrame(id);delete metrics.start;delete window.__ftCheckFinish;return metrics};
       v.muted=true;v.playbackRate=rate;v.currentTime=pos/1000;v.play().catch(()=>{});}""",[pos,rate,start,end])
    ok=False;misaligned=0
    elapsed=0
    while elapsed<7000:
     q=frame(p)
     s=d.info(sw)
     if not q['paused'] and q['ready']>=2 and start<=q['at']<end and abs(q['rate']-rate)<.05 and q['drawn'] and q['pair']:
      if s.get('painted')==i and s.get('index')==i:
       ok=True;break
      misaligned+=1
     p.wait_for_timeout(50)
     elapsed=round(1000*(time.perf_counter()-timer))
    event=p.evaluate('window.__ftCheckFinish()')
    data['checks'].append({'mediaMs':event,'seek':label,'rate':rate,'alignedVttIndex':ok,'mismatchedSamples':misaligned,'untilVisibleMs':round(1000*(time.perf_counter()-timer))})
   if streaming:
    # Do not mix cancellation on navigation with a completed-request assertion.
    p.evaluate("document.querySelector('[data-ft-bilingual]')?.parentElement?.querySelector('video')?.pause()")
    d.tick(p,lambda:not d.info(sw).get('busy') and not a.pending,'settled requests',11000)
   data['seekExtraCalls']=len(a.calls)-data['callsBefore']
  def unobstructed():
   # Only dismiss the feed tutorial and skip optional login. No guest data entry.
   def hit():
    return p.evaluate("""()=>{const el=document.querySelector('[data-ft-launcher]');
     if(!el)return false;
     const r=el.getBoundingClientRect();
     return r.width>0 && document.elementFromPoint(r.x+r.width/2,r.y+r.height/2)===el}""")
   def check():
    check_gate()
    if hit():return True
    # The optional sign-in sheet offers Skip. Do not select a login provider or
    # interact with any age, consent or verification challenge.
    modal=p.locator('[class*=DivModalContainer]').filter(has=p.locator('[data-e2e=policy-confirm-tips]'))
    if modal.count()==1 and modal.is_visible():
     skip=modal.get_by_text('Skip',exact=True)
     if modal.get_by_text('Log in to TikTok',exact=True).is_visible() and skip.count()==1 and skip.is_visible():
      skip.click(timeout=3000);result['skippedLogin']=True
     return False
    coach=p.locator('main').filter(has_text='click the arrows on the right to browse your feed.')
    if coach.count()==1 and not coach.locator('video').count():
     got=coach.get_by_role('button',name='Got it',exact=True)
     if got.count()==1 and got.is_visible():
      try:got.click(timeout=800);result['tutorial']=True
      except Exception:return False
    return False
   d.tick(p,check,'player overlay',21500)
   p.wait_for_timeout(280)
   assert hit()
  stage='first'
  try:
   p.goto(links[0],wait_until='domcontentloaded',timeout=38000)
   p.bring_to_front()
   play()
   if always or controls:unobstructed()
   if controls:
    ui_spec=importlib.util.spec_from_file_location('player_ui',base/'test-controls.py')
    ui=importlib.util.module_from_spec(ui_spec);ui_spec.loader.exec_module(ui)
    menu=ui.Controls(ctx,p)
    def player_open():
     nonlocal stage
     d.tick(p,lambda:menu.visible('open'),'player button',8500)
     pt=menu.point('open')
     if not p.evaluate('([x,y])=>document.elementFromPoint(x,y)===document.querySelector("[data-ft-launcher]")',pt):
      stage='playerOverlay'
      raise AssertionError('site overlay obscures the player')
     menu.click('open')
    player_open()
    assert menu.visible('start') and not a.calls
    if engine=='google':
     menu.click('provider');p.keyboard.press('End');p.keyboard.press('ArrowUp');p.keyboard.press('Enter')
     p.wait_for_timeout(200)
    if always:menu.click('always')
    menu.click('start')
    d.tick(p,lambda:d.info(sw).get('active'),'trusted click',4500)
    assert d.info(sw)['provider']==engine and d.info(sw)['automatic']==always
    result['entry']='player'
   elif always:
    pop=popup(ctx,p,sw)
    pop.service('video',engine)
    pop.enable_site()
    d.tick(p,lambda:d.info(sw).get('always'),'site opt-in')
    pop.close()
    result['entry']='popup'
   else:
    pop,_=d.start(ctx,p,sw,a,'#videoMode','video');pop.close()
   d.tick(p,ready,'initial caption',26000);verify()
   stage='autoNext';refs.clear()
   p.goto(links[1],wait_until='domcontentloaded',timeout=38000);p.bring_to_front()
   play()
   if always or controls:unobstructed()
   if not always:
    if controls:
     player_open()
     if engine=='google':
      menu.click('provider');p.keyboard.press('End');p.keyboard.press('ArrowUp');p.keyboard.press('Enter')
      p.wait_for_timeout(200)
     menu.click('start')
    else:
     pop,_=d.start(ctx,p,sw,a,'#videoMode','video');pop.close()
   d.tick(p,ready,'next caption',26000);verify()
   if controls:
    player_open();menu.click('stop')
    result['empty']=d.empty(p,sw)
   else:result['empty']=stop(ctx,p,sw)
  except Exception as e:
   result['problem']=[stage,type(e).__name__]
   result['diagnosis']=d.status(sw)
   try:result['empty']=stop(ctx,p,sw)
   except Exception:result['empty']=False
  finally:
   refs.clear()
   result.update(calls=a.calls,ft=a.ft,unexpected=a.violation)
   print('report',json.dumps(result),flush=True)
   p.close()
  verify_network(result)
  assert len(result['videos'])==2
  for v in result['videos']:
   assert v['kind']=='vtt' and v['rows']==v['parsedCues'] and v['rows']>=3 and v['automatic']==always
   assert v['always']==always and v['futureReady']>0 and len(v['checks'])==3
   if not streaming:assert not v['seekExtraCalls']
   assert all(q['alignedVttIndex'] and not q['mismatchedSamples'] for q in v['checks'])

def main():
 parser=argparse.ArgumentParser(description=__doc__)
 parser.add_argument('--online',action='store_true',required=True)
 parser.add_argument('--page',action='store_true')
 parser.add_argument('--tiktok',action='store_true')
 parser.add_argument('--controls',action='store_true',help='从 TikTok 播放器入口开始与停止')
 parser.add_argument('--always',action='store_true',help='验证本站自动翻译授权、换片及长视频冷跳转，完成后撤销')
 parser.add_argument('--rolling',action='store_true',help='测长视频冷跳转，允许补译，短视频默认仍检查零额外请求')
 parser.add_argument('--provider',choices=d.HOSTS)
 args=parser.parse_args()
 if not args.page and not args.tiktok:parser.error('请选择 --page 或 --tiktok')
 if args.tiktok:
  links=[os.environ.pop('FT_PUBLIC_CLIP_'+k,'') for k in ('A','B')]
  if links[0]==links[1] or not all(re.fullmatch(r'https://www\.tiktok\.com/@[\w.]+/video/[0-9]{12,24}/?',u) for u in links):
   parser.error('请提供两个不同的公开 TikTok 视频详情页，不含查询字符串。')
 services=[args.provider] if args.provider else list(d.HOSTS)
 if args.page:iana(services)
 if args.tiktok:
  for engine in services:run_series(links,engine,args.controls,args.always,args.rolling)
if __name__=='__main__':
 try:main()
 except Exception as error:
  print('public test failed',type(error).__name__)
  raise SystemExit(1) from None
