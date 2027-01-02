using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Events;
using TMPro;
using ABPlayer.Interaction;

namespace ABPlayer
{
    [DefaultExecutionOrder(50)]
    public class PositionController : UnityEngine.MonoBehaviour
    {
        public enum DraggingMode : int
        {
            MultiTouch = 0,
            RayInteractor = 1,
            None = 2,
        }

        public UnityEngine.Transform UIParent;
        public UnityEngine.Transform CenterEye;
        public float distanceStretchInputRatio;
        public float distanceScaleOvershootRatio;
        public float distanceReturnDuration;
        public float grabDistanceTransitionDuration;
        public Oculus.Interaction.InteractableUnityEventWrapper positionControllerInteractable;
        public bool isAdjustingPosition;
        public UnityEngine.CanvasGroup positionControllerCanvasGroup;

        [System.NonSerialized] public UnityEngine.Transform hand;
        [System.NonSerialized] private DraggingMode currentDraggingMode = DraggingMode.None;
        [System.NonSerialized] private float dragScaleFraction;
        [System.NonSerialized] private float distanceScaleMultiplier = 1f;
        [System.NonSerialized] private bool isReturningPosition;
#if ABPLAYER_PICO
        internal bool IsReturningPosition => isReturningPosition;
#endif
        [System.NonSerialized] private float returnStartMultiplier = 1f;
        [System.NonSerialized] private float returnStartScale = 1f;
        [System.NonSerialized] private float returnTargetScale = 1f;
        [System.NonSerialized] private Vector3 returnStartPosition;
        [System.NonSerialized] private Vector3 returnTargetPosition;
        [System.NonSerialized] private float returnElapsed;
        [System.NonSerialized] private bool isGrabDistanceTransitionActive;
        [System.NonSerialized] private float grabDistanceTransitionElapsed;
        [System.NonSerialized] private Vector3 grabPositionCorrectionOffset;
        [System.NonSerialized] private float grabScaleCorrectionOffset;
        [System.NonSerialized] private Vector3 prevHandPosition;
        [System.NonSerialized] private Vector3 prevCenterEyePosition;
        [System.NonSerialized] private Vector3 worldTargetPosition;
        [System.NonSerialized] private Quaternion headRotationAtDragStart = Quaternion.identity;
        [System.NonSerialized] private Quaternion stablizedAxisRotation = Quaternion.identity;
        [System.NonSerialized] private Quaternion grabRotationOffset = Quaternion.identity;
        [System.NonSerialized] private float grabRotationBlend;
        [System.NonSerialized] private Vector3 prevGrabPanelDir = Vector3.forward;
        [System.NonSerialized] private float prevGrabPanelDist = 1f;
        [System.NonSerialized] private int fixedUpdateCount;
        [System.NonSerialized] private readonly List<Quaternion> headRotations = new List<Quaternion>(12);
        [System.NonSerialized] private bool headIsMoving;
        [System.NonSerialized] private FillAnimationComponent fillAnimation;
        [System.NonSerialized] private ScaleAnimationComponent scaleAnimation;
        [System.NonSerialized] private LocalPositionAnimationComponent localPositionAnimation;
        [System.NonSerialized] private ABPlayer.UIController uiController;
        [System.NonSerialized] private bool isSubscribedToUIController;
        [System.NonSerialized] private bool isAdjustingSize;
        readonly List<SizeController> hoveredCorners = new(2);
        SizeController desiredCorner, drawnCorner, lastCorner;
        bool centerHovered, centerLast;
        Coroutine handoff;
        const float HoverLeadSeconds = 0.05f;

        private const float RayInteractorGain = 3.5f;
        private const float MultiTouchGain = 7.0f;
        private const float RayDepthRate = 4.5f;
        private const float MultiTouchDepthRate = 7.0f;
        private const float MinGainDistance = 0.6f;
        private const float HorizontalAlignedAngle = 6.0f;
        private const float HorizontalAlignmentBlendAngle = 14.0f;
        private const float PositionLerpSpeed = 10f;
        private const float ThumbstickDeadzone = 0.12f;
        [SerializeField, Min(0)] float ThumbstickDistanceSpeedScale = 2.4f;
        [SerializeField, Min(0)] float ThumbstickMinSpeed = 1.8f;
        [SerializeField, Min(0)] float ThumbstickMaxSpeed = 6f;

        private float EffectiveMaxDistance => FixedVenueAdapter.EffectiveFreeScreenMaxDistance;
        private float MinimumDistanceMargin => ScreenSpatialLimits.MinDistance * Mathf.Clamp(distanceStretchInputRatio, 0f, 0.3f);
        private float MaximumDistanceMargin => EffectiveMaxDistance * Mathf.Clamp(distanceStretchInputRatio, 0f, 0.5f);

