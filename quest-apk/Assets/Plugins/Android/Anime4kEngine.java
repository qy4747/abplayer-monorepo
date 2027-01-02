package com.abplayer.xr;

import android.opengl.GLES11Ext;
import android.opengl.GLES30;
import android.util.Log;
import java.nio.FloatBuffer;

import static android.opengl.GLES20.*;

/**
 * Android GLES 3.0 runner for upstream MIT Anime4K v4.0.1 Mode B:
 *   OES->SDR RGBA8 -> Clamp_Highlights(Stats H/V) -> Restore_CNN_Soft_(S|M)
 *                  -> Upscale_CNN_x2_(S|M) + fused Clamp_Highlights(De-Ring).
 *
 * Design notes for mobile XR (Quest 3 / PICO Space Pro):
 *  - Runs at most once per decoded video frame (cached by frameSeq/gen/size/tier/hdr),
 *    never per 90Hz/120Hz display refresh.
 *  - Tier S (Quest 3 default) allocates only 2 ping-pong RGBA16F feature maps.
 *  - Tier M (PICO Space Pro default) allocates 8 RGBA16F feature maps and releases
 *    slots 2..7 immediately if stepped down to Tier S.
 *  - Issues explicit glFlush() preemption boundaries between CNN stages so Adreno
 *    never blocks the XR compositor / TimeWarp thread.
 *  - Zero glFinish() / zero glReadPixels() stalls; gracefully degrades M -> S -> false
 *    (caller falls back to SGSR) on unsupported extensions, FBO/OOM failure, or stalls.
 */
final class Anime4kEngine {
    private static final String TAG = "ABPlayerAnime4K";

    static final int TIER_OFF = 0;
    static final int TIER_SMALL = 1;
    static final int TIER_MEDIUM = 2;

    // 2x upscale ceiling: covers 720p->1440p and 1080p->4K (3840x2160) while keeping ultrawide
    // 2560x1080 on 1x Restore + Clamp_Highlights to stay within mobile texture/VRAM budgets.
    private static final int MAX_UPSCALE_OUT_W = 4096;
    private static final int MAX_UPSCALE_OUT_H = 2304;
    private static final long MAX_UPSCALE_SRC_PIXELS = 2_304_000L;
    private static final long MAX_INPUT_PIXELS = 2_800_000L;

    // Non-blocking submission-stall fuse (fires only if GL driver queues back up severely).
    private static final double STALL_THRESHOLD_MS = 28.0;
    private static final int STALL_CONSECUTIVE_LIMIT = 8;

    private static final String OES_QUAD_VS =
        "attribute vec2 aPosition;\n" +
        "varying vec2 vUv;\n" +
        "void main() {\n" +
        "    gl_Position = vec4(aPosition, 0.0, 1.0);\n" +
        "    vUv = aPosition * 0.5 + 0.5;\n" +
        "}\n";

    // Single-pass OES YUV->RGB + SDR tone-map into RGBA8 so all downstream 3x3 CNN passes
    // sample cached 2D RGBA8 textures instead of repeating OES matrix/color transforms 9x/pixel.
    private static final String OES_EXTRACT_RGB_FS =
        "#extension GL_OES_EGL_image_external : require\n" +
        "precision highp float;\n" +
        "uniform samplerExternalOES uOesTex;\n" +
        "uniform mat4 uTransform;\n" +
        "varying vec2 vUv;\n" +
        "// COLOR_TRANSFER\n" +
        "void main() {\n" +
        "    vec2 p = clamp(vUv, vec2(0.0), vec2(1.0));\n" +
        "    vec2 oesUv = (uTransform * vec4(p.x, 1.0 - p.y, 0.0, 1.0)).xy;\n" +
        "    vec3 rgb = toSdr(texture2D(uOesTex, oesUv).rgb);\n" +
        "    gl_FragColor = vec4(clamp(rgb, 0.0, 1.0), 1.0);\n" +
        "}\n";

