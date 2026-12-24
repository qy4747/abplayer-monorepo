from __future__ import annotations

import io
import os
import subprocess
import time
from pathlib import Path

import numpy as np
import pytest
from PIL import Image

from local_client import local_client
from spatial_3d_server.app import create_app
from spatial_3d_server.config import ServerConfig
from spatial_3d_server.pipeline.engine import Spatial3DEngine
from spatial_3d_server.pipeline.hls_writer import ProgressiveHlsEncoder, _MemoryHls
from spatial_3d_server.realtime import SEEK_IDLE_SECONDS, SeekWindow, SegmentCache, Timeline
from spatial_3d_server.sources import LocalFileAdapter


def config(root: Path) -> ServerConfig:
    return ServerConfig(cache_dir=root / "cache", samples_dir=root / "samples", prebuffer_seconds=1,
                        prewarm_slice_seconds=3, segment_seconds=1, video_codec="libx264",
                        allow_software_for_tests=True)


def numbered(cfg, path, frames=240, rate="60", audio=3.9):
    # 12 binary stripes identify each frame independently of lossy compression.
    bits = np.arange(frames)[:, None] >> np.arange(12) & 1
    pixels = np.repeat(np.repeat(bits[:, None, :], 16, 2), 64, 1)
    subprocess.run([cfg.ffmpeg_bin, "-v", "error", "-f", "rawvideo", "-pix_fmt", "gray",
                    "-s", "192x64", "-r", rate, "-i", "pipe:0", "-f", "lavfi", "-i",
                    f"sine=sample_rate=48000:duration={audio}", "-c:a", "aac", "-c:v", "libx264",
                    "-g", "180", "-bf", "3", "-pix_fmt", "yuv420p", str(path)],
                   input=(pixels * 255).astype("uint8").tobytes(), check=True)
    return LocalFileAdapter(cfg.ffprobe_bin).resolve(str(path), path.parent)


def decoded(cfg, path):
    stream = isinstance(path, bytes)
    data = subprocess.check_output([cfg.ffmpeg_bin, "-v", "error", "-i", "pipe:0" if stream else str(path),
        "-an", "-fps_mode", "passthrough", "-pix_fmt", "gray", "-f", "rawvideo", "pipe:1"],
        input=path if stream else None)
    stripes = np.frombuffer(data, np.uint8).reshape(-1, 64, 192)[:, 32, 8::16]
    return ((stripes > 128) @ (1 << np.arange(12))).tolist()


def video_pts(cfg, segment):
    stream = isinstance(segment, bytes)
    rows = subprocess.check_output([cfg.ffprobe_bin, "-v", "error", "-select_streams", "v:0",
        "-show_entries", "packet=pts", "-of", "csv=p=0", "pipe:0" if stream else str(segment)],
        input=segment if stream else None).decode()
    return sorted(int(line.split(",")[0]) for line in rows.splitlines() if line)


@pytest.mark.parametrize("rate,audio", [("60", 4), ("60", 3.91), ("60", 2.8), ("60000/1001", 3.78)])
def test_video_eof_decides_frame_count_and_random_access_keeps_cadence(tmp_path, rate, audio):
    cfg = config(tmp_path)
    src = numbered(cfg, tmp_path / "markers.mp4", rate=rate, audio=audio)
    engine = Spatial3DEngine(cfg)
    period = Timeline.create(src.duration_seconds, src.fps_rational, src.fps, 1).period
    full_pts = []
    for start, count in [(None, 240), (1, 120), (3, 60)]:
        out = tmp_path / "full" if start is None else None
        chunks = []
        def publish(index, duration, data):
            # FFmpeg reports the last EXTINF at muxer precision. Verify every PTS below.
            assert index == len(chunks) and duration == pytest.approx(period, abs=.001)
            chunks.append(data)
        result = engine.convert_to_hls(src, out, "2d", start_seconds=start * period if start else None,
                                       max_seconds=count / 60 * period, on_segment=publish if start else None)
        first = (start or 0) * 60
        assert result.frames_processed == count and result.hls.segments_count == count // 60
        assert decoded(cfg, b"".join(chunks) if start else out / "index.m3u8") == list(range(first, first + count))
        if audio == 3.91 or rate != "60":
            segments = chunks if start else [out / name for name, _ in result.hls.segment_sizes]
            pts = [p for segment in segments for p in video_pts(cfg, segment)]
            if start is None:
                full_pts = pts
                assert len(pts) == 240
                assert all(abs(b - a - 1500 * period) <= 1 for a, b in zip(pts, pts[1:]))
            else:
                assert pts == full_pts[first:first + count]


