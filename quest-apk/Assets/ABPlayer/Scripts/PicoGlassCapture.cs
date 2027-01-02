#if ABPLAYER_PICO
using System;
using System.Threading.Tasks;
using ByteDance.PICO.CameraPack;
using ByteDance.PICO.XR;
using UnityEngine;
using UnityEngine.Android;

namespace ABPlayer
{
    public partial class PassthroughCameraCaptureManager
    {
        const string EnabledKey = "abplayer.pico.glass.camera.v1";
        public static PassthroughCameraCaptureManager Instance { get; private set; }
        public static event Action PermissionChanged;
        public static bool Offered => Application.platform == RuntimePlatform.Android && PicoCameraFeature.Available;
        public static bool NeedsPermission => Offered && !Permission.HasUserAuthorizedPermission(Permission.Camera);
        public static bool CanUseCameras => Offered && Instance && Instance.optedIn && !NeedsPermission;
        public static bool LastRequestDenied => denied && NeedsPermission;
        public static bool CameraFailed => Instance && Instance.failed;
        public static bool RequestPending => pending;

        static volatile bool denied, pending, granted, resolved;
        bool optedIn, focused, paused, failed, available, opened, resumePending;
        float lastWanted = -100, lastSampleWanted = -100, openingAt, lastPermissionAt;
        readonly PXR_CamTextureManager[] eyes = new PXR_CamTextureManager[2];
        readonly OpenxrCameraAPI[] previews = new OpenxrCameraAPI[2];
        int idleEyes, idleAtResume, releasedEyes, dragPausedEyes;
        float nextPreviewChange, idleSince = -1f;
        Task<bool> closing;
        int closingEye;
        float closingAt, closingPeakMs;
        bool closeSlow;
        // CameraPack reuses the eye texture. Ignore already consumed and stale frames.
        readonly long[] lastTimestamp = new long[2];
        // Cache static factory camera intrinsics/extrinsics per eye+resolution to avoid 16Hz Binder IPC stalls.
        readonly bool[] cachedCalibValid = new bool[2];
        readonly Vector2Int[] cachedCalibRes = new Vector2Int[2];
        readonly CameraExtrinsics[] cachedExtrinsics = new CameraExtrinsics[2];
        readonly CameraIntrinsics[] cachedIntrinsics = new CameraIntrinsics[2];
        float lastGood = -100;
        public PXR_CamTextureManager Eye(int i) => (idleEyes & (1 << i)) == 0 ? eyes[i] : null;
        internal void WantGlass() => lastWanted = Time.realtimeSinceStartup;
        internal void WantSample() => lastSampleWanted = Time.realtimeSinceStartup;

        [System.Diagnostics.Conditional("ABPLAYER_FIELD_DEBUG")]
        static void Trace(string message) => Debug.Log("[ABPlayerGlass] " + message);

        void OnEnable()
        {
            Instance = this;
            focused = Application.isFocused;
            OVRManager.InputFocusAcquired += OnInputFocusAcquired;
            optedIn = PlayerPrefs.GetInt(EnabledKey, 0) == 1 && Permission.HasUserAuthorizedPermission(Permission.Camera);
#if DEVELOPMENT_BUILD
            if (XrReplay.FixtureOrigin != null) optedIn = false;
#endif
        }

        void OnDisable()
        {
            OVRManager.InputFocusAcquired -= OnInputFocusAcquired;
            StopStreams();
            if (Instance == this) Instance = null;
        }

