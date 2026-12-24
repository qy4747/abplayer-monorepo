from __future__ import annotations

import base64
import json
import sqlite3
import subprocess
import threading
import time
from contextlib import closing
from datetime import datetime, timezone
from pathlib import Path
from types import SimpleNamespace
from typing import Any

import numpy as np
import pytest
from local_client import local_client

from spatial_3d_server.app import create_app
from spatial_3d_server.config import ServerConfig
from spatial_3d_server.job_manager import SpatialJobManager
from spatial_3d_server.models import CreateJobRequest, QualityPreset, StereoMode
from spatial_3d_server.pipeline.engine import ProgressCallback, ProgressSnapshot, Spatial3DEngine
from spatial_3d_server.pipeline.hls_writer import ProgressiveHlsEncoder
from spatial_3d_server.sources import ResolvedMedia, resolve_avm_local_file


def _make_synthetic_video(path: Path, ffmpeg_bin: str, duration_s: float = 6.0, fps: int = 12) -> Path:
    path.parent.mkdir(parents=True, exist_ok=True)
    cmd = [
        ffmpeg_bin,
        "-y",
        "-hide_banner",
        "-loglevel",
        "error",
        "-f",
        "lavfi",
        "-i",
        f"testsrc2=size=320x180:rate={fps}:duration={duration_s}",
        "-f",
        "lavfi",
        "-i",
        f"sine=frequency=440:sample_rate=48000:duration={duration_s}",
        "-c:v",
        "libx264",
        "-preset",
        "ultrafast",
        "-pix_fmt",
        "yuv420p",
        "-c:a",
        "aac",
        "-shortest",
        str(path),
    ]
    subprocess.run(cmd, check=True)
    return path


class RecordingPrewarmTestEngine:
    """Deterministic HLS engine that records `(job_id, max_seconds, quality_preset, is_native_3d)` calls."""

    gpu_name = "Test RTX 5090 Dual-Preset Mock"

    def __init__(
        self,
        config: ServerConfig,
        hold_before_full: threading.Event | None = None,
    ) -> None:
        self.config = config
        self.hold_before_full = hold_before_full
        self.all_prewarmed_event = threading.Event()
        self.expected_prewarm_count = 0
        self.calls: list[dict[str, Any]] = []
        self._lock = threading.Lock()

    @property
    def pipeline_description(self) -> str:
        return "Deterministic Dual-Preset Prewarm Test Pipeline"

    def resolve_output_dimensions(
        self,
        src_w: int,
        src_h: int,
        stereo_mode: StereoMode,
        quality_preset: QualityPreset = "quality",
        is_native_3d: bool = False,
    ) -> tuple[int, int, int, int]:
        eye_w, eye_h = src_w, src_h
        max_h = (
            self.config.fast_max_eye_height
            if (quality_preset == "fast" and not is_native_3d)
            else self.config.max_eye_height
        )
        if eye_h > max_h:
            scale = max_h / float(eye_h)
            eye_h = max_h
            eye_w = int(round(eye_w * scale))
        eye_w -= eye_w % 2
        eye_h -= eye_h % 2
        if is_native_3d:
            return eye_w, eye_h, eye_w, eye_h
        if stereo_mode == "sbs":
            return eye_w, eye_h, eye_w * 2, eye_h
        if stereo_mode == "ou":
            return eye_w, eye_h, eye_w, eye_h * 2
        return eye_w, eye_h, eye_w, eye_h

    def convert_to_hls(
        self,
        media: ResolvedMedia,
        job_dir: Path,
        stereo_mode: StereoMode,
        divergence: float | None = None,
        convergence: float | None = None,
        cancel_event: threading.Event | None = None,
        on_progress: ProgressCallback | None = None,
        quality_preset: QualityPreset = "quality",
        max_seconds: float | None = None,
        is_native_3d: bool = False,
        preempt_event: threading.Event | None = None,
    ) -> ProgressSnapshot:
        phase = "prewarm" if max_seconds is not None else "full"
        job_id = job_dir.parent.name if job_dir.name == "_full_stage" else job_dir.name

        if phase == "full" and self.hold_before_full is not None:
            self.hold_before_full.wait(timeout=10.0)

        with self._lock:
            self.calls.append(
                {
                    "job_id": job_id,
                    "title": media.title,
                    "phase": phase,
                    "max_seconds": max_seconds,
                    "quality_preset": quality_preset,
                    "is_native_3d": is_native_3d,
                }
            )
            prewarm_cnt = sum(1 for c in self.calls if c["phase"] == "prewarm")
            if self.expected_prewarm_count > 0 and prewarm_cnt >= self.expected_prewarm_count:
                self.all_prewarmed_event.set()

        _, _, out_w, out_h = self.resolve_output_dimensions(
            media.width,
            media.height,
            stereo_mode,
            quality_preset=quality_preset,
            is_native_3d=is_native_3d,
        )
        eff_dur = min(media.duration_seconds, float(max_seconds)) if max_seconds else media.duration_seconds
        total_frames = max(1, int(round(eff_dur * media.fps)))

        encoder = ProgressiveHlsEncoder(
            config=self.config,
            output_dir=job_dir,
            width=out_w,
            height=out_h,
            fps=media.fps,
            fps_rational=media.fps_rational,
            source_audio_path=media.local_path,
            has_audio=media.has_audio,
        )
        encoder.start()
        t0 = time.perf_counter()
        frames_done = 0
        try:
            for i in range(total_frames):
                if cancel_event is not None and cancel_event.is_set():
                    raise InterruptedError("cancelled")
                if preempt_event is not None and preempt_event.is_set():
                    break
                frame = np.full((out_h, out_w, 3), (i * 11) % 255, dtype=np.uint8)
                encoder.write_frames_rgb24(frame.tobytes())
                frames_done += 1

            final_hls = encoder.finish()
            elapsed = max(1e-3, time.perf_counter() - t0)
            snap = ProgressSnapshot(
                frames_processed=frames_done,
                total_frames=frames_done,
                elapsed_seconds=elapsed,
                processing_fps=frames_done / elapsed,
                realtime_factor=(frames_done / elapsed) / max(1.0, media.fps),
                hls=final_hls,
                scene_cuts_detected=0,
            )
            if on_progress is not None:
                on_progress(snap)
            return snap
        except Exception:
            encoder.abort()
            raise


