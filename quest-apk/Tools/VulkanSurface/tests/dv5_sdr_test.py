"""Quest DV5 (ICtCp PQ -> 8-bit SDR BT.709) shader + Java classifier regression test."""
from __future__ import annotations

import math
import os
import subprocess
import sys
import tempfile
from pathlib import Path

import numpy as np

from vfi_quality import FLIP, SOURCE, draw, gl, init_gl, program, size, texture

REPO_ROOT = Path(__file__).resolve().parents[4]
sys.path.insert(0, str(REPO_ROOT / "scripts"))
from export_services import recycle


def pq_oetf(linear01: np.ndarray) -> np.ndarray:
    c = np.clip(linear01, 0.0, 1.0)
    lm = np.power(c, 2610.0 / 16384.0)
    return np.power((0.8359375 + 18.8515625 * lm) / (1.0 + 18.6875 * lm), 2523.0 / 32.0)


def bt2020_linear_to_ictcp(rgb2020_lin01: np.ndarray) -> tuple[float, float, float]:
    # ITU-R BT.2100-2 Table 7 forward: linear BT.2020 -> LMS -> PQ L'M'S' -> ICtCp
    m_lms = np.array([
        [1688.0, 2146.0, 262.0],
        [683.0, 2951.0, 462.0],
        [99.0, 309.0, 3688.0],
    ], dtype=np.float64) / 4096.0
    lms_pq = pq_oetf(m_lms @ rgb2020_lin01)
    m_ictcp = np.array([
        [0.5, 0.5, 0.0],
        [1.61376953125, -3.323486328125, 1.709716796875],
        [4.378173828125, -4.24560546875, -0.132568359375],
    ], dtype=np.float64)
    i_val, ct_val, cp_val = m_ictcp @ lms_pq
    return float(i_val), float(ct_val), float(cp_val)


def ictcp_as_oes_rgb(i_val: float, ct_val: float, cp_val: float, mode: int) -> np.ndarray:
    # Simulate GPU OES sampler misinterpreting (I, Ct, Cp) as YCbCr under BT.2020 NCL (mode 1) or BT.709 (mode 2).
    if mode == 0:
        return np.array([i_val, ct_val + 0.5, cp_val + 0.5], dtype=np.float32)
    if mode == 1:
        r = i_val + 1.4746 * cp_val
        b = i_val + 1.8814 * ct_val
        g = (i_val - 0.2627 * r - 0.0593 * b) / 0.6780
        return np.array([r, g, b], dtype=np.float32)
    r = i_val + 1.5748 * cp_val
    b = i_val + 1.8556 * ct_val
    g = (i_val - 0.2126 * r - 0.0722 * b) / 0.7152
    return np.array([r, g, b], dtype=np.float32)


def expected_sdr_bt709(rgb2020_lin01: np.ndarray) -> np.ndarray:
    lin_ref = rgb2020_lin01 * (10000.0 / 203.0)
    m709 = np.array([
        [1.660491, -0.587641, -0.072850],
        [-0.124550, 1.132900, -0.008350],
        [-0.018151, -0.100579, 1.118730],
    ], dtype=np.float64)
    rgb = m709 @ lin_ref
    y = float(np.dot(lin_ref, [0.2627, 0.6780, 0.0593]))
    mapped = y if y < 0.6 else 1.0 - 0.16 / (y - 0.2)
    rgb = np.clip(rgb * (mapped / max(y, 1e-6)), 0.0, 1.0)
    return np.where(rgb < 0.0031308, 12.92 * rgb, 1.055 * np.power(rgb, 1.0 / 2.4) - 0.055)


