using System;
using System.Collections.Generic;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Extensible plugin manager for AB Player virtual environments.
    /// Coordinates on-demand prefab instantiation/unloading, smooth dome-veil transitions,
    /// passthrough/MRUK/boundary/glow exclusion, film atmosphere sampling, 360-deg frosted
    /// glass background capture, spatial audio reverb, and automatic hide/restore in VR180/360 pano.
    /// </summary>
    [DefaultExecutionOrder(85)]
    public sealed class VirtualEnvironmentManager : MonoBehaviour
    {
        public const int EnvironmentRenderLayer = 20;
        public const string ActiveEnvPrefsKey = "ABPlayer.VirtualEnvironment.ActiveId";
        public const string FilmLinkPrefsKey = "ABPlayer.VirtualEnvironment.FilmLinkEnabled";

        static VirtualEnvironmentManager instance;
        public static VirtualEnvironmentManager Instance => instance;

        public static event Action<VirtualEnvironmentDescriptor> EnvironmentChanged;
        public static event Action<bool> FilmLinkChanged;
        public static event Action TuningChanged;

        VirtualEnvironmentCatalog catalog;
        List<VirtualEnvironmentDescriptor> orderedEntries = new List<VirtualEnvironmentDescriptor>();
        VirtualEnvironmentDescriptor activeDescriptor;
        VirtualEnvironmentDescriptor targetDescriptor;
        string lastFreeScreenEnvironmentId = VirtualEnvironmentDescriptor.PassthroughId;

        VirtualEnvironmentDescriptor loadingDescriptor;
        readonly Dictionary<string, EnvironmentContent> content = new();
        EnvironmentContent prefabLoad, activeContent;
        EnvironmentPackages packages;
        VirtualEnvironmentDescriptor restoreAfterScan;
        readonly List<VirtualEnvironmentDescriptor> optionalEntries = new();
        bool skipReveal;
        public event Action CatalogChanged;
        public IReadOnlyList<VirtualEnvironmentDescriptor> OptionalEntries => optionalEntries;
#if ABPLAYER_PICO
        internal EnvironmentPackages Packages => packages;

        internal bool CanManage(VirtualEnvironmentDescriptor scene) => packages != null && scene &&
            !scene.isPassthrough && scene != activeDescriptor && scene != targetDescriptor &&
            scene != restoreAfterScan && !IsTransitioning && catalog.FindById(scene.id) == scene;
#endif
        public AudioClip ActiveAmbience => activeAdapter && activeAdapter.bundledAmbience
            ? activeAdapter.bundledAmbience : activeDescriptor?.ambienceLoop;
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
        readonly HashSet<string> entered = new();
        double requestedAt, readyAt, capturingAt, capturedAt;
        float peakFrame, loadPeak, firstDrawPeak;
        int firstDrawFrame;
        bool measuring;
        int lastLevel = -1, lastBlend = -1, lastFade = -1, lastPower = -1;
        bool lastVideo, lastPhoto, lastLinked, lastWindows;
        VirtualEnvironmentDescriptor lastLightingScene;
        float nextLightTrace;

        void TraceLighting(in EnvironmentFilmFrame frame, float slider)
        {
            int level = Mathf.RoundToInt(frame.EnvironmentBrightness*100);
            int blend = Mathf.RoundToInt(frame.ImmersiveRelightBlend*100);
            int fade = Mathf.RoundToInt(frame.PlaybackBlend*100);
            int power = Mathf.RoundToInt(filmLight.AppliedPower*100);
            bool windows = RoomWindowsVisible;
            if (Time.unscaledTime < nextLightTrace || (lastLevel == level && lastBlend == blend &&
                lastVideo == frame.HasVideo && lastPhoto == (frame.PhotoSource != null) &&
                lastLinked == frame.FilmLinkEnabled && lastFade == fade &&
                lastPower == power && lastLightingScene == activeDescriptor && lastWindows == windows)) return;
            lastLevel = level;
            lastBlend = blend;
            lastFade = fade;
            lastPower = power;
            lastVideo = frame.HasVideo;
            lastPhoto = frame.PhotoSource != null;
            lastLinked = frame.FilmLinkEnabled;
            lastWindows = windows;
            lastLightingScene = activeDescriptor;
            nextLightTrace = Time.unscaledTime + .25f;
            Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, this,
                "[ABPlayerEnv] lighting id={0} level={1} blend={2} linked={3} video={4} dim={5:F3} slider={6} fade={7} power={8:F3}{9} photo={10}",
                activeDescriptor.id, level, blend, frame.FilmLinkEnabled, frame.HasVideo, frame.HouseDimming,
                Mathf.RoundToInt(slider*100), fade, filmLight.AppliedPower,
                !activeDescriptor.usesRoomWindows ? "" : windows ? " ocean=windows" : " ocean=fallback", lastPhoto);
        }
#endif
        bool persistOnArrival;
        const string CodeRainKey = "ABPlayer.VirtualEnvironment.CodeRain";
        public bool CodeRainEnabled { get; private set; }

        GameObject activeEnvironmentInstance;
        VirtualEnvironmentAdapter activeAdapter;
        VenueTuning activeTuning;
        CreatorScenes.Motion creatorMotion;
        internal bool UsesSceneMood => creatorMotion?.UsesMood == true;
        SceneKit.SceneAudio sceneAudio;
        EnvironmentFilmSampler filmSampler;
#if ABPLAYER_PICO
        readonly EnvironmentFilmLight filmLight = new();
