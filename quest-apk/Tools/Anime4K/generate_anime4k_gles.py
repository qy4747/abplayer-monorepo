#!/usr/bin/env python3
"""
Deterministic generator translating upstream MIT bloc97/Anime4K v4.0.1 mpv GLSL
hook shaders into Adreno-optimized GLES 3.00 es fragment shaders embedded in
Android Java (`Anime4kShaders.java`).

Upstream license: MIT License, Copyright (c) 2019-2021 bloc97
(verbatim copy kept alongside upstream shaders in Tools/Anime4K/upstream/LICENSE).

Key mobile/VR GPU optimizations preserved bit-for-bit semantically:
  1. `precision mediump float;` for CNN math (FP16 ALU = 2x throughput and half
     VGPR pressure on Adreno 740/830), with `highp` UVs and texel steps.
  2. Paired CReLU evaluation per 3x3 offset / 1x1 concat texture: cuts texture
     fetches by 50% (18->9 on 3x3 conv, 14->7 on 1x1 dense concat) while keeping
     only 2 live vec4 values (maximum GPU wave occupancy).
  3. Pointwise `Clamp_Highlights` de-ring pass fused into the final output pass
     (Depth-to-Space when 2x upscaling, or Restore final pass when 1x restore),
     saving an entire 2W x 2H FBO allocation and full-screen bandwidth pass.
"""

from __future__ import annotations

import hashlib
import os
import re
import subprocess
import sys
import tempfile
from dataclasses import dataclass, field
from pathlib import Path
from typing import Dict, List, Optional, Tuple

SCRIPT_DIR = Path(__file__).resolve().parent
UPSTREAM_DIR = SCRIPT_DIR / "upstream"
DEFAULT_OUTPUT = (
    SCRIPT_DIR.parent.parent
    / "Assets"
    / "Plugins"
    / "Android"
    / "Anime4kShaders.java"
)

EXPECTED_SHA256 = {
    "LICENSE": "5bad448b737378e3d0c977ad0d0521fa37ad279a7e76ea9a31d9257eeb6953f5",
    "Anime4K_Clamp_Highlights.glsl": "a2a9bf7fbc1d75d09660ca2e701e4d7fb0cf5457b94da47e1825032fa2b3671a",
    "Anime4K_Restore_CNN_Soft_S.glsl": "9f6867f2ef42786729522d86fe24147cb4ea145418e3974df70496acf52dc392",
    "Anime4K_Restore_CNN_Soft_M.glsl": "a78a2c76898e08e09e442a9628c64208c26e8e15789649b8755223f009794c02",
    "Anime4K_Upscale_CNN_x2_S.glsl": "4c53ec2e287908f7ee7bcb266b0170421626d663576468b7d7dafc62962649a4",
    "Anime4K_Upscale_CNN_x2_M.glsl": "716e02098a68f0d648761f2b96b4dd139e1cb09b174bb369fca3aa34328fff7e",
}

MAT4_GO_RE = re.compile(
    r"^\s*(?:vec4\s+)?result\s*\+?=\s*(mat4\([^)]+\))\s*\*\s*(go_[01])\(([^,]+),\s*([^)]+)\)\s*;\s*$"
)
MAT4_G_RE = re.compile(
    r"^\s*(?:vec4\s+)?result\s*\+?=\s*(mat4\([^)]+\))\s*\*\s*(g_(\d+))\s*;\s*$"
)
BIAS_RE = re.compile(r"^\s*result\s*\+=\s*(vec4\([^)]+\))\s*;\s*$")
RETURN_RE = re.compile(r"^\s*return\s+(.+?)\s*;\s*$")
DEF_GO_RE = re.compile(
    r"^\s*#define\s+(go_[01])\(x_off,\s*y_off\)\s*\((.+)\)\s*$"
)
DEF_G_RE = re.compile(r"^\s*#define\s+(g_\d+)\s*\((.+)\)\s*$")


@dataclass
class HookPass:
    desc: str
    binds: List[str] = field(default_factory=list)
    save: str = ""
    width_expr: str = ""
    height_expr: str = ""
    components: int = 4
    lines: List[str] = field(default_factory=list)


