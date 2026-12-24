package com.abplayer.xr;

import android.util.Log;
import java.io.IOException;
import java.io.InterruptedIOException;
import java.net.SocketTimeoutException;
import java.util.ArrayList;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.concurrent.TimeUnit;
import java.util.function.BooleanSupplier;
import java.util.function.LongSupplier;
import java.util.regex.Matcher;
import java.util.regex.Pattern;
import okhttp3.*;
import okio.Buffer;
import okio.BufferedSource;
import okio.ByteString;
import okio.Okio;
import okio.Source;
import okio.Timeout;

/** Per DASH track. Race whole responses before delivery, verified overlaps afterwards. */
final class BilibiliMirror implements Interceptor {
    private static final long HEDGE_MS = 1500;
    private static final long OPEN_MS = 6000;
    private static final Pattern RANGE = Pattern.compile("bytes=(\\d+)-(\\d*)", Pattern.CASE_INSENSITIVE);
    private static final Pattern CONTENT_RANGE = Pattern.compile("bytes (\\d+)-(\\d+)/(\\d+)", Pattern.CASE_INSENSITIVE);
    private static final long COOLDOWN_NS = 15_000_000_000L;
    private static final long PROBE_NS = 1_500_000_000L;
    private final OkHttpClient client;
    private final List<HttpUrl> urls = new ArrayList<>();
    private final HashMap<HttpUrl, OkHttpClient> openClients = new HashMap<>();
    private final HttpUrl original;
    private final LongSupplier demand;
    private final BooleanSupplier foreground;
    private final int prefix;
    private final History history;
    private final long network;
    private volatile HttpUrl preferred;
    private volatile long knownLength;
    private volatile boolean stopped;
    private volatile Call current, alternate;

    // One recent result per track type. Never retain a signed URL across players.
    static final class History {
        private String fast, slow;
        private long network, until;

        synchronized void record(long net, HttpUrl from, HttpUrl to) {
            if (net == 0 || from.host().equals(to.host())) return;
            network = net;
            fast = to.host();
            slow = from.host();
            until = System.nanoTime() + TimeUnit.MINUTES.toNanos(2);
        }

        synchronized void order(long net, List<HttpUrl> candidates) {
            if (net == 0 || net != network || System.nanoTime() >= until) return;
            candidates.sort((a, b) -> rank(a) - rank(b));
        }

        private int rank(HttpUrl url) {
            return url.host().equals(fast) ? -1 : url.host().equals(slow) ? 1 : 0;
        }
    }

    BilibiliMirror(OkHttpClient client, List<String> candidates, int index, LongSupplier demand,
            BooleanSupplier foreground, long bandwidth, boolean audio, boolean compat, History history, long network) {
        // Media3 enqueues the outer call. Never queue its children behind it.
        this.client = client;
        OkHttpClient opening = client.newBuilder().dispatcher(new Dispatcher(client.dispatcher().executorService())).build();
        this.original = HttpUrl.get(candidates.get(index));
        this.demand = demand;
        this.foreground = foreground;
        this.history = history;
        this.network = network;
        this.prefix = audio ? 16 * 1024 : (int) Math.max(128 * 1024, Math.min(1024 * 1024, bandwidth / 32));
        for (int i = index; i < candidates.size(); i++) {
            HttpUrl url = HttpUrl.parse(candidates.get(i));
            if (url == null || (original.isHttps() && !url.isHttps()) || openClients.containsKey(url)) continue;
            openClients.put(url, compat ? opening.newBuilder()
                .addInterceptor(new BilibiliRangeInterceptor(url.toString())).build() : opening);
            urls.add(url);
        }
        if (index == 0) history.order(network, urls);
        preferred = urls.get(0);
    }

    private List<HttpUrl> routes(HttpUrl first) {
        List<HttpUrl> result = new ArrayList<>();
        HashSet<String> hosts = new HashSet<>();
        hosts.add(first.host());
        result.add(first);
        for (HttpUrl url : urls) if (hosts.add(url.host())) result.add(url);
        for (HttpUrl url : urls) if (!result.contains(url)) result.add(url);
        return result;
    }

    private void remember(HttpUrl from, HttpUrl to) {
        if (stopped || from.equals(to)) return;
        preferred = to;
        history.record(network, from, to);
    }

