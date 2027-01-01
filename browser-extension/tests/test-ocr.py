"""Chrome OCR checks with generated samples and a simulated text translation service."""

import importlib.util
import io
import json
import os
import re
import statistics
import struct
import threading
import time
from pathlib import Path

import fitz
import psutil
from PIL import Image, ImageDraw, ImageFilter, ImageFont
from playwright.sync_api import expect

base = Path(__file__).resolve().parent
spec = importlib.util.spec_from_file_location("pdf_checks", base / "test-pdf.py")
pdf = importlib.util.module_from_spec(spec)
spec.loader.exec_module(pdf)

FIRST = "Sample 410 starts the garden report."
SECOND = "Sample 420 lists the apple harvest."
MIXED = "Sample 430 is printed in the picture."
NATIVE = "Native text from the PDF layer."
IMAGE = "Sample 440 identifies the north gate."
EXCLUDED = "Sample 450 marks a separate area."
DEGRADED = "Sample 460 crosses a shaded field."
FRAME = "Sample 470 arrives at the platform."
FONT = Path(os.environ.get("WINDIR", r"C:\Windows")) / "Fonts" / "arial.ttf"


def png(image):
    output = io.BytesIO()
    image.save(output, "PNG")
    return output.getvalue()


def scan(*lines, size=(1040, 420)):
    image = Image.new("RGB", size, "white")
    draw = ImageDraw.Draw(image)
    font = ImageFont.truetype(str(FONT), 38)
    for index, text in enumerate(lines):
        draw.text((62, 62 + 82 * index), text, fill="black", font=font)
    return image


def worn_sample(blurred_out=False):
    image = Image.new("RGB", (720, 260), "#a4a4a4")
    draw = ImageDraw.Draw(image)
    font = ImageFont.truetype(str(FONT), 19 if blurred_out else 22)
    draw.text((58, 94), DEGRADED, fill="#696969" if blurred_out else "#727272", font=font)
    image = image.filter(ImageFilter.GaussianBlur(1.25 if blurred_out else 1.15))
    draw = ImageDraw.Draw(image)
    for y in ((101, 105, 109, 113) if blurred_out else (100, 103, 106)):
        draw.line((54, y, 395 if blurred_out else 500, y - (4 if blurred_out else 3)),
                  fill="#a3a3a3", width=1)
    return png(image)


def video_frame():
    # Simulated saved frame, with an unrelated caption outside the chosen subtitle area.
    image = Image.new("RGB", (854, 480), "#374659")
    draw = ImageDraw.Draw(image)
    font = ImageFont.truetype(str(FONT), 28)
    draw.text((42, 44), EXCLUDED, fill="white", font=font)
    draw.rectangle((150, 385, 690, 443), fill="#172028")
    draw.text((177, 396), FRAME, fill="white", font=font)
    return png(image)


def fixture():
    with fitz.open() as doc:
        p = doc.new_page(width=520, height=210)
        p.insert_image(p.rect, stream=png(scan(FIRST, SECOND)))
        p = doc.new_page(width=520, height=365)
        p.insert_text((31, 36), NATIVE, fontsize=16)
        p.insert_image(fitz.Rect(0, 104, 520, 314), stream=png(scan(MIXED)))
        p = doc.new_page(width=520, height=210)
        p.insert_image(p.rect, stream=png(scan()))
        return doc.tobytes()


def image_upload(reader, data, name="fixture.png"):
    reader.bring_to_front()
    mime = "image/jpeg" if name.endswith(".jpg") else "image/png"
    reader.locator("#file").set_input_files({"name":name, "mimeType":mime, "buffer":data})


def edit_distance(first, second):
    row = list(range(len(second) + 1))
    for i, a in enumerate(first, 1):
        current = [i]
        for j, b in enumerate(second, 1):
            current.append(min(row[j] + 1, current[-1] + 1, row[j - 1] + (a != b)))
        row = current
    return row[-1]


def source_lines(reader):
    return reader.locator("#paper .source").all_text_contents()


