"""Fast Translation Windows 发布入口。无参数只做离线预览，任何写入都要显式选择阶段。"""
from __future__ import annotations

import argparse
from collections import Counter
import json
import os
from contextlib import contextmanager
from datetime import datetime, timezone
from pathlib import Path
import re
import shutil
import sys

sys.dont_write_bytecode = True

import ft_release_channels as channels
from ft_release_local import (
    ACCESS, ACCESS_HOME, CDN, FILES, ISCC, MANIFESTS, PIN, PS, ROOT, SOURCE, TOOL, UPDATES,
    Candidate, Stop, bump, check_origin, clean_master, current_version, digest, dirty, file_sha,
    git, json_bytes, project_root, public_key, read_json, require, run, save, setup_name, version,
    check_windows_signer, website, windows_signer, windows_changes, write_once, validate_notes, PRIVATE_PATHS,
)
from ft_release_ssh import V2
from ft_release_site import check_live_layout, linked_assets
import ft_release_workspace as workspace
import ft_release_sync as sync
import ft_release_coordinator as coordinator
from ft_release_timing import parse_requested_at, read_timings, timed, timing_summary, timing_table

SCOPES = ("push", "oss", "github", "site", "pages", "ecs")
SPKI = ACCESS_HOME / "approved-spki.public.txt"
GUEST_CHECKS = ("browser_download_policy", "app_download_policy", "clean_install", "cancel_keeps_old",
                "timeout_keeps_old", "in_place_upgrade_and_restart", "installed_payload_and_pin")


def now():
    return datetime.now(timezone.utc).isoformat(timespec="seconds")


def draft_notes(paths, subjects, announcements):
    """只生成供审核的文案，不拿内部文件名、任意 Git 标题或旧版公告直接发布。"""
    candidates = []
    if "src/FastTranslation.App/ReleaseNotes.cs" in paths:
        highlights = announcements.partition("Highlights")[2].partition("Changes")[0]
        candidates = re.findall(r'new\(\s*"([^"\\\n]+)"\s*,', highlights)
    if not candidates:
        for subject in subjects:
            match = re.fullmatch(r"(?:feat|fix|perf|功能|优化|修复)(?:\([^)]*\))?!?[：:]\s*(.+)", subject)
            if match:
                candidates.append(match[1])
    safe = []
    for line in candidates:
        line = line.strip().rstrip("。")
        if not line or len(line) > 120 or not line.isprintable() or re.search(
                r"(?i)https?://|[/\\@]|[a-z0-9_-]{32}|token|授权码|密码|私钥|密钥|secret|password", line):
            continue
        try:
            safe.append(validate_notes(line))
        except Stop:
            continue
    if safe:
        return "。".join(list(dict.fromkeys(safe))[:6]) + "。"
    # 只有文件范围时只描述涉及的功能，不猜测具体效果。
    topics = {"字幕与同传": r"^src/.+/(Speech/|[^/]*Caption)", "安装与升级": r"^installer/|^src/.+/[^/]*(Update|Upgrade)",
              "使用统计": r"^src/.+/[^/]*Distribution", "设置": r"^src/.+/Pages/Settings",
              "划词翻译": r"^src/.+/[^/]*Selection", "官网": r"^site/"}
    found = [label for label, pattern in topics.items() if any(re.search(pattern, path) for path in paths)]
    return "本次更新涉及" + "、".join(found) + "。" if found else ""


def plan_scope(current, head, changes):
    """上次本机验收记录只用于预览。正式发布仍以人工核准的版本、提交和线上基线为准。"""
    if changes:
        areas = Counter(item[3:].split("/", 1)[0] for item in changes if len(item) > 3 and item[2] == " ")
        print("本地变更分布", "、".join(f"{key} {count}" for key, count in areas.most_common()))
    result = project_root() / "publish" / ("release-" + current) / "result.json"
    if not result.is_file() or result.resolve() != result:
        return
    try:
        last = read_json(result)
        base = last["source"]
        require(last["version"] == current and re.fullmatch("[a-f0-9]{40}", base), "无效的本机基线")
        git("merge-base", "--is-ancestor", base, head)
        scope = ("src", "installer", "site", "server")
        history = git("log", "--reverse", "--format=%h", base + ".." + head).splitlines()
        entries = git("log", "--reverse", "--format=%h %s", base + ".." + head, "--", *scope).splitlines()
        paths = set(run("git", "diff", "--name-only", "--no-renames", "-z", base, "--",
                        *scope).decode("utf-8").split("\0")) - {""}
        paths.update(item[3:] for item in changes if item.startswith("?? "))
    except (Stop, KeyError, TypeError):
        print("本机上次验收记录与当前分支不匹配，未推断提交范围。")
        return
    print(f"从 {current} 的本机发布提交 {base[:8]} 起新增 {len(entries)} 笔 Windows 相关提交")
    areas = Counter(p.split("/", 1)[0] for p in paths)
    if areas:
        print("功能变更范围", "、".join(f"{k} {v}" for k, v in sorted(areas.items())))
    notes = ROOT / "src/FastTranslation.App/ReleaseNotes.cs"
    draft = draft_notes(paths, [entry.partition(" ")[2] for entry in entries],
                        notes.read_text("utf-8-sig") if notes.is_file() and notes.resolve() == notes else "")
    print("主仓全部新增提交（推送前须逐笔核对）", " ".join(history) or "无")
    print("待审核的更新说明草稿", draft or "缺少可用的用户可见变更，请核对本次范围。")