    private static final class PassProg {
        int id;
        int uTexel = -1;
        int uClampHighlights = -1;
        int uSrcSize = -1;
    }

    private final boolean isEs3;
    private final FloatBuffer quad;
    private final String hdrSource;

    private boolean probed;
    private boolean supported;
    private boolean mediumFailed;
    private boolean runtimeDowngradedToSmall;
    private boolean runtimeOverloaded;
    private int consecutiveStalls;
    private int lastTierLogged = -1;

    // Shared programs
    private int oesProg, oesPos, oesTexLoc, oesTransformLoc, oesHdrLoc;
    private PassProg clampHProg;
    private PassProg clampVProg;
    private PassProg d2sProg;

    // Lazily compiled tier programs (Quest 3 never compiles Tier M)
    private PassProg[] restoreSProgs;
    private PassProg[] upscaleSProgs;
    private PassProg[] restoreMProgs;
    private PassProg[] upscaleMProgs;

    // Allocated targets
    private int allocSrcW, allocSrcH;
    private int allocFeatCount;
    private boolean allocUpscale;
    private int inputRgbTex, inputRgbFbo;
    private int statsTmpTex, statsTmpFbo;
    private int statsMaxTex, statsMaxFbo;
    private int restoredRgbTex, restoredRgbFbo;
    private int outRgbTex, outRgbFbo;
    private final int[] featTex = new int[8];
    private final int[] featFbo = new int[8];

    // Per-frame cache
    private boolean ready;
    private int activeOutTex;
    private int activeOutW, activeOutH;
    private int activeTierExecuted = TIER_OFF;
    private long bakedSeq = -1L;
    private int bakedGen = -1;
    private int bakedSrcW, bakedSrcH;
    private int bakedTier = -1;
    private float bakedHdr = -1f;

    Anime4kEngine(boolean isEs3, FloatBuffer quad, String hdrSource) {
        this.isEs3 = isEs3;
        this.quad = quad;
        this.hdrSource = hdrSource != null ? hdrSource : "";
    }

    boolean isReady() {
        return ready && activeOutTex != 0;
    }

    int outputTexture() {
        return activeOutTex;
    }

    int outputWidth() {
        return activeOutW;
    }

    int outputHeight() {
        return activeOutH;
    }

    int activeTier() {
        return activeTierExecuted;
    }

    void resetFrameCache() {
        ready = false;
        bakedSeq = -1L;
        bakedGen = -1;
        bakedTier = -1;
        runtimeDowngradedToSmall = false;
        runtimeOverloaded = false;
        consecutiveStalls = 0;
    }

    void onConfigTierChanged(int requestedTier) {
        if (requestedTier <= TIER_OFF) {
            resetFrameCache();
            releaseTargets();
            return;
        }
        // Dropping from Medium to Small frees feature slots 2..7 right away on next frame.
        if (requestedTier < TIER_MEDIUM && allocFeatCount > 2) {
            releaseExtraMediumFeatures();
        }
        if (requestedTier != bakedTier) {
            ready = false;
            bakedSeq = -1L;
        }
    }

