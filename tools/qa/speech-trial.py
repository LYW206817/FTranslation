"""本机试验。两个预览进程显式使用同一 FT_SPEECH_TRIAL_ID，网关限 LocalQA 回环。
python tools/qa/speech-trial.py arm Baseline
python tools/qa/speech-trial.py report <上一步输出的编号> [--timeline]
每次开始前单独指定一组，标准组须在桌面选标准翻译。工具自身不录音、不联网、不启动同传。
"""
import argparse
import collections
import json
import os
from pathlib import Path
import tempfile
import uuid

ROOT = Path(tempfile.gettempdir())
PROFILES = ("Baseline", "NoFilter", "LowerVad", "MusicRecovery", "Standard")
AUDIO = ("Capture", "Sent", "Received", "Forwarded")


def arm(profile):
    key = os.environ.get("FT_SPEECH_TRIAL_ID", "")
    if len(key) != 32 or uuid.UUID(key).hex != key.lower():
        raise SystemExit("请先指定本机预览进程的 FT_SPEECH_TRIAL_ID")
    run = uuid.uuid4().hex
    path = ROOT / f"ft-speech-{key.lower()}.arm"
    # 读方只能看到上轮完整指令或本轮完整指令。日志使用每轮独立的文件名。
    staged = path.with_suffix(f".{run}.tmp")
    with staged.open("x", encoding="ascii") as stream:
        stream.write(f"{run} {profile}")
    staged.replace(path)
    print(run)


def read(run, side):
    path = ROOT / f"ft-speech-{run}-{side}.jsonl"
    if not path.is_file():
        return {}, []
    rows, meta = [], {}
    with path.open(encoding="utf-8-sig") as stream:
        for line in stream:
            if not line.endswith("\n"):
                break
            row = json.loads(line)
            if "sample" in row:
                rows.append((row["tick"], row["at"], row["sample"]))
            else:
                meta.update(row)
    return meta, rows


def report(run, timeline):
    headers, events = [], []
    for side in ("Desktop", "Gateway"):
        meta, rows = read(run, side)
        print(side, meta.get("trial", "未启动"), "events", len(rows), "dropped", meta.get("dropped", "未结束"))
        if rows:
            headers.append((meta["trial"], meta["frequency"]))
            events.extend((tick, at, side, sample) for tick, at, sample in rows)
    if not headers:
        return
    if len(set(headers)) != 1:
        raise SystemExit("两端组别或时钟频率不同，无法合并")
    events.sort(key=lambda item: item[0])
    frequency = headers[0][1]
    anchor = next((t for t, _, _, s in events if s["point"] == "Capture" and s["rms"] >= 128), None)
    print("origin", "capture_rms>=128" if anchor is not None else "session_start")
    start = anchor if anchor is not None else events[0][0]
    groups = collections.defaultdict(list)
    for tick, _, side, sample in events:
        point = sample["point"]
        ms = round((tick - start) * 1000 / frequency, 1)
        groups[side, point].append((ms, sample))
        if timeline and point not in AUDIO:
            print(f"{ms:9.1f}", side, point, " ".join(f"{k}={v}" for k, v in sample.items() if k != "point"))
    for (side, point), entries in groups.items():
        times = [ms for ms, _ in entries]
        detail = ""
        if point in AUDIO:
            audible = [ms for ms, s in entries if s["rms"] >= 128]
            gap = max((b - a for a, b in zip(times, times[1:])), default=0)
            detail = f"pcmMs={sum(s['bytes'] for _, s in entries) / 32:g} maxGapMs={gap:.1f} sound={audible[:1]}..{audible[-1:]}"
            if point == "Forwarded":
                for flag in ("music", "filtering", "speaking"):
                    detail += f" {flag}Ms={sum(s['bytes'] for _, s in entries if s.get(flag)) / 32:g}"
        if point in ("Display", "CaptionIn", "CaptionOut", "SourceDone", "TargetDone", "TargetDelta", "SourceDelta", "ResponseDone"):
            for name in ("source", "target"):
                changed = [ms for ms, s in entries if s.get(name) and s.get(name + "Changed", True)]
                detail += f" {name}={changed[:1]}..{changed[-1:]}"
        print(side, point, len(times), times[0], times[-1], detail)


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    verbs = parser.add_subparsers(dest="command", required=True)
    verbs.add_parser("arm").add_argument("profile", choices=PROFILES)
    view = verbs.add_parser("report")
    view.add_argument("run", type=uuid.UUID)
    view.add_argument("--timeline", action="store_true")
    args = parser.parse_args()
    if args.command == "arm":
        arm(args.profile)
    else:
        report(args.run.hex, args.timeline)
