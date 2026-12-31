"""故障恢复测试。请求、Git、签名、上传和远端文件全部使用隔离替身。"""
from contextlib import redirect_stdout
from io import StringIO
import os
import ssl
import unittest
from unittest.mock import MagicMock, patch
from urllib.error import HTTPError, URLError

import ft_release_build as build
import ft_release_local as local
import ft_release_channels as net
import release


class ReadRetryTests(unittest.TestCase):
    def setUp(self):
        opener = self.enterContext(patch("urllib.request.build_opener"))
        self.open = opener.return_value.open
        self.sleep = self.enterContext(patch.object(net.time, "sleep"))
        self.enterContext(redirect_stdout(StringIO()))
        self.url = "https://rehearsal.invalid/image.png"

    def response(self, data):
        result = MagicMock()
        result.__enter__.return_value.status = 200
        result.__enter__.return_value.read.return_value = data
        return result

    def test_only_failing_read_retries(self):
        self.open.side_effect = [URLError(TimeoutError()), HTTPError(self.url, 503, "", {}, None),
                                 self.response(b"good")]
        self.assertEqual(net.http(self.url)[1], b"good")
        self.assertEqual(self.sleep.call_count, 2)
        self.assertEqual([call.args[0].full_url for call in self.open.call_args_list], [self.url] * 3)

    def test_bounded_retry_and_retry_after(self):
        self.open.side_effect = [HTTPError(self.url, 429, "", {"Retry-After": "2"}, None),
                                 TimeoutError(), ConnectionResetError(), self.response(b"too late")]
        with self.assertRaises(local.Stop):
            net.http(self.url)
        self.assertEqual(self.open.call_count, 3)
        self.assertEqual(self.sleep.call_args_list[0].args, (2,))

    def test_certificate_auth_redirect_missing_and_length_do_not_retry(self):
        for error in [URLError(ssl.SSLCertVerificationError()), HTTPError(self.url, 429, "", {"Retry-After":"60"}, None),
                      *(HTTPError(self.url, status, "", {}, None) for status in (301, 401, 403, 404))]:
            self.open.side_effect = error
            with self.subTest(error=type(error)), self.assertRaises(local.Stop):
                net.http(self.url)
        self.assertEqual(net.http(self.url, missing=True), (None, None))
        self.open.side_effect = [self.response(b"excess")]
        with self.assertRaises(local.Stop):
            net.http(self.url, limit=1)
        with self.assertRaises(local.Stop):
            net.http(self.url, method="POST")
        self.sleep.assert_not_called()


