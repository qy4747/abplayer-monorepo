package com.abplayer.xr;

import android.content.Context;
import android.os.Looper;
import androidx.media3.common.C;
import androidx.media3.common.audio.AudioProcessor;
import androidx.media3.common.audio.BaseAudioProcessor;
import androidx.media3.exoplayer.DefaultRenderersFactory;
import androidx.media3.exoplayer.Renderer;
import androidx.media3.exoplayer.audio.AudioSink;
import androidx.media3.exoplayer.audio.DefaultAudioSink;
import androidx.media3.exoplayer.text.TextOutput;
import androidx.media3.exoplayer.text.TextRenderer;
import java.nio.ByteBuffer;
import java.nio.FloatBuffer;
import java.nio.ShortBuffer;
import java.util.ArrayList;
import java.util.Arrays;

/** Runs {@link SpatialDsp} on 16-bit mono or stereo PCM just before it reaches the AudioTrack. */
final class SpatialAudioProcessor extends BaseAudioProcessor {
    private final SpatialDsp.Control control;
    private SpatialDsp dsp;
    private int rate;
    private short[] pcm = new short[0];
    private float[] in = new float[0], out = new float[0];
    private long clock;
    private boolean clocked;

    SpatialAudioProcessor(SpatialDsp.Control control) { this.control = control; }

    @Override protected AudioFormat onConfigure(AudioFormat input) {
        // Anything else (surround, float output) keeps Media3's stock path.
        if (input.encoding != C.ENCODING_PCM_16BIT || input.channelCount < 1 || input.channelCount > 2) return AudioFormat.NOT_SET;
        return new AudioFormat(input.sampleRate, 2, C.ENCODING_PCM_16BIT);
    }

