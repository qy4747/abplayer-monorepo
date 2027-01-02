package com.abplayer.xr;

import androidx.media3.common.C;
import androidx.media3.common.PlaybackParameters;
import androidx.media3.common.audio.AudioProcessor;
import androidx.media3.common.audio.AudioProcessor.AudioFormat;
import androidx.media3.common.audio.SonicAudioProcessor;
import androidx.media3.exoplayer.audio.SilenceSkippingAudioProcessor;
import java.nio.ByteBuffer;
import java.nio.ByteOrder;

/** Run on a JVM with the app's compiled Android plug-ins and Media3 compile classpath.
 * Uses the same PCM processors as Renderers.buildAudioSink, without an Android audio device.
 */
public final class SpatialProcessorTest {
    private static void check(boolean pass, String message) {
        if (!pass) throw new AssertionError(message);
    }

    private static ByteBuffer buffer(int size) {
        return ByteBuffer.allocateDirect(size).order(ByteOrder.nativeOrder());
    }

    private static void tracks() throws Exception {
        SpatialAudio.setMode(SpatialAudio.MODE_OFF);
        SpatialAudio.setPreset(0);
        SpatialAudioProcessor processor = new SpatialAudioProcessor(SpatialAudio.CONTROL);
        for (int channels : new int[]{2, 1, 6, 8, 2}) {
            int rate = channels == 1 ? 44100 : 48000;
            AudioFormat out = processor.configure(new AudioFormat(rate, channels, C.ENCODING_PCM_16BIT));
            check(out.channelCount == 2 && out.sampleRate == rate && out.encoding == C.ENCODING_PCM_16BIT,
                    "changing tracks changed PCM rate or format for channels=" + channels);
            processor.flush();
            if (channels <= 2) {
                short[] samples = {Short.MIN_VALUE, 72, -44, Short.MAX_VALUE};
                ByteBuffer input = buffer(12);
                input.putInt(0x12345678);
                for (short sample : samples) input.putShort(sample);
                input.position(4);
                processor.queueInput(input);
                ByteBuffer pcm = processor.getOutput();
                check(!input.hasRemaining(), "PCM not consumed");
                for (short sample : samples) {
                    check(pcm.getShort() == sample, "bypass is not bit exact");
                    if (channels == 1) check(pcm.getShort() == sample, "mono not duplicated");
                }
                check(!pcm.hasRemaining(), "extra PCM samples");
            } else {
                int frames = 64;
                ByteBuffer input = buffer(4 + frames * channels * 2);
                input.putInt(0x12345678);
                for (int f = 0; f < frames; f++) {
                    for (int c = 0; c < channels; c++) {
                        // Put energy exclusively on FL so dry downmix routes to left ear only.
                        input.putShort(c == SpatialDsp.CH_FL ? (short) 16000 : (short) 0);
                    }
                }
                input.position(4);
                processor.queueInput(input);
                ByteBuffer pcm = processor.getOutput();
                check(!input.hasRemaining(), "surround PCM not consumed");
                check(pcm.remaining() == frames * 4, "surround output must be 2ch PCM-16");
                double left = 0, right = 0;
                for (int f = 0; f < frames; f++) {
                    short l = pcm.getShort(), r = pcm.getShort();
                    left += (double) l * l;
                    right += (double) r * r;
                }
                check(left > 1e8 && right == 0, "surround OFF downmix leaked FL into right ear");
                check(!pcm.hasRemaining(), "extra surround PCM samples");
            }
        }
        for (int unsupported : new int[]{3, 4, 5, 7, 9}) {
            check(processor.configure(new AudioFormat(48000, unsupported, C.ENCODING_PCM_16BIT)) == AudioFormat.NOT_SET,
                    "unexpected processing for channels=" + unsupported);
        }
        check(processor.configure(new AudioFormat(48000, 2, C.ENCODING_PCM_8BIT)) == AudioFormat.NOT_SET,
                "unexpected 8-bit PCM processing");
        AudioFormat floatOut = processor.configure(new AudioFormat(48000, 2, C.ENCODING_PCM_FLOAT));
        check(floatOut.encoding == C.ENCODING_PCM_16BIT && floatOut.channelCount == 2,
                "expected float PCM spatial downmix to 16-bit stereo");
        processor.reset();
    }