        void OnInputFocusAcquired()
        {
            // A PICO login window can leave XR visible without pausing Unity.
            // Re-prime live previews before Update checks for idle or stale frames.
            // Idle eyes still wait for a panel request or a real pause/resume.
            if (opened && idleEyes == 0) resumePending = true;
        }

#if UNITY_EDITOR
        internal static void CheckFocusRecovery()
        {
            var host = new GameObject("PICO camera focus check");
            host.SetActive(false);
            try
            {
                var camera = host.AddComponent<PassthroughCameraCaptureManager>();
                camera.OnInputFocusAcquired();
                if (camera.resumePending) throw new InvalidOperationException("Focus woke a closed camera");
                camera.opened = true;
                for (int mask = 3; mask >= 0; --mask)
                {
                    camera.idleEyes = mask;
                    camera.OnInputFocusAcquired();
                    if (camera.resumePending != (mask == 0))
                        throw new InvalidOperationException("PICO focus recovery failed for idle mask " + mask);
                }
                camera.resumePending = false;
                camera.idleEyes = 3;
                camera.OnApplicationPause(true);
                camera.OnApplicationPause(false);
                camera.OnInputFocusAcquired();
                if (!camera.resumePending) throw new InvalidOperationException("Focus lost a pending camera resume");
            }
            finally { DestroyImmediate(host); }
        }
#endif

        void OnApplicationFocus(bool active)
        {
            focused = active;
            if (active) lastPermissionAt = -100;
        }

        void OnApplicationPause(bool value)
        {
            paused = value;
            if (value) dragPausedEyes = 0;
            // The Space Pro runtime pauses and releases its RGB cameras before
            // Unity receives this callback. Disabling CameraPack here calls
            // EndCameraCapture on that released preview (native SIGSEGV).
            if (value && opened) resumePending = true;
        }

        void EnableCamera(bool value)
        {
            optedIn = value;
            failed = false;
            PlayerPrefs.SetInt(EnabledKey, value ? 1 : 0);
            if (!value) StopStreams();
            PermissionChanged?.Invoke();
        }

        public static void RequestCameraPermission()
        {
#if DEVELOPMENT_BUILD
            if (XrReplay.FixtureOrigin != null) return;
#endif
            if (!Offered || !Instance || pending) return;
            denied = false;
            if (Instance.optedIn && !Instance.failed)
            {
                Instance.EnableCamera(false);
                return;
            }
            if (!NeedsPermission)
            {
                Instance.EnableCamera(true);
                return;
            }
            // Never create a CameraPack component before permission. Its
            // Start method can otherwise present a dialog during XR startup.
            pending = true;
            resolved = false;
            PermissionChanged?.Invoke();
            var callbacks = new PermissionCallbacks();
            callbacks.PermissionGranted += _ => { granted = true; resolved = true; };
            callbacks.PermissionDenied += _ => { granted = false; resolved = true; };
            Permission.RequestUserPermission(Permission.Camera, callbacks);
        }

