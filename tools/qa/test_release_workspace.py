"""发版工作区、官网两代模板、离线主机选择测试。"""
from contextlib import redirect_stdout
from io import StringIO
from pathlib import Path
import tempfile
from types import SimpleNamespace
import unittest
from unittest.mock import patch

import ft_release_local as local
import ft_release_site as site
import ft_release_workspace as workspace
import release


class WorkspaceTests(unittest.TestCase):
    def setUp(self):
        self.root = Path(self.enterContext(tempfile.TemporaryDirectory())).resolve()
        self.enterContext(patch.object(local, "ROOT", self.root))
        self.enterContext(patch.object(local, "run", side_effect=AssertionError("blocked command")))
        self.enterContext(redirect_stdout(StringIO()))
        self.version = "2.0.9"
        self.tree = self.root / ".agents/qa/release-sample"
        for root in [self.root, self.tree]:
            (root / ".git").mkdir(parents=True)
            pin = root / "tools/qa/approved-update-key.sha256"
            pin.parent.mkdir(parents=True)
            pin.write_text("a" * 64)
        self.folder = self.root / "publish/release-2.0.9"
        self.folder.mkdir(parents=True)
        review = local.json_bytes({"host": "test-ecs"})
        (self.folder / "review-live-site.json").write_bytes(review)
        (self.folder / "version.json").write_bytes(b"sample")
        common = dict(version=self.version, package={"size": 51}, manifest=local.digest(b"sample"))
        self.result = dict(common, source="a" * 40, review=local.digest(review))
        (self.folder / "state.json").write_bytes(local.json_bytes(dict(common, final=self.result["source"])))
        (self.folder / "result.json").write_bytes(local.json_bytes(self.result))
        (self.root / "Directory.Build.props").write_text("<Version>2.0.8</Version>")

    def test_host_is_only_from_verified_review_or_explicit_config(self):
        self.assertEqual(workspace.host_from_project(self.root), "test-ecs")
        (self.folder / "review-live-site.json").write_text("{}")
        with self.assertRaises(local.Stop):
            workspace.host_from_project(self.root)
        (self.root / "publish/release-host.txt").write_text("stable-alias\n")
        self.assertEqual(workspace.host_from_project(self.root), "stable-alias")

    def test_corrupt_baseline_does_not_fall_back_to_developer_version(self):
        self.assertEqual(workspace.completed(self.root), self.result)
        (self.folder / "version.json").write_bytes(b"changed")
        with self.assertRaises(local.Stop):
            workspace.completed(self.root)

    def test_isolated_source_keeps_project_signer_and_lock(self):
        with patch.object(local, "ROOT", self.tree):
            with workspace.project_scope(True):
                self.assertEqual(local.project_root(), self.root)
                self.assertEqual(local.Candidate("2.0.10").work.parent, self.root / "publish")
                self.assertEqual(local.ROOT, self.tree)
            self.assertIsNone(local.CONTROL)
            (self.tree / "tools/qa/approved-update-key.sha256").write_text("b" * 64)
            with self.assertRaises(local.Stop), workspace.project_scope(True):
                self.fail("wrong pin accepted")

    def test_selection_only_copies_reviewed_unchanged_bytes_on_explicit_apply(self):
        path = "src/app/main.cs"
        user_file = self.root / path
        user_file.parent.mkdir(parents=True)
        user_file.write_text("v1")
        selection = self.root / "paths"
        selection.write_text(path)
        args = SimpleNamespace(tree=self.tree.name, selection=selection, apply=None)
        out = StringIO()
        with patch.object(workspace, "clean_baseline", return_value=(self.tree, self.result)), \
                patch.object(local, "run", return_value=path.encode() + b"\0"), redirect_stdout(out):
            workspace.workspace(args)
            self.assertFalse((self.tree / path).exists())
            args.apply = out.getvalue().split("文件审阅摘要 ")[1].splitlines()[0]
            user_file.write_text("v2")
            with self.assertRaises(local.Stop):
                workspace.workspace(args)
            self.assertFalse((self.tree / path).exists())
            user_file.write_text("v1")
            workspace.workspace(args)
            self.assertEqual((self.tree / path).read_text(), "v1")

    def test_windows_generated_objects_and_name_aliases_are_not_selectable(self):
        for path in ("src/app/OBJ/main.cs", "src/app/Bin/main.cs", "src/app/.git/old.cs", "src/app/test./x.cs"):
            source = self.root / path
            source.parent.mkdir(parents=True, exist_ok=True)
            source.write_bytes(b"private data")
            with self.subTest(path=path), self.assertRaises(local.Stop):
                workspace.selected_files(self.root, self.tree, [path], self.version)
        listing = self.root / "reviewed.txt"
        paths = ("src/FastTranslation.App/ReleaseNotes.cs", "installer/FastTranslation.iss")
        aliases = ("src/FastTranslation.App/releasenotes.cs", "installer/fasttranslation.iss")
        for item in (*paths, "src/ignored.cs"):
            target = self.root / item
            target.parent.mkdir(parents=True, exist_ok=True)
            target.write_text('#define AppVersion "2.0.8"', encoding="utf-8")
        listing.write_text("\n".join(paths))
        with patch.object(local, "run", return_value="\0".join(paths).encode()):
            self.assertEqual(workspace.selection(self.root, listing), list(paths))
            changes = workspace.selected_files(self.root, self.tree, paths, self.version)
            self.assertEqual(changes[1][1], b'#define AppVersion "2.0.9"')
            for item in (*aliases, "src/ignored.cs"):
                listing.write_text(item)
                with self.subTest(path=item), self.assertRaises(local.Stop):
                    workspace.selection(self.root, listing)

    def test_binary_differences_are_not_normalized_as_newlines(self):
        path = "site/assets/picture.png"
        for root, data in ((self.root, b"binary\r\n"), (self.tree, b"binary\n")):
            (root / path).parent.mkdir(parents=True)
            (root / path).write_bytes(data)
        self.assertEqual(workspace.selected_files(self.root, self.tree, [path], self.version),
                         [(path, b"binary\r\n", local.digest(b"binary\n"))])

    def test_shared_lock_checks_parent_repository_ignore_and_tracking(self):
        with patch.object(local, "ROOT", self.tree), workspace.project_scope(True):
            with patch.object(local, "git", side_effect=["publish/.ft-release.lock", "publish/record.json"]) as git:
                with self.assertRaisesRegex(local.Stop, "跟踪"):
                    workspace.guard_publish_root()
                self.assertTrue(all(c.args[:2] == ("-C", self.root) for c in git.call_args_list))
            with patch.object(local, "git", return_value=""):
                with self.assertRaisesRegex(local.Stop, "忽略"):
                    workspace.guard_publish_root()

    def test_rejects_private_files_prototypes_and_path_traversal(self):
        for path in ["publish/x.py", "browser-extension/a.js", "server/../x.cs", "src/a/obj/x.cs",
                     "src/x.cs:stream", r"src\secret.cs", "docs/notes.md", "site/assets/track.mp3"]:
            with self.subTest(path=path), self.assertRaises(local.Stop):
                workspace.selected_files(self.root, self.tree, [path], self.version)
        with self.assertRaises(local.Stop):
            workspace.checked_tree(self.root, "../")


