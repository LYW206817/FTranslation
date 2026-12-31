"""从 SSH 标准输入执行的官网文件操作。没有任意远程路径、删除、重载或服务管理入口。"""
import base64
import hashlib
import json
import os
from pathlib import Path
import re
import tempfile
from contextlib import contextmanager

SITE_ROOT = Path("/var/www/fasttranslation")
UPDATE_ROOT = Path("/var/www/fasttranslation-updates")
OLD = "version.json"
V2 = "v2/version.json"
STATIC_FILE = r"(?:index\.html|favicon\.ico|robots\.txt|assets/site(?:-[a-z0-9-]+)?\.(?:js|css))"


# 新版额外脚本与样式只开放源站回读，部署入口仍使用原有更窄的白名单。
READ_ASSET = r"assets/(?:(?:centered|motion)/)?[a-z][a-z0-9-]*\.(?:js|css)"


def checked_path(site, updates, name, *, reading=False):
    if name in (OLD, V2):
        root = updates
    elif re.fullmatch(STATIC_FILE, name) or (reading and re.fullmatch(READ_ASSET, name)):
        root = site
    else:
        raise ValueError("unapproved file")
    path = root / name
    if path.resolve() != path or not path.parent.is_dir() or (path.exists() and not path.is_file()):
        raise ValueError("unexpected location or file type")
    return path


def read_blob(path):
    if not path.exists():
        return None
    if path.stat().st_size > 5 * 1024 * 1024:
        raise ValueError("file too large")
    return path.read_bytes()


def fingerprint(data):
    return hashlib.sha256(data).hexdigest() if data is not None else None


def put(path, before, data):
    # 同一文件系统原子替换，先写资源再切首页。不在服务器上保留旧站副本。
    with tempfile.NamedTemporaryFile(dir=path.parent, prefix=".ft-release-", delete=False) as stream:
        tmp = Path(stream.name)
        try:
            stream.write(data)
            stream.flush()
            os.fsync(stream.fileno())
        except BaseException:
            stream.close()
            tmp.unlink()
            raise
    try:
        if fingerprint(read_blob(path)) != before:
            raise ValueError("changed since review")
        os.chmod(tmp, 0o644)
        os.replace(tmp, path)
    finally:
        if tmp.exists():
            tmp.unlink()


@contextmanager
def writer_lock(root):
    # ECS 上互斥，Windows 的离线单元测试只使用临时目录。
    if os.name != "posix":
        yield
        return
    import fcntl
    fd = os.open(root, os.O_RDONLY | os.O_DIRECTORY)
    try:
        fcntl.flock(fd, fcntl.LOCK_EX | fcntl.LOCK_NB)
        yield
    finally:
        os.close(fd)


def exchange(request, site=SITE_ROOT, updates=UPDATE_ROOT):
    op, files = request["op"], request["files"]
    if not files or len(files) > 64 or op not in ("read", "site", "manifest"):
        raise ValueError("invalid operation")
    paths = {name: checked_path(site, updates, name, reading=op == "read") for name in files}
    if op == "read":
        result = {}
        for name, path in paths.items():
            blob = read_blob(path)
            result[name] = base64.b64encode(blob).decode() if blob is not None else None
        return result
    if (op == "manifest" and set(paths) != {V2}) or (op == "site" and {OLD, V2}.intersection(paths)):
        raise ValueError("channel mismatch")
    targets = {name: base64.b64decode(item["body"], validate=True) for name, item in files.items()}
    with writer_lock(updates if op == "manifest" else site):
        current = {name: fingerprint(read_blob(p)) for name, p in paths.items()}
        for name, data in targets.items():
            if not data or len(data) > 5 * 1024 * 1024 or current[name] not in (files[name]["before"], fingerprint(data)):
                raise ValueError("unreviewed change")
        for name in sorted(paths, key=lambda n: (n == "index.html", n)):
            if current[name] != fingerprint(targets[name]):
                put(paths[name], current[name], targets[name])
        return {name: fingerprint(read_blob(path)) for name, path in paths.items()}


def respond(encoded):
    request = json.loads(base64.b64decode(encoded, validate=True))
    print(json.dumps(exchange(request)))
