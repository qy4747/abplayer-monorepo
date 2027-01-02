package com.abplayer.xr;

import android.content.Context;
import android.os.Looper;
import androidx.media3.common.C;
import androidx.media3.common.PlaybackParameters;
import androidx.media3.common.audio.AudioProcessor;
import androidx.media3.common.audio.AudioProcessorChain;
import androidx.media3.common.audio.BaseAudioProcessor;
import androidx.media3.common.audio.SonicAudioProcessor;
import androidx.media3.exoplayer.DefaultRenderersFactory;
import androidx.media3.exoplayer.Renderer;
import androidx.media3.exoplayer.audio.AudioSink;
import androidx.media3.exoplayer.audio.DefaultAudioSink;
import androidx.media3.exoplayer.audio.SilenceSkippingAudioProcessor;
import androidx.media3.exoplayer.text.TextOutput;
import androidx.media3.exoplayer.text.TextRenderer;
import java.nio.ByteBuffer;
import java.nio.FloatBuffer;
import java.nio.ShortBuffer;
import java.util.ArrayList;
import java.util.Arrays;

/** Runs {@link SpatialDsp} on 16/24/32-bit or float mono, stereo, 5.1 (6ch), or 7.1 (8ch) PCM just before it reaches the AudioTrack. */
final class SpatialAudioProcessor extends BaseAudioProcessor {
    private static final float INV_16BIT = 1f / 32768f;
    private static final float INV_24BIT = 1f / 8388608f;
    private static final float INV_32BIT = 1f / 2147483648f;

    static int bytesPerPcmSample(int encoding) {
        switch (encoding) {
            case C.ENCODING_PCM_16BIT: return 2;
            case C.ENCODING_PCM_24BIT: return 3;
            case C.ENCODING_PCM_32BIT: return 4;
            case C.ENCODING_PCM_FLOAT: return 4;
            default: return 0;
        }
    }

    private static float readLittleEndian24AsFloat(ByteBuffer buf, int pos) {
        int v = (buf.get(pos) & 0xFF)
            | ((buf.get(pos + 1) & 0xFF) << 8)
            | (buf.get(pos + 2) << 16);
        return v * INV_24BIT;
    }

    private static float readLittleEndian32AsFloat(ByteBuffer buf, int pos) {
        int v = (buf.get(pos) & 0xFF)
            | ((buf.get(pos + 1) & 0xFF) << 8)
            | ((buf.get(pos + 2) & 0xFF) << 16)
            | (buf.get(pos + 3) << 24);
        return v * INV_32BIT;
    }

    static boolean shouldBypassMediaCodecForMime(String mime, boolean ffmpegAvailable) {
        return ffmpegAvailable && androidx.media3.common.MimeTypes.AUDIO_FLAC.equals(mime);
    }

    private final SpatialDsp.Control control;
    private final boolean logConfig;
    private SpatialDsp dsp;
    private int rate;
    private int lastConfiguredChannels;
    private boolean pendingChannelSwitchBridge;
    private short[] pcm = new short[0];
    private float[] in = new float[0], out = new float[0];
    private long clock;
    private boolean clocked;

    SpatialAudioProcessor(SpatialDsp.Control control) { this(control, false); }
    SpatialAudioProcessor(SpatialDsp.Control control, boolean logConfig) {
        this.control = control;
        this.logConfig = logConfig;
    }

    @Override protected AudioFormat onConfigure(AudioFormat input) {
        // Unsupported channel layouts (e.g. 3ch/4ch/5ch/7ch) or non-linear PCM keep Media3's stock path.
        if (bytesPerPcmSample(input.encoding) == 0 || !SpatialDsp.supportsChannelCount(input.channelCount)) {
            return AudioFormat.NOT_SET;
        }
        if (logConfig) {
            android.util.Log.i("PicoVideo", "spatialAudioConfigured inCh=" + input.channelCount
                + " outCh=2 enc=" + input.encoding + " rate=" + input.sampleRate);
        }
        return new AudioFormat(input.sampleRate, 2, C.ENCODING_PCM_16BIT);
    }

    @Override public void queueInput(ByteBuffer input) {
        // Media3's audio processing pipeline guarantees frame-aligned PCM buffers.
        int encoding = inputAudioFormat.encoding;
        int bps = bytesPerPcmSample(encoding);
        if (bps == 0) return;
        int channels = inputAudioFormat.channelCount;
        int frameBytes = bps * channels;
        int frames = input.remaining() / frameBytes;
        if (frames == 0) return;
        pendingChannelSwitchBridge = false;
        int inSamples = Math.max(2, channels) * frames;
        if (pcm.length < inSamples) pcm = new short[inSamples];
        if (in.length < inSamples) in = new float[inSamples];
        if (out.length < 2 * frames) out = new float[2 * frames];
        int start = input.position();
        int dspChannels;
        if (encoding == C.ENCODING_PCM_16BIT) {
            input.asShortBuffer().get(pcm, 0, frames * channels);
            if (channels == 1) {
                for (int i = 0; i < frames; i++) in[2 * i] = in[2 * i + 1] = pcm[i] * INV_16BIT;
                dspChannels = SpatialDsp.CHANNELS_STEREO;
            } else {
                int total = frames * channels;
                for (int i = 0; i < total; i++) in[i] = pcm[i] * INV_16BIT;
                dspChannels = channels;
            }
        } else if (encoding == C.ENCODING_PCM_FLOAT) {
            if (channels == 1) {
                FloatBuffer fb = input.asFloatBuffer();
                for (int i = 0; i < frames; i++) in[2 * i] = in[2 * i + 1] = fb.get();
                dspChannels = SpatialDsp.CHANNELS_STEREO;
            } else {
                input.asFloatBuffer().get(in, 0, frames * channels);
                dspChannels = channels;
            }
        } else if (encoding == C.ENCODING_PCM_24BIT) {
            int pos = start;
            if (channels == 1) {
                for (int i = 0; i < frames; i++, pos += 3) {
                    float v = readLittleEndian24AsFloat(input, pos);
                    in[2 * i] = in[2 * i + 1] = v;
                }
                dspChannels = SpatialDsp.CHANNELS_STEREO;
            } else {
                int total = frames * channels;
                for (int i = 0; i < total; i++, pos += 3) {
                    in[i] = readLittleEndian24AsFloat(input, pos);
                }
                dspChannels = channels;
            }
        } else {
            int pos = start;
            if (channels == 1) {
                for (int i = 0; i < frames; i++, pos += 4) {
                    float v = readLittleEndian32AsFloat(input, pos);
                    in[2 * i] = in[2 * i + 1] = v;
                }
                dspChannels = SpatialDsp.CHANNELS_STEREO;
            } else {
                int total = frames * channels;
                for (int i = 0; i < total; i++, pos += 4) {
                    in[i] = readLittleEndian32AsFloat(input, pos);
                }
                dspChannels = channels;
            }
        }

        // Media3 hands audio over in bursts. Follow the wall clock loosely so head prediction sees
        // a steady timeline instead of the burst jitter.
        long now = System.nanoTime();
        if (!clocked || Math.abs(now - clock) > 100_000_000L) clock = now;
        else clock += (now - clock) / 8;
        clocked = true;
        boolean altered = dsp.process(in, out, frames, dspChannels, clock);
        clock += frames * 1_000_000_000L / rate;

        ByteBuffer output = replaceOutputBuffer(4 * frames);
        if (!altered && channels == 2 && encoding == C.ENCODING_PCM_16BIT) {
            int limit = input.limit();
            input.limit(start + 4 * frames);
            output.put(input);
            input.limit(limit);
        } else {
            float[] from = altered ? out : in;
            for (int i = 0; i < 2 * frames; i++) {
                int value = Math.round(from[i] * 32768f);
                pcm[i] = (short) Math.max(-32768, Math.min(32767, value));
            }
            output.asShortBuffer().put(pcm, 0, 2 * frames);
            output.position(output.position() + 4 * frames);
        }
        input.position(start + frameBytes * frames);
        output.flip();
    }

