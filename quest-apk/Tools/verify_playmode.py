"""Run the real ABPlayer scene in Play Mode against loopback AVM and spatial fixtures."""
import argparse
import hashlib
import base64
import struct
import zlib
import io
from collections import Counter
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import mimetypes
import os
from pathlib import Path
import re
import shutil
import subprocess
import threading
import time
import uuid
from urllib.parse import parse_qs, quote, unquote, urlencode, urlparse


def make_media(root, run=None, preset=None, cover_pattern="lines"):
    if preset == "panel-sweep":
        from PIL import Image, ImageDraw
        for i in range(12):
            ref = i % 6 == 1
            light = (225, 222, 212) if i < 6 else (40, 56, 75)
            img = Image.new("RGB", (480, 270), (218, 12, 206) if ref else light)
            draw = ImageDraw.Draw(img)
            if ref:
                draw.rectangle((24, 24, 455, 245), fill="white")
                for x in range(32, 446, 12):
                    draw.rectangle((x, 34, x+5, 233), fill="black")
            elif cover_pattern == "leaves":
                import random
                rng = random.Random(178 + i)
                for k in range(1600):
                    radius = max(1, int(65 / (1 + k * .011)))
                    x, y = rng.randrange(-radius, 480), rng.randrange(-radius, 270)
                    level = rng.randrange(16, 180) if i < 6 else rng.randrange(90, 230)
                    fill = tuple(max(0, min(255, level + rng.randrange(-75, 76))) for _ in range(3))
                    draw.ellipse((x, y, x+2*radius, y+2*radius), fill=fill)
                draw.text((28, 45), f"AVM {i % 6 + 1}", fill="white", stroke_width=1, stroke_fill="black")
            else:
                pitch = (3, 9, 17)[i % 3] if i < 6 else (25, 47, 76)[i % 3]
                for x in range(-270, 480, pitch):
                    draw.line((x, 0, x+270, 269), fill=(15, 24, 35) if i < 6 else (130, 148, 160), width=2)
                draw.text((28, 45), f"AVM {i % 6 + 1}", fill="white", stroke_width=1, stroke_fill="black")
            img.save(root / f"chart-{i}.png")
        return
    ffmpeg = shutil.which("ffmpeg")
    if not ffmpeg:
        raise SystemExit("ffmpeg is required to generate the moving stereo test clips")
    formats = [("a", "red", "blue"), ("b", "green", "yellow"), ("tb", "red", "blue"), ("mono", "red", "blue")]
    if run:
        formats.append(("pano", "red", "blue"))
    for letter, left, right in formats:
        size = "1920:540" if run and letter == "b" else "3840:1080"
        marker = (f"drawbox=x={int(run[:6], 16) % 145}:y=8:w=10:h=18:color=0x{run[6:12]}:t=fill," if run else "")
        src = ("testsrc2=s=384x108:r=30,"
               f"drawbox=x=0:y=0:w=192:h=98:color={left}:t=fill,"
               f"drawbox=x=192:y=0:w=192:h=98:color={right}:t=fill,{marker}scale={size}:flags=neighbor")
        if letter in ("mono", "tb"):
            if letter == "tb":
                src = ("testsrc2=s=192x216:r=30,drawbox=x=0:y=0:w=150:h=90:color=red:t=fill,"
                       f"drawbox=x=0:y=108:w=150:h=90:color=blue:t=fill,{marker}scale=1920:2160:flags=neighbor")
            else:
                src = ("testsrc2=s=384x216:r=30,drawbox=x=0:y=0:w=180:h=165:color=red:t=fill,"
                       f"drawbox=x=204:y=0:w=180:h=165:color=blue:t=fill,{marker}scale=3840:2160:flags=neighbor")
        if letter == "pano":
            # Each square is one 180-degree hemisphere. Grid lines are 15 degrees apart.
            src = ("testsrc2=s=384x192:r=30,drawbox=x=0:y=0:w=192:h=192:color=red:t=fill,"
                   "drawbox=x=192:y=0:w=192:h=192:color=blue:t=fill,drawgrid=w=16:h=16:t=1:c=white@0.55,"
                   f"drawbox=x=94:y=91:w=4:h=10:c=yellow:t=fill,drawbox=x=286:y=91:w=4:h=10:c=cyan:t=fill,{marker}scale=3840:1920:flags=neighbor")
        # Flash and audible click share the same one-second clock.
        src += ",drawbox=x=iw/8:y=ih/5:w=24:h=24:color=white:t=fill:enable='lt(mod(t,1),0.08)'"
        click = "aevalsrc=0.12*sin(2*PI*880*t)*lt(mod(t\\,1)\\,0.08):s=48000"
        subprocess.run([ffmpeg, "-v", "error", "-y", "-f", "lavfi", "-i", src, "-f", "lavfi", "-i", click, "-t", "20" if run else "8",
                        "-c:a", "aac", "-b:a", "64k",
                        "-c:v", "libx264", "-profile:v", "main", "-preset", "ultrafast", "-threads", "3",
                        "-g", "30", "-pix_fmt", "yuv420p", "-movflags", "+faststart", str(root / (letter + ".mp4"))], check=True)
        subprocess.run([ffmpeg, "-v", "error", "-y", "-ss", "0.5", "-i", str(root / (letter + ".mp4")),
                        "-vf", "crop=iw/2:ih:0:0,scale=320:180", "-frames:v", "1", str(root / (letter + ".jpg"))], check=True)
    if preset == "wave2-long":
        for name in ("a", "mono"):
            subprocess.run([ffmpeg, "-v", "error", "-y", "-stream_loop", "17", "-i", str(root / (name + ".mp4")),
                            "-c", "copy", "-movflags", "+faststart", str(root / (name + "-long.mp4"))], check=True)
    stereo = "a-long.mp4" if preset == "wave2-long" else "a.mp4"
    codec = ["-c", "copy"]
    if preset == "wave2-seek":
        # Exercise the HEVC TS reader used by PC 3D. AVC misses a Media3 1.4
        # regression that loses the final sample of every HEVC segment.
        codec = ["-vf", "fps=60,scale=1280:360", "-c:a", "copy", "-c:v", "libx265", "-preset", "ultrafast",
                 "-x265-params", "keyint=60:min-keyint=60:scenecut=0:open-gop=0:pools=3:log-level=error"]
    subprocess.run([ffmpeg, "-v", "error", "-y", "-i", str(root / stereo), *codec, "-hls_time", "1",
                    "-hls_list_size", "0", "-hls_segment_filename", str(root / "segment-%02d.ts"), str(root / "a.m3u8")], check=True)
    if run is None or preset == "player-contract":
        # A trailing moov makes the extractor read the tail before it seeks back to media.
        subprocess.run([ffmpeg, "-v", "error", "-y", "-i", str(root/"a.mp4"), "-c", "copy", str(root/"range.mp4")], check=True)
    if run is None:
        subprocess.run([ffmpeg,"-v","error","-y","-stream_loop","3","-i",str(root/"a.mp4"),"-t","28","-c","copy",
                        "-movflags","+faststart",str(root/"seek.mp4")],check=True)


def check_pico_wave3(preset, steps, counts):
    """Functional replay checks only. Real headset timings remain in wave3_metrics.py."""
    scene = preset.removeprefix("wave3-pico-")
    windows = {
        "grid": (), "loss": ("before-seek", "after-seek"),
        "settings": ("flat", "chrome", "depth", "settings", "return"),
        "switch": ("flat", "chrome", "depth", "switch4"),
        "stereo": ("sbs", "tb", "vr180", "vr360"), "pc": ("pc2", "pc4"),
    }
    if scene not in windows:
        return ["unknown PICO functional scene"]
    events = {step["name"]: step.get("details") or {} for step in steps}
    errors = []
    for label in windows[scene]:
        detail = events.get("frames-" + label, {})
        if (detail.get("frames", 0) < 4 or detail.get("buffers", 0) < 3 or detail.get("advanced", 0) < 500
                or min(detail.get("width", 0), detail.get("height", 0)) <= 0):
            errors.append(label + " missing native video progress")
        if detail.get("OnDevice3DActive") != (label in ("depth", "settings", "return", "switch4")):
            errors.append(label + " depth state")
    expected = {"spatialCatalogs": 1}
    if scene in ("grid", "loss"):
        expected.update(avmCatalogs=1, wave3Cover=1)
    if scene == "grid":
        tasks = events.get("pico-tasks", {})
        if (events.get("pico-grid", {}).get("total") != 72 or tasks.get("total") != 120 or
                not 0 < tasks.get("visible", 0) < 120 or tasks.get("changed", 0) <= 0):
            errors.append("catalog/task virtualization")
    if scene == "loss":
        expected.update(outage=3, wave3Recovered=1, localStream=1)
        if counts.get("spatialOffline") or events.get("pico-recovered", {}).get("state") != "Online":
            errors.append("library did not recover")
        if events.get("pico-outage-2", {}).get("state") != "Offline":
            errors.append("library did not report outage")
    if scene == "switch":
        expected.update(wave3_switch4=1)
        if events.get("pico-switch", {}).get("clicks") != 5:
            errors.append("rapid switch")
    if scene == "settings":
        expected.update(wave3_flat=1)
        if len({events.get("frames-" + label, {}).get("generation") for label in windows[scene]}) != 1:
            errors.append("settings changed decoder")
    if scene == "stereo":
        expected.update({"wave3_" + label: 1 for label in windows[scene]})
    if scene == "pc":
        expected.update(wave3_pc2=1, wave3_pc4=1)
    return errors + [key for key, minimum in expected.items() if counts.get(key, 0) < minimum]


