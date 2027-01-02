package com.abplayer.xr;

import android.annotation.SuppressLint;
import android.app.Activity;
import android.content.Context;
import android.graphics.Bitmap;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.util.Log;
import android.view.Surface;
import android.view.View;
import android.webkit.CookieManager;
import android.webkit.RenderProcessGoneDetail;
import android.webkit.WebChromeClient;
import android.webkit.WebResourceError;
import android.webkit.WebResourceRequest;
import android.webkit.WebResourceResponse;
import android.webkit.WebSettings;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import androidx.webkit.WebViewCompat;
import androidx.webkit.WebViewFeature;
import com.unity3d.player.UnityPlayer;
import java.io.File;
import java.util.Collections;
import java.util.Map;
import java.util.concurrent.CountDownLatch;
import java.util.concurrent.TimeUnit;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicReference;
import okhttp3.HttpUrl;
import org.json.JSONArray;
import org.json.JSONException;
import org.json.JSONObject;

public final class WebBrowserBridge {
    private static final String TAG = "ABPlayerBrowser";
    private static final long HTTP_CACHE_LIMIT_BYTES = 96L * 1024L * 1024L;
    private static final long CACHE_CHECK_COOLDOWN_MS = 30L * 60L * 1000L;
    private static final AtomicBoolean CACHE_CHECK_RUNNING = new AtomicBoolean(false);
    private static volatile long lastCacheCheckMs;
    private static volatile boolean cacheTrimPending;

    private final Handler ui = new Handler(Looper.getMainLooper());
    private final WebSniffer sniffer = new WebSniffer();
    private final AtomicReference<String> state = new AtomicReference<>();
    private final AtomicReference<String> launch = new AtomicReference<>();
    private final AtomicReference<String> focus = new AtomicReference<>();

    private volatile HardwareSurfaceWebView host;
    private volatile WebView view;
    private volatile int generation;
    private volatile int sessionId;
    private int editing = -1;
    private volatile String url = "";
    private volatile String pageTitle = "";
    private volatile String pendingUrl = "";
    private String message = "";
    private boolean loading;
    private int progress;
    private boolean isolatedProfile;
    private volatile boolean pageHidden;
    private volatile boolean flipY;
    private boolean retriedDesktop;
    private CookieManager cookies;

    public void setPicoBrowserFlipY(boolean enabled) {
        flipY = enabled;
        if (host != null) ui.post(() -> {
            if (host != null) host.setFlipY(flipY);
        });
    }

    @SuppressLint("SetJavaScriptEnabled")
    public void open(Surface surface, int width, int height) {
        final int sid = sessionId;
        ui.post(() -> {
            if (sid != sessionId) return;
            openOnUi(surface, width, height);
        });
    }

    public void attachSurface(Surface surface, int width, int height) {
        final int sid = sessionId;
        ui.post(() -> {
            if (sid != sessionId) return;
            openOnUi(surface, width, height);
        });
    }

