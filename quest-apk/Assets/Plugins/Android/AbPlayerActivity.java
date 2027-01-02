package com.abplayer.xr;

import android.content.ClipData;
import android.content.ContentResolver;
import android.content.Intent;
import android.content.pm.ActivityInfo;
import android.net.Uri;
import android.os.Build;
import android.os.Bundle;
import android.util.Log;
import android.view.KeyEvent;
import com.unity3d.player.UnityPlayer;
import com.unity3d.player.UnityPlayerActivity;
import java.net.URI;
import java.util.Locale;
import java.util.concurrent.atomic.AtomicInteger;
import org.json.JSONObject;

/**
 * Single-instance immersive Quest / Horizon OS Activity handling both normal VR launcher starts
 * and external video launches (ACTION_VIEW + abplayer://play) across cold start and hot onNewIntent.
 */
public class AbPlayerActivity extends UnityPlayerActivity {
    private static final String TAG = "AbPlayerActivity";
    private static final String EXTRA_LAUNCH_HANDLED = "com.abplayer.xr.EXTRA_EXTERNAL_LAUNCH_HANDLED";
    private static final String STATE_LAST_HANDLED_FP = "com.abplayer.xr.STATE_LAST_HANDLED_FP";
    private static final Object LOCK = new Object();
    private static final AtomicInteger NEXT_DELIVERY_ID = new AtomicInteger(0);

    private static int pendingDeliveryId = 0;
    private static String pendingLaunchJson = "";
    private static int lastConsumedDeliveryId = 0;
    private static int pendingConfigDeliveryId = 0;
    private static String pendingConfigJson = "";
    private static int lastConsumedConfigDeliveryId = 0;
    private static String unityReceiver = "";
    private static boolean unityReady = false;
    private static volatile int pairingPromptId = 0;

    private String lastHandledIntentFingerprint = "";

    @Override
    protected void onCreate(Bundle savedInstanceState) {
        super.onCreate(savedInstanceState);
        boolean pico = "pico".equalsIgnoreCase(Build.BRAND) || "pico".equalsIgnoreCase(Build.MANUFACTURER);
        if (Build.VERSION.SDK_INT >= 26 && getWindow() != null && (!pico || DecodeCapabilities.isB3110Device())) {
            // ActivityInfo.COLOR_MODE_HDR (2) on API 34+, fallback COLOR_MODE_WIDE_COLOR_GAMUT (1)
            // so wide-gamut / HDR Micro-OLED headsets (e.g. PICO Space Pro B3110) stay in Display P3/HDR.
            try {
                getWindow().setColorMode(Build.VERSION.SDK_INT >= 34 ? 2 : ActivityInfo.COLOR_MODE_WIDE_COLOR_GAMUT);
            } catch (RuntimeException e) {
                try {
                    getWindow().setColorMode(ActivityInfo.COLOR_MODE_WIDE_COLOR_GAMUT);
                } catch (RuntimeException ignored) { }
            }
        }
        if (savedInstanceState != null) {
            lastHandledIntentFingerprint = savedInstanceState.getString(STATE_LAST_HANDLED_FP, "");
        }
        handleIncomingIntent(getIntent(), false, savedInstanceState != null);
    }

    @Override
    protected void onSaveInstanceState(Bundle outState) {
        super.onSaveInstanceState(outState);
        if (outState != null && lastHandledIntentFingerprint != null && !lastHandledIntentFingerprint.isEmpty()) {
            outState.putString(STATE_LAST_HANDLED_FP, lastHandledIntentFingerprint);
        }
    }

    @Override
    public void onActivityResult(int requestCode, int resultCode, Intent data) {
        if (!ExternalProviderBridge.onWakeResult(this, requestCode, resultCode)) {
            super.onActivityResult(requestCode, resultCode, data);
        }
    }