def verify_upstream_files() -> Dict[str, str]:
    hashes: Dict[str, str] = {}
    for fname in EXPECTED_SHA256:
        path = UPSTREAM_DIR / fname
        if not path.is_file():
            raise FileNotFoundError(f"Missing upstream MIT file: {path}")
        digest = hashlib.sha256(path.read_bytes()).hexdigest()
        hashes[fname] = digest
        if digest != EXPECTED_SHA256[fname]:
            # Allow checking prefix first if hashes need updating during initial bootstrap
            raise ValueError(
                f"SHA-256 mismatch for {fname}: got {digest}, expected {EXPECTED_SHA256[fname]}"
            )
    return hashes


def parse_mpv_passes(text: str) -> List[HookPass]:
    passes: List[HookPass] = []
    cur: Optional[HookPass] = None
    for raw in text.splitlines():
        line = raw.rstrip("\r\n")
        if line.startswith("//!DESC "):
            if cur is not None:
                passes.append(cur)
            cur = HookPass(desc=line[len("//!DESC ") :].strip())
            continue
        if cur is None:
            continue
        if line.startswith("//!BIND "):
            cur.binds.append(line[len("//!BIND ") :].strip())
        elif line.startswith("//!SAVE "):
            cur.save = line[len("//!SAVE ") :].strip()
        elif line.startswith("//!WIDTH "):
            cur.width_expr = line[len("//!WIDTH ") :].strip()
        elif line.startswith("//!HEIGHT "):
            cur.height_expr = line[len("//!HEIGHT ") :].strip()
        elif line.startswith("//!COMPONENTS "):
            cur.components = int(line[len("//!COMPONENTS ") :].strip())
        elif line.startswith("//!"):
            continue
        else:
            cur.lines.append(line)
    if cur is not None:
        passes.append(cur)
    return passes


def _extract_tex_name(expr: str) -> str:
    m = re.search(r"([A-Za-z0-9_]+)_(?:texOff|tex)\(", expr)
    if not m:
        raise ValueError(f"Could not extract bound texture name from: {expr}")
    return m.group(1)


