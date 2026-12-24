"""Exercise both folder lists through ASGI with a disposable library."""
import copy
import io
import os
import subprocess
import threading
import time
from pathlib import Path

import pytest
from PIL import Image
from fastapi.testclient import TestClient

from app import config, db, main, scanner, scraper
from app.jobs import SCAN, SCRAPE


PC = "/api/desktop/folders"
AVM = "/api/desktop/library-folders"
BROWSE = "/api/quest/folders"


@pytest.fixture
def clients(monkeypatch, tmp_path):
    monkeypatch.delenv("AVM_READ_ONLY", raising=False)
    monkeypatch.setenv("AVM_ACCESS_TOKEN", "folder-fixture")
    for key in ("DATA_DIR", "COVER_DIR", "AVATAR_DIR", "FANART_DIR", "REMUX_DIR"):
        monkeypatch.setattr(config, key, tmp_path / key)
    monkeypatch.setattr(config, "CONFIG_PATH", tmp_path / "avm-config.json")
    monkeypatch.setattr(config, "DB_PATH", tmp_path / "library.db")
    monkeypatch.setattr(db, "DB_PATH", config.DB_PATH)
    monkeypatch.setattr(db, "_INITIALIZED", False)
    monkeypatch.setattr(db, "_LIBRARY_ID", "")
    monkeypatch.setattr(config, "_CACHE", copy.deepcopy(config.DEFAULT_CONFIG))
    monkeypatch.setattr(scanner, "import_local_nfo_after_scan", lambda cb: 0)
    monkeypatch.setattr(scanner, "batch_local_covers", lambda cb: None)
    SCAN.reset()
    SCRAPE.reset()
    # A failed opt-in test must never contact a real metadata source.
    monkeypatch.setattr(scraper, "build_providers", lambda cfg: [])
    local = TestClient(main.app, base_url=f"http://127.0.0.1:{main._port()}", client=("127.0.0.1", 2222))
    remote = TestClient(main.app, headers={"X-Access-Token": os.environ["AVM_ACCESS_TOKEN"]}, client=("192.0.2.2", 2222))
    yield local, remote
    local.close()
    remote.close()
    wait_scan()
    wait_scrape()
    SCAN.reset()
    SCRAPE.reset()


def wait_scan():
    until = time.monotonic() + 10
    while SCAN.running and time.monotonic() < until:
        time.sleep(.01)
    assert not SCAN.running


def wait_scrape():
    until = time.monotonic() + 10
    while SCRAPE.running and time.monotonic() < until:
        time.sleep(.01)
    assert not SCRAPE.running


def replace(local, endpoint, paths, **extra):
    state = local.get(endpoint).raise_for_status().json()
    return local.put(endpoint, json={"library_id": state["library_id"], "previous": state["paths"],
                                      "paths": list(map(str, paths)), **extra})


def listing(remote, node=None, **params):
    if node:
        params["folder_id"] = node["folder_id"]
    return remote.get(BROWSE, params=params).raise_for_status().json()


def play(remote, item):
    return remote.post("/api/quest/folder-playback/" + str(item["file_id"]),
                       json={"file_id": item["file_id"]}).raise_for_status().json()


def test_photo_grants_and_orientation(clients, tmp_path):
    local, remote = clients
    manage, browse = "/api/desktop/photo-folders", "/api/quest/photo-folders"
    root = tmp_path / "共享"
    album = root / "相册"
    album.mkdir(parents=True)
    image = album / "2.JPG"
    exif = Image.Exif()
    exif[274] = 6
    Image.new("RGB", (900, 600), "blue").save(image, exif=exif)
    (album / "10.png").write_bytes(b"invalid")
    (album / ".hidden.jpg").write_bytes(b"hidden")
    (album / "video.mp4").write_bytes(b"video")
    assert remote.get(manage).status_code == 403
    replace(local, PC, [root]).raise_for_status()
    assert not remote.get(browse).json()["entries"]
    replace(local, manage, [root]).raise_for_status()
    page = remote.get(browse).json()
    for name in ("共享", "相册"):
        node, = page["entries"]
        assert node["name"] == name
        assert remote.get(BROWSE, params={"folder_id": node["folder_id"]}).status_code == 404
        page = remote.get(browse, params={"folder_id": node["folder_id"]}).json()
    first, bad = page["entries"]
    assert first["kind"] == "photo" and first["name"] == "2.JPG" and "movie_id" not in first
    params = {"library": page["library_id"]}
    url = "/api/quest/photos/" + str(first["photo_id"])
    assert remote.get(url, params={"library": "other"}).status_code == 404
    for thumb, size in [(False, (600, 900)), (True, (213, 320))]:
        r = remote.get(url, params=dict(params, thumb=thumb)).raise_for_status()
        with Image.open(io.BytesIO(r.content)) as result:
            assert result.size == size and not result.getexif()
    r = remote.get(url, params=dict(params, max_edge=450)).raise_for_status()
    assert Image.open(io.BytesIO(r.content)).size == (300, 450)
    assert remote.get(url, params=dict(params, max_edge=8193)).status_code == 422
    assert remote.get("/api/quest/photos/" + str(bad["photo_id"]), params=params).status_code == 422
    image.write_bytes(b"changed")
    assert remote.get(url, params=params).status_code == 404
    replace(local, manage, []).raise_for_status()
    assert remote.get("/api/quest/photos/" + str(bad["photo_id"]), params=params).status_code == 404
    assert image.exists() and listing(remote)["total"] == 1