def test_shader() -> None:
    vs = init_gl()
    flat = (SOURCE.parent / "ABPlayerMedia3~/FlatVideo.frag").read_text(encoding="utf-8").replace("vTexCoord", "vUv")
    dv5_frag = "#define ABPLAYER_ENABLE_DV5 1\n" + flat
    dv5_chroma_frag = "#define ABPLAYER_ENABLE_DV5 1\n#define ABPLAYER_ENABLE_CHROMA_KEY 1\n" + flat
    dv5_prog = program(vs, dv5_frag)
    program(vs, dv5_chroma_frag)

    src = texture(8, 8, gl.GL_RGBA16F)
    dst = texture(8, 8)
    uv = texture(1, 1)
    gl.glTexSubImage2D(gl.GL_TEXTURE_2D, 0, 0, 0, 1, 1, gl.GL_RGBA, gl.GL_FLOAT, np.full(4, 0.5, np.float32))

    # Reference 100-nit mid-gray, warm skin-like tone, and saturated blue in linear BT.2020 (normalized to 10000 nits)
    samples = [
        ("neutral_gray", np.array([0.008, 0.008, 0.008], dtype=np.float64)),
        ("warm_tone", np.array([0.012, 0.007, 0.004], dtype=np.float64)),
        ("cool_blue", np.array([0.003, 0.006, 0.014], dtype=np.float64)),
    ]
    for mode in (0, 1, 2):
        for name, lin2020 in samples:
            i_val, ct_val, cp_val = bt2020_linear_to_ictcp(lin2020)
            oes = ictcp_as_oes_rgb(i_val, ct_val, cp_val, mode)
            # Only test in-range [0,1] OES RGB pixels (as produced by 8/10-bit fixed-point OES textures)
            if np.any(oes < 0.0) or np.any(oes > 1.0):
                continue
            buf = np.broadcast_to(np.append(oes, 1.0).astype(np.float32), (8, 8, 4)).copy()
            gl.glBindTexture(gl.GL_TEXTURE_2D, src[0])
            gl.glTexSubImage2D(gl.GL_TEXTURE_2D, 0, 0, 0, 8, 8, gl.GL_RGBA, gl.GL_FLOAT, buf)
            # Even if uHdrTransfer=1 is mistakenly left non-zero, ABPLAYER_ENABLE_DV5 must NOT double-tonemap!
            draw(dv5_prog, dst, dict(Texture=src, SrLumaTex=src, HeldY=src, HeldUV=uv),
                 Texel=size(src), Transform=FLIP, Saturation=1.0, MonoHalf=1.0, Transition=1.0,
                 HdrTransfer=1.0, Dv5InputMode=float(mode))
            out = np.frombuffer(gl.glReadPixels(4, 4, 1, 1, gl.GL_RGB, gl.GL_FLOAT), np.float32)
            want = expected_sdr_bt709(lin2020)
            err = float(np.max(np.abs(out - want)))
            assert err < 0.006, f"DV5 mode={mode} {name}: got {out} expected {want} (err={err:.4f})"
    print("PASS FlatVideo.frag ABPLAYER_ENABLE_DV5 (+ CHROMA_KEY) ICtCp -> 8-bit SDR BT.709 accuracy & zero double-tonemap")


