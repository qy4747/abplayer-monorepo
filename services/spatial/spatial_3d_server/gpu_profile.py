"""Automatic GPU tier profiling, NVENC capability probing, and adaptive runtime policies."""
from __future__ import annotations

import functools
import logging
import math
import subprocess
from dataclasses import dataclass
from fractions import Fraction
from typing import Literal

import torch

logger = logging.getLogger(__name__)

GpuTier = Literal["ultra", "balanced", "lite"]
GpuProfileMode = Literal["auto", "ultra", "balanced", "lite"]

DEPTH_RESOLUTION_LADDER: tuple[int, ...] = (518, 448, 392, 336, 280)
STEREO_METHOD_LADDER: tuple[str, ...] = ("mlbw_l4", "mlbw_l2", "mlbw_l2s", "row_flow_v3", "row_flow_v3_sym")
EYE_HEIGHT_LADDER: tuple[int, ...] = (2160, 1440, 1080, 900, 720, 540)

DEFAULT_REALTIME_MAX_SBS_WIDTH = 3840
DEFAULT_OFFLINE_MAX_SBS_WIDTH = 5120
H264_MAX_DIM = 4096
HEVC_MAX_DIM = 8192
_BITRATE_REF_PIXELS = 3840 * 1080  # 1080p Full-SBS reference area
_MAX_AUTO_VIDEO_BITRATE_MBPS = 90


@dataclass(frozen=True, slots=True)
class GpuCapabilities:
    cuda_available: bool
    name: str
    vram_gib: float
    compute_capability: tuple[int, int]
    nvenc_hevc: bool
    nvenc_h264: bool


@dataclass(frozen=True, slots=True)
class GpuProfile:
    tier: GpuTier
    label: str
    depth_model: str
    fast_depth_model: str
    depth_resolution: int
    fast_depth_resolution: int
    depth_aa: bool
    fast_depth_aa: bool
    ema_buffer_size: int
    fast_ema_buffer_size: int
    stereo_method: str
    fast_stereo_method: str
    max_eye_height: int
    fast_max_eye_height: int
    realtime_max_sbs_width: int
    offline_max_eye_height: int
    offline_fast_max_eye_height: int
    offline_max_sbs_width: int
    offline_max_fps: float
    stereo_batch_size: int
    video_codec: str
    nvenc_preset: str
    cudnn_benchmark: bool
    supports_60fps_mlbw: bool
    supports_60fps_rowflow: bool
    max_realtime_fps: float
    decoder_host_slots: int


@dataclass(frozen=True, slots=True)
class AdaptiveJobDecision:
    stereo_method: str
    output_fps: float
    output_fps_rational: str
    fps_decimation: int
    reason: str | None = None


@functools.lru_cache(maxsize=16)
def probe_ffmpeg_encoders(ffmpeg_bin: str) -> frozenset[str]:
    """Return the set of available video encoder names reported by FFmpeg."""
    try:
        out = subprocess.check_output(
            [ffmpeg_bin, "-hide_banner", "-encoders"],
            stderr=subprocess.DEVNULL,
            text=True,
            timeout=5.0,
        )
    except Exception as exc:
        logger.debug("FFmpeg encoder query failed for %s: %s", ffmpeg_bin, exc)
        return frozenset()

    found: set[str] = set()
    for line in out.splitlines():
        parts = line.split()
        if len(parts) >= 2 and parts[0].startswith("V"):
            found.add(parts[1].strip())
    return frozenset(found)


