from __future__ import annotations

import subprocess
import threading
from pathlib import Path
from types import SimpleNamespace

import numpy as np
import pytest
import torch

from scripts.compare_stereo import evaluate_comfort_gate, evaluate_realtime_gate
from scripts.measure_stereo_comfort import measure as measure_comfort
from spatial_3d_server.config import ServerConfig
from spatial_3d_server.gpu_profile import (
    GpuCapabilities,
    build_gpu_profile,
    classify_gpu_tier,
    plan_adaptive_fps_and_stereo,
    resolve_video_bitrates,
    resolve_video_codec,
)
from spatial_3d_server.job_manager import SpatialJobManager
from spatial_3d_server.models import CreateJobRequest
from spatial_3d_server.pipeline.engine import (
    ProgressSnapshot,
    RuntimeRenderPlan,
    Spatial3DEngine,
    is_cuda_oom_error,
)
from spatial_3d_server.pipeline.hls_writer import HlsPlaylistProgress, ProgressiveHlsEncoder
from spatial_3d_server.sources import ResolvedMedia


def _caps(name: str, vram_gib: float, cc: tuple[int, int], hevc: bool = True, h264: bool = True) -> GpuCapabilities:
    return GpuCapabilities(
        cuda_available=vram_gib > 0,
        name=name,
        vram_gib=vram_gib,
        compute_capability=cc,
        nvenc_hevc=hevc,
        nvenc_h264=h264,
    )


def test_gpu_tier_classification_and_profile_defaults():
    c5090 = _caps("NVIDIA GeForce RTX 5090 D v2", 23.88, (12, 0), True, True)
    c4060 = _caps("NVIDIA GeForce RTX 4060", 8.0, (8, 9), True, True)
    c2060 = _caps("NVIDIA GeForce RTX 2060", 6.0, (7, 5), True, True)
    c1650 = _caps("NVIDIA GeForce GTX 1650", 4.0, (7, 5), False, True)
    ccpu = _caps("CPU (CUDA unavailable)", 0.0, (0, 0), False, False)

    assert classify_gpu_tier(c5090) == "ultra"
    assert classify_gpu_tier(c4060) == "balanced"
    assert classify_gpu_tier(c2060) == "lite"
    assert classify_gpu_tier(c1650) == "lite"
    assert classify_gpu_tier(ccpu) == "lite"

    p_ultra = build_gpu_profile("auto", c5090, "ffmpeg")
    assert p_ultra.tier == "ultra"
    assert p_ultra.depth_model == "VDA_S"
    assert p_ultra.depth_resolution == 392
    assert p_ultra.stereo_method == "mlbw_l2s"
    assert p_ultra.fast_stereo_method == "row_flow_v3_sym"
    assert p_ultra.nvenc_preset == "p4"
    assert p_ultra.video_codec == "hevc_nvenc"
    assert p_ultra.cudnn_benchmark is True
    assert p_ultra.offline_max_eye_height == 1440
    assert p_ultra.offline_fast_max_eye_height == 1080
    assert p_ultra.offline_max_sbs_width == 5120
    assert p_ultra.offline_max_fps == 60.0

    c5090_h264 = _caps("NVIDIA GeForce RTX 5090 (H264 only)", 24.0, (12, 0), False, True)
    p_ultra_h264 = build_gpu_profile("auto", c5090_h264, "ffmpeg")
    assert p_ultra_h264.video_codec == "h264_nvenc"
    assert p_ultra_h264.offline_max_eye_height == 1080
    assert p_ultra_h264.offline_max_sbs_width == 4096

    p_bal = build_gpu_profile("auto", c4060, "ffmpeg")
    assert p_bal.tier == "balanced"
    assert p_bal.depth_resolution == 336
    assert p_bal.stereo_batch_size == 4
    assert p_bal.supports_60fps_rowflow is False
    assert p_bal.offline_max_eye_height == 1080
    assert p_bal.offline_max_sbs_width == 3840
    assert p_bal.offline_max_fps == 60.0

    p_6gb = build_gpu_profile("auto", c2060, "ffmpeg")
    assert p_6gb.tier == "lite"
    assert p_6gb.depth_model == "VDA_Stream_S"
    assert p_6gb.stereo_method == "row_flow_v3_sym"
    assert p_6gb.max_eye_height == 900

    p_4gb = build_gpu_profile("auto", c1650, "ffmpeg")
    assert p_4gb.tier == "lite"
    assert p_4gb.depth_model == "Any_V2_S"
    assert p_4gb.depth_resolution == 280
    assert p_4gb.max_eye_height == 720
    assert p_4gb.video_codec == "h264_nvenc"

    p_cpu = build_gpu_profile("auto", ccpu, "ffmpeg")
    assert p_cpu.video_codec == ""


def test_video_codec_fallback_chain_and_h264_nvenc_command(tmp_path: Path):
    caps_hevc = _caps("RTX 5090", 24.0, (12, 0), hevc=True, h264=True)
    caps_h264_only = _caps("GTX 1650", 4.0, (7, 5), hevc=False, h264=True)
    caps_none = _caps("CPU", 0.0, (0, 0), hevc=False, h264=False)

    assert resolve_video_codec("auto", caps_hevc, "ffmpeg") == "hevc_nvenc"
    assert resolve_video_codec("hevc_nvenc", caps_h264_only, "ffmpeg") == "h264_nvenc"
    assert resolve_video_codec("hevc_nvenc", caps_none, "ffmpeg") == ""
    assert resolve_video_codec("h264_nvenc", caps_none, "ffmpeg") == ""
    assert resolve_video_codec("libx264", caps_hevc, "ffmpeg") == "hevc_nvenc"
    assert resolve_video_codec("auto", caps_none, "ffmpeg", allow_software_for_tests=True) == "libx264"

    cfg = ServerConfig(cache_dir=tmp_path, video_codec="libx264", allow_software_for_tests=True, nvenc_preset="p4")
    enc = ProgressiveHlsEncoder(
        config=cfg,
        output_dir=tmp_path / "hls",
        width=1920,
        height=1080,
        fps=30.0,
        fps_rational="30/1",
        source_audio_path=None,
        has_audio=False,
        video_codec="h264_nvenc",
        segment_prefix="seg_r1",
    )
    cmd = enc._build_command()
    assert "h264_nvenc" in cmd
    assert "-preset" in cmd and cmd[cmd.index("-preset") + 1] == "p4"
    assert "-tune" in cmd and cmd[cmd.index("-tune") + 1] == "hq"
    assert "ultrafast" not in cmd
    assert "zerolatency" not in cmd
    assert any("seg_r1_%05d.ts" in arg for arg in cmd)


