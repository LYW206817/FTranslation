#!/usr/bin/env python3
"""从阿里云 CDN 实时日志提取匿名安装包传输区间，仅提交到本机管理接口。

默认仅读取标准输入中的 JSON Lines 并报告数量。--sls 查询已配置的日志库；
--apply 才发送。不能用含响应头的 response_size 代替 body_bytes_sent。
"""
import argparse
import collections
import http.client
import json
import logging
import os
from pathlib import Path
import re
import stat
import sys
import time
from urllib.parse import parse_qs, urlsplit
from uuid import UUID


DOMAIN = "pkg.ftranslation.cn"
VERSION = r"(?:0|[1-9]\d{0,2})\.(?:0|[1-9]\d{0,3})\.(?:0|[1-9]\d{0,4})"
PACKAGE = re.compile(r"/dl/FastTranslation-(" + VERSION + r")-Setup\.exe", re.ASCII)
SPAN = re.compile(r"bytes[ =:：]+(\d+)\s*[-~]\s*(\d+)/(\d+)", re.ASCII | re.I)


def parse_package(value):
    version, _, text = value.partition("=")
    if not re.fullmatch(VERSION, version, re.ASCII) or not re.fullmatch(r"[1-9][0-9]{0,9}", text):
        raise ValueError("invalid package")
    size = int(text)
    if size > 4294967296:
        raise ValueError("invalid size")
    return version, size


def transfer(row, sizes):
    if row.get("domain") != DOMAIN or row.get("method") != "GET":
        return None
    path = urlsplit(row["uri"])
    if path.scheme or path.netloc or path.fragment:
        return None
    match = PACKAGE.fullmatch(path.path)
    if not match or match[1] not in sizes:
        return None
    query = path.query or str(row.get("uri_param", "")).lstrip("?")
    tokens = parse_qs(query, max_num_fields=8, keep_blank_values=True).get("ftdl", [])
    if len(tokens) != 1 or not re.fullmatch(r"[0-9a-f-]{36}", tokens[0]):
        return None
    ticket = UUID(tokens[0])
    if not ticket.int or str(ticket) != tokens[0]:
        return None
    size = sizes[match[1]]
    count = str(row.get("body_bytes_sent", ""))
    if not re.fullmatch(r"[1-9][0-9]{0,9}", count) or int(count) > size:
        return None
    count = int(count)
    code = str(row.get("return_code", ""))
    value = str(row.get("sent_http_content_range", "")).strip()
    if code == "200" and value in ("", "-", "None"):
        start = 0
    elif code == "206" and (span := SPAN.fullmatch(value)):
        start, end, total = map(int, span.groups())
        if total != size or end >= size or count > end - start + 1:
            return None
    else:
        return None
    return match[1], {"ticket": str(ticket), "start": start, "bytes": count}


def stream(source):
    for line in source:
        if len(line) > 65536:
            yield None
            continue
        try:
            yield json.loads(line)
        except (UnicodeError, ValueError, RecursionError):
            yield None


SLS_KEYS = ("FT_SLS_ENDPOINT", "FT_SLS_PROJECT", "FT_SLS_LOGSTORE",
            "FT_SLS_ACCESS_KEY_ID", "FT_SLS_ACCESS_KEY_SECRET", "FT_SLS_SECURITY_TOKEN")


def settings(path):
    # 可选部署配置不执行 shell，不接受任意环境变量或管理口令。凭据文件仅 root 可读。
    if path is None:
        return os.environ, []
    with os.fdopen(os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_NONBLOCK), encoding="utf-8-sig") as f:
        info = os.fstat(f.fileno())
        if not stat.S_ISREG(info.st_mode) or info.st_uid != 0 or info.st_mode & 0o077 or info.st_size > 65536:
            raise PermissionError("unsafe settings")
        values = json.load(f)
    packages = values.pop("packages", [])
    if (not isinstance(packages, list) or len(packages) > 128
            or any(not isinstance(p, str) for p in packages)
            or any(k not in SLS_KEYS or not isinstance(v, str) or not v for k, v in values.items())):
        raise ValueError("invalid settings")
    return values, packages


