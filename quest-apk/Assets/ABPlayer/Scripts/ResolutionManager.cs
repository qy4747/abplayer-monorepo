using System;
using System.Collections;
using ABPlayer.SceneKit;
using UnityEngine;
using UnityEngine.XR;
#if ABPLAYER_PICO
using UnityEngine.XR.OpenXR.Features.Extensions.PerformanceSettings;
using Foveation = ByteDance.PICO.OpenXR.FoveationFeature;
#endif

namespace ABPlayer
{
    public class ResolutionManager : UnityEngine.MonoBehaviour
    {
        public const float DefaultTargetRefreshHz = 90f;
        public static ResolutionManager Instance { get; private set; }
        public static event Action<float, bool> DisplayRateChanged;

        private float targetRefreshHz = DefaultTargetRefreshHz;
        private float currentRefreshHz = DefaultTargetRefreshHz;
        private float[] availableRefreshRates = Array.Empty<float>();
        private bool displayRateConfirmed;
        private bool thermalThrottled;
        private int lastOsThermalStatus;
        private double nextThermalPollAt;
        private bool fastRefreshSwitchPending;
#if ABPLAYER_PICO
        private bool customTargetRefreshRequested;
        private bool retried72;
#endif

        public static bool TryMatchAvailableRate(float[] rates, float target, out float matched)
        {
            matched = target;
            if (rates == null || rates.Length == 0 || target <= 0f || !float.IsFinite(target)) return false;
            float bestDiff = 0.6f;
            bool found = false;
            for (int i = 0; i < rates.Length; i++)
            {
                float r = rates[i];
                if (!float.IsFinite(r)) continue;
                float diff = Mathf.Abs(r - target);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    matched = r;
                    found = true;
                }
            }
            return found;
        }

        public float TargetRefreshHz => targetRefreshHz;
        public float CurrentRefreshHz => currentRefreshHz > 1f ? currentRefreshHz : targetRefreshHz;
        public float[] AvailableRefreshRates => availableRefreshRates;
        public bool IsThermalThrottled => thermalThrottled;
        public int OsThermalStatus => lastOsThermalStatus;
        private IDisposable _viewSub;
        private Coroutine displaySetup;
        private Camera eye;
        private float playbackNearClip;
        private bool panelMode;
#if !ABPLAYER_PICO
        private OVRManager.FoveatedRenderingLevel priorFoveation;
        private bool priorDynamicFoveation;
        private bool hasPriorFoveation;
        private FoveationConfig? lastAppliedFoveation;
        private string lastFoveationSceneId;
#endif
        private bool started;

        private void OnEnable()
        {
            Instance = this;
            VirtualEnvironmentManager.EnvironmentChanged += OnEnvironmentChanged;
            VirtualEnvironmentManager.TuningChanged += OnTuningChanged;
            FixedVenueAdapter.SeatChanged += ApplyResolution;
            OVRManager.VrFocusAcquired += ScheduleDisplayTiming;
            OVRManager.HMDMounted += ScheduleDisplayTiming;
#if !ABPLAYER_PICO
            OVRManager.DisplayRefreshRateChanged += OnDisplayRateChanged;
#endif
            if (started) SubscribeView();
            ScheduleDisplayTiming();
        }

        private void OnDisable()
        {
            VirtualEnvironmentManager.EnvironmentChanged -= OnEnvironmentChanged;
            VirtualEnvironmentManager.TuningChanged -= OnTuningChanged;
            FixedVenueAdapter.SeatChanged -= ApplyResolution;
            _viewSub?.Dispose();
            _viewSub = null;
#if ABPLAYER_PICO
            RestoreResolution();
#endif
            if (eye && playbackNearClip > 0f) eye.nearClipPlane = playbackNearClip;
#if !ABPLAYER_PICO
            lastAppliedFoveation = null;
            lastFoveationSceneId = null;
            if (hasPriorFoveation && Application.platform == RuntimePlatform.Android && OVRManager.display != null)
            {
                OVRManager.foveatedRenderingLevel = priorFoveation;
                OVRManager.useDynamicFoveatedRendering = priorDynamicFoveation;
                hasPriorFoveation = false;
            }
#endif
            OVRManager.VrFocusAcquired -= ScheduleDisplayTiming;
            OVRManager.HMDMounted -= ScheduleDisplayTiming;
#if !ABPLAYER_PICO
            OVRManager.DisplayRefreshRateChanged -= OnDisplayRateChanged;
#endif
            if (displaySetup != null) StopCoroutine(displaySetup);
            displaySetup = null;
        }

        private void Start()
        {
            started = true;
            eye = Camera.main;
            if (eye) playbackNearClip = eye.nearClipPlane;
            ApplyFeedMode();
            SubscribeView();
        }

        private void SubscribeView()
        {
            if (_viewSub != null) return;
            var vm = ABPlayer.PlayerApp.GetViewModel();
            if (vm != null)
            {
                _viewSub = vm.CurrentView.ObserveOnCurrentSynchronizationContext().Subscribe(OnViewChanged);
            }
        }

        private void OnDestroy()
        {
            if (Instance == this) Instance = null;
            _viewSub?.Dispose();
            _viewSub = null;
        }