def test_config_precedence_args_over_env_over_profile(monkeypatch: pytest.MonkeyPatch):
    monkeypatch.setenv("SPATIAL_GPU_PROFILE", "lite")
    monkeypatch.setenv("SPATIAL_DEPTH_RESOLUTION", "392")
    monkeypatch.setenv("SPATIAL_STEREO_METHOD", "mlbw_l2s")

    cfg_env = ServerConfig()
    assert cfg_env.resolved_gpu_profile.tier == "lite"
    assert cfg_env.depth_resolution == 392
    assert cfg_env.stereo_method == "mlbw_l2s"

    cfg_explicit = ServerConfig(gpu_profile="ultra", depth_resolution=448, stereo_method="mlbw_l2")
    assert cfg_explicit.resolved_gpu_profile.tier == "ultra"
    assert cfg_explicit.depth_resolution == 448
    assert cfg_explicit.stereo_method == "mlbw_l2"


def test_high_fps_adaptive_policy_including_120fps_cap():
    c5090 = _caps("RTX 5090", 24.0, (12, 0), True, True)
    c4060 = _caps("RTX 4060", 8.0, (8, 9), True, True)
    p_ultra = build_gpu_profile("ultra", c5090, "ffmpeg")
    p_bal = build_gpu_profile("balanced", c4060, "ffmpeg")

    # 30fps untouched on all tiers
    d30 = plan_adaptive_fps_and_stereo(p_bal, 30.0, "30/1", "mlbw_l2s")
    assert d30.stereo_method == "mlbw_l2s"
    assert d30.fps_decimation == 1
    assert d30.output_fps == 30.0

    # Tier 1 60fps: steps down stereo mlbw_l2s -> row_flow_v3_sym, preserves full 60fps
    d60_ultra = plan_adaptive_fps_and_stereo(p_ultra, 60.0, "60/1", "mlbw_l2s")
    assert d60_ultra.stereo_method == "row_flow_v3_sym"
    assert d60_ultra.fps_decimation == 1
    assert d60_ultra.output_fps_rational == "60/1"

    # Tier 1 120fps & 90fps: enforces Ultra's 60fps cap via integer decimation
    d120_ultra = plan_adaptive_fps_and_stereo(p_ultra, 120.0, "120/1", "mlbw_l2s")
    assert d120_ultra.stereo_method == "row_flow_v3_sym"
    assert d120_ultra.fps_decimation == 2
    assert d120_ultra.output_fps == 60.0
    assert d120_ultra.output_fps_rational == "60/1"

    d90_ultra = plan_adaptive_fps_and_stereo(p_ultra, 90.0, "90/1", "row_flow_v3_sym")
    assert d90_ultra.fps_decimation == 2
    assert d90_ultra.output_fps == 45.0

    # Tier 2 59.94fps: steps down stereo AND integer-decimates 60000/1001 -> 30000/1001
    d60_bal = plan_adaptive_fps_and_stereo(p_bal, 59.94, "60000/1001", "mlbw_l2s")
    assert d60_bal.stereo_method == "row_flow_v3_sym"
    assert d60_bal.fps_decimation == 2
    assert d60_bal.output_fps_rational == "30000/1001"
    assert abs(d60_bal.output_fps - 29.97) < 0.01

    # Offline full-cache keeps mlbw_l2s and full 60fps on Ultra & Balanced, only capping >62fps (e.g. 120->60)
    off60_ultra = plan_adaptive_fps_and_stereo(p_ultra, 60.0, "60/1", "mlbw_l2s", offline=True)
    assert off60_ultra.stereo_method == "mlbw_l2s"
    assert off60_ultra.fps_decimation == 1
    assert off60_ultra.output_fps == 60.0

    off60_bal = plan_adaptive_fps_and_stereo(p_bal, 59.94, "60000/1001", "mlbw_l2s", offline=True)
    assert off60_bal.stereo_method == "mlbw_l2s"
    assert off60_bal.fps_decimation == 1
    assert off60_bal.output_fps_rational == "60000/1001"

    off120_ultra = plan_adaptive_fps_and_stereo(p_ultra, 120.0, "120/1", "mlbw_l2s", offline=True)
    assert off120_ultra.stereo_method == "mlbw_l2s"
    assert off120_ultra.fps_decimation == 2
    assert off120_ultra.output_fps == 60.0


def test_pico_measures_after_warmup_pins_best_level_and_bounds_retries(tmp_path, monkeypatch):
    caps = _caps("RTX 5090", 24, (12, 0))
    monkeypatch.setattr("spatial_3d_server.config.detect_gpu_capabilities", lambda _: caps)
    eng = Spatial3DEngine(ServerConfig(cache_dir=tmp_path / "cache", gpu_profile="auto"))
    media = ResolvedMedia(source="local", uri="movie.mp4", local_path=tmp_path / "movie.mp4",
                          title="Probe", duration_seconds=120, width=3840, height=2160, fps=24,
                          fps_rational="24/1", has_audio=False)
    monkeypatch.setattr(eng, "_ensure_runtime_ready", lambda: None)
    tested = []
    args = dict(divergence=None, convergence=None, auto_convergence=False,
                cancel_event=threading.Event(), preempt_event=threading.Event())

    def measure(**kw):
        level = kw["plan"].max_eye_height
        tested.append(level)
        assert kw["job_dir"] is None and kw["start_seconds"] == 0
        assert kw["max_seconds"] == 4 and callable(kw["on_segment"])
        # Ignore the initial 30s model setup. 4K looks fast until the encoder drains.
        for count, elapsed in [(16, 30), (96, 31), (96, 32.5 if level == 1440 else 35)]:
            kw["on_progress"](SimpleNamespace(frames_processed=count, elapsed_seconds=elapsed))

    monkeypatch.setattr(eng, "_convert_to_hls_once", measure)
    for _ in range(2):
        selected = eng.select_pico_realtime_height(media, "fast", **args)
        assert selected == 1440
    assert tested == [2160, 1440]
    for render, size in [("realtime", (5120, 1440)), ("offline", (7680, 2160))]:
        kw = dict(render_profile=render, output_profile="pico_space_pro", realtime_eye_height=selected)
        assert eng.resolve_output_dimensions(3840, 2160, "sbs", "fast", **kw)[2:] == size
        assert eng.build_render_plan(media, "fast", "sbs", **kw).max_eye_height == size[1]
    tested.clear()
    args["preempt_event"].set()
    assert eng.select_pico_realtime_height(media, "quality", **args) == 0
    assert not tested
    args["preempt_event"].clear()
    media.fps, media.fps_rational = 60, "60/1"

    def slow(**kw):
        tested.append(kw["plan"].max_eye_height)
        for count in (16, 96):
            kw["on_progress"](SimpleNamespace(frames_processed=count, elapsed_seconds=count / 10))

    monkeypatch.setattr(eng, "_convert_to_hls_once", slow)
    assert eng.select_pico_realtime_height(media, "quality", **args) == 540
    assert tested == [2160, 1440, 1080, 900, 720, 540]