    private static void surroundAnchored() throws Exception {
        // 5.1 BL (-110 deg) facing screen -> left ear must dominate.
        SpatialAudio.setMode(SpatialAudio.MODE_ANCHORED);
        SpatialAudio.setPreset(0);
        SpatialAudio.setListenerPose(0f, 0f, 1f, -0.5f, 0f, 0.8660254f, 0.5f, 0f, 0.8660254f, 0f, 0f, 0f);
        SpatialAudioProcessor processor = new SpatialAudioProcessor(SpatialAudio.CONTROL);
        AudioFormat fmt51 = processor.configure(new AudioFormat(48000, 6, C.ENCODING_PCM_16BIT));
        check(fmt51.channelCount == 2 && fmt51.encoding == C.ENCODING_PCM_16BIT, "5.1 configure failed");
        processor.flush();
        int frames = 2048;
        ByteBuffer in51 = buffer(frames * 6 * 2);
        for (int f = 0; f < frames; f++) {
            short v = (short) Math.round(18000 * Math.sin(2 * Math.PI * 3500.0 * f / 48000.0));
            for (int c = 0; c < 6; c++) in51.putShort(c == SpatialDsp.CH_BL ? v : (short) 0);
        }
        in51.flip();
        processor.queueInput(in51);
        ByteBuffer out51 = processor.getOutput();
        double l51 = 0, r51 = 0;
        while (out51.hasRemaining()) {
            double l = out51.getShort(), r = out51.getShort();
            l51 += l * l;
            r51 += r * r;
        }
        check(l51 > 4 * r51, "5.1 BL should strongly favor left ear");

        // 7.1 SR (+90 deg) when head turns 90 deg right -> screen is at (-1,0,0), SR rotates dead ahead -> balanced ears.
        SpatialAudio.setListenerPose(-1f, 0f, 0f, -0.8660254f, 0f, -0.5f, -0.8660254f, 0f, 0.5f, 0f, 0f, 0f);
        AudioFormat fmt71 = processor.configure(new AudioFormat(48000, 8, C.ENCODING_PCM_16BIT));
        check(fmt71.channelCount == 2 && fmt71.encoding == C.ENCODING_PCM_16BIT, "7.1 configure failed");
        processor.flush();
        ByteBuffer in71 = buffer(frames * 8 * 2);
        for (int f = 0; f < frames; f++) {
            short v = (short) Math.round(18000 * Math.sin(2 * Math.PI * 3500.0 * f / 48000.0));
            for (int c = 0; c < 8; c++) in71.putShort(c == SpatialDsp.CH_SR ? v : (short) 0);
        }
        in71.flip();
        processor.queueInput(in71);
        ByteBuffer out71 = processor.getOutput();
        double l71 = 0, r71 = 0;
        int idx71 = 0;
        while (out71.hasRemaining()) {
            double l = out71.getShort(), r = out71.getShort();
            if (++idx71 > 128) { // skip the 2 ms channel-switch de-click bridge
                l71 += l * l;
                r71 += r * r;
            }
        }
        check(l71 > 1e8 && Math.abs(l71 - r71) / Math.max(l71, r71) < 0.05,
                "7.1 SR rotated dead ahead should be balanced across both ears");

        // Continuous 100 Hz center tone across configure(6ch)->flush->queueInput->configure(8ch)->flush->flush->queueInput
        // (simulating DefaultAudioSink's second discontinuity flush after frame-size change) and reverse 8ch->6ch,
        // plus cross-rate 48kHz 6ch -> 44.1kHz 8ch, plus normal post-playback seek zero-residue check.
        SpatialAudio.setListenerPose(0f, 0f, 1f, -0.5f, 0f, 0.8660254f, 0.5f, 0f, 0.8660254f, 0f, 0f, 0f);
        int swFrames = 1024;
        for (int[] pair : new int[][]{{6, 48000, 8, 48000}, {8, 48000, 6, 48000}, {6, 48000, 8, 44100}}) {
            int chA = pair[0], rateA = pair[1], chB = pair[2], rateB = pair[3];
            processor.reset();
            processor.configure(new AudioFormat(rateA, chA, C.ENCODING_PCM_16BIT));
            processor.flush();
            ByteBuffer swInA = buffer(swFrames * chA * 2);
            for (int f = 0; f < swFrames; f++) {
                short v = (short) Math.round(24000 * Math.sin(2 * Math.PI * 100.0 * f / rateA));
                for (int c = 0; c < chA; c++) swInA.putShort(c == SpatialDsp.CH_FC ? v : (short) 0);
            }
            swInA.flip();
            processor.queueInput(swInA);
            ByteBuffer swOutA = processor.getOutput();
            short lastL = 0, lastR = 0;
            while (swOutA.hasRemaining()) {
                lastL = swOutA.getShort();
                lastR = swOutA.getShort();
            }
            processor.configure(new AudioFormat(rateB, chB, C.ENCODING_PCM_16BIT));
            processor.flush();
            processor.flush(); // Second flush mirroring DefaultAudioSink's discontinuity correction before first new buffer
            ByteBuffer swInB = buffer(swFrames * chB * 2);
            double phaseStart = 2 * Math.PI * 100.0 * swFrames / rateA;
            for (int f = 0; f < swFrames; f++) {
                short v = (short) Math.round(24000 * Math.sin(phaseStart + 2 * Math.PI * 100.0 * f / rateB));
                for (int c = 0; c < chB; c++) swInB.putShort(c == SpatialDsp.CH_FC ? v : (short) 0);
            }
            swInB.flip();
            processor.queueInput(swInB);
            ByteBuffer swOutB = processor.getOutput();
            short prevL = lastL, prevR = lastR;
            int maxStep = 0;
            for (int f = 0; f < 256 && swOutB.hasRemaining(); f++) {
                short curL = swOutB.getShort(), curR = swOutB.getShort();
                maxStep = Math.max(maxStep, Math.max(Math.abs(curL - prevL), Math.abs(curR - prevR)));
                prevL = curL;
                prevR = curR;
            }
            check(Math.abs(lastL) > 5000 && maxStep < 900,
                    chA + "ch@" + rateA + " -> " + chB + "ch@" + rateB
                            + " double-flush switch discontinuity too large: lastL=" + lastL + " maxStep=" + maxStep);

            // Normal same-channel seek flush after rendering must leave zero residue on silence.
            processor.flush();
            ByteBuffer silence = buffer(512 * chB * 2);
            processor.queueInput(silence);
            ByteBuffer seekOut = processor.getOutput();
            while (seekOut.hasRemaining()) {
                check(seekOut.getShort() == 0, "seek flush left non-zero residue after channel switch");
            }
        }
        processor.reset();
    }

    private static void anchored(int side) throws Exception {
        SpatialAudio.setMode(SpatialAudio.MODE_ANCHORED);
        SpatialAudio.setListenerPose(side * .866f, 0, .5f, side < 0 ? -1 : .5f, 0, side < 0 ? 0 : .866f,
                side < 0 ? -.5f : 1, 0, side < 0 ? .866f : 0, 0, 0, 0);
        SpatialAudioProcessor processor = new SpatialAudioProcessor(SpatialAudio.CONTROL);
        processor.configure(new AudioFormat(48000, 1, C.ENCODING_PCM_16BIT));
        processor.flush();
        ByteBuffer input = buffer(9600);
        input.putShort(0, (short) 24000);
        processor.queueInput(input);
        ByteBuffer pcm = processor.getOutput();
        double left = 0, right = 0;
        while (pcm.hasRemaining()) {
            double l = pcm.getShort(), r = pcm.getShort();
            left += l * l;
            right += r * r;
        }
        check(side < 0 ? left > 2 * right : right > 2 * left, "wrong anchored ear");
        processor.reset();
    }

