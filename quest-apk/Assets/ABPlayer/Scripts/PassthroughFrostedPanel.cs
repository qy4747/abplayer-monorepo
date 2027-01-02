using UnityEngine;
using UnityEngine.UI;

namespace ABPlayer
{
    [ExecuteAlways]
    [DefaultExecutionOrder(95)]
    public class PassthroughFrostedPanel : MonoBehaviour
    {
        public Material frostedMaterialTemplate, gaussianBlurMaterialTemplate, windowHistoryMaterialTemplate;
        public float gaussianBlurSigmaPixels;

        const int SourceNone = 0;
        const int SourceCamera = 1;
        const int SourcePano = 2;
        const int SourceEnvironment = 3;

        Image background;
        Color originalColor;
        Sprite originalSprite;
        Material original, glass, history;
        readonly RenderTexture[] windows = new RenderTexture[2];
        readonly Vector3[] corners = new Vector3[4];
        readonly Vector4[][] projected = { new Vector4[4], new Vector4[4] };
        readonly Vector4[] panoProjected = new Vector4[4];
        static readonly int[] maps = { Shader.PropertyToID("_LeftCorners"), Shader.PropertyToID("_RightCorners") };
        static readonly int[] sources = { Shader.PropertyToID("_LeftTex"), Shader.PropertyToID("_RightTex") };
        static readonly int PanoCornersId = Shader.PropertyToID("_PanoCorners");
        static readonly int PanoTexId = Shader.PropertyToID("_PanoTex");
        static readonly int PanoModeId = Shader.PropertyToID("_PanoMode");
        static readonly int PanoLongitudeId = Shader.PropertyToID("_PanoLongitude");
        static readonly int PanoZoomId = Shader.PropertyToID("_PanoZoom");
        static readonly int BlendWeightId = Shader.PropertyToID("_BlendWeight");

        // Share the dual-eye camera Gaussian blur across all simultaneously open frosted panels
        // so opening Drawer/Format/Subtitle popups never duplicates camera blur work.
        // Stage pose on frame F when PassthroughCameraAccess queues GL.IssuePluginEvent, then
        // blit at most 1 eye per frame on F+1 so texture and pose match with zero GPU spikes.
        static readonly RenderTexture[] sharedFrames = new RenderTexture[2];
        static readonly Pose[] sharedCameraPose = new Pose[2];
        static readonly Vector2[] sharedPrincipal = new Vector2[2], sharedFocal = new Vector2[2];
        static readonly Pose[] stagedCameraPose = new Pose[2];
        static readonly Vector2[] stagedPrincipal = new Vector2[2], stagedFocal = new Vector2[2];
        static readonly int[] stagedPoseFrame = { -1, -1 };
        static Material sharedBlur;
        static int sharedEyes;
        static int validEyeMask;
        static int sharedBlurFrame = -1;
        static int lastSharedBlurTick = -1;
        static int sharedBlurVersion;
        static float nextSharedBlurAt;
        static int stagedMask;
        static int nextBlitEye;
        static bool cameraFramesStale;
        static int pendingRefreshMask;
        static float pendingRefreshSince;
        static int activePanelCount;

        // Suppress camera-glass repaints (and the 3072x2304 4xMSAA SharedOVROverlayCanvas redraws
        // they trigger) while the headset is actively rotating/translating so EyeBuffer visuals
        // stay locked to 90 Hz and frosted glass settles smoothly once head motion slows.
        static Camera trackedHeadCamera;
        static int headMotionFrame = -1;
        static bool hasLastHeadPose;
        static Vector3 lastHeadPos;
        static Quaternion lastHeadRot = Quaternion.identity;
        static float lastHeadSampleTime;
        static float headMotionSuppressUntil;
        static bool headMoving;
        static int settleUpdatesRemaining;

        // Shared equirectangular VR180/VR360 Gaussian blur for immersive panorama frosted glass.
        static RenderTexture sharedPanoFrame;
        static int sharedPanoFrameTick = -1;
        static int sharedPanoVersion;
        static float nextSharedPanoBlurAt;
        static Texture lastSharedPanoSource;
        static int lastSharedPanoLayout = -1;
        static MyVulkanSurfacePlugin.VideoProjection lastSharedPanoProjection;
        static Vector4 lastSharedPanoToneGain = Vector4.one;
        static Vector4 lastSharedPanoToneOffset = Vector4.zero;
        static float lastSharedPanoToneSaturation = 1f;

        // Shared 360-degree Gaussian blur for active virtual environment frosted glass.
        static RenderTexture sharedEnvFrame;
        static int sharedEnvFrameTick = -1;
        static int sharedEnvVersion;
        static int lastSharedEnvCaptureVersion = -1;
        static Texture lastSharedEnvSource;

        int current, availableEyes, appliedBlurVersion = -1, appliedPanoVersion = -1, appliedEnvVersion = -1, appliedEnvEpoch = -1;
        int sourceMode = SourceNone;
        bool valid, countedActive, awaitingFreshCameraFrame;
        bool focused = true, paused;
        Pose panelPose;
        Vector3 panelScale;
        Vector2 panelSize;
        Vector3 lastPanoEyePos;
        Quaternion lastPanoRotation = Quaternion.identity;
        float lastPanoZoom = 1f;
        MyVulkanSurfacePlugin.VideoProjection lastPanelPanoProjection;
        bool originalEnabled;
        const float BlurIntervalSeconds = 0.22f;
#if !ABPLAYER_PICO
        const float SettleBlurIntervalSeconds = 0.16f;
        const float PanoBlurIntervalSeconds = 0.06f;
#endif
        const float CameraBlurResolutionScale = 0.5f;
#if ABPLAYER_PICO
        const float HeadAngularMotionThresholdDegPerSec = 16f;
        const float HeadLinearMotionThresholdMetersPerSec = 0.10f;
        const float HeadMotionCooldownSeconds = 0.08f;
#else
        const float HeadAngularMotionThresholdDegPerSec = 10f;
        const float HeadLinearMotionThresholdMetersPerSec = 0.07f;
        const float HeadMotionCooldownSeconds = 0.30f;
#endif
        const float CameraHistoryBlendWeight = 0.28f;
#if ABPLAYER_PICO
        static (string track, int buffer, uint updates) lastPanoFrame;
        const float EnvEyeRepointThresholdMeters = 0.04f;
        const float PanoEyeRepointThresholdMeters = 0.04f;
#else
        const int EnvBlurWidth = 256;
        const int EnvBlurHeight = 128;
        const float EnvEyeRepointThresholdMeters = 0.20f;
        const float PanoEyeRepointThresholdMeters = 0.15f;
#endif
        const int WindowHistoryWidth = 256;
        const int WindowHistoryHeight = 144;

        public bool HasLiveCameraFeed => valid;
        public bool IsSamplingPanoBackground => valid && sourceMode == SourcePano;
        internal bool highContrastBacking;
        bool hasCustomBackdrop;
        bool liveGlassSuppressed;
        Vector4 customFillColor, customFallbackColor;
        public bool IsSamplingEnvironmentBackground => valid && sourceMode == SourceEnvironment;

        internal void SetLiveGlassSuppressed(bool suppressed)
        {
            if (liveGlassSuppressed == suppressed) return;
            liveGlassSuppressed = suppressed;
            if (suppressed && (valid || sourceMode != SourceNone))
            {
                sourceMode = SourceNone;
                ReleaseBuffers();
            }
        }