    @SuppressLint("SetJavaScriptEnabled")
    private void openOnUi(Surface surface, int width, int height) {
        if (host != null && view != null) {
            host.rebindSurface(surface, width, height);
            publish();
            return;
        }
        // A navigation can already be queued while Unity waits for its external Surface.
        if (host != null || view != null) closeViewOnUi();
        try {
            Activity activity = UnityPlayer.currentActivity;
            host = new HardwareSurfaceWebView(
                activity, surface, width, height, HardwareSurfaceWebView.DEFAULT_DENSITY_DPI);
            host.setFlipY(flipY);
            view = host.getWebView();

            isolatedProfile = false;
            if (WebViewFeature.isFeatureSupported(WebViewFeature.MULTI_PROFILE)) {
                WebViewCompat.setProfile(view, "ABPlayerBrowser");
                cookies = WebViewCompat.getProfile(view).getCookieManager();
                isolatedProfile = cookies != null;
            }
            if (cookies == null) {
                cookies = CookieManager.getInstance();
            }
            if (cookies != null) {
                cookies.setAcceptCookie(true);
                cookies.setAcceptThirdPartyCookies(view, true);
            }

            WebSettings settings = view.getSettings();
            settings.setUserAgentString(WebSniffer.desktopUserAgent(settings.getUserAgentString()));
            settings.setMixedContentMode(WebSettings.MIXED_CONTENT_COMPATIBILITY_MODE);
            settings.setAllowFileAccess(false);
            settings.setAllowContentAccess(false);
            settings.setGeolocationEnabled(false);
            settings.setMediaPlaybackRequiresUserGesture(false);
            settings.setJavaScriptEnabled(true);
            settings.setDomStorageEnabled(true);
            settings.setDatabaseEnabled(true);
            settings.setUseWideViewPort(true);
            settings.setLoadWithOverviewMode(true);
            settings.setBuiltInZoomControls(false);
            settings.setDisplayZoomControls(false);
            settings.setSupportMultipleWindows(false);

            view.setWebChromeClient(new BrowserChromeClient());
            view.setWebViewClient(new BrowserClient());
            view.setDownloadListener((u, agent, disposition, mime, length) -> {
                if (view == null) return;
                message = "网页请求下载，可播放的视频会列在「网页视频」中";
                sniffer.observe(u, mime, false, Collections.emptyMap());
                publish();
            });

            Log.i(TAG, "WebBrowserBridge opened: hwAccel=" + host.isHardwareAccelerated()
                + " isolated=" + isolatedProfile
                + " ua=" + settings.getUserAgentString());

            if (cacheTrimPending) {
                cacheTrimPending = false;
                try {
                    view.clearCache(true);
                    Log.i(TAG, "Trimmed deferred WebView HTTP disk cache");
                } catch (RuntimeException ignored) {}
            } else if (activity != null) {
                scheduleHttpCacheCapCheck(activity.getApplicationContext(), sessionId, isolatedProfile);
            }

            message = "";
            if (!pageHidden && !pendingUrl.isEmpty()) {
                String toLoad = pendingUrl;
                pendingUrl = "";
                view.loadUrl(toLoad);
            }
            publish();
        } catch (RuntimeException | LinkageError e) {
            Log.e(TAG, "Failed to open hardware surface WebView", e);
            closeViewOnUi();
            message = "硬件 WebView 启动失败：" + e.getClass().getSimpleName();
            publish();
        }
    }

    private final class BrowserChromeClient extends WebChromeClient {
        @Override public void onReceivedTitle(WebView w, String title) {
            if (w != view) return;
            pageTitle = title == null ? "" : title.trim();
            publish();
        }

        @Override public void onProgressChanged(WebView w, int newProgress) {
            if (w != view) return;
            progress = Math.max(0, Math.min(100, newProgress));
            if (progress >= 100 && loading) {
                loading = false;
                if ("正在载入…".equals(message)) message = "";
            }
            publish();
        }

        @Override public void onShowCustomView(View customView, CustomViewCallback callback) {
            if (pageHidden || host == null) {
                if (callback != null) callback.onCustomViewHidden();
                return;
            }
            host.showCustomView(customView, callback);
            publish();
        }

        @Override public void onHideCustomView() {
            if (host != null) host.hideCustomView();
            publish();
        }
    }

    private final class BrowserClient extends WebViewClient {
        @Override public boolean shouldOverrideUrlLoading(WebView w, WebResourceRequest request) {
            HttpUrl link = WebSniffer.http(request.getUrl().toString());
            if (link == null || w != view) return true;
            if (!request.isForMainFrame() || !"GET".equalsIgnoreCase(request.getMethod())) return false;
            if (request.hasGesture() && !request.isRedirect()) retriedDesktop = false;
            HttpUrl desktop = WebSniffer.desktopPage(link);
            // Allow a site that insists on mobile to finish instead of looping between hosts.
            if (desktop.equals(link) || retriedDesktop || pageHidden) return false;
            retriedDesktop = true;
            WebSettings settings = w.getSettings();
            settings.setUserAgentString(WebSniffer.desktopUserAgent(settings.getUserAgentString()));
            w.loadUrl(desktop.toString());
            return true;
        }