def test_offline_render_profile_decoupled_from_realtime_throttle_and_bitrates(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
):
    c5090 = _caps("NVIDIA GeForce RTX 5090 D v2", 24.0, (12, 0), True, True)
    monkeypatch.setattr("spatial_3d_server.config.detect_gpu_capabilities", lambda _bin: c5090)

    # Even if realtime "实时 3D 效果" is set to lite, offline full-cache uses the real RTX 5090 hardware.
    cfg = ServerConfig(cache_dir=tmp_path / "cache", gpu_profile="lite")
    assert cfg.resolved_gpu_profile.tier == "lite"
    assert cfg.video_codec == "h264_nvenc"
    assert cfg.offline_gpu_profile.tier == "ultra"
    assert cfg.offline_video_codec == "hevc_nvenc"
    assert cfg.offline_max_eye_height == 1440
    assert cfg.offline_max_sbs_width == 5120

    eng = Spatial3DEngine(cfg)
    media_4k60 = ResolvedMedia(
        source="local",
        uri="clip4k60.mp4",
        local_path=tmp_path / "clip4k60.mp4",
        title="4K60",
        duration_seconds=10.0,
        width=3840,
        height=2160,
        fps=60.0,
        fps_rational="60/1",
        has_audio=False,
    )

    rt_plan = eng.build_render_plan(media_4k60, "quality", "sbs", render_profile="realtime")
    assert rt_plan.render_profile == "realtime"
    assert rt_plan.max_eye_height == 900
    assert rt_plan.stereo_method == "row_flow_v3_sym"
    assert rt_plan.output_fps == 30.0
    assert rt_plan.video_codec == "h264_nvenc"

    off_plan = eng.build_render_plan(media_4k60, "quality", "sbs", render_profile="offline")
    assert off_plan.render_profile == "offline"
    assert off_plan.depth_model == "VDA_S"
    assert off_plan.depth_resolution == 392
    assert off_plan.stereo_method == "mlbw_l2s"
    assert off_plan.max_eye_height == 1440
    assert off_plan.max_sbs_width == 5120
    assert off_plan.output_fps == 60.0
    assert off_plan.fps_decimation == 1
    assert off_plan.batch_size == 4  # bounded for >1080p per-eye footprint
    assert off_plan.video_codec == "hevc_nvenc"

    # Space Pro output and realtime/offline compute policy are independent.
    pico_cfg = ServerConfig(cache_dir=tmp_path / "cache", gpu_profile="auto")
    pico = Spatial3DEngine(pico_cfg)
    for render in ("realtime", "offline"):
        for quality in ("fast", "quality"):
            kw = dict(render_profile=render, output_profile="pico_space_pro")
            plan = pico.build_render_plan(media_4k60, quality, "sbs", **kw)
            assert plan.output_profile == "pico_space_pro" and plan.video_codec == "hevc_nvenc"
            assert plan.output_fps == 60 and plan.batch_size == 2
            assert (plan.max_eye_height, plan.max_sbs_width) == (2160, 7680)
            assert pico.resolve_output_dimensions(3840, 2160, "sbs", quality, **kw)[2:] == (7680, 2160)
            assert pico.resolve_output_dimensions(1280, 720, "sbs", quality, **kw)[2:] == (2560, 720)
            assert pico.resolve_output_dimensions(7680, 2160, "sbs", quality, True, **kw)[2:] == (7680, 2160)
            assert plan.degrade_for_oom().max_eye_height == 1440
            assert plan.degrade_for_oom(preserve_dimensions=True).max_eye_height == 2160
    assert pico_cfg.effective_video_bitrates(7680, 2160, 60, "pico_space_pro")[0] == "115M"
    assert pico_cfg.effective_video_bitrates(7680, 2160, 60)[0] == "90M"
    assert eng.resolve_output_dimensions(3840, 2160, "sbs", output_profile="pico_space_pro")[2] <= 4096

    # OOM on fresh 1440p steps eye height straight back to 1080p in Stage 1;
    # resumed/seek OOM preserves output dimensions while stepping down batch/depth/stereo.
    degraded = off_plan.degrade_for_oom()
    assert degraded is not None
    assert degraded.max_eye_height == 1080
    assert degraded.batch_size == 2

    preserved = off_plan.degrade_for_oom(preserve_dimensions=True)
    assert preserved is not None
    assert preserved.max_eye_height == 1440
    assert preserved.batch_size == 2
    assert preserved.depth_resolution == 336

    # Resolution rules: 4K 16:9 -> 5120x1440 offline quality, 3840x1080 offline fast, 16:9 1080p unchanged,
    # 21:9 4K (3840x1600) -> realtime 3840x800 <= offline 5120x1066 (no inversion!), H.264 clamped <= 4096.
    assert eng.resolve_output_dimensions(3840, 2160, "sbs", "quality", render_profile="offline") == (2560, 1440, 5120, 1440)
    assert eng.resolve_output_dimensions(3840, 2160, "sbs", "fast", render_profile="offline") == (1920, 1080, 3840, 1080)
    assert eng.resolve_output_dimensions(1920, 1080, "sbs", "quality", render_profile="offline") == (1920, 1080, 3840, 1080)
    assert eng.resolve_output_dimensions(3840, 1600, "sbs", "quality", render_profile="offline") == (2560, 1066, 5120, 1066)
    rt_219 = eng.resolve_output_dimensions(3840, 1600, "sbs", "quality", render_profile="realtime")
    assert rt_219[2] <= 3840 and rt_219[2] * rt_219[3] <= 5120 * 1066

    # Native 3D respects offline profile & codec width cap (no 4096 overflow on H.264, no 900p downgrade offline)
    assert eng.resolve_output_dimensions(5120, 1440, "sbs", "quality", is_native_3d=True, render_profile="offline") == (
        5120, 1440, 5120, 1440
    )
    nat_h264 = eng.resolve_output_dimensions(
        5120, 1080, "sbs", "quality", is_native_3d=True, render_profile="offline", video_codec_override="h264_nvenc"
    )
    assert nat_h264[2] <= 4096

    # Balanced GPU with 21:9 2560x1080 never lets offline drop below realtime
    c4060 = _caps("NVIDIA GeForce RTX 4060", 8.0, (8, 9), True, True)
    monkeypatch.setattr("spatial_3d_server.config.detect_gpu_capabilities", lambda _bin: c4060)
    eng_bal = Spatial3DEngine(ServerConfig(cache_dir=tmp_path / "cache_bal"))
    rt_bal_219 = eng_bal.resolve_output_dimensions(2560, 1080, "sbs", "quality", render_profile="realtime")
    off_bal_219 = eng_bal.resolve_output_dimensions(2560, 1080, "sbs", "quality", render_profile="offline")
    assert rt_bal_219 == (1920, 810, 3840, 810)
    assert off_bal_219 == (1920, 810, 3840, 810)

    # Non-positive env bounds fall back safely instead of producing tiny 128px output; offline_video_codec="auto" works
    monkeypatch.setattr("spatial_3d_server.config.detect_gpu_capabilities", lambda _bin: c5090)
    monkeypatch.setenv("SPATIAL_OFFLINE_MAX_SBS_WIDTH", "0")
    cfg_safe = ServerConfig(cache_dir=tmp_path / "cache_safe", offline_video_codec="auto")
    assert cfg_safe.offline_max_sbs_width == 5120
    assert cfg_safe.offline_video_codec == "hevc_nvenc"
    monkeypatch.delenv("SPATIAL_OFFLINE_MAX_SBS_WIDTH", raising=False)
    _, _, h264_w, h264_h = eng.resolve_output_dimensions(
        3840, 2160, "sbs", "quality", render_profile="offline", video_codec_override="h264_nvenc"
    )
    assert h264_w == 4096 and h264_h == 1152

    # H.264-only GPU config keeps offline eye height capped at 1080 (3840x1080 SBS)
    c5090_h264 = _caps("NVIDIA GeForce RTX 5090 (H264 only)", 24.0, (12, 0), False, True)
    monkeypatch.setattr("spatial_3d_server.config.detect_gpu_capabilities", lambda _bin: c5090_h264)
    cfg_h264 = ServerConfig(cache_dir=tmp_path / "cache_h264", gpu_profile="ultra")
    assert cfg_h264.offline_video_codec == "h264_nvenc"
    assert cfg_h264.offline_max_eye_height == 1080
    assert cfg_h264.offline_max_sbs_width == 4096
    assert Spatial3DEngine(cfg_h264).resolve_output_dimensions(
        3840, 2160, "sbs", "quality", render_profile="offline"
    ) == (1920, 1080, 3840, 1080)
    monkeypatch.setattr("spatial_3d_server.config.detect_gpu_capabilities", lambda _bin: c5090)

    # Adaptive bitrates scale above 3840x1080 while keeping 1080p baseline & explicit overrides intact.
    assert resolve_video_bitrates(3840, 1080, 30.0, base_bitrate="28M", base_maxrate="42M", base_bufsize="56M") == (
        "28M", "42M", "56M"
    )
    assert resolve_video_bitrates(5120, 1440, 30.0, base_bitrate="28M", base_maxrate="42M", base_bufsize="56M") == (
        "44M", "66M", "88M"
    )
    assert resolve_video_bitrates(5120, 1440, 60.0, base_bitrate="28M", base_maxrate="42M", base_bufsize="56M") == (
        "60M", "90M", "120M"
    )

    enc_1440_30 = ProgressiveHlsEncoder(
        config=cfg, output_dir=tmp_path / "hls30", width=5120, height=1440, fps=30.0, fps_rational="30/1",
        source_audio_path=None, has_audio=False, video_codec="hevc_nvenc",
    )
    cmd30 = enc_1440_30._build_command()
    assert cmd30[cmd30.index("-b:v") + 1] == "44M"
    assert cmd30[cmd30.index("-maxrate") + 1] == "66M"
    assert cmd30[cmd30.index("-bufsize") + 1] == "88M"

    enc_1440_60 = ProgressiveHlsEncoder(
        config=cfg, output_dir=tmp_path / "hls60", width=5120, height=1440, fps=60.0, fps_rational="60/1",
        source_audio_path=None, has_audio=False, video_codec="hevc_nvenc",
    )
    cmd60 = enc_1440_60._build_command()
    assert cmd60[cmd60.index("-b:v") + 1] == "60M"
    assert cmd60[cmd60.index("-maxrate") + 1] == "90M"

    cfg_pinned = ServerConfig(
        cache_dir=tmp_path / "cache_pin", gpu_profile="ultra",
        video_bitrate="35M", video_maxrate="50M", video_bufsize="70M",
    )
    enc_pin = ProgressiveHlsEncoder(
        config=cfg_pinned, output_dir=tmp_path / "hlspin", width=5120, height=1440, fps=60.0, fps_rational="60/1",
        source_audio_path=None, has_audio=False, video_codec="hevc_nvenc",
    )
    cmd_pin = enc_pin._build_command()
    assert cmd_pin[cmd_pin.index("-b:v") + 1] == "35M"
    assert cmd_pin[cmd_pin.index("-maxrate") + 1] == "50M"


