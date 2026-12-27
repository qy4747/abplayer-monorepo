package com.abplayer.xr;

import android.Manifest;
import android.app.Activity;
import android.content.ContentResolver;
import android.content.ContentUris;
import android.content.Context;
import android.content.Intent;
import android.content.pm.PackageManager;
import android.database.Cursor;
import android.graphics.Bitmap;
import android.graphics.BitmapFactory;
import android.media.MediaMetadataRetriever;
import android.media.ThumbnailUtils;
import android.net.Uri;
import android.os.Build;
import android.os.Environment;
import android.provider.MediaStore;
import android.provider.Settings;
import android.util.Log;
import android.util.Size;
import com.unity3d.player.UnityPlayer;
import java.io.ByteArrayOutputStream;
import java.io.File;
import java.io.InputStream;
import java.nio.ByteBuffer;
import java.util.ArrayList;
import java.util.Arrays;
import java.util.HashMap;
import java.util.HashSet;
import java.util.List;
import java.util.Locale;
import java.util.Map;
import java.util.Set;
import org.json.JSONArray;
import org.json.JSONObject;

/**
 * Headset local media scanner, runtime permission helper, local thumbnail decoder,
 * and content:// byte reader for the Folder browser's "头显本地" tab.
 * All heavy methods are safe to call from background worker threads.
 */
public final class DeviceMediaBridge {
    private static final String TAG = "DeviceMediaBridge";
    private static final int REQ_MEDIA_PERMISSIONS = 41091;
    private static final int MAX_WALK_DEPTH = 6;

    private static final Set<String> VIDEO_EXTS = new HashSet<>(Arrays.asList(
        ".mp4", ".mkv", ".webm", ".mov", ".m4v", ".ts", ".m2ts", ".avi", ".flv", ".wmv", ".mpg", ".mpeg", ".3gp"
    ));
    private static final Set<String> PHOTO_EXTS = new HashSet<>(Arrays.asList(
        ".jpg", ".jpeg", ".png", ".webp", ".bmp", ".gif"
    ));
    private static final Set<String> MUSIC_EXTS = new HashSet<>(Arrays.asList(
        ".mp3", ".flac", ".m4a", ".ogg", ".wav", ".aac", ".opus"
    ));
    private static final Set<String> ARCHIVE_EXTS = new HashSet<>(Arrays.asList(
        ".zip", ".cbz"
    ));
    private static final Set<String> EXCLUDED_SEGMENTS = new HashSet<>(Arrays.asList(
        "lost.dir", "cache", ".thumbnails"
    ));

    private DeviceMediaBridge() {}

    // The grid schedules one decoder at a time. Cancellation must not wait behind readAt().
    private static volatile CloudVideoRange remote;
    private static volatile int canceledRemoteId;

    public static void cancelRemoteThumbnail(int id) {
        canceledRemoteId = id;
        CloudVideoRange current = remote;
        if (current != null && current.id == id) current.cancel();
    }

    // Empty packet means the server ignored Range. Null means only this file failed.
    public static byte[] decodeRemoteThumbnailRgba(int id, String url, String authorization, int edge) {
        if (Build.VERSION.SDK_INT < 27 || edge <= 0 || edge > 512 || canceledRemoteId == id) return null;
        final CloudVideoRange source = new CloudVideoRange(id, url, authorization);
        remote = source;
        MediaMetadataRetriever retriever = null;
        Bitmap frame = null;
        try {
            if (canceledRemoteId == id) return null;
            source.size(); // Validate a real partial response before opening a codec.
            retriever = new MediaMetadataRetriever();
            retriever.setDataSource(new android.media.MediaDataSource() {
                @Override public long getSize() throws java.io.IOException { return source.size(); }
                @Override public int readAt(long pos, byte[] data, int offset, int n) throws java.io.IOException {
                    return source.readAt(pos, data, offset, n);
                }
                @Override public void close() { source.cancel(); }
            });
            byte[] art = retriever.getEmbeddedPicture();
            if (art != null && art.length > 0 && !source.canceled) {
                byte[] packet = LoungeMedia.decodeRgba(art, edge);
                if (packet != null) return packet;
            }
            if (!source.canceled)
                frame = retriever.getScaledFrameAtTime(0, MediaMetadataRetriever.OPTION_CLOSEST_SYNC, edge, edge);
            if (frame != null && !source.canceled) return bitmapToUnityRgba(frame, edge);
        } catch (Exception | OutOfMemoryError ignored) {
            // Unsupported containers and clips with metadata beyond the budget retain the placeholder.
        } finally {
            remote = null;
            source.cancel();
            if (frame != null) frame.recycle();
            if (retriever != null) try { retriever.release(); } catch (Exception ignored) {}
        }
        return source.ignoredRange ? new byte[0] : null;
    }

