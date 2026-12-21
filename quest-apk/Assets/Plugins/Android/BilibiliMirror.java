package com.abplayer.xr;

import android.util.Log;
import java.io.IOException;
import java.util.List;
import java.util.function.LongSupplier;
import okhttp3.*;
import okio.Buffer;
import okio.BufferedSource;
import okio.ByteString;
import okio.Okio;
import okio.Source;
import okio.Timeout;

/** Race one mirror of the same DASH video while the original stream keeps feeding Media3. */
final class BilibiliMirror implements Interceptor {
    private static final long COOLDOWN_NS = 15_000_000_000L;
    private static final long PROBE_NS = 1_500_000_000L;
    private final OkHttpClient client;
    private final List<String> urls;
    private final HttpUrl original;
    private final LongSupplier demand;
    private final int first;
    private long retryAt;
    private volatile boolean stopped;
    private volatile Call alternate;

    BilibiliMirror(OkHttpClient client, List<String> urls, int index, LongSupplier demand) {
        this.client = client;
        this.urls = urls;
        this.original = HttpUrl.parse(urls.get(index));
        this.first = index + 1;
        this.demand = demand;
    }

    void cancel() {
        stopped = true;
        Call call = alternate;
        if (call != null) call.cancel();
    }

    private static boolean identity(Response r) {
        return "identity".equalsIgnoreCase(r.header("Content-Encoding", "identity"));
    }

    @Override public Response intercept(Chain chain) throws IOException {
        Request request = chain.request();
        Response r = chain.proceed(request);
        ResponseBody body = r.body();
        if (stopped || !"GET".equals(request.method()) || !request.url().equals(original)
                || body == null || body.contentLength() <= 0 || !identity(r)) return r;
        long start = 0;
        if (r.code() == 206) {
            String range = r.header("Content-Range", "");
            try { start = Long.parseLong(range.substring(6, range.indexOf('-'))); }
            catch (IllegalArgumentException | IndexOutOfBoundsException invalid) { return r; }
            if (start < 0 || start > Long.MAX_VALUE - body.contentLength() ||
                    !bounds(start, start + body.contentLength()).equalsIgnoreCase(range)) return r;
        } else if (r.code() != 200 || request.header("Range") != null) return r;

        Race race = new Race(chain.call(), request, body.source(), start, start + body.contentLength());
        return r.newBuilder().body(ResponseBody.create(Okio.buffer(race), body.contentType(),
                body.contentLength())).build();
    }

    private static String bounds(long start, long total) {
        return "bytes " + start + "-" + (total - 1) + "/" + total;
    }

    private final class Race implements Source {
        private final Call primary;
        private final Request request;
        private final long total;
        private BufferedSource source;
        private long position;
        private int next = first;
        private Probe probe;
        private boolean switched;

        Race(Call primary, Request request, BufferedSource source, long start, long total) {
            this.primary = primary;
            this.request = request;
            this.source = source;
            this.position = start;
            this.total = total;
        }

        @Override public long read(Buffer out, long count) throws IOException {
            long n = probe == null ? source.read(out, count) : readWithProbe(probe, out, count);
            if (n <= 0) return n;
            position += n;
            if (!switched && !stopped && probe == null && next < urls.size() && n >= 64) {
                long bps = demand.getAsLong();
                if (bps > 0 && System.nanoTime() >= retryAt) startProbe(out, bps);
            }
            return n;
        }

