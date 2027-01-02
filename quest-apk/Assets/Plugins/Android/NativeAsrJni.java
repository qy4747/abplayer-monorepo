package com.abplayer.xr;

import android.content.Context;
import android.content.SharedPreferences;
import android.security.keystore.KeyGenParameterSpec;
import android.security.keystore.KeyPermanentlyInvalidatedException;
import android.security.keystore.KeyProperties;
import android.util.Base64;
import android.util.Log;
import java.nio.charset.StandardCharsets;
import java.security.Key;
import java.security.KeyStore;
import java.util.ArrayList;
import java.util.List;
import javax.crypto.AEADBadTagException;
import javax.crypto.BadPaddingException;
import javax.crypto.Cipher;
import javax.crypto.KeyGenerator;
import javax.crypto.SecretKey;
import javax.crypto.spec.GCMParameterSpec;

/**
 * JNI bridge &amp; pluggable backend abstraction for ABPlayer's on-device offline ASR engine
 * (libabplayer_asr.so).
 *
 * Isolates native symbol loading so missing runtime shared libraries or desktop JVM unit tests
 * degrade cleanly without throwing UnsatisfiedLinkError.
 */
public final class NativeAsrJni {
    private static final String TAG = "ABPlayerAsrJni";

    public static final int ENGINE_SENSEVOICE = 0;
    public static final int ENGINE_MOONSHINE = 1;

    public static final class RecognitionOutcome {
        public final boolean ok;
        public final boolean cancelled;
        public final boolean runtimeMissing;
        public final String language;
        public final String text;
        public final String error;

        public RecognitionOutcome(boolean ok, boolean cancelled, boolean runtimeMissing,
                                  String language, String text, String error) {
            this.ok = ok;
            this.cancelled = cancelled;
            this.runtimeMissing = runtimeMissing;
            this.language = language != null ? language : "";
            this.text = text != null ? text : "";
            this.error = error != null ? error : "";
        }

        public static RecognitionOutcome success(String language, String text) {
            return new RecognitionOutcome(true, false, false, language, text, "");
        }

        public static RecognitionOutcome cancelled() {
            return new RecognitionOutcome(false, true, false, "", "", "cancelled");
        }

        public static RecognitionOutcome runtimeUnavailable(String detail) {
            return new RecognitionOutcome(false, false, true, "", "", detail);
        }

        public static RecognitionOutcome failure(String detail) {
            return new RecognitionOutcome(false, false, false, "", "", detail);
        }
    }

    public interface Backend {
        long createEngine(int engineKind, String modelDir, String languageHint, int numThreads);
        void destroyEngine(long handle);
        void cancelGeneration(long handle, int newGeneration);
        long[] segmentPcm16(long handle, short[] pcm16, int sampleCount, long streamStartMs, boolean flushEos);
        RecognitionOutcome recognizeUtterance(long handle, short[] pcm16, int sampleCount, int generation);
        String getBackendStatus(long handle);
        boolean isRuntimeAvailable();
        default boolean isEngineReady(long handle) {
            return handle != 0L && isRuntimeAvailable();
        }
    }

    private static final boolean NATIVE_LOADED;
    private static final String NATIVE_LOAD_ERROR;
    private static volatile Backend testBackendOverride;

    static {
        boolean loaded = false;
        String err = "";
        try {
            System.loadLibrary("abplayer_asr");
            loaded = true;
        } catch (Throwable t) {
            err = t.getMessage() != null ? t.getMessage() : t.getClass().getSimpleName();
            try { Log.i(TAG, "libabplayer_asr.so not loaded (" + err + "); using Java fallback VAD"); }
            catch (Throwable ignored) {}
        }
        NATIVE_LOADED = loaded;
        NATIVE_LOAD_ERROR = err;
    }

    private NativeAsrJni() {}

    public static boolean isNativeLoaded() {
        return NATIVE_LOADED;
    }

    public static String getNativeLoadError() {
        return NATIVE_LOAD_ERROR;
    }

    static void setTestBackendOverride(Backend backend) {
        testBackendOverride = backend;
    }

