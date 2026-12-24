from __future__ import annotations

import shutil
import subprocess
from pathlib import Path

import pytest
from tests.local_client import local_client

from spatial_3d_server.app import create_app
from spatial_3d_server.config import ServerConfig
from spatial_3d_server.enhance_profile import (
    EnhanceCapabilities,
    detect_enhance_capabilities,
    resolve_enhance_plan,
)
from spatial_3d_server.enhance_worker import EnhanceSessionManager
from spatial_3d_server.gpu_profile import GpuCapabilities


def _ffmpeg_pair() -> tuple[str, str]:
    ffmpeg = shutil.which("ffmpeg")
    ffprobe = shutil.which("ffprobe")
    if not ffmpeg or not ffprobe:
        pytest.skip("ffmpeg/ffprobe unavailable")
    return ffmpeg, ffprobe


def _make_sample_mp4(ffmpeg: str, path: Path, *, width: int = 640, height: int = 360, fps: int = 30, dur: float = 2.0) -> Path:
    cmd = [
        ffmpeg, "-nostdin", "-hide_banner", "-loglevel", "error", "-y",
        "-f", "lavfi", "-i", f"testsrc2=size={width}x{height}:rate={fps}:duration={dur}",
        "-f", "lavfi", "-i", f"sine=frequency=440:sample_rate=48000:duration={dur}",
        "-c:v", "libx264", "-preset", "ultrafast", "-pix_fmt", "yuv420p",
        "-c:a", "aac", "-shortest",
        str(path),
    ]
    subprocess.run(cmd, check=True, timeout=20)
    return path


def test_decoupling_hook3_plan_respects_headset_requested_height_and_fps() -> None:
    ultra_caps = EnhanceCapabilities(
        available=True,
        gpu_tier="ultra",
        gpu_name="RTX 5090",
        max_target_height=2160,
        max_target_fps=120.0,
        supports_sr=True,
        supports_vfi=True,
        sr_backend="ffmpeg_cuda_cas",
        vfi_backend="cuda_flow_vfi",
        video_codec="hevc_nvenc",
    )

    # Quest 3 requests 1440p / 90fps
    q3 = resolve_enhance_plan(
        ultra_caps,
        src_width=1280, src_height=720, src_fps=30.0,
        sr_mode="auto", vfi_mode="ai",
        req_target_height=1440, req_target_fps=90.0,
    )
    assert q3.target_height == 1440
    assert q3.target_width == 2560
    assert q3.target_fps == 90.0

    # PICO Space Pro requests 2160p / 120fps — must NOT be hardcoded/capped to 1440p or 90fps
    pico = resolve_enhance_plan(
        ultra_caps,
        src_width=1920, src_height=1080, src_fps=30.0,
        sr_mode="auto", vfi_mode="ai",
        req_target_height=2160, req_target_fps=120.0,
    )
    assert pico.target_height == 2160
    assert pico.target_width == 3840
    assert pico.target_fps == 120.0

    # Mid-tier GPU clamps to its own measured hardware ceiling
    balanced_caps = EnhanceCapabilities(
        available=True,
        gpu_tier="balanced",
        gpu_name="RTX 4060",
        max_target_height=1440,
        max_target_fps=90.0,
        supports_sr=True,
        supports_vfi=True,
        sr_backend="ffmpeg_cuda_cas",
        vfi_backend="cuda_flow_vfi",
        video_codec="hevc_nvenc",
    )
    clamped = resolve_enhance_plan(
        balanced_caps,
        src_width=1280, src_height=720, src_fps=30.0,
        sr_mode="auto", vfi_mode="ai",
        req_target_height=2160, req_target_fps=120.0,
    )
    assert clamped.target_height == 1440
    assert clamped.target_fps == 90.0


def test_detect_enhance_capabilities_reports_unavailable_without_nvenc() -> None:
    cpu_only = GpuCapabilities(
        cuda_available=False,
        name="CPU",
        vram_gib=0.0,
        compute_capability=(0, 0),
        nvenc_hevc=False,
        nvenc_h264=False,
    )
    caps = detect_enhance_capabilities("ffmpeg", gpu_caps=cpu_only, allow_software_for_tests=False)
    assert caps.available is False
    assert caps.max_target_height == 0
    assert caps.reason != ""