class FakeCookieAuthManager:
    def __init__(self) -> None:
        self.bili_logged_in = True
        self.bili_user = "SpatialTester"

    def get_status(self) -> dict[str, Any]:
        return {
            "bilibili": {"logged_in": self.bili_logged_in, "mode": "browser_edge", "username": self.bili_user},
        }

    def import_cookies_txt(self, source: str, cookies_txt: str) -> dict[str, Any]:
        if source == "bilibili" and "SESSDATA" in cookies_txt:
            self.bili_logged_in = True
            self.bili_user = "ImportedBiliUser"
        return {"ok": True, "source": source, **self.get_status()}

    def start_bilibili_qr(self) -> dict[str, str]:
        return {"qrcode_key": "qr_test_key_123", "url": "https://passport.bilibili.com/h5-app/passport/login/scan"}

    def poll_bilibili_qr(self, qrcode_key: str) -> dict[str, Any]:
        return {
            "status": "confirmed",
            "logged_in": True,
            "username": self.bili_user,
            "message": f"Polled {qrcode_key}",
        }


class FakeOnlineFeedService:
    def __init__(self, sample_video: Path, slow_download_gate: threading.Event | None = None) -> None:
        self.sample_video = sample_video
        self.slow_download_gate = slow_download_gate

    def fetch_feed(
        self,
        source: str,
        category: str = "recommend",
        query: str = "",
        cursor: str = "",
    ) -> dict[str, Any]:
        return {
            "source": source,
            "category": category,
            "cursor": "next_2",
            "auth_active": source == "bilibili",
            "auth_user": "SpatialTester" if source == "bilibili" else "",
            "items": [
                {
                    "id": f"{source}_demo_1",
                    "source": source,
                    "uri": "https://www.bilibili.com/video/BV1xx411c7mD",
                    "title": f"[{source.upper()}] 4K 空间测试视频 {query}".strip(),
                    "creator": "PhotonUP",
                    "avatar_url": f"/api/spatial/proxy/image?source={source}&url=https%3A%2F%2Fexample.com%2Fav.jpg",
                    "cover_url": f"/api/spatial/proxy/image?source={source}&url=https%3A%2F%2Fexample.com%2Fcov.jpg",
                    "duration_seconds": 120.0,
                    "views_text": "12.8万观看",
                    "is_native_3d": False,
                    "suggested_stereo_mode": "sbs",
                }
            ],
        }

    def proxy_image(self, url: str, source: str = "auto") -> tuple[bytes, str]:
        # Valid minimal JPEG header bytes
        return b"\xff\xd8\xff\xe0\x00\x10JFIF\x00\x01\x01\x00\x00\x01\x00\x01\x00\x00\xff\xd9", "image/jpeg"

    def quick_probe_metadata(self, source: str, uri: str, title_hint: str | None = None) -> dict[str, Any]:
        return {
            "canonical_uri": uri,
            "title": title_hint or f"Probed {uri}",
            "creator": "PhotonCreator",
            "cover_url": "https://i0.hdslb.com/bfs/archive/sample.jpg",
            "raw_cover_url": "https://i0.hdslb.com/bfs/archive/sample.jpg",
            "duration_seconds": 6.0,
            "estimated_bytes": 4 * 1024 * 1024,
            "is_native_3d": False,
            "page": 1,
        }

    def download_media_adaptive(
        self,
        source: str,
        uri: str,
        work_dir: Path,
        on_progress: Any = None,
        on_head_ready: Any = None,
        head_only: bool = False,
        **kwargs: Any,
    ) -> dict[str, Any]:
        if on_progress is not None:
            on_progress("downloading", 0.35, 8_000_000.0, "head_first")
        if self.slow_download_gate is not None:
            self.slow_download_gate.wait(timeout=10.0)
        if on_head_ready is not None:
            on_head_ready(self.sample_video)
        if on_progress is not None:
            on_progress("downloading", 1.0, 8_000_000.0, "head_first")
        return {
            "local_path": self.sample_video,
            "head_path": self.sample_video,
            "ingest_mode": "head_first",
        }


