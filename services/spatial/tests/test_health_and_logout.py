import io
import json
import logging
import os
import sqlite3
import sys
import threading
from concurrent.futures import ThreadPoolExecutor
from contextlib import closing
from pathlib import Path
from types import SimpleNamespace
from uuid import uuid4

import pytest
from PIL import Image, ImageDraw
from local_client import local_client

from spatial_3d_server import online_feeds, protected_storage, yt_dlp_worker
from spatial_3d_server.app import create_app
from spatial_3d_server.config import ServerConfig
from spatial_3d_server.models import AvmFileKey
from spatial_3d_server.online_feeds import CookieAuthManager
from spatial_3d_server.sources import lookup_avm_file
from spatial_3d_server.subtitles.timeline import SubtitleError

AUTH = "/api/spatial/auth"
HEALTH = "/api/spatial/health"
GUEST = {"logged_in": False, "mode": "guest", "username": ""}
SYNTHETIC = "synthetic-session-value"


@pytest.fixture
def isolated(tmp_path, monkeypatch):
    data = tmp_path / "spatial"
    db = tmp_path / "合成片库 #1.db"
    monkeypatch.setenv("SPATIAL_DATA_DIR", str(data))
    for name in ("SPATIAL_CACHE_DIR", "SPATIAL_MODELS_DIR", "SPATIAL_SAMPLES_DIR"):
        monkeypatch.delenv(name, raising=False)
    monkeypatch.setenv("SPATIAL_AVM_DB", str(db))
    monkeypatch.setenv("SPATIAL_AVM_LIBRARY_ID", str(uuid4()))
    monkeypatch.setenv("SPATIAL_SUBTITLE_MODEL", "large-v3-turbo")
    return db, ServerConfig(prewarm_gpu=False)


def _app(cfg):
    return create_app(cfg, engine=SimpleNamespace(gpu_name="fixture", pipeline_description="none"))


def test_health_checks_actual_library_and_installed_models(isolated, tmp_path):
    db, cfg = isolated
    library_id = os.environ["SPATIAL_AVM_LIBRARY_ID"]
    media = tmp_path / "sample.mp4"
    media.write_bytes(b"fixture")
    with closing(sqlite3.connect(db)) as conn:
        conn.executescript("""
            CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE movies(id INTEGER PRIMARY KEY, title, code);
            CREATE TABLE movie_files(id INTEGER PRIMARY KEY, movie_id, filename, path, missing);
            INSERT INTO movies VALUES (1, 'fixture', '');
        """)
        conn.execute("INSERT INTO meta VALUES ('library_id', ?)", (library_id,))
        conn.execute("INSERT INTO movie_files VALUES (2, 1, 'sample', ?, 0)", (str(media),))
        conn.commit()
    for name, data in (("large-v3-turbo", b"weights"), ("incomplete", b"")):
        weights = cfg.models_dir / "subtitles" / name / "model.bin"
        weights.parent.mkdir(parents=True)
        weights.write_bytes(data)
    with local_client(_app(cfg)) as client:
        health = client.get(HEALTH).json()
        assert health["ok"] is True
        assert health["photo_upload_render"] is True
        assert health["avm_db_path"] == str(db)
        assert health["avm_library_id"] == library_id
        assert health["avm_library_match"] is True
        assert health["capabilities"] == {
            "subtitle_models": ["large-v3-turbo"], "active_subtitle_model": "large-v3-turbo",
            "bilingual_translate": False, "translator_reason": "translator_unconfigured",
        }
        assert lookup_avm_file(AvmFileKey(1, 2)).path == media
        other = str(uuid4())
        with closing(sqlite3.connect(db)) as conn:
            conn.execute("UPDATE meta SET value = ?", (other,))
            conn.commit()
        changed = client.get(HEALTH).json()
        assert changed["avm_library_id"] == other and changed["avm_library_match"] is False
        assert lookup_avm_file(AvmFileKey(1, 2)) is None


