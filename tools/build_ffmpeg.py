"""Build only the FFmpeg codecs and libraries used by the native audio engine.

Requires MSYS2 UCRT64 GCC and GNU make. The optional --native-only argument
is kept for callers of older build scripts. No Python wheel is modified.
"""
import hashlib
import re
import shlex
import tempfile

import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tarfile
from native_build import compiler as find_compiler

if any(argument != "--native-only" for argument in sys.argv[1:]):
    raise SystemExit("Usage: build_ffmpeg.py [--native-only]")

root = Path(__file__).resolve().parents[1]
build = root / "work/ffmpeg-audio"
build.mkdir(parents=True, exist_ok=True)
vendor = root / "vendor/ffmpeg"
metadata = json.loads((vendor / "source.json").read_text("utf-8"))
version = metadata["version"]
if not re.fullmatch(r"[0-9]+\.[0-9]+(?:\.[0-9]+)?", version):
    raise SystemExit("Invalid FFmpeg version in source.json")
source = vendor / f"ffmpeg-{version}.tar.xz"
digest = hashlib.sha256(source.read_bytes()).hexdigest()
if digest != metadata["sha256"]:
    raise SystemExit("FFmpeg archive does not match the pinned SHA-256")
compiler = find_compiler()
msys = Path(compiler).resolve().parents[2]
bash = msys / "usr/bin/bash.exe"
make = Path(os.environ.get("MAKE") or shutil.which("make") or str(msys / "usr/bin/make.exe"))
if not bash.exists() or not make.exists():
    raise SystemExit("MSYS2 UCRT64 GCC, bash and GNU make are required")


def posix(path):
    value = str(Path(path).resolve()).replace("\\", "/")
    return "/" + value[0].lower() + value[2:] if value[1:3] == ":/" else value


flags = [
    "--disable-everything", "--disable-autodetect", "--disable-programs", "--disable-doc",
    "--disable-debug", "--disable-network", "--disable-static", "--enable-shared", "--disable-x86asm",
    "--disable-pthreads", "--enable-w32threads", "--enable-avcodec", "--disable-avformat", "--disable-avfilter",
    "--disable-avdevice", "--disable-swscale", "--enable-swresample",
    "--enable-decoder=aac,aac_latm,sbc,aptx,aptx_hd",
    "--enable-encoder=sbc", "--enable-parser=aac,aac_latm,sbc",
    "--target-os=mingw32", "--arch=x86_64", "--cc=gcc", "--extra-ldflags=-static-libgcc",
    # Keep the local checkout path out of the redistributable DLLs.
    "--prefix=../install",
]
# A change in the archive, compiler or options invalidates the previous
# objects, even when two releases expose DLLs with the same ABI names.
recipe = {"sha256": digest, "flags": flags, "compiler": hashlib.sha256(Path(compiler).read_bytes()).hexdigest()}
source_tree = build / ("src-" + hashlib.sha256(json.dumps(recipe, sort_keys=True).encode()).hexdigest()[:20])
if not source_tree.is_dir():
    with tempfile.TemporaryDirectory(dir=build) as stage:
        with tarfile.open(source) as archive:
            archive.extractall(stage, filter="data")
        (Path(stage) / f"ffmpeg-{version}").rename(source_tree)
environment = dict(os.environ, MSYSTEM="UCRT64", CHERE_INVOKING="1")
environment["PATH"] = str(msys / "ucrt64/bin") + os.pathsep + str(msys / "usr/bin") + os.pathsep + environment.get("PATH", "")
script = build / "build.sh"
script.write_text("set -eu\nexport PATH=/ucrt64/bin:/usr/bin:$PATH\ncd " + shlex.quote(posix(source_tree)) +
                  "\n./configure " + " ".join(shlex.quote(f) for f in flags) + "\n" + shlex.quote(posix(make)) +
                  f" -j{min(12, os.cpu_count() or 4)}\n" + shlex.quote(posix(make)) + " install\n", "utf-8", newline="\n")
log = build / "build.log"
configuration = build / "configuration.json"
def install_fingerprint():
    prefix = build / "install"
    files = [p for folder in ("bin", "lib", "include") for p in (prefix / folder).rglob("*") if p.is_file()]
    return {p.relative_to(prefix).as_posix(): hashlib.sha256(p.read_bytes()).hexdigest() for p in files}


try:
    cache = json.loads(configuration.read_text("utf-8"))
except (OSError, ValueError):
    cache = None
if (not isinstance(cache, dict) or cache.get("recipe") != recipe or not cache.get("files")
        or cache["files"] != install_fingerprint()):
    configuration.unlink(missing_ok=True)
    with log.open("w", encoding="utf-8") as output:
        result = subprocess.run([str(bash), str(script)], env=environment, stdout=output, stderr=subprocess.STDOUT)
    if result.returncode:
        print(log.read_text("utf-8", errors="replace")[-5000:])
        raise SystemExit(result.returncode)
    configuration.write_text(json.dumps({"recipe": recipe, "files": install_fingerprint()}, sort_keys=True), "utf-8")

assets = root / "bluehead/assets"
for name in ("avcodec-63.dll", "avutil-61.dll", "swresample-7.dll"):
    shutil.copy2(build / "install/bin" / name, assets / name)
shutil.copy2(msys / "ucrt64/bin/libwinpthread-1.dll", assets / "libwinpthread-1.dll")
licenses = root / "licenses/ffmpeg"
licenses.mkdir(parents=True, exist_ok=True)
for name in ("COPYING.LGPLv2.1", "COPYING.LGPLv3", "LICENSE.md"):
    shutil.copy2(source_tree / name, licenses / name)
report = {"version": version, "source_sha256": digest, "patches": [], "configure": flags,
          "libraries": {p.name: hashlib.sha256(p.read_bytes()).hexdigest()
                        for p in assets.glob("*.dll") if p.name in {
                            "avcodec-63.dll", "avutil-61.dll", "swresample-7.dll", "libwinpthread-1.dll"}},
          "scope": "Native audio-only LGPL libraries; no PyAV runtime"}
(build / "build-report.json").write_text(json.dumps(report, indent=2) + "\n", "utf-8")
print(json.dumps(report))
