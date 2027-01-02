"""Materialize a disposable PICO project from tracked ABPlayer sources and the local OpenXR template."""
import argparse
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
from zipfile import ZIP_STORED, ZipFile

ROOT = Path(__file__).resolve().parents[1]
SRC = ROOT / "quest-apk"
REMAP = {
    "df9f338034892c44ebb62d97894772f1": "OVRCameraRig",
    "7e933e81d3c20c74ea6fdc708a67e3a5": "OVRManager",
    "4444ce35d262aa648ad0c425a559b931": "PicoVideoLayer",
    "555725d48e9051a4bb6b8d45178c2fdd": "OVRPassthroughLayer",
}
# Serialized Meta Core and Interaction.OVR components. Keep their transform hierarchy.
UNITY_XR_SOURCES = {
    "4855895ba1c44959a306beb7ae318fc2": "d8c023d9d177ab8498cb4de508c17858",
    "ee6b94f7bc105c24ea3746dc4141a7eb": "66491dedaea34435b6579dca4ce0e649",
    "f273abee0604ad2409c9bbc9a60e461e": "fe7b2fbba24839442a7187ae8a7fe146",
    "86bd0d3098d25db4c9c839739557480b": "ed0a2e20f65a4e53b5e91b16baa3122a",
    "998a5646185efb9488265f3a2f35a99a": "fa452ecf396598645be0cd4a16ac533f",
}
STRIP = set("""
5178bc8574ce2bf4388e787a2e2af326 aed62bf3ae2456c408f247f96808ce96
cb7623a8f0b49cf4dbaa40aea4d4be64 2609c54f376cffc4da1ab9401cc1a36f
c30e9d9993049aa489e17b6977aa16af a7b47e36715521d4e8a30d2c5b6e83e2
6eb5e919275d29245bba9a1f0e849e6a
""".split())
FEATURES = {"PICOFeature", "PICO4ControllerProfile", "PICO4UltraControllerProfile", "OpenXRExtensions",
            "OpenXRCompositionLayersFeature", "DisplayRefreshRateFeature", "PassthroughFeature",
            "EyeGazeInteraction", "HandTracking", "HandInteractionProfile",
            "XrPerformanceSettingsFeature", "FoveationFeature"}
SKIP = re.compile(r"Assets/(?:XR(?:/|\.)|Oculus(?:/|\.)|Resources/(?:ovr|oculus|devagent)|"
                  r"Editor/(?:PlayVerification|Stage3Verification)\.cs)", re.I)


def scene(text, guids):
    kept, removed = [], []
    for part in re.split(r"(?m)(?=^--- !u!)", text):
        match = re.search(r"(?m)^  m_Script: .*?guid: (\w+)", part)
        if match and match[1] in STRIP:
            removed.append(re.match(r"--- !u!114 &(-?\d+)", part)[1])
            continue
        if match and match[1] in guids:
            part = part.replace(match[1], guids[match[1]], 1)
        kept.append(part)
    text = "".join(kept)
    if removed:
        ids = "(?:" + "|".join(removed) + ")"
        text = re.sub(r"(?m)^  - component: \{fileID: " + ids + r"\}\n", "", text)
        text = re.sub(r"\{fileID: " + ids + r"\}", "{fileID: 0}", text)
    return text


def configure_xr(text):
    seen = set()
    def update(match):
        part = match[0]
        name = re.search(r"(?m)^  m_Name: (\w+) Android$", part)
        if name and name[1] in {"PICOSceneCapture", "PICOSpatialAnchor"}:
            return part.replace("m_enabled: 1", "m_enabled: 0")
        if name and name[1] in FEATURES:
            seen.add(name[1])
            return part.replace("m_enabled: 0", "m_enabled: 1")
        return part
    result = re.sub(r"(?ms)^--- !u!.*?(?=^--- !u!|\Z)", update, text)
    if FEATURES - seen:
        raise ValueError("Incompatible OpenXR template " + str(FEATURES - seen))
    return result