        @Override public void onPageStarted(WebView w, String u, Bitmap favicon) {
            if (w != view) return;
            resetPage(u);
            loading = true;
            progress = 5;
            message = "正在载入…";
            publish();
        }

        @Override public void doUpdateVisitedHistory(WebView w, String u, boolean reload) {
            if (w != view || u == null || u.equals(url)) return;
            if (!u.split("#", 2)[0].equals(url.split("#", 2)[0])) resetPage(u);
            else url = u;
            publish();
        }

        @Override public WebResourceResponse shouldInterceptRequest(WebView w, WebResourceRequest request) {
            if (!"GET".equalsIgnoreCase(request.getMethod())) return null;
            int page = generation;
            String u = request.getUrl().toString();
            HttpUrl parsed = WebSniffer.http(u);
            if (parsed == null || WebSniffer.type(parsed, "", false).isEmpty()) return null;
            Map<String, String> headers = request.getRequestHeaders();
            ui.post(() -> {
                if (w == view && page == generation && sniffer.observe(u, "", false, headers)) publish();
            });
            return null;
        }

        @Override public void onPageFinished(WebView w, String u) {
            if (w != view || !url.equals(u)) return;
            loading = false;
            progress = 100;
            String t = w.getTitle();
            if (t != null && !t.trim().isEmpty()) pageTitle = t.trim();
            if ("正在载入…".equals(message)) message = "";
            publish();
        }

        @Override public void onReceivedError(WebView w, WebResourceRequest request, WebResourceError error) {
            if (w == view && request.isForMainFrame()) {
                loading = false;
                message = "网页载入失败，请检查网址和网络";
                publish();
            }
        }

        @Override public boolean onRenderProcessGone(WebView w, RenderProcessGoneDetail detail) {
            if (w == view) {
                closeViewOnUi();
                message = "网页进程已退出，请重新打开浏览器";
                publish();
            }
            return true;
        }
    }

    private void resetPage(String u) {
        generation++;
        editing = -1;
        focus.set(null);
        launch.set(null);
        url = u == null ? "" : u;
        pageTitle = "";
        sniffer.clear();
        sniffer.observe(url, "", false, Collections.emptyMap());
        ui.removeCallbacks(scan);
        if (!pageHidden) ui.postDelayed(scan, 750);
    }

    // No JavascriptInterface on arbitrary pages. Read visible media URLs, never request bodies.
    private final Runnable scan = new Runnable() {
        @Override public void run() {
            if (view == null || pageHidden) return;
            int page = generation;
            view.evaluateJavascript("Array.from(document.querySelectorAll('video,video source')).slice(0,24)"
                    + ".filter(n=>{let v=n.tagName==='VIDEO'?n:n.closest('video');if(!v)return false;"
                    + "if(v.muted&&v.loop)return false;"
                    + "if(isFinite(v.duration)&&v.duration>0&&v.duration<25)return false;"
                    + "if(v.closest('[class*=\"txp_ad\"],[id*=\"txp_ad\"],[class*=\"preroll\"],[class*=\"ad-container\"],[class*=\"ad_container\"]'))return false;"
                    + "return true;})"
                    + ".map(v=>[(v.currentSrc||v.src||'').slice(0,8193),(v.type||'').slice(0,80)])", json -> {
                if (pageHidden || page != generation || view == null || json == null) return;
                try {
                    JSONArray items = new JSONArray(json);
                    boolean changed = false;
                    for (int i = 0; i < Math.min(24, items.length()); ++i) {
                        JSONArray row = items.getJSONArray(i);
                        changed |= sniffer.observe(row.optString(0), row.optString(1), true, Collections.emptyMap());
                    }
                    if (changed) publish();
                } catch (JSONException ignored) {}
            });
            ui.postDelayed(this, 1500);
        }
    };

