from __future__ import annotations

import asyncio
import json
import subprocess
import threading
from dataclasses import replace
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path
from types import SimpleNamespace
from unittest.mock import Mock
from urllib.parse import urlsplit

import pytest
from local_client import local_client

from spatial_3d_server.app import _fetch_bytes, create_app
from spatial_3d_server.bilibili_media import BiliTrackExpired, BilibiliMedia, _open_bili_track
from spatial_3d_server.config import ServerConfig
from spatial_3d_server.hls2d import (
    Hls2DSession,
    Hls2DSessionStore,
    Preview2DCache,
    parse_quality_height,
    patch_fmp4_moov_duration,
    probe_mp4_sidx_segments,
)
from spatial_3d_server.media_streams import MediaRead, MediaRouteError
from spatial_3d_server.sources import unwrap_spatial_stream_uri
from spatial_3d_server.online_feeds import CookieAuthManager, OnlineFeedService


@pytest.fixture(scope="module")
def sidx_tracks(tmp_path_factory):
    root = tmp_path_factory.mktemp("sidx_tracks")
    video_m4s = root / "video.m4s"
    audio_m4s = root / "audio.m4s"
    subprocess.run(
        [
            "ffmpeg", "-v", "error", "-y",
            "-f", "lavfi", "-i", "testsrc2=s=320x180:d=4:r=24",
            "-c:v", "libx264", "-g", "24", "-keyint_min", "24", "-sc_threshold", "0",
            "-movflags", "+frag_keyframe+empty_moov+default_base_moof+global_sidx",
            "-f", "mp4", str(video_m4s),
        ],
        check=True,
    )
    subprocess.run(
        [
            "ffmpeg", "-v", "error", "-y",
            "-f", "lavfi", "-i", "sine=d=4",
            "-c:a", "aac",
            "-movflags", "+frag_keyframe+empty_moov+default_base_moof+global_sidx",
            "-f", "mp4", str(audio_m4s),
        ],
        check=True,
    )
    return root


@pytest.fixture
def cdn_errors():
    return {}


@pytest.fixture
def local_dash_cdn(sidx_tracks, cdn_errors, monkeypatch):
    class Handler(BaseHTTPRequestHandler):
        def do_GET(self):
            if self.path in cdn_errors:
                self.send_error(cdn_errors[self.path])
                return
            path = urlsplit(self.path).path
            mapping = {
                "/video.m4s": (sidx_tracks / "video.m4s", "video/mp4"),
                "/audio.m4s": (sidx_tracks / "audio.m4s", "audio/mp4"),
            }
            if path not in mapping:
                self.send_error(404)
                return
            fpath, mime = mapping[path]
            payload = fpath.read_bytes()
            status, content_range = 200, None
            rng = self.headers.get("Range", "")
            if rng.startswith("bytes="):
                first, last = rng[6:].split("-", 1)
                start = int(first)
                end = min(int(last) if last else len(payload) - 1, len(payload) - 1)
                if start >= len(payload):
                    self.send_error(416)
                    return
                content_range = f"bytes {start}-{end}/{len(payload)}"
                payload, status = payload[start : end + 1], 206
            self.send_response(status)
            if content_range:
                self.send_header("Content-Range", content_range)
            self.send_header("Content-Type", mime)
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)

        def log_message(self, *args):
            pass

    server = ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    from local_client import synthetic_cdn
    origin = synthetic_cdn(monkeypatch, server)
    yield origin
    server.shutdown()
    server.server_close()
    thread.join()


def test_parse_quality_height_aliases() -> None:
    assert parse_quality_height("4k") == 2160
    assert parse_quality_height("2160p") == 2160
    assert parse_quality_height("2K") == 1440
    assert parse_quality_height("1080p") == 1080
    assert parse_quality_height("720p") == 720
    assert parse_quality_height("auto") is None
    assert parse_quality_height("1080p", max_height=1440) == 1440


