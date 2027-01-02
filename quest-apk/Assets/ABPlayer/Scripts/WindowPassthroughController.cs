using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using static ABPlayer.CatalogWidgets;

namespace ABPlayer
{
    /// <summary>
    /// Manages a world-space anchored spatial passthrough cutout window in virtual environments.
    /// Punches a clean anti-aliased rounded alpha=0 &amp; RGB=0 hole in the Unity eye buffer using
    /// WindowPassthroughCutout.shader while keeping Quest OVRPassthroughLayer (or PICO SeeThrough)
    /// enabled underneath, supports controller-ray and PICO eye-hand / hand-ray drag redraw with
    /// live aim reticle and centered floating HUD guidance, respects hand lock, and remembers
    /// placement across sessions.
    /// </summary>
    [DefaultExecutionOrder(-50)]
    public sealed class WindowPassthroughController : MonoBehaviour
    {
        const string EnabledPrefsKey = "ABPlayer.WindowPassthrough.Enabled";
        const string PosePrefsKey = "ABPlayer.WindowPassthrough.Pose";
        const string ShaderResourcePath = "Shaders/WindowPassthroughCutout";

        // Dedicated unused OVROverlay capture layer (OverlayCaptureLayers uses <=24, PlaybackLoadingHud uses 25).
        const int PromptCaptureLayer = 26;
        const float PromptWidth = 680f;
        const float PromptHeight = 64f;
        const float RedrawIdleTimeoutSeconds = 18f;
        const float HandQuickTapMaxSeconds = 0.32f;
        const float HandQuickTapMaxSpanMeters = 0.055f;

        static readonly int AspectId = Shader.PropertyToID("_Aspect");
        static readonly int CornerRadiusId = Shader.PropertyToID("_CornerRadius");
        static readonly int CutoutAlphaId = Shader.PropertyToID("_CutoutAlpha");
        static readonly int RimColorId = Shader.PropertyToID("_RimColor");
        static readonly int RimWidthId = Shader.PropertyToID("_RimWidth");

        static readonly Color CommittedRimColor = new Color(0.86f, 0.94f, 1.00f, 0.36f);
        static readonly Color RedrawRimColor = new Color(0.42f, 0.90f, 1.00f, 0.92f);
        static readonly Color PromptBgColor = new Color(0.06f, 0.09f, 0.13f, 0.90f);
        static readonly Color PromptWarnBgColor = new Color(0.24f, 0.10f, 0.08f, 0.92f);
        static readonly Color PromptDotColor = new Color(0.38f, 0.90f, 1.00f, 0.96f);
        static readonly Color PromptWarnDotColor = new Color(1.00f, 0.62f, 0.36f, 0.98f);

        enum RedrawSourceKind
        {
            None = 0,
            LeftController = 1,
            RightController = 2,
            LeftHandOrGaze = 3,
            RightHandOrGaze = 4
        }

        static WindowPassthroughController instance;
        public static WindowPassthroughController Instance => instance;

        public static bool IsWindowVisible => instance != null && instance.state.IsEffectivelyVisible;
        public static bool IsRedrawing => instance != null && instance.state.IsRedrawing;
        public static bool IsInputCaptured => instance != null && instance.state.IsInputCaptured(Time.frameCount);
        public static bool IsUserEnabled => instance != null && instance.state.UserEnabled;
        public static event Action StateChanged;

        readonly WindowPassthroughState state = new WindowPassthroughState();
        GameObject cutoutQuad;
        MeshRenderer cutoutRenderer;
        Material cutoutMaterial;
        MaterialPropertyBlock props;
        MyVulkanSurfacePlugin player;

        bool loadedPrefs;
        bool redrawDragging;
        bool hasValidControllerDrag;
        bool waitForInitialTriggerRelease;
        RedrawSourceKind redrawSource;
        Vector3 dragOrigin;
        Vector3 dragStartDir;
        float dragDistance = WindowPassthroughRules.DefaultDistanceMeters;
        float redrawEnteredAt;
        float dragStartedAt;
        float maxDragSpanMeters;
        bool lastVisibleState;

        GameObject promptRoot;
        RectTransform promptCanvasRect;
        Image promptBgImage;
        Image promptDotImage;
        TMP_Text promptLabelText;
        string lastPromptText = "";
        bool lastPromptWarn;
        bool promptWasVisible;
        string promptToastText = "";
        float promptToastUntil;
        bool promptToastIsWarn;

        public WindowPassthroughState State => state;

        public static WindowPassthroughController EnsureCreated(Transform parent = null)
        {
            if (instance) return instance;
            instance = FindFirstObjectByType<WindowPassthroughController>(FindObjectsInactive.Include);
            if (instance)
            {
                instance.EnsureInitialized();
                return instance;
            }
            var host = new GameObject("ABPlayer Window Passthrough");
            if (parent) host.transform.SetParent(parent, false);
            instance = host.AddComponent<WindowPassthroughController>();
            instance.EnsureInitialized();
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
            EnsureInitialized();
        }

        void EnsureInitialized()
        {
            if (!player) player = FindFirstObjectByType<MyVulkanSurfacePlugin>(FindObjectsInactive.Include);
            if (!loadedPrefs) LoadSavedState();
            EnsureCutoutQuad();
            SyncEnvironmentContext();
            ApplyQuadVisuals();
        }

        void LoadSavedState()
        {
            loadedPrefs = true;
            bool savedEnabled = PlayerPrefs.GetInt(EnabledPrefsKey, 0) == 1;
            string poseJson = PlayerPrefs.GetString(PosePrefsKey, "");
            if (!string.IsNullOrEmpty(poseJson) && WindowPassthroughRules.TryDeserializePose(poseJson, out WindowPassthroughPose pose))
                state.SetCommittedPose(pose);
            state.SetUserEnabled(savedEnabled);
        }

