"""Offline collector checks. Uses synthetic counters and HTTP events only."""
import json
import runpy
import tempfile
import unittest
from pathlib import Path


DEPLOY = Path(__file__).resolve().parents[2] / "deploy"
HOST = runpy.run_path(str(DEPLOY / "ft-host-health.py"))
WATCH = runpy.run_path(str(DEPLOY / "ft-web-watch.py"))


class HostHealthTests(unittest.TestCase):
    def test_interval_and_reset(self):
        initial = (51, 100, 40, 2, ("eth0", 50, 60))
        current = (61, 200, 115, 2, ("eth0", 250, 160))
        self.assertEqual(HOST["rates"](initial, current), (25, 20, 10))
        self.assertEqual(HOST["rates"](current, initial), (None, None, None))
        self.assertEqual(HOST["rates"](initial, (61, 200, 140, 2, ("eth1", 250, 160))), (0, None, None))
        history = json.loads(json.dumps({"last": initial}))
        self.assertEqual(HOST["prior_counters"](history, current), history["last"])
        for bad in ({}, {"last": [51]}, {"last": [1, 2, 3, 4, None]}):
            self.assertEqual(HOST["prior_counters"](bad, current), current)

    def test_averaging_gaps_limits(self):
        history = {}
        for minute in [0, 2, 3]:
            sample = dict(unix=minute * 60, cpu=minute, rx=None if minute == 0 else 2,
                          tx=0, memoryTotal=200, memoryAvailable=50)
            history = HOST["roll"](history, [sample])
        self.assertEqual([row["unix"] for row in history["hour"]], [0, 120, 180])
        self.assertNotIn("rx", history["hour"][0])
        self.assertEqual(history["day"][0]["rx"], 2)
        self.assertEqual(history["day"][0]["memory"], 75)
        for minute in range(4, 7 * 24 * 60 + 1):
            sample["unix"] = minute * 60
            history = HOST["roll"](history, [sample])
        for period, (_, limit) in HOST["INTERVALS"].items():
            self.assertEqual(len(history[period]), limit)
        self.assertLess(len(json.dumps(history)), 128 * 1024)

    def test_recent_events_only_and_no_identifiers(self):
        with tempfile.TemporaryDirectory() as tmp:
            path = Path(tmp) / "ft-access.json"
            event = dict(ts=1200, status=403, area="api/admin",
                         request=dict(remote_ip="private-address", uri="private-path"))
            events = [event] * 5 + [dict(event, ts=899), dict(event, status=404)]
            path.write_text("".join(json.dumps(row) + "\n" for row in events))
            snapshots = []
            alert, summary = WATCH["report"](path, 1200, snapshots.append)
            self.assertTrue(alert)
            self.assertEqual(snapshots[0]["adminDenied"], 5)
            self.assertEqual(snapshots[0]["total"], 6)
            self.assertEqual(snapshots[0]["maxRejected"], 1)
            self.assertNotIn("private-", summary + json.dumps(snapshots))
            WATCH["report"](path.with_name("missing.json"), 1200, snapshots.append)
            self.assertIsNone(snapshots[-1])


if __name__ == "__main__":
    unittest.main()
