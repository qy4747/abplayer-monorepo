"""Rebuild the four original loops with Python, numpy, scipy and FFmpeg (libvorbis).

Run offline from any directory. No field recordings or downloaded samples.
The masters are -22 LUFS. EnvironmentAmbience applies the listening gain.
"""
from pathlib import Path
import re
import subprocess

import numpy as np
from scipy import signal
from scipy.interpolate import PchipInterpolator


OUT = Path(__file__).resolve().parents[2] / "Assets/Environments/Ambience"
RATE, LENGTH, OVERLAP = 32_000, 40, 4
SECONDS = LENGTH + OVERLAP
N = SECONDS * RATE
TAU = 2 * np.pi


def band(noise, lo, hi):
    sos = signal.butter(2, [lo, hi], fs=RATE, btype="bandpass", output="sos")
    return signal.sosfilt(sos, noise, axis=0)


def field(rng, lo, hi, width=.65):
    # Shared centre at low frequencies, more independent detail at the sides.
    mid, side = band(rng.standard_normal((N, 2)), lo, hi).T
    stereo = np.column_stack((mid + width * side, mid - width * side))
    return stereo / stereo.std()


def drift(rng, interval):
    knots = np.arange(0, SECONDS + interval, interval)
    return PchipInterpolator(knots, rng.uniform(0, 1, len(knots)))(np.arange(N) / RATE)[:, None]


def place(dst, start, pan, mono):
    i = round(start * RATE)
    count = min(len(mono), N - i)
    if count > 0:
        dst[i:i+count] += mono[:count, None] * np.sqrt([1 - pan, 1 + pan])


def drizzle(rng):
    street = field(rng, 125, 470, .38) * (.26 + .19 * drift(rng, 2.7))
    rain = field(rng, 650, 3800) * (.33 + .16 * drift(rng, 1.8))
    rain += .12 * field(rng, 3900, 8000, .9)
    # A fine patter against glass and a few larger drops on the sill.
    drops = np.zeros_like(rain)
    t = np.arange(round(.055 * RATE)) / RATE
    for start in rng.uniform(0, SECONDS, 68 * SECONDS):
        size = rng.random() ** 3
        hz = rng.uniform(1350, 4800) / (1 + 1.8 * size)
        hit = rng.standard_normal(len(t)) + .6 * np.sin(TAU * hz * t * (1 + 2 * t))
        hit *= (1 - np.exp(-t * 4500)) * np.exp(-t / (.002 + .005 * size))
        place(drops, start, rng.uniform(-.9, .9), (.43 + .94 * size) * hit)
    return street + rain + band(drops, 480, 5650)


def hearth(rng):
    flicker = .4 + .6 * drift(rng, .21)
    fire = .42 * field(rng, 86, 340, .36) * flicker
    fire += .16 * field(rng, 420, 1850) * (.4 + drift(rng, .085))
    fire += .12 * field(rng, 2200, 4900, .72) * flicker
    embers = np.zeros_like(fire)
    t = np.arange(round(.008 * RATE)) / RATE
    for start in rng.uniform(0, SECONDS, 85 * SECONDS):
        grain = rng.standard_normal(len(t)) * np.exp(-t / rng.uniform(.0004, .002))
        place(embers, start, rng.uniform(-.6, .3), rng.uniform(.14, .65) * grain)
    fire += band(embers, 1300, 8100) * flicker
    # Splinters crack in short, irregular families, just left of the screen.
    sparks = np.zeros_like(fire)
    t = np.arange(round(.065 * RATE)) / RATE
    for start in rng.uniform(0, SECONDS, 5 * SECONDS):
        pan, level = rng.uniform(-.55, .22), rng.uniform(.28, 1.25)
        for _ in range(rng.integers(1, 5)):
            tau = rng.uniform(.001, .004)
            pop = rng.standard_normal(len(t)) + .4 * np.sin(TAU * rng.uniform(360, 1450) * t)
            pop *= np.exp(-t / tau)
            place(sparks, start, pan, level * pop)
            start += rng.exponential(.025)
            level *= .78
    return fire + 1.4 * np.tanh(band(sparks, 450, 8600) * 1.05)