def test_online_endpoints_instant_enqueue_and_deduplication(tmp_path: Path) -> None:
    cfg = ServerConfig(
        cache_dir=tmp_path / "cache",
        samples_dir=tmp_path / "samples",
        segment_seconds=2.0,
        prebuffer_seconds=2.0,
        prewarm_slice_seconds=2.0,
        video_codec="libx264", allow_software_for_tests=True,
    )
    sample = _make_synthetic_video(cfg.samples_dir / "online_sample.mp4", cfg.ffmpeg_bin, duration_s=6.0, fps=12)
    dl_gate = threading.Event()
    auth = FakeCookieAuthManager()
    feeds = FakeOnlineFeedService(sample_video=sample, slow_download_gate=dl_gate)
    engine = RecordingPrewarmTestEngine(cfg)
    app = create_app(config=cfg, engine=engine, auth_manager=auth, feed_service=feeds)

    with local_client(app) as client:
        # 1. Feeds endpoint
        f_resp = client.get("/api/spatial/feeds?source=bilibili&category=recommend&q=VR")
        assert f_resp.status_code == 200
        f_data = f_resp.json()
        assert f_data["source"] == "bilibili"
        assert f_data["auth_active"] is True
        assert len(f_data["items"]) == 1
        assert "VR" in f_data["items"][0]["title"]

        # 2. Image proxy endpoint
        img_resp = client.get("/api/spatial/proxy/image?source=bilibili&url=https://i0.hdslb.com/test.jpg")
        assert img_resp.status_code == 200
        assert img_resp.headers["content-type"] == "image/jpeg"
        assert img_resp.content.startswith(b"\xff\xd8")

        # 3. Auth endpoints (status, QR start/poll, cookies refresh & import)
        st_resp = client.get("/api/spatial/auth/status")
        assert st_resp.status_code == 200
        assert st_resp.json()["bilibili"]["logged_in"] is True

        qr_start = client.post("/api/spatial/auth/bilibili/qr/start")
        assert qr_start.status_code == 200
        assert "qrcode_key" in qr_start.json()

        qr_poll = client.get(f"/api/spatial/auth/bilibili/qr/poll?qrcode_key={qr_start.json()['qrcode_key']}")
        assert qr_poll.status_code == 200
        assert qr_poll.json()["status"] == "confirmed"

        ck_resp = client.post(
            "/api/spatial/auth/cookies",
            json={"source": "bilibili", "cookies_txt": "SESSDATA=abc123; DedeUserID=1"},
        )
        assert ck_resp.status_code == 200
        assert ck_resp.json()["bilibili"]["username"] == "ImportedBiliUser"

        # 4. Instant non-blocking online job enqueue (< 1.0s even while download gate is held!)
        t0 = time.perf_counter()
        job_resp = client.post(
            "/api/spatial/jobs",
            json={
                "source": "bilibili",
                "uri": "【4K测试】 https://www.bilibili.com/video/BV1xx411c7mD",
                "title": "B站推流点菜 A",
                "creator": "UP主A",
                "duration_seconds": 6.0,
            },
        )
        enqueue_dt = time.perf_counter() - t0
        assert job_resp.status_code == 200
        assert enqueue_dt < 1.0, f"Online create_job took too long: {enqueue_dt:.3f}s"
        item_a = job_resp.json()
        assert item_a["status"] == "queued"
        assert item_a["stage"] in {"downloading", "weak_net_caching"}
        assert item_a["quality_preset"] == "fast"
        assert item_a["creator"] == "UP主A"
        assert "BV1xx411c7mD" in item_a["source_uri"]

        # 5. Deduplication: submitting the same Bilibili video URI returns existing job_id
        dup_resp = client.post(
            "/api/spatial/jobs",
            json={
                "source": "bilibili",
                "uri": "https://www.bilibili.com/video/BV1xx411c7mD",
                "title": "Duplicate Order",
            },
        )
        assert dup_resp.status_code == 200
        assert dup_resp.json()["id"] == item_a["id"]

        # Release download gate and wait for ready_full
        dl_gate.set()
        deadline = time.time() + 15.0
        while time.time() < deadline:
            cur = client.get(f"/api/spatial/items/{item_a['id']}/status").json()
            if cur["status"] == "ready_full":
                break
            time.sleep(0.1)
        assert cur["status"] == "ready_full"
        assert cur["stage"] == "ready_full"

        client.delete(f"/api/spatial/items/{item_a['id']}")


