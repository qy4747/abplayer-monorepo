"""Host OpenJDK + wiring unit test for PicoMono2StereoPipeline continuous mode mapping,
paused-frame re-submit lifecycle, and Settings 3D engine switch invariants."""
from __future__ import annotations

import os
import re
import subprocess
from pathlib import Path

from run import build_directory


def check_java_continuous_mode(repo_root: Path) -> None:
    editor = Path(os.environ.get("UNITY_EDITOR", repo_root.parent / ".toolchain/Unity/6000.0.85f2/Editor/Unity.exe"))
    jdk = editor.parent / "Data/PlaybackEngines/AndroidPlayer/OpenJDK/bin"
    if not jdk.exists() and os.getenv("JAVA_HOME"):
        jdk = Path(os.environ["JAVA_HOME"]) / "bin"
    javac = jdk / ("javac.exe" if os.name == "nt" else "javac")
    java = jdk / ("java.exe" if os.name == "nt" else "java")
    assert javac.exists(), f"javac not found under {jdk}"

    pipe_src = (repo_root / "quest-apk/Assets/Plugins/Android/PicoMono2StereoPipeline.java").read_text(encoding="utf-8")
    api_src = (repo_root / "quest-apk/Assets/Plugins/Android/PlayerAPI.java").read_text(encoding="utf-8")
    consts = "\n".join(
        line for line in pipe_src.splitlines()
        if re.search(
            r"static final (float|int|long) ("
            r"MIN_STRENGTH|MAX_STRENGTH|MIN_NATIVE_STEREO_MODE|MAX_NATIVE_STEREO_MODE|DEFAULT_NATIVE_STEREO_MODE|"
            r"MIN_MONO2STEREO_DIM|MIN_TRUSTED_TRACK_FPS|AUDIO_SYNC_HYSTERESIS_MS|AUDIO_SYNC_UPDATE_COOLDOWN_MS|AUDIO_SYNC_MAX_STEP_MS"
            r")\b",
            line,
        )
    )
    decode_plan = pipe_src[pipe_src.index("static final class DecodePlan"):pipe_src.index("private enum FrameRateSource")]
    resolve_plan = pipe_src[pipe_src.index("static DecodePlan resolveDecodePlan("):pipe_src.index("static float resolveNativeStereoMode(")]
    methods = pipe_src[pipe_src.index("static float resolveNativeStereoMode("):pipe_src.index("void setExtreme(")]
    sync_delay_helper = pipe_src[pipe_src.index("static int nextAudioSyncDelayMs("):pipe_src.index("private void recordProcessedSample(")]
    trusted_fps_helper = api_src[api_src.index("static final float MIN_TRUSTED_HEADER_FPS"):api_src.index("private void reportDimensions(")]
    frames = pipe_src[pipe_src.index("private static final class RetainedFrame"):pipe_src.index("private final class Session")]
    with build_directory() as work:
        harness = work / "Mono2StereoModeTest.java"
        harness.write_text(
            f"""
public class Mono2StereoModeTest {{
{consts}
{decode_plan}
{resolve_plan}
{methods}
{sync_delay_helper}
{trusted_fps_helper}
    static class Image {{
        int closes;
        void close() {{ closes++; }}
    }}
    static class HardwareBuffer extends Image {{
        boolean isClosed() {{ return closes > 0; }}
    }}
    static class Rect {{ Rect(Rect other) {{}} }}
    static class JSONObject {{}}
    enum FrameRateSource {{ UNKNOWN }}
{frames}

    private static void expectNear(String name, float actual, float expected, float tol) {{
        if (!Float.isFinite(actual) || Math.abs(actual - expected) > tol) {{
            throw new AssertionError(name + ": expected " + expected + " got " + actual);
        }}
    }}

    public static void main(String[] args) {{
        expectNear("min 0.006", resolveNativeStereoMode(0.006f), 0.35f, 1e-4f);
        expectNear("below min", resolveNativeStereoMode(0.001f), 0.35f, 1e-4f);
        expectNear("comfort 0.012", resolveNativeStereoMode(0.012f), 0.825f, 1e-4f);
        expectNear("standard 0.018", resolveNativeStereoMode(0.018f), 1.30f, 1e-4f);
        expectNear("strong 0.026", resolveNativeStereoMode(0.026f), 1.9333333f, 1e-4f);
        expectNear("max 0.030", resolveNativeStereoMode(0.030f), 2.25f, 1e-4f);
        expectNear("above max", resolveNativeStereoMode(0.080f), 2.25f, 1e-4f);
        expectNear("NaN", resolveNativeStereoMode(Float.NaN), 1.30f, 1e-4f);
        expectNear("Inf", resolveNativeStereoMode(Float.POSITIVE_INFINITY), 1.30f, 1e-4f);

        // Verify Strong preset stays below PICO native shift-compensation knee (mode <= 2.0)
        if (resolveNativeStereoMode(0.026f) >= 2.0f) {{
            throw new AssertionError("Strong preset exceeded shift-compensation knee 2.0");
        }}

        // Verify strict continuous monotonicity across every 0.1% slider tick (0.006..0.030)
        float prev = -1f;
        for (int milli = 6; milli <= 30; milli++) {{
            float strength = milli * 0.001f;
            float cur = resolveVideoStereoMode(strength, false);
            expectNear("manual extreme", resolveVideoStereoMode(strength, true), 3f, 1e-5f);
            expectNear("normal", cur, resolveNativeStereoMode(strength), 1e-5f);
            if (cur > 2.25f) throw new AssertionError("ordinary slider reached extreme");
            if (prev >= 0f && cur - prev < 0.05f) {{
                throw new AssertionError("Non-monotonic or flat step at " + milli + ": prev=" + prev + " cur=" + cur);
            }}
            prev = cur;
        }}

        // Verify bogus low header FPS (e.g. 1.0) is rejected so PTS measurement kicks in and 4K60 downscales to 1440p.
        if (isTrustedHeaderFrameRate(1.0f) || isTrustedHeaderFrameRate(0f) || isTrustedHeaderFrameRate(-1f)
            || isTrustedHeaderFrameRate(4.9f) || isTrustedHeaderFrameRate(Float.NaN) || isTrustedHeaderFrameRate(300f)) {{
            throw new AssertionError("untrusted header fps accepted");
        }}
        if (!isTrustedHeaderFrameRate(5f) || !isTrustedHeaderFrameRate(23.976f) || !isTrustedHeaderFrameRate(59.94f)
            || !isTrustedHeaderFrameRate(60f) || !isTrustedHeaderFrameRate(120f)) {{
            throw new AssertionError("valid header fps rejected");
        }}
        DecodePlan plan4k60 = resolveDecodePlan(3840, 2160, 60f);
        if (plan4k60 == null || plan4k60.inputWidth != 2560 || plan4k60.inputHeight != 1440
            || plan4k60.outputWidth != 5120 || plan4k60.outputHeight != 1440) {{
            throw new AssertionError("4K60 must downscale to 2560x1440 (SBS 5120x1440)");
        }}
        DecodePlan plan4k24 = resolveDecodePlan(3840, 2160, 24f);
        if (plan4k24 == null || plan4k24.inputWidth != 3840 || plan4k24.inputHeight != 2160) {{
            throw new AssertionError("4K24 must preserve 3840x2160");
        }}

        // Verify audio sync delay hysteresis, cooldown, clamping, and bounded step.
        if (nextAudioSyncDelayMs(55, 78f, 5000L) != -1) throw new AssertionError("sub-hysteresis delta should not trigger");
        if (nextAudioSyncDelayMs(55, 95f, 2000L) != -1) throw new AssertionError("cooldown must block premature update");
        if (nextAudioSyncDelayMs(55, 95f, 4000L) != 80) throw new AssertionError("step must be bounded to +25ms");
        if (nextAudioSyncDelayMs(95, 35f, 5000L) != 70) throw new AssertionError("step must be bounded to -25ms");
        if (nextAudioSyncDelayMs(55, 180f, 5000L) != 80) throw new AssertionError("high latency must clamp and step cleanly");
        if (nextAudioSyncDelayMs(80, 10f, 5000L) != 55) throw new AssertionError("low latency must clamp to 35ms floor");

        Image image = new Image();
        HardwareBuffer buffer = new HardwareBuffer();
        RetainedFrame f = new RetainedFrame(image, buffer, 64, 64, null, 0, null, 30,
            FrameRateSource.UNKNOWN, 0, false, null, 30, 1000, 1, 2);
        new PendingFrame(f, 0, false).closeQuietly();
        if (!f.tryAcquire()) throw new AssertionError("lost paused frame");
        PendingFrame replay = new PendingFrame(f, 1, true);
        f.release();  // seek while the paused submission still owns the buffer
        if (buffer.isClosed() || image.closes != 0) throw new AssertionError("premature close");
        replay.closeQuietly();
        if (f.tryAcquire() || buffer.closes != 1 || image.closes != 1) throw new AssertionError("frame leak or reuse");
        System.out.println("Mono2StereoModeTest PASS");
    }}
}}
""",
            encoding="utf-8",
        )
        subprocess.run([str(javac), "-encoding", "UTF-8", str(harness)], cwd=work, check=True)
        out = subprocess.run([str(java), "-cp", str(work), "Mono2StereoModeTest"], capture_output=True, text=True, check=True)
        assert "Mono2StereoModeTest PASS" in out.stdout, out.stdout