@pytest.mark.parametrize(("status", "content_range"), [
    (200, ""), (200, "bytes 10-19/100"), (206, ""), (206, "bytes 0-9/100"),
    (206, "bytes 10-29/100"), (206, "bytes 10-19/15"),
])
def test_bad_index_range_is_closed_before_reading(monkeypatch, status, content_range):
    response = Mock(status_code=status, is_redirect=False, headers={"Content-Range": content_range})
    monkeypatch.setattr("spatial_3d_server.bili_http.get", Mock(return_value=response))
    with pytest.raises(MediaRouteError):
        _open_bili_track(["https://cdn.bilivideo.com/video"], {}, "bytes=10-19")
    response.iter_content.assert_not_called()
    response.close.assert_called_once()

    media = MediaRead(status, response.headers, Mock(), Mock())
    monkeypatch.setattr("spatial_3d_server.app._open_bili_track", Mock(return_value=media))
    with pytest.raises(MediaRouteError):
        _fetch_bytes(["video"], {}, 10, 19)
    media.close.assert_called_once()


def test_index_probe_bounds_actual_bytes_and_closes_at_the_limit(monkeypatch):
    def chunks():
        yield b"abc"
        yield b"defg"
        pytest.fail("probe read past the declared end")

    media = MediaRead(206, {"Content-Range": "bytes 10-16/17"}, chunks(), Mock())
    open_track = Mock(return_value=media)
    monkeypatch.setattr("spatial_3d_server.app._open_bili_track", open_track)
    with pytest.raises(MediaRouteError):
        _fetch_bytes(["video"], {}, 0, 1024 * 1024)
    open_track.assert_not_called()
    assert _fetch_bytes(["video"], {}, 10, 19) == b"abcdefg"
    media.close.assert_called_once()
    for body in ([b"abc", b"x" * 100], [b"abc"]):
        media.body = iter(body)
        media.close = Mock()
        with pytest.raises(MediaRouteError):
            _fetch_bytes(["video"], {}, 10, 19)
        media.close.assert_called_once()


def test_separate_audio_requires_an_index_and_codecs_follow_the_playlist(tmp_path, sidx_tracks, monkeypatch):
    video = (sidx_tracks / "video.m4s").read_bytes()
    plan = {"source": "bilibili", "video_urls": ["video"], "audio_urls": ["audio"],
            "video_codecs": "avc1", "audio_codecs": "mp4a.40.2"}
    monkeypatch.setattr("spatial_3d_server.app._fetch_bytes",
                        lambda urls, headers, start, end: (video if urls == ["video"] else b"no index")[start:end + 1])
    cfg = ServerConfig(allow_software_for_tests=True, cache_dir=tmp_path / "cache", samples_dir=tmp_path / "samples")
    feeds = SimpleNamespace(resolve_2d_hls_tracks=lambda **kwargs: plan)
    with local_client(create_app(cfg, auth_manager=object(), feed_service=feeds)) as client:
        url = "/api/spatial/stream2d.m3u8?uri=BV1GJ411x7h7"
        rejected = client.get(url)
        assert rejected.status_code == 502 and "音频" in rejected.json()["detail"]
        plan["audio_urls"] = []
        playlist = client.get(url)
        assert playlist.status_code == 200 and 'CODECS="avc1"' in playlist.text
        assert "mp4a" not in playlist.text and "TYPE=AUDIO" not in playlist.text

        # A different representation needs a new playlist. Never serve new bytes at old offsets.
        old_video = playlist.text.splitlines()[-1].replace("video.m3u8", "video.m4s")
        plan["audio_urls"] = ["audio"]
        audio = (sidx_tracks / "audio.m4s").read_bytes()
        monkeypatch.setattr("spatial_3d_server.app._fetch_bytes",
                            lambda urls, headers, start, end: (video if urls == ["video"] else audio)[start:end + 1])
        monkeypatch.setattr("spatial_3d_server.app._open_bili_track", Mock(side_effect=BiliTrackExpired("expired")))
        assert client.get(old_video, headers={"Range": "bytes=1-2"}).status_code == 502
        reopened = client.get(url)
        assert reopened.status_code == 200 and "TYPE=AUDIO" in reopened.text
        assert reopened.text.splitlines()[-1] != playlist.text.splitlines()[-1]