        private void Awake()
        {
            fillAnimation = GetComponent<FillAnimationComponent>();
            scaleAnimation = GetComponent<ScaleAnimationComponent>();
            localPositionAnimation = GetComponent<LocalPositionAnimationComponent>();
            if (localPositionAnimation && fillAnimation && fillAnimation.targetImage)
                localPositionAnimation.AnimateCanvas(fillAnimation.targetImage.canvas);
        }

        internal static bool HasPersistentTarget(UnityEventBase evt, UnityEngine.Object target)
        {
            if (evt == null || target == null) return false;
            int count = evt.GetPersistentEventCount();
            for (int i = 0; i < count; i++)
                if (evt.GetPersistentTarget(i) == target) return true;
            return false;
        }

        private void OnEnable()
        {
            if (positionControllerInteractable != null)
            {
                if (!HasPersistentTarget(positionControllerInteractable.WhenSelect, this))
                {
                    positionControllerInteractable.WhenSelect.RemoveListener(StartAdjustingPositionRayInteractor);
                    positionControllerInteractable.WhenSelect.AddListener(StartAdjustingPositionRayInteractor);
                }
                if (!HasPersistentTarget(positionControllerInteractable.WhenUnselect, this))
                {
                    positionControllerInteractable.WhenUnselect.RemoveListener(StopAdjustingPosition);
                    positionControllerInteractable.WhenUnselect.AddListener(StopAdjustingPosition);
                }
                if (!HasPersistentTarget(positionControllerInteractable.WhenHover, this))
                {
                    positionControllerInteractable.WhenHover.RemoveListener(Hover);
                    positionControllerInteractable.WhenHover.AddListener(Hover);
                }
                if (!HasPersistentTarget(positionControllerInteractable.WhenUnhover, this))
                {
                    positionControllerInteractable.WhenUnhover.RemoveListener(UnHover);
                    positionControllerInteractable.WhenUnhover.AddListener(UnHover);
                }
            }
            SubscribeToUIController();
        }

        private void OnDisable()
        {
            if (handoff != null) StopCoroutine(handoff);
            handoff = null;
            if (drawnCorner) drawnCorner.Draw(false, true);
            if (lastCorner) ApplyCorner(lastCorner, false, true);
            desiredCorner = drawnCorner = lastCorner = null;
            hoveredCorners.Clear();
            centerHovered = centerLast = false;
            CursorVisualController.ClearHovered(ABPlayer.Interaction.CommonData.GetPositionControllerBarImage());
            StopAdjustingPosition();
            if (positionControllerInteractable != null)
            {
                positionControllerInteractable.WhenSelect.RemoveListener(StartAdjustingPositionRayInteractor);
                positionControllerInteractable.WhenUnselect.RemoveListener(StopAdjustingPosition);
                positionControllerInteractable.WhenHover.RemoveListener(Hover);
                positionControllerInteractable.WhenUnhover.RemoveListener(UnHover);
            }
            UnsubscribeFromUIController();
            CancelDistanceReturn();
        }

        private void Start()
        {
            SubscribeToUIController();
        }

        private void SubscribeToUIController()
        {
            if (isSubscribedToUIController) return;
            if (uiController == null)
                uiController = ABPlayer.Interaction.CommonData.GetUIController();
            if (uiController != null)
            {
                uiController.OnControllerPositionsUpdated -= OnControllerPositionsUpdated;
                uiController.OnControllerPositionsUpdated += OnControllerPositionsUpdated;
                isSubscribedToUIController = true;
            }
        }

        private void UnsubscribeFromUIController()
        {
            if (!isSubscribedToUIController || uiController == null) return;
            uiController.OnControllerPositionsUpdated -= OnControllerPositionsUpdated;
            isSubscribedToUIController = false;
        }

        private void OnControllerPositionsUpdated()
        {
            if (localPositionAnimation == null)
                localPositionAnimation = GetComponent<LocalPositionAnimationComponent>();
            if (localPositionAnimation != null)
            {
                localPositionAnimation.SetBasePositionToCurrent();
            }
        }

        private void FixedUpdate()
        {
            fixedUpdateCount++;
            if (!isAdjustingPosition || CenterEye == null) return;
            if (fixedUpdateCount % 5 != 0) return;

            Quaternion headRot = CenterEye.rotation;
            float maxAngle = 0f;
            for (int i = 0; i < headRotations.Count; i++)
            {
                float angle = Quaternion.Angle(headRot, headRotations[i]);
                if (angle > maxAngle) maxAngle = angle;
            }
            if (maxAngle >= 15f) headIsMoving = true;
            else if (maxAngle <= 5f) headIsMoving = false;

            headRotations.Add(headRot);
            while (headRotations.Count > 10)
                headRotations.RemoveAt(0);
        }

