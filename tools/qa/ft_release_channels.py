"""实际发布通道。所有写入只由 release.py 的显式 publish 流程调用。"""
from __future__ import annotations

import base64
from concurrent.futures import ThreadPoolExecutor
import json
from datetime import datetime, timezone
from email.utils import parsedate_to_datetime
from http.client import IncompleteRead
import ssl
import re
import time
import urllib.error
import urllib.request
from ft_release_timing import timed

from ft_release_local import (
    ACCESS, CDN, LEGACY, PIN, PS, QA, ROOT, SITE, SOURCE, STATIC, TOOL, UPDATES,
    Stop, digest, file_sha, git, json_bytes, require, run,
)
from ft_release_ssh import OLD, V2
from ft_release_site import linked_assets

REPOS = (SOURCE, UPDATES)
REFERRER = "https://example.org/"
REVIEW_RE = r"[A-Za-z0-9][A-Za-z0-9._-]{0,126}"


def parallel(keys, operation):
    """只用于相互独立的任务。返回前等待在途请求结束，任何异常都阻止后续阶段。"""
    with ThreadPoolExecutor(max_workers=4) as pool:
        jobs = {key: pool.submit(operation, key) for key in keys}
        try:
            return {key: pending.result() for key, pending in jobs.items()}
        finally:
            for pending in jobs.values():
                pending.cancel()


def read_together(**checks):
    return parallel(checks, lambda name: checks[name]())


def encode(data):
    return base64.b64encode(data).decode("ascii")


def decode(text):
    return base64.b64decode(text, validate=True)


def hash_or_none(data):
    return digest(data) if data is not None else None


def check_host(host):
    require(re.fullmatch(f"(?:{REVIEW_RE}@)?{REVIEW_RE}", host), "只接受已配置的 SSH 别名或 user@host")
    return host


def ssh_exchange(host, op, files):
    """通过 stdin 发送固定程序和严格白名单数据。主机、文件名及内容均不拼进远端命令。"""
    body = encode(json_bytes({"op": op, "files": files}))
    src = (QA / "ft_release_ssh.py").read_bytes() + f"\nrespond('{body}')\n".encode()
    response = run("ssh", "-T", "-oBatchMode=yes", "-oStrictHostKeyChecking=yes", "-oConnectTimeout=12",
                   "-oClearAllForwardings=yes", check_host(host), "python3 -I -", data=src, label=f"ECS {op}")
    result = json.loads(response)
    require(set(result) == set(files), "ECS 返回的文件范围异常")
    return result


def read_ecs(host, names):
    response = ssh_exchange(host, "read", list(names))
    return {n: decode(body) if body is not None else None for n, body in response.items()}


def read_site(host, files, *, manifest=False):
    """同一次 SSH 回读核对源站依赖，不能只看可能仍命中缓存的公网副本。"""
    linked = linked_assets(ROOT / "site", files["index.html"].decode("utf-8"))
    names = [*files, *linked]
    if manifest:
        names.append(V2)
    current = read_ecs(host, names)
    for name, content in linked.items():
        require(current.pop(name) == content, f"官网源站依赖发生变化 {name}")
    return current


def apply_ecs(host, op, before, after):
    require(set(before) == set(after), "ECS 变更清单与审阅范围不符")
    if before == after:
        return
    changes = {n: {"before": hash_or_none(before[n]), "body": encode(data)} for n, data in after.items()}
    result = ssh_exchange(host, op, changes)
    require(result == {n: digest(data) for n, data in after.items()}, "ECS 写后摘要校验失败")


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        return None


def _retry_after(hint):
    try:
        if hint.isascii() and hint.isdigit():
            delay = int(hint)
        else:
            delay = (parsedate_to_datetime(hint) - datetime.now(timezone.utc)).total_seconds()
        return max(0.4, delay) if delay <= 5 else None
    except (TypeError, ValueError, OverflowError):
        return None


def _delay(exc, attempt):
    """只为明确的临时故障退避。限流要求超出短重试窗口时交给用户稍后恢复。"""
    if isinstance(exc, urllib.error.HTTPError):
        if exc.code not in {408, 429, 500, 502, 503, 504}:
            return None
        hint = (exc.headers or {}).get("Retry-After")
        if hint:
            return _retry_after(hint)
    elif isinstance(getattr(exc, "reason", exc), ssl.SSLError) or not isinstance(
            getattr(exc, "reason", exc), (ConnectionError, TimeoutError, IncompleteRead)):
        return None
    return (0.4, 1.2)[attempt]


