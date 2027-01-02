using UnityEngine;
using ABPlayer.Interaction;

namespace ABPlayer
{
    [DefaultExecutionOrder(70)]
    public class PlaceOnStart : MonoBehaviour
    {
        const float MountRecenterSuppressionSeconds = 1.0f;
#if UNITY_ANDROID && !UNITY_EDITOR
        const float OriginFallbackSeconds = 1.5f;
        const float MaxReasonablePanelDistance = ScreenSpatialLimits.MaxDistance + 0.5f;
        const int RequiredSettledAnchorFrames = 2;
#endif

        public Transform camerarig, CenterEye, panel;
#if UNITY_ANDROID && !UNITY_EDITOR
        private OVRCameraRig rig;
        private bool rigHasUpdated;
        private int settledAnchorFrames;
        private float trackingReadySince = -1f;
        private bool mountCheckPending;
        private bool userMovedPanel;
        private bool lastUserPresent;
#if ABPLAYER_PICO
        private float firstPlacementDeadline;
        private bool provisionalPlacement;
        private int lastSettledAnchorFrame;
#endif
#endif
        private OVRDisplay display;
        private float ignoreRecenterUntil;
        private bool unmounted, placedWithTracking, recenterPending;

        void OnEnable()
        {
            OVRManager.HMDUnmounted += OnHeadsetUnmounted;
            OVRManager.HMDMounted += OnHeadsetMounted;
            SubscribeDisplay();
#if UNITY_ANDROID && !UNITY_EDITOR
            rig = camerarig ? camerarig.GetComponent<OVRCameraRig>() : CommonData.GetOVRCameraRig();
            if (rig) rig.UpdatedAnchors += OnRigUpdated;
            lastUserPresent = OVRPlugin.userPresent;
            unmounted = !lastUserPresent;
            settledAnchorFrames = 0;
            trackingReadySince = -1f;
            mountCheckPending = false;
#if ABPLAYER_PICO
            firstPlacementDeadline = -1f;
            lastSettledAnchorFrame = -1;
            provisionalPlacement = false;
#endif
#endif
        }

