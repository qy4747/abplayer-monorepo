from __future__ import annotations

import json
import logging
import math
import os
import re
import shutil
import stat
import subprocess
import threading
import time
from collections import deque
from collections.abc import Callable, Sequence
from dataclasses import dataclass, field
from fractions import Fraction
from pathlib import Path

from ..config import ServerConfig
from ..recycle import recycle_inside_cache

logger = logging.getLogger(__name__)

_EXTINF_RE = re.compile(r"^#EXTINF:([0-9]+(?:\.[0-9]+)?),")
_SEGMENT_RE = re.compile(r"[a-zA-Z0-9_-]+\.ts")
_TAG_DURATION_RE = re.compile(r"^(\d+):(\d+):(\d+(?:\.\d+)?)$")


@dataclass(slots=True, frozen=True)
class HlsPlaylistProgress:
    exists: bool
    segments_count: int
    buffered_seconds: float
    ended: bool
    segment_sizes: tuple[tuple[str, int], ...] = ()
    playlist_bytes: int = 0
    segment_ends: tuple[float, ...] = ()


_EMPTY = HlsPlaylistProgress(False, 0, 0.0, False)


class HlsPlaylistReader:
    """Per-encoder EVENT reader. A new encoder/attempt never inherits the old prefix."""

    def __init__(self, path: Path) -> None:
        self.path = path
        self._identity: tuple[int, int] | None = None
        self._directory_stamp = -1
        self.text = ""
        self._seconds = 0.0
        self.progress = _EMPTY

    def read(self, *, strict: bool = False) -> HlsPlaylistProgress:
        try:
            # Windows may briefly deny open while FFmpeg atomically replaces
            # the playlist. Never retry malformed data or an arbitrary I/O error.
            if strict and os.name == "nt":
                for delay in (0.005, 0.015, 0.035):
                    try:
                        return self._read(strict)
                    except PermissionError:
                        time.sleep(delay)
            return self._read(strict)
        except (OSError, ValueError) as exc:
            self._identity = None
            self.text = ""
            self.progress = _EMPTY
            if strict:
                raise OSError(f"Invalid HLS playlist {self.path}: {exc}") from exc
            return _EMPTY

    def _read(self, strict: bool) -> HlsPlaylistProgress:
        # Read from one open file: FFmpeg replaces the path atomically. Neither
        # timestamp nor size identifies an in-place rewrite with the same length.
        with self.path.open("rb") as stream:
            st = os.fstat(stream.fileno())
            raw = stream.read()
        text = raw.decode("utf-8")
        identity = (st.st_dev, st.st_ino)
        directory_stamp = self.path.parent.stat().st_mtime_ns
        same_file = identity == self._identity
        if not strict and same_file and text == self.text and directory_stamp == self._directory_stamp:
            return self.progress

        append = (same_file and not self.progress.ended and self.text.endswith("\n")
                  and len(text) > len(self.text) and text.startswith(self.text))
        if not text.startswith("#EXTM3U"):
            raise ValueError("missing EXTM3U")
        names = [name for name, _ in self.progress.segment_sizes] if append else []
        ends = list(self.progress.segment_ends) if append else []
        total = self._seconds if append else 0.0
        pending = None
        ended = False
        for line in (text[len(self.text):] if append else text).splitlines():
            line = line.strip()
            if not line:
                continue
            if ended:
                raise ValueError("data after ENDLIST")
            if line == "#EXT-X-ENDLIST":
                ended = True
            elif line.startswith("#EXTINF:"):
                match = _EXTINF_RE.match(line)
                if not match or pending is not None:
                    raise ValueError("invalid EXTINF")
                pending = float(match[1])
                if not 0 < pending < math.inf:
                    raise ValueError("invalid segment duration")
            elif not line.startswith("#"):
                if pending is None or not _SEGMENT_RE.fullmatch(line):
                    raise ValueError("invalid segment URI")
                names.append(line)
                total += pending
                ends.append(total)
                pending = None
        if pending is not None or not names or len(set(names)) != len(names):
            raise ValueError("empty, incomplete or duplicate segment")

        # Directory changes (including removal of an older .ts) invalidate
        # cached file sizes even when the manifest itself did not change.
        sizes = []
        for name in names:
            segment = self.path.parent / name
            st = segment.stat(follow_symlinks=False)
            if st.st_size <= 0 or not stat.S_ISREG(st.st_mode):
                raise ValueError(f"invalid segment {name}")
            sizes.append((name, st.st_size))
        self.text, self._identity = text, identity
        self._directory_stamp = directory_stamp
        self._seconds = total
        self.progress = HlsPlaylistProgress(True, len(names), round(total, 3), ended, tuple(sizes), len(raw), tuple(ends))
        return self.progress