def test_java_classifier() -> None:
    jdk = REPO_ROOT.parent / ".toolchain/Unity/6000.0.85f2/Editor/Data/PlaybackEngines/AndroidPlayer/OpenJDK/bin"
    android_jar = Path(os.getenv("ANDROID_HOME", r"D:\AndroidToolchain\android-sdk")) / "platforms/android-35/android.jar"
    dc_src = (SOURCE.with_name("DecodeCapabilities.java")).read_text(encoding="utf-8")
    vo_src = (SOURCE.with_name("VideoOutput.java")).read_text(encoding="utf-8")

    # Extract detectDv5InputMode directly from VideoOutput.java so production logic is tested verbatim.
    start = vo_src.index("        static int detectDv5InputMode(")
    end = vo_src.index("        synchronized void retargetRequestedMs(", start)
    detect_method = vo_src[start:end]

    work = Path(tempfile.mkdtemp(prefix="abp-dv5-java-")).resolve()
    try:
        pkg_dir = work / "com/abplayer/xr"
        pkg_dir.mkdir(parents=True)
        (pkg_dir / "DecodeCapabilities.java").write_text(dc_src, encoding="utf-8")
        (pkg_dir / "Dv5ClassifierTest.java").write_text(
            "package com.abplayer.xr;\n"
            "public final class Dv5ClassifierTest {\n"
            "    static final int DS_STANDARD_MASK = 0x3F << 16;\n"
            "    static final int DS_TRANSFER_MASK = 0x1F << 22;\n"
            + detect_method
            + """
    public static void main(String[] args) {
        int std709 = 1 << 16, std2020 = 6 << 16, std601 = 2 << 16;
        int xferPq = 7 << 22, xferHlg = 8 << 22, xferSrgb = 2 << 22;
        int mPq = android.media.MediaFormat.COLOR_TRANSFER_ST2084;
        int mHlg = android.media.MediaFormat.COLOR_TRANSFER_HLG;
        int mSdr = android.media.MediaFormat.COLOR_TRANSFER_SDR_VIDEO;
        int mStd2020 = android.media.MediaFormat.COLOR_STANDARD_BT2020;
        int mStd709 = android.media.MediaFormat.COLOR_STANDARD_BT709;

        assert DecodeCapabilities.isDolbyVisionProfile5Codec("dvhe.05.06");
        assert DecodeCapabilities.isDolbyVisionProfile5Codec("dvh1.05");
        assert !DecodeCapabilities.isDolbyVisionProfile5Codec("dvhe.08.06");
        assert !DecodeCapabilities.isDolbyVisionProfile5Codec("dvhe.050");
        assert DecodeCapabilities.isHardwareDvDecoder("c2.qti.dv.decoder");
        assert !DecodeCapabilities.isHardwareDvDecoder("c2.qti.hevc.decoder");

        // Confirmed non-DV HEVC decoder + PQ + BT.2020 NCL -> mode 1
        assert detectDv5InputMode("video/dolby-vision", "dvhe.05.06", 6, std2020 | xferPq, mStd2020, mPq, "c2.qti.hevc.decoder", mPq) == 1;
        // Confirmed non-DV HEVC decoder + PQ + BT.709 -> mode 2
        assert detectDv5InputMode("video/dolby-vision", "dvh1.05.09", 1, std709 | xferPq, mStd709, mPq, "c2.qti.hevc.decoder", mPq) == 2;
        // Fallback to codecStd when DataSpace standard is UNSPECIFIED (0)
        assert detectDv5InputMode("video/dolby-vision", "dvhe.05.06", 6, xferPq, mStd2020, mPq, "c2.qti.hevc.decoder", mPq) == 1;
        // Reject dedicated hardware DV decoder (must not double-convert)
        assert detectDv5InputMode("video/dolby-vision", "dvhe.05.06", 6, std2020 | xferPq, mStd2020, mPq, "c2.dolby.vision.decoder", mPq) == -1;
        // Reject pending/empty decoder
        assert detectDv5InputMode("video/dolby-vision", "dvhe.05.06", 6, std2020 | xferPq, mStd2020, mPq, "pending", mPq) == -1;
        // Reject Profile 8 / SDR / HLG / unsupported BT.601 DataSpace standard
        assert detectDv5InputMode("video/dolby-vision", "dvhe.08.06", 6, std2020 | xferPq, mStd2020, mPq, "c2.qti.hevc.decoder", mPq) == -1;
        assert detectDv5InputMode("video/dolby-vision", "dvhe.05.06", 6, std2020 | xferSrgb, mStd2020, mSdr, "c2.qti.hevc.decoder", mPq) == -1;
        assert detectDv5InputMode("video/dolby-vision", "dvhe.05.06", 6, std2020 | xferHlg, mStd2020, mHlg, "c2.qti.hevc.decoder", mPq) == -1;
        assert detectDv5InputMode("video/dolby-vision", "dvhe.05.06", 6, std601 | xferPq, mStd2020, mPq, "c2.qti.hevc.decoder", mPq) == -1;
        System.out.println("PASS DV5 Java codec & DataSpace classifier matrix");
    }
}
""",
            encoding="utf-8",
        )
        subprocess.check_call(
            [str(jdk / "javac.exe"), "-encoding", "UTF-8", "-cp", str(android_jar),
             str(pkg_dir / "DecodeCapabilities.java"), str(pkg_dir / "Dv5ClassifierTest.java")],
            cwd=str(work),
        )
        subprocess.check_call(
            [str(jdk / "java.exe"), "-ea", "-cp", f"{work}{os.pathsep}{android_jar}", "com.abplayer.xr.Dv5ClassifierTest"],
            cwd=str(work),
        )
    finally:
        recycle(work)


if __name__ == "__main__":
    test_shader()
    test_java_classifier()
