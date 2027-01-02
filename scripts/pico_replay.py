"""Run the shared XR fixtures on the PICO emulator with a --replay build.

wave2-repeat runs wave2-live first unless it just passed. For pico-gpu set
SPATIAL_NUNIF_DIR to the nunif source and NUNIF_HOME to the models directory
containing iw3/pretrained_models/hub.
"""
import argparse
from collections import Counter
from contextlib import ExitStack
import hashlib
import io
import json
import math
import os
from pathlib import Path
import re
import secrets
import shlex
import statistics
import subprocess
import sys
import threading
import time
import uuid

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "quest-apk/Tools"))
from replay_quest import PRIVATE, PORT, AVM_PORT, replay_media, panel_chart, room_marker
from verify_playmode import make_media, serve, check_pico_wave3
from pico_frame_trace import check_trace
from pico_media_check import APP, swan

ACTIVITY = APP + "/com.abplayer.xr.AbPlayerActivity"
PRESETS = ("motion", "tour", "left", "hand", "avm-only", "avm", "formats", "presentation", "relight",
           "relight-no-room", "relight-mesh", "keyboard", "panel-sweep",
           "wave3-pico-grid", "wave3-pico-loss", "wave3-pico-settings", "wave3-pico-switch",
           "wave3-pico-stereo", "wave3-pico-pc",
           "blocked-ray", "faults", "player-contract", "stage3", "depth-timing", "wave2-live", "wave2-repeat",
           "wave2-pc", "wave2-parts", "wave2-seek", "wave2-long", "pico-depth", "pico-space",
           "pico-scenes", "pico-visuals", "pico-input", "pico-input-switch", "pico-hand-drag", "pico-controller", "pico-photos", "pico-bili",
           "pico-loopback", "pico-gpu", "pico-ui")
DEFAULT = ("motion", "avm-only", "tour", "left", "hand", "avm", "formats", "player-contract")
SCENES = {"scene-obsidian-lake", "scene-lecture-301", "scene-passthrough",
          "scene-mist-meadow", "scene-mist-meadow-wheat", "scene-screening-room"}
DEPTH_SCENES = {"depth-meadow", "depth-passthrough"}
VISUALS = ("visual-clean", "visual-spill", "visual-both", "visual-inward", "visual-outward",
           "visual-linked", "visual-restored", "visual-off")
PHOTOS = {"photo-original", "photo-device", "photo-pc", "photo-portrait"}
DESKTOP = {"desktop-video", "desktop-photo"}
GPU = {"desktop-sbs", "desktop-v3"}
BILI = {"bili-video"}
RELIGHT_CHECKS = ("visual-normal-dark", "visual-immersive-dark", "visual-normal-restored",
                  "visual-room", "visual-room-normal",
                  "visual-normal-full", "visual-immersive-full")
VISUAL_CHECKS = (*VISUALS, *RELIGHT_CHECKS, "visual-spill-outward", "visual-room-bare", "visual-room-outward",
                 "visual-room-normal-bare", "visual-room-normal-outward")
VISIBLE = set(VISUAL_CHECKS) | SCENES | DEPTH_SCENES | PHOTOS | DESKTOP | GPU | BILI | {
    "avm-flat-mono", "video-first-frame", "flat-mono", "flat-tb"}
AUTH_AND_PLAYBACK = {
    "bili_qr_generate": 2, "bili_qr_poll": 4, "bili_login_ok": 2, "bili_login_rejected": 2,
    "bili_suggest": 1, "bili_history": 1, "bili_toview": 1, "bili_search": 1, "bili_fav_items": 2,
    "bili_dash_max": 1, "bili_pgc_playurl": 2, "bili_dm_seg": 1,
    "bili_subtitle_json": 1, "bili_720": 1,
}
PAIRED = {"pico-loopback", "pico-gpu"}
INPUT = {"pico-input", "pico-hand-drag", "pico-controller"}


def log_errors(output):
    bad = set(re.findall(r"\b(\w+Exception):", output))
    # Unity prints the startup report again after the first UI layer. A
    # [FAILURE] summary ending in "(1x)" is not a new xrEndFrame call.
    before, visible, after = output.partition("[ABPlayerCanvas] Compositor visible:")
    errors = r"\[Error\s*\]\s+xrEndFrame:\s+(XR_ERROR_\w+)"
    startup = re.findall(errors, before)
    if startup:
        print("  before first UI submit", startup, flush=True)
    bad.update(startup)
    bad.update(re.findall(errors, after))
    if "Scudo ERROR:" in output or "corrupted chunk header" in output:
        bad.add("allocator corruption")
    if re.search(r"(?:signal \d+ \(SIG\w+\)|Fatal signal \d+|FATAL EXCEPTION:)", output):
        bad.add("native or Java crash")
    return bad


