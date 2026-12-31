"""发版流程隔离测试。只用临时目录与内存通道，未模拟的子进程或网络调用一律报错。"""
import base64
import contextlib
from io import StringIO
from pathlib import Path
import sys
import tempfile
import unittest
from unittest.mock import patch

sys.dont_write_bytecode = True
import ft_release_channels as net
import ft_release_local as local
import ft_release_ssh as remote
import release
from test_release_speed import ReleaseSpeedChecks
from test_release_recovery import RecoveryChecks
from ft_release_local import CDN, FILES, LEGACY, MANIFESTS, SITE, SOURCE, STATIC, UPDATES, Stop, digest, json_bytes

OLD, NEW = "2.1.9", "2.1.10"
BASE, BUILD, FINAL, UPDATE, NEXT = (c * 40 for c in "abcde")
ICON = "assets/img/icon.png"


def put(path, data):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)


def fixture_files():
    exe = local.setup_name(OLD)
    html = (f'<a href="#download">v{OLD} · 约 50 MB</a>\n'
            f'<a href="{CDN}{exe}"><span class="download-filename">{exe}</span>'
            '<span class="download-description">约 50 MB</span></a>\n'
            f'<link rel="icon" href="favicon.ico?v={digest(b"ico")[:12]}">'
            f'<img src="{STATIC}{ICON}?v={digest(b"icon")[:12]}">')
    readme = (f"当前版本 **{OLD}**\n发布后，从 [官方 Releases] 获取 {exe}，核对 {exe}。\n"
              f"{local.package_line(OLD)}共 10 字节，SHA-256 为 {chr(96)}{'0'*64}{chr(96)}。\n历史 {OLD}\n")
    return dict(zip(FILES, [f"<Version>{OLD}</Version>".encode(), f'#define AppVersion "{OLD}"'.encode(),
                            readme.encode(), html.encode()]))


def trx(folder, passed=2, name="Demo.Tests"):
    put(folder / (name + ".trx"), f"""<TestRun xmlns="test"><TestDefinitions>
        <UnitTest storage="C:\\fake\\{name}.dll"/></TestDefinitions>
        <ResultSummary><Counters total="2" executed="2" passed="{passed}"/></ResultSummary></TestRun>""".encode())