def serve(root, counts, replay_id=None, preset=None, role=None, *, output_profile=None):
    movie_id = 1000000000 + int(replay_id[:7], 16) if replay_id else 17
    media_prefix = "/api/quest/media/" + (replay_id or "fixture")
    primary_media = media_prefix + "-b"
    folder_media = media_prefix + "-folder"
    tail_media = media_prefix + "-tail"
    cache_jobs = {}
    locks = {}
    removed = set()
    avm_sessions = {}
    pairing_receipts = {}
    qr_polls = {}
    if preset == "pico-bili" and role == "spatial":
        # Match the actual stream to the requested tier. Higher DASH tiers are metadata probes only.
        subprocess.run([shutil.which("ffmpeg") or "ffmpeg", "-v", "error", "-y",
                        "-f", "lavfi", "-i", "testsrc2=size=1280x720:rate=30:duration=20",
                        "-f", "lavfi", "-i", "sine=frequency=660:sample_rate=48000:duration=20",
                        "-c:v", "libx264", "-pix_fmt", "yuv420p", "-profile:v", "baseline",
                        "-preset", "ultrafast", "-g", "30", "-ac", "2", "-c:a", "aac",
                        "-movflags", "+faststart", str(root / "bili-720.mp4")], check=True)
        subprocess.run([shutil.which("ffmpeg") or "ffmpeg", "-v", "error", "-y",
                        "-i", str(root / "bili-720.mp4"), "-map", "0:a:0", "-c:a", "copy",
                        "-movflags", "+faststart", str(root / "bili-audio.mp4")], check=True)
    library_id = "c39546d3-a8d8-4480-8563-a0685de89155"
    duration = 360 if preset == "wave2-long" else 20 if replay_id else 8
    perf = bool(replay_id and (preset or "").startswith("wave3-"))
    pico_perf = perf and preset.startswith("wave3-pico-")
    if pico_perf and role == "spatial":
        ffmpeg = shutil.which("ffmpeg") or "ffmpeg"
        if preset in ("wave3-pico-grid", "wave3-pico-loss"):
            make_media(root, preset="panel-sweep")
        elif preset == "wave3-pico-pc":
            # Use a second real, smaller H.264 rendition alongside the 3840x1080 player-contract HLS.
            subprocess.run([ffmpeg, "-v", "error", "-y", "-i", str(root / "b.mp4"), "-c", "copy",
                            "-hls_time", "1", "-hls_list_size", "0", "-hls_segment_filename",
                            str(root / "b-%02d.ts"), str(root / "b.m3u8")], check=True)
        elif preset == "wave3-pico-stereo":
            subprocess.run([ffmpeg, "-v", "error", "-y", "-i", str(root / "pano.mp4"),
                            "-vf", "scale=3840:960:flags=neighbor,setsar=1", "-c:v", "libx264",
                            "-preset", "ultrafast", "-threads", "3", "-g", "30", "-c:a", "copy",
                            "-movflags", "+faststart", str(root / "pano360.mp4")], check=True)
    if perf:
        for i in range(120):
            name = ("pc4", "pc5")[i] if i < 2 else f"task-{i}"
            if pico_perf and i == 1:
                name = "pc2"
            cache_jobs[name] = dict(id=name, source="local", source_uri=f"fixture/{replay_id}/{name}",
                title=f"Calibration {i+1}", status="ready_full", quality_preset="quality", progress=1,
                duration_seconds=30, buffered_seconds=30, stereo_mode="sbs", projection="flat",
                width=5120 if i == 1 else 3840, height=1440 if i == 1 else 1080,
                hls_url=f"/perf/{'pc5' if i == 1 else 'pc4'}/index.m3u8", cover_url="/media/a.jpg")
            if pico_perf:
                cache_jobs[name].update(width=1920 if i == 1 else 3840, height=540 if i == 1 else 1080,
                    duration_seconds=20, buffered_seconds=20, output_profile="pico_space_pro",
                    hls_url="/wave3pc/b.m3u8" if i == 1 else "/wave3pc/a.m3u8")
    if preset == "wave2-seek":
        cache_jobs["seek"] = dict(id="seek", source="local", source_uri=f"fixture/{replay_id}/seek",
            title="Seek fixture", status="ready_partial", quality_preset="quality", progress=.2,
            duration_seconds=duration, buffered_seconds=4, stereo_mode="sbs", scrub_preview=True,
            realtime_hls_url="/api/spatial/media/seek/realtime/index.m3u8", hls_url="/event/index.m3u8")
    if preset == "wave2-parts":
        cache_jobs["part-two"] = dict(id="part-two", source="local", source_uri=f"avm:{movie_id}:17",
            library_id=library_id, title="Part 2", status="ready_full", quality_preset="quality", progress=1,
            duration_seconds=duration, buffered_seconds=duration, hls_url="/media/a.m3u8", stereo_mode="sbs")
        locks["part-two"] = True
        cache_jobs["wait-local"] = dict(id="wait-local", source="local", source_uri=f"fixture/{replay_id}/waiting",
            title="Pending local", status="queued", quality_preset="quality", progress=0, duration_seconds=duration)
    avm_saved = {"file_id": 17, "positions": {16: 0.0, 17: 1.5, 18: 0.0}}
    bili_names = ["plain", "ready", "legacy", "pano", "mono", "tb"] + [f"list-{i}" for i in range(18)]
    bili_bvids = {
        "plain": "BV1p1a1n0001",
        "ready": "BV1r3a4y0002",
        "legacy": "BV1l3g4c0003",
        "pano": "BV1p4n000004",
        "mono": "BV1m0n000005",
        "tb": "BV1t6b600006",
    }
    for i in range(18):
        bili_bvids[f"list-{i}"] = f"BV1l1s7{i:05d}"
    bvid_to_name = {bv: nm for nm, bv in bili_bvids.items()}

    def bili_duration(name):
        if name == "plain":
            if preset == "pico-bili":
                return 20
            if not replay_id:
                return 28
        return 8

    def bili_audio(origin):
        path = "/bili-media/audio/30280.mp4" if preset == "pico-bili" else "/media/a.mp4"
        return {"id": 30280, "bandwidth": 192000, "codecid": 0, "codecs": "mp4a.40.2",
                "mimeType": "audio/mp4", "baseUrl": origin + path}
    wbi_mixin_tab = (
        46, 47, 18, 2, 53, 8, 23, 32, 15, 50, 10, 31, 58, 3, 45, 35,
        27, 43, 5, 49, 33, 9, 42, 19, 29, 28, 14, 39, 12, 38, 41, 13,
        37, 48, 7, 16, 24, 55, 40, 61, 26, 17, 0, 1, 60, 51, 30, 4,
        22, 25, 54, 21, 56, 59, 6, 63, 57, 62, 11, 36, 20, 34, 44, 52,
    )
    wbi_img_key = "7cd084941338484aae1ad9425b84077c"
    wbi_sub_key = "4932caff0ff746eab6f01bf08b70ac45"
    wbi_raw_key = wbi_img_key + wbi_sub_key
    wbi_mixin_key = "".join(wbi_raw_key[i] for i in wbi_mixin_tab)[:32]

    def verify_wbi_signature(raw_query):
        params = {}
        w_rid = ""
        for part in raw_query.split("&"):
            if "=" not in part:
                continue
            k, v = part.split("=", 1)
            if k == "w_rid":
                w_rid = v
            else:
                params[unquote(k)] = unquote(v)
        if not w_rid or "wts" not in params:
            return False
        filtered = {k: "".join(ch for ch in str(v) if ch not in "!'()*") for k, v in sorted(params.items())}
        encoded = urlencode(filtered, encoding="utf-8", quote_via=quote)
        expected = hashlib.md5((encoded + wbi_mixin_key).encode("utf-8")).hexdigest()
        return w_rid == expected

    def verify_app_signature(raw_query):
        params = {}
        got_sign = ""
        for part in raw_query.split("&"):
            if "=" not in part:
                continue
            k, v = part.split("=", 1)
            if k == "sign":
                got_sign = v
            else:
                params[unquote(k)] = unquote(v)
        if not got_sign or params.get("appkey") != "dfca71928277209b" or "ts" not in params:
            return False
        encoded = urlencode(sorted(params.items()), encoding="utf-8", quote_via=quote)
        expected = hashlib.md5((encoded + "b5475a8825547a4fc26c7d518eaaa02e").encode("utf-8")).hexdigest()
        return got_sign == expected

    def pb_varint(val):
        val = int(val)
        if val < 0:
            val &= (1 << 64) - 1
        out = bytearray()
        while True:
            b = val & 0x7F
            val >>= 7
            if val:
                out.append(b | 0x80)
            else:
                out.append(b)
                break
        return bytes(out)

    def pb_varint_field(field_no, val):
        return pb_varint((field_no << 3) | 0) + pb_varint(val)

    def pb_bytes_field(field_no, payload):
        return pb_varint((field_no << 3) | 2) + pb_varint(len(payload)) + payload

    def build_dm_view_pb():
        seg_cfg = pb_varint_field(1, 360000) + pb_varint_field(2, 1)
        return pb_bytes_field(3, seg_cfg)

    def build_dm_seg_pb():
        samples = [
            (9001, 200, 1, 25, 0xFFFFFF, "前方高能屏外弹幕校准"),
            (9002, 500, 1, 25, 0x66CCFF, "欢迎来到 AB Player 空间弹幕"),
            (9003, 900, 5, 25, 0xFFE66D, "顶部固定弹幕测试"),
            (9004, 1200, 4, 25, 0xFF88AA, "底部固定弹幕测试"),
            (9005, 2000, 1, 25, 0xFFFFFF, "90Hz 单 Mesh SDF 批处理渲染"),
            (9006, 3500, 1, 25, 0x99FF99, "不进屏幕 浮在上方大片空间"),
            (9007, 6000, 1, 25, 0xFFFFFF, "一键三连 下次一定 哈哈哈哈"),
            (9008, 12000, 1, 25, 0xFFFFFF, "中段同步校准弹幕"),
        ]
        out = bytearray()
        for dm_id, prog, mode, fsize, color, text in samples:
            elem = (
                pb_varint_field(1, dm_id)
                + pb_varint_field(2, prog)
                + pb_varint_field(3, mode)
                + pb_varint_field(4, fsize)
                + pb_varint_field(5, color)
                + pb_bytes_field(6, b"fixture_mid")
                + pb_bytes_field(7, text.encode("utf-8"))
                + pb_varint_field(8, 1765000000)
                + pb_varint_field(9, 8)
            )
            out.extend(pb_bytes_field(1, elem))
        return bytes(out)

    def source_uri(source, name):
        if source == "bilibili" and name in bili_bvids:
            return f"https://www.bilibili.com/video/{bili_bvids[name]}/{name}"
        return f"https://fixture.invalid/{source}/{name}"

    bili_nav_lock = threading.Lock()
    bili_nav_state = {"mode": "normal", "once_unauth": False, "toview_mode": "normal", "race_step": 0, "app_rcmd_mode": "normal", "tv_poll_step": 0}

    class Handler(BaseHTTPRequestHandler):
        def log_message(self, *args):
            pass

        def json(self, obj):
            if output_profile and role == "spatial" and isinstance(obj, dict):
                if urlparse(self.path).path == "/api/spatial/items" and "items" in obj:
                    obj = {**obj, "items": [{**row, "output_profile": output_profile} for row in obj["items"]]}
                elif "id" in obj and "status" in obj:
                    obj = {**obj, "output_profile": output_profile}
            body = json.dumps(obj).encode()
            self.send_response(200)
            self.send_header("Content-Type", "application/json")
            self.send_header("Content-Length", str(len(body)))
            self.end_headers()
            if self.command != "HEAD":
                self.wfile.write(body)

        @staticmethod
        def episodes(count=3):
            return [dict(index=i, id=f"ep-{i}", title=f"Episode {i+1}", durationSec=28) for i in range(count)]

        def do_POST(self):
            body = self.rfile.read(int(self.headers.get("Content-Length", 0)))
            if self.path in ("/x/v3/fav/resource/deal", "/x/web-interface/archive/like/triple", "/x/web-interface/archive/like", "/x/v2/reply/add"):
                form = parse_qs(body.decode("utf-8"))
                if form.get("csrf") != ["fixture_csrf"] or "bili_jct=fixture_csrf" not in self.headers.get("Cookie", ""):
                    return self.json({"code": -111})
                if self.path.endswith("/deal"):
                    if form.get("type") != ["2"] or not form.get("rid"):
                        return self.json({"code": -400})
                    key = "fav:" + form["rid"][0]
                    field = "del_media_ids" if counts[key] else "add_media_ids"
                    if form.get(field) != ["101"] or len(form) != 4:
                        return self.json({"code": -400})
                    counts[key] = int(field == "add_media_ids")
                    return self.json({"code": 0})
                if self.path.endswith("/like"):
                    if not form.get("aid") or form.get("like") != ["1"] or len(form) != 3:
                        return self.json({"code": -400})
                    counts["like:" + form["aid"][0]] += 1
                    return self.json({"code": 0})
                if self.path.endswith("/triple"):
                    counts["triple"] += 1
                    if not form.get("aid") or counts["triple"] != 1:
                        return self.json({"code": -400})
                    counts["fav:" + form["aid"][0]] = 1
                    return self.json({"code": 0, "data": {"like": True, "coin": True, "fav": True}})
                if form.get("type") != ["1"] or not form.get("oid") or form.get("plat") != ["1"]:
                    return self.json({"code": -400})
                msg = form.get("message", [""])[0]
                if msg == "refuse":
                    return self.json({"code": 12003, "message": "拒绝测试评论"})
                if msg == "测试 & 评论" and "root" not in form and "parent" not in form:
                    counts["post"] += 1
                elif msg == "回复 + 1" and form.get("root") == ["81001"] and form.get("parent") == ["81102"]:
                    counts["reply"] += 1
                else:
                    return self.json({"code": -400})
                return self.json({"code": 0, "data": {"rpid": 99999}})
            if self.path == "/api/v1/play":
                request = json.loads(body)
                clip = request["id"]
                counts["externalPlay:" + clip] += 1
                if clip == "15":
                    quality = request.get("quality", "HD")
                    if quality not in ("HD", "1080P"):
                        return self.send_error(400)
                    return self.json(dict(streamUrl="/media/a.mp4?clip=15", streamType="mp4", durationSec=28,
                                          qualities=[dict(id="1080P", label="1080P", active=quality == "1080P"),
                                                     dict(id="HD", label="720P", active=quality == "HD")]))
                if clip in ("0", "1"):
                    index = request["episodeIndex"]
                    if (clip == "0" and request.get("routeId") != "main" or
                            (clip == "0" or index > 0) and request.get("episodeId") != f"ep-{index}"):
                        return self.send_error(400)
                    return self.json(dict(streamUrl=f"/media/a.mp4?ep={index}", streamType="mp4", durationSec=28,
                                          episodes=self.episodes(1000 if clip == "1" else 3), currentEpisodeIndex=index,
                                          resumePositionSec=28 if index == 1 else 0))
                return self.json(dict(streamUrl="/media/a.mp4?clip=" + clip, streamType="mp4", durationSec=28))
            if self.path.startswith("/x/"):
                cookie_hdrs = self.headers.get_all("Cookie") or []
                if len(cookie_hdrs) > 1:
                    counts["bili_dup_cookie"] += 1
                if any("__abp_" in h for h in cookie_hdrs):
                    counts["bili_token_cookie_leak"] += 1
            if self.path == "/x/passport-tv-login/qrcode/auth_code":
                raw_form = body.decode("utf-8", errors="ignore")
                form = parse_qs(raw_form)
                if not verify_app_signature(raw_form) or form.get("mobi_app") != ["android_hd"]:
                    return self.send_error(403, "Invalid TV QR auth_code signature")
                with bili_nav_lock:
                    bili_nav_state["tv_poll_step"] = 0
                counts["bili_tv_qr"] += 1
                return self.json({"code": 0, "data": {
                    "url": "https://passport.bilibili.com/x/passport-tv-login/h5/qrcode/auth?auth_code=fixture_tv_ac",
                    "auth_code": "fixture_tv_ac",
                }})
            if self.path == "/x/passport-tv-login/qrcode/poll":
                raw_form = body.decode("utf-8", errors="ignore")
                form = parse_qs(raw_form)
                if not verify_app_signature(raw_form) or form.get("auth_code") != ["fixture_tv_ac"]:
                    return self.send_error(403, "Invalid TV QR poll signature")
                with bili_nav_lock:
                    bili_nav_state["tv_poll_step"] += 1
                    step = bili_nav_state["tv_poll_step"]
                if step == 1:
                    return self.json({"code": 86039, "message": "二维码尚未确认"})
                if step == 2:
                    return self.json({"code": 86090, "message": "已扫码"})
                return self.json({"code": 0, "data": {
                    "access_token": "fixture_app_access_key",
                    "refresh_token": "fixture_app_refresh",
                    "expires_in": 15552000,
                    "cookie_info": {
                        "cookies": [
                            {"name": "SESSDATA", "value": "fixture_web_sess,1790000000,abcd*11", "expires": 1999999999, "secure": 1},
                            {"name": "bili_jct", "value": "fixture_csrf", "expires": 1999999999, "secure": 1},
                            {"name": "DedeUserID", "value": "9527001", "expires": 1999999999, "secure": 1},
                        ],
                    },
                }})
            if self.path == "/ack":
                code = self.headers.get("X-Pair-Token", "")
                if role != "spatial" or not code.startswith("w1-") or code in pairing_receipts:
                    return self.send_error(403)
                pairing_receipts[code] = json.loads(body)
                counts["pairingAcks"] += 1
                return self.json({"ok": True})
            if self.path.startswith("/x/click-interface/web/heartbeat"):
                counts["bili_heartbeat"] += 1
                return self.json({"code": 0, "message": "0"})
            if self.path == "/api/spatial/subtitles/resolve":
                payload = json.loads(body) if body else {}
                counts["subtitleResolves"] += 1
                return self.json({
                    "status": "ready",
                    "track": {
                        "id": "fixture-sub",
                        "source_id": payload.get("uri", ""),
                        "kind": "bilingual",
                        "language": "zh-Hans",
                        "cue_count": 2,
                        "vtt_url": "/api/spatial/subtitles/tracks/fixture-sub.vtt",
                        "json_url": "/api/spatial/subtitles/tracks/fixture-sub.json",
                    },
                })
            if self.path == "/api/spatial/jobs":
                payload = json.loads(body)
                if output_profile and payload.get("output_profile") != output_profile:
                    counts["wrongProfile"] += 1
                    return self.send_error(422)
                counts["queuePosts"] += 1
                if replay_id and payload.get("uri") != f"fixture/{replay_id}/queued":
                    counts["unexpectedQueue"] += 1
                if payload.get("quality_preset") == "quality":
                    counts["rtxQualityPreset"] += 1
                ident = "queued-" + hashlib.sha256(payload["uri"].encode()).hexdigest()[:12]
                item = dict(id=ident, title=payload["title"], source=payload["source"], source_uri=payload["uri"],
                            quality_preset=payload.get("quality_preset", "quality"),
                            status="buffering", progress=.32, duration_seconds=duration, buffered_seconds=2,
                            metrics={"realtime_factor": 1.09},
                            retained=False, hls_url="/api/spatial/media/queued/a.m3u8", stereo_mode="sbs", cover_url="/media/a.jpg")
                cache_jobs[ident] = item
                return self.json(item)
            if self.path.endswith("/focus"):
                if self.path in ("/api/spatial/items/rt-a/focus", "/api/spatial/items/rt-b/focus"):
                    counts["realtimeFocus"] += 1
                else:
                    counts["extraFocus"] += 1
                return self.json({"ok": True})
            match = re.fullmatch(r"/api/spatial/items/([^/]+)/(retain|cancel|retry)", self.path)
            if match:
                ident, action = match.groups()
                if ident == "legacy-item": return self.send_error(404)
                if action == "retain":
                    locks[ident] = bool(json.loads(body)["retained"])
                    counts["lock" if locks[ident] else "unlock"] += 1
                    return self.json({"retained": locks[ident]})
                if action == "cancel": removed.add(ident)
                return self.json({"ok": True})
            if urlparse(self.path).path == "/api/spatial/cache/clear-unretained":
                if output_profile and parse_qs(urlparse(self.path).query).get("output_profile") != [output_profile]:
                    counts["wrongProfile"] += 1
                    return self.send_error(422)
                for ident in list(cache_jobs):
                    if not locks.get(ident): removed.add(ident)
                counts["rotationClean"] += 1
                return self.json({"ok": True})
            if self.path in ("/__verification/desktop-pin", "/__verification/desktop-unpin"):
                for ident in (*cache_jobs, "calibration-a"):
                    locks[ident] = self.path.endswith("/desktop-pin")
                return self.json({"ok": True})
            if self.path == "/__verification/finish-queued":
                for item in cache_jobs.values(): item.update(status="ready_full", progress=1., buffered_seconds=duration)
                return self.json({"ok": True})
            if self.path == "/__verification/partial-queued":
                for item in cache_jobs.values(): item.update(status="ready_partial", buffered_seconds=9)
                return self.json({"ok": True})
            if self.path == "/__verification/buffering":
                for item in cache_jobs.values(): item.update(status="buffering", buffered_seconds=2)
                return self.json({"ok": True})
            if self.path == f"/api/movies/{movie_id}/toggle":
                if role == "avm" and self.headers.get("X-Access-Token") != "abplayer-loopback-fixture":
                    return self.send_error(401)
                counts["localFavorite"] ^= 1
                return self.json({"favorite": bool(counts["localFavorite"])})
            if self.path in ("/__verification/break-stream", "/__verification/restore-stream"):
                counts["brokenMedia"] = int(self.path.endswith("break-stream"))
                counts["faultArmed"] = 1
                return self.json({"ok": True})
            if self.path == "/__verification/publish-progressive":
                counts["publishProgressive"] = 1
                return self.json({"ok": True})
            if self.path == "/__verification/publish-round3":
                counts["publishRound3"] = 1
                return self.json({"ok": True})
            if self.path == "/__verification/clear-round3":
                counts["publishRound3"] = 0
                return self.json({"ok": True})
            if self.path == "/__verification/advance-event":
                counts["eventReleased"] = 1
                return self.json({"ok": True})
            if self.path == "/__verification/advance-switch":
                counts["switchPublished"] = 1
                return self.json({"ok": True})
            if self.path in ("/__verification/spatial-offline", "/__verification/spatial-online"):
                counts["spatialOffline"] = int(self.path.endswith("spatial-offline"))
                return self.json({"ok": True})
            pc_id = (1 << 30) + 2
            if self.path in (f"/api/quest/folder-playback/{pc_id}", "/api/quest/state/pc-folder"):
                if role == "spatial" or self.headers.get("X-Access-Token") != "abplayer-loopback-fixture":
                    return self.send_error(401)
                req = json.loads(body)
                if req.get("file_id") != pc_id:
                    return self.send_error(409)
                if self.path == "/api/quest/state/pc-folder":
                    if req.get("ended") and req.get("position", 0) > 0:
                        counts["pcFolderState"] += 1
                    return self.json(dict(ok=True, file_id=pc_id))
                if req.get("player") != "internal":
                    return self.send_error(400)
                counts["pcFolderTickets"] += 1
                part = dict(file_id=pc_id, filename="Trip-2-SBS.mp4", media_path=folder_media)
                return self.json(dict(library_id=library_id, movie_id=pc_id, state_path="/api/quest/state/pc-folder",
                                      position=0, start_index=0, scrub_preview=True, files=[part], **part))
            state_match = re.fullmatch(r"/api/quest/state/([^/]+)", self.path)
            if state_match:
                if role == "avm" and self.headers.get("X-Access-Token") != "abplayer-loopback-fixture":
                    return self.send_error(401)
                sid = state_match.group(1)
                session_fid = avm_sessions.get(sid)
                if session_fid is None:
                    return self.send_error(404)
                snap = json.loads(body)
                body_fid = snap.get("file_id")
                if body_fid not in (None, 0, session_fid):
                    counts["avmStateMismatch"] += 1
                    return self.send_error(409, f"session bound to {session_fid}, got {body_fid}")
                pos = float(snap.get("position") or 0.0)
                if snap.get("finished"):
                    avm_saved["positions"][session_fid] = 0.0
                elif pos > 0:
                    avm_saved["positions"][session_fid] = pos
                    avm_saved["file_id"] = session_fid
                if snap["watched_sec"] > 0 and session_fid in (17, 18):
                    counts["watchSnapshots"] += 1
                if snap["ended"] and snap["finished"] and session_fid == 18:
                    counts["playlistFinished"] += 1
                return self.json({"ok": True, "file_id": session_fid})
            if self.path != f"/api/quest/playback/{movie_id}":
                return self.send_error(404)
            if role == "spatial": return self.send_error(404)
            if role == "avm" and self.headers.get("X-Access-Token") != "abplayer-loopback-fixture":
                return self.send_error(401)
            req = json.loads(body) if body else {}
            files = [
                {"media_path": "/missing-first-part", "file_id": 16},
                {"media_path": primary_media, "file_id": 17},
                {"media_path": tail_media, "file_id": 18},
            ]
            req_fid = int(req.get("file_id") or 0)
            if req_fid == 17: counts["partTwoRequested"] += 1
            target_fid = req_fid if req_fid > 0 else avm_saved["file_id"]
            start_index = next((i for i, f in enumerate(files) if f["file_id"] == target_fid), 1)
            active_fid = files[start_index]["file_id"]
            active_media = files[start_index]["media_path"]
            if "start_at" in req and req["start_at"] is not None:
                pos = float(req["start_at"])
            else:
                pos = float(avm_saved["positions"].get(active_fid, 0.0))
            counts["avmTickets"] += 1
            sid = f"s{counts['avmTickets']}"
            avm_sessions[sid] = active_fid
            self.json({"movie_id": movie_id, "file_id": active_fid, "media_path": active_media,
                       "state_path": f"/api/quest/state/{sid}", "library_id": library_id,
                       "position": pos, "start_index": start_index, "files": files, "scrub_preview": True})

        def do_HEAD(self):
            self.do_GET()

        def do_DELETE(self):
            match = re.fullmatch(r"/api/spatial/items/([^/]+)",self.path)
            if not match: return self.send_error(404)
            removed.add(match[1])
            return self.json({"ok":True})

        def live_chat(self):
            # Loopback-only WebSocket. Exercise the same join and zlib framing as a live room.
            challenge = self.headers["Sec-WebSocket-Key"] + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"
            accept = base64.b64encode(hashlib.sha1(challenge.encode()).digest()).decode()
            self.wfile.write(("HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n"
                              f"Sec-WebSocket-Accept: {accept}\r\n\r\n").encode())
            self.close_connection = True
            self.connection.settimeout(12)
            def packet(op, body, version=1):
                return struct.pack("!IHHII", len(body)+16, 16, version, op, 1) + body
            def send(payload):
                self.wfile.write(b"\x82\x7e" + struct.pack("!H", len(payload)) + payload if len(payload) >= 126
                                 else bytes((130, len(payload))) + payload)
            try:
                header = self.rfile.read(2)
                if not header or header[0] != 130 or not header[1] & 128:
                    return
                size = header[1] & 127
                if size == 126:
                    size = int.from_bytes(self.rfile.read(2), "big")
                if size > 8192 or size < 16:
                    return
                mask = self.rfile.read(4)
                frame = bytes(b ^ mask[i % 4] for i, b in enumerate(self.rfile.read(size)))
                auth = json.loads(frame[16:])
                if int.from_bytes(frame[8:12], "big") != 7 or auth.get("roomid") != 8866 or auth.get("key") != "local-fixture":
                    return
                counts["liveJoin"] += 1
                send(packet(8, b'{"code":0}'))
                event = lambda msg: packet(5, json.dumps(dict(cmd="DANMU_MSG", info=[[0,1,25,16777215],msg])).encode(), 0)
                send(packet(5, zlib.compress(event("直播弹幕一") + event("直播弹幕二")), 2))
                self.rfile.read(1)
            except OSError:
                pass

        def do_GET(self):
            parsed = urlparse(self.path)
            if parsed.path.startswith("/x/"):
                cookie_hdrs = self.headers.get_all("Cookie") or []
                if len(cookie_hdrs) > 1:
                    counts["bili_dup_cookie"] += 1
                if any("__abp_" in h for h in cookie_hdrs):
                    counts["bili_token_cookie_leak"] += 1
            if role in (None, "avm"):
                if perf and counts["spatialOffline"]:
                    counts["outage"] += 1
                    if counts["dropConnections"]:
                        # Close only the replay server's incoming test socket without an HTTP response.
                        self.close_connection = True
                        return
                    return self.send_error(503)
                if parsed.path == "/api/health":
                    if pico_perf and counts["outage"]:
                        counts["wave3Recovered"] += 1
                    return self.json(dict(ok=True, library_id=library_id))
            query = parse_qs(parsed.query)
            if parsed.path == "/x/v3/fav/folder/created/list-all" and "rid" in query:
                if query.get("up_mid") != ["9527001"] or query.get("type") != ["2"]:
                    return self.json({"code": -101})
                return self.json({"code": 0, "data": {"list": [
                    {"id": 202, "attr": 2, "mid": 9527001, "fav_state": 1},
                    {"id": 101, "attr": 1, "mid": 9527001, "fav_state": counts["fav:" + query["rid"][0]]}]}})
            if parsed.path in ("/x/v2/reply/wbi/main", "/x/v2/reply/reply"):
                def comment(cid, text, replies=0):
                    return {"rpid": cid, "member": {"uname": "观众" + str(cid % 100)},
                            "content": {"message": text}, "like": 12, "rcount": replies}
                if query.get("type") != ["1"] or not query.get("oid"):
                    return self.json({"code": -400})
                if parsed.path.endswith("/reply"):
                    if query.get("root") != ["81001"] or query.get("pn") != ["1"]:
                        return self.json({"code": -400})
                    return self.json({"code": 0, "data": {"page": {"count": 1, "size": 20},
                        "replies": [comment(81102, "回复这条评论试试")]}})
                if not verify_wbi_signature(parsed.query):
                    return self.send_error(403)
                second = json.loads(query["pagination_str"][0])["offset"] == "next"
                rows = [comment(81009, "第二页")] if second else [
                    comment(81001, "这个场景看纪录片很舒服，坐着看也能轻松调整进度。", 1),
                    comment(81002, "视频的色彩和声音都很不错。"),
                    comment(81003, "下一个场景能做成雨夜的书房吗？"),
                    comment(81004, "支持一下！")]
                return self.json({"code": 0, "data": {"replies": rows,
                    "cursor": {"is_end": second, "pagination_reply": {"next_offset": "next"}}}})
            if parsed.path == "/sub" and self.headers.get("Sec-WebSocket-Key"):
                return self.live_chat()
            live_origin = f"http://127.0.0.1:{self.server.server_port}"
            if parsed.path == "/xlive/web-room/v1/index/getDanmuInfo":
                if query.get("id") != ["8866"] or not query.get("w_rid"):
                    return self.send_error(400)
                return self.json(dict(code=0, data=dict(token="local-fixture",
                    host_list=[dict(host="127.0.0.1", wss_port=self.server.server_port)])))
            if parsed.path in ("/xlive/web-interface/v1/index/getList", "/xlive/web-ucenter/v1/xfetter/GetWebList"):
                card = dict(roomid=8866, title="湖畔音乐会", uname="测试主播", uid=802, cover=live_origin+"/media/a.jpg")
                if "xfetter" in parsed.path:
                    if "SESSDATA=" not in self.headers.get("Cookie", ""):
                        return self.json(dict(code=-101))
                    counts["liveFollowing"] += 1
                    return self.json(dict(code=0, data=dict(rooms=[dict(card, roomid=0, room_id=8866, live_status=1),
                                                                   dict(card, roomid=9911, live_status=0)])))
                return self.json(dict(code=0, data=dict(recommend_room_list=[card], room_list=[
                    dict(module_info=dict(title="音乐"), list=[card]),
                    dict(module_info=dict(title="游戏"), list=[dict(card, roomid=8867, title="游戏直播")])])))
            if parsed.path in ("/room/v1/Room/get_info", "/room/v1/Room/room_init"):
                return self.json(dict(code=0, data=dict(room_id=8866, live_status=0 if query["id"] == ["88"] else 1,
                    title="湖畔音乐会", user_cover=live_origin+"/media/a.jpg", uid=802)))
            if parsed.path == "/xlive/web-room/v2/index/getRoomPlayInfo":
                if query.get("room_id") != ["8866"]:
                    return self.send_error(400)
                counts["livePlay"] += 1
                # Requesting original is deliberately downgraded. The UI must show the actual response.
                current = 150 if query.get("qn") == ["150"] else 250
                labels = [dict(qn=10000,desc="原画"),dict(qn=250,desc="超清"),dict(qn=150,desc="高清")]
                codec = dict(current_qn=current, accept_qn=[10000,250,150], codec_name="avc",
                             base_url="/media/a.m3u8", url_info=[dict(host="https://untrusted.invalid",extra=""),
                             dict(host=live_origin, extra=f"?qn={current}")])
                stream = dict(protocol_name="http_hls", format=[dict(format_name="ts", codec=[codec])])
                return self.json(dict(code=0, data=dict(live_status=1,playurl_info=dict(
                    playurl=dict(g_qn_desc=labels, stream=[stream])))))
            if parsed.path == "/api/v1/modes":
                return self.json({"modes": [dict(id="clips", name="Clips", isVertical=True)]})
            if parsed.path == "/api/v1/auth/status":
                return self.json({"modes": {}})
            if parsed.path == "/api/v1/modes/clips/channels":
                return self.json({"channels": [dict(id="latest", title="Latest", kind="grid"),
                                               dict(id="mine", title="Mine", kind="mine"),
                                               dict(id="quick", title="Quick", kind="short_feed")]})
            if parsed.path == "/api/v1/modes/clips/detail" and query.get("id") == ["0"]:
                return self.json(dict(card=dict(id="0", title="Series"),
                                      routes=[dict(id="main", name="Main", episodes=self.episodes())]))
            if parsed.path == "/api/v1/modes/clips/feed":
                cursor = query.get("cursor", [""])[0]
                channel = query.get("channel", [""])[0]
                if channel == "quick" and "filter" not in query and cursor in ("", "next"):
                    start, stop = (60, 80) if cursor else (0, 60)
                    cards = [dict(id=str(100+i), title=f"Quick {i}", cover="/api/cover/17",
                                  aspect=("9:16", "16:9", "3:4", "1:1", "9:16")[i % 5]) for i in range(start, stop)]
                    return self.json(dict(items=cards, hasMore=not cursor, nextCursor="" if cursor else "next"))
                if channel == "author:uid" and "filter" not in query:
                    return self.json(dict(items=[dict(id="90", title="Creator post")]))
                if channel == "mine":
                    filters = [dict(key="tab", label="个人中心", options=[
                        dict(value="", label="关注的人"), dict(value="likes", label="喜欢"),
                        dict(value="collect", label="收藏")])]
                    tab = parse_qs(query.get("filter", [""])[0]).get("tab", [""])[0]
                    if not tab and not cursor:
                        return self.json(dict(filters=filters, items=[dict(id="user:uid", authorId="uid", title="Creator")]))
                    if tab == "likes" and cursor in ("", "likes#2"):
                        start = 43 if cursor else 40
                        return self.json(dict(filters=filters, hasMore=not cursor, nextCursor="" if cursor else "likes#2",
                                              items=[dict(id=str(i), title=f"Like {i}") for i in range(start, start + 3)]))
                    if tab == "collect" and not cursor:
                        return self.json(dict(filters=filters, items=[dict(id="80", title="Saved")]))
                    return self.send_error(400)
                counts["externalPage:" + cursor] += 1
                if cursor == "retry" and counts["externalPage:retry"] == 1:
                    return self.send_error(503)
                start, stop, after = {"": (0, 20, "overlap"), "overlap": (18, 20, "more"),
                                      "more": (19, 26, "retry"), "retry": (26, 32, "tail"),
                                      "tail": (32, 38, "")}[cursor]
                cards = [dict(id=str(i), title=f"Clip {i}", author="Fixture", avatar="/media/a.jpg", totalEpisodes=3 if i == 0 else 0,
                              isLive=i == 36, cover="/api/cover/17") for i in range(start, stop)]
                return self.json(dict(items=cards, hasMore=bool(after), nextCursor=after))
            if re.match(r"/api/(movies|cover)/107374182[56]\b", parsed.path):
                counts["pcFolderLeak"] += 1
                return self.send_error(404)
            photo = re.fullmatch(r"/api/(quest|spatial)/photos/([1-9][0-9]?)", parsed.path)
            if photo:
                from PIL import Image
                stereo = photo[1] == "spatial"
                if (role != ("spatial" if stereo else "avm") or query.get("library") != [library_id]
                        or self.headers.get("X-Access-Token") != "abplayer-loopback-fixture"):
                    return self.send_error(401)
                thumb = query.get("thumb") == ["true"]
                counts["photoThumb" if thumb else "photoStereo" if stereo else "photoMono"] += 1
                expected = {"library"}
                if output_profile == "pico_space_pro" and not thumb:
                    expected.add("max_edge")
                    if query.get("max_edge") != ["4096" if stereo else "8192"]:
                        counts["wrongPhotoSize"] += 1
                        return self.send_error(400)
                if stereo and (set(query) != expected or photo[2] == "1" and counts["photoStereo"] != 1):
                    return self.send_error(400)
                if stereo and photo[2] == "2":
                    counts["photoStereoBusy"] += 1
                    return self.send_error(429)
                width, height = (180, 320) if photo[2] == "2" else (320, 180)
                image = Image.new("RGB", (width * (2 if stereo else 1), height), "red")
                if stereo:
                    image.paste("blue", (width, 0, width * 2, height))
                elif not thumb:
                    from PIL import ImageDraw
                    draw = ImageDraw.Draw(image)
                    draw.rectangle((0, 0, width, height // 2), "#86c9ff")
                    draw.rectangle((0, height // 2, width, height), "#4b7244")
                    draw.ellipse((width // 4, height // 5, 3 * width // 4, 4 * height // 5), "#ffab20")
                    draw.line((0, height, width // 2, height // 2), fill="white", width=3)
                out = io.BytesIO()
                image.save(out, "JPEG")
                data = out.getvalue()
                self.send_response(200)
                self.send_header("Content-Type", "image/jpeg")
                if stereo:
                    self.send_header("X-Photo-Model", "v3" if photo[2] == "1" else "v2")
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                self.wfile.write(data)
                return
            if parsed.path in ("/api/quest/folders", "/api/quest/photo-folders"):
                if role == "spatial" or self.headers.get("X-Access-Token") != "abplayer-loopback-fixture":
                    return self.send_error(401)
                if set(query) - {"folder_id", "offset", "limit"} or query.get("limit") != ["60"]:
                    return self.send_error(400)
                fid = query.get("folder_id", [""])[0]
                offset = int(query["offset"][0])
                name = parent = ""
                if parsed.path == "/api/quest/photo-folders":
                    if fid not in ("", "dd"):
                        return self.send_error(404)
                    rows = ([dict(kind="photo", name=f"Photo {n}.jpg", photo_id=n, size=21000) for n in range(1, 62)]
                            if fid else [dict(kind="folder", name="相册", folder_id="dd")])
                elif not fid:
                    rows = [dict(kind="folder", name="旅行", folder_id="aa"),
                            dict(kind="folder", name="备份", folder_id="bb", offline=True)]
                elif fid == "bb":
                    return self.send_error(503)
                elif fid == "aa":
                    name = "旅行"
                    rows = [dict(kind="folder", name=f"Day {n+1}", folder_id=f"cc{n:02x}") for n in range(61)]
                elif fid == "cc3c":
                    name, parent = "Day 61", "aa"
                    rows = [dict(kind="file", name=f"Trip-{n}-SBS.mp4", file_id=(1<<30)+n, movie_id=(1<<30)+n,
                                 size=5_000_000_000) for n in (1, 2)]
                else:
                    return self.send_error(404)
                counts["pcFolderPages"] += 1
                return self.json(dict(library_id=library_id, folder_id=fid, name=name, parent_id=parent, offset=offset,
                                      limit=60, total=len(rows), scanning=False, entries=rows[offset:offset+60]))
            if self.path == "/pair" and role == "spatial":
                code = self.headers.get("X-Pair-Token", "")
                if not code.startswith("w1-") or code in pairing_receipts:
                    return self.send_error(403)
                packet = dict(version=1, protocol_version=2, session_id="session-" + code,
                              desktop_id="a7f8d2c6-2b73-45c1-bdea-43e63dba8481",
                              desktop_name="Renamed" if code == "w1-retry" else "Fixture")
                if code != "w1-cookie":
                    packet.update(avm_origin=f"http://127.0.0.1:{self.server.avm_port}",
                                  avm_token="invalid" if code == "w1-bad" else "abplayer-loopback-fixture")
                if code in ("w1-reject", "w1-partial", "w1-change"):
                    host = "localhost" if code == "w1-change" else "127.0.0.1"
                    packet.update(spatial_origin=f"http://{host}:{self.server.server_port}")
                if code in ("w1-partial", "w1-cookie"):
                    packet.update(bilibili_cookie="SESSDATA=fixture-expired")
                if code == "w1-noavm":
                    packet.update(avm_enabled=False)
                if code == "w1-reavm":
                    packet.update(avm_enabled=True)
                return self.json(packet)
            if self.path == "/__verification/pairing":
                return self.json(pairing_receipts)
            if parsed.path == "/__verification/bili_nav_mode":
                mode = (query.get("mode", ["normal"])[0] or "normal").strip()
                with bili_nav_lock:
                    bili_nav_state["mode"] = mode
                    bili_nav_state["once_unauth"] = (mode == "once_unauth_then_ok")
                    bili_nav_state["race_step"] = 0
                return self.json({"ok": True, "mode": mode})
            if parsed.path == "/__verification/bili_toview_mode":
                mode = (query.get("mode", ["normal"])[0] or "normal").strip()
                with bili_nav_lock:
                    bili_nav_state["toview_mode"] = mode
                return self.json({"ok": True, "mode": mode})
            if parsed.path == "/__verification/bili_app_rcmd_mode":
                mode = (query.get("mode", ["normal"])[0] or "normal").strip()
                with bili_nav_lock:
                    bili_nav_state["app_rcmd_mode"] = mode
                return self.json({"ok": True, "mode": mode})
            if parsed.path == "/__verification/bili_counts":
                with bili_nav_lock:
                    return self.json({
                        "bili_nav": counts["bili_nav"],
                        "bili_dup_cookie": counts["bili_dup_cookie"],
                        "bili_toview": counts["bili_toview"],
                    })
            if self.path == "/api/quest/verify":
                if role != "avm" or self.headers.get("X-Access-Token") != "abplayer-loopback-fixture":
                    return self.send_error(401)
                counts["pairingAvmVerified"] += 1
                return self.json(dict(ok=True, library_id=library_id))
            if self.path == "/api/spatial/health":
                if role != "spatial" or self.headers.get("X-Access-Token") != "abplayer-loopback-fixture":
                    return self.send_error(403)
                return self.json(dict(ok=True, avm_library_match=True, avm_library_id=library_id,
                                      capabilities={"bilingual_translate": False}))
            if parsed.path == "/api/spatial/subtitles/tracks/fixture-sub.json":
                return self.json({
                    "version": 1,
                    "id": "fixture-sub",
                    "source_id": "fixture",
                    "kind": "bilingual",
                    "language": "zh-Hans",
                    "translation_language": "en",
                    "cues": [
                        {"id": "1", "start_ms": 0, "end_ms": 15000, "text": "立体字幕实时同步校准", "translation": "Stereo subtitle live calibration"},
                        {"id": "2", "start_ms": 15000, "end_ms": 40000, "text": "第二句双语立体字幕", "translation": "Second bilingual stereo cue"},
                    ],
                })
            def bili_archive_rows(term=""):
                origin = f"http://127.0.0.1:{18791 if replay_id else self.server.server_port}"
                rows = []
                for idx, name in enumerate(bili_names):
                    title = name.capitalize() + " calibration"
                    if term and term not in title.lower():
                        continue
                    bvid = bili_bvids[name]
                    dur = bili_duration(name)
                    rows.append({
                        "bvid": bvid,
                        "aid": 1000000 + idx,
                        "cid": 2000000 + idx,
                        "goto": "av",
                        "uri": source_uri("bilibili", name),
                        "title": title,
                        "pic": origin + "/media/a.jpg",
                        "duration": dur,
                        "owner": {
                            "mid": 9000 + idx,
                            "name": "影像校准组" if name == "plain" else "Fixture",
                            "face": origin + "/media/a.jpg",
                        },
                    })
                return rows

            if parsed.path == "/x/web-interface/archive/related":
                if not query.get("aid", [""])[0].isdigit():
                    return self.json({"code": -400})
                rows = bili_archive_rows()
                return self.json({"code": 0, "data": [rows[0], {}, rows[0]] + rows[1:]})

            if preset == "pico-bili":
                origin = f"http://127.0.0.1:{18791 if replay_id else self.server.server_port}"
                if parsed.path == "/x/passport-login/web/qrcode/generate":
                    counts["bili_qr_generate"] += 1
                    key = "fixture-q" + str(len(qr_polls) + 1)
                    qr_polls[key] = 0
                    return self.json({"code": 0, "data": {"qrcode_key": key, "url": origin + "/login/" + key}})
                if parsed.path == "/x/passport-login/web/qrcode/poll":
                    counts["bili_qr_poll"] += 1
                    key = query.get("qrcode_key", [""])[0]
                    if key not in qr_polls:
                        return self.json({"code": 0, "data": {"code": 86038}})
                    index = qr_polls[key]
                    qr_polls[key] += 1
                    if key == "fixture-q1":
                        return self.json({"code": 0, "data": {"code": (86101, 86090, 86038)[min(index, 2)]}})
                    url = origin + "/callback?SESSDATA=fixture_web_sess&bili_jct=fixture_csrf&DedeUserID=9527001"
                    return self.json({"code": 0, "data": {"code": 0, "url": url}})
                if parsed.path == "/main/suggest":
                    counts["bili_suggest"] += 1
                    tags = [{"value": "plain calibration"}, {"value": "plain cinema"}] if query.get("term") == ["plain"] else []
                    return self.json({"code": 0, "result": {"tag": tags}})
                if parsed.path in ("/x/v3/fav/folder/created/list", "/x/v3/fav/folder/created/list-all",
                                   "/x/v3/fav/resource/list"):
                    if "SESSDATA=fixture_web_sess" not in self.headers.get("Cookie", ""):
                        return self.json({"code": -101})
                    if parsed.path.startswith("/x/v3/fav/folder/"):
                        counts["bili_fav_folders"] += 1
                        if query.get("up_mid") != ["9527001"]:
                            return self.send_error(400, "Expected fixture user")
                        if parsed.path.endswith("/created/list") and query.get("pn") != ["1"]:
                            return self.send_error(400, "Unexpected favorite folder page")
                        folder = {"id": 101, "title": "回放收藏", "media_count": 2}
                        return self.json({"code": 0, "data": {"count": 1, "has_more": False, "list": [folder]}})
                    if query.get("order") != ["mtime"] or query.get("platform") != ["web"]:
                        return self.send_error(400, "Missing web favorite parameters")
                    counts["bili_fav_items"] += 1
                    if query.get("media_id") != ["101"] or query.get("pn") not in (["1"], ["2"]):
                        return self.send_error(400, "Invalid fixture page")
                    first = query["pn"] == ["1"]
                    rows = bili_archive_rows()
                    row = rows[0 if first else 1]
                    items = [{**row, "upper": row["owner"], "cover": row["pic"]}, {**rows[2], "attr": 9}]
                    return self.json({"code": 0, "data": {"medias": items, "has_more": first}})
            if parsed.path == "/x/frontend/finger/spi":
                counts["bili_spi"] += 1
                return self.json({"code": 0, "data": {"b_3": "fixture-buvid3", "b_4": "fixture-buvid4"}})
            def has_valid_bili_auth_cookie():
                hdrs = self.headers.get_all("Cookie") or []
                if len(hdrs) != 1 or "," in hdrs[0]:
                    return False
                for part in hdrs[0].split(";"):
                    if "=" not in part:
                        continue
                    k, v = part.split("=", 1)
                    if k.strip() == "SESSDATA" and v.strip().startswith("fixture_web_sess"):
                        return True
                return False

            if parsed.path == "/x/web-interface/nav":
                with bili_nav_lock:
                    counts["bili_nav"] += 1
                    mode = bili_nav_state["mode"]
                    emit_once_unauth = (mode == "once_unauth_then_ok" and bili_nav_state["once_unauth"])
                    if emit_once_unauth:
                        bili_nav_state["once_unauth"] = False
                    race_seq = 0
                    if mode == "concurrent_stale_confirm":
                        bili_nav_state["race_step"] += 1
                        race_seq = bili_nav_state["race_step"]
                if mode == "concurrent_stale_confirm":
                    if race_seq == 1:
                        return self.json({"code": -101, "message": "账号未登录"})
                    if race_seq == 2:
                        time.sleep(0.45)
                        return self.json({"code": -101, "message": "账号未登录"})
                    # Call #3+ returns healthy login immediately while call #2 is still delayed
                if mode == "risk_352":
                    return self.json({"code": -352, "message": "风控校验失败"})
                if mode == "captive_json":
                    return self.json({"portal": "wifi_login_required"})
                if mode == "captive_str_code":
                    return self.json({"code": "WIFI_LOGIN", "data": {"isLogin": "no", "mid": "bad"}})
                if mode == "http_412":
                    body = json.dumps({"code": -412, "message": "请求被拦截"}).encode()
                    self.send_response(412)
                    self.send_header("Content-Type", "application/json")
                    self.send_header("Content-Length", str(len(body)))
                    self.end_headers()
                    if self.command != "HEAD":
                        self.wfile.write(body)
                    return
                if emit_once_unauth:
                    return self.json({"code": -101, "message": "账号未登录"})
                if mode == "unauth":
                    return self.json({"code": -101, "message": "账号未登录"})
                cookie_hdr = self.headers.get("Cookie", "")
                if "SESSDATA=fixture-expired" in cookie_hdr:
                    counts["bili_login_rejected"] += 1
                if has_valid_bili_auth_cookie():
                    counts["bili_login_ok"] += 1
                    return self.json({"code": 0, "data": {
                        "isLogin": True,
                        "mid": 9527001,
                        "uname": "Quest直登测试员",
                        "vipStatus": 1,
                        "vipType": 2,
                        "wbi_img": {
                            "img_url": "https://i0.hdslb.com/bfs/wbi/7cd084941338484aae1ad9425b84077c.png",
                            "sub_url": "https://i0.hdslb.com/bfs/wbi/4932caff0ff746eab6f01bf08b70ac45.png",
                        },
                    }})
                return self.json({"code": 0, "data": {
                    "isLogin": False,
                    "wbi_img": {
                        "img_url": "https://i0.hdslb.com/bfs/wbi/7cd084941338484aae1ad9425b84077c.png",
                        "sub_url": "https://i0.hdslb.com/bfs/wbi/4932caff0ff746eab6f01bf08b70ac45.png",
                    },
                }})
            if parsed.path == "/x/v2/feed/index":
                if not verify_app_signature(parsed.query) or query.get("access_key") != ["fixture_app_access_key"]:
                    return self.send_error(403, "Invalid App feed signature or access_key")
                if self.headers.get("Cookie"):
                    return self.send_error(400, "App feed must not send Web Cookie header")
                if not (self.headers.get("buvid", "").startswith("XY") and self.headers.get("app-key") == "android_hd" and self.headers.get("x-bili-mid") == "9527001"):
                    return self.send_error(400, "Missing App feed headers")
                with bili_nav_lock:
                    app_mode = bili_nav_state["app_rcmd_mode"]
                if app_mode == "fail":
                    return self.json({"code": -101, "message": "token invalid"})
                origin = f"http://127.0.0.1:{18791 if replay_id else self.server.server_port}"
                idx_val = query.get("idx", ["0"])[0]
                pull_val = query.get("pull", [""])[0]
                counts["bili_app_rcmd"] += 1
                if idx_val == "0" and pull_val == "true":
                    counts["bili_app_rcmd_p1"] += 1
                    items = [
                        {
                            "card_type": "small_cover_v2",
                            "card_goto": "av",
                            "goto": "av",
                            "can_play": 1,
                            "param": "117834004828502",
                            "title": "手机App推荐校准视频1",
                            "cover": origin + "/media/a.jpg",
                            "cover_left_text_1": "37.1万",
                            "cover_left_icon_1": 1,
                            "cover_left_1_content_description": "37.1万观看",
                            "cover_left_text_2": "470",
                            "cover_left_icon_2": 3,
                            "cover_left_2_content_description": "470弹幕",
                            "cover_right_text": "2:15",
                            "args": {"up_id": 778899, "up_name": "App推荐UP", "aid": 117834004828502},
                            "player_args": {"aid": 117834004828502, "cid": 44693523305, "duration": 135},
                        },
                        {
                            "card_type": "cm_v2",
                            "card_goto": "ad_av",
                            "goto": "av",
                            "can_play": 1,
                            "ad_info": {"creative_id": 999},
                            "param": "999999",
                            "title": "应被过滤的推广广告",
                            "cover": origin + "/media/a.jpg",
                        },
                        {
                            "card_type": "small_cover_v2",
                            "card_goto": "av",
                            "goto": "av",
                            "can_play": 0,
                            "param": "888888",
                            "title": "不可播放视频应被过滤",
                            "cover": origin + "/media/a.jpg",
                        },
                    ]
                elif idx_val == "1" and pull_val == "false":
                    counts["bili_app_rcmd_p2"] += 1
                    items = [
                        {
                            "card_type": "small_cover_v2",
                            "card_goto": "av",
                            "goto": "av",
                            "can_play": 1,
                            "param": "170001",
                            "title": "手机App推荐第二页",
                            "cover": origin + "/media/a.jpg",
                            "cover_left_text_1": "8500",
                            "cover_left_icon_1": 1,
                            "cover_left_text_2": "999",
                            "cover_left_icon_2": 4,
                            "cover_right_text": "1:00",
                            "args": {"up_id": 123456, "up_name": "App推荐UP2", "aid": 170001},
                            "player_args": {"aid": 170001, "cid": 10001, "duration": 60},
                        },
                    ]
                else:
                    return self.send_error(400, f"Unexpected App feed pagination idx={idx_val} pull={pull_val}")
                return self.json({"code": 0, "data": {"items": items}})
            if parsed.path in ("/x/web-interface/wbi/index/top/feed/rcmd", "/x/web-interface/index/top/rcmd"):
                if parsed.path.startswith("/x/web-interface/wbi/"):
                    if not verify_wbi_signature(parsed.query):
                        return self.send_error(403, "Invalid WBI signature")
                    if (query.get("feed_version") != ["V8"] or query.get("homepage_ver") != ["1"] or
                            query.get("fresh_type") != ["4"] or query.get("web_location") != ["1430650"]):
                        return self.send_error(400, "Missing Web V8 recommend parameters")
                    if query.get("last_showlist", [""])[0].startswith("av_"):
                        counts["bili_rcmd_web_v8_showlist"] += 1
                    counts["bili_wbi_signed"] += 1
                counts["bili_rcmd"] += 1
                return self.json({"code": 0, "data": {"item": bili_archive_rows()}})
            if parsed.path == "/x/web-interface/popular":
                counts["bili_popular"] += 1
                return self.json({"code": 0, "data": {"list": bili_archive_rows(), "no_more": True}})
            def season_row(kind, offset=0):
                return {"season_id": 48000 + kind + offset, "season_type": kind,
                        "title": '<em class="keyword">校准</em>片', "badge": "大会员",
                        "cover": f"http://127.0.0.1:{18791 if replay_id else self.server.server_port}/media/a.jpg"}

            if parsed.path == "/pgc/season/index/result":
                kind = int(query["season_type"][0])
                page = int(query["page"][0])
                if page > 2 or kind not in (1, 2, 3, 4, 5, 7):
                    return self.json({"code": -404, "data": None})
                return self.json({"code": 0, "data": {"has_next": int(kind == 1 and page == 1),
                    "list": [None, {"season_id": 0}, season_row(kind, (page - 1) * 10)]}})
            if parsed.path in ("/x/web-interface/ranking/v2", "/x/web-interface/dynamic/region", "/x/web-interface/newlist"):
                if query.get("rid"):
                    counts["partition"] += 1
                rows = [{**r, "duration": max(18, r["duration"])} for r in bili_archive_rows()]
                # Disjoint, full short-video channels expose first-tag starvation and page replays.
                rid = int(query.get("rid", ["0"])[0])
                if rid == 129 and not parsed.path.endswith("/newlist"):
                    return self.json({"code": -404, "data": None})
                if rid >= 1000 or (parsed.path.endswith("/newlist") and query.get("ps") == ["32"]):
                    for i, row in enumerate(rows):
                        bv = f"BV1s{rid:04d}{i:04d}"
                        row.update(bvid=bv, uri=f"https://www.bilibili.com/video/{bv}",
                                   owner={**row["owner"], "mid": rid * 100 + i})
                if parsed.path == "/x/web-interface/ranking/v2":
                    # Empty music ranking must fall back to its own latest feed.
                    return self.json({"code": 0, "data": {"list": [] if rid == 1003 else rows}})
                return self.json({"code": 0, "data": {"archives": rows}})
            if parsed.path in ("/x/web-interface/wbi/search/all/v2", "/x/web-interface/search/all/v2"):
                if query.get("keyword") == ["plain"]:
                    return self.json({"code": -404, "data": None})
                counts["bili_search"] += 1
                return self.json({"code": 0, "data": {"numPages": 2, "result": [
                    {"result_type": "video", "data": bili_archive_rows("plain")},
                    {"result_type": "media_ft", "data": [season_row(2)]},
                    {"result_type": "media_bangumi", "data": [season_row(1)]},
                    {"result_type": "bili_user", "data": [season_row(3)]}]}})
            if parsed.path in ("/x/web-interface/wbi/search/type", "/x/web-interface/search/type"):
                counts["bili_search"] += 1
                if query.get("search_type") == ["media_ft"]:
                    return self.json({"code": 0, "data": {"result": [season_row(3), season_row(2)], "numPages": 1}})
                if query.get("search_type") == ["media_bangumi"]:
                    return self.json({"code": 0, "data": {"result": [season_row(4), season_row(1)], "numPages": 1}})
                term = query.get("keyword", [""])[0].lower()
                rows = [{**r, "author": r["owner"]["name"]} for r in bili_archive_rows(term)]
                return self.json({"code": 0, "data": {"result": rows, "numPages": 1}})
            if parsed.path == "/x/player/videoshot":
                cid = query.get("cid", [""])[0]
                if (query.get("index") != ["1"] or query.get("bvid") != [bili_bvids["plain"]] or
                        cid not in ("2000000", "3000000") or self.headers.get("X-Access-Token")):
                    return self.send_error(400)
                origin = f"http://127.0.0.1:{18791 if replay_id else self.server.server_port}"
                return self.json({"code": 0, "data": {"img_x_len": 2, "img_y_len": 2,
                    "img_x_size": 160, "img_y_size": 90, "index": [0, 0, 1, 3, 4, 6, 7, 11, 13],
                    "image": [f"{origin}/sheet/{cid}/{n}.jpg" for n in range(2)]}})
            sheet = re.fullmatch(r"/sheet/(2000000|3000000)/([01])\.jpg", parsed.path)
            if sheet or parsed.path in (primary_media + "/preview.jpg", tail_media + "/preview.jpg", folder_media + "/preview.jpg"):
                if sheet:
                    if self.headers.get("X-Access-Token") or self.headers.get("Referer") != "https://www.bilibili.com/":
                        return self.send_error(401)
                    counts["sheet" + sheet[1] + "-" + sheet[2]] += 1
                    name = "a.jpg" if sheet[2] == "0" else "b.jpg"
                else:
                    if role != "avm" or self.headers.get("X-Access-Token") != "abplayer-loopback-fixture":
                        return self.send_error(401)
                    if not query.get("ms", [""])[0].isdigit():
                        return self.send_error(400)
                    tail = parsed.path.startswith(tail_media)
                    counts["pcFolderPreview" if parsed.path.startswith(folder_media) else
                           "avmPreview18" if tail else "avmPreview17"] += 1
                    name = "b.jpg" if tail else "a.jpg"
                body = (root / name).read_bytes()
                self.send_response(200)
                self.send_header("Content-Type", "image/jpeg")
                self.send_header("Content-Length", str(len(body)))
                self.end_headers()
                self.wfile.write(body)
                return
            if parsed.path == "/x/player/pagelist":
                counts["bili_pagelist"] += 1
                if query.get("bvid") == ["BV1fav000101"]:
                    return self.json({"code": -404, "message": "视频已失效"})
                if query.get("bvid") == ["BV1fav000102"]:
                    return self.json({"code": 0, "data": [
                        {"page": p, "cid": 4000000000 + p, "part": f"曲目 {p}", "duration": 240}
                        for p in range(1, 181)]})
                return self.send_error(503)
            if parsed.path == "/x/web-interface/view":
                counts["bili_view"] += 1
                if query.get("bvid") == ["BV1fav000100"]:
                    counts["bili_fav_retry"] += 1
                    if counts["bili_fav_retry"] == 1:
                        return self.send_error(503)
                bvid = query.get("bvid", ["BV1p1a1n0001"])[0]
                name = bvid_to_name.get(bvid, "plain")
                idx = bili_names.index(name) if name in bili_names else 0
                dur = bili_duration(name)
                origin = f"http://127.0.0.1:{18791 if replay_id else self.server.server_port}"
                return self.json({"code": 0, "data": {
                    "bvid": bvid,
                    "aid": 1000000 + idx,
                    "cid": 2000000 + idx,
                    "title": name.capitalize() + " calibration",
                    "desc": "两段画面分别用于检查色彩和字幕。\n\n第一段　观察明暗变化\n第二段　检查字幕位置和声音同步",
                    "pic": origin + "/media/a.jpg",
                    "duration": dur,
                    "owner": {"mid": 9000 + idx, "name": "影像校准组" if name == "plain" else "Fixture", "face": origin + "/media/a.jpg"},
                    "pages": [
                        {"page": 1, "cid": 2000000 + idx, "part": "主校准段", "duration": dur},
                        {"page": 2, "cid": 3000000 + idx, "part": "副校准段", "duration": dur if preset == "pico-bili" else 8},
                    ],
                }})
            if parsed.path in ("/x/player/wbi/playurl", "/x/player/playurl"):
                if parsed.path.startswith("/x/player/wbi/"):
                    if not verify_wbi_signature(parsed.query):
                        return self.send_error(403, "Invalid WBI signature")
                    counts["bili_wbi_signed"] += 1
                counts["bili_playurl"] += 1
                cookie_hdr = self.headers.get("Cookie", "")
                is_logged_in = "SESSDATA=fixture_web_sess" in cookie_hdr
                if is_logged_in and "try_look" in query:
                    counts["bili_playurl_try_look_violation"] += 1
                if preset == "pico-bili":
                    if query.get("fnval") == ["1"]:
                        counts["bili_durl"] += 1
                        return self.json({"code": 0, "data": {"quality": 64, "timelength": 20000,
                            "durl": [{"order": 1, "length": 20000, "url": origin + "/bili-media/plain/64.mp4"}]}})
                    if query.get("fnval") == ["4048"] and "try_look" not in query and query.get("qn") == ["127"]:
                        counts["bili_dash_max"] += 1
                bvid = query.get("bvid", ["BV1p1a1n0001"])[0]
                qn_req = query.get("qn", [""])[0]
                name = bvid_to_name.get(bvid, "plain")
                dur = bili_duration(name)
                origin = f"http://127.0.0.1:{18791 if replay_id else self.server.server_port}"
                if bvid == "BV1cache4k01":
                    q = 120 if qn_req == "120" else 122
                    return self.json({"code": 0, "data": {"dash": {"video": [
                        {"id": q, "width": 3840, "height": 2160, "codecid": 12,
                         "baseUrl": f"{origin}/bili-media/plain/{q}.mp4"}]}}})
                if bvid == "BV1v1p4k0001":
                    if (not is_logged_in or "try_look" in query or
                            query.get("fnval") != ["4048"] or query.get("fourk") != ["1"] or
                            query.get("gaia_source") != ["pre-load"] or query.get("web_location") != ["1315873"]):
                        return self.send_error(400, "VIP playurl missing PiliPlus parameters or leaked try_look")
                    if qn_req == "120":
                        counts["bili_playurl_supplement"] += 1
                        if counts["bili_playurl_vip_initial"] == 1 and counts["bili_playurl_supplement"] == 1:
                            counts["bili_playurl_vip_seq_ok"] += 1
                        return self.json({"code": 0, "data": {
                            "timelength": dur * 1000,
                            "support_formats": [
                                {"quality": 126, "new_description": "杜比视界"},
                                {"quality": 125, "new_description": "HDR 真彩"},
                                {"quality": 120, "new_description": "4K 超清"},
                                {"quality": 80, "new_description": "1080P 高清"},
                            ],
                            "dash": {
                                "duration": dur,
                                "video": [
                                    {"id": 120, "width": 3840, "height": 2160, "frameRate": "30", "bandwidth": 16000000, "codecid": 12, "codecs": "hev1.1.6.L150.90", "mimeType": "video/mp4", "baseUrl": f"{origin}/bili-media/{name}/120-sup.mp4"},
                                ],
                                "audio": [
                                    {"id": 30280, "bandwidth": 192000, "codecid": 0, "codecs": "mp4a.40.2", "mimeType": "audio/mp4", "baseUrl": f"{origin}/media/a.mp4"},
                                ],
                            },
                        }})
                    if qn_req != "127":
                        return self.send_error(400, f"Expected initial VIP qn=127, got {qn_req}")
                    counts["bili_playurl_vip_initial"] += 1
                    return self.json({"code": 0, "data": {
                        "timelength": dur * 1000,
                        "support_formats": [
                            {"quality": 126, "new_description": "杜比视界"},
                            {"quality": 125, "new_description": "HDR 真彩"},
                            {"quality": 120, "new_description": "4K 超清"},
                            {"quality": 80, "new_description": "1080P 高清"},
                        ],
                        "dash": {
                            "duration": dur,
                            "video": [
                                {"id": 126, "width": 3840, "height": 2160, "frameRate": "30", "bandwidth": 22000000, "codecid": 12, "codecs": "dvh1.05.06", "mimeType": "video/mp4", "baseUrl": f"{origin}/bili-media/{name}/126.mp4"},
                                {"id": 125, "width": 3840, "height": 2160, "frameRate": "30", "bandwidth": 20000000, "codecid": 12, "codecs": "hev1.2.4.L153.B0", "mimeType": "video/mp4", "baseUrl": f"{origin}/bili-media/{name}/125.mp4"},
                                {"id": 80, "width": 1920, "height": 1080, "frameRate": "30", "bandwidth": 5000000, "codecid": 7, "codecs": "avc1.640028", "mimeType": "video/mp4", "baseUrl": f"{origin}/bili-media/{name}/80.mp4"},
                            ],
                            "audio": [
                                {"id": 30280, "bandwidth": 192000, "codecid": 0, "codecs": "mp4a.40.2", "mimeType": "audio/mp4", "baseUrl": f"{origin}/media/a.mp4"},
                            ],
                        },
                    }})
                return self.json({"code": 0, "data": {
                    "timelength": dur * 1000,
                    "support_formats": [
                        {"quality": 120, "new_description": "4K 超清"},
                        {"quality": 116, "new_description": "1080P60 高帧率"},
                        {"quality": 80, "new_description": "1080P 高清"},
                        {"quality": 64, "new_description": "720P 高清"},
                    ],
                    "dash": {
                        "duration": dur,
                        "video": [
                            {"id": 126, "width": 3840, "height": 2160, "frameRate": "30", "bandwidth": 22000000, "codecid": 12, "codecs": "dvh1.05.06", "mimeType": "video/mp4", "baseUrl": f"{origin}/bili-media/{name}/126.mp4"},
                            {"id": 125, "width": 3840, "height": 2160, "frameRate": "30", "bandwidth": 20000000, "codecid": 12, "codecs": "hev1.2.4.L153.B0", "mimeType": "video/mp4", "baseUrl": f"{origin}/bili-media/{name}/125.mp4"},
                            {"id": 120, "width": 3840, "height": 2160, "frameRate": "30", "bandwidth": 16000000, "codecid": 12, "codecs": "hev1.1.6.L150.90", "mimeType": "video/mp4", "baseUrl": f"{origin}/bili-media/{name}/120.mp4"},
                            {"id": 116, "width": 1920, "height": 1080, "frameRate": "60000/1001", "bandwidth": 9000000, "codecid": 7, "codecs": "avc1.64002a", "mimeType": "video/mp4", "baseUrl": f"{origin}/bili-media/{name}/116.mp4"},
                            {"id": 80, "width": 1920, "height": 1080, "frameRate": "30", "bandwidth": 5000000, "codecid": 7, "codecs": "avc1.640028", "mimeType": "video/mp4", "baseUrl": f"{origin}/bili-media/{name}/80.mp4"},
                            {"id": 64, "width": 1280, "height": 720, "frameRate": "30", "bandwidth": 2500000, "codecid": 7, "codecs": "avc1.64001f", "mimeType": "video/mp4", "baseUrl": f"{origin}/bili-media/{name}/64.mp4"},
                        ],
                        "audio": [bili_audio(origin)],
                    },
                }})
            if parsed.path in ("/x/player/wbi/v2", "/x/player/v2"):
                if parsed.path.startswith("/x/player/wbi/"):
                    if not verify_wbi_signature(parsed.query):
                        return self.send_error(403, "Invalid WBI signature")
                    counts["bili_wbi_signed"] += 1
                counts["bili_player_v2"] += 1
                cid = query.get("cid", ["2000000"])[0]
                origin = f"http://127.0.0.1:{18791 if replay_id else self.server.server_port}"
                return self.json({"code": 0, "data": {
                    "subtitle": {
                        "subtitles": [
                            {"id": 8801, "lan": "zh-CN", "lan_doc": "中文（简体）", "ai_type": 0, "subtitle_url": f"{origin}/bili-sub/zh-{cid}.json"},
                            {"id": 8802, "lan": "ai-zh", "lan_doc": "中文（自动生成）", "ai_type": 1, "subtitle_url": f"{origin}/bili-sub/ai-{cid}.json"},
                        ]
                    }
                }})
            if parsed.path.startswith("/bili-sub/") and parsed.path.endswith(".json"):
                counts["bili_subtitle_json"] += 1
                is_p2 = "-3000" in parsed.path
                first_cue = "P2副校准段专属端侧中文字幕" if is_p2 else "B站端侧官方中文字幕校准"
                return self.json({
                    "body": [
                        {"from": 0.0, "to": 14.0, "content": first_cue},
                        {"from": 14.0, "to": 28.0, "content": "第二条端侧官方字幕"},
                    ]
                })
            if parsed.path == "/x/v2/dm/web/view":
                counts["bili_dm_view"] += 1
                data = build_dm_view_pb()
                self.send_response(200)
                self.send_header("Content-Type", "application/octet-stream")
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                if self.command != "HEAD":
                    self.wfile.write(data)
                return
            if parsed.path in ("/x/v2/dm/wbi/web/seg.so", "/x/v2/dm/web/seg.so"):
                if parsed.path.startswith("/x/v2/dm/wbi/"):
                    if not verify_wbi_signature(parsed.query) or "dm_img_list=" not in parsed.query:
                        return self.send_error(403, "Invalid WBI signature")
                    counts["bili_wbi_signed"] += 1
                counts["bili_dm_seg"] += 1
                data = build_dm_seg_pb()
                self.send_response(200)
                self.send_header("Content-Type", "application/octet-stream")
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                if self.command != "HEAD":
                    self.wfile.write(data)
                return
            if parsed.path == "/pgc/view/web/season":
                counts["bili_pgc_season"] += 1
                origin = f"http://127.0.0.1:{18791 if replay_id else self.server.server_port}"
                return self.json({"code": 0, "result": {
                    "season_id": 48001,
                    "title": "校准测试番剧",
                    "cover": origin + "/media/a.jpg",
                    "episodes": [
                        {"id": 78001, "aid": 5000001, "cid": 6000001, "bvid": "BV1pgc000001", "title": "1", "long_title": "第一话 启程", "duration": 28000, "cover": origin + "/media/a.jpg"},
                        {"id": 78012, "aid": 5000012, "cid": 6000012, "title": "2", "long_title": "第二话 空间",
                         "section_type": 1, "badge": "预告", "show_title": "第2集预告", "pub_time": 200, "duration": 31000},
                        {"id": 78002, "aid": 5000002, "cid": 6000002, "bvid": "BV1pgc000002", "title": "2", "long_title": "第二话 空间", "duration": 28000, "cover": origin + "/media/a.jpg"},
                    ],
                    "section": [
                        {
                            "id": 9100,
                            "title": "特别篇",
                            "episodes": [
                                {"id": 78099, "aid": 5000099, "cid": 6000099, "bvid": "BV1pgc000099", "title": "OVA", "long_title": "星海重逢", "duration": 28000, "cover": origin + "/media/a.jpg"},
                            ],
                        },
                        {"title": "预告", "type": 1, "episodes": [
                            {"id": 78010, "cid": 6000010, "title": "第3集预告", "pub_time": 300},
                            {"id": 78011, "cid": 6000011, "title": "第1集预告", "pub_time": 100},
                        ]},
                        *[{"title": name, "episodes": [{"id": 78100 + i, "cid": 6000100 + i, "title": "片段"}]}
                          for i, name in enumerate(("特别花絮", "虚天战纪", "2020版", "修仙之旅"))],
                    ],
                }})
            if parsed.path == "/ogv/player/playview":
                if not verify_wbi_signature(parsed.query) or query.get("biz_type") != ["ogv"] or query.get("fnval") != ["4048"]:
                    return self.send_error(403, "Invalid OGV playview WBI request")
                counts["bili_wbi_signed"] += 1
                # ep78099 returns DV-only on OGV so PlayMode verifies automatic fallback to /pgc/player/web/v2/playurl!
                if query.get("ep_id") == ["78099"]:
                    counts["bili_ogv_ep78099_dv"] += 1
                    origin = f"http://127.0.0.1:{18791 if replay_id else self.server.server_port}"
                    return self.json({"code": 0, "data": {"video_info": {
                        "timelength": 28000,
                        "dash": {
                            "duration": 28,
                            "video": [
                                {"id": 126, "width": 3840, "height": 2160, "frameRate": "30", "bandwidth": 22000000, "codecid": 12, "codecs": "dvh1.05.06", "mimeType": "video/mp4", "baseUrl": f"{origin}/bili-media/plain/126.mp4"},
                            ],
                            "audio": [],
                        },
                    }}})
                counts["bili_ogv_playview"] += 1
                counts["bili_pgc_playurl"] += 1
                origin = f"http://127.0.0.1:{18791 if replay_id else self.server.server_port}"
                if query.get("ep_id") == ["78001"] and "try_look" not in query:
                    if (query.get("cid") != ["6000001"] or query.get("bvid") != ["BV1pgc000001"] or
                            query.get("season_id") != ["48001"] or query.get("qn") != ["129"]):
                        return self.send_error(400, "Wrong PGC episode or initial quality")
                    return self.json({"code": 0, "data": {"video_info": {"dash": {"video": [
                        {"id": q, "width": 3840, "height": 2160, "codecid": 12, "codecs": "hev1.1.6.L150.90",
                         "baseUrl": f"{origin}/bili-media/plain/{q}.mp4"} for q in (122, 120)]}}}})
                if query.get("ep_id") == ["78002"] and "try_look" not in query:
                    # A cached enhancement and even a mislabeled low-res 120
                    # must not hide the playable standard 4K response on v2.
                    return self.json({"code": 0, "data": {"video_info": {
                        "quality": 122,
                        "dash": {"video": [{"id": 122, "width": 3840, "height": 2160, "frameRate": "60", "codecid": 12,
                                            "baseUrl": f"{origin}/bili-media/plain/122.mp4"},
                                           {"id": 120, "width": 852, "height": 480, "codecid": 7,
                                            "baseUrl": f"{origin}/bili-media/plain/32.mp4"}]}}}})
                return self.json({"code": 0, "data": {"video_info": {
                    **({"quality": 64, "durl": [{"order": 1, "length": 20000,
                         "url": origin + "/bili-media/plain/64.mp4"}]} if preset == "pico-bili" else {}),
                    "timelength": 28000,
                    "support_formats": [
                        {"quality": 120, "new_description": "4K 超清"},
                        {"quality": 80, "new_description": "1080P 高清"},
                    ],
                    "dash": {
                        "duration": 28,
                        "video": [
                            {"id": 120, "width": 3840, "height": 2160, "frameRate": "30", "bandwidth": 16000000, "codecid": 12, "codecs": "hev1.1.6.L150.90", "mimeType": "video/mp4", "baseUrl": f"{origin}/bili-media/plain/120.mp4"},
                            {"id": 80, "width": 1920, "height": 1080, "frameRate": "30", "bandwidth": 5000000, "codecid": 7, "codecs": "avc1.640028", "mimeType": "video/mp4", "baseUrl": f"{origin}/bili-media/plain/80.mp4"},
                        ],
                        "audio": [bili_audio(origin)],
                    },
                }}})
            if parsed.path in ("/pgc/player/web/v2/playurl", "/pgc/player/web/playurl"):
                if parsed.path.endswith("/v2/playurl"):
                    if not verify_wbi_signature(parsed.query):
                        return self.send_error(403, "Invalid PGC v2 WBI signature")
                    counts["bili_wbi_signed"] += 1
                    counts["bili_pgc_v2_playurl"] += 1
                    if query.get("ep_id") == ["78099"] and counts["bili_ogv_ep78099_dv"] >= 1:
                        counts["bili_pgc_v2_ep78099_ok"] += 1
                counts["bili_pgc_playurl"] += 1
                origin = f"http://127.0.0.1:{18791 if replay_id else self.server.server_port}"
                payload_info = {
                    **({"quality": 64, "durl": [{"order": 1, "length": 20000,
                         "url": origin + "/bili-media/plain/64.mp4"}]} if preset == "pico-bili" else {}),
                    "timelength": 28000,
                    "dash": {
                        "duration": 28,
                        "video": [
                            {"id": 80, "width": 1920, "height": 1080, "frameRate": "30", "bandwidth": 5000000, "codecid": 7, "codecs": "avc1.640028", "mimeType": "video/mp4", "baseUrl": f"{origin}/bili-media/plain/80.mp4"},
                        ],
                        "audio": [bili_audio(origin)],
                    },
                }
                if (parsed.path.endswith("/v2/playurl") and query.get("ep_id") == ["78002"] and
                        query.get("cid") == ["6000002"] and query.get("qn") == ["120"] and "try_look" not in query):
                    payload_info["dash"]["video"].append({
                        "id": 120, "width": 3840, "height": 2160, "codecid": 12, "codecs": "hev1.1.6.L150.90",
                        "baseUrl": f"{origin}/bili-media/plain/120-sup.mp4"})
                return self.json({"code": 0, "result": {"video_info": payload_info} if parsed.path.endswith("/v2/playurl") else payload_info})
            if parsed.path == "/x/web-interface/card":
                mid_str = (query.get("mid", ["0"])[0] or "0").strip()
                ref_hdr = self.headers.get("Referer", "")
                if f"space.bilibili.com/{mid_str}/video" not in ref_hdr:
                    return self.send_error(400, "Missing uploader space Referer on card")
                counts["bili_uploader_card"] += 1
                origin = f"http://127.0.0.1:{18791 if replay_id else self.server.server_port}"
                return self.json({"code": 0, "data": {
                    "card": {
                        "mid": mid_str,
                        "name": "影像校准组",
                        "face": origin + "/media/a.jpg",
                        "fans": 12800,
                    },
                    "archive_count": 3,
                }})
            if parsed.path == "/x/space/wbi/arc/search":
                mid_str = (query.get("mid", ["0"])[0] or "0").strip()
                order_req = (query.get("order", ["pubdate"])[0] or "pubdate").strip()
                pn_req = int(query.get("pn", ["1"])[0])
                ref_hdr = self.headers.get("Referer", "")
                if not query.get("w_rid") or not query.get("wts"):
                    return self.send_error(400, "Missing WBI signature on space arc/search")
                if f"space.bilibili.com/{mid_str}/video" not in ref_hdr:
                    return self.send_error(400, "Missing uploader space Referer on arc/search")
                counts["bili_wbi_signed"] += 1
                counts["bili_uploader_arc"] += 1
                if mid_str == "99999" and not has_valid_bili_auth_cookie():
                    body = json.dumps({"code": -412, "message": "请求被拦截"}).encode()
                    self.send_response(412)
                    self.send_header("Content-Type", "application/json")
                    self.send_header("Content-Length", str(len(body)))
                    self.end_headers()
                    if self.command != "HEAD":
                        self.wfile.write(body)
                    return
                counts["bili_uploader_order_" + order_req] += 1
                origin = f"http://127.0.0.1:{18791 if replay_id else self.server.server_port}"
                v_latest = {"bvid": "BV1up1a00001", "aid": 5100001, "title": "UP最新投稿1", "author": "影像校准组", "mid": int(mid_str), "pic": origin + "/media/a.jpg", "length": "05:20", "play": 1200, "created": 1765000300, "description": "uploader latest"}
                v_click = {"bvid": "BV1up1a00002", "aid": 5100002, "title": "UP最多播放第一", "author": "影像校准组", "mid": int(mid_str), "pic": origin + "/media/a.jpg", "length": "12:34", "play": 98000, "created": 1765000200, "description": "uploader popular"}
                v_stow = {"bvid": "BV1up1a00003", "aid": 5100003, "title": "UP最多收藏第一", "author": "影像校准组", "mid": int(mid_str), "pic": origin + "/media/a.jpg", "length": "01:02:03", "play": 5400, "created": 1765000100, "description": "uploader stowed"}
                ordered = [v_click, v_latest, v_stow] if order_req == "click" else ([v_stow, v_click, v_latest] if order_req == "stow" else [v_latest, v_click, v_stow])
                return self.json({"code": 0, "data": {
                    "list": {"vlist": ordered if pn_req == 1 else []},
                    "page": {"pn": pn_req, "ps": 24, "count": 3},
                }})
            if parsed.path in ("/x/v3/fav/folder/created/list", "/x/v3/fav/folder/created/list-all"):
                if not has_valid_bili_auth_cookie():
                    return self.json({"code": -101, "message": "账号未登录"})
                if parsed.path.endswith("/created/list"):
                    counts["bili_fav_list"] += 1
                    pn_req = int(query.get("pn", ["1"])[0])
                    if pn_req == 1:
                        return self.json({"code": 0, "data": {
                            "count": 2,
                            "has_more": True,
                            "list": [{"id": 952700101, "title": "默认收藏夹", "media_count": 201}],
                        }})
                    return self.json({"code": 0, "data": {
                        "count": 2,
                        "has_more": False,
                        "list": [{"id": 952700102, "title": "VR精选", "media_count": 3}],
                    }})
                return self.json({"code": 0, "data": {
                    "count": 2,
                    "list": [
                        {"id": 952700101, "title": "默认收藏夹", "media_count": 201},
                        {"id": 952700102, "title": "VR精选", "media_count": 3},
                    ],
                }})
            if parsed.path == "/x/v3/fav/resource/list":
                if not has_valid_bili_auth_cookie():
                    return self.json({"code": -101, "message": "账号未登录"})
                if query.get("order") != ["mtime"] or query.get("platform") != ["web"]:
                    return self.send_error(400, "Missing PiliPlus fav resource params")
                counts["bili_fav_resources"] += 1
                if query.get("media_id") == ["952700101"]:
                    start = (int(query["pn"][0]) - 1) * 20
                    part_counts = {100: 2, 101: 2, 102: 180}
                    rows = [{"bvid": f"BV1fav{i:06d}", "title": f"收藏 {i}", "page": part_counts.get(i, 1)}
                            for i in range(start, min(start + 20, 201))]
                    return self.json({"code": 0, "data": {"has_more": start + 20 < 201, "medias": rows}})
                origin = f"http://127.0.0.1:{18791 if replay_id else self.server.server_port}"
                if query.get("media_id") == ["952700102"] and query.get("pn") == ["1"]:
                    return self.json({"code": 0, "data": {"has_more": True, "medias": [
                        {"attr": 9, "title": "失效视频", "bvid": "BV1gone00001"}]}})
                return self.json({"code": 0, "data": {
                    "has_more": False,
                    "medias": [{
                        "page": 2,
                        "bvid": "BV1p1a1n0001",
                        "title": "收藏校准视频",
                        "cover": origin + "/media/a.jpg",
                        "duration": 28,
                        "intro": "收藏测试",
                        "attr": 0,
                        "upper": {"name": "影像校准组", "face": origin + "/media/a.jpg"},
                    }],
                }})
            if parsed.path == "/x/web-interface/history/cursor":
                if not has_valid_bili_auth_cookie():
                    return self.json({"code": -101, "message": "账号未登录"})
                counts["bili_history"] += 1
                origin = f"http://127.0.0.1:{18791 if replay_id else self.server.server_port}"
                return self.json({"code": 0, "data": {
                    "cursor": {"max": 0, "view_at": 0},
                    "list": [{"title": "历史测试视频", "cover": origin + "/media/a.jpg", "author_name": "Fixture", "author_face": origin + "/media/a.jpg", "duration": 28, "progress": 12, "history": {"bvid": "BV1p1a1n0001", "page": 2, "cid": 3000000, "business": "archive"}}],
                }})
            if parsed.path == "/x/v2/history/toview/web":
                if not has_valid_bili_auth_cookie():
                    return self.json({"code": -101, "message": "账号未登录"})
                counts["bili_toview"] += 1
                with bili_nav_lock:
                    tv_mode = bili_nav_state["toview_mode"]
                    if tv_mode in ("unauth_once", "captive_str_code"):
                        bili_nav_state["toview_mode"] = "normal"
                if tv_mode == "unauth_once":
                    return self.json({"code": -101, "message": "账号未登录"})
                if tv_mode == "captive_str_code":
                    return self.json({"code": "WIFI_LOGIN", "message": "portal"})
                toview_rows = bili_archive_rows()[:2]
                if toview_rows:
                    toview_rows[0] = {**toview_rows[0], "cid": 3000000, "progress": 5,
                                      "page": {"page": 2, "cid": 3000000, "duration": 20 if preset == "pico-bili" else 8}}
                return self.json({"code": 0, "data": {"list": toview_rows}})
            if parsed.path == "/api/spatial/feeds":
                source = query.get("source",["bilibili"])[0]
                term = query.get("q",[""])[0].lower()
                if query.get("category")==["partition"]: counts["partition"] += bool(query.get("rid"))
                counts["feeds_" + source] += 1
                names = ["plain","ready","legacy","pano","mono","tb"] + [f"list-{i}" for i in range(18)]
                items = [{"source":source, "uri":source_uri(source,name),"id":name, "title":name.capitalize()+" calibration",
                          "creator":"影像校准组" if name=="plain" else "Fixture", "cover_url":"/media/a.jpg","creator_avatar_url":"/media/a.jpg",
                          "duration_seconds":28 if not replay_id and name=="plain" else 8,"suggested_stereo_mode":"sbs"}
                         for name in names if not term or term in (name+" calibration")]
                return self.json({"source":source,"items":items,"auth_active":True,"next_cursor":"","rid":query.get("rid",[None])[0]})
            if parsed.path == "/api/tags": return self.json({"items":[{"name":"Metadata"}]})
            if parsed.path == "/api/facets": return self.json({"actresses":[],"genres":[{"name":"风景"},{"name":"纪录短片"}],"tags":[{"name":"Metadata"}],"series":[],"studios":[]})
            if parsed.path == f"/api/movies/{movie_id}":
                if role == "avm" and self.headers.get("X-Access-Token") != "abplayer-loopback-fixture":
                    return self.send_error(401)
                return self.json({"id":movie_id,"title":"AVM calibration","display_code":"QC-017","year":"2026","plot":"立体影像与色彩校准片。","genres":["风景","纪录短片"],"files":[{"id":16},{"id":17},{"id":18}],"favorite":bool(counts["localFavorite"])})
            if parsed.path == f"/api/movies/{movie_id}/previews": return self.json({"urls":["/api/cover/17"]})
            if parsed.path == f"/api/movies/{movie_id}/similar": return self.json({"items":[]})
            if parsed.path in ("/api/collections","/api/actresses","/api/recent-watch","/api/continue-watching"): return self.json({"items":[]})
            if parsed.path.startswith("/api/spatial/items/"):
                ident, action = parsed.path.split("/")[-2:]
                if ident in cache_jobs:
                    if action=="status": return self.json(cache_jobs[ident])
                    if action=="metrics":
                        counts["separateMetrics"] += 1
                        return self.json({"realtime_factor":.9})
            contract_media = parsed.path.startswith("/contract/")
            if contract_media and self.headers.get("X-Access-Token") != "abplayer-loopback-fixture":
                return self.send_error(401)
            if replay_id and parsed.path == "/__verification/ready":
                return self.json({"run": replay_id})
            if parsed.path == "/api/spatial/items":
                if role == "avm": return self.send_error(404)
                if output_profile and query.get("output_profile") != [output_profile]:
                    counts["wrongProfile"] += 1
                    return self.send_error(422)
                counts["spatialCatalogs"] += 1
                if counts["spatialOffline"]: return self.send_error(503)
                if perf:
                    return self.json({"items": list(cache_jobs.values()),
                                      "cache": {"used_bytes": 12000000, "limit_bytes": 1000000000}})
                if preset == "panel-sweep": return self.json({"items": []})
                if preset == "avm-only": return self.send_error(503)
                clip = {"id": "calibration-a", "title": "Calibration A", "creator": "Studio A", "status": "ready_full",
                        "quality_preset": "quality",
                        "hls_url": "/media/a.m3u8", "cover_url": "/media/a.jpg", "stereo_mode": "sbs",
                        "duration_seconds": 20 if replay_id else 8, "width": 3840, "height": 1080, "projection": "flat"}
                items = [clip]
                if replay_id:
                    clip.update(id="probe-" + replay_id, hls_url=f"/replay/{replay_id}/a.m3u8", title="XR test " + replay_id[:8])
                    if preset == "faults": clip["hls_url"] = f"/replay/{replay_id}/fault.m3u8"
                    if preset:
                        items.insert(0, {**clip, "id": "startup-" + replay_id, "title": "Startup calibration", "tags": ["K-Pop"],
                                         "hls_url": f"/replay/{replay_id}/b.mp4", "cover_url": "/api/cover/17", "width": 1920, "height": 540})
                    items.extend([
                        {**clip, "id": "pano-" + replay_id, "title": "VR180 calibration", "projection": "halfEquirect",
                         "height": 1920, "hls_url": f"/replay/{replay_id}/pano.mp4"},
                        {**clip, "id": "mono-" + replay_id, "title": "Mono calibration", "stereo_mode": "mono",
                         "height": 2160, "hls_url": f"/replay/{replay_id}/mono.mp4"},
                        {**clip, "id": "tb-" + replay_id, "title": "Top bottom calibration", "stereo_mode": "tb",
                         "width": 1920, "height": 2160, "hls_url": f"/replay/{replay_id}/tb.mp4"}])
                if counts["publishProgressive"]:
                    items.append({**clip, "id": "event", "title": "Growing EVENT", "status": "ready_partial",
                                  "seekable": False, "progress": .25, "hls_url": "/event/index.m3u8"})
                    items.append({**clip, "id": "broken-cache", "title": "Interrupted cache", "status": "ready_partial",
                                  "seekable": False, "progress": .35})
                for item in items:
                    key = item["id"].split("-")[0]
                    key = "ready" if key in ("calibration","probe") else key
                    item.update(source="bilibili", source_uri=source_uri("bilibili",key), retained=locks.get(item["id"],False))
                legacy = {**clip, "id":"legacy-item", "source":"bilibili", "source_uri":source_uri("bilibili","legacy")}
                legacy.pop("retained",None)
                items.extend([legacy, *({**j,"retained":locks.get(i,False)} for i,j in cache_jobs.items()),
                              {"id":"waiting","source":"youtube","title":"Pending","status":"queued","source_uri":source_uri("youtube","waiting")}])
                if counts["publishRound3"]:
                    items.extend([
                        {**clip, "id": "desktop-local", "source": "local", "source_uri": r"D:\Videos\desktop-clip.mp4",
                         "title": "Desktop Local Clip", "creator": "Desktop", "status": "ready_full", "has_2d_cache": True},
                        {**clip, "id": "rt-a", "source": "local", "source_uri": "fixture/rt-a",
                         "title": "Realtime A", "creator": "Desktop", "status": "ready_partial", "seekable": False,
                         "progress": 0.45, "realtime_hls_url": "/api/spatial/media/rt-a/realtime/index.m3u8"},
                        {**clip, "id": "rt-b", "source": "local", "source_uri": "fixture/rt-b",
                         "title": "Realtime B", "creator": "Desktop", "status": "ready_partial", "seekable": False,
                         "progress": 0.40, "realtime_hls_url": "/api/spatial/media/rt-b/realtime/index.m3u8"},
                    ])
                return self.json({"items":[j for j in items if j["id"] not in removed],"cache":{"used_bytes":12000000,"limit_bytes":1000000000}})
            if parsed.path in ("/api/spatial/items/rt-a/status", "/api/spatial/items/rt-b/status"):
                ident = parsed.path.split("/")[-2]
                return self.json({"id": ident, "status": "ready_partial", "seekable": False,
                                  "progress": 0.45, "duration_seconds": 8,
                                  "realtime_hls_url": f"/api/spatial/media/{ident}/realtime/index.m3u8"})
            if parsed.path == "/api/spatial/items/broken-cache/status":
                return self.json({"id": "broken-cache", "status": "error", "seekable": False})
            if parsed.path == "/api/spatial/items/event/status":
                counts["statusPolls"] += 1
                full = bool(counts["eventReleased"])
                return self.json({"id": "event", "status": "ready_full" if full else "ready_partial", "seekable": full,
                                  "progress": 1 if full else .4, "duration_seconds": 8})
            if parsed.path == "/api/movies":
                if role == "spatial": return self.send_error(404)
                counts["avmRequests"] += 1
                if role == "avm" and self.headers.get("X-Access-Token") != "abplayer-loopback-fixture": return self.send_error(401)
                counts["avmCatalogs"] += 1
                if perf:
                    return self.json({"items": [{"id": movie_id + i, "title": f"Chart {i + 1}", "studio": "Test"}
                                                for i in range(72)], "page": 1, "pages": 1})
                if preset == "panel-sweep":
                    return self.json({"items": [{"id": movie_id + i, "title": f"Chart {i % 6 + 1}", "studio": "Test"}
                                                for i in range(12)], "page": 1, "pages": 1})
                q = parse_qs(parsed.query).get("q", [""])[0].lower()
                tag = parse_qs(parsed.query).get("tag", [""])[0]
                if tag:
                    page = int(parse_qs(parsed.query).get("page", ["1"])[0])
                    rows = [{"id": 3100, "title": "澪（字幕）", "tags": [tag]}] if tag == "Metadata" and page == 2 else []
                    return self.json({"items": rows, "page": page, "pages": 2 if tag == "Metadata" else 1})
                if q == "retry fixture":
                    counts["retryQuery"] += 1
                    if counts["retryQuery"] == 1: return self.send_error(503)
                    return self.json({"items": [{"id": 3131, "title": "Recovered search"}], "pages": 1})
                if q == "bulk calibration":
                    page = int(parse_qs(parsed.query).get("page", ["1"])[0])
                    rows = [{"id": 1000 + i, "title": f"Bulk calibration {i}", "studio": "Studio Fixture"}
                            for i in range((page-1)*24, min(72, page*24))]
                    return self.json({"items": rows, "page": page, "pages": 3})
                if q == "sparse filter":
                    page = int(parse_qs(parsed.query).get("page", ["1"])[0])
                    studio = "Studio MatchA" if page == 5 else ("Studio MatchB" if page == 9 else "Studio Unmatched")
                    return self.json({"items": [{"id": 3500 + page, "title": f"Sparse page {page}", "studio": studio}], "page": page, "pages": 9})
                row = {"id": 17, "title": "Calibration B", "studio": "Studio B", "vr": 1, "stereo_mode": "sbs"}
                if replay_id:
                    row = {"id": movie_id, "title": "AVM calibration", "studio": "Studio B", "vr": 0}
                return self.json({"items": [row] if not q or q in "calibration b studio b" else [], "page": 1, "pages": 1})
            if parsed.path in ("/event/index.m3u8", "/contract/live/index.m3u8"):
                lines = (root / "a.m3u8").read_text(encoding="utf-8").splitlines()
                lines.insert(1, "#EXT-X-PLAYLIST-TYPE:EVENT")
                if not counts["switchPublished" if contract_media else "eventReleased"]:
                    counts["switchOpenManifest" if contract_media else "openEventRequests"] += 1
                    lines = lines[:lines.index("segment-01.ts") + 1]
                elif contract_media:
                    counts["switchFullManifest"] += 1
                data = ("\n".join(lines) + "\n").encode()
                self.send_response(200)
                self.send_header("Content-Type", "application/vnd.apple.mpegurl")
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                if self.command != "HEAD":
                    self.wfile.write(data)
                return
            if replay_id and parsed.path == f"/replay/{replay_id}/fault.m3u8":
                counts["faultManifests"] += 1
                lines = (root / "a.m3u8").read_text(encoding="utf-8").splitlines()
                data = ("\n".join(lines) + "\n").encode()
                self.send_response(200)
                self.send_header("Content-Type", "application/vnd.apple.mpegurl")
                self.send_header("Content-Length", str(len(data)))
                self.end_headers()
                if self.command != "HEAD": self.wfile.write(data)
                return
            match = re.fullmatch(r"/(?:media|event)/(a\.m3u8|a\.jpg|[ab]\.mp4|segment-[0-9]+\.ts)", parsed.path)
            if preset == "wave2-seek" and parsed.path.startswith("/api/spatial/media/seek/realtime/"):
                if role != "spatial" or self.headers.get("X-Access-Token") != "abplayer-loopback-fixture":
                    return self.send_error(401)
                name = parsed.path.rsplit("/", 1)[-1]
                if name == "preview.jpg":
                    counts["scrubPreview"] += 1
                    name = "mono.jpg"
                elif name == "index.m3u8":
                    counts["seekManifest"] += 1
                    name = "a.m3u8"
                else:
                    counts["seekSegment"] += 1
                match = re.fullmatch(r"(a\.m3u8|mono\.jpg|segment-[0-9]+\.ts)", name)
            if counts["publishRound3"] and re.fullmatch(r"/api/spatial/media/rt-[ab]/realtime/(index\.m3u8|segment-[0-9]+\.ts)", parsed.path):
                if role != "spatial" or self.headers.get("X-Access-Token") != "abplayer-loopback-fixture":
                    return self.send_error(401)
                name = "a.m3u8" if parsed.path.endswith("/index.m3u8") else parsed.path.rsplit("/", 1)[-1]
                match = re.fullmatch(r"(a\.m3u8|segment-[0-9]+\.ts)", name)
            if parsed.path.startswith("/api/spatial/media/queued/"):
                if role == "avm" or self.headers.get("X-Access-Token") != "abplayer-loopback-fixture":
                    return self.send_error(401)
                match = re.fullmatch(r"/api/spatial/media/queued/(a\.m3u8|segment-[0-9]+\.ts)", parsed.path)
            if contract_media:
                match = re.fullmatch(r"/contract/(?:live/)?(a\.mp4|range\.mp4|segment-[0-9]+\.ts)", parsed.path)
            if replay_id and parsed.path.startswith(f"/replay/{replay_id}/"):
                match = re.fullmatch(r"(a\.m3u8|b\.mp4|pano\.mp4|mono\.mp4|tb\.mp4|segment-[0-9]+\.ts)", parsed.path.rsplit("/", 1)[-1])
            parts = {primary_media: "mono.mp4" if replay_id else "b.mp4", folder_media: "b.mp4",
                     tail_media: "mono.mp4" if preset == "wave2-parts" else "a.mp4"}
            chart = re.fullmatch(r"/api/cover/(\d+)", parsed.path) if preset == "panel-sweep" else None
            bili_stream = re.fullmatch(r"/bili-media/([a-z0-9-]+)/(\d+(?:-[a-z0-9]+)?)\.mp4", parsed.path)
            if pico_perf and re.fullmatch(r"/wave3pc/([ab]\.m3u8|(?:b|segment)-\d{2}\.ts)", parsed.path):
                path = root / parsed.path.removeprefix("/wave3pc/")
                if path.suffix == ".ts":
                    counts["wave3_pc2" if path.name.startswith("b-") else "wave3_pc4"] += 1
            elif perf and re.fullmatch(r"/perf/pc[45]/(index\.m3u8|\d{3}\.ts)", parsed.path):
                counts[parsed.path.split("/")[2]] += 1
                path = root / parsed.path.removeprefix("/perf/")
            elif perf and re.fullmatch(r"/api/cover/\d+", parsed.path):
                path = root / f"chart-{(int(parsed.path.split('/')[-1])-movie_id) % 12}.png"
                if pico_perf:
                    counts["wave3Cover"] += 1
            elif bili_stream:
                counts["bili_stream"] += 1
                # A failed converted track falls back to the original and a
                # 410 triggers one URL refresh. Keep both unavailable until retry.
                if preset == "faults" and counts["brokenMedia"]:
                    counts["faultOriginalResponses"] += 1
                    return self.send_error(410)
                if preset == "faults" and counts["faultOriginalResponses"]:
                    counts["restoredOriginal"] += 1
                slug = bili_stream.group(1)
                path = root / ("mono.mp4" if replay_id else "seek.mp4" if slug == "plain" else "a.mp4")
                if preset == "pico-bili" and bili_stream.group(2) == "64":
                    counts["bili_720"] += 1
                    path = root / "bili-720.mp4"
                elif preset == "pico-bili" and parsed.path == "/bili-media/audio/30280.mp4":
                    counts["bili_audio"] += 1
                    path = root / "bili-audio.mp4"
            elif parsed.path == "/api/spatial/stream2d":
                if output_profile and query.get("output_profile") != [output_profile]:
                    counts["wrongProfile"] += 1
                    return self.send_error(422)
                counts["stream2d"] += 1
                if parse_qs(parsed.query).get("source") == ["local"]:
                    counts["localStream"] += 1
                plain = parse_qs(parsed.query).get("uri",[""])[0].endswith("/plain")
                path = root / ("mono.mp4" if replay_id else "seek.mp4" if plain else "a.mp4")
                if preset in ("wave2-long", "wave3-heat"):
                    path = root / "mono-long.mp4"
                elif perf or not replay_id or (preset or "").startswith("wave2-"):
                    name = parse_qs(parsed.query).get("uri", [""])[0].split("/")[-1]
                    if pico_perf and name in ("flat", "switch4", "sbs", "tb", "vr180", "vr360"):
                        counts["wave3_" + name] += 1
                    if name in ("sbs", "tb", "vr180", "vr360"):
                        path = root / {"sbs": "a.mp4", "tb": "tb.mp4", "vr180": "pano.mp4", "vr360": "pano.mp4"}[name]
                        if perf and name == "vr360" and (root / "pano360.mp4").is_file():
                            path = root / "pano360.mp4"
                    elif name == "squeezed":
                        path = root / "mono.mp4"  # 3840x2160 with different left/right test patterns
            elif chart and 0 <= int(chart[1])-movie_id < 12 and parse_qs(parsed.query).get("w") == ["480"]:
                path = root / f"chart-{int(chart[1])-movie_id}.png"
            elif parsed.path in ("/api/cover/17", f"/api/cover/{movie_id}") or re.fullmatch(r"/api/cover/10[0-7][0-9]", parsed.path):
                path = root / "b.jpg"
            elif parsed.path in parts:
                if role == "avm" and self.headers.get("X-Access-Token") != "abplayer-loopback-fixture":
                    return self.send_error(401)
                counts["signedMp4"] += 1
                if replay_id and preset != "wave2-parts" and self.command == "GET" and parsed.path == primary_media:
                    # All range requests share the same media availability boundary.
                    if not counts["avmAvailableAt"]: counts["avmAvailableAt"] = time.monotonic() + 13
                    time.sleep(max(0, counts["avmAvailableAt"] - time.monotonic()))
                path = root / parts[parsed.path]
            elif match:
                path = root / match.group(1)
                if contract_media and path.suffix == ".ts":
                    if int(path.stem.split("-")[-1]) >= 2:
                        if not counts["switchPublished"]: return self.send_error(404)
                        counts["switchLaterSegment"] += 1
                if preset == "faults" and path.suffix == ".ts" and int(path.stem.split("-")[-1]) >= 3:
                    until = time.monotonic() + 35
                    while not counts["faultArmed"] and time.monotonic() < until: time.sleep(.04)
                    if counts["brokenMedia"]:
                        counts["faultResponses"] += 1
                        return self.send_error(410)
                if parsed.path.startswith("/event/") and path.suffix == ".ts":
                    if int(path.stem.split("-")[-1]) >= 2:
                        if not counts["eventReleased"]:
                            return self.send_error(404)
                        counts["newEventSegments"] += 1
            else:
                return self.send_error(404)
            counts[path.suffix] += 1
            if not path.is_file():
                return self.send_error(404)
            size = path.stat().st_size
            byte_range = re.fullmatch(r"bytes=(\d+)-(\d*)", self.headers.get("Range", ""))
            start = int(byte_range[1]) if byte_range else 0
            if contract_media and byte_range and start > 0: counts["switchRangeSeek"] += 1
            end = min(size-1, int(byte_range[2])) if byte_range and byte_range[2] else size-1
            if start > end:
                return self.send_error(416)
            self.send_response(206 if byte_range else 200)
            self.send_header("Content-Type", {".m3u8": "application/vnd.apple.mpegurl", ".ts": "video/mp2t"}.get(path.suffix, mimetypes.guess_type(path)[0] or "application/octet-stream"))
            self.send_header("Accept-Ranges", "bytes")
            if byte_range:
                self.send_header("Content-Range", f"bytes {start}-{end}/{size}")
            self.send_header("Content-Length", str(end-start+1))
            self.end_headers()
            if self.command != "HEAD":
                try:
                    with path.open("rb") as f:
                        f.seek(start)
                        remaining = end - start + 1
                        while remaining:
                            chunk = f.read(min(65536, remaining))
                            if not chunk:
                                break
                            self.wfile.write(chunk)
                            remaining -= len(chunk)
                except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
                    pass
    return ThreadingHTTPServer(("127.0.0.1", 0), Handler)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--unity", required=True, type=Path)
    parser.add_argument("--scratch", required=True, type=Path, help="dedicated disposable directory for media and logs")
    parser.add_argument("--suite", choices=("all", "catalog", "appearance", "bili-music"), default="all")
    parser.add_argument("--xr", choices=["stage3", "tour", "left", "hand", "motion", "presentation", "relight", "formats", "avm-only", "blocked-ray", "panel-sweep", "player-contract", "ui-audit", "guided-audit"])
    args = parser.parse_args()
    project = Path(__file__).resolve().parents[1]
    root = args.scratch.resolve()
    if root == project or project in root.parents or root in project.parents:
        parser.error("--scratch must be a dedicated directory outside the project")
    material_dir = project / "Assets/ABPlayer/Rendering/Materials"
    protected = [material_dir / name for name in ("NearSampleBar.mat", "ScreenGlowing.mat",
                 "SpatialVideo.mat", "SpatialVideoGlowing.mat")]
    protected.append(material_dir.parent / "RenderTextures/NearSampleBar.asset")
    protected.extend(sorted((project / "Assets/ABPlayer/Fonts/TMP").glob("*.asset")))
    dm_font = project / "Assets/Resources/DanmakuFont.asset"
    if dm_font.is_file():
        protected.append(dm_font)
    authored = {path: hashlib.sha256(path.read_bytes()).digest() for path in protected}
    root.mkdir(exist_ok=True, parents=True)
    run = uuid.uuid4().hex if args.xr else None
    make_media(root, run, args.xr)
    counts = Counter()
    with serve(root, counts, run, args.xr, role="spatial") as server, serve(root, counts, run, args.xr, role="avm") as avm:
        server.avm_port = avm.server_port
        threading.Thread(target=server.serve_forever, daemon=True).start()
        threading.Thread(target=avm.serve_forever, daemon=True).start()
        env = dict(os.environ, ABPLAYER_PREVIEW_ORIGIN=f"http://127.0.0.1:{server.server_port}",
                   ABPLAYER_PREVIEW_AVM_ORIGIN=f"http://127.0.0.1:{avm.server_port}",
                   ABPLAYER_PREVIEW_BILI_ORIGIN=f"http://127.0.0.1:{server.server_port}",
                   ABPLAYER_VERIFY_SCRATCH=str(root), ABPLAYER_VERIFY_SUITE=args.suite)
        if args.xr:
            env["ABPLAYER_XR_DIRECTORY"] = str(root)
            (root / "request").write_text(f"{run} {args.xr}", encoding="ascii")
        else:
            env.pop("ABPLAYER_XR_DIRECTORY", None)
        started = time.time()
        try:
            code = subprocess.call([str(args.unity), "-batchmode", "-force-d3d11", "-projectPath", str(project),
                                    "-buildTarget", "Android", "-executeMethod", "ABPlayer.Editor.PlayVerification.Run",
                                    "-logFile", str(root / "play.log")], env=env)
        finally:
            server.shutdown()
            avm.shutdown()
            # Unity can persist dirty materials and TMP atlases on editor exit.
            for path, original in authored.items():
                if hashlib.sha256(path.read_bytes()).digest() != original:
                    raise RuntimeError(f"Play Mode modified the authored asset: {path}")
    print("Unity exit", code, "loopback requests", dict(counts), flush=True)
    if args.xr:
        result_path = root / "runs" / run / "result.json"
        if not result_path.is_file():
            return 1
        result = json.loads(result_path.read_text(encoding="utf-8-sig"))
        print(result["preset"], result["stage"], result["error"], str(result_path), flush=True)
        if args.xr == "blocked-ray":
            return 0 if code and not result["passed"] and result["stage"] == "open-discovery-hover" else 1
        fetched = args.xr == "motion" or (counts[".m3u8"] and counts[".ts"])
        if args.xr == "avm-only": fetched = counts["avmCatalogs"] > 0 and counts["avmTickets"] == 0
        if args.xr == "panel-sweep": fetched = counts[".png"] >= 12 and counts["avmTickets"] == 0
        if args.xr == "player-contract":
            fetched = all(counts[k] for k in ("switchOpenManifest", "switchFullManifest", "switchLaterSegment", "switchRangeSeek"))
        return 0 if not code and result["passed"] and fetched else 1
    if not code:
        path = root / "breakpoints_closed_loop_report.json"
        if not path.exists() or path.stat().st_mtime < started:
            print("Unity exited before writing this run's PlayMode report")
            return 1
        result = json.loads(path.read_text(encoding="utf-8-sig"))
        if not result.get("sceneUnchanged"):
            print("PlayMode report did not confirm an unchanged authored scene")
            return 1
        if args.suite == "bili-music":
            return 0 if result["passed"] and all(counts[k] for k in
                ("bili_fav_list", "bili_fav_resources", "bili_playurl", "bili_subtitle_json")) else 1
        if args.suite == "appearance":
            return 0 if result["passed"] else 1
        ok = counts["avmTickets"] >= 4 and counts["avmStateMismatch"] == 0 and counts["playlistFinished"] == 1 and all(counts[k] for k in
             ("spatialCatalogs", "avmCatalogs", ".m3u8", ".ts", "signedMp4", "watchSnapshots", "openEventRequests", "newEventSegments",
              "pcFolderPages", "pcFolderTickets", "pcFolderState", "pcFolderPreview", "photoThumb", "photoMono", "photoStereo",
              "switchOpenManifest", "switchFullManifest", "switchLaterSegment", "switchRangeSeek",
              "bili_spi", "bili_nav", "bili_rcmd", "bili_wbi_signed", "bili_tv_qr", "bili_app_rcmd", "bili_app_rcmd_p1", "bili_app_rcmd_p2", "bili_rcmd_web_v8_showlist", "bili_view", "bili_playurl", "bili_stream", "rtxQualityPreset",
              "bili_player_v2", "bili_subtitle_json", "bili_dm_seg", "bili_pgc_season", "bili_pgc_playurl",
              "bili_ogv_playview", "bili_pgc_v2_playurl", "bili_pgc_v2_ep78099_ok", "bili_playurl_vip_initial", "bili_playurl_supplement", "bili_playurl_vip_seq_ok", "bili_fav_list", "bili_fav_resources",
              "bili_uploader_card", "bili_uploader_arc", "bili_uploader_order_pubdate", "bili_uploader_order_click", "bili_uploader_order_stow",
              "partition", "rotationClean")) and counts["queuePosts"] == 1 and counts["lock"] == counts["unlock"] == 0 and counts["bili_playurl_try_look_violation"] == 0 and counts["bili_dup_cookie"] == 0 and counts["bili_token_cookie_leak"] == 0 and counts["bili_fav_list"] >= 2
        ok = ok and not counts["separateMetrics"] and not counts["extraFocus"] and not counts["pcFolderLeak"] and counts["realtimeFocus"] == 2
        ok = ok and counts["photoStereo"] - counts["photoStereoBusy"] == 2 and counts["photoStereoBusy"] == 31
        result["loopbackRequests"] = dict(counts)
        result["passed"] = bool(result["passed"] and ok)
        if not ok:
            result["failure"] = "Incomplete media or AVM state requests"
        path.write_text(json.dumps(result, indent=2, ensure_ascii=False) + "\n", encoding="utf-8")
        return 0 if result["passed"] else 1
    return code


if __name__ == "__main__":
    raise SystemExit(main())