def test_job_manager_render_profile_immutability_and_reuse(tmp_path: Path, monkeypatch: pytest.MonkeyPatch):
    c5090 = _caps("NVIDIA GeForce RTX 5090 D v2", 24.0, (12, 0), True, True)
    monkeypatch.setattr("spatial_3d_server.config.detect_gpu_capabilities", lambda _bin: c5090)
    cfg = ServerConfig(
        cache_dir=tmp_path / "cache", samples_dir=tmp_path / "samples",
        gpu_profile="ultra", video_codec="libx264", allow_software_for_tests=True,
    )
    clip_a = tmp_path / "movie_a.mp4"
    clip_b = tmp_path / "movie_b.mp4"
    for p in (clip_a, clip_b):
        subprocess.run(
            [
                cfg.ffmpeg_bin, "-y", "-v", "error", "-f", "lavfi",
                "-i", "testsrc2=size=320x180:rate=30:duration=2",
                "-c:v", "libx264", "-pix_fmt", "yuv420p", str(p),
            ],
            check=True,
        )

    seen_profiles: list[tuple[str, str]] = []

    class RecordingEngine:
        gpu_name = "RTX 5090"
        gpu_profile_label = "Tier 1 · Ultra"
        pipeline_description = "test"

        def resolve_output_dimensions(
            self, src_w, src_h, stereo_mode, quality_preset="quality", is_native_3d=False, render_profile="realtime"
        ):
            if render_profile == "offline" and quality_preset == "quality":
                return 2560, 1440, 5120, 1440
            return 1920, 1080, 3840, 1080

        def convert_to_hls(self, media, job_dir, stereo_mode, render_profile="realtime", **kwargs):
            seen_profiles.append((media.local_path.name, render_profile))
            (job_dir / "seg_00000.ts").write_bytes(b"ts")
            (job_dir / "index.m3u8").write_text("#EXTM3U\n#EXTINF:2.0,\nseg_00000.ts\n#EXT-X-ENDLIST\n", encoding="utf-8")
            out_w, out_h = (5120, 1440) if render_profile == "offline" else (3840, 1080)
            return ProgressSnapshot(
                frames_processed=60, total_frames=60, elapsed_seconds=0.5,
                processing_fps=120.0, realtime_factor=4.0,
                hls=HlsPlaylistProgress(exists=True, segments_count=1, buffered_seconds=2.0, ended=True),
                scene_cuts_detected=0, depth_model="VDA_S", stereo_method="mlbw_l2s",
                video_codec="hevc_nvenc", output_fps=30.0, out_width=out_w, out_height=out_h,
            )

    mgr = SpatialJobManager(config=cfg, engine=RecordingEngine())
    try:
        # 1. Offline full-cache job gets render_profile="offline" and 5120x1440
        off_a = mgr.create_job(CreateJobRequest(source="local", uri=str(clip_a), mode="full"))
        assert off_a.render_profile == "offline"
        assert (off_a.width, off_a.height) == (5120, 1440)
        assert mgr._jobs[off_a.id].done_event.wait(timeout=10.0)

        # 2. Focusing an offline job must NOT mutate its render_profile to realtime
        focused = mgr.focus_job(off_a.id)
        assert focused is not None and focused.mode == "priority" and focused.render_profile == "offline"

        # 3. Quest realtime request (focus=True, render_profile=None) reuses existing offline cache
        reused = mgr.create_job(CreateJobRequest(source="local", uri=str(clip_a), focus=True))
        assert reused.id == off_a.id
        assert reused.render_profile == "offline"

        # 4. Realtime job on clip_b keeps render_profile="realtime" even after being unfocused to mode="full"
        rt_b = mgr.create_job(CreateJobRequest(source="local", uri=str(clip_b), focus=True))
        assert rt_b.render_profile == "realtime"
        assert (rt_b.width, rt_b.height) == (3840, 1080)
        assert mgr._jobs[rt_b.id].done_event.wait(timeout=10.0)

        mgr.focus_job(off_a.id)
        unfocused_b = mgr.get_item(rt_b.id)
        assert unfocused_b is not None and unfocused_b.mode == "full" and unfocused_b.render_profile == "realtime"

        # 5. Explicit offline submit on clip_b creates a new offline 1440p cache and find_job_by_uri prefers it
        off_b = mgr.create_job(CreateJobRequest(source="local", uri=str(clip_b), mode="full", render_profile="offline"))
        assert off_b.id != rt_b.id
        assert off_b.render_profile == "offline"
        assert (off_b.width, off_b.height) == (5120, 1440)
        assert mgr._jobs[off_b.id].done_event.wait(timeout=10.0)

        # 6. Explicit realtime request must NOT reuse an offline-only job
        explicit_rt_a = mgr.create_job(
            CreateJobRequest(source="local", uri=str(clip_a), focus=True, render_profile="realtime")
        )
        assert explicit_rt_a.id != off_a.id
        assert explicit_rt_a.render_profile == "realtime"
        assert mgr._jobs[explicit_rt_a.id].done_event.wait(timeout=10.0)

        found_b = mgr.find_job_by_uri(str(clip_b))
        assert found_b is not None and found_b.id == off_b.id
        pico_req = CreateJobRequest(source="local", uri=str(clip_b), mode="full", output_profile="pico_space_pro")
        assert mgr.find_job_by_uri(str(clip_b), output_profile="pico_space_pro") is None
        pico = mgr.create_job(pico_req)
        assert pico.id not in {rt_b.id, off_b.id} and pico.output_profile == "pico_space_pro"
        assert mgr._jobs[pico.id].done_event.wait(timeout=10.0)
        assert mgr.create_job(pico_req).id == pico.id
        assert mgr.find_job_by_uri(str(clip_b)).id == off_b.id
        assert mgr.find_job_by_uri(str(clip_b), output_profile="pico_space_pro").id == pico.id
        live_req = pico_req.model_copy(update={"render_profile": "realtime", "focus": True})
        pico_live = mgr.create_job(live_req)
        assert pico_live.id not in {rt_b.id, off_b.id, pico.id}
        assert mgr._jobs[pico_live.id].done_event.wait(timeout=10.0)
        assert mgr.create_job(live_req).id == pico_live.id
        assert mgr.create_job(pico_req).id == pico.id
        assert mgr.find_job_by_uri(str(clip_b), output_profile="pico_space_pro").id == pico.id
        with mgr._lock:
            mgr._jobs[pico.id].item.status = "ready_partial"
            mgr._jobs[pico_live.id].item.status = "ready_partial"
        assert mgr.find_job_by_uri(str(clip_b), output_profile="pico_space_pro").id == pico_live.id
        assert mgr.find_job_by_uri(str(clip_b)).id == off_b.id
        with mgr._lock:
            mgr._jobs[pico.id].item.status = "ready_full"
            mgr._jobs[pico_live.id].item.status = "ready_full"
        assert ("movie_a.mp4", "offline") in seen_profiles
        assert ("movie_a.mp4", "realtime") in seen_profiles
        assert ("movie_b.mp4", "realtime") in seen_profiles
        assert ("movie_b.mp4", "offline") in seen_profiles
    finally:
        mgr.shutdown()