def plan(args):
    """不触网、不构建、不写状态、不读取私钥或登录令牌。"""
    branch, head, changes = git("branch", "--show-current"), git("rev-parse", "HEAD"), dirty()
    current = current_version()
    print(f"PLAN ONLY | {branch} {head} | 源码 {current} | 工作区变更 {len(changes)} 项")
    relevant = windows_changes(changes)
    print(f"Windows 发布待核对 {len(relevant)} 项，其他端及独立资料原地保留 {len(changes) - len(relevant)} 项")
    last = workspace.completed(project_root())
    if last:
        try:
            sync.check_main(last)
        except Stop as exc:
            print(f"阻塞 | 主开发工作区待同步 {last['version']}，{exc}。请核对 sync --version {last['version']}")
    baseline = last["version"] if last and version(last["version"]) > version(current) else current
    if baseline != current:
        print("阻塞 | 本机终验基线", baseline, last["source"][:10], "高于当前源码，请先完成上次回同步")
        tree = workspace.available_tree(project_root(), last)
        if tree:
            print("已定位隔离目录", tree.name, "请核对正式提交及主项目历史")
        print("版本分叉期间只按本次已审核的文件起草说明，未使用旧版公告或原型提交。")
    else:
        plan_scope(current, head, relevant)
    major, minor, patch = version(baseline)
    proposed = args.version
    work = project_root() / "publish" / ("release-" + baseline)
    pending = [p for p in (work.parent / ("release-" + baseline),
                           work.parent / f"release-{major}.{minor}.{patch + 1}")
               if (p / "state.json").is_file() and not (p / "result.json").is_file()]
    if not proposed and pending:
        print("已有未完成的候选", pending[0].name, "请核对原记录后续跑。")
    elif not proposed and patch < 65535:
        proposed = f"{major}.{minor}.{patch + 1}"
        print("建议补丁版本", proposed, "（仅预览）")
    if proposed:
        if version(proposed) > version(baseline):
            bump({k: (ROOT / k).read_bytes() for k in FILES}, current, proposed)
            print("内存版本预览通过", CDN + setup_name(proposed))
        else:
            print("初次准备须选择更高版本。若为续跑，请核对原候选记录。")
    plan_dependencies(args, branch, relevant)


def plan_dependencies(args, branch, relevant):
    check_origin()
    files, images = website()
    linked = linked_assets(ROOT / "site", files["index.html"].decode("utf-8"))
    print(f"官网 {len(files)} 个静态文件，{len(linked)} 个只读依赖，{len(images)} 张 CDN 图片，本地引用摘要通过")
    blockers = []
    if branch != "master" or relevant:
        blockers.append("请在 master 核对 Windows 发布输入。无需清理其他端或单独复制工作区")
    if git("ls-files", "--", *PRIVATE_PATHS):
        blockers.append("存在已跟踪的本机附件、临时文件或构建产物，请核对发布范围")
    for exe in ("git", "powershell.exe", "dotnet", "gh", "ssh"):
        if not shutil.which(exe):
            blockers.append("未找到 " + exe)
    for path in (ISCC, ACCESS, ACCESS_HOME / "ossutil.exe", ACCESS_HOME / "oss-publisher.clixml"):
        if not path.is_file():
            blockers.append("缺少本机依赖 " + path.name)
    if args.spki.is_file():
        public_key(args.spki)
        print("已核对公开 SPKI 和仓库批准指纹")
    else:
        blockers.append("请在 prepare 指定已批准的 --spki 公钥")
    try:
        _, signer = windows_signer()
        print(f"自动签名 | Windows 本机程序摘要通过 {signer['sha256'][:12]}，未解锁密钥")
    except Stop as exc:
        blockers.append(str(exc))
    print("本地准备 → 只读审阅 → push、OSS、双仓 Release、官网、Pages v2、ECS v2 → 终验 → 同步主开发工作区")
    for issue in blockers:
        print("阻塞 |", issue)
    print("仅预览。未执行签名器或核验在线凭据，未修改文件、Git 或线上资源。")


