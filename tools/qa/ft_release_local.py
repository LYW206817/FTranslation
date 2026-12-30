"""Fast Translation 发版的本地步骤。只在明确选择 prepare 时改版本、提交、构建和打包。"""
from __future__ import annotations

import base64
from concurrent.futures import ThreadPoolExecutor, as_completed
import hashlib
import json
import os
from pathlib import Path
import re
import subprocess
import sys
import tempfile
from threading import Lock
import xml.etree.ElementTree as ET

from ft_release_timing import mark_start, timed, utc_now

ROOT = Path(__file__).resolve().parents[2]
QA = ROOT / "tools/qa"
PIN = QA / "approved-update-key.sha256"
TOOL = QA / "UpdateRelease/bin/Release/net10.0/UpdateRelease.dll"
ACCESS_HOME = Path(os.environ.get("LOCALAPPDATA", "")) / "FastTranslationRelease"
ACCESS = ACCESS_HOME / "Invoke-FTReleaseAccess.ps1"
SIGN_HOME = ACCESS_HOME.parent / "FastTranslationReleaseSigning"
ISCC = ACCESS_HOME.parent / "Programs/Inno Setup 6/ISCC.exe"
SOURCE = "LYW206817/FTranslation"
UPDATES = SOURCE + "-Updates"
SITE = "https://ftranslation.cn/"
PAGES = "https://lyw206817.github.io/FTranslation-Updates/"
MANIFESTS = (SITE + "updates/v2/version.json", PAGES + "v2/version.json")
LEGACY = (SITE + "updates/version.json", PAGES + "version.json")
CDN = "https://pkg.ftranslation.cn/dl/"
STATIC = "https://static.ftranslation.cn/"
FILES = ("Directory.Build.props", "installer/FastTranslation.iss", "README.md", "site/index.html")
SOLUTION = "FastTranslation.slnx"
SEMVER = r"(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})\.(?:0|[1-9][0-9]{0,4})"
HEX = r"[a-f0-9]{64}"
PS = ("powershell.exe", "-NoProfile", "-NonInteractive", "-File")
DIST = ROOT / "publish/dist"
PRIVATE_PATHS = ("publish", ".agents", ".codex-attachments", "assets/qa", "*.tmp", "*.bak", "*.user",
                 "*.suo", "*.log", "*.db", "*.db-wal", "*.db-shm", "*/bin/*", "*/obj/*")


class Stop(RuntimeError):
    """安全停止。错误文本不得附加凭据、外部响应或未筛选的日志。"""


def require(ok, message):
    if not ok:
        raise Stop(message)


def version(text):
    require(isinstance(text, str) and re.fullmatch(SEMVER, text), "版本必须是无前导零的 X.Y.Z")
    result = tuple(map(int, text.split(".")))
    require(max(result) <= 65535, "版本号超出 Windows 版本字段范围")
    return result


def setup_name(v):
    version(v)
    return f"FastTranslation-{v}-Setup.exe"


def digest(data):
    return hashlib.sha256(data).hexdigest()


def file_sha(path):
    with path.open("rb") as f:
        return hashlib.file_digest(f, "sha256").hexdigest()


def json_bytes(obj):
    return json.dumps(obj, ensure_ascii=False, sort_keys=True, indent=2).encode("utf-8") + b"\n"


def read_json(path):
    try:
        return json.loads(path.read_bytes())
    except (ValueError, OSError) as exc:
        raise Stop(f"请检查文件 {path.name} 是否存在且为有效 JSON") from exc


def save(path, data):
    """同目录写临时文件再替换。断电时不能把半份记录当成下一次的依据。"""
    path.parent.mkdir(parents=True, exist_ok=True)
    with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as f:
        tmp = Path(f.name)
        try:
            f.write(data)
            f.flush()
            os.fsync(f.fileno())
        except BaseException:
            f.close()
            tmp.unlink(missing_ok=True)
            raise
    try:
        os.replace(tmp, path)
    finally:
        tmp.unlink(missing_ok=True)


def write_once(path, data):
    if path.exists():
        require(path.read_bytes() == data, f"{path.name} 与上一次结果不同，拒绝覆盖")
    else:
        save(path, data)


