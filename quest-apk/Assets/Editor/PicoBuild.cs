#if ABPLAYER_PICO
using System;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine.XR.OpenXR;
using Newtonsoft.Json.Linq;

namespace ABPlayer.Editor
{
    public static class PicoBuild
    {
        const string Scene = "Assets/Scenes/ABPlayer.unity";
        static void CheckTrackingSpace()
        {
            // Synthetic parallel eyes in tangent space. Real devices supply their own IPD and FOV.
            const int frames = 180;
            const float ipd = .064f, tolerance = 2e-5f;
            var root = new GameObject("PICO tracking-space check");
            var panel = new GameObject("Fixed quad").transform;
            try
            {
                root.transform.SetPositionAndRotation(new Vector3(2, .3f, -1), Quaternion.Euler(7, 38, -5));
                var camera = new GameObject("Eye").AddComponent<Camera>();
                camera.enabled = false;
                camera.transform.SetParent(root.transform, false);
                var anchor = new Vector3(.2f, 1.5f, 1.7f);
                var facing = Quaternion.Euler(-6, 14, 3);
                panel.SetPositionAndRotation(root.transform.TransformPoint(anchor), root.transform.rotation * facing);
                var markers = new[] { Vector3.zero, new Vector3(.36f, .2f, 0), new Vector3(-.36f, .2f, 0) };
                float maxDrift = 0, maxDisparityError = 0, maxVertical = 0;
                for (int i = 0; i < frames; i++)
                {
                    float t = 2 * Mathf.PI * i / frames;
                    var head = new Vector3(.24f * Mathf.Sin(t), 1.6f + .08f * Mathf.Sin(2*t), .12f * Mathf.Cos(t));
                    var look = Quaternion.Euler(12 * Mathf.Cos(2*t), 22 * Mathf.Sin(t), 15 * Mathf.Sin(3*t));
                    camera.transform.SetLocalPositionAndRotation(head, look);
                    var pose = OVRCameraRig.LayerPose(panel, camera);
                    var pos = new Vector3(pose.position.x, pose.position.y, -pose.position.z);
                    var q = pose.orientation;
                    var rot = new Quaternion(-q.x, -q.y, q.z, q.w);
                    float drift = Vector3.Distance(pos, anchor);
                    if (!(drift <= .0001f && Quaternion.Angle(rot.normalized, facing.normalized) <= .1f))
                        throw new BuildFailedException($"PICO fixed quad drift at frame {i}: {drift:G4} m, {rot}");
                    maxDrift = Mathf.Max(maxDrift, drift);
                    foreach (var marker in markers)
                    {
                        var expected = camera.transform.InverseTransformPoint(panel.TransformPoint(marker));
                        var point = pos + rot * marker;
                        Vector2 Project(float offset)
                        {
                            var eye = head + look * (Vector3.right * offset);
                            var p = Quaternion.Inverse(look) * (point - eye);
                            return new Vector2(p.x / p.z, p.y / p.z);
                        }
                        var left = Project(-ipd / 2);
                        var right = Project(ipd / 2);
                        float disparityError = Mathf.Abs(left.x - right.x - ipd / expected.z);
                        float vertical = Mathf.Abs(left.y - right.y);
                        var center = new Vector2(expected.x, expected.y) / expected.z;
                        if (!(expected.z > 0 && disparityError <= tolerance && vertical <= tolerance &&
                              Vector2.Distance((left + right) / 2, center) <= tolerance))
                            throw new BuildFailedException($"PICO stereo frame {i} marker {marker}: disparityError={disparityError:G4} vertical={vertical:G4} center={center}");
                        maxDisparityError = Mathf.Max(maxDisparityError, disparityError);
                        maxVertical = Mathf.Max(maxVertical, vertical);
                    }
                }
                Debug.Log($"[ABPlayerPICO] Fixed quad invariant frames={frames} markers={markers.Length} syntheticIPD={ipd}m maxDrift={maxDrift:G4}m maxDisparityError={maxDisparityError:G4} maxVertical={maxVertical:G4}");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(panel.gameObject);
                UnityEngine.Object.DestroyImmediate(root);
            }
        }

        static void CheckAmbience()
        {
            var envCatalog = Resources.Load<VirtualEnvironmentCatalog>(VirtualEnvironmentCatalog.ResourcesPath);
            if (!envCatalog) throw new BuildFailedException("Missing environment catalog");
            foreach (var (id, name) in new[] { ("rain-crossing", "Drizzle"), ("emberlake", "Hearth"),
                ("pelagic", "Deep"), ("mist-meadow", "Breeze"), ("mist-meadow-wheat", "Breeze") })
            {
                var environment = envCatalog.FindById(id);
                var loop = environment ? environment.ambienceLoop : null;
                if (!loop || loop.name != name || loop.channels != 2 || loop.length < 30f ||
                    loop.loadType != AudioClipLoadType.CompressedInMemory || loop.preloadAudioData ||
                    !loop.loadInBackground || !environment.TryGetReverbProfile(out _))
                    throw new BuildFailedException($"Invalid ambience, import settings or reverb for '{id}'");
            }
            var windows = envCatalog.FindById("pelagic-mr");
            if (!windows || windows.ambienceLoop || envCatalog.GetDefaultPassthrough().ambienceLoop)
                throw new BuildFailedException("Room windows and passthrough should be quiet");
        }