    private void publish() {
        try {
            JSONArray rows = new JSONArray();
            for (WebSniffer.Video v : sniffer.ranked()) {
                rows.put(new JSONObject().put("id", v.id).put("type", v.type).put("host", v.host)
                        .put("name", v.name.substring(0, Math.min(80, v.name.length()))));
            }
            JSONObject obj = new JSONObject()
                    .put("url", url)
                    .put("title", pageTitle)
                    .put("message", message)
                    .put("loading", loading)
                    .put("progress", progress)
                    .put("videos", rows)
                    .put("back", (host != null && host.isFullscreen()) || (view != null && view.canGoBack()))
                    .put("forward", view != null && view.canGoForward())
                    .put("isolated", isolatedProfile)
                    .put("hwAccelerated", host != null && host.isHardwareAccelerated())
                    .put("fullscreen", host != null && host.isFullscreen());
            WebSniffer.BiliTarget bili = WebSniffer.bilibiliTarget(url);
            if (bili != null) {
                obj.put("bilibili", new JSONObject()
                        .put("id", bili.id)
                        .put("url", bili.url)
                        .put("page", bili.page)
                        .put("title", WebSniffer.cleanBilibiliTitle(pageTitle, bili.id)));
            }
            state.set(obj.toString());
        } catch (JSONException ignored) {}
    }

    public boolean navigate(String address) {
        String target = WebSniffer.address(address);
        if (target.isEmpty()) return false;
        ui.post(() -> {
            retriedDesktop = false;
            if (pageHidden && view != null) view.onResume();
            pageHidden = false;
            if (view == null) {
                if (message.isEmpty()) pendingUrl = target;
                else publish(); // Surface startup failed or the renderer exited.
                return;
            }
            pendingUrl = "";
            if (host != null && host.isFullscreen()) host.hideCustomView();
            view.loadUrl(target);
        });
        return true;
    }

    public void exitFullscreen() {
        // A delayed second press must never consume a page from WebView history.
        ui.post(() -> {
            if (host != null && host.isFullscreen()) host.hideCustomView();
            publish();
        });
    }

    public void history(int step) {
        ui.post(() -> {
            if (view == null) return;
            retriedDesktop = false;
            if (step == 0) {
                if (!pageHidden && !url.isEmpty()) view.reload();
                return;
            }
            if (pageHidden) {
                pageHidden = false;
                view.onResume();
                if (!url.isEmpty()) {
                    ui.removeCallbacks(scan);
                    ui.postDelayed(scan, 500);
                }
            }
            if (step < 0 && host != null && host.isFullscreen()) {
                host.hideCustomView();
                publish();
                return;
            }
            if (view.canGoBackOrForward(step)) view.goBackOrForward(step);
        });
    }

    public void setPageVisible(boolean visible) {
        final int sid = sessionId;
        ui.post(() -> {
            if (sid != sessionId) return;
            pageHidden = !visible;
            final WebView w = view;
            if (w == null) return;
            if (!visible) {
                editing = -1;
                focus.set(null);
                launch.set(null);
                ui.removeCallbacks(scan);
                if (host != null) host.cancelInput();
                if (host != null && host.isFullscreen()) host.hideCustomView();
                final boolean[] paused = { false };
                Runnable pauseOnce = () -> {
                    if (paused[0] || !pageHidden || sid != sessionId || view != w) return;
                    paused[0] = true;
                    w.onPause();
                };
                w.evaluateJavascript(
                    "Array.from(document.querySelectorAll('video,audio')).forEach(m=>{try{m.pause();}catch(_){}})",
                    _unused -> pauseOnce.run());
                ui.postDelayed(pauseOnce, 120);
                publish();
            } else {
                w.onResume();
                if (!pendingUrl.isEmpty()) {
                    w.loadUrl(pendingUrl);
                    pendingUrl = "";
                } else if (!url.isEmpty()) {
                    ui.removeCallbacks(scan);
                    ui.postDelayed(scan, 500);
                }
                publish();
            }
        });
    }

