"""Audit a built AB Player Quest APK with the Python standard library."""
import argparse
import hashlib
import json
import re
import struct
import sys
import xml.etree.ElementTree as ET
from pathlib import Path
from zipfile import BadZipFile, ZIP_STORED, ZipFile


PROJECT = Path(__file__).resolve().parents[1]
CONTRACT = json.loads((PROJECT.parent / "contracts/schema_version.json").read_text(encoding="utf-8"))
PACKAGE = CONTRACT["android_package"]
PAIRING_SCHEME = CONTRACT["pairing_scheme"]
JAVA_NAMESPACE = "com.abplayer.xr"
ANDROID = "{http://schemas.android.com/apk/res/android}"
UNITY = "assets/bin/Data/"
ABI = "lib/arm64-v8a/"
SHADER = "assets/abplayer/FlatVideo.frag"
NOTICES = "assets/THIRD_PARTY_NOTICES.txt"
NOTICE_TERMS = ("Twemoji", "Twitter, Inc.", "jdecked/twemoji", "CC BY 4.0",
                "https://creativecommons.org/licenses/by/4.0/", "72-pixel icons to 60 pixels", "sprite atlas",
                "Inter Project Authors", "Jost Project Authors", "Roboto Project Authors", "SIL OPEN FONT LICENSE Version 1.1",
                "ISC License", "Lucide Icons and Contributors", "Permission to use, copy, modify, and/or distribute",
                "LiteRT", "Depth Anything V2", "ZipDepth", "MIT License", "Apache License")
DEPTH_LIBS = ("libLiteRt.so", "libLiteRtClGlAccelerator.so", "libabplayer_depth.so")
PICO_MONO2STEREO_LIBS = (
    "libmono2stereo_jni.so",
    "libmono2stereo_module.so",
    "libQnnHtp.so",
    "libQnnHtpV81Stub.so",
    "libQnnSystem.so",
    "libc++.so",
    "libdmabufheap.so",
)
PICO_MONO2STEREO_JNI_EXPORTS = {
    "Java_com_ss_android_spatial_videoplayer_mono2stereo_Mono2StereoJNI_tryStartMono2StereoPipeline",
    "Java_com_ss_android_spatial_videoplayer_mono2stereo_Mono2StereoJNI_procMono2StereoPipeline",
    "Java_com_ss_android_spatial_videoplayer_mono2stereo_Mono2StereoJNI_setupSurface",
    "Java_com_ss_android_spatial_videoplayer_mono2stereo_Mono2StereoJNI_threadSafeResetQueue",
}
PICO_FFMPEG_LIB = "libffmpegJNI.so"
PICO_FFMPEG_JNI_EXPORTS = {
    "JNI_OnLoad",
    "Java_androidx_media3_decoder_ffmpeg_FfmpegLibrary_ffmpegGetVersion",
    "Java_androidx_media3_decoder_ffmpeg_FfmpegLibrary_ffmpegGetInputBufferPaddingSize",
    "Java_androidx_media3_decoder_ffmpeg_FfmpegLibrary_ffmpegHasDecoder",
    "Java_androidx_media3_decoder_ffmpeg_FfmpegAudioDecoder_ffmpegInitialize",
    "Java_androidx_media3_decoder_ffmpeg_FfmpegAudioDecoder_ffmpegDecode",
    "Java_androidx_media3_decoder_ffmpeg_FfmpegAudioDecoder_ffmpegGetChannelCount",
    "Java_androidx_media3_decoder_ffmpeg_FfmpegAudioDecoder_ffmpegGetSampleRate",
    "Java_androidx_media3_decoder_ffmpeg_FfmpegAudioDecoder_ffmpegReset",
    "Java_androidx_media3_decoder_ffmpeg_FfmpegAudioDecoder_ffmpegRelease",
}
PICO_FFMPEG_CLASSES = {
    "androidx.media3.decoder.ffmpeg.FfmpegAudioRenderer",
    "androidx.media3.decoder.ffmpeg.FfmpegAudioDecoder",
    "androidx.media3.decoder.ffmpeg.FfmpegLibrary",
}
PICO_FFMPEG_METHODS = {
    ("Landroidx/media3/decoder/ffmpeg/FfmpegAudioRenderer;", "<init>",
     "(Landroid/os/Handler;Landroidx/media3/exoplayer/audio/AudioRendererEventListener;Landroidx/media3/exoplayer/audio/AudioSink;)V"),
    ("Landroidx/media3/decoder/ffmpeg/FfmpegLibrary;", "isAvailable", "()Z"),
    ("Landroidx/media3/decoder/ffmpeg/FfmpegLibrary;", "supportsFormat", "(Ljava/lang/String;)Z"),
    ("Landroidx/media3/decoder/ffmpeg/FfmpegLibrary;", "ffmpegGetVersion", "()Ljava/lang/String;"),
    ("Landroidx/media3/decoder/ffmpeg/FfmpegLibrary;", "ffmpegGetInputBufferPaddingSize", "()I"),
    ("Landroidx/media3/decoder/ffmpeg/FfmpegLibrary;", "ffmpegHasDecoder", "(Ljava/lang/String;)Z"),
    ("Landroidx/media3/decoder/ffmpeg/FfmpegAudioDecoder;", "growOutputBuffer",
     "(Landroidx/media3/decoder/SimpleDecoderOutputBuffer;I)Ljava/nio/ByteBuffer;"),
    ("Landroidx/media3/decoder/ffmpeg/FfmpegAudioDecoder;", "ffmpegInitialize", "(Ljava/lang/String;[BZII)J"),
    ("Landroidx/media3/decoder/ffmpeg/FfmpegAudioDecoder;", "ffmpegDecode",
     "(JLjava/nio/ByteBuffer;ILandroidx/media3/decoder/SimpleDecoderOutputBuffer;Ljava/nio/ByteBuffer;I)I"),
    ("Landroidx/media3/decoder/ffmpeg/FfmpegAudioDecoder;", "ffmpegGetChannelCount", "(J)I"),
    ("Landroidx/media3/decoder/ffmpeg/FfmpegAudioDecoder;", "ffmpegGetSampleRate", "(J)I"),
    ("Landroidx/media3/decoder/ffmpeg/FfmpegAudioDecoder;", "ffmpegReset", "(J[B)J"),
    ("Landroidx/media3/decoder/ffmpeg/FfmpegAudioDecoder;", "ffmpegRelease", "(J)V"),
}
PICO_RVM_LIBS = ("libabplayer_rvm.so",)
PICO_ASR_LIBS = ("libabplayer_asr.so", "libsherpa-onnx-c-api.so", "libonnxruntime.so")
PICO_ASR_JNI_EXPORTS = {
    "Java_com_abplayer_xr_NativeAsrJni_nativeCreateEngine",
    "Java_com_abplayer_xr_NativeAsrJni_nativeDestroyEngine",
    "Java_com_abplayer_xr_NativeAsrJni_nativeCancelGeneration",
    "Java_com_abplayer_xr_NativeAsrJni_nativeSegmentPcm16",
    "Java_com_abplayer_xr_NativeAsrJni_nativeRecognizeUtterance",
    "Java_com_abplayer_xr_NativeAsrJni_nativeGetBackendStatus",
    "Java_com_abplayer_xr_NativeAsrJni_nativeIsRuntimeAvailable",
    "Java_com_abplayer_xr_NativeAsrJni_nativeIsEngineReady",
}
PICO_PHASE2_METHODS = {
    ("Lcom/abplayer/xr/PlayerAPI;", "SetPicoMono2StereoEnabled", "(Z)V"),
    ("Lcom/abplayer/xr/PlayerAPI;", "SetPicoMono2StereoExtreme", "(Z)V"),
    ("Lcom/abplayer/xr/PlayerAPI;", "BindPicoSurface", "(Landroid/view/Surface;ZIIIIII)V"),
    ("Lcom/abplayer/xr/PlayerAPI;", "GetPicoHdrHardwareCaps", "()I"),
    ("Lcom/abplayer/xr/PlayerAPI;", "SetPicoNativeHdrDecoderAllowed", "(Z)V"),
    ("Lcom/abplayer/xr/PlayerAPI;", "SetPicoDv5StaticRestoreAllowed", "(Z)V"),
    ("Lcom/abplayer/xr/PlayerAPI;", "SetPicoSdrColorCalibration", "(Z)V"),
    ("Lcom/abplayer/xr/PlayerAPI;", "SetRvmMattingConfig", "(ZZFFFZLjava/lang/String;Ljava/lang/String;I)V"),
    ("Lcom/abplayer/xr/PlayerAPI;", "SetRvmMattingParams", "(FFFZ)V"),
    ("Lcom/abplayer/xr/PlayerAPI;", "GetRvmMattingStatus", "()Ljava/lang/String;"),
    ("Lcom/abplayer/xr/SmbBridge;", "startListDirectory", "(Ljava/lang/String;Ljava/lang/String;Ljava/lang/String;I)J"),
    ("Lcom/abplayer/xr/SmbBridge;", "pollJsonResult", "(J)Ljava/lang/String;"),
    ("Lcom/abplayer/xr/NativeAsrPipeline;", "startSessionScoped",
     "(Landroid/content/Context;Ljava/lang/String;Ljava/lang/String;Ljava/lang/String;ZILjava/lang/String;Ljava/lang/String;JJII)I"),
    ("Lcom/abplayer/xr/NativeAsrPipeline;", "pollSnapshotJson", "(I)Ljava/lang/String;"),
}
PICO_ONLY_RELEASE_DEX_CLASSES = {
    JAVA_NAMESPACE + ".NativeAsrPipeline",
    JAVA_NAMESPACE + ".NativeAsrJni",
    JAVA_NAMESPACE + ".SmbBridge",
}
PICO_RVM_MODELS = ("rvm_mobilenetv3_fp16.tflite",)
PICO_RVM_JNI_EXPORTS = {
    "abp_rvm_create_async",
    "abp_rvm_destroy",
    "abp_rvm_get_info",
    "abp_rvm_submit_rgba",
    "abp_rvm_reset_recurrent",
    "abp_rvm_try_acquire_alpha_r8",
    "Java_com_abplayer_xr_NativeRvmPipeline_nativeCreateAsync",
    "Java_com_abplayer_xr_NativeRvmPipeline_nativeSetWakeupCallback",
    "Java_com_abplayer_xr_NativeRvmPipeline_nativeDestroy",
    "Java_com_abplayer_xr_NativeRvmPipeline_nativeGetInfo",
    "Java_com_abplayer_xr_NativeRvmPipeline_nativeSubmitRgba",
    "Java_com_abplayer_xr_NativeRvmPipeline_nativeResetRecurrent",
    "Java_com_abplayer_xr_NativeRvmPipeline_nativeTryAcquireAlpha",
}
DEPTH_MODELS = ("zipdepth_192x320_wi8.tflite", "zipdepth_320x192_wi8.tflite", "dav2_s_392x392_wi8.tflite")
DEPTH_CALIBRATION_DEMO = "depth_calibration_demo.mp4"
DEPTH_ENGINE_EXPORTS = {
    "abp_depth_create_async",
    "abp_depth_create_from_fd_async",
    "abp_depth_destroy",
    "abp_depth_get_info",
    "abp_depth_submit_rgba",
    "abp_depth_reset_temporal",
    "abp_depth_set_adaptive_contrast",
    "abp_depth_try_acquire_r16",
    "abp_depth_try_acquire_fp16",
    "abp_depth_run_selftest",
    "Java_com_abplayer_xr_NativeDepthPipeline_nativeCreateFromFdAsync",
    "Java_com_abplayer_xr_NativeDepthPipeline_nativeCreateAsync",
    "Java_com_abplayer_xr_NativeDepthPipeline_nativeDestroy",
    "Java_com_abplayer_xr_NativeDepthPipeline_nativeGetInfo",
    "Java_com_abplayer_xr_NativeDepthPipeline_nativeSubmitRgba",
    "Java_com_abplayer_xr_NativeDepthPipeline_nativeResetTemporal",
    "Java_com_abplayer_xr_NativeDepthPipeline_nativeSetAdaptiveContrast",
    "Java_com_abplayer_xr_NativeDepthPipeline_nativeTryAcquireDepth",
    "Java_com_abplayer_xr_NativeDepthPipeline_nativeSetWakeupCallback",
}
JNI = "Java_com_abplayer_xr_PlayerAPI_SendHardwareBufferToNative"
CORE = {"PlayerAPI", "VideoOutput", "HardwareFrames", "NativeDepthPipeline", "AbPlayerActivity", "ExternalLaunchParser", "ExternalProviderBridge", "BiliAccountBridge",
        "BiliWebLoginBridge", "HardwareSurfaceWebView", "WebBrowserBridge", "SpatialAudio", "SpatialAudioProcessor", "SpatialDsp"}
