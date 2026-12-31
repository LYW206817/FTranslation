"""本机发版记录只用于定位已验收基线。不能代替正式渠道审阅或授权。"""
from __future__ import annotations

from contextlib import contextmanager
from pathlib import Path
import re

import ft_release_local as local
from ft_release_local import Stop, digest, file_sha, json_bytes, read_json, require, version


def completed(project):
    """只信目录名、版本、构建记录、审阅摘要和终验结果彼此一致的本机记录。"""
    publish = project / "publish"
    require(publish.resolve() == publish, "发布记录目录不能重定向")
    versions = []
    for path in publish.glob("release-*/result.json"):
        v = path.parent.name.removeprefix("release-")
        if re.fullmatch(local.SEMVER, v):
            versions.append((version(v), v, path))
    if not versions:
        return None
    _, v, path = max(versions)
    require(path.resolve() == path, "终验记录不可重定向")
    result = read_json(path)
    state = read_json(path.parent / "state.json")
    require(result.get("version") == state.get("version") == v
            and re.fullmatch("[a-f0-9]{40}", result.get("source", ""))
            and result["source"] == state.get("final")
            and result.get("manifest") == state.get("manifest") == file_sha(path.parent / "version.json")
            and result.get("package") == state.get("package")
            and re.fullmatch(local.HEX, result.get("review", "")), "本机最新发布记录不完整，不能猜测下一版本")
    return result


def host_from_project(project):
    """优先用本机固定别名。否则只复用上次已审阅的 SSH 目标，连接仍做严格主机验证。"""
    alias = project / "publish/release-host.txt"
    if alias.exists():
        require(alias.resolve() == alias and alias.stat().st_size <= 260, "本机发布主机配置异常")
        return alias.read_text("utf-8-sig").strip()
    last = completed(project)
    require(last, "没有本机审阅记录，请显式指定 SSH 别名")
    folder = project / "publish" / ("release-" + last["version"])
    for name in ("review.json", "review-live-site.json"):
        path = folder / name
        if path.resolve() == path and path.is_file() and file_sha(path) == last["review"]:
            return read_json(path)["host"]
    raise Stop("未找到与上次终验对应的主机记录，请显式指定 SSH 别名")


def checked_tree(project, name):
    require(re.fullmatch(r"release-[a-zA-Z0-9_-]+", name), "仅允许已批准的隔离发布目录名")
    tree = project / ".agents/qa" / name
    require(tree.resolve() == tree and (tree / ".git").is_dir()
            and (tree / ".git").resolve() == tree / ".git", "隔离目录缺失、重定向或不是独立仓库")
    pin = Path("tools/qa/approved-update-key.sha256")
    for root in (project, tree):
        require((root / pin).resolve() == root / pin, "批准公钥路径异常")
    require((project / pin).read_text("utf-8-sig").strip() == (tree / pin).read_text("utf-8-sig").strip(),
            "主项目与发布目录的批准公钥不同")
    return tree


@contextmanager
def project_scope(shared):
    """显式从已有子仓执行时只共享本机发布记录、锁和签名身份，Git 与构建仍留在子仓。"""
    if not shared:
        yield
        return
    project = local.ROOT.parents[2]
    require(checked_tree(project, local.ROOT.name) == local.ROOT and (project / ".git").is_dir(),
            "共享发布记录只能从主项目下已批准的隔离目录调用")
    require(local.CONTROL is None, "已有发布任务绑定项目")
    local.CONTROL = project
    try:
        yield
    finally:
        local.CONTROL = None


def guard_publish_root():
    """共享时保护真正写入记录的主项目。隔离仓本身仍按公开源码规则单独检查。"""
    where = ("-C", local.project_root()) if local.CONTROL else ()
    lock = "publish/.ft-release.lock"
    require(local.git(*where, "check-ignore", lock) == lock, "publish 必须被项目 Git 忽略")
    require(not local.git(*where, "ls-files", "--", "publish"), "主项目已跟踪发布记录，先核对保护范围")


def available_tree(project, last):
    if not last:
        return None
    for tree in sorted((project / ".agents/qa").glob("release-*")):
        if not (tree / ".git").is_dir():
            continue
        try:
            tree = checked_tree(project, tree.name)
            if local.git("-C", tree, "rev-parse", "HEAD") == last["source"]:
                return tree
        except (Stop, OSError):
            continue
    return None


def clean_baseline(project, name):
    tree = checked_tree(project, name)
    local.check_origin("-C", tree)
    last = completed(project)
    require(last and local.git("-C", tree, "rev-parse", "HEAD") == last["source"]
            and local.git("-C", tree, "branch", "--show-current") == "master"
            and not local.git("-C", tree, "status", "--porcelain"), "隔离目录必须是上次终验的干净 master")
    return tree, last