    static Backend resolveBackend() {
        Backend override = testBackendOverride;
        if (override != null) return override;
        return NATIVE_LOADED ? JNI_BACKEND : FALLBACK_BACKEND;
    }

    // Native JNI declarations matching Tools/AsrEngine/NativeAsrEngine.cpp.
    private static native long nativeCreateEngine(int engineKind, String modelDir, String languageHint, int numThreads);
    private static native void nativeDestroyEngine(long handle);
    private static native void nativeCancelGeneration(long handle, int newGeneration);
    private static native long[] nativeSegmentPcm16(long handle, short[] pcm16, int sampleCount, long streamStartMs, boolean flushEos);
    private static native String nativeRecognizeUtterance(long handle, short[] pcm16, int sampleCount, int generation);
    private static native String nativeGetBackendStatus(long handle);
    private static native boolean nativeIsRuntimeAvailable();
    private static native boolean nativeIsEngineReady(long handle);

    private static final Backend JNI_BACKEND = new Backend() {
        @Override
        public long createEngine(int engineKind, String modelDir, String languageHint, int numThreads) {
            return nativeCreateEngine(engineKind, modelDir != null ? modelDir : "",
                languageHint != null ? languageHint : "auto", numThreads);
        }

        @Override
        public void destroyEngine(long handle) {
            if (handle != 0L) nativeDestroyEngine(handle);
        }

        @Override
        public void cancelGeneration(long handle, int newGeneration) {
            if (handle != 0L) nativeCancelGeneration(handle, newGeneration);
        }

        @Override
        public long[] segmentPcm16(long handle, short[] pcm16, int sampleCount, long streamStartMs, boolean flushEos) {
            if (handle == 0L || pcm16 == null || sampleCount <= 0) return new long[0];
            long[] bounds = nativeSegmentPcm16(handle, pcm16, sampleCount, streamStartMs, flushEos);
            return bounds != null ? bounds : new long[0];
        }

        @Override
        public RecognitionOutcome recognizeUtterance(long handle, short[] pcm16, int sampleCount, int generation) {
            if (handle == 0L || pcm16 == null || sampleCount <= 0) {
                return RecognitionOutcome.failure("invalid_args");
            }
            String raw = nativeRecognizeUtterance(handle, pcm16, sampleCount, generation);
            return parseNativeOutcome(raw);
        }

        @Override
        public String getBackendStatus(long handle) {
            if (handle == 0L) return "uninitialized";
            String s = nativeGetBackendStatus(handle);
            return s != null ? s : "unknown";
        }

        @Override
        public boolean isRuntimeAvailable() {
            return nativeIsRuntimeAvailable();
        }

        @Override
        public boolean isEngineReady(long handle) {
            return handle != 0L && nativeIsEngineReady(handle);
        }
    };

    private static final Backend FALLBACK_BACKEND = new Backend() {
        @Override
        public long createEngine(int engineKind, String modelDir, String languageHint, int numThreads) {
            return 1L;
        }

        @Override
        public void destroyEngine(long handle) {}

        @Override
        public void cancelGeneration(long handle, int newGeneration) {}

        @Override
        public long[] segmentPcm16(long handle, short[] pcm16, int sampleCount, long streamStartMs, boolean flushEos) {
            return segmentPcm16Java(pcm16, sampleCount, streamStartMs, flushEos);
        }

        @Override
        public RecognitionOutcome recognizeUtterance(long handle, short[] pcm16, int sampleCount, int generation) {
            return RecognitionOutcome.runtimeUnavailable("native_asr_runtime_missing");
        }

        @Override
        public String getBackendStatus(long handle) {
            return "java_vad_runtime_missing";
        }

        @Override
        public boolean isRuntimeAvailable() {
            return false;
        }

        @Override
        public boolean isEngineReady(long handle) {
            return false;
        }
    };

