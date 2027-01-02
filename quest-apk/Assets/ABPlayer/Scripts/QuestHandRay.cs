using Oculus.Interaction;
using Oculus.Interaction.Input;
using UnityEngine;

namespace ABPlayer.Interaction
{
    // Sample before InputDetector and the ray's ActiveStateTracker.
    [DefaultExecutionOrder(-1)]
    internal sealed class QuestHandRay : MonoBehaviour, IActiveState
    {
        Hand hand;
        RayInteractor ray;
        HandEarRest rest;
        // Redraw reads the hand pose directly. Keep pinches off the canvases through release.
        public bool Active => hand.IsConnected && !rest.Blocked && !WindowPassthroughController.IsInputCaptured;
        internal bool Blocked => rest.Blocked;

        internal static QuestHandRay Bind(Hand hand, RayInteractor ray)
        {
            if (!hand || !ray || !ray.TryGetComponent(out ActiveStateTracker tracker)) return null;
            var gate = ray.gameObject.AddComponent<QuestHandRay>();
            gate.hand = hand;
            gate.ray = ray;
            tracker.InjectActiveState(gate);
            return gate;
        }

        void Update() => Sample(Time.unscaledTime);
        void OnDisable() => rest.TrackingLost();

        internal void Sample(float now)
        {
            var rig = CommonData.GetOVRCameraRig();
            // LastKnownGoodHand can flag a cached wrist as high confidence.
            if (!rig || !rig.centerEyeAnchor || !hand.IsConnected || !hand.IsHighConfidence ||
                hand.GetData().RootPoseOrigin == PoseOrigin.SyntheticPose || !hand.GetRootPose(out var wrist) ||
                !float.IsFinite(wrist.position.sqrMagnitude) || (Blocked && hand.GetFingerIsPinching(HandFinger.Index)))
            {
                rest.TrackingLost();
                return;
            }

            bool wasBlocked = Blocked;
            if (!rest.Sample(rig.centerEyeAnchor.InverseTransformPoint(wrist.position), now) || wasBlocked) return;
            if (ray.SelectedInteractable)
                ray.SelectedInteractable.PointableElement?.ProcessPointerEvent(
                    new PointerEvent(ray.Identifier, PointerEventType.Cancel, Pose.identity, ray.Data));
            ray.enabled = false;
        }
    }
}
