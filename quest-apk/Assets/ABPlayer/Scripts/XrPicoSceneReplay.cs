#if ABPLAYER_PICO && UNITY_ANDROID && DEVELOPMENT_BUILD
using System.Collections;
using System.Linq;
using ABPlayer.Interaction;
using UnityEngine;
using UnityEngine.UI;
using Env = ABPlayer.VirtualEnvironmentManager;
using Seat = ABPlayer.FixedVenueAdapter;

namespace ABPlayer
{
    public sealed partial class XrReplay
    {
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        static void RegisterPicoScenes()
        {
            foreach (string name in new[] { "pico-scenes", "pico-visuals", "pico-visual-tour" })
                RegisterExternalPreset(name, (host, home, player) => host.PicoScenes(home, player));
        }

        IEnumerator PicoScenes(CatalogHomeView home, MyVulkanSurfacePlugin player)
        {
            var manager = PlayerApp.GetVideoPlayerManager();
            if (home.Source != "local") CatalogButton("AVM 片匣").onClick.Invoke();
            yield return Until("scene-library", () => home.Source == "local" &&
                home.VisibleCards.Any(c => c.Media?.MovieId > 0));
            var media = home.VisibleCards.First(c => c.Media?.MovieId > 0).Media;
            home.Play(media, true);
            yield return Until("scene-film", () => manager.CurrentFileId == 17 &&
                player.currentTrackedContentId == media.Key && player.FlatVideoVisible && player.VideoTexture &&
                player.IsPlaying.Value && placement.AcceptsRecenter && EnvironmentDockButton.Instance &&
                Env.Instance && Env.Instance.ActiveDescriptor && !Env.Instance.IsTransitioning, 30);
            manager.Pause(); // Hold the short fixture through all transitions, including offscreen captures.
            yield return Until("scene-paused", () => !player.IsPlaying.Value && player.FlatVideoVisible);
            yield return Frames(8);
            var env = Env.Instance;
            string track = player.CurrentTrackId;
            int generation = manager.DecoderGeneration;
            if (preset != "pico-scenes")
            {
                yield return PicoVisuals(env, player);
                Require(player.CurrentTrackId == track && generation == manager.DecoderGeneration,
                    "visual switches restarted playback");
                yield break;
            }
            var panel = placement.panel;
            var free = new Pose(panel.position, panel.rotation);
            var scale = panel.localScale;
            var floating = Relighted.Instance.screenTransform.GetComponent<Renderer>();
            bool hidden = floating.forceRenderingOff;
            var required = new[] { "cloud-sea", "mist-meadow", "mist-meadow-wheat", "obsidian-lake",
                "crystal-grotto", "exhibit-07", "table-08", "on-air", "rain-crossing", "lecture-301",
                "pelagic-mr", "pelagic", "starsea", "emberlake", "skyline", ScreeningRoom.Id };
            var scenes = env.Entries.Where(d => d && !d.isPassthrough).OrderBy(Env.IsFixedVenueDescriptor).ToArray();
            foreach (var id in required) Require(scenes.Count(d => d.id == id) == 1, "missing or duplicate scene " + id);
            Require(env.ActiveDescriptor.isPassthrough && env.FilmLinkEnabled && !env.CodeRainEnabled,
                "fixture inherited environment settings");
            string Saved() => PlayerPrefs.GetString(Env.ActiveEnvPrefsKey, "-") + "/" +
                PlayerPrefs.GetInt(Env.FilmLinkPrefsKey, -1) + "/" + PlayerPrefs.GetInt("ABPlayer.VirtualEnvironment.CodeRain", -1);
            string saved = Saved();
            float savedBrightness = Relighted.GetExternalIntensity();
            string lastFree = null;
            try
            {
                // Use a known exposure across venues without changing PlayerPrefs.
                // The film-light checks exercise the Pelagic dome at zero.
                Relighted.SetExternalIntensity(BrightnessController.DEFAULT_BRIGHTNESS);
                yield return SceneClick("EnvCodeRainToggle");
                Require(env.CodeRainEnabled, "code rain toggle ignored");
                foreach (var desc in scenes)
                {
                    bool seated = Env.IsFixedVenueDescriptor(desc);
                    if (!seated) lastFree = desc.id;
                    yield return SceneChange(env, player, "EnvCard_" + desc.id, desc.id, seated);
                    if (desc.id == "skyline")
                    {
                        var tower = Seat.Current;
                        var lights = new MaterialPropertyBlock();
                        yield return Until("skyline-dim", () =>
                        {
                            tower.room.GetPropertyBlock(lights);
                            return lights.GetVector("_HouseLights").w > .99f && !tower.skylinePatrol.enabled &&
                                !tower.skylineCarrier.enabled && !tower.skylineClouds.enabled;
                        }, 6);
                    }
                    if (desc.id == ScreeningRoom.Id)
                    {
                        var venue = Seat.Current;
                        Require(venue && venue.Screening && desc.thumbnail && SpatialAudioBridge.ActiveEnvironmentReverb
                            is { Decay: < .25f, RoomDb: < -22f }, "missing thumbnail or dry screening room acoustics");
                        ScreeningRoom.Directions(venue.transform, eye, out var centre, out var left, out var right);
                        Require(centre.y < -.15f && left.x < -.4f && right.x > .4f,
                            "speaker directions no longer match front baffles");
                        var pos = player.PositionMs;
                        manager.Play();
                        yield return Until("screening-dim", () => player.IsPlaying.Value && player.FlatVideoVisible &&
                            player.PositionMs > pos + 220 && venue.HouseLight < .075f, 20);
                        yield return SweepCheckpoint("scene-screening-room");
                        manager.Pause();
                        yield return Until("screening-pause", () => !player.IsPlaying.Value &&
                            venue.HouseLight > .23f && player.FlatVideoVisible, 15);
                        Record("screening-lights", new { venue.HouseLight, centre = centre.ToString("F3"),
                            left = left.ToString("F3"), right = right.ToString("F3") });
                    }
                    if (desc.id == "mist-meadow")
                    {
                        // The decoder clock can advance behind a black projection.
                        // Require new scene buffers as well as the mirror pixel check below.
                        var buffers = player.NativeBuffersThisSelection;
                        var position = player.PositionMs;
                        manager.Play();
                        yield return Until("scene-meadow-playing", () => player.IsPlaying.Value &&
                            (player.FlatOverlayVisible || player.PicoSceneLayout == 0) && player.FlatVideoVisible &&
                            player.NativeBuffersThisSelection >= buffers + 3 && player.PositionMs > position + 100);
                        manager.Pause();
                        yield return Until("scene-meadow-paused", () => !player.IsPlaying.Value && player.FlatVideoVisible);
                    }
                    if (desc.id == "obsidian-lake")
                    {
                        yield return SceneClick("EnvCodeRainToggle");
                        yield return SceneClick("EnvFilmLinkToggle");
                        Require(!env.CodeRainEnabled && !env.FilmLinkEnabled && !env.ReplayFilmMirror,
                            "environment switches did not release the mirror");
                        yield return SceneClick("EnvFilmLinkToggle");
                        EnvironmentDockButton.Instance.ClosePopup();
                        yield return Until("scene-mirror-on", () => env.FilmLinkEnabled && env.ReplayFilmMirror);
                        var old = env.ReplayFilmMirror;
                        old.Release(); // Emulate loss of the paused mirror without touching the decoder.
                        yield return Until("scene-mirror-rebuilt", () => env.ReplayFilmMirror &&
                            env.ReplayFilmMirror != old && env.ReplayFilmMirror.IsCreated());
                    }
                    if (desc.requiresFilmMirrorTexture)
                    {
                        var mirror = env.ReplayFilmMirror;
                        Require(mirror && mirror.IsCreated() && mirror.width == desc.filmMirrorSize.x * 2 &&
                            mirror.height == desc.filmMirrorSize.y * 2, "bad film mirror " + desc.id);
                        ScenePixels(mirror, "film " + desc.id);
                    }
                    Require(player.CurrentTrackId == track && generation == manager.DecoderGeneration,
                        "scene restarted decoder " + desc.id);
                    if (desc.id == "lecture-301" || desc.id == "obsidian-lake" ||
                        desc.id == "mist-meadow" || desc.id == "mist-meadow-wheat")
                    {
                        yield return Frames(8);
                        yield return SweepCheckpoint("scene-" + desc.id);
                    }
                }
                Require(env.LastFreeScreenEnvironmentId == lastFree, "seat switch lost previous free environment");
                yield return SceneChange(env, player, "EnvCard_" + lastFree, lastFree, false);
                Require(SceneAt(panel, free) && panel.localScale == scale && floating.forceRenderingOff == hidden &&
                    Relighted.GetScreenTransform() == floating.transform, "free screen placement not restored");
                yield return SceneChange(env, player, "EnvQuickPassthroughButton", "passthrough", false);
                Require(!Seat.Current && !SpatialAudioBridge.ActiveEnvironmentReverb.HasValue &&
                    !env.ActiveEnvironmentInstance && !env.ActiveAdapter && !env.ScreenHolePunchingActive &&
                    !env.ReplayFilmMirror && Env.KeepPassthroughVisible && !Env.IsVirtualEnvironmentEffectivelyVisible &&
                    !Env.TryGetEnvironmentGlassFeed(out _, out _, out _), "scene still active after passthrough");
                Require(SceneAt(panel, free) && env.FilmLinkEnabled && !env.CodeRainEnabled && Saved() == saved &&
                    player.CurrentTrackId == track && generation == manager.DecoderGeneration, "scene state not restored");
                Record("scene-restored", new { scenes = scenes.Length, generation, env.FilmLinkEnabled, env.CodeRainEnabled });
                yield return SweepCheckpoint("scene-passthrough");
                stage = "scene-glass-shaders";
                CheckGlassShaders();
            }
            finally
            {
                Relighted.SetExternalIntensity(savedBrightness);
                EnvironmentDockButton.Instance?.ClosePopup();
                env.ReturnToPassthrough(immediate: true, persist: false);
                env.SetCodeRainEnabled(false);
                env.SetFilmLinkEnabled(true, persist: false);
            }
        }