    @Override protected void onFlush() {
        clocked = false;
        int nextChannels = inputAudioFormat.channelCount == 1
            ? SpatialDsp.CHANNELS_STEREO : inputAudioFormat.channelCount;
        boolean channelChanged = lastConfiguredChannels != 0 && nextChannels != lastConfiguredChannels;
        if (dsp == null || rate != inputAudioFormat.sampleRate) {
            SpatialDsp previous = dsp;
            rate = inputAudioFormat.sampleRate;
            dsp = new SpatialDsp(rate, control);
            if (previous != null && (channelChanged || pendingChannelSwitchBridge)) {
                dsp.inheritSwitchBridge(previous);
                pendingChannelSwitchBridge = true;
            } else {
                pendingChannelSwitchBridge = false;
            }
        } else if (channelChanged) {
            dsp.flushForChannelSwitch();
            pendingChannelSwitchBridge = true;
        } else if (pendingChannelSwitchBridge) {
            // DefaultAudioSink can flush the pipeline a second time on the first post-switch buffer
            // when frame-size recalculation triggers a discontinuity check before new PCM arrives.
            dsp.flushPreservingChannelSwitchBridge();
        } else {
            dsp.flush();
        }
        lastConfiguredChannels = nextChannels;
    }

    /** Cancels any unconsumed channel-switch bridge on an explicit sink-level seek flush. */
    void cancelPendingChannelSwitchBridge() {
        pendingChannelSwitchBridge = false;
        if (dsp != null) dsp.flush();
    }

    @Override protected void onReset() {
        dsp = null;
        lastConfiguredChannels = 0;
        pendingChannelSwitchBridge = false;
        pcm = new short[0];
        in = out = new float[0];
    }

    /** Delays wall-clock PCM audio (post-Sonic) in lockstep with held video frames before spatial DSP sees head pose. */
    static final class SyncDelayProcessor extends BaseAudioProcessor {
        private final FilmDynamics dynamics;
        private final MusicSpectrumTap spectrum;
        SyncDelayProcessor() { this(null, null); }
        SyncDelayProcessor(FilmDynamics dynamics, MusicSpectrumTap spectrum) {
            this.dynamics = dynamics;
            this.spectrum = spectrum;
        }
        private static final int MAX_RING_MS = 300;
        // Raised-cosine crossfade for mode switches (0 <-> N) and large jumps (>30ms):
        // converges in 20ms with zero clicks/pops and zero silence dropouts.
        private static final int MODE_SWITCH_XFADE_MS = 20;
        private static final int MODE_SWITCH_THRESHOLD_MS = 30;
        // 0.5% fractional delay slew (~8.6 cents) for small steady-state runtime trims (<=30ms).
        private static final double MAX_DELAY_SLEW_PER_FRAME = 0.005;

        private int channels;
        private int rate;
        private int inputEncoding;
        private boolean isFloat;
        private int ringFrames;
        private int xfadeFrames;
        private int modeSwitchThresholdFrames;
        private short[] ring16 = new short[0];
        private float[] ringF = new float[0];
        private int writePos;
        private int filledFrames;
        private double curDelayFrames;
        private double xfadeFromDelay;
        private int xfadeToDelay;
        private int xfadeRem;
        private int xfadeTotal;
        private int coldFadeInRem;
        private int coldFadeInTotal;
        private boolean coldFadeInArmed;
        private boolean counted;

        private void setCounted(boolean active) {
            if (active != counted) {
                counted = active;
                SpatialAudio.adjustSyncProcessorCount(active ? 1 : -1);
            }
        }

        private int targetDelayFrames() {
            if (rate <= 0 || ringFrames <= 3) return 0;
            int maxDelay = ringFrames - 2;
            // Runs after SonicAudioProcessor in wall-clock output time, so syncDelayMs maps directly to output frames.
            int wanted = Math.round(SpatialAudio.syncDelayMs * (rate * 0.001f));
            return Math.max(0, Math.min(maxDelay, wanted));
        }

        private float readRingFloat(double delay, int ch) {
            int d0 = (int) delay;
            float frac = (float) (delay - d0);
            if (frac <= 1e-6f) {
                if (d0 >= filledFrames) return 0f;
                int rIdx = writePos - d0;
                if (rIdx < 0) rIdx += ringFrames;
                return ringF[rIdx * channels + ch];
            }
            int d1 = d0 + 1;
            float s0 = 0f;
            if (d0 < filledFrames) {
                int r0 = writePos - d0;
                if (r0 < 0) r0 += ringFrames;
                s0 = ringF[r0 * channels + ch];
            }
            float s1 = 0f;
            if (d1 < filledFrames) {
                int r1 = writePos - d1;
                if (r1 < 0) r1 += ringFrames;
                s1 = ringF[r1 * channels + ch];
            }
            return s0 * (1f - frac) + s1 * frac;
        }

