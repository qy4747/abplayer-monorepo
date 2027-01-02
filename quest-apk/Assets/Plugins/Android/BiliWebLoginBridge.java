package com.abplayer.xr;

import android.annotation.SuppressLint;
import android.app.Activity;
import android.content.Context;
import android.graphics.Bitmap;
import android.graphics.Canvas;
import android.graphics.Color;
import android.graphics.Rect;
import android.net.Uri;
import android.os.Handler;
import android.os.Looper;
import android.os.SystemClock;
import android.util.Base64;
import android.util.Log;
import android.view.MotionEvent;
import android.view.View;
import android.view.ViewGroup;
import android.view.inputmethod.EditorInfo;
import android.view.inputmethod.InputConnection;
import android.webkit.CookieManager;
import android.webkit.JavascriptInterface;
import android.webkit.RenderProcessGoneDetail;
import android.webkit.WebChromeClient;
import android.webkit.WebResourceRequest;
import android.webkit.WebSettings;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import android.widget.FrameLayout;
import com.unity3d.player.UnityPlayer;
import java.io.ByteArrayOutputStream;
import java.util.LinkedHashMap;
import java.util.Locale;
import java.util.Map;
import java.util.concurrent.ExecutorService;
import java.util.concurrent.Executors;
import java.util.concurrent.atomic.AtomicBoolean;
import java.util.concurrent.atomic.AtomicInteger;
import java.util.concurrent.atomic.AtomicLong;
import java.util.concurrent.atomic.AtomicReference;
import org.json.JSONObject;

/**
 * Lightweight in-headset Bilibili H5 login WebView bridge for Quest / Horizon OS.
 *
 * Uses a non-focusable, zero-IME offscreen WebView subclass so Chromium's cr_Ime never summons
 * Horizon OS's floating keyboard during click-based verification challenges; keyboard activation
 * is driven strictly by explicit user taps on editable <input>/<textarea> elements via Unity.
 */
public final class BiliWebLoginBridge {
    private static final String TAG = "BiliWebLogin";
    private static final int VIEW_WIDTH = 680;
    private static final int VIEW_HEIGHT = 580;
    private static final String LOGIN_URL =
            "https://passport.bilibili.com/h5-app/passport/login?gourl=https%3A%2F%2Fm.bilibili.com";
    private static final String MOBILE_UA =
            "Mozilla/5.0 (Linux; Android 13; Pixel 7) AppleWebKit/537.36 "
            + "(KHTML, like Gecko) Chrome/131.0.0.0 Mobile Safari/537.36";

    private static final Handler MAIN_HANDLER = new Handler(Looper.getMainLooper());
    private static final ExecutorService ENCODE_POOL = Executors.newSingleThreadExecutor();
    private static final Object BITMAP_LOCK = new Object();

    private static FrameLayout holderView;
    private static OffscreenLoginWebView webView;
    private static Bitmap drawBitmap;
    private static Canvas drawCanvas;
    private static Bitmap encodeBitmap;
    private static long touchDownTimeMs;

    private static final AtomicBoolean OPEN = new AtomicBoolean(false);
    private static final AtomicBoolean ENCODING = new AtomicBoolean(false);
    private static final AtomicBoolean PAGE_LOADING = new AtomicBoolean(false);
    private static final AtomicReference<byte[]> LATEST_JPEG = new AtomicReference<>(null);
    private static final AtomicInteger FOCUS_EPOCH = new AtomicInteger(0);
    private static final AtomicReference<String> FOCUS_JSON = new AtomicReference<>("");
    private static final AtomicReference<String> REDIRECT_AUTH_COOKIES = new AtomicReference<>("");
    private static final AtomicLong PARTIAL_AUTH_FIRST_SEEN_MS = new AtomicLong(0L);
    private static final WebViewClient TEARDOWN_CLIENT = new WebViewClient() {
        @Override
        public boolean onRenderProcessGone(WebView view, RenderProcessGoneDetail detail) {
            return true;
        }
    };

