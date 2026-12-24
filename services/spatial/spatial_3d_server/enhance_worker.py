"""Resident low-latency PC realtime video enhancement streamer (in-memory short-GOP fMP4 HLS).

Design goals:
- Completely independent of the 3D conversion HLS pipeline (zero disk writes, 0.5s short GOP).
- Parses fragmented MP4 boxes directly from FFmpeg stdout (`ftyp+moov` -> init.mp4, each
  `moof+mdat` pair -> atomic `.m4s` segment in a bounded RAM ring).
- Supports fast generation-bumped seek (`cancel + flush + restart at new start_sec`).
- Honors headset-requested `target_height` and `target_fps` (Decoupling Hook #3).
- Built-in CUDA GPU optical flow + bidirectional warp VFI when CUDA is available and NVOFA/RIFE
  weights are not installed; clean FFmpeg filter pipeline for SR-only or software test mode.
"""
from __future__ import annotations

import logging
import math
import struct
import subprocess
import threading
import time
import uuid
from collections import OrderedDict
from dataclasses import dataclass, field
from pathlib import Path
from typing import Any

from .enhance_profile import EnhanceCapabilities, EnhancePlan, detect_enhance_capabilities, resolve_enhance_plan

logger = logging.getLogger(__name__)

DEFAULT_SEGMENT_SECONDS = 0.5
MAX_SEGMENTS_IN_RING = 36  # ~18s RAM buffer at 0.5s/segment
SESSION_IDLE_TTL_SECONDS = 90.0
FIRST_SEGMENT_WAIT_SECONDS = 8.0


def parse_fmp4_boxes_from_stream(stream, on_init, on_fragment, stop_event: threading.Event) -> None:
    """Incrementally parse top-level ISO BMFF boxes from a binary pipe into init + moof/mdat fragments."""
    init_buf = bytearray()
    init_sent = False
    pending_moof = bytearray()

    def _read_exact(n: int) -> bytes:
        chunks = bytearray()
        while len(chunks) < n:
            if stop_event.is_set():
                return b""
            chunk = stream.read(n - len(chunks))
            if not chunk:
                return b""
            chunks.extend(chunk)
        return bytes(chunks)

    while not stop_event.is_set():
        header = _read_exact(8)
        if len(header) < 8:
            break
        size, box_type = struct.unpack(">I4s", header)
        if size == 1:
            ext = _read_exact(8)
            if len(ext) < 8:
                break
            size = struct.unpack(">Q", ext)[0]
            payload_len = size - 16
            raw_prefix = header + ext
        elif size == 0:
            break
        elif size < 8:
            break
        else:
            payload_len = size - 8
            raw_prefix = header

        if payload_len > 64 * 1024 * 1024:
            logger.warning("fMP4 box too large (%d bytes, %r); aborting parser", payload_len, box_type)
            break
        payload = _read_exact(payload_len) if payload_len > 0 else b""
        if len(payload) < payload_len:
            break
        box = raw_prefix + payload

        if box_type in (b"ftyp", b"moov"):
            init_buf.extend(box)
            if box_type == b"moov" and not init_sent:
                on_init(bytes(init_buf))
                init_sent = True
        elif box_type in (b"styp", b"sidx", b"prft", b"moof"):
            pending_moof.extend(box)
        elif box_type == b"mdat":
            if pending_moof:
                pending_moof.extend(box)
                on_fragment(bytes(pending_moof))
                pending_moof.clear()
        elif box_type == b"mfra":
            break


def probe_source_video(ffprobe_bin: str, source_path: Path) -> tuple[int, int, float, float, bool]:
    """Return (width, height, fps, duration_seconds, has_audio) for a local media file."""
    cmd = [
        ffprobe_bin,
        "-v", "error",
        "-show_entries", "stream=codec_type,width,height,avg_frame_rate,r_frame_rate:format=duration",
        "-of", "json",
        str(source_path),
    ]
    out = subprocess.check_output(cmd, stderr=subprocess.DEVNULL, text=True, timeout=8.0)
    import json
    data = json.loads(out or "{}")
    width, height, fps = 0, 0, 30.0
    has_audio = False
    for st in data.get("streams") or []:
        ctype = st.get("codec_type")
        if ctype == "video" and width == 0:
            width = int(st.get("width") or 0)
            height = int(st.get("height") or 0)
            for key in ("avg_frame_rate", "r_frame_rate"):
                raw = str(st.get(key) or "")
                if "/" in raw:
                    num, den = raw.split("/", 1)
                    try:
                        n, d = float(num), float(den)
                        if d > 0 and 5.0 <= n / d <= 240.0:
                            fps = n / d
                            break
                    except ValueError:
                        pass
        elif ctype == "audio":
            has_audio = True
    try:
        duration = float((data.get("format") or {}).get("duration") or 0.0)
    except (TypeError, ValueError):
        duration = 0.0
    if width <= 0 or height <= 0:
        raise ValueError(f"无法读取视频分辨率: {source_path.name}")
    return width, height, fps, max(0.0, duration), has_audio


