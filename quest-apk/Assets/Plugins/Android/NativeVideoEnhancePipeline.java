package com.abplayer.xr;

import android.opengl.GLES11Ext;
import android.opengl.GLES30;
import android.util.Log;
import java.nio.Buffer;
import java.nio.ByteBuffer;
import java.nio.FloatBuffer;

import static android.opengl.GLES20.*;

/**
 * Android GLES 3.0 on-device video super-resolution & clean-room MEMC frame interpolation helper
 * running on VideoOutput's GL thread:
 *  - SR_MODE_SGSR: single-pass negative-lobe SGSR v1 + 5-tap RCAS executed in FlatVideo.frag
 *    on Quest-sized surfaces (<= 6M target pixels, zero extra FBO passes).
 *  - SR_MODE_ANIME_CNN: genuine upstream MIT Anime4K v4.0.1 Mode B (Clamp_Highlights +
 *    Restore_CNN_Soft_(S|M) + Upscale_CNN_x2_(S|M)) executed once per video frame into an SDR RGBA8
 *    texture, sampled in 1 tap by FlatVideo.frag via SR_MODE_PREPASS_RGB (zero inline SGSR bloat).
 *  - SR_MODE_PREPASS_RGB: high-pixel-count target fast path (e.g. PICO Space Pro 7680x2160 = 16.6M px)
 *    that performs SDR tone-map + 5-tap RCAS once into a capped RGBA8 FBO (<= 1920x1080 / 2.8M px),
 *    so FlatVideo.frag performs only 1 RGBA8 texture2D tap per output pixel.
 *  - Clean-room On-Device MEMC (VFI_MODE_72HZ / VFI_MODE_FULL_FPS, strictly 1:1 with physical panel VSync):
 *      1. Base SDR luma extraction (~960x540) + hardware mipmap 5-level pyramid.
 *      2. Coarse-to-fine bidirectional pyramidal block matching (4x4 coarse / 16-tap 8x8 fine)
 *         with parent, neighbor, and zero-motion predictors + multi-radius refinement + subpixel fit.
 *      3. 9-candidate L1 vector median filter + 3x3 confidence/luma bilateral flow smoothing.
 *      4. 16x9 cycle-consistency clash reduction with async PBO readback & hysteresis hold
 *         (4.2% enter / 2.0% exit + scene-cut hold) so complex motion falls back cleanly without ghosts.
 *      5. Source-resolution intermediate synthesis (RGB10_A2 / RGBA8) with global static high-contrast
 *         subtitle/logo ink lock, 4-candidate ray-landing trajectory selector, opponent ray-divergence
 *         occlusion weighting, and horizontal strip submission for 4K compositor preemption safety.
 */
final class NativeVideoEnhancePipeline {
    private static final String TAG = "ABPlayerEnhance";

    static final int SR_MODE_OFF = 0;
    static final int SR_MODE_SGSR = 1;
    static final int SR_MODE_ANIME_CNN = 2;
    static final int SR_MODE_PREPASS_RGB = 3;

    static final int VFI_MODE_OFF = 0;
    static final int VFI_MODE_72HZ = 1;
    static final int VFI_MODE_FULL_FPS = 2;

    private static final int VFI_MAX_LEVELS = 5;
    private static final int EXT_RING_SLOTS = 4;
    private static final float[] FLIP_Y_MATRIX = {
        1f, 0f, 0f, 0f,
        0f, -1f, 0f, 0f,
        0f, 0f, 1f, 0f,
        0f, 1f, 0f, 1f
    };
    private static final int CLASH_W = 16;
    private static final int CLASH_H = 9;
    private static final int CLASH_BYTES = CLASH_W * CLASH_H * 2; // RG8
    private static final float HOLD_ENTER_RATIO = 0.042f;
    private static final float HOLD_EXIT_RATIO = 0.020f;
    private static final float SCENE_CUT_MAD_THRESHOLD = 0.23f;

    private static final String QUAD_VS =
        "attribute vec2 aPosition;\n" +
        "varying vec2 vUv;\n" +
        "void main() {\n" +
        "    gl_Position = vec4(aPosition, 0.0, 1.0);\n" +
        "    vUv = aPosition * 0.5 + 0.5;\n" +
        "}\n";

    private static final String QUAD_VS_300 =
        "#version 300 es\n" +
        "in vec2 aPosition;\n" +
        "out vec2 vUv;\n" +
        "void main() {\n" +
        "    gl_Position = vec4(aPosition, 0.0, 1.0);\n" +
        "    vUv = aPosition * 0.5 + 0.5;\n" +
        "}\n";
    // High-pixel-target prepass (SGSR/RCAS): 5-tap OES contrast-adaptive sharpening + SDR tone-map
    private static final String SR_PREPASS_OES_FS =
        "#extension GL_OES_EGL_image_external : require\n" +
        "precision highp float;\n" +
        "uniform samplerExternalOES uOesTex;\n" +
        "uniform mat4 uTransform;\n" +
        "uniform vec2 uTexel;\n" +
        "uniform float uStrength;\n" +
        "uniform float uLayout;\n" +
        "varying vec2 vUv;\n" +
        "// COLOR_TRANSFER\n" +
        "vec3 sampleRgb(vec2 uv, vec2 eyeMin, vec2 eyeMax) {\n" +
        "    vec2 p = clamp(uv, eyeMin, eyeMax);\n" +
        "    vec2 oesUv = (uTransform * vec4(p.x, 1.0 - p.y, 0.0, 1.0)).xy;\n" +
        "    return toSdr(texture2D(uOesTex, oesUv).rgb);\n" +
        "}\n" +
        "void main() {\n" +
        "    vec2 eyeSize = uLayout < 0.5 ? vec2(1.0) : (uLayout < 1.5 ? vec2(0.5, 1.0) : vec2(1.0, 0.5));\n" +
        "    float eye = uLayout < 0.5 ? 0.0 : (uLayout < 1.5 ? step(0.5, vUv.x) : step(0.5, vUv.y));\n" +
        "    vec2 eyeMin = (1.0 - eyeSize) * eye + 0.5 * uTexel;\n" +
        "    vec2 eyeMax = (1.0 - eyeSize) * eye + eyeSize - 0.5 * uTexel;\n" +
        "    vec3 c = sampleRgb(vUv, eyeMin, eyeMax);\n" +
        "    vec3 n = sampleRgb(vUv + vec2(0.0, -uTexel.y), eyeMin, eyeMax);\n" +
        "    vec3 s = sampleRgb(vUv + vec2(0.0,  uTexel.y), eyeMin, eyeMax);\n" +
        "    vec3 w = sampleRgb(vUv + vec2(-uTexel.x, 0.0), eyeMin, eyeMax);\n" +
        "    vec3 e = sampleRgb(vUv + vec2( uTexel.x, 0.0), eyeMin, eyeMax);\n" +
        "    float yc = dot(c, vec3(0.2126, 0.7152, 0.0722));\n" +
        "    float yn = dot(n, vec3(0.2126, 0.7152, 0.0722));\n" +
        "    float ys = dot(s, vec3(0.2126, 0.7152, 0.0722));\n" +
        "    float yw = dot(w, vec3(0.2126, 0.7152, 0.0722));\n" +
        "    float ye = dot(e, vec3(0.2126, 0.7152, 0.0722));\n" +
        "    float mn5 = min(yc, min(min(yn, ys), min(yw, ye)));\n" +
        "    float mx5 = max(yc, max(max(yn, ys), max(yw, ye)));\n" +
        "    float noiseGate = smoothstep(0.014, 0.055, mx5 - mn5);\n" +
        "    float limMin = -mn5 / max(4.0 * mx5, 1e-4);\n" +
        "    float limMax = -(1.0 - mx5) / max(4.0 * (1.0 - mn5), 1e-4);\n" +
        "    float rcasLobe = max(-0.165, min(0.0, max(limMin, limMax)));\n" +
        "    float sharpGain = clamp(uStrength * 0.48, 0.0, 1.0);\n" +
        "    float wRcas = rcasLobe * sharpGain * noiseGate;\n" +
        "    float ySharp = (yc + wRcas * (yn + ys + yw + ye)) / max(1.0 + 4.0 * wRcas, 0.25);\n" +
        "    float yFinal = clamp(ySharp, max(0.0, mn5 - 0.045), min(1.0, mx5 + 0.045));\n" +
        "    gl_FragColor = vec4(clamp(c + vec3(yFinal - yc), 0.0, 1.0), 1.0);\n" +
        "}\n";

    // -------------------------------------------------------------------------
    // Clean-Room On-Device MEMC Shaders
    // -------------------------------------------------------------------------

    // MEMC Pass 0: Extract anti-aliased 2x2 SDR BT.709 luma from zero-copy OES EGLImage into R8 base pyramid
    private static final String VFI_LUMA_OES_FS =
        "#extension GL_OES_EGL_image_external : require\n" +
        "precision highp float;\n" +
        "uniform samplerExternalOES uOesTex;\n" +
        "uniform mat4 uTransform;\n" +
        "uniform vec2 uSrcHalfTexel;\n" +
        "uniform float uLayout;\n" +
        "varying vec2 vUv;\n" +
        "// COLOR_TRANSFER\n" +
        "float tapY(vec2 uv, vec2 eyeMin, vec2 eyeMax) {\n" +
        "    vec2 p = clamp(uv, eyeMin, eyeMax);\n" +
        "    vec2 oesUv = (uTransform * vec4(p.x, 1.0 - p.y, 0.0, 1.0)).xy;\n" +
        "    vec3 rgb = toSdr(texture2D(uOesTex, oesUv).rgb);\n" +
        "    return dot(rgb, vec3(0.2126, 0.7152, 0.0722));\n" +
        "}\n" +
        "void main() {\n" +
        "    vec2 eyeSize = uLayout < 0.5 ? vec2(1.0) : (uLayout < 1.5 ? vec2(0.5, 1.0) : vec2(1.0, 0.5));\n" +
        "    float eye = uLayout < 0.5 ? 0.0 : (uLayout < 1.5 ? step(0.5, vUv.x) : step(0.5, vUv.y));\n" +
        "    vec2 eyeMin = (1.0 - eyeSize) * eye + uSrcHalfTexel;\n" +
        "    vec2 eyeMax = (1.0 - eyeSize) * eye + eyeSize - uSrcHalfTexel;\n" +
        "    float y = 0.25 * (\n" +
        "        tapY(vUv + vec2(-uSrcHalfTexel.x, -uSrcHalfTexel.y), eyeMin, eyeMax) +\n" +
        "        tapY(vUv + vec2( uSrcHalfTexel.x, -uSrcHalfTexel.y), eyeMin, eyeMax) +\n" +
        "        tapY(vUv + vec2(-uSrcHalfTexel.x,  uSrcHalfTexel.y), eyeMin, eyeMax) +\n" +
        "        tapY(vUv + vec2( uSrcHalfTexel.x,  uSrcHalfTexel.y), eyeMin, eyeMax)\n" +
        "    );\n" +
        "    gl_FragColor = vec4(clamp(y, 0.0, 1.0), 0.0, 0.0, 1.0);\n" +
        "}\n";

    // MEMC Pass 1: Hierarchical pyramidal block-matching search (RGBA16F: xy=level px flow, z=match SAD, w=zero SAD)
    private static final String VFI_SEARCH_FS =
        "#version 300 es\n" +
        "precision highp float;\n" +
        "in vec2 vUv;\n" +
        "uniform sampler2D uLumaSrc;\n" +
        "uniform sampler2D uLumaDst;\n" +
        "uniform sampler2D uPrevFlow;\n" +
        "uniform float uMipLevel;\n" +
        "uniform vec2 uLevelTexel;\n" +
        "uniform vec2 uPrevFlowTexel;\n" +
        "uniform float uHasParent;\n" +
        "uniform float uCompactBlock;\n" +
        "uniform float uWideSearch;\n" +
        "uniform float uSubpixel;\n" +
        "uniform float uLayout;\n" +
        "out vec4 fragFlow;\n" +
        // Let a better local match override the coarse predictor even in low-contrast footage.
        "const float PRED_PENALTY = 0.0006;\n" +
        "const float ZERO_BIAS = 0.001;\n" +
        "\n" +
        "float blockSad(vec2 centerUv, vec2 dispPx, vec2 eyeMin, vec2 eyeMax) {\n" +
        "    vec2 shiftUv = dispPx * uLevelTexel;\n" +
        "    float sad = 0.0;\n" +
        "    if (uCompactBlock > 0.5) {\n" +
        "        for (int iy = -1; iy <= 1; iy += 2) {\n" +
        "            for (int ix = -1; ix <= 1; ix += 2) {\n" +
        "                vec2 off = vec2(float(ix), float(iy)) * uLevelTexel;\n" +
        "                float a = textureLod(uLumaSrc, clamp(centerUv + off, eyeMin, eyeMax), uMipLevel).r;\n" +
        "                float b = textureLod(uLumaDst, clamp(centerUv + shiftUv + off, eyeMin, eyeMax), uMipLevel).r;\n" +
        "                sad += abs(a - b);\n" +
        "            }\n" +
        "        }\n" +
        "        return sad * 0.25;\n" +
        "    }\n" +
        "    for (int iy = -3; iy <= 3; iy += 2) {\n" +
        "        for (int ix = -3; ix <= 3; ix += 2) {\n" +
        "            vec2 off = vec2(float(ix), float(iy)) * uLevelTexel;\n" +
        "            float a = textureLod(uLumaSrc, clamp(centerUv + off, eyeMin, eyeMax), uMipLevel).r;\n" +
        "            float b = textureLod(uLumaDst, clamp(centerUv + shiftUv + off, eyeMin, eyeMax), uMipLevel).r;\n" +
        "            sad += abs(a - b);\n" +
        "        }\n" +
        "    }\n" +
        "    return sad * 0.0625;\n" +
        "}\n" +
        "\n" +
        "void testCand(vec2 centerUv, vec2 cand, vec2 pred, float penScale, vec2 eyeMin, vec2 eyeMax,\n" +
        "              inout vec2 bestV, inout float bestErr, inout float bestCost) {\n" +
        "    float err = blockSad(centerUv, cand, eyeMin, eyeMax);\n" +
        "    float pen = (PRED_PENALTY * penScale) * (abs(cand.x - pred.x) + abs(cand.y - pred.y));\n" +
        "    float cost = err + pen;\n" +
        "    if (cost < bestCost) {\n" +
        "        bestCost = cost;\n" +
        "        bestErr = err;\n" +
        "        bestV = cand;\n" +
        "    }\n" +
        "}\n" +
        "\n" +
        "void refineRing(vec2 centerUv, float radius, float penScale, vec2 pred, vec2 eyeMin, vec2 eyeMax,\n" +
        "                inout vec2 bestV, inout float bestErr, inout float bestCost) {\n" +
        "    vec2 c = bestV;\n" +
        "    testCand(centerUv, c + vec2(-radius, 0.0), pred, penScale, eyeMin, eyeMax, bestV, bestErr, bestCost);\n" +
        "    testCand(centerUv, c + vec2( radius, 0.0), pred, penScale, eyeMin, eyeMax, bestV, bestErr, bestCost);\n" +
        "    testCand(centerUv, c + vec2(0.0, -radius), pred, penScale, eyeMin, eyeMax, bestV, bestErr, bestCost);\n" +
        "    testCand(centerUv, c + vec2(0.0,  radius), pred, penScale, eyeMin, eyeMax, bestV, bestErr, bestCost);\n" +
        "    testCand(centerUv, c + vec2(-radius, -radius), pred, penScale, eyeMin, eyeMax, bestV, bestErr, bestCost);\n" +
        "    testCand(centerUv, c + vec2( radius, -radius), pred, penScale, eyeMin, eyeMax, bestV, bestErr, bestCost);\n" +
        "    testCand(centerUv, c + vec2(-radius,  radius), pred, penScale, eyeMin, eyeMax, bestV, bestErr, bestCost);\n" +
        "    testCand(centerUv, c + vec2( radius,  radius), pred, penScale, eyeMin, eyeMax, bestV, bestErr, bestCost);\n" +
        "}\n" +
        "\n" +
        "void main() {\n" +
        "    vec2 eyeSize = uLayout < 0.5 ? vec2(1.0) : (uLayout < 1.5 ? vec2(0.5, 1.0) : vec2(1.0, 0.5));\n" +
        "    float eye = uLayout < 0.5 ? 0.0 : (uLayout < 1.5 ? step(0.5, vUv.x) : step(0.5, vUv.y));\n" +
        "    vec2 eyeMin = (1.0 - eyeSize) * eye + 0.5 * uLevelTexel;\n" +
        "    vec2 eyeMax = (1.0 - eyeSize) * eye + eyeSize - 0.5 * uLevelTexel;\n" +
        "\n" +
        "    float e0 = blockSad(vUv, vec2(0.0), eyeMin, eyeMax);\n" +
        "    vec2 bestV = vec2(0.0);\n" +
        "    float bestErr = e0;\n" +
        "    float bestCost = max(0.0, e0 - ZERO_BIAS);\n" +
        "    vec2 pred = vec2(0.0);\n" +
        "\n" +
        "    if (uHasParent > 0.5) {\n" +
        "        pred = textureLod(uPrevFlow, clamp(vUv, eyeMin, eyeMax), 0.0).xy * 2.0;\n" +
        "        testCand(vUv, pred, pred, 1.0, eyeMin, eyeMax, bestV, bestErr, bestCost);\n" +
        "        vec2 px = vec2(uPrevFlowTexel.x, 0.0);\n" +
        "        vec2 py = vec2(0.0, uPrevFlowTexel.y);\n" +
        "        testCand(vUv, textureLod(uPrevFlow, clamp(vUv - px, eyeMin, eyeMax), 0.0).xy * 2.0, pred, 1.0, eyeMin, eyeMax, bestV, bestErr, bestCost);\n" +
        "        testCand(vUv, textureLod(uPrevFlow, clamp(vUv + px, eyeMin, eyeMax), 0.0).xy * 2.0, pred, 1.0, eyeMin, eyeMax, bestV, bestErr, bestCost);\n" +
        "        testCand(vUv, textureLod(uPrevFlow, clamp(vUv - py, eyeMin, eyeMax), 0.0).xy * 2.0, pred, 1.0, eyeMin, eyeMax, bestV, bestErr, bestCost);\n" +
        "        testCand(vUv, textureLod(uPrevFlow, clamp(vUv + py, eyeMin, eyeMax), 0.0).xy * 2.0, pred, 1.0, eyeMin, eyeMax, bestV, bestErr, bestCost);\n" +
        "        testCand(vUv, textureLod(uPrevFlow, clamp(vUv - 2.0 * px, eyeMin, eyeMax), 0.0).xy * 2.0, pred, 1.0, eyeMin, eyeMax, bestV, bestErr, bestCost);\n" +
        "        testCand(vUv, textureLod(uPrevFlow, clamp(vUv + 2.0 * px, eyeMin, eyeMax), 0.0).xy * 2.0, pred, 1.0, eyeMin, eyeMax, bestV, bestErr, bestCost);\n" +
        "        testCand(vUv, textureLod(uPrevFlow, clamp(vUv - 2.0 * py, eyeMin, eyeMax), 0.0).xy * 2.0, pred, 1.0, eyeMin, eyeMax, bestV, bestErr, bestCost);\n" +
        "        testCand(vUv, textureLod(uPrevFlow, clamp(vUv + 2.0 * py, eyeMin, eyeMax), 0.0).xy * 2.0, pred, 1.0, eyeMin, eyeMax, bestV, bestErr, bestCost);\n" +
        "        pred = bestV;\n" +
        "    }\n" +
        "\n" +
        "    if (uWideSearch > 0.5) {\n" +
        "        refineRing(vUv, 4.0, 0.25, pred, eyeMin, eyeMax, bestV, bestErr, bestCost);\n" +
        "    }\n" +
        "    refineRing(vUv, 2.0, 1.0, pred, eyeMin, eyeMax, bestV, bestErr, bestCost);\n" +
        "    refineRing(vUv, 1.0, 1.0, pred, eyeMin, eyeMax, bestV, bestErr, bestCost);\n" +
        "\n" +
        "    if (uSubpixel > 0.5) {\n" +
        "        float emx = blockSad(vUv, bestV + vec2(-1.0, 0.0), eyeMin, eyeMax);\n" +
        "        float epx = blockSad(vUv, bestV + vec2( 1.0, 0.0), eyeMin, eyeMax);\n" +
        "        float emy = blockSad(vUv, bestV + vec2(0.0, -1.0), eyeMin, eyeMax);\n" +
        "        float epy = blockSad(vUv, bestV + vec2(0.0,  1.0), eyeMin, eyeMax);\n" +
        "        float dxDen = emx - 2.0 * bestErr + epx;\n" +
        "        float dyDen = emy - 2.0 * bestErr + epy;\n" +
        "        float sx = dxDen > 1e-4 ? clamp(0.5 * (emx - epx) / max(dxDen, 1e-4), -0.5, 0.5) : 0.0;\n" +
        "        float sy = dyDen > 1e-4 ? clamp(0.5 * (emy - epy) / max(dyDen, 1e-4), -0.5, 0.5) : 0.0;\n" +
        // An asymmetric edge can give a nonzero parabola offset even for two identical blocks.
        "        bestV += vec2(sx, sy) * smoothstep(0.0, 0.008, bestErr);\n" +
        "        if (e0 < 0.008 && length(bestV) < 0.35) {\n" +
        "            bestV = vec2(0.0);\n" +
        "            bestErr = e0;\n" +
        "        }\n" +
        "    }\n" +
        "    fragFlow = vec4(bestV, bestErr, e0);\n" +
        "}\n";