def environment():
    # gh 用本机凭据管理器，OSS 桥接脚本只给 ossutil 注入专用密钥。
    # 让 Windows PowerShell 自行发现内置模块，避免从 PowerShell 7 继承不兼容的模块路径。
    drop = {"PSMODULEPATH", "GITHUB_TOKEN", "GH_TOKEN", "GITHUB RELEASE", "GH_DEBUG", "GH_HOST",
            "GH_ENTERPRISE_TOKEN", "GITHUB_ENTERPRISE_TOKEN", "GH_REPO", "GH_CONFIG_DIR",
            "OSS_ACCESS_KEY_ID", "OSS_ACCESS_KEY_SECRET", "OSS_SESSION_TOKEN", "GH_FORCE_TTY"}
    env = {k: v for k, v in os.environ.items() if k.upper() not in drop}
    env.update(GH_PROMPT_DISABLED="1", GH_NO_UPDATE_NOTIFIER="1", GIT_TERMINAL_PROMPT="0",
               GIT_OPTIONAL_LOCKS="0", PYTHONUTF8="1", DOTNET_CLI_UI_LANGUAGE="en-US")
    return env


def signing_environment():
    # 签名器不需要 GitHub、OSS、代理或运行时注入配置。
    keep = {"SYSTEMROOT", "WINDIR", "SYSTEMDRIVE", "TEMP", "TMP", "USERPROFILE", "LOCALAPPDATA", "APPDATA",
            "HOMEDRIVE", "HOMEPATH", "PROGRAMFILES", "PROGRAMFILES(X86)", "PROGRAMW6432"}
    return {k: v for k, v in os.environ.items() if k.upper() in keep}


def run(*args, timeout=120, data=None, label=None, show=False, missing=False):
    """不使用 shell。默认不回显命令和子进程输出，仅构建/测试允许输出诊断。"""
    label = label or str(args[0])
    try:
        env = signing_environment() if args[0] == SIGN_HOME / "FTReleaseSigner.exe" else environment()
        if args[0] == "dotnet" and args[1] in ("build", "test", "publish"):
            # 限制本次构建的工作进程，避免测试、WPF 编译和 Inno 同时耗尽内存。
            env.update(DOTNET_PROCESSOR_COUNT="4", MSBUILDDISABLENODEREUSE="1", DOTNET_gcServer="0")
        result = subprocess.run([str(x) for x in args], cwd=ROOT, env=env,
                                input=data if data is not None else b"", timeout=timeout,
                                stdout=None if show else subprocess.PIPE,
                                stderr=None if show else subprocess.PIPE, check=False)
    except (OSError, subprocess.TimeoutExpired) as exc:
        raise Stop(f"{label} 未能运行或超时，请核实状态再续跑") from exc
    if missing and result.returncode and re.search(rb"\b(NoSuchKey|HTTP 404)\b", result.stderr + result.stdout):
        return None
    require(result.returncode == 0, f"{label} 失败，退出码 {result.returncode}。未自动重试。")
    return result.stdout or b""


def git(*args):
    return run("git", *args, label="git " + args[0]).decode("utf-8").strip()


def check_origin():
    for option in ((), ("--push",)):
        url = git("remote", "get-url", *option, "--all", "origin")
        require(re.fullmatch(r"(git@github\.com:|ssh://git@github\.com/)" + SOURCE + r"(\.git)?", url),
                "origin 的读取和推送地址须唯一且指向主仓 SSH")


def dirty():
    return [x for x in run("git", "status", "--porcelain=v1", "-z", "--untracked-files=normal")
            .decode("utf-8").split("\0") if x]


