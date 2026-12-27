package com.abplayer.xr;

import android.content.Context;
import android.content.pm.ApplicationInfo;
import android.os.SystemClock;
import android.util.Log;
import java.io.BufferedReader;
import java.io.File;
import java.io.FileInputStream;
import java.io.FileOutputStream;
import java.io.IOException;
import java.io.InputStream;
import java.io.InputStreamReader;
import java.nio.charset.StandardCharsets;
import java.util.ArrayList;
import java.util.Collections;
import java.util.Enumeration;
import java.util.LinkedHashSet;
import java.util.List;
import java.util.Set;
import java.util.zip.ZipEntry;
import java.util.zip.ZipFile;

/**
 * Version-agnostic extractor for the PICO Space Pro (B3110) system video player's
 * read-only assets/mono2stereo/ subtree.
 *
 * Pretrained model assets are never bundled into ABPlayer's APK. On B3110 devices,
 * this class extracts assets/mono2stereo/ from com.picoxr.videoplayer into app-private
 * filesDir/mono2stereo/ and caches a lightweight entry snapshot (relative path, size, CRC32)
 * so updates to the system player automatically refresh the cache without pinning fixed
 * model versions or hashes.
 */
final class Mono2StereoModelStore {
    private static final String TAG = "PicoMono2Stereo";
    static final String SYSTEM_PLAYER_PACKAGE = "com.picoxr.videoplayer";
    static final String SYSTEM_PLAYER_FALLBACK_APK = "/system/priv-app/PicoVideoPlayer/PicoVideoPlayer.apk";
    static final String MODEL_DIR_NAME = "mono2stereo";
    static final String ASSET_ROOT = "assets/mono2stereo";
    static final String VERSION_FILE = "version.txt";
    static final String CONFIG_FILE = "mono2stereo_sv_module.cpt";
    private static final String SNAPSHOT_SUFFIX = ".source";
    private static final int BUFFER_SIZE = 256 * 1024;

    private Mono2StereoModelStore() {}

    static boolean isModelDirUsable(File dir) {
        if (dir == null || !dir.isDirectory()) return false;
        File config = new File(dir, CONFIG_FILE);
        return config.isFile() && config.length() > 0L;
    }

    static boolean hasModelSourceOrCache(Context context) {
        if (context == null) return false;
        File target = new File(context.getFilesDir(), MODEL_DIR_NAME);
        if (isModelDirUsable(target)) return true;
        return !resolveSystemPlayerApks(context).isEmpty();
    }

    static String readDirVersion(File dir) {
        if (dir == null) return null;
        File versionFile = new File(dir, VERSION_FILE);
        if (!versionFile.isFile()) return null;
        try (BufferedReader br = new BufferedReader(
                new InputStreamReader(new FileInputStream(versionFile), StandardCharsets.UTF_8))) {
            StringBuilder sb = new StringBuilder();
            String line;
            while ((line = br.readLine()) != null) {
                if (sb.length() > 0) sb.append('\n');
                sb.append(line);
            }
            String trimmed = sb.toString().trim();
            return trimmed.isEmpty() ? null : trimmed;
        } catch (IOException ignored) {
            return null;
        }
    }

    static File prepare(Context context) throws IOException {
        File target = new File(context.getFilesDir(), MODEL_DIR_NAME);
        List<File> apks = resolveSystemPlayerApks(context);
        if (!apks.isEmpty()) {
            long startMs = SystemClock.elapsedRealtime();
            for (File apk : apks) {
                if (prepareFromApk(apk, target)) {
                    String version = readDirVersion(target);
                    Log.i(TAG, "Mono2Stereo model ready source=system_player version="
                        + (version != null ? version : "unknown")
                        + " elapsedMs=" + (SystemClock.elapsedRealtime() - startMs));
                    return target;
                }
            }
            if (isModelDirUsable(target)) {
                String version = readDirVersion(target);
                Log.w(TAG, "System player model extraction failed; using cached model version="
                    + (version != null ? version : "unknown"));
                return target;
            }
            Log.w(TAG, "No usable Mono2Stereo model found in system player APKs");
        } else {
            Log.w(TAG, "System player APK unavailable for Mono2Stereo model extraction");
        }
        if (isModelDirUsable(target)) {
            String version = readDirVersion(target);
            Log.w(TAG, "Using cached Mono2Stereo model without source APK version="
                + (version != null ? version : "unknown"));
            return target;
        }
        throw new IOException("Mono2Stereo model unavailable");
    }