def test_photo_route_requires_matching_active_grant(isolated, tmp_path, monkeypatch):
    db, cfg = isolated
    monkeypatch.setenv("ABPLAYER_DATA_DIR", str(tmp_path))
    settings = tmp_path / "config" / "settings.json"
    settings.parent.mkdir()
    library = os.environ["SPATIAL_AVM_LIBRARY_ID"]
    photo = tmp_path / "相册.jpg"
    exif = Image.Exif()
    exif[274] = 6
    Image.new("RGB", (180, 120), "skyblue").save(photo, exif=exif)
    app = _app(cfg)
    url = "/api/spatial/photos/1"
    with closing(sqlite3.connect(db)) as conn, local_client(app) as client:
        conn.executescript("""
            CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE photo_roots(id TEXT PRIMARY KEY, path TEXT);
            CREATE TABLE photo_entries(id INTEGER PRIMARY KEY, root_id, folder_id, path, size, mtime_ns);
        """)
        conn.execute("INSERT INTO meta VALUES ('library_id', ?)", (library,))
        conn.execute("INSERT INTO photo_roots VALUES ('root', ?)", (str(tmp_path),))
        conn.execute("INSERT INTO photo_entries VALUES (1,'root',NULL,?,?,?)",
                     (str(photo), photo.stat().st_size, photo.stat().st_mtime_ns))
        conn.commit()
        assert client.get(url, params={"library": str(uuid4())}).status_code == 404
        params = {"library": library}
        app.state.engine.photo_sbs = lambda im, model: None
        assert client.get(url, params=params).status_code == 429
        def missing(im, model):
            raise FileNotFoundError(model)
        app.state.engine.photo_sbs = missing
        assert client.get(url, params=params).status_code == 424
        seen = []

        def convert(im, model):
            seen.append(model)
            return im.resize((im.width * 2, im.height))

        app.state.engine.photo_sbs = convert
        result = client.get(url, params={**params, "model": "v2"}).raise_for_status()
        assert result.headers["X-Photo-Model"] == "v3"
        assert Image.open(io.BytesIO(result.content)).size == (240, 180)
        settings.write_text('{"photo_model":"v2","gpu_profile":"lite"}', "utf-8")
        result = client.get(url, params={**params, "model": "v3"}).raise_for_status()
        assert result.headers["X-Photo-Model"] == "v2"
        settings.write_text('{"photo_model":"unknown"}', "utf-8")
        assert client.get(url, params=params).headers["X-Photo-Model"] == "v3"
        assert seen == ["v3", "v2", "v3"]
        result = client.get(url, params={**params, "max_edge": 144}).raise_for_status()
        assert Image.open(io.BytesIO(result.content)).size == (192, 144)
        assert client.get(url, params={**params, "max_edge": 4097}).status_code == 422
        conn.execute("DELETE FROM photo_roots")
        conn.commit()
        assert client.get(url, params=params).status_code == 404


def test_photo_preempts_active_background_video_job(isolated, tmp_path, monkeypatch):
    import threading
    from spatial_3d_server.job_manager import JobRecord
    from spatial_3d_server.models import JobMetrics, SpatialItem

    db, cfg = isolated
    monkeypatch.setenv("ABPLAYER_DATA_DIR", str(tmp_path))
    library = os.environ["SPATIAL_AVM_LIBRARY_ID"]
    photo = tmp_path / "gallery.jpg"
    Image.new("RGB", (180, 120), "navy").save(photo)
    app = _app(cfg)
    url = "/api/spatial/photos/1"
    with closing(sqlite3.connect(db)) as conn, local_client(app) as client:
        conn.executescript("""
            CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE photo_roots(id TEXT PRIMARY KEY, path TEXT);
            CREATE TABLE photo_entries(id INTEGER PRIMARY KEY, root_id, folder_id, path, size, mtime_ns);
        """)
        conn.execute("INSERT INTO meta VALUES ('library_id', ?)", (library,))
        conn.execute("INSERT INTO photo_roots VALUES ('root', ?)", (str(tmp_path),))
        conn.execute("INSERT INTO photo_entries VALUES (1,'root',NULL,?,?,?)",
                     (str(photo), photo.stat().st_size, photo.stat().st_mtime_ns))
        conn.commit()

        mgr = app.state.manager
        rec = JobRecord(item=SpatialItem(
            id="bg-video", title="bg", uri=str(photo), source="local", status="buffering",
            progress=0.0, buffered_seconds=0.0, duration_seconds=60.0, seekable=False,
            width=1920, height=1080, fps=30.0, cover_url="", hls_url="", created_at="2026-01-01T00:00:00Z",
        ), metrics=JobMetrics(id="bg-video"))
        rec.rendering_active = True
        lock = threading.Lock()
        lock.acquire()
        released = threading.Event()
        with mgr._lock:
            mgr._jobs[rec.item.id] = rec

        def video_worker():
            assert rec.preempt_event.wait(timeout=3)
            lock.release()
            with mgr._lock:
                rec.rendering_active = False
                mgr._gpu_idle_cv.notify_all()
            released.set()

        t = threading.Thread(target=video_worker, daemon=True)
        t.start()

        def photo_sbs(im, model):
            if not lock.acquire(blocking=False):
                return None
            try:
                return im.resize((im.width * 2, im.height))
            finally:
                lock.release()

        app.state.engine.photo_sbs = photo_sbs
        res = client.get(url, params={"library": library})
        t.join(timeout=3)
        assert released.is_set()
        assert res.status_code == 200
        assert Image.open(io.BytesIO(res.content)).size == (360, 120)