def test_cookie_status_and_uri_unwrap_run_off_event_loop(tmp_path, monkeypatch):
    calls = []

    def in_worker(fn):
        def checked(*args, **kwargs):
            with pytest.raises(RuntimeError, match="no running event loop"):
                asyncio.get_running_loop()
            calls.append(fn.__name__)
            return fn(*args, **kwargs)
        return checked

    def get_status():
        return {"bilibili": {"logged_in": False}}

    monkeypatch.setattr("spatial_3d_server.app.unwrap_spatial_stream_uri", in_worker(unwrap_spatial_stream_uri))
    auth = SimpleNamespace(get_status=in_worker(get_status), import_cookies_txt=lambda **kwargs: {})
    feeds = SimpleNamespace(list_2d_qualities=lambda **kw: {"qualities": []},
                            resolve_2d_hls_tracks=lambda **kw: {"source": "bilibili", "video_urls": []})
    cfg = ServerConfig(allow_software_for_tests=True, cache_dir=tmp_path / "cache", samples_dir=tmp_path / "samples")
    with local_client(create_app(cfg, auth_manager=auth, feed_service=feeds)) as client:
        assert client.post("/api/spatial/auth/cookies", json={}).status_code == 400
        assert client.post("/api/spatial/auth/cookies", json={"source": "bilibili", "cookies_txt": "test"}).status_code == 200
        assert client.get("/api/spatial/stream2d/qualities?uri=BV1GJ411x7h7").status_code == 200
        assert client.get("/api/spatial/stream2d.m3u8?uri=BV1GJ411x7h7").status_code == 502
    assert calls == ["get_status", "unwrap_spatial_stream_uri", "unwrap_spatial_stream_uri"]


def test_patch_fmp4_moov_duration_and_sidx_probe(sidx_tracks, tmp_path: Path) -> None:
    raw_v = (sidx_tracks / "video.m4s").read_bytes()
    # Probe sidx automatically without SegmentBase hints
    probed = probe_mp4_sidx_segments(lambda s, e: raw_v[s : e + 1])
    assert probed is not None
    (init_start, init_len), segs = probed
    assert init_start == 0 and init_len > 64
    assert len(segs) >= 1
    assert sum(dur for _, _, dur in segs) == pytest.approx(4.0, abs=0.5)

    # Patch mvhd/mehd duration on a live empty_moov fMP4 chunk
    patched = patch_fmp4_moov_duration(raw_v[:65536], 123.5) + raw_v[65536:]
    out = tmp_path / "patched.mp4"
    out.write_bytes(patched)
    probe = json.loads(
        subprocess.check_output(
            ["ffprobe", "-v", "error", "-show_entries", "format=duration", "-of", "json", str(out)],
            text=True,
        )
    )
    # ffprobe sees either actual sample duration or patched mvhd/mehd duration without corruption
    assert float(probe["format"]["duration"]) > 3.5