    /**
     * Executes Anime4K Mode B for the current decoded video frame if not already cached.
     * Returns true when {@link #outputTexture()} contains a valid SDR RGBA8 texture ready
     * for 1-tap sampling by FlatVideo.frag (SR_MODE_PREPASS_RGB).
     */
    boolean prepareFrame(VideoOutput.Input input, int gen, int requestedTier) {
        if (!isEs3 || requestedTier <= TIER_OFF || input == null || input.width < 64 || input.height < 64) {
            return false;
        }
        long srcPixels = (long) input.width * input.height;
        if (srcPixels > MAX_INPUT_PIXELS) {
            return false;
        }
        if (!ensureProbed() || runtimeOverloaded) {
            return false;
        }

        int tier = requestedTier >= TIER_MEDIUM ? TIER_MEDIUM : TIER_SMALL;
        if (tier == TIER_MEDIUM && (mediumFailed || runtimeDowngradedToSmall)) {
            tier = TIER_SMALL;
        }

        if (ready && activeOutTex != 0
                && bakedSeq == input.frameSeq
                && bakedGen == gen
                && bakedSrcW == input.width
                && bakedSrcH == input.height
                && bakedTier == tier
                && Math.abs(bakedHdr - input.hdrTransfer) <= 0.001f) {
            return true;
        }

        boolean wantUpscale = canUpscale2x(input.width, input.height);
        long startNs = System.nanoTime();
        boolean ok = runForTier(input, tier, wantUpscale);
        if (!ok && tier == TIER_MEDIUM) {
            Log.w(TAG, "Anime4K Mode B (M) failed; stepping down to (S)");
            mediumFailed = true;
            releaseExtraMediumFeatures();
            tier = TIER_SMALL;
            ok = runForTier(input, tier, wantUpscale);
        }
        if (!ok) {
            ready = false;
            activeOutTex = 0;
            activeTierExecuted = TIER_OFF;
            return false;
        }

        double elapsedMs = (System.nanoTime() - startNs) * 1e-6;
        if (elapsedMs > STALL_THRESHOLD_MS) {
            consecutiveStalls++;
            if (consecutiveStalls >= STALL_CONSECUTIVE_LIMIT) {
                consecutiveStalls = 0;
                if (tier == TIER_MEDIUM) {
                    runtimeDowngradedToSmall = true;
                    Log.w(TAG, String.format(java.util.Locale.US,
                        "Anime4K (M) stalled %.1fms for %d frames; downgrading to (S)",
                        elapsedMs, STALL_CONSECUTIVE_LIMIT));
                } else {
                    runtimeOverloaded = true;
                    Log.w(TAG, String.format(java.util.Locale.US,
                        "Anime4K (S) stalled %.1fms for %d frames; falling back to SGSR",
                        elapsedMs, STALL_CONSECUTIVE_LIMIT));
                }
            }
        } else {
            consecutiveStalls = 0;
        }

        activeOutTex = wantUpscale ? outRgbTex : restoredRgbTex;
        activeOutW = wantUpscale ? input.width * 2 : input.width;
        activeOutH = wantUpscale ? input.height * 2 : input.height;
        activeTierExecuted = tier;
        bakedSeq = input.frameSeq;
        bakedGen = gen;
        bakedSrcW = input.width;
        bakedSrcH = input.height;
        bakedTier = tier;
        bakedHdr = input.hdrTransfer;
        ready = true;
        if (lastTierLogged != tier) {
            lastTierLogged = tier;
            Log.i(TAG, "Anime4K Mode B active: tier=" + (tier == TIER_MEDIUM ? "M" : "S")
                + " src=" + input.width + "x" + input.height
                + " out=" + activeOutW + "x" + activeOutH
                + " manifest=" + Anime4kShaders.UPSTREAM_MANIFEST);
        }
        return true;
    }

    private static boolean canUpscale2x(int srcW, int srcH) {
        return srcW * 2 <= MAX_UPSCALE_OUT_W
            && srcH * 2 <= MAX_UPSCALE_OUT_H
            && (long) srcW * srcH <= MAX_UPSCALE_SRC_PIXELS;
    }

    private boolean ensureProbed() {
        if (probed) return supported;
        probed = true;
        if (!isEs3) {
            supported = false;
            return false;
        }
        String ext = glGetString(GL_EXTENSIONS);
        supported = ext != null && (
            ext.contains("GL_EXT_color_buffer_half_float")
            || ext.contains("GL_EXT_color_buffer_float")
        );
        if (!supported) {
            Log.w(TAG, "Half-float render targets unavailable; Anime4K disabled");
        }
        return supported;
    }