def test_photo_missing_model_returns_424_without_preempting_video(isolated, tmp_path, monkeypatch):
    from spatial_3d_server.job_manager import JobRecord
    from spatial_3d_server.models import JobMetrics, SpatialItem
    from spatial_3d_server.pipeline.engine import Spatial3DEngine

    db, _ = isolated
    monkeypatch.setenv("ABPLAYER_DATA_DIR", str(tmp_path))
    monkeypatch.delenv("ABPLAYER_VENDOR_DIR", raising=False)
    monkeypatch.delenv("SPATIAL_NUNIF_DIR", raising=False)
    monkeypatch.delenv("NUNIF_HOME", raising=False)
    monkeypatch.delenv("TORCH_HOME", raising=False)
    monkeypatch.delenv("HF_HOME", raising=False)
    cfg = ServerConfig(prewarm_gpu=False)
    library = os.environ["SPATIAL_AVM_LIBRARY_ID"]
    photo = tmp_path / "gallery.jpg"
    Image.new("RGB", (180, 120), "navy").save(photo)
    app = create_app(cfg, engine=Spatial3DEngine(cfg))
    url = "/api/spatial/photos/1"
    with closing(sqlite3.connect(db)) as conn, local_client(app) as client:
        conn.executescript("""
            CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE photo_roots(id TEXT PRIMARY KEY, path TEXT);
            CREATE TABLE photo_entries(id INTEGER PRIMARY KEY, root_id, folder_id, path, size, mtime_ns);
        """)
        conn.execute("INSERT INTO meta VALUES ('library_id', ?)", (library,))
        conn.execute("INSERT INTO photo_roots VALUES ('root', ?)", (str(tmp_path),))
        conn.execute("INSERT INTO photo_entries VALUES (1,'root',NULL,?,?,?)",
                     (str(photo), photo.stat().st_size, photo.stat().st_mtime_ns))
        conn.commit()

        mgr = app.state.manager
        rec = JobRecord(item=SpatialItem(
            id="bg-video", title="bg", uri=str(photo), source="local", status="buffering",
            progress=0.4, buffered_seconds=25.0, duration_seconds=60.0, seekable=False,
            width=1920, height=1080, fps=30.0, cover_url="", hls_url="", created_at="2026-01-01T00:00:00Z",
        ), metrics=JobMetrics(id="bg-video"))
        rec.rendering_active = True
        with mgr._lock:
            mgr._jobs[rec.item.id] = rec

        # 1) Missing nunif early exit: must return 424 without preempting video.
        res = client.get(url, params={"library": library})
        assert res.status_code == 424
        assert not rec.preempt_event.is_set(), "Missing nunif must not preempt active background video job"
        assert mgr._photo_requests == 0

        # 2) nunif present + custom NUNIF_HOME missing checkpoints: must check NUNIF_HOME and still return 424.
        nunif_init = cfg.nunif_dir / "iw3" / "__init__.py"
        nunif_init.parent.mkdir(parents=True, exist_ok=True)
        nunif_init.write_text("", encoding="utf-8")
        custom_nunif_home = tmp_path / "custom_nunif_home"
        custom_nunif_home.mkdir()
        monkeypatch.setenv("NUNIF_HOME", str(custom_nunif_home))
        assert app.state.engine._resolve_hub_model_dir() == custom_nunif_home / "iw3" / "pretrained_models" / "hub"
        res2 = client.get(url, params={"library": library})
        assert res2.status_code == 424
        assert not rec.preempt_event.is_set(), "Missing photo checkpoints must not preempt active background video job"
        assert mgr._photo_requests == 0