#endif
        readonly EnvironmentAmbience ambience = new();
        EnvironmentScreenHole screenHole;
        VirtualEnvironmentTransition transition;
        VirtualEnvironmentGlassCapture glassCapture;
        bool glassSuppressedForWindows;

        MyVulkanSurfacePlugin player;
        PassThroughRelight passthroughRelight;
        Camera mainCamera;
        int mainCameraAddedLayerMask;
        bool filmLinkEnabled = true;
        bool hiddenForPano;
        bool initialized;
        int lastGlassConsumerFrame = -100;

        public VirtualEnvironmentCatalog Catalog => catalog;
        public IReadOnlyList<VirtualEnvironmentDescriptor> Entries => orderedEntries;
        public VirtualEnvironmentDescriptor ActiveDescriptor => activeDescriptor;
        public VirtualEnvironmentDescriptor TargetDescriptor => targetDescriptor ? targetDescriptor : activeDescriptor;
        public VenueTuning ActiveTuning => activeTuning;
        public string LastFreeScreenEnvironmentId => lastFreeScreenEnvironmentId;
        public bool IsTargetFixedVenue => IsFixedVenueDescriptor(TargetDescriptor);
        public bool IsTransitioning => targetDescriptor != activeDescriptor || (transition && transition.IsTransitioning);

        public static bool IsFixedVenueDescriptor(VirtualEnvironmentDescriptor desc)
        {
            if (!desc || desc.isPassthrough) return false;
            if (desc.Creator != null) return desc.Creator.fixedScreen;
            if (instance && desc == instance.activeDescriptor && instance.activeAdapter)
                return instance.activeAdapter is FixedVenueAdapter;
            if (FixedVenueAdapter.IsFixedVenueId(desc.id)) return true;
            return !string.IsNullOrEmpty(desc.subtitle) && desc.subtitle.Contains("固定银幕");
        }
        // Loading and the six outgoing captures keep the old film live. Only
        // suppress presentation once a sweep actually moves the video surface.
        bool replacingScreen;
        public static bool ScreenHiddenForTransition => instance && instance.replacingScreen && !instance.hiddenForPano;

        void SetScreenReplacement(bool active)
        {
            if (replacingScreen == active) return;
            replacingScreen = active;
            if (Relighted.Instance) Relighted.Instance.ApplyFlatVideoVisualAlpha();
        }
        internal static bool RoomWindowsRequested => IsVirtualEnvironmentEffectivelyVisible &&
            instance.activeDescriptor.usesRoomWindows;
        internal static bool RoomWindowsVisible => RoomWindowsRequested &&
            (instance.activeAdapter is not PelagicAdapter sea || sea.WindowsVisible) &&
            (instance.activeAdapter is not GenericVirtualEnvironmentAdapter room || room.Dome == null || room.Dome.InRoom);
        internal static bool CreatorRoomLightActive => RoomWindowsVisible &&
            (instance.activeAdapter is not GenericVirtualEnvironmentAdapter ga || ga.CanDrawCreatorLight);
        // Free panels can cross floors or furniture just like fixed venue controls.
        // A room without a scan still shows the full dome until its windows open.
        public static bool ProtectUIFromScenery => IsVirtualEnvironmentEffectivelyVisible && !RoomWindowsVisible;
        internal static bool KeepPassthroughVisible => instance &&
            ((!instance.hiddenForPano &&
              (RoomWindowsVisible ||
               WindowPassthroughController.IsWindowVisible ||
               WindowPassthroughController.IsRedrawing ||
               (instance.player && instance.player.IsPortraitPassthroughActive) ||
               (instance.transition && instance.transition.NeedsPassthrough) ||
               (instance.targetDescriptor && (instance.targetDescriptor.isPassthrough ||
                   (instance.targetDescriptor != instance.activeDescriptor && instance.targetDescriptor.usesRoomWindows))))) ||
             (instance.hiddenForPano && instance.player && instance.player.IsPortraitPassthroughActive));
        public bool FilmLinkEnabled => filmLinkEnabled;
        public bool IsHiddenForPano => hiddenForPano;
        public GameObject ActiveEnvironmentInstance => activeEnvironmentInstance;
        public VirtualEnvironmentAdapter ActiveAdapter => activeAdapter;
        internal EnvironmentScreenHole ScreenHole => screenHole;
        public bool HasScreenHole => screenHole != null;
        public bool ScreenHolePunchingActive => screenHole && screenHole.IsPunchingActive;
        public float ScreenHoleFeatherNorm => screenHole ? screenHole.CurrentFeatherNorm : 0f;
        public float ScreenHoleOutwardPadNorm => screenHole ? screenHole.CurrentOutwardPadNorm : 0f;
        public static void ComputeScreenHoleFeatherMetrics(
            float localScreenHeight, float aspect, float relightBlend, float externalIntensity,
            bool featherEnabled, bool outwardFeatherPreference,
            out float cornerNorm, out float featherNorm, out bool outwardActive)
            => EnvironmentScreenHole.ComputeHoleFeatherMetrics(
                localScreenHeight, aspect, relightBlend, externalIntensity,
                featherEnabled, outwardFeatherPreference,
                out cornerNorm, out featherNorm, out outwardActive);
        internal VirtualEnvironmentGlassCapture GlassCapture => glassCapture;
#if ABPLAYER_PICO && UNITY_ANDROID && DEVELOPMENT_BUILD
        internal RenderTexture ReplayFilmMirror => filmSampler?.Texture;
