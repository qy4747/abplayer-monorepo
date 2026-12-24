package com.abplayer.xr;

import java.nio.ByteBuffer;
import java.nio.ByteOrder;

final class MusicScoreAnalyzerTest {
    private static final int RATE = 48000;

    private static byte[] analyzeSyntheticSong(boolean floats, long primingPtsUs) {
        MusicScoreAnalyzer analyzer = new MusicScoreAnalyzer();
        int totalSec = 28;
        int totalSamples = totalSec * RATE;
        int blockFrames = 1024;
        ByteBuffer buf = ByteBuffer.allocateDirect(16 + blockFrames * 2 * (floats ? 4 : 2))
            .order(ByteOrder.LITTLE_ENDIAN);

        for (int start = 0; start < totalSamples; start += blockFrames) {
            int n = Math.min(blockFrames, totalSamples - start);
            buf.clear().position(16);
            for (int i = 0; i < n; i++) {
                double t = (start + i) / (double) RATE;
                double s;
                if (t < 8.0) {
                    // Quiet verse/intro pad (soft 330 Hz)
                    s = 0.08 * Math.sin(2.0 * Math.PI * 330.0 * t);
                } else if (t < 19.0) {
                    // 120 BPM chorus (kick every 0.500 s + strong vocal/melody + offbeat hat)
                    double beatPos = (t - 8.0) % 0.5;
                    double kickEnv = Math.exp(-beatPos * 26.0);
                    double kickFreq = 58.0 + 75.0 * Math.exp(-beatPos * 40.0);
                    double kick = 0.62 * kickEnv * Math.sin(2.0 * Math.PI * kickFreq * beatPos);
                    double melody = 0.24 * Math.sin(2.0 * Math.PI * 660.0 * t);
                    double hatPos = (t - 8.0 + 0.25) % 0.5;
                    double hat = 0.14 * Math.exp(-hatPos * 55.0) * Math.sin(2.0 * Math.PI * 5200.0 * t);
                    s = kick + melody + hat;
                } else {
                    // Quiet outro pad
                    s = 0.07 * Math.sin(2.0 * Math.PI * 262.0 * t);
                }
                s = Math.max(-0.98, Math.min(0.98, s));
                if (floats) {
                    buf.putFloat((float) s).putFloat((float) s);
                } else {
                    short v = (short) Math.round(s * 32767.0);
                    buf.putShort(v).putShort(v);
                }
            }
            buf.flip().position(16);
            long ptsUs = primingPtsUs + (start * 1_000_000L) / RATE;
            analyzer.observePcm(buf, 2, RATE, floats, ptsUs);
            if (buf.position() != 16) {
                throw new AssertionError("observePcm mutated ByteBuffer position");
            }
        }
        return analyzer.finish();
    }