    private static final Runnable CAPTURE_TICK = new Runnable() {
        @Override
        public void run() {
            if (!OPEN.get() || webView == null) {
                return;
            }
            captureFrameOnUiThread();
            if (OPEN.get()) {
                MAIN_HANDLER.postDelayed(this, 75L);
            }
        }
    };

    private BiliWebLoginBridge() {}

    /**
     * Offscreen WebView that blocks Android InputMethodManager / Chromium cr_Ime completely so
     * tapping non-input widgets (such as click-captcha images or buttons) never triggers
     * Horizon OS's TYPE_SOFTWARE_KEYBOARD or steals focus from Unity's XR window.
     */
    public static final class OffscreenLoginWebView extends WebView {
        public OffscreenLoginWebView(Context context) {
            super(context);
            setFocusable(false);
            setFocusableInTouchMode(false);
        }

        @Override
        public boolean onCheckIsTextEditor() {
            return false;
        }

        @Override
        public InputConnection onCreateInputConnection(EditorInfo outAttrs) {
            return null;
        }

        @Override
        public boolean requestFocus(int direction, Rect previouslyFocusedRect) {
            return false;
        }
    }

    public static final class JsBridge {
        @JavascriptInterface
        public void onInputFocus(String type, String placeholder, String value) {
            try {
                int epoch = FOCUS_EPOCH.incrementAndGet();
                JSONObject obj = new JSONObject();
                obj.put("epoch", epoch);
                obj.put("kind", "focus");
                obj.put("type", type == null ? "text" : type);
                obj.put("placeholder", placeholder == null ? "" : placeholder);
                obj.put("value", value == null ? "" : value);
                FOCUS_JSON.set(obj.toString());
            } catch (Exception ignored) { }
        }

        @JavascriptInterface
        public void onNonInputTap() {
            try {
                int epoch = FOCUS_EPOCH.incrementAndGet();
                JSONObject obj = new JSONObject();
                obj.put("epoch", epoch);
                obj.put("kind", "blur");
                FOCUS_JSON.set(obj.toString());
            } catch (Exception ignored) { }
        }
    }

    public static void open() {
        open("");
    }