def parse_hls_playlist(m3u8_path: Path) -> HlsPlaylistProgress:
    return HlsPlaylistReader(m3u8_path).read()


@dataclass(slots=True, frozen=True)
class SegmentBounds:
    """Exact MPEG-TS 90kHz packet boundaries for a single .ts segment."""

    video_frames: int
    video_end_ticks: int
    audio_packets: int
    audio_end_ticks: int


@dataclass(slots=True)
class TsCcAligner:
    """Aligns MPEG-TS 4-bit continuity counters across an independently encoded resume seam."""

    anchor_segment: Path
    _resolved_key: tuple[str, int, int] | None = None
    _offsets: dict[int, int] = field(default_factory=dict)

    def offsets_for(self, first_resumed_segment: Path) -> dict[int, int]:
        st = first_resumed_segment.stat()
        key = (str(first_resumed_segment), st.st_size, st.st_mtime_ns)
        if self._resolved_key != key:
            self._offsets = compute_ts_cc_offsets(self.anchor_segment, first_resumed_segment)
            self._resolved_key = key
        return self._offsets


def probe_segment_bounds(ffprobe_bin: str, segment_path: Path) -> SegmentBounds | None:
    """Return exact MPEG-TS 90kHz packet bounds for `segment_path`, or None if unreadable."""
    if not segment_path.is_file():
        return None
    try:
        result = subprocess.run(
            [
                ffprobe_bin,
                "-v",
                "error",
                "-show_packets",
                "-show_entries",
                "packet=codec_type,pts,duration",
                "-of",
                "json",
                str(segment_path),
            ],
            capture_output=True,
            text=True,
            timeout=10,
            check=True,
        )
        packets = json.loads(result.stdout or "{}").get("packets") or []
    except (OSError, subprocess.SubprocessError, ValueError):
        return None
    video_frames = 0
    video_end = 0
    audio_packets = 0
    audio_end = 0
    for pkt in packets:
        ctype = pkt.get("codec_type")
        pts_raw = pkt.get("pts")
        if pts_raw is None:
            continue
        try:
            pts = int(pts_raw)
            dur = int(pkt.get("duration") or 0)
        except (TypeError, ValueError):
            continue
        end = pts + max(0, dur)
        if ctype == "video":
            video_frames += 1
            if end > video_end:
                video_end = end
        elif ctype == "audio":
            audio_packets += 1
            if end > audio_end:
                audio_end = end
    if video_frames <= 0:
        return None
    return SegmentBounds(
        video_frames=video_frames,
        video_end_ticks=video_end,
        audio_packets=audio_packets,
        audio_end_ticks=audio_end,
    )


def _parse_duration_value(raw: object) -> float | None:
    if raw is None:
        return None
    text = str(raw).strip()
    if not text or text.upper() == "N/A":
        return None
    try:
        val = float(text)
        return val if 0.0 < val < math.inf else None
    except ValueError:
        pass
    match = _TAG_DURATION_RE.match(text)
    if match:
        hours, mins, secs = int(match.group(1)), int(match.group(2)), float(match.group(3))
        val = hours * 3600.0 + mins * 60.0 + secs
        return val if 0.0 < val < math.inf else None
    return None


