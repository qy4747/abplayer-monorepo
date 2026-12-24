package com.abplayer.xr;

import android.opengl.GLES11Ext;
import android.opengl.GLES30;
import android.util.Log;
import java.nio.FloatBuffer;

import static android.opengl.GLES20.*;

/**
 * Android GLES 3.0 on-device video super-resolution helper running on VideoOutput's GL thread:
 *  - SR_MODE_SGSR: single-pass negative-lobe SGSR v1 + 5-tap RCAS executed directly in FlatVideo.frag
 *    on Quest-sized surfaces (<= 6M target pixels, zero extra FBO passes).
 *  - SR_MODE_ANIME_CNN: 2 lightweight source-resolution R8 passes (3x3 edge-preserving bilateral deblock
 *    + gradient-guided dark-line restoration) feeding FlatVideo.frag's SGSR v1 + RCAS upscaler.
 *  - SR_MODE_PREPASS_RGB: high-pixel-count target fast path (e.g. PICO Space Pro 7680x2160 = 16.6M px)
 *    that performs SDR tone-map + 5-tap RCAS (or Anime luma compose) once into a capped RGBA8 FBO
 *    (<= 1920x1080 / 2.8M px), so FlatVideo.frag performs only 1 RGBA8 texture2D tap per output pixel
 *    instead of 12 external OES YUV->RGB taps across 16.6M pixels (~10x faster).
 */
final class NativeVideoEnhancePipeline {
    private static final String TAG = "ABPlayerEnhance";

    static final int SR_MODE_OFF = 0;
    static final int SR_MODE_SGSR = 1;
    static final int SR_MODE_ANIME_CNN = 2;
    static final int SR_MODE_PREPASS_RGB = 3;

    private static final String QUAD_VS =
        "attribute vec2 aPosition;\n" +
        "varying vec2 vUv;\n" +
        "void main() {\n" +
        "    gl_Position = vec4(aPosition, 0.0, 1.0);\n" +
        "    vUv = aPosition * 0.5 + 0.5;\n" +
        "}\n";

    // Pass 1 (Anime): extract SDR luma from OES with edge-preserving 3x3 bilateral deblock.
    // Note: uHdrTransfer is declared inside the injected COLOR_TRANSFER block (do not redeclare).
    private static final String ANIME_EXTRACT_OES_FS =
        "#extension GL_OES_EGL_image_external : require\n" +
        "precision highp float;\n" +
        "uniform samplerExternalOES uOesTex;\n" +
        "uniform mat4 uTransform;\n" +
        "uniform vec2 uTexel;\n" +
        "varying vec2 vUv;\n" +
        "// COLOR_TRANSFER\n" +
        "float sampleLuma(vec2 uv) {\n" +
        "    vec2 p = clamp(uv, vec2(0.0), vec2(1.0));\n" +
        "    vec2 oesUv = (uTransform * vec4(p.x, 1.0 - p.y, 0.0, 1.0)).xy;\n" +
        "    vec3 rgb = toSdr(texture2D(uOesTex, oesUv).rgb);\n" +
        "    return dot(rgb, vec3(0.2126, 0.7152, 0.0722));\n" +
        "}\n" +
        "void main() {\n" +
        "    float c = sampleLuma(vUv);\n" +
        "    float sum = c * 0.36;\n" +
        "    float wSum = 0.36;\n" +
        "    vec2 o0 = vec2(uTexel.x, 0.0);\n" +
        "    vec2 o1 = vec2(0.0, uTexel.y);\n" +
        "    vec2 o2 = vec2(uTexel.x, uTexel.y);\n" +
        "    vec2 o3 = vec2(uTexel.x, -uTexel.y);\n" +
        "    float s;\n" +
        "    float w;\n" +
        "    s = sampleLuma(vUv + o0); w = exp(-abs(s - c) * 18.0) * 0.16; sum += s * w; wSum += w;\n" +
        "    s = sampleLuma(vUv - o0); w = exp(-abs(s - c) * 18.0) * 0.16; sum += s * w; wSum += w;\n" +
        "    s = sampleLuma(vUv + o1); w = exp(-abs(s - c) * 18.0) * 0.16; sum += s * w; wSum += w;\n" +
        "    s = sampleLuma(vUv - o1); w = exp(-abs(s - c) * 18.0) * 0.16; sum += s * w; wSum += w;\n" +
        "    s = sampleLuma(vUv + o2); w = exp(-abs(s - c) * 22.0) * 0.08; sum += s * w; wSum += w;\n" +
        "    s = sampleLuma(vUv - o2); w = exp(-abs(s - c) * 22.0) * 0.08; sum += s * w; wSum += w;\n" +
        "    s = sampleLuma(vUv + o3); w = exp(-abs(s - c) * 22.0) * 0.08; sum += s * w; wSum += w;\n" +
        "    s = sampleLuma(vUv - o3); w = exp(-abs(s - c) * 22.0) * 0.08; sum += s * w; wSum += w;\n" +
        "    gl_FragColor = vec4(clamp(sum / max(wSum, 1e-4), 0.0, 1.0), 0.0, 0.0, 1.0);\n" +
        "}\n";