def _build_ffmpeg_filter(plan: EnhancePlan) -> str:
    filters: list[str] = []
    if plan.sr_mode != "off" and (plan.target_width != plan.source_width or plan.target_height != plan.source_height):
        filters.append(f"scale={plan.target_width}:{plan.target_height}:flags=lanczos+accurate_rnd")
        if plan.sr_mode == "anime":
            if "cas" in plan.sr_backend:
                filters.append("cas=strength=0.45")
            else:
                filters.append("unsharp=3:3:0.55:3:3:0.0")
        else:
            if "cas" in plan.sr_backend:
                filters.append("cas=strength=0.35")
            else:
                filters.append("unsharp=3:3:0.35:3:3:0.0")
    elif plan.target_width != plan.source_width or plan.target_height != plan.source_height:
        filters.append(f"scale={plan.target_width}:{plan.target_height}:flags=lanczos")

    if plan.vfi_mode != "off" and plan.target_fps > plan.source_fps * 1.05:
        if plan.vfi_backend == "nvofa_vulkan":
            filters.append(f"hwupload,fruc_vulkan=fps={plan.target_fps:.3f},hwdownload")
        elif plan.vfi_backend == "ffmpeg_blend_test":
            filters.append(f"fps={plan.target_fps:.3f}")
        else:
            # Fallback when running FFmpeg-direct path (CUDA optical flow runs via dedicated PyTorch loop when active)
            filters.append(f"fps={plan.target_fps:.3f}")

    filters.append("format=yuv420p")
    return ",".join(filters)


def _encoder_args(plan: EnhancePlan, gop: int) -> list[str]:
    pixels = plan.target_width * plan.target_height
    fps_scale = max(1.0, plan.target_fps / 30.0)
    mbps = max(8, min(65, int(round((pixels / (1920 * 1080)) * 12.0 * (fps_scale ** 0.65)))))
    max_mbps = int(round(mbps * 1.5))
    buf_mbps = mbps * 2

    if plan.video_codec == "hevc_nvenc":
        return [
            "-c:v", "hevc_nvenc", "-preset", "p2", "-tune", "ull",
            "-rc", "vbr", "-cq", "20", "-b:v", f"{mbps}M",
            "-maxrate", f"{max_mbps}M", "-bufsize", f"{buf_mbps}M",
            "-g", str(gop), "-keyint_min", str(gop), "-sc_threshold", "0",
            "-bf", "0", "-forced-idr", "1", "-pix_fmt", "yuv420p",
        ]
    if plan.video_codec == "h264_nvenc":
        return [
            "-c:v", "h264_nvenc", "-preset", "p2", "-tune", "ull",
            "-rc", "vbr", "-cq", "19", "-b:v", f"{mbps}M",
            "-maxrate", f"{max_mbps}M", "-bufsize", f"{buf_mbps}M",
            "-g", str(gop), "-keyint_min", str(gop), "-sc_threshold", "0",
            "-bf", "0", "-forced-idr", "1", "-pix_fmt", "yuv420p",
        ]
    return [
        "-c:v", "libx264", "-preset", "ultrafast", "-tune", "zerolatency",
        "-crf", "22", "-g", str(gop), "-keyint_min", str(gop), "-sc_threshold", "0",
        "-bf", "0", "-pix_fmt", "yuv420p",
    ]