def active_editor(ime, pid):
    """Allow the Android test to enter text only into its own current IME connection."""
    editor = re.search(r"(?ms)^ *mCurClient=.*?\bmInputShown=(true|false)", ime)
    if not editor or editor[1] != "true":
        return False
    clients = [s for s in editor[0].splitlines() if "mCurClient=" in s or "mCurFocusedWindowClient=" in s]
    owners = [s for s in editor[0].splitlines() if "mCurFocusedWindow=" in s or "packageName=" in s]
    matches = any(re.search(r"\bmPid=" + re.escape(pid) + r"\b", s) for s in clients)
    return matches and (not owners or any(APP in line for line in owners))


def marker_position(png):
    import numpy as np
    from PIL import Image
    from scipy.ndimage import label, center_of_mass
    image = Image.open(io.BytesIO(png)).convert("RGB")
    image.thumbnail((1024, 1024))
    # A translucent white pointer can cross the marker. Detect magenta
    # chroma through the line without joining any fully white pixels.
    r, g, b = np.asarray(image, dtype=np.int16).transpose(2, 0, 1)
    blobs, count = label((r > 185) & (b > 185) & (r - g > 38) & (b - g > 38))
    if not count:
        return None
    areas = np.bincount(blobs.ravel())[1:]
    biggest = areas.max()
    if biggest < 70 or (areas > biggest * .45).sum() != 1:
        return None
    y, x = center_of_mass(blobs, blobs, int(areas.argmax()) + 1)
    return round(float(x) / image.width, 5), round(float(y) / image.height, 5)


def check_markers(marks):
    if set(marks) != {f"space-{mode}-{n}" for mode in ("quad", "world") for n in range(6)}:
        return False
    quad, world = ([marks[f"space-{mode}-{n}"] for n in range(6)] for mode in ("quad", "world"))
    delta = max(math.dist(a, b) for a, b in zip(quad, world))
    closure = max(math.dist(path[0], path[-1]) for path in (quad, world))
    print(f"  max screen difference {delta:.2%}, return drift {closure:.2%}", flush=True)
    moves = all(path[1][0] < path[0][0] - .025 and path[2][0] > path[0][0] + .025
                and path[2][1] > path[0][1] + .012 and path[3][0] > path[0][0] + .04
                and path[4][0] < path[0][0] - .04 for path in (quad, world))
    return moves and delta <= .005 and closure <= .002


def visual_sample(image):
    """Measure the same paused split red/blue frame on the emulator mirror at full resolution."""
    import numpy as np
    w, h = image.size
    result = []
    for x, channel in ((.349, 0), (.656, 2)):
        # The fixture's random run marker covers about 1.5% of the mirror
        # and can cross either edge of the red sample. Keep it below half
        # the row median, still clear of the reticle and the centre seam.
        strip = image.crop((int(w * (x - .027)), 0, int(w * (x + .027)), int(h * .44)))
        rgb = np.median(np.asarray(strip), axis=1)
        dominance = rgb[:, channel] - np.max(np.delete(rgb, channel, axis=1), axis=1)
        center = np.median(rgb[int(h * .415):], axis=0)
        outer = np.median(dominance[int(h * .272):int(h * .31)])
        edge = dominance[int(h * .32):int(h * .41)]
        high = np.flatnonzero(edge >= 200)
        if not high.size or np.median(dominance[int(h * .415):]) < 195:
            return None
        end = high[0]
        low = np.flatnonzero(edge[:end] < 55)
        if not low.size:
            return None
        far = np.median(rgb[int(h*.10):int(h*.14)],axis=0)
        # In the reference room the shelf shadow below the cushion is
        # outside the halo. A constant fill lifts it even on a dark cut.
        shadow = image.crop((int(w*(x-.027)),int(h*.935),int(w*(x+.027)),int(h*.966)))
        dark = np.median(np.asarray(shadow), axis=(0,1))
        # Sample both sides of the synthetic table as well. A dark centre
        # alone misses coloured arcs on the exposed floor next to the top.
        ox = .24 if channel == 0 else .79
        floor = image.crop((int(w*(ox-.016)),int(h*.935),int(w*(ox+.016)),int(h*.947)))
        outer_dark = np.median(np.asarray(floor), axis=(0,1))
        # Check for a black seam in the unfeathered minimum-ambient case.
        # Compare the last few wall pixels with the same strip further out.
        y = low[-1] + int(h * .32)
        rim = rgb[y-max(1,int(h*.004)):y+1].mean(axis=1).min()
        # The paused film's translucent toolbar covers y=.312..354. It stays
        # visible when the real room is black and is not a wall reference.
        wall = np.median(rgb[int(h*.25):int(h*.265)].mean(axis=1))
        # On the fixed mirror the two sides of the film are at .22 and .80.
        # The dark cabinet on the right shows a pale halo even when a bright
        # wall above the screen does not. Measure all channels on both sides.
        sx = .20 if channel == 0 else .82
        side = image.crop((int(w*(sx-.007)),int(h*.48),int(w*(sx+.007)),int(h*.56)))
        exterior = np.median(np.asarray(side), axis=(0,1))
        result.append((end - low[-1], np.max(np.diff(edge)), outer, end + int(h * .32),
                       *center, *far, *dark, (rim+1)/(wall+1), *exterior, *outer_dark))
    return np.array(result)