        void Update()
        {
            if (paused) return;
            if (closing != null)
            {
                // Never wait on Unity's thread or race a Play / snapshot against
                // CameraPack's imageDataLock. A request during close stays live.
                if (!focused || !OVRManager.CanSubmitLayers) return;
                closingPeakMs = Mathf.Max(closingPeakMs, Time.unscaledDeltaTime * 1000f);
                if (!closing.IsCompleted)
                {
                    if (!closeSlow && Time.realtimeSinceStartup - closingAt > 2f)
                    {
                        closeSlow = true;
                        Trace($"slow close eye={closingEye} idle={idleEyes} using fallback");
                    }
                    return;
                }
                var done = closing;
                closing = null;
                if (done.Status != TaskStatus.RanToCompletion || !done.Result)
                {
                    Fail(done.Exception?.GetBaseException());
                    return;
                }
                releasedEyes |= 1 << closingEye;
                float nowClosed = Time.realtimeSinceStartup;
                nextPreviewChange = nowClosed + 1f / 30f;
                Trace($"idle close eye={closingEye} state={previews[closingEye].GetState()} asyncMs={(nowClosed-closingAt)*1000f:F1} peakFrameMs={closingPeakMs:F1} slow={closeSlow}");
            }
            if (resumePending)
            {
                if (!focused || !OVRManager.CanSubmitLayers) return;
                resumePending = false;
                // Only the eyes we explicitly stopped before suspension can
                // safely close a failed session without ending capture again.
                idleAtResume = idleEyes & ~releasedEyes;
                idleSince = -1f;
                nextPreviewChange = 0f;
                for (int i = 0; i < eyes.Length; ++i)
                    if ((releasedEyes & (1 << i)) == 0 && eyes[i] && eyes[i].TryGetLatestFrameSnapshot(out var old))
                        lastTimestamp[i] = Math.Max(lastTimestamp[i], old.Timestamp);
                Trace($"XR resumed idle={idleAtResume} released={releasedEyes}");
                openingAt = Time.realtimeSinceStartup;
                if (idleEyes == 0) lastWanted = openingAt;
                lastPermissionAt = -100;
            }
            if (resolved)
            {
                pending = resolved = false;
                denied = !granted;
                EnableCamera(granted && Permission.HasUserAuthorizedPermission(Permission.Camera));
            }
            if (available != Offered)
            {
                available = Offered;
                PermissionChanged?.Invoke();
            }
            float now = Time.realtimeSinceStartup;
            bool wanted = focused && now - lastWanted <= .4f;
            if (!available || !optedIn || failed)
            {
                if (opened) StopStreams();
                return;
            }
            if (!opened && !wanted) return;
            if ((wanted && (!opened || idleEyes != 0)) || now - lastPermissionAt > 1)
            {
                lastPermissionAt = now;
                if (NeedsPermission)
                {
                    EnableCamera(false);
                    return;
                }
            }
            if (!OVRManager.CanSubmitLayers) { idleSince = -1f; return; }
            try
            {
                var env = VirtualEnvironmentManager.Instance;
                bool transitioning = env && env.IsTransitioning;
                bool rest = opened && focused && !wanted && idleEyes == 3 && releasedEyes != 3 &&
                    MyVulkanSurfacePlugin.IsSwan && env && !transitioning &&
                    CanRetireSessions(VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible,
                        VirtualEnvironmentManager.KeepPassthroughVisible,
                        CatalogHomeView.Instance && !CatalogHomeView.Instance.IsPhotoOpen &&
                        PlayerApp.GetViewModel()?.CurrentView.Value?.ViewType == ViewModel.PlayerViewType.Search);
                bool release = CameraIdle(ref idleSince, now, rest);
                if (!wanted)
                {
                    if (opened && now >= nextPreviewChange)
                    {
                        if (release) ReleaseIdleEye(now);
                        // EndCameraCapture must stay on the focused foreground
                        // path. Avoid its blocking stop during the dome sweep.
                        else if (idleEyes != 3 && focused && !transitioning) IdlePreviews(now);
                    }
                }
                else if (!opened)
                {
                    openingAt = now;
                    if (!OpenStreams()) Fail();
                }
                else if (idleEyes != 0)
                {
                    if (now >= nextPreviewChange)
                    {
                        openingAt = now;
                        ResumePreviews();
                    }
                }
                else
                {
                    // Pause CameraPack's WaitForEndOfFrame 13MB LoadRawTextureData+Apply coroutine while
                    // dragging/resizing panels so passthrough drag matches Aquarium's 90Hz smoothness without
                    // calling blocking StopPreview/StartPreview IPC.
                    bool pauseUploads = Interaction.CommonData.IsAnyPanelTransforming;
                    if (pauseUploads)
                    {
                        for (int i = 0; i < eyes.Length; ++i)
                        {
                            int bit = 1 << i;
                            if ((dragPausedEyes & bit) != 0) continue;
                            var api = previews[i];
                            if (api && eyes[i] && eyes[i].IsPlaying && api.GetState() == PXRCameraStateCode.STATE_VIDEO_PREVIEWING)
                            {
                                api.StopAllCoroutines();
                                dragPausedEyes |= bit;
                            }
                        }
                        openingAt = now;
                    }
                    else if (dragPausedEyes != 0)
                    {
                        for (int i = 0; i < eyes.Length; ++i)
                        {
                            int bit = 1 << i;
                            if ((dragPausedEyes & bit) == 0) continue;
                            var api = previews[i];
                            if (api && api.GetState() == PXRCameraStateCode.STATE_VIDEO_PREVIEWING)
                                api.OnCameraCreate();
                        }
                        dragPausedEyes = 0;
                        openingAt = now;
                    }
                    else if (now - lastSampleWanted > 0.5f)
                    {
                        // Panels intentionally paused sampling (e.g., continuous head motion); keep watchdog anchored.
                        openingAt = now;
                    }
                    else if (now - Mathf.Max(openingAt, lastGood) > 5)
                    {
                        Fail();
                    }
                }
            }
            catch (Exception e) { Fail(e); }
        }

