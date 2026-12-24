"""ABPlayer PICO checks. No screenshots, pairing or permission changes."""
import argparse
from collections import Counter
from contextlib import ExitStack
import json
import math
import os
from pathlib import Path
import re
import secrets
import shlex
import subprocess
import sys
import time
import uuid

PACKAGE = "com.abplayer.vr"
ACTIVITY = PACKAGE + "/com.abplayer.xr.AbPlayerActivity"
POWER = "stay_on_while_plugged_in"
HOME = "com.picoxr.launcher/"
ROOM = "com.pvr.seethrough.setting/"


def assess(lines, token, focused, room, require_motion=False, min_hz=0):
    marker = f"[ABPXr] run={token} "
    rows = [s.split(marker, 1)[1].strip() for s in lines.splitlines() if marker in s]
    if any("FATAL EXCEPTION" in line or "Fatal signal " in line for line in lines.splitlines()):
        return 1, "crash"
    windows = []
    moved = False
    for row in rows:
        print(row)
        if row == "start":
            continue
        d = dict(re.findall(r"(\w+)=(\S+)", row))
        if "first" in d:
            if d["valid"] != "True" or int(d["result"]) < 0:
                return 1, "invalid or rejected first quad"
            continue
        if d.get("layer") != "panel":
            continue
        values = {k: float(d[k]) for k in
                  "packing n hz p95ms maxms skipped invalid rejected driftMM driftDeg moveMM turnDeg".split()}
        if not all(map(math.isfinite, values.values())) or values["packing"] != 1:
            return 1, "invalid panel data"
        if values["invalid"] or values["rejected"] or values["skipped"] < 0:
            return 1, "invalid stereo submission"
        if values["driftMM"] > 1 or values["driftDeg"] > .1:
            return 1, "panel moved during fixed-panel test"
        if min_hz and (values["hz"] < min_hz or values["p95ms"] > 1500 / min_hz or values["skipped"]):
            return 1, "submission cadence below requested target"
        moved |= values["moveMM"] >= 20 or values["turnDeg"] >= 5
        windows.append(values)
    if room:
        return 2, "PICO space confirmation in foreground"
    if not focused:
        return 2, "app not foreground"
    if not rows or len(windows) < 2:
        return 2, "need two complete windows from the instrumented APK"
    if require_motion and not moved:
        return 2, "no observed head movement"
    return 0, f"{len(windows)} panel windows, " + ("motion observed" if moved else "static only")


def visual_tour(adb, shell, focus):
    """Play one isolated Debug fixture. Only the app's per-run status is read, never a mirror image."""
    from pico_replay import FixturePorts, PRIVATE, VISUALS, make_media, replay_media

    preset = "pico-visual-tour"
    run_id = uuid.uuid4().hex
    request = PRIVATE + "/request"
    remote = f"{PRIVATE}/runs/{run_id}"
    base = Path(os.getenv("PICO_ROOT", "H:/pico")) / "work/abplayer/fixtures"
    counts = Counter()

    def private(command):
        return shell(f"run-as {PACKAGE} sh -c " + shlex.quote(command))

    def current_pid():
        return shell(f"pidof {PACKAGE} || true")

    private(f"mkdir -p {PRIVATE} && test ! -e {request}")
    base.mkdir(parents=True, exist_ok=True)
    with ExitStack() as stack:
        media = stack.enter_context(replay_media(base, False, unique=True))
        make_media(media, run_id, "player-contract")
        FixturePorts(adb).start(stack, media, counts, run_id, preset)
        launcher = shell(focus)
        if current_pid() or not (HOME in launcher or "com.picoxr.systemui/.platform.MainActivity" in launcher):
            return 2, "return to the PICO launcher before starting the visual tour"
        pid = None
        try:
            private(f"echo {run_id} {preset} > {request}.{run_id} && "
                    f"mv -n {request}.{run_id} {request} && test ! -e {request}.{run_id}")
            shell("am start -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -n " + ACTIVITY)
            deadline = time.monotonic() + 100
            last = ""
            while time.monotonic() < deadline:
                time.sleep(.6)
                foreground = shell(focus)
                if ROOM in foreground:
                    return 2, "complete PICO space confirmation before the tour"
                current = current_pid()
                if pid and current != pid:
                    return 1, "tour process exited or changed"
                if not current.isdigit():
                    continue
                report = private(f"cd {remote} 2>/dev/null || exit 0; "
                                 "if [ -f result.json ]; then cat result.json; "
                                 "elif [ -f stage ]; then cat stage; fi")
                if not report:
                    continue
                pid = current
                if not report.startswith("{"):
                    if report != last and report in VISUALS:
                        print(report, flush=True)
                    last = report
                    continue
                result = json.loads(report)
                if (result["run"], result["preset"], result["platform"]) != (run_id, preset, "Android"):
                    raise RuntimeError("incorrect tour response")
                steps = [s for s in result["steps"] if s["name"] in VISUALS]
                if not result["passed"] or tuple(s["name"] for s in steps) != VISUALS:
                    return 1, "visual tour failed at " + result["stage"]
                if PACKAGE + "/" not in foreground:
                    return 2, "player left the foreground"
                if counts["wrongProfile"] or not (counts["bili_rcmd"] or counts["bili_popular"]):
                    return 1, "fixture service mismatch"
                for step in steps:
                    d = step["details"]
                    print(step["name"], "mesh" if d["mesh"] else "underlay",
                          "spill" if d["spill"] else "no-spill", flush=True)
                return 0, "8 display states, synthetic room fallback, no screenshots"
            return 2, "visual tour timed out, check the USB connection and --replay Debug APK"
        finally:
            # The random run directory proves that this launch consumed our request.
            # Stop only the same process. Leave pre-existing requests and runs alone.
            try:
                if pid and current_pid() == pid:
                    shell(f"am force-stop {PACKAGE}")
            finally:
                private(f"if [ -f {request} ] && grep -q '^{run_id} ' {request}; then rm -f {request}; fi; "
                        f"rm -f {request}.{run_id}; rm -rf {remote}")


