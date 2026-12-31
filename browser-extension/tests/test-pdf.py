"""Chrome MV3 PDF 入口和本机文字层验证。仅使用自制 PDF 和模拟微软翻译。"""
import importlib.util
import json
import re
import tempfile
import time
from pathlib import Path
from urllib.parse import urlsplit

import fitz
from playwright.sync_api import Error, expect

BASE = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location("public", BASE / "test-public.py")
public = importlib.util.module_from_spec(spec)
spec.loader.exec_module(public)
HOST = "https://pdf.ft-lab.test"
SHARED = "Sample 110 describes a garden."
FIRST = "Sample 120 wraps across two lines."
SECOND = "Sample 210 appears on page two."
DELAYED = "Sample 310 is waiting for translation."


def fixture():
    doc = fitz.open()
    page = doc.new_page()
    page.insert_text((50, 72), "Field notes", fontsize=21)
    for index, text in enumerate((SHARED, "Sample 120 wraps across", "two lines.")):
        page.insert_text((50, (108, 143, 158)[index]), text, fontsize=12)
    page = doc.new_page()
    page.insert_text((50, 70), SHARED, fontsize=12)
    page.insert_text((50, 110), SECOND, fontsize=12)
    page = doc.new_page()
    page.insert_text((50, 70), DELAYED, fontsize=12)
    page = doc.new_page()
    pix = fitz.Pixmap(fitz.csRGB, fitz.IRect(0, 0, 4, 4), False)
    pix.clear_with(180)
    page.insert_image(fitz.Rect(10, 10, 120, 120), pixmap=pix)
    page = doc.new_page()
    page.insert_text((50, 70), "这是中文测试段落。", fontname="china-s", fontsize=15)
    return doc


class Mock:
    def __init__(self, ctx, pdf):
        self.pdf = pdf
        self.lines = []
        self.waiting = []
        self.peak = 0
        self.hold = False
        self.partial = False
        self.page_fetches = []
        self.unexpected = []
        ctx.route("**/*", self.route)

    def route(self, route):
        request = route.request
        url = urlsplit(request.url)
        if url.scheme not in ("http", "https"):
            return route.continue_()
        if url.hostname == "pdf.ft-lab.test" and request.method == "GET":
            if request.resource_type == "fetch":
                assert not any(request.headers.get(k) for k in ("cookie", "authorization", "referer"))
                self.page_fetches.append(url.path)
            if url.path in ("/document.pdf", "/document"):
                return route.fulfill(content_type="application/pdf", body=self.pdf)
            docs = {
                "/": '<iframe src="/document.pdf" title="Synthetic fixture"></iframe>',
                "/cross": '<iframe src="https://other.ft-lab.test/document.pdf"></iframe>',
                "/multiple": '<iframe src="/document.pdf"></iframe><object data="/document.pdf?other"></object>',
                "/redirect-host": '<embed type="application/pdf" src="/jump">',
            }
            if url.path == "/jump":
                return route.fulfill(status=302, headers={"location": "https://other.ft-lab.test/document.pdf"})
            if url.path in docs:
                return route.fulfill(content_type="text/html", body=docs[url.path])
        if url.hostname == "edge.microsoft.com" and request.service_worker and request.method == "POST":
            assert not any(request.headers.get(k) for k in ("cookie", "authorization", "referer"))
            lines = request.post_data_json
            self.lines.append(lines)
            if self.hold:
                self.waiting.append((route, lines, url.query))
                self.peak = max(self.peak, len(self.waiting))
                return
            return self.reply(route, lines, url.query)
        if request.service_worker:
            self.unexpected.append(url.hostname)
        return route.abort()

    def reply(self, route, lines, query):
        def answer(text):
            if self.partial and text == SECOND:
                return {"translations": []}
            marker = re.search(r"Sample (\d+)", text)
            to = "en" if "to=en" in query else "zh-Hans"
            result = "English translation" if to == "en" else "模拟译文 " + (marker[1] if marker else "标题")
            return {"translations": [{"text": result, "to": to}]}
        route.fulfill(json=[answer(text) for text in lines])

    def release(self):
        self.hold = False
        waiting, self.waiting = self.waiting, []
        for route, lines, query in waiting:
            try:
                self.reply(route, lines, query)
            except Error as error:
                if "disposed" not in str(error).lower() and "cancel" not in str(error).lower():
                    raise


def open_reader(ctx, source, worker, selector="#pdfLocal"):
    source.bring_to_front()
    pop = public.popup(ctx, source, worker)
    with ctx.expect_page(timeout=8000) as created:
        assert pop.press('#more') and pop.press(selector)
    reader = created.value
    reader.wait_for_url(re.compile(r"chrome-extension://[^/]+/pdf\.html"))
    pop.engine.detach()
    return reader