    void cancel() {
        stopped = true;
        Call call = current;
        if (call != null) call.cancel();
        call = alternate;
        if (call != null) call.cancel();
    }

    private static boolean identity(Response r) {
        return "identity".equalsIgnoreCase(r.header("Content-Encoding", "identity"));
    }

    @Override public Response intercept(Chain chain) throws IOException {
        Request request = chain.request();
        if (stopped) throw new IOException("Canceled");
        String range = request.header("Range");
        if (!"GET".equals(request.method()) || !request.url().equals(original) || urls.size() < 2 ||
                (range != null && (request.headers("Range").size() != 1 || !RANGE.matcher(range).matches())))
            return chain.proceed(request);
        Open open = new Open();
        Response r = open.select(chain);
        Call selected = open.winner;
        current = selected;
        if (stopped || chain.call().isCanceled()) {
            selected.cancel();
            r.close();
            throw new IOException("Canceled");
        }
        if (!r.isSuccessful()) return r;
        remember(open.first, selected.request().url());
        ResponseBody body = r.body();
        if (open.total <= 0) return r;
        knownLength = open.total;
        Race race = new Race(selected, request, body.source(), open.total - body.contentLength(), open.total);
        return r.newBuilder().body(ResponseBody.create(Okio.buffer(race), body.contentType(),
                body.contentLength())).build();
    }

    // Validate bounded reads too, but only splice a stream which extends to EOF.
    private long checkRange(Call call, Response r, boolean primary) throws IOException {
        String requested = call.request().header("Range");
        long size = r.body().contentLength();
        MediaType type = r.body().contentType();
        if (size == 0 || (r.code() != 200 && r.code() != 206)) throw new IOException("Invalid DASH response");
        if (type != null && (type.type().equals("text") || type.subtype().equals("json")))
            throw new IOException("Invalid DASH media type");
        if (!identity(r) || size < 0 || (r.code() == 200 && requested != null)) {
            if (primary) return 0;
            throw new IOException("Unverifiable DASH mirror");
        }
        long total = size, end = size - 1;
        if (r.code() == 206) {
            Matcher received = CONTENT_RANGE.matcher(r.header("Content-Range", ""));
            if (!received.matches()) throw new IOException("Invalid DASH range");
            try {
                long start = Long.parseLong(received.group(1));
                end = Long.parseLong(received.group(2));
                total = Long.parseLong(received.group(3));
                Matcher wanted = RANGE.matcher(requested == null ? "bytes=0-" : requested);
                if (!wanted.matches() || start != Long.parseLong(wanted.group(1)) || end >= total ||
                        size != end - start + 1 || end != (wanted.group(2).isEmpty() ? total - 1 :
                            Math.min(total - 1, Long.parseLong(wanted.group(2)))))
                    throw new IOException("Wrong DASH range");
            } catch (NumberFormatException e) {
                throw new IOException("Invalid DASH range");
            }
        }
        if (knownLength > 0 && total != knownLength) throw new IOException("DASH size changed");
        return end == total - 1 ? total : 0;
    }

    private final class Open implements Callback {
        final HttpUrl first = preferred;
        private final List<Call> calls = new ArrayList<>();
        private int pending;
        private Call winner;
        private Response ready;
        private Response rejected;
        private long total;
        private volatile long primaryLength;
        private IOException failure;
        private boolean closed;