    private static Context appContext() {
        Activity act = UnityPlayer.currentActivity;
        return act != null ? act.getApplicationContext() : null;
    }

    private static boolean hasPerm(Context ctx, String permission) {
        if (ctx == null) return false;
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.M) return true;
        return ctx.checkSelfPermission(permission) == PackageManager.PERMISSION_GRANTED;
    }

    public static boolean hasAllFilesAccess() {
        Context ctx = appContext();
        if (ctx == null) return false;
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
            return Environment.isExternalStorageManager();
        }
        return hasPerm(ctx, Manifest.permission.READ_EXTERNAL_STORAGE);
    }

    /**
     * 0 = no public media permission
     * 1 = partial media permission (API 33+)
     * 2 = full media permission (video + images + audio, or READ_EXTERNAL_STORAGE)
     * 3 = full all-files access (MANAGE_EXTERNAL_STORAGE or API <= 29 READ_EXTERNAL_STORAGE)
     */
    public static int getPermissionState() {
        Context ctx = appContext();
        if (ctx == null) return 0;
        if (hasAllFilesAccess()) return 3;
        if (Build.VERSION.SDK_INT >= 33) {
            boolean v = hasPerm(ctx, Manifest.permission.READ_MEDIA_VIDEO);
            boolean i = hasPerm(ctx, Manifest.permission.READ_MEDIA_IMAGES);
            boolean a = hasPerm(ctx, Manifest.permission.READ_MEDIA_AUDIO);
            if (v && i && a) return 2;
            if (v || i || a) return 1;
            return 0;
        }
        return hasPerm(ctx, Manifest.permission.READ_EXTERNAL_STORAGE) ? 2 : 0;
    }

    public static boolean requestMediaPermissions() {
        final Activity act = UnityPlayer.currentActivity;
        if (act == null) return false;
        if (Build.VERSION.SDK_INT < Build.VERSION_CODES.M) return true;
        final List<String> missing = new ArrayList<>();
        if (Build.VERSION.SDK_INT >= 33) {
            if (!hasPerm(act, Manifest.permission.READ_MEDIA_VIDEO))
                missing.add(Manifest.permission.READ_MEDIA_VIDEO);
            if (!hasPerm(act, Manifest.permission.READ_MEDIA_IMAGES))
                missing.add(Manifest.permission.READ_MEDIA_IMAGES);
            if (!hasPerm(act, Manifest.permission.READ_MEDIA_AUDIO))
                missing.add(Manifest.permission.READ_MEDIA_AUDIO);
        } else {
            if (!hasPerm(act, Manifest.permission.READ_EXTERNAL_STORAGE))
                missing.add(Manifest.permission.READ_EXTERNAL_STORAGE);
        }
        if (missing.isEmpty()) return false;
        final String[] perms = missing.toArray(new String[0]);
        act.runOnUiThread(() -> {
            try {
                act.requestPermissions(perms, REQ_MEDIA_PERMISSIONS);
            } catch (RuntimeException ex) {
                Log.w(TAG, "requestPermissions failed: " + ex.getMessage(), ex);
            }
        });
        return true;
    }

    public static boolean openAllFilesAccessSettings() {
        final Activity act = UnityPlayer.currentActivity;
        if (act == null) return false;
        act.runOnUiThread(() -> {
            try {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                    Intent intent = new Intent(Settings.ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION);
                    intent.setData(Uri.parse("package:" + act.getPackageName()));
                    act.startActivity(intent);
                    return;
                }
            } catch (RuntimeException ex) {
                Log.w(TAG, "ACTION_MANAGE_APP_ALL_FILES_ACCESS_PERMISSION unavailable: " + ex.getMessage());
            }
            try {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.R) {
                    Intent fallback = new Intent(Settings.ACTION_MANAGE_ALL_FILES_ACCESS_PERMISSION);
                    act.startActivity(fallback);
                    return;
                }
            } catch (RuntimeException ex) {
                Log.w(TAG, "ACTION_MANAGE_ALL_FILES_ACCESS_PERMISSION unavailable: " + ex.getMessage());
            }
            try {
                Intent appSettings = new Intent(Settings.ACTION_APPLICATION_DETAILS_SETTINGS);
                appSettings.setData(Uri.parse("package:" + act.getPackageName()));
                act.startActivity(appSettings);
            } catch (RuntimeException ex) {
                Log.w(TAG, "openAppSettings failed: " + ex.getMessage());
            }
        });
        return true;
    }

    public static String getAppMediaDirectory() {
        Context ctx = appContext();
        if (ctx == null) return "";
        try {
            File ext = ctx.getExternalFilesDir(null);
            if (ext == null) return "";
            File media = new File(ext, "Media");
            if (!media.exists()) media.mkdirs();
            return media.getAbsolutePath();
        } catch (RuntimeException ex) {
            return "";
        }
    }

    public static String scanDeviceMediaJson(int maxEntries) {
        int cap = maxEntries > 0 ? Math.min(maxEntries, 30000) : 15000;
        JSONObject out = new JSONObject();
        JSONArray items = new JSONArray();
        boolean truncated = false;
        int permState = getPermissionState();
        String appMediaDir = getAppMediaDirectory();

        try {
            Context ctx = appContext();
            if (ctx != null) {
                String storageRoot = "";
                try {
                    File extRoot = Environment.getExternalStorageDirectory();
                    if (extRoot != null) storageRoot = normalizeSlash(extRoot.getAbsolutePath());
                } catch (RuntimeException ignored) {}

                Set<String> seenKeys = new HashSet<>();
                Map<String, String> lrcByFolderAndStem = new HashMap<>();
                List<JSONObject> collected = new ArrayList<>();

                boolean allFiles = permState >= 3;
                boolean canVideo = allFiles || (Build.VERSION.SDK_INT >= 33
                    ? hasPerm(ctx, Manifest.permission.READ_MEDIA_VIDEO)
                    : hasPerm(ctx, Manifest.permission.READ_EXTERNAL_STORAGE));
                boolean canImages = allFiles || (Build.VERSION.SDK_INT >= 33
                    ? hasPerm(ctx, Manifest.permission.READ_MEDIA_IMAGES)
                    : hasPerm(ctx, Manifest.permission.READ_EXTERNAL_STORAGE));
                boolean canAudio = allFiles || (Build.VERSION.SDK_INT >= 33
                    ? hasPerm(ctx, Manifest.permission.READ_MEDIA_AUDIO)
                    : hasPerm(ctx, Manifest.permission.READ_EXTERNAL_STORAGE));

                // 1. MediaStore queries for Videos, Images, Audio across Movies/Download/DCIM/Pictures/Music/etc.
                ContentResolver cr = ctx.getContentResolver();
                if (canVideo && collected.size() < cap) {
                    truncated |= queryMediaStore(cr, MediaStore.Video.Media.EXTERNAL_CONTENT_URI,
                        "video", true, storageRoot, cap, seenKeys, collected);
                }
                if (canImages && collected.size() < cap) {
                    truncated |= queryMediaStore(cr, MediaStore.Images.Media.EXTERNAL_CONTENT_URI,
                        "photo", false, storageRoot, cap, seenKeys, collected);
                }
                if (canAudio && collected.size() < cap) {
                    truncated |= queryMediaStore(cr, MediaStore.Audio.Media.EXTERNAL_CONTENT_URI,
                        "music", true, storageRoot, cap, seenKeys, collected);
                }

                // 2. Always scan ABPlayer's own zero-permission folders (App Media + Download/ABPlayer).
                if (!appMediaDir.isEmpty() && collected.size() < cap) {
                    truncated |= walkDirectory(new File(appMediaDir), "ABPlayer/Media", 0, cap,
                        seenKeys, lrcByFolderAndStem, collected);
                }
                try {
                    File dlDir = Environment.getExternalStoragePublicDirectory(Environment.DIRECTORY_DOWNLOADS);
                    if (dlDir != null && collected.size() < cap) {
                        File abpDownload = new File(dlDir, "ABPlayer");
                        if (abpDownload.isDirectory()) {
                            truncated |= walkDirectory(abpDownload, "Download/ABPlayer", 0, cap,
                                seenKeys, lrcByFolderAndStem, collected);
                        }
                    }
                } catch (RuntimeException ignored) {}

                // 3. Direct filesystem walk when storage access is available:
                //    collects comic archives (.zip/.cbz), .lrc lyrics, and unindexed video containers (.mkv/.ts/.flv).
                if (!storageRoot.isEmpty() && collected.size() < cap) {
                    File rootDir = new File(storageRoot);
                    if (allFiles) {
                        File[] top = rootDir.listFiles();
                        if (top != null) {
                            for (File child : top) {
                                if (collected.size() >= cap) { truncated = true; break; }
                                if (child == null || !child.isDirectory()) continue;
                                String name = child.getName();
                                if (name.startsWith(".") || "Android".equalsIgnoreCase(name) ||
                                    EXCLUDED_SEGMENTS.contains(name.toLowerCase(Locale.ROOT))) continue;
                                truncated |= walkDirectory(child, name, 1, cap, seenKeys, lrcByFolderAndStem, collected);
                            }
                        }
                    } else if (permState >= 1) {
                        String[] commonRoots = { "Movies", "Download", "DCIM", "Pictures", "Music", "Documents", "Books", "Comics" };
                        for (String name : commonRoots) {
                            if (collected.size() >= cap) { truncated = true; break; }
                            File child = new File(rootDir, name);
                            if (child.isDirectory()) {
                                truncated |= walkDirectory(child, name, 1, cap, seenKeys, lrcByFolderAndStem, collected);
                            }
                        }
                    }
                }

                // Attach matched sidecar .lrc lyrics to audio records.
                if (!lrcByFolderAndStem.isEmpty()) {
                    for (int i = 0; i < collected.size(); i++) {
                        JSONObject row = collected.get(i);
                        if (!"music".equals(row.optString("kind"))) continue;
                        String folder = row.optString("folder", "");
                        String stem = stripExtension(row.optString("name", ""));
                        if (stem.isEmpty()) continue;
                        String key = (folder + "/" + stem).toLowerCase(Locale.ROOT);
                        String lrcPath = lrcByFolderAndStem.get(key);
                        if (lrcPath != null && !lrcPath.isEmpty()) {
                            row.put("lrcPath", lrcPath);
                        }
                    }
                }

                for (int i = 0; i < collected.size(); i++) {
                    items.put(collected.get(i));
                }
            }

            out.put("permissionState", permState);
            out.put("appMediaDir", appMediaDir);
            out.put("truncated", truncated);
            out.put("items", items);
        } catch (Exception ex) {
            Log.w(TAG, "scanDeviceMediaJson failed: " + ex.getMessage(), ex);
            try {
                out.put("permissionState", permState);
                out.put("appMediaDir", appMediaDir);
                out.put("truncated", false);
                out.put("error", ex.getMessage() != null ? ex.getMessage() : "scan_failed");
                out.put("items", items);
            } catch (Exception ignored) {}
        }
        return out.toString();
    }

    private static boolean queryMediaStore(
        ContentResolver cr,
        Uri collection,
        String kind,
        boolean hasDuration,
        String storageRoot,
        int cap,
        Set<String> seenKeys,
        List<JSONObject> out
    ) {
        List<String> cols = new ArrayList<>();
        cols.add(MediaStore.MediaColumns._ID);
        cols.add(MediaStore.MediaColumns.DISPLAY_NAME);
        cols.add(MediaStore.MediaColumns.SIZE);
        cols.add(MediaStore.MediaColumns.DATE_MODIFIED);
        cols.add(MediaStore.MediaColumns.DATA);
        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
            cols.add(MediaStore.MediaColumns.RELATIVE_PATH);
        }
        if (hasDuration) {
            cols.add(MediaStore.MediaColumns.DURATION);
        }

        Cursor cursor = null;
        try {
            cursor = cr.query(collection, cols.toArray(new String[0]), null, null, null);
            if (cursor == null) return false;

            int idCol = cursor.getColumnIndex(MediaStore.MediaColumns._ID);
            int nameCol = cursor.getColumnIndex(MediaStore.MediaColumns.DISPLAY_NAME);
            int sizeCol = cursor.getColumnIndex(MediaStore.MediaColumns.SIZE);
            int modCol = cursor.getColumnIndex(MediaStore.MediaColumns.DATE_MODIFIED);
            int dataCol = cursor.getColumnIndex(MediaStore.MediaColumns.DATA);
            int relCol = Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q
                ? cursor.getColumnIndex(MediaStore.MediaColumns.RELATIVE_PATH) : -1;
            int durCol = hasDuration ? cursor.getColumnIndex(MediaStore.MediaColumns.DURATION) : -1;

            while (cursor.moveToNext()) {
                if (out.size() >= cap) return true;
                long id = idCol >= 0 ? cursor.getLong(idCol) : -1L;
                if (id <= 0L) continue;
                String name = nameCol >= 0 ? safeStr(cursor.getString(nameCol)) : "";
                String dataPath = dataCol >= 0 ? safeStr(cursor.getString(dataCol)) : "";
                if (name.isEmpty() && !dataPath.isEmpty()) {
                    name = new File(dataPath).getName();
                }
                if (name.isEmpty() || name.startsWith(".")) continue;

                String relFolder = relCol >= 0 ? normalizeRelFolder(cursor.getString(relCol)) : "";
                if (relFolder.isEmpty() && !dataPath.isEmpty()) {
                    relFolder = relativeFolderFromData(dataPath, storageRoot);
                }
                if (isExcludedFolder(relFolder)) continue;

                long size = sizeCol >= 0 ? Math.max(0L, cursor.getLong(sizeCol)) : 0L;
                if (size == 0L && !dataPath.isEmpty()) {
                    File f = new File(dataPath);
                    if (f.isFile()) size = f.length();
                }

                String readablePath = "";
                if (!dataPath.isEmpty()) {
                    File f = new File(dataPath);
                    if (f.isFile() && f.canRead()) {
                        readablePath = normalizeSlash(f.getAbsolutePath());
                    }
                }

                String contentUri = ContentUris.withAppendedId(collection, id).toString();
                String dedupKey = !readablePath.isEmpty()
                    ? "path:" + readablePath.toLowerCase(Locale.ROOT)
                    : "rel:" + (relFolder + "/" + name).toLowerCase(Locale.ROOT);
                if (!seenKeys.add(dedupKey)) continue;

                long durationMs = durCol >= 0 ? Math.max(0L, cursor.getLong(durCol)) : 0L;
                long modSec = modCol >= 0 ? Math.max(0L, cursor.getLong(modCol)) : 0L;

                JSONObject row = new JSONObject();
                row.put("id", kind.charAt(0) + ":" + id);
                row.put("name", name);
                row.put("folder", relFolder);
                row.put("contentUri", contentUri);
                row.put("filePath", readablePath);
                row.put("kind", kind);
                row.put("size", size);
                row.put("durationMs", durationMs);
                row.put("modifiedSec", modSec);
                out.add(row);
            }
        } catch (Exception ex) {
            Log.w(TAG, "queryMediaStore(" + kind + ") failed: " + ex.getMessage());
        } finally {
            if (cursor != null) {
                try { cursor.close(); } catch (Exception ignored) {}
            }
        }
        return false;
    }

    private static boolean walkDirectory(
        File dir,
        String relFolder,
        int depth,
        int cap,
        Set<String> seenKeys,
        Map<String, String> lrcMap,
        List<JSONObject> out
    ) {
        if (dir == null || !dir.isDirectory() || depth > MAX_WALK_DEPTH) return false;
        File[] children;
        try {
            children = dir.listFiles();
        } catch (SecurityException ex) {
            return false;
        }
        if (children == null) return false;

        boolean truncated = false;
        for (File child : children) {
            if (out.size() >= cap) return true;
            if (child == null) continue;
            String name = child.getName();
            if (name == null || name.isEmpty() || name.startsWith(".")) continue;

            if (child.isDirectory()) {
                if (EXCLUDED_SEGMENTS.contains(name.toLowerCase(Locale.ROOT))) continue;
                String nextRel = relFolder.isEmpty() ? name : relFolder + "/" + name;
                truncated |= walkDirectory(child, nextRel, depth + 1, cap, seenKeys, lrcMap, out);
                continue;
            }
            if (!child.isFile() || !child.canRead()) continue;

            String ext = getLowerExtension(name);
            if (".lrc".equals(ext)) {
                String stem = stripExtension(name);
                if (!stem.isEmpty()) {
                    String key = (relFolder + "/" + stem).toLowerCase(Locale.ROOT);
                    if (!lrcMap.containsKey(key)) {
                        lrcMap.put(key, normalizeSlash(child.getAbsolutePath()));
                    }
                }
                continue;
            }

            String kind = classifyExtension(ext);
            if (kind == null) continue;

            String absPath = normalizeSlash(child.getAbsolutePath());
            String pathKey = "path:" + absPath.toLowerCase(Locale.ROOT);
            String relKey = "rel:" + (relFolder + "/" + name).toLowerCase(Locale.ROOT);
            if (seenKeys.contains(pathKey) || seenKeys.contains(relKey)) continue;
            seenKeys.add(pathKey);
            seenKeys.add(relKey);

            try {
                JSONObject row = new JSONObject();
                row.put("id", "f:" + absPath.hashCode());
                row.put("name", name);
                row.put("folder", relFolder);
                row.put("contentUri", "");
                row.put("filePath", absPath);
                row.put("kind", kind);
                row.put("size", Math.max(0L, child.length()));
                row.put("durationMs", 0L);
                row.put("modifiedSec", Math.max(0L, child.lastModified() / 1000L));
                out.add(row);
            } catch (Exception ignored) {}
        }
        return truncated;
    }

    private static String classifyExtension(String lowerExt) {
        if (VIDEO_EXTS.contains(lowerExt)) return "video";
        if (PHOTO_EXTS.contains(lowerExt)) return "photo";
        if (MUSIC_EXTS.contains(lowerExt)) return "music";
        if (ARCHIVE_EXTS.contains(lowerExt)) return "archive";
        return null;
    }

    private static String getLowerExtension(String name) {
        int dot = name.lastIndexOf('.');
        if (dot < 0 || dot >= name.length() - 1) return "";
        return name.substring(dot).toLowerCase(Locale.ROOT);
    }

    private static String stripExtension(String name) {
        int dot = name.lastIndexOf('.');
        return dot > 0 ? name.substring(0, dot) : name;
    }

    private static String safeStr(String value) {
        return value != null ? value.trim() : "";
    }

    private static String normalizeSlash(String path) {
        return path == null ? "" : path.replace('\\', '/');
    }

    private static String normalizeRelFolder(String raw) {
        if (raw == null) return "";
        String s = raw.replace('\\', '/').trim();
        while (s.startsWith("/")) s = s.substring(1);
        while (s.endsWith("/")) s = s.substring(0, s.length() - 1);
        return ".".equals(s) ? "" : s;
    }

    private static String relativeFolderFromData(String dataPath, String storageRoot) {
        String norm = normalizeSlash(dataPath);
        int lastSlash = norm.lastIndexOf('/');
        String parent = lastSlash > 0 ? norm.substring(0, lastSlash) : "";
        if (!storageRoot.isEmpty()) {
            String prefix = storageRoot.endsWith("/") ? storageRoot : storageRoot + "/";
            if (parent.regionMatches(true, 0, prefix, 0, prefix.length())) {
                return normalizeRelFolder(parent.substring(prefix.length()));
            }
            if (parent.equalsIgnoreCase(storageRoot)) return "";
        }
        return normalizeRelFolder(parent);
    }

    private static boolean isExcludedFolder(String relFolder) {
        if (relFolder == null || relFolder.isEmpty()) return false;
        String[] parts = relFolder.split("/");
        for (String seg : parts) {
            if (seg.isEmpty()) continue;
            if (seg.startsWith(".") || EXCLUDED_SEGMENTS.contains(seg.toLowerCase(Locale.ROOT))) {
                return true;
            }
        }
        if ("Android".equalsIgnoreCase(parts[0])) {
            if (parts.length >= 5 &&
                "data".equalsIgnoreCase(parts[1]) &&
                "com.abplayer.vr".equalsIgnoreCase(parts[2]) &&
                "files".equalsIgnoreCase(parts[3]) &&
                ("Media".equalsIgnoreCase(parts[4]) || "Lounge".equalsIgnoreCase(parts[4]))) {
                return false;
            }
            return true;
        }
        return false;
    }

    public static byte[] readContentBytes(String contentUri, int maxBytes) {
        if (contentUri == null || !contentUri.startsWith("content://") || maxBytes <= 0) return null;
        Context ctx = appContext();
        if (ctx == null) return null;
        InputStream in = null;
        try {
            in = ctx.getContentResolver().openInputStream(Uri.parse(contentUri));
            if (in == null) return null;
            ByteArrayOutputStream out = new ByteArrayOutputStream();
            byte[] buf = new byte[32768];
            int n;
            int total = 0;
            while ((n = in.read(buf)) > 0) {
                total += n;
                if (total > maxBytes) return null;
                out.write(buf, 0, n);
            }
            return total > 0 ? out.toByteArray() : null;
        } catch (Exception ex) {
            Log.w(TAG, "readContentBytes failed: " + ex.getMessage());
            return null;
        } finally {
            if (in != null) {
                try { in.close(); } catch (Exception ignored) {}
            }
        }
    }

    public static byte[] decodeLocalThumbnailRgba(String contentUri, String filePath, String kind, int maxEdge) {
        if (maxEdge <= 0) return null;
        Context ctx = appContext();
        if (ctx == null) return null;
        Bitmap bmp = null;
        try {
            if ("video".equals(kind)) {
                if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q && contentUri != null && contentUri.startsWith("content://")) {
                    try {
                        bmp = ctx.getContentResolver().loadThumbnail(Uri.parse(contentUri), new Size(maxEdge, maxEdge), null);
                    } catch (Exception ignored) {}
                }
                if (bmp == null && filePath != null && !filePath.isEmpty()) {
                    File f = new File(filePath);
                    if (f.isFile() && f.canRead()) {
                        if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.Q) {
                            try {
                                bmp = ThumbnailUtils.createVideoThumbnail(f, new Size(maxEdge, maxEdge), null);
                            } catch (Exception ignored) {}
                        }
                        if (bmp == null) {
                            bmp = extractVideoFrame(ctx, null, filePath, maxEdge);
                        }
                    }
                }
                if (bmp == null && contentUri != null && contentUri.startsWith("content://")) {
                    bmp = extractVideoFrame(ctx, contentUri, null, maxEdge);
                }
            } else if ("photo".equals(kind)) {
                bmp = decodeImageBitmap(ctx, contentUri, filePath, maxEdge);
            }
            if (bmp == null) return null;
            return bitmapToUnityRgba(bmp, maxEdge);
        } catch (OutOfMemoryError oom) {
            Log.w(TAG, "decodeLocalThumbnailRgba OOM", oom);
            return null;
        } finally {
            if (bmp != null) {
                try { bmp.recycle(); } catch (Exception ignored) {}
            }
        }
    }

    public static byte[] decodeImageRgba(String contentUri, String filePath, int maxEdge) {
        if (maxEdge <= 0) return null;
        Context ctx = appContext();
        if (ctx == null) return null;
        Bitmap bmp = null;
        try {
            bmp = decodeImageBitmap(ctx, contentUri, filePath, maxEdge);
            if (bmp == null) return null;
            return bitmapToUnityRgba(bmp, maxEdge);
        } catch (OutOfMemoryError oom) {
            Log.w(TAG, "decodeImageRgba OOM", oom);
            return null;
        } finally {
            if (bmp != null) {
                try { bmp.recycle(); } catch (Exception ignored) {}
            }
        }
    }

    private static Bitmap extractVideoFrame(Context ctx, String contentUri, String filePath, int maxEdge) {
        MediaMetadataRetriever mmr = new MediaMetadataRetriever();
        try {
            if (filePath != null && !filePath.isEmpty()) {
                mmr.setDataSource(filePath);
            } else if (contentUri != null && !contentUri.isEmpty()) {
                mmr.setDataSource(ctx, Uri.parse(contentUri));
            } else {
                return null;
            }
            if (Build.VERSION.SDK_INT >= Build.VERSION_CODES.O_MR1) {
                return mmr.getScaledFrameAtTime(1_000_000L, MediaMetadataRetriever.OPTION_CLOSEST_SYNC, maxEdge, maxEdge);
            }
            return mmr.getFrameAtTime(1_000_000L, MediaMetadataRetriever.OPTION_CLOSEST_SYNC);
        } catch (Exception ignored) {
            return null;
        } finally {
            try { mmr.release(); } catch (Exception ignored) {}
        }
    }

    private static Bitmap decodeImageBitmap(Context ctx, String contentUri, String filePath, int maxEdge) {
        BitmapFactory.Options bounds = new BitmapFactory.Options();
        bounds.inJustDecodeBounds = true;
        boolean useFile = filePath != null && !filePath.isEmpty() && new File(filePath).canRead();
        if (useFile) {
            BitmapFactory.decodeFile(filePath, bounds);
        } else if (contentUri != null && contentUri.startsWith("content://")) {
            InputStream in = null;
            try {
                in = ctx.getContentResolver().openInputStream(Uri.parse(contentUri));
                if (in == null) return null;
                BitmapFactory.decodeStream(in, null, bounds);
            } catch (Exception ex) {
                return null;
            } finally {
                if (in != null) { try { in.close(); } catch (Exception ignored) {} }
            }
        } else {
            return null;
        }

        if (bounds.outWidth <= 0 || bounds.outHeight <= 0) return null;
        int side = Math.max(bounds.outWidth, bounds.outHeight);
        BitmapFactory.Options opts = new BitmapFactory.Options();
        opts.inScaled = false;
        opts.inPremultiplied = false;
        opts.inPreferredConfig = Bitmap.Config.ARGB_8888;
        opts.inSampleSize = 1;
        while ((long) side >= (long) maxEdge * opts.inSampleSize * 2L) {
            opts.inSampleSize *= 2;
        }

        if (useFile) {
            return BitmapFactory.decodeFile(filePath, opts);
        }
        InputStream in = null;
        try {
            in = ctx.getContentResolver().openInputStream(Uri.parse(contentUri));
            if (in == null) return null;
            return BitmapFactory.decodeStream(in, null, opts);
        } catch (Exception ex) {
            return null;
        } finally {
            if (in != null) { try { in.close(); } catch (Exception ignored) {} }
        }
    }

    private static byte[] bitmapToUnityRgba(Bitmap src, int maxEdge) {
        Bitmap work = src;
        boolean ownsWork = false;
        try {
            int w = work.getWidth();
            int h = work.getHeight();
            if (w <= 0 || h <= 0) return null;
            if (w > maxEdge || h > maxEdge) {
                float scale = Math.min((float) maxEdge / w, (float) maxEdge / h);
                int nw = Math.max(1, Math.round(w * scale));
                int nh = Math.max(1, Math.round(h * scale));
                Bitmap scaled = Bitmap.createScaledBitmap(work, nw, nh, true);
                if (scaled != work) {
                    work = scaled;
                    ownsWork = true;
                }
                w = work.getWidth();
                h = work.getHeight();
            }
            if (work.getConfig() != Bitmap.Config.ARGB_8888) {
                Bitmap converted = work.copy(Bitmap.Config.ARGB_8888, false);
                if (converted == null) return null;
                if (ownsWork) work.recycle();
                work = converted;
                ownsWork = true;
            }
            long byteCount = (long) w * (long) h * 4L;
            if (byteCount <= 0L || byteCount > 64L * 1024L * 1024L) return null;
            int pixelBytes = (int) byteCount;
            byte[] topDown = new byte[pixelBytes];
            work.copyPixelsToBuffer(ByteBuffer.wrap(topDown));
            byte[] out = new byte[8 + pixelBytes];
            out[0] = (byte) (w & 0xFF);
            out[1] = (byte) ((w >>> 8) & 0xFF);
            out[2] = (byte) ((w >>> 16) & 0xFF);
            out[3] = (byte) ((w >>> 24) & 0xFF);
            out[4] = (byte) (h & 0xFF);
            out[5] = (byte) ((h >>> 8) & 0xFF);
            out[6] = (byte) ((h >>> 16) & 0xFF);
            out[7] = (byte) ((h >>> 24) & 0xFF);
            int stride = w * 4;
            for (int y = 0; y < h; y++) {
                System.arraycopy(topDown, (h - 1 - y) * stride, out, 8 + y * stride, stride);
            }
            return out;
        } finally {
            if (ownsWork && work != null) {
                try { work.recycle(); } catch (Exception ignored) {}
            }
        }
    }
}