def _read_failure(url, exc, missing):
    if not isinstance(exc, urllib.error.HTTPError):
        return f"无法读取 {url}"
    exc.close()
    if missing and exc.code == 404:
        return None
    return f"{url} HTTP {exc.code}"


def http(url, *, method="GET", headers=None, status=200, limit=5 * 1024 * 1024, missing=False):
    """只重试同一个只读请求。内容、长度、证书或来源不符时立即停止。"""
    require(method in {"GET", "HEAD"}, "此入口不允许网络写入")
    req = urllib.request.Request(url, headers={"Accept-Encoding": "identity", **(headers or {})}, method=method)
    timeout = 60 if limit > 5 * 1024 * 1024 else 10
    deadline = time.monotonic() + timeout + 8
    for attempt in range(3):
        try:
            left = deadline - time.monotonic()
            require(left > 0, "只读请求已超出重试窗口")
            with urllib.request.build_opener(NoRedirect).open(req, timeout=min(left, timeout)) as response:
                require(response.status == status, f"{url} HTTP {response.status}，预期 {status}")
                body = response.read(limit + 1)
                require(len(body) <= limit, f"响应长度超限 {url}")
                return response.headers, body
        except (OSError, IncompleteRead) as exc:
            message = _read_failure(url, exc, missing)
            if message is None:
                return None, None
            delay = None if attempt == 2 else _delay(exc, attempt)
            if delay is None or time.monotonic() + delay >= deadline:
                raise Stop(message + "，停止本次操作") from exc
            print(f"{message}，仅重试该只读请求（{attempt+1}/2）", flush=True)
            time.sleep(delay)


def poll_bytes(url, before, desired, seconds, confirm=None):
    deadline = time.monotonic() + seconds
    while True:
        # 利用首轮缓存等待时间核对更新仓实际提交。已命中新字节时同样必须核对。
        tick = time.perf_counter()
        _, current = http(url, limit=65536)
        require(current in (before, desired), f"{url} 返回第三种内容，停止")
        if confirm is not None:
            confirm()
            confirm = None
        if current == desired:
            return
        left = deadline - time.monotonic()
        require(left > 0, f"{url} 尚未切换，请回查并续跑，不要再次覆盖")
        time.sleep(min(max(0, 10 - (time.perf_counter() - tick)), left))


def check_download(candidate):
    url = CDN + candidate.name
    size = candidate.state["package"]["size"]
    header, _ = http(url, method="HEAD")
    require(header.get("Content-Length") == str(size), "CDN 安装包长度不符")
    with candidate.setup.open("rb") as f:
        sample = f.read(32)
    for ref in ({}, {"Referer": REFERRER}):
        header, data = http(url, headers={"Range": "bytes=0-31", **ref}, status=206, limit=32)
        require(header.get("Content-Range") == f"bytes 0-31/{size}" and data == sample, "CDN 分段或分享下载不符")
    _, body = http(url, limit=size)
    require(len(body) == size and digest(body) == candidate.state["package"]["sha256"], "CDN 安装包完整摘要不符")


def check_dependencies(files):
    _check_static(linked_assets(ROOT / "site", files["index.html"].decode("utf-8")))


def check_site(files):
    linked = linked_assets(ROOT / "site", files["index.html"].decode("utf-8"))
    _check_static({**files, **linked})


def _check_static(files):
    def check(path):
        data = files[path]
        url = SITE if path == "index.html" else SITE + path + "?v=" + digest(data)[:12]
        headers, body = http(url)
        require(body == data, f"官网内容不同 {path}")
        if path == "index.html":
            policy = headers.get("Content-Security-Policy", "")
            require(STATIC.rstrip("/") in policy, "官网 CSP 未放行图片 CDN")
    parallel(files, check)


def existing_object(path):
    result = run(*PS, ACCESS, "-Action", "Verify", "-File", path, missing=True,
                 timeout=420, label="读取 OSS " + path.name)
    return result is not None


def upload_object(path, candidate=None):
    parts = ["-Action", "Upload", "-File", path]
    if candidate:
        parts += ["-AppDll", candidate.dll, "-Manifest", candidate.signed, "-OtherManifest", candidate.other]
    run(*PS, ACCESS, *parts, timeout=600, label="OSS 新建并回读 " + path.name)


