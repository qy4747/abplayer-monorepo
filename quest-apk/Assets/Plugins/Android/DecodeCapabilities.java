package com.abplayer.xr;

import android.media.MediaCodecInfo;
import android.media.MediaCodecList;
import java.util.concurrent.ConcurrentHashMap;

/** Query once per DASH geometry. Don't assume the panel's pixel count is a decoder limit. */
public final class DecodeCapabilities {
    private static final ConcurrentHashMap<String, Boolean> formats = new ConcurrentHashMap<>();
    private static volatile boolean ffmpegAudioEnabled;

    public static void setFfmpegAudioEnabled(boolean enabled) {
        if (ffmpegAudioEnabled != enabled) {
            ffmpegAudioEnabled = enabled;
            formats.keySet().removeIf(k -> k.startsWith("audio:") || k.equals("ffmpeg:available"));
        }
    }

    public static boolean isFfmpegAudioEnabled() {
        return ffmpegAudioEnabled;
    }

    public static boolean supports(String mime, int width, int height, float fps, boolean hdr) {
        return supports(mime, width, height, fps, hdr, null);
    }

    public static boolean supports(String mime, int width, int height, float fps, boolean hdr, String codecs) {
        int dvMask = "video/dolby-vision".equalsIgnoreCase(mime) ? parseDolbyVisionProfileMask(codecs) : 0;
        String key = mime + ":" + width + "x" + height + "@" + fps + ":" + hdr + ":" + dvMask;
        return formats.computeIfAbsent(key, ignored -> probe(mime, width, height, fps, hdr, dvMask));
    }

    public static boolean supportsAudio(String mime) {
        if (mime == null || mime.trim().isEmpty()) return false;
        String norm = mime.trim().toLowerCase(java.util.Locale.ROOT);
        if (!norm.startsWith("audio/")) return false;
        return formats.computeIfAbsent("audio:" + norm,
            ignored -> probeAudio(norm) || (ffmpegAudioEnabled && probeFfmpegAudio(norm)));
    }

    public static boolean isFfmpegAudioAvailable() {
        if (!ffmpegAudioEnabled) return false;
        return formats.computeIfAbsent("ffmpeg:available", ignored -> probeFfmpegAvailable());
    }

    private static boolean probeFfmpegAvailable() {
        try {
            Class<?> lib = Class.forName("androidx.media3.decoder.ffmpeg.FfmpegLibrary");
            Object result = lib.getMethod("isAvailable").invoke(null);
            return Boolean.TRUE.equals(result);
        } catch (Throwable ignored) {
            return false;
        }
    }

    private static boolean probeFfmpegAudio(String mime) {
        try {
            Class<?> lib = Class.forName("androidx.media3.decoder.ffmpeg.FfmpegLibrary");
            Object result = lib.getMethod("supportsFormat", String.class).invoke(null, mime);
            return Boolean.TRUE.equals(result);
        } catch (Throwable ignored) {
            return false;
        }
    }

    private static boolean probeAudio(String mime) {
        MediaCodecInfo[] codecs = new MediaCodecList(MediaCodecList.REGULAR_CODECS).getCodecInfos();
        for (MediaCodecInfo info : codecs) {
            if (info.isEncoder()) continue;
            for (String type : info.getSupportedTypes()) {
                if (!mime.equalsIgnoreCase(type)) continue;
                try {
                    MediaCodecInfo.CodecCapabilities decoder = info.getCapabilitiesForType(type);
                    if (decoder != null && decoder.getAudioCapabilities() != null) return true;
                } catch (IllegalArgumentException unsupported) {
                    // Some vendor codecs list an alias without returning its capabilities.
                }
            }
        }
        return false;
    }

    static int parseDolbyVisionProfileMask(String codecs) {
        if (codecs == null) return 0;
        String c = codecs.trim().toLowerCase(java.util.Locale.ROOT);
        if (c.isEmpty()) return 0;
        if (!(c.startsWith("dvhe.") || c.startsWith("dvh1.") || c.startsWith("dvav.")
                || c.startsWith("dav1.") || c.startsWith("dva1."))) {
            return -1;
        }
        int dot = c.indexOf('.');
        if (dot < 0 || dot + 3 > c.length()) return -1;
        if (dot + 3 < c.length() && c.charAt(dot + 3) != '.') return -1;
        String prof = c.substring(dot + 1, dot + 3);
        switch (prof) {
            case "00": return MediaCodecInfo.CodecProfileLevel.DolbyVisionProfileDvavPer;
            case "01": return MediaCodecInfo.CodecProfileLevel.DolbyVisionProfileDvavPen;
            case "02": return MediaCodecInfo.CodecProfileLevel.DolbyVisionProfileDvheDer;
            case "03": return MediaCodecInfo.CodecProfileLevel.DolbyVisionProfileDvheDen;
            case "04": return MediaCodecInfo.CodecProfileLevel.DolbyVisionProfileDvheDtr;
            case "05": return MediaCodecInfo.CodecProfileLevel.DolbyVisionProfileDvheStn;
            case "06": return MediaCodecInfo.CodecProfileLevel.DolbyVisionProfileDvheDth;
            case "07": return MediaCodecInfo.CodecProfileLevel.DolbyVisionProfileDvheDtb;
            case "08": return MediaCodecInfo.CodecProfileLevel.DolbyVisionProfileDvheSt;
            case "09": return MediaCodecInfo.CodecProfileLevel.DolbyVisionProfileDvavSe;
            case "10": return MediaCodecInfo.CodecProfileLevel.DolbyVisionProfileDvav110;
            default: return -1;
        }
    }