def translate_conv_pass(hp: HookPass, is_restore_final: bool = False) -> str:
    """Translate an upstream Anime4K conv hook pass into GLES 3.00 es."""
    go_defs: Dict[str, str] = {}
    g_defs: Dict[str, Tuple[str, bool]] = {}  # name -> (tex_name, is_neg)
    go_terms: Dict[Tuple[str, str], Dict[str, str]] = {}
    go_order: List[Tuple[str, str]] = []
    g_terms: Dict[str, Dict[str, str]] = {}  # tex_name -> {'pos': mat4, 'neg': mat4}
    g_order: List[str] = []
    bias_expr: Optional[str] = None
    return_expr: Optional[str] = None

    for line in hp.lines:
        stripped = line.strip()
        if not stripped or stripped in ("vec4 hook() {", "}"):
            continue
        m = DEF_GO_RE.match(line)
        if m:
            go_defs[m.group(1)] = _extract_tex_name(m.group(2))
            continue
        m = DEF_G_RE.match(line)
        if m:
            expr = m.group(2)
            tex = _extract_tex_name(expr)
            is_neg = "max(-(" in expr
            g_defs[m.group(1)] = (tex, is_neg)
            continue
        m = MAT4_GO_RE.match(line)
        if m:
            mat4_expr, go_name, ox, oy = (
                m.group(1),
                m.group(2),
                m.group(3).strip(),
                m.group(4).strip(),
            )
            key = (ox, oy)
            if key not in go_terms:
                go_terms[key] = {}
                go_order.append(key)
            go_terms[key][go_name] = mat4_expr
            continue
        m = MAT4_G_RE.match(line)
        if m:
            mat4_expr, g_name = m.group(1), m.group(2)
            tex, is_neg = g_defs[g_name]
            if tex not in g_terms:
                g_terms[tex] = {}
                g_order.append(tex)
            g_terms[tex]["neg" if is_neg else "pos"] = mat4_expr
            continue
        m = BIAS_RE.match(line)
        if m:
            bias_expr = m.group(1)
            continue
        m = RETURN_RE.match(line)
        if m:
            return_expr = m.group(1)
            continue
        raise ValueError(f"Unrecognized line in {hp.desc}: {line}")

    if return_expr is None:
        raise ValueError(f"Missing return statement in {hp.desc}")

    bind_map = {name: f"uTex{idx}" for idx, name in enumerate(hp.binds)}
    uses_texel = bool(go_terms)

    out: List[str] = [
        "#version 300 es",
        "precision mediump float;",
        "in highp vec2 vUv;",
    ]
    if uses_texel:
        out.append("uniform highp vec2 uTexel;")
    for idx, name in enumerate(hp.binds):
        out.append(f"uniform sampler2D uTex{idx}; // {name}")
    if is_restore_final:
        out.append("uniform sampler2D uStatsMax;")
        out.append("uniform float uClampHighlights;")
    out.append("out vec4 fragColor;")
    out.append("void main() {")
    out.append("    vec4 result = vec4(0.0);")

    if go_terms:
        # Verify all go_0 / go_1 reference the same source texture
        src_names = set(go_defs.values())
        if len(src_names) != 1:
            raise ValueError(f"Expected single 3x3 source texture in {hp.desc}, got {src_names}")
        src_u = bind_map[next(iter(src_names))]
        has_crelu = "go_1" in go_defs
        for ox, oy in go_order:
            pair = go_terms[(ox, oy)]
            if ox == "0.0" and oy == "0.0":
                uv_expr = "vUv"
            else:
                uv_expr = f"vUv + vec2({ox}, {oy}) * uTexel"
            if has_crelu:
                out.append(f"    {{ vec4 s = texture({src_u}, {uv_expr});")
                if "go_0" in pair:
                    out.append(f"      result += {pair['go_0']} * max(s, 0.0);")
                if "go_1" in pair:
                    out.append(f"      result += {pair['go_1']} * max(-s, 0.0);")
                out.append("    }")
            else:
                out.append(f"    result += {pair['go_0']} * texture({src_u}, {uv_expr});")
    elif g_terms:
        for tex in g_order:
            src_u = bind_map[tex]
            pair = g_terms[tex]
            out.append(f"    {{ vec4 s = texture({src_u}, vUv);")
            if "pos" in pair:
                out.append(f"      result += {pair['pos']} * max(s, 0.0);")
            if "neg" in pair:
                out.append(f"      result += {pair['neg']} * max(-s, 0.0);")
            out.append("    }")
    else:
        raise ValueError(f"No conv terms parsed in {hp.desc}")

    if bias_expr is not None:
        out.append(f"    result += {bias_expr};")

    if return_expr == "result":
        out.append("    fragColor = result;")
    elif return_expr == "result + MAIN_tex(MAIN_pos)":
        main_u = bind_map["MAIN"]
        out.append(f"    vec3 rgb = result.rgb + texture({main_u}, vUv).rgb;")
        if is_restore_final:
            out.append("    if (uClampHighlights > 0.5) {")
            out.append("        float curLuma = dot(vec3(0.299, 0.587, 0.114), rgb);")
            out.append("        float maxLuma = texture(uStatsMax, vUv).r;")
            out.append("        rgb -= max(curLuma - maxLuma, 0.0);")
            out.append("    }")
        out.append("    fragColor = vec4(clamp(rgb, 0.0, 1.0), 1.0);")
    else:
        raise ValueError(f"Unexpected return expression in {hp.desc}: {return_expr}")

    out.append("}")
    return "\n".join(out) + "\n"


VERTEX_SHADER = """#version 300 es
layout(location = 0) in vec2 aPosition;
out highp vec2 vUv;
void main() {
    gl_Position = vec4(aPosition, 0.0, 1.0);
    vUv = aPosition * 0.5 + 0.5;
}
"""

# Upstream Anime4K_Clamp_Highlights.glsl Pass 1 (5-tap horizontal max luma)
CLAMP_STATS_H_FS = """#version 300 es
precision mediump float;
in highp vec2 vUv;
uniform highp vec2 uTexel;
uniform sampler2D uTex0;
out vec4 fragColor;
float getLuma(vec3 rgb) {
    return dot(vec3(0.299, 0.587, 0.114), rgb);
}
void main() {
    float gmax = getLuma(texture(uTex0, vUv + vec2(-2.0, 0.0) * uTexel).rgb);
    gmax = max(gmax, getLuma(texture(uTex0, vUv + vec2(-1.0, 0.0) * uTexel).rgb));
    gmax = max(gmax, getLuma(texture(uTex0, vUv).rgb));
    gmax = max(gmax, getLuma(texture(uTex0, vUv + vec2(1.0, 0.0) * uTexel).rgb));
    gmax = max(gmax, getLuma(texture(uTex0, vUv + vec2(2.0, 0.0) * uTexel).rgb));
    fragColor = vec4(gmax, 0.0, 0.0, 1.0);
}
"""