#endif

        /// <summary>
        /// True when the user's selected environment is a virtual environment (not passthrough).
        /// </summary>
        public static bool IsVirtualEnvironmentSelected =>
            instance != null && instance.activeDescriptor != null && !instance.activeDescriptor.isPassthrough;

        /// <summary>
        /// True when a virtual environment is currently rendered and replacing passthrough.
        /// </summary>
        public static bool IsVirtualEnvironmentEffectivelyVisible =>
            instance != null &&
            instance.activeDescriptor != null &&
            !instance.activeDescriptor.isPassthrough &&
            instance.activeEnvironmentInstance != null &&
            instance.activeEnvironmentInstance.activeSelf &&
            !instance.hiddenForPano;

        public bool IsTransitioningInStage(int stageIndex) =>
            transition && transition.IsTransitioning && transition.StageIndex == stageIndex;

        public float TransitionProgress => transition ? transition.NormalizedProgress : 0f;

        /// <summary>
        /// True whenever eye-buffer content (virtual environment or transition veil) sits in front of
        /// FlatScreenUnderlay and requires the alpha=0 rounded hole punch.
        /// </summary>
        public static bool RequiresUnderlayHolePunch =>
            instance != null &&
            !instance.hiddenForPano &&
            (IsVirtualEnvironmentEffectivelyVisible || (instance.transition && instance.transition.IsTransitioning));

        public static int CurrentGlassCaptureEpoch =>
            instance != null && instance.glassCapture ? instance.glassCapture.CaptureEpoch : 0;

        public static bool TryGetEnvironmentGlassFeed(
            out RenderTexture equirect,
            out Vector3 eyePos,
            out int version)
        {
            if (instance != null &&
                IsVirtualEnvironmentEffectivelyVisible && !RoomWindowsVisible &&
                instance.glassCapture)
            {
                instance.lastGlassConsumerFrame = Time.frameCount;
                if (instance.glassCapture.HasValidCapture)
                {
                    equirect = instance.glassCapture.EquirectTexture;
                    eyePos = instance.glassCapture.CaptureEyePosition;
                    version = instance.glassCapture.Version;
                    return equirect != null;
                }
            }
            equirect = null;
            eyePos = Vector3.zero;
            version = -1;
            return false;
        }

        internal static VirtualEnvironmentManager EnsureCreated(Transform parent)
        {
            if (instance) return instance;
            var host = new GameObject("ABPlayer Virtual Environments");
            if (parent) host.transform.SetParent(parent, false);
            var mgr = host.AddComponent<VirtualEnvironmentManager>();
            mgr.Initialize();
            return mgr;
        }

        void Awake()
        {
            if (instance && instance != this)
            {
                Destroy(gameObject);
                return;
            }
            instance = this;
        }

        internal void Initialize()
        {
            if (initialized) return;
            initialized = true;

            catalog = VirtualEnvironmentCatalog.LoadOrCreateFallback();
            packages = EnvironmentPackages.Open(ref catalog);
            LakeFireworks = PlayerPrefs.GetInt(FireworksKey, 1) != 0;
            RefreshEntries();
            activeDescriptor = catalog.GetDefaultPassthrough();
            targetDescriptor = activeDescriptor;

            filmSampler = new EnvironmentFilmSampler();

            var holeGo = new GameObject("EnvironmentScreenHole");
            holeGo.transform.SetParent(transform, false);
            screenHole = holeGo.AddComponent<EnvironmentScreenHole>();
            screenHole.Initialize();

            var transGo = new GameObject("EnvironmentTransitionDome");
            transGo.transform.SetParent(transform, false);
            transition = transGo.AddComponent<VirtualEnvironmentTransition>();
            transition.Initialize();

            var glassGo = new GameObject("EnvironmentGlassCapture");
            glassGo.transform.SetParent(transform, false);
            glassCapture = glassGo.AddComponent<VirtualEnvironmentGlassCapture>();
            glassCapture.Initialize(EnvironmentRenderLayer);

            AttachEnvironmentLayerToMainCamera();
            WindowPassthroughController.EnsureCreated(transform);

            bool isPreview = IsPreviewSession();
            CodeRainEnabled = !isPreview && PlayerPrefs.GetInt(CodeRainKey, 0) == 1;
            filmLinkEnabled = isPreview || PlayerPrefs.GetInt(FilmLinkPrefsKey, 1) != 0;

            if (!isPreview)
            {
                string savedId = PlayerPrefs.GetString(ActiveEnvPrefsKey, VirtualEnvironmentDescriptor.PassthroughId);
                var saved = catalog.FindById(savedId);
                if (!saved && savedId == "on-air") saved = catalog.FindById("ktv");
                if (saved && saved.IsExternal && packages != null)
                {
                    if (packages.TryPreparePriorityStartup(saved.id))
                    {
                        RefreshEntries();
                        SelectEnvironment(saved.id, immediate: true, persist: saved.id != savedId);
                    }
                    else
                    {
                        restoreAfterScan = saved;
                    }
                }
                else if (saved && saved != activeDescriptor && Available(saved))
                    SelectEnvironment(saved.id, immediate: true, persist: saved.id != savedId);
                else if (!saved || !Available(saved))
                    PlayerPrefs.SetString(ActiveEnvPrefsKey, activeDescriptor.id);
            }
        }

        public SceneAvailability Status(VirtualEnvironmentDescriptor scene)
        {
            if (scene.isPassthrough) return SceneAvailability.Ready;
            if (packages != null) return packages.Status(scene.id);
            return scene.IsExternal && !Application.isEditor ? SceneAvailability.Missing : SceneAvailability.Ready;
        }

        public int TransferPercent(string id) => packages?.Percent(id) ?? 0;
        bool Available(VirtualEnvironmentDescriptor scene) => scene && Status(scene) == SceneAvailability.Ready;

        void RefreshEntries()
        {
            orderedEntries.Clear();
            optionalEntries.Clear();
            foreach (var scene in catalog.GetOrderedEntries())
            {
                var status = Status(scene);
                if (status == SceneAvailability.Ready) orderedEntries.Add(scene);
                else if (status != SceneAvailability.Hidden) optionalEntries.Add(scene);
            }
        }

        readonly HashSet<string> replacedPackages = new();
        readonly HashSet<string> tuningChangedPackages = new();

        void ApplyPackageChanges()
        {
            RefreshEntries();
            if (!Available(activeDescriptor) || !Available(targetDescriptor))
                ReturnToPassthrough(immediate: true);
            if (loadingDescriptor && !Available(loadingDescriptor)) RequestPrefab(null);
            if (packages != null && packages.TakeReplaced(replacedPackages))
            {
                if (loadingDescriptor && replacedPackages.Contains(loadingDescriptor.id) && prefabLoad != activeContent)
                    RequestPrefab(null);
                string reloadId = targetDescriptor && replacedPackages.Contains(targetDescriptor.id) ? targetDescriptor.id
                    : activeDescriptor && replacedPackages.Contains(activeDescriptor.id) ? activeDescriptor.id : null;
                if (!string.IsNullOrEmpty(reloadId))
                    ReturnToPassthrough(immediate: true, persist: false);
                foreach (var id in replacedPackages)
                {
#if ABPLAYER_PICO
                    transition?.ClearDrawn(id);
#endif
                    if (content.TryGetValue(id, out var cached))
                    {
                        cached.Release();
                        content.Remove(id);
                    }
                }
                if (!string.IsNullOrEmpty(reloadId) && Available(catalog.FindById(reloadId)))
                    SelectEnvironment(reloadId, immediate: true, persist: false);
            }
            if (packages != null && packages.TakeTuningChanged(tuningChangedPackages) &&
                activeDescriptor && !activeDescriptor.isPassthrough &&
                tuningChangedPackages.Contains(activeDescriptor.id))
            {
                var updated = VenueTuning.LoadEffective(packages.Root, activeDescriptor, activeContent?.BundledTuningJson);
                activeTuning = updated;
                if (activeAdapter is FixedVenueAdapter liveVenue)
                {
                    liveVenue.ApplyTuning(updated);
                    if (glassCapture && IsVirtualEnvironmentEffectivelyVisible && !RoomWindowsVisible)
                        glassCapture.BeginRefresh(ResolveEyePosition());
                }
                TuningChanged?.Invoke();
                Debug.Log($"[ABPlayerEnv] Hot-applied tuning for '{activeDescriptor.id}'");
            }
            if (restoreAfterScan)
            {
                var saved = restoreAfterScan;
                restoreAfterScan = null;
                if (Available(saved)) SelectEnvironment(saved.id, immediate: true, persist: false);
                else PlayerPrefs.SetString(ActiveEnvPrefsKey, activeDescriptor.id);
            }
            CatalogChanged?.Invoke();
        }

        const string FireworksKey = "ABPlayer.StarryLake.Fireworks";
        public bool LakeFireworks { get; private set; }
        public bool SupportsLakeFireworks => activeContent?.Lake != null && !IsTransitioning;

        internal void SetLakeFireworks(bool enabled)
        {
            LakeFireworks = enabled;
            if (!enabled) activeContent?.Lake?.Stop();
            if (!IsPreviewSession())
            {
                PlayerPrefs.SetInt(FireworksKey, enabled ? 1 : 0);
                PlayerPrefs.Save();
            }
        }

        public void SetCodeRainEnabled(bool enabled)
        {
            CodeRainEnabled = enabled;
            if (!IsPreviewSession()) PlayerPrefs.SetInt(CodeRainKey, enabled ? 1 : 0);
        }

        // Only the hovered destination is warmed. Dropping a request reference never
        // gives the old request permission to change the visible scene.
        public void WarmEnvironment(VirtualEnvironmentDescriptor next)
        {
            if (!Available(next) || next.isPassthrough || next == activeDescriptor || IsTransitioning) return;
            RequestPrefab(next);
#if ABPLAYER_PICO
            if (transition && activeDescriptor && !activeDescriptor.isPassthrough && !activeDescriptor.usesRoomWindows)
                transition.WarmStorage();
#endif
        }

        void RequestPrefab(VirtualEnvironmentDescriptor next, bool immediate = false)
        {
            if (loadingDescriptor == next && prefabLoad != null && (!immediate || next.IsExternal)) return;
            if (prefabLoad != activeContent) prefabLoad?.Release();
            prefabLoad = null;
            loadingDescriptor = next;
            if (!next || next.isPassthrough) return;
            if (!content.TryGetValue(next.id, out prefabLoad))
                content[next.id] = prefabLoad = new EnvironmentContent(next);
            prefabLoad.Begin(packages?.Root, immediate, packages?.ResolveBundlePath(next));
        }

        public bool SelectEnvironment(string id, bool immediate = false, bool persist = true)
        {
            if (!initialized) Initialize();
            var next = catalog.FindById(id);
            if (!next)
            {
                Debug.LogWarning($"[ABPlayerEnv] Unknown virtual environment id '{id}', falling back to passthrough.");
                next = catalog.GetDefaultPassthrough();
            }

            if (!Available(next)) return false;
            restoreAfterScan = null;
            if (targetDescriptor == next && (!immediate || !IsTransitioning)) return false;
            // All MR choices use the same live video layer. A dome sweep
            // between them would needlessly tear down the video aperture.
            if (!IsTransitioning && activeDescriptor.isPassthrough && next.isPassthrough)
                immediate = true;
            if (IsFixedVenueDescriptor(next) && activeDescriptor && !IsFixedVenueDescriptor(activeDescriptor))
                lastFreeScreenEnvironmentId = activeDescriptor.id;
            targetDescriptor = next;
            persistOnArrival = persist && !IsPreviewSession();
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
            measuring = true;
            requestedAt = Time.realtimeSinceStartupAsDouble;
            readyAt = capturingAt = capturedAt = 0;
            peakFrame = loadPeak = firstDrawPeak = 0;
            firstDrawFrame = -1;
            Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, this,
                "[ABPlayerEnv] request from={0} to={1} warmed={2} queued={3} pipelines={4}", activeDescriptor.id, next.id,
                loadingDescriptor == next && prefabLoad != null && !prefabLoad.Loading, transition && transition.IsTransitioning,
                transition ? transition.WarmedStates : 0);