class RecoveryChecks:
    def test_failed_asset_ack_resumes_without_duplicate_or_repack(self):
        args = self.prepare()
        self.fake.fail_upload_ack = True
        with self.assertRaisesRegex(local.Stop, "lost upload"):
            release.main(args)
        self.assertFalse(self.fake.published)
        release.main(args)
        for ev in ("inno", "push", "asset:" + net.SOURCE, "asset:" + net.UPDATES):
            self.assertEqual(self.fake.events.count(ev), 1)

    def test_failed_pages_ack_and_pending_cache_do_not_cut_over_ecs(self):
        args = self.prepare()
        self.fake.pause_pages = self.fake.fail_page_ack = True
        with self.assertRaisesRegex(local.Stop, "lost Pages"):
            release.main(args)
        self.assertEqual((self.fake.updates / net.V2).read_bytes(), self.fake.before)
        with patch.object(net.time, "monotonic", side_effect=[0, 601]):
            with self.assertRaisesRegex(local.Stop, "尚未切换"):
                release.main(args)
        self.assertNotIn("manifest", self.fake.events)
        self.fake.pages = self.fake.repo_v2
        release.main(args)
        self.assertEqual(self.fake.events.count("pages"), 1)
        self.assertEqual(self.fake.events.count("manifest"), 1)

    def test_frozen_endpoint_change_aborts_after_pages(self):
        args = self.prepare()
        self.fake.drift = True
        with self.assertRaisesRegex(local.Stop, "旧版清单"):
            release.main(args)
        self.assertNotIn("manifest", self.fake.events)
        self.assertFalse((self.work / "result.json").exists())

    def fail_final_read(self):
        args = self.prepare()
        images = net.check_images

        def fault(files, upload=False):
            if not upload:
                raise local.Stop("temporary image timeout")
            return images(files, upload)

        with patch.object(net, "check_images", fault), self.assertRaisesRegex(local.Stop, "timeout"):
            release.main(args)
        self.assertTrue((self.work / "cutover.json").exists())
        self.assertFalse((self.work / "result.json").exists())
        return args

    def test_cutover_resume_only_verifies_and_writes_report(self):
        args = self.fail_final_read()
        events = list(self.fake.events)
        with patch.object(release.Delivery, "gate", side_effect=AssertionError("re-entered gate")), \
                patch.object(net, "stage_channels", side_effect=AssertionError("re-entered upload")):
            release.main(args)
        self.assertEqual(events, self.fake.events)
        self.assertTrue((self.work / "result.md").exists())

    def test_cutover_resume_cannot_undo_manual_rollback(self):
        args = self.fail_final_read()
        events = list(self.fake.events)
        (self.fake.updates / net.V2).write_bytes(self.fake.before)
        with self.assertRaisesRegex(local.Stop, "线上 v2"):
            release.main(args)
        self.assertEqual(events, self.fake.events)
        self.assertFalse((self.work / "result.json").exists())

    def test_cutover_resume_rejects_release_identity_drift(self):
        args = self.fail_final_read()
        self.fake.published[net.SOURCE]["id"] = 400
        with self.assertRaisesRegex(local.Stop, "身份发生变化"):
            release.main(args)
        self.assertFalse((self.work / "result.json").exists())

    def test_cutover_resume_requires_same_review(self):
        args = self.fail_final_read()
        record = self.work / "cutover.json"
        record.write_bytes(local.json_bytes({**local.read_json(record), "review": "c" * 64}))
        with self.assertRaisesRegex(local.Stop, "恢复记录"):
            release.main(args)
        self.assertFalse((self.work / "result.json").exists())

    def lose_ecs_reply(self):
        args = self.prepare()
        apply = net.apply_ecs

        def lost(host, op, before, after):
            apply(host, op, before, after)
            if op == "manifest":
                raise local.Stop("lost ECS response")

        with patch.object(net, "apply_ecs", lost), self.assertRaisesRegex(local.Stop, "lost ECS"):
            release.main(args)
        self.assertEqual(self.fake.events.count("manifest"), 1)
        self.assertFalse((self.work / "result.json").exists())
        return args

    def test_lost_ecs_reply_cannot_undo_manual_rollback(self):
        args = self.lose_ecs_reply()
        events = list(self.fake.events)
        (self.fake.updates / net.V2).write_bytes(self.fake.before)
        with self.assertRaisesRegex(local.Stop, "线上 v2"):
            release.main(args)
        self.assertEqual(events, self.fake.events)
        self.assertFalse((self.work / "result.json").exists())

    def test_lost_ecs_reply_recovers_only_by_reading(self):
        args = self.lose_ecs_reply()
        events = list(self.fake.events)
        with patch.object(release.Delivery, "deliver", side_effect=AssertionError("unexpected write path")):
            release.main(args)
        self.assertTrue((self.work / "result.json").exists())
        self.assertEqual(events, self.fake.events)

    def test_intent_must_be_durable_before_ecs_write(self):
        write_once = release.write_once

        def disk_full(path, data):
            if path.name == "cutover-intent.json":
                raise OSError("disk full")
            write_once(path, data)

        args = self.prepare()
        with patch.object(release, "write_once", disk_full), self.assertRaisesRegex(OSError, "disk full"):
            release.main(args)
        self.assertIn("pages", self.fake.events)
        self.assertNotIn("manifest", self.fake.events)

    def modern_site(self):
        from test_release import BASE, OLD
        filename = local.setup_name(OLD)
        link = f'<a class="download-option" href="{local.CDN}{filename}"'
        html = self.fake.history[BASE]["site/index.html"].decode("utf-8")
        html = html.replace(f'<a href="{local.CDN}{filename}"', f'{link}></a>{link}></a>{link} title="{filename}"')
        html = html.replace(f'{filename}</span>', f'{filename}</span>v{OLD} · ')
        html += '<p id="installer-info"></p>'
        script = "assets/centered/site.js"
        for name in ("assets/site.css", script):
            data = name.encode()
            for folder in (self.root / "site", self.fake.site):
                (folder / name).parent.mkdir(exist_ok=True, parents=True)
                (folder / name).write_bytes(data)
            url = f"{name}?v={local.digest(data)[:12]}"
            html += (f'<link rel="stylesheet" href="{url}">' if name.endswith("css")
                     else f'<script src="{url}"></script>')
        self.fake.history[BASE]["site/index.html"] = html.encode()
        for folder in (self.root / "site", self.fake.site):
            (folder / "index.html").write_bytes(html.encode())
        return self.fake.site / script

    def test_new_assets_are_read_only_on_source_and_not_hidden_by_http_cache(self):
        script = self.modern_site()
        files, _ = local.website()
        self.assertEqual(net.read_site("test-ecs", files), files)
        with self.assertRaises(ValueError):
            self.fake.ssh("test-ecs", "site", {"assets/centered/site.js": {}})
        script.write_bytes(b"operator change")
        with self.assertRaisesRegex(local.Stop, "官网源站依赖"):
            net.read_site("test-ecs", files)

    def test_public_script_drift_before_pages_stops_cutover(self):
        self.modern_site()
        args = self.prepare()
        checked = net.check_site
        drift = False

        def after_homepage(files):
            nonlocal drift
            checked(files)
            drift = True

        def cached(url, **kwargs):
            if drift and "assets/centered/site.js" in url:
                return {}, b"unapproved change"
            return self.fake.http(url, **kwargs)

        with patch.object(net, "check_site", after_homepage), patch.object(net, "http", cached), \
                self.assertRaisesRegex(local.Stop, "官网"):
            release.main(args)
        self.assertIn("site", self.fake.events)
        self.assertNotIn("pages", self.fake.events)
        self.assertNotIn("manifest", self.fake.events)

    def test_script_hotfix_during_upload_prevents_homepage_write(self):
        script = self.modern_site()
        args = self.prepare()
        stage = net.stage_channels

        def drift(*params):
            ids = stage(*params)
            script.write_bytes(b"operator change")
            return ids

        with patch.object(net, "stage_channels", drift), self.assertRaisesRegex(local.Stop, "官网"):
            release.main(args)
        self.assertNotIn("site", self.fake.events)
        self.assertNotIn("pages", self.fake.events)

    def test_script_hotfix_during_pages_wait_prevents_ecs_write(self):
        script = self.modern_site()
        args = self.prepare()
        poll = net.poll_bytes

        def drift(*params):
            poll(*params)
            if params[0] == release.MANIFESTS[1]:
                script.write_bytes(b"operator change")

        with patch.object(net, "poll_bytes", drift), self.assertRaisesRegex(local.Stop, "官网"):
            release.main(args)
        self.assertIn("pages", self.fake.events)
        self.assertNotIn("manifest", self.fake.events)
        self.assertEqual(script.read_bytes(), b"operator change")

    def failed_preflight(self):
        def process(*cmd, **kwargs):
            if cmd[:2] == ("dotnet", "--info"):
                return b"SDK test"
            if cmd[:3] == ("dotnet", "build", local.SOLUTION):
                exe = self.work / "release-build/bin/Release/FastTranslation.dll"
                exe.parent.mkdir(parents=True, exist_ok=True)
                exe.write_bytes(b"release")
                (self.work / "release-build/obj").mkdir(exist_ok=True)
            return self.fake.process(*cmd, **kwargs)

        self.enterContext(patch.object(local, "run", process))
        with patch.object(net, "check_repo_identity", side_effect=local.Stop("offline")), \
                self.assertRaisesRegex(local.Stop, "offline"):
            release.main(self.args)
        self.assertFalse(self.fake.test_runs)
        self.assertNotIn("inno", self.fake.events)
        return local.read_json(self.work / "state.json")["build_proof"]

    def test_preflight_resume_uses_only_verified_build(self):
        proof = self.failed_preflight()
        self.assertTrue(build.reusable(self.work, self.fake.head, proof))
        self.prepare()
        self.assertCountEqual(self.fake.test_runs, ["Debug", "Release"])
        with (self.work / "timings.jsonl").open(encoding="utf-8") as log:
            self.assertIn("复核已有构建", log.read())

    def test_changed_build_properties_invalidate_previous_proof(self):
        proof = self.failed_preflight()
        for name in ("DefineConstants", "NoWarn", "CustomBuildAttribute"):
            with self.subTest(property=name), patch.dict(os.environ, {name: "TEST_ONLY"}):
                self.assertFalse(build.reusable(self.work, self.fake.head, proof))

    def test_output_drift_forces_new_build(self):
        proof = self.failed_preflight()
        (self.work / "release-build/bin/Release/FastTranslation.dll").write_bytes(b"tampered")
        self.assertFalse(build.reusable(self.work, self.fake.head, proof))
        self.prepare()
        self.assertEqual((self.work / "release-build/bin/Release/FastTranslation.dll").read_bytes(), b"release")