def check_visuals(samples):
    import numpy as np
    if not all(name in samples for name in VISUAL_CHECKS):
        return False
    clean, spill, both, inward, outward, linked, restored, off = [samples[k] for k in VISUALS]
    normal, immersive, again, room, room_normal, full, bright = [samples[k] for k in RELIGHT_CHECKS]
    outward_spill, bare_room, outward_room = (samples[k] for k in
        ("visual-spill-outward", "visual-room-bare", "visual-room-outward"))
    normal_bare = samples["visual-room-normal-bare"]
    normal_outward = samples["visual-room-normal-outward"]
    for name, sample in samples.items():
        print(" ", name, "edge px, max step, outside chroma, inner y, center RGB, far RGB, shadow RGB, rim/wall, side RGB, floor RGB",
              sample.round(2).tolist(), flush=True)
    def wall(s):
        return s[:,7:10].mean(axis=1)
    # No spatial spill in the Quest baseline. A scan must not change the
    # two wall samples, the cabinet, or the floor at the same brightness.
    for empty, scanned in ((normal, normal_bare), (immersive, bare_room)):
        if np.max(abs(empty[:,7:13]-scanned[:,7:13])) > 4 or np.max(abs(empty[:,14:]-scanned[:,14:])) > 4:
            return False
    # A local colour cast over the split red/blue fixture used to create a
    # second, larger screen. Detect it independently of the soft edge.
    if any(np.max(abs(s[:,2]-clean[:,2]))>5 for s in (spill,both,restored,off)):
        return False
    if any(np.max(abs(s[:,2]-normal[:,2]))>4 for s in (normal_bare,room_normal,normal_outward)):
        return False
    if any(np.max(abs(s[:,2]-immersive[:,2]))>4 for s in (bare_room,room,outward_room)):
        return False
    passthrough = (clean, spill, both, restored, off, normal, immersive, again, room, room_normal, full, bright,
                   outward_spill, bare_room, outward_room, normal_bare, normal_outward)
    # Only the feather changes within each pair. Keep its soft inner edge
    # without painting the perimeter over the surrounding room.
    for bare, feather in ((spill, both), (spill, outward_spill), (bare_room, room), (bare_room, outward_room),
                          (normal_bare, room_normal), (normal_bare, normal_outward)):
        if (np.max(abs(feather[:,14:17] - bare[:,14:17])) > 4 or np.min(feather[:,13]) <= .55 or
                np.any(feather[:,0] <= bare[:,0] + 4)):
            return False
    return bool(all(np.max(abs(s[:, 4:7] - clean[:, 4:7])) <= 6 for s in samples.values()) and
                all(s[:,10:13].max() <= 35 and np.ptp(s[:,10:13],axis=1).max() <= 14 for s in passthrough) and
                all(s[:,17:20].max() <= 35 and np.ptp(s[:,17:20],axis=1).max() <= 14 for s in passthrough) and
                min(normal[:,13].min(),again[:,13].min()) > .55 and
                np.max(abs(normal[:,2])) < 4 and np.max(normal[:,7:13]) < 4 and
                np.max(normal[:,14:20]) < 4 and
                np.min(wall(immersive)-wall(normal)) > 25 and np.min(wall(room)-wall(room_normal)) > 25 and
                np.min(wall(full)-wall(clean)) > 10 and np.min(wall(bright)-wall(spill)) > 10 and
                np.min(wall(clean)-wall(normal)) > 25 and np.min(wall(spill)-wall(immersive)) > 5 and
                np.max(abs(wall(again)-wall(normal))) < 8 and
                np.max(abs(wall(restored)-wall(spill))) < 5 and np.max(abs(wall(off)-wall(clean))) < 5 and
                np.all(room_normal[:, 0] > room[:, 0]+4) and
                np.max(abs(again[:, 2] - normal[:, 2])) < 4 and
                np.max(abs(restored[:, 2] - spill[:, 2])) < 4 and
                np.max(abs(off[:, 2] - clean[:, 2])) < 4 and
                np.all(inward[:, 0] > linked[:, 0] + 4) and
                np.all(inward[:, 1] < linked[:, 1] * .6) and
                np.all(outward[:, 0] > linked[:, 0] + 4) and
                np.all(outward[:, 3] - outward[:, 0] < linked[:, 3] - linked[:, 0] - 4) and
                np.all(outward[:, 3] < inward[:, 3] - 4) and
                np.all(both[:, 1] < spill[:, 1] * .8))