        internal void SetBackdropColors(Vector4 fillColor, Vector4 fallbackColor)
        {
            if (hasCustomBackdrop && customFillColor == fillColor && customFallbackColor == fallbackColor) return;
            hasCustomBackdrop = true;
            customFillColor = fillColor;
            customFallbackColor = fallbackColor;
            ApplyBackdropColors();
        }

        internal void ClearBackdropColors()
        {
            if (!hasCustomBackdrop) return;
            hasCustomBackdrop = false;
            ApplyBackdropColors();
        }

        void ApplyBackdropColors()
        {
            if (!glass) return;
            if (hasCustomBackdrop)
            {
                glass.SetVector("_FillColor", customFillColor);
                glass.SetVector("_FallbackColor", customFallbackColor);
            }
            else if (highContrastBacking)
            {
                // Limit the live image's contribution even on snow / white frames.
                // Values are linear, local to this panel and applied before the edge fade.
                glass.SetVector("_FillColor", new Vector4(.010f, .015f, .026f, .92f));
                glass.SetVector("_FallbackColor", new Vector4(.016f, .022f, .036f, .96f));
            }
            else if (frostedMaterialTemplate)
            {
                if (frostedMaterialTemplate.HasProperty("_FillColor"))
                    glass.SetColor("_FillColor", frostedMaterialTemplate.GetColor("_FillColor"));
                if (frostedMaterialTemplate.HasProperty("_FallbackColor"))
                    glass.SetColor("_FallbackColor", frostedMaterialTemplate.GetColor("_FallbackColor"));
            }
            if (background) background.SetMaterialDirty();
        }

        internal static event System.Action HeadMotionStopped;

        internal static bool IsHeadMovingNow()
        {
            UpdateHeadMotionState();
            return headMoving;
        }

        static void SetHeadMoving(bool next)
        {
            bool wasMoving = headMoving;
            headMoving = next;
            if (wasMoving && !next)
                HeadMotionStopped?.Invoke();
        }

        void OnEnable()
        {
            var canvas = GetComponentInChildren<Canvas>(true);
            if (canvas && canvas.transform.childCount > 0)
                canvas.transform.GetChild(0).TryGetComponent(out background);
            if (!background) return;
            if (!countedActive) { activePanelCount++; countedActive = true; }
            original = background.material == background.defaultMaterial || background.material == frostedMaterialTemplate
                ? null : background.material;
            originalColor = background.color;
            originalSprite = background.sprite;
            originalEnabled = background.enabled;
            if (Application.isPlaying)
            {
                focused = Application.isFocused;
                paused = false;
                OVRManager.InputFocusAcquired += OnInputFocusAcquired;
                OVRManager.InputFocusLost += OnInputFocusLost;
            }
            BindGlass();
        }

        void OnDisable()
        {
            OVRManager.InputFocusAcquired -= OnInputFocusAcquired;
            OVRManager.InputFocusLost -= OnInputFocusLost;
            if (background)
            {
                background.material = original;
                background.color = originalColor;
                background.sprite = originalSprite;
                background.enabled = originalEnabled;
            }
            ReleaseBuffers();
            Release(glass); Release(history);
            glass = history = null;
            if (countedActive)
            {
                countedActive = false;
                activePanelCount = Mathf.Max(0, activePanelCount - 1);
                if (activePanelCount == 0)
                {
                    ReleaseSharedBlur();
                    ReleaseSharedPanoBlur();
                    ReleaseSharedEnvBlur();
                }
            }
        }

        static void InvalidateStagedCameraRefresh(bool markFramesStale = false, bool resetHeadMotion = true)
        {
            for (int i = 0; i < stagedPoseFrame.Length; ++i) stagedPoseFrame[i] = -1;
            stagedMask = 0;
            pendingRefreshMask = 0;
            pendingRefreshSince = 0f;
            lastSharedBlurTick = -1;
            if (resetHeadMotion)
            {
                hasLastHeadPose = false;
                SetHeadMoving(false);
                headMotionSuppressUntil = 0f;
            }
            if (markFramesStale && sharedEyes != 0) cameraFramesStale = true;
        }

        static void SyncCameraAvailability(PassthroughCameraCaptureManager capture)
        {
            int liveMask = 0;
            for (int i = 0; i < sharedFrames.Length; i++)
            {
                var eye = capture.Eye(i);
                if (eye && eye.IsPlaying) liveMask |= 1 << i;
            }
            int dropped = (sharedEyes | validEyeMask) & ~liveMask;
            if (dropped != 0)
            {
                sharedEyes &= liveMask;
                validEyeMask &= liveMask;
                stagedMask &= liveMask;
                pendingRefreshMask &= liveMask;
                if (sharedEyes == 0 && validEyeMask == 0) ReleaseSharedBlur();
            }
        }

        void OnApplicationFocus(bool hasFocus)
        {
            focused = hasFocus;
            if (!hasFocus) InvalidateStagedCameraRefresh();
        }
        void OnApplicationPause(bool isPaused)
        {
            paused = isPaused;
            if (isPaused) InvalidateStagedCameraRefresh();
        }
        void OnInputFocusAcquired() => focused = true;
        void OnInputFocusLost()
        {
            focused = false;
            InvalidateStagedCameraRefresh();
        }

        static void Release(Object resource)
        {
            if (!resource) return;
            if (Application.isPlaying) Destroy(resource); else DestroyImmediate(resource);
        }

        static RenderTexture Buffer(int w, int h, TextureWrapMode wrapU = TextureWrapMode.Clamp)
        {
            var format = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf)
                ? RenderTextureFormat.ARGBHalf : RenderTextureFormat.ARGB32;
            var rt = new RenderTexture(w, h, 0, format) {
                wrapModeU = wrapU, wrapModeV = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear, hideFlags = HideFlags.DontSave };
            rt.Create();
            return rt;
        }

        static void ReleaseSharedBlur()
        {
            for (int i = 0; i < sharedFrames.Length; ++i)
            {
                if (sharedFrames[i])
                {
                    if (RenderTexture.active == sharedFrames[i]) RenderTexture.active = null;
                    sharedFrames[i].Release();
                    Release(sharedFrames[i]);
                    sharedFrames[i] = null;
                }
            }
            if (!sharedPanoFrame && !sharedEnvFrame)
            {
                Release(sharedBlur);
                sharedBlur = null;
            }
            sharedEyes = 0;
            validEyeMask = 0;
            sharedBlurFrame = -1;
            lastSharedBlurTick = -1;
            cameraFramesStale = false;
            nextSharedBlurAt = 0f;
            for (int i = 0; i < stagedPoseFrame.Length; ++i) stagedPoseFrame[i] = -1;
            stagedMask = 0;
            nextBlitEye = 0;
            pendingRefreshMask = 0;
            pendingRefreshSince = 0f;
            trackedHeadCamera = null;
            headMotionFrame = -1;
            hasLastHeadPose = false;
            headMotionSuppressUntil = 0f;
            SetHeadMoving(false);
            settleUpdatesRemaining = 0;
        }

