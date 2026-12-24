package com.abplayer.xr;

import android.app.Activity;
import android.content.ComponentName;
import android.content.Context;
import android.content.Intent;
import android.content.ServiceConnection;
import android.content.pm.ActivityInfo;
import android.content.pm.PackageManager;
import android.content.pm.ResolveInfo;
import android.content.pm.ServiceInfo;
import android.os.Build;
import android.os.Bundle;
import android.os.Handler;
import android.os.HandlerThread;
import android.os.IBinder;
import android.os.Looper;
import android.os.Message;
import android.os.Messenger;
import android.os.SystemClock;
import android.util.Log;
import java.net.URI;
import java.util.List;
import java.util.Locale;
import org.json.JSONArray;
import org.json.JSONObject;

/**
 * Discovers and binds optional standalone Android media-provider plugin APKs via standard
 * Bound Service + Messenger IPC (no dynamic .so/.dex loading from writable storage).
 *
 * Contract:
 * - Service intent action: com.abplayer.action.MEDIA_PROVIDER
 * - Optional service meta-data:
 *     com.abplayer.provider.label   (display name)
 *     com.abplayer.provider.dialect (default "tvcore-1")
 * - Client sends Message.what = MSG_GET_ENDPOINT (1) with replyTo Messenger.
 * - Provider replies with Message.what = MSG_ENDPOINT_READY (2) and Bundle:
 *     origin (required, loopback http://127.0.0.1:<port> | http://localhost:<port> | http://[::1]:<port>)
 *     mediaOrigin (optional, loopback origin for separate media proxy)
 *     dialect (optional, default "tvcore-1")
 *     authMode (optional, "none" | "bearer", default "bearer")
 *     token (optional, kept in memory only, never logged or persisted)
 *     label (optional)
 *     error (optional, non-empty indicates startup failure)
 * - Client may send Message.what = MSG_TRIM_MEMORY (3) when backgrounded or low memory.
 */
public final class ExternalProviderBridge {
    private static final String TAG = "ExtProviderBridge";
    public static final String ACTION_MEDIA_PROVIDER = "com.abplayer.action.MEDIA_PROVIDER";
    public static final String ACTION_MEDIA_PROVIDER_AUTH = "com.abplayer.action.MEDIA_PROVIDER_AUTH";
    private static final String ACTION_MEDIA_PROVIDER_WAKE = "com.abplayer.action.MEDIA_PROVIDER_WAKE";
    public static final String EXTRA_MODE_ID = "com.abplayer.extra.MODE_ID";
    private static final String META_LABEL = "com.abplayer.provider.label";
    private static final String META_DIALECT = "com.abplayer.provider.dialect";
    private static final String META_AUTH_MODES = "com.abplayer.provider.authModes";

    private static final int MSG_GET_ENDPOINT = 1;
    private static final int MSG_ENDPOINT_READY = 2;
    private static final int MSG_TRIM_MEMORY = 3;

    private static final Object LOCK = new Object();
    private static HandlerThread replyThread;
    private static Messenger replyMessenger;
    private static Context boundAppContext;
    private static ServiceConnection activeConn;
    private static Messenger serviceMessenger;
    private static long bindGeneration = 0L;
    private static long bindingStartedAt;
    private static int wakeRequestCode;
    private static boolean wakeForceRefresh;
    private static long lastWakeActivityAt;

    private static String state = "idle";
    private static String activePackage = "";
    private static String activeService = "";
    private static String activeLabel = "";
    private static String activeDialect = "tvcore-1";
    private static String activeOrigin = "";
    private static String activeMediaOrigin = "";
    private static String activeAuthMode = "bearer";
    private static String activeToken = "";
    private static String activeError = "";

    private ExternalProviderBridge() {}

    @SuppressWarnings("deprecation")
    private static List<ResolveInfo> queryProviderServices(PackageManager pm, Intent intent) {
        if (Build.VERSION.SDK_INT >= 33) {
            return pm.queryIntentServices(intent, PackageManager.ResolveInfoFlags.of(PackageManager.GET_META_DATA));
        }
        return pm.queryIntentServices(intent, PackageManager.GET_META_DATA);
    }