        public void SetDesiredRefreshRate(float hz)
        {
            float next = hz > 50f && float.IsFinite(hz) ? hz : DefaultTargetRefreshHz;
#if ABPLAYER_PICO
            customTargetRefreshRequested = hz > 50f && float.IsFinite(hz) && Mathf.Abs(hz - DefaultTargetRefreshHz) >= 0.25f;
#endif
            if (Mathf.Abs(next - targetRefreshHz) < 0.25f) return;
#if ABPLAYER_PICO
            retried72 = false;
#endif
            targetRefreshHz = next;
            displayRateConfirmed = false;
            fastRefreshSwitchPending = true;
            if (Application.platform == RuntimePlatform.Android && isActiveAndEnabled)
            {
                if (displaySetup != null)
                {
                    StopCoroutine(displaySetup);
                    displaySetup = null;
                }
                ScheduleDisplayTiming();
            }
        }

        private void PollOsThermalStatus()
        {
            var player = MyVulkanSurfacePlugin.Instance;
            int status = player ? player.GetNativeThermalStatus() : 0;
            lastOsThermalStatus = status;
            // Android PowerManager.THERMAL_STATUS_MODERATE = 2, SEVERE = 3, CRITICAL = 4.
            bool osHot = status >= 2;
            bool rateDropHot = displayRateConfirmed && targetRefreshHz >= 89f && currentRefreshHz > 1f && currentRefreshHz <= 75f;
            bool nextHot = osHot || rateDropHot;
            if (nextHot != thermalThrottled)
            {
                thermalThrottled = nextHot;
                DisplayRateChanged?.Invoke(CurrentRefreshHz, thermalThrottled);
            }
        }

        public void OnViewChanged(ABPlayer.ViewModel.PlayerView view)
        {
            if (view == null || !isActiveAndEnabled) return;
            if (view.IsPanelView)
            {
                ApplyPanelMode();
            }
            else
            {
                ApplyFeedMode();
            }
        }

        public void ApplyFeedMode()
        {
            SetViewQuality(false);
        }

        public void ApplyPanelMode()
        {
            SetViewQuality(true);
        }

        private void SetViewQuality(bool panel)
        {
            bool wasPanel = panelMode;
            panelMode = panel;
            if (eye) eye.nearClipPlane = panel ? Mathf.Min(.025f, playbackNearClip) : playbackNearClip;
            ApplyResolution();
#if ABPLAYER_PICO
            if (panel != wasPanel) missedPanelTime = 0;
            if (panel && !wasPanel && !explicitSceneFoveationActive)
            {
                if (adaptiveFoveationFromPlayback) RestoreSceneFoveation();
                else if (priorSceneFoveation.HasValue)
                {
                    adaptiveRelaxEligible = true;
                    healthyAdaptiveTime = 0f;
                }
            }
            else if (!panel && wasPanel)
            {
                healthyAdaptiveTime = 0f;
            }
            ApplyPicoSceneFoveation();
#else
            if (Application.platform == RuntimePlatform.Android && OVRManager.display != null) ApplyFoveation();
#endif
        }

        private void OnTuningChanged()
        {
#if ABPLAYER_PICO
            ApplyPicoSceneFoveation();
#else
            ApplyFoveation();
#endif
        }

        private static bool TryGetVirtualEnvironmentFoveation(out VirtualEnvironmentDescriptor envDesc, out SceneFoveation sceneFov)
        {
            var envMgr = VirtualEnvironmentManager.Instance;
            var active = envMgr ? envMgr.ActiveDescriptor : null;
            var target = envMgr && envMgr.TargetDescriptor ? envMgr.TargetDescriptor : active;
            envDesc = target && !target.isPassthrough
                ? target
                : (active && !active.isPassthrough ? active : null);
            if (envDesc == null)
            {
                sceneFov = SceneFoveation.Default;
                return false;
            }
            var tuning = envDesc == active ? envMgr.ActiveTuning : null;
            sceneFov = SceneFoveationRules.ResolveEffective(envDesc.EffectiveFoveation, tuning?.FoveationOverride);
            return true;
        }

#if ABPLAYER_PICO
        private readonly FrameTiming[] timings = new FrameTiming[1];
        private float refreshRate, nextSample, allocatedScale = 1f;
        private int fastFrames, slowFrames;
        private float scaleLimit;
        private XRDisplaySubsystem xrDisplay;
        private Foveation.FoveatedRenderingLevel? priorSceneFoveation;
        private FoveationTier adaptiveFoveationTier;
        private bool explicitSceneFoveationActive;
        private bool adaptiveFoveationFromPlayback;
        private bool adaptiveRelaxEligible;
        private string adaptiveFoveationSceneId;
        private FoveationConfig? lastAppliedPicoFoveation;
        private string lastPicoFoveationSceneId;
        private float missedPanelTime;
        private float healthyAdaptiveTime;
        private bool sceneFoveationUnavailable;
#if ABPLAYER_FIELD_DEBUG
        internal static int GlassFaces, FilmCopies, FilmGrids, FilmFilters;
        float renderTraceStart;
        int renderSamples, gpuSamples, compositorSamples;
        double appGpuSum, compositorSum;
        string traceRoom;