    static String stripLangTagBrackets(String rawLang) {
        if (rawLang == null || rawLang.isEmpty()) return "";
        String s = rawLang.trim();
        int open = s.indexOf("<|");
        if (open >= 0) {
            int close = s.indexOf("|>", open + 2);
            if (close > open + 2) {
                s = s.substring(open + 2, close).trim();
            }
        }
        StringBuilder clean = new StringBuilder(s.length());
        for (int i = 0; i < s.length(); i++) {
            char ch = s.charAt(i);
            if (ch == '|' || ch == '<' || ch == '>' || ch == '\r' || ch == '\n') continue;
            clean.append(ch);
        }
        return clean.toString().trim();
    }

    static RecognitionOutcome parseNativeOutcome(String raw) {
        if (raw == null || raw.isEmpty()) {
            return RecognitionOutcome.failure("empty_native_response");
        }
        if (raw.startsWith("OK|")) {
            // SenseVoice lang tags can contain embedded pipes (e.g. "OK|<|en|>|Welcome...").
            // Skip balanced "<|...|>" tokens before finding the delimiter '|' separating lang and text.
            int pos = 3;
            while (pos + 1 < raw.length() && raw.charAt(pos) == '<' && raw.charAt(pos + 1) == '|') {
                int close = raw.indexOf("|>", pos + 2);
                if (close < 0) break;
                pos = close + 2;
            }
            int sep = raw.indexOf('|', pos);
            if (sep < 0) return RecognitionOutcome.success("", raw.substring(3));
            return RecognitionOutcome.success(stripLangTagBrackets(raw.substring(3, sep)), raw.substring(sep + 1));
        }
        if (raw.startsWith("CANCELLED")) {
            return RecognitionOutcome.cancelled();
        }
        if (raw.startsWith("RUNTIME_MISSING|")) {
            return RecognitionOutcome.runtimeUnavailable(raw.substring("RUNTIME_MISSING|".length()));
        }
        if (raw.startsWith("ERR|")) {
            return RecognitionOutcome.failure(raw.substring(4));
        }
        return RecognitionOutcome.failure(raw);
    }

    /**
     * Pure Java fallback adaptive-energy VAD matching OfflineAsrRules.SegmentSpeechFrames and
     * NativeAsrEngine.cpp so JVM tests and fallback paths share identical boundary semantics.
     */
    static long[] segmentPcm16Java(short[] pcm16, int sampleCount, long streamStartMs, boolean flushEos) {
        if (pcm16 == null || sampleCount <= 0) return new long[0];
        final int frameSamples = 320; // 20ms @ 16kHz
        final int frameMs = 20;
        final float minThresh = 0.014f;
        final float floorMult = 2.6f;
        final float emaAlpha = 0.05f;
        final int onsetFrames = 5;       // 100ms
        final int minSpeechFrames = 15;  // 300ms
        final int endSilenceFrames = 21; // 420ms
        final int maxUtteranceFrames = 500; // 10000ms
        final long preRollMs = 180L;
        final long postRollMs = 120L;

        int numFrames = sampleCount / frameSamples;
        if (numFrames <= 0) return new long[0];
        float[] rmsLevels = new float[numFrames];
        for (int f = 0; f < numFrames; f++) {
            double sumSq = 0.0;
            int off = f * frameSamples;
            for (int s = 0; s < frameSamples; s++) {
                float v = pcm16[off + s] / 32768.0f;
                sumSq += v * v;
            }
            rmsLevels[f] = (float) Math.sqrt(sumSq / frameSamples);
        }

        long baseMs = Math.max(0L, streamStartMs);
        float noiseFloor = minThresh * 0.35f;
        boolean inSpeech = false;
        int speechStart = 0;
        int lastSpeech = 0;
        int onsetRun = 0;
        int silenceRun = 0;
        List<Long> bounds = new ArrayList<>();

        for (int i = 0; i < numFrames; i++) {
            float rms = rmsLevels[i];
            float thresh = Math.max(minThresh, noiseFloor * floorMult);
            boolean voice = rms >= thresh;
            if (!inSpeech) {
                if (voice) {
                    if (onsetRun == 0) speechStart = i;
                    onsetRun++;
                    if (onsetRun >= onsetFrames) {
                        inSpeech = true;
                        lastSpeech = i;
                        silenceRun = 0;
                    }
                } else {
                    onsetRun = 0;
                    noiseFloor = noiseFloor * (1f - emaAlpha) + rms * emaAlpha;
                }
            } else {
                if (voice) {
                    lastSpeech = i;
                    silenceRun = 0;
                } else {
                    silenceRun++;
                }

                int span = i - speechStart + 1;
                if (silenceRun >= endSilenceFrames) {
                    if (lastSpeech - speechStart + 1 >= minSpeechFrames) {
                        long sMs = Math.max(baseMs, baseMs + (long) speechStart * frameMs - preRollMs);
                        long eMs = baseMs + (long) (lastSpeech + 1) * frameMs + postRollMs;
                        bounds.add(sMs);
                        bounds.add(eMs);
                    }
                    inSpeech = false;
                    onsetRun = 0;
                    silenceRun = 0;
                } else if (span >= maxUtteranceFrames) {
                    int searchFrom = Math.max(speechStart + minSpeechFrames, i - maxUtteranceFrames / 4);
                    int split = i;
                    float minE = Float.MAX_VALUE;
                    for (int k = searchFrom; k <= i; k++) {
                        if (rmsLevels[k] < minE) {
                            minE = rmsLevels[k];
                            split = k;
                        }
                    }
                    long sMs = Math.max(baseMs, baseMs + (long) speechStart * frameMs - preRollMs);
                    long eMs = baseMs + (long) (split + 1) * frameMs;
                    if (eMs > sMs) {
                        bounds.add(sMs);
                        bounds.add(eMs);
                    }
                    speechStart = split + 1;
                    lastSpeech = Math.max(speechStart, i);
                    silenceRun = 0;
                    if (speechStart > i) {
                        inSpeech = false;
                        onsetRun = 0;
                    }
                }
            }
        }

        if (flushEos && inSpeech && (lastSpeech - speechStart + 1 >= minSpeechFrames)) {
            long sMs = Math.max(baseMs, baseMs + (long) speechStart * frameMs - preRollMs);
            long eMs = baseMs + (long) (lastSpeech + 1) * frameMs + postRollMs;
            bounds.add(sMs);
            bounds.add(eMs);
        }

        long[] out = new long[bounds.size()];
        for (int i = 0; i < bounds.size(); i++) out[i] = bounds.get(i);
        return out;
    }