def probe_stream_durations(ffprobe_bin: str, media_path: Path) -> tuple[float | None, float | None]:
    """Return `(video_duration, audio_duration)` in seconds, supporting MKV/WebM stream tags."""
    try:
        result = subprocess.run(
            [
                ffprobe_bin,
                "-v",
                "error",
                "-show_entries",
                "stream=codec_type,duration:stream_tags",
                "-of",
                "json",
                str(media_path),
            ],
            capture_output=True,
            text=True,
            timeout=10,
            check=True,
        )
        streams = json.loads(result.stdout or "{}").get("streams") or []
    except (OSError, subprocess.SubprocessError, ValueError):
        return None, None
    video_dur: float | None = None
    audio_dur: float | None = None
    for stream in streams:
        ctype = stream.get("codec_type")
        if ctype not in {"video", "audio"}:
            continue
        dur = _parse_duration_value(stream.get("duration"))
        if dur is None:
            tags = stream.get("tags") or {}
            if isinstance(tags, dict):
                exact = None
                prefixed = None
                for k, v in tags.items():
                    kl = str(k).lower()
                    if kl == "duration":
                        exact = _parse_duration_value(v)
                        if exact is not None:
                            break
                    elif kl.startswith("duration-") and prefixed is None:
                        prefixed = _parse_duration_value(v)
                dur = exact if exact is not None else prefixed
        if ctype == "video" and video_dur is None:
            video_dur = dur
        elif ctype == "audio" and audio_dur is None:
            audio_dur = dur
    return video_dur, audio_dur


def probe_audio_duration(ffprobe_bin: str, media_path: Path) -> float | None:
    """Return the first audio stream's duration in seconds when available."""
    return probe_stream_durations(ffprobe_bin, media_path)[1]


def _last_ts_continuity_counters(path: Path) -> dict[int, int]:
    data = path.read_bytes()
    counters: dict[int, int] = {}
    for offset in range(0, len(data) - 187, 188):
        if data[offset] != 0x47:
            continue
        pid = ((data[offset + 1] & 0x1F) << 8) | data[offset + 2]
        counters[pid] = data[offset + 3] & 0x0F
    return counters


def compute_ts_cc_offsets(prev_segment: Path, first_resumed_segment: Path) -> dict[int, int]:
    prev = _last_ts_continuity_counters(prev_segment)
    if not prev:
        return {}
    data = first_resumed_segment.read_bytes()
    first: dict[int, tuple[int, bool]] = {}
    for offset in range(0, len(data) - 187, 188):
        if data[offset] != 0x47:
            continue
        pid = ((data[offset + 1] & 0x1F) << 8) | data[offset + 2]
        if pid not in first:
            first[pid] = (data[offset + 3] & 0x0F, bool(data[offset + 3] & 0x10))
    offsets: dict[int, int] = {}
    for pid, prev_cc in prev.items():
        if pid not in first:
            continue
        first_cc, has_payload = first[pid]
        want = (prev_cc + (1 if has_payload else 0)) & 0x0F
        delta = (want - first_cc) & 0x0F
        if delta:
            offsets[pid] = delta
    return offsets


def copy_ts_with_cc(src: Path, dst: Path, offsets: dict[int, int]) -> None:
    if not offsets:
        shutil.copy2(src, dst)
        return
    data = bytearray(src.read_bytes())
    for offset in range(0, len(data) - 187, 188):
        if data[offset] != 0x47:
            continue
        pid = ((data[offset + 1] & 0x1F) << 8) | data[offset + 2]
        delta = offsets.get(pid, 0)
        if delta:
            data[offset + 3] = (data[offset + 3] & 0xF0) | (((data[offset + 3] & 0x0F) + delta) & 0x0F)
    dst.write_bytes(data)