    @Override
    protected void onNewIntent(Intent intent) {
        super.onNewIntent(intent);
        setIntent(intent);
        handleIncomingIntent(intent, true, false);
    }

    private void tryTakePersistableReadPermission(Intent intent) {
        if (intent == null) return;
        int flags = intent.getFlags();
        if ((flags & Intent.FLAG_GRANT_PERSISTABLE_URI_PERMISSION) == 0) return;
        int takeFlags = flags & Intent.FLAG_GRANT_READ_URI_PERMISSION;
        if (takeFlags == 0) takeFlags = Intent.FLAG_GRANT_READ_URI_PERMISSION;
        ContentResolver resolver = getContentResolver();
        if (resolver == null) return;

        Uri data = intent.getData();
        if (data != null && "content".equalsIgnoreCase(data.getScheme())) {
            try {
                resolver.takePersistableUriPermission(data, takeFlags);
            } catch (RuntimeException e) {
                Log.d(TAG, "Persistable URI permission unavailable for data URI: " + e.getClass().getSimpleName());
            }
        }
        ClipData clip = intent.getClipData();
        if (clip != null) {
            for (int i = 0; i < clip.getItemCount(); i++) {
                ClipData.Item item = clip.getItemAt(i);
                Uri clipUri = item == null ? null : item.getUri();
                if (clipUri != null && "content".equalsIgnoreCase(clipUri.getScheme())) {
                    try {
                        resolver.takePersistableUriPermission(clipUri, takeFlags);
                    } catch (RuntimeException e) {
                        Log.d(TAG, "Persistable URI permission unavailable for clip URI: " + e.getClass().getSimpleName());
                    }
                }
            }
        }
    }

    private static String requestFingerprint(ExternalLaunchParser.ParsedRequest request) {
        if (request == null) return "";
        return request.action + "|" + request.videoUrl + "|" + request.audioUrl + "|"
            + request.startPositionMs + "|" + request.title;
    }

    private void handleIncomingIntent(Intent intent, boolean fromNewIntent, boolean isRecreation) {
        if (intent == null) return;
        if (!fromNewIntent) {
            try {
                if (intent.getBooleanExtra(EXTRA_LAUNCH_HANDLED, false)) {
                    return;
                }
            } catch (RuntimeException ignored) { }
        }

        if (tryHandleConfigDeepLink(intent, fromNewIntent)) {
            return;
        }

        ExternalLaunchParser.ParsedRequest request = ExternalLaunchParser.parseIntent(intent, 0);
        if (request == null) return;

        String fingerprint = requestFingerprint(request);
        if (!fromNewIntent && isRecreation && !lastHandledIntentFingerprint.isEmpty()
                && lastHandledIntentFingerprint.equals(fingerprint)) {
            Log.d(TAG, "Skipping replayed external launch on activity recreation");
            return;
        }

        tryTakePersistableReadPermission(intent);
        try {
            intent.putExtra(EXTRA_LAUNCH_HANDLED, true);
        } catch (RuntimeException ignored) { }
        lastHandledIntentFingerprint = fingerprint;

        int deliveryId = NEXT_DELIVERY_ID.incrementAndGet();
        request.deliveryId = deliveryId;
        String json = request.toJson();
        String receiverToNotify = null;
        synchronized (LOCK) {
            pendingDeliveryId = deliveryId;
            pendingLaunchJson = json;
            if (unityReady && !unityReceiver.isEmpty()) {
                receiverToNotify = unityReceiver;
            }
        }
        Log.i(TAG, "external_launch_queued deliveryId=" + deliveryId
            + " hot=" + fromNewIntent
            + " dual=" + !request.audioUrl.isEmpty()
            + " startMs=" + request.startPositionMs
            + " subs=" + request.subtitles.size());
        if (receiverToNotify != null) {
            try {
                UnityPlayer.UnitySendMessage(receiverToNotify, "OnExternalLaunchJson", json);
            } catch (RuntimeException e) {
                Log.w(TAG, "UnitySendMessage deferred to polling", e);
            }
        }
    }