    @SuppressLint({"SetJavaScriptEnabled", "AddJavascriptInterface"})
    public static void open(final String seedVisitorCookieHeader) {
        final Activity activity = UnityPlayer.currentActivity;
        if (activity == null) {
            return;
        }
        OPEN.set(true);
        PAGE_LOADING.set(true);
        LATEST_JPEG.set(null);
        FOCUS_JSON.set("");
        REDIRECT_AUTH_COOKIES.set("");
        PARTIAL_AUTH_FIRST_SEEN_MS.set(0L);
        MAIN_HANDLER.post(() -> {
            destroyOnUiThread(true);
            if (!OPEN.get()) {
                return;
            }
            try {
                CookieManager cm = CookieManager.getInstance();
                cm.setAcceptCookie(true);
                cm.removeAllCookies(null);
                seedVisitorCookies(cm, seedVisitorCookieHeader);
                cm.flush();

                holderView = new FrameLayout(activity);
                holderView.setFocusable(false);
                holderView.setFocusableInTouchMode(false);
                holderView.setClickable(false);
                holderView.setDescendantFocusability(ViewGroup.FOCUS_BLOCK_DESCENDANTS);
                holderView.setAlpha(0.01f);
                holderView.setTranslationX(-5000f);

                webView = new OffscreenLoginWebView(activity);
                webView.setLayerType(View.LAYER_TYPE_SOFTWARE, null);
                webView.setBackgroundColor(Color.WHITE);
                webView.setHorizontalScrollBarEnabled(false);
                webView.setVerticalScrollBarEnabled(true);
                cm.setAcceptThirdPartyCookies(webView, true);

                WebSettings settings = webView.getSettings();
                settings.setJavaScriptEnabled(true);
                settings.setDomStorageEnabled(true);
                settings.setDatabaseEnabled(true);
                settings.setUserAgentString(MOBILE_UA);
                settings.setTextZoom(100);
                settings.setUseWideViewPort(false);
                settings.setLoadWithOverviewMode(false);
                settings.setSupportZoom(false);
                settings.setBuiltInZoomControls(false);
                settings.setDisplayZoomControls(false);
                settings.setJavaScriptCanOpenWindowsAutomatically(true);
                settings.setAllowFileAccess(false);
                settings.setAllowContentAccess(false);
                settings.setMixedContentMode(WebSettings.MIXED_CONTENT_NEVER_ALLOW);

                webView.addJavascriptInterface(new JsBridge(), "AbpBridge");
                webView.setWebChromeClient(new WebChromeClient());
                webView.setWebViewClient(new WebViewClient() {
                    @Override
                    public boolean shouldOverrideUrlLoading(WebView view, WebResourceRequest request) {
                        if (request == null || request.getUrl() == null) {
                            return true;
                        }
                        Uri uri = request.getUrl();
                        String scheme = uri.getScheme() == null ? "" : uri.getScheme().toLowerCase(Locale.ROOT);
                        if (!"https".equals(scheme)) {
                            // Suppress bilibili:// deep links so WebView stays on web login.
                            return true;
                        }
                        captureAuthFromRedirectUri(uri);
                        String host = uri.getHost() == null ? "" : uri.getHost().toLowerCase(Locale.ROOT);
                        if (!isAllowedLoginHost(host)) {
                            Log.w(TAG, "blocked_nav host=" + host);
                            return true;
                        }
                        return false;
                    }

                    @Override
                    public void onPageFinished(WebView view, String url) {
                        PAGE_LOADING.set(false);
                        if (url != null) {
                            try {
                                Uri u = Uri.parse(url);
                                captureAuthFromRedirectUri(u);
                                Log.i(TAG, "page_finished host=" + (u.getHost() == null ? "" : u.getHost())
                                        + " path=" + (u.getPath() == null ? "" : u.getPath()));
                            } catch (Throwable ignored) { }
                        }
                        CookieManager.getInstance().flush();
                        injectInputHookOnUiThread();
                    }

                    @Override
                    public boolean onRenderProcessGone(WebView view, RenderProcessGoneDetail detail) {
                        Log.w(TAG, "render_process_gone didCrash=" + (detail != null && detail.didCrash()));
                        close(false);
                        return true;
                    }
                });

                FrameLayout.LayoutParams wvLp = new FrameLayout.LayoutParams(VIEW_WIDTH, VIEW_HEIGHT);
                holderView.addView(webView, wvLp);
                activity.addContentView(holderView, new ViewGroup.LayoutParams(VIEW_WIDTH, VIEW_HEIGHT));

                int wSpec = View.MeasureSpec.makeMeasureSpec(VIEW_WIDTH, View.MeasureSpec.EXACTLY);
                int hSpec = View.MeasureSpec.makeMeasureSpec(VIEW_HEIGHT, View.MeasureSpec.EXACTLY);
                holderView.measure(wSpec, hSpec);
                holderView.layout(0, 0, VIEW_WIDTH, VIEW_HEIGHT);

                synchronized (BITMAP_LOCK) {
                    drawBitmap = Bitmap.createBitmap(VIEW_WIDTH, VIEW_HEIGHT, Bitmap.Config.ARGB_8888);
                    drawCanvas = new Canvas(drawBitmap);
                    encodeBitmap = Bitmap.createBitmap(VIEW_WIDTH, VIEW_HEIGHT, Bitmap.Config.ARGB_8888);
                }

                webView.loadUrl(LOGIN_URL);
                MAIN_HANDLER.removeCallbacks(CAPTURE_TICK);
                MAIN_HANDLER.postDelayed(CAPTURE_TICK, 80L);
            } catch (Throwable t) {
                PAGE_LOADING.set(false);
                Log.w(TAG, "open_failed err=" + t.getClass().getSimpleName());
            }
        });
    }

    public static void reload() {
        MAIN_HANDLER.post(() -> {
            if (webView != null && OPEN.get()) {
                PAGE_LOADING.set(true);
                REDIRECT_AUTH_COOKIES.set("");
                PARTIAL_AUTH_FIRST_SEEN_MS.set(0L);
                webView.loadUrl(LOGIN_URL);
            }
        });
    }