    private static void sync(boolean floating, float speed) throws Exception {
        SpatialAudio.setSyncDelayMs(122);
        SpatialAudio.setSyncSpeed(speed);
        int channels = floating ? 6 : 2, bytes = floating ? 4 : 2;
        var delay = new SpatialAudioProcessor.SyncDelayProcessor();
        delay.configure(new AudioFormat(48000, channels, floating ? C.ENCODING_PCM_FLOAT : C.ENCODING_PCM_16BIT));
        delay.flush();
        check(SpatialAudio.syncAudioActive, "sync processor not registered");
        // SyncDelayProcessor runs post-Sonic in wall-clock output time, so delay frames do not scale with speed.
        int offset = Math.round(122 * 48) * channels;
        ByteBuffer input = buffer((offset + channels) * bytes);
        if (floating) input.putFloat(0, .5f);
        else input.putShort(0, (short) 14000);
        // A second pulse is still in the delay ring when the seek flushes it.
        if (floating) input.putFloat(input.capacity() - bytes, .5f);
        else input.putShort(input.capacity() - bytes, (short) 14000);
        for (int pass = 0; pass < 2; pass++) {
            delay.queueInput(input);
            ByteBuffer pcm = delay.getOutput();
            for (int i = 0; i < offset + channels; i++) {
                float value = floating ? pcm.getFloat() : pcm.getShort();
                float expected = pass == 0 && i == offset ? (floating ? .5f : 14000) : 0;
                check(value == expected, "wrong sync delay or stale samples after seek");
            }
            delay.flush();
            input = buffer(input.capacity());
        }
        delay.reset();
        check(!SpatialAudio.syncAudioActive, "sync processor remains registered");
    }

    private static void syncDynamicGlitchFree(boolean floating) throws Exception {
        int rate = 48000;
        int channels = 2;
        int bytes = floating ? 4 : 2;
        int chunkFrames = 2400; // 50 ms per chunk
        double freq = 440.0;
        double amp = floating ? 0.75 : 24000.0;
        double naturalMaxStep = amp * 2.0 * Math.PI * freq / rate;
        int[] scheduleMs = { 0, 55, 75, 57, 39, 94, 37, 88, 0, 55 };

        SpatialAudio.setSyncDelayMs(0);
        var delay = new SpatialAudioProcessor.SyncDelayProcessor();
        delay.configure(new AudioFormat(rate, channels, floating ? C.ENCODING_PCM_FLOAT : C.ENCODING_PCM_16BIT));
        delay.flush();

        long frameIndex = 0;
        double prevL = 0.0;
        boolean hasPrev = false;
        double maxStep = 0.0;
        int maxZeroRun = 0;
        int zeroRun = 0;

        for (int targetMs : scheduleMs) {
            SpatialAudio.setSyncDelayMs(targetMs);
            for (int c = 0; c < 4; c++) {
                ByteBuffer in = buffer(chunkFrames * channels * bytes);
                for (int f = 0; f < chunkFrames; f++, frameIndex++) {
                    double s = amp * Math.sin(2.0 * Math.PI * freq * frameIndex / rate);
                    for (int ch = 0; ch < channels; ch++) {
                        if (floating) in.putFloat((float) s);
                        else in.putShort((short) Math.round(s));
                    }
                }
                in.flip();
                delay.queueInput(in);
                ByteBuffer out = delay.getOutput();
                check(out.remaining() == chunkFrames * channels * bytes, "dynamic sync output size mismatch");
                for (int f = 0; f < chunkFrames; f++) {
                    double l = floating ? out.getFloat() : out.getShort();
                    double r = floating ? out.getFloat() : out.getShort();
                    check(Math.abs(l - r) < (floating ? 1e-5 : 1.0), "dynamic sync L/R divergence");
                    if (hasPrev) {
                        maxStep = Math.max(maxStep, Math.abs(l - prevL));
                    }
                    prevL = l;
                    hasPrev = true;
                    if (Math.abs(l) < (floating ? 0.01 : 200.0)) {
                        zeroRun++;
                        if (zeroRun > maxZeroRun) maxZeroRun = zeroRun;
                    } else {
                        zeroRun = 0;
                    }
                }
            }
        }
        // Natural 440Hz sine crosses zero twice per cycle (~109 frames/cycle => <= 4 near-zero frames).
        // Old zeroInterval created 900..1800-frame dead silence gaps and ~24000 hard step clicks.
        check(maxStep < naturalMaxStep * 1.15,
                "dynamic sync click/pop detected (floating=" + floating + "): maxStep=" + maxStep + " natural=" + naturalMaxStep);
        check(maxZeroRun < 16,
                "dynamic sync silence dropout detected (floating=" + floating + "): maxZeroRun=" + maxZeroRun);

        // Verify fast mode-switch alignment (20ms raised-cosine crossfade, not 11-24s slew):
        // warm ring for 200ms at 0ms, switch 0->55ms, 55->0ms, and 0->122ms and verify impulse arrives at exact delay right after 20ms.
        for (int[] transition : new int[][]{{0, 55}, {55, 0}, {0, 122}, {122, 55}}) {
            int fromMs = transition[0], toMs = transition[1];
            SpatialAudio.setSyncDelayMs(fromMs);
            delay.flush();
            // Warm ring with 200ms of silence so filledFrames >= max(fromMs, toMs).
            delay.queueInput(buffer(9600 * channels * bytes));
            delay.getOutput();
            // Trigger mode switch and advance 25ms (1200 frames > 20ms crossfade).
            SpatialAudio.setSyncDelayMs(toMs);
            delay.queueInput(buffer(1200 * channels * bytes));
            delay.getOutput();
            // Send a single impulse and verify it emerges at exact toMs delay immediately.
            int expectedDelay = Math.round(toMs * 48);
            int probeFrames = expectedDelay + 32;
            ByteBuffer probe = buffer(probeFrames * channels * bytes);
            if (floating) probe.putFloat(0, 0.5f);
            else probe.putShort(0, (short) 16000);
            delay.queueInput(probe);
            ByteBuffer probeOut = delay.getOutput();
            double got = floating ? probeOut.getFloat(expectedDelay * channels * 4) : probeOut.getShort(expectedDelay * channels * 2);
            double want = floating ? 0.5 : 16000.0;
            check(Math.abs(got - want) < (floating ? 1e-4 : 2.0),
                    "mode switch " + fromMs + "->" + toMs + "ms did not converge within 25ms (floating=" + floating + "): got=" + got);
        }

        // Verify cold 0->55ms switch (only 5ms after flush, before ring fills to 55ms) has zero hard step click when audio emerges.
        SpatialAudio.setSyncDelayMs(0);
        delay.flush();
        long coldIdx = 0;
        double coldPrev = 0.0;
        boolean coldHasPrev = false;
        double coldMaxStep = 0.0;
        for (int seg = 0; seg < 2; seg++) {
            int segFrames = seg == 0 ? 240 : 4800; // 5ms at 0ms, then 100ms at 55ms
            if (seg == 1) SpatialAudio.setSyncDelayMs(55);
            ByteBuffer in = buffer(segFrames * channels * bytes);
            for (int f = 0; f < segFrames; f++, coldIdx++) {
                double s = amp * Math.cos(2.0 * Math.PI * freq * coldIdx / rate); // starts at full peak amplitude!
                for (int ch = 0; ch < channels; ch++) {
                    if (floating) in.putFloat((float) s);
                    else in.putShort((short) Math.round(s));
                }
            }
            in.flip();
            delay.queueInput(in);
            ByteBuffer out = delay.getOutput();
            for (int f = 0; f < segFrames; f++) {
                double l = floating ? out.getFloat() : out.getShort();
                if (floating) out.getFloat(); else out.getShort();
                if (coldHasPrev) coldMaxStep = Math.max(coldMaxStep, Math.abs(l - coldPrev));
                coldPrev = l;
                coldHasPrev = true;
            }
        }
        check(coldMaxStep < naturalMaxStep * 1.35,
                "cold 0->55ms exit from silence clicked (floating=" + floating + "): maxStep=" + coldMaxStep + " natural=" + naturalMaxStep);

        // Verify bypass -> non-zero never leaks stale pre-bypass audio (both with and without flush).
        SpatialAudio.setSyncDelayMs(20);
        delay.flush();
        ByteBuffer hot = buffer(2048 * channels * bytes);
        for (int f = 0; f < 2048; f++) {
            for (int ch = 0; ch < channels; ch++) {
                if (floating) hot.putFloat(0.9f);
                else hot.putShort((short) 28000);
            }
        }
        hot.flip();
        delay.queueInput(hot);
        delay.getOutput();
        // Switch to 0ms WITHOUT flush, feed 100ms silence to overwrite ring, then switch to 20ms: must stay pure 0.
        SpatialAudio.setSyncDelayMs(0);
        delay.queueInput(buffer(4800 * channels * bytes));
        delay.getOutput();
        SpatialAudio.setSyncDelayMs(20);
        delay.queueInput(buffer(4096 * channels * bytes));
        ByteBuffer silentOut = delay.getOutput();
        while (silentOut.hasRemaining()) {
            double v = floating ? silentOut.getFloat() : silentOut.getShort();
            check(Math.abs(v) < 1e-6, "stale audio leaked after bypass -> delay transition: " + v);
        }

        SpatialAudio.setSyncDelayMs(0);
        delay.reset();
    }

