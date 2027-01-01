"""Local Caddy integration checks. Only loopback, temporary fixtures and fake credentials."""
import argparse
import base64
import gzip
import hashlib
import http.client
import json
import re
import runpy
import socket
import subprocess
import tempfile
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path


ROOT = Path(__file__).resolve().parents[2]
HOST = "127.0.0.1"
CANARY = "test-only-secret-marker"


class Backend(BaseHTTPRequestHandler):
    def respond(self):
        if self.path == "/api/test-unavailable":
            self.close_connection = True
            return
        size = int(self.headers.get("Content-Length", "0"))
        self.rfile.read(size)
        self.send_response(200)
        self.send_header("Set-Cookie", "fake=" + CANARY)
        self.end_headers()
        self.wfile.write(f"{self.command} {self.path} {size}".encode())

    do_GET = do_POST = do_PATCH = do_DELETE = respond

    def log_message(self, *args):
        pass


def check(binary, temp, backend_port):
    with socket.socket() as sock:
        sock.bind((HOST, 0))
        port = sock.getsockname()[1]
    for folder, name in [
        ("fasttranslation", "index.html"), ("fasttranslation", "sitemap.xml"), ("fasttranslation", "assets/site.js"),
        ("fasttranslation", "extension/index.html"), ("fasttranslation", "extension/privacy.html"),
        ("fasttranslation", "assets/hidden.bak"), ("fasttranslation", "unlisted.txt"),
        ("fasttranslation-admin", "index.html"), ("fasttranslation-updates", "version.json"),
        ("fasttranslation-updates", "v2/version.json"), ("fasttranslation-download", "test.exe"),
    ]:
        path = temp / folder / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_text("fixture " + name, encoding="utf8")

    config = (ROOT / "deploy/Caddyfile").read_text(encoding="utf8")
    config = config.replace("__DOMAIN__ www.__DOMAIN__ {", f"http://:{port} {{\n\tbind {HOST}")
    config = config.replace("__DOMAIN__", "ftranslation.cn")
    config = config.replace("__ACME_EMAIL__", "qa@example.test")
    config = config.replace("127.0.0.1:5080", f"{HOST}:{backend_port}")
    config = config.replace("/var/www/", "./").replace("/var/log/caddy/", "./")
    assert f"bind {HOST}" in config and "127.0.0.1:5080" not in config
    (temp / "Caddyfile").write_text(config, encoding="utf8")
    args = ["--config", "Caddyfile", "--adapter", "caddyfile"]
    subprocess.run([binary, "validate", *args], cwd=temp, check=True, stdout=subprocess.DEVNULL)
    with (temp / "system.log").open("wb") as log:
        caddy = subprocess.Popen([binary, "run", *args], cwd=temp, stdout=log, stderr=log)
        try:
            for _ in range(100):
                try:
                    with socket.create_connection((HOST, port), timeout=0.1):
                        break
                except OSError:
                    if caddy.poll() is not None:
                        raise RuntimeError("Caddy startup failed")
                    time.sleep(0.05)
            expected = []

            def request(url, status, method="GET", size=0, headers=None):
                conn = http.client.HTTPConnection(HOST, port, timeout=4)
                try:
                    conn.request(method, url, b"x" * size, {
                        "X-Admin-Token": CANARY, "Cookie": "test=" + CANARY,
                        "Authorization": "Bearer " + CANARY, "Referer": "https://example.test/" + CANARY,
                        **(headers or {}),
                    })
                    response = conn.getresponse()
                    body = response.read()
                    assert response.status == status, (method, url, response.status, status)
                    expected.append(status)
                    return response.headers, body
                finally:
                    conn.close()

            head, page = request("/?campaign=" + CANARY, 200)
            assert page == b"fixture index.html" and head["X-Frame-Options"] == "DENY"
            policy = head["Content-Security-Policy"]
            html = (ROOT / "site/index.html").read_text(encoding="utf8")
            for script in re.findall(r"<script>(.*?)</script>", html, re.S):
                digest = base64.b64encode(hashlib.sha256(script.encode()).digest()).decode()
                assert f"'sha256-{digest}'" in policy, "Homepage inline script does not match CSP"
            assert "unsafe-inline" not in policy
            request("/assets/site.js", 200)
            assert request("/sitemap.xml", 200)[0]["Cache-Control"] == "no-cache"
            for path in ("/extension/", "/extension/privacy.html"):
                headers, _ = request(path, 200)
                assert headers["Cache-Control"] == "no-cache"
                assert "unsafe-inline" not in headers["Content-Security-Policy"]
                request(path, 200, "HEAD")
                redirect, _ = request(path, 301, headers={"Host": "www.ftranslation.cn"})
                assert redirect["Location"] == "https://ftranslation.cn" + path
            request("/extension/private.txt", 404)
            h, _ = request("/", 301, headers={"Host": "www.ftranslation.cn"})
            assert h["Location"] == "https://ftranslation.cn/", h["Location"]
            h, _ = request("/index.html?from=www", 301, headers={"Host": "www.ftranslation.cn"})
            assert h["Location"] == "https://ftranslation.cn/index.html?from=www", h["Location"]
            request("/", 200, headers={"Host": "ftranslation.cn"})
            request("/health", 200, headers={"Host": "www.ftranslation.cn"})
            request("/updates/version.json", 200, headers={"Host": "www.ftranslation.cn"})
            request("/dl/test.exe", 200, headers={"Host": "www.ftranslation.cn"})
            request("/api/v1/auth/login", 200, "POST", 16, headers={"Host": "www.ftranslation.cn"})
            request("/unlisted.txt", 404)
            request("/assets/hidden.bak", 404)
            request("/assets/.hidden", 404)
            request("/" + CANARY, 404)
            request("/", 405, "POST")
            request("/admin", 308)
            assert request("/admin/", 200)[0]["Cache-Control"] == "no-store"
            request("/updates/version.json", 200)
            request("/updates/v2/version.json", 200)
            request("/dl/test.exe", 200, "HEAD")
            assert request("/dl/test.exe", 206, headers={"Range": "bytes=0-2"})[1] == b"fix"
            request("/health", 200)
            request("/api/v1/auth/login", 200, "POST", 1024)
            request("/api/v1/auth/login", 413, "POST", 65537)
            request("/api/v1/account/password/", 413, "POST", 65537)
            request("/api/v1/admin/codes/" + CANARY + "/revoke", 200, "POST")
            request("/api/v1/notes/example", 200, "PATCH")
            request("/api/v1/notes/example", 200, "DELETE")
            assert request("/v1/images", 200, "POST", 131072)[1].endswith(b"131072")
            request("/api/test-unavailable", 502)
            time.sleep(0.2)
        finally:
            caddy.terminate()
            caddy.wait(timeout=5)
    system = (temp / "system.log").read_text(encoding="utf8")
    access = (temp / "ft-access.json").read_text(encoding="utf8")
    assert CANARY not in system + access, "Synthetic credential reached a log"
    errors = [json.loads(line) for line in system.splitlines() if line.startswith("{")]
    assert any(e.get("status") == 502 and "request" not in e for e in errors), "Missing filtered 502"
    entries = [json.loads(line) for line in access.splitlines()]
    assert [e["status"] for e in entries] == expected
    for e in entries:
        assert "resp_headers" not in e and "user_id" not in e
        assert not {"headers", "uri", "tls"} & e["request"].keys()
        assert e["request"]["remote_ip"] == HOST
    areas = {e.get("area") for e in entries}
    assert {"home", "health", "auth/login", "api/admin", "updates", "dl", "other"} <= areas, areas
    check_monitor(temp / "ft-access.json", entries)
    print(f"PASS: {len(expected)} HTTP checks, CSP, sanitized request and reverse proxy error logs")