        static void ReleaseSharedPanoBlur()
        {
            if (sharedPanoFrame)
            {
                if (RenderTexture.active == sharedPanoFrame) RenderTexture.active = null;
                sharedPanoFrame.Release();
                Release(sharedPanoFrame);
                sharedPanoFrame = null;
            }
            if (!sharedFrames[0] && !sharedFrames[1] && !sharedEnvFrame)
            {
                Release(sharedBlur);
                sharedBlur = null;
            }
            sharedPanoFrameTick = -1;
            nextSharedPanoBlurAt = 0f;
            lastSharedPanoSource = null;
            lastSharedPanoLayout = -1;
        }

        static void ReleaseSharedEnvBlur()
        {
            if (sharedEnvFrame)
            {
                if (RenderTexture.active == sharedEnvFrame) RenderTexture.active = null;
                sharedEnvFrame.Release();
                Release(sharedEnvFrame);
                sharedEnvFrame = null;
            }
            if (!sharedFrames[0] && !sharedFrames[1] && !sharedPanoFrame)
            {
                Release(sharedBlur);
                sharedBlur = null;
            }
            sharedEnvFrameTick = -1;
            lastSharedEnvCaptureVersion = -1;
            lastSharedEnvSource = null;
        }

        void ReleaseBuffers()
        {
            for (int i = 0; i < windows.Length; ++i)
            {
                if (windows[i])
                {
                    if (RenderTexture.active == windows[i]) RenderTexture.active = null;
                    windows[i].Release();
                    Release(windows[i]);
                    windows[i] = null;
                }
            }
            current = 0;
            availableEyes = 0;
            appliedBlurVersion = -1;
            appliedPanoVersion = -1;
            appliedEnvVersion = -1;
            appliedEnvEpoch = -1;
            sourceMode = SourceNone;
            valid = false;
            if (glass)
            {
                glass.SetFloat("_HasWindowHistory", 0);
                glass.SetTexture("_WindowHistory", null);
                if (background) background.SetMaterialDirty();
            }
        }

        void BindGlass()
        {
            if (!background || !frostedMaterialTemplate) return;
            if (!glass)
            {
                glass = new Material(frostedMaterialTemplate) { hideFlags = HideFlags.DontSave };
                glass.SetFloat("_HasWindowHistory", 0);
            }
            ApplyBackdropColors();
            background.enabled = originalEnabled;
            background.material = glass;
            background.color = originalColor;
            background.sprite = originalSprite;
        }

#if ABPLAYER_PICO
        // Preserve the authored angular softness. With a very broad theme, reduce
        // the working grid instead of truncating the 2.75 sigma / 24 texel kernel.
        float AngularSigma(bool environment)
        {
            var profile = UIThemeManager.CurrentProfile;
            float sigma = profile ? profile.gaussianSigma : gaussianBlurSigmaPixels;
            return Mathf.Clamp(sigma * 1.45f, environment ? 2.5f : 1.25f, 14f);
        }

        int BlurHeight(bool environment)
        {
            float limit = 256 * 24 / (2.75f * AngularSigma(environment));
            return Mathf.Clamp(Mathf.FloorToInt(limit / 16) * 16, 144, 512);
        }

        // Two FP16 histories, at most 4 MiB per visible panel. Match the panel
        // aspect rather than stretching a landscape history onto portrait popups.
        bool PrepareHistory(RectTransform rect)
        {
            Vector2 size = rect.rect.size;
            float scale = 512f / Mathf.Max(1f, Mathf.Max(size.x, size.y));
            int width = Mathf.Clamp(Mathf.RoundToInt(size.x * scale / 16) * 16, 64, 512);
            int height = Mathf.Clamp(Mathf.RoundToInt(size.y * scale / 16) * 16, 64, 512);
            if (windows[0] && windows[0].IsCreated() && windows[1] && windows[1].IsCreated() &&
                windows[0].width == width && windows[0].height == height) return true;
            ReleaseBuffers();
            windows[0] = Buffer(width, height);
            windows[1] = Buffer(width, height);
            if (windows[0].IsCreated() && windows[1].IsCreated()) return true;
            ReleaseBuffers();
            return false;
        }

#if DEVELOPMENT_BUILD && UNITY_ANDROID
        internal RenderTexture ReplayWindow => valid ? windows[current] : null;
#endif
#endif

        void UpdateSharedPanoBlur(MyVulkanSurfacePlugin player)
        {
            if (sharedPanoFrameTick == Time.frameCount) return;
            sharedPanoFrameTick = Time.frameCount;

            Texture videoTex = player ? player.VideoTexture : null;
            if (!player || !player.HasFrame || !videoTex || videoTex.width <= 0 || videoTex.height <= 0)
            {
                if (sharedPanoFrame) ReleaseSharedPanoBlur();
                return;
            }

            if (!sharedBlur)
                sharedBlur = new Material(gaussianBlurMaterialTemplate) { hideFlags = HideFlags.DontSave };

            bool is360 = player.Projection == MyVulkanSurfacePlugin.VideoProjection.Equirect360;
#if ABPLAYER_PICO
            int targetH = BlurHeight(false);
            int targetW = is360 ? targetH * 2 : targetH;
#else
            int targetW = is360 ? 512 : 256;
            int targetH = 256;
#endif
            TextureWrapMode wrapU = is360 ? TextureWrapMode.Repeat : TextureWrapMode.Clamp;
            bool coldInit = !sharedPanoFrame || sharedPanoFrame.width != targetW ||
                sharedPanoFrame.height != targetH || sharedPanoFrame.wrapModeU != wrapU;
#if ABPLAYER_PICO
            coldInit |= sharedPanoFrame && !sharedPanoFrame.IsCreated();
#endif
            if (coldInit)
            {
                if (sharedPanoFrame)
                {
                    if (RenderTexture.active == sharedPanoFrame) RenderTexture.active = null;
                    sharedPanoFrame.Release();
                    Release(sharedPanoFrame);
                }
                sharedPanoFrame = Buffer(targetW, targetH, wrapU);
#if ABPLAYER_PICO
                if (!sharedPanoFrame.IsCreated()) { ReleaseSharedPanoBlur(); return; }
#endif
            }

            Vector4 gain = player.ToneGain;
            Vector4 offset = player.ToneOffset;
            float saturation = player.ToneSaturation;
            bool metaChanged = videoTex != lastSharedPanoSource ||
                player.StereoLayout != lastSharedPanoLayout ||
                player.Projection != lastSharedPanoProjection ||
                (gain - lastSharedPanoToneGain).sqrMagnitude > 1e-5f ||
                (offset - lastSharedPanoToneOffset).sqrMagnitude > 1e-5f ||
                Mathf.Abs(saturation - lastSharedPanoToneSaturation) > 1e-4f;

            float now = Time.unscaledTime;
            bool playing = player.IsPlaying != null && player.IsPlaying.Value;
#if ABPLAYER_PICO
            // NativeBuffersThisSelection advances on a newly bound Android frame.
            // A provider that reuses a texture without a counter still refreshes.
            var stamp = (player.CurrentTrackId, player.NativeBuffersThisSelection, videoTex.updateCount);
            if (!coldInit && !metaChanged && stamp == lastPanoFrame && (!playing || now < nextSharedPanoBlurAt))
                return;
            lastPanoFrame = stamp;
            nextSharedPanoBlurAt = now + (player.NativeBuffersThisSelection > 0 ? .1f : 1f / 60);
#else
            if (!coldInit && !metaChanged && (!playing || now < nextSharedPanoBlurAt))
                return;
            nextSharedPanoBlurAt = now + PanoBlurIntervalSeconds;
#endif

            BlurPanoEyeTexture(videoTex, sharedPanoFrame, sharedBlur, player.StereoLayout, is360, gain, offset, saturation);
            lastSharedPanoSource = videoTex;
            lastSharedPanoLayout = player.StereoLayout;
            lastSharedPanoProjection = player.Projection;
            lastSharedPanoToneGain = gain;
            lastSharedPanoToneOffset = offset;
            lastSharedPanoToneSaturation = saturation;
            sharedPanoVersion++;
        }