    private static void chainOrder() throws Exception {
        var sync = new SpatialAudioProcessor.SyncDelayProcessor();
        var spatial = new SpatialAudioProcessor(SpatialAudio.CONTROL);
        var chain = new SpatialAudioProcessor.ProcessorChain(sync, spatial);
        AudioProcessor[] list = chain.getAudioProcessors();
        check(list.length == 4, "expected 4 processors in chain");
        check(list[0] instanceof SilenceSkippingAudioProcessor, "silence skipper must precede Sonic");
        check(list[1] instanceof SonicAudioProcessor, "Sonic must precede SyncDelay and SpatialAudio");
        check(list[2] == sync, "SyncDelay must follow Sonic");
        check(list[3] == spatial, "SpatialAudio must run last before AudioTrack");

        PlaybackParameters applied = chain.applyPlaybackParameters(new PlaybackParameters(1.5f));
        check(applied.speed == 1.5f && applied.pitch == 1.0f, "playback parameters should preserve pitch=1.0");
        AudioFormat fmt = list[1].configure(new AudioFormat(48000, 2, C.ENCODING_PCM_16BIT));
        check(fmt.encoding == C.ENCODING_PCM_16BIT && fmt.channelCount == 2 && fmt.sampleRate == 48000,
                "Sonic output format mismatch");
        list[1].flush();
        check(list[1].isActive(), "Sonic should be active at 1.5x");
        check(chain.getMediaDuration(1_000_000L) == 1_500_000L, "media duration scaling mismatch");

        // Verify Sonic -> SyncDelay -> SpatialAudio pipeline handles 6ch and 8ch at 1.5x speed -> 2ch output.
        SpatialAudio.setMode(SpatialAudio.MODE_SPATIAL);
        SpatialAudio.setSyncDelayMs(0);
        for (int ch : new int[]{6, 8}) {
            AudioFormat f = new AudioFormat(48000, ch, C.ENCODING_PCM_16BIT);
            AudioFormat fSonic = list[1].configure(f);
            check(fSonic.channelCount == ch && fSonic.encoding == C.ENCODING_PCM_16BIT, "Sonic surround format mismatch");
            AudioFormat fSync = list[2].configure(fSonic);
            check(fSync.channelCount == ch && fSync.encoding == C.ENCODING_PCM_16BIT, "SyncDelay surround format mismatch");
            AudioFormat fSpatial = list[3].configure(fSync);
            check(fSpatial.channelCount == 2 && fSpatial.encoding == C.ENCODING_PCM_16BIT, "Spatial surround output must be 2ch");
            list[1].flush();
            list[2].flush();
            list[3].flush();
            int frames = 4096;
            ByteBuffer in = buffer(frames * ch * 2);
            for (int i = 0; i < frames; i++) {
                short s = (short) Math.round(12000 * Math.sin(2 * Math.PI * 440.0 * i / 48000.0));
                for (int c = 0; c < ch; c++) in.putShort(c == SpatialDsp.CH_FC ? s : (short) 0);
            }
            in.flip();
            list[1].queueInput(in);
            ByteBuffer afterSonic = list[1].getOutput();
            check(afterSonic.hasRemaining(), "Sonic produced no surround output");
            list[2].queueInput(afterSonic);
            ByteBuffer afterSync = list[2].getOutput();
            list[3].queueInput(afterSync);
            ByteBuffer out2ch = list[3].getOutput();
            check(out2ch.remaining() > 0 && out2ch.remaining() % 4 == 0, "Spatial surround 1.5x output invalid");
        }
        list[2].reset();
        list[3].reset();
    }