def light_status(shell, focus):
    """Observe the current Debug player without launching, interrupting or reconfiguring it."""
    pid = shell(f"pidof {PACKAGE} || true")
    if not pid.isdigit() or PACKAGE + "/" not in shell(focus):
        return 2, "open the Debug player and play a flat video in passthrough"
    # Filter on the headset. Other Unity messages, video titles and room coordinates stay there.
    line = shell(f"logcat -d -v raw --pid={pid} -s Unity:I | grep -F '[ABPLight]' | tail -1")
    if shell(f"pidof {PACKAGE} || true") != pid or PACKAGE + "/" not in shell(focus):
        return 2, "foreground player changed during sampling"
    match = re.fullmatch(r"\[ABPLight\] meshVideo=(True|False) room=(True|False) spill=(True|False) status=([\w:()]+)", line)
    if not match:
        return 2, "no current lighting sample, check the Debug APK or toggle immersive relight"
    mesh, room, spill, reason = match.groups()
    if room == spill:
        return (1, "overlapping room and screen light") if room == "True" else (2, "immersive light inactive")
    route = "room geometry" if room == "True" else "screen spill"
    return 0, f"{route}, {reason}, {'mesh' if mesh == 'True' else 'underlay'} video (state only)"


def run(args):
    def adb(*opts, timeout=12):
        p = subprocess.run([args.adb, "-s", args.serial, *opts], capture_output=True, timeout=timeout)
        if p.returncode:
            raise RuntimeError(p.stderr.decode(errors="replace").strip() or "adb failed")
        return p.stdout.decode(errors="replace").replace("\r", "").strip()

    def shell(cmd, timeout=12):
        return adb("shell", cmd, timeout=timeout)

    adb("wait-for-device", timeout=12)
    model, device = shell("getprop ro.product.model; getprop ro.product.device").splitlines()
    emulator = (args.serial.startswith("emulator-") and
                (model, device) == ("swan_x86_64", "pico_spaceos_emulator_x86_64"))
    if not emulator and (model, device) != ("B3110", "swan"):
        raise RuntimeError("select exactly one PICO Space Pro or PICO 6.3 emulator")
    focus = "dumpsys activity activities | grep mFocusedApp | head -1"
    if args.light_status:
        return light_status(shell, focus)
    if shell(f"pidof {PACKAGE} || true"):
        raise RuntimeError("ABPlayer already running, refusing to interrupt it")
    before = shell(focus)
    emulator_home = emulator and "com.picoxr.systemui/.platform.MainActivity" in before
    if not (HOME in before or ROOM in before or emulator_home):
        raise RuntimeError("another activity is open, leave the PICO launcher in front")
    power = shell("dumpsys power | grep 'mWakefulness='")
    asleep = "mWakefulness=Asleep" in power
    if not asleep and "mWakefulness=Awake" not in power:
        raise RuntimeError("unknown power state")
    if asleep and not args.stayon:
        return 2, "headset asleep, no power settings changed"
    if args.visual_tour:
        if ROOM in before:
            return 2, "complete PICO space confirmation before the tour"
        return visual_tour(adb, shell, focus)
    if emulator and args.stayon:
        raise RuntimeError("use --stayon only on the physical headset")
    old = shell(f"settings get global {POWER}")
    if not re.fullmatch(r"null|[0-9]+", old):
        raise RuntimeError("unknown keep-awake setting")
    restore = f"settings delete global {POWER}" if old == "null" else f"settings put global {POWER} {old}"
    token = secrets.randbelow(2**30) + 1
    # Restore on the headset itself, including ADB hangup. Repeat on the host if needed.
    # Keep the test lifetime bounded even if the caller disappears.
    script = f"""
restore() {{ {restore if args.stayon else ':'}; }}
trap restore EXIT
trap 'exit 1' INT TERM HUP
{'svc power stayon true || exit 1' if args.stayon else ':'}
{'input keyevent KEYCODE_WAKEUP' if asleep else ':'}
am start -a android.intent.action.MAIN -c android.intent.category.LAUNCHER -n {ACTIVITY} --ei abplayer_xr_check {token} || exit 1
i=0
blocked=0
while [ "$i" -lt {args.seconds} ]; do
    sleep 1
    i=$((i+1))
    p=$(pidof {PACKAGE})
    if [ -n "$p" ]; then echo testpid=$p; fi
    current=$({focus})
    case "$current" in
        *{PACKAGE}/*) echo state=app; blocked=0 ;;
        *{ROOM}*) echo state=room; blocked=$((blocked+1)) ;;
        *) echo state=other; blocked=0 ;;
    esac
    [ "$blocked" -lt 3 ] || break
done
"""
    pid = None
    try:
        since = shell("date +%s.%N")
        if not re.fullmatch(r"\d+\.\d+", since):
            raise RuntimeError("cannot establish a fresh log window")
        report = shell(script, args.seconds + 18)
        ids = set(re.findall(r"^testpid=(\d+)$", report, re.M))
        states = re.findall(r"^state=(\w+)$", report, re.M)
        if not ids:
            events = adb("logcat", "-d", "-T", since, "-s", "VrGuardianService:I", "ActivityManager:I")
            if any("Start proc " in row and ":" + PACKAGE + "/" in row for row in events.splitlines()):
                return 1, "app exited before first sample"
            if states[-1:] == ["room"] or any(PACKAGE in row and "pending" in row for row in events.splitlines()):
                return 2, "launch pending PICO space confirmation"
        if len(ids) != 1:
            return 1, "launcher failed or app restarted"
        pid = ids.pop()
        logs = adb("logcat", "-d", "-T", since, "-v", "brief", "--pid=" + pid, "Unity:I", "AndroidRuntime:E", "libc:F", "*:S")
        if shell(f"pidof {PACKAGE} || true") != pid:
            return 1, "app exited during test"
        return assess(logs, token, states[-2:] == ["app", "app"],
                      states[-1:] == ["room"], args.require_motion, args.min_hz)
    finally:
        # Wait for a transient transport restart. Never replay a launch or power-on.
        adb("wait-for-device", timeout=12)
        if args.stayon:
            if shell(f"settings get global {POWER}") != old:
                shell(restore)
            if shell(f"settings get global {POWER}") != old:
                raise RuntimeError(f"keep-awake restore failed, original={old}")
            print(f"{POWER} restored={old}")
        # Never stop an app the user had open before this run.
        current = shell(f"pidof {PACKAGE} || true")
        if current and (current == pid or (pid is None and current.isdigit() and
                f"[ABPXr] run={token} " in adb("logcat", "-d", "--pid=" + current, "Unity:I", "*:S"))):
            shell(f"am force-stop {PACKAGE}")
        if asleep:
            now = shell(focus)
            if HOME in now or ROOM in now:
                shell("input keyevent KEYCODE_SLEEP; sleep 1")
            print(shell("dumpsys power | grep 'mWakefulness='"))


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    default = Path(os.getenv("PICO_ROOT", "H:/pico")) / "sdk/android/platform-tools/adb.exe"
    parser.add_argument("--adb", default=str(default) if default.is_file() else "adb")
    parser.add_argument("--serial", required=True)
    visuals = parser.add_mutually_exclusive_group()
    visuals.add_argument("--visual-tour", action="store_true",
                         help="run a hands-free display check from the launcher with a --replay Debug APK")
    visuals.add_argument("--light-status", action="store_true",
                         help="read the foreground Debug player's room or screen lighting path without restarting")
    parser.add_argument("--stayon", action="store_true", help="temporarily wake a connected Space Pro")
    parser.add_argument("--require-motion", action="store_true")
    parser.add_argument("--min-hz", type=float, default=0)
    parser.add_argument("--seconds", type=int, default=18)
    args = parser.parse_args()
    if (args.visual_tour or args.light_status) and (args.stayon or args.require_motion or args.min_hz):
        parser.error("run display checks on an awake headset, separate from the motion check")
    if not 10 <= args.seconds <= 35 or not 0 <= args.min_hz <= 240:
        parser.error("expected 10..35 seconds and 0..240 Hz")
    try:
        code, info = run(args)
    except (RuntimeError, ImportError, KeyError, ValueError, subprocess.SubprocessError, OSError) as exc:
        code, info = 1, str(exc)
    print(("PASS", "FAIL", "INCOMPLETE")[code], info)
    return code


if __name__ == "__main__":
    sys.exit(main())
