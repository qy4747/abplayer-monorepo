using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Events;
using TMPro;
using Oculus.Interaction;
#pragma warning disable 0618
namespace ABPlayer.Interaction
{
    public class CommonData : UnityEngine.MonoBehaviour
    {
        public Oculus.Interaction.HandActiveState leftHandActiveState;
        public Oculus.Interaction.HandActiveState rightHandActiveState;
        public Oculus.Interaction.RayInteractor leftHandRayInteractor;
        public Oculus.Interaction.RayInteractor rightHandRayInteractor;
        public Oculus.Interaction.RayInteractor leftControllerRayInteractor;
        public Oculus.Interaction.RayInteractor rightControllerRayInteractor;
        public UnityEngine.Transform leftControllerRaycasterCursorVisual;
        public UnityEngine.Transform rightControllerRaycasterCursorVisual;
        public UnityEngine.Transform leftHandRaycasterCursorVisual;
        public UnityEngine.Transform rightHandRaycasterCursorVisual;
        public UnityEngine.UI.Image PositionControllerBarImage;
        public UnityEngine.UI.Image SizeControllerBarImage;
        public Oculus.Interaction.Input.Hand leftHand;
        public Oculus.Interaction.Input.Hand rightHand;
        public UnityEngine.Transform UIParent;
        public ABPlayer.Interaction.InputDetector inputDetector;
        public Oculus.Interaction.Input.Controller leftController;
        public Oculus.Interaction.Input.Controller rightController;
        public PositionController positionController;
        public ABPlayer.UIController uIController;
        public UnityEngine.UI.Slider videoProgressSlider;
        public VideoProgressController videoProgressController;
        public PanoModeController panoModeController;

        private static CommonData _instance;
        [System.NonSerialized] private OVRCameraRig _cachedCameraRig;
        private static MonoBehaviour grabOwner;
        private static RayInteractable grabSurface;
        private static RayInteractor grabRay;
        private static Transform directGrab;
#if UNITY_EDITOR
        private static Ray? verificationRay;
#endif

        public static bool IsPanelGrabActive => grabOwner != null;

#if ABPLAYER_PICO
        static Transform ActiveTransformingPanel()
        {
            // The panel can keep moving after release until the elastic return finishes.
            var panel = grabOwner is PositionController move ? move.UIParent :
                grabOwner is SizeController resize ? resize.UIParent : SizeController.ReturningPanel;
            if (!panel && _instance && _instance.positionController && _instance.positionController.IsReturningPosition)
                panel = _instance.positionController.UIParent;
            return panel;
        }

        public static bool IsAnyPanelTransforming => ActiveTransformingPanel() != null;

        public static bool IsTransformingPanel(Transform content)
        {
            var panel = ActiveTransformingPanel();
            return panel && content && content.IsChildOf(panel);
        }
#endif

        public static CommonData Instance => EnsureInstance();

        public void SetRayOriginAndDirection(Vector3 origin, Vector3 direction)
        {
#if UNITY_EDITOR
            if (!Application.isPlaying && direction.sqrMagnitude > 1e-6f)
                verificationRay = new Ray(origin, direction.normalized);
#endif
        }

        public static bool TryBeginPanelGrab(MonoBehaviour owner, InteractableUnityEventWrapper wrapper,
            Transform directHand, out Ray ray) =>
            TryBeginPanelGrabSurface(owner, wrapper != null ? wrapper.GetComponent<RayInteractable>() : null, directHand, out ray);

        public static bool TryBeginPanelGrabSurface(MonoBehaviour owner, RayInteractable surface,
            Transform directHand, out Ray ray)
        {
            ray = default;
            if (owner == null || grabOwner != null) return false;
            RayInteractor selecting = null;
            if (directHand == null && surface != null && Application.isPlaying)
            {
                foreach (var interactor in surface.SelectingInteractors)
                {
                    selecting = interactor;
                    break;
                }
            }
            grabOwner = owner;
            grabSurface = surface;
            grabRay = selecting;
            directGrab = directHand;
            if (TryGetPanelRay(owner, out ray))
            {
                SizeController.CancelPendingReturn();
                return true;
            }
            ReleasePanelGrab(owner);
            return false;
        }

        public static bool TryGetPanelRay(MonoBehaviour owner, out Ray ray)
        {
            ray = default;
            if (grabOwner != owner || owner == null) return false;
            if (directGrab != null)
            {
                ray = new Ray(directGrab.position, directGrab.forward);
                return true;
            }
#if UNITY_EDITOR
            if (!Application.isPlaying && verificationRay.HasValue)
            {
                ray = verificationRay.Value;
                return true;
            }
#endif
            if (grabRay == null || !grabRay.isActiveAndEnabled || grabSurface == null ||
                !grabSurface.isActiveAndEnabled || !grabSurface.HasSelectingInteractor(grabRay)) return false;
            ray = grabRay.Ray;
            return ray.direction.sqrMagnitude > 1e-6f;
        }

