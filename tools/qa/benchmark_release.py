"""本机计时演练。当前工作区、诊断包、临时签名和隔离渠道，不调用正式 prepare 或任何真实发布通道。"""
from __future__ import annotations

import argparse
import base64
from datetime import datetime, timezone
from pathlib import Path
import sys
import tempfile
from time import perf_counter
import unittest

sys.dont_write_bytecode = True

from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec
import ft_release_local as local
import ft_release_workspace as workspace
from ft_release_site import render, linked_assets
from ft_release_coordinator import projection, forecast_lines
from ft_release_local import ROOT, QA, TOOL, file_sha, json_bytes, require, run, save
from ft_release_timing import read_timings, timed, timing_summary, timing_table


def inputs():
    names = run("git", "ls-files", "--cached", "--others", "--exclude-standard", "-z", "--",
                "src", "server", "tests", "installer", "site", "assets", "tools/qa", *local.FILES, local.SOLUTION)
    files = [ROOT / name for name in names.decode("utf-8").split("\0") if name]
    require(all(p.resolve() == p and p.is_file() for p in files), "演练输入存在缺失文件或重定向")
    return {p.relative_to(ROOT).as_posix(): file_sha(p) for p in files}


def diagnostic_payload(work, scratch, public):
    app = scratch / "app"
    with timed(work, "Windows 自包含诊断程序"):
        run("dotnet", "publish", ROOT / "src/FastTranslation.App/FastTranslation.App.csproj",
            "-c", "Release", "-r", "win-x64", "--self-contained", "true", "-warnaserror",
            "--artifacts-path", scratch / "app-build", "-p:FastTranslationOfficialRelease=false",
            "-p:FastTranslationUpdateManifestPublicKey=" + public,
            "-o", app, timeout=1800, label="演练载荷", show=True)
        inventory = local.inventory(app)
        require(public.encode() in (app / "FastTranslation.dll").read_bytes(), "诊断公钥未写入 DLL")
    return app, inventory


def diagnostic_package(work, scratch, version, public, wait_build):
    app, inventory = diagnostic_payload(work, scratch, public)
    wait_build()
    with timed(work, "构建清单工具"):
        local.build_tool()
    with timed(work, "Inno 诊断打包与摘要"):
        run(local.ISCC, "/Qp", "/DFastTranslationLocalDiagnostic", "/DAppPayloadDirectory=" + str(app),
            "/O" + str(scratch), ROOT / local.FILES[1], timeout=1800, label="Inno 诊断打包", show=True)
        setup = scratch / f"FastTranslation-{version}-Setup-LOCAL-TEST-DO-NOT-DISTRIBUTE.exe"
        require(setup.is_file() and setup.stat().st_size and inventory == local.inventory(app),
                "诊断包缺失或载荷已变化")
        return setup, file_sha(setup)


def verify_diagnostic(scratch, version, key, setup, sha):
    # 只签保留域的测试清单，密钥仅存在于本进程。规范化和封装与正式流程共用 UpdateRelease。
    draft, data, sig = (scratch / x for x in ("draft.json", "payload.bin", "signature.b64"))
    payload = dict(version=version, url="https://rehearsal.invalid/" + setup.name, size=setup.stat().st_size,
                   sha256=sha, notes="本机计时演练，禁止分发")
    save(draft, json_bytes(dict(schema="fasttranslation.update.v2", payload=payload, signature="")))
    run("dotnet", TOOL, "payload", draft, data, label="演练规范化")
    algorithm = ec.ECDSA(hashes.SHA256())
    save(sig, base64.b64encode(key.sign(data.read_bytes(), algorithm)))
    first, second = scratch / "a.json", scratch / "b.json"
    run("dotnet", TOOL, "attach", draft, sig, first, label="封装测试清单")
    save(second, first.read_bytes())
    for manifest in (first, second):
        obj = local.read_json(manifest)
        require(obj["payload"] == payload and file_sha(setup) == sha, "测试清单与实际诊断包不一致")
        run("dotnet", TOOL, "payload", manifest, data, label="测试清单回读")
        key.public_key().verify(base64.b64decode(obj["signature"], validate=True), data.read_bytes(), algorithm)
    require(first.read_bytes() == second.read_bytes(), "两份演练清单不一致")


