from __future__ import annotations

import gc
import logging
import os
import shutil
import sys
import threading
import time
import traceback
from collections import deque
from concurrent.futures import ThreadPoolExecutor
from contextlib import contextmanager
from dataclasses import dataclass, replace
from pathlib import Path
from typing import Any, Callable

import cv2
import numpy as np
import torch
import torch.nn.functional as F
from PIL import Image

from ..config import ServerConfig
from ..dependencies import (
    DA,
    DA3,
    NUNIF,
    VDA,
    checkpoint,
    has_local_source,
    install_source,
    local_checkpoint_source,
)
from ..gpu_profile import (
    EYE_HEIGHT_LADDER,
    align_depth_resolution,
    max_codec_dimension,
    plan_adaptive_fps_and_stereo,
    step_down_depth_resolution,
    step_down_eye_height,
    step_down_stereo_method,
)
from ..models import OutputProfile, QualityPreset, RenderProfile, StereoMode
from ..recycle import recycle_inside_cache
from ..sources import ResolvedMedia
from .convergence import ShotConvergence
from .frame_io import FrameDecoder, FrameSink
from .hls_writer import HlsPlaylistProgress, ProgressiveHlsEncoder, SegmentCallback, parse_hls_playlist, publish_hls
from .window_attention import WindowAttention
from .yuv420 import Yuv420Packer

logger = logging.getLogger(__name__)

_DEPTH_HF_MAP: dict[str, tuple[str, str]] = {
    "Any_V3_Mono": ("depth-anything/DA3MONO-LARGE", "da3mono-large.safetensors"),
    "VDA_S": ("depth-anything/Video-Depth-Anything-Small", "video_depth_anything_vits.pth"),
    "VDA_B": ("depth-anything/Video-Depth-Anything-Base", "video_depth_anything_vitb.pth"),
    "VDA_L": ("depth-anything/Video-Depth-Anything-Large", "video_depth_anything_vitl.pth"),
    "VDA_Stream_S": ("depth-anything/Video-Depth-Anything-Small", "video_depth_anything_vits.pth"),
    "VDA_Stream_B": ("depth-anything/Video-Depth-Anything-Base", "video_depth_anything_vitb.pth"),
    "VDA_Stream_L": ("depth-anything/Video-Depth-Anything-Large", "video_depth_anything_vitl.pth"),
    "Any_V2_S": ("depth-anything/Depth-Anything-V2-Small", "depth_anything_v2_vits.pth"),
    "Any_V2_B": ("depth-anything/Depth-Anything-V2-Base", "depth_anything_v2_vitb.pth"),
    "Any_V2_L": ("depth-anything/Depth-Anything-V2-Large", "depth_anything_v2_vitl.pth"),
}

PHOTO_MODELS = {"v2": "Any_V2_S", "v3": "Any_V3_Mono"}


def photo_only_install(hub: Path, video_model: str) -> bool:
    """A photo-only install must not cause a video download on service startup."""
    checkpoints = hub / "checkpoints"
    if not any((checkpoints / _DEPTH_HF_MAP[m][1]).is_file() for m in PHOTO_MODELS.values()):
        return False
    if video_model in PHOTO_MODELS.values() and not (hub / "video-depth.txt").is_file():
        return True
    return video_model in _DEPTH_HF_MAP and not (checkpoints / _DEPTH_HF_MAP[video_model][1]).is_file()


_STEREO_GH_WEIGHTS: dict[str, str] = {
    "mlbw_l2": "iw3_mlbw_l2_d1_20250627.pth",
    "mlbw_l2s": "iw3_mlbw_l2s_d1_20250627.pth",
    "mlbw_l4": "iw3_mlbw_l4_d1_20250627.pth",
    "mlbw_l4s": "iw3_mlbw_l4s_d1_20250627.pth",
    "row_flow_v3": "iw3_row_flow_v3_20250627.pth",
    "row_flow": "iw3_row_flow_v3_20250627.pth",
    "row_flow_v3_sym": "iw3_row_flow_v3_sym_20250628.pth",
    "row_flow_sym": "iw3_row_flow_v3_sym_20250628.pth",
}


@dataclass(slots=True)
class ProgressSnapshot:
    frames_processed: int
    total_frames: int
    elapsed_seconds: float
    processing_fps: float
    realtime_factor: float
    hls: HlsPlaylistProgress
    scene_cuts_detected: int
    depth_model: str = ""
    stereo_method: str = ""
    video_codec: str = ""
    output_fps: float = 0.0
    out_width: int = 0
    out_height: int = 0
    pico_eye_height: int = 0