    private static void renderersExtensionPolicy() throws Exception {
        // Verify PICO Renderers enables EXTENSION_RENDERER_MODE_ON + decoder fallback while Quest stays OFF.
        var extField = androidx.media3.exoplayer.DefaultRenderersFactory.class.getDeclaredField("extensionRendererMode");
        extField.setAccessible(true);
        var fallbackField = androidx.media3.exoplayer.DefaultRenderersFactory.class.getDeclaredField("enableDecoderFallback");
        fallbackField.setAccessible(true);

        var picoRenderers = new SpatialAudioProcessor.Renderers(null, true, false, null, null);
        check(extField.getInt(picoRenderers) == androidx.media3.exoplayer.DefaultRenderersFactory.EXTENSION_RENDERER_MODE_ON,
                "PICO Renderers must enable EXTENSION_RENDERER_MODE_ON (hardware-first, FFmpeg fallback)");
        check(fallbackField.getBoolean(picoRenderers), "PICO Renderers must enable decoder fallback");
        check(DecodeCapabilities.isFfmpegAudioEnabled(), "PICO Renderers must enable FFmpeg audio capability probing");

        DecodeCapabilities.setFfmpegAudioEnabled(false);
        var questRenderers = new SpatialAudioProcessor.Renderers(null, false, false, null, null);
        check(extField.getInt(questRenderers) == androidx.media3.exoplayer.DefaultRenderersFactory.EXTENSION_RENDERER_MODE_OFF,
                "Non-PICO Renderers must keep EXTENSION_RENDERER_MODE_OFF");
        check(!DecodeCapabilities.isFfmpegAudioEnabled() && !DecodeCapabilities.isFfmpegAudioAvailable(),
                "Non-PICO Renderers must not enable FFmpeg audio capability reporting");

        // Verify PcmOnlyAudioSink blocks compressed passthrough & offload while allowing linear PCM.
        androidx.media3.exoplayer.audio.AudioSink permissiveDelegate =
                (androidx.media3.exoplayer.audio.AudioSink) java.lang.reflect.Proxy.newProxyInstance(
                        SpatialProcessorTest.class.getClassLoader(),
                        new Class<?>[]{androidx.media3.exoplayer.audio.AudioSink.class},
                        (proxy, method, args) -> {
                            String name = method.getName();
                            if ("supportsFormat".equals(name)) return true;
                            if ("getFormatSupport".equals(name)) return androidx.media3.exoplayer.audio.AudioSink.SINK_FORMAT_SUPPORTED_DIRECTLY;
                            if ("getFormatOffloadSupport".equals(name)) {
                                return new androidx.media3.exoplayer.audio.AudioOffloadSupport.Builder()
                                        .setIsFormatSupported(true).build();
                            }
                            Class<?> ret = method.getReturnType();
                            if (ret == boolean.class) return false;
                            if (ret == int.class) return 0;
                            if (ret == long.class) return 0L;
                            if (ret == float.class) return 0f;
                            return null;
                        });
        var pcmOnly = new SpatialAudioProcessor.PcmOnlyAudioSink(permissiveDelegate);
        var pcmFmt = new androidx.media3.common.Format.Builder()
                .setSampleMimeType(androidx.media3.common.MimeTypes.AUDIO_RAW)
                .setPcmEncoding(C.ENCODING_PCM_16BIT).setChannelCount(6).setSampleRate(48000).build();
        check(pcmOnly.supportsFormat(pcmFmt)
                        && pcmOnly.getFormatSupport(pcmFmt) == androidx.media3.exoplayer.audio.AudioSink.SINK_FORMAT_SUPPORTED_DIRECTLY,
                "PcmOnlyAudioSink must accept linear PCM");
        for (String compressed : new String[]{"audio/ac3", "audio/eac3", "audio/vnd.dts", "audio/true-hd"}) {
            var fmt = new androidx.media3.common.Format.Builder().setSampleMimeType(compressed).setChannelCount(6).build();
            check(!pcmOnly.supportsFormat(fmt)
                            && pcmOnly.getFormatSupport(fmt) == androidx.media3.exoplayer.audio.AudioSink.SINK_FORMAT_UNSUPPORTED
                            && !pcmOnly.getFormatOffloadSupport(fmt).isFormatSupported,
                    "PcmOnlyAudioSink must reject compressed passthrough/offload for " + compressed);
        }

        // Verify explicit sink-level seek flush cancels an unconsumed channel-switch bridge (both
        // pre-render and at 1.25x Sonic speed where Sonic buffers new-track input before emitting frames).
        SpatialAudio.setMode(SpatialAudio.MODE_ANCHORED);
        SpatialAudio.setPreset(0);
        SpatialAudio.setListenerPose(0f, 0f, 1f, -0.5f, 0f, 0.8660254f, 0.5f, 0f, 0.8660254f, 0f, 0f, 0f);
        for (int[] dir : new int[][]{{6, 8}, {8, 6}}) {
            int chFrom = dir[0], chTo = dir[1];
            var seekSpatial = new SpatialAudioProcessor(SpatialAudio.CONTROL);
            var seekChain = new SpatialAudioProcessor.ProcessorChain(new SpatialAudioProcessor.SyncDelayProcessor(), seekSpatial);
            seekChain.applyPlaybackParameters(new PlaybackParameters(1.25f));
            AudioProcessor[] procs = seekChain.getAudioProcessors();
            var seekSink = new SpatialAudioProcessor.PcmOnlyAudioSink(permissiveDelegate, seekSpatial);

            // Render non-zero audio on chFrom so lastOut is high.
            AudioFormat f1 = new AudioFormat(48000, chFrom, C.ENCODING_PCM_16BIT);
            AudioFormat s1 = procs[1].configure(f1);
            AudioFormat d1 = procs[2].configure(s1);
            procs[3].configure(d1);
            procs[1].flush(); procs[2].flush(); procs[3].flush();
            int n1 = 4096;
            ByteBuffer in1 = buffer(n1 * chFrom * 2);
            for (int f = 0; f < n1; f++) {
                short v = (short) Math.round(24000 * Math.cos(2 * Math.PI * 100.0 * f / 48000.0));
                for (int c = 0; c < chFrom; c++) in1.putShort(c == SpatialDsp.CH_FC ? v : (short) 0);
            }
            in1.flip();
            procs[1].queueInput(in1);
            procs[2].queueInput(procs[1].getOutput());
            procs[3].queueInput(procs[2].getOutput());
            ByteBuffer rendered = procs[3].getOutput();
            check(rendered.hasRemaining(), "initial surround render produced no output");

            // Reconfigure to chTo (arms switch bridge), feed 1024 silent frames into 1.25x Sonic,
            // then invoke explicit sink.flush() before chTo reaches SpatialAudioProcessor.
            AudioFormat f2 = new AudioFormat(48000, chTo, C.ENCODING_PCM_16BIT);
            AudioFormat s2 = procs[1].configure(f2);
            AudioFormat d2 = procs[2].configure(s2);
            procs[3].configure(d2);
            procs[1].flush(); procs[2].flush(); procs[3].flush();
            procs[1].queueInput(buffer(1024 * chTo * 2));
            seekSink.flush(); // explicit seek cancels unconsumed bridge
            procs[1].flush(); procs[2].flush(); procs[3].flush();

            // Post-seek silence must produce exact zeros with zero residue from chFrom.
            procs[3].queueInput(buffer(512 * chTo * 2));
            ByteBuffer postSeek = procs[3].getOutput();
            check(postSeek.hasRemaining(), "post-seek silence produced no output");
            while (postSeek.hasRemaining()) {
                check(postSeek.getShort() == 0,
                        "explicit sink seek flush leaked residue across " + chFrom + "ch->" + chTo + "ch switch at 1.25x");
            }
            procs[2].reset(); procs[3].reset();
        }

        // Verify Renderers explicitly overrides buildVideoRenderers to suppress ExperimentalFfmpegVideoRenderer.
        var videoMethod = SpatialAudioProcessor.Renderers.class.getDeclaredMethod(
                "buildVideoRenderers",
                android.content.Context.class,
                int.class,
                androidx.media3.exoplayer.mediacodec.MediaCodecSelector.class,
                boolean.class,
                android.os.Handler.class,
                androidx.media3.exoplayer.video.VideoRendererEventListener.class,
                long.class,
                java.util.ArrayList.class);
        check(videoMethod.getDeclaringClass() == SpatialAudioProcessor.Renderers.class,
                "Renderers must override buildVideoRenderers to isolate video from FFmpeg extension");

        // When media3-ffmpeg-decoder is on the classpath, verify the exact reflective constructor
        // DefaultRenderersFactory invokes under EXTENSION_RENDERER_MODE_ON.
        try {
            Class<?> ffmpeg = Class.forName("androidx.media3.decoder.ffmpeg.FfmpegAudioRenderer");
            var ctor = ffmpeg.getConstructor(
                    android.os.Handler.class,
                    androidx.media3.exoplayer.audio.AudioRendererEventListener.class,
                    androidx.media3.exoplayer.audio.AudioSink.class);
            check(ctor != null, "FfmpegAudioRenderer reflective constructor missing");
        } catch (ClassNotFoundException ignored) {
            // Optional when running offline without the FFmpeg extension AAR on classpath.
        }
    }

