using System;
using UnityEngine;

namespace ABPlayer
{
    /// <summary>
    /// Manages a world-space anchored spatial passthrough cutout window in virtual environments.
    /// Punches a clean anti-aliased rounded alpha=0 &amp; RGB=0 hole in the Unity eye buffer using
    /// WindowPassthroughCutout.shader while keeping Quest OVRPassthroughLayer (or PICO SeeThrough)
    /// enabled underneath, supports hand and controller drag redraw, respects hand lock,
    /// and remembers placement across sessions.
    /// </summary>
    [DefaultExecutionOrder(-50)]
    public sealed class WindowPassthroughController : MonoBehaviour
    {
        const string EnabledPrefsKey = "ABPlayer.WindowPassthrough.Enabled";
        const string PosePrefsKey = "ABPlayer.WindowPassthrough.Pose";
        const string ShaderResourcePath = "Shaders/WindowPassthroughCutout";

        static readonly int AspectId = Shader.PropertyToID("_Aspect");
        static readonly int CornerRadiusId = Shader.PropertyToID("_CornerRadius");
        static readonly int CutoutAlphaId = Shader.PropertyToID("_CutoutAlpha");
        static readonly int RimColorId = Shader.PropertyToID("_RimColor");
        static readonly int RimWidthId = Shader.PropertyToID("_RimWidth");

        static readonly Color CommittedRimColor = new Color(0.86f, 0.94f, 1.00f, 0.36f);
        static readonly Color RedrawRimColor = new Color(0.42f, 0.90f, 1.00f, 0.88f);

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
        bool waitForInitialRelease;
        bool dragLeft, dragWithHand;
        Ray dragStart;
        float redrawStartedAt;
        bool quickTap;
        float dragDistance = WindowPassthroughRules.DefaultDistanceMeters;
        bool lastVisibleState;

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
                feedback = "已关闭透视窗";
            else if (state.IsInFullPassthroughEnv)
                feedback = "透视窗已开启（切入虚拟环境后自动显示）";
            else if (state.IsSuppressedByPanoOrChroma)
                feedback = "透视窗已开启（退出全景/抠像后自动显示）";
            else
                feedback = "已开启透视窗（点环境面板「重绘窗」可框选位置与大小）";
            return true;
        }

        public static bool HasTrackedControllerForRedraw =>
            IsControllerTrackedNow(left: false) || IsControllerTrackedNow(left: true);

        public bool BeginRedraw(out string feedback)
        {
            EnsureInitialized();
            if (PlaybackControlsController.IsViewingInputLocked)
            {
                PlaybackControlsController.Instance?.NotifyLockedInputBlocked();
                feedback = "已锁定误触，无法重绘透视窗";
                return false;
            }

            SyncEnvironmentContext();
            if (state.IsInFullPassthroughEnv)
            {
                feedback = "当前已在全透视环境中，切入虚拟环境后可使用透视窗";
                return false;
            }
            if (state.IsSuppressedByPanoOrChroma)
            {
                feedback = LoungeMusicStage.OwnsEnvironment
                    ? "独立音乐舞台模式下暂不可重绘透视窗"
                    : "全景或抠像模式下暂不可重绘透视窗";
                return false;
            }
            bool hasHand = TryHandRay(false, out _, out _) || TryHandRay(true, out _, out _);
            if (!hasHand && !HasTrackedControllerForRedraw)
            {
                feedback = "请伸出手或唤醒手柄，再重绘透视窗";
                return false;
            }

            if (!state.BeginRedraw())
            {
                feedback = "无法启动透视窗重绘";
                return false;
            }

            waitForInitialRelease = AnyPressHeld();
            redrawStartedAt = Time.unscaledTime;
            dragDistance = state.HasCommittedPose ? state.CommittedPose.DistanceMeters : WindowPassthroughRules.DefaultDistanceMeters;
            state.MarkInputCooldown(waitBackRelease: false, waitTriggerRelease: false, currentFrame: Time.frameCount);
            ApplyQuadVisuals();
            StateChanged?.Invoke();
            feedback = hasHand ? "捏住向对角拉框，松开确认 · 轻捏取消" : "按住扳机拖动框选透视窗 · 按 B/Y 取消";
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
            state.CancelRedraw();
            bool liveBack = waitBackRelease || IsBackButtonHeld();
            bool liveTrigger = waitTriggerRelease || AnyPressHeld();
            state.MarkInputCooldown(liveBack, liveTrigger, Time.frameCount);
            ApplyQuadVisuals();
            StateChanged?.Invoke();
            if (notifyCancelFeedback)
                ShowFeedback("已取消重绘透视窗");
        }