        static void UpdateHeadMotionState()
        {
            if (headMotionFrame == Time.frameCount) return;
            headMotionFrame = Time.frameCount;

            if (!trackedHeadCamera || !trackedHeadCamera.isActiveAndEnabled)
                trackedHeadCamera = Camera.main;
            if (!trackedHeadCamera)
            {
                SetHeadMoving(false);
                return;
            }

            Transform tf = trackedHeadCamera.transform;
            Vector3 pos = tf.position;
            Quaternion rot = tf.rotation;
            float now = Time.unscaledTime;
            if (!hasLastHeadPose)
            {
                lastHeadPos = pos;
                lastHeadRot = rot;
                lastHeadSampleTime = now;
                hasLastHeadPose = true;
                SetHeadMoving(false);
                return;
            }

            float dt = now - lastHeadSampleTime;
            if (dt < 1e-4f) return;
            if (dt > 0.25f)
            {
                // Resumed after pause, focus loss, or mode switch: re-anchor without triggering suppression.
                lastHeadPos = pos;
                lastHeadRot = rot;
                lastHeadSampleTime = now;
                SetHeadMoving(false);
                headMotionSuppressUntil = 0f;
                return;
            }

            float angSpeed = Quaternion.Angle(lastHeadRot, rot) / dt;
            float linSpeed = Vector3.Distance(lastHeadPos, pos) / dt;
            lastHeadPos = pos;
            lastHeadRot = rot;
            lastHeadSampleTime = now;

            bool wasMoving = headMoving;
            if (angSpeed > HeadAngularMotionThresholdDegPerSec || linSpeed > HeadLinearMotionThresholdMetersPerSec)
            {
                headMotionSuppressUntil = now + HeadMotionCooldownSeconds;
                SetHeadMoving(true);
                settleUpdatesRemaining = 2;
                if (sharedEyes != 0 && !cameraFramesStale)
                {
                    pendingRefreshMask = 0;
                    pendingRefreshSince = 0f;
                    stagedMask &= ~sharedEyes;
                }
            }
            else
            {
                SetHeadMoving(now < headMotionSuppressUntil);
                if (wasMoving && !headMoving)
                    nextSharedBlurAt = Mathf.Min(nextSharedBlurAt, now);
            }
        }

        void BlitCameraEye(
            int index,
            Texture texture,
            Pose pose,
            Vector2 principal,
            Vector2 focal,
            int divisor,
            float extension,
            float now,
            ref bool coldInited)
        {
            if (!sharedBlur) sharedBlur = new Material(gaussianBlurMaterialTemplate) { hideFlags = HideFlags.DontSave };
            int width = Mathf.Max(1, Mathf.RoundToInt(Mathf.Max(1, texture.width / divisor) * extension * CameraBlurResolutionScale));
            int height = Mathf.Max(1, Mathf.RoundToInt(Mathf.Max(1, texture.height / divisor) * extension * CameraBlurResolutionScale));
            bool wasCold = !sharedFrames[index] || (validEyeMask & (1 << index)) == 0;
            if (!sharedFrames[index] || !sharedFrames[index].IsCreated() ||
                sharedFrames[index].width != width || sharedFrames[index].height != height)
            {
                if (sharedFrames[index])
                {
                    if (RenderTexture.active == sharedFrames[index]) RenderTexture.active = null;
                    sharedFrames[index].Release();
                    Release(sharedFrames[index]);
                }
                sharedFrames[index] = Buffer(width, height);
            }
            BlurCameraTexture(texture, sharedFrames[index], sharedBlur);
            sharedCameraPose[index] = pose;
            sharedPrincipal[index] = principal;
            sharedFocal[index] = focal;
            validEyeMask |= 1 << index;
            if (wasCold)
            {
                coldInited = true;
            }
            else
            {
                if (pendingRefreshMask == 0) pendingRefreshSince = now;
                pendingRefreshMask |= 1 << index;
            }
        }