    static List<File> resolveSystemPlayerApks(Context context) {
        Set<String> paths = new LinkedHashSet<>();
        try {
            ApplicationInfo info = context.getPackageManager().getApplicationInfo(SYSTEM_PLAYER_PACKAGE, 0);
            if (info.sourceDir != null && !info.sourceDir.trim().isEmpty()) {
                paths.add(info.sourceDir);
            }
            if (info.splitSourceDirs != null) {
                for (String split : info.splitSourceDirs) {
                    if (split != null && !split.trim().isEmpty()) {
                        paths.add(split);
                    }
                }
            }
        } catch (Throwable err) {
            Log.w(TAG, "System player package query unavailable (" + err.getClass().getSimpleName() + ")");
        }
        File fallback = new File(SYSTEM_PLAYER_FALLBACK_APK);
        if (fallback.isFile()) {
            paths.add(fallback.getAbsolutePath());
        }
        List<File> files = new ArrayList<>();
        for (String p : paths) {
            File f = new File(p);
            if (f.isFile() && f.canRead()) {
                files.add(f);
            }
        }
        return files;
    }

    static boolean prepareFromApk(File apkFile, File targetDir) {
        if (apkFile == null || !apkFile.isFile()) return false;
        String apkSnapshot = snapshotFromApk(apkFile);
        if (apkSnapshot == null) return false;
        if (isModelDirUsable(targetDir) && apkSnapshot.equals(readSnapshot(targetDir))) {
            return true;
        }
        File parent = targetDir.getParentFile();
        if (parent == null) return false;
        if (!parent.isDirectory() && !parent.mkdirs()) return false;

        File stagingDir = new File(parent, targetDir.getName() + ".tmp");
        deleteRecursively(stagingDir);
        boolean extracted = extractToDir(apkFile, stagingDir);
        if (!extracted || !isModelDirUsable(stagingDir)) {
            deleteRecursively(stagingDir);
            return false;
        }

        File backupDir = new File(parent, targetDir.getName() + ".bak");
        deleteRecursively(backupDir);
        boolean hadOld = targetDir.exists();
        if (hadOld && !targetDir.renameTo(backupDir)) {
            deleteRecursively(stagingDir);
            return false;
        }
        if (!stagingDir.renameTo(targetDir)) {
            if (hadOld) {
                backupDir.renameTo(targetDir);
            }
            deleteRecursively(stagingDir);
            return false;
        }
        deleteRecursively(backupDir);
        writeSnapshot(targetDir, apkSnapshot);
        return true;
    }

    private static String snapshotFromApk(File apkFile) {
        String prefix = ASSET_ROOT + "/";
        List<String> lines = new ArrayList<>();
        boolean hasConfig = false;
        try (ZipFile zip = new ZipFile(apkFile)) {
            Enumeration<? extends ZipEntry> entries = zip.entries();
            while (entries.hasMoreElements()) {
                ZipEntry entry = entries.nextElement();
                if (entry.isDirectory()) continue;
                String name = entry.getName();
                if (!name.startsWith(prefix)) continue;
                String rel = name.substring(prefix.length());
                if (!isSafeRelativePath(rel)) return null;
                if (CONFIG_FILE.equals(rel) && entry.getSize() > 0L) {
                    hasConfig = true;
                }
                lines.add(rel + "|" + entry.getSize() + "|" + entry.getCrc());
            }
        } catch (Throwable err) {
            Log.w(TAG, "Failed to inspect system player APK: " + err.getMessage());
            return null;
        }
        if (!hasConfig || lines.isEmpty()) return null;
        Collections.sort(lines);
        StringBuilder sb = new StringBuilder();
        for (int i = 0; i < lines.size(); i++) {
            if (i > 0) sb.append('\n');
            sb.append(lines.get(i));
        }
        return sb.toString();
    }

