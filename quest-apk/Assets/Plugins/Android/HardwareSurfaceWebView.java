package com.abplayer.xr;

import android.app.Activity;
import android.app.Presentation;
import android.content.Context;
import android.graphics.Color;
import android.graphics.drawable.ColorDrawable;
import android.hardware.display.DisplayManager;
import android.hardware.display.VirtualDisplay;
import android.os.Bundle;
import android.os.SystemClock;
import android.util.DisplayMetrics;
import android.util.Log;
import android.view.Display;
import android.view.Gravity;
import android.view.InputDevice;
import android.view.MotionEvent;
import android.view.Surface;
import android.view.View;
import android.view.ViewGroup;
import android.view.Window;
import android.view.WindowManager;
import android.view.inputmethod.EditorInfo;
import android.view.inputmethod.InputConnection;
import android.webkit.RenderProcessGoneDetail;
import android.webkit.WebChromeClient;
import android.webkit.WebView;
import android.webkit.WebViewClient;
import android.widget.FrameLayout;

/**
 * Hardware-accelerated Android VirtualDisplay + Presentation + WebView renderer targeting an
 * external Android Surface (OVROverlay / XR_KHR_android_surface_swapchain).
 *
 * Zero LAYER_TYPE_SOFTWARE, zero Bitmap/Canvas readback, zero JPEG polling: Chromium composites
 * directly into SurfaceFlinger/HWUI on the compositor swapchain at 60-90fps with native <video>/MSE
 * hardware decoding.
 */
final class HardwareSurfaceWebView {
    private static final String TAG = "ABPlayerBrowser";
    static final int DEFAULT_WIDTH = 3200;
    static final int DEFAULT_HEIGHT = 1800;
    // Keep the 1280x720 desktop layout at 2.5 physical pixels per CSS pixel.
    static final int DEFAULT_DENSITY_DPI = DisplayMetrics.DENSITY_400;
    private static final WebViewClient TEARDOWN_CLIENT = new WebViewClient() {
        @Override public boolean onRenderProcessGone(WebView view, RenderProcessGoneDetail detail) {
            return true;
        }
    };

    private final int densityDpi;
    private int width;
    private int height;
    private VirtualDisplay virtualDisplay;
    private BrowserPresentation presentation;
    private BrowserWebView webView;
    private FrameLayout rootLayout;
    private FrameLayout fullscreenContainer;
    private View fullscreenView;
    private WebChromeClient.CustomViewCallback fullscreenCallback;

    private long touchDownTime;
    private float lastPointerX;
    private float lastPointerY;
    private boolean closed;
    private final MotionEvent.PointerProperties[] mouse = { new MotionEvent.PointerProperties() };
    private final MotionEvent.PointerCoords[] coords = { new MotionEvent.PointerCoords() };
    private float pendingWheel;
    private boolean wheelScheduled;
    private final Runnable flushWheel = () -> {
        wheelScheduled = false;
        float delta = pendingWheel;
        pendingWheel = 0f;
        dispatchWheel(delta);
    };

    static final class BrowserWebView extends WebView {
        BrowserWebView(Context context) {
            super(context);
        }

        // Unity owns the Quest VR keyboard via TMP_InputField; never let Chromium summon an Android IME
        // on the VirtualDisplay window.
        @Override public boolean onCheckIsTextEditor() { return false; }
        @Override public InputConnection onCreateInputConnection(EditorInfo outAttrs) { return null; }
    }

    private final class BrowserPresentation extends Presentation {
        BrowserPresentation(Context outerContext, Display display) {
            super(outerContext, display, android.R.style.Theme_Black_NoTitleBar_Fullscreen);
        }

        @Override
        protected void onCreate(Bundle savedInstanceState) {
            super.onCreate(savedInstanceState);
            Window window = getWindow();
            if (window != null) {
                window.requestFeature(Window.FEATURE_NO_TITLE);
                window.setFlags(
                    WindowManager.LayoutParams.FLAG_HARDWARE_ACCELERATED,
                    WindowManager.LayoutParams.FLAG_HARDWARE_ACCELERATED);
                window.addFlags(
                    WindowManager.LayoutParams.FLAG_NOT_FOCUSABLE
                        | WindowManager.LayoutParams.FLAG_NOT_TOUCH_MODAL);
                window.setBackgroundDrawable(new ColorDrawable(0xFF101318));
                window.setDimAmount(0f);
            }

            Context displayCtx = getContext();
            rootLayout = new FrameLayout(displayCtx);
            rootLayout.setBackgroundColor(0xFF101318);
            rootLayout.setLayoutParams(new ViewGroup.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.MATCH_PARENT));

            webView = new BrowserWebView(displayCtx);
            webView.setLayerType(View.LAYER_TYPE_HARDWARE, null);
            webView.setBackgroundColor(Color.WHITE);
            webView.setHorizontalScrollBarEnabled(false);
            webView.setVerticalScrollBarEnabled(true);
            rootLayout.addView(webView, new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.MATCH_PARENT));