        public static void Check()
        {
            var contract = JObject.Parse(File.ReadAllText(Environment.GetEnvironmentVariable("ABPLAYER_PICO_CONTRACT")));
            if (PlayerSettings.GetApplicationIdentifier(NamedBuildTarget.Android) != (string)contract["android_package"])
                throw new BuildFailedException("Unexpected Android application ID");
            UnityEditor.XR.OpenXR.Features.FeatureHelpers.RefreshFeatures(BuildTargetGroup.Android);
            var settings = OpenXRSettings.GetSettingsForBuildTargetGroup(BuildTargetGroup.Android);
            var room = settings.GetFeature<PicoRoomFeature>();
            if (!room) throw new BuildFailedException("Room lighting feature missing");
            room.enabled = true;
            EditorUtility.SetDirty(room);
            var camera = settings.GetFeature<PicoCameraFeature>();
            if (!camera) throw new BuildFailedException("PICO camera image extension feature missing");
            camera.enabled = true;
            EditorUtility.SetDirty(camera);
            PicoCameraFeature.CheckCalibration();
            DanmakuController.CheckPicoDanmakuClock();
            var features = settings.GetFeatures().Where(f => f && f.enabled).Select(f => f.GetType().Name).ToArray();
            if (features.Contains("PICOSceneCapture") || features.Contains("PICOSpatialAnchor"))
                throw new BuildFailedException("Spatial permission must be deferred until room lighting is requested");
            Debug.Log("[ABPlayerPICO] " + string.Join(", ", features));
            foreach (var name in new [] {"PICOFeature","PassthroughFeature","HandTracking","OpenXRExtensions",
                "EyeGazeInteraction","HandInteractionProfile","PICO4UltraControllerProfile","OpenXRCompositionLayersFeature",
                "PicoRoomFeature","PicoCameraFeature","XrPerformanceSettingsFeature","DisplayRefreshRateFeature"})
                if (!features.Contains(name)) throw new BuildFailedException("Missing feature " + name);
            var scene = EditorSceneManager.OpenScene(Scene);
            ABPlayerPicoRig.Configure(scene);
            CheckAmbience();
            if (scene.GetRootGameObjects().SelectMany(root => root.GetComponentsInChildren<AudioListener>())
                .Count(listener => listener.enabled) != 1)
                throw new BuildFailedException("Expected one active audio listener on the PICO rig");
            CheckTrackingSpace();
            PicoXrProbe.CheckQuads();
            foreach (var root in scene.GetRootGameObjects())
                foreach (var child in root.GetComponentsInChildren<Transform>(true))
                    if (GameObjectUtility.GetMonoBehavioursWithMissingScriptCount(child.gameObject) != 0)
                        throw new BuildFailedException("Missing script at " + child.name);
            var player = UnityEngine.Object.FindFirstObjectByType<MyVulkanSurfacePlugin>(FindObjectsInactive.Include);
            if (!player || !new SerializedObject(player).FindProperty("flatOverlayPreset").objectReferenceValue)
                throw new BuildFailedException("Video layer preset missing");
            if (!UnityEngine.Object.FindFirstObjectByType<OVRPassthroughLayer>(FindObjectsInactive.Include))
                throw new BuildFailedException("No PICO passthrough layer");
            EditorSceneManager.MarkSceneDirty(scene);
            if (!EditorSceneManager.SaveScene(scene)) throw new BuildFailedException("Unable to save scene");
            AssetDatabase.SaveAssets();
            Debug.Log("[ABPlayerPICO] Scene verified");
        }
        public static void Build() => BuildApk(false);
        public static void BuildReplay() => BuildApk(true);

        static void BuildApk(bool replay)
        {
            Check();
            PicoFrameTraceFeature.Configure(replay);
            PlayerSettings.Android.useCustomKeystore = false;
            PlayerSettings.Android.targetArchitectures = AndroidArchitecture.ARM64;
            PlayerSettings.SetScriptingBackend(NamedBuildTarget.Android, ScriptingImplementation.IL2CPP);
            PlayerSettings.SetUseDefaultGraphicsAPIs(BuildTarget.Android, false);
            PlayerSettings.SetGraphicsAPIs(BuildTarget.Android, new[] { UnityEngine.Rendering.GraphicsDeviceType.Vulkan });
            EditorUserBuildSettings.buildAppBundle = false;
            ABPlayerVulkanSurfaceBuild.Compile();
            Directory.CreateDirectory("Build");
            var path = replay ? "Build/ABPlayer-PICO-Debug.apk" : "Build/ABPlayer-PICO.apk";
            var options = BuildOptions.StrictMode;
            if (replay) options |= BuildOptions.Development;
            var result = BuildPipeline.BuildPlayer(new[]{ Scene }, path, BuildTarget.Android, options);
            if (result.summary.result != BuildResult.Succeeded)
                throw new BuildFailedException("Space Pro build " + result.summary.result);
            Debug.Log("[ABPlayerPICO] " + result.summary.outputPath);
        }
    }
}
#endif
