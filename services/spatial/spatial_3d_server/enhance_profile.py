"""PC realtime 2D video enhancement capability probing & target resolution/FPS planning.

Decoupling Hook #3:
- Target output height and FPS are strictly requested by the headset client (e.g. Quest 3
  requesting 1440p/90fps, PICO Space Pro requesting 2160p/90fps or 1440p/120fps) and only
  bounded by this GPU's measured hardware tier and encoder limits. Nothing hardcodes 1440p/90fps.
"""
from __future__ import annotations

import functools
import logging
import math
import subprocess
from dataclasses import dataclass
from pathlib import Path
from typing import Literal

from .gpu_profile import (
    GpuCapabilities,
    GpuTier,
    H264_MAX_DIM,
    HEVC_MAX_DIM,
    classify_gpu_tier,
    detect_gpu_capabilities,
    resolve_video_codec,
)

logger = logging.getLogger(__name__)

SrMode = Literal["off", "auto", "anime"]
VfiMode = Literal["off", "ai"]


@dataclass(frozen=True, slots=True)
class EnhanceCapabilities:
    available: bool
    gpu_tier: str
    gpu_name: str
    max_target_height: int
    max_target_fps: float
    supports_sr: bool
    supports_vfi: bool
    sr_backend: str
    vfi_backend: str
    video_codec: str
    reason: str = ""

    def to_dict(self) -> dict[str, object]:
        return {
            "available": self.available,
            "gpu_tier": self.gpu_tier,
            "gpu_name": self.gpu_name,
            "max_target_height": self.max_target_height,
            "max_target_fps": self.max_target_fps,
            "supports_sr": self.supports_sr,
            "supports_vfi": self.supports_vfi,
            "sr_backend": self.sr_backend,
            "vfi_backend": self.vfi_backend,
            "video_codec": self.video_codec,
            "reason": self.reason,
        }


@dataclass(frozen=True, slots=True)
class EnhancePlan:
    source_width: int
    source_height: int
    source_fps: float
    target_width: int
    target_height: int
    target_fps: float
    sr_mode: SrMode
    vfi_mode: VfiMode
    sr_backend: str
    vfi_backend: str
    video_codec: str
    segment_seconds: float = 0.5


@functools.lru_cache(maxsize=16)
def probe_ffmpeg_filters(ffmpeg_bin: str) -> frozenset[str]:
    """Return available FFmpeg filter names (cached per binary)."""
    try:
        out = subprocess.check_output(
            [ffmpeg_bin, "-hide_banner", "-filters"],
            stderr=subprocess.DEVNULL,
            text=True,
            timeout=5.0,
        )
    except Exception as exc:
        logger.debug("FFmpeg filter query failed for %s: %s", ffmpeg_bin, exc)
        return frozenset()
    found: set[str] = set()
    for line in out.splitlines():
        parts = line.split()
        if len(parts) >= 2 and len(parts[0]) >= 3 and any(c in parts[0] for c in ".TSC"):
            found.add(parts[1].strip())
    return frozenset(found)


def _find_optional_weight(models_dir: Path | None, *candidates: str) -> Path | None:
    if models_dir is None:
        return None
    enhance_dir = models_dir / "enhance"
    if not enhance_dir.is_dir():
        return None
    for name in candidates:
        p = enhance_dir / name
        if p.is_file() and p.stat().st_size > 0:
            return p
    return None