def test_multi_dish_head_first_prewarm_and_focus_preemption(tmp_path: Path) -> None:
    cfg = ServerConfig(
        cache_dir=tmp_path / "cache",
        samples_dir=tmp_path / "samples",
        segment_seconds=2.0,
        prebuffer_seconds=2.0,
        prewarm_slice_seconds=2.0,
        video_codec="libx264", allow_software_for_tests=True,
    )
    sample = _make_synthetic_video(cfg.samples_dir / "multi_dish.mp4", cfg.ffmpeg_bin, duration_s=6.0, fps=12)

    hold_full_gate = threading.Event()
    engine = RecordingPrewarmTestEngine(cfg, hold_before_full=hold_full_gate)
    engine.expected_prewarm_count = 3
    auth = FakeCookieAuthManager()
    feeds = FakeOnlineFeedService(sample_video=sample)
    app = create_app(config=cfg, engine=engine, auth_manager=auth, feed_service=feeds)

    with local_client(app) as client:
        # Submit 3 dishes A, B, C
        ids: list[str] = []
        for idx, bv in enumerate(["BV111111111A", "BV222222222B", "BV333333333C"], start=1):
            r = client.post(
                "/api/spatial/jobs",
                json={
                    "source": "bilibili",
                    "uri": f"https://www.bilibili.com/video/{bv}",
                    "title": f"Dish {idx}",
                    "duration_seconds": 6.0,
                },
            )
            assert r.status_code == 200
            ids.append(r.json()["id"])

        # Wait for all 3 dishes to complete Phase 1 (20s / 2s pre-warm)
        assert engine.all_prewarmed_event.wait(timeout=20.0), "Not all 3 dishes were pre-warmed in Phase 1"
        time.sleep(0.15)

        # Verify the first 3 GPU calls were all 'prewarm' across A, B, C before any 'full' render finished!
        prewarm_calls = [c for c in engine.calls if c["phase"] == "prewarm"]
        assert len(prewarm_calls) == 3
        assert {c["job_id"] for c in prewarm_calls} == set(ids)

        # Now focus Dish 3 (ids[2]) via POST /api/spatial/items/{id}/focus!
        focus_resp = client.post(f"/api/spatial/items/{ids[2]}/focus")
        assert focus_resp.status_code == 200
        assert focus_resp.json()["focused"] is True

        # Release full-render gate and wait for all 3 dishes to reach ready_full
        hold_full_gate.set()
        deadline = time.time() + 25.0
        while time.time() < deadline:
            statuses = [client.get(f"/api/spatial/items/{jid}/status").json()["status"] for jid in ids]
            if all(s == "ready_full" for s in statuses):
                break
            time.sleep(0.1)

        for jid in ids:
            st = client.get(f"/api/spatial/items/{jid}/status").json()
            assert st["status"] == "ready_full"
            assert st["stage"] == "ready_full"

        # Dish 3 (focused) must have been prioritized in Phase 2 full renders
        full_calls = [c["job_id"] for c in engine.calls if c["phase"] == "full"]
        assert ids[2] in full_calls
        # Clean up test cache to Recycle Bin
        for jid in ids:
            client.delete(f"/api/spatial/items/{jid}")