        void TraceRoomRendering()
        {
            var env = VirtualEnvironmentManager.Instance;
            string id = env && env.ActiveDescriptor && !env.IsHiddenForPano ? env.ActiveDescriptor.id : null;
            float now = Time.realtimeSinceStartup;
            if (id != traceRoom || now - renderTraceStart > 4f)
            {
                traceRoom = id;
                ResetRoomTrace(now);
            }
            if (id == null || !VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible) return;
            ++renderSamples;
            if (xrDisplay != null && xrDisplay.running && FieldDebug.PicoFieldTrace.Current == null)
            {
                if (xrDisplay.TryGetAppGPUTimeLastFrame(out float gpu) && gpu > 0 && float.IsFinite(gpu))
                { appGpuSum += gpu * 1000; gpuSamples++; }
                if (xrDisplay.TryGetCompositorGPUTimeLastFrame(out float comp) && comp > 0 && float.IsFinite(comp))
                { compositorSum += comp * 1000; compositorSamples++; }
            }
            float period = now - renderTraceStart;
            if (period < 3f) return;
            int ffr = -1;
            try
            {
                if (Foveation.isExtensionEnable) ffr = (int)Foveation.foveatedRenderingLevel;
            }
            catch (EntryPointNotFoundException) { }
            var p = MyVulkanSurfacePlugin.Instance;
            double appMs = gpuSamples > 0 ? appGpuSum / gpuSamples : -1;
            double compMs = compositorSamples > 0 ? compositorSum / compositorSamples : -1;
            Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, this, "[ABPlayerRender] {0}",
                $"id={id} panel={panelMode} video={p && p.HasFrame} depth={p && p.OnDevice3DActive} " +
                $"eye={XRSettings.eyeTextureWidth}x{XRSettings.eyeTextureHeight} viewport={XRSettings.renderViewportScale:F2} ffr={ffr} " +
                $"ms={period*1000:F0} frames={renderSamples} appGpuMs={appMs:F2} compMs={compMs:F2} " +
                $"faces={GlassFaces} mirror={FilmCopies} grid={FilmGrids} filter={FilmFilters}");
            ResetRoomTrace(now);
        }

        void ResetRoomTrace(float now)
        {
            renderTraceStart = now;
            GlassFaces = FilmCopies = FilmGrids = FilmFilters = 0;
            renderSamples = gpuSamples = compositorSamples = 0;
            appGpuSum = compositorSum = 0;
        }