def extract_moov_track_timescales(init_mp4: bytes) -> dict[int, int]:
    """Read {track_id: mdhd_timescale} from an fMP4 init segment (`ftyp` + `moov`)."""
    scales: dict[int, int] = {}

    def _iter_boxes(buf: bytes, start: int, end: int):
        pos = start
        while pos + 8 <= end:
            size, btype = struct.unpack_from(">I4s", buf, pos)
            hdr = 8
            if size == 1 and pos + 16 <= end:
                size = struct.unpack_from(">Q", buf, pos + 8)[0]
                hdr = 16
            elif size == 0:
                size = end - pos
            if size < hdr or pos + size > end:
                break
            yield btype, pos + hdr, pos + size
            pos += size

    for btype, s, e in _iter_boxes(init_mp4, 0, len(init_mp4)):
        if btype != b"moov":
            continue
        for ctype, cs, ce in _iter_boxes(init_mp4, s, e):
            if ctype != b"trak":
                continue
            track_id = 0
            timescale = 0
            for ttype, ts, te in _iter_boxes(init_mp4, cs, ce):
                if ttype == b"tkhd" and ts + 24 <= te:
                    ver = init_mp4[ts]
                    track_id = struct.unpack_from(">I", init_mp4, ts + (20 if ver == 1 else 12))[0]
                elif ttype == b"mdia":
                    for mtype, ms, me in _iter_boxes(init_mp4, ts, te):
                        if mtype == b"mdhd" and ms + 24 <= me:
                            ver = init_mp4[ms]
                            timescale = struct.unpack_from(">I", init_mp4, ms + (20 if ver == 1 else 12))[0]
            if track_id > 0 and timescale > 0:
                scales[track_id] = timescale
    return scales


def shift_moof_tfdt(fragment: bytes, offset_seconds: float, track_timescales: dict[int, int]) -> bytes:
    """Shift `tfdt.baseMediaDecodeTime` inside every `traf` of a `moof+mdat` fragment by offset_seconds."""
    if offset_seconds <= 0.0005 or not track_timescales:
        return fragment
    out = bytearray(fragment)

    def _iter_boxes(buf: bytearray, start: int, end: int):
        pos = start
        while pos + 8 <= end:
            size, btype = struct.unpack_from(">I4s", buf, pos)
            hdr = 8
            if size == 1 and pos + 16 <= end:
                size = struct.unpack_from(">Q", buf, pos + 8)[0]
                hdr = 16
            elif size == 0:
                size = end - pos
            if size < hdr or pos + size > end:
                break
            yield btype, pos + hdr, pos + size
            pos += size

    for btype, s, e in _iter_boxes(out, 0, len(out)):
        if btype != b"moof":
            continue
        for ctype, cs, ce in _iter_boxes(out, s, e):
            if ctype != b"traf":
                continue
            track_id = 0
            tfdt_pos = -1
            tfdt_ver = 0
            for ttype, ts, te in _iter_boxes(out, cs, ce):
                if ttype == b"tfhd" and ts + 8 <= te:
                    track_id = struct.unpack_from(">I", out, ts + 4)[0]
                elif ttype == b"tfdt" and ts + 8 <= te:
                    tfdt_ver = out[ts]
                    tfdt_pos = ts + 4
            ts_scale = track_timescales.get(track_id, 0)
            if tfdt_pos < 0 or ts_scale <= 0:
                continue
            delta = int(round(offset_seconds * ts_scale))
            if tfdt_ver == 1 and tfdt_pos + 8 <= ce:
                cur = struct.unpack_from(">Q", out, tfdt_pos)[0]
                struct.pack_into(">Q", out, tfdt_pos, cur + delta)
            elif tfdt_ver == 0 and tfdt_pos + 4 <= ce:
                cur = struct.unpack_from(">I", out, tfdt_pos)[0]
                struct.pack_into(">I", out, tfdt_pos, min(0xFFFFFFFF, cur + delta))
    return bytes(out)


@dataclass
class _GenerationStream:
    generation: int
    start_index: int
    start_sec: float
    plan: EnhancePlan
    cond: threading.Condition = field(default_factory=threading.Condition)
    stop_event: threading.Event = field(default_factory=threading.Event)
    init_segment: bytes = b""
    track_timescales: dict[int, int] = field(default_factory=dict)
    segments: OrderedDict[int, bytes] = field(default_factory=OrderedDict)
    first_index: int = 0
    next_index: int = 0
    finished: bool = False
    error: str = ""
    proc: subprocess.Popen | None = None
    aux_proc: subprocess.Popen | None = None
    thread: threading.Thread | None = None