        void SaveState()
        {
            if (!CanPersistPrefs()) return;
            PlayerPrefs.SetInt(EnabledPrefsKey, state.UserEnabled ? 1 : 0);
            if (state.HasCommittedPose)
                PlayerPrefs.SetString(PosePrefsKey, WindowPassthroughRules.SerializePose(state.CommittedPose));
        }

        static bool CanPersistPrefs()
        {
            try
            {
                if (PlayerApp.GetNetworkManager()?.Connections.IsPreview == true)
                    return false;
            }
            catch { }
            return true;
        }

        void EnsureCutoutQuad()
        {
            if (cutoutQuad) return;
            var shader = Resources.Load<Shader>(ShaderResourcePath);
            if (!shader)
            {
                Debug.LogWarning("[WindowPassthroughController] Missing shader Resources/" + ShaderResourcePath);
                return;
            }

            cutoutQuad = GameObject.CreatePrimitive(PrimitiveType.Quad);
            cutoutQuad.name = "ABPlayer Window Passthrough Cutout";
            // Keep unparented in world/tracking space so the window stays anchored and NEVER follows head rotation.
            var col = cutoutQuad.GetComponent<Collider>();
            if (col) Destroy(col);

            cutoutMaterial = new Material(shader) { hideFlags = HideFlags.DontSave };
            cutoutRenderer = cutoutQuad.GetComponent<MeshRenderer>();
            cutoutRenderer.sharedMaterial = cutoutMaterial;
            cutoutRenderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            cutoutRenderer.receiveShadows = false;
            cutoutRenderer.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
            cutoutRenderer.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
            props = new MaterialPropertyBlock();
            cutoutQuad.SetActive(false);
        }

        public bool ToggleWindow(out string feedback)
        {
            EnsureInitialized();
            if (PlaybackControlsController.IsViewingInputLocked)
            {
                PlaybackControlsController.Instance?.NotifyLockedInputBlocked();
                feedback = "已锁定误触，无法切换透视窗";
                ShowPromptToast(feedback, 2.2f, warn: true);
                return false;
            }

            SyncEnvironmentContext();
            bool nextEnabled = state.Toggle(out bool cancelledRedraw);
            if (cancelledRedraw)
            {
                FinishRedrawExit(waitBackRelease: false, waitTriggerRelease: false, notifyCancelFeedback: false);
            }
            if (nextEnabled && !state.HasCommittedPose)
            {
                GetHeadPose(out Vector3 headPos, out Vector3 headFwd);
                var defaultPose = WindowPassthroughRules.ComputeDefaultPlacement(
                    ToSpatial(headPos), ToSpatial(headFwd), WindowPassthroughRules.DefaultDistanceMeters);
                state.SetCommittedPose(defaultPose);
            }

            SaveState();
            ApplyQuadVisuals();
            StateChanged?.Invoke();

            if (!nextEnabled)
            {
                feedback = "已关闭透视窗";
                ShowPromptToast(feedback, 1.6f, warn: false);
            }
            else if (state.IsInFullPassthroughEnv)
            {
                feedback = "透视窗已开启（切入虚拟环境后显示）";
                ShowPromptToast("当前为全透视环境 · 切入虚拟环境后将显示透视窗", 2.8f, warn: true);
            }
            else if (state.IsSuppressedByPanoOrChroma)
            {
                feedback = "透视窗已开启（退出全景/抠像后自动显示）";
                ShowPromptToast(feedback, 2.6f, warn: true);
            }
            else
            {
                feedback = "已开启透视窗（点环境面板「重绘窗」可框选位置与大小）";
                ShowPromptToast(feedback, 2.8f, warn: false);
            }
            return true;
        }

        public static bool HasTrackedControllerForRedraw =>
            IsControllerTrackedNow(left: false) || IsControllerTrackedNow(left: true);

        public static bool HasTrackedHandOrGazeForRedraw =>
            IsHandOrGazeTrackedNow(left: false, out _) ||
            IsHandOrGazeTrackedNow(left: true, out _) ||
            TryGetStandalonePicoEyeGazeRay(out _, out _);

        public static bool HasTrackedInputForRedraw =>
            HasTrackedControllerForRedraw || HasTrackedHandOrGazeForRedraw;

        public bool BeginRedraw(out string feedback)
        {
            EnsureInitialized();
            if (PlaybackControlsController.IsViewingInputLocked)
            {
                PlaybackControlsController.Instance?.NotifyLockedInputBlocked();
                feedback = "已锁定误触，无法重绘透视窗";
                ShowPromptToast(feedback, 2.4f, warn: true);
                return false;
            }

            SyncEnvironmentContext();
            if (state.IsInFullPassthroughEnv)
            {
                feedback = "当前已在全透视环境中，请先切入虚拟环境再框选透视窗";
                ShowPromptToast(feedback, 3.0f, warn: true);
                return false;
            }
            if (state.IsSuppressedByPanoOrChroma)
            {
                feedback = LoungeMusicStage.OwnsEnvironment
                    ? "独立音乐舞台模式下暂不可重绘透视窗"
                    : "全景或抠像模式下暂不可重绘透视窗";
                ShowPromptToast(feedback, 2.6f, warn: true);
                return false;
            }
            if (!HasTrackedInputForRedraw)
            {
                feedback = "请先唤醒手柄或伸出手部以框选透视窗";
                ShowPromptToast(feedback, 2.6f, warn: true);
                return false;
            }

            if (!state.BeginRedraw())
            {
                feedback = "无法启动透视窗重绘";
                ShowPromptToast(feedback, 2.4f, warn: true);
                return false;
            }

            redrawDragging = false;
            hasValidControllerDrag = false;
            waitForInitialTriggerRelease = IsAnyRedrawPressHeld();
            redrawSource = RedrawSourceKind.None;
            redrawEnteredAt = Time.unscaledTime;
            dragStartedAt = 0f;
            maxDragSpanMeters = 0f;
            dragDistance = state.HasCommittedPose ? state.CommittedPose.DistanceMeters : WindowPassthroughRules.DefaultDistanceMeters;
            promptToastUntil = 0f;
            promptToastText = "";
            state.MarkInputCooldown(waitBackRelease: false, waitTriggerRelease: false, currentFrame: Time.frameCount);
            ApplyQuadVisuals();
            UpdatePromptHud();
            StateChanged?.Invoke();
            feedback = BuildIdleRedrawPrompt();
            return true;
        }

