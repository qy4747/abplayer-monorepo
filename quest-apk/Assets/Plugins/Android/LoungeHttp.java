package com.abplayer.xr;

import java.util.Arrays;
import java.util.Map;
import okhttp3.OkHttpClient;
import okhttp3.Request;

/** One request policy for streaming, score scanning and prefetching the same track. */
final class LoungeHttp implements AutoCloseable {
    final OkHttpClient client;
    private final BilibiliMirror mirror;

    LoungeHttp(OkHttpClient base, String url, Map<String, String> headers, String[] biliUrls, boolean rangeCompat) {
        String origin = ExternalLaunchParser.extractOrigin(url);
        // Only the native Bilibili source supplies these validated candidates. Cached files never qualify.
        boolean bili = !origin.isEmpty() && biliUrls != null && biliUrls.length > 0 && url.equals(biliUrls[0]);
        OkHttpClient.Builder builder = base.newBuilder().addNetworkInterceptor(chain -> {
            Request request = chain.request();
            Request.Builder next = request.newBuilder();
            String target = request.url().toString();
            boolean same = ExternalLaunchParser.isSameOrigin(origin, target);
            for (Map.Entry<String, String> h : headers.entrySet()) {
                String name = h.getKey();
                next.removeHeader(name);
                if (bili ? ExternalLaunchParser.isSafeCrossOriginMediaHeader(name)
                         : same && ExternalLaunchParser.isHeaderAllowedForTarget(name, true, origin, target))
                    next.header(name, h.getValue());
            }
            return chain.proceed(next.build());
        });
        if (bili && biliUrls.length > 1) {
            mirror = new BilibiliMirror(builder.build(), Arrays.asList(biliUrls), 0, () -> 0, () -> true,
                0, true, rangeCompat, new BilibiliMirror.History(), 0);
            builder.addInterceptor(mirror);
        } else {
            mirror = null;
        }
        if (bili && rangeCompat) builder.addInterceptor(new BilibiliRangeInterceptor(url));
        client = builder.build();
    }

    @Override public void close() {
        if (mirror != null) mirror.cancel();
    }
}