        private void Update()
        {
            float dt = (Application.isPlaying && Time.unscaledDeltaTime > 0.0005f) ? Mathf.Min(Time.unscaledDeltaTime, 0.05f) : 0.05f;
            if (isReturningPosition)
                UpdateDistanceReturn(dt);

            if (!isAdjustingPosition || UIParent == null) return;
            if (CenterEye == null && Camera.main != null)
                CenterEye = Camera.main.transform;
            if (!ABPlayer.Interaction.CommonData.TryGetPanelRay(this, out Ray grabRay))
            {
                StopAdjustingPosition();
                return;
            }

            Vector3 handPos = grabRay.origin;
            Vector3 eyePos = CenterEye != null ? CenterEye.position : Vector3.zero;
            Quaternion eyeRot = CenterEye != null ? CenterEye.rotation : Quaternion.identity;
            Vector3 panelPos = UIParent.position;

            Vector3 deltaEye = eyePos - prevCenterEyePosition;
            Vector3 deltaHand = handPos - prevHandPosition;
            Vector3 relativeHandDelta = deltaHand - deltaEye;

            Vector3 eyeToPanel = panelPos - eyePos;
            Vector3 panelDir = eyeToPanel.sqrMagnitude > 1e-6f ? eyeToPanel : (eyeRot * Vector3.forward);
            Quaternion currentAxisRot = PlaceOnStart.FacingRotation(panelDir, eyeRot);
            Vector3 localHandDelta = Quaternion.Inverse(stablizedAxisRotation) * relativeHandDelta;

            float maxDist = EffectiveMaxDistance;
            float baseGain = currentDraggingMode == DraggingMode.MultiTouch ? MultiTouchGain : RayInteractorGain;
            float depthRate = currentDraggingMode == DraggingMode.MultiTouch ? MultiTouchDepthRate : RayDepthRate;

            float minRawDist = Mathf.Max(0.2f, ScreenSpatialLimits.MinDistance - 3f * MinimumDistanceMargin);
            float maxRawDist = maxDist + 3f * MaximumDistanceMargin;

            Vector3 targetLocal = Quaternion.Inverse(currentAxisRot) * (worldTargetPosition - prevCenterEyePosition);
            float prevZ = Mathf.Max(minRawDist, targetLocal.z);
            float nextZ = ScreenCurvatureRules.ComputeExponentialDragDistance(prevZ, localHandDelta.z, depthRate, minRawDist, maxRawDist);
            float radialRatio = nextZ / prevZ;
            float lateralGain = Mathf.Clamp(nextZ, MinGainDistance, maxDist) * baseGain;
            targetLocal.x = targetLocal.x * radialRatio + localHandDelta.x * lateralGain;
            targetLocal.y = targetLocal.y * radialRatio + localHandDelta.y * lateralGain;
            targetLocal.z = nextZ;
            worldTargetPosition = eyePos + currentAxisRot * targetLocal;

            float stickY = ReadThumbstickPushPullY();
            if (Mathf.Abs(stickY) > ThumbstickDeadzone)
            {
                float input = Mathf.Sign(stickY) * (Mathf.Abs(stickY) - ThumbstickDeadzone) / (1f - ThumbstickDeadzone);
                Vector3 eyeToTarget = worldTargetPosition - eyePos;
                float targetDist = eyeToTarget.magnitude;
                Vector3 radialDir = targetDist > 1e-4f ? (eyeToTarget / targetDist) : (eyeRot * Vector3.forward);
                float logSpeed = Mathf.Max(0.5f, ThumbstickDistanceSpeedScale * 0.55f);
                float nextDist = ScreenCurvatureRules.ComputeExponentialThumbstickDistance(
                    targetDist, input, logSpeed, dt, minRawDist, maxRawDist);
                worldTargetPosition = eyePos + radialDir * nextDist;
            }

            Vector3 rawOffset = ClampDistance(worldTargetPosition - eyePos, minRawDist, maxRawDist);
            worldTargetPosition = eyePos + rawOffset;

            Vector3 elasticOffset = ApplyElasticDistance(rawOffset);
            float targetScaleMult = GetDistanceScaleMultiplier(elasticOffset.magnitude);
            float posLerp = 1f - Mathf.Exp(-PositionLerpSpeed * dt);
            distanceScaleMultiplier = Mathf.Lerp(distanceScaleMultiplier, targetScaleMult, posLerp);

            prevHandPosition = handPos;
            prevCenterEyePosition = eyePos;

            float correctionWeight = 0f;
            bool transitionDone = false;
            if (isGrabDistanceTransitionActive)
            {
                float dur = grabDistanceTransitionDuration > 0.05f ? grabDistanceTransitionDuration : 0.22f;
                grabDistanceTransitionElapsed += dt;
                float t = Mathf.Clamp01(grabDistanceTransitionElapsed / dur);
                float smooth = t * t * (3f - 2f * t);
                correctionWeight = 1f - smooth;
                transitionDone = t >= 1f;
            }

            Vector3 clampedOffset = ClampDistance(rawOffset, ScreenSpatialLimits.MinDistance, maxDist);
            Vector3 targetPos = eyePos + clampedOffset + grabPositionCorrectionOffset * correctionWeight;
            UIParent.position = ABPlayer.Interaction.CommonMath.SafeVector3(
                Vector3.Lerp(UIParent.position, targetPos, posLerp));

            if (isGrabDistanceTransitionActive && transitionDone)
            {
                Vector3 snapped = eyePos + ClampDistance(UIParent.position - eyePos, ScreenSpatialLimits.MinDistance, maxDist);
                if ((snapped - UIParent.position).sqrMagnitude <= 2.5e-5f)
                    isGrabDistanceTransitionActive = false;
            }
            if (!isGrabDistanceTransitionActive)
            {
                UIParent.position = ABPlayer.Interaction.CommonMath.SafeVector3(
                    eyePos + ClampDistance(UIParent.position - eyePos, ScreenSpatialLimits.MinDistance, maxDist));
            }

            ApplyDragScaleRatio(correctionWeight, false);

            Vector3 updatedEyeToPanel = UIParent.position - eyePos;
            float curPanelDist = Mathf.Max(0.2f, updatedEyeToPanel.magnitude);
            Vector3 curPanelDir = updatedEyeToPanel.sqrMagnitude > 1e-6f ? (updatedEyeToPanel / curPanelDist) : prevGrabPanelDir;
            float angularTravel = Vector3.Angle(prevGrabPanelDir, curPanelDir);
            float radialTravel = Mathf.Abs(curPanelDist - prevGrabPanelDist) / Mathf.Max(0.5f, prevGrabPanelDist);
            prevGrabPanelDir = curPanelDir;
            prevGrabPanelDist = curPanelDist;
            grabRotationBlend = Mathf.Clamp01(grabRotationBlend + angularTravel / 10f + radialTravel * 1.25f);
            float rotBlendSmooth = grabRotationBlend * grabRotationBlend * (3f - 2f * grabRotationBlend);
            Quaternion baseDragRot = GetDragRotation(updatedEyeToPanel);
            Quaternion targetRot = Quaternion.Slerp(baseDragRot * grabRotationOffset, baseDragRot, rotBlendSmooth);
            float angle = Quaternion.Angle(UIParent.rotation, targetRot);
            float rotStep = Mathf.Clamp01((90f * dt) / Mathf.Max(angle, 10f));
            UIParent.rotation = ABPlayer.Interaction.CommonMath.SafeQuaternion(
                Quaternion.Slerp(UIParent.rotation, targetRot, rotStep));

            if (headIsMoving)
                stablizedAxisRotation = currentAxisRot;
        }