@contextmanager
def locked():
    """进程退出由操作系统释放，避免另一个发布进程同时进入本机候选目录。"""
    require(os.name == "nt", "实际发布只支持 Windows")
    import msvcrt
    publish = project_root() / "publish"
    require(not publish.is_symlink() and not publish.is_junction(), "publish 目录不允许外部联接")
    workspace.guard_publish_root()
    publish.mkdir(exist_ok=True)
    with (publish / ".ft-release.lock").open("a+b") as lock:
        lock.seek(0)
        try:
            msvcrt.locking(lock.fileno(), msvcrt.LK_NBLCK, 1)
        except OSError as exc:
            raise Stop("已有其他发布进程，请先核对") from exc
        yield


def guest_template(c):
    return {"version": c.v, "fromVersion": c.state["previous"], "setupSha256": c.state["package"]["sha256"],
            "payloadInventorySha256": c.state["payload"], "spkiSha256": c.state["pin"],
            "checks": {key: False for key in GUEST_CHECKS}, "report": ""}


def guest_receipt(c):
    """常规发布不安装。仅在单独提供安装报告时绑定证据，续跑仍校验已锁定的记录。"""
    path = c.work / "guest.json"
    if not path.exists():
        return None
    evidence = read_json(path)
    expected = guest_template(c)
    require(all(evidence.get(k) == v for k, v in expected.items() if k not in ("checks", "report")),
            "Windows 验收记录与当前版本、安装包、载荷或 SPKI 不匹配")
    require(all(evidence.get("checks", {}).get(k) is True for k in GUEST_CHECKS),
            "Windows 实际验收尚未全部通过，不执行线上写入")
    report = (c.work / evidence["report"]).resolve()
    require(report.is_relative_to((c.work / "guest").resolve()) and report.is_file() and report.stat().st_size,
            "请引用候选目录 guest/ 内的真实验收报告")
    return {"record": digest(json_bytes(evidence)), "report": file_sha(report)}


def bytes_for_review(c, files, images):
    linked = linked_assets(ROOT / "site", files["index.html"].decode("utf-8"))
    return {"version": c.v, "candidate": digest(json_bytes(c.state)),
            "site": {k: digest(v) for k, v in {**files, **linked}.items()},
            "images": images, "entry": file_sha(ACCESS)}


def legacy_summary(baseline):
    data = {name: channels.decode(baseline[name]) for name in ("self", "pages", "repo", "ecs")}
    return {name: {"size": len(blob), "sha256": digest(blob)} for name, blob in data.items()}


def review_id(snapshot):
    return digest(json_bytes(snapshot))


def preflight(c, host):
    """只在已选 --host 的 prepare 中提前核对凭据。正式审阅仍重新读取生产内容。"""
    with timed(c.work, "发布渠道只读预检"):
        before = file_sha(ACCESS)
        values = channels.read_together(
            github=channels.check_repo_identity,
            oss=lambda: run(*PS, ACCESS, label="本机 OSS 与 GitHub 只读检查", timeout=240),
            ecs=lambda: channels.read_ecs(host, [V2]))
        require(values["ecs"][V2] is not None and file_sha(ACCESS) == before, "渠道预检未通过")
        return before


def baseline(c, files, images, host, checked=None):
    """只读线上。保存两份旧入口、两份 v2、两个仓库提交及 ECS 官网文件的本地备份。"""
    if checked is None:
        checked = preflight(c, host)
    require(file_sha(ACCESS) == checked, "渠道预检之后本机 OSS 工具发生变化")
    checks = channels.read_together(ecs=lambda: channels.read_site(host, files, manifest=True),
                                    main=lambda: channels.ref(SOURCE), updates=lambda: channels.ref(UPDATES),
                                    assets=lambda: channels.check_dependencies(files))
    main, updates = checks["main"], checks["updates"]
    git("merge-base", "--is-ancestor", main, c.state["source"])
    def check_repo(repo):
        require(channels.latest(repo)["tag_name"] == "v" + c.state["previous"], f"{repo} 线上版本与基线不一致")
        require(not channels.release_for(repo, "v" + c.v) and not channels.ref(repo, "tags/v" + c.v, missing=True),
                f"{repo} 新版标签或 Release 已占用，不能开始另一批发布")
    checks.update(channels.read_together(
        repos=lambda: channels.parallel(channels.REPOS, check_repo), frozen=lambda: channels.frozen(host),
        prior=lambda: channels.content(V2),
        public=lambda: channels.parallel(MANIFESTS, lambda url: channels.http(url, limit=65536)[1])))
    old, remote, public = checks["frozen"], checks["ecs"], checks["public"]
    sha, prior = checks["prior"]
    require(remote.pop(V2) == prior and all(data == prior for data in public.values()),
            "当前两份 v2 清单与源文件不一致")
    require(json.loads(prior)["payload"]["version"] == c.state["previous"], "旧版签名清单的版本不匹配")
    require(remote["index.html"] and channels.http(channels.SITE)[1] == remote["index.html"], "SSH 目标和公网首页不同")
    require(setup_name(c.state["previous"]).encode() in remote["index.html"], "线上首页版本不符合预期")
    check_live_layout(remote, files, c)
    require(channels.ref(UPDATES) == updates, "审阅期间更新仓已变化")
    require(file_sha(ACCESS) == checked, "渠道预检之后本机 OSS 工具发生变化")
    return {"host": host, "source": main, "updates": updates, "frozen": old, "legacy": legacy_summary(old),
            "before": {k: channels.encode(v) if v is not None else None for k, v in remote.items()},
            "v2": channels.encode(prior), "blob": sha, "plan": bytes_for_review(c, files, images)}