def clean_master(head):
    require(re.fullmatch("[a-f0-9]{40}", head) and git("rev-parse", "HEAD") == head, "HEAD 与批准的提交不同")
    require(git("branch", "--show-current") == "master", "仅允许已验收的本地 master，不自动合并或切换分支")
    require(not dirty(), "工作区或暂存区有其他改动，未自动暂存、还原或清理")
    check_origin()
    for op in ("MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "rebase-apply", "rebase-merge"):
        require(not (ROOT / git("rev-parse", "--git-path", op)).exists(), "先完成正在进行的 Git 操作")


def current_version():
    values = re.findall(r"<Version>([^<]+)</Version>", (ROOT / FILES[0]).read_text("utf-8"))
    require(len(values) == 1, "找不到唯一产品版本")
    version(values[0])
    return values[0]


def read_pin():
    pin = PIN.read_text("utf-8-sig").strip().lower()
    require(re.fullmatch(HEX, pin), "缺少有效的独立批准公钥指纹")
    return pin


def public_key(path):
    key = path.read_text("utf-8-sig").strip()
    try:
        der = base64.b64decode(key, validate=True)
    except ValueError as exc:
        raise Stop("请指定已批准的 Base64 SPKI 公钥文件") from exc
    require(digest(der) == read_pin(), "SPKI 与独立批准指纹不一致，禁止自行替换指纹文件")
    return key


def windows_signer():
    """只核对安装位置、公开指纹与程序摘要。预览阶段不解锁、不启动签名器。"""
    require(SIGN_HOME.is_absolute() and SIGN_HOME.resolve() == SIGN_HOME, "签名目录缺失或被重定向")
    for name in ("signer-v1.json", "FTReleaseSigner.exe", "ft-release-p256.pkcs8.dpapi", "ft-release-context.v1.dpapi"):
        path = SIGN_HOME / name
        require(path.is_file() and path.resolve() == path and path.stat().st_size > 0,
                f"本机签名组件 {name} 缺失或路径异常。先核对本机配置，离线签名请明确使用 --manual-sign")
    profile = read_json(SIGN_HOME / "signer-v1.json")
    exe = SIGN_HOME / "FTReleaseSigner.exe"
    require(profile.get("schema") == "ft-release-signer-v1" and Path(profile["project"]) == ROOT
            and profile.get("pin") == read_pin(), "签名器绑定的仓库或正式公钥不同")
    require(file_sha(exe) == profile.get("sha256"), "本机签名器摘要与登记值不同，禁止自动信任新程序")
    return exe, {"mode": "windows", "sha256": profile["sha256"]}


def check_windows_signer(expected=None):
    exe, identity = windows_signer()
    require(expected is None or expected == identity, "签名器在准备期间发生变化")
    output = run(exe, "check", label="检查当前用户的正式签名密钥及公钥指纹", timeout=30)
    require(output.startswith(b"KEY-PASS:"), "签名器未返回公钥核验结果")
    print("本机签名器与已批准的 P-256 公钥匹配。未生成签名。")


def select_signer(args):
    if args.manual_sign:
        return None, {"mode": "manual"}
    if args.signer:
        exe = args.signer.resolve(strict=True)
        require(exe.suffix.lower() == ".exe" and file_sha(exe) == args.signer_sha256, "签名程序摘要与批准值不匹配")
        return exe, {"mode": "external", "sha256": args.signer_sha256}
    return windows_signer()


def notes_from(path):
    return validate_notes(path.read_text("utf-8-sig").strip())


def validate_notes(notes):
    require(notes and len(notes.encode("utf-16-le")) <= 4000 and "\0" not in notes, "请提供 1 至 2000 个字符的公开更新说明")
    require(not re.search(r"(?i)(?:gh[pousr]_|github_pat_|LTAI)[\w-]{14,}|BEGIN [\w ]*PRIVATE KEY|Authorization:\s*Bearer", notes),
            "更新说明疑似含有凭据，停止")
    return notes


def replace_one(text, pattern, replacement):
    result, n = re.subn(pattern, lambda _: replacement, text, flags=re.MULTILINE)
    require(n == 1, "版本锚点缺失或重复，请检查四处版本信息")
    return result


def package_line(v):
    return f"- [{v} 安装包]({CDN}{setup_name(v)})"


def bump(files, old, new):
    """只替换当前发布位置，历史版本、更新说明和逐版安装包记录不做全局替换。"""
    require(version(new) > version(old), "必须发布更高的版本")
    props, iss, readme, page = (files[f].decode("utf-8") for f in FILES)
    props = replace_one(props, re.escape(f"<Version>{old}</Version>"), f"<Version>{new}</Version>")
    iss = replace_one(iss, '^' + re.escape(f'#define AppVersion "{old}"') + r'(?=\r?$)', f'#define AppVersion "{new}"')
    readme = replace_one(readme, re.escape(f"当前版本 **{old}**"), f"当前版本 **{new}**")
    readme = replace_one(readme, '^' + re.escape(package_line(old)) + r'共 [0-9,]+ 字节，SHA-256 为 \x60' + HEX + r'\x60。(?=\r?$)',
                         package_line(new) + " 的大小和摘要待正式打包后核对。")
    readme = replace_one(readme, r'^发布后，从 .*?官方 Releases.*?(?=\r?$)',
                         _replace_download_line(readme, old, new))
    page = replace_one(page, re.escape(f'href="#download">v{old} ·'), f'href="#download">v{new} ·')
    for prefix, suffix in [(f'href="{CDN}', '"'), ('class="download-filename">', '</span>')]:
        page = replace_one(page, re.escape(prefix + setup_name(old) + suffix), prefix + setup_name(new) + suffix)
    return {f: s.encode("utf-8") for f, s in zip(FILES, (props, iss, readme, page))}


def _replace_download_line(text, old, new):
    rows = [s for s in text.splitlines() if s.startswith("发布后，从 ") and "官方 Releases" in s]
    require(len(rows) == 1 and rows[0].count(setup_name(old)) == 2, "README 下载命令与预期不一致")
    return rows[0].replace(setup_name(old), setup_name(new))


def metadata(files, v, size, sha256):
    old = package_line(v) + " 的大小和摘要待正式打包后核对。"
    mark = chr(96)
    readme = replace_one(files[FILES[2]].decode("utf-8"), re.escape(old),
                         f"{package_line(v)}共 {size:,} 字节，SHA-256 为 {mark}{sha256}{mark}。")
    mb = (size + 999_999) // 1_000_000
    page = files[FILES[3]].decode("utf-8")
    for prefix in (f'v{v} · 约 ', 'class="download-description">约 '):
        page = replace_one(page, re.escape(prefix) + "[0-9]+ MB", f"{prefix}{mb} MB")
    return {FILES[2]: readme.encode(), FILES[3]: page.encode()}


def website():
    """只传站点入口、CSS、JS 和图标。管理后台、下载包和图片不会混进 ECS 目录。"""
    site = ROOT / "site"
    require(all(p.resolve() == p for p in (site, site / "assets", site / "assets/img")), "官网目录不可指向其他位置")
    files = {}
    for name in ("favicon.ico", "index.html", "robots.txt"):
        path = site / name
        require(path.is_file() and not path.is_symlink(), f"官网文件不是普通文件 {name}")
        files[name] = path.read_bytes()
    for p in (site / "assets").iterdir():
        if re.fullmatch(r"site(?:-[a-z0-9-]+)?\.(?:js|css)", p.name):
            require(not p.is_symlink() and p.is_file(), "官网资源须为普通文件")
            files["assets/" + p.name] = p.read_bytes()
    html = files["index.html"].decode("utf-8")
    for name, data in files.items():
        if name not in ("index.html", "robots.txt"):
            require(f'{name}?v={digest(data)[:12]}' in html, f"官网资源缺少正确的版本摘要 {name}")
    images = {}
    for name, data in files.items():
        if not name.endswith((".html", ".css", ".js")):
            continue
        text = data.decode("utf-8")
        urls = re.findall(re.escape(STATIC) + r"(assets/img/[A-Za-z0-9_.-]+)\?v=([a-f0-9]{12})\b", text)
        require(len(urls) == text.count("assets/img/"), f"{name} 含未受控的图片地址")
        for path, short in urls:
            asset = site / path
            require(not asset.is_symlink() and asset.is_file(), f"官网图片缺失 {path}")
            sha = file_sha(asset)
            require(short == sha[:12], f"官网图片版本与文件摘要不符 {path}")
            images[path] = sha
    require(images and "assets/img/icon.png" in images, "缺少官网图标或图片")
    return files, images


def inventory(folder):
    entries = {}
    for path in sorted(folder.rglob("*")):
        require(not path.is_symlink() and not path.is_junction(), "载荷存在链接或目录联接")
        if path.is_file():
            entries[path.relative_to(folder).as_posix()] = file_sha(path)
    require("FastTranslation.dll" in entries and "FastTranslation.exe" in entries, "自包含载荷不完整")
    return json_bytes(entries)


def count_tests(folder):
    """以测试程序集逐个核对 TRX，避免零匹配、漏项目或跳过测试也被记录为全绿。"""
    projects = {Path(n.get("Path")).stem.lower() for n in ET.parse(ROOT / SOLUTION).iter("Project")
                if n.get("Path", "").startswith("tests/")}
    counts = {}
    for log in folder.glob("*.trx"):
        xml = ET.parse(log)
        counters = xml.find(".//{*}ResultSummary/{*}Counters")
        require(counters is not None, f"{log.name} 缺少测试统计")
        total = int(counters.get("total", "0"))
        require(total > 0 and all(int(counters.get(k, "0")) == total for k in ("executed", "passed")),
                f"{log.name} 有未执行或未通过的测试")
        assemblies = {Path(n.get("storage", "").replace("\\", "/")).stem.lower()
                      for n in xml.findall(".//{*}TestDefinitions/{*}UnitTest")}
        require(len(assemblies) == 1, f"{log.name} 无法唯一识别测试程序集")
        name = assemblies.pop()
        require(name not in counts, f"测试结果重复 {name}")
        counts[name] = total
    require(projects and set(counts) == projects, f"测试程序集与解决方案不一致 {sorted(projects ^ set(counts))}")
    return counts


def check_local_site(serial):
    flags = () if serial else ("--parallel",)
    run(sys.executable, "-B", QA / "check-site-lessons.py", "--browser", "chrome", *flags,
        label="官网离线回归", timeout=420, show=True)


def build_tool():
    run("dotnet", "build", QA / "UpdateRelease/UpdateRelease.csproj", "-c", "Release",
        "-warnaserror", "--nologo", timeout=600, label="构建 UpdateRelease", show=True)


def report_hashes(folder):
    paths = list(folder.glob("*.trx"))
    require(folder.resolve() == folder and paths and all(p.resolve() == p for p in paths),
            "本次测试报告缺失或路径已变化")
    return {p.name: file_sha(p) for p in paths}


def verified_counts(work, config, record):
    require(re.fullmatch("trx-" + config + r"-[a-z0-9_]+", record["folder"]), "上次测试记录目录不匹配")
    folder = work / record["folder"]
    require(report_hashes(folder) == record["sha256"], "已通过的 TRX 测试报告发生变化")
    counts = count_tests(folder)
    require(counts == record["counts"], "上次通过的测试结果已变化")
    return counts


def local_gates(work, previous, checkpoint, *, stage=None, preflight=None, serial=False, scratch=None):
    """一次 Release 构建，完整运行两个配置。仅主线程按完成顺序保存独立的测试记录。"""
    configurations = ("Debug", "Release")
    counts = {cfg: verified_counts(work, cfg, previous[cfg]) for cfg in configurations if cfg in previous}
    # 演练可让两个配置都走临时输出，避免与日常开发共用 bin/obj。
    release_flags = ("--artifacts-path", scratch / "release-build") if scratch else ()
    debug_flags = ("--artifacts-path", (scratch or work) / "debug-build")

    def test(config):
        # Release 只读刚构建的输出。Debug 独立还原和构建，连 obj 与依赖清单都隔离。
        flags = ("--no-build", *release_flags) if config == "Release" else debug_flags
        with timed(work, f"{config} 全仓测试"):
            reports = Path(tempfile.mkdtemp(prefix=f"trx-{config}-", dir=work))
            run("dotnet", "test", SOLUTION, "-c", config, *flags, "--logger", "trx",
                "--results-directory", reports, "--nologo", timeout=3600, label=f"{config} 全仓测试", show=True)
            return {"folder": reports.name, "counts": count_tests(reports), "sha256": report_hashes(reports)}

    with ThreadPoolExecutor(max_workers=1 if serial else 3) as pool:
        probe = pool.submit(preflight) if preflight else None
        with timed(work, "版本检查与 Release 零警告构建"):
            run(*PS, QA / "check-version.ps1", label="四处版本检查", show=True)
            run("dotnet", "build", SOLUTION, "-c", "Release", "-warnaserror", "--nologo", *release_flags,
                timeout=1800, label="Release 零警告构建", show=True)
        if probe:
            probe.result()

        def record_pass(config, record):
            nonlocal previous
            reports = {**previous, config: record}
            checkpoint(test_reports=reports)
            previous = reports
            counts[config] = record["counts"]

        if serial:
            for config in configurations:
                if config not in counts:
                    record_pass(config, test(config))
            if stage:
                stage()
            return counts
        jobs = {pool.submit(test, cfg): cfg for cfg in configurations if cfg not in counts}
        if stage:
            jobs[pool.submit(stage)] = None
        error = None
        for task in as_completed(jobs):
            config = jobs[task]
            if task.cancelled():
                continue
            try:
                record = task.result()
                if config:
                    record_pass(config, record)
            except Exception as exc:
                # 在途任务要等到退出。另一配置若通过，仍核对干净提交并独立存档。
                error = error or exc
                for pending, kind in jobs.items():
                    if not kind:
                        pending.cancel()
        if error:
            raise error
    require(set(counts) == set(configurations), "两个配置的完整测试未全部通过")
    return counts


def reviewer(assistant):
    if not assistant:
        return []
    require(re.fullmatch(r"[\w .-]{1,48}", assistant) and assistant.strip(), "请用工具名填写 Assisted-by")
    return ["-m", "Assisted-by: " + assistant]


class Candidate:
    def __init__(self, v):
        self.name = setup_name(v)
        self.v = v
        self.work = ROOT / "publish" / ("release-" + v)
        require(self.work.resolve() == self.work and DIST.resolve() == DIST, "发布目录不可重定向到其他位置")
        self.record = self.work / "state.json"
        self.app = self.work / "app"
        self.dll = self.app / "FastTranslation.dll"
        self.setup = DIST / self.name
        self.pending = self.work / "pending" / self.name
        self._state_lock = Lock()
        self.signed = self.work / "version.json"
        self.other = self.work / "version.pages.json"
        self.state = read_json(self.record) if self.record.exists() else {}
        require(not self.state or self.state["version"] == v, "版本和本机执行记录不匹配")

    def update(self, **changes):
        with self._state_lock:
            updated = {**self.state, **changes}
            save(self.record, json_bytes(updated))
            self.state = updated

    def start(self, source, notes, assistant, signing):
        reviewer(assistant)
        if self.state:
            require((source, notes, assistant, read_pin()) ==
                    tuple(self.state[k] for k in ("source", "notes", "assistant", "pin")),
                    "来源提交、公开说明、协作工具或公钥发生变化，禁止混用候选")
            require(self.state.get("signing") == signing, "候选已绑定签名方式和程序摘要，禁止中途切换")
            return
        clean_master(source)
        require(not self.setup.exists(), "同名安装包已存在，没有可信的本次记录，禁止覆盖")
        require(not self.work.exists(), "候选目录已存在但没有执行记录，请先人工核对")
        require(not git("ls-files", "--", *PRIVATE_PATHS),
                "禁止将本机附件、资产或发布目录纳入提交")
        previous = current_version()
        require(version(self.v) > version(previous), "必须选择高于源码的版本")
        website()
        bump({p: (ROOT / p).read_bytes() for p in FILES}, previous, self.v)
        if signing["mode"] == "windows":
            check_windows_signer(signing)
        self.update(version=self.v, previous=previous, source=source, notes=notes, assistant=assistant,
                    pin=read_pin(), signing=signing)

    def commit(self, stage, parent, paths, transform, title):
        """只交付自动生成的文件。中断时依据父提交重算目标字节，不采信记录里的路径或脚本。"""
        if stage in self.state:
            return self.state[stage]
        require(git("branch", "--show-current") == "master", "请在批准的 master 上续跑")
        check_origin()
        before = {p: run("git", "show", f"{parent}:{p}") for p in paths}
        after = transform(before)
        changed = [p for p in paths if before[p] != after[p]]
        head = git("rev-parse", "HEAD")
        require(changed and not git("diff", "--cached", "--name-only"), "没有版本变化或暂存区非空，请核对")
        if head == parent:
            self._write_version(parent, before, after, changed)
            run("git", "commit", "--only", "-m", title, *reviewer(self.state["assistant"]), "--", *changed,
                label="仅提交版本文件", show=True)
            head = git("rev-parse", "HEAD")
        clean_master(head)
        require(git("log", "-1", "--format=%P") == parent and git("log", "-1", "--format=%s") == title
                and set(git("diff", "--name-only", parent, head).splitlines()) == set(changed)
                and all(run("git", "show", f"{head}:{p}") == after[p] for p in changed),
                "版本提交与预定差异不一致，请人工核对")
        self.update(**{stage: head})
        return head

    def _write_version(self, parent, before, after, changed):
        # 仅接续自己精确写出的内容。工作区 CRLF 与 Git LF 的普通差异不构成额外改动。
        require(all(s.startswith(" M ") and s[3:] in changed for s in dirty()), "版本文件以外存在修改或暂存")
        for p in changed:
            data = (ROOT / p).read_bytes().replace(b"\r\n", b"\n")
            require(data in (before[p], after[p]), f"检测到并行编辑 {p}")
        for p in changed:
            if (ROOT / p).read_bytes().replace(b"\r\n", b"\n") != after[p]:
                require((ROOT / p).read_bytes().replace(b"\r\n", b"\n") == before[p], f"{p} 发生并行修改")
                save(ROOT / p, after[p])
        require(git("rev-parse", "HEAD") == parent and git("branch", "--show-current") == "master"
                and all((ROOT / p).read_bytes().replace(b"\r\n", b"\n") == after[p] for p in changed),
                "版本提交前 HEAD、分支或目标文件发生变化")

    def stage_package(self, key):
        if "package" in self.state or "staged" in self.state:
            return
        clean_master(self.state["build"])
        with timed(self.work, "构建清单工具"):
            build_tool()
        # ISCC 有可能在进程被打断前已经生成成品。缺少成功凭据时宁可停止，也不再次打包。
        require(self.pending.resolve() == self.pending and not self.pending.exists()
                and not self.setup.exists() and not self.state.get("inno_started"),
                "检测到未确认的 Inno 运行或现存包，需核实产物，不自动重打")
        if "payload" not in self.state:
            require(not self.app.exists(), "存在中断的载荷目录，请核对后再处理，未执行删除")
            # 只有来源仍然干净且清点完成的目录才成为候选，失败不污染下次重试。
            with tempfile.TemporaryDirectory(dir=self.work, prefix="publishing-") as scratch, \
                    timed(self.work, "生成 Windows 自包含程序"):
                output = Path(scratch) / "app"
                run("dotnet", "publish", ROOT / "src/FastTranslation.App/FastTranslation.App.csproj",
                    "-c", "Release", "-r", "win-x64", "--self-contained", "true", "-warnaserror",
                    "--artifacts-path", self.work / "app-build",
                    "-p:FastTranslationOfficialRelease=true", "-p:FastTranslationUpdateManifestPublicKey=" + key,
                    "-o", output, timeout=1800, label="正式载荷", show=True)
                require(output.resolve() == output and self.app.resolve() == self.app
                        and not self.app.exists(), "载荷目录被替换，未覆盖已有文件")
                listing = inventory(output)
                clean_master(self.state["build"])
                output.rename(self.app)
            write_once(self.work / "payload-files.json", listing)
            self.update(payload=digest(listing))
        require(digest(inventory(self.app)) == self.state["payload"], "正式载荷在打包前发生变化")
        run("dotnet", TOOL, "check-package-key", self.dll, PIN, label="正式 DLL 公钥", show=True)
        clean_master(self.state["build"])
        self.pending.parent.mkdir(exist_ok=True)
        self.update(inno_started=True)
        with timed(self.work, "Inno 打包与摘要"):
            run(ISCC, "/Qp", "/DAppPayloadDirectory=" + str(self.app), "/O" + str(self.pending.parent),
                ROOT / FILES[1], timeout=1800, label="Inno 正式打包", show=True)
            require(self.pending.is_file() and self.pending.stat().st_size > 0, "未生成预期的安装包")
            clean_master(self.state["build"])
            self.update(staged={"sha256": file_sha(self.pending), "size": self.pending.stat().st_size})

    def promote(self):
        if "package" in self.state:
            self.check_artifacts()
            return
        clean_master(self.state["build"])
        self.check_reports()
        staged = self.state["staged"]
        require(self.pending.resolve() == self.pending and self.setup.resolve() == self.setup
                and self.pending.exists() != self.setup.exists(), "暂存包或正式包位置异常，不覆盖同名文件")
        # 进程可能刚完成重命名即中断。只有原来已登记的相同字节才可接续。
        path = self.pending if self.pending.exists() else self.setup
        self.check_package(path, staged)
        if path == self.pending:
            DIST.mkdir(parents=True, exist_ok=True)
            self.pending.rename(self.setup)
        self.update(package=staged)

    def check_artifacts(self):
        self.check_package(self.setup, self.state["package"])

    def check_package(self, path, p):
        require(path.resolve() == path and path.is_file() and path.stat().st_size == p["size"] and file_sha(path) == p["sha256"],
                "安装包被替换或长度、摘要不一致")
        require(digest(inventory(self.app)) == self.state["payload"] == file_sha(self.work / "payload-files.json"),
                "正式载荷或清单已更改")
        require(self.state["pin"] == read_pin(), "已批准的公钥指纹发生变化")

    def payload(self):
        return dict(version=self.v, url=CDN + self.name, notes=self.state["notes"], **self.state["package"])

    def precheck(self):
        require(read_json(self.signed)["payload"] == self.payload(), "清单载荷与本次候选不一致")
        run("dotnet", TOOL, "precheck", self.dll, PIN, self.setup, self.signed, self.other, *MANIFESTS,
            label="正式载荷、双清单和签名核验", show=True)

    def sign(self, signer):
        self.check_inputs()
        identity = self.state["signing"]
        unsigned = self.work / "draft.json"
        payload = self.work / "signing.bin"
        signature = self.work / "signature.b64"
        require(all(p.resolve() == p for p in (payload, unsigned, signature, self.signed, self.other)),
                "候选签名文件不能通过链接重定向")
        write_once(unsigned, json_bytes(dict(schema="fasttranslation.update.v2", payload=self.payload(), signature="")))
        run("dotnet", TOOL, "payload", unsigned, payload, label="导出规范签名载荷", show=True)
        if signer and signature.exists():
            require(self.state.get("sign_started"), "自动签名前已存在未登记签名，禁止覆盖或混用")
        if not signature.exists() and signer:
            require(not self.state.get("sign_started"), "已有未确认的签名尝试，请先核对受控签名环境")
            run("dotnet", TOOL, "check-package-key", self.dll, PIN, label="签名前复核正式载荷公钥")
            clean_master(self.state["final"])
            if identity["mode"] == "windows":
                require(windows_signer() == (signer, identity), "本机签名器在打包期间发生变化")
            require(file_sha(signer) == identity["sha256"], "受控签名程序摘要不符")
            require(not signature.exists(), "签名前出现其他签名，停止")
            self.update(sign_started=True)
            output = run(signer, "sign", payload, signature, label="受控环境签名")
            if identity["mode"] == "windows":
                require(output.startswith(b"SIGN-PASS:"), "签名器执行结果不明，请先核对已有签名")
        require(signature.is_file(), f"已停在签名等待点。受控环境签署 {payload}，将 DER 的 Base64 写到 {signature} 后原命令续跑。")
        require(0 < signature.stat().st_size <= 512, "签名文件大小异常")
        run("dotnet", TOOL, "attach", unsigned, signature, self.signed, label="合并签名", show=True)
        save(self.other, self.signed.read_bytes())
        self.precheck()
        self.update(manifest=file_sha(self.signed))

    def prepare(self, args, preflight=None):
        command_started = utc_now()
        initial = not self.state
        key = public_key(args.spki)
        require(ISCC.is_file(), "没有找到本机 Inno Setup 6")
        signer, signing = select_signer(args)
        self.start(args.source, notes_from(args.notes), args.assisted_by, signing)
        if initial:
            mark_start(self.work, args.requested_at, command_started)
        if "final" in self.state:
            clean_master(self.state["final"])
        with timed(self.work, "版本准备"):
            build = self.commit("build", args.source, FILES, lambda fs: bump(fs, self.state["previous"], self.v),
                                f"chore(发布): 准备 {self.v} 正式版本")
        if "checks" not in self.state:
            def save_reports(**reports):
                # 中途切换提交或修改输入时，这轮 TRX 不可成为下次续跑的依据。
                clean_master(build)
                self.update(**reports)

            clean_master(build)
            counts = local_gates(self.work, dict(self.state.get("test_reports", {})), save_reports,
                                 stage=lambda: self.stage_package(key), preflight=preflight, serial=args.serial)
            clean_master(build)
            self.update(checks=counts)
        elif "package" not in self.state and "staged" not in self.state:
            self.stage_package(key)
        self.promote()
        with timed(self.work, "回填安装包大小与摘要"):
            final = self.commit("final", build, FILES[2:], lambda fs: metadata(fs, self.v, **self.state["package"]),
                                f"docs(发布): 核对 {self.v} 正式包大小和摘要")
        clean_master(final)
        if not TOOL.is_file():
            build_tool()
        if "site_checked" not in self.state:
            with timed(self.work, "最终版本检查与官网回归"):
                run(*PS, QA / "check-version.ps1", label="最终版本检查", show=True)
                check_local_site(args.serial)
                self.update(site_checked=True)
        if "manifest" not in self.state:
            with timed(self.work, "更新清单签名与验签"):
                self.sign(signer)
        self.ready()
        print(f"候选已就绪 {self.setup}  {self.state['package']['sha256']}。未推送，未发布。")

    def check_reports(self):
        require(self.state.get("checks"), "候选尚未完成全仓验收")
        counts = {cfg: verified_counts(self.work, cfg, self.state["test_reports"][cfg])
                  for cfg in ("Debug", "Release")}
        require(counts == self.state["checks"], "候选与实际测试结果不符")

    def check_inputs(self):
        require(self.state.get("site_checked"), "候选尚未完成官网验收")
        clean_master(self.state["final"])
        self.check_reports()
        self.check_artifacts()

    def ready(self):
        require(self.state.get("manifest"), "缺少已通过预检的本地候选。先执行 prepare")
        self.check_inputs()
        require(file_sha(self.signed) == self.state["manifest"] and current_version() == self.v, "候选版本或签名清单已变化")
        self.precheck()
        return website()