def test_browse_multi_root_without_mixing_library_or_history(clients, tmp_path):
    local, remote = clients
    first, second = tmp_path/"left"/"Shared", tmp_path/"right"/"Shared"
    child = first/"季 1"
    child.mkdir(parents=True)
    second.mkdir(parents=True)
    for name in ("10.mp4", "2.mp4", "cover.jpg", ".hidden.mp4", "private.nfo", "unsafe.strm"):
        (child/name).write_bytes(b"abcdef")
    (second/"2.mp4").write_bytes(b"xyz")
    with db.db() as conn:
        conn.execute("INSERT INTO movies(id,key,title) VALUES (1,'private','Private title')")
        conn.execute("INSERT INTO movie_files(movie_id,path,filename) VALUES (1,?,?)",
                     (str(tmp_path/"private.mkv"), "private.mkv"))
    assert listing(remote)["entries"] == []
    saved = replace(local, PC, [first, second, first]).raise_for_status().json()
    assert not saved["scanning"] and not saved["started"] and len(saved["paths"]) == 2
    assert config.roots_to_scan() == []
    root = listing(remote)
    assert root["library_id"] == db.library_id() and root["total"] == 2
    assert str(tmp_path) not in str(root)
    a, b = root["entries"]
    assert a["name"] != b["name"] and a["folder_id"] != b["folder_id"]
    sub, = listing(remote, a)["entries"]
    page = listing(remote, sub, limit=1)
    assert page["parent_id"] == a["folder_id"] and page["total"] == 2
    assert page["name"] == "季 1"
    clip, = page["entries"]
    assert clip["name"] == "2.mp4" and set(clip) == {"name", "kind", "size", "movie_id", "file_id"}
    assert listing(remote, sub, offset=1)["entries"][0]["name"] == "10.mp4"
    assert listing(remote, sub)["entries"][0] == clip
    other, = listing(remote, b)["entries"]
    assert other["file_id"] != clip["file_id"]
    first_play = play(remote, clip)
    assert first_play["file_id"] == first_play["movie_id"] >= 1 << 30
    assert first_play["files"][0]["media_path"] == first_play["media_path"]
    r = remote.get(first_play["media_path"], headers={"Range": "bytes=1-3"})
    assert (r.status_code, r.content) == (206, b"bcd")
    assert remote.get(play(remote, other)["media_path"]).content == b"xyz"
    mark = {"file_id": clip["file_id"], "position": 7, "duration": 90, "watched_sec": 3}
    state = first_play["state_path"]
    assert remote.post(state, json={**mark, "file_id": other["file_id"]}).status_code == 422
    assert not remote.post(state, json=mark).json()["ignored"]
    assert play(remote, clip)["position"] == 7
    assert remote.post(state, json={**mark, "position": 0}).json()["ignored"]
    assert play(remote, clip)["position"] == 7
    with db.db() as conn:
        assert conn.execute("SELECT title FROM movies").fetchall()[0][0] == "Private title"
        for table, expected in (("movie_files", 1), ("movies", 1), ("watch_sessions", 0), ("watch_progress", 0)):
            assert conn.execute("SELECT COUNT(*) FROM " + table).fetchone()[0] == expected
    assert replace(local, PC, [second]).status_code == 200
    assert remote.get(first_play["media_path"]).status_code == 404
    assert remote.get(BROWSE, params={"folder_id": sub["folder_id"]}).status_code == 404
    assert listing(remote, b)["entries"][0]["file_id"] == other["file_id"]
    assert (child/"2.mp4").read_bytes() == b"abcdef"