            fullscreenContainer = new FrameLayout(displayCtx);
            fullscreenContainer.setBackgroundColor(Color.BLACK);
            fullscreenContainer.setVisibility(View.GONE);
            rootLayout.addView(fullscreenContainer, new FrameLayout.LayoutParams(
                ViewGroup.LayoutParams.MATCH_PARENT,
                ViewGroup.LayoutParams.MATCH_PARENT));

            setContentView(rootLayout);
            if (window != null) {
                window.getDecorView().setPadding(0, 0, 0, 0);
                window.setLayout(width, height);
                WindowManager.LayoutParams lp = window.getAttributes();
                lp.gravity = Gravity.TOP | Gravity.START;
                lp.x = 0;
                lp.y = 0;
                lp.width = width;
                lp.height = height;
                window.setAttributes(lp);
            }
        }
    }

    HardwareSurfaceWebView(Activity activity, Surface surface, int w, int h, int dpi) {
        if (activity == null) throw new IllegalStateException("Activity unavailable");
        if (surface == null || !surface.isValid()) throw new IllegalArgumentException("Invalid OVROverlay Surface");

        width = clampDim(w, DEFAULT_WIDTH);
        height = clampDim(h, DEFAULT_HEIGHT);
        densityDpi = dpi > 0 ? dpi : DEFAULT_DENSITY_DPI;
        lastPointerX = width * 0.5f;
        lastPointerY = height * 0.5f;
        mouse[0].id = 0;
        mouse[0].toolType = MotionEvent.TOOL_TYPE_MOUSE;

        DisplayManager dm = (DisplayManager) activity.getSystemService(Context.DISPLAY_SERVICE);
        if (dm == null) throw new IllegalStateException("DisplayManager unavailable");

        int flags = DisplayManager.VIRTUAL_DISPLAY_FLAG_OWN_CONTENT_ONLY
            | DisplayManager.VIRTUAL_DISPLAY_FLAG_PRESENTATION;
        virtualDisplay = dm.createVirtualDisplay(
            "ABPlayerBrowserDisplay",
            width,
            height,
            densityDpi,
            surface,
            flags);
        if (virtualDisplay == null || virtualDisplay.getDisplay() == null) {
            releaseDisplayOnly();
            throw new IllegalStateException("Failed to create VirtualDisplay");
        }

        presentation = new BrowserPresentation(activity, virtualDisplay.getDisplay());
        presentation.show();
        if (webView == null) {
            destroy();
            throw new IllegalStateException("Failed to initialize WebView inside Presentation");
        }
        webView.onResume();
        Log.i(TAG, "HardwareSurfaceWebView ready: " + width + "x" + height + "@" + densityDpi
            + "dpi hwAccel=" + webView.isHardwareAccelerated());
    }

    private static int clampDim(int value, int fallback) {
        if (value < 320 || value > 4096) return fallback;
        return value;
    }

    WebView getWebView() { return webView; }
    boolean isHardwareAccelerated() { return webView != null && webView.isHardwareAccelerated(); }
    boolean isFullscreen() { return fullscreenView != null; }

    void setFlipY(boolean enabled) {
        // Both page and fullscreen draw through this parent. Input goes straight to the child.
        rootLayout.setScaleY(enabled ? -1f : 1f);
    }

    void rebindSurface(Surface surface, int newW, int newH) {
        if (closed || virtualDisplay == null || surface == null || !surface.isValid()) return;
        int targetW = clampDim(newW, width);
        int targetH = clampDim(newH, height);
        if (targetW != width || targetH != height) {
            width = targetW;
            height = targetH;
            virtualDisplay.resize(width, height, densityDpi);
            Window window = presentation != null ? presentation.getWindow() : null;
            if (window != null) window.setLayout(width, height);
        }
        virtualDisplay.setSurface(surface);
        if (webView != null) webView.invalidate();
    }

    void showCustomView(View view, WebChromeClient.CustomViewCallback callback) {
        if (closed || view == null || fullscreenContainer == null || webView == null) {
            if (callback != null) callback.onCustomViewHidden();
            return;
        }
        if (fullscreenView != null) {
            hideCustomView();
        }
        cancelInput();
        fullscreenView = view;
        fullscreenCallback = callback;
        fullscreenContainer.removeAllViews();
        fullscreenContainer.addView(view, new FrameLayout.LayoutParams(
            ViewGroup.LayoutParams.MATCH_PARENT,
            ViewGroup.LayoutParams.MATCH_PARENT));
        fullscreenContainer.setVisibility(View.VISIBLE);
        webView.setVisibility(View.INVISIBLE);
    }

    void hideCustomView() {
        cancelInput();
        View oldView = fullscreenView;
        WebChromeClient.CustomViewCallback oldCb = fullscreenCallback;
        fullscreenView = null;
        fullscreenCallback = null;
        if (fullscreenContainer != null) {
            if (oldView != null) fullscreenContainer.removeView(oldView);
            fullscreenContainer.removeAllViews();
            fullscreenContainer.setVisibility(View.GONE);
        }
        if (webView != null) {
            webView.setVisibility(View.VISIBLE);
        }
        if (oldCb != null) {
            try { oldCb.onCustomViewHidden(); }
            catch (RuntimeException ignored) {}
        }
    }

    private View activeInputTarget() {
        return fullscreenView != null ? fullscreenView : webView;
    }

    void dispatchTouch(int action, float normX, float normY) {
        View target = activeInputTarget();
        if (closed || target == null) return;
        long now = SystemClock.uptimeMillis();
        int kind;
        switch (action) {
            case 0:
                touchDownTime = now;
                kind = MotionEvent.ACTION_DOWN;
                break;
            case 1:
                kind = MotionEvent.ACTION_MOVE;
                break;
            case 2:
                kind = MotionEvent.ACTION_UP;
                break;
            case 3:
                kind = MotionEvent.ACTION_CANCEL;
                break;
            default:
                return;
        }
        if (touchDownTime == 0L) return;
        float px = Math.max(0f, Math.min(width - 1f, normX * width));
        float py = Math.max(0f, Math.min(height - 1f, normY * height));
        lastPointerX = px;
        lastPointerY = py;
        MotionEvent ev = MotionEvent.obtain(touchDownTime, now, kind, px, py, 0);
        ev.setSource(InputDevice.SOURCE_TOUCHSCREEN);
        if (action >= 2) touchDownTime = 0L;
        try {
            target.dispatchTouchEvent(ev);
        } finally {
            ev.recycle();
        }
    }

    void dispatchHover(float normX, float normY) {
        View target = activeInputTarget();
        if (closed || target == null) return;
        float px = Math.max(0f, Math.min(width - 1f, normX * width));
        float py = Math.max(0f, Math.min(height - 1f, normY * height));
        lastPointerX = px;
        lastPointerY = py;
        dispatchMouse(target, MotionEvent.ACTION_HOVER_MOVE, 0f);
    }

    void cancelInput() {
        if (wheelScheduled && rootLayout != null) rootLayout.removeCallbacks(flushWheel);
        wheelScheduled = false;
        pendingWheel = 0f;
        if (touchDownTime != 0L) dispatchTouch(3, lastPointerX / width, lastPointerY / height);
    }

    void queueWheel(float delta) {
        if (closed || rootLayout == null || !Float.isFinite(delta)) return;
        // Preserve travel when Unity and the virtual display tick at different rates.
        pendingWheel += delta;
        if (wheelScheduled) return;
        wheelScheduled = true;
        rootLayout.postOnAnimation(flushWheel);
    }

    private void dispatchWheel(float vScrollUnits) {
        View target = activeInputTarget();
        if (closed || target == null || !Float.isFinite(vScrollUnits) || Math.abs(vScrollUnits) < 1e-4f) return;
        dispatchMouse(target, MotionEvent.ACTION_SCROLL, vScrollUnits);
    }

    private void dispatchMouse(View target, int action, float vScrollUnits) {
        long now = SystemClock.uptimeMillis();
        coords[0].clear();
        coords[0].x = Math.max(0f, Math.min(width - 1f, lastPointerX));
        coords[0].y = Math.max(0f, Math.min(height - 1f, lastPointerY));
        if (action == MotionEvent.ACTION_SCROLL) coords[0].setAxisValue(MotionEvent.AXIS_VSCROLL, vScrollUnits);
        MotionEvent ev = MotionEvent.obtain(
            now, now, action, 1, mouse, coords,
            0, 0, 1f, 1f, 0, 0, InputDevice.SOURCE_MOUSE, 0);
        try {
            target.dispatchGenericMotionEvent(ev);
        } finally {
            ev.recycle();
        }
    }

    void scrollByPixels(int dy) {
        if (closed || dy == 0) return;
        // Positive dy scrolls down -> negative AXIS_VSCROLL in Android mouse wheel coordinates.
        dispatchWheel(-dy / 96f);
    }

    void destroy() {
        if (closed) return;
        closed = true;
        touchDownTime = 0L;
        hideCustomView();

        BrowserWebView oldView = webView;
        webView = null;
        if (oldView != null) {
            try {
                oldView.stopLoading();
                oldView.onPause();
                oldView.setWebChromeClient(null);
                // Keep a client that absorbs renderer exit during teardown so an async
                // RenderProcessGone callback never crashes the host process.
                oldView.setWebViewClient(TEARDOWN_CLIENT);
                if (rootLayout != null) rootLayout.removeView(oldView);
                oldView.removeAllViews();
                oldView.destroy();
            } catch (RuntimeException e) {
                Log.w(TAG, "Error destroying WebView: " + e.getMessage());
            }
        }

        BrowserPresentation oldPresentation = presentation;
        presentation = null;
        if (oldPresentation != null) {
            try {
                if (oldPresentation.isShowing()) oldPresentation.dismiss();
            } catch (RuntimeException ignored) {}
        }

        rootLayout = null;
        fullscreenContainer = null;
        releaseDisplayOnly();
    }

    private void releaseDisplayOnly() {
        VirtualDisplay oldDisplay = virtualDisplay;
        virtualDisplay = null;
        if (oldDisplay != null) {
            try { oldDisplay.setSurface(null); } catch (RuntimeException ignored) {}
            try { oldDisplay.release(); } catch (RuntimeException ignored) {}
        }
    }
}
