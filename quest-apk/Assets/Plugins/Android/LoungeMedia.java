package com.abplayer.xr;

import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.net.Uri;
import android.os.Handler;
import android.os.Looper;
import android.util.Log;
import androidx.media3.common.C;
import androidx.media3.common.MediaItem;
import androidx.media3.common.PlaybackException;
import androidx.media3.common.Player;
import androidx.media3.datasource.DefaultDataSource;
import androidx.media3.datasource.HttpDataSource;
import androidx.media3.datasource.okhttp.OkHttpDataSource;
import androidx.media3.exoplayer.ExoPlayer;
import androidx.media3.exoplayer.source.DefaultMediaSourceFactory;
import com.unity3d.player.UnityPlayer;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.nio.ByteBuffer;
import java.util.Map;
import okhttp3.OkHttpClient;

/** Audio on the Android main looper. No VideoOutput, Surface, or video decoder slot. */
public final class LoungeMedia {
    private static final String TAG = "LoungeMedia";
    private static final Handler MAIN = new Handler(Looper.getMainLooper());
    private static final OkHttpClient HTTP = new OkHttpClient();
    private static final MusicSpectrumTap SPECTRUM = new MusicSpectrumTap();
    private static ExoPlayer player;
    private static LoungeHttp playbackHttp;
    private static volatile int state;
    private static volatile long position, duration, positionNs;
    private static volatile int generation;
    private static volatile String lastError = "";
    private static volatile float volume = 1.0f;

    private LoungeMedia() {}

    private static final Runnable sample = new Runnable() {
        @Override public void run() {
            if (player == null) return;
            position = Math.max(0, player.getCurrentPosition());
            positionNs = System.nanoTime();
            duration = Math.max(0, player.getDuration());
            if (state != -1) {
                state = player.getPlaybackState() == Player.STATE_ENDED ? 4 :
                    player.isPlaying() ? 2 : player.getPlayWhenReady() ? 1 : 3;
            }
            MAIN.postDelayed(this, 20);
        }
    };

    private static void release() {
        MAIN.removeCallbacks(sample);
        if (playbackHttp != null) { playbackHttp.close(); playbackHttp = null; }
        SPECTRUM.flush();
        MusicScoreScanner.setActivePlaybackPath("");
        if (player != null) { player.release(); player = null; }
    }

    public static int prepareScore(String cacheKey, String url, String mime, String headerJson, boolean prefetch,
                                   String[] biliUrls, boolean rangeCompat) {
        android.app.Activity act = UnityPlayer.currentActivity;
        if (act == null) return 0;
        return MusicScoreScanner.prepare(act.getApplicationContext(), cacheKey, url, mime, headerJson, prefetch,
            biliUrls, rangeCompat);
    }

    public static int getScoreState(int jobId) { return MusicScoreScanner.state(jobId); }
    public static float getScoreProgress(int jobId) { return MusicScoreScanner.progress(jobId); }
    public static String getScorePlaybackUrl(int jobId) { return MusicScoreScanner.playbackUrl(jobId); }
    public static byte[] getScoreBytes(int jobId) { return MusicScoreScanner.scoreBytes(jobId); }
    public static String getScoreError(int jobId) { return MusicScoreScanner.error(jobId); }
    public static void cancelScore(int jobId) { MusicScoreScanner.cancel(jobId); }
    public static void cancelScorePrefetches() { MusicScoreScanner.cancelPrefetches(); }
    public static void cancelScorePrefetchesExcept(String keepCacheKey) { MusicScoreScanner.cancelPrefetchesExcept(keepCacheKey); }