MEDIA3 = {"androidx.media3.exoplayer.ExoPlayer", "androidx.media3.exoplayer.hls.HlsMediaSource",
          "androidx.media3.exoplayer.dash.DashMediaSource",
          "androidx.media3.exoplayer.source.MergingMediaSource",
          "androidx.media3.exoplayer.source.ConcatenatingMediaSource2",
          "androidx.media3.exoplayer.source.FilteringMediaSource",
          "androidx.media3.exoplayer.source.SingleSampleMediaSource",
          "androidx.media3.datasource.okhttp.OkHttpDataSource"}
# Rejection criteria for retired packages, DEX payloads and serialized brands.
RETIRED = ("interdime", "com.interdime", "photon.pure", "PhotonPure", "PhotonUnity",
           "PhotonStudio", "PhotonPlaybackObserver", "photon-myplayer-media3.dex",
           "photon-xr", "photon-unity-pure", "photon/FlatVideo.frag",
           "com/interdime/myplayer/FlatFeatherRenderer", "com/interdime/myplayer/PlaybackMonitor",
           "9665b416-312a-4c41-85fc-b1742d1b523b")
REPLAY = {"XrReplay", "ReplayInput", "ReplayProbe"}
RETIRED_TYPES = ("UIThemeToggle", "UIThemeGraphicStyle", "UIThemeSpriteStyle",
                 "EnableFrostedGlassUIPanelView", "SwitchEnvironmentManager")
PLAYER_CALLBACKS = {
    "OnFlatOverlayModeEnabled", "OnFlatOverlayModeDisabled", "OnPanoModeEnabled", "OnPanoModeDisabled",
    "UpdateVideoTime", "UpdateVideoProgressSliderValue", "OnVideoHighestResolutionChanged", "OnVideoDimensionsChanged", "OnPlaybackEnded",
    "OnResumeSeekFrameRendered", "OnResumeSeekFailed", "OnTrackedFlatFrame", "OnTrackedUnityFrame", "OnTrackedPlaybackError",
    "OnNativeDepthStateChanged",
    "OnSecondaryTrackReady", "OnSecondaryTrackFailed", "OnTrackSwitchCommitted", "OnVideoHighestBitrateChanged",
    "OnPlayedFiveSeconds", "OnPlayedOneMinute", "IsPlayStatusChangedByNative", "IsLoadingStatusChangedByNative",
    "AspectRatioChangedByNative", "OnSeekableChangedByNative", "OnNativeSubtitleCues", "OnNativeSubtitleAvailable",
    "OnNativeLoadingTelemetry", "OnChromaKeyShaderFailed",
}
PLAYER_METHODS = PLAYER_CALLBACKS | {
    "PlayDescriptor", "PrepareSecondaryDescriptor", "SetPlaybackSpeed",
    "PrepareSecondaryTrack", "CommitTrackSwitch", "CancelSecondaryTrack", "StopSession", "BeginSelection",
    "ResetSelection", "GetSurfaceEventBase", "GetUpdateTextureFunction", "TryTakeSurfaceFrame", "RequestOnDevice3D",
}


def require(condition, message):
    if not condition:
        raise ValueError(message)


def u32(data, offset):
    return struct.unpack_from("<I", data, offset)[0]


def chunks(data, start, end):
    while start < end:
        kind, header, size = struct.unpack_from("<HHI", data, start)
        require(8 <= header <= size <= end - start, "invalid Android resource chunk")
        yield kind, header, memoryview(data)[start:start + size]
        start += size


def string_pool(pool):
    count, _, flags, base = struct.unpack_from("<4I", pool, 8)
    header = struct.unpack_from("<H", pool, 2)[0]
    utf8 = bool(flags & 0x100)

    def length(pos, wide):
        if wide:
            n = struct.unpack_from("<H", pool, pos)[0]
            if n & 0x8000:
                return ((n & 0x7fff) << 16) + struct.unpack_from("<H", pool, pos + 2)[0], pos + 4
            return n, pos + 2
        n = pool[pos]
        return (((n & 127) << 8) + pool[pos + 1], pos + 2) if n & 128 else (n, pos + 1)

    result = []
    for i in range(count):
        pos = base + u32(pool, header + i * 4)
        n, pos = length(pos, not utf8)
        if utf8:
            n, pos = length(pos, False)  # UTF-16 character count precedes the UTF-8 byte count.
        raw = pool[pos:pos + n * (1 if utf8 else 2)]
        result.append(bytes(raw).decode("utf-8" if utf8 else "utf-16le", errors="replace"))
    return result


def manifest_tree(data):
    kind, header, size = struct.unpack_from("<HHI", data)
    require(kind == 3 and size == len(data), "expected a binary Android manifest")
    pool, stack, root = [], [], None
    for kind, _, chunk in chunks(data, header, size):
        if kind == 1:
            pool = string_pool(chunk)
        elif kind == 0x102:
            node = ET.Element(pool[u32(chunk, 20)])
            start, stride, count = struct.unpack_from("<3H", chunk, 24)
            for i in range(count):
                ns, name, raw, _, _, typ, value = struct.unpack_from("<IIIHBBI", chunk, 16 + start + i * stride)
                key = ("" if ns == 0xffffffff else "{" + pool[ns] + "}") + pool[name]
                if raw != 0xffffffff:
                    value = pool[raw]
                elif typ == 3:
                    value = pool[value]
                elif typ == 0x12:
                    value = "true" if value else "false"
                elif typ == 1:
                    value = f"@{value:08x}"
                node.set(key, str(value))
            if stack:
                stack[-1].append(node)
            else:
                root = node
            stack.append(node)
        elif kind == 0x103:
            require(stack.pop().tag == pool[u32(chunk, 20)], "unbalanced Android manifest")
    require(root is not None and root.tag == "manifest" and not stack, "incomplete Android manifest")
    return root


