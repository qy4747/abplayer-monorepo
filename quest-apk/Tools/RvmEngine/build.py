"""Builds native LiteRT RVM portrait matting engine (libabplayer_rvm.so)
and runs host unit tests for RGBA packing, alpha decoding, recurrent slot classification,
and async lifecycle error handling."""
from __future__ import annotations

import os
import subprocess
import sys
import tempfile
from pathlib import Path

ROOT = Path(__file__).resolve().parent
PROJECT = ROOT.parents[1]
LITERT_INC = PROJECT / "Tools/DepthEngine/third_party"

ANDROID_OUT = PROJECT / "Assets/Plugins/Android/libabplayer_rvm.so"
TEST_EXE = Path(tempfile.gettempdir()) / "abplayer_rvm_engine_test.exe"

NDK_CLANG = Path(
    os.environ.get(
        "ABPLAYER_NDK_CLANG",
        r"D:\AndroidToolchain\android-sdk\ndk\28.2.13676358\toolchains\llvm\prebuilt\windows-x86_64\bin\aarch64-linux-android29-clang++.cmd",
    )
)
MINGW_GXX = Path(os.environ.get("ABPLAYER_MINGW_GXX", r"C:\msys64\mingw64\bin\g++.exe"))


def run(cmd: list[str], cwd: Path | None = None):
    print("+", " ".join(str(c) for c in cmd))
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
        "-Wno-macro-redefined",
        "-shared",
        "-static-libstdc++",
        f"-I{ROOT}",
        f"-I{LITERT_INC}",
        ROOT / "RvmEngine.cpp",
        "-llog",
        "-ldl",
        "-lm",
        "-Wl,--no-undefined,--exclude-libs,ALL,--build-id=sha1,-z,max-page-size=16384,-soname,libabplayer_rvm.so,-s",
        "-o",
        ANDROID_OUT,
    ]
    run(cmd)
    llvm_strip = NDK_CLANG.parent / ("llvm-strip" + (".exe" if os.name == "nt" else ""))
    if llvm_strip.exists():
        run([llvm_strip, "--strip-unneeded", ANDROID_OUT])
    print(f"Built Android ARM64 RVM library: {ANDROID_OUT} ({ANDROID_OUT.stat().st_size:,} bytes)")


def build_and_run_tests():
    if not MINGW_GXX.exists():
        raise FileNotFoundError(f"MSYS2 MinGW64 g++ not found: {MINGW_GXX}")
    TEST_EXE.parent.mkdir(parents=True, exist_ok=True)
    cmd = [
        MINGW_GXX,
        "-std=c++17",
        "-O2",
        "-Wall",
        "-Wextra",
        "-Werror",
        "-Wno-attributes",
        "-DABP_RVM_STATIC=1",
        "-static",
        "-static-libgcc",
        "-static-libstdc++",
        f"-I{ROOT}",
        f"-I{LITERT_INC}",
        ROOT / "RvmEngine.cpp",
        ROOT / "tests/rvm_engine_test.cpp",
        "-o",
        TEST_EXE,
    ]
    run(cmd)
    print("+ running abplayer_rvm_engine_test.exe")
    subprocess.check_call([str(TEST_EXE)])


def main():
    args = set(sys.argv[1:])
    do_all = not args or "all" in args
    if do_all or "android" in args:
        build_android()
    if do_all or "test" in args:
        build_and_run_tests()


if __name__ == "__main__":
    main()
