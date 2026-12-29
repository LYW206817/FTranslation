"""离线验证 CDN 日志清洗、批次、SLS 分页、失败处理与回环边界，使用合成数据。"""
import json
import os
from pathlib import Path
import runpy
import subprocess
import sys
from types import SimpleNamespace
import unittest
from unittest.mock import patch
from uuid import uuid4


SCRIPT = Path(__file__).resolve().parents[2] / "deploy" / "ft-downloads.py"
FT = runpy.run_path(str(SCRIPT))
VERSION = "1.5.15"
SIZES = {VERSION: 100}
TICKET = str(uuid4())
URL = "/dl/FastTranslation-1.5.15-Setup.exe"
ROW = dict(domain="pkg.ftranslation.cn", method="GET", uri=URL, uri_param="?ftdl=" + TICKET,
           body_bytes_sent="100", return_code="200", client_ip="192.0.2.1", refer_uri="private")
CONFIG = dict(FT_SLS_ENDPOINT="cn-hangzhou.log.aliyuncs.com", FT_SLS_PROJECT="ft-test",
              FT_SLS_LOGSTORE="test", FT_SLS_ACCESS_KEY_ID="dummy", FT_SLS_ACCESS_KEY_SECRET="dummy")


def cli(*args, text=""):
    env = {k: v for k, v in os.environ.items() if not k.upper().startswith(("FT_", "SERVER__"))}
    return subprocess.run([sys.executable, "-I", "-B", str(SCRIPT), *args], capture_output=True,
                          input=text, text=True, timeout=5, env=env)


class DownloadTests(unittest.TestCase):
    def test_whitelist_and_ranges(self):
        for span in ("bytes 80-99/100", "bytes：80~99/100"):
            item = dict(ROW, return_code=206, body_bytes_sent=12, sent_http_content_range=span)
            self.assertEqual(FT["transfer"](item, SIZES),
                             (VERSION, dict(ticket=TICKET, start=80, bytes=12)))
        self.assertEqual(FT["transfer"](dict(ROW, uri=URL + "?ftdl=" + TICKET, uri_param=""), SIZES),
                         (VERSION, dict(ticket=TICKET, start=0, bytes=100)))

    def test_skip_head_bad_bytes_ambiguous_or_missing_range(self):
        rows = [dict(ROW, **extra) for extra in (
            dict(domain="elsewhere.invalid"), dict(method="HEAD"), dict(uri=URL + "/other"),
            dict(uri_param=""), dict(uri_param="ftdl=" + TICKET + "&ftdl=" + TICKET),
            dict(uri_param="ftdl=" + "0" * 36), dict(uri=None), dict(uri="//elsewhere.invalid" + URL),
            dict(body_bytes_sent=None, response_size=100), dict(body_bytes_sent="101"),
            dict(body_bytes_sent="0"), dict(return_code=304), dict(return_code=206),
            dict(return_code=206, sent_http_content_range="bytes 0-99/101"),
            dict(return_code=206, sent_http_content_range="bytes 1-99/100"),
            dict(return_code=206, sent_http_content_range="bytes 0-100/100"),
        )] + [None, {}, [], "private"]
        result = FT["collect"](rows, SIZES, lambda b: self.fail("invalid transfer"))
        self.assertEqual(result, dict(rows=len(rows), valid=0, batches=0, newlyCompleted=0))

    def test_output_and_batch_privacy(self):
        batches = []
        counts = FT["collect"]([ROW] * 201, SIZES, lambda b: batches.append(b) or 1)
        self.assertEqual(counts, dict(rows=201, valid=201, batches=2, newlyCompleted=2))
        self.assertEqual([len(batch["parts"]) for batch in batches], [200, 1])
        for batch in batches:
            self.assertEqual(set(batch), {"parts", "size", "version"})
            self.assertEqual(set(batch["parts"][0]), {"ticket", "start", "bytes"})
            self.assertLess(len(json.dumps(batch)), 32768)
        run = cli("--package", "1.5.15=100", text=json.dumps(ROW) + "\nnot-json\n[]\n")
        self.assertEqual(run.returncode, 0)
        self.assertEqual(json.loads(run.stdout), dict(rows=3, valid=1, newlyCompleted=0, batches=1, applied=False))
        for secret in (TICKET, "192.0.2.1", "private"):
            self.assertNotIn(secret, run.stdout + run.stderr)

    def test_conflicting_sizes_and_implicit_token_for_custom_port_rejected(self):
        result = cli("--package", "1.5.15=100", "--package", "1.5.15=101")
        self.assertNotEqual(result.returncode, 0)
        result = cli("--package", "1.5.15=100", "--port", "56789", "--apply")
        self.assertIn("ValueError", result.stderr)
        self.assertNotIn("Traceback", result.stderr)

    def test_sls_pagination_requires_complete_results_and_known_endpoint(self):
        def logs(offset):
            count = {0: 100, 100: 2}[offset]
            return SimpleNamespace(is_completed=lambda: True,
                                   get_logs=lambda: [SimpleNamespace(contents=ROW)] * count)

        client = SimpleNamespace(get_logs=logs)
        sdk = SimpleNamespace(LogClient=lambda *args, **kwargs: client,
                              GetLogsRequest=lambda *args, **kwargs: kwargs["offset"])
        with patch.dict(sys.modules, {"aliyun": SimpleNamespace(log=sdk), "aliyun.log": sdk}), \
                patch("logging.disable"):
            self.assertEqual(len(list(FT["sls"](5, CONFIG))), 102)
            client.get_logs = lambda offset: SimpleNamespace(is_completed=lambda: False)
            with self.assertRaises(RuntimeError):
                list(FT["sls"](5, CONFIG))
            with self.assertRaises(ValueError):
                list(FT["sls"](5, dict(CONFIG, FT_SLS_ENDPOINT="example.invalid")))


if __name__ == "__main__":
    unittest.main()