# Upstream Anime4K_Clamp_Highlights.glsl Pass 2 (5-tap vertical max luma)
CLAMP_STATS_V_FS = """#version 300 es
precision mediump float;
in highp vec2 vUv;
uniform highp vec2 uTexel;
uniform sampler2D uTex0;
out vec4 fragColor;
void main() {
    float gmax = texture(uTex0, vUv + vec2(0.0, -2.0) * uTexel).r;
    gmax = max(gmax, texture(uTex0, vUv + vec2(0.0, -1.0) * uTexel).r);
    gmax = max(gmax, texture(uTex0, vUv).r);
    gmax = max(gmax, texture(uTex0, vUv + vec2(0.0, 1.0) * uTexel).r);
    gmax = max(gmax, texture(uTex0, vUv + vec2(0.0, 2.0) * uTexel).r);
    fragColor = vec4(gmax, 0.0, 0.0, 1.0);
}
"""

# Upstream Anime4K_Upscale_CNN_x2 Depth-to-Space + fused Anime4K_Clamp_Highlights Pass 3.
# Exact integer sub-pixel indexing avoids floating-point fract() edge jitter at 4K.
UPSCALE_DEPTH_TO_SPACE_FS = """#version 300 es
precision mediump float;
in highp vec2 vUv;
uniform sampler2D uTex0; // restored MAIN (GL_LINEAR)
uniform sampler2D uTex1; // conv2d_last_tf (GL_NEAREST, W x H)
uniform sampler2D uStatsMax; // STATSMAX (GL_LINEAR, W x H)
uniform highp ivec2 uSrcSize;
out vec4 fragColor;
void main() {
    highp ivec2 p = ivec2(gl_FragCoord.xy);
    highp ivec2 srcCoord = clamp(p >> 1, ivec2(0), uSrcSize - ivec2(1));
    highp ivec2 sub = p & 1;
    vec4 residual = texelFetch(uTex1, srcCoord, 0);
    float c = mix(mix(residual.x, residual.y, float(sub.x)),
                  mix(residual.z, residual.w, float(sub.x)),
                  float(sub.y));
    vec3 rgb = texture(uTex0, vUv).rgb + vec3(c);
    float curLuma = dot(vec3(0.299, 0.587, 0.114), rgb);
    float maxLuma = texture(uStatsMax, vUv).r;
    rgb -= max(curLuma - maxLuma, 0.0);
    fragColor = vec4(clamp(rgb, 0.0, 1.0), 1.0);
}
"""


def java_string_literal(src: str, indent: str = "        ") -> str:
    """Format a multi-line GLSL source as concatenated Java string literals (<64KB each)."""
    raw_bytes = src.encode("utf-8")
    if len(raw_bytes) >= 60000:
        raise ValueError(f"Shader too large for single Java string constant: {len(raw_bytes)}B")
    lines = src.splitlines(keepends=True)
    parts: List[str] = []
    for ln in lines:
        escaped = (
            ln.replace("\\", "\\\\")
            .replace('"', '\\"')
            .replace("\n", "\\n")
            .replace("\r", "")
        )
        parts.append(f'{indent}"{escaped}"')
    return " +\n".join(parts)


def _shim_for_spirv_check(src: str) -> str:
    """Adapt GLES 3.00 es source solely for offline glslc SPIR-V syntax/type verification."""
    lines = src.splitlines()
    out: List[str] = []
    binding_idx = 0
    uniform_scalars: List[str] = []
    for ln in lines:
        if ln.strip() == "#version 300 es":
            out.append("#version 310 es")
        elif ln.startswith("in highp vec2 vUv;"):
            out.append("layout(location = 0) in highp vec2 vUv;")
        elif ln.startswith("out highp vec2 vUv;"):
            out.append("layout(location = 0) out highp vec2 vUv;")
        elif ln.startswith("out vec4 fragColor;"):
            out.append("layout(location = 0) out vec4 fragColor;")
        elif ln.startswith("uniform sampler2D "):
            out.append(f"layout(binding = {binding_idx}) {ln}")
            binding_idx += 1
        elif ln.startswith("uniform "):
            # Non-opaque uniforms must be in a uniform block for SPIR-V
            uniform_scalars.append(ln[len("uniform ") :])
        else:
            if ln.startswith("void main()") and uniform_scalars:
                out.append(f"layout(std140, binding = {binding_idx}) uniform Params {{")
                for u in uniform_scalars:
                    out.append(f"    {u}")
                out.append("};")
                uniform_scalars.clear()
            out.append(ln)
    return "\n".join(out) + "\n"