    public void play(int id) {
        ui.post(() -> {
            WebSniffer.Video v = sniffer.find(id);
            if (view == null || v == null) { message = "视频来源已变化，请重新选择"; publish(); return; }
            try {
                JSONObject headers = new JSONObject(v.headers);
                headers.put("User-Agent", view.getSettings().getUserAgentString());
                HttpUrl page = WebSniffer.http(url);
                if (!headers.has("Referer") && page != null)
                    headers.put("Referer", page.newBuilder().encodedPath("/").query(null).fragment(null).build().toString());
                if (isolatedProfile && cookies != null && WebSniffer.sameOrigin(page, WebSniffer.http(v.url))) {
                    String cookie = cookies.getCookie(v.url);
                    if (cookie != null && !cookie.isEmpty()) headers.put("Cookie", cookie);
                }
                String title = pageTitle.isEmpty() ? ("网页视频 · " + v.host) : pageTitle;
                launch.set(new JSONObject().put("videoUrl", v.url).put("mimeType", v.mime)
                        .put("title", title).put("headers", headers).toString());
            } catch (JSONException ignored) {}
        });
    }

    public void touch(int action, float x, float y) {
        ui.post(() -> {
            if (pageHidden || host == null || view == null) return;
            host.dispatchTouch(action, x, y);
            if (action != 2 || host.isFullscreen()) return;
            int page = generation;
            ui.postDelayed(() -> {
                if (view == null || pageHidden || page != generation || host.isFullscreen()) return;
                view.evaluateJavascript("(()=>{let e=document.activeElement;"
                    + "if(!e||!e.matches('textarea,input:not([type]),input[type=text],input[type=search],input[type=email],input[type=tel],input[type=url],input[type=password],input[type=number]')||e.readOnly||e.disabled)return null;"
                    + "window.__abpEdit=e;return {secret:e.type=='password',text:e.type=='password'?'':e.value.slice(0,2048)}})()", json -> {
                    if (pageHidden || page != generation || view == null || json == null || !json.startsWith("{")) return;
                    try {
                        JSONObject field = new JSONObject(json);
                        field.getBoolean("secret");
                        if (!(field.opt("text") instanceof String) || field.getString("text").length() > 2048) return;
                        editing = page;
                        focus.set(json);
                    } catch (JSONException ignored) {}
                });
            }, 100);
        });
    }

    public void hover(float x, float y) {
        ui.post(() -> { if (!pageHidden && host != null) host.dispatchHover(x, y); });
    }

    public void wheel(float vScrollUnits) {
        ui.post(() -> { if (!pageHidden && host != null) host.queueWheel(vScrollUnits); });
    }

    public void scroll(int dy) {
        ui.post(() -> { if (!pageHidden && host != null) host.scrollByPixels(dy); });
    }

    public void text(String value, boolean submit) {
        ui.post(() -> {
            if (pageHidden || view == null || editing != generation) return;
            String quoted = JSONObject.quote(value == null ? "" : value);
            view.evaluateJavascript("(()=>{let e=window.__abpEdit;if(!e||e!==document.activeElement)return;"
                + "let p=e.tagName==='TEXTAREA'?HTMLTextAreaElement:HTMLInputElement;"
                + "Object.getOwnPropertyDescriptor(p.prototype,'value').set.call(e," + quoted + ");"
                + "e.dispatchEvent(new Event('input',{bubbles:true}));"
                + (submit
                    ? "e.dispatchEvent(new Event('change',{bubbles:true}));"
                      + "if(e.type!='password'){"
                      + "if(e.form&&e.form.requestSubmit){try{e.form.requestSubmit();}catch(_){}}"
                      + "else{e.dispatchEvent(new KeyboardEvent('keydown',{key:'Enter',code:'Enter',keyCode:13,which:13,bubbles:true}));"
                      + "e.dispatchEvent(new KeyboardEvent('keyup',{key:'Enter',code:'Enter',keyCode:13,which:13,bubbles:true}));}}"
                    : "")
                + "})()", null);
        });
    }

    public String pollState() { return state.getAndSet(null); }
    public String pollLaunch() { return launch.getAndSet(null); }
    public String pollFocus() { return focus.getAndSet(null); }

    public void close() {
        sessionId++;
        if (Looper.myLooper() == Looper.getMainLooper()) {
            closeViewOnUi();
            return;
        }
        CountDownLatch done = new CountDownLatch(1);
        ui.post(() -> {
            try { closeViewOnUi(); }
            finally { done.countDown(); }
        });
        try { done.await(500, TimeUnit.MILLISECONDS); }
        catch (InterruptedException e) { Thread.currentThread().interrupt(); }
    }

