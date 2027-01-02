"""Offline flat SDR interpolation check. Windows, PyOpenGL, NumPy, FFmpeg.

Use high-frame-rate reference shots, e.g. py -3.11 -B vfi_quality.py --before HEAD --step 3 clip.webm
Runs the Java shader strings with RGB textures in place of Android OES. This measures
image quality before the asynchronous scene cut, budget and display decisions.
"""
import argparse
import ast
import atexit
import ctypes as ct
from ctypes import wintypes as wt
from functools import lru_cache
from pathlib import Path
import re
import subprocess

import numpy as np
from OpenGL import GL as gl, WGL
from OpenGL.GL.shaders import compileProgram, compileShader


SOURCE = Path(__file__).resolve().parents[3] / "Assets/Plugins/Android/NativeVideoEnhancePipeline.java"
FLIP = np.diag([1., -1., 1., 1.]).astype("f4")
FLIP[3, 1] = 1.


def shaders(ref=None):
    source = SOURCE.read_text(encoding="utf-8") if not ref else subprocess.check_output(
        ["git", "show", "--end-of-options", f"{ref}:./{SOURCE.name}"], cwd=SOURCE.parent, encoding="utf-8")
    result = {}
    for name in ("LUMA_OES", "SEARCH", "MEDIAN", "SMOOTH", "SYNTH_OES"):
        body = source.split(f"private static final String VFI_{name}_FS =", 1)[1].split('";', 1)[0] + '"'
        result[name] = "".join(ast.literal_eval(line.strip().rstrip(" +")) for line in body.splitlines()
                               if line.strip().startswith('"'))
    return result


def init_gl():
    user = ct.windll.user32
    user.CreateWindowExW.restype = wt.HWND
    user.GetDC.restype, user.GetDC.argtypes = wt.HDC, [wt.HWND]
    window = user.CreateWindowExW(0, "STATIC", "", 0x80000000, 0, 0, 1, 1, None, None, None, None)
    dc = user.GetDC(window)
    fmt = WGL.PIXELFORMATDESCRIPTOR()
    fmt.nSize, fmt.nVersion, fmt.dwFlags, fmt.cColorBits = ct.sizeof(fmt), 1, 0x24, 32
    WGL.SetPixelFormat(dc, WGL.ChoosePixelFormat(dc, ct.byref(fmt)), ct.byref(fmt))
    context = WGL.wglCreateContext(dc)
    WGL.wglMakeCurrent(dc, context)

    @atexit.register
    def close():
        WGL.wglMakeCurrent(0, None)
        WGL.wglDeleteContext(context)
        user.ReleaseDC(wt.HWND(window), wt.HDC(dc))
        user.DestroyWindow(wt.HWND(window))

    gl.glPixelStorei(gl.GL_PACK_ALIGNMENT, 1)
    gl.glPixelStorei(gl.GL_UNPACK_ALIGNMENT, 1)
    gl.glBindVertexArray(gl.glGenVertexArrays(1))
    gl.glBindFramebuffer(gl.GL_FRAMEBUFFER, gl.glGenFramebuffers(1))
    return compileShader("#version 330 core\nout vec2 vUv; void main(){"
                         "vUv=vec2((gl_VertexID<<1)&2,gl_VertexID&2);"
                         "gl_Position=vec4(vUv*2-1,0,1);}", gl.GL_VERTEX_SHADER)


@lru_cache(None)
def program(vs, source):
    fs = re.sub(r"^#(version|extension).*|^precision .*", "", source, flags=re.M)
    fs = fs.replace("// COLOR_TRANSFER", "vec3 toSdr(vec3 c){return c;}\nvec3 toSdrTransfer(vec3 c,float t){return c;}")
    fs = fs.replace("samplerExternalOES", "sampler2D").replace("texture2D(", "texture(").replace("varying vec2", "in vec2")
    if "gl_FragColor" in fs:
        fs = "out vec4 result;\n" + fs.replace("gl_FragColor", "result")
    return compileProgram(vs, compileShader("#version 330 core\n" + fs, gl.GL_FRAGMENT_SHADER), validate=False)


def texture(w, h, fmt=gl.GL_RGBA16F):
    tex = gl.glGenTextures(1)
    gl.glBindTexture(gl.GL_TEXTURE_2D, tex)
    for axis in (gl.GL_TEXTURE_WRAP_S, gl.GL_TEXTURE_WRAP_T):
        gl.glTexParameteri(gl.GL_TEXTURE_2D, axis, gl.GL_CLAMP_TO_EDGE)
    gl.glTexParameteri(gl.GL_TEXTURE_2D, gl.GL_TEXTURE_MAG_FILTER, gl.GL_LINEAR)
    gl.glTexParameteri(gl.GL_TEXTURE_2D, gl.GL_TEXTURE_MIN_FILTER,
                       gl.GL_LINEAR_MIPMAP_NEAREST if fmt == gl.GL_R8 else gl.GL_LINEAR)
    gl.glTexImage2D(gl.GL_TEXTURE_2D, 0, fmt, w, h, 0, gl.GL_RGBA, gl.GL_UNSIGNED_BYTE, None)
    return tex, w, h


