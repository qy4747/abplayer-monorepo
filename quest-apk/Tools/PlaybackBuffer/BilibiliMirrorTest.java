package com.abplayer.xr;

import com.sun.net.httpserver.HttpExchange;
import com.sun.net.httpserver.HttpServer;
import java.io.IOException;
import java.net.InetSocketAddress;
import java.net.Proxy;
import java.net.SocketTimeoutException;
import java.util.Arrays;
import java.util.List;
import java.util.Map;
import java.util.Random;
import java.util.concurrent.*;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicLong;
import java.util.concurrent.atomic.AtomicReference;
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
            int end = range == null || range.endsWith("-") ? video.length - 1 : Integer.parseInt(range.substring(range.indexOf('-') + 1));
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
            // The leading prefix passes the startup gate. Everything after it must come from the mirror.
            if (path.equals("/primary-short") && size > 131072) size = 131072;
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
        AtomicLong demand = new AtomicLong(pressure ? 16_000_000L : 0L);
        BilibiliMirror mirror = new BilibiliMirror(scoped, Arrays.asList(primary, origin + backup), 0,
            demand::get, () -> true, 0, false, compatible, new BilibiliMirror.History(), 0);
        OkHttpClient.Builder builder = scoped.newBuilder().addInterceptor(mirror);
        if (compatible) builder.addInterceptor(new BilibiliRangeInterceptor(primary));
        Request.Builder req = new Request.Builder().url(primary);
        if (start > 0) req.header("Range", "bytes=" + start + "-" + (video.length - 1));
        requests.set(0);
        OkHttpClient client = builder.build();
        try (Response r = client.newCall(req.build()).execute()) {
            CountDownLatch finished = new CountDownLatch(1);
            scoped.dispatcher().setIdleCallback(finished::countDown);
            Buffer received = new Buffer();
            assert r.body().source().read(received, 8192) > 0;
            if (backup.equals("/cancel")) {
                assert started.await(3, TimeUnit.SECONDS);
                scoped.dispatcher().cancelAll(); // Cancel only the probe, not the entire playback slot.
                resume.countDown();
            }
            if (pressure) assert finished.await(4, TimeUnit.SECONDS) : backup;
            received.writeAll(r.body().source());
            assert Arrays.equals(received.readByteArray(), Arrays.copyOfRange(video, start, video.length)) : backup;
            assert requests.get() == (pressure ? 1 : 0) : backup + " requests=" + requests;
            if (pressure && backup.equals("/good")) {
                demand.set(0);
                checkBytes(client, primary, 23456);
                assert requests.get() == (compatible ? 3 : 2) : "Seek lost handoff";
            }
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

    private static void startup(HttpServer server) throws Exception {
        List<String> seen = new CopyOnWriteArrayList<>();
        CountDownLatch release = new CountDownLatch(1), background = new CountDownLatch(1);
        server.createContext("/start", x -> {
            String path = x.getRequestURI().getPath().substring("/start/".length());
            seen.add(path);
            try {
                if (path.equals("empty")) { x.sendResponseHeaders(200, -1); return; }
                if (path.equals("forbidden") || path.equals("missing")) {
                    x.sendResponseHeaders(path.equals("forbidden") ? 403 : 404, -1);
                    return;
                }
                if (path.equals("headers") || path.equals("background")) {
                    if (path.equals("background")) background.countDown();
                    release.await(12, TimeUnit.SECONDS);
                    return;
                }
                String range = x.getRequestHeaders().getFirst("Range");
                int start = range == null ? 0 : Integer.parseInt(range.substring(6, range.indexOf('-')));
                int end = range == null || range.endsWith("-") ? video.length - 1 : Integer.parseInt(range.substring(range.indexOf('-') + 1));
                if (range != null) {
                    int reported = path.equals("wrong") ? start + 1 : start;
                    x.getResponseHeaders().set("Content-Range", "bytes " + reported + "-" + end + "/" + video.length);
                }
                x.sendResponseHeaders(range == null ? 200 : 206, end - start + 1);
                if (path.equals("tail") && start == 0) {
                    x.getResponseBody().write(video, 0, 131072);
                    x.getResponseBody().flush();
                    release.await(5, TimeUnit.SECONDS);
                } else if (path.equals("trickle")) {
                    for (int i = 0; i < 40; i++) {
                        x.getResponseBody().write(video, start + i * 8192, 8192);
                        x.getResponseBody().flush();
                        Thread.sleep(125);
                    }
                } else x.getResponseBody().write(video, start, end - start + 1);
            } catch (InterruptedException e) {
                Thread.currentThread().interrupt();
            } finally { x.close(); }
        });
        String a = origin + "/start/", b = a.replace("127.0.0.1", "localhost");
        OkHttpClient scoped = new OkHttpClient.Builder().proxy(Proxy.NO_PROXY).build();
        BilibiliMirror.History history = new BilibiliMirror.History();
        try {
            // A second signed URL on the same host must not get the first hedge.
            List<String> lines = Arrays.asList(a+"headers", a+"duplicate", b+"fast");
            BilibiliMirror mirror = new BilibiliMirror(scoped, lines, 0, () -> 0, () -> true,
                30_000_000L, false, false, history, 1);
            OkHttpClient client = scoped.newBuilder().addInterceptor(mirror).build();
            long start = System.nanoTime();
            checkBytes(client, lines.get(0), 0);
            long elapsed = TimeUnit.NANOSECONDS.toMillis(System.nanoTime()-start);
            assert elapsed >= 1400 && elapsed < 3000 : elapsed;
            assert seen.equals(Arrays.asList("headers","fast")) : seen;
            checkBytes(client, lines.get(0), 12345);
            assert seen.equals(Arrays.asList("headers","fast","fast")) : seen;
            mirror.cancel();
            System.out.println("DASH blocked headers -> distinct mirror in " + elapsed + " ms; seek reused winner");

            for (long net : new long[]{1,2}) {
                seen.clear();
                BilibiliMirror next = new BilibiliMirror(scoped, Arrays.asList(a+"normal", b+"fresh"), 0,
                    () -> 0, () -> true, 0, false, false, history, net);
                checkBytes(scoped.newBuilder().addInterceptor(next).build(), a+"normal", 0);
                assert seen.equals(Arrays.asList(net == 1 ? "fresh" : "normal")) : seen;
                next.cancel();
            }
            seen.clear();
            BilibiliMirror trickle = new BilibiliMirror(scoped, Arrays.asList(a+"trickle", b+"fast"), 0,
                () -> 0, () -> true, 30_000_000L, false, false, history, 0);
            checkBytes(scoped.newBuilder().addInterceptor(trickle).build(), a+"trickle", 0);
            assert seen.equals(Arrays.asList("trickle","fast")) : seen;
            trickle.cancel();

            // A timeout past the prefix rotates the retry unless a newer seek already succeeded.
            for (boolean newer : new boolean[]{false, true}) {
                seen.clear();
                OkHttpClient shortRead = scoped.newBuilder().readTimeout(1, TimeUnit.SECONDS).build();
                BilibiliMirror tail = new BilibiliMirror(shortRead, Arrays.asList(a+"tail", b+"fast"), 0,
                    () -> 0, () -> true, 0, false, false, history, 0);
                OkHttpClient reader = scoped.newBuilder().addInterceptor(tail).build();
                try (Response r = reader.newCall(new Request.Builder().url(a+"tail").build()).execute()) {
                    if (newer) checkBytes(reader, a+"tail", 1234);
                    try {
                        r.body().source().require(131073);
                        throw new AssertionError("Expected a stalled body");
                    } catch (SocketTimeoutException expected) { }
                }
                checkBytes(reader, a+"tail", 131072);
                assert seen.equals(newer ? Arrays.asList("tail","tail","tail") : Arrays.asList("tail","fast")) : seen;
                tail.cancel();
            }

            seen.clear();
            BilibiliMirror forbidden = new BilibiliMirror(scoped, Arrays.asList(a+"forbidden", b+"missing"), 0,
                () -> 0, () -> true, 0, false, false, history, 0);
            try (Response response = scoped.newBuilder().addInterceptor(forbidden).build()
                    .newCall(new Request.Builder().url(a+"forbidden").build()).execute()) {
                assert response.code() == 403 : "Original HTTP status lost";
            }
            assert seen.equals(Arrays.asList("forbidden","missing")) : seen;
            forbidden.cancel();

            seen.clear();
            BilibiliMirror empty = new BilibiliMirror(scoped, Arrays.asList(a+"empty", b+"fast"), 0,
                () -> 0, () -> true, 0, false, false, history, 0);
            checkBytes(scoped.newBuilder().addInterceptor(empty).build(), a+"empty", 0);
            assert seen.equals(Arrays.asList("empty","fast")) : seen;
            empty.cancel();

            seen.clear();
            BilibiliMirror bounded = new BilibiliMirror(scoped, Arrays.asList(a+"wrong", b+"valid"), 0,
                () -> 0, () -> true, 0, false, true, history, 0);
            try (Response response = scoped.newBuilder().addInterceptor(bounded).build()
                    .newCall(new Request.Builder().url(a+"wrong").header("Range", "bytes=5-81").build()).execute()) {
                assert response.code() == 206 && Arrays.equals(response.body().bytes(), Arrays.copyOfRange(video, 5, 82));
            }
            assert seen.equals(Arrays.asList("wrong","valid")) : seen;
            bounded.cancel();

            seen.clear();
            BilibiliMirror audio = new BilibiliMirror(scoped, Arrays.asList(a+"headers", b+"wrong", a+"audio"), 0,
                () -> 0, () -> true, 128_000, true, false, history, 0);
            checkBytes(scoped.newBuilder().addInterceptor(audio).build(), a+"headers", 321);
            assert seen.equals(Arrays.asList("headers","wrong","audio")) : seen;
            audio.cancel();
            lounge(server, scoped);

            seen.clear();
            AtomicBoolean active = new AtomicBoolean();
            BilibiliMirror standby = new BilibiliMirror(scoped, Arrays.asList(a+"background", b+"fast"), 0,
                () -> 0, active::get, 0, false, false, history, 0);
            Call pending = scoped.newBuilder().addInterceptor(standby).build()
                .newCall(new Request.Builder().url(a+"background").build());
            CountDownLatch canceled = new CountDownLatch(1);
            pending.enqueue(new Callback() {
                public void onResponse(Call call, Response r) { r.close(); }
                public void onFailure(Call call, IOException e) { canceled.countDown(); }
            });
            assert background.await(2, TimeUnit.SECONDS);
            Thread.sleep(1750);
            active.set(true);
            Thread.sleep(250);
            standby.cancel();
            assert canceled.await(1, TimeUnit.SECONDS);
            assert seen.equals(Arrays.asList("background")) : seen;
            System.out.println("DASH startup: history, trickle, retry, stale seek, audio, bad range, resume and stop passed");

            seen.clear();
            BilibiliMirror hung = new BilibiliMirror(scoped, Arrays.asList(a+"headers", b+"headers"), 0,
                () -> 0, () -> true, 0, false, false, history, 0);
            start = System.nanoTime();
            try (Response r = scoped.newBuilder().addInterceptor(hung).build()
                    .newCall(new Request.Builder().url(a+"headers").build()).execute()) {
                throw new AssertionError("Unexpected response " + r.code());
            } catch (SocketTimeoutException expected) {
                elapsed = TimeUnit.NANOSECONDS.toMillis(System.nanoTime()-start);
                assert elapsed >= 5900 && elapsed < 8000 && seen.size() == 2 : elapsed;
                System.out.println("DASH all routes stalled: stopped in " + elapsed + " ms");
            } finally { hung.cancel(); }
        } finally {
            release.countDown();
            scoped.dispatcher().executorService().shutdownNow();
            scoped.connectionPool().evictAll();
            server.removeContext("/start");
        }
    }

    private static void checkBytes(OkHttpClient client, String url, int start) throws IOException {
        Request.Builder req = new Request.Builder().url(url);
        if (start > 0) req.header("Range", "bytes=" + start + "-");
        try (Response r = client.newCall(req.build()).execute()) {
            assert r.code() == (start == 0 ? 200 : 206);
            assert Arrays.equals(r.body().bytes(), Arrays.copyOfRange(video, start, video.length));
        }
    }

    // Hold the mirror until the primary is blocked, or has one last chunk in flight.
    private static void blockedRead(HttpServer server, Stall scenario) throws Exception {
        int start = 12345, prefix = 196608;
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
        String primary = origin + path;
        AtomicReference<Call> primaryCall = new AtomicReference<>();
        OkHttpClient scoped = new OkHttpClient.Builder().proxy(Proxy.NO_PROXY).readTimeout(2, TimeUnit.SECONDS)
            .addInterceptor(chain -> {
                if (!chain.request().url().encodedPath().equals(path)) {
                    await(reading);
                    if (scenario == Stall.RECOVERED) demand.set(0);
                    return chain.proceed(chain.request().newBuilder().header("X-Test", "scoped").build());
                }
                primaryCall.set(chain.call());
                Response r = chain.proceed(chain.request());
                ResponseBody body = r.body();
                ForwardingSource watch = new ForwardingSource(body.source()) {
                    long received;
                    @Override public long read(Buffer sink, long count) throws IOException {
                        if (received == prefix) reading.countDown();
                        long n = super.read(sink, count);
                        if (n > 0) received += n;
                        if (received >= prefix && scenario == Stall.IN_FLIGHT) {
                            reading.countDown();
                            await(release); // Return real primary bytes after the mirror wins.
                        }
                        return n;
                    }
                };
                return r.newBuilder().body(ResponseBody.create(Okio.buffer(watch), body.contentType(), body.contentLength())).build();
            }).build();
        BilibiliMirror mirror = new BilibiliMirror(scoped, Arrays.asList(primary, origin + backup), 0,
            demand::get, () -> true, 0, false, false, new BilibiliMirror.History(), 0);
        OkHttpClient client = new OkHttpClient.Builder().proxy(Proxy.NO_PROXY).addInterceptor(mirror).build();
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
            assert primaryCall.get().isCanceled() == switchExpected : scenario;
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

    private static void lounge(HttpServer server, OkHttpClient base) throws Exception {
        String root = origin + "/music/";
        String backup = root.replace("127.0.0.1", "localhost") + "audio";
        Map<String, String> headers = Map.of("Referer", "https://www.bilibili.com/",
            "Origin", "https://www.bilibili.com", "User-Agent", "test-player",
            "Cookie", "private", "Authorization", "private", "X-Custom", "private");
        List<String> seen = new CopyOnWriteArrayList<>();
        server.createContext("/music/", x -> {
            try {
                String path = x.getRequestURI().getPath().substring(7);
                var h = x.getRequestHeaders();
                boolean media = List.of("Referer", "Origin", "User-Agent").stream()
                    .allMatch(k -> headers.get(k).equals(h.getFirst(k)));
                boolean secret = h.containsKey("Cookie") || h.containsKey("Authorization") || h.containsKey("X-Custom");
                seen.add(path + ":" + media + ":" + secret);
                if (path.equals("redirect")) {
                    x.getResponseHeaders().set("Location", backup);
                    x.sendResponseHeaders(302, -1);
                    return;
                }
                String range = h.getFirst("Range");
                if (path.equals("denied") || !media || (path.equals("bounded") && range == null)) {
                    x.sendResponseHeaders(403, -1);
                    return;
                }
                int size = "bytes=0-0".equals(range) ? 1 : 32768;
                if (range != null) x.getResponseHeaders().set("Content-Range", "bytes 0-" + (size - 1) + "/32768");
                x.sendResponseHeaders(range == null ? 200 : 206, size);
                x.getResponseBody().write(video, 0, size);
            } finally { x.close(); }
        });
        for (String path : List.of("redirect", "denied", "bounded", "plugin")) {
            seen.clear();
            String url = root + (path.equals("plugin") ? "redirect" : path);
            String[] urls = switch (path) {
                case "plugin" -> new String[0];
                case "denied" -> new String[]{url, backup};
                default -> new String[]{url};
            };
            try (LoungeHttp http = new LoungeHttp(base, url, headers, urls, path.equals("bounded"));
                 Response r = http.client.newCall(new Request.Builder().url(url).build()).execute()) {
                if (path.equals("plugin")) {
                    assert r.code() == 403 && seen.equals(List.of("redirect:true:true", "audio:false:false")) : seen;
                } else {
                    assert r.isSuccessful() && Arrays.equals(r.body().bytes(), Arrays.copyOf(video, 32768)) : seen;
                    assert seen.equals(List.of(path + ":true:false",
                        (path.equals("bounded") ? "bounded" : "audio") + ":true:false")) : seen;
                }
            }
        }
        System.out.println("Lounge audio: redirect, HTTP 403 mirror, bounded ranges and credential isolation passed");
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
            startup(server);
            System.out.println("Bilibili mirror loopback: handoff/seek/compat/slow/error/mismatch/cancellation/stall/recovery passed");
        } finally {
            resume.countDown();
            pool.shutdownNow();
            server.stop(0);
        }
    }
}