        private static float ReadThumbstickPushPullY()
        {
            if (!Application.isPlaying) return 0f;
            float best = 0f;
            var common = ABPlayer.Interaction.CommonData.Instance;
            if (common != null)
                best = common.ThumbstickAxis.y;
            try
            {
                float p = OVRInput.Get(OVRInput.Axis2D.PrimaryThumbstick).y;
                if (Mathf.Abs(p) > Mathf.Abs(best)) best = p;
                float s = OVRInput.Get(OVRInput.Axis2D.SecondaryThumbstick).y;
                if (Mathf.Abs(s) > Mathf.Abs(best)) best = s;
            }
            catch
            {
                // Ignore when OVRInput is inactive in Editor PlayMode
            }
            return best;
        }

        private Vector3 ClampDistance(Vector3 offset, float minDist, float maxDist)
        {
            float sqrMag = offset.sqrMagnitude;
            Vector3 dir = sqrMag > 1e-6f ? (offset / Mathf.Sqrt(sqrMag)) : (CenterEye != null ? CenterEye.forward : Vector3.forward);
            float dist = Mathf.Clamp(Mathf.Sqrt(sqrMag), minDist, maxDist);
            return dir * dist;
        }

        private Vector3 ApplyElasticDistance(Vector3 offset)
        {
            float dist = offset.magnitude;
            float clamped = ScreenSpatialLimits.ClampDistance(dist, EffectiveMaxDistance);
            if (Mathf.Approximately(dist, clamped)) return offset;

            float margin = dist < ScreenSpatialLimits.MinDistance ? MinimumDistanceMargin : MaximumDistanceMargin;
            float t = margin > 0f ? Mathf.Clamp01(Mathf.Abs(dist - clamped) / (3f * margin)) : 1f;
            float elasticDist = clamped + Mathf.Sign(dist - clamped) * margin * (1f - Mathf.Pow(1f - t, 3f));
            return ClampDistance(offset, elasticDist, elasticDist);
        }