        // The radiance solver is stateless. Keep the whole perimeter black and
        // move a constant-energy patch inside it. Neither a single average nor a
        // perimeter sampler can pass this check. Only synthetic targets are read.
        void CheckPanelLight()
        {
            var material = new Material(Resources.Load<Shader>("Shaders/PicoScreenLight"));
            var samples = RenderTexture.GetTemporary(96,64,0,RenderTextureFormat.ARGBHalf,RenderTextureReadWrite.Linear);
            var emitters = RenderTexture.GetTemporary(12,8,0,RenderTextureFormat.ARGBHalf,RenderTextureReadWrite.Linear);
            var field = RenderTexture.GetTemporary(64,64,0,RenderTextureFormat.ARGBHalf,RenderTextureReadWrite.Linear);
            var src = new Texture2D(192,128,TextureFormat.RGBA32,false,true);
            var line = new Texture2D(1280,8,TextureFormat.RGBA32,false,true) { wrapMode = TextureWrapMode.Clamp };
            var result = new Texture2D(64,64,TextureFormat.RGBAFloat,false,true);
            var pixels = new Color32[192*128];
            var previous = RenderTexture.active;
            try
            {
                material.SetVector("_Grid",new Vector4(12,8,1f/12,1f/8));
                material.SetVector("_Size",new Vector4(.96f,.54f,1f/96,.012f));
                material.SetVector("_Observer",new Vector4(0,0,-1.7f,0));
                material.SetInt("_Triangles",0);
                material.SetInt("_TopCount",0);
                samples.filterMode = FilterMode.Bilinear;
                samples.wrapMode = TextureWrapMode.Clamp;
                emitters.filterMode = FilterMode.Point;
                Vector4 Draw(int dx, int dy, int layout = 0)
                {
                    int w = layout == 1 ? 96 : 192, h = layout == 2 ? 64 : 128;
                    for (int y=0; y<128; y++)
                    for (int x=0; x<192; x++)
                    {
                        bool hot = (dx != 0 || dy != 0) &&
                            Mathf.Abs(x%w+.5f-w*(.5f+.25f*dx)) < w*.125f &&
                            Mathf.Abs(y%h+.5f-h*(.5f+.25f*dy)) < h*.125f;
                        pixels[y*192+x] = hot ? Color.red : Color.black;
                    }
                    src.SetPixels32(pixels);
                    src.Apply(false);
                    material.SetFloat("_Layout",layout);
                    PicoScreenLight.SamplePanel(src,material,samples,emitters);
                    Graphics.Blit(emitters,field,material,1);
                    RenderTexture.active = field;
                    result.ReadPixels(new Rect(0,0,64,64),0,0,false);
                    return new Vector4(result.GetPixel(19,32).r,result.GetPixel(44,32).r,
                        result.GetPixel(32,41).r,result.GetPixel(32,22).r);
                }
                var left = Draw(-1,0);
                var right = Draw(1,0);
                var dark = Draw(0,0);
                var top = Draw(0,1);
                var bottom = Draw(0,-1);
                var sbs = Draw(-1,0,1);
                var tb = Draw(0,1,2);
                Record("panel-irradiance",new { left=left.ToString("F6"),right=right.ToString("F6"),
                    top=top.ToString("F6"),bottom=bottom.ToString("F6"),black=dark.magnitude,
                    sbsError=(left-sbs).magnitude, tbError=(top-tb).magnitude });
                Require(left.x>left.y*3 && right.y>right.x*3 && top.z>top.w*2 && bottom.w>bottom.z*2 &&
                    left.x>.0001f && top.z>.0001f && dark.magnitude<1e-6f &&
                    (left-sbs).magnitude<.025f*left.magnitude && (top-tb).magnitude<.025f*top.magnitude,
                    "area light did not follow the source, packing or immediate cut to black");

                // A near tabletop catches a left-side light. Compare the same
                // rays with and without that table, including the soft border.
                Draw(-1,0);
                var wall = result.GetPixel(27,21);
                var outside = result.GetPixel(36,21);
                var border = result.GetPixel(33,21);
                var light = new PicoScreenLight();
                light.BindReceivers(material,null,new [] {
                    Vector3.zero, Vector3.forward*.8f, Vector3.right*.7f
                },Matrix4x4.Translate(new Vector3(-.6f,-.6f,-1.13f)));
                Draw(-1,0);
                var table = result.GetPixel(27,21);
                var edge = result.GetPixel(33,21);
                Record("panel-table",new { wallDepth=wall.a, tableDepth=table.a, wallRed=wall.r,
                    tableRed=table.r, edgeDepth=edge.a, backgroundDepth=border.a });
                Require(light.Tops == 1 && wall.a > 2 && table.a > 1.1f && table.a < 1.25f &&
                    table.r > wall.r*2 && result.GetPixel(36,21) == outside &&
                    edge.a < border.a-.01f && edge.a > 1.3f,
                    "table ignored, misplaced or leaking past the soft edge");

                // Keep the eye, the wall and the point just beyond the right
                // edge fixed in the room. Move only the white screen.
                var floor = new [] { new Vector3(-4,-1,0), new Vector3(4,-1,0),
                    new Vector3(4,-1,-6), new Vector3(-4,-1,-6) };
                var ceiling = floor.Reverse().Select(v => v + Vector3.up*3).ToArray();
                var plane = new System.Collections.Generic.List<Vector3>();
                ceiling[1] += Vector3.right;
                Require(MrukRoomRelight.AppendBoundaryWalls(plane,0,floor,ceiling)==0 && plane.Count==0,
                    "unrelated floor and ceiling produced walls");
                ceiling[1] -= Vector3.right;
                Require(MrukRoomRelight.AppendBoundaryWalls(plane,0,floor,ceiling)==4 && plane.Count==24,
                    "matching floor and ceiling did not provide wall distances");
                for (int p=0; p<pixels.Length; ++p) pixels[p] = Color.white;
                src.SetPixels32(pixels);
                src.Apply(false);
                material.SetFloat("_Layout",0);
                PicoScreenLight.SamplePanel(src,material,samples,emitters);
                float WallLight(float gap)
                {
                    const float eyeToWall = 3.28f;
                    material.SetVector("_Observer",new Vector4(0,0,gap-eyeToWall,0));
                    light.BindReceivers(material,plane,null,Matrix4x4.Translate(Vector3.forward*gap));
                    Graphics.Blit(emitters,field,material,1);
                    RenderTexture.active = field;
                    result.ReadPixels(new Rect(0,0,64,64),0,0,false);
                    // Octahedral texel (39,32) points along (7.5,.5,24).
                    // Wall x = 1.025 m, 6.5 cm beyond the physical edge.
                    var hit = result.GetPixel(39,32);
                    var expected = new Vector3(7.5f,.5f,24).magnitude * (eyeToWall/24);
                    Require(Mathf.Abs(hit.a-expected) < .01f,
                        "wall probe missed its measured receiver");
                    return hit.r;
                }
                float near = WallLight(.1f), middle = WallLight(1.2f), far = WallLight(2.4f);
                Record("panel-wall",new { near, middle, far });
                Require(near > 1.3f*middle && middle > 1.5f*far && far > 0,
                    "wall light did not respond to screen distance");

                // An eight-pixel light crosses the boundary between emitters.
                // Compare flux and centroid, without averaging over time.
                material.SetFloat("_Layout",0);
                var stripe = new Color32[line.width*line.height];
                float minFlux = float.MaxValue, maxFlux = 0, error = 0;
                for (int x0=612; x0<=660; x0+=6)
                {
                    for (int p=0; p<stripe.Length; ++p)
                    {
                        int x = p%line.width-x0;
                        stripe[p] = x >= 0 && x < 8 ? Color.white : Color.black;
                    }
                    line.SetPixels32(stripe);
                    line.Apply(false);
                    PicoScreenLight.SamplePanel(line,material,samples,emitters);
                    RenderTexture.active = emitters;
                    result.ReadPixels(new Rect(0,0,12,8),0,0,false);
                    float flux = 0, moment = 0;
                    for (int y=0; y<8; ++y)
                    for (int x=0; x<12; ++x)
                    {
                        float e = result.GetPixel(x,y).r;
                        flux += e;
                        moment += e*(x+.5f)/12;
                    }
                    minFlux = Mathf.Min(minFlux,flux);
                    maxFlux = Mathf.Max(maxFlux,flux);
                    error = Mathf.Max(error,Mathf.Abs(moment*line.width/Mathf.Max(.00001f,flux)-x0-4));
                }
                Record("panel-highlight",new { minFlux,maxFlux,error });
                Require(minFlux > .48f && maxFlux < .65f && maxFlux < 1.1f*minFlux && error < 3,
                    "moving highlight missed, pulsing or snapping to emitter centres");

                // A dim, warm movie should reveal the room even with the
                // ambient slider at zero. Pitch black must turn it off.
                var warm = new Color(.32f,.14f,.05f,1);
                var gain = PassThroughRelight.MapImmersiveColor(warm,0,false,false,out _,out _);
                var black = PassThroughRelight.MapImmersiveColor(Color.black,0,false,false,out _,out _);
                var normal = PassThroughRelight.MapColor(warm,.4f);
                float trans = OVRPassthroughLayer.Split(gain,true,out var multiplier);
                Record("panel-mean",new { trans, r = gain.r, b = gain.b, warm = multiplier.r });
                Require(trans>.05f && multiplier.r>multiplier.b && gain.r>gain.b*1.4f &&
                    normal.r>normal.b*1.6f && black.maxColorComponent==0,
                    "PICO mean lost its hue, dark-scene detail or true black");
                var yellow = new Color(.51f, .68f, .15f);
                var t = OVRPassthroughLayer.Split(yellow,true,out var scale);
                var fallback = OVRPassthroughLayer.Split(yellow,false,out var scalar);
                var white = OVRPassthroughLayer.Split(Color.white*.6f,true,out var neutral);
                Require(Mathf.Abs(t*scale.r-yellow.r)<.001f && Mathf.Abs(t*scale.g-yellow.g)<.001f &&
                    Mathf.Abs(t*scale.b-yellow.b)<.001f && Mathf.Abs(white-.6f)<.001f && neutral==Color.white &&
                    scalar==Color.white && fallback>.5f, "mean washes out near-black surfaces");
                Require(OVRManager.RetainVideo(true,false,4,true) && OVRManager.RetainVideo(true,true,5,true) &&
                    !OVRManager.RetainVideo(true,false,4,false) && !OVRManager.RetainVideo(false,false,4,true) &&
                    !OVRManager.RetainVideo(true,false,3,true) && !OVRManager.RetainVideo(true,false,6,true),
                    "video visibility incorrectly follows XR input or survives suspension");
                Record("panel-shadow", new { t, fallback, floor=0, visible=true });
            }
            finally
            {
                RenderTexture.active = previous;
                Destroy(material);
                Destroy(src);
                Destroy(line);
                Destroy(result);
                RenderTexture.ReleaseTemporary(samples);
                RenderTexture.ReleaseTemporary(emitters);
                RenderTexture.ReleaseTemporary(field);
            }
        }