def test_preview_follows_folder_access_without_creating_library_entries(clients, tmp_path):
    local, remote = clients
    root = tmp_path / "shared"
    root.mkdir()
    video = root / "trip.mp4"
    subprocess.run(["ffmpeg", "-nostdin", "-v", "error", "-f", "lavfi", "-i",
                    "color=blue:s=160x90:d=1", str(video)], check=True)
    replace(local, PC, [root]).raise_for_status()
    folder, = listing(remote)["entries"]
    clip, = listing(remote, folder)["entries"]
    ticket = play(remote, clip)
    assert ticket["scrub_preview"]
    url = ticket["media_path"] + "/preview.jpg?ms=100"
    preview = remote.get(url).raise_for_status()
    assert preview.headers["content-type"] == "image/jpeg" and preview.content.startswith(b"\xff\xd8")
    assert list(root.iterdir()) == [video]
    with db.db() as conn:
        assert not conn.execute("SELECT 1 FROM movie_files").fetchone()
    replace(local, PC, []).raise_for_status()
    assert remote.get(url).status_code == 404


def test_folder_restrictions_and_stale_edits(clients, monkeypatch, tmp_path):
    local, remote = clients
    root = tmp_path/"public"
    root.mkdir()
    for endpoint in (PC, AVM):
        body = {"library_id": db.library_id(), "paths": [str(root)], "previous": []}
        assert remote.get(endpoint).status_code == 403
        assert remote.put(endpoint, json=body).status_code == 403
        assert local.put(endpoint, json={**body, "previous": ["changed"]}).status_code == 409
        assert local.put(endpoint, json={**body, "library_id": "other"}).status_code == 409
        assert replace(local, endpoint, ["../bad"]).status_code == 400
    assert remote.put("/api/config", json={"library":{"paths":[str(root)]}}).status_code == 403
    assert remote.get("/api/fs/list").status_code == 403
    assert remote.get(BROWSE, params={"folder_id": "../.."}).status_code == 422
    assert remote.get(BROWSE, params={"folder_id": "b"*32}).status_code == 404
    assert remote.post("/api/quest/folder-playback/1", json={}).status_code == 404
    with monkeypatch.context() as read_only:
        read_only.setenv("AVM_READ_ONLY", "1")
        assert local.get(PC).status_code == local.get(AVM).status_code == 403
        assert remote.get(BROWSE).status_code == 403
    monkeypatch.setattr(main, "STAGING", True)
    assert local.get(PC).status_code == local.get(AVM).status_code == 403
    assert remote.get(BROWSE).status_code == 403


def test_opening_a_share_does_not_probe_unrelated_drives(clients, tmp_path, monkeypatch):
    from app import folders

    local, remote = clients
    first, second = tmp_path/"one", tmp_path/"two"
    first.mkdir()
    second.mkdir()
    replace(local, PC, [first, second]).raise_for_status()
    original = folders._safe_path

    def only_first(root, path):
        assert root == first.resolve()
        return original(root, path)

    monkeypatch.setattr(folders, "_safe_path", only_first)
    node, = listing(remote, limit=1)["entries"]
    assert listing(remote, node)["name"] == "one"


def test_replacement_and_link_cannot_use_issued_file_id(clients, tmp_path):
    local, remote = clients
    root = tmp_path/"Shared"
    root.mkdir()
    file = root/"demo.mp4"
    file.write_bytes(b"old")
    replace(local, PC, [root]).raise_for_status()
    node, = listing(remote)["entries"]
    clip, = listing(remote, node)["entries"]
    ticket = play(remote, clip)
    file.write_bytes(b"changed")
    assert remote.get(ticket["media_path"]).status_code == 404
    new, = listing(remote, node)["entries"]
    assert new["file_id"] != clip["file_id"]
    ticket = play(remote, new)
    outside = tmp_path/"outside"
    outside.mkdir()
    (outside/file.name).write_bytes(b"changed")
    root.rename(tmp_path/"removed")
    assert listing(remote)["entries"][0]["offline"]
    assert remote.get(BROWSE, params={"folder_id": node["folder_id"]}).status_code == 503
    if os.name == "nt":
        import subprocess
        subprocess.run(["cmd", "/d", "/c", "mklink", "/J", str(root), str(outside)], check=True)
    else:
        root.symlink_to(outside, target_is_directory=True)
    assert remote.get(ticket["media_path"]).status_code == 404
    assert remote.get(BROWSE, params={"folder_id": node["folder_id"]}).status_code == 404
    replace(local, PC, []).raise_for_status()