        void SubscribeDisplay()
        {
            if (display != null || OVRManager.display == null) return;
            display = OVRManager.display;
            display.RecenteredPose += RecenterPoseEventHandler;
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        bool HasTrackedHeadPose()
        {
            return rigHasUpdated &&
                OVRManager.hasVrFocus &&
                OVRManager.hasInputFocus &&
#if ABPLAYER_PICO
                rig && rig.TrackingPoseValid;
#else
                OVRPlugin.GetNodePositionTracked(OVRPlugin.Node.Head) &&
                OVRPlugin.GetNodeOrientationValid(OVRPlugin.Node.Head);
#endif
        }

        bool IsTrackingSettled()
        {
            if (!HasTrackedHeadPose() || !CenterEye) return false;
            if (settledAnchorFrames >= RequiredSettledAnchorFrames) return true;
            return trackingReadySince >= 0f && Time.unscaledTime - trackingReadySince >= OriginFallbackSeconds;
        }
#endif

        void LateUpdate()
        {
            SubscribeDisplay();
#if UNITY_ANDROID && !UNITY_EDITOR
            bool presentNow = OVRPlugin.userPresent;
            if (presentNow && !lastUserPresent && unmounted)
            {
                unmounted = false;
                if (placedWithTracking)
                {
                    ignoreRecenterUntil = Time.unscaledTime + MountRecenterSuppressionSeconds;
                    settledAnchorFrames = 0;
                    trackingReadySince = -1f;
                    mountCheckPending = true;
                }
            }
            lastUserPresent = presentNow;

#if ABPLAYER_PICO
            // Some OpenXR runtimes expose a rendered eye pose before the input
            // device advertises full tracking/focus. Do not strand the menu at
            // its authored floor height while waiting for those flags.
            if (firstPlacementDeadline < 0f && OVRManager.hasVrFocus)
                firstPlacementDeadline = Time.unscaledTime + OriginFallbackSeconds;
            if (!placedWithTracking && !provisionalPlacement && CenterEye && panel && rig && rig.HasEyeSample &&
                firstPlacementDeadline >= 0f && OVRManager.hasVrFocus && OVRManager.hasInputFocus &&
                Time.unscaledTime >= firstPlacementDeadline && !IsTrackingSettled())
            {
                provisionalPlacement = true;
                RepositionPanel();
                Debug.LogWarning($"[ABPlayerRig] Initial panel from rendered eye {CenterEye.position}, panel={panel.position}, " +
                    $"anchors={rigHasUpdated} present={presentNow} vr={OVRManager.hasVrFocus} input={OVRManager.hasInputFocus} " +
                    $"position={OVRPlugin.GetNodePositionTracked(OVRPlugin.Node.Head)} rotation={OVRPlugin.GetNodeOrientationValid(OVRPlugin.Node.Head)}");
            }
#endif
            if (placedWithTracking)
            {
                var posCtrl = CommonData.GetPositionController();
                if (posCtrl && posCtrl.isAdjustingPosition) userMovedPanel = true;
            }
            if (mountCheckPending && !unmounted && CenterEye && panel && IsTrackingSettled())
            {
                mountCheckPending = false;
                bool inPano = MyVulkanSurfacePlugin.Instance != null && MyVulkanSurfacePlugin.Instance.IsPanoMode.Value;
                if (!placedWithTracking)
                {
                    recenterPending = true;
                }
                else if (!inPano && panel.gameObject.activeInHierarchy)
                {
                    Vector3 toPanel = panel.position - CenterEye.position;
                    float dist = toPanel.magnitude;
                    bool behindUser = dist > 1e-2f && Vector3.Dot(CenterEye.forward, toPanel / dist) < 0f;
                    if (dist > MaxReasonablePanelDistance || (!userMovedPanel && behindUser))
                        recenterPending = true;
                }
            }
            // On OpenXR cold start, OVRPlugin.userPresent can lag behind valid 6DoF head tracking;
            // once head tracking is settled on first launch, immediately clear unmounted and anchor.
            if (!placedWithTracking && unmounted && HasTrackedHeadPose() && IsTrackingSettled())
            {
                unmounted = false;
            }
#endif
            if ((placedWithTracking && !recenterPending) || unmounted) return;
            if (!CenterEye || !panel) return;

#if UNITY_ANDROID && !UNITY_EDITOR
            // Read the rig after consecutive settled eye updates so initial placement uses a real 6DoF FloorLevel pose.
            if (!HasTrackedHeadPose())
                return;
            if (!placedWithTracking && !IsTrackingSettled())
                return;
#endif
            RepositionPanel();
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            Debug.Log($"[ABPlayerRig] Tracked panel eye={CenterEye.position}, forward={CenterEye.forward} panel={panel.position}");
#endif
            placedWithTracking = true;
            recenterPending = false;
        }

        void OnDisable()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            if (rig) rig.UpdatedAnchors -= OnRigUpdated;
            rigHasUpdated = false;
            settledAnchorFrames = 0;
            trackingReadySince = -1f;
            mountCheckPending = false;
#endif
            OVRManager.HMDUnmounted -= OnHeadsetUnmounted;
            OVRManager.HMDMounted -= OnHeadsetMounted;
            if (display != null) display.RecenteredPose -= RecenterPoseEventHandler;
            display = null;
        }

#if UNITY_ANDROID && !UNITY_EDITOR
        void OnRigUpdated(OVRCameraRig _)
        {
            rigHasUpdated = true;
#if ABPLAYER_PICO
            if ((!unmounted || !placedWithTracking) && CenterEye && HasTrackedHeadPose())
#else
            if (!unmounted && CenterEye && HasTrackedHeadPose())
#endif
            {
                if (trackingReadySince < 0f) trackingReadySince = Time.unscaledTime;
                if (CenterEye.position.sqrMagnitude > 1e-4f)
                {
#if ABPLAYER_PICO
                    // The rig publishes both Update and onBeforeRender samples.
                    // A single display frame can only count once towards placement.
                    if (lastSettledAnchorFrame == Time.frameCount) return;
                    lastSettledAnchorFrame = Time.frameCount;
#endif
                    if (settledAnchorFrames < RequiredSettledAnchorFrames) settledAnchorFrames++;
                }
                else if (Time.unscaledTime - trackingReadySince >= OriginFallbackSeconds)
                {
                    settledAnchorFrames = RequiredSettledAnchorFrames;
                }
                else
                {
                    settledAnchorFrames = 0;
                }
            }
            else
            {
                settledAnchorFrames = 0;
                trackingReadySince = -1f;
            }
        }
#endif
        void OnHeadsetUnmounted()
        {
            unmounted = true;
            recenterPending = false;
#if UNITY_ANDROID && !UNITY_EDITOR
            settledAnchorFrames = 0;
            trackingReadySince = -1f;
            mountCheckPending = false;
#endif
        }
        void OnHeadsetMounted()
        {
            unmounted = false;
            ignoreRecenterUntil = Time.unscaledTime + MountRecenterSuppressionSeconds;
#if UNITY_ANDROID && !UNITY_EDITOR
            settledAnchorFrames = 0;
            trackingReadySince = -1f;
            mountCheckPending = true;
#endif
        }