        bool OpenStreams()
        {
            if (PXR_CameraImage.GetAvailableCameras(out var cameras) != PxrResult.SUCCESS || cameras == null) return false;
            for (int i = 0; i < 2; ++i)
            {
                var id = i == 0 ? XrCameraIdPICO.XR_CAMERA_ID_RGB_LEFT_PICO : XrCameraIdPICO.XR_CAMERA_ID_RGB_RIGHT_PICO;
                if (Array.IndexOf(cameras, id) < 0) continue;
                var host = new GameObject("PICO glass " + i);
                host.SetActive(false);
                host.transform.SetParent(transform, false);
                var eye = eyes[i] = host.AddComponent<PXR_CamTextureManager>();
                eye.Eye = i == 0 ? PXRCameraEye.Left : PXRCameraEye.Right;
                eye.FPS = PXRCameraFPS.FPS30;
                eye.Resolution = new Vector2Int(1280, 1280);
                eye.AutoOpen = true;
                host.SetActive(true);
                opened = true;
                previews[i] = host.GetComponent<OpenxrCameraAPI>();
                if (!previews[i]) return false;
            }
            Trace("Opening RGB cameras");
            return opened;
        }

        // On Swan, destroying CameraPack's owner on every panel hide can leave
        // both native devices registered. End capture and its frame loop, but
        // reuse the same session when the next panel opens.
        void IdlePreviews(float now)
        {
            for (int i = 0; i < eyes.Length; ++i)
            {
                int bit = 1 << i;
                var api = previews[i];
                if (!api || (idleEyes & bit) != 0) continue;
                // Don't cancel an asynchronous device/session creation mid-flight.
                if (api.GetState() != PXRCameraStateCode.STATE_VIDEO_PREVIEWING)
                {
                    if (now - openingAt > 5 && idleEyes == 0) { Fail(); return; }
                    continue;
                }
                float start = Time.realtimeSinceStartup;
                if (!api.StopPreview()) { Fail(); return; }
                api.StopAllCoroutines();
                dragPausedEyes &= ~bit;
                if (eyes[i].TryGetLatestFrameSnapshot(out var last))
                    lastTimestamp[i] = Math.Max(lastTimestamp[i], last.Timestamp);
                idleEyes |= bit;
                // The first stop reconfigures the other eye asynchronously.
                // Give that callback a camera period before the next change.
                nextPreviewChange = Time.realtimeSinceStartup + 1f / 30f;
                Trace($"stop eye={i} idle={idleEyes} ms={(Time.realtimeSinceStartup-start)*1000f:F1}");
                return;
            }
        }

        internal static bool CanRetireSessions(bool virtualRoom, bool passthrough, bool catalog) =>
            virtualRoom ? !passthrough : catalog;

        internal static bool CameraIdle(ref float since, float now, bool eligible)
        {
            if (!eligible) { since = -1f; return false; }
            if (since < 0f) since = now;
            return now - since >= 8f;
        }

        // A CONFIGURED camera is reopened synchronously by NativeActivityResumed
        // on Swan. Close only stopped previews in the catalog or an opaque room.
        // Keep the same CameraPack owners for Play() and any pending SDK cleanup.
        void ReleaseIdleEye(float now)
        {
            for (int i = 0; i < eyes.Length; ++i)
            {
                int bit = 1 << i;
                if ((releasedEyes & bit) != 0) continue;
                var api = previews[i];
                if (!api || !eyes[i] || api.GetState() != PXRCameraStateCode.STATE_CAMERA_OPENED) return;
                // StopPreview and StopAllCoroutines already ran on the main
                // thread. Only the locked SDK session/device teardown runs here.
                // The last native device close took 228 ms on B3110.
                closingEye = i;
                closingAt = now;
                closingPeakMs = 0;
                closeSlow = false;
                closing = Task.Run(api.CloseCamera);
                return;
            }
        }

