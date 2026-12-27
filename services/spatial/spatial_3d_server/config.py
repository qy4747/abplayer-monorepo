from __future__ import annotations

import json
import os
import shutil
from dataclasses import dataclass, field, replace
from pathlib import Path

from .gpu_profile import (
    H264_MAX_DIM,
    GpuCapabilities,
    GpuProfile,
    build_gpu_profile,
    detect_gpu_capabilities,
    resolve_video_bitrates,
    resolve_video_codec,
)

ROOT_DIR = Path(__file__).resolve().parent.parent


def _resolve_binary(name: str) -> str:
    if bundled := os.getenv("ABPLAYER_FFMPEG_DIR"):
        return str(Path(bundled) / (name + ".exe"))
    env_override = os.getenv(f"SPATIAL_{name.upper()}_BIN")
    if env_override and Path(env_override).is_file():
        return env_override
    return shutil.which(name) or name


def _env_str(key: str) -> str | None:
    val = os.getenv(key)
    if val is None or not val.strip():
        return None
    return val.strip()


def _env_path(name: str, default: Path) -> Path:
    value = _env_str(name)
    return Path(value).expanduser() if value else default


def data_root() -> Path:
    local = _env_path("LOCALAPPDATA", Path.home() / ".local" / "share")
    return _env_path("ABPLAYER_DATA_DIR", local / "ABPlayer")


def spatial_data_dir() -> Path:
    return _env_path("SPATIAL_DATA_DIR", data_root() / "spatial")


def photo_model() -> str:
    """Desktop atomically replaces settings.json. Apply changes on the next image."""
    try:
        settings = json.loads((data_root() / "config" / "settings.json").read_text("utf-8"))
    except (FileNotFoundError, OSError, ValueError):
        return "v3"
    if isinstance(settings, dict) and str(settings.get("photo_model") or "").strip().lower() == "v2":
        return "v2"
    return "v3"


def avm_db_path() -> Path:
    return _env_path("SPATIAL_AVM_DB", data_root() / "avm" / "library.db")


def subtitle_python() -> Path:
    relative = "Scripts/python.exe" if os.name == "nt" else "bin/python"
    home = _env_path("ABPLAYER_RUNTIME_HOME", data_root())
    return _env_path("SPATIAL_SUBTITLE_PYTHON", home / "venvs" / "subtitles" / relative)


def _env_int(key: str) -> int | None:
    val = _env_str(key)
    return int(val) if val is not None else None


def _env_bool(key: str) -> bool | None:
    val = _env_str(key)
    if val is None:
        return None
    return val.lower() not in {"0", "false", "no", "off"}


@dataclass(frozen=True, slots=True)
class EffectiveRenderDefaults:
    """Unified per-profile render defaults shared by Spatial3DEngine and SpatialJobManager."""

    profile: GpuProfile
    depth_model: str
    depth_resolution: int
    depth_aa: bool
    ema_buffer_size: int
    stereo_method: str
    batch_size: int
    max_eye_height: int
    max_sbs_width: int
    video_codec: str
    explicit_batch_size: bool


def _positive_dim(value: int | None, fallback: int, minimum: int = 256) -> int:
    if value is None or value <= 0:
        return max(minimum, int(fallback))
    return max(minimum, int(value))