        void UpdateSharedBlur(PassthroughCameraCaptureManager capture, int divisor, float extension)
        {
#if ABPLAYER_PICO
            // CameraPack applies both textures at the end of a frame. Sample the
            // current pair with their acquisition poses before either is updated.
            if (sharedBlurFrame == Time.frameCount) return;
            sharedBlurFrame = Time.frameCount;
            float now = Time.unscaledTime;
            if (!cameraFramesStale && sharedEyes != 0 && now < nextSharedBlurAt) return;
            bool cold = false;
            int refreshedMask = 0;
            int nextMask = 0;
            for (int i = 0; i < sharedFrames.Length; i++)
            {
                if (capture.TrySample(i, out var texture, out var pose, out var principal, out var focal))
                {
                    BlitCameraEye(i, texture, pose, principal, focal, divisor, extension, now, ref cold);
                    refreshedMask |= 1 << i;
                    nextMask |= 1 << i;
                }
                else if (!cameraFramesStale && sharedFrames[i] && (validEyeMask & (1 << i)) != 0)
                {
                    var eye = capture.Eye(i);
                    if (eye && eye.IsPlaying) nextMask |= 1 << i;
                }
            }
            if (refreshedMask == 0) return;
            pendingRefreshMask = 0;
            sharedEyes = validEyeMask = nextMask;
            cameraFramesStale = false;
            nextSharedBlurAt = now + 1f / 8f;
            sharedBlurVersion++;
#else
            int frame = Time.frameCount;
            if (sharedBlurFrame == frame) return;
            // If one or more frames were skipped (panel faded out, focus lost, etc.), the camera
            // texture may have advanced while we were not observing; drop discontinuous staged poses.
            if (lastSharedBlurTick >= 0 && frame - lastSharedBlurTick > 1)
            {
                for (int i = 0; i < stagedPoseFrame.Length; ++i) stagedPoseFrame[i] = -1;
                stagedMask = 0;
            }
            sharedBlurFrame = frame;
            lastSharedBlurTick = frame;
            int playingMask = 0;
            int eyes = 0;
            bool coldInited = false;
            bool blittedThisFrame = false;
            float now = Time.unscaledTime;
            bool cycleOpen = cameraFramesStale || pendingRefreshMask != 0 || stagedMask != 0 || sharedEyes == 0 || now >= nextSharedBlurAt;

            // Step 1: Consume at most one previously staged eye whose GL.IssuePluginEvent has completed.
            for (int offset = 0; offset < sharedFrames.Length; offset++)
            {
                int i = (nextBlitEye + offset) & 1;
                if ((stagedMask & (1 << i)) == 0 || frame <= stagedPoseFrame[i]) continue;
                stagedMask &= ~(1 << i);
                if (frame - stagedPoseFrame[i] > 6) continue;
                var eye = capture.Eye(i);
                if (!eye || !eye.IsPlaying) continue;
                var texture = eye.GetTexture();
                if (!texture) continue;
                BlitCameraEye(i, texture, stagedCameraPose[i], stagedPrincipal[i], stagedFocal[i],
                    divisor, extension, now, ref coldInited);
                blittedThisFrame = true;
                nextBlitEye = 1 - i;
                break;
            }

            // Step 2: Stage fresh poses on update frames for next-frame Blit, or cold-init already-settled textures.
            // If an eye is still staged and receives another camera frame before being blitted, roll its pose
            // forward so the subsequent Blit always pairs with the exact texture timestamp in _texture.
            for (int i = 0; i < sharedFrames.Length; i++)
            {
                var eye = capture.Eye(i);
                if (!eye || !eye.IsPlaying)
                {
                    stagedMask &= ~(1 << i);
                    continue;
                }
                playingMask |= 1 << i;
                bool needsColdInit = !sharedFrames[i] || (validEyeMask & (1 << i)) == 0;
                bool alreadyStaged = (stagedMask & (1 << i)) != 0;
                bool wantUpdate = needsColdInit || (cycleOpen && (pendingRefreshMask & (1 << i)) == 0);
                if (eye.IsUpdatedThisFrame && (wantUpdate || alreadyStaged))
                {
                    var pose = eye.GetCameraPose();
                    stagedCameraPose[i] = pose;
                    stagedPrincipal[i] = eye.WorldToViewportPoint(pose.position + pose.rotation * Vector3.forward, pose);
                    stagedFocal[i] = eye.WorldToViewportPoint(pose.position + pose.rotation * Vector3.one, pose) - stagedPrincipal[i];
                    stagedPoseFrame[i] = frame;
                    stagedMask |= 1 << i;
                }
                else if (needsColdInit && !alreadyStaged && !blittedThisFrame)
                {
                    var texture = eye.GetTexture();
                    if (texture)
                    {
                        var pose = eye.GetCameraPose();
                        var principal = eye.WorldToViewportPoint(pose.position + pose.rotation * Vector3.forward, pose);
                        var focal = eye.WorldToViewportPoint(pose.position + pose.rotation * Vector3.one, pose) - principal;
                        BlitCameraEye(i, texture, pose, principal, focal, divisor, extension, now, ref coldInited);
                        blittedThisFrame = true;
                        nextBlitEye = 1 - i;
                    }
                }
                if (sharedFrames[i] && (validEyeMask & (1 << i)) != 0) eyes |= 1 << i;
            }
            if (eyes == 0)
            {
                if (sharedEyes != 0 || sharedFrames[0] || sharedFrames[1]) ReleaseSharedBlur();
                return;
            }
            sharedEyes = eyes;
            bool pairComplete = playingMask != 0 && (pendingRefreshMask & playingMask) == playingMask;
            bool partialTimedOut = pendingRefreshMask != 0 && (now - pendingRefreshSince) >= 0.12f;
            if (coldInited || pairComplete || partialTimedOut)
            {
                pendingRefreshMask = 0;
                pendingRefreshSince = 0f;
                cameraFramesStale = false;
                float interval = settleUpdatesRemaining > 0 ? SettleBlurIntervalSeconds : BlurIntervalSeconds;
                if (settleUpdatesRemaining > 0) settleUpdatesRemaining--;
                nextSharedBlurAt = now + interval;
                sharedBlurVersion++;
            }
#endif
        }

        void LateUpdate()
        {
            if (!glass || !background) return;
            if (Application.isPlaying && !Application.isBatchMode && (!focused || paused)) return;
            if (Application.isPlaying && background.canvasRenderer.GetInheritedAlpha() <= 0.01f) return;
            var rect = background.rectTransform;
            glass.SetVector("_PanelSize", rect.rect.size);
            if (liveGlassSuppressed)
            {
                if (valid || sourceMode != SourceNone)
                {
                    sourceMode = SourceNone;
                    ReleaseBuffers();
                }
                return;
            }
            if (!Application.isPlaying || !gaussianBlurMaterialTemplate || !windowHistoryMaterialTemplate)
            {
                if (Application.isPlaying && valid) ReleaseBuffers();
                return;
            }

            UpdateHeadMotionState();

            var player = MyVulkanSurfacePlugin.Instance;
            if (player && player.IsPanoMode != null && player.IsPanoMode.Value)
            {
                if (sharedEnvFrame) ReleaseSharedEnvBlur();
                if (sourceMode == SourceCamera) InvalidateStagedCameraRefresh(markFramesStale: true, resetHeadMotion: false);
#if ABPLAYER_PICO
                if (!PrepareHistory(rect)) return;
#endif
                UpdatePanoGlass(player, rect);
                return;
            }

            if (sharedPanoFrame) ReleaseSharedPanoBlur();

            if (VirtualEnvironmentManager.TryGetEnvironmentGlassFeed(
                out RenderTexture envEquirect, out Vector3 envEyePos, out int envCaptureVersion))
            {
                if (sourceMode == SourceCamera) InvalidateStagedCameraRefresh(markFramesStale: true, resetHeadMotion: false);
#if ABPLAYER_PICO
                if (!PrepareHistory(rect)) return;
                // Reproject existing glass at the current eye even while the
                // six faces of the next environment capture are still pending.
                if (trackedHeadCamera) envEyePos = trackedHeadCamera.transform.position;
#endif
                UpdateEnvironmentGlass(envEquirect, envEyePos, envCaptureVersion, rect);
                return;
            }

            // While a virtual environment has replaced passthrough and is warming its initial 6-face
            // cubemap (cold start or returning from VR180/360 pano), stay off the physical-room camera path.
            if (VirtualEnvironmentManager.IsVirtualEnvironmentEffectivelyVisible && !VirtualEnvironmentManager.KeepPassthroughVisible)
            {
                if (sourceMode == SourceCamera) InvalidateStagedCameraRefresh(markFramesStale: true, resetHeadMotion: false);
                if (valid && sourceMode != SourceEnvironment) ReleaseBuffers();
                return;
            }

            if (sharedEnvFrame) ReleaseSharedEnvBlur();
            bool switchedToCamera = sourceMode != SourceCamera;
            if (switchedToCamera)
            {
                appliedBlurVersion = -1;
                sourceMode = SourceCamera;
                if (cameraFramesStale) awaitingFreshCameraFrame = true;
            }

            var capture = PassthroughCameraCaptureManager.Instance;
            if (!capture)
            {
                if (valid) ReleaseBuffers();
                return;
            }
#if ABPLAYER_PICO
            capture.WantGlass();
            if (!PrepareHistory(rect)) return;
            // Keep the last projected glass on the moving/resizing/returning quad BEFORE sampling or
            // blurring camera frames (matching UpdateEnvironmentGlass) so dragging triggers zero GPU blurs
            // and zero SharedOVROverlayCanvas 4xMSAA redraws.
            if (valid && !switchedToCamera && !awaitingFreshCameraFrame && !cameraFramesStale &&
                Interaction.CommonData.IsTransformingPanel(rect)) return;
#else
            capture.MarkCameraNeeded();
#endif
            SyncCameraAvailability(capture);
            var profile = UIThemeManager.CurrentProfile;
            int divisor = Mathf.Clamp(profile ? profile.downsampleDivisor : 5, 1, 10);
            float extension = Mathf.Clamp(profile ? profile.edgeExtensionScale : 3.3f, 1, 10);
            bool needFresh = awaitingFreshCameraFrame || cameraFramesStale;
            if (!headMoving || !valid || switchedToCamera || needFresh || sharedEyes == 0)
            {
#if ABPLAYER_PICO
                capture.WantSample();
#endif
                UpdateSharedBlur(capture, divisor, extension);
            }
            int eyes = sharedEyes;
            if (eyes == 0) { if (valid) ReleaseBuffers(); return; }
            // Do not commit stale pre-switch camera frames before the first fresh post-switch capture lands.
            if (cameraFramesStale) return;
            if (!history) history = new Material(windowHistoryMaterialTemplate) { hideFlags = HideFlags.DontSave };
            bool fresh = appliedBlurVersion != sharedBlurVersion;
            bool geometryChanged = !valid ||
                Vector3.Distance(rect.position, panelPose.position) > .001f ||
                Quaternion.Angle(rect.rotation, panelPose.rotation) > .1f ||
                Vector3.Distance(rect.lossyScale, panelScale) > .001f ||
                rect.rect.size != panelSize;
            // Suppress periodic camera-glass repaints while the headset is moving and the panel itself is stationary.
            // Allow immediate updates on source switch, camera availability change, or repositioning.
            if (headMoving && valid && !switchedToCamera && !awaitingFreshCameraFrame && !geometryChanged && eyes == availableEyes) return;
            if (!fresh && !switchedToCamera && !awaitingFreshCameraFrame && eyes == availableEyes && !geometryChanged) return;
            bool replacePrevious = !valid || switchedToCamera || awaitingFreshCameraFrame;
            awaitingFreshCameraFrame = false;
            appliedBlurVersion = sharedBlurVersion;
            availableEyes = eyes;
            panelPose = new Pose(rect.position, rect.rotation);
            panelScale = rect.lossyScale;
            panelSize = rect.rect.size;
            rect.GetWorldCorners(corners);
            history.SetFloat(PanoModeId, 0f);
            for (int i = 0; i < sharedFrames.Length; i++)
            {
                if ((eyes & (1 << i)) == 0) continue;
                var pose = sharedCameraPose[i];
                var worldToCamera = Quaternion.Inverse(pose.rotation);
                for (int j = 0; j < corners.Length; j++)
                {
                    Vector3 p = worldToCamera * (corners[j] - pose.position);
                    projected[i][j] = new Vector4(p.x * sharedFocal[i].x + p.z * sharedPrincipal[i].x,
                        p.y * sharedFocal[i].y + p.z * sharedPrincipal[i].y, p.z, 0);
                }
                history.SetVectorArray(maps[i], projected[i]);
                history.SetTexture(sources[i], sharedFrames[i]);
            }
            history.SetVector("_Available", new Vector4(eyes & 1, (eyes >> 1) & 1, 0, 0));
            history.SetFloat("_ExtensionScale", extension);
            history.SetFloat("_CapturedFrameFeather", .05f);
            history.SetFloat(BlendWeightId, CameraHistoryBlendWeight);
            if (!windows[0]) { windows[0] = Buffer(WindowHistoryWidth, WindowHistoryHeight); windows[1] = Buffer(WindowHistoryWidth, WindowHistoryHeight); }
            history.SetFloat("_HasPrevious", replacePrevious ? 0f : 1f);
            var prevActive = RenderTexture.active;
            try { Graphics.Blit(windows[current], windows[1 - current], history, 0); }
            finally { RenderTexture.active = prevActive; }
            current = 1 - current;
            glass.SetTexture("_WindowHistory", windows[current]);
            background.SetMaterialDirty();
            glass.SetFloat("_HasWindowHistory", 1);
            valid = true;
        }