def publish_hls(
    stage_dir: Path,
    live_dir: Path,
    *,
    prefix: str,
    partial: bool = False,
    require_end: bool = False,
    minimum_seconds: float = 0.0,
    base_entries: Sequence[tuple[str, float, int]] = (),
    cc_aligner: TsCcAligner | None = None,
) -> HlsPlaylistProgress:
    """Publish immutable versioned segment URLs first, then replace only the manifest.

    When `base_entries` is supplied (`(filename, duration, size)` already resident in
    `live_dir`), the kept prefix segments are reused in-place and staged tail segments
    are appended with aligned MPEG-TS continuity counters.
    """
    reader = HlsPlaylistReader(stage_dir / "index.m3u8")
    progress = reader.read(strict=True)
    if require_end and not progress.ended:
        raise OSError("HLS has no ENDLIST")
    base_seconds = sum(dur for _, dur, _ in base_entries)
    total_seconds = round(base_seconds + progress.buffered_seconds, 3)
    if total_seconds + 0.001 < minimum_seconds:
        raise OSError("HLS does not cover the existing playback range")

    published: list[tuple[str, int]] = []
    ends: list[float] = []
    running = 0.0
    max_duration = 0.0
    for name, dur, size in base_entries:
        existing = live_dir / name
        if not existing.is_file() or existing.stat().st_size != size:
            raise OSError(f"Missing kept HLS prefix segment: {name}")
        published.append((name, size))
        running += dur
        ends.append(running)
        if dur > max_duration:
            max_duration = dur

    cc_offsets: dict[int, int] = {}
    if cc_aligner is not None and progress.segment_sizes:
        cc_offsets = cc_aligner.offsets_for(stage_dir / progress.segment_sizes[0][0])

    stage_durations = [
        progress.segment_ends[i] - (progress.segment_ends[i - 1] if i > 0 else 0.0)
        for i in range(len(progress.segment_sizes))
    ]
    for (name, size), dur in zip(progress.segment_sizes, stage_durations):
        dst = live_dir / (prefix + name)
        if not dst.exists():
            tmp = dst.with_suffix(".ts.publish.tmp")
            try:
                copy_ts_with_cc(stage_dir / name, tmp, cc_offsets)
                if tmp.stat().st_size != size:
                    raise OSError(f"Incomplete HLS copy: {name}")
                tmp.replace(dst)
            except BaseException:
                if tmp.exists():
                    try:
                        recycle_inside_cache(tmp, live_dir)
                    except OSError:
                        pass
                raise
        if not dst.is_file() or dst.stat().st_size != size:
            raise OSError(f"Invalid published HLS segment: {dst.name}")
        published.append((dst.name, size))
        running += dur
        ends.append(running)
        if dur > max_duration:
            max_duration = dur

    if base_entries:
        lines = [
            "#EXTM3U",
            "#EXT-X-VERSION:3",
            f"#EXT-X-TARGETDURATION:{max(1, math.ceil(max_duration))}",
            "#EXT-X-MEDIA-SEQUENCE:0",
            "#EXT-X-PLAYLIST-TYPE:EVENT",
            "#EXT-X-INDEPENDENT-SEGMENTS",
        ]
        for name, dur, _ in base_entries:
            lines.append(f"#EXTINF:{dur:.6f},")
            lines.append(name)
        for (name, _), dur in zip(progress.segment_sizes, stage_durations):
            lines.append(f"#EXTINF:{dur:.6f},")
            lines.append(prefix + name)
        if progress.ended and not partial:
            lines.append("#EXT-X-ENDLIST")
    else:
        lines = []
        for line in reader.text.splitlines():
            if partial and line.strip() == "#EXT-X-ENDLIST":
                continue
            lines.append(prefix + line.strip() if _SEGMENT_RE.fullmatch(line.strip()) else line)
    manifest = ("\n".join(lines) + "\n").encode()
    tmp = live_dir / "index.m3u8.publish.tmp"
    try:
        tmp.write_bytes(manifest)
        tmp.replace(live_dir / "index.m3u8")
    except BaseException:
        if tmp.exists():
            try:
                recycle_inside_cache(tmp, live_dir)
            except OSError:
                pass
        raise
    return HlsPlaylistProgress(
        True,
        len(published),
        round(running, 3),
        progress.ended and not partial,
        tuple(published),
        len(manifest),
        tuple(ends),
    )


def segment_frames(fps: float, seconds: float) -> int:
    return max(12, round(fps * seconds))


SegmentCallback = Callable[[int, float, bytes], None]


