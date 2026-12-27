import io
import json
import os
import subprocess
import sys
import threading
import time
from contextlib import contextmanager
from types import SimpleNamespace

import numpy as np
import psutil
import pytest
from local_client import local_client

from spatial_3d_server.app import create_app
from spatial_3d_server.config import ServerConfig, subtitle_python
from spatial_3d_server.subtitles import extract, jobs as jobs_module
from spatial_3d_server.subtitles.timeline import parse_vtt
from spatial_3d_server.subtitles.worker import RATE, absolute_rows, plan_windows
from test_api_and_pipeline import _make_synthetic_video
from test_pipeline_online import RecordingPrewarmTestEngine

BASE = "/api/spatial/subtitles"


def test_subtitle_python_follows_runtime_home(tmp_path, monkeypatch):
    monkeypatch.setenv("ABPLAYER_DATA_DIR", str(tmp_path))
    monkeypatch.delenv("ABPLAYER_RUNTIME_HOME", raising=False)
    monkeypatch.delenv("SPATIAL_SUBTITLE_PYTHON", raising=False)
    relative = subtitle_python().relative_to(tmp_path)
    assert relative.parts[:2] == ("venvs", "subtitles")
    monkeypatch.setenv("ABPLAYER_RUNTIME_HOME", str(tmp_path / "new"))
    assert subtitle_python() == tmp_path / "new" / relative
    monkeypatch.setenv("SPATIAL_SUBTITLE_PYTHON", str(tmp_path / "custom"))
    assert subtitle_python() == tmp_path / "custom"


@pytest.fixture
def cfg(tmp_path):
    return ServerConfig(
        cache_dir=tmp_path / "cache",
        samples_dir=tmp_path / "samples",
        video_codec="libx264", allow_software_for_tests=True,
        segment_seconds=1,
        prebuffer_seconds=1,
    )


def app_for(cfg, engine=None, translator=None):
    return create_app(cfg, engine or RecordingPrewarmTestEngine(cfg), object(), object(), translator)


def wait_state(client, url, wanted, limit=15):
    stop = time.monotonic() + limit
    while time.monotonic() < stop:
        result = client.get(url).json()
        if result["status"] in wanted:
            return result
        assert result["status"] not in {"error", "cancelled"}, result
        time.sleep(0.03)
    pytest.fail(f"Timed out waiting for {wanted}, last state {result}")


def ff(cfg, *args):
    subprocess.run([cfg.ffmpeg_bin, "-v", "error", "-y", *map(str, args)], check=True, timeout=20)


def test_local_sources_and_bilingual_cache(cfg, tmp_path):
    video = _make_synthetic_video(tmp_path / "sample.mp4", cfg.ffmpeg_bin, 3)
    (tmp_path / "sample.en.srt").write_text("1\n00:00:00,750 --> 00:00:02,250\nEnglish\n", encoding="utf-8")
    zh = tmp_path / "sample.zh-Hans.ass"
    zh.write_text(
        "[Script Info]\nScriptType: v4.00+\n[Events]\n"
        "Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text\n"
        "Dialogue: 0,0:00:00.75,0:00:02.25,Default,,0,0,0,,{\\b1}中文\\N第二行\n",
        encoding="utf-8",
    )

    class Echo:
        version = "test1"

        def translate(self, texts, source_language, target_language):
            assert source_language == "zh-Hans" and target_language == "en"
            return ["Two lines"] * len(texts)

    with local_client(app_for(cfg, translator=Echo())) as client:
        capabilities = client.get("/api/spatial/health").json()["capabilities"]
        assert capabilities["bilingual_translate"] and not capabilities["translator_reason"]
        r = client.post(BASE + "/resolve", json={"uri": str(video)}).json()
        d = r["track"]
        assert r["status"] == "ready" and d["language"] == "zh-Hans"
        assert d["kind"] == "sidecar"
        vtt = client.get(d["vtt_url"])
        assert vtt.headers["content-type"].startswith("text/vtt")
        assert parse_vtt(vtt.text) == [(750, 2250, "中文\n第二行")]
        (cue,) = client.get(d["json_url"]).json()["cues"]
        assert cue == dict(id="1", start_ms=750, end_ms=2250, text="中文\n第二行")
        trans = client.post(f"{BASE}/tracks/{d['id']}/translations", json={"target_language": "en"}).json()
        assert client.get(trans["json_url"]).json()["cues"] == [cue | {"translation": "Two lines"}]
        assert "第二行\nTwo lines" in client.get(trans["vtt_url"]).text
        other = client.post(
            BASE + "/resolve", json={"uri": video.as_uri(), "preferred_languages": ["en"]}
        ).json()
        assert parse_vtt(client.get(other["track"]["vtt_url"]).text) == [(750, 2250, "English")]
        zh.write_text(zh.read_text(encoding="utf-8").replace("中文", "更新字幕"), encoding="utf-8")
        assert client.post(BASE + "/resolve", json={"uri": str(video)}).json()["track"]["id"] != d["id"]
    with local_client(app_for(cfg)) as client:
        assert client.get(d["json_url"]).json()["cues"] == [cue]