        void UpdatePanoGlass(MyVulkanSurfacePlugin player, RectTransform rect)
        {
            bool switchedSource = sourceMode != SourcePano;
            if (switchedSource)
            {
                appliedPanoVersion = -1;
                sourceMode = SourcePano;
            }

            bool geometryChanged = !valid ||
                Vector3.Distance(rect.position, panelPose.position) > .001f ||
                Quaternion.Angle(rect.rotation, panelPose.rotation) > .1f ||
                Vector3.Distance(rect.lossyScale, panelScale) > .001f ||
                rect.rect.size != panelSize;
            // Suppress periodic pano-glass blurs and SharedOVROverlayCanvas redraws while head is moving
            // on stationary panels; allow immediate repaints on source switch, first paint, or panel drag.
            if (headMoving && valid && !switchedSource && !geometryChanged) return;

            UpdateSharedPanoBlur(player);
            if (!sharedPanoFrame)
            {
                if (valid) ReleaseBuffers();
                return;
            }

            if (!history) history = new Material(windowHistoryMaterialTemplate) { hideFlags = HideFlags.DontSave };

            Vector3 eyePos = player.PanoramaEyePosition;
            Quaternion panoRot = player.PanoramaRotation;
            float panoZoom = player.PanoZoom;
            var panoProj = player.Projection;
            bool fresh = appliedPanoVersion != sharedPanoVersion;

            if (!fresh && !switchedSource && valid &&
                !geometryChanged &&
                Vector3.Distance(eyePos, lastPanoEyePos) <= PanoEyeRepointThresholdMeters &&
                Quaternion.Angle(panoRot, lastPanoRotation) <= .1f &&
                Mathf.Abs(panoZoom - lastPanoZoom) <= .0005f &&
                panoProj == lastPanelPanoProjection)
                return;

            bool replacePrevious = !valid || switchedSource;
#if ABPLAYER_PICO
            replacePrevious |= geometryChanged || Vector3.Distance(eyePos, lastPanoEyePos) > PanoEyeRepointThresholdMeters ||
                Quaternion.Angle(panoRot, lastPanoRotation) > .1f || Mathf.Abs(panoZoom - lastPanoZoom) > .0005f ||
                panoProj != lastPanelPanoProjection;
#endif
            appliedPanoVersion = sharedPanoVersion;
            panelPose = new Pose(rect.position, rect.rotation);
            panelScale = rect.lossyScale;
            panelSize = rect.rect.size;
            lastPanoEyePos = eyePos;
            lastPanoRotation = panoRot;
            lastPanoZoom = panoZoom;
            lastPanelPanoProjection = panoProj;

            rect.GetWorldCorners(corners);
            Quaternion invDome = Quaternion.Inverse(panoRot);
            for (int j = 0; j < corners.Length; j++)
            {
                Vector3 worldOffset = corners[j] - eyePos;
                if (worldOffset.sqrMagnitude < 1e-6f) worldOffset = rect.forward;
                Vector3 domeDir = invDome * worldOffset;
                panoProjected[j] = new Vector4(domeDir.x, domeDir.y, domeDir.z, 0f);
            }

            float longitude = panoProj == MyVulkanSurfacePlugin.VideoProjection.Equirect360
                ? Mathf.PI * 2f
                : Mathf.PI;
            history.SetFloat(PanoModeId, 1f);
            history.SetFloat(PanoLongitudeId, longitude);
            history.SetFloat(PanoZoomId, panoZoom);
            history.SetVectorArray(PanoCornersId, panoProjected);
            history.SetTexture(PanoTexId, sharedPanoFrame);
            history.SetFloat(BlendWeightId, CameraHistoryBlendWeight);

            if (!windows[0]) { windows[0] = Buffer(WindowHistoryWidth, WindowHistoryHeight); windows[1] = Buffer(WindowHistoryWidth, WindowHistoryHeight); }
            history.SetFloat("_HasPrevious", replacePrevious ? 0f : 1f);
            var prevActive = RenderTexture.active;
            try { Graphics.Blit(windows[current], windows[1 - current], history, 0); }
            finally { RenderTexture.active = prevActive; }
            current = 1 - current;
            glass.SetTexture("_WindowHistory", windows[current]);
            background.SetMaterialDirty();
            glass.SetFloat("_HasWindowHistory", 1);
            valid = true;
        }

