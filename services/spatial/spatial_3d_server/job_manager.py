from __future__ import annotations

from . import bili_http

import bisect
import errno
import inspect
import json
import logging
import os
import re
import shutil
import threading
import time
import uuid
from contextlib import contextmanager
from dataclasses import dataclass, field
from datetime import datetime, timezone
from fractions import Fraction
from pathlib import Path
from typing import Any, Callable, Iterator, Protocol, Sequence
from urllib.parse import quote

from .cache_manager import (
    DISK_FULL_USER_MESSAGE,
    NO_SPACE_MARKERS,
    CacheCapacityError,
    CacheEntryInfo,
    CacheInventory,
    CacheManager,
    CacheRemovalError,
    is_no_space_error,
)
from .config import ServerConfig
from .models import (
    CreateJobRequest,
    IngestMode,
    JobMetrics,
    MetricSnapshot,
    MetricStage,
    QualityPreset,
    RenderProfile,
    OutputProfile,
    SourceKind,
    SpatialItem,
    StereoMode,
)
from .pipeline.engine import ProgressCallback, ProgressSnapshot
from .pipeline.hls_writer import (
    HlsPlaylistProgress,
    HlsPlaylistReader,
    TsCcAligner,
    parse_hls_playlist,
    probe_segment_bounds,
    probe_stream_durations,
    publish_hls,
    segment_frames,
)
from .realtime import SEEK_IDLE_SECONDS, SeekWindow, SegmentCache, SequentialRead, Timeline
from .recycle import recycle_inside_cache
from .sources import (
    ResolvedMedia,
    SourceRegistry,
    avm_identity,
    extract_cover_thumbnail,
    probe_video_file,
    registered_file,
    lookup_avm_file,
    parse_avm_uri,
    unwrap_spatial_stream_uri,
)

logger = logging.getLogger(__name__)

STALE_SEGMENT_GRACE_SECONDS = 30.0
_RESUME_AUDIO_OVERRUN_MAX_TICKS = round(0.05 * 90000)
_NO_SPACE_MARKERS = NO_SPACE_MARKERS
_PIPE_WRITE_MARKERS = (
    "ffmpeg hls encoder pipe closed",
    "ffmpeg hls encoder exited",
    "dash 音视频合流失败",
    "预热片段封装失败",
)


_is_no_space_error = is_no_space_error


def _is_local_write_pipe_error(exc: BaseException | None) -> bool:
    """True only for local encoder/muxer pipe failures that can mask ENOSPC (never network errors)."""
    seen: set[int] = set()
    cur: BaseException | None = exc
    while cur is not None and id(cur) not in seen:
        seen.add(id(cur))
        if isinstance(cur, (ConnectionError, TimeoutError)):
            return False
        if isinstance(cur, BrokenPipeError):
            return True
        text = str(cur).lower()
        if any(marker in text for marker in _PIPE_WRITE_MARKERS):
            return True
        cur = cur.__cause__ or cur.__context__
    return False


@dataclass(slots=True)
class _ResumePlan:
    base_entries: tuple[tuple[str, float, int], ...]
    base_seconds: float
    base_frames: int
    start_seconds: float
    audio_resume_delta_ticks: int
    audio_duration: float | None
    cc_aligner: TsCcAligner

_BV_RE = re.compile(r"(BV[0-9A-Za-z]{10})")
_URL_RE = re.compile(r"(https?://[^\s\u3000\"'<>\]】]+)")
_PAGE_RE = re.compile(r"[?&]p=(\d+)")


def fallback_extract_clean_uri(raw_text: str) -> tuple[SourceKind, str, int]:
    """Fallback share-text & URL extractor used if `online_feeds.extract_clean_uri` is unavailable."""
    text = (raw_text or "").strip()
    if not text:
        return "local", "", 1
    if Path(text).is_absolute() or text.lower().startswith("file:///"):
        return "local", text, 1

    page = 1
    pm = _PAGE_RE.search(text)
    if pm:
        try:
            page = max(1, int(pm.group(1)))
        except ValueError:
            page = 1

    url_match = _URL_RE.search(text)
    if url_match:
        url = url_match.group(1).rstrip(".,;!)）】")
        low = url.lower()
        if "bilibili.com" in low or "b23.tv" in low or "bili2233.cn" in low:
            bv = _BV_RE.search(url)
            if bv:
                canon = f"https://www.bilibili.com/video/{bv.group(1)}"
                if page > 1:
                    canon += f"?p={page}"
                return "bilibili", canon, page
            return "bilibili", url, page

    bv_match = _BV_RE.search(text)
    if bv_match and not Path(text).is_absolute():
        canon = f"https://www.bilibili.com/video/{bv_match.group(1)}"
        if page > 1:
            canon += f"?p={page}"
        return "bilibili", canon, page

    return "local", text, 1


def extract_uri_with_online_feeds(raw_text: str) -> tuple[SourceKind, str, int]:
    try:
        from .online_feeds import extract_clean_uri

        kind, uri, page = extract_clean_uri(raw_text)
        if kind in {"local", "bilibili"}:
            return kind, uri, int(page or 1)
    except Exception:
        pass
    return fallback_extract_clean_uri(raw_text)


class EngineProtocol(Protocol):
    def photo_sbs(self, photo: Any, model: str = "v2") -> Any: ...

    gpu_name: str

    def warmup(self) -> None: ...

    @property
    def pipeline_description(self) -> str: ...

    def resolve_output_dimensions(self, src_w: int, src_h: int, stereo_mode: StereoMode) -> tuple[int, int, int, int]: ...

    def convert_to_hls(
        self,
        media: ResolvedMedia,
        job_dir: Path,
        stereo_mode: StereoMode,
        divergence: float | None = None,
        convergence: float | None = None,
        cancel_event: threading.Event | None = None,
        on_progress: ProgressCallback | None = None,
    ) -> ProgressSnapshot: ...


@dataclass
class JobRecord:
    item: SpatialItem
    metrics: JobMetrics
    media: ResolvedMedia | None = None
    head_media: ResolvedMedia | None = None
    published: SpatialItem | None = None
    published_metrics: JobMetrics | None = None
    estimated_bytes: int = 0
    prewarmed_done: bool = False
    download_done: bool = False
    download_active: bool = False
    rendering_active: bool = False
    order_seq: int = 0
    last_touch_ts: float = field(default_factory=time.time)
    cancel_event: threading.Event = field(default_factory=threading.Event)
    preempt_event: threading.Event = field(default_factory=threading.Event)
    done_event: threading.Event = field(default_factory=threading.Event)
    deleted: bool = False
    timeline: Timeline | None = None
    prefix: tuple[tuple[str, int], ...] = ()
    cached_ends: tuple[float, ...] = ()
    recent_rate: float = 0.0
    # Pin the probed level for the lifetime of this HLS generation, including seeks and resumes.
    pico_eye_height: int = 0
    linear: SequentialRead | None = None
    hls_source_path: Path | None = None
    hls_plan_sig: tuple[Any, ...] | None = None
    render_gen: int = 0
    last_seek_read: int = -1
    retired_segments: dict[str, float] = field(default_factory=dict)
    cleanup_failed_artifacts: bool = False
    cleaning_active: bool = False
    evicting: bool = False

    def view(self) -> SpatialItem:
        # Snapshot fields are scalars except the frozen nested metrics object.
        return (self.published or self.item).model_copy()