    public static void RegisterUnityReceiver(String gameObjectName) {
        synchronized (LOCK) {
            unityReceiver = gameObjectName == null ? "" : gameObjectName.trim();
            unityReady = !unityReceiver.isEmpty();
        }
    }

    public static boolean HasPendingLaunch() {
        synchronized (LOCK) {
            return pendingDeliveryId > lastConsumedDeliveryId
                && pendingLaunchJson != null
                && !pendingLaunchJson.isEmpty();
        }
    }

    public static String TakePendingLaunchJson() {
        synchronized (LOCK) {
            if (pendingDeliveryId <= lastConsumedDeliveryId
                || pendingLaunchJson == null
                || pendingLaunchJson.isEmpty()) {
                return "";
            }
            lastConsumedDeliveryId = pendingDeliveryId;
            String out = pendingLaunchJson;
            pendingLaunchJson = "";
            return out;
        }
    }

    public static void AcknowledgeLaunch(int deliveryId) {
        synchronized (LOCK) {
            if (deliveryId > lastConsumedDeliveryId) {
                lastConsumedDeliveryId = deliveryId;
            }
            if (deliveryId >= pendingDeliveryId) {
                pendingLaunchJson = "";
            }
        }
    }

    public static boolean HasPendingConfig() {
        synchronized (LOCK) {
            return pendingConfigDeliveryId > lastConsumedConfigDeliveryId
                && pendingConfigJson != null
                && !pendingConfigJson.isEmpty();
        }
    }

    public static String TakePendingConfigJson() {
        synchronized (LOCK) {
            if (pendingConfigDeliveryId <= lastConsumedConfigDeliveryId
                || pendingConfigJson == null
                || pendingConfigJson.isEmpty()) {
                return "";
            }
            lastConsumedConfigDeliveryId = pendingConfigDeliveryId;
            String out = pendingConfigJson;
            pendingConfigJson = "";
            return out;
        }
    }

    public static void AcknowledgeConfig(int deliveryId) {
        synchronized (LOCK) {
            if (deliveryId > lastConsumedConfigDeliveryId) {
                lastConsumedConfigDeliveryId = deliveryId;
            }
            if (deliveryId >= pendingConfigDeliveryId) {
                pendingConfigJson = "";
            }
        }
    }

    // Android controllers use the same visible buttons as headset rays. A delayed key
    // from an earlier prompt must never consent to a different pairing.
    public static void SetPairingPrompt(int deliveryId) {
        pairingPromptId = deliveryId;
    }

    @Override
    public boolean dispatchKeyEvent(KeyEvent event) {
        int prompt = pairingPromptId;
        if (prompt == 0) return super.dispatchKeyEvent(event);
        String action;
        switch (event.getKeyCode()) {
            case KeyEvent.KEYCODE_DPAD_LEFT: action = "left"; break;
            case KeyEvent.KEYCODE_DPAD_RIGHT: action = "right"; break;
            case KeyEvent.KEYCODE_DPAD_CENTER:
            case KeyEvent.KEYCODE_ENTER:
            case KeyEvent.KEYCODE_BUTTON_A: action = "select"; break;
            case KeyEvent.KEYCODE_ESCAPE:
            case KeyEvent.KEYCODE_BACK:
            case KeyEvent.KEYCODE_BUTTON_B: action = "back"; break;
            default: return super.dispatchKeyEvent(event);
        }
        if (event.getAction() == KeyEvent.ACTION_DOWN && event.getRepeatCount() == 0) {
            String receiver;
            synchronized (LOCK) { receiver = unityReceiver; }
            if (!receiver.isEmpty()) {
                UnityPlayer.UnitySendMessage(receiver, "OnPairingKey", prompt + ":" + action);
            }
        }
        return true;
    }

