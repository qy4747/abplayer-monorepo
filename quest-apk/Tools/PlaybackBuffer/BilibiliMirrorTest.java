package com.abplayer.xr;

import com.sun.net.httpserver.HttpExchange;
import com.sun.net.httpserver.HttpServer;
import java.io.IOException;
import java.net.InetSocketAddress;
import java.net.Proxy;
import java.util.Arrays;
import java.util.Random;
import java.util.concurrent.*;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicLong;
import okhttp3.*;
import okio.Buffer;
import okio.ForwardingSource;
import okio.Okio;

/** Real OkHttp response bodies, using loopback routes only. */
public final class BilibiliMirrorTest {
    private static final byte[] video = new byte[4 * 1024 * 1024];
    private static final AtomicInteger requests = new AtomicInteger();
    private static final CountDownLatch started = new CountDownLatch(1), resume = new CountDownLatch(1);
    private static String origin;

    private static void serve(HttpExchange x) throws IOException {
        try {
            String path = x.getRequestURI().getPath();
            String range = x.getRequestHeaders().getFirst("Range");
            int start = range == null ? 0 : Integer.parseInt(range.substring(6, range.indexOf('-')));
            int end = range == null ? video.length - 1 : Integer.parseInt(range.substring(range.indexOf('-') + 1));
            int size = end - start + 1;
            boolean primary = path.startsWith("/primary");
            if (!primary) {
                requests.incrementAndGet();
                if (range == null || end != video.length - 1 || !"scoped".equals(x.getRequestHeaders().getFirst("X-Test"))) {
                    x.sendResponseHeaders(400, -1);
                    return;
                }
                if (path.equals("/cancel")) {
                    started.countDown();
                    resume.await(4, TimeUnit.SECONDS);
                }
                if (path.equals("/slow")) Thread.sleep(400);
                if (path.equals("/error")) { x.sendResponseHeaders(403, -1); return; }
            }
            if (range != null) {
                int actual = path.equals("/offset") ? start + 1 : start;
                int length = path.equals("/length") ? video.length + 10 : video.length;
                x.getResponseHeaders().set("Content-Range", "bytes " + actual + "-" + end + "/" + length);
            }
            x.sendResponseHeaders(range == null || path.equals("/ignored") ? 200 : 206, size);
            if (path.equals("/mismatch")) {
                x.getResponseBody().write(video[start] ^ 1);
                start++;
                size--;
            }
            // A successful handoff must use the alternate for every byte after
            // the leading 64 KiB, without duplicating or skipping the overlap.
            if (path.equals("/primary-short") && size > 65536) size = 65536;
            x.getResponseBody().write(video, start, size);
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
        } finally { x.close(); }
    }

    private static void play(String backup, boolean pressure, boolean compatible, int start) throws Exception {
        String primary = origin + (backup.equals("/good") && pressure ? "/primary-short" : "/primary");
        OkHttpClient scoped = new OkHttpClient.Builder().proxy(Proxy.NO_PROXY)
            .addNetworkInterceptor(chain -> chain.proceed(chain.request().newBuilder().header("X-Test", "scoped").build()))
            .build();
        BilibiliMirror mirror = new BilibiliMirror(scoped, Arrays.asList(primary, origin + backup), 0,
            () -> pressure ? 16_000_000L : 0L);
        OkHttpClient.Builder builder = scoped.newBuilder().addInterceptor(mirror);
        if (compatible) builder.addInterceptor(new BilibiliRangeInterceptor(primary));
        Request.Builder req = new Request.Builder().url(primary);
        if (start > 0) req.header("Range", "bytes=" + start + "-" + (video.length - 1));
        requests.set(0);
        try (Response r = builder.build().newCall(req.build()).execute()) {
            CountDownLatch finished = new CountDownLatch(1);
            scoped.dispatcher().setIdleCallback(finished::countDown);
            Buffer received = new Buffer();
            assert r.body().source().read(received, 8192) > 0;
            if (backup.equals("/cancel")) {
                assert started.await(3, TimeUnit.SECONDS);
                mirror.cancel();
                resume.countDown();
            }
            if (pressure) assert finished.await(4, TimeUnit.SECONDS) : backup;
            received.writeAll(r.body().source());
            assert Arrays.equals(received.readByteArray(), Arrays.copyOfRange(video, start, video.length)) : backup;
            assert requests.get() == (pressure ? 1 : 0) : backup + " requests=" + requests;
        } finally {
            mirror.cancel();
            scoped.dispatcher().executorService().shutdownNow();
            scoped.connectionPool().evictAll();
        }
    }

    private enum Stall { BLOCKED, IN_FLIGHT, RECOVERED, MISMATCH }

    private static void await(CountDownLatch latch) throws IOException {
        try {
            if (!latch.await(3, TimeUnit.SECONDS)) throw new IOException("Timed out coordinating mirror test");
        } catch (InterruptedException e) {
            Thread.currentThread().interrupt();
            throw new IOException(e);
        }
    }