        private float readRing16(double delay, int ch) {
            int d0 = (int) delay;
            float frac = (float) (delay - d0);
            if (frac <= 1e-6f) {
                if (d0 >= filledFrames) return 0f;
                int rIdx = writePos - d0;
                if (rIdx < 0) rIdx += ringFrames;
                return ring16[rIdx * channels + ch];
            }
            int d1 = d0 + 1;
            float s0 = 0f;
            if (d0 < filledFrames) {
                int r0 = writePos - d0;
                if (r0 < 0) r0 += ringFrames;
                s0 = ring16[r0 * channels + ch];
            }
            float s1 = 0f;
            if (d1 < filledFrames) {
                int r1 = writePos - d1;
                if (r1 < 0) r1 += ringFrames;
                s1 = ring16[r1 * channels + ch];
            }
            return s0 * (1f - frac) + s1 * frac;
        }

        private void maybeStartModeSwitchXfade(int tgt) {
            if (xfadeRem > 0 || tgt == curDelayFrames) return;
            boolean involvesZero = (curDelayFrames == 0.0 && tgt > 0) || (curDelayFrames > 0.0 && tgt == 0);
            boolean largeJump = Math.abs(tgt - curDelayFrames) > modeSwitchThresholdFrames;
            if (!involvesZero && !largeJump) return;
            xfadeFromDelay = curDelayFrames;
            xfadeToDelay = tgt;
            xfadeTotal = xfadeFrames;
            xfadeRem = xfadeTotal;
            // If switching into a delay deeper than the currently warmed ring history (e.g. <122ms after flush),
            // arm a raised-cosine fade-in when valid samples reach xfadeToDelay so exit from silence never clicks.
            coldFadeInArmed = tgt > 0 && filledFrames <= tgt;
            coldFadeInRem = 0;
            coldFadeInTotal = 0;
        }

        private float nextColdFadeGain(int activeDelayInt) {
            if (coldFadeInArmed && activeDelayInt < filledFrames) {
                coldFadeInArmed = false;
                coldFadeInTotal = xfadeFrames;
                coldFadeInRem = coldFadeInTotal;
            }
            if (coldFadeInRem <= 0) return 1f;
            int done = coldFadeInTotal - coldFadeInRem;
            double phase = (done + 1.0) / (coldFadeInTotal + 1.0);
            coldFadeInRem--;
            return (float) (0.5 - 0.5 * Math.cos(Math.PI * phase));
        }

        private void mirrorBypassToRing(ByteBuffer input, int start, int frames) {
            if (isFloat) {
                if (inputEncoding == C.ENCODING_PCM_FLOAT) {
                    FloatBuffer inF = input.asFloatBuffer();
                    inF.position(0);
                    int fLeft = frames;
                    while (fLeft > 0) {
                        int chunk = Math.min(fLeft, ringFrames - writePos);
                        inF.get(ringF, writePos * channels, chunk * channels);
                        writePos += chunk;
                        if (writePos >= ringFrames) writePos = 0;
                        fLeft -= chunk;
                    }
                } else {
                    int pos = start;
                    for (int f = 0; f < frames; f++) {
                        int wBase = writePos * channels;
                        if (inputEncoding == C.ENCODING_PCM_24BIT) {
                            for (int c = 0; c < channels; c++, pos += 3) ringF[wBase + c] = readLittleEndian24AsFloat(input, pos);
                        } else {
                            for (int c = 0; c < channels; c++, pos += 4) ringF[wBase + c] = readLittleEndian32AsFloat(input, pos);
                        }
                        writePos++;
                        if (writePos >= ringFrames) writePos = 0;
                    }
                }
            } else {
                ShortBuffer inS = input.asShortBuffer();
                inS.position(0);
                int fLeft = frames;
                while (fLeft > 0) {
                    int chunk = Math.min(fLeft, ringFrames - writePos);
                    inS.get(ring16, writePos * channels, chunk * channels);
                    writePos += chunk;
                    if (writePos >= ringFrames) writePos = 0;
                    fLeft -= chunk;
                }
            }
            filledFrames = Math.min(ringFrames, filledFrames + frames);
        }

        @Override protected AudioFormat onConfigure(AudioFormat input) {
            if (input.sampleRate <= 0 || input.channelCount <= 0
                    || bytesPerPcmSample(input.encoding) == 0) {
                setCounted(false);
                return AudioFormat.NOT_SET;
            }
            setCounted(true);
            if (input.encoding == C.ENCODING_PCM_24BIT || input.encoding == C.ENCODING_PCM_32BIT) {
                // Promote 24/32-bit Hi-Res PCM to float so ring delay, dynamics, spectrum, and SpatialDsp stay active.
                return new AudioFormat(input.sampleRate, input.channelCount, C.ENCODING_PCM_FLOAT);
            }
            return input;
        }