def test_engine_fast_vs_quality_presets_and_native_3d_passthrough() -> None:
    cfg = ServerConfig(max_eye_height=1080, fast_max_eye_height=720)
    eng = Spatial3DEngine(cfg)

    # 1. Quality preset keeps 1080p eye height -> 3840x1080 Full SBS
    ew_q, eh_q, ow_q, oh_q = eng.resolve_output_dimensions(
        1920, 1080, "sbs", quality_preset="quality", is_native_3d=False
    )
    assert (ew_q, eh_q, ow_q, oh_q) == (1920, 1080, 3840, 1080)

    # 2. Fast preset scales 1080p source to 720p eye height -> 2560x720 SBS
    ew_f, eh_f, ow_f, oh_f = eng.resolve_output_dimensions(
        1920, 1080, "sbs", quality_preset="fast", is_native_3d=False
    )
    assert (ew_f, eh_f, ow_f, oh_f) == (1280, 720, 2560, 720)

    # 3. Native 3D passthrough keeps source aspect without doubling SBS width again
    ew_n, eh_n, ow_n, oh_n = eng.resolve_output_dimensions(
        1920, 1080, "sbs", quality_preset="fast", is_native_3d=True
    )
    assert (ew_n, eh_n, ow_n, oh_n) == (1920, 1080, 1920, 1080)

    # 4. Default ServerConfig resolves a valid hardware profile with decoupled fast vs quality presets
    default_cfg = ServerConfig()
    assert default_cfg.resolved_gpu_profile.tier in {"ultra", "balanced", "lite"}
    assert default_cfg.depth_resolution % 14 == 0
    assert default_cfg.fast_depth_resolution % 14 == 0
    assert default_cfg.fast_depth_resolution <= default_cfg.depth_resolution
    assert default_cfg.fast_max_eye_height <= default_cfg.max_eye_height
    assert default_cfg.fast_ema_buffer_size <= default_cfg.ema_buffer_size


def _avm_ticket(movie_id, file_id, session=1):
    payload = {"movie": movie_id, "file": file_id, "session": session, "exp": 9999999999}
    encoded = base64.urlsafe_b64encode(json.dumps(payload).encode()).decode().rstrip("=")
    return f"http://127.0.0.1:8770/api/quest/media/{encoded}.{session:064x}"


