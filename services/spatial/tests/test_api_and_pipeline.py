from __future__ import annotations

import json
import os
import subprocess
import threading
import time
from pathlib import Path

import numpy as np
import pytest
from local_client import local_client

from spatial_3d_server.app import create_app
from spatial_3d_server.cache_manager import CacheEntryInfo, CacheManager
from spatial_3d_server.config import ServerConfig
from spatial_3d_server.models import StereoMode
from spatial_3d_server.pipeline.engine import ProgressCallback, ProgressSnapshot
from spatial_3d_server.pipeline.hls_writer import ProgressiveHlsEncoder, parse_hls_playlist
from spatial_3d_server.sources import ResolvedMedia

EXPECTED_ITEM_KEYS = {
    "id",
    "title",
    "source",
    "status",
    "progress",
    "buffered_seconds",
    "duration_seconds",
    "seekable",
    "stereo_mode",
    "width",
    "height",
    "fps",
    "cover_url",
    "hls_url",
    "realtime_hls_url",
    "scrub_preview",
    "error",
    "created_at",
    "stage",
    "download_progress",
    "ingest_mode",
    "quality_preset",
    "creator",
    "source_uri",
    "focused",
    "retained",
    "download_done",
    "auto_convergence",
    "is_native_3d",
    "library_id",
    "requested_preset",
    "effective_stereo_method",
    "divergence",
    "convergence",
    "mode",
    "render_profile",
    "output_profile",
    "metrics",
}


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


class GateableHlsTestEngine:
    gpu_name = "Test RTX 5090 Mock"

    def __init__(self, config: ServerConfig, pause_after_partial: threading.Event | None = None) -> None:
        self.config = config
        self.pause_after_partial = pause_after_partial
        self.partial_reached = threading.Event()

    @property
    def pipeline_description(self) -> str:
        return "Deterministic Progressive HLS Test Pipeline"

    def resolve_output_dimensions(self, src_w: int, src_h: int, stereo_mode: StereoMode) -> tuple[int, int, int, int]:
        if stereo_mode == "sbs":
            return src_w, src_h, src_w * 2, src_h
        if stereo_mode == "ou":
            return src_w, src_h, src_w, src_h * 2
        return src_w, src_h, src_w, src_h

    def convert_to_hls(
        self,
        media: ResolvedMedia,
        job_dir: Path,
        stereo_mode: StereoMode,
        divergence: float | None = None,
        convergence: float | None = None,
        cancel_event: threading.Event | None = None,
        on_progress: ProgressCallback | None = None,
    ) -> ProgressSnapshot:
        _, _, out_w, out_h = self.resolve_output_dimensions(media.width, media.height, stereo_mode)
        total_frames = max(1, int(round(media.duration_seconds * media.fps)))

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
        paused_once = False

        try:
            for i in range(total_frames):
                if cancel_event is not None and cancel_event.is_set():
                    raise InterruptedError("cancelled")
                frame = np.full((out_h, out_w, 3), (i * 7) % 255, dtype=np.uint8)
                encoder.write_frames_rgb24(frame.tobytes())
                if self.pause_after_partial is not None and not paused_once:
                    time.sleep(0.025)
                hls_prog = encoder.poll_progress()
                elapsed = max(1e-3, time.perf_counter() - t0)
                if on_progress is not None:
                    on_progress(
                        ProgressSnapshot(
                            frames_processed=i + 1,
                            total_frames=total_frames,
                            elapsed_seconds=elapsed,
                            processing_fps=(i + 1) / elapsed,
                            realtime_factor=((i + 1) / elapsed) / media.fps,
                            hls=hls_prog,
                            scene_cuts_detected=0,
                        )
                    )
                if (
                    not paused_once
                    and self.pause_after_partial is not None
                    and hls_prog.exists
                    and hls_prog.buffered_seconds >= self.config.target_prebuffer_seconds(media.duration_seconds)
                ):
                    paused_once = True
                    self.partial_reached.set()
                    self.pause_after_partial.wait(timeout=10.0)

            final_hls = encoder.finish()
            elapsed = max(1e-3, time.perf_counter() - t0)
            return ProgressSnapshot(
                frames_processed=total_frames,
                total_frames=total_frames,
                elapsed_seconds=elapsed,
                processing_fps=total_frames / elapsed,
                realtime_factor=(total_frames / elapsed) / media.fps,
                hls=final_hls,
                scene_cuts_detected=0,
            )
        except Exception:
            encoder.abort()
            raise