def test_embedded_track_overlaps_and_no_track(cfg, tmp_path):
    video = _make_synthetic_video(tmp_path / "source.mp4", cfg.ffmpeg_bin, 3)
    subs = tmp_path / "captions.vtt"
    subs.write_text(
        "WEBVTT\n\n00:00.500 --> 00:02.000\nA &amp; B\n\n00:01.250 --> 00:02.500\nSecond\n", encoding="utf-8"
    )
    mkv = tmp_path / "mux.mkv"
    ff(
        cfg,
        "-i",
        video,
        "-i",
        subs,
        "-map",
        "0:v:0",
        "-map",
        "1:s:0",
        "-c",
        "copy",
        "-metadata:s:s:0",
        "language=jpn",
        mkv,
    )
    with local_client(app_for(cfg)) as client:
        assert client.post(BASE + "/resolve", json={"uri": str(video)}).json()["status"] == "no_track"
        d = client.post(BASE + "/resolve", json={"uri": str(mkv)}).json()["track"]
        assert d["language"] == "ja" and d["kind"] == "embedded"
        assert parse_vtt(client.get(d["vtt_url"]).text) == [(500, 2000, "A & B"), (1250, 2500, "Second")]


def test_bilibili_login_and_part(cfg, monkeypatch):
    source = extract.Source.parse("https://www.bilibili.com/video/BV12N4y1M7rh?p=2")
    auth = SimpleNamespace(get_requests_cookies=lambda _: {"session": "fixture"})

    def info(uri, page, user_cookies, **kwargs):
        assert page == 2
        return {"bvid": "BV12N4y1M7rh", "cid": 200}

    feeds = SimpleNamespace(bilibili=SimpleNamespace(resolve_video_info=info, sign_wbi_params=lambda p, c: p))
    guest = True

    def get(url, **kwargs):
        if "wbi/v2" in url:
            assert kwargs["params"]["cid"] == 200
            data = {
                "need_login_subtitle": guest,
                "subtitle": {
                    "subtitles": []
                    if guest
                    else [
                        {"lan": "en", "subtitle_url": "//example.hdslb.com/en"},
                        {"lan": "zh-Hans", "subtitle_url": "//example.hdslb.com/zh"},
                    ]
                },
            }
            body = {"code": 0, "data": data}
        else:
            assert url.endswith("/zh") and "cookies" not in kwargs
            body = {"body": [{"from": 0.75, "to": 2.25, "content": "字幕"}]}
        return SimpleNamespace(status_code=200, json=lambda: body)

    monkeypatch.setattr(extract.requests, "get", get)
    app = create_app(cfg, RecordingPrewarmTestEngine(cfg), auth, feeds)
    with local_client(app) as client:
        r = client.post(BASE + "/resolve", json={"uri": source.uri})
        assert r.status_code == 401 and r.json()["detail"]["code"] == "login_required"
        guest = False
        d = client.post(BASE + "/resolve", json={"uri": source.uri}).json()["track"]
        assert parse_vtt(client.get(d["vtt_url"]).text) == [(750, 2250, "字幕")]


def test_bilibili_replaced_part_invalidates_transcription(cfg, tmp_path, monkeypatch, fake_worker):
    source = "https://www.bilibili.com/video/BV12N4y1M7rh?p=2"
    clip = _make_synthetic_video(tmp_path / "dub.mp4", cfg.ffmpeg_bin, 2)
    video = {"bvid": "BV12N4y1M7rh", "cid": 10}
    auth = SimpleNamespace(get_requests_cookies=lambda _: {})
    media = SimpleNamespace(resolve_video_info=lambda *a, **kw: video, sign_wbi_params=lambda p, _: p)
    payload = {"code": 0, "data": {"need_login_subtitle": True, "subtitle": {"subtitles": []}}}
    monkeypatch.setattr(
        extract.requests, "get", lambda *a, **kw: SimpleNamespace(status_code=200, json=lambda: payload)
    )
    downloads = []

    def audio(src, *args):
        assert src.uri == source
        downloads.append(src.cid)
        return clip

    monkeypatch.setattr(extract, "download_audio", audio)
    (fake_worker / "finish").touch()
    app = create_app(cfg, RecordingPrewarmTestEngine(cfg), auth, SimpleNamespace(bilibili=media))
    with local_client(app) as client:
        tracks = []
        for cid in (10, 11):
            video["cid"] = cid
            assert client.post(BASE + "/resolve", json={"uri": source}).status_code == 401
            job = client.post(BASE + "/transcriptions", json={"uri": source}).json()
            track = wait_state(client, BASE + "/transcriptions/" + job["id"], {"ready"})["track"]
            assert client.post(BASE + "/resolve", json={"uri": source}).json()["track"] == track
            tracks.append(track["id"])
        assert tracks[0] != tracks[1] and downloads == [10, 11]