def test_bilibili_2d_prefers_1080p_dash_and_caches_seekable_mp4(local_dash_cdn, tmp_path: Path, monkeypatch) -> None:
    media = BilibiliMedia("ffmpeg", "ffprobe")
    cache = Preview2DCache(tmp_path)
    monkeypatch.setattr(media, "ensure_cookies", lambda c=None: {"SESSDATA": "logged_in", "buvid3": "b3"})
    monkeypatch.setattr(
        media,
        "resolve_video_info",
        lambda uri, page=1, user_cookies=None: {
            "bvid": "BV1GJ411x7h7",
            "aid": 1,
            "cid": 1001,
            "title": "Bili 1080P Test",
            "duration": 4.0,
            "canonical_uri": "https://www.bilibili.com/video/BV1GJ411x7h7",
        },
    )

    def fake_playurl(bvid, cid, cookies, *, dash):
        if not dash:
            return {"quality": 64, "durl": [{"url": f"{local_dash_cdn}/video.m4s", "size": 50000}]}
        return {
            "dash": {
                "duration": 4,
                "video": [
                    {"id": 80, "width": 1920, "height": 1080, "codecid": 7, "codecs": "avc1.640028", "frameRate": "30", "bandwidth": 2000000, "baseUrl": f"{local_dash_cdn}/video.m4s"},
                    {"id": 64, "width": 1280, "height": 720, "codecid": 7, "codecs": "avc1.64001f", "frameRate": "30", "bandwidth": 1000000, "baseUrl": f"{local_dash_cdn}/video.m4s"},
                ],
                "audio": [
                    {"id": 30280, "codecs": "mp4a.40.2", "bandwidth": 128000, "baseUrl": f"{local_dash_cdn}/audio.m4s"},
                ],
            }
        }

    monkeypatch.setattr(media, "_fetch_playurl", fake_playurl)

    q_info = media.list_qualities("https://www.bilibili.com/video/BV1GJ411x7h7")
    assert [q["id"] for q in q_info["qualities"]] == ["1080p", "720p"]
    assert q_info["default_quality"] == "1080p"

    res = media.preview("https://www.bilibili.com/video/BV1GJ411x7h7", preview_cache=cache)
    assert res["quality_height"] == 1080
    assert res.get("cached_path") is not None and Path(res["cached_path"]).is_file()