        private long readWithProbe(Probe p, Buffer out, long count) throws IOException {
            long skip = position - p.start;
            if (stopped || skip >= p.sample || demand.getAsLong() <= 0
                    || (!p.done && System.nanoTime() - p.started > PROBE_NS)) {
                probe = null;
                p.cancel();
                return source.read(out, count);
            }

            // Register before blocking. Only the reader touches the sources. Stage the
            // primary bytes in case they arrive at the same time as the handoff.
            boolean reading = p.beginRead(primary);
            long n = -1;
            IOException failure = null;
            if (reading) {
                try { n = source.read(p.pending, count); }
                catch (IOException e) { failure = e; }
            }
            Response candidate = p.take();
            if (candidate == null && reading) {
                if (failure != null) throw failure;
                if (n > 0) out.write(p.pending, n);
                return n;
            }
            probe = null;
            if (candidate == null) return source.read(out, count);
            if (stopped || p.call.isCanceled()) {
                candidate.close();
                throw new IOException("Canceled");
            }
            BufferedSource ahead = candidate.body().source();
            ahead.skip(skip); // Already buffered and verified by the probe.
            try { source.close(); } catch (IOException ignored) { }
            source = ahead;
            switched = true;
            Log.i("PlayerAPI", "vod_mirror switched=true");
            return source.read(out, count);
        }

        private void startProbe(Buffer out, long bps) {
            int sample = (int) Math.max(256 * 1024, Math.min(2 * 1024 * 1024, bps / 32));
            if (total - position <= sample) return;
            HttpUrl url = HttpUrl.parse(urls.get(next++));
            if (url == null || url.equals(original) || (original.isHttps() && !url.isHttps())) return;
            retryAt = System.nanoTime() + COOLDOWN_NS;
            // Overlap guards against a mirror serving a different representation of equal length.
            Buffer tail = new Buffer();
            out.copyTo(tail, out.size() - 64, 64);
            long start = position - 64;
            Request req = request.newBuilder().url(url).header("Accept-Encoding", "identity")
                .header("Range", "bytes=" + start + "-" + (total - 1)).build();
            Call call = client.newCall(req);
            alternate = call;
            if (stopped) { call.cancel(); return; }
            Log.i("PlayerAPI", "vod_mirror probe=true demandBps=" + bps);
            probe = new Probe(call, start, total, tail.readByteString(), sample, bps);
            call.enqueue(probe);
        }

        @Override public Timeout timeout() { return source.timeout(); }
        @Override public void close() throws IOException {
            if (probe != null) probe.cancel();
            source.close();
        }
    }

    private final class Probe implements Callback {
        final long started = System.nanoTime();
        final Call call;
        final long start, total, demandBps;
        final ByteString overlap;
        final int sample;
        final Buffer pending = new Buffer();
        volatile boolean done;
        private Response ready;
        private Call waiting;

        Probe(Call call, long start, long total, ByteString overlap, int sample, long demandBps) {
            this.call = call;
            this.start = start;
            this.total = total;
            this.overlap = overlap;
            this.sample = sample;
            this.demandBps = demandBps;
        }

        @Override public void onFailure(Call call, IOException e) { done = true; }
        @Override public void onResponse(Call call, Response r) {
            boolean accepted = false;
            try {
                if (r.code() != 206 || !identity(r) || r.body() == null ||
                        !bounds(start, total).equalsIgnoreCase(r.header("Content-Range")) ||
                        r.body().contentLength() != total - start) return;
                BufferedSource stream = r.body().source();
                if (!stream.rangeEquals(0, overlap) || !stream.request(sample)) return;
                long elapsed = Math.max(1L, System.nanoTime() - started);
                if (elapsed > PROBE_NS || sample * 8_000_000_000d / elapsed < demandBps * 1.1) return;
                Call wake;
                synchronized (this) {
                    if (call.isCanceled() || stopped || demand.getAsLong() <= 0
                            || (waiting != null && waiting.isCanceled())) return;
                    ready = r;
                    accepted = true;
                    wake = waiting;
                }
                // Cancel only the old HTTP exchange, never close a Source from this thread.
                if (wake != null) wake.cancel();
            } catch (IOException ignored) {
                // A failed probe must never count as a failed main track.
            } finally {
                if (!accepted) r.close();
                done = true;
            }
        }

        synchronized boolean beginRead(Call primary) {
            if (done || ready != null) return false;
            waiting = primary;
            return true;
        }
        synchronized Response take() {
            waiting = null;
            Response result = ready;
            ready = null;
            return result;
        }
        void cancel() {
            call.cancel();
            Response r = take();
            if (r != null) r.close();
        }
    }
}