    // ==================== Android KeyStore AES-256-GCM Translator Secret Storage ====================

    private static final String KEYSTORE_PROVIDER = "AndroidKeyStore";
    private static final String TRANSLATOR_KEY_ALIAS = "abplayer_asr_translator_aes_v1";
    private static final String TRANSLATOR_PREFS = "ABPlayerAsrTranslatorSecrets";
    private static final String TRANSLATOR_PREF_KEY = "origin_bound_key_gcm";
    private static final int GCM_IV_LEN = 12;
    private static final int GCM_TAG_BITS = 128;
    private static final Object TRANSLATOR_KEY_LOCK = new Object();

    public static boolean saveTranslatorSecret(Context context, String origin, String apiKey) {
        if (context == null) return false;
        String cleanOrigin = origin != null ? origin.trim() : "";
        String cleanKey = apiKey != null ? apiKey.trim() : "";
        if (cleanOrigin.isEmpty() || cleanKey.isEmpty()) {
            return clearTranslatorSecret(context);
        }
        try {
            SecretKey key = getOrCreateTranslatorKey();
            Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
            cipher.init(Cipher.ENCRYPT_MODE, key);
            byte[] iv = cipher.getIV();
            byte[] plain = (cleanOrigin + "\n" + cleanKey).getBytes(StandardCharsets.UTF_8);
            byte[] ct = cipher.doFinal(plain);
            byte[] packed = new byte[iv.length + ct.length];
            System.arraycopy(iv, 0, packed, 0, iv.length);
            System.arraycopy(ct, 0, packed, iv.length, ct.length);
            String encoded = Base64.encodeToString(packed, Base64.NO_WRAP);
            SharedPreferences prefs = context.getApplicationContext()
                .getSharedPreferences(TRANSLATOR_PREFS, Context.MODE_PRIVATE);
            return prefs.edit().putString(TRANSLATOR_PREF_KEY, encoded).commit();
        } catch (Throwable ex) {
            try { Log.w(TAG, "saveTranslatorSecret failed: " + ex.getClass().getSimpleName()); }
            catch (Throwable ignored) {}
            return false;
        }
    }