@pytest.mark.parametrize(("expired_status", "asset"), [(403, "video"), (410, "audio"), (404, "video")])
def test_app_qualities_and_hls2d_endpoints(local_dash_cdn, cdn_errors, sidx_tracks, tmp_path: Path,
                                         monkeypatch, expired_status, asset) -> None:
    cfg = ServerConfig(allow_software_for_tests=True, cache_dir=tmp_path / "cache", samples_dir=tmp_path / "samples")
    auth = CookieAuthManager(cfg.cache_dir)
    feeds = OnlineFeedService(auth=auth, cache_dir=cfg.cache_dir, ffmpeg_bin=cfg.ffmpeg_bin, ffprobe_bin=cfg.ffprobe_bin)

    monkeypatch.setattr(feeds.bilibili, "ensure_cookies", lambda c=None: {"SESSDATA": "logged_in", "buvid3": "b3"})
    monkeypatch.setattr(
        feeds.bilibili,
        "resolve_video_info",
        lambda uri, page=1, user_cookies=None: {
            "bvid": "BV1GJ411x7h7",
            "aid": 1,
            "cid": 1001,
            "title": "HLS2D Test",
            "duration": 4.0,
            "canonical_uri": "https://www.bilibili.com/video/BV1GJ411x7h7",
        },
    )
    playurl_calls = []

    def playurl(bvid, cid, cookies, *, dash):
        playurl_calls.append((bvid, cid))
        signature = len(playurl_calls)
        return {
            "dash": {
                "duration": 4,
                "video": [
                    {"id": 80, "width": 1920, "height": 1080, "codecid": 7, "codecs": "avc1.640028", "frameRate": "30", "bandwidth": 2000000, "baseUrl": f"{local_dash_cdn}/video.m4s?sig={signature}"},
                    {"id": 64, "width": 1280, "height": 720, "codecid": 7, "codecs": "avc1.64001f", "frameRate": "30", "bandwidth": 1000000, "baseUrl": f"{local_dash_cdn}/video.m4s?sig={signature}"},
                ],
                "audio": [
                    {"id": 30280, "codecs": "mp4a.40.2", "bandwidth": 128000, "baseUrl": f"{local_dash_cdn}/audio.m4s?sig={signature}"},
                ],
            }
        }

    monkeypatch.setattr(feeds.bilibili, "_fetch_playurl", playurl)

    app = create_app(config=cfg, auth_manager=auth, feed_service=feeds)
    with local_client(app) as client:
        qr = client.get("/api/spatial/stream2d/qualities", params={"source": "bilibili", "uri": "BV1GJ411x7h7"})
        assert qr.status_code == 200
        q_body = qr.json()
        assert [x["id"] for x in q_body["qualities"]] == ["1080p", "720p"]
        assert "max_height=1080" in q_body["qualities"][0]["stream_url"]
        assert "/api/spatial/stream2d.m3u8" in q_body["qualities"][0]["hls_url"]

        master = client.get(q_body["qualities"][0]["hls_url"])
        assert master.status_code == 200
        assert "#EXT-X-VERSION:7" in master.text
        assert "#EXT-X-MEDIA:TYPE=AUDIO" in master.text
        assert master.headers["x-spatial-quality-height"] == "1080"

        v_uri = [line.strip() for line in master.text.splitlines() if line.strip().endswith("/video.m3u8")][0]
        v_pl = client.get(v_uri)
        assert v_pl.status_code == 200
        assert "#EXT-X-MAP:" in v_pl.text
        assert "#EXT-X-BYTERANGE:" in v_pl.text
        assert "#EXT-X-ENDLIST" in v_pl.text

        seg_uri = v_uri.replace("/video.m3u8", "/video.m4s")
        seg_resp = client.get(seg_uri, headers={"Range": "bytes=0-127"})
        assert seg_resp.status_code == 206
        assert len(seg_resp.content) == 128

        # Expire both tracks while the 240s playurl cache is still warm.
        for track in ("video", "audio"):
            cdn_errors[f"/{track}.m4s?sig=1"] = expired_status
        for track in (asset, "audio" if asset == "video" else "video"):
            path = v_uri.replace("video.m3u8", f"{track}.m4s")
            segment = client.get(path, headers={"Range": "bytes=79-150"})
            assert segment.status_code == 206
            assert segment.content == (sidx_tracks / f"{track}.m4s").read_bytes()[79:151]
        assert len(playurl_calls) == 2
        assert client.get(q_body["qualities"][0]["hls_url"]).text == master.text

        for sig in (2, 3):
            cdn_errors[f"/video.m4s?sig={sig}"] = expired_status
        assert client.get(seg_uri, headers={"Range": "bytes=79-150"}).status_code == 502
        assert len(playurl_calls) == 3

        # Clear unretained should also reclaim 2D preview cache & active HLS2D sessions
        dummy_2d = app.state.preview_2d_cache.path_for("dummy2d")
        dummy_2d.write_bytes(b"0" * 4096)
        cleared = client.post("/api/spatial/cache/clear-unretained")
        assert cleared.status_code == 200
        c_body = cleared.json()
        assert c_body["ok"] is True
        assert c_body["removed_preview2d_count"] >= 1
        assert not dummy_2d.exists()


