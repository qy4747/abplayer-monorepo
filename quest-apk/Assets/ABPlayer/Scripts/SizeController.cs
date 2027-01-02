using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Events;
using TMPro;

namespace ABPlayer
{
    [DefaultExecutionOrder(50)]
    public class SizeController : UnityEngine.MonoBehaviour
    {
        public enum HorizontalSide : int
        {
            Left = 0,
            Right = 1,
        }

        public UnityEngine.Transform UIParent;
        public UnityEngine.Transform cameraTransform;
        public SizeController.HorizontalSide horizontalSide;
        public UnityEngine.UI.Image sizeControllerBarImage;
        public PositionController positionController;
        public float positionControllerHoverOffset;
        public Oculus.Interaction.InteractableUnityEventWrapper sizeControllerInteractable;
        public FillAnimationComponent positionControllerFillAnimationComponent;
        public LocalPositionAnimationComponent localPositionControllerPositionAnimationComponent;
        public UnityEngine.CanvasGroup sizeControllerCanvasGroup;
        public float diagonalDragDistanceForFullScaleChange;
        public float diagonalDragDeadZone;
        public float diagonalRotationDegreesForFullScaleChange;
        public float diagonalRotationDeadZone;
        public float elasticOvershootRatio;
        public float scaleReturnDuration;
        public float secondBounceRatio;
        public float secondBounceDuration;

        [System.NonSerialized] public UnityEngine.Transform hand;
        [System.NonSerialized] public bool isAdjustingSize;
        [System.NonSerialized] private Vector3 initialHandPosition;
        [System.NonSerialized] private Vector3 initialHandForward;
        [System.NonSerialized] private Vector3 initialScale = Vector3.one;
        [System.NonSerialized] private Vector3 clampedScale = Vector3.one;
        [System.NonSerialized] private Coroutine returnCoroutine;
        private static SizeController returningCorner;
#if ABPLAYER_PICO
        internal static Transform ReturningPanel => returningCorner ? returningCorner.UIParent : null;
#endif
        [System.NonSerialized] private FillAnimationComponent fillAnimation;
        [System.NonSerialized] private LocalPositionAnimationComponent localPositionAnimation;
        [System.NonSerialized] private ScaleAnimationComponent scaleAnimation;
        [System.NonSerialized] private ABPlayer.UIController uiController;
        [System.NonSerialized] private bool isSubscribedToUIController;
        bool hovered;

        private void Awake()
        {
            fillAnimation = GetComponent<FillAnimationComponent>();
            localPositionAnimation = GetComponent<LocalPositionAnimationComponent>();
            if (localPositionAnimation && sizeControllerBarImage)
                localPositionAnimation.AnimateCanvas(sizeControllerBarImage.canvas);
            scaleAnimation = GetComponent<ScaleAnimationComponent>();
        }

        private void OnEnable()
        {
            if (sizeControllerInteractable != null)
            {
                if (!PositionController.HasPersistentTarget(sizeControllerInteractable.WhenSelect, this))
                {
                    sizeControllerInteractable.WhenSelect.RemoveListener(StartAdjustingSizeRayInteractor);
                    sizeControllerInteractable.WhenSelect.AddListener(StartAdjustingSizeRayInteractor);
                }
                if (!PositionController.HasPersistentTarget(sizeControllerInteractable.WhenUnselect, this))
                {
                    sizeControllerInteractable.WhenUnselect.RemoveListener(StopAdjustingSize);
                    sizeControllerInteractable.WhenUnselect.AddListener(StopAdjustingSize);
                }
                if (!PositionController.HasPersistentTarget(sizeControllerInteractable.WhenHover, this))
                {
                    sizeControllerInteractable.WhenHover.RemoveListener(Hover);
                    sizeControllerInteractable.WhenHover.AddListener(Hover);
                }
                if (!PositionController.HasPersistentTarget(sizeControllerInteractable.WhenUnhover, this))
                {
                    sizeControllerInteractable.WhenUnhover.RemoveListener(UnHover);
                    sizeControllerInteractable.WhenUnhover.AddListener(UnHover);
                }
            }
            SubscribeToUIController();
        }

        private void OnDisable()
        {
            if (positionController) positionController.ExitSizeControllerHover(this);
            Draw(false, true);
            hovered = false;
            CursorVisualController.ClearHovered(sizeControllerBarImage);
            StopAdjustingSize();
            if (sizeControllerInteractable != null)
            {
                sizeControllerInteractable.WhenSelect.RemoveListener(StartAdjustingSizeRayInteractor);
                sizeControllerInteractable.WhenUnselect.RemoveListener(StopAdjustingSize);
                sizeControllerInteractable.WhenHover.RemoveListener(Hover);
                sizeControllerInteractable.WhenUnhover.RemoveListener(UnHover);
            }
            UnsubscribeFromUIController();
            if (returningCorner == this) CancelPendingReturn();
        }