def test_api_contract_progressive_lifecycle_and_cleanup(tmp_path: Path) -> None:
    cfg = ServerConfig(
        cache_dir=tmp_path / "cache",
        samples_dir=tmp_path / "samples",
        segment_seconds=2.0,
        prebuffer_seconds=2.0,
        prebuffer_ratio_cap=0.5,
        video_codec="libx264", allow_software_for_tests=True,
    )
    sample = _make_synthetic_video(cfg.samples_dir / "synth.mp4", cfg.ffmpeg_bin, duration_s=6.0, fps=12)

    release_gate = threading.Event()
    engine = GateableHlsTestEngine(cfg, pause_after_partial=release_gate)
    app = create_app(config=cfg, engine=engine)

    with local_client(app) as client:
        # 1. Health check & Web Dashboard
        h = client.get("/api/spatial/health")
        assert h.status_code == 200
        h_json = h.json()
        assert h_json["ok"] is True
        assert h_json["worker_alive"] is True and h_json["engine_state"] == "ready"
        assert h_json["version"] == "0.1.0"
        assert "gpu" in h_json and "pipeline" in h_json

        dash = client.get("/")
        assert dash.status_code == 200
        assert "Spatial 3D Server" in dash.text

        # 2. Submit job
        created = client.post(
            "/api/spatial/jobs",
            json={"source": "local", "uri": str(sample), "title": "Synth 3D Clip"},
        )
        assert created.status_code == 200
        item = created.json()
        assert set(item.keys()) == EXPECTED_ITEM_KEYS
        assert item["width"] == 640 and item["height"] == 180
        assert item["stereo_mode"] == "sbs"
        assert item["seekable"] is False
        job_id = item["id"]
        assert item["output_profile"] == "quest"
        pico = {"output_profile": "pico_space_pro"}
        assert client.get("/api/spatial/items", params=pico).json()["items"] == []
        assert not client.get("/api/spatial/lookup", params={"uri": str(sample), **pico}).json()["found"]
        assert client.get("/api/spatial/lookup", params={"uri": str(sample)}).json()["item"]["id"] == job_id
        assert client.post("/api/spatial/jobs", json={"source": "local", "uri": str(sample),
                                                      "output_profile": "unsupported"}).status_code == 422

        # 3. Wait for ready_partial while holding gate -> verify seekable == False and EVENT m3u8 without ENDLIST
        assert engine.partial_reached.wait(timeout=15.0), "Job did not reach ready_partial in time"
        st_partial = client.get(f"/api/spatial/items/{job_id}/status").json()
        assert set(st_partial.keys()) == EXPECTED_ITEM_KEYS
        assert st_partial["status"] == "ready_partial"
        assert st_partial["seekable"] is False
        assert st_partial["realtime_hls_url"] is None
        assert st_partial["buffered_seconds"] >= 2.0

        m3u8_resp = client.get(st_partial["hls_url"])
        assert m3u8_resp.status_code == 200
        assert "application/vnd.apple.mpegurl" in m3u8_resp.headers["content-type"]
        assert "no-cache" in m3u8_resp.headers["cache-control"]
        assert "#EXT-X-PLAYLIST-TYPE:EVENT" in m3u8_resp.text
        assert "#EXT-X-ENDLIST" not in m3u8_resp.text

        # 4. Release gate -> wait for ready_full -> verify seekable == True & #EXT-X-ENDLIST + byte-range segment
        release_gate.set()
        deadline = time.time() + 15.0
        st_full = st_partial
        while time.time() < deadline:
            st_full = client.get(f"/api/spatial/items/{job_id}/status").json()
            if st_full["status"] == "ready_full":
                break
            time.sleep(0.1)

        assert st_full["status"] == "ready_full"
        assert st_full["seekable"] is True
        assert st_full["progress"] == 1.0
        assert st_full["metrics"]["stage"] == "ready_full"
        assert st_full["metrics"]["disk_bytes"] > 0
        assert st_full["metrics"]["source_fps"] == st_full["metrics"]["output_fps"] == 12
        assert st_full["metrics"]["encode_fps"] > 0
        assert st_full["metrics"]["realtime_factor"] > 0

        m3u8_final = client.get(st_full["hls_url"]).text
        assert "#EXT-X-ENDLIST" in m3u8_final

        seg_resp = client.get(f"/api/spatial/media/{job_id}/seg_00000.ts", headers={"Range": "bytes=0-511"})
        assert seg_resp.status_code == 206
        assert "video/mp2t" in seg_resp.headers["content-type"]
        assert len(seg_resp.content) == 512

        cover_resp = client.get(st_full["cover_url"])
        assert cover_resp.status_code == 200
        assert "image/jpeg" in cover_resp.headers["content-type"]

        # 5. Source adapter validation
        bad_local = client.post("/api/spatial/jobs", json={"source": "local", "uri": str(tmp_path / "missing.mp4")})
        assert bad_local.status_code == 404

        bili_hook = client.post("/api/spatial/jobs", json={"source": "bilibili", "uri": "BV1xx411c7mD"})
        assert bili_hook.status_code == 200
        assert bili_hook.json()["status"] == "queued"
        client.delete(f"/api/spatial/items/{bili_hook.json()['id']}")

        # 6. Delete item & verify cache cleaned via Recycle Bin
        del_resp = client.delete(f"/api/spatial/items/{job_id}")
        assert del_resp.status_code == 200
        assert del_resp.json() == {"ok": True}
        assert not (cfg.cache_dir / job_id).exists()
        assert client.get(f"/api/spatial/items/{job_id}/status").status_code == 404


def test_lru_cache_manager_evicts_oldest_finished_only(tmp_path: Path) -> None:
    cache_dir = tmp_path / "cache_lru"
    cm = CacheManager(cache_dir=cache_dir, max_cache_bytes=64 * 1024 * 1024)  # 64 MiB floor

    old_dir = cm.job_dir("job_old")
    active_dir = cm.job_dir("job_active")
    new_dir = cm.job_dir("job_new")
    for d in (old_dir, active_dir, new_dir):
        d.mkdir(parents=True, exist_ok=True)
        (d / "blob.bin").write_bytes(b"x" * (28 * 1024 * 1024))

    evicted = cm.enforce_quota(
        [
            CacheEntryInfo("job_old", old_dir, 28 * 1024 * 1024, last_touch_ts=100.0, evictable=True),
            CacheEntryInfo("job_active", active_dir, 28 * 1024 * 1024, last_touch_ts=50.0, evictable=False),
            CacheEntryInfo("job_new", new_dir, 28 * 1024 * 1024, last_touch_ts=200.0, evictable=True),
        ]
    )
    assert evicted == ["job_old"]
    assert not old_dir.exists()
    assert active_dir.exists()
    assert new_dir.exists()

    # Clean remaining temporary test cache directories to Recycle Bin
    cm.remove_job_cache("job_active")
    cm.remove_job_cache("job_new")


@pytest.mark.skipif(os.name != "nt", reason="Windows file sharing")
def test_transient_playlist_lock_retries_are_bounded(tmp_path, monkeypatch):
    from spatial_3d_server.pipeline.hls_writer import HlsPlaylistReader
    reader = HlsPlaylistReader(tmp_path / "index.m3u8")
    calls = []

    def locked(strict):
        calls.append(strict)
        if len(calls) < 3:
            raise PermissionError("FFmpeg is swapping playlists")
        return reader.progress

    monkeypatch.setattr(reader, "_read", locked)
    assert reader.read(strict=True) is reader.progress
    assert calls == [True] * 3
    calls.clear()

    def permanent(strict):
        calls.append(strict)
        raise PermissionError("locked")

    monkeypatch.setattr(reader, "_read", permanent)
    with pytest.raises(OSError, match="locked"):
        reader.read(strict=True)
    assert calls == [True] * 4


@pytest.mark.parametrize("scope,removed", [("", {"legacy"}), ("?output_profile=pico_space_pro", {"swan"}),
                                           ("?output_profile=all", {"legacy", "swan"})])
def test_legacy_clients_see_only_quest_cache_after_restart(tmp_path, scope, removed):
    cfg = ServerConfig(cache_dir=tmp_path / "cache", samples_dir=tmp_path / "samples")
    for jid in ("legacy", "swan"):
        folder = cfg.cache_dir / jid
        folder.mkdir(parents=True)
        item = dict(id=jid, title=jid, source="local", status="ready_full", progress=1, buffered_seconds=5,
                    duration_seconds=5, seekable=True, width=320, height=180, fps=30, cover_url="",
                    hls_url="", created_at="2026-01-01T00:00:00Z")
        if jid == "swan":
            item["output_profile"] = "pico_space_pro"
        (folder / "job.json").write_text(json.dumps({"item": item}))
        (folder / "clip.ts").write_bytes(b"synthetic")
        (folder / "index.m3u8").write_text("#EXTM3U\n#EXTINF:5,\nclip.ts\n#EXT-X-ENDLIST\n")
    app = create_app(cfg, auth_manager=object(), feed_service=object())
    with local_client(app) as client:
        for query, expected in [("", {"legacy"}), ("?output_profile=quest", {"legacy"}),
                                ("?output_profile=pico_space_pro", {"swan"}),
                                ("?output_profile=all", {"legacy", "swan"})]:
            items = client.get("/api/spatial/items" + query).raise_for_status().json()["items"]
            assert {item["id"] for item in items} == expected
        assert client.get("/api/spatial/items?output_profile=invalid").status_code == 422
        endpoint = "/api/spatial/cache/clear-unretained"
        assert client.post(endpoint + "?output_profile=invalid").status_code == 422
        preview = app.state.preview_2d_cache.path_for("dummy2d")
        preview.write_bytes(b"0" * 4096)
        result = client.post(endpoint + scope).raise_for_status().json()
        assert result["ok"] and set(result["removed"]) == removed
        assert preview.exists() == (scope != "?output_profile=all")
        items = client.get("/api/spatial/items?output_profile=all").json()["items"]
        assert {item["id"] for item in items} == {"legacy", "swan"} - removed


