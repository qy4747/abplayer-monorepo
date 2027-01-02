"""Draw the shipping picture shaders against synthetic SDR frames using the VFI test GL context."""
import ast

import numpy as np

from vfi_quality import FLIP, SOURCE, draw, gl, init_gl, program, size, texture


def fragment(path, name):
    body = path.read_text(encoding="utf-8").split("private static final String " + name + " =", 1)[1]
    lines = (body.split('";', 1)[0] + '"').splitlines()
    return "".join(ast.literal_eval(s.strip().rstrip(" +")) for s in lines if s.strip().startswith('"'))


def check():
    vs = init_gl()
    flat = (SOURCE.parent / "ABPlayerMedia3~/FlatVideo.frag").read_text(encoding="utf-8")
    shared = flat.split("// BEGIN_PICTURE_SHARPEN")[1].split("// END_PICTURE_SHARPEN")[0]
    flat = flat.replace("vTexCoord", "vUv")
    mesh = fragment(SOURCE.with_name("NativeDepthPipeline.java"), "MESH_FS")
    mesh = mesh.replace("// PICTURE_SHARPEN", shared).replace("vVideoUv", "vUv")
    mesh = mesh.replace("in vec2 vScreenUv;", "").replace("vScreenUv", "vUv")
    prepass = fragment(SOURCE, "SR_PREPASS_OES_FS")
    fast = "#define ABPLAYER_FAST_FLAT\n" + flat
    sgsr = "#define ABPLAYER_ENABLE_INLINE_SGSR\n" + flat
    program(vs, "#define ABPLAYER_ENABLE_CHROMA_KEY\n" + flat)
    w, h = 3840, 2160
    src, dst = texture(w, h, gl.GL_RGBA8), texture(w, h)
    uv = texture(1, 1)
    gl.glTexSubImage2D(gl.GL_TEXTURE_2D, 0, 0, 0, 1, 1, gl.GL_RGBA, gl.GL_FLOAT, np.full(4, .5, np.float32))
    line = np.full(w, 96, dtype=np.uint8)
    line[20:30:2] += 2
    line[100:106] = [99, 106, 120, 136, 150, 157]
    line[106:w//2] = 160
    line[200:220] = 16
    line[220:240] = 235
    line[270:290] = 96
    line[w//2:] = 200
    frame = np.broadcast_to(line[None, :, None], (h, w, 3)).copy()
    gl.glBindTexture(gl.GL_TEXTURE_2D, src[0])
    gl.glTexSubImage2D(gl.GL_TEXTURE_2D, 0, 0, 0, w, h, gl.GL_RGB, gl.GL_UNSIGNED_BYTE, frame)

    def pixels(code, amount, rgb=src, **extra):
        args = dict(Texel=size(src), Transform=FLIP, Saturation=1, SharedMono=1, Transition=1,
                    PictureSharpen=amount, **extra)
        inputs = dict(Texture=src, SrLumaTex=rgb, OesTex=src, VfiRgbTex=src, HeldY=src, HeldUV=uv)
        draw(program(vs, code), dst, inputs, **args)
        data = gl.glReadPixels(0, h//2, w, 1, gl.GL_RGB, gl.GL_FLOAT)
        return np.frombuffer(data, np.float32).reshape(w, 3)[:, 0] * 255

    base, half, full = [pixels(fast, x) for x in (0, .5, 1)]
    assert np.max(abs(base-line)) < .2
    assert np.max(abs(full[:40]-base[:40])) < .2
    assert np.max(abs(full-base)) <= 37.2
    assert np.max(abs(full[216:224]-base[216:224])) < 6
    assert np.max(abs(full[266:274]-base[266:274])) < 4.5
    assert 5 < np.max(abs(half[95:110]-base[95:110])) < np.max(abs(full[95:110]-base[95:110]))
    assert np.max(abs(full[95:110]-base[95:110])) > 10
    for code, args in [(flat, dict(Output=2)), (flat, dict(Output=3)), (mesh, dict(UseVfiRgb=0)),
                        (flat, dict(HeldFrame=1)),
                        (fast, dict(HeldFrame=2, SrMode=3)), (mesh, dict(UseVfiRgb=1))]:
        assert np.max(abs(pixels(code, 1, **args)-full)) < .2
    # Each packed eye ends in a different solid colour. A cross-eye tap would create a seam.
    stereo = pixels(flat, 1, Output=2, Layout=1)
    assert np.max(abs(stereo[w//2-2:w//2+2]-base[w//2-2:w//2+2])) < .2
    # Sharpen the same cached RCAS frame twice, as when dragging the slider on pause.
    cached = texture(w, h, gl.GL_RGBA8)
    draw(program(vs, prepass), cached, dict(OesTex=src), Texel=size(src), Transform=FLIP, Strength=1.36)
    for code, options in [(fast, dict(SrMode=3, rgb=cached)), (sgsr, dict(SrMode=1, SrStrength=1.36))]:
        off, on, reset = [pixels(code, v, **options) for v in (0, 1, 0)]
        assert np.array_equal(off, reset)
        assert np.max(abs(off[95:110]-on[95:110])) > 5
    print("PASS 4K zero, noise gate, strength, stereo seam, scene, panorama, VFI RGB, mesh, RCAS and SGSR")


if __name__ == "__main__":
    check()
