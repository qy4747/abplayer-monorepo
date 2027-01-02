"""Builds ABPlayer native offline ASR JNI engine (libabplayer_asr.so) for PICO Android ARM64
with 16 KB ELF alignment into Tools/PicoAsr/arm64-v8a/ and runs the C++ host verification test suite."""
from __future__ import annotations

import os
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent
PROJECT = ROOT.parents[1]
SCRIPTS = PROJECT.parent / "scripts"
sys.dont_write_bytecode = True
sys.path.insert(0, str(SCRIPTS))
from export_services import recycle

ANDROID_OUT = PROJECT / "Tools/PicoAsr/arm64-v8a/libabplayer_asr.so"
NDK_CLANG = Path(
    os.environ.get(
        "ABPLAYER_NDK_CLANG",
        r"D:\AndroidToolchain\android-sdk\ndk\28.2.13676358\toolchains\llvm\prebuilt\windows-x86_64\bin\aarch64-linux-android29-clang++.cmd",
    )
)
MINGW_GXX = Path(os.environ.get("ABPLAYER_MINGW_GXX", r"C:\msys64\mingw64\bin\g++.exe"))


def run(cmd: list[str], cwd: Path | None = None):
    print("+", " ".join(str(c) for c in cmd), flush=True)
    subprocess.check_call([str(c) for c in cmd], cwd=str(cwd) if cwd else None)


def build_android():
    if not NDK_CLANG.exists():
        raise FileNotFoundError(f"Android NDK clang++ not found: {NDK_CLANG}")
    ANDROID_OUT.parent.mkdir(parents=True, exist_ok=True)
    cmd = [
        NDK_CLANG,
        "-std=c++17",
        "-O2",
        "-fPIC",
        "-fvisibility=hidden",
        "-fvisibility-inlines-hidden",
        "-fno-exceptions",
        "-fno-rtti",
        "-Wall",
        "-Wextra",
        "-Werror",
        "-shared",
        "-static-libstdc++",
        f"-I{ROOT}",
        ROOT / "NativeAsrEngine.cpp",
        "-llog",
        "-ldl",
        "-lm",
        "-Wl,--no-undefined,--exclude-libs,ALL,--build-id=sha1,-z,max-page-size=16384,-soname,libabplayer_asr.so,-s",
        "-o",
        ANDROID_OUT,
    ]
    run(cmd)
    llvm_strip = NDK_CLANG.parent / ("llvm-strip" + (".exe" if os.name == "nt" else ""))
    if llvm_strip.exists():
        run([llvm_strip, "--strip-unneeded", ANDROID_OUT])
    print(f"Built PICO ARM64 ASR plugin: {ANDROID_OUT} ({ANDROID_OUT.stat().st_size:,} bytes)")


def run_host_tests():
    if not MINGW_GXX.exists():
        raise FileNotFoundError(f"MSYS2 MinGW64 g++ not found: {MINGW_GXX}")
    work = Path(tempfile.mkdtemp(prefix="abp-asr-test-", dir=os.getenv("ABPLAYER_VERIFY_SCRATCH")))
    exe = work / "native_asr_engine_test.exe"
    try:
        cmd = [
            MINGW_GXX,
            "-std=c++17",
            "-O2",
            "-fno-exceptions",
            "-fno-rtti",
            "-Wall",
            "-Wextra",
            "-Werror",
            f"-I{ROOT}",
            ROOT / "NativeAsrEngine.cpp",
            ROOT / "tests/NativeAsrEngineTest.cpp",
            "-lm",
            "-o",
            exe,
        ]
        run(cmd)
        run([exe])
    finally:
        recycle(work)


def main():
    mode = sys.argv[1] if len(sys.argv) > 1 else "all"
    if mode in ("android", "all"):
        build_android()
    if mode in ("test", "all"):
        run_host_tests()


if __name__ == "__main__":
    main()