def status(reader, text):
    expect(reader.locator("#status")).to_contain_text(text, timeout=8000)


def upload(reader, data, name="fixture.pdf"):
    reader.locator("#file").set_input_files({"name": name, "mimeType": "application/pdf", "buffer": data})


def page(reader, number):
    reader.locator("#page").fill(str(number))
    reader.locator("#jump button").click()
    expect(reader.locator("#status")).to_contain_text(re.compile(fr"^第 {number} 页"), timeout=8000)


def originals(reader):
    reader.locator("#paper .source").first.wait_for(timeout=5000)
    return reader.locator("#paper .source").all_text_contents()


def wait_count(reader, mock, count):
    deadline = time.monotonic() + 7
    while len(mock.lines) < count and time.monotonic() < deadline:
        reader.wait_for_timeout(20)
    assert len(mock.lines) == count, mock.lines


def meters(worker):
    return worker.evaluate("""async()=>Object.entries(await chrome.storage.session.get(null))
      .filter(([k])=>k.startsWith('ftPdf.')).map(([,run])=>run)""")


def test_local(ctx, worker, mock, source, data, protected):
    reader = open_reader(ctx, source, worker)
    errors = []
    reader.on("pageerror", lambda e: errors.append(str(e)))
    upload(reader, data)
    status(reader, "第 1 页 · 3 个段落")
    assert originals(reader) == ["Field notes", SHARED, FIRST]
    assert reader.locator("#total").inner_text() == "/ 5"
    page(reader, 4)
    status(reader, "没有可提取的文字")
    assert reader.locator("#translate").is_disabled()
    page(reader, 5)
    assert originals(reader) == ["这是中文测试段落。"]
    assert not mock.lines and not meters(worker)
    reader.locator("#source").select_option("zh")
    reader.locator("#translate").click()
    status(reader, "本页翻译完成")
    assert reader.locator(".target").all_text_contents() == ["English translation"]
    assert mock.lines == [["这是中文测试段落。"]]

    upload(reader, protected, "locked.pdf")
    reader.locator("#passwordForm").wait_for()
    reader.locator("#password").fill("wrong")
    reader.get_by_role("button", name="解锁", exact=True).click()
    expect(reader.locator("#passwordLabel")).to_contain_text("密码有误")
    reader.locator("#password").fill("fixture-code")
    reader.get_by_role("button", name="解锁", exact=True).click()
    status(reader, "第 1 页 · 3 个段落")
    assert originals(reader) == ["Field notes", SHARED, FIRST]
    assert reader.locator("#password").input_value() == ""
    assert len(mock.lines) == 1 and not meters(worker)
    upload(reader, b"invalid synthetic input")
    status(reader, "PDF 无法读取")
    upload(reader, b"x" * (16 * 1024 * 1024 + 1), "oversized.pdf")
    status(reader, "16 MiB")
    upload(reader, data)
    status(reader, "第 1 页 · 3 个段落")
    reader.locator("#source").select_option("en")
    reader.locator("#translate").click()
    status(reader, "本页翻译完成")
    assert mock.lines[-1] == ["Field notes", SHARED, FIRST]
    assert reader.locator(".target").all_text_contents() == ["模拟译文 标题", "模拟译文 110", "模拟译文 120"]
    reader.locator("#display").select_option("target")
    assert reader.locator(".source").count() == 0
    reader.locator("#display").select_option("source")
    assert reader.locator(".target").count() == 0
    reader.locator("#display").select_option("dual")
    reader.locator("#next").click()
    status(reader, "第 2 页 · 2 个段落")
    assert originals(reader) == [SHARED, SECOND]
    assert reader.locator(".target").all_text_contents() == ["模拟译文 110"]
    assert len(mock.lines) == 2
    mock.partial = True
    reader.locator("#translate").click()
    status(reader, "部分段落")
    assert mock.lines[-1] == [SECOND]
    reader.locator("#display").select_option("target")
    assert reader.locator(".source").all_text_contents() == [SECOND]
    mock.partial = False
    reader.locator("#translate").click()
    status(reader, "本页翻译完成")
    assert reader.locator(".source").count() == 0
    page(reader, 1)
    assert reader.locator(".target").count() == 3
    assert reader.locator("#translate").is_disabled()
    assert len(mock.lines) == 4 and not errors, errors
    return reader


