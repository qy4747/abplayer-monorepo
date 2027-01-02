"""Quest RVM AI portrait matting shader (Flat + VR180) regression test on real GL."""
from __future__ import annotations

import math
import numpy as np

from vfi_quality import FLIP, SOURCE, draw, gl, init_gl, program, size, texture


def expected_alpha(raw_m: float, thr: float, soft: float, boost: float, mix_w: float) -> float:
    if mix_w <= 0.0005:
        return 1.0
    lo = max(0.0, min(0.98, thr - soft))
    hi = max(lo + 0.01, min(1.0, thr + soft))
    t = max(0.0, min(1.0, (raw_m - lo) / max(hi - lo, 1e-6)))
    matte = t * t * (3.0 - 2.0 * t)
    if boost > 0.001:
        p = 1.0 - 0.55 * boost
        matte = 0.0 if matte <= 0.0 else (1.0 if matte >= 1.0 else math.pow(matte, p))
    return max(0.0, min(1.0, 1.0 + (matte - 1.0) * mix_w))


def run_test() -> None:
    vs = init_gl()
    flat = (SOURCE.parent / "ABPlayerMedia3~/FlatVideo.frag").read_text(encoding="utf-8").replace("vTexCoord", "vUv")
    rvm_frag = "#define ABPLAYER_ENABLE_RVM 1\n" + flat
    rvm_prog = program(vs, rvm_frag)

    w, h = 16, 16
    src = texture(w, h)
    mask = texture(w, h)
    dst = texture(w, h)
    uv = texture(1, 1)
    gl.glBindTexture(gl.GL_TEXTURE_2D, uv[0])
    gl.glTexSubImage2D(gl.GL_TEXTURE_2D, 0, 0, 0, 1, 1, gl.GL_RGBA, gl.GL_FLOAT, np.full(4, 0.5, np.float32))

    rgb_img = np.zeros((h, w, 4), dtype=np.float32)
    rgb_img[:, :, :3] = [0.78, 0.56, 0.44]
    rgb_img[:, :, 3] = 1.0
    gl.glBindTexture(gl.GL_TEXTURE_2D, src[0])
    gl.glTexSubImage2D(gl.GL_TEXTURE_2D, 0, 0, 0, w, h, gl.GL_RGBA, gl.GL_FLOAT, rgb_img)

    thr, soft, boost = 0.42, 0.16, 0.25

    def render_uniform_mask(raw_m: float, mix_w: float, output_mode: float, layout: float = 0.0) -> np.ndarray:
        m_img = np.full((h, w, 4), raw_m, dtype=np.float32)
        gl.glBindTexture(gl.GL_TEXTURE_2D, mask[0])
        gl.glTexSubImage2D(gl.GL_TEXTURE_2D, 0, 0, 0, w, h, gl.GL_RGBA, gl.GL_FLOAT, m_img)
        gl.glUseProgram(rvm_prog)
        gl.glUniform4f(gl.glGetUniformLocation(rvm_prog, b"uRvmParams"), thr, soft, boost, mix_w)
        draw(
            rvm_prog,
            dst,
            dict(Texture=src, SrLumaTex=src, HeldY=src, HeldUV=uv, RvmMaskTex=mask),
            Texel=size(src),
            Transform=FLIP,
            AspectRatio=16.0 / 9.0,
            Saturation=1.0,
            Output=output_mode,
            Layout=layout,
            PreviewMode=1.0 if output_mode > 0.5 else 0.0,
            PanoZoom=1.0,
            MonoHalf=1.0 if output_mode < 0.5 and layout < 0.5 else 0.0,
            Transition=1.0,
            HdrTransfer=0.0,
            RvmMaskTexel=(1.0 / w, 1.0 / h),
        )
        return np.frombuffer(gl.glReadPixels(0, 0, w, h, gl.GL_RGBA, gl.GL_FLOAT), np.float32).reshape(h, w, 4)

    # 1. Flat mode (uOutput=0, uMonoHalf=1): solid fg, solid bg, mid curve, and mix=0 bypass
    for raw_m, mix_w in [(0.0, 1.0), (1.0, 1.0), (0.42, 1.0), (0.30, 1.0), (0.0, 0.0), (0.0, 0.5)]:
        out = render_uniform_mask(raw_m, mix_w, output_mode=0.0, layout=0.0)
        got = float(out[h // 2, w // 2, 3])
        exp = expected_alpha(raw_m, thr, soft, boost, mix_w)
        assert abs(got - exp) < 0.015, f"Flat raw={raw_m} mix={mix_w}: got={got:.4f} exp={exp:.4f}"

    # 2. VR180 mode (uOutput=1, SBS uLayout=1): center pixel of left eye matches matte curve
    for raw_m, mix_w in [(0.0, 1.0), (1.0, 1.0), (0.42, 1.0), (0.0, 0.0)]:
        out = render_uniform_mask(raw_m, mix_w, output_mode=1.0, layout=1.0)
        got = float(out[h // 2, w // 4, 3])
        exp = expected_alpha(raw_m, thr, soft, boost, mix_w)
        assert abs(got - exp) < 0.015, f"VR180 raw={raw_m} mix={mix_w}: got={got:.4f} exp={exp:.4f}"

    print("PASS rvm_matting_test: FlatVideo.frag ABPLAYER_ENABLE_RVM Flat + VR180 matte curve verified")


if __name__ == "__main__":
    run_test()
