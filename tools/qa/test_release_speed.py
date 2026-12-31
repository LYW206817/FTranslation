"""由 test_release.WorkflowTests 运行，复用同一套隔离的 Git、主机和云端替身。"""
from contextlib import redirect_stdout
from io import StringIO
from threading import Barrier, Event, Lock
from unittest.mock import patch

import ft_release_channels as net
import ft_release_local as local
import release
from ft_release_local import SOURCE, UPDATES, Stop, digest
from ft_release_timing import parse_requested_at, read_timings, timing_summary


class ReleaseSpeedChecks:
    def test_flow_requires_a_start_and_stops_for_review_without_writing_online(self):
        args = ["flow", *self.args[1:]]
        with self.assertRaisesRegex(Stop, "requested-at"):
            release.main(args)
        self.assertFalse(self.fake.events)
        release.main([*args, "--requested-at", "2025-01-01T00:00:00+00:00"])
        self.assertTrue((self.work / "review.json").exists())
        self.assertFalse((self.work / "approval.json").exists())
        self.assertFalse(self.fake.published)
        self.assertNotIn("push", self.fake.events)

    def test_plan_suggests_next_patch_without_writing_or_unlocking(self):
        output = StringIO()
        self.configure_synthetic_signer()
        with patch.object(release, "SPKI", self.root / "public.txt"), redirect_stdout(output):
            release.main([])
        self.assertIn("建议补丁版本 2.1.10", output.getvalue())
        self.assertFalse(self.work.exists())
        self.assertFalse(self.fake.events)

    def test_debug_and_payload_start_while_release_build_is_running(self):
        started = Barrier(3, timeout=10)
        built = Event()

        def run(*cmd, **kwargs):
            if cmd[:3] == ("dotnet", "build", local.SOLUTION):
                started.wait()
                built.set()
            if cmd[:2] == ("dotnet", "publish") or cmd[:2] == ("dotnet", "test") and "Debug" in cmd:
                started.wait()
            if cmd[0] == local.ISCC or cmd[:2] == ("dotnet", "test") and "Release" in cmd:
                self.assertTrue(built.is_set())
            return self.fake.process(*cmd, **kwargs)

        with patch.object(local, "run", run):
            self.prepare()
        self.assertTrue(built.is_set())
        self.assertEqual(self.fake.events.count("inno"), 1)

    def test_release_build_failure_cannot_produce_installer_or_release_test(self):
        def failed(*cmd, **kwargs):
            if cmd[:3] == ("dotnet", "build", local.SOLUTION):
                raise Stop("warnings as errors")
            return self.fake.process(*cmd, **kwargs)

        with patch.object(local, "run", failed), self.assertRaisesRegex(Stop, "warnings as errors"):
            self.prepare()
        self.assertNotIn("Release", self.fake.test_runs)
        self.assertNotIn("sign", self.fake.events)
        self.assertNotIn("inno", self.fake.events)

    def test_parallel_gate_rechecks_identity_and_frozen_content_before_push(self):
        args = self.prepare()
        overlap = Barrier(2, timeout=8)
        original = net.frozen

        def frozen(host):
            if "push" not in self.fake.events:
                overlap.wait()
            return original(host)

        with patch.object(net, "check_repo_identity", side_effect=overlap.wait), patch.object(net, "frozen", frozen):
            release.main(args)
        self.assertEqual(self.fake.events.count("push"), 1)

    def test_no_build_only_for_release_after_same_invocation_build(self):
        commands = []

        def capture(*cmd, **kwargs):
            if cmd[0] == "dotnet" and cmd[2] == local.SOLUTION:
                commands.append(cmd)
            return self.fake.process(*cmd, **kwargs)

        with patch.object(local, "run", capture):
            self.prepare()
        self.assertEqual(commands[0][1], "build")
        self.assertCountEqual([(c[1], c[c.index("-c") + 1]) for c in commands],
                              [("build", "Release"), ("test", "Debug"), ("test", "Release")])
        self.assertIn("-warnaserror", commands[0])
        runs = {c[c.index("-c") + 1]: c for c in commands[1:]}
        self.assertNotIn("--no-build", runs["Debug"])
        self.assertIn("--artifacts-path", runs["Debug"])
        self.assertIn("--no-build", runs["Release"])
        self.assertTrue(all("--filter" not in c for c in commands))

    def test_isolated_rehearsal_reuses_only_its_own_release_output(self):
        self.work.mkdir(parents=True)
        commands = []

        def capture(*cmd, **kwargs):
            if cmd[0] == "dotnet":
                commands.append(cmd)
            return self.fake.process(*cmd, **kwargs)

        with patch.object(local, "run", capture):
            local.local_gates(self.work, {}, lambda **reports: None, scratch=self.work)
        self.assertEqual(len(commands), 3)
        for cmd in commands:
            config = cmd[cmd.index("-c") + 1]
            self.assertEqual(cmd[cmd.index("--artifacts-path") + 1], self.work / (config.lower() + "-build"))
            self.assertEqual("--no-build" in cmd, cmd[1] == "test" and config == "Release")

    def test_site_parallelism_can_be_disabled_without_dropping_the_check(self):
        with patch.object(local, "run") as run:
            local.check_local_site(serial=False)
            local.check_local_site(serial=True)
        self.assertEqual(run.call_count, 2)
        self.assertEqual(run.call_args_list[0].args, (*run.call_args_list[1].args, "--parallel"))

    def test_plan_after_interruption_points_to_existing_candidate(self):
        self.fake.failed_test = "Release"
        with self.assertRaises(Stop):
            release.main(self.args)
        output = StringIO()
        before = (self.work / "state.json").read_bytes()
        with patch.object(release, "SPKI", self.root / "public.txt"), redirect_stdout(output):
            release.main([])
        self.assertIn("已有未完成的候选", output.getvalue())
        self.assertNotIn("建议补丁版本", output.getvalue())
        self.assertEqual(before, (self.work / "state.json").read_bytes())

    def test_tracked_local_attachment_blocks_preparation(self):
        git = self.fake.git

        def files(op, *args):
            if op == "ls-files" and ".codex-attachments" in args:
                return b".codex-attachments/local.txt"
            return git(op, *args)

        with patch.object(self.fake, "git", files), self.assertRaisesRegex(Stop, "本机附件"):
            release.main(self.args)
        self.assertFalse(self.work.exists())
        self.assertFalse(self.fake.events)

    def test_changed_input_does_not_leave_a_reusable_test_checkpoint(self):
        git = self.fake.git
        changed = Event()
        together = Barrier(3, action=changed.set, timeout=8)

        def overlap(*cmd, **kwargs):
            result = self.fake.process(*cmd, **kwargs)
            if cmd[:2] in (("dotnet", "publish"), ("dotnet", "test")):
                together.wait()
            return result

        def dirty_after_test(op, *args):
            if op == "status" and changed.is_set():
                return b" M src/changed.cs\0"
            return git(op, *args)

        with patch.object(self.fake, "git", dirty_after_test), patch.object(local, "run", overlap), \
                self.assertRaisesRegex(Stop, "工作区"):
            release.main(self.args)
        self.assertNotIn("test_reports", local.read_json(self.work / "state.json"))
        self.assertFalse((self.work / "app").exists())
        self.assertNotIn("inno", self.fake.events)
        self.assertCountEqual(self.fake.test_runs, ["Debug", "Release"])
        self.prepare()
        self.assertCountEqual(self.fake.test_runs, ["Debug", "Release", "Debug", "Release"])

    def test_tests_and_local_packaging_overlap_without_early_promotion(self):
        together = Barrier(3, timeout=8)
        finished = Event()

        def run(*cmd, **kwargs):
            if cmd[:2] == ("dotnet", "test") or cmd[0] == local.ISCC:
                together.wait()
                if cmd[0] == local.ISCC:
                    result = self.fake.process(*cmd, **kwargs)
                    finished.set()
                    return result
                self.assertTrue(finished.wait(8))
                self.assertNotIn("sign", self.fake.events)
                self.assertFalse(local.DIST.exists())
            if cmd[:2] == ("dotnet", "publish"):
                self.assertIn("--artifacts-path", cmd)
            return self.fake.process(*cmd, **kwargs)

        with patch.object(local, "run", run):
            self.prepare()
        self.assertEqual(self.fake.events.count("inno"), 1)
        self.assertEqual(self.fake.events.count("sign"), 1)

    def test_serial_option_preserves_both_gates_and_single_packaging(self):
        release.main([*self.args, "--serial"])
        self.assertEqual(self.fake.test_runs, ["Debug", "Release"])
        self.assertEqual(self.fake.events.count("inno"), 1)

    def test_serial_failure_never_starts_the_next_stage(self):
        self.fake.failed_test = "Debug"
        with self.assertRaisesRegex(Stop, "未通过"):
            release.main([*self.args, "--serial"])
        self.assertEqual(self.fake.test_runs, ["Debug"])
        self.assertNotIn("inno", self.fake.events)

    def test_pending_package_drift_blocks_promotion_and_signing_on_resume(self):
        with patch.object(local.Candidate, "promote", side_effect=Stop("interrupt")):
            with self.assertRaisesRegex(Stop, "interrupt"):
                self.prepare()
        candidate = local.Candidate(release.current_version())
        self.assertFalse(candidate.setup.exists())
        candidate.pending.write_bytes(b"changed")
        with self.assertRaisesRegex(Stop, "安装包被替换"):
            self.prepare()
        self.assertFalse(candidate.setup.exists())
        self.assertNotIn("sign", self.fake.events)
        self.assertEqual(self.fake.events.count("inno"), 1)

    def test_preflight_failure_prevents_packaging_and_signing(self):
        with patch.object(net, "check_repo_identity", side_effect=Stop("no credentials")):
            with self.assertRaisesRegex(Stop, "no credentials"):
                self.prepare()
        self.assertFalse(self.fake.test_runs)
        self.assertNotIn("sign", self.fake.events)
        self.assertNotIn("inno", self.fake.events)

    def test_notes_only_use_current_highlights_or_filtered_changes(self):
        path = "src/FastTranslation.App/ReleaseNotes.cs"
        old = 'Highlights = [new("上次公告", "说明")]; Changes = [new("更多", "更多")];'
        self.assertEqual(release.draft_notes({path}, [], old), "上次公告。")
        self.assertEqual(release.draft_notes({"installer/Wizard.iss"}, [], old), "本次更新涉及安装与升级。")
        self.assertEqual(release.draft_notes(set(), [
            "docs: 仅说明", "feat: 逐段对照", "fix: private/token", "perf: 优化响应", "feat: 逐段对照"], old),
            "逐段对照。优化响应。")



    def test_uploads_wait_for_all_three_assets_and_cdn(self):
        args = self.prepare()
        together = Barrier(3, timeout=8)

        def run(*cmd, **kwargs):
            if cmd[:3] == ("gh", "release", "upload") or (local.ACCESS in cmd and "Upload" in cmd):
                together.wait()
                self.assertFalse(self.fake.published)
            return self.fake.process(*cmd, **kwargs)

        with patch.object(net, "run", run), patch.object(net, "check_download", side_effect=Stop("CDN failed")):
            with self.assertRaisesRegex(Stop, "CDN failed"):
                release.main(args)
        self.assertFalse(self.fake.published)
        self.assertNotIn("site", self.fake.events)
        release.main(args)
        for repo in net.REPOS:
            self.assertEqual(self.fake.events.count("asset:" + repo), 1)
        self.assertEqual(sum(e.startswith("oss:") and e.endswith(".exe") for e in self.fake.events), 1)

    def test_timing_counts_parallel_work_once_and_records_waits(self):
        rows = [{"started": f"2026-12-29T00:00:{s:02d}+00:00", "seconds": d}
                for s, d in [(4, 10), (0, 8), (5, 1), (20, 1)]]
        self.assertEqual(timing_summary(rows), {"active_seconds": 15, "elapsed_seconds": 21})

    def test_uploads_overlap_but_no_release_precedes_asset_checks(self):
        args = self.prepare()
        both = Barrier(2, timeout=8)

        def upload(*cmd, **kwargs):
            if cmd[:3] == ("gh", "release", "upload"):
                both.wait()
                self.assertFalse(self.fake.published)
                self.assertEqual(set(self.fake.releases), {SOURCE, UPDATES})
            return self.fake.process(*cmd, **kwargs)

        with patch.object(net, "run", upload):
            release.main(args)
        events = self.fake.events
        self.assertLess(max(events.index("asset:" + repo) for repo in net.REPOS),
                        min(events.index("public:" + repo) for repo in net.REPOS))

    def test_peer_attachment_drift_prevents_first_publication(self):
        args = self.prepare()
        stage = net.stage_release
        both = Barrier(2, timeout=8)

        def drift(repo, *params):
            ident = stage(repo, *params)
            both.wait()
            if repo == UPDATES:
                self.fake.releases[repo]["assets"][0]["digest"] = "sha256:" + "0" * 64
            return ident

        with patch.object(net, "stage_release", drift), self.assertRaisesRegex(Stop, "附件"):
            release.main(args)
        self.assertFalse(self.fake.published)
        self.assertNotIn("site", self.fake.events)

    def test_conflicting_draft_stops_both_before_upload(self):
        args = self.prepare()
        candidate = local.Candidate(release.current_version())
        fields = net.release_fields(candidate, self.fake.upstream)
        self.fake.releases[UPDATES] = dict(fields, draft=True, assets=[], id=1, body="unexpected")
        with self.assertRaisesRegex(Stop, "body"):
            release.main(args)
        self.assertNotIn(SOURCE, self.fake.releases)
        self.assertFalse(any(item.startswith("asset:") for item in self.fake.events))

    def test_image_reads_bounded_and_mismatch_prevents_any_writes(self):
        gate = Barrier(4, timeout=8)
        lock = Lock()
        active = high = calls = 0
        images = {f"{i}.png": digest(b"ok") for i in range(12)}

        def fetch(url, **_kwargs):
            nonlocal active, high, calls
            with lock:
                calls += 1
                order = calls
                active += 1
                high = max(active, high)
            try:
                if order <= 4:
                    gate.wait()
                if url.startswith(net.STATIC + "0.png?"):
                    return None, None
                return {}, b"wrong" if url.startswith(net.STATIC + "8.png?") else b"ok"
            finally:
                with lock:
                    active -= 1

        with patch.object(net, "http", fetch), self.assertRaisesRegex(Stop, "CDN 图片不同"):
            net.check_images(images, upload=True)
        self.assertEqual((active, high), (0, 4))
        self.assertFalse(self.fake.oss)

    def test_pages_confirms_repository_even_on_first_hit(self):
        with patch.object(net, "http", return_value=({}, b"new")), \
                patch.object(net.time, "sleep", side_effect=AssertionError("unexpected wait")), \
                self.assertRaisesRegex(Stop, "drift"):
            net.poll_bytes("test", b"old", b"new", 30, lambda: local.require(False, "drift"))

    def test_end_to_end_clock_accepts_only_zoned_past_time_and_survives_retry(self):
        for invalid in ("2026-01-01T08:00:00", "2099-01-01T00:00:00Z"):
            with self.assertRaises(ValueError):
                parse_requested_at(invalid)
        self.fake.failed_test = "Release"
        with self.assertRaises(Stop):
            release.main([*self.args, "--requested-at", "2025-01-01T08:00:00+08:00"])
        self.fake.failed_test = None
        self.prepare()
        rows = read_timings(self.work)
        self.assertEqual(rows[0]["started"], "2025-01-01T00:00:00.000+00:00")
        self.assertEqual([r["step"] for r in rows if r["seconds"] == 0 and r["step"] in
                          ("收到发版指令", "开始本地准备")], ["收到发版指令"])
        self.assertGreater(timing_summary(rows)["elapsed_seconds"], 86400)

    def test_timing_survives_resume_and_never_authorizes_or_changes_verification(self):
        self.fake.failed_test = "Release"
        with self.assertRaises(Stop):
            release.main(self.args)
        self.fake.failed_test = None
        args = self.prepare()
        release.main(args)
        rows = read_timings(self.work)
        self.assertEqual(rows[0]["step"], "开始本地准备")
        self.assertEqual([r["ok"] for r in rows if r["step"] == "Release 全仓测试"], [False, True])
        self.assertEqual([r["ok"] for r in rows if r["step"] == "Debug 全仓测试"], [True])
        self.assertEqual(rows[-1]["step"], "全部渠道终验")
        self.assertEqual(local.read_json(self.work / "result.json")["timings"], rows)
        self.assertIn("发布耗时", (self.work / "result.md").read_text("utf-8"))
        self.assertNotIn("timings", local.read_json(self.work / "state.json"))
        before = (self.work / "timings.jsonl").read_bytes()
        release.main(["verify", "--version", release.current_version()])
        self.assertEqual(before, (self.work / "timings.jsonl").read_bytes())
