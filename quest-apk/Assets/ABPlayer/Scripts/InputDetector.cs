using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Events;
using TMPro;
namespace ABPlayer.Interaction
{
    public partial class InputDetector : UnityEngine.MonoBehaviour
    {
        public UnityEngine.Events.UnityEvent OnControllerScrollRight;
        public UnityEngine.Events.UnityEvent OnControllerScrollLeft;
        public UnityEngine.Events.UnityEvent OnControllerAButtonPressed;
        public UnityEngine.Events.UnityEvent OnControllerBButtonPressed;
        public UnityEngine.Events.UnityEvent OnPinchStart;
        public UnityEngine.Events.UnityEvent<UnityEngine.Vector2> OnPinchEnd;
        public UnityEngine.Events.UnityEvent<UnityEngine.Vector2> OnDragged;
        public UnityEngine.Events.UnityEvent OnPinchClick;
        public event Action GestureCancelled;
        public Oculus.Interaction.RayInteractor ActiveGestureRay { get; private set; }
        public Vector3 ActiveGestureRayDirection { get; private set; }
        public Vector3 ActiveGestureWorldPosition { get; private set; }
        public bool HasActiveGestureWorldPosition { get; private set; }
        private enum Source { None, LeftHand, RightHand, LeftController, RightController }
        private Source owner;
        private bool suspended;

        private struct Gesture
        {
            public bool pressed;
            public bool dragged, blocked;
            public float started;
            public Vector2 start;
            public Vector2 last;
            public Vector3 startForward;
            public Vector3 lastForward;

            // Confirm during the press so the screen can still respond on release.
            int pinchSamples;
            bool? tipsClose;
            public bool ConfirmedPinch => pinchSamples >= 2 && tipsClose != false;

            public void SamplePinch(float gap)
            {
                pinchSamples++;
                if (float.IsFinite(gap)) tipsClose = tipsClose == true || gap < .036f;
            }
        }
        internal bool ConfirmedScreenClick => owner switch
        {
            Source.LeftHand => leftGesture.ConfirmedPinch,
            Source.RightHand => rightGesture.ConfirmedPinch,
            _ => true
        };

        private struct ControllerTrackingState
        {
            public bool initialized;
            public bool wasTracked;
            public bool needsTriggerRelease;
            public float trackedSince;
            public bool isTrackedNow;
            public bool inputReady;
        }
        private PlaceOnStart placement;
        private ABPlayer.TopBarPanelView playbackBar;
        private Gesture leftGesture;
        private Gesture rightGesture;
        private ControllerTrackingState leftCtrlState;
        private ControllerTrackingState rightCtrlState;
        Vector2Int heldDirection;
        float nextScrollRepeatTime;
        bool waitForStickRelease;
        bool waitForFaceRelease;
        bool leftTriggerUsedChord;
        bool rightTriggerUsedChord;
        bool lastSwitchModifierHeld;
        bool panoFaceHeld;
        bool panoFaceUsedChord;
        bool panoBackHeld;
        bool panoBackLongTriggered;
        float panoBackHeldSince;
        bool flatFaceHeld;
        bool flatFaceUsedHoldSpeed;
        bool handLockBackJustUnlocked;
        bool preSelectBackConsumed;

        private const float scrollThreshold = 0.5f;
        private const float seekStepSeconds = 10f;
        private const float volumeStep = .05f;
        private const float initialRepeatDelay = 0.42f;
        private const float holdRepeatInterval = 0.18f;
        private const float pinchTimeThreshold = 0.38f;
        private const float DragStartThreshold = 0.025f;
        private const float FlatScreenSwipeAngleDeg = 7.5f;
        private const float PanoBackLongPressSeconds = 0.45f;
        private const float PanoNudgeDegPerSec = 55f;
        private const float PanoZoomRatePerSec = 0.50f;
        private const float ControllerRelockSettleSeconds = 0.15f;
        private const float MaxSingleFramePoseJumpMeters = 0.16f;
        private const float MaxSingleFrameRayJumpDeg = 42f;

        private void Awake()
        {
            placement = FindFirstObjectByType<PlaceOnStart>(FindObjectsInactive.Include);
            playbackBar = FindFirstObjectByType<ABPlayer.TopBarPanelView>(FindObjectsInactive.Include);
            if (OnControllerScrollRight == null) OnControllerScrollRight = new UnityEvent();
            if (OnControllerScrollLeft == null) OnControllerScrollLeft = new UnityEvent();
            if (OnControllerAButtonPressed == null) OnControllerAButtonPressed = new UnityEvent();
            if (OnControllerBButtonPressed == null) OnControllerBButtonPressed = new UnityEvent();
            if (OnPinchStart == null) OnPinchStart = new UnityEvent();
            if (OnPinchEnd == null) OnPinchEnd = new UnityEvent<Vector2>();
            if (OnDragged == null) OnDragged = new UnityEvent<Vector2>();
            if (OnPinchClick == null) OnPinchClick = new UnityEvent();
        }

        public bool IsSuspended => suspended;
        internal bool IsSelectingUI => AnyRaySelectingUI(CommonData.Instance, requireTarget: true);

        private void HandleBackPress(ABPlayer.ViewModel vm, bool isFeed)
        {
            TryHandleBackPress(vm, isFeed, alwaysNotifyEvent: true);
        }

        private bool TryHandleBackPress(ABPlayer.ViewModel vm, bool isFeed, bool alwaysNotifyEvent)
        {
            if (PlayerApp.GetUIController()?.RestorePanels() == true) return true;
            if (CommonData.IsPanelGrabActive || ABPlayer.WindowPassthroughController.IsInputCaptured) return false;
            if (ABPlayer.LoungeMusicStage.HandleBackAction())
            {
                if (alwaysNotifyEvent) OnControllerBButtonPressed?.Invoke();
                return true;
            }
            if (vm?.SettingsOverlayOpen.Value == true)
            {
                if (ABPlayer.SettingsPanelView.Instance?.DismissModal() != true) vm.NavigateBack();
                return true;
            }
            if (alwaysNotifyEvent) OnControllerBButtonPressed?.Invoke();
            var home = ABPlayer.CatalogHomeView.Instance;
            bool handled = false;
            if (isFeed && home && home.Drawer && home.Drawer.CommentsOpen &&
                (home.Drawer.IsCommentDragging || home.Drawer.IsCommentEditing) && home.Drawer.DismissStep()) handled = true;
            else if (isFeed && ABPlayer.PlaybackControlsDockButton.Instance?.ClosePopup() == true) handled = true;
            else if (isFeed && playbackBar && playbackBar.CloseAdjustment()) handled = true;
            else if (isFeed && home && home.Drawer && home.Drawer.CommentsOpen && home.Drawer.DismissStep()) handled = true;
            else if (!isFeed && home != null && home.IsPhotoOpen && playbackBar && playbackBar.CloseAdjustment()) handled = true;
            else if (!isFeed && home != null && home.CloseTopOverlay()) handled = true;
            else if (!isFeed && ABPlayer.SettingsPanelView.Instance != null && ABPlayer.SettingsPanelView.Instance.DismissModal()) handled = true;
            else if (vm != null && vm.NavigateBack()) handled = true;
            if (!alwaysNotifyEvent && handled) OnControllerBButtonPressed?.Invoke();
            return handled;
        }