#endif

            skipReveal = immediate || IsInPanoMode() || !transition || !Application.isPlaying;
            if (skipReveal)
            {
                if (transition) transition.Stop();
                RequestPrefab(next == activeDescriptor ? null : next, true);
                if (prefabLoad != null && prefabLoad.Loading) return true;
                if (next != activeDescriptor)
                    ApplyEnvironmentCore(next, prefabLoad?.Prefab);
                RequestPrefab(null);
                FinishSelection();
                return true;
            }

            if (next == activeDescriptor && !transition.IsTransitioning)
            {
                transition.DiscardSource();
                RequestPrefab(null);
                FinishSelection();
                return true;
            }
            if (!transition.IsTransitioning && next.isPassthrough) transition.DiscardSource();
            RequestPrefab(next == activeDescriptor ? null : next);
            EnvironmentChanged?.Invoke(activeDescriptor);
            return true;
        }

        void FinishSelection()
        {
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
            using var finish = new FieldDebug.PicoFieldTrace.Stage("environment.arrival");
            if (measuring)
            {
                measuring = false;
                Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, this,
                    "[ABPlayerEnv] arrived id={0} totalMs={1:F1} peakFrameMs={2:F1} loadPeakMs={3:F1} firstDrawPeakMs={4:F1}",
                    activeDescriptor.id, (Time.realtimeSinceStartupAsDouble-requestedAt)*1000,
                    peakFrame*1000, loadPeak*1000, firstDrawPeak*1000);
            }
#endif
            SetScreenReplacement(false);
            if (persistOnArrival && targetDescriptor == activeDescriptor)
            {
                PlayerPrefs.SetString(ActiveEnvPrefsKey, activeDescriptor.id);
                persistOnArrival = false;
            }
            EnvironmentChanged?.Invoke(activeDescriptor);
        }

        // One owner for the requested, displayed and in-flight destinations. A new
        // click during a sweep replaces the queued destination, never its completion.
        bool TickTransition()
        {
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
            if (measuring)
            {
                float frame = Time.unscaledDeltaTime;
                if (frame >= .045f && glassCapture)
                {
                    // deltaTime describes the previous frame. Include the age
                    // for drivers reporting a render-thread stall one tick late.
                    Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, this,
                        "[ABPlayerEnv] slow id={0} ms={1:F1} drawAge={2} sweep={3:F2} capture={4} face={5} age={6} submitMs={7:F2}",
                        activeDescriptor.id, frame*1000, firstDrawFrame < 0 ? -1 : Time.frameCount-firstDrawFrame,
                        transition.NormalizedProgress, glassCapture.LastCaptureGlass ? "glass" : "source",
                        glassCapture.LastFace, Time.frameCount-glassCapture.LastCaptureFrame, glassCapture.LastSubmitMs);
                }
                peakFrame = Mathf.Max(peakFrame, frame);
                if (readyAt == 0) loadPeak = Mathf.Max(loadPeak, frame);
                if (firstDrawFrame >= 0 && Time.frameCount - firstDrawFrame <= 3)
                    firstDrawPeak = Mathf.Max(firstDrawPeak, frame);
            }
#endif
            if (transition.IsTransitioning)
            {
                var destination = transition.Destination;
                if (destination == activeDescriptor && activeAdapter && !activeAdapter.PrepareReveal()) return true;
                if (!transition.Advance(destination != targetDescriptor)) return false;
                if (destination.isPassthrough && destination == targetDescriptor) ApplyEnvironmentCore(destination, null);
                if (activeDescriptor == targetDescriptor) FinishSelection();
                else SetScreenReplacement(false); // A queued destination may still be loading.
                return false;
            }

            var next = targetDescriptor;
            if (next == activeDescriptor) return false;
            bool loading = prefabLoad != null && prefabLoad.Loading;
            bool needsSnapshot = !skipReveal && !next.isPassthrough && !activeDescriptor.isPassthrough && !activeDescriptor.usesRoomWindows;
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
            if (!loading && readyAt == 0) readyAt = Time.realtimeSinceStartupAsDouble;
#endif
#if ABPLAYER_PICO
            // The outgoing world remains live while loading. Use the same
            // frames to collect its six faces instead of starting after I/O.
            if (needsSnapshot)
            {
#if ABPLAYER_FIELD_DEBUG
                double now = Time.realtimeSinceStartupAsDouble;
#endif
                bool complete = transition.PrepareSource(glassCapture, ResolveEyePosition(), loading);
#if ABPLAYER_FIELD_DEBUG
                if (!complete)
                {
                    if (capturingAt == 0 || capturedAt != 0) capturingAt = now;
                    capturedAt = 0;
                }
                else if (capturedAt == 0 && capturingAt > 0) capturedAt = now;
#endif
                if (!complete) return true;
            }
            if (loading) return true;
#else
            if (loading) return false;
#endif
            var prefab = prefabLoad?.Prefab;
            if (!next.isPassthrough && !prefab)
            {
                Debug.LogError($"[ABPlayerEnv] Failed to load '{next.id}'. Keeping '{activeDescriptor.id}'.");
                targetDescriptor = activeDescriptor;
                transition.DiscardSource();
                RequestPrefab(null);
                FinishSelection();
                return false;
            }

#if !ABPLAYER_PICO
            if (needsSnapshot && !transition.PrepareSource(glassCapture, ResolveEyePosition())) return true;