def check_monitor(path, entries):
    report = runpy.run_path(str(ROOT / "deploy/ft-web-watch.py"))["report"]
    now = time.time()
    warn, summary = report(path, now)
    assert not warn and f"total={len(entries)} " in summary and "server_errors=1" in summary, summary
    event = next(e for e in entries if e["area"] == "api/admin")
    event["ts"] = now - 10
    event["status"] = 403
    archive = path.with_name("ft-access-previous.json.gz")
    with gzip.open(archive, "wt", encoding="utf8") as rotated:
        rotated.write((json.dumps(event) + "\n") * 4)
    assert not report(path, now)[0]
    with path.open("a", encoding="utf8") as log:
        log.write(json.dumps(event) + "\n")
    warning, summary = report(path, now)
    assert warning and "admin_denied=5" in summary and HOST not in summary, summary
    assert not report(path, now + 600)[0]
    assert report(path.with_name("missing.json"), now)[0]
    for status, area, n in [(404, "other", 30), (429, "api/auth", 10), (500, "api", 5),
                            (401, "auth/login", 20)]:
        event.update(status=status, area=area)
        test_log = path.with_name("threshold.json")
        test_log.write_text((json.dumps(event) + "\n") * n, encoding="utf8")
        assert report(test_log, now)[0], status
    print("PASS: real log ingestion, compressed rotation, expiry, missing file and five alert conditions")


if __name__ == "__main__":
    if not __debug__:
        raise SystemExit("Run without -O so assertions are enabled")
    parser = argparse.ArgumentParser()
    parser.add_argument("--caddy", default="caddy")
    with tempfile.TemporaryDirectory(prefix="ft-caddy-qa-") as folder:
        with ThreadingHTTPServer((HOST, 0), Backend) as server:
            threading.Thread(target=server.serve_forever, daemon=True).start()
            try:
                check(parser.parse_args().caddy, Path(folder), server.server_port)
            finally:
                server.shutdown()