        public bool CancelRedraw(bool notifyFeedback = false, bool waitBackRelease = false, bool waitTriggerRelease = false)
        {
            if (!state.IsRedrawing) return false;
            FinishRedrawExit(waitBackRelease, waitTriggerRelease, notifyFeedback);
            return true;
        }

        void FinishRedrawExit(bool waitBackRelease, bool waitTriggerRelease, bool notifyCancelFeedback)
        {
            redrawDragging = false;
            hasValidControllerDrag = false;
            waitForInitialTriggerRelease = false;
            redrawSource = RedrawSourceKind.None;
            state.CancelRedraw();
            bool liveBack = waitBackRelease || IsBackButtonHeld();
            bool liveTrigger = waitTriggerRelease || IsAnyRedrawPressHeld();
            state.MarkInputCooldown(liveBack, liveTrigger, Time.frameCount);
            ApplyQuadVisuals();
            StateChanged?.Invoke();
            if (notifyCancelFeedback)
            {
                ShowFeedback("已取消重绘透视窗");
                ShowPromptToast("已取消重绘透视窗", 1.7f, warn: false);
            }
            UpdatePromptHud();
        }

        void Update()
        {
            if (!player) player = FindFirstObjectByType<MyVulkanSurfacePlugin>(FindObjectsInactive.Include);
            bool backHeld = IsBackButtonHeld();
            bool anyPressHeld = IsAnyRedrawPressHeld();
            state.UpdateInputCooldown(backHeld, anyPressHeld, Time.frameCount);

            bool wasVisible = state.IsEffectivelyVisible;
            SyncEnvironmentContext();

            if (state.IsRedrawing)
            {
                if (PlaybackControlsController.IsViewingInputLocked)
                {
                    FinishRedrawExit(backHeld, anyPressHeld, notifyCancelFeedback: false);
                }
                else
                {
                    TickRedrawInput();
                }
            }

            ApplyQuadVisuals();
            UpdatePromptHud();
            bool nowVisible = state.IsEffectivelyVisible;
            if (nowVisible != wasVisible || nowVisible != lastVisibleState)
            {
                lastVisibleState = nowVisible;
                StateChanged?.Invoke();
            }
        }

        void SyncEnvironmentContext()
        {
            var envMgr = VirtualEnvironmentManager.Instance;
            var targetDesc = envMgr ? envMgr.TargetDescriptor : null;
            bool inVirtual = VirtualEnvironmentManager.IsVirtualEnvironmentSelected ||
                (targetDesc != null && !targetDesc.isPassthrough);
            bool inFullPassthroughEnv = !inVirtual;
            bool inPanoOrChroma = (player != null && (player.IsPanoMode.Value || player.IsPortraitPassthroughActive)) ||
                LoungeMusicStage.OwnsEnvironment;
            bool wasRedrawing = state.IsRedrawing;
            bool cancelled = state.SetEnvironmentContext(inFullPassthroughEnv, inPanoOrChroma);
            if (cancelled || (wasRedrawing && !state.IsRedrawing))
            {
                FinishRedrawExit(waitBackRelease: false, waitTriggerRelease: false, notifyCancelFeedback: false);
            }
        }

