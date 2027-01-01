"""One-use loopback collector for the transient test extension. The normal extension never uses it."""
from pathlib import Path
from http.server import BaseHTTPRequestHandler, HTTPServer
import json, os, re, sqlite3, shutil, secrets, math, time, hashlib, sys, tempfile
from urllib.parse import urlsplit
BASE=Path(__file__).resolve().parent
DB=Path(os.environ['LOCALAPPDATA'])/'FastTranslation'/'Manual325'/'manual-gateway.sqlite'
def ledger(owner):
    c=sqlite3.connect(DB.as_uri()+'?mode=ro',uri=True,timeout=3)
    try:
        rows=c.execute('SELECT model,chars,tokens_in,tokens_out,cost_micros FROM usage_events WHERE user_id=? ORDER BY id',(owner,)).fetchall()
        count=lambda t,extra='':c.execute('SELECT count(*) FROM '+t+' WHERE user_id=? '+extra,(owner,)).fetchone()[0]
        return dict(calls=len(rows),chars=sum(r[1] for r in rows),prompt=sum(r[2] for r in rows),completion=sum(r[3] for r in rows),costMicros=sum(r[4] for r in rows),
          flash=all(r[0]=='qwen-mt-flash' for r in rows),priceMatches=sum(((i*70+o*195+50)//100)==m for _,_,i,o,m in rows),
          notes=count('notes'),refresh=count('refresh_tokens','AND revoked_at IS NULL'),pending=count('quota_reservations'))
    finally:c.close()
class Collector(BaseHTTPRequestHandler):
    def log_message(self,*args):pass
    def do_POST(self):
        server=self.server
        length=int(self.headers.get('Content-Length','0'))
        origin=self.headers.get('Origin','')
        if self.path!='/aggregate' or not secrets.compare_digest(self.headers.get('X-FT-Test',''),server.nonce) or length>32768 or (origin and not re.fullmatch('chrome-extension://[a-p]{32}',origin)):
            self.send_error(403);return
        try:
            event=json.loads(self.rfile.read(length))
            part=event['part']; assert re.fullmatch(r'[A-Za-z0-9.-]{1,42}',part)
            data=event['data']
            if part=='registered':
                owner=data.pop('owner')
                assert isinstance(owner,(str,int)) and len(str(owner))<90
                server.owner=owner
            def safe(value):
                if isinstance(value,dict):return all(re.fullmatch(r'[a-zA-Z][a-zA-Z0-9]{0,27}',k) and safe(x) for k,x in value.items())
                if isinstance(value,list):return len(value)<=44 and all(safe(x) for x in value)
                if isinstance(value,str):return bool(re.fullmatch(r'[a-z0-9.\-]{0,48}',value))
                return value is None or isinstance(value,(int,float)) and math.isfinite(value)
            assert safe(data)
            item={'part':part,'data':data}
            if server.owner is not None and part not in ['start','registered','login']:
                item['ledger']=ledger(server.owner)
            server.events.append(item)
            print('qa',part,json.dumps(data,separators=(',',':'))[:500],flush=True)
            if part=='finished':
                print('ledger',json.dumps(item.get('ledger',{})),flush=True)
                server.done=True
            self.send_response(200);self.send_header('Content-Length','0');self.send_header('Cache-Control','no-store');self.end_headers()
        except Exception as exc:
            print('collector',type(exc).__name__,flush=True);self.send_error(400)
def create(stage,plan):
    root=BASE.parent/'extension'
    for src in root.iterdir():
        if src.is_file():shutil.copy2(src,stage/src.name)
    for name in ['qa-runner.js','qa-sampler.js']:shutil.copy2(BASE/name,stage/name)
    m=json.loads((stage/'manifest.json').read_text(encoding='utf-8'))
    m['host_permissions']=['http://127.0.0.1/*' if x=='https://ftranslation.cn/*' else x for x in m['host_permissions']]
    source=stage/'account-session.js'
    code=source.read_text(encoding='utf-8')
    assert "const origin = 'https://ftranslation.cn';" in code
    source.write_text(code.replace('https://ftranslation.cn','http://127.0.0.1:5214'),encoding='utf-8')
    m['name']='FT Caption Lab QA';m['background']['service_worker']='qa-runner.js'
    for entry in m['content_scripts']:
        if entry.get('world')=='ISOLATED':
            entry['js'].append('qa-sampler.js')
    (stage/'manifest.json').write_text(json.dumps(m,ensure_ascii=False),encoding='utf-8')
    (stage/'qa-plan.js').write_text('const QA_PLAN='+json.dumps(plan)+';',encoding='utf-8')
    return {p.name:hashlib.sha256(p.read_bytes()).hexdigest() for p in root.glob('*') if p.is_file()}
def main(tests,tag):
    assert re.fullmatch('[a-z0-9-]{1,24}',tag)
    assert DB.is_file()
    for test in tests:
        r=urlsplit(test['url'])
        assert r.scheme=='https' and ((r.hostname in ['www.bilibili.com','www.youtube.com'] and r.path.startswith(('/video/','/watch'))) or (r.hostname=='www.tiktok.com' and re.fullmatch(r'/@[\w.]+/video/\d+',r.path)))
    with HTTPServer(('127.0.0.1',0),Collector) as s:
        s.nonce=secrets.token_hex(18);s.events=[];s.done=False;s.timeout=2;s.owner=None
        stage=BASE/'live-a1'
        if tag=='a1':
            stage.mkdir(exist_ok=False)
        else:
            assert stage.is_dir() and not stage.is_symlink() and stage.resolve().parent==BASE.resolve()
            assert json.loads((stage/'manifest.json').read_text(encoding='utf-8'))['name']=='FT Caption Lab QA'
            assert not (BASE/('result-'+tag+'.json')).exists()
        hashes=create(stage,dict(nonce=s.nonce,port=s.server_port,tests=tests))
        print('stage',stage,flush=True)
        deadline=time.monotonic()+1200
        while not s.done and time.monotonic()<deadline:s.handle_request()
        (BASE/('result-'+tag+'.json')).write_text(json.dumps({'build':hashes,'finished':s.done,'events':s.events},indent=2),encoding='utf-8')
        if not s.done:print('unconfirmed',flush=True)
if __name__=='__main__':
    main(json.loads(sys.stdin.readline().lstrip('\ufeff')),sys.argv[1])