def test_photo_preempts_active_realtime_seek_window(isolated, tmp_path):
    from spatial_3d_server.job_manager import JobRecord
    from spatial_3d_server.models import JobMetrics, SpatialItem
    from spatial_3d_server.realtime import SeekWindow, Timeline

    _, cfg = isolated
    app = _app(cfg)
    with local_client(app):
        mgr = app.state.manager
        rec = JobRecord(item=SpatialItem(
            id="seek-video", title="seek", uri="local://seek.mp4", source="local", status="ready_partial",
            progress=0.2, buffered_seconds=6.0, duration_seconds=60.0, seekable=True,
            width=1920, height=1080, fps=30.0, cover_url="", hls_url="", created_at="2026-01-01T00:00:00Z",
        ), metrics=JobMetrics(id="seek-video"))
        timeline = Timeline.create(60.0, "30/1", 30.0, 1.0)
        assert timeline is not None
        window = SeekWindow.start(rec.item.id, 30, timeline)
        rec.rendering_active = True
        with mgr._lock:
            mgr._jobs[rec.item.id] = rec
            mgr._seek = window

        cancelled_seen = threading.Event()

        def seek_worker():
            if window.cancelled.wait(timeout=3.0):
                cancelled_seen.set()
            with mgr._lock:
                window.finished = True
                rec.rendering_active = False
                mgr._gpu_idle_cv.notify_all()

        t = threading.Thread(target=seek_worker, daemon=True)
        t.start()
        with mgr.preempt_for_photo(timeout=3.0) as ready:
            assert ready is True
        t.join(timeout=3.0)
        assert cancelled_seen.is_set()
        assert window.cancelled.is_set()


def test_rapid_photo_flip_queues_latest_and_drops_disconnected_without_gpu(isolated, tmp_path, monkeypatch):
    import threading
    import anyio
    from starlette.requests import Request

    db, cfg = isolated
    monkeypatch.setenv("ABPLAYER_DATA_DIR", str(tmp_path))
    library = os.environ["SPATIAL_AVM_LIBRARY_ID"]
    photos = {}
    for pid, color in [(1, (200, 10, 10)), (2, (10, 200, 10)), (3, (10, 10, 200)), (4, (220, 220, 10))]:
        p = tmp_path / f"photo_{pid}.jpg"
        Image.new("RGB", (180, 120), color).save(p)
        photos[pid] = p

    app = _app(cfg)
    with closing(sqlite3.connect(db)) as conn:
        conn.executescript("""
            CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE photo_roots(id TEXT PRIMARY KEY, path TEXT);
            CREATE TABLE photo_entries(id INTEGER PRIMARY KEY, root_id, folder_id, path, size, mtime_ns);
        """)
        conn.execute("INSERT INTO meta VALUES ('library_id', ?)", (library,))
        conn.execute("INSERT INTO photo_roots VALUES ('root', ?)", (str(tmp_path),))
        for pid, p in photos.items():
            conn.execute("INSERT INTO photo_entries VALUES (?,'root',NULL,?,?,?)",
                         (pid, str(p), p.stat().st_size, p.stat().st_mtime_ns))
        conn.commit()

        started_a = threading.Event()
        release_a = threading.Event()
        rendered: list[tuple[int, int, int]] = []

        def fake_sbs(im, model):
            rgb = im.getpixel((90, 60))
            rendered.append(rgb)
            if rgb[0] > 150 and rgb[1] < 50:  # photo 1 (red)
                started_a.set()
                release_a.wait(timeout=5)
            return im.resize((im.width * 2, im.height))

        app.state.engine.photo_sbs = fake_sbs
        route = next(r for r in app.routes if getattr(r, "path", None) == "/api/spatial/photos/{photo_id}")

        def make_request(disconnected_event: anyio.Event | None):
            sent_disconnect = False

            async def receive():
                nonlocal sent_disconnect
                if disconnected_event is not None and disconnected_event.is_set() and not sent_disconnect:
                    sent_disconnect = True
                    return {"type": "http.disconnect"}
                await anyio.sleep(0.01)
                return {"type": "http.request", "body": b"", "more_body": False}

            scope = {"type": "http", "method": "GET", "path": "/api/spatial/photos/1", "headers": []}
            return Request(scope, receive)

        async def scenario():
            results = {}
            disc_b, disc_c = anyio.Event(), anyio.Event()

            async def call(pid, disc):
                results[pid] = await route.endpoint(pid, library, make_request(disc))

            async with anyio.create_task_group() as tg:
                tg.start_soon(call, 1, None)
                while not started_a.is_set():
                    await anyio.sleep(0.01)
                # Rapidly queue B, C, D while A occupies the single photo GPU slot.
                tg.start_soon(call, 2, disc_b)
                tg.start_soon(call, 3, disc_c)
                tg.start_soon(call, 4, None)
                await anyio.sleep(0.03)
                # Headset aborts B and C before A finishes; only D stays connected.
                disc_b.set()
                disc_c.set()
                await anyio.sleep(0.12)
                release_a.set()
            return results

        results = anyio.run(scenario)
        assert results[1].status_code == 200
        assert results[2].status_code == 499
        assert results[3].status_code == 499
        assert results[4].status_code == 200
        # Only photo 1 (red) and photo 4 (yellow) ever entered GPU synthesis; B/C had zero GPU cost.
        assert len(rendered) == 2
        assert rendered[0][0] > 150 and rendered[0][1] < 50
        assert rendered[1][0] > 150 and rendered[1][1] > 150