@pytest.mark.parametrize("missing", ["", "nvenc", "cuda"])
def test_universal_source_resolution_lookup_and_stream2d(tmp_path: Path, monkeypatch: Any, missing: str) -> None:
    if missing:
        from spatial_3d_server.gpu_profile import GpuCapabilities
        caps = GpuCapabilities(missing != "cuda", "test", 8, (8, 0), missing != "nvenc", False)
        monkeypatch.setattr("spatial_3d_server.config.detect_gpu_capabilities", lambda _: caps)
        monkeypatch.setenv("SPATIAL_VIDEO_CODEC", "libx264")
    cfg = ServerConfig(
        cache_dir=tmp_path / "cache",
        samples_dir=tmp_path / "samples",
        segment_seconds=2.0,
        prebuffer_seconds=2.0,
        prewarm_slice_seconds=2.0,
        allow_software_for_tests=not missing, prewarm_gpu=bool(missing),
    )
    sample = _make_synthetic_video(cfg.samples_dir / "avm_movie.mp4", cfg.ffmpeg_bin, duration_s=4.0, fps=12)

    # Create a mock AVM 8770 SQLite database with movie_id=42, file_id=7 pointing to `sample`
    avm_db = tmp_path / "avm.db"
    conn = sqlite3.connect(str(avm_db))
    conn.execute("CREATE TABLE movies (id INTEGER PRIMARY KEY, title TEXT, code TEXT)")
    conn.execute(
        "CREATE TABLE movie_files (id INTEGER PRIMARY KEY, movie_id INTEGER, path TEXT, filename TEXT, missing INTEGER)"
    )
    conn.execute("INSERT INTO movies VALUES (42, 'AVM 本地4K测试片', 'AVM-042')")
    conn.execute("INSERT INTO movie_files VALUES (7, 42, ?, 'avm_movie.mp4', 0)", (str(sample),))
    part2 = sample.with_name("part2.mp4")
    part2.write_bytes(sample.read_bytes() + b"part2")
    conn.execute("INSERT INTO movie_files VALUES (8, 42, ?, 'part2.mp4', 0)", (str(part2),))
    conn.execute("INSERT INTO movie_files VALUES (9, 42, ?, 'missing.mp4', 1)", (str(sample),))
    conn.commit()
    conn.close()
    monkeypatch.setenv("SPATIAL_AVM_DB", str(avm_db))
    avm_ticket_url = _avm_ticket(42, 7)

    auth = FakeCookieAuthManager()
    feeds = FakeOnlineFeedService(sample_video=sample)
    engine = RecordingPrewarmTestEngine(cfg)
    app = create_app(config=cfg, engine=engine, auth_manager=auth, feed_service=feeds)

    with local_client(app) as client:
        # 1. Stream 2D from AVM 8770 ticket URL directly resolves local file
        s2d = client.get("/api/spatial/stream2d", params={"uri": avm_ticket_url})
        assert s2d.status_code == 200
        assert len(s2d.content) == sample.stat().st_size

        # 2. Submitting the AVM 8770 ticket URL to POST /api/spatial/jobs locates the local file & converts to 3D
        j_resp = client.post("/api/spatial/jobs", json={"uri": avm_ticket_url})
        if missing:
            health = client.get("/api/spatial/health").json()
            assert health["ok"] and not health["conversion_available"]
            assert not cfg.prewarm_gpu and not cfg.video_codec
            assert j_resp.status_code == 503 and "需要 NVIDIA 显卡" in j_resp.json()["detail"]
            assert not app.state.manager.list_items()
            return
        assert j_resp.status_code == 200
        j_item = j_resp.json()
        assert j_item["source"] == "local"
        assert j_item["title"] == "AVM 本地4K测试片"
        assert j_item["source_uri"] == "avm:42:7"
        assert app.state.manager._jobs[j_item["id"]].done_event.wait(10)
        assert client.get("/api/spatial/stream2d", params={"uri": "avm:42:8"}).content == part2.read_bytes()
        second = client.post("/api/spatial/jobs", json={"uri": "avm:42:8"}).json()
        assert second["id"] != j_item["id"] and second["source_uri"] == "avm:42:8"
        refocused = client.post("/api/spatial/jobs", json={"uri": _avm_ticket(42, 8, 2), "focus": True}).json()
        assert refocused["id"] == second["id"] and refocused["focused"] is True
        assert app.state.manager._jobs[second["id"]].done_event.wait(10)
        for bad in ("avm:42:9", "avm:42:999", _avm_ticket(42, 999), _avm_ticket(99, 7)):
            assert client.get("/api/spatial/stream2d", params={"uri": bad}).status_code == 404
            assert client.post("/api/spatial/jobs", json={"uri": bad}).status_code == 404
            assert client.get("/api/spatial/lookup", params={"uri": bad}).json()["found"] is False

        # 3. GET /api/spatial/lookup finds the 3D job by the AVM 8770 ticket URL
        lk = client.get("/api/spatial/lookup", params={"uri": avm_ticket_url})
        assert lk.status_code == 200
        assert lk.json()["found"] is True
        assert lk.json()["item"]["id"] == j_item["id"]

        # 4. Submitting a `:8790/api/spatial/stream2d?source=bilibili&uri=...` URL unwraps the Bilibili URI cleanly
        stream2d_bili = (
            "http://192.0.2.57:8790/api/spatial/stream2d?source=bilibili"
            "&uri=https%3A%2F%2Fwww.bilibili.com%2Fvideo%2FBV1xx411c7mD"
        )
        b_resp = client.post("/api/spatial/jobs", json={"uri": stream2d_bili})
        assert b_resp.status_code == 200
        b_item = b_resp.json()
        assert b_item["source"] == "bilibili"
        assert b_item["source_uri"] == "https://www.bilibili.com/video/BV1xx411c7mD"

        lk_bili = client.get("/api/spatial/lookup", params={"uri": stream2d_bili})
        assert lk_bili.status_code == 200
        assert lk_bili.json()["found"] is True
        assert lk_bili.json()["item"]["id"] == b_item["id"]

        client.delete(f"/api/spatial/items/{b_item['id']}")

    first_meta = cfg.cache_dir / j_item["id"] / "job.json"
    old = json.loads(first_meta.read_text(encoding="utf-8"))
    assert old["item"]["source_uri"] == "avm:42:7"
    old["item"]["source_uri"] = avm_ticket_url
    old.pop("order_seq")
    first_meta.write_text(json.dumps(old), encoding="utf-8")
    with local_client(create_app(cfg, engine, auth, feeds)) as restarted:
        for uri, job in [(_avm_ticket(42, 7, 3), j_item), ("/api/stream/42", j_item),
                         ("avm:42", j_item), (_avm_ticket(42, 8, 3), second), ("avm:42:8", second)]:
            match = restarted.get("/api/spatial/lookup", params={"uri": uri}).json()
            assert match["found"] and match["item"]["id"] == job["id"]
        reused = restarted.post("/api/spatial/jobs", json={"uri": _avm_ticket(42, 7, 4), "focus": True}).json()
        assert reused["id"] == j_item["id"] and reused["focused"] is True
        monkeypatch.setenv("SPATIAL_AVM_DB", str(tmp_path / "unmounted.db"))
        cached = restarted.get("/api/spatial/lookup", params={"uri": _avm_ticket(42, 8, 5)}).json()
        assert cached["item"]["id"] == second["id"]