def test_failed_cache_removal_keeps_job_visible_and_retryable(tmp_path, monkeypatch):
    cfg = ServerConfig(cache_dir=tmp_path / "cache", samples_dir=tmp_path / "samples")
    for jid in ("locked", "unlocked"):
        folder = cfg.cache_dir / jid
        folder.mkdir(parents=True)
        item = dict(id=jid, title=jid, source="local", status="ready_full", progress=1, buffered_seconds=5,
                    duration_seconds=5, seekable=True, width=320, height=180, fps=30, cover_url="",
                    hls_url="", created_at="2026-01-01T00:00:00Z")
        (folder / "job.json").write_text(json.dumps({"item": item}))
        (folder / "clip.ts").write_bytes(b"synthetic")
        (folder / "index.m3u8").write_text("#EXTM3U\n#EXTINF:5,\nclip.ts\n#EXT-X-ENDLIST\n")
    app = create_app(cfg, auth_manager=object(), feed_service=object())
    cache = app.state.manager.cache
    with local_client(app) as client:
        with monkeypatch.context() as patch:
            recycle = cache.remove_job_cache
            patch.setattr(cache, "remove_job_cache", lambda jid: jid != "locked" and recycle(jid))
            result = client.post("/api/spatial/cache/clear-unretained").json()
            assert result["ok"] is False and result["failed"] == ["locked"]
            assert result["removed"] == ["unlocked"] and result["removed_count"] == 1
            assert result["freed_bytes"] > 0
            assert client.delete("/api/spatial/items/locked").status_code == 409
            assert client.post("/api/spatial/items/locked/cancel").status_code == 409
            assert [i["id"] for i in client.get("/api/spatial/items").json()["items"]] == ["locked"]
            assert (cfg.cache_dir / "locked" / "job.json").is_file()
        assert client.delete("/api/spatial/items/locked").json() == {"ok": True}
        assert not (cfg.cache_dir / "locked").exists()
        assert client.delete("/api/spatial/items/locked").status_code == 404


@pytest.mark.parametrize("failure", [PermissionError("locked file"), RuntimeError("recycler failed")])
def test_cache_manager_reports_recycle_exceptions(tmp_path, monkeypatch, failure):
    cache = CacheManager(tmp_path, 64 << 20)
    cache.job_dir("job").mkdir()
    def fail(*args):
        raise failure
    monkeypatch.setattr("spatial_3d_server.cache_manager.recycle_inside_cache", fail)
    assert cache.remove_job_cache("job") is False
    assert cache.job_dir("job").is_dir()


def test_parse_hls_playlist_handles_missing_and_event(tmp_path: Path) -> None:
    m3u8 = tmp_path / "index.m3u8"
    assert parse_hls_playlist(m3u8).exists is False
    (tmp_path / "seg_00000.ts").write_bytes(b"first")
    (tmp_path / "seg_00001.ts").write_bytes(b"second")

    m3u8.write_text(
        "#EXTM3U\n#EXT-X-PLAYLIST-TYPE:EVENT\n#EXTINF:4.000,\nseg_00000.ts\n#EXTINF:3.500,\nseg_00001.ts\n",
        encoding="utf-8",
    )
    prog = parse_hls_playlist(m3u8)
    assert prog.exists is True
    assert prog.segments_count == 2
    assert prog.buffered_seconds == 7.5
    assert prog.ended is False


def test_net_diag_startup_banner() -> None:
    from spatial_3d_server.net_diag import discover_ipv4_endpoints, format_startup_banner

    eps = discover_ipv4_endpoints()
    assert all(not ep.ip.startswith("127.") for ep in eps)
    banner = format_startup_banner("0.0.0.0", 8790)
    assert "8790" in banner
    assert "PC Local Dashboard" in banner


def test_lru_cache_manager_enforces_disk_free_and_prioritizes_errors(tmp_path: Path, monkeypatch) -> None:
    from spatial_3d_server.cache_manager import DISK_FULL_USER_MESSAGE, CacheCapacityError

    mib = 1024 * 1024
    cache_dir = tmp_path / "cache_disk_free"
    cm = CacheManager(cache_dir=cache_dir, max_cache_bytes=512 * mib, min_free_bytes=100 * mib)

    good_dir = cm.job_dir("job_good")
    err_dir = cm.job_dir("job_err")
    for d in (good_dir, err_dir):
        d.mkdir(parents=True, exist_ok=True)
        (d / "blob.bin").write_bytes(b"x" * (20 * mib))

    # Effective limit shrinks when disk free is below max_cache_bytes + min_free_bytes.
    free_state = {"bytes": 110 * mib}
    monkeypatch.setattr(cm, "disk_free_bytes", lambda: free_state["bytes"])
    assert cm.effective_limit_bytes(40 * mib) == 50 * mib

    # When recycling actually frees disk space, failed job (priority=0) is evicted before older ready job (priority=1).
    real_recycle = __import__("spatial_3d_server.cache_manager", fromlist=["recycle_inside_cache"]).recycle_inside_cache

    def fake_recycle_frees_disk(target: Path, root: Path) -> bool:
        ok = real_recycle(target, root)
        if ok:
            free_state["bytes"] += 20 * mib
        return ok

    monkeypatch.setattr("spatial_3d_server.cache_manager.recycle_inside_cache", fake_recycle_frees_disk)
    evicted = cm.enforce_quota(
        [
            CacheEntryInfo("job_good", good_dir, 20 * mib, last_touch_ts=10.0, evictable=True, priority=1),
            CacheEntryInfo("job_err", err_dir, 20 * mib, last_touch_ts=999.0, evictable=True, priority=0),
        ],
        reserve_bytes=20 * mib,
    )
    assert evicted == ["job_err"]
    assert not err_dir.exists()
    assert good_dir.exists()

    # When physical disk stays below min_free_bytes + reserve (e.g. same-volume Recycle Bin),
    # enforce_quota raises CacheCapacityError(disk_constrained=True) with clear Chinese message.
    err2_dir = cm.job_dir("job_err2")
    err2_dir.mkdir(parents=True, exist_ok=True)
    (err2_dir / "blob.bin").write_bytes(b"x" * (10 * mib))
    free_state["bytes"] = 50 * mib
    monkeypatch.setattr("spatial_3d_server.cache_manager.recycle_inside_cache", real_recycle)
    with pytest.raises(CacheCapacityError) as exc_info:
        cm.enforce_quota(
            [
                CacheEntryInfo("job_good", good_dir, 20 * mib, last_touch_ts=10.0, evictable=True, priority=1),
                CacheEntryInfo("job_err2", err2_dir, 10 * mib, last_touch_ts=500.0, evictable=True, priority=0),
            ],
            reserve_bytes=20 * mib,
        )
    assert exc_info.value.disk_constrained is True
    assert DISK_FULL_USER_MESSAGE in str(exc_info.value)
    assert "job_err2" in exc_info.value.evicted
    assert not err2_dir.exists()
    assert good_dir.exists()
    cm.remove_job_cache("job_good")