def website_fixture(version):
    from test_release import OLD
    files, images = local.website()
    html = files["index.html"].decode("utf-8")
    files.update(linked_assets(ROOT / "site", html))
    files["index.html"] = render(html, version, OLD).encode()
    return files, {p: (ROOT / "site" / p).read_bytes() for p in images}


def isolated_delivery(setup, version):
    # 复用隔离回归的文件系统和通道替身。其 setUp 会拦截真实子进程和网络请求。
    from test_release import WorkflowTests, BASE, put
    files, images = website_fixture(version)

    class Rehearsal(WorkflowTests):
        def test_channels(self):
            self.fake.setup = setup.read_bytes()
            self.fake.history[BASE]["site/index.html"] = files["index.html"]
            for name, data in files.items():
                put(self.root / "site" / name, data)
                put(self.fake.site / name, data)
            for name, data in images.items():
                put(self.root / "site" / name, data)
                self.fake.oss[Path(name).name] = data
            self.test_full_flow_and_repeat()

    result = unittest.TestResult()
    Rehearsal("test_channels").run(result)
    if not result.wasSuccessful():
        print((result.failures + result.errors)[0][1][-1500:], file=sys.stderr)
    require(result.testsRun == 1 and result.wasSuccessful() and not result.skipped, "隔离渠道演练失败")


def options(parser):
    parser.add_argument("--serial", action="store_true", help="串行对照")
    parser.add_argument("--history", help="使用指定已发布版本的本机计时另作估算")


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    options(parser)
    parser.add_argument("--isolated-build", action="store_true", help="两个配置都使用全新的临时构建目录")
    rehearse(parser.parse_args())


def preview(version):
    last = workspace.completed(ROOT)
    baseline = max(version, last["version"], key=local.version) if last else version
    major, minor, patch = local.version(baseline)
    target = f"{major}.{minor}.{patch + 1}"
    four = {name: (ROOT / name).read_bytes() for name in local.FILES}
    staged = local.bump(four, version, target)
    local.website()
    if last and (tree := workspace.available_tree(ROOT, last)):
        paths = workspace.selection(ROOT, None)
        entries = workspace.selected_files(ROOT, tree, paths, last["version"])
        print("本机隔离基线", last["version"], "逐文件对比", len(entries), "项，未复制")
    print(f"内存预览 {target}。诊断包使用工作区版本 {version}，不改版本文件。")
    return target, staged


def validate_preview(target, staged, size, sha):
    metadata = local.metadata(staged, target, size, sha)
    page = metadata["site/index.html"].decode("utf-8")
    require(render(page, target, target, size) == page, "内存下载元数据复核失败")
    require(sha.encode() in metadata["README.md"], "安装包摘要回填失败")