def test_cancel_and_tabs(ctx, worker, mock, source, reader, data):
    second = open_reader(ctx, source, worker)
    upload(second, data)
    status(second, "第 1 页")
    page(reader, 3)
    mock.hold = True
    reader.locator("#translate").click()
    wait_count(reader, mock, 5)
    assert mock.lines[-1] == [DELAYED]
    second.locator("#translate").click()
    wait_count(reader, mock, 6)
    assert mock.peak == 2
    page(reader, 2)
    assert reader.locator(".target").all_text_contents() == ["模拟译文 110", "模拟译文 210"]
    mock.release()
    status(second, "本页翻译完成")
    page(reader, 3)
    assert reader.locator(".target").count() == 0
    assert originals(reader) == [DELAYED]
    mock.hold = True
    reader.locator("#translate").click()
    wait_count(reader, mock, 7)
    reader.locator("#cancel").click()
    status(reader, "已取消")
    mock.release()
    assert reader.locator(".target").count() == 0
    assert reader.locator(".source").all_text_contents() == [DELAYED]
    runs = meters(worker)
    assert len(runs) == 2 and sorted(r["batches"] for r in runs) == [1, 5], runs
    current = [line for batch in mock.lines[1:] for line in batch]
    chars = sum(len(line.encode("utf-16-le")) // 2 for line in current)
    assert sum(r["sent"] for r in runs) == chars
    assert all(set(r) <= {"tab", "doc", "id", "source", "provider", "until", "sent", "batches"} for r in runs)
    second.close()
    reader.close()
    source.wait_for_timeout(300)
    assert not meters(worker)
    return {"batches": len(mock.lines), "currentGrantBatches": len(mock.lines)-1, "currentGrantChars": chars,
            "allChars": chars + len(mock.lines[0][0]), "peakPdfRequests": mock.peak,
            "cancelled": 2, "noDuplicateOnCacheHit": True}


def test_web(ctx, worker, mock, source):
    reader = open_reader(ctx, source, worker, "#pdfWeb")
    status(reader, "第 1 页 · 3 个段落")
    assert originals(reader) == ["Field notes", SHARED, FIRST]
    assert mock.page_fetches == ["/document.pdf"]
    reader.close()
    for path, message in (("/cross", "无法从当前网页"), ("/multiple", "多个 PDF"), ("/redirect-host", "无法从当前网页")):
        source.goto(HOST+path, wait_until="domcontentloaded")
        reader = open_reader(ctx, source, worker, "#pdfWeb")
        status(reader, message)
        reader.close()
    assert mock.page_fetches == ["/document.pdf", "/jump"]
    native = {}
    for path in ("/document.pdf", "/document"):
        source.goto(HOST+path, wait_until="domcontentloaded")
        shell = source.evaluate("""()=>({type:document.contentType,
            embeds:[...document.querySelectorAll('embed')].map(e=>({src:e.getAttribute('src'),type:e.type}))})""")
        reader = open_reader(ctx, source, worker, "#pdfWeb")
        expect(reader.locator("#status")).to_contain_text(re.compile("第 1 页|无法从当前网页"), timeout=8000)
        result = reader.locator("#status").inner_text()
        if "第 1 页" in result:
            assert originals(reader) == ["Field notes", SHARED, FIRST]
        else:
            upload(reader, mock.pdf)
            status(reader, "第 1 页 · 3 个段落")
        native[path] = {"chromeShell": shell, "readDirect": "第 1 页" in result}
        reader.close()
    with tempfile.TemporaryDirectory(prefix="ft-native-pdf-") as path:
        local = Path(path) / "fixture.pdf"
        local.write_bytes(mock.pdf)
        source.goto(local.as_uri(), wait_until="domcontentloaded")
        reader = open_reader(ctx, source, worker)
        reader.locator("#file").set_input_files(local)
        status(reader, "第 1 页 · 3 个段落")
        assert originals(reader) == ["Field notes", SHARED, FIRST]
        reader.close()
    return {"inline": True, "crossOriginFallback": True, "multipleFallback": True,
            "redirectFallback": True, "native": native, "nativeLocalPicker": True}


def main():
    with fixture() as doc:
        data = doc.tobytes()
        protected = doc.tobytes(encryption=fitz.PDF_ENCRYPT_AES_256, user_pw="fixture-code", owner_pw="fixture-owner")
    with public.session() as (ctx, worker, audit):
        mock = Mock(ctx, data)
        source = ctx.new_page()
        source.goto(HOST+"/", wait_until="domcontentloaded")
        reader = test_local(ctx, worker, mock, source, data, protected)
        metrics = test_cancel_and_tabs(ctx, worker, mock, source, reader, data)
        network = test_web(ctx, worker, mock, source)
        assert len(mock.lines) == metrics["batches"] and not mock.unexpected and not audit.ft
        print(json.dumps({"chrome": ctx.browser.version, "localPages": 5, "password": True,
                          "imageOnly": True, "usage": metrics, "web": network,
                          "gatewayRequests": audit.ft}, ensure_ascii=False), flush=True)


if __name__ == "__main__":
    main()