    private static void hiResPcmAndFlacBypass() throws Exception {
        // 1. FLAC MediaCodec bypass policy: bypass C2SoftFlacDec when FFmpeg audio is available, never when unavailable.
        check(SpatialAudioProcessor.shouldBypassMediaCodecForMime("audio/flac", true),
                "FLAC must bypass system MediaCodec when FFmpeg audio is available");
        check(!SpatialAudioProcessor.shouldBypassMediaCodecForMime("audio/flac", false),
                "FLAC must NOT bypass MediaCodec when FFmpeg audio is unavailable");
        check(!SpatialAudioProcessor.shouldBypassMediaCodecForMime("audio/mp4a-latm", true),
                "AAC must remain on system MediaCodec");

        // 2. SyncDelayProcessor + SpatialAudioProcessor on 24-bit, 32-bit, and float PCM (2ch & 6ch).
        SpatialAudio.setMode(SpatialAudio.MODE_SPATIAL);
        SpatialAudio.setSyncDelayMs(0);
        var sync = new SpatialAudioProcessor.SyncDelayProcessor();
        var spatial = new SpatialAudioProcessor(SpatialAudio.CONTROL);

        // 24-bit stereo sine (signed LE 3-byte samples) -> SyncDelay promotes to PCM_FLOAT -> Spatial outputs 16-bit 2ch.
        AudioFormat f24 = new AudioFormat(48000, 2, C.ENCODING_PCM_24BIT);
        AudioFormat f24Sync = sync.configure(f24);
        check(f24Sync.encoding == C.ENCODING_PCM_FLOAT && f24Sync.channelCount == 2, "24-bit SyncDelay must emit PCM_FLOAT");
        AudioFormat f24Spatial = spatial.configure(f24Sync);
        check(f24Spatial.encoding == C.ENCODING_PCM_16BIT && f24Spatial.channelCount == 2, "Spatial must emit 16-bit stereo");
        sync.flush();
        spatial.flush();
        int frames = 1024;
        ByteBuffer in24 = buffer(frames * 2 * 3);
        for (int i = 0; i < frames; i++) {
            int s24 = (int) Math.round(4_000_000.0 * Math.sin(2.0 * Math.PI * 440.0 * i / 48000.0));
            for (int c = 0; c < 2; c++) {
                in24.put((byte) (s24 & 0xFF));
                in24.put((byte) ((s24 >> 8) & 0xFF));
                in24.put((byte) ((s24 >> 16) & 0xFF));
            }
        }
        in24.flip();
        sync.queueInput(in24);
        ByteBuffer mid24 = sync.getOutput();
        check(mid24.remaining() == frames * 2 * 4, "24-bit -> float byte length mismatch");
        spatial.queueInput(mid24);
        ByteBuffer out24 = spatial.getOutput();
        check(out24.remaining() == frames * 4, "24-bit spatial output length mismatch");
        int peak24 = 0;
        while (out24.hasRemaining()) peak24 = Math.max(peak24, Math.abs(out24.getShort()));
        check(peak24 > 8000 && peak24 < 32768, "24-bit spatial amplitude out of expected range: " + peak24);

        // Direct 24-bit & 32-bit & float into SpatialAudioProcessor (including 6ch 5.1 surround + off passthrough quantize).
        for (int enc : new int[]{C.ENCODING_PCM_24BIT, C.ENCODING_PCM_32BIT, C.ENCODING_PCM_FLOAT}) {
            int bps = SpatialAudioProcessor.bytesPerPcmSample(enc);
            AudioFormat f6 = new AudioFormat(48000, 6, enc);
            AudioFormat fOut = spatial.configure(f6);
            check(fOut.encoding == C.ENCODING_PCM_16BIT && fOut.channelCount == 2, "6ch enc=" + enc + " spatial format mismatch");
            spatial.flush();
            ByteBuffer in6 = buffer(512 * 6 * bps);
            for (int i = 0; i < 512; i++) {
                float val = 0.5f * (float) Math.sin(2.0 * Math.PI * 500.0 * i / 48000.0);
                for (int c = 0; c < 6; c++) {
                    float s = (c == SpatialDsp.CH_FC) ? val : 0f;
                    if (enc == C.ENCODING_PCM_24BIT) {
                        int q = Math.round(s * 8388607f);
                        in6.put((byte) (q & 0xFF)).put((byte) ((q >> 8) & 0xFF)).put((byte) ((q >> 16) & 0xFF));
                    } else if (enc == C.ENCODING_PCM_32BIT) {
                        int q = Math.round(s * 2147483647f);
                        in6.put((byte) (q & 0xFF)).put((byte) ((q >> 8) & 0xFF))
                           .put((byte) ((q >> 16) & 0xFF)).put((byte) ((q >> 24) & 0xFF));
                    } else {
                        in6.putFloat(s);
                    }
                }
            }
            in6.flip();
            spatial.queueInput(in6);
            ByteBuffer out6 = spatial.getOutput();
            check(out6.remaining() == 512 * 4, "6ch enc=" + enc + " output length mismatch");
            int peak = 0;
            while (out6.hasRemaining()) peak = Math.max(peak, Math.abs(out6.getShort()));
            check(peak > 4000, "6ch enc=" + enc + " spatial output silent: peak=" + peak);
        }

        // SyncDelayProcessor with non-zero delay on 24-bit PCM verifies ring delay path.
        SpatialAudio.setSyncDelayMs(20);
        sync.configure(new AudioFormat(48000, 2, C.ENCODING_PCM_24BIT));
        sync.flush();
        int delayFrames = Math.round(20 * 48);
        ByteBuffer pulse24 = buffer((delayFrames + 4) * 2 * 3);
        int p24 = 4_194_304; // +0.5
        pulse24.put(0, (byte) (p24 & 0xFF)).put(1, (byte) ((p24 >> 8) & 0xFF)).put(2, (byte) ((p24 >> 16) & 0xFF));
        sync.queueInput(pulse24);
        ByteBuffer delayedOut = sync.getOutput();
        check(Math.abs(delayedOut.getFloat(delayFrames * 2 * 4) - 0.5f) < 0.001f, "24-bit delayed pulse missing at expected frame");
        SpatialAudio.setSyncDelayMs(0);
        sync.reset();
        spatial.reset();
    }