def test_resumed_offline_oom_preserves_dimensions_and_discarded_retry_preserves_live_meta(
    tmp_path: Path, monkeypatch: pytest.MonkeyPatch
):
    c5090 = _caps("NVIDIA GeForce RTX 5090 D v2", 24.0, (12, 0), True, True)
    monkeypatch.setattr("spatial_3d_server.config.detect_gpu_capabilities", lambda _bin: c5090)
    cfg = ServerConfig(
        cache_dir=tmp_path / "cache",
        gpu_profile="ultra",
        video_codec="libx264",
        allow_software_for_tests=True,
        oom_max_retries=2,
    )
    eng = Spatial3DEngine(cfg)
    monkeypatch.setattr(eng, "_ensure_runtime_ready", lambda: None)

    media_4k = ResolvedMedia(
        source="local", uri="4k.mp4", local_path=tmp_path / "4k.mp4", title="4K",
        duration_seconds=20.0, width=3840, height=2160, fps=30.0, fps_rational="30/1", has_audio=False,
    )

    # Case 1: Resumed offline 1440p job hits OOM -> retries with preserved 1440p height & lower batch/depth
    resume_plans: list[RuntimeRenderPlan] = []

    def fake_resume_once(**kwargs):
        p: RuntimeRenderPlan = kwargs["plan"]
        resume_plans.append(p)
        if len(resume_plans) == 1:
            raise RuntimeError("CUDA out of memory while resuming 1440p")
        return ProgressSnapshot(
            frames_processed=300, total_frames=300, elapsed_seconds=2.0, processing_fps=150.0,
            realtime_factor=5.0,
            hls=HlsPlaylistProgress(exists=True, segments_count=10, buffered_seconds=10.0, ended=True),
            scene_cuts_detected=0, depth_model=p.depth_model, stereo_method=p.stereo_method,
            video_codec=p.video_codec, output_fps=p.output_fps, out_width=5120, out_height=1440,
        )

    monkeypatch.setattr(eng, "_convert_to_hls_once", fake_resume_once)
    resume_dir = tmp_path / "resume_oom"
    resume_dir.mkdir()
    snap = eng.convert_to_hls(
        media_4k, resume_dir, "sbs", quality_preset="quality", start_seconds=10.0, render_profile="offline"
    )
    assert len(resume_plans) == 2
    assert resume_plans[0].max_eye_height == 1440 and resume_plans[1].max_eye_height == 1440
    assert resume_plans[1].batch_size < resume_plans[0].batch_size
    assert snap.out_width == 5120 and snap.out_height == 1440

    # Case 2: Discarded OOM retry (preempted before catching up) must NOT overwrite live metadata/dimensions
    import threading

    preempt = threading.Event()
    live_dir = tmp_path / "live_discard"
    live_dir.mkdir()
    progress_events: list[ProgressSnapshot] = []
    attempt_idx = 0

    def fake_discard_once(**kwargs):
        nonlocal attempt_idx
        attempt_idx += 1
        out_dir: Path = kwargs["job_dir"]
        p: RuntimeRenderPlan = kwargs["plan"]
        if attempt_idx == 1:
            (out_dir / "seg_00000.ts").write_bytes(b"live-1440-0")
            (out_dir / "seg_00001.ts").write_bytes(b"live-1440-1")
            (out_dir / "index.m3u8").write_text(
                "#EXTM3U\n#EXTINF:2.0,\nseg_00000.ts\n#EXTINF:2.0,\nseg_00001.ts\n", encoding="utf-8"
            )
            raise RuntimeError("CUDA out of memory after 4s")
        # Attempt 2 (1080p) only writes 2s (< 4s live floor) before preemption
        (out_dir / "seg_r1_00000.ts").write_bytes(b"retry-1080-0")
        (out_dir / "index.m3u8").write_text("#EXTM3U\n#EXTINF:2.0,\nseg_r1_00000.ts\n", encoding="utf-8")
        preempt.set()
        return ProgressSnapshot(
            frames_processed=60, total_frames=600, elapsed_seconds=1.0, processing_fps=60.0,
            realtime_factor=2.0,
            hls=HlsPlaylistProgress(exists=True, segments_count=1, buffered_seconds=2.0, ended=False),
            scene_cuts_detected=0, depth_model=p.depth_model, stereo_method=p.stereo_method,
            video_codec=p.video_codec, output_fps=p.output_fps, out_width=3840, out_height=1080,
        )

    monkeypatch.setattr(eng, "_convert_to_hls_once", fake_discard_once)
    discarded = eng.convert_to_hls(
        media_4k, live_dir, "sbs", quality_preset="quality", preempt_event=preempt,
        on_progress=progress_events.append, render_profile="offline",
    )
    assert discarded.out_width == 0 and discarded.out_height == 0
    assert discarded.video_codec == ""
    assert progress_events == []
    assert "seg_00001.ts" in (live_dir / "index.m3u8").read_text(encoding="utf-8")


