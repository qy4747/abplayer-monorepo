#if UNITY_EDITOR || DEVELOPMENT_BUILD
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace ABPlayer
{
    public sealed partial class XrReplay
    {
        Func<float> observed;
        readonly List<Vector2> samples = new();
        void LateUpdate()
        {
            if (Running && observed != null) samples.Add(new Vector2(Time.unscaledTime, observed()));
            if (Running && tracedCanvas) TraceUiFrame();
        }

        IEnumerator Measure(string name, Func<float> read, float from, float to, float nominal, IEnumerator action)
        {
            observed = read;
            samples.Clear();
            samples.Add(new Vector2(Time.unscaledTime, read()));
            try
            {
                yield return action;
                yield return Until(name, () => Mathf.Abs(read() - to) < Mathf.Abs(to - from) * .005f);
                samples.Add(new Vector2(Time.unscaledTime, read()));
                float span = to - from;
                int first = samples.FindIndex(p => (p.y - from) / span > .005f);
                int end = samples.FindIndex(p => (p.y - from) / span >= .995f);
                Require(first > 0 && end >= first, name + ": missing transition boundaries");
                float t0 = samples[first-1].x, t1 = samples[end].x;
                var values = new List<object>();
                float gap = 0;
                for (int i = first-1; i <= end; ++i)
                {
                    values.Add(new { ms = Mathf.RoundToInt(1000 * (samples[i].x - t0)), value = samples[i].y });
                    if (i > first-1) gap = Mathf.Max(gap, samples[i].x - samples[i-1].x);
                }
                Record(name, new { nominalMs = nominal * 1000, elapsedMs = (t1 - t0) * 1000, values });
                Require(end > first && end - first >= 1, name + ": no intermediate frame");
                Require(Mathf.Abs((t1-t0)-nominal) <= gap * 2 + .045f, name + ": duration outside frame tolerance");
            }
            finally { observed = null; }
        }

        IEnumerator AimAt(Button target)
        {
            var rect = (RectTransform)target.transform;
            input.Target = rect.TransformPoint(rect.rect.center);
            yield return Until("aim-" + target.name, () => input.Ray.CollisionInfo.HasValue && AimSettled());
        }

        IEnumerator AimAway(bool clearPlayerChrome = true)
        {
            input.Target = input.Origin - eye.forward;
            yield return Until("aim-away", () => !input.Ray.CollisionInfo.HasValue &&
                (!clearPlayerChrome || !Find<UIController>().PointingAtUI()));
        }

        IEnumerator BlankClick()
        {
            yield return AimAway();
            input.Trigger(true);
            yield return Frames(2);
            input.Trigger(false);
            yield return Frames(2);
        }

        IEnumerator NextClip(MyVulkanSurfacePlugin player, string expected, int direction = 1)
        {
            var home = CatalogHomeView.Instance;
            float previous = home.State.Offset;
#if ABPLAYER_PICO
            if (player.IsPanoMode.Value)
            {
                Find<PanoModeController>().TryExitPanoMode();
                yield return Until("exit-pano-before-" + expected, () => !player.IsPanoMode.Value &&
                    !player.PanoSurfaceVisible && player.FlatVideoVisible, 15);
            }
#endif
            yield return Click(Find<TopBarPanelView>().TopBarBackButton, "back-before-" + expected);
            yield return Until("destroy-before-" + expected, () => string.IsNullOrEmpty(player.currentTrackedPlaySessionId) && !player.HasFrame);
            Require(Mathf.Abs(home.Offset-previous)<2, "list position after decoder shutdown");
#if ABPLAYER_PICO
            yield return Until("catalog-before-" + expected, () => home.Grid.isActiveAndEnabled &&
                home.VisibleCards.Any(c => c.Media.Uri.Contains(expected)), 12);
#endif
            var card = home.VisibleCards.First(c => c.Media.Uri.Contains(expected));
#if ABPLAYER_PICO
            if (expected == "pano")
            {
                var item = home.Repository.Find(card.Media);
                Require(item?.Full == true, "missing VR180 fixture");
                PlayerApp.GetVideoPlayerManager().PlayExternalLaunch(new ExternalLaunchRequest {
                    DeliveryId = 151, Title = "Calibration VR180 SBS", VideoUrl = item.Hls
                });
                yield return Until("frame-pano", () => player.HasFrame && player.IsPanoMode.Value && player.PanoSurfaceVisible, 30);
                yield break;
            }
            if (expected is "tb" or "ready")
            {
                var item = home.Repository.Find(card.Media);
                Require(item?.Full == true, "missing " + expected + " fixture");
                home.Play(card.Media, explicitCache: item, force3D: true);
            }
            else
#endif
            yield return Click(card.OpenButton, "select-" + expected);
            yield return Until("frame-" + expected, () => player.HasFrame && player.currentTrackedContentId == card.Media.Key, 30);
        }

        IEnumerator Presentation(MyVulkanSurfacePlugin player)
        {
            var room = Find<PassThroughRelight>();
            var light = Find<LightController>().directionalLight;
            var layer = Relighted.GetOVRPassthroughLayer();
            yield return Until("room-light-from-video", () => room && layer && light &&
                Vector3.Distance((Vector4)room.SmoothedColor, Vector3.one) > .12f &&
                Vector4.Distance(room.SmoothedColor, layer.colorScale) < .025f &&
                Vector4.Distance(room.SmoothedColor, light.color) < .025f);
            Record("room-light-from-video", new { room = room.SmoothedColor.ToString("F3"),
                passthrough = layer.colorScale.ToString("F3"), light = light.color.ToString("F3") });
            var chrome = Find<UIController>();
            var play = Find<VideoProgressController>().playButton;
            var highlight = play.transform.GetChild(0).GetComponent<CanvasGroup>();
            var brightness = Find<BrightnessController>();
            Require(highlight && brightness.topbarBoxCollider, "authored presentation targets missing");
            yield return AimAway();
            yield return Until("hover-idle", () => highlight.alpha < .001f);
            yield return Measure("hover-in", () => highlight.alpha, 0, 1, .1f, AimAt(play));
            yield return Measure("hover-out", () => highlight.alpha, 1, 0, .1f, AimAway());
            yield return Until("playing-before-blank-click", () => player.IsPlaying.Value && player.PositionMs > 0, 8);
            yield return PlaybackHandles(false);
            Record("blank-click-player-before", new { positionMs = player.PositionMs, playing = player.IsPlaying.Value });
            yield return Measure("chrome-hide", () => chrome.ChromeAlpha, 1, 0, .3f, BlankClick());
            yield return PlaybackHandles(true);
            Record("blank-click-player-after", new { positionMs = player.PositionMs, playing = player.IsPlaying.Value });
            Require(player.IsPlaying.Value, "blank click paused playback");
            var bar = Find<TopBarPanelView>();
            yield return Measure("hidden-topbar-hover", () => bar.topbarCanvasGroup.alpha, 0, 1, .15f, AimAt(bar.TopBarBackButton));
            yield return Measure("hidden-topbar-leave", () => bar.topbarCanvasGroup.alpha, 1, 0, .15f, AimAway());
            yield return Measure("chrome-show", () => chrome.ChromeAlpha, 0, 1, .3f, BlankClick());
            const float narrow = BrightnessController.BrightnessModeTopBarWidth;
            float expanded = brightness.GetExpandedTopBarWidth();
            IEnumerator CheckBar(bool adjusting, float width)
            {
                var shell = brightness.topBarBackGround;
                // Measure stops at 99.5%. Compare the hit box after the last layout pass.
                yield return Until("brightness-settled", () => Mathf.Approximately(shell.sizeDelta.x, width));
                Require(brightness.brightnessMode == adjusting &&
                    Mathf.Abs(brightness.topbarBoxCollider.size.x - width * shell.localScale.x) < .001f,
                    adjusting ? "brightness ray extent" : "ordinary topbar ray extent");
            }
            yield return Measure("brightness-narrow", () => brightness.topBarBackGround.sizeDelta.x,
                expanded, narrow, .2f, Click(brightness.brightnessButton, "brightness-open"));
            yield return CheckBar(true, narrow);
            yield return CheckRoomRelight(brightness);
            yield return Measure("brightness-expand", () => brightness.topBarBackGround.sizeDelta.x,
                narrow, expanded, .2f, Click(brightness.backButton, "brightness-back"));
            yield return CheckBar(false, expanded);
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            yield return CheckPicoFeatherControl(Relighted.GetOVRPassthroughLayer());
#endif
            var flat = placement.panel;
            var scale = flat.localScale;
            yield return NextClip(player, "pano");
            var pano = Find<PanoModeController>();
#if ABPLAYER_PICO
            // The external VR180 fixture opens on the sphere. Return to its flat
            // preview first so the same entry button is actually exercised.
            Require(pano.TryExitPanoMode(preferFlatPreview: true), "VR180 did not auto-enter");
            yield return Until("pano-preview", () => !player.IsPanoMode.Value && FlatVisible(player) &&
                pano.enterPanoModeButton.isActiveAndEnabled, 15);
#endif
            yield return Click(pano.enterPanoModeButton, "pano-enter");
            yield return Until("pano-open", () => player.IsPanoMode.Value && pano.ControlsVisible &&
                pano.panoModeParentUI.GetComponent<CanvasGroup>().alpha > .99f && player.PanoSurfaceVisible, 12);
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            var barCanvas = pano.playButton.GetComponentInParent<SharedOVROverlayCanvas>();
            bool BarSubmitted() => barCanvas && !barCanvas.DrawsInWorld && barCanvas.Overlay &&
                barCanvas.Overlay.isOverlayVisible && barCanvas.Overlay.ReplayFrame >= Time.frameCount - 1 &&
                barCanvas.Overlay.currentOverlayType == OVROverlay.OverlayType.Overlay &&
                barCanvas.CapturedUI && barCanvas.CapturedUI.width == 2764 && barCanvas.CapturedUI.height == 672;
            yield return Until("pano-bar-quad", BarSubmitted, 6);
            try
            {
                SharedOVROverlayCanvas.PicoWorldReplay = true;
                yield return Frames(2);
                var eye = Camera.main;
                foreach (var item in new Selectable[] { pano.playButton, pano.backButton, pano.videoProgressSlider })
                    Require(eye && item.isActiveAndEnabled && item.IsInteractable() &&
                        (eye.cullingMask & (1 << item.gameObject.layer)) != 0 &&
                        item.GetComponentsInChildren<Graphic>().Any(g => g.isActiveAndEnabled &&
                            (eye.cullingMask & (1 << g.gameObject.layer)) != 0),
                        "PICO panorama control outside fallback eye pass: " + item.name);
            }
            finally { SharedOVROverlayCanvas.PicoWorldReplay = false; }
            yield return Until("pano-bar-quad-restored", BarSubmitted, 6);
            var top = Find<TopBarPanelView>();
            if (top && top.FormatPopup)
            {
                top.ToggleFormatPopup(pano.panoModeParentUI.transform, placeAbove: true);
                try
                {
                    bool PopupSubmitted()
                    {
                        var popupCanvas = top.FormatPopup.Front
                            ? top.FormatPopup.Front.GetComponent<SharedOVROverlayCanvas>() : null;
                        return top.FormatPopup.IsOpen && popupCanvas && !popupCanvas.DrawsInWorld &&
                            popupCanvas.Overlay && popupCanvas.Overlay.isOverlayVisible &&
                            popupCanvas.Overlay.ReplayFrame >= Time.frameCount - 1 &&
                            popupCanvas.Overlay.currentOverlayType == OVROverlay.OverlayType.Overlay &&
                            popupCanvas.CapturedUI &&
                            Mathf.Max(popupCanvas.CapturedUI.width, popupCanvas.CapturedUI.height) == 2048;
                    }
                    yield return Until("pano-format-popup-quad", PopupSubmitted, 6);
                }
                finally { top.CloseFormatPopup(); }
                yield return Until("pano-format-popup-closed", () => !top.FormatPopup.IsOpen, 4);
            }
#endif
            Require(!pano.playButtonImage || pano.playButtonImage.sprite == pano.pause_fill, "pano play button icon should show pause while playing");
            yield return CaptureStep("pano-controls");
            yield return Click(pano.playButton, "pano-pause");
            yield return Until("pano-paused", () => !player.IsPlaying.Value && (!pano.playButtonImage || pano.playButtonImage.sprite == pano.play_fill));
            yield return Click(pano.playButton, "pano-resume");
            yield return Until("pano-resumed", () => player.IsPlaying.Value && (!pano.playButtonImage || pano.playButtonImage.sprite == pano.pause_fill));
            pano.ExitPanoMode();
            yield return Until("flat-restored", () => !player.IsPanoMode.Value && flat.gameObject.activeInHierarchy &&
                (Application.platform != RuntimePlatform.Android || FlatVisible(player)), 12);
            Require((flat.localScale - scale).sqrMagnitude < .0001f, "flat scale was lost after VR180");
        }

        public enum RoomExpectation { Auto, Mesh, NoRoom }

        public static bool RoomStateMatches(RoomExpectation expected, bool editor, bool permission, bool loadedRoom,
            bool immersive, bool active, string status)
        {
            if (string.IsNullOrEmpty(status) || status.StartsWith("fallback:exception", StringComparison.Ordinal)) return false;
#if ABPLAYER_PICO
            if (!immersive && editor) return !active;
#else
            if (!immersive) return !active;
#endif
            if (editor) return expected == RoomExpectation.Auto && !active && status == "fallback:editor";

            bool visibleMesh = permission && loadedRoom && active && status.StartsWith("active:", StringComparison.Ordinal);
#if ABPLAYER_PICO
            if (expected == RoomExpectation.Mesh) return visibleMesh;
            if (expected == RoomExpectation.NoRoom) return permission && !loadedRoom && !active && status == "fallback:no_room";
            return !permission && !loadedRoom && !active && status == "fallback:permission";
#else
            bool noRoom = permission && !loadedRoom && !active && status == "fallback:NoRoomsFound";
            if (expected == RoomExpectation.Mesh) return visibleMesh;
            if (expected == RoomExpectation.NoRoom) return noRoom;
            if (permission && loadedRoom) return visibleMesh;
            return noRoom || (!permission && !active && (status == "fallback:permission_denied" || status == "fallback:NoScenePermission"));
#endif
        }

        IEnumerator CheckRoomRelight(BrightnessController brightness)
        {
            var mesh = Find<MrukRoomRelight>();
            var room = Find<PassThroughRelight>();
            var layer = Relighted.GetOVRPassthroughLayer();
            Require(mesh && room && layer && brightness.brightnessSlider, "missing room relight or brightness slider");
            Require(brightness.ImmersiveRelightButton && brightness.ImmersiveRelightButton.gameObject.activeInHierarchy,
                "immersive relight button visible");
            float savedBrightness = brightness.brightnessSlider.value;
            bool savedImmersive = Relighted.GetImmersiveRelightMode();
            var expectedRoom = preset switch {
                "relight-mesh" => RoomExpectation.Mesh,
                "relight-no-room" => RoomExpectation.NoRoom,
                _ => RoomExpectation.Auto
            };

            IEnumerator Sample(string step, bool immersive, float slider)
            {
                brightness.brightnessSlider.value = slider;
                yield return Until(step, () =>
                {
                    string current = mesh.DiagnosticStatus;
                    Require(!current.StartsWith("fallback:exception", StringComparison.Ordinal), step + ": " + current);
                    bool receivers = immersive;
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
                    receivers = true;
                    if (!mesh.RoomLookupPending && mesh.DiagnosticStatus == "dormant") mesh.RequestWindowRoom();
#endif
                    return Relighted.GetImmersiveRelightMode() == immersive && Mathf.Abs(Relighted.GetExternalIntensity() - slider) < .01f &&
                        (receivers ? !mesh.RoomLookupPending && (mesh.HasActiveRoomMesh || current.StartsWith("fallback:", StringComparison.Ordinal))
                                   : !mesh.HasActiveRoomMesh);
                }, 30);
                yield return new WaitForSecondsRealtime(.9f);
                bool active = mesh.HasActiveRoomMesh;
                string status = mesh.DiagnosticStatus;
                bool mode = Relighted.GetImmersiveRelightMode();
                float intensity = Relighted.GetExternalIntensity();
                bool scenePermissionGranted = false;
                bool loadedRoom = false;
#if UNITY_ANDROID && !UNITY_EDITOR && !ABPLAYER_PICO
                scenePermissionGranted = UnityEngine.Android.Permission.HasUserAuthorizedPermission(OVRPermissionsRequester.ScenePermission);
                var mruk = Meta.XR.MRUtilityKit.MRUK.Instance;
                loadedRoom = mruk && mruk.Rooms.Any(r => r);
#elif ABPLAYER_PICO && DEVELOPMENT_BUILD && UNITY_ANDROID && !UNITY_EDITOR
                scenePermissionGranted = expectedRoom != RoomExpectation.Auto;
                loadedRoom = mesh.FixturePlaneCount == 3;
                Require(!mesh.ScreenSpillActive && layer.UsesScreenMask && layer.HasLightSample &&
                    !Relighted.HasActiveRoomRelightMesh && layer.Light.Triangles == 0 && layer.Light.Tops == 0,
                    step + ": PICO global tint unexpectedly used spatial receivers");
#endif
                Record(step, new { immersive = mode, slider = intensity, colorScale = layer.colorScale.ToString("F3"),
#if ABPLAYER_PICO
                    screenSpill = mesh.ScreenSpillActive,
#endif
                    lutWeight = room.CurrentLutWeight, usingLut = room.UsingDarkAlbedoLut, mruk3d = active, roomStatus = status,
                    roomExpectation = expectedRoom.ToString(), scenePermissionGranted, loadedRoom });
                Require(mode == immersive && Mathf.Abs(intensity - slider) < .01f, step + ": relight controls");
                Require(RoomStateMatches(expectedRoom, Application.isEditor, scenePermissionGranted, loadedRoom, mode, active, status),
                    $"{step}: MRUK expectation {expectedRoom}, permission={scenePermissionGranted}, loadedRoom={loadedRoom}, visible={active}, status={status}");
                yield return CaptureStep(step);
            }

            try
            {
                if (savedImmersive) Relighted.SetImmersiveRelightMode(false, false);
                yield return AimAway();
                yield return Sample("relight-orig-dim", false, 0f);
                yield return Click(brightness.ImmersiveRelightButton, "relight-enable");
                yield return AimAway();
                yield return Sample("relight-imm-dim", true, 0f);
                yield return Sample("relight-imm-half", true, .5f);
                yield return Sample("relight-imm-full", true, 1f);
                if (Relighted.GetImmersiveRelightMode() != savedImmersive)
                    yield return Click(brightness.ImmersiveRelightButton, "relight-restore");
            }
            finally
            {
                if (Relighted.GetImmersiveRelightMode() != savedImmersive)
                    Relighted.SetImmersiveRelightMode(savedImmersive, persist: true);
                brightness.brightnessSlider.value = savedBrightness;
            }
        }

#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
        IEnumerator CheckPicoFeatherControl(OVRPassthroughLayer layer)
        {
            var brightness = Find<BrightnessController>();
            bool open = !brightness.brightnessMode;
            var sync = Relighted.GetSyncShaderVariable();
            bool saved = Relighted.GetImmersiveHaloMode();
            bool relight = Relighted.GetImmersiveRelightMode();
            float expected = Relighted.GetSptialVideoGlowingMaterial().GetFloat("_SliderValue");
            try
            {
                if (open) yield return Click(brightness.brightnessButton, "open-halo");
                var halo = brightness.HaloButton;
                Require(halo && halo.isActiveAndEnabled && sync, "missing screen halo in brightness");
                foreach (bool selected in new[] { true,false })
                {
                    if (Relighted.GetImmersiveHaloMode() != selected) yield return Click(halo, "set-halo");
                    yield return Until("feather-focus",() => Mathf.Abs(sync.CurrentImmersive-(selected?1:0))<.008f, 8);
                    yield return Frames(2);
                    var focus = Shader.GetGlobalVector("_ABPFocus");
                    Require(layer.MeanReady && layer.RoomGain==(Color)layer.colorScale && Mathf.Abs(focus.x-(selected?1:0))<.01f &&
                        Mathf.Abs(focus.y-expected)<.002f && Relighted.GetImmersiveRelightMode()==relight &&
                        Mathf.Abs(sync.CurrentRelightBlend-(relight?1:0))<.002f,
                        "toolbar focus, native exposure and relight controls coupled");
                    Record(selected ? "feather-focus-on" : "feather-focus-off", new { focus=focus.x,slider=focus.y,
                        shade=layer.RoomMask.a,relight=sync.CurrentRelightBlend });
                }
            }
            finally
            {
                if (Relighted.GetImmersiveHaloMode() != saved) brightness.HaloButton.onClick.Invoke();
                if (open && brightness.brightnessMode) brightness.ToggleBrightnessMode();
            }
        }
#endif

        public void CheckGlassShaders()
        {
            var settings = Find<PassthroughFrostedPanel>();
            Require(settings && settings.gaussianBlurMaterialTemplate && settings.windowHistoryMaterialTemplate &&
                settings.frostedMaterialTemplate, "missing glass shaders");
            var blur = new Material(settings.gaussianBlurMaterialTemplate);
            var history = new Material(settings.windowHistoryMaterialTemplate);
            var surface = new Material(settings.frostedMaterialTemplate);
            var confidence = new Texture2D(1,1,TextureFormat.RGBAFloat,false,true);
            var quad = new Mesh {
                vertices = new[] { new Vector3(-1,-1), new Vector3(-1,1), new Vector3(1,1), new Vector3(1,-1) },
                uv = new[] { Vector2.zero, Vector2.up, Vector2.one, Vector2.right },
                colors = new[] { Color.white, Color.white, Color.white, Color.white },
                triangles = new[] { 0,1,2, 2,3,0 }
            };
            var a = RenderTexture.GetTemporary(32, 32, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.Linear);
            var filtered = RenderTexture.GetTemporary(106, 106, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
            filtered.filterMode = FilterMode.Bilinear;
            var target = RenderTexture.GetTemporary(a.descriptor);
            var read = new Texture2D(1, 1, TextureFormat.RGBA32, false, true);
            var source = new Texture2D(160, 160, TextureFormat.RGBA32, false, true);
            var previous = RenderTexture.active;
            Color Sample(RenderTexture buffer, float x = .5f)
            {
                RenderTexture.active = buffer;
                read.ReadPixels(new Rect((int)(buffer.width*x),buffer.height/2,1,1),0,0);
                read.Apply();
                return read.GetPixel(0,0);
            }
            try
            {
                Require(blur.passCount == 6 && history.passCount == 1, "glass shader pass count");
                var pixels = new Color32[source.width * source.height];
                for (int i = 0; i < pixels.Length; i++)
                {
                    int x = i % source.width;
                    pixels[i] = x < 2 ? Color.green : x < source.width / 2 ? Color.red : Color.blue;
                }
                source.SetPixels32(pixels);
                source.Apply();
                settings.BlurCameraTexture(source, filtered, blur);
                Color edge = Sample(filtered);
                Require(Sample(filtered, .42f).r > .95f && Sample(filtered, .58f).b > .95f &&
                    edge.r > .1f && edge.r < .9f && edge.b > .1f && edge.b < .9f, "six-pass blur lost the color boundary");
                Vector4[] leftUv = {new(0,0,1,0), new(0,1,1,0), new(.5f,1,1,0), new(.5f,0,1,0)};
                Vector4[] rightUv = {new(.5f,0,1,0), new(.5f,1,1,0), new(1,1,1,0), new(1,0,1,0)};
                history.SetVectorArray("_LeftCorners", leftUv);
                history.SetVectorArray("_RightCorners", rightUv);
                history.SetTexture("_LeftTex", filtered);
                history.SetTexture("_RightTex", filtered);
                history.SetFloat("_ExtensionScale", 3.3f);
                Color Project(float left, float right)
                {
                    history.SetVector("_Available", new Vector4(left,right,0,0));
                    history.SetFloat("_HasPrevious",0);
                    Graphics.Blit(Texture2D.blackTexture, a, history,0);
                    return Sample(a);
                }
                Color leftOnly = Project(1,0);
                Color rightOnly = Project(0,1);
                Color both = Project(1,1);
                Require(leftOnly.r > .9f && leftOnly.b < .04f && rightOnly.b > .9f && rightOnly.r < .04f &&
                    Mathf.Abs(both.r-.5f) < .04f && Mathf.Abs(both.b-.5f) < .04f, "glass eye projection");
                float initial = both.a;
                history.SetFloat("_HasPrevious",1);
                history.SetVector("_Available",Vector4.zero);
                Graphics.Blit(a, target, history,0);
                float remaining = Sample(target).a;
                Color Outside(float u)
                {
                    for (int i = 0; i < leftUv.Length; ++i) leftUv[i] = new Vector4(u,.5f,1,0);
                    history.SetVectorArray("_LeftCorners", leftUv);
                    return Project(1,0);
                }
                Color extended = Outside(-.4f), far = Outside(-2);
                Require(extended.a > .72f && extended.r > extended.g && extended.r > .4f && far.a < .01f,
                    "camera boundary did not sample the extended edge palette");
                for (int i = 0; i < leftUv.Length; ++i) leftUv[i] = new Vector4(i < 2 ? -.5f : .5f, .5f, i == 0 ? -.25f : .04f, 0);
                history.SetVectorArray("_LeftCorners", leftUv);
                Color behindOrTooClose = Project(1, 0);
                Require(!float.IsNaN(behindOrTooClose.r) && behindOrTooClose.a < .01f,
                    "close or behind-head giant panel corners leaked singular camera projection");
                surface.SetVector("_FillColor", new Vector4(1,1,1,.3f));
                surface.SetVector("_Tint", Vector4.one);
                surface.SetFloat("_BlackMix", 0);
                surface.SetFloat("_TintStrength", 0);
                Color DrawPanel(Texture image, bool hasHistory = true)
                {
                    surface.SetTexture("_WindowHistory", image);
                    surface.SetFloat("_HasWindowHistory", hasHistory ? 1 : 0);
                    using var commands = new UnityEngine.Rendering.CommandBuffer();
                    commands.SetRenderTarget(target);
                    commands.ClearRenderTarget(false, true, Color.clear);
                    commands.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.identity);
                    commands.DrawMesh(quad, Matrix4x4.identity, surface, 0, 0);
                    Graphics.ExecuteCommandBuffer(commands);
                    return Sample(target);
                }
                Color fallback = DrawPanel(Texture2D.blackTexture, false);
                Color lit = DrawPanel(Texture2D.whiteTexture);
                foreach (float alpha in new[] {0f, .0005f, .002f, .5f, 1f})
                {
                    confidence.SetPixel(0,0,new Color(0,0,0,alpha));
                    confidence.Apply();
                    Require(Mathf.Abs(DrawPanel(confidence).a - (.3f + .7f * alpha)) < .025f,
                        "Camera confidence must blend continuously into the panel fill");
                }
                Record("camera-glass-gpu", new { passes = blur.passCount, softened = edge.b, initial, remaining,
                    leftRed = leftOnly.r, rightBlue = rightOnly.b, bothRed = both.r, bothBlue = both.b,
                    extendedRed = extended.r, extendedAlpha = extended.a, outsideAlpha = far.a,
                    fallbackLuminance = fallback.r, fallbackAlpha = fallback.a, litLuminance = lit.r });
                Require(fallback.a >= .88f && fallback.r > .005f && fallback.r < .08f && lit.r > .99f && lit.a > .99f,
                    $"glass surface fill or dark no-camera fallback: {fallback} / {lit}");
                Require(Mathf.Abs(initial-1f)<.04f && Mathf.Abs(remaining-.72f)<.04f, "glass camera-history response");

                // Verify VR180 SBS spherical equirectangular frosted-glass sampling & stereo-seam isolation.
                var panoSrc = new Texture2D(320, 160, TextureFormat.RGBA32, false, true);
                var panoBlurRt = RenderTexture.GetTemporary(128, 128, 0, RenderTextureFormat.ARGBHalf, RenderTextureReadWrite.Linear);
                panoBlurRt.filterMode = FilterMode.Bilinear;
                try
                {
                    var panoPixels = new Color32[panoSrc.width * panoSrc.height];
                    for (int y = 0; y < panoSrc.height; y++)
                    {
                        for (int x = 0; x < panoSrc.width; x++)
                        {
                            // Left eye (x < 160): lower hemisphere = amber (1, 0.5, 0), upper hemisphere = cyan (0, 1, 1).
                            // Right eye (x >= 160): pure magenta (1, 0, 1) to detect any SBS stereo-seam bleed.
                            panoPixels[y * panoSrc.width + x] = x >= 160
                                ? new Color32(255, 0, 255, 255)
                                : y < 80
                                    ? new Color32(255, 128, 0, 255)
                                    : new Color32(0, 255, 255, 255);
                        }
                    }
                    panoSrc.SetPixels32(panoPixels);
                    panoSrc.Apply();
                    settings.BlurPanoEyeTexture(panoSrc, panoBlurRt, blur, 1, false, Vector4.one, Vector4.zero);
                    Color rightEdgeSample = Sample(panoBlurRt, 0.96f);
                    Require(rightEdgeSample.b < 0.05f || rightEdgeSample.g > 0.2f,
                        $"VR180 SBS blur leaked right-eye magenta across stereo seam: {rightEdgeSample}");

                    Vector4[] panoPanelCorners =
                    {
                        new(-0.55f, -0.68f, 1.70f, 0f),
                        new(-0.55f, -0.44f, 1.70f, 0f),
                        new( 0.55f, -0.44f, 1.70f, 0f),
                        new( 0.55f, -0.68f, 1.70f, 0f)
                    };
                    history.SetFloat("_PanoMode", 1f);
                    history.SetFloat("_PanoLongitude", Mathf.PI);
                    history.SetFloat("_PanoZoom", 1f);
                    history.SetTexture("_PanoTex", panoBlurRt);
                    history.SetVectorArray("_PanoCorners", panoPanelCorners);
                    history.SetFloat("_HasPrevious", 0f);
                    Graphics.Blit(Texture2D.blackTexture, a, history, 0);
                    Color lowerDomeSample = Sample(a);
                    Require(lowerDomeSample.r > 0.85f && lowerDomeSample.b < 0.06f && lowerDomeSample.a > 0.98f,
                        $"VR180 frosted panel failed to project lower-dome amber background: {lowerDomeSample}");

                    Vector4[] behindDomeCorners =
                    {
                        new(-0.55f, -0.20f, -1.70f, 0f),
                        new(-0.55f,  0.20f, -1.70f, 0f),
                        new( 0.55f,  0.20f, -1.70f, 0f),
                        new( 0.55f, -0.20f, -1.70f, 0f)
                    };
                    history.SetVectorArray("_PanoCorners", behindDomeCorners);
                    Graphics.Blit(Texture2D.blackTexture, a, history, 0);
                    Color behindSample = Sample(a);
                    Require(behindSample.r < 0.02f && behindSample.g < 0.02f && behindSample.b < 0.02f && behindSample.a > 0.98f,
                        $"VR180 frosted panel outside 180-deg hemisphere must fade smoothly to black sky: {behindSample}");
                    history.SetFloat("_PanoMode", 0f);
                }
                finally
                {
                    RenderTexture.ReleaseTemporary(panoBlurRt);
                    Destroy(panoSrc);
                }
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(a); RenderTexture.ReleaseTemporary(filtered); RenderTexture.ReleaseTemporary(target);
                Destroy(blur); Destroy(history); Destroy(surface); Destroy(confidence); Destroy(quad); Destroy(read); Destroy(source);
            }
        }

        IEnumerator Formats(MyVulkanSurfacePlugin player)
        {
            yield return NextClip(player, "pano");
            long monoPosition = 0;
            foreach (var name in new[] { "mono", "tb" })
            {
#if ABPLAYER_PICO
                if (name == "mono") PlayerPrefs.SetInt(VideoPlayerManager.FlatPreferenceKey, 0);
#endif
                yield return NextClip(player, name);
#if ABPLAYER_PICO
                Require(player.StereoLayout == (name == "mono" ? 0 : 2), "wrong stereo layout " + name);
#endif
                yield return Until("source-format-" + name, () => Mathf.Abs(player.AspectRatio.Value - 16f/9f) < .025f &&
                    (Application.platform != RuntimePlatform.Android || FlatVisible(player)), 12);
                yield return Until("clock-" + name, () => player.PositionMs > 450 && player.IsPlaying.Value, 10);
                yield return CaptureStep("flat-" + name);
                if (name == "mono")
                {
                    yield return Until("direct-clip-bookmark", () => player.PositionMs > 1600);
                    monoPosition = player.PositionMs;
                }
            }
#if ABPLAYER_PICO && UNITY_ANDROID && DEVELOPMENT_BUILD
            PlayerPrefs.SetInt(VideoPlayerManager.FlatPreferenceKey, 0);
            yield return NextClip(player, "mono", -1);
            yield return Until("direct-clip-resumed", () => player.FirstPresentedMs >= 0 && player.IsPlaying.Value, 13);
            Require(Math.Abs(player.FirstPresentedMs-monoPosition)<1200, "first frame missed clip bookmark: " + player.FirstPresentedMs);
            Record("direct-clip-resumed", new { beforeMs = monoPosition, player.FirstPresentedMs, player.PositionMs });
#else
            yield return NextClip(player, "mono", -1);
            yield return Until("direct-clip-resumed", () => player.LastResumeOutcome == "rendered" &&
                player.PositionMs >= monoPosition - 250 && player.IsPlaying.Value, 13);
            Require(player.PositionMs < monoPosition + 2800, "resume target drifted");
            Record("direct-clip-resumed", new { beforeMs = monoPosition, restoredMs = player.PositionMs, outcome = player.LastResumeOutcome });
#endif
        }
    }
}
#endif