def test_file_decoder_leaves_loopback_control_pipe_untouched(tmp_path, monkeypatch):
    cfg = config(tmp_path)
    src = numbered(cfg, tmp_path / "markers.mp4", frames=60, audio=1)
    engine = Spatial3DEngine(cfg)
    popen = subprocess.Popen

    def launch(cmd, *args, **kwargs):
        if cmd[-1] == "pipe:1" and "rgb24" in cmd:
            kwargs.setdefault("stdin", commands)
            cmd = list(cmd)
            cmd.insert(cmd.index("-i"), "-re")  # Allow time for FFmpeg's keyboard poll.
        return popen(cmd, *args, **kwargs)

    # The parent can block on this pipe in pico_loopback --pipe. Queue a
    # command instead so a regression quits the decoder rather than hanging.
    reader, writer = os.pipe()
    with os.fdopen(reader, "rb") as commands:
        with os.fdopen(writer, "wb", buffering=0) as sender:
            sender.write(b"q")
            monkeypatch.setattr(subprocess, "Popen", launch)
            result = engine.convert_to_hls(src, tmp_path / "out", "2d")
        assert commands.read() == b"q"
    assert result.frames_processed == 60


def test_vod_grid_and_seek_cache_bounds():
    timeline = Timeline.create(3600, "60000/1001", 29.97, 1)
    assert timeline.period == pytest.approx(1.001)
    assert timeline.count == 3597
    assert Timeline.create(float("inf"), "30/1", 30, 1) is None
    assert Timeline.create(3000, "0/0", 30, 1) is None
    cache = SegmentCache(6)
    cache.put("a", 0, b"aaa")
    cache.put("a", 1, b"bbb")
    assert cache.get("a", 0) == b"aaa"
    cache.put("b", 0, b"ccc")
    assert cache.get("a", 1) is None and cache.get("b", 0) == b"ccc"
    cache.discard("a")
    assert cache.size == 3
    # Protected sequential eviction evicts already-played segments (< min_keep) before unplayed tail.
    seq = SegmentCache(6)
    seq.put("j", 10, b"aa")
    seq.put("j", 11, b"bb")
    seq.put("j", 12, b"cc")
    assert seq.get("j", 10) == b"aa"  # MRU played segment must still evict before unplayed 12
    seq.put("j", 13, b"dd", min_keep=11)
    assert seq.get("j", 10) is None and seq.get("j", 11) == b"bb" and seq.get("j", 12) == b"cc" and seq.get("j", 13) == b"dd"
    # Backward seek (< min_keep) must never self-evict the newly inserted segment.
    seq.put("j", 5, b"ee", min_keep=11)
    assert seq.get("j", 5) == b"ee" and seq.size == 6


def test_muxer_ranges_can_arrive_before_or_after_bytes_and_reject_truncated_output():
    chunks = []
    mux = _MemoryHls(lambda i, dt, data: chunks.append((i, dt, data)))
    packet = b"G" + bytes(187)
    mux.line("#EXTINF:1.000000,")
    mux.line("#EXT-X-BYTERANGE:188@0")
    mux.write(packet[:50])
    assert not chunks
    mux.write(packet[50:] + packet)
    mux.line("#EXTINF:0.5,")
    mux.line("#EXT-X-BYTERANGE:188@188")
    assert chunks == [(0, 1., packet), (1, .5, packet)]
    mux.line("#EXTINF:1,")
    with pytest.raises(OSError):
        mux.line("#EXT-X-BYTERANGE:188@0")
    mux.line("#EXT-X-BYTERANGE:188@376")
    mux.write(packet[:30])
    mux.line("#EXT-X-ENDLIST")
    with pytest.raises(OSError):
        mux.finish()