# 只接受逐文件选择。开发版号和 README 不得覆盖已发布的版本与摘要。
ALLOWED = re.compile(r"(?:(?:src|server|tests)/[\w./-]+\.(?:cs|csproj|xaml|resx)|installer/[\w.-]+\.iss"
                     r"|tools/qa/[\w.-]+\.(?:py|ps1)|site/index\.html|site/assets/(?:centered/|motion/)?"
                     r"[\w-]+\.(?:css|js|webp|png))")


def eligible(name):
    # Windows 目录大小写、尾点、短路径别名不能绕过构建输出和特殊文件的检查。
    return ALLOWED.fullmatch(name) and all(
        part and not part.startswith(".") and not part.endswith(".") and part.casefold() not in ("bin", "obj")
        for part in name.split("/"))


def unchanged(name, before, data):
    if before is None:
        return False
    if name.endswith((".png", ".webp")):
        return before == data
    return before.replace(b"\r\n", b"\n") == data.replace(b"\r\n", b"\n")


def selected_files(project, tree, paths, v):
    from ft_release_site import render
    old = local.current_version()
    entries = {}
    for name in paths:
        require(eligible(name) and name.casefold() not in entries, "清单含未批准的路径或重复项")
        source, target = project / name, tree / name
        require(source.is_file() and source.resolve() == source and target.resolve() == target,
                f"文件缺失或重定向 {name}")
        data = source.read_bytes()
        if name == "site/index.html":
            data = render(data.decode("utf-8"), old, v).encode()
        if name == "installer/FastTranslation.iss":
            data = local.replace_one(data.decode("utf-8"), re.escape(f'#define AppVersion "{old}"'),
                                     f'#define AppVersion "{v}"').encode()
        before = target.read_bytes() if target.is_file() else None
        if not unchanged(name, before, data):
            entries[name.casefold()] = (name, data, digest(before) if before is not None else None)
    return list(entries.values())


def selection(project, path):
    raw = local.run("git", "ls-files", "-z", "--cached", "--others", "--exclude-standard", "--",
                    "src", "server", "tests", "installer", "tools/qa", "site").decode("utf-8")
    available = {name for name in raw.split("\0") if eligible(name) and (project / name).is_file()}
    if not path:
        return sorted(available)
    names = path.read_text("utf-8-sig").splitlines()
    require(len(names) == len({name.casefold() for name in names}), "逐文件清单有重复项")
    require(set(names) <= available, "清单包含缺失、被忽略、大小写不一致或未批准的文件")
    return names


def workspace(args):
    """预览始终只读。明确指定同一份逐文件摘要后才复制，绝不提交、删文件或替换分支。"""
    project = local.ROOT
    if args.tree is None:
        match = available_tree(project, completed(project))
        require(match, "未发现与上次终验一致的隔离仓，不自动创建或同步")
        args.tree = match.name
    tree, last = clean_baseline(project, args.tree)
    paths = selection(project, args.selection)
    entries = selected_files(project, tree, paths, last["version"])
    proposal = {n: (old, digest(data)) for n, data, old in entries}
    review = digest(json_bytes([tree.name, last["source"], proposal]))
    print("发布基线", last["version"], last["source"], "待纳入文件", len(entries))
    for name, (_, sha) in proposal.items():
        print(name, sha[:12])
    print("文件审阅摘要", review)
    from release import draft_notes
    note_file = "src/FastTranslation.App/ReleaseNotes.cs"
    selected = set(proposal)
    if note_file in selected and version(local.current_version()) < version(last["version"]):
        require(not args.apply or local.git("status", "--porcelain", "--", note_file),
                "旧版未编辑公告不能覆盖已发布公告")
        if not local.git("status", "--porcelain", "--", note_file):
            selected.remove(note_file)
            print("公告文件仍为历史文案，已排除草稿引用，发布前需更新。")
    note = (project / note_file).read_text("utf-8-sig") if note_file in selected else ""
    print("公告草稿（需审阅）", draft_notes(selected, [], note) or "未匹配用户可见更新")
    if args.apply is None:
        return
    require(args.selection, "自动发现的差异仅供预览，复制需要明确的逐文件清单")
    require(review == args.apply and entries, "文件清单为空或已变化，禁止复制")
    require(clean_baseline(project, args.tree) == (tree, last), "发布基线已经变化")
    require(selection(project, args.selection) == paths
            and selected_files(project, tree, paths, last["version"]) == entries, "清单文件发生变化")
    for name, data, old in entries:
        path = tree / name
        require(path.resolve() == path and (file_sha(path) if path.exists() else None) == old,
                f"目标文件发生变化 {name}")
        local.save(path, data)
    print("已复制经审核的文件，未提交。请先复核差异并完成源码验收。")