def unpack_site(snapshot):
    return {k: channels.decode(v) if v is not None else None for k, v in snapshot["before"].items()}


def review(c, host, checked=None):
    channels.check_host(host)
    files, images = c.ready()
    target = c.work / "review.json"
    if target.exists():
        snapshot = read_json(target)
        require(snapshot["host"] == host and snapshot["plan"] == bytes_for_review(c, files, images),
                "已审阅候选或目标发生变化，禁止覆盖旧基线")
    else:
        snapshot = baseline(c, files, images, host, checked)
        save(c.work / "before-v2.json", channels.decode(snapshot["v2"]))
        run("dotnet", TOOL, "check-published", c.work / "before-v2.json", c.dll, PIN,
            label="原线上 v2 签名与双源核验", show=True)
        write_once(target, json_bytes(snapshot))
    before = unpack_site(snapshot)
    print("原始审阅基线，仅供本次发布及续跑。主仓、更新仓提交", snapshot["source"], snapshot["updates"])
    for name, data in files.items():
        if before[name] is not None:
            write_once(c.work / "before-site" / name, before[name])
        if data != before[name]:
            print(f"官网变更 {name}  {(channels.hash_or_none(before[name]) or 'new')[:12]} → {digest(data)[:12]}")
    for key in ("ecs", "repo", "self", "pages"):
        write_once(c.work / f"frozen-{key}.json", channels.decode(snapshot["frozen"][key]))
        print("旧清单", key, snapshot["legacy"][key]["size"], "B", snapshot["legacy"][key]["sha256"])
    print(f"包 SHA-256 {c.state['package']['sha256']}\n审阅摘要 {review_id(snapshot)}\n备份目录 {c.work}")
    print("未执行任何对外写入。请核对网站差异、主仓推送范围、公开说明和渠道目标。")


def report(work, result):
    v = result["version"]
    p = result["package"]
    lines = [f"# Fast Translation {v} 发布验收", "", f"终验时间 {result['finished']}（UTC）", "",
             f"- 构建提交 {result['build']}",
             f"- [主仓发布提交](https://github.com/{SOURCE}/commit/{result['source']})",
             f"- [更新仓 v2 提交](https://github.com/{UPDATES}/commit/{result['updates']})",
             f"- [正式安装包]({CDN}{setup_name(v)})，{p['size']:,} 字节，SHA-256 为 {p['sha256']}",
             f"- v2 签名方式 {result['signing']['mode']}，签名程序 SHA-256 为 {result['signing'].get('sha256', '手工签名不适用')}。",
             f"- [官网]({channels.SITE}) 已回读，{result['images']} 个图片摘要通过，下载 HEAD、Range 及整包校验通过。",
             f"- [ECS]({MANIFESTS[0]}) 与 [Pages]({MANIFESTS[1]}) 同一份已验签清单，SHA-256 为 {result['manifest']}",
             (f"- 另附 Windows 安装实测报告，SHA-256 为 {result['guest']['report']}。"
              if result["guest"] else "- 常规发布未附安装实测报告，客户端更新由用户自行体验。")]
    for repo, release_id in result["releases"].items():
        lines.append(f"- [{repo}](https://github.com/{repo}/releases/tag/v{v}) Release {release_id}，标签、latest 和附件通过。")
    for config, tests in result["checks"].items():
        lines.append(f"- {config} 通过 {sum(tests.values())} 项，覆盖 {len(tests)} 个测试程序集。")
    lines.extend(timing_table(result.get("timings", [])))
    lines.extend(["", "## 旧清单逐源比对通过", "", "| 来源 | 字节 | SHA-256 |", "|---|---:|---|"])
    for name, meta in result["legacy"].items():
        lines.append(f"| {name} | {meta['size']} | {meta['sha256']} |")
    save(work / "result.json", json_bytes(result))
    save(work / "result.md", ("\n".join(lines) + "\n").encode())
    print("发布报告", work / "result.md")