def rehearse(args):
    require(local.CONTROL is None, "演练禁止使用共享项目签名环境")
    if args.history:
        local.version(args.history)
    start = perf_counter()
    started = datetime.now(timezone.utc).isoformat(timespec="milliseconds")
    base = ROOT / ".agents/qa"
    require(base.resolve() == base, "本机演练目录不能重定向")
    base.mkdir(parents=True, exist_ok=True)
    work = Path(tempfile.mkdtemp(dir=base, prefix="ft-bench-"))
    print("本机演练目录", work, flush=True)
    with timed(work, "输入快照与官网资源检查"):
        head = local.git("rev-parse", "HEAD")
        before = inputs()
        version = local.current_version()
        key = ec.generate_private_key(ec.SECP256R1())
        public = base64.b64encode(key.public_key().public_bytes(
            serialization.Encoding.DER, serialization.PublicFormat.SubjectPublicKeyInfo)).decode("ascii")
        target, staged = preview(version)
    with tempfile.TemporaryDirectory(dir=work, prefix="scratch-") as folder:
        scratch = Path(folder)
        counts, setup, sha = build(work, scratch, version, public, args)
        size = setup.stat().st_size
        with timed(work, "内存版本回填与复核"):
            validate_preview(target, staged, size, sha)
            run(*local.PS, QA / "check-version.ps1", label="最终版本检查", show=True)
        with timed(work, "官网离线 Chrome 回归"):
            local.check_local_site(args.serial)
        with timed(work, "临时签名与两份演练清单验签"):
            verify_diagnostic(scratch, version, key, setup, sha)
        with timed(work, "模拟渠道完整流程及重复执行"):
            isolated_delivery(setup, version)
    with timed(work, "复核输入未变化"):
        after = inputs()
        changed = sorted(k for k in before.keys() | after.keys() if before.get(k) != after.get(k))
        if changed:
            print(f"演练期间有 {len(changed)} 项输入变化", "、".join(changed[:12]), flush=True)
        require(not changed and head == local.git("rev-parse", "HEAD"), "演练期间源文件或提交变化，结果作废")
    elapsed = round(perf_counter() - start, 3)
    report(work, head, started, version, target, before, size, sha, counts, args, elapsed)
    return work


def build(work, scratch, version, public, args):
    package = None

    def stage(wait_build):
        nonlocal package
        package = diagnostic_package(work, scratch, version, public, wait_build)

    def checkpoint(**reports):
        save(work / "tests.json", json_bytes(reports))

    counts = local.local_gates(work, {}, checkpoint, stage=stage, serial=args.serial,
                               scratch=scratch if args.isolated_build else None)
    reports = local.read_json(work / "tests.json")["test_reports"]
    for cfg in ("Debug", "Release"):
        require(local.verified_counts(work, cfg, reports[cfg]) == counts[cfg], "演练报告复核失败")
    return counts, *package


def report(work, head, started, version, target, before, size, sha, counts, args, elapsed):
    rows = read_timings(work)
    require(rows and all(r["ok"] for r in rows), "本轮缺少有效的阶段计时，无法出具演练报告")
    result = dict(mode="offline-rehearsal", started=started, elapsed_seconds=elapsed, serial=args.serial, head=head,
                  isolated_build=args.isolated_build, version=version, inputs=len(before),
                  input_sha256=local.digest(json_bytes(before)),
                  diagnostic_bytes=size, diagnostic_sha256=sha, counts=counts, timings=rows, summary=timing_summary(rows))
    result["preview_version"] = target
    result["under_budget_local"] = elapsed < 600
    if args.history:
        result["projection"] = projection(work, args.history, elapsed, size, serial=args.serial)
    save(work / "benchmark.json", json_bytes(result))
    lines = ["# Fast Translation 本地发布演练", "", f"工作区版本 {version}，共 {elapsed:.1f} 秒。",
             "两个配置均使用全新临时输出。" if args.isolated_build else "Release 使用日常构建目录，Debug 独立输出。",
             "实跑构建、全仓测试、诊断打包、离线官网和临时密钥验签。Git、正式签名器和外部渠道写入均为模拟。",
             "不包含人工审核或真实上传、缓存刷新、部署和公网验收。"]
    lines += [f"- {cfg} 通过 {sum(items.values())} 项" for cfg, items in counts.items()]
    if args.history:
        lines.extend(forecast_lines(result["projection"]))
        print("估算（非公网实测）", result["projection"], flush=True)
    save(work / "benchmark.md", ("\n".join(lines + timing_table(rows)) + "\n").encode())
    print("演练完成", work / "benchmark.md", elapsed, flush=True)


if __name__ == "__main__":
    main()