def validate_with_glslc(glslc: Path, shaders: List[Tuple[str, str, str]]) -> None:
    """Compile every generated GLES 3.00 es shader with NDK glslc to verify zero syntax/type errors."""
    with tempfile.TemporaryDirectory() as tmp:
        tmp_path = Path(tmp)
        for name, stage, src in shaders:
            in_file = tmp_path / f"{name}.{stage}"
            out_file = tmp_path / f"{name}.spv"
            in_file.write_text(_shim_for_spirv_check(src), encoding="utf-8")
            cmd = [
                str(glslc),
                f"-fshader-stage={stage}",
                "--target-env=opengl",
                str(in_file),
                "-o",
                str(out_file),
            ]
            proc = subprocess.run(cmd, capture_output=True, text=True)
            if proc.returncode != 0:
                raise RuntimeError(
                    f"glslc failed on {name} ({stage}):\n{proc.stderr}\n--- SOURCE ---\n{src}"
                )


def generate(output_path: Path, glslc_path: Optional[Path] = None) -> None:
    hashes = verify_upstream_files()

    restore_s_passes = parse_mpv_passes(
        (UPSTREAM_DIR / "Anime4K_Restore_CNN_Soft_S.glsl").read_text(encoding="utf-8")
    )
    restore_m_passes = parse_mpv_passes(
        (UPSTREAM_DIR / "Anime4K_Restore_CNN_Soft_M.glsl").read_text(encoding="utf-8")
    )
    upscale_s_passes = parse_mpv_passes(
        (UPSTREAM_DIR / "Anime4K_Upscale_CNN_x2_S.glsl").read_text(encoding="utf-8")
    )
    upscale_m_passes = parse_mpv_passes(
        (UPSTREAM_DIR / "Anime4K_Upscale_CNN_x2_M.glsl").read_text(encoding="utf-8")
    )

    assert len(restore_s_passes) == 4, f"Expected 4 Restore_Soft_S passes, got {len(restore_s_passes)}"
    assert len(restore_m_passes) == 8, f"Expected 8 Restore_Soft_M passes, got {len(restore_m_passes)}"
    assert len(upscale_s_passes) == 5, f"Expected 5 Upscale_x2_S passes, got {len(upscale_s_passes)}"
    assert len(upscale_m_passes) == 9, f"Expected 9 Upscale_x2_M passes, got {len(upscale_m_passes)}"

    restore_s_gles = [
        translate_conv_pass(p, is_restore_final=(i == len(restore_s_passes) - 1))
        for i, p in enumerate(restore_s_passes)
    ]
    restore_m_gles = [
        translate_conv_pass(p, is_restore_final=(i == len(restore_m_passes) - 1))
        for i, p in enumerate(restore_m_passes)
    ]
    # Drop the final Depth-to-Space pass from Upscale S/M; both share UPSCALE_DEPTH_TO_SPACE_FS
    upscale_s_gles = [translate_conv_pass(p) for p in upscale_s_passes[:-1]]
    upscale_m_gles = [translate_conv_pass(p) for p in upscale_m_passes[:-1]]

    if glslc_path is not None:
        to_check: List[Tuple[str, str, str]] = [
            ("vertex", "vert", VERTEX_SHADER),
            ("clamp_h", "frag", CLAMP_STATS_H_FS),
            ("clamp_v", "frag", CLAMP_STATS_V_FS),
            ("upscale_d2s", "frag", UPSCALE_DEPTH_TO_SPACE_FS),
        ]
        for i, s in enumerate(restore_s_gles):
            to_check.append((f"restore_s_{i}", "frag", s))
        for i, s in enumerate(restore_m_gles):
            to_check.append((f"restore_m_{i}", "frag", s))
        for i, s in enumerate(upscale_s_gles):
            to_check.append((f"upscale_s_{i}", "frag", s))
        for i, s in enumerate(upscale_m_gles):
            to_check.append((f"upscale_m_{i}", "frag", s))
        validate_with_glslc(glslc_path, to_check)
        print(f"glslc verified {len(to_check)} GLES 3.00 es shaders with 0 errors.")

    def emit_array(name: str, items: List[str]) -> str:
        blocks = []
        for idx, src in enumerate(items):
            blocks.append(f"        // Pass {idx}\n" + java_string_literal(src, "        "))
        return f"    static final String[] {name} = new String[] {{\n" + ",\n".join(blocks) + "\n    };\n"

    java_parts: List[str] = [
        "/*",
        " * Generated by quest-apk/Tools/Anime4K/generate_anime4k_gles.py -- DO NOT EDIT BY HAND.",
        " *",
        " * Contains GLES 3.00 es translations of upstream Anime4K v4.0.1 Mode B shaders:",
        " *   - Anime4K_Clamp_Highlights.glsl",
        " *   - Anime4K_Restore_CNN_Soft_S.glsl / Anime4K_Restore_CNN_Soft_M.glsl",
        " *   - Anime4K_Upscale_CNN_x2_S.glsl / Anime4K_Upscale_CNN_x2_M.glsl",
        " *",
        " * MIT License",
        " * Copyright (c) 2019-2021 bloc97",
        " * Permission is hereby granted, free of charge, to any person obtaining a copy",
        " * of this software and associated documentation files (the \"Software\"), to deal",
        " * in the Software without restriction, including without limitation the rights",
        " * to use, copy, modify, merge, publish, distribute, sublicense, and/or sell",
        " * copies of the Software, and to permit persons to whom the Software is",
        " * furnished to do so, subject to the following conditions:",
        " * The above copyright notice and this permission notice shall be included in all",
        " * copies or substantial portions of the Software.",
        " * THE SOFTWARE IS PROVIDED \"AS IS\", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR",
        " * IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,",
        " * FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT.",
        " */",
        "package com.abplayer.xr;",
        "",
        "final class Anime4kShaders {",
        "    private Anime4kShaders() {}",
        "",
        f'    static final String UPSTREAM_MANIFEST = "v4.0.1-modeB:'
        + ",".join(f"{k}={v[:12]}" for k, v in sorted(hashes.items()))
        + '";',
        "",
        "    static final String VERTEX_SHADER =\n" + java_string_literal(VERTEX_SHADER) + ";\n",
        "    static final String CLAMP_STATS_H_FS =\n" + java_string_literal(CLAMP_STATS_H_FS) + ";\n",
        "    static final String CLAMP_STATS_V_FS =\n" + java_string_literal(CLAMP_STATS_V_FS) + ";\n",
        "    static final String UPSCALE_DEPTH_TO_SPACE_FS =\n"
        + java_string_literal(UPSCALE_DEPTH_TO_SPACE_FS)
        + ";\n",
        emit_array("RESTORE_SOFT_S_FS", restore_s_gles),
        emit_array("RESTORE_SOFT_M_FS", restore_m_gles),
        emit_array("UPSCALE_X2_S_FS", upscale_s_gles),
        emit_array("UPSCALE_X2_M_FS", upscale_m_gles),
        "}",
        "",
    ]

    output_path.parent.mkdir(parents=True, exist_ok=True)
    text = "\n".join(java_parts)
    output_path.write_text(text, encoding="utf-8", newline="\n")
    print(f"Wrote {output_path} ({len(text)} chars, {len(text.splitlines())} lines).")