def test_preview2d_cache_eviction_ttl_and_staging_cleanup(tmp_path: Path) -> None:
    import os
    import time
    from spatial_3d_server.cache_manager import CacheManager
    from spatial_3d_server.online_feeds import _strip_html_tags, detect_projection

    # HTML entity unescape + projection detection for Bilibili titles
    assert _strip_html_tags("<em>Tom &amp; Jerry</em> &quot;VR180&quot;") == 'Tom & Jerry "VR180"'
    assert detect_projection("【VR180】极光 8K 演示") == "VR180"
    assert detect_projection("360度 全景环游") == "VR360"
    assert detect_projection("普通日常 vlog") == "flat"

    # Orphaned staging dir cleanup & expired mp4 TTL eviction
    cache = Preview2DCache(tmp_path, max_bytes=128 * 1024 * 1024, ttl_seconds=60.0, staging_ttl_seconds=30.0)
    stale_stage = cache.root / ".bilibili-stale-test"
    stale_stage.mkdir()
    (stale_stage / "video.m4s").write_bytes(b"x" * 2048)
    old_ts = time.time() - 3600
    os.utime(stale_stage, (old_ts, old_ts))

    expired_mp4 = cache.path_for("expired")
    expired_mp4.write_bytes(b"a" * 4096)
    os.utime(expired_mp4, (old_ts, old_ts))

    fresh_mp4 = cache.path_for("fresh")
    fresh_mp4.write_bytes(b"b" * 4096)

    evicted = cache.enforce_quota(keep=fresh_mp4)
    assert evicted >= 2
    assert not stale_stage.exists()
    assert not expired_mp4.exists()
    assert fresh_mp4.exists()

    # CacheManager.enforce_quota must reclaim _preview2d before failing 3D jobs
    cm = CacheManager(tmp_path, max_cache_bytes=64 * 1024 * 1024)
    cm.max_cache_bytes = 6000
    assert cm.enforce_quota([], reserve_bytes=3000) == []
    assert not fresh_mp4.exists()


def test_hls_sessions_renew_on_access_and_evict_idle_or_least_recent(monkeypatch):
    now = 0
    monkeypatch.setattr("spatial_3d_server.hls2d.time", SimpleNamespace(monotonic=lambda: now))
    store = Hls2DSessionStore(ttl_seconds=900, max_sessions=2, max_age_seconds=3600)
    sess = Hls2DSession(
        sid="s1", source="bilibili", uri="BV1", height=1080, label="1080P", codec="h264",
        master_m3u8="", video_m3u8="", audio_m3u8=None, video_urls=[], audio_urls=[], headers={},
        created_at=now,
    )
    store.put(("bilibili", "BV1", 1080), sess)
    for now in range(600, 4801, 600):
        assert store.get("s1") is sess and sess.last_access_at == now
    store.put(("bilibili", "BV2", 1080), replace(sess, sid="s2"))
    now += 1
    assert store.get_by_key("bilibili", "BV1", 1080) is sess
    now += 1
    store.put(("bilibili", "BV3", 1080), replace(sess, sid="s3"))
    assert store.get("s2") is None and store.get_by_key("bilibili", "BV2", 1080) is None
    assert store.get("s1") is sess
    now += 901
    assert store.get("s1") is None and store.get_by_key("bilibili", "BV1", 1080) is None


def test_hls_encoder_copy_audio_avoids_aac_priming_offset(tmp_path: Path) -> None:
    from spatial_3d_server.config import ServerConfig
    from spatial_3d_server.pipeline.hls_writer import ProgressiveHlsEncoder

    cfg = ServerConfig(allow_software_for_tests=True, cache_dir=tmp_path)
    src = tmp_path / "src.mp4"
    src.write_bytes(b"")
    enc_copy = ProgressiveHlsEncoder(
        config=cfg, output_dir=tmp_path / "out_copy", width=320, height=180,
        fps=30.0, fps_rational="30/1", source_audio_path=src, has_audio=True, copy_audio=True,
    )
    cmd_copy = enc_copy._build_command()
    assert "-c:a" in cmd_copy
    assert cmd_copy[cmd_copy.index("-c:a") + 1] == "copy"
    assert "-avoid_negative_ts" in cmd_copy

    enc_aac = ProgressiveHlsEncoder(
        config=cfg, output_dir=tmp_path / "out_aac", width=320, height=180,
        fps=30.0, fps_rational="30/1", source_audio_path=src, has_audio=True, copy_audio=False,
    )
    cmd_aac = enc_aac._build_command()
    assert cmd_aac[cmd_aac.index("-c:a") + 1] == "aac"
    assert "-avoid_negative_ts" in cmd_aac


