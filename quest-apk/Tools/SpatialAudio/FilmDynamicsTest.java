package com.abplayer.xr;

import java.nio.ByteBuffer;
import java.nio.ByteOrder;

final class FilmDynamicsTest {
    static long now;
    static final int rate = 48000;
    static int toneMix(FilmDynamics meter, int hz1, double gain1, int hz2, double gain2, int blocks, boolean floats) {
        int latest = 0;
        int flags = 0;
        int maxImp = 0, maxTen = 0, maxBuild = 0;
        ByteBuffer b = ByteBuffer.allocateDirect(16 + 480 * (floats ? 8 : 4)).order(ByteOrder.nativeOrder());
        for (int n = 0; n < blocks; ++n) {
            b.clear().position(16);
            for (int i = 0; i < 480; ++i) {
                double t = (i + n * 480) / (double)rate;
                double x = Math.sin(2 * Math.PI * hz1 * t) * gain1
                    + (gain2 != 0 ? Math.sin(2 * Math.PI * hz2 * t) * gain2 : 0);
                x = Math.max(-1.0, Math.min(1.0, x));
                if (floats) b.putFloat((float)x).putFloat((float)-x);
                else b.putShort((short)(x * 32767)).putShort((short)(-x * 32767));
            }
            b.flip().position(16);
            now += 10_000_000L;
            meter.poll(now);
            meter.observe(b.asReadOnlyBuffer().order(b.order()), 2, rate, floats, now);
            if (b.position() != 16) throw new AssertionError("PCM consumed");
            latest = meter.poll(now);
            flags |= (latest & FilmDynamics.FLAGS_MASK);
            maxImp = Math.max(maxImp, (latest >> FilmDynamics.IMPACT_SHIFT) & 0xFF);
            maxTen = Math.max(maxTen, (latest >> FilmDynamics.TENSION_SHIFT) & 0xFF);
            maxBuild = Math.max(maxBuild, (latest >> FilmDynamics.BASS_BUILDUP_SHIFT) & 0x7F);
        }
        return flags | (maxImp << FilmDynamics.IMPACT_SHIFT) | (maxTen << FilmDynamics.TENSION_SHIFT) | (maxBuild << FilmDynamics.BASS_BUILDUP_SHIFT);
    }

    static int tone(FilmDynamics meter, int hz, double gain, int blocks, boolean floats) {
        return toneMix(meter, hz, gain, 0, 0, blocks, floats);
    }

    public static void main(String[] args) {
        for (boolean floats : new boolean[] {false,true}) {
            FilmDynamics meter = new FilmDynamics();
            FilmDynamics spare = new FilmDynamics();
            FilmDynamics level = new FilmDynamics();
            tone(level, 900, .04, 45, floats);
            long quiet = level.pollScene(now);
            tone(level, 900, .2, 45, floats);
            long loud = level.pollScene(now);
            if ((quiet >>> 32) == 0 || loud >>> 32 <= quiet >>> 32 || (int)loud != level.poll(now))
                throw new AssertionError("scene level or event packing");
            if (level.pollScene(now + 400_000_000L) != 0) throw new AssertionError("stale scene level");
            level.flush();
            if (level.pollScene(now + 410_000_000L) != 0) throw new AssertionError("level after flush");
            int hit = tone(meter, 800, .68, 4, floats);
            if ((tone(meter, 900, .02, 65, floats) & FilmDynamics.FLAGS_MASK) != 0)
                throw new AssertionError("quiet false trigger");
            meter.flush();
            if ((tone(meter, 900, .02, 65, floats) & FilmDynamics.FLAGS_MASK) != 0)
                throw new AssertionError("quiet warmup");
            hit = tone(meter, 800, .68, 4, floats);
            int hitAmp = (hit >> FilmDynamics.IMPACT_SHIFT) & 0xFF;
            if ((hit & FilmDynamics.FLAGS_MASK) != FilmDynamics.IMPACT || hitAmp < 180 ||
                spare.poll(now) != 0) throw new AssertionError("transient, strength or slot isolation");
            tone(meter, 500, 0, 20, floats);
            if ((tone(meter, 900, .7, 300, floats) & FilmDynamics.FLAGS_MASK) != 0)
                throw new AssertionError("treble or cooldown");

            // Sub-150Hz bass punch riding on loud anime BGM (where full-band ratio is < 2x).
            meter.flush();
            if ((toneMix(meter, 1200, .28, 90, .08, 70, floats) & FilmDynamics.FLAGS_MASK) != 0)
                throw new AssertionError("steady loud BGM");
            int bassHit = toneMix(meter, 1200, .28, 75, .28, 4, floats);
            int bassAmp = (bassHit >> FilmDynamics.IMPACT_SHIFT) & 0xFF;
            if ((bassHit & FilmDynamics.IMPACT) == 0 || bassAmp < 110 || bassAmp >= hitAmp)
                throw new AssertionError("loud BGM bass punch or relative intensity: " + bassAmp + " vs " + hitAmp);

            // Sustained bass builds up, tolerates brief spoken treble blip, and fires TENSION at ~2s.
            meter.flush();
            int preTen = tone(meter, 80, .26, 175, floats);
            int preBuild = (preTen >> FilmDynamics.BASS_BUILDUP_SHIFT) & 0x7F;
            if ((preTen & FilmDynamics.FLAGS_MASK) != 0 || preBuild < 50)
                throw new AssertionError("bass buildup mismatch");
            // 60ms of dialogue over bass should not wipe out the accumulated tension.
            toneMix(meter, 80, .20, 1200, .45, 6, floats);
            int ten = tone(meter, 80, .26, 40, floats);
            int tenAmp = (ten >> FilmDynamics.TENSION_SHIFT) & 0xFF;
            if ((ten & FilmDynamics.FLAGS_MASK) != FilmDynamics.TENSION || tenAmp < 120)
                throw new AssertionError("sustained bass with dialogue tolerance");

            now += 600_000_000L;
            if ((tone(meter, 80, .75, 10, floats) & FilmDynamics.FLAGS_MASK) != 0)
                throw new AssertionError("stale peak");
            meter.flush();
            if (meter.poll(now) != 0) throw new AssertionError("seek");
            tone(meter, 950, .08, 65, floats);
            for (int i=0; i<6; i++) {
                tone(meter, 80, .27, 6, floats);
                if (((meter.poll(now) >> FilmDynamics.KICK_SHIFT) & 63) < 30)
                    throw new AssertionError("kick lost on beat " + i);
                tone(meter, 950, .08, 34, floats);
                if (((meter.poll(now) >> FilmDynamics.KICK_SHIFT) & 63) != 0)
                    throw new AssertionError("sustained or treble kick");
            }
            tone(meter, 80, .3, 4, floats);
            meter.flush();
            if (meter.poll(now) != 0) throw new AssertionError("kick survived seek");
        }
        System.out.println("Film dynamics: PCM16 and float (dual-band + intensity + buildup) passed");
    }
}