        @Override public void queueInput(ByteBuffer input) {
            if (channels <= 0 || ringFrames <= 0) return;
            int inBps = bytesPerPcmSample(inputEncoding);
            if (inBps == 0) return;
            int inBytesPerFrame = channels * inBps;
            int outBytesPerSample = isFloat ? 4 : 2;
            int outBytesPerFrame = channels * outBytesPerSample;
            int frames = input.remaining() / inBytesPerFrame;
            if (frames == 0) return;

            int tgt = targetDelayFrames();
            ByteBuffer output = replaceOutputBuffer(frames * outBytesPerFrame);
            int start = input.position();

            if (curDelayFrames == 0.0 && tgt == 0 && xfadeRem == 0 && coldFadeInRem == 0) {
                // Keep the 300ms history ring continuously warm while emitting bit-exact bypass audio,
                // so entering 3D/VFI (0 -> 55/122ms) crossfades cleanly into live history in 20ms.
                mirrorBypassToRing(input, start, frames);
                if (inputEncoding == C.ENCODING_PCM_16BIT || inputEncoding == C.ENCODING_PCM_FLOAT) {
                    int limit = input.limit();
                    input.limit(start + frames * inBytesPerFrame);
                    output.put(input);
                    input.limit(limit);
                } else {
                    FloatBuffer outF = output.asFloatBuffer();
                    int total = frames * channels;
                    int pos = start;
                    if (inputEncoding == C.ENCODING_PCM_24BIT) {
                        for (int i = 0; i < total; i++, pos += 3) outF.put(readLittleEndian24AsFloat(input, pos));
                    } else {
                        for (int i = 0; i < total; i++, pos += 4) outF.put(readLittleEndian32AsFloat(input, pos));
                    }
                    input.position(start + frames * inBytesPerFrame);
                    output.position(output.position() + frames * outBytesPerFrame);
                }
                output.flip();
                if (dynamics != null) dynamics.observe(output, channels, rate, isFloat);
                if (spectrum != null) spectrum.observe(output, channels, rate, isFloat);
                return;
            }

            if (isFloat) {
                FloatBuffer inF = inputEncoding == C.ENCODING_PCM_FLOAT ? input.asFloatBuffer() : null;
                FloatBuffer outF = output.asFloatBuffer();
                int pos = start;
                for (int f = 0; f < frames; f++) {
                    int wBase = writePos * channels;
                    if (inF != null) {
                        for (int c = 0; c < channels; c++) ringF[wBase + c] = inF.get();
                    } else if (inputEncoding == C.ENCODING_PCM_24BIT) {
                        for (int c = 0; c < channels; c++, pos += 3) ringF[wBase + c] = readLittleEndian24AsFloat(input, pos);
                    } else {
                        for (int c = 0; c < channels; c++, pos += 4) ringF[wBase + c] = readLittleEndian32AsFloat(input, pos);
                    }
                    if (filledFrames < ringFrames) filledFrames++;

                    maybeStartModeSwitchXfade(tgt);
                    if (xfadeRem > 0) {
                        int done = xfadeTotal - xfadeRem;
                        double phase = (done + 1.0) / (xfadeTotal + 1.0);
                        float a = (float) (0.5 - 0.5 * Math.cos(Math.PI * phase));
                        float invA = 1f - a;
                        float fadeInGain = nextColdFadeGain(xfadeToDelay);
                        for (int c = 0; c < channels; c++) {
                            float oldS = readRingFloat(xfadeFromDelay, c);
                            float newS = readRingFloat(xfadeToDelay, c) * fadeInGain;
                            outF.put(oldS * invA + newS * a);
                        }
                        xfadeRem--;
                        if (xfadeRem == 0) {
                            curDelayFrames = xfadeToDelay;
                        }
                    } else {
                        double diff = tgt - curDelayFrames;
                        if (diff > MAX_DELAY_SLEW_PER_FRAME) {
                            if (curDelayFrames > 0.0 || filledFrames >= 2) {
                                curDelayFrames += MAX_DELAY_SLEW_PER_FRAME;
                            }
                        } else if (diff < -MAX_DELAY_SLEW_PER_FRAME) {
                            curDelayFrames -= MAX_DELAY_SLEW_PER_FRAME;
                        } else if (diff != 0.0) {
                            if (diff < 0.0 || curDelayFrames > 0.0 || filledFrames >= 2) {
                                curDelayFrames = tgt;
                            }
                        }
                        int d0 = (int) curDelayFrames;
                        float frac = (float) (curDelayFrames - d0);
                        float fadeInGain = nextColdFadeGain(d0);
                        if (frac <= 1e-6f && fadeInGain >= 1f) {
                            if (d0 < filledFrames) {
                                int rIdx = writePos - d0;
                                if (rIdx < 0) rIdx += ringFrames;
                                int rBase = rIdx * channels;
                                for (int c = 0; c < channels; c++) outF.put(ringF[rBase + c]);
                            } else {
                                for (int c = 0; c < channels; c++) outF.put(0f);
                            }
                        } else {
                            for (int c = 0; c < channels; c++) {
                                outF.put(readRingFloat(curDelayFrames, c) * fadeInGain);
                            }
                        }
                    }
                    writePos++;
                    if (writePos >= ringFrames) writePos = 0;
                }
            } else {
                ShortBuffer inS = input.asShortBuffer();
                ShortBuffer outS = output.asShortBuffer();
                for (int f = 0; f < frames; f++) {
                    int wBase = writePos * channels;
                    for (int c = 0; c < channels; c++) {
                        ring16[wBase + c] = inS.get();
                    }
                    if (filledFrames < ringFrames) filledFrames++;

                    maybeStartModeSwitchXfade(tgt);
                    if (xfadeRem > 0) {
                        int done = xfadeTotal - xfadeRem;
                        double phase = (done + 1.0) / (xfadeTotal + 1.0);
                        float a = (float) (0.5 - 0.5 * Math.cos(Math.PI * phase));
                        float invA = 1f - a;
                        float fadeInGain = nextColdFadeGain(xfadeToDelay);
                        for (int c = 0; c < channels; c++) {
                            float oldS = readRing16(xfadeFromDelay, c);
                            float newS = readRing16(xfadeToDelay, c) * fadeInGain;
                            int q = Math.round(oldS * invA + newS * a);
                            outS.put((short) Math.max(-32768, Math.min(32767, q)));
                        }
                        xfadeRem--;
                        if (xfadeRem == 0) {
                            curDelayFrames = xfadeToDelay;
                        }
                    } else {
                        double diff = tgt - curDelayFrames;
                        if (diff > MAX_DELAY_SLEW_PER_FRAME) {
                            if (curDelayFrames > 0.0 || filledFrames >= 2) {
                                curDelayFrames += MAX_DELAY_SLEW_PER_FRAME;
                            }
                        } else if (diff < -MAX_DELAY_SLEW_PER_FRAME) {
                            curDelayFrames -= MAX_DELAY_SLEW_PER_FRAME;
                        } else if (diff != 0.0) {
                            if (diff < 0.0 || curDelayFrames > 0.0 || filledFrames >= 2) {
                                curDelayFrames = tgt;
                            }
                        }
                        int d0 = (int) curDelayFrames;
                        float frac = (float) (curDelayFrames - d0);
                        float fadeInGain = nextColdFadeGain(d0);
                        if (frac <= 1e-6f && fadeInGain >= 1f) {
                            if (d0 < filledFrames) {
                                int rIdx = writePos - d0;
                                if (rIdx < 0) rIdx += ringFrames;
                                int rBase = rIdx * channels;
                                for (int c = 0; c < channels; c++) outS.put(ring16[rBase + c]);
                            } else {
                                for (int c = 0; c < channels; c++) outS.put((short) 0);
                            }
                        } else {
                            for (int c = 0; c < channels; c++) {
                                int q = Math.round(readRing16(curDelayFrames, c) * fadeInGain);
                                outS.put((short) Math.max(-32768, Math.min(32767, q)));
                            }
                        }
                    }
                    writePos++;
                    if (writePos >= ringFrames) writePos = 0;
                }
            }
            input.position(start + frames * inBytesPerFrame);
            output.position(output.position() + frames * outBytesPerFrame);
            output.flip();
            if (dynamics != null) dynamics.observe(output, channels, rate, isFloat);
            if (spectrum != null) spectrum.observe(output, channels, rate, isFloat);
        }