class Delivery:
    """不把本地日志当作远端成功证明。每次续跑均从实际线上内容判断。"""

    def __init__(self, candidate, approved=None):
        self.c = candidate
        self.snapshot = read_json(candidate.work / "review.json")
        self.review = review_id(self.snapshot)
        self.approved = approved
        if approved is not None:
            require(approved == self.review, "批准的审阅摘要与备份不一致")
        self.host = channels.check_host(self.snapshot["host"])
        self.files, self.images = candidate.ready()
        require(bytes_for_review(candidate, self.files, self.images) == self.snapshot["plan"],
                "候选内容或本机 OSS 工具与审阅时不同")
        self.before = unpack_site(self.snapshot)
        self.old = channels.decode(self.snapshot["v2"])
        self.new = candidate.signed.read_bytes()
        require(digest(self.new) == candidate.state["manifest"], "审阅后的签名清单已变化")
        self.targets = {SOURCE: candidate.state["final"], UPDATES: self.snapshot["updates"]}

    def journal(self, step, **details):
        entry = {"time": now(), "stage": step, "review": self.review, **details}
        with (self.c.work / "events.jsonl").open("ab") as out:
            out.write(json.dumps(entry, ensure_ascii=False).encode() + b"\n")
            out.flush()
            os.fsync(out.fileno())
        print(step, flush=True)

    def frozen(self):
        require(channels.frozen(self.host) == self.snapshot["frozen"],
                "旧版清单出现漂移，立即停止。不要用 v2 或历史包覆盖旧入口")

    def check_pages(self):
        sha, data = channels.content(V2)
        head = channels.ref(UPDATES)
        if data == self.old:
            require(sha == self.snapshot["blob"] and head == self.snapshot["updates"], "更新仓基线发生变化")
        else:
            require(data == self.new, "更新仓出现未预期的 v2 内容")
            channels.assert_pages_commit(self.snapshot["updates"], head)
        return data, head

    def gate(self):
        # 生产写入仍在同一个线程按序进行，这里只并行收集相互独立的读结果。
        refs = channels.read_together(identity=channels.check_repo_identity, legacy=self.frozen,
                                      main=lambda: channels.ref(SOURCE), pages=self.check_pages)
        require(refs["main"] in (self.snapshot["source"], self.targets[SOURCE]), "主仓 main 有其他提交")
        if refs["main"] != self.targets[SOURCE]:
            sync.preflight(self.targets[SOURCE])
        gh, _ = refs["pages"]
        live = channels.read_together(
            releases=lambda: channels.parallel(channels.REPOS, channels.latest),
            site=lambda: channels.read_site(self.host, self.files, manifest=True),
            public=lambda: channels.parallel(MANIFESTS, lambda url: channels.http(url, limit=65536)[1]),
            assets=lambda: channels.check_dependencies(self.files))
        for repo, item in live["releases"].items():
            require(item["tag_name"] in {"v" + self.c.state["previous"], "v" + self.c.v},
                    f"{repo} 版本已变化，禁止回退或抢占最新版本")
        current = live["site"]
        ecs = current.pop(V2)
        require(ecs == self.old or ecs == gh == self.new, "ECS 清单与发布顺序不符")
        for key, value in current.items():
            require(value in (self.before[key], self.files[key]), f"官网 {key} 出现未审阅改动")
        for endpoint, actual in zip(MANIFESTS, (ecs, gh)):
            require(live["public"][endpoint] in (self.old, actual), f"公网清单状态异常 {endpoint}")

    def change_manifest(self, label, operation):
        self.frozen()
        self.journal(label + " 写入前，旧清单未变")
        try:
            operation()
        finally:
            # 即使写调用返回超时或异常，也可能已经生效。先复核旧路径，再交给下次只读回查。
            self.frozen()
            self.journal(label + " 写入请求后，旧清单未变")

    def recheck_switch(self):
        # 上传和 Pages 等待期间可能有热修。每次切换重新读取，不跨越写入边界复用快照。
        checks = channels.read_together(
            candidate=self.c.ready, main=lambda: channels.ref(SOURCE),
            site=lambda: channels.read_site(self.host, self.files),
            assets=lambda: channels.check_dependencies(self.files),
            releases=lambda: channels.parallel(channels.REPOS,
                                              lambda repo: channels.verify_release(repo, self.targets[repo], self.c)))
        require(bytes_for_review(self.c, *checks["candidate"]) == self.snapshot["plan"], "切换前候选内容发生变化")
        require(checks["main"] == self.targets[SOURCE], "切换前主仓 main 发生变化")
        require(checks["site"] == self.files, "切换前官网文件发生变化")

    def switch(self, receipt):
        def confirm_pages():
            require(self.check_pages()[0] == self.new, "更新仓 v2 切换未确认")

        with timed(self.c.work, "Pages 切换前检查与写入"):
            self.recheck_switch()
            gh, _ = self.check_pages()
            if gh == self.old:
                self.change_manifest("Pages", lambda: channels.write_pages(self.c, self.snapshot["blob"], self.new))
        with timed(self.c.work, "等待 Pages 生效"):
            channels.poll_bytes(MANIFESTS[1], self.old, self.new, 600, confirm_pages)
        with timed(self.c.work, "复核 Pages 与切换 ECS"):
            self.frozen()
            self.recheck_switch()
            require(self.check_pages()[0] == self.new, "等待 Pages 时更新仓发生变更")
            self.journal("Pages 已按公网原始 URL 核对")
            ecs = channels.read_ecs(self.host, [V2])[V2]
            require(ecs in (self.old, self.new), "ECS 当前清单发生变化")
            # 先落盘，再发最后一次写请求。即使成功回复丢失，续跑也不能把运维回退当成未完成部署。
            write_once(self.c.work / "cutover-intent.json", json_bytes(receipt))
            if ecs == self.old:
                self.change_manifest("ECS", lambda: channels.apply_ecs(self.host, "manifest", {V2: self.old}, {V2: self.new}))
            channels.poll_bytes(MANIFESTS[0], self.old, self.new, 60)
            self.frozen()
            self.journal("ECS 已按公网原始 URL 核对")

    def publish(self, scopes):
        require(self.approved == self.review and sorted(scopes) == sorted(SCOPES), "正式发布缺少本轮授权")
        evidence = guest_receipt(self.c)
        write_once(self.c.work / "approval.json", json_bytes({"review": self.review, "guest": evidence}))
        # 已完成的版本可能被运维主动暂停或回退。再次运行只复核，绝不因旧的授权重开下载。
        if (self.c.work / "result.json").exists():
            finished = read_json(self.c.work / "result.json")
            require(finished["review"] == self.review and finished["guest"] == evidence, "已完成记录与当前候选不匹配")
            require(self.verify()["releases"] == finished["releases"], "已终验版本的双仓 Release 身份发生变化")
            if not (self.c.work / "result.md").exists():
                report(self.c.work, finished)
            return
        receipt = self.recovery_receipt(evidence)
        if receipt:
            ids = receipt["releases"]
            self.journal("已发起或完成双源切换，仅重新执行全渠道只读终验")
        else:
            ids = self.deliver(evidence)
            write_once(self.c.work / "cutover.json", json_bytes(self.cutover_receipt(ids, evidence)))
        self.finish(evidence, ids)

    def recovery_receipt(self, evidence):
        found = None
        for name in ("cutover-intent.json", "cutover.json"):
            path = self.c.work / name
            require(path.resolve() == path, "终验恢复记录路径异常")
            if not path.exists():
                continue
            receipt = read_json(path)
            require(isinstance(receipt, dict) and receipt == self.cutover_receipt(receipt.get("releases"), evidence)
                    and (found is None or receipt == found), "终验恢复记录不匹配")
            found = receipt
        return found

    def cutover_receipt(self, ids, evidence):
        require(isinstance(ids, dict) and set(ids) == set(channels.REPOS)
                and all(type(i) is int and i > 0 for i in ids.values()), "双仓发布记录缺失")
        return {"review": self.review, "source": self.targets[SOURCE], "manifest": digest(self.new),
                "guest": evidence, "releases": ids}

    def deliver(self, evidence):
        self.journal("开始或续跑，已核对安装实测报告" if evidence else "开始或续跑，常规发布不执行本机安装")
        with timed(self.c.work, "发布前复核与主仓推送"):
            self.gate()
            clean_master(self.targets[SOURCE])
            channels.push_source(self.c, self.snapshot["source"])
        self.journal("主仓提交已核对", commit=self.targets[SOURCE])
        with timed(self.c.work, "三路文件准备与回读"):
            ids = channels.stage_channels(self.c, self.targets, self.images)
        self.journal("私有 OSS、CDN 与两仓附件校验通过")
        with timed(self.c.work, "双仓公开与核对"):
            files, images = self.c.ready()
            require(bytes_for_review(self.c, files, images) == self.snapshot["plan"], "上传期间候选发生变化")
            channels.read_together(legacy=self.frozen, assets=lambda: channels.check_dependencies(self.files))
            channels.publish_releases(self.c, self.targets, ids)
        self.journal("两仓均已公开并命中 latest", releases=ids)
        with timed(self.c.work, "官网部署与回读"):
            actual = channels.read_together(legacy=self.frozen, assets=lambda: channels.check_dependencies(self.files),
                                            site=lambda: channels.read_site(self.host, self.files))
            if actual["site"] != self.files:
                channels.apply_ecs(self.host, "site", self.before, self.files)
            channels.check_site(self.files)
        self.journal("官网静态站验收通过")
        self.switch(self.cutover_receipt(ids, evidence))
        return ids

    def finish(self, evidence, ids):
        with timed(self.c.work, "全部渠道终验"):
            result = self.verify()
            require(result["releases"] == ids, "核验期间双仓 Release 身份发生变化")
            write_once(self.c.work / "cutover.json", json_bytes(self.cutover_receipt(ids, evidence)))
        timings = read_timings(self.c.work)
        report(self.c.work, {**result, "guest": evidence, "finished": now(),
                             "timings": timings, "timing_summary": timing_summary(timings)})
        self.journal("全部公开入口通过终验")

    def verify(self):
        checked = channels.read_together(legacy=self.frozen, main=lambda: channels.ref(SOURCE),
                                         pages=self.check_pages, site=lambda: channels.read_site(self.host, self.files, manifest=True))
        require(checked["main"] == self.targets[SOURCE], "主仓 main 未命中候选提交")
        current, commit = checked["pages"]
        remote = checked["site"]
        require(current == self.new and remote.pop(V2) == self.new, "线上 v2 文件不符")
        require(remote == self.files, "官网源站文件不符")
        checks = channels.read_together(
            signed=lambda: channels.verify_signed(self.c), download=lambda: channels.check_download(self.c),
            releases=lambda: channels.parallel(channels.REPOS, lambda r: channels.verify_release(r, self.targets[r], self.c)),
            site=lambda: (channels.check_site(self.files), channels.check_images(self.images)))
        ids = checks["releases"]
        self.frozen()
        print("两仓 latest、标签、官网、CDN、v2 双源签名及冻结入口核对通过")
        return {"version": self.c.v, "review": self.review, "source": self.targets[SOURCE],
                "build": self.c.state["build"], "legacy": self.snapshot["legacy"], "images": len(self.images),
                "updates": commit, "releases": ids, "package": self.c.state["package"],
                "manifest": self.c.state["manifest"], "checks": self.c.state["checks"], "signing": self.c.state["signing"]}