        private Vector3 GetUncompressedOffset(Vector3 offset)
        {
            float dist = offset.magnitude;
            float clamped = ScreenSpatialLimits.ClampDistance(dist, EffectiveMaxDistance);
            if (Mathf.Approximately(dist, clamped)) return offset;

            float margin = dist < ScreenSpatialLimits.MinDistance ? MinimumDistanceMargin : MaximumDistanceMargin;
            float t = margin > 0f ? Mathf.Clamp01(Mathf.Abs(dist - clamped) / margin) : 0f;
            float uncompressedDist = clamped + Mathf.Sign(dist - clamped) * 3f * margin * (1f - Mathf.Pow(1f - t, 1f / 3f));
            return ClampDistance(offset, uncompressedDist, uncompressedDist);
        }

        private float GetDistanceScaleMultiplier(float dist)
        {
            float overshoot = Mathf.Clamp(distanceScaleOvershootRatio, 0f, 0.5f);
            if (overshoot <= 0f) return 1f;
            if (dist < ScreenSpatialLimits.MinDistance)
            {
                float margin = MinimumDistanceMargin;
                float t = margin > 0f ? Mathf.Clamp01((ScreenSpatialLimits.MinDistance - dist) / margin) : 0f;
                return 1f - t * overshoot;
            }
            float maxDist = EffectiveMaxDistance;
            if (dist > maxDist)
            {
                float margin = MaximumDistanceMargin;
                float t = margin > 0f ? Mathf.Clamp01((dist - maxDist) / margin) : 0f;
                return 1f + t * overshoot;
            }
            return 1f;
        }

        private void ApplyDragScaleRatio(float correctionWeight, bool ignoreCorrection)
        {
            if (UIParent == null || CenterEye == null) return;
            float currentDist = Vector3.Distance(CenterEye.position, UIParent.position);
            float baseScale = ScreenSpatialLimits.ScaleAtDistance(currentDist, dragScaleFraction);
            float scale = baseScale * distanceScaleMultiplier;
            if (!ignoreCorrection)
                scale += grabScaleCorrectionOffset * correctionWeight;
            scale = Mathf.Max(0.1f, ABPlayer.Interaction.CommonMath.SafeNumber(scale, baseScale));
            UIParent.localScale = Vector3.one * scale;
        }

        private Quaternion GetDragRotation(Vector3 cameraToPanel)
        {
            if (cameraToPanel.sqrMagnitude < 1e-6f)
                return UIParent != null ? UIParent.rotation : Quaternion.identity;

            Quaternion liveHeadRot = CenterEye ? CenterEye.rotation : headRotationAtDragStart;
            Vector3 horizontal = Vector3.ProjectOnPlane(cameraToPanel, Vector3.up);
            if (horizontal.sqrMagnitude <= 1e-4f)
                return PlaceOnStart.FacingRotation(cameraToPanel, liveHeadRot);

            float absPitchDeg = Mathf.Abs(Mathf.Atan2(cameraToPanel.y, horizontal.magnitude) * Mathf.Rad2Deg);
            if (absPitchDeg >= HorizontalAlignedAngle + HorizontalAlignmentBlendAngle)
                return PlaceOnStart.FacingRotation(cameraToPanel, liveHeadRot);

            Quaternion levelRot = Quaternion.LookRotation(horizontal, Vector3.up);
            if (absPitchDeg <= HorizontalAlignedAngle)
                return levelRot;

            float t = Mathf.Clamp01((absPitchDeg - HorizontalAlignedAngle) / HorizontalAlignmentBlendAngle);
            float smooth = t * t * (3f - 2f * t);
            return Quaternion.Slerp(levelRot, PlaceOnStart.FacingRotation(cameraToPanel, liveHeadRot), smooth);
        }