def check_panel(samples, events):
    """Measure the mirror's one view and the two eye projections recorded in Unity."""
    for group in (0, 1):
        group_scores = {key: value for key, value in samples.items() if key.startswith(f"chart-{group}-")}
        if len(group_scores) != 10 or any(not s for s in group_scores.values()):
            return False
        ref = statistics.median(group_scores[f"chart-{group}-{n}-away"]["edge"] for n in (0, 1))
        ratios = [s["edge"] / ref for s in group_scores.values()]
        control = statistics.median(s["blurControl"] / s["edge"] for s in group_scores.values())
        print(f"  chart {group} edge ratio {min(ratios):.3f}..{max(ratios):.3f} blurred {control:.3f}", flush=True)
        if not (.88 <= min(ratios) and max(ratios) <= 1.12 and control < .75):
            return False
    for size in (1, 4):
        widths = [(samples.get(f"depth-{size}-{distance}") or {}).get("width", 0)
                  for distance in (200, 55, 39, 20, 8)]
        print(f"  room marker {size}x widths {widths}", flush=True)
        if min(widths) <= 0 or not all(a < b for a, b in zip(widths, widths[1:])) or widths[3] <= 2 * widths[1]:
            return False
    poses = [s["details"] for s in events if s["name"] == "room-panel-depth"]
    return (len(samples) == 32 and len(poses) == 12 and
            all(p["worldRooted"] and abs(p["planeOffset"]) < .001 and p["eyeError"] < .001 for p in poses))


class TransportLost(RuntimeError):
    """ADB disappeared while a fixture was running, e.g. after a Unity SDK restart."""


class FixturePorts:
    """Share the two loopback services without giving the headset tour access to emulator controls."""
    def __init__(self, run):
        self.run = run

    def unmap(self, port, dest):
        mappings = (line.split() for line in self.run("reverse", "--list").splitlines())
        if any(fields[-2:] == [port, dest] for fields in mappings):
            self.run("reverse", "--remove", port)

    def bind_port(self, stack, port, dest):
        self.run("reverse", "--no-rebind", port, dest)
        stack.callback(self.unmap, port, dest)

    def start(self, stack, media, counts, run, preset):
        for role, port in (("spatial", PORT), ("avm", AVM_PORT)):
            server = stack.enter_context(serve(media, counts, run, preset, role=role,
                                               output_profile="pico_space_pro"))
            self.bind_port(stack, port, f"tcp:{server.server_port}")
            threading.Thread(target=server.serve_forever, daemon=True).start()
            stack.callback(server.shutdown)


