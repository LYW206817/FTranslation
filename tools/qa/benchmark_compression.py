"""以同一份本机诊断载荷比较 Inno 压缩时间与体积，不修改安装器，不运行包。"""
from __future__ import annotations

import base64
from pathlib import Path
import re
import tempfile
from time import perf_counter

from cryptography.hazmat.primitives import serialization
from cryptography.hazmat.primitives.asymmetric import ec

import ft_release_local as local
from ft_release_timing import timed

LEVELS = ("ultra64", "max", "normal")


def diagnostic_script(installer, level):
    local.require(level in LEVELS, "诊断压缩配置不在白名单")
    src = installer.read_text("utf-8-sig")
    local.require("#ifdef FastTranslationLocalDiagnostic" in src and "LOCAL-TEST-DO-NOT-DISTRIBUTE" in src,
                  "诊断包标识缺失")
    src = local.replace_one(src, r"^Compression=lzma2/(?:normal|max|ultra64)$", "Compression=lzma2/" + level)
    src = local.replace_one(src, r"^\[Setup\]$", "[Setup]\nSourceDir=" + str(installer.parent))
    return re.sub(r'^#include "([a-zA-Z0-9]+\.iss)"$', lambda m: '#include "' + str(installer.parent / m[1]) + '"',
                  src, flags=re.MULTILINE)


def compression(work, scratch, payload, version, level):
    folder = scratch / level
    folder.mkdir()
    script = folder / "compare.iss"
    script.write_text(diagnostic_script(local.ROOT / local.FILES[1], level), "utf-8-sig")
    start = perf_counter()
    with timed(work, "Inno 诊断对照 " + level):
        local.run(local.ISCC, "/Qp", "/DFastTranslationLocalDiagnostic", "/DAppPayloadDirectory=" + str(payload),
                  "/O" + str(folder), script, timeout=1800, label="诊断压缩", show=True)
        exe = folder / f"FastTranslation-{version}-Setup-LOCAL-TEST-DO-NOT-DISTRIBUTE.exe"
        local.require(exe.is_file() and exe.stat().st_size > 0, "诊断包缺失")
        result = dict(level=level, size=exe.stat().st_size, sha256=local.file_sha(exe))
    result["seconds"] = round(perf_counter() - start, 3)
    print(level, result["size"], result["seconds"], flush=True)
    return result


def inputs():
    source = local.ROOT
    paths = [*(source / "installer").glob("*.iss"), *(source / "assets/installer").glob("*.png"),
             source / "assets/icon/FastTranslation.ico", source / local.FILES[0]]
    return local.digest(local.json_bytes({p.relative_to(source).as_posix(): local.file_sha(p) for p in paths}))


def main():
    from benchmark_release import diagnostic_payload
    base = local.ROOT / ".agents/qa"
    local.require(base.resolve() == base, "本机演练目录不能重定向")
    base.mkdir(parents=True, exist_ok=True)
    work = Path(tempfile.mkdtemp(dir=base, prefix="ft-compression-"))
    print("本机压缩对照目录", work, flush=True)
    version = local.current_version()
    public = base64.b64encode(ec.generate_private_key(ec.SECP256R1()).public_key().public_bytes(
        serialization.Encoding.DER, serialization.PublicFormat.SubjectPublicKeyInfo)).decode("ascii")
    with tempfile.TemporaryDirectory(dir=work, prefix="scratch-") as folder:
        scratch = Path(folder)
        payload, inventory = diagnostic_payload(work, scratch, public)
        before = inputs()
        results = []
        for level in LEVELS:
            result = compression(work, scratch, payload, version, level)
            local.require(before == inputs() and inventory == local.inventory(payload),
                          "安装器或载荷已变化，不能比较本轮成绩")
            results.append(result)
    report = dict(mode="local-diagnostic", payload=local.digest(inventory), inputs=before, results=results)
    local.save(work / "comparison.json", local.json_bytes(report))
    print("同载荷对照完成", work / "comparison.json")


if __name__ == "__main__":
    main()
