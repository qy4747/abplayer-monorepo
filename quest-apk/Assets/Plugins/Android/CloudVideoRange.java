package com.abplayer.xr;

import java.io.IOException;
import java.util.HashMap;
import java.util.concurrent.TimeUnit;
import okhttp3.Call;
import okhttp3.HttpUrl;
import okhttp3.OkHttpClient;
import okhttp3.Request;
import okhttp3.Response;

/** Bounded random reads for a single thumbnail. Never hand a media URL to the decoder. */
final class CloudVideoRange {
    static final int BLOCK = 256 * 1024;
    static final int MAX_BLOCKS = 8;
    private static final OkHttpClient HTTP = new OkHttpClient.Builder()
        .followRedirects(false).retryOnConnectionFailure(false)
        .connectTimeout(2, TimeUnit.SECONDS).readTimeout(2, TimeUnit.SECONDS).build();
    private final long deadline = System.nanoTime() + TimeUnit.SECONDS.toNanos(5);
    private final HashMap<Long, byte[]> blocks = new HashMap<>();
    private final String authorization;
    private HttpUrl url;
    private long length = -1;
    private int redirects;
    private volatile Call active;
    volatile boolean canceled, ignoredRange;
    final int id;

    CloudVideoRange(int id, String url, String authorization) {
        this.id = id;
        this.url = HttpUrl.get(url);
        this.authorization = authorization;
    }

    void cancel() {
        canceled = true;
        Call call = active;
        if (call != null) call.cancel();
    }

    synchronized long size() throws IOException {
        if (length < 0) block(0);
        return length;
    }

    synchronized int readAt(long position, byte[] buffer, int offset, int count) throws IOException {
        if (position < 0 || offset < 0 || count < 0 || offset > buffer.length - count)
            throw new IOException("Invalid read");
        if (count == 0) return 0;
        if (position >= size()) return -1;
        int within = (int)(position % BLOCK);
        byte[] bytes = block(position - within);
        int n = Math.min(count, bytes.length - within);
        System.arraycopy(bytes, within, buffer, offset, n);
        return n;
    }

    private byte[] block(long start) throws IOException {
        if (canceled || System.nanoTime() >= deadline) throw new IOException("Thumbnail expired");
        byte[] cached = blocks.get(start);
        if (cached != null) return cached;
        if (blocks.size() >= MAX_BLOCKS) throw new IOException("Thumbnail limit");
        try {
            return fetch(start);
        } catch (IOException | RuntimeException failure) {
            cancel(); // A decoder can retry reads even after an I/O error.
            throw failure;
        }
    }

    private byte[] fetch(long start) throws IOException {
        long end = start + BLOCK - 1;
        if (length > 0) end = Math.min(end, length - 1);
        while (true) {
            if (!url.username().isEmpty() || !url.password().isEmpty()) throw new IOException("User info");
            Request.Builder request = new Request.Builder().url(url)
                .header("Range", "bytes=" + start + "-" + end).header("Accept-Encoding", "identity");
            if (!authorization.isEmpty()) request.header("Authorization", authorization);
            Call call = HTTP.newCall(request.build());
            call.timeout().deadlineNanoTime(deadline);
            active = call;
            if (canceled) call.cancel();
            try (Response response = call.execute()) {
                if (response.code() != 206 || response.body() == null) {
                    call.cancel(); // Don't drain a possible full video, even on close.
                    if (response.code() == 200) ignoredRange = true;
                    String location = response.header("Location");
                    if (response.isRedirect() && authorization.isEmpty() && location != null && redirects++ < 2) {
                        HttpUrl next = url.resolve(location);
                        if (next != null && (!url.isHttps() || next.isHttps())) {
                            url = next;
                            continue;
                        }
                    }
                    throw new IOException("Range not honored");
                }
                String range = response.header("Content-Range", "");
                long total;
                try {
                    total = Long.parseLong(range.substring(range.lastIndexOf('/') + 1));
                } catch (NumberFormatException e) {
                    throw new IOException("Unknown size");
                }
                end = Math.min(end, total - 1);
                long bytes = end - start + 1;
                long declared = response.body().contentLength();
                if (total <= start || (length >= 0 && total != length) ||
                    !range.equalsIgnoreCase("bytes " + start + "-" + end + "/" + total) ||
                    !response.header("Content-Encoding", "identity").equalsIgnoreCase("identity") ||
                    (declared >= 0 && declared != bytes)) {
                    call.cancel();
                    throw new IOException("Invalid range");
                }
                byte[] data = new byte[(int)bytes];
                response.body().source().readFully(data);
                if (declared < 0) call.cancel();
                length = total;
                blocks.put(start, data);
                return data;
            } finally {
                active = null;
            }
        }
    }
}