class _MemoryHls:
    """Join FFmpeg's TS stream and one-entry HLS playlists, in either arrival order."""

    # Bound unindexed output even if a broken muxer never publishes a byte range.
    _LIMIT = 128 << 20

    def __init__(self, publish: SegmentCallback) -> None:
        self.publish = publish
        self.progress = _EMPTY
        self._lock = threading.Lock()
        self._data = bytearray()
        self._ranges: deque[tuple[int, float]] = deque()
        self._offset = 0
        self._duration = 0.0
        self._end = False

    def write(self, chunk: bytes) -> None:
        with self._lock:
            if len(self._data) + len(chunk) > self._LIMIT:
                raise OSError("Excessive unindexed HLS data")
            self._data.extend(chunk)
            self._flush()

    def line(self, text: str) -> None:
        # Only the HLS tags carry metadata. FFmpeg diagnostics share pipe:2.
        if text.startswith("#EXTINF:"):
            if self._duration or self._end:
                raise OSError("Missing HLS byte range")
            self._duration = float(text.split(":", 1)[1].split(",", 1)[0])
        elif text.startswith("#EXT-X-BYTERANGE:"):
            size, offset = map(int, text.split(":", 1)[1].split("@"))
            if (not 0 < size <= self._LIMIT or size % 188 or offset != self._offset
                    or not 0 < self._duration < math.inf):
                raise OSError("Invalid HLS byte range or duration")
            with self._lock:
                self._ranges.append((size, self._duration))
                self._offset += size
                self._duration = 0.0
                self._flush()
        elif text == "#EXT-X-ENDLIST":
            self._end = True

    def _flush(self) -> None:
        while self._ranges and self._ranges[0][0] <= len(self._data):
            size, duration = self._ranges.popleft()
            if self._data[0] != 0x47:
                raise OSError("Missing MPEG-TS sync byte")
            segment = bytes(memoryview(self._data)[:size])
            del self._data[:size]
            index = self.progress.segments_count
            self.publish(index, duration, segment)
            self.progress = HlsPlaylistProgress(True, index + 1, self.progress.buffered_seconds + duration, False)

    def finish(self) -> HlsPlaylistProgress:
        # Both pipes must have reached EOF before checking completeness.
        if not self._end or self._duration or self._ranges or self._data or not self.progress.exists:
            raise OSError("Incomplete in-memory HLS output")
        self.progress = HlsPlaylistProgress(True, self.progress.segments_count, self.progress.buffered_seconds, True)
        return self.progress