        IEnumerator PicoVisuals(Env env, MyVulkanSurfacePlugin player)
        {
            var room = Find<MrukRoomRelight>();
            var renderer = Relighted.Instance.screenTransform.GetComponent<Renderer>();
            var mask = new MaterialPropertyBlock();
            bool savedOutward = Relighted.GetOutwardFeatherMode(), savedLink = Relighted.GetFeatherLink3D();
            bool savedRelight = Relighted.GetImmersiveRelightMode(), savedFilm = env.FilmLinkEnabled;
            float savedIntensity = Relighted.GetExternalIntensity();
            Require(room && env.ActiveDescriptor.isPassthrough && !Relighted.IsActiveVideoFlat3D(), "expected flat fixture");
            if (preset == "pico-visuals") CheckPanelLight();
            IEnumerator Show(string name, bool feather, bool outward, bool relight, float ambient = .4f)
            {
                Relighted.SetFeatherLink3D(!feather);
                Relighted.SetOutwardFeatherMode(outward);
                Relighted.SetImmersiveRelightMode(relight);
                // Switching relight reapplies the saved UI slider. Set the
                // fixture value after that callback, on every comparison.
                Relighted.SetExternalIntensity(ambient);
                yield return Until(name, () => player.FlatVideoVisible && !env.IsTransitioning);
                yield return Frames(8);
                yield return new WaitForSecondsRealtime(.55f);
                bool virtualEnv = Env.IsVirtualEnvironmentEffectivelyVisible;
                bool mesh = player.UsingMeshVideoOutput;
                bool spill = room.ScreenSpillActive;
                bool scanned = RoomScenario == "relight-mesh";
                Require(player.FlatVideoVisible && mesh != player.FlatOverlayVisible &&
                    Relighted.IsVideoFeatherEnabled() == feather && room.HasActiveRoomMesh == scanned &&
                    !spill && !Relighted.HasActiveRoomRelightMesh,
                    name + ": inconsistent display or relight path " + room.DiagnosticStatus);
                var layer = Relighted.GetOVRPassthroughLayer();
                var light = layer.Light;
                Require(light.Active == !virtualEnv && (!light.Active || light.Frame >= 0 &&
                    light.Triangles == 0 && light.Tops == 0),
                    name + ": wrong panel lighting or receivers");
                Require(env.ScreenHolePunchingActive == (virtualEnv && !mesh) &&
                    env.ScreenHole.MeshSkirtVisible == (virtualEnv && mesh && feather), name + ": wrong screen surround");
                renderer.GetPropertyBlock(mask);
                if (mesh)
                    Require(mask.GetFloat("_PhotoFeather") == 1 && mask.GetFloat("_CornerRNorm") > 0 &&
                        (mask.GetFloat("_FeatherWidth") > 0) == feather &&
                        (mask.GetFloat("_OutwardFeatherMode") > 0) == outward &&
                        (mask.GetFloat("_VirtualEnvFeather") > 0) == virtualEnv, name + ": wrong live mesh mask");
                else if (virtualEnv)
                    Require((env.ScreenHoleFeatherNorm > 0) == feather && (env.ScreenHoleOutwardPadNorm > 0) == outward,
                        name + ": wrong underlay mask");
                float level = Relighted.GetExternalIntensity();
                var sync = Relighted.GetSyncShaderVariable();
                Require(Mathf.Abs(level-ambient) < .001f && sync &&
                    Mathf.Abs(sync.CurrentRelightBlend-(relight ? 1 : 0)) < .001f, name + ": exposure not settled");
                if (!virtualEnv && preset == "pico-visuals")
                {
                    // This replay runs in Update. The camera still has the previous
                    // LateUpdate's smoothed gain until the paused frame settles.
                    yield return Until(name + "-mean", () => layer.MeanReady);
                    yield return Until(name + "-gain", () =>
                        ((Vector4)layer.RoomGain-layer.colorScale).sqrMagnitude < 1e-6f &&
                        (relight || ambient > 0 || layer.RoomGain.maxColorComponent < .0001f));
                    var gain = layer.RoomGain;
                    float y = .2126f*Mathf.Clamp01(gain.r) + .7152f*Mathf.Clamp01(gain.g) + .0722f*Mathf.Clamp01(gain.b);
                    Require(PicoRoomFeature.TintState == 0 && layer.RoomMask.a >= 0 && layer.RoomMask.a <= 1 &&
                        Mathf.Abs(layer.RoomMask.a - (1f-y)) < .0001f,
                        name + ": expected luminance-only passthrough");
                    var edge = Relighted.Instance.filteredsmooth32Texture;
                    Require(edge && edge.IsCreated() && Shader.GetGlobalTexture("_ABPPerimeter")==edge,
                        name + ": missing Quest colour feather");
                }
                Record(name, new { mesh, virtualEnv, feather, outward, spill, level, room = room.DiagnosticStatus,
                    tint=PicoRoomFeature.TintState, mean=layer.MeanReady, mask=layer.RoomMask.a, gain=layer.RoomGain.ToString("F3") });
                // A headset tour is hands-free, with no screen capture or synthetic head movement.
                if (preset == "pico-visual-tour") yield return new WaitForSecondsRealtime(2.5f);
                else yield return SweepCheckpoint(name);
            }
            try
            {
                env.SetFilmLinkEnabled(true, persist: false);
                yield return Show("visual-clean", false, false, false);
                yield return Show("visual-spill", false, false, true);
                yield return Show("visual-both", true, false, true);
                if (preset == "pico-visuals")
                    yield return Show("visual-spill-outward", true, true, true);
                Require(env.SelectEnvironment("obsidian-lake", persist: false), "cannot select lake");
                yield return Until("visual-lake", () => !env.IsTransitioning && env.ActiveDescriptor.id == "obsidian-lake", 25);
                yield return Show("visual-inward", true, false, true);
                yield return Show("visual-outward", true, true, true);
                yield return Show("visual-linked", false, false, true);
                Require(env.ReturnToPassthrough(persist: false), "cannot return to passthrough");
                yield return Until("visual-return", () => !env.IsTransitioning && env.ActiveDescriptor.isPassthrough, 25);
                yield return Show("visual-restored", false, false, true);
                yield return Show("visual-off", false, false, false);
                if (preset == "pico-visuals")
                {
                    yield return Show("visual-normal-full", false, false, false, 1);
                    yield return Show("visual-immersive-full", false, false, true, 1);
                    yield return Show("visual-normal-dark", false, false, false, 0);
                    yield return Show("visual-immersive-dark", false, false, true, 0);
                    yield return Show("visual-normal-restored", false, false, false, 0);
                    // A matched no-feather frame separates room lighting from
                    // the border colour on each side of the paused film.
                    RoomScenario = "relight-mesh";
                    room.RequestWindowRoom();
                    yield return Show("visual-room-bare", false, false, true, 0);
                    yield return Show("visual-room", true, false, true, 0);
                    yield return Show("visual-room-outward", true, true, true, 0);
                    yield return Show("visual-room-normal-bare", false, false, false, 0);
                    yield return Show("visual-room-normal", true, false, false, 0);
                    yield return Show("visual-room-normal-outward", true, true, false, 0);
                }
            }
            finally
            {
                RoomScenario = preset;
                env.ReturnToPassthrough(immediate: true, persist: false);
                env.SetFilmLinkEnabled(savedFilm, persist: false);
                Relighted.SetFeatherLink3D(savedLink);
                Relighted.SetOutwardFeatherMode(savedOutward);
                Relighted.SetImmersiveRelightMode(savedRelight);
                Relighted.SetExternalIntensity(savedIntensity);
            }
        }