        void TickRedrawInput()
        {
            state.MarkInputCooldown(waitBackRelease: false, waitTriggerRelease: false, currentFrame: Time.frameCount);

            if (IsCancelPressed())
            {
                Haptics.Tick();
                FinishRedrawExit(waitBackRelease: true, waitTriggerRelease: false, notifyCancelFeedback: true);
                return;
            }

            bool rightCtrlDown = IsTriggerHeld(left: false);
            bool leftCtrlDown = IsTriggerHeld(left: true);
            bool rightHandDown = IsHandOrGazePinchHeld(left: false);
            bool leftHandDown = IsHandOrGazePinchHeld(left: true);
            bool anyDown = rightCtrlDown || leftCtrlDown || rightHandDown || leftHandDown;
            bool anyTracked = HasTrackedInputForRedraw;

            if (waitForInitialTriggerRelease)
            {
                if (!anyDown) waitForInitialTriggerRelease = false;
                if (!anyTracked &&
                    state.StepRedrawDrag(false, triggerHeld: false, hasValidRay: false, Time.unscaledDeltaTime) == WindowRedrawDragAction.CancelTrackingLost)
                {
                    FinishRedrawExit(waitBackRelease: false, waitTriggerRelease: false, notifyCancelFeedback: true);
                }
                return;
            }

            if (!redrawDragging)
            {
                if (Time.unscaledTime - redrawEnteredAt > RedrawIdleTimeoutSeconds)
                {
                    FinishRedrawExit(waitBackRelease: false, waitTriggerRelease: false, notifyCancelFeedback: true);
                    return;
                }

                if (anyDown)
                {
                    RedrawSourceKind candidate = rightCtrlDown ? RedrawSourceKind.RightController
                        : leftCtrlDown ? RedrawSourceKind.LeftController
                        : rightHandDown ? RedrawSourceKind.RightHandOrGaze
                        : RedrawSourceKind.LeftHandOrGaze;

                    bool tracked = IsSourceTracked(candidate);
                    Vector3 origin = Vector3.zero;
                    Vector3 dir = Vector3.zero;
                    bool hasRay = tracked && TryGetSourceRay(candidate, out origin, out dir);
                    var startAction = state.StepRedrawDrag(tracked || anyTracked, triggerHeld: tracked, hasRay, Time.unscaledDeltaTime);
                    if (startAction == WindowRedrawDragAction.Continue && hasRay)
                    {
                        redrawSource = candidate;
                        redrawDragging = true;
                        hasValidControllerDrag = true;
                        dragStartedAt = Time.unscaledTime;
                        maxDragSpanMeters = 0f;
                        dragOrigin = origin;
                        dragStartDir = dir;
                        var preview = WindowPassthroughRules.ComputeTwoRayPlanePlacement(
                            ToSpatial(dragOrigin), ToSpatial(dragStartDir), ToSpatial(origin), ToSpatial(dir), dragDistance);
                        state.UpdateRedraw(preview);
                        Haptics.Tick();
                    }
                    else if (startAction == WindowRedrawDragAction.CancelTrackingLost)
                    {
                        FinishRedrawExit(waitBackRelease: false, waitTriggerRelease: false, notifyCancelFeedback: true);
                    }
                }
                else if (state.StepRedrawDrag(anyTracked, triggerHeld: false, hasValidRay: false, Time.unscaledDeltaTime) == WindowRedrawDragAction.CancelTrackingLost)
                {
                    FinishRedrawExit(waitBackRelease: false, waitTriggerRelease: false, notifyCancelFeedback: true);
                }
                return;
            }

            if (IsHandSource(redrawSource))
            {
                bool otherPinched = redrawSource == RedrawSourceKind.RightHandOrGaze ? leftHandDown : rightHandDown;
                if (otherPinched)
                {
                    Haptics.Tick();
                    FinishRedrawExit(waitBackRelease: false, waitTriggerRelease: true, notifyCancelFeedback: true);
                    return;
                }
            }

            bool activeHeld = IsSourceHeld(redrawSource);
            bool activeTracked = IsSourceTracked(redrawSource);
            Vector3 curOrigin = Vector3.zero;
            Vector3 curDir = Vector3.zero;
            bool activeHasRay = activeTracked && TryGetSourceRay(redrawSource, out curOrigin, out curDir);

            var action = state.StepRedrawDrag(activeTracked, activeHeld, activeHasRay, Time.unscaledDeltaTime);
            switch (action)
            {
                case WindowRedrawDragAction.Continue:
                    if (activeHasRay)
                    {
                        float rawSpan = MeasurePlanarDragSpanMeters(dragOrigin, dragStartDir, curOrigin, curDir, dragDistance);
                        if (rawSpan > maxDragSpanMeters) maxDragSpanMeters = rawSpan;
                        var preview = WindowPassthroughRules.ComputeTwoRayPlanePlacement(
                            ToSpatial(dragOrigin), ToSpatial(dragStartDir), ToSpatial(curOrigin), ToSpatial(curDir), dragDistance);
                        state.UpdateRedraw(preview);
                        hasValidControllerDrag = true;
                    }
                    break;

                case WindowRedrawDragAction.FreezePreview:
                    // Retain last valid preview pose while tracking is momentarily lost.
                    break;

                case WindowRedrawDragAction.Commit:
                {
                    bool quickTapCancel = IsHandSource(redrawSource) &&
                        (Time.unscaledTime - dragStartedAt) < HandQuickTapMaxSeconds &&
                        maxDragSpanMeters < HandQuickTapMaxSpanMeters;

                    redrawDragging = false;
                    hasValidControllerDrag = false;
                    waitForInitialTriggerRelease = false;
                    redrawSource = RedrawSourceKind.None;

                    if (quickTapCancel)
                    {
                        Haptics.Tick();
                        FinishRedrawExit(waitBackRelease: false, waitTriggerRelease: anyDown, notifyCancelFeedback: true);
                        break;
                    }

                    state.MarkInputCooldown(waitBackRelease: IsBackButtonHeld(), waitTriggerRelease: anyDown, currentFrame: Time.frameCount);
                    if (state.CommitRedraw())
                    {
                        SaveState();
                        Haptics.Confirm();
                        ShowFeedback("透视窗位置已更新");
                        ShowPromptToast("透视窗位置与大小已更新", 1.8f, warn: false);
                        StateChanged?.Invoke();
                    }
                    else
                    {
                        FinishRedrawExit(waitBackRelease: false, waitTriggerRelease: false, notifyCancelFeedback: true);
                    }
                    break;
                }

                case WindowRedrawDragAction.CancelTrackingLost:
                    FinishRedrawExit(waitBackRelease: false, waitTriggerRelease: false, notifyCancelFeedback: true);
                    break;
            }
        }

        static float MeasurePlanarDragSpanMeters(Vector3 originA, Vector3 dirA, Vector3 originB, Vector3 dirB, float dist)
        {
            Vector3 normal = dirA.sqrMagnitude > 1e-6f ? dirA.normalized : Vector3.forward;
            Vector3 pA = originA + normal * dist;
            Vector3 safeDirB = dirB.sqrMagnitude > 1e-6f ? dirB.normalized : normal;
            float denom = Vector3.Dot(safeDirB, normal);
            Vector3 pB;
            if (denom > 0.15f)
            {
                float t = Vector3.Dot(pA - originB, normal) / denom;
                pB = (t > 0.15f && t < 12f) ? (originB + safeDirB * t)
                    : ((originB + safeDirB * dist) - normal * Vector3.Dot((originB + safeDirB * dist) - pA, normal));
            }
            else
            {
                Vector3 rawB = originB + safeDirB * dist;
                pB = rawB - normal * Vector3.Dot(rawB - pA, normal);
            }
            return Vector3.Distance(pA, pB);
        }