        void UpdateSharedEnvBlur(RenderTexture envEquirect, int captureVersion)
        {
            if (sharedEnvFrameTick == Time.frameCount) return;
            sharedEnvFrameTick = Time.frameCount;

            if (!envEquirect || !envEquirect.IsCreated() || envEquirect.width <= 0 || envEquirect.height <= 0)
            {
                if (sharedEnvFrame) ReleaseSharedEnvBlur();
                return;
            }

            if (!sharedBlur)
                sharedBlur = new Material(gaussianBlurMaterialTemplate) { hideFlags = HideFlags.DontSave };

#if ABPLAYER_PICO
            int EnvBlurHeight = BlurHeight(true), EnvBlurWidth = EnvBlurHeight * 2;
#endif
            bool coldInit = !sharedEnvFrame || !sharedEnvFrame.IsCreated() || sharedEnvFrame.width != EnvBlurWidth || sharedEnvFrame.height != EnvBlurHeight;
            if (coldInit)
            {
                if (sharedEnvFrame)
                {
                    if (RenderTexture.active == sharedEnvFrame) RenderTexture.active = null;
                    sharedEnvFrame.Release();
                    Release(sharedEnvFrame);
                }
                sharedEnvFrame = Buffer(EnvBlurWidth, EnvBlurHeight, TextureWrapMode.Repeat);
                if (!sharedEnvFrame || !sharedEnvFrame.IsCreated())
                {
                    ReleaseSharedEnvBlur();
                    return;
                }
            }

            if (!coldInit && envEquirect == lastSharedEnvSource && captureVersion == lastSharedEnvCaptureVersion)
                return;

            BlurPanoEyeTexture(envEquirect, sharedEnvFrame, sharedBlur, 0, true, Vector4.one, Vector4.zero);
            lastSharedEnvSource = envEquirect;
            lastSharedEnvCaptureVersion = captureVersion;
            sharedEnvVersion++;
        }

        void UpdateEnvironmentGlass(RenderTexture envEquirect, Vector3 eyePos, int captureVersion, RectTransform rect)
        {
            bool switchedSource = sourceMode != SourceEnvironment;
            if (switchedSource)
            {
                appliedEnvVersion = -1;
                appliedEnvEpoch = -1;
                sourceMode = SourceEnvironment;
            }

            int envEpoch = VirtualEnvironmentManager.CurrentGlassCaptureEpoch;
            bool envSwitched = appliedEnvEpoch != envEpoch;
            bool windowsLost = !windows[0] || !windows[0].IsCreated() || !windows[1] || !windows[1].IsCreated();
            bool buffersLost = windowsLost || !sharedEnvFrame || !sharedEnvFrame.IsCreated();

#if ABPLAYER_PICO
            // Reprojecting for each world-space pose dirties the entire shared UI texture.
            // Keep live content, first paints, scene changes and buffer recovery independent.
            if (valid && !switchedSource && !envSwitched && !buffersLost &&
                Interaction.CommonData.IsTransformingPanel(rect)) return;
#endif
            bool geometryChanged = !valid ||
                Vector3.Distance(rect.position, panelPose.position) > .001f ||
                Quaternion.Angle(rect.rotation, panelPose.rotation) > .1f ||
                Vector3.Distance(rect.lossyScale, panelScale) > .001f ||
                rect.rect.size != panelSize;
            // Suppress periodic environment-glass blurs and SharedOVROverlayCanvas redraws while the
            // headset is moving on stationary panels; allow immediate repaints on source switch,
            // environment change, lost GPU buffers, first paint, or repositioning.
            if (headMoving && valid && !switchedSource && !envSwitched && !geometryChanged && !buffersLost) return;

            UpdateSharedEnvBlur(envEquirect, captureVersion);
            if (!sharedEnvFrame || !sharedEnvFrame.IsCreated())
            {
                if (valid) ReleaseBuffers();
                return;
            }

            if (!history) history = new Material(windowHistoryMaterialTemplate) { hideFlags = HideFlags.DontSave };

            bool fresh = appliedEnvVersion != sharedEnvVersion;
            if (!fresh && !switchedSource && !envSwitched && valid && !buffersLost &&
                !geometryChanged &&
                Vector3.Distance(eyePos, lastPanoEyePos) <= EnvEyeRepointThresholdMeters)
                return;

            if (windowsLost)
            {
                for (int i = 0; i < windows.Length; ++i)
                {
                    if (windows[i])
                    {
                        if (RenderTexture.active == windows[i]) RenderTexture.active = null;
                        windows[i].Release();
                        Release(windows[i]);
                        windows[i] = null;
                    }
                }
                windows[0] = Buffer(WindowHistoryWidth, WindowHistoryHeight);
                windows[1] = Buffer(WindowHistoryWidth, WindowHistoryHeight);
                if (!windows[0] || !windows[0].IsCreated() || !windows[1] || !windows[1].IsCreated())
                {
                    ReleaseBuffers();
                    return;
                }
                current = 0;
            }

            bool replacePrevious = !valid || switchedSource || envSwitched || buffersLost;
#if ABPLAYER_PICO
            replacePrevious |= geometryChanged || Vector3.Distance(eyePos, lastPanoEyePos) > EnvEyeRepointThresholdMeters;
#endif
            panelPose = new Pose(rect.position, rect.rotation);
            panelScale = rect.lossyScale;
            panelSize = rect.rect.size;
            lastPanoEyePos = eyePos;
            lastPanoRotation = Quaternion.identity;
            lastPanoZoom = 1f;

            rect.GetWorldCorners(corners);
            for (int j = 0; j < corners.Length; j++)
            {
                Vector3 worldOffset = corners[j] - eyePos;
                if (worldOffset.sqrMagnitude < 1e-6f) worldOffset = rect.forward;
                panoProjected[j] = new Vector4(worldOffset.x, worldOffset.y, worldOffset.z, 0f);
            }

            history.SetFloat(PanoModeId, 1f);
            history.SetFloat(PanoLongitudeId, Mathf.PI * 2f);
            history.SetFloat(PanoZoomId, 1f);
            history.SetVectorArray(PanoCornersId, panoProjected);
            history.SetTexture(PanoTexId, sharedEnvFrame);
            history.SetFloat(BlendWeightId, CameraHistoryBlendWeight);

            history.SetFloat("_HasPrevious", replacePrevious ? 0f : 1f);
            var prevActive = RenderTexture.active;
            try { Graphics.Blit(windows[current], windows[1 - current], history, 0); }
            finally { RenderTexture.active = prevActive; }
            current = 1 - current;
            glass.SetTexture("_WindowHistory", windows[current]);
            background.SetMaterialDirty();
            glass.SetFloat("_HasWindowHistory", 1);
            appliedEnvVersion = sharedEnvVersion;
            appliedEnvEpoch = envEpoch;
            valid = true;
        }

