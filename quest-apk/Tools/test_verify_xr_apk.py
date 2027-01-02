"""Exercise the APK verifier's real exit status with corrupted members read in memory."""
from pathlib import Path
import struct
import subprocess
import sys
from unittest.mock import patch
from zipfile import ZipFile

import verify_xr_apk as verifier


def hide(data, *words):
    for word in words:
        token = word.encode()
        assert token in data, word
        data = data.replace(token, b"_" * len(token))
    return data


def unlist_preload(data):
    name = b"libvulkansurface"
    record = struct.pack("<I", len(name)) + name
    assert data.count(record) == 1
    # The final byte becomes alignment padding. The complete name remains in the file.
    return data.replace(record, struct.pack("<I", len(name) - 1) + name)


def detach_method(data):
    """Keep the name in the heap, remove its actual method definition."""
    result = bytearray(data)
    header = struct.unpack_from("<70I", data)
    name = b"PrepareSecondaryTrack\0"
    name_index = data.index(name, header[6], header[6] + header[7]) - header[6]
    touched = 0
    for pos in range(header[12], header[12] + header[13], 36):
        if verifier.u32(data, pos) == name_index:
            struct.pack_into("<I", result, pos, name_index + 1)
            touched += 1
    assert touched
    return bytes(result)


def damage_startup(data, apk_path, change):
    scene, externals = verifier.serialized_objects(data, "level0", 16384)
    _, node_state = verifier.scene_hierarchy(scene)
    owner_name = "SearchPanel" if change == "inactive" else "UIParent"
    owners = []
    for kind, obj in scene.values():
        if kind == 1:
            count = verifier.u32(obj, 0)
            name, end = verifier.aligned_string(obj, 8 + 12 * count)
            if name == owner_name:
                owners.append((obj, count, end))
    (owner, count, end), = owners
    if change in ("inactive", "parent-inactive"):
        original = owner
        patched = bytearray(owner)
        assert patched[end + 2] == 1
        patched[end + 2] = 0
    else:
        with ZipFile(apk_path) as apk:
            scripts, _ = verifier.unity_objects(apk, "globalgamemanagers.assets", 4096)
        components = []
        for _, ident in struct.iter_unpack("<iq", owner[4:4 + 12 * count]):
            kind, obj = scene[ident]
            if kind == 114:
                file_id, script_id = struct.unpack_from("<iq", obj, 16)
                if file_id == externals.index("globalgamemanagers.assets") + 1 and \
                        verifier.aligned_string(scripts[script_id][1], 0)[0] == "SharedOVROverlayCanvas":
                    components.append(obj)
        original, = components
        patched = bytearray(original)
        _, canvases = verifier.aligned_string(original, 28)
        renderers = canvases + 4 + 12 * verifier.u32(original, canvases)
        assert verifier.u32(original, canvases) == 10 and verifier.u32(original, renderers) == 1
        if change.startswith("empty-"):
            # Removing renderer entries first keeps the earlier array offset valid.
            fields = {"empty-both": (renderers, canvases), "empty-canvases": (canvases,), "empty-renderers": (renderers,)}
            for pos in fields[change]:
                size = 12 * verifier.u32(patched, pos)
                patched[pos:pos + 4 + size] = bytes(4)
                patched.extend(bytes(size))  # Leave other level0 object offsets intact.
        elif change == "wrong-canvas":
            debug_canvases = [cid for cid, (cls, cdata) in scene.items()
                              if cls == 223 and node_state(struct.unpack_from("<iq", cdata, 0)[1])[0] == "Debugger/DebugCanvas"]
            assert len(debug_canvases) == 1
            struct.pack_into("<iq", patched, canvases + 4 + 7 * 12, 0, debug_canvases[0])
        elif change == "wrong-renderer":
            cursors = sorted(cid for cid, (cls, cdata) in scene.items()
                             if cls == 23 and node_state(struct.unpack_from("<iq", cdata, 0)[1])[0].endswith("/OculusCursor"))
            assert cursors
            struct.pack_into("<iq", patched, renderers + 4, 0, cursors[0])
        else:
            pos = canvases + 4 + 9 * 12 if change == "null-canvas" else renderers + 4
            assert struct.unpack_from("<iq", patched, pos)[1] != 0
            struct.pack_into("<iq", patched, pos, 0, 0)
    assert len(patched) == len(original) and data.count(original) == 1
    return data.replace(original, bytes(patched), 1)