    // MEMC Pass 2: 9-candidate L1 Vector Median Filter preserving sharp foreground silhouettes
    private static final String VFI_MEDIAN_FS =
        "#version 300 es\n" +
        "precision highp float;\n" +
        "in vec2 vUv;\n" +
        "uniform sampler2D uFlowTex;\n" +
        "uniform vec2 uFlowTexel;\n" +
        "uniform float uLayout;\n" +
        "out vec4 fragFlow;\n" +
        "void main() {\n" +
        "    vec2 eyeSize = uLayout < 0.5 ? vec2(1.0) : (uLayout < 1.5 ? vec2(0.5, 1.0) : vec2(1.0, 0.5));\n" +
        "    float eye = uLayout < 0.5 ? 0.0 : (uLayout < 1.5 ? step(0.5, vUv.x) : step(0.5, vUv.y));\n" +
        "    vec2 eyeMin = (1.0 - eyeSize) * eye + 0.5 * uFlowTexel;\n" +
        "    vec2 eyeMax = (1.0 - eyeSize) * eye + eyeSize - 0.5 * uFlowTexel;\n" +
        "    vec4 c[9];\n" +
        "    int idx = 0;\n" +
        "    for (int dy = -1; dy <= 1; dy++) {\n" +
        "        for (int dx = -1; dx <= 1; dx++) {\n" +
        "            vec2 p = clamp(vUv + vec2(float(dx), float(dy)) * uFlowTexel, eyeMin, eyeMax);\n" +
        "            c[idx++] = textureLod(uFlowTex, p, 0.0);\n" +
        "        }\n" +
        "    }\n" +
        "    float bestCost = 1e9;\n" +
        "    vec2 bestV = c[4].xy;\n" +
        "    for (int i = 0; i < 9; i++) {\n" +
        "        float sum = (i == 4) ? -1e-4 : 0.0;\n" +
        "        for (int j = 0; j < 9; j++) {\n" +
        "            sum += abs(c[i].x - c[j].x) + abs(c[i].y - c[j].y);\n" +
        "        }\n" +
        "        if (sum < bestCost) {\n" +
        "            bestCost = sum;\n" +
        "            bestV = c[i].xy;\n" +
        "        }\n" +
        "    }\n" +
        "    fragFlow = vec4(bestV, c[4].z, c[4].w);\n" +
        "}\n";

    // MEMC Pass 3: Compact 3x3 error- and luma-guided bilateral flow smoothing on level 0
    private static final String VFI_SMOOTH_FS =
        "#version 300 es\n" +
        "precision highp float;\n" +
        "in vec2 vUv;\n" +
        "uniform sampler2D uFlowTex;\n" +
        "uniform sampler2D uLumaTex;\n" +
        "uniform vec2 uFlowTexel;\n" +
        "uniform float uLayout;\n" +
        "out vec4 fragFlow;\n" +
        "void main() {\n" +
        "    vec2 eyeSize = uLayout < 0.5 ? vec2(1.0) : (uLayout < 1.5 ? vec2(0.5, 1.0) : vec2(1.0, 0.5));\n" +
        "    float eye = uLayout < 0.5 ? 0.0 : (uLayout < 1.5 ? step(0.5, vUv.x) : step(0.5, vUv.y));\n" +
        "    vec2 eyeMin = (1.0 - eyeSize) * eye + 0.5 * uFlowTexel;\n" +
        "    vec2 eyeMax = (1.0 - eyeSize) * eye + eyeSize - 0.5 * uFlowTexel;\n" +
        "    vec4 center = textureLod(uFlowTex, clamp(vUv, eyeMin, eyeMax), 0.0);\n" +
        "    float cl = textureLod(uLumaTex, clamp(vUv, eyeMin, eyeMax), 0.0).r;\n" +
        "    vec2 sumV = vec2(0.0);\n" +
        "    float sumW = 0.0;\n" +
        "    for (int dy = -1; dy <= 1; dy++) {\n" +
        "        for (int dx = -1; dx <= 1; dx++) {\n" +
        "            float sp = (dx == 0 && dy == 0) ? 1.0 : ((dx == 0 || dy == 0) ? 0.55 : 0.32);\n" +
        "            vec2 p = clamp(vUv + vec2(float(dx), float(dy)) * uFlowTexel, eyeMin, eyeMax);\n" +
        "            vec4 nf = textureLod(uFlowTex, p, 0.0);\n" +
        "            float nl = textureLod(uLumaTex, p, 0.0).r;\n" +
        "            float conf = 1.0 / (nf.z + 0.010);\n" +
        "            float photo = exp(-abs(nl - cl) * 22.0);\n" +
        "            float w = sp * conf * photo;\n" +
        "            sumV += nf.xy * w;\n" +
        "            sumW += w;\n" +
        "        }\n" +
        "    }\n" +
        "    fragFlow = vec4(sumV / max(sumW, 1e-5), center.z, center.w);\n" +
        "}\n";

    // MEMC Pass 4: 16x9 bidirectional cycle-consistency clash & global MAD reduction (RG8 for async PBO)
    private static final String VFI_CLASH_FS =
        "#version 300 es\n" +
        "precision highp float;\n" +
        "in vec2 vUv;\n" +
        "uniform sampler2D uFlowF;\n" +
        "uniform sampler2D uFlowB;\n" +
        "uniform vec2 uBaseTexel;\n" +
        "uniform vec2 uTileSpan;\n" +
        "uniform float uLayout;\n" +
        "out vec4 fragClash;\n" +
        "void main() {\n" +
        "    float clashSum = 0.0;\n" +
        "    float madSum = 0.0;\n" +
        "    float count = 0.0;\n" +
        "    for (int iy = -1; iy <= 1; iy++) {\n" +
        "        for (int ix = -1; ix <= 1; ix++) {\n" +
        "            vec2 p = vUv + vec2(float(ix), float(iy)) * (uTileSpan * 0.333);\n" +
        "            vec2 eyeSize = uLayout < 0.5 ? vec2(1.0) : (uLayout < 1.5 ? vec2(0.5, 1.0) : vec2(1.0, 0.5));\n" +
        "            float eye = uLayout < 0.5 ? 0.0 : (uLayout < 1.5 ? step(0.5, p.x) : step(0.5, p.y));\n" +
        "            vec2 eyeOrigin = (1.0 - eyeSize) * eye;\n" +
        "            vec2 localUv = (p - eyeOrigin) / eyeSize;\n" +
        "            if (localUv.x < 0.04 || localUv.x > 0.96 || localUv.y < 0.04 || localUv.y > 0.96) continue;\n" +
        "            vec4 f = textureLod(uFlowF, p, 0.0);\n" +
        "            vec2 targetUv = p + f.xy * uBaseTexel;\n" +
        "            vec2 targetLocal = (targetUv - eyeOrigin) / eyeSize;\n" +
        "            bool inBounds = targetLocal.x >= 0.015 && targetLocal.x <= 0.985\n" +
        "                         && targetLocal.y >= 0.015 && targetLocal.y <= 0.985;\n" +
        "            vec2 bVec = textureLod(uFlowB, targetUv, 0.0).xy;\n" +
        "            float cycleDist = length(f.xy + bVec);\n" +
        "            if (inBounds && cycleDist > 4.0 && f.z > 0.042 && f.w > 0.032) {\n" +
        "                clashSum += 1.0;\n" +
        "            }\n" +
        "            madSum += f.w;\n" +
        "            count += 1.0;\n" +
        "        }\n" +
        "    }\n" +
        "    float ratio = count > 0.5 ? (clashSum / count) : 0.0;\n" +
        "    float mad = count > 0.5 ? clamp((madSum / count) * 2.0, 0.0, 1.0) : 0.0;\n" +
        "    fragClash = vec4(ratio, mad, 0.0, 1.0);\n" +
        "}\n";