def resource_string(arsc, ref):
    """Resolve the default value of the launcher label in resources.arsc."""
    package_id, type_id, entry = ref >> 24, (ref >> 16) & 255, ref & 65535
    pool = []
    for kind, header, data in chunks(arsc, struct.unpack_from("<H", arsc, 2)[0], len(arsc)):
        if kind == 1:
            pool = string_pool(data)
        if kind != 0x200 or u32(data, 8) != package_id:
            continue
        type_offset = u32(data, 284) if header >= 288 else 0
        for child, h, table in chunks(data, header, len(data)):
            if child != 0x201 or table[8] + type_offset != type_id or any(table[24:20 + u32(table, 20)]):
                continue
            flags, count, base = table[9], u32(table, 12), u32(table, 16)
            if flags & 1:  # sparse (index, offset / 4) pairs
                offsets = dict(struct.iter_unpack("<HH", table[h:h + count * 4]))
                if entry not in offsets:
                    continue
                offset = offsets[entry] * 4
            elif entry >= count:
                continue
            elif flags & 2:
                short = struct.unpack_from("<H", table, h + entry * 2)[0]
                if short == 65535:
                    continue
                offset = short * 4
            else:
                offset = u32(table, h + entry * 4)
                if offset == 0xffffffff:
                    continue
            pos = base + offset
            length, ef = struct.unpack_from("<HH", table, pos)
            if ef & 8:
                typ, val = ef >> 8, u32(table, pos + 4)
            else:
                typ, val = table[pos + length + 3], u32(table, pos + length + 4)
            if typ == 3:
                return pool[val]
    raise ValueError(f"missing default string resource @{ref:08x}")


def check_deep_links(app, launcher):
    # Android combines all <data> attributes in a single filter. Do not allow
    # the two hosts to share a filter, even if the individual nodes look valid.
    require(PAIRING_SCHEME == "abplayer-dist" and CONTRACT["protocol_version"] == 2, "unsafe pairing contract")
    expected = {"abplayer": "play", PAIRING_SCHEME: "config"}
    found = []
    for receiver in [*app.findall("activity"), *app.findall("activity-alias")]:
        for f in receiver.findall("intent-filter"):
            schemes = {d.get(ANDROID + "scheme") for d in f.findall("data")} - {None}
            hosts = {d.get(ANDROID + "host") for d in f.findall("data")} - {None}
            for scheme in expected.keys() & schemes:
                require(receiver is launcher and schemes == {scheme} and hosts == {expected[scheme]},
                        f"ambiguous {scheme} receiver or legacy pairing entry point")
                require(any(n.get(ANDROID + "name") == "android.intent.action.VIEW" for n in f.findall("action"))
                        and {"android.intent.category.DEFAULT", "android.intent.category.BROWSABLE"} <=
                        {n.get(ANDROID + "name") for n in f.findall("category")}, f"incomplete {scheme} intent filter")
                found.append(scheme)
    require(sorted(found) == sorted(expected), "expected independent external playback and distribution pairing filters")


def check_manifest(apk, debug, expected_code=None, expected_name=None, pico=False, package_suffix=""):
    root = manifest_tree(apk.read("AndroidManifest.xml"))
    require(root.get("package") == PACKAGE + package_suffix, "incorrect applicationId")
    code = int(root.get(ANDROID + "versionCode", "0"))
    require(1 <= code <= 2100000000, f"invalid versionCode {code}")
    require(expected_code is None or code == expected_code, f"versionCode {code}, expected {expected_code}")
    version_name = root.get(ANDROID + "versionName", "")
    require(version_name.strip(), "missing versionName")
    require(expected_name is None or version_name == expected_name,
            f"versionName {version_name!r}, expected {expected_name!r}")
    require(any(n.get(ANDROID + "name") == "com.abplayer.action.MEDIA_PROVIDER"
                for n in root.findall("queries/intent/action")), "missing media provider query")
    app = root.find("application")
    require(app is not None, "missing application")
    require((app.get(ANDROID + "debuggable", "false") == "true") == debug, "manifest build type mismatch")
    launchers = []
    for activity in [*app.findall("activity"), *app.findall("activity-alias")]:
        for f in activity.findall("intent-filter"):
            actions = {n.get(ANDROID + "name") for n in f.findall("action")}
            categories = {n.get(ANDROID + "name") for n in f.findall("category")}
            if "android.intent.action.MAIN" in actions and "android.intent.category.LAUNCHER" in categories:
                launchers.append(activity)
    require(len(launchers) == 1, "expected exactly one MAIN/LAUNCHER activity")
    activity = launchers[0]
    name = activity.get(ANDROID + "name")
    launch_mode = activity.get(ANDROID + "launchMode", "")
    require(name == JAVA_NAMESPACE + ".AbPlayerActivity" and activity.get(ANDROID + "exported") == "true"
            and activity.get(ANDROID + "enabled", "true") == "true"
            and launch_mode in ("2", "singleTask"),
            f"invalid Wave 2 singleTask launcher: name={name} launchMode={launch_mode}")
    all_activities = {a.get(ANDROID + "name") for a in app.findall("activity")}
    require("com.unity3d.player.UnityPlayerActivity" not in all_activities,
            "legacy UnityPlayerActivity survived manifest merger alongside AbPlayerActivity")
    require("com.unity3d.player.appui.AppUIActivity" not in all_activities,
            "unused transitive AppUIActivity survived manifest merger alongside AbPlayerActivity")
    meta = {m.get(ANDROID + "name"): m.get(ANDROID + "value") for m in activity.findall("meta-data")}
    if pico:
        xr = {n.get(ANDROID + "name"): n.get(ANDROID + "value") for n in app.findall("meta-data")}
        require(xr.get("pvr.app.type") == "vr", "missing PICO immersive application declaration")
        require(xr.get("enable_scene_anchor") == "1", "PICO scene anchor capability missing")
        require(xr.get("pvr.sdk.version") == "Unity_OpenXR_6.3.2", "wrong PICO XR SDK")
        require(xr.get("unityplayer.SkipPermissionsDialog") == "true",
                "PICO room and camera access must stay opt-in after the first XR frame")
        require(not any(k.startswith("com.oculus.") for k in (*meta, *xr)), "Quest manifest in PICO package")
    else:
        require(meta.get("com.oculus.vr.focusaware") == "true", "AbPlayerActivity missing com.oculus.vr.focusaware=true")
    has_vr_main = False
    has_video_view = False
    has_ext_mimes = False
    check_deep_links(app, activity)
    for f in activity.findall("intent-filter"):
        actions = {n.get(ANDROID + "name") for n in f.findall("action")}
        categories = {n.get(ANDROID + "name") for n in f.findall("category")}
        datas = f.findall("data")
        if ("android.intent.action.MAIN" in actions and "android.intent.category.LAUNCHER" in categories
                and (pico or "com.oculus.intent.category.VR" in categories)):
            has_vr_main = True
        if "android.intent.action.VIEW" in actions and "android.intent.category.DEFAULT" in categories:
            if any(d.get(ANDROID + "mimeType") == "video/*" for d in datas):
                has_video_view = True
            if (any(d.get(ANDROID + "mimeType") == "application/x-matroska" for d in datas) and
                    any(d.get(ANDROID + "mimeType") == "application/dash+xml" for d in datas)):
                has_ext_mimes = True
    require(has_vr_main, "AbPlayerActivity missing MAIN/LAUNCHER/VR intent filter")
    require(has_video_view, "AbPlayerActivity missing ACTION_VIEW video/* intent filter")
    require(has_ext_mimes, "AbPlayerActivity missing application/x-matroska or application/dash+xml MIME types")
    label = activity.get(ANDROID + "label", app.get(ANDROID + "label", ""))
    if label.startswith("@"):
        label = resource_string(apk.read("resources.arsc"), int(label[1:], 16))
    require(label == "AB Player", f"unexpected app label {label!r}")
    features = {n.get(ANDROID + "name") for n in root.findall("uses-feature")}
    permissions = {n.get(ANDROID + "name") for n in root.findall("uses-permission")}
    if pico:
        require(app.get(ANDROID + "networkSecurityConfig"), "PICO LAN network config missing")
        required = {"com.picovr.permission.SPATIAL_DATA", "com.picovr.permission.EYE_TRACKING",
                    "com.picovr.permission.HAND_TRACKING", "android.permission.CAMERA"}
        require(required <= permissions, "PICO permissions missing " + str(required - permissions))
        for feature in ("android.hardware.camera", "android.hardware.camera.autofocus"):
            matches = [n for n in root.findall("uses-feature") if n.get(ANDROID + "name") == feature]
            require(matches and all(n.get(ANDROID + "required") == "false" for n in matches),
                    f"PICO {feature} must remain optional")
        require(not any(k.startswith(("com.oculus.", "oculus.")) for k in features | permissions), "Oculus feature in PICO APK")
    else:
        require("oculus.software.overlay_keyboard" in features, "missing Quest overlay keyboard feature")
        require("com.oculus.permission.BOUNDARY_VISIBILITY" in permissions,
                "missing contextual com.oculus.permission.BOUNDARY_VISIBILITY permission")
    require("com.oculus.feature.BOUNDARYLESS_APP" not in features,
            "global BOUNDARYLESS_APP declared alongside immersive VR360 mode")
    native_libs = {
        n.get(ANDROID + "name"): n.get(ANDROID + "required", "true")
        for n in app.findall("uses-native-library")
    }
    for lib_name in ("libOpenCL.so", "libvndksupport.so"):
        require(native_libs.get(lib_name) == "false",
                f"AndroidManifest missing optional <uses-native-library android:name='{lib_name}' android:required='false'/> for API 31+ LiteRT OpenCL")
    if pico:
        require(native_libs.get("libcdsprpc.so") == "false",
                "PICO AndroidManifest missing optional <uses-native-library android:name='libcdsprpc.so' android:required='false'/> for QNN HTP V81")
        queried_pkgs = {
            p.get(ANDROID + "name")
            for q in root.findall("queries")
            for p in q.findall("package")
        }
        require("com.picoxr.videoplayer" in queried_pkgs,
                "PICO AndroidManifest <queries> missing com.picoxr.videoplayer for B3110 Mono2Stereo model extraction")
    return name, label, app, permissions, code, version_name