def test_focused_error_evicted_and_enospc_cleans_partial_artifacts(tmp_path: Path) -> None:
    import errno
    from spatial_3d_server.cache_manager import DISK_FULL_USER_MESSAGE
    from spatial_3d_server.job_manager import SpatialJobManager

    mib = 1024 * 1024
    cfg = ServerConfig(
        cache_dir=tmp_path / "cache",
        samples_dir=tmp_path / "samples",
        max_cache_bytes=64 * mib,
        allow_software_for_tests=True,
    )
    folder = cfg.cache_dir / "focused_err"
    folder.mkdir(parents=True)
    err_item = dict(
        id="focused_err",
        title="Failed Clip",
        source="local",
        status="error",
        stage="error",
        progress=0.5,
        buffered_seconds=10.0,
        duration_seconds=60.0,
        seekable=False,
        width=640,
        height=180,
        fps=30.0,
        cover_url="",
        hls_url="",
        error="previous failure",
        created_at="2026-01-01T00:00:00Z",
        focused=True,
    )
    (folder / "job.json").write_text(json.dumps({"item": err_item, "last_touch_ts": time.time()}), encoding="utf-8")
    (folder / "dead.ts").write_bytes(b"z" * (48 * mib))

    app = create_app(cfg, auth_manager=object(), feed_service=object())
    manager: SpatialJobManager = app.state.manager
    with local_client(app):
        assert manager.get_item("focused_err") is not None
        # Focused error job must NOT be protected by the 900s focus guard.
        manager._enforce_lru_quota(reserve_bytes=24 * mib)
        assert manager.get_item("focused_err") is None
        assert not folder.exists()

        # ENOSPC during worker error must report clear Chinese message and clean partial artifacts.
        job_dir = manager.cache.job_dir("enospc_job")
        job_dir.mkdir(parents=True)
        (job_dir / "cover.jpg").write_bytes(b"jpg")
        (job_dir / "seg_00000.ts").write_bytes(b"1" * (2 * mib))
        (job_dir / "index.m3u8").write_text("#EXTM3U\n", encoding="utf-8")
        (job_dir / "job.json.tmp").write_bytes(b"")
        stage = job_dir / "_full_stage"
        stage.mkdir()
        (stage / "seg_00001.ts").write_bytes(b"2" * (2 * mib))
        from spatial_3d_server.models import JobMetrics, SpatialItem
        from spatial_3d_server.job_manager import JobRecord

        item = SpatialItem(
            id="enospc_job",
            title="Disk Full Clip",
            source="local",
            status="buffering",
            stage="rendering_full",
            progress=0.4,
            buffered_seconds=12.0,
            duration_seconds=120.0,
            seekable=False,
            width=640,
            height=180,
            fps=30.0,
            cover_url="/api/spatial/media/enospc_job/cover.jpg",
            hls_url="/api/spatial/media/enospc_job/index.m3u8",
            created_at="2026-01-01T00:00:00Z",
        )
        rec = JobRecord(item=item, metrics=JobMetrics(id="enospc_job"), rendering_active=True)
        with manager._lock:
            manager._jobs["enospc_job"] = rec
            manager._usage.record("enospc_job", "cover.jpg", 3)
            manager._usage.record("enospc_job", "seg_00000.ts", 2 * mib)
            manager._usage.record("enospc_job", "_full_stage/seg_00001.ts", 2 * mib)

        manager._worker_error(rec, OSError(errno.ENOSPC, "No space left on device"), gpu=True)
        assert rec.item.status == "error"
        assert rec.item.error == DISK_FULL_USER_MESSAGE
        assert (job_dir / "job.json").is_file()
        assert (job_dir / "cover.jpg").is_file()
        assert not (job_dir / "seg_00000.ts").exists()
        assert not (job_dir / "index.m3u8").exists()
        assert not (job_dir / "job.json.tmp").exists()
        assert not stage.exists()
        assert manager._usage.size("enospc_job") < 8192
        manager.delete_job("enospc_job")


def test_quota_independent_disk_gap_and_same_volume_stop_eviction(tmp_path: Path, monkeypatch) -> None:
    """Covers P1-03 (logical tighter than disk gap) and P1-04 (same-volume recycle stops wiping healthy jobs)."""
    from spatial_3d_server.cache_manager import CacheCapacityError

    mib = 1024 * 1024
    cm = CacheManager(cache_dir=tmp_path / "cache_p1_03", max_cache_bytes=64 * mib, min_free_bytes=1024 * mib)
    d_err = cm.job_dir("err_job")
    d_good = cm.job_dir("good_job")
    d_err.mkdir(parents=True)
    d_good.mkdir(parents=True)
    (d_err / "a.ts").write_bytes(b"e" * (20 * mib))
    (d_good / "b.ts").write_bytes(b"g" * (38 * mib))

    # P1-03: quota_budget=48 MiB (gap 10 MiB) is tighter than disk_budget=50 MiB (gap 8 MiB).
    # Same-volume Recycle Bin frees 0 physical bytes: must still raise CacheCapacityError(disk_constrained=True).
    monkeypatch.setattr(cm, "disk_free_bytes", lambda: 1032 * mib)
    with pytest.raises(CacheCapacityError) as exc_info:
        cm.enforce_quota(
            [
                CacheEntryInfo("err_job", d_err, 20 * mib, last_touch_ts=200.0, evictable=True, priority=0),
                CacheEntryInfo("good_job", d_good, 38 * mib, last_touch_ts=100.0, evictable=True, priority=1),
            ],
            reserve_bytes=16 * mib,
        )
    assert exc_info.value.disk_constrained is True
    assert exc_info.value.recycle_reclaimed_disk is False
    assert exc_info.value.evicted == ["err_job"]
    assert not d_err.exists()
    assert d_good.exists()
    cm.remove_job_cache("good_job")

    # P1-04: 3 healthy jobs, logical quota has plenty of room, disk free=960 MiB < 1024 MiB.
    # Same-volume recycle does not increase disk_free -> stops after probing 1 job, preserving B and C.
    cm2 = CacheManager(cache_dir=tmp_path / "cache_p1_04", max_cache_bytes=4096 * mib, min_free_bytes=1024 * mib)
    dirs = {}
    entries = []
    for idx, name in enumerate(("job_a", "job_b", "job_c")):
        p = cm2.job_dir(name)
        p.mkdir(parents=True)
        (p / "seg.ts").write_bytes(b"x" * (64 * mib))
        dirs[name] = p
        entries.append(CacheEntryInfo(name, p, 64 * mib, last_touch_ts=10.0 + idx, evictable=True, priority=1))
    monkeypatch.setattr(cm2, "disk_free_bytes", lambda: 960 * mib)
    with pytest.raises(CacheCapacityError) as exc_info2:
        cm2.enforce_quota(entries, reserve_bytes=0)
    assert exc_info2.value.disk_constrained is True
    assert exc_info2.value.recycle_reclaimed_disk is False
    assert exc_info2.value.evicted == ["job_a"]
    assert dirs["job_b"].exists() and dirs["job_c"].exists()
    cm2.remove_job_cache("job_b")
    cm2.remove_job_cache("job_c")