    private static void verifySongScore(byte[] raw, long primingOffsetMs) {
        if (raw == null || raw.length < MusicScoreAnalyzer.HEADER_BYTES) {
            throw new AssertionError("score payload too short");
        }
        ByteBuffer bb = ByteBuffer.wrap(raw).order(ByteOrder.LITTLE_ENDIAN);
        int magic = bb.getInt();
        int version = bb.getShort() & 0xFFFF;
        int stride = bb.getShort() & 0xFFFF;
        int durationMs = bb.getInt();
        int hopMs = bb.getInt();
        int frameCount = bb.getInt();
        float bpm = bb.getFloat();
        float phaseMs = bb.getFloat();
        float conf = bb.getFloat();
        int beatCount = bb.getShort() & 0xFFFF;
        int sectionCount = bb.getShort() & 0xFFFF;
        int cueCount = bb.getShort() & 0xFFFF;
        bb.getShort(); // reserved

        if (magic != MusicScoreAnalyzer.MAGIC) throw new AssertionError("bad magic: " + magic);
        if (version != MusicScoreAnalyzer.VERSION) throw new AssertionError("bad version: " + version);
        if (stride != MusicScoreAnalyzer.FRAME_STRIDE) throw new AssertionError("bad stride: " + stride);
        if (hopMs != MusicScoreAnalyzer.HOP_MS) throw new AssertionError("bad hopMs: " + hopMs);

        int expectedLen = MusicScoreAnalyzer.HEADER_BYTES
            + frameCount * stride + beatCount * 8 + sectionCount * 16 + cueCount * 8;
        if (raw.length != expectedLen) {
            throw new AssertionError("length mismatch: actual=" + raw.length + " expected=" + expectedLen);
        }
        if (durationMs < 27_500 + primingOffsetMs) {
            throw new AssertionError("unexpected durationMs: " + durationMs);
        }
        if (!(bpm >= 115f && bpm <= 125f)) {
            throw new AssertionError("expected ~120 BPM, got " + bpm + " (conf=" + conf + ")");
        }
        if (!(conf >= 0.35f && conf <= 1.0f)) {
            throw new AssertionError("expected strong beat confidence, got " + conf);
        }
        if (beatCount < 14) {
            throw new AssertionError("expected >= 14 tracked beats in chorus, got " + beatCount);
        }
        if (sectionCount < 2) {
            throw new AssertionError("expected >= 2 macro sections, got " + sectionCount);
        }

        // Compare mean frame energy in quiet intro (2..6s) vs chorus (10..17s).
        int introStart = (int) ((2000 + primingOffsetMs) / hopMs);
        int introEnd = (int) ((6000 + primingOffsetMs) / hopMs);
        int chorusStart = (int) ((10000 + primingOffsetMs) / hopMs);
        int chorusEnd = (int) ((17000 + primingOffsetMs) / hopMs);
        double introE = 0.0, chorusE = 0.0;
        for (int i = introStart; i < introEnd; i++) {
            introE += (raw[MusicScoreAnalyzer.HEADER_BYTES + i * stride + 4] & 0xFF) / 255.0;
        }
        for (int i = chorusStart; i < chorusEnd; i++) {
            chorusE += (raw[MusicScoreAnalyzer.HEADER_BYTES + i * stride + 4] & 0xFF) / 255.0;
        }
        introE /= (introEnd - introStart);
        chorusE /= (chorusEnd - chorusStart);
        if (!(chorusE > 0.55 && introE < chorusE - 0.35)) {
            throw new AssertionError("expected clear chorus/intro contrast: intro=" + introE + " chorus=" + chorusE);
        }

        // Skip frames + beats, inspect sections for a Chorus overlapping 10..17s.
        bb.position(MusicScoreAnalyzer.HEADER_BYTES + frameCount * stride + beatCount * 8);
        boolean foundChorus = false;
        for (int s = 0; s < sectionCount; s++) {
            int s0 = bb.getInt();
            int s1 = bb.getInt();
            int kind = bb.get() & 0xFF;
            bb.get(); bb.get(); bb.get(); bb.getFloat();
            if (kind == MusicScoreAnalyzer.SECTION_CHORUS
                    && s0 <= (11_500 + primingOffsetMs) && s1 >= (16_000 + primingOffsetMs)) {
                foundChorus = true;
            }
        }
        if (!foundChorus) {
            throw new AssertionError("expected a Chorus section covering the high-energy 10..17s region");
        }

        // Check that at least one Drop cue lands near 8s + primingOffsetMs.
        boolean foundDrop = false;
        for (int c = 0; c < cueCount; c++) {
            int tMs = bb.getInt();
            bb.get(); bb.get();
            int kind = bb.get() & 0xFF;
            bb.get();
            if (kind == MusicScoreAnalyzer.CUE_DROP
                    && Math.abs(tMs - (8000 + primingOffsetMs)) <= 2500) {
                foundDrop = true;
            }
        }
        if (!foundDrop) {
            throw new AssertionError("expected a Drop cue near " + (8000 + primingOffsetMs) + " ms (phase=" + phaseMs + ")");
        }
    }

    private static void verifySilenceAndDrone() {
        // Pure silence should serialize cleanly without throwing.
        MusicScoreAnalyzer silent = new MusicScoreAnalyzer();
        float[] zeros = new float[RATE * 4];
        silent.observeMono(zeros, 0, zeros.length, RATE, 0L);
        byte[] sBytes = silent.finish();
        ByteBuffer sb = ByteBuffer.wrap(sBytes).order(ByteOrder.LITTLE_ENDIAN);
        if (sb.getInt() != MusicScoreAnalyzer.MAGIC) throw new AssertionError("silent bad magic");

        // Unpulsed constant sine drone should have low beat confidence.
        MusicScoreAnalyzer drone = new MusicScoreAnalyzer();
        float[] sine = new float[RATE * 10];
        for (int i = 0; i < sine.length; i++) {
            sine[i] = (float) (0.3 * Math.sin(2.0 * Math.PI * 220.0 * i / RATE));
        }
        drone.observeMono(sine, 0, sine.length, RATE, 0L);
        byte[] dBytes = drone.finish();
        ByteBuffer db = ByteBuffer.wrap(dBytes).order(ByteOrder.LITTLE_ENDIAN);
        db.position(28);
        float droneConf = db.getFloat();
        if (droneConf > 0.35f) {
            throw new AssertionError("expected low beat confidence on steady drone, got " + droneConf);
        }
    }