def test_stereo_photo_render_upload_endpoint(isolated, tmp_path, monkeypatch):
    _, cfg = isolated
    monkeypatch.setenv("ABPLAYER_DATA_DIR", str(tmp_path))
    settings = tmp_path / "config" / "settings.json"
    settings.parent.mkdir()
    app = _app(cfg)
    url = "/api/spatial/photos/render"

    buf = io.BytesIO()
    exif = Image.Exif()
    exif[274] = 6
    Image.new("RGB", (180, 120), "coral").save(buf, format="JPEG", exif=exif)
    jpeg_bytes = buf.getvalue()

    small_buf = io.BytesIO()
    Image.new("RGB", (32, 32), "blue").save(small_buf, format="PNG")

    with local_client(app) as client:
        assert client.post(url, content=b"").status_code == 422
        assert client.post(url, content=b"not-an-image").status_code == 422
        assert client.post(url, content=small_buf.getvalue()).status_code == 413
        assert client.post(url, params={"max_edge": 4097}, content=jpeg_bytes).status_code == 422
        assert client.post(url, headers={"Content-Length": str(25 * 1024 * 1024)}, content=b"x").status_code == 413

        app.state.engine.photo_sbs = lambda im, model: None
        assert client.post(url, content=jpeg_bytes).status_code == 429

        def missing(im, model):
            raise FileNotFoundError(model)

        app.state.engine.photo_sbs = missing
        assert client.post(url, content=jpeg_bytes).status_code == 424

        seen = []

        def convert(im, model):
            seen.append((im.size, model))
            return im.resize((im.width * 2, im.height))

        app.state.engine.photo_sbs = convert
        res = client.post(url, content=jpeg_bytes, headers={"Content-Type": "image/jpeg"}).raise_for_status()
        assert res.headers["X-Photo-Model"] == "v3"
        assert res.headers["Cache-Control"] == "private, no-store"
        assert Image.open(io.BytesIO(res.content)).size == (240, 180)

        settings.write_text('{"photo_model":"v2"}', "utf-8")
        res = client.post(url, params={"max_edge": 144}, content=jpeg_bytes).raise_for_status()
        assert res.headers["X-Photo-Model"] == "v2"
        assert Image.open(io.BytesIO(res.content)).size == (192, 144)
        assert seen == [((120, 180), "v3"), ((96, 144), "v2")]


def test_independent_photo_stereo_on_gpu(isolated):
    import torch
    from spatial_3d_server.pipeline.engine import Spatial3DEngine
    if not torch.cuda.is_available():
        pytest.skip("CUDA required")
    _, cfg = isolated
    engine = Spatial3DEngine(cfg)
    engine._ensure_runtime_ready()
    benchmark = torch.backends.cudnn.benchmark
    rgb = Image.new("RGB", (481, 321), "skyblue")
    draw = ImageDraw.Draw(rgb)
    draw.rectangle((0, 160, 480, 320), "gray")
    draw.ellipse((110, 60, 340, 250), "orange")
    with engine._lock:
        assert engine.photo_sbs(rgb) is None
    hub = Path(engine._hub_model_dir)
    models = ["v2"]
    if (hub / "checkpoints" / "da3mono-large.safetensors").is_file():
        models += ["v3", "v2"]
    for model in models:
        pair = engine.photo_sbs(rgb, model)
        assert pair.size == (962, 321)
        assert pair.crop((0, 0, 481, 321)).tobytes() != pair.crop((481, 0, 962, 321)).tobytes()
        assert engine.photo_sbs(rgb.transpose(Image.Transpose.ROTATE_90), model).size == (642, 481)
        assert not engine._depth_models and engine._depth_model is None
    assert torch.backends.cudnn.benchmark == benchmark