def test_youtube_subtitle_rejected(cfg):
    with local_client(app_for(cfg)) as client:
        r = client.post(BASE + "/resolve", json={"uri": "https://youtu.be/wsQiKKfKxug"})
        assert r.status_code == 422
        assert r.json()["detail"]["code"] == "invalid_source"


def test_vad_absolute_time_and_block_boundaries():
    pcm = np.zeros(9 * RATE, dtype=np.int16)
    pcm[RATE : 3 * RATE] = 1000
    pcm[6 * RATE : 8 * RATE] = 1000

    def detector(samples):
        padded = np.r_[False, samples != 0, False].astype(int)
        return [
            dict(start=int(a), end=int(b))
            for a, b in zip(np.flatnonzero(np.diff(padded) == 1), np.flatnonzero(np.diff(padded) == -1))
        ]

    assert plan_windows(np.zeros_like(pcm), detector, block_seconds=2) == []
    assert plan_windows(pcm, detector, block_seconds=2) == [[RATE, 3 * RATE], [6 * RATE, 8 * RATE]]
    rows = absolute_rows(iter([SimpleNamespace(start=0.25, end=4, text="later")]), 6 * RATE, 8 * RATE)
    assert rows == [[6250, 8000, "later"]]


def test_vad_worker_silence_exits_without_gpu(cfg, tmp_path):
    interpreter = subtitle_python()
    if not interpreter.is_file():
        if os.getenv("SPATIAL_SUBTITLE_PYTHON"):
            pytest.fail(f"Configured subtitle interpreter does not exist: {interpreter}")
        pytest.skip("Optional Silero VAD environment is not installed")
    wav = tmp_path / "quiet.wav"
    ff(cfg, "-f", "lavfi", "-i", "anullsrc=r=16000:cl=mono", "-t", "3", wav)
    app = app_for(cfg)
    with local_client(app) as client:
        job = client.post(BASE + "/transcriptions", json={"uri": str(wav)}).json()
        done = wait_state(client, BASE + "/transcriptions/" + job["id"], {"no_speech"})
        assert done["track"]["cue_count"] == 0
        assert client.get(done["track"]["vtt_url"]).text == "WEBVTT\n\n"


def test_worker_rejects_weights_truncated_after_enqueue(tmp_path):
    from spatial_3d_server.subtitles import worker

    (tmp_path / "settings.json").write_text(json.dumps({"model": str(tmp_path)}))
    (tmp_path / "audio.pcm").touch()
    (tmp_path / "plan.json").write_text("[[0, 123]]")
    (tmp_path / "model.bin").touch()
    with pytest.raises(ValueError, match="model.bin"):
        worker.run("transcribe", tmp_path)


def test_resume_only_unfinished_windows(tmp_path, monkeypatch):
    from spatial_3d_server.subtitles import worker

    calls = []

    class Model:
        model = SimpleNamespace(is_multilingual=True)

        def __init__(self, *args, **kwargs):
            pass

        def transcribe(self, audio, **kwargs):
            calls.append(len(audio))
            if len(calls) == 1:
                (tmp_path / "yield").touch()
            return iter([SimpleNamespace(start=0, end=0.5, text="hello")]), SimpleNamespace(language="en")

    monkeypatch.setitem(sys.modules, "faster_whisper", SimpleNamespace(WhisperModel=Model))
    (tmp_path / "audio.pcm").write_bytes(bytes(6 * RATE))
    (tmp_path / "settings.json").write_text(
        json.dumps(
            dict(
                model="stub",
                device="cuda",
                compute_type="float16",
                language=None,
                download_root=str(tmp_path),
            )
        )
    )
    (tmp_path / "plan.json").write_text(json.dumps([[0, RATE], [2 * RATE, 3 * RATE]]))
    worker.run("transcribe", tmp_path)
    assert len(calls) == 1 and (tmp_path / "chunks/00000000.json").exists()
    (tmp_path / "yield").unlink()
    worker.run("transcribe", tmp_path)
    assert len(calls) == 2 and json.loads((tmp_path / "chunks/00000001.json").read_text()) == [
        [2000, 2500, "hello"]
    ]


