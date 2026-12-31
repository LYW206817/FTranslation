"""统一展示候选阶段、耗时预算和历史渠道投影。这里只读本机证据，不判断生产是否成功。"""
from __future__ import annotations

from datetime import datetime, timezone
import math

import ft_release_local as local
import ft_release_sync as sync
import ft_release_workspace as workspace
from ft_release_timing import read_timings, timing_summary

BUDGET = 600
RESERVE = 60
HANDOFF = 35  # 人工核定文件、公告和批准摘要的显式预算，不能计为实测。
CHANNELS = ("发布前复核与主仓推送", "三路文件准备与回读", "双仓公开与核对", "官网部署与回读",
            "Pages 切换前检查与写入", "等待 Pages 生效", "复核 Pages 与切换 ECS", "全部渠道终验")
LOCAL_EXTRAS = ("版本准备", "回填安装包大小与摘要", "更新清单签名与验签", "渠道只读审阅与备份")
LIMITS = {"四处版本检查": 6, "Release 零警告构建": 65, "Debug 全仓测试": 190, "Release 全仓测试": 145,
          "生成 Windows 自包含程序": 90, "Inno 打包与摘要": 95, "最终版本检查与官网回归": 40,
          "官网离线 Chrome 回归": 35, "渠道只读审阅与备份": 25,
          **dict(zip(CHANNELS, (20, 110, 20, 5, 12, 65, 13, 15)))}


LIMITS["Inno 诊断打包与摘要"] = LIMITS["Inno 打包与摘要"]
LIMITS["Windows 自包含诊断程序"] = LIMITS["生成 Windows 自包含程序"]
PREFLIGHT = "发布渠道只读预检"


def next_step(work):
    if not (work / "state.json").exists():
        return "未建立候选，先预览 plan 并确认授权"
    state = local.read_json(work / "state.json")
    if (work / "result.json").exists():
        last = workspace.completed(local.project_root())
        if not last or last["version"] != state["version"]:
            return "历史终验报告，回同步只针对最新已终验版本"
        try:
            head = sync.check_main(last)
        except local.Stop as exc:
            return f"已有终验报告，主开发工作区待同步。{exc}。请核对 sync --version {last['version']}"
        return f"已终验，主开发工作区已同步到 {head[:10]}。线上现状可用 verify 复核"
    if (work / "cutover.json").exists():
        return "已记录双源切换，用原批准命令续跑，仅复核并补写报告"
    if (work / "cutover-intent.json").exists():
        return "已进入 ECS 切换，结果待确认。沿用原授权仅复核，若源站已回退请人工核对"
    if (work / "approval.json").exists():
        return "外部步骤中断，先核对实际渠道与授权再恢复同一候选"
    if (work / "review.json").exists():
        return "已备份审阅基线，请核对差异和本次六项授权后再运行 publish"
    if state.get("manifest"):
        return "已签名，尚需只读审阅 review"
    if state.get("sign_started") or state.get("inno_started") and not state.get("staged"):
        return "先核对已启动的签名或打包结果，禁止盲目重试"
    return "本地准备尚未完成，按原输入恢复"


def result_timings(work, result=None):
    """既有版本在终验后可能再次审阅。核对原始计时前缀，成绩截止到当时的终验。"""
    rows = read_timings(work)
    if not (work / "result.json").exists():
        return rows
    record = result if result is not None else local.read_json(work / "result.json")
    original = record.get("timings", [])
    local.require(isinstance(original, list) and original == rows[:len(original)], "终验报告与原始计时不符")
    return original


def status(v):
    work = local.Candidate(v).work
    print("本机记录", v, next_step(work))
    rows = result_timings(work)
    if not rows:
        return
    elapsed = timing_summary(rows)["elapsed_seconds"]
    if not (work / "result.json").is_file():
        first = min(datetime.fromisoformat(r["started"]) for r in rows)
        elapsed = max(elapsed, (datetime.now(timezone.utc) - first).total_seconds())
    print(f"自首个计时点已用 {elapsed:.1f} 秒，600 秒预算余量 {BUDGET - elapsed:.1f} 秒。")
    for row in rows:
        if not row["ok"] or row["seconds"] > LIMITS.get(row["step"], math.inf):
            print("中断" if not row["ok"] else "超出分项预算", row["step"], row["seconds"])


def start(row):
    return datetime.fromisoformat(row["started"]).timestamp()


def end(row):
    return start(row) + row["seconds"]