def test_network_error_low_disk_and_mid_render_disk_abort(tmp_path: Path, monkeypatch) -> None:
    """Covers P1-01 (mid-render disk abort converts InterruptedError to error), P1-05 (network error attribution),
    P2-01 (no double reserve for registered job), P2-03 (failed GPU job survives trailing LRU), and P2-04 (usage_summary)."""
    from spatial_3d_server.cache_manager import DISK_FULL_USER_MESSAGE
    from spatial_3d_server.job_manager import JobRecord, SpatialJobManager
    from spatial_3d_server.models import JobMetrics, SpatialItem
    from spatial_3d_server.pipeline.engine import ProgressSnapshot
    from spatial_3d_server.pipeline.hls_writer import HlsPlaylistProgress
    from spatial_3d_server.sources import ResolvedMedia

    mib = 1024 * 1024
    cfg = ServerConfig(
        cache_dir=tmp_path / "cache",
        samples_dir=tmp_path / "samples",
        max_cache_bytes=512 * mib,
        allow_software_for_tests=True,
    )
    app = create_app(cfg, auth_manager=object(), feed_service=object())
    manager: SpatialJobManager = app.state.manager
    with local_client(app) as client:
        # P2-04: usage_summary reports disk_constrained=True even when used=0 & limit=0.
        monkeypatch.setattr(manager.cache, "disk_free_bytes", lambda: 200 * mib)
        summary = client.get("/api/spatial/items").json()["cache"]
        assert summary["limit_bytes"] == 0
        assert summary["disk_constrained"] is True
        assert summary["disk_free_bytes"] == 200 * mib

        # P1-05: ConnectionResetError at 200 MiB free must NOT be misclassified as disk full or wipe files.
        net_dir = manager.cache.job_dir("net_err")
        net_dir.mkdir(parents=True)
        (net_dir / "cover.jpg").write_bytes(b"jpg")
        (net_dir / "keep.ts").write_bytes(b"1234")
        net_item = SpatialItem(
            id="net_err",
            title="Net Clip",
            source="bilibili",
            status="queued",
            stage="downloading",
            progress=0.1,
            buffered_seconds=0.0,
            duration_seconds=60.0,
            seekable=False,
            width=640,
            height=180,
            fps=30.0,
            cover_url="",
            hls_url="",
            created_at="2026-01-01T00:00:00Z",
        )
        net_rec = JobRecord(item=net_item, metrics=JobMetrics(id="net_err"), download_active=True)
        with manager._lock:
            manager._jobs["net_err"] = net_rec
        manager._worker_error(net_rec, ConnectionResetError(10054, "network disconnected"), gpu=False)
        assert net_rec.item.status == "error"
        assert net_rec.item.error != DISK_FULL_USER_MESSAGE
        assert "network disconnected" in (net_rec.item.error or "")
        assert (net_dir / "keep.ts").is_file()
        manager.delete_job("net_err")

        # P2-01: Registered job re-check with for_job_id must not double-count initial allowance.
        monkeypatch.setattr(manager.cache, "disk_free_bytes", lambda: 1200 * mib)
        reg_item = SpatialItem(
            id="reg_job",
            title="Reg Clip",
            source="local",
            status="queued",
            stage="queued",
            progress=0.0,
            buffered_seconds=0.0,
            duration_seconds=60.0,
            seekable=False,
            width=640,
            height=180,
            fps=30.0,
            cover_url="",
            hls_url="",
            created_at="2026-01-01T00:00:00Z",
        )
        reg_rec = JobRecord(item=reg_item, metrics=JobMetrics(id="reg_job"))
        with manager._lock:
            manager._jobs["reg_job"] = reg_rec
        # 1200 MiB free - 1024 MiB min_free = 176 MiB headroom: 128 MiB fits, 256 MiB would fail.
        manager._enforce_lru_quota(reserve_bytes=128 * mib, for_job_id="reg_job")
        with manager._lock:
            manager._jobs.pop("reg_job", None)

        # P1-01 + P2-03: Mid-render disk drop triggers cancel_event -> engine raises InterruptedError ->
        # must become status="error" with DISK_FULL_USER_MESSAGE, clean artifacts, and survive trailing LRU.
        free_box = {"bytes": 2048 * mib}
        monkeypatch.setattr(manager.cache, "disk_free_bytes", lambda: free_box["bytes"])
        gpu_dir = manager.cache.job_dir("mid_enospc")
        gpu_dir.mkdir(parents=True)
        src_mp4 = tmp_path / "src_mid.mp4"
        src_mp4.write_bytes(b"mp4")
        (gpu_dir / "cover.jpg").write_bytes(b"jpg")
        (gpu_dir / "partial.ts").write_bytes(b"p" * (2 * mib))
        gpu_item = SpatialItem(
            id="mid_enospc",
            title="Mid Render",
            source="local",
            status="queued",
            stage="queued",
            progress=0.0,
            buffered_seconds=0.0,
            duration_seconds=60.0,
            seekable=False,
            width=640,
            height=180,
            fps=30.0,
            cover_url="",
            hls_url="",
            created_at="2026-01-01T00:00:00Z",
        )
        gpu_rec = JobRecord(
            item=gpu_item,
            metrics=JobMetrics(id="mid_enospc"),
            media=ResolvedMedia(
                source="local", uri=str(src_mp4), local_path=src_mp4, title="Mid Render",
                duration_seconds=60.0, width=640, height=360, fps=30.0, fps_rational="30/1", has_audio=False,
            ),
            download_done=True,
        )
        mono_box = {"t": 100.0}
        monkeypatch.setattr("spatial_3d_server.job_manager.time.monotonic", lambda: mono_box["t"])
        converted = {"called": False}

        def fake_convert(**kwargs):
            converted["called"] = True
            free_box["bytes"] = 100 * mib
            mono_box["t"] = 106.0
            kwargs["on_progress"](
                ProgressSnapshot(
                    frames_processed=30, total_frames=1800, elapsed_seconds=1.0,
                    processing_fps=30.0, realtime_factor=1.0,
                    hls=HlsPlaylistProgress(exists=False, segments_count=0, buffered_seconds=0.0, ended=False),
                    scene_cuts_detected=0,
                )
            )
            assert kwargs["cancel_event"].is_set()
            raise InterruptedError("Conversion job cancelled")

        monkeypatch.setattr(manager, "_invoke_engine_convert", fake_convert)
        with manager._lock:
            manager._jobs["mid_enospc"] = gpu_rec
        manager._scheduler_wake.set()
        assert gpu_rec.done_event.wait(timeout=5.0)
        assert converted["called"] is True
        # Give trailing LRU on the GPU worker a moment to finish before asserting survival.
        deadline = time.time() + 2.0
        while time.time() < deadline and manager.get_item("mid_enospc") is not None and (gpu_dir / "partial.ts").exists():
            time.sleep(0.05)
        # Job must survive trailing LRU (P2-03), show disk-full error (P1-01), and have cleaned partial.ts.
        saved = manager.get_item("mid_enospc")
        assert saved is not None
        assert saved.status == "error"
        assert saved.error == DISK_FULL_USER_MESSAGE
        assert not (gpu_dir / "partial.ts").exists()
        assert (gpu_dir / "job.json").is_file()
        assert gpu_rec.done_event.is_set()
        manager.delete_job("mid_enospc")