def size(t):
    return 1 / t[1], 1 / t[2]


def draw(p, dst, inputs, **values):
    gl.glFramebufferTexture2D(gl.GL_FRAMEBUFFER, gl.GL_COLOR_ATTACHMENT0, gl.GL_TEXTURE_2D, dst[0], 0)
    gl.glViewport(0, 0, dst[1], dst[2])
    gl.glUseProgram(p)
    for unit, (name, tex) in enumerate(inputs.items()):
        gl.glActiveTexture(gl.GL_TEXTURE0 + unit)
        gl.glBindTexture(gl.GL_TEXTURE_2D, tex[0])
        gl.glUniform1i(gl.glGetUniformLocation(p, "u" + name), unit)
    gl.glActiveTexture(gl.GL_TEXTURE0)
    for name, val in values.items():
        loc = gl.glGetUniformLocation(p, "u" + name)
        if isinstance(val, tuple):
            gl.glUniform2f(loc, *val)
        elif isinstance(val, np.ndarray):
            gl.glUniformMatrix4fv(loc, 1, gl.GL_FALSE, val)
        else:
            gl.glUniform1f(loc, val)
    gl.glDrawArrays(gl.GL_TRIANGLES, 0, 3)


class Pipeline:
    def __init__(self, vs, w=1920, h=1080):
        self.vs = vs
        self.rgb = [texture(w, h, gl.GL_RGB8) for _ in range(2)]
        self.out = texture(w, h, gl.GL_RGB10_A2)
        div = 2 if max(w, h) > 960 else 1
        bw, bh = (w // div) & ~1, (h // div) & ~1
        if bw * bh > 660000 or min(bw, bh) < 64:
            raise ValueError("Use SDR frames up to 1920x1080")
        self.luma = [texture(bw, bh, gl.GL_R8) for _ in range(2)]
        self.flow = [texture(bw // 4, bh // 4) for _ in range(2)]
        self.zero = texture(1, 1)
        self.levels = []
        for i in range(5):
            lw, lh = bw >> i, bh >> i
            if min(lw, lh) < 16:
                break
            step = 2 if i else 4
            self.levels.append(((1 / lw, 1 / lh), texture(lw // step, lh // step), texture(lw // step, lh // step)))

    def prepare(self, code, a, b):
        p = {k: program(self.vs, v) for k, v in code.items()}
        for i, frame in enumerate((a, b)):
            tex, w, h = self.rgb[i]
            if frame.shape != (h, w, 3) or frame.dtype != np.uint8:
                raise ValueError("Unexpected RGB input")
            gl.glBindTexture(gl.GL_TEXTURE_2D, tex)
            gl.glTexSubImage2D(gl.GL_TEXTURE_2D, 0, 0, 0, w, h, gl.GL_RGB, gl.GL_UNSIGNED_BYTE, np.ascontiguousarray(frame))
            draw(p["LUMA_OES"], self.luma[i], {"OesTex": self.rgb[i]}, Transform=FLIP, SrcHalfTexel=(.5/w, .5/h))
            gl.glBindTexture(gl.GL_TEXTURE_2D, self.luma[i][0])
            gl.glGenerateMipmap(gl.GL_TEXTURE_2D)
        for i in range(2):
            prev = self.zero
            for j in reversed(range(len(self.levels))):
                pixel, first, second = self.levels[j]
                parent = j < len(self.levels) - 1
                draw(p["SEARCH"], first, {"LumaSrc": self.luma[i], "LumaDst": self.luma[1-i], "PrevFlow": prev},
                     MipLevel=j, LevelTexel=pixel, PrevFlowTexel=size(prev), HasParent=parent,
                     CompactBlock=j >= 2, WideSearch=parent and 1 <= j <= 3, Subpixel=j == 0)
                draw(p["MEDIAN"], second, {"FlowTex": first}, FlowTexel=size(first))
                prev = second
            draw(p["SMOOTH"], self.flow[i], {"FlowTex": prev, "LumaTex": self.luma[i]}, FlowTexel=size(prev))

    def render(self, code, t, strength=0):
        _, w, h = self.out
        draw(program(self.vs, code["SYNTH_OES"]), self.out,
             dict(OesA=self.rgb[0], OesB=self.rgb[1], LumaA=self.luma[0], LumaB=self.luma[1],
                  FlowF=self.flow[0], FlowB=self.flow[1]),
             TransformA=FLIP, TransformB=FLIP, BaseTexel=size(self.luma[0]), SrcTexel=size(self.rgb[0]),
             Phase=t, RcasStrength=strength)
        return np.frombuffer(gl.glReadPixels(0, 0, w, h, gl.GL_RGB, gl.GL_UNSIGNED_BYTE), np.uint8).reshape(h, w, 3)


def samples(path, start, step):
    """Keep eight input intervals with one extra on each side for FFmpeg's motion search."""
    if not path.is_file():
        raise FileNotFoundError(path)
    ff = ["ffmpeg", "-nostdin", "-v", "error"]
    raw = subprocess.check_output(ff + [
        "-ss", str(start), "-protocol_whitelist", "file,pipe", "-i", str(path.resolve()),
        "-vf", "scale=1920:1080:force_original_aspect_ratio=increase:flags=lanczos,crop=1920:1080",
        "-frames:v", str(10*step + 1), "-fps_mode", "passthrough", "-pix_fmt", "yuv420p", "-f", "rawvideo", "pipe:1"])
    frames = np.frombuffer(raw, np.uint8).reshape(-1, 1920 * 1620)
    if len(frames) != 10*step + 1:
        raise ValueError("Not enough reference frames at the requested start time")

    def rgb(data, filters):
        # Normalized timestamps preserve the exact 1/2 or 1/3, 2/3 phases regardless of file FPS.
        out = subprocess.check_output(ff + [
            "-f", "rawvideo", "-pix_fmt", "yuv420p", "-s", "1920x1080", "-framerate", str(60//step),
            "-i", "pipe:0", "-vf", filters + "scale=in_color_matrix=bt709:flags=bilinear",
            "-fps_mode", "passthrough", "-pix_fmt", "rgb24", "-f", "rawvideo", "pipe:1"], input=data)
        return np.frombuffer(out, np.uint8).reshape(-1, 1080, 1920, 3)

    truth = rgb(raw, "")
    baseline = rgb(frames[::step].tobytes(), "minterpolate=fps=60,")
    if len(baseline) <= 9*step or not np.array_equal(baseline[::step], truth[:len(baseline):step]):
        raise ValueError("FFmpeg output not aligned with reference frames")
    return truth, baseline


def score(frame, truth):
    error = np.abs(frame.astype(np.int16) - truth)
    peak = np.maximum(np.maximum(error[:, :, 0], error[:, :, 1]), error[:, :, 2])
    return error.mean(), (peak > 24).mean() * 1000


def evaluate(pipe, variants, truth, baseline, step, strength):
    rows = {label: [] for label in variants}
    if not strength:
        rows["FFmpeg"] = []
    for i in range(step, 9*step, step):
        a, b = truth[i], truth[i+step]
        targets = list(truth[i+1:i+step])
        for j, ref in enumerate(targets, 1):
            if strength:
                # Compare to the actual middle frame sharpened with the same kernel.
                pipe.prepare(variants["current"], ref, ref)
                targets[j-1] = pipe.render(variants["current"], 0, strength)
            else:
                rows["FFmpeg"].append(score(baseline[i+j], ref))
        for label, code in variants.items():
            if i == step and label == "current":
                pipe.prepare(code, a, a)
                np.testing.assert_array_equal(pipe.render(code, .5), a)
            pipe.prepare(code, a, b)
            if i == step:
                np.testing.assert_array_equal(pipe.render(code, 0), a)
                np.testing.assert_array_equal(pipe.render(code, 1), b)
            for j, ref in enumerate(targets, 1):
                rows[label].append(score(pipe.render(code, j / step, strength), ref))
    return {label: np.asarray(values) for label, values in rows.items()}


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("clips", type=Path, nargs="+")
    parser.add_argument("--before", help="Compare the working tree with this Git revision")
    parser.add_argument("--step", type=int, choices=(2, 3), default=2)
    parser.add_argument("--start", type=float, default=0, help="Start time in seconds")
    parser.add_argument("--strength", type=float, default=0, help="Fused RCAS strength (0 disables)")
    args = parser.parse_args()
    if not 0 <= args.strength <= 4 or not 0 <= args.start < float("inf"):
        parser.error("Expected nonnegative start and strength in [0,4]")
    models = {"current": shaders()}
    if args.before:
        models["before"] = shaders(args.before)
    pipeline = Pipeline(init_gl())
    print("clip  variant  frames  RGB_MAE  pixels_over_24_per_1000  worst_frame_MAE")
    for clip in args.clips:
        for name, data in evaluate(pipeline, models, *samples(clip, args.start, args.step),
                                   args.step, args.strength).items():
            mae, bad = data.mean(axis=0)
            print(f"{clip.name}  {name}  {len(data)}  {mae:.4f}  {bad:.4f}  {data[:, 0].max():.4f}")