        private void Update()
        {
            if (suspended) return;
            var vm = ABPlayer.PlayerApp.GetViewModel();
            bool isFeed = vm != null && vm.CurrentView.Value != null && vm.CurrentView.Value.IsFeedStream &&
                !vm.SettingsOverlayOpen.Value;
            var common = CommonData.Instance;
            RefreshControllerTrackingStates(common);
            if (ABPlayer.WindowPassthroughController.IsInputCaptured)
            {
                ABPlayer.PlaybackControlsController.Instance?.CancelHoldSpeed(requireRelease: true);
                ABPlayer.PlaybackControlsController.Instance?.ResetThumbstickPreSelectSeek();
                if (owner != Source.None)
                {
                    if (leftGesture.pressed) CancelOwner(ref leftGesture);
                    if (rightGesture.pressed) CancelOwner(ref rightGesture);
                    owner = Source.None;
                }
                leftWave = rightWave = default;
                ResetFistControl();
                flatFaceHeld = flatFaceUsedHoldSpeed = false;
                panoFaceHeld = panoFaceUsedChord = false;
                panoBackHeld = panoBackLongTriggered = false;
                heldDirection = Vector2Int.zero;
                waitForStickRelease = true;
                waitForFaceRelease = true;
                return;
            }
            if (LoungeHost.IsReadingComic && !CommonData.IsPanelGrabActive && vm?.SettingsOverlayOpen.Value != true)
            {
                ABPlayer.PlaybackControlsController.Instance?.CancelHoldSpeed(requireRelease: true);
                ABPlayer.PlaybackControlsController.Instance?.ResetThumbstickPreSelectSeek();
                if (owner != Source.None)
                {
                    if (leftGesture.pressed) CancelOwner(ref leftGesture);
                    if (rightGesture.pressed) CancelOwner(ref rightGesture);
                    owner = Source.None;
                }
                if (OVRInput.GetDown(OVRInput.Button.Two, OVRInput.Controller.Touch) ||
                    OVRInput.GetDown(OVRInput.Button.Four, OVRInput.Controller.Touch))
                {
                    HandleBackPress(vm, isFeed);
                    return;
                }
                Vector2 lStick = OVRInput.Get(OVRInput.Axis2D.PrimaryThumbstick, OVRInput.Controller.LTouch);
                Vector2 rStick = OVRInput.Get(OVRInput.Axis2D.PrimaryThumbstick, OVRInput.Controller.RTouch);
                bool mod = IsSwitchModifierHeld(common, out _, out _);
                LoungeHost.HandleThumbstick(lStick, rStick, mod, Mathf.Min(Time.unscaledDeltaTime, 1f / 30f));
                ResetFistControl();
                if (common != null) SampleBackWave(common, vm, isFeed, allowBackWave: true);
                return;
            }
            var player = MyVulkanSurfacePlugin.Instance;
            var controls = ABPlayer.PlaybackControlsController.Instance;
            bool inPano = isFeed && player && player.IsPanoMode.Value;
            var pano = inPano ? CommonData.GetPanoModeController() : null;
            Vector2 primaryStick = OVRInput.Get(OVRInput.Axis2D.PrimaryThumbstick, OVRInput.Controller.LTouch);
            Vector2 secondaryStick = OVRInput.Get(OVRInput.Axis2D.PrimaryThumbstick, OVRInput.Controller.RTouch);
            Vector2 activeStick = secondaryStick.sqrMagnitude >= primaryStick.sqrMagnitude ? secondaryStick : primaryStick;
            float dt = Mathf.Min(Time.unscaledDeltaTime, 1f / 30f);

            if (isFeed && controls && controls.IsHandLocked)
            {
                if (owner != Source.None)
                {
                    if (leftGesture.pressed) CancelOwner(ref leftGesture);
                    if (rightGesture.pressed) CancelOwner(ref rightGesture);
                    owner = Source.None;
                }
                leftWave = rightWave = default;
                ResetFistControl();
                flatFaceHeld = flatFaceUsedHoldSpeed = false;
                panoFaceHeld = panoFaceUsedChord = false;
                panoBackHeld = panoBackLongTriggered = false;
                heldDirection = Vector2Int.zero;
                waitForStickRelease = true;
                waitForFaceRelease = true;

                bool unlockHeld = IsBackButtonHeld(common);
                if (controls.UpdateHandLockUnlockHold(unlockHeld, dt))
                {
                    handLockBackJustUnlocked = true;
                    return;
                }

                bool hoveringUnlockPill = controls.Hud != null && controls.Hud.IsHandLockPillHovered;
                bool strayInput = OVRInput.GetDown(OVRInput.Button.One, OVRInput.Controller.Touch) ||
                                  OVRInput.GetDown(OVRInput.Button.Three, OVRInput.Controller.Touch) ||
                                  OVRInput.GetDown(OVRInput.Button.Two, OVRInput.Controller.Touch) ||
                                  OVRInput.GetDown(OVRInput.Button.Four, OVRInput.Controller.Touch) ||
                                  activeStick.sqrMagnitude >= scrollThreshold * scrollThreshold ||
                                  (!hoveringUnlockPill && (IsRawControllerTriggerOrGripHeld(true, common != null ? common.leftController : null) ||
                                                           IsRawControllerTriggerOrGripHeld(false, common != null ? common.rightController : null)));
                if (strayInput) controls.NotifyLockedInputBlocked();
                return;
            }

            bool rawBackHeld = IsBackButtonHeld(common);
            if (!rawBackHeld)
            {
                handLockBackJustUnlocked = false;
                preSelectBackConsumed = false;
            }

            if (inPano && pano)
            {
                flatFaceHeld = flatFaceUsedHoldSpeed = false;
                bool faceNow = IsFaceButtonHeld(common);
                if (!faceNow) waitForFaceRelease = false;
                if (faceNow && !panoFaceHeld && !waitForFaceRelease)
                {
                    panoFaceHeld = true;
                    panoFaceUsedChord = false;
                }
                else if (faceNow && panoFaceHeld)
                {
                    if (activeStick.sqrMagnitude > 0.04f && !CommonData.IsPanelGrabActive)
                    {
                        panoFaceUsedChord = true;
                        pano.NudgeView(activeStick.x * PanoNudgeDegPerSec * dt, activeStick.y * PanoNudgeDegPerSec * dt);
                        waitForStickRelease = true;
                        heldDirection = Vector2Int.zero;
                    }
                }
                else if (!faceNow && panoFaceHeld)
                {
                    bool usedChord = panoFaceUsedChord;
                    panoFaceHeld = false;
                    panoFaceUsedChord = false;
                    if (!usedChord) OnControllerAButtonPressed?.Invoke();
                }

                bool backNow = rawBackHeld;
                if (backNow && !panoBackHeld && !handLockBackJustUnlocked && !preSelectBackConsumed &&
                    controls && controls.IsPreSelectSeekActive)
                {
                    controls.CancelThumbstickPreSelectSeek(requireCenter: true, showFeedback: true);
                    waitForStickRelease = true;
                    heldDirection = Vector2Int.zero;
                    preSelectBackConsumed = true;
                }
                else if (backNow && !panoBackHeld && !handLockBackJustUnlocked && !preSelectBackConsumed)
                {
                    panoBackHeld = true;
                    panoBackHeldSince = Time.unscaledTime;
                    panoBackLongTriggered = false;
                }
                else if (backNow && panoBackHeld)
                {
                    bool canRecenter = !(playbackBar && playbackBar.Adjusting) && !pano.isDraggingSlider && !CommonData.IsPanelGrabActive;
                    if (canRecenter && !panoBackLongTriggered && Time.unscaledTime - panoBackHeldSince >= PanoBackLongPressSeconds)
                    {
                        panoBackLongTriggered = true;
                        pano.RecenterPanorama();
                        ABPlayer.Haptics.Confirm();
                    }
                }
                else if (!backNow && panoBackHeld)
                {
                    bool wasLong = panoBackLongTriggered;
                    panoBackHeld = false;
                    panoBackLongTriggered = false;
                    if (!wasLong) HandleBackPress(vm, isFeed);
                }

                if (controls)
                {
                    bool stickClickHeld = IsThumbstickClickHeld(common);
                    bool canBoost = CanRunHoldSpeed(player, isFeed) && !pano.isDraggingSlider && !panoFaceHeld && !panoBackHeld;
                    controls.UpdateHoldSpeed(stickClickHeld, dt, canBoost, ABPlayer.HoldSpeedStateMachine.DefaultStickClickHoldDelaySec);
                }

                bool zoomModifier = IsPanoZoomModifierHeld(common, out bool leftZoomHeld, out bool rightZoomHeld);
                if (panoFaceHeld)
                {
                    if (controls && controls.IsPreSelectSeekActive)
                        controls.CancelThumbstickPreSelectSeek(requireCenter: activeStick.sqrMagnitude >= (scrollThreshold * 0.65f) * (scrollThreshold * 0.65f), showFeedback: false);
                    // A/X + thumbstick drives orientation nudge; do not run seek/volume.
                }
                else if (zoomModifier)
                {
                    if (controls && controls.IsPreSelectSeekActive)
                        controls.CancelThumbstickPreSelectSeek(requireCenter: activeStick.sqrMagnitude >= (scrollThreshold * 0.65f) * (scrollThreshold * 0.65f), showFeedback: false);
                    bool blockedByUi = CommonData.IsPanelGrabActive || (playbackBar && playbackBar.Adjusting) ||
                        pano.isDraggingSlider || AnyRaySelectingUI(common) ||
                        ABPlayer.CatalogHomeView.Instance?.Drawer?.IsModalOpen == true;
                    if (!blockedByUi)
                    {
                        float axis = Mathf.Abs(activeStick.y) >= Mathf.Abs(activeStick.x) ? activeStick.y : activeStick.x;
                        if (Mathf.Abs(axis) > 0.18f)
                        {
                            pano.AdjustZoom(axis * PanoZoomRatePerSec * dt);
                            if (leftZoomHeld)
                            {
                                leftTriggerUsedChord = true;
                                if (leftGesture.pressed) CancelOwner(ref leftGesture);
                            }
                            if (rightZoomHeld)
                            {
                                rightTriggerUsedChord = true;
                                if (rightGesture.pressed) CancelOwner(ref rightGesture);
                            }
                            waitForStickRelease = true;
                            heldDirection = Vector2Int.zero;
                        }
                    }
                }
                else
                {
                    SampleThumbsticks(primaryStick, secondaryStick, isFeed, false);
                }
            }
            else
            {
                panoFaceHeld = panoFaceUsedChord = false;
                panoBackHeld = panoBackLongTriggered = false;

                if (isFeed && controls)
                {
                    bool stickClickHeld = IsThumbstickClickHeld(common);
                    bool faceNow = IsFaceButtonHeld(common);
                    if (!faceNow) waitForFaceRelease = false;
                    if (faceNow && !flatFaceHeld && !waitForFaceRelease)
                    {
                        flatFaceHeld = true;
                        flatFaceUsedHoldSpeed = false;
                    }

                    bool canBoost = CanRunHoldSpeed(player, isFeed) &&
                                    CommonData.GetVideoProgressController()?.isDraggingSlider != true;
                    bool holdPressed = stickClickHeld || (flatFaceHeld && faceNow);
                    float delay = stickClickHeld
                        ? ABPlayer.HoldSpeedStateMachine.DefaultStickClickHoldDelaySec
                        : ABPlayer.HoldSpeedStateMachine.DefaultFaceHoldDelaySec;
                    var transition = controls.UpdateHoldSpeed(holdPressed, dt, canBoost, delay);
                    if (transition.Kind == ABPlayer.HoldSpeedTransitionKind.Activated && faceNow)
                        flatFaceUsedHoldSpeed = true;

                    if (!faceNow && flatFaceHeld)
                    {
                        bool usedHold = flatFaceUsedHoldSpeed;
                        flatFaceHeld = false;
                        flatFaceUsedHoldSpeed = false;
                        if (!usedHold) OnControllerAButtonPressed?.Invoke();
                    }
                }
                else
                {
                    flatFaceHeld = flatFaceUsedHoldSpeed = false;
                    controls?.CancelHoldSpeed(requireRelease: true);
                    if (!isFeed) controls?.ResetThumbstickPreSelectSeek();
                    if (OVRInput.GetDown(OVRInput.Button.One, OVRInput.Controller.Touch) ||
                        OVRInput.GetDown(OVRInput.Button.Three, OVRInput.Controller.Touch))
                    {
                        OnControllerAButtonPressed?.Invoke();
                    }
                }

                if (!handLockBackJustUnlocked && !preSelectBackConsumed &&
                    (OVRInput.GetDown(OVRInput.Button.Two, OVRInput.Controller.Touch) ||
                     OVRInput.GetDown(OVRInput.Button.Four, OVRInput.Controller.Touch)))
                {
                    if (isFeed && controls && controls.IsPreSelectSeekActive)
                    {
                        controls.CancelThumbstickPreSelectSeek(requireCenter: true, showFeedback: true);
                        waitForStickRelease = true;
                        heldDirection = Vector2Int.zero;
                        preSelectBackConsumed = true;
                    }
                    else
                    {
                        HandleBackPress(vm, isFeed);
                    }
                }

                bool switchModifier = IsSwitchModifierHeld(common, out bool leftModHeld, out bool rightModHeld);
                SampleThumbsticks(primaryStick, secondaryStick, isFeed, switchModifier, leftModHeld, rightModHeld);
            }

            if (common == null) return;
            if (SettingsPanelView.Practicing(vm))
            {
                if (leftGesture.pressed) CancelOwner(ref leftGesture);
                if (rightGesture.pressed) CancelOwner(ref rightGesture);
                SamplePractice(common, SettingsPanelView.Instance);
                return;
            }
            if (practiceFrame != 0)
            {
                practiceFrame = 0;
                leftWave = rightWave = default;
                waveCooldown = Time.unscaledTime + .4f;
            }
            if (controls && controls.IsPreSelectSeekActive)
            {
                if (IsFistControlActive) ResetFistControl();
            }
            else
            {
                SampleFistControl(common, isFeed, OVRManager.hasInputFocus);
            }
            SampleGesture(ref leftGesture, true, common.leftHand, common.leftController, common.leftHandRayInteractor, common.leftControllerRayInteractor);
            SampleGesture(ref rightGesture, false, common.rightHand, common.rightController, common.rightHandRayInteractor, common.rightControllerRayInteractor);
            SampleBackWave(common, vm, isFeed);
        }

