package com.abplayer.xr;

import java.nio.ByteBuffer;
import java.nio.ByteOrder;

final class MusicSpectrumTapTest {
    private static long now = 1_000_000_000L;
    private static final int RATE = 48000;

    private static float[] feedTone(MusicSpectrumTap tap, double hz, double gain, int blocks, boolean floats) {
        ByteBuffer b = ByteBuffer.allocateDirect(16 + 512 * (floats ? 8 : 4)).order(ByteOrder.nativeOrder());
        float[] latest = new float[MusicSpectrumTap.OUTPUT_LEN];
        for (int n = 0; n < blocks; n++) {
            b.clear().position(16);
            for (int i = 0; i < 512; i++) {
                double t = (i + n * 512) / (double) RATE;
                double x = Math.max(-1.0, Math.min(1.0, Math.sin(2.0 * Math.PI * hz * t) * gain));
                if (floats) b.putFloat((float) x).putFloat((float) x);
                else b.putShort((short) (x * 32767.0)).putShort((short) (x * 32767.0));
            }
            b.flip().position(16);
            now += 10_666_667L;
            tap.poll(now);
            tap.observe(b.asReadOnlyBuffer().order(b.order()), 2, RATE, floats, now);
            if (b.position() != 16) throw new AssertionError("PCM buffer position mutated");
            latest = tap.poll(now);
        }
        return latest;
    }

    public static void main(String[] args) {
        for (boolean floats : new boolean[] { false, true }) {
            MusicSpectrumTap tap = new MusicSpectrumTap();

            // Demand-gated: initial poll before subscription returns zeros.
            float[] cold = tap.poll(now);
            if (cold.length != MusicSpectrumTap.OUTPUT_LEN || cold[32] != 0f || cold[35] != 0f)
                throw new AssertionError("expected zero spectrum before demand window");

            // Quiet warmup, then sudden 90 Hz bass kick should raise bass >> high and fire beat pulse.
            feedTone(tap, 440.0, 0.01, 12, floats);
            float[] bassOnset = feedTone(tap, 90.0, 0.85, 2, floats);
            if (bassOnset[35] < 0.65f)
                throw new AssertionError("expected strong beat onset peak, got " + bassOnset[35]);
            float[] bassKick = feedTone(tap, 90.0, 0.85, 4, floats);
            if (!(bassKick[32] > 0.35f && bassKick[32] > bassKick[34] * 2.5f))
                throw new AssertionError("bass band mismatch: bass=" + bassKick[32] + " high=" + bassKick[34]);
            if (bassKick[35] <= 0.35f)
                throw new AssertionError("expected sustained beat tail after onset, got " + bassKick[35]);

            // Flush clears output cleanly.
            tap.flush();
            float[] cleared = tap.poll(now);
            for (int i = 0; i < cleared.length; i++) {
                if (cleared[i] != 0f) throw new AssertionError("flush did not zero index " + i);
            }

            // 6 kHz high-frequency tone should light upper bands strongly above bass.
            float[] treble = feedTone(tap, 6000.0, 0.75, 8, floats);
            if (!(treble[34] > 0.35f && treble[34] > treble[32] * 2.5f))
                throw new AssertionError("high band mismatch: bass=" + treble[32] + " high=" + treble[34]);

            // All outputs stay finite and clamped within [0, 1].
            for (int i = 0; i < treble.length; i++) {
                if (!Float.isFinite(treble[i]) || treble[i] < 0f || treble[i] > 1f)
                    throw new AssertionError("out of range at " + i + ": " + treble[i]);
            }
        }
        System.out.println("MusicSpectrumTapTest passed (PCM16 + PCMFloat)");
    }
}