#endif

        private static Foveation.FoveatedRenderingLevel ToPicoFoveationLevel(FoveationTier tier) => tier switch
        {
            FoveationTier.Low => Foveation.FoveatedRenderingLevel.Low,
            FoveationTier.Medium => Foveation.FoveatedRenderingLevel.Medium,
            FoveationTier.High => Foveation.FoveatedRenderingLevel.High,
            _ => Foveation.FoveatedRenderingLevel.Off,
        };

        // Strictly honor explicit per-scene FFR (e.g. Off for high-frequency line-art venues like InkFrame),
        // while keeping PICO's adaptive panel budget untouched for Default scenes.
        private bool ApplyPicoSceneFoveation()
        {
            if (!TryGetVirtualEnvironmentFoveation(out var envDesc, out var sceneFov))
            {
                if (explicitSceneFoveationActive) RestoreSceneFoveation();
                return false;
            }
            if (sceneFov == SceneFoveation.Default)
            {
                if (explicitSceneFoveationActive) RestoreSceneFoveation();
                return false;
            }
            if (Application.platform != RuntimePlatform.Android || sceneFoveationUnavailable ||
                !OVRManager.hasVrFocus || !OVRManager.CanSubmitLayers)
            {
                lastAppliedPicoFoveation = null;
                return true;
            }

            var resolved = SceneFoveationRules.Resolve(envActiveOrEntering: true, panelMode, sceneFov);
            string sceneId = envDesc.id;
            if (explicitSceneFoveationActive && lastAppliedPicoFoveation.HasValue &&
                lastAppliedPicoFoveation.Value == resolved && lastPicoFoveationSceneId == sceneId)
                return true;

            try
            {
                if (!Foveation.isExtensionEnable) { sceneFoveationUnavailable = true; return true; }
                if (!priorSceneFoveation.HasValue)
                    priorSceneFoveation = Foveation.foveatedRenderingLevel;
                // Avoid reading PICO SDK's useDynamicFoveatedRendering getter (it queries FBGetFoveationLevel).
                Foveation.foveatedRenderingLevel = ToPicoFoveationLevel(resolved.Level);
                Foveation.useDynamicFoveatedRendering = resolved.Dynamic;
                explicitSceneFoveationActive = true;
                adaptiveFoveationFromPlayback = false;
                adaptiveFoveationTier = FoveationTier.Off;
                adaptiveRelaxEligible = false;
                adaptiveFoveationSceneId = null;
                missedPanelTime = 0;
                healthyAdaptiveTime = 0;
                lastAppliedPicoFoveation = resolved;
                lastPicoFoveationSceneId = sceneId;
                Debug.Log($"[ABPlayerDisplay] PICO Foveation -> {resolved} (scene={sceneId}, declared={sceneFov})");
            }
            catch (EntryPointNotFoundException)
            {
                sceneFoveationUnavailable = true;
                Debug.LogWarning("[ABPlayerDisplay] PICO runtime lacks fixed foveation controls.");
            }
            return true;
        }

        // Expensive scenery shares the frame budget with catalog UI and independent
        // compositor-quad video playback. Foveate the stereo eye projection only,
        // keeping video, panel, and cursor quads at full resolution, and immediately
        // restore full eye resolution on scene-mesh video, panorama, photo, or explicit Off scenes.
        private bool CanUseCurrentPicoAdaptiveFoveation()
        {
            var env = VirtualEnvironmentManager.Instance;
            bool hasEnv = TryGetVirtualEnvironmentFoveation(out _, out var sceneFov);
            bool photoOpen = CatalogHomeView.Instance?.IsPhotoOpen == true ||
                UIController.GetInstance()?.IsPhotoViewing == true;
            var player = MyVulkanSurfacePlugin.Instance;
            bool panoActive = player != null && (player.IsPanoRequested || player.IsPanoMode.Value ||
                player.Projection != MyVulkanSurfacePlugin.VideoProjection.Flat);
            return SceneFoveationRules.CanUsePicoAdaptiveSceneFoveation(
                virtualEnvironmentSelected: hasEnv && VirtualEnvironmentManager.IsVirtualEnvironmentSelected,
                hiddenForPanorama: env != null && env.IsHiddenForPano,
                photoOpen: photoOpen,
                effectiveSceneFoveation: sceneFov,
                panelMode: panelMode,
                hasVideoPlayer: player != null,
                usingMeshVideoOutput: player != null && player.UsingMeshVideoOutput,
                panoramaActive: panoActive);
        }

        private void UpdatePanelBudget()
        {
            if (ApplyPicoSceneFoveation()) return;
            var env = VirtualEnvironmentManager.Instance;
            if (!CanUseCurrentPicoAdaptiveFoveation())
            {
                RestoreSceneFoveation();
                return;
            }
            if (sceneFoveationUnavailable || !OVRManager.CanSubmitLayers) return;
            // Snapshot and reveal frames include a second scene pass. Do not
            // carry that temporary cost into the new room's quality decision.
            if (env && env.IsTransitioning)
            {
                missedPanelTime = 0;
                healthyAdaptiveTime = 0;
                return;
            }

            // If we preserved adaptive FFR across a switch into a different scene (or exited playback),
            // cautiously step down Medium -> Low -> Off after sustained clean frames in catalog mode.
            if (priorSceneFoveation.HasValue && adaptiveFoveationTier > FoveationTier.Off &&
                SceneFoveationRules.StepPicoAdaptiveFoveationRelax(
                    ref healthyAdaptiveTime, Time.unscaledDeltaTime, refreshRate, panelMode,
                    adaptiveRelaxEligible, adaptiveFoveationTier))
            {
                var lowered = SceneFoveationRules.PreviousPicoAdaptiveFoveationTier(adaptiveFoveationTier);
                var baseline = priorSceneFoveation.Value;
                if ((int)ToPicoFoveationLevel(lowered) <= (int)baseline)
                {
                    RestoreSceneFoveation();
                    Debug.Log("[ABPlayerDisplay] PICO catalog scene relaxed adaptive foveation -> Off.");
                }
                else
                {
                    try
                    {
                        if (!Foveation.isExtensionEnable) { sceneFoveationUnavailable = true; return; }
                        Foveation.foveatedRenderingLevel = ToPicoFoveationLevel(lowered);
                        adaptiveFoveationTier = lowered;
                        missedPanelTime = 0;
                        Debug.Log($"[ABPlayerDisplay] PICO catalog scene relaxed adaptive foveation -> {lowered}.");
                    }
                    catch (EntryPointNotFoundException)
                    {
                        sceneFoveationUnavailable = true;
                        Debug.LogWarning("[ABPlayerDisplay] PICO runtime lacks fixed foveation controls.");
                    }
                }
                return;
            }

            if (adaptiveFoveationTier >= FoveationTier.Medium) return;
            if (!SceneFoveationRules.StepPicoAdaptiveFoveationBudget(
                    ref missedPanelTime, Time.unscaledDeltaTime, refreshRate, panelMode, adaptiveFoveationTier))
                return;
            try
            {
                if (!Foveation.isExtensionEnable) { sceneFoveationUnavailable = true; return; }
                var currentLevel = priorSceneFoveation.HasValue
                    ? ToPicoFoveationLevel(adaptiveFoveationTier)
                    : Foveation.foveatedRenderingLevel;
                var currentTier = priorSceneFoveation.HasValue
                    ? adaptiveFoveationTier
                    : currentLevel switch
                    {
                        Foveation.FoveatedRenderingLevel.Low => FoveationTier.Low,
                        Foveation.FoveatedRenderingLevel.Medium => FoveationTier.Medium,
                        Foveation.FoveatedRenderingLevel.High => FoveationTier.High,
                        _ => FoveationTier.Off,
                    };
                var nextTier = SceneFoveationRules.NextPicoAdaptiveFoveationTier(currentTier);
                var nextLevel = ToPicoFoveationLevel(nextTier);
                if ((int)currentLevel >= (int)nextLevel)
                {
                    adaptiveFoveationTier = currentTier;
                    adaptiveRelaxEligible = false;
                    return;
                }
                if (!priorSceneFoveation.HasValue)
                    priorSceneFoveation = currentLevel;
                Foveation.foveatedRenderingLevel = nextLevel;
                adaptiveFoveationTier = nextTier;
                adaptiveFoveationFromPlayback = adaptiveFoveationFromPlayback || !panelMode;
                adaptiveRelaxEligible = false;
                healthyAdaptiveTime = 0;
                adaptiveFoveationSceneId = env && env.ActiveDescriptor ? env.ActiveDescriptor.id : null;
                Debug.Log(panelMode
                    ? $"[ABPlayerDisplay] PICO catalog scene requested {nextTier} fixed foveation."
                    : $"[ABPlayerDisplay] PICO playback scene requested {nextTier} fixed foveation.");
            }
            catch (EntryPointNotFoundException)
            {
                sceneFoveationUnavailable = true;
                Debug.LogWarning("[ABPlayerDisplay] PICO runtime lacks fixed foveation controls.");
            }
        }

        private void RestoreSceneFoveation()
        {
            missedPanelTime = 0;
            healthyAdaptiveTime = 0;
            adaptiveFoveationTier = FoveationTier.Off;
            adaptiveFoveationFromPlayback = false;
            adaptiveRelaxEligible = false;
            adaptiveFoveationSceneId = null;
            bool wasExplicit = explicitSceneFoveationActive;
            explicitSceneFoveationActive = false;
            lastAppliedPicoFoveation = null;
            lastPicoFoveationSceneId = null;
            if (!priorSceneFoveation.HasValue) return;
            try
            {
                if (OVRManager.hasVrFocus && Foveation.isExtensionEnable)
                {
                    if (wasExplicit) Foveation.useDynamicFoveatedRendering = false;
                    Foveation.foveatedRenderingLevel = priorSceneFoveation.Value;
                }
            }
            catch (EntryPointNotFoundException)
            {
                sceneFoveationUnavailable = true;
            }
            priorSceneFoveation = null;
        }

        public static float HighestRate(float[] rates)
        {
            float max = 0f;
            if (rates != null)
                foreach (float rate in rates) if (float.IsFinite(rate) && rate > max) max = rate;
            return max;
        }

        public static float EyeScaleLimit(Vector2Int baseline, Vector2Int maximum, int textureLimit)
        {
            if (baseline.x <= 0 || baseline.y <= 0 || textureLimit <= 0) return 1f;
            return Mathf.Max(1f, Mathf.Min((float)Mathf.Min(textureLimit, maximum.x) / baseline.x,
                (float)Mathf.Min(textureLimit, maximum.y) / baseline.y));
        }

        private void OnEnvironmentChanged(VirtualEnvironmentDescriptor _)
        {
            ApplyResolution();
            var env = VirtualEnvironmentManager.Instance;
            bool hasEnv = TryGetVirtualEnvironmentFoveation(out var envDesc, out var sceneFov);
            bool photoOpen = CatalogHomeView.Instance?.IsPhotoOpen == true ||
                UIController.GetInstance()?.IsPhotoViewing == true;
            var player = MyVulkanSurfacePlugin.Instance;
            bool panoActive = player != null && (player.IsPanoRequested || player.IsPanoMode.Value ||
                player.Projection != MyVulkanSurfacePlugin.VideoProjection.Flat);
            bool preserveAdaptive = SceneFoveationRules.ShouldPreservePicoAdaptiveFoveationOnEnvironmentChange(
                hasActiveAdaptiveFoveation: priorSceneFoveation.HasValue && !explicitSceneFoveationActive,
                virtualEnvironmentSelected: hasEnv && VirtualEnvironmentManager.IsVirtualEnvironmentSelected,
                hiddenForPanorama: env != null && env.IsHiddenForPano,
                photoOpen: photoOpen,
                effectiveSceneFoveation: sceneFov,
                panelMode: panelMode,
                hasVideoPlayer: player != null,
                usingMeshVideoOutput: player != null && player.UsingMeshVideoOutput,
                panoramaActive: panoActive);
            if (!explicitSceneFoveationActive && !preserveAdaptive)
            {
                RestoreSceneFoveation();
            }
            else if (preserveAdaptive && envDesc != null && envDesc.id != adaptiveFoveationSceneId)
            {
                adaptiveRelaxEligible = true;
                healthyAdaptiveTime = 0;
                missedPanelTime = 0;
                adaptiveFoveationSceneId = envDesc.id;
            }
            ApplyPicoSceneFoveation();
        }
        private void ApplyResolution()
        {
            fastFrames = slowFrames = 0;
            nextSample = Time.unscaledTime + 2f;
        }

        private void RestoreResolution()
        {
            RestoreSceneFoveation();
            if (allocatedScale <= 1f) return;
            XRSettings.renderViewportScale = 1f;
            ApplyGraphicsSettings(1f);
            allocatedScale = 1f;
        }

        private void ScheduleDisplayTiming()
        {
            if (Application.platform != RuntimePlatform.Android || displaySetup != null) return;
            displaySetup = StartCoroutine(ApplyDisplayTiming());
        }

        private IEnumerator ApplyDisplayTiming()
        {
            bool fastSwitch = fastRefreshSwitchPending;
            fastRefreshSwitchPending = false;
            var bootInterval = new WaitForSecondsRealtime(.5f);
            var fastInterval = new WaitForSecondsRealtime(.08f);
            while (!OVRManager.hasVrFocus || XRSettings.eyeTextureWidth <= 0)
                yield return fastSwitch ? fastInterval : bootInterval;
            if (xrDisplay == null)
                xrDisplay = UnityEngine.XR.Management.XRGeneralSettings.Instance?.Manager?.activeLoader?.GetLoadedSubsystem<XRDisplaySubsystem>();
            bool cpu = true, gpu = true;
            if (!fastSwitch)
            {
                cpu = XrPerformanceSettingsFeature.SetPerformanceLevelHint(PerformanceDomain.Cpu, PerformanceLevelHint.SustainedHigh);
                gpu = XrPerformanceSettingsFeature.SetPerformanceLevelHint(PerformanceDomain.Gpu, PerformanceLevelHint.SustainedHigh);
            }
            var display = OVRManager.display;
            float desiredRate = targetRefreshHz;
            int maxChecks = fastSwitch ? 7 : 5;
            for (int i = 0; i < maxChecks; ++i)
            {
                if (!fastSwitch || i > 0)
                    yield return fastSwitch ? fastInterval : bootInterval;
                if (!OVRManager.hasVrFocus) continue;
                var rates = display.displayFrequenciesAvailable;
                if (rates != null && rates.Length > 0) availableRefreshRates = rates;
                float highest = HighestRate(rates);
                bool hasCustomMatch = TryMatchAvailableRate(rates, targetRefreshHz, out float matchedCustom);
                bool hasDefaultMatch = TryMatchAvailableRate(rates, DefaultTargetRefreshHz, out float matchedDefault);
                float target = customTargetRefreshRequested && hasCustomMatch
                    ? matchedCustom
                    : (hasDefaultMatch ? matchedDefault : (highest > 0f ? highest : targetRefreshHz));
                desiredRate = target;
                if (target <= 0f) continue;
                if (Mathf.Abs(display.displayFrequency - target) < .2f) break;
                // The compositor ramps over multiple seconds. Do not queue duplicate requests every 80 ms.
                if (i < maxChecks - 1 && (!fastSwitch || i == 0)) display.displayFrequency = target;
            }
            while (!OVRManager.hasVrFocus) yield return fastSwitch ? fastInterval : bootInterval;
            refreshRate = display.displayFrequency;
            if (refreshRate <= 0 && xrDisplay != null) xrDisplay.TryGetDisplayRefreshRate(out refreshRate);
            if (refreshRate > 1f) currentRefreshHz = refreshRate;
            if (Mathf.Abs(currentRefreshHz - desiredRate) < 0.6f) displayRateConfirmed = true;
            var player = MyVulkanSurfacePlugin.Instance;
            lastOsThermalStatus = player ? player.GetNativeThermalStatus() : 0;
            bool osRefused90 = availableRefreshRates.Length > 0 && TryMatchAvailableRate(availableRefreshRates, desiredRate, out _)
                && desiredRate >= 89f && currentRefreshHz <= 75f && lastOsThermalStatus >= 1;
            thermalThrottled = (lastOsThermalStatus >= 2) || osRefused90;
            MyVulkanSurfacePlugin.Instance?.RefreshNativeDisplayTiming(CurrentRefreshHz);
            DisplayRateChanged?.Invoke(CurrentRefreshHz, thermalThrottled);
            if (!fastSwitch || scaleLimit <= 0f)
            {
                allocatedScale = XRSettings.eyeTextureResolutionScale;
                var baseline = new Vector2Int(Mathf.CeilToInt(XRSettings.eyeTextureWidth / allocatedScale),
                    Mathf.CeilToInt(XRSettings.eyeTextureHeight / allocatedScale));
                // Query per-view limits rather than treating the GPU's maximum 2D
                // texture size as a safe stereo swapchain size.
                bool available = PicoStereoViews.TryGet(out var recommended, out var maximum);
                scaleLimit = available ? EyeScaleLimit(baseline, maximum, SystemInfo.maxTextureSize) : 1f;
                if (!available)
                    Debug.LogWarning("[ABPlayerDisplay] Stereo view maximum unavailable, keeping the OpenXR recommended size.");
                Debug.Log($"[ABPlayerDisplay] PICO {refreshRate:F1} Hz (target={desiredRate:F1}), eye {baseline}, recommended={recommended}, max={maximum}, scale limit={scaleLimit:F2}, sustained CPU={cpu} GPU={gpu}");
            }
            else
            {
                Debug.Log($"[ABPlayerDisplay] PICO dynamic display rate -> {refreshRate:F1} Hz (target={desiredRate:F1}, throttled={thermalThrottled}, thermal={lastOsThermalStatus})");
            }
            ApplyResolution();
            displaySetup = null;
        }

        private void Update()
        {
            if (Application.platform == RuntimePlatform.Android)
            {
                double now = Time.realtimeSinceStartupAsDouble;
                if (now >= nextThermalPollAt)
                {
                    nextThermalPollAt = now + 2.0;
                    bool rateShifted = false;
                    if (OVRManager.hasVrFocus && OVRManager.display != null && displaySetup == null)
                    {
                        float liveHz = OVRManager.display.displayFrequency;
                        if (liveHz > 50f && Mathf.Abs(liveHz - currentRefreshHz) >= 0.4f)
                        {
                            currentRefreshHz = liveHz;
                            refreshRate = liveHz;
                            if (Mathf.Abs(liveHz - targetRefreshHz) < 0.6f) displayRateConfirmed = true;
                            MyVulkanSurfacePlugin.Instance?.RefreshNativeDisplayTiming(CurrentRefreshHz);
                            rateShifted = true;
                        }
                        // A delayed compositor request can restore 90 Hz after reporting 72 Hz.
                        // Retry once, downwards only. If refused, playback stays at source cadence.
                        if (!retried72 && liveHz > 75f && Mathf.Abs(targetRefreshHz - 72f) < 0.6f &&
                            TryMatchAvailableRate(availableRefreshRates, 72f, out float lowerHz))
                        {
                            retried72 = true;
                            Debug.LogWarning($"[ABPlayerDisplay] PICO retry 72 Hz (actual={liveHz:F1})");
                            OVRManager.display.displayFrequency = lowerHz;
                        }
                    }
                    bool prevHot = thermalThrottled;
                    PollOsThermalStatus();
                    if (rateShifted && prevHot == thermalThrottled)
                    {
                        DisplayRateChanged?.Invoke(CurrentRefreshHz, thermalThrottled);
                    }
                }
            }
            if (!OVRManager.hasVrFocus || refreshRate <= 0) return;
            UpdatePanelBudget();
#if ABPLAYER_FIELD_DEBUG
            TraceRoomRendering();
            FieldDebug.PicoFieldTrace.Current?.Display(xrDisplay, refreshRate, priorSceneFoveation.HasValue, sceneFoveationUnavailable);
#endif
            if (Time.unscaledTime < nextSample) return;
            FrameTimingManager.CaptureFrameTimings();
            if (FrameTimingManager.GetLatestTimings(1, timings) == 0) return;
            double gpuMs = timings[0].gpuFrameTime;
            if (gpuMs <= 0 || !double.IsFinite(gpuMs)) return;
            if (xrDisplay != null && xrDisplay.running && xrDisplay.TryGetDisplayRefreshRate(out float actual) && actual > 0)
                refreshRate = actual;
            double usage = gpuMs * refreshRate / 1000.0;
            fastFrames = usage < .72 && Time.unscaledDeltaTime * refreshRate < 1.2f && (!priorSceneFoveation.HasValue || explicitSceneFoveationActive)
                ? fastFrames + 1 : 0;
            slowFrames = usage > .94 ? slowFrames + 1 : 0;
            if (fastFrames < refreshRate * 3 && slowFrames < refreshRate * .5f) return;
            float current = allocatedScale * XRSettings.renderViewportScale;
            var scale = Mathf.Clamp(current + (fastFrames > 0 ? .05f : -.05f), 1f, Mathf.Max(1f, scaleLimit));
            ApplyResolution();
            if (Mathf.Abs(current - scale) < .01f) return;
            if (scale > allocatedScale)
            {
                ApplyGraphicsSettings(scale);
                allocatedScale = XRSettings.eyeTextureResolutionScale;
            }
            XRSettings.renderViewportScale = Mathf.Clamp01(scale / allocatedScale);
            Debug.Log($"[ABPlayerDisplay] PICO GPU {gpuMs:F2}ms, eye scale={allocatedScale:F2} viewport={XRSettings.renderViewportScale:F2}");
        }