def sls(minutes, values):
    # 仅使用 HTTPS。SDK 从外部运行环境提供，不给主服务引入云账号或依赖。
    logging.disable(logging.CRITICAL)
    from aliyun.log import GetLogsRequest, LogClient
    endpoint = values["FT_SLS_ENDPOINT"]
    if not re.fullmatch(r"[a-z0-9-]+\.log\.aliyuncs\.com", endpoint):
        raise ValueError("invalid SLS endpoint")
    project = values["FT_SLS_PROJECT"]
    store = values["FT_SLS_LOGSTORE"]
    if not all(re.fullmatch(r"[a-z0-9_-]{2,64}", key) for key in (project, store)):
        raise ValueError("invalid SLS identifiers")
    client = LogClient("https://" + endpoint, values["FT_SLS_ACCESS_KEY_ID"],
                       values["FT_SLS_ACCESS_KEY_SECRET"], securityToken=values.get("FT_SLS_SECURITY_TOKEN"))
    finish = int(time.time())
    offset = 0
    while offset < 100000:
        request = GetLogsRequest(project, store, finish - minutes * 60, finish,
                                 query='domain:"pkg.ftranslation.cn" and method:GET',
                                 line=100, offset=offset, reverse=False)
        response = client.get_logs(request)
        if not response.is_completed():
            raise RuntimeError("incomplete query")
        logs = response.get_logs()
        for record in logs:
            yield record.contents
        if len(logs) < 100:
            return
        offset += len(logs)
    raise RuntimeError("query too large")


def submit(batch, token, port):
    # 直连回环，不使用系统代理，不跟随重定向，不显示服务端返回的正文。
    connection = http.client.HTTPConnection("127.0.0.1", port, timeout=12)
    try:
        connection.request("POST", "/api/v1/admin/distribution/cdn", json.dumps(batch).encode(),
                           {"X-Admin-Token": token, "Content-Type": "application/json"})
        response = connection.getresponse()
        if response.status != 200:
            raise RuntimeError("import rejected")
        return json.loads(response.read(8192))["completed"]
    finally:
        connection.close()


def collect(rows, sizes, send):
    groups = collections.defaultdict(list)
    counts = {"rows": 0, "valid": 0, "batches": 0, "newlyCompleted": 0}

    def flush(version):
        if send:
            counts["newlyCompleted"] += send(dict(version=version, size=sizes[version], parts=groups[version]))
        counts["batches"] += 1
        groups[version] = []

    for row in rows:
        counts["rows"] += 1
        try:
            result = transfer(row, sizes) if isinstance(row, dict) else None
        except (TypeError, ValueError, KeyError, AttributeError, OverflowError, UnicodeError):
            continue
        if result:
            version, part = result
            counts["valid"] += 1
            groups[version].append(part)
            if len(groups[version]) >= 200:
                flush(version)
    for version, parts in groups.items():
        if parts:
            flush(version)
    return counts


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--package", action="append", default=[], help="正式包版本=精确字节数，可重复")
    parser.add_argument("--manifest", help="本机已通过发布流程验签的 v2 清单路径")
    parser.add_argument("--sls", action="store_true")
    parser.add_argument("--settings", help="仅限本机 root 读取的 SLS 配置文件")
    parser.add_argument("--minutes", type=int, default=120)
    parser.add_argument("--apply", action="store_true")
    parser.add_argument("--port", type=int, default=5080, help="本机服务端口")
    args = parser.parse_args()
    if args.settings and not args.sls:
        raise ValueError("settings require SLS")
    values, packages = settings(args.settings)
    args.package.extend(packages)
    if args.manifest:
        data = json.loads(Path(args.manifest).read_text(encoding="utf-8-sig"))
        payload = data["payload"]
        if data["schema"] != "fasttranslation.update.v2" or not data.get("signature"):
            raise ValueError("expected published manifest")
        args.package.append(f"{payload['version']}={payload['size']}")
    sizes = {}
    for raw in args.package:
        name, length = parse_package(raw)
        if sizes.setdefault(name, length) != length:
            raise ValueError("inconsistent size")
    if not sizes or not 1 <= args.minutes <= 10080 or not 1 <= args.port <= 65535:
        raise ValueError("invalid options")
    send = None
    if args.apply:
        if args.port != 5080 and not os.environ.get("FT_DOWNLOAD_ADMIN_TOKEN"):
            raise ValueError("custom port requires an explicit test token")
        token = os.environ.get("FT_DOWNLOAD_ADMIN_TOKEN") or os.environ.get("Server__AdminToken")
        if not token:
            config = Path("/opt/fasttranslation/appsettings.Production.json")
            token = json.loads(config.read_text(encoding="utf-8-sig"))["Server"]["AdminToken"]
        if not token:
            raise ValueError("missing token")
        send = lambda batch: submit(batch, token, args.port)
    rows = sls(args.minutes, values) if args.sls else stream(sys.stdin.buffer)
    print(json.dumps(dict(collect(rows, sizes, send), applied=args.apply)))


if __name__ == "__main__":
    try:
        main()
    except Exception as exc:
        print("Import stopped: " + type(exc).__name__ + ". Check settings and retry the same window.", file=sys.stderr)
        sys.exit(1)