def test_avm_main_file_priority_and_legacy_schema(tmp_path, monkeypatch):
    db_path = tmp_path / "library.db"
    monkeypatch.setenv("SPATIAL_AVM_DB", str(db_path))
    with closing(sqlite3.connect(db_path)) as conn:
        conn.execute("CREATE TABLE movies (id INTEGER PRIMARY KEY, title TEXT, code TEXT)")
        conn.execute("CREATE TABLE movie_files (id INTEGER PRIMARY KEY, movie_id, path, filename, missing)")
        conn.execute("INSERT INTO movies VALUES (42, 'Title', '')")
        for file_id in range(1, 8):
            path = tmp_path / f"{file_id}.mp4"
            path.touch()
            conn.execute("INSERT INTO movie_files VALUES (?, 42, ?, ?, ?)", (file_id, str(path), path.name, file_id == 1))
        conn.commit()
        assert resolve_avm_local_file("avm:42")[0] == tmp_path / "2.mp4"
        conn.execute("ALTER TABLE movie_files ADD preferred INTEGER DEFAULT 0")
        conn.execute("UPDATE movie_files SET preferred=1 WHERE id != 2")
        conn.commit()
        assert resolve_avm_local_file("avm:42")[0] == tmp_path / "2.mp4"
        conn.execute("ALTER TABLE movie_files ADD part INTEGER DEFAULT 1")
        conn.execute("ALTER TABLE movie_files ADD size INTEGER DEFAULT 500")
        conn.execute("UPDATE movie_files SET part=2 WHERE id=3")
        conn.execute("UPDATE movie_files SET size=100 WHERE id=4")
        conn.commit()
        assert resolve_avm_local_file("/api/stream/42")[0] == tmp_path / "5.mp4"
        assert resolve_avm_local_file("avm:42:7")[0] == tmp_path / "7.mp4"