def _find_glslc() -> Optional[Path]:
    import shutil
    found = shutil.which("glslc")
    if found:
        return Path(found)
    for env_key in ("ANDROID_NDK_HOME", "ANDROID_NDK_ROOT"):
        ndk = os.environ.get(env_key)
        if ndk:
            for sub in ("shader-tools/windows-x86_64/glslc.exe", "shader-tools/linux-x86_64/glslc", "shader-tools/darwin-x86_64/glslc"):
                p = Path(ndk) / sub
                if p.is_file():
                    return p
    sdk = os.environ.get("ANDROID_HOME") or os.environ.get("ANDROID_SDK_ROOT")
    if sdk:
        ndk_dir = Path(sdk) / "ndk"
        if ndk_dir.is_dir():
            for ver in sorted(ndk_dir.iterdir(), reverse=True):
                for sub in ("shader-tools/windows-x86_64/glslc.exe", "shader-tools/linux-x86_64/glslc"):
                    p = ver / sub
                    if p.is_file():
                        return p
    return None


def main() -> int:
    out = Path(sys.argv[1]) if len(sys.argv) > 1 else DEFAULT_OUTPUT
    glslc: Optional[Path] = Path(sys.argv[2]) if len(sys.argv) > 2 else _find_glslc()
    generate(out, glslc)
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