def detect_enhance_capabilities(
    ffmpeg_bin: str,
    models_dir: Path | None = None,
    *,
    gpu_caps: GpuCapabilities | None = None,
    allow_software_for_tests: bool = False,
) -> EnhanceCapabilities:
    caps = gpu_caps if gpu_caps is not None else detect_gpu_capabilities(ffmpeg_bin)
    codec = resolve_video_codec("auto", caps, ffmpeg_bin, allow_software_for_tests=allow_software_for_tests)
    if not codec:
        return EnhanceCapabilities(
            available=False,
            gpu_tier="none",
            gpu_name=caps.name,
            max_target_height=0,
            max_target_fps=0.0,
            supports_sr=False,
            supports_vfi=False,
            sr_backend="",
            vfi_backend="",
            video_codec="",
            reason="需要支持 NVENC 的 NVIDIA 显卡",
        )

    filters = probe_ffmpeg_filters(ffmpeg_bin)
    tier: GpuTier = classify_gpu_tier(caps) if caps.cuda_available else "lite"

    # Tier limits define the hardware ceiling; headset requests any (height, fps) within ceiling.
    if tier == "ultra":
        max_h = 2160 if codec == "hevc_nvenc" else 1440
        max_fps = 120.0
    elif tier == "balanced":
        max_h = 1440
        max_fps = 90.0
    else:
        max_h = 1080
        max_fps = 60.0

    # Detect best available SR backend (optional neural weight -> GPU CUDA/FFmpeg edge-aware SR)
    sr_weight = _find_optional_weight(
        models_dir,
        "span_x2.engine",
        "span_x2.pth",
        "realesrgan_compact_x2.engine",
        "realesrgan_compact_x2.pth",
    )
    if sr_weight is not None and caps.cuda_available:
        sr_backend = "tensorrt_span" if sr_weight.suffix == ".engine" else "pytorch_span"
    elif caps.cuda_available and "scale_cuda" in filters:
        sr_backend = "ffmpeg_cuda_cas" if "cas" in filters else "ffmpeg_cuda_lanczos"
    elif "cas" in filters:
        sr_backend = "ffmpeg_lanczos_cas"
    else:
        sr_backend = "ffmpeg_lanczos"

    # Detect best available VFI backend (hardware NVOFA Vulkan -> optional RIFE -> CUDA optical flow)
    rife_weight = _find_optional_weight(models_dir, "rife_v425_lite.engine", "rife_v425_lite.pth")
    supports_vfi = caps.cuda_available or allow_software_for_tests
    if not supports_vfi:
        vfi_backend = ""
    elif "fruc_vulkan" in filters and caps.cuda_available:
        vfi_backend = "nvofa_vulkan"
    elif rife_weight is not None and caps.cuda_available:
        vfi_backend = "tensorrt_rife" if rife_weight.suffix == ".engine" else "pytorch_rife"
    elif caps.cuda_available:
        vfi_backend = "cuda_flow_vfi"
    else:
        vfi_backend = "ffmpeg_blend_test"

    return EnhanceCapabilities(
        available=True,
        gpu_tier=tier,
        gpu_name=caps.name,
        max_target_height=max_h,
        max_target_fps=max_fps,
        supports_sr=True,
        supports_vfi=supports_vfi,
        sr_backend=sr_backend,
        vfi_backend=vfi_backend,
        video_codec=codec,
        reason="",
    )


def _even(n: int) -> int:
    return max(64, int(n) & ~1)


def resolve_enhance_plan(
    caps: EnhanceCapabilities,
    *,
    src_width: int,
    src_height: int,
    src_fps: float,
    sr_mode: str = "auto",
    vfi_mode: str = "off",
    req_target_height: int | None = None,
    req_target_fps: float | None = None,
    segment_seconds: float = 0.5,
) -> EnhancePlan:
    """Resolve output dimensions and FPS strictly from headset request + hardware ceiling."""
    if not caps.available:
        raise ValueError(caps.reason or "PC 增强服务不可用")

    norm_sr: SrMode = sr_mode if sr_mode in ("off", "auto", "anime") else "auto"
    norm_vfi: VfiMode = vfi_mode if vfi_mode in ("off", "ai") else "off"
    if norm_vfi == "ai" and not caps.supports_vfi:
        norm_vfi = "off"
    if norm_sr == "off" and norm_vfi == "off":
        raise ValueError("未启用超分或补帧")

    sw = max(64, int(src_width))
    sh = max(64, int(src_height))
    sfps = float(src_fps) if 5.0 <= float(src_fps or 0.0) <= 240.0 else 30.0
    max_dim = H264_MAX_DIM if caps.video_codec == "h264_nvenc" else HEVC_MAX_DIM

    # Target height: obey headset request clamped to hardware ceiling (no hardcoded 1440p!)
    if norm_sr != "off":
        desired_h = int(req_target_height) if (req_target_height and req_target_height > 0) else min(caps.max_target_height, max(sh, 1080))
        out_h = _even(min(max(sh, desired_h), caps.max_target_height, max_dim))
    else:
        desired_h = int(req_target_height) if (req_target_height and req_target_height > 0) else sh
        out_h = _even(min(sh, desired_h, caps.max_target_height, max_dim))

    aspect = sw / float(sh)
    out_w = _even(round(out_h * aspect))
    if out_w > max_dim:
        out_w = _even(max_dim)
        out_h = _even(round(out_w / aspect))

    # Target FPS: obey headset request clamped to hardware ceiling (no hardcoded 90fps!)
    if norm_vfi != "off":
        desired_fps = float(req_target_fps) if (req_target_fps and req_target_fps > 0.0) else min(caps.max_target_fps, sfps * 2.0)
        capped_fps = min(desired_fps, caps.max_target_fps)
        if capped_fps <= sfps * 1.05:
            out_fps = round(sfps, 3)
            norm_vfi = "off"
        else:
            out_fps = round(capped_fps, 3)
    else:
        out_fps = round(sfps, 3)

    seg_s = max(0.25, min(2.0, float(segment_seconds)))
    return EnhancePlan(
        source_width=sw,
        source_height=sh,
        source_fps=round(sfps, 3),
        target_width=out_w,
        target_height=out_h,
        target_fps=out_fps,
        sr_mode=norm_sr,
        vfi_mode=norm_vfi,
        sr_backend=caps.sr_backend if norm_sr != "off" else "",
        vfi_backend=caps.vfi_backend if norm_vfi != "off" else "",
        video_codec=caps.video_codec,
        segment_seconds=seg_s,
    )