    private boolean runForTier(VideoOutput.Input input, int tier, boolean wantUpscale) {
        try {
            ensureSharedPrograms();
            if (tier == TIER_MEDIUM) {
                ensureMediumPrograms();
            } else {
                ensureSmallPrograms();
            }
            int neededFeat = tier == TIER_MEDIUM ? 8 : 2;
            ensureTargets(input.width, input.height, neededFeat, wantUpscale);

            glDisable(GL_BLEND);
            glDisable(GL_DEPTH_TEST);
            glDisable(GL_SCISSOR_TEST);
            glDisable(GL_CULL_FACE);

            int srcW = input.width;
            int srcH = input.height;
            float invW = 1f / srcW;
            float invH = 1f / srcH;

            // 1. OES -> SDR RGBA8 source extract
            glBindFramebuffer(GL_FRAMEBUFFER, inputRgbFbo);
            glViewport(0, 0, srcW, srcH);
            glUseProgram(oesProg);
            glActiveTexture(GL_TEXTURE0);
            glBindTexture(GLES11Ext.GL_TEXTURE_EXTERNAL_OES, input.texture);
            glUniform1i(oesTexLoc, 0);
            glUniformMatrix4fv(oesTransformLoc, 1, false, input.matrix, 0);
            if (oesHdrLoc >= 0) glUniform1f(oesHdrLoc, input.hdrTransfer);
            drawQuad(oesPos);

            // 2. Anime4K_Clamp_Highlights Pass 1 & 2 (5-tap separable max luma)
            runSingleInputPass(clampHProg, inputRgbTex, statsTmpFbo, srcW, srcH, invW, invH);
            runSingleInputPass(clampVProg, statsTmpTex, statsMaxFbo, srcW, srcH, invW, invH);

            // 3. Restore_CNN_Soft_(S|M) -> restoredRgbTex
            if (tier == TIER_MEDIUM) {
                runRestoreMedium(srcW, srcH, invW, invH, !wantUpscale);
            } else {
                runRestoreSmall(srcW, srcH, invW, invH, !wantUpscale);
            }
            glFlush();

            // 4. Upscale_CNN_x2_(S|M) + fused Clamp_Highlights -> outRgbTex (2W x 2H)
            if (wantUpscale) {
                int lastFeatTex = (tier == TIER_MEDIUM)
                    ? runUpscaleMedium(srcW, srcH, invW, invH)
                    : runUpscaleSmall(srcW, srcH, invW, invH);
                glFlush();

                glBindFramebuffer(GL_FRAMEBUFFER, outRgbFbo);
                glViewport(0, 0, srcW * 2, srcH * 2);
                glUseProgram(d2sProg.id);
                bindTex2D(0, restoredRgbTex);
                bindTex2D(1, lastFeatTex);
                bindTex2D(2, statsMaxTex);
                if (d2sProg.uSrcSize >= 0) {
                    GLES30.glUniform2i(d2sProg.uSrcSize, srcW, srcH);
                }
                drawQuad(0);
            }

            cleanupBindings();
            return true;
        } catch (RuntimeException e) {
            Log.w(TAG, "Anime4K execution failed (tier=" + tier + ")", e);
            cleanupBindings();
            if (tier == TIER_SMALL) {
                supported = false;
            }
            return false;
        }
    }

    private void runRestoreSmall(int w, int h, float invW, float invH, boolean clampHere) {
        // Pass 0: MAIN -> feat[0]
        runSingleInputPass(restoreSProgs[0], inputRgbTex, featFbo[0], w, h, invW, invH);
        // Pass 1: feat[0] -> feat[1]
        runSingleInputPass(restoreSProgs[1], featTex[0], featFbo[1], w, h, invW, invH);
        // Pass 2: feat[1] -> feat[0]
        runSingleInputPass(restoreSProgs[2], featTex[1], featFbo[0], w, h, invW, invH);
        // Pass 3: MAIN (0) + feat[0] (1) + statsMax (2) -> restoredRgb
        PassProg last = restoreSProgs[3];
        glBindFramebuffer(GL_FRAMEBUFFER, restoredRgbFbo);
        glViewport(0, 0, w, h);
        glUseProgram(last.id);
        bindTex2D(0, inputRgbTex);
        bindTex2D(1, featTex[0]);
        bindTex2D(2, statsMaxTex);
        if (last.uTexel >= 0) glUniform2f(last.uTexel, invW, invH);
        if (last.uClampHighlights >= 0) glUniform1f(last.uClampHighlights, clampHere ? 1f : 0f);
        drawQuad(0);
    }

