"""Build the ZIP for manual installation from the committed extension tree."""
import argparse
import hashlib
import io
import json
from pathlib import Path, PurePosixPath
import re
import subprocess
import tarfile
import zipfile


ROOT = Path(__file__).resolve().parent.parent
RUNTIME = "browser-extension/extension"


def git(*args):
    return subprocess.check_output(["git", "-C", str(ROOT), *args])


def release_files():
    if git("status", "--porcelain", "--", RUNTIME, "LICENSE").strip():
        raise SystemExit("先提交候选扩展及许可证，再生成发布 ZIP。")
    payload = git("archive", "--format=tar", "HEAD", RUNTIME, "LICENSE")
    contents = {}
    with tarfile.open(fileobj=io.BytesIO(payload)) as archive:
        for entry in archive:
            if entry.isdir():
                continue
            if not entry.isfile():
                raise SystemExit(f"发布包不允许文件链接 {entry.name}")
            if entry.name == "LICENSE":
                name = entry.name
            else:
                name = PurePosixPath(entry.name).relative_to(RUNTIME).as_posix()
            if name in contents:
                raise SystemExit(f"重复的发布文件 {name}")
            contents[name] = archive.extractfile(entry).read()
    return contents


def package(output):
    files = release_files()
    manifest = json.loads(files["manifest.json"])
    version = manifest["version"]
    if manifest["manifest_version"] != 3 or not re.fullmatch(r"\d+\.\d+\.\d+", version):
        raise SystemExit("发布包需要合法的 MV3 清单及版本号。")
    output.mkdir(parents=True, exist_ok=True)
    filename = output / f"FastTranslation-Extension-{version}.zip"
    with io.BytesIO() as buffer:
        with zipfile.ZipFile(buffer, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as archive:
            for name, body in sorted(files.items()):
                info = zipfile.ZipInfo(name)
                info.external_attr = 0o100644 << 16
                archive.writestr(info, body, compress_type=zipfile.ZIP_DEFLATED, compresslevel=9)
        payload = buffer.getvalue()
    with zipfile.ZipFile(io.BytesIO(payload)) as archive:
        if archive.testzip() or any(archive.read(name) != body for name, body in files.items()):
            raise SystemExit("ZIP 校验失败。")
    if filename.exists() and filename.read_bytes() != payload:
        raise SystemExit(f"{filename} 已存在且内容不同，请升版本或使用新的验收目录。")
    if not filename.exists():
        with filename.open("xb") as destination:
            destination.write(payload)
    print(json.dumps({
        "file": str(filename),
        "version": version,
        "files": len(files),
        "bytes": len(payload),
        "sha256": hashlib.sha256(payload).hexdigest(),
        "source": git("rev-parse", "HEAD").decode().strip(),
    }, ensure_ascii=False))


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="发布 ZIP 的输出目录")
    package(parser.parse_args().output)