#else
        // Keep the OpenXR eye swapchain stable at 1.0x across browse and fixed-venue playback.
        // Reallocating 2112x1760 <-> 2304x1972 stalls 8-12 frames while GPU load clamps viewport back to 1.0x.
        private void ApplyResolution()
        {
            if (Application.platform != RuntimePlatform.Android || !isActiveAndEnabled) return;
            var manager = OVRManager.instance;
            if (!manager || !manager.enableDynamicResolution) ApplyGraphicsSettings(1f);
        }

        private void OnEnvironmentChanged(VirtualEnvironmentDescriptor _) => ApplyFoveation();

        // Apply per-scene FFR (descriptor/manifest -> tuning.json override -> host default).
        // Strictly honors any explicit scene choice (e.g. Off for high-frequency line-art venues)
        // while keeping static Medium as the default for existing 3D virtual environments.
        private void ApplyFoveation()
        {
            if (Application.platform != RuntimePlatform.Android || OVRManager.display == null || !isActiveAndEnabled) return;
            if (!hasPriorFoveation)
            {
                priorFoveation = OVRManager.foveatedRenderingLevel;
                priorDynamicFoveation = OVRManager.useDynamicFoveatedRendering;
                hasPriorFoveation = true;
            }
            bool envActiveOrEntering = TryGetVirtualEnvironmentFoveation(out var envDesc, out var sceneFov);
            var resolved = SceneFoveationRules.Resolve(envActiveOrEntering, panelMode, sceneFov);
            OVRManager.foveatedRenderingLevel = ToOvrFoveationLevel(resolved.Level);
            OVRManager.useDynamicFoveatedRendering = resolved.Dynamic;
            string sceneId = envDesc ? envDesc.id : VirtualEnvironmentDescriptor.PassthroughId;
            if (!lastAppliedFoveation.HasValue || lastAppliedFoveation.Value != resolved || lastFoveationSceneId != sceneId)
            {
                lastAppliedFoveation = resolved;
                lastFoveationSceneId = sceneId;
                Debug.Log($"[ABPlayerDisplay] Foveation -> {resolved} (scene={sceneId}, declared={sceneFov})");
            }
        }

        private static OVRManager.FoveatedRenderingLevel ToOvrFoveationLevel(FoveationTier tier) => tier switch
        {
            FoveationTier.Low => OVRManager.FoveatedRenderingLevel.Low,
            FoveationTier.Medium => OVRManager.FoveatedRenderingLevel.Medium,
            FoveationTier.High => OVRManager.FoveatedRenderingLevel.High,
            _ => OVRManager.FoveatedRenderingLevel.Off,
        };