        void ApplyQuadVisuals()
        {
            if (!cutoutQuad || !cutoutRenderer) return;

            // While waiting for Corner 1 press during active redraw, hide the old static box and show a live
            // glowing cyan target reticle at the user's controller ray or eye-gaze aim point.
            if (!state.IsSuppressed && state.IsRedrawing && !state.HasPreviewPose)
            {
                if (TryGetBestAimRay(out Vector3 aimOrigin, out Vector3 aimDir))
                {
                    if (!cutoutQuad.activeSelf) cutoutQuad.SetActive(true);
                    Vector3 fwdAim = aimDir.sqrMagnitude > 1e-6f ? aimDir.normalized : Vector3.forward;
                    cutoutQuad.transform.SetPositionAndRotation(
                        aimOrigin + fwdAim * dragDistance,
                        Quaternion.LookRotation(fwdAim, Vector3.up));
                    float pulse = 0.095f + 0.012f * (0.5f + 0.5f * Mathf.Sin(Time.unscaledTime * 5.2f));
                    cutoutQuad.transform.localScale = new Vector3(pulse, pulse, 1f);
                    if (props == null) props = new MaterialPropertyBlock();
                    props.SetFloat(AspectId, 1f);
                    props.SetFloat(CornerRadiusId, 0.24f);
                    props.SetFloat(CutoutAlphaId, 0.32f);
                    props.SetColor(RimColorId, RedrawRimColor);
                    props.SetFloat(RimWidthId, 0.038f);
                    cutoutRenderer.SetPropertyBlock(props);
                    return;
                }
                if (cutoutQuad.activeSelf) cutoutQuad.SetActive(false);
                return;
            }

            bool visible = state.IsEffectivelyVisible;
            if (cutoutQuad.activeSelf != visible)
                cutoutQuad.SetActive(visible);
            if (!visible) return;

            WindowPassthroughPose pose = state.ActivePose;
            if (!pose.IsValid)
            {
                cutoutQuad.SetActive(false);
                return;
            }

            Vector3 fwd = new Vector3(pose.Forward.X, pose.Forward.Y, pose.Forward.Z);
            if (fwd.sqrMagnitude < 1e-6f) fwd = Vector3.forward;
            fwd.Normalize();

            // World-anchored quad facing back toward the user (-fwd) with strict horizon alignment (zero roll).
            Quaternion rot = Quaternion.LookRotation(fwd, Vector3.up);
            cutoutQuad.transform.SetPositionAndRotation(
                new Vector3(pose.Position.X, pose.Position.Y, pose.Position.Z),
                rot);
            cutoutQuad.transform.localScale = new Vector3(pose.WidthMeters, pose.HeightMeters, 1f);

            if (props == null) props = new MaterialPropertyBlock();
            float aspect = pose.HeightMeters > 0.001f ? pose.WidthMeters / pose.HeightMeters : 1.45f;
            props.SetFloat(AspectId, Mathf.Clamp(aspect, 0.25f, 4.0f));
            props.SetFloat(CornerRadiusId, 0.06f);
            props.SetFloat(CutoutAlphaId, 1f);
            props.SetColor(RimColorId, state.IsRedrawing ? RedrawRimColor : CommittedRimColor);
            props.SetFloat(RimWidthId, state.IsRedrawing ? 0.018f : 0.011f);
            cutoutRenderer.SetPropertyBlock(props);
        }

        static bool IsCancelPressed()
        {
            try
            {
                if (OVRInput.GetDown(OVRInput.Button.Two, OVRInput.Controller.Touch) ||
                    OVRInput.GetDown(OVRInput.Button.Four, OVRInput.Controller.Touch))
                    return true;
            }
            catch { }
            return false;
        }

        static bool IsBackButtonHeld()
        {
            try
            {
                if (OVRInput.Get(OVRInput.Button.Two, OVRInput.Controller.Touch) ||
                    OVRInput.Get(OVRInput.Button.Four, OVRInput.Controller.Touch))
                    return true;
            }
            catch { }
            try
            {
                var common = ABPlayer.Interaction.CommonData.Instance;
                if (common != null)
                {
                    if (common.rightController != null && common.rightController.isActiveAndEnabled && common.rightController.IsConnected &&
                        common.rightController.IsButtonUsageAnyActive(Oculus.Interaction.Input.ControllerButtonUsage.SecondaryButton))
                        return true;
                    if (common.leftController != null && common.leftController.isActiveAndEnabled && common.leftController.IsConnected &&
                        common.leftController.IsButtonUsageAnyActive(Oculus.Interaction.Input.ControllerButtonUsage.SecondaryButton))
                        return true;
                }
            }
            catch { }
            return false;
        }

        static bool IsTriggerHeld(bool left)
        {
            try
            {
                var ctrl = left ? OVRInput.Controller.LTouch : OVRInput.Controller.RTouch;
                if (OVRInput.Get(OVRInput.Axis1D.PrimaryIndexTrigger, ctrl) > 0.55f)
                    return true;
            }
            catch { }
            try
            {
                var common = ABPlayer.Interaction.CommonData.Instance;
                var handCtrl = left ? common?.leftController : common?.rightController;
                if (handCtrl && handCtrl.isActiveAndEnabled && handCtrl.IsConnected &&
                    handCtrl.IsButtonUsageAnyActive(Oculus.Interaction.Input.ControllerButtonUsage.TriggerButton))
                    return true;
            }
            catch { }
            return false;
        }

        static bool IsControllerTrackedNow(bool left)
        {
            var common = ABPlayer.Interaction.CommonData.Instance;
            if (common != null)
            {
                var ctrl = left ? common.leftController : common.rightController;
                if (ctrl != null && (!ctrl.isActiveAndEnabled || !ctrl.IsConnected || !ctrl.IsPoseValid || !ctrl.IsPointerPoseValid))
                    return false;
            }
            return IsOvrControllerTrackedIfPresent(left);
        }

        static bool IsHandSource(RedrawSourceKind kind) =>
            kind == RedrawSourceKind.LeftHandOrGaze || kind == RedrawSourceKind.RightHandOrGaze;