class EnhanceSession:
    """One active low-latency PC enhancement session with full-timeline 0.5s VOD HLS + on-demand auto-seek."""

    def __init__(
        self,
        session_id: str,
        source_path: Path,
        duration_seconds: float,
        has_audio: bool,
        plan: EnhancePlan,
        ffmpeg_bin: str,
        *,
        start_sec: float = 0.0,
    ) -> None:
        self.id = session_id
        self.source_path = source_path
        self.duration_seconds = max(0.0, float(duration_seconds))
        self.has_audio = has_audio
        self.plan = plan
        self.ffmpeg_bin = ffmpeg_bin
        self.total_segments = (
            max(1, int(math.ceil(self.duration_seconds / plan.segment_seconds)))
            if self.duration_seconds > 0.0 else 0
        )
        self.last_touch = time.monotonic()
        self._lock = threading.Lock()
        self._gen_counter = 0
        self._active: _GenerationStream | None = None
        self.closed = False
        self.start_generation(start_sec)

    @property
    def generation(self) -> int:
        with self._lock:
            return self._active.generation if self._active else self._gen_counter

    def touch(self) -> None:
        self.last_touch = time.monotonic()

    def start_generation(self, start_sec: float) -> int:
        seg_s = self.plan.segment_seconds
        pos = max(0.0, float(start_sec))
        if self.duration_seconds > 0.0:
            pos = min(pos, max(0.0, self.duration_seconds - 0.1))
        start_idx = max(0, int(math.floor(pos / seg_s)))
        if self.total_segments > 0:
            start_idx = min(start_idx, self.total_segments - 1)
        aligned_sec = round(start_idx * seg_s, 6)
        with self._lock:
            if self.closed:
                raise RuntimeError("Enhance session already closed")
            old = self._active
            self._gen_counter += 1
            gen = _GenerationStream(
                generation=self._gen_counter,
                start_index=start_idx,
                start_sec=aligned_sec,
                plan=self.plan,
                first_index=start_idx,
                next_index=start_idx,
            )
            self._active = gen
        if old is not None:
            self._stop_generation(old)

        t = threading.Thread(
            target=self._run_generation,
            args=(gen,),
            name=f"enhance-{self.id}-g{gen.generation}",
            daemon=True,
        )
        gen.thread = t
        t.start()
        self.touch()
        return gen.generation

    def _stop_generation(self, gen: _GenerationStream) -> None:
        gen.stop_event.set()
        for p in (gen.aux_proc, gen.proc):
            if p is not None and p.poll() is None:
                try:
                    p.terminate()
                except OSError:
                    pass
                try:
                    p.wait(timeout=1.5)
                except subprocess.TimeoutExpired:
                    try:
                        p.kill()
                    except OSError:
                        pass
        with gen.cond:
            gen.finished = True
            gen.cond.notify_all()

    def close(self) -> None:
        with self._lock:
            self.closed = True
            active = self._active
            self._active = None
        if active is not None:
            self._stop_generation(active)

    def _get_gen(self, generation: int) -> _GenerationStream | None:
        self.touch()
        with self._lock:
            if self._active is not None and self._active.generation == generation:
                return self._active
            return None

    def wait_ready(self, generation: int, timeout: float = FIRST_SEGMENT_WAIT_SECONDS) -> bool:
        gen = self._get_gen(generation)
        if gen is None:
            return False
        deadline = time.monotonic() + max(0.1, timeout)
        with gen.cond:
            while not gen.stop_event.is_set():
                if gen.init_segment and gen.next_index > gen.start_index:
                    return True
                if gen.finished:
                    return bool(gen.init_segment and gen.next_index > gen.start_index)
                rem = deadline - time.monotonic()
                if rem <= 0:
                    return False
                gen.cond.wait(timeout=rem)
        return False

    def get_playlist(self, generation: int) -> str | None:
        gen = self._get_gen(generation)
        if gen is None:
            return None
        self.wait_ready(generation, timeout=FIRST_SEGMENT_WAIT_SECONDS)
        with gen.cond:
            if not gen.init_segment:
                return None
            seg_dur = gen.plan.segment_seconds
            target_dur = max(1, math.ceil(seg_dur))
            if self.total_segments > 0:
                # Full-film VOD timeline on exact 0.5s grid: preserves native duration, scrub bar,
                # and 45ms frame-aligned hot-switching in Quest VideoOutput.switchIfAligned().
                lines = [
                    "#EXTM3U",
                    "#EXT-X-VERSION:7",
                    "#EXT-X-PLAYLIST-TYPE:VOD",
                    f"#EXT-X-TARGETDURATION:{target_dur}",
                    "#EXT-X-MEDIA-SEQUENCE:0",
                    "#EXT-X-INDEPENDENT-SEGMENTS",
                    '#EXT-X-MAP:URI="init.mp4"',
                ]
                for idx in range(self.total_segments):
                    dur = (
                        max(0.05, self.duration_seconds - idx * seg_dur)
                        if idx == self.total_segments - 1 else seg_dur
                    )
                    lines.append(f"#EXTINF:{dur:.3f},")
                    lines.append(f"seg/{idx}.m4s")
                lines.append("#EXT-X-ENDLIST")
                return "\n".join(lines) + "\n"
            if gen.next_index <= gen.start_index:
                return None
            lines = [
                "#EXTM3U",
                "#EXT-X-VERSION:7",
                f"#EXT-X-TARGETDURATION:{target_dur}",
                f"#EXT-X-MEDIA-SEQUENCE:{gen.first_index}",
                "#EXT-X-INDEPENDENT-SEGMENTS",
                '#EXT-X-MAP:URI="init.mp4"',
            ]
            for idx in gen.segments.keys():
                lines.append(f"#EXTINF:{seg_dur:.3f},")
                lines.append(f"seg/{idx}.m4s")
            if gen.finished and not gen.stop_event.is_set() and not gen.error:
                lines.append("#EXT-X-ENDLIST")
            return "\n".join(lines) + "\n"

    def get_init(self, generation: int) -> bytes | None:
        gen = self._get_gen(generation)
        if gen is None:
            return None
        self.wait_ready(generation, timeout=FIRST_SEGMENT_WAIT_SECONDS)
        with gen.cond:
            return gen.init_segment or None

    def get_segment(self, generation: int, index: int, timeout: float = 5.0) -> bytes | None:
        self.touch()
        if index < 0 or (self.total_segments > 0 and index >= self.total_segments):
            return None
        with self._lock:
            gen = self._active
        if gen is None:
            return None
        # Auto-seek seamlessly when ExoPlayer jumps to a segment outside the active in-memory window.
        with gen.cond:
            in_ring = index in gen.segments
            covered_ahead = (not gen.finished) and (gen.first_index <= index <= gen.next_index + 6)
        if not in_ring and not covered_ahead:
            new_gen = self.start_generation(index * self.plan.segment_seconds)
            gen = self._get_gen(new_gen)
            if gen is None:
                return None

        deadline = time.monotonic() + max(0.1, timeout)
        with gen.cond:
            while not gen.stop_event.is_set():
                data = gen.segments.get(index)
                if data is not None:
                    return data
                if gen.finished or index < gen.first_index:
                    return None
                rem = deadline - time.monotonic()
                if rem <= 0:
                    return None
                gen.cond.wait(timeout=rem)
        return None

    def _run_generation(self, gen: _GenerationStream) -> None:
        plan = gen.plan
        gop = max(6, int(round(plan.target_fps * plan.segment_seconds)))
        frag_us = int(round(plan.segment_seconds * 1_000_000))
        use_cuda_vfi = (
            plan.vfi_mode == "ai"
            and plan.vfi_backend == "cuda_flow_vfi"
            and plan.target_fps > plan.source_fps * 1.05
        )
        if use_cuda_vfi:
            try:
                self._run_cuda_vfi_generation(gen, gop, frag_us)
                return
            except Exception as exc:
                logger.warning("CUDA VFI loop unavailable (%s); falling back to FFmpeg direct stream", exc)
        self._run_ffmpeg_direct_generation(gen, gop, frag_us)

    def _attach_fmp4_reader(self, gen: _GenerationStream, stdout) -> None:
        def _on_init(data: bytes) -> None:
            scales = extract_moov_track_timescales(data)
            with gen.cond:
                gen.init_segment = data
                gen.track_timescales = scales
                gen.cond.notify_all()

        def _on_fragment(data: bytes) -> None:
            with gen.cond:
                scales = gen.track_timescales
            patched = shift_moof_tfdt(data, gen.start_sec, scales) if gen.start_sec > 0.0 else data
            with gen.cond:
                idx = gen.next_index
                gen.next_index += 1
                gen.segments[idx] = patched
                while len(gen.segments) > MAX_SEGMENTS_IN_RING:
                    gen.segments.popitem(last=False)
                if gen.segments:
                    gen.first_index = next(iter(gen.segments))
                gen.cond.notify_all()

        parse_fmp4_boxes_from_stream(stdout, _on_init, _on_fragment, gen.stop_event)

    def _run_ffmpeg_direct_generation(self, gen: _GenerationStream, gop: int, frag_us: int) -> None:
        plan = gen.plan
        vf = _build_ffmpeg_filter(plan)
        cmd: list[str] = [self.ffmpeg_bin, "-nostdin", "-hide_banner", "-loglevel", "error"]
        if gen.start_sec > 0.0:
            cmd.extend(["-ss", f"{gen.start_sec:.3f}"])
        cmd.extend(["-i", str(self.source_path), "-map", "0:v:0"])
        if self.has_audio:
            cmd.extend(["-map", "0:a:0?"])
        else:
            cmd.append("-an")
        cmd.extend(["-sn", "-vf", vf])
        cmd.extend(_encoder_args(plan, gop))
        if self.has_audio:
            cmd.extend(["-c:a", "aac", "-b:a", "192k", "-ac", "2"])
        if gen.start_sec > 0.0:
            # Preserve exact source timeline PTS so Quest VideoOutput.switchIfAligned (45ms tolerance)
            # and progress bar stay seamlessly aligned across mid-stream hot-switches and seeks.
            cmd.extend(["-output_ts_offset", f"{gen.start_sec:.3f}"])
        cmd.extend([
            "-movflags", "frag_keyframe+empty_moov+default_base_moof",
            "-frag_duration", str(frag_us),
            "-f", "mp4",
            "pipe:1",
        ])

        try:
            proc = subprocess.Popen(cmd, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
            gen.proc = proc
            assert proc.stdout is not None
            self._attach_fmp4_reader(gen, proc.stdout)
            proc.wait(timeout=3.0)
            if proc.returncode not in (0, None) and not gen.stop_event.is_set():
                err = (proc.stderr.read().decode("utf-8", errors="replace") if proc.stderr else "").strip()
                with gen.cond:
                    gen.error = err or f"ffmpeg exit {proc.returncode}"
        except Exception as exc:
            if not gen.stop_event.is_set():
                with gen.cond:
                    gen.error = str(exc)
                logger.warning("Enhance direct stream error (%s): %s", self.id, exc)
        finally:
            with gen.cond:
                gen.finished = True
                gen.cond.notify_all()

    def _run_cuda_vfi_generation(self, gen: _GenerationStream, gop: int, frag_us: int) -> None:
        """PyTorch CUDA bidirectional gradient optical flow + warp VFI + SR into live NVENC fMP4 pipe."""
        import torch
        import torch.nn.functional as F

        if not torch.cuda.is_available():
            raise RuntimeError("CUDA unavailable")

        plan = gen.plan
        tw, th = plan.target_width, plan.target_height
        ratio = max(2, min(4, int(round(plan.target_fps / max(1.0, plan.source_fps)))))
        eff_fps = plan.source_fps * ratio

        # Decoder process outputs scaled RGB24 frames at target resolution (fast NVDEC/Lanczos)
        dec_cmd = [self.ffmpeg_bin, "-nostdin", "-hide_banner", "-loglevel", "error"]
        if gen.start_sec > 0.0:
            dec_cmd.extend(["-ss", f"{gen.start_sec:.3f}"])
        dec_cmd.extend([
            "-i", str(self.source_path),
            "-map", "0:v:0", "-an", "-sn",
            "-vf", f"scale={tw}:{th}:flags=lanczos",
            "-f", "rawvideo", "-pix_fmt", "rgb24", "pipe:1",
        ])

        # Encoder process takes interpolated RGB24 on stdin and muxes original audio from source
        enc_cmd = [
            self.ffmpeg_bin, "-nostdin", "-hide_banner", "-loglevel", "error",
            "-f", "rawvideo", "-pix_fmt", "rgb24", "-s", f"{tw}x{th}",
            "-r", f"{eff_fps:.3f}", "-i", "pipe:0",
        ]
        if self.has_audio:
            if gen.start_sec > 0.0:
                enc_cmd.extend(["-ss", f"{gen.start_sec:.3f}"])
            enc_cmd.extend(["-i", str(self.source_path), "-map", "0:v:0", "-map", "1:a:0?"])
        else:
            enc_cmd.extend(["-map", "0:v:0", "-an"])
        enc_cmd.extend(_encoder_args(plan, gop))
        if self.has_audio:
            enc_cmd.extend(["-c:a", "aac", "-b:a", "192k", "-ac", "2", "-shortest"])
        if gen.start_sec > 0.0:
            enc_cmd.extend(["-output_ts_offset", f"{gen.start_sec:.3f}"])
        enc_cmd.extend([
            "-movflags", "frag_keyframe+empty_moov+default_base_moof",
            "-frag_duration", str(frag_us),
            "-f", "mp4", "pipe:1",
        ])

        dec = subprocess.Popen(dec_cmd, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
        enc = subprocess.Popen(enc_cmd, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE)
        gen.aux_proc = dec
        gen.proc = enc
        reader_thread = threading.Thread(target=self._attach_fmp4_reader, args=(gen, enc.stdout), daemon=True)
        reader_thread.start()

        frame_bytes = tw * th * 3
        device = torch.device("cuda")
        # Build normalized base grid once for CUDA grid_sample warping
        ys = torch.linspace(-1.0, 1.0, th, device=device, dtype=torch.float16)
        xs = torch.linspace(-1.0, 1.0, tw, device=device, dtype=torch.float16)
        gy, gx = torch.meshgrid(ys, xs, indexing="ij")
        base_grid = torch.stack((gx, gy), dim=-1).unsqueeze(0)  # [1, H, W, 2]

        def _read_frame() -> bytes:
            assert dec.stdout is not None
            buf = bytearray()
            while len(buf) < frame_bytes and not gen.stop_event.is_set():
                chunk = dec.stdout.read(frame_bytes - len(buf))
                if not chunk:
                    return b""
                buf.extend(chunk)
            return bytes(buf) if len(buf) == frame_bytes else b""

        def _estimate_coarse_flow(a: torch.Tensor, b: torch.Tensor) -> torch.Tensor:
            # Fast multi-scale Lucas-Kanade / Horn-Schunck flow on 1/4-res luma in FP16 CUDA
            la = (0.299 * a[:, 0:1] + 0.587 * a[:, 1:2] + 0.114 * a[:, 2:3])
            lb = (0.299 * b[:, 0:1] + 0.587 * b[:, 1:2] + 0.114 * b[:, 2:3])
            fh, fw = max(32, th // 4), max(32, tw // 4)
            ia = F.interpolate(la, size=(fh, fw), mode="area")
            ib = F.interpolate(lb, size=(fh, fw), mode="area")
            ix = 0.5 * (F.pad(ia, (0, 1, 0, 0), mode="replicate")[:, :, :, 1:] - F.pad(ia, (1, 0, 0, 0), mode="replicate")[:, :, :, :-1])
            iy = 0.5 * (F.pad(ia, (0, 0, 0, 1), mode="replicate")[:, :, 1:, :] - F.pad(ia, (0, 0, 1, 0), mode="replicate")[:, :, :-1, :])
            it = ib - ia
            k = 7
            ixx = F.avg_pool2d(ix * ix, k, stride=1, padding=k // 2) + 1e-3
            iyy = F.avg_pool2d(iy * iy, k, stride=1, padding=k // 2) + 1e-3
            ixy = F.avg_pool2d(ix * iy, k, stride=1, padding=k // 2)
            ixt = F.avg_pool2d(ix * it, k, stride=1, padding=k // 2)
            iyt = F.avg_pool2d(iy * it, k, stride=1, padding=k // 2)
            det = (ixx * iyy - ixy * ixy).clamp(min=1e-4)
            u = (-(iyy * ixt - ixy * iyt) / det).clamp(-12.0, 12.0) * (2.0 / fw)
            v = (-(ixx * iyt - ixy * ixt) / det).clamp(-12.0, 12.0) * (2.0 / fh)
            flow_low = torch.cat((u, v), dim=1)
            return F.interpolate(flow_low, size=(th, tw), mode="bilinear", align_corners=True).permute(0, 2, 3, 1)

        def _sharpen_if_sr(img: torch.Tensor) -> torch.Tensor:
            if plan.sr_mode == "off":
                return img
            blur = F.avg_pool2d(img, 3, stride=1, padding=1)
            strength = 0.42 if plan.sr_mode == "anime" else 0.28
            return (img + (img - blur) * strength).clamp(0.0, 1.0)

        def _write_tensor(img: torch.Tensor) -> None:
            assert enc.stdin is not None
            u8 = (img.squeeze(0).permute(1, 2, 0).clamp(0.0, 1.0) * 255.0).to(torch.uint8).cpu().numpy()
            enc.stdin.write(u8.tobytes())

        try:
            with torch.inference_mode():
                raw_prev = _read_frame()
                if not raw_prev:
                    return
                prev_t = _sharpen_if_sr(
                    torch.frombuffer(bytearray(raw_prev), dtype=torch.uint8)
                    .view(1, th, tw, 3).permute(0, 3, 1, 2).to(device, dtype=torch.float16).div_(255.0)
                )
                _write_tensor(prev_t)
                while not gen.stop_event.is_set():
                    raw_curr = _read_frame()
                    if not raw_curr:
                        break
                    curr_t = _sharpen_if_sr(
                        torch.frombuffer(bytearray(raw_curr), dtype=torch.uint8)
                        .view(1, th, tw, 3).permute(0, 3, 1, 2).to(device, dtype=torch.float16).div_(255.0)
                    )
                    mad = (curr_t - prev_t).abs().mean().item()
                    scene_cut = mad > 0.14 or mad < 0.0015
                    flow_fwd = None if scene_cut else _estimate_coarse_flow(prev_t, curr_t)
                    for step in range(1, ratio):
                        t = step / float(ratio)
                        if scene_cut or flow_fwd is None:
                            mid = prev_t if t < 0.5 else curr_t
                        else:
                            g0 = (base_grid - t * flow_fwd).clamp(-1.0, 1.0)
                            g1 = (base_grid + (1.0 - t) * flow_fwd).clamp(-1.0, 1.0)
                            w0 = F.grid_sample(prev_t, g0, mode="bilinear", padding_mode="border", align_corners=True)
                            w1 = F.grid_sample(curr_t, g1, mode="bilinear", padding_mode="border", align_corners=True)
                            mid = w0 * (1.0 - t) + w1 * t
                        _write_tensor(mid)
                    _write_tensor(curr_t)
                    prev_t = curr_t
        except BrokenPipeError:
            pass
        finally:
            try:
                if enc.stdin:
                    enc.stdin.close()
            except OSError:
                pass
            if dec.poll() is None:
                dec.terminate()
            reader_thread.join(timeout=3.0)
            with gen.cond:
                gen.finished = True
                gen.cond.notify_all()


class EnhanceSessionManager:
    """Manages active PC realtime enhancement sessions (one active stream at a time, auto-TTL eviction)."""

    def __init__(
        self,
        ffmpeg_bin: str,
        ffprobe_bin: str,
        models_dir: Path | None = None,
        *,
        allow_software_for_tests: bool = False,
        gpu_caps: Any | None = None,
    ) -> None:
        self.ffmpeg_bin = ffmpeg_bin
        self.ffprobe_bin = ffprobe_bin
        self.models_dir = models_dir
        self.allow_software_for_tests = allow_software_for_tests
        self._gpu_caps = gpu_caps
        self._lock = threading.Lock()
        self._sessions: dict[str, EnhanceSession] = {}

    def capabilities(self) -> EnhanceCapabilities:
        return detect_enhance_capabilities(
            self.ffmpeg_bin,
            self.models_dir,
            gpu_caps=self._gpu_caps,
            allow_software_for_tests=self.allow_software_for_tests,
        )

    def _evict_expired_locked(self) -> None:
        now = time.monotonic()
        dead = [sid for sid, s in self._sessions.items() if (now - s.last_touch) > SESSION_IDLE_TTL_SECONDS]
        for sid in dead:
            sess = self._sessions.pop(sid, None)
            if sess is not None:
                sess.close()

    def create_session(
        self,
        source_path: Path,
        *,
        sr_mode: str = "auto",
        vfi_mode: str = "off",
        target_height: int | None = None,
        target_fps: float | None = None,
        start_sec: float = 0.0,
        segment_seconds: float = DEFAULT_SEGMENT_SECONDS,
    ) -> EnhanceSession:
        caps = self.capabilities()
        sw, sh, sfps, duration, has_audio = probe_source_video(self.ffprobe_bin, source_path)
        plan = resolve_enhance_plan(
            caps,
            src_width=sw,
            src_height=sh,
            src_fps=sfps,
            sr_mode=sr_mode,
            vfi_mode=vfi_mode,
            req_target_height=target_height,
            req_target_fps=target_fps,
            segment_seconds=segment_seconds,
        )
        sid = uuid.uuid4().hex[:12]
        with self._lock:
            self._evict_expired_locked()
            # Keep at most 1 active realtime enhance stream so GPU/NVENC stays crisp and leak-free.
            for old in list(self._sessions.values()):
                old.close()
            self._sessions.clear()
            sess = EnhanceSession(
                sid, source_path, duration, has_audio, plan, self.ffmpeg_bin, start_sec=start_sec
            )
            self._sessions[sid] = sess
            return sess

    def get(self, session_id: str) -> EnhanceSession | None:
        with self._lock:
            self._evict_expired_locked()
            sess = self._sessions.get(session_id)
            if sess is not None:
                sess.touch()
            return sess

    def seek(self, session_id: str, position_sec: float) -> tuple[EnhanceSession, int] | None:
        sess = self.get(session_id)
        if sess is None:
            return None
        gen = sess.start_generation(position_sec)
        return sess, gen

    def delete(self, session_id: str) -> bool:
        with self._lock:
            sess = self._sessions.pop(session_id, None)
        if sess is None:
            return False
        sess.close()
        return True

    def shutdown(self) -> None:
        with self._lock:
            items = list(self._sessions.values())
            self._sessions.clear()
        for sess in items:
            sess.close()