        private void UpdateDistanceReturn(float dt)
        {
            if (UIParent == null)
            {
                isReturningPosition = false;
                return;
            }
            float dur = Mathf.Max(0.01f, distanceReturnDuration);
            returnElapsed += dt;
            float t = Mathf.Clamp01(returnElapsed / dur);
            float eased = 1f - Mathf.Pow(1f - t, 3f);
            UIParent.position = ABPlayer.Interaction.CommonMath.SafeVector3(Vector3.Lerp(returnStartPosition, returnTargetPosition, eased));
            distanceScaleMultiplier = Mathf.Lerp(returnStartMultiplier, 1f, eased);
            float scale = Mathf.Lerp(returnStartScale, returnTargetScale, eased);
            UIParent.localScale = Vector3.one * Mathf.Max(0.1f, ABPlayer.Interaction.CommonMath.SafeNumber(scale, returnTargetScale));
            if (t >= 1f)
                isReturningPosition = false;
        }

        public void StartAdjustingPosition()
        {
            StartAdjustingPositionRayInteractor();
        }

        public void StartAdjustingPositionRayInteractor()
        {
            BeginAdjustingPosition(null, DraggingMode.RayInteractor);
        }

        private void BeginAdjustingPosition(Transform directHand, DraggingMode mode)
        {
            if (FixedVenueAdapter.IsSeated) return;
            if (!isActiveAndEnabled || isAdjustingSize || isAdjustingPosition || UIParent == null) return;
            if (!ABPlayer.Interaction.CommonData.TryBeginPanelGrab(this, positionControllerInteractable, directHand, out Ray ray)) return;
            CancelDistanceReturn();

            currentDraggingMode = mode;
            hand = directHand;
            if (!CenterEye && Camera.main) CenterEye = Camera.main.transform;

            Vector3 handPos = ray.origin;
            Vector3 eyePos = CenterEye != null ? CenterEye.position : Vector3.zero;
            Quaternion eyeRot = CenterEye != null ? CenterEye.rotation : Quaternion.identity;
            Vector3 panelPos = UIParent.position;

            prevHandPosition = handPos;
            prevCenterEyePosition = eyePos;

            Vector3 cameraToPanel = panelPos - eyePos;
            dragScaleFraction = ScreenSpatialLimits.ScaleFraction(cameraToPanel.magnitude, UIParent.localScale.x);

            Vector3 clampedStart = ClampDistance(cameraToPanel, ScreenSpatialLimits.MinDistance, EffectiveMaxDistance);
            grabPositionCorrectionOffset = cameraToPanel - clampedStart;
            float clampedTargetScale = ScreenSpatialLimits.ScaleAtDistance(clampedStart.magnitude, dragScaleFraction) * distanceScaleMultiplier;
            grabScaleCorrectionOffset = UIParent.localScale.x - clampedTargetScale;
            grabDistanceTransitionElapsed = 0f;
            isGrabDistanceTransitionActive = grabPositionCorrectionOffset.sqrMagnitude > 1e-6f || Mathf.Abs(grabScaleCorrectionOffset) > 1e-4f;

            Vector3 axisDir = cameraToPanel.sqrMagnitude > 1e-6f ? cameraToPanel : (eyeRot * Vector3.forward);
            headRotationAtDragStart = eyeRot;
            stablizedAxisRotation = PlaceOnStart.FacingRotation(axisDir, eyeRot);
            Quaternion startDragRot = GetDragRotation(cameraToPanel);
            grabRotationOffset = Quaternion.Inverse(startDragRot) * UIParent.rotation;
            grabRotationBlend = 0f;
            prevGrabPanelDist = Mathf.Max(0.2f, cameraToPanel.magnitude);
            prevGrabPanelDir = axisDir.normalized;
            headRotations.Clear();
            headIsMoving = false;
            fixedUpdateCount = 0;

            worldTargetPosition = eyePos + GetUncompressedOffset(cameraToPanel);
            isAdjustingPosition = true;
            Relighted.BeginControllerDragVisualDim();

            if (scaleAnimation == null) scaleAnimation = GetComponent<ScaleAnimationComponent>();
            if (scaleAnimation != null) scaleAnimation.ScaleToPressed();
            CursorVisualController.HideCurrentRaycasterCursorVisual();
        }

        public void StartAdjustingPositionMultiTouch(Transform grabHand)
        {
            if (grabHand != null) BeginAdjustingPosition(grabHand, DraggingMode.MultiTouch);
        }