        static bool IsAnyRedrawPressHeld() =>
            IsTriggerHeld(left: false) || IsTriggerHeld(left: true) ||
            IsHandOrGazePinchHeld(left: false) || IsHandOrGazePinchHeld(left: true);

        static bool IsSourceTracked(RedrawSourceKind kind) => kind switch
        {
            RedrawSourceKind.LeftController => IsControllerTrackedNow(left: true),
            RedrawSourceKind.RightController => IsControllerTrackedNow(left: false),
            RedrawSourceKind.LeftHandOrGaze => IsHandOrGazeTrackedNow(left: true, out _),
            RedrawSourceKind.RightHandOrGaze => IsHandOrGazeTrackedNow(left: false, out _),
            _ => false
        };

        static bool IsSourceHeld(RedrawSourceKind kind) => kind switch
        {
            RedrawSourceKind.LeftController => IsTriggerHeld(left: true),
            RedrawSourceKind.RightController => IsTriggerHeld(left: false),
            RedrawSourceKind.LeftHandOrGaze => IsHandOrGazePinchHeld(left: true),
            RedrawSourceKind.RightHandOrGaze => IsHandOrGazePinchHeld(left: false),
            _ => false
        };

        static bool TryGetSourceRay(RedrawSourceKind kind, out Vector3 origin, out Vector3 dir)
        {
            switch (kind)
            {
                case RedrawSourceKind.LeftController:
                    return TryGetTrackedControllerRay(left: true, out origin, out dir);
                case RedrawSourceKind.RightController:
                    return TryGetTrackedControllerRay(left: false, out origin, out dir);
                case RedrawSourceKind.LeftHandOrGaze:
                    return TryGetTrackedHandOrGazeRay(left: true, out origin, out dir);
                case RedrawSourceKind.RightHandOrGaze:
                    return TryGetTrackedHandOrGazeRay(left: false, out origin, out dir);
                default:
                    origin = Vector3.zero;
                    dir = Vector3.zero;
                    return false;
            }
        }

        static bool TryGetBestAimRay(out Vector3 origin, out Vector3 dir)
        {
            if (IsControllerTrackedNow(left: false) && TryGetTrackedControllerRay(left: false, out origin, out dir))
                return true;
            if (IsControllerTrackedNow(left: true) && TryGetTrackedControllerRay(left: true, out origin, out dir))
                return true;
            if (IsHandOrGazeTrackedNow(left: false, out _) && TryGetTrackedHandOrGazeRay(left: false, out origin, out dir))
                return true;
            if (IsHandOrGazeTrackedNow(left: true, out _) && TryGetTrackedHandOrGazeRay(left: true, out origin, out dir))
                return true;
            if (TryGetStandalonePicoEyeGazeRay(out origin, out dir))
                return true;
            origin = Vector3.zero;
            dir = Vector3.zero;
            return false;
        }

        static bool TryGetStandalonePicoEyeGazeRay(out Vector3 origin, out Vector3 dir)
        {
            origin = Vector3.zero;
            dir = Vector3.zero;
#if ABPLAYER_PICO
            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            if (!rig || !rig.centerEyeAnchor) return false;
            Quaternion worldGaze = Quaternion.identity;
            bool ok = (rig.rightPinch && rig.rightPinch.TryEyeRotation(out worldGaze)) ||
                      (rig.leftPinch && rig.leftPinch.TryEyeRotation(out worldGaze));
            if (!ok) return false;
            Vector3 fwd = worldGaze * Vector3.forward;
            if (fwd.sqrMagnitude <= 1e-6f) return false;
            origin = rig.centerEyeAnchor.position;
            dir = fwd.normalized;
            return true;
#else
            return false;
#endif
        }

        static bool IsHandOrGazeTrackedNow(bool left, out bool gazeTracked)
        {
            gazeTracked = false;
#if ABPLAYER_PICO
            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            var pinch = rig ? (left ? rig.leftPinch : rig.rightPinch) : null;
            if (pinch && pinch.isActiveAndEnabled && pinch.Active)
            {
                gazeTracked = pinch.GazeTracked;
                return true;
            }
            return false;
#else
            var common = ABPlayer.Interaction.CommonData.Instance;
            var hand = left ? common?.leftHand : common?.rightHand;
            return hand != null && hand.isActiveAndEnabled && hand.IsConnected && hand.GetPointerPose(out _);
#endif
        }

        static bool IsHandOrGazePinchHeld(bool left)
        {
#if ABPLAYER_PICO
            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            var pinch = rig ? (left ? rig.leftPinch : rig.rightPinch) : null;
            return pinch && pinch.isActiveAndEnabled && pinch.Active && pinch.Pressed;
#else
            var common = ABPlayer.Interaction.CommonData.Instance;
            var hand = left ? common?.leftHand : common?.rightHand;
            return hand != null && hand.isActiveAndEnabled && hand.IsConnected &&
                hand.GetFingerIsPinching(Oculus.Interaction.Input.HandFinger.Index);
#endif
        }

        static bool TryGetTrackedHandOrGazeRay(bool left, out Vector3 origin, out Vector3 dir)
        {
            origin = Vector3.zero;
            dir = Vector3.zero;
#if ABPLAYER_PICO
            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            var pinch = rig ? (left ? rig.leftPinch : rig.rightPinch) : null;
            if (pinch && pinch.isActiveAndEnabled && pinch.Active)
            {
                Vector3 fwd = pinch.transform.forward;
                if (fwd.sqrMagnitude > 1e-6f)
                {
                    origin = pinch.transform.position;
                    dir = fwd.normalized;
                    return true;
                }
            }
            return false;
#else
            var common = ABPlayer.Interaction.CommonData.Instance;
            var hand = left ? common?.leftHand : common?.rightHand;
            if (hand != null && hand.isActiveAndEnabled && hand.IsConnected && hand.GetPointerPose(out Pose pose))
            {
                Vector3 fwd = pose.rotation * Vector3.forward;
                if (fwd.sqrMagnitude > 1e-6f)
                {
                    origin = pose.position;
                    dir = fwd.normalized;
                    return true;
                }
            }
            return false;
#endif
        }