def test_integer_decimation_frame_cadence_is_uniform(tmp_path: Path):
    cfg = ServerConfig(cache_dir=tmp_path, gpu_profile="balanced", video_codec="libx264", allow_software_for_tests=True)
    # Build 1s 60fps clip with unique per-frame luminance values 0, 4, 8, ..., 236
    raw = np.zeros((60, 64, 64, 3), dtype=np.uint8)
    for i in range(60):
        raw[i, :, :, :] = i * 4
    src = tmp_path / "num60.mp4"
    subprocess.run(
        [
            cfg.ffmpeg_bin,
            "-y",
            "-v",
            "error",
            "-f",
            "rawvideo",
            "-pix_fmt",
            "rgb24",
            "-s",
            "64x64",
            "-r",
            "60/1",
            "-i",
            "pipe:0",
            "-c:v",
            "libx264",
            "-crf",
            "0",
            "-pix_fmt",
            "yuv444p",
            str(src),
        ],
        input=raw.tobytes(),
        check=True,
    )
    vf = "fps=60/1,framestep=2,setpts=N/((30/1)*TB)"
    out = subprocess.check_output(
        [
            cfg.ffmpeg_bin,
            "-v",
            "error",
            "-i",
            str(src),
            "-fps_mode",
            "cfr",
            "-r",
            "30/1",
            "-vf",
            vf,
            "-pix_fmt",
            "rgb24",
            "-f",
            "rawvideo",
            "pipe:1",
        ]
    )
    arr = np.frombuffer(out, dtype=np.uint8).reshape(-1, 64, 64, 3)
    picked = [int(round(f.mean() / 4.0)) for f in arr]
    assert picked == list(range(0, 60, 2))


