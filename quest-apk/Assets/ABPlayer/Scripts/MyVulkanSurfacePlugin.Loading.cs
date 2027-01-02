using System;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Partial extension on MyVulkanSurfacePlugin receiving native Media3 loading stage,
    /// sliding-window transfer speed, active-flow timeout watchdog, and sanitized error telemetry.
    /// </summary>
    public partial class MyVulkanSurfacePlugin
    {
        public PlaybackLoadingSnapshot CurrentLoadingTelemetry { get; private set; } = PlaybackLoadingSnapshot.Idle;
        public bool IsLoadingTelemetryActive => CurrentLoadingTelemetry.IsActiveLoading;
        public event Action<PlaybackLoadingSnapshot> LoadingTelemetryChanged;
        public event Action<PlaybackLoadingSnapshot> LoadingErrorNotified;

        bool loadingHooksBound;
        bool receivedNativeTelemetryForSession;
        double loadingSessionStartRealtime;
        PlaybackLoadingHud loadingHud;
        IDisposable loadingPlayIntentSub;
        IDisposable loadingResSub;

        private void OnEnable()
        {
            BindLoadingTelemetryHooks();
            EnsureLoadingHudAttached();
        }

        private void OnDisable()
        {
            UnbindLoadingTelemetryHooks();
        }

        void BindLoadingTelemetryHooks()
        {
            if (loadingHooksBound) return;
            loadingHooksBound = true;
            PlaybackRequested += OnLoadingPlaybackRequested;
            if (LoadingStatusChanged != null)
                LoadingStatusChanged.AddListener(OnLoadingRuntimeStateSynced);
            if (PlayingStatusChanged != null)
                PlayingStatusChanged.AddListener(OnLoadingRuntimeStateSynced);
            loadingPlayIntentSub = PlayIntent.Subscribe(_ => SyncLoadingSessionLifecycle());
            loadingResSub = HighestResolutionWidth.Subscribe(_ => SyncLoadingSessionLifecycle());
        }

        void UnbindLoadingTelemetryHooks()
        {
            if (!loadingHooksBound) return;
            loadingHooksBound = false;
            PlaybackRequested -= OnLoadingPlaybackRequested;
            if (LoadingStatusChanged != null)
                LoadingStatusChanged.RemoveListener(OnLoadingRuntimeStateSynced);
            if (PlayingStatusChanged != null)
                PlayingStatusChanged.RemoveListener(OnLoadingRuntimeStateSynced);
            loadingPlayIntentSub?.Dispose();
            loadingPlayIntentSub = null;
            loadingResSub?.Dispose();
            loadingResSub = null;
        }

        public void ResetLoadingTelemetry()
        {
            receivedNativeTelemetryForSession = false;
            loadingSessionStartRealtime = 0d;
            if (CurrentLoadingTelemetry.Stage != PlaybackLoadingStage.Idle)
                PublishLoadingTelemetry(PlaybackLoadingSnapshot.Idle);
        }

        internal void SyncLoadingSessionLifecycle()
        {
            if (string.IsNullOrEmpty(currentTrackedPlaySessionId) && string.IsNullOrEmpty(PlaybackError))
            {
                ResetLoadingTelemetry();
                return;
            }
            if (!string.IsNullOrEmpty(PlaybackError))
            {
                if (CurrentLoadingTelemetry.Stage != PlaybackLoadingStage.Error)
                {
                    string raw = !string.IsNullOrEmpty(LastPlaybackErrorCode) ? LastPlaybackErrorCode : PlaybackError;
                    PlaybackLoadingRules.ClassifyError(raw, out string category, out string detail);
                    PublishLoadingTelemetry(new PlaybackLoadingSnapshot(
                        stage: PlaybackLoadingStage.Error,
                        errorCode: PlaybackLoadingRules.SanitizeErrorText(LastPlaybackErrorCode, 80),
                        errorCategory: category,
                        errorDetail: detail));
                }
                return;
            }
            if (HasFrame && !IsLoading && CurrentLoadingTelemetry.IsActiveLoading)
            {
                PublishLoadingTelemetry(PlaybackLoadingSnapshot.Ready);
            }
        }

        public PlaybackLoadingHud EnsureLoadingHudAttached()
        {
            if (loadingHud) return loadingHud;
            loadingHud = GetComponent<PlaybackLoadingHud>();
            if (!loadingHud)
                loadingHud = UnityEngine.Object.FindFirstObjectByType<PlaybackLoadingHud>(FindObjectsInactive.Include);
            if (!loadingHud)
                loadingHud = gameObject.AddComponent<PlaybackLoadingHud>();
            loadingHud.Bind(this);
            return loadingHud;
        }

        /// <summary>
        /// UnitySendMessage receiver for throttled Media3 loading telemetry JSON emitted by PlayerAPI.java.
        /// </summary>
        [UnityEngine.Scripting.Preserve]
        public void OnNativeLoadingTelemetry(string payload)
        {
            if (!TryReadUpdate(payload, out string json))
            {
                // If ClearPlayback() already cleared the track/session tag before Java's Idle arrived,
                // ensure CurrentLoadingTelemetry still resets cleanly to Idle.
                if (string.IsNullOrEmpty(currentTrackedPlaySessionId) && string.IsNullOrEmpty(PlaybackError))
                    ResetLoadingTelemetry();
                return;
            }
            if (!PlaybackLoadingRules.TryParseTelemetryJson(json, out var snapshot)) return;

            receivedNativeTelemetryForSession = true;
            EnsureLoadingHudAttached();

            // Keep Unity's legacy first-frame deadline synchronized with Java's active-flow watchdog
            // so slow cloud drives / NAS streams that are actively transferring bytes never false-timeout.
            if (snapshot.IsActiveLoading)
            {
                if (snapshot.IsPaused)
                {
                    deadline = double.PositiveInfinity;
                }
                else
                {
                    double target = Time.realtimeSinceStartupAsDouble +
                        Math.Max(15.0, (snapshot.RemainingTimeoutMs / 1000.0) + 10.0);
                    deadline = double.IsPositiveInfinity(deadline) ? target : Math.Max(deadline, target);
                }
            }

            PublishLoadingTelemetry(snapshot);
        }

        void OnLoadingPlaybackRequested(string contentId, string sessionId)
        {
            receivedNativeTelemetryForSession = false;
            loadingSessionStartRealtime = Time.realtimeSinceStartupAsDouble;
            if (IsAndroidPlayer)
            {
                // Align Unity's initial open ceiling with Java's 60s active-flow watchdog.
                double target = loadingSessionStartRealtime + (PlaybackLoadingRules.InitialOpenStallTimeoutMs / 1000.0) + 5.0;
                deadline = double.IsPositiveInfinity(deadline) ? target : Math.Max(deadline, target);
            }
            EnsureLoadingHudAttached();
            PublishLoadingTelemetry(new PlaybackLoadingSnapshot(
                stage: PlaybackLoadingStage.Connecting,
                elapsedWaitMs: 0L,
                isPaused: !PlayIntent.Value,
                remainingTimeoutMs: PlaybackLoadingRules.InitialOpenStallTimeoutMs));
        }

        void OnLoadingRuntimeStateSynced()
        {
            SyncLoadingSessionLifecycle();
            if (string.IsNullOrEmpty(currentTrackedPlaySessionId) || !string.IsNullOrEmpty(PlaybackError) ||
                (HasFrame && !IsLoading))
                return;

            if (IsLoading && !receivedNativeTelemetryForSession)
            {
                long elapsedMs = loadingSessionStartRealtime > 0d
                    ? Math.Max(0L, (long)((Time.realtimeSinceStartupAsDouble - loadingSessionStartRealtime) * 1000.0))
                    : 0L;
                var stage = HasFrame ? PlaybackLoadingStage.Buffering : PlaybackLoadingStage.Connecting;
                PublishLoadingTelemetry(new PlaybackLoadingSnapshot(
                    stage: stage,
                    elapsedWaitMs: elapsedMs,
                    isSeekOrRebuffer: HasFrame,
                    isPaused: !PlayIntent.Value));
            }
        }

        void PublishLoadingTelemetry(PlaybackLoadingSnapshot snapshot)
        {
            CurrentLoadingTelemetry = snapshot;
            LoadingTelemetryChanged?.Invoke(snapshot);
            if (snapshot.Stage == PlaybackLoadingStage.Error)
                LoadingErrorNotified?.Invoke(snapshot);
        }
    }
}