    // Pass 2 (Anime): lightweight gradient-guided line restoration + overshoot-clamped residual sharpening
    private static final String ANIME_RESTORE_FS =
        "precision highp float;\n" +
        "uniform sampler2D uLumaTex;\n" +
        "uniform vec2 uTexel;\n" +
        "uniform float uStrength;\n" +
        "varying vec2 vUv;\n" +
        "float luma(vec2 uv) { return texture2D(uLumaTex, clamp(uv, vec2(0.0), vec2(1.0))).r; }\n" +
        "void main() {\n" +
        "    float tl = luma(vUv + vec2(-uTexel.x, -uTexel.y));\n" +
        "    float tc = luma(vUv + vec2(0.0, -uTexel.y));\n" +
        "    float tr = luma(vUv + vec2(uTexel.x, -uTexel.y));\n" +
        "    float ml = luma(vUv + vec2(-uTexel.x, 0.0));\n" +
        "    float mc = luma(vUv);\n" +
        "    float mr = luma(vUv + vec2(uTexel.x, 0.0));\n" +
        "    float bl = luma(vUv + vec2(-uTexel.x, uTexel.y));\n" +
        "    float bc = luma(vUv + vec2(0.0, uTexel.y));\n" +
        "    float br = luma(vUv + vec2(uTexel.x, uTexel.y));\n" +
        "    float gx = (tr + 2.0 * mr + br) - (tl + 2.0 * ml + bl);\n" +
        "    float gy = (bl + 2.0 * bc + br) - (tl + 2.0 * tc + tr);\n" +
        "    float grad = clamp(sqrt(gx * gx + gy * gy) * 0.5, 0.0, 1.0);\n" +
        "    float blur = (tl + tr + bl + br + 2.0 * (tc + ml + mr + bc) + 4.0 * mc) * 0.0625;\n" +
        "    float detail = mc - blur;\n" +
        "    float mn = min(min(min(tc, bc), min(ml, mr)), mc);\n" +
        "    float mx = max(max(max(tc, bc), max(ml, mr)), mc);\n" +
        "    // Suppress flat-area compression grain, gently thin dark ink lines, sharpen structural edges.\n" +
        "    float edgeMask = smoothstep(0.022, 0.13, grad);\n" +
        "    float darkLine = smoothstep(0.05, 0.24, blur - mc) * edgeMask * 0.14 * uStrength;\n" +
        "    float enhanced = mc + detail * (0.58 * uStrength * edgeMask) - darkLine;\n" +
        "    enhanced = clamp(enhanced, mn - 0.06, mx + 0.06);\n" +
        "    gl_FragColor = vec4(clamp(enhanced, 0.0, 1.0), 0.0, 0.0, 1.0);\n" +
        "}\n";

    // High-pixel-target prepass (SGSR/RCAS): 5-tap OES contrast-adaptive sharpening + SDR tone-map
    // rendered once at capped source/1080p resolution into RGBA8 so massive compositor layers (e.g.
    // PICO 7680x2160) only need 1 linear RGBA8 tap per pixel.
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