def check_images(images, upload=False):
    def check(key, allow_missing=False):
        sha = images[key]
        url = STATIC + key + "?v=" + sha[:12]
        _, data = http(url, headers={"Referer": SITE}, missing=allow_missing)
        if data is None and allow_missing:
            return False
        require(data is not None and digest(data) == sha, f"CDN 图片不同，禁止覆盖同名对象 {key}")
        return True

    # 先并行核对全部已存在图片，再按顺序补齐明确返回 404 的文件。
    found = parallel(images, lambda key: check(key, upload))
    for key, present in found.items():
        if not present:
            path = ROOT / "site" / key
            require(file_sha(path) == images[key], f"本地图像已变化 {key}")
            if not existing_object(path):
                upload_object(path)
            check(key)
    print(f"官网图片 {len(images)} 个摘要一致")


def api(path, method="GET", body=None, missing=False):
    raw = run("gh", "api", "--hostname", "github.com", "--method", method, path,
              *(("--input", "-") if body is not None else ()), data=json_bytes(body) if body is not None else None,
              label=f"GitHub {method} {path}", missing=missing)
    return json.loads(raw) if raw else None


def ref(repo, name="heads/main", missing=False):
    data = api(f"repos/{repo}/git/ref/{name}", missing=missing)
    if data is None and missing:
        return None
    require(data["ref"] == "refs/" + name and data["object"]["type"] == "commit"
            and re.fullmatch("[0-9a-f]{40}", data["object"]["sha"]), "GitHub 引用目标不明确")
    return data["object"]["sha"]


def content(path):
    require(path in (OLD, V2), "只允许读取更新仓的两个清单")
    obj = api(f"repos/{UPDATES}/contents/{path}?ref=main")
    require(obj["path"] == path and obj["type"] == "file" and obj["encoding"] == "base64", "更新仓文件类型不符合预期")
    data = decode("".join(obj["content"].splitlines()))
    require(len(data) == obj["size"] and 0 < len(data) <= 65536, "更新仓清单大小异常")
    return obj["sha"], data


def write_pages(candidate, sha, reviewed):
    # 始终带上审阅过的 blob SHA，不从报错响应中抓取新 SHA 强行重试。
    require(digest(reviewed) == candidate.state["manifest"], "待写入的 Pages 清单与已审阅版本不符")
    api(f"repos/{UPDATES}/contents/{V2}", "PUT", {
        "branch": "main", "sha": sha, "content": encode(reviewed),
        "message": f"chore(更新): 发布 Fast Translation {candidate.v} 的 v2 清单",
    })


def assert_pages_commit(previous, current):
    info = api(f"repos/{UPDATES}/commits/{current}")
    require([p["sha"] for p in info["parents"]] == [previous]
            and [(x["filename"], x["status"]) for x in info["files"]] == [(V2, "modified")],
            "更新仓 main 有其他变更，停止切换")


def frozen(host):
    old = read_together(repo=lambda: content(OLD), ecs=lambda: read_ecs(host, [OLD])[OLD],
                        site=lambda: http(LEGACY[0], limit=65536)[1], pages=lambda: http(LEGACY[1], limit=65536)[1])
    old_sha, old_gh = old["repo"]
    local = old["ecs"]
    require(local is not None, "ECS 原有清单缺失")
    return {"repo": encode(old_gh), "blob": old_sha, "ecs": encode(local),
            "self": encode(old["site"]), "pages": encode(old["pages"])}


def latest(repo):
    return api(f"repos/{repo}/releases/latest")


def check_repo_identity():
    require(api("user")["login"] == SOURCE.split("/")[0], "当前 gh 账号与既定发布账号不一致")

    def check(repo):
        meta = api(f"repos/{repo}")
        require(meta["full_name"] == repo and meta["default_branch"] == "main" and meta["permissions"]["push"],
                f"{repo} 默认分支或账号权限异常")

    parallel(REPOS, check)


def push_source(candidate, previous):
    current = ref(SOURCE)
    target = candidate.state["final"]
    if current != target:
        require(current == previous, "远程 main 在审阅后被其他人推进")
        git("merge-base", "--is-ancestor", previous, candidate.state["source"])
        run("git", "-c", "push.followTags=false", "push", "--no-follow-tags", "origin",
            f"{target}:refs/heads/main", timeout=300, label="主仓 master 快进推送到 main")
    require(ref(SOURCE) == target, "主仓推送结果未确认")


def release_for(repo, tag):
    # 匿名的 by-tag 接口看不到草稿。用已认证列表查找，候选须是比 latest 更新的版本。
    rows = api(f"repos/{repo}/releases?per_page=100")
    matches = [item for item in rows if item["tag_name"] == tag]
    require(len(matches) <= 1, f"{repo} 同一标签存在多个 Release，停止")
    return matches[0] if matches else None