    public static void close(final boolean wipeWebViewCookies) {
        OPEN.set(false);
        PAGE_LOADING.set(false);
        LATEST_JPEG.set(null);
        FOCUS_JSON.set("");
        REDIRECT_AUTH_COOKIES.set("");
        PARTIAL_AUTH_FIRST_SEEN_MS.set(0L);
        MAIN_HANDLER.post(() -> destroyOnUiThread(wipeWebViewCookies));
    }

    public static int getWidth() {
        return VIEW_WIDTH;
    }

    public static int getHeight() {
        return VIEW_HEIGHT;
    }

    public static boolean isLoading() {
        return PAGE_LOADING.get();
    }

    public static byte[] takeFrameJpeg() {
        byte[] frame = LATEST_JPEG.getAndSet(null);
        return frame != null ? frame : new byte[0];
    }

    public static String takeFrameJpegBase64() {
        byte[] frame = LATEST_JPEG.getAndSet(null);
        if (frame == null || frame.length == 0) {
            return "";
        }
        return Base64.encodeToString(frame, Base64.NO_WRAP);
    }

    public static String pollInputFocusJson() {
        String val = FOCUS_JSON.getAndSet("");
        return val != null ? val : "";
    }

    public static void dispatchTouch(final int action, final float normX, final float normY) {
        if (!OPEN.get()) return;
        final float px = Math.max(0f, Math.min(VIEW_WIDTH - 1f, normX * VIEW_WIDTH));
        final float py = Math.max(0f, Math.min(VIEW_HEIGHT - 1f, normY * VIEW_HEIGHT));
        MAIN_HANDLER.post(() -> {
            if (webView == null || !OPEN.get()) return;
            long now = SystemClock.uptimeMillis();
            int motionAction;
            if (action == 0) {
                touchDownTimeMs = now;
                motionAction = MotionEvent.ACTION_DOWN;
            } else {
                if (touchDownTimeMs <= 0L) return;
                if (action == 1) motionAction = MotionEvent.ACTION_MOVE;
                else if (action == 2) motionAction = MotionEvent.ACTION_UP;
                else if (action == 3) motionAction = MotionEvent.ACTION_CANCEL;
                else return;
            }
            MotionEvent ev = MotionEvent.obtain(touchDownTimeMs, now, motionAction, px, py, 0);
            if (motionAction == MotionEvent.ACTION_UP || motionAction == MotionEvent.ACTION_CANCEL)
                touchDownTimeMs = 0L;
            try {
                webView.dispatchTouchEvent(ev);
            } finally {
                ev.recycle();
            }
            if (motionAction == MotionEvent.ACTION_UP) {
                MAIN_HANDLER.postDelayed(BiliWebLoginBridge::injectInputHookOnUiThread, 90L);
            }
        });
    }

    public static void scrollBy(final int deltaY) {
        if (!OPEN.get()) return;
        MAIN_HANDLER.post(() -> {
            if (webView != null && OPEN.get()) {
                int target = Math.max(0, webView.getScrollY() + deltaY);
                webView.scrollTo(0, target);
            }
        });
    }

    public static void setFocusedInputValue(final String text) {
        if (!OPEN.get()) return;
        final String safeJson = JSONObject.quote(text == null ? "" : text);
        MAIN_HANDLER.post(() -> {
            if (webView == null || !OPEN.get()) return;
            String js = "(function(val){"
                    + "var el = window.__abpLastEditableInput;"
                    + "if(!el || !document.contains(el)) return;"
                    + "var t = (el.type||'text').toLowerCase();"
                    + "if(t==='number' || t==='tel') val = val.replace(/\\s+/g, '');"
                    + "el.composing = false;"
                    + "var desc = Object.getOwnPropertyDescriptor(window.HTMLInputElement.prototype, 'value');"
                    + "if(desc && desc.set) desc.set.call(el, val); else el.value = val;"
                    + "el.dispatchEvent(new Event('input', {bubbles:true}));"
                    + "el.dispatchEvent(new Event('change', {bubbles:true}));"
                    + "})(" + safeJson + ");";
            webView.evaluateJavascript(js, null);
        });
    }

