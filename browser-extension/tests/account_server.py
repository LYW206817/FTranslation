"""仅供账号验收。使用临时 SQLite、随机管理员密钥和回环上游，邮件验证码留在内存。"""
import contextlib
import http.server
import json
import os
from pathlib import Path
import queue
import re
import secrets
import shutil
import socket
import subprocess
import threading
import time
import urllib.error
import urllib.request

ROOT = Path(__file__).resolve().parents[2]


class Upstream(http.server.BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers['Content-Length'])))
        message = body['messages'][0]['content']
        self.server.batches.append(len(message))
        tags = re.findall(r'\[0[1-8]\]', message)
        answer = '\n'.join(tag + ' 这是一段测试译文。' for tag in tags) if tags else '这是一段测试译文。'
        finish = 'length' if self.server.truncated else 'stop'
        reply = {'choices': [{'message': {'content': answer}, 'finish_reason': finish}],
                 'usage': {'prompt_tokens': 10, 'completion_tokens': 12}}
        data = json.dumps(reply).encode()
        self.send_response(200)
        self.send_header('Content-Type', 'application/json')
        self.send_header('Content-Length', str(len(data)))
        self.end_headers()
        self.wfile.write(data)


class Isolated:
    def __init__(self, temp):
        self.temp = Path(temp)
        self.codes = queue.Queue()
        self.key = secrets.token_hex(32)
        self.http = urllib.request.build_opener(urllib.request.ProxyHandler({}))
        self.app = self.temp / 'server'
        self.extension = self.temp / 'extension'
        with socket.socket() as sock:
            sock.bind(('127.0.0.1', 0))
            self.url = 'http://127.0.0.1:' + str(sock.getsockname()[1])

    def api(self, path, body=None, token=None, admin=False, method=None):
        assert path.startswith('/') and not path.startswith('//')
        headers = {'Content-Type': 'application/json'}
        if admin:
            headers['X-Admin-Token'] = self.key
        if token:
            headers['Authorization'] = 'Bearer ' + token
        request = urllib.request.Request(self.url + path, json.dumps(body).encode() if body is not None else None,
                                         headers,method=method)
        with self.http.open(request, timeout=8) as response:
            return json.loads(response.read() or b'null')

    def stats(self):
        return self.api('/api/v1/admin/extension-stats?days=7', admin=True)

    def collect(self, stream):
        with stream:
            for line in stream:
                match = re.search(rb'verification code for .*? is (\d{6})', line)
                if match:
                    self.codes.put(match.group(1).decode())

    def copy(self):
        release = ROOT / 'server/FastTranslation.Server/bin/Release/net10.0'
        if not (release / 'FastTranslation.Server.dll').is_file():
            raise RuntimeError('请先构建 Release 服务端')
        shutil.copytree(release, self.app, ignore=shutil.ignore_patterns('data', '*.db*', 'appsettings.*.json'))
        shutil.copytree(ROOT / 'browser-extension/extension', self.extension, ignore=shutil.ignore_patterns('_metadata'))
        for name in ['account-session.js', 'manifest.json']:
            path = self.extension / name
            data = path.read_text(encoding='utf-8')
            assert 'https://ftranslation.cn' in data
            path.write_text(data.replace('https://ftranslation.cn', 'http://127.0.0.1' if name == 'manifest.json' else self.url),
                            encoding='utf-8')

    @contextlib.contextmanager
    def running(self):
        self.copy()
        with http.server.ThreadingHTTPServer(('127.0.0.1', 0), Upstream) as upstream:
            self.upstream = upstream
            upstream.truncated = False
            upstream.batches = self.batches = []
            threading.Thread(target=upstream.serve_forever, daemon=True).start()
            gateway = 'http://127.0.0.1:' + str(upstream.server_port)
            env = {k: v for k, v in os.environ.items() if not k.upper().startswith(('SERVER__','ASPNETCORE_','DOTNET_'))
                   and not k.upper().endswith('_PROXY')}
            env.update(DOTNET_ENVIRONMENT='Development', ASPNETCORE_ENVIRONMENT='Development',
                       ASPNETCORE_URLS=self.url, NO_PROXY='localhost,127.0.0.1',
                       Server__DatabasePath=str(self.temp / 'test.db'), Server__SigningKey=secrets.token_hex(48),
                       Server__AdminToken=self.key, Server__AuthRequestsPerMinute='1000', Server__AdminRequestsPerMinute='1000',
                       Server__Smtp__Host='', Server__Smtp__From='', Server__RequireEmailVerification='true',
                       Server__Gateway__Enabled='true', Server__Gateway__ApiKey='isolated-fake',
                       Server__Gateway__BaseUrl=gateway + '/v1', Server__Gateway__ImageBaseUrl=gateway + '/image',
                       Server__Gateway__OcrBaseUrl=gateway + '/ocr')
            child = subprocess.Popen(['dotnet', 'FastTranslation.Server.dll'], cwd=self.app, env=env,
                                     stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                                     creationflags=getattr(subprocess, 'CREATE_NO_WINDOW', 0))
            threading.Thread(target=self.collect, args=(child.stdout,), daemon=True).start()
            try:
                for _ in range(150):
                    if child.poll() is not None:
                        raise RuntimeError('临时服务启动失败')
                    try:
                        if self.api('/health')['status'] == 'ok':
                            break
                    except OSError:
                        time.sleep(.1)
                else:
                    raise TimeoutError('临时服务未就绪')
                yield self
            finally:
                if child.poll() is None:
                    child.terminate()
                    child.wait(timeout=8)
                upstream.shutdown()