        public void StopAdjustingPosition()
        {
            if (!isAdjustingPosition) return;
            isAdjustingPosition = false;
            Relighted.EndControllerDragVisualDim();
            currentDraggingMode = DraggingMode.None;
            isGrabDistanceTransitionActive = false;
            hand = null;

            if (scaleAnimation == null) scaleAnimation = GetComponent<ScaleAnimationComponent>();
            if (scaleAnimation != null) scaleAnimation.ScaleToOriginal();
            CursorVisualController.ShowCurrentRaycasterCursorVisual();
            ABPlayer.Interaction.CommonData.ReleasePanelGrab(this);

            if (UIParent != null && CenterEye != null)
            {
                Vector3 eyePos = CenterEye.position;
                returnStartPosition = UIParent.position;
                Vector3 clampedOffset = ClampDistance(returnStartPosition - eyePos, ScreenSpatialLimits.MinDistance, EffectiveMaxDistance);
                returnTargetPosition = eyePos + clampedOffset;
                returnStartMultiplier = distanceScaleMultiplier;
                returnStartScale = UIParent.localScale.x;
                returnTargetScale = ScreenSpatialLimits.ScaleAtDistance(clampedOffset.magnitude, dragScaleFraction);
                returnElapsed = 0f;

                isReturningPosition = !Mathf.Approximately(distanceScaleMultiplier, 1f) ||
                    (returnTargetPosition - returnStartPosition).sqrMagnitude > 1e-6f ||
                    !Mathf.Approximately(returnStartScale, returnTargetScale);
            }
        }

        internal void CancelDistanceReturn()
        {
            isReturningPosition = false;
            distanceScaleMultiplier = 1f;
        }

        internal void ResetAfterVenueExit()
        {
            if (handoff != null) StopCoroutine(handoff);
            handoff = null;
            if (drawnCorner) drawnCorner.Draw(false, true);
            desiredCorner = drawnCorner = lastCorner = null;
            hoveredCorners.Clear();
            centerHovered = centerLast = false;
            isAdjustingSize = false;
            StopAdjustingPosition();
            CancelDistanceReturn();
            if (fillAnimation) fillAnimation.SetFillInstant(fillAnimation.fullValue);
            if (localPositionAnimation) localPositionAnimation.MoveByXOffset(0f, true);
            if (scaleAnimation) scaleAnimation.ScaleToOriginal();
            CursorVisualController.ClearHovered(ABPlayer.Interaction.CommonData.GetPositionControllerBarImage());
            if (positionControllerCanvasGroup != null)
            {
                bool allow = !uiController || uiController.ChromeVisible;
                positionControllerCanvasGroup.interactable = allow;
                positionControllerCanvasGroup.blocksRaycasts = allow;
            }
        }

        public void SetTargetDistanceWithTransition(float targetCenterEyeDistance, float transitionDuration)
        {
            if (FixedVenueAdapter.IsSeated || isAdjustingSize) return;
            float maxDist = EffectiveMaxDistance;
            float clampedTarget = ScreenSpatialLimits.ClampDistance(targetCenterEyeDistance, maxDist);
            if (!isAdjustingPosition)
            {
                if (UIParent != null && CenterEye != null)
                {
                    SizeController.CancelPendingReturn();
                    CancelDistanceReturn();
                    Vector3 dir = UIParent.position - CenterEye.position;
                    float fraction = ScreenSpatialLimits.ScaleFraction(dir.magnitude, UIParent.localScale.x);
                    dir = dir.sqrMagnitude > 0.0001f ? dir.normalized : CenterEye.forward;
                    UIParent.position = CenterEye.position + dir * clampedTarget;
                    UIParent.localScale = Vector3.one * ScreenSpatialLimits.ScaleAtDistance(clampedTarget, fraction);
                }
                return;
            }
            if (CenterEye != null && UIParent != null)
            {
                Vector3 eyePos = CenterEye.position;
                Vector3 offset = worldTargetPosition - eyePos;
                Vector3 dir = offset.sqrMagnitude > 1e-6f ? offset.normalized : CenterEye.forward;
                Vector3 oldClamped = ClampDistance(UIParent.position - eyePos, ScreenSpatialLimits.MinDistance, maxDist);
                worldTargetPosition = eyePos + dir * clampedTarget;
                grabPositionCorrectionOffset = oldClamped - dir * clampedTarget;
                grabScaleCorrectionOffset = UIParent.localScale.x - ScreenSpatialLimits.ScaleAtDistance(clampedTarget, dragScaleFraction) * distanceScaleMultiplier;
                grabDistanceTransitionDuration = Mathf.Max(0.01f, transitionDuration);
                grabDistanceTransitionElapsed = 0f;
                isGrabDistanceTransitionActive = true;
            }
        }

