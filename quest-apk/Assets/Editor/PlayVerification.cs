using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Oculus.Interaction;
using ABPlayer;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.Networking;
using UnityEngine.UI;
using Object = UnityEngine.Object;

namespace ABPlayer.Editor
{
    [InitializeOnLoad]
    public static partial class PlayVerification
    {
        const string Armed = "PlayVerification.Active";
        const string ExitCodeKey = "PlayVerification.ExitCode";
        const string ScenePath = "Assets/Scenes/ABPlayer.unity";
        static readonly Stack<IEnumerator> pending = new Stack<IEnumerator>();
        static readonly Dictionary<string, object> checks = new Dictionary<string, object>();
        static bool started;
        const string FlatPref = "abp.pref.3d_enabled";
        static int previousFlatPref;
        const string PhotoDevicePref = "abp.photo.on_device";
        static int previousPhotoDevicePref;
        static bool hadPreviousFeatherLink3DPref;
        static int previousFeatherLink3DPref;
        static bool hadPreviousOutwardFeatherPref;
        static int previousOutwardFeatherPref;
        static bool hadPreviousImmersiveRelightPref;
        static int previousImmersiveRelightPref;
        static PlayVerification()
        {
            EditorApplication.update += Update;
            EditorApplication.playModeStateChanged += state =>
            {
                if (state != PlayModeStateChange.EnteredEditMode) return;
                int code = SessionState.GetInt(ExitCodeKey, -1);
                if (code < 0) return;
                SessionState.EraseInt(ExitCodeKey);
                EditorApplication.delayCall += () => EditorApplication.Exit(code);
            };
        }

        public static void Run()
        {
            if (!Uri.TryCreate(Environment.GetEnvironmentVariable("ABPLAYER_PREVIEW_ORIGIN"), UriKind.Absolute, out var uri) || !uri.IsLoopback)
                throw new InvalidOperationException("Run Tools/verify_playmode.py with a dedicated scratch directory");
            string authoredHash = SceneHash();
            StaticVerifierAndApkBuilder.VerifyAndRenderStaticPreviews();
            Require(SceneHash() == authoredHash, "Static verification modified the authored scene");
            SessionState.SetString(Armed + ".sceneHash", authoredHash);
            SessionState.SetString(Armed + ".previous", AssetDatabase.GetAssetPath(EditorSceneManager.playModeStartScene));
            EditorSceneManager.playModeStartScene = AssetDatabase.LoadAssetAtPath<SceneAsset>(ScenePath);
            SessionState.SetBool(Armed, true);
            EditorApplication.EnterPlaymode();
        }

        public static void CaptureCatalogHome()
        {
            SessionState.SetBool(Armed + ".homePreview", true);
            Run();
        }

        static string SceneHash()
        {
            using var file = File.OpenRead(ScenePath);
            using var hash = SHA256.Create();
            return BitConverter.ToString(hash.ComputeHash(file));
        }

        static void Update()
        {
            if (!SessionState.GetBool(Armed, false) || !Application.isPlaying || Time.frameCount < 4) return;
            try
            {
                if (!started)
                {
                    started = true;
                    previousFlatPref = PlayerPrefs.GetInt(FlatPref, -1);
                    PlayerPrefs.DeleteKey(FlatPref);
                    previousPhotoDevicePref = PlayerPrefs.GetInt(PhotoDevicePref, -1);
                    PlayerPrefs.DeleteKey(PhotoDevicePref);
                    hadPreviousFeatherLink3DPref = PlayerPrefs.HasKey(Relighted.FEATHER_LINK_3D_PREFS_KEY);
                    previousFeatherLink3DPref = PlayerPrefs.GetInt(Relighted.FEATHER_LINK_3D_PREFS_KEY, 0);
                    PlayerPrefs.DeleteKey(Relighted.FEATHER_LINK_3D_PREFS_KEY);
                    hadPreviousOutwardFeatherPref = PlayerPrefs.HasKey(Relighted.OUTWARD_FEATHER_PREFS_KEY);
                    previousOutwardFeatherPref = PlayerPrefs.GetInt(Relighted.OUTWARD_FEATHER_PREFS_KEY, 0);
                    PlayerPrefs.DeleteKey(Relighted.OUTWARD_FEATHER_PREFS_KEY);
                    hadPreviousImmersiveRelightPref = PlayerPrefs.HasKey(Relighted.IMMERSIVE_RELIGHT_PREFS_KEY);
                    previousImmersiveRelightPref = PlayerPrefs.GetInt(Relighted.IMMERSIVE_RELIGHT_PREFS_KEY, 0);
                    PlayerPrefs.DeleteKey(Relighted.IMMERSIVE_RELIGHT_PREFS_KEY);
                    Relighted.SetImmersiveRelightMode(false, persist: false);
                    Relighted.SetOutwardFeatherMode(false, persist: false);
                    Relighted.SetFeatherLink3D(false, persist: false);
                    Find<BrightnessController>()?.LoadBrightness();
                    EditorApplication.LockReloadAssemblies();
                    bool preview=SessionState.GetBool(Armed + ".homePreview",false);
                    SessionState.EraseBool(Armed + ".homePreview");
                    pending.Push(preview ? CaptureLiveHome() : string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ABPLAYER_XR_DIRECTORY")) ? CheckScene() : AwaitXrReplay());
                }
                while (pending.Count > 0)
                {
                    var routine = pending.Peek();
                    if (!routine.MoveNext()) { pending.Pop(); continue; }
                    if (routine.Current is IEnumerator next) { pending.Push(next); continue; }
                    return;
                }
                Finish(null);
            }
            catch (Exception e) { Finish(e.ToString()); }
        }

        static IEnumerator AwaitXrReplay()
        {
            yield return Until("application input replay", () => XrReplay.Completed, 110);
            Require(XrReplay.Passed, XrReplay.Failure);
        }

        static void Finish(string failure)
        {
            if (previousFlatPref < 0) PlayerPrefs.DeleteKey(FlatPref);
            else PlayerPrefs.SetInt(FlatPref, previousFlatPref);
            if (previousPhotoDevicePref < 0) PlayerPrefs.DeleteKey(PhotoDevicePref);
            else PlayerPrefs.SetInt(PhotoDevicePref, previousPhotoDevicePref);
            if (hadPreviousFeatherLink3DPref) PlayerPrefs.SetInt(Relighted.FEATHER_LINK_3D_PREFS_KEY, previousFeatherLink3DPref);
            else PlayerPrefs.DeleteKey(Relighted.FEATHER_LINK_3D_PREFS_KEY);
            if (hadPreviousOutwardFeatherPref) PlayerPrefs.SetInt(Relighted.OUTWARD_FEATHER_PREFS_KEY, previousOutwardFeatherPref);
            else PlayerPrefs.DeleteKey(Relighted.OUTWARD_FEATHER_PREFS_KEY);
            if (hadPreviousImmersiveRelightPref) PlayerPrefs.SetInt(Relighted.IMMERSIVE_RELIGHT_PREFS_KEY, previousImmersiveRelightPref);
            else PlayerPrefs.DeleteKey(Relighted.IMMERSIVE_RELIGHT_PREFS_KEY);
            PlayerPrefs.Save();
            Find<BrightnessController>()?.LoadBrightness();
            Find<Relighted>()?.RestoreEditorBorderMaterial();
            SessionState.SetBool(Armed, false);
            string previous = SessionState.GetString(Armed + ".previous", "");
            EditorSceneManager.playModeStartScene = string.IsNullOrEmpty(previous) ? null : AssetDatabase.LoadAssetAtPath<SceneAsset>(previous);
            bool unchanged = SceneHash() == SessionState.GetString(Armed + ".sceneHash", "");
            if (!unchanged) failure = "Verification modified the authored scene";
            var result = new { passed = failure == null, isPlaying = Application.isPlaying, platform = Application.platform.ToString(),
                graphicsDevice = SystemInfo.graphicsDeviceType.ToString(), sceneUnchanged = unchanged, checks, failure };
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("ABPLAYER_XR_DIRECTORY")))
                File.WriteAllText(Path.Combine(StaticVerifierAndApkBuilder.VerificationDir, "breakpoints_closed_loop_report.json"),
                    JsonConvert.SerializeObject(result, Formatting.Indented));
            if (failure != null) Debug.LogError(failure);
            SessionState.SetInt(ExitCodeKey, failure == null ? 0 : 1);
            EditorApplication.UnlockReloadAssemblies();
            EditorApplication.ExitPlaymode();
        }

        static T Find<T>() where T : Component => Object.FindFirstObjectByType<T>(FindObjectsInactive.Include);