def deep(rng):
    sea = field(rng, 68, 214, .28) * (.45 + .25 * drift(rng, 3.6))
    sea += field(rng, 240, 740) * (.16 + .15 * drift(rng, 2.3))
    sea += .055 * field(rng, 900, 2250, .88)
    # Distant, slowly bending calls behind the current. Smear the harmonics
    # with a diffuse tail so there is no foreground melody or sharp onset.
    calls = np.zeros_like(sea)
    for start, duration, pan, notes in [(8, 6, -.4, [144, 182, 176, 115]),
                                        (28, 8, .32, [127, 104, 125, 139])]:
        t = np.arange(duration * RATE) / RATE
        hz = PchipInterpolator(np.linspace(0, duration, 4), notes)(t)
        phase = TAU * np.cumsum(hz + .9 * np.sin(7 * t)) / RATE
        tone = np.sin(phase) + .54 * np.sin(2 * phase) + .28 * np.sin(3 * phase)
        place(calls, start, pan, tone * np.sin(np.pi * t / duration) ** 2)
    tail = field(rng, 160, 1050, .9)[:3*RATE] * np.exp(-np.arange(3*RATE)[:, None] / RATE * 2.2)
    echo = signal.fftconvolve(calls, tail, axes=0)[:N]
    sea += .40 * calls + .075 * echo / echo.std()
    t = np.arange(round(.1 * RATE)) / RATE
    for start in rng.uniform(0, SECONDS, 15):
        pan = rng.uniform(-.7, .7)
        for _ in range(rng.integers(2, 6)):
            bubble = np.sin(TAU * rng.uniform(660, 1860) * t * (1 + 1.9 * t))
            bubble += .45 * rng.standard_normal(len(t))
            place(sea, start, pan, .16 * bubble * np.exp(-t * 106) * (1 - np.exp(-t * 800)))
            start += rng.exponential(.075)
    return sea


def breeze(rng):
    swell = drift(rng, 3.5)
    wind = field(rng, 105, 315, .42) * (.28 + .22 * swell)
    wind += field(rng, 325, 940) * (.17 + .26 * drift(rng, 1.45))
    # The gust crosses the grass before the finer, fluttering blades settle.
    brush = np.column_stack((swell, np.roll(swell, round(.38 * RATE), axis=0)))
    rustle = field(rng, 1250, 4100, .85) * (.10 + .24 * brush)
    rustle *= .65 + .38 * drift(rng, .35)
    return wind + rustle + .052 * field(rng, 4700, 7800, .88) * drift(rng, .14)


def render(name, mix):
    # Equal-power overlap, then place the file seam in an untouched section.
    k = OVERLAP * RATE
    angle = np.linspace(0, np.pi / 2, k)[:, None]
    mix[:k] = mix[-k:] * np.cos(angle) + mix[:k] * np.sin(angle)
    loop = np.roll(mix[:-k], -N // 2, axis=0)
    loop = np.tanh(loop / (3.4 * loop.std()))
    pcm = loop.astype("<f4").tobytes()
    ff = ["ffmpeg", "-hide_banner", "-nostats", "-f", "f32le", "-ar", str(RATE), "-ac", "2", "-i", "-"]
    report = subprocess.run(ff + ["-af", "ebur128", "-f", "null", "-"],
                            input=pcm, stderr=subprocess.PIPE, check=True)
    lufs = float(re.findall(rb"I:\s*(-?[\d.]+) LUFS", report.stderr)[-1])
    target = OUT / (name + ".ogg")
    subprocess.run(ff + ["-loglevel", "error", "-af", f"volume={-22 - lufs:.2f}dB", "-c:a", "libvorbis",
                         "-q:a", "5", "-fflags", "+bitexact", "-y", str(target)], input=pcm, check=True)
    print(name, target.stat().st_size, "bytes", flush=True)


if __name__ == "__main__":
    OUT.mkdir(parents=True, exist_ok=True)
    for seed, sound in enumerate((drizzle, hearth, deep, breeze), 2410):
        render(sound.__name__.capitalize(), sound(np.random.default_rng(seed)))