        void Update()
        {
            if (!player) player = FindFirstObjectByType<MyVulkanSurfacePlugin>(FindObjectsInactive.Include);
            bool backHeld = IsBackButtonHeld();
            bool anyTriggerHeld = state.WaitForTriggerRelease && AnyPressHeld();
            state.UpdateInputCooldown(backHeld, anyTriggerHeld, Time.frameCount);

            bool wasVisible = state.IsEffectivelyVisible;
            SyncEnvironmentContext();

            if (state.IsRedrawing)
            {
                if (PlaybackControlsController.IsViewingInputLocked)
                {
                    FinishRedrawExit(backHeld, anyTriggerHeld, notifyCancelFeedback: false);
                }
                else
                {
                    TickRedrawInput();
                }
            }

            ApplyQuadVisuals();
            bool nowVisible = state.IsEffectivelyVisible;
            if (nowVisible != wasVisible || nowVisible != lastVisibleState)
            {
                lastVisibleState = nowVisible;
                StateChanged?.Invoke();
            }
        }

        void SyncEnvironmentContext()
        {
            var target = VirtualEnvironmentManager.Instance?.TargetDescriptor;
            bool inFullPassthroughEnv = !VirtualEnvironmentManager.IsVirtualEnvironmentSelected &&
                (!target || target.isPassthrough);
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

            bool rightHand = TryHandRay(false, out Ray rightRay, out bool rightPinch);
            bool leftHand = TryHandRay(true, out Ray leftRay, out bool leftPinch);
            bool rightTrigger = IsTriggerHeld(false);
            bool leftTrigger = IsTriggerHeld(true);
            bool anyDown = rightTrigger || leftTrigger || rightPinch || leftPinch;
            bool starting = !state.IsDragActive;
            if (starting && (waitForInitialRelease || !anyDown))
            {
                waitForInitialRelease = anyDown;
                bool tracked = rightHand || leftHand || HasTrackedControllerForRedraw;
                if (Time.unscaledTime - redrawStartedAt > 18f ||
                    state.StepRedrawDrag(tracked, false, false, Time.unscaledDeltaTime) == WindowRedrawDragAction.CancelTrackingLost)
                {
                    FinishRedrawExit(false, anyDown, notifyCancelFeedback: true);
                }
                return;
            }

            // Bind both the side and the device until release. A waking controller cannot finish a pinch.
            if (starting)
            {
                dragWithHand = rightPinch || leftPinch;
                dragLeft = dragWithHand ? !rightPinch : !rightTrigger;
            }
            if (dragWithHand && (dragLeft ? rightPinch : leftPinch))
            {
                FinishRedrawExit(false, true, notifyCancelFeedback: true);
                return;
            }

            bool activeHeld = dragWithHand ? (dragLeft ? leftPinch : rightPinch) : (dragLeft ? leftTrigger : rightTrigger);
            bool activeTracked = dragWithHand ? (dragLeft ? leftHand : rightHand) : IsControllerTrackedNow(dragLeft);
            Ray ray = dragLeft ? leftRay : rightRay;
            bool activeHasRay = activeTracked && (dragWithHand || TryGetTrackedControllerRay(dragLeft, out ray));

            var action = state.StepRedrawDrag(activeTracked, activeHeld, activeHasRay, Time.unscaledDeltaTime);
            switch (action)
            {
                case WindowRedrawDragAction.Continue:
                    if (starting)
                    {
                        dragStart = ray;
                        redrawStartedAt = Time.unscaledTime;
                        quickTap = dragWithHand;
                        if (!dragWithHand) Haptics.Tick();
                    }
                    // Match PICO's tap-to-cancel thresholds before minimum window dimensions are applied.
                    if (quickTap && Vector3.Distance(dragStart.GetPoint(dragDistance), ray.GetPoint(dragDistance)) >= .055f)
                        quickTap = false;
                    state.UpdateRedraw(WindowPassthroughRules.ComputeTwoRayPlanePlacement(
                        ToSpatial(dragStart.origin), ToSpatial(dragStart.direction), ToSpatial(ray.origin), ToSpatial(ray.direction), dragDistance));
                    break;

                case WindowRedrawDragAction.FreezePreview:
                    break;

                case WindowRedrawDragAction.Commit:
                {
                    if (quickTap && Time.unscaledTime - redrawStartedAt < .32f)
                    {
                        FinishRedrawExit(false, anyDown, notifyCancelFeedback: true);
                        break;
                    }
                    state.MarkInputCooldown(IsBackButtonHeld(), anyDown, Time.frameCount);
                    if (state.CommitRedraw())
                    {
                        SaveState();
                        if (!dragWithHand) Haptics.Confirm();
                        ShowFeedback("透视窗位置已更新");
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

        void ApplyQuadVisuals()
        {
            if (!cutoutQuad || !cutoutRenderer) return;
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

        static bool AnyPressHeld() => IsTriggerHeld(false) || IsTriggerHeld(true) ||
            (TryHandRay(false, out _, out bool right) && right) || (TryHandRay(true, out _, out bool left) && left);

        static bool TryHandRay(bool left, out Ray ray, out bool pinched)
        {
            ray = default;
            pinched = false;
            var common = Interaction.CommonData.Instance;
            if (!common || common.HandAtEar(left)) return false;
            var hand = left ? common.leftHand : common.rightHand;
            // LastKnownGoodHand may report high confidence for a cached pose during tracking loss.
            if (!hand || !hand.isActiveAndEnabled || !hand.IsConnected || !hand.IsHighConfidence ||
                !hand.IsTrackedDataValid || hand.GetData().RootPoseOrigin == Oculus.Interaction.Input.PoseOrigin.SyntheticPose ||
                !hand.GetPointerPose(out var pose)) return false;
            Vector3 direction = pose.rotation * Vector3.forward;
            if (!float.IsFinite(pose.position.sqrMagnitude) || !float.IsFinite(direction.sqrMagnitude) ||
                direction.sqrMagnitude < 1e-6f) return false;
            ray = new Ray(pose.position, direction);
            pinched = hand.GetFingerIsPinching(Oculus.Interaction.Input.HandFinger.Index);
            return true;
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

        static bool TryGetTrackedControllerRay(bool left, out Ray ray)
        {
            ray = default;
            var common = ABPlayer.Interaction.CommonData.Instance;
            if (common)
            {
                var ctrl = left ? common.leftController : common.rightController;
                bool ctrlTracked = ctrl != null && ctrl.isActiveAndEnabled && ctrl.IsConnected && ctrl.IsPoseValid && ctrl.IsPointerPoseValid;
                var interactor = left ? common.leftControllerRayInteractor : common.rightControllerRayInteractor;
                if ((ctrl == null || ctrlTracked) && interactor && interactor.isActiveAndEnabled && interactor.Ray.direction.sqrMagnitude > 1e-6f)
                {
                    if (IsOvrControllerTrackedIfPresent(left))
                    {
                        ray = interactor.Ray;
                        return true;
                    }
                }
            }
            if (!IsOvrControllerTrackedIfPresent(left))
                return false;
            var rig = ABPlayer.Interaction.CommonData.GetOVRCameraRig();
            if (rig)
            {
                Transform anchor = left ? rig.leftHandAnchor : rig.rightHandAnchor;
                if (anchor && anchor.gameObject.activeInHierarchy && anchor.forward.sqrMagnitude > 1e-6f)
                {
                    ray = new Ray(anchor.position, anchor.forward);
                    return true;
                }
            }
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

        static void ShowFeedback(string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            var top = FindFirstObjectByType<TopBarPanelView>(FindObjectsInactive.Include);
            top?.ShowFeedback(message, 2.2f, peekInImmersive: true);
        }

        void OnDestroy()
        {
            if (cutoutQuad) Destroy(cutoutQuad);
            if (cutoutMaterial) Destroy(cutoutMaterial);
            if (instance == this) instance = null;
        }
    }
}