@pytest.mark.parametrize("in_memory", [False, True])
def test_segment_ten_is_available_before_encoder_eof(tmp_path, in_memory):
    cfg = config(tmp_path)
    writer = ProgressiveHlsEncoder(cfg, None if in_memory else tmp_path / "live", 192, 64, 60, "60/1",
                                   None, False, video_codec="libx264", start_seconds=51,
                                   on_segment=(lambda *_: None) if in_memory else None)
    writer.start()
    try:
        second = bytes(192 * 64 * 3 * 60)
        for _ in range(15):
            writer.write_frames(second)
        until = time.monotonic() + 3
        while writer.poll_progress().segments_count < 12 and time.monotonic() < until:
            time.sleep(.03)
        assert writer.poll_progress().segments_count >= 12
    finally:
        result = writer.finish()
    assert result.ended and result.segments_count == 15


def test_prefetch_needs_both_demand_and_a_complete_window():
    timeline = Timeline.create(120, "60", 60, 1)
    window = SeekWindow.start("job", 52, timeline)
    assert window.stop == 72 and window.covers("job", 55) and not window.covers("job", 65)
    window.produced = 20
    window.finished = True
    window.read(63)
    assert not window.needs_next(timeline)
    window.read(64)
    assert window.needs_next(timeline)
    window.read(68)
    assert window.needs_next(timeline)
    # Reading a tail segment from a previous window refreshes last_request without polluting requested.
    next_window = SeekWindow.start("job", 72, timeline)
    next_window.last_request = time.monotonic() - 15
    next_window.read(71)
    assert next_window.requested == -1 and time.monotonic() - next_window.last_request < 1
    window.cancelled.set()
    assert not window.needs_next(timeline)
    end = SeekWindow.start("job", 118, timeline)
    end.produced, end.finished = 2, True
    end.read(119)
    assert not end.needs_next(timeline)


class SoftwareSeekEngine(Spatial3DEngine):
    """Exercise the real decoder, audio, HLS, HTTP and scheduler on CPU without loading weights."""

    def convert_to_hls(self, media, job_dir, stereo_mode, cancel_event, on_progress=None, start_seconds=None,
                       max_seconds=None, preempt_event=None, on_segment=None, **kwargs):
        def progress(snap):
            snap.realtime_factor = 2
            on_progress(snap)
        return super().convert_to_hls(media, job_dir, "2d", max_seconds=max_seconds, start_seconds=start_seconds,
            cancel_event=cancel_event, preempt_event=preempt_event, on_progress=progress if on_progress else None,
            on_segment=on_segment)