@dataclass(slots=True)
class ServerConfig:
    host: str = field(default_factory=lambda: os.getenv("SPATIAL_HOST", "0.0.0.0"))
    port: int = field(default_factory=lambda: int(os.getenv("SPATIAL_PORT", "8790")))
    root_dir: Path = field(default_factory=lambda: ROOT_DIR)
    cache_dir: Path = field(default_factory=lambda: _env_path("SPATIAL_CACHE_DIR", spatial_data_dir() / "cache"))
    samples_dir: Path = field(default_factory=lambda: _env_path("SPATIAL_SAMPLES_DIR", spatial_data_dir() / "samples"))
    models_dir: Path = field(default_factory=lambda: _env_path("SPATIAL_MODELS_DIR", spatial_data_dir() / "models"))
    nunif_dir: Path = field(
        default_factory=lambda: _env_path("SPATIAL_NUNIF_DIR", spatial_data_dir() / "vendor" / "nunif")
    )

    # LRU cache quota (default 10 GiB)
    max_cache_bytes: int = field(
        default_factory=lambda: int(float(os.getenv("SPATIAL_MAX_CACHE_GB", "10.0")) * (1024**3))
    )

    # One independent GOP per segment, shared by sequential and random-access playback.
    segment_seconds: float = field(default_factory=lambda: float(os.getenv("SPATIAL_SEGMENT_SECONDS", "1.0")))
    prebuffer_seconds: float = field(default_factory=lambda: float(os.getenv("SPATIAL_PREBUFFER_SECONDS", "8.0")))
    prebuffer_ratio_cap: float = field(default_factory=lambda: float(os.getenv("SPATIAL_PREBUFFER_RATIO", "0.45")))
    prewarm_slice_seconds: float = field(
        default_factory=lambda: float(os.getenv("SPATIAL_PREWARM_SLICE_SECONDS", "10.0"))
    )
    ultra_long_threshold_seconds: float = field(
        default_factory=lambda: float(os.getenv("SPATIAL_ULTRA_LONG_SECONDS", "1800.0"))
    )

    # Hardware profile mode: auto | ultra | balanced | lite
    gpu_profile: str = field(default_factory=lambda: os.getenv("SPATIAL_GPU_PROFILE", "auto"))

    # Profile-governed 2D->3D depth/stereo/runtime defaults (None = inherit from env or resolved GpuProfile)
    depth_model: str | None = None
    fast_depth_model: str | None = None
    depth_resolution: int | None = None
    fast_depth_resolution: int | None = None
    depth_aa: bool | None = None
    fast_depth_aa: bool | None = None
    edge_dilation: int = field(default_factory=lambda: int(os.getenv("SPATIAL_EDGE_DILATION", "2")))
    ema_decay: float = field(default_factory=lambda: float(os.getenv("SPATIAL_EMA_DECAY", "0.92")))
    ema_buffer_size: int | None = None
    fast_ema_buffer_size: int | None = None
    scene_cut_threshold: float = field(default_factory=lambda: float(os.getenv("SPATIAL_SCENE_THRESHOLD", "0.32")))
    prewarm_gpu: bool = field(default_factory=lambda: os.getenv("SPATIAL_PREWARM_GPU", "0") == "1")
    cudnn_benchmark: bool | None = None
    adaptive_high_fps: bool = field(default_factory=lambda: os.getenv("SPATIAL_ADAPTIVE_HIGH_FPS", "1") != "0")
    oom_max_retries: int = field(default_factory=lambda: int(os.getenv("SPATIAL_OOM_MAX_RETRIES", "2")))
    decoder_host_slots: int | None = None

    # Neural stereo view synthesis & disocclusion handling (mlbw_l2 / mlbw_l2s / row_flow_v3_sym / row_flow_v3)
    stereo_method: str | None = None
    fast_stereo_method: str | None = None
    divergence: float = field(default_factory=lambda: float(os.getenv("SPATIAL_DIVERGENCE", "2.0")))
    convergence: float = field(default_factory=lambda: float(os.getenv("SPATIAL_CONVERGENCE", "0.5")))
    preserve_screen_border: bool = field(
        default_factory=lambda: os.getenv("SPATIAL_PRESERVE_BORDER", "1") != "0"
    )
    stereo_batch_size: int | None = None
    max_eye_height: int | None = None
    fast_max_eye_height: int | None = None
    realtime_max_sbs_width: int | None = None
    offline_max_eye_height: int | None = None
    offline_fast_max_eye_height: int | None = None
    offline_max_sbs_width: int | None = None

    # Constructor-only injection for synthetic encodes. Never read from settings or requests.
    allow_software_for_tests: bool = False
    video_codec: str | None = None
    offline_video_codec: str | None = None
    nvenc_preset: str | None = None
    nvenc_cq: int = field(default_factory=lambda: int(os.getenv("SPATIAL_NVENC_CQ", "20")))
    video_bitrate: str | None = None
    video_maxrate: str | None = None
    video_bufsize: str | None = None
    audio_bitrate: str = field(default_factory=lambda: os.getenv("SPATIAL_AUDIO_BITRATE", "192k"))

    ffmpeg_bin: str = field(default_factory=lambda: _resolve_binary("ffmpeg"))
    ffprobe_bin: str = field(default_factory=lambda: _resolve_binary("ffprobe"))

    _gpu_capabilities: GpuCapabilities = field(init=False, repr=False)
    _resolved_gpu_profile: GpuProfile = field(init=False, repr=False)
    _offline_gpu_profile: GpuProfile = field(init=False, repr=False)
    _explicit_fields: frozenset[str] = field(init=False, repr=False)
    _explicit_video_bitrate: bool = field(init=False, repr=False)

    def __post_init__(self) -> None:
        os.environ.setdefault("NUNIF_HOME", str(self.models_dir))
        os.environ.setdefault("TORCH_HOME", str(self.models_dir / "torch"))
        os.environ.setdefault("HF_HOME", str(self.models_dir / "huggingface"))
        caps = detect_gpu_capabilities(self.ffmpeg_bin)
        profile = build_gpu_profile(self.gpu_profile, caps, self.ffmpeg_bin)
        # Offline full-cache follows the real detected GPU hardware so lowering the
        # realtime "实时 3D 效果" throttle never degrades offline full-cache quality.
        # In CPU-only test environments without CUDA, follow the requested profile.
        offline_mode = "auto" if caps.cuda_available else self.gpu_profile
        offline_profile = build_gpu_profile(offline_mode, caps, self.ffmpeg_bin)
        self._gpu_capabilities = caps
        self._resolved_gpu_profile = profile
        self._offline_gpu_profile = offline_profile

        explicit: set[str] = set()

        if self.depth_model is not None or _env_str("SPATIAL_DEPTH_MODEL") is not None:
            explicit.add("depth_model")
        if self.depth_model is None:
            self.depth_model = _env_str("SPATIAL_DEPTH_MODEL") or profile.depth_model

        if self.fast_depth_model is not None or _env_str("SPATIAL_FAST_DEPTH_MODEL") is not None:
            explicit.add("fast_depth_model")
        if self.fast_depth_model is None:
            self.fast_depth_model = _env_str("SPATIAL_FAST_DEPTH_MODEL") or profile.fast_depth_model

        if self.depth_resolution is not None or _env_int("SPATIAL_DEPTH_RESOLUTION") is not None:
            explicit.add("depth_resolution")
        if self.depth_resolution is None:
            env_val = _env_int("SPATIAL_DEPTH_RESOLUTION")
            self.depth_resolution = env_val if env_val is not None else profile.depth_resolution

        if self.fast_depth_resolution is not None or _env_int("SPATIAL_FAST_DEPTH_RESOLUTION") is not None:
            explicit.add("fast_depth_resolution")
        if self.fast_depth_resolution is None:
            env_val = _env_int("SPATIAL_FAST_DEPTH_RESOLUTION")
            self.fast_depth_resolution = env_val if env_val is not None else profile.fast_depth_resolution

        if self.depth_aa is not None or _env_bool("SPATIAL_DEPTH_AA") is not None:
            explicit.add("depth_aa")
        if self.depth_aa is None:
            env_val = _env_bool("SPATIAL_DEPTH_AA")
            self.depth_aa = env_val if env_val is not None else profile.depth_aa

        if self.fast_depth_aa is not None or _env_bool("SPATIAL_FAST_DEPTH_AA") is not None:
            explicit.add("fast_depth_aa")
        if self.fast_depth_aa is None:
            env_val = _env_bool("SPATIAL_FAST_DEPTH_AA")
            self.fast_depth_aa = env_val if env_val is not None else profile.fast_depth_aa

        if self.ema_buffer_size is not None or _env_int("SPATIAL_EMA_BUFFER") is not None:
            explicit.add("ema_buffer_size")
        if self.ema_buffer_size is None:
            env_val = _env_int("SPATIAL_EMA_BUFFER")
            self.ema_buffer_size = env_val if env_val is not None else profile.ema_buffer_size

        if self.fast_ema_buffer_size is not None or _env_int("SPATIAL_FAST_EMA_BUFFER") is not None:
            explicit.add("fast_ema_buffer_size")
        if self.fast_ema_buffer_size is None:
            env_val = _env_int("SPATIAL_FAST_EMA_BUFFER")
            self.fast_ema_buffer_size = env_val if env_val is not None else profile.fast_ema_buffer_size

        if self.stereo_method is not None or _env_str("SPATIAL_STEREO_METHOD") is not None:
            explicit.add("stereo_method")
        if self.stereo_method is None:
            self.stereo_method = _env_str("SPATIAL_STEREO_METHOD") or profile.stereo_method

        if self.fast_stereo_method is not None or _env_str("SPATIAL_FAST_STEREO_METHOD") is not None:
            explicit.add("fast_stereo_method")
        if self.fast_stereo_method is None:
            self.fast_stereo_method = _env_str("SPATIAL_FAST_STEREO_METHOD") or profile.fast_stereo_method

        if self.stereo_batch_size is not None or _env_int("SPATIAL_BATCH_SIZE") is not None:
            explicit.add("stereo_batch_size")
        if self.stereo_batch_size is None:
            env_val = _env_int("SPATIAL_BATCH_SIZE")
            self.stereo_batch_size = env_val if env_val is not None else profile.stereo_batch_size

        for name in ("max_eye_height", "fast_max_eye_height", "realtime_max_sbs_width",
                     "offline_max_eye_height", "offline_fast_max_eye_height", "offline_max_sbs_width"):
            if getattr(self, name) is not None or _env_int("SPATIAL_" + name.upper()) is not None:
                explicit.add(name)

        if self.max_eye_height is None:
            env_val = _env_int("SPATIAL_MAX_EYE_HEIGHT")
            self.max_eye_height = _positive_dim(env_val, profile.max_eye_height, minimum=128)
        else:
            self.max_eye_height = _positive_dim(self.max_eye_height, profile.max_eye_height, minimum=128)
        if self.fast_max_eye_height is None:
            env_val = _env_int("SPATIAL_FAST_MAX_EYE_HEIGHT")
            self.fast_max_eye_height = _positive_dim(env_val, profile.fast_max_eye_height, minimum=128)
        else:
            self.fast_max_eye_height = _positive_dim(self.fast_max_eye_height, profile.fast_max_eye_height, minimum=128)

        rt_sbs_env = _env_int("SPATIAL_REALTIME_MAX_SBS_WIDTH")
        self.realtime_max_sbs_width = _positive_dim(
            self.realtime_max_sbs_width if self.realtime_max_sbs_width is not None else rt_sbs_env,
            profile.realtime_max_sbs_width,
        )

        off_eye_env = _env_int("SPATIAL_OFFLINE_MAX_EYE_HEIGHT")
        explicit_offline_eye_h = (
            (self.offline_max_eye_height is not None and self.offline_max_eye_height > 0)
            or (off_eye_env is not None and off_eye_env > 0)
        )
        self.offline_max_eye_height = _positive_dim(
            self.offline_max_eye_height if self.offline_max_eye_height is not None else off_eye_env,
            offline_profile.offline_max_eye_height,
            minimum=128,
        )
        off_fast_eye_env = _env_int("SPATIAL_OFFLINE_FAST_MAX_EYE_HEIGHT")
        self.offline_fast_max_eye_height = _positive_dim(
            self.offline_fast_max_eye_height if self.offline_fast_max_eye_height is not None else off_fast_eye_env,
            offline_profile.offline_fast_max_eye_height,
            minimum=128,
        )
        off_sbs_env = _env_int("SPATIAL_OFFLINE_MAX_SBS_WIDTH")
        self.offline_max_sbs_width = _positive_dim(
            self.offline_max_sbs_width if self.offline_max_sbs_width is not None else off_sbs_env,
            offline_profile.offline_max_sbs_width,
        )

        if self.cudnn_benchmark is None:
            env_val = _env_bool("SPATIAL_CUDNN_BENCHMARK")
            self.cudnn_benchmark = env_val if env_val is not None else profile.cudnn_benchmark

        if self.decoder_host_slots is None:
            env_val = _env_int("SPATIAL_DECODER_SLOTS")
            self.decoder_host_slots = env_val if env_val is not None else profile.decoder_host_slots

        if self.nvenc_preset is None:
            self.nvenc_preset = _env_str("SPATIAL_NVENC_PRESET") or profile.nvenc_preset

        self._explicit_video_bitrate = any(
            v is not None for v in (self.video_bitrate, self.video_maxrate, self.video_bufsize)
        ) or any(
            _env_str(k) is not None for k in ("SPATIAL_VIDEO_BITRATE", "SPATIAL_VIDEO_MAXRATE", "SPATIAL_VIDEO_BUFSIZE")
        )
        self.video_bitrate = self.video_bitrate or _env_str("SPATIAL_VIDEO_BITRATE") or "28M"
        self.video_maxrate = self.video_maxrate or _env_str("SPATIAL_VIDEO_MAXRATE") or "42M"
        self.video_bufsize = self.video_bufsize or _env_str("SPATIAL_VIDEO_BUFSIZE") or "56M"

        explicit_codec = self.video_codec or _env_str("SPATIAL_VIDEO_CODEC")
        requested = explicit_codec or "auto"
        self.video_codec = resolve_video_codec(
            profile.video_codec if requested.lower() == "auto" else requested,
            caps, self.ffmpeg_bin, allow_software_for_tests=self.allow_software_for_tests,
        )
        if self.offline_video_codec is not None:
            off_req = self.offline_video_codec.strip()
            self.offline_video_codec = resolve_video_codec(
                offline_profile.video_codec if off_req.lower() == "auto" else off_req,
                caps, self.ffmpeg_bin, allow_software_for_tests=self.allow_software_for_tests,
            )
        elif explicit_codec and explicit_codec.lower() != "auto":
            self.offline_video_codec = self.video_codec
        else:
            self.offline_video_codec = resolve_video_codec(
                offline_profile.video_codec,
                caps, self.ffmpeg_bin, allow_software_for_tests=self.allow_software_for_tests,
            )
        if self.video_codec == "h264_nvenc":
            self.realtime_max_sbs_width = min(int(self.realtime_max_sbs_width), H264_MAX_DIM)
        if self.offline_video_codec == "h264_nvenc":
            self.offline_max_sbs_width = min(int(self.offline_max_sbs_width), H264_MAX_DIM)
            if not explicit_offline_eye_h:
                self.offline_max_eye_height = min(int(self.offline_max_eye_height), 1080)

        self._explicit_fields = frozenset(explicit)
        if not self.video_codec:
            self.prewarm_gpu = False

    @property
    def conversion_error(self) -> str:
        return "" if self.video_codec else "需要 NVIDIA 显卡（CUDA 和 NVENC）"

    @property
    def gpu_capabilities(self) -> GpuCapabilities:
        return self._gpu_capabilities

    @property
    def resolved_gpu_profile(self) -> GpuProfile:
        return self._resolved_gpu_profile

    @property
    def offline_gpu_profile(self) -> GpuProfile:
        return self._offline_gpu_profile

    def resolve_render_defaults(self, quality_preset: str, render_profile: str = "realtime",
                                output_profile: str = "quest", realtime_eye_height: int = 0) -> EffectiveRenderDefaults:
        base = self._render_defaults(quality_preset, render_profile)
        if output_profile != "pico_space_pro":
            return base
        # Full-SBS limits, never upscale smaller sources. Keep explicit operator limits.
        height, width = base.max_eye_height, base.max_sbs_width
        if base.video_codec == "hevc_nvenc":
            height, width = {"ultra": (2160, 7680), "balanced": (1440, 5120)}.get(
                base.profile.tier, (height, width))
        if realtime_eye_height > 0 and render_profile == "realtime":
            height = min(height, realtime_eye_height)
            width = min(width, realtime_eye_height * 32 // 9)
        eye_key = ("offline_" if render_profile == "offline" else "") + (
            "fast_max_eye_height" if quality_preset == "fast" else "max_eye_height")
        if eye_key in self._explicit_fields:
            height = min(height, base.max_eye_height)
        if render_profile + "_max_sbs_width" in self._explicit_fields:
            width = min(width, base.max_sbs_width)
        return replace(base, max_eye_height=height, max_sbs_width=width)

    def _render_defaults(self, quality_preset: str, render_profile: str) -> EffectiveRenderDefaults:
        """Single source of truth for realtime vs offline render parameters."""
        is_fast = quality_preset == "fast"
        is_offline = render_profile == "offline"
        if is_offline:
            hw = self._offline_gpu_profile

            def _pick(name: str):
                return getattr(self, name) if name in self._explicit_fields else getattr(hw, name)

            return EffectiveRenderDefaults(
                profile=hw,
                depth_model=_pick("fast_depth_model" if is_fast else "depth_model"),
                depth_resolution=int(_pick("fast_depth_resolution" if is_fast else "depth_resolution")),
                depth_aa=bool(_pick("fast_depth_aa" if is_fast else "depth_aa")),
                ema_buffer_size=int(_pick("fast_ema_buffer_size" if is_fast else "ema_buffer_size")),
                stereo_method=_pick("fast_stereo_method" if is_fast else "stereo_method"),
                batch_size=max(1, int(_pick("stereo_batch_size"))),
                max_eye_height=int(self.offline_fast_max_eye_height if is_fast else self.offline_max_eye_height),
                max_sbs_width=int(self.offline_max_sbs_width),
                video_codec=self.offline_video_codec or self.video_codec or "",
                explicit_batch_size="stereo_batch_size" in self._explicit_fields,
            )
        return EffectiveRenderDefaults(
            profile=self._resolved_gpu_profile,
            depth_model=self.fast_depth_model if is_fast else self.depth_model,
            depth_resolution=int(self.fast_depth_resolution if is_fast else self.depth_resolution),
            depth_aa=bool(self.fast_depth_aa if is_fast else self.depth_aa),
            ema_buffer_size=int(self.fast_ema_buffer_size if is_fast else self.ema_buffer_size),
            stereo_method=self.fast_stereo_method if is_fast else self.stereo_method,
            batch_size=max(1, int(self.stereo_batch_size)),
            max_eye_height=int(self.fast_max_eye_height if is_fast else self.max_eye_height),
            max_sbs_width=int(self.realtime_max_sbs_width),
            video_codec=self.video_codec or "",
            explicit_batch_size="stereo_batch_size" in self._explicit_fields,
        )

    def effective_video_bitrates(self, width: int, height: int, fps: float,
                                  output_profile: str = "quest") -> tuple[str, str, str]:
        return resolve_video_bitrates(
            width,
            height,
            fps,
            base_bitrate=self.video_bitrate or "28M",
            base_maxrate=self.video_maxrate or "42M",
            base_bufsize=self.video_bufsize or "56M",
            auto_scale=not self._explicit_video_bitrate,
            **({"max_auto_mbps": 160} if output_profile == "pico_space_pro" else {}),
        )

    def ensure_dirs(self) -> None:
        self.cache_dir.mkdir(parents=True, exist_ok=True)
        self.samples_dir.mkdir(parents=True, exist_ok=True)

    def target_prebuffer_seconds(self, duration_seconds: float) -> float:
        if duration_seconds <= 0:
            return self.prebuffer_seconds
        # For short clips, cap prebuffer at prebuffer_ratio_cap * duration (at least 1 segment)
        short_cap = max(self.segment_seconds, duration_seconds * self.prebuffer_ratio_cap)
        return min(self.prebuffer_seconds, short_cap, duration_seconds)
