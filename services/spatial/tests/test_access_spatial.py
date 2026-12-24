from pathlib import Path
import json
import socket
from unittest.mock import Mock
from urllib.parse import quote

import pytest
import requests
from fastapi.testclient import TestClient

from spatial_3d_server import bili_http
from spatial_3d_server.app import create_app
from spatial_3d_server.config import ServerConfig
from spatial_3d_server.online_feeds import CookieAuthManager, OnlineFeedService

API = "/api/spatial/"


@pytest.fixture
def app(tmp_path):
    cfg = ServerConfig(allow_software_for_tests=True, cache_dir=tmp_path / "cache", samples_dir=tmp_path / "samples")
    auth = CookieAuthManager(cfg.cache_dir)
    return create_app(cfg, auth_manager=auth, feed_service=OnlineFeedService(auth=auth, cache_dir=cfg.cache_dir))


@pytest.fixture
def remote(app, monkeypatch):
    monkeypatch.setenv("AVM_ACCESS_TOKEN", "fixture")
    return TestClient(app, client=("192.0.2.5", 1234), headers={"X-Access-Token": "fixture"})


def test_remote_clear_is_scoped_even_with_valid_token(app, remote):
    url = API + "cache/clear-unretained"
    assert remote.post(url + "?output_profile=all").status_code == 403
    preview = app.state.preview_2d_cache.path_for("dummy2d")
    preview.write_bytes(b"0" * 4096)
    for suffix in ("", "?output_profile=quest", "?output_profile=pico_space_pro"):
        result = remote.post(url + suffix).raise_for_status().json()
        assert result["ok"] and not result["removed_preview2d"] and preview.exists()


def test_every_route(app, monkeypatch):
    monkeypatch.syspath_prepend(str(Path(__file__).resolve().parents[2]))
    from access_checks import check_routes
    check_routes(app, monkeypatch, app.state.config.port)


def test_rotation(app, monkeypatch, tmp_path):
    monkeypatch.delenv("AVM_ACCESS_TOKEN", raising=False)
    monkeypatch.setenv("AVM_DATA_DIR", str(tmp_path))
    client = TestClient(app, headers={"X-Access-Token": "first"})
    for value, expected in [("first", 200), ("second", 401), ("", 401)]:
        (tmp_path / "config.json").write_text(json.dumps({"server": {"access_token": value}}))
        assert client.get("/").status_code == expected


def test_paths(app, remote, tmp_path, monkeypatch):
    source = tmp_path / "unregistered.mp4"
    source.write_bytes(b"not media")
    wrapper = "https://www.bilibili.com/api/spatial/stream2d?uri="
    wrapped = wrapper + quote(str(source))
    for uri in (str(source), source.as_uri(), r"\\unc\share\file.mp4", wrapped, wrapper + quote(wrapped)):
        for endpoint in ("jobs", "subtitles/resolve", "subtitles/transcriptions"):
            assert remote.post(API + endpoint, json={"uri": uri}).status_code == 403
        assert remote.get(API + "stream2d", params={"uri": uri}).status_code == 403
    assert remote.post(API + "auth/cookies", json={"browser": "auto"}).status_code == 400
    root = app.state.config.cache_dir / "abc"
    root.mkdir()
    (root / "clip.ts").write_bytes(b"ok")
    monkeypatch.setattr(app.state.manager, "touch_media", lambda _: root)
    assert remote.get(API + "media/abc/clip.ts").content == b"ok"
    for path in ("media/abc/", "hls2d/abc/"):
        for name in ("..%5csecret", "C%3Asecret", "%2e%2e%2fsecret", "x%3Ay"):
            assert remote.get(API + path + name).status_code in (400, 404)
    # A redirected file is denied even if its apparent name was registered.
    monkeypatch.setattr(app.state.manager, "registered_source", lambda _: True)
    real = Path.resolve
    monkeypatch.setattr(Path, "resolve", lambda p, *a, **kw:
                        source if p == root / "clip.ts" else real(p, *a, **kw))
    assert remote.get(API + "media/abc/clip.ts").status_code == 404
    assert remote.get(API + "stream2d", params={"uri": str(root / "clip.ts")}).status_code == 403


@pytest.mark.parametrize("address", ["127.0.0.1", "10.9.8.7", "169.254.169.254", "::1", "::ffff:127.0.0.1"])
def test_network_boundary(address, remote, app, monkeypatch, tmp_path):
    url = "https://i0.hdslb.com/bfs/a.mp4"
    private = "http://" + (f"[{address}]" if ":" in address else address) + "/image"
    def resolve(host, port, **kwargs):
        ip = "8.8.8.8" if host == "i0.hdslb.com" else address
        return [(socket.AF_INET, socket.SOCK_STREAM, 6, "", (ip, port))]
    monkeypatch.setattr(socket, "getaddrinfo", resolve)
    target = "https://cdn.bilivideo.com/asset"
    def redirect(request, host, port, checked, timeout):
        assert checked == "8.8.8.8" and host == "i0.hdslb.com"
        response = requests.Response()
        response.status_code = 302
        response.headers["Location"] = target
        response._content_consumed = True
        return response
    send = Mock(side_effect=redirect)
    monkeypatch.setattr(bili_http, "_send", send)
    def reject(link):
        assert remote.get(API + "proxy/image", params={"url": link}).status_code == 403
        with pytest.raises(bili_http.BlockedURL):
            app.state.feeds.download_media_adaptive("local", link, tmp_path)
    for target in (private, "https://cdn.bilivideo.com/asset", "https://hdslb.com.outside.test/a"):
        assert remote.post(API + "jobs", json={"uri": target}).status_code == 403
        reject(target)
        before = send.call_count
        reject(url)
        assert send.call_count == before + 2