def parser():
    cli = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    cli.add_argument("--shared-project", action="store_true", help="从已批准的隔离仓使用主项目锁、发布目录及登记签名器")
    sub = cli.add_subparsers(dest="mode")
    stage = sub.add_parser("workspace", help="预览向已有干净发布目录复制的逐文件差异", allow_abbrev=False)
    stage.add_argument("--tree", help="主项目 .agents/qa 下已有发布目录名")
    stage.add_argument("--selection", type=Path, help="UTF-8 文本，每行一个已核准的相对路径")
    stage.add_argument("--apply", help="显式允许复制同一份已审阅文件清单，传入预览摘要")
    preview = sub.add_parser("plan", help="默认，仅离线预览", allow_abbrev=False)
    preview.add_argument("--version", help="仅在内存中预览四处版本替换")
    preview.add_argument("--spki", type=Path, default=SPKI)
    sub.add_parser("signer-check", help="本机核对签名密钥与批准公钥，无签名、无写入、无网络", allow_abbrev=False)
    summary = sub.add_parser("status", help="离线显示当前阶段、恢复位置和计时预算", allow_abbrev=False)
    summary.add_argument("--version", required=True)
    back = sub.add_parser("sync", help="离线核对主开发工作区，必要时从本机已验收的隔离仓安全快进", allow_abbrev=False)
    back.add_argument("--version", required=True)
    dry = sub.add_parser("rehearse", help="隔离构建、诊断包、临时签名和模拟通道，禁止生产写入", allow_abbrev=False)
    dry.add_argument("--serial", action="store_true", help="串行对照")
    dry.add_argument("--history", help="使用本机指定版本的历史计时单独估算公网耗时")
    local = sub.add_parser("prepare", aliases=["flow"], help="本地版本提交、全仓验收、一次打包、受控签名", allow_abbrev=False)
    local.add_argument("--source", required=True, help="审核过的起始 master 完整提交号，续跑不变")
    local.add_argument("--notes", required=True, type=Path, help="已审阅的 UTF-8 公开说明")
    local.add_argument("--assisted-by", default="", help="AI 协助时填实际工具名")
    local.add_argument("--spki", type=Path, default=SPKI, help="批准公钥文件。绝不传私钥")
    signing = local.add_mutually_exclusive_group()
    signing.add_argument("--signer", type=Path, help="指定其他受控签名 exe，默认使用登记的本机签名器")
    signing.add_argument("--manual-sign", action="store_true", help="明确选择离线手工签名，停在 signing.bin")
    local.add_argument("--signer-sha256", type=str.lower, help="独立核对过的签名程序 SHA-256")
    local.add_argument("--host", help="可选，完成本地准备后执行只读 review")
    local.add_argument("--requested-at", type=parse_requested_at, help="首次准备时可传入收到指令的时间，ISO 8601 格式，含时区")
    local.add_argument("--serial", action="store_true", help="资源紧张时依次执行两轮全仓测试和本地打包")
    local.add_argument("--approve-local", action="store_true", required=True,
                       help="已获本次改版本、限定提交、测试、正式打包及签名授权")
    audit = sub.add_parser("review", help="只读核对生产基线并备份到本机", allow_abbrev=False)
    audit.add_argument("--host", required=True, help="已配置的 ECS SSH 别名或 user@host")
    push = sub.add_parser("publish", help="唯一线上写入入口，执行或恢复完整发布", allow_abbrev=False)
    push.add_argument("--review", required=True, type=str.lower, help="本次审阅摘要，绑定候选和目标")
    push.add_argument("--approve", nargs="+", choices=SCOPES, required=True, help="本次逐项授权的全部范围")
    verify = sub.add_parser("verify", help="独立复核线上结果，不写入", allow_abbrev=False)
    for stage in (local, audit, push, verify):
        stage.add_argument("--version", required=True)
    return cli