def test_download_disk_headroom_and_concurrent_cleanup_delete(tmp_path: Path, monkeypatch) -> None:
    """Covers P1-06 (download write-loop ENOSPC aborts without yt-dlp fallback) and P1-02 (delete waits for cleanup)."""
    import errno
    import threading
    from spatial_3d_server.bilibili_media import BilibiliMedia
    from spatial_3d_server.cache_manager import DISK_FULL_USER_MESSAGE
    from spatial_3d_server.job_manager import JobRecord, SpatialJobManager
    from spatial_3d_server.models import JobMetrics, SpatialItem

    # P1-06: BilibiliMedia.download must NOT fall back to yt-dlp when playurl raises ENOSPC.
    bm = BilibiliMedia(ffmpeg="ffmpeg", ffprobe="ffprobe")
    ytdlp_called = {"flag": False}
    monkeypatch.setattr(bm, "_download_via_playurl", lambda *a, **kw: (_ for _ in ()).throw(OSError(errno.ENOSPC, DISK_FULL_USER_MESSAGE)))
    monkeypatch.setattr(bm, "_download_via_yt_dlp", lambda *a, **kw: ytdlp_called.__setitem__("flag", True))
    with pytest.raises(OSError) as exc_info:
        bm.download("https://www.bilibili.com/video/BV1xx411c7mD", tmp_path / "out.mp4")
    assert exc_info.value.errno == errno.ENOSPC
    assert ytdlp_called["flag"] is False

    # P1-02: delete_job waits for cleaning_active before removing directory; missing dir does not crash worker.
    cfg = ServerConfig(cache_dir=tmp_path / "cache", samples_dir=tmp_path / "samples", allow_software_for_tests=True)
    app = create_app(cfg, auth_manager=object(), feed_service=object())
    manager: SpatialJobManager = app.state.manager
    with local_client(app):
        jdir = manager.cache.job_dir("race_job")
        jdir.mkdir(parents=True)
        (jdir / "part.ts").write_bytes(b"abc")
        rec = JobRecord(
            item=SpatialItem(
                id="race_job", title="Race", source="local", status="queued", stage="downloading",
                progress=0.0, buffered_seconds=0.0, duration_seconds=10.0, seekable=False,
                width=640, height=180, fps=30.0, cover_url="", hls_url="", created_at="2026-01-01T00:00:00Z",
            ),
            metrics=JobMetrics(id="race_job"),
            download_active=True,
        )
        with manager._lock:
            manager._jobs["race_job"] = rec

        entered = threading.Event()
        release = threading.Event()
        orig_cleanup = manager._cleanup_failed_job_artifacts

        def slow_cleanup(r: JobRecord) -> None:
            entered.set()
            release.wait(timeout=3.0)
            orig_cleanup(r)

        monkeypatch.setattr(manager, "_cleanup_failed_job_artifacts", slow_cleanup)
        err_thread = threading.Thread(
            target=manager._worker_error,
            args=(rec, OSError(errno.ENOSPC, "No space left on device")),
            kwargs={"gpu": False},
        )
        err_thread.start()
        assert entered.wait(timeout=2.0)
        assert not rec.done_event.is_set()
        del_done = threading.Event()
        del_thread = threading.Thread(target=lambda: (manager.delete_job("race_job"), del_done.set()))
        del_thread.start()
        time.sleep(0.1)
        # delete_job must still be waiting on done_event while cleaning_active is True.
        assert not del_done.is_set()
        release.set()
        err_thread.join(timeout=3.0)
        del_thread.join(timeout=5.0)
        assert del_done.is_set()
        assert not jdir.exists()