    // MEMC Pass 5: Source-resolution intermediate synthesis with static subtitle/logo ink lock,
    // 4-candidate bidirectional ray-landing velocity selector, opponent ray-divergence occlusion
    // weighting, and optional fused 5-tap RCAS sharpening for >6M px compositor layers.
    private static final String VFI_SYNTH_OES_FS =
        "#extension GL_OES_EGL_image_external : require\n" +
        "precision highp float;\n" +
        "uniform samplerExternalOES uOesA;\n" +
        "uniform samplerExternalOES uOesB;\n" +
        "uniform mat4 uTransformA;\n" +
        "uniform mat4 uTransformB;\n" +
        "uniform float uHdrA;\n" +
        "uniform float uHdrB;\n" +
        "uniform sampler2D uLumaA;\n" +
        "uniform sampler2D uLumaB;\n" +
        "uniform sampler2D uFlowF;\n" +
        "uniform sampler2D uFlowB;\n" +
        "uniform vec2 uBaseTexel;\n" +
        "uniform vec2 uSrcTexel;\n" +
        "uniform float uPhase;\n" +
        "uniform float uLayout;\n" +
        "uniform float uRcasStrength;\n" +
        "varying vec2 vUv;\n" +
        "// COLOR_TRANSFER\n" +
        "vec3 sampleOesA(vec2 uv, vec2 eyeMin, vec2 eyeMax) {\n" +
        "    vec2 p = clamp(uv, eyeMin, eyeMax);\n" +
        "    vec2 oesUv = (uTransformA * vec4(p.x, 1.0 - p.y, 0.0, 1.0)).xy;\n" +
        "    vec3 raw = texture2D(uOesA, oesUv).rgb;\n" +
        "    return uHdrA > 0.5 ? toSdrTransfer(raw, uHdrA) : raw;\n" +
        "}\n" +
        "vec3 sampleOesB(vec2 uv, vec2 eyeMin, vec2 eyeMax) {\n" +
        "    vec2 p = clamp(uv, eyeMin, eyeMax);\n" +
        "    vec2 oesUv = (uTransformB * vec4(p.x, 1.0 - p.y, 0.0, 1.0)).xy;\n" +
        "    vec3 raw = texture2D(uOesB, oesUv).rgb;\n" +
        "    return uHdrB > 0.5 ? toSdrTransfer(raw, uHdrB) : raw;\n" +
        "}\n" +
        "void evalTrajectory(vec2 p, vec2 candPx, vec2 eyeMin, vec2 eyeMax,\n" +
        "                    inout vec2 bestV, inout float bestScore) {\n" +
        "    vec2 uvA = clamp(p - uPhase * candPx * uBaseTexel, eyeMin, eyeMax);\n" +
        "    vec2 uvB = clamp(p + (1.0 - uPhase) * candPx * uBaseTexel, eyeMin, eyeMax);\n" +
        "    vec2 fAtA = texture2D(uFlowF, uvA).xy;\n" +
        "    vec2 bAtB = -texture2D(uFlowB, uvB).xy;\n" +
        "    float rayA = abs(fAtA.x - candPx.x) + abs(fAtA.y - candPx.y);\n" +
        "    float rayB = abs(bAtB.x - candPx.x) + abs(bAtB.y - candPx.y);\n" +
        "    float ya = texture2D(uLumaA, uvA).r;\n" +
        "    float yb = texture2D(uLumaB, uvB).r;\n" +
        "    float score = abs(ya - yb) * 1.4 + 0.018 * min(rayA, rayB) + 0.004 * (rayA + rayB);\n" +
        "    if (score < bestScore) {\n" +
        "        bestScore = score;\n" +
        "        bestV = candPx;\n" +
        "    }\n" +
        "}\n" +
        "float computeStaticInkLock(vec2 p, vec2 eyeMin, vec2 eyeMax) {\n" +
        "    float laC = texture2D(uLumaA, p).r;\n" +
        "    float lbC = texture2D(uLumaB, p).r;\n" +
        "    float dc = abs(laC - lbC);\n" +
        "    if (dc >= 0.030) return 0.0;\n" +
        "    vec2 stepTexel = max(uSrcTexel, uBaseTexel);\n" +
        "    vec2 sx = vec2(stepTexel.x, 0.0);\n" +
        "    vec2 sy = vec2(0.0, stepTexel.y);\n" +
        "    float laL = texture2D(uLumaA, clamp(p - sx, eyeMin, eyeMax)).r;\n" +
        "    float lbL = texture2D(uLumaB, clamp(p - sx, eyeMin, eyeMax)).r;\n" +
        "    float laR = texture2D(uLumaA, clamp(p + sx, eyeMin, eyeMax)).r;\n" +
        "    float lbR = texture2D(uLumaB, clamp(p + sx, eyeMin, eyeMax)).r;\n" +
        "    float laU = texture2D(uLumaA, clamp(p - sy, eyeMin, eyeMax)).r;\n" +
        "    float lbU = texture2D(uLumaB, clamp(p - sy, eyeMin, eyeMax)).r;\n" +
        "    float laD = texture2D(uLumaA, clamp(p + sy, eyeMin, eyeMax)).r;\n" +
        "    float lbD = texture2D(uLumaB, clamp(p + sy, eyeMin, eyeMax)).r;\n" +
        "    float minNeighborDiff = min(min(abs(laL - lbL), abs(laR - lbR)), min(abs(laU - lbU), abs(laD - lbD)));\n" +
        "    float strokeDiff = 0.55 * dc + 0.45 * minNeighborDiff;\n" +
        "    if (strokeDiff >= 0.024) return 0.0;\n" +
        "    vec2 wx = 2.0 * sx;\n" +
        "    vec2 wy = 2.0 * sy;\n" +
        "    float laLL = texture2D(uLumaA, clamp(p - wx, eyeMin, eyeMax)).r;\n" +
        "    float laRR = texture2D(uLumaA, clamp(p + wx, eyeMin, eyeMax)).r;\n" +
        "    float laUU = texture2D(uLumaA, clamp(p - wy, eyeMin, eyeMax)).r;\n" +
        "    float laDD = texture2D(uLumaA, clamp(p + wy, eyeMin, eyeMax)).r;\n" +
        "    float lbLL = texture2D(uLumaB, clamp(p - wx, eyeMin, eyeMax)).r;\n" +
        "    float lbRR = texture2D(uLumaB, clamp(p + wx, eyeMin, eyeMax)).r;\n" +
        "    float lbUU = texture2D(uLumaB, clamp(p - wy, eyeMin, eyeMax)).r;\n" +
        "    float lbDD = texture2D(uLumaB, clamp(p + wy, eyeMin, eyeMax)).r;\n" +
        "    float minA = min(laC, min(min(min(laL, laR), min(laU, laD)), min(min(laLL, laRR), min(laUU, laDD))));\n" +
        "    float maxA = max(laC, max(max(max(laL, laR), max(laU, laD)), max(max(laLL, laRR), max(laUU, laDD))));\n" +
        "    float minB = min(lbC, min(min(min(lbL, lbR), min(lbU, lbD)), min(min(lbLL, lbRR), min(lbUU, lbDD))));\n" +
        "    float maxB = max(lbC, max(max(max(lbL, lbR), max(lbU, lbD)), max(max(lbLL, lbRR), max(lbUU, lbDD))));\n" +
        "    float spanA = maxA - minA;\n" +
        "    float spanB = maxB - minB;\n" +
        "    float span5 = min(spanA, spanB);\n" +
        // Opposite edges of a moving stroke can have equal contrast on either side of a gap.
        "    float edgeDiff = max(max(abs(laLL - lbLL), abs(laRR - lbRR)), max(abs(laUU - lbUU), abs(laDD - lbDD)));\n" +
        "    float spanMatch = max(edgeDiff, abs(spanA - spanB));\n" +
        "    float contrastGate = clamp((span5 - 0.42) / 0.18, 0.0, 1.0) * clamp(1.0 - spanMatch / 0.08, 0.0, 1.0);\n" +
        "    return clamp((1.0 - strokeDiff / 0.024) * contrastGate, 0.0, 1.0);\n" +
        "}\n" +
        "vec3 synthAt(vec2 p, vec2 eyeMin, vec2 eyeMax, out vec4 sharpUv, out float sharpPhase) {\n" +
        "    vec2 f0 = texture2D(uFlowF, p).xy;\n" +
        "    vec2 b0 = texture2D(uFlowB, p).xy;\n" +
        "    vec2 f1 = texture2D(uFlowF, clamp(p - uPhase * f0 * uBaseTexel, eyeMin, eyeMax)).xy;\n" +
        "    vec2 b1 = texture2D(uFlowB, clamp(p - (1.0 - uPhase) * b0 * uBaseTexel, eyeMin, eyeMax)).xy;\n" +
        "    vec2 bestV = f0;\n" +
        "    float bestScore = 1e9;\n" +
        "    evalTrajectory(p, f0, eyeMin, eyeMax, bestV, bestScore);\n" +
        "    evalTrajectory(p, -b0, eyeMin, eyeMax, bestV, bestScore);\n" +
        "    evalTrajectory(p, f1, eyeMin, eyeMax, bestV, bestScore);\n" +
        "    evalTrajectory(p, -b1, eyeMin, eyeMax, bestV, bestScore);\n" +
        "\n" +
        "    float inkLock = computeStaticInkLock(p, eyeMin, eyeMax);\n" +
        "    vec2 vFinal = bestV * (1.0 - inkLock);\n" +
        "\n" +
        "    vec2 uvA = clamp(p - uPhase * vFinal * uBaseTexel, eyeMin, eyeMax);\n" +
        "    vec2 uvB = clamp(p + (1.0 - uPhase) * vFinal * uBaseTexel, eyeMin, eyeMax);\n" +
        "    vec4 fa = texture2D(uFlowF, uvA);\n" +
        "    vec4 fb = texture2D(uFlowB, uvB);\n" +
        "    float rayDivA = (abs(fa.x - vFinal.x) + abs(fa.y - vFinal.y)) * 0.025;\n" +
        "    float rayDivB = (abs(-fb.x - vFinal.x) + abs(-fb.y - vFinal.y)) * 0.025;\n" +
        "    float errSideA = rayDivA + fa.z * 0.35;\n" +
        "    float errSideB = rayDivB + fb.z * 0.35;\n" +
        "\n" +
        "    vec3 colA = sampleOesA(uvA, eyeMin, eyeMax);\n" +
        "    vec3 colB = sampleOesB(uvB, eyeMin, eyeMax);\n" +
        // Keep the actual sample time when both directions agree. Only penalize unreliable sides.
        "    const float reliable = 0.095;\n" +
        "    float wa = (1.0 - uPhase) * max(errSideB, reliable);\n" +
        "    float wb = uPhase * max(errSideA, reliable);\n" +
        "    float tOcc = wb / (wa + wb);\n" +
        "    vec3 warped = mix(colA, colB, tOcc);\n" +
        "\n" +
        "    float bothBad = min(errSideA, errSideB);\n" +
        "    float fallback = clamp((bothBad - reliable) / 0.075, 0.0, 1.0);\n" +
        // Don't mix in two unwarped silhouettes when the motion-compensated samples agree.
        "    vec3 delta = abs(colA - colB);\n" +
        "    fallback *= smoothstep(0.035, 0.20, max(delta.r, max(delta.g, delta.b)));\n" +
        "    if (fallback > 0.001) {\n" +
        "        vec3 statCol = mix(sampleOesA(p, eyeMin, eyeMax), sampleOesB(p, eyeMin, eyeMax), uPhase);\n" +
        "        warped = mix(warped, statCol, fallback);\n" +
        "    }\n" +
        // Follow the dominant sample when sharpening, including the unwarped fallback.
        "    sharpUv = fallback > 0.5 ? vec4(p, p) : vec4(uvA, uvB);\n" +
        "    sharpPhase = fallback > 0.5 ? uPhase : tOcc;\n" +
        "    return clamp(warped, 0.0, 1.0);\n" +
        "}\n" +
        "float sharpLuma(vec4 uv, float phase, vec2 offset, vec2 eyeMin, vec2 eyeMax) {\n" +
        // Motion discontinuities should not select a coarse mip for a one-pixel gradient.
        "    float a = texture2D(uLumaA, clamp(uv.xy + offset, eyeMin, eyeMax), -8.0).r;\n" +
        "    float b = texture2D(uLumaB, clamp(uv.zw + offset, eyeMin, eyeMax), -8.0).r;\n" +
        "    return mix(a, b, phase);\n" +
        "}\n" +
        "void main() {\n" +
        "    vec2 eyeSize = uLayout < 0.5 ? vec2(1.0) : (uLayout < 1.5 ? vec2(0.5, 1.0) : vec2(1.0, 0.5));\n" +
        "    float eye = uLayout < 0.5 ? 0.0 : (uLayout < 1.5 ? step(0.5, vUv.x) : step(0.5, vUv.y));\n" +
        "    vec2 eyeMin = (1.0 - eyeSize) * eye + 0.5 * uSrcTexel;\n" +
        "    vec2 eyeMax = (1.0 - eyeSize) * eye + eyeSize - 0.5 * uSrcTexel;\n" +
        "    vec4 sharpUv;\n" +
        "    float sharpPhase;\n" +
        "    vec3 c = synthAt(vUv, eyeMin, eyeMax, sharpUv, sharpPhase);\n" +
        "    if (uRcasStrength > 0.01) {\n" +
        "        float yc = dot(c, vec3(0.2126, 0.7152, 0.0722));\n" +
        "        float yn = sharpLuma(sharpUv, sharpPhase, vec2(0.0, -uSrcTexel.y), eyeMin, eyeMax);\n" +
        "        float ys = sharpLuma(sharpUv, sharpPhase, vec2(0.0,  uSrcTexel.y), eyeMin, eyeMax);\n" +
        "        float yw = sharpLuma(sharpUv, sharpPhase, vec2(-uSrcTexel.x, 0.0), eyeMin, eyeMax);\n" +
        "        float ye = sharpLuma(sharpUv, sharpPhase, vec2( uSrcTexel.x, 0.0), eyeMin, eyeMax);\n" +
        "        float mn5 = min(yc, min(min(yn, ys), min(yw, ye)));\n" +
        "        float mx5 = max(yc, max(max(yn, ys), max(yw, ye)));\n" +
        "        float noiseGate = smoothstep(0.018, 0.065, mx5 - mn5);\n" +
        "        float sharp = clamp((yc - 0.25 * (yn + ys + yw + ye)) * 0.32 * uRcasStrength * noiseGate, -0.04, 0.04);\n" +
        "        c = clamp(c + vec3(sharp), 0.0, 1.0);\n" +
        "    }\n" +
        "    gl_FragColor = vec4(c, 1.0);\n" +
        "}\n";

    private final boolean isEs3;
    private final FloatBuffer quad;
    private final String hdrSource;
    private final String dualHdrHelperSource;
    private final Anime4kEngine animeEngine;

    private int srMode = SR_MODE_OFF;
    private float srStrength = 2.2f;
    private int animeTier = Anime4kEngine.TIER_OFF;
    private int vfiMode = VFI_MODE_OFF;

    // High-pixel-target RGBA8 prepass GL resources (allocated only on >6M px targets such as PICO 7680x2160)
    private int prepassProg, prepassPos, prepassOes, prepassTransform, prepassTexel, prepassStrength, prepassLayout, prepassHdr;
    private int prepassHdrProg, prepassHdrPos, prepassHdrOes, prepassHdrTransform, prepassHdrTexel, prepassHdrStrength, prepassHdrLayout, prepassHdrU;
    private boolean prepassHdrProgFailed, prepassTenBitFailed;
    private int prepassW, prepassH;
    private boolean prepassTenBit;
    private int prepassTex, prepassFbo;
    private long prepassBakedSeq = -1L;
    private int prepassBakedOes;
    private int prepassBakedGen = -1;
    private int prepassBakedSrcW, prepassBakedSrcH, prepassBakedLayout;
    private float prepassBakedStrength = -1f, prepassBakedHdr = -1f;
    private boolean prepassReady;
    private boolean lastPrepassWasAnime;

    // MEMC GL programs & uniforms (allocated lazily only when VFI is enabled)
    private boolean vfiUnsupported;
    private int vfiLumaProg, vfiLumaPos, vfiLumaOes, vfiLumaTransform, vfiLumaHalfTexel, vfiLumaLayout, vfiLumaHdr;
    private int vfiSearchProg, vfiSearchPos, vfiSearchSrc, vfiSearchDst, vfiSearchPrev, vfiSearchMip,
                vfiSearchLevelTexel, vfiSearchPrevTexel, vfiSearchHasParent, vfiSearchCompact,
                vfiSearchWide, vfiSearchSubpixel, vfiSearchLayout;
    private int vfiMedianProg, vfiMedianPos, vfiMedianFlow, vfiMedianTexel, vfiMedianLayout;
    private int vfiSmoothProg, vfiSmoothPos, vfiSmoothFlow, vfiSmoothLuma, vfiSmoothTexel, vfiSmoothLayout;
    private int vfiClashProg, vfiClashPos, vfiClashFlowF, vfiClashFlowB, vfiClashBaseTexel, vfiClashTileSpan, vfiClashLayout;
    private int vfiSynthProg, vfiSynthPos, vfiSynthOesA, vfiSynthOesB, vfiSynthTransformA, vfiSynthTransformB,
                vfiSynthHdrA, vfiSynthHdrB, vfiSynthLumaA, vfiSynthLumaB, vfiSynthFlowF, vfiSynthFlowB,
                vfiSynthBaseTexel, vfiSynthSrcTexel, vfiSynthPhase, vfiSynthLayout, vfiSynthRcas;
    private int vfiSynthHdrProg, vfiSynthHdrPos, vfiSynthHdrOesA, vfiSynthHdrOesB, vfiSynthHdrTransformA, vfiSynthHdrTransformB,
                vfiSynthHdrHdrA, vfiSynthHdrHdrB, vfiSynthHdrLumaA, vfiSynthHdrLumaB, vfiSynthHdrFlowF, vfiSynthHdrFlowB,
                vfiSynthHdrBaseTexel, vfiSynthHdrSrcTexel, vfiSynthHdrPhase, vfiSynthHdrLayout, vfiSynthHdrRcas;
    private boolean vfiSynthHdrProgFailed;
    private int vfiLuma2dProg, vfiLuma2dPos, vfiLuma2dTex, vfiLuma2dTransform, vfiLuma2dHalfTexel, vfiLuma2dLayout, vfiLuma2dHdr;
    private int vfiSynth2dProg, vfiSynth2dPos, vfiSynth2dTexA, vfiSynth2dTexB, vfiSynth2dTransformA, vfiSynth2dTransformB,
                vfiSynth2dHdrA, vfiSynth2dHdrB, vfiSynth2dLumaA, vfiSynth2dLumaB, vfiSynth2dFlowF, vfiSynth2dFlowB,
                vfiSynth2dBaseTexel, vfiSynth2dSrcTexel, vfiSynth2dPhase, vfiSynth2dLayout, vfiSynth2dRcas;
    private int vfiSynth2dHdrProg, vfiSynth2dHdrPos, vfiSynth2dHdrTexA, vfiSynth2dHdrTexB, vfiSynth2dHdrTransformA, vfiSynth2dHdrTransformB,
                vfiSynth2dHdrHdrA, vfiSynth2dHdrHdrB, vfiSynth2dHdrLumaA, vfiSynth2dHdrLumaB, vfiSynth2dHdrFlowF, vfiSynth2dHdrFlowB,
                vfiSynth2dHdrBaseTexel, vfiSynth2dHdrSrcTexel, vfiSynth2dHdrPhase, vfiSynth2dHdrLayout, vfiSynth2dHdrRcas;
    private boolean vfiSynth2dHdrProgFailed;