    @Override public void queueInput(ByteBuffer input) {
        int channels = inputAudioFormat.channelCount, frames = input.remaining() / (2 * channels);
        if (frames == 0) return;
        if (in.length < 2 * frames) {
            pcm = new short[2 * frames];
            in = new float[2 * frames];
            out = new float[2 * frames];
        }
        int start = input.position();
        input.asShortBuffer().get(pcm, 0, frames * channels);
        if (channels == 2) {
            for (int i = 0; i < 2 * frames; i++) in[i] = pcm[i] * (1f / 32768f);
        } else {
            for (int i = 0; i < frames; i++) in[2 * i] = in[2 * i + 1] = pcm[i] * (1f / 32768f);
        }

        // Media3 hands audio over in bursts. Follow the wall clock loosely so head prediction sees
        // a steady timeline instead of the burst jitter.
        long now = System.nanoTime();
        if (!clocked || Math.abs(now - clock) > 100_000_000L) clock = now;
        else clock += (now - clock) / 8;
        clocked = true;
        boolean altered = dsp.process(in, out, frames, clock);
        clock += frames * 1_000_000_000L / rate;

        ByteBuffer output = replaceOutputBuffer(4 * frames);
        if (!altered && channels == 2) {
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
        input.position(start + 2 * channels * frames);
        output.flip();
    }

    @Override protected void onFlush() {
        clocked = false;
        if (dsp == null || rate != inputAudioFormat.sampleRate) {
            rate = inputAudioFormat.sampleRate;
            dsp = new SpatialDsp(rate, control);
        } else {
            dsp.flush();
        }
    }

    @Override protected void onReset() {
        dsp = null;
        pcm = new short[0];
        in = out = new float[0];
    }

    /** Delays PCM audio in lockstep with held video frames before spatial DSP sees head pose. */
    static final class SyncDelayProcessor extends BaseAudioProcessor {
        private final FilmDynamics dynamics;
        private final MusicSpectrumTap spectrum;
        SyncDelayProcessor(FilmDynamics dynamics, MusicSpectrumTap spectrum) {
            this.dynamics = dynamics;
            this.spectrum = spectrum;
        }
        private static final int MAX_RING_MS = 300;
        private static final int XFADE_MS = 4;

        private int channels;
        private int rate;
        private boolean isFloat;
        private int ringFrames;
        private int xfadeFrames;
        private short[] ring16 = new short[0];
        private float[] ringF = new float[0];
        private int writePos;
        private int delayFrames;
        private int oldDelayFrames;
        private int newDelayFrames;
        private int xfadeRem;
        private int xfadeTotal;
        private boolean counted;

        private void setCounted(boolean active) {
            if (active != counted) {
                counted = active;
                SpatialAudio.adjustSyncProcessorCount(active ? 1 : -1);
            }
        }

        private int targetDelayFrames() {
            if (rate <= 0 || ringFrames <= xfadeFrames + 2) return 0;
            int maxDelay = ringFrames - xfadeFrames - 2;
            int wanted = Math.round(SpatialAudio.syncDelayMs * (rate * 0.001f) * SpatialAudio.syncSpeed);
            return Math.max(0, Math.min(maxDelay, wanted));
        }

        private void zeroInterval(int startAgo, int endAgo) {
            for (int ago = startAgo; ago > endAgo; ago--) {
                int idx = writePos - ago;
                if (idx < 0) idx += ringFrames;
                int base = idx * channels;
                if (isFloat) {
                    for (int c = 0; c < channels; c++) ringF[base + c] = 0f;
                } else {
                    for (int c = 0; c < channels; c++) ring16[base + c] = 0;
                }
            }
        }

        @Override protected AudioFormat onConfigure(AudioFormat input) {
            if (input.sampleRate <= 0 || input.channelCount <= 0
                    || (input.encoding != C.ENCODING_PCM_16BIT && input.encoding != C.ENCODING_PCM_FLOAT)) {
                setCounted(false);
                return AudioFormat.NOT_SET;
            }
            setCounted(true);
            return input;
        }

        @Override public void queueInput(ByteBuffer input) {
            if (channels <= 0 || ringFrames <= 0) return;
            int bytesPerSample = isFloat ? 4 : 2;
            int bytesPerFrame = channels * bytesPerSample;
            int frames = input.remaining() / bytesPerFrame;
            if (frames == 0) return;

            int tgt = targetDelayFrames();
            ByteBuffer output = replaceOutputBuffer(frames * bytesPerFrame);

            if (delayFrames == 0 && tgt == 0 && xfadeRem == 0) {
                int start = input.position();
                int limit = input.limit();
                input.limit(start + frames * bytesPerFrame);
                output.put(input);
                input.limit(limit);
                output.flip();
                if (dynamics != null) dynamics.observe(output, channels, rate, isFloat);
                if (spectrum != null) spectrum.observe(output, channels, rate, isFloat);
                return;
            }

            if (isFloat) {
                FloatBuffer inF = input.asFloatBuffer();
                FloatBuffer outF = output.asFloatBuffer();
                for (int f = 0; f < frames; f++) {
                    if (xfadeRem == 0 && tgt != delayFrames) {
                        oldDelayFrames = delayFrames;
                        newDelayFrames = tgt;
                        if (newDelayFrames > oldDelayFrames) {
                            zeroInterval(newDelayFrames, oldDelayFrames);
                        }
                        xfadeTotal = xfadeFrames;
                        xfadeRem = xfadeTotal;
                    }
                    int wBase = writePos * channels;
                    for (int c = 0; c < channels; c++) {
                        ringF[wBase + c] = inF.get();
                    }
                    if (xfadeRem > 0) {
                        int done = xfadeTotal - xfadeRem;
                        float a = (done + 1f) / (xfadeTotal + 1f);
                        float invA = 1f - a;
                        int oldIdx = writePos - oldDelayFrames;
                        if (oldIdx < 0) oldIdx += ringFrames;
                        int newIdx = writePos - newDelayFrames;
                        if (newIdx < 0) newIdx += ringFrames;
                        int oldBase = oldIdx * channels;
                        int newBase = newIdx * channels;
                        for (int c = 0; c < channels; c++) {
                            outF.put(ringF[oldBase + c] * invA + ringF[newBase + c] * a);
                        }
                        xfadeRem--;
                        if (xfadeRem == 0) {
                            delayFrames = newDelayFrames;
                        }
                    } else {
                        int rIdx = writePos - delayFrames;
                        if (rIdx < 0) rIdx += ringFrames;
                        int rBase = rIdx * channels;
                        for (int c = 0; c < channels; c++) {
                            outF.put(ringF[rBase + c]);
                        }
                    }
                    writePos++;
                    if (writePos >= ringFrames) writePos = 0;
                }
            } else {
                ShortBuffer inS = input.asShortBuffer();
                ShortBuffer outS = output.asShortBuffer();
                for (int f = 0; f < frames; f++) {
                    if (xfadeRem == 0 && tgt != delayFrames) {
                        oldDelayFrames = delayFrames;
                        newDelayFrames = tgt;
                        if (newDelayFrames > oldDelayFrames) {
                            zeroInterval(newDelayFrames, oldDelayFrames);
                        }
                        xfadeTotal = xfadeFrames;
                        xfadeRem = xfadeTotal;
                    }
                    int wBase = writePos * channels;
                    for (int c = 0; c < channels; c++) {
                        ring16[wBase + c] = inS.get();
                    }
                    if (xfadeRem > 0) {
                        int done = xfadeTotal - xfadeRem;
                        float a = (done + 1f) / (xfadeTotal + 1f);
                        float invA = 1f - a;
                        int oldIdx = writePos - oldDelayFrames;
                        if (oldIdx < 0) oldIdx += ringFrames;
                        int newIdx = writePos - newDelayFrames;
                        if (newIdx < 0) newIdx += ringFrames;
                        int oldBase = oldIdx * channels;
                        int newBase = newIdx * channels;
                        for (int c = 0; c < channels; c++) {
                            float v = ring16[oldBase + c] * invA + ring16[newBase + c] * a;
                            int q = Math.round(v);
                            outS.put((short) Math.max(-32768, Math.min(32767, q)));
                        }
                        xfadeRem--;
                        if (xfadeRem == 0) {
                            delayFrames = newDelayFrames;
                        }
                    } else {
                        int rIdx = writePos - delayFrames;
                        if (rIdx < 0) rIdx += ringFrames;
                        int rBase = rIdx * channels;
                        for (int c = 0; c < channels; c++) {
                            outS.put(ring16[rBase + c]);
                        }
                    }
                    writePos++;
                    if (writePos >= ringFrames) writePos = 0;
                }
            }
            input.position(input.position() + frames * bytesPerFrame);
            output.position(output.position() + frames * bytesPerFrame);
            output.flip();
            if (dynamics != null) dynamics.observe(output, channels, rate, isFloat);
            if (spectrum != null) spectrum.observe(output, channels, rate, isFloat);
        }

        @Override protected void onFlush() {
            if (dynamics != null) dynamics.flush();
            if (spectrum != null) spectrum.flush();
            rate = inputAudioFormat.sampleRate;
            channels = inputAudioFormat.channelCount;
            isFloat = inputAudioFormat.encoding == C.ENCODING_PCM_FLOAT;
            if (rate <= 0 || channels <= 0) {
                ringFrames = 0;
                xfadeFrames = 0;
                delayFrames = 0;
                xfadeRem = 0;
                return;
            }
            xfadeFrames = Math.max(1, rate * XFADE_MS / 1000);
            ringFrames = Math.max(xfadeFrames + 4, (int) ((long) rate * MAX_RING_MS / 1000L) + 1);
            int totalSamples = ringFrames * channels;
            if (isFloat) {
                if (ringF.length != totalSamples) ringF = new float[totalSamples];
                else Arrays.fill(ringF, 0f);
            } else {
                if (ring16.length != totalSamples) ring16 = new short[totalSamples];
                else Arrays.fill(ring16, (short) 0);
            }
            writePos = 0;
            delayFrames = targetDelayFrames();
            oldDelayFrames = delayFrames;
            newDelayFrames = delayFrames;
            xfadeRem = 0;
            xfadeTotal = 0;
        }

        @Override protected void onReset() {
            if (dynamics != null) dynamics.flush();
            if (spectrum != null) spectrum.flush();
            setCounted(false);
            ring16 = new short[0];
            ringF = new float[0];
            ringFrames = 0;
            xfadeFrames = 0;
            writePos = 0;
            delayFrames = 0;
            xfadeRem = 0;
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

    /** Media3's default renderers with this processor and a shorter AudioTrack buffer on the audio sink. */
    static final class Renderers extends DefaultRenderersFactory {
        private final boolean pico;
        private final boolean swanPcm;
        private final FilmDynamics dynamics;
        private final MusicSpectrumTap spectrum;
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
            if (!pico) return;
            setEnableDecoderFallback(true);
            if (emulator) {
                // On the translated swan image the second goldfish AVC codec can
                // abort in CCodecBufferChannel while a standby frame is released.
                forceDisableMediaCodecAsynchronousQueueing();
                android.util.Log.i("PicoVideo", "emulator queue=sync AVC=software-first");
            }
            setMediaCodecSelector((mime, secure, tunneled) -> {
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
                android.util.Log.i("PicoVideo", "decoder=" + config.codecInfo.name +
                        " hardware=" + config.codecInfo.hardwareAccelerated + " mime=" + fmt.sampleMimeType +
                        " size=" + fmt.width + "x" + fmt.height + " fps=" + fmt.frameRate + " transfer=" + transfer);
                if (hdr && android.os.Build.VERSION.SDK_INT >= 31) {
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

        @Override protected AudioSink buildAudioSink(Context context, boolean enableFloatOutput, boolean enableAudioTrackPlaybackParams) {
            var builder = new DefaultAudioSink.Builder(context)
                .setEnableFloatOutput(enableFloatOutput)
                .setEnableAudioTrackPlaybackParams(enableAudioTrackPlaybackParams)
                .setAudioProcessors(new AudioProcessor[] {
                    new SyncDelayProcessor(dynamics, spectrum),
                    new SpatialAudioProcessor(SpatialAudio.CONTROL)
                })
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
            return builder.build();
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