def test_library_roots_scan_only_explicit_avm_paths(clients, tmp_path):
    local, remote = clients
    shared, a, b = (tmp_path/name for name in ("PC", "one", "two"))
    for path in (shared, a, b):
        path.mkdir()
        (path/(path.name+".mp4")).write_bytes(b"clip")
    replace(local, PC, [shared]).raise_for_status()
    config.update_config({"library":{"roots":[str(a)],"min_size_mb":4}, "keep": "not edited"})
    assert replace(local, AVM, [a,b], previous_min_size_mb=9, min_size_mb=0).status_code == 409
    assert replace(local, AVM, [a,b], previous_min_size_mb=4, min_size_mb=0).json()["started"]
    wait_scan()
    assert not SCAN.errors
    with db.db() as conn:
        assert {r[0] for r in conn.execute("SELECT filename FROM movie_files")} == {"one.mp4","two.mp4"}
    assert config.load_config(refresh=True)["keep"] == "not edited"
    assert [e["name"] for e in listing(remote)["entries"]] == ["PC"]
    assert replace(local, AVM, [a,b], rescan=True).json()["started"]
    wait_scan()
    assert not replace(local, AVM, []).json()["started"]
    assert config.roots_to_scan() == []
    assert (a/"one.mp4").exists() and (b/"two.mp4").exists()


def test_scrape_default_on_and_existing_library_action(clients, monkeypatch, tmp_path):
    local, remote = clients
    root, old = tmp_path/"AVM", tmp_path/"old"
    root.mkdir()
    old.mkdir()
    (root/"ABC-123.mp4").write_bytes(b"clip")
    (root/"personal.mp4").write_bytes(b"clip")
    (old/"ZZZ-888.mp4").write_bytes(b"clip")
    assert config.load_config(refresh=True)["library"]["auto_scrape"] is True
    calls = []
    monkeypatch.setattr(scraper, "start_scrape_async", lambda **kw: calls.append(kw) or True)
    config.update_config({"library": {"min_size_mb": 0, "auto_scrape": False}})
    replace(local, AVM, [root, old]).raise_for_status()
    wait_scan()
    assert not calls
    status = replace(local, AVM, [root]).raise_for_status().json()["scrape"]
    assert not status["auto"] and status["pending"] == 1
    assert "scrape" not in local.get(PC).json()
    assert replace(local, PC, [], scrape_now=True).status_code == 400
    assert replace(local, PC, [], auto_scrape=True, previous_auto_scrape=False).status_code == 400
    assert remote.put("/api/config", json={"library": {"auto_scrape": True}}).status_code == 403
    assert replace(local, AVM, [root], auto_scrape=True, previous_auto_scrape=True).status_code == 409
    assert not calls
    with db.db() as conn:
        mid = conn.execute("SELECT id FROM movies WHERE code='ABC-123'").fetchone()[0]
    result = replace(local, AVM, [root], scrape_now=True).raise_for_status().json()
    assert not result["started"] and not result["scrape"]["auto"]
    assert calls == [{"ids": [mid], "scope": "missing", "overwrite": False}]
    with db.db() as conn:
        conn.execute("INSERT INTO scrape_skip(movie_id, code) VALUES (?,?)", (mid, "ABC-123"))
    assert replace(local, AVM, [root], scrape_now=True).json()["scrape"]["pending"] == 0
    assert len(calls) == 1  # an empty list must never become a whole-library scrape