    // Optional 4-slot 2D RGB ring for external stereo OES producers (e.g. PICO B3110 NPU Mono2Stereo + VFI)
    private int extRingW, extRingH, extRingWriteIdx, extRingCount;
    private boolean extRingTenBit, extRingPreserveHdr, vfiOutTenBit;
    private final int[] extRingTex = new int[EXT_RING_SLOTS];
    private final int[] extRingFbo = new int[EXT_RING_SLOTS];
    private final long[] extRingSeq = new long[EXT_RING_SLOTS];
    private final long[] extRingPtsUs = new long[EXT_RING_SLOTS];
    private final long[] extRingArrivalNs = new long[EXT_RING_SLOTS];

    // MEMC pyramid & flow FBOs
    private int vfiSrcW, vfiSrcH, vfiBaseW, vfiBaseH, vfiLevels;
    private final int[] vfiLvlW = new int[VFI_MAX_LEVELS];
    private final int[] vfiLvlH = new int[VFI_MAX_LEVELS];
    private final int[] vfiFlowW = new int[VFI_MAX_LEVELS];
    private final int[] vfiFlowH = new int[VFI_MAX_LEVELS];
    private int vfiLumaTexA, vfiLumaFboA;
    private int vfiLumaTexB, vfiLumaFboB;
    private final int[] vfiPyrTexA = new int[VFI_MAX_LEVELS];
    private final int[] vfiPyrFboA = new int[VFI_MAX_LEVELS];
    private final int[] vfiPyrTexB = new int[VFI_MAX_LEVELS];
    private final int[] vfiPyrFboB = new int[VFI_MAX_LEVELS];
    private int vfiFinalFlowTexF, vfiFinalFlowFboF;
    private int vfiFinalFlowTexB, vfiFinalFlowFboB;
    private int vfiClashTex, vfiClashFbo;
    private int vfiClashPbo;
    private long vfiClashFence;
    private boolean vfiClashPackPending;
    private final byte[] vfiClashScratch = new byte[CLASH_BYTES];

    // MEMC source-resolution output target & cached pair state
    private int vfiOutW, vfiOutH;
    private int vfiOutTex, vfiOutFbo;
    private long vfiFlowPairSeqA = -1L, vfiFlowPairSeqB = -1L;
    private int vfiFlowGen = -1;
    private boolean vfiFlowReady;
    private VfiFrameRing.Slot vfiFlowSlotA, vfiFlowSlotB;
    private int vfiFlowLayout;
    private boolean vfiClashEvaluated;
    private boolean vfiHolding;
    private float vfiLastClashRatio;
    private float vfiLastMad;
    private long vfiOutPairSeqA = -1L, vfiOutPairSeqB = -1L;
    private int vfiOutGen = -1;
    private float vfiOutPhase = -1f;
    private float vfiOutSharpness;
    private boolean vfiOutPreserveHdr;
    private boolean vfiOutReady;

    private int dummyZeroTex;

    NativeVideoEnhancePipeline(boolean isEs3, FloatBuffer quad, String hdrSource) {
        this.isEs3 = isEs3;
        this.quad = quad;
        this.hdrSource = hdrSource != null ? hdrSource : "";
        this.animeEngine = new Anime4kEngine(isEs3, quad, this.hdrSource);
        // Build a reusable parameterized helper toSdrTransfer(vec3 code, float transfer) from hdrSource
        // so VFI_SYNTH_OES_FS can independently tone-map Frame A and Frame B without uniform collision.
        if (this.hdrSource.contains("vec3 toSdr(vec3 code)")) {
            String body = this.hdrSource
                .replace("uniform float uHdrTransfer;", "")
                .replace("vec3 toSdr(vec3 code)", "vec3 toSdrTransfer(vec3 code, float xfer)")
                .replace("uHdrTransfer", "xfer");
            this.dualHdrHelperSource = body;
        } else {
            this.dualHdrHelperSource = "vec3 toSdrTransfer(vec3 code, float xfer) { return code; }\n";
        }
    }

    void configure(int srMode, float srStrength) {
        int defaultTier = srMode == SR_MODE_ANIME_CNN ? Anime4kEngine.TIER_SMALL : Anime4kEngine.TIER_OFF;
        configure(srMode, srStrength, defaultTier, this.vfiMode);
    }

    void configure(int srMode, float srStrength, int animeTier, int vfiMode) {
        this.srMode = Math.max(SR_MODE_OFF, Math.min(SR_MODE_ANIME_CNN, srMode));
        this.srStrength = Math.max(0f, Math.min(4f, srStrength));
        int nextTier = this.srMode == SR_MODE_ANIME_CNN
            ? Math.max(Anime4kEngine.TIER_SMALL, Math.min(Anime4kEngine.TIER_MEDIUM, animeTier))
            : Anime4kEngine.TIER_OFF;
        this.animeTier = nextTier;
        animeEngine.onConfigTierChanged(nextTier);
        int nextVfi = isEs3 ? Math.max(VFI_MODE_OFF, Math.min(VFI_MODE_FULL_FPS, vfiMode)) : VFI_MODE_OFF;
        boolean vfiTurnedOff = (this.vfiMode != VFI_MODE_OFF && nextVfi == VFI_MODE_OFF);
        this.vfiMode = nextVfi;
        if (this.srMode != SR_MODE_ANIME_CNN) {
            lastPrepassWasAnime = false;
        }
        if (this.srMode == SR_MODE_OFF) {
            prepassReady = false;
            prepassBakedSeq = -1L;
            lastPrepassWasAnime = false;
            releasePrepassTarget();
        }
        if (vfiTurnedOff) {
            resetVfiPairState();
            releaseVfiTargets();
            releaseExtRingTargets();
        }
    }

    int srMode() { return srMode; }
    float srStrength() { return srStrength; }
    int animeTier() { return animeTier; }
    boolean prepassIsAnime() { return lastPrepassWasAnime && animeEngine.isReady(); }
    boolean hasFusedSharpness(int texture) { return texture != 0 && texture == vfiOutTex && vfiOutSharpness > 0.01f; }
    int vfiMode() { return vfiUnsupported ? VFI_MODE_OFF : vfiMode; }
    boolean isVfiHolding() { return vfiHolding; }
    float lastClashRatio() { return vfiLastClashRatio; }

    int animeLumaTexture() { return ensureDummyZeroTex(); }

    int prepassRgbTexture() {
        if (lastPrepassWasAnime && animeEngine.isReady()) {
            return animeEngine.outputTexture();
        }
        return prepassTex != 0 ? prepassTex : ensureDummyZeroTex();
    }

    int vfiRgbTexture() { return vfiOutTex != 0 ? vfiOutTex : ensureDummyZeroTex(); }
    int vfiBaseLumaATexture() { return vfiLumaTexA != 0 ? vfiLumaTexA : ensureDummyZeroTex(); }

    void resetAllState() {
        animeEngine.resetFrameCache();
        prepassReady = false;
        prepassBakedSeq = -1L;
        prepassBakedGen = -1;
        lastPrepassWasAnime = false;
        resetVfiPairState();
    }

    /**
     * Runs genuine MIT Anime4K v4.0.1 Mode B (Clamp_Highlights + Restore_CNN_Soft + Upscale_CNN_x2)
     * once per decoded video frame into an SDR RGBA8 texture for 1-tap sampling in FlatVideo.frag.
     */
    boolean prepareAnime4kRgb(VideoOutput.Input input, int gen) {
        if (!isEs3 || srMode != SR_MODE_ANIME_CNN || animeTier <= Anime4kEngine.TIER_OFF) {
            lastPrepassWasAnime = false;
            return false;
        }
        boolean ok = animeEngine.prepareFrame(input, gen, animeTier);
        lastPrepassWasAnime = ok;
        return ok;
    }

    void resetVfiPairState() {
        vfiFlowSlotA = vfiFlowSlotB = null;
        vfiFlowPairSeqA = -1L;
        vfiFlowPairSeqB = -1L;
        vfiFlowGen = -1;
        vfiFlowReady = false;
        vfiClashEvaluated = false;
        vfiHolding = false;
        vfiOutPairSeqA = -1L;
        vfiOutPairSeqB = -1L;
        vfiOutGen = -1;
        vfiOutPhase = -1f;
        vfiOutReady = false;
        if (vfiClashFence != 0L) {
            GLES30.glDeleteSync(vfiClashFence);
            vfiClashFence = 0L;
        }
        vfiClashPackPending = false;
        extRingCount = 0;
        extRingWriteIdx = 0;
    }

    /** Captures an external stereo OES frame (e.g. B3110 NPU Mono2Stereo output) into the 4-slot 2D VFI ring. */
    boolean ingestExternalStereoOes(int oesTex, float[] matrix, int hdrTransfer, int sbsW, int sbsH,
                                    long ptsUs, long seq, long nowNs) {
        return ingestExternalStereoOes(oesTex, matrix, hdrTransfer, sbsW, sbsH, ptsUs, seq, nowNs, false);
    }