#endif
        public void ApplyGraphicsSettings(float eyeTextureScale)
        {
            if (Application.platform != RuntimePlatform.Android) return;
            if (!Mathf.Approximately(XRSettings.eyeTextureResolutionScale, eyeTextureScale))
                XRSettings.eyeTextureResolutionScale = eyeTextureScale;
        }

#if !ABPLAYER_PICO
        private void Update()
        {
            if (Application.platform != RuntimePlatform.Android) return;
            double now = Time.realtimeSinceStartupAsDouble;
            if (now < nextThermalPollAt) return;
            nextThermalPollAt = now + 2.0;
            PollOsThermalStatus();
        }

        private void OnDisplayRateChanged(float previous, float current)
        {
            if (current > 1f) currentRefreshHz = current;
            if (Mathf.Abs(current - targetRefreshHz) < 0.6f) displayRateConfirmed = true;
            // Only treat an OS-forced drop from >=90Hz to <=75Hz as thermal throttling AFTER target rate was confirmed,
            // avoiding false positives during initial startup / wake-up while Horizon OS transitions from 72Hz to 90Hz.
            bool rateDropHot = displayRateConfirmed && targetRefreshHz >= 89f && current > 1f && current <= 75f;
            thermalThrottled = (lastOsThermalStatus >= 2) || rateDropHot;
            MyVulkanSurfacePlugin.Instance?.RefreshNativeDisplayTiming(CurrentRefreshHz);
            DisplayRateChanged?.Invoke(CurrentRefreshHz, thermalThrottled);
            if (!rateDropHot && Mathf.Abs(current - targetRefreshHz) > .1f) ScheduleDisplayTiming();
        }

        private void ScheduleDisplayTiming()
        {
            if (Application.platform != RuntimePlatform.Android || displaySetup != null) return;
            displaySetup = StartCoroutine(ApplyDisplayTiming());
        }

        private IEnumerator ApplyDisplayTiming()
        {
            bool fastSwitch = fastRefreshSwitchPending;
            fastRefreshSwitchPending = false;
            var interval = new WaitForSecondsRealtime(fastSwitch ? .08f : .5f);
            int maxRequests = fastSwitch ? 6 : 3;
            int requests = 0;
            bool skipInitialDelay = fastSwitch && OVRManager.hasVrFocus && OVRManager.display != null;
            // XR focus can arrive before the OpenXR session exposes its refresh rates.
            while (true)
            {
                if (!skipInitialDelay) yield return interval;
                skipInitialDelay = false;
                var display = OVRManager.display;
                if (!OVRManager.hasVrFocus || display == null) continue;
                var available = display.displayFrequenciesAvailable;
                float current = display.displayFrequency;
                if (available == null || available.Length == 0 || current <= 0f) continue;
                availableRefreshRates = available;
                currentRefreshHz = current;
                bool hasTargetRate = TryMatchAvailableRate(available, targetRefreshHz, out float matchedTarget);
                float effectiveTarget = hasTargetRate ? matchedTarget : targetRefreshHz;
                if (Mathf.Abs(current - effectiveTarget) < 0.6f) displayRateConfirmed = true;
                if (requests == 0 && !fastSwitch)
                {
                    ApplyResolution();
                    ApplyFoveation();
                    var player = MyVulkanSurfacePlugin.Instance;
                    bool boostCpu = player != null &&
                        (player.IsOnDevice3DRequested || player.OnDevice3DOverlayActive || player.OnDevice3DActive);
                    OVRManager.suggestedCpuPerfLevel = boostCpu ? OVRManager.ProcessorPerformanceLevel.Boost :
                        OVRManager.ProcessorPerformanceLevel.SustainedHigh;
                    OVRManager.suggestedGpuPerfLevel = OVRManager.ProcessorPerformanceLevel.SustainedHigh;
                }
                // A new session can briefly report the previous application's refresh rate.
                if (!hasTargetRate || requests >= maxRequests ||
                    Mathf.Abs(current - effectiveTarget) < .2f)
                {
                    var player = MyVulkanSurfacePlugin.Instance;
                    lastOsThermalStatus = player ? player.GetNativeThermalStatus() : 0;
                    // Only flag thermal throttle from display rate if OS refused an available >=90Hz rate after retries.
                    bool osRefused90 = hasTargetRate && requests >= maxRequests
                        && effectiveTarget >= 89f && current <= 75f && lastOsThermalStatus >= 1;
                    thermalThrottled = (lastOsThermalStatus >= 2) || osRefused90;
                    MyVulkanSurfacePlugin.Instance?.RefreshNativeDisplayTiming(currentRefreshHz);
                    DisplayRateChanged?.Invoke(currentRefreshHz, thermalThrottled);
                    Debug.Log($"[ABPlayerDisplay] OpenXR display {current:F0} Hz (target {effectiveTarget:F0} Hz, fast={fastSwitch}) after {requests} requests. " +
                        $"thermalStatus={lastOsThermalStatus} throttled={thermalThrottled}");
                    break;
                }
                display.displayFrequency = effectiveTarget;
                requests++;
            }
            displaySetup = null;
        }
#endif
    }
}