        @Override protected void onFlush() {
            if (dynamics != null) dynamics.flush();
            if (spectrum != null) spectrum.flush();
            rate = inputAudioFormat.sampleRate;
            channels = inputAudioFormat.channelCount;
            inputEncoding = inputAudioFormat.encoding;
            isFloat = outputAudioFormat.encoding == C.ENCODING_PCM_FLOAT;
            if (rate <= 0 || channels <= 0) {
                ringFrames = 0;
                xfadeFrames = 0;
                modeSwitchThresholdFrames = 0;
                writePos = 0;
                filledFrames = 0;
                curDelayFrames = 0.0;
                xfadeRem = 0;
                xfadeTotal = 0;
                coldFadeInRem = 0;
                coldFadeInTotal = 0;
                coldFadeInArmed = false;
                return;
            }
            xfadeFrames = Math.max(1, rate * MODE_SWITCH_XFADE_MS / 1000);
            modeSwitchThresholdFrames = Math.max(1, rate * MODE_SWITCH_THRESHOLD_MS / 1000);
            ringFrames = Math.max(xfadeFrames + 8, (int) ((long) rate * MAX_RING_MS / 1000L) + 2);
            int totalSamples = ringFrames * channels;
            if (isFloat) {
                if (ringF.length != totalSamples) ringF = new float[totalSamples];
                else Arrays.fill(ringF, 0f);
            } else {
                if (ring16.length != totalSamples) ring16 = new short[totalSamples];
                else Arrays.fill(ring16, (short) 0);
            }
            writePos = 0;
            filledFrames = 0;
            curDelayFrames = targetDelayFrames();
            xfadeRem = 0;
            xfadeTotal = 0;
            coldFadeInRem = 0;
            coldFadeInTotal = 0;
            coldFadeInArmed = false;
        }

        @Override protected void onReset() {
            if (dynamics != null) dynamics.flush();
            if (spectrum != null) spectrum.flush();
            setCounted(false);
            ring16 = new short[0];
            ringF = new float[0];
            ringFrames = 0;
            xfadeFrames = 0;
            modeSwitchThresholdFrames = 0;
            writePos = 0;
            filledFrames = 0;
            curDelayFrames = 0.0;
            xfadeRem = 0;
            xfadeTotal = 0;
            coldFadeInRem = 0;
            coldFadeInTotal = 0;
            coldFadeInArmed = false;
        }
    }

    // Swan may supply a stale timestamp while a new PCM track starts or
    // resumes. Media3 counts a backwards step as a whole 32-bit wrap, which
    // poisons every subsequent timestamp for the lifetime of that track.
    static boolean usableTimestamp(long previous, long frames, long initialHead, int rate) {
        if (frames < 0 || frames > 0xffff_ffffL) return false;
        if (previous < 0) return Math.abs(frames - initialHead) <= rate;
        // Unsigned distance allows a real wrap, but rejects a short regression
        // and the opposite jump from a fresh track to a stale high counter.
        return ((frames - previous) & 0xffff_ffffL) < 0x8000_0000L;
    }

    private static final class SwanPcmTrack extends android.media.AudioTrack {
        private long previous = -1;
        private int skipped;

        SwanPcmTrack(AudioSink.AudioTrackConfig config, android.media.AudioAttributes attributes, int session) {
            super(attributes, new android.media.AudioFormat.Builder()
                .setEncoding(config.encoding).setChannelMask(config.channelConfig)
                .setSampleRate(config.sampleRate).build(), config.bufferSize, MODE_STREAM, session);
        }

        @Override public boolean getTimestamp(android.media.AudioTimestamp timestamp) {
            if (!super.getTimestamp(timestamp)) return false;
            long frames = timestamp.framePosition;
            long head = previous < 0 ? Integer.toUnsignedLong(getPlaybackHeadPosition()) : 0;
            if (!usableTimestamp(previous, frames, head, getSampleRate())) {
                if (++skipped == 1 || (skipped & (skipped - 1)) == 0)
                    android.util.Log.i("PicoVideo", "audioTimestampSkipped=" + skipped +
                        " previous=" + previous + " frames=" + frames);
                return false; // Use the playback head until a valid sample arrives.
            }
            previous = frames;
            return true;
        }

        @Override public void flush() { super.flush(); previous = -1; }
        @Override public void stop() { super.stop(); previous = -1; }
    }

    /**
     * Runs Media3's silence-skipping and Sonic time-stretching on clean dry PCM BEFORE
     * SyncDelayProcessor and SpatialAudioProcessor. Media3's DefaultAudioProcessorChain
     * appends Sonic AFTER custom processors, which causes WSOLA to chop and smear binaural
     * HRTF phase and room reverb tails whenever playback speed != 1.0x.
     */
    static final class ProcessorChain implements AudioProcessorChain {
        private final SilenceSkippingAudioProcessor silenceSkipping = new SilenceSkippingAudioProcessor();
        private final SonicAudioProcessor sonic = new SonicAudioProcessor();
        private final AudioProcessor[] processors;

        ProcessorChain(AudioProcessor... postTimeStretch) {
            processors = new AudioProcessor[2 + postTimeStretch.length];
            processors[0] = silenceSkipping;
            processors[1] = sonic;
            System.arraycopy(postTimeStretch, 0, processors, 2, postTimeStretch.length);
        }

        @Override public AudioProcessor[] getAudioProcessors() { return processors; }