    private void closeViewOnUi() {
        ui.removeCallbacksAndMessages(null);
        generation++;
        pendingUrl = "";
        url = pageTitle = "";
        loading = false;
        progress = 0;
        view = null;
        if (host != null) {
            HardwareSurfaceWebView old = host;
            host = null;
            old.destroy();
        }
        cookies = null;
        isolatedProfile = false;
        pageHidden = false;
        sniffer.clear();
        focus.set(null);
        launch.set(null);
    }

    private void scheduleHttpCacheCapCheck(final Context appCtx, final int sid, final boolean isIsolated) {
        if (appCtx == null) return;
        long now = SystemClock.elapsedRealtime();
        if (lastCacheCheckMs != 0L && now - lastCacheCheckMs < CACHE_CHECK_COOLDOWN_MS) return;
        if (!CACHE_CHECK_RUNNING.compareAndSet(false, true)) return;
        lastCacheCheckMs = now;
        Thread worker = new Thread(() -> {
            try {
                boolean exceeded = isWebViewHttpCacheOverLimit(appCtx, isIsolated, HTTP_CACHE_LIMIT_BYTES);
                if (!exceeded) return;
                ui.post(() -> {
                    if (sid == sessionId && view != null) {
                        try {
                            view.clearCache(true);
                            cacheTrimPending = false;
                            Log.i(TAG, "Trimmed WebView HTTP disk cache (exceeded 96 MiB)");
                        } catch (RuntimeException ignored) {}
                    } else {
                        cacheTrimPending = true;
                    }
                });
            } catch (Throwable ignored) {
            } finally {
                CACHE_CHECK_RUNNING.set(false);
            }
        }, "ABPlayerWebCacheCheck");
        worker.setDaemon(true);
        worker.start();
    }

    private static boolean isWebViewHttpCacheOverLimit(Context appCtx, boolean isIsolated, long limitBytes) {
        long[] total = { 0L };
        File dataDir = appCtx.getDataDir();
        if (dataDir != null) {
            File webViewRoot = new File(dataDir, "app_webview");
            File scopedRoot = isIsolated ? new File(webViewRoot, "WebViewProfile_ABPlayerBrowser") : new File(webViewRoot, "Default");
            scanWebViewCacheRoot(scopedRoot.isDirectory() ? scopedRoot : webViewRoot, total, limitBytes, 0);
            if (total[0] > limitBytes) return true;
        }
        File cacheDir = appCtx.getCacheDir();
        if (cacheDir != null) {
            sumDirBounded(new File(cacheDir, "WebView"), total, limitBytes, 0);
        }
        return total[0] > limitBytes;
    }

    private static void scanWebViewCacheRoot(File dir, long[] total, long limitBytes, int depth) {
        if (dir == null || depth > 3 || total[0] > limitBytes || !dir.isDirectory()) return;
        File[] children = dir.listFiles();
        if (children == null) return;
        for (File child : children) {
            if (total[0] > limitBytes) return;
            if (!child.isDirectory()) continue;
            String name = child.getName();
            if ("Cache".equals(name) || "Code Cache".equals(name)
                || "GPUCache".equals(name) || "ShaderCache".equals(name)) {
                sumDirBounded(child, total, limitBytes, 0);
            } else {
                scanWebViewCacheRoot(child, total, limitBytes, depth + 1);
            }
        }
    }

    private static void sumDirBounded(File dir, long[] total, long limitBytes, int depth) {
        if (dir == null || depth > 6 || total[0] > limitBytes || !dir.isDirectory()) return;
        File[] children = dir.listFiles();
        if (children == null) return;
        for (File child : children) {
            if (total[0] > limitBytes) return;
            if (child.isFile()) {
                total[0] += Math.max(0L, child.length());
            } else if (child.isDirectory()) {
                sumDirBounded(child, total, limitBytes, depth + 1);
            }
        }
    }
}