def dex_classes(dex):
    require(dex.startswith(b"dex\n"), "invalid DEX magic")
    strings, types, count, classes = (u32(dex, offset) for offset in (60, 68, 96, 100))
    for i in range(count):
        type_index = u32(dex, classes + 32 * i)
        string_index = u32(dex, types + 4 * type_index)
        start = u32(dex, strings + 4 * string_index)
        while dex[start] & 128:
            start += 1
        start += 1
        descriptor = dex[start:dex.index(0, start)]
        yield descriptor[1:-1].decode("utf8", errors="replace").replace("/", ".")


def dex_defined_methods(dex, class_descriptors):
    """Yield (class_descriptor, method_name, proto_descriptor) defined in class_data_item for selected classes."""
    require(dex.startswith(b"dex\n"), "invalid DEX magic")
    strings_off, types_off, protos_off, methods_off, cls_count, cls_off = (
        u32(dex, offset) for offset in (60, 68, 76, 92, 96, 100))

    def read_uleb(pos):
        val = shift = 0
        while True:
            b = dex[pos]
            pos += 1
            val |= (b & 0x7f) << shift
            if not (b & 0x80):
                return val, pos
            shift += 7

    def get_string(idx):
        start = u32(dex, strings_off + 4 * idx)
        _, start = read_uleb(start)
        return dex[start:dex.index(0, start)].decode("utf8", errors="replace")

    def get_type(idx):
        return get_string(u32(dex, types_off + 4 * idx))

    def get_proto(idx):
        _, ret_idx, params_off = struct.unpack_from("<3I", dex, protos_off + 12 * idx)
        params = []
        if params_off:
            pcount = u32(dex, params_off)
            for j in range(pcount):
                params.append(get_type(struct.unpack_from("<H", dex, params_off + 4 + 2 * j)[0]))
        return "(" + "".join(params) + ")" + get_type(ret_idx)

    for i in range(cls_count):
        base = cls_off + 32 * i
        type_idx = u32(dex, base)
        desc = get_type(type_idx)
        if desc not in class_descriptors:
            continue
        data_off = u32(dex, base + 24)
        if not data_off:
            continue
        pos = data_off
        sf, pos = read_uleb(pos)
        inf, pos = read_uleb(pos)
        dm, pos = read_uleb(pos)
        vm, pos = read_uleb(pos)
        for _ in range((sf + inf) * 2):
            _, pos = read_uleb(pos)
        for count in (dm, vm):
            midx = 0
            for _ in range(count):
                diff, pos = read_uleb(pos)
                _, pos = read_uleb(pos)  # access_flags
                _, pos = read_uleb(pos)  # code_off
                midx += diff
                c_idx, p_idx, n_idx = struct.unpack_from("<HHI", dex, methods_off + 8 * midx)
                yield (get_type(c_idx), get_string(n_idx), get_proto(p_idx))


def elf_exports(elf, min_size=4096):
    require(len(elf) >= min_size and elf[:6] == b"\x7fELF\x02\x01" and struct.unpack_from("<HH", elf, 16) == (3, 183),
            "Vulkan bridge must be an ARM64 little-endian shared library")
    programs, base = struct.unpack_from("<QQ", elf, 32)
    header, phsize, phnum, stride, count = struct.unpack_from("<5H", elf, 52)
    require(header == 64 and phsize == 56 and phnum and programs + phsize * phnum <= len(elf)
            and stride == 64 and count and base + stride * count <= len(elf), "truncated ELF headers")
    executable = []
    for i in range(phnum):
        kind, flags, offset, vaddr, _, size, memsz, align = struct.unpack_from("<II6Q", elf, programs + i * phsize)
        require(offset + size <= len(elf), "truncated ELF segment")
        if kind == 1:
            require(align >= 16384, f"ELF PT_LOAD segment alignment {align} < 16384 (16KB page requirement)")
            if flags & 1:
                require(0 < size <= memsz, "empty ELF executable segment")
                executable.append((vaddr, vaddr + size))
    sections = [struct.unpack_from("<IIQQQQIIQQ", elf, base + i * stride) for i in range(count)]
    exported = set()
    for section in sections:
        require(section[1] == 8 or section[4] + section[5] <= len(elf), "truncated ELF section")
        if section[1] != 11:  # SHT_DYNSYM
            continue
        strings = sections[section[6]]
        require(strings[1] == 3 and section[9] == 24 and section[5] % 24 == 0, "invalid ELF dynamic symbols")
        for offset in range(section[4], section[4] + section[5], section[9]):
            idx, info, visibility, defined, address, size = struct.unpack_from("<IBBHQQ", elf, offset)
            if defined and info >> 4 in (1, 2) and info & 15 == 2 and visibility & 3 in (0, 3):
                require(any(start <= address < end and address + size <= end for start, end in executable),
                        "ELF export outside executable segment")
                pos = strings[4] + idx
                exported.add(elf[pos:elf.index(0, pos, strings[4] + strings[5])].decode("ascii"))
    return exported


def aligned_string(data, pos):
    """A Unity length-prefixed string, padded to a four-byte boundary."""
    end = pos + 4 + u32(data, pos)
    aligned = (end + 3) & ~3
    require(aligned <= len(data), "truncated Unity string")
    return data[pos + 4:end].decode("utf-8"), aligned


def unity_objects(apk, member, minimum):
    return serialized_objects(apk.read(UNITY + member), member, minimum)