        internal void RecenterPoseEventHandler()
        {
            if (AcceptsRecenter) recenterPending = true;
        }

        internal bool AcceptsRecenter => placedWithTracking && !unmounted && Time.unscaledTime >= ignoreRecenterUntil;

        public void RepositionPanel()
        {
            if (!CenterEye || !panel) return;
            if (panel.parent != null) panel.SetParent(null, true);
            if (ABPlayer.Interaction.CommonData.IsPanelGrabActive) ABPlayer.Interaction.CommonData.CancelPanelInteraction();
            SizeController.CancelPendingReturn();
            ABPlayer.Interaction.CommonData.GetPositionController()?.CancelDistanceReturn();
            float targetDist = ScreenSpatialLimits.ClampDistance(
                ScreenSpatialLimits.DefaultDistance, FixedVenueAdapter.EffectiveFreeScreenMaxDistance);
            var position = ScreenSpatialLimits.ComputePlacementPosition(CenterEye, targetDist);
            panel.SetPositionAndRotation(position, FacingRotation(CenterEye, position));
            panel.localScale = Vector3.one * ScreenSpatialLimits.ScaleAtDistance(
                targetDist, ScreenSpatialLimits.DefaultScaleFraction);
            FixedVenueAdapter.OnRecenter();
            if (FixedVenueAdapter.IsSeated) FixedVenueAdapter.Current?.AlignControls();
            MyVulkanSurfacePlugin.Instance?.HandleScreenTransformUpdated();
#if UNITY_ANDROID && !UNITY_EDITOR
            userMovedPanel = false;
#endif
        }

        public static bool RescueFreeScreen()
        {
            if (FixedVenueAdapter.IsSeated)
            {
                VirtualEnvironmentManager.Instance?.RefreshAnchorToCurrentViewer();
                return true;
            }
            var scene = Relighted.Instance;
            var uiParent = scene && scene.uIParentTransform ? scene.uIParentTransform : CommonData.GetUIParent();
            var eye = ScreenCurvature.ResolveEyeTransform();
            if (!uiParent || !eye) return false;
            if (uiParent.parent != null) uiParent.SetParent(null, true);
            if (CommonData.IsPanelGrabActive) CommonData.CancelPanelInteraction();
            SizeController.CancelPendingReturn();
            CommonData.GetPositionController()?.CancelDistanceReturn();
            float targetDist = ScreenSpatialLimits.ClampDistance(
                ScreenSpatialLimits.DefaultDistance, FixedVenueAdapter.EffectiveFreeScreenMaxDistance);
            Vector3 pos = ScreenSpatialLimits.ComputePlacementPosition(eye, targetDist);
            uiParent.SetPositionAndRotation(pos, FacingRotation(eye, pos));
            uiParent.localScale = Vector3.one * ScreenSpatialLimits.ScaleAtDistance(
                targetDist, ScreenSpatialLimits.DefaultScaleFraction);
            MyVulkanSurfacePlugin.Instance?.HandleScreenTransformUpdated();
            UIController.GetInstance()?.RefreshHiddenHandles();
            return true;
        }

        internal static Quaternion FacingRotation(Transform eye, Vector3 position) =>
            FacingRotation(position - eye.position, eye.rotation);

        internal static Quaternion FacingRotation(Vector3 facing, Quaternion headRotation)
        {
            if (facing.sqrMagnitude < 1e-6f) facing = headRotation * Vector3.forward;
            if (facing.sqrMagnitude < 1e-6f) facing = Vector3.forward;
            Vector3 headForward = headRotation * Vector3.forward;
            Vector3 headUp = headRotation * Vector3.up;
            float headUpDot = Vector3.Dot(headForward, Vector3.up);
            float lookUpDot = Vector3.Dot(facing.normalized, Vector3.up);
            float a = Mathf.Clamp01((headUpDot - .906f) / .094f + .8f);
            float b = Mathf.Clamp(2f * (.906f - lookUpDot), -.2f, 1f);
            var withHeadRoll = Quaternion.LookRotation(facing, headUp);
            var upright = Mathf.Abs(lookUpDot) > .99999f ? withHeadRoll : Quaternion.LookRotation(facing, Vector3.up);
            return Quaternion.Lerp(upright, withHeadRoll, Mathf.Clamp01(a - b));
        }
    }
}