    private static void verifySlowBurnBallad72Bpm() {
        // 14s quiet drumless acoustic/vocal pad followed by 16s of 72 BPM chorus (beat every 833.3 ms).
        MusicScoreAnalyzer analyzer = new MusicScoreAnalyzer();
        int totalSec = 30;
        int totalSamples = totalSec * RATE;
        float[] mono = new float[totalSamples];
        double beatSec = 60.0 / 72.0;
        for (int i = 0; i < totalSamples; i++) {
            double t = i / (double) RATE;
            if (t < 14.0) {
                mono[i] = (float) (0.09 * Math.sin(2.0 * Math.PI * 293.66 * t)
                    + 0.04 * Math.sin(2.0 * Math.PI * 440.0 * t));
            } else {
                double beatPos = (t - 14.0) % beatSec;
                double kick = 0.65 * Math.exp(-beatPos * 22.0) * Math.sin(2.0 * Math.PI * (56.0 + 70.0 * Math.exp(-beatPos * 35.0)) * beatPos);
                double pad = 0.24 * Math.sin(2.0 * Math.PI * 587.33 * t);
                mono[i] = (float) Math.max(-0.98, Math.min(0.98, kick + pad));
            }
        }
        for (int s = 0; s < totalSamples; s += 1024) {
            int n = Math.min(1024, totalSamples - s);
            analyzer.observeMono(mono, s, n, RATE, (s * 1_000_000L) / RATE);
        }
        byte[] raw = analyzer.finish();
        ByteBuffer bb = ByteBuffer.wrap(raw).order(ByteOrder.LITTLE_ENDIAN);
        bb.position(16);
        int frameCount = bb.getInt();
        float bpm = bb.getFloat();
        bb.getFloat(); // phase
        float conf = bb.getFloat();
        int beatCount = bb.getShort() & 0xFFFF;
        if (!(bpm >= 68f && bpm <= 76f)) {
            throw new AssertionError("expected slow-burn ~72 BPM (not doubled), got " + bpm + " (conf=" + conf + ")");
        }
        bb.position(MusicScoreAnalyzer.HEADER_BYTES + frameCount * MusicScoreAnalyzer.FRAME_STRIDE);
        int ghostIntroBeats = 0;
        int strongChorusBeats = 0;
        for (int b = 0; b < beatCount; b++) {
            int tMs = bb.getInt();
            int str = bb.get() & 0xFF;
            bb.get(); bb.get(); bb.get();
            if (tMs >= 2000 && tMs <= 12500 && str > 0) ghostIntroBeats++;
            if (tMs >= 14500 && tMs <= 28500 && str >= 90) strongChorusBeats++;
        }
        if (ghostIntroBeats > 0) {
            throw new AssertionError("expected 0 ghost beats in drumless intro, got " + ghostIntroBeats);
        }
        if (strongChorusBeats < 12) {
            throw new AssertionError("expected >= 12 strong chorus beats at 72 BPM, got " + strongChorusBeats);
        }
    }