    boolean ingestExternalStereoOes(int oesTex, float[] matrix, int hdrTransfer, int sbsW, int sbsH,
                                    long ptsUs, long seq, long nowNs, boolean preserveHdr) {
        if (!isEs3 || vfiUnsupported || vfiMode == VFI_MODE_OFF || oesTex == 0 || sbsW < 64 || sbsH < 64) {
            return false;
        }
        try {
            // Cap SBS snapshot to <=2560x1080 so NPU+GPU simultaneous bandwidth stays well inside 90Hz budget
            int targetW = sbsW;
            int targetH = sbsH;
            long maxPx = 2_764_800L;
            if ((long) targetW * targetH > maxPx) {
                double scale = Math.sqrt((double) maxPx / ((double) targetW * targetH));
                targetW = Math.max(128, ((int) Math.round(targetW * scale)) & ~3);
                targetH = Math.max(64, ((int) Math.round(targetH * scale)) & ~1);
            }
            boolean useHdrProg = preserveHdr && ensurePrepassHdrProgram();
            if (preserveHdr && !useHdrProg) {
                return false;
            }
            if (!useHdrProg) ensurePrepassProgram();
            ensureExtRingTargets(targetW, targetH);
            if (preserveHdr && !extRingTenBit) {
                return false;
            }
            if (extRingPreserveHdr != preserveHdr) {
                extRingCount = 0;
                extRingWriteIdx = 0;
                vfiFlowReady = false;
                vfiOutReady = false;
                extRingPreserveHdr = preserveHdr;
            }

            int idx = extRingWriteIdx;
            extRingWriteIdx = (extRingWriteIdx + 1) % EXT_RING_SLOTS;
            if (extRingCount < EXT_RING_SLOTS) extRingCount++;

            glBindFramebuffer(GL_FRAMEBUFFER, extRingFbo[idx]);
            glViewport(0, 0, extRingW, extRingH);
            glUseProgram(useHdrProg ? prepassHdrProg : prepassProg);
            glActiveTexture(GL_TEXTURE0);
            glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, oesTex);
            glUniform1i(useHdrProg ? prepassHdrOes : prepassOes, 0);
            glUniformMatrix4fv(useHdrProg ? prepassHdrTransform : prepassTransform, 1, false, matrix, 0);
            glUniform2f(useHdrProg ? prepassHdrTexel : prepassTexel, 1f / extRingW, 1f / extRingH);
            glUniform1f(useHdrProg ? prepassHdrStrength : prepassStrength, 0f);
            glUniform1f(useHdrProg ? prepassHdrLayout : prepassLayout, 1f);
            int hdrLoc = useHdrProg ? prepassHdrU : prepassHdr;
            if (hdrLoc >= 0) glUniform1f(hdrLoc, hdrTransfer);
            drawQuad(useHdrProg ? prepassHdrPos : prepassPos);
            glBindFramebuffer(GL_FRAMEBUFFER, 0);

            extRingSeq[idx] = seq;
            extRingPtsUs[idx] = ptsUs;
            extRingArrivalNs[idx] = nowNs;
            return true;
        } catch (RuntimeException e) {
            Log.w(TAG, "ingestExternalStereoOes failed", e);
            glBindFramebuffer(GL_FRAMEBUFFER, 0);
            return false;
        }
    }

    /** Synthesizes or snaps a stereo SBS frame from the 4-slot external 2D ring for B3110 Mono2Stereo + VFI. */
    int synthesizeExternalStereoAt(long targetPtsUs, int gen, boolean reuseLast, float fusedRcasStrength) {
        return synthesizeExternalStereoAt(targetPtsUs, gen, reuseLast, fusedRcasStrength, false);
    }

    int synthesizeExternalStereoAt(long targetPtsUs, int gen, boolean reuseLast, float fusedRcasStrength, boolean preserveHdr) {
        if (!isEs3 || vfiUnsupported || vfiMode == VFI_MODE_OFF || extRingCount == 0 || extRingW < 64 || extRingH < 64) {
            return 0;
        }
        if (extRingPreserveHdr != preserveHdr || (preserveHdr && !extRingTenBit)) {
            return 0;
        }
        int lower = -1;
        int upper = -1;
        int latest = -1;
        for (int k = 0; k < extRingCount; k++) {
            int idx = (extRingWriteIdx - 1 - k + EXT_RING_SLOTS * 2) % EXT_RING_SLOTS;
            long pts = extRingPtsUs[idx];
            if (latest < 0 || pts > extRingPtsUs[latest]) latest = idx;
            if (pts <= targetPtsUs && (lower < 0 || pts > extRingPtsUs[lower])) lower = idx;
            if (pts > targetPtsUs && (upper < 0 || pts < extRingPtsUs[upper])) upper = idx;
        }
        if (lower < 0 || upper < 0) {
            return latest >= 0 ? extRingTex[latest] : 0;
        }
        long spanUs = extRingPtsUs[upper] - extRingPtsUs[lower];
        if (spanUs < 28_500L || spanUs > 165_000L) {
            return (targetPtsUs - extRingPtsUs[lower]) * 2L >= spanUs ? extRingTex[upper] : extRingTex[lower];
        }
        float phase = Math.max(0f, Math.min(1f, (float) (targetPtsUs - extRingPtsUs[lower]) / (float) spanUs));
        if (phase <= 0.045f) return extRingTex[lower];
        if (phase >= 0.955f) return extRingTex[upper];

        long seqA = extRingSeq[lower];
        long seqB = extRingSeq[upper];
        int texA = extRingTex[lower];
        int texB = extRingTex[upper];
        try {
            ensureVfiPrograms();
            ensureVfi2dPrograms();
            ensureVfiTargets(extRingW, extRingH);
            if (!vfiFlowReady || vfiFlowSlotB != null || vfiFlowPairSeqA != seqA || vfiFlowPairSeqB != seqB || vfiFlowGen != gen) {
                vfiFlowReady = false;
                vfiFlowSlotA = vfiFlowSlotB = null;
                extractVfiLuma2d(vfiLumaFboA, vfiLumaTexA, texA, extRingW, extRingH, 1);
                extractVfiLuma2d(vfiLumaFboB, vfiLumaTexB, texB, extRingW, extRingH, 1);
                runFlowPyramid(vfiLumaTexA, vfiLumaTexB, vfiFinalFlowFboF, 1);
                runFlowPyramid(vfiLumaTexB, vfiLumaTexA, vfiFinalFlowFboB, 1);

                glBindFramebuffer(GL_FRAMEBUFFER, vfiClashFbo);
                glViewport(0, 0, CLASH_W, CLASH_H);
                glUseProgram(vfiClashProg);
                glActiveTexture(GL_TEXTURE0);
                glBindTexture(GL_TEXTURE_2D, vfiFinalFlowTexF);
                glUniform1i(vfiClashFlowF, 0);
                glActiveTexture(GL_TEXTURE1);
                glBindTexture(GL_TEXTURE_2D, vfiFinalFlowTexB);
                glUniform1i(vfiClashFlowB, 1);
                glUniform2f(vfiClashBaseTexel, 1f / vfiBaseW, 1f / vfiBaseH);
                glUniform2f(vfiClashTileSpan, 1f / CLASH_W, 1f / CLASH_H);
                glUniform1f(vfiClashLayout, 1f);
                drawQuad(vfiClashPos);

                if (vfiClashFence != 0L) { GLES30.glDeleteSync(vfiClashFence); vfiClashFence = 0L; }
                GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, vfiClashPbo);
                GLES30.glReadPixels(0, 0, CLASH_W, CLASH_H, GLES30.GL_RG, GL_UNSIGNED_BYTE, 0);
                GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, 0);
                vfiClashFence = GLES30.glFenceSync(GLES30.GL_SYNC_GPU_COMMANDS_COMPLETE, 0);
                vfiClashPackPending = true;
                vfiClashEvaluated = false;
                glActiveTexture(GL_TEXTURE0);
                glBindFramebuffer(GL_FRAMEBUFFER, 0);
                glFlush();

                vfiFlowPairSeqA = seqA;
                vfiFlowPairSeqB = seqB;
                vfiFlowGen = gen;
                vfiFlowReady = true;
                vfiOutReady = false;
            }
            resolveClashHoldIfNeeded();
            if (vfiHolding) {
                return phase < 0.5f ? texA : texB;
            }
            if (reuseLast && vfiOutReady && vfiOutSharpness == fusedRcasStrength &&
                vfiOutPairSeqA == seqA && vfiOutPairSeqB == seqB && vfiOutGen == gen) {
                return vfiOutTex;
            }
            ensureVfiOutTarget(extRingW, extRingH);
            if (preserveHdr && !vfiOutTenBit) {
                return phase < 0.5f ? texA : texB;
            }
            boolean useHdr2d = preserveHdr && ensureVfiSynth2dHdrProgram();
            if (preserveHdr && !useHdr2d) {
                return phase < 0.5f ? texA : texB;
            }
            glBindFramebuffer(GL_FRAMEBUFFER, vfiOutFbo);
            glViewport(0, 0, extRingW, extRingH);
            glUseProgram(useHdr2d ? vfiSynth2dHdrProg : vfiSynth2dProg);
            glActiveTexture(GL_TEXTURE0); glBindTexture(GL_TEXTURE_2D, texA); glUniform1i(useHdr2d ? vfiSynth2dHdrTexA : vfiSynth2dTexA, 0);
            glActiveTexture(GL_TEXTURE1); glBindTexture(GL_TEXTURE_2D, texB); glUniform1i(useHdr2d ? vfiSynth2dHdrTexB : vfiSynth2dTexB, 1);
            glActiveTexture(GL_TEXTURE2); glBindTexture(GL_TEXTURE_2D, vfiLumaTexA); glUniform1i(useHdr2d ? vfiSynth2dHdrLumaA : vfiSynth2dLumaA, 2);
            glActiveTexture(GL_TEXTURE3); glBindTexture(GL_TEXTURE_2D, vfiLumaTexB); glUniform1i(useHdr2d ? vfiSynth2dHdrLumaB : vfiSynth2dLumaB, 3);
            glActiveTexture(GL_TEXTURE4); glBindTexture(GL_TEXTURE_2D, vfiFinalFlowTexF); glUniform1i(useHdr2d ? vfiSynth2dHdrFlowF : vfiSynth2dFlowF, 4);
            glActiveTexture(GL_TEXTURE5); glBindTexture(GL_TEXTURE_2D, vfiFinalFlowTexB); glUniform1i(useHdr2d ? vfiSynth2dHdrFlowB : vfiSynth2dFlowB, 5);
            glUniformMatrix4fv(useHdr2d ? vfiSynth2dHdrTransformA : vfiSynth2dTransformA, 1, false, FLIP_Y_MATRIX, 0);
            glUniformMatrix4fv(useHdr2d ? vfiSynth2dHdrTransformB : vfiSynth2dTransformB, 1, false, FLIP_Y_MATRIX, 0);
            glUniform1f(useHdr2d ? vfiSynth2dHdrHdrA : vfiSynth2dHdrA, 0f);
            glUniform1f(useHdr2d ? vfiSynth2dHdrHdrB : vfiSynth2dHdrB, 0f);
            glUniform2f(useHdr2d ? vfiSynth2dHdrBaseTexel : vfiSynth2dBaseTexel, 1f / vfiBaseW, 1f / vfiBaseH);
            glUniform2f(useHdr2d ? vfiSynth2dHdrSrcTexel : vfiSynth2dSrcTexel, 1f / extRingW, 1f / extRingH);
            glUniform1f(useHdr2d ? vfiSynth2dHdrPhase : vfiSynth2dPhase, phase);
            glUniform1f(useHdr2d ? vfiSynth2dHdrLayout : vfiSynth2dLayout, 1f);
            int rcas2dLoc = useHdr2d ? vfiSynth2dHdrRcas : vfiSynth2dRcas;
            glUniform1f(rcas2dLoc, Math.max(0f, fusedRcasStrength));
            drawQuad(useHdr2d ? vfiSynth2dHdrPos : vfiSynth2dPos);
            glFlush();
            glActiveTexture(GL_TEXTURE0);
            glBindFramebuffer(GL_FRAMEBUFFER, 0);
            vfiOutPairSeqA = seqA;
            vfiOutPairSeqB = seqB;
            vfiOutSharpness = rcas2dLoc >= 0 ? fusedRcasStrength : 0f;
            vfiOutGen = gen;
            vfiOutPhase = phase;
            vfiOutReady = true;
            return vfiOutTex;
        } catch (RuntimeException e) {
            Log.w(TAG, "synthesizeExternalStereoAt failed", e);
            glActiveTexture(GL_TEXTURE0);
            glBindFramebuffer(GL_FRAMEBUFFER, 0);
            return phase < 0.5f ? texA : texB;
        }
    }

    int extStereoRingCount() { return extRingCount; }
    long extStereoLatestPtsUs() {
        if (extRingCount == 0) return -1L;
        int idx = (extRingWriteIdx - 1 + EXT_RING_SLOTS) % EXT_RING_SLOTS;
        return extRingPtsUs[idx];
    }
    long extStereoLatestArrivalNs() {
        if (extRingCount == 0) return 0L;
        int idx = (extRingWriteIdx - 1 + EXT_RING_SLOTS) % EXT_RING_SLOTS;
        return extRingArrivalNs[idx];
    }

    private void extractVfiLuma2d(int fbo, int tex, int src2dTex, int srcW, int srcH, int layout) {
        glBindFramebuffer(GL_FRAMEBUFFER, fbo);
        glViewport(0, 0, vfiBaseW, vfiBaseH);
        glUseProgram(vfiLuma2dProg);
        glActiveTexture(GL_TEXTURE0);
        glBindTexture(GL_TEXTURE_2D, src2dTex);
        glUniform1i(vfiLuma2dTex, 0);
        glUniformMatrix4fv(vfiLuma2dTransform, 1, false, FLIP_Y_MATRIX, 0);
        glUniform2f(vfiLuma2dHalfTexel, 0.5f / Math.max(1, srcW), 0.5f / Math.max(1, srcH));
        glUniform1f(vfiLuma2dLayout, layout);
        if (vfiLuma2dHdr >= 0) glUniform1f(vfiLuma2dHdr, 0f);
        drawQuad(vfiLuma2dPos);
        glBindTexture(GL_TEXTURE_2D, tex);
        glGenerateMipmap(GL_TEXTURE_2D);
        glBindTexture(GL_TEXTURE_2D, 0);
    }

    private void ensureVfi2dPrograms() {
        if (vfiLuma2dProg != 0 && vfiSynth2dProg != 0) return;
        String luma2dFs = VFI_LUMA_OES_FS
            .replace("#extension GL_OES_EGL_image_external : require\n", "")
            .replace("samplerExternalOES", "sampler2D")
            .replace("// COLOR_TRANSFER", hdrSource);
        vfiLuma2dProg = link(QUAD_VS, luma2dFs);
        vfiLuma2dPos = glGetAttribLocation(vfiLuma2dProg, "aPosition");
        vfiLuma2dTex = glGetUniformLocation(vfiLuma2dProg, "uOesTex");
        vfiLuma2dTransform = glGetUniformLocation(vfiLuma2dProg, "uTransform");
        vfiLuma2dHalfTexel = glGetUniformLocation(vfiLuma2dProg, "uSrcHalfTexel");
        vfiLuma2dLayout = glGetUniformLocation(vfiLuma2dProg, "uLayout");
        vfiLuma2dHdr = glGetUniformLocation(vfiLuma2dProg, "uHdrTransfer");

        String synth2dFs = VFI_SYNTH_OES_FS
            .replace("#extension GL_OES_EGL_image_external : require\n", "")
            .replace("samplerExternalOES", "sampler2D")
            .replace("// COLOR_TRANSFER", dualHdrHelperSource);
        vfiSynth2dProg = link(QUAD_VS, synth2dFs);
        vfiSynth2dPos = glGetAttribLocation(vfiSynth2dProg, "aPosition");
        vfiSynth2dTexA = glGetUniformLocation(vfiSynth2dProg, "uOesA");
        vfiSynth2dTexB = glGetUniformLocation(vfiSynth2dProg, "uOesB");
        vfiSynth2dTransformA = glGetUniformLocation(vfiSynth2dProg, "uTransformA");
        vfiSynth2dTransformB = glGetUniformLocation(vfiSynth2dProg, "uTransformB");
        vfiSynth2dHdrA = glGetUniformLocation(vfiSynth2dProg, "uHdrA");
        vfiSynth2dHdrB = glGetUniformLocation(vfiSynth2dProg, "uHdrB");
        vfiSynth2dLumaA = glGetUniformLocation(vfiSynth2dProg, "uLumaA");
        vfiSynth2dLumaB = glGetUniformLocation(vfiSynth2dProg, "uLumaB");
        vfiSynth2dFlowF = glGetUniformLocation(vfiSynth2dProg, "uFlowF");
        vfiSynth2dFlowB = glGetUniformLocation(vfiSynth2dProg, "uFlowB");
        vfiSynth2dBaseTexel = glGetUniformLocation(vfiSynth2dProg, "uBaseTexel");
        vfiSynth2dSrcTexel = glGetUniformLocation(vfiSynth2dProg, "uSrcTexel");
        vfiSynth2dPhase = glGetUniformLocation(vfiSynth2dProg, "uPhase");
        vfiSynth2dLayout = glGetUniformLocation(vfiSynth2dProg, "uLayout");
        vfiSynth2dRcas = glGetUniformLocation(vfiSynth2dProg, "uRcasStrength");
    }

    private boolean ensureVfiSynth2dHdrProgram() {
        if (vfiSynth2dHdrProg != 0) return true;
        if (vfiSynth2dHdrProgFailed) return false;
        try {
            String synth2dHdrFs = VFI_SYNTH_OES_FS
                .replace("#extension GL_OES_EGL_image_external : require\n", "")
                .replace("uniform samplerExternalOES ", "uniform highp sampler2D ")
                .replace("samplerExternalOES", "sampler2D")
                .replace("// COLOR_TRANSFER", dualHdrHelperSource);
            vfiSynth2dHdrProg = link(QUAD_VS, synth2dHdrFs);
            vfiSynth2dHdrPos = glGetAttribLocation(vfiSynth2dHdrProg, "aPosition");
            vfiSynth2dHdrTexA = glGetUniformLocation(vfiSynth2dHdrProg, "uOesA");
            vfiSynth2dHdrTexB = glGetUniformLocation(vfiSynth2dHdrProg, "uOesB");
            vfiSynth2dHdrTransformA = glGetUniformLocation(vfiSynth2dHdrProg, "uTransformA");
            vfiSynth2dHdrTransformB = glGetUniformLocation(vfiSynth2dHdrProg, "uTransformB");
            vfiSynth2dHdrHdrA = glGetUniformLocation(vfiSynth2dHdrProg, "uHdrA");
            vfiSynth2dHdrHdrB = glGetUniformLocation(vfiSynth2dHdrProg, "uHdrB");
            vfiSynth2dHdrLumaA = glGetUniformLocation(vfiSynth2dHdrProg, "uLumaA");
            vfiSynth2dHdrLumaB = glGetUniformLocation(vfiSynth2dHdrProg, "uLumaB");
            vfiSynth2dHdrFlowF = glGetUniformLocation(vfiSynth2dHdrProg, "uFlowF");
            vfiSynth2dHdrFlowB = glGetUniformLocation(vfiSynth2dHdrProg, "uFlowB");
            vfiSynth2dHdrBaseTexel = glGetUniformLocation(vfiSynth2dHdrProg, "uBaseTexel");
            vfiSynth2dHdrSrcTexel = glGetUniformLocation(vfiSynth2dHdrProg, "uSrcTexel");
            vfiSynth2dHdrPhase = glGetUniformLocation(vfiSynth2dHdrProg, "uPhase");
            vfiSynth2dHdrLayout = glGetUniformLocation(vfiSynth2dHdrProg, "uLayout");
            vfiSynth2dHdrRcas = glGetUniformLocation(vfiSynth2dHdrProg, "uRcasStrength");
            return true;
        } catch (RuntimeException e) {
            vfiSynth2dHdrProgFailed = true;
            Log.w(TAG, "HDR highp 2D VFI synth shader compilation failed; skipping HDR 2D VFI synthesis", e);
            return false;
        }
    }

    private void ensureExtRingTargets(int w, int h) {
        if (extRingTex[0] != 0 && extRingW == w && extRingH == h) return;
        releaseExtRingTargets();
        boolean allTenBit = true;
        for (int i = 0; i < EXT_RING_SLOTS; i++) {
            int[] pair;
            try {
                pair = createTarget(w, h, GLES30.GL_RGB10_A2, GL_RGBA, GLES30.GL_UNSIGNED_INT_2_10_10_10_REV);
            } catch (RuntimeException ignored) {
                pair = createTarget(w, h, GLES30.GL_RGBA8, GL_RGBA, GL_UNSIGNED_BYTE);
                allTenBit = false;
            }
            extRingTex[i] = pair[0];
            extRingFbo[i] = pair[1];
        }
        extRingW = w;
        extRingH = h;
        extRingTenBit = allTenBit;
    }

    private void releaseExtRingTargets() {
        for (int i = 0; i < EXT_RING_SLOTS; i++) {
            deleteFboTex(extRingFbo[i], extRingTex[i]);
            extRingFbo[i] = 0;
            extRingTex[i] = 0;
        }
        extRingW = 0;
        extRingH = 0;
        extRingCount = 0;
        extRingWriteIdx = 0;
        extRingTenBit = false;
        extRingPreserveHdr = false;
    }

    /**
     * Prewarms bidirectional pyramidal flow + kicks asynchronous 16x9 clash PBO pack once per frame pair,
     * flushing immediately so GPU binning completes ahead of the display VSync deadline.
     */
    boolean prewarmVfiPair(VfiFrameRing.Slot slotA, VfiFrameRing.Slot slotB,
                           int srcW, int srcH, int layout, int gen) {
        if (!isEs3 || vfiUnsupported || vfiMode == VFI_MODE_OFF) return false;
        if (slotA == null || slotB == null || slotA.oesTex == 0 || slotB.oesTex == 0) return false;
        if (srcW < 64 || srcH < 64 || srcW > 4096 || srcH > 4096) return false;
        try {
            ensureVfiPrograms();
            ensureVfiTargets(srcW, srcH);
            if (!prepareVfiLumaPair(slotA, slotB, layout, gen)) return true;

            // 2. Bidirectional coarse-to-fine pyramidal search + L1 vector median + level-0 bilateral smooth
            runFlowPyramid(vfiLumaTexA, vfiLumaTexB, vfiFinalFlowFboF, layout);
            runFlowPyramid(vfiLumaTexB, vfiLumaTexA, vfiFinalFlowFboB, layout);

            // 3. 16x9 bidirectional cycle-consistency clash reduction + non-blocking PBO pack
            glBindFramebuffer(GL_FRAMEBUFFER, vfiClashFbo);
            glViewport(0, 0, CLASH_W, CLASH_H);
            glUseProgram(vfiClashProg);
            glActiveTexture(GL_TEXTURE0);
            glBindTexture(GL_TEXTURE_2D, vfiFinalFlowTexF);
            glUniform1i(vfiClashFlowF, 0);
            glActiveTexture(GL_TEXTURE1);
            glBindTexture(GL_TEXTURE_2D, vfiFinalFlowTexB);
            glUniform1i(vfiClashFlowB, 1);
            glUniform2f(vfiClashBaseTexel, 1f / vfiBaseW, 1f / vfiBaseH);
            glUniform2f(vfiClashTileSpan, 1f / CLASH_W, 1f / CLASH_H);
            glUniform1f(vfiClashLayout, layout);
            drawQuad(vfiClashPos);

            if (vfiClashFence != 0L) {
                GLES30.glDeleteSync(vfiClashFence);
                vfiClashFence = 0L;
            }
            GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, vfiClashPbo);
            GLES30.glReadPixels(0, 0, CLASH_W, CLASH_H, GLES30.GL_RG, GL_UNSIGNED_BYTE, 0);
            GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, 0);
            vfiClashFence = GLES30.glFenceSync(GLES30.GL_SYNC_GPU_COMMANDS_COMPLETE, 0);
            vfiClashPackPending = true;
            vfiClashEvaluated = false;

            glActiveTexture(GL_TEXTURE0);
            glBindFramebuffer(GL_FRAMEBUFFER, 0);
            glFlush();

            vfiFlowReady = true;
            vfiOutReady = false;
            return true;
        } catch (RuntimeException e) {
            Log.w(TAG, "VFI pair flow failed, disabling on-device VFI", e);
            glActiveTexture(GL_TEXTURE0);
            GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, 0);
            glBindFramebuffer(GL_FRAMEBUFFER, 0);
            vfiUnsupported = true;
            resetVfiPairState();
            return false;
        }
    }

    /**
     * Synthesizes an intermediate source-resolution frame at phase in (0, 1).
     * Returns true when vfiRgbTexture() contains a valid synthesized frame; returns false when
     * hysteresis hold or fallback requests presenting the clean nearest native keyframe directly.
     */
    boolean synthesizeVfiFrame(VfiFrameRing.Slot slotA, VfiFrameRing.Slot slotB,
                               int srcW, int srcH, int layout, int gen,
                               float phase, boolean reuseLast, float fusedRcasStrength, int synthesisPixelLimit) {
        return synthesizeVfiFrame(slotA, slotB, srcW, srcH, layout, gen, phase, reuseLast, fusedRcasStrength, synthesisPixelLimit, false);
    }

    boolean synthesizeVfiFrame(VfiFrameRing.Slot slotA, VfiFrameRing.Slot slotB,
                               int srcW, int srcH, int layout, int gen,
                               float phase, boolean reuseLast, float fusedRcasStrength, int synthesisPixelLimit,
                               boolean preserveHdr) {
        if (!prewarmVfiPair(slotA, slotB, srcW, srcH, layout, gen)) {
            return false;
        }
        resolveClashHoldIfNeeded();
        if (vfiHolding) {
            return false;
        }
        int outW = srcW;
        int outH = srcH;
        // Limit the intermediate FBO only. Decoder frames and the final display surface keep their size.
        if ((long) outW * outH > synthesisPixelLimit) {
            double scale = Math.sqrt(synthesisPixelLimit / ((double) outW * outH));
            outW = Math.max(128, ((int) Math.round(outW * scale)) & ~3);
            outH = Math.max(64, ((int) Math.round(outH * scale)) & ~1);
        }
        if (vfiOutReady && vfiOutSharpness == fusedRcasStrength && vfiOutPreserveHdr == preserveHdr &&
                vfiOutPairSeqA == slotA.seq && vfiOutPairSeqB == slotB.seq
                && vfiOutGen == gen && vfiOutW == outW && vfiOutH == outH
                && (reuseLast || Math.abs(vfiOutPhase - phase) <= 0.008f)) {
            return true;
        }
        try {
            ensureVfiOutTarget(outW, outH);
            if (preserveHdr && !vfiOutTenBit) {
                return false;
            }
            boolean useHdrSynth = preserveHdr && ensureVfiSynthHdrProgram();
            if (preserveHdr && !useHdrSynth) {
                return false;
            }

            glBindFramebuffer(GL_FRAMEBUFFER, vfiOutFbo);
            glViewport(0, 0, outW, outH);
            glUseProgram(useHdrSynth ? vfiSynthHdrProg : vfiSynthProg);

            glActiveTexture(GL_TEXTURE0);
            glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, slotA.oesTex);
            glUniform1i(useHdrSynth ? vfiSynthHdrOesA : vfiSynthOesA, 0);

            glActiveTexture(GL_TEXTURE1);
            glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, slotB.oesTex);
            glUniform1i(useHdrSynth ? vfiSynthHdrOesB : vfiSynthOesB, 1);

            glActiveTexture(GL_TEXTURE2);
            glBindTexture(GL_TEXTURE_2D, vfiLumaTexA);
            glUniform1i(useHdrSynth ? vfiSynthHdrLumaA : vfiSynthLumaA, 2);

            glActiveTexture(GL_TEXTURE3);
            glBindTexture(GL_TEXTURE_2D, vfiLumaTexB);
            glUniform1i(useHdrSynth ? vfiSynthHdrLumaB : vfiSynthLumaB, 3);

            glActiveTexture(GL_TEXTURE4);
            glBindTexture(GL_TEXTURE_2D, vfiFinalFlowTexF);
            glUniform1i(useHdrSynth ? vfiSynthHdrFlowF : vfiSynthFlowF, 4);

            glActiveTexture(GL_TEXTURE5);
            glBindTexture(GL_TEXTURE_2D, vfiFinalFlowTexB);
            glUniform1i(useHdrSynth ? vfiSynthHdrFlowB : vfiSynthFlowB, 5);

            glUniformMatrix4fv(useHdrSynth ? vfiSynthHdrTransformA : vfiSynthTransformA, 1, false, slotA.matrix, 0);
            glUniformMatrix4fv(useHdrSynth ? vfiSynthHdrTransformB : vfiSynthTransformB, 1, false, slotB.matrix, 0);
            glUniform1f(useHdrSynth ? vfiSynthHdrHdrA : vfiSynthHdrA, preserveHdr ? 0f : slotA.hdrTransfer);
            glUniform1f(useHdrSynth ? vfiSynthHdrHdrB : vfiSynthHdrB, preserveHdr ? 0f : slotB.hdrTransfer);
            glUniform2f(useHdrSynth ? vfiSynthHdrBaseTexel : vfiSynthBaseTexel, 1f / vfiBaseW, 1f / vfiBaseH);
            glUniform2f(useHdrSynth ? vfiSynthHdrSrcTexel : vfiSynthSrcTexel, 1f / outW, 1f / outH);
            glUniform1f(useHdrSynth ? vfiSynthHdrPhase : vfiSynthPhase, phase);
            glUniform1f(useHdrSynth ? vfiSynthHdrLayout : vfiSynthLayout, layout);
            int rcasLoc = useHdrSynth ? vfiSynthHdrRcas : vfiSynthRcas;
            glUniform1f(rcasLoc, Math.max(0f, fusedRcasStrength));

            int posLoc = useHdrSynth ? vfiSynthHdrPos : vfiSynthPos;
            glVertexAttribPointer(posLoc, 2, GL_FLOAT, false, 0, quad);
            glEnableVertexAttribArray(posLoc);

            // Submit >2K synthesis in <=1024-row horizontal strips with glFlush() so VR Async TimeWarp
            // on Adreno can preempt smoothly between tile batches without missing a compositor VSync.
            if ((long) outW * outH > 2_400_000L && outH > 1024) {
                glEnable(GL_SCISSOR_TEST);
                final int stripH = 720;
                for (int y = 0; y < outH; y += stripH) {
                    int h = Math.min(stripH, outH - y);
                    glScissor(0, y, outW, h);
                    glDrawArrays(GL_TRIANGLE_STRIP, 0, 4);
                    if (y + stripH < outH) glFlush();
                }
                glDisable(GL_SCISSOR_TEST);
            } else {
                glDrawArrays(GL_TRIANGLE_STRIP, 0, 4);
            }
            glFlush();

            glActiveTexture(GL_TEXTURE0);
            glBindFramebuffer(GL_FRAMEBUFFER, 0);

            vfiOutPairSeqA = slotA.seq;
            vfiOutPairSeqB = slotB.seq;
            vfiOutSharpness = vfiSynthRcas >= 0 ? fusedRcasStrength : 0f;
            vfiOutPreserveHdr = preserveHdr;
            vfiOutGen = gen;
            vfiOutPhase = phase;
            vfiOutReady = true;
            return true;
        } catch (RuntimeException e) {
            Log.w(TAG, "VFI intermediate synthesis failed, falling back to keyframe", e);
            glDisable(GL_SCISSOR_TEST);
            glActiveTexture(GL_TEXTURE0);
            glBindFramebuffer(GL_FRAMEBUFFER, 0);
            vfiOutReady = false;
            return false;
        }
    }

    /** Renders a zero-copy OES keyframe directly into vfiOutFbo as RGB2D (used when 3D mesh needs sampler2D on keyframe/hold). */
    boolean bakeVfiKeyframeRgb(VfiFrameRing.Slot slot, int srcW, int srcH, int layout) {
        return bakeVfiKeyframeRgb(slot, srcW, srcH, layout, false);
    }

    boolean bakeVfiKeyframeRgb(VfiFrameRing.Slot slot, int srcW, int srcH, int layout, boolean preserveHdr) {
        if (slot == null || slot.oesTex == 0 || srcW < 64 || srcH < 64) return false;
        try {
            boolean useHdrProg = preserveHdr && ensurePrepassHdrProgram();
            if (preserveHdr && !useHdrProg) {
                return false;
            }
            if (!useHdrProg) ensurePrepassProgram();
            ensureVfiOutTarget(srcW, srcH);
            if (preserveHdr && !vfiOutTenBit) {
                return false;
            }
            glBindFramebuffer(GL_FRAMEBUFFER, vfiOutFbo);
            glViewport(0, 0, srcW, srcH);
            glUseProgram(useHdrProg ? prepassHdrProg : prepassProg);
            glActiveTexture(GL_TEXTURE0);
            glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, slot.oesTex);
            glUniform1i(useHdrProg ? prepassHdrOes : prepassOes, 0);
            glUniformMatrix4fv(useHdrProg ? prepassHdrTransform : prepassTransform, 1, false, slot.matrix, 0);
            glUniform2f(useHdrProg ? prepassHdrTexel : prepassTexel, 1f / srcW, 1f / srcH);
            glUniform1f(useHdrProg ? prepassHdrStrength : prepassStrength, 0f);
            glUniform1f(useHdrProg ? prepassHdrLayout : prepassLayout, layout);
            int hdrLoc = useHdrProg ? prepassHdrU : prepassHdr;
            if (hdrLoc >= 0) glUniform1f(hdrLoc, preserveHdr ? 0f : slot.hdrTransfer);
            drawQuad(useHdrProg ? prepassHdrPos : prepassPos);
            glBindFramebuffer(GL_FRAMEBUFFER, 0);
            vfiOutSharpness = 0f;
            vfiOutPreserveHdr = preserveHdr;
            vfiOutReady = false;
            return true;
        } catch (RuntimeException e) {
            glBindFramebuffer(GL_FRAMEBUFFER, 0);
            return false;
        }
    }

    // A,B -> B,C keeps B's complete luma mip chain. Slots are recycled, so check sequence too.
    private boolean prepareVfiLumaPair(VfiFrameRing.Slot a, VfiFrameRing.Slot b, int layout, int gen) {
        boolean compatible = vfiFlowReady && vfiFlowGen == gen && vfiFlowLayout == layout;
        if (compatible && vfiFlowSlotA == a && vfiFlowPairSeqA == a.seq
                && vfiFlowSlotB == b && vfiFlowPairSeqB == b.seq) return false;
        vfiFlowReady = false;
        if (compatible && vfiFlowSlotB == a && vfiFlowPairSeqB == a.seq) {
            int tex = vfiLumaTexA, fbo = vfiLumaFboA;
            vfiLumaTexA = vfiLumaTexB; vfiLumaFboA = vfiLumaFboB;
            vfiLumaTexB = tex; vfiLumaFboB = fbo;
        } else {
            extractVfiLuma(vfiLumaFboA, vfiLumaTexA, a.oesTex, a.matrix, a.hdrTransfer, vfiSrcW, vfiSrcH, layout);
        }
        extractVfiLuma(vfiLumaFboB, vfiLumaTexB, b.oesTex, b.matrix, b.hdrTransfer, vfiSrcW, vfiSrcH, layout);
        vfiFlowSlotA = a; vfiFlowPairSeqA = a.seq;
        vfiFlowSlotB = b; vfiFlowPairSeqB = b.seq;
        vfiFlowLayout = layout;
        vfiFlowGen = gen;
        return true;
    }

    private void extractVfiLuma(int fbo, int tex, int oesTex, float[] matrix, int hdrTransfer,
                                int srcW, int srcH, int layout) {
        glBindFramebuffer(GL_FRAMEBUFFER, fbo);
        glViewport(0, 0, vfiBaseW, vfiBaseH);
        glUseProgram(vfiLumaProg);
        glActiveTexture(GL_TEXTURE0);
        glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, oesTex);
        glUniform1i(vfiLumaOes, 0);
        glUniformMatrix4fv(vfiLumaTransform, 1, false, matrix, 0);
        glUniform2f(vfiLumaHalfTexel, 0.5f / Math.max(1, srcW), 0.5f / Math.max(1, srcH));
        glUniform1f(vfiLumaLayout, layout);
        if (vfiLumaHdr >= 0) glUniform1f(vfiLumaHdr, hdrTransfer);
        drawQuad(vfiLumaPos);
        glBindTexture(GL_TEXTURE_2D, tex);
        glGenerateMipmap(GL_TEXTURE_2D);
        glBindTexture(GL_TEXTURE_2D, 0);
    }

    private void runFlowPyramid(int srcLumaTex, int dstLumaTex, int finalOutFbo, int layout) {
        int prevFlowTex = 0;
        int prevW = 1, prevH = 1;
        for (int lvl = vfiLevels - 1; lvl >= 0; lvl--) {
            int fw = vfiFlowW[lvl];
            int fh = vfiFlowH[lvl];
            int lw = vfiLvlW[lvl];
            int lh = vfiLvlH[lvl];

            // Pass 1: Block-matching search -> vfiPyrFboA[lvl]
            glBindFramebuffer(GL_FRAMEBUFFER, vfiPyrFboA[lvl]);
            glViewport(0, 0, fw, fh);
            glUseProgram(vfiSearchProg);
            glActiveTexture(GL_TEXTURE0);
            glBindTexture(GL_TEXTURE_2D, srcLumaTex);
            glUniform1i(vfiSearchSrc, 0);
            glActiveTexture(GL_TEXTURE1);
            glBindTexture(GL_TEXTURE_2D, dstLumaTex);
            glUniform1i(vfiSearchDst, 1);
            glActiveTexture(GL_TEXTURE2);
            glBindTexture(GL_TEXTURE_2D, prevFlowTex != 0 ? prevFlowTex : ensureDummyZeroTex());
            glUniform1i(vfiSearchPrev, 2);

            glUniform1f(vfiSearchMip, (float) lvl);
            glUniform2f(vfiSearchLevelTexel, 1f / lw, 1f / lh);
            glUniform2f(vfiSearchPrevTexel, 1f / prevW, 1f / prevH);
            glUniform1f(vfiSearchHasParent, prevFlowTex != 0 ? 1f : 0f);
            glUniform1f(vfiSearchCompact, lvl >= 2 ? 1f : 0f);
            glUniform1f(vfiSearchWide, (lvl >= 1 && lvl <= 3 && lvl < vfiLevels - 1) ? 1f : 0f);
            glUniform1f(vfiSearchSubpixel, lvl == 0 ? 1f : 0f);
            glUniform1f(vfiSearchLayout, layout);
            drawQuad(vfiSearchPos);

            // Pass 2: 9-vector L1 median filter -> vfiPyrFboB[lvl]
            glBindFramebuffer(GL_FRAMEBUFFER, vfiPyrFboB[lvl]);
            glViewport(0, 0, fw, fh);
            glUseProgram(vfiMedianProg);
            glActiveTexture(GL_TEXTURE0);
            glBindTexture(GL_TEXTURE_2D, vfiPyrTexA[lvl]);
            glUniform1i(vfiMedianFlow, 0);
            glUniform2f(vfiMedianTexel, 1f / fw, 1f / fh);
            glUniform1f(vfiMedianLayout, layout);
            drawQuad(vfiMedianPos);

            prevFlowTex = vfiPyrTexB[lvl];
            prevW = fw;
            prevH = fh;
        }

        // Pass 3 (level 0 only): 3x3 confidence & luma bilateral smoothing -> finalOutFbo
        int fw0 = vfiFlowW[0];
        int fh0 = vfiFlowH[0];
        glBindFramebuffer(GL_FRAMEBUFFER, finalOutFbo);
        glViewport(0, 0, fw0, fh0);
        glUseProgram(vfiSmoothProg);
        glActiveTexture(GL_TEXTURE0);
        glBindTexture(GL_TEXTURE_2D, vfiPyrTexB[0]);
        glUniform1i(vfiSmoothFlow, 0);
        glActiveTexture(GL_TEXTURE1);
        glBindTexture(GL_TEXTURE_2D, srcLumaTex);
        glUniform1i(vfiSmoothLuma, 1);
        glUniform2f(vfiSmoothTexel, 1f / fw0, 1f / fh0);
        glUniform1f(vfiSmoothLayout, layout);
        drawQuad(vfiSmoothPos);
    }

    private void resolveClashHoldIfNeeded() {
        if (vfiClashEvaluated || !vfiClashPackPending) return;
        if (vfiClashFence != 0L) {
            // Non-blocking poll (0 ns): never stall the GL thread waiting on GPU readback.
            // Prewarmed pairs are already signaled; otherwise synthAt's per-pixel cycle-consistency
            // fallback protects the first frame and the PBO maps cleanly on the next VSync.
            int wait = GLES30.glClientWaitSync(vfiClashFence, 0, 0L);
            if (wait != GLES30.GL_ALREADY_SIGNALED && wait != GLES30.GL_CONDITION_SATISFIED) {
                return;
            }
            GLES30.glDeleteSync(vfiClashFence);
            vfiClashFence = 0L;
        }
        vfiClashPackPending = false;
        vfiClashEvaluated = true;

        GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, vfiClashPbo);
        Buffer mapped = GLES30.glMapBufferRange(GLES30.GL_PIXEL_PACK_BUFFER, 0, CLASH_BYTES, GLES30.GL_MAP_READ_BIT);
        if (mapped instanceof ByteBuffer) {
            ByteBuffer bb = (ByteBuffer) mapped;
            bb.position(0);
            int n = Math.min(CLASH_BYTES, bb.remaining());
            bb.get(vfiClashScratch, 0, n);
            GLES30.glUnmapBuffer(GLES30.GL_PIXEL_PACK_BUFFER);
            int cells = n / 2;
            if (cells > 0) {
                int sumClash = 0;
                int sumMad = 0;
                for (int i = 0; i < cells; i++) {
                    sumClash += (vfiClashScratch[2 * i] & 0xFF);
                    sumMad += (vfiClashScratch[2 * i + 1] & 0xFF);
                }
                vfiLastClashRatio = (sumClash / (float) cells) / 255f;
                vfiLastMad = ((sumMad / (float) cells) / 255f) * 0.5f;
                if (vfiLastMad >= SCENE_CUT_MAD_THRESHOLD) {
                    vfiHolding = true;
                } else if (vfiHolding) {
                    vfiHolding = vfiLastClashRatio >= HOLD_EXIT_RATIO;
                } else {
                    vfiHolding = vfiLastClashRatio >= HOLD_ENTER_RATIO;
                }
            }
        } else if (mapped != null) {
            GLES30.glUnmapBuffer(GLES30.GL_PIXEL_PACK_BUFFER);
        }
        GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, 0);
    }

    private static int[] resolvePrepassSize(int srcW, int srcH) {
        long srcPixels = (long) srcW * srcH;
        if (srcPixels <= 0) return new int[] { 64, 64 };
        final long targetUpscalePixels = 2_073_600L; // 1920x1080
        final long maxSourcePixels = 2_800_000L;     // keep 2560x1080 ultrawide 1:1
        double scale;
        if (srcPixels < targetUpscalePixels) {
            scale = Math.min(2.0, Math.sqrt((double) targetUpscalePixels / srcPixels));
        } else if (srcPixels > maxSourcePixels) {
            scale = Math.sqrt((double) maxSourcePixels / srcPixels);
        } else {
            scale = 1.0;
        }
        int outW = Math.max(64, ((int) Math.round(srcW * scale)) & ~1);
        int outH = Math.max(64, ((int) Math.round(srcH * scale)) & ~1);
        return new int[] { outW, outH };
    }

    /** High-pixel-target 5-tap OES RCAS + optional SDR tone-map prepass into a capped RGBA8/RGB10_A2 FBO. */
    boolean preparePrepassRgb(VideoOutput.Input input, VfiFrameRing.Slot key, int gen, float strength) {
        return preparePrepassRgb(input, key, gen, strength, false);
    }

    boolean preparePrepassRgb(VideoOutput.Input input, VfiFrameRing.Slot key, int gen, float strength, boolean preserveHdr) {
        if (input == null || input.width < 64 || input.height < 64) {
            lastPrepassWasAnime = false;
            return false;
        }
        if (preserveHdr && prepassTenBitFailed) {
            lastPrepassWasAnime = false;
            return false;
        }
        // ImageReader advances input.frameSeq on ingest. Display may still need an earlier slot,
        // and the decoder's SurfaceTexture stops updating while the ring owns the stream.
        int oes = key != null ? key.oesTex : input.texture;
        long seq = key != null ? key.seq : input.frameSeq;
        int hdr = preserveHdr ? 0 : (key != null ? key.hdrTransfer : input.hdrTransfer);
        if (oes == 0) return false;
        if (prepassReady && prepassBakedOes == oes
                && prepassBakedSeq == seq && prepassBakedGen == gen
                && prepassBakedSrcW == input.width && prepassBakedSrcH == input.height
                && prepassBakedLayout == input.layout
                && Math.abs(prepassBakedStrength - strength) <= 0.001f
                && prepassBakedHdr == hdr
                && prepassTenBit == preserveHdr) {
            lastPrepassWasAnime = false;
            return true;
        }
        try {
            boolean useHdrProg = preserveHdr && ensurePrepassHdrProgram();
            if (preserveHdr && !useHdrProg) {
                lastPrepassWasAnime = false;
                return false;
            }
            if (!useHdrProg) ensurePrepassProgram();
            int[] sz = resolvePrepassSize(input.width, input.height);
            ensurePrepassTarget(sz[0], sz[1], preserveHdr);
            if (preserveHdr && !prepassTenBit) {
                lastPrepassWasAnime = false;
                return false;
            }

            glBindFramebuffer(GL_FRAMEBUFFER, prepassFbo);
            glViewport(0, 0, prepassW, prepassH);
            glUseProgram(useHdrProg ? prepassHdrProg : prepassProg);
            glActiveTexture(GL_TEXTURE0);
            glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, oes);
            glUniform1i(useHdrProg ? prepassHdrOes : prepassOes, 0);
            glUniformMatrix4fv(useHdrProg ? prepassHdrTransform : prepassTransform, 1, false, key != null ? key.matrix : input.matrix, 0);
            glUniform2f(useHdrProg ? prepassHdrTexel : prepassTexel, 1f / input.width, 1f / input.height);
            glUniform1f(useHdrProg ? prepassHdrStrength : prepassStrength, strength);
            glUniform1f(useHdrProg ? prepassHdrLayout : prepassLayout, input.layout);
            int hdrLoc = useHdrProg ? prepassHdrU : prepassHdr;
            if (hdrLoc >= 0) glUniform1f(hdrLoc, hdr);
            drawQuad(useHdrProg ? prepassHdrPos : prepassPos);
            glBindFramebuffer(GL_FRAMEBUFFER, 0);

            prepassBakedSeq = seq;
            prepassBakedOes = oes;
            prepassBakedGen = gen;
            prepassBakedSrcW = input.width;
            prepassBakedSrcH = input.height;
            prepassBakedLayout = input.layout;
            prepassBakedStrength = strength;
            prepassBakedHdr = hdr;
            prepassReady = true;
            lastPrepassWasAnime = false;
            return true;
        } catch (RuntimeException e) {
            Log.w(TAG, "SR prepass failed, disabling on-device SR for this frame", e);
            glBindFramebuffer(GL_FRAMEBUFFER, 0);
            prepassReady = false;
            lastPrepassWasAnime = false;
            return false;
        }
    }

    private void drawQuad(int posLoc) {
        glVertexAttribPointer(posLoc, 2, GL_FLOAT, false, 0, quad);
        glEnableVertexAttribArray(posLoc);
        glDrawArrays(GL_TRIANGLE_STRIP, 0, 4);
    }

    private int ensureDummyZeroTex() {
        if (dummyZeroTex != 0) return dummyZeroTex;
        int[] ids = new int[1];
        glGenTextures(1, ids, 0);
        dummyZeroTex = ids[0];
        glBindTexture(GL_TEXTURE_2D, dummyZeroTex);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_NEAREST);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_NEAREST);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
        ByteBuffer zero = ByteBuffer.allocateDirect(4);
        glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, 1, 1, 0, GL_RGBA, GL_UNSIGNED_BYTE, zero);
        glBindTexture(GL_TEXTURE_2D, 0);
        return dummyZeroTex;
    }

    private void ensureVfiPrograms() {
        if (vfiLumaProg != 0 && vfiSearchProg != 0 && vfiMedianProg != 0
                && vfiSmoothProg != 0 && vfiClashProg != 0 && vfiSynthProg != 0) {
            return;
        }
        vfiLumaProg = link(QUAD_VS, VFI_LUMA_OES_FS.replace("// COLOR_TRANSFER", hdrSource));
        vfiLumaPos = glGetAttribLocation(vfiLumaProg, "aPosition");
        vfiLumaOes = glGetUniformLocation(vfiLumaProg, "uOesTex");
        vfiLumaTransform = glGetUniformLocation(vfiLumaProg, "uTransform");
        vfiLumaHalfTexel = glGetUniformLocation(vfiLumaProg, "uSrcHalfTexel");
        vfiLumaLayout = glGetUniformLocation(vfiLumaProg, "uLayout");
        vfiLumaHdr = glGetUniformLocation(vfiLumaProg, "uHdrTransfer");

        vfiSearchProg = link(QUAD_VS_300, VFI_SEARCH_FS);
        vfiSearchPos = glGetAttribLocation(vfiSearchProg, "aPosition");
        vfiSearchSrc = glGetUniformLocation(vfiSearchProg, "uLumaSrc");
        vfiSearchDst = glGetUniformLocation(vfiSearchProg, "uLumaDst");
        vfiSearchPrev = glGetUniformLocation(vfiSearchProg, "uPrevFlow");
        vfiSearchMip = glGetUniformLocation(vfiSearchProg, "uMipLevel");
        vfiSearchLevelTexel = glGetUniformLocation(vfiSearchProg, "uLevelTexel");
        vfiSearchPrevTexel = glGetUniformLocation(vfiSearchProg, "uPrevFlowTexel");
        vfiSearchHasParent = glGetUniformLocation(vfiSearchProg, "uHasParent");
        vfiSearchCompact = glGetUniformLocation(vfiSearchProg, "uCompactBlock");
        vfiSearchWide = glGetUniformLocation(vfiSearchProg, "uWideSearch");
        vfiSearchSubpixel = glGetUniformLocation(vfiSearchProg, "uSubpixel");
        vfiSearchLayout = glGetUniformLocation(vfiSearchProg, "uLayout");

        vfiMedianProg = link(QUAD_VS_300, VFI_MEDIAN_FS);
        vfiMedianPos = glGetAttribLocation(vfiMedianProg, "aPosition");
        vfiMedianFlow = glGetUniformLocation(vfiMedianProg, "uFlowTex");
        vfiMedianTexel = glGetUniformLocation(vfiMedianProg, "uFlowTexel");
        vfiMedianLayout = glGetUniformLocation(vfiMedianProg, "uLayout");

        vfiSmoothProg = link(QUAD_VS_300, VFI_SMOOTH_FS);
        vfiSmoothPos = glGetAttribLocation(vfiSmoothProg, "aPosition");
        vfiSmoothFlow = glGetUniformLocation(vfiSmoothProg, "uFlowTex");
        vfiSmoothLuma = glGetUniformLocation(vfiSmoothProg, "uLumaTex");
        vfiSmoothTexel = glGetUniformLocation(vfiSmoothProg, "uFlowTexel");
        vfiSmoothLayout = glGetUniformLocation(vfiSmoothProg, "uLayout");

        vfiClashProg = link(QUAD_VS_300, VFI_CLASH_FS);
        vfiClashPos = glGetAttribLocation(vfiClashProg, "aPosition");
        vfiClashFlowF = glGetUniformLocation(vfiClashProg, "uFlowF");
        vfiClashFlowB = glGetUniformLocation(vfiClashProg, "uFlowB");
        vfiClashBaseTexel = glGetUniformLocation(vfiClashProg, "uBaseTexel");
        vfiClashTileSpan = glGetUniformLocation(vfiClashProg, "uTileSpan");
        vfiClashLayout = glGetUniformLocation(vfiClashProg, "uLayout");

        vfiSynthProg = link(QUAD_VS, VFI_SYNTH_OES_FS.replace("// COLOR_TRANSFER", dualHdrHelperSource));
        vfiSynthPos = glGetAttribLocation(vfiSynthProg, "aPosition");
        vfiSynthOesA = glGetUniformLocation(vfiSynthProg, "uOesA");
        vfiSynthOesB = glGetUniformLocation(vfiSynthProg, "uOesB");
        vfiSynthTransformA = glGetUniformLocation(vfiSynthProg, "uTransformA");
        vfiSynthTransformB = glGetUniformLocation(vfiSynthProg, "uTransformB");
        vfiSynthHdrA = glGetUniformLocation(vfiSynthProg, "uHdrA");
        vfiSynthHdrB = glGetUniformLocation(vfiSynthProg, "uHdrB");
        vfiSynthLumaA = glGetUniformLocation(vfiSynthProg, "uLumaA");
        vfiSynthLumaB = glGetUniformLocation(vfiSynthProg, "uLumaB");
        vfiSynthFlowF = glGetUniformLocation(vfiSynthProg, "uFlowF");
        vfiSynthFlowB = glGetUniformLocation(vfiSynthProg, "uFlowB");
        vfiSynthBaseTexel = glGetUniformLocation(vfiSynthProg, "uBaseTexel");
        vfiSynthSrcTexel = glGetUniformLocation(vfiSynthProg, "uSrcTexel");
        vfiSynthPhase = glGetUniformLocation(vfiSynthProg, "uPhase");
        vfiSynthLayout = glGetUniformLocation(vfiSynthProg, "uLayout");
        vfiSynthRcas = glGetUniformLocation(vfiSynthProg, "uRcasStrength");
    }

    private void ensureVfiTargets(int srcW, int srcH) {
        if (vfiLumaTexA != 0 && vfiSrcW == srcW && vfiSrcH == srcH) return;
        releaseVfiPyramidTargets();

        int maxDim = Math.max(srcW, srcH);
        int div = maxDim > 2560 ? 4 : (maxDim > 960 ? 2 : 1);
        int bw = Math.max(64, (srcW / div) & ~1);
        int bh = Math.max(36, (srcH / div) & ~1);
        // Cap base pyramid to ~1080x608 even on extreme aspect ratios to bound flow pass budget
        if ((long) bw * bh > 660_000L) {
            double s = Math.sqrt(660_000.0 / ((double) bw * bh));
            bw = Math.max(64, ((int) Math.round(bw * s)) & ~1);
            bh = Math.max(36, ((int) Math.round(bh * s)) & ~1);
        }

        int[] lumaA = createMipTarget(bw, bh, GLES30.GL_R8, GLES30.GL_RED, GL_UNSIGNED_BYTE);
        int[] lumaB = createMipTarget(bw, bh, GLES30.GL_R8, GLES30.GL_RED, GL_UNSIGNED_BYTE);
        vfiLumaTexA = lumaA[0]; vfiLumaFboA = lumaA[1];
        vfiLumaTexB = lumaB[0]; vfiLumaFboB = lumaB[1];

        int lvls = 0;
        int cw = bw, ch = bh;
        for (int i = 0; i < VFI_MAX_LEVELS; i++) {
            if (i > 0 && Math.min(cw, ch) < 16) break;
            vfiLvlW[i] = cw;
            vfiLvlH[i] = ch;
            int step = (i == 0) ? 4 : 2;
            int fw = Math.max(4, cw / step);
            int fh = Math.max(4, ch / step);
            vfiFlowW[i] = fw;
            vfiFlowH[i] = fh;
            int[] fa = createTarget(fw, fh, GLES30.GL_RGBA16F, GL_RGBA, GLES30.GL_HALF_FLOAT);
            int[] fb = createTarget(fw, fh, GLES30.GL_RGBA16F, GL_RGBA, GLES30.GL_HALF_FLOAT);
            vfiPyrTexA[i] = fa[0]; vfiPyrFboA[i] = fa[1];
            vfiPyrTexB[i] = fb[0]; vfiPyrFboB[i] = fb[1];
            lvls++;
            cw = Math.max(1, cw / 2);
            ch = Math.max(1, ch / 2);
        }
        int[] ff = createTarget(vfiFlowW[0], vfiFlowH[0], GLES30.GL_RGBA16F, GL_RGBA, GLES30.GL_HALF_FLOAT);
        int[] fb = createTarget(vfiFlowW[0], vfiFlowH[0], GLES30.GL_RGBA16F, GL_RGBA, GLES30.GL_HALF_FLOAT);
        vfiFinalFlowTexF = ff[0]; vfiFinalFlowFboF = ff[1];
        vfiFinalFlowTexB = fb[0]; vfiFinalFlowFboB = fb[1];

        int[] cl = createTarget(CLASH_W, CLASH_H, GLES30.GL_RG8, GLES30.GL_RG, GL_UNSIGNED_BYTE);
        vfiClashTex = cl[0]; vfiClashFbo = cl[1];

        int[] pbos = new int[1];
        glGenBuffers(1, pbos, 0);
        vfiClashPbo = pbos[0];
        GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, vfiClashPbo);
        GLES30.glBufferData(GLES30.GL_PIXEL_PACK_BUFFER, CLASH_BYTES, null, GLES30.GL_DYNAMIC_READ);
        GLES30.glBindBuffer(GLES30.GL_PIXEL_PACK_BUFFER, 0);

        vfiSrcW = srcW;
        vfiSrcH = srcH;
        vfiBaseW = bw;
        vfiBaseH = bh;
        vfiLevels = lvls;
    }

    private void ensureVfiOutTarget(int w, int h) {
        if (vfiOutTex != 0 && vfiOutFbo != 0 && vfiOutW == w && vfiOutH == h) return;
        releaseVfiOutTarget();
        int[] pair;
        boolean actualTenBit;
        try {
            // Prefer 10-bit RGB10_A2 (exact same 32bpp bandwidth as RGBA8 with zero 8-bit sky banding)
            pair = createTarget(w, h, GLES30.GL_RGB10_A2, GL_RGBA, GLES30.GL_UNSIGNED_INT_2_10_10_10_REV);
            actualTenBit = true;
        } catch (RuntimeException ignored) {
            pair = createTarget(w, h, GLES30.GL_RGBA8, GL_RGBA, GL_UNSIGNED_BYTE);
            actualTenBit = false;
        }
        vfiOutTex = pair[0];
        vfiOutFbo = pair[1];
        vfiOutW = w;
        vfiOutH = h;
        vfiOutTenBit = actualTenBit;
        Log.i(TAG, "VFI synthesis target=" + w + "x" + h + " tenBit=" + actualTenBit);
    }

    private static int[] createMipTarget(int w, int h, int internalFmt, int fmt, int type) {
        int[] pair = createTarget(w, h, internalFmt, fmt, type);
        glBindTexture(GL_TEXTURE_2D, pair[0]);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR_MIPMAP_NEAREST);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
        glGenerateMipmap(GL_TEXTURE_2D);
        glBindTexture(GL_TEXTURE_2D, 0);
        return pair;
    }
    private static int[] createTarget(int w, int h, int internalFmt, int fmt, int type) {
        int[] tex = new int[1];
        int[] fbo = new int[1];
        glGenTextures(1, tex, 0);
        glGenFramebuffers(1, fbo, 0);
        glBindTexture(GL_TEXTURE_2D, tex[0]);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, GL_LINEAR);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
        glTexImage2D(GL_TEXTURE_2D, 0, internalFmt, w, h, 0, fmt, type, null);
        glBindFramebuffer(GL_FRAMEBUFFER, fbo[0]);
        glFramebufferTexture2D(GL_FRAMEBUFFER, GL_COLOR_ATTACHMENT0, GL_TEXTURE_2D, tex[0], 0);
        int st = glCheckFramebufferStatus(GL_FRAMEBUFFER);
        glBindFramebuffer(GL_FRAMEBUFFER, 0);
        glBindTexture(GL_TEXTURE_2D, 0);
        if (st != GL_FRAMEBUFFER_COMPLETE) {
            glDeleteFramebuffers(1, fbo, 0);
            glDeleteTextures(1, tex, 0);
            throw new IllegalStateException("Enhance FBO incomplete (" + w + "x" + h + "): 0x" + Integer.toHexString(st));
        }
        return new int[] { tex[0], fbo[0] };
    }

    private static int compile(int type, String src) {
        int id = glCreateShader(type);
        glShaderSource(id, src);
        glCompileShader(id);
        int[] ok = new int[1];
        glGetShaderiv(id, GL_COMPILE_STATUS, ok, 0);
        if (ok[0] == 0) {
            String log = glGetShaderInfoLog(id);
            glDeleteShader(id);
            throw new IllegalStateException("Enhance shader compile failed: " + log);
        }
        return id;
    }

    private static int link(String vsSrc, String fsSrc) {
        int vs = compile(GL_VERTEX_SHADER, vsSrc);
        int fs = compile(GL_FRAGMENT_SHADER, fsSrc);
        int p = glCreateProgram();
        glAttachShader(p, vs);
        glAttachShader(p, fs);
        glLinkProgram(p);
        glDeleteShader(vs);
        glDeleteShader(fs);
        int[] ok = new int[1];
        glGetProgramiv(p, GL_LINK_STATUS, ok, 0);
        if (ok[0] == 0) {
            String log = glGetProgramInfoLog(p);
            glDeleteProgram(p);
            throw new IllegalStateException("Enhance program link failed: " + log);
        }
        return p;
    }

    private static String withHighpOesSamplers(String src) {
        return src
            .replace("uniform samplerExternalOES uOesTex;\n",
                "#ifdef GL_FRAGMENT_PRECISION_HIGH\nuniform highp samplerExternalOES uOesTex;\n#else\nuniform samplerExternalOES uOesTex;\n#endif\n")
            .replace("uniform samplerExternalOES uOesA;\nuniform samplerExternalOES uOesB;\n",
                "#ifdef GL_FRAGMENT_PRECISION_HIGH\nuniform highp samplerExternalOES uOesA;\nuniform highp samplerExternalOES uOesB;\n#else\nuniform samplerExternalOES uOesA;\nuniform samplerExternalOES uOesB;\n#endif\n");
    }

    private void ensurePrepassProgram() {
        if (prepassProg != 0) return;
        prepassProg = link(QUAD_VS, SR_PREPASS_OES_FS.replace("// COLOR_TRANSFER", hdrSource));
        prepassPos = glGetAttribLocation(prepassProg, "aPosition");
        prepassOes = glGetUniformLocation(prepassProg, "uOesTex");
        prepassTransform = glGetUniformLocation(prepassProg, "uTransform");
        prepassTexel = glGetUniformLocation(prepassProg, "uTexel");
        prepassStrength = glGetUniformLocation(prepassProg, "uStrength");
        prepassLayout = glGetUniformLocation(prepassProg, "uLayout");
        prepassHdr = glGetUniformLocation(prepassProg, "uHdrTransfer");
    }

    private boolean ensurePrepassHdrProgram() {
        if (prepassHdrProg != 0) return true;
        if (prepassHdrProgFailed) return false;
        try {
            prepassHdrProg = link(QUAD_VS, withHighpOesSamplers(SR_PREPASS_OES_FS).replace("// COLOR_TRANSFER", hdrSource));
            prepassHdrPos = glGetAttribLocation(prepassHdrProg, "aPosition");
            prepassHdrOes = glGetUniformLocation(prepassHdrProg, "uOesTex");
            prepassHdrTransform = glGetUniformLocation(prepassHdrProg, "uTransform");
            prepassHdrTexel = glGetUniformLocation(prepassHdrProg, "uTexel");
            prepassHdrStrength = glGetUniformLocation(prepassHdrProg, "uStrength");
            prepassHdrLayout = glGetUniformLocation(prepassHdrProg, "uLayout");
            prepassHdrU = glGetUniformLocation(prepassHdrProg, "uHdrTransfer");
            return true;
        } catch (RuntimeException e) {
            prepassHdrProgFailed = true;
            Log.w(TAG, "Highp HDR prepass shader failed; skipping HDR prepass enhancement", e);
            return false;
        }
    }

    private boolean ensureVfiSynthHdrProgram() {
        if (vfiSynthHdrProg != 0) return true;
        if (vfiSynthHdrProgFailed) return false;
        try {
            vfiSynthHdrProg = link(QUAD_VS, withHighpOesSamplers(VFI_SYNTH_OES_FS).replace("// COLOR_TRANSFER", dualHdrHelperSource));
            vfiSynthHdrPos = glGetAttribLocation(vfiSynthHdrProg, "aPosition");
            vfiSynthHdrOesA = glGetUniformLocation(vfiSynthHdrProg, "uOesA");
            vfiSynthHdrOesB = glGetUniformLocation(vfiSynthHdrProg, "uOesB");
            vfiSynthHdrTransformA = glGetUniformLocation(vfiSynthHdrProg, "uTransformA");
            vfiSynthHdrTransformB = glGetUniformLocation(vfiSynthHdrProg, "uTransformB");
            vfiSynthHdrHdrA = glGetUniformLocation(vfiSynthHdrProg, "uHdrA");
            vfiSynthHdrHdrB = glGetUniformLocation(vfiSynthHdrProg, "uHdrB");
            vfiSynthHdrLumaA = glGetUniformLocation(vfiSynthHdrProg, "uLumaA");
            vfiSynthHdrLumaB = glGetUniformLocation(vfiSynthHdrProg, "uLumaB");
            vfiSynthHdrFlowF = glGetUniformLocation(vfiSynthHdrProg, "uFlowF");
            vfiSynthHdrFlowB = glGetUniformLocation(vfiSynthHdrProg, "uFlowB");
            vfiSynthHdrBaseTexel = glGetUniformLocation(vfiSynthHdrProg, "uBaseTexel");
            vfiSynthHdrSrcTexel = glGetUniformLocation(vfiSynthHdrProg, "uSrcTexel");
            vfiSynthHdrPhase = glGetUniformLocation(vfiSynthHdrProg, "uPhase");
            vfiSynthHdrLayout = glGetUniformLocation(vfiSynthHdrProg, "uLayout");
            vfiSynthHdrRcas = glGetUniformLocation(vfiSynthHdrProg, "uRcasStrength");
            return true;
        } catch (RuntimeException e) {
            vfiSynthHdrProgFailed = true;
            Log.w(TAG, "Highp HDR VFI synth shader failed; skipping HDR VFI synthesis", e);
            return false;
        }
    }

    private void ensurePrepassTarget(int w, int h, boolean tenBit) {
        if (tenBit && prepassTenBitFailed) return;
        if (prepassTex != 0 && prepassFbo != 0 && prepassW == w && prepassH == h && prepassTenBit == tenBit) return;
        if (tenBit && isEs3) {
            releasePrepassTarget();
            try {
                int[] pair = createTarget(w, h, GLES30.GL_RGB10_A2, GL_RGBA, GLES30.GL_UNSIGNED_INT_2_10_10_10_REV);
                prepassTex = pair[0];
                prepassFbo = pair[1];
                prepassW = w;
                prepassH = h;
                prepassTenBit = true;
            } catch (RuntimeException ignored) {
                // Latch 10-bit prepass failure without allocating a discarded RGBA8 texture per frame.
                prepassTenBitFailed = true;
                prepassTenBit = false;
            }
            return;
        }
        if (tenBit) {
            prepassTenBitFailed = true;
            return;
        }
        releasePrepassTarget();
        int internalFmt = isEs3 ? GLES30.GL_RGBA8 : GL_RGBA;
        int[] pair = createTarget(w, h, internalFmt, GL_RGBA, GL_UNSIGNED_BYTE);
        prepassTex = pair[0];
        prepassFbo = pair[1];
        prepassW = w;
        prepassH = h;
        prepassTenBit = false;
    }

    private void releasePrepassTarget() {
        deleteFboTex(prepassFbo, prepassTex); prepassFbo = 0; prepassTex = 0;
        prepassW = 0; prepassH = 0; prepassTenBit = false;
        prepassReady = false;
    }

    private void releaseVfiOutTarget() {
        deleteFboTex(vfiOutFbo, vfiOutTex); vfiOutFbo = 0; vfiOutTex = 0;
        vfiOutW = 0; vfiOutH = 0; vfiOutTenBit = false;
    }

    private void releaseVfiPyramidTargets() {
        vfiFlowReady = false;
        vfiFlowSlotA = vfiFlowSlotB = null;
        if (vfiClashFence != 0L) {
            GLES30.glDeleteSync(vfiClashFence);
            vfiClashFence = 0L;
        }
        vfiClashPackPending = false;
        if (vfiClashPbo != 0) {
            glDeleteBuffers(1, new int[] { vfiClashPbo }, 0);
            vfiClashPbo = 0;
        }
        deleteFboTex(vfiLumaFboA, vfiLumaTexA); vfiLumaFboA = 0; vfiLumaTexA = 0;
        deleteFboTex(vfiLumaFboB, vfiLumaTexB); vfiLumaFboB = 0; vfiLumaTexB = 0;
        for (int i = 0; i < VFI_MAX_LEVELS; i++) {
            deleteFboTex(vfiPyrFboA[i], vfiPyrTexA[i]); vfiPyrFboA[i] = 0; vfiPyrTexA[i] = 0;
            deleteFboTex(vfiPyrFboB[i], vfiPyrTexB[i]); vfiPyrFboB[i] = 0; vfiPyrTexB[i] = 0;
        }
        deleteFboTex(vfiFinalFlowFboF, vfiFinalFlowTexF); vfiFinalFlowFboF = 0; vfiFinalFlowTexF = 0;
        deleteFboTex(vfiFinalFlowFboB, vfiFinalFlowTexB); vfiFinalFlowFboB = 0; vfiFinalFlowTexB = 0;
        deleteFboTex(vfiClashFbo, vfiClashTex); vfiClashFbo = 0; vfiClashTex = 0;
        vfiSrcW = 0; vfiSrcH = 0; vfiBaseW = 0; vfiBaseH = 0; vfiLevels = 0;
    }

    private void releaseVfiTargets() {
        releaseVfiOutTarget();
        releaseVfiPyramidTargets();
    }
    private static void deleteFboTex(int fbo, int tex) {
        if (fbo != 0) glDeleteFramebuffers(1, new int[] { fbo }, 0);
        if (tex != 0) glDeleteTextures(1, new int[] { tex }, 0);
    }

    void dispose() {
        animeEngine.dispose();
        releasePrepassTarget();
        releaseVfiTargets();
        releaseExtRingTargets();
        if (dummyZeroTex != 0) { glDeleteTextures(1, new int[] { dummyZeroTex }, 0); dummyZeroTex = 0; }
        if (prepassProg != 0) { glDeleteProgram(prepassProg); prepassProg = 0; }
        if (prepassHdrProg != 0) { glDeleteProgram(prepassHdrProg); prepassHdrProg = 0; }
        prepassHdrProgFailed = false;
        prepassTenBitFailed = false;
        if (vfiLumaProg != 0) { glDeleteProgram(vfiLumaProg); vfiLumaProg = 0; }
        if (vfiLuma2dProg != 0) { glDeleteProgram(vfiLuma2dProg); vfiLuma2dProg = 0; }
        if (vfiSearchProg != 0) { glDeleteProgram(vfiSearchProg); vfiSearchProg = 0; }
        if (vfiMedianProg != 0) { glDeleteProgram(vfiMedianProg); vfiMedianProg = 0; }
        if (vfiSmoothProg != 0) { glDeleteProgram(vfiSmoothProg); vfiSmoothProg = 0; }
        if (vfiClashProg != 0) { glDeleteProgram(vfiClashProg); vfiClashProg = 0; }
        if (vfiSynthProg != 0) { glDeleteProgram(vfiSynthProg); vfiSynthProg = 0; }
        if (vfiSynthHdrProg != 0) { glDeleteProgram(vfiSynthHdrProg); vfiSynthHdrProg = 0; }
        vfiSynthHdrProgFailed = false;
        if (vfiSynth2dProg != 0) { glDeleteProgram(vfiSynth2dProg); vfiSynth2dProg = 0; }
        if (vfiSynth2dHdrProg != 0) { glDeleteProgram(vfiSynth2dHdrProg); vfiSynth2dHdrProg = 0; }
        vfiSynth2dHdrProgFailed = false;
    }
}