        static void Require(bool condition, string message)
        {
            if (!condition) throw new InvalidOperationException(message);
        }

        static void CheckOptionalOrigins()
        {
            // Exercise the runtime store against the same isolated preference backend as the preview.
            const BindingFlags instance = BindingFlags.NonPublic | BindingFlags.Instance;
            var type = typeof(NetworkManager).GetProperty("Connections", instance).PropertyType;
            var preferences = new Dictionary<string, string>();
            object Open(string avm, string spatial) =>
                Activator.CreateInstance(type, instance, null, new object[] { avm, spatial, preferences }, null);
            var store = Open("", "");
            string Origin(string property) => (string)type.GetProperty(property, instance).GetValue(store);
            void Expect(string avm, string spatial) =>
                Require(Origin("AvmOrigin") == avm && Origin("SpatialOrigin") == spatial, "Optional service preferences changed");
            bool Save(string avm, string spatial, string token = "") =>
                (bool)type.GetMethod("TrySave", instance).Invoke(store, new object[] { avm, spatial, token, null });
            const string avmHost = "https://avm.test", spatialHost = "https://spatial.test";
            string Token(string request) => (string)type.GetMethod("TokenForRequest", instance)
                .Invoke(store, new object[] {avmHost, request});
            Expect("", "");
            preferences["avm_origin"] = avmHost;
            preferences["avm_token"] = "migrate";
            store = Open("", "");
            Require(!preferences.ContainsKey("avm_token") && !preferences.ContainsKey("avm_token_origin")
                && Token(avmHost + "/api/quest/verify") == "migrate"
                && Token(spatialHost + "/api/quest/verify") == "" && Token(avmHost + ":444/") == "",
                "Legacy credential migration or origin isolation failed");
            Require(Save("", ""), "Clear migrated credentials");
            preferences["avm_origin"] = avmHost;
            preferences["avm_token_origin"] = spatialHost;
            preferences["avm_token"] = "wrong-scope";
            store = Open("", "");
            Require(Token(avmHost) == "" && !preferences.ContainsKey("avm_token"), "Cross-origin legacy credential migrated");
            Require(Save(avmHost, "", "fixture"), "AVM-only save"); Expect(avmHost, "");
            store = Open("", "");
            Require(Token(avmHost) == "fixture" && !preferences.ContainsKey("avm_token"), "Token lost on reopen or persisted as plaintext");
            Require(Save("", spatialHost), "Spatial-only save"); Expect("", spatialHost);
            Require(!preferences.ContainsKey("avm_token") && Token(avmHost) == "", "Clearing AVM retained its token");
            Require(Save(avmHost, spatialHost), "Both services save"); Expect(avmHost, spatialHost);
            Require(!Save(avmHost, "bad address"), "Accepted invalid origin"); Expect(avmHost, spatialHost);
            Require(Save("", ""), "Clear services");
            store = Open(avmHost, spatialHost); Expect("", "");
            var avmEnabledProp = type.GetProperty("AvmEnabled", instance);
            Require((bool)avmEnabledProp.GetValue(store), "AvmEnabled should default to true");
            avmEnabledProp.SetValue(store, false);
            store = Open(avmHost, spatialHost);
            Require(!(bool)avmEnabledProp.GetValue(store), "AvmEnabled=false did not persist");
            avmEnabledProp.SetValue(store, true);
            store = Open(avmHost, spatialHost);
            Require((bool)avmEnabledProp.GetValue(store), "AvmEnabled=true did not persist");

            // DesktopPairing avm_enabled contract checks
            var pairingType = typeof(NetworkManager).Assembly.GetType("ABPlayer.DesktopPairing");
            var parseMethod = pairingType.GetMethod("Parse", BindingFlags.NonPublic | BindingFlags.Static);
            var avmEnabledField = pairingType.GetField("avmEnabled", instance);
            string Packet(string extra) =>
                @"{""protocol_version"":2,""session_id"":""s1"",""desktop_id"":""a7f8d2c6-2b73-45c1-bdea-43e63dba8481"",""desktop_name"":""Test"",""avm_origin"":""http://127.0.0.1:18770""" + extra + "}";
            var parsedDefault = parseMethod.Invoke(null, new object[] { Packet("") });
            Require(parsedDefault != null && avmEnabledField.GetValue(parsedDefault) == null, "Missing avm_enabled must parse as null");
            var parsedFalse = parseMethod.Invoke(null, new object[] { Packet(@",""avm_enabled"":false") });
            Require(parsedFalse != null && Equals(avmEnabledField.GetValue(parsedFalse), false), "avm_enabled=false failed to parse");
            var parsedTrue = parseMethod.Invoke(null, new object[] { Packet(@",""avm_enabled"":true") });
            Require(parsedTrue != null && Equals(avmEnabledField.GetValue(parsedTrue), true), "avm_enabled=true failed to parse");
            foreach (var bad in new[] { @",""avm_enabled"":""false""", @",""avm_enabled"":0", @",""avm_enabled"":null" })
                Require(parseMethod.Invoke(null, new object[] { Packet(bad) }) == null, "Non-boolean avm_enabled must be rejected: " + bad);
            var biliAccessField = pairingType.GetField("biliAccessKey", instance);
            var parsedBiliApp = parseMethod.Invoke(null, new object[] { Packet(@",""bilibili_cookie"":""SESSDATA=ok"",""bilibili_access_key"":""tok_app_1""") });
            Require(parsedBiliApp != null && Equals(biliAccessField.GetValue(parsedBiliApp), "tok_app_1"), "bilibili_access_key paired with cookie failed to parse");
            Require(parseMethod.Invoke(null, new object[] { Packet(@",""bilibili_access_key"":""orphan_tok""") }) == null, "Orphan bilibili_access_key without bilibili_cookie must be rejected");
            Require(parseMethod.Invoke(null, new object[] { Packet(@",""bilibili_cookie"":""SESSDATA=ok"",""bilibili_access_key"":123") }) == null, "Non-string bilibili_access_key must be rejected");
            checks["optionalOrigins"] = new { passed = true, combinations = 4, clearedAfterReopen = true, avmEnabledContract = true, biliAccessKeyContract = true };
        }

