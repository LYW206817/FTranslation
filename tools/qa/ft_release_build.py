"""隔离三个构建目录，按真实依赖调度。只在渠道预检中断时额外保存构建证明。"""
from concurrent.futures import ThreadPoolExecutor, as_completed
from pathlib import Path
import shutil
import tempfile

import ft_release_local as local
from ft_release_timing import timed


def fingerprint(work, head):
    local.clean_master(head)
    dotnet = shutil.which("dotnet")
    directory = work / "release-build"
    if not dotnet or not (directory / "bin").is_dir() or not (directory / "obj").is_dir():
        return None
    # --no-build 仍要读取 obj 中的还原结果。任何额外或缺失的文件都使证明失效。
    files = {}
    for path in directory.rglob("*"):
        local.require(path.resolve() == path, "Release 构建输出目录被重定向")
        if path.is_file():
            files[path.relative_to(directory).as_posix()] = local.file_sha(path)
    if not any(k.startswith("bin/") and k.endswith("/FastTranslation.dll") for k in files):
        return None
    names = local.run("git", "ls-files", "-z", "--", local.SOLUTION, "src", "tests", "server", "assets",
                      "*.props", "*.targets", "*.csproj", "*.editorconfig", "global.json", "NuGet.Config",
                      "packages.lock.json").decode("utf-8")
    sources = {name: local.file_sha(local.ROOT / name) for name in names.split("\0") if name}
    # MSBuild 还会把 DefineConstants 等普通变量视为项目属性。全量环境只参与摘要，不落盘。
    env = local.digest(local.json_bytes(local.environment()))
    identity = dict(commit=head, config="Release", warnings_as_errors=True, files=files, inputs=sources,
                    sdk=local.digest(local.run("dotnet", "--info")), host=local.file_sha(Path(dotnet)), env=env)
    local.clean_master(head)
    return local.digest(local.json_bytes(identity))


def interrupted(work, head, checkpoint):
    try:
        proof = fingerprint(work, head)
        if proof is not None:
            checkpoint(build_proof=proof)
    except (OSError, local.Stop):
        print("无法确认 Release 输出完整性，续跑将重新构建。", flush=True)


def reusable(work, head, proof):
    if not proof:
        return False
    try:
        return proof == fingerprint(work, head)
    except (OSError, local.Stop):
        return False


def cancel_pending_package(jobs):
    # 让在途测试正常退出并独立核对报告，只取消尚未启动的打包。
    for task, config in jobs.items():
        if not config:
            task.cancel()


class Gates:
    configs = ("Debug", "Release")

    def __init__(self, work, previous, checkpoint, scratch, head, proof):
        self.work, self.checkpoint = work, checkpoint
        self.previous = dict(previous)
        self.counts = {cfg: local.verified_counts(work, cfg, previous[cfg]) for cfg in self.configs if cfg in previous}
        self.release = ("--artifacts-path", scratch / "release-build") if scratch else ()
        self.debug = ("--artifacts-path", (scratch or work) / "debug-build")
        self.head, self.proof = head, proof

    def test(self, config):
        flags = ("--no-build", *self.release) if config == "Release" else self.debug
        with timed(self.work, f"{config} 全仓测试"):
            reports = Path(tempfile.mkdtemp(prefix=f"trx-{config}-", dir=self.work))
            local.run("dotnet", "test", local.SOLUTION, "-c", config, *flags, "--logger", "trx",
                      "--results-directory", reports, "--nologo", timeout=3600, label=f"{config} 全仓测试", show=True)
            return {"folder": reports.name, "counts": local.count_tests(reports), "sha256": local.report_hashes(reports)}

    def record(self, config, record):
        reports = {**self.previous, config: record}
        self.checkpoint(test_reports=reports)
        self.previous = reports
        self.counts[config] = record["counts"]

    def build(self):
        reuse = self.head and reusable(self.work, self.head, self.proof)
        with timed(self.work, "复核已有构建" if reuse else "Release 零警告构建"):
            if not reuse:
                rebuild = ("--no-incremental",) if self.proof else ()
                local.run("dotnet", "build", local.SOLUTION, "-c", "Release", "-warnaserror", "--nologo",
                          *self.release, *rebuild, timeout=1800, label="Release 零警告构建", show=True)

    def wait_preflight(self, probe, build):
        if not probe:
            return
        try:
            probe.result()
        except Exception:
            # 不对可能已失败的编译作推断。仅复用已完成的隔离构建。
            build.result()
            if self.head:
                interrupted(self.work, self.head, self.checkpoint)
            raise

    def serial(self, build, stage):
        build.result()
        for config in self.configs:
            if config not in self.counts:
                self.record(config, self.test(config))
        if stage:
            stage(build.result)

    def parallel(self, pool, build, stage):
        # 两个独立目录可立即还原。Release 测试和暂存包生成必须等零警告构建成功。
        jobs = {}
        if "Debug" not in self.counts:
            jobs[pool.submit(self.test, "Debug")] = "Debug"
        if stage:
            jobs[pool.submit(stage, build.result)] = None
        build.result()
        if "Release" not in self.counts:
            jobs[pool.submit(self.test, "Release")] = "Release"
        error = None
        for task in as_completed(jobs):
            config = jobs[task]
            if task.cancelled():
                continue
            try:
                record = task.result()
                if config:
                    self.record(config, record)
            except Exception as exc:
                error = error or exc
                cancel_pending_package(jobs)
        if error:
            raise error

    def run(self, stage, preflight, serial):
        with ThreadPoolExecutor(max_workers=1 if serial else 3) as pool:
            probe = pool.submit(preflight) if preflight else None
            with timed(self.work, "四处版本检查"):
                local.run(*local.PS, local.QA / "check-version.ps1", label="四处版本检查", show=True)
            build = pool.submit(self.build)
            self.wait_preflight(probe, build)
            if serial:
                self.serial(build, stage)
            else:
                self.parallel(pool, build, stage)
        local.require(set(self.counts) == set(self.configs), "两个配置的完整测试未全部通过")
        return self.counts