class SpatialJobManager:
    """Async two-stage (Download Worker + Smart Pre-Warm/Focus GPU Scheduler) job coordinator."""

    def __init__(
        self,
        config: ServerConfig,
        engine: EngineProtocol,
        feed_service: Any | None = None,
    ) -> None:
        self.config = config
        self.config.ensure_dirs()
        self.engine = engine
        self.feed_service = feed_service
        self.cache = CacheManager(config.cache_dir, config.max_cache_bytes)
        self.sources = SourceRegistry(ffprobe_bin=config.ffprobe_bin)

        self._lock = threading.RLock()
        self._admission_lock = threading.Lock()
        self._quota_lock = threading.Lock()
        self._stale_tmp_paths: list[Path] = []
        self._jobs: dict[str, JobRecord] = {}
        self._stale_segment_grace_seconds = STALE_SEGMENT_GRACE_SECONDS
        self._seek: SeekWindow | None = None
        self._seek_cache = SegmentCache()
        convert = getattr(engine, "convert_to_hls", None)
        convert_params = inspect.signature(convert).parameters.keys() if convert is not None else set()
        self._can_seek = {"start_seconds", "on_segment"} <= convert_params
        self._can_resume = {"start_seconds", "audio_resume_delta_ticks"} <= convert_params
        self._order_counter = 0
        self._scheduler_wake = threading.Event()
        self._idle_gpu_work: Callable[[Callable[[], bool]], bool] | None = None
        self._photo_requests = 0
        self._idle_gpu_active = False
        self._gpu_idle_cv = threading.Condition(self._lock)
        self._download_wake = threading.Event()
        self._stop_worker = threading.Event()
        self.gpu_startup_done = threading.Event()
        self.engine_state = "warming" if config.prewarm_gpu else "ready"
        self._prewarm_failed_snapshot: tuple[bool, tuple[tuple[str, int, int], ...]] | None = None
        self._prewarm_retry_requested = threading.Event()
        self._usage = CacheInventory.scan(self.cache.cache_dir)
        self._load_persisted_jobs()

        self._download_worker = threading.Thread(
            target=self._download_worker_loop,
            name="spatial-download-worker",
            daemon=True,
        )
        self._worker = threading.Thread(
            target=self._worker_loop,
            name="spatial-3d-worker",
            daemon=True,
        )
        self._calibrator = threading.Thread(
            target=self._calibration_loop, name="spatial-cache-calibration", daemon=True
        )
        self._download_worker.start()
        self._worker.start()
        self._calibrator.start()

    @property
    def worker_alive(self) -> bool:
        return self._worker.is_alive() and self._download_worker.is_alive()

    @property
    def used_bytes(self) -> int:
        return self._usage.used_bytes

    def _calibration_loop(self) -> None:
        while not self._stop_worker.wait(30.0):
            try:
                self.cleanup_retired_segments()
                self._sweep_stale_tmps_unlocked()
                self._calibrate_cache()
            except Exception:
                logger.exception("Cache calibration failed")

    def cleanup_retired_segments(self, *, force: bool = False) -> int:
        """Recycle obsolete .ts segments once players are no longer reading them."""
        with self._lock:
            candidates = [
                (rec, rec.render_gen) for rec in self._jobs.values()
                if not rec.deleted and not rec.rendering_active and rec.retired_segments
            ]
        total = 0
        for rec, expected_gen in candidates:
            job_dir = self.cache.job_dir(rec.item.id)
            live = parse_hls_playlist(job_dir / "index.m3u8")
            if not live.exists:
                continue
            active = {name for name, _ in live.segment_sizes}
            total += self._retire_and_sweep_stale_segments(
                rec,
                job_dir,
                active,
                force=force,
                allow_while_rendering=False,
                expected_render_gen=expected_gen,
            )
        return total

    def _retire_and_sweep_stale_segments(
        self,
        rec: JobRecord,
        job_dir: Path,
        active_names: set[str],
        *,
        force: bool = False,
        allow_while_rendering: bool = False,
        expected_render_gen: int | None = None,
    ) -> int:
        """Track obsolete .ts files in job_dir and recycle them safely without 404ing active players."""
        try:
            entries = list(os.scandir(job_dir))
        except OSError:
            return 0
        disk_ts = {
            entry.name for entry in entries
            if entry.is_file() and entry.name.endswith(".ts")
        }
        orphan_tmps = (
            [entry.name for entry in entries if entry.is_file() and entry.name.endswith(".publish.tmp")]
            if not allow_while_rendering
            else []
        )
        with self._lock:
            if (
                rec.deleted
                or (not allow_while_rendering and rec.rendering_active)
                or (expected_render_gen is not None and rec.render_gen != expected_render_gen)
            ):
                return 0
            now_mono = time.monotonic()
            for name in list(rec.retired_segments):
                if name in active_names or name not in disk_ts:
                    rec.retired_segments.pop(name, None)
            for name in disk_ts:
                if name not in active_names and name not in rec.retired_segments:
                    rec.retired_segments[name] = now_mono
            to_recycle = [
                name for name, retired_at in list(rec.retired_segments.items())
                if force or (now_mono - retired_at) >= self._stale_segment_grace_seconds
            ]
        removed = 0
        for name in to_recycle:
            with self._lock:
                if (
                    rec.deleted
                    or (not allow_while_rendering and rec.rendering_active)
                    or (expected_render_gen is not None and rec.render_gen != expected_render_gen)
                ):
                    break
                retired_at = rec.retired_segments.get(name)
                if retired_at is None:
                    continue
                if not force and (time.monotonic() - retired_at) < self._stale_segment_grace_seconds:
                    continue
            seg_path = job_dir / name
            try:
                if not seg_path.exists() or recycle_inside_cache(seg_path, self.config.cache_dir):
                    with self._lock:
                        rec.retired_segments.pop(name, None)
                        self._usage.discard(rec.item.id, name)
                    removed += 1
            except OSError as exc:
                logger.debug("Deferred stale segment cleanup %s/%s: %s", rec.item.id, name, exc)
        for tmp_name in orphan_tmps:
            with self._lock:
                if (
                    rec.deleted
                    or rec.rendering_active
                    or (expected_render_gen is not None and rec.render_gen != expected_render_gen)
                ):
                    break
            tmp_path = job_dir / tmp_name
            try:
                if tmp_path.exists():
                    recycle_inside_cache(tmp_path, self.config.cache_dir)
            except OSError:
                pass
        if removed:
            with self._lock:
                if not rec.deleted:
                    self._publish(rec)
        return removed

    def _calibrate_cache(self) -> None:
        # Never publish an old walk over concurrent segment additions or removals.
        generation = self._usage.generation
        usage = CacheInventory.scan(self.cache.cache_dir)
        with self._lock:
            if self._usage.generation != generation:
                return
            self._usage = usage
            for rec in self._jobs.values():
                if not rec.deleted and rec.metrics.cache_bytes != usage.size(rec.item.id):
                    self._publish(rec)

    def previews_removed(self, names: list[str]) -> int:
        with self._lock:
            return sum(self._usage.discard("_preview2d", name) for name in names)

    def preview_entries(self) -> dict[str, tuple[float, int]]:
        with self._lock:
            return self._usage.previews.copy()

    def preview_committed(self, name: str, size: int, mtime: float) -> None:
        with self._lock:
            self._usage.record("_preview2d", name, size, mtime)

    def _track_output(self, job_id: str, path: Path) -> None:
        # A source adapter may return a user's original file outside the cache.
        if path.parent != self.cache.cache_dir / job_id:
            return
        try:
            size = path.stat().st_size
        except FileNotFoundError:
            return
        with self._lock:
            self._usage.record(job_id, path.name, size)

    def _publish(self, rec: JobRecord) -> None:
        item, m = rec.item, rec.metrics
        stage: MetricStage
        if item.status == "error":
            stage = "error"
        elif item.status == "ready_full":
            stage = "ready_full"
        elif item.stage == "prewarmed" and not rec.rendering_active:
            stage = "prewarmed_idle"
        elif item.stage in {"rendering_prebuffer", "prewarmed"}:
            stage = "prewarming"
        elif item.stage == "rendering_full":
            stage = "rendering"
        else:
            stage = "queued"
        m.cache_bytes = self._usage.size(item.id)
        metric = MetricSnapshot(
            realtime_factor=m.realtime_factor if m.realtime_factor > 0 else None,
            source_fps=m.source_fps or None, output_fps=m.output_fps or None,
            encode_fps=m.processing_fps if m.processing_fps > 0 else None,
            disk_bytes=m.cache_bytes, stage=stage, updated_at=time.time(),
        )
        rec.published_metrics = m.model_copy()
        # Only advertise after a measured realtime run and a complete, seekable input.
        # Keep an admitted timeline stable across preemption and full-cache completion.
        if (rec.timeline is None and self._can_seek and rec.media and rec.download_done
                and item.status == "ready_partial" and not item.is_native_3d and item.stereo_mode != "2d"
                and max(m.realtime_factor, rec.recent_rate) >= 1.25 and rec.prefix):
            rec.timeline = Timeline.create(rec.media.duration_seconds, rec.media.fps_rational,
                                           m.output_fps, self.config.segment_seconds)
        realtime = (f"/api/spatial/media/{item.id}/realtime/index.m3u8"
                    if rec.timeline and item.status == "ready_partial" else None)
        preview = (not item.is_native_3d and item.stereo_mode != "2d"
                   and item.status in {"ready_partial", "ready_full"}
                   and bool((rec.media and rec.download_done) or rec.cached_ends))
        rec.published = item.model_copy(update={"metrics": metric, "effective_stereo_method": m.stereo_method,
                                                "realtime_hls_url": realtime, "scrub_preview": preview,
                                                "download_done": bool(rec.download_done or item.status == "ready_full")})
        if (item.output_profile == "pico_space_pro" and item.render_profile == "realtime"
                and item.stereo_mode == "sbs" and not item.is_native_3d and not rec.pico_eye_height
                and item.status in {"queued", "buffering"}):
            # Until GPU calibration finishes, the hardware ceiling is not a measured output size.
            rec.published.width = rec.published.height = 0

    def shutdown(self, timeout: float = 10.0) -> None:
        self._stop_worker.set()
        with self._lock:
            if self._seek:
                self._forget_seek(self._seek.job)
            for rec in self._jobs.values():
                rec.cancel_event.set()
                rec.preempt_event.set()
        self._scheduler_wake.set()
        self._download_wake.set()
        self._download_worker.join(timeout=timeout * 0.5)
        self._worker.join(timeout=timeout * 0.5)
        self._calibrator.join(timeout=timeout * 0.5)
        self._sweep_stale_tmps_unlocked()

    def _resolve_dims(
        self,
        src_w: int,
        src_h: int,
        stereo_mode: StereoMode,
        quality_preset: QualityPreset,
        is_native_3d: bool,
        render_profile: RenderProfile = "realtime",
        output_profile: OutputProfile = "quest",
        realtime_eye_height: int = 0,
    ) -> tuple[int, int, int, int]:
        fn = self.engine.resolve_output_dimensions
        sig = inspect.signature(fn)
        kwargs: dict[str, Any] = {}
        if "quality_preset" in sig.parameters:
            kwargs["quality_preset"] = quality_preset
        if "is_native_3d" in sig.parameters:
            kwargs["is_native_3d"] = is_native_3d
        if "render_profile" in sig.parameters:
            kwargs["render_profile"] = render_profile
        if "output_profile" in sig.parameters:
            kwargs["output_profile"] = output_profile
        if "realtime_eye_height" in sig.parameters:
            kwargs["realtime_eye_height"] = realtime_eye_height
        return fn(src_w, src_h, stereo_mode, **kwargs)

    def _invoke_engine_convert(
        self,
        media: ResolvedMedia,
        job_dir: Path,
        stereo_mode: StereoMode,
        divergence: float | None,
        convergence: float | None,
        cancel_event: threading.Event,
        on_progress: ProgressCallback,
        quality_preset: QualityPreset,
        max_seconds: float | None,
        is_native_3d: bool,
        preempt_event: threading.Event,
        auto_convergence: bool,
        start_seconds: float | None = None,
        audio_resume_delta_ticks: int | None = None,
        audio_duration: float | None = None,
        render_profile: RenderProfile = "realtime",
        output_profile: OutputProfile = "quest",
        realtime_eye_height: int = 0,
    ) -> ProgressSnapshot:
        fn = self.engine.convert_to_hls
        sig = inspect.signature(fn)
        kwargs: dict[str, Any] = {
            "media": media,
            "job_dir": job_dir,
            "stereo_mode": stereo_mode,
            "divergence": divergence,
            "convergence": convergence,
            "cancel_event": cancel_event,
            "on_progress": on_progress,
        }
        if "quality_preset" in sig.parameters:
            kwargs["quality_preset"] = quality_preset
        if "max_seconds" in sig.parameters:
            kwargs["max_seconds"] = max_seconds
        if "is_native_3d" in sig.parameters:
            kwargs["is_native_3d"] = is_native_3d
        if "preempt_event" in sig.parameters:
            kwargs["preempt_event"] = preempt_event
        if "auto_convergence" in sig.parameters:
            kwargs["auto_convergence"] = auto_convergence
        if start_seconds is not None and "start_seconds" in sig.parameters:
            kwargs["start_seconds"] = start_seconds
        if audio_resume_delta_ticks is not None and "audio_resume_delta_ticks" in sig.parameters:
            kwargs["audio_resume_delta_ticks"] = audio_resume_delta_ticks
        if audio_duration is not None and "audio_duration" in sig.parameters:
            kwargs["audio_duration"] = audio_duration
        if "render_profile" in sig.parameters:
            kwargs["render_profile"] = render_profile
        if "output_profile" in sig.parameters:
            kwargs["output_profile"] = output_profile
        if "realtime_eye_height" in sig.parameters:
            kwargs["realtime_eye_height"] = realtime_eye_height
        return fn(**kwargs)

    def _initial_render_labels(
        self,
        quality_preset: QualityPreset,
        effective_2d: bool,
        render_profile: RenderProfile,
    ) -> tuple[str, str, str]:
        defaults = self.config.resolve_render_defaults(quality_preset, render_profile)
        if effective_2d:
            return "none", "passthrough", defaults.video_codec
        return defaults.depth_model, defaults.stereo_method, defaults.video_codec

    def _job_meta_path(self, job_id: str) -> Path:
        return self.cache.job_dir(job_id) / "job.json"

    def _sweep_stale_tmps_unlocked(self) -> None:
        with self._lock:
            if not self._stale_tmp_paths:
                return
            pending = list(dict.fromkeys(self._stale_tmp_paths))
            self._stale_tmp_paths.clear()
        still_pending: list[Path] = []
        for path in pending:
            try:
                if path.exists() and not recycle_inside_cache(path, self.config.cache_dir):
                    still_pending.append(path)
            except Exception:
                still_pending.append(path)
        if still_pending:
            with self._lock:
                merged = list(dict.fromkeys([*still_pending, *self._stale_tmp_paths]))
                self._stale_tmp_paths = merged[-128:]

    def _persist_job(self, rec: JobRecord, *, required: bool = False, superseded: bool = False) -> None:
        if rec.deleted:
            return
        job_dir = self.cache.job_dir(rec.item.id)
        payload = {
            "item": rec.item.model_dump(exclude={"metrics"}),
            "metrics": rec.metrics.model_dump(),
            "order_seq": rec.order_seq,
            "last_touch_ts": rec.last_touch_ts,
        }
        if superseded:
            payload["superseded"] = True
        tmp_path = job_dir / f"job.json.{uuid.uuid4().hex[:8]}.tmp"
        final_path = job_dir / "job.json"
        try:
            data = json.dumps(payload, ensure_ascii=False, indent=2).encode()
            tmp_path.write_bytes(data)
            tmp_path.replace(final_path)
            self._usage.record(rec.item.id, "job.json", len(data))
        except OSError as exc:
            if tmp_path.exists():
                # Defer recycle outside self._lock so live playback never blocks on Recycle Bin I/O.
                self._stale_tmp_paths.append(tmp_path)
            if required:
                raise
            logger.warning("Failed to persist job metadata for %s: %s", rec.item.id, exc)
        self._publish(rec)

    def _load_persisted_jobs(self) -> None:
        if not self.config.cache_dir.exists():
            return
        for child in sorted(self.config.cache_dir.iterdir()):
            if not child.is_dir() or child.name == "img_proxy":
                continue
            for stale_tmp in child.glob("job.json*.tmp"):
                try:
                    recycle_inside_cache(stale_tmp, self.config.cache_dir)
                except Exception:
                    self._stale_tmp_paths.append(stale_tmp)
            meta_file = child / "job.json"
            if not meta_file.exists():
                continue
            try:
                raw = json.loads(meta_file.read_text(encoding="utf-8"))
                item = SpatialItem.model_validate(raw["item"])
                if item.id != child.name or child.resolve().parent != self.cache.cache_dir:
                    raise ValueError("job directory does not match item identity")
                if raw.get("superseded") is True and item.status == "error" and item.id == child.name:
                    if self.cache.remove_job_cache(child.name):
                        self._usage.discard(child.name)
                    else:
                        logger.warning("Superseded cache still pending recycling: %s", child.name)
                    continue
                key = parse_avm_uri(item.source_uri)
                if key and key.file_id is None:
                    legacy = lookup_avm_file(key, legacy_single_file=True)
                    if legacy:
                        key = legacy.key
                if key:
                    item.source_uri = key.uri
                metrics = JobMetrics.model_validate(raw.get("metrics") or {"id": item.id})
                item.requested_preset = item.requested_preset or item.quality_preset
                if item.status != "error":
                    playlist = parse_hls_playlist(child / "index.m3u8")
                    if playlist.ended and self._covers_duration(playlist, item.duration_seconds, item.fps):
                        item.status = "ready_full"
                        item.stage = "ready_full"
                        item.progress = 1.0
                        item.download_progress = 1.0
                        item.seekable = True
                        item.buffered_seconds = item.duration_seconds = playlist.buffered_seconds
                        metrics.segments_ready = playlist.segments_count
                    else:
                        item.status = "error"
                        item.stage = "error"
                        item.seekable = False
                        item.error = "转换中断或 HLS 缓存不完整，请重新提交"
                order_seq = int(raw.get("order_seq", 0))
                self._order_counter = max(self._order_counter, order_seq)
                rec = JobRecord(
                    item=item,
                    metrics=metrics,
                    prewarmed_done=(item.status == "ready_full"),
                    download_done=(item.status == "ready_full"),
                    order_seq=order_seq,
                    last_touch_ts=float(raw.get("last_touch_ts") or time.time()),
                )
                rec.done_event.set()
                if item.status == "ready_full":
                    rec.prefix = playlist.segment_sizes
                    rec.cached_ends = playlist.segment_ends
                    self._retire_and_sweep_stale_segments(
                        rec, child, {name for name, _ in playlist.segment_sizes}, force=True
                    )
                self._publish(rec)
                self._jobs[item.id] = rec
            except Exception as exc:
                logger.warning("Skipping unreadable cached job %s: %s", child.name, exc)

        # Repair multiple focus bits left by a crash between two metadata replaces.
        focused = sorted((r for r in self._jobs.values() if r.item.focused), key=lambda r: r.last_touch_ts)
        for stale in focused[:-1]:
            stale.item.focused = False
            if stale.item.mode == "priority":
                stale.item.mode = "full"
            self._persist_job(stale)

    @staticmethod
    def _covers_duration(playlist: HlsPlaylistProgress, duration: float, fps: float) -> bool:
        # A container can be a little longer than its video stream (AAC padding).
        tolerance = max(0.25, 2.0 / max(1.0, fps))
        return playlist.segments_count > 0 and playlist.buffered_seconds + tolerance >= duration

    def _is_evictable_locked(self, rec: JobRecord, now: float, *, exclude_job_id: str | None = None) -> bool:
        if rec.deleted or rec.evicting or rec.cleaning_active:
            return False
        if exclude_job_id is not None and rec.item.id == exclude_job_id:
            return False
        return rec.item.status in {"ready_full", "error"} and not (
            rec.item.retained
            or rec.download_active
            or rec.rendering_active
            or (rec.item.status != "error" and rec.item.focused and (now - rec.last_touch_ts) < 900.0)
        )

    def _enforce_lru_quota(
        self,
        reserve_bytes: int = 0,
        *,
        for_job_id: str | None = None,
        exclude_job_id: str | None = None,
    ) -> None:
        self._sweep_stale_tmps_unlocked()
        with self._quota_lock:
            now = time.time()
            with self._lock:
                snapshot_total = self._usage.used_bytes
                snapshot_previews = dict(self._usage.previews)
                entries = [
                    CacheEntryInfo(
                        job_id=jid,
                        path=self.cache.cache_dir / jid,
                        size_bytes=self._usage.size(jid),
                        last_touch_ts=rec.last_touch_ts,
                        evictable=self._is_evictable_locked(rec, now, exclude_job_id=exclude_job_id),
                        priority=0 if rec.item.status == "error" else 1,
                    )
                    for jid, rec in self._jobs.items()
                    if not rec.deleted
                ]
                effective_reserve = 0
                if reserve_bytes:
                    per_job = min(reserve_bytes, self.cache.max_cache_bytes // 4)
                    active_shortfall = sum(
                        max(0, per_job - e.size_bytes)
                        for e in entries
                        if self._jobs[e.job_id].item.status not in {"ready_full", "error"}
                    )
                    # Only add a new job allowance during admission (before the job is registered).
                    effective_reserve = active_shortfall if for_job_id is not None else (per_job + active_shortfall)

            def _on_preview_evicted(name: str) -> None:
                with self._lock:
                    self._usage.discard("_preview2d", name)

            def _on_before_evict(jid: str) -> bool:
                with self._lock:
                    rec = self._jobs.get(jid)
                    if rec is None or not self._is_evictable_locked(rec, time.time(), exclude_job_id=exclude_job_id):
                        return False
                    rec.evicting = True
                    return True

            def _on_after_evict(jid: str, removed: bool) -> None:
                with self._lock:
                    rec = self._jobs.get(jid)
                    if removed:
                        self._usage.discard(jid)
                        self._forget_seek(jid)
                        self._jobs.pop(jid, None)
                    elif rec is not None:
                        rec.evicting = False

            self.cache.enforce_quota(
                entries,
                reserve_bytes=effective_reserve,
                used_bytes=snapshot_total,
                previews=snapshot_previews,
                on_preview_evicted=_on_preview_evicted,
                on_before_evict=_on_before_evict,
                on_after_evict=_on_after_evict,
            )

    def clear_unretained(self, output_profile: OutputProfile | None = None) -> dict[str, Any]:
        """Recycle finished or failed jobs in the requested scope. None is for desktop management."""
        with self._lock:
            candidates = [
                rec
                for rec in self._jobs.values()
                if not rec.deleted
                and (output_profile is None or rec.item.output_profile == output_profile)
                and not rec.evicting
                and not rec.cleaning_active
                and rec.item.status in {"ready_full", "error"}
                and not rec.item.retained
                and not rec.download_active
                and not rec.rendering_active
            ]
            for rec in candidates:
                rec.deleted = True
        result: dict[str, Any] = {"removed": [], "failed": [], "freed_bytes": 0}
        for rec in candidates:
            size = self._usage.size(rec.item.id)
            removed = self._recycle_job(rec)
            result["removed" if removed else "failed"].append(rec.item.id)
            if removed:
                result["freed_bytes"] += size
        return result

    def retain_job(self, job_id: str, retained: bool) -> SpatialItem | None:
        while True:
            with self._lock:
                rec = self._jobs.get(job_id)
                if rec is None or rec.deleted or rec.evicting:
                    return None
                if rec.cleaning_active:
                    wait_ev = rec.done_event
                else:
                    previous = rec.item.retained
                    rec.item.retained = retained
                    try:
                        self._persist_job(rec, required=True)
                    except OSError:
                        rec.item.retained = previous
                        raise
                    return rec.view()
            if not wait_ev.wait(timeout=5.0):
                return None

    def list_items(self) -> list[SpatialItem]:
        # Writers replace complete snapshots. Readers never wait for JSON persistence.
        records = [r for r in self._jobs.copy().values() if not r.deleted and not r.evicting]
        records.sort(key=lambda r: (r.item.created_at, r.order_seq, r.item.id), reverse=True)
        return [r.view() for r in records]

    def get_item(self, job_id: str) -> SpatialItem | None:
        rec = self._jobs.get(job_id)
        if rec is None or rec.deleted or rec.evicting:
            return None
        rec.last_touch_ts = time.time()
        return rec.view()

    def get_metrics(self, job_id: str) -> JobMetrics | None:
        rec = self._jobs.get(job_id)
        if rec is None or rec.deleted or rec.evicting:
            return None
        return (rec.published_metrics or rec.metrics).model_copy()

    def registered_source(self, path: Path) -> bool:
        with self._lock:
            return any(not rec.deleted and not rec.evicting and rec.item.source == "local"
                       and Path(rec.item.source_uri) == path for rec in self._jobs.values())

    def touch_media(self, job_id: str) -> Path | None:
        with self._lock:
            rec = self._jobs.get(job_id)
            if rec is None or rec.deleted or rec.evicting:
                return None
            rec.last_touch_ts = time.time()
            return self.cache.job_dir(job_id)

    def note_hls_access(self, job_id: str, asset_name: str = "") -> None:
        """Record active HLS reads; refresh grace timer if a player is still fetching a retired segment."""
        now_mono = time.monotonic()
        with self._lock:
            rec = self._jobs.get(job_id)
            if rec is None or rec.deleted or rec.evicting:
                return
            if asset_name and asset_name in rec.retired_segments:
                rec.retired_segments[asset_name] = now_mono

    def preview_source(self, job_id: str, ms: int) -> tuple[Path, float, str] | None:
        with self._lock:
            rec = self._jobs.get(job_id)
            if (not rec or rec.deleted or rec.evicting or not rec.view().scrub_preview
                    or not 0 <= ms <= round(rec.item.duration_seconds * 1000)):
                return None
            seconds = min(ms / 1000, max(0, rec.item.duration_seconds - .15))
            if rec.media:
                return rec.media.local_path, seconds, "2d"
            index = min(bisect.bisect_right(rec.cached_ends, seconds), len(rec.prefix) - 1)
            offset = seconds - (rec.cached_ends[index - 1] if index else 0)
            return self.cache.job_dir(job_id) / rec.prefix[index][0], offset, rec.item.stereo_mode

    def realtime_timeline(self, job_id: str) -> Timeline | None:
        with self._lock:
            rec = self._jobs.get(job_id)
            if not rec or rec.deleted or rec.evicting or not rec.timeline or not rec.media or rec.item.status == "error":
                return None
            rec.last_touch_ts = time.time()
            if self._seek and self._seek.job == job_id and not self._seek.cancelled.is_set():
                self._seek.touch()
            return rec.timeline

    def realtime_segment(self, job_id: str, number: int, waiting: SeekWindow | SequentialRead | None = None
                         ) -> bytes | Path | SeekWindow | SequentialRead:
        """Resolve a segment without blocking the HTTP event loop on FFmpeg or the GPU.

        Return a ticket for either producer. Polling a superseded ticket must
        never restart an old conversion after the user drags somewhere else.
        """
        with self._lock:
            timeline = self.realtime_timeline(job_id)
            if not timeline or not 0 <= number < timeline.count or self._stop_worker.is_set():
                raise KeyError(job_id)
            rec = self._jobs[job_id]
            if number < len(rec.prefix):
                if waiting is None and self._seek and self._seek.job == job_id:
                    self._seek.cancelled.set()
                return self.cache.job_dir(job_id) / rec.prefix[number][0]
            cached = self._seek_cache.get(job_id, number)
            if cached is not None:
                rec.last_seek_read = number
                if self._seek and self._seek.job == job_id:
                    self._seek.read(number)
                    if self._seek.needs_next(timeline):
                        self._start_window(job_id, self._seek.stop, timeline)
                return cached
            if isinstance(waiting, SequentialRead):
                if rec.linear is not waiting or rec.preempt_event.is_set():
                    raise InterruptedError("Seek superseded")
            elif waiting:
                if waiting.cancelled.is_set() or waiting is not self._seek:
                    raise InterruptedError("Seek superseded")
                if waiting.finished:
                    raise OSError("Seek conversion failed")
                waiting.touch()
                return waiting
            if self._seek and self._seek.covers(job_id, number):
                self._seek.touch()
                return self._seek
            if rec.item.status == "ready_full":
                raise KeyError(job_id)
            # Media3 reads ahead. Do not restart a healthy sequential encode at its edge.
            if (rec.linear and number <= rec.linear.segments + 1 and not rec.preempt_event.is_set()):
                return rec.linear
            return self._start_window(job_id, number, timeline)

    def _start_window(self, job_id: str, number: int, timeline: Timeline) -> SeekWindow:
        prev_seek = self._seek
        if prev_seek:
            prev_seek.cancelled.set()
            if prev_seek.job != job_id:
                self._seek_cache.discard(prev_seek.job)
        rec = self._jobs.get(job_id)
        if rec is not None and not (prev_seek and prev_seek.job == job_id and prev_seek.stop == number):
            rec.last_seek_read = number
        self._seek = SeekWindow.start(job_id, number, timeline)
        for active in self._jobs.values():
            if active.rendering_active:
                active.preempt_event.set()
        self._scheduler_wake.set()
        return self._seek

    def _forget_seek(self, job_id: str) -> None:
        if self._seek and self._seek.job == job_id:
            self._seek.cancelled.set()
            self._seek = None
        rec = self._jobs.get(job_id)
        if rec is not None:
            rec.last_seek_read = -1
        self._seek_cache.discard(job_id)

    def focus_job(self, job_id: str) -> SpatialItem | None:
        """Mark `job_id` as the active playback focus (`focused=True`) and preempt unfocused background work."""
        with self._lock:
            target = self._jobs.get(job_id)
            if target is None or target.deleted or target.evicting:
                return None
            if self._seek and self._seek.job != job_id:
                self._seek.cancelled.set()
            if target.item.focused:
                return target.view()
            target.last_touch_ts = time.time()
            for jid, rec in self._jobs.items():
                if rec.deleted or rec.evicting:
                    continue
                is_target = jid == job_id
                if not is_target and rec.rendering_active and target.item.status != "ready_full":
                    # Preempt non-focused GPU job so the focused item gets immediate GPU priority
                    rec.preempt_event.set()
                if rec.item.focused == is_target:
                    continue
                rec.item.focused = is_target
                rec.item.mode = "priority" if is_target else "full"
                self._persist_job(rec)

            self._download_wake.set()
            self._scheduler_wake.set()
            return target.view()

    @staticmethod
    def _normalize_cover_url(cover_url: str | None, source: SourceKind, job_id: str) -> str:
        raw = (cover_url or "").strip()
        if not raw:
            return f"/api/spatial/media/{job_id}/cover.jpg"
        if raw.startswith("/api/spatial/"):
            return raw
        if raw.startswith("http://") or raw.startswith("https://"):
            return f"/api/spatial/proxy/image?source={source}&url={quote(raw, safe='')}"
        return raw

    @staticmethod
    def _library_id(requested: str = "") -> str:
        bound = os.getenv("SPATIAL_AVM_LIBRARY_ID", "").strip().lower()
        requested = requested.strip().lower()
        if bound and requested and requested != bound:
            raise ValueError("片库身份与当前服务不匹配")
        return bound or requested or avm_identity()[1]

    def find_job_by_uri(self, raw_uri: str, *, auto_convergence: bool | None = None,
                        library_id: str = "", output_profile: OutputProfile = "quest") -> SpatialItem | None:
        """Look up an active or completed 3D job matching any input URI (AVM 8770 ticket, stream2d, B站/YT, or local path)."""
        cleaned = (raw_uri or "").strip()
        if not cleaned:
            return None
        library = self._library_id(library_id)
        unwrapped, _hint = unwrap_spatial_stream_uri(cleaned, self.config.cache_dir)
        key = parse_avm_uri(unwrapped)
        if key:
            if key.file_id is None:
                file = lookup_avm_file(key)
                if file is None:
                    return None
                key = file.key
            return self._find_job({key.uri}, auto_convergence, library, output_profile)
        _kind, canonical_uri, _page = extract_uri_with_online_feeds(unwrapped)
        candidates = {cleaned, unwrapped}
        if canonical_uri:
            candidates.add(canonical_uri)
        return self._find_job(candidates, auto_convergence, library, output_profile)

    def _find_job(self, candidates: set[str], auto_convergence: bool | None, library_id: str,
                  output_profile: OutputProfile) -> SpatialItem | None:
        with self._lock:
            best: JobRecord | None = None
            best_rank = (-1, -1, -1.0)
            for rec in self._jobs.values():
                if rec.deleted or rec.evicting or rec.item.status == "error" or rec.item.library_id != library_id:
                    continue
                if rec.item.output_profile != output_profile:
                    continue
                # A partial offline Space Pro job can lag playback. Leave it in
                # the queue, but never offer it as the realtime URI lookup.
                if (output_profile == "pico_space_pro" and rec.item.render_profile == "offline"
                        and rec.item.status != "ready_full" and rec.item.stereo_mode != "2d"
                        and not rec.item.is_native_3d):
                    continue
                if auto_convergence is not None and rec.item.auto_convergence != auto_convergence:
                    continue
                matched = (
                    rec.item.id in candidates
                    or rec.item.source_uri in candidates
                    or (rec.media is not None and str(rec.media.local_path) in candidates)
                )
                if not matched:
                    continue
                status_rank = 3 if rec.item.status == "ready_full" else (2 if rec.item.status == "ready_partial" else 1)
                rank = (status_rank, 1 if rec.item.render_profile == "offline" else 0, rec.last_touch_ts)
                if rank > best_rank:
                    best = rec
                    best_rank = rank
            if best is not None:
                best.last_touch_ts = time.time()
                return best.view()
        return None

    @staticmethod
    def _render_key(source: SourceKind, uri: str, settings: CreateJobRequest | SpatialItem) -> tuple:
        if source == "local" and Path(uri).is_absolute():
            uri = os.path.normcase(os.path.normpath(uri))
        return (
            settings.library_id, source, uri, settings.quality_preset, settings.stereo_mode,
            settings.auto_convergence, settings.divergence, settings.convergence, settings.is_native_3d,
            settings.output_profile,
        )

    def _reuse(
        self,
        source: SourceKind,
        uri: str,
        req: CreateJobRequest,
        *,
        explicit_render_profile: RenderProfile | None = None,
    ) -> SpatialItem | None:
        key = self._render_key(source, uri, req)
        req_profile: RenderProfile = req.render_profile or "realtime"
        passthrough = bool(req.is_native_3d or req.stereo_mode == "2d")
        with self._lock:
            best: JobRecord | None = None
            best_rank = (-1, -1, -1.0)
            for rec in self._jobs.values():
                item = rec.item
                if (
                    rec.deleted
                    or rec.evicting
                    or rec.cleaning_active
                    or item.status == "error"
                    or self._render_key(item.source, item.source_uri, item) != key
                ):
                    continue
                if not passthrough:
                    if req_profile == "offline" and item.render_profile != "offline":
                        # Preserve implicit prewarm -> full upgrades without discarding prewarmed segments,
                        # but allow an explicit offline submission to create a dedicated higher-res cache.
                        if not (req.output_profile == "quest" and explicit_render_profile is None and item.mode == "prewarm"):
                            continue
                    elif explicit_render_profile == "realtime" and item.render_profile != "realtime":
                        continue
                    elif (req.output_profile == "pico_space_pro" and req_profile == "realtime"
                          and item.render_profile == "offline" and item.status != "ready_full"):
                        # A partly encoded 4K offline cache cannot guarantee realtime playback.
                        continue
                status_rank = 3 if item.status == "ready_full" else (2 if item.status == "ready_partial" else 1)
                profile_rank = 1 if item.render_profile == "offline" else 0
                rank = (status_rank, profile_rank, rec.last_touch_ts)
                if rank > best_rank:
                    best = rec
                    best_rank = rank
            if best is None:
                return None
            item = best.item
            if req.mode == "priority":
                return self.focus_job(item.id)
            if req.mode == "full" and not item.focused and item.mode != "full":
                item.mode = "full"
                self._persist_job(best)
                self._scheduler_wake.set()
                self._download_wake.set()
            return best.view()
        return None

    def create_job(self, req: CreateJobRequest) -> SpatialItem:
        if self.config.conversion_error:
            raise ValueError(self.config.conversion_error)
        with self._admission_lock:
            return self._create_job(req)

    def _create_job(self, req: CreateJobRequest) -> SpatialItem:
        raw_uri = (req.uri or "").strip()
        if not raw_uri:
            raise ValueError("Media URI must not be empty")
        explicit_render_profile = req.render_profile
        resolved_mode = "priority" if req.focus else req.mode
        resolved_render_profile: RenderProfile = (
            explicit_render_profile
            if explicit_render_profile is not None
            else ("offline" if (resolved_mode == "full" and not req.focus) else "realtime")
        )
        req = req.model_copy(update={
            "library_id": self._library_id(req.library_id),
            "mode": resolved_mode,
            "render_profile": resolved_render_profile,
            "divergence": req.divergence if req.divergence is not None else self.config.divergence,
            "convergence": req.convergence if req.convergence is not None else self.config.convergence,
        })

        # 1. Unwrap `:8790` `/api/spatial/stream2d?...` or `/api/spatial/media/<id>/...` URLs
        unwrapped_uri, hint_source = unwrap_spatial_stream_uri(raw_uri, self.config.cache_dir)

        # Tickets and legacy movie URIs resolve to a file-level key before admission.
        key = parse_avm_uri(unwrapped_uri)
        if key:
            file = lookup_avm_file(key)
            if file is None:
                raise FileNotFoundError(f"找不到 AVM 原文件：{key.uri}")
            req_copy = req.model_copy(
                update={
                    "source": "local",
                    "uri": str(file.path),
                    "title": (req.title or "").strip() or file.title,
                }
            )
            return self._create_local_job(
                req_copy,
                str(file.path),
                source_uri_override=file.key.uri,
                explicit_render_profile=explicit_render_profile,
            )

        if unwrapped_uri.lower().startswith(("http://", "https://")):
            bili_http.checked_url(unwrapped_uri)
        detected_kind, canonical_uri, _page = extract_uri_with_online_feeds(unwrapped_uri)
        if detected_kind == "local" and Path(canonical_uri).is_absolute():
            return self._create_local_job(req, canonical_uri, explicit_render_profile=explicit_render_profile)

        # 3. Detect Bilibili / generic HTTP stream / local file (reject removed YouTube source)
        lower_uri = unwrapped_uri.lower()
        if req.source == "youtube" or hint_source == "youtube" or any(
            h in lower_uri for h in ("youtube.com/", "youtu.be/", "youtube-nocookie.com/")
        ):
            raise ValueError("YouTube 支持已移除，仅支持本地片库与 B站")

        effective_source: SourceKind = req.source
        if effective_source == "local":
            if detected_kind == "bilibili":
                effective_source = "bilibili"
            elif hint_source == "bilibili":
                effective_source = "bilibili"

        if effective_source == "local":
            # Direct HTTP sources use the download worker.
            if unwrapped_uri.lower().startswith(("http://", "https://")):
                bili_http.public_address(*bili_http.checked_url(unwrapped_uri))
                return self._create_online_job(
                    req, "local", unwrapped_uri, explicit_render_profile=explicit_render_profile
                )
            return self._create_local_job(req, unwrapped_uri, explicit_render_profile=explicit_render_profile)
        return self._create_online_job(
            req, effective_source, canonical_uri or unwrapped_uri, explicit_render_profile=explicit_render_profile
        )

    def _create_local_job(
        self,
        req: CreateJobRequest,
        raw_uri: str,
        source_uri_override: str | None = None,
        *,
        explicit_render_profile: RenderProfile | None = None,
    ) -> SpatialItem:
        if not Path(raw_uri).is_absolute():
            raise ValueError("本地媒体必须使用绝对路径")
        raw_uri = str(Path(raw_uri).resolve())
        quality_preset: QualityPreset = req.quality_preset or "quality"
        req.quality_preset = quality_preset
        render_profile: RenderProfile = req.render_profile or "realtime"
        existing = self._reuse(
            "local",
            source_uri_override or raw_uri,
            req,
            explicit_render_profile=explicit_render_profile,
        )
        if existing is not None:
            return existing
        job_id = uuid.uuid4().hex[:12]
        job_dir = self.cache.job_dir(job_id)
        media = self.sources.resolve(source="local", uri=raw_uri, work_dir=job_dir, title=req.title)

        self._enforce_lru_quota(reserve_bytes=128 * 1024 * 1024)
        job_dir.mkdir(parents=True, exist_ok=True)
        extract_cover_thumbnail(
            video_path=media.local_path,
            output_jpg=job_dir / "cover.jpg",
            ffmpeg_bin=self.config.ffmpeg_bin,
            duration_seconds=media.duration_seconds,
        )
        self._track_output(job_id, job_dir / "cover.jpg")

        is_native_3d = bool(req.is_native_3d)
        ingest_mode: IngestMode = "native_3d_passthrough" if is_native_3d else "local"
        _, _, out_w, out_h = self._resolve_dims(
            media.width,
            media.height,
            req.stereo_mode,
            quality_preset=quality_preset,
            is_native_3d=is_native_3d,
            render_profile=render_profile,
            output_profile=req.output_profile,
        )
        now_iso = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")

        item = SpatialItem(
            id=job_id,
            title=media.title,
            source="local",
            status="queued",
            progress=0.0,
            buffered_seconds=0.0,
            duration_seconds=media.duration_seconds,
            seekable=False,
            stereo_mode=req.stereo_mode,
            width=out_w,
            height=out_h,
            fps=media.fps,
            cover_url=f"/api/spatial/media/{job_id}/cover.jpg",
            hls_url=f"/api/spatial/media/{job_id}/index.m3u8",
            error=None,
            created_at=now_iso,
            stage="queued",
            download_progress=1.0,
            download_done=True,
            ingest_mode=ingest_mode,
            quality_preset=quality_preset,
            requested_preset=quality_preset,
            library_id=req.library_id,
            divergence=req.divergence,
            convergence=req.convergence,
            mode=req.mode,
            render_profile=render_profile,
            output_profile=req.output_profile,
            creator=(req.creator or "").strip(),
            source_uri=(source_uri_override or media.uri),
            focused=False,
            auto_convergence=req.auto_convergence,
            is_native_3d=is_native_3d,
        )
        effective_2d = req.stereo_mode == "2d" or is_native_3d
        init_dm, init_sm, init_codec = self._initial_render_labels(quality_preset, effective_2d, render_profile)
        metrics = JobMetrics(
            id=job_id,
            source_fps=media.fps,
            total_frames=max(1, int(round(media.duration_seconds * media.fps))),
            depth_model=init_dm,
            stereo_method=init_sm,
            video_codec=init_codec,
        )
        rec = JobRecord(item=item, metrics=metrics, media=media, download_done=True)
        self._register_job(rec)

        self._scheduler_wake.set()
        if req.mode == "priority":
            focused_item = self.focus_job(job_id)
            if focused_item is not None:
                return focused_item
        return rec.view()

    def _create_online_job(
        self,
        req: CreateJobRequest,
        source: SourceKind,
        canonical_uri: str,
        *,
        explicit_render_profile: RenderProfile | None = None,
    ) -> SpatialItem:
        quality_preset: QualityPreset = req.quality_preset or "fast"
        req.quality_preset = quality_preset
        render_profile: RenderProfile = req.render_profile or "realtime"
        existing = self._reuse(
            source,
            canonical_uri,
            req,
            explicit_render_profile=explicit_render_profile,
        )
        if existing is not None:
            return existing

        job_id = uuid.uuid4().hex[:12]
        job_dir = self.cache.job_dir(job_id)
        self._enforce_lru_quota(reserve_bytes=128 * 1024 * 1024)
        job_dir.mkdir(parents=True, exist_ok=True)

        is_native_3d = bool(req.is_native_3d)
        ingest_mode: IngestMode = "native_3d_passthrough" if is_native_3d else "head_first"

        fps = 30.0  # UI estimate only. Do not publish this as observed source fps.
        duration_s = max(0.0, req.duration_seconds or 0)
        _, _, out_w, out_h = self._resolve_dims(
            1920,
            1080,
            req.stereo_mode,
            quality_preset=quality_preset,
            is_native_3d=is_native_3d,
            render_profile=render_profile,
            output_profile=req.output_profile,
        )

        fallback_title = (req.title or "").strip()
        if not fallback_title:
            bv = _BV_RE.search(canonical_uri)
            fallback_title = bv.group(1) if bv else (canonical_uri.rstrip("/").split("/")[-1] or canonical_uri)

        now_iso = datetime.now(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
        item = SpatialItem(
            id=job_id,
            title=fallback_title,
            source=source,
            status="queued",
            progress=0.0,
            buffered_seconds=0.0,
            duration_seconds=round(duration_s, 3),
            seekable=False,
            stereo_mode=req.stereo_mode,
            width=out_w,
            height=out_h,
            fps=fps,
            cover_url=self._normalize_cover_url(req.cover_url, source, job_id),
            hls_url=f"/api/spatial/media/{job_id}/index.m3u8",
            error=None,
            created_at=now_iso,
            stage="downloading",
            download_progress=0.0,
            ingest_mode=ingest_mode,
            quality_preset=quality_preset,
            requested_preset=quality_preset,
            library_id=req.library_id,
            divergence=req.divergence,
            convergence=req.convergence,
            mode=req.mode,
            render_profile=render_profile,
            output_profile=req.output_profile,
            creator=(req.creator or "").strip(),
            source_uri=canonical_uri,
            focused=False,
            auto_convergence=req.auto_convergence,
            is_native_3d=is_native_3d,
        )
        effective_2d = req.stereo_mode == "2d" or is_native_3d
        init_dm, init_sm, init_codec = self._initial_render_labels(quality_preset, effective_2d, render_profile)
        metrics = JobMetrics(
            id=job_id,
            total_frames=max(1, int(round(max(1.0, duration_s) * fps))),
            depth_model=init_dm,
            stereo_method=init_sm,
            video_codec=init_codec,
        )

        rec = JobRecord(item=item, metrics=metrics)
        self._register_job(rec)
        if req.mode == "priority":
            focused_item = self.focus_job(job_id)
            if focused_item is not None:
                return focused_item
        self._download_wake.set()
        return rec.view()

    def _register_job(self, rec: JobRecord) -> None:
        with self._lock:
            self._order_counter += 1
            rec.order_seq = self._order_counter
            self._persist_job(rec, required=True)
            self._jobs[rec.item.id] = rec
            retired = []
            for other in list(self._jobs.values()):
                if other is rec or other.deleted:
                    continue
                if (other.item.status == "error" and not other.item.retained
                        and self._render_key(other.item.source, other.item.source_uri, other.item)
                        == self._render_key(rec.item.source, rec.item.source_uri, rec.item)):
                    # A locked cache can outlive this process. Remember the successful replacement.
                    self._persist_job(other, superseded=True)
                    other.deleted = True
                    self._forget_seek(other.item.id)
                    other.cancel_event.set()
                    other.preempt_event.set()
                    self._jobs.pop(other.item.id)
                    retired.append(other)
                elif other.rendering_active and other.prewarmed_done and not other.item.focused:
                    other.preempt_event.set()
        for other in retired:
            if not (other.download_active or other.rendering_active or other.cleaning_active) or other.done_event.wait(timeout=15.0):
                if not self.cache.remove_job_cache(other.item.id):
                    logger.warning("Superseded cache pending recycling: %s", other.item.id)
                else:
                    with self._lock:
                        self._usage.discard(other.item.id)

    def _recycle_job(self, rec: JobRecord) -> bool:
        with self._lock:
            self._forget_seek(rec.item.id)
        stopped = not (rec.rendering_active or rec.download_active or rec.cleaning_active) or rec.done_event.wait(timeout=15.0)
        removed = stopped and self.cache.remove_job_cache(rec.item.id)
        with self._lock:
            if removed:
                self._jobs.pop(rec.item.id, None)
                self._usage.discard(rec.item.id)
            else:
                rec.deleted = False
                if rec.cancel_event.is_set() and rec.item.status not in {"ready_full", "error"}:
                    rec.item.status = rec.item.stage = "error"
                    rec.item.seekable = False
                    rec.item.error = "任务已取消，缓存回收失败，可重试删除"
                    self._persist_job(rec)
        return removed

    def delete_job(self, job_id: str) -> bool:
        while True:
            with self._lock:
                rec = self._jobs.get(job_id)
                if rec is None or rec.deleted:
                    return False
                if rec.evicting:
                    waiting_eviction = True
                else:
                    waiting_eviction = False
                    rec.deleted = True
                    rec.cancel_event.set()
                    rec.preempt_event.set()
            if waiting_eviction:
                # Wait for in-flight LRU eviction to finish before checking whether the job still exists.
                with self._quota_lock:
                    pass
                continue
            break
        if not self._recycle_job(rec):
            raise CacheRemovalError(f"任务缓存回收失败，可重试：{job_id}")
        return True

    # -------------------------------------------------------------------------
    # Download Worker (Async Metadata Probe + 3-Way Adaptive Video Ingest)
    # -------------------------------------------------------------------------

    def _prewarm_only(self, rec: JobRecord) -> bool:
        if rec.item.focused or rec.item.mode in {"priority", "full"}:
            return False
        if rec.item.mode == "prewarm":
            return not 0 < rec.item.duration_seconds <= self.config.prewarm_slice_seconds
        return rec.item.duration_seconds > self.config.ultra_long_threshold_seconds

    def _select_next_download_job(self) -> tuple[JobRecord | None, bool]:
        if self.config.conversion_error:
            return None, False
        """Select `(record, head_only)` for the download worker."""
        with self._lock:
            candidates = [
                r
                for r in self._jobs.values()
                if not r.deleted
                and not r.cancel_event.is_set()
                and r.item.status != "error"
                and not r.download_done
                and not r.download_active
            ]
            if not candidates:
                return None, False

            # 1. Focused job needing full download
            focused = [r for r in candidates if r.item.focused]
            if focused:
                focused.sort(key=lambda r: r.order_seq)
                return focused[0], False

            # 2. Job that has neither head_media nor full media yet (needs opening pre-warm download)
            need_initial = [r for r in candidates if r.head_media is None and r.media is None]
            if need_initial:
                need_initial.sort(key=lambda r: r.order_seq)
                chosen = need_initial[0]
                return chosen, self._prewarm_only(chosen)

            # 3. Job that already has head_media and is not ultra-long (> 1800s) needing full background download
            need_full = [
                r
                for r in candidates
                if r.media is None and not self._prewarm_only(r)
            ]
            if need_full:
                need_full.sort(key=lambda r: r.order_seq)
                return need_full[0], False

            return None, False

    def _download_worker_loop(self) -> None:
        while not self._stop_worker.is_set():
            rec = None
            try:
                rec, head_only = self._select_next_download_job()
                if rec is None:
                    self._download_wake.wait(timeout=0.3)
                    self._download_wake.clear()
                    continue
                self._run_download_for_job(rec, head_only=head_only)
            except Exception as exc:
                try:
                    self._worker_error(rec, exc, gpu=False)
                except Exception:
                    logger.exception("Unhandled error inside Download _worker_error")

    @staticmethod
    def _mark_idle_if_done_locked(rec: JobRecord) -> None:
        if (
            not rec.download_active
            and not rec.rendering_active
            and not rec.cleaning_active
            and not (rec.cleanup_failed_artifacts and not rec.deleted)
        ):
            rec.done_event.set()

    def _disk_critically_low(self) -> bool:
        if self.cache.min_free_bytes <= 0:
            return False
        free_now = self.cache.disk_free_bytes()
        if free_now is None:
            return False
        return free_now < max(256 * 1024 * 1024, self.cache.min_free_bytes // 4)

    def _cleanup_failed_job_artifacts(self, rec: JobRecord) -> None:
        """Recycle partial media/HLS/staging files of a failed job while keeping job.json & cover.jpg."""
        job_id = rec.item.id
        job_dir = self.cache.job_dir(job_id)
        try:
            children = list(job_dir.iterdir())
        except OSError:
            return
        keep = {"job.json", "cover.jpg"}
        for child in children:
            if child.name in keep:
                continue
            with self._lock:
                if rec.deleted:
                    return
                retained = rec.item.retained
            if retained and not (
                child.name == "_full_stage"
                or child.name.endswith((".part", ".tmp"))
            ):
                continue
            was_dir = child.is_dir()
            try:
                if recycle_inside_cache(child, self.config.cache_dir):
                    with self._lock:
                        if was_dir:
                            self._usage.discard_prefix(job_id, child.name + "/")
                        else:
                            self._usage.discard(job_id, child.name)
            except Exception as exc:
                logger.warning("Failed to recycle partial artifact %s for %s: %s", child.name, job_id, exc)
        with self._lock:
            if not rec.item.retained:
                self._forget_seek(job_id)
                rec.prefix = ()
                rec.cached_ends = ()
                rec.item.buffered_seconds = 0.0
                rec.prewarmed_done = False
                rec.media = None
                rec.head_media = None
                rec.hls_source_path = None
                rec.hls_plan_sig = None

    def _finish_cleanup_and_persist(self, rec: JobRecord, *, persist: bool) -> None:
        try:
            self._cleanup_failed_job_artifacts(rec)
            self._sweep_stale_tmps_unlocked()
            if persist:
                with self._lock:
                    if not rec.deleted:
                        try:
                            self._persist_job(rec)
                        except Exception:
                            logger.exception("Could not save failed job %s", rec.item.id)
            self._sweep_stale_tmps_unlocked()
        except Exception:
            logger.exception("Failed to cleanup partial artifacts for %s", rec.item.id)
        finally:
            with self._lock:
                rec.cleaning_active = False
                self._mark_idle_if_done_locked(rec)

    def _worker_error(self, rec: JobRecord | None, exc: Exception, *, gpu: bool) -> None:
        worker = "GPU" if gpu else "Download"
        logger.exception("%s worker recovered from an exception", worker)
        if rec is None:
            self._stop_worker.wait(0.25)
            return
        is_disk_full = _is_no_space_error(exc) or (
            _is_local_write_pipe_error(exc) and self._disk_critically_low()
        )
        is_quota = isinstance(exc, CacheCapacityError)
        if is_disk_full:
            error_msg = DISK_FULL_USER_MESSAGE
        elif is_quota:
            error_msg = str(exc)
        else:
            error_msg = f"{worker} failed: {exc}"
        cleanup_now = False
        persist_after_cleanup = False
        with self._lock:
            if gpu:
                rec.rendering_active = False
            else:
                rec.download_active = False
            if not rec.deleted:
                if rec.item.status != "error":
                    rec.cancel_event.set()
                    rec.preempt_event.set()
                    rec.item.status = rec.item.stage = "error"
                    rec.item.seekable = False
                    rec.item.error = error_msg
                    if is_disk_full or is_quota:
                        rec.cleanup_failed_artifacts = True
                elif is_disk_full or is_quota:
                    if is_disk_full:
                        rec.item.error = DISK_FULL_USER_MESSAGE
                    rec.cleanup_failed_artifacts = True
                if (
                    rec.cleanup_failed_artifacts
                    and not rec.download_active
                    and not rec.rendering_active
                    and not rec.cleaning_active
                ):
                    rec.cleanup_failed_artifacts = False
                    rec.cleaning_active = True
                    rec.done_event.clear()
                    cleanup_now = True
                    persist_after_cleanup = True
                self._publish(rec)
                if not cleanup_now:
                    try:
                        self._persist_job(rec)
                    except Exception:
                        logger.exception("Could not save failed job %s", rec.item.id)
            self._mark_idle_if_done_locked(rec)
        if cleanup_now:
            self._finish_cleanup_and_persist(rec, persist=persist_after_cleanup)
        else:
            self._sweep_stale_tmps_unlocked()

    def _build_resolved_media(self, rec: JobRecord, video_path: Path, job_dir: Path) -> ResolvedMedia:
        meta = probe_video_file(video_path, self.config.ffprobe_bin)
        cover_jpg = job_dir / "cover.jpg"
        if not cover_jpg.exists():
            extract_cover_thumbnail(
                video_path=video_path,
                output_jpg=cover_jpg,
                ffmpeg_bin=self.config.ffmpeg_bin,
                duration_seconds=meta["duration_seconds"],
            )
        self._track_output(rec.item.id, cover_jpg)
        self._track_output(rec.item.id, video_path)
        return ResolvedMedia(
            source=rec.item.source,
            uri=rec.item.source_uri or str(video_path),
            local_path=video_path,
            title=rec.item.title,
            duration_seconds=meta["duration_seconds"],
            width=meta["width"],
            height=meta["height"],
            fps=meta["fps"],
            fps_rational=meta["fps_rational"],
            has_audio=meta["has_audio"],
            audio_codec=meta.get("audio_codec", ""),
            audio_channels=meta.get("audio_channels", 0),
        )

    def _run_download_for_job(self, rec: JobRecord, head_only: bool = False) -> None:
        job_id = rec.item.id
        job_dir = self.cache.job_dir(job_id)

        with self._lock:
            if rec.deleted or rec.cancel_event.is_set():
                return
            rec.download_active = True
            rec.done_event.clear()
            if not rec.prewarmed_done and not rec.rendering_active:
                rec.item.stage = "downloading"
            if not head_only and rec.media is None and not rec.download_done and rec.item.download_progress >= 1.0:
                rec.item.download_progress = 0.0
            self._persist_job(rec)

        try:
            if self.feed_service is None:
                raise RuntimeError("OnlineFeedService is not configured")
            self._enforce_lru_quota(reserve_bytes=128 * 1024 * 1024, for_job_id=job_id)

            # 1. Quick metadata probe if duration / title / cover are missing
            if hasattr(self.feed_service, "quick_probe_metadata") and (
                rec.item.duration_seconds <= 0 or rec.estimated_bytes <= 0
            ):
                try:
                    probe_info = self.feed_service.quick_probe_metadata(
                        rec.item.source,
                        rec.item.source_uri,
                        title_hint=rec.item.title,
                    )
                    if isinstance(probe_info, dict):
                        with self._lock:
                            if not rec.deleted:
                                if probe_info.get("title"):
                                    rec.item.title = str(probe_info["title"])
                                if probe_info.get("creator") and not rec.item.creator:
                                    rec.item.creator = str(probe_info["creator"])
                                dur = float(probe_info.get("duration_seconds") or 0.0)
                                if dur > 0 and rec.item.duration_seconds <= 0:
                                    rec.item.duration_seconds = round(dur, 3)
                                if probe_info.get("cover_url") and rec.item.cover_url.endswith("/cover.jpg"):
                                    rec.item.cover_url = self._normalize_cover_url(
                                        str(probe_info["cover_url"]),
                                        rec.item.source,
                                        job_id,
                                    )
                                if probe_info.get("is_native_3d"):
                                    rec.item.is_native_3d = True
                                    rec.item.ingest_mode = "native_3d_passthrough"
                                rec.estimated_bytes = int(probe_info.get("estimated_bytes") or 0)
                                head_only = self._prewarm_only(rec)
                                self._persist_job(rec)
                except Exception as exc:
                    logger.warning("quick_probe_metadata warning for %s: %s", job_id, exc)

            # 2. Progress & head-ready callbacks
            def _on_dl_progress(*args: Any, **kwargs: Any) -> None:
                stage_val: str | None = None
                prog_val: float = 0.0
                mode_val: str | None = None
                if len(args) == 1 and isinstance(args[0], dict):
                    d = args[0]
                    stage_val = d.get("stage")
                    prog_val = float(d.get("download_progress", d.get("progress", 0.0)) or 0.0)
                    mode_val = d.get("ingest_mode")
                elif len(args) >= 2:
                    stage_val = str(args[0]) if args[0] is not None else None
                    prog_val = float(args[1] or 0.0)
                    if len(args) >= 4 and args[3] is not None:
                        mode_val = str(args[3])
                else:
                    stage_val = kwargs.get("stage")
                    prog_val = float(kwargs.get("download_progress", kwargs.get("progress", 0.0)) or 0.0)
                    mode_val = kwargs.get("ingest_mode")

                with self._lock:
                    if rec.deleted:
                        return
                    scaled = min(0.25, prog_val * 0.25) if head_only else min(1.0, prog_val)
                    rec.item.download_progress = round(max(rec.item.download_progress, scaled), 4)
                    if rec.item.is_native_3d:
                        rec.item.ingest_mode = "native_3d_passthrough"
                    elif mode_val in {"head_first", "full_fast", "weak_net_full", "native_3d_passthrough"}:
                        rec.item.ingest_mode = mode_val  # type: ignore[assignment]

                    if not rec.rendering_active and not rec.prewarmed_done:
                        if stage_val == "weak_net_caching" or rec.item.ingest_mode == "weak_net_full":
                            rec.item.stage = "weak_net_caching"
                        else:
                            rec.item.stage = "downloading"
                    self._publish(rec)

            def _on_head_ready(head_path: Path | str) -> None:
                hp = Path(head_path)
                if not hp.exists() or hp.stat().st_size == 0:
                    return
                try:
                    head_resolved = self._build_resolved_media(rec, hp, job_dir)
                except Exception as exc:
                    logger.warning("Failed to probe head_24s clip for %s: %s", job_id, exc)
                    return
                with self._lock:
                    if rec.deleted:
                        return
                    rec.head_media = head_resolved
                    if rec.item.duration_seconds <= 0:
                        rec.item.duration_seconds = head_resolved.duration_seconds
                    rec.item.fps = head_resolved.fps
                    rec.metrics.source_fps = head_resolved.fps
                    _, _, out_w, out_h = self._resolve_dims(
                        head_resolved.width,
                        head_resolved.height,
                        rec.item.stereo_mode,
                        quality_preset=rec.item.quality_preset,
                        is_native_3d=rec.item.is_native_3d,
                        render_profile=rec.item.render_profile,
                        output_profile=rec.item.output_profile,
                    )
                    rec.item.width = out_w
                    rec.item.height = out_h
                    if not rec.item.is_native_3d:
                        rec.item.ingest_mode = "head_first"
                    self._persist_job(rec)
                    for other in self._jobs.values():
                        if (
                            other.item.id != job_id
                            and not other.deleted
                            and other.rendering_active
                            and other.prewarmed_done
                            and not other.item.focused
                        ):
                            other.preempt_event.set()
                self._scheduler_wake.set()

            # 3. Call feed_service.download_media_adaptive
            dl_fn = self.feed_service.download_media_adaptive
            sig = inspect.signature(dl_fn)
            with self._lock:
                is_focused = rec.item.focused or rec.item.mode == "priority"
            candidate_kwargs: dict[str, Any] = {
                "source": rec.item.source,
                "uri": rec.item.source_uri,
                "work_dir": job_dir,
                "job_dir": job_dir,
                "duration_seconds": rec.item.duration_seconds,
                "estimated_bytes": rec.estimated_bytes,
                "head_only": head_only,
                "allow_head_first": not (is_focused and not head_only),
                "on_progress": _on_dl_progress,
                "progress_callback": _on_dl_progress,
                "on_head_ready": _on_head_ready,
                "head_callback": _on_head_ready,
                "cancel_event": rec.cancel_event,
            }
            accepts_var_kw = any(p.kind == inspect.Parameter.VAR_KEYWORD for p in sig.parameters.values())
            if accepts_var_kw:
                call_kwargs = {
                    k: v
                    for k, v in candidate_kwargs.items()
                    if k not in {"job_dir", "progress_callback", "head_callback"}
                }
            else:
                call_kwargs = {k: v for k, v in candidate_kwargs.items() if k in sig.parameters}

            result = dl_fn(**call_kwargs)

            local_path: Path | None = None
            head_path: Path | None = None
            returned_mode: str | None = None

            if isinstance(result, Path):
                local_path = result
            elif isinstance(result, str):
                local_path = Path(result)
            elif isinstance(result, tuple) and len(result) >= 1:
                local_path = Path(result[0]) if result[0] else None
                if len(result) >= 2 and isinstance(result[1], str):
                    returned_mode = result[1]
            elif isinstance(result, dict):
                p = result.get("local_path") or result.get("full_path") or result.get("path")
                hp = result.get("head_path")
                if p:
                    local_path = Path(p)
                if hp:
                    head_path = Path(hp)
                returned_mode = result.get("ingest_mode")
                if not head_only and "full_path" in result and not result["full_path"]:
                    raise RuntimeError("只收到预热视频，整片下载未完成")
            else:
                p = getattr(result, "local_path", None) or getattr(result, "path", None)
                hp = getattr(result, "head_path", None)
                if p:
                    local_path = Path(p)
                if hp:
                    head_path = Path(hp)
                returned_mode = getattr(result, "ingest_mode", None)

            if head_path is not None and head_path.exists() and rec.head_media is None:
                _on_head_ready(head_path)

            if head_only and local_path is not None and local_path.exists():
                if rec.head_media is None:
                    _on_head_ready(local_path)
                if rec.head_media is None:
                    raise RuntimeError("预热视频不可用")
                return

            if local_path is None or not local_path.exists():
                if rec.head_media is not None and head_only:
                    return
                raise RuntimeError(f"Download finished without a valid media file for {rec.item.source_uri}")

            full_resolved = self._build_resolved_media(rec, local_path, job_dir)
            with self._lock:
                if rec.deleted:
                    return
                rec.media = full_resolved
                rec.download_done = True
                rec.item.download_done = True
                rec.item.download_progress = 1.0
                if (
                    not rec.rendering_active
                    and not rec.prewarmed_done
                    and rec.item.stage in {"downloading", "weak_net_caching"}
                ):
                    rec.item.stage = "queued"
                if rec.item.is_native_3d:
                    rec.item.ingest_mode = "native_3d_passthrough"
                elif returned_mode in {"head_first", "full_fast", "weak_net_full", "native_3d_passthrough"}:
                    rec.item.ingest_mode = returned_mode  # type: ignore[assignment]
                if full_resolved.duration_seconds > 0:
                    rec.item.duration_seconds = full_resolved.duration_seconds
                rec.item.fps = full_resolved.fps
                rec.metrics.source_fps = full_resolved.fps
                _, _, out_w, out_h = self._resolve_dims(
                    full_resolved.width,
                    full_resolved.height,
                    rec.item.stereo_mode,
                    quality_preset=rec.item.quality_preset,
                    is_native_3d=rec.item.is_native_3d,
                    render_profile=rec.item.render_profile,
                    output_profile=rec.item.output_profile,
                )
                rec.item.width = out_w
                rec.item.height = out_h
                self._persist_job(rec)
                for other in self._jobs.values():
                    if (
                        other.item.id != job_id
                        and not other.deleted
                        and other.rendering_active
                        and other.prewarmed_done
                        and not other.item.focused
                    ):
                        other.preempt_event.set()
            self._scheduler_wake.set()

        except InterruptedError:
            if not rec.cancel_event.is_set() and not self._stop_worker.is_set():
                self._worker_error(rec, InterruptedError("Download interrupted unexpectedly"), gpu=False)
            else:
                logger.info("Download for job %s cancelled", job_id)
        except Exception as exc:
            self._worker_error(rec, exc, gpu=False)
        finally:
            should_cleanup = False
            with self._lock:
                rec.download_active = False
                if not rec.rendering_active and not rec.cleaning_active:
                    if rec.cleanup_failed_artifacts and not rec.deleted:
                        rec.cleanup_failed_artifacts = False
                        rec.cleaning_active = True
                        rec.done_event.clear()
                        should_cleanup = True
                    else:
                        self._mark_idle_if_done_locked(rec)
            if should_cleanup:
                self._finish_cleanup_and_persist(rec, persist=True)

    # -------------------------------------------------------------------------
    # Smart GPU Worker (Phase 1 Head-First Pre-Warm + Phase 2 Focus Preemption)
    # -------------------------------------------------------------------------

    def _select_next_gpu_task(self) -> tuple[JobRecord | None, str]:
        if self.config.conversion_error:
            return None, ""
        """Select `(record, phase)` where `phase` is `'prewarm'` or `'full'`."""
        with self._lock:
            active = [
                r
                for r in self._jobs.values()
                if not r.deleted
                and not r.cancel_event.is_set()
                and r.item.status not in {"ready_full", "error"}
            ]
            if not active:
                return None, ""

            # Priority 1: Focused job that is not yet ready_full
            focused = [r for r in active if r.item.focused]
            if focused:
                focused.sort(key=lambda r: r.order_seq)
                f_rec = focused[0]
                if f_rec.media is not None:
                    return f_rec, "full"
                if f_rec.head_media is not None and not f_rec.prewarmed_done:
                    return f_rec, "prewarm"

            # Priority 2: First slice, or a full conversion when nothing else is waiting.
            need_prewarm = [
                r
                for r in active
                if not r.prewarmed_done and (r.media is not None or r.head_media is not None)
            ]
            if need_prewarm:
                need_prewarm.sort(key=lambda r: r.order_seq)
                chosen = need_prewarm[0]
                other_jobs_pending = any(o.item.id != chosen.item.id for o in active)
                if chosen.media is None or self._prewarm_only(chosen) or other_jobs_pending:
                    return chosen, "prewarm"
                return chosen, "full"

            # Priority 3: Complete remaining full-length renders for prewarmed jobs (except ultra-long > 1800s)
            need_full = [
                r
                for r in active
                if r.prewarmed_done
                and r.media is not None
                and not self._prewarm_only(r)
            ]
            if need_full:
                need_full.sort(key=lambda r: r.order_seq)
                return need_full[0], "full"

            return None, ""

    def _should_preempt_after_prewarm(self, current: JobRecord) -> bool:
        """Check whether an unfocused job that has reached `prewarmed` should yield the GPU."""
        with self._lock:
            if current.item.focused:
                return False
            if self._prewarm_only(current):
                return True
            for other in self._jobs.values():
                if other.item.id == current.item.id or other.deleted or other.cancel_event.is_set():
                    continue
                if other.item.status in {"ready_full", "error"}:
                    continue
                # Yield if another job is focused
                if other.item.focused and (other.media is not None or other.head_media is not None):
                    return True
                # Yield if another job is waiting for its opening 20s pre-warm
                if not other.prewarmed_done and (other.media is not None or other.head_media is not None):
                    return True
            return False

    def wake_gpu(self) -> None:
        self._scheduler_wake.set()

    def link_full_online_source(self, source: str, uri: str, destination: Path) -> bool:
        """Pin a complete download for a reader independently of video-cache eviction."""
        with self._lock:
            record = next((r for r in self._jobs.values() if not r.deleted and r.download_done
                           and r.item.source == source and r.item.source_uri == uri), None)
            if record is None:
                return False
            full = record.media.local_path if record.media else self.cache.job_dir(record.item.id) / "source_full.mp4"
        try:
            destination.hardlink_to(full)
            return True
        except OSError:
            return False

    def set_idle_gpu_work(self, callback: Callable[[Callable[[], bool]], bool]) -> None:
        self._idle_gpu_work = callback
        self.wake_gpu()

    def _video_needs_gpu(self) -> bool:
        with self._lock:
            return (
                self._stop_worker.is_set()
                or self._photo_requests > 0
                or bool(self._seek and not self._seek.finished)
                or self._select_next_gpu_task()[0] is not None
            )

    def _run_seek(self, window: SeekWindow) -> None:
        with self._lock:
            rec = self._jobs.get(window.job)
            if (not rec or rec.deleted or not rec.timeline or not rec.media or window.cancelled.is_set()
                    or rec.item.status in {"error", "ready_full"}):
                window.finished = True
                return
            rec.rendering_active = True
            rec.done_event.clear()
            item, media, timeline = rec.item, rec.media, rec.timeline

        def publish(index: int, duration: float, data: bytes) -> None:
            number = window.first + index
            with self._lock:
                if window.cancelled.is_set() or rec.deleted or self._seek is not window:
                    raise InterruptedError("Seek superseded")
                if index < window.produced:  # GPU retry starts at the same window boundary.
                    return
                if (index != window.produced or number >= window.stop or
                        (number < timeline.count - 1 and abs(duration - timeline.period) > .001)):
                    raise OSError("Seek segment does not match the video timeline")
                min_keep = rec.last_seek_read if rec.last_seek_read >= 0 else None
                self._seek_cache.put(item.id, number, data, min_keep=min_keep)
                window.produced += 1

        try:
            if not registered_file(media.local_path):
                raise FileNotFoundError("Seek input unavailable")
            seek_kwargs: dict[str, Any] = {
                "media": media,
                "job_dir": None,
                "stereo_mode": item.stereo_mode,
                "quality_preset": item.quality_preset,
                "divergence": item.divergence,
                "convergence": item.convergence,
                "auto_convergence": item.auto_convergence,
                "start_seconds": window.first * timeline.period,
                "max_seconds": (window.stop - window.first) * timeline.period,
                "cancel_event": window.cancelled,
                "on_segment": publish,
            }
            if "render_profile" in inspect.signature(self.engine.convert_to_hls).parameters:
                seek_kwargs["render_profile"] = item.render_profile
            if "output_profile" in inspect.signature(self.engine.convert_to_hls).parameters:
                seek_kwargs["output_profile"] = item.output_profile
            if "realtime_eye_height" in inspect.signature(self.engine.convert_to_hls).parameters:
                seek_kwargs["realtime_eye_height"] = rec.pico_eye_height
            self.engine.convert_to_hls(**seek_kwargs)
        except InterruptedError:
            pass
        except Exception:
            if not window.cancelled.is_set():
                logger.exception("Realtime seek failed for %s segment %d", item.id, window.first)
        finally:
            with self._lock:
                window.finished = True
                rec.rendering_active = False
                if self._seek is window and window.needs_next(timeline):
                    self._start_window(item.id, window.stop, timeline)
                self._mark_idle_if_done_locked(rec)
                self._gpu_idle_cv.notify_all()

    @contextmanager
    def preempt_for_photo(self, timeout: float = 8.0) -> Iterator[bool]:
        """Pause background video/seek/idle GPU work so interactive photo conversion doesn't 429."""
        with self._lock:
            self._photo_requests += 1
            for rec in self._jobs.values():
                if rec.rendering_active:
                    rec.preempt_event.set()
            if self._seek is not None and not self._seek.finished:
                self._seek.cancelled.set()
            deadline = time.monotonic() + max(0.0, timeout)
            while not self._stop_worker.is_set() and (
                self._idle_gpu_active or any(r.rendering_active for r in self._jobs.values())
            ):
                remaining = deadline - time.monotonic()
                if remaining <= 0:
                    break
                self._gpu_idle_cv.wait(timeout=min(0.1, remaining))
            ready = not self._idle_gpu_active and not any(r.rendering_active for r in self._jobs.values())
        try:
            yield ready
        finally:
            with self._lock:
                self._photo_requests = max(0, self._photo_requests - 1)
                if self._photo_requests == 0:
                    self._scheduler_wake.set()

    def _weights_snapshot(self) -> tuple[bool, tuple[tuple[str, int, int], ...]]:
        nunif_ok = (self.config.nunif_dir / "iw3" / "__init__.py").is_file()
        nunif_home = os.getenv("NUNIF_HOME", "").strip()
        models_root = Path(os.path.expanduser(nunif_home)) if nunif_home else self.config.models_dir
        ckpt_dir = models_root / "iw3" / "pretrained_models" / "hub" / "checkpoints"
        entries: list[tuple[str, int, int]] = []
        if ckpt_dir.is_dir():
            try:
                for entry in os.scandir(ckpt_dir):
                    if not entry.is_file() or entry.name.endswith(".part"):
                        continue
                    try:
                        st = entry.stat()
                    except OSError:
                        continue
                    if st.st_size > 0:
                        entries.append((entry.name, st.st_size, st.st_mtime_ns))
            except OSError:
                pass
        entries.sort()
        return nunif_ok, tuple(entries)

    def maybe_recover_prewarm(self) -> bool:
        """Retry GPU prewarm once after model weights appear on disk following an initial error."""
        if self.engine_state != "error" or not self.config.prewarm_gpu or self._stop_worker.is_set():
            return False
        snap = self._weights_snapshot()
        if not snap[0] or not snap[1] or snap == self._prewarm_failed_snapshot:
            return False
        self._prewarm_retry_requested.set()
        self._scheduler_wake.set()
        return True

    def _run_prewarm(self) -> None:
        with self._lock:
            self._idle_gpu_active = True
        try:
            start = time.perf_counter()
            self.engine.warmup()
            self.engine_state = "ready"
            self._prewarm_failed_snapshot = None
            logger.info("GPU prewarm completed in %.2fs", time.perf_counter() - start)
        except Exception:
            self.engine_state = "error"
            self._prewarm_failed_snapshot = self._weights_snapshot()
            logger.exception("GPU prewarm failed; jobs will initialize the engine on demand")
        finally:
            with self._lock:
                self._idle_gpu_active = False
                self._gpu_idle_cv.notify_all()

    def _worker_loop(self) -> None:
        try:
            if self.config.prewarm_gpu:
                self._run_prewarm()
        finally:
            self.gpu_startup_done.set()
        while not self._stop_worker.is_set():
            rec = None
            try:
                with self._lock:
                    photo_waiting = self._photo_requests > 0
                if photo_waiting:
                    self._scheduler_wake.wait(timeout=0.05)
                    self._scheduler_wake.clear()
                    continue
                if self._prewarm_retry_requested.is_set():
                    self._prewarm_retry_requested.clear()
                    if self.engine_state == "error" and self.config.prewarm_gpu:
                        self.engine_state = "warming"
                        self._run_prewarm()
                        continue
                with self._lock:
                    seek = self._seek
                    # Release the window when the player leaves or the GPU returns to linear work.
                    if seek and seek.finished and (
                        seek.cancelled.is_set() or time.monotonic() - seek.last_request >= SEEK_IDLE_SECONDS
                    ):
                        self._forget_seek(seek.job)
                        seek = None
                if seek and not seek.finished:
                    self._run_seek(seek)
                    continue
                # Avoid re-encoding the prefix between consecutive windows.
                # A paused/abandoned stream yields back to the ordinary queue.
                if (seek and not seek.cancelled.is_set() and seek.produced
                        and time.monotonic() - seek.last_request < SEEK_IDLE_SECONDS):
                    self._scheduler_wake.wait(timeout=.25)
                    self._scheduler_wake.clear()
                    continue
                rec, phase = self._select_next_gpu_task()
                if rec is None:
                    if self._idle_gpu_work is not None:
                        with self._lock:
                            self._idle_gpu_active = True
                        try:
                            did_idle = self._idle_gpu_work(self._video_needs_gpu)
                        finally:
                            with self._lock:
                                self._idle_gpu_active = False
                                self._gpu_idle_cv.notify_all()
                        if did_idle:
                            continue
                    self._scheduler_wake.wait(timeout=0.25)
                    self._scheduler_wake.clear()
                    continue
                self._run_gpu_phase(rec, phase=phase)
            except Exception as exc:
                try:
                    self._worker_error(rec, exc, gpu=True)
                except Exception:
                    logger.exception("Unhandled error inside GPU _worker_error")

    @staticmethod
    def _sync_staging_hls(
        stage_dir: Path,
        job_dir: Path,
        sync_playlist: bool,
        *,
        prefix: str = "",
        partial: bool = False,
        minimum_seconds: float = 0.0,
        base_entries: Sequence[tuple[str, float, int]] = (),
        cc_aligner: TsCcAligner | None = None,
    ) -> HlsPlaylistProgress | None:
        if not sync_playlist:
            return None
        return publish_hls(
            stage_dir,
            job_dir,
            prefix=prefix or f"v{uuid.uuid4().hex[:12]}_",
            partial=partial,
            require_end=not partial,
            minimum_seconds=minimum_seconds,
            base_entries=base_entries,
            cc_aligner=cc_aligner,
        )

    def _render_plan_signature(
        self, rec: JobRecord, media: ResolvedMedia
    ) -> tuple[tuple[Any, ...], float, str] | None:
        effective_stereo: StereoMode = "2d" if rec.item.is_native_3d else rec.item.stereo_mode
        build_plan = getattr(self.engine, "build_render_plan", None)
        if build_plan is None:
            return None
        try:
            bp_kwargs: dict[str, Any] = {}
            if "render_profile" in inspect.signature(build_plan).parameters:
                bp_kwargs["render_profile"] = rec.item.render_profile
            if "output_profile" in inspect.signature(build_plan).parameters:
                bp_kwargs["output_profile"] = rec.item.output_profile
            if "realtime_eye_height" in inspect.signature(build_plan).parameters:
                bp_kwargs["realtime_eye_height"] = rec.pico_eye_height
            plan = build_plan(media, rec.item.quality_preset, effective_stereo, **bp_kwargs)
            _, _, out_w, out_h = self._resolve_dims(
                media.width,
                media.height,
                rec.item.stereo_mode,
                rec.item.quality_preset,
                rec.item.is_native_3d,
                render_profile=rec.item.render_profile,
                output_profile=rec.item.output_profile,
                realtime_eye_height=rec.pico_eye_height,
            )
            sig = (
                plan.output_fps_rational,
                plan.video_codec,
                out_w,
                out_h,
                effective_stereo,
                rec.item.quality_preset,
                self.config.segment_seconds,
                rec.item.render_profile,
                rec.item.output_profile,
            )
            return sig, plan.output_fps, plan.output_fps_rational
        except Exception:
            return None

    def _plan_resume(
        self,
        rec: JobRecord,
        media: ResolvedMedia,
        job_dir: Path,
        full_duration: float,
        plan_info: tuple[tuple[Any, ...], float, str] | None,
    ) -> _ResumePlan | None:
        if not self._can_resume or rec.media is None or media.local_path != rec.media.local_path:
            return None
        if rec.hls_source_path != media.local_path:
            return None
        if plan_info is None or rec.hls_plan_sig != plan_info[0]:
            return None
        existing = parse_hls_playlist(job_dir / "index.m3u8")
        if not existing.exists or existing.segments_count == 0 or not existing.segment_ends:
            return None
        _, out_fps, out_fps_rational = plan_info
        try:
            out_rate = Fraction(out_fps_rational)
        except (ValueError, ZeroDivisionError):
            return None
        if out_rate <= 0:
            return None
        gop = segment_frames(out_fps, self.config.segment_seconds)
        period = float(gop / out_rate)
        durations = [
            existing.segment_ends[i] - (existing.segment_ends[i - 1] if i > 0 else 0.0)
            for i in range(existing.segments_count)
        ]
        # Verify every prefix segment up to max_uniform has uniform GOP duration before probing the tail.
        max_uniform = 0
        for dur in durations:
            if abs(dur - period) > 0.002:
                break
            max_uniform += 1
        if max_uniform <= 0:
            return None

        video_dur, audio_dur = probe_stream_durations(self.config.ffprobe_bin, media.local_path)
        resume_limit = min(full_duration, media.duration_seconds)
        if video_dur is not None:
            resume_limit = min(resume_limit, video_dur)
        tail_margin = max(0.35, 3.0 / max(1.0, out_fps))

        keep = max_uniform
        last_bounds = None
        while keep > 0:
            name, _size = existing.segment_sizes[keep - 1]
            bounds = probe_segment_bounds(self.config.ffprobe_bin, job_dir / name)
            if bounds is None:
                return None
            # Reject incomplete video GOPs and abnormal trailing audio overrun/underrun.
            if bounds.video_frames != gop:
                keep -= 1
                continue
            if bounds.audio_packets > 0 and abs(bounds.audio_end_ticks - bounds.video_end_ticks) > _RESUME_AUDIO_OVERRUN_MAX_TICKS:
                keep -= 1
                continue
            start_seconds = float(keep * gop / out_rate)
            if start_seconds >= resume_limit - tail_margin:
                # Keep a real video tail for FFmpeg to decode frames and finalize ENDLIST cleanly.
                keep -= 1
                continue
            last_bounds = bounds
            break

        if keep <= 0 or last_bounds is None:
            return None

        base_entries = tuple(
            (existing.segment_sizes[i][0], durations[i], existing.segment_sizes[i][1])
            for i in range(keep)
        )
        start_seconds = float(keep * gop / out_rate)
        audio_delta = (last_bounds.audio_end_ticks - last_bounds.video_end_ticks) if last_bounds.audio_packets > 0 else 0
        return _ResumePlan(
            base_entries=base_entries,
            base_seconds=round(sum(durations[:keep]), 3),
            base_frames=keep * gop,
            start_seconds=start_seconds,
            audio_resume_delta_ticks=audio_delta,
            audio_duration=audio_dur if media.has_audio else None,
            cc_aligner=TsCcAligner(anchor_segment=job_dir / base_entries[-1][0]),
        )

    def _record_playlist(self, job_id: str, hls: HlsPlaylistProgress, *, path: str = "",
                         start: int = 0) -> None:
        if hls.playlist_bytes:
            self._usage.record(job_id, path + "index.m3u8", hls.playlist_bytes)
        for name, size in hls.segment_sizes[start:]:
            self._usage.record(job_id, path + name, size)

    def _run_gpu_phase(self, rec: JobRecord, phase: str) -> None:
        # Include selection state, metadata, recycling and mkdir in the guard.
        # A failed setup must not strand the only GPU worker or an active flag.
        try:
            self._render_phase(rec, phase)
        except Exception as exc:
            if not rec.cancel_event.is_set() or isinstance(exc, CacheCapacityError) or _is_no_space_error(exc):
                self._worker_error(rec, exc, gpu=True)
        finally:
            should_cleanup = False
            with self._lock:
                rec.rendering_active = False
                rec.linear = None
                if not rec.deleted:
                    self._publish(rec)
                if not rec.download_active and not rec.cleaning_active:
                    if rec.cleanup_failed_artifacts and not rec.deleted:
                        rec.cleanup_failed_artifacts = False
                        rec.cleaning_active = True
                        rec.done_event.clear()
                        should_cleanup = True
                    else:
                        self._mark_idle_if_done_locked(rec)
                self._gpu_idle_cv.notify_all()
            if should_cleanup:
                self._finish_cleanup_and_persist(rec, persist=True)
            self._scheduler_wake.set()
        if not rec.deleted and rec.item.status in {"ready_full", "error"}:
            try:
                self._enforce_lru_quota(exclude_job_id=rec.item.id if rec.item.status == "error" else None)
            except CacheCapacityError as exc:
                logger.warning("%s", exc)

    def _render_phase(self, rec: JobRecord, phase: str) -> None:
        job_id = rec.item.id
        with self._lock:
            if self._photo_requests > 0 or (self._seek and not self._seek.finished):
                return
            if rec.deleted or rec.cancel_event.is_set() or rec.item.status == "error":
                self._mark_idle_if_done_locked(rec)
                return
            media = rec.media or rec.head_media
            if media is None:
                return
            rec.rendering_active = True
            rec.render_gen += 1
            render_gen = rec.render_gen
            rec.linear = SequentialRead() if phase == "full" else None
            rec.preempt_event.clear()
            rec.done_event.clear()

            was_prewarmed = rec.prewarmed_done
            if not was_prewarmed:
                rec.item.status = "buffering"
                rec.item.stage = "rendering_prebuffer"
                rec.item.seekable = False
                rec.item.progress = max(rec.item.progress, 0.01)
            else:
                rec.item.status = "ready_partial"
                rec.item.stage = "rendering_full"
                rec.item.seekable = False
            self._persist_job(rec)

        job_dir = self.cache.job_dir(job_id)
        self._enforce_lru_quota(reserve_bytes=128 * 1024 * 1024, for_job_id=job_id)
        full_duration = max(rec.item.duration_seconds, media.duration_seconds)
        target_prebuffer = self.config.target_prebuffer_seconds(full_duration)

        if phase == "prewarm":
            min_slice = max(target_prebuffer + self.config.segment_seconds, self.config.prewarm_slice_seconds)
            if rec.media is None and rec.head_media is not None:
                # Using head_24s.mp4 slice directly
                max_seconds: float | None = min(media.duration_seconds, min_slice)
            elif min_slice < full_duration:
                max_seconds = min_slice
            else:
                max_seconds = min(media.duration_seconds, target_prebuffer + self.config.segment_seconds)
        else:
            max_seconds = None

        probe = getattr(self.engine, "select_pico_realtime_height", None)
        if (rec.item.output_profile == "pico_space_pro" and rec.item.render_profile == "realtime"
                and rec.item.stereo_mode == "sbs" and not rec.item.is_native_3d
                and not rec.pico_eye_height and probe is not None):
            level = probe(media, rec.item.quality_preset, divergence=rec.item.divergence,
                          convergence=rec.item.convergence, auto_convergence=rec.item.auto_convergence,
                          cancel_event=rec.cancel_event, preempt_event=rec.preempt_event)
            if not level or rec.preempt_event.is_set() or rec.cancel_event.is_set():
                return
            _, _, width, height = self._resolve_dims(
                media.width, media.height, rec.item.stereo_mode, rec.item.quality_preset, False,
                render_profile="realtime", output_profile=rec.item.output_profile, realtime_eye_height=level)
            with self._lock:
                rec.pico_eye_height = level
                rec.item.width, rec.item.height = width, height
                self._publish(rec)

        plan_info = self._render_plan_signature(rec, media)
        resume_plan: _ResumePlan | None = None
        if phase == "full" and (job_dir / "index.m3u8").exists():
            resume_plan = self._plan_resume(rec, media, job_dir, full_duration, plan_info)
        base_entries = resume_plan.base_entries if resume_plan is not None else ()
        base_seconds = resume_plan.base_seconds if resume_plan is not None else 0.0
        base_frames = resume_plan.base_frames if resume_plan is not None else 0
        base_segments = len(base_entries)
        cc_aligner = resume_plan.cc_aligner if resume_plan is not None else None
        if resume_plan is not None:
            with self._lock:
                if rec.linear is not None:
                    rec.linear.segments = base_segments
            logger.info(
                "Resuming %s from %.3fs (%d kept segments, %d frames, audio_delta=%d ticks)",
                job_id,
                resume_plan.start_seconds,
                base_segments,
                base_frames,
                resume_plan.audio_resume_delta_ticks,
            )

        # A prewarm is never allowed to expose FFmpeg's temporary ENDLIST.
        # Later attempts get fresh immutable URLs so ongoing playback can finish old segments.
        use_staging = phase == "prewarm" or was_prewarmed or resume_plan is not None or (job_dir / "index.m3u8").exists()
        render_dir = (job_dir / "_full_stage") if use_staging else job_dir
        prefix = f"v{uuid.uuid4().hex[:12]}_" if use_staging else ""
        if use_staging:
            if render_dir.exists():
                if not recycle_inside_cache(render_dir, self.config.cache_dir):
                    raise OSError("旧 HLS 暂存目录回收失败")
                with self._lock:
                    self._usage.discard_staging(job_id)
            render_dir.mkdir()

        last_hls: HlsPlaylistProgress | None = None
        rate_anchor: tuple[float, float] | None = None
        last_disk_check = time.monotonic()
        disk_exhausted = False
        same_volume_recycle_stalled = False

        def _on_progress(snap: ProgressSnapshot) -> None:
            nonlocal last_hls, rate_anchor, last_disk_check, disk_exhausted, same_volume_recycle_stalled
            if rec.deleted or rec.cancel_event.is_set():
                return
            now_mono = time.monotonic()
            if self.cache.min_free_bytes > 0 and (now_mono - last_disk_check) >= 5.0:
                last_disk_check = now_mono
                free_now = self.cache.disk_free_bytes()
                if free_now is not None and free_now < self.cache.min_free_bytes:
                    if not same_volume_recycle_stalled:
                        try:
                            self._enforce_lru_quota(reserve_bytes=0)
                        except CacheCapacityError as cap_exc:
                            if cap_exc.disk_constrained and not cap_exc.recycle_reclaimed_disk:
                                same_volume_recycle_stalled = True
                    if self._disk_critically_low():
                        disk_exhausted = True
                        rec.cancel_event.set()
                        return
            hls = snap.hls
            changed = hls.exists and hls is not last_hls and not hls.ended
            cum_buffered = round(base_seconds + hls.buffered_seconds, 3)
            live = None
            if changed and use_staging:
                live = self._sync_staging_hls(
                    render_dir,
                    job_dir,
                    sync_playlist=cum_buffered + 0.001 >= rec.item.buffered_seconds,
                    prefix=prefix,
                    partial=True,
                    minimum_seconds=rec.item.buffered_seconds,
                    base_entries=base_entries,
                    cc_aligner=cc_aligner,
                )
            with self._lock:
                if rec.deleted or rec.cancel_event.is_set():
                    return
                effective_fps = snap.output_fps if getattr(snap, "output_fps", 0.0) > 0 else media.fps
                expected_full_frames = max(1, int(round(full_duration * effective_fps)))
                cum_frames = base_frames + snap.frames_processed
                cum_total_frames = max(1, expected_full_frames, base_frames + snap.total_frames)
                frac = cum_frames / float(cum_total_frames)
                rec.item.progress = round(min(0.995, max(rec.item.progress, 0.01, frac)), 4)

                if changed:
                    cum_segments = base_segments + hls.segments_count
                    if rec.linear:
                        rec.linear.segments = cum_segments
                    # Model loading and CUDA autotuning can dominate the first
                    # minute. Measure actual output after the first closed GOP.
                    if rate_anchor is None:
                        rate_anchor = hls.buffered_seconds, snap.elapsed_seconds
                    elif hls.buffered_seconds - rate_anchor[0] >= 1.98 and snap.elapsed_seconds > rate_anchor[1]:
                        rec.recent_rate = (hls.buffered_seconds - rate_anchor[0]) / (snap.elapsed_seconds - rate_anchor[1])
                        rate_anchor = hls.buffered_seconds, snap.elapsed_seconds
                    start = 0
                    if last_hls and hls.segment_sizes[:last_hls.segments_count] == last_hls.segment_sizes:
                        start = last_hls.segments_count
                    self._record_playlist(job_id, hls, path="_full_stage/" if use_staging else "", start=start)
                    if live:
                        self._record_playlist(job_id, live)
                    if live or not use_staging:
                        rec.prefix = (live or hls).segment_sizes
                        new_buf = min(full_duration, (live or hls).buffered_seconds)
                        rec.item.buffered_seconds = round(max(rec.item.buffered_seconds, new_buf), 3)
                    last_hls = hls

                if (
                    not rec.prewarmed_done
                    and changed
                    and (base_segments + hls.segments_count) >= 1
                    and rec.item.buffered_seconds >= target_prebuffer
                ):
                    rec.prewarmed_done = True
                    rec.item.status = "ready_partial"
                    rec.item.stage = "prewarmed" if phase == "prewarm" else "rendering_full"
                    rec.item.seekable = False
                    self._persist_job(rec)

                if not hls.ended and rec.prewarmed_done and phase == "full" and self._should_preempt_after_prewarm(rec):
                    rec.preempt_event.set()

                rec.metrics.frames_processed = max(rec.metrics.frames_processed, cum_frames)
                rec.metrics.total_frames = max(expected_full_frames, base_frames + snap.total_frames)
                rec.metrics.elapsed_seconds = snap.elapsed_seconds
                rec.metrics.processing_fps = snap.processing_fps
                rec.metrics.realtime_factor = snap.realtime_factor
                rec.metrics.source_fps = media.fps
                rec.metrics.output_fps = effective_fps
                rec.metrics.segments_ready = max(rec.metrics.segments_ready, base_segments + snap.hls.segments_count)
                rec.metrics.scene_cuts_detected = snap.scene_cuts_detected
                if getattr(snap, "depth_model", ""):
                    rec.metrics.depth_model = snap.depth_model
                if getattr(snap, "stereo_method", ""):
                    rec.metrics.stereo_method = snap.stereo_method
                if getattr(snap, "video_codec", ""):
                    rec.metrics.video_codec = snap.video_codec
                if getattr(snap, "output_fps", 0.0) > 0:
                    rec.item.fps = snap.output_fps
                if getattr(snap, "out_width", 0) > 0 and getattr(snap, "out_height", 0) > 0:
                    rec.item.width = snap.out_width
                    rec.item.height = snap.out_height
                    if rec.pico_eye_height and getattr(snap, "pico_eye_height", 0):
                        rec.pico_eye_height = snap.pico_eye_height
                self._publish(rec)

        try:
            try:
                final_snap = self._invoke_engine_convert(
                    media=media,
                    job_dir=render_dir,
                    stereo_mode=rec.item.stereo_mode,
                    divergence=rec.item.divergence,
                    convergence=rec.item.convergence,
                    cancel_event=rec.cancel_event,
                    on_progress=_on_progress,
                    quality_preset=rec.item.quality_preset,
                    max_seconds=max_seconds,
                    is_native_3d=rec.item.is_native_3d,
                    preempt_event=rec.preempt_event,
                    auto_convergence=rec.item.auto_convergence,
                    start_seconds=resume_plan.start_seconds if resume_plan is not None else None,
                    audio_resume_delta_ticks=resume_plan.audio_resume_delta_ticks if resume_plan is not None else None,
                    audio_duration=resume_plan.audio_duration if resume_plan is not None else None,
                    render_profile=rec.item.render_profile,
                    output_profile=rec.item.output_profile,
                    realtime_eye_height=rec.pico_eye_height,
                )
            except InterruptedError:
                if disk_exhausted and not rec.deleted:
                    raise OSError(errno.ENOSPC, DISK_FULL_USER_MESSAGE) from None
                raise

            was_preempted = rec.preempt_event.is_set()
            is_partial_slice = (phase == "prewarm") or was_preempted
            if rec.deleted:
                return
            if disk_exhausted:
                raise OSError(errno.ENOSPC, DISK_FULL_USER_MESSAGE)
            if rec.cancel_event.is_set():
                return
            # An immediate preemption may produce no segment. Keep the previous
            # playable generation and retry later instead of publishing an empty one.
            cum_final_seconds = round(base_seconds + final_snap.hls.buffered_seconds, 3)
            caught_up = cum_final_seconds + 0.001 >= rec.item.buffered_seconds
            published_new_live = False
            if was_preempted and (not caught_up or not final_snap.hls.segments_count):
                hls_now = parse_hls_playlist(job_dir / "index.m3u8")
            else:
                stage_hls = HlsPlaylistReader(render_dir / "index.m3u8").read(strict=True)
                cum_check = HlsPlaylistProgress(
                    exists=stage_hls.exists,
                    segments_count=base_segments + stage_hls.segments_count,
                    buffered_seconds=round(base_seconds + stage_hls.buffered_seconds, 3),
                    ended=stage_hls.ended,
                )
                if not is_partial_slice and (not stage_hls.ended or not self._covers_duration(
                    cum_check, full_duration, final_snap.output_fps or media.fps
                )):
                    raise OSError("HLS 整片转换未完成")
                if use_staging:
                    for preview in render_dir.glob("preview_*.png"):
                        tmp = job_dir / (preview.name + ".publish.tmp")
                        shutil.copy2(preview, tmp)
                        tmp.replace(job_dir / preview.name)
                    live = self._sync_staging_hls(
                        render_dir,
                        job_dir,
                        True,
                        prefix=prefix,
                        partial=is_partial_slice,
                        minimum_seconds=0.0 if not is_partial_slice else max(rec.item.buffered_seconds, cum_check.buffered_seconds),
                        base_entries=base_entries,
                        cc_aligner=cc_aligner,
                    )
                    assert live is not None
                    hls_now = live
                    published_new_live = True
                elif is_partial_slice and stage_hls.ended:
                    hls_now = publish_hls(job_dir, job_dir, prefix="", partial=True)
                    published_new_live = True
                else:
                    hls_now = stage_hls
                    published_new_live = True
            if not was_preempted and is_partial_slice and hls_now.buffered_seconds + 0.001 < target_prebuffer:
                raise OSError("HLS 预热片段长度不足")
            if published_new_live:
                rec.hls_source_path = media.local_path
                if plan_info is not None:
                    sig = plan_info[0]
                    actual_codec = getattr(final_snap, "video_codec", "") or sig[1]
                    actual_w = getattr(final_snap, "out_width", 0) or sig[2]
                    actual_h = getattr(final_snap, "out_height", 0) or sig[3]
                    rec.hls_plan_sig = (sig[0], actual_codec, actual_w, actual_h, *sig[4:])
                else:
                    rec.hls_plan_sig = None
            if not is_partial_slice:
                head_slice = job_dir / "head_24s.mp4"
                if head_slice.exists() and media.local_path != head_slice:
                    try:
                        if recycle_inside_cache(head_slice, self.config.cache_dir):
                            rec.head_media = None
                            with self._lock:
                                self._usage.discard(job_id, head_slice.name)
                    except OSError as exc:
                        logger.debug("Deferred cleanup of head_24s.mp4 for %s: %s", job_id, exc)
            self.engine_state = "ready"
            # Exact known outputs only. No tree walk on the GPU completion path.
            extra_sizes = {}
            for name in ("cover.jpg", "preview_sbs.png", "preview_depth.png", "preview_anaglyph.png"):
                try:
                    extra_sizes[name] = (job_dir / name).stat().st_size
                except FileNotFoundError:
                    continue
            with self._lock:
                if rec.deleted or rec.cancel_event.is_set():
                    return
                self._record_playlist(job_id, hls_now)
                # FFmpeg flushes an incomplete last GOP on preemption. Never serve
                # that fragment as a whole segment of the fixed VOD timeline.
                rec.prefix = hls_now.segment_sizes
                rec.cached_ends = hls_now.segment_ends
                if is_partial_slice and hls_now.segment_ends:
                    grid = rec.timeline or Timeline.create(media.duration_seconds, media.fps_rational,
                        final_snap.output_fps or media.fps, self.config.segment_seconds)
                    ends = hls_now.segment_ends
                    last_duration = ends[-1] - (ends[-2] if len(ends) > 1 else 0)
                    if grid and last_duration + .001 < grid.period:
                        rec.prefix = rec.prefix[:-1]
                for name, size in extra_sizes.items():
                    self._usage.record(job_id, name, size)
                rec.metrics.source_fps = media.fps
                rec.metrics.output_fps = rec.item.fps = final_snap.output_fps or media.fps
                if published_new_live:
                    rec.metrics.frames_processed = base_frames + final_snap.frames_processed
                else:
                    rec.metrics.frames_processed = max(rec.metrics.frames_processed, base_frames)
                rec.metrics.elapsed_seconds = final_snap.elapsed_seconds
                rec.metrics.processing_fps = final_snap.processing_fps
                rec.metrics.realtime_factor = final_snap.realtime_factor
                rec.metrics.segments_ready = hls_now.segments_count
                rec.metrics.scene_cuts_detected = final_snap.scene_cuts_detected
                rec.metrics.depth_model = final_snap.depth_model or rec.metrics.depth_model
                rec.metrics.stereo_method = final_snap.stereo_method or rec.metrics.stereo_method
                rec.metrics.video_codec = final_snap.video_codec or rec.metrics.video_codec
                if getattr(final_snap, "out_width", 0) > 0 and getattr(final_snap, "out_height", 0) > 0:
                    rec.item.width = final_snap.out_width
                    rec.item.height = final_snap.out_height
                rec.item.buffered_seconds = hls_now.buffered_seconds
                if is_partial_slice:
                    rec.prewarmed_done = (
                        hls_now.segments_count > 0 and rec.item.buffered_seconds + 0.001 >= target_prebuffer
                    )
                    rec.item.status = "ready_partial" if rec.prewarmed_done else "queued"
                    rec.item.stage = "prewarmed" if rec.prewarmed_done else "queued"
                    rec.item.seekable = False
                    frac = rec.item.buffered_seconds / max(1.0, full_duration)
                    rec.item.progress = round(min(0.95, max(rec.item.progress, 0.05, frac)), 4)
                else:
                    rec.prewarmed_done = True
                    rec.item.status = "ready_full"
                    rec.item.stage = "ready_full"
                    rec.item.progress = 1.0
                    rec.item.download_progress = 1.0
                    rec.item.duration_seconds = hls_now.buffered_seconds
                    rec.item.seekable = True
                    rec.item.error = None
                    rec.metrics.total_frames = base_frames + final_snap.total_frames
                self._persist_job(rec)
            # Retire superseded segments (e.g., dropped tail GOP or prewarm/head slices);
            # actual recycling waits out _stale_segment_grace_seconds so active players do not 404.
            if hls_now.exists:
                self._retire_and_sweep_stale_segments(
                    rec,
                    job_dir,
                    {name for name, _ in hls_now.segment_sizes},
                    allow_while_rendering=True,
                    expected_render_gen=render_gen,
                )
        finally:
            if use_staging and render_dir.exists():
                try:
                    if recycle_inside_cache(render_dir, self.config.cache_dir):
                        with self._lock:
                            self._usage.discard_staging(job_id)
                except Exception as exc:
                    logger.warning("Staging cleanup failed for %s: %s", job_id, exc)