def test_proxy_image_transcodes_webp_and_never_caches_fallback(tmp_path: Path, monkeypatch) -> None:
    import io
    from PIL import Image
    from spatial_3d_server.online_feeds import CookieAuthManager, OnlineFeedService
    import spatial_3d_server.online_feeds as feeds_mod

    auth = CookieAuthManager(cache_dir=tmp_path)
    svc = OnlineFeedService(auth=auth, cache_dir=tmp_path)

    webp_buf = io.BytesIO()
    Image.new("RGB", (64, 36), (30, 120, 210)).save(webp_buf, format="WEBP")
    webp_bytes = webp_buf.getvalue()
    assert webp_bytes[:4] == b"RIFF" and webp_bytes[8:12] == b"WEBP"

    class _FakeResp:
        def __init__(self, status_code: int, content: bytes, ct: str) -> None:
            self.status_code = status_code
            self.content = content
            self.headers = {"Content-Type": ct}

    calls: list[float] = []

    def _fake_get(url, headers=None, proxies=None, timeout=None):
        calls.append(float(timeout or 0))
        if "fail-cover" in url:
            raise feeds_mod.requests.Timeout("timeout")
        return _FakeResp(200, webp_bytes, "image/webp")

    monkeypatch.setattr(feeds_mod.bili_http, "get", _fake_get)

    out_bytes, out_ct = svc.proxy_image("https://i0.hdslb.com/bfs/abc12345678/hq720.jpg?sqp=1", source="bilibili")
    assert out_ct == "image/jpeg"
    assert out_bytes[:3] == b"\xff\xd8\xff"
    assert calls and calls[0] >= 8.0
    cached_files = list(svc.img_cache_dir.glob("*.jpg"))
    assert len(cached_files) == 1
    assert cached_files[0].read_bytes()[:3] == b"\xff\xd8\xff"

    # Transient failure must return fallback JPEG in memory WITHOUT writing to img_proxy cache
    fb_bytes, fb_ct = svc.proxy_image("https://i0.hdslb.com/bfs/fail-cover/hq720.jpg", source="bilibili")
    assert fb_ct == "image/jpeg"
    assert fb_bytes[:3] == b"\xff\xd8\xff"
    assert len(list(svc.img_cache_dir.glob("*.jpg"))) == 1


@pytest.mark.parametrize("profile", ["quest", "pico_space_pro"])
def test_stream2d_uses_local_source_full_when_quality_satisfied(tmp_path: Path, profile: str) -> None:
    from local_client import local_client
    from spatial_3d_server.app import create_app
    from spatial_3d_server.config import ServerConfig
    from spatial_3d_server.models import JobMetrics, SpatialItem
    from spatial_3d_server.online_feeds import CookieAuthManager

    cfg = ServerConfig(allow_software_for_tests=True, cache_dir=tmp_path)
    auth = CookieAuthManager(cache_dir=tmp_path)

    class _NoRemoteFeeds:
        def resolve_2d_stream_info(self, **kwargs):
            raise AssertionError("Should serve cached local source_full.mp4 instead of remote stream")

    app = create_app(config=cfg, auth_manager=auth, feed_service=_NoRemoteFeeds())
    with local_client(app) as client:
        mgr = app.state.manager
        jdir = mgr.cache.job_dir("bili0001")
        jdir.mkdir(parents=True, exist_ok=True)
        mp4 = jdir / "source_full.mp4"
        mp4.write_bytes(b"ftypmp42" + b"X" * 2048)

        from spatial_3d_server.job_manager import JobRecord
        item = SpatialItem(
            id="bili0001",
            title="Cached Bilibili 3D",
            library_id=mgr._library_id(),
            output_profile=profile,
            source="bilibili",
            source_uri="https://www.bilibili.com/video/BV1GJ411x7h7",
            status="ready_full",
            stage="ready_full",
            progress=1.0,
            buffered_seconds=60.0,
            duration_seconds=60.0,
            seekable=True,
            stereo_mode="sbs",
            width=3840,
            height=1080,
            fps=30.0,
            cover_url="",
            created_at="2026-12-04T00:00:00Z",
            hls_url="/api/spatial/media/bili0001/index.m3u8",
        )
        mgr._jobs["bili0001"] = JobRecord(item=item, metrics=JobMetrics(id="bili0001"))

        params = {"source": "bilibili", "uri": "https://www.bilibili.com/video/BV1GJ411x7h7?spm=1", "quality": "1080p"}
        if profile != "quest":
            assert client.get("/api/spatial/stream2d", params=params).status_code == 404
            params["output_profile"] = profile
        resp = client.get("/api/spatial/stream2d", params=params)
        assert resp.status_code == 200
        assert resp.content.startswith(b"ftypmp42")
        assert resp.headers.get("x-spatial-quality-height") == "1080"

        # New YouTube feed and job creation must be rejected cleanly after YT removal
        assert client.get("/api/spatial/feeds", params={"source": "youtube"}).status_code == 400
        assert client.post(
            "/api/spatial/jobs",
            json={"source": "youtube", "uri": "https://www.youtube.com/watch?v=dQw4w9WgXcQ"},
        ).status_code == 403