class Machine:
    """替代 Git、编译器、GitHub、OSS、CDN 及远端部署，不改业务判断和阶段顺序。"""

    def __init__(self, root):
        self.root = root
        self.site, self.updates = root / "fake-ecs/site", root / "fake-ecs/updates"
        self.before = json_bytes({"payload": {"version": OLD}})
        self.history = {BASE: fixture_files()}
        self.head, self.main, self.branch, self.upstream = BASE, BASE, "master", UPDATE
        self.repo_v2 = self.pages = self.before
        self.legacy = b"frozen legacy bytes"
        self.setup = b"MZ-synthetic-installer" * 12
        self.releases, self.published, self.oss, self.events = {}, {}, {}, []
        self.pause_pages = self.fail_page_ack = self.fail_upload_ack = self.drift = False
        self.failed_test = None
        self.sign_failure = None
        self.test_runs = []
        self.subject = ""
        for name, data in self.history[BASE].items():
            put(root / name, data)
        for name, data in (("robots.txt", b"robots"), ("favicon.ico", b"ico"), (ICON, b"icon")):
            put(root / "site" / name, data)
        for name, data in local.website()[0].items():
            put(self.site / name, data)
        put(self.updates / remote.OLD, self.legacy)
        put(self.updates / remote.V2, self.before)
        put(root / local.SOLUTION, b'<Solution><Project Path="tests/Demo.Tests/Demo.Tests.csproj"/></Solution>')
        put(root / "public.txt", base64.b64encode(b"synthetic-public-key"))
        put(root / "pin", digest(b"synthetic-public-key").encode())
        for item in ("installer.exe", "sign.exe", "access.ps1", "notes.txt"):
            put(root / item, b"synthetic")

    def git(self, op, *args):
        if op == "show":
            head, path = args[0].split(":")
            return self.history[head][path]
        if op == "rev-parse":
            return (self.head if args[0] == "HEAD" else ".git/" + args[-1]).encode()
        if op == "remote":
            return f"git@github.com:{SOURCE}.git".encode()
        if op == "branch":
            return self.branch.encode()
        if op in ("status", "ls-files", "merge-base") or op == "diff" and "--cached" in args:
            return b""
        if op == "commit":
            self.subject = args[args.index("-m") + 1]
            self.parent, self.head = self.head, BUILD if self.head == BASE else FINAL
            self.history[self.head] = {n: (self.root / n).read_bytes() for n in FILES}
            self.events.append("commit")
            return b""
        if op == "log":
            return (self.parent if args[-1] == "--format=%P" else self.subject).encode()
        if op == "diff":
            return "\n".join(k for k in FILES if self.history[self.parent][k] != self.history[self.head][k]).encode()
        if op == "-c" and "push" in args:
            assert args[-1] == FINAL + ":refs/heads/main" and not any("force" in x for x in args)
            self.main = FINAL
            self.events.append("push")
            return b""
        raise AssertionError((op, args))

    def local_process(self, *cmd):
        if cmd[0] == "git":
            return self.git(*cmd[1:])
        if cmd[0] == "dotnet":
            return self.dotnet(*cmd[1:])
        if cmd[0] == local.ISCC:
            self.events.append("inno")
            output = Path(next(x[2:] for x in cmd if isinstance(x, str) and x.startswith("/O")))
            assert output == self.root / "publish" / ("release-" + NEW) / "pending"
            put(output / local.setup_name(NEW), self.setup)
        elif cmd[0] == self.root / "sign.exe":
            assert cmd[1] == "sign"
            self.events.append("sign")
            put(cmd[-1], b"ZGVtbw==")
        elif cmd[0] == self.root / "protected" / "FTReleaseSigner.exe":
            if cmd[1:] == ("check",):
                self.events.append("identity")
                return b"KEY-PASS: test" if self.sign_failure != "identity" else b""
            assert cmd[1] == "sign" and cmd[2].name == "signing.bin" and cmd[3].name == "signature.b64"
            assert not cmd[3].exists() and cmd[2].read_bytes() == b"local signing data"
            state = local.read_json(cmd[2].with_name("state.json"))
            assert state["sign_started"] and state["signing"]["mode"] == "windows"
            assert state["site_checked"] and set(state["checks"]) == {"Debug", "Release"}
            self.events.append("sign")
            if self.sign_failure == "interrupted":
                raise Stop("simulated interrupted signing")
            put(cmd[-1], b"ZGVtbw==")
            return b"SIGN-PASS: test" if self.sign_failure != "ack" else b""
        elif cmd[0] not in ("powershell.exe", sys.executable):
            raise AssertionError(cmd)
        return b""

    def dotnet(self, *cmd):
        if cmd[0] == "publish":
            for name in ("FastTranslation.dll", "FastTranslation.exe"):
                put(cmd[-1] / name, b"staged")
        elif cmd[0] == "test":
            config = cmd[cmd.index("-c") + 1]
            self.test_runs.append(config)
            trx(cmd[cmd.index("--results-directory") + 1], int(config != self.failed_test) * 2)
        elif "payload" in cmd:
            put(cmd[-1], b"local signing data")
        elif "attach" in cmd:
            data = local.read_json(cmd[-3])
            data["signature"] = cmd[-2].read_text()
            put(cmd[-1], json_bytes(data))
        elif "precheck" in cmd:
            assert cmd[-4].read_bytes() == cmd[-3].read_bytes()
            assert cmd[-2:] == MANIFESTS
        elif cmd[0] != "build" and cmd[1] not in ("check-package-key", "check-published"):
            raise AssertionError(cmd)
        return b""

    def process(self, *cmd, **opts):
        if cmd[0] == "gh" and cmd[1:3] == ("release", "upload"):
            repo = cmd[-1].removeprefix("github.com/")
            item = self.releases[repo]
            assert item["draft"] and not item["assets"] and "--clobber" not in cmd
            package = cmd[4]
            uploaded = self.root / "fake-releases" / repo / package.name
            put(uploaded, package.read_bytes())
            item["assets"] = [dict(name=package.name, size=package.stat().st_size,
                                   state="uploaded", digest="sha256:" + local.file_sha(uploaded))]
            self.events.append("asset:" + repo)
            if self.fail_upload_ack:
                self.fail_upload_ack = False
                raise Stop("lost upload response")
            return b""
        if local.ACCESS in cmd and "-Action" in cmd:
            path = cmd[cmd.index("-File", 4) + 1]
            if "Verify" in cmd:
                if path.name not in self.oss:
                    return None
                local.require(self.oss[path.name] == path.read_bytes(), "wrong object")
            else:
                assert "Upload" in cmd and path.name not in self.oss
                self.oss[path.name] = path.read_bytes()
                self.events.append("oss:" + path.name)
            return b""
        return self.local_process(*cmd)

    def ssh(self, host, op, files):
        assert host == "test-ecs"
        if op != "read":
            self.events.append(op)
        return remote.exchange({"op": op, "files": files}, self.site.resolve(), self.updates.resolve())

    def http(self, url, **kwargs):
        if url in LEGACY:
            return {}, self.legacy
        if url == MANIFESTS[0]:
            return {}, (self.updates / remote.V2).read_bytes()
        if url == MANIFESTS[1]:
            return {}, self.pages
        if url.startswith(CDN):
            blob = self.oss[local.setup_name(NEW)]
            if kwargs.get("status") == 206:
                return {"Content-Range": f"bytes 0-31/{len(blob)}"}, blob[:32]
            return {"Content-Length": str(len(blob))}, blob
        if url.startswith(STATIC):
            return {}, self.oss.get(url.split("?")[0].rsplit("/", 1)[-1])
        if url.startswith(SITE):
            path = url[len(SITE):].split("?")[0] or "index.html"
            return {"Content-Security-Policy": STATIC}, (self.site / path).read_bytes()
        raise AssertionError(url)

    def api(self, path, method="GET", body=None, missing=False):
        if path == "user":
            return {"login": SOURCE.split("/")[0]}
        repo = UPDATES if path.startswith("repos/" + UPDATES) else SOURCE
        suffix = path.removeprefix("repos/" + repo)
        if not suffix:
            return dict(default_branch="main", full_name=repo, permissions={"push": True})
        if suffix.startswith("/git/ref/"):
            ref = suffix.removeprefix("/git/ref/")
            if ref.startswith("tags/") and repo not in self.published:
                assert missing
                return None
            sha = self.main if repo == SOURCE else self.upstream
            if ref.startswith("tags/"):
                sha = self.published[repo]["target_commitish"]
            return {"ref": "refs/" + ref, "object": {"type": "commit", "sha": sha}}
        if suffix.startswith("/contents/"):
            return self.contents(suffix, method, body)
        if suffix == "/commits/" + NEXT:
            return {"parents": [{"sha": UPDATE}], "files": [{"filename": remote.V2, "status": "modified"}]}
        return self.release(repo, suffix, method, body)

    def release(self, repo, suffix, method, body):
        if suffix == "/releases/latest":
            return self.published.get(repo, {"tag_name": "v" + OLD})
        if suffix == "/releases?per_page=100":
            return [self.releases[repo]] if repo in self.releases else []
        if suffix == "/releases" and method == "POST":
            assert repo not in self.releases and body["draft"]
            self.releases[repo] = dict(body, assets=[], id=1 if repo == SOURCE else 2)
            self.events.append("draft:" + repo)
            return self.releases[repo]
        assert suffix == "/releases/" + str(self.releases[repo]["id"])
        if method == "PATCH":
            assert len(self.releases) == 2 and all(r["assets"] for r in self.releases.values())
            assert body == {"draft": False, "make_latest": "true"}
            self.events.append("public:" + repo)
            self.releases[repo]["draft"] = False
            self.published[repo] = self.releases[repo]
        return self.releases[repo]

    def contents(self, suffix, method, body):
        name = suffix.removeprefix("/contents/").split("?")[0]
        if method == "PUT":
            assert name == remote.V2 and self.upstream == UPDATE and body["sha"] == "old" and body["branch"] == "main"
            self.upstream, self.repo_v2 = NEXT, net.decode(body["content"])
            self.events.append("pages")
            if not self.pause_pages:
                self.pages = self.repo_v2
            if self.drift:
                self.legacy = b"unexpected"
            if self.fail_page_ack:
                raise Stop("lost Pages response")
            return {}
        assert method == "GET" and name in (remote.OLD, remote.V2)
        data = self.repo_v2 if name == remote.V2 else self.legacy
        return dict(path=name, size=len(data), content=net.encode(data), encoding="base64",
                    type="file", sha="new" if data == self.repo_v2 and self.upstream == NEXT else "old")