        @Override public PlaybackParameters applyPlaybackParameters(PlaybackParameters playbackParameters) {
            sonic.setSpeed(playbackParameters.speed);
            sonic.setPitch(playbackParameters.pitch);
            return playbackParameters;
        }

        @Override public boolean applySkipSilenceEnabled(boolean skipSilenceEnabled) {
            silenceSkipping.setEnabled(skipSilenceEnabled);
            return skipSilenceEnabled;
        }

        @Override public long getMediaDuration(long playoutDuration) {
            return sonic.isActive() ? sonic.getMediaDuration(playoutDuration) : playoutDuration;
        }

        @Override public long getSkippedOutputFrameCount() {
            return silenceSkipping.getSkippedFrames();
        }
    }

    /** Media3's default renderers with this processor and a shorter AudioTrack buffer on the audio sink. */
    static final class Renderers extends DefaultRenderersFactory {
        private final boolean pico;
        private final boolean swanPcm;
        private final FilmDynamics dynamics;
        private final MusicSpectrumTap spectrum;
        private final boolean picoSpacePro;
        static volatile boolean picoPreferNativeHdr;
        static volatile boolean picoDv5StaticRestoreAllowed;
        Renderers(Context context) { this(context, false, false, null, null); }
        Renderers(Context context, FilmDynamics dynamics) { this(context, false, false, dynamics, null); }
        Renderers(Context context, FilmDynamics dynamics, MusicSpectrumTap spectrum) { this(context, false, false, dynamics, spectrum); }
        Renderers(Context context, boolean pico, boolean emulator) { this(context, pico, emulator, null, null); }
        Renderers(Context context, boolean pico, boolean emulator, FilmDynamics dynamics) { this(context, pico, emulator, dynamics, null); }
        Renderers(Context context, boolean pico, boolean emulator, FilmDynamics dynamics, MusicSpectrumTap spectrum) {
            super(context);
            this.pico = pico;
            this.dynamics = dynamics;
            this.spectrum = spectrum;
            swanPcm = pico && !emulator && "B3110".equals(android.os.Build.MODEL);
            picoSpacePro = pico && !emulator && DecodeCapabilities.isB3110Device();
            if (!pico) return;
            // Hardware/platform MediaCodec audio decoders stay first; Media3 FFmpeg audio extension
            // (DTS / AC3 / EAC3 / TrueHD / FLAC / ALAC) handles formats unsupported by MediaCodec.
            DecodeCapabilities.setFfmpegAudioEnabled(true);
            setExtensionRendererMode(EXTENSION_RENDERER_MODE_ON);
            setEnableDecoderFallback(true);
            if (emulator) {
                // On the translated swan image the second goldfish AVC codec can
                // abort in CCodecBufferChannel while a standby frame is released.
                forceDisableMediaCodecAsynchronousQueueing();
                android.util.Log.i("PicoVideo", "emulator queue=sync AVC=software-first");
            }
            setMediaCodecSelector((mime, secure, tunneled) -> {
                if (shouldBypassMediaCodecForMime(mime, DecodeCapabilities.isFfmpegAudioAvailable())) {
                    // Android's C2SoftFlacDec truncates 8ch 4608-sample FLAC frames at 64 KiB (dropping 512 samples/frame).
                    // Route FLAC to bundled FfmpegAudioRenderer whenever FFmpeg audio is available.
                    return java.util.Collections.emptyList();
                }
                var available = androidx.media3.exoplayer.mediacodec.MediaCodecSelector.DEFAULT
                        .getDecoderInfos(mime, secure, tunneled);
                if (!mime.startsWith("video/")) return available;
                // Keep Media3's secure/tunneling filters and ordering inside each group.
                var preferred = new ArrayList<>(available);
                if (emulator && "video/avc".equals(mime))
                    preferred.sort((a, b) -> Boolean.compare(b.softwareOnly, a.softwareOnly));
                else
                    preferred.sort((a, b) -> Boolean.compare(b.hardwareAccelerated, a.hardwareAccelerated));
                return preferred;
            });
        }

        @Override protected androidx.media3.exoplayer.mediacodec.MediaCodecAdapter.Factory getCodecAdapterFactory() {
            var factory = super.getCodecAdapterFactory();
            if (!pico) return factory;
            return config -> {
                if (!config.codecInfo.mimeType.startsWith("video/")) return factory.createAdapter(config);
                var fmt = config.format;
                int transfer = fmt.colorInfo == null ? -1 : fmt.colorInfo.colorTransfer;
                boolean hdr = transfer == android.media.MediaFormat.COLOR_TRANSFER_ST2084 ||
                        transfer == android.media.MediaFormat.COLOR_TRANSFER_HLG;
                boolean isDv5 = DecodeCapabilities.isDolbyVisionProfile5Codec(fmt.codecs);
                boolean bypassSdrRequest = picoSpacePro && (picoPreferNativeHdr || (picoDv5StaticRestoreAllowed && isDv5));
                android.util.Log.i("PicoVideo", "decoder=" + config.codecInfo.name +
                        " hardware=" + config.codecInfo.hardwareAccelerated + " mime=" + fmt.sampleMimeType +
                        " size=" + fmt.width + "x" + fmt.height + " fps=" + fmt.frameRate +
                        " transfer=" + transfer + " nativeHdr=" + (picoSpacePro && picoPreferNativeHdr) + " dv5=" + isDv5);
                if (hdr && !bypassSdrRequest && android.os.Build.VERSION.SDK_INT >= 31) {
                    var mediaFormat = new android.media.MediaFormat(config.mediaFormat);
                    mediaFormat.setInteger(android.media.MediaFormat.KEY_COLOR_TRANSFER_REQUEST,
                            android.media.MediaFormat.COLOR_TRANSFER_SDR_VIDEO);
                    var sdr = androidx.media3.exoplayer.mediacodec.MediaCodecAdapter.Configuration
                            .createForVideoDecoding(config.codecInfo, mediaFormat, fmt, config.surface, config.crypto);
                    try { return factory.createAdapter(sdr); }
                    catch (IllegalArgumentException | IllegalStateException | java.io.IOException failure) {
                        android.util.Log.w("PicoVideo", "Codec refused SDR request, retrying source transfer", failure);
                    }
                }
                return factory.createAdapter(config);
            };
        }