        synchronized Response select(Chain chain) throws IOException {
            List<HttpUrl> order = routes(first);
            long started = System.nanoTime();
            try {
                for (;;) {
                    if (ready != null) {
                        if (calls.size() > 1) Log.i("PlayerAPI", "vod_mirror winner=" + calls.indexOf(winner)
                            + " elapsedMs=" + TimeUnit.NANOSECONDS.toMillis(System.nanoTime() - started));
                        return ready;
                    }
                    if (stopped || chain.call().isCanceled()) throw new IOException("Canceled");
                    boolean active = foreground.getAsBoolean();
                    // A paused or preloading slot gets a fresh budget when it becomes active.
                    if (!active) started = System.nanoTime();
                    long elapsed = TimeUnit.NANOSECONDS.toMillis(System.nanoTime() - started);
                    int n = calls.size();
                    if (n < Math.min(3, order.size()) && (n == 0 || (active && (pending == 0 || elapsed >= HEDGE_MS * n)))) {
                        HttpUrl url = order.get(n);
                        if (n > 0) Log.i("PlayerAPI", "vod_mirror open=" + n + " elapsedMs=" + elapsed
                            + " differentHost=" + !first.host().equals(url.host()));
                        Call call = openClients.get(url).newCall(chain.request().newBuilder().url(url).build());
                        calls.add(call);
                        pending++;
                        call.enqueue(this);
                    }
                    if (pending == 0 || (active && elapsed >= OPEN_MS)) {
                        if (rejected != null) {
                            winner = calls.get(0);
                            return rejected;
                        }
                        if (pending == 0) throw failure;
                        throw new SocketTimeoutException("DASH startup stalled");
                    }
                    wait(100);
                }
            } catch (InterruptedException e) {
                if (ready != null) ready.close();
                Thread.currentThread().interrupt();
                throw new InterruptedIOException();
            } finally {
                closed = true;
                for (Call call : calls) if (call != winner) call.cancel();
                if (rejected != null && winner != calls.get(0)) rejected.close();
            }
        }

        @Override public synchronized void onFailure(Call call, IOException e) {
            pending--;
            failure = e;
            notifyAll();
        }

        @Override public void onResponse(Call call, Response response) {
            boolean accepted = false;
            try {
                // No byte has reached Media3. Peek without consuming, so a slow trickle
                // or a stall after HTTP headers cannot monopolize the first frame.
                long length = 0;
                if (response.isSuccessful()) {
                    boolean primary = call.request().url().equals(first);
                    length = checkRange(call, response, primary);
                    if (primary) primaryLength = length;
                    ResponseBody body = response.body();
                    long size = body.contentLength();
                    long need = size < 0 ? prefix : Math.min(prefix, size);
                    if (!body.source().request(need) && (size >= 0 || body.source().exhausted()))
                        throw new IOException("Short DASH prefix");
                    if (!primary && primaryLength > 0 && length != primaryLength)
                        throw new IOException("Wrong DASH mirror length");
                }
                synchronized (this) {
                    if (closed || ready != null || stopped || call.isCanceled()) return;
                    if (!response.isSuccessful() && (response.code() != 416 || call != calls.get(0))) {
                        // Keep the primary status for Media3 and the 403/567 compatibility UI.
                        if (call == calls.get(0)) {
                            rejected = response;
                            accepted = true;
                        }
                        onFailure(call, new IOException("DASH HTTP " + response.code()));
                        return;
                    }
                    winner = call;
                    ready = response;
                    total = length;
                    accepted = true;
                    notifyAll();
                }
            } catch (IOException e) {
                onFailure(call, e);
            } finally {
                if (!accepted) response.close();
            }
        }
    }

    private static String bounds(long start, long total) {
        return "bytes " + start + "-" + (total - 1) + "/" + total;
    }

    private final class Race implements Source {
        private Call primary;
        private final Request request;
        private final long total;
        private BufferedSource source;
        private long position;
        private final List<HttpUrl> order;
        private int next = 1;
        private long retryAt;
        private Probe probe;
        private boolean switched;

        Race(Call primary, Request request, BufferedSource source, long start, long total) {
            this.primary = primary;
            this.order = routes(primary.request().url());
            this.request = request;
            this.source = source;
            this.position = start;
            this.total = total;
        }

        @Override public long read(Buffer out, long count) throws IOException {
            long n;
            try {
                n = probe == null ? source.read(out, count) : readWithProbe(probe, out, count);
            } catch (IOException e) {
                // A timeout after the prefix must not spend Media3's retry on the same route.
                if (!stopped && current == primary && !primary.isCanceled() && primary.request().url().equals(preferred))
                    preferred = routes(preferred).get(1);
                throw e;
            }
            if (n <= 0) return n;
            position += n;
            if (!switched && !stopped && probe == null && next < order.size() && n >= 64) {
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
            if (current == primary) {
                current = p.call;
                remember(primary.request().url(), p.call.request().url());
            }
            primary = p.call;
            Log.i("PlayerAPI", "vod_mirror switched=true");
            return source.read(out, count);
        }

        private void startProbe(Buffer out, long bps) {
            int sample = (int) Math.max(256 * 1024, Math.min(2 * 1024 * 1024, bps / 32));
            if (total - position <= sample) return;
            HttpUrl url = order.get(next++);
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