#endif

            float transitionFloorY = ResolveFloorY(prefab);
            bool started = !skipReveal && transition.Begin(activeDescriptor, next,
                ResolveTransitionOriginDirection(), transitionFloorY, CodeRainEnabled);
            if (started && (activeAdapter is FixedVenueAdapter ||
                (prefab && (next.Creator?.fixedScreen ?? prefab.TryGetComponent<FixedVenueAdapter>(out _)))))
            {
#if ABPLAYER_PICO
                // Scene video is drawn after the transition dome. Both venues
                // use the same live texture and exchange renderers in this tick.
                // Only the separate photo presenter needs the replacement mask.
                SetScreenReplacement(CatalogHomeView.Instance?.IsPhotoOpen == true);
#else
                SetScreenReplacement(true);
#endif
            }
            // During a return the live world remains under the mask until it is
            // completely transparent. Enter and cross reveal the real target at once.
            if (!next.isPassthrough || !started) ApplyEnvironmentCore(next, prefab);
            RequestPrefab(null);
            if (!started) FinishSelection();
            return true;
        }

        float ResolveFloorY(GameObject targetPrefab = null)
        {
            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            Transform head = rig && rig.centerEyeAnchor ? rig.centerEyeAnchor : (Camera.main ? Camera.main.transform : null);
            Transform trackingSpace = rig ? rig.trackingSpace : null;
            Vector3 headPos = head ? head.position : new Vector3(0f, 1.55f, 0f);
            float floorY = trackingSpace && (headPos.y - trackingSpace.position.y) > 0.65f
                ? trackingSpace.position.y
                : headPos.y - 1.55f;
            if (targetPrefab && targetPrefab.TryGetComponent(out VirtualEnvironmentAdapter targetAdapter) &&
                targetAdapter.MinimumEyeHeight > 0f)
            {
                floorY = Mathf.Min(floorY, headPos.y - targetAdapter.MinimumEyeHeight);
            }
            return floorY;
        }

        Vector3 ResolveTransitionOriginDirection()
        {
            Vector3 eyePos = ResolveEyePosition();
            var screen = Relighted.GetScreenTransform();
            bool screenShown = player && player.HasFrame && !player.IsPanoMode.Value &&
                !Relighted.GetNotInFeedOrJustSwitchedToAFeedButNoVideoPlaying();
            if (screen && screenShown)
            {
                Vector3 toScreen = screen.position - eyePos;
                if (toScreen.sqrMagnitude > 0.04f)
                    return toScreen.normalized;
            }

            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            Transform head = rig && rig.centerEyeAnchor ? rig.centerEyeAnchor : (Camera.main ? Camera.main.transform : null);
            if (head && head.forward.sqrMagnitude > 1e-4f)
                return head.forward.normalized;
            return Vector3.forward;
        }

        public void SetFilmLinkEnabled(bool enabled, bool persist = true)
        {
            if (filmLinkEnabled == enabled) return;
            filmLinkEnabled = enabled;
            if (persist && !IsPreviewSession())
            {
                PlayerPrefs.SetInt(FilmLinkPrefsKey, enabled ? 1 : 0);
                PlayerPrefs.Save();
            }
            if (!enabled)
            {
                creatorMotion?.StopMood();
                filmSampler?.ReleaseMirror();
#if ABPLAYER_PICO
                filmLight.Stop();
#endif
            }
            if (activeAdapter)
                activeAdapter.OnFilmLinkChanged(enabled);
            FilmLinkChanged?.Invoke(enabled);
        }

        public bool ReturnToFreeScreen(bool immediate = false, bool persist = true)
        {
            if (!initialized) Initialize();
            if (!IsTargetFixedVenue && !FixedVenueAdapter.IsSeated && !FixedVenueAdapter.Current)
                return false;
            var target = !string.IsNullOrEmpty(lastFreeScreenEnvironmentId)
                ? catalog.FindById(lastFreeScreenEnvironmentId)
                : null;
            if (!Available(target) || IsFixedVenueDescriptor(target))
                target = catalog.GetDefaultPassthrough();
            return SelectEnvironment(target.id, immediate, persist);
        }

        public bool ReturnToPassthrough(bool immediate = false, bool persist = true) =>
            SelectEnvironment(VirtualEnvironmentDescriptor.PassthroughId, immediate, persist);

        Vector3 roam;
        public bool CanRoam => activeEnvironmentInstance && activeDescriptor && !activeDescriptor.isPassthrough &&
            !activeDescriptor.usesRoomWindows && !hiddenForPano && !IsTransitioning;

        // Move the scenery in local increments. Never move tracking space or the input surface.
        internal void StepViewer(Vector3 direction)
        {
            if (!CanRoam) return;
            var next = direction == Vector3.zero ? Vector3.zero : roam + direction * .2f;
            next.x = Mathf.Clamp(next.x, -1.4f, 1.4f);
            next.y = Mathf.Clamp(next.y, -.6f, .6f);
            next.z = Mathf.Clamp(next.z, -1.4f, 1.4f);
            if (next == roam) return;
            if (activeAdapter is FixedVenueAdapter venue)
            {
                if (next.z > roam.z && next.z > 0 && venue.panel &&
                    venue.panel.transform.localPosition.z + venue.RoomOffset.z - (next.z - roam.z)
                    < FixedVenueAdapter.ControlsDistance + .1f) return;
                venue.SetRoam(next);
            }
            else
            {
                var root = activeEnvironmentInstance.transform;
                root.position += root.rotation * (roam - next);
            }
            roam = next;
            if (glassCapture && IsVirtualEnvironmentEffectivelyVisible)
                glassCapture.BeginRefresh(ResolveEyePosition());
        }

        public void RefreshAnchorToCurrentViewer()
        {
            if (!activeEnvironmentInstance) return;
            PositionEnvironmentUnderViewer(activeEnvironmentInstance.transform, useViewerForward: true);
            if (activeAdapter is GenericVirtualEnvironmentAdapter adapter)
            {
                var eye = ResolveEyePosition();
                adapter.Windows?.Recenter(eye, activeEnvironmentInstance.transform.forward);
                adapter.Dome?.Recenter(eye);
            }
            if (glassCapture && IsVirtualEnvironmentEffectivelyVisible && !RoomWindowsVisible && activeDescriptor)
                glassCapture.BeginRefresh(ResolveEyePosition());
        }

        void ApplyEnvironmentCore(VirtualEnvironmentDescriptor next, GameObject prefab)
        {
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
            double begin = Time.realtimeSinceStartupAsDouble;
            lastLevel = -1;
#endif
            if (!next.isPassthrough && !prefab)
            {
                Debug.LogError($"[ABPlayerEnv] Missing prefab for '{next.id}'. Keeping '{activeDescriptor.id}'.");
                targetDescriptor = activeDescriptor;
                return;
            }

            // Carry the recentered seat across rooms. Each room owns its screen pose.
            Pose? seat = null;
            if (activeAdapter is FixedVenueAdapter previous && FixedVenueAdapter.IsSeated &&
                prefab && (next.Creator?.fixedScreen ?? prefab.TryGetComponent<FixedVenueAdapter>(out _)))
            {
                previous.SwitchingSeats = true;
                seat = new Pose(previous.SeatPosition, previous.transform.rotation);
            }
            UnloadActiveInstance();
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
            double unloaded = Time.realtimeSinceStartupAsDouble;
#endif
            activeContent = next.isPassthrough ? null : prefabLoad;
            activeDescriptor = next;
            roam = Vector3.zero;
            hiddenForPano = IsInPanoMode();

            if (next.isPassthrough)
            {
                lastFreeScreenEnvironmentId = next.id;
                filmSampler?.ReleaseMirror();
                glassCapture?.ReleaseRenderTextures();
                SpatialAudioBridge.ClearEnvironmentReverb();
                Debug.Log($"[ABPlayerEnv] Active: {next.id} (passthrough=True)");
                return;
            }
            if (!(next.Creator?.fixedScreen ?? prefab.TryGetComponent<FixedVenueAdapter>(out _)))
                lastFreeScreenEnvironmentId = next.id;

            if (!next.requiresFilmMirrorTexture) filmSampler?.ReleaseMirror();
            AttachEnvironmentLayerToMainCamera();

            activeEnvironmentInstance = Instantiate(prefab, transform);
            if (next.Creator?.fixedScreen == true) CreatorScenes.BindFixed(activeEnvironmentInstance);
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
            double cloned = Time.realtimeSinceStartupAsDouble;
#endif
            activeEnvironmentInstance.name = "Env_" + next.id;
            if (seat is Pose anchor)
                activeEnvironmentInstance.transform.SetPositionAndRotation(anchor.position, anchor.rotation);
            else
                PositionEnvironmentUnderViewer(activeEnvironmentInstance.transform);

            activeAdapter = activeEnvironmentInstance.GetComponent<VirtualEnvironmentAdapter>();
            if (!activeAdapter)
                activeAdapter = activeEnvironmentInstance.GetComponentInChildren<VirtualEnvironmentAdapter>(true);
            if (!activeAdapter)
                activeAdapter = activeEnvironmentInstance.AddComponent<GenericVirtualEnvironmentAdapter>();
            var bundled = activeContent?.BundledTuningJson;
            var sidecar = VenueTuning.TryReadSidecar(packages?.Root, next);
            // The built-in KTV uses SceneKit's media and mirror uniforms.
            if (next.Creator != null || next.id == "ktv")
            {
                activeAdapter.bundledAmbience = activeContent?.CreatorLoop;
                creatorMotion = new CreatorScenes.Motion(activeEnvironmentInstance, bundled, sidecar);
                sceneAudio = activeContent?.AttachAudio(activeEnvironmentInstance);
            }

            activeAdapter.NormalizeRenderQueuesAndLayers(EnvironmentRenderLayer);

            var tuning = VenueTuning.Resolve(bundled, sidecar);
            activeTuning = tuning;
            var ctx = new EnvironmentEnterContext(next, activeEnvironmentInstance.transform, this, tuning);
            activeAdapter.OnEnvironmentEnter(in ctx);
            activeAdapter.OnFilmLinkChanged(filmLinkEnabled);
#if ABPLAYER_PICO
            // The sea can start as a dome before its window scan arrives. Keep
            // those first draws under the cover too. External creator bundles bring
            // custom shaders absent from the built-in pipeline cache, so stage their
            // cold draws as well while never deferring the movie panel in a fixed
            // venue. Crystal Grotto owns its own arrival wave.
            if (transition && transition.Destination == next &&
                (next.IsExternal ||
                 activeAdapter is MistMeadowAdapter || activeAdapter is MistMeadowWheatAdapter ||
                 activeAdapter is CloudSeaAdapter || activeAdapter is ObsidianLakeAdapter ||
                 activeAdapter is PelagicAdapter))
            {
                Renderer excludedPanel = activeAdapter is FixedVenueAdapter fixedVenue ? fixedVenue.panel : null;
                transition.StageMaterials(activeEnvironmentInstance, excludedPanel);
            }
#endif
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
            firstDrawFrame = Time.frameCount;
            double capture = capturedAt > 0 ? capturedAt - capturingAt : 0;
            double overlap = capturedAt > 0 ? System.Math.Max(0, System.Math.Min(readyAt, capturedAt) - capturingAt) : 0;
            Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, this,
                "[ABPlayerEnv] switch id={0} first={1} waitMs={2:F1} captureMs={3:F1} unloadMs={4:F1} cloneMs={5:F1} setupMs={6:F1} overlapMs={7:F1}",
                next.id, entered.Add(next.id), readyAt > 0 ? (readyAt-requestedAt)*1000 : -1,
                capture*1000, (unloaded-begin)*1000, (cloned-unloaded)*1000,
                (Time.realtimeSinceStartupAsDouble-cloned)*1000, overlap*1000);