    @SuppressWarnings("deprecation")
    private static List<ResolveInfo> queryActivities(PackageManager pm, Intent intent) {
        if (Build.VERSION.SDK_INT >= 33) {
            return pm.queryIntentActivities(intent, PackageManager.ResolveInfoFlags.of(0));
        }
        return pm.queryIntentActivities(intent, 0);
    }

    private static ActivityInfo findExportedAuthActivity(PackageManager pm, String pkg) {
        return findProviderActivity(pm, pkg, ACTION_MEDIA_PROVIDER_AUTH);
    }

    private static ActivityInfo findProviderActivity(PackageManager pm, String pkg, String action) {
        if (pm == null || pkg == null || pkg.isEmpty()) {
            return null;
        }
        Intent intent = new Intent(action);
        intent.addCategory(Intent.CATEGORY_DEFAULT);
        intent.setPackage(pkg);
        intent.addFlags(Intent.FLAG_INCLUDE_STOPPED_PACKAGES);
        List<ResolveInfo> acts = queryActivities(pm, intent);
        if (acts == null) {
            return null;
        }
        for (ResolveInfo ri : acts) {
            if (ri != null && ri.activityInfo != null && ri.activityInfo.exported && ri.activityInfo.enabled
                    && pkg.equals(ri.activityInfo.packageName) && ri.activityInfo.name != null) {
                return ri.activityInfo;
            }
        }
        return null;
    }

    private static ActivityInfo resolveProviderAuthActivity(Context context, String packageName) {
        if (context == null) {
            return null;
        }
        String pkg = safeTrim(packageName);
        String selfPkg = context.getPackageName();
        if (pkg.isEmpty() || (selfPkg != null && selfPkg.equals(pkg))) {
            return null;
        }
        PackageManager pm = context.getApplicationContext().getPackageManager();
        Intent svcIntent = new Intent(ACTION_MEDIA_PROVIDER);
        svcIntent.setPackage(pkg);
        svcIntent.addFlags(Intent.FLAG_INCLUDE_STOPPED_PACKAGES);
        List<ResolveInfo> services = queryProviderServices(pm, svcIntent);
        boolean registered = false;
        if (services != null) {
            for (ResolveInfo ri : services) {
                if (ri != null && ri.serviceInfo != null && ri.serviceInfo.exported && ri.serviceInfo.enabled
                        && pkg.equals(ri.serviceInfo.packageName)) {
                    registered = true;
                    break;
                }
            }
        }
        return registered ? findExportedAuthActivity(pm, pkg) : null;
    }

    public static boolean canLaunchAuth(Context context, String packageName) {
        try {
            return resolveProviderAuthActivity(context, packageName) != null;
        } catch (Exception ex) {
            Log.w(TAG, "canLaunchAuth_failed err=" + ex.getClass().getSimpleName());
            return false;
        }
    }