        private static bool IsFaceButtonHeld(CommonData common)
        {
            try
            {
                if (OVRInput.Get(OVRInput.Button.One, OVRInput.Controller.Touch) ||
                    OVRInput.Get(OVRInput.Button.Three, OVRInput.Controller.Touch))
                    return true;
            }
            catch { }
            if (common != null)
            {
                try
                {
                    if (common.rightController != null && common.rightController.isActiveAndEnabled && common.rightController.IsConnected &&
                        common.rightController.IsButtonUsageAnyActive(Oculus.Interaction.Input.ControllerButtonUsage.PrimaryButton))
                        return true;
                    if (common.leftController != null && common.leftController.isActiveAndEnabled && common.leftController.IsConnected &&
                        common.leftController.IsButtonUsageAnyActive(Oculus.Interaction.Input.ControllerButtonUsage.PrimaryButton))
                        return true;
                }
                catch { }
            }
            return false;
        }

        private bool CanRunHoldSpeed(MyVulkanSurfacePlugin player, bool isFeed)
        {
            var home = ABPlayer.CatalogHomeView.Instance;
            return isFeed && !suspended && player && player.HasFrame && player.PlaybackError == null &&
                   !player.resumeTransitionActive && player.IsPlaying.Value && !CommonData.IsPanelGrabActive &&
                   !(playbackBar && playbackBar.Adjusting) &&
                   ABPlayer.PlaybackControlsDockButton.Instance?.IsPopupOpen != true &&
                   ABPlayer.EnvironmentDockButton.Instance?.IsPopupOpen != true &&
                   ABPlayer.LoungeMusicDockButton.Instance?.IsPopupOpen != true &&
                   home?.Drawer?.IsModalOpen != true &&
                   home?.Drawer?.IsCommentEditing != true &&
                   ABPlayer.PlayerApp.GetVideoPlayerManager()?.ActiveSourceDescriptor?.IsBilibiliLive != true;
        }