    // High-pixel-target Anime compose: merges source-res restored anime luma with 1-tap OES chroma into RGBA8.
    private static final String ANIME_COMPOSE_RGB_FS =
        "#extension GL_OES_EGL_image_external : require\n" +
        "precision highp float;\n" +
        "uniform samplerExternalOES uOesTex;\n" +
        "uniform sampler2D uLumaTex;\n" +
        "uniform mat4 uTransform;\n" +
        "varying vec2 vUv;\n" +
        "// COLOR_TRANSFER\n" +
        "void main() {\n" +
        "    vec2 p = clamp(vUv, vec2(0.0), vec2(1.0));\n" +
        "    vec2 oesUv = (uTransform * vec4(p.x, 1.0 - p.y, 0.0, 1.0)).xy;\n" +
        "    vec3 c = toSdr(texture2D(uOesTex, oesUv).rgb);\n" +
        "    float yc = dot(c, vec3(0.2126, 0.7152, 0.0722));\n" +
        "    float yAnime = texture2D(uLumaTex, p).r;\n" +
        "    gl_FragColor = vec4(clamp(c + vec3(yAnime - yc), 0.0, 1.0), 1.0);\n" +
        "}\n";

    private final boolean isEs3;
    private final FloatBuffer quad;
    private final String hdrSource;

    private int srMode = SR_MODE_OFF;
    private float srStrength = 2.2f;

    // Anime luma restore GL resources (source resolution, allocated only in Anime mode)
    private int animeExtractProg, animeExtractPos, animeExtractOes, animeExtractTransform, animeExtractTexel, animeExtractHdr;
    private int animeRestoreProg, animeRestorePos, animeRestoreLuma, animeRestoreTexel, animeRestoreStrength;
    private int animeW, animeH;
    private int animeTmpTex, animeTmpFbo;
    private int animeOutTex, animeOutFbo;

    // High-pixel-target RGBA8 prepass GL resources (allocated only on >6M px targets such as PICO 7680x2160)
    private int prepassProg, prepassPos, prepassOes, prepassTransform, prepassTexel, prepassStrength, prepassLayout, prepassHdr;
    private int animeComposeProg, animeComposePos, animeComposeOes, animeComposeLuma, animeComposeTransform, animeComposeHdr;
    private int prepassW, prepassH;
    private int prepassTex, prepassFbo;
    private long prepassBakedSeq = -1L;
    private int prepassBakedGen = -1;
    private int prepassBakedMode = -1;
    private int prepassBakedSrcW, prepassBakedSrcH, prepassBakedLayout;
    private float prepassBakedStrength = -1f, prepassBakedHdr = -1f;
    private boolean prepassReady;

    private int dummyZeroTex;
    private long animeBakedSeq = -1L;
    private int animeBakedGen = -1;
    private boolean animeReady;

    NativeVideoEnhancePipeline(boolean isEs3, FloatBuffer quad, String hdrSource) {
        this.isEs3 = isEs3;
        this.quad = quad;
        this.hdrSource = hdrSource != null ? hdrSource : "";
    }

    void configure(int srMode, float srStrength) {
        this.srMode = Math.max(SR_MODE_OFF, Math.min(SR_MODE_ANIME_CNN, srMode));
        this.srStrength = Math.max(0f, Math.min(4f, srStrength));
        if (this.srMode != SR_MODE_ANIME_CNN) {
            animeReady = false;
            animeBakedSeq = -1L;
            releaseAnimeTargets();
        }
        if (this.srMode == SR_MODE_OFF) {
            prepassReady = false;
            prepassBakedSeq = -1L;
            releasePrepassTarget();
        }
    }

    int srMode() { return srMode; }
    float srStrength() { return srStrength; }

    int animeLumaTexture() { return animeOutTex != 0 ? animeOutTex : ensureDummyZeroTex(); }
    int prepassRgbTexture() { return prepassTex != 0 ? prepassTex : ensureDummyZeroTex(); }