    public static boolean launchAuth(Context context, String packageName, String modeId) {
        try {
            ActivityInfo ai = resolveProviderAuthActivity(context, packageName);
            if (ai == null) {
                return false;
            }
            Intent intent = new Intent(ACTION_MEDIA_PROVIDER_AUTH);
            intent.addCategory(Intent.CATEGORY_DEFAULT);
            intent.setComponent(new ComponentName(ai.packageName, ai.name));
            intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK | Intent.FLAG_ACTIVITY_CLEAR_TOP | Intent.FLAG_ACTIVITY_SINGLE_TOP);
            String mode = safeTrim(modeId);
            if (!mode.isEmpty() && mode.length() <= 64 && !hasControl(mode)) {
                intent.putExtra(EXTRA_MODE_ID, mode);
            }
            context.getApplicationContext().startActivity(intent);
            return true;
        } catch (Exception ex) {
            Log.w(TAG, "launchAuth_failed err=" + ex.getClass().getSimpleName());
            return false;
        }
    }

    public static String discoverProvidersJson(Context context) {
        JSONArray arr = new JSONArray();
        if (context == null) {
            return "[]";
        }
        try {
            PackageManager pm = context.getApplicationContext().getPackageManager();
            String selfPkg = context.getPackageName();
            Intent intent = new Intent(ACTION_MEDIA_PROVIDER);
            intent.addFlags(Intent.FLAG_INCLUDE_STOPPED_PACKAGES);
            List<ResolveInfo> list = queryProviderServices(pm, intent);
            if (list == null) {
                return "[]";
            }
            for (ResolveInfo ri : list) {
                if (ri == null || ri.serviceInfo == null) {
                    continue;
                }
                ServiceInfo si = ri.serviceInfo;
                if (!si.exported || !si.enabled || si.packageName == null || si.name == null) {
                    continue;
                }
                if (selfPkg != null && selfPkg.equals(si.packageName)) {
                    continue;
                }
                String label = "";
                String dialect = "tvcore-1";
                String authModesRaw = "";
                Bundle meta = si.metaData;
                if (meta != null) {
                    label = safeTrim(meta.getString(META_LABEL));
                    String d = safeTrim(meta.getString(META_DIALECT));
                    if (!d.isEmpty()) {
                        dialect = d.toLowerCase(Locale.ROOT);
                    }
                    authModesRaw = safeTrim(meta.getString(META_AUTH_MODES));
                }
                if (label.isEmpty()) {
                    CharSequence cs = ri.loadLabel(pm);
                    label = cs != null ? safeTrim(cs.toString()) : si.packageName;
                }
                if (label.length() > 64) {
                    label = label.substring(0, 64);
                }
                boolean hasAuthUi = findExportedAuthActivity(pm, si.packageName) != null;
                JSONArray authModes = new JSONArray();
                if (!authModesRaw.isEmpty()) {
                    for (String part : authModesRaw.split(",")) {
                        String m = safeTrim(part).toLowerCase(Locale.ROOT);
                        if (!m.isEmpty() && m.length() <= 64 && !hasControl(m)) {
                            authModes.put(m);
                        }
                    }
                }
                JSONObject obj = new JSONObject();
                obj.put("packageName", si.packageName);
                obj.put("serviceName", si.name);
                obj.put("label", label);
                obj.put("dialect", dialect);
                obj.put("hasAuthUi", hasAuthUi);
                if (authModes.length() > 0) {
                    obj.put("authModes", authModes);
                }
                arr.put(obj);
            }
        } catch (Exception ex) {
            Log.w(TAG, "discoverProviders_failed err=" + ex.getClass().getSimpleName());
        }
        return arr.toString();
    }

    private static void ensureReplyMessengerLocked() {
        if (replyMessenger != null) {
            return;
        }
        replyThread = new HandlerThread("abp-ext-provider-ipc");
        replyThread.setDaemon(true);
        replyThread.start();
        Handler handler = new Handler(replyThread.getLooper()) {
            @Override
            public void handleMessage(Message msg) {
                if (msg == null || msg.what != MSG_ENDPOINT_READY) {
                    return;
                }
                long gen = msg.arg1;
                Bundle data = msg.getData();
                if (data != null) {
                    data.setClassLoader(Bundle.class.getClassLoader());
                }
                handleEndpointReply(gen, data);
            }
        };
        replyMessenger = new Messenger(handler);
    }

    private static void handleEndpointReply(long replyGen, Bundle data) {
        synchronized (LOCK) {
            if (serviceMessenger == null) {
                return;
            }
            if (replyGen != 0) {
                if ((bindGeneration & 0x7fffffffL) != replyGen) {
                    return;
                }
            } else if (!"binding".equals(state)) {
                return;
            }
            if (data == null) {
                setErrorLocked("插件未返回有效端点");
                return;
            }
            String err = safeTrim(data.getString("error"));
            if (!err.isEmpty()) {
                setErrorLocked(err);
                return;
            }
            String origin = normalizeLoopbackOrigin(data.getString("origin"));
            if (origin.isEmpty()) {
                setErrorLocked("插件返回的地址不是有效的本机回环端点");
                return;
            }
            String rawMedia = safeTrim(data.getString("mediaOrigin"));
            String mediaOrigin = "";
            if (!rawMedia.isEmpty()) {
                mediaOrigin = normalizeLoopbackOrigin(rawMedia);
                if (mediaOrigin.isEmpty()) {
                    setErrorLocked("插件返回的媒体地址不是有效的本机回环端点");
                    return;
                }
            }
            String dialect = safeTrim(data.getString("dialect")).toLowerCase(Locale.ROOT);
            if (dialect.isEmpty()) {
                dialect = "tvcore-1";
            }
            String authMode = safeTrim(data.getString("authMode")).toLowerCase(Locale.ROOT);
            if (!"none".equals(authMode) && !"bearer".equals(authMode)) {
                authMode = "bearer";
            }
            String token = safeTrim(data.getString("token"));
            if (hasControl(token)) {
                setErrorLocked("插件返回的令牌包含非法字符");
                return;
            }
            String label = safeTrim(data.getString("label"));
            if (!label.isEmpty()) {
                activeLabel = label.length() > 64 ? label.substring(0, 64) : label;
            }
            activeOrigin = origin;
            activeMediaOrigin = mediaOrigin;
            activeDialect = dialect;
            activeAuthMode = authMode;
            activeToken = token;
            activeError = "";
            state = "ready";
        }
    }

    private static int nextGenTagLocked() {
        long gen = ++bindGeneration;
        int tag = (int) (gen & 0x7fffffffL);
        if (tag == 0) {
            gen = ++bindGeneration;
            tag = (int) (gen & 0x7fffffffL);
        }
        return tag;
    }

    // PICO can detach the Android service while leaving the loopback server and
    // Messenger alive. Sending another message alone won't restore a bound UID.
    private static boolean bindPicoLocked(Context context, String pkg, String svc, boolean forceRefresh) {
        boolean same = pkg.equals(activePackage) && svc.equals(activeService);
        if (same && wakeRequestCode != 0) return true;
        if (same && activeConn != null) {
            if ("binding".equals(state) && SystemClock.elapsedRealtime() - bindingStartedAt < 8000L) return true;
            if (!forceRefresh && "ready".equals(state) && serviceMessenger != null
                    && serviceMessenger.getBinder().isBinderAlive()) return true;

            // Register the replacement first. Dropping the last client of a healthy
            // service can stop its core and invalidate the current playback session.
            Context previousContext = boundAppContext;
            ServiceConnection previous = activeConn;
            activeConn = null;
            try {
                boolean bound = bindProvider(context, pkg, svc, true);
                Log.i(TAG, "provider_rebind pkg=" + pkg + " accepted=" + bound);
                return bound;
            } finally {
                releaseConnection(previousContext, previous);
            }
        }
        return bindProvider(context, pkg, svc, forceRefresh);
    }

    // PICO may reject a cold BIND_AUTO_CREATE. Only the selected provider can opt into
    // a foreground wake. Launch as an isolated NEW_TASK window via ApplicationContext
    // (matching launchAuth) instead of Activity.startActivityForResult so PICO Space OS
    // never forces AbPlayerActivity into onStop / XR_SESSION_STATE_STOPPING (black frame).
    public static boolean wasRecentlyWoken() {
        synchronized (LOCK) {
            return wakeRequestCode != 0 || (lastWakeActivityAt != 0L && SystemClock.elapsedRealtime() - lastWakeActivityAt < 2500L);
        }
    }

    public static boolean bindProviderWithWake(Context context, String packageName, String serviceName, boolean forceRefresh) {
        String pkg = safeTrim(packageName);
        String svc = safeTrim(serviceName);
        if (context == null || pkg.isEmpty() || svc.isEmpty()) return false;
        final Context appCtx = context.getApplicationContext();
        synchronized (LOCK) {
            if (bindPicoLocked(context, pkg, svc, forceRefresh)) return true;
            if (pkg.equals(appCtx.getPackageName())) return false;
            ActivityInfo info = findProviderActivity(appCtx.getPackageManager(), pkg, ACTION_MEDIA_PROVIDER_WAKE);
            if (info == null) {
                Log.w(TAG, "wake_unsupported pkg=" + pkg);
                return false;
            }
            Intent intent = new Intent(ACTION_MEDIA_PROVIDER_WAKE)
                    .setComponent(new ComponentName(pkg, info.name))
                    .addFlags(Intent.FLAG_ACTIVITY_NEW_TASK
                            | Intent.FLAG_ACTIVITY_NO_ANIMATION
                            | Intent.FLAG_ACTIVITY_EXCLUDE_FROM_RECENTS
                            | Intent.FLAG_INCLUDE_STOPPED_PACKAGES);
            final int code = 0x6000 | (int) ((++bindGeneration) & 0x0fff);
            wakeRequestCode = code;
            wakeForceRefresh = forceRefresh;
            lastWakeActivityAt = SystemClock.elapsedRealtime();
            activePackage = pkg;
            activeService = svc;
            state = "waking";
            activeError = "";
            final Handler ui = new Handler(Looper.getMainLooper());
            ui.post(() -> {
                synchronized (LOCK) {
                    if (wakeRequestCode != code) return;
                    try {
                        appCtx.startActivity(intent);
                        lastWakeActivityAt = SystemClock.elapsedRealtime();
                        Log.i(TAG, "wake_requested pkg=" + pkg + " mode=new_task");
                    } catch (RuntimeException ex) {
                        wakeRequestCode = 0;
                        setErrorLocked("无法打开插件启动页，请更新插件后重试");
                        Log.w(TAG, "wake_failed pkg=" + pkg + " err=" + ex.getClass().getSimpleName());
                        return;
                    }
                }
                final String savedPkg = pkg;
                final String savedSvc = svc;
                final boolean savedForce = forceRefresh;
                final long[] retryDelaysMs = new long[] {120L, 280L, 520L, 850L, 1300L, 1900L, 2700L, 3800L};
                for (int i = 0; i < retryDelaysMs.length; i++) {
                    final int attempt = i + 1;
                    final boolean isLast = (i == retryDelaysMs.length - 1);
                    ui.postDelayed(() -> {
                        synchronized (LOCK) {
                            if (wakeRequestCode != code) return;
                            boolean bound = bindProvider(appCtx, savedPkg, savedSvc, savedForce);
                            if (bound) {
                                wakeRequestCode = 0;
                                lastWakeActivityAt = SystemClock.elapsedRealtime();
                                Log.i(TAG, "wake_rebind pkg=" + savedPkg + " accepted=true attempt=" + attempt);
                            } else if (!isLast) {
                                wakeRequestCode = code;
                                wakeForceRefresh = savedForce;
                                activePackage = savedPkg;
                                activeService = savedSvc;
                                state = "waking";
                                activeError = "";
                            } else {
                                wakeRequestCode = 0;
                                Log.w(TAG, "wake_rebind pkg=" + savedPkg + " accepted=false attempts=" + attempt);
                                setErrorLocked("插件已唤醒，系统仍拒绝绑定服务");
                            }
                        }
                    }, retryDelaysMs[i]);
                }
            });
            ui.postDelayed(() -> {
                synchronized (LOCK) {
                    if (wakeRequestCode != code) return;
                    wakeRequestCode = 0;
                    setErrorLocked("等待插件前台启动超时，请重试");
                }
            }, 9000);
            return true;
        }
    }

    static boolean onWakeResult(Activity activity, int requestCode, int resultCode) {
        synchronized (LOCK) {
            if (wakeRequestCode == 0 || requestCode != wakeRequestCode) return false;
            wakeRequestCode = 0;
            lastWakeActivityAt = SystemClock.elapsedRealtime();
            if (resultCode != Activity.RESULT_OK) {
                setErrorLocked("插件前台启动失败或已取消，请重试");
            } else {
                // Exactly one ordinary bind. A second refusal must not reopen the activity.
                boolean bound = bindProvider(activity, activePackage, activeService, wakeForceRefresh);
                Log.i(TAG, "wake_rebind pkg=" + activePackage + " accepted=" + bound);
                if (!bound) setErrorLocked("插件已唤醒，系统仍拒绝绑定服务");
            }
            return true;
        }
    }

    public static boolean bindProvider(Context context, String packageName, String serviceName) {
        return bindProvider(context, packageName, serviceName, false);
    }

    public static boolean bindProvider(Context context, String packageName, String serviceName, boolean forceRefresh) {
        if (context == null) {
            return false;
        }
        String pkg = safeTrim(packageName);
        String svc = safeTrim(serviceName);
        if (pkg.isEmpty() || svc.isEmpty()) {
            return false;
        }
        Context appCtx = context.getApplicationContext();
        Messenger reuseTarget = null;
        Messenger reuseReply = null;
        long reuseGen = 0L;
        int reuseTag = 0;
        synchronized (LOCK) {
            boolean sameTarget = pkg.equals(activePackage) && svc.equals(activeService);
            boolean binderAlive = serviceMessenger != null && serviceMessenger.getBinder().isBinderAlive();
            if (!forceRefresh && sameTarget && ("binding".equals(state) || ("ready".equals(state) && binderAlive))) {
                return true;
            }
            if (forceRefresh && sameTarget && binderAlive && activeConn != null) {
                ensureReplyMessengerLocked();
                reuseTag = nextGenTagLocked();
                reuseGen = bindGeneration;
                reuseTarget = serviceMessenger;
                reuseReply = replyMessenger;
                state = "binding";
                activeError = "";
                activeOrigin = "";
                activeMediaOrigin = "";
                activeToken = "";
            }
        }
        if (reuseTarget != null) {
            try {
                Message req = Message.obtain(null, MSG_GET_ENDPOINT, reuseTag, 1);
                req.replyTo = reuseReply;
                reuseTarget.send(req);
                return true;
            } catch (Exception ex) {
                Log.w(TAG, "rehandshake_failed pkg=" + pkg + " err=" + ex.getClass().getSimpleName());
                synchronized (LOCK) {
                    if (bindGeneration != reuseGen) {
                        return true;
                    }
                    // Fall through to full unbind + rebind below.
                }
            }
        }
        synchronized (LOCK) {
            boolean binderAlive = serviceMessenger != null && serviceMessenger.getBinder().isBinderAlive();
            if (!forceRefresh && pkg.equals(activePackage) && svc.equals(activeService)
                    && ("binding".equals(state) || ("ready".equals(state) && binderAlive))) {
                return true;
            }
            unbindLocked();
            ensureReplyMessengerLocked();
            final int myGenTag = nextGenTagLocked();
            final long myGen = bindGeneration;
            final int myForceFlag = forceRefresh ? 1 : 0;
            activePackage = pkg;
            activeService = svc;
            state = "binding";
            bindingStartedAt = SystemClock.elapsedRealtime();
            activeError = "";
            activeOrigin = "";
            activeMediaOrigin = "";
            activeToken = "";
            boundAppContext = appCtx;

            ServiceConnection conn = new ServiceConnection() {
                @Override
                public void onServiceConnected(ComponentName name, IBinder service) {
                    Messenger target = new Messenger(service);
                    Messenger reply;
                    synchronized (LOCK) {
                        if (bindGeneration != myGen) {
                            return;
                        }
                        serviceMessenger = target;
                        reply = replyMessenger;
                    }
                    try {
                        Message req = Message.obtain(null, MSG_GET_ENDPOINT, myGenTag, myForceFlag);
                        req.replyTo = reply;
                        target.send(req);
                    } catch (Exception ex) {
                        synchronized (LOCK) {
                            if (bindGeneration == myGen) {
                                setErrorLocked("无法向插件服务发送握手消息");
                            }
                        }
                    }
                }

                @Override
                public void onServiceDisconnected(ComponentName name) {
                    synchronized (LOCK) {
                        if (bindGeneration == myGen) {
                            serviceMessenger = null;
                            activeToken = "";
                            setErrorLocked("插件服务连接已断开");
                        }
                    }
                }

                @Override
                public void onBindingDied(ComponentName name) {
                    synchronized (LOCK) {
                        if (bindGeneration == myGen) {
                            unbindLocked();
                            activePackage = pkg;
                            activeService = svc;
                            setErrorLocked("插件服务进程已终止");
                        }
                    }
                }

                @Override
                public void onNullBinding(ComponentName name) {
                    synchronized (LOCK) {
                        if (bindGeneration == myGen) {
                            unbindLocked();
                            activePackage = pkg;
                            activeService = svc;
                            setErrorLocked("插件服务拒绝绑定");
                        }
                    }
                }
            };
            activeConn = conn;
            try {
                Intent intent = new Intent(ACTION_MEDIA_PROVIDER);
                intent.addFlags(Intent.FLAG_INCLUDE_STOPPED_PACKAGES);
                intent.setComponent(new ComponentName(pkg, svc));
                boolean ok = appCtx.bindService(intent, conn, Context.BIND_AUTO_CREATE);
                if (!ok) {
                    unbindLocked();
                    activePackage = pkg;
                    activeService = svc;
                    setErrorLocked("启动插件服务失败");
                    return false;
                }
                return true;
            } catch (Exception ex) {
                Log.w(TAG, "bindProvider_failed pkg=" + pkg + " err=" + ex.getClass().getSimpleName());
                unbindLocked();
                activePackage = pkg;
                activeService = svc;
                setErrorLocked("绑定插件服务异常");
                return false;
            }
        }
    }

    public static void trimMemory() {
        Messenger target;
        synchronized (LOCK) {
            target = serviceMessenger;
        }
        if (target == null) {
            return;
        }
        try {
            target.send(Message.obtain(null, MSG_TRIM_MEMORY));
        } catch (Exception ignored) { }
    }

    public static void unbindProvider(Context context) {
        synchronized (LOCK) {
            unbindLocked();
        }
    }

    public static String getBoundStateJson() {
        synchronized (LOCK) {
            if ("ready".equals(state) && (serviceMessenger == null || !serviceMessenger.getBinder().isBinderAlive())) {
                serviceMessenger = null;
                setErrorLocked("插件服务连接已断开");
            }
            JSONObject obj = new JSONObject();
            try {
                obj.put("state", state);
                obj.put("packageName", activePackage);
                obj.put("serviceName", activeService);
                obj.put("label", activeLabel);
                obj.put("dialect", activeDialect);
                obj.put("origin", activeOrigin);
                obj.put("mediaOrigin", activeMediaOrigin);
                obj.put("authMode", activeAuthMode);
                obj.put("token", activeToken);
                obj.put("error", activeError);
            } catch (Exception ignored) { }
            return obj.toString();
        }
    }

    private static void setErrorLocked(String msg) {
        state = "error";
        activeError = msg != null ? msg : "插件服务不可用";
        activeOrigin = "";
        activeMediaOrigin = "";
        activeToken = "";
    }

    private static void unbindLocked() {
        bindGeneration++;
        wakeRequestCode = 0;
        ServiceConnection conn = activeConn;
        Context ctx = boundAppContext;
        activeConn = null;
        boundAppContext = null;
        serviceMessenger = null;
        state = "idle";
        activePackage = "";
        activeService = "";
        activeLabel = "";
        activeDialect = "tvcore-1";
        activeOrigin = "";
        activeMediaOrigin = "";
        activeAuthMode = "bearer";
        activeToken = "";
        activeError = "";
        releaseConnection(ctx, conn);
    }

    private static void releaseConnection(Context ctx, ServiceConnection conn) {
        if (conn != null && ctx != null) {
            try {
                ctx.unbindService(conn);
            } catch (Exception ignored) { }
        }
    }

    private static String normalizeLoopbackOrigin(String raw) {
        String s = safeTrim(raw);
        while (s.endsWith("/")) {
            s = s.substring(0, s.length() - 1);
        }
        if (s.isEmpty() || s.contains("@") || s.contains("\\") || hasControl(s)) {
            return "";
        }
        try {
            URI u = new URI(s);
            String scheme = u.getScheme() == null ? "" : u.getScheme().toLowerCase(Locale.ROOT);
            if (!"http".equals(scheme) && !"https".equals(scheme)) {
                return "";
            }
            String host = u.getHost();
            int port = u.getPort();
            if (host == null || port <= 0 || port > 65535) {
                return "";
            }
            String h = host.toLowerCase(Locale.ROOT);
            boolean loopback = "127.0.0.1".equals(h) || "localhost".equals(h) || "::1".equals(h) || "[::1]".equals(h);
            if (!loopback) {
                return "";
            }
            if ((u.getRawPath() != null && !u.getRawPath().isEmpty())
                    || u.getRawQuery() != null || u.getRawFragment() != null || u.getRawUserInfo() != null) {
                return "";
            }
            String formattedHost = h.contains(":") && !h.startsWith("[") ? ("[" + h + "]") : h;
            return scheme + "://" + formattedHost + ":" + port;
        } catch (Exception ignored) {
            return "";
        }
    }

    private static String safeTrim(String s) {
        return s == null ? "" : s.trim();
    }

    private static boolean hasControl(String s) {
        for (int i = 0; i < s.length(); i++) {
            char c = s.charAt(i);
            if (c < 0x20 || c == 0x7f) {
                return true;
            }
        }
        return false;
    }
}
