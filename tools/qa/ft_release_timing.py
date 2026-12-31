"""只记录发布阶段、起点和耗时。计时不参与候选摘要、续跑决策或验收。"""
from contextlib import contextmanager
from datetime import datetime, timezone
import json
import math
from threading import Lock
from time import perf_counter

_log_lock = Lock()


def utc_now():
    return datetime.now(timezone.utc).isoformat(timespec="milliseconds")


def parse_requested_at(value):
    stamp = datetime.fromisoformat(value)
    if stamp.tzinfo is None or stamp > datetime.now(timezone.utc):
        raise ValueError("指令时间必须带时区且不能晚于现在")
    return stamp.astimezone(timezone.utc).isoformat(timespec="milliseconds")


def _append(work, entry):
    path = work / "timings.jsonl"
    try:
        if path.resolve() != path or (path.exists() and path.stat().st_nlink != 1):
            raise OSError
        with _log_lock, path.open("a", encoding="utf-8") as log:
            log.write(json.dumps(entry, ensure_ascii=False) + "\n")
    except OSError:
        print("本机计时记录未写入，请检查候选目录。", flush=True)


def mark_start(work, requested_at, command_started):
    step = "收到发版指令" if requested_at else "开始本地准备"
    _append(work, dict(started=requested_at or command_started, step=step, seconds=0.0, ok=True))


@contextmanager
def timed(work, step):
    """各任务独立计时，只有追加日志时需要互斥。"""
    started = utc_now()
    start = perf_counter()
    ok = False
    try:
        yield
        ok = True
    finally:
        seconds = round(perf_counter() - start, 3)
        _append(work, dict(started=started, step=step, seconds=seconds, ok=ok))
        print(f"[{'完成' if ok else '中断'}] {step} {seconds:.1f} 秒", flush=True)


def read_timings(work):
    path = work / "timings.jsonl"
    try:
        if not path.is_file() or path.resolve() != path or path.stat().st_size > 1024 * 1024:
            return []
        rows = [json.loads(line) for line in path.read_text("utf-8").splitlines() if line.strip()]
        for row in rows:
            if not (isinstance(row, dict) and set(row) == {"started", "step", "seconds", "ok"}
                    and isinstance(row["step"], str) and row["step"].isprintable()
                    and isinstance(row["started"], str) and isinstance(row["ok"], bool)
                    and isinstance(row["seconds"], (float, int)) and math.isfinite(row["seconds"])
                    and 0 <= row["seconds"] < 10**8
                    and datetime.fromisoformat(row["started"]).tzinfo is not None):
                return []
        return rows
    except (OSError, ValueError, OverflowError, RecursionError, TypeError):
        return []


def timing_summary(rows):
    """取所有时间区间的并集。重叠的构建、测试和上传只计一次，重试仍计入。"""
    if not rows:
        return {}
    intervals = sorted((datetime.fromisoformat(r["started"]).timestamp(), r["seconds"]) for r in rows)
    first = end = intervals[0][0]
    active = 0.0
    for start, duration in intervals:
        active += max(0, start + duration - max(start, end))
        end = max(end, start + duration)
    return {"active_seconds": round(active, 3), "elapsed_seconds": round(end - first, 3)}


def timing_table(rows):
    if not rows:
        return []
    summary = timing_summary(rows)
    origin = rows[0]["step"] if rows[0]["step"] in ("收到发版指令", "开始本地准备") else "首个计时阶段"
    table = ["", "## 发布耗时", "",
             f"从{origin}到终验共 {summary['elapsed_seconds']:.1f} 秒，包含中断与等待。"
             f"各阶段实际执行共 {summary['active_seconds']:.1f} 秒，重叠时间只计一次。",
             "", "| 阶段 | 状态 | 耗时（秒） |", "|---|---|---:|"]
    from ft_release_coordinator import LIMITS
    for row in sorted(rows, key=lambda r: r["started"]):
        state = "完成" if row["ok"] else "中断"
        if row["ok"] and row["seconds"] > LIMITS.get(row["step"], math.inf):
            state += "（超分项预算）"
        table.append(f"| {row['step']} | {state} | {row['seconds']:.1f} |")
    return table