class WebsiteTests(unittest.TestCase):
    def setUp(self):
        self.old, self.new = "2.4.0", "2.4.1"
        name = local.setup_name(self.old)
        link = f'<a class="download-option" href="{local.CDN}{name}"'
        self.page = (f'<a href="#download">v{self.old} · 约 53 MB</a>{link}></a>{link}></a>'
                     f'{link} title="{name}"></a><p id="installer-info"><span class="download-filename">{name}</span>'
                     f'v{self.old} · <span class="download-description">约 53 MB</span></p>历史 {self.old}')

    def test_render_keeps_history_and_changes_all_seven_references(self):
        new = site.render(self.page, self.old, self.new, 54_000_001)
        self.assertEqual(new.count(self.new), 7)
        self.assertEqual(new.count("55 MB"), 2)
        self.assertTrue(new.endswith("历史 " + self.old))
        self.assertEqual(site.render(new, self.new, self.old, 53_000_000), self.page)

    def test_mixed_versions_or_anchors_cannot_pass(self):
        for html in [self.page.replace(self.old, self.new, 1), self.page.replace(local.CDN, "/x/", 1),
                     self.page.replace("title=", "data-key="), self.page + self.page]:
            with self.assertRaises(local.Stop):
                site.render(html, self.old, self.new)

    def test_hotfix_or_layout_downgrade_must_stop_before_publication(self):
        data = site.render(self.page, self.old, self.new, 51)
        c = SimpleNamespace(state={"previous": self.old, "package": {"size": 51}}, v=self.new)
        before = {"index.html": self.page.encode()}
        site.check_live_layout(before, {"index.html": data.encode()}, c)
        for invalid in [b"<html>legacy", data.encode() + b"<!--hotfix-->"]:
            with self.assertRaises(local.Stop):
                site.check_live_layout(before, {"index.html": invalid}, c)

    def test_reference_to_unapproved_script_is_rejected(self):
        with self.assertRaises(local.Stop):
            site.Resources('<script src="assets/../../admin/secret.js?v=123456789abc"></script>')