    public static void play(String url, String mime, String headerJson, long startMs,
                            String[] biliUrls, boolean rangeCompat) {
        final int request = ++generation;
        final Map<String, String> headers = ExternalLaunchParser.parseHeadersJson(headerJson);
        final String origin = ExternalLaunchParser.extractOrigin(url);
        MAIN.post(() -> {
            if (request != generation) return;
            release();
            if (origin.isEmpty() && url != null) MusicScoreScanner.setActivePlaybackPath(url);
            position = duration = 0;
            lastError = "";
            state = 1;
            try {
                android.content.Context context = UnityPlayer.currentActivity.getApplicationContext();
                playbackHttp = new LoungeHttp(HTTP, url, headers, biliUrls, rangeCompat);
                DefaultMediaSourceFactory sources = new DefaultMediaSourceFactory(
                    origin.isEmpty() ? new DefaultDataSource.Factory(context) : new OkHttpDataSource.Factory(playbackHttp.client));
                Uri mediaUri = origin.isEmpty()
                    ? (url != null && (url.startsWith("content://") || url.startsWith("file://"))
                        ? Uri.parse(url)
                        : Uri.fromFile(new File(url)))
                    : Uri.parse(url);
                MediaItem.Builder item = new MediaItem.Builder().setUri(mediaUri);
                if (mime != null && !mime.isEmpty()) item.setMimeType(mime);
                SpatialAudio.setSyncSpeed(1f);
                SpatialAudio.setSyncDelayMs(0);
                player = new ExoPlayer.Builder(context)
                    .setRenderersFactory(SpatialAudio.renderersFactory(context, null, SPECTRUM)).build();
                player.setTrackSelectionParameters(player.getTrackSelectionParameters().buildUpon()
                    .setTrackTypeDisabled(C.TRACK_TYPE_VIDEO, true)
                    .setTrackTypeDisabled(C.TRACK_TYPE_TEXT, true).build());
                player.addListener(new Player.Listener() {
                    @Override public void onPlayerError(PlaybackException error) {
                        if (request != generation) return;
                        String detail = describeError(error);
                        lastError = detail;
                        Log.w(TAG, "Audio playback failed (" + detail + "): " + error.getMessage(), error);
                        state = -1;
                    }
                });
                player.setMediaSource(sources.createMediaSource(item.build()), Math.max(0, startMs));
                player.setVolume(volume);
                player.prepare();
                player.play();
                sample.run();
            } catch (RuntimeException ex) {
                Log.w(TAG, "Audio startup failed: " + ex.getMessage(), ex);
                lastError = ex.getClass().getSimpleName() + (ex.getMessage() != null ? ": " + ex.getMessage() : "");
                release();
                state = -1;
            }
        });
    }

    private static String describeError(PlaybackException error) {
        if (error == null) return "未知错误";
        Throwable cause = error.getCause();
        while (cause != null) {
            if (cause instanceof HttpDataSource.InvalidResponseCodeException httpErr) {
                return "HTTP " + httpErr.responseCode;
            }
            cause = cause.getCause();
        }
        String codeName = error.getErrorCodeName();
        return codeName != null && !codeName.isEmpty() ? codeName : ("错误码 " + error.errorCode);
    }

    public static void pause(boolean pause) { MAIN.post(() -> { if (player != null) player.setPlayWhenReady(!pause); }); }
    public static void seek(long ms) { MAIN.post(() -> { if (player != null) player.seekTo(Math.max(0, ms)); }); }
    public static void setVolume(float vol) {
        final float clamped = Math.max(0f, Math.min(1f, Float.isFinite(vol) ? vol : 1f));
        volume = clamped;
        MAIN.post(() -> { if (player != null) player.setVolume(clamped); });
    }
    public static void stop() {
        ++generation;
        MAIN.post(() -> { release(); state = 0; position = duration = 0; lastError = ""; });
    }
    public static long[] status() {
        long pos = position;
        long dur = duration;
        int st = state;
        long ts = positionNs;
        if (st == 2 && ts > 0L) {
            long deltaMs = (System.nanoTime() - ts) / 1_000_000L;
            if (deltaMs > 0L && deltaMs < 150L) {
                pos += deltaMs;
                if (dur > 0L && pos > dur) pos = dur;
            }
        }
        return new long[] { st, pos, dur };
    }
    public static float[] spectrum() { return SPECTRUM.poll(System.nanoTime()); }
    public static String lastError() { return lastError != null ? lastError : ""; }

    // Run on the file worker, before LoadImage can allocate a too-large GPU texture.
    public static byte[] prepareImage(byte[] src, int maxEdge) {
        BitmapFactory.Options opts = new BitmapFactory.Options();
        opts.inJustDecodeBounds = true;
        BitmapFactory.decodeByteArray(src, 0, src.length, opts);
        if (opts.outWidth <= 0 || opts.outHeight <= 0) return null;
        int side = Math.max(opts.outWidth, opts.outHeight);
        if (side <= maxEdge && ("image/jpeg".equals(opts.outMimeType) || "image/png".equals(opts.outMimeType)))
            return src;
        if (!"image/webp".equals(opts.outMimeType) && !"image/jpeg".equals(opts.outMimeType)
            && !"image/png".equals(opts.outMimeType)) return null;
        opts.inJustDecodeBounds = false;
        opts.inSampleSize = 1;
        while ((long)side > (long)maxEdge * opts.inSampleSize) opts.inSampleSize *= 2;
        Bitmap decoded = BitmapFactory.decodeByteArray(src, 0, src.length, opts);
        if (decoded == null) return null;
        try {
            if (decoded.getWidth() > maxEdge || decoded.getHeight() > maxEdge) return null;
            ByteArrayOutputStream dst = new ByteArrayOutputStream();
            if (!decoded.compress(decoded.hasAlpha() ? Bitmap.CompressFormat.PNG : Bitmap.CompressFormat.JPEG, 96, dst))
                return null;
            return dst.toByteArray();
        } finally {
            decoded.recycle();
        }
    }

    // Decodes JPEG/PNG/WebP entirely on the background worker into Unity-ready bottom-up RGBA8888:
    // [0..3] little-endian width, [4..7] little-endian height, [8..] width*height*4 RGBA bytes.
    // Eliminates synchronous main-thread Texture2D.LoadImage + CPU mipmap stalls in VR.
    public static byte[] decodeRgba(byte[] src, int maxEdge) {
        return decodeRgba(src, maxEdge, maxEdge);
    }

