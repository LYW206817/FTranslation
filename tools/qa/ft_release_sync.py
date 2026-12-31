"""公网终验与主工作区同步分别验收。仅从本机已核准的隔离仓取回正式提交。"""
from __future__ import annotations

import os
import re

import ft_release_local as local
import ft_release_workspace as workspace
from ft_release_local import Stop, require
from ft_release_site import render


def _location():
    return ("-C", local.project_root()) if local.CONTROL else ()


def _git(*args):
    return local.git(*_location(), *args)


def _head():
    require(not any(os.environ.get(k) for k in ("GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR")),
            "Git 工作区或索引已被环境变量重定向")
    local.check_origin(*_location())
    require(_git("branch", "--show-current") == "master", "主开发工作区未在 master，不自动切换")
    git_dir = local.project_root() / _git("rev-parse", "--absolute-git-dir")
    for name in ("MERGE_HEAD", "CHERRY_PICK_HEAD", "REVERT_HEAD", "rebase-apply", "rebase-merge",
                 "sequencer", "index.lock"):
        require(not (git_dir / name).exists(), "主开发工作区有未完成的 Git 操作")
    return _git("rev-parse", "HEAD")


def _contains(source, head):
    if head == source:
        return True
    try:
        _git("merge-base", "--is-ancestor", source, head)
        return True
    except Stop:
        return False


def _verify_files(record):
    root = local.project_root()
    v, package = record["version"], record["package"]
    paths = [root / name for name in local.FILES]
    require(all(p.resolve() == p and p.is_file() for p in paths), "主开发工作区版本文件缺失或重定向")
    props, installer, readme, site = (p.read_text("utf-8-sig") for p in paths)
    require(re.findall(r"<Version>([^<]+)</Version>", props) == [v], "程序集版本未对齐")
    require(re.findall(r'^#define AppVersion "([^"]+)"$', installer, re.M) == [v], "安装器版本未对齐")
    line = local.package_line(v) + f"共 {package['size']:,} 字节，SHA-256 为 `{package['sha256']}`。"
    require(readme.count(f"当前版本 **{v}**") == 1 and line in readme.splitlines(), "README 版本或安装包摘要未对齐")
    local._replace_download_line(readme, v, v)
    require(render(site, v, v, package["size"]) == site, "官网安装包大小未对齐")


def check_main(record):
    """HEAD 允许包含后续开发提交，不能只凭源码版本相同认定已经合入。"""
    head = _head()
    require(_contains(record["source"], head), "主开发工作区尚未包含正式提交，请先执行 sync")
    _verify_files(record)
    return head


def _prepare_forward(tree, source, before):
    require(not _git("diff", "--cached", "--name-only"), "有已暂存的开发改动，请先核对")
    require(tree, "未找到与本机终验提交一致的隔离仓，请核对正式提交")
    # 只导入指定对象，不移动远端跟踪分支，也不向 GitHub 发起请求。
    _git("-c", "protocol.allow=never", "-c", "protocol.file.allow=always", "fetch",
         "--no-tags", "--no-recurse-submodules", "--no-write-fetch-head", "--no-auto-maintenance", tree, source)
    require(_contains(before, source), "主开发工作区与正式提交已分叉，需单独确认合入方案")
    require(_head() == before, "同步期间主开发工作区发生变化")
    try:
        # Git 只检查两棵提交树和本地文件是否冲突，不修改索引或工作区。
        _git("read-tree", "--dry-run", "-m", "-u", before, source)
    except Stop as exc:
        raise Stop("主开发工作区无法安全快进，请先核对重叠的开发改动") from exc


def preflight(source):
    """隔离仓首次准备和推送前试算回同步，避免打包、公开后才发现分叉或文件冲突。"""
    if not local.CONTROL:
        return
    require(local.git("rev-parse", "HEAD") == source, "隔离仓已偏离审阅提交")
    before = _head()
    if not _contains(source, before):
        _prepare_forward(local.ROOT, source, before)


def _fast_forward(record, before):
    source = record["source"]
    tree = workspace.available_tree(local.project_root(), record)
    _prepare_forward(tree, source, before)
    # 交由 Git 拒绝会覆盖本地文件的快进。禁用自动暂存，保留未跟踪及被忽略的文件。
    try:
        _git("merge", "--ff-only", "--no-autostash", "--no-overwrite-ignore", source)
    except Stop as exc:
        raise Stop("无法安全快进，请核对本地改动、同名文件和 Git 状态") from exc


def sync(v):
    project = local.project_root()
    record = workspace.completed(project)
    require(record and record["version"] == v, "只允许同步本机最新已终验版本")
    try:
        before = _head()
        if not _contains(record["source"], before):
            _fast_forward(record, before)
        head = check_main(record)
    except (Stop, OSError, ValueError, KeyError, TypeError) as exc:
        reason = str(exc) if isinstance(exc, Stop) else "请核对本机记录与版本文件"
        raise Stop(f"{v} 已有终验记录，主开发工作区待同步。{reason}。"
                   f"处理后只需运行 python -B tools/qa/release.py sync --version {v}") from exc
    print(f"主开发工作区已同步 {v}，正式提交 {record['source'][:10]}，master {before[:10]} → {head[:10]}，四处版本与包信息一致")
