"""Check recent Caddy traffic as the unprivileged caddy user. Never export client data."""
import argparse
import collections
import gzip
import json
import runpy
import time
from pathlib import Path


def inspect_access(path, now):
    since = now - 300
    misses = collections.Counter()
    counts = collections.Counter()
    # 只读当前与窗口内轮转文件。轮转交界可能同时看到原件和压缩件。
    archives = {}
    for file in path.parent.glob(path.stem + "-*" + path.suffix + "*"):
        if file.name.endswith((".json", ".json.gz")) and file.stat().st_mtime >= since:
            archives[file.name.removesuffix(".gz")] = file
    for file in [path, *archives.values()]:
        opener = gzip.open if file.suffix == ".gz" else open
        with opener(file, "rb") as events:
            for line in events:
                if not line.endswith(b"\n"):
                    continue  # 写入中的最后一行留给下次检查
                try:
                    event = json.loads(line)
                    if not since <= event["ts"] <= now:
                        continue
                    status = int(event["status"])
                    ip = event["request"]["remote_ip"]
                    area = event["area"].lower()
                except (ValueError, KeyError, AttributeError, TypeError):
                    counts["malformed"] += 1
                    continue
                counts["total"] += 1
                if status in (404, 405, 413):
                    misses[ip] += 1
                    counts["rejected"] += 1
                elif status == 429:
                    counts["limited"] += 1
                elif 500 <= status <= 599:
                    counts["server_errors"] += 1
                elif status in (401, 403) and area == "api/admin":
                    counts["admin_denied"] += 1
                elif status in (400, 401, 403) and area in ("auth/login", "auth/register"):
                    counts["auth_denied"] += 1
    counts["max_rejected_per_ip"] = max(misses.values(), default=0)
    return counts


LIMITS = {"malformed": 1, "limited": 10, "admin_denied": 5, "auth_denied": 20,
          "server_errors": 5, "max_rejected_per_ip": 30}


def report(path, now, save=None):
    try:
        counts = inspect_access(path, now)
    except (OSError, EOFError):
        if save:
            save(None)
        return True, "access log unavailable or rotation incomplete"
    alert = any(counts[k] >= value for k, value in LIMITS.items())
    if save:
        save(dict(unix=int(now), alert=alert, total=counts["total"], rejected=counts["rejected"],
                  limited=counts["limited"], adminDenied=counts["admin_denied"],
                  authDenied=counts["auth_denied"], errors=counts["server_errors"],
                  malformed=counts["malformed"], maxRejected=counts["max_rejected_per_ip"]))
    return alert, "window=5m " + " ".join(f"{k}={counts[k]}" for k in ("total", *LIMITS))


def save_summary(item):
    # 使用同一份五分钟统计；不把地址、请求头、路径传给管理服务。
    host = runpy.run_path(str(Path(__file__).with_name("ft-host-health.py")))
    host["publish"](host["DIRECTORY"] / "security.json", item)


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--syslog", action="store_true", help="Only emit local warnings")
    parser.add_argument("--snapshot", action="store_true")
    args = parser.parse_args()
    warning, text = report(Path("/var/log/caddy/ft-access.json"), time.time(), save_summary if args.snapshot else None)
    if args.syslog:
        if warning:
            import syslog
            syslog.openlog("ft-web-watch", facility=syslog.LOG_DAEMON)
            syslog.syslog(syslog.LOG_WARNING, text)
    else:
        print("WARNING" if warning else "OK", text)
    raise SystemExit(1 if warning else 0)