    public static byte[] decodeRgba(byte[] src, int maxEdge, int maxHeight) {
        if (src == null || src.length == 0 || maxEdge <= 0 || maxHeight < maxEdge) return null;
        BitmapFactory.Options opts = new BitmapFactory.Options();
        opts.inJustDecodeBounds = true;
        BitmapFactory.decodeByteArray(src, 0, src.length, opts);
        if (opts.outWidth <= 0 || opts.outHeight <= 0) return null;
        int side = Math.max(opts.outWidth, opts.outHeight);
        opts.inJustDecodeBounds = false;
        opts.inScaled = false;
        opts.inPreferredConfig = Bitmap.Config.ARGB_8888;
        // Match LoungeRules.Webtoon. Ordinary pages and covers keep their square bounds.
        if (opts.outHeight < 2.2f * opts.outWidth) maxHeight = maxEdge;
        long pixels = (long)maxEdge * maxEdge;
        opts.inSampleSize = 1;
        while ((long) side >= (long) maxEdge * opts.inSampleSize * 2L) {
            // Take a finer decode only when the sampled bitmap itself fits the page budget.
            if (maxHeight > maxEdge) {
                long s = opts.inSampleSize;
                long h = (opts.outHeight + s - 1) / s;
                long w = (opts.outWidth + s - 1) / s;
                if (h < 2L * maxHeight && w * h <= pixels) break;
            }
            opts.inSampleSize *= 2;
        }
        // Bitmap.createScaledBitmap draws through Canvas, which requires premultiplied alpha.
        opts.inPremultiplied = (long) side > (long) maxEdge * opts.inSampleSize;
        Bitmap work = BitmapFactory.decodeByteArray(src, 0, src.length, opts);
        if (work == null) return null;
        try {
            int w = work.getWidth();
            int h = work.getHeight();
            if (w <= 0 || h <= 0) return null;
            if (w > maxEdge || h > maxHeight || (long)w * h > pixels) {
                float scale = Math.min((float) maxEdge / w, (float) maxHeight / h);
                if (maxHeight > maxEdge) scale = Math.min(scale, (float)Math.sqrt((double)pixels / ((long)w * h)));
                int nw = Math.max(1, Math.round(w * scale));
                int nh = Math.max(1, Math.round(h * scale));
                nw = (int)Math.min(nw, pixels / nh);
                Bitmap scaled = Bitmap.createScaledBitmap(work, nw, nh, true);
                if (scaled != work) {
                    work.recycle();
                    work = scaled;
                }
                w = work.getWidth();
                h = work.getHeight();
            }
            if (work.getConfig() != Bitmap.Config.ARGB_8888) {
                Bitmap converted = work.copy(Bitmap.Config.ARGB_8888, false);
                if (converted == null) return null;
                work.recycle();
                work = converted;
            }
            long byteCount = (long) w * (long) h * 4L;
            if (w > maxEdge || h > maxHeight || byteCount <= 0L || byteCount > pixels * 4L ||
                byteCount > 64L * 1024L * 1024L) return null;
            int pixelBytes = (int) byteCount;
            byte[] out = new byte[8 + pixelBytes];
            out[0] = (byte) (w & 0xFF);
            out[1] = (byte) ((w >>> 8) & 0xFF);
            out[2] = (byte) ((w >>> 16) & 0xFF);
            out[3] = (byte) ((w >>> 24) & 0xFF);
            out[4] = (byte) (h & 0xFF);
            out[5] = (byte) ((h >>> 8) & 0xFF);
            out[6] = (byte) ((h >>> 16) & 0xFF);
            out[7] = (byte) ((h >>> 24) & 0xFF);
            int stride = w * 4;
            if (work.hasAlpha() && work.isPremultiplied()) {
                // getPixels returns straight ARGB. A negative stride puts Unity's bottom row first.
                int[] argb = new int[w * h];
                work.getPixels(argb, (h - 1) * w, -w, 0, 0, w, h);
                int i = 8;
                for (int pixel : argb) {
                    out[i++] = (byte) (pixel >>> 16);
                    out[i++] = (byte) (pixel >>> 8);
                    out[i++] = (byte) pixel;
                    out[i++] = (byte) (pixel >>> 24);
                }
            } else {
                byte[] topDown = new byte[pixelBytes];
                work.copyPixelsToBuffer(ByteBuffer.wrap(topDown));
                for (int y = 0; y < h; y++) {
                    System.arraycopy(topDown, (h - 1 - y) * stride, out, 8 + y * stride, stride);
                }
            }
            return out;
        } catch (OutOfMemoryError oom) {
            Log.w(TAG, "decodeRgba OOM", oom);
            return null;
        } finally {
            work.recycle();
        }
    }
}