def test_oom_plan_degradation_first_load_and_live_hls_preservation(tmp_path: Path, monkeypatch: pytest.MonkeyPatch):
    plan = RuntimeRenderPlan(
        depth_model="VDA_S",
        depth_resolution=448,
        depth_aa=True,
        ema_buffer_size=12,
        stereo_method="mlbw_l2",
        batch_size=8,
        max_eye_height=1080,
        output_fps=30.0,
        output_fps_rational="30/1",
        fps_decimation=1,
        video_codec="hevc_nvenc",
    )
    step1 = plan.degrade_for_oom()
    assert step1 is not None
    assert step1.batch_size == 4
    assert step1.depth_resolution == 392
    assert step1.stereo_method == "mlbw_l2s"

    cur = step1
    while (nxt := cur.degrade_for_oom()) is not None:
        cur = nxt
    assert cur.batch_size == 1
    assert cur.depth_resolution == 280
    assert cur.stereo_method == "row_flow_v3_sym"
    assert cur.depth_aa is False
    assert cur.max_eye_height == 540
    assert cur.depth_model == "Any_V2_S"
    assert is_cuda_oom_error(RuntimeError("CUDA out of memory. Tried to allocate 2.00 GiB"))
    assert not is_cuda_oom_error(RuntimeError("unrelated failure"))

    # Case A: mid-stream OOM AFTER segments were already published -> live index.m3u8 & seg_00000.ts stay intact!
    cfg = ServerConfig(cache_dir=tmp_path, gpu_profile="ultra", video_codec="libx264", allow_software_for_tests=True, oom_max_retries=2)
    eng = Spatial3DEngine(cfg)
    monkeypatch.setattr(eng, "_ensure_runtime_ready", lambda: None)

    job_dir = tmp_path / "job_live_oom"
    job_dir.mkdir(parents=True)
    seen_calls: list[tuple[RuntimeRenderPlan, Path, str]] = []

    def fake_once_midstream(**kwargs):
        p: RuntimeRenderPlan = kwargs["plan"]
        out_dir: Path = kwargs["job_dir"]
        prefix: str = kwargs["segment_prefix"]
        seen_calls.append((p, out_dir, prefix))
        if len(seen_calls) == 1:
            # Simulate 4s of HLS already published to job_dir before OOM strikes
            (out_dir / "seg_00000.ts").write_bytes(b"live-seg-0")
            (out_dir / "seg_00001.ts").write_bytes(b"live-seg-1")
            (out_dir / "index.m3u8").write_text(
                "#EXTM3U\n#EXTINF:2.0,\nseg_00000.ts\n#EXTINF:2.0,\nseg_00001.ts\n", encoding="utf-8"
            )
            raise RuntimeError("CUDA out of memory while allocating workspace")

        # During retry attempt 2, live playlist & original segments MUST still exist!
        assert out_dir != job_dir
        assert prefix == "seg_r1"
        assert (job_dir / "index.m3u8").exists()
        assert (job_dir / "seg_00000.ts").exists()
        assert "seg_00000.ts" in (job_dir / "index.m3u8").read_text(encoding="utf-8")

        (out_dir / f"{prefix}_00000.ts").write_bytes(b"retry-seg-0")
        (out_dir / f"{prefix}_00001.ts").write_bytes(b"retry-seg-1")
        (out_dir / f"{prefix}_00002.ts").write_bytes(b"retry-seg-2")
        (out_dir / "index.m3u8").write_text(
            f"#EXTM3U\n#EXTINF:2.0,\n{prefix}_00000.ts\n#EXTINF:2.0,\n{prefix}_00001.ts\n#EXTINF:2.0,\n{prefix}_00002.ts\n#EXT-X-ENDLIST\n",
            encoding="utf-8",
        )
        return ProgressSnapshot(
            frames_processed=180,
            total_frames=180,
            elapsed_seconds=3.0,
            processing_fps=60.0,
            realtime_factor=2.0,
            hls=HlsPlaylistProgress(exists=True, segments_count=3, buffered_seconds=6.0, ended=True),
            scene_cuts_detected=0,
            depth_model=p.depth_model,
            stereo_method=p.stereo_method,
            video_codec=p.video_codec,
            output_fps=p.output_fps,
        )

    monkeypatch.setattr(eng, "_convert_to_hls_once", fake_once_midstream)
    media = ResolvedMedia(
        source="local",
        uri="test.mp4",
        local_path=tmp_path / "test.mp4",
        title="test",
        duration_seconds=6.0,
        width=1920,
        height=1080,
        fps=30.0,
        fps_rational="30/1",
        has_audio=False,
    )
    snap = eng.convert_to_hls(media, job_dir, "sbs", quality_preset="quality")
    assert len(seen_calls) == 2
    assert seen_calls[1][0].batch_size < seen_calls[0][0].batch_size
    assert seen_calls[1][0].depth_resolution < seen_calls[0][0].depth_resolution
    assert snap.frames_processed == 180
    # Final live playlist swapped cleanly to distinct retry segment URLs
    assert "seg_r1_00002.ts" in (job_dir / "index.m3u8").read_text(encoding="utf-8")
    assert (job_dir / "seg_r1_00002.ts").exists()
    assert not (job_dir / "_oom_retry_1").exists()

    # Case B: first-load OOM inside `_get_depth_model` is also caught and degraded by the retry loop
    eng_load = Spatial3DEngine(cfg)
    monkeypatch.setattr(eng_load, "_ensure_runtime_ready", lambda: None)
    eng_load._create_depth_model = object()
    load_attempts: list[tuple[str, int]] = []

    def oom_on_first_load(model_name: str, resolution: int):
        load_attempts.append((model_name, resolution))
        if len(load_attempts) == 1:
            raise RuntimeError("CUDA out of memory while loading model weights")
        raise InterruptedError("reached_degraded_load_ok")

    monkeypatch.setattr(eng_load, "_get_depth_model", oom_on_first_load)
    if not torch.cuda.is_available():
        # The mocked loader throws before any preview work can be scheduled.
        monkeypatch.setattr(torch.cuda, "Stream", lambda **kwargs: None)
    with pytest.raises(InterruptedError, match="reached_degraded_load_ok"):
        eng_load.convert_to_hls(media, tmp_path / "job_first_load_oom", "sbs", quality_preset="quality")
    assert len(load_attempts) == 2
    assert load_attempts[1][1] < load_attempts[0][1]


def test_decimated_job_progress_uses_output_fps(tmp_path: Path):
    cfg = ServerConfig(cache_dir=tmp_path / "cache", samples_dir=tmp_path / "samples", video_codec="libx264", allow_software_for_tests=True)
    src = tmp_path / "clip60.mp4"
    subprocess.run(
        [
            cfg.ffmpeg_bin,
            "-y",
            "-v",
            "error",
            "-f",
            "lavfi",
            "-i",
            "testsrc2=size=160x96:rate=60:duration=4",
            "-c:v",
            "libx264",
            str(src),
        ],
        check=True,
    )

    observed_progress: list[tuple[float, int]] = []

    class DecimatingFakeEngine:
        gpu_name = "test"
        gpu_profile_label = "Tier 2 · Balanced"
        pipeline_description = "test"

        def resolve_output_dimensions(self, src_w, src_h, stereo_mode, quality_preset="quality", is_native_3d=False):
            return src_w, src_h, src_w * 2, src_h

        def convert_to_hls(self, media, job_dir, stereo_mode, on_progress=None, **kwargs):
            # 4s source @ 60fps -> decimated to 30fps => 120 total output frames; emit 60 frames = 50%
            playlist = job_dir / "index.m3u8"
            (job_dir / "seg_0.ts").write_bytes(b"first")
            playlist.write_text("#EXTM3U\n#EXTINF:2.0,\nseg_0.ts\n")
            mid = ProgressSnapshot(
                frames_processed=60,
                total_frames=120,
                elapsed_seconds=1.0,
                processing_fps=60.0,
                realtime_factor=2.0,
                hls=HlsPlaylistProgress(exists=True, segments_count=1, buffered_seconds=2.0, ended=False),
                scene_cuts_detected=0,
                depth_model="VDA_S",
                stereo_method="row_flow_v3_sym",
                video_codec="libx264",
                output_fps=30.0,
            )
            if on_progress is not None:
                on_progress(mid)
            item_mid = mgr.get_item(job_dir.name)
            metrics_mid = mgr.get_metrics(job_dir.name)
            observed_progress.append((item_mid.progress, metrics_mid.total_frames))
            (job_dir / "seg_1.ts").write_bytes(b"second")
            playlist.write_text(playlist.read_text() + "#EXTINF:2.0,\nseg_1.ts\n#EXT-X-ENDLIST\n")
            return ProgressSnapshot(
                frames_processed=120,
                total_frames=120,
                elapsed_seconds=2.0,
                processing_fps=60.0,
                realtime_factor=2.0,
                hls=HlsPlaylistProgress(exists=True, segments_count=2, buffered_seconds=4.0, ended=True),
                scene_cuts_detected=0,
                depth_model="VDA_S",
                stereo_method="row_flow_v3_sym",
                video_codec="libx264",
                output_fps=30.0,
            )

    mgr = SpatialJobManager(config=cfg, engine=DecimatingFakeEngine())
    try:
        created = mgr.create_job(CreateJobRequest(source="local", uri=str(src), stereo_mode="sbs"))
        rec = mgr._jobs[created.id]
        assert rec.done_event.wait(timeout=10.0)
        assert observed_progress, "Expected midpoint progress callback"
        mid_prog, mid_total = observed_progress[0]
        assert abs(mid_prog - 0.5) < 0.02
        assert mid_total == 120
        item = mgr.get_item(created.id)
        assert item.status == "ready_full" and item.metrics.source_fps == 60
        assert item.metrics.output_fps == 30 and item.metrics.encode_fps == 60
        assert item.effective_stereo_method == "row_flow_v3_sym"
    finally:
        mgr.shutdown()