def main(argv=None):
    argv = sys.argv[1:] if argv is None else argv
    args = parser().parse_args(argv or ['plan'])
    with workspace.project_scope(args.shared_project):
        execute(args)


def execute(args):
    if args.mode == "status":
        coordinator.status(args.version)
        return
    if args.mode == "rehearse":
        import benchmark_release
        args.isolated_build = True
        benchmark_release.rehearse(args)
        return
    if args.mode == "flow":
        version(args.version)
        require(args.requested_at or (project_root() / "publish" / ("release-" + args.version)
                                      / "state.json").is_file(), "首次 flow 请传 --requested-at（收到发版指令的时间）")
        args.host = args.host or "last-approved"
        args.mode = "prepare"
    if args.mode == "workspace":
        require(not args.shared_project, "从日常工作区执行逐文件预览")
        workspace.workspace(args)
        return
    if args.mode == "plan":
        plan(args)
        return
    if args.mode == "signer-check":
        check_windows_signer()
        return
    version(args.version)
    if args.mode == "publish":
        require(sorted(args.approve) == sorted(SCOPES) and re.fullmatch("[a-f0-9]{64}", args.review),
                "必须获得所有目标的明确授权并提供本次审阅摘要")
    if args.mode == "prepare":
        require(bool(args.signer) == bool(args.signer_sha256), "--signer 和 --signer-sha256 必须一起提供")
        require(re.fullmatch("[a-f0-9]{40}", args.source), "--source 要求完整提交号")
    if getattr(args, "host", None):
        if args.host == "last-approved":
            args.host = workspace.host_from_project(project_root())
        channels.check_host(args.host)
    if args.mode == "verify":
        Delivery(Candidate(args.version)).verify()
        return
    with locked():
        run_candidate(args)


def run_candidate(args):
    if args.mode == "sync":
        sync.sync(args.version)
        return
    c = Candidate(args.version)
    checked = None
    if args.mode == "prepare":
        def probe():
            nonlocal checked
            checked = preflight(c, args.host)

        c.prepare(args, probe if args.host and not (c.work / "review.json").exists() else None)
        write_once(c.work / "guest.template.json", json_bytes(guest_template(c)))
    if args.mode == "review" or (args.mode == "prepare" and args.host):
        require(c.state, "缺少本版准备记录，请先核对候选版本")
        with timed(c.work, "渠道只读审阅与备份"):
            review(c, args.host, checked)
        coordinator.status(c.v)
    elif args.mode == "publish":
        Delivery(c, args.review).publish(args.approve)
        # 首次终验、切换后续跑和已有终验报告的复核都必须回到主工作区核验。
        sync.sync(c.v)


if __name__ == "__main__":
    try:
        main()
    except (Stop, OSError, ValueError, KeyError, TypeError, AttributeError) as error:
        print("已停止 |", error if isinstance(error, Stop) else type(error).__name__ + "。请核对本地文件和通道响应。",
              file=sys.stderr)
        sys.exit(1)