def test_codex_round2_regressions(tmp_path: Path, monkeypatch) -> None:
    """Covers P1-A (evicting blocks retain/focus/reuse), P1-B (cross-call & jitter same-volume stall),
    P1-C (FFmpeg ENOSPC stderr skips yt-dlp), P1-D (2D preview ENOSPC disables tee), P2-A/B/C/D/F."""
    import errno
    import os
    import subprocess
    import threading
    import requests
    from spatial_3d_server.bilibili_media import BilibiliMedia
    from spatial_3d_server.cache_manager import CacheCapacityError
    from spatial_3d_server.hls2d import Preview2DCache, PreviewTee
    from spatial_3d_server.job_manager import JobRecord, SpatialJobManager
    from spatial_3d_server.models import CreateJobRequest, JobMetrics, SpatialItem

    mib = 1024 * 1024

    # P1-B (cross-call stall + small +1 MiB external jitter) + P2-A (None re-sample keeps physical gap).
    cm = CacheManager(cache_dir=tmp_path / "cache_r2", max_cache_bytes=4096 * mib, min_free_bytes=1024 * mib)
    dirs = {}
    entries = []
    for idx, name in enumerate(("a", "b", "c")):
        p = cm.job_dir(name)
        p.mkdir(parents=True)
        (p / "s.ts").write_bytes(b"x" * (64 * mib))
        dirs[name] = p
        entries.append(CacheEntryInfo(name, p, 64 * mib, last_touch_ts=10.0 + idx, evictable=True, priority=1))

    # Simulate +1 MiB external fluctuation after first probe (960 -> 961 -> 961): still must stall after A.
    samples = iter([960 * mib, 960 * mib, 961 * mib, 961 * mib, 961 * mib, 961 * mib])
    monkeypatch.setattr(cm, "disk_free_bytes", lambda: next(samples, 961 * mib))
    with pytest.raises(CacheCapacityError) as exc1:
        cm.enforce_quota(entries, reserve_bytes=0)
    assert exc1.value.evicted == ["a"]
    assert dirs["b"].exists() and dirs["c"].exists()
    # Second call under persistent stall must NOT evict B or C.
    with pytest.raises(CacheCapacityError) as exc2:
        cm.enforce_quota(entries[1:], reserve_bytes=0)
    assert exc2.value.evicted == []
    assert dirs["b"].exists() and dirs["c"].exists()
    cm.remove_job_cache("b")
    cm.remove_job_cache("c")

    # P2-A + P1-1: re-sample returning None after confirmed physical gap preserves healthy j2 and blocks admission;
    # subsequent call where initial sample is None also refuses to pass.
    cm_a = CacheManager(cache_dir=tmp_path / "cache_p2a", max_cache_bytes=64 * mib, min_free_bytes=1024 * mib)
    d1 = cm_a.job_dir("j1")
    d1.mkdir(parents=True)
    (d1 / "s.ts").write_bytes(b"x" * (20 * mib))
    d2 = cm_a.job_dir("j2")
    d2.mkdir(parents=True)
    (d2 / "s.ts").write_bytes(b"x" * (38 * mib))
    seq_a = iter([1032 * mib, 1032 * mib, None, None])
    monkeypatch.setattr(cm_a, "disk_free_bytes", lambda: next(seq_a, None))
    with pytest.raises(CacheCapacityError) as exc_a:
        cm_a.enforce_quota(
            [
                CacheEntryInfo("j1", d1, 20 * mib, last_touch_ts=1.0, evictable=True, priority=0),
                CacheEntryInfo("j2", d2, 38 * mib, last_touch_ts=2.0, evictable=True, priority=1),
            ],
            reserve_bytes=16 * mib,
        )
    assert exc_a.value.disk_constrained is True
    assert exc_a.value.evicted == ["j1"]
    assert d2.exists()
    with pytest.raises(CacheCapacityError) as exc_a2:
        cm_a.enforce_quota(
            [CacheEntryInfo("j2", d2, 38 * mib, last_touch_ts=2.0, evictable=True, priority=1)],
            reserve_bytes=16 * mib,
        )
    assert exc_a2.value.disk_constrained is True
    assert exc_a2.value.evicted == []
    assert d2.exists()
    cm_a.remove_job_cache("j2")

    # P1-1 mixed gap:
    # (a) when total evictable < disk_gap, pre-check protects all 4 healthy jobs (evicted == []).
    # (b) when evictable >= disk_gap and logical quota is also full, loop stops after first probe m0.
    cm_mix = CacheManager(cache_dir=tmp_path / "cache_mix", max_cache_bytes=128 * mib, min_free_bytes=1024 * mib)
    mix_dirs, mix_entries = {}, []
    for idx in range(4):
        name = f"m{idx}"
        p = cm_mix.job_dir(name)
        p.mkdir(parents=True)
        (p / "s.ts").write_bytes(b"x" * (32 * mib))
        mix_dirs[name] = p
        mix_entries.append(CacheEntryInfo(name, p, 32 * mib, last_touch_ts=10.0 + idx, evictable=True, priority=1))
    monkeypatch.setattr(cm_mix, "disk_free_bytes", lambda: 960 * mib)
    with pytest.raises(CacheCapacityError) as exc_pre:
        cm_mix.enforce_quota(mix_entries, reserve_bytes=128 * mib)
    assert exc_pre.value.disk_constrained is True
    assert exc_pre.value.evicted == []
    with pytest.raises(CacheCapacityError) as exc_mix:
        cm_mix.enforce_quota(mix_entries, reserve_bytes=64 * mib)
    assert exc_mix.value.disk_constrained is True
    assert exc_mix.value.evicted == ["m0"]
    assert all(mix_dirs[f"m{i}"].exists() for i in (1, 2, 3))
    for i in (1, 2, 3):
        cm_mix.remove_job_cache(f"m{i}")

    # P1-2: _staging recycle PermissionError must NOT mask ENOSPC into yt-dlp fallback.
    bm = BilibiliMedia(ffmpeg="ffmpeg", ffprobe="ffprobe")
    ytdlp_called = {"flag": False}
    monkeypatch.setattr(bm, "_download_via_yt_dlp", lambda *a, **kw: ytdlp_called.__setitem__("flag", True))
    monkeypatch.setattr(bm, "ensure_cookies", lambda c: {"SESSDATA": "1"})
    monkeypatch.setattr(bm, "resolve_video_info", lambda *a, **kw: {"bvid": "BV1xx411c7mD", "cid": 1, "duration": 60.0, "title": "t"})
    monkeypatch.setattr(bm, "_fetch_playurl", lambda *a, **kw: {"dash": {"video": [{"id": 80, "height": 1080, "baseUrl": "https://upos-sz-mirror.bilivideo.com/v.m4s"}], "audio": [{"id": 30280, "baseUrl": "https://upos-sz-mirror.bilivideo.com/a.m4s"}]}})
    monkeypatch.setattr(bm, "_download_stream_to_file", lambda urls, dest, *a, **kw: (dest.write_bytes(b"1234"), 4)[1])

    class FakePopen:
        def __init__(self, *a, **kw):
            self.returncode = 1
            self.stderr = __import__("io").BytesIO(b"av_interleaved_write_frame(): No space left on device\n")
        def __enter__(self):
            return self
        def __exit__(self, *a):
            return False
        def poll(self):
            return 1
        def kill(self):
            pass

    real_bili_recycle = __import__("spatial_3d_server.bilibili_media", fromlist=["recycle_inside_cache"]).recycle_inside_cache
    with monkeypatch.context() as p_stage:
        p_stage.setattr(subprocess, "Popen", FakePopen)
        p_stage.setattr("spatial_3d_server.bilibili_media.recycle_inside_cache", lambda *a, **kw: (_ for _ in ()).throw(PermissionError("locked")))
        with pytest.raises(OSError) as exc_c:
            bm.download("https://www.bilibili.com/video/BV1xx411c7mD", tmp_path / "mux.mp4")
    assert exc_c.value.errno == errno.ENOSPC
    assert ytdlp_called["flag"] is False
    for leftover in tmp_path.glob(".bilibili-*"):
        real_bili_recycle(leftover, tmp_path)

    # P1-3: disk_headroom_watchdog terminates the full process tree (child + grandchild) on Windows.
    if os.name == "nt":
        import sys
        import psutil
        from spatial_3d_server.cache_manager import disk_headroom_watchdog

        pid_file = tmp_path / "grandchild.pid"
        parent_code = (
            "import subprocess, sys, time; "
            "gc = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(30)']); "
            f"open({str(pid_file)!r}, 'w').write(str(gc.pid)); "
            "time.sleep(30)"
        )
        parent = subprocess.Popen([sys.executable, "-c", parent_code])
        try:
            deadline = time.time() + 5.0
            while time.time() < deadline and not pid_file.exists():
                time.sleep(0.05)
            assert pid_file.exists()
            gc_pid = int(pid_file.read_text().strip())
            assert psutil.pid_exists(gc_pid)
            with monkeypatch.context() as p_wd:
                p_wd.setattr(
                    "spatial_3d_server.cache_manager.ensure_disk_headroom",
                    lambda *a, **kw: (_ for _ in ()).throw(OSError(errno.ENOSPC, "full")),
                )
                with disk_headroom_watchdog(tmp_path, parent, interval=0.05) as wd:
                    deadline = time.time() + 5.0
                    while time.time() < deadline and not wd.triggered:
                        time.sleep(0.05)
                    assert wd.triggered is True
            time.sleep(0.2)
            assert parent.poll() is not None
            assert not psutil.pid_exists(gc_pid)
        finally:
            if parent.poll() is None:
                parent.kill()
                parent.wait(timeout=3.0)

    # P2-C: requests.ConnectionError reports CDN error instead of file write error.
    monkeypatch.setattr("spatial_3d_server.bilibili_media.bili_http.get", lambda *a, **kw: (_ for _ in ()).throw(requests.ConnectionError("boom")))
    bm2 = BilibiliMedia(ffmpeg="ffmpeg", ffprobe="ffprobe")
    with pytest.raises(Exception) as exc_cdn:
        bm2._download_stream_to_file(["https://upos-sz-mirror.bilivideo.com/v.m4s"], tmp_path / "cdn.m4s", {})
    assert "CDN 连接中断" in str(exc_cdn.value)

    # P1-D: PreviewTee disables itself cleanly without writing when disk space is critically low.
    p2d = Preview2DCache(tmp_path / "p2d", max_bytes=256 * mib)
    monkeypatch.setattr("spatial_3d_server.hls2d.ensure_disk_headroom", lambda *a, **kw: (_ for _ in ()).throw(OSError(errno.ENOSPC, "full")))
    tee = PreviewTee(p2d, "k1", "ffmpeg")
    tee.write(b"payload")
    tee.finish(True)
    assert not tee.path.exists()

    # P1-A: evicting=True blocks retain_job, focus_job, and _reuse.
    cfg = ServerConfig(cache_dir=tmp_path / "cache_p1a", samples_dir=tmp_path / "samples_p1a", allow_software_for_tests=True)
    app = create_app(cfg, auth_manager=object(), feed_service=object())
    manager: SpatialJobManager = app.state.manager
    with local_client(app):
        jdir = manager.cache.job_dir("evict_me")
        jdir.mkdir(parents=True)
        item = SpatialItem(
            id="evict_me", title="Evict", source="local", status="ready_full", stage="ready_full",
            progress=1.0, buffered_seconds=10.0, duration_seconds=10.0, seekable=True,
            width=640, height=180, fps=30.0, cover_url="", hls_url="",
            source_uri=str((tmp_path / "fake.mp4").resolve()), created_at="2026-01-01T00:00:00Z",
        )
        rec = JobRecord(item=item, metrics=JobMetrics(id="evict_me"), evicting=True)
        with manager._lock:
            manager._jobs["evict_me"] = rec
        assert manager.retain_job("evict_me", True) is None
        assert manager.focus_job("evict_me") is None
        assert manager.get_item("evict_me") is None
        assert manager.touch_media("evict_me") is None
        assert manager._reuse("local", item.source_uri, CreateJobRequest(source="local", uri=item.source_uri)) is None
        with manager._lock:
            manager._jobs.pop("evict_me", None)
        manager.cache.remove_job_cache("evict_me")

        # P2-4: HTTP direct-link job with source="local" must publish download_done=False while downloading.
        http_item = SpatialItem(
            id="http_dl", title="HTTP", source="local", status="queued", stage="downloading",
            progress=0.0, buffered_seconds=0.0, duration_seconds=60.0, seekable=False,
            width=640, height=180, fps=30.0, cover_url="", hls_url="",
            source_uri="http://127.0.0.1:8770/video.mp4", created_at="2026-01-01T00:00:00Z",
        )
        http_rec = JobRecord(item=http_item, metrics=JobMetrics(id="http_dl"), download_done=False)
        manager._publish(http_rec)
        assert http_rec.view().download_done is False

        # P2-2: Dual-thread consecutive errors (GPU ENOSPC while download active, then download ordinary error)
        # must not flash done_event=True before cleanup finishes.
        dual_dir = manager.cache.job_dir("dual_err")
        dual_dir.mkdir(parents=True)
        (dual_dir / "part.ts").write_bytes(b"123456")
        dual_rec = JobRecord(
            item=SpatialItem(
                id="dual_err", title="Dual", source="bilibili", status="buffering", stage="rendering_full",
                progress=0.2, buffered_seconds=4.0, duration_seconds=60.0, seekable=False,
                width=640, height=180, fps=30.0, cover_url="", hls_url="", created_at="2026-01-01T00:00:00Z",
            ),
            metrics=JobMetrics(id="dual_err"),
            rendering_active=True,
            download_active=True,
        )
        with manager._lock:
            manager._jobs["dual_err"] = dual_rec
        manager._worker_error(dual_rec, OSError(errno.ENOSPC, "No space left on device"), gpu=True)
        assert not dual_rec.done_event.is_set()
        assert dual_rec.cleanup_failed_artifacts is True
        dual_seen = []
        orig_dual_cleanup = manager._cleanup_failed_job_artifacts
        with monkeypatch.context() as p_dual:
            def spy_dual(r):
                dual_seen.append((r.done_event.is_set(), r.cleaning_active))
                orig_dual_cleanup(r)
            p_dual.setattr(manager, "_cleanup_failed_job_artifacts", spy_dual)
            manager._worker_error(dual_rec, RuntimeError("stream closed"), gpu=False)
        assert dual_seen == [(False, True)]
        assert dual_rec.done_event.is_set()
        assert not (dual_dir / "part.ts").exists()
        manager.delete_job("dual_err")

        # P2-3: _sweep_stale_tmps_unlocked tolerates per-path PermissionError without losing other entries.
        p_ok1 = manager.cache.cache_dir / "job.json.ok1.tmp"
        p_bad = manager.cache.cache_dir / "job.json.bad.tmp"
        p_ok2 = manager.cache.cache_dir / "job.json.ok2.tmp"
        for p in (p_ok1, p_bad, p_ok2):
            p.write_bytes(b"tmp")
        with manager._lock:
            manager._stale_tmp_paths.extend([p_ok1, p_bad, p_ok2])
        orig_jm_recycle = __import__("spatial_3d_server.job_manager", fromlist=["recycle_inside_cache"]).recycle_inside_cache
        with monkeypatch.context() as p_tmp:
            def flaky_recycle(target: Path, root: Path) -> bool:
                if target == p_bad:
                    raise PermissionError("locked")
                return orig_jm_recycle(target, root)
            p_tmp.setattr("spatial_3d_server.job_manager.recycle_inside_cache", flaky_recycle)
            manager._sweep_stale_tmps_unlocked()
        assert not p_ok1.exists() and not p_ok2.exists()
        assert p_bad in manager._stale_tmp_paths
        manager._sweep_stale_tmps_unlocked()
        assert not p_bad.exists()

        # P2-D: _run_download_for_job handles ENOSPC internally before finally sets done_event.
        djob = manager.cache.job_dir("dl_enospc")
        djob.mkdir(parents=True)
        (djob / "part.mp4").write_bytes(b"123456")
        ditem = SpatialItem(
            id="dl_enospc", title="DL", source="bilibili", status="queued", stage="downloading",
            progress=0.0, buffered_seconds=0.0, duration_seconds=60.0, seekable=False,
            width=640, height=180, fps=30.0, cover_url="", hls_url="",
            source_uri="https://www.bilibili.com/video/BV1xx411c7mD", created_at="2026-01-01T00:00:00Z",
        )
        drec = JobRecord(item=ditem, metrics=JobMetrics(id="dl_enospc"))
        class EnospcFeed:
            def download_media_adaptive(self, **kw):
                raise OSError(errno.ENOSPC, "No space left on device")
        manager.feed_service = EnospcFeed()
        observed_states = []
        orig_cleanup = manager._cleanup_failed_job_artifacts
        def spy_cleanup(r):
            observed_states.append((r.done_event.is_set(), r.cleaning_active, r.item.status))
            orig_cleanup(r)
        monkeypatch.setattr(manager, "_cleanup_failed_job_artifacts", spy_cleanup)
        with manager._lock:
            manager._jobs["dl_enospc"] = drec
        manager._run_download_for_job(drec, head_only=False)
        assert observed_states == [(False, True, "error")]
        assert drec.done_event.is_set()
        assert not (djob / "part.mp4").exists()
        manager.delete_job("dl_enospc")