def prepare(home, project, replay_unity=None, field_debug=False, package_suffix=""):
    if (project / "Temp/UnityLockfile").exists() or project.resolve() != project:
        raise RuntimeError("Close Unity and use an independent, unlinked PICO project")
    demo = home / "examples/UnityOpenXR"
    sdk = Path(os.environ.get("PICO_UNITY_SDK", home / "sdk/unity/PICO-Unity-SDK-6.3.2-20261202")) / "XR"
    if json.loads((sdk / "package.json").read_text(encoding="utf-8-sig"))["version"] != "6.3.2":
        raise ValueError("Expected PICO XR 6.3.2")
    marker = project / ".abplayer-generated.json"
    if project.exists() and not marker.exists():
        raise ValueError(f"Refusing non-generated destination {project}")
    project.mkdir(parents=True, exist_ok=True)
    previous = set(json.loads(marker.read_text())) if marker.exists() else set()
    if not marker.exists():
        marker.write_text("[]")
    managed = set()

    def write(rel, source=None, text=None):
        dest = project / rel
        managed.add(str(rel))
        dest.parent.mkdir(parents=True, exist_ok=True)
        if text is not None:
            if not dest.exists() or dest.read_bytes() != text.encode():
                dest.write_bytes(text.encode())
        elif not dest.exists() or (dest.stat().st_size, dest.stat().st_mtime_ns) != (
                source.stat().st_size, source.stat().st_mtime_ns):
            shutil.copy2(source, dest)

    guids = UNITY_XR_SOURCES.copy()
    for old, name in REMAP.items():
        meta, = (SRC / "Assets").rglob(name + ".cs.meta")
        guids[old] = re.search(r"guid: (\w{32})", meta.read_text())[1]
    packages = json.loads((SRC / "Packages/manifest.json").read_text())
    deps = packages["dependencies"]
    for key in list(deps):
        if key.startswith("com.meta.") and key != "com.meta.xr.sdk.interaction":
            del deps[key]
    deps.update({"com.bytedance.pico.xr": "file:" + sdk.resolve().as_posix(),
                 "com.unity.xr.openxr": "1.16.1", "com.unity.inputsystem": "1.20.0",
                 "com.unity.xr.hands": "1.7.3", "com.unity.xr.compositionlayers": "2.6.0",
                 "com.unity.xr.interaction.toolkit": "3.0.11"})
    write("Packages/manifest.json", text=json.dumps(packages, indent=2) + "\n")
    contract = None
    if package_suffix:
        if not re.fullmatch(r"\.[a-z][a-z0-9_]{1,20}", package_suffix):
            raise ValueError("Invalid --package-suffix: " + package_suffix)
        contract = json.loads((ROOT / "contracts/schema_version.json").read_text(encoding="utf-8"))
        contract["android_package"] += package_suffix
        write("sidebyside-contract.json", text=json.dumps(contract))
    # Only the PICO player consumes these Android Vulkan pipeline descriptions.
    # Recorded with the headset's multiview camera and mono glass capture.
    for filename in ("PicoEnvironments.graphicsstate", "PicoEnvironments.graphicsstate.meta"):
        write("Assets/Resources/Environments/" + filename, SRC / "Tools" / filename)
    files = subprocess.check_output(["git", "ls-files", "-z", "--cached", "--others", "--exclude-standard",
                                     "--", "Assets", "ProjectSettings", "Tools/VulkanSurface", "Tools/PicoMeadows", "Tools/PicoMono2Stereo", "Tools/PicoAsr", "Tools/RvmEngine/arm64-v8a", "Tools/RvmEngine/models"], cwd=SRC).decode()
    # Stage the dense opaque near-field meadows aligned with Quest main (a81ce90). These meshes
    # use a different UV layout, so always stage their shaders and materials too.
    # Also stage PICO-only B3110 Mono2Stereo/QNN, Offline ASR (sherpa-onnx + onnxruntime), & RVM LiteRT
    # ARM64 libraries into Assets/Plugins/Android/ and the PICO-only bundled RVM portrait matting model
    # into Assets/StreamingAssets/Rvm/.
    # Keep the prefabs and asset GUIDs shared with Quest.
    for asr_lib in ("libabplayer_asr.so", "libsherpa-onnx-c-api.so", "libonnxruntime.so"):
        asr_so = SRC / "Tools/PicoAsr/arm64-v8a" / asr_lib
        if not asr_so.is_file():
            raise FileNotFoundError(f"Missing PICO Offline ASR native library: {asr_so}")
    rvm_so = SRC / "Tools/RvmEngine/arm64-v8a/libabplayer_rvm.so"
    if not rvm_so.is_file():
        raise FileNotFoundError(f"Missing PICO RVM native library: {rvm_so}")
    rvm_model = SRC / "Tools/RvmEngine/models/rvm_mobilenetv3_fp16.tflite"
    if not rvm_model.is_file():
        raise FileNotFoundError(f"Missing PICO RVM bundled model: {rvm_model}")
    sources = {}
    for name in filter(None, files.split("\0")):
        if name.startswith("Tools/PicoMeadows/"):
            sources["Assets/" + name.removeprefix("Tools/PicoMeadows/")] = SRC / name
        elif name.startswith("Tools/PicoMono2Stereo/arm64-v8a/"):
            sources["Assets/Plugins/Android/" + name.removeprefix("Tools/PicoMono2Stereo/arm64-v8a/")] = SRC / name
        elif name.startswith("Tools/PicoAsr/arm64-v8a/"):
            sources["Assets/Plugins/Android/" + name.removeprefix("Tools/PicoAsr/arm64-v8a/")] = SRC / name
        elif name.startswith("Tools/RvmEngine/arm64-v8a/"):
            sources["Assets/Plugins/Android/" + name.removeprefix("Tools/RvmEngine/arm64-v8a/")] = SRC / name
        elif name == "Tools/RvmEngine/models/Rvm.meta":
            sources["Assets/StreamingAssets/Rvm.meta"] = SRC / name
        elif name.startswith("Tools/RvmEngine/models/"):
            sources["Assets/StreamingAssets/Rvm/" + name.removeprefix("Tools/RvmEngine/models/")] = SRC / name
        else:
            sources.setdefault(name, SRC / name)
    for rel, src in sources.items():
        if SKIP.match(rel):
            continue
        if not src.is_file():
            continue
        if rel.endswith((".unity", ".prefab")):
            write(rel, text=scene(src.read_text(encoding="utf-8-sig"), guids))
        elif rel == "ProjectSettings/ProjectSettings.asset":
            val = src.read_text().replace("enableFrameTimingStats: 0", "enableFrameTimingStats: 1")
            val = re.sub(r"(?m)^(  scriptingDefineSymbols:\s*\n    Android:).*",
                         r"\1 ABPLAYER_PICO;ENABLE_PICO_OPENXR_SDK;USE_INPUT_SYSTEM_POSE_CONTROL;USE_STICK_CONTROL_THUMBSTICKS", val)
            if "Android: ABPLAYER_PICO" not in val:
                raise ValueError("Android scripting defines not found")
            if field_debug:
                val = val.replace("Android: ABPLAYER_PICO;", "Android: ABPLAYER_PICO;ABPLAYER_FIELD_DEBUG;", 1)
            if contract:
                val = val.replace("    Android: com.abplayer.vr\n", "    Android: " + contract["android_package"] + "\n")
            val = re.sub(r"AndroidTargetSdkVersion: \d+", "AndroidTargetSdkVersion: 35", val)
            write(rel, text=val)
        elif rel == "ProjectSettings/EditorBuildSettings.asset":
            val = src.read_text().split("  m_configObjects:")[0]
            cfg = (demo / rel).read_text().split("  m_configObjects:")[1]
            write(rel, text=val + "  m_configObjects:" + re.sub(r"(?m)^    com.unity.input.*\n", "", cfg))
        elif rel.endswith("ABPlayerMedia3~/proguard-user.txt"):
            # These classes are loaded from the PICO native plugin or B3110 Mono2Stereo JNI, invisible to R8.
            rules = "".join(f"-keep class {prefix}.** {{ *; }}\n" for prefix in
                            ("com.psmart.aosoperation", "com.pico.pxr", "com.ss.android.spatial.videoplayer.mono2stereo"))
            rules += "-keep class com.abplayer.xr.Mono2StereoModelStore { *; }\n"
            rules += "-keep class com.abplayer.xr.PicoMono2StereoPipeline { *; }\n"
            rules += "-keep class com.abplayer.xr.PicoMono2StereoPipeline$* { *; }\n"
            rules += "-keep class com.abplayer.xr.NativeAsrPipeline { public static *; }\n"
            rules += "-keep class com.abplayer.xr.NativeAsrJni { public *; private static native <methods>; }\n"
            rules += "-keep,allowoptimization class com.abplayer.xr.NativeAsrAudioDecoder\n"
            rules += "-keep class com.abplayer.xr.NativeRvmPipeline { *; }\n"
            write(rel, text=src.read_text() + "\n" + rules)
        elif rel.endswith("/LauncherManifest.xml"):
            val = re.sub(r"(?im)^.*(?:oculus\.|OpenXR 1\.15).*\n", "", src.read_text())
            # Allow querying the B3110 system video player APK to extract assets/mono2stereo/ at runtime.
            val = val.replace("</queries>",
                              '        <package android:name="com.picoxr.videoplayer"/>\n'
                              '    </queries>', 1)
            # Quest's build processor adds its network XML. Reuse the same LAN policy on OpenXR.
            val = val.replace("<application ", '<uses-permission android:name="com.picovr.permission.SPATIAL_DATA"/>\n'
                              '    <uses-permission android:name="android.permission.CAMERA"/>\n'
                              '    <uses-feature android:name="android.hardware.camera" android:required="false"/>\n'
                              '    <uses-feature android:name="android.hardware.camera.autofocus" android:required="false"/>\n'
                              '    <application android:networkSecurityConfig="@xml/abplayer_network" ', 1)
            # Required on API 35/36 so QNN HTP V81 / libmono2stereo_module.so can dlopen Hexagon DSP RPC.
            val = val.replace('<uses-native-library android:name="libOpenCL.so" android:required="false"/>',
                              '<uses-native-library android:name="libcdsprpc.so" android:required="false"/>\n'
                              '        <uses-native-library android:name="libadsprpc.so" android:required="false"/>\n'
                              '        <uses-native-library android:name="libQnnHtpV81Stub.so" android:required="false"/>\n'
                              '        <uses-native-library android:name="libOpenCL.so" android:required="false"/>', 1)
            if 'com.picoxr.videoplayer' not in val or 'libcdsprpc.so' not in val:
                raise ValueError("B3110 Mono2Stereo manifest entries failed to inject")
            # Do not ask for optional room or camera access while creating the XR session.
            val = val.replace('<meta-data android:name="unity.splash-enable"',
                              # The custom, deferred provider still consumes scene anchors.
                              # PXR_Manifest only emits this for the auto-start SDK feature.
                              '<meta-data android:name="enable_scene_anchor" android:value="1"/>\n'
                              '        <meta-data android:name="unityplayer.SkipPermissionsDialog" android:value="true"/>\n'
                              '        <meta-data android:name="unity.splash-enable"', 1)
            if 'unityplayer.SkipPermissionsDialog' not in val:
                raise ValueError("Optional PICO camera permission must be deferred")
            write("Assets/Plugins/Android/ABPlayerMedia3~/abplayer_network.xml",
                  SRC / "Assets/Oculus/ABPlayerNetworkSecurity.xml")
            write(rel, text=val)
        else:
            write(rel, src)

    for folder in ("Assets/XR", "Assets/CompositionLayers", "Assets/Resources"):
        for source in (demo / folder).rglob("*"):
            if not source.is_file() or (folder.endswith("Resources") and
                    not source.name.startswith(("PICOProjectSetting.", "PXR_ProjectSetting."))):
                continue
            rel = source.relative_to(demo)
            if source.name == "OpenXR Package Settings.asset":
                write(rel, text=configure_xr(source.read_text()))
            elif source.name in ("PICOProjectSetting.asset", "PXR_ProjectSetting.asset"):
                val = re.sub(r"(?m)^(  (?:isEyeTracking|isHandTracking|highFrequencyHand|isDataCollectionDisabled):) 0$",
                             r"\1 1", source.read_text())
                write(rel, text=val)
            else:
                write(rel, source)
    if replay_unity:
        from pico_frame_trace import build_trace
        build_trace(home, project, Path(replay_unity), write)
    client_id_115 = os.environ.get("ABPLAYER_115_CLIENT_ID", "").strip()
    if client_id_115:
        if len(client_id_115) > 256 or any(ord(ch) < 32 or ord(ch) == 127 for ch in client_id_115):
            raise ValueError("Invalid ABPLAYER_115_CLIENT_ID")
        write("Assets/Resources/open115_client_id.txt", text=client_id_115)
        write("Assets/Resources/open115_client_id.txt.meta",
              text="fileFormatVersion: 2\nguid: 0e4b7c91a3524d6f8b19c0e4d27a5f90\n")
    # Only retire previously generated files. Never mirror-delete a Unity project.
    for rel in previous - managed:
        stale = (project / rel).resolve()
        if not stale.is_relative_to(project.resolve()) or not stale.is_file():
            continue
        subprocess.run(["pwsh", "-NoProfile", "-Command",
                        "[Microsoft.VisualBasic.FileIO.FileSystem]::DeleteFile($env:ABP_STALE, 'OnlyErrorDialogs', 'SendToRecycleBin')"],
                       env={**os.environ, "ABP_STALE": str(stale)}, check=True)
    marker.write_text(json.dumps(sorted(managed)))


