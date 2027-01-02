"""Self-contained OpenJDK unit test exercising production VideoOutput.Input DV5/FrameMeta
and DecodeCapabilities.parseDolbyVisionProfileMask directly from the Android Java sources."""
from __future__ import annotations

import subprocess
import sys
import tempfile
from pathlib import Path


def main() -> int:
    repo_root = Path(__file__).resolve().parents[4]
    jdk = repo_root.parent / ".toolchain/Unity/6000.0.85f2/Editor/Data/PlaybackEngines/AndroidPlayer/OpenJDK/bin"
    if not (jdk / "javac.exe").exists():
        jdk = Path("D:/AndroidToolchain/jdk-17.0.20.1+1/bin")
    javac = jdk / "javac.exe"
    java = jdk / "java.exe"
    if not javac.exists():
        raise FileNotFoundError(f"JDK javac not found: {javac}")

    android_dir = Path(__file__).resolve().parents[3] / "Assets/Plugins/Android"
    vo_src = (android_dir / "VideoOutput.java").read_text(encoding="utf-8")
    dc_src = (android_dir / "DecodeCapabilities.java").read_text(encoding="utf-8")

    # Extract exact production VideoOutput.Input class, surfaceMatchesHdrTransfer/Output, notify/switchIfAligned, and DecodeCapabilities.parseDolbyVisionProfileMask.
    input_body = vo_src[vo_src.index("    static final class Input {"):vo_src.index("    private final Events events;")]
    match_hdr_fn = vo_src[vo_src.index("    private static boolean surfaceMatchesHdrTransfer("):vo_src.index("    private boolean flatTargetIsDirectHdr(")]
    notify_color_fns = vo_src[vo_src.index("    private void notifyColorInfoIfChanged("):vo_src.index("    private static String injectDefine(")]
    switch_fn = vo_src[vo_src.index("    private static final long ALIGN_TOLERANCE_MS"):vo_src.index("    private void tickDepth()")]
    retry_switch_fns = vo_src[vo_src.index("    private void retryPicoSwitch("):vo_src.index("    private Input depthOwner;")]
    # Verify present() never fakes events.presented on hdrSurfaceMismatch and guards ENTIRE wantUnityExport (incl. recreateLightingSurfaceIfNeeded)
    mismatch_slice = vo_src[vo_src.index("boolean hdrSurfaceMismatch;"):vo_src.index("boolean shared = picoLayer[index]")]
    assert "events.presented" not in mismatch_slice and "return false;" in mismatch_slice, "hdrSurfaceMismatch must return false without faking events.presented"
    aux_slice = vo_src[vo_src.index("if (wantUnityExport) {"):vo_src.index("return drawCompositor || unitySwapped;")]
    assert aux_slice.index("try {") < aux_slice.index("recreateLightingSurfaceIfNeeded("), "recreateLightingSurfaceIfNeeded must be inside primary-commit exception guard"
    assert "catch (RuntimeException | OutOfMemoryError e)" in aux_slice and "if (drawCompositor) {" in aux_slice, "auxiliary lighting RuntimeException/OOM must not falsify primary compositor commit"
    # Verify draw() directHdrOut uses flatSampledTransfer (VFI actual sampled slot) instead of latest input.hdrTransfer
    draw_slice = vo_src[vo_src.index("boolean flatUsesVfiSample ="):vo_src.index("boolean deferDv5ToUnityPano =")]
    assert "surfaceMatchesHdrTransfer(flatHdrOutputTransfer, flatSampledTransfer, flatSampledDv5)" in draw_slice, "draw() directHdrOut must use actual VFI sampled transfer"
    # Verify PlaybackSession.OnTrackSwitchCommitted & CancelSecondaryTrack idempotency + 3-state QueryTrackSwitchState reconciliation
    ps_src = (Path(__file__).resolve().parents[3] / "Assets/ABPlayer/Scripts/PlaybackSession.cs").read_text(encoding="utf-8")
    commit_fn = ps_src[ps_src.index("public void OnTrackSwitchCommitted("):ps_src.index("internal static VideoPlayer CreateDesktopDecoder(")]
    commit_code = "\n".join(l for l in commit_fn.splitlines() if not l.lstrip().startswith("//"))
    assert "cancelRequested" not in commit_code.split("ReadTag", 1)[0], "OnTrackSwitchCommitted must accept a real Java commit even if cancelRequested raced it"
    cancel_fn = ps_src[ps_src.index("public void CancelSecondaryTrack("):ps_src.index("void ClearSecondary(")]
    assert "if (switchPending)" in cancel_fn and "if (!cancelRequested)" in cancel_fn, "CancelSecondaryTrack must be idempotent while switchPending && cancelRequested"
    assert "QueryTrackSwitchState" in ps_src and "if (switchState == 1)" in ps_src, "TickPlayback timeout must distinguish GL-switched pending state (1) from main committed (2)"
    # Verify VideoOutput.retryPicoSwitch rolls back & fails on exhaustion instead of faking events.presented
    retry_switch_code = "\n".join(l for l in retry_switch_fns.splitlines() if not l.lstrip().startswith("//"))
    assert "events.presented" not in retry_switch_code and 'events.failed(input, "PICO_SWITCH_PUBLISH_TIMEOUT")' in retry_switch_code, \
        "retryPicoSwitch must NEVER fake events.presented on 0 publishes; must roll back to previous active and fail candidate"
    # Verify VideoOutput.close(Input) restores still-live previous active track if pending candidate fails/closes before first AHB ack
    close_slice = vo_src[vo_src.index("    void close(Input input) {"):vo_src.index("    void dispose() {")]
    assert "Input restorePrev = (pendingPicoSwitch == input && active == input" in close_slice \
        and "if (restorePrev == null && rvmPipeline != null && rvmPipeline.isActiveOrExiting())" in close_slice \
        and "if (restorePrev != null && restorePrev.live && active == null)" in close_slice \
        and "rollbackPendingPicoSwitch(restorePrev, restoreGen);" in close_slice, \
        "close(Input) must preserve prev RVM and delegate rollback to rollbackPendingPicoSwitch"
    sync_route_slice = vo_src[vo_src.index("    private void syncVfiSurfaceRoute() {"):vo_src.index("    private void onVfiZeroCopyFailedOnGl() {")]
    assert "if (pendingPicoSwitch != null && pendingPicoSwitch == active" in sync_route_slice \
        and "vfiSwappedOwner == pendingPicoSwitchPrevious" not in sync_route_slice, \
        "syncVfiSurfaceRoute must block candidate RVM ring setup for BOTH ring-backed and >4096 SurfaceTexture-backed prev tracks"
    ingested_slice = vo_src[vo_src.index("    private void onVfiFrameIngestedOnGl() {"):vo_src.index("    private void onVfiVsync(")]
    assert "if (rvmRouting && pendingPicoSwitch != null && pendingPicoSwitch == active) return;" in ingested_slice, \
        "onVfiFrameIngestedOnGl must isolate unconfirmed pendingPicoSwitch candidate on RVM route without affecting plain VFI"
    assert "if (!wasDv5 && input.dvProfile5 && input == active && input != pendingPicoSwitch)" in vo_src, \
        "frame() must defer DV5 3D/RVM teardown while candidate is still an unconfirmed pendingPicoSwitch"
    dv5_toggle_slice = vo_src[vo_src.index("    void setPicoDv5StaticRestoreAllowed("):vo_src.index("    private void disableActive3DForDv5(")]
    assert "if (active != pendingPicoSwitch)" in dv5_toggle_slice and "if (pendingPicoSwitchPrevious != null)" in dv5_toggle_slice, \
        "setPicoDv5StaticRestoreAllowed must not destroy prevActive RVM while pendingPicoSwitch is unconfirmed"
    assert "input != pendingPicoSwitch && rvmPipeline != null" in vo_src, \
        "frame() must isolate unconfirmed pendingPicoSwitch candidate from feeding prev RVM pipeline"
    tick_rvm_slice = vo_src[vo_src.index("    private void tickRvmPipeline() {"):vo_src.index("    void setStereoEyeSwap(")]
    assert "if (pendingPicoSwitch != null && pendingPicoSwitch == active)" in tick_rvm_slice \
        and "rvmPipeline.reanchorStallTimers();" in tick_rvm_slice, \
        "tickRvmPipeline() must pause candidate pumping AND re-anchor RVM stall timers while async AHB switch is unconfirmed"
    rvm_src = (android_dir / "NativeRvmPipeline.java").read_text(encoding="utf-8")
    rvm_reanchor_fn = rvm_src[rvm_src.index("    void reanchorStallTimers() {"):rvm_src.index("    /** Pumps async download")]
    rvm_latest_fn = rvm_src[rvm_src.index("    boolean isLatestCapturedFrame("):rvm_src.index("    /** Returns true when maskRing contains")]
    rvm_matched_fn = rvm_src[rvm_src.index("    boolean hasMatchedMask("):rvm_src.index("    /**\n     * Selects the best PTS-matched")]
    assert "pendingInferSinceNs = nowNs;" in rvm_reanchor_fn and "pboIssuedNs = nowNs;" in rvm_reanchor_fn, \
        "NativeRvmPipeline.reanchorStallTimers must re-anchor both pendingInferSinceNs and pboIssuedNs"
    assert "MAX_MASK_SKEW_US" in rvm_matched_fn, "NativeRvmPipeline.hasMatchedMask must enforce MAX_MASK_SKEW_US"
    assert "lastCapturedSeq" in rvm_latest_fn, "NativeRvmPipeline.isLatestCapturedFrame must verify lastCapturedSeq/outputGen"
    assert rvm_src.count("if (lastCapturedSeq == pboFrameSeq) lastCapturedSeq = -1L;") >= 2, \
        "NativeRvmPipeline.pollPboReadback must clear lastCapturedSeq on readback/submit failure"
    # Verify RVM anti-flash invariants:
    # 1. Static-tensor tier change (High <-> Balanced <-> Eco) never wipes masks or resets recurrent states.
    rvm_tier_fn = rvm_src[rvm_src.index("    private void applyTierChange("):rvm_src.index("    private void pollThermalStatus(")]
    assert "bumpResetEpoch" not in rvm_tier_fn and "nativeResetRecurrent" not in rvm_tier_fn, \
        "applyTierChange must preserve masks & recurrent states across cadence-only tier changes (no opaque flash)"
    # 2. present() & draw() never fall back to frozen input.texture when decoder is swapped onto vfiRing.
    present_slice = vo_src[vo_src.index("    private boolean present(Input input, boolean switched, boolean updateLighting, int expectedRequestedLayer)"):vo_src.index("        boolean rvmDriving =")]
    assert "boolean ringSwapped = vfiSwappedOwner == input && vfiSwappedSurface != null" in present_slice \
        and "if (activeVfiKeyframeSlot == null || activeVfiKeyframeSlot.state != VfiFrameRing.SLOT_READY)" in present_slice \
        and "shouldHoldForInitialEpochMask" in present_slice, \
        "present() must never sample frozen input.texture while vfiRing owns the decoder surface"
    draw_guard_slice = vo_src[vo_src.index("VfiFrameRing.Slot vfiKeyframe ="):vo_src.index("boolean useHeld =")]
    assert "vfiSwappedOwner == input && vfiSwappedSurface != null" in draw_guard_slice and "lastDrawAborted = true;" in draw_guard_slice, \
        "draw() must abort rather than sample frozen input.texture when vfiRing owns the decoder surface"
    # 3. tickRvmPipeline() must pace active ring playback via scheduleVfiVsync() instead of off-VSync duplicate swaps.
    assert "if (isRvmRingRoutingActive() && syncPlaying)" in tick_rvm_slice and "scheduleVfiVsync();" in tick_rvm_slice, \
        "tickRvmPipeline must schedule VSync during active ring playback rather than off-VSync drawActive()"
    # Extract production resolveActiveMaskTexture & shouldHoldForInitialEpochMask to unit-test in Java harness
    rvm_hold_and_resolve = rvm_src[rvm_src.index("    /** Returns true right after a seek/discontinuity"):rvm_src.index("    String formatStatus()")]
    # Verify VideoConversionController.OnTrackCommitted synchronizes late real commits when ClearLocalConversion raced
    vcc_src = (Path(__file__).resolve().parents[3] / "Assets/ABPlayer/Scripts/VideoConversionController.cs").read_text(encoding="utf-8")
    vcc_commit = vcc_src[vcc_src.index("void OnTrackCommitted("):vcc_src.index("IEnumerator WatchFull(")]
    assert "if (!switching)" in vcc_commit and "DecoderOpened(content, session);" in vcc_commit.split("if (!switching)", 1)[1].split("return;", 1)[0], \
        "VideoConversionController.OnTrackCommitted must synchronize decoderTrack even if ClearLocalConversion cleared switching"
    # Verify consecutive staging replacement preserves picoFlatBindingStolenByPending and recovers across HDR, curvature, and resolution cancel sites
    hdr_cs = (Path(__file__).resolve().parents[3] / "Assets/ABPlayer/Scripts/MyVulkanSurfacePlugin.Hdr.cs").read_text(encoding="utf-8")
    assert "!_pendingFlatOverlay && picoFlatBindingStolenByPending" in hdr_cs, "ReevaluatePicoHdrRoute must restore BindFlat across consecutive staging replacements"
    mv_cs = (Path(__file__).resolve().parents[3] / "Assets/ABPlayer/Scripts/MyVulkanSurfacePlugin.cs").read_text(encoding="utf-8")
    assert mv_cs.count("ReevaluatePicoHdrRoute(triggerSurfaceRebuild: true);") >= 3, "curvature, resolution, and Update recovery sites must restore flat binding"
    # Verify VideoOutput.setPicoSceneVideo preserves RVM ring held frame & PTS while paused (P1-2)
    scene_slice = vo_src[vo_src.index("    void setPicoSceneVideo(boolean enabled) {"):vo_src.index("    void unbindSync(boolean spherical) {")]
    assert "isRvmRingRoutingActive()" in scene_slice and "VfiFrameRing.SLOT_READY" in scene_slice, \
        "setPicoSceneVideo must preserve valid RVM held frame and PTS across paused Quad <-> Scene switches"
    dc_method = dc_src[dc_src.index("    static int parseDolbyVisionProfileMask("):dc_src.index("    private static boolean supportsTenBit(")]

    work = Path(tempfile.mkdtemp(prefix="abp-hdr-dv5-java-test-")).resolve()
    try:
        (work / "android/os").mkdir(parents=True)
        (work / "android/media").mkdir(parents=True)
        (work / "android/hardware").mkdir(parents=True)
        (work / "android/graphics").mkdir(parents=True)
        (work / "android/view").mkdir(parents=True)
        (work / "android/util").mkdir(parents=True)
        (work / "com/abplayer/xr").mkdir(parents=True)

        (work / "android/os/Build.java").write_text(
            'package android.os; public class Build { public static final String MODEL = "B3110"; '
            'public static class VERSION { public static final int SDK_INT = 33; } }\n',
            encoding="utf-8",
        )
        (work / "android/media/MediaFormat.java").write_text(
            "package android.media;\npublic class MediaFormat {\n"
            "  public static final int COLOR_STANDARD_BT709 = 1;\n"
            "  public static final int COLOR_STANDARD_BT2020 = 6;\n"
            "  public static final int COLOR_TRANSFER_LINEAR = 1;\n"
            "  public static final int COLOR_TRANSFER_SDR_VIDEO = 3;\n"
            "  public static final int COLOR_TRANSFER_ST2084 = 6;\n"
            "  public static final int COLOR_TRANSFER_HLG = 7;\n}\n",
            encoding="utf-8",
        )
        (work / "android/media/MediaCodecInfo.java").write_text(
            "package android.media;\npublic class MediaCodecInfo {\n"
            "  public static class CodecProfileLevel {\n"
            "    public static final int DolbyVisionProfileDvavPer = 1;\n"
            "    public static final int DolbyVisionProfileDvavPen = 2;\n"
            "    public static final int DolbyVisionProfileDvheDer = 4;\n"
            "    public static final int DolbyVisionProfileDvheDen = 8;\n"
            "    public static final int DolbyVisionProfileDvheDtr = 16;\n"
            "    public static final int DolbyVisionProfileDvheStn = 32;\n"
            "    public static final int DolbyVisionProfileDvheDth = 64;\n"
            "    public static final int DolbyVisionProfileDvheDtb = 128;\n"
            "    public static final int DolbyVisionProfileDvheSt = 256;\n"
            "    public static final int DolbyVisionProfileDvavSe = 512;\n"
            "    public static final int DolbyVisionProfileDvav110 = 1024;\n"
            "  }\n}\n",
            encoding="utf-8",
        )
        (work / "android/hardware/DataSpace.java").write_text(
            "package android.hardware;\npublic class DataSpace {\n"
            "  public static final int TRANSFER_UNSPECIFIED = 0;\n"
            "  public static final int TRANSFER_ST2084 = 7 << 22;\n"
            "  public static final int TRANSFER_HLG = 8 << 22;\n"
            "  public static int getTransfer(int ds) { return ds & (31 << 22); }\n}\n",
            encoding="utf-8",
        )
        (work / "android/graphics/SurfaceTexture.java").write_text(
            "package android.graphics;\npublic class SurfaceTexture { public int ds; public int getDataSpace() { return ds; } }\n",
            encoding="utf-8",
        )
        (work / "android/view/Surface.java").write_text("package android.view;\npublic class Surface {}\n", encoding="utf-8")
        (work / "android/util/Log.java").write_text(
            "package android.util;\npublic class Log { public static int i(String t, String m) { return 0; } "
            "public static int w(String t, String m, Throwable e) { return 0; } }\n",
            encoding="utf-8",
        )
        (work / "com/abplayer/xr/HdrDv5JavaHarness.java").write_text(
            "package com.abplayer.xr;\n"
            "import android.graphics.SurfaceTexture;\n"
            "import android.media.MediaCodecInfo;\n"
            "import android.media.MediaFormat;\n"
            "import android.util.Log;\n"
            "import android.view.Surface;\n"
            "import java.util.ArrayDeque;\n"
            "public class HdrDv5JavaHarness {\n"
            + input_body + "\n"
            + dc_method + "\n"
            + """
    static final class SwitchProtocolHarness {
        static final int HDR_OUT_SDR = 0, HDR_OUT_PQ = 1, HDR_OUT_HLG = 2;
        static final Object EGL_NO_SURFACE = new Object();
        interface Events {
            void colorInfoChanged(Input i, int code, int cs, int ds, int dvMode, int srcX, int codX);
            void candidateColorInfoChanged(Input i, int code, int cs, int ds, int dvMode, int srcX, int codX);
            void presented(Input i, boolean pano, long ms, boolean switched);
            void failed(Input i, String reason);
        }
        static final class MockGl {
            final ArrayDeque<Runnable> q = new ArrayDeque<>();
            final ArrayDeque<Long> delays = new ArrayDeque<>();
            void postDelayed(Runnable r, long ms) { q.addLast(r); delays.addLast(ms); }
        }
        static final class VfiFrameRing {
            static final int SLOT_FREE = 0;
            static final int SLOT_READY = 1;
            static final class Slot {
                int state = SLOT_READY;
                long mediaMs;
                long ptsUs = -1L;
                long seq = 1L;
                int oesTex = 77;
                float[] matrix = new float[16];
                int hdrTransfer = 0;
                Slot(long ms) { this.mediaMs = ms; this.ptsUs = ms * 1000L; }
                Slot(long ms, long ptsUs) { this.mediaMs = ms; this.ptsUs = ptsUs; }
            }
            int flushes, gpuSampledCalls;
            Slot latest;
            void flushFrames() { flushes++; }
            void markSlotSampledByGpu(Slot s) { gpuSampledCalls++; }
            Slot latestReadySlot() { return latest != null && latest.state == SLOT_READY ? latest : null; }
        }
        static final class MockRvm {
            static final int MASK_RING_SLOTS = 8;
            static final int STATE_ACTIVE = 4;
            static final int STATE_DEGRADED = 5;
            static final long MAX_MASK_SKEW_US = 120_000L;
            static final long GRACE_HOLD_MASK_SKEW_US = 320_000L;
            static final long INITIAL_EPOCH_MASK_HOLD_NS = 110_000_000L;
            static final long INFER_STALL_TIMEOUT_NS = 1_200_000_000L;
            static final long PBO_TIMEOUT_NS = 500_000_000L;
            static final class MaskEntry {
                boolean valid;
                int tex;
                long seq = -1L;
                long ptsUs = -1L;
                int outputGen = -1;
                int resetEpoch = -1;
            }
            final MaskEntry[] maskRing = new MaskEntry[MASK_RING_SLOTS];
            { for (int i = 0; i < MASK_RING_SLOTS; i++) maskRing[i] = new MaskEntry(); }
            boolean active, enabled, exiting, hasValidMask, hasMaskInCurrentEpoch, pboPending, needsTemporalReset;
            int state = STATE_ACTIVE;
            float mixWeight = 1.0f;
            int frozenExitMaskTex = 0;
            int rvmResetEpoch = 1, lastConditionedMaskIdx = -1, lastSubmittedOutputGen = -1;
            long pendingInferSinceNs, pboIssuedNs, lastMaskCompletedNs, lastCapturedSeq = -1L;
            long epochResetNs, firstCaptureInEpochNs;
            int discontinuities, disables, reanchorCalls, frameSubmits;
            long lastSubmittedPtsMs = -1L;
            String lastDisableReason = "";
            boolean isEnabled() { return active; }
            boolean isActiveOrExiting() { return active; }
            boolean hasValidMask() { return hasValidMask; }
            void seedMask(int idx, int tex, long ptsUs, int gen) {
                MaskEntry e = maskRing[idx];
                e.valid = true; e.tex = tex; e.seq = idx + 1L; e.ptsUs = ptsUs; e.outputGen = gen; e.resetEpoch = rvmResetEpoch;
                hasValidMask = true;
                hasMaskInCurrentEpoch = true;
                lastConditionedMaskIdx = idx;
            }
            int selectPausedMask(long displayPtsUs, int expectedOutputGen) {
                if (!hasValidMask) return 0;
                for (int i = 0; i < MASK_RING_SLOTS; i++) {
                    MaskEntry e = maskRing[i];
                    if (e.valid && e.tex != 0 && e.outputGen == expectedOutputGen && e.resetEpoch == rvmResetEpoch
                        && Math.abs(e.ptsUs - displayPtsUs) <= MAX_MASK_SKEW_US) return e.tex;
                }
                if (lastConditionedMaskIdx >= 0) {
                    MaskEntry last = maskRing[lastConditionedMaskIdx];
                    if (last.valid && last.tex != 0 && last.outputGen == expectedOutputGen && last.resetEpoch == rvmResetEpoch) {
                        return last.tex;
                    }
                }
                return 0;
            }
            boolean disable(boolean imm, String reason) { active = false; disables++; lastDisableReason = reason; return true; }
            void onDiscontinuity(int gen, String key, int proj, int lay, int w, int h) {
                discontinuities++;
                rvmResetEpoch++;
                lastSubmittedOutputGen = gen;
                lastCapturedSeq = -1L;
                needsTemporalReset = true;
                pboPending = false;
                pendingInferSinceNs = 0L;
                for (int i = 0; i < MASK_RING_SLOTS; i++) maskRing[i].valid = false;
                lastConditionedMaskIdx = -1;
            }
            void onFrameArrived(int oes, float[] mat, int hdr, int w, int h, int lay, int proj, long seq, long ptsMs, int gen, String key) {
                frameSubmits++;
                lastCapturedSeq = seq;
                lastSubmittedOutputGen = gen;
                needsTemporalReset = false;
                lastSubmittedPtsMs = ptsMs;
            }
            boolean wouldTripStall(long nowNs) {
                if (pendingInferSinceNs <= 0L) return false;
                long refNs = Math.max(pendingInferSinceNs, lastMaskCompletedNs);
                return (nowNs - refNs) > INFER_STALL_TIMEOUT_NS;
            }
            boolean wouldTripPboTimeout(long nowNs) {
                return pboPending && (nowNs - pboIssuedNs) >= PBO_TIMEOUT_NS;
            }
"""
            + "            " + rvm_reanchor_fn.replace("    void reanchorStallTimers() {", "void reanchorStallTimers() { reanchorCalls++;") + "\n"
            + "            " + rvm_latest_fn + "\n"
            + "            " + rvm_matched_fn + "\n"
            + "            " + rvm_hold_and_resolve + "\n"
            + """
        }
        int program = 1;
        Object idle = new Object();
        boolean throwOnCurrent;
        void current(Object surf) { if (throwOnCurrent) { throwOnCurrent = false; throw new IllegalStateException("simulated EGL_BAD_CONTEXT"); } }
        int pumpScheduleCalls;
        void scheduleRvmPumpIfNeeded() { pumpScheduleCalls++; }
        void resetRvmPresentTracking() {}
        void disableActive3DForDv5(Input owner) {
            if (rvmPipeline != null && rvmPipeline.isActiveOrExiting()) {
                rvmPipeline.disable(true, "dv5_unsupported");
                rvmOwner = null;
            }
        }
        int colorEvents, candidateEvents, lastCandidateCode = -1, presentedEvents, presentCalls, monoDisableCalls, failedEvents, syncRouteCalls;
        String lastFailReason = "";
        Events events = new Events() {
            public void colorInfoChanged(Input i, int code, int cs, int ds, int dvMode, int srcX, int codX) { colorEvents++; }
            public void candidateColorInfoChanged(Input i, int code, int cs, int ds, int dvMode, int srcX, int codX) { candidateEvents++; lastCandidateCode = code; }
            public void presented(Input i, boolean pano, long ms, boolean switched) { if (switched) presentedEvents++; }
            public void failed(Input i, String reason) { failedEvents++; lastFailReason = reason; }
        };
        MockGl gl = new MockGl();
        VfiFrameRing vfiRing = new VfiFrameRing();
        MockRvm rvmPipeline = new MockRvm();
        Input active, candidate, pendingPicoSwitch, pendingPicoSwitchPrevious, rvmOwner;
        int pendingPicoSwitchPrevGen = -1;
        int projection;
        boolean rvmRingRouting;
        boolean isRvmRingRoutingActive() { return rvmRingRouting; }
        int retryDrawCount, publishAtAttempt, publishedCount;
        void drawActive() { drawActive(true); }
        void drawActive(boolean updateLighting) {
            retryDrawCount++;
            if (publishAtAttempt > 0 && retryDrawCount == publishAtAttempt) {
                // Queue async onPublished ahead of the next delayed timer tick (simulates FenceThread posting back to GL)
                final Input target = active;
                gl.q.addFirst(() -> {
                    publishedCount++;
                    boolean commit = acknowledgePicoSwitch(target);
                    if (commit) events.presented(target, false, target.frameMs, true);
                });
                gl.delays.addFirst(0L);
            }
        }
        long foldingStart, requestedTransitionNs, transitionStart, transitionNs, activeVfiDisplayMediaMs, lastVfiLightSeq;
        boolean forceCommitPending, unfolding, picoMode = true, picoDv5StaticRestoreAllowed, panoMode, flatEnabled = true;
        boolean picoSceneVideo, picoMeshOutput, unityRgbEnabled, syncActive, vfiHasPresentedFrame;
        int picoPanoramaVersion, outputGeneration, flatHdrOutputTransfer, panoHdrOutputTransfer;
        int activeVfiSynthesizedTex, activeVfiSynthesizedTransfer = -1, lastVfiSlotHdrTransfer = -1, lastMono3dVfiHdrTransfer = -1;
        VfiFrameRing.Slot activeVfiKeyframeSlot;
        Object flat = new Object(), pano = EGL_NO_SURFACE;
        int[] picoLayer = new int[] { 7, 0 };
        int requestedFlatId = 7;
        int nextRequestedFlatId = -1;
        int requestedReads = 0;
        int requestedPicoSurface(boolean spherical) {
            if (spherical) return picoLayer[1];
            int val = (requestedReads++ == 0 || nextRequestedFlatId < 0) ? requestedFlatId : nextRequestedFlatId;
            return val;
        }
        void disableMono2Stereo(boolean a, boolean b) { monoDisableCalls++; }
        void flushSyncQueues(boolean a) {}
        void syncVfiSurfaceRoute() { syncRouteCalls++; }
        void tickDepth() {}
        boolean failNextPresent, throwOnNextPresent, simulateAsyncAhb;
        boolean present(Input input, boolean switched, boolean updateLighting, int expectedRequestedLayer) {
            presentCalls++;
            if (throwOnNextPresent) { throwOnNextPresent = false; throw new IllegalStateException("simulated lighting swap failure"); }
            if (failNextPresent) { failNextPresent = false; return false; }
            if (flat == EGL_NO_SURFACE) return false;
            int req = expectedRequestedLayer >= 0 ? expectedRequestedLayer : requestedPicoSurface(false);
            if (picoMode && picoLayer[0] != req) return false;
            if (flatHdrOutputTransfer > 0 && !surfaceMatchesHdrOutput(flatHdrOutputTransfer, input)) return false;
            if (simulateAsyncAhb && switched) {
                pendingPicoSwitch = input;
                retryPicoSwitch(input, 20);
                return true;
            }
            events.presented(input, false, input.frameMs, switched);
            return true;
        }
"""
            + match_hdr_fn + "\n"
            + notify_color_fns + "\n"
            + retry_switch_fns + "\n"
            + switch_fn.replace("EGLSurface ", "Object ") + "\n"
            + """
    }

    static void check(boolean cond, String msg) {
        if (!cond) throw new AssertionError("FAIL: " + msg);
    }

    public static void main(String[] args) {
        final int DS_BT2020_PQ = (1 << 27) | (7 << 22) | (6 << 16);
        final int DS_BT2020_HLG = (1 << 27) | (8 << 22) | (6 << 16);
        final int DS_BT2020_LIN = (1 << 27) | (1 << 22) | (6 << 16);
        final int DS_BT709_PQ = (1 << 27) | (7 << 22) | (1 << 16);
        final int DS_BT601_PQ = (1 << 27) | (7 << 22) | (2 << 16);
        final int DS_BT709_SRGB = (1 << 27) | (2 << 22) | (1 << 16);
        final int DS_BT2020_CL_PQ = (1 << 27) | (7 << 22) | (7 << 16);
        final int DS_BT2020_NO_XFER = (1 << 27) | (6 << 16);

        // 1. Confirmed non-DV decoder + explicit Profile 5 + explicit BT.2020 / BT.709 DataSpace
        check(Input.detectDv5InputMode("video/dolby-vision", "dvhe.05.06", -1, DS_BT2020_PQ, -1, -1, "c2.qti.hevc.decoder") == 1, "P5 BT2020");
        check(Input.detectDv5InputMode("video/dolby-vision", "dvh1.05.07", MediaFormat.COLOR_STANDARD_BT2020, DS_BT709_PQ, MediaFormat.COLOR_STANDARD_BT2020, -1, "c2.qti.hevc.decoder") == 2, "latched BT709 wins");
        check(Input.detectDv5InputMode("video/dolby-vision", "dvhe.05", -1, DS_BT2020_PQ, -1, -1, "c2.qti.hevc.decoder") == 1, "exact 7-char dvhe.05");

        // 2. Reject pending/empty/hardware DV decoders, unknown/malformed codecs, HLG/Linear/SDR, BT.601, BT.2020_CL, unknown color standard/transfer
        check(Input.detectDv5InputMode("video/dolby-vision", "dvhe.05.06", -1, DS_BT2020_PQ, -1, -1, "pending") == -1, "pending decoder rejected");
        check(Input.detectDv5InputMode("video/dolby-vision", "dvhe.05.06", -1, DS_BT2020_PQ, -1, -1, "") == -1, "empty decoder rejected");
        check(Input.detectDv5InputMode("video/dolby-vision", "dvhe.05.06", -1, DS_BT2020_PQ, -1, -1, "c2.qti.dv.decoder") == -1, "QTI DV decoder excluded");
        check(Input.detectDv5InputMode("video/dolby-vision", "dvhe.05.06", -1, DS_BT2020_PQ, -1, -1, "OMX.dolby.vision") == -1, "Dolby decoder excluded");
        check(Input.detectDv5InputMode("video/dolby-vision", "", -1, DS_BT2020_PQ, -1, -1, "c2.qti.hevc.decoder") == -1, "empty codecs rejected");
        check(Input.detectDv5InputMode("video/dolby-vision", "dvhe.050.06", -1, DS_BT2020_PQ, -1, -1, "c2.qti.hevc.decoder") == -1, "malformed .050 boundary rejected");
        check(Input.detectDv5InputMode("video/dolby-vision", "dvhe.05.06", -1, DS_BT2020_CL_PQ, MediaFormat.COLOR_STANDARD_BT2020, -1, "c2.qti.hevc.decoder") == -1, "BT2020_CL never falls through to codecStd");
        check(Input.detectDv5InputMode("video/dolby-vision", "", 14, DS_BT2020_CL_PQ, -1, -1, "c2.qti.hevc.decoder") == -1, "cs=14 / BT2020_CL rejected");
        check(Input.detectDv5InputMode("video/dolby-vision", "dvhe.08.06", -1, DS_BT2020_PQ, -1, -1, "c2.qti.hevc.decoder") == -1, "P8 rejected");
        check(Input.detectDv5InputMode("video/dolby-vision", "dvhe.07.06", -1, DS_BT2020_PQ, -1, -1, "c2.qti.hevc.decoder") == -1, "P7 rejected");
        check(Input.detectDv5InputMode("video/dolby-vision", "dvhe.05.06", -1, DS_BT2020_HLG, -1, -1, "c2.qti.hevc.decoder") == -1, "HLG rejected");
        check(Input.detectDv5InputMode("video/dolby-vision", "dvhe.05.06", -1, DS_BT2020_LIN, -1, -1, "c2.qti.hevc.decoder") == -1, "Linear rejected");
        check(Input.detectDv5InputMode("video/dolby-vision", "dvhe.05.06", -1, DS_BT601_PQ, MediaFormat.COLOR_STANDARD_BT2020, -1, "c2.qti.hevc.decoder") == -1, "BT.601 rejected");
        check(Input.detectDv5InputMode("video/dolby-vision", "dvhe.05.06", -1, 0, -1, -1, "c2.qti.hevc.decoder") == -1, "unknown output domain rejected");
        check(Input.detectDv5InputMode("video/dolby-vision", "dvhe.05.06", -1, DS_BT2020_NO_XFER, MediaFormat.COLOR_STANDARD_BT2020, -1, "c2.qti.hevc.decoder", -1) == -1, "unconfirmed transfer rejected");
        check(Input.detectDv5InputMode("video/dolby-vision", "dvhe.05.06", -1, DS_BT2020_NO_XFER, MediaFormat.COLOR_STANDARD_BT2020, -1, "c2.qti.hevc.decoder", MediaFormat.COLOR_TRANSFER_HLG) == -1, "source HLG rejected");
        check(Input.detectDv5InputMode("video/dolby-vision", "dvhe.05.06", -1, DS_BT709_SRGB, -1, -1, "c2.qti.hevc.decoder") == -1, "DS SDR rejected");
        check(Input.detectDv5InputMode("video/dolby-vision", "dvhe.05.06", -1, DS_BT2020_PQ, -1, MediaFormat.COLOR_TRANSFER_SDR_VIDEO, "c2.qti.hevc.decoder") == -1, "codecXfer SDR rejected");

        // 3. Per-frame FrameMeta queue isolation + default-off static restore + dv5Allowed gating + source HLG preservation
        Input in = new Input("t", "c", "s", 0, 0);
        in.dv5Allowed = true;
        in.dv5StaticRestoreEnabled = false; // default safe
        in.metadata(100_000_000L, 100_000L, MediaFormat.COLOR_TRANSFER_ST2084, MediaFormat.COLOR_TRANSFER_ST2084,
            "video/dolby-vision", "dvhe.05.06", -1, MediaFormat.COLOR_STANDARD_BT2020, "c2.qti.hevc.decoder");
        long[] m0 = in.takeTimePrecise(100_000_000L, DS_BT2020_PQ);
        check(m0 != null && !in.dvProfile5 && in.hdrTransfer == 1, "default-off static restore keeps dvProfile5=false");

        in.dv5StaticRestoreEnabled = true;
        in.metadata(120_000_000L, 120_000L, MediaFormat.COLOR_TRANSFER_ST2084, MediaFormat.COLOR_TRANSFER_ST2084,
            "video/hevc", "hvc1.2.4.L153", MediaFormat.COLOR_STANDARD_BT2020, MediaFormat.COLOR_STANDARD_BT2020, "c2.qti.hevc.decoder");
        in.metadata(160_000_000L, 160_000L, MediaFormat.COLOR_TRANSFER_ST2084, MediaFormat.COLOR_TRANSFER_ST2084,
            "video/dolby-vision", "dvhe.05.06", -1, MediaFormat.COLOR_STANDARD_BT2020, "c2.qti.hevc.decoder");
        long[] m1 = in.takeTimePrecise(120_000_000L, DS_BT2020_PQ);
        check(m1 != null && !in.dvProfile5 && in.hdrTransfer == 1 && "hvc1.2.4.L153".equals(in.codecs), "frame 1 stays HDR10");
        long[] m2 = in.takeTimePrecise(160_000_000L, DS_BT2020_PQ);
        check(m2 != null && in.dvProfile5 && in.dv5InputMode == 1 && in.effectiveColorTransferCode() == 3, "frame 2 activates opt-in DV5");

        // HLG buffer or source HLG (with BT.2020-only DataSpace) must keep HLG (2) and NEVER overwrite to PQ (1)
        in.metadata(200_000_000L, 200_000L, MediaFormat.COLOR_TRANSFER_HLG, MediaFormat.COLOR_TRANSFER_HLG,
            "video/dolby-vision", "dvhe.05.06", -1, MediaFormat.COLOR_STANDARD_BT2020, "c2.qti.hevc.decoder");
        long[] mHlg = in.takeTimePrecise(200_000_000L, DS_BT2020_HLG);
        check(mHlg != null && !in.dvProfile5 && in.hdrTransfer == 2, "HLG buffer preserved");
        in.metadata(210_000_000L, 210_000L, MediaFormat.COLOR_TRANSFER_HLG, -1,
            "video/dolby-vision", "dvhe.05.06", -1, MediaFormat.COLOR_STANDARD_BT2020, "c2.qti.hevc.decoder");
        long[] mHlgSrc = in.takeTimePrecise(210_000_000L, DS_BT2020_NO_XFER);
        check(mHlgSrc != null && !in.dvProfile5 && in.hdrTransfer == 2, "source HLG preserved with BT2020-only DS");

        // 4. Separate currentDecoderName vs frameDecoderName: popping old HEVC frame must NOT contaminate new DV decoder frames,
        // and empty/pending frames must NOT inherit a previous HEVC decoder.
        Input decIso = new Input("t2", "c", "s", 0, 0);
        decIso.dv5Allowed = true;
        decIso.dv5StaticRestoreEnabled = true;
        decIso.currentDecoderName = "c2.qti.hevc.decoder";
        decIso.metadata(300_000_000L, 300_000L, MediaFormat.COLOR_TRANSFER_ST2084, -1,
            "video/dolby-vision", "dvhe.05.06", -1, MediaFormat.COLOR_STANDARD_BT2020, decIso.currentDecoderName);
        decIso.currentDecoderName = "c2.qti.dv.decoder";
        decIso.metadata(340_000_000L, 340_000L, MediaFormat.COLOR_TRANSFER_ST2084, -1,
            "video/dolby-vision", "dvhe.05.06", -1, MediaFormat.COLOR_STANDARD_BT2020, decIso.currentDecoderName);
        // Pop old HEVC frame A BEFORE enqueueing frame C -> currentDecoderName must remain c2.qti.dv.decoder!
        check(decIso.takeTimePrecise(300_000_000L, DS_BT2020_PQ) != null && decIso.dvProfile5
            && "c2.qti.hevc.decoder".equals(decIso.frameDecoderName)
            && "c2.qti.dv.decoder".equals(decIso.currentDecoderName), "popping HEVC frame preserves currentDecoderName");
        decIso.metadata(380_000_000L, 380_000L, MediaFormat.COLOR_TRANSFER_ST2084, -1,
            "video/dolby-vision", "dvhe.05.06", -1, MediaFormat.COLOR_STANDARD_BT2020, decIso.currentDecoderName);
        check(decIso.takeTimePrecise(340_000_000L, DS_BT2020_PQ) != null && !decIso.dvProfile5
            && "c2.qti.dv.decoder".equals(decIso.frameDecoderName), "DV frame B rejected");
        check(decIso.takeTimePrecise(380_000_000L, DS_BT2020_PQ) != null && !decIso.dvProfile5
            && "c2.qti.dv.decoder".equals(decIso.frameDecoderName), "DV frame C uncontaminated");
        // Now pop HEVC frame then pending & empty frames -> must NOT inherit HEVC identity
        decIso.metadata(420_000_000L, 420_000L, MediaFormat.COLOR_TRANSFER_ST2084, -1,
            "video/dolby-vision", "dvhe.05.06", -1, MediaFormat.COLOR_STANDARD_BT2020, "c2.qti.hevc.decoder");
        decIso.metadata(460_000_000L, 460_000L, MediaFormat.COLOR_TRANSFER_ST2084, -1,
            "video/dolby-vision", "dvhe.05.06", -1, MediaFormat.COLOR_STANDARD_BT2020, "pending");
        decIso.metadata(500_000_000L, 500_000L, MediaFormat.COLOR_TRANSFER_ST2084, -1,
            "video/dolby-vision", "dvhe.05.06", -1, MediaFormat.COLOR_STANDARD_BT2020, "");
        check(decIso.takeTimePrecise(420_000_000L, DS_BT2020_PQ) != null && decIso.dvProfile5, "HEVC frame D activates");
        check(decIso.takeTimePrecise(460_000_000L, DS_BT2020_PQ) != null && !decIso.dvProfile5
            && "pending".equals(decIso.frameDecoderName), "pending frame never inherits HEVC");
        check(decIso.takeTimePrecise(500_000_000L, DS_BT2020_PQ) != null && !decIso.dvProfile5
            && "".equals(decIso.frameDecoderName), "empty frame never inherits HEVC");

        // 5. Exact 6-field color change detection: previously colliding BT.2020 PQ vs BT.2020 SMPTE170M (0x10c66066)
        Input col = new Input("t3", "c", "s", 0, 0);
        col.colorSpace = 6; col.sourceTransfer = 6; col.codecTransfer = 6;
        col.dataSpace = (2 << 27) | (7 << 22) | (6 << 16);
        col.hdrTransfer = 1;
        check(col.consumeColorInfoChanged(), "initial PQ color reported");
        check(!col.consumeColorInfoChanged(), "duplicate PQ color suppressed");
        col.dataSpace = (2 << 27) | (3 << 22) | (6 << 16);
        col.hdrTransfer = 0;
        check(col.consumeColorInfoChanged(), "BT.2020 PQ -> SMPTE170M SDR transition MUST NOT collide");
        check(!col.consumeColorInfoChanged(), "duplicate SDR color suppressed");

        // Non-B3110 / Quest (dv5Allowed=false) never activates dvProfile5
        in.dv5Allowed = false;
        in.metadata(240_000_000L, 240_000L, MediaFormat.COLOR_TRANSFER_ST2084, MediaFormat.COLOR_TRANSFER_ST2084,
            "video/dolby-vision", "dvhe.05.06", -1, MediaFormat.COLOR_STANDARD_BT2020, "c2.qti.hevc.decoder");
        long[] m3 = in.takeTimePrecise(240_000_000L, DS_BT2020_PQ);
        check(m3 != null && !in.dvProfile5 && in.hdrTransfer == 1, "dv5Allowed=false blocks DV5");

        // 6. DecodeCapabilities DV profile parsing
        check(parseDolbyVisionProfileMask("dvhe.05.06") == MediaCodecInfo.CodecProfileLevel.DolbyVisionProfileDvheStn, "DV P5");
        check(parseDolbyVisionProfileMask("dvhe.07.06") == MediaCodecInfo.CodecProfileLevel.DolbyVisionProfileDvheDtb, "DV P7");
        check(parseDolbyVisionProfileMask("dvhe.08.06") == MediaCodecInfo.CodecProfileLevel.DolbyVisionProfileDvheSt, "DV P8");
        check(parseDolbyVisionProfileMask("dav1.10.06") == MediaCodecInfo.CodecProfileLevel.DolbyVisionProfileDvav110, "DV P10");
        check(parseDolbyVisionProfileMask("") == 0, "empty -> 0");
        check(parseDolbyVisionProfileMask("dvhe.050.06") == -1, "malformed profile boundary -> -1");
        check(parseDolbyVisionProfileMask("avc1.640028") == -1, "non-DV codec -> -1");
        check(parseDolbyVisionProfileMask("dvhe.99.01") == -1, "unknown profile -> -1");

        // 7. Production switchIfAligned() track-switch commit protocol on PQ -> SDR / PQ -> HLG (P0-R3-01)
        SwitchProtocolHarness sw = new SwitchProtocolHarness();
        Input pq = new Input("tPq", "c", "s", 0, 0);
        pq.live = true; pq.ready = true; pq.frameMs = 1000L;
        pq.sourceTransfer = MediaFormat.COLOR_TRANSFER_ST2084; pq.hdrTransfer = 1;
        Input sdr = new Input("tSdr", "c", "s", 0, 0);
        sdr.live = true; sdr.ready = true; sdr.frameMs = 1005L;
        sdr.sourceTransfer = MediaFormat.COLOR_TRANSFER_SDR_VIDEO; sdr.hdrTransfer = 0;
        sw.active = pq; sw.candidate = sdr; sw.flatHdrOutputTransfer = SwitchProtocolHarness.HDR_OUT_PQ;
        // On PQ Quad, PQ->SDR MUST NOT commit or present; must pre-negotiate candidate color & keep active=pq!
        check(!sw.switchIfAligned(), "PQ->SDR on PQ Quad must not commit prematurely");
        check(sw.active == pq && sw.candidate == sdr, "active stays PQ while waiting for SDR surface");
        check(sw.candidateEvents == 1 && sw.lastCandidateCode == 0, "candidateColorInfoChanged emitted once for SDR");
        check(sw.presentedEvents == 0 && sw.presentCalls == 0 && sw.monoDisableCalls == 0 && sw.vfiRing.flushes == 0,
            "zero fake OnTrackSwitchCommitted / zero premature flush on mismatch");
        // Simulate target layer creation failure (EGL_NO_SURFACE) -> MUST NOT commit AND MUST NOT destroy active 3D/VFI!
        sw.flat = SwitchProtocolHarness.EGL_NO_SURFACE;
        sw.flatHdrOutputTransfer = SwitchProtocolHarness.HDR_OUT_SDR;
        check(!sw.switchIfAligned(), "failed target surface creation must not commit");
        check(sw.active == pq && sw.candidate == sdr && sw.presentedEvents == 0
            && sw.outputGeneration == 0 && sw.monoDisableCalls == 0 && sw.vfiRing.flushes == 0,
            "EGL_NO_SURFACE must neither commit nor flush active 3D/VFI");
        // Simulate requested layer ID already advanced (bound id=7, requested id=8) -> MUST NOT flush active 3D/VFI!
        sw.flat = new Object();
        sw.requestedFlatId = 8;
        check(!sw.switchIfAligned(), "mismatched requested layer ID must not commit");
        check(sw.active == pq && sw.candidate == sdr && sw.presentedEvents == 0
            && sw.outputGeneration == 0 && sw.monoDisableCalls == 0 && sw.vfiRing.flushes == 0,
            "stale bound layer ID must neither commit nor flush active 3D/VFI");
        // Now simulate requested ID advancing BETWEEN check and present (read1=7, read2=8) -> locked snapshot eliminates TOCTOU!
        sw.requestedFlatId = 7; sw.nextRequestedFlatId = 8; sw.requestedReads = 0;
        sw.flatHdrOutputTransfer = SwitchProtocolHarness.HDR_OUT_SDR;
        check(sw.switchIfAligned(), "locked layer ID snapshot eliminates TOCTOU between switchIfAligned and present");
        check(sw.requestedReads == 1 && sw.active == sdr && sw.candidate == null && sw.presentedEvents == 1 && sw.colorEvents == 1,
            "requestedPicoSurface read exactly once and real swap committed");
        sw.nextRequestedFlatId = -1;

        // 8. VFI sampled transfer match guard (P1-R4-03 / P1-R5-03): SDR slot rejected on PQ; PQ slot kept directHdr even when latest input is SDR/HLG
        check(!SwitchProtocolHarness.surfaceMatchesHdrTransfer(SwitchProtocolHarness.HDR_OUT_PQ, 0, false), "SDR VFI slot rejected on PQ target");
        check(!SwitchProtocolHarness.surfaceMatchesHdrTransfer(SwitchProtocolHarness.HDR_OUT_HLG, 1, false), "PQ VFI slot rejected on HLG target");
        check(SwitchProtocolHarness.surfaceMatchesHdrTransfer(SwitchProtocolHarness.HDR_OUT_PQ, 1, false), "PQ VFI slot accepted on PQ target");

        // 9. VFI ImageReader DataSpace==0 AND subsequent reclassifyCurrentTransfer() must NOT inherit stale SurfaceTexture PQ DataSpace (P1-R4-04 / P1-R5-04)
        Input vfiDs = new Input("tVfi", "c", "s", 0, 0);
        SurfaceTexture staleSt = new SurfaceTexture();
        staleSt.ds = DS_BT2020_PQ;
        try {
            java.lang.reflect.Field f = Input.class.getDeclaredField("decoder");
            f.setAccessible(true);
            f.set(vfiDs, staleSt);
        } catch (Exception e) { throw new RuntimeException(e); }
        vfiDs.metadata(600_000_000L, 600_000L, MediaFormat.COLOR_TRANSFER_HLG, -1,
            "video/hevc", "hvc1.2.4", -1, MediaFormat.COLOR_STANDARD_BT2020, "c2.qti.hevc.decoder");
        long[] mVfi = vfiDs.takeTimePrecise(600_000_000L, 0);
        check(mVfi != null && vfiDs.dataSpace == 0 && vfiDs.hdrTransfer == 2,
            "ImageReader DataSpace=0 preserves frame HLG instead of inheriting stale SurfaceTexture PQ");
        vfiDs.dv5Allowed = true;
        vfiDs.dv5StaticRestoreEnabled = true;
        vfiDs.reclassifyCurrentTransfer();
        check(vfiDs.dataSpace == 0 && vfiDs.hdrTransfer == 2 && !vfiDs.dvProfile5,
            "toggling DV5 switch while paused on VFI ImageReader must NOT re-read stale SurfaceTexture PQ");

        // 10. NPU atomic input-side takeTimeAndCheckDv5 isolates exact FrameMeta + imageDataSpace before submit (P1-R4-05)
        Input npuIn = new Input("tNpu", "c", "s", 0, 0);
        npuIn.dv5Allowed = true; npuIn.dv5StaticRestoreEnabled = true;
        npuIn.metadata(700_000_000L, 700_000L, MediaFormat.COLOR_TRANSFER_ST2084, -1,
            "video/dolby-vision", "dvhe.05.06", -1, MediaFormat.COLOR_STANDARD_BT2020, "c2.qti.hevc.decoder");
        npuIn.metadata(740_000_000L, 740_000L, MediaFormat.COLOR_TRANSFER_ST2084, -1,
            "video/hevc", "hvc1.2.4", -1, MediaFormat.COLOR_STANDARD_BT2020, "c2.qti.hevc.decoder");
        long[] mediaOut = new long[1];
        check(npuIn.takeTimeAndCheckDv5(700_000_000L, DS_BT2020_PQ, mediaOut) == 1 && mediaOut[0] == 700L,
            "NPU atomic input check detects DV5 frame A before NPU submit");
        check(npuIn.takeTimeAndCheckDv5(740_000_000L, DS_BT2020_PQ, mediaOut) == -1 && mediaOut[0] == 740L,
            "NPU atomic input check passes HDR10 frame B");

        // 11. Production retryPicoSwitch + acknowledgePicoSwitch async publish / grace window / zero-publish rollback (P0-R7-01)
        for (int publishAt : new int[] { 16, 20, 0 }) {
            SwitchProtocolHarness r = new SwitchProtocolHarness();
            Input oldA = new Input("trackA", "c", "s", 0, 0); oldA.live = true; oldA.frameMs = 100L;
            Input newB = new Input("trackB", "c", "s", 0, 0); newB.live = true; newB.frameMs = 105L;
            r.active = newB;
            r.pendingPicoSwitch = newB;
            r.pendingPicoSwitchPrevious = oldA;
            r.publishAtAttempt = publishAt;
            r.retryPicoSwitch(newB, 20);
            while (!r.gl.q.isEmpty()) { r.gl.delays.removeFirst(); r.gl.q.removeFirst().run(); }
            if (publishAt == 16 || publishAt == 20) {
                check(r.presentedEvents == 1 && r.publishedCount == 1 && r.failedEvents == 0
                    && r.active == newB && r.pendingPicoSwitch == null && r.pendingPicoSwitchPrevious == null,
                    "async AHB publish at attempt " + publishAt + " commits cleanly after actual publish");
            } else {
                check(r.presentedEvents == 0 && r.publishedCount == 0 && r.failedEvents == 1
                    && "PICO_SWITCH_PUBLISH_TIMEOUT".equals(r.lastFailReason)
                    && r.active == oldA && r.pendingPicoSwitch == null && r.pendingPicoSwitchPrevious == null,
                    "0 AHB publishes must NEVER fake commit; rolls GL back to oldA and fails newB");
                // Late post-rollback onPublished for newB must be ignored (acknowledgePicoSwitch == false)
                check(!r.acknowledgePicoSwitch(newB), "late onPublished after rollback must not acknowledge");
            }
        }
        // Early candidate close before first AHB publish ack (P1-R8-01): restores oldA and cancels pending retry without duplicate fail
        {
            SwitchProtocolHarness r = new SwitchProtocolHarness();
            Input oldA = new Input("trackA", "c", "s", 0, 0); oldA.live = true; oldA.frameMs = 100L;
            Input newB = new Input("trackB", "c", "s", 0, 0); newB.live = true; newB.frameMs = 105L;
            r.active = newB;
            r.pendingPicoSwitch = newB;
            r.pendingPicoSwitchPrevious = oldA;
            r.retryPicoSwitch(newB, 20);
            // Simulate close(newB) after attempt 1 (same predicate as VideoOutput.close):
            r.gl.delays.removeFirst(); r.gl.q.removeFirst().run();
            newB.live = false;
            Input restorePrev = (r.pendingPicoSwitch == newB && r.active == newB
                && r.pendingPicoSwitchPrevious != null && r.pendingPicoSwitchPrevious.live)
                ? r.pendingPicoSwitchPrevious : null;
            r.pendingPicoSwitch = null; r.pendingPicoSwitchPrevious = null;
            r.active = null;
            if (restorePrev != null && restorePrev.live && r.active == null) {
                r.active = restorePrev;
                r.active.resetReportedColor();
                r.notifyColorInfoIfChanged(r.active);
                r.syncVfiSurfaceRoute();
                r.drawActive(true);
            }
            while (!r.gl.q.isEmpty()) { r.gl.delays.removeFirst(); r.gl.q.removeFirst().run(); }
            check(r.active == oldA && r.presentedEvents == 0 && r.failedEvents == 0 && r.colorEvents == 1
                && r.retryDrawCount == 2 && !r.acknowledgePicoSwitch(newB),
                "early candidate close before AHB ack restores live oldA cleanly without duplicate fail");
        }

        // PQ -> HLG on PQ Quad: pre-negotiates HLG (code=2), refuses commit until HLG Quad binds, then commits!
        Input hlg = new Input("tHlg", "c", "s", 0, 0);
        hlg.live = true; hlg.ready = true; hlg.frameMs = 2000L;
        hlg.sourceTransfer = MediaFormat.COLOR_TRANSFER_HLG; hlg.hdrTransfer = 2;
        pq.frameMs = 2005L;
        sw.active = pq; sw.candidate = hlg; sw.flat = new Object();
        sw.flatHdrOutputTransfer = SwitchProtocolHarness.HDR_OUT_PQ;
        sw.candidateEvents = 0; sw.presentedEvents = 0; sw.colorEvents = 0;
        check(!sw.switchIfAligned(), "PQ->HLG on PQ Quad must not commit prematurely");
        check(sw.candidateEvents == 1 && sw.lastCandidateCode == 2 && sw.presentedEvents == 0 && sw.active == pq,
            "PQ->HLG pre-negotiates HLG without premature commit");
        sw.flatHdrOutputTransfer = SwitchProtocolHarness.HDR_OUT_HLG;
        check(sw.switchIfAligned(), "PQ->HLG commits once HLG Quad binds");
        check(sw.active == hlg && sw.candidate == null && sw.presentedEvents == 1 && sw.colorEvents == 1, "HLG track committed after real swap");

        // DV5 shader failure persistent block prevents switch commit
        Input blockedDv5 = new Input("tDv5", "c", "s", 0, 0);
        blockedDv5.live = true; blockedDv5.ready = true; blockedDv5.frameMs = 2000L;
        blockedDv5.dv5Allowed = true; blockedDv5.dv5RestoreBlocked = true;
        blockedDv5.sourceTransfer = MediaFormat.COLOR_TRANSFER_ST2084;
        blockedDv5.sampleMimeType = "video/dolby-vision"; blockedDv5.codecs = "dvhe.05.06";
        blockedDv5.codecColorStandard = MediaFormat.COLOR_STANDARD_BT2020;
        blockedDv5.frameDecoderName = "c2.qti.hevc.decoder";
        sw.picoDv5StaticRestoreAllowed = true;
        sw.active = hlg; sw.candidate = blockedDv5; sw.flatHdrOutputTransfer = SwitchProtocolHarness.HDR_OUT_SDR;
        sw.presentedEvents = 0;
        check(!sw.switchIfAligned() && sw.presentedEvents == 0 && sw.active == hlg, "dv5RestoreBlocked candidate never commits");

        // Switching to a valid DV5 candidate:
        // (a) When present() fails immediately (e.g. HardwareFrames.begin() returns false), old track RVM, outputGeneration, ring & held slot MUST survive intact!
        Input liveDv5 = new Input("tDv5Live", "c", "s", 0, 0);
        liveDv5.live = true; liveDv5.ready = true; liveDv5.frameMs = 2000L;
        liveDv5.dv5Allowed = true;
        liveDv5.sourceTransfer = MediaFormat.COLOR_TRANSFER_ST2084;
        liveDv5.sampleMimeType = "video/dolby-vision"; liveDv5.codecs = "dvhe.05.06";
        liveDv5.codecColorStandard = MediaFormat.COLOR_STANDARD_BT2020;
        liveDv5.dataSpace = DS_BT2020_PQ;
        liveDv5.frameDecoderName = "c2.qti.hevc.decoder";
        sw.picoDv5StaticRestoreAllowed = true;
        sw.active = hlg; sw.candidate = liveDv5; sw.flatHdrOutputTransfer = SwitchProtocolHarness.HDR_OUT_SDR;
        sw.rvmPipeline.active = true; sw.rvmPipeline.disables = 0; sw.rvmPipeline.discontinuities = 0;
        sw.rvmOwner = hlg;
        SwitchProtocolHarness.VfiFrameRing.Slot heldRvmSlot = new SwitchProtocolHarness.VfiFrameRing.Slot(1990L);
        sw.rvmRingRouting = true;
        sw.vfiRing.latest = heldRvmSlot;
        sw.outputGeneration = 42;
        sw.activeVfiKeyframeSlot = heldRvmSlot;
        sw.activeVfiDisplayMediaMs = 1990L;
        int flushesBefore = sw.vfiRing.flushes;
        sw.failNextPresent = true;
        check(!sw.switchIfAligned(), "rejected present() must not commit");
        check(sw.active == hlg && sw.outputGeneration == 42 && sw.rvmPipeline.active && sw.rvmPipeline.disables == 0
            && sw.rvmOwner == hlg && sw.vfiRing.flushes == flushesBefore
            && sw.activeVfiKeyframeSlot == heldRvmSlot && sw.activeVfiDisplayMediaMs == 1990L,
            "failed present() on DV5 candidate must preserve old track RVM, outputGeneration, ring, held slot and PTS");

        // (a2) Exception exit inside present() must ALSO restore outputGeneration via finally!
        sw.throwOnNextPresent = true;
        boolean caughtEx = false;
        try { sw.switchIfAligned(); } catch (IllegalStateException ex) { caughtEx = true; }
        check(caughtEx && sw.active == hlg && sw.outputGeneration == 42 && sw.rvmPipeline.active && sw.rvmPipeline.disables == 0,
            "exception inside present() must restore outputGeneration and preserve old track RVM");

        // (b) When async AHB publish times out AND old held slot was recycled (SLOT_FREE):
        //     - reanchorStallTimers() prevents false infer_stalled & pbo timeout after 2300ms > 1200ms AHB wait (P1-2)
        //     - rollback re-selects latest READY slot & PTS; if within 120ms of valid mask, keeps smooth mask without discontinuity!
        sw.simulateAsyncAhb = true;
        sw.gl.q.clear(); sw.gl.delays.clear();
        sw.retryDrawCount = 0; sw.publishAtAttempt = 0; sw.publishedCount = 0; sw.failedEvents = 0; sw.lastFailReason = "";
        long stalePastNs = System.nanoTime() - 2_300_000_000L; // simulates 2300ms AHB wait (>1200ms stall & >500ms PBO timeout)
        sw.rvmPipeline.pendingInferSinceNs = stalePastNs;
        sw.rvmPipeline.pboPending = true;
        sw.rvmPipeline.pboIssuedNs = stalePastNs;
        sw.rvmPipeline.lastMaskCompletedNs = stalePastNs;
        sw.rvmPipeline.seedMask(0, 901, 1_990_000L, 42);
        sw.rvmPipeline.reanchorCalls = 0; sw.rvmPipeline.frameSubmits = 0; sw.rvmPipeline.discontinuities = 0;
        check(sw.rvmPipeline.wouldTripStall(System.nanoTime()) && sw.rvmPipeline.wouldTripPboTimeout(System.nanoTime()),
            "precondition: 2300ms elapsed would trip both infer_stalled and PBO timeout without re-anchoring");
        check(sw.switchIfAligned(), "async AHB DV5 switch queues pending publish");
        check(sw.pendingPicoSwitch == liveDv5 && sw.rvmPipeline.active && sw.rvmPipeline.disables == 0
            && sw.vfiRing.flushes == flushesBefore && sw.activeVfiKeyframeSlot == heldRvmSlot && sw.activeVfiDisplayMediaMs == 1990L,
            "pending async AHB DV5 switch must defer RVM disable and ring flush until acknowledgePicoSwitch");
        // Simulate old reader trimming/recycling heldRvmSlot while switch waited, leaving a nearby READY slot (2050ms, delta=60ms <= 120ms)
        heldRvmSlot.state = SwitchProtocolHarness.VfiFrameRing.SLOT_FREE;
        heldRvmSlot.mediaMs = 0L;
        SwitchProtocolHarness.VfiFrameRing.Slot freshSlot = new SwitchProtocolHarness.VfiFrameRing.Slot(2050L);
        sw.vfiRing.latest = freshSlot;
        while (!sw.gl.q.isEmpty()) { sw.gl.delays.removeFirst(); sw.gl.q.removeFirst().run(); }
        long afterRollbackNs = System.nanoTime();
        check(sw.active == hlg && sw.outputGeneration == 42 && sw.rvmPipeline.active && sw.rvmPipeline.disables == 0
            && sw.vfiRing.flushes == flushesBefore && sw.activeVfiKeyframeSlot == freshSlot && sw.activeVfiDisplayMediaMs == 2050L
            && "PICO_SWITCH_PUBLISH_TIMEOUT".equals(sw.lastFailReason)
            && sw.rvmPipeline.reanchorCalls >= 1
            && !sw.rvmPipeline.wouldTripStall(afterRollbackNs) && !sw.rvmPipeline.wouldTripPboTimeout(afterRollbackNs)
            && sw.rvmPipeline.wouldTripStall(afterRollbackNs + 1_300_000_000L)
            && sw.rvmPipeline.discontinuities == 0 && sw.rvmPipeline.selectPausedMask(2_050_000L, 42) == 901,
            "timed-out rollback must re-anchor stall/PBO timers (P1-2) and keep matched <=120ms mask without needless reset");

        // (b2) Rollback slot recycle with >120ms PTS jump (1990ms -> 2400ms) while paused (P2-1):
        //      MUST clear stale paused mask via onDiscontinuity AND immediately re-submit freshFarSlot!
        SwitchProtocolHarness.VfiFrameRing.Slot heldRvmSlot2 = new SwitchProtocolHarness.VfiFrameRing.Slot(1990L);
        sw.active = hlg; sw.candidate = liveDv5; sw.gl.q.clear(); sw.gl.delays.clear();
        sw.activeVfiKeyframeSlot = heldRvmSlot2; sw.activeVfiDisplayMediaMs = 1990L;
        sw.vfiRing.latest = heldRvmSlot2;
        sw.rvmPipeline.seedMask(0, 902, 1_990_000L, 42);
        sw.rvmPipeline.discontinuities = 0; sw.rvmPipeline.frameSubmits = 0; sw.vfiRing.gpuSampledCalls = 0;
        check(sw.switchIfAligned(), "async AHB DV5 switch queues publish for >120ms recycle test");
        heldRvmSlot2.state = SwitchProtocolHarness.VfiFrameRing.SLOT_FREE;
        heldRvmSlot2.mediaMs = 0L;
        SwitchProtocolHarness.VfiFrameRing.Slot freshFarSlot = new SwitchProtocolHarness.VfiFrameRing.Slot(2400L);
        freshFarSlot.seq = 99L;
        sw.vfiRing.latest = freshFarSlot;
        while (!sw.gl.q.isEmpty()) { sw.gl.delays.removeFirst(); sw.gl.q.removeFirst().run(); }
        check(sw.active == hlg && sw.outputGeneration == 42 && sw.rvmPipeline.active
            && sw.activeVfiKeyframeSlot == freshFarSlot && sw.activeVfiDisplayMediaMs == 2400L
            && sw.rvmPipeline.discontinuities == 1
            && sw.rvmPipeline.selectPausedMask(2_400_000L, 42) == 0
            && sw.rvmPipeline.frameSubmits == 1 && sw.rvmPipeline.lastSubmittedPtsMs == 2400L
            && sw.vfiRing.gpuSampledCalls == 1,
            "rollback with >120ms recycled slot must clear stale paused mask (no silhouette mismatch) and immediately resubmit fresh slot");

        // (b2b) Sub-millisecond microsecond precision boundary (P2-1 #2): 2,000,000us mask vs 2,120,500us slot (mediaMs=2120) -> 120,500us > 120,000us MUST reset & resubmit!
        SwitchProtocolHarness.VfiFrameRing.Slot heldRvmSlot2b = new SwitchProtocolHarness.VfiFrameRing.Slot(2000L, 2_000_000L);
        sw.active = hlg; sw.candidate = liveDv5; sw.gl.q.clear(); sw.gl.delays.clear();
        sw.activeVfiKeyframeSlot = heldRvmSlot2b; sw.activeVfiDisplayMediaMs = 2000L;
        sw.vfiRing.latest = heldRvmSlot2b;
        sw.rvmPipeline.seedMask(0, 903, 2_000_000L, 42);
        sw.rvmPipeline.discontinuities = 0; sw.rvmPipeline.frameSubmits = 0;
        check(sw.switchIfAligned(), "async AHB DV5 switch queues publish for sub-ms ptsUs boundary test");
        heldRvmSlot2b.state = SwitchProtocolHarness.VfiFrameRing.SLOT_FREE;
        heldRvmSlot2b.mediaMs = 0L;
        SwitchProtocolHarness.VfiFrameRing.Slot subMsSlot = new SwitchProtocolHarness.VfiFrameRing.Slot(2120L, 2_120_500L);
        subMsSlot.seq = 100L;
        sw.vfiRing.latest = subMsSlot;
        while (!sw.gl.q.isEmpty()) { sw.gl.delays.removeFirst(); sw.gl.q.removeFirst().run(); }
        check(sw.active == hlg && sw.rvmPipeline.discontinuities == 1 && sw.rvmPipeline.frameSubmits == 1
            && sw.rvmPipeline.selectPausedMask(2_120_500L, 42) == 0,
            "sub-ms ptsUs skew (120,500us > 120,000us) must trigger discontinuity & resubmit instead of truncating to 120ms");

        // (b2c) SurfaceTexture route when first mask has NOT completed yet (hasValidMask=false, P2-1 #1):
        //       If prev frameSeq advanced during wait (seq 1 -> seq 2), MUST reset & resubmit even with hasValidMask=false;
        //       if prev frameSeq stayed unchanged (seq 2), MUST NOT needlessly reset in-flight inference!
        sw.rvmRingRouting = false;
        hlg.texture = 88; hlg.frameMs = 2000L; hlg.frameSeq = 2L;
        sw.rvmPipeline.hasValidMask = false; sw.rvmPipeline.lastCapturedSeq = 1L; sw.rvmPipeline.lastSubmittedOutputGen = 42;
        sw.rvmPipeline.needsTemporalReset = false; sw.rvmPipeline.discontinuities = 0; sw.rvmPipeline.frameSubmits = 0;
        sw.active = hlg; sw.candidate = liveDv5; sw.gl.q.clear(); sw.gl.delays.clear();
        check(sw.switchIfAligned(), "SurfaceTexture route queues publish");
        while (!sw.gl.q.isEmpty()) { sw.gl.delays.removeFirst(); sw.gl.q.removeFirst().run(); }
        check(sw.active == hlg && sw.rvmPipeline.discontinuities == 1 && sw.rvmPipeline.frameSubmits == 1
            && sw.rvmPipeline.lastCapturedSeq == 2L,
            "SurfaceTexture rollback with advanced frameSeq resets & resubmits even before first mask completes");
        // Now repeat with unchanged frameSeq == 2 -> must NOT needlessly reset in-flight inference
        sw.rvmPipeline.discontinuities = 0; sw.rvmPipeline.frameSubmits = 0;
        sw.active = hlg; sw.candidate = liveDv5; sw.gl.q.clear(); sw.gl.delays.clear();
        check(sw.switchIfAligned(), "SurfaceTexture route queues publish (unchanged seq)");
        while (!sw.gl.q.isEmpty()) { sw.gl.delays.removeFirst(); sw.gl.q.removeFirst().run(); }
        check(sw.active == hlg && sw.rvmPipeline.discontinuities == 0 && sw.rvmPipeline.frameSubmits == 0,
            "SurfaceTexture rollback with unchanged frameSeq preserves in-flight first inference");

        // (b2d) EGL error inside current(idle) during rollback resubmit (R5 P1 regression):
        //       Exception MUST be caught locally, RVM disabled cleanly, and events.failed(PICO_SWITCH_PUBLISH_TIMEOUT) MUST still fire!
        hlg.frameSeq = 3L; sw.failedEvents = 0; sw.lastFailReason = "";
        sw.throwOnCurrent = true;
        sw.active = hlg; sw.candidate = liveDv5; sw.gl.q.clear(); sw.gl.delays.clear();
        check(sw.switchIfAligned(), "EGL error rollback test queues publish");
        while (!sw.gl.q.isEmpty()) { sw.gl.delays.removeFirst(); sw.gl.q.removeFirst().run(); }
        check(sw.active == hlg && !sw.rvmPipeline.active && "rvm_rollback_error".equals(sw.rvmPipeline.lastDisableReason)
            && sw.failedEvents == 1 && "PICO_SWITCH_PUBLISH_TIMEOUT".equals(sw.lastFailReason),
            "EGL exception in rollback resubmit must never escape GL callback or skip PICO_SWITCH_PUBLISH_TIMEOUT");
        sw.rvmRingRouting = true;

        // (b3) Delayed DV5 classification while candidate is still unconfirmed pendingPicoSwitch (P1-1):
        //      Candidate starts with decoder="pending" (dvProfile5=false), then becomes DV5 while pending ->
        //      prevActive RVM MUST survive rollback intact, AND disable on acknowledgePicoSwitch!
        Input delayedDv5 = new Input("tDv5Delay", "c", "s", 0, 0);
        delayedDv5.live = true; delayedDv5.ready = true; delayedDv5.frameMs = 2000L;
        delayedDv5.dv5Allowed = true;
        delayedDv5.sourceTransfer = MediaFormat.COLOR_TRANSFER_ST2084;
        delayedDv5.sampleMimeType = "video/dolby-vision"; delayedDv5.codecs = "dvhe.05.06";
        delayedDv5.codecColorStandard = MediaFormat.COLOR_STANDARD_BT2020;
        delayedDv5.dataSpace = DS_BT2020_PQ;
        delayedDv5.frameDecoderName = "pending";
        delayedDv5.dv5StaticRestoreEnabled = true;
        delayedDv5.reclassifyCurrentTransfer();
        check(!delayedDv5.dvProfile5, "precondition: pending decoder is not yet DV5");
        sw.active = hlg; sw.candidate = delayedDv5; sw.gl.q.clear(); sw.gl.delays.clear();
        sw.rvmPipeline.active = true; sw.rvmPipeline.disables = 0; sw.rvmOwner = hlg;
        sw.retryDrawCount = 0; sw.publishAtAttempt = 0; sw.publishedCount = 0;
        check(sw.switchIfAligned(), "async AHB switch with pending-decoder candidate queues publish");
        // Now candidate receives confirmed HEVC decoder identity while still pendingPicoSwitch!
        delayedDv5.frameDecoderName = "c2.qti.hevc.decoder";
        delayedDv5.reclassifyCurrentTransfer();
        check(delayedDv5.dvProfile5 && sw.pendingPicoSwitch == delayedDv5 && sw.rvmPipeline.active && sw.rvmPipeline.disables == 0,
            "late DV5 classification on unconfirmed pendingPicoSwitch must NOT tear down prevActive RVM");
        // Timeout rollback keeps prevActive RVM intact
        while (!sw.gl.q.isEmpty()) { sw.gl.delays.removeFirst(); sw.gl.q.removeFirst().run(); }
        check(sw.active == hlg && sw.outputGeneration == 42 && sw.rvmPipeline.active && sw.rvmPipeline.disables == 0,
            "rollback after late candidate DV5 classification keeps prevActive RVM alive");
        // Next attempt succeeds via acknowledgePicoSwitch -> disables RVM with dv5_unsupported!
        sw.active = hlg; sw.candidate = delayedDv5; sw.gl.q.clear(); sw.gl.delays.clear();
        sw.retryDrawCount = 0; sw.publishAtAttempt = 2; sw.publishedCount = 0;
        check(sw.switchIfAligned(), "second attempt with now-DV5 candidate queues publish");
        while (!sw.gl.q.isEmpty()) { sw.gl.delays.removeFirst(); sw.gl.q.removeFirst().run(); }
        check(sw.active == delayedDv5 && !sw.rvmPipeline.active && sw.rvmPipeline.disables == 1
            && "dv5_unsupported".equals(sw.rvmPipeline.lastDisableReason),
            "acknowledgePicoSwitch on late-classified DV5 candidate disables RVM cleanly");

        // (c) When async AHB publish succeeds via acknowledgePicoSwitch, RVM disables with dv5_unsupported & ring flushes!
        sw.active = hlg; sw.candidate = liveDv5; sw.gl.q.clear(); sw.gl.delays.clear();
        sw.rvmPipeline.active = true; sw.rvmPipeline.disables = 0; sw.rvmOwner = hlg;
        flushesBefore = sw.vfiRing.flushes;
        sw.retryDrawCount = 0; sw.publishAtAttempt = 2; sw.publishedCount = 0; sw.presentedEvents = 0;
        check(sw.switchIfAligned(), "async AHB DV5 switch queues second attempt");
        while (!sw.gl.q.isEmpty()) { sw.gl.delays.removeFirst(); sw.gl.q.removeFirst().run(); }
        check(sw.active == liveDv5 && sw.outputGeneration == 44 && sw.publishedCount == 1 && !sw.rvmPipeline.active
            && sw.rvmPipeline.disables == 1 && "dv5_unsupported".equals(sw.rvmPipeline.lastDisableReason) && sw.rvmOwner == null
            && sw.vfiRing.flushes == flushesBefore + 1 && sw.activeVfiKeyframeSlot == null && sw.activeVfiDisplayMediaMs == -1L,
            "confirmed async AHB DV5 switch disables RVM and flushes ring cleanly");

        // (c2) Non-DV5 async AHB confirm calls onDiscontinuity AND syncVfiSurfaceRoute() so new track rebinds RVM ring!
        Input nextSdr = new Input("tSdr2", "c2", "s2", 0, 0);
        nextSdr.live = true; nextSdr.ready = true; nextSdr.frameMs = 2000L;
        sw.active = hlg; sw.candidate = nextSdr; sw.gl.q.clear(); sw.gl.delays.clear();
        sw.rvmPipeline.active = true; sw.rvmPipeline.discontinuities = 0; sw.rvmOwner = hlg;
        sw.retryDrawCount = 0; sw.publishAtAttempt = 2; sw.publishedCount = 0;
        check(sw.switchIfAligned(), "async AHB non-DV5 switch queues publish");
        int syncBeforeAck = sw.syncRouteCalls;
        while (!sw.gl.q.isEmpty()) { sw.gl.delays.removeFirst(); sw.gl.q.removeFirst().run(); }
        check(sw.active == nextSdr && sw.rvmPipeline.active && sw.rvmPipeline.discontinuities == 1
            && sw.rvmOwner == nextSdr && sw.syncRouteCalls > syncBeforeAck,
            "confirmed non-DV5 async AHB switch updates rvmOwner, calls onDiscontinuity, and re-syncs VFI/RVM route");
        sw.simulateAsyncAhb = false;

        // (d) Synchronous compositor swap disables RVM immediately after present() succeeds
        sw.active = hlg; sw.candidate = liveDv5;
        sw.rvmPipeline.active = true; sw.rvmPipeline.disables = 0; sw.rvmPipeline.lastDisableReason = ""; sw.rvmOwner = hlg;
        int flushesBeforeSync = sw.vfiRing.flushes;
        check(sw.switchIfAligned(), "synchronous DV5 candidate commits on SDR target");
        check(!sw.rvmPipeline.active && sw.rvmPipeline.disables == 1 && "dv5_unsupported".equals(sw.rvmPipeline.lastDisableReason) && sw.rvmOwner == null
            && sw.vfiRing.flushes == flushesBeforeSync + 1,
            "synchronous DV5 commit disables active RVM with dv5_unsupported");

        // (e) Production RVM anti-flash mask resolution & post-seek initial-epoch hold:
        //     - Exact match (<=120ms) wins over grace hold
        //     - Transient GPU spike (120..320ms) holds same-epoch matte instead of flashing opaque white
        //     - Stale (>320ms) or cross-epoch/cross-gen masks are still rejected
        //     - Post-seek initial-epoch hold pauses up to 110ms from first post-seek capture (not stale seek start)
        SwitchProtocolHarness.MockRvm mr = new SwitchProtocolHarness.MockRvm();
        mr.enabled = true; mr.active = true; mr.state = SwitchProtocolHarness.MockRvm.STATE_ACTIVE;
        mr.mixWeight = 1.0f;
        mr.seedMask(0, 701, 1_000_000L, 10);
        mr.seedMask(1, 702, 1_150_000L, 10);
        check(mr.peekMaskTexture(1_100_000L, 10, true) == 702, "nearest <=120ms exact mask must win");
        check(mr.peekMaskTexture(1_350_000L, 10, true) == 702, "transient 200ms skew must grace-hold same-epoch mask instead of flashing white");
        check(mr.peekMaskTexture(1_550_000L, 10, true) == 0, "stale >320ms mask must fall back to 0");
        check(mr.peekMaskTexture(1_100_000L, 11, true) == 0, "wrong outputGen must never reuse mask");
        // Cold start (hasValidMask=false) must NOT hold video presentation
        mr.hasValidMask = false; mr.hasMaskInCurrentEpoch = false; mr.epochResetNs = 100_000_000L;
        check(!mr.shouldHoldForInitialEpochMask(10, 120_000_000L), "cold start must not stall playback");
        // Post-seek while RVM already visible (hasValidMask=true, epoch reset 600ms ago during network buffering,
        // first post-seek frame captured at t=700ms): hold at 720ms, release at 820ms or immediately when mask lands!
        mr.hasValidMask = true; mr.hasMaskInCurrentEpoch = false; mr.rvmResetEpoch++;
        mr.epochResetNs = 100_000_000L;
        mr.firstCaptureInEpochNs = 700_000_000L;
        check(mr.shouldHoldForInitialEpochMask(10, 720_000_000L), "post-seek must hold briefly after first capture while mask infers");
        check(!mr.shouldHoldForInitialEpochMask(10, 820_000_000L), "post-seek hold must be strictly bounded (<=110ms)");
        mr.seedMask(2, 703, 5_000_000L, 10);
        check(!mr.shouldHoldForInitialEpochMask(10, 725_000_000L), "post-seek hold releases immediately once new-epoch mask arrives");

        System.out.println("PASS HdrDv5JavaHarness: production DV5 detection, FrameMeta decoder isolation, 6-field color diff, switchIfAligned PQ->SDR/HLG protocol, default-off gate, HLG/BT2020_CL/.05 guards, DV profile masks, RVM anti-flash");
    }
}
""",
            encoding="utf-8",
        )
        files = [str(p) for p in work.rglob("*.java")]
        subprocess.run([str(javac), "-source", "17", "-target", "17", "-d", str(work)] + files, check=True)
        subprocess.run([str(java), "-ea", "-cp", str(work), "com.abplayer.xr.HdrDv5JavaHarness"], check=True)
        return 0
    finally:
        cmd = (
            "Add-Type -AssemblyName Microsoft.VisualBasic; "
            "[Microsoft.VisualBasic.FileIO.FileSystem]::DeleteDirectory("
            f"'{work}', 'OnlyErrorDialogs', 'SendToRecycleBin')"
        )
        subprocess.run(["pwsh", "-NoProfile", "-Command", cmd], check=False)


if __name__ == "__main__":
    sys.exit(main())