def test_parent_exit_releases_orphan_worker(tmp_path):
    ready = tmp_path / "parent-watch-ready"
    child_code = (
        "import threading,time,sys,os; from pathlib import Path; "
        "from spatial_3d_server.subtitles.worker import watch_parent; "
        "threading.Thread(target=watch_parent,args=(int(sys.argv[1]),),daemon=True).start(); "
        "Path(sys.argv[2]).write_text(str(os.getpid()));time.sleep(30)"
    )
    parent_code = (
        "import subprocess,sys,os; "
        "p=subprocess.Popen([sys.executable,'-B','-c',sys.argv[1],str(os.getpid()),sys.argv[2]],stdin=subprocess.DEVNULL); "
        "print(os.getpid(),flush=True);sys.stdin.buffer.read(1)"
    )
    with subprocess.Popen(
        [sys.executable, "-B", "-c", parent_code, child_code, str(ready)],
        stdin=subprocess.PIPE,
        stdout=subprocess.PIPE,
    ) as parent:
        server = psutil.Process(int(parent.stdout.readline()))
        child = None
        try:
            deadline = time.monotonic() + 5
            while not ready.exists() and time.monotonic() < deadline:
                time.sleep(0.02)
            assert ready.exists()
            child = psutil.Process(int(ready.read_text()))
            server.kill()
            parent.wait(timeout=5)
            child.wait(timeout=5)
        finally:
            if child is not None and child.is_running():
                child.kill()


def test_bitmap_and_broken_preferred_track(cfg, tmp_path, monkeypatch, fake_worker):
    vid = _make_synthetic_video(tmp_path / "picture.mp4", cfg.ffmpeg_bin, 2)
    src = extract.Source.parse(str(vid))
    app = app_for(cfg)
    with local_client(app) as client:
        with monkeypatch.context() as mp:
            mp.setattr(extract, "_local_tracks", lambda cfg, src: ([], True))
            d = client.post(BASE + "/resolve", json={"uri": src.uri}).json()
            assert d == {"status": "bitmap_only", "track": None}
        (tmp_path / "picture.zh.vtt").write_text("WEBVTT\n\n", encoding="utf-8")
        (tmp_path / "picture.en.vtt").write_text(
            "WEBVTT\n\n00:00.000 --> 00:01.000\nWorking\n", encoding="utf-8"
        )
        job = client.post(BASE + "/transcriptions", json={"uri": src.uri}).json()
        state = wait_state(client, BASE + "/transcriptions/" + job["id"], {"ready"})
        assert state["track"]["kind"] == "sidecar" and state["track"]["language"] == "en"
        (tmp_path / "picture.en.vtt").write_text("WEBVTT\n\n", encoding="utf-8")
        assert client.post(BASE + "/resolve", json={"uri": src.uri}).json()["detail"]["code"] == "empty_track"
        (fake_worker / "finish").touch()
        job = client.post(BASE + "/transcriptions", json={"uri": src.uri}).json()
        state = wait_state(client, BASE + "/transcriptions/" + job["id"], {"ready"})
        assert state["track"]["kind"] == "asr"
        assert client.post(BASE + "/resolve", json={"uri": src.uri}).json()["track"] == state["track"]


@pytest.fixture
def fake_worker(tmp_path, monkeypatch):
    worker = tmp_path / "mock_worker.py"
    worker.write_text(
        "import json, os, sys, time\nfrom pathlib import Path\n"
        "mode, w = sys.argv[1],Path(sys.argv[2]); gate=Path(os.environ['SUBS_TEST_GATE'])\n"
        "if mode=='plan':\n (w/'plan.json').write_text('[[0,16000]]');sys.exit()\n"
        "(gate/'pid').write_text(str(os.getpid()));(gate/'entered').touch()\n"
        "while not (gate/'finish').exists(): time.sleep(.02)\n"
        "if (gate/'fail').exists(): sys.exit(3)\n"
        "(w/'chunks').mkdir(exist_ok=True);(w/'chunks'/'00000000.json').write_text('[[0,1000,\"speech\"]]')\n"
        "(w/'language.json').write_text('\"en\"')\n",
        encoding="utf-8",
    )
    monkeypatch.setattr(jobs_module, "WORKER", worker)
    monkeypatch.setenv("SPATIAL_SUBTITLE_PYTHON", sys.executable)
    monkeypatch.setenv("SUBS_TEST_GATE", str(tmp_path))
    return tmp_path