#endif
            Debug.Log($"[ABPlayerEnv] Active: {next.id} (passthrough=False)");

            if (hiddenForPano)
            {
                activeEnvironmentInstance.SetActive(false);
                activeAdapter.OnEnvironmentPausedForPano(true);
            }

            ApplyVisibleReverb();
            TuningChanged?.Invoke();

            glassSuppressedForWindows = RoomWindowsVisible;
            if (!hiddenForPano && glassCapture && !glassSuppressedForWindows)
                glassCapture.BeginEnvironmentCapture(ResolveEyePosition());
            else if (glassCapture && glassSuppressedForWindows)
                glassCapture.ReleaseRenderTextures();
        }

        void ApplyVisibleReverb()
        {
            if (IsVirtualEnvironmentEffectivelyVisible && activeDescriptor.TryGetReverbProfile(out var reverb))
                SpatialAudioBridge.SetEnvironmentReverb(reverb);
            else
                SpatialAudioBridge.ClearEnvironmentReverb();
        }

        void UnloadActiveInstance()
        {
#if ABPLAYER_PICO
            filmLight.Stop();
#endif
            if (activeAdapter)
            {
                try { activeAdapter.OnEnvironmentExit(); }
                catch (Exception ex) { Debug.LogException(ex); }
                activeAdapter = null;
            }
            activeTuning = null;
            if (activeEnvironmentInstance)
            {
                activeEnvironmentInstance.SetActive(false);
                if (Application.isPlaying) Destroy(activeEnvironmentInstance);
                else DestroyImmediate(activeEnvironmentInstance);
                activeEnvironmentInstance = null;
            }
            creatorMotion?.StopMood();
            if (creatorMotion != null) CreatorScenes.ClearMirror();
            creatorMotion = null;
            sceneAudio = null;
            if (activeDescriptor && activeDescriptor.IsExternal) ambience.Stop();
            activeContent?.Release();
            activeContent = null;
        }

        void Update()
        {
            if (!initialized) return;
            if (packages != null && !Application.isEditor &&
                packages.Tick(Time.unscaledTime, EnvironmentDockButton.Instance?.Popup?.IsOpen == true, ref catalog))
                ApplyPackageChanges();
            if (!player) player = MyVulkanSurfacePlugin.Instance;
            if (!passthroughRelight && Relighted.Instance)
                passthroughRelight = Relighted.Instance.GetComponentInChildren<PassThroughRelight>(true);

            bool inPano = IsInPanoMode();
            if (inPano != hiddenForPano)
            {
                hiddenForPano = inPano;
                if (inPano && IsTransitioning)
                    SelectEnvironment(targetDescriptor.id, immediate: true, persist: persistOnArrival);

                if (activeEnvironmentInstance)
                    activeEnvironmentInstance.SetActive(!inPano);
                if (activeAdapter)
                    activeAdapter.OnEnvironmentPausedForPano(inPano);
                ApplyVisibleReverb();

                if (inPano)
                {
#if ABPLAYER_PICO
                    if (transition) transition.DiscardSource();
                    filmLight.Stop();
#endif
                    filmSampler?.ReleaseMirror();
                    glassCapture?.ReleaseRenderTextures();
                }
                else if (IsVirtualEnvironmentEffectivelyVisible && !RoomWindowsVisible && glassCapture && activeDescriptor)
                {
                    glassCapture.BeginEnvironmentCapture(ResolveEyePosition());
                }
            }

            bool audible = IsVirtualEnvironmentEffectivelyVisible && SpatialAudioBridge.AmbienceEnabled && !LoungeHost.IsPlayingAudio;
            var loop = audible ? ActiveAmbience : null;
            if (!loop && !ambience.HasClip && sceneAudio == null) return;
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
            using var audioTick = new FieldDebug.PicoFieldTrace.Stage("environment.audio");
#endif
            var playback = PlayerApp.GetVideoPlayerManager();
            float volume = player ? player.PlaybackVolume : 1f;
            if ((playback && playback.IsSuspended) || volume <= 0f)
            {
                sceneAudio?.Tick(0, false);
                ambience.Suspend(loop);
                return;
            }
            bool duck = (playback && playback.HasPlaybackIntent) || (player && player.IsPlaying.Value);
            sceneAudio?.Tick(audible && !IsTransitioning ? volume * SpatialAudioBridge.AmbienceGain : 0f, duck);
            if (duck && loop && sceneAudio is { ambienceDuringVideo: > 0 })
            {
                volume *= sceneAudio.ambienceDuringVideo;
                duck = false;
            }
            ambience.Tick(gameObject, loop, duck, volume, Time.unscaledDeltaTime, SpatialAudioBridge.AmbienceGain);
        }

