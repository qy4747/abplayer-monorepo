from __future__ import annotations

from dataclasses import dataclass
from typing import Literal
from pydantic import BaseModel, Field

SourceKind = Literal["local", "bilibili", "youtube"]
JobStatus = Literal["queued", "buffering", "ready_partial", "ready_full", "error"]
StereoMode = Literal["sbs", "ou", "2d"]
QualityPreset = Literal["fast", "quality"]
ConversionMode = Literal["prewarm", "full", "priority"]
RenderProfile = Literal["realtime", "offline"]
OutputProfile = Literal["quest", "pico_space_pro"]
MetricStage = Literal["queued", "prewarming", "prewarmed_idle", "rendering", "ready_full", "error"]
IngestMode = Literal["local", "head_first", "full_fast", "weak_net_full", "native_3d_passthrough"]
JobStage = Literal[
    "queued",
    "downloading",
    "weak_net_caching",
    "rendering_prebuffer",
    "prewarmed",
    "rendering_full",
    "ready_full",
    "error",
]


@dataclass(frozen=True)
class AvmFileKey:
    movie_id: int
    file_id: int | None = None

    @property
    def uri(self) -> str:
        movie = f"avm:{self.movie_id}"
        return movie if self.file_id is None else f"{movie}:{self.file_id}"


class SpatialCapabilities(BaseModel):
    subtitle_models: list[str]
    active_subtitle_model: str
    bilingual_translate: bool = False
    translator_reason: str = "translator_unconfigured"


class HealthResponse(BaseModel):
    conversion_available: bool
    conversion_error: str
    ok: bool = True
    worker_alive: bool
    engine_state: str
    gpu: str
    gpu_profile: str = ""
    version: str
    pipeline: str
    avm_db_path: str
    avm_library_id: str
    avm_library_match: bool
    capabilities: SpatialCapabilities
    photo_upload_render: bool = True
    lan_peer_ip: str = ""
    lan_peer_active: bool = False
    lan_peer_seen: bool = False


class MetricSnapshot(BaseModel, frozen=True):
    realtime_factor: float | None
    source_fps: float | None
    output_fps: float | None
    encode_fps: float | None
    disk_bytes: int
    stage: MetricStage
    updated_at: float


class SpatialItem(BaseModel):
    id: str
    title: str
    source: SourceKind
    status: JobStatus
    progress: float = Field(ge=0.0, le=1.0)
    buffered_seconds: float = Field(ge=0.0)
    duration_seconds: float = Field(ge=0.0)
    seekable: bool
    stereo_mode: StereoMode = "sbs"
    width: int
    height: int
    fps: float
    cover_url: str
    hls_url: str
    realtime_hls_url: str | None = None
    scrub_preview: bool = False
    error: str | None = None
    created_at: str
    stage: JobStage = "queued"
    download_progress: float = Field(default=0.0, ge=0.0, le=1.0)
    ingest_mode: IngestMode = "local"
    quality_preset: QualityPreset = "fast"
    creator: str = ""
    source_uri: str = ""
    focused: bool = False
    retained: bool = False
    download_done: bool = False
    auto_convergence: bool = False
    is_native_3d: bool = False
    library_id: str = ""
    requested_preset: QualityPreset | None = None
    effective_stereo_method: str = ""
    divergence: float | None = None
    convergence: float | None = None
    mode: ConversionMode | None = None
    render_profile: RenderProfile = "realtime"
    output_profile: OutputProfile = "quest"
    metrics: MetricSnapshot | None = None


class CacheUsage(BaseModel):
    used_bytes: int
    limit_bytes: int
    configured_limit_bytes: int | None = None
    disk_free_bytes: int | None = None
    disk_constrained: bool = False


class RetainRequest(BaseModel):
    retained: bool


class SpatialItemsResponse(BaseModel):
    items: list[SpatialItem]
    cache: CacheUsage


class CreateJobRequest(BaseModel):
    source: SourceKind = "local"
    uri: str
    title: str | None = None
    stereo_mode: StereoMode = "sbs"
    divergence: float | None = Field(default=None, ge=0.5, le=6.0)
    convergence: float | None = Field(default=None, ge=0.0, le=1.0)
    quality_preset: QualityPreset | None = None
    creator: str | None = None
    cover_url: str | None = None
    duration_seconds: float | None = None
    auto_convergence: bool = False
    is_native_3d: bool = False
    focus: bool = False
    mode: ConversionMode | None = None
    render_profile: RenderProfile | None = None
    output_profile: OutputProfile = "quest"
    library_id: str = ""


class DeleteResponse(BaseModel):
    ok: bool = True


class JobMetrics(BaseModel):
    id: str
    frames_processed: int = 0
    total_frames: int = 0
    elapsed_seconds: float = 0.0
    processing_fps: float = 0.0
    realtime_factor: float = 0.0
    source_fps: float = 0.0
    output_fps: float = 0.0
    depth_model: str = ""
    stereo_method: str = ""
    video_codec: str = ""
    segments_ready: int = 0
    cache_bytes: int = 0
    scene_cuts_detected: int = 0