def sample(reader, name, expected):
    reader.bring_to_front()
    start = time.perf_counter()
    reader.locator("#recognize").click()
    expect(reader.locator("#status")).to_contain_text(
        re.compile("识别到 .*行|未识别到英语"), timeout=21000)
    output = source_lines(reader)
    result = {"sample":name,"elapsedMs":round(1000*(time.perf_counter()-start)),
              "expected":expected,"observed":output,
              "lowConfidenceLines":reader.get_by_role("button",name=re.compile("低置信度")).count(),
              "missedLines":max(0,len(expected)-len(output)),
              "characterErrors":edit_distance("\n".join(expected),"\n".join(output))}
    if name not in ("degraded", "blurred-out"):
        assert output == expected, result
    return result


def select_region(reader, bounds):
    target = reader.locator("#raster")
    target.scroll_into_view_if_needed()
    rect = target.bounding_box()
    x0, y0, x1, y1 = bounds
    reader.mouse.move(rect["x"] + x0 * rect["width"], rect["y"] + y0 * rect["height"])
    reader.mouse.down()
    reader.mouse.move(rect["x"] + x1 * rect["width"], rect["y"] + y1 * rect["height"], steps=4)
    reader.mouse.up()
    expect(reader.locator("#recognize")).to_have_text("识别选区")


def check_box(reader, expected_inside):
    actual = reader.locator("#lineBox").evaluate("""element=>[
      parseFloat(element.style.left),parseFloat(element.style.top),
      parseFloat(element.style.width),parseFloat(element.style.height)]""")
    x,y,w,h = actual
    assert 0 < w < 100 and 0 < h < 100 and x+w <= 100 and y+h <= 100
    assert expected_inside[0] <= y <= expected_inside[1], actual
    return [round(value,2) for value in actual]


class ResourceSample:
    """Aggregate process RSS includes shared pages. CPU is reported in core-seconds."""
    def __init__(self, browser):
        cdp = browser.new_browser_cdp_session()
        rows = cdp.send("SystemInfo.getProcessInfo")["processInfo"]
        cdp.detach()
        self.browser = psutil.Process(next(p["id"] for p in rows if p["type"] == "browser"))
        self.stop = threading.Event()
        self.samples = []
        self.cpu = {}
        self.baseline = self.poll()
        self.thread = threading.Thread(target=self.run,daemon=True)

    def poll(self):
        rss = 0
        for proc in [self.browser,*self.browser.children(recursive=True)]:
            try:
                mem = proc.memory_info()
                cpu = proc.cpu_times()
            except (psutil.AccessDenied, psutil.NoSuchProcess):
                continue
            rss += mem.rss
            total = cpu.user + cpu.system
            first,_ = self.cpu.get(proc.pid,(total,total))
            self.cpu[proc.pid] = first,total
        return rss

    def run(self):
        while not self.stop.is_set():
            self.samples.append(self.poll())
            self.stop.wait(0.04)

    def __enter__(self):
        self.thread.start()
        return self

    def __exit__(self,*_):
        self.stop.set()
        self.thread.join()
        self.samples.append(self.poll())

    def result(self):
        return {"sampleCount":len(self.samples),"baselineAggregateRssBytes":self.baseline,
                "peakAggregateRssBytes":max(self.samples),
                "finalAggregateRssBytes":self.samples[-1],
                "cpuCoreSeconds":round(sum(last-first for first,last in self.cpu.values()),3)}


