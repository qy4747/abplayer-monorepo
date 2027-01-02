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
        String key = mime + ":" + width + "x" + height + "@" + fps + ":" + hdr;
        return formats.computeIfAbsent(key, ignored -> probe(mime, width, height, fps, hdr));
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

    private static boolean supportsTenBit(String mime, MediaCodecInfo.CodecProfileLevel[] profiles) {
        for (MediaCodecInfo.CodecProfileLevel level : profiles) {
            int p = level.profile;
            if ("video/hevc".equals(mime) && (p == MediaCodecInfo.CodecProfileLevel.HEVCProfileMain10 ||
                    p == MediaCodecInfo.CodecProfileLevel.HEVCProfileMain10HDR10 ||
                    p == MediaCodecInfo.CodecProfileLevel.HEVCProfileMain10HDR10Plus)) return true;
            if ("video/av01".equals(mime) && (p == MediaCodecInfo.CodecProfileLevel.AV1ProfileMain10 ||
                    p == MediaCodecInfo.CodecProfileLevel.AV1ProfileMain10HDR10 ||
                    p == MediaCodecInfo.CodecProfileLevel.AV1ProfileMain10HDR10Plus)) return true;
        }
        return false;
    }

    private static boolean probe(String mime, int width, int height, float fps, boolean hdr) {
        MediaCodecInfo[] codecs = new MediaCodecList(MediaCodecList.REGULAR_CODECS).getCodecInfos();
        for (MediaCodecInfo info : codecs) {
            if (info.isEncoder() || !info.isHardwareAccelerated()) continue;
            for (String type : info.getSupportedTypes()) {
                if (!mime.equalsIgnoreCase(type)) continue;
                try {
                    MediaCodecInfo.CodecCapabilities decoder = info.getCapabilitiesForType(type);
                    if (hdr && !supportsTenBit(mime, decoder.profileLevels)) continue;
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

    static boolean isDolbyVisionProfile5Codec(String codecStr) {
        if (codecStr == null || codecStr.isEmpty()) return false;
        String c = codecStr.trim().toLowerCase(java.util.Locale.ROOT);
        boolean prefix = c.startsWith("dvhe.05") || c.startsWith("dvh1.05")
            || c.startsWith("dav1.05") || c.startsWith("dva1.05");
        return prefix && (c.length() == 7 || c.charAt(7) == '.');
    }

    /** True when a dedicated vendor Dolby Vision decoder already handles RPU reshaping & color mapping. */
    static boolean isHardwareDvDecoder(String name) {
        if (name == null || name.isEmpty()) return false;
        String n = name.trim().toLowerCase(java.util.Locale.ROOT);
        return n.contains("dolby") || n.contains(".dv.") || n.contains("_dv_")
            || n.contains("-dv-") || n.contains("dv.decoder") || n.contains("dv_decoder")
            || n.contains("dovi");
    }
}