        void ResumePreviews()
        {
            for (int i = 0; i < eyes.Length; ++i)
            {
                int bit = 1 << i;
                if ((idleEyes & bit) == 0) continue;
                var api = previews[i];
                if (!api) { Fail(); return; }
                float start = Time.realtimeSinceStartup;
                if ((releasedEyes & bit) != 0)
                {
                    eyes[i].Play();
                    releasedEyes &= ~bit;
                    Trace($"idle reopen eye={i}");
                }
                else if (api.StartPreview()) api.OnCameraCreate();
                else if ((idleAtResume & bit) != 0 && eyes[i] &&
                         api.GetState() == PXRCameraStateCode.STATE_CAMERA_OPENED)
                {
                    // NativeActivityResumed can lose the idle preview surface.
                    // Reopen once on demand, in the foreground, on the same
                    // CameraPack owner. StopPreview already ended this eye.
                    Trace($"Lost idle RGB session after resume, reopening eye={i}");
                    eyes[i].Stop();
                    if (api.GetState() != PXRCameraStateCode.STATE_IDLE) { Fail(); return; }
                    eyes[i].Play();
                }
                else { Fail(); return; }
                idleAtResume &= ~bit;
                idleEyes &= ~bit;
                dragPausedEyes &= ~bit;
                nextPreviewChange = Time.realtimeSinceStartup + 1f / 30f;
                Trace($"resume eye={i} idle={idleEyes} ms={(Time.realtimeSinceStartup-start)*1000f:F1}");
                return;
            }
        }

        internal bool TrySample(int index, out Texture texture, out Pose pose, out Vector2 principal, out Vector2 focal)
        {
            texture = null;
            pose = default;
            principal = focal = default;
            var eye = Eye(index);
            if (paused || resumePending || !focused || !opened || !eye || !eye.IsPlaying) return false;
            try
            {
                if (!eye.TryGetLatestFrameSnapshot(out var frame) || frame.Timestamp <= lastTimestamp[index] || !frame.Texture)
                    return false;
                var main = Camera.main;
                if (!main) return false;
                bool recalib = !cachedCalibValid[index] || cachedCalibRes[index] != frame.Resolution;
                var ext = recalib ? eye.GetCameraExtrinsics() : cachedExtrinsics[index];
                var intr = recalib ? eye.GetCameraIntrinsics() : cachedIntrinsics[index];
                if (!PicoCameraFeature.Calibrate(eye.GetFramePose(), ext, intr,
                        main.transform.parent, out pose, out principal, out focal))
                    return false;
                if (recalib)
                {
                    cachedExtrinsics[index] = ext;
                    cachedIntrinsics[index] = intr;
                    cachedCalibRes[index] = frame.Resolution;
                    cachedCalibValid[index] = true;
                }
                lastTimestamp[index] = frame.Timestamp;
                texture = frame.Texture;
                if (lastGood < openingAt) Trace("Fresh calibrated RGB frame");
                lastGood = Time.realtimeSinceStartup;
                return true;
            }
            catch (Exception e) { Fail(e); return false; }
        }

        void Fail(Exception e = null)
        {
            failed = true;
            StopStreams();
            Debug.LogWarning("[ABPlayerGlass] Camera frame unavailable, using tinted glass. " + e?.GetType().Name);
            PermissionChanged?.Invoke();
        }

        void StopStreams()
        {
            if (paused || resumePending) return;
            if (closing != null && isActiveAndEnabled) return;
            closing = null;
            if (opened) Trace("Closing RGB sessions");
            opened = false;
            idleEyes = idleAtResume = releasedEyes = dragPausedEyes = 0;
            idleSince = -1f;
            nextPreviewChange = 0f;
            for (int i = 0; i < eyes.Length; ++i)
            {
                previews[i] = null;
                lastTimestamp[i] = 0;
                cachedCalibValid[i] = false;
                cachedCalibRes[i] = Vector2Int.zero;
                if (!eyes[i]) continue;
                var host = eyes[i].gameObject;
                eyes[i] = null;
                host.SetActive(false);
                Destroy(host);
            }
        }
    }
}
#endif