    private static void verifyDrumsAndChordShifts() {
        // 12s test:
        //   0..4s: C major triad (261.63, 329.63, 392.00 Hz), no drums
        //   4..8s: F# major triad (369.99, 466.16, 554.37 Hz) -> big chord shift at 4.0s!
        //   8..12s: Kick at 8.5s / 9.5s / 10.5s, Snare noise burst at 9.0s / 10.0s / 11.0s, Hi-hat at 8.25s / 8.75s...
        MusicScoreAnalyzer analyzer = new MusicScoreAnalyzer();
        int totalSec = 12;
        int totalSamples = totalSec * RATE;
        float[] mono = new float[totalSamples];
        long rng = 0x123456789ABCDEFL;
        for (int i = 0; i < totalSamples; i++) {
            double t = i / (double) RATE;
            double s = 0.0;
            if (t < 4.0) {
                s = 0.16 * (Math.sin(2.0 * Math.PI * 261.63 * t)
                    + Math.sin(2.0 * Math.PI * 329.63 * t)
                    + Math.sin(2.0 * Math.PI * 392.00 * t));
            } else if (t < 8.0) {
                s = 0.16 * (Math.sin(2.0 * Math.PI * 369.99 * t)
                    + Math.sin(2.0 * Math.PI * 466.16 * t)
                    + Math.sin(2.0 * Math.PI * 554.37 * t));
            } else {
                // Soft chord base + distinct Kick (x.5s), Snare (x.0s), HiHat (every 0.25s)
                s = 0.08 * Math.sin(2.0 * Math.PI * 261.63 * t);
                double kPos = (t - 8.5) % 1.0;
                if (t >= 8.5 && kPos >= 0.0 && kPos < 0.18) {
                    s += 0.65 * Math.exp(-kPos * 25.0) * Math.sin(2.0 * Math.PI * (55.0 + 60.0 * Math.exp(-kPos * 35.0)) * kPos);
                }
                double sPos = (t - 9.0) % 1.0;
                if (t >= 9.0 && sPos >= 0.0 && sPos < 0.12) {
                    rng = rng * 6364136223846793005L + 1442695040888963407L;
                    double white = ((rng >>> 33) / (double) Integer.MAX_VALUE) - 1.0;
                    s += 0.48 * Math.exp(-sPos * 32.0) * white;
                }
                double hPos = (t - 8.25) % 0.5;
                if (t >= 8.25 && hPos >= 0.0 && hPos < 0.05) {
                    s += 0.24 * Math.exp(-hPos * 60.0) * Math.sin(2.0 * Math.PI * 8200.0 * t);
                }
            }
            mono[i] = (float) Math.max(-0.98, Math.min(0.98, s));
        }
        for (int s = 0; s < totalSamples; s += 1024) {
            int n = Math.min(1024, totalSamples - s);
            analyzer.observeMono(mono, s, n, RATE, (s * 1_000_000L) / RATE);
        }
        byte[] raw = analyzer.finish();
        int stride = MusicScoreAnalyzer.FRAME_STRIDE;
        int base = MusicScoreAnalyzer.HEADER_BYTES;

        // Verify drumless chord change spike around 4000ms (frames 185..215) vs steady C chord (frames 60..140).
        int chordPeak = 0;
        for (int f = 185; f <= 215; f++) {
            int v = raw[base + f * stride + 14] & 0xFF;
            if (v > chordPeak) chordPeak = v;
        }
        int steadyPeak = 0;
        for (int f = 60; f <= 140; f++) {
            int v = raw[base + f * stride + 14] & 0xFF;
            if (v > steadyPeak) steadyPeak = v;
        }
        if (chordPeak < 120 || chordPeak <= steadyPeak + 60) {
            throw new AssertionError("expected clear chord-change peak at 4.0s: chordPeak=" + chordPeak + " steadyPeak=" + steadyPeak);
        }

        // Verify distinct Kick at 9500ms, Snare at 10000ms, HiHat at 8750ms.
        int kickPeak = 0, snarePeak = 0, hatPeak = 0;
        for (int f = 470; f <= 482; f++) kickPeak = Math.max(kickPeak, raw[base + f * stride + 6] & 0xFF);
        for (int f = 496; f <= 508; f++) snarePeak = Math.max(snarePeak, raw[base + f * stride + 12] & 0xFF);
        for (int f = 434; f <= 444; f++) hatPeak = Math.max(hatPeak, raw[base + f * stride + 13] & 0xFF);
        if (kickPeak < 100 || snarePeak < 100 || hatPeak < 80) {
            throw new AssertionError("expected 3-track drum separation: kick=" + kickPeak + " snare=" + snarePeak + " hat=" + hatPeak);
        }
    }

    public static void main(String[] args) {
        verifySongScore(analyzeSyntheticSong(false, 0L), 0L);
        verifySongScore(analyzeSyntheticSong(true, 0L), 0L);
        verifySongScore(analyzeSyntheticSong(false, 40_000L), 40L); // 40ms codec priming offset
        verifySlowBurnBallad72Bpm();
        verifyDrumsAndChordShifts();
        verifySilenceAndDrone();
        System.out.println("MusicScoreAnalyzerTest passed (ABMS v2: PCM16 + PCMFloat + PTS + 72 BPM slow-burn + drums/chords + drone)");
    }
}