        static IEnumerator CheckDesktopPairing(NetworkManager network)
        {
            var bridge = ExternalPlaybackBridge.EnsureInstance();
            var busy = typeof(ExternalPlaybackBridge).GetField("configSyncInFlight", BindingFlags.Instance | BindingFlags.NonPublic);
            string origin = network.spatialOrigin;
            Require(!ExternalPlaybackBridge.IsAllowedPairingUrl("http://fixture.invalid/pair") &&
                !ExternalPlaybackBridge.IsAllowedPairingUrl(origin + "/pair?code=leak") &&
                !ExternalPlaybackBridge.IsAllowedPairingUrl(origin + "/ack"), "unsafe pairing route");
            bridge.OnExternalConfigJson(@"{""deliveryId"":1,""error"":""invalid_link""}");
            Require(GameObject.Find("Pairing prompt/Pairing canvas/Message"), "missing invalid link feedback");

            int serial = 1;
            string expectedAvmOrigin = network.avmOrigin;
            var connProp = typeof(NetworkManager).GetProperty("Connections", BindingFlags.Instance | BindingFlags.NonPublic);
            var hasTokenMethod = connProp.PropertyType.GetMethod("HasTokenFor", BindingFlags.Instance | BindingFlags.NonPublic);
            foreach (string test in new[] { "reject", "partial", "change", "retry", "noavm", "reavm", "bad", "cookie" })
            {
                string code = "w1-" + test;
                bridge.OnExternalConfigJson(JsonConvert.SerializeObject(new { deliveryId = ++serial, url = origin + "/pair", code }));
                if (test is "reject" or "partial" or "change")
                {
                    yield return Until("pairing confirmation " + test, () => GameObject.Find("Pairing prompt/Pairing canvas/允许同步"), 6);
                    var targets = GameObject.Find("Pairing prompt/Pairing canvas/Targets").GetComponent<TMPro.TMP_Text>();
                    Require(targets.text.Contains(network.avmOrigin) && !targets.text.Contains("fixture-expired")
                        && !targets.text.Contains("loopback-fixture"), "missing destinations or exposed credentials");
                    bridge.OnPairingKey((serial - 1) + ":right");
                    if (test == "partial") bridge.OnPairingKey(serial + ":right");
                    if (test == "change") GameObject.Find("Pairing prompt/Pairing canvas/拒绝").GetComponent<Button>().onClick.Invoke();
                    else bridge.OnPairingKey(serial + ":select");
                }
                yield return Until("pairing receipt " + test, () => !(bool)busy.GetValue(bridge), 10);
                using var get = UnityWebRequest.Get(origin + "/__verification/pairing");
                var op = get.SendWebRequest();
                yield return Until("read pairing receipt", () => op.isDone);
                var receipt = JObject.Parse(get.downloadHandler.text)[code];
                string expected = test switch { "reject" or "change" => "rejected", "retry" or "noavm" or "reavm" => "applied", _ => "partial" };
                Require(receipt != null && (string)receipt["status"] == expected && (bool)receipt["ok"] == (expected == "applied")
                    && (int)receipt["protocol_version"] == 2 && (string)receipt["session_id"] == "session-" + code
                    && (string)receipt["desktop_id"] == "a7f8d2c6-2b73-45c1-bdea-43e63dba8481"
                    && (string)receipt["desktop_name"] == (test == "retry" ? "Renamed" : "Fixture")
                    && !receipt.ToString().Contains("fixture-expired") && !receipt.ToString().Contains("loopback-fixture"),
                    "invalid receipt " + test);
                void CheckItem(string name, bool requested, bool success)
                {
                    var item = receipt["results"][name];
                    Require((bool)item["requested"] == requested && (bool)item["saved"] == success && (bool)item["verified"] == success,
                        "incorrect " + name + " result for " + test);
                }
                CheckItem("avm", test != "cookie", test is "partial" or "retry" or "noavm" or "reavm");
                CheckItem("spatial", test is "reject" or "partial" or "change", test == "partial");
                CheckItem("bilibili", test is "partial" or "cookie", false);
                if (test == "noavm")
                {
                    var connStore = connProp.GetValue(network);
                    bool hasToken = (bool)hasTokenMethod.Invoke(connStore, new object[] { network.avmOrigin });
                    Require(!network.Catalog.Capabilities.AvmEnabled && !network.Catalog.Capabilities.CanShowAvmLibrary &&
                        network.Catalog.Capabilities.CanBrowsePcFolders &&
                        network.avmOrigin == expectedAvmOrigin && hasToken,
                        "w1-noavm Apply() must persist AvmEnabled=false while keeping avm_origin and avm_token");
                }
                if (test == "reavm")
                {
                    Require(network.Catalog.Capabilities.AvmEnabled && network.Catalog.Capabilities.CanShowAvmLibrary,
                        "w1-reavm Apply() did not restore AvmEnabled=true");
                }
            }
            yield return Until("pairing message dismissed", () => !GameObject.Find("Pairing prompt"), 6);
            Require(network.spatialOrigin == origin, "rejected origin change applied");
            checks["pairingV2"] = new { receipts = 8, defaultReject = true, changedOrigin = true, trustedRetry = true, avmEnabledRoundTrip = true };
        }

        public static void VerifyUiCaptureAlpha()
        {
            // Render the project's actual uGUI material onto transparent black, as the compositor capture does.
            var alphaMeasurements = new Dictionary<string, float[]>();
            var quad = new Mesh {
                vertices = new[] {new Vector3(-1,-1), new Vector3(-1,1), new Vector3(1,1), new Vector3(1,-1)},
                uv = new[] {Vector2.zero, Vector2.up, Vector2.one, Vector2.right}, triangles = new[] {0,1,2,2,3,0}
            };
            var rt = RenderTexture.GetTemporary(8,8,0,RenderTextureFormat.ARGB32,RenderTextureReadWrite.Linear);
            var previous = RenderTexture.active;
            var sample = new Texture2D(1,1,TextureFormat.RGBA32,false,true);
            try
            {
                foreach (string shader in new[] {Graphic.defaultGraphicMaterial.shader.name, "ABPlayer/UI/MyOculusCursorShader",
                    "ABPlayer/UI/MyOculusHandCursorShader", "ABPlayer/UI/CircleMask_Avatar", "ABPlayer/UI/RoundedFeatherRect", "ABPlayer/UI/UIMaskForScrollView", "ABPlayer/UI/ProgressGlassFrame"})
                {
                    var material = new Material(Shader.Find(shader));
                    Require(!ShaderUtil.ShaderHasError(material.shader), shader + " failed to compile");
                    if (shader == "ABPlayer/UI/ProgressGlassFrame")
                    {
                        material.SetVector("_PanelSize", new Vector4(8,8));
                        material.SetFloat("_GlowPadding",0); material.SetFloat("_PanelCornerRadiusPixels",0);
                        material.SetFloat("_PanelStrokeWidthPixels",8); material.SetFloat("_TrackLevel",1);
                        material.SetFloat("_Activity",0); material.SetFloat("_Complete",1); material.SetFloat("_RimShadow",0);
                    }
                    var values = new List<float>();
                    try
                    {
                        var props = new MaterialPropertyBlock();
                        props.SetVector("_ClipRect", new Vector4(-100,-100,100,100));
                        props.SetFloat("_RadialGradientScale",0);
                        props.SetColor("_OutlineColor",Color.clear);
                        foreach (float alpha in new[] {.25f, .5f, .75f})
                        {
                            var color = new Color(1,1,1,alpha);
                            quad.colors = new[] {color,color,color,color};
                            props.SetFloat("_Alpha",alpha);
                            using var cmd = new UnityEngine.Rendering.CommandBuffer();
                            cmd.SetRenderTarget(rt);
                            cmd.ClearRenderTarget(false,true,Color.clear);
                            cmd.SetViewProjectionMatrices(Matrix4x4.identity,Matrix4x4.identity);
                            cmd.DrawMesh(quad,Matrix4x4.identity,material,0,0,props);
                            Graphics.ExecuteCommandBuffer(cmd);
                            RenderTexture.active = rt;
                            sample.ReadPixels(new Rect(4,4,1,1),0,0);
                            sample.Apply();
                            float stored = sample.GetPixel(0,0).a;
                            Debug.Log($"[UI alpha] {shader} input {alpha:F3}, stored {stored:F3}");
                            values.Add(stored);
                            Require(Mathf.Abs(stored - alpha) < .015f, $"{shader} stored alpha {stored:F3} for input {alpha:F3}");
                        }
                        alphaMeasurements[shader] = values.ToArray();
                    }
                    finally { Object.DestroyImmediate(material); }
                }
                checks["uiCaptureAlpha"] = alphaMeasurements;
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(rt);
                Object.DestroyImmediate(sample);
                Object.DestroyImmediate(quad);
            }
        }

        static IEnumerator Until(string label, Func<bool> condition, float timeout = 10)
        {
            double end = Time.realtimeSinceStartupAsDouble + timeout;
            while (!condition())
            {
                if (Time.realtimeSinceStartupAsDouble > end) throw new TimeoutException(label + " | " + Find<MyVulkanSurfacePlugin>()?.PlaybackError);
                yield return null;
            }
        }

        static void Click(Button b)
        {
            Require(b && b.isActiveAndEnabled && b.IsInteractable(), "Button unavailable: " + (b ? b.name : "null"));
            var ev = new PointerEventData(EventSystem.current) { button = PointerEventData.InputButton.Left };
            ExecuteEvents.Execute(b.gameObject, ev, ExecuteEvents.pointerDownHandler);
            ExecuteEvents.Execute(b.gameObject, ev, ExecuteEvents.pointerUpHandler);
            ExecuteEvents.Execute(b.gameObject, ev, ExecuteEvents.pointerClickHandler);
        }

        static IEnumerator CheckScene() => CheckCatalogScene();

        static bool RelightedMaterialMatches(Texture t) =>
            Relighted.GetSpaitalVideoMaterial().mainTexture == t && Relighted.GetNearSampleBarTexture().material.GetTexture("_Tex") == t;