def test_pc_handles_respect_file_identity_and_revocation(isolated, tmp_path):
    db, _ = isolated
    media = tmp_path / "中文 1.mp4"
    media.write_bytes(b"fixture")
    handle = (1 << 30) + 1
    key = AvmFileKey(handle, handle)
    with closing(sqlite3.connect(db)) as conn:
        conn.executescript("""
            CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL);
            CREATE TABLE pc_roots(id TEXT PRIMARY KEY, path TEXT);
            CREATE TABLE pc_entries(id INTEGER PRIMARY KEY, root_id, folder_id, path, size, mtime_ns);
        """)
        conn.execute("INSERT INTO meta VALUES ('library_id', ?)", (os.environ["SPATIAL_AVM_LIBRARY_ID"],))
        conn.execute("INSERT INTO pc_roots VALUES ('root', ?)", (str(tmp_path),))
        conn.execute("INSERT INTO pc_entries VALUES (1,'root',NULL,?,?,?)",
                     (str(media), media.stat().st_size, media.stat().st_mtime_ns))
        conn.commit()
        assert lookup_avm_file(key).path == media
        assert lookup_avm_file(AvmFileKey(handle, 1)) is None
        assert lookup_avm_file(AvmFileKey(handle)) is None
        conn.execute("DELETE FROM pc_roots")
        conn.commit()
        assert lookup_avm_file(key) is None
        conn.execute("INSERT INTO pc_roots VALUES ('root', ?)", (str(tmp_path),))
        conn.commit()
        media.write_bytes(b"replacement")
        assert lookup_avm_file(key) is None


def test_health_does_not_create_missing_db_or_activate_empty_model(isolated, monkeypatch):
    db, cfg = isolated
    weights = cfg.models_dir / "subtitles" / "large-v3-turbo" / "model.bin"
    weights.parent.mkdir(parents=True)
    weights.touch()
    app = _app(cfg)
    with local_client(app) as client:
        health = client.get(HEALTH).json()
        assert health["avm_library_id"] == "" and health["avm_library_match"] is False
        assert health["capabilities"]["subtitle_models"] == []
        assert health["capabilities"]["active_subtitle_model"] == ""
        assert not db.exists()
        with pytest.raises(SubtitleError) as failed:
            app.state.subtitles._settings("zh")
        assert failed.value.code == "model_unavailable"
        with closing(sqlite3.connect(db)) as conn:
            conn.execute("CREATE TABLE meta(key TEXT PRIMARY KEY, value TEXT NOT NULL)")
            conn.execute("INSERT INTO meta VALUES ('library_id', 'invalid')")
            conn.commit()
            monkeypatch.setenv("SPATIAL_AVM_LIBRARY_ID", "invalid")
            assert client.get(HEALTH).json()["avm_library_match"] is False
            conn.execute("UPDATE meta SET value = ?", (str(uuid4()),))
            conn.commit()
            monkeypatch.delenv("SPATIAL_AVM_LIBRARY_ID")
            assert client.get(HEALTH).json()["avm_library_match"] is False


@pytest.mark.parametrize("turbo", [None, b"", b"turbo"])
def test_subtitle_selection_matches_health_and_worker(isolated, monkeypatch, turbo):
    _, cfg = isolated
    root = cfg.models_dir / "subtitles"
    distil = root / "distil-large-v3"
    distil.mkdir(parents=True)
    (distil / "model.bin").write_bytes(b"distil")
    preferred = root / "large-v3-turbo"
    if turbo is not None:
        preferred.mkdir()
        (preferred / "model.bin").write_bytes(turbo)
    app = _app(cfg)
    jobs = app.state.subtitles
    with local_client(app) as client:
        def check(chosen, installed):
            health = client.get(HEALTH).json()["capabilities"]
            assert health["subtitle_models"] == sorted(p.name for p in installed)
            assert health["active_subtitle_model"] == chosen.name
            assert jobs._settings("en")["model"] == str(chosen)
            assert jobs.selection.revision == (chosen / "model.bin").stat().st_mtime_ns

        check(preferred if turbo else distil, [preferred, distil] if turbo else [distil])
        # Hot installation and an explicit override take effect together.
        preferred.mkdir(exist_ok=True)
        (preferred / "model.bin").write_bytes(b"installed")
        monkeypatch.setenv("SPATIAL_SUBTITLE_MODEL", distil.name)
        jobs.refresh_models()
        check(distil, [preferred, distil])
        (distil / "model.bin").write_bytes(b"")
        jobs.refresh_models()
        check(preferred, [preferred])