    /**
     * Checks CookieManager and cross-domain SSO redirect parameters for authenticated Bilibili
     * cookies (SESSDATA + DedeUserID, waiting briefly for bili_jct so CSRF cookies aren't missed).
     * Never logs cookie contents.
     */
    public static String pollAuthCookies() {
        if (!OPEN.get()) return "";
        try {
            CookieManager cm = CookieManager.getInstance();
            Map<String, String> jar = new LinkedHashMap<>();
            collectCookiesInto(jar, cm.getCookie("https://www.bilibili.com"));
            collectCookiesInto(jar, cm.getCookie("https://m.bilibili.com"));
            collectCookiesInto(jar, cm.getCookie("https://api.bilibili.com"));
            collectCookiesInto(jar, cm.getCookie("https://passport.bilibili.com"));
            collectCookiesInto(jar, REDIRECT_AUTH_COOKIES.get());

            String sess = jar.get("SESSDATA");
            if (sess == null || sess.isEmpty()) {
                PARTIAL_AUTH_FIRST_SEEN_MS.set(0L);
                return "";
            }
            String uid = jar.get("DedeUserID");
            String csrf = jar.get("bili_jct");
            if (uid == null || uid.isEmpty() || csrf == null || csrf.isEmpty()) {
                long now = SystemClock.uptimeMillis();
                long first = PARTIAL_AUTH_FIRST_SEEN_MS.get();
                if (first == 0L) {
                    PARTIAL_AUTH_FIRST_SEEN_MS.compareAndSet(0L, now);
                    return "";
                }
                if (now - first < 1600L) {
                    return "";
                }
            }
            StringBuilder sb = new StringBuilder();
            for (Map.Entry<String, String> e : jar.entrySet()) {
                if (sb.length() > 0) sb.append("; ");
                sb.append(e.getKey()).append('=').append(e.getValue());
            }
            return sb.toString();
        } catch (Throwable ignored) { }
        return "";
    }

    private static void seedVisitorCookies(CookieManager cm, String seedHeader) {
        if (cm == null || seedHeader == null || seedHeader.trim().isEmpty()) return;
        String[] parts = seedHeader.split(";");
        for (String raw : parts) {
            String trimmed = raw.trim();
            int eq = trimmed.indexOf('=');
            if (eq <= 0) continue;
            String k = trimmed.substring(0, eq).trim();
            String v = trimmed.substring(eq + 1).trim();
            if (k.isEmpty() || v.isEmpty()) continue;
            String setLine = k + "=" + v + "; Domain=.bilibili.com; Path=/; Secure";
            cm.setCookie("https://www.bilibili.com", setLine);
            cm.setCookie("https://passport.bilibili.com", setLine);
        }
    }

    private static void captureAuthFromRedirectUri(Uri uri) {
        if (uri == null || uri.getEncodedQuery() == null) return;
        try {
            String sess = uri.getQueryParameter("SESSDATA");
            if (sess == null || sess.isEmpty()) {
                return;
            }
            // RFC 6265 / Bilibili SESSDATA requires commas to remain percent-encoded (%2C).
            String normalizedSess = sess.replace(",", "%2C");
            StringBuilder sb = new StringBuilder();
            sb.append("SESSDATA=").append(normalizedSess);
            String uid = uri.getQueryParameter("DedeUserID");
            if (uid != null && !uid.trim().isEmpty()) {
                sb.append("; DedeUserID=").append(uid.trim());
            }
            String[] extraKeys = {"bili_jct", "DedeUserID__ckMd5", "sid"};
            for (String key : extraKeys) {
                String val = uri.getQueryParameter(key);
                if (val != null && !val.trim().isEmpty()) {
                    sb.append("; ").append(key).append('=').append(val.trim());
                }
            }
            REDIRECT_AUTH_COOKIES.set(sb.toString());
            Log.i(TAG, "captured_sso_redirect_auth");
        } catch (Throwable ignored) { }
    }