        private bool IsThumbstickClickHeld(CommonData common)
        {
            bool leftAllowed = common == null || leftCtrlState.inputReady;
            bool rightAllowed = common == null || rightCtrlState.inputReady;
            try
            {
                if (leftAllowed && OVRInput.Get(OVRInput.Button.PrimaryThumbstick, OVRInput.Controller.Touch))
                    return true;
                if (rightAllowed && OVRInput.Get(OVRInput.Button.SecondaryThumbstick, OVRInput.Controller.Touch))
                    return true;
            }
            catch { }
            try
            {
                if (leftAllowed)
                {
                    var leftDev = UnityEngine.XR.InputDevices.GetDeviceAtXRNode(UnityEngine.XR.XRNode.LeftHand);
                    if (leftDev.isValid && leftDev.TryGetFeatureValue(UnityEngine.XR.CommonUsages.primary2DAxisClick, out bool leftClick) && leftClick)
                        return true;
                }
                if (rightAllowed)
                {
                    var rightDev = UnityEngine.XR.InputDevices.GetDeviceAtXRNode(UnityEngine.XR.XRNode.RightHand);
                    if (rightDev.isValid && rightDev.TryGetFeatureValue(UnityEngine.XR.CommonUsages.primary2DAxisClick, out bool rightClick) && rightClick)
                        return true;
                }
            }
            catch { }
            return false;
        }

        private static bool IsBackButtonHeld(CommonData common)
        {
            try
            {
                if (OVRInput.Get(OVRInput.Button.Two, OVRInput.Controller.Touch) ||
                    OVRInput.Get(OVRInput.Button.Four, OVRInput.Controller.Touch))
                    return true;
            }
            catch { }
            if (common != null)
            {
                try
                {
                    if (common.rightController != null && common.rightController.isActiveAndEnabled && common.rightController.IsConnected &&
                        common.rightController.IsButtonUsageAnyActive(Oculus.Interaction.Input.ControllerButtonUsage.SecondaryButton))
                        return true;
                    if (common.leftController != null && common.leftController.isActiveAndEnabled && common.leftController.IsConnected &&
                        common.leftController.IsButtonUsageAnyActive(Oculus.Interaction.Input.ControllerButtonUsage.SecondaryButton))
                        return true;
                }
                catch { }
            }
            return false;
        }

        private static bool AnyRaySelectingUI(CommonData common, bool requireTarget = false)
        {
            if (common == null) return false;
            // ISDK also enters Select for an empty trigger press. Only an actual
            // UI target should block pano dismissal; gesture guards still need both.
            bool Selecting(Oculus.Interaction.RayInteractor ray) =>
                ray && ray.isActiveAndEnabled && ray.State == Oculus.Interaction.InteractorState.Select &&
                (!requireTarget || ray.HasSelectedInteractable);
            return Selecting(common.rightControllerRayInteractor) || Selecting(common.leftControllerRayInteractor) ||
                   Selecting(common.rightHandRayInteractor) || Selecting(common.leftHandRayInteractor);
        }

        private static bool IsHandActiveState(CommonData common, bool left)
        {
            if (common == null || !Application.isPlaying) return false;
            var state = left ? common.leftHandActiveState : common.rightHandActiveState;
            if (state == null) return false;
            try { return state.Active; }
            catch { return false; }
        }

        private static bool IsSyntheticReplaySource(Oculus.Interaction.Input.Controller controller)
        {
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            var src = controller != null ? controller.ModifyDataFromSource : null;
            return src != null && src.GetType().DeclaringType == typeof(ABPlayer.ReplayInput);
#else
            return false;
#endif
        }

        private static bool ShouldCheckOvrTracking(Oculus.Interaction.Input.Controller controller)
        {
            if (controller == null || IsSyntheticReplaySource(controller)) return false;
            return Application.platform == RuntimePlatform.Android || OVRManager.isHmdPresent;
        }