        IEnumerator SceneClick(string name)
        {
            var dock = EnvironmentDockButton.Instance;
            if (!dock.IsPopupOpen) dock.OpenPopupFromExternal();
            yield return Frames(2);
            if (Env.RoomWindowsVisible)
            {
                Require(Env.KeepPassthroughVisible && !Env.TryGetEnvironmentGlassFeed(out _, out _, out _),
                    "room windows retained the dome glass " + name);
            }
            else if (Env.IsVirtualEnvironmentEffectivelyVisible)
            {
                var glass = dock.Popup.Front.GetComponent<PassthroughFrostedPanel>();
                yield return Until("scene-popup-glass-" + name, () => glass && glass.IsSamplingEnvironmentBackground);
                var window = glass.ReplayWindow;
                Require(window && window.IsCreated() && Mathf.Max(window.width, window.height) == 512 &&
                    window.wrapModeU == TextureWrapMode.Clamp && window.wrapModeV == TextureWrapMode.Clamp,
                    "invalid glass history " + name);
                // Probe history recovery against the lit classroom, independent of
                // which venue is last. Night scenes can be dark behind the popup.
                if (Env.Instance.ActiveDescriptor.id == "lecture-301")
                {
                    ScenePixels(window, "fixed venue glass");
                    window.Release();
                    yield return Until("scene-history-rebuilt", () => glass.ReplayWindow &&
                        glass.ReplayWindow != window && glass.ReplayWindow.IsCreated());
                    ScenePixels(glass.ReplayWindow, "rebuilt glass");
                }
            }
            Require(!dock.Popup.Front.GetComponentsInChildren<Button>(true).Any(b => b.name == "EnvReturnFreeScreenButton"),
                "redundant free screen button in PICO picker");
            var button = dock.Popup.Front.GetComponentsInChildren<Button>().SingleOrDefault(b => b.name == name);
            Require(dock.IsPopupOpen && button && button.isActiveAndEnabled && button.IsInteractable(),
                "unavailable environment control " + name);
            button.onClick.Invoke();
        }