def test_comfort_and_realtime_gates_catch_regressions_and_layout_ou(tmp_path: Path):
    # Comfort gate: catches stereo collapse (8.06 -> 0.06)
    collapsed = evaluate_comfort_gate(p95_before=8.06, p95_after=0.06, jitter_before=0.5, jitter_after=0.0)
    assert collapsed["passed"] is False
    assert collapsed["disparity_passed"] is False

    # Comfort gate: catches new flicker on zero-jitter baseline (0.0 -> 0.2413)
    zero_base_flicker = evaluate_comfort_gate(p95_before=8.0, p95_after=7.9, jitter_before=0.0, jitter_after=0.2413)
    assert zero_base_flicker["passed"] is False
    assert zero_base_flicker["jitter_passed"] is False

    # Comfort gate: passes realistic healthy output
    healthy = evaluate_comfort_gate(p95_before=16.66, p95_after=16.50, jitter_before=0.648, jitter_after=0.676)
    assert healthy["passed"] is True

    # Realtime gate: 60fps run must NOT falsely mark 30fps tier gate as passed
    rt60 = evaluate_realtime_gate(processing_fps=81.7, ttff_seconds=1.5, source_fps=60.0, output_fps=60.0)
    assert rt60["passed"] is True
    assert rt60["rt_1080p30"]["applicable"] is False
    assert rt60["rt_1080p60"]["passed"] is True

    rt30_slow = evaluate_realtime_gate(processing_fps=45.0, ttff_seconds=1.8, source_fps=30.0, min_rt_30=2.0)
    assert rt30_slow["passed"] is False
    assert rt30_slow["rt_1080p30"]["passed"] is False

    high_ttff = evaluate_realtime_gate(processing_fps=80.0, ttff_seconds=3.5, source_fps=30.0, min_rt_30=2.0, max_ttff=3.0)
    assert high_ttff["passed"] is False
    assert high_ttff["ttff_seconds"]["passed"] is False

    # OU layout comfort measurement: vertical stacked eyes with textured shifted bars
    cfg = ServerConfig(cache_dir=tmp_path, video_codec="libx264", allow_software_for_tests=True)
    rng = np.random.default_rng(42)
    eye_h, eye_w = 180, 320
    left = rng.integers(30, 220, size=(eye_h, eye_w, 3), dtype=np.uint8)
    right = np.roll(left, shift=-6, axis=1)
    ou_frame = np.vstack([left, right])
    ou_raw = np.repeat(ou_frame[None], 4, axis=0)
    ou_mp4 = tmp_path / "ou.mp4"
    subprocess.run(
        [
            cfg.ffmpeg_bin,
            "-y",
            "-v",
            "error",
            "-f",
            "rawvideo",
            "-pix_fmt",
            "rgb24",
            "-s",
            f"{eye_w}x{eye_h * 2}",
            "-r",
            "24/1",
            "-i",
            "pipe:0",
            "-c:v",
            "libx264",
            "-crf",
            "14",
            "-pix_fmt",
            "yuv420p",
            str(ou_mp4),
        ],
        input=ou_raw.tobytes(),
        check=True,
    )
    report = measure_comfort(ou_mp4, ou_mp4, tmp_path / "ou_comfort", cuts=[], sample_width=320, mode="ou")
    assert report["frames"] == 4
    assert report["all"]["p95_before"] is not None and report["all"]["p95_before"] > 3.0


@pytest.fixture
def local_nunif():
    directory = ServerConfig().nunif_dir
    if not directory.is_dir():
        pytest.skip(f"Local nunif directory missing: {directory} (set SPATIAL_NUNIF_DIR)")


@pytest.mark.skipif(not torch.cuda.is_available(), reason="CUDA required for symmetric border & VDA_Stream_S checks")
def test_symmetric_stereo_respects_left_right_screen_border(local_nunif):
    # Single-eye 1920x1080 image with bright vertical markers near left (x=16) and right (x=1903) borders
    rgb = torch.zeros((1, 3, 1080, 1920), device="cuda:0", dtype=torch.float32)
    rgb[:, :, :, 14:19] = 1.0
    rgb[:, :, :, 1901:1906] = 1.0
    depth = torch.ones((1, 1, 1080, 1920), device="cuda:0", dtype=torch.float32)

    def measure_edge_disparities(preserve: bool) -> tuple[float, float]:
        cfg = ServerConfig(
            depth_model="VDA_S",
            stereo_method="row_flow_v3_sym",
            fast_stereo_method="row_flow_v3_sym",
            preserve_screen_border=preserve,
        )
        eng = Spatial3DEngine(cfg)
        eng._ensure_runtime_ready()
        with torch.inference_mode():
            left, right, _ = eng._synthesize_batch(rgb, depth, "sbs", 2.0, 0.5, stereo_method="row_flow_v3_sym")

        def edge_disp(sl: slice) -> float:
            row_l = left[0, 0, 540, sl].cpu().numpy()
            row_r = right[0, 0, 540, sl].cpu().numpy()
            xs = np.arange(len(row_l), dtype=np.float64)
            xl = float((xs * row_l).sum() / max(row_l.sum(), 1e-6))
            xr = float((xs * row_r).sum() / max(row_r.sum(), 1e-6))
            return abs(xl - xr)

        return edge_disp(slice(0, 80)), edge_disp(slice(1840, 1920))

    left_raw, right_raw = measure_edge_disparities(False)
    left_prot, right_prot = measure_edge_disparities(True)
    assert left_raw > 12.0 and right_raw > 12.0
    assert left_prot < left_raw * 0.65
    assert right_prot < right_raw * 0.65


@pytest.mark.skipif(not torch.cuda.is_available(), reason="CUDA required for VDA_Stream_S batched check")
def test_vda_stream_batched_dinov2_matches_sequential(local_nunif):
    cfg = ServerConfig(
        depth_model="VDA_Stream_S",
        fast_depth_model="VDA_Stream_S",
        depth_resolution=280,
        fast_depth_resolution=280,
        stereo_method="row_flow_v3_sym",
        fast_stereo_method="row_flow_v3_sym",
    )
    eng = Spatial3DEngine(cfg)
    eng.ensure_loaded()
    dm = eng._depth_model
    gen = torch.Generator(device="cuda:0").manual_seed(123)
    frames = torch.rand((4, 3, 280, 490), device="cuda:0", generator=gen)

    with torch.inference_mode():
        dm.reset()
        seq = torch.cat(
            [dm.infer(frames[i : i + 1], enable_amp=True, edge_dilation=2, depth_aa=False) for i in range(4)],
            dim=0,
        )
        dm.reset()
        batched = eng._infer_depth_chunk(dm, frames, enable_amp=True, edge_dilation=2, depth_aa=False)

    assert batched.shape == seq.shape
    corr = torch.corrcoef(torch.stack([seq.flatten(), batched.flatten()]))[0, 1].item()
    assert corr > 0.999