        public static void ReleasePanelGrab(MonoBehaviour owner)
        {
            if (grabOwner != owner) return;
            grabOwner = null;
            grabSurface = null;
            grabRay = null;
            directGrab = null;
        }

        internal static void CancelPanelInteraction()
        {
            if (grabOwner is SizeController size) size.StopAdjustingSize();
            else if (grabOwner is PositionController position) position.StopAdjustingPosition();
            else if (grabOwner is ABPlayer.CatalogDetailDrawer drawer) drawer.StopCommentDrag();
            if (grabOwner) ReleasePanelGrab(grabOwner);
            GetVideoProgressController()?.CancelSliderInteraction();
            GetPanoModeController()?.CancelSliderInteraction();
        }

        public Vector2 ThumbstickAxis
        {
            get
            {
                try
                {
                    Vector2 primary = OVRInput.Get(OVRInput.Axis2D.PrimaryThumbstick, OVRInput.Controller.LTouch);
                    Vector2 secondary = OVRInput.Get(OVRInput.Axis2D.PrimaryThumbstick, OVRInput.Controller.RTouch);
                    return secondary.sqrMagnitude >= primary.sqrMagnitude ? secondary : primary;
                }
                catch
                {
                    return Vector2.zero;
                }
            }
        }

        private static CommonData EnsureInstance()
        {
            if (_instance == null)
                _instance = UnityEngine.Object.FindFirstObjectByType<CommonData>();
            return _instance;
        }

        private void Awake()
        {
            _instance = this;
        }

        private static bool IsHandActive(CommonData inst, bool left)
        {
#if ABPLAYER_PICO
            var rig = GetOVRCameraRig();
            var pinch = rig ? (left ? rig.leftPinch : rig.rightPinch) : null;
            return pinch && pinch.Active;
#else
            var state = left ? inst.leftHandActiveState : inst.rightHandActiveState;
            if (state == null || !Application.isPlaying) return false;
            try
            {
                return state.Active;
            }
            catch
            {
                return false;
            }
#endif
        }

        public static Transform getCurrentRayIntertactorSelectingTransform()
        {
            CommonData inst = EnsureInstance();
            if (inst == null) return null;

            if (IsHandActive(inst, false) &&
                inst.rightHandRayInteractor != null && inst.rightHandRayInteractor.State == Oculus.Interaction.InteractorState.Select)
                return inst.rightHandRayInteractor.transform;

            if (IsHandActive(inst, true) &&
                inst.leftHandRayInteractor != null && inst.leftHandRayInteractor.State == Oculus.Interaction.InteractorState.Select)
                return inst.leftHandRayInteractor.transform;

            if (inst.rightControllerRayInteractor != null && inst.rightControllerRayInteractor.State == Oculus.Interaction.InteractorState.Select)
                return inst.rightControllerRayInteractor.transform;

            if (inst.leftControllerRayInteractor != null && inst.leftControllerRayInteractor.State == Oculus.Interaction.InteractorState.Select)
                return inst.leftControllerRayInteractor.transform;

            if (inst.rightControllerRayInteractor != null && inst.rightControllerRayInteractor.State == Oculus.Interaction.InteractorState.Hover)
                return inst.rightControllerRayInteractor.transform;

            if (inst.leftControllerRayInteractor != null && inst.leftControllerRayInteractor.State == Oculus.Interaction.InteractorState.Hover)
                return inst.leftControllerRayInteractor.transform;

            if (inst.rightControllerRayInteractor != null)
                return inst.rightControllerRayInteractor.transform;
            if (inst.leftControllerRayInteractor != null)
                return inst.leftControllerRayInteractor.transform;
            if (inst.rightHandRayInteractor != null)
                return inst.rightHandRayInteractor.transform;
            if (inst.leftHandRayInteractor != null)
                return inst.leftHandRayInteractor.transform;

            return inst.transform;
        }