        IEnumerator SceneChange(Env env, MyVulkanSurfacePlugin player, string button, string id, bool seated)
        {
            int epoch = Env.CurrentGlassCaptureEpoch;
            bool sceneToScene = Env.IsVirtualEnvironmentEffectivelyVisible && id != "passthrough";
            bool expectQuad = MyVulkanSurfacePlugin.PreferSceneQuad && !player.IsPicoEmulator();
            yield return SceneClick(button);
            Require(env.IsTransitioning && env.TargetDescriptor.id == id, "scene request ignored " + id);
            bool swept = false, masked = false;
            yield return Until("scene-sweep-" + id, () =>
            {
                swept |= env.IsTransitioning && env.TransitionProgress > 0;
                masked |= Env.ScreenHiddenForTransition;
                Require(!masked, "movie masked during scene change " + id);
                if (sceneToScene && env.TransitionProgress > 0)
                    Require(player.FlatVideoVisible && (expectQuad ? player.FlatOverlayVisible : player.PicoSceneLayout >= 0),
                        "lost live scene video during transition " + id);
                return !env.IsTransitioning;
            }, 25);
            Require(swept && !Env.ScreenHiddenForTransition &&
                env.ActiveDescriptor.id == id && Seat.IsSeated == seated, "incomplete scene transition " + id);
            yield return Until("scene-visible-" + id, () => player.FlatVideoVisible &&
                !EnvironmentDockButton.Instance.IsPopupOpen &&
                (env.ActiveDescriptor.isPassthrough ? !player.PicoScenePanel && player.PicoSceneLayout < 0 :
                    expectQuad ? player.FlatOverlayVisible && player.FlatOverlay.HasSwappedFrame &&
                        !player.PicoScenePanel && !player.UsingMeshVideoOutput && env.ScreenHolePunchingActive :
                    player.PicoScenePanel && player.PicoSceneLayout >= 0 && player.UsingMeshVideoOutput &&
                    !player.FlatOverlayVisible && !env.ScreenHolePunchingActive));
            if (env.ActiveDescriptor.isPassthrough) yield break;
            yield return Until("scene-glass-" + id, () => Env.TryGetEnvironmentGlassFeed(out _, out _, out _) &&
                Env.CurrentGlassCaptureEpoch > epoch, 15);
            Require(Env.TryGetEnvironmentGlassFeed(out var glass, out _, out var version) &&
                glass.IsCreated() && glass.width == 2048 && glass.height == 1024, "bad environment capture " + id);
            ScenePixels(glass, id);
            var camera = eye.GetComponent<Camera>();
            var planes = GeometryUtility.CalculateFrustumPlanes(camera);
            Require(Env.IsVirtualEnvironmentEffectivelyVisible && env.ActiveAdapter &&
                (camera.cullingMask & (1 << Env.EnvironmentRenderLayer)) != 0 &&
                env.ActiveEnvironmentInstance.GetComponentsInChildren<Renderer>().Any(r => r.enabled &&
                    !r.forceRenderingOff && r.gameObject.layer == Env.EnvironmentRenderLayer && r.sharedMaterial &&
                    r.sharedMaterial.shader.isSupported && GeometryUtility.TestPlanesAABB(planes, r.bounds)),
                "no visible environment renderer " + id);
            var screen = Relighted.GetScreenTransform();
            var view = camera.WorldToViewportPoint(screen.position);
            Require(view.z > 0 && view.x > 0 && view.x < 1 && view.y > 0 && view.y < 1 &&
                env.ScreenHolePunchingActive == (player.FlatOverlayVisible && !player.UsingMeshVideoOutput),
                "screen hidden or wrong aperture " + id);
            if (seated)
            {
                var seat = Seat.Current;
                var ui = UIController.GetInstance();
                var handles = new[] { ui.PositionControllerTransform, ui.SizeControllerTransform, ui.LeftSizeControllerTransform };
                float aspect = player.AspectRatio.Value;
                float height = Mathf.Min(Seat.Height, Seat.Width / aspect) * Seat.ScreenScaleFor(id);
                Require(screen == seat.panel.transform && handles.All(t => !t || !t.gameObject.activeSelf) &&
                    !env.ScreenHole.MeshSkirtVisible && !Relighted.IsVideoFeatherEnabled() &&
                    Relighted.Instance.screenTransform.GetComponent<Renderer>().forceRenderingOff &&
                    Vector3.Distance(screen.position, seat.transform.TransformPoint(Seat.ScreenCenterFor(id))) < .001f &&
                    Vector3.Distance(screen.localScale, new Vector3(height * aspect, height, 1)) < .001f &&
                    Vector3.Distance(placement.panel.position, seat.transform.TransformPoint(0, Seat.EyeHeight, Seat.ControlsDistance)) < .001f,
                    "fixed screen or controls misplaced " + id);
                var locked = new Pose(screen.position, screen.rotation);
                if (id == "lecture-301")
                {
                    // Move the rig about the seated eye, leaving the actual screen and controls in the room.
                    var start = new Pose(rig.transform.position, rig.transform.rotation);
                    var room = new Pose(seat.transform.position, seat.transform.rotation);
                    var controls = new Pose(placement.panel.position, placement.panel.rotation);
                    var pivot = eye.position;
                    var delta = Quaternion.Euler(3f, 9f, -4f);
                    try
                    {
                        rig.transform.SetPositionAndRotation(pivot + new Vector3(.1f, .05f, -.06f) +
                            delta * (start.position - pivot), delta * start.rotation);
                        yield return Frames(6);
                        var moved = camera.WorldToViewportPoint(screen.position);
                        Require(Vector3.Distance(eye.position, pivot) > .08f && Mathf.Abs(moved.x - view.x) > .01f &&
                            SceneAt(seat.transform, room) && SceneAt(screen, locked) &&
                            SceneAt(placement.panel, controls) && player.FlatVideoVisible &&
                            (!player.FlatOverlayVisible || (SceneAt(player.FlatOverlay.transform, locked) &&
                                SceneAt(env.ScreenHole.transform, locked))), "lecture-301 followed synthetic head motion");
                        Record("scene-lecture-motion", new { before = view.ToString("F3"), after = moved.ToString("F3") });
                    }
                    finally { rig.transform.SetPositionAndRotation(start.position, start.rotation); }
                }
                yield return Frames(5);
                Require(SceneAt(screen, locked) && player.FlatVideoVisible && seat.panel.enabled != player.FlatOverlayVisible,
                    "unlocked or duplicate fixed screen " + id);
                if (player.FlatOverlayVisible)
                    Require(SceneAt(player.FlatOverlay.transform, locked) && SceneAt(env.ScreenHole.transform, locked) &&
                        env.ScreenHoleFeatherNorm == 0 && env.ScreenHoleOutwardPadNorm == 0, "misaligned fixed aperture " + id);
            }
            if (id == PelagicAdapter.WindowId)
            {
                // Exercise a late scan after verifying that the no-room dome rendered.
                var provider = Relighted.Instance.RoomProvider;
                Require(provider && !Env.RoomWindowsVisible, "expected the no-room dome first");
                string previousRoom = RoomScenario;
                try
                {
                    RoomScenario = "relight-mesh";
                    provider.RequestWindowRoom();
                    yield return Until("scene-room-windows", () => Env.RoomWindowsVisible && player.FlatVideoVisible);
                    Require(provider.WindowPlanes.Count == 2 && Env.KeepPassthroughVisible &&
                        !Env.TryGetEnvironmentGlassFeed(out _, out _, out _), "wall or ceiling window missing");
                    Record("scene-room-windows", new { planes = provider.WindowPlanes.Count, Env.RoomWindowsVisible });
                }
                finally { RoomScenario = previousRoom; }
            }
            Record("scene-" + id, new { seated, version, masked, player.FlatOverlayVisible,
                player.UsingMeshVideoOutput, env.ScreenHolePunchingActive, center = view.ToString("F3") });
        }

        static bool SceneAt(Transform t, Pose p) =>
            Vector3.Distance(t.position, p.position) < .001f && Quaternion.Angle(t.rotation, p.rotation) < .1f;

        static void ScenePixels(RenderTexture source, string name)
        {
            // A valid native texture handle doesn't rule out a blank cubemap or missing shader.
            var previous = RenderTexture.active;
            var small = RenderTexture.GetTemporary(32, 16, 0, RenderTextureFormat.ARGB32);
            var probe = new Texture2D(32, 16, TextureFormat.RGBA32, false);
            try
            {
                Graphics.Blit(source, small);
                RenderTexture.active = small;
                probe.ReadPixels(new Rect(0, 0, 32, 16), 0, 0, false);
                var pixels = probe.GetPixels32();
                Require(pixels.Count(c => c.r + c.g + c.b > 12 && !(c.r > 235 && c.b > 235 && c.g < 20)) >= 8,
                    "blank or unsupported shader " + name);
            }
            finally
            {
                RenderTexture.active = previous;
                RenderTexture.ReleaseTemporary(small);
                Destroy(probe);
            }
        }
    }
}
#endif