def _assert_owner_only(path: Path):
    if os.name != "nt":
        assert path.stat().st_mode & 0o777 == 0o600
        return
    import win32api
    import win32con
    import win32security as security

    descriptor = security.GetNamedSecurityInfo(str(path), security.SE_FILE_OBJECT, security.DACL_SECURITY_INFORMATION)
    acl = descriptor.GetSecurityDescriptorDacl()
    assert acl.GetAceCount() == 1
    (kind, flags), _, sid = acl.GetAce(0)
    token = security.OpenProcessToken(win32api.GetCurrentProcess(), win32con.TOKEN_QUERY)
    try:
        owner = security.GetTokenInformation(token, security.TokenUser)[0]
    finally:
        token.Close()
    assert kind == security.ACCESS_ALLOWED_ACE_TYPE and flags == 0
    assert sid == owner


def test_clear_removes_all_files_memory_and_cached_sessions(isolated, caplog):
    _, cfg = isolated
    app = _app(cfg)
    auth, feeds, sessions = app.state.auth, app.state.feeds, app.state.hls2d_store
    with local_client(app) as client:
        result = client.post(f"{AUTH}/cookies", json={
            "source": "bilibili", "cookies_txt": f"SESSDATA={SYNTHETIC}; DedeUserID=42", "verify_online": False,
        })
        assert result.json()["bilibili"]["logged_in"] is True
        assert SYNTHETIC not in result.text
        assert auth.get_yt_dlp_cookie_args("bilibili") == ["--cookies", str(auth.runtime_file)]
        files = [auth.auth_json_path, auth.cookie_files["bilibili"], auth.runtime_file]
        for path in files:
            _assert_owner_only(path)
            if os.name == "nt" and path != auth.runtime_file:
                assert SYNTHETIC not in path.read_text(encoding="utf-8")
        feeds._buvid_cookies["buvid3"] = "value"
        feeds.bilibili._dash_cache[("fixture", 0, "account")] = (0, {})
        sessions.put(("bilibili", "fixture", None), SimpleNamespace(sid="active"))
        assert client.post(f"{AUTH}/clear").json() == {"ok": True, "bilibili": GUEST}
        assert client.get(f"{AUTH}/status").json()["bilibili"] == GUEST
        assert not feeds._buvid_cookies and not feeds.bilibili._dash_cache and not sessions.get("active")
        assert auth.get_requests_cookies("bilibili") == {}
        assert auth.get_netscape_text("bilibili") == ""
        assert auth.get_yt_dlp_cookie_args("bilibili") == []
        assert client.post(f"{AUTH}/clear").json() == {"ok": True, "bilibili": GUEST}
        assert not any(p.exists() for p in files)
        assert CookieAuthManager(cfg.cache_dir).get_status()["bilibili"] == GUEST
    assert SYNTHETIC not in caplog.text


def test_migrate_plaintext_and_reject_invalid_replacement(tmp_path, monkeypatch, caplog):
    old = tmp_path / "auth_cookies.json"
    old.write_text(json.dumps({"cookies": {"bilibili": {"SESSDATA": SYNTHETIC}}}), encoding="utf-8")
    auth = CookieAuthManager(tmp_path)
    _assert_owner_only(old)
    if os.name == "nt":
        assert SYNTHETIC not in old.read_text(encoding="utf-8")
    assert auth.get_requests_cookies("bilibili")["SESSDATA"] == SYNTHETIC

    def offline(*args, **kwargs):
        raise OSError(f"SESSDATA={SYNTHETIC}")

    monkeypatch.setattr(online_feeds.requests, "get", offline)
    with caplog.at_level(logging.DEBUG), pytest.raises(ValueError, match="验证失败"):
        auth.import_cookies_txt("bilibili", "SESSDATA=invalid", verify_online=True)
    assert SYNTHETIC not in caplog.text
    assert auth.get_requests_cookies("bilibili")["SESSDATA"] == SYNTHETIC