    public static void main(String[] args) throws Exception {
        check(!SpatialAudioProcessor.usableTimestamp(-1, 0xffff_fff0L, 50, 48000), "initial underflow");
        check(SpatialAudioProcessor.usableTimestamp(-1, 229, 256, 48000), "new audio track");
        check(!SpatialAudioProcessor.usableTimestamp(229, 164, 0, 48000), "small regression");
        check(!SpatialAudioProcessor.usableTimestamp(229, 0xffff_fff0L, 0, 48000), "old clock on resume");
        check(SpatialAudioProcessor.usableTimestamp(229, 229, 0, 48000), "paused clock");
        check(SpatialAudioProcessor.usableTimestamp(229, 25798, 0, 48000), "next valid poll");
        check(SpatialAudioProcessor.usableTimestamp(0xffff_fff0L, 180, 0, 48000), "real clock wrap");
        tracks();
        anchored(-1);
        anchored(1);
        surroundAnchored();
        sync(false, 1);
        sync(true, 1.5f);
        syncDynamicGlitchFree(false);
        syncDynamicGlitchFree(true);
        chainOrder();
        renderersExtensionPolicy();
        hiResPcmAndFlacBypass();
        dv5FallbackToHevcRenderer();
        System.out.println("PASS Media3 PCM track changes, 5.1/7.1 surround binaural routing, sync delay, FFmpeg fallback policy, DV5 HEVC fallback, and Sonic-before-Spatial chain");
    }