        static bool TryGetTrackedControllerRay(bool left, out Vector3 origin, out Vector3 dir)
        {
            origin = Vector3.zero;
            dir = Vector3.zero;
            if (!IsOvrControllerTrackedIfPresent(left))
                return false;
            var common = ABPlayer.Interaction.CommonData.Instance;
            if (common)
            {
                var ctrl = left ? common.leftController : common.rightController;
                bool ctrlTracked = ctrl != null && ctrl.isActiveAndEnabled && ctrl.IsConnected && ctrl.IsPoseValid && ctrl.IsPointerPoseValid;
                var interactor = left ? common.leftControllerRayInteractor : common.rightControllerRayInteractor;
                if ((ctrl == null || ctrlTracked) && interactor && interactor.isActiveAndEnabled && interactor.Ray.direction.sqrMagnitude > 1e-6f)
                {
                    origin = interactor.Ray.origin;
                    dir = interactor.Ray.direction.normalized;
                    return true;
                }
                if (ctrlTracked && ctrl.TryGetPointerPose(out Pose pointerPose))
                {
                    Vector3 fwd = pointerPose.rotation * Vector3.forward;
                    if (fwd.sqrMagnitude > 1e-6f)
                    {
                        origin = pointerPose.position;
                        dir = fwd.normalized;
                        return true;
                    }
                }
            }
#if !ABPLAYER_PICO
            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            if (rig)
            {
                Transform anchor = left ? rig.leftHandAnchor : rig.rightHandAnchor;
                if (anchor && anchor.gameObject.activeInHierarchy && anchor.forward.sqrMagnitude > 1e-6f)
                {
                    origin = anchor.position;
                    dir = anchor.forward.normalized;
                    return true;
                }
            }
#endif
            return false;
        }

        static bool IsOvrControllerTrackedIfPresent(bool left)
        {
            if (Application.platform != RuntimePlatform.Android && !OVRManager.isHmdPresent)
                return true;
            try
            {
                var mask = left ? OVRInput.Controller.LTouch : OVRInput.Controller.RTouch;
                if ((OVRInput.GetConnectedControllers() & mask) == 0) return false;
                return OVRInput.GetControllerPositionTracked(mask) &&
                       OVRInput.GetControllerOrientationTracked(mask) &&
                       OVRInput.GetControllerPositionValid(mask) &&
                       OVRInput.GetControllerOrientationValid(mask);
            }
            catch
            {
                return false;
            }
        }

        static void GetHeadPose(out Vector3 pos, out Vector3 fwd)
        {
            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            Transform head = rig && rig.centerEyeAnchor ? rig.centerEyeAnchor : (Camera.main ? Camera.main.transform : null);
            if (head)
            {
                pos = head.position;
                fwd = head.forward.sqrMagnitude > 1e-6f ? head.forward.normalized : Vector3.forward;
                return;
            }
            pos = new Vector3(0f, 1.55f, 0f);
            fwd = Vector3.forward;
        }

        static SpatialVec3 ToSpatial(Vector3 v) => new SpatialVec3(v.x, v.y, v.z);

        static string BuildIdleRedrawPrompt()
        {
            if (HasTrackedControllerForRedraw)
                return "重绘透视窗：手柄对准起点，按住扳机向对角拉框 · 按 B/Y 取消";
            if ((IsHandOrGazeTrackedNow(left: false, out bool rGaze) && rGaze) ||
                (IsHandOrGazeTrackedNow(left: true, out bool lGaze) && lGaze) ||
                TryGetStandalonePicoEyeGazeRay(out _, out _))
                return "重绘透视窗：注视起点捏合按住，移动手部向对角拉框 · 轻点取消";
            return "重绘透视窗：手势对准起点，捏合按住向对角拉框 · 轻点取消";
        }

        void ShowPromptToast(string message, float seconds = 2.2f, bool warn = false)
        {
            if (string.IsNullOrEmpty(message)) return;
            promptToastText = message;
            promptToastUntil = Time.unscaledTime + Mathf.Max(0.5f, seconds);
            promptToastIsWarn = warn;
            UpdatePromptHud();
        }

        void UpdatePromptHud()
        {
            string line = "";
            bool warn = false;
            if (state.IsRedrawing)
            {
                if (redrawDragging && state.HasPreviewPose)
                {
                    int wCm = Mathf.Max(1, Mathf.RoundToInt(state.PreviewPose.WidthMeters * 100f));
                    int hCm = Mathf.Max(1, Mathf.RoundToInt(state.PreviewPose.HeightMeters * 100f));
                    line = IsHandSource(redrawSource)
                        ? $"松开手部确认透视窗（{wCm} × {hCm} cm） · 另一手捏合取消"
                        : $"松开扳机确认透视窗（{wCm} × {hCm} cm） · 按 B/Y 取消";
                }
                else
                {
                    line = BuildIdleRedrawPrompt();
                }
            }
            else if (Time.unscaledTime < promptToastUntil && !string.IsNullOrEmpty(promptToastText))
            {
                line = promptToastText;
                warn = promptToastIsWarn;
            }

            if (string.IsNullOrEmpty(line))
            {
                promptWasVisible = false;
                if (promptRoot && promptRoot.activeSelf)
                    promptRoot.SetActive(false);
                return;
            }

            EnsurePromptHud();
            if (!promptRoot) return;

            if (warn != lastPromptWarn)
            {
                lastPromptWarn = warn;
                if (promptBgImage) promptBgImage.color = warn ? PromptWarnBgColor : PromptBgColor;
                if (promptDotImage) promptDotImage.color = warn ? PromptWarnDotColor : PromptDotColor;
            }
            if (!warn && promptDotImage)
            {
                float pulse = 0.50f + 0.50f * (0.5f + 0.5f * Mathf.Sin(Time.unscaledTime * 5.0f));
                Color c = PromptDotColor;
                c.a = pulse;
                promptDotImage.color = c;
            }
            if (!string.Equals(lastPromptText, line, StringComparison.Ordinal))
            {
                lastPromptText = line;
                if (promptLabelText) promptLabelText.text = line;
            }

            bool snapNow = !promptWasVisible || !promptRoot.activeSelf;
            promptWasVisible = true;
            if (!promptRoot.activeSelf) promptRoot.SetActive(true);
            PositionPromptHud(snapNow);
        }