    void resetAllState() {
        animeReady = false;
        animeBakedSeq = -1L;
        animeBakedGen = -1;
        prepassReady = false;
        prepassBakedSeq = -1L;
        prepassBakedGen = -1;
        prepassBakedMode = -1;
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

    /** High-pixel-target 5-tap OES RCAS + SDR tone-map prepass into a capped RGBA8 FBO. */
    boolean preparePrepassRgb(VideoOutput.Input input, int gen, float strength) {
        if (input == null || input.width < 64 || input.height < 64) return false;
        if (prepassReady && prepassBakedMode == SR_MODE_SGSR
                && prepassBakedSeq == input.frameSeq && prepassBakedGen == gen
                && prepassBakedSrcW == input.width && prepassBakedSrcH == input.height
                && prepassBakedLayout == input.layout
                && Math.abs(prepassBakedStrength - strength) <= 0.001f
                && Math.abs(prepassBakedHdr - input.hdrTransfer) <= 0.001f) {
            return true;
        }
        try {
            ensurePrepassProgram();
            int[] sz = resolvePrepassSize(input.width, input.height);
            ensurePrepassTarget(sz[0], sz[1]);

            glBindFramebuffer(GL_FRAMEBUFFER, prepassFbo);
            glViewport(0, 0, prepassW, prepassH);
            glUseProgram(prepassProg);
            glActiveTexture(GL_TEXTURE0);
            glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, input.texture);
            glUniform1i(prepassOes, 0);
            glUniformMatrix4fv(prepassTransform, 1, false, input.matrix, 0);
            glUniform2f(prepassTexel, 1f / input.width, 1f / input.height);
            glUniform1f(prepassStrength, strength);
            glUniform1f(prepassLayout, input.layout);
            if (prepassHdr >= 0) glUniform1f(prepassHdr, input.hdrTransfer);
            drawQuad(prepassPos);
            glBindFramebuffer(GL_FRAMEBUFFER, 0);

            prepassBakedSeq = input.frameSeq;
            prepassBakedGen = gen;
            prepassBakedMode = SR_MODE_SGSR;
            prepassBakedSrcW = input.width;
            prepassBakedSrcH = input.height;
            prepassBakedLayout = input.layout;
            prepassBakedStrength = strength;
            prepassBakedHdr = input.hdrTransfer;
            prepassReady = true;
            return true;
        } catch (RuntimeException e) {
            Log.w(TAG, "SR prepass failed, disabling on-device SR for this frame", e);
            glBindFramebuffer(GL_FRAMEBUFFER, 0);
            prepassReady = false;
            return false;
        }
    }