@functools.lru_cache(maxsize=32)
def _probe_nvenc_encoder_works(ffmpeg_bin: str, codec: str) -> bool:
    """Verify NVENC codec actually initializes on this GPU/driver via a tiny 1-frame encode."""
    encoders = probe_ffmpeg_encoders(ffmpeg_bin)
    if encoders and codec not in encoders:
        return False
    cmd = [
        ffmpeg_bin,
        "-hide_banner",
        "-loglevel",
        "error",
        "-f",
        "lavfi",
        "-i",
        "color=c=black:s=256x144:r=30:d=0.04",
        "-frames:v",
        "1",
        "-c:v",
        codec,
        "-preset",
        "p4",
        "-pix_fmt",
        "yuv420p",
        "-f",
        "null",
        "-",
    ]
    try:
        res = subprocess.run(cmd, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=8.0, check=False)
        return res.returncode == 0
    except Exception:
        return False


@functools.lru_cache(maxsize=8)
def detect_gpu_capabilities(ffmpeg_bin: str) -> GpuCapabilities:
    """Detect local CUDA GPU specs and working NVENC codecs (cached per process)."""
    try:
        props = torch.cuda.get_device_properties(0) if torch.cuda.is_available() else None
    except (RuntimeError, AssertionError, OSError) as exc:
        logger.warning("CUDA unavailable: %s", exc)
        props = None
    if props is None:
        return GpuCapabilities(
            cuda_available=False,
            name="CPU (CUDA unavailable)",
            vram_gib=0.0,
            compute_capability=(0, 0),
            nvenc_hevc=False,
            nvenc_h264=False,
        )

    vram_gib = round(props.total_memory / float(1024**3), 2)
    cc = (int(props.major), int(props.minor))
    nvenc_hevc = _probe_nvenc_encoder_works(ffmpeg_bin, "hevc_nvenc")
    nvenc_h264 = _probe_nvenc_encoder_works(ffmpeg_bin, "h264_nvenc")
    return GpuCapabilities(
        cuda_available=True,
        name=props.name,
        vram_gib=vram_gib,
        compute_capability=cc,
        nvenc_hevc=nvenc_hevc,
        nvenc_h264=nvenc_h264,
    )


def resolve_video_codec(requested: str, caps: GpuCapabilities, ffmpeg_bin: str, *,
                        allow_software_for_tests: bool = False) -> str:
    """An empty codec disables conversion. Test encodes require explicit injection."""
    req = (requested or "auto").strip().lower()
    if allow_software_for_tests and req == "libx264":
        return req
    if caps.cuda_available:
        if req == "h264_nvenc" and caps.nvenc_h264:
            return "h264_nvenc"
        if caps.nvenc_hevc:
            return "hevc_nvenc"
        if caps.nvenc_h264:
            return "h264_nvenc"
    return "libx264" if allow_software_for_tests else ""


def classify_gpu_tier(caps: GpuCapabilities) -> GpuTier:
    """Classify GPU into Tier 1 (ultra), Tier 2 (balanced), or Tier 3 (lite)."""
    if not caps.cuda_available:
        return "lite"
    # 16 GB nominal GPUs report ~15.5-15.9 GiB in CUDA; SM 8.0+ covers Ampere/Ada/Blackwell
    if caps.vram_gib >= 15.0 and caps.compute_capability >= (8, 0):
        return "ultra"
    # 8-12 GB mainstream cards (RTX 3060/3070/4060/4070/2080 etc.)
    if caps.vram_gib >= 7.5 and caps.compute_capability >= (7, 5):
        return "balanced"
    return "lite"