class Emulator:
    def __init__(self, args):
        self.adb = [args.adb, "-s", args.serial]
        self.ports = FixturePorts(self.run)
        if not re.fullmatch(r"emulator-\d+", args.serial):
            raise RuntimeError("Replay is emulator-only")
        self.run("wait-for-device")
        devices = subprocess.check_output([args.adb, "devices", "-l"], text=True, timeout=12)
        if not swan(args.serial, devices):
            raise RuntimeError("Select a PICO swan x86_64 emulator")
        if self.pid():
            raise RuntimeError("Close the running emulator player first")
        if args.install:
            apk = args.root / "work/abplayer/pico-apk/Build/ABPlayer-PICO-Debug.apk"
            with apk.open("rb") as f:
                expected = hashlib.file_digest(f, "sha256").hexdigest()
            self.run("install", "-r", "-t", str(apk), timeout=170)
            remote = self.shell("pm path " + APP).removeprefix("package:")
            if self.shell("sha256sum " + shlex.quote(remote)).split()[0] != expected:
                raise RuntimeError("installed APK mismatch")
        self.shell("run-as " + APP + " id")
        self.shell(f"run-as {APP} mkdir -p {PRIVATE}")
        if self.shell(f"run-as {APP} ls {PRIVATE}/request 2>/dev/null || true"):
            raise RuntimeError("Pending replay request exists")

    def run(self, *args, timeout=15):
        result = subprocess.run([*self.adb, *args], capture_output=True, timeout=timeout)
        if result.returncode:
            error = (result.stderr or result.stdout).decode(errors="replace")[:240]
            if re.search(r"device (?:'emulator-\d+' not found|offline)|transport error|no devices/emulators found|server is out of date", error):
                self.reconnect()
                raise TransportLost("adb " + args[0] + " interrupted")
            raise RuntimeError("adb " + args[0] + " failed " + error)
        return result.stdout.decode(errors="replace").replace("\r", "").strip()

    def reconnect(self):
        subprocess.run([*self.adb, "wait-for-device"], capture_output=True, timeout=30, check=True)
        devices = subprocess.check_output([self.adb[0], "devices", "-l"], text=True, timeout=12)
        if not swan(self.adb[-1], devices):
            raise RuntimeError("PICO emulator changed during reconnect")

    def shell(self, cmd):
        return self.run("shell", cmd)

    def pid(self, expected=None):
        # ADB can return an empty successful read during a transport change.
        # Never treat that as permission to launch or to discard a live run.
        for attempt in range(3):
            value = self.shell("pidof " + APP + " || echo absent")
            if value.isdecimal():
                return value
            if value == "absent" and (not expected or attempt == 2):
                return ""
            if value not in ("", "absent"):
                raise RuntimeError(f"Ambiguous emulator player PID: {value!r}")
            if attempt < 2:
                time.sleep(.15)
        raise TransportLost("No response to emulator PID query")

    def pair(self, fx):
        with fx.pairing() as pair, ExitStack() as stack:
            self.ports.bind_port(stack, f"tcp:{pair.port}", f"tcp:{pair.port}")
            command = f"am start -a android.intent.action.VIEW -d {shlex.quote(pair.deep_link)} -p {APP}"
            # Keep the disposable code off the host's process command line and out of reports.
            response = subprocess.run([*self.adb, "shell", "sh"], input=command.encode()+b"\n",
                                      capture_output=True, timeout=12)
            if response.returncode or b"Error:" in response.stdout + response.stderr:
                raise RuntimeError("Desktop pairing activity failed")
            if pair.wait().get("status") != "applied":
                raise RuntimeError("Desktop pairing receipt was not applied")
            print("  paired desktop AVM + Spatial", flush=True)

    def replay(self, media, preset, verbose=False):
        run = uuid.uuid4().hex
        remote = f"{PRIVATE}/runs/{run}"
        counts = Counter()
        token = secrets.randbelow(2**30) + 1
        extra = f" --ei abplayer_input_check {token}" if preset in INPUT else ""
        with ExitStack() as stack:
            if preset in PAIRED:
                from urllib.parse import urlsplit
                sys.path.insert(0, str(ROOT))
                from services.spatial.scripts.pico_loopback import fixture
                fx = stack.enter_context(fixture(dynamic=True, gpu=preset == "pico-gpu"))
                for url in (fx.avm, fx.spatial):
                    port = f"tcp:{urlsplit(url).port}"
                    self.ports.bind_port(stack, port, port)
            self.ports.start(stack, media, counts, run, preset)
            if self.pid():
                raise RuntimeError("Emulator player is busy")
            since = self.shell("date +%s.%N")
            request = f"{PRIVATE}/request"
            # SELinux disallows link() in this sandbox. Publish atomically using
            # a no-clobber rename, and detect another runner winning the race.
            script = (f"echo {run} {preset} > {request}.{run} && "
                      f"mv -n {request}.{run} {request} && test ! -e {request}.{run}")
            pid = None
            try:
                self.shell(f"run-as {APP} sh -c " + shlex.quote(script))
                self.shell("am start -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -n " +
                           ACTIVITY + extra)
                end = time.monotonic() + (530 if preset in ("wave2-long", "pico-gpu") else
                                           320 if preset in ("panel-sweep", "wave2-repeat", "wave2-pc") else 180)
                last_stage = ""
                seen = set()
                marks = {}
                backgrounds = {}
                input_sent = False
                check_crash = 0
                trace = {}
                while time.monotonic() < end:
                    time.sleep(.4)
                    current = self.pid(expected=pid)
                    if pid and current != pid:
                        raise RuntimeError("emulator player exited or restarted")
                    if not current:
                        continue
                    pid = current
                    def logs():
                        return self.run("logcat", "-d", "-T", since, "--pid=" + pid, "-s", "Unity:I",
                                        "AndroidRuntime:E", "CRASH:E", "scudo:I", "libc:F", "ABPlayerFrame:I")
                    if time.monotonic() >= check_crash:
                        check_crash = time.monotonic() + 3
                        failures = self.run("logcat", "-d", "-T", since, "--pid=" + pid, "-s",
                                            "AndroidRuntime:E", "CRASH:E", "scudo:I", "libc:F", "ABPlayerFrame:I")
                        trace.update(dict.fromkeys(line for line in failures.splitlines() if "ABPlayerFrame:" in line))
                        faults = log_errors(failures)
                        if faults:
                            raise RuntimeError(f"{last_stage}: {sorted(faults)}")
                    if preset in INPUT and not input_sent and f"[ABPlayerInput] run={token} ready" in logs():
                        from pico_input_check import run_input
                        input_sent = True
                        run_input(self.adb, pid, token, controller=preset == "pico-controller",
                                  hand_drag=preset == "pico-hand-drag")
                    poll = (f"cd {remote} 2>/dev/null || exit 0; "
                            "if [ -f result.json ]; then cat result.json; "
                            "elif [ -f checkpoint ]; then echo check=$(cat checkpoint); "
                            "elif [ -f stage ]; then echo stage=$(cat stage); fi")
                    msg = self.shell(f"run-as {APP} sh -c " + shlex.quote(poll))
                    if preset == "keyboard" and msg == "stage=quest-keyboard-entry" and "editor" not in seen:
                        if active_editor(self.shell("dumpsys input_method"), pid):
                            self.shell(f"run-as {APP} touch {remote}/ime-ready.ack")
                            seen.add("editor")
                    if msg.startswith("check="):
                        step = msg[6:]
                        if preset == "panel-sweep" and step not in marks and re.fullmatch(
                                r"chart-[01]-[01]-(?:away|0|2|5|handle)|depth-[14]-(?:200|55|39|20|8|back)", step):
                            png = subprocess.check_output([*self.adb, "exec-out", "screencap", "-p"], timeout=16)
                            data = (panel_chart if step.startswith("chart-") else room_marker)(png, views=1)
                            if data or step.endswith("-back"):
                                marks[step] = data[0] if data else None
                                print(" ", step, marks[step], flush=True)
                                self.shell(f"run-as {APP} touch {remote}/{step}.ack")
                        if preset == "pico-space" and step not in marks and re.fullmatch(r"space-(world|quad)-[0-5]", step):
                            mark = marker_position(subprocess.check_output([*self.adb, "exec-out", "screencap", "-p"], timeout=12))
                            if mark:
                                print(" ", step, mark, flush=True)
                                marks[step] = mark
                                self.shell(f"run-as {APP} touch {remote}/{step}.ack")
                        if step in VISIBLE and step not in seen:
                            if not self.check_video(step, backgrounds):
                                continue
                            print("  visible", step, flush=True)
                            self.shell(f"run-as {APP} touch {remote}/{step}.ack")
                            seen.add(step)
                    if msg.startswith("stage=") and msg != last_stage:
                        last_stage = msg
                        if preset in PAIRED and msg == "stage=desktop-pair" and "paired" not in seen:
                            self.pair(fx)
                            seen.add("paired")
                        if verbose:
                            print(" ", msg, flush=True)
                    if not msg.startswith("{"):
                        continue
                    result = json.loads(msg)
                    if (result["run"], result["preset"], result["platform"]) != (run, preset, "Android"):
                        raise RuntimeError("Wrong replay response")
                    output = logs()
                    trace.update(dict.fromkeys(line for line in output.splitlines() if "ABPlayerFrame:" in line))
                    if verbose and preset in ("pico-space", "motion"):
                        for line in [s for s in output.splitlines() if "ABPlayerFrame" in s][:28]:
                            print(" ", line, flush=True)
                    bad = log_errors(output)
                    try:
                        print(" ", check_trace("\n".join(trace)), flush=True)
                    except RuntimeError as exc:
                        bad.add(str(exc))
                    ok = result["passed"] and not bad and not counts["wrongProfile"] and not counts["wrongPhotoSize"]
                    if preset.startswith("wave3-pico-"):
                        errors = check_pico_wave3(preset, result["steps"], counts)
                        if errors:
                            print("  wave3", errors, flush=True)
                            ok = False
                    if preset == "panel-sweep":
                        ok &= check_panel(marks, result["steps"]) and counts[".png"] >= 12 and not counts["avmTickets"]
                    if preset == "pico-bili":
                        missing = [key for key, expected in AUTH_AND_PLAYBACK.items() if counts[key] < expected]
                        for key in ("triple", "post", "reply"):
                            if counts[key] != 1:
                                missing.append(f"{key} expected once, got {counts[key]}")
                        if not (counts["bili_durl"] or counts["bili_audio"]):
                            missing.append("muxed stream or separate audio track")
                        if missing:
                            print("  missing Bili fixture calls", ", ".join(missing), flush=True)
                        ok &= BILI <= seen and not missing
                    if preset == "keyboard":
                        ok &= "editor" in seen and counts["bili_search"] > 0
                    steps = {it["name"] for it in result["steps"]}
                    if preset == "pico-input-switch":
                        ok &= {"gaze-intent", "hand-aim", "web-touch", "cancel-seek"} <= steps
                        ok &= any(it["name"] == "hand-aim" and it["details"].get("systemSwitch") is True
                                  for it in result["steps"])
                    if preset == "faults":
                        ok &= {"terminal-error", "after-first-frame-recovery"} <= steps
                        ok &= all(counts[k] for k in ("faultManifests", ".ts", "faultResponses",
                                                      "faultOriginalResponses", "restoredOriginal"))
                        ok &= not counts["brokenMedia"]
                    if preset == "wave2-seek":
                        ok &= {"seek-cadence", "seek-realtime"} <= steps
                        ok &= counts["seekManifest"] > 0 and counts["seekSegment"] >= 4 and counts["scrubPreview"] > 0
                    if preset == "pico-photos":
                        ok &= PHOTOS <= seen and counts["photoStereoBusy"] >= 1 and counts["photoThumb"] > 0
                    if preset in ("presentation", "relight", "relight-no-room", "relight-mesh"):
                        ok &= {"feather-focus-on", "feather-focus-off"} <= steps
                    if preset == "pico-visuals":
                        ok &= {"panel-irradiance", "panel-highlight", "panel-mean", "panel-table", "panel-shadow"} <= steps
                        ok &= check_visuals(backgrounds)
                    if preset in ("pico-scenes", "pico-depth"):
                        expected = SCENES if preset == "pico-scenes" else DEPTH_SCENES
                        ok &= expected <= seen
                        if expected <= seen:
                            from itertools import combinations
                            distances = [round(float(abs(a - b).mean()), 2)
                                         for a, b in combinations(backgrounds.values(), 2)]
                            print("  scene background deltas", distances, flush=True)
                            ok &= min(distances) > 5
                    if preset == "pico-space":
                        ok &= check_markers(marks)
                    if preset in PAIRED:
                        events = {it["name"]: it["details"] for it in result["steps"]}
                        ok &= DESKTOP <= seen and "paired" in seen
                        ok &= events.get("desktop-video", {}).get("FileId") == fx.video_id
                        ok &= events.get("desktop-photo", {}).get("PhotoId") == fx.photo_id
                        ok &= all(events.get(name, {}).get("LibraryId") == fx.library for name in DESKTOP)
                        if preset == "pico-gpu":
                            ok &= GPU <= seen and GPU <= events.keys()
                    if preset == "blocked-ray":
                        ok &= "blocked-ray" in steps
                    if preset in INPUT:
                        ok &= input_sent
                    if not counts["bili_rcmd"] and not counts["bili_popular"]:
                        raise RuntimeError("No isolated Bili feed request")
                    print("PASS" if ok else "FAIL", preset, result["stage"], result.get("error") or "",
                          sorted(bad) if bad else "", "steps", len(result["steps"]), flush=True)
                    if verbose or not ok:
                        print("  requests", dict(counts), flush=True)
                        for event in result["steps"] if verbose else result["steps"][-3:]:
                            print(" ", event["name"], str(event["details"])[:500], flush=True)
                        if bad:
                            print("\n".join(x[:300] for x in logs().splitlines() if "Exception:" in x)[-1200:])
                    return ok
                raise RuntimeError(f"timeout {last_stage}, fixture requests {dict(counts)}")
            finally:
                # Only this random run's private scratch in the emulator. Never touch old runs.
                cleanup = (f"if [ -f {request} ] && grep -q '^{run} ' {request}; then rm -f {request}; fi; "
                           f"rm -f {request}.{run}; rm -rf {remote}")
                for attempt in range(2):
                    try:
                        if pid and self.pid(expected=pid) == pid:
                            self.shell("am force-stop " + APP)
                        self.shell(f"run-as {APP} sh -c " + shlex.quote(cleanup))
                        break
                    except TransportLost:
                        if attempt:
                            raise

    def check_video(self, step, backgrounds):
        # PICO's screencap is a single view. Check the actual visible primary color(s)
        # here. The separately instrumented quad and projection checks cover stereo.
        if APP + "/" not in self.shell("dumpsys activity activities | grep mFocusedApp | head -1"):
            return False
        try:
            png = subprocess.check_output([*self.adb, "exec-out", "screencap", "-p"], timeout=12)
        except (subprocess.CalledProcessError, subprocess.TimeoutExpired):
            # A failed capture does not authorize skipping a visual assertion.
            # Leave the checkpoint pending for the bounded replay loop.
            return False
        if not png.endswith(b"IEND\xaeB\x60\x82"):
            # The emulator sometimes returns a successful but truncated PNG.
            # Retry this same checkpoint without acknowledging it.
            return False
        if step in VISUAL_CHECKS:
            from PIL import Image
            sample = visual_sample(Image.open(io.BytesIO(png)).convert("RGB"))
            if sample is None:
                return False
            backgrounds[step] = sample
            return True
        if step in PHOTOS | SCENES | DEPTH_SCENES | DESKTOP | GPU | BILI:
            import numpy as np
            from PIL import Image
            im = np.asarray(Image.open(io.BytesIO(png)).convert("RGB").resize((256, 256)), dtype=np.int16)
            r, g, b = im[50:206, 50:206].transpose(2, 0, 1)
            red_pixels = (r > 115) & (r > np.maximum(g, b) * 1.6)
            blue_pixels = (b > 100) & (b > np.maximum(r, g) * 1.6)
            if step in SCENES | DEPTH_SCENES:
                if step == "scene-screening-room":
                    if folder := os.getenv("ABPLAYER_STUDIO_PREVIEW"):
                        Path(folder, step + ".png").write_bytes(png)
                    # The movie must be visible with the room lights down.
                    # Reject an empty or magenta environment around the panel.
                    outside = np.concatenate([im[:44], im[-44:]], axis=0)
                    if outside[:, :, 1].mean() < 4 or np.mean((outside[:, :, 0] > 230) &
                            (outside[:, :, 1] < 12) & (outside[:, :, 2] > 230)) > .01:
                        return False
                backgrounds[step] = np.concatenate([im[:44], im[-44:]], axis=0)
                # The fixture is red on the left and blue on the right.
                # Reject a black screen even if coloured scenery surrounds it.
                return min(red_pixels[30:106, 28:78].sum(), blue_pixels[30:106, 78:128].sum()) > 240
            red, blue = red_pixels.sum(), blue_pixels.sum()
            if step == "photo-pc":
                return max(red, blue) > 700 and min(red, blue) < .2 * max(red, blue)
            if step in ("desktop-video", "desktop-sbs", "bili-video"):
                green = ((g > 90) & (g > np.maximum(r, b) * 1.5)).sum()
                return min(red, green, blue) > 180
            orange = (r > 140) & (g > 65) & (r > 1.18 * g) & (g > b * 1.5)
            y, x = np.nonzero(orange)
            if len(x) < 150:
                return False
            if step in ("desktop-photo", "desktop-v3"):
                return .8 < x.std() / max(1, y.std()) < 1.25 and x.mean() < 78
            return (x.std() < y.std()) if step == "photo-portrait" else (x.std() > y.std())
        rgb = subprocess.check_output(["ffmpeg", "-v", "error", "-i", "pipe:0", "-vf", "scale=160:160,crop=88:48",
                                       "-pix_fmt", "rgb24", "-f", "rawvideo", "pipe:1"], input=png, timeout=12)
        red = blue = 0
        for r, g, b in zip(rgb[::3], rgb[1::3], rgb[2::3]):
            red += r > 115 and r > max(g, b) * 1.6
            blue += b > 100 and b > max(r, g) * 1.6
        if step in ("avm-flat-mono", "flat-mono"):
            return min(red, blue) > 160
        return max(red, blue) > 600 and min(red, blue) < .2 * max(red, blue)