    private int runUpscaleSmall(int w, int h, float invW, float invH) {
        // Pass 0: restoredRgb -> feat[0]
        runSingleInputPass(upscaleSProgs[0], restoredRgbTex, featFbo[0], w, h, invW, invH);
        // Pass 1: feat[0] -> feat[1]
        runSingleInputPass(upscaleSProgs[1], featTex[0], featFbo[1], w, h, invW, invH);
        // Pass 2: feat[1] -> feat[0]
        runSingleInputPass(upscaleSProgs[2], featTex[1], featFbo[0], w, h, invW, invH);
        // Pass 3: feat[0] -> feat[1] (conv2d_last_tf)
        runSingleInputPass(upscaleSProgs[3], featTex[0], featFbo[1], w, h, invW, invH);
        return featTex[1];
    }

    private void runRestoreMedium(int w, int h, float invW, float invH, boolean clampHere) {
        runSingleInputPass(restoreMProgs[0], inputRgbTex, featFbo[0], w, h, invW, invH);
        for (int i = 1; i <= 6; i++) {
            runSingleInputPass(restoreMProgs[i], featTex[i - 1], featFbo[i], w, h, invW, invH);
            if (i == 3) glFlush();
        }
        // Pass 7: MAIN (0) + feat[0..6] (1..7) + statsMax (8) -> restoredRgb
        PassProg last = restoreMProgs[7];
        glBindFramebuffer(GL_FRAMEBUFFER, restoredRgbFbo);
        glViewport(0, 0, w, h);
        glUseProgram(last.id);
        bindTex2D(0, inputRgbTex);
        for (int i = 0; i < 7; i++) {
            bindTex2D(i + 1, featTex[i]);
        }
        bindTex2D(8, statsMaxTex);
        if (last.uClampHighlights >= 0) glUniform1f(last.uClampHighlights, clampHere ? 1f : 0f);
        drawQuad(0);
    }

    private int runUpscaleMedium(int w, int h, float invW, float invH) {
        runSingleInputPass(upscaleMProgs[0], restoredRgbTex, featFbo[0], w, h, invW, invH);
        for (int i = 1; i <= 6; i++) {
            runSingleInputPass(upscaleMProgs[i], featTex[i - 1], featFbo[i], w, h, invW, invH);
            if (i == 3) glFlush();
        }
        // Pass 7: feat[0..6] (0..6) -> feat[7] (conv2d_last_tf)
        PassProg last = upscaleMProgs[7];
        glBindFramebuffer(GL_FRAMEBUFFER, featFbo[7]);
        glViewport(0, 0, w, h);
        glUseProgram(last.id);
        for (int i = 0; i < 7; i++) {
            bindTex2D(i, featTex[i]);
        }
        drawQuad(0);
        return featTex[7];
    }

    private void runSingleInputPass(PassProg prog, int srcTex, int dstFbo, int w, int h, float invW, float invH) {
        glBindFramebuffer(GL_FRAMEBUFFER, dstFbo);
        glViewport(0, 0, w, h);
        glUseProgram(prog.id);
        bindTex2D(0, srcTex);
        if (prog.uTexel >= 0) glUniform2f(prog.uTexel, invW, invH);
        drawQuad(0);
    }

    private static void bindTex2D(int unit, int texId) {
        glActiveTexture(GL_TEXTURE0 + unit);
        glBindTexture(GL_TEXTURE_2D, texId);
    }

    private void drawQuad(int posLoc) {
        glVertexAttribPointer(posLoc, 2, GL_FLOAT, false, 0, quad);
        glEnableVertexAttribArray(posLoc);
        glDrawArrays(GL_TRIANGLE_STRIP, 0, 4);
    }