def build_gpu_profile(
    mode: str,
    caps: GpuCapabilities,
    ffmpeg_bin: str,
) -> GpuProfile:
    """Build hardware-tuned pipeline defaults for `auto`, `ultra`, `balanced`, or `lite`."""
    normalized = (mode or "auto").strip().lower()
    if normalized not in {"auto", "ultra", "balanced", "lite"}:
        logger.warning("Unknown SPATIAL_GPU_PROFILE=%r; falling back to auto", mode)
        normalized = "auto"

    tier: GpuTier = classify_gpu_tier(caps) if normalized == "auto" else normalized  # type: ignore[assignment]
    codec = resolve_video_codec("auto", caps, ffmpeg_bin)

    if tier == "ultra":
        # Tier 1: RTX 4080/4090/5080/5090 (>=16GB).
        # Verified on RTX 5090 D v2:
        # - quality: VDA_S 392p + mlbw_l2s (B=1) -> ~60+ fps (2.0x 1080p30), SSIM 0.9844, jitter 0.669
        # - fast / 60fps: VDA_S 392p + row_flow_v3_sym (B=1) -> ~88 fps (1.45x 1080p60), SSIM 0.9830, jitter 0.665
        return GpuProfile(
            tier="ultra",
            label="Tier 1 · Ultra",
            depth_model="VDA_S",
            fast_depth_model="VDA_S",
            depth_resolution=392,
            fast_depth_resolution=392,
            depth_aa=True,
            fast_depth_aa=True,
            ema_buffer_size=12,
            fast_ema_buffer_size=8,
            stereo_method="mlbw_l2s",
            fast_stereo_method="row_flow_v3_sym",
            max_eye_height=1080,
            fast_max_eye_height=1080,
            realtime_max_sbs_width=DEFAULT_REALTIME_MAX_SBS_WIDTH,
            offline_max_eye_height=1080 if codec == "h264_nvenc" else 1440,
            offline_fast_max_eye_height=1080,
            offline_max_sbs_width=H264_MAX_DIM if codec == "h264_nvenc" else DEFAULT_OFFLINE_MAX_SBS_WIDTH,
            offline_max_fps=60.0,
            stereo_batch_size=8,
            video_codec=codec,
            nvenc_preset="p4",
            cudnn_benchmark=True,
            supports_60fps_mlbw=False,
            supports_60fps_rowflow=True,
            max_realtime_fps=60.0,
            decoder_host_slots=12,
        )

    if tier == "balanced":
        # Tier 2: RTX 3060/3070/4060/4070 (8-12GB). Target: solid 1080p30 realtime without VRAM spikes.
        return GpuProfile(
            tier="balanced",
            label="Tier 2 · Balanced",
            depth_model="VDA_S",
            fast_depth_model="VDA_S",
            depth_resolution=336,
            fast_depth_resolution=336,
            depth_aa=True,
            fast_depth_aa=True,
            ema_buffer_size=12,
            fast_ema_buffer_size=8,
            stereo_method="mlbw_l2s",
            fast_stereo_method="row_flow_v3_sym",
            max_eye_height=1080,
            fast_max_eye_height=900,
            realtime_max_sbs_width=DEFAULT_REALTIME_MAX_SBS_WIDTH,
            offline_max_eye_height=1080,
            offline_fast_max_eye_height=1080,
            offline_max_sbs_width=DEFAULT_REALTIME_MAX_SBS_WIDTH,
            offline_max_fps=60.0,
            stereo_batch_size=4,
            video_codec=codec,
            nvenc_preset="p4",
            cudnn_benchmark=True,
            supports_60fps_mlbw=False,
            supports_60fps_rowflow=False,
            max_realtime_fps=35.0,
            decoder_host_slots=8,
        )

    # Tier 3: Entry / Weak GPU (<8GB VRAM, GTX 1660 / RTX 2060 / 6GB laptop / CPU fallback).
    # Prefer VDA_Stream_S for 6GB cards (lower peak VRAM than 32-frame window) and Any_V2_S for <6GB cards.
    low_vram = caps.cuda_available and caps.vram_gib < 5.5
    depth_model = "Any_V2_S" if low_vram else "VDA_Stream_S"
    lite_codec = resolve_video_codec("h264_nvenc" if caps.nvenc_h264 else "auto", caps, ffmpeg_bin)
    return GpuProfile(
        tier="lite",
        label="Tier 3 · Lite",
        depth_model=depth_model,
        fast_depth_model=depth_model,
        depth_resolution=280 if low_vram else 336,
        fast_depth_resolution=280,
        depth_aa=not low_vram,
        fast_depth_aa=False,
        ema_buffer_size=8,
        fast_ema_buffer_size=6,
        stereo_method="row_flow_v3_sym",
        fast_stereo_method="row_flow_v3_sym",
        max_eye_height=720 if low_vram else 900,
        fast_max_eye_height=720,
        realtime_max_sbs_width=DEFAULT_REALTIME_MAX_SBS_WIDTH,
        offline_max_eye_height=720 if low_vram else 900,
        offline_fast_max_eye_height=720,
        offline_max_sbs_width=DEFAULT_REALTIME_MAX_SBS_WIDTH,
        offline_max_fps=60.0,
        stereo_batch_size=1 if low_vram else 2,
        video_codec=lite_codec,
        nvenc_preset="p4",
        cudnn_benchmark=True,
        supports_60fps_mlbw=False,
        supports_60fps_rowflow=False,
        max_realtime_fps=30.0,
        decoder_host_slots=6,
    )