def release_fields(candidate, target):
    p = candidate.state
    return {"tag_name": "v" + candidate.v, "name": "Fast Translation " + candidate.v, "target_commitish": target,
            "prerelease": False, "body": (
                f"{p['notes']}\n\n[Windows 安装包]({CDN}{candidate.name}) · {p['package']['size']:,} 字节\n\n"
                f"SHA-256  {p['package']['sha256']}\n\nP-256 SPKI SHA-256  {p['pin']}")}


def validate_release(repo, item, expected, candidate, *, allow_empty=False):
    for field, value in expected.items():
        actual = item[field]
        if field == "body":
            actual = actual.replace("\r\n", "\n")
        require(actual == value, f"{repo} 已有 Release 的 {field} 与计划不同")
    assets = item["assets"]
    if allow_empty and not assets and item["draft"]:
        return
    require(len(assets) == 1 and assets[0]["name"] == candidate.name and assets[0]["state"] == "uploaded"
            and assets[0]["size"] == candidate.state["package"]["size"]
            and assets[0]["digest"] == "sha256:" + candidate.state["package"]["sha256"],
            f"{repo} Release 附件不完整或摘要不同，不删除、不覆盖")


def inspect_release(repo, target, candidate):
    expected = release_fields(candidate, target)
    tag = expected["tag_name"]
    found = release_for(repo, tag)
    tag_target = ref(repo, "tags/" + tag, missing=True)
    require(tag_target in (None, target), f"{repo} 的标签指向不同提交")
    if found is None:
        require(tag_target is None, f"{repo} 标签已存在但未看到对应 Release")
    else:
        validate_release(repo, found, expected, candidate, allow_empty=True)
    return found


def stage_release(repo, target, candidate, found):
    expected = release_fields(candidate, target)
    tag = expected["tag_name"]
    if found is None:
        found = api(f"repos/{repo}/releases", "POST", {**expected, "draft": True})
    validate_release(repo, found, expected, candidate, allow_empty=True)
    if not found["assets"]:
        candidate.check_artifacts()
        run("gh", "release", "upload", tag, candidate.setup, "--repo", "github.com/" + repo, timeout=600,
            label=f"给 {repo} 草稿上传同一个安装包")
        found = api(f"repos/{repo}/releases/{found['id']}")
    validate_release(repo, found, expected, candidate)
    return found["id"]


def stage_channels(candidate, targets, images):
    """三路先查冲突再写入。任何一侧失败，等待在途请求结束，绝不公开新草稿。"""
    keys = (*REPOS, "oss")

    def inspect(key):
        if key == "oss":
            return existing_object(candidate.setup)
        return inspect_release(key, targets[key], candidate)

    found = parallel(keys, inspect)

    def stage(key):
        if key == "oss":
            with timed(candidate.work, "OSS 上传与 CDN 回读"):
                if not found[key]:
                    candidate.check_artifacts()
                    upload_object(candidate.setup, candidate)
                check_download(candidate)
                check_images(images, upload=True)
            return None
        with timed(candidate.work, "主仓草稿附件" if key == SOURCE else "更新仓草稿附件"):
            return stage_release(key, targets[key], candidate, found[key])

    staged = parallel(keys, stage)
    return {repo: staged[repo] for repo in REPOS}


def publish_releases(candidate, targets, ids):
    # 两边上传可能相差数分钟，公开前再次成对回读，防止先完成的一侧已经漂移。
    def recheck(repo):
        item = api(f"repos/{repo}/releases/{ids[repo]}")
        validate_release(repo, item, release_fields(candidate, targets[repo]), candidate)
        tag = ref(repo, "tags/v" + candidate.v, missing=True)
        require(tag == targets[repo] or (tag is None and item["draft"]), f"{repo} 标签在上传期间变化")
        if item["draft"]:
            require(ref(repo) == targets[repo], f"{repo} main 已变化，不能公开草稿")
        return item

    parallel(REPOS, recheck)
    for repo, release_id in ids.items():
        if recheck(repo)["draft"]:
            api(f"repos/{repo}/releases/{release_id}", "PATCH", {"draft": False, "make_latest": "true"})
        verify_release(repo, targets[repo], candidate)
    return ids


def verify_release(repo, target, candidate):
    checked = read_together(item=lambda: latest(repo), tag=lambda: ref(repo, "tags/v" + candidate.v))
    item = checked["item"]
    validate_release(repo, item, release_fields(candidate, target), candidate)
    require(not item["draft"] and checked["tag"] == target,
            f"{repo} 最新公开 Release 的标签未指向已核对的提交")
    return item["id"]


def verify_signed(candidate):
    run("dotnet", TOOL, "check-published", candidate.signed, candidate.dll, PIN,
        label="双源字节和签名验证", show=True)