#if ABPLAYER_PICO
        PlaybackLighting playbackLighting;
        float playbackBlend;
        float lastBrowsingLight = -1f;
        internal static float PlaybackLightBlend => instance ? instance.playbackBlend : 0f;

        internal static void ConfigureLighting(ref EnvironmentFilmFrame frame, VirtualEnvironmentDescriptor scene,
            float playback, bool inViewer)
        {
            // Ocean windows change the stencil, not the virtual sea's lighting.
            // A late scan can open or close them without changing the descriptor.
            if (!scene.isPassthrough && scene.id != ScreeningRoom.Id && scene.id != "skyline")
                frame.ApplyPlaybackLighting(playback, scene);
            else if (!scene.isPassthrough)
            {
                float catalog = BrightnessController.DEFAULT_BRIGHTNESS * Relighted.GetBrowsingEnvironmentLight();
                frame.EnvironmentBrightness = Mathf.Lerp(catalog, frame.EnvironmentBrightness, playback);
                frame.ImmersiveRelightBlend *= playback;
                frame.ImmersiveRelightEnabled &= playback > 0f;
            }
            else if (!inViewer && !frame.HasVideo && !frame.PhotoSource)
            {
                frame.EnvironmentBrightness = BrightnessController.DEFAULT_BRIGHTNESS;
                frame.ImmersiveRelightEnabled = false;
                frame.ImmersiveRelightBlend = 0f;
            }
        }

        internal struct PlaybackLighting
        {
            bool started;
            float progress;

            // Wait for the first visible frame. A pause, seek, next episode or
            // decoder swap inside the player must not turn the lights back on.
            internal float Step(bool inViewer, bool hasImage, float delta)
            {
                started = hasImage || (started && inViewer);
                progress = Mathf.MoveTowards(progress, started ? 1f : 0f, Mathf.Clamp(delta, 0f, .05f) / .65f);
                return Mathf.SmoothStep(0f, 1f, progress);
            }
        }
#else
        internal static float PlaybackLightBlend => 1f;