        static IEnumerator CheckLifecycleRegressions()
        {
            const BindingFlags fields = BindingFlags.Instance | BindingFlags.NonPublic;
            var card = GameObject.CreatePrimitive(PrimitiveType.Quad);
            var authoredScale = new Vector3(2,3,1);
            card.transform.localScale = authoredScale;
            var scale = card.AddComponent<ScaleAnimationComponent>();
            scale.ScaleDown(); // Before Start.
            var shared = card.AddComponent<SharedOVROverlayCanvas>();
            shared.sourceRenderers = new[] {card.GetComponent<Renderer>()};
            shared.textureResolution = new Vector2Int(64,64);
            typeof(SharedOVROverlayCanvas).GetField("previewCapture", fields).SetValue(shared, true);
            RenderTexture Texture() => (RenderTexture)typeof(SharedOVROverlayCanvas).GetField("texture",fields).GetValue(shared);
            var testHost = new GameObject("Verification probes");
            testHost.SetActive(false);
            var probe = testHost.AddComponent<XrReplay>();
            try
            {
                yield return Until("preview compositing layer", () => Texture());
                Require((card.transform.localScale - authoredScale*.95f).sqrMagnitude < .00001f, "scale press before Start");
                var rt = Texture();
                var mask = (Material)typeof(SharedOVROverlayCanvas).GetField("holeMaterial", fields).GetValue(shared);
                probe.CheckEdgeMask(mask);
                probe.CheckGlassShaders();
                scale.scaleDuration = 2;
                scale.ScaleUp();
                card.SetActive(false);
                Require(card.transform.localScale == authoredScale && rt == Texture() && rt.IsCreated(), "pooled scale or retained render texture");
                card.SetActive(true);
                yield return null;
                yield return null;
                Require(card.transform.localScale == authoredScale && rt == Texture(), "reactivated card continued old animation or reallocated capture");
                var panel = new GameObject("Demand redraw", typeof(RectTransform), typeof(Canvas)).GetComponent<Canvas>();
                panel.renderMode = RenderMode.WorldSpace;
                panel.transform.SetParent(card.transform, false);
                ((RectTransform)panel.transform).sizeDelta = new Vector2(.8f,.8f);
                var icon = new GameObject("Indicator", typeof(RectTransform), typeof(Image)).GetComponent<Image>();
                icon.transform.SetParent(panel.transform, false);
                icon.rectTransform.sizeDelta = new Vector2(.25f,.25f);
                shared.sourceCanvases = new[] {panel};
                var count = typeof(SharedOVROverlayCanvas).GetProperty("RenderCount", BindingFlags.Static | BindingFlags.NonPublic);
                long Renders() => (long)count.GetValue(null);
                void Draw() => shared.SendMessage("LateUpdate");
                Canvas.ForceUpdateCanvases();
                Draw();
                Draw();
                long idle = Renders();
                for (int i=0; i<16; ++i) Draw();
                Require(Renders()==idle, "static panel rendered without visual changes");
                icon.color = Color.red;
                Draw();
                Require(Renders()==idle+1, "colour did not invalidate panel");
                icon.rectTransform.anchoredPosition += Vector2.right * .05f;
                Draw();
                Require(Renders()==idle+2, "transform movement did not invalidate panel");
                checks["onDemandCanvas"] = new { idleRenders=0, changedRenders=Renders()-idle };
                Object.Destroy(card);
                yield return Until("compositor released on destroy", () => !rt);
            }
            finally { if (card) Object.Destroy(card); Object.Destroy(testHost); }
            checks["pooledCardAndOverlay"] = true;
            checks["maskAndGlassPixels"] = true;
            CheckRoomRelightContract();
            yield return CheckCameraTimeout();
#if UNITY_EDITOR_WIN
            yield return CheckHlsCache();
#endif
        }

        static void CheckRoomRelightContract()
        {
            const XrReplay.RoomExpectation auto = XrReplay.RoomExpectation.Auto;
            const XrReplay.RoomExpectation mesh = XrReplay.RoomExpectation.Mesh;
            const XrReplay.RoomExpectation noRoom = XrReplay.RoomExpectation.NoRoom;
            int cases = 0;
            void Check(bool accepts, XrReplay.RoomExpectation expected, string status, bool active = false,
                bool loaded = false, bool permission = true, bool editor = false, bool immersive = true)
            {
                Require(XrReplay.RoomStateMatches(expected, editor, permission, loaded, immersive, active, status) == accepts,
                    $"MRUK regression: {expected}, {status}, active={active}, loaded={loaded}, permission={permission}, editor={editor}, immersive={immersive}");
                cases++;
            }
            Check(true, auto, "fallback:editor", permission: false, editor: true);
            Check(false, auto, "fallback:editor");
            Check(false, mesh, "fallback:editor", permission: false, editor: true);
            Check(false, noRoom, "fallback:editor", permission: false, editor: true);
            Check(true, auto, "active:RoomShell(3)", active: true, loaded: true);
            Check(true, mesh, "active:GLOBAL_MESH(1)", active: true, loaded: true);
            Check(false, auto, "active:RoomShell(3)", loaded: true);
            Check(false, auto, "fallback:zero_meshes", loaded: true);
            Check(false, mesh, "fallback:zero_meshes", loaded: true);
            Check(false, mesh, "fallback:NoRoomsFound");
            Check(true, noRoom, "fallback:NoRoomsFound");
            Check(false, noRoom, "fallback:NoRoomsFound", loaded: true);
            Check(false, noRoom, "fallback:zero_meshes");
            Check(false, noRoom, "fallback:permission_denied", permission: false);
            Check(true, auto, "fallback:permission_denied", permission: false);
            Check(false, auto, "fallback:exception:InvalidOperationException", editor: true);
            Check(false, auto, "fallback:exception", immersive: false);
            Check(false, auto, "fallback:exception:test", active: true, loaded: true);
            checks["roomRelightContract"] = cases;
        }

        static IEnumerator CheckCameraTimeout()
        {
            var template = Find<PassthroughFrostedPanel>();
            var host = new GameObject("Frosted fallback verification");
            host.SetActive(false);
            var canvas = new GameObject("Canvas",typeof(RectTransform),typeof(Canvas));
            canvas.transform.SetParent(host.transform,false);
            var image = new GameObject("Background",typeof(RectTransform),typeof(Image)).GetComponent<Image>();
            image.transform.SetParent(canvas.transform,false);
            var panel = host.AddComponent<PassthroughFrostedPanel>();
            panel.frostedMaterialTemplate = template.frostedMaterialTemplate;
            host.SetActive(true);
            try
            {
                yield return Until("immediate glass tint fallback without a camera frame", () => image.enabled &&
                    image.material && image.material.shader == template.frostedMaterialTemplate.shader &&
                    !canvas.transform.Find("Classic background transition"), 2);
                Require(image.material.GetFloat("_HasWindowHistory") == 0 && !panel.HasLiveCameraFeed &&
                    image.material.HasProperty("_FallbackColor") && image.material.GetColor("_FallbackColor").a >= 0.85f,
                    "frosted panel must stay on opaque dark glass fallback when no camera frame is available");
                var glassMat = image.material;
                host.SetActive(false);
                Require(image.material == image.defaultMaterial, "disabling frosted panel must restore original material");
                yield return null;
                Require(!glassMat, "disabling frosted panel must destroy its runtime glass material");
                host.SetActive(true);
                yield return Until("re-enabling frosted panel rebinds glass material", () =>
                    image.material && image.material.shader == template.frostedMaterialTemplate.shader &&
                    image.material.GetFloat("_HasWindowHistory") == 0, 2);
                checks["frostedFallbackLifecycle"] = new { hasWindowHistory = 0, liveFeed = panel.HasLiveCameraFeed, cleanRebind = true };
            }
            finally { Object.Destroy(host); }
        }

#if UNITY_EDITOR_WIN
        static IEnumerator CheckHlsCache()
        {
            string root = Directory.CreateDirectory(Path.Combine(StaticVerifierAndApkBuilder.VerificationDir, "cache-" + Guid.NewGuid().ToString("N"))).FullName;
            var type = typeof(MyVulkanSurfacePlugin).Assembly.GetType("ABPlayer.DesktopHls",true);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            IDisposable Open()
            {
                var cache = (IDisposable)Activator.CreateInstance(type,flags,null,new object[]{"file:///fixture.m3u8",null,null,null,null,null},null);
                type.GetMethod("OpenCache",flags).Invoke(cache,new object[]{root});
                return cache;
            }
            string DirectoryOf(IDisposable cache) => (string)type.GetField("directory",flags).GetValue(cache);
            using (var first = Open())
            {
                string active = DirectoryOf(first);
                string orphan = Path.Combine(root,Guid.NewGuid().ToString("N"));
                File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(orphan,"1")).FullName,"partial.ts"),"fixture");
                File.WriteAllText(Path.Combine(orphan,"partial.mp4"),"fixture");
                using (var second = Open())
                {
                    Require(!Directory.Exists(orphan) && File.Exists(Path.Combine(active,".lease")), "orphan cleanup damaged a live session or skipped the orphan");
                    string dir = DirectoryOf(second);
                    string file = Path.Combine(Directory.CreateDirectory(Path.Combine(dir,"1")).FullName,"video.mp4");
                    using (File.Open(file,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None))
                    {
                        second.Dispose();
                        Require(File.Exists(Path.Combine(dir,".lease")), "lease removed before Windows released media");
                    }
                    yield return Until("media before lease cleanup", () => !Directory.Exists(dir));
                }
            }
            Require(Directory.GetFileSystemEntries(root).Length == 0, "HLS session left files behind");
            checks["hlsCacheOwnership"] = true;
        }