    static void dv5FallbackToHevcRenderer() throws Exception {
        var hevcInfo = androidx.media3.exoplayer.mediacodec.MediaCodecInfo.newInstance(
            "c2.qti.hevc.decoder",
            androidx.media3.common.MimeTypes.VIDEO_H265,
            androidx.media3.common.MimeTypes.VIDEO_H265,
            null,
            true,
            false,
            false,
            false,
            false);
        var dvInfo = androidx.media3.exoplayer.mediacodec.MediaCodecInfo.newInstance(
            "c2.qti.dv.decoder",
            androidx.media3.common.MimeTypes.VIDEO_DOLBY_VISION,
            androidx.media3.common.MimeTypes.VIDEO_DOLBY_VISION,
            null,
            true,
            false,
            false,
            false,
            false);

        var hevcOnlySelector = (androidx.media3.exoplayer.mediacodec.MediaCodecSelector) (mime, secure, tunneled) ->
            androidx.media3.common.MimeTypes.VIDEO_H265.equals(mime)
                ? java.util.Collections.singletonList(hevcInfo)
                : java.util.Collections.emptyList();
        var dvAndHevcSelector = (androidx.media3.exoplayer.mediacodec.MediaCodecSelector) (mime, secure, tunneled) -> {
            if (androidx.media3.common.MimeTypes.VIDEO_DOLBY_VISION.equals(mime))
                return java.util.Collections.singletonList(dvInfo);
            if (androidx.media3.common.MimeTypes.VIDEO_H265.equals(mime))
                return java.util.Collections.singletonList(hevcInfo);
            return java.util.Collections.emptyList();
        };

        var dv5Fmt = new androidx.media3.common.Format.Builder()
            .setSampleMimeType(androidx.media3.common.MimeTypes.VIDEO_DOLBY_VISION)
            .setCodecs("dvhe.05.06")
            .setWidth(1920)
            .setHeight(1080)
            .build();
        var dv7Fmt = new androidx.media3.common.Format.Builder()
            .setSampleMimeType(androidx.media3.common.MimeTypes.VIDEO_DOLBY_VISION)
            .setCodecs("dvhe.07.06")
            .setWidth(1920)
            .setHeight(1080)
            .build();

        check(SpatialAudioProcessor.Renderers.Dv5AwareVideoRenderer.isDv5Format(dv5Fmt), "dvhe.05 should be DV5");
        check(!SpatialAudioProcessor.Renderers.Dv5AwareVideoRenderer.isDv5Format(dv7Fmt), "dvhe.07 must not be DV5");
        var probe = SpatialAudioProcessor.Renderers.Dv5AwareVideoRenderer.toHevcProbeFormat(dv5Fmt);
        check(androidx.media3.common.MimeTypes.VIDEO_H265.equals(probe.sampleMimeType), "probe MIME must be video/hevc");
        check(probe.codecs == null, "probe codecs must be null so MediaFormat does not set DV profile");

        check(androidx.media3.exoplayer.mediacodec.MediaCodecUtil.getAlternativeCodecMimeType(dv5Fmt) == null,
            "expected Media3 1.8.1 to exclude DV5 from getAlternativeCodecMimeType");

        int unsupportedCaps = androidx.media3.exoplayer.RendererCapabilities.create(C.FORMAT_UNSUPPORTED_SUBTYPE);
        int handledCaps = androidx.media3.exoplayer.RendererCapabilities.create(C.FORMAT_HANDLED);
        // When PICO static DV5 restore is disabled (default), HEVC fallback must stay OFF so raw ICtCp is never rendered.
        SpatialAudioProcessor.Renderers.picoDv5StaticRestoreAllowed = false;
        check(!SpatialAudioProcessor.Renderers.Dv5AwareVideoRenderer.isDv5HevcFallbackAllowed(true),
            "PICO DV5 HEVC fallback must be disabled when picoDv5StaticRestoreAllowed=false");
        check(!SpatialAudioProcessor.Renderers.Dv5AwareVideoRenderer.shouldRetrySupportWithHevc(unsupportedCaps, dv5Fmt, false),
            "DV5 must not retry with HEVC when static restore gate is false");
        var blockedList = SpatialAudioProcessor.Renderers.Dv5AwareVideoRenderer.resolveDv5DecoderInfos(
            hevcOnlySelector, dv5Fmt, false, java.util.Collections.emptyList(), false);
        check(blockedList.isEmpty(), "DV5 without DV decoder must NOT fall back to HEVC when static restore is disabled");

        // When enabled (or non-PICO), HEVC fallback activates cleanly while keeping native DV decoder first.
        SpatialAudioProcessor.Renderers.picoDv5StaticRestoreAllowed = true;
        check(SpatialAudioProcessor.Renderers.Dv5AwareVideoRenderer.isDv5HevcFallbackAllowed(true),
            "PICO DV5 HEVC fallback must activate when picoDv5StaticRestoreAllowed=true");
        check(SpatialAudioProcessor.Renderers.Dv5AwareVideoRenderer.shouldRetrySupportWithHevc(unsupportedCaps, dv5Fmt, true),
            "DV5 with FORMAT_UNSUPPORTED_SUBTYPE must retry support with HEVC probe when enabled");
        check(!SpatialAudioProcessor.Renderers.Dv5AwareVideoRenderer.shouldRetrySupportWithHevc(handledCaps, dv5Fmt, true),
            "DV5 already FORMAT_HANDLED by native DV decoder should not override support");
        check(!SpatialAudioProcessor.Renderers.Dv5AwareVideoRenderer.shouldRetrySupportWithHevc(unsupportedCaps, dv7Fmt, true),
            "DV7 must remain unaffected by DV5 HEVC fallback");

        var hevcList = SpatialAudioProcessor.Renderers.Dv5AwareVideoRenderer.resolveDv5DecoderInfos(
            hevcOnlySelector, dv5Fmt, false, java.util.Collections.emptyList(), true);
        check(hevcList.size() == 1 && "c2.qti.hevc.decoder".equals(hevcList.get(0).name),
            "DV5 without DV decoder must resolve HEVC decoder fallback");

        var dv7List = SpatialAudioProcessor.Renderers.Dv5AwareVideoRenderer.resolveDv5DecoderInfos(
            hevcOnlySelector, dv7Fmt, false, java.util.Collections.emptyList(), true);
        check(dv7List.isEmpty(), "DV7 must not gain DV5 HEVC fallback");

        var bothList = SpatialAudioProcessor.Renderers.Dv5AwareVideoRenderer.resolveDv5DecoderInfos(
            dvAndHevcSelector, dv5Fmt, false, java.util.Collections.singletonList(dvInfo), true);
        check(bothList.size() == 2
                && "c2.qti.dv.decoder".equals(bothList.get(0).name)
                && "c2.qti.hevc.decoder".equals(bothList.get(1).name),
            "DV5 with DV decoder must prefer DV first and append HEVC fallback");
        SpatialAudioProcessor.Renderers.picoDv5StaticRestoreAllowed = false;

        var hevcInputFmt = SpatialAudioProcessor.Renderers.Dv5AwareVideoRenderer.effectiveMediaFormatInput(
            dv5Fmt, androidx.media3.common.MimeTypes.VIDEO_H265);
        check(androidx.media3.common.MimeTypes.VIDEO_H265.equals(hevcInputFmt.sampleMimeType) && hevcInputFmt.codecs == null,
            "HEVC codec configuration must strip DV5 MIME/profile while keeping DV5 inputFormat untouched");
        var dvInputFmt = SpatialAudioProcessor.Renderers.Dv5AwareVideoRenderer.effectiveMediaFormatInput(
            dv5Fmt, androidx.media3.common.MimeTypes.VIDEO_DOLBY_VISION);
        check(dvInputFmt == dv5Fmt, "Native DV codec configuration must keep original DV5 Format");
    }
}