@pytest.mark.parametrize("speech_first", [False, True])
def test_gpu_mutual_exclusion_and_recovery(cfg, tmp_path, fake_worker, speech_first):
    video = _make_synthetic_video(tmp_path / "video.mp4", cfg.ffmpeg_bin, 3)
    entered, release = threading.Event(), threading.Event()

    class Engine(RecordingPrewarmTestEngine):
        def convert_to_hls(self, *args, **kwargs):
            if (fake_worker / "pid").exists():
                assert not psutil.pid_exists(int((fake_worker / "pid").read_text()))
            entered.set()
            assert release.wait(10)
            return super().convert_to_hls(*args, **kwargs)

    with local_client(app_for(cfg, Engine(cfg))) as client:

        def render():
            jid = client.post("/api/spatial/jobs", json={"uri": str(video)}).json()["id"]
            assert entered.wait(10)
            return f"/api/spatial/items/{jid}/status"

        if not speech_first:
            render_url = render()
        req = {"uri": str(video), "language": "en"}
        r = client.post(BASE + "/transcriptions", json=req)
        assert r.status_code == 202
        job_url = BASE + "/transcriptions/" + r.json()["id"]
        assert client.post(BASE + "/transcriptions", json=req).json()["id"] == r.json()["id"]
        try:
            if speech_first:
                deadline = time.monotonic() + 8
                while not (fake_worker / "entered").exists() and time.monotonic() < deadline:
                    time.sleep(0.02)
                assert (fake_worker / "entered").exists()
                render_url = render()  # The uncooperative child must be reaped first.
            else:
                wait_state(client, job_url, {"queued"})
                assert not (fake_worker / "entered").exists()
            (fake_worker / "finish").touch()
        finally:
            release.set()
        wait_state(client, render_url, {"ready_full"})
        d = wait_state(client, job_url, {"ready"})["track"]
        assert parse_vtt(client.get(d["vtt_url"]).text) == [(0, 1000, "speech")]
        assert client.post(BASE + "/resolve", json=req).json()["track"]["id"] == d["id"]


def test_cancel_failure_and_retry(cfg, tmp_path, fake_worker):
    video = _make_synthetic_video(tmp_path / "video.mp4", cfg.ffmpeg_bin, 2)
    with local_client(app_for(cfg)) as client:
        submit = lambda: client.post(BASE + "/transcriptions", json={"uri": str(video)}).json()
        url = BASE + "/transcriptions/" + submit()["id"]
        wait_state(client, url, {"running"})
        client.delete(url)
        wait_state(client, url, {"cancelled"})
        (fake_worker / "fail").touch()
        (fake_worker / "finish").touch()
        submit()
        assert wait_state(client, url, {"error"})["error"]["code"] == "worker_failed"
        (fake_worker / "fail").unlink()
        submit()
        assert wait_state(client, url, {"ready"})["track"]["cue_count"] == 1


def test_avm_uri_resolves_local_sidecar_subtitles(cfg, tmp_path, monkeypatch):
    import sqlite3

    video = _make_synthetic_video(tmp_path / "avm-part2.mp4", cfg.ffmpeg_bin, 2)
    (tmp_path / "avm-part2.zh.srt").write_text("1\n00:00:00,200 --> 00:00:01,800\n本地片库字幕\n", encoding="utf-8")
    db = tmp_path / "library.db"
    with sqlite3.connect(db) as conn:
        conn.execute("CREATE TABLE movies (id INTEGER PRIMARY KEY, title TEXT, code TEXT)")
        conn.execute(
            "CREATE TABLE movie_files (id INTEGER PRIMARY KEY, movie_id INTEGER, path TEXT, filename TEXT, missing INTEGER DEFAULT 0)"
        )
        conn.execute("INSERT INTO movies VALUES (42, '测试片', 'TEST-042')")
        conn.execute("INSERT INTO movie_files VALUES (102, 42, ?, 'avm-part2.mp4', 0)", (str(video),))
    monkeypatch.setenv("SPATIAL_AVM_DB", str(db))

    with local_client(app_for(cfg)) as client:
        r = client.post(BASE + "/resolve", json={"uri": "avm:movie/42:102"})
        assert r.status_code == 200, r.text
        data = r.json()
        assert data["status"] == "ready"
        cues = client.get(data["track"]["json_url"]).json()["cues"]
        assert len(cues) == 1 and cues[0]["text"] == "本地片库字幕"

        missing = client.post(BASE + "/resolve", json={"uri": "avm:movie/42:999"})
        assert missing.status_code == 404
        body = missing.json()
        assert (body.get("detail") or body.get("error") or {}).get("code") == "source_missing"