#endif

        void LateUpdate()
        {
            if (!initialized) return;
            if (hiddenForPano)
            {
                activeContent?.Lake?.Stop();
                if (skipReveal && IsTransitioning) TickTransition();
                return;
            }
            bool captureBusy = IsTransitioning && TickTransition();
            if (!player) player = MyVulkanSurfacePlugin.Instance;
            var home = CatalogHomeView.Instance;
            bool photoOpen = home && home.IsPhotoOpen;
            var photoSource = photoOpen ? home.PhotoLightSource : null;
            bool hasVideo = !photoOpen && player && player.HasFrame && player.VideoTexture &&
                !Relighted.GetNotInFeedOrJustSwitchedToAFeedButNoVideoPlaying();
            bool inViewer = photoOpen || PlayerApp.GetViewModel()?.CurrentView.Value?.IsFeedStream == true;
            if (activeEnvironmentInstance && activeContent?.Lake is StarryLakeShow lake)
            {
                var session = PlayerApp.GetVideoPlayerManager();
                bool busy = !IsVirtualEnvironmentEffectivelyVisible || IsTransitioning ||
                    (session && (session.HasPlaybackIntent || session.IsSuspended)) || (player && player.IsPlaying.Value);
                bool idle = StarryLakeShow.CanPlay(LakeFireworks, inViewer, hasVideo || photoSource, busy);
                float gain = SpatialAudioBridge.AmbienceEnabled && !LoungeHost.IsPlayingAudio
                    ? SpatialAudioBridge.AmbienceGain * (player ? player.PlaybackVolume : 1f) : 0f;
                lake.Tick(activeEnvironmentInstance.transform, LakeFireworks, idle, gain, Time.unscaledDeltaTime, activeContent);
            }
            bool restoreCatalogGlass = false;
#if ABPLAYER_PICO
            // Keep the envelope current even if the viewer switches to a
            // virtual room from passthrough halfway through a movie.
            bool wasLitForPlayback = playbackBlend > 0f;
            playbackBlend = playbackLighting.Step(inViewer, hasVideo || photoSource, Time.unscaledDeltaTime);
            restoreCatalogGlass = wasLitForPlayback && playbackBlend == 0f;
#endif
            if (!IsVirtualEnvironmentEffectivelyVisible || !activeDescriptor)
            {
#if ABPLAYER_PICO
                filmLight.Stop();
#endif
                return;
            }

            if (!passthroughRelight && Relighted.Instance)
                passthroughRelight = Relighted.Instance.GetComponentInChildren<PassThroughRelight>(true);

            var screen = Relighted.GetScreenTransform();
            if (photoOpen)
            {
                screen = FixedVenueAdapter.IsSeated
                    ? FixedVenueAdapter.Screen
                    : home.PhotoScreenTransform;
            }

            RenderTexture mirror = null;
            int mirrorWidth = 0;
            float mirrorAverageLod = 0f;

            if ((hasVideo || photoSource) && filmLinkEnabled && activeDescriptor.supportsFilmLink && activeDescriptor.requiresFilmMirrorTexture)
            {
                if (filmSampler != null && filmSampler.Sample(player, activeDescriptor.filmMirrorSize, photoSource))
                {
                    mirror = filmSampler.Texture;
                    mirrorWidth = filmSampler.Width;
                    mirrorAverageLod = filmSampler.AverageLod;
                }
            }

            Color ambient = passthroughRelight ? passthroughRelight.AmbientTint : Color.black;
            float luma = hasVideo && filmLinkEnabled
                ? (passthroughRelight ? passthroughRelight.VideoEnergy : (0.2126f * ambient.r + 0.7152f * ambient.g + 0.0722f * ambient.b))
                : 0f;

            Vector3 center = Vector3.zero;
            Vector3 rightHalf = Vector3.right;
            Vector3 upHalf = Vector3.up;
            if (screen)
            {
                Vector3 lossy = screen.lossyScale;
                center = screen.position;
                rightHalf = screen.right * (lossy.x * 0.5f);
                upHalf = screen.up * (lossy.y * 0.5f);
            }

            var sync = Relighted.GetSyncShaderVariable();
            bool immersiveRelight = Relighted.GetImmersiveRelightMode();
            float relightBlend = sync ? Mathf.Clamp01(sync.CurrentRelightBlend) : (immersiveRelight ? 1f : 0f);
            float envBrightness = Mathf.Clamp01(Relighted.GetExternalIntensity());
            if (photoOpen && !FixedVenueAdapter.IsSeated && sync)
                envBrightness *= Mathf.Lerp(1f, 0.55f, Mathf.Clamp01(sync.CurrentImmersive));

            var frame = new EnvironmentFilmFrame
            {
                HasVideo = hasVideo,
                PhotoSource = photoSource,
                FilmLinkEnabled = filmLinkEnabled && activeDescriptor.supportsFilmLink,
                FilmMirrorTexture = mirror,
                FilmMirrorWidth = mirrorWidth,
                FilmMirrorAverageLod = mirrorAverageLod,
                ScreenTransform = screen,
                ScreenCenter = center,
                ScreenRightHalf = rightHalf,
                ScreenUpHalf = upHalf,
                AmbientColor = ambient,
                Luminance = luma,
                EnvironmentBrightness = envBrightness,
                ImmersiveRelightEnabled = immersiveRelight,
                ArrivalProgress = transition && transition.Destination == activeDescriptor
                    ? transition.NormalizedProgress : 1f,
                ImmersiveRelightBlend = relightBlend
            };

#if ABPLAYER_PICO
            ConfigureLighting(ref frame, activeDescriptor, playbackBlend, inViewer);
            filmLight.Tick(player, in frame, activeDescriptor.id == "emberlake");
            frame.UnfilteredVideo = filmLight.UnfilteredVideo;
#if ABPLAYER_FIELD_DEBUG
            TraceLighting(in frame, envBrightness);
#endif
#endif
            if (creatorMotion != null)
            {
                bool playingFilm = hasVideo && player && player.IsPlaying.Value;
                float seconds = hasVideo && player ? player.PositionMs * .001f : 0;
                CreatorScenes.Publish(in frame, playingFilm, seconds,
                    hasVideo && player ? Mathf.Max(0, player.currentTrackedDurationMs * .001f) : 0);
                creatorMotion.Tick(in frame, playingFilm, seconds);
            }
            if (activeAdapter)
                activeAdapter.OnEnvironmentFrame(in frame);

            // A delayed room scan can swap the dome and passthrough without an environment change.
            bool showingWindows = RoomWindowsVisible;
            bool browsingLightChanged = false;
#if ABPLAYER_PICO
            float browsingLight = Relighted.GetBrowsingEnvironmentLight();
            browsingLightChanged = lastBrowsingLight >= 0f && !Mathf.Approximately(lastBrowsingLight, browsingLight);
            lastBrowsingLight = browsingLight;
#endif
            // Replace all six faces and discard the panel's dim history once the lights settle.
            if (glassCapture && (showingWindows != glassSuppressedForWindows || (restoreCatalogGlass && !showingWindows)))
            {
                glassSuppressedForWindows = showingWindows;
                if (showingWindows) glassCapture.ReleaseRenderTextures();
                else glassCapture.BeginEnvironmentCapture(ResolveEyePosition());
            }
            else if (browsingLightChanged && PlaybackLightBlend == 0f && glassCapture && !showingWindows)
            {
                glassCapture.BeginRefresh(ResolveEyePosition());
            }
            if (glassCapture && !captureBusy && !showingWindows)
            {
                var fixedRoom = activeAdapter as FixedVenueAdapter;
                if (fixedRoom && IsTransitioning) return;
                bool hasConsumer = (Time.frameCount - lastGlassConsumerFrame) <= 2;
#if ABPLAYER_PICO
                // TryGetEnvironmentGlassFeed records demand even before a
                // first capture exists. Avoid six extra draws when no glass
                // panel is present, especially on first entry into a scene.
                if (!hasConsumer || (transition && transition.IsTransitioning && transition.NormalizedProgress < .2f)) return;
                // Keep first and explicit captures. Refresh exposure once the house lights settle.
                bool allowSteady = !IsTransitioning && !(fixedRoom && frame.PlaybackBlend is > 0f and < 1f);
#else
                bool allowSteady = hasConsumer && !PassthroughFrostedPanel.IsHeadMovingNow();
#endif
                bool dynamicLight = hasVideo && filmLinkEnabled && activeDescriptor.supportsFilmLink;
#if ABPLAYER_PICO && ABPLAYER_FIELD_DEBUG
                using var glassTick = new FieldDebug.PicoFieldTrace.Stage("environment.glass");
#endif
                glassCapture.Tick(ResolveEyePosition(), activeDescriptor.glassExposure, allowSteady, dynamicLight,
                    fixedRoom ? fixedRoom.SteadyExposure : -1f);
            }
        }

        void PositionEnvironmentUnderViewer(Transform envRoot, bool useViewerForward = false)
        {
            if (!envRoot) return;
            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            Transform head = rig && rig.centerEyeAnchor ? rig.centerEyeAnchor : (Camera.main ? Camera.main.transform : null);
            Transform trackingSpace = rig ? rig.trackingSpace : null;

            Vector3 headPos = head ? head.position : new Vector3(0f, 1.55f, 0f);
            float floorY = trackingSpace && (headPos.y - trackingSpace.position.y) > 0.65f
                ? trackingSpace.position.y
                : headPos.y - 1.55f;

            Vector3 forward = !useViewerForward && transition && transition.IsTransitioning
                ? ResolveTransitionOriginDirection() : (head ? head.forward : Vector3.forward);
            Vector3 flatForward = Vector3.ProjectOnPlane(forward, Vector3.up);
            if (flatForward.sqrMagnitude < 1e-4f) flatForward = Vector3.forward;
            Quaternion yaw = Quaternion.LookRotation(flatForward.normalized, Vector3.up);

            if (envRoot.TryGetComponent(out FixedVenueAdapter venue)) floorY = headPos.y - FixedVenueAdapter.EyeHeight;
            else if (envRoot.TryGetComponent(out VirtualEnvironmentAdapter envAdapter) && envAdapter.MinimumEyeHeight > 0f)
                floorY = Mathf.Min(floorY, headPos.y - envAdapter.MinimumEyeHeight);
            Vector3 offset = yaw * (venue ? venue.RoomOffset : -roam);
            envRoot.SetPositionAndRotation(new Vector3(headPos.x, floorY, headPos.z) + offset, yaw);
            if (venue) venue.AlignControls();
            envRoot.localScale = Vector3.one;
        }

        Vector3 ResolveEyePosition()
        {
            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            if (rig && rig.centerEyeAnchor) return rig.centerEyeAnchor.position;
            return Camera.main ? Camera.main.transform.position : new Vector3(0f, 1.55f, 0f);
        }

        void AttachEnvironmentLayerToMainCamera()
        {
            if (!mainCamera)
            {
                var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
                if (rig && rig.centerEyeAnchor) mainCamera = rig.centerEyeAnchor.GetComponent<Camera>();
                if (!mainCamera) mainCamera = Camera.main;
            }
            if (!mainCamera) return;
            int bit = 1 << EnvironmentRenderLayer;
            if ((mainCamera.cullingMask & bit) == 0)
            {
                mainCamera.cullingMask |= bit;
                mainCameraAddedLayerMask |= bit;
            }
        }

        bool IsInPanoMode() => player && player.IsPanoMode != null && player.IsPanoMode.Value;

        static bool IsPreviewSession()
        {
#if ABPLAYER_PICO && UNITY_ANDROID && DEVELOPMENT_BUILD
            if (!string.IsNullOrEmpty(XrReplay.FixtureOrigin)) return true;
#endif
            var net = PlayerApp.GetNetworkManager();
            return net != null && net.Connections != null && net.Connections.IsPreview;
        }

        void OnEnable()
        {
            if (initialized && instance == this) ApplyVisibleReverb();
        }

        void OnDisable()
        {
            sceneAudio?.Tick(0, false);
            activeContent?.Lake?.Stop();
            ambience.Stop();
#if ABPLAYER_PICO
            filmLight.Dispose();
#endif
            if (instance == this) SpatialAudioBridge.ClearEnvironmentReverb();
        }

        void OnDestroy()
        {
            SetScreenReplacement(false);
            RequestPrefab(null);
            UnloadActiveInstance();
            if (catalog && (catalog.hideFlags & HideFlags.DontSave) == HideFlags.DontSave)
            {
                foreach (var scene in catalog.environments) if (scene && scene.Creator != null) Destroy(scene);
                Destroy(catalog);
            }
            filmSampler?.Dispose();
            filmSampler = null;
            if (mainCamera && mainCameraAddedLayerMask != 0)
            {
                mainCamera.cullingMask &= ~mainCameraAddedLayerMask;
                mainCameraAddedLayerMask = 0;
            }
            if (instance == this)
            {
                SpatialAudioBridge.ClearEnvironmentReverb();
                instance = null;
            }
        }

        /// <summary>
        /// Fallback adapter for purely static virtual environments without film linkage scripts.
        /// </summary>
        sealed class GenericVirtualEnvironmentAdapter : VirtualEnvironmentAdapter
        {
            internal CreatorWallWindows Windows { get; private set; }
            internal OceanWindows Dome { get; private set; }
            internal bool CanDrawCreatorLight => Dome != null ? Dome.Openings > 0 : Windows == null || Windows.AnyOpen;
            public override void OnEnvironmentEnter(in EnvironmentEnterContext context)
            {
                if (context.Descriptor.Creator?.roomRelight == true)
                {
                    var eye = context.Manager.ResolveEyePosition();
                    Dome = OceanWindows.BindDome(transform, eye);
                    if (Dome == null) Windows = CreatorWallWindows.Bind(transform, eye);
                }
            }
            public override void OnEnvironmentFrame(in EnvironmentFilmFrame frame)
            {
                Windows?.Tick();
                Dome?.Tick();
            }
            public override void OnEnvironmentExit()
            {
                Dome?.Dispose();
                Dome = null;
                Windows?.Dispose();
                Windows = null;
            }
        }
    }
}