def _divide_fps_rational(fps_rational: str, divisor: int, fallback_fps: float) -> tuple[float, str]:
    """Divide rational FPS string by an integer divisor while preserving exact NTSC ratios (e.g. 60000/1001 -> 30000/1001)."""
    if divisor <= 1:
        return fallback_fps, fps_rational
    try:
        frac = Fraction(fps_rational) / divisor
        return round(float(frac), 3), f"{frac.numerator}/{frac.denominator}"
    except Exception:
        out_fps = round(fallback_fps / divisor, 3)
        return out_fps, f"{int(round(out_fps * 1000))}/1000"


def max_codec_dimension(video_codec: str) -> int:
    """Return the hardware encoder's safe maximum single-axis pixel dimension."""
    if (video_codec or "").strip().lower() == "h264_nvenc":
        return H264_MAX_DIM
    return HEVC_MAX_DIM


def _parse_mbps(rate: str) -> float | None:
    text = (rate or "").strip().lower()
    if not text:
        return None
    try:
        if text.endswith("m"):
            val = float(text[:-1])
        elif text.endswith("k"):
            val = float(text[:-1]) / 1000.0
        else:
            val = float(text) / 1_000_000.0
    except ValueError:
        return None
    return val if val > 0.0 else None


def resolve_video_bitrates(
    width: int,
    height: int,
    fps: float,
    *,
    base_bitrate: str,
    base_maxrate: str,
    base_bufsize: str,
    auto_scale: bool = True,
    max_auto_mbps: int = _MAX_AUTO_VIDEO_BITRATE_MBPS,
) -> tuple[str, str, str]:
    """Scale NVENC VBR target/peak bitrates above 3840x1080 (1080p Full-SBS) when not explicitly pinned."""
    if not auto_scale:
        return base_bitrate, base_maxrate, base_bufsize
    pixels = max(1, int(width) * int(height))
    if pixels <= _BITRATE_REF_PIXELS:
        return base_bitrate, base_maxrate, base_bufsize
    base_mbps = _parse_mbps(base_bitrate)
    if base_mbps is None:
        return base_bitrate, base_maxrate, base_bufsize
    pixel_scale = (pixels / float(_BITRATE_REF_PIXELS)) ** 0.80
    fps_eff = min(max(float(fps or 30.0), 24.0), 60.0)
    fps_scale = 1.0 + max(0.0, (fps_eff - 30.0) / 30.0) * 0.36
    target_mbps = min(
        max_auto_mbps,
        max(int(round(base_mbps)), int(round(base_mbps * pixel_scale * fps_scale))),
    )
    max_mbps = int(round(target_mbps * 1.5))
    buf_mbps = target_mbps * 2
    return f"{target_mbps}M", f"{max_mbps}M", f"{buf_mbps}M"