def serialized_objects(data, member, minimum):
    """Read the object index and external file names of a stripped Android serialized file v22."""
    require(len(data) >= minimum, f"{member}: Unity data too small")
    metadata_size, size, start = struct.unpack_from(">IQQ", data, 20)
    require(struct.unpack_from(">I", data, 8)[0] == 22 and data[16] == 0 and size == len(data)
            and 48 < 48 + metadata_size <= start < size, f"{member}: invalid Unity serialized header")
    meta = data[48:48 + metadata_size]
    version_end = meta.index(0)
    platform, tree, count = struct.unpack_from("<iBI", meta, version_end + 1)
    require(meta[:version_end].startswith(b"6000.") and platform == 13 and tree == 0,
            f"{member}: expected stripped Unity 6 Android data")
    pos = version_end + 10
    types = []
    for _ in range(count):
        cls = u32(meta, pos)
        types.append(cls)
        pos += 23 + (16 if cls == 114 else 0)  # MonoBehaviour adds its script hash.
    count = u32(meta, pos)
    pos = (pos + 7) & ~3
    require(0 < count <= (len(meta) - pos) // 24, f"{member}: invalid Unity object table")
    objects = {}
    for _ in range(count):
        key, relative, length, type_index = struct.unpack_from("<qQII", meta, pos)
        pos += 24
        offset = start + relative
        require(key not in objects and type_index < len(types) and length <= size - offset,
                f"{member}: invalid Unity object extent")
        objects[key] = types[type_index], data[offset:offset + length]
    pos += 4 + 12 * u32(meta, pos)  # File-local script identifiers.
    count = u32(meta, pos)
    pos += 4
    externals = []
    for _ in range(count):
        pos = meta.index(0, pos) + 21  # Empty asset name, GUID and type precede the path.
        end = meta.index(0, pos)
        externals.append(meta[pos:end].decode("utf-8"))
        pos = end + 1
    return objects, externals


EXPECTED_OVERLAY_CANVASES = (
    "UIParent/TopBar/Canvas",
    "UIParent/TopBar/VideoProgressBar/Canvas",
    "UIParent/LeftBar/Canvas",
    "UIParent/PositionControllerBar/Canvas",
    "UIParent/SizeControllerBar/Canvas",
    "UIParent/SizeControllerLeftBar/Canvas",
    "UIParent/MainContentRoot/PanoButtonTransform/Canvas",
    "UIParent/SearchPanel/Canvas",
    "UIParent/SharedBackgroundPanel/Canvas",
    "UIParent/SettingsPanel/Canvas",
)
EXPECTED_OVERLAY_RENDERERS = (
    "UIParent/MainContentRoot/LoadingIcon",
)


def scene_hierarchy(scene):
    game_objects = {}
    go_transform = {}
    transform_parent = {}
    for ident, (cls, data) in scene.items():
        if cls == 1:
            count = u32(data, 0)
            name, pos = aligned_string(data, 8 + 12 * count)
            active = data[pos + 2] == 1
            comps = list(struct.iter_unpack("<iq", data[4:4 + 12 * count]))
            game_objects[ident] = (name, active, comps)
            for file_id, comp_id in comps:
                if file_id == 0 and comp_id in scene and scene[comp_id][0] in (4, 224):
                    go_transform[ident] = comp_id
        elif cls in (4, 224):
            file_go, go_id = struct.unpack_from("<iq", data, 0)
            require(file_go == 0, "Transform gameObject must be scene-local")
            child_count = u32(data, 52)
            file_father, father_id = struct.unpack_from("<iq", data, 56 + 12 * child_count)
            transform_parent[ident] = (go_id, father_id if file_father == 0 else 0)

    def node_state(go_id):
        require(go_id in game_objects and go_id in go_transform, f"unresolvable GameObject {go_id}")
        names = []
        active_chain = True
        visited = set()
        tr = go_transform[go_id]
        while tr:
            require(tr not in visited and tr in transform_parent, f"invalid Transform chain at {tr}")
            visited.add(tr)
            owner_id, father_id = transform_parent[tr]
            name, self_active, _ = game_objects[owner_id]
            names.append(name)
            active_chain = active_chain and self_active
            tr = father_id
        names.reverse()
        return "/".join(names), active_chain

    return game_objects, node_state


def overlay_sources(component, scene, node_state=None):
    if node_state is None:
        _, node_state = scene_hierarchy(scene)
    # The serialized MonoBehaviour name follows the script PPtr at byte 28.
    _, pos = aligned_string(component, 28)
    sources = {}
    # Unity native class IDs for Canvas and Renderer-derived components.
    renderers = {23, 25, 26, 96, 120, 137, 199, 212, 73398921, 483693784, 1971053207}
    specs = (
        ("sourceCanvases", EXPECTED_OVERLAY_CANVASES, {223}),
        ("sourceRenderers", EXPECTED_OVERLAY_RENDERERS, renderers),
    )
    for field, expected_paths, classes in specs:
        expected = len(expected_paths)
        count = u32(component, pos)
        require(count == expected, f"SharedOVROverlayCanvas.{field}: expected {expected} references, got {count}")
        pos += 4
        seen = set()
        actual_paths = []
        for index in range(count):
            file_id, path_id = struct.unpack_from("<iq", component, pos)
            pos += 12
            require(file_id == 0 and path_id != 0 and path_id in scene and scene[path_id][0] in classes
                    and path_id not in seen, f"SharedOVROverlayCanvas.{field}[{index}]: invalid scene reference")
            seen.add(path_id)
            owner_file, owner_go = struct.unpack_from("<iq", scene[path_id][1], 0)
            require(owner_file == 0, f"SharedOVROverlayCanvas.{field}[{index}]: external owner")
            node_path, _ = node_state(owner_go)
            actual_paths.append(node_path)
        require(tuple(actual_paths) == expected_paths,
                f"SharedOVROverlayCanvas.{field}: unexpected bound paths {actual_paths}")
        sources[field] = count
    return sources


def check_unity(apk):
    managers, _ = unity_objects(apk, "globalgamemanagers", 4096)
    settings, = [data for cls, data in managers.values() if cls == 141]  # BuildSettings
    pos = 0
    lists = []
    for _ in range(2):  # scenes, preloadedPlugins
        count = u32(settings, pos)
        pos += 4
        entries = []
        for _ in range(count):
            value, pos = aligned_string(settings, pos)
            entries.append(value)
        lists.append(entries)
    scenes, plugins = lists
    require(scenes and scenes[0] == "Assets/Scenes/ABPlayer.unity", "wrong Unity startup scene")
    require("libvulkansurface" in plugins, "Vulkan bridge absent from BuildSettings.preloadedPlugins")

    scene, externals = unity_objects(apk, "level0", 16384)
    game_objects, node_state = scene_hierarchy(scene)
    scripts, _ = unity_objects(apk, "globalgamemanagers.assets", 4096)
    script_file = externals.index("globalgamemanagers.assets") + 1
    expected = {"MyVulkanSurfacePlugin": "MyVulkanSurfacePlugin", "UIParent": "SharedOVROverlayCanvas",
                "SharedBackgroundPanel": "PassthroughFrostedPanel"}
    found = set()
    sources = {}
    search_panels = []
    for owner, (name, self_active, comps) in game_objects.items():
        if name == "SearchPanel":
            path, active_in_hierarchy = node_state(owner)
            require(path == "UIParent/SearchPanel", f"unexpected SearchPanel hierarchy path: {path}")
            require(self_active, "SearchPanel.m_IsActive must be 1")
            require(active_in_hierarchy, "SearchPanel must be active in startup hierarchy")
            search_panels.append(owner)
        if name not in expected:
            continue
        for file_id, ident in comps:
            if file_id != 0:
                continue
            kind, component = scene[ident]
            if kind != 114 or struct.unpack_from("<iq", component) != (0, owner) or not component[12]:
                continue
            file_id, ident = struct.unpack_from("<iq", component, 16)
            if file_id != script_file:
                continue
            kind, script = scripts[ident]
            if kind == 115:  # MonoScript: name, execution order, properties hash, type identity.
                _, pos = aligned_string(script, 0)
                klass, pos = aligned_string(script, pos + 20)
                namespace, pos = aligned_string(script, pos)
                assembly, _ = aligned_string(script, pos)
                if (klass, namespace, assembly) == (expected[name], "ABPlayer", "Assembly-CSharp"):
                    found.add(name)
                    if klass == "SharedOVROverlayCanvas":
                        sources = overlay_sources(component, scene, node_state)
    require(found == expected.keys(), "missing startup composition bindings: " + str(sorted(expected.keys() - found)))
    require(len(search_panels) == 1, "expected one active SearchPanel in level0")
    return scenes[0], sorted(expected.values()), dict(searchPanelActive=True, **sources)


def managed_methods(metadata):
    header = struct.unpack_from("<70I", metadata)
    require(header[:2] == (0xFAB11BAF, 31), "expected Unity 6 IL2CPP metadata v31")
    for field, stride in ((6, 1), (12, 36), (40, 88), (42, 40)):
        start, size = header[field:field + 2]
        require(size > 0 and size % stride == 0 and start + size <= len(metadata), "invalid IL2CPP table")

    def string(index):
        require(0 <= index < header[7], "invalid IL2CPP string index")
        offset = header[6] + index
        return metadata[offset:metadata.index(0, offset, header[6] + header[7])].decode()

    methods = {}
    for offset in range(header[42], header[42] + header[43], 40):
        image = struct.unpack_from("<10i", metadata, offset)
        if string(image[0]).removesuffix(".dll") != "Assembly-CSharp":
            continue
        require(0 <= image[2] < image[2] + image[3] <= header[41] // 88, "invalid Assembly-CSharp type range")
        types = [struct.unpack_from("<16i8H", metadata, header[40] + index * 88)
                 for index in range(image[2], image[2] + image[3])]
        owners = {row[2]: string(row[1]) + "." + string(row[0]) for row in types if row[3] < 0}
        for index, row in enumerate(types, image[2]):
            if row[3] >= 0:
                if row[3] not in owners:
                    continue
                owner = owners[row[3]] + "+" + string(row[0])
            else:
                owner = owners[row[2]]
            names = set()
            if row[16]:
                require(0 <= row[9] < row[9] + row[16] <= header[13] // 36, "invalid IL2CPP method range")
            for i in range(row[9], row[9] + row[16]):
                name, declaring = struct.unpack_from("<II", metadata, header[12] + i * 36)
                require(declaring == index, "invalid IL2CPP method owner")
                names.add(string(name))
            methods[owner] = names
    return methods


def private_addresses(data):
    """Find private IPv4 literals, including bare hosts in binary assets.

    >>> ip = ".".join(("10", "0", "0", "0"))
    >>> version = ".".join(("10", "00", "000", "0"))
    >>> sample = f"Demo, Version={ip}, Culture=neutral <MinimumVersion>{version}</MinimumVersion> http://{ip}:80"
    >>> all(list(private_addresses(sample.encode(enc))) == [ip]
    ...     for enc in ("ascii", "utf-16le", "utf-16be"))
    True
    >>> host = ".".join(("10", "23", "45", "67"))
    >>> hosts = f"http://{host}./video {host}.example {host}.8"
    >>> all(list(private_addresses(hosts.encode(enc))) == [host]
    ...     for enc in ("ascii", "utf-16le", "utf-16be"))
    True
    """
    # Start on the first digit. Wide ASCII has the same inter-character padding in both byte orders.
    for gap in (b"", b"\0"):
        step = 1 + len(gap)

        def packed(text):
            return text.encode("utf-16le")[:-1] if gap else text.encode("ascii")

        prefixes = [packed(p) for p in ("10.", "172.", "192.168.")]
        if not any(p in data for p in prefixes):
            continue
        starts = b"|".join(re.escape(p) for p in prefixes)
        version_fields = [(packed(left) + gap, gap + packed(right)) for left, right in
                          ((", Version=", ", Culture="), ("<MinimumVersion>", "</MinimumVersion>"))]
        for hit in re.finditer(starts, data):
            i = hit.start()
            if i >= step and data[i-step] in b"0123456789." and data[i-step+1:i] == gap:
                continue
            # A 15-character IPv4 literal may be followed by a DNS root dot and a URL delimiter.
            sample = data[i:i + 17 * step]
            if gap:
                sample = re.match(rb"[\x00-\x7f](?:\0[\x00-\x7f]){0,16}", sample)[0][::step]
            ip = re.match(rb"([0-9]{1,3}(?:\.[0-9]{1,3}){3})(?![0-9])", sample)
            if ip:
                tail = sample[ip.end():]
                if tail.startswith(b".") and len(tail) > 1 and tail[1] not in b"/:?# \t\r\n\0\"'":
                    continue
                end = i + len(ip[1]) * step - len(gap)
                if any(data.endswith(left, 0, i) and data.startswith(right, end) for left, right in version_fields):
                    continue
                a, b, c, d = map(int, ip[1].split(b"."))
                if max(a, b, c, d) < 256 and (a == 10 or (a == 172 and 16 <= b <= 31) or (a, b) == (192, 168)):
                    yield ip[1].decode("ascii")


def dev_default_addresses(project):
    settings = project / "ProjectSettings/ProjectSettings.asset"
    source = project / "Assets/ABPlayer/Scripts/DevDefaults.cs"
    if not settings.is_file() or not source.is_file():
        return set()
    text = settings.read_text(encoding="utf-8", errors="ignore")
    block = re.search(r"(?ms)^  scriptingDefineSymbols:\s*\n((?:    [^\n]+\n)*)", text)
    match = re.search(r"(?m)^    Android:\s*(.*)$", block.group(1)) if block else None
    defines = {token.strip() for token in (match.group(1) if match else "").split(";") if token.strip()}
    if "ABPLAYER_DEV_DEFAULTS" not in defines:
        return set()
    return set(private_addresses(source.read_bytes()))


def audit(path, debug, expected_code=None, expected_name=None, pico=False, native_bridge=None, package_suffix=""):
    with ZipFile(path) as apk:
        names = set(apk.namelist())
        require(len(names) == len(apk.infolist()), "duplicate ZIP member")
        activity, label, app, permissions, code, version_name = check_manifest(
            apk, debug, expected_code, expected_name, pico, package_suffix=package_suffix)
        bridge = ABI + "libvulkansurface.so"
        expected = {bridge, SHADER, NOTICES, UNITY + "level0", UNITY + "globalgamemanagers", UNITY + "globalgamemanagers.assets",
                    UNITY + "RuntimeInitializeOnLoads.json", UNITY + "Managed/Metadata/global-metadata.dat"}
        meta_libs = {"libOVRPlugin.so", "libmrutilitykitshared.so"}
        pico_libs = {"libPxrPlatform.so", PICO_FFMPEG_LIB, *PICO_MONO2STEREO_LIBS, *PICO_RVM_LIBS, *PICO_ASR_LIBS}
        expected.update(ABI + n for n in ("libil2cpp.so", "libunity.so", "libUnityOpenXR.so", "libopenxr_loader.so",
                                           *(pico_libs if pico else meta_libs), *DEPTH_LIBS))
        require(not ({Path(n).name for n in names} & (meta_libs if pico else pico_libs)), "cross-platform XR plugin")
        require(not any(n.startswith("assets/mono2stereo/") for n in names),
                "pretrained B3110 Mono2Stereo models must never be bundled in APK")
        if pico:
            expected.update("assets/Rvm/" + m for m in PICO_RVM_MODELS)
        else:
            require(not any(n.lower().startswith("assets/rvm/") or n.lower().endswith("rvm_mobilenetv3_fp16.tflite") for n in names),
                    "PICO-only RVM matting models must never be bundled in Quest APK")
        expected.update("assets/Depth/" + m for m in DEPTH_MODELS)
        expected.add("assets/Depth/" + DEPTH_CALIBRATION_DEMO)
        require(not expected - names, "missing APK members: " + str(sorted(expected - names)))
        leaked = [n for n in names if n.lower().endswith(".dll") or "x86_64" in n.lower()
                  or "midas_v21_small_256" in n.lower()
                  or "dav2_s_196x336" in n.lower()
                  or "dav2_s_336x196" in n.lower()]
        require(not leaked, "unexpected Windows DLL, x86_64 plugin, or retired depth asset in APK: " + str(sorted(leaked)))
        depth_exports = elf_exports(apk.read(ABI + "libabplayer_depth.so"))
        require(DEPTH_ENGINE_EXPORTS <= depth_exports,
                "missing libabplayer_depth.so ELF exports: " + str(sorted(DEPTH_ENGINE_EXPORTS - depth_exports)))
        for depth_lib in DEPTH_LIBS:
            packaged_lib = apk.read(ABI + depth_lib)
            if depth_lib != "libabplayer_depth.so":
                elf_exports(packaged_lib)  # validates ARM64 ELF integrity & 16KB PT_LOAD alignment
            lib_source = PROJECT / "Assets/Plugins/Android" / depth_lib
            if lib_source.is_file():
                require(packaged_lib == lib_source.read_bytes(), f"packaged {depth_lib} differs from Assets/Plugins/Android")
        if pico:
            for mono_lib in PICO_MONO2STEREO_LIBS:
                packaged_mono = apk.read(ABI + mono_lib)
                mono_exports = elf_exports(packaged_mono)  # validates ARM64 ELF integrity & 16KB PT_LOAD alignment
                if mono_lib == "libmono2stereo_jni.so":
                    require(PICO_MONO2STEREO_JNI_EXPORTS <= mono_exports,
                            "missing libmono2stereo_jni.so exports: " + str(sorted(PICO_MONO2STEREO_JNI_EXPORTS - mono_exports)))
                mono_source = PROJECT / "Tools/PicoMono2Stereo/arm64-v8a" / mono_lib
                if mono_source.is_file():
                    require(packaged_mono == mono_source.read_bytes(),
                            f"packaged {mono_lib} differs from Tools/PicoMono2Stereo/arm64-v8a")
            for rvm_lib in PICO_RVM_LIBS:
                packaged_rvm = apk.read(ABI + rvm_lib)
                rvm_exports = elf_exports(packaged_rvm)  # validates ARM64 ELF integrity & 16KB PT_LOAD alignment
                require(PICO_RVM_JNI_EXPORTS <= rvm_exports,
                        f"missing {rvm_lib} exports: " + str(sorted(PICO_RVM_JNI_EXPORTS - rvm_exports)))
                rvm_source = PROJECT / "Tools/RvmEngine/arm64-v8a" / rvm_lib
                if rvm_source.is_file():
                    require(packaged_rvm == rvm_source.read_bytes(),
                            f"packaged {rvm_lib} differs from Tools/RvmEngine/arm64-v8a")
            for asr_lib in PICO_ASR_LIBS:
                packaged_asr = apk.read(ABI + asr_lib)
                asr_exports = elf_exports(packaged_asr)  # validates ARM64 ELF integrity & 16KB PT_LOAD alignment
                if asr_lib == "libabplayer_asr.so":
                    require(PICO_ASR_JNI_EXPORTS <= asr_exports,
                            f"missing {asr_lib} JNI exports: " + str(sorted(PICO_ASR_JNI_EXPORTS - asr_exports)))
                asr_source = PROJECT / "Tools/PicoAsr/arm64-v8a" / asr_lib
                if asr_source.is_file():
                    require(packaged_asr == asr_source.read_bytes(),
                            f"packaged {asr_lib} differs from Tools/PicoAsr/arm64-v8a")
            for rvm_model_name in PICO_RVM_MODELS:
                rvm_member = "assets/Rvm/" + rvm_model_name
                rvm_info = apk.getinfo(rvm_member)
                require(rvm_info.compress_type == ZIP_STORED and rvm_info.compress_size == rvm_info.file_size,
                        f"{rvm_member}: must be stored uncompressed (ZIP_STORED)")
                rvm_bytes = apk.read(rvm_member)
                require(len(rvm_bytes) >= 1_000_000 and rvm_bytes[4:8] == b"TFL3",
                        f"{rvm_member}: invalid TFLite model header or size")
                rvm_model_source = PROJECT / "Tools/RvmEngine/models" / rvm_model_name
                if rvm_model_source.is_file():
                    require(rvm_bytes == rvm_model_source.read_bytes(),
                            f"packaged {rvm_member} differs from Tools/RvmEngine/models")
            require(ABI + "libISDKEngineTelemetry.so" not in names,
                    "PICO APK must exclude Meta libISDKEngineTelemetry.so")
            isdk_member = ABI + "libInteractionSdk.so"
            require(isdk_member in names, "PICO APK missing no-telemetry stub libInteractionSdk.so")
            isdk_bytes = apk.read(isdk_member)
            isdk_exports = elf_exports(isdk_bytes, min_size=1024)  # validates ARM64 ELF integrity & 16KB PT_LOAD alignment
            require("isdk_NativeComponent_Activate" in isdk_exports,
                    "PICO stub libInteractionSdk.so missing isdk_NativeComponent_Activate")
            require(b"createTelemetryHandler" not in isdk_bytes and b"OsSdkLoader" not in isdk_bytes,
                    "PICO APK still bundles Meta telemetry inside libInteractionSdk.so")
            ffmpeg_member = ABI + PICO_FFMPEG_LIB
            require(ffmpeg_member in names, f"PICO APK missing {PICO_FFMPEG_LIB}")
            leaked_ffmpeg = [n for n in names if n.endswith("/" + PICO_FFMPEG_LIB) and n != ffmpeg_member]
            require(not leaked_ffmpeg, f"unexpected non-arm64 {PICO_FFMPEG_LIB} in PICO APK: {sorted(leaked_ffmpeg)}")
            ffmpeg_exports = elf_exports(apk.read(ffmpeg_member))  # validates ARM64 ELF integrity & 16KB PT_LOAD alignment
            require(PICO_FFMPEG_JNI_EXPORTS <= ffmpeg_exports,
                    f"missing {PICO_FFMPEG_LIB} JNI exports: " + str(sorted(PICO_FFMPEG_JNI_EXPORTS - ffmpeg_exports)))
        for model_name in DEPTH_MODELS:
            member = "assets/Depth/" + model_name
            info = apk.getinfo(member)
            require(info.compress_type == ZIP_STORED and info.compress_size == info.file_size,
                    f"{member}: must be stored uncompressed (ZIP_STORED) for zero-copy Android AssetFileDescriptor")
            model_source = PROJECT / "Assets/StreamingAssets/Depth" / model_name
            if model_source.is_file():
                require(apk.read(member) == model_source.read_bytes(),
                        f"packaged {member} differs from StreamingAssets/Depth")
        demo_member = "assets/Depth/" + DEPTH_CALIBRATION_DEMO
        demo_source = PROJECT / "Assets/StreamingAssets/Depth" / DEPTH_CALIBRATION_DEMO
        if demo_source.is_file():
            require(apk.read(demo_member) == demo_source.read_bytes(),
                    f"packaged {demo_member} differs from StreamingAssets/Depth")
        shader = apk.read(SHADER)
        require(all(m in shader for m in (b"uFlatten", b"uFxOriginOffset", b"videoAlpha", b"uOutput",
                                          b"uOnDevice3D", b"uWarpMapTex", b"uCutGuardTex", b"uDepthMix")),
                "incomplete flat video shader")
        begin, end = b"// BEGIN_HDR_TO_SDR", b"// END_HDR_TO_SDR"
        require(shader.count(begin) == shader.count(end) == 1 and
                shader.index(begin) < shader.find(b"uniform float uHdrTransfer;") < shader.find(b"vec3 toSdr(") < shader.index(end),
                "missing shared HDR conversion for video, held Y/UV and depth")
        source = PROJECT / "Assets/Plugins/Android/ABPlayerMedia3~/FlatVideo.frag"
        if source.is_file():
            require(shader == source.read_bytes(), "packaged shader differs from source")
        notices = apk.read(NOTICES)
        notice_text = notices.decode("utf-8-sig")
        for term in NOTICE_TERMS:
            require(term in notice_text, f"{NOTICES}: missing {term}")
        notice_source = PROJECT / "Assets/StreamingAssets/THIRD_PARTY_NOTICES.txt"
        if notice_source.is_file():
            require(notices == notice_source.read_bytes(), "packaged third-party notices differ from source")
        startup_scene, composition, startup_bindings = check_unity(apk)
        native = apk.read(bridge)
        exports = elf_exports(native)
        compiled = native_bridge or PROJECT / "Library/ABPlayerVulkanSurface/libvulkansurface.so"
        if native_bridge:
            require(compiled.is_file(), "compiled Vulkan bridge missing")
        if compiled.is_file():
            require(native == compiled.read_bytes(), "packaged Vulkan bridge differs from the compiled ARM64 library")
        required_exports = {JNI, "UnityPluginLoad", "UnityPluginUnload", "GetUpdateTextureFunction",
                            "GetSurfaceEventBase", "TryTakeSurfaceFrame", "JNI_OnUnload"}
        room_exports = {"PicoRoomProc", "PicoRoomSession", "PicoRoomSkipPaused", "PicoRoomVideoAlpha", "PicoRoomTint",
                        "PicoRoomStep", "PicoRoomReceiver", "PicoRoomClose"}
        if pico:
            required_exports.update(room_exports)
        else:
            require(not room_exports.intersection(exports), "PICO passthrough bridge in Quest package")
        require(required_exports <= exports, "missing ELF exports: " + str(sorted(required_exports - exports)))
        methods = managed_methods(apk.read(UNITY + "Managed/Metadata/global-metadata.dat"))
        missing = PLAYER_METHODS - methods.get("ABPlayer.MyVulkanSurfacePlugin", set())
        if pico:
            missing |= {"OnPicoVideoSurface", "OnPicoSourceHeight", "SyncPicoFlatOrientation",
                        "OnPicoVideoColorInfo", "OnPicoCandidateColorInfo",
                        "OnNativeRvmStateChanged", "OnRvmShaderFailed"} - methods.get(
                "ABPlayer.MyVulkanSurfacePlugin", set())
            require(all(control in shader for control in (b"uHdrTransfer", b"uSharedMono", b"uPicoPanoWrap",
                                                          b"uRoomTransmission", b"uDv5OutputHdr", b"uDv5InputMode",
                                                          b"uRvmMaskTex", b"uRvmParams", b"uRvmMaskTexel")),
                    "PICO shader controls missing")
            symbols = {b"InitializePicoPlayer", b"BindPicoSurface", b"RetirePicoSurface", b"EnablePicoMeshOutput",
                       b"SetFlatRoomTransmission", b"SetPicoSceneVideo", b"SetPicoFlatFlipY", b"setPicoBrowserFlipY",
                       b"GetPicoHdrHardwareCaps", b"SetPicoNativeHdrDecoderAllowed", b"SetPicoDv5StaticRestoreAllowed",
                       b"SetPicoSdrColorCalibration",
                       b"SetRvmMattingConfig", b"SetRvmMattingParams", b"GetRvmMattingStatus"}
            for entry in names:
                if entry.endswith(".dex"):
                    dex = apk.read(entry)
                    symbols = {name for name in symbols if name + b"\0" not in dex}
            require(not symbols, f"PICO JNI methods missing: {symbols}")
        require(not missing, "missing managed player methods: " + str(sorted(missing)))
        require("OnExternalLaunchJson" in methods.get("ABPlayer.ExternalPlaybackBridge", set()),
                "missing ABPlayer.ExternalPlaybackBridge.OnExternalLaunchJson in IL2CPP metadata")
        depth_methods = methods.get("ABPlayer.OnDeviceDepthController", set())
        require({"Activate", "Deactivate", "RunSelfTest", "SetStereoStrength",
                 "SetConvergence", "SetDepthContrast", "SetAdaptiveContrast", "ResetAllSettings"} <= depth_methods,
                "missing Wave 3 OnDeviceDepthController methods in IL2CPP metadata: " + str(sorted(depth_methods)))
        require(all("ABPlayer.ViewModel+" + view not in methods for view in ("MessageView", "MyProfileView", "OtherProfileView"))
                and {"SwitchToProfileView", "SwitchToOtherProfileView", "SwitchToNotificationsView"}.isdisjoint(
            methods["ABPlayer.ViewModel"]) and "ToggleCommentPanel" not in methods["ABPlayer.PanoModeController"],
            "retired social navigation method in Assembly-CSharp")
        require(all("ABPlayer." + name not in methods for name in RETIRED_TYPES),
                "retired theme or environment type in Assembly-CSharp")
        require(all(("ABPlayer." + name in methods) == debug for name in REPLAY), "managed replay build type mismatch")
        require({"OnExternalConfigJson", "OnPairingKey"} <= methods.get("ABPlayer.ExternalPlaybackBridge", set()),
                "missing Unity pairing callbacks")
        startup = json.loads(apk.read(UNITY + "RuntimeInitializeOnLoads.json"))
        has_replay = any(m.get("nameSpace") == "ABPlayer" and m.get("className") == "XrReplay"
                         for m in startup["root"])
        require(has_replay == debug, "replay startup registration mismatch")
        required = {JAVA_NAMESPACE + "." + name for name in CORE} | MEDIA3
        if pico:
            required |= {
                "com.psmart.aosoperation.SysActivity",
                JAVA_NAMESPACE + ".DecodeCapabilities",
                JAVA_NAMESPACE + ".Mono2StereoModelStore",
                JAVA_NAMESPACE + ".PicoMono2StereoPipeline",
                JAVA_NAMESPACE + ".NativeRvmPipeline",
                JAVA_NAMESPACE + ".NativeAsrPipeline",
                JAVA_NAMESPACE + ".NativeAsrJni",
                JAVA_NAMESPACE + ".SmbBridge",
                JAVA_NAMESPACE + ".SmbDataSource",
                "com.ss.android.spatial.videoplayer.mono2stereo.Mono2StereoJNI",
            } | PICO_FFMPEG_CLASSES
        classes = set()
        words = RETIRED + ("performancetestruninfo", "performancetestrunsettings") + (() if debug else ("abplayer-loopback-fixture", ":18791", ":18792"))
        markers = [(w, w.lower().encode(enc)) for w in words for enc in ("utf8", "utf-16le", "utf-16be")]
        allowed_dev_addrs = dev_default_addresses(PROJECT) if debug else set()
        dev_addr_members = {UNITY + "Managed/Metadata/global-metadata.dat", ABI + "libil2cpp.so"}
        dex_count = 0
        provider_symbols = {"discoverProvidersJson", "bindProvider", "getBoundStateJson", "trimMemory",
                            "unbindProvider", "saveExternalSourceCredential", "loadExternalSourceCredential"}
        if pico:
            provider_symbols.update({"bindProviderWithWake", "com.abplayer.action.MEDIA_PROVIDER_WAKE"})
        ffmpeg_methods = set(PICO_FFMPEG_METHODS) if pico else set()
        phase2_methods = set(PICO_PHASE2_METHODS) if pico else set()
        scene_methods = {("Lcom/abplayer/xr/PlayerAPI;", "pollSceneDynamics", "()J"),
                         ("Lcom/abplayer/xr/PlayerAPI;", "pollFilmDynamics", "()I")}
        method_check_classes = {c for c, _, _ in (ffmpeg_methods | phase2_methods | scene_methods)}
        pairing_symbols = {PAIRING_SCHEME, "SetPairingPrompt", "OnPairingKey", "OnExternalConfigJson",
                           "TakePendingConfigJson", "AcknowledgeConfig", "saveAvmCredential", "loadAvmCredential"}
        for name in sorted(names):
            data = apk.read(name)
            folded = data.lower()
            for word, marker in markers:
                require(marker not in folded and word.lower() not in name.lower(), f"{name}: banned marker {word}")
            scan_data = data
            if debug and name == UNITY + "boot.config":
                scan_data = re.sub(rb"(?m)^player-connection-ip=[^\r\n]*$", b"", data)
            for addr in private_addresses(scan_data):
                if debug and name in dev_addr_members and addr in allowed_dev_addrs:
                    continue
                require(False, f"{name}: private LAN address {addr}")
            if re.fullmatch(r"classes(?:[2-9]\d*|1\d+)?\.dex", name):
                classes.update(dex_classes(data))
                if method_check_classes:
                    defined = set(dex_defined_methods(data, method_check_classes))
                    ffmpeg_methods -= defined
                    phase2_methods -= defined
                    scene_methods -= defined
                pairing_symbols = {s for s in pairing_symbols if s.encode() + b"\0" not in data}
                provider_symbols = {s for s in provider_symbols if s.encode() + b"\0" not in data}
                dex_count += 1
        require(not pairing_symbols, "missing Android pairing symbols: " + str(sorted(pairing_symbols)))
        require(required <= classes, "missing DEX class definitions: " + str(sorted(required - classes)))
        if not pico:
            leaked_ffmpeg_dex = sorted(PICO_FFMPEG_CLASSES & classes)
            require(not leaked_ffmpeg_dex, "PICO FFmpeg DEX classes leaked into Quest APK: " + str(leaked_ffmpeg_dex))
            if not debug:
                leaked_pico_dex = sorted(PICO_ONLY_RELEASE_DEX_CLASSES & classes)
                require(not leaked_pico_dex, "PICO-only DEX classes leaked into Quest Release APK: " + str(leaked_pico_dex))
        require(not provider_symbols, "missing media provider methods: " + str(sorted(provider_symbols)))
        require(not ffmpeg_methods, "missing FFmpeg DEX method definitions: " + str(sorted(ffmpeg_methods)))
        require(not phase2_methods, "missing PICO Phase 2 DEX method definitions: " + str(sorted(phase2_methods)))
        require(not scene_methods, "missing scene audio methods: " + str(sorted(scene_methods)))
        require((JAVA_NAMESPACE + ".OutputProbe" in classes) == debug, "Java output probe build type mismatch")
        recorder = {JAVA_NAMESPACE + ".debugrec." + n for n in ("ScreenRecorder", "ScreenRecordActivity", "ScreenRecordService", "VrApiLogcatCollector")}
        declared = {n.get(ANDROID + "name") for n in [*app.findall("activity"), *app.findall("service")]}
        components = {JAVA_NAMESPACE + ".debugrec." + n for n in ("ScreenRecordActivity", "ScreenRecordService")}
        debugrec_classes = {c for c in classes if c.startswith(JAVA_NAMESPACE + ".debugrec.")}
        has_media_proj_perm = "android.permission.FOREGROUND_SERVICE_MEDIA_PROJECTION" in permissions
        managed_field_debug = any(m.startswith("ABPlayer.FieldDebug.") for m in methods)
        field_debug_complete = (
            recorder <= classes and components <= declared and has_media_proj_perm and managed_field_debug
        )
        field_debug_absent = (
            not debugrec_classes and not (components & declared) and not has_media_proj_perm and not managed_field_debug
        )
        require(field_debug_absent or field_debug_complete,
                "incomplete or partially leaked FieldDebug payload (DEX, manifest, permission, or managed metadata)")
        if pico:
            require(("PicoRoomFrameCounts" in exports) == field_debug_complete,
                    "OpenXR layer probe must be exported only in PICO FieldDebug builds")
            for name in ("FieldDebugRecorder", "FieldDebugTopBarWidget", "PicoFieldTrace"):
                require(("ABPlayer.FieldDebug." + name in methods) == field_debug_complete,
                        f"{name} does not match Android FieldDebug components")
        return dict(build="Debug" if debug else "Release", package=PACKAGE + package_suffix, versionCode=code,
                    versionName=version_name, label=label, activity=activity,
                    pairingScheme=PAIRING_SCHEME, dexFiles=dex_count, dexClasses=len(classes), coreClasses=sorted(CORE), jni=JNI,
                    requiredElfExports=len(required_exports), managedCallbacks=len(PLAYER_CALLBACKS),
                    requiredPlayerMethods=len(PLAYER_METHODS), startupScene=startup_scene, composition=composition,
                    startupBindings=startup_bindings,
                    preloadedPlugin="libvulkansurface", thirdPartyNotices=NOTICES, fieldDebug=field_debug_complete,
                    depthLibs=list(DEPTH_LIBS), depthEngineExports=len(DEPTH_ENGINE_EXPORTS),
                    depthModels=list(DEPTH_MODELS),
                    rvmModels=list(PICO_RVM_MODELS) if pico else [],
                    debugProbe=debug, devDefaultAddresses=sorted(allowed_dev_addrs),
                    shader=SHADER, scannedMembers=len(names), legacyHits=0, privateLanHits=0)


def check_source_addresses(project):
    count = 0
    binary_exts = {".so", ".dll", ".aar", ".jar", ".dex", ".png", ".jpg", ".jpeg", ".webp",
                   ".ttf", ".otf", ".onnx", ".sentis", ".tflite", ".bytes", ".asset", ".cubemap", ".exr"}
    dev_defaults = (project / "Assets/ABPlayer/Scripts/DevDefaults.cs").resolve()
    for root in (project / "Tools", project / "Assets/Modules",
                 project / "Assets/ABPlayer", project / "Assets/Plugins/Android"):
        if not root.exists():
            continue
        for path in root.rglob("*"):
            if (path.is_file() and "__pycache__" not in path.parts and
                    path.suffix.lower() not in binary_exts and path.resolve() != dev_defaults):
                address = next(private_addresses(path.read_bytes()), None)
                require(address is None, f"{path.relative_to(project)}: private LAN address {address}")
                count += 1
    return count


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("apk", type=Path)
    parser.add_argument("--pico", action="store_true", help="verify the Space Pro package instead of Quest")
    parser.add_argument("--field-debug", choices=("present", "absent"), help="require or exclude field diagnostics")
    parser.add_argument("--native-bridge", type=Path, help="compare against the isolated project's ARM64 build")
    parser.add_argument("--version-code", type=int, help="expected android:versionCode in the binary manifest")
    parser.add_argument("--version-name", help="expected android:versionName in the binary manifest")
    parser.add_argument("--package-suffix", default="", help="expected experimental package suffix")
    parser.add_argument("--replay", choices=("present", "absent"), help="explicitly require a Debug or Release player")
    args = parser.parse_args()
    debug = args.replay == "present" if args.replay else args.apk.stem.lower().endswith("-debug")
    try:
        report = audit(args.apk, debug, args.version_code, args.version_name, args.pico, args.native_bridge,
                       package_suffix=args.package_suffix)
        if args.field_debug:
            require(report["fieldDebug"] == (args.field_debug == "present"), "FieldDebug build type mismatch")
        report["sourceFilesScanned"] = check_source_addresses(PROJECT)
        with args.apk.open("rb") as stream:
            report["sha256"] = hashlib.file_digest(stream, "sha256").hexdigest()
        print(json.dumps(dict(passed=True, **report), indent=2))
        return 0
    except (OSError, BadZipFile, KeyError, IndexError, ValueError, struct.error) as exc:
        print(f"FAIL {args.apk}: {exc}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