        private static bool IsControllerTrackedNow(bool left, Oculus.Interaction.Input.Controller controller)
        {
            if (controller == null || !controller.isActiveAndEnabled || !controller.IsConnected)
                return false;
            if (!controller.IsPoseValid || !controller.IsPointerPoseValid)
                return false;
            if (ShouldCheckOvrTracking(controller))
            {
                try
                {
                    var mask = left ? OVRInput.Controller.LTouch : OVRInput.Controller.RTouch;
                    if ((OVRInput.GetConnectedControllers() & mask) == 0) return false;
                    if (!OVRInput.GetControllerPositionTracked(mask) || !OVRInput.GetControllerOrientationTracked(mask))
                        return false;
                    if (!OVRInput.GetControllerPositionValid(mask) || !OVRInput.GetControllerOrientationValid(mask))
                        return false;
                }
                catch { }
            }
            return true;
        }

        private static bool IsRawControllerTriggerOrGripHeld(bool left, Oculus.Interaction.Input.Controller controller)
        {
            if (controller != null && controller.isActiveAndEnabled && controller.IsConnected)
            {
                try
                {
                    if (controller.IsButtonUsageAnyActive(Oculus.Interaction.Input.ControllerButtonUsage.TriggerButton) ||
                        controller.IsButtonUsageAnyActive(Oculus.Interaction.Input.ControllerButtonUsage.GripButton))
                        return true;
                }
                catch { }
            }
            if (!IsSyntheticReplaySource(controller))
            {
                try
                {
                    if (left)
                    {
                        if (OVRInput.Get(OVRInput.Axis1D.PrimaryIndexTrigger, OVRInput.Controller.LTouch) > 0.35f ||
                            OVRInput.Get(OVRInput.Button.PrimaryIndexTrigger, OVRInput.Controller.Touch) ||
                            OVRInput.Get(OVRInput.Axis1D.PrimaryHandTrigger, OVRInput.Controller.LTouch) > 0.35f ||
                            OVRInput.Get(OVRInput.Button.PrimaryHandTrigger, OVRInput.Controller.Touch))
                            return true;
                    }
                    else
                    {
                        if (OVRInput.Get(OVRInput.Axis1D.PrimaryIndexTrigger, OVRInput.Controller.RTouch) > 0.35f ||
                            OVRInput.Get(OVRInput.Button.SecondaryIndexTrigger, OVRInput.Controller.Touch) ||
                            OVRInput.Get(OVRInput.Axis1D.PrimaryHandTrigger, OVRInput.Controller.RTouch) > 0.35f ||
                            OVRInput.Get(OVRInput.Button.SecondaryHandTrigger, OVRInput.Controller.Touch))
                            return true;
                    }
                }
                catch { }
            }
            return false;
        }

        private void RefreshControllerTrackingStates(CommonData common)
        {
            UpdateSingleControllerTrackingState(ref leftCtrlState, true, common != null ? common.leftController : null);
            UpdateSingleControllerTrackingState(ref rightCtrlState, false, common != null ? common.rightController : null);
        }

        private static void UpdateSingleControllerTrackingState(
            ref ControllerTrackingState state, bool left, Oculus.Interaction.Input.Controller controller)
        {
            bool tracked = IsControllerTrackedNow(left, controller);
            bool rawHeld = IsRawControllerTriggerOrGripHeld(left, controller);
            float now = Time.unscaledTime;
            float settle = ShouldCheckOvrTracking(controller) ? ControllerRelockSettleSeconds : 0f;

            if (!state.initialized)
            {
                state.initialized = true;
                state.wasTracked = tracked;
                state.isTrackedNow = tracked;
                state.trackedSince = tracked ? (rawHeld ? now : now - settle) : -1f;
                state.needsTriggerRelease = !tracked || rawHeld;
                state.inputReady = tracked && !state.needsTriggerRelease;
                return;
            }

            if (!tracked)
            {
                state.wasTracked = false;
                state.isTrackedNow = false;
                state.needsTriggerRelease = true;
                state.trackedSince = -1f;
                state.inputReady = false;
                return;
            }

            state.isTrackedNow = true;
            if (!state.wasTracked)
            {
                // Tracking just recovered (or controller woke up via trigger press):
                // require full trigger release and optical relock settle before accepting gestures.
                state.wasTracked = true;
                state.trackedSince = now;
                state.needsTriggerRelease = true;
            }

            if (state.needsTriggerRelease)
            {
                bool settled = state.trackedSince >= 0f && (now - state.trackedSince) >= settle;
                if (!rawHeld && settled)
                    state.needsTriggerRelease = false;
            }

            state.inputReady = !state.needsTriggerRelease;
        }

        private bool IsPanoZoomModifierHeld(CommonData common, out bool leftHeld, out bool rightHeld)
        {
            return IsSwitchModifierHeld(common, out leftHeld, out rightHeld);
        }

        private bool IsSwitchModifierHeld(CommonData common, out bool leftHeld, out bool rightHeld)
        {
            leftHeld = false;
            rightHeld = false;
            bool leftAllowed = common == null || leftCtrlState.inputReady;
            bool rightAllowed = common == null || rightCtrlState.inputReady;
            try
            {
                if (rightAllowed &&
                    (OVRInput.Get(OVRInput.Axis1D.PrimaryIndexTrigger, OVRInput.Controller.RTouch) > 0.5f ||
                     OVRInput.Get(OVRInput.Button.SecondaryIndexTrigger, OVRInput.Controller.Touch) ||
                     OVRInput.Get(OVRInput.Axis1D.PrimaryHandTrigger, OVRInput.Controller.RTouch) > 0.5f ||
                     OVRInput.Get(OVRInput.Button.SecondaryHandTrigger, OVRInput.Controller.Touch)))
                    rightHeld = true;
                if (leftAllowed &&
                    (OVRInput.Get(OVRInput.Axis1D.PrimaryIndexTrigger, OVRInput.Controller.LTouch) > 0.5f ||
                     OVRInput.Get(OVRInput.Button.PrimaryIndexTrigger, OVRInput.Controller.Touch) ||
                     OVRInput.Get(OVRInput.Axis1D.PrimaryHandTrigger, OVRInput.Controller.LTouch) > 0.5f ||
                     OVRInput.Get(OVRInput.Button.PrimaryHandTrigger, OVRInput.Controller.Touch)))
                    leftHeld = true;
            }
            catch { }
            if (common != null)
            {
                try
                {
                    if (rightAllowed && common.rightController != null && common.rightController.isActiveAndEnabled && common.rightController.IsConnected &&
                        (common.rightController.IsButtonUsageAnyActive(Oculus.Interaction.Input.ControllerButtonUsage.TriggerButton) ||
                         common.rightController.IsButtonUsageAnyActive(Oculus.Interaction.Input.ControllerButtonUsage.GripButton)))
                        rightHeld = true;
                    if (leftAllowed && common.leftController != null && common.leftController.isActiveAndEnabled && common.leftController.IsConnected &&
                        (common.leftController.IsButtonUsageAnyActive(Oculus.Interaction.Input.ControllerButtonUsage.TriggerButton) ||
                         common.leftController.IsButtonUsageAnyActive(Oculus.Interaction.Input.ControllerButtonUsage.GripButton)))
                        leftHeld = true;
                }
                catch { }
            }
            return leftHeld || rightHeld;
        }