        void EnsurePromptHud()
        {
            if (promptRoot) return;
            var style = CatalogAppearance.Active;

            promptRoot = new GameObject("WindowPassthroughPromptHud");
            promptRoot.layer = 0;
            var pano = PlayerApp.GetPanoModeController();
            Transform commonRoot = pano && pano.flatModeParentUI ? pano.flatModeParentUI.transform.parent : null;
            if (commonRoot) promptRoot.transform.SetParent(commonRoot, false);
            promptRoot.transform.localScale = Vector3.one;
            promptRoot.SetActive(false);

            promptCanvasRect = Rect(promptRoot.transform, "PromptCanvas");
            promptCanvasRect.sizeDelta = new Vector2(PromptWidth, PromptHeight);
            promptCanvasRect.localScale = Vector3.one * 0.001f;
            promptCanvasRect.localPosition = Vector3.zero;
            promptCanvasRect.localRotation = Quaternion.identity;

            var canvas = promptCanvasRect.gameObject.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 27;
            promptCanvasRect.gameObject.AddComponent<CanvasScaler>();

            var cg = promptCanvasRect.gameObject.AddComponent<CanvasGroup>();
            cg.blocksRaycasts = false;
            cg.interactable = false;
            cg.alpha = 1f;

            var overlay = promptCanvasRect.gameObject.AddComponent<PlayerOverlayCanvas>();
            overlay._overlayEnabled = true;
            overlay.releaseOnDisable = true;
            overlay.maxTextureSize = 1024;
            overlay.renderInterval = 1;
            overlay.layer = 5;
            overlay.captureLayerOverride = PromptCaptureLayer;
            overlay.SetFixedTextureBounds(new Vector2(PromptWidth, PromptHeight));
            overlay.SetComposition(OVROverlay.OverlayType.Underlay, -4);

            var bgRect = Rect(promptCanvasRect, "Background");
            Stretch(bgRect);
            if (style && style.Pill)
            {
                promptBgImage = RoundedSurface(bgRect, PromptBgColor, 30f, hit: false);
            }
            else
            {
                promptBgImage = bgRect.gameObject.AddComponent<Image>();
                promptBgImage.color = PromptBgColor;
                promptBgImage.raycastTarget = false;
            }

            var dotRect = Rect(promptCanvasRect, "StatusDot");
            dotRect.anchorMin = dotRect.anchorMax = dotRect.pivot = new Vector2(0f, 0.5f);
            dotRect.anchoredPosition = new Vector2(22f, 0f);
            dotRect.sizeDelta = new Vector2(10f, 10f);
            if (style && style.Pill)
            {
                promptDotImage = RoundedSurface(dotRect, PromptDotColor, 5f, hit: false);
            }
            else
            {
                promptDotImage = dotRect.gameObject.AddComponent<Image>();
                promptDotImage.color = PromptDotColor;
                promptDotImage.raycastTarget = false;
            }

            var textGo = Rect(promptCanvasRect, "Label");
            textGo.anchorMin = Vector2.zero;
            textGo.anchorMax = Vector2.one;
            textGo.offsetMin = new Vector2(40f, 6f);
            textGo.offsetMax = new Vector2(-20f, -6f);
            var tmp = textGo.gameObject.AddComponent<TextMeshProUGUI>();
            tmp.font = (style && style.textFont) ? style.textFont : TMP_Settings.defaultFontAsset;
            tmp.fontSize = 19f;
            tmp.color = Color.white;
            tmp.richText = false;
            tmp.raycastTarget = false;
            tmp.textWrappingMode = TextWrappingModes.NoWrap;
            tmp.overflowMode = SafeEllipsis(tmp.font);
            tmp.alignment = TextAlignmentOptions.Center;
            tmp.text = "";
            promptLabelText = tmp;
        }

        void PositionPromptHud(bool snap)
        {
            if (!promptRoot) return;
            var eye = ScreenCurvature.ResolveEyeTransform();
            if (!eye && Camera.main) eye = Camera.main.transform;
            if (!eye) return;

            Vector3 fwd = eye.forward.sqrMagnitude > 1e-6f ? eye.forward.normalized : Vector3.forward;
            Vector3 targetPos = eye.position + fwd * 1.55f + Vector3.up * 0.19f;
            Vector3 nextPos = snap
                ? targetPos
                : Vector3.Lerp(promptRoot.transform.position, targetPos, 1f - Mathf.Exp(-9f * Time.unscaledDeltaTime));
            Quaternion nextRot = PlaceOnStart.FacingRotation(eye, nextPos);
            promptRoot.transform.SetPositionAndRotation(nextPos, nextRot);
            promptRoot.transform.localScale = Vector3.one;
        }

        static void ShowFeedback(string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            var top = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
            top?.ShowFeedback(message, 2.4f, peekInImmersive: true);
        }

        void OnDestroy()
        {
            if (promptRoot) Destroy(promptRoot);
            if (cutoutQuad) Destroy(cutoutQuad);
            if (cutoutMaterial) Destroy(cutoutMaterial);
            if (instance == this) instance = null;
        }
    }
}