        internal void BlurPanoEyeTexture(
            Texture source,
            RenderTexture output,
            Material filter,
            int stereoLayout,
            bool wrapHorizontal,
            Vector4 toneGain,
            Vector4 toneOffset,
            float toneSaturation = 1f)
        {
#if ABPLAYER_PICO
            float panoSigma = AngularSigma(output == sharedEnvFrame) * (output.height / 256f);
#else
            var profile = UIThemeManager.CurrentProfile;
            float baseSigma = Mathf.Clamp(profile ? profile.gaussianSigma : gaussianBlurSigmaPixels, .5f, 20f);
            // Match the angular frosted-glass softness of the MR camera pipeline scaled to output height.
            float heightScale = Mathf.Clamp(output.height / 256f, 0.25f, 2f);
            float panoSigma = Mathf.Clamp(baseSigma * 1.45f * heightScale, 1.25f, 14f * heightScale);
#endif

            Vector4 srcRect = stereoLayout == 1
                ? new Vector4(0f, 0f, 0.5f, 1f)
                : stereoLayout == 2
                    ? new Vector4(0f, 0.5f, 1f, 0.5f)
                    : new Vector4(0f, 0f, 1f, 1f);
#if ABPLAYER_PICO
            // A bilinear fetch covers two source texels. Respect each eye's
            // independent horizontal/vertical footprint, including packed OU.
            int nx = Mathf.Clamp(Mathf.CeilToInt(source.width * srcRect.z / (2f * output.width)), 1, 8);
            int ny = Mathf.Clamp(Mathf.CeilToInt(source.height * srcRect.w / (2f * output.height)), 1, 8);
            Vector4 grid = new Vector4(nx, ny, srcRect.z / (output.width * nx), srcRect.w / (output.height * ny));
#else
            int eyeSrcWidth = Mathf.Max(1, Mathf.RoundToInt(source.width * srcRect.z));
            int divisor = Mathf.Clamp(Mathf.RoundToInt((float)eyeSrcWidth / Mathf.Max(1, output.width)), 2, 8);
#endif

            TextureWrapMode wrapU = wrapHorizontal ? TextureWrapMode.Repeat : TextureWrapMode.Clamp;
            var down = Temporary(output.descriptor, wrapU);
            var horizontal = Temporary(output.descriptor, wrapU);
            var prevActive = RenderTexture.active;
            try
            {
                filter.SetVector("_SourceRect", srcRect);
                filter.SetFloat("_UseSourceTone", 1f);
                filter.SetVector("_SourceToneGain", toneGain);
                filter.SetVector("_SourceToneOffset", toneOffset);
                filter.SetFloat("_SourceSaturation", toneSaturation);
                filter.SetFloat("_WrapHorizontal", wrapHorizontal ? 1f : 0f);
#if ABPLAYER_PICO
                filter.SetVector("_PicoTapGrid", grid);
                // Unity's Android video wrapper is UNORM with encoded RGB. The
                // environment panorama has already been converted to linear.
                filter.SetFloat("_PicoSourceGamma", output == sharedPanoFrame &&
                    Application.platform == RuntimePlatform.Android ? 1f : 0f);
#else
                filter.SetFloat("_DownsampleFactor", divisor);
#endif
                filter.SetFloat("_BlurSigma", panoSigma);
                Graphics.Blit(source, down, filter, 0);
                Graphics.Blit(down, horizontal, filter, 1);
                Graphics.Blit(horizontal, output, filter, 2);
            }
            finally
            {
                RenderTexture.active = prevActive;
                filter.SetVector("_SourceRect", new Vector4(0f, 0f, 1f, 1f));
                filter.SetFloat("_UseSourceTone", 0f);
                filter.SetFloat("_SourceSaturation", 1f);
                filter.SetFloat("_WrapHorizontal", 0f);
#if ABPLAYER_PICO
                filter.SetVector("_PicoTapGrid", Vector4.zero);
                filter.SetFloat("_PicoSourceGamma", 0f);
#endif
                RenderTexture.ReleaseTemporary(down);
                RenderTexture.ReleaseTemporary(horizontal);
            }
        }

        internal void BlurCameraTexture(Texture source, RenderTexture output, Material filter)
        {
            var profile = UIThemeManager.CurrentProfile;
            int divisor = Mathf.Clamp(profile ? profile.downsampleDivisor : 5, 1, 10);
            float extension = Mathf.Clamp(profile ? profile.edgeExtensionScale : 3.3f, 1, 10);
            float sigma = Mathf.Clamp(profile ? profile.gaussianSigma : gaussianBlurSigmaPixels, .5f, 20);
            var desc = output.descriptor;
            desc.width = Mathf.Max(1, source.width / divisor);
            desc.height = Mathf.Max(1, source.height / divisor);
            float resScale = Mathf.Clamp((float)output.width / Mathf.Max(1f, desc.width * extension), 0.25f, 1f);
            var down = Temporary(desc);
            var padded = Temporary(output.descriptor);
            var horizontal = Temporary(output.descriptor);
            desc.width = 512;
            desc.height = 1;
            var edge = Temporary(desc, TextureWrapMode.Repeat);
            desc.width = 32;
            var smoothEdge = Temporary(desc, TextureWrapMode.Repeat);
            var prevActive = RenderTexture.active;
            try
            {
                filter.SetVector("_SourceRect", new Vector4(0f, 0f, 1f, 1f));
                filter.SetFloat("_UseSourceTone", 0f);
                filter.SetFloat("_WrapHorizontal", 0f);
                filter.SetFloat("_DownsampleFactor", divisor);
                filter.SetFloat("_BlurSigma", sigma * extension * resScale);
                filter.SetFloat("_EdgeExtensionScale", extension);
                filter.SetFloat("_EdgeSampleRadius", .2f);
                filter.SetFloat("_CaptureEdgeFeatherPixels", 0);
                filter.SetFloat("_CornerRadiusPixels", 0);
                Graphics.Blit(source, down, filter, 0);
                Graphics.Blit(down, edge, filter, 4);
                Graphics.Blit(edge, smoothEdge, filter, 5);
                filter.SetTexture("_EdgeColorTex", smoothEdge);
                Graphics.Blit(down, padded, filter, 3);
                Graphics.Blit(padded, horizontal, filter, 1);
                Graphics.Blit(horizontal, output, filter, 2);
            }
            finally
            {
                RenderTexture.active = prevActive;
                filter.SetTexture("_EdgeColorTex", null);
                RenderTexture.ReleaseTemporary(down); RenderTexture.ReleaseTemporary(padded);
                RenderTexture.ReleaseTemporary(horizontal);
                RenderTexture.ReleaseTemporary(edge); RenderTexture.ReleaseTemporary(smoothEdge);
            }
        }

        static RenderTexture Temporary(RenderTextureDescriptor descriptor, TextureWrapMode wrapU = TextureWrapMode.Clamp)
        {
            var texture = RenderTexture.GetTemporary(descriptor);
            texture.filterMode = FilterMode.Bilinear;
            texture.wrapModeU = wrapU;
            texture.wrapModeV = TextureWrapMode.Clamp;
            return texture;
        }
    }
}