class ProgressiveHlsEncoder:
    """Streams raw stereo frames into FFmpeg and publishes closed GOPs atomically."""

    def __init__(
        self,
        config: ServerConfig,
        output_dir: Path | None,
        width: int,
        height: int,
        fps: float,
        fps_rational: str,
        source_audio_path: Path | None,
        has_audio: bool,
        input_pixel_format: str = "rgb24",
        copy_audio: bool = False,
        video_codec: str | None = None,
        segment_prefix: str = "seg",
        start_seconds: float = 0.0,
        on_segment: SegmentCallback | None = None,
        audio_resume_delta_ticks: int | None = None,
        audio_duration: float | None = None,
        video_bitrate: str | None = None,
        video_maxrate: str | None = None,
        video_bufsize: str | None = None,
        output_profile: str = "quest",
    ) -> None:
        if (output_dir is None) != (on_segment is not None):
            raise ValueError("Choose a directory or an in-memory HLS consumer")
        self.config = config
        self.output_dir = output_dir
        self.width = width
        self.height = height
        self.fps = fps
        self.fps_rational = fps_rational
        self.source_audio_path = source_audio_path
        self.has_audio = has_audio
        self.copy_audio = bool(copy_audio and has_audio and source_audio_path is not None)
        self.video_codec = video_codec or config.video_codec
        if config.conversion_error or (self.video_codec not in {"hevc_nvenc", "h264_nvenc"}
                                       and not (config.allow_software_for_tests and self.video_codec == "libx264")):
            raise ValueError(config.conversion_error or "需要 NVIDIA 显卡（CUDA 和 NVENC）")
        self.segment_prefix = segment_prefix or "seg"
        self.start_seconds = start_seconds
        self.audio_resume_delta_ticks = audio_resume_delta_ticks
        self.audio_duration = audio_duration
        auto_br, auto_max, auto_buf = config.effective_video_bitrates(width, height, fps, output_profile)
        self.video_bitrate = video_bitrate or auto_br
        self.video_maxrate = video_maxrate or auto_max
        self.video_bufsize = video_bufsize or auto_buf
        if input_pixel_format not in {"rgb24", "yuv420p", "nv12"}:
            raise ValueError(f"Unsupported raw pixel format: {input_pixel_format}")
        self.input_pixel_format = input_pixel_format

        self.playlist_path = output_dir / "index.m3u8" if output_dir is not None else None
        self._playlist = HlsPlaylistReader(self.playlist_path) if self.playlist_path else None
        self._memory = _MemoryHls(on_segment) if on_segment is not None else None
        self._output_error: Exception | None = None
        self._proc: subprocess.Popen | None = None
        self._stderr_lines: list[str] = []
        self._stderr_thread: threading.Thread | None = None
        self._stdout_thread: threading.Thread | None = None

    def _build_command(self) -> list[str]:
        gop_frames = segment_frames(self.fps, self.config.segment_seconds)
        # A time threshold even slightly above one GOP makes FFmpeg combine two
        # GOPs in the first .ts. Keep the VOD index on the encoder's frame grid.
        period_us = math.floor(gop_frames * 1_000_000 / Fraction(self.fps_rational))

        cmd = [
            self.config.ffmpeg_bin,
            "-y",
            "-hide_banner",
            "-loglevel",
            "error" if self._memory else "warning",
            "-nostats",
            # Input 0: packed RGB or planar/semi-planar 4:2:0
            "-f",
            "rawvideo",
            "-pix_fmt",
            self.input_pixel_format,
            "-s",
            f"{self.width}x{self.height}",
            "-r",
            self.fps_rational,
            "-i",
            "pipe:0",
        ]

        use_source_audio = self.has_audio and self.source_audio_path is not None
        audio_filter: str | None = None
        if self.audio_resume_delta_ticks is not None:
            # Align the first resumed AAC priming packet (1024 samples @ 48kHz = 1920 TS ticks)
            # directly onto the previous kept segment's last audio end tick (0 ms overlap, 0 drift).
            aac_prime_sec = 1024.0 / 48000.0
            delta_sec = self.audio_resume_delta_ticks / 90000.0
            audio_target_media = max(0.0, self.start_seconds + delta_sec + aac_prime_sec)
            pcm_offset_samples = math.ceil((delta_sec + aac_prime_sec) * 48000.0)
            if (
                use_source_audio
                and self.audio_duration is not None
                and audio_target_media >= self.audio_duration - 0.05
            ):
                use_source_audio = False
            if use_source_audio:
                coarse_ss = max(0.0, audio_target_media - 0.5)
                if self.audio_duration is not None and self.audio_duration > 0.0:
                    coarse_ss = min(coarse_ss, max(0.0, self.audio_duration - 0.5))
                trim_start = max(0.0, audio_target_media - coarse_ss)
                if coarse_ss > 0.0:
                    cmd.extend(["-ss", f"{coarse_ss:.6f}"])
                cmd.extend(["-i", str(self.source_audio_path)])
                audio_filter = (
                    f"aresample=48000:async=1,apad,"
                    f"atrim=start={trim_start:.9f},"
                    f"asetpts=PTS-STARTPTS{pcm_offset_samples:+d}"
                )
            else:
                cmd.extend(
                    [
                        "-f",
                        "lavfi",
                        "-i",
                        "anullsrc=channel_layout=stereo:sample_rate=48000",
                    ]
                )
                audio_filter = f"asetpts=PTS-STARTPTS{pcm_offset_samples:+d}"
        elif use_source_audio:
            if self.start_seconds > 0:
                cmd.extend(["-ss", f"{self.start_seconds:.6f}"])
            cmd.extend(["-i", str(self.source_audio_path)])
        else:
            # Synthesize silent stereo AAC track so Quest 3 Media3 TsExtractor always sees A+V streams
            cmd.extend(
                [
                    "-f",
                    "lavfi",
                    "-i",
                    "anullsrc=channel_layout=stereo:sample_rate=48000",
                ]
            )

        cmd.extend(["-map", "0:v:0", "-map", "1:a:0"])

        codec = self.video_codec
        if codec == "hevc_nvenc":
            cmd.extend(
                [
                    "-c:v",
                    "hevc_nvenc",
                    "-preset",
                    self.config.nvenc_preset,
                    "-tune",
                    "hq",
                    "-rc",
                    "vbr",
                    "-cq",
                    str(self.config.nvenc_cq),
                    "-b:v",
                    self.video_bitrate,
                    "-maxrate",
                    self.video_maxrate,
                    "-bufsize",
                    self.video_bufsize,
                    "-profile:v",
                    "main",
                    "-pix_fmt",
                    "yuv420p",
                    "-g",
                    str(gop_frames),
                    "-keyint_min",
                    str(gop_frames),
                    "-no-scenecut",
                    "1",
                    "-forced-idr",
                    "1",
                    "-bsf:v",
                    "dump_extra",
                ]
            )
        elif codec == "h264_nvenc":
            cmd.extend(
                [
                    "-c:v",
                    "h264_nvenc",
                    "-preset",
                    self.config.nvenc_preset,
                    "-tune",
                    "hq",
                    "-rc",
                    "vbr",
                    "-cq",
                    str(self.config.nvenc_cq),
                    "-b:v",
                    self.video_bitrate,
                    "-maxrate",
                    self.video_maxrate,
                    "-bufsize",
                    self.video_bufsize,
                    "-profile:v",
                    "high",
                    "-pix_fmt",
                    "yuv420p",
                    "-g",
                    str(gop_frames),
                    "-keyint_min",
                    str(gop_frames),
                    "-no-scenecut",
                    "1",
                    "-forced-idr",
                    "1",
                    "-bsf:v",
                    "dump_extra",
                ]
            )
        elif codec == "av1_nvenc":
            cmd.extend(
                [
                    "-c:v",
                    "av1_nvenc",
                    "-preset",
                    self.config.nvenc_preset,
                    "-rc",
                    "vbr",
                    "-cq",
                    str(self.config.nvenc_cq),
                    "-b:v",
                    self.video_bitrate,
                    "-pix_fmt",
                    "yuv420p",
                    "-g",
                    str(gop_frames),
                    "-forced-idr",
                    "1",
                ]
            )
        else:
            # Software fallback (e.g. libx264/libx265 for CPU-only CI/unit tests)
            cmd.extend(
                [
                    "-c:v",
                    codec,
                    "-preset",
                    "ultrafast",
                    "-tune",
                    "zerolatency",
                    "-pix_fmt",
                    "yuv420p",
                    "-g",
                    str(gop_frames),
                    "-keyint_min",
                    str(gop_frames),
                ]
            )

        # Stream copy retains audio packets from before the seek point.
        if self.copy_audio and not self.start_seconds and self.audio_resume_delta_ticks is None:
            # Copy existing stereo AAC directly so MPEG-TS avoids re-encoding's -21.3ms AAC priming shift.
            cmd.extend(["-c:a", "copy"])
        else:
            if audio_filter is not None:
                cmd.extend(["-af", audio_filter])
            elif use_source_audio:
                # -shortest must always stop at raw video EOF, including when
                # preempted, or when the original audio ends partway through.
                cmd.extend(["-af", "aresample=48000:async=1,apad"])
            cmd.extend(
                [
                    "-c:a",
                    "aac",
                    "-b:a",
                    self.config.audio_bitrate,
                    "-ac",
                    "2",
                    "-ar",
                    "48000",
                ]
            )
        cmd.extend(
            [
                # All windows share one TS clock. A positive origin leaves room
                # for B-frame DTS and AAC priming even on the very first GOP.
                "-avoid_negative_ts",
                "disabled",
                "-output_ts_offset",
                f"{1 + self.start_seconds:.6f}",
                "-shortest",
                # With a piped video source FFmpeg's default ten-second sync
                # queue can withhold segments 10-19 until the window closes.
                "-shortest_buf_duration",
                "0.25",
                "-flush_packets",
                "1",
                "-f",
                "hls",
                "-hls_time",
                f"{period_us}us",
            ]
        )
        if self._memory:
            # Keep FFmpeg's GOP/audio muxing. The private playlist delimits the
            # byte stream. Clients still receive individual, complete .ts files.
            cmd.extend(["-hls_list_size", "1", "-hls_flags", "single_file+independent_segments",
                        "-hls_segment_type", "mpegts", "-hls_segment_filename", "pipe:1", "pipe:2"])
            return cmd
        assert self.output_dir is not None
        cmd.extend(
            [
                "-hls_list_size",
                "0",
                "-hls_playlist_type",
                "event",
                "-hls_flags",
                "independent_segments+temp_file",
                "-hls_segment_type",
                "mpegts",
                "-hls_segment_filename",
                str(self.output_dir / f"{self.segment_prefix}_%05d.ts"),
                str(self.playlist_path),
            ]
        )
        return cmd

    def start(self) -> None:
        if self.output_dir is not None:
            self.output_dir.mkdir(parents=True, exist_ok=True)
            self._playlist = HlsPlaylistReader(self.playlist_path)
        cmd = self._build_command()
        logger.info("Starting FFmpeg progressive HLS encoder: %s", " ".join(cmd))
        self._proc = subprocess.Popen(
            cmd,
            stdin=subprocess.PIPE,
            stdout=subprocess.PIPE if self._memory else subprocess.DEVNULL,
            stderr=subprocess.PIPE,
            bufsize=16 * 1024 * 1024,
        )

        def drain(pipe, binary: bool) -> None:
            try:
                with pipe:
                    if binary:
                        while chunk := pipe.read1(256 * 1024):
                            self._memory.write(chunk)
                        return
                    for raw in pipe:
                        line = raw.decode("utf-8", errors="replace").rstrip()
                        if self._memory and line.startswith("#"):
                            self._memory.line(line)
                        elif line:
                            self._stderr_lines.append(line)
                            if len(self._stderr_lines) > 100:
                                self._stderr_lines.pop(0)
            except Exception as exc:
                # A failed consumer must never leave FFmpeg blocked on a full pipe.
                self._output_error = exc
                if self._proc.poll() is None:
                    self._proc.terminate()

        assert self._proc.stderr is not None
        self._stderr_thread = threading.Thread(target=drain, args=(self._proc.stderr, False), daemon=True)
        self._stderr_thread.start()
        if self._memory:
            self._stdout_thread = threading.Thread(target=drain, args=(self._proc.stdout, True), daemon=True)
            self._stdout_thread.start()

    def _join_readers(self) -> None:
        for thread in (self._stderr_thread, self._stdout_thread):
            if thread is not None:
                thread.join()

    def write_frames_rgb24(self, rgb_bytes: bytes | memoryview) -> None:
        if self.input_pixel_format != "rgb24":
            raise ValueError("This encoder expects YUV input")
        self.write_frames(rgb_bytes)

    def write_frames(self, frame_bytes: bytes | memoryview) -> None:
        if self._proc is None or self._proc.stdin is None:
            raise RuntimeError("HLS encoder process is not started")
        try:
            self._proc.stdin.write(frame_bytes)
            self._proc.stdin.flush()
        except BrokenPipeError as exc:
            if self._output_error:
                raise self._output_error
            err_tail = "\n".join(self._stderr_lines[-15:])
            raise RuntimeError(f"FFmpeg HLS encoder pipe closed unexpectedly:\n{err_tail}") from exc

    def poll_progress(self) -> HlsPlaylistProgress:
        if self._output_error:
            raise self._output_error
        if self._memory:
            return self._memory.progress
        assert self._playlist is not None
        return self._playlist.read()

    def finish(self, timeout: float = 60.0) -> HlsPlaylistProgress:
        if self._proc is None:
            return self.poll_progress()
        try:
            if self._proc.stdin is not None and not self._proc.stdin.closed:
                self._proc.stdin.flush()
                self._proc.stdin.close()
        except OSError:
            pass

        rc = self._proc.wait(timeout=timeout)
        self._join_readers()
        if self._output_error:
            raise self._output_error
        if rc != 0:
            err_tail = "\n".join(self._stderr_lines[-20:])
            raise RuntimeError(f"FFmpeg HLS encoder exited with code {rc}:\n{err_tail}")
        return self._memory.finish() if self._memory else self.poll_progress()

    def abort(self) -> None:
        if self._proc is None:
            return
        if self._proc.poll() is None:
            self._proc.terminate()
            try:
                self._proc.wait(timeout=5.0)
            except subprocess.TimeoutExpired:
                self._proc.kill()
                self._proc.wait(timeout=3.0)
        try:
            if self._proc.stdin is not None and not self._proc.stdin.closed:
                self._proc.stdin.close()
        except OSError:
            pass
        self._join_readers()