        private static Vector3 GetPointerDirection(Pose pose, Oculus.Interaction.RayInteractor ray)
        {
            if (ray != null && ray.isActiveAndEnabled && ray.Ray.direction.sqrMagnitude > 1e-6f)
                return ray.Ray.direction.normalized;
            Vector3 fromPose = pose.rotation * Vector3.forward;
            if (fromPose.sqrMagnitude > 1e-6f) return fromPose.normalized;
            if (ray != null && ray.transform.forward.sqrMagnitude > 1e-6f)
                return ray.transform.forward.normalized;
            return Vector3.forward;
        }

        private void SampleGesture(ref Gesture gesture, bool left, Oculus.Interaction.Input.Hand hand,
            Oculus.Interaction.Input.Controller controller, Oculus.Interaction.RayInteractor handRay, Oculus.Interaction.RayInteractor controllerRay)
        {
            Pose pose;
            bool pressed;
            pose = default;
            ref var ctrlState = ref (left ? ref leftCtrlState : ref rightCtrlState);
            bool ctrlTracked = ctrlState.isTrackedNow;
            var common = CommonData.Instance;
            bool handAllowed = !common.HandAtEar(left) && (IsHandActiveState(common, left) || !ctrlTracked);
            bool usingHand = handAllowed && hand != null && hand.isActiveAndEnabled && hand.IsConnected && hand.GetPointerPose(out pose);
            if (usingHand)
            {
                if (ShouldSuppressHandPinch(left))
                {
                    if (gesture.pressed) CancelOwner(ref gesture);
                    else gesture.blocked = true;
                    return;
                }
                pressed = hand.GetFingerIsPinching(Oculus.Interaction.Input.HandFinger.Index);
            }
            else if (ctrlTracked && controller != null && controller.TryGetPointerPose(out pose))
            {
                if (!ctrlState.inputReady)
                {
                    // Controller just woke up or regained 6DoF lock; swallow the wake-up trigger press
                    // completely so it cannot start a screen swipe or click.
                    if (gesture.pressed) CancelOwner(ref gesture);
                    else gesture.blocked = true;
                    return;
                }
                pressed = controller.IsButtonUsageAnyActive(Oculus.Interaction.Input.ControllerButtonUsage.TriggerButton);
            }
            else
            {
                if (gesture.pressed) CancelOwner(ref gesture);
                else gesture.blocked = true;
                return;
            }

            Source source = usingHand ? (left ? Source.LeftHand : Source.RightHand) : (left ? Source.LeftController : Source.RightController);
            if (gesture.pressed && owner != source) CancelOwner(ref gesture);
            if (owner != Source.None && owner != source)
            {
                gesture.blocked = pressed;
                return;
            }
            var rig = CommonData.GetOVRCameraRig();
            Vector3 local = rig != null ? rig.trackingSpace.InverseTransformPoint(pose.position) : pose.position;
            var point = new Vector2(local.x, local.y);
            var activeRay = usingHand ? handRay : controllerRay;
            Vector3 rayDir = GetPointerDirection(pose, activeRay);

            bool triggerChord = left ? leftTriggerUsedChord : rightTriggerUsedChord;
            if (triggerChord)
            {
                if (gesture.pressed) CancelOwner(ref gesture);
                if (pressed)
                {
                    gesture.blocked = true;
                    return;
                }
                if (left) leftTriggerUsedChord = false;
                else rightTriggerUsedChord = false;
            }
            if (!pressed) gesture.blocked = false;
            if (gesture.blocked) return;
            if (pressed && !gesture.pressed)
            {
                bool facingAway = false;
                if (rig && placement && placement.panel && MyVulkanSurfacePlugin.Instance?.IsPanoMode.Value != true)
                {
                    var uiCtrl = ABPlayer.PlayerApp.GetUIController();
                    bool hitsScreen = uiCtrl && uiCtrl.PointingAtScreen(activeRay);
                    if (!hitsScreen)
                    {
                        Vector3 toPanel = placement.panel.position - rig.centerEyeAnchor.position;
                        facingAway = toPanel.sqrMagnitude > 1e-4f && Vector3.Angle(rig.centerEyeAnchor.forward, toPanel) >= 75f;
                    }
                }
                if ((facingAway || (activeRay && activeRay.State != Oculus.Interaction.InteractorState.Normal)) &&
                    PlayerApp.GetUIController()?.SceneryOnly != true)
                {
                    gesture.blocked = true;
                    return;
                }
                owner = source;
                ActiveGestureRay = activeRay;
                ActiveGestureRayDirection = rayDir;
                ActiveGestureWorldPosition = pose.position;
                HasActiveGestureWorldPosition = true;
                gesture = new Gesture
                {
                    pressed = true,
                    started = Time.unscaledTime,
                    start = point,
                    last = point,
                    startForward = rayDir,
                    lastForward = rayDir
                };
                OnPinchStart?.Invoke();
            }
            else if (pressed)
            {
                if (!usingHand && HasActiveGestureWorldPosition &&
                    (Vector3.Distance(pose.position, ActiveGestureWorldPosition) > MaxSingleFramePoseJumpMeters ||
                     Vector3.Angle(gesture.lastForward, rayDir) > MaxSingleFrameRayJumpDeg))
                {
                    ctrlState.needsTriggerRelease = true;
                    CancelOwner(ref gesture);
                    return;
                }
                ActiveGestureRay = activeRay;
                ActiveGestureRayDirection = rayDir;
                ActiveGestureWorldPosition = pose.position;
                HasActiveGestureWorldPosition = true;
                var uiCtrl = ABPlayer.PlayerApp.GetUIController();
                bool screenSwipeAngle = uiCtrl && uiCtrl.IsTrackingScreenSwipe &&
                    Vector3.Angle(gesture.startForward, rayDir) >= FlatScreenSwipeAngleDeg;
                if ((point - gesture.start).sqrMagnitude >= DragStartThreshold * DragStartThreshold || screenSwipeAngle)
                    gesture.dragged = true;
                if (gesture.dragged) OnDragged?.Invoke(point - gesture.last);
                gesture.last = point;
                gesture.lastForward = rayDir;
            }
            else if (gesture.pressed)
            {
                if (!usingHand && HasActiveGestureWorldPosition &&
                    (Vector3.Distance(pose.position, ActiveGestureWorldPosition) > MaxSingleFramePoseJumpMeters ||
                     Vector3.Angle(gesture.lastForward, rayDir) > MaxSingleFrameRayJumpDeg))
                {
                    ctrlState.needsTriggerRelease = true;
                    CancelOwner(ref gesture);
                    return;
                }
                ActiveGestureRay = activeRay;
                ActiveGestureRayDirection = rayDir;
                ActiveGestureWorldPosition = pose.position;
                HasActiveGestureWorldPosition = true;
                Vector2 delta = point - gesture.start;
                OnPinchEnd?.Invoke(delta);
                if (!gesture.dragged && delta.sqrMagnitude < DragStartThreshold * DragStartThreshold &&
                    Time.unscaledTime - gesture.started <= pinchTimeThreshold) OnPinchClick?.Invoke();
                gesture = default;
                owner = Source.None;
                ActiveGestureRay = null;
                ActiveGestureRayDirection = Vector3.zero;
                ActiveGestureWorldPosition = Vector3.zero;
                HasActiveGestureWorldPosition = false;
            }

            if (usingHand && pressed && !gesture.dragged)
            {
                float gap = float.NaN;
                if (hand.GetJointPose(Oculus.Interaction.Input.HandJointId.HandThumbTip, out var thumb) &&
                    hand.GetJointPose(Oculus.Interaction.Input.HandJointId.HandIndexTip, out var index))
                    gap = Vector3.Distance(thumb.position, index.position);
                gesture.SamplePinch(gap);
            }
        }

