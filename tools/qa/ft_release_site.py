"""桌面发版只改已知下载位置。新版官网的脚本和样式由网站独立交付。"""
from __future__ import annotations

import re
from html.parser import HTMLParser

import ft_release_local as local
from ft_release_ssh import READ_ASSET as ASSET

VERSION = r"[0-9]+\.[0-9]+\.[0-9]+"
DOWNLOAD = r"FastTranslation-" + VERSION + r"-Setup\.exe"


class Resources(HTMLParser):
    def __init__(self, html):
        super().__init__()
        self.assets = {}
        self.downloads = []
        self.feed(html)
        self.close()

    def handle_starttag(self, tag, attrs):
        a = dict(attrs)
        url = a.get("src") if tag == "script" else a.get("href") if tag == "link" else ""
        if url and (tag == "script" or a.get("rel") == "stylesheet"):
            match = re.fullmatch(f"({ASSET})" + r"\?v=([a-f0-9]{12})", url)
            local.require(match and match[1] not in self.assets, "网站脚本或样式路径、版本或数量异常")
            self.assets[match[1]] = match[2]
        if tag == "a" and "download-option" in (a.get("class") or "").split():
            self.downloads.append(a.get("href"))


def modern(html):
    return 'id="installer-info"' in html


def render(html, old, new, size=None):
    """旧版一个链接。新版三处链接、文件名、title 和两处版本号必须成套出现。"""
    modern_site = modern(html)
    count = 3 if modern_site else 1
    filename, target = local.setup_name(old), local.setup_name(new)
    resources = Resources(html)
    expected = local.CDN + filename
    if resources.downloads or modern_site:
        local.require(resources.downloads == [expected] * count, "官网安装包链接与版本不一致")
    anchor = f'href="{expected}"'
    local.require(html.count(anchor) == count and html.count(filename) == (5 if modern_site else 2)
                  and len(re.findall(DOWNLOAD, html)) == html.count(filename), "官网安装包锚点缺失或重复")
    html = html.replace(anchor, f'href="{local.CDN}{target}"')
    html = local.replace_one(html, re.escape(f'class="download-filename">{filename}</span>'),
                             f'class="download-filename">{target}</span>')
    if modern_site:
        html = local.replace_one(html, re.escape(f'title="{filename}"'), f'title="{target}"')
        html = local.replace_one(html, re.escape(f'{target}</span>v{old} ·'), f'{target}</span>v{new} ·')
    html = local.replace_one(html, re.escape(f'href="#download">v{old} ·'), f'href="#download">v{new} ·')
    prefixes = (f'href="#download">v{new} · 约 ', 'class="download-description">约 ')
    for prefix in prefixes:
        pattern = re.escape(prefix) + r"[0-9]+ MB"
        local.require(len(re.findall(pattern, html)) == 1, "官网包大小锚点缺失或重复")
        if size is not None:
            html = local.replace_one(html, pattern, f"{prefix}{(size + 999_999) // 1_000_000} MB")
    return html


def check_live_layout(remote, files, candidate):
    before = remote["index.html"].decode("utf-8")
    after = files["index.html"].decode("utf-8")
    if modern(before) or modern(after):
        expected = render(before, candidate.state["previous"], candidate.v, candidate.state["package"]["size"])
        local.require(expected == after and all(remote[n] == data for n, data in files.items() if n != "index.html"),
                      "官网布局或资源与线上不同。桌面发版只允许更新版本、文件名、下载链接和大小")


def read_asset(site, name):
    path = site / name
    local.require(path.resolve() == path and path.is_file(), f"官网资源缺失或被重定向 {name}")
    return path.read_bytes()


def linked_assets(site, html):
    """新版布局 CSS/JS 只读核对。图片、音频和工作区其他资源不交给 SSH 写入。"""
    if not modern(html):
        return {}
    assets = Resources(html).assets
    local.require("assets/site.css" in assets and "assets/centered/site.js" in assets,
                  "缺少新版官网样式或交互脚本")
    linked = {name: read_asset(site, name) for name in assets}
    for name, data in linked.items():
        local.require(local.digest(data)[:12] == assets[name], f"官网资源摘要不符 {name}")
    return linked


def inventory(site):
    local.require(site.resolve() == site, "官网目录不可指向其他位置")
    files = {n: read_asset(site, n) for n in ("favicon.ico", "index.html", "robots.txt")}
    html = files["index.html"].decode("utf-8")
    linked = linked_assets(site, html)
    if not modern(html):
        for p in (site / "assets").iterdir():
            if re.fullmatch(r"site(?:-[a-z0-9-]+)?\.(?:js|css)", p.name):
                files["assets/" + p.name] = read_asset(site, "assets/" + p.name)
    for name, data in files.items():
        if name not in ("index.html", "robots.txt"):
            local.require(f'{name}?v={local.digest(data)[:12]}' in html, f"官网资源缺少正确的版本摘要 {name}")
    images = {}
    for name, data in {**files, **linked}.items():
        if not name.endswith((".html", ".css", ".js")):
            continue
        text = data.decode("utf-8")
        urls = re.findall(re.escape(local.STATIC) + r"(assets/img/[A-Za-z0-9_.-]+)\?v=([a-f0-9]{12})\b", text)
        local.require(len(urls) == text.count("assets/img/"), f"{name} 含未受控的图片地址")
        for path, short in urls:
            if path not in images:
                images[path] = local.digest(read_asset(site, path))
            local.require(short == images[path][:12], f"官网图片版本与文件摘要不符 {path}")
    local.require("assets/img/icon.png" in images, "缺少官网图标或图片")
    return files, images