    // Hold the mirror until the primary is blocked, or has one last chunk in flight.
    private static void blockedRead(HttpServer server, Stall scenario) throws Exception {
        int start = 12345, prefix = 65536;
        String backup = scenario == Stall.MISMATCH ? "/mismatch" : "/good";
        boolean switchExpected = scenario == Stall.BLOCKED || scenario == Stall.IN_FLIGHT;
        AtomicLong demand = new AtomicLong(16_000_000L);
        CountDownLatch reading = new CountDownLatch(1), release = new CountDownLatch(1);
        String path = "/primary-stall";
        server.createContext(path, x -> {
            try {
                x.getResponseHeaders().set("Content-Range", "bytes " + start + "-" + (video.length - 1) + "/" + video.length);
                x.sendResponseHeaders(206, video.length - start);
                x.getResponseBody().write(video, start, prefix);
                x.getResponseBody().flush();
                if (release.await(5, TimeUnit.SECONDS) && !switchExpected)
                    x.getResponseBody().write(video, start + prefix, video.length - start - prefix);
            } catch (InterruptedException e) {
                Thread.currentThread().interrupt();
            } finally { x.close(); }
        });
        OkHttpClient scoped = new OkHttpClient.Builder().proxy(Proxy.NO_PROXY).addInterceptor(chain -> {
            await(reading);
            if (scenario == Stall.RECOVERED) demand.set(0);
            return chain.proceed(chain.request().newBuilder().header("X-Test", "scoped").build());
        }).build();
        String primary = origin + path;
        BilibiliMirror mirror = new BilibiliMirror(scoped, Arrays.asList(primary, origin + backup), 0, demand::get);
        OkHttpClient client = new OkHttpClient.Builder().proxy(Proxy.NO_PROXY).readTimeout(2, TimeUnit.SECONDS)
            .addInterceptor(mirror).addInterceptor(chain -> {
                Response r = chain.proceed(chain.request());
                ResponseBody body = r.body();
                ForwardingSource watch = new ForwardingSource(body.source()) {
                    long received;
                    @Override public long read(Buffer sink, long count) throws IOException {
                        if (received == prefix) reading.countDown();
                        long n = super.read(sink, count);
                        if (n > 0) received += n;
                        if (received == prefix && scenario == Stall.IN_FLIGHT) {
                            reading.countDown();
                            await(release); // Return real primary bytes after the mirror wins.
                        }
                        return n;
                    }
                };
                return r.newBuilder().body(ResponseBody.create(Okio.buffer(watch), body.contentType(), body.contentLength())).build();
            }).build();
        Call call = client.newCall(new Request.Builder().url(primary)
            .header("Range", "bytes=" + start + "-" + (video.length - 1)).build());
        if (scenario != Stall.BLOCKED) scoped.dispatcher().setIdleCallback(release::countDown);
        requests.set(0);
        try (Response r = call.execute()) {
            long before = System.nanoTime();
            r.body().source().require(prefix + 1);
            long elapsed = TimeUnit.NANOSECONDS.toMillis(System.nanoTime() - before);
            assert elapsed < 2000 : "Waited for primary read timeout";
            assert Arrays.equals(r.body().bytes(), Arrays.copyOfRange(video, start, video.length)) : scenario;
            assert call.isCanceled() == switchExpected : scenario;
            assert requests.get() == 1;
            System.out.println("Mirror " + scenario + " past primary prefix in " + elapsed + " ms");
        } finally {
            release.countDown();
            mirror.cancel();
            scoped.dispatcher().executorService().shutdownNow();
            scoped.connectionPool().evictAll();
            client.connectionPool().evictAll();
            server.removeContext(path);
        }
    }

    public static void main(String[] args) throws Exception {
        new Random(1234).nextBytes(video);
        HttpServer server = HttpServer.create(new InetSocketAddress("127.0.0.1", 0), 0);
        origin = "http://127.0.0.1:" + server.getAddress().getPort();
        ExecutorService pool = Executors.newCachedThreadPool();
        server.setExecutor(pool);
        server.createContext("/", BilibiliMirrorTest::serve);
        server.start();
        try {
            play("/good", false, false, 0);
            play("/good", true, false, 0);
            play("/good", true, true, 0);
            play("/good", true, false, 12345);
            for (String path : new String[]{"/error", "/mismatch", "/length", "/offset", "/ignored", "/slow", "/cancel"})
                play(path, true, false, 0);
            for (Stall scenario : Stall.values()) blockedRead(server, scenario);
            System.out.println("Bilibili mirror loopback: handoff/seek/compat/slow/error/mismatch/cancellation/stall/recovery passed");
        } finally {
            resume.countDown();
            pool.shutdownNow();
            server.stop(0);
        }
    }
}