    /** abplayer-dist://config?url=<loopback-or-LAN-/pair>&code=<ephemeral-token>. */
    private boolean tryHandleConfigDeepLink(Intent intent, boolean fromNewIntent) {
        Uri data = intent.getData();
        if (data == null) return false;
        if (!"abplayer-dist".equalsIgnoreCase(data.getScheme())) return false;
        boolean valid = Intent.ACTION_VIEW.equals(intent.getAction()) && data.isHierarchical()
                && "config".equals(data.getEncodedAuthority()) && "".equals(data.getEncodedPath())
                && data.getFragment() == null && data.getQueryParameterNames().size() == 2
                && data.getQueryParameters("url").size() == 1 && data.getQueryParameters("code").size() == 1;
        String pairUrl = valid ? data.getQueryParameter("url") : null;
        String code = valid ? data.getQueryParameter("code") : null;
        valid = code != null && code.matches("[A-Za-z0-9._~-]{1,256}") && isAllowedPairingUrl(pairUrl);
        if (!valid) {
            Log.w(TAG, "Rejected invalid config pairing DeepLink");
        }
        try {
            intent.putExtra(EXTRA_LAUNCH_HANDLED, true);
            intent.setData(null);
        } catch (RuntimeException ignored) { }

        int deliveryId = NEXT_DELIVERY_ID.incrementAndGet();
        String json;
        try {
            JSONObject obj = new JSONObject();
            obj.put("deliveryId", deliveryId);
            if (valid) {
                obj.put("url", pairUrl);
                obj.put("code", code);
            } else {
                obj.put("error", "invalid_link");
            }
            json = obj.toString();
        } catch (Exception e) {
            return true;
        }

        String receiverToNotify = null;
        synchronized (LOCK) {
            pendingConfigDeliveryId = deliveryId;
            pendingConfigJson = json;
            if (unityReady && !unityReceiver.isEmpty()) {
                receiverToNotify = unityReceiver;
            }
        }
        Log.i(TAG, "config_sync_queued deliveryId=" + deliveryId + " hot=" + fromNewIntent);
        if (receiverToNotify != null) {
            try {
                UnityPlayer.UnitySendMessage(receiverToNotify, "OnExternalConfigJson", json);
            } catch (RuntimeException e) {
                Log.w(TAG, "OnExternalConfigJson deferred to polling", e);
            }
        }
        return true;
    }

    static boolean isAllowedPairingUrl(String rawUrl) {
        if (rawUrl == null || rawUrl.isEmpty() || rawUrl.length() > 512) return false;
        try {
            URI u = URI.create(rawUrl);
            String scheme = u.getScheme();
            if (scheme == null || (!"http".equalsIgnoreCase(scheme) && !"https".equalsIgnoreCase(scheme))) {
                return false;
            }
            if (u.getUserInfo() != null || u.getRawQuery() != null || u.getRawFragment() != null
                    || u.getPort() == 0 || u.getPort() > 65535) return false;
            String path = u.getRawPath();
            if (path == null || !"/pair".equals(path)) return false;
            String host = u.getHost();
            if (host == null || host.isEmpty()) return false;
            String lower = host.toLowerCase(Locale.ROOT);
            if ("127.0.0.1".equals(lower) || "localhost".equals(lower)) {
                return true;
            }
            String[] parts = lower.split("\\.");
            if (parts.length != 4) return false;
            int a = Integer.parseInt(parts[0]);
            int b = Integer.parseInt(parts[1]);
            int c = Integer.parseInt(parts[2]);
            int d = Integer.parseInt(parts[3]);
            if (a < 0 || a > 255 || b < 0 || b > 255 || c < 0 || c > 255 || d < 0 || d > 255) {
                return false;
            }
            // RFC 1918 private LAN only
            return a == 10 || (a == 192 && b == 168) || (a == 172 && b >= 16 && b <= 31);
        } catch (Exception ignored) {
            return false;
        }
    }
}