def cases(apk):
    level = verifier.UNITY + "level0"
    managers = verifier.UNITY + "globalgamemanagers"
    metadata = verifier.UNITY + "Managed/Metadata/global-metadata.dat"
    switch = ("PrepareSecondaryTrack", "CommitTrackSwitch", "CancelSecondaryTrack",
              "StopSession", "BeginSelection", "ResetSelection")
    empty = lambda _: b""
    result = {
        "missing-provider-query": ({"AndroidManifest.xml": lambda data: data.replace(
            "com.abplayer.action.MEDIA_PROVIDER".encode("utf-16le"), "com.abplayer.action.MEDIA_DISABLED".encode("utf-16le")
        ).replace(b"com.abplayer.action.MEDIA_PROVIDER", b"com.abplayer.action.MEDIA_DISABLED")}, "missing media provider query"),
        "empty-level": ({level: empty}, "level0: Unity data too small"),
        "empty-managers": ({managers: empty}, "globalgamemanagers: Unity data too small"),
        "empty-both": ({level: empty, managers: empty}, "Unity data too small"),
        "fake-header": ({level: lambda data: bytes(len(data))}, "invalid Unity serialized header"),
        "startup-scene": ({managers: lambda data: hide(data, "Assets/Scenes/ABPlayer.unity")}, "wrong Unity startup scene"),
        "preload": ({managers: lambda data: hide(data, "libvulkansurface")}, "BuildSettings.preloadedPlugins"),
        "unlisted-preload-name-present": ({managers: unlist_preload}, "BuildSettings.preloadedPlugins"),
        "composition": ({verifier.UNITY + "globalgamemanagers.assets": lambda data: hide(data, "SharedOVROverlayCanvas")},
                        "missing startup composition bindings: ['UIParent']"),
        "truncated-bridge": ({verifier.ABI + "libvulkansurface.so": lambda data: data[:-1]}, "truncated ELF"),
        "truncated-depth-engine": ({verifier.ABI + "libabplayer_depth.so": lambda data: data[:-1]}, "truncated ELF"),
        "missing-opencl-manifest": ({"AndroidManifest.xml": lambda data: data.replace("libOpenCL.so".encode("utf-16le"), "libNoOpenCL_".encode("utf-16le")).replace(b"libOpenCL.so", b"libNoOpenCL_")}, "libOpenCL.so"),
        "missing-tone-map": ({verifier.SHADER: lambda data: hide(data, "// END_HDR_TO_SDR")}, "missing shared HDR conversion"),
        "six-methods": ({metadata: lambda data: hide(data, *switch)}, "missing managed player methods: " + str(sorted(switch))),
        "detached-method-name-present": ({metadata: detach_method}, "missing managed player methods: ['PrepareSecondaryTrack']"),
    }
    with ZipFile(apk) as archive:
        dex_class_map = {
            name: set(verifier.dex_classes(archive.read(name)))
            for name in archive.namelist()
            if name.endswith(".dex")
        }
        provider = next(name for name, cls in dex_class_map.items()
                        if "com.abplayer.xr.ExternalProviderBridge" in cls)
        ffmpeg_renderer_dex = next((name for name, cls in dex_class_map.items()
                                    if "androidx.media3.decoder.ffmpeg.FfmpegAudioRenderer" in cls), None)
        ffmpeg_decoder_dex = next((name for name, cls in dex_class_map.items()
                                   if "androidx.media3.decoder.ffmpeg.FfmpegAudioDecoder" in cls), None)
        ffmpeg_library_dex = next((name for name, cls in dex_class_map.items()
                                   if "androidx.media3.decoder.ffmpeg.FfmpegLibrary" in cls), None)
        smb_ds_dex = next((name for name, cls in dex_class_map.items()
                           if "com.abplayer.xr.SmbDataSource" in cls), None)
        asr_dex = next((name for name, cls in dex_class_map.items()
                        if "com.abplayer.xr.NativeAsrPipeline" in cls), None)
        rvm_dex = next((name for name, cls in dex_class_map.items()
                        if "com.abplayer.xr.NativeRvmPipeline" in cls), None)
        player_dex = next((name for name, cls in dex_class_map.items()
                           if "com.abplayer.xr.PlayerAPI" in cls), None)
    result["missing-provider-bridge"] = (
        {provider: lambda data: hide(data, "Lcom/abplayer/xr/ExternalProviderBridge;")}, "missing DEX class definitions")
    result["missing-provider-discovery"] = (
        {provider: lambda data: hide(data, "discoverProvidersJson")}, "missing media provider methods")
    if smb_ds_dex:
        result["missing-smb-datasource"] = (
            {smb_ds_dex: lambda data: hide(data, "Lcom/abplayer/xr/SmbDataSource;")}, "missing DEX class definitions")
    if asr_dex:
        result["missing-asr-pipeline"] = (
            {asr_dex: lambda data: hide(data, "Lcom/abplayer/xr/NativeAsrPipeline;")}, "missing DEX class definitions")
        result["missing-asr-start-method"] = (
            {asr_dex: lambda data: hide(data, "startSessionScoped")}, "missing ASR DEX method definitions")
    if rvm_dex:
        result["missing-rvm-pipeline"] = (
            {rvm_dex: lambda data: hide(data, "Lcom/abplayer/xr/NativeRvmPipeline;")}, "missing DEX class definitions")
    if player_dex:
        for method in ("SetRvmMattingConfig", "QueryTrackSwitchState", "IsActiveVideoDv5"):
            result["missing-player-" + method] = (
                {player_dex: lambda data, name=method: hide(data, name)}, "missing PlayerAPI DEX method definitions")
    result["truncated-rvm-lib"] = (
        {verifier.ABI + "libabplayer_rvm.so": lambda data: data[:-1]}, "truncated ELF")
    result["corrupted-rvm-model"] = (
        {"assets/Rvm/rvm_mobilenetv3_fp16.tflite": lambda data: data[:4] + b"BAD!" + data[8:]}, "invalid TFLite model header or size")
    result["tampered-rvm-model"] = (
        {"assets/Rvm/rvm_mobilenetv3_fp16.tflite": lambda data: b"BAD!" + data[4:]}, "differs from StreamingAssets/Rvm")
    result["missing-rvm-shader-uniforms"] = (
        {verifier.SHADER: lambda data: hide(data, "uRvmMaskTex")}, "incomplete flat video shader")
    result["truncated-asr-lib"] = (
        {verifier.ABI + "libabplayer_asr.so": lambda data: data[:-1]}, "truncated ELF")
    result["truncated-ffmpeg-lib"] = (
        {verifier.ABI + verifier.FFMPEG_LIB: lambda data: data[:-1]}, "truncated ELF")
    if ffmpeg_renderer_dex:
        result["missing-ffmpeg-renderer"] = (
            {ffmpeg_renderer_dex: lambda data: hide(data, "Landroidx/media3/decoder/ffmpeg/FfmpegAudioRenderer;")},
            "missing DEX class definitions")
    if ffmpeg_decoder_dex:
        result["missing-ffmpeg-grow-output"] = (
            {ffmpeg_decoder_dex: lambda data: hide(data, "growOutputBuffer")},
            "missing FFmpeg DEX method definitions")
    if ffmpeg_library_dex:
        result["missing-ffmpeg-supports-format"] = (
            {ffmpeg_library_dex: lambda data: hide(data, "supportsFormat")},
            "missing FFmpeg DEX method definitions")
    for change, reason in (
        ("empty-both", "sourceCanvases: expected 10 references, got 0"),
        ("empty-canvases", "sourceCanvases: expected 10 references, got 0"),
        ("empty-renderers", "sourceRenderers: expected 1 references, got 0"),
        ("null-canvas", "sourceCanvases[9]: invalid scene reference"),
        ("null-renderer", "sourceRenderers[0]: invalid scene reference"),
        ("wrong-canvas", "sourceCanvases: unexpected bound paths"),
        ("wrong-renderer", "sourceRenderers: unexpected bound paths"),
        ("inactive", "SearchPanel.m_IsActive must be 1"),
        ("parent-inactive", "SearchPanel must be active in startup hierarchy"),
    ):
        result["level0-" + change] = ({level: lambda data, c=change: damage_startup(data, apk, c)}, reason)
    for method in sorted(verifier.PLAYER_METHODS):
        result[method] = ({metadata: lambda data, m=method: hide(data, m)}, f"missing managed player methods: ['{method}']")
    for term in ("Twitter, Inc.", "https://creativecommons.org/licenses/by/4.0/", "72-pixel icons to 60 pixels",
                 "SIL OPEN FONT LICENSE Version 1.1", "ISC License", "LiteRT", "Depth Anything V2", "ZipDepth"):
        result[term] = ({verifier.NOTICES: lambda data, t=term: hide(data, t)}, "missing " + term)
    return result


def main():
    if len(sys.argv) not in (2, 3):
        raise SystemExit("Usage: python Tools/test_verify_xr_apk.py <APK>")
    apk = Path(sys.argv[1]).resolve()
    mutations = cases(apk)
    if len(sys.argv) == 3:
        changes, _ = mutations[sys.argv[2]]
        original_read = ZipFile.read

        def read(archive, member, *args, **kwargs):
            data = original_read(archive, member, *args, **kwargs)
            return changes[member](data) if member in changes else data

        sys.argv = [verifier.__file__, str(apk)]
        with patch.object(ZipFile, "read", read):
            return verifier.main()

    for name, (_, reason) in mutations.items():
        run = subprocess.run([sys.executable, "-B", __file__, str(apk), name], capture_output=True, text=True)
        if run.returncode != 1 or f"FAIL {apk}:" not in run.stderr or reason not in run.stderr:
            raise RuntimeError(f"{name}: unexpected exit {run.returncode}\n{run.stdout}\n{run.stderr}")
        print(f"PASS {name} (verifier exit 1)")
    print(f"Rejected all {len(mutations)} in-memory corruptions.")
    return 0


if __name__ == "__main__":
    sys.exit(main())