    private static void collectCookiesInto(Map<String, String> target, String header) {
        if (header == null || header.isEmpty()) return;
        String[] parts = header.split(";");
        for (String raw : parts) {
            String trimmed = raw.trim();
            int eq = trimmed.indexOf('=');
            if (eq <= 0) continue;
            String k = trimmed.substring(0, eq).trim();
            String v = trimmed.substring(eq + 1).trim();
            if (k.isEmpty() || v.isEmpty()) continue;
            if ("SESSDATA".equalsIgnoreCase(k) && v.indexOf(',') >= 0) {
                v = v.replace(",", "%2C");
            }
            target.put(k, v);
        }
    }

    private static boolean isAllowedLoginHost(String host) {
        if (host == null || host.isEmpty()) return false;
        return "bilibili.com".equals(host)
                || host.endsWith(".bilibili.com")
                || "bilibili.tv".equals(host)
                || host.endsWith(".bilibili.tv")
                || "biligame.com".equals(host)
                || host.endsWith(".biligame.com")
                || "biligame.cn".equals(host)
                || host.endsWith(".biligame.cn")
                || "biliapi.net".equals(host)
                || host.endsWith(".biliapi.net")
                || "hdslb.com".equals(host)
                || host.endsWith(".hdslb.com")
                || "geetest.com".equals(host)
                || host.endsWith(".geetest.com")
                || "geevisit.com".equals(host)
                || host.endsWith(".geevisit.com")
                || "gsensebot.com".equals(host)
                || host.endsWith(".gsensebot.com")
                || "gtimg.com".equals(host)
                || host.endsWith(".gtimg.com")
                || "alicdn.com".equals(host)
                || host.endsWith(".alicdn.com");
    }

    private static void injectInputHookOnUiThread() {
        if (webView == null || !OPEN.get()) return;
        String js = "(function(){"
                + "try{"
                + "  if(location.hostname.indexOf('passport.bilibili.com')!==-1 && !document.getElementById('__abp_fit')){"
                + "    var st = document.createElement('style');"
                + "    st.id = '__abp_fit';"
                + "    st.textContent = 'html{font-size:42px !important;}body{max-width:440px !important;margin:0 auto !important;}';"
                + "    (document.head || document.documentElement).appendChild(st);"
                + "  }"
                + "}catch(_){}"
                + "if(window.__abpHooked) return;"
                + "window.__abpHooked = true;"
                + "function isEditable(el){"
                + "  if(!el || (el.tagName!=='INPUT' && el.tagName!=='TEXTAREA')) return false;"
                + "  if(el.disabled || el.readOnly) return false;"
                + "  var t = (el.type||'text').toLowerCase();"
                + "  return t!=='hidden' && t!=='checkbox' && t!=='radio' && t!=='submit' && t!=='button' && t!=='file';"
                + "}"
                + "document.addEventListener('click', function(e){"
                + "  var raw = e.target;"
                + "  if(!raw) return;"
                + "  if(raw.closest && raw.closest('[class*=\"geetest\"], [id*=\"geetest\"], [class*=\"captcha\"]')){"
                + "    if(window.__abpActiveInput && window.__abpActiveInput.blur){ try{ window.__abpActiveInput.blur(); }catch(_){} }"
                + "    window.__abpActiveInput = null;"
                + "    if(window.AbpBridge && window.AbpBridge.onNonInputTap) window.AbpBridge.onNonInputTap();"
                + "    return;"
                + "  }"
                + "  var el = isEditable(raw) ? raw : null;"
                + "  if(!el && raw.closest){"
                + "    if(!raw.closest('.cnt__close, .close_icon, .risk-item-after, .risk-item-after-disable, .form-btn, .login-type-toggle, a, button')){"
                + "      var wrap = raw.closest('.account-input-dom, .risk-item-input');"
                + "      if(wrap){"
                + "        var cand = wrap.querySelector('input, textarea');"
                + "        if(isEditable(cand)) el = cand;"
                + "      }"
                + "    }"
                + "  }"
                + "  if(el){"
                + "    window.__abpActiveInput = el;"
                + "    window.__abpLastEditableInput = el;"
                + "    try{ el.focus(); }catch(_){}"
                + "    if(window.AbpBridge) window.AbpBridge.onInputFocus((el.type||'text').toLowerCase(), el.placeholder||'', el.value||'');"
                + "  } else {"
                + "    if(window.__abpActiveInput && window.__abpActiveInput.blur){ try{ window.__abpActiveInput.blur(); }catch(_){} }"
                + "    window.__abpActiveInput = null;"
                + "    if(window.AbpBridge && window.AbpBridge.onNonInputTap) window.AbpBridge.onNonInputTap();"
                + "  }"
                + "}, true);"
                + "})();";
        webView.evaluateJavascript(js, null);
    }