        public static Transform getCurrentRaycasterCursorVisual()
        {
            CommonData inst = EnsureInstance();
            if (inst == null) return null;
            if (grabOwner != null)
            {
                if (grabRay == null) return null;
                if (grabRay == inst.rightHandRayInteractor) return inst.rightHandRaycasterCursorVisual;
                if (grabRay == inst.leftHandRayInteractor) return inst.leftHandRaycasterCursorVisual;
                if (grabRay == inst.rightControllerRayInteractor) return inst.rightControllerRaycasterCursorVisual;
                if (grabRay == inst.leftControllerRayInteractor) return inst.leftControllerRaycasterCursorVisual;
                return null;
            }

            if (IsHandActive(inst, false) &&
                inst.rightHandRayInteractor != null && inst.rightHandRayInteractor.State == Oculus.Interaction.InteractorState.Select)
                return inst.rightHandRaycasterCursorVisual;

            if (IsHandActive(inst, true) &&
                inst.leftHandRayInteractor != null && inst.leftHandRayInteractor.State == Oculus.Interaction.InteractorState.Select)
                return inst.leftHandRaycasterCursorVisual;

            if (inst.rightControllerRayInteractor != null && inst.rightControllerRayInteractor.State == Oculus.Interaction.InteractorState.Select)
                return inst.rightControllerRaycasterCursorVisual;

            if (inst.leftControllerRayInteractor != null && inst.leftControllerRayInteractor.State == Oculus.Interaction.InteractorState.Select)
                return inst.leftControllerRaycasterCursorVisual;

#if ABPLAYER_PICO
            if (IsHandActive(inst, false) && inst.rightHandRayInteractor && inst.rightHandRayInteractor.State == InteractorState.Hover)
                return inst.rightHandRaycasterCursorVisual;
            if (IsHandActive(inst, true) && inst.leftHandRayInteractor && inst.leftHandRayInteractor.State == InteractorState.Hover)
                return inst.leftHandRaycasterCursorVisual;
#endif
            return inst.rightControllerRaycasterCursorVisual != null
                ? inst.rightControllerRaycasterCursorVisual
                : inst.leftControllerRaycasterCursorVisual;
        }

        public static Transform getLeftHandTransform()
        {
            CommonData inst = EnsureInstance();
            return (inst != null && inst.leftHandRayInteractor != null) ? inst.leftHandRayInteractor.transform : null;
        }

        public static Transform getRightHandTransform()
        {
            CommonData inst = EnsureInstance();
            return (inst != null && inst.rightHandRayInteractor != null) ? inst.rightHandRayInteractor.transform : null;
        }

        public static Transform getLeftControllerTransform()
        {
            CommonData inst = EnsureInstance();
            return (inst != null && inst.leftControllerRayInteractor != null) ? inst.leftControllerRayInteractor.transform : null;
        }

        public static Transform getRightControllerTransform()
        {
            CommonData inst = EnsureInstance();
            return (inst != null && inst.rightControllerRayInteractor != null) ? inst.rightControllerRayInteractor.transform : null;
        }

        public static Oculus.Interaction.Input.Hand getLeftHand() => EnsureInstance()?.leftHand;
        public static Oculus.Interaction.Input.Hand getRightHand() => EnsureInstance()?.rightHand;
        public static Oculus.Interaction.Input.Controller getLeftController() => EnsureInstance()?.leftController;
        public static Oculus.Interaction.Input.Controller getRightController() => EnsureInstance()?.rightController;
        public static UnityEngine.UI.Image GetPositionControllerBarImage() => EnsureInstance()?.PositionControllerBarImage;
        public static UnityEngine.UI.Image GetSizeControllerBarImage() => EnsureInstance()?.SizeControllerBarImage;
        public static Transform GetUIParent() => EnsureInstance()?.UIParent;
        public static InputDetector GetInputDetector() => EnsureInstance()?.inputDetector;
        public static PositionController GetPositionController() => EnsureInstance()?.positionController;
        public static ABPlayer.UIController GetUIController() => EnsureInstance()?.uIController;
        public static UnityEngine.UI.Slider GetVideoProgressSlider() => EnsureInstance()?.videoProgressSlider;
        public static VideoProgressController GetVideoProgressController() => EnsureInstance()?.videoProgressController;
        public static PanoModeController GetPanoModeController() => EnsureInstance()?.panoModeController;

        public static OVRCameraRig GetOVRCameraRig()
        {
            CommonData inst = EnsureInstance();
            if (inst == null) return UnityEngine.Object.FindFirstObjectByType<OVRCameraRig>();
            if (inst._cachedCameraRig == null)
                inst._cachedCameraRig = UnityEngine.Object.FindFirstObjectByType<OVRCameraRig>();
            return inst._cachedCameraRig;
        }
    }