        private void Start()
        {
            SubscribeToUIController();
            if (UIParent != null)
            {
                initialScale = UIParent.localScale;
                clampedScale = initialScale;
            }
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

        private Vector3 GetDiagonalDirection()
        {
            if (UIParent == null) return new Vector3(horizontalSide == HorizontalSide.Right ? 1f : -1f, -1f, 0f).normalized;
            float horizSign = horizontalSide == HorizontalSide.Right ? 1f : -1f;
            Vector3 worldDiag = UIParent.right * horizSign - UIParent.up;
            return worldDiag.sqrMagnitude > 0.0001f ? worldDiag.normalized : Vector3.right * horizSign;
        }

        private void Update()
        {
            if (!isAdjustingSize || UIParent == null) return;
            if (!ABPlayer.Interaction.CommonData.TryGetPanelRay(this, out Ray grabRay))
            {
                StopAdjustingSize();
                return;
            }

            Vector3 diagDir = GetDiagonalDirection();

            Vector3 moveDelta = grabRay.origin - initialHandPosition;
            float projMove = Vector3.Dot(moveDelta, diagDir);
            float dragDead = diagonalDragDeadZone > 0f ? diagonalDragDeadZone : 0.005f;
            float dragFull = diagonalDragDistanceForFullScaleChange > 0.01f ? diagonalDragDistanceForFullScaleChange : 0.6f;
            float moveContribution = 0f;
            if (Mathf.Abs(projMove) > dragDead)
            {
                float effectiveMove = projMove - Mathf.Sign(projMove) * dragDead;
                moveContribution = effectiveMove / dragFull;
            }

            Vector3 fwdDelta = grabRay.direction - initialHandForward;
            float projRotSin = Vector3.Dot(fwdDelta, diagDir);
            float projRotDeg = projRotSin * Mathf.Rad2Deg;
            float rotDead = diagonalRotationDeadZone > 0f ? diagonalRotationDeadZone : 2f;
            float rotFull = diagonalRotationDegreesForFullScaleChange > 1f ? diagonalRotationDegreesForFullScaleChange : 60f;
            float rotContribution = 0f;
            if (Mathf.Abs(projRotDeg) > rotDead)
            {
                float effectiveRot = projRotDeg - Mathf.Sign(projRotDeg) * rotDead;
                rotContribution = effectiveRot / rotFull;
            }

            float baseScaleX = initialScale.x > 0.01f ? initialScale.x : 1f;
            float scaleDelta = Mathf.Clamp(moveContribution + rotContribution, -4f, 4f);
            float rawScale = baseScaleX * Mathf.Exp(scaleDelta * 1.1f);

            float dist = cameraTransform ? Vector3.Distance(cameraTransform.position, UIParent.position) : ABPlayer.Interaction.ScreenSpatialLimits.DefaultDistance;
            ABPlayer.Interaction.ScreenSpatialLimits.GetScaleRangeForDistance(dist, out float minScale, out _);
            float maxScale = ABPlayer.Interaction.ScreenSpatialLimits.MaxScaleForDistance(dist);
            float clampedVal = Mathf.Clamp(rawScale, minScale, maxScale);
            clampedScale = new Vector3(clampedVal, clampedVal, clampedVal);

            float overshootRatio = elasticOvershootRatio > 0f ? elasticOvershootRatio : 0.1f;
            float finalVal = clampedVal;
            if (rawScale < minScale)
                finalVal = Mathf.Max(0.1f, minScale + (rawScale - minScale) * overshootRatio);
            else if (rawScale > maxScale)
                finalVal = maxScale + (rawScale - maxScale) * overshootRatio;

            UIParent.localScale = ABPlayer.Interaction.CommonMath.SafeVector3(new Vector3(finalVal, finalVal, finalVal));
        }

        public void StartAdjustingSize()
        {
            StartAdjustingSizeRayInteractor();
        }

        public void StartAdjustingSizeRayInteractor()
        {
            if (FixedVenueAdapter.IsSeated) return;
            if (!isActiveAndEnabled || isAdjustingSize || UIParent == null) return;
            if (positionController != null && positionController.isAdjustingPosition) return;
            if (!ABPlayer.Interaction.CommonData.TryBeginPanelGrab(this, sizeControllerInteractable, null, out Ray grabRay)) return;
            if (positionController) positionController.CancelDistanceReturn();
            initialScale = UIParent.localScale;
            clampedScale = initialScale;
            initialHandPosition = grabRay.origin;
            initialHandForward = grabRay.direction;

            isAdjustingSize = true;
            Relighted.BeginControllerDragVisualDim();
            if (positionController != null)
                positionController.StartAdjustingSize();

            if (scaleAnimation == null) scaleAnimation = GetComponent<ScaleAnimationComponent>();
            if (scaleAnimation != null) scaleAnimation.ScaleToPressed();
            CursorVisualController.HideCurrentRaycasterCursorVisual();
        }

        public void StopAdjustingSize()
        {
            if (!isAdjustingSize) return;
            isAdjustingSize = false;
            Relighted.EndControllerDragVisualDim();
            hand = null;

            if (positionController != null)
                positionController.StopAdjustingSize();

            if (scaleAnimation == null) scaleAnimation = GetComponent<ScaleAnimationComponent>();
            if (scaleAnimation != null) scaleAnimation.ScaleToOriginal();
            CursorVisualController.ShowCurrentRaycasterCursorVisual();
            ABPlayer.Interaction.CommonData.ReleasePanelGrab(this);

            if (UIParent != null && Vector3.Distance(UIParent.localScale, clampedScale) > 0.0001f && isActiveAndEnabled && Application.isPlaying)
            {
                returningCorner = this;
                returnCoroutine = StartCoroutine(SmoothReturnScale());
            }
            else if (UIParent != null)
            {
                UIParent.localScale = clampedScale;
            }
        }

        internal static void CancelPendingReturn()
        {
            if (!returningCorner) return;
            if (returningCorner.returnCoroutine != null)
                returningCorner.StopCoroutine(returningCorner.returnCoroutine);
            returningCorner.returnCoroutine = null;
            returningCorner = null;
        }

        private System.Collections.IEnumerator SmoothReturnScale()
        {
            if (UIParent == null) yield break;
            Vector3 startScale = UIParent.localScale;
            float dur = scaleReturnDuration > 0f ? scaleReturnDuration : 0.18f;
            Vector3 rebound = Vector3.LerpUnclamped(clampedScale, startScale, -Mathf.Clamp01(secondBounceRatio));
            float elapsed = 0f;
            while (elapsed < dur && UIParent != null)
            {
                if (ABPlayer.Interaction.CommonData.IsPanelGrabActive) yield break;
                elapsed += Time.unscaledDeltaTime;
                float t = Mathf.Clamp01(elapsed / dur);
                float eased = 1f - Mathf.Pow(1f - t, 3f);
                UIParent.localScale = Vector3.Lerp(startScale, rebound, eased);
                yield return null;
            }
            elapsed = 0f;
            while (secondBounceRatio > 0f && elapsed < secondBounceDuration && UIParent != null)
            {
                if (ABPlayer.Interaction.CommonData.IsPanelGrabActive) yield break;
                elapsed += Time.unscaledDeltaTime;
                UIParent.localScale = Vector3.Lerp(rebound, clampedScale,
                    Mathf.SmoothStep(0f, 1f, elapsed / secondBounceDuration));
                yield return null;
            }
            if (UIParent != null && !ABPlayer.Interaction.CommonData.IsPanelGrabActive)
                UIParent.localScale = clampedScale;
            returnCoroutine = null;
            returningCorner = null;
        }

        internal float SignedOffset(float distance) => horizontalSide == HorizontalSide.Left ? -Mathf.Abs(distance) : Mathf.Abs(distance);

        public void Hover() => SetHover(true);
        public void UnHover() => SetHover(false);

        void SetHover(bool enter)
        {
            if (enter == hovered || !isActiveAndEnabled || (enter && positionController && positionController.isAdjustingPosition)) return;
            hovered = enter;
            if (enter)
            {
                ABPlayer.Haptics.Hover();
                CursorVisualController.FadeInControllerBarImage(sizeControllerBarImage, .85f, 1f, .05f);
                if (positionController) positionController.EnterSizeControllerHover(this);
            }
            else
            {
                CursorVisualController.FadeOutControllerBarImage(sizeControllerBarImage, 1f, .5f, .05f);
                if (positionController) positionController.ExitSizeControllerHover(this);
            }
            if (uiController) uiController.RefreshHiddenHandles();
        }

        internal void Draw(bool extended, bool instant)
        {
            if (fillAnimation)
            {
                float amount = extended ? fillAnimation.fullValue : fillAnimation.emptyValue;
                if (instant) fillAnimation.SetFillInstant(amount);
                else fillAnimation.FillToValue(amount);
            }
            if (localPositionAnimation)
                localPositionAnimation.MoveByXOffset(extended ? SignedOffset(localPositionAnimation.xAxisOffset) : 0f, instant);
        }

        internal void ResetAfterVenueExit()
        {
            hovered = false;
            StopAdjustingSize();
            isAdjustingSize = false;
            if (returningCorner == this) CancelPendingReturn();
            Draw(false, true);
            if (scaleAnimation) scaleAnimation.ScaleToOriginal();
            CursorVisualController.ClearHovered(sizeControllerBarImage);
        }
    }
}