        /**
         * Media3 1.8.1's MediaCodecUtil.getAlternativeCodecMimeType() explicitly excludes
         * Dolby Vision Profile 5 (DolbyVisionProfileDvheStn = 32) from HEVC fallback.
         * Subclassing MediaCodecVideoRenderer preserves native DV decoders when present,
         * appends HEVC decoders as fallback for single-layer DV5 streams so FlatVideo.frag
         * (ABPLAYER_ENABLE_DV5) can restore ICtCp -> SDR/HDR, and strips the incompatible DV
         * KEY_PROFILE when configuring an HEVC decoder while preserving DV5 inputFormat metadata.
         */
        static final class Dv5AwareVideoRenderer extends androidx.media3.exoplayer.video.MediaCodecVideoRenderer {
            private final boolean pico;

            Dv5AwareVideoRenderer(androidx.media3.exoplayer.video.MediaCodecVideoRenderer.Builder builder, boolean pico) {
                super(builder);
                this.pico = pico;
            }

            static boolean isDv5HevcFallbackAllowed(boolean picoMode) {
                return !picoMode || picoDv5StaticRestoreAllowed;
            }

            static boolean isDv5Format(androidx.media3.common.Format format) {
                return format != null
                    && androidx.media3.common.MimeTypes.VIDEO_DOLBY_VISION.equals(format.sampleMimeType)
                    && DecodeCapabilities.isDolbyVisionProfile5Codec(format.codecs);
            }

            static androidx.media3.common.Format toHevcProbeFormat(androidx.media3.common.Format format) {
                return format.buildUpon()
                    .setSampleMimeType(androidx.media3.common.MimeTypes.VIDEO_H265)
                    .setCodecs(null)
                    .build();
            }

            static boolean shouldRetrySupportWithHevc(
                    int baseCapabilities, androidx.media3.common.Format format, boolean allowHevcFallback) {
                return allowHevcFallback
                    && isDv5Format(format)
                    && androidx.media3.exoplayer.RendererCapabilities.getFormatSupport(baseCapabilities) < C.FORMAT_HANDLED;
            }

            static java.util.List<androidx.media3.exoplayer.mediacodec.MediaCodecInfo> resolveDv5DecoderInfos(
                    androidx.media3.exoplayer.mediacodec.MediaCodecSelector mediaCodecSelector,
                    androidx.media3.common.Format format,
                    boolean requiresSecureDecoder,
                    java.util.List<androidx.media3.exoplayer.mediacodec.MediaCodecInfo> base,
                    boolean allowHevcFallback)
                    throws androidx.media3.exoplayer.mediacodec.MediaCodecUtil.DecoderQueryException {
                if (!allowHevcFallback || !isDv5Format(format)) return base;
                androidx.media3.common.Format hevcProbe = toHevcProbeFormat(format);
                java.util.List<androidx.media3.exoplayer.mediacodec.MediaCodecInfo> hevc =
                        androidx.media3.exoplayer.mediacodec.MediaCodecUtil.getDecoderInfosSortedByFormatSupport(
                                mediaCodecSelector.getDecoderInfos(
                                        androidx.media3.common.MimeTypes.VIDEO_H265, requiresSecureDecoder, false),
                                hevcProbe);
                if (hevc.isEmpty()) return base;
                java.util.ArrayList<androidx.media3.exoplayer.mediacodec.MediaCodecInfo> merged =
                        new java.util.ArrayList<>(base.size() + hevc.size());
                java.util.HashSet<String> seen = new java.util.HashSet<>();
                for (androidx.media3.exoplayer.mediacodec.MediaCodecInfo info : base) {
                    if (info != null && seen.add(info.name)) merged.add(info);
                }
                for (androidx.media3.exoplayer.mediacodec.MediaCodecInfo info : hevc) {
                    if (info != null && seen.add(info.name)) merged.add(info);
                }
                return merged;
            }

            static androidx.media3.common.Format effectiveMediaFormatInput(
                    androidx.media3.common.Format format, String codecMimeType) {
                return (androidx.media3.common.MimeTypes.VIDEO_H265.equals(codecMimeType) && isDv5Format(format))
                        ? toHevcProbeFormat(format)
                        : format;
            }

            @Override
            protected int supportsFormat(
                    androidx.media3.exoplayer.mediacodec.MediaCodecSelector mediaCodecSelector,
                    androidx.media3.common.Format format)
                    throws androidx.media3.exoplayer.mediacodec.MediaCodecUtil.DecoderQueryException {
                int base = super.supportsFormat(mediaCodecSelector, format);
                if (shouldRetrySupportWithHevc(base, format, isDv5HevcFallbackAllowed(pico))) {
                    int hevcSupport = super.supportsFormat(mediaCodecSelector, toHevcProbeFormat(format));
                    if (androidx.media3.exoplayer.RendererCapabilities.getFormatSupport(hevcSupport)
                            > androidx.media3.exoplayer.RendererCapabilities.getFormatSupport(base)) {
                        return hevcSupport;
                    }
                }
                return base;
            }

            @Override
            protected java.util.List<androidx.media3.exoplayer.mediacodec.MediaCodecInfo> getDecoderInfos(
                    androidx.media3.exoplayer.mediacodec.MediaCodecSelector mediaCodecSelector,
                    androidx.media3.common.Format format,
                    boolean requiresSecureDecoder)
                    throws androidx.media3.exoplayer.mediacodec.MediaCodecUtil.DecoderQueryException {
                java.util.List<androidx.media3.exoplayer.mediacodec.MediaCodecInfo> base =
                        super.getDecoderInfos(mediaCodecSelector, format, requiresSecureDecoder);
                return resolveDv5DecoderInfos(
                        mediaCodecSelector, format, requiresSecureDecoder, base, isDv5HevcFallbackAllowed(pico));
            }

            @Override
            protected android.media.MediaFormat getMediaFormat(
                    androidx.media3.common.Format format,
                    String codecMimeType,
                    CodecMaxValues codecMaxValues,
                    float codecOperatingRate,
                    boolean deviceNeedsNoPostProcessWorkaround,
                    int tunnelingAudioSessionId) {
                return super.getMediaFormat(
                        effectiveMediaFormatInput(format, codecMimeType), codecMimeType, codecMaxValues,
                        codecOperatingRate, deviceNeedsNoPostProcessWorkaround, tunnelingAudioSessionId);
            }
        }

