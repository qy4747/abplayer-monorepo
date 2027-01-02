using System;
using System.Collections.Generic;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// One persistent audio transport. In-scene lyrics leave the venue and its passthrough
    /// policy alone. A dedicated performance can temporarily suspend that same venue.
    /// </summary>
    public sealed partial class LoungeMusicStage : MonoBehaviour
    {
        const string PrefTheme = "ABPlayer.LoungeStage.PerformanceTheme";
        const string PrefLyricMode = "ABPlayer.LoungeStage.PerformanceLyrics";
        const string PrefMrMode = "ABPlayer.LoungeStage.MrMode";

        static LoungeMusicStage instance;
        public static LoungeMusicStage Instance => instance;
        public static bool IsActive => instance && instance.active;
        public static bool OwnsEnvironment => IsActive && !instance.inScene && !instance.WarningPending;
        public static bool SuppressesPassthrough => OwnsEnvironment && !instance.mrPassthrough;
        public bool InScene => inScene;
        bool inScene;
        bool Liquid => theme is MusicStageTheme.Ferrofluid or MusicStageTheme.Ink;
        bool ButterflyRain => theme == MusicStageTheme.Rain;

        public MusicStageTheme Theme => theme;
        public MusicStageLyricMode LyricMode => lyricMode;
        public bool IsMrPassthrough => mrPassthrough;
        public bool ControlsVisible => controlsVisible;

        bool active;
        bool built;
        bool mrPassthrough;
        bool controlsVisible = true;
        bool displayRecenterBound;
        bool hmdUnmounted;
        float ignoreRecenterUntil;
        int pendingSystemRecenterFrames;
        MusicStageTheme theme = MusicStageTheme.EventHorizon;
        MusicStageLyricMode lyricMode = MusicStageLyricMode.Projection;

        LoungeAudioController audioCtrl;
        IDisposable viewSub;

        // Reversibly hidden UI & environment objects while stage is active.
        readonly List<GameObject> hiddenUiObjects = new();
        GameObject suspendedEnvObject;
        bool restoredHoverHalo;

        // Audio & palette state.
        readonly float[] rawSpectrum = new float[LoungeStageRules.SpectrumPacketLength];
        readonly float[] smoothSpectrum = new float[LoungeStageRules.SpectrumPacketLength];
        Texture2D spectrumTex;
        readonly Color32[] spectrumPixels = new Color32[LoungeStageRules.SpectrumBands];
        readonly float[] spectrumLevel = new float[LoungeStageRules.SpectrumBands];
        readonly float[] spectrumPeak = new float[LoungeStageRules.SpectrumBands];
        readonly float[] spectrumHold = new float[LoungeStageRules.SpectrumBands];
        readonly float[] spectrumBody = new float[LoungeStageRules.SpectrumBands];

        Color curColorA = new(0.35f, 0.62f, 1.0f, 1f);
        Color curColorB = new(0.78f, 0.34f, 0.94f, 1f);
        Color curColorC = new(0.28f, 0.94f, 0.88f, 1f);
        Color tgtColorA = new(0.35f, 0.62f, 1.0f, 1f);
        Color tgtColorB = new(0.78f, 0.34f, 0.94f, 1f);
        Color tgtColorC = new(0.28f, 0.94f, 0.88f, 1f);
        Texture2D lastPaletteCover;
        string lastPaletteSeed = "";

        // Scene root & 3D effect objects.
        Transform stageRoot;
        Transform performanceRoot;
        Transform domeTr;
        Transform floorTr;

        Material domeMat;
        Material floorMat;

        float stageFade;
        float stageTime;
        float lyricImpulse;

        static readonly int PropCoverTex = Shader.PropertyToID("_CoverTex");
        static readonly int PropSpectrumTex = Shader.PropertyToID("_SpectrumTex");
        static readonly int PropColorA = Shader.PropertyToID("_ColorA");
        static readonly int PropColorB = Shader.PropertyToID("_ColorB");
        static readonly int PropColorC = Shader.PropertyToID("_ColorC");
        static readonly int PropAudio = Shader.PropertyToID("_Audio");
        float classicKickEnv, classicSnareEnv, classicHatEnv, classicChordEnv;
        static readonly int PropDrums = Shader.PropertyToID("_Drums");
        static readonly int PropStageParams = Shader.PropertyToID("_StageParams");
        static readonly int PropParams = Shader.PropertyToID("_Params");
        static readonly int PropMusicPassthrough = Shader.PropertyToID("_ABP_MusicPassthrough");
        static readonly int PropStraightAlpha = Shader.PropertyToID("_ABP_StraightAlpha");

        internal static LoungeMusicStage Ensure()
        {
            if (instance) return instance;
            var go = new GameObject("ABPlayer LoungeMusicStage");
            DontDestroyOnLoad(go);
            instance = go.AddComponent<LoungeMusicStage>();
            return instance;
        }

        void Awake()
        {
            if (instance && instance != this)
            {
                Destroy(gameObject);
                return;
            }
            instance = this;
            theme = LoungeStageRules.NormalizeTheme(PlayerPrefs.GetInt(PrefTheme, (int)MusicStageTheme.EventHorizon));
            lyricMode = (MusicStageLyricMode)Mathf.Clamp(PlayerPrefs.GetInt(PrefLyricMode, (int)MusicStageLyricMode.Projection), 0, LoungeStageRules.LyricModeCount - 1);
            mrPassthrough = PlayerPrefs.GetInt(PrefMrMode, 0) == 1;
        }

        public static void EnterOrRecenter(bool inScene = false)
        {
            var stage = Ensure();
            if (stage.active)
            {
                stage.SetPresentation(inScene);
                stage.RecenterStage();
            }
            else stage.Enter(inScene);
        }

        public static bool ExitIfActive()
        {
            if (!instance || !instance.active) return false;
            instance.Exit();
            return true;
        }

        /// <summary>
        /// Aligns B/Y &amp; hand back-wave behavior with video playback: dismiss any open
        /// sub-panel (Queue / Themes / Settings) first, and exit the stage on the next back press.
        /// </summary>
        public static bool HandleBackAction()
        {
            if (!instance || !instance.active) return false;
            if (instance.WarningPending)
            {
                instance.CancelStageEntry();
                return true;
            }
            if (instance.activeSubPanel != StageSubPanel.None)
            {
                instance.CloseSubPanel();
                return true;
            }
            instance.Exit();
            return true;
        }

        /// <summary>
        /// Aligns thumbstick seek (±10s), volume (±5%), and modifier+stick track switching with video playback.
        /// </summary>
        internal static bool HandleThumbstickAction(bool horizontal, int dir, bool first, float magnitude, bool switchModifier)
        {
            if (!instance || !instance.active || !instance.audioCtrl || !instance.audioCtrl.HasSong) return false;
            if (instance.WarningPending) return true;
            var audio = instance.audioCtrl;
            if (switchModifier)
            {
                if (!first) return true;
                int stepDir = horizontal ? (dir > 0 ? 1 : -1) : (dir < 0 ? 1 : -1);
                audio.NextTrack(stepDir);
                Haptics.Tick();
                instance.ShowStageActionToast(stepDir > 0 ? "下一曲" : "上一曲");
                return true;
            }
            if (horizontal)
            {
                float sec = dir * ABPlayer.Interaction.InputDetector.SeekStep(first, magnitude);
                audio.StepSeekSeconds(sec);
                Haptics.Tick();
                string sign = sec >= 0f ? "+" : "";
                instance.ShowStageActionToast($"{sign}{sec:0}s · {FormatStageClock(audio.SmoothPositionMs)}");
                return true;
            }
            audio.StepVolume(dir * 0.05f);
            Haptics.Tick();
            instance.ShowStageActionToast($"音量 {Mathf.RoundToInt(audio.Volume * 100f)}%");
            return true;
        }

        void Enter(bool keepScene)
        {
            BindAudioAndView();
            if (!audioCtrl.HasSong || PlayerApp.GetViewModel()?.CurrentView.Value?.IsFeedStream == true) return;
            inScene = false;
            EnsureBuilt();

            // Close any open popups/drawers cleanly before hiding main panels.
            LoungeMusicDockButton.Instance?.ClosePopup();
            EnvironmentDockButton.Instance?.ClosePopup();
            var home = CatalogHomeView.Instance;
            if (home)
            {
                home.ClosePopup();
                if (home.IsComicReaderOpen) home.CloseComicReader(true);
            }

            HideMainPanels();

            active = true;
            RecenterStage();
            SetPresentation(keepScene);
        }

        internal void SetPresentation(bool keepScene)
        {
            if (!active || WarningPending || (stageRoot.gameObject.activeSelf && inScene == keepScene)) return;
            if (keepScene) ShowPresentation(true);
            else ShowSeizureWarning();
        }

        void ShowPresentation(bool keepScene)
        {
            if (seizureWarning) seizureWarning.SetActive(false);
            inScene = keepScene;
            controlsVisible = true;
            activeSubPanel = StageSubPanel.None;
            SyncStageQueuePage();
            stageFade = 0.01f;
            Array.Clear(smoothSpectrum, 0, smoothSpectrum.Length);
            RefreshPaletteAndArt(force: true);
            RefreshDomeAndFloorMode();
            stageRoot.gameObject.SetActive(true);
            ResetLyricsView();
            RebuildControlBar();
        }

        public void Exit()
        {
            if (!active) return;
            active = false;
            if (seizureWarning) seizureWarning.SetActive(false);
            activeSubPanel = StageSubPanel.None;
            ReleaseFlow();
            CloseWorld();
            Shader.SetGlobalFloat(PropMusicPassthrough, 0f);
            if (stageRoot) stageRoot.gameObject.SetActive(false);
            RestoreMainPanelsAndEnvironment();
        }

        public void CycleTheme() => SelectTheme(LoungeStageRules.NextTheme(theme));

        void SelectTheme(MusicStageTheme choice)
        {
            theme = choice;
            PlayerPrefs.SetInt(PrefTheme, (int)theme);
            RefreshDomeAndFloorMode();
            if (Projected) ResetLyricsView();
            RebuildControlBar();
        }

        public void CycleLyricMode() => SetLyricMode(LoungeStageRules.NextLyricMode(lyricMode));

        void SetLyricMode(MusicStageLyricMode mode)
        {
            if (lyricMode == mode) return;
            lyricMode = mode;
            PlayerPrefs.SetInt(PrefLyricMode, (int)lyricMode);
            ResetLyricsView();
            RebuildControlBar();
        }

        public void ToggleMrPassthrough() => SetMrPassthrough(!mrPassthrough);

        void SetMrPassthrough(bool enabled)
        {
            if (inScene || mrPassthrough == enabled) return;
            mrPassthrough = enabled;
            PlayerPrefs.SetInt(PrefMrMode, mrPassthrough ? 1 : 0);
            RefreshDomeAndFloorMode();
            if (Projected) ResetLyricsView();
            RebuildControlBar();
        }

        public void ToggleControlsVisible()
        {
            if (!active || WarningPending) return;
            controlsVisible = !controlsVisible;
            if (!controlsVisible) activeSubPanel = StageSubPanel.None;
            RebuildControlBar();
        }

        public void RecenterStage()
        {
            if (!stageRoot) return;
            Transform eye = ResolveEyeTransform();
            Vector3 eyePos = eye ? eye.position : new Vector3(0f, 1.55f, 0f);
            Vector3 fwd = eye ? eye.forward : Vector3.forward;
            fwd.y = 0f;
            if (fwd.sqrMagnitude < 1e-4f) fwd = Vector3.forward;
            fwd.Normalize();
            transform.SetPositionAndRotation(eyePos, Quaternion.LookRotation(fwd, Vector3.up));
        }

        static Transform ResolveEyeTransform()
        {
            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            if (rig && rig.centerEyeAnchor) return rig.centerEyeAnchor;
            return Camera.main ? Camera.main.transform : null;
        }

        void BindAudioAndView()
        {
            BindSystemRecenter();
            var nextAudio = LoungeAudioController.Ensure();
            if (audioCtrl != nextAudio)
            {
                if (audioCtrl)
                {
                    audioCtrl.TrackChanged -= OnTrackChanged;
                    audioCtrl.CoverChanged -= OnCoverChanged;
                    audioCtrl.StateChanged -= OnAudioStateChanged;
                }
                audioCtrl = nextAudio;
                if (audioCtrl)
                {
                    audioCtrl.TrackChanged += OnTrackChanged;
                    audioCtrl.CoverChanged += OnCoverChanged;
                    audioCtrl.StateChanged += OnAudioStateChanged;
                }
            }
            if (viewSub == null)
            {
                var vm = PlayerApp.GetViewModel();
                if (vm != null)
                    viewSub = vm.CurrentView.Subscribe(OnViewChanged);
            }
        }

        void BindSystemRecenter()
        {
            if (displayRecenterBound) return;
            var display = OVRManager.display;
            if (display == null) return;
            display.RecenteredPose += OnSystemRecenter;
            OVRManager.HMDUnmounted += OnStageHmdUnmounted;
            OVRManager.HMDMounted += OnStageHmdMounted;
            displayRecenterBound = true;
        }

        void UnbindSystemRecenter()
        {
            if (!displayRecenterBound) return;
            if (OVRManager.display != null) OVRManager.display.RecenteredPose -= OnSystemRecenter;
            OVRManager.HMDUnmounted -= OnStageHmdUnmounted;
            OVRManager.HMDMounted -= OnStageHmdMounted;
            displayRecenterBound = false;
        }

        void OnStageHmdUnmounted()
        {
            hmdUnmounted = true;
            pendingSystemRecenterFrames = 0;
        }

        void OnStageHmdMounted()
        {
            hmdUnmounted = false;
            ignoreRecenterUntil = Time.unscaledTime + 1.0f;
        }

        void OnSystemRecenter()
        {
            if (!active || hmdUnmounted || Time.unscaledTime < ignoreRecenterUntil) return;
            // Realign on the next two frames so CenterEyeAnchor reflects the freshly reset tracking origin.
            pendingSystemRecenterFrames = 2;
        }

        void OnViewChanged(ViewModel.PlayerView view)
        {
            if (active && view != null && view.IsFeedStream)
                Exit();
        }

        void OnTrackChanged()
        {
            ReleaseFlow();
            if (!active) return;
            if (!audioCtrl || !audioCtrl.HasSong) { Exit(); return; }
            if (WarningPending) return;
            Array.Clear(smoothSpectrum, 0, smoothSpectrum.Length);
            worlds?.Restart();
            RefreshPaletteAndArt(force: true);
            ResetLyricsView();
            SyncStageQueuePage();
            RebuildControlBar();
        }

        void OnCoverChanged()
        {
            if (!active) return;
            RefreshPaletteAndArt(force: true);
        }

        void OnAudioStateChanged()
        {
            if (!active) return;
            RefreshControlBarDynamic();
        }

        void HideMainPanels()
        {
            hiddenUiObjects.Clear();
            restoredHoverHalo = false;

            Transform uiParent = ResolveUiParent();
            if (uiParent)
            {
                for (int i = 0; i < uiParent.childCount; i++)
                {
                    var child = uiParent.GetChild(i).gameObject;
                    if (!child.activeSelf) continue;
                    string n = child.name;
                    if (n.IndexOf("Cursor", StringComparison.OrdinalIgnoreCase) >= 0 ||
                        n.IndexOf("Pointer", StringComparison.OrdinalIgnoreCase) >= 0)
                        continue;
                    child.SetActive(false);
                    hiddenUiObjects.Add(child);
                }
            }

            var halo = CatalogHomeView.Instance?.HoverHalo;
            if (halo && halo.gameObject.activeSelf)
            {
                halo.gameObject.SetActive(false);
                restoredHoverHalo = true;
            }

        }

        void SynchronizeEnvironment()
        {
            if (inScene) { RestoreEnvironment(); return; }
            var envMgr = VirtualEnvironmentManager.Instance;
            if (envMgr && envMgr.ActiveEnvironmentInstance && envMgr.ActiveEnvironmentInstance.activeSelf)
            {
                suspendedEnvObject = envMgr.ActiveEnvironmentInstance;
                suspendedEnvObject.SetActive(false);
            }
        }

        void RestoreMainPanelsAndEnvironment()
        {
            for (int i = 0; i < hiddenUiObjects.Count; i++)
            {
                var go = hiddenUiObjects[i];
                if (go) go.SetActive(true);
            }
            hiddenUiObjects.Clear();

            if (restoredHoverHalo)
            {
                var halo = CatalogHomeView.Instance?.HoverHalo;
                if (halo) halo.gameObject.SetActive(true);
                restoredHoverHalo = false;
            }

            RestoreEnvironment();
        }

        void RestoreEnvironment()
        {
            var manager = VirtualEnvironmentManager.Instance;
            if (suspendedEnvObject && manager && manager.ActiveEnvironmentInstance == suspendedEnvObject && !manager.IsHiddenForPano)
                suspendedEnvObject.SetActive(true);
            suspendedEnvObject = null;
        }

        static Transform ResolveUiParent()
        {
            var go = GameObject.Find("UIParent");
            if (go) return go.transform;
            var place = FindFirstObjectByType<PlaceOnStart>(FindObjectsInactive.Include);
            if (place && place.panel) return place.panel;
            var ui = UIController.GetInstance();
            Transform t = ui ? ui.TopbarTransform : null;
            while (t)
            {
                if (t.name == "UIParent") return t;
                t = t.parent;
            }
            return ui && ui.TopbarTransform ? ui.TopbarTransform.parent : null;
        }

        static Shader LoadStageShader(string resourceName, string fallbackShaderName)
        {
            var sh = Resources.Load<Shader>("Shaders/" + resourceName);
            if (!sh) sh = Shader.Find(fallbackShaderName);
            if (!sh) sh = Shader.Find("Unlit/Color");
            return sh;
        }

        void EnsureBuilt()
        {
            if (built) return;
            built = true;

            stageRoot = new GameObject("StageRoot").transform;
            stageRoot.SetParent(transform, false);
            stageRoot.gameObject.SetActive(false);
            BuildLyricsWall();
            BuildControlBar();
        }

        void EnsurePerformance()
        {
            if (performanceRoot) return;
            performanceRoot = new GameObject("MusicPerformance").transform;
            performanceRoot.SetParent(stageRoot, false);

            spectrumTex = new Texture2D(LoungeStageRules.SpectrumBands, 1, TextureFormat.RGBA32, false, true)
            {
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp
            };

            // 1. 360-degree Audio-Reactive Dome
            var domeGo = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            domeGo.name = "MusicStageDome";
            Destroy(domeGo.GetComponent<Collider>());
            domeTr = domeGo.transform;
            domeTr.SetParent(performanceRoot, false);
            domeTr.localScale = Vector3.one * 38f;
            domeMat = new Material(LoadStageShader("ABPlayerMusicStageDome", "Hidden/ABPlayer/MusicStageDome"));
            domeMat.SetTexture(PropSpectrumTex, spectrumTex);
            domeGo.GetComponent<MeshRenderer>().sharedMaterial = domeMat;

            // 2. 3D Floor for liquid caustic reflections (Ferrofluid / Ink)
            var floorGo = GameObject.CreatePrimitive(PrimitiveType.Quad);
            floorGo.name = "MusicStageFloor";
            Destroy(floorGo.GetComponent<Collider>());
            floorTr = floorGo.transform;
            floorTr.SetParent(performanceRoot, false);
            floorTr.localPosition = new Vector3(0f, -1.18f, 1.25f);
            floorTr.localRotation = Quaternion.Euler(90f, 0f, 0f);
            floorTr.localScale = new Vector3(11.5f, 11.5f, 1f);
            floorMat = new Material(LoadStageShader("ABPlayerMusicStageGrid", "Hidden/ABPlayer/MusicStageGrid"));
            floorMat.SetTexture(PropSpectrumTex, spectrumTex);
            floorGo.GetComponent<MeshRenderer>().sharedMaterial = floorMat;

            RefreshPaletteAndArt(force: true);
        }

        void RefreshDomeAndFloorMode()
        {
            if (WarningPending) return;
            if (!inScene) EnsurePerformance();
            if (performanceRoot) performanceRoot.gameObject.SetActive(!inScene);
            SynchronizeEnvironment();
            if (inScene || !Liquid) ReleaseFlow();
            if (inScene || !World) CloseWorld();
            if (inScene) return;
            if (Liquid) EnsureLiquidScene();
            if (liquidRoot) liquidRoot.gameObject.SetActive(Liquid);
            if (ButterflyRain) EnsureRain();
            if (rainRoot) rainRoot.gameObject.SetActive(ButterflyRain);
            if (World) EnsureWorld();
            if (domeTr) domeTr.gameObject.SetActive((!mrPassthrough || ButterflyRain) && !World);
            if (floorTr)
            {
                bool showFloor = Liquid && !mrPassthrough;
                floorTr.gameObject.SetActive(showFloor);
            }
        }

        void RefreshPaletteAndArt(bool force)
        {
            var cover = audioCtrl ? audioCtrl.CoverTexture : null;
            string seed = audioCtrl?.Song?.Title ?? audioCtrl?.Track?.Label ?? "ABPlayerMusic";
            if (!force && cover == lastPaletteCover && seed == lastPaletteSeed) return;
            lastPaletteCover = cover;
            lastPaletteSeed = seed;

            byte[] rgba = null;
            int w = 0, h = 0;
            if (cover && cover.isReadable)
            {
                try
                {
                    int mip = Mathf.Clamp(Mathf.FloorToInt(Mathf.Log(Mathf.Max(cover.width, cover.height) / 32f, 2)), 0, cover.mipmapCount - 1);
                    var px = cover.GetPixels32(mip);
                    w = Mathf.Max(1, cover.width >> mip);
                    h = Mathf.Max(1, cover.height >> mip);
                    if (px != null && px.Length == w * h)
                    {
                        rgba = new byte[px.Length * 4];
                        for (int i = 0; i < px.Length; i++)
                        {
                            int o = i * 4;
                            rgba[o] = px[i].r;
                            rgba[o + 1] = px[i].g;
                            rgba[o + 2] = px[i].b;
                            rgba[o + 3] = px[i].a;
                        }
                    }
                }
                catch { rgba = null; }
            }

            LoungeStageRules.ExtractHarmoniousPalette(rgba, w, h, seed, out var a, out var b, out var c);
            tgtColorA = new Color(a.R, a.G, a.B, 1f);
            tgtColorB = new Color(b.R, b.G, b.B, 1f);
            tgtColorC = new Color(c.R, c.G, c.B, 1f);

            if (domeMat) domeMat.SetTexture(PropCoverTex, cover ? (Texture)cover : Texture2D.blackTexture);
        }

        void Update()
        {
            if (!active || !built || WarningPending) return;
            if (!displayRecenterBound) BindSystemRecenter();
            float dt = Mathf.Min(Time.unscaledDeltaTime, 0.05f);
#if UNITY_EDITOR
            // Unity's offline capture advances the simulation independently of wall time.
            if (Time.captureDeltaTime > 0) dt = Time.captureDeltaTime;
#endif
            if (audioCtrl && audioCtrl.State == 2) stageTime += dt;
            stageFade = Mathf.MoveTowards(stageFade, 1f, dt * 2.4f);

            // 1. Sample real PCM FFT spectrum & apply crisp attack/release smoothing
            if (audioCtrl) audioCtrl.PollSpectrum(rawSpectrum);
            else Array.Clear(rawSpectrum, 0, rawSpectrum.Length);
            LoungeStageRules.SmoothSpectrumFrame(rawSpectrum, smoothSpectrum, dt);

            float bass = smoothSpectrum[LoungeStageRules.BassIndex];
            float mid = smoothSpectrum[LoungeStageRules.MidIndex];
            float high = smoothSpectrum[LoungeStageRules.HighIndex];
            float beat = smoothSpectrum[LoungeStageRules.BeatIndex];

            ScoreMoment classicMoment = default;
            float classicMacroGain = 1f;
            float classicKick = beat * bass, classicSnare = 0f, classicHat = high * 0.4f, classicChord = 0f;
            if (!World && audioCtrl != null && audioCtrl.Score is { IsReady: true } activeScore)
            {
                classicMoment = activeScore.QueryAt(audioCtrl.VisualScorePositionMs);
                if (classicMoment.Valid)
                {
                    classicMacroGain = Mathf.Clamp(
                        (0.62f + 0.44f * Mathf.Sqrt(classicMoment.Sample.Energy))
                        * (1f - 0.14f * classicMoment.Build)
                        * (1f + 0.16f * classicMoment.Chorus),
                        0.55f, 1.18f);
                    bass = Mathf.Clamp01((bass * 0.68f + classicMoment.Sample.Bass * 0.32f + classicMoment.Sample.BassOnset * 0.20f) * classicMacroGain);
                    mid = Mathf.Clamp01((mid * 0.72f + classicMoment.Sample.Mid * 0.28f) * classicMacroGain);
                    high = Mathf.Clamp01((high * 0.72f + classicMoment.Sample.High * 0.28f) * classicMacroGain);
                    if (classicMoment.CurrentBeatStrength >= 0.22f)
                    {
                        float scoreBeat = classicMoment.BeatPulse * (0.78f + 0.22f * classicMoment.Chorus);
                        beat = Mathf.Clamp01(Mathf.Max(beat * 0.88f, scoreBeat));
                    }
                    else if (classicMoment.Sample.IsSilence)
                    {
                        beat = Mathf.Clamp01(beat * 0.25f);
                    }
                    else
                    {
                        beat = Mathf.Clamp01(beat * Mathf.Lerp(0.62f, 1f, classicMoment.Sample.Energy));
                    }
                    classicKick = Mathf.Clamp01(Mathf.Max(classicMoment.Sample.Kick * 0.88f + classicMoment.DownbeatPulse * 0.25f, beat * bass * 0.72f));
                    classicSnare = classicMoment.Sample.Snare * 0.85f;
                    classicHat = classicMoment.Sample.HiHat * 0.85f;
                    classicChord = classicMoment.Sample.ChordChange;
                }
            }
            float envDt = audioCtrl && audioCtrl.State == 2 ? dt : 0f;
            float kAtk = 1f - Mathf.Exp(-envDt * 20f);
            float sAtk = 1f - Mathf.Exp(-envDt * 22f);
            float cAtk = 1f - Mathf.Exp(-envDt * 12f);
            classicKickEnv = classicKick > classicKickEnv ? Mathf.Lerp(classicKickEnv, classicKick, kAtk) : classicKickEnv * Mathf.Exp(-envDt * 5.8f);
            classicSnareEnv = classicSnare > classicSnareEnv ? Mathf.Lerp(classicSnareEnv, classicSnare, sAtk) : classicSnareEnv * Mathf.Exp(-envDt * 7.2f);
            classicHatEnv = classicHat > classicHatEnv ? Mathf.Lerp(classicHatEnv, classicHat, sAtk) : classicHatEnv * Mathf.Exp(-envDt * 9.5f);
            classicChordEnv = classicChord > classicChordEnv ? Mathf.Lerp(classicChordEnv, classicChord, cAtk) : classicChordEnv * Mathf.Exp(-envDt * 1.6f);

            float colStep = 1f - Mathf.Exp(-2.8f * dt);
            curColorA = Color.Lerp(curColorA, tgtColorA, colStep);
            curColorB = Color.Lerp(curColorB, tgtColorB, colStep);
            curColorC = Color.Lerp(curColorC, tgtColorC, colStep);
            float musicDt = audioCtrl && audioCtrl.State == 2 ? dt : 0;
            lyricImpulse *= Mathf.Exp(-musicDt * 2.6f);
            UpdateLyricsWall(musicDt, beat);
            UpdateControlBarFrame(dt);
            if (inScene) return;

            // Venue transitions may finish after entry. Suspend the new instance as well.
            if (VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible) SynchronizeEnvironment();
            Shader.SetGlobalFloat(PropMusicPassthrough, mrPassthrough ? 1f : 0f);
#if ABPLAYER_PICO
            Shader.SetGlobalFloat(PropStraightAlpha, 1f);
#else
            Shader.SetGlobalFloat(PropStraightAlpha, 0f);
#endif
            if (World)
            {
                UpdateWorld(dt);
                return;
            }
            // R = level, G = falling peak cap, B = slow body envelope. Older shaders only read R.
            for (int i = 0; i < LoungeStageRules.SpectrumBands; i++)
                spectrumLevel[i] = Mathf.Clamp01(smoothSpectrum[i] * classicMacroGain);
            LoungeStageRules.StepSpectrumPeaks(spectrumLevel, spectrumPeak, spectrumHold, spectrumBody, musicDt);
            for (int i = 0; i < LoungeStageRules.SpectrumBands; i++)
            {
                spectrumPixels[i] = new Color32((byte)Mathf.RoundToInt(spectrumLevel[i] * 255f),
                    (byte)Mathf.RoundToInt(spectrumPeak[i] * 255f), (byte)Mathf.RoundToInt(spectrumBody[i] * 255f), 255);
            }
            spectrumTex.SetPixels32(spectrumPixels);
            spectrumTex.Apply(false, false);

            bool hasCover = audioCtrl && audioCtrl.CoverTexture != null;
            Vector4 audioVec = new(bass, mid, high, beat);
            Vector4 drumsVec = new(classicKickEnv, classicSnareEnv, classicHatEnv, classicChordEnv);

            // 4. Update Dome, Liquid (Ferrofluid / Ink), and Butterfly Rain shaders
            if (domeMat && (!mrPassthrough || ButterflyRain))
            {
                domeMat.SetColor(PropColorA, curColorA);
                domeMat.SetColor(PropColorB, curColorB);
                domeMat.SetColor(PropColorC, curColorC);
                domeMat.SetVector(PropAudio, audioVec);
                domeMat.SetVector(PropStageParams, new Vector4((float)theme, hasCover ? 1f : 0f, stageTime, stageFade));
            }
            if (Liquid)
            {
                UpdateLiquidScene(audioVec, drumsVec, musicDt, classicMoment);
                return;
            }
            if (ButterflyRain)
            {
                rainMaterial.SetVector(PropAudio, audioVec);
                rainMaterial.SetVector(PropDrums, drumsVec);
                rainMaterial.SetVector(PropParams, new Vector4(stageTime, stageFade, lyricImpulse, lineProgress));
                return;
            }
        }

        void LateUpdate()
        {
            if (!active || !built || pendingSystemRecenterFrames <= 0) return;
            pendingSystemRecenterFrames--;
            RecenterStage();
        }

        void OnDestroy()
        {
            if (active) Exit();
            UnbindSystemRecenter();
            viewSub?.Dispose();
            viewSub = null;
            if (audioCtrl)
            {
                audioCtrl.TrackChanged -= OnTrackChanged;
                audioCtrl.CoverChanged -= OnCoverChanged;
                audioCtrl.StateChanged -= OnAudioStateChanged;
            }
            if (boundInputDetector)
            {
                boundInputDetector.OnControllerAButtonPressed.RemoveListener(OnStageAButtonPressed);
                boundInputDetector.OnPinchStart.RemoveListener(OnStagePinchStart);
                boundInputDetector.OnPinchClick.RemoveListener(OnStagePinchClick);
                boundInputDetector = null;
            }
            ReleaseWorlds();
            ReleaseLiquidScene();
            DestroySafe(rainMesh);
            DestroySafe(rainMaterial);
            ReleaseLyrics();
            DestroySafe(spectrumTex);
            DestroySafe(domeMat);
            DestroySafe(floorMat);
            if (instance == this) instance = null;
        }

        static void DestroySafe(UnityEngine.Object obj)
        {
            if (!obj) return;
            if (Application.isPlaying) Destroy(obj);
            else DestroyImmediate(obj);
        }
    }
}