    private static boolean supportsTenBit(String mime, MediaCodecInfo.CodecProfileLevel[] profiles, int dvProfileMask) {
        if ("video/dolby-vision".equalsIgnoreCase(mime) && dvProfileMask < 0) return false;
        for (MediaCodecInfo.CodecProfileLevel level : profiles) {
            int p = level.profile;
            if ("video/hevc".equals(mime) && (p == MediaCodecInfo.CodecProfileLevel.HEVCProfileMain10 ||
                    p == MediaCodecInfo.CodecProfileLevel.HEVCProfileMain10HDR10 ||
                    p == MediaCodecInfo.CodecProfileLevel.HEVCProfileMain10HDR10Plus)) return true;
            if ("video/av01".equals(mime) && (p == MediaCodecInfo.CodecProfileLevel.AV1ProfileMain10 ||
                    p == MediaCodecInfo.CodecProfileLevel.AV1ProfileMain10HDR10 ||
                    p == MediaCodecInfo.CodecProfileLevel.AV1ProfileMain10HDR10Plus)) return true;
            if ("video/dolby-vision".equalsIgnoreCase(mime)) {
                if (dvProfileMask > 0 ? (p & dvProfileMask) != 0 : p != 0) return true;
            }
        }
        return false;
    }

    private static boolean probe(String mime, int width, int height, float fps, boolean hdr, int dvProfileMask) {
        MediaCodecInfo[] codecs = new MediaCodecList(MediaCodecList.REGULAR_CODECS).getCodecInfos();
        for (MediaCodecInfo info : codecs) {
            if (info.isEncoder() || !info.isHardwareAccelerated()) continue;
            for (String type : info.getSupportedTypes()) {
                if (!mime.equalsIgnoreCase(type)) continue;
                try {
                    MediaCodecInfo.CodecCapabilities decoder = info.getCapabilitiesForType(type);
                    if (hdr && !supportsTenBit(mime, decoder.profileLevels, dvProfileMask)) continue;
                    MediaCodecInfo.VideoCapabilities caps = decoder.getVideoCapabilities();
                    if (caps != null && (fps > 0 ? caps.areSizeAndRateSupported(width, height, fps)
                                                 : caps.isSizeSupported(width, height))) return true;
                } catch (IllegalArgumentException unsupported) {
                    // Some vendor codecs list an alias without returning its capabilities.
                }
            }
        }
        return false;
    }

    static boolean isB3110Device() {
        if (android.os.Build.VERSION.SDK_INT < 34) return false;
        String[] abis = android.os.Build.SUPPORTED_64_BIT_ABIS;
        if (abis == null) return false;
        boolean arm64 = false;
        for (String abi : abis) {
            if ("arm64-v8a".equals(abi)) {
                arm64 = true;
                break;
            }
        }
        if (!arm64) return false;
        String model = android.os.Build.MODEL != null ? android.os.Build.MODEL : "";
        String product = android.os.Build.PRODUCT != null ? android.os.Build.PRODUCT : "";
        String device = android.os.Build.DEVICE != null ? android.os.Build.DEVICE : "";
        return "B3110".equalsIgnoreCase(model)
            || "swan".equalsIgnoreCase(device)
            || product.toLowerCase(java.util.Locale.ROOT).contains("swan")
            || model.toLowerCase(java.util.Locale.ROOT).contains("b3110");
    }

    static boolean isDolbyVisionProfile5Codec(String codecStr) {
        if (codecStr == null || codecStr.isEmpty()) return false;
        String c = codecStr.trim().toLowerCase(java.util.Locale.ROOT);
        boolean prefix = c.startsWith("dvhe.05") || c.startsWith("dvh1.05")
            || c.startsWith("dav1.05") || c.startsWith("dva1.05");
        return prefix && (c.length() == 7 || c.charAt(7) == '.');
    }
}