    private void cleanupBindings() {
        for (int unit = 8; unit >= 1; unit--) {
            glActiveTexture(GL_TEXTURE0 + unit);
            glBindTexture(GL_TEXTURE_2D, 0);
        }
        glActiveTexture(GL_TEXTURE0);
        glBindTexture(GL_TEXTURE_2D, 0);
        glBindFramebuffer(GL_FRAMEBUFFER, 0);
    }

    private void ensureSharedPrograms() {
        if (oesProg != 0 && clampHProg != null && clampVProg != null && d2sProg != null) return;
        if (oesProg == 0) {
            oesProg = linkWithPos0(OES_QUAD_VS, OES_EXTRACT_RGB_FS.replace("// COLOR_TRANSFER", hdrSource));
            oesPos = 0;
            oesTexLoc = glGetUniformLocation(oesProg, "uOesTex");
            oesTransformLoc = glGetUniformLocation(oesProg, "uTransform");
            oesHdrLoc = glGetUniformLocation(oesProg, "uHdrTransfer");
        }
        if (clampHProg == null) {
            clampHProg = linkPass(Anime4kShaders.CLAMP_STATS_H_FS, 1, -1);
        }
        if (clampVProg == null) {
            clampVProg = linkPass(Anime4kShaders.CLAMP_STATS_V_FS, 1, -1);
        }
        if (d2sProg == null) {
            d2sProg = linkPass(Anime4kShaders.UPSCALE_DEPTH_TO_SPACE_FS, 2, 2);
        }
    }

    private void ensureSmallPrograms() {
        if (restoreSProgs != null && upscaleSProgs != null) return;
        PassProg[] r = new PassProg[Anime4kShaders.RESTORE_SOFT_S_FS.length];
        PassProg[] u = new PassProg[Anime4kShaders.UPSCALE_X2_S_FS.length];
        try {
            for (int i = 0; i < r.length; i++) {
                boolean isLast = i == r.length - 1;
                r[i] = linkPass(Anime4kShaders.RESTORE_SOFT_S_FS[i], isLast ? 2 : 1, isLast ? 2 : -1);
            }
            for (int i = 0; i < u.length; i++) {
                u[i] = linkPass(Anime4kShaders.UPSCALE_X2_S_FS[i], 1, -1);
            }
            restoreSProgs = r;
            upscaleSProgs = u;
        } catch (RuntimeException e) {
            deletePassArray(r);
            deletePassArray(u);
            throw e;
        }
    }

    private void ensureMediumPrograms() {
        if (restoreMProgs != null && upscaleMProgs != null) return;
        PassProg[] r = new PassProg[Anime4kShaders.RESTORE_SOFT_M_FS.length];
        PassProg[] u = new PassProg[Anime4kShaders.UPSCALE_X2_M_FS.length];
        try {
            for (int i = 0; i < r.length; i++) {
                boolean isLast = i == r.length - 1;
                r[i] = linkPass(Anime4kShaders.RESTORE_SOFT_M_FS[i], isLast ? 8 : 1, isLast ? 8 : -1);
            }
            for (int i = 0; i < u.length; i++) {
                boolean isLast = i == u.length - 1;
                u[i] = linkPass(Anime4kShaders.UPSCALE_X2_M_FS[i], isLast ? 7 : 1, -1);
            }
            restoreMProgs = r;
            upscaleMProgs = u;
        } catch (RuntimeException e) {
            deletePassArray(r);
            deletePassArray(u);
            throw e;
        }
    }