def test_seek_outside_prewarm_is_not_a_full_cache_and_does_not_replace_prefix(tmp_path, monkeypatch):
    cfg = config(tmp_path)
    src = numbered(cfg, tmp_path / "clip.mp4", frames=720, audio=11.9)
    app = create_app(cfg, SoftwareSeekEngine(cfg), auth_manager=object(), feed_service=object())
    with local_client(app) as api:
        job = api.post("/api/spatial/jobs", json={"uri": str(src.local_path), "mode": "prewarm"}).json()
        jid = job["id"]
        status = f"/api/spatial/items/{jid}/status"
        until = time.monotonic() + 10
        while time.monotonic() < until:
            row = api.get(status).json()
            if row["metrics"]["stage"] in ("error", "prewarmed_idle"):
                break
            time.sleep(.05)
        assert row["status"] == "ready_partial" and row["scrub_preview"], row
        playlist = row["realtime_hls_url"]
        assert playlist and row["buffered_seconds"] == 3
        prefix = api.get(row["hls_url"]).content
        base = playlist.rsplit("/", 1)[0]
        manifest = api.get(playlist).text
        assert "#EXT-X-PLAYLIST-TYPE:VOD" in manifest and manifest.endswith("#EXT-X-ENDLIST\n")
        assert manifest.count("#EXTINF:") == 12 and "#EXT-X-DISCONTINUITY" not in manifest
        assert api.get(base + "/-1.ts").status_code == api.get(base + "/12.ts").status_code == 404
        assert api.get(base + "/preview.jpg?ms=12001").status_code == 404
        jpeg = api.get(base + "/preview.jpg?ms=8400")
        assert jpeg.status_code == 200 and Image.open(io.BytesIO(jpeg.content)).size == (320, 180)
        manager = app.state.manager
        assert manager._seek is None
        folder = cfg.cache_dir / jid
        before = set(folder.iterdir())
        recycled = []
        monkeypatch.setattr("spatial_3d_server.job_manager.recycle_inside_cache", lambda path, root: recycled.append(path))
        with manager._lock:
            assert isinstance(manager.realtime_segment(jid, 2), Path)
            first = manager.realtime_segment(jid, 4)
            assert isinstance(first, SeekWindow) and manager.realtime_segment(jid, 4) is first
            second = manager.realtime_segment(jid, 9)
            assert first.cancelled.is_set() and second is not first
            with pytest.raises(InterruptedError):
                manager.realtime_segment(jid, 4, first)
        for n in [9, 10, 11, 9]:
            r = api.get(f"{base}/{n}.ts")
            assert r.status_code == 200 and r.headers["Content-Type"] == "video/mp2t"
            assert decoded(cfg, r.content) == list(range(n * 60, (n + 1) * 60))
        assert set(folder.iterdir()) == before and not recycled
        assert api.get(row["hls_url"]).content == prefix
        assert api.get(status).json()["buffered_seconds"] == 3
        # Media3 DefaultLoadControl(2.5s..10s) pauses segment fetches for ~8-11s; must NOT discard cache.
        with manager._lock:
            assert manager._seek_cache.size > 0
            manager._seek.last_request = time.monotonic() - 12
            manager._scheduler_wake.set()
        time.sleep(.35)
        assert manager._seek_cache.size > 0
        # Model an abandoned/long-paused player past SEEK_IDLE_SECONDS without sleeping.
        with manager._lock:
            manager._seek.last_request = time.monotonic() - (SEEK_IDLE_SECONDS + 1)
            manager._scheduler_wake.set()
        until = time.monotonic() + 3
        while manager._seek_cache.size and time.monotonic() < until:
            time.sleep(.03)
        assert manager._seek_cache.size == 0 and not recycled
        assert decoded(cfg, api.get(base + "/1.ts").content) == list(range(60, 120))
        assert api.get(base + "/9.ts").status_code == 200
        assert api.delete(f"/api/spatial/items/{jid}").status_code == 200
        assert api.get(playlist).status_code == api.get(base + "/9.ts").status_code == 404
        assert manager._seek_cache.size == 0


def test_realtime_admission_requires_1_25x_headroom(tmp_path):
    cfg = config(tmp_path)
    src = numbered(cfg, tmp_path / "borderline.mp4", frames=360, audio=5.9)

    class BorderlineSeekEngine(Spatial3DEngine):
        def convert_to_hls(self, media, job_dir, stereo_mode, cancel_event, on_progress=None, start_seconds=None,
                           max_seconds=None, preempt_event=None, on_segment=None, **kwargs):
            def progress(snap):
                snap.realtime_factor = 1.15
                fps = snap.output_fps if getattr(snap, "output_fps", 0.0) > 0 else 60.0
                snap.elapsed_seconds = max(snap.elapsed_seconds, snap.frames_processed / (fps * 1.15))
                on_progress(snap)
            return super().convert_to_hls(media, job_dir, "2d", max_seconds=max_seconds, start_seconds=start_seconds,
                cancel_event=cancel_event, preempt_event=preempt_event, on_progress=progress if on_progress else None,
                on_segment=on_segment)

    app = create_app(cfg, BorderlineSeekEngine(cfg), auth_manager=object(), feed_service=object())
    with local_client(app) as api:
        job = api.post("/api/spatial/jobs", json={"uri": str(src.local_path), "mode": "prewarm"}).json()
        jid = job["id"]
        until = time.monotonic() + 10
        row = None
        while time.monotonic() < until:
            row = api.get(f"/api/spatial/items/{jid}/status").json()
            if row["metrics"]["stage"] in ("error", "prewarmed_idle"):
                break
            time.sleep(.05)
        assert row is not None and row["status"] == "ready_partial", row
        assert row["realtime_hls_url"] is None, f"1.15x should not advertise realtime_hls_url: {row}"
        assert api.delete(f"/api/spatial/items/{jid}").status_code == 200