def run_preset(emu, directory, preset, verbose, *, live_passed=False):
    """Keep the writer and reader of the restart preference in adjacent processes."""
    for attempt in range(2):
        try:
            if preset == "wave2-repeat" and not live_passed:
                print("PREREQUISITE wave2-live for wave2-repeat", flush=True)
                if not emu.replay(directory, "wave2-live", verbose):
                    raise RuntimeError("wave2-live failed before the restart check")
            return emu.replay(directory, preset, verbose)
        except TransportLost:
            if attempt:
                raise
            # A disconnected reader may already have consumed its preference.
            live_passed = False
            print("RESTART", preset, "after ADB transport loss", flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--root", type=Path, default=os.getenv("PICO_ROOT", "H:/pico"))
    parser.add_argument("--adb")
    parser.add_argument("--serial", required=True)
    parser.add_argument("--install", action="store_true", help="install --replay APK only in the emulator")
    parser.add_argument("--presets", nargs="+", choices=PRESETS, default=DEFAULT)
    parser.add_argument("--verbose", action="store_true")
    args = parser.parse_args()
    args.adb = args.adb or str(args.root / "sdk/android/platform-tools/adb.exe")
    emu = Emulator(args)
    failed = []
    with ExitStack() as stack:
        media = {}
        live_passed = False
        for preset in args.presets:
            profile = preset if preset in ("wave2-seek", "wave2-long", "panel-sweep") else "player-contract"
            if profile not in media:
                base = args.root / "work/abplayer/fixtures"
                base.mkdir(parents=True, exist_ok=True)
                directory = stack.enter_context(replay_media(base, False, unique=True))
                make_media(directory, uuid.uuid4().hex, profile)
                media[profile] = directory
            print("RUN", preset, flush=True)
            try:
                ok = run_preset(emu, media[profile], preset, args.verbose, live_passed=live_passed)
            except (RuntimeError, subprocess.SubprocessError) as exc:
                print("FAIL", preset, str(exc), flush=True)
                ok = False
            live_passed = preset == "wave2-live" and ok
            if not ok:
                failed.append(preset)
    print(f"{len(args.presets) - len(failed)}/{len(args.presets)} passed", " ".join(failed))
    return int(bool(failed))


if __name__ == "__main__":
    sys.exit(main())