    public static String loadTranslatorSecret(Context context, String expectedOrigin) {
        if (context == null || expectedOrigin == null || expectedOrigin.trim().isEmpty()) return "";
        String wantOrigin = expectedOrigin.trim();
        SharedPreferences prefs = context.getApplicationContext()
            .getSharedPreferences(TRANSLATOR_PREFS, Context.MODE_PRIVATE);
        String encoded = prefs.getString(TRANSLATOR_PREF_KEY, "");
        if (encoded == null || encoded.isEmpty()) return "";
        try {
            byte[] packed = Base64.decode(encoded, Base64.NO_WRAP);
            if (packed.length <= GCM_IV_LEN) {
                clearTranslatorSecret(context);
                return "";
            }
            SecretKey key = loadExistingTranslatorKey();
            if (key == null) return "";
            Cipher cipher = Cipher.getInstance("AES/GCM/NoPadding");
            cipher.init(Cipher.DECRYPT_MODE, key, new GCMParameterSpec(GCM_TAG_BITS, packed, 0, GCM_IV_LEN));
            byte[] plain = cipher.doFinal(packed, GCM_IV_LEN, packed.length - GCM_IV_LEN);
            String text = new String(plain, StandardCharsets.UTF_8);
            int nl = text.indexOf('\n');
            if (nl <= 0 || nl + 1 >= text.length()) return "";
            String savedOrigin = text.substring(0, nl).trim();
            String savedKey = text.substring(nl + 1).trim();
            return savedOrigin.equalsIgnoreCase(wantOrigin) ? savedKey : "";
        } catch (Throwable ex) {
            for (Throwable cur = ex; cur != null; cur = cur.getCause()) {
                if (cur instanceof KeyPermanentlyInvalidatedException
                        || cur instanceof AEADBadTagException
                        || cur instanceof BadPaddingException) {
                    clearTranslatorSecret(context);
                    deleteTranslatorKey();
                    break;
                }
            }
            try { Log.w(TAG, "loadTranslatorSecret failed: " + ex.getClass().getSimpleName()); }
            catch (Throwable ignored) {}
            return "";
        }
    }

    public static boolean clearTranslatorSecret(Context context) {
        if (context == null) return false;
        SharedPreferences prefs = context.getApplicationContext()
            .getSharedPreferences(TRANSLATOR_PREFS, Context.MODE_PRIVATE);
        return prefs.edit().remove(TRANSLATOR_PREF_KEY).commit();
    }

    private static SecretKey getOrCreateTranslatorKey() throws Exception {
        synchronized (TRANSLATOR_KEY_LOCK) {
            SecretKey existing = loadExistingTranslatorKey();
            if (existing != null) return existing;
            KeyGenerator gen = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, KEYSTORE_PROVIDER);
            KeyGenParameterSpec spec = new KeyGenParameterSpec.Builder(
                    TRANSLATOR_KEY_ALIAS,
                    KeyProperties.PURPOSE_ENCRYPT | KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setKeySize(256)
                .build();
            gen.init(spec);
            return gen.generateKey();
        }
    }

    private static SecretKey loadExistingTranslatorKey() throws Exception {
        synchronized (TRANSLATOR_KEY_LOCK) {
            KeyStore ks = KeyStore.getInstance(KEYSTORE_PROVIDER);
            ks.load(null);
            Key key = ks.getKey(TRANSLATOR_KEY_ALIAS, null);
            return key instanceof SecretKey ? (SecretKey) key : null;
        }
    }

    private static void deleteTranslatorKey() {
        synchronized (TRANSLATOR_KEY_LOCK) {
            try {
                KeyStore ks = KeyStore.getInstance(KEYSTORE_PROVIDER);
                ks.load(null);
                if (ks.containsAlias(TRANSLATOR_KEY_ALIAS)) ks.deleteEntry(TRANSLATOR_KEY_ALIAS);
            } catch (Throwable ignored) {}
        }
    }
}