    private static boolean extractToDir(File apkFile, File dstDir) {
        String prefix = ASSET_ROOT + "/";
        byte[] buf = new byte[BUFFER_SIZE];
        try (ZipFile zip = new ZipFile(apkFile)) {
            String dstCanonical = dstDir.getCanonicalPath() + File.separator;
            Enumeration<? extends ZipEntry> entries = zip.entries();
            while (entries.hasMoreElements()) {
                ZipEntry entry = entries.nextElement();
                if (entry.isDirectory()) continue;
                String name = entry.getName();
                if (!name.startsWith(prefix)) continue;
                String rel = name.substring(prefix.length());
                if (!isSafeRelativePath(rel)) {
                    Log.w(TAG, "Rejected unsafe Mono2Stereo asset path: " + rel);
                    return false;
                }
                File outFile = new File(dstDir, rel);
                if (!outFile.getCanonicalPath().startsWith(dstCanonical)) {
                    Log.w(TAG, "Rejected path escape for Mono2Stereo asset: " + rel);
                    return false;
                }
                File outParent = outFile.getParentFile();
                if (outParent != null && !outParent.isDirectory() && !outParent.mkdirs()) {
                    return false;
                }
                try (InputStream in = zip.getInputStream(entry);
                     FileOutputStream out = new FileOutputStream(outFile)) {
                    int n;
                    while ((n = in.read(buf)) > 0) {
                        out.write(buf, 0, n);
                    }
                }
            }
            return true;
        } catch (Throwable err) {
            Log.w(TAG, "Failed to extract Mono2Stereo assets: " + err.getMessage());
            return false;
        }
    }

    private static boolean isSafeRelativePath(String rel) {
        if (rel == null || rel.isEmpty()) return false;
        if (rel.startsWith("/") || rel.indexOf('\\') >= 0 || rel.indexOf('\0') >= 0) return false;
        String[] parts = rel.split("/");
        for (String part : parts) {
            if (part.isEmpty() || ".".equals(part) || "..".equals(part)) return false;
        }
        return true;
    }

    private static File snapshotFile(File targetDir) {
        return new File(targetDir.getParentFile(), targetDir.getName() + SNAPSHOT_SUFFIX);
    }

    private static String readSnapshot(File targetDir) {
        File f = snapshotFile(targetDir);
        if (!f.isFile()) return null;
        try (FileInputStream in = new FileInputStream(f)) {
            byte[] bytes = new byte[(int) Math.min(f.length(), 256 * 1024)];
            int offset = 0;
            while (offset < bytes.length) {
                int r = in.read(bytes, offset, bytes.length - offset);
                if (r <= 0) break;
                offset += r;
            }
            return new String(bytes, 0, offset, StandardCharsets.UTF_8);
        } catch (IOException ignored) {
            return null;
        }
    }

    private static void writeSnapshot(File targetDir, String snapshot) {
        File f = snapshotFile(targetDir);
        try (FileOutputStream out = new FileOutputStream(f)) {
            out.write(snapshot.getBytes(StandardCharsets.UTF_8));
        } catch (IOException ignored) {}
    }

    private static void deleteRecursively(File f) {
        if (f == null || !f.exists()) return;
        if (f.isDirectory()) {
            File[] children = f.listFiles();
            if (children != null) {
                for (File child : children) {
                    deleteRecursively(child);
                }
            }
        }
        f.delete();
    }
}
