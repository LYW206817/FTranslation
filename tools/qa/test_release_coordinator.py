"""本地演练入口、计时区间及正常路径估算不影响对外授权。"""
from contextlib import redirect_stdout
from datetime import datetime, timedelta, timezone
from io import StringIO
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import ft_release_coordinator as coordinator
import ft_release_local as local
from ft_release_timing import timing_table
import release


class CoordinatorTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory())).resolve()
        self.enterContext(patch.object(local, "ROOT", self.root))
        self.enterContext(patch.object(local, "run", side_effect=AssertionError("blocked command")))
        self.enterContext(redirect_stdout(StringIO()))
        self.work = self.root / "publish/release-1.0.0"
        self.work.mkdir(parents=True)

    def test_status_only_reads_local_records(self):
        (self.work / "state.json").write_text('{"version":"1.0.0"}')
        (self.work / "cutover.json").write_text("{}")
        before = list(self.work.iterdir())
        with patch.object(release, "locked", side_effect=AssertionError("unexpected lock")):
            output = StringIO()
            with redirect_stdout(output):
                release.main(["status", "--version", "1.0.0"])
        self.assertIn("仅复核", output.getvalue())
        self.assertEqual(list(self.work.iterdir()), before)

    def test_rehearsal_forces_fresh_outputs_and_has_no_publish_args(self):
        with patch("benchmark_release.rehearse") as dry, \
                patch.object(release.Delivery, "publish", side_effect=AssertionError("published")):
            release.main(["rehearse", "--history", "1.0.0"])
        args = dry.call_args.args[0]
        self.assertTrue(args.isolated_build)
        self.assertFalse(hasattr(args, "approve"))
        self.assertEqual(args.history, "1.0.0")

    def test_projection_keeps_first_success_not_nested_times_or_retry(self):
        rows = self.history()
        rows += [self.row("主仓草稿附件", 9, at=72), self.row("全部渠道终验", 50, at=250)]
        rows.insert(0, self.row("全部渠道终验", 100, False))
        self.record(rows)
        run = self.root / "dry"
        run.mkdir()
        self.timings(run, self.stages() + [self.row("模拟渠道完整流程及重复执行", 8),
                                           self.row("临时签名与两份演练清单验签", 1)])
        model = coordinator.projection(run, "1.0.0", 209, 110)
        self.assertEqual(model["online_seconds"], 80)
        self.assertEqual(model["local_seconds"], 200)
        self.assertEqual(model["total_seconds"], 356)
        self.assertTrue(model["under_budget"])
        self.assertFalse(coordinator.projection(run, "1.0.0", 555, 110)["under_budget"])

    def history(self):
        return [self.row("发布渠道只读预检", 4, at=1)] + [
            self.row(k, 10, at=20+i*10) for i, k in enumerate((*coordinator.LOCAL_EXTRAS, *coordinator.CHANNELS))]

    def stages(self):
        return [self.row("四处版本检查", 5), self.row("Release 零警告构建", 45, at=5),
                self.row("Windows 自包含诊断程序", 60, at=5), self.row("Inno 诊断打包与摘要", 80, at=70),
                self.row("Debug 全仓测试", 120, at=5), self.row("Release 全仓测试", 102, at=50)]

    def test_projection_only_counts_uncovered_probe_and_strips_repeated_review_probe(self):
        rows = self.history()
        rows[0].update(seconds=14)
        rows.insert(4, self.row("发布渠道只读预检", 6, at=51))
        self.record(rows)
        run = self.root / "dry"
        run.mkdir()
        self.timings(run, self.stages())
        model = coordinator.projection(run, "1.0.0", 200, 100)
        # 首次预检 14s，版本检查 5s，Inno 早结束 2s，只阻塞 7s。历史审阅剔除内嵌的 6s。
        self.assertEqual(model["gate_delay_seconds"], 7)
        self.assertEqual(model["review_overlap_seconds"], 6)
        self.assertEqual(model["other_seconds"], 34)
        self.assertEqual(model["total_seconds"], 356)
        self.assertEqual(coordinator.projection(run, "1.0.0", 200, 100, serial=True)["gate_delay_seconds"], 9)

    def test_status_and_projection_freeze_at_terminal_log_prefix(self):
        rows = self.history()
        self.record(rows)
        self.timings(self.work, rows + [self.row("渠道只读审阅与备份", 30, at=10000)])
        self.assertEqual(coordinator.result_timings(self.work), rows)
        run = self.root / "dry"
        run.mkdir()
        self.timings(run, self.stages())
        self.assertEqual(coordinator.projection(run, "1.0.0", 200, 100)["total_seconds"], 355)
        rows[1]["seconds"] += 1
        self.timings(self.work, rows)
        with self.assertRaisesRegex(local.Stop, "计时"):
            coordinator.projection(run, "1.0.0", 200, 100)

    def test_diagnostic_stages_use_real_budgets(self):
        lines = timing_table([self.row("Inno 诊断打包与摘要", 96), self.row("Windows 自包含诊断程序", 91)])
        self.assertEqual(sum("超分项预算" in line for line in lines), 2)

    def test_no_fake_estimate_for_incomplete_history(self):
        self.record([self.row("全部渠道终验", 10)])
        with self.assertRaisesRegex(local.Stop, "历史阶段"):
            coordinator.projection(self.root, "1.0.0", 20, 100)
        with self.assertRaises(local.Stop):
            coordinator.projection(self.root, "../work", 20, 100)

    @staticmethod
    def row(name, seconds, ok=True, *, at=0):
        stamp = datetime(2026, 12, 28, 12, tzinfo=timezone.utc) + timedelta(seconds=at)
        return dict(step=name, seconds=seconds, started=stamp.isoformat(), ok=ok)

    def record(self, rows):
        data = dict(version="1.0.0", package={"size": 100}, timings=rows)
        (self.work / "result.json").write_bytes(local.json_bytes(data))
        self.timings(self.work, rows)

    def timings(self, folder, rows):
        import json
        (folder / "timings.jsonl").write_text("\n".join(json.dumps(r) for r in rows), "utf-8")
