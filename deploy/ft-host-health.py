"""Small Linux host samples for the admin console. No credentials or command lines."""
import json
import os
import shutil
import tempfile
import time
from pathlib import Path


DIRECTORY = Path("/var/lib/fasttranslation-host")
INTERVALS = {"hour": (60, 60), "day": (600, 144), "week": (3600, 168)}
SERVICES = {"fasttranslation.service": "translation", "caddy.service": "proxy", "exam.service": "exam"}


def publish(path, item):
    # 新文件继承目录的 ftserver 组，读者始终只看到上一个或完整的新快照。
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as output:
        try:
            output.write(json.dumps(item, separators=(",", ":"), allow_nan=False).encode())
            output.flush()
            os.fchmod(output.fileno(), 0o640)
            os.replace(output.name, path)
        finally:
            Path(output.name).unlink(missing_ok=True)


def proc_values(path, names):
    fields = {}
    for line in path.read_text().splitlines():
        key, _, value = line.partition(":")
        if key in names:
            fields[key] = int(value.split()[0]) * 1024
    return fields


def services(proc):
    totals = {}
    for folder in proc.glob("[0-9]*"):
        try:
            group = (folder / "cgroup").read_text().strip().rsplit("/", 1)[-1]
            if group in SERVICES:
                key = SERVICES[group]
                rss = proc_values(folder / "status", {"VmRSS"})["VmRSS"]
                totals[key] = totals.get(key, 0) + rss
        except (OSError, KeyError, ValueError, IndexError):
            continue  # 进程可能恰好退出。缺失时不伪造零占用。
    return totals


def interface_bytes(proc):
    routes = (proc / "net/route").read_text().splitlines()[1:]
    defaults = [line.split() for line in routes if len(line.split()) >= 8 and line.split()[1] == "00000000"]
    if not defaults:
        return None
    device = min(defaults, key=lambda row: int(row[6]))[0]
    for line in (proc / "net/dev").read_text().splitlines():
        name, _, values = line.partition(":")
        if name.strip() == device:
            data = values.split()
            return device, int(data[0]), int(data[8])
    return None


def counters(proc):
    # guest 和 guest_nice 已纳入 user 和 nice，不能重复相加。
    rows = (proc / "stat").read_text().splitlines()
    ticks = list(map(int, rows[0].split()[1:9]))
    cores = sum(row.startswith("cpu") and row[3].isdigit() for row in rows)
    try:
        network = interface_bytes(proc)
    except (OSError, ValueError, IndexError):
        network = None
    return time.monotonic(), sum(ticks), ticks[3] + ticks[4], cores, network


def rates(first, last):
    seconds = last[0] - first[0]
    total, idle = last[1] - first[1], last[2] - first[2]
    cpu = rx = tx = None
    if seconds > 0 and total > 0 and 0 <= idle <= total and last[3] == first[3]:
        cpu = round(100 * (total - idle) / total, 2)
    a, b = first[4], last[4]
    if seconds > 0 and a and b and a[0] == b[0] and b[1] >= a[1] and b[2] >= a[2]:
        rx, tx = round((b[1] - a[1]) / seconds), round((b[2] - a[2]) / seconds)
    return cpu, rx, tx


def snapshot(proc, first, last, now):
    mem = proc_values(proc / "meminfo", {"MemTotal", "MemAvailable", "SwapTotal", "SwapFree"})
    capacity, _, free = shutil.disk_usage("/")
    cpu, rx, tx = rates(first, last)
    net = last[4]
    return dict(unix=now, cpu=cpu, cores=last[3], memoryTotal=mem["MemTotal"],
                memoryAvailable=mem["MemAvailable"], swapTotal=mem["SwapTotal"], swapFree=mem["SwapFree"],
                diskTotal=capacity, diskFree=free, rx=rx, tx=tx, received=net[1] if net else None,
                sent=net[2] if net else None, **services(proc))


def average(values):
    valid = [v for v in values if v is not None]
    return round(sum(valid) / len(valid), 2) if valid else None


def roll(history, samples):
    now = samples[-1]["unix"]
    values = {k: average(s[k] for s in samples) for k in ("cpu", "rx", "tx")}
    values["memory"] = average(100 * (1 - s["memoryAvailable"] / s["memoryTotal"]) for s in samples)
    result = {}
    for key, (seconds, size) in INTERVALS.items():
        bucket = now // seconds * seconds
        rows = [p for p in history.get(key, []) if bucket - size * seconds < p["unix"] <= bucket]
        row = rows.pop() if rows and rows[-1]["unix"] == bucket else {"unix": bucket, "counts": {}}
        for field, value in values.items():
            if value is None:
                continue
            count = row["counts"].get(field, 0)
            row[field] = round((row.get(field, 0) * count + value) / (count + 1), 4)
            row["counts"][field] = count + 1
        result[key] = rows[-(size - 1):] + [row]
    return result


def prior_counters(history, current):
    # 跨分钟接续最后一次读数。重启或采集间断后，重新建立基线。
    try:
        saved = history["last"]
        if 0 < current[0] - saved[0] < 18 and len(saved) == 5:
            rates(saved, current)
            return saved
    except (KeyError, TypeError, ValueError, IndexError, OverflowError):
        pass
    return current


def collect(directory, proc=Path("/proc")):
    history = directory / "history.json"
    try:
        prior = json.loads(history.read_bytes()) if history.stat().st_size < 128 * 1024 else {}
    except (OSError, ValueError):
        prior = {}
    samples = []
    start = time.monotonic()
    previous = prior_counters(prior, counters(proc))
    for i in range(6):
        time.sleep(max(0, start + 1 + 10 * i - time.monotonic()))
        current = counters(proc)
        reading = snapshot(proc, previous, current, int(time.time()))
        previous = current
        samples.append(reading)
        publish(directory / "current.json", reading)
    try:
        updated = roll(prior, samples)
    except (ValueError, KeyError, TypeError, AttributeError, ArithmeticError):
        updated = roll({}, samples)
    updated["last"] = previous
    publish(history, updated)


if __name__ == "__main__":
    collect(DIRECTORY)
