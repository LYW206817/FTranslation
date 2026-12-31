"""只在临时目录内验证发版回同步，使用真实 Git 和合成的主仓、隔离仓及终验记录。"""
from contextlib import nullcontext, redirect_stdout
from io import StringIO
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import ft_release_local as local
import ft_release_sync as sync
import release
from test_release import NEW, OLD, fixture_files, put


class ReleaseSyncTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory())).resolve()
        self.tree = self.root / ".agents/qa/release-sample"
        self.enterContext(patch.object(local, "ROOT", self.root))
        self.enterContext(patch.object(local, "CONTROL", None))
        self.enterContext(patch.object(release, "ROOT", self.root))
        self.enterContext(patch.object(release, "locked", nullcontext))
        self.enterContext(redirect_stdout(StringIO()))
        # 不继承调用方的工作树、索引、Git 全局配置或远端协议。
        env = {k: v for k, v in os.environ.items() if not k.upper().startswith("GIT_")}
        env.update(GIT_CONFIG_NOSYSTEM="1", GIT_CONFIG_GLOBAL=os.devnull, GIT_ALLOW_PROTOCOL="file",
                   GIT_AUTHOR_NAME="Test", GIT_AUTHOR_EMAIL="test@example.invalid",
                   GIT_COMMITTER_NAME="Test", GIT_COMMITTER_EMAIL="test@example.invalid")
        self.enterContext(patch.dict(os.environ, env, clear=True))
        local.git("init", "-q", "-b", "master")
        local.git("remote", "add", "origin", f"git@github.com:{local.SOURCE}.git")
        put(self.root / ".gitignore", b".agents/\npublish/\n")
        put(self.root / "tools/qa/approved-update-key.sha256", b"a" * 64)
        for name, content in fixture_files().items():
            put(self.root / name, content)
        self.commit(self.root, "base")
        local.git("clone", "-q", "--no-hardlinks", self.root, self.tree)
        package = dict(size=51_234_567, sha256=local.digest(b"synthetic"))
        self.files = local.bump(fixture_files(), OLD, NEW)
        self.files.update(local.metadata(self.files, NEW, **package))
        for name, content in self.files.items():
            put(self.tree / name, content)
        self.commit(self.tree, "release")
        self.final = local.git("-C", self.tree, "rev-parse", "HEAD")
        work = self.root / "publish" / ("release-" + NEW)
        common = dict(version=NEW, package=package, manifest=local.digest(b"manifest"))
        put(work / "version.json", b"manifest")
        put(work / "state.json", local.json_bytes(dict(common, final=self.final)))
        put(work / "result.json", local.json_bytes(dict(common, source=self.final, review="a" * 64)))

    @staticmethod
    def commit(root, message):
        local.git("-C", root, "add", ".")
        local.git("-C", root, "-c", "user.name=Test", "-c", "user.email=test@example.invalid",
                  "commit", "-qm", message)

    def snapshot(self):
        return (local.git("-C", self.root, "rev-parse", "HEAD"), local.git("-C", self.root, "status", "--porcelain"),
                {name: (self.root / name).read_bytes() for name in local.FILES})

    def test_shared_release_fast_forwards_once_and_main_retry_is_idempotent(self):
        before = self.snapshot()
        with patch.object(local, "ROOT", self.tree), patch.object(release, "ROOT", self.tree):
            with release.workspace.project_scope(True):
                sync.preflight(self.final)
            self.assertEqual(self.snapshot(), before)
            release.main(["--shared-project", "sync", "--version", NEW])
        expected = (self.final, "", self.files)
        self.assertEqual(self.snapshot(), expected)
        release.main(["sync", "--version", NEW])
        self.assertEqual(self.snapshot(), expected)

    def assert_stopped_without_changes(self, version=NEW):
        before = self.snapshot()
        with self.assertRaises(local.Stop):
            release.main(["sync", "--version", version])
        self.assertEqual(self.snapshot(), before)

    def test_conflicting_uncommitted_edit_is_preserved(self):
        put(self.root / "README.md", b"unsaved local work")
        before = self.snapshot()
        with patch.object(local, "ROOT", self.tree), release.workspace.project_scope(True):
            with self.assertRaises(local.Stop):
                sync.preflight(self.final)
        self.assertEqual(self.snapshot(), before)
        self.assert_stopped_without_changes()

    def test_divergence_is_not_merged_even_if_paths_are_disjoint(self):
        put(self.root / "feature.txt", b"local feature")
        self.commit(self.root, "local")
        with patch.object(local, "ROOT", self.tree), release.workspace.project_scope(True):
            with self.assertRaisesRegex(local.Stop, "分叉"):
                sync.preflight(self.final)
        self.assert_stopped_without_changes()

    def test_only_latest_verified_version_can_sync(self):
        self.assert_stopped_without_changes(OLD)

    def test_staged_file_and_unrelated_work_are_preserved(self):
        put(self.root / "local.txt", b"development")
        local.git("add", "local.txt")
        self.assert_stopped_without_changes()
        self.assertEqual(local.git("show", ":local.txt"), "development")

    def test_unrelated_work_does_not_block_fast_forward(self):
        pin = self.root / "local.txt"
        put(pin, b"development")
        release.main(["sync", "--version", NEW])
        self.assertEqual(local.git("rev-parse", "HEAD"), self.final)
        self.assertEqual(pin.read_bytes(), b"development")

    def test_windows_version_commit_preserves_other_platforms_in_same_checkout(self):
        head = local.git("rev-parse", "HEAD")
        put(self.root / "mobile/android/widget.kt", b"staged")
        local.git("add", "mobile/android/widget.kt")
        put(self.root / "mobile/android/widget.kt", b"in progress")
        put(self.root / "browser-extension/new.js", b"prototype")
        before = local.git("status", "--porcelain")
        local.clean_master(head)
        c = local.Candidate(NEW)
        c.state = {"assistant": ""}
        c.commit("build", head, local.FILES, lambda files: local.bump(files, OLD, NEW), "version")
        self.assertEqual(local.git("status", "--porcelain"), before)
        self.assertEqual(local.git("show", ":mobile/android/widget.kt"), "staged")
        self.assertEqual((self.root / "mobile/android/widget.kt").read_bytes(), b"in progress")
        self.assertEqual((self.root / "browser-extension/new.js").read_bytes(), b"prototype")
        self.assertEqual(set(local.git("diff", "--name-only", head, "HEAD").splitlines()), set(local.FILES))

    def test_windows_inputs_and_unknown_paths_still_block(self):
        head = local.git("rev-parse", "HEAD")
        for name in ("src/a.cs", "server/a.cs", "site/index.html", "installer/Setup.iss",
                     "tests/a.cs", "Directory.Build.targets", "tools/qa/check.py", "mobile-extra/file"):
            with self.subTest(name=name), patch.object(local, "dirty", return_value=[" M " + name]):
                with self.assertRaises(local.Stop):
                    local.clean_master(head)


if __name__ == "__main__":
    unittest.main()
