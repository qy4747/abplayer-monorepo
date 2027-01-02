using System;
using System.Collections;
using ABPlayer.SceneKit;
using UnityEngine;
using UnityEngine.XR;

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
        private OVRManager.FoveatedRenderingLevel priorFoveation;
        private bool priorDynamicFoveation;
        private bool hasPriorFoveation;
        private FoveationConfig? lastAppliedFoveation;
        private string lastFoveationSceneId;
        private FoveationTier adaptiveTier;
        private float missedSeconds, healthySeconds;
        private bool adaptiveScene;
        private bool started;

        private void OnEnable()
        {
            Instance = this;
            VirtualEnvironmentManager.EnvironmentChanged += OnEnvironmentChanged;
            VirtualEnvironmentManager.TuningChanged += ApplyFoveation;
            FixedVenueAdapter.SeatChanged += ApplyResolution;
            OVRManager.VrFocusAcquired += ScheduleDisplayTiming;
            OVRManager.HMDMounted += ScheduleDisplayTiming;
            OVRManager.DisplayRefreshRateChanged += OnDisplayRateChanged;
            if (started) SubscribeView();
            ScheduleDisplayTiming();
        }

        private void OnDisable()
        {
            VirtualEnvironmentManager.EnvironmentChanged -= OnEnvironmentChanged;
            VirtualEnvironmentManager.TuningChanged -= ApplyFoveation;
            FixedVenueAdapter.SeatChanged -= ApplyResolution;
            lastAppliedFoveation = null;
            lastFoveationSceneId = null;
            _viewSub?.Dispose();
            _viewSub = null;
            if (eye && playbackNearClip > 0f) eye.nearClipPlane = playbackNearClip;
            if (hasPriorFoveation && Application.platform == RuntimePlatform.Android && OVRManager.display != null)
            {
                OVRManager.foveatedRenderingLevel = priorFoveation;
                OVRManager.useDynamicFoveatedRendering = priorDynamicFoveation;
                hasPriorFoveation = false;
            }
            OVRManager.VrFocusAcquired -= ScheduleDisplayTiming;
            OVRManager.HMDMounted -= ScheduleDisplayTiming;
            OVRManager.DisplayRefreshRateChanged -= OnDisplayRateChanged;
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
            _viewSub?.Dispose();
            _viewSub = null;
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
            panelMode = panel;
            if (eye) eye.nearClipPlane = panel ? Mathf.Min(.025f, playbackNearClip) : playbackNearClip;
            ApplyResolution();
            if (Application.platform == RuntimePlatform.Android && OVRManager.display != null) ApplyFoveation();
        }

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
        // Adaptive tiers apply only to default scenes with UI or independent flat video.
        private void ApplyFoveation()
        {
            if (Application.platform != RuntimePlatform.Android || OVRManager.display == null || !isActiveAndEnabled) return;
            if (!hasPriorFoveation)
            {
                priorFoveation = OVRManager.foveatedRenderingLevel;
                priorDynamicFoveation = OVRManager.useDynamicFoveatedRendering;
                hasPriorFoveation = true;
            }
            var envMgr = VirtualEnvironmentManager.Instance;
            var active = envMgr ? envMgr.ActiveDescriptor : null;
            var target = envMgr && envMgr.TargetDescriptor ? envMgr.TargetDescriptor : active;
            VirtualEnvironmentDescriptor envDesc = target && !target.isPassthrough
                ? target
                : (active && !active.isPassthrough ? active : null);
            bool envActiveOrEntering = envDesc != null;
            SceneFoveation sceneFov = SceneFoveation.Default;
            if (envActiveOrEntering)
            {
                var tuning = envDesc == active ? envMgr.ActiveTuning : null;
                sceneFov = SceneFoveationRules.ResolveEffective(envDesc.EffectiveFoveation, tuning?.FoveationOverride);
            }
            adaptiveScene = envActiveOrEntering && sceneFov == SceneFoveation.Default;
            bool eligible = CanAdaptFoveation();
            if (!eligible)
            {
                adaptiveTier = FoveationTier.Off;
                missedSeconds = healthySeconds = 0f;
            }
            var resolved = eligible
                ? new FoveationConfig(adaptiveTier, false)
                : SceneFoveationRules.Resolve(envActiveOrEntering, panelMode, sceneFov);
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

        public void ApplyGraphicsSettings(float eyeTextureScale)
        {
            if (Application.platform != RuntimePlatform.Android) return;
            if (!Mathf.Approximately(XRSettings.eyeTextureResolutionScale, eyeTextureScale))
                XRSettings.eyeTextureResolutionScale = eyeTextureScale;
        }

        public void SetDesiredRefreshRate(float hz)
        {
            float next = hz > 50f && float.IsFinite(hz) ? hz : DefaultTargetRefreshHz;
            if (Mathf.Abs(next - targetRefreshHz) < 0.25f) return;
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

        private bool CanAdaptFoveation()
        {
            if (!adaptiveScene) return false;
            var player = MyVulkanSurfacePlugin.Instance;
            return SceneFoveationRules.CanUseAdaptiveSceneFoveation(true,
                VirtualEnvironmentManager.Instance?.IsHiddenForPano == true,
                CatalogHomeView.Instance?.IsPhotoOpen == true, SceneFoveation.Default,
                panelMode, player && player.FlatOverlayVisible,
                player && player.UsingMeshVideoOutput, player && player.IsPanoMode.Value);
        }

        private void UpdateAdaptiveFoveation()
        {
            if (!adaptiveScene) return;
            bool eligible = CanAdaptFoveation();
            if (!eligible)
            {
                adaptiveTier = FoveationTier.Off;
                missedSeconds = healthySeconds = 0f;
            }
            else if (SceneFoveationRules.StepAdaptiveFoveationBudget(ref missedSeconds,
                         Time.unscaledDeltaTime, CurrentRefreshHz, panelMode, adaptiveTier))
            {
                adaptiveTier = SceneFoveationRules.NextAdaptiveFoveationTier(adaptiveTier);
                healthySeconds = 0f;
            }
            else if (SceneFoveationRules.StepAdaptiveFoveationRelax(ref healthySeconds,
                         Time.unscaledDeltaTime, CurrentRefreshHz, panelMode, true, adaptiveTier))
                adaptiveTier = SceneFoveationRules.PreviousAdaptiveFoveationTier(adaptiveTier);
            var desired = eligible ? adaptiveTier : SceneFoveationRules.DefaultVirtualEnvironment.Level;
            if (lastAppliedFoveation?.Level != desired) ApplyFoveation();
        }

        private void Update()
        {
            if (Application.platform != RuntimePlatform.Android) return;
            UpdateAdaptiveFoveation();
            double now = Time.realtimeSinceStartupAsDouble;
            if (now < nextThermalPollAt) return;
            nextThermalPollAt = now + 2.0;
            PollOsThermalStatus();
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
                        $"thermalStatus={lastOsThermalStatus} throttled={thermalThrottled} " +
                        $"SceneAA={SceneAntialiasing.EnabledAtStartup} qualityMSAA={QualitySettings.antiAliasing} " +
                        $"eyeSamples={XRSettings.eyeTextureDesc.msaaSamples}");
                    break;
                }
                display.displayFrequency = effectiveTarget;
                requests++;
            }
            displaySetup = null;
        }
    }
}