def main():
    data=fixture()
    with pdf.public.session() as (ctx, worker, audit):
        audit.engine="microsoft"
        mock=pdf.Mock(ctx,data)
        source=ctx.new_page()
        source.goto(pdf.HOST+"/", wait_until="domcontentloaded")
        reader=pdf.open_reader(ctx,source,worker)
        pop=pdf.public.popup(ctx,source,worker)
        with ctx.expect_page() as tab:
            assert pop.press("#imageOcr")
        image=tab.value
        image.wait_for_url(re.compile(r"chrome-extension://[^/]+/pdf\.html\?image=1"))
        pop.engine.detach()

        errors=[]
        ocr_workers=[]
        unexpected=[]
        for page in (reader,image):
            page.on("pageerror",lambda error:errors.append(str(error)))
            page.on("worker",lambda worker:ocr_workers.append(worker) if worker.url.endswith("/ocr-engine.js") else None)
            page.on("console",lambda msg:errors.append(msg.text) if msg.type=="error" and
                    re.search("content security policy|webassembly",msg.text,re.I) else None)
            page.on("request",lambda request:unexpected.append(request.url)
                    if request.url.startswith(("https:","http:")) else None)

        pdf.upload(reader,data)
        pdf.status(reader,"没有可提取的文字")
        assert reader.locator("#translate").is_disabled()
        assert not ocr_workers and not mock.lines

        reader.bring_to_front()
        # 打开后原版已就绪，本机识别仍由用户手动触发。
        expect(reader.locator("#preview")).to_be_visible()
        assert not ocr_workers and not mock.lines
        with ResourceSample(ctx.browser) as resource:
            samples=[sample(reader,"pdf scan", [FIRST,SECOND])]
        assert len(ocr_workers)==1, len(ocr_workers)
        assert not mock.lines and not pdf.meters(worker)
        reader.get_by_role("button",name="定位第 2 行").click()
        second_box=check_box(reader,(30,47))

        reader.locator("#translate").click()
        pdf.status(reader,"本页翻译完成")
        assert mock.lines==[[FIRST,SECOND]]
        assert reader.locator(".target").all_text_contents()==["模拟译文 410","模拟译文 420"]

        pdf.page(reader,2)
        assert source_lines(reader)==[NATIVE]
        expect(reader.locator("#preview")).to_be_visible()
        expect(reader.locator("#preview")).to_be_visible()
        select_region(reader,(.02,.28,.96,.65))
        assert reader.locator("#translate").is_disabled()
        samples.append(sample(reader,"mixed PDF cropped", [MIXED]))
        expect(reader.locator("#translate")).to_have_text("翻译选区")
        reader.get_by_role("button",name="定位第 1 行").click()
        mixed_box=check_box(reader,(32,45))
        reader.locator("#nativeText").click()
        assert source_lines(reader)==[NATIVE]
        expect(reader.locator("#region")).to_be_hidden()
        expect(reader.locator("#translate")).to_have_text("翻译本页")

        pdf.page(reader,3)
        expect(reader.locator("#preview")).to_be_visible()
        samples.append(sample(reader,"blank scan", []))
        assert reader.locator("#translate").is_disabled()

        pdf.page(reader,1)
        expect(reader.locator("#preview")).to_be_visible()
        prior_workers=len(ocr_workers)
        cached=sample(reader,"pdf scan cached",[FIRST,SECOND])
        assert len(ocr_workers)==prior_workers and len(mock.lines)==1
        assert reader.locator("#translate").is_disabled()

        image_upload(image,png(scan(IMAGE,EXCLUDED)))
        pdf.status(image,"图片已打开")
        select_region(image,(.01,.08,.94,.29))
        samples.append(sample(image,"PNG selected region",[IMAGE]))
        assert len(mock.lines)==1
        assert image.locator("#source").is_disabled() and image.locator("#source").input_value()=="en"
        assert image.locator("#source option").count()==1
        image.locator("#target").click()
        search = image.locator(".ft-language-menu:popover-open input")
        search.fill("sw")
        assert "Swahili" in image.locator(".ft-language-menu:popover-open [data-highlight]").inner_text()
        search.press("Enter")
        image.locator("#translate").click()
        pdf.status(image,"识别结果翻译完成")
        assert mock.lines==[[FIRST,SECOND],[IMAGE]]
        assert mock.directions[-1]==("en","sw")
        assert image.locator(".target[lang=sw]").all_text_contents()==["Treni inavuka bonde."]

        jpeg=io.BytesIO()
        scan(IMAGE).save(jpeg,"JPEG",quality=74)
        image_upload(image,jpeg.getvalue(),"fixture.jpg")
        pdf.status(image,"图片已打开")
        samples.append(sample(image,"JPEG", [IMAGE]))
        assert not any(run["sent"]!=len(FIRST)+len(SECOND) for run in pdf.meters(worker))

        image_upload(image,worn_sample())
        pdf.status(image,"图片已打开")
        degraded=sample(image,"degraded",[DEGRADED])
        samples.append(degraded)
        assert degraded["lowConfidenceLines"]==len(degraded["observed"])==1, degraded
        assert image.locator("#translate").is_disabled()

        image_upload(image,worn_sample(blurred_out=True))
        pdf.status(image,"图片已打开")
        missed=sample(image,"blurred-out",[DEGRADED])
        samples.append(missed)
        assert missed["missedLines"]==1 and image.locator("#translate").is_disabled()

        image_upload(image,video_frame())
        pdf.status(image,"图片已打开")
        select_region(image,(.14,.79,.84,.93))
        samples.append(sample(image,"synthetic video frame crop",[FRAME]))
        assert len(mock.lines)==2

        invalid=bytearray(png(scan()))
        struct.pack_into(">II",invalid,16,8000,8000)
        image_upload(image,bytes(invalid))
        pdf.status(image,"像素尺寸超过上限")
        image_upload(image,b"not an image")
        pdf.status(image,"图片无法读取")
        image_upload(image,png(scan(IMAGE)))
        pdf.status(image,"图片已打开")

        # 真实按钮触发的 Worker 被跳页和手动取消终止。
        reader.bring_to_front()
        pdf.page(reader,2)
        expect(reader.locator("#preview")).to_be_visible()
        with reader.expect_worker() as current:
            reader.locator("#recognize").click()
        with current.value.expect_event("close"):
            reader.locator("#next").click()
        pdf.status(reader,"第 3 页")
        assert not source_lines(reader)
        image.bring_to_front()
        with image.expect_worker() as current:
            image.locator("#recognize").click()
        with current.value.expect_event("close"):
            image.locator("#cancelOcr").click()
        pdf.status(image,"已取消本机识别")
        assert not source_lines(image)

        # 以真实 Web Lock 验证另一标签占用时会退让，释放后能继续识别。
        reader.evaluate("""()=>{ navigator.locks.request('ft-local-ocr',()=>new Promise(resolve=>{
          window.releaseOcrTestLock=resolve;
        })); }""")
        reader.wait_for_function("typeof window.releaseOcrTestLock === 'function'")
        image.locator("#recognize").click()
        pdf.status(image,"另一个 FT 标签页正在识别")
        reader.evaluate("window.releaseOcrTestLock()")
        image.wait_for_function("""async()=>!(await navigator.locks.query()).held.some(
          lock=>lock.name==='ft-local-ocr')""")
        recovery=sample(image,"post-cancel retry",[IMAGE])
        assert len(mock.lines)==2 and not unexpected and not mock.unexpected and not errors
        assert audit.ft==0 and audit.violation==0
        sent=sum(len(line) for batch in mock.lines for line in batch)
        assert sum(row["chars"] for row in audit.calls)==sent
        assert len(pdf.meters(worker))==1
        for page in (reader,image):
            page.close()
        source.wait_for_timeout(120)
        assert pdf.meters(worker)==[]
        print(json.dumps({"chrome":ctx.browser.version,"samples":samples,
                          "timingMs":{"median":statistics.median(s["elapsedMs"] for s in samples),
                                      "max":max(s["elapsedMs"] for s in samples)},
                          "cache":cached,"recovery":recovery,"processResources":resource.result(),
                          "boxPercents":[second_box,mixed_box],"cancelledWorkers":2,
                          "steps":{"mixedNativeRestore":True,"globalWorkerLock":True,
                                   "invalidAndOversizeImages":True,"oldResultWrites":0},
                          "translation":{"mockBatches":len(mock.lines),"utf16":sent,
                                         "otherNetwork":len(unexpected),"ftGateway":audit.ft}},
                         ensure_ascii=False),flush=True)


if __name__=="__main__":
    main()