def plan_adaptive_fps_and_stereo(
    profile: GpuProfile,
    source_fps: float,
    source_fps_rational: str,
    requested_stereo: str,
    *,
    allow_high_fps_adaptation: bool = True,
    offline: bool = False,
) -> AdaptiveJobDecision:
    """Protect realtime playback on high-FPS (>45fps) sources, or preserve quality up to 60fps offline.

    In realtime mode:
    1. First step down heavy MLBW stereo (`mlbw_l2` / `mlbw_l2s`) to `row_flow_v3_sym`.
    2. If the GPU tier still cannot sustain >45fps realtime, apply exact integer decimation (e.g. 60 -> 30fps).

    In offline full-cache mode:
    - Never downgrade neural stereo method for FPS.
    - Preserve native FPS up to `profile.offline_max_fps` (60fps), only integer-decimating >62fps sources.
    """
    if offline:
        cap = profile.offline_max_fps
        if source_fps > cap + 2.0:
            divisor = max(2, math.ceil(source_fps / cap))
            out_fps, out_rat = _divide_fps_rational(source_fps_rational, divisor, source_fps)
            return AdaptiveJobDecision(
                stereo_method=requested_stereo,
                output_fps=out_fps,
                output_fps_rational=out_rat,
                fps_decimation=divisor,
                reason=f"offline_fps_cap({source_fps:.1f}->{out_fps:.1f}fps /{divisor})",
            )
        return AdaptiveJobDecision(
            stereo_method=requested_stereo,
            output_fps=source_fps,
            output_fps_rational=source_fps_rational,
            fps_decimation=1,
            reason=None,
        )

    if not allow_high_fps_adaptation or source_fps <= 45.0:
        return AdaptiveJobDecision(
            stereo_method=requested_stereo,
            output_fps=source_fps,
            output_fps_rational=source_fps_rational,
            fps_decimation=1,
            reason=None,
        )

    stereo = requested_stereo
    reasons: list[str] = []

    if stereo in {"mlbw_l2", "mlbw_l2s", "mlbw_l4", "mlbw_l4s"} and not profile.supports_60fps_mlbw:
        stereo = "row_flow_v3_sym"
        reasons.append(f"high_fps({source_fps:.1f}) stereo {requested_stereo}->row_flow_v3_sym")

    divisor = 1
    out_fps = source_fps
    out_rat = source_fps_rational
    if source_fps > profile.max_realtime_fps + 2.0:
        divisor = max(2, math.ceil(source_fps / profile.max_realtime_fps))
        out_fps, out_rat = _divide_fps_rational(source_fps_rational, divisor, source_fps)
        reasons.append(f"tier={profile.tier} integer_decimate {source_fps:.1f}->{out_fps:.1f}fps (/{divisor})")

    return AdaptiveJobDecision(
        stereo_method=stereo,
        output_fps=out_fps,
        output_fps_rational=out_rat,
        fps_decimation=divisor,
        reason="; ".join(reasons) if reasons else None,
    )


def step_down_depth_resolution(current: int) -> int | None:
    for res in DEPTH_RESOLUTION_LADDER:
        if res < current:
            return res
    return None


def step_down_stereo_method(current: str) -> str | None:
    if current in STEREO_METHOD_LADDER:
        idx = STEREO_METHOD_LADDER.index(current)
        if idx + 1 < len(STEREO_METHOD_LADDER):
            # Prefer jumping directly to row_flow_v3_sym over asymmetric row_flow_v3 (2x faster)
            nxt = STEREO_METHOD_LADDER[idx + 1]
            return "row_flow_v3_sym" if nxt == "row_flow_v3" else nxt
    return None


def step_down_eye_height(current: int) -> int | None:
    for h in EYE_HEIGHT_LADDER:
        if h < current:
            return h
    return None


def align_depth_resolution(res: int) -> int:
    """Round depth resolution up to the nearest multiple of 14 (ViT patch size)."""
    res = max(140, int(res))
    rem = res % 14
    return res if rem == 0 else res + (14 - rem)