#endif

        static void CheckStereoSeams()
        {
            var mat = new Material(Shader.Find("Hidden/ABPlayer/VerifyStereoSampling"));
            var source = new Texture2D(8,8,TextureFormat.RGBA32,false,true) {filterMode = FilterMode.Bilinear};
            var rt = RenderTexture.GetTemporary(2,1,0,RenderTextureFormat.ARGB32,RenderTextureReadWrite.Linear);
            var pixels = new Texture2D(2,1,TextureFormat.RGBA32,false,true);
            var previous = RenderTexture.active;
            try
            {
                mat.SetFloat("_ProbeSeam",1);
                foreach (int layout in new[] {1,2})
                {
                    for (int y = 0; y < 8; y++) for (int x = 0; x < 8; x++)
                        source.SetPixel(x,y,(layout == 1 ? x < 4 : y >= 4) ? Color.red : Color.blue);
                    source.Apply();
                    mat.SetFloat("_Layout",layout);
                    Graphics.Blit(source,rt,mat);
                    RenderTexture.active = rt;
                    pixels.ReadPixels(new Rect(0,0,2,1),0,0);
                    pixels.Apply();
                    var left = pixels.GetPixel(0,0); var right = pixels.GetPixel(1,0);
                    Require(left.r > .98f && left.b < .02f && right.b > .98f && right.r < .02f, "stereo seam mixes eyes, layout " + layout);
                }
                checks["stereoSeams"] = new[] {"SBS","TB"};
            }
            finally { RenderTexture.active = previous; RenderTexture.ReleaseTemporary(rt); Object.Destroy(mat); Object.Destroy(source); Object.Destroy(pixels); }
        }

        static void CheckVisibleDiscovery(CatalogHomeView home)
        {
            var camera = Camera.main;
            Require(camera && camera.name == "CenterEyeAnchor", "active center-eye camera");
            var panel = Find<SharedPanelTransitionManager>().panels.First(p => p.viewType == ViewModel.PlayerViewType.Search).panel;
            Require(panel.activeInHierarchy && home.Grid.transform.IsChildOf(panel.transform), "active discovery panel");
            var before = camera.targetTexture;
            var active = RenderTexture.active;
            var rt = RenderTexture.GetTemporary(1280, 720, 24, RenderTextureFormat.ARGB32);
            var read = new Texture2D(rt.width, rt.height, TextureFormat.RGBA32, false);
            Color32[] Render()
            {
                Canvas.ForceUpdateCanvases();
                camera.Render();
                RenderTexture.active = rt;
                read.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
                read.Apply();
                return read.GetPixels32();
            }
            try
            {
                camera.targetTexture = rt;
                var visible = Render();
                var discoveryPng = read.EncodeToPNG();
                File.WriteAllBytes(Path.Combine(StaticVerifierAndApkBuilder.VerificationDir, "discovery-camera.png"), discoveryPng);
                var cell = (RectTransform)home.Grid.m_Content.GetChild(0);
                var corners = new Vector3[4]; cell.GetWorldCorners(corners);
                string geometry = "camera=" + camera.transform.position + " forward=" + camera.transform.forward +
                    " mask=" + camera.cullingMask.ToString("X") + " card=" + string.Join(",", corners.Select(c => camera.WorldToViewportPoint(c).ToString("F3"))) +
                    " parents=" + string.Join(",", cell.GetComponentsInParent<Canvas>(true).Select(c => c.name + "/" + c.renderMode + "/" + c.enabled + "/" + c.gameObject.layer));
                panel.SetActive(false);
                var hidden = Render();
                int changed = 0;
                for (int i = 0; i < visible.Length; i++)
                    if (Math.Abs(visible[i].r - hidden[i].r) + Math.Abs(visible[i].g - hidden[i].g) + Math.Abs(visible[i].b - hidden[i].b) > 24) changed++;
                Require(changed > 100, "discover grid not visibly rendered by the Game camera (" + changed + " changed pixels) " + geometry);
                File.WriteAllBytes(Path.Combine(StaticVerifierAndApkBuilder.VerificationDir, "EditorPlayPreview_Discovery.png"), discoveryPng);
                checks["gameCamera"] = new { camera = camera.name, width = rt.width, height = rt.height, discoveryPixels = changed };
            }
            finally
            {
                panel.SetActive(true);
                camera.targetTexture = before; RenderTexture.active = active;
                RenderTexture.ReleaseTemporary(rt); Object.Destroy(read);
            }
        }

        static void CheckStereo(Texture source, string label, bool redBlue)
        {
            // Test exactly the eye sampling function included by all three playback materials.
            var shader = Shader.Find("Hidden/ABPlayer/VerifyStereoSampling");
            Require(shader && shader.isSupported, "GPU stereo verification shader unavailable");
            var material = new Material(shader);
            var rt = RenderTexture.GetTemporary(4, 2, 0, RenderTextureFormat.ARGB32);
            var pixels = new Texture2D(4, 2, TextureFormat.RGB24, false);
            var previous = RenderTexture.active;
            try
            {
                material.SetFloat("_Layout", 1);
                Graphics.Blit(source, rt, material);
                RenderTexture.active = rt; pixels.ReadPixels(new Rect(0,0,4,2),0,0); pixels.Apply();
                var left = pixels.GetPixel(0,1);
                var right = pixels.GetPixel(3,1);
                bool valid = redBlue ? left.r > left.b + 0.3f && right.b > right.r + 0.3f :
                    left.g > left.r + 0.12f && right.r > right.b + 0.3f && right.g > right.b + 0.3f;
                Require(valid, label + ": unexpected decoded eye pixels " + ColorUtility.ToHtmlStringRGB(left) + "/" + ColorUtility.ToHtmlStringRGB(right));
                checks[label] = new { left = ColorUtility.ToHtmlStringRGB(left), right = ColorUtility.ToHtmlStringRGB(right) };
            }
            finally
            {
                RenderTexture.active = previous; RenderTexture.ReleaseTemporary(rt); Object.Destroy(material); Object.Destroy(pixels);
            }
        }

        static IEnumerator CheckHandles()
        {
            var position = Find<PositionController>();
            var corners = Object.FindObjectsByType<SizeController>(FindObjectsInactive.Include, FindObjectsSortMode.None);
            Require(corners.Length == 2, "resize corners");
            var root = position.UIParent;
            var eye = position.CenterEye;
            var glow = Relighted.GetGlowingMesh().GetComponent<Renderer>().sharedMaterial;
            Require(glow && !EditorUtility.IsPersistent(glow) && glow == Relighted.GetSptialVideoGlowingMaterial(),
                "The glow renderer and shader writers must share a runtime material instance");
            var glowScales = new List<float>();
            Require(Camera.main && Camera.main.transform == eye, "SDK main camera differs from the panel's tracking eye");
            Find<PlaceOnStart>().RepositionPanel();
            var home = root.position; var initialScale = root.localScale; var rotation = root.rotation;
            float defaultDistance = ABPlayer.Interaction.ScreenSpatialLimits.DefaultDistance;
            float expectedScale = ABPlayer.Interaction.ScreenSpatialLimits.ScaleAtDistance(
                defaultDistance, ABPlayer.Interaction.ScreenSpatialLimits.DefaultScaleFraction);
            Require(Vector3.Distance(home, ABPlayer.Interaction.ScreenSpatialLimits.ComputePlacementPosition(eye)) < .001f &&
                Mathf.Abs(defaultDistance - 1.15f) < .001f &&
                Mathf.Abs(expectedScale - ABPlayer.Interaction.ScreenSpatialLimits.DefaultScale) < .0001f &&
                Mathf.Abs(initialScale.x - expectedScale) < .0001f, "default panel pose and scale");
            // Verify both upward and downward head pitch clamping keep placement comfortably level.
            var savedEyeRot = eye.rotation;
            try
            {
                eye.rotation = Quaternion.Euler(-35f, 0f, 0f);
                var pitchedUp = ABPlayer.Interaction.ScreenSpatialLimits.ComputePlacementPosition(eye);
                float maxAllowedY = eye.position.y + Mathf.Sin(ABPlayer.Interaction.ScreenSpatialLimits.MaxPlacementUpPitchDegrees * Mathf.Deg2Rad) * defaultDistance
                    - ABPlayer.Interaction.ScreenSpatialLimits.DefaultVerticalDrop + 0.002f;
                Require(pitchedUp.y <= maxAllowedY, $"upward head pitch was not clamped ({pitchedUp.y:F3} > {maxAllowedY:F3})");

                eye.rotation = Quaternion.Euler(30f, 0f, 0f);
                var pitchedDown = ABPlayer.Interaction.ScreenSpatialLimits.ComputePlacementPosition(eye);
                float minAllowedY = eye.position.y - Mathf.Sin(ABPlayer.Interaction.ScreenSpatialLimits.MaxPlacementDownPitchDegrees * Mathf.Deg2Rad) * defaultDistance
                    - ABPlayer.Interaction.ScreenSpatialLimits.DefaultVerticalDrop - 0.002f;
                Require(pitchedDown.y >= minAllowedY, $"downward head pitch was not clamped ({pitchedDown.y:F3} < {minAllowedY:F3})");
            }
            finally { eye.rotation = savedEyeRot; }
            var rayHost = new GameObject("Validation Pointer");
            var ray = rayHost.AddComponent<RayInteractor>();
            ray.InjectRayOrigin(rayHost.transform);
            var updateRay = typeof(RayInteractor).GetMethod("DoPreprocess", BindingFlags.Instance | BindingFlags.NonPublic);
            void Aim(Vector3 target) { rayHost.transform.rotation = Quaternion.LookRotation(target - rayHost.transform.position); updateRay.Invoke(ray, null); }
            var updateSize = typeof(SizeController).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic);
            var updatePosition = typeof(PositionController).GetMethod("Update", BindingFlags.Instance | BindingFlags.NonPublic);
            try
            {
                // Check the distance and damped-perspective scaling across near, mid, and far ranges.
                root.position = eye.position + eye.forward * 2f;
                root.localScale = Vector3.one * 1.17f;
                float baseFraction = ABPlayer.Interaction.ScreenSpatialLimits.ScaleFraction(2f, 1.17f);
                foreach (var (requested, distance) in new[] { (.1f, .5f), (12f, 12f), (120f, 96f), (2f, 2f) })
                {
                    position.SetTargetDistanceWithTransition(requested, .1f);
                    float expectedScaleAtDist = ABPlayer.Interaction.ScreenSpatialLimits.ScaleAtDistance(distance, baseFraction);
                    Require(Mathf.Abs(Vector3.Distance(eye.position, root.position) - distance) < .001f &&
                        Mathf.Abs(root.localScale.x - expectedScaleAtDist) < .001f, "Panel distance and size at " + distance + " m");
                    Relighted.GetSyncShaderVariable().Sync();
                    float glowScale = glow.GetFloat("_UIParentSize");
                    Require(Mathf.Approximately(glowScale, root.localScale.x), "Glow material did not follow the panel scale at " + distance + " m");
                    glowScales.Add(glowScale);
                }
                // Verify near-compact default has comfortable shrink room below 0.58x and an upper cap.
                ABPlayer.Interaction.ScreenSpatialLimits.GetScaleRangeForDistance(defaultDistance, out float defaultMin, out _);
                float defaultMax = ABPlayer.Interaction.ScreenSpatialLimits.MaxScaleForDistance(defaultDistance);
                Require(defaultMin < ABPlayer.Interaction.ScreenSpatialLimits.DefaultScale - 0.14f && defaultMax > 3.5f && defaultMax < 5.0f,
                    $"unexpected near-compact scale bounds at {defaultDistance:F2}m: min={defaultMin:F3}, max={defaultMax:F3}");
                root.SetPositionAndRotation(home, rotation);
                root.localScale = initialScale;
                rayHost.transform.position = eye.position;
                Aim(root.position);
                position.StartAdjustingPositionMultiTouch(rayHost.transform);
                Require(ABPlayer.Interaction.CommonData.IsPanelGrabActive, "grab owner");
                rayHost.transform.position -= rayHost.transform.forward * .4f;
                for (int i = 0; i < 120; i++) updatePosition.Invoke(position, null);
                float draggedDistance = Vector3.Distance(eye.position, root.position);
                float draggedScale = root.localScale.x;
                position.StopAdjustingPosition();
                Require(draggedDistance < Vector3.Distance(eye.position, home) - .1f && draggedScale < initialScale.x - .04f &&
                    Mathf.Abs(root.localScale.x - draggedScale) < .001f,
                    $"nearer panel shrinks and keeps its size on release (distance {draggedDistance:F3}, held {draggedScale:F3}, released {root.localScale.x:F3})");
                rayHost.transform.position = eye.position;
                foreach (var corner in corners)
                {
                    var surface = corner.sizeControllerInteractable.GetComponent<RayInteractable>();
                    Aim(corner.transform.position);
                    surface.AddSelectingInteractor(ray);
                    corner.StartAdjustingSizeRayInteractor();
                    Require(ABPlayer.Interaction.CommonData.TryGetPanelRay(corner, out _), "selected corner owns ray");
                    var other = corners.First(c => c != corner);
                    other.StartAdjustingSizeRayInteractor();
                    Require(!ABPlayer.Interaction.CommonData.TryGetPanelRay(other, out _), "second corner stole grab");
                    var before = root.localScale;
                    var beforePosition = root.position;
                    Aim(corner.transform.position + Vector3.right * 0.3f + Vector3.down * 0.12f);
                    updateSize.Invoke(corner,null);
                    surface.RemoveSelectingInteractor(ray);
                    corner.StopAdjustingSize();
                    Require((root.localScale-before).sqrMagnitude > 0.000000001f, "corner scale delta");
                    Require((root.position-beforePosition).sqrMagnitude < 1e-8f, "corner resize moved the screen");
                }
                var right = corners.Single(c => c.horizontalSide == SizeController.HorizontalSide.Right);
                var rightSurface = right.sizeControllerInteractable.GetComponent<RayInteractable>();
                Aim(right.transform.position);
                rightSurface.AddSelectingInteractor(ray);
                right.StartAdjustingSizeRayInteractor();
                rayHost.transform.position += (root.right - root.up).normalized * 2f;
                updateRay.Invoke(ray, null);
                updateSize.Invoke(right, null);
                float enlarged = root.localScale.x;
                float startDistance = Vector3.Distance(eye.position, root.position);
                ABPlayer.Interaction.ScreenSpatialLimits.GetScaleRangeForDistance(startDistance, out _, out float referenceScale);
                right.StopAdjustingSize();
                rightSurface.RemoveSelectingInteractor(ray);
                rayHost.SetActive(false);
                float limit = ABPlayer.Interaction.ScreenSpatialLimits.MaxScaleForDistance(startDistance);
                float settled = Mathf.Min(enlarged, limit);
                Require(settled > referenceScale * 1.5f,
                    $"corner did not enlarge the screen (held={enlarged}, limit={limit}, reference={referenceScale}, distance={startDistance})");
                yield return Until("oversized corner rebounds to its angular limit", () =>
                    Mathf.Abs(root.localScale.x - settled) < .001f, 2);
                position.SetTargetDistanceWithTransition(5f, .1f);
                Require(root.localScale.x > settled, "pushing out did not grow the enlarged panel");
                position.SetTargetDistanceWithTransition(startDistance, .1f);
                Require(Mathf.Abs(root.localScale.x - settled) < .002f, "dragging capped the enlarged panel");
            }
            finally
            {
                position.StopAdjustingPosition(); foreach (var c in corners) c.StopAdjustingSize();
                root.SetPositionAndRotation(home,rotation); root.localScale=initialScale; Object.DestroyImmediate(rayHost);
            }
            checks["handles"] = new { drag = true, selectedCorners = corners.Length, exclusive = true, input = "Unity SDK selecting interactor" };
            checks["glowMaterialPanelScales"] = glowScales;
            yield break;
        }

        static void CheckWorldLockedPlacement()
        {
            var placement = Find<PlaceOnStart>();
            var panel = placement.panel;
            var savedPose = new Pose(panel.position, panel.rotation);
            var savedScale = panel.localScale;
            try
            {
                Require(panel.parent == null && !panel.IsChildOf(Find<OVRCameraRig>().transform),
                    "UIParent must stay an unparented world-space root");
                placement.SendMessage("LateUpdate");

                // Custom panel pose must stay fixed across normal frames; only explicit recenter moves it back.
                var customPose = placement.CenterEye.position + placement.CenterEye.forward * .8f;
                panel.position = customPose;
                placement.SendMessage("LateUpdate");
                Require(Vector3.Distance(panel.position, customPose) < .001f,
                    "placed panel drifted away from its user-positioned pose");

                placement.SendMessage("RecenterPoseEventHandler");
                placement.SendMessage("LateUpdate");
                var expected = ABPlayer.Interaction.ScreenSpatialLimits.ComputePlacementPosition(placement.CenterEye);
                Require(panel.parent == null && Vector3.Distance(panel.position, expected) < .001f,
                    "explicit recenter did not place the world-rooted panel at default distance");
                checks["worldLockedPlacement"] = new { zeroParent = true, defaultDistance = ABPlayer.Interaction.ScreenSpatialLimits.DefaultDistance, explicitRecenter = true };
            }
            finally
            {
                panel.SetPositionAndRotation(savedPose.position, savedPose.rotation);
                panel.localScale = savedScale;
            }
        }

        static void CheckFlatSeekRail(VideoProgressController bar)
        {
            var shared = Find<PositionController>().UIParent.GetComponent<SharedOVROverlayCanvas>();
            const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
            var type = shared.GetType();
            var preview = type.GetField("previewCapture", flags);
            var originalPreview = preview.GetValue(shared);
            var originalActive = RenderTexture.active;
            float value = bar.videoProgressSlider.value;
            var pixel = new Texture2D(1, 1, TextureFormat.RGBA32, false);
            void Draw()
            {
                Canvas.ForceUpdateCanvases();
                shared.SendMessage("LateUpdate");
            }
            Color32 Sample(float fraction)
            {
                var camera = (Camera)type.GetProperty("CaptureCamera", flags).GetValue(shared);
                var rt = (RenderTexture)type.GetProperty("CapturedUI", flags).GetValue(shared);
                var rect = bar.BackgroundImage.rectTransform;
                var uv = camera.WorldToViewportPoint(rect.TransformPoint(Rect.NormalizedToPoint(rect.rect, new Vector2(fraction, .5f))));
                Require(uv.x > 0 && uv.x < 1 && uv.y > 0 && uv.y < 1, "flat progress outside shared UI");
                RenderTexture.active = rt;
                pixel.ReadPixels(new Rect(Mathf.Floor(uv.x * rt.width), Mathf.Floor(uv.y * rt.height), 1, 1), 0, 0);
                return pixel.GetPixels32()[0];
            }
            try
            {
                Require(bar.BackgroundImage.isActiveAndEnabled && bar.FillImage.isActiveAndEnabled, "flat seek rail is hidden");
                preview.SetValue(shared, true);
                bar.OnSliderUnhover();
                bar.videoProgressSlider.SetValueWithoutNotify(0);
                Draw();
                var idle = Sample(.25f);
                bar.BackgroundImage.enabled = false;
                Draw();
                var hidden = Sample(.25f);
                bar.BackgroundImage.enabled = true;
                bar.videoProgressSlider.SetValueWithoutNotify(.5f);
                Draw();
                var fill = Sample(.25f);
                var rest = Sample(.75f);
                Require(idle.a - hidden.a >= 45 && fill.r - rest.r >= 35,
                    $"flat seek rail readback: idle {idle}, hidden {hidden}, fill {fill}, rest {rest}");
                checks["flatSeekRail"] = new { idleAlpha = idle.a, hiddenAlpha = hidden.a, fillRed = fill.r, remainingRed = rest.r };
            }
            finally
            {
                bar.BackgroundImage.enabled = true;
                bar.videoProgressSlider.SetValueWithoutNotify(value);
                RenderTexture.active = originalActive;
                preview.SetValue(shared, originalPreview);
                shared.SendMessage("LateUpdate");
                Object.DestroyImmediate(pixel);
            }
        }

        static void CheckLibraryCursorPixels()
        {
            var cursorRenderer = Find<CursorUnderlayRenderer>();
            var cursors = cursorRenderer.cursors;
            const BindingFlags internalInstance = BindingFlags.Instance | BindingFlags.NonPublic;
            Require((bool)cursorRenderer.GetType().GetProperty("PanelDrawsCursorInEye", internalInstance).GetValue(cursorRenderer),
                "discovery still allocates a compositor layer per menu cursor");
            var canvas = Find<PositionController>().UIParent.GetComponent<SharedOVROverlayCanvas>();
            var mask = (Material)canvas.GetType().GetProperty("SurfaceMaterial", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(canvas);
            var surface = GameObject.CreatePrimitive(PrimitiveType.Quad);
            var cursor = GameObject.CreatePrimitive(PrimitiveType.Quad);
            var camera = new GameObject("Library cursor readback").AddComponent<Camera>();
            var rt = RenderTexture.GetTemporary(96, 64, 24);
            var pixels = new Texture2D(rt.width, rt.height, TextureFormat.RGBA32, false);
            var previous = RenderTexture.active;
            var maskCopy = new Material(mask) { mainTexture = Texture2D.whiteTexture };
            Color32[] Sample()
            {
                camera.Render();
                RenderTexture.active = rt;
                pixels.ReadPixels(new Rect(0, 0, rt.width, rt.height), 0, 0);
                return pixels.GetPixels32();
            }
            try
            {
                camera.enabled = false;
                camera.stereoTargetEye = StereoTargetEyeMask.None;
                camera.targetTexture = rt;
                camera.orthographic = true;
                camera.orthographicSize = 1f;
                camera.clearFlags = CameraClearFlags.SolidColor;
                camera.backgroundColor = Color.white;
                camera.transform.position = new Vector3(100f, 100f, 100f);
                camera.cullingMask = 1 << 31;
                surface.layer = cursor.layer = 31;
                surface.transform.position = camera.transform.position + Vector3.forward * 2f;
                surface.transform.localScale = new Vector3(3.1f, 2.1f, 1f);
                surface.GetComponent<Renderer>().sharedMaterial = maskCopy;
                cursor.transform.localScale = Vector3.one * .4f;
                var renderer = cursor.GetComponent<Renderer>();
                renderer.enabled = false;
                var background = Sample();
                Require(background.All(p => p.a < 3), "opaque panel mask did not open the eye projection");
                renderer.enabled = true;
                var materials = cursors.Select(c => c.anchor.sharedMaterial).Distinct().ToArray();
                Require(materials.Length == 2, "missing controller or hand cursor material");
                foreach (var material in materials)
                {
                    renderer.sharedMaterial = material;
                    foreach (float x in new[] { .15f, .75f })
                    {
                        cursor.transform.position = surface.transform.position + Vector3.right * x - Vector3.forward * .02f;
                        var frame = Sample();
                        int visible = frame.Count(p => p.a > 32);
                        Require(visible > 4 && visible < 225, "cursor is missing or changes pixels outside its footprint");
                        int cx = Mathf.RoundToInt(camera.WorldToViewportPoint(cursor.transform.position).x * rt.width);
                        for (int y = 0; y < rt.height; y++)
                            for (int ix = 0; ix < rt.width; ix++)
                                if (Mathf.Abs(ix - cx) > 8 || Mathf.Abs(y - rt.height / 2) > 8)
                                    Require(frame[y * rt.width + ix].Equals(background[y * rt.width + ix]), "cursor changed the surrounding panel");
                    }
                }
                checks["libraryCursor"] = new { materials = materials.Length, positions = 2, stableOutsideCursor = true };
            }
            finally
            {
                camera.targetTexture = null;
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(rt);
                Object.DestroyImmediate(maskCopy);
                Object.DestroyImmediate(pixels);
                Object.DestroyImmediate(surface);
                Object.DestroyImmediate(cursor);
                Object.DestroyImmediate(camera.gameObject);
            }
        }

        static void CheckClosePanelText(TMPro.TMP_Text title)
        {
            var panel = Find<PositionController>().UIParent;
            var canvas = panel.GetComponent<SharedOVROverlayCanvas>();
            const BindingFlags fields = BindingFlags.NonPublic | BindingFlags.Instance;
            var type = canvas.GetType();
            var viewer = type.GetField("viewer", fields);
            var preview = type.GetField("previewCapture", fields);
            var originalViewer = viewer.GetValue(canvas);
            var originalPreview = preview.GetValue(canvas);
            var testEye = new GameObject("Panel sampling eye").AddComponent<Camera>();
            testEye.enabled = false;
            testEye.stereoTargetEye = StereoTargetEyeMask.None;
            testEye.fieldOfView = 80f;
            testEye.nearClipPlane = .02f;
            testEye.cullingMask = ((Camera)originalViewer).cullingMask;
            testEye.clearFlags = CameraClearFlags.SolidColor;
            testEye.backgroundColor = Color.clear;
            var eyeTarget = RenderTexture.GetTemporary(1024, 1024, 24, RenderTextureFormat.ARGB32);
            testEye.targetTexture = eyeTarget;
            var oldTarget = RenderTexture.active;
            try
            {
                viewer.SetValue(canvas, testEye);
                preview.SetValue(canvas, true);
                Canvas.ForceUpdateCanvases();
                title.ForceMeshUpdate();
                var glyph = title.textInfo.characterInfo.First(c => c.isVisible);
                Vector3 left = title.transform.TransformPoint(glyph.bottomLeft);
                Vector3 right = title.transform.TransformPoint(glyph.topRight);
                var midpoint = (left + right) * .5f;
                var initial = new Pose(panel.position, panel.rotation);
                (int width, int contrast, RenderTexture texture, Color32[] pixels) Read(float distance, float side = 0f, float yaw = 0f, bool eyePixels = false)
                {
                    testEye.transform.SetPositionAndRotation(midpoint - panel.forward * distance + panel.right * side,
                        panel.rotation * Quaternion.Euler(0f, yaw + (distance < 0f ? 180f : 0f), 0f));
                    canvas.SendMessage("LateUpdate");
                    var capture = (Camera)type.GetProperty("CaptureCamera", fields).GetValue(canvas);
                    var rt = (RenderTexture)type.GetProperty("CapturedUI", fields).GetValue(canvas);
                    if (eyePixels)
                    {
                        Require((bool)type.GetProperty("DrawsInWorld", fields).GetValue(canvas), "library left the world-space canvas");
                        testEye.Render();
                        capture = testEye;
                        rt = eyeTarget;
                    }
                    var a = capture.WorldToViewportPoint(left);
                    var b = capture.WorldToViewportPoint(right);
                    int x = Mathf.FloorToInt(Mathf.Min(a.x, b.x) * rt.width), y = Mathf.FloorToInt(Mathf.Min(a.y, b.y) * rt.height);
                    int w = Mathf.CeilToInt(Mathf.Max(a.x, b.x) * rt.width) - x, h = Mathf.CeilToInt(Mathf.Max(a.y, b.y) * rt.height) - y;
                    Require(x >= 0 && y >= 0 && w > 1 && h > 1 && x+w <= rt.width && y+h <= rt.height, "title glyph outside capture");
                    var pixels = new Texture2D(w, h, TextureFormat.RGBA32, false);
                    try
                    {
                        RenderTexture.active = rt;
                        pixels.ReadPixels(new Rect(x, y, w, h), 0, 0);
                        var colors = pixels.GetPixels32();
                        int contrast = colors.Max(c => (int)c.r) - colors.Min(c => (int)c.r);
                        return (w, contrast, rt, colors);
                    }
                    finally { Object.DestroyImmediate(pixels); }
                }
                var far = Read(2f);
                var cover = title.GetComponentInParent<CatalogCard>().Cover;
                Color32[] ReadCoverCenter()
                {
                    var camera = (Camera)type.GetProperty("CaptureCamera", fields).GetValue(canvas);
                    var rect = cover.rectTransform;
                    var uv = camera.WorldToViewportPoint(rect.TransformPoint(rect.rect.center));
                    var patch = new Texture2D(24, 24, TextureFormat.RGBA32, false);
                    try
                    {
                        RenderTexture.active = far.texture;
                        patch.ReadPixels(new Rect(Mathf.Floor(uv.x * far.texture.width) - 12,
                            Mathf.Floor(uv.y * far.texture.height) - 12, 24, 24), 0, 0);
                        return patch.GetPixels32();
                    }
                    finally { Object.DestroyImmediate(patch); }
                }
                var posterPixels = ReadCoverCenter();
                Require(posterPixels.Any(c => c.a > 200 && c.r != c.b), "AVM poster sample is empty or a placeholder");
                var overlay = (OVROverlay)type.GetProperty("Overlay", fields).GetValue(canvas);
                var quadPose = new Pose(overlay.transform.position, overlay.transform.rotation);
                var quadSize = overlay.transform.lossyScale;
                Require(overlay.transform.IsChildOf(panel), "submitted layer is outside the panel hierarchy");
                var panelScale = panel.localScale;
                try
                {
                    testEye.transform.SetPositionAndRotation(panel.position - panel.forward * 2f, panel.rotation);
                    panel.localScale = panelScale * 6f;
                    canvas.SendMessage("LateUpdate");
                    Require((bool)type.GetProperty("DrawsInWorld", fields).GetValue(canvas) && overlay.hidden,
                        "resizing the library switched its stereo presentation");
                }
                finally { panel.localScale = panelScale; }
                int sampledPoses = 0;
                foreach (var (side, yaw) in new[] { (-.25f, -30f), (-.1f, -12f), (.1f, 12f), (.25f, 30f), (0f, 0f) })
                {
                    var moved = Read(1.65f, side, yaw);
                    Require(moved.texture == far.texture && far.pixels.SequenceEqual(moved.pixels) && posterPixels.SequenceEqual(ReadCoverCenter()) &&
                        Vector3.Distance(quadPose.position, overlay.transform.position) < .00001f &&
                        Quaternion.Angle(quadPose.rotation, overlay.transform.rotation) < .01f &&
                        Vector3.Distance(quadSize, overlay.transform.lossyScale) < .00001f,
                        "head movement changed the world quad or the cached AVM title pixels");
                    sampledPoses++;
                }
                var farEye = Read(2f, eyePixels: true);
                var near = Read(.2f, eyePixels: true);
                var close = Read(.08f, eyePixels: true);
                var behind = Read(-.3f, eyePixels: true);
                Require(near.texture == farEye.texture && close.width > near.width && near.width >= farEye.width * 3 &&
                    near.contrast > 25 && close.contrast > 25 && behind.contrast > 25 && far.contrast > 25,
                    $"world-canvas glyph contrast at 20 cm, 8 cm and behind: {near.contrast}, {close.contrast}, {behind.contrast}");
                int inkPixels;
                title.enabled = false;
                try
                {
                    var noText = Read(.2f, eyePixels: true);
                    inkPixels = near.pixels.Zip(noText.pixels, (a, b) => Math.Abs(a.r - b.r)).Count(delta => delta > 24);
                    Require(inkPixels > 8, "the close-range eye pass did not render the title itself");
                }
                finally { title.enabled = true; Canvas.ForceUpdateCanvases(); }
                var compositor = type.GetMethod("CompositorDrawsEye", fields);
                testEye.transform.SetPositionAndRotation(midpoint - panel.forward * .3f, panel.rotation);
                Require((bool)compositor.Invoke(canvas, new object[] {testEye, true}), "front of the home panel lost its compositor");
                testEye.transform.SetPositionAndRotation(midpoint + panel.forward * .3f, panel.rotation * Quaternion.Euler(0,180,0));
                canvas.SendMessage("LateUpdate");
                Require(!(bool)compositor.Invoke(canvas, new object[] {testEye, true}), "back of the home panel still punched a compositor hole");
                var surface = (MeshRenderer)type.GetField("hole", fields).GetValue(canvas);
                var material = surface.sharedMaterial;
                int layer = surface.gameObject.layer;
                var target = RenderTexture.GetTemporary(64, 64, 24);
                var pixels = new Texture2D(64, 64, TextureFormat.RGBA32, false);
                int backPixels;
                try
                {
                    surface.sharedMaterial = (Material)type.GetField("fallbackMaterial", fields).GetValue(canvas);
                    surface.enabled = true;
                    surface.gameObject.layer = 31;
                    testEye.cullingMask = 1 << 31;
                    testEye.clearFlags = CameraClearFlags.SolidColor;
                    testEye.backgroundColor = Color.clear;
                    testEye.nearClipPlane = .01f;
                    testEye.fieldOfView = 12f;
                    testEye.targetTexture = target;
                    testEye.Render();
                    RenderTexture.active = target;
                    pixels.ReadPixels(new Rect(0,0,64,64), 0,0);
                    backPixels = pixels.GetPixels32().Count(p => p.a > 100 && p.r > 80);
                    Require(backPixels > 8, "no visible title pixels behind the panel");
                }
                finally
                {
                    testEye.targetTexture = null;
                    RenderTexture.active = oldTarget;
                    RenderTexture.ReleaseTemporary(target);
                    Object.DestroyImmediate(pixels);
                    surface.gameObject.layer = layer;
                    surface.sharedMaterial = material;
                    surface.enabled = false;
                }
                Require(panel.position == initial.position && panel.rotation == initial.rotation, "sampling moved the authored panel");
                checks["closePanelText"] = new { farPixels = farEye.width, nearEyePixels = near.width, atEightCm = close.width, inkPixels, near.contrast, backPixels,
                    identicalTitleAndCoverPoses = sampledPoses, posterPatchPixels = posterPixels.Length, resizeAtTwoMeters = 6 };
            }
            finally
            {
                RenderTexture.active = oldTarget;
                viewer.SetValue(canvas, originalViewer);
                preview.SetValue(canvas, originalPreview);
                canvas.SendMessage("LateUpdate");
                testEye.targetTexture = null;
                RenderTexture.ReleaseTemporary(eyeTarget);
                Object.DestroyImmediate(testEye.gameObject);
            }
        }
    }
}