def test_legacy_movie_only_cache_keeps_ambiguous_parts_accessible_by_job_id(tmp_path, monkeypatch):
    cfg = ServerConfig(allow_software_for_tests=True, cache_dir=tmp_path / "cache", samples_dir=tmp_path / "samples")
    db_path = tmp_path / "library.db"
    monkeypatch.setenv("SPATIAL_AVM_DB", str(db_path))
    with closing(sqlite3.connect(db_path)) as conn:
        conn.execute("CREATE TABLE movies (id INTEGER PRIMARY KEY, title, code)")
        conn.execute("CREATE TABLE movie_files (id INTEGER PRIMARY KEY, movie_id, path, filename, missing)")
        for movie_id, ids in [(42, [1]), (43, [2, 3])]:
            conn.execute("INSERT INTO movies VALUES (?, 'title', '')", (movie_id,))
            for fid in ids:
                path = tmp_path / f"{fid}.mp4"
                path.touch()
                conn.execute("INSERT INTO movie_files VALUES (?, ?, ?, ?, 0)", (fid, movie_id, str(path), path.name))
            jid = f"legacy-{movie_id}"
            folder = cfg.cache_dir / jid
            folder.mkdir(parents=True)
            item = dict(id=jid, title="title", source="local", source_uri=f"/api/stream/{movie_id}",
                        status="ready_full", progress=1, buffered_seconds=1, duration_seconds=1,
                        seekable=True, width=320, height=180, fps=30, cover_url="", hls_url="", created_at="")
            (folder / "seg_00000.ts").write_bytes(b"synthetic")
            (folder / "index.m3u8").write_text("#EXTM3U\n#EXTINF:1,\nseg_00000.ts\n#EXT-X-ENDLIST\n")
            (folder / "job.json").write_text(json.dumps({"item": item}))
        conn.commit()
    manager = SpatialJobManager(cfg, RecordingPrewarmTestEngine(cfg))
    try:
        assert manager.find_job_by_uri(_avm_ticket(42, 1)).id == "legacy-42"
        assert manager.get_item("legacy-43").status == "ready_full"
        assert manager.find_job_by_uri("avm:43:2") is None
        assert manager.find_job_by_uri("avm:43:3") is None
    finally:
        manager.shutdown()


@pytest.mark.parametrize("locked", [False, True])
def test_same_second_order_survives_restart_and_retry_retires_only_old_errors(tmp_path, monkeypatch, locked):
    cfg = ServerConfig(allow_software_for_tests=True, cache_dir=tmp_path / "cache", samples_dir=tmp_path / "samples")
    # Hold online jobs in the queue so restart deterministically recovers them as interrupted.
    monkeypatch.setattr(SpatialJobManager, "_download_worker_loop", lambda self: None)
    fixed = datetime(2026, 1, 1, tzinfo=timezone.utc)
    monkeypatch.setattr("spatial_3d_server.job_manager.datetime", SimpleNamespace(now=lambda tz: fixed))
    # Atomic metadata saves also request UUIDs. Keep IDs descending across
    # restarts so a lexical tie-break would still fail the ordering check.
    ids = (f"{value:08x}0000" for value in range(0xffffffff, 0, -1))
    monkeypatch.setattr("spatial_3d_server.job_manager.uuid", SimpleNamespace(uuid4=lambda: SimpleNamespace(hex=next(ids))))
    req = CreateJobRequest(uri="BV1GJ411x7h7")
    manager = SpatialJobManager(cfg, RecordingPrewarmTestEngine(cfg))
    try:
        first = manager.create_job(req)
        second = manager.create_job(CreateJobRequest(uri="BV1xx411c7mD"))
        assert [i.id for i in manager.list_items()] == [second.id, first.id]
    finally:
        manager.shutdown()
    manager = SpatialJobManager(cfg, RecordingPrewarmTestEngine(cfg))
    try:
        assert [(i.id, i.status) for i in manager.list_items()] == [(second.id, "error"), (first.id, "error")]
        if locked:
            monkeypatch.setattr(manager.cache, "remove_job_cache", lambda jid: False)
        retry = manager.create_job(CreateJobRequest(uri="https://www.bilibili.com/video/BV1GJ411x7h7"))
        assert retry.id != first.id and retry.status == "queued"
        assert [i.id for i in manager.list_items()] == [retry.id, second.id]
        assert (cfg.cache_dir / first.id).exists() is locked
        assert (cfg.cache_dir / second.id).is_dir()
    finally:
        manager.shutdown()
    manager = SpatialJobManager(cfg, RecordingPrewarmTestEngine(cfg))
    try:
        assert [i.id for i in manager.list_items()] == [retry.id, second.id]
        assert not (cfg.cache_dir / first.id).exists()
    finally:
        manager.shutdown()