def check_wiring_invariants(repo_root: Path) -> None:
    pipe = (repo_root / "quest-apk/Assets/Plugins/Android/PicoMono2StereoPipeline.java").read_text(encoding="utf-8")
    vo = (repo_root / "quest-apk/Assets/Plugins/Android/VideoOutput.java").read_text(encoding="utf-8")
    api = (repo_root / "quest-apk/Assets/Plugins/Android/PlayerAPI.java").read_text(encoding="utf-8")
    pg = (repo_root / "quest-apk/Assets/Plugins/Android/ABPlayerMedia3~/proguard-user.txt").read_text(encoding="utf-8")
    depth_cs = (repo_root / "quest-apk/Assets/ABPlayer/Scripts/OnDeviceDepthController.cs").read_text(encoding="utf-8")
    plugin_cs = (repo_root / "quest-apk/Assets/ABPlayer/Scripts/MyVulkanSurfacePlugin.cs").read_text(encoding="utf-8")
    settings_cs = (repo_root / "quest-apk/Assets/ABPlayer/Scripts/SettingsPanelView.Pico.cs").read_text(encoding="utf-8")
    photos_cs = (repo_root / "quest-apk/Assets/ABPlayer/Scripts/CatalogPhotos.cs").read_text(encoding="utf-8")
    comics_cs = (repo_root / "quest-apk/Assets/ABPlayer/Scripts/LoungeComicReader.Stereo.cs").read_text(encoding="utf-8")

    # Paused re-submit & lifetime hygiene
    assert "class RetainedFrame" in pipe
    assert "schedulePausedResubmit()" in pipe
    assert "resubmitLatestIfIdle()" in pipe
    assert "cur.releaseRetainedFrame();" in pipe
    assert "session.releaseRetainedFrame();" in pipe
    assert "mode=%.2f" in pipe

    # VideoOutput paused VFI clear + live engine toggle
    assert "if (!syncPlaying) {" in vo and "activeVfiSynthesizedTex = 0;" in vo
    assert "void setPicoMono2StereoEnabled(boolean enabled)" in vo
    assert "preferPicoMono2Stereo ? ensureMono2Stereo() : null" in vo
    assert "preferPicoMono2Stereo && mono2Stereo.canAttempt(active)" in vo

    # PlayerAPI + ProGuard keep + frame-rate/audio-sync guards
    assert "public void SetPicoMono2StereoEnabled(boolean enabled)" in api
    assert "public void SetPicoMono2StereoEnabled(boolean);" in pg
    assert "public void SetPicoMono2StereoExtreme(boolean enabled)" in api
    assert "public void SetPicoMono2StereoExtreme(boolean);" in pg
    assert "isTrustedHeaderFrameRate(" in api
    assert "MIN_TRUSTED_TRACK_FPS" in pipe
    assert "AUDIO_SYNC_UPDATE_COOLDOWN_MS" in pipe
    assert "callbacks.onPlanRebuildRequested(owner);" in pipe
    assert "public void onPlanRebuildRequested(Input owner)" in vo
    assert "resolveVideoStereoMode(strength, extreme)" in pipe
    assert "inputEpoch != dv5Epoch.get()" in pipe

    # C# bridge & Settings UI & Photo/Comic gating
    assert "PicoUseNativeMono2StereoPrefsKey" in depth_cs
    assert "public static bool PicoUseNativeMono2Stereo" in depth_cs
    assert "public bool IsPicoMono2StereoPreferredAndAvailable" in plugin_cs
    assert "public void SetPicoUseNativeMono2Stereo(bool useNative)" in plugin_cs
    assert 'CallPlayerApi("SetPicoMono2StereoEnabled"' in plugin_cs
    assert "bool backendChanged" in plugin_cs
    assert '"TogglePicoDepthEngine"' in settings_cs
    assert '"SettingsDepthPreset_Extreme"' in settings_cs
    assert "IsPicoMono2StereoPreferredAndAvailable" in photos_cs
    assert "IsPicoMono2StereoPreferredAndAvailable" in comics_cs


def main() -> int:
    repo_root = Path(__file__).resolve().parents[4]
    check_java_continuous_mode(repo_root)
    check_wiring_invariants(repo_root)
    print("mono2stereo_pipeline_test PASS")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