def test_auto_scrape_real_worker_after_scan_and_switch_off(clients, monkeypatch, tmp_path):
    local, _ = clients
    root, shared = tmp_path/"media", tmp_path/"shared"
    root.mkdir()
    shared.mkdir()
    (root/"ABC-123.mp4").write_bytes(b"clip")
    (shared/"ZZZ-888.mp4").write_bytes(b"clip")
    started, proceed = threading.Event(), threading.Event()
    fetched = []

    class FixtureProvider:
        name = "fixture"
        last_error = ""

        def can_handle(self, movie):
            return True

        def fetch(self, movie):
            fetched.append(movie["code"])
            started.set()
            assert proceed.wait(5)
            return {"title": "Fixture title", "source": self.name}

    monkeypatch.setattr(scraper, "build_providers", lambda cfg: [FixtureProvider()])
    config.update_config({"library": {"min_size_mb": 0}, "cover": {"auto_extract": False},
                          "scraper": {"delay_ms": 0, "overwrite": True}})
    replace(local, PC, [shared]).raise_for_status()
    assert config.load_config(refresh=True)["library"]["auto_scrape"] is True
    try:
        replace(local, AVM, [root]).raise_for_status()
        wait_scan()
        assert started.wait(3)
        s = local.get(AVM).json()["scrape"]
        assert s["running"] and s["total"] == 1
        assert replace(local, AVM, [root], scrape_now=True).status_code == 409
    finally:
        proceed.set()
    wait_scrape()
    assert not SCRAPE.errors and fetched == ["ABC-123"]
    assert local.get(AVM).json()["scrape"]["pending"] == 0
    with db.db() as conn:
        assert conn.execute("SELECT title FROM movies").fetchone()[0] == "Fixture title"
    task = SCRAPE.task_id
    replace(local, AVM, [root], rescan=True).raise_for_status()
    wait_scan()
    assert SCRAPE.task_id == task
    local.put("/api/config", json={"library": {"auto_scrape": False}}).raise_for_status()
    (root/"DEF-456.mp4").write_bytes(b"clip")
    local.post("/api/scan", json={"auto_cleanup": False}).raise_for_status()
    wait_scan()
    s = local.get(AVM).json()["scrape"]
    assert not s["auto"] and s["pending"] == 1 and SCRAPE.task_id == task


@pytest.mark.parametrize("condition", ["cancel", "fail", "disabled", "busy"])
def test_scrape_handoff_guards(clients, tmp_path, monkeypatch, condition):
    local, _ = clients
    root = tmp_path/"AVM"
    root.mkdir()
    (root/"ABC-123.mp4").write_bytes(b"clip")
    config.update_config({"library": {"min_size_mb": 0, "auto_scrape": True},
                          "scraper": {"enabled": condition != "disabled"}})
    if condition == "cancel":
        monkeypatch.setattr(scanner, "batch_local_covers", lambda cb: SCAN.cancel())
    if condition == "fail":
        def fail(cb):
            raise OSError("test error")
        monkeypatch.setattr(scanner, "batch_local_covers", fail)
    if condition == "busy":
        assert SCRAPE.start()
    task = SCRAPE.task_id
    try:
        replace(local, AVM, [root]).raise_for_status()
        wait_scan()
        assert SCRAPE.task_id == task
        assert bool(SCAN.errors) == (condition == "fail")
        assert SCAN.cancelled == (condition == "cancel")
    finally:
        if condition == "busy":
            SCRAPE.finish()
    if condition == "busy":
        assert local.get(AVM).json()["scrape"]["deferred"]


def test_warm_browse_read_only_under_write_lock_and_filters_ts_text(clients, tmp_path):
    local, remote = clients
    root = tmp_path / "mixed"
    root.mkdir()
    (root / "clip.mp4").write_bytes(b"mp4bytes")
    (root / "remotion.config.ts").write_text("export default { port: 3000 };\n" * 12, encoding="utf-8")
    (root / "tiny_g.ts").write_bytes(b"var G = 1;" + b" " * 184)
    mpeg_ts = (b"\x47" + b"\x00" * 187) * 3
    (root / "broadcast.ts").write_bytes(mpeg_ts)
    dvr_ts = b"PVRHDR12" + (b"\x47" + b"\x11" * 187) * 3
    (root / "dvr_offset.ts").write_bytes(dvr_ts)
    fec_ts = (b"\x47" + b"\x22" * 203) * 3
    (root / "fec_204.ts").write_bytes(fec_ts)
    replace(local, PC, [root]).raise_for_status()
    node, = listing(remote)["entries"]
    first = listing(remote, node)
    names = [e["name"] for e in first["entries"]]
    assert names == ["broadcast.ts", "clip.mp4", "dvr_offset.ts", "fec_204.ts"]
    ts_entry = first["entries"][0]
    assert remote.get(play(remote, ts_entry)["media_path"]).content == mpeg_ts

    # Hold an active SQLite write transaction on another connection; warm browse must stay read-only and never block.
    locker = db.connect()
    try:
        locker.execute("BEGIN IMMEDIATE")
        t0 = time.monotonic()
        warm = listing(remote, node)
        elapsed = time.monotonic() - t0
        assert warm["entries"] == first["entries"]
        assert elapsed < 2.0
    finally:
        locker.rollback()
        locker.close()


