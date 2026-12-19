package com.abplayer.xr;

import android.media.MediaCodecInfo;
import android.media.MediaCodecList;
import java.util.concurrent.ConcurrentHashMap;

/** Query once per DASH geometry. Don't assume the panel's pixel count is a decoder limit. */
public final class DecodeCapabilities {
    private static final ConcurrentHashMap<String, Boolean> formats = new ConcurrentHashMap<>();

    public static boolean supports(String mime, int width, int height, float fps, boolean hdr) {
        String key = mime + ":" + width + "x" + height + "@" + fps + ":" + hdr;
        return formats.computeIfAbsent(key, ignored -> probe(mime, width, height, fps, hdr));
    }

    public static boolean supportsAudio(String mime) {
        if (mime == null || mime.trim().isEmpty()) return false;
        String norm = mime.trim().toLowerCase(java.util.Locale.ROOT);
        if (!norm.startsWith("audio/")) return false;
        return formats.computeIfAbsent("audio:" + norm, ignored -> probeAudio(norm));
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
}