    /** High-pixel-target Anime compose: combines restored anime luma with 1-tap OES chroma into RGBA8 FBO. */
    boolean prepareAnimePrepassRgb(VideoOutput.Input input, int gen) {
        if (!animeReady || animeOutTex == 0 || input == null || input.width < 64 || input.height < 64) return false;
        if (prepassReady && prepassBakedMode == SR_MODE_ANIME_CNN
                && prepassBakedSeq == input.frameSeq && prepassBakedGen == gen
                && prepassBakedSrcW == input.width && prepassBakedSrcH == input.height
                && prepassBakedLayout == input.layout
                && Math.abs(prepassBakedStrength - srStrength) <= 0.001f
                && Math.abs(prepassBakedHdr - input.hdrTransfer) <= 0.001f) {
            return true;
        }
        try {
            ensureAnimeComposeProgram();
            ensurePrepassTarget(animeW, animeH);

            glBindFramebuffer(GL_FRAMEBUFFER, prepassFbo);
            glViewport(0, 0, prepassW, prepassH);
            glUseProgram(animeComposeProg);
            glActiveTexture(GL_TEXTURE0);
            glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, input.texture);
            glUniform1i(animeComposeOes, 0);
            glActiveTexture(GL_TEXTURE1);
            glBindTexture(GL_TEXTURE_2D, animeOutTex);
            glUniform1i(animeComposeLuma, 1);
            glUniformMatrix4fv(animeComposeTransform, 1, false, input.matrix, 0);
            if (animeComposeHdr >= 0) glUniform1f(animeComposeHdr, input.hdrTransfer);
            drawQuad(animeComposePos);
            glActiveTexture(GL_TEXTURE0);
            glBindFramebuffer(GL_FRAMEBUFFER, 0);

            prepassBakedSeq = input.frameSeq;
            prepassBakedGen = gen;
            prepassBakedMode = SR_MODE_ANIME_CNN;
            prepassBakedSrcW = input.width;
            prepassBakedSrcH = input.height;
            prepassBakedLayout = input.layout;
            prepassBakedStrength = srStrength;
            prepassBakedHdr = input.hdrTransfer;
            prepassReady = true;
            return true;
        } catch (RuntimeException e) {
            Log.w(TAG, "Anime RGB prepass compose failed", e);
            glActiveTexture(GL_TEXTURE0);
            glBindFramebuffer(GL_FRAMEBUFFER, 0);
            prepassReady = false;
            return false;
        }
    }

    /** Runs 2 lightweight source-resolution passes for Anime Luma restoration once per video frame. */
    boolean prepareAnimeLuma(VideoOutput.Input input, int gen) {
        if (!isEs3 || srMode != SR_MODE_ANIME_CNN || input == null || input.width < 64 || input.height < 64) {
            return false;
        }
        if (animeReady && animeBakedSeq == input.frameSeq && animeBakedGen == gen && animeW == input.width && animeH == input.height) {
            return true;
        }
        try {
            ensureAnimePrograms();
            ensureAnimeTargets(input.width, input.height);

            // Pass 1: OES -> SDR bilateral deblocked luma (animeTmpFbo)
            glBindFramebuffer(GL_FRAMEBUFFER, animeTmpFbo);
            glViewport(0, 0, animeW, animeH);
            glUseProgram(animeExtractProg);
            glActiveTexture(GL_TEXTURE0);
            glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, input.texture);
            glUniform1i(animeExtractOes, 0);
            glUniformMatrix4fv(animeExtractTransform, 1, false, input.matrix, 0);
            glUniform2f(animeExtractTexel, 1f / animeW, 1f / animeH);
            if (animeExtractHdr >= 0) glUniform1f(animeExtractHdr, input.hdrTransfer);
            drawQuad(animeExtractPos);

            // Pass 2: gradient-guided anime line-art restoration (animeOutFbo)
            glBindFramebuffer(GL_FRAMEBUFFER, animeOutFbo);
            glViewport(0, 0, animeW, animeH);
            glUseProgram(animeRestoreProg);
            glActiveTexture(GL_TEXTURE0);
            glBindTexture(GL_TEXTURE_2D, animeTmpTex);
            glUniform1i(animeRestoreLuma, 0);
            glUniform2f(animeRestoreTexel, 1f / animeW, 1f / animeH);
            glUniform1f(animeRestoreStrength, Math.max(0.6f, srStrength * 0.55f));
            drawQuad(animeRestorePos);

            glBindFramebuffer(GL_FRAMEBUFFER, 0);
            animeBakedSeq = input.frameSeq;
            animeBakedGen = gen;
            animeReady = true;
            return true;
        } catch (RuntimeException e) {
            Log.w(TAG, "Anime luma pass failed, falling back to SGSR", e);
            glBindFramebuffer(GL_FRAMEBUFFER, 0);
            animeReady = false;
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
        java.nio.ByteBuffer zero = java.nio.ByteBuffer.allocateDirect(4);
        glTexImage2D(GL_TEXTURE_2D, 0, GL_RGBA, 1, 1, 0, GL_RGBA, GL_UNSIGNED_BYTE, zero);
        glBindTexture(GL_TEXTURE_2D, 0);
        return dummyZeroTex;
    }

    private void ensureAnimePrograms() {
        if (animeExtractProg != 0 && animeRestoreProg != 0) return;
        animeExtractProg = link(QUAD_VS, ANIME_EXTRACT_OES_FS.replace("// COLOR_TRANSFER", hdrSource));
        animeExtractPos = glGetAttribLocation(animeExtractProg, "aPosition");
        animeExtractOes = glGetUniformLocation(animeExtractProg, "uOesTex");
        animeExtractTransform = glGetUniformLocation(animeExtractProg, "uTransform");
        animeExtractTexel = glGetUniformLocation(animeExtractProg, "uTexel");
        animeExtractHdr = glGetUniformLocation(animeExtractProg, "uHdrTransfer");

        animeRestoreProg = link(QUAD_VS, ANIME_RESTORE_FS);
        animeRestorePos = glGetAttribLocation(animeRestoreProg, "aPosition");
        animeRestoreLuma = glGetUniformLocation(animeRestoreProg, "uLumaTex");
        animeRestoreTexel = glGetUniformLocation(animeRestoreProg, "uTexel");
        animeRestoreStrength = glGetUniformLocation(animeRestoreProg, "uStrength");
    }

    private void ensureAnimeTargets(int w, int h) {
        if (animeTmpTex != 0 && animeOutTex != 0 && animeW == w && animeH == h) return;
        releaseAnimeTargets();
        int[] pair0 = createTarget(w, h, GLES30.GL_R8, GLES30.GL_RED, GL_UNSIGNED_BYTE);
        int[] pair1 = createTarget(w, h, GLES30.GL_R8, GLES30.GL_RED, GL_UNSIGNED_BYTE);
        animeTmpTex = pair0[0]; animeTmpFbo = pair0[1];
        animeOutTex = pair1[0]; animeOutFbo = pair1[1];
        animeW = w;
        animeH = h;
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

    private void ensureAnimeComposeProgram() {
        if (animeComposeProg != 0) return;
        animeComposeProg = link(QUAD_VS, ANIME_COMPOSE_RGB_FS.replace("// COLOR_TRANSFER", hdrSource));
        animeComposePos = glGetAttribLocation(animeComposeProg, "aPosition");
        animeComposeOes = glGetUniformLocation(animeComposeProg, "uOesTex");
        animeComposeLuma = glGetUniformLocation(animeComposeProg, "uLumaTex");
        animeComposeTransform = glGetUniformLocation(animeComposeProg, "uTransform");
        animeComposeHdr = glGetUniformLocation(animeComposeProg, "uHdrTransfer");
    }

    private void ensurePrepassTarget(int w, int h) {
        if (prepassTex != 0 && prepassFbo != 0 && prepassW == w && prepassH == h) return;
        releasePrepassTarget();
        int internalFmt = isEs3 ? GLES30.GL_RGBA8 : GL_RGBA;
        int[] pair = createTarget(w, h, internalFmt, GL_RGBA, GL_UNSIGNED_BYTE);
        prepassTex = pair[0];
        prepassFbo = pair[1];
        prepassW = w;
        prepassH = h;
    }

    private void releasePrepassTarget() {
        deleteFboTex(prepassFbo, prepassTex); prepassFbo = 0; prepassTex = 0;
        prepassW = 0; prepassH = 0;
    }

    private void releaseAnimeTargets() {
        deleteFboTex(animeTmpFbo, animeTmpTex); animeTmpFbo = 0; animeTmpTex = 0;
        deleteFboTex(animeOutFbo, animeOutTex); animeOutFbo = 0; animeOutTex = 0;
        animeW = 0; animeH = 0;
    }

    private static void deleteFboTex(int fbo, int tex) {
        if (fbo != 0) glDeleteFramebuffers(1, new int[]{fbo}, 0);
        if (tex != 0) glDeleteTextures(1, new int[]{tex}, 0);
    }

    void dispose() {
        releaseAnimeTargets();
        releasePrepassTarget();
        if (dummyZeroTex != 0) { glDeleteTextures(1, new int[]{dummyZeroTex}, 0); dummyZeroTex = 0; }
        if (animeExtractProg != 0) { glDeleteProgram(animeExtractProg); animeExtractProg = 0; }
        if (animeRestoreProg != 0) { glDeleteProgram(animeRestoreProg); animeRestoreProg = 0; }
        if (prepassProg != 0) { glDeleteProgram(prepassProg); prepassProg = 0; }
        if (animeComposeProg != 0) { glDeleteProgram(animeComposeProg); animeComposeProg = 0; }
    }
}