def test_photo_thumbnail_cache_hits_and_respects_revocation(clients, tmp_path, monkeypatch):
    from app import folders

    local, remote = clients
    manage, browse = "/api/desktop/photo-folders", "/api/quest/photo-folders"
    root = tmp_path / "album"
    root.mkdir()
    pic = root / "scene.jpg"
    Image.new("RGB", (800, 600), "green").save(pic)
    replace(local, manage, [root]).raise_for_status()
    node, = remote.get(browse).raise_for_status().json()["entries"]
    page = remote.get(browse, params={"folder_id": node["folder_id"]}).raise_for_status().json()
    item, = page["entries"]
    url = f"/api/quest/photos/{item['photo_id']}"
    params = {"library": page["library_id"], "thumb": True}

    opens = 0
    real_open = folders.Image.open

    def counted_open(*args, **kwargs):
        nonlocal opens
        opens += 1
        return real_open(*args, **kwargs)

    monkeypatch.setattr(folders.Image, "open", counted_open)
    r1 = remote.get(url, params=params).raise_for_status()
    r2 = remote.get(url, params=params).raise_for_status()
    assert r1.content == r2.content and opens == 1

    # Modifying or unsharing the photo must still return 404 and purge cached bytes from RAM.
    replace(local, manage, []).raise_for_status()
    assert not folders._thumb_cache
    assert remote.get(url, params=params).status_code == 404


def test_pc_video_folder_thumb_sidecar_shell_cache_and_revocation(clients, tmp_path, monkeypatch):
    from app import folders

    local, remote = clients
    root = tmp_path / "videos"
    root.mkdir()
    vid1 = root / "movie.mp4"
    vid1.write_bytes(b"fake-mp4-data")
    Image.new("RGB", (640, 360), "blue").save(root / "movie.jpg")

    vid2 = root / "shell_only.mp4"
    vid2.write_bytes(b"fake-mp4-data-2")
    shell_jpg = io.BytesIO()
    Image.new("RGB", (320, 180), "red").save(shell_jpg, "JPEG")
    shell_bytes = shell_jpg.getvalue()
    shell_calls = 0

    def fake_shell(path, max_edge=480):
        nonlocal shell_calls
        shell_calls += 1
        return shell_bytes if path.name == "shell_only.mp4" else None

    monkeypatch.setattr(folders.win_shell_thumb, "extract_shell_thumbnail", fake_shell)
    monkeypatch.setattr(folders, "_ffmpeg_video_thumb", lambda *a, **kw: None)

    replace(local, PC, [root]).raise_for_status()
    node, = listing(remote)["entries"]
    page = listing(remote, node)
    by_name = {e["name"]: e for e in page["entries"]}
    lib = page["library_id"]

    # 1. Exact sidecar image wins without touching shell/ffmpeg.
    r1 = remote.get(f"/api/quest/folder-thumb/{by_name['movie.mp4']['file_id']}", params={"library": lib})
    assert r1.status_code == 200 and r1.content[:2] == b"\xff\xd8" and shell_calls == 0

    # 2. Windows shell thumbnail fallback hits once, then serves from cache.
    u2 = f"/api/quest/folder-thumb/{by_name['shell_only.mp4']['file_id']}"
    r2 = remote.get(u2, params={"library": lib})
    r3 = remote.get(u2, params={"library": lib})
    assert r2.status_code == 200 and r2.content == shell_bytes and r3.content == shell_bytes and shell_calls == 1

    # 3. Wrong library_id or unshared root immediately returns 404.
    assert remote.get(u2, params={"library": "wrong-lib"}).status_code == 404
    replace(local, PC, []).raise_for_status()
    assert remote.get(u2, params={"library": lib}).status_code == 404