def _make_fragmented_mp4(tmp_path: Path) -> bytes:
    out = tmp_path / "frag.mp4"
    subprocess.run(
        ["ffmpeg", "-nostdin", "-v", "error", "-y",
         "-f", "lavfi", "-i", "testsrc=size=320x180:rate=25:duration=3",
         "-f", "lavfi", "-i", "sine=frequency=440:duration=3",
         "-c:v", "libx264", "-preset", "ultrafast", "-c:a", "aac", "-shortest",
         "-movflags", "+frag_keyframe+empty_moov+default_base_moof", "-f", "mp4", str(out)],
        check=True,
    )
    return out.read_bytes()


def _wait_for(pred, timeout: float = 20.0) -> bool:
    import time as _t

    deadline = _t.monotonic() + timeout
    while _t.monotonic() < deadline:
        if pred():
            return True
        _t.sleep(0.05)
    return pred()


def test_preview_tee_promotes_complete_live_stream_into_seekable_cache(tmp_path: Path) -> None:
    data = _make_fragmented_mp4(tmp_path)
    cache = Preview2DCache(tmp_path / "c")
    key = cache.key_for("bilibili", "https://www.bilibili.com/video/BV1tee000001", None)
    tee = cache.open_tee(key, "ffmpeg")
    assert tee is not None
    for i in range(0, len(data), 7000):
        tee.write(data[i:i + 7000])
    tee.finish(True)
    assert _wait_for(lambda: cache.has_entry(key))
    dest = cache.path_for(key)
    head = dest.read_bytes()[:4096]
    assert b"moov" in head  # +faststart: index up front -> instant start + Range seeking
    assert cache.get_existing("bilibili", "https://www.bilibili.com/video/BV1tee000001", None) == dest
    assert _wait_for(lambda: not list(cache.root.glob(".tee-*")))
    # Re-opening a cached key never starts a second tee.
    assert cache.open_tee(key, "ffmpeg") is None


def test_preview_tee_discards_partial_stream(tmp_path: Path) -> None:
    data = _make_fragmented_mp4(tmp_path)
    cache = Preview2DCache(tmp_path / "c")
    key = cache.key_for("bilibili", "https://www.bilibili.com/video/BVpartial", None)
    tee = cache.open_tee(key, "ffmpeg")
    tee.write(data[: len(data) // 2])
    tee.finish(False)
    tee.finish(True)  # idempotent: first outcome wins
    assert not cache.has_entry(key)
    assert _wait_for(lambda: not list(cache.root.glob(".tee-*")))