        private void CancelOwner(ref Gesture gesture)
        {
            gesture = new Gesture { blocked = true };
            owner = Source.None;
            ActiveGestureRay = null;
            ActiveGestureRayDirection = Vector3.zero;
            ActiveGestureWorldPosition = Vector3.zero;
            HasActiveGestureWorldPosition = false;
            GestureCancelled?.Invoke();
        }

        internal void SetSuspended(bool value)
        {
            suspended = value;
            if (!value) return;
            CancelInputs();
        }

        private void OnDisable() => CancelInputs();

        public void SampleThumbsticks(Vector2 left, Vector2 right, bool isFeed)
            => SampleThumbsticks(left, right, isFeed, false, false, false);

        public void SampleThumbsticks(Vector2 left, Vector2 right, bool isFeed, bool switchModifierHeld)
            => SampleThumbsticks(left, right, isFeed, switchModifierHeld, false, switchModifierHeld);

        private void SampleThumbsticks(Vector2 left, Vector2 right, bool isFeed, bool switchModifierHeld, bool leftModHeld, bool rightModHeld)
        {
            var stick = right.sqrMagnitude > left.sqrMagnitude ? right : left;
            float x = Mathf.Abs(stick.x), y = Mathf.Abs(stick.y);
            const float release = scrollThreshold * .65f;
            var controls = ABPlayer.PlaybackControlsController.Instance;
            if (switchModifierHeld != lastSwitchModifierHeld)
            {
                bool wasHeld = heldDirection != Vector2Int.zero;
                bool releasedModifier = !switchModifierHeld && lastSwitchModifierHeld;
                lastSwitchModifierHeld = switchModifierHeld;
                if (switchModifierHeld && controls && controls.IsPreSelectSeekActive)
                    controls.CancelThumbstickPreSelectSeek(requireCenter: Mathf.Max(x, y) >= release, showFeedback: false);
                if ((releasedModifier || wasHeld) && Mathf.Max(x, y) >= release)
                {
                    waitForStickRelease = true;
                    heldDirection = Vector2Int.zero;
                    return;
                }
            }
            if (isFeed && playbackBar && playbackBar.PartsPopup is { IsOpen: true } parts)
            {
                if (controls && controls.IsPreSelectSeekActive)
                    controls.CancelThumbstickPreSelectSeek(requireCenter: Mathf.Max(x, y) >= release, showFeedback: false);
                if (!suspended && !CommonData.IsPanelGrabActive && !switchModifierHeld &&
                    y > ScrollViewJoystickController.Deadzone && y >= x)
                    parts.ScrollBy(ScrollViewJoystickController.ScrollDelta(stick.y));
                // Closing the picker with a held stick must not seek or change volume.
                waitForStickRelease = Mathf.Max(x, y) >= release;
                heldDirection = Vector2Int.zero;
                return;
            }
            var home = ABPlayer.CatalogHomeView.Instance;
            if (isFeed && home && home.Drawer && home.Drawer.CommentsOpen && home.Drawer.IsCommentsPointed)
            {
                if (controls && controls.IsPreSelectSeekActive)
                    controls.CancelThumbstickPreSelectSeek(requireCenter: Mathf.Max(x, y) >= release, showFeedback: false);
                if (!suspended && !CommonData.IsPanelGrabActive && !switchModifierHeld &&
                    y > ScrollViewJoystickController.Deadzone && y >= x)
                    home.Drawer.ScrollComments(ScrollViewJoystickController.ScrollDelta(stick.y));
                // Moving the pointer off comments while holding the stick must not seek or change volume.
                waitForStickRelease = Mathf.Max(x, y) >= release;
                heldDirection = Vector2Int.zero;
                return;
            }
            var player = MyVulkanSurfacePlugin.Instance;
            var common = CommonData.Instance;
            bool isMusicStage = !isFeed && ABPlayer.LoungeMusicStage.IsActive;
            bool isPhoto = !isFeed && !isMusicStage && home != null && home.IsPhotoOpen;
            bool sliderActive = CommonData.GetVideoProgressController()?.isDraggingSlider == true ||
                                CommonData.GetPanoModeController()?.isDraggingSlider == true;
            bool blockedByUi = (!isFeed && !isPhoto && !isMusicStage) || suspended || CommonData.IsPanelGrabActive || sliderActive ||
                IsFistControlActive ||
                (playbackBar && playbackBar.Adjusting) ||
                (home?.Drawer is { } stickDrawer && (stickDrawer.IsModalOpen || stickDrawer.IsCommentEditing)) ||
                ABPlayer.EnvironmentDockButton.Instance?.IsPopupOpen == true ||
                ABPlayer.LoungeMusicDockButton.Instance?.IsPopupOpen == true ||
                ABPlayer.PlaybackControlsDockButton.Instance?.IsPopupOpen == true;

            if (!isFeed)
            {
                if (controls != null && (controls.IsPreSelectSeekActive || controls.IsPreSelectWaitingForCenter))
                    controls.ResetThumbstickPreSelectSeek();
            }
            else if (controls != null && (controls.IsPreSelectSeekActive || controls.IsPreSelectWaitingForCenter))
            {
                bool allowPreSelect = !blockedByUi && !switchModifierHeld && player && player.HasFrame;
                if (!allowPreSelect)
                {
                    controls.CancelThumbstickPreSelectSeek(requireCenter: Mathf.Max(x, y) >= release, showFeedback: false);
                    waitForStickRelease = Mathf.Max(x, y) >= release;
                    heldDirection = Vector2Int.zero;
                    return;
                }
                controls.UpdateThumbstickPreSelectSeek(stick.x, stick.y, Mathf.Min(Time.unscaledDeltaTime, 1f / 30f), canSeek: true);
                if (!controls.IsPreSelectSeekActive && !controls.IsPreSelectWaitingForCenter)
                {
                    heldDirection = Vector2Int.zero;
                    waitForStickRelease = false;
                }
                return;
            }

            if (Mathf.Max(x, y) < release)
            {
                heldDirection = Vector2Int.zero;
                waitForStickRelease = false;
                return;
            }
            if (blockedByUi || (!isPhoto && !isMusicStage && !switchModifierHeld && (!player || !player.HasFrame)))
            {
                waitForStickRelease = true;
                heldDirection = Vector2Int.zero;
                return;
            }
            if (waitForStickRelease || Mathf.Max(x, y) < scrollThreshold) return;
            // Keep the chosen axis through a diagonal wobble. One deflection issues one command.
            bool horizontal = heldDirection.x != 0 && x >= release ||
                !(heldDirection.y != 0 && y >= release) && x >= y;
            var direction = horizontal ? new Vector2Int(stick.x > 0 ? 1 : -1, 0) :
                new Vector2Int(0, stick.y > 0 ? 1 : -1);
            if ((horizontal ? x : y) < scrollThreshold) return;
            bool first = direction != heldDirection;
            if (isMusicStage)
            {
                if (switchModifierHeld)
                {
                    if (leftModHeld)
                    {
                        leftTriggerUsedChord = true;
                        if (leftGesture.pressed) CancelOwner(ref leftGesture);
                    }
                    if (rightModHeld)
                    {
                        rightTriggerUsedChord = true;
                        if (rightGesture.pressed) CancelOwner(ref rightGesture);
                    }
                    if (!first) return;
                    heldDirection = direction;
                    waitForStickRelease = true;
                    if (horizontal) (direction.x > 0 ? OnControllerScrollRight : OnControllerScrollLeft)?.Invoke();
                    ABPlayer.LoungeMusicStage.HandleThumbstickAction(horizontal, horizontal ? direction.x : direction.y, true, horizontal ? x : y, true);
                    return;
                }
                if (!first && Time.unscaledTime < nextScrollRepeatTime) return;
                heldDirection = direction;
                nextScrollRepeatTime = Time.unscaledTime + (first ? initialRepeatDelay : holdRepeatInterval);
                if (horizontal && first) (direction.x > 0 ? OnControllerScrollRight : OnControllerScrollLeft)?.Invoke();
                ABPlayer.LoungeMusicStage.HandleThumbstickAction(horizontal, horizontal ? direction.x : direction.y, first, horizontal ? x : y, false);
                return;
            }
            if (isPhoto)
            {
                if (leftModHeld)
                {
                    leftTriggerUsedChord = true;
                    if (leftGesture.pressed) CancelOwner(ref leftGesture);
                }
                if (rightModHeld)
                {
                    rightTriggerUsedChord = true;
                    if (rightGesture.pressed) CancelOwner(ref rightGesture);
                }
                if (!first) return;
                heldDirection = direction;
                waitForStickRelease = true;
                int photoStep = horizontal
                    ? (direction.x > 0 ? 1 : -1)
                    : (direction.y < 0 ? 1 : -1);
                if (horizontal)
                    (direction.x > 0 ? OnControllerScrollRight : OnControllerScrollLeft)?.Invoke();
                ABPlayer.Haptics.Tick();
                home.SwitchAdjacentPhoto(photoStep);
                return;
            }
            if (switchModifierHeld)
            {
                if (leftModHeld)
                {
                    leftTriggerUsedChord = true;
                    if (leftGesture.pressed) CancelOwner(ref leftGesture);
                }
                if (rightModHeld)
                {
                    rightTriggerUsedChord = true;
                    if (rightGesture.pressed) CancelOwner(ref rightGesture);
                }
                // Never switch videos via thumbstick in 180/360 Pano mode; in flat preview of VR content fall through cleanly.
                if (player && player.IsPanoMode.Value) return;
                if (!first) return;
                heldDirection = direction;
                waitForStickRelease = true;
                int stepDir;
                if (horizontal)
                {
                    stepDir = direction.x > 0 ? 1 : -1;
                    (direction.x > 0 ? OnControllerScrollRight : OnControllerScrollLeft)?.Invoke();
                }
                else
                {
                    // Cursor intuition: pulling stick down (y < 0) advances to next (+1); pushing up (y > 0) returns to previous (-1).
                    stepDir = direction.y < 0 ? 1 : -1;
                }
                ABPlayer.PlayerApp.GetVideoPlayerManager()?.SwitchAdjacentMedia(stepDir);
                return;
            }
            if (!first && Time.unscaledTime < nextScrollRepeatTime) return;
            heldDirection = direction;
            nextScrollRepeatTime = Time.unscaledTime + (first ? initialRepeatDelay : holdRepeatInterval);
            if (horizontal)
            {
                if (controls != null && isFeed && !isPhoto && !isMusicStage && !switchModifierHeld)
                {
                    var ev = controls.UpdateThumbstickPreSelectSeek(stick.x, stick.y, Mathf.Min(Time.unscaledDeltaTime, 1f / 30f), canSeek: true);
                    if (ev.Kind == ABPlayer.ThumbstickPreSelectEventKind.Started)
                        (ev.DirectionSign > 0 ? OnControllerScrollRight : OnControllerScrollLeft)?.Invoke();
                    return;
                }
                if (first) (direction.x > 0 ? OnControllerScrollRight : OnControllerScrollLeft)?.Invoke();
                ABPlayer.Haptics.Tick();
                player.StepSeekSeconds(direction.x * SeekStep(first, x));
            }
            else
            {
                ABPlayer.Haptics.Tick();
                player.SetPlaybackVolume(player.PlaybackVolume + direction.y * volumeStep);
            }
        }