@dataclass(frozen=True, slots=True)
class RuntimeRenderPlan:
    depth_model: str
    depth_resolution: int
    depth_aa: bool
    ema_buffer_size: int
    stereo_method: str
    batch_size: int
    max_eye_height: int
    output_fps: float
    output_fps_rational: str
    fps_decimation: int
    video_codec: str
    max_sbs_width: int = 0
    render_profile: RenderProfile = "realtime"
    output_profile: OutputProfile = "quest"

    def degrade_for_oom(self, *, preserve_dimensions: bool = False) -> RuntimeRenderPlan | None:
        """Return a lower-VRAM fallback plan after CUDA OOM, or None if already at floor.

        When `preserve_dimensions=True` (resumed prefix or in-memory seek window), output
        resolution stays fixed so newly encoded segments remain seam-compatible with existing HLS.
        """
        next_batch = max(1, self.batch_size // 2)
        next_res = step_down_depth_resolution(self.depth_resolution)
        next_stereo = step_down_stereo_method(self.stereo_method)
        next_eye_h = None if preserve_dimensions else step_down_eye_height(self.max_eye_height)

        # Stage 1: step >1080p offline eye height back to 1080p first (when allowed), alongside
        # halving batch and stepping down depth resolution (and heavy stereo if still on mlbw_l2/l4).
        drop_hi_res = not preserve_dimensions and self.max_eye_height > 1080 and next_eye_h is not None
        if next_batch < self.batch_size or next_res is not None or drop_hi_res:
            stereo = next_stereo if (self.stereo_method in {"mlbw_l2", "mlbw_l4"} and next_stereo) else self.stereo_method
            eye_h = next_eye_h if drop_hi_res else self.max_eye_height
            return replace(
                self,
                batch_size=next_batch,
                depth_resolution=next_res if next_res is not None else self.depth_resolution,
                stereo_method=stereo,
                max_eye_height=eye_h,
            )

        # Stage 2: switch stereo to lightest neural warp, disable DepthAA, and reduce eye height
        changed = False
        stereo = self.stereo_method
        if next_stereo is not None:
            stereo = next_stereo
            changed = True
        depth_aa = self.depth_aa
        if depth_aa:
            depth_aa = False
            changed = True
        eye_h = self.max_eye_height
        if next_eye_h is not None:
            eye_h = next_eye_h
            changed = True
        depth_model = self.depth_model
        if depth_model.startswith("VDA_") and not depth_model.startswith("VDA_Stream_"):
            depth_model = "VDA_Stream_S"
            changed = True
        elif depth_model.startswith("VDA_Stream_"):
            depth_model = "Any_V2_S"
            changed = True

        if not changed:
            return None
        return replace(
            self,
            depth_model=depth_model,
            depth_aa=depth_aa,
            stereo_method=stereo,
            max_eye_height=eye_h,
            batch_size=1,
        )


def is_cuda_oom_error(exc: BaseException) -> bool:
    if isinstance(exc, torch.cuda.OutOfMemoryError):
        return True
    if isinstance(exc, RuntimeError):
        msg = str(exc).lower()
        return "out of memory" in msg and ("cuda" in msg or "cublas" in msg or "cudnn" in msg or "alloc" in msg)
    return False


ProgressCallback = Callable[[ProgressSnapshot], None]


def colorize_depth_map(depth_hw: np.ndarray) -> np.ndarray:
    """Convert normalized [0, 1] float32 disparity/depth map into RGB uint8 INFERNO colormap."""
    clipped = np.clip(depth_hw, 0.0, 1.0)
    u8 = np.round(clipped * 255.0).astype(np.uint8)
    bgr = cv2.applyColorMap(u8, cv2.COLORMAP_INFERNO)
    return cv2.cvtColor(bgr, cv2.COLOR_BGR2RGB)


def _stereo_divergence_level(divergence: float) -> int:
    if divergence <= 4.0:
        return 1
    if divergence <= 7.0:
        return 2
    return 3


@contextmanager
def _live_kernel_policy(plan: RuntimeRenderPlan):
    # Every resolution on the ladder has different convolution shapes. Avoid an
    # exhaustive CUDA kernel search per level while the user waits for playback.
    before = torch.backends.cudnn.benchmark
    disable = before and plan.output_profile == "pico_space_pro" and plan.render_profile == "realtime"
    try:
        if disable:
            torch.backends.cudnn.benchmark = False
        yield
    finally:
        if disable:
            torch.backends.cudnn.benchmark = before


class Spatial3DEngine:
    """GPU 2D->3D Video-Depth-Anything + Tiered Neural Stereo Synthesis Engine."""

    def __init__(self, config: ServerConfig) -> None:
        self.config = config
        self._lock = threading.Lock()
        self._pico_levels: dict[tuple, tuple[float, int]] = {}
        self._runtime_ready = False
        self._loaded = False
        self._depth_model: Any = None
        self._depth_models: dict[str, Any] = {}
        self._photo_depth: tuple[str, Any] | None = None
        self._stereo_model: Any = None
        self._stereo_models: dict[tuple[str, int], Any] = {}
        self._create_depth_model: Any = None
        self._create_stereo_model: Any = None
        self._hub_model_dir: str = ""
        self._vda_batch_preprocess: Any = None
        self._vda_postprocess: Any = None
        self._apply_divergence_nn_LR: Any = None
        self._apply_divergence_grid_sample: Any = None
        self._bw_make_input_tensor: Any = None
        self._bw_make_grid: Any = None
        self._bw_backward_warp: Any = None
        self._dubois_anaglyph: Any = None
        self._get_mapper: Any = None
        self._border_mask: torch.Tensor | None = None
        self._border_mask_x: torch.Tensor | None = None
        self._border_mask_x_pix: int = 0
        self._rgb_levels: torch.Tensor | None = None
        self._normalize_kernel: Any = None
        self._yuv_packer: Yuv420Packer | None = None
        self._window_attention: WindowAttention | None = None
        self._verified_local_checkpoints: dict[Path, tuple[int, int]] = {}
        self._verified_local_sources: dict[Path, tuple[tuple[str, int, int], ...]] = {}
        self.gpu_name = config.gpu_capabilities.name

    @property
    def gpu_profile_label(self) -> str:
        return self.config.resolved_gpu_profile.label

    @property
    def gpu_tier(self) -> str:
        return self.config.resolved_gpu_profile.tier

    @property
    def pipeline_description(self) -> str:
        if self.config.conversion_error:
            return self.config.conversion_error
        stereo_desc = (
            self.config.stereo_method
            if self.config.stereo_method == self.config.fast_stereo_method
            else f"{self.config.stereo_method} / fast:{self.config.fast_stereo_method}"
        )
        return (
            f"[{self.gpu_profile_label}] nunif/iw3 {self.config.depth_model} "
            f"({self.config.depth_resolution}p + DepthAA={'on' if self.config.depth_aa else 'off'} + "
            f"edge_dilation={self.config.edge_dilation} + EMA) + {stereo_desc} -> "
            f"{self.config.video_codec} ({self.config.nvenc_preset}) HLS"
        )

    def _ensure_nunif_importable(self) -> None:
        if not self.config.nunif_dir.exists():
            install_source(NUNIF, self.config.nunif_dir)
        nunif_str = str(self.config.nunif_dir.resolve())
        if not self.config.nunif_dir.exists():
            raise RuntimeError(
                f"nunif directory not found at {nunif_str}. Run `python scripts/bootstrap_nunif.py` first."
            )
        if nunif_str not in sys.path:
            sys.path.insert(0, nunif_str)

    def _resolve_hub_model_dir(self) -> Path:
        if self._hub_model_dir:
            return Path(self._hub_model_dir)
        nunif_home = os.getenv("NUNIF_HOME", "").strip()
        base = Path(os.path.expanduser(nunif_home)) if nunif_home else self.config.models_dir
        return base / "iw3" / "pretrained_models" / "hub"

    @staticmethod
    def _source_tree_sig(src: Any, root: Path) -> tuple[tuple[str, int, int], ...]:
        if not root.is_dir():
            raise FileNotFoundError(src.name)
        files = list(root.rglob("*.py"))
        if getattr(src, "include_yaml", False):
            files.extend(root.rglob("*.yaml"))
            files.extend(root.rglob("*.yml"))
        if not files:
            raise FileNotFoundError(src.name)
        sig: list[tuple[str, int, int]] = []
        for path in sorted(files, key=lambda p: p.relative_to(root).as_posix()):
            try:
                st = path.stat()
            except OSError:
                raise FileNotFoundError(src.name) from None
            sig.append((path.relative_to(root).as_posix(), st.st_size, st.st_mtime_ns))
        return tuple(sig)

    def _verify_or_install_source(
        self,
        src: Any,
        dst: Path,
        *,
        local_only: bool,
        check_only: bool = False,
    ) -> None:
        if not local_only:
            self._verified_local_sources.pop(dst, None)
            install_source(src, dst, local_only=False)
            return
        try:
            sig: tuple[tuple[str, int, int], ...] | None = self._source_tree_sig(src, dst)
        except FileNotFoundError:
            self._verified_local_sources.pop(dst, None)
            sig = None
        if sig is not None and self._verified_local_sources.get(dst) == sig:
            return
        if check_only:
            try:
                if not has_local_source(src, dst):
                    self._verified_local_sources.pop(dst, None)
                    raise FileNotFoundError(src.name)
            except Exception:
                self._verified_local_sources.pop(dst, None)
                raise
            if sig is not None:
                self._verified_local_sources[dst] = sig
            return
        try:
            install_source(src, dst, local_only=True)
            sig = self._source_tree_sig(src, dst)
        except Exception:
            self._verified_local_sources.pop(dst, None)
            raise
        self._verified_local_sources[dst] = sig

    def _verify_or_fetch_checkpoint(
        self,
        url: str,
        path: Path,
        *,
        local_only: bool,
        check_only: bool = False,
    ) -> None:
        if not local_only:
            self._verified_local_checkpoints.pop(path, None)
            checkpoint(url, path, local_only=False)
            return
        try:
            st = path.stat()
            sig: tuple[int, int] | None = (st.st_size, st.st_mtime_ns)
        except OSError:
            self._verified_local_checkpoints.pop(path, None)
            sig = None
        if sig is not None and self._verified_local_checkpoints.get(path) == sig:
            return
        if check_only:
            try:
                source = local_checkpoint_source(path)
                if source is None:
                    self._verified_local_checkpoints.pop(path, None)
                    raise FileNotFoundError(f"缺少通过校验的权重 {path.name}")
            except Exception:
                self._verified_local_checkpoints.pop(path, None)
                raise
            if source == "disk" and sig is not None:
                self._verified_local_checkpoints[path] = sig
            return
        try:
            checkpoint(url, path, local_only=True)
            st = path.stat()
            sig = (st.st_size, st.st_mtime_ns)
        except Exception:
            self._verified_local_checkpoints.pop(path, None)
            raise
        self._verified_local_checkpoints[path] = sig

    def _prefetch_nunif_assets(
        self,
        hub_model_dir: str,
        depth_models: list[str] | None = None,
        stereo_methods: list[str] | None = None,
        divergence: float | None = None,
        *,
        local_only: bool = False,
        check_only: bool = False,
    ) -> None:
        if local_only and not check_only:
            self._prefetch_nunif_assets(
                hub_model_dir,
                depth_models=depth_models,
                stereo_methods=stereo_methods,
                divergence=divergence,
                local_only=True,
                check_only=True,
            )
        hub_dir = Path(hub_model_dir)
        ckpt_dir = hub_dir / "checkpoints"
        if depth_models is None:
            depth_models = [self.config.depth_model, self.config.fast_depth_model]
        if stereo_methods is None:
            stereo_methods = [self.config.stereo_method, self.config.fast_stereo_method]
        if any(m.startswith("VDA_") for m in depth_models):
            vda = hub_dir / "nagadomi_Video-Depth-Anything_iw3_main"
            self._verify_or_install_source(VDA, vda, local_only=local_only, check_only=check_only)

        if any(m.startswith("Any_V2_") for m in depth_models):
            self._verify_or_install_source(DA, hub_dir / "nagadomi_Depth-Anything_iw3_main", local_only=local_only, check_only=check_only)
        if "Any_V3_Mono" in depth_models:
            self._verify_or_install_source(DA3, hub_dir / f"nagadomi_{DA3.name}_main", local_only=local_only, check_only=check_only)
        for name in dict.fromkeys(depth_models):
            if name not in _DEPTH_HF_MAP:
                raise ValueError(f"未登记深度模型 {name}")
            repo, filename = _DEPTH_HF_MAP[name]
            remote = "model.safetensors" if name == "Any_V3_Mono" else filename
            url = f"https://huggingface.co/{repo}/resolve/main/{remote}?download=true"
            self._verify_or_fetch_checkpoint(url, ckpt_dir / filename, local_only=local_only, check_only=check_only)

        gh_base = "https://github.com/nagadomi/nunif/releases/download/0.0.0/"
        weights = ["iw3_depth_aa_20250530.pth"] if depth_models else []
        level = _stereo_divergence_level(self.config.divergence if divergence is None else divergence)
        for method in stereo_methods:
            if method not in _STEREO_GH_WEIGHTS:
                raise ValueError(f"未登记立体模型 {method}")
            filename = _STEREO_GH_WEIGHTS[method]
            if method.startswith("mlbw_") and level > 1:
                filename = f"iw3_{method.removesuffix('s')}_d{level}_20250627.pth"
            weights.append(filename)
        for filename in dict.fromkeys(weights):
            self._verify_or_fetch_checkpoint(gh_base + filename, ckpt_dir / filename, local_only=local_only, check_only=check_only)

    def _get_depth_model(self, model_name: str, resolution: int) -> Any:
        res = align_depth_resolution(resolution)
        cached = self._depth_models.get(model_name)
        if cached is not None:
            if getattr(cached, "model", None) is not None and hasattr(cached.model, "prep_lower_bound"):
                cached.model.prep_lower_bound = res
            return cached

        if self._hub_model_dir:
            self._prefetch_nunif_assets(self._hub_model_dir, depth_models=[model_name], stereo_methods=[])
        logger.info("Loading depth model %s (res=%d) on %s...", model_name, res, self.gpu_name)
        depth_model = self._create_depth_model(model_name)
        depth_model.load(gpu=0, resolution=res)
        depth_model.enable_ema(decay=self.config.ema_decay, buffer_size=self.config.ema_buffer_size)
        self._depth_models[model_name] = depth_model
        if self._depth_model is None:
            self._depth_model = depth_model
        return depth_model

    def _get_stereo_model(self, method: str, divergence: float, *, local_only: bool = False) -> Any:
        key = (method, _stereo_divergence_level(divergence))
        cached = self._stereo_models.get(key)
        if cached is not None:
            return cached

        if self._hub_model_dir:
            self._prefetch_nunif_assets(self._hub_model_dir, depth_models=[], stereo_methods=[method],
                                        divergence=divergence, local_only=local_only)
        logger.info("Loading stereo model %s (div=%.2f) on %s...", method, divergence, self.gpu_name)
        stereo_model = self._create_stereo_model(method, divergence=divergence, device_id=0)
        self._stereo_models[key] = stereo_model
        if self._stereo_model is None:
            self._stereo_model = stereo_model
        if method in {"mlbw_l2", "mlbw_l2s"} and self._window_attention is None:
            try:
                self._window_attention = WindowAttention(stereo_model)
            except (AttributeError, OSError, RuntimeError, ValueError) as exc:
                logger.warning("Using native mlbw attention for %s: %s", method, exc)
        return stereo_model

    def _ensure_runtime_ready(self) -> None:
        """Initialize CUDA flags, nunif imports, and lightweight kernels without allocating model weights."""
        if self._runtime_ready:
            return
        with self._lock:
            if self._runtime_ready:
                return
            if self.config.conversion_error or not torch.cuda.is_available():
                raise RuntimeError("需要 NVIDIA 显卡（CUDA 和 NVENC）")

            torch.backends.cuda.matmul.allow_tf32 = True
            torch.backends.cudnn.allow_tf32 = True
            torch.backends.cudnn.benchmark = bool(self.config.cudnn_benchmark)

            self._ensure_nunif_importable()
            from iw3 import models as _iw3_models  # noqa: F401 - registers sbs.mlbw & DepthAA
            from iw3.anaglyph import dubois
            from iw3.backward_warp import (
                apply_divergence_grid_sample,
                apply_divergence_nn_LR,
                backward_warp,
                make_grid,
                make_input_tensor,
            )
            from iw3.depth_model_factory import create_depth_model
            from iw3.depth_models.video_depth_anything_model import batch_preprocess, postprocess
            from iw3.hub_dir import HUB_MODEL_DIR
            from iw3.mapper import get_mapper
            from iw3.stereo_model_factory import create_stereo_model

            self._create_depth_model = create_depth_model
            self._create_stereo_model = create_stereo_model
            self._hub_model_dir = HUB_MODEL_DIR
            self._vda_batch_preprocess = batch_preprocess
            self._vda_postprocess = postprocess
            self._rgb_levels = torch.arange(256, dtype=torch.float32).div_(255).to("cuda:0")
            try:
                source = Path(__file__).with_name("rgb.cu").read_text(encoding="utf-8")
                self._normalize_kernel = torch.cuda._compile_kernel(source, "normalize")
            except (AttributeError, OSError, RuntimeError) as exc:
                logger.warning("Using tensor RGB normalization: %s", exc)
            self._apply_divergence_nn_LR = apply_divergence_nn_LR
            self._apply_divergence_grid_sample = apply_divergence_grid_sample
            self._bw_make_input_tensor = make_input_tensor
            self._bw_make_grid = make_grid
            self._bw_backward_warp = backward_warp
            self._dubois_anaglyph = dubois
            self._get_mapper = get_mapper
            self._yuv_packer = Yuv420Packer.matching_ffmpeg(self.config.ffmpeg_bin)
            self._runtime_ready = True

    def _release_cached_models_for_oom(self) -> None:
        """Release cached GPU weights before retrying with a lower-VRAM plan."""
        self._depth_models.clear()
        self._photo_depth = None
        self._stereo_models.clear()
        self._depth_model = None
        self._stereo_model = None
        self._window_attention = None
        self._loaded = False

    def ensure_loaded(self) -> None:
        if self._loaded:
            return
        self._ensure_runtime_ready()
        with self._lock:
            if self._loaded:
                return
            initial_stereos = list(dict.fromkeys([self.config.stereo_method, self.config.fast_stereo_method]))
            self._depth_model = self._get_depth_model(self.config.depth_model, self.config.depth_resolution)
            if self.config.fast_depth_model != self.config.depth_model:
                self._get_depth_model(self.config.fast_depth_model, self.config.fast_depth_resolution)

            self._stereo_model = self._get_stereo_model(self.config.stereo_method, self.config.divergence)
            for method in initial_stereos:
                self._get_stereo_model(method, self.config.divergence)

            # Prefetch offline full-cache weights onto disk (without keeping extra models in VRAM)
            # when realtime "实时 3D 效果" is throttled to a lighter profile than the real GPU.
            if self._hub_model_dir:
                off_q = self.config.resolve_render_defaults("quality", "offline")
                off_f = self.config.resolve_render_defaults("fast", "offline")
                extra_depths = [
                    m for m in dict.fromkeys([off_q.depth_model, off_f.depth_model])
                    if m not in {self.config.depth_model, self.config.fast_depth_model}
                ]
                extra_stereos = [
                    m for m in dict.fromkeys([off_q.stereo_method, off_f.stereo_method])
                    if m not in initial_stereos
                ]
                if extra_depths or extra_stereos:
                    self._prefetch_nunif_assets(
                        self._hub_model_dir,
                        depth_models=extra_depths,
                        stereo_methods=extra_stereos,
                        divergence=self.config.divergence,
                    )

            self._loaded = True
            logger.info(
                "Spatial3DEngine ready on %s (%s, cudnn.benchmark=%s, stereo=%s, codec=%s)",
                self.gpu_name,
                self.gpu_profile_label,
                torch.backends.cudnn.benchmark,
                initial_stereos,
                self.config.video_codec,
            )

    def resolve_output_dimensions(
        self,
        src_w: int,
        src_h: int,
        stereo_mode: StereoMode,
        quality_preset: QualityPreset = "quality",
        is_native_3d: bool = False,
        max_eye_height_override: int | None = None,
        *,
        render_profile: RenderProfile = "realtime",
        output_profile: OutputProfile = "quest",
        realtime_eye_height: int = 0,
        max_sbs_width_override: int | None = None,
        video_codec_override: str | None = None,
    ) -> tuple[int, int, int, int]:
        """Return `(eye_w, eye_h, out_w, out_h)` with even pixel dimensions."""
        eye_w, eye_h = src_w, src_h
        is_offline = render_profile == "offline"
        if output_profile == "pico_space_pro":
            defaults = self.config.resolve_render_defaults(quality_preset, render_profile, output_profile,
                                                           realtime_eye_height)
            max_h = max_eye_height_override or defaults.max_eye_height
            max_sbs_width_override = max_sbs_width_override or defaults.max_sbs_width
        elif max_eye_height_override is not None and not is_native_3d:
            max_h = max_eye_height_override
        elif is_native_3d:
            max_h = int(self.config.offline_max_eye_height if is_offline else self.config.max_eye_height)
        elif is_offline:
            max_h = int(
                self.config.offline_fast_max_eye_height
                if quality_preset == "fast"
                else self.config.offline_max_eye_height
            )
        else:
            max_h = int(
                self.config.fast_max_eye_height
                if quality_preset == "fast"
                else self.config.max_eye_height
            )

        codec = video_codec_override or (
            self.config.offline_video_codec if is_offline else self.config.video_codec
        )
        codec_cap = max_codec_dimension(codec or "")

        scale = 1.0
        if is_native_3d:
            if max_sbs_width_override is not None and max_sbs_width_override > 0:
                max_w = min(max_sbs_width_override, codec_cap)
            elif is_offline:
                max_w = min(int(self.config.offline_max_sbs_width), codec_cap)
            else:
                max_w = min(int(self.config.realtime_max_sbs_width), codec_cap)
            max_native_h = max(64, min(max_h, codec_cap))
            max_native_w = max(64, max_w)
            if eye_h > max_native_h:
                scale = min(scale, max_native_h / float(eye_h))
            if eye_w > max_native_w:
                scale = min(scale, max_native_w / float(eye_w))
            if scale < 1.0:
                eye_w = min(max_native_w, int(round(eye_w * scale)))
                eye_h = min(max_native_h, int(round(eye_h * scale)))
        else:
            if stereo_mode == "sbs":
                if max_sbs_width_override is not None and max_sbs_width_override > 0:
                    sbs_w_cap = min(max_sbs_width_override, codec_cap)
                elif is_offline:
                    sbs_w_cap = min(int(self.config.offline_max_sbs_width), codec_cap)
                else:
                    sbs_w_cap = min(int(self.config.realtime_max_sbs_width), codec_cap)
                max_eye_w = max(64, sbs_w_cap // 2)
                max_eye_h = max(64, min(max_h, codec_cap))
            elif stereo_mode == "ou":
                max_eye_h = max(64, min(max_h, codec_cap // 2))
                max_eye_w = max(64, codec_cap)
            else:
                max_eye_h = max(64, min(max_h, codec_cap))
                max_eye_w = max(64, codec_cap)
            if eye_h > max_eye_h:
                scale = min(scale, max_eye_h / float(eye_h))
            if eye_w > max_eye_w:
                scale = min(scale, max_eye_w / float(eye_w))
            if scale < 1.0:
                eye_w = min(max_eye_w, int(round(eye_w * scale)))
                eye_h = min(max_eye_h, int(round(eye_h * scale)))

        eye_w -= eye_w % 2
        eye_h -= eye_h % 2
        eye_w = max(64, eye_w)
        eye_h = max(64, eye_h)

        if is_native_3d:
            return eye_w, eye_h, eye_w, eye_h
        if stereo_mode == "sbs":
            return eye_w, eye_h, eye_w * 2, eye_h
        if stereo_mode == "ou":
            return eye_w, eye_h, eye_w, eye_h * 2
        return eye_w, eye_h, eye_w, eye_h

    def build_render_plan(
        self,
        media: ResolvedMedia,
        quality_preset: QualityPreset,
        effective_stereo: StereoMode,
        *,
        render_profile: RenderProfile = "realtime",
        output_profile: OutputProfile = "quest",
        realtime_eye_height: int = 0,
    ) -> RuntimeRenderPlan:
        is_offline = render_profile == "offline"
        defaults = self.config.resolve_render_defaults(quality_preset, render_profile, output_profile,
                                                       realtime_eye_height)
        depth_res = align_depth_resolution(defaults.depth_resolution)
        batch_size = defaults.batch_size

        if effective_stereo == "2d":
            return RuntimeRenderPlan(
                depth_model="none",
                depth_resolution=depth_res,
                depth_aa=False,
                ema_buffer_size=1,
                stereo_method="passthrough",
                batch_size=batch_size,
                max_eye_height=defaults.max_eye_height,
                output_fps=media.fps,
                output_fps_rational=media.fps_rational,
                fps_decimation=1,
                video_codec=defaults.video_codec,
                max_sbs_width=defaults.max_sbs_width,
                render_profile=render_profile,
                output_profile=output_profile,
            )

        decision = plan_adaptive_fps_and_stereo(
            profile=defaults.profile,
            source_fps=media.fps,
            source_fps_rational=media.fps_rational,
            requested_stereo=defaults.stereo_method,
            allow_high_fps_adaptation=self.config.adaptive_high_fps,
            offline=is_offline,
        )
        if decision.reason:
            logger.info("Adaptive high-FPS policy active (%s): %s", render_profile, decision.reason)

        # Keep >1080p per-eye CUDA/pinned-RAM footprint bounded regardless of render profile.
        if not defaults.explicit_batch_size:
            eye_w, eye_h, _, _ = self.resolve_output_dimensions(
                media.width,
                media.height,
                effective_stereo,
                quality_preset=quality_preset,
                is_native_3d=False,
                max_eye_height_override=defaults.max_eye_height,
                render_profile=render_profile,
                max_sbs_width_override=defaults.max_sbs_width or None,
                video_codec_override=defaults.video_codec,
            )
            if output_profile == "pico_space_pro" and eye_w * eye_h > 2560 * 1440:
                batch_size = min(batch_size, 2)
            elif eye_w * eye_h > 1920 * 1080:
                batch_size = min(batch_size, 4)

        return RuntimeRenderPlan(
            depth_model=defaults.depth_model,
            depth_resolution=depth_res,
            depth_aa=defaults.depth_aa,
            ema_buffer_size=max(1, defaults.ema_buffer_size),
            stereo_method=decision.stereo_method,
            batch_size=batch_size,
            max_eye_height=defaults.max_eye_height,
            output_fps=decision.output_fps,
            output_fps_rational=decision.output_fps_rational,
            fps_decimation=decision.fps_decimation,
            video_codec=defaults.video_codec,
            max_sbs_width=defaults.max_sbs_width,
            render_profile=render_profile,
            output_profile=output_profile,
        )

    @torch.inference_mode()
    def warmup(self) -> None:
        """Warm up production model shapes (depth, DepthAA micro-batches, stereo B=1, YUV packer)."""
        self._ensure_runtime_ready()
        if photo_only_install(Path(self._hub_model_dir), self.config.depth_model):
            logger.info("Photo models installed without video weights. Skipping video warmup.")
            return
        self.ensure_loaded()
        with self._lock:
            w, h, _, _ = self.resolve_output_dimensions(1920, 1080, "sbs", quality_preset="quality")
            ramp = torch.linspace(0, 255, w, device="cuda:0").to(torch.uint8)
            source = ramp.view(1, 1, w, 1).expand(1, h, w, 3).contiguous()
            rgb = self._normalize(source, planar=False)

            warm_resolutions = list(
                dict.fromkeys(
                    [
                        align_depth_resolution(self.config.depth_resolution),
                        align_depth_resolution(self.config.fast_depth_resolution),
                    ]
                )
            )
            depth = self._depth_model
            depth.reset()
            try:
                for res in warm_resolutions:
                    if getattr(depth, "model", None) is not None and hasattr(depth.model, "prep_lower_bound"):
                        depth.model.prep_lower_bound = res
                    depth.reset()
                    depth.enable_ema(decay=self.config.ema_decay, buffer_size=self.config.ema_buffer_size)
                    options = dict(
                        enable_amp=True,
                        edge_dilation=self.config.edge_dilation,
                        depth_aa=self.config.depth_aa,
                    )
                    n_warm = 32 if self.config.depth_model.startswith("VDA_") and not self.config.depth_model.startswith("VDA_Stream_") else 4
                    chunk = rgb.expand(min(4, n_warm), -1, -1, -1).contiguous()
                    done = 0
                    while done < n_warm:
                        step = min(len(chunk), n_warm - done)
                        raw = self._infer_depth_chunk(depth, chunk[:step], **options)
                        depth.minmax_normalize(raw)
                        done += step
                    raw = depth.flush(**options)
                    if raw is not None:
                        depth.minmax_normalize(raw)
                    depth.flush_minmax_normalize()

                # Warm up DepthAA tail batch sizes (1..4) so cuDNN benchmark never stalls at scene cuts/EOF.
                depth_aa_mod = getattr(depth, "depth_aa", None)
                if depth_aa_mod is not None and self.config.depth_aa:
                    for res in warm_resolutions:
                        dw = align_depth_resolution(int(round(res * w / float(h))))
                        for mb in (1, 2, 3, 4):
                            d_sample = torch.rand((mb, 1, res, dw), device="cuda:0", dtype=torch.float32)
                            with torch.autocast("cuda", enabled=True):
                                depth_aa_mod.infer(d_sample)

                synthetic_depth = F.interpolate(
                    rgb[:, :1],
                    size=(warm_resolutions[0], align_depth_resolution(int(round(warm_resolutions[0] * w / float(h))))),
                    mode="bilinear",
                    align_corners=True,
                )
                warm_stereos = list(dict.fromkeys([self.config.stereo_method, self.config.fast_stereo_method]))
                for method in warm_stereos:
                    _, _, composed = self._synthesize_batch(
                        rgb,
                        synthetic_depth,
                        "sbs",
                        self.config.divergence,
                        self.config.convergence,
                        stereo_method=method,
                    )
                    if self._yuv_packer is not None:
                        self._yuv_packer(composed)
                torch.cuda.synchronize(rgb.device)
            finally:
                depth.reset()

    def _normalize(self, rgb: torch.Tensor, *, planar: bool) -> torch.Tensor:
        b, h, w, _ = rgb.shape
        if self._normalize_kernel is None:
            if planar:
                rgb = rgb.permute(0, 3, 1, 2).contiguous()
            out = self._rgb_levels[rgb.long()]
        else:
            shape = (b, 3, h, w) if planar else rgb.shape
            out = torch.empty(shape, device=rgb.device, dtype=torch.float32)
            self._normalize_kernel(
                grid=((b * h * w + 255) // 256, 1, 1),
                block=(256, 1, 1),
                args=[rgb.contiguous(), self._rgb_levels, out, h * w, b, int(planar)],
            )
        return out if planar else out.permute(0, 3, 1, 2)

    def _infer_depth_chunk(
        self,
        depth_model: Any,
        rgb_chunk: torch.Tensor,
        *,
        enable_amp: bool,
        edge_dilation: int,
        depth_aa: bool,
    ) -> torch.Tensor | None:
        """Run batched depth inference for VDA_S, VDA_Stream_S (with batched DINOv2), or Any_V2_S."""
        inner = getattr(depth_model, "model", None)
        # Fast path for VideoDepthAnythingStreamingTorch: batch per-frame DINOv2 features across chunk,
        # then step temporal DPT head per frame and run DepthAA + edge_dilation once on the whole chunk.
        if (
            rgb_chunk.shape[0] > 1
            and inner is not None
            and hasattr(inner, "infer_video_depth_one")
            and hasattr(inner, "pretrained")
            and hasattr(inner, "forward_depth")
            and self._vda_batch_preprocess is not None
            and self._vda_postprocess is not None
        ):
            return self._infer_vda_streaming_batched(
                depth_model,
                rgb_chunk,
                enable_amp=enable_amp,
                edge_dilation=edge_dilation,
                depth_aa=depth_aa,
            )

        return depth_model.infer(
            rgb_chunk,
            enable_amp=enable_amp,
            edge_dilation=edge_dilation,
            depth_aa=depth_aa,
            streaming=True,
        )

    def _infer_vda_streaming_batched(
        self,
        depth_model: Any,
        rgb_chunk: torch.Tensor,
        *,
        enable_amp: bool,
        edge_dilation: int,
        depth_aa: bool,
    ) -> torch.Tensor:
        """Mathematically equivalent batched-DINOv2 path for VDA_Stream_* (~1.75x faster than B=1 loop)."""
        m = depth_model.model
        x_frames = self._vda_batch_preprocess(
            rgb_chunk.to(depth_model.device),
            m.prep_lower_bound,
            metric_depth=depth_model.metric_depth,
            limit_resolution=depth_model.limit_resolution,
        )
        batch_len, channels, height, width = x_frames.shape
        use_amp = enable_amp and m.device.type == "cuda"
        with torch.autocast(device_type=m.device.type, enabled=use_amp):
            all_feats = m.pretrained.get_intermediate_layers(
                x_frames,
                m.intermediate_layer_idx[m.encoder],
                return_class_token=True,
            )

        outputs = []
        infer_len = 32
        for bi in range(batch_len):
            m.id += 1
            cur_feat = tuple((feat[bi : bi + 1], cls[bi : bi + 1]) for feat, cls in all_feats)
            x_shape = (1, 1, channels, height, width)
            if not m.frame_cache_list:
                with torch.autocast(device_type=m.device.type, enabled=use_amp):
                    depth, cached = m.forward_depth(cur_feat, x_shape)
                depth = depth.to(torch.float32).flatten(0, 1).unsqueeze(1)
                m.frame_cache_list = [cached] * infer_len
                m.frame_id_list.extend([0] * (infer_len - 1))
                outputs.append(depth[0])
            else:
                cur_list = m.frame_cache_list[0:2] + m.frame_cache_list[-infer_len + 3 :]
                cur_cache = [torch.cat([h[k] for h in cur_list], dim=1) for k in range(len(cur_list[0]))]
                with torch.autocast(device_type=m.device.type, enabled=use_amp):
                    depth, new_cache = m.forward_depth(cur_feat, x_shape, cached_hidden_state_list=cur_cache)
                depth = depth.to(torch.float32).flatten(0, 1).unsqueeze(1)
                outputs.append(depth[-1])
                m.frame_cache_list.append(new_cache)
            m.frame_id_list.append(m.id)
            if m.id + infer_len > m.gap + 1:
                del m.frame_id_list[1]
                del m.frame_cache_list[1]

        stacked = torch.stack(outputs).squeeze(1)
        aa_mod = depth_model.depth_aa if depth_aa else None
        return self._vda_postprocess(
            stacked,
            edge_dilation=edge_dilation,
            depth_aa=aa_mod,
            metric_depth=depth_model.metric_depth,
            force_disparity=depth_model.force_disparity,
            enable_amp=enable_amp,
        )

    def _apply_symmetric_stereo(
        self,
        model: Any,
        c: torch.Tensor,
        depth: torch.Tensor,
        divergence: float,
        convergence: float,
        preserve_screen_border: bool,
    ) -> tuple[torch.Tensor, torch.Tensor]:
        """Run symmetric RowFlow (`row_flow_v3_sym`) while honoring left/right `preserve_screen_border`."""
        B, _, H, W = depth.shape
        x = torch.stack(
            [
                self._bw_make_input_tensor(
                    None,
                    depth[i],
                    divergence=divergence,
                    convergence=convergence,
                    image_width=W,
                    preserve_screen_border=preserve_screen_border,
                )
                for i in range(B)
            ]
        )
        with torch.autocast(device_type=depth.device.type, enabled=depth.device.type == "cuda"):
            delta = model(x)
        if preserve_screen_border:
            border_x = max(2, int(round(divergence * 0.75 * 0.01 * W)))
            if W > border_x * 3:
                wx = self._border_mask_x
                if (
                    wx is None
                    or wx.shape[3] != W
                    or self._border_mask_x_pix != border_x
                    or wx.device != delta.device
                    or wx.dtype != delta.dtype
                ):
                    wx = delta.new_ones((1, 1, 1, W))
                    ramp_x = torch.linspace(0.0, 1.0, border_x, dtype=wx.dtype, device=wx.device).view(1, 1, 1, -1)
                    wx[:, :, :, :border_x] = ramp_x
                    wx[:, :, :, -border_x:] = ramp_x.flip(dims=[3])
                    self._border_mask_x = wx
                    self._border_mask_x_pix = border_x
                delta = delta * wx
        grid = self._bw_make_grid(B, W, H, c.device)
        delta_scale = 1.0 / (W // 2 - 1)
        left_eye = self._bw_backward_warp(c, grid, delta, delta_scale)
        right_eye = self._bw_backward_warp(c, grid, -delta, delta_scale)
        return left_eye, right_eye

    def _synthesize_batch(
        self,
        rgb_batch: torch.Tensor,
        depth_batch: torch.Tensor | None,
        stereo_mode: StereoMode,
        divergence: float,
        convergence: float,
        quality_preset: QualityPreset = "quality",
        stereo_method: str | None = None,
    ) -> tuple[torch.Tensor, torch.Tensor, torch.Tensor]:
        """Synthesize `(left_eye, right_eye, composed_frame)` on GPU (`B x 3 x H x W`)."""
        if stereo_mode == "2d" or depth_batch is None:
            return rgb_batch, rgb_batch, rgb_batch

        H, W = rgb_batch.shape[-2:]
        if depth_batch.shape[-2:] != (H, W):
            is_downscale = depth_batch.shape[-2] > H or depth_batch.shape[-1] > W
            depth_up = F.interpolate(
                depth_batch,
                size=(H, W),
                mode="bilinear",
                align_corners=True,
                antialias=is_downscale,
            )
            depth_up = torch.clamp(depth_up, 0.0, 1.0)
        else:
            depth_up = torch.clamp(depth_batch, 0.0, 1.0)

        mapped_depth = self._get_mapper("none")(depth_up)
        if self.config.preserve_screen_border:
            border_y = max(4, int(round(0.045 * H)))
            if H > border_y * 3:
                wy = self._border_mask
                if wy is None or wy.shape[2] != H or wy.device != mapped_depth.device or wy.dtype != mapped_depth.dtype:
                    wy = mapped_depth.new_ones((1, 1, H, 1))
                    ramp = torch.linspace(0.25, 1.0, border_y, dtype=wy.dtype, device=wy.device).view(1, 1, -1, 1)
                    wy[:, :, :border_y, :] = ramp
                    wy[:, :, -border_y:, :] = ramp.flip(dims=[2])
                    self._border_mask = wy
                mapped_depth = convergence + (mapped_depth - convergence) * wy

        method = stereo_method or (
            self.config.fast_stereo_method if quality_preset == "fast" else self.config.stereo_method
        )
        model = self._get_stereo_model(method, divergence) if self._create_stereo_model is not None else self._stereo_model

        if model is None:
            if self.config.preserve_screen_border:
                border_x = max(2, int(round(divergence * 0.75 * 0.01 * W)))
                if W > border_x * 3:
                    wx = mapped_depth.new_ones((1, 1, 1, W))
                    ramp_x = torch.linspace(0.0, 1.0, border_x, dtype=wx.dtype, device=wx.device).view(1, 1, 1, -1)
                    wx[:, :, :, :border_x] = ramp_x
                    wx[:, :, :, -border_x:] = ramp_x.flip(dims=[3])
                    mapped_depth = convergence + (mapped_depth - convergence) * wx
            left_eye, right_eye = self._apply_divergence_grid_sample(
                rgb_batch, mapped_depth, divergence, convergence, synthetic_view="both"
            )
        else:
            use_sym_border = (
                self.config.preserve_screen_border
                and getattr(model, "symmetric", False)
                and self._bw_make_input_tensor is not None
            )
            options = dict(
                divergence=divergence,
                convergence=convergence,
                steps=1,
                synthetic_view="both",
                preserve_screen_border=self.config.preserve_screen_border,
                enable_amp=True,
            )

            def _run_one(r_in: torch.Tensor, d_in: torch.Tensor) -> tuple[torch.Tensor, torch.Tensor]:
                if use_sym_border:
                    return self._apply_symmetric_stereo(model, r_in, d_in, divergence, convergence, True)
                return self._apply_divergence_nn_LR(model, r_in, d_in, **options)

            # Slice neural WindowMHA2d stereo models to B=1 on GPU:
            # avoids the >65535-window PyTorch SDPA fallback cliff (2.3-2.5x faster and ~15x lower peak VRAM).
            if len(rgb_batch) > 1 and (H * W >= 640 * 360):
                eyes = [_run_one(rgb, depth) for rgb, depth in zip(rgb_batch.split(1), mapped_depth.split(1))]
                left_eye, right_eye = (torch.cat(eye) for eye in zip(*eyes))
            else:
                left_eye, right_eye = _run_one(rgb_batch, mapped_depth)

        left_eye = left_eye.clamp(0.0, 1.0)
        right_eye = right_eye.clamp(0.0, 1.0)
        if stereo_mode == "sbs":
            composed = torch.cat([left_eye, right_eye], dim=-1)
        elif stereo_mode == "ou":
            composed = torch.cat([left_eye, right_eye], dim=-2)
        else:
            composed = rgb_batch
        return left_eye, right_eye, composed

    def prepare_photo_assets(self, model: str) -> None:
        """Desktop download. No video depth weights, encoder or warmup."""
        self._ensure_runtime_ready()
        # Fetch both stereo weights (only a few MB total) so switching GPU profile
        # between lite (row_flow_v3_sym) and balanced/ultra (mlbw_l2s) never 424s.
        stereo_methods = list(dict.fromkeys([self.config.stereo_method, "mlbw_l2s", "row_flow_v3_sym"]))
        self._prefetch_nunif_assets(self._hub_model_dir, depth_models=[PHOTO_MODELS[model]],
                                   stereo_methods=stereo_methods)

    def _photo_estimator(self, name: str, resolution: int) -> Any:
        # A low-VRAM video profile may also use V2 Small. Never change that
        # instance's preprocessing resolution, EMA or temporal state.
        if self._photo_depth is None or self._photo_depth[0] != name:
            if self._photo_depth is not None:
                self._photo_depth = None
                gc.collect()
                if torch.cuda.is_available():
                    torch.cuda.empty_cache()
            self._prefetch_nunif_assets(self._hub_model_dir, depth_models=[name], stereo_methods=[], local_only=True)
            estimator = self._create_depth_model(name)
            estimator.load(gpu=0, resolution=resolution)
            self._photo_depth = (name, estimator)
        estimator = self._photo_depth[1]
        estimator.model.prep_lower_bound = resolution
        return estimator

    def ensure_photo_assets_ready(self, model: str = "v2") -> None:
        """Fast local check before preempting active GPU video jobs for a photo request."""
        name = PHOTO_MODELS[model]
        if not (self.config.nunif_dir / "iw3" / "__init__.py").is_file():
            raise FileNotFoundError("nunif")
        if self.config.conversion_error:
            raise RuntimeError(self.config.conversion_error)
        level = _stereo_divergence_level(self.config.divergence)
        method = self.config.stereo_method
        stereo_loaded = (method, level) in self._stereo_models
        depth_loaded = self._photo_depth is not None and self._photo_depth[0] == name
        if stereo_loaded and depth_loaded:
            return
        self._prefetch_nunif_assets(
            str(self._resolve_hub_model_dir()),
            depth_models=[] if depth_loaded else [name],
            stereo_methods=[] if stereo_loaded else [method],
            divergence=self.config.divergence,
            local_only=True,
            check_only=True,
        )

    def photo_sbs(self, photo: Image.Image, model: str = "v2") -> Image.Image | None:
        """One independent exposure. No video history, HLS job or retained cache."""
        name = PHOTO_MODELS[model]
        if not (self.config.nunif_dir / "iw3" / "__init__.py").is_file():
            raise FileNotFoundError("nunif")
        self._ensure_runtime_ready()
        if not self._lock.acquire(blocking=False):
            return None  # An active video owns the models. Keep the 2D image visible.
        benchmark = torch.backends.cudnn.benchmark
        estimator = rgb = raw = depth = pair = None
        try:
            # Photos rarely repeat the same shape. Autotuning every resolution
            # can cost seconds. Restore the video setting before releasing the lock.
            torch.backends.cudnn.benchmark = False
            resolution = 518 if min(photo.size) < 720 else 770
            # Prime the shared stereo cache locally so synthesis cannot trigger
            # a network download on behalf of a headset.
            self._get_stereo_model(self.config.stereo_method, self.config.divergence, local_only=True)
            estimator = self._photo_estimator(name, resolution)
            with torch.inference_mode():
                rgb = torch.from_numpy(np.array(photo)).to("cuda:0", dtype=torch.float32)
                rgb = rgb.permute(2, 0, 1).unsqueeze(0).div_(255)
                raw = estimator.infer(rgb, tta=True, low_vram=True, depth_aa=True,
                                      edge_dilation=self.config.edge_dilation).float()
                # Normalize just this image, bypassing the video's temporal scaler.
                lo, hi = torch.aminmax(raw)
                depth = (raw - lo) / (hi - lo).clamp_min(1e-6)
                convergence = self.config.convergence
                depth = ShotConvergence(convergence, 1).apply(rgb, depth)
                _, _, pair = self._synthesize_batch(rgb, depth, "sbs", self.config.divergence, convergence)
                pixels = pair[0].mul(255).round().byte().permute(1, 2, 0).cpu().numpy()
                return Image.fromarray(pixels)
        except Exception as exc:
            if is_cuda_oom_error(exc):
                self._photo_depth = None
                estimator = rgb = raw = depth = pair = None
                traceback.clear_frames(exc.__traceback__)
                gc.collect()
                if torch.cuda.is_available():
                    torch.cuda.empty_cache()
            raise
        finally:
            torch.backends.cudnn.benchmark = benchmark
            self._lock.release()

    def _save_preview_bundle(
        self,
        job_dir: Path,
        left_chw: torch.Tensor,
        right_chw: torch.Tensor,
        composed_chw: torch.Tensor,
        depth_1hw: torch.Tensor,
    ) -> None:
        H, W = left_chw.shape[-2:]
        if depth_1hw.shape[-2:] != (H, W):
            depth_resized = F.interpolate(
                depth_1hw.unsqueeze(0), size=(H, W), mode="bilinear", align_corners=True
            ).squeeze(0)
        else:
            depth_resized = depth_1hw

        sbs_np = composed_chw.clamp(0, 1).mul(255).round().to(torch.uint8).permute(1, 2, 0).cpu().numpy()
        depth_np = colorize_depth_map(depth_resized.squeeze(0).clamp(0, 1).cpu().numpy())
        anaglyph_chw = self._dubois_anaglyph(left_chw.float(), right_chw.float())
        ana_np = anaglyph_chw.clamp(0, 1).mul(255).round().to(torch.uint8).permute(1, 2, 0).cpu().numpy()

        Image.fromarray(sbs_np).save(job_dir / "preview_sbs.png", compress_level=3)
        Image.fromarray(depth_np).save(job_dir / "preview_depth.png", compress_level=3)
        Image.fromarray(ana_np).save(job_dir / "preview_anaglyph.png", compress_level=3)

    def select_pico_realtime_height(
        self, media: ResolvedMedia, quality_preset: QualityPreset, *,
        divergence: float | None, convergence: float | None, auto_convergence: bool,
        cancel_event: threading.Event, preempt_event: threading.Event,
    ) -> int:
        """Measure full decode/inference/encode throughput before exposing the first HLS segment."""
        base = self.build_render_plan(media, quality_preset, "sbs", output_profile="pico_space_pro")
        key = (media.width, media.height, base, quality_preset, divergence, convergence, auto_convergence)
        cached = self._pico_levels.get(key)
        if cached and time.monotonic() < cached[0]:
            return cached[1]
        # Short clips would finish before a meaningful warm sample can be taken.
        if media.duration_seconds * base.output_fps < 48:
            return base.max_eye_height
        self._ensure_runtime_ready()
        seen = set()
        selected = EYE_HEIGHT_LADDER[-1]
        for level in EYE_HEIGHT_LADDER:
            if cancel_event.is_set() or preempt_event.is_set():
                return 0
            dims = self.resolve_output_dimensions(media.width, media.height, "sbs", quality_preset,
                                                  output_profile="pico_space_pro", realtime_eye_height=level)[2:]
            if dims in seen:
                continue
            seen.add(dims)
            plan = self.build_render_plan(media, quality_preset, "sbs", output_profile="pico_space_pro",
                                          realtime_eye_height=level)
            # Use the in-memory seek encoder. Never expose probe segments, previews or counters to clients.
            # Warm up the model and the CUDA kernels, then sample at most 80 more frames.
            anchor = last = None

            def sample(snap: ProgressSnapshot) -> None:
                nonlocal anchor, last
                if snap.frames_processed >= 16:
                    if anchor is None:
                        anchor = snap
                    # Include encoder drain. Counting only GPU submissions overestimates
                    # throughput when the encoder still has several batches in flight.
                    last = snap

            try:
                self._convert_to_hls_once(
                    media=media, job_dir=None, stereo_mode="sbs", effective_stereo="sbs", plan=plan,
                    divergence=divergence, convergence=convergence, cancel_event=cancel_event, on_progress=sample,
                    quality_preset=quality_preset, max_seconds=min(media.duration_seconds, 96 / plan.output_fps),
                    is_native_3d=False, preempt_event=preempt_event, auto_convergence=auto_convergence,
                    start_seconds=0.0, on_segment=lambda *_: None,
                )
            except Exception as exc:
                if cancel_event.is_set() or preempt_event.is_set():
                    return 0
                if not is_cuda_oom_error(exc):
                    raise
                with self._lock:
                    self._release_cached_models_for_oom()
                gc.collect()
                torch.cuda.empty_cache()
                continue
            if preempt_event.is_set() or cancel_event.is_set():
                return 0
            if anchor is None or last is None or last.elapsed_seconds <= anchor.elapsed_seconds:
                continue
            fps = (last.frames_processed - anchor.frames_processed) / (last.elapsed_seconds - anchor.elapsed_seconds)
            logger.info("PICO realtime probe %dx%d: %.1f fps, target %.1f", *dims, fps, plan.output_fps)
            if fps >= 1.10 * plan.output_fps:
                selected = level
                break
        if len(self._pico_levels) >= 32:
            self._pico_levels.pop(next(iter(self._pico_levels)))
        self._pico_levels[key] = (time.monotonic() + 300, selected)
        return selected

    def convert_to_hls(
        self,
        media: ResolvedMedia,
        job_dir: Path | None,
        stereo_mode: StereoMode,
        divergence: float | None = None,
        convergence: float | None = None,
        cancel_event: threading.Event | None = None,
        on_progress: ProgressCallback | None = None,
        quality_preset: QualityPreset = "quality",
        max_seconds: float | None = None,
        is_native_3d: bool = False,
        preempt_event: threading.Event | None = None,
        auto_convergence: bool = False,
        start_seconds: float | None = None,
        on_segment: SegmentCallback | None = None,
        audio_resume_delta_ticks: int | None = None,
        audio_duration: float | None = None,
        render_profile: RenderProfile = "realtime",
        output_profile: OutputProfile = "quest",
        realtime_eye_height: int = 0,
    ) -> ProgressSnapshot:
        """Write persistent HLS to job_dir or pipe a seek window to on_segment."""
        if (job_dir is None) != (on_segment is not None) or (job_dir is None and start_seconds is None):
            raise ValueError("In-memory seek requires a start time, a consumer and no output directory")
        if start_seconds is not None and not 0 <= start_seconds < media.duration_seconds:
            raise ValueError("Seek start outside video")
        effective_stereo: StereoMode = "2d" if is_native_3d else stereo_mode
        plan = self.build_render_plan(media, quality_preset, effective_stereo, render_profile=render_profile,
                                      output_profile=output_profile, realtime_eye_height=realtime_eye_height)
        max_attempts = 1 + max(0, int(self.config.oom_max_retries))
        preserve_live_hls = False
        live_buffered_floor = 0.0

        for attempt in range(max_attempts):
            retry_dir: Path | None = None
            segment_prefix = "seg"
            target_dir = job_dir
            effective_cb = on_progress

            if preserve_live_hls and job_dir is not None:
                retry_dir = job_dir / f"_oom_retry_{attempt}"
                if retry_dir.exists():
                    recycle_inside_cache(retry_dir, job_dir)
                retry_dir.mkdir(parents=True, exist_ok=True)
                target_dir = retry_dir
                segment_prefix = f"seg_r{attempt}"
                published_count = 0

                def _staged_progress(
                    snap: ProgressSnapshot,
                    _rdir: Path = retry_dir,
                    _floor: float = live_buffered_floor,
                ) -> None:
                    nonlocal published_count
                    if snap.hls.ended or snap.hls.buffered_seconds < _floor:
                        return
                    if snap.hls.segments_count > published_count:
                        publish_hls(_rdir, job_dir, prefix="", partial=True, minimum_seconds=_floor)
                        published_count = snap.hls.segments_count
                    if on_progress is not None:
                        on_progress(snap)

                effective_cb = _staged_progress

            try:
                if effective_stereo != "2d":
                    self._ensure_runtime_ready()
                result = self._convert_to_hls_once(
                    media=media,
                    job_dir=target_dir,
                    stereo_mode=stereo_mode,
                    effective_stereo=effective_stereo,
                    plan=plan,
                    divergence=divergence,
                    convergence=convergence,
                    cancel_event=cancel_event,
                    on_progress=effective_cb,
                    quality_preset=quality_preset,
                    max_seconds=max_seconds,
                    is_native_3d=is_native_3d,
                    preempt_event=preempt_event,
                    auto_convergence=auto_convergence,
                    segment_prefix=segment_prefix,
                    start_seconds=start_seconds,
                    on_segment=on_segment,
                    audio_resume_delta_ticks=audio_resume_delta_ticks,
                    audio_duration=audio_duration,
                )
                if retry_dir is not None:
                    published_retry = False
                    if preempt_event is None or not preempt_event.is_set():
                        result.hls = publish_hls(retry_dir, job_dir, prefix="", require_end=True,
                                                 minimum_seconds=live_buffered_floor)
                        published_retry = True
                    else:
                        retry_hls = parse_hls_playlist(retry_dir / "index.m3u8")
                        if retry_hls.exists and retry_hls.segments_count > 0 and retry_hls.buffered_seconds >= live_buffered_floor:
                            result.hls = publish_hls(retry_dir, job_dir, prefix="", partial=True,
                                                     minimum_seconds=live_buffered_floor)
                            published_retry = True
                        else:
                            # Discarded retry: preserve the live playlist's existing metadata/dimensions.
                            result.hls = parse_hls_playlist(job_dir / "index.m3u8")
                            result.out_width = 0
                            result.out_height = 0
                            result.video_codec = ""
                            result.depth_model = ""
                            result.stereo_method = ""
                    if published_retry:
                        for preview_name in ("preview_sbs.png", "preview_depth.png", "preview_anaglyph.png"):
                            src_preview = retry_dir / preview_name
                            if src_preview.exists():
                                shutil.copy2(src_preview, job_dir / preview_name)
                    recycle_inside_cache(retry_dir, job_dir)
                    if published_retry and on_progress is not None:
                        on_progress(result)
                return result
            except BaseException as exc:
                if retry_dir is not None and retry_dir.exists():
                    try:
                        recycle_inside_cache(retry_dir, job_dir)
                    except OSError:
                        pass
                if effective_stereo == "2d" or not is_cuda_oom_error(exc) or attempt + 1 >= max_attempts:
                    raise
                preserve_dims = bool(start_seconds) or job_dir is None
                next_plan = plan.degrade_for_oom(preserve_dimensions=preserve_dims)
                if next_plan is None:
                    raise
                if preserve_dims:
                    cur_dims = self.resolve_output_dimensions(
                        media.width, media.height, stereo_mode,
                        quality_preset=quality_preset, is_native_3d=is_native_3d,
                        max_eye_height_override=plan.max_eye_height,
                        render_profile=plan.render_profile,
                        output_profile=plan.output_profile,
                        max_sbs_width_override=plan.max_sbs_width or None,
                        video_codec_override=plan.video_codec,
                    )[2:]
                    nxt_dims = self.resolve_output_dimensions(
                        media.width, media.height, stereo_mode,
                        quality_preset=quality_preset, is_native_3d=is_native_3d,
                        max_eye_height_override=next_plan.max_eye_height,
                        render_profile=next_plan.render_profile,
                        output_profile=next_plan.output_profile,
                        max_sbs_width_override=next_plan.max_sbs_width or None,
                        video_codec_override=next_plan.video_codec,
                    )[2:]
                    if nxt_dims != cur_dims:
                        raise
                live_hls = parse_hls_playlist(job_dir / "index.m3u8") if job_dir is not None else None
                if live_hls and live_hls.exists and live_hls.segments_count > 0:
                    # Keep already-published HLS segments & playlist intact so playing clients never get 404.
                    preserve_live_hls = True
                    live_buffered_floor = max(live_buffered_floor, live_hls.buffered_seconds)
                elif job_dir is not None:
                    for pattern in ("seg_*.ts", "index.m3u8", "index.m3u8.tmp"):
                        for f in job_dir.glob(pattern):
                            try:
                                recycle_inside_cache(f, job_dir)
                            except OSError:
                                pass
                logger.warning(
                    "CUDA OOM during conversion (attempt %d/%d, preserve_live=%s, depth=%s@%dp stereo=%s batch=%d "
                    "eye_h=%d); clearing cache and retrying with depth=%s@%dp stereo=%s batch=%d eye_h=%d: %s",
                    attempt + 1,
                    max_attempts,
                    preserve_live_hls,
                    plan.depth_model,
                    plan.depth_resolution,
                    plan.stereo_method,
                    plan.batch_size,
                    plan.max_eye_height,
                    next_plan.depth_model,
                    next_plan.depth_resolution,
                    next_plan.stereo_method,
                    next_plan.batch_size,
                    next_plan.max_eye_height,
                    exc,
                )
                with self._lock:
                    self._release_cached_models_for_oom()
                gc.collect()
                if torch.cuda.is_available():
                    torch.cuda.empty_cache()
                plan = next_plan

        raise RuntimeError("Unreachable OOM retry exit")

    def _convert_to_hls_once(
        self,
        *,
        media: ResolvedMedia,
        job_dir: Path | None,
        stereo_mode: StereoMode,
        effective_stereo: StereoMode,
        plan: RuntimeRenderPlan,
        divergence: float | None,
        convergence: float | None,
        cancel_event: threading.Event | None,
        on_progress: ProgressCallback | None,
        quality_preset: QualityPreset,
        max_seconds: float | None,
        is_native_3d: bool,
        preempt_event: threading.Event | None,
        auto_convergence: bool,
        segment_prefix: str = "seg",
        start_seconds: float | None = None,
        on_segment: SegmentCallback | None = None,
        audio_resume_delta_ticks: int | None = None,
        audio_duration: float | None = None,
    ) -> ProgressSnapshot:
        div = float(divergence if divergence is not None else self.config.divergence)
        conv = float(convergence if convergence is not None else self.config.convergence)
        out_fps = plan.output_fps
        out_fps_rational = plan.output_fps_rational
        comfort = ShotConvergence(conv, out_fps) if auto_convergence and effective_stereo != "2d" else None
        eye_w, eye_h, out_w, out_h = self.resolve_output_dimensions(
            media.width,
            media.height,
            stereo_mode,
            quality_preset=quality_preset,
            is_native_3d=is_native_3d,
            max_eye_height_override=plan.max_eye_height,
            render_profile=plan.render_profile,
            output_profile=plan.output_profile,
            max_sbs_width_override=plan.max_sbs_width or None,
            video_codec_override=plan.video_codec,
        )
        effective_duration = media.duration_seconds - (start_seconds or 0.0)
        if max_seconds is not None and max_seconds > 0:
            effective_duration = min(effective_duration or max_seconds, max_seconds)
        total_frames_est = max(1, int(round(effective_duration * out_fps)))

        decoder_cmd = [
            self.config.ffmpeg_bin,
            # Only the media file is input. On Windows the parent may be
            # blocking on a control pipe that FFmpeg would also try to read.
            "-nostdin",
            "-hide_banner",
            "-loglevel",
            "error",
            *(["-ss", f"{start_seconds:.6f}"] if start_seconds else []),
            "-i",
            str(media.local_path),
        ]
        if max_seconds is not None and max_seconds > 0:
            decoder_cmd.extend(["-t", f"{float(max_seconds):.6f}"])

        vf_filters: list[str] = []
        if plan.fps_decimation > 1:
            # Uniform integer frame stepping (0, D, 2D, ...) avoids FFmpeg `-r` startup cadence stutter.
            vf_filters.extend(
                [
                    f"fps={media.fps_rational}",
                    f"framestep={plan.fps_decimation}",
                    f"setpts=N/(({out_fps_rational})*TB)",
                ]
            )
        if media.width != eye_w or media.height != eye_h:
            vf_filters.append(f"scale={eye_w}:{eye_h}:flags=bicubic")
        decoder_cmd.extend(["-fps_mode", "cfr", "-r", out_fps_rational])
        if vf_filters:
            decoder_cmd.extend(["-vf", ",".join(vf_filters)])
        decoder_cmd.extend(["-pix_fmt", "rgb24", "-f", "rawvideo", "pipe:1"])

        packer = self._yuv_packer if effective_stereo != "2d" else None
        hls_encoder = ProgressiveHlsEncoder(
            config=self.config,
            output_dir=job_dir,
            width=out_w,
            height=out_h,
            fps=out_fps,
            fps_rational=out_fps_rational,
            source_audio_path=media.local_path,
            has_audio=media.has_audio,
            input_pixel_format="yuv420p" if packer is not None else "rgb24",
            # Even equal-duration AAC can end a packet before the final video
            # frame. The interactive encoder pads audio and follows video EOF.
            copy_audio=False,
            video_codec=plan.video_codec,
            output_profile=plan.output_profile,
            segment_prefix=segment_prefix,
            start_seconds=start_seconds or 0.0,
            on_segment=on_segment,
            audio_resume_delta_ticks=audio_resume_delta_ticks,
            audio_duration=audio_duration,
        )

        device = torch.device("cpu" if effective_stereo == "2d" else "cuda:0")
        batch_size = max(1, plan.batch_size)
        start_time = time.perf_counter()
        frames_emitted = 0
        scene_cuts = 0
        batches_emitted = 0
        best_score = -1.0
        best_preview = None
        initial_preview_saved = False

        def snapshot(hls: HlsPlaylistProgress, final: bool = False) -> ProgressSnapshot:
            elapsed = max(1e-3, time.perf_counter() - start_time)
            fps = frames_emitted / elapsed
            return ProgressSnapshot(
                frames_processed=frames_emitted,
                total_frames=frames_emitted if final else max(total_frames_est, frames_emitted),
                elapsed_seconds=round(elapsed, 3),
                processing_fps=round(fps, 2),
                realtime_factor=round(fps / max(1.0, out_fps), 3),
                hls=hls,
                scene_cuts_detected=scene_cuts,
                depth_model=plan.depth_model,
                stereo_method=plan.stereo_method,
                video_codec=plan.video_codec,
                output_fps=out_fps,
                out_width=out_w,
                out_height=out_h,
                pico_eye_height=plan.max_eye_height if plan.output_profile == "pico_space_pro" else 0,
            )

        startup_buffer = self.config.target_prebuffer_seconds(media.duration_seconds)
        next_poll = 0.0
        latest_hls = HlsPlaylistProgress(False, 0, 0.0, False)

        def progress(count: int) -> None:
            nonlocal frames_emitted, next_poll, latest_hls
            frames_emitted += count
            if on_progress is not None:
                # Report the first playable segment and prebuffer on the first
                # eligible batch. Throttle only steady-state playlist I/O.
                now = time.perf_counter()
                if latest_hls.buffered_seconds < startup_buffer or now >= next_poll:
                    next_poll = now + 0.1
                    latest_hls = hls_encoder.poll_progress()
                on_progress(snapshot(latest_hls))

        preview_stream = torch.cuda.Stream(device=device) if device.type == "cuda" else None
        stats_stream = torch.cuda.Stream(device=device) if device.type == "cuda" else None
        previews = []
        previous_small = None

        def prepare_input(raw):
            nonlocal previous_small
            rgb = self._normalize(raw, planar=False)
            small = F.adaptive_avg_pool2d(rgb, (18, 32))
            before = torch.cat((previous_small if previous_small is not None else small[:1], small[:-1]))
            cuts = (small - before).abs().mean(dim=(1, 2, 3)).ge(self.config.scene_cut_threshold)
            if previous_small is None:
                cuts[0] = False
            previous_small = small[-1:]
            return rgb, cuts

        @torch.inference_mode()
        def write_preview(bundle, ready):
            with torch.cuda.stream(preview_stream):
                preview_stream.wait_event(ready)
                cpu = [t.cpu() for t in bundle]
            self._save_preview_bundle(job_dir, *cpu)

        def save_preview():
            if best_preview is not None:
                ready = torch.cuda.current_stream(device).record_event()
                previews.append(preview_worker.submit(write_preview, best_preview, ready))

        decode_slots = self.config.decoder_host_slots if device.type == "cuda" else 2
        if device.type == "cuda" and eye_w * eye_h > 1920 * 1080:
            decode_slots = min(decode_slots, 8)
        with self._lock, torch.inference_mode(), _live_kernel_policy(plan):
            if self._photo_depth is not None:
                self._photo_depth = None
                gc.collect()
                if torch.cuda.is_available():
                    torch.cuda.empty_cache()
            depth = None
            if effective_stereo != "2d":
                depth = (
                    self._get_depth_model(plan.depth_model, plan.depth_resolution)
                    if self._create_depth_model is not None
                    else self._depth_model
                )
                if self._create_stereo_model is not None:
                    self._get_stereo_model(plan.stereo_method, div)
                if getattr(depth, "model", None) is not None and hasattr(depth.model, "prep_lower_bound"):
                    depth.model.prep_lower_bound = plan.depth_resolution
                depth.reset()
                depth.enable_ema(decay=self.config.ema_decay, buffer_size=plan.ema_buffer_size)

            with (
                ThreadPoolExecutor(1, thread_name_prefix="spatial-preview") as preview_worker,
                FrameDecoder(
                    decoder_cmd,
                    eye_w,
                    eye_h,
                    min(4, batch_size),
                    device,
                    prepare_input if device.type == "cuda" else None,
                    num_slots=decode_slots,
                ) as decoder,
                FrameSink(hls_encoder, device) as sink,
            ):
                rgb_fifo: deque[torch.Tensor] = deque()
                ready_pairs: deque[tuple[torch.Tensor, torch.Tensor]] = deque()

                def pair_depths(depths) -> None:
                    for d_chw in depths:
                        if not rgb_fifo:
                            raise RuntimeError("Depth model returned more frames than the decoder")
                        ready_pairs.append((rgb_fifo.popleft(), d_chw.detach()))

                def flush_depth() -> None:
                    raw = depth.flush(
                        enable_amp=True,
                        edge_dilation=self.config.edge_dilation,
                        depth_aa=plan.depth_aa,
                    )
                    if raw is not None:
                        pair_depths(depth.minmax_normalize(raw))
                    pair_depths(depth.flush_minmax_normalize())
                    if rgb_fifo:
                        raise RuntimeError(f"Depth model left {len(rgb_fifo)} unmatched RGB frames")

                def emit(force: bool = False) -> None:
                    nonlocal best_score, best_preview, initial_preview_saved, batches_emitted
                    while ready_pairs and (force or len(ready_pairs) >= batch_size):
                        if cancel_event is not None and cancel_event.is_set():
                            raise InterruptedError("Conversion job cancelled")
                        pairs = [ready_pairs.popleft() for _ in range(min(batch_size, len(ready_pairs)))]
                        rgb = self._normalize(torch.stack([p[0] for p in pairs]), planar=True)
                        depths = torch.stack([p[1] for p in pairs])
                        if comfort is not None:
                            depths = comfort.apply(rgb, depths)

                        sample_preview = start_seconds is None and (not initial_preview_saved or batches_emitted % 4 == 0)
                        scores_gpu = None
                        if sample_preview:
                            stats_stream.wait_stream(torch.cuda.current_stream(device))
                            with torch.cuda.stream(stats_stream):
                                rgb.record_stream(stats_stream)
                                depths.record_stream(stats_stream)
                                scores_gpu = torch.stack((depths.std(dim=(1, 2, 3)), rgb.mean(dim=(1, 2, 3))), dim=1)

                        left, right, composed = self._synthesize_batch(
                            rgb,
                            depths,
                            effective_stereo,
                            div,
                            conv,
                            quality_preset,
                            stereo_method=plan.stereo_method,
                        )
                        packed = (
                            packer(composed)
                            if packer is not None
                            else composed.mul(255).round().to(torch.uint8).permute(0, 2, 3, 1).contiguous()
                        )
                        sink.submit(packed, cancel_event)

                        if scores_gpu is not None:
                            with torch.cuda.stream(stats_stream):
                                scores = scores_gpu.tolist()
                            winner = None
                            for i, (spread, luma) in enumerate(scores):
                                weight = 1.25 if frames_emitted + i >= min(18, total_frames_est // 5) else 0.5
                                score = spread * min(1.0, luma * 4.5) * weight
                                if score > best_score:
                                    best_score, winner = score, i
                            if winner is not None:
                                best_preview = tuple(t[winner].clone() for t in (left, right, composed, depths))

                        batches_emitted += 1
                        if not initial_preview_saved and frames_emitted >= 12:
                            save_preview()
                            initial_preview_saved = True
                        progress(len(pairs))

                def process_contiguous_depth(raw_slice: torch.Tensor, rgb_slice: torch.Tensor) -> None:
                    if len(rgb_slice) == 0:
                        return
                    for j in range(len(raw_slice)):
                        rgb_fifo.append(raw_slice[j])
                    raw_depth = self._infer_depth_chunk(
                        depth,
                        rgb_slice,
                        enable_amp=True,
                        edge_dilation=self.config.edge_dilation,
                        depth_aa=plan.depth_aa,
                    )
                    pair_depths(depth.minmax_normalize(raw_depth))
                    emit()

                for raw_batch in decoder.batches(cancel_event, preempt_event):
                    if effective_stereo == "2d":
                        sink.submit(raw_batch, cancel_event)
                        if not initial_preview_saved and start_seconds is None:
                            img = Image.fromarray(raw_batch[0].numpy())
                            for name in ("preview_sbs.png", "preview_depth.png", "preview_anaglyph.png"):
                                img.save(job_dir / name, compress_level=3)
                            initial_preview_saved = True
                        progress(len(raw_batch))
                        continue

                    raw_frames, rgb_batch, cuts = raw_batch
                    cut_flags = cuts.tolist()
                    if cancel_event is not None and cancel_event.is_set():
                        raise InterruptedError("Conversion job cancelled")
                    if preempt_event is not None and preempt_event.is_set():
                        break

                    if not any(cut_flags):
                        process_contiguous_depth(raw_frames, rgb_batch)
                    else:
                        seg_start = 0
                        for i, is_cut in enumerate(cut_flags):
                            if cancel_event is not None and cancel_event.is_set():
                                raise InterruptedError("Conversion job cancelled")
                            if preempt_event is not None and preempt_event.is_set():
                                break
                            if is_cut:
                                if i > seg_start:
                                    process_contiguous_depth(raw_frames[seg_start:i], rgb_batch[seg_start:i])
                                logger.debug(
                                    "Scene cut at input frame %d", frames_emitted + len(ready_pairs) + len(rgb_fifo)
                                )
                                scene_cuts += 1
                                flush_depth()
                                depth.reset()
                                depth.enable_ema(decay=self.config.ema_decay, buffer_size=plan.ema_buffer_size)
                                emit(force=True)
                                if comfort is not None:
                                    comfort.reset()
                                seg_start = i
                        if seg_start < len(cut_flags) and not (preempt_event is not None and preempt_event.is_set()):
                            process_contiguous_depth(raw_frames[seg_start:], rgb_batch[seg_start:])

                if effective_stereo != "2d":
                    flush_depth()
                    emit(force=True)
                    save_preview()
                final_hls = sink.finish(cancel_event)
                for future in previews:
                    future.result()

        result = snapshot(final_hls, final=True)
        if on_progress is not None:
            on_progress(result)
        return result