def test_enhance_in_memory_short_fmp4_session_and_seek(tmp_path: Path, monkeypatch) -> None:
    ffmpeg, ffprobe = _ffmpeg_pair()
    sample = _make_sample_mp4(ffmpeg, tmp_path / "clip_360p30.mp4", width=640, height=360, fps=30, dur=2.5)

    cache_dir = tmp_path / "cache"
    models_dir = tmp_path / "models"
    cfg = ServerConfig(
        cache_dir=cache_dir,
        models_dir=models_dir,
        ffmpeg_bin=ffmpeg,
        ffprobe_bin=ffprobe,
        prewarm_gpu=False,
    )

    cpu_caps = GpuCapabilities(
        cuda_available=False,
        name="TestSW",
        vram_gib=0.0,
        compute_capability=(0, 0),
        nvenc_hevc=False,
        nvenc_h264=False,
    )
    enhancer = EnhanceSessionManager(
        ffmpeg_bin=ffmpeg,
        ffprobe_bin=ffprobe,
        models_dir=models_dir,
        allow_software_for_tests=True,
        gpu_caps=cpu_caps,
    )

    class _DummyEngine:
        gpu_name = "TestSW"
        gpu_profile_label = "Test"
        pipeline_description = "test"
        def prewarm(self): pass
        def shutdown(self): pass

    monkeypatch.setattr("spatial_3d_server.app.is_avm_path", lambda p: Path(p).resolve() == sample.resolve())

    app = create_app(config=cfg, engine=_DummyEngine(), enhance_manager=enhancer)
    with local_client(app) as client:
        # 1. Health advertises top-level enhance capabilities without breaking capabilities contract
        health = client.get("/api/spatial/health")
        assert health.status_code == 200
        enh_caps = health.json()["enhance"]
        assert enh_caps["available"] is True
        assert enh_caps["max_target_height"] == 1080
        assert enh_caps["max_target_fps"] == 60.0

        # 2. Online URLs are strictly rejected (no unwanted PC relay for Bilibili/remote streams)
        bad = client.post("/api/spatial/enhance/sessions", json={
            "uri": "https://www.bilibili.com/video/BV1xx411c7mD",
            "sr_mode": "auto",
            "vfi_mode": "off",
            "target_height": 1080,
            "target_fps": 60.0,
        })
        assert bad.status_code in (400, 403)

        # 3. Local file creates an in-memory 0.5s fMP4 session honoring headset-requested targets
        created = client.post("/api/spatial/enhance/sessions", json={
            "uri": str(sample),
            "sr_mode": "auto",
            "vfi_mode": "ai",
            "target_height": 720,
            "target_fps": 60.0,
            "start_sec": 0.0,
            "segment_seconds": 0.5,
        })
        assert created.status_code == 200, created.text
        body = created.json()
        sid = body["session_id"]
        assert body["generation"] == 1
        assert body["applied_height"] == 720
        assert body["applied_width"] == 1280
        assert body["applied_fps"] == 60.0
        assert body["stream_url"].endswith("/g1/index.m3u8")

        # Playlist + init.mp4 + seg/0.m4s served purely from memory
        m3u8 = client.get(body["stream_url"])
        assert m3u8.status_code == 200, m3u8.text
        assert '#EXT-X-MAP:URI="init.mp4"' in m3u8.text
        assert "seg/0.m4s" in m3u8.text

        init_mp4 = client.get(f"/api/spatial/enhance/sessions/{sid}/g1/init.mp4")
        assert init_mp4.status_code == 200
        assert b"ftyp" in init_mp4.content and b"moov" in init_mp4.content

        seg0 = client.get(f"/api/spatial/enhance/sessions/{sid}/g1/seg/0.m4s")
        assert seg0.status_code == 200
        assert b"moof" in seg0.content and b"mdat" in seg0.content

        # Verify zero files were written to cache_dir for this enhance stream
        assert list(cache_dir.glob(f"*{sid}*")) == []

        # 4. Fast seek bumps generation cleanly
        sought = client.post(f"/api/spatial/enhance/sessions/{sid}/seek", json={"position_sec": 1.0})
        assert sought.status_code == 200
        sbody = sought.json()
        assert sbody["generation"] == 2
        assert sbody["stream_url"].endswith("/g2/index.m3u8")

        m3u8_g2 = client.get(sbody["stream_url"])
        assert m3u8_g2.status_code == 200
        assert "#EXT-X-PLAYLIST-TYPE:VOD" in m3u8_g2.text
        assert "seg/2.m4s" in m3u8_g2.text

        # Verify seek at 1.0s (segment index 2 at 0.5s/seg) preserved exact timeline PTS (~1.0s)
        init_g2 = client.get(f"/api/spatial/enhance/sessions/{sid}/g2/init.mp4")
        seg2_g2 = client.get(f"/api/spatial/enhance/sessions/{sid}/g2/seg/2.m4s")
        assert init_g2.status_code == 200 and seg2_g2.status_code == 200
        probe_mp4 = tmp_path / "g2_probe.mp4"
        probe_mp4.write_bytes(init_g2.content + seg2_g2.content)
        pts_raw = subprocess.check_output(
            [ffprobe, "-v", "error", "-select_streams", "v:0",
             "-show_entries", "packet=pts_time", "-read_intervals", "%+#1",
             "-of", "default=nw=1:nk=1", str(probe_mp4)],
            text=True, timeout=8,
        ).strip().splitlines()[0]
        assert float(pts_raw) >= 0.95, f"Expected timeline-aligned PTS near 1.0s, got {pts_raw}"

        # 5. Delete cleans up
        deleted = client.delete(f"/api/spatial/enhance/sessions/{sid}")
        assert deleted.status_code == 200
        assert client.get(sbody["stream_url"]).status_code == 404