def blocked_by_probe(rows, duration, serial):
    """按当前调度重放预检。只把推迟最后一项本地任务的部分计入总耗时。"""
    jobs = {r["step"]: r for r in rows if r["ok"]}
    names = ("四处版本检查", "Release 零警告构建", "Debug 全仓测试", "Release 全仓测试",
             "Windows 自包含诊断程序", "Inno 诊断打包与摘要")
    local.require(all(n in jobs for n in names), "演练记录缺少调度阶段，无法估算预检等待")
    check, build, debug, release, payload, inno = (jobs[n] for n in names)
    ready = start(check) + duration
    if serial:
        return max(0, ready - end(check))
    # Release 测试需要构建完成。准备载荷可并行，后续打包要同时等构建、载荷。
    debug_end = end(debug) + max(0, ready - start(debug))
    release_end = end(release) + max(0, ready - start(release))
    payload_end = end(payload) + max(0, ready - start(payload))
    inno_end = end(inno) + max(0, payload_end - max(end(build), end(payload)))
    return max(debug_end, release_end, inno_end) - max(end(debug), end(release), end(inno))


def projection(work, version, seconds, installer_size, *, serial=False):
    """按首次成功的父阶段估算正常路径。人工决定、重试和外部响应速度仍会影响实绩。"""
    local.version(version)
    folder = local.project_root() / "publish" / ("release-" + version)
    result = folder / "result.json"
    local.require(result.resolve() == result and result.is_file(), "无可用的历史终验报告")
    history = local.read_json(result)
    local.require(history.get("version") == version, "历史版本不匹配")
    rows = result_timings(folder, history)
    first = {}
    for row in sorted(rows, key=start):
        if row["ok"] and row["seconds"] > 0:
            first.setdefault(row["step"], row)
    local.require(all(k in first for k in (PREFLIGHT, *LOCAL_EXTRAS, *CHANNELS)), "缺少完整的历史阶段计时")
    # flow 在构建时已完成访问预检。历史 review 内嵌的同一次检查不能再计一次。
    review = first["渠道只读审阅与备份"]
    overlap = sum(r["seconds"] for r in rows if r["step"] == PREFLIGHT and r["ok"]
                  and start(review) <= start(r) and end(r) <= end(review) + 0.002)
    local.require(overlap <= review["seconds"] + 0.002, "审阅与预检计时不一致")
    measured_rows = read_timings(work)
    delay = blocked_by_probe(measured_rows, first[PREFLIGHT]["seconds"], serial)
    overhead = sum(r["seconds"] for r in measured_rows
                   if r["step"] in {"模拟渠道完整流程及重复执行", "临时签名与两份演练清单验签"})
    local.require(0 <= overhead <= seconds and history["package"]["size"] > 0, "演练总计时或历史包大小异常")
    measured = seconds - overhead
    online = sum(first[k]["seconds"] for k in CHANNELS)
    extra = sum(first[k]["seconds"] for k in LOCAL_EXTRAS) - overlap
    # 不因包变小而预支收益。若变大，保守按整段三路文件耗时与大小同比增补。
    growth = max(0, installer_size / history["package"]["size"] - 1) * first["三路文件准备与回读"]["seconds"]
    total = measured + online + extra + HANDOFF + growth + delay
    return dict(history=version, local_seconds=round(measured, 3), online_seconds=round(online, 3),
                other_seconds=round(extra, 3), handoff_seconds=HANDOFF, growth_seconds=round(growth, 3),
                preflight_seconds=first[PREFLIGHT]["seconds"], gate_delay_seconds=round(delay, 3),
                review_overlap_seconds=round(overlap, 3), total_seconds=round(total, 3),
                margin_seconds=round(BUDGET - total, 3), under_budget=total < BUDGET,
                reserve_met=total <= BUDGET - RESERVE)


def forecast_lines(model):
    reserve = "达到" if model["reserve_met"] else "未达到"
    return ["", "## 历史渠道估算", "",
            f"按 {model['history']} 各父阶段首次成功耗时估算，未连接真实渠道，未执行生产签名或部署。",
            f"- 实测本地部分扣除模拟通道和临时签名后为 {model['local_seconds']:.1f} 秒。",
            f"- 历史预检 {model['preflight_seconds']:.1f} 秒，按构建与测试重叠情况增加 {model['gate_delay_seconds']:.1f} 秒。",
            f"- 历史版本准备、摘要回填、签名和一次审阅共 {model['other_seconds']:.1f} 秒，"
            f"已扣内嵌预检 {model['review_overlap_seconds']:.1f} 秒。",
            f"- 八段线上流程 {model['online_seconds']:.1f} 秒。包变大时额外计入 {model['growth_seconds']:.1f} 秒。",
            f"- 文件及公告确认、交接预算 {model['handoff_seconds']} 秒。",
            f"- 正常路径预计 {model['total_seconds']:.1f} 秒，距 600 秒余量 {model['margin_seconds']:.1f} 秒，"
            f"{reserve} {RESERVE} 秒预留目标。",
            "新增官网依赖回读和渠道并行的净影响没有线上实测。未计异常重试、超预算的人工等待或外网波动。"
            "正式成绩以收到发版指令至公网终验为准。"]