    private static PassProg linkPass(String fsSrc, int texCount, int statsUnit) {
        PassProg p = new PassProg();
        p.id = link(Anime4kShaders.VERTEX_SHADER, fsSrc);
        glUseProgram(p.id);
        for (int i = 0; i < texCount; i++) {
            int loc = glGetUniformLocation(p.id, "uTex" + i);
            if (loc >= 0) glUniform1i(loc, i);
        }
        if (statsUnit >= 0) {
            int loc = glGetUniformLocation(p.id, "uStatsMax");
            if (loc >= 0) glUniform1i(loc, statsUnit);
        }
        p.uTexel = glGetUniformLocation(p.id, "uTexel");
        p.uClampHighlights = glGetUniformLocation(p.id, "uClampHighlights");
        p.uSrcSize = glGetUniformLocation(p.id, "uSrcSize");
        glUseProgram(0);
        return p;
    }

    private void ensureTargets(int srcW, int srcH, int neededFeat, boolean wantUpscale) {
        boolean baseMatches = allocSrcW == srcW && allocSrcH == srcH
            && inputRgbTex != 0 && restoredRgbTex != 0 && statsTmpTex != 0 && statsMaxTex != 0;
        if (!baseMatches) {
            releaseTargets();
            int[] in = null, st0 = null, st1 = null, res = null;
            try {
                in = createTarget(srcW, srcH, GLES30.GL_RGBA8, GL_RGBA, GL_UNSIGNED_BYTE, GL_LINEAR);
                st0 = createTarget(srcW, srcH, GLES30.GL_R8, GLES30.GL_RED, GL_UNSIGNED_BYTE, GL_LINEAR);
                st1 = createTarget(srcW, srcH, GLES30.GL_R8, GLES30.GL_RED, GL_UNSIGNED_BYTE, GL_LINEAR);
                res = createTarget(srcW, srcH, GLES30.GL_RGBA8, GL_RGBA, GL_UNSIGNED_BYTE, GL_LINEAR);
            } catch (RuntimeException e) {
                if (in != null) deleteFboTex(in[1], in[0]);
                if (st0 != null) deleteFboTex(st0[1], st0[0]);
                if (st1 != null) deleteFboTex(st1[1], st1[0]);
                if (res != null) deleteFboTex(res[1], res[0]);
                throw e;
            }
            inputRgbTex = in[0]; inputRgbFbo = in[1];
            statsTmpTex = st0[0]; statsTmpFbo = st0[1];
            statsMaxTex = st1[0]; statsMaxFbo = st1[1];
            restoredRgbTex = res[0]; restoredRgbFbo = res[1];
            allocSrcW = srcW;
            allocSrcH = srcH;
        }
        if (allocFeatCount < neededFeat) {
            for (int i = allocFeatCount; i < neededFeat; i++) {
                int[] ft = createTarget(srcW, srcH, GLES30.GL_RGBA16F, GL_RGBA, GLES30.GL_HALF_FLOAT, GL_NEAREST);
                featTex[i] = ft[0];
                featFbo[i] = ft[1];
                allocFeatCount = i + 1;
            }
        } else if (allocFeatCount > neededFeat) {
            for (int i = neededFeat; i < allocFeatCount; i++) {
                deleteFboTex(featFbo[i], featTex[i]);
                featFbo[i] = 0;
                featTex[i] = 0;
            }
            allocFeatCount = neededFeat;
        }
        if (wantUpscale && (!allocUpscale || outRgbTex == 0)) {
            deleteFboTex(outRgbFbo, outRgbTex);
            int[] out = createTarget(srcW * 2, srcH * 2, GLES30.GL_RGBA8, GL_RGBA, GL_UNSIGNED_BYTE, GL_LINEAR);
            outRgbTex = out[0];
            outRgbFbo = out[1];
            allocUpscale = true;
        } else if (!wantUpscale && outRgbTex != 0) {
            deleteFboTex(outRgbFbo, outRgbTex);
            outRgbFbo = 0;
            outRgbTex = 0;
            allocUpscale = false;
        }
    }

    private void releaseExtraMediumFeatures() {
        for (int i = 2; i < featTex.length; i++) {
            deleteFboTex(featFbo[i], featTex[i]);
            featFbo[i] = 0;
            featTex[i] = 0;
        }
        if (allocFeatCount > 2) allocFeatCount = 2;
    }