        private void CancelInputs()
        {
            leftWave = rightWave = default;
            ResetFistControl();
            if (owner != Source.None) GestureCancelled?.Invoke();
            owner = Source.None;
            ActiveGestureRay = null;
            ActiveGestureRayDirection = Vector3.zero;
            ActiveGestureWorldPosition = Vector3.zero;
            HasActiveGestureWorldPosition = false;
            leftGesture = rightGesture = new Gesture { blocked = true };
            leftCtrlState.needsTriggerRelease = true;
            leftCtrlState.inputReady = false;
            rightCtrlState.needsTriggerRelease = true;
            rightCtrlState.inputReady = false;
            heldDirection = Vector2Int.zero;
            waitForStickRelease = true;
            nextScrollRepeatTime = 0f;
            leftTriggerUsedChord = false;
            rightTriggerUsedChord = false;
            lastSwitchModifierHeld = false;
            panoFaceHeld = false;
            panoFaceUsedChord = false;
            panoBackHeld = false;
            panoBackLongTriggered = false;
            flatFaceHeld = false;
            flatFaceUsedHoldSpeed = false;
            handLockBackJustUnlocked = false;
            preSelectBackConsumed = false;
            ABPlayer.PlaybackControlsController.Instance?.CancelHoldSpeed(requireRelease: true);
            ABPlayer.PlaybackControlsController.Instance?.CancelThumbstickPreSelectSeek(requireCenter: true, showFeedback: false);
            CommonData.CancelPanelInteraction();
        }
    }
}