    public static class ScreenSpatialLimits
    {
        public const float MinScale = ScreenCurvatureRules.MinPanelScale;
        public const float MaxScaleFraction = ScreenCurvatureRules.MaxPanelScaleFraction;
        public const float MinDistance = ScreenCurvatureRules.MinPanelDistance;
        public const float MaxDistance = ScreenCurvatureRules.MaxPanelDistance;
#if ABPLAYER_PICO
        // Increase the initial convergence distance without shrinking the visible UI.
        public const float DefaultDistance = 1.7f;
        public const float DefaultScale = 0.58f * DefaultDistance / 1.15f;
#else
        public const float DefaultDistance = 1.15f;
        public const float DefaultScale = 0.58f;
#endif
        public const float DefaultVerticalDrop = 0.06f;
        public const float MaxPlacementUpPitchDegrees = 6.0f;
        public const float MaxPlacementDownPitchDegrees = 4.0f;

        public static float DefaultScaleFraction => ScaleFraction(DefaultDistance, DefaultScale);

        public static UnityEngine.Vector3 ComputePlacementPosition(UnityEngine.Transform eye, float distance = DefaultDistance)
        {
            float dist = ClampDistance(distance);
            if (!eye) return new UnityEngine.Vector3(0f, -DefaultVerticalDrop, dist);
            UnityEngine.Vector3 fwd = eye.forward;
            if (fwd.sqrMagnitude < 1e-6f) fwd = UnityEngine.Vector3.forward;
            else fwd.Normalize();
            float maxSinUp = Mathf.Sin(MaxPlacementUpPitchDegrees * Mathf.Deg2Rad);
            float minSinDown = -Mathf.Sin(MaxPlacementDownPitchDegrees * Mathf.Deg2Rad);
            if (fwd.y > maxSinUp || fwd.y < minSinDown)
            {
                UnityEngine.Vector3 horiz = new UnityEngine.Vector3(fwd.x, 0f, fwd.z);
                if (horiz.sqrMagnitude < 1e-6f) horiz = UnityEngine.Vector3.forward;
                else horiz.Normalize();
                float clampedSin = Mathf.Clamp(fwd.y, minSinDown, maxSinUp);
                float clampedCos = Mathf.Sqrt(Mathf.Max(0f, 1f - clampedSin * clampedSin));
                fwd = horiz * clampedCos + UnityEngine.Vector3.up * clampedSin;
            }
            return eye.position + fwd * dist - UnityEngine.Vector3.up * DefaultVerticalDrop;
        }

        public static float ClampDistance(float distance) => ClampDistance(distance, MaxDistance);

        public static float ClampDistance(float distance, float maxDistance) =>
            ScreenCurvatureRules.ClampPanelDistance(distance, maxDistance, DefaultDistance);

        public static void GetScaleRangeForDistance(float distance, out float minScale, out float referenceScale) =>
            ScreenCurvatureRules.GetPanelScaleRange(distance, out minScale, out referenceScale);

        public static float MaxScaleForDistance(float distance) =>
            ScreenCurvatureRules.ComputeMaxPanelScale(distance);

        public static float ScaleFraction(float distance, float scale) =>
            ScreenCurvatureRules.ComputePanelScaleFraction(distance, scale);

        public static float ScaleAtDistance(float distance, float fraction) =>
            ScreenCurvatureRules.ComputePanelScaleAtDistance(distance, fraction);
    }
}

namespace ABPlayer.Interaction
{
    public static class CommonMath
    {
        public static float SafeNumber(float value, float fallback = 0f)
        {
            return (float.IsNaN(value) || float.IsInfinity(value)) ? fallback : value;
        }

        public static UnityEngine.Vector3 SafeVector3(UnityEngine.Vector3 value)
        {
            if (float.IsNaN(value.x) || float.IsInfinity(value.x) ||
                float.IsNaN(value.y) || float.IsInfinity(value.y) ||
                float.IsNaN(value.z) || float.IsInfinity(value.z))
            {
                return UnityEngine.Vector3.zero;
            }
            return value;
        }

        public static UnityEngine.Quaternion SafeQuaternion(UnityEngine.Quaternion q)
        {
            if (float.IsNaN(q.x) || float.IsInfinity(q.x) ||
                float.IsNaN(q.y) || float.IsInfinity(q.y) ||
                float.IsNaN(q.z) || float.IsInfinity(q.z) ||
                float.IsNaN(q.w) || float.IsInfinity(q.w))
            {
                return UnityEngine.Quaternion.identity;
            }
            float magSq = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
            if (magSq < 1e-6f)
                return UnityEngine.Quaternion.identity;
            return UnityEngine.Quaternion.Normalize(q);
        }
    }
}
