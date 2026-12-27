package com.abplayer.xr;

import com.sun.net.httpserver.HttpServer;
import java.io.IOException;
import java.net.InetSocketAddress;
import java.util.concurrent.atomic.AtomicInteger;

/** Loopback only. No media or real account needed. Run with -ea. */
public final class CloudVideoRangeTest {
    static void mustFail(CloudVideoRange source) {
        try { source.size(); throw new AssertionError("Should reject"); } catch (IOException expected) {}
    }

    public static void main(String[] args) throws Exception {
        int block = CloudVideoRange.BLOCK;
        long total = 70000L * block + 43;
        var hits = new AtomicInteger();
        var leaked = new AtomicInteger();
        HttpServer service = HttpServer.create(new InetSocketAddress("127.0.0.1", 0), 0);
        service.createContext("/", request -> {
            hits.incrementAndGet();
            String path = request.getRequestURI().getPath();
            if (!path.equals("/redirect") && request.getRequestHeaders().containsKey("Authorization"))
                leaked.incrementAndGet();
            try {
                if (path.equals("/redirect")) {
                    request.getResponseHeaders().set("Location", "/ok");
                    request.sendResponseHeaders(302, -1);
                    return;
                }
                if (path.equals("/ignored")) {
                    request.sendResponseHeaders(200, total);
                    return;
                }
                String range = request.getRequestHeaders().getFirst("Range");
                String[] bounds = range.substring("bytes=".length()).split("-");
                long start = Long.parseLong(bounds[0]), end = Long.parseLong(bounds[1]);
                if (end >= total || end < start || end - start >= block ||
                    !"identity".equals(request.getRequestHeaders().getFirst("Accept-Encoding"))) {
                    request.sendResponseHeaders(400, -1);
                    return;
                }
                long claimed = path.equals("/wrong") ? start + 1 : start;
                request.getResponseHeaders().set("Content-Range", "bytes " + claimed + "-" + end + "/" + total);
                byte[] bytes = new byte[(int)(end - start + 1)];
                bytes[0] = 31;
                bytes[bytes.length - 1] = 43;
                request.sendResponseHeaders(206, bytes.length);
                request.getResponseBody().write(bytes);
            } finally { request.close(); }
        });
        service.start();
        try {
            String base = "http://127.0.0.1:" + service.getAddress().getPort();
            var reader = new CloudVideoRange(1, base + "/ok", "");
            byte[] out = new byte[64];
            assert reader.size() == total;
            assert reader.readAt(0, out, 1, 4) == 4 && out[1] == 31;
            assert reader.readAt(block - 1, out, 1, 4) == 1 && out[1] == 43;
            assert hits.get() == 1;
            assert reader.readAt(total - 43, out, 0, 64) == 43 && out[42] == 43;
            assert reader.readAt(total, out, 0, 64) == -1;
            for (int i = 1; i <= 6; ++i) assert reader.readAt(i * block, out, 0, 1) == 1;
            try { reader.readAt(7 * block, out, 0, 1); throw new AssertionError(); }
            catch (IOException expected) {}
            assert hits.get() == 8;
            var ignored = new CloudVideoRange(2, base + "/ignored", "");
            mustFail(ignored);
            mustFail(ignored);
            assert ignored.ignoredRange && hits.get() == 9;
            mustFail(new CloudVideoRange(3, base + "/wrong", ""));
            var canceled = new CloudVideoRange(4, base + "/ok", "");
            canceled.cancel();
            mustFail(canceled);
            assert hits.get() == 10;
            mustFail(new CloudVideoRange(5, base + "/redirect", "Basic test"));
            assert hits.get() == 11 && leaked.get() == 0;
            assert new CloudVideoRange(6, base + "/redirect", "").size() == total;
            assert hits.get() == 13;
            System.out.println("Cloud video range, cache, budget, rejection, redirect and cancel checks passed");
        } finally { service.stop(0); }
    }
}