    void releaseTargets() {
        deleteFboTex(inputRgbFbo, inputRgbTex); inputRgbFbo = 0; inputRgbTex = 0;
        deleteFboTex(statsTmpFbo, statsTmpTex); statsTmpFbo = 0; statsTmpTex = 0;
        deleteFboTex(statsMaxFbo, statsMaxTex); statsMaxFbo = 0; statsMaxTex = 0;
        deleteFboTex(restoredRgbFbo, restoredRgbTex); restoredRgbFbo = 0; restoredRgbTex = 0;
        deleteFboTex(outRgbFbo, outRgbTex); outRgbFbo = 0; outRgbTex = 0;
        for (int i = 0; i < featTex.length; i++) {
            deleteFboTex(featFbo[i], featTex[i]);
            featFbo[i] = 0;
            featTex[i] = 0;
        }
        allocSrcW = 0;
        allocSrcH = 0;
        allocFeatCount = 0;
        allocUpscale = false;
        activeOutTex = 0;
        activeOutW = 0;
        activeOutH = 0;
        ready = false;
    }

    void dispose() {
        releaseTargets();
        if (oesProg != 0) { glDeleteProgram(oesProg); oesProg = 0; }
        deletePass(clampHProg); clampHProg = null;
        deletePass(clampVProg); clampVProg = null;
        deletePass(d2sProg); d2sProg = null;
        deletePassArray(restoreSProgs); restoreSProgs = null;
        deletePassArray(upscaleSProgs); upscaleSProgs = null;
        deletePassArray(restoreMProgs); restoreMProgs = null;
        deletePassArray(upscaleMProgs); upscaleMProgs = null;
    }

    private static void deletePass(PassProg p) {
        if (p != null && p.id != 0) {
            glDeleteProgram(p.id);
            p.id = 0;
        }
    }

    private static void deletePassArray(PassProg[] arr) {
        if (arr == null) return;
        for (PassProg p : arr) deletePass(p);
    }

    private static int[] createTarget(int w, int h, int internalFmt, int fmt, int type, int filter) {
        int[] tex = new int[1];
        int[] fbo = new int[1];
        glGenTextures(1, tex, 0);
        glGenFramebuffers(1, fbo, 0);
        glBindTexture(GL_TEXTURE_2D, tex[0]);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MIN_FILTER, filter);
        glTexParameteri(GL_TEXTURE_2D, GL_TEXTURE_MAG_FILTER, filter);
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
            throw new IllegalStateException("Anime4K FBO incomplete (" + w + "x" + h + ", fmt=0x"
                + Integer.toHexString(internalFmt) + "): 0x" + Integer.toHexString(st));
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
            throw new IllegalStateException("Anime4K shader compile failed: " + log);
        }
        return id;
    }

    private static int linkWithPos0(String vsSrc, String fsSrc) {
        int vs = compile(GL_VERTEX_SHADER, vsSrc);
        int fs = compile(GL_FRAGMENT_SHADER, fsSrc);
        int p = glCreateProgram();
        glAttachShader(p, vs);
        glAttachShader(p, fs);
        glBindAttribLocation(p, 0, "aPosition");
        glLinkProgram(p);
        glDeleteShader(vs);
        glDeleteShader(fs);
        int[] ok = new int[1];
        glGetProgramiv(p, GL_LINK_STATUS, ok, 0);
        if (ok[0] == 0) {
            String log = glGetProgramInfoLog(p);
            glDeleteProgram(p);
            throw new IllegalStateException("Anime4K program link failed: " + log);
        }
        return p;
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
            throw new IllegalStateException("Anime4K program link failed: " + log);
        }
        return p;
    }

    private static void deleteFboTex(int fbo, int tex) {
        if (fbo != 0) glDeleteFramebuffers(1, new int[]{fbo}, 0);
        if (tex != 0) glDeleteTextures(1, new int[]{tex}, 0);
    }
}