        public void Hover()
        {
            if (!isActiveAndEnabled || isAdjustingSize) return;
            if (!centerHovered) ABPlayer.Haptics.Hover();
            centerHovered = centerLast = true;
            UpdateHandle();
            if (uiController) uiController.RefreshHiddenHandles();
            CursorVisualController.FadeInControllerBarImage(ABPlayer.Interaction.CommonData.GetPositionControllerBarImage(), .05f, 1f, .15f);
        }

        public void UnHover()
        {
            centerHovered = centerLast = false;
            UpdateHandle();
            if (uiController) uiController.RefreshHiddenHandles();
            CursorVisualController.FadeOutControllerBarImage(ABPlayer.Interaction.CommonData.GetPositionControllerBarImage(), 1f, .05f, .15f);
        }

        internal void EnterSizeControllerHover(SizeController corner)
        {
            hoveredCorners.Remove(corner);
            hoveredCorners.Add(corner);
            centerLast = false;
            UpdateHandle();
        }

        internal void ExitSizeControllerHover(SizeController corner)
        {
            if (hoveredCorners.Remove(corner)) UpdateHandle();
        }

        void UpdateHandle()
        {
            var next = !centerLast && hoveredCorners.Count > 0 ? hoveredCorners[hoveredCorners.Count - 1] : null;
            if (!isActiveAndEnabled || next == desiredCorner) return;
            desiredCorner = next;
            if (handoff != null) StopCoroutine(handoff);
            handoff = StartCoroutine(TransferHandle(next));
        }

        System.Collections.IEnumerator TransferHandle(SizeController next)
        {
            if (drawnCorner && drawnCorner != next)
            {
                var outgoing = drawnCorner;
                outgoing.Draw(false, false);
                double deadline = Time.realtimeSinceStartupAsDouble + 1;
                while (outgoing && outgoing.sizeControllerBarImage && outgoing.sizeControllerBarImage.fillAmount > .001f &&
                       Time.realtimeSinceStartupAsDouble < deadline) yield return null;
                if (outgoing) outgoing.Draw(false, true);
                drawnCorner = null;
            }
            if (next)
            {
                lastCorner = next;
                float leadEnd = Time.realtimeSinceStartup + HoverLeadSeconds;
                while (Time.realtimeSinceStartup < leadEnd) yield return null;
                if (!next) { handoff = null; yield break; }
                ApplyCorner(next, true, false);
                double deadline = Time.realtimeSinceStartupAsDouble + 1;
                while (fillAnimation && fillAnimation.targetImage && fillAnimation.targetImage.fillAmount > .001f &&
                       Time.realtimeSinceStartupAsDouble < deadline) yield return null;
                if (!next) { handoff = null; yield break; }
                if (fillAnimation && fillAnimation.targetImage) fillAnimation.SetFillInstant(fillAnimation.emptyValue);
                drawnCorner = next;
                next.Draw(true, false);
            }
            else if (lastCorner) ApplyCorner(lastCorner, false, false);
            handoff = null;
        }

        internal bool IsHoveredHandle(CanvasGroup group) =>
            (group == positionControllerCanvasGroup && centerHovered && !desiredCorner) ||
            (desiredCorner && group == desiredCorner.sizeControllerCanvasGroup);

        void ApplyCorner(SizeController corner, bool empty, bool instant)
        {
            if (!corner) return;
            if (fillAnimation)
            {
                var side = corner.horizontalSide == SizeController.HorizontalSide.Left ? Image.OriginHorizontal.Left : Image.OriginHorizontal.Right;
                fillAnimation.SetHorizontalFillOrigin(side);
                float fill = empty ? fillAnimation.emptyValue : fillAnimation.fullValue;
                if (instant) fillAnimation.SetFillInstant(fill);
                else fillAnimation.FillToValue(fill);
            }
            if (localPositionAnimation)
                localPositionAnimation.MoveByXOffset(empty ? corner.SignedOffset(corner.positionControllerHoverOffset) : 0f, instant);
        }

        public void StartAdjustingSize()
        {
            isAdjustingSize = true;
            if (positionControllerCanvasGroup != null)
            {
                positionControllerCanvasGroup.interactable = false;
                positionControllerCanvasGroup.blocksRaycasts = false;
            }
        }

        public void StopAdjustingSize()
        {
            isAdjustingSize = false;
            if (positionControllerCanvasGroup != null)
            {
                bool allow = !uiController || uiController.ChromeVisible;
                positionControllerCanvasGroup.interactable = allow;
                positionControllerCanvasGroup.blocksRaycasts = allow;
            }
        }
    }
}