def room_headers(home):
    # The native SDK in older workspaces only declares the BD extensions.
    # Use the vendor loader headers with XR_PICO_spatial_sensing when present.
    if path := os.environ.get("PICO_OPENXR_INCLUDE"):
        return Path(path).resolve()
    candidates = sorted((home / "sdk/unreal").glob(
        "*/UE_*/Plugins/PICOOpenXR/Source/ThirdParty/PICOOpenXRLoader/include/openxr/openxr.h"), reverse=True)
    for header in candidates:
        if "#define XR_PICO_spatial_sensing " in header.read_text(encoding="utf-8"):
            return header.parents[1]
    return home / "sdk/native/OpenXR_Native_SDK/OpenXR"


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--home", type=Path, default=os.environ.get("PICO_ROOT"))
    ap.add_argument("--work-dir", type=Path, help="Separate workspace for a branch's generated Unity project and logs")
    ap.add_argument("--output-dir", type=Path, help="Destination for a separate signed test APK")
    ap.add_argument("--package-suffix", default="", help="Optional side-by-side package suffix (e.g. .vfiexp) for isolated device testing")
    ap.add_argument("--unity", default=os.environ.get("UNITY_EDITOR"))
    modes = ap.add_mutually_exclusive_group()
    modes.add_argument("--prepare", action="store_true")
    modes.add_argument("--check", action="store_true")
    modes.add_argument("--field-debug", action="store_true",
                       help="Include opt-in on-device LOG and REC diagnostics in the signed PICO player")
    modes.add_argument("--replay", action="store_true",
                       help="Build the debuggable emulator replay package outside outputs")
    args = ap.parse_args()
    if not args.home:
        ap.error("Use --home or set PICO_ROOT")
    home = args.home.resolve()
    workspace = args.work_dir.resolve() if args.work_dir else home / "work/abplayer"
    project = workspace / "pico-apk"
    if args.package_suffix and not args.work_dir:
        ap.error("--package-suffix requires a separate --work-dir")
    prepare(home, project, args.unity if args.replay else None, field_debug=args.field_debug, package_suffix=args.package_suffix)
    if args.prepare:
        return
    if not args.unity:
        ap.error("Use --unity or set UNITY_EDITOR")
    if (SRC / "Temp/UnityLockfile").exists():
        ap.error("Close the Quest Unity editor before running the PICO build")
    env = {**os.environ, "ANDROID_USER_HOME": str(home / "state/android"),
           "PICO_OPENXR_INCLUDE": str(room_headers(home)),
           "ABPLAYER_FIELD_DEBUG": "1" if args.field_debug else "0",
           "ABPLAYER_PICO_CONTRACT": str((project / "sidebyside-contract.json") if args.package_suffix else (ROOT / "contracts/schema_version.json"))}
    if os.name == "nt":
        env.setdefault("ALLUSERSPROFILE", env["PROGRAMDATA"])
    log = project.parent / ("check.log" if args.check else "replay.log" if args.replay else "build.log")
    print(f"Unity log {log}", flush=True)
    subprocess.run([args.unity, "-batchmode", "-nographics", "-quit", "-buildTarget", "Android",
                    "-projectPath", str(project), "-executeMethod",
                    "ABPlayer.Editor.PicoBuild." + ("Check" if args.check else "BuildReplay" if args.replay else "Build"),
                    "-logFile", str(log)], env=env, cwd=project, check=True)
    if not args.check:
        apk = project / "Build" / ("ABPlayer-PICO-Debug.apk" if args.replay else "ABPlayer-PICO.apk")
        with ZipFile(apk) as package:
            dex_blobs = [package.read(name) for name in package.namelist() if re.fullmatch(r"classes\d*\.dex", name)]
            if not any(b"Lcom/abplayer/xr/LoungeMedia;" in blob for blob in dex_blobs):
                raise RuntimeError("PICO APK is missing LoungeMedia audio/decode bridge")
            if not any(b"Lcom/abplayer/xr/NativeAsrPipeline;" in blob for blob in dex_blobs) or \
               not any(b"Lcom/abplayer/xr/NativeAsrJni;" in blob for blob in dex_blobs):
                raise RuntimeError("PICO APK is missing NativeAsrPipeline/NativeAsrJni offline ASR bridge")
            for asr_lib in ("libabplayer_asr.so", "libsherpa-onnx-c-api.so", "libonnxruntime.so"):
                if f"lib/arm64-v8a/{asr_lib}" not in package.namelist():
                    raise RuntimeError(f"PICO APK is missing offline ASR native runtime: lib/arm64-v8a/{asr_lib}")
            if ("lib/arm64-v8a/libabplayerframetrace.so" in package.namelist()) != args.replay:
                raise RuntimeError("OpenXR frame observer must be present only in the PICO replay APK")
            rvm = SRC / "Tools/RvmEngine/arm64-v8a/libabplayer_rvm.so"
            if "lib/arm64-v8a/libabplayer_rvm.so" not in package.namelist():
                raise RuntimeError("PICO APK is missing libabplayer_rvm.so")
            if package.read("lib/arm64-v8a/libabplayer_rvm.so") != rvm.read_bytes():
                raise RuntimeError("PICO APK contains a stale libabplayer_rvm.so")
            rvm_model = SRC / "Tools/RvmEngine/models/rvm_mobilenetv3_fp16.tflite"
            rvm_member = "assets/Rvm/rvm_mobilenetv3_fp16.tflite"
            if rvm_member not in package.namelist():
                raise RuntimeError(f"PICO APK is missing bundled RVM model ({rvm_member})")
            rvm_info = package.getinfo(rvm_member)
            if rvm_info.compress_type != ZIP_STORED or rvm_info.compress_size != rvm_info.file_size:
                raise RuntimeError(f"PICO APK bundled RVM model ({rvm_member}) must be ZIP_STORED uncompressed")
            if package.read(rvm_member) != rvm_model.read_bytes():
                raise RuntimeError(f"PICO APK contains a stale bundled RVM model ({rvm_member})")
            if args.replay:
                depth = SRC / "Assets/Plugins/Android/libabplayer_depth.so"
                if package.read("lib/arm64-v8a/" + depth.name) != depth.read_bytes():
                    raise RuntimeError("PICO replay APK contains a stale depth library")
        sdk = home / "sdk/android/build-tools/35.0.0"
        subprocess.run([str(sdk / "apksigner.bat"), "verify", "--verbose", str(apk)], check=True,
                       env={**env, "JAVA_HOME": str(Path(args.unity).parent / "Data/PlaybackEngines/AndroidPlayer/OpenJDK")})
        settings = (SRC / "ProjectSettings/ProjectSettings.asset").read_text()
        subprocess.run([sys.executable, "-B", str(SRC / "Tools/verify_xr_apk.py"), str(apk), "--pico",
                        *(["--package-suffix", args.package_suffix] if args.package_suffix else []),
                        "--field-debug", "present" if args.field_debug else "absent",
                        "--version-code", re.search(r"AndroidBundleVersionCode: (\d+)", settings)[1],
                        "--version-name", re.search(r"(?m)^  bundleVersion: (.+)$", settings)[1].strip(),
                        "--native-bridge", str(project / "Library/ABPlayerVulkanSurface/libvulkansurface.so")], check=True)
        if args.replay:
            print(apk)
            return
        out = args.output_dir or home / "outputs"
        out.mkdir(parents=True, exist_ok=True)
        tmp = out / (apk.name + ".part")
        shutil.copy2(apk, tmp)
        tmp.replace(out / apk.name)
        print(out / apk.name)


if __name__ == "__main__":
    main()