        @Override protected void buildVideoRenderers(
                Context context,
                int extensionRendererMode,
                androidx.media3.exoplayer.mediacodec.MediaCodecSelector mediaCodecSelector,
                boolean enableDecoderFallback,
                android.os.Handler eventHandler,
                androidx.media3.exoplayer.video.VideoRendererEventListener eventListener,
                long allowedVideoJoiningTimeMs,
                ArrayList<Renderer> out) {
            // Keep video decoding strictly on MediaCodec (with DV5 -> HEVC fallback gated by PICO static restore);
            // never reflect ExperimentalFfmpegVideoRenderer from the FFmpeg audio extension AAR.
            out.add(new Dv5AwareVideoRenderer(
                    new androidx.media3.exoplayer.video.MediaCodecVideoRenderer.Builder(context)
                            .setCodecAdapterFactory(getCodecAdapterFactory())
                            .setMediaCodecSelector(mediaCodecSelector)
                            .setAllowedJoiningTimeMs(allowedVideoJoiningTimeMs)
                            .setEnableDecoderFallback(enableDecoderFallback)
                            .setEventHandler(eventHandler)
                            .setEventListener(eventListener)
                            .setMaxDroppedFramesToNotify(MAX_DROPPED_VIDEO_FRAME_COUNT_TO_NOTIFY),
                    pico));
        }

        @Override protected AudioSink buildAudioSink(Context context, boolean enableFloatOutput, boolean enableAudioTrackPlaybackParams) {
            var spatial = new SpatialAudioProcessor(SpatialAudio.CONTROL, pico);
            var builder = new DefaultAudioSink.Builder(context)
                .setEnableFloatOutput(enableFloatOutput)
                .setEnableAudioTrackPlaybackParams(enableAudioTrackPlaybackParams)
                .setAudioProcessorChain(new ProcessorChain(
                    new SyncDelayProcessor(dynamics, spectrum),
                    spatial
                ))
                .setAudioTrackBufferSizeProvider(new Buffers());
            if (swanPcm) builder.setAudioTrackProvider((config, attrs, id, ctx) -> {
                if (!config.offload && !config.tunneling && config.encoding == C.ENCODING_PCM_16BIT) {
                    try {
                        var track = new SwanPcmTrack(config, attrs.getAudioAttributesV21().audioAttributes, id);
                        if (track.getState() == android.media.AudioTrack.STATE_INITIALIZED) return track;
                        track.release();
                    } catch (IllegalArgumentException | IllegalStateException | UnsupportedOperationException ignored) {
                        // Retry with the normal device builder and its context.
                    }
                    android.util.Log.w("PicoVideo", "audioTimestampGuard=stockFallback");
                }
                return DefaultAudioSink.AudioTrackProvider.DEFAULT.getAudioTrack(config, attrs, id, ctx);
            });
            AudioSink sink = builder.build();
            return pico ? new PcmOnlyAudioSink(sink, spatial) : sink;
        }

        @Override @SuppressWarnings("deprecation")
        protected void buildTextRenderers(Context context, TextOutput output, Looper outputLooper,
                int extensionRendererMode, ArrayList<Renderer> out) {
            // Required in Media3 1.4+ so SingleSampleMediaSource sidecar SRT/VTT/ASS tracks decode instead of throwing IllegalStateException.
            TextRenderer textRenderer = new TextRenderer(output, outputLooper);
            textRenderer.experimentalSetLegacyDecodingEnabled(true);
            out.add(textRenderer);
        }
    }

    /**
     * Rejects compressed audio passthrough and offload on PICO so AC3/EAC3/DTS/TrueHD tracks
     * always decode to linear PCM and traverse SyncDelayProcessor + SpatialAudioProcessor.
     */
    static final class PcmOnlyAudioSink extends androidx.media3.exoplayer.audio.ForwardingAudioSink {
        private final SpatialAudioProcessor spatial;
        PcmOnlyAudioSink(AudioSink delegate) { this(delegate, null); }
        PcmOnlyAudioSink(AudioSink delegate, SpatialAudioProcessor spatial) {
            super(delegate);
            this.spatial = spatial;
        }

        @Override public void flush() {
            if (spatial != null) spatial.cancelPendingChannelSwitchBridge();
            super.flush();
        }

        @Override public boolean supportsFormat(androidx.media3.common.Format format) {
            return format != null && androidx.media3.common.MimeTypes.AUDIO_RAW.equals(format.sampleMimeType)
                && super.supportsFormat(format);
        }

        @Override public int getFormatSupport(androidx.media3.common.Format format) {
            return format != null && androidx.media3.common.MimeTypes.AUDIO_RAW.equals(format.sampleMimeType)
                ? super.getFormatSupport(format) : SINK_FORMAT_UNSUPPORTED;
        }

        @Override public androidx.media3.exoplayer.audio.AudioOffloadSupport getFormatOffloadSupport(
                androidx.media3.common.Format format) {
            return androidx.media3.exoplayer.audio.AudioOffloadSupport.DEFAULT_UNSUPPORTED;
        }
    }

    /**
     * Head rotation reaches the ear only after the audio already queued in the AudioTrack has played,
     * so PCM tracks get a buffer near the requested length instead of Media3's 250 ms minimum.
     */
    static final class Buffers implements DefaultAudioSink.AudioTrackBufferSizeProvider {
        @Override public int getBufferSizeInBytes(int minBufferSizeInBytes, int encoding, int outputMode, int pcmFrameSize,
                int sampleRate, int bitrate, double maxAudioTrackPlaybackSpeed) {
            int stock = DEFAULT.getBufferSizeInBytes(minBufferSizeInBytes, encoding, outputMode, pcmFrameSize, sampleRate, bitrate,
                maxAudioTrackPlaybackSpeed);
            if (outputMode != DefaultAudioSink.OUTPUT_MODE_PCM || pcmFrameSize <= 0 || sampleRate <= 0) return stock;
            long size = stock;
            int target = SpatialAudio.targetBufferMs();
            if (target > 0) {
                long wanted = Math.max((long) sampleRate * target / 1000 * pcmFrameSize, 2L * minBufferSizeInBytes);
                size = Math.min(stock, (long) (wanted * maxAudioTrackPlaybackSpeed));
                size -= size % pcmFrameSize;
            }
            SpatialAudio.bufferChosen((int) (size / pcmFrameSize * 1000 / sampleRate));
            return (int) size;
        }
    }
}
