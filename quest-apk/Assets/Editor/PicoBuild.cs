#if ABPLAYER_PICO
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using UnityEngine;
using UnityEditor;
using UnityEditor.Build;
using UnityEditor.Build.Reporting;
using UnityEditor.SceneManagement;
using UnityEngine.XR.OpenXR;
using Newtonsoft.Json.Linq;
using ABPlayer.SceneKit;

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

        // No ABP animator parameters or eye-tracking hardware. Head gaze must still reach the cast.
        static void CheckCreatorMotion()
        {
            var room = new GameObject("PICO creator motion check");
            var controller = new UnityEditor.Animations.AnimatorController();
            var idle = new AnimationClip { name = "Idle" };
            try
            {
                var eye = Interaction.CommonData.GetOVRCameraRig().centerEyeAnchor;
                room.transform.SetPositionAndRotation(eye.position - Vector3.up * .06f, eye.rotation);
                var actor = new GameObject("Actor");
                actor.transform.SetParent(room.transform, false);
                new GameObject("Head").transform.SetParent(actor.transform, false);
                controller.AddLayer("Base Layer");
                controller.AddMotion(idle);
                var animator = actor.AddComponent<Animator>();
                animator.runtimeAnimatorController = controller;
                animator.Update(0);
                _ = new CreatorScenes.Motion(room, "{}");
                if (room.GetComponent<SceneDirector>()) throw new BuildFailedException("Unexpected director on legacy room");

                const string cast = @"{""director"":{""version"":1,""gap"":12,
                    ""actors"":[{""id"":""a"",""path"":""Actor"",""head"":""Head"",""z"":1,""posture"":""rest""}],
                    ""postures"":[{""id"":""rest"",""actor"":""a"",""clip"":""idle""}],
                    ""clips"":[{""id"":""idle"",""actor"":""a"",""animation"":""Idle"",""seconds"":2,""loop"":true}],
                    ""acts"":[{""id"":""noticed"",""on"":""look:a"",""priority"":1,""cast"":[{""actor"":""a"",""steps"":[{""hold"":1}]}]},
                              {""id"":""visit"",""visit"":true,""cast"":[{""actor"":""a"",""steps"":[{""hold"":1.3}]}]}]}}";
                var motion = new CreatorScenes.Motion(room, cast, cast.Replace("Head", "Missing"));
                var director = room.GetComponent<SceneDirector>();
                if (!director || director.Stage.Actors.Length != 1)
                    throw new BuildFailedException("Failed to recover the bundled director");
                motion.Tick(default, false, 0);
                for (int i = 0; i < 4; i++) director.Step(.08f);
                var a = director.Stage.Actors[0];
                if (!director.FocusHead || a.Act != null || director.PetHead)
                    throw new BuildFailedException("A glance should acknowledge the viewer before a larger reaction");
                director.Sense(eye.position, eye.forward, eye.position + eye.forward * .48f, null, false);
                for (int i = 0; i < 4; i++) director.Step(.08f);
                if (!director.PetHead || a.Act != "visit") throw new BuildFailedException("Missed seated reach");
                director.Sense(eye.position, -eye.forward, null, null, false);
                for (int i = 0; i < 4; i++) director.Step(.08f);
                motion.Tick(default, false, 0);
                for (int i = 0; i < 8; i++) director.Step(.08f);
                if (a.Act != "visit") throw new BuildFailedException("Gaze interrupted an active visit");
                for (int i = 0; i < 5; i++) director.Step(.08f);
                if (a.Act != "noticed") throw new BuildFailedException("Lost gaze at the end of a visit");
                Debug.Log("[ABPlayerPICO] Creator scene fallback, gaze and seated reach verified");
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(room);
                UnityEngine.Object.DestroyImmediate(controller);
                UnityEngine.Object.DestroyImmediate(idle);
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

        static void CheckMusicStageStraightAlpha()
        {
            var offscreen = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "LyricPlate.shader", "CutLightMask.shader", "CutLightShafts.shader", "ABPlayerDyeFlow.shader",
                "EventHorizonNebulaBake.shader"
            };
            var shaderPaths = new List<string>();
            shaderPaths.AddRange(Directory.GetFiles("Assets/Resources/Shaders/MusicWorlds", "*.shader"));
            foreach (string pattern in new[]
            {
                "ABPlayerRain.shader", "ABPlayerFerrofluid*.shader", "ABPlayerInk*.shader",
                "ABPlayerMusicStage*.shader", "ABPlayerProjection.shader",
                "ABPlayerGlyphFlight.shader", "ABPlayerLyricVeil.shader"
            })
                shaderPaths.AddRange(Directory.GetFiles("Assets/Resources/Shaders", pattern));

            var bareAdditive = new Regex(@"^\s*Blend\s+One\s+One\s*(?://.*)?$", RegexOptions.Multiline);
            var returnVec4 = new Regex(@"return\s+(?:half4|fixed4|float4)\s*\([^;]*\)\s*;", RegexOptions.Singleline);
            var returnZeroAlpha = new Regex(@"return\s+(?:half4|fixed4|float4)\s*\([^;]*,\s*0(?:\.0+)?h?\s*\)\s*;", RegexOptions.Singleline);
            int checkedCount = 0;

            foreach (string rawPath in shaderPaths.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
            {
                string file = Path.GetFileName(rawPath);
                string assetPath = rawPath.Replace('\\', '/');
                var shader = AssetDatabase.LoadAssetAtPath<Shader>(assetPath);
                if (!shader || ShaderUtil.ShaderHasError(shader))
                {
                    string detail = shader
                        ? string.Join("; ", ShaderUtil.GetShaderMessages(shader)
                            .Where(m => m.severity == UnityEditor.Rendering.ShaderCompilerMessageSeverity.Error)
                            .Select(m => $"L{m.line}: {m.message}"))
                        : "asset failed to load";
                    throw new BuildFailedException($"Music stage shader failed to compile: {assetPath} ({detail})");
                }
                if (offscreen.Contains(file)) continue;

                string src = File.ReadAllText(rawPath);
                bool handlesStraightAlpha = src.Contains("mwAdditive(", StringComparison.Ordinal)
                    || src.Contains("_ABP_StraightAlpha", StringComparison.Ordinal);

                if (bareAdditive.IsMatch(src))
                {
                    bool skipsInMr = src.Contains("_ABP_StraightAlpha", StringComparison.Ordinal)
                        && Regex.IsMatch(src, @"if\s*\([^)]*_ABP_StraightAlpha[^)]*\)\s*return\s+0\s*;");
                    if (!skipsInMr)
                        throw new BuildFailedException(
                            $"Music stage shader uses bare 'Blend One One' without separate alpha blending (invisible in PICO straight-alpha MR): {assetPath}");
                }

                var returns = returnVec4.Matches(src);
                if (returns.Count > 0 && !handlesStraightAlpha)
                {
                    int zeroAlphaCount = returnZeroAlpha.Matches(src).Count;
                    if (zeroAlphaCount == returns.Count)
                        throw new BuildFailedException(
                            $"Music stage shader only returns alpha=0 without PICO straight-alpha MR handling: {assetPath}");
                }
                checkedCount++;
            }
            if (checkedCount < 15)
                throw new BuildFailedException($"Expected at least 15 music stage shaders to check, found {checkedCount}");
            Debug.Log($"[ABPlayerPICO] Music stage straight-alpha check passed ({checkedCount} shaders)");
        }

        static void CheckPanelGlassGrab()
        {
            var view = UnityEngine.Object.FindFirstObjectByType<SharedBackgroundPanelView>(FindObjectsInactive.Include);
            var glass = view.sharedBackgroundPanel.GetComponent<PassthroughFrostedPanel>();
            var background = glass.GetComponentInChildren<UnityEngine.UI.Image>(true).transform;
            var eye = Interaction.CommonData.GetOVRCameraRig().centerEyeAnchor;
            foreach (var owner in new MonoBehaviour[] {
                UnityEngine.Object.FindFirstObjectByType<PositionController>(FindObjectsInactive.Include),
                UnityEngine.Object.FindFirstObjectByType<SizeController>(FindObjectsInactive.Include) })
            {
                if (!Interaction.CommonData.TryBeginPanelGrab(owner, null, owner.transform, out _))
                    throw new BuildFailedException("Cannot start panel grab");
                try
                {
                    if (!Interaction.CommonData.IsTransformingPanel(background) ||
                        Interaction.CommonData.IsTransformingPanel(eye))
                        throw new BuildFailedException("Panel grab must cover its own glass");
                }
                finally { Interaction.CommonData.ReleasePanelGrab(owner); }
                if (Interaction.CommonData.IsTransformingPanel(background))
                    throw new BuildFailedException("Glass must resume on panel release");
            }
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
            OceanWindowFit.CheckCreatorWindows();
            DanmakuController.CheckPicoDanmakuClock();
            StarseaShow.CheckSignals();
            SubtitleFont.CheckCatalogFallback();
            CatalogHomeView.CheckPicoHomeGrid();
            PicoUiCheck.Run();
            var features = settings.GetFeatures().Where(f => f && f.enabled).Select(f => f.GetType().Name).ToArray();
            if (features.Contains("PICOSceneCapture") || features.Contains("PICOSpatialAnchor"))
                throw new BuildFailedException("Spatial permission must be deferred until room lighting is requested");
            Debug.Log("[ABPlayerPICO] " + string.Join(", ", features));
            foreach (var name in new [] {"PICOFeature","PassthroughFeature","HandTracking","OpenXRExtensions",
                "EyeGazeInteraction","HandInteractionProfile","PICO4ControllerProfile","PICO4UltraControllerProfile","OpenXRCompositionLayersFeature",
                "PicoRoomFeature","PicoCameraFeature","XrPerformanceSettingsFeature","DisplayRefreshRateFeature"})
                if (!features.Contains(name)) throw new BuildFailedException("Missing feature " + name);
            if (settings.GetFeature<ByteDance.PICO.OpenXR.OpenXRExtensions>().ApplyFlipYToAndroidSurface)
                throw new BuildFailedException("Disable SDK Android Surface flip. ABPlayer corrects video and WebView at the producer.");
            var scene = EditorSceneManager.OpenScene(Scene);
            ABPlayerPicoRig.Configure(scene);
            CheckPanelGlassGrab();
            CheckCreatorMotion();
            CheckAmbience();
            CheckMusicStageStraightAlpha();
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