    private static void captureFrameOnUiThread() {
        if (webView == null || ENCODING.get()) return;
        synchronized (BITMAP_LOCK) {
            if (drawBitmap == null || drawCanvas == null || encodeBitmap == null) return;
            if (webView.getWidth() != VIEW_WIDTH || webView.getHeight() != VIEW_HEIGHT) {
                int wSpec = View.MeasureSpec.makeMeasureSpec(VIEW_WIDTH, View.MeasureSpec.EXACTLY);
                int hSpec = View.MeasureSpec.makeMeasureSpec(VIEW_HEIGHT, View.MeasureSpec.EXACTLY);
                holderView.measure(wSpec, hSpec);
                holderView.layout(0, 0, VIEW_WIDTH, VIEW_HEIGHT);
            }
            drawCanvas.drawColor(Color.WHITE);
            int scrollX = webView.getScrollX();
            int scrollY = webView.getScrollY();
            drawCanvas.save();
            drawCanvas.translate(-scrollX, -scrollY);
            webView.draw(drawCanvas);
            drawCanvas.restore();

            Canvas copyCanvas = new Canvas(encodeBitmap);
            copyCanvas.drawBitmap(drawBitmap, 0f, 0f, null);
        }
        ENCODING.set(true);
        ENCODE_POOL.execute(() -> {
            try {
                byte[] jpeg = null;
                synchronized (BITMAP_LOCK) {
                    if (encodeBitmap != null && !encodeBitmap.isRecycled()) {
                        ByteArrayOutputStream baos = new ByteArrayOutputStream(32768);
                        encodeBitmap.compress(Bitmap.CompressFormat.JPEG, 86, baos);
                        jpeg = baos.toByteArray();
                    }
                }
                if (jpeg != null && jpeg.length > 0 && OPEN.get()) {
                    LATEST_JPEG.set(jpeg);
                }
            } catch (Throwable ignored) {
            } finally {
                ENCODING.set(false);
            }
        });
    }

    private static void destroyOnUiThread(boolean wipeCookies) {
        touchDownTimeMs = 0L;
        MAIN_HANDLER.removeCallbacks(CAPTURE_TICK);
        if (webView != null) {
            try {
                webView.stopLoading();
                webView.onPause();
                webView.setWebChromeClient(null);
                webView.setWebViewClient(TEARDOWN_CLIENT);
                webView.removeJavascriptInterface("AbpBridge");
            } catch (Throwable ignored) { }
        }
        if (holderView != null) {
            try {
                ViewGroup parent = (ViewGroup) holderView.getParent();
                if (parent != null) {
                    parent.removeView(holderView);
                }
                holderView.removeAllViews();
            } catch (Throwable ignored) { }
            holderView = null;
        }
        if (webView != null) {
            try {
                webView.removeAllViews();
                webView.destroy();
            } catch (Throwable ignored) { }
            webView = null;
        }
        if (wipeCookies) {
            try {
                CookieManager cm = CookieManager.getInstance();
                cm.removeAllCookies(null);
                cm.flush();
            } catch (Throwable ignored) { }
        }
        synchronized (BITMAP_LOCK) {
            drawCanvas = null;
            if (drawBitmap != null) {
                drawBitmap.recycle();
                drawBitmap = null;
            }
            if (encodeBitmap != null) {
                encodeBitmap.recycle();
                encodeBitmap = null;
            }
        }
    }
}