def test_clear_rejects_late_login_and_old_qr(tmp_path, monkeypatch):
    auth = CookieAuthManager(tmp_path)
    started, release = threading.Event(), threading.Event()
    auth._qr_key = "old"

    def verify(_):
        started.set()
        assert release.wait(3)
        return "name"

    monkeypatch.setattr(auth, "_verify_bilibili_username", verify)
    with ThreadPoolExecutor(max_workers=1) as pool:
        pending = pool.submit(auth.import_cookies_txt, "bilibili", f"SESSDATA={SYNTHETIC}", True)
        assert started.wait(3)
        auth.clear_cookies()
        release.set()
        with pytest.raises(ValueError, match="已失效"):
            pending.result(timeout=3)
    assert auth.poll_bilibili_qr("old")["status"] == "expired"
    assert not list(tmp_path.iterdir())
    assert auth.get_status()["bilibili"] == GUEST


def test_clear_reports_partial_failure_without_logging_secrets(isolated, caplog, monkeypatch):
    _, cfg = isolated
    app = _app(cfg)
    auth = app.state.auth
    auth.import_cookies_txt("bilibili", f"SESSDATA={SYNTHETIC}")
    auth.get_yt_dlp_cookie_args("bilibili")
    real_recycle = protected_storage.recycle_inside_cache

    def fail_first(path, parent):
        if path == auth.auth_json_path:
            raise PermissionError(f"SESSDATA={SYNTHETIC}")
        return real_recycle(path, parent)

    with local_client(app) as client:
        monkeypatch.setattr(protected_storage, "recycle_inside_cache", fail_first)
        response = client.post(f"{AUTH}/clear")
        assert response.status_code == 500
        assert SYNTHETIC not in response.text + caplog.text
        assert auth.get_status()["bilibili"] == GUEST
        assert not auth.cookie_files["bilibili"].exists() and not auth.runtime_file.exists()
        assert not auth.auth_json_path.read_bytes()
        monkeypatch.setattr(protected_storage, "recycle_inside_cache", real_recycle)
        assert client.post(f"{AUTH}/clear").json()["ok"] is True
        assert not auth.auth_json_path.exists()


def test_locked_file_cannot_restore_logged_out_session_on_restart(tmp_path, monkeypatch):
    auth = CookieAuthManager(tmp_path)
    auth.import_cookies_txt("bilibili", f"SESSDATA={SYNTHETIC}")
    recycle = online_feeds.recycle_cookie

    def locked(path):
        if path == auth.auth_json_path:
            raise PermissionError("locked")
        return recycle(path)

    with monkeypatch.context() as patch:
        patch.setattr(online_feeds, "recycle_cookie", locked)
        with pytest.raises(OSError):
            auth.clear_cookies()
        assert auth.auth_json_path.stat().st_size > 0
        assert CookieAuthManager(tmp_path).get_status()["bilibili"] == GUEST
    assert CookieAuthManager(tmp_path).get_requests_cookies("bilibili") == {}
    assert not list(tmp_path.iterdir())


def test_invalid_import_never_falls_back_to_browser_extraction(isolated, monkeypatch):
    _, cfg = isolated
    app = _app(cfg)
    with local_client(app) as client:
        assert client.post(f"{AUTH}/cookies", content="{").status_code == 400
        assert client.post(f"{AUTH}/cookies", json={"source": "bilibili", "cookies_txt": ""}).status_code == 400
        assert client.get(f"{AUTH}/status").json()["bilibili"] == GUEST


def test_yt_dlp_uses_only_memory_for_download_session(monkeypatch, tmp_path):
    auth = CookieAuthManager(tmp_path)
    auth.import_cookies_txt("bilibili", f"SESSDATA={SYNTHETIC}")
    payload = auth.get_netscape_text("bilibili").replace("\n", "\r\n").encode("utf-8")
    monkeypatch.setattr(sys, "stdin", SimpleNamespace(buffer=io.BytesIO(payload)))
    monkeypatch.setattr(sys, "argv", ["yt_dlp_worker", "--no-playlist", "https://www.bilibili.com/"])

    def offline(ydl, urls):
        assert ydl.params.get("cookiefile") is None
        assert any(c.name == "SESSDATA" and c.value == SYNTHETIC for c in ydl.cookiejar)
        auth.clear_cookies()
        return 0

    monkeypatch.setattr(yt_dlp_worker.YoutubeDL, "download", offline)
    assert yt_dlp_worker.main() == 0
    assert not list(tmp_path.iterdir())