class WorkflowTests(ReleaseSpeedChecks, RecoveryChecks, unittest.TestCase):
    def setUp(self):
        stack = self.enterContext(contextlib.ExitStack())
        self.root = root = Path(stack.enter_context(tempfile.TemporaryDirectory())).resolve()
        stack.enter_context(contextlib.redirect_stdout(StringIO()))
        stack.enter_context(contextlib.redirect_stderr(StringIO()))
        stack.enter_context(patch("subprocess.run", side_effect=AssertionError("blocked actual command")))
        stack.enter_context(patch("urllib.request.build_opener", side_effect=AssertionError("blocked internet")))
        for module in (local, release, net):
            for name, value in dict(ROOT=root, PIN=root / "pin", ACCESS=root / "access.ps1", DIST=root / "publish/dist",
                                    SIGN_HOME=root / "protected",
                                    ISCC=root / "installer.exe", TOOL=root / "tool.dll", QA=root / "tools/qa").items():
                if hasattr(module, name):
                    stack.enter_context(patch.object(module, name, value))
        self.fake = Machine(root)
        for module in (local, release, net):
            stack.enter_context(patch.object(module, "run", self.fake.process))
        stack.enter_context(patch.object(net, "api", self.fake.api))
        stack.enter_context(patch.object(net, "ssh_exchange", self.fake.ssh))
        stack.enter_context(patch.object(net, "http", self.fake.http))
        stack.enter_context(patch.object(release, "locked", contextlib.nullcontext))
        self.args = ["prepare", "--source", BASE, "--version", NEW, "--approve-local", "--host", "test-ecs",
                     "--spki", str(root / "public.txt"), "--notes", str(root / "notes.txt"),
                     "--signer", str(root / "sign.exe"), "--signer-sha256", digest(b"synthetic")]
        self.work = local.Candidate(NEW).work

    def configure_synthetic_signer(self):
        data = b"temporary signer"
        profile = dict(schema="ft-release-signer-v1", project=str(self.root), pin=local.read_pin(), sha256=digest(data))
        put(local.SIGN_HOME / "signer-v1.json", json_bytes(profile))
        put(local.SIGN_HOME / "FTReleaseSigner.exe", data)
        for filename in ("ft-release-p256.pkcs8.dpapi", "ft-release-context.v1.dpapi"):
            put(local.SIGN_HOME / filename, b"synthetic only")
        return self.args[:-4]

    def prepare(self, guest=False):
        release.main(self.args)
        if guest:
            proof = local.read_json(self.work / "guest.template.json")
            proof.update(report="guest/report.txt", checks=dict.fromkeys(release.GUEST_CHECKS, True))
            put(self.work / proof["report"], b"synthetic guest report")
            put(self.work / "guest.json", json_bytes(proof))
        sha = release.review_id(local.read_json(self.work / "review.json"))
        return ["publish", "--version", NEW, "--review", sha, "--approve", *release.SCOPES]

    def test_full_flow_and_repeat(self):
        args = self.prepare()
        self.assertEqual(self.fake.events, ["commit", "inno", "commit", "sign"])
        release.main(self.args)
        self.assertEqual(self.fake.events.count("inno"), 1)
        release.main(args)
        events = list(self.fake.events)
        self.assertEqual(events[-3:], ["site", "pages", "manifest"])
        self.assertLess(events.index("asset:" + UPDATES), events.index("public:" + SOURCE))
        self.assertIn("历史 " + OLD, (self.root / "README.md").read_text("utf-8"))
        self.assertIn(digest(self.fake.setup), (self.root / "README.md").read_text("utf-8"))
        self.assertEqual(self.fake.pages, (self.fake.updates / remote.V2).read_bytes())
        self.assertEqual(self.fake.legacy, (self.fake.updates / remote.OLD).read_bytes())
        self.assertTrue((self.work / "result.json").is_file())
        text = (self.work / "result.md").read_text("utf-8")
        self.assertIn(digest(self.fake.legacy), text)
        self.assertIn(digest(self.fake.setup), text)
        self.assertNotIn("test-ecs", text)
        release.main(args)
        release.main(["verify", "--version", NEW])
        self.assertEqual(events, self.fake.events)

    def test_publication_requires_local_sync_and_can_finish_offline(self):
        args = self.prepare()
        deliver = release.Delivery.publish

        def drift(target, scopes):
            deliver(target, scopes)
            put(self.root / FILES[0], fixture_files()[FILES[0]])

        with patch.object(release.Delivery, "publish", drift):
            with self.assertRaisesRegex(Stop, "主开发工作区"):
                release.main(args)
        self.assertTrue((self.work / "result.json").is_file())
        self.assertIn("待同步", release.coordinator.next_step(self.work))
        events = list(self.fake.events)
        with self.assertRaises(Stop):
            release.main(["sync", "--version", NEW])
        put(self.root / FILES[0], self.fake.history[FINAL][FILES[0]])
        with patch.object(release, "Delivery", side_effect=AssertionError("external delivery")):
            release.main(["sync", "--version", NEW])
        self.assertIn("已同步", release.coordinator.next_step(self.work))
        self.assertEqual(events, self.fake.events)

    def test_sync_preflight_blocks_before_the_first_push(self):
        args = self.prepare()
        events = list(self.fake.events)
        with patch.object(release.sync, "preflight", side_effect=Stop("未对齐")):
            with self.assertRaisesRegex(Stop, "未对齐"):
                release.main(args)
        self.assertEqual(events, self.fake.events)
        self.assertFalse((self.work / "result.json").exists())

    def test_default_and_version_preview_have_no_side_effects(self):
        with patch.object(release, "SPKI", self.root / "public.txt"):
            release.main([])
            release.main(["plan", "--version", NEW])
        self.assertEqual(self.fake.events, [])
        self.assertFalse(self.work.exists())
        self.assertEqual(OLD, local.current_version())

    def test_completed_release_does_not_undo_operator_rollback(self):
        args = self.prepare()
        release.main(args)
        completed = list(self.fake.events)
        put(self.fake.updates / remote.V2, self.fake.before)
        with self.assertRaisesRegex(Stop, "线上 v2 文件不符"):
            release.main(args)
        self.assertEqual(self.fake.events, completed)
        self.assertEqual((self.fake.updates / remote.V2).read_bytes(), self.fake.before)

    def test_cross_project_tokens_do_not_reach_subprocesses(self):
        names = ("PSModulePath", "GH_TOKEN", "GITHUB_TOKEN", "GITHUB RELEASE", "OSS_ACCESS_KEY_ID", "OSS_ACCESS_KEY_SECRET")
        with patch.dict(local.os.environ, dict.fromkeys(names, "synthetic"), clear=True):
            environment = local.environment()
            self.assertFalse(set(names).intersection(environment))
            self.assertEqual(environment["GH_PROMPT_DISABLED"], "1")
            self.assertEqual(local.os.environ["GH_TOKEN"], "synthetic")

    def test_partial_authorization_and_missing_review(self):
        with self.assertRaises(SystemExit):
            release.main(["publish", "--version", NEW])
        with self.assertRaises(SystemExit):
            release.main([s for s in self.args if s != "--approve-local"])
        with self.assertRaises(Stop):
            release.main(["publish", "--version", NEW, "--review", "b" * 64, "--approve", "push"])
        self.assertEqual(self.fake.events, [])

    def test_development_branch_is_blocked(self):
        self.fake.branch = "codex/refactor-business"
        with self.assertRaises(Stop):
            release.main(self.args)
        self.assertFalse(self.work.exists())

    def test_failed_release_test_never_promotes_or_signs(self):
        self.fake.failed_test = "Release"
        with self.assertRaisesRegex(Stop, "未通过"):
            release.main(self.args)
        self.assertFalse((local.DIST / local.setup_name(NEW)).exists())
        self.assertNotIn("package", local.read_json(self.work / "state.json"))
        self.assertNotIn("sign", self.fake.events)
        self.fake.failed_test = None
        release.main(self.args)
        self.assertEqual(self.fake.events.count("inno"), 1)
        self.assertCountEqual(self.fake.test_runs, ["Debug", "Release", "Release"])

    def test_manual_signing_resumes_with_the_same_package(self):
        args = self.args[:-4] + ["--manual-sign"]
        with self.assertRaisesRegex(Stop, "签名等待点"):
            release.main(args)
        put(self.work / "signature.b64", b"ZGVtbw==")
        release.main(args)
        self.assertNotIn("sign", self.fake.events)
        self.assertEqual(self.fake.events.count("inno"), 1)

    def test_default_signing_is_automatic_and_does_not_duplicate_on_resume(self):
        self.args = self.configure_synthetic_signer()
        publish = self.prepare()
        self.assertEqual(self.fake.events, ["identity", "commit", "inno", "commit", "sign"])
        self.assertEqual(local.read_json(self.work / "state.json")["signing"]["mode"], "windows")
        release.main(self.args)
        release.main(publish)
        self.assertEqual(self.fake.events.count("sign"), 1)
        self.assertEqual(self.fake.events.count("identity"), 1)
        self.assertIn("windows", (self.work / "result.md").read_text("utf-8"))

    def test_plan_never_unlocks_and_identity_never_signs(self):
        self.configure_synthetic_signer()
        with patch.object(release, "SPKI", self.root / "public.txt"):
            release.main(["plan", "--version", NEW])
        self.assertEqual(self.fake.events, [])
        release.main(["signer-check"])
        self.assertEqual(self.fake.events, ["identity"])
        self.assertFalse(self.work.exists())

    def test_new_signing_attempt_requires_current_profile_and_identity(self):
        with self.assertRaisesRegex(Stop, "签名组件"):
            release.main(self.args[:-4])
        args = self.configure_synthetic_signer()
        put(local.SIGN_HOME / "FTReleaseSigner.exe", b"unexpected")
        with self.assertRaisesRegex(Stop, "签名器摘要"):
            release.main(args)
        self.configure_synthetic_signer()
        self.fake.sign_failure = "identity"
        with self.assertRaisesRegex(Stop, "公钥核验结果"):
            release.main(args)
        self.assertEqual(self.fake.events, ["identity"])
        self.assertFalse(self.work.exists())

    def test_signing_authority_cannot_change_between_runs(self):
        args = self.configure_synthetic_signer()
        self.fake.failed_test = "Release"
        with self.assertRaisesRegex(Stop, "未通过"):
            release.main(args)
        with self.assertRaisesRegex(Stop, "中途切换"):
            release.main(args + ["--manual-sign"])
        with self.assertRaisesRegex(Stop, "中途切换"):
            release.main(self.args)
        self.assertNotIn("sign", self.fake.events)

    def test_unconfirmed_signing_attempt_cannot_be_replayed(self):
        args = self.configure_synthetic_signer()
        self.fake.sign_failure = "interrupted"
        with self.assertRaisesRegex(Stop, "interrupted"):
            release.main(args)
        self.fake.sign_failure = None
        with self.assertRaisesRegex(Stop, "未确认的签名"):
            release.main(args)
        self.assertEqual(self.fake.events.count("sign"), 1)
        self.assertFalse((self.work / "version.json").exists())

    def test_lost_signature_ack_revalidates_existing_output(self):
        args = self.configure_synthetic_signer()
        self.fake.sign_failure = "ack"
        with self.assertRaisesRegex(Stop, "执行结果不明"):
            release.main(args)
        self.fake.sign_failure = None
        release.main(args)
        self.assertTrue((self.work / "version.json").exists())
        self.assertEqual(self.fake.events.count("sign"), 1)

    def test_signing_environment_is_narrow(self):
        names = ("DOTNET_STARTUP_HOOKS", "DOTNET_ADDITIONAL_DEPS", "GITHUB_TOKEN", "OSS_ACCESS_KEY_SECRET",
                 "COMPLUS_ReadyToRun", "CORECLR_PROFILER", "HTTPS_PROXY", "OTHER_SECRET")
        with patch.dict(local.os.environ, dict.fromkeys((*names, "SYSTEMROOT"), "synthetic"), clear=True):
            self.assertEqual(local.signing_environment(), {"SYSTEMROOT": "synthetic"})

    def test_profile_must_match_project_and_approved_public_identity(self):
        self.configure_synthetic_signer()
        path = local.SIGN_HOME / "signer-v1.json"
        original = local.read_json(path)
        for changed in (dict(original, project=str(self.root / "other")), dict(original, pin="0" * 64)):
            put(path, json_bytes(changed))
            with self.assertRaisesRegex(Stop, "仓库或正式公钥不同"):
                release.main(["signer-check"])
        self.assertEqual(self.fake.events, [])

    def test_signer_replaced_during_packaging_does_not_run(self):
        args = self.configure_synthetic_signer()

        def replace_after_build(*cmd, **kwargs):
            output = self.fake.process(*cmd, **kwargs)
            if "--browser" in cmd:
                put(local.SIGN_HOME / "FTReleaseSigner.exe", b"different")
            return output

        with patch.object(local, "run", replace_after_build):
            with self.assertRaisesRegex(Stop, "签名器摘要"):
                release.main(args)
        self.assertNotIn("sign", self.fake.events)
        self.assertNotIn("sign_started", local.read_json(self.work / "state.json"))

    def test_unregistered_signature_is_never_used_in_automatic_mode(self):
        args = self.configure_synthetic_signer()
        self.fake.failed_test = "Release"
        with self.assertRaisesRegex(Stop, "未通过"):
            release.main(args)
        self.fake.failed_test = None
        put(self.work / "signature.b64", b"unregistered")
        with self.assertRaisesRegex(Stop, "未登记签名"):
            release.main(args)
        self.assertNotIn("sign", self.fake.events)
        self.assertFalse((self.work / "version.json").exists())

    def test_regular_publish_leaves_client_update_to_user(self):
        release.main(self.prepare())
        self.assertIn("manifest", self.fake.events)
        self.assertFalse((self.work / "guest.json").exists())
        self.assertIsNone(local.read_json(self.work / "result.json")["guest"])
        self.assertIn("未附安装实测报告", (self.work / "result.md").read_text("utf-8"))

    def test_explicit_install_report_is_bound_on_resume(self):
        args = self.prepare(guest=True)
        release.main(args)
        self.assertTrue(local.read_json(self.work / "result.json")["guest"]["report"])
        (self.work / "guest.json").unlink()
        with self.assertRaises(Stop):
            release.main(args)

    def test_review_digest_and_artifacts_frozen(self):
        args = self.prepare()
        with self.assertRaisesRegex(Stop, "批准的审阅"):
            release.main([arg if i != 4 else "a" * 64 for i, arg in enumerate(args)])
        put(local.Candidate(NEW).setup, b"replaced")
        with self.assertRaisesRegex(Stop, "安装包被替换"):
            release.main(args)
        self.assertNotIn("push", self.fake.events)

    def test_remote_drift_prevents_push(self):
        args = self.prepare()
        put(self.fake.site / "index.html", b"hotfix")
        with self.assertRaisesRegex(Stop, "未审阅"):
            release.main(args)
        self.assertNotIn("push", self.fake.events)

    def test_post_review_changed_trx_with_same_counts_blocks_push(self):
        args = self.prepare()
        log = next(self.work.glob("trx-Release-*/*.trx"))
        put(log, log.read_bytes() + b"\n")
        with self.assertRaisesRegex(Stop, "TRX 测试报告发生变化"):
            release.main(args)
        self.assertNotIn("push", self.fake.events)

    def test_existing_oss_object_with_other_bytes_is_not_overwritten(self):
        args = self.prepare()
        self.fake.oss[local.setup_name(NEW)] = b"conflict"
        with self.assertRaisesRegex(Stop, "wrong object"):
            release.main(args)
        self.assertFalse(self.fake.releases)
        self.assertEqual(self.fake.oss[local.setup_name(NEW)], b"conflict")

    def test_manifest_changed_during_upload_cannot_reach_pages(self):
        args = self.prepare()
        with patch.object(net, "check_site", side_effect=lambda _: put(self.work / "version.json", b"changed")):
            with self.assertRaisesRegex(Stop, "签名清单已变化"):
                release.main(args)
        self.assertNotIn("pages", self.fake.events)
        self.assertNotIn("manifest", self.fake.events)

    def test_site_hotfix_while_waiting_for_pages_prevents_ecs_switch(self):
        args = self.prepare()
        original = net.poll_bytes

        def after_pages(*params):
            original(*params)
            put(self.fake.site / "index.html", b"operator hotfix")

        with patch.object(net, "poll_bytes", side_effect=after_pages):
            with self.assertRaisesRegex(Stop, "切换前官网文件发生变化"):
                release.main(args)
        self.assertIn("pages", self.fake.events)
        self.assertNotIn("manifest", self.fake.events)
        self.assertEqual((self.fake.site / "index.html").read_bytes(), b"operator hotfix")

    def test_ssh_refuses_old_path_traversal_and_unexpected_contents(self):
        for op, name in [("manifest", remote.OLD), ("site", remote.V2), ("site", "../secret"),
                         ("site", "assets/img/icon.png"), ("site", "admin/index.html"), ("site", "deploy/server.py")]:
            with self.assertRaises(ValueError):
                self.fake.ssh("test-ecs", op, {name: {"body": "YQ==", "before": None}})
        with self.assertRaises(ValueError):
            self.fake.ssh("test-ecs", "site", {"index.html": {"body": "YQ==", "before": None}})
        with self.assertRaises(Stop):
            net.check_host("-oProxyCommand=bad")

    def test_wrong_spki_and_duplicate_anchors_are_rejected(self):
        put(self.root / "public.txt", b"YQ==")
        with self.assertRaisesRegex(Stop, "SPKI"):
            release.main(self.args)
        files = fixture_files()
        files[FILES[0]] *= 2
        with self.assertRaisesRegex(Stop, "重复"):
            local.bump(files, OLD, NEW)
        self.assertEqual(self.fake.events, [])

    def test_zero_tests_or_wrong_test_project_fail(self):
        folder = self.root / "trx"
        folder.mkdir()
        with self.assertRaises(Stop):
            local.count_tests(folder)
        trx(folder, name="NotTheExpectedProject")
        with self.assertRaises(Stop):
            local.count_tests(folder)

    def test_wrong_signer_pin_is_rejected_before_commit(self):
        with self.assertRaisesRegex(Stop, "签名程序摘要"):
            release.main(self.args[:-1] + ["1" * 64])
        self.assertEqual(self.fake.events, [])

    def test_guest_record_must_belong_to_this_package(self):
        args = self.prepare(guest=True)
        proof = local.read_json(self.work / "guest.json")
        for item in (dict(proof, setupSha256="0" * 64), dict(proof, report="../notes.txt"),
                     dict(proof, checks=dict(proof["checks"], cancel_keeps_old=False))):
            put(self.work / "guest.json", json_bytes(item))
            with self.assertRaises(Stop):
                release.main(args)
        self.assertNotIn("push", self.fake.events)

    def test_drift_in_updates_main_blocks_push_even_when_blob_matches(self):
        args = self.prepare()
        self.fake.upstream = "f" * 40
        with self.assertRaisesRegex(Stop, "更新仓基线"):
            release.main(args)
        self.assertNotIn("push", self.fake.events)

    def test_draft_asset_with_wrong_digest_stays_private(self):
        args = self.prepare()
        self.fake.fail_upload_ack = True
        with self.assertRaisesRegex(Stop, "lost upload"):
            release.main(args)
        self.fake.releases[SOURCE]["assets"][0]["digest"] = "sha256:" + "7" * 64
        with self.assertRaisesRegex(Stop, "附件"):
            release.main(args)
        self.assertFalse(self.fake.published)
        self.assertEqual(self.fake.events.count("asset:" + SOURCE), 1)

    def test_server_checks_entire_batch_before_first_replacement(self):
        prior = self.fake.site.joinpath("index.html").read_bytes()
        changes = {"index.html": {"before": digest(prior), "body": net.encode(b"new")},
                   "favicon.ico": {"before": "changed", "body": net.encode(b"ico2")}}
        with self.assertRaisesRegex(ValueError, "unreviewed change"):
            self.fake.ssh("test-ecs", "site", changes)
        self.assertEqual(prior, (self.fake.site / "index.html").read_bytes())


if __name__ == "__main__":
    unittest.main()
