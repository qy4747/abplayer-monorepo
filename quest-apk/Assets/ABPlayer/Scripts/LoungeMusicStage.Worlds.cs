using ABPlayer.Interaction;
using Oculus.Interaction.Input;
using UnityEngine;

namespace ABPlayer
{
    public sealed partial class LoungeMusicStage
    {
        bool World => theme >= MusicStageTheme.EventHorizon;
        /// <summary>These worlds build the lyric out of their own matter. Other lyric modes keep the reading panel.</summary>
        bool WorldLyrics => World && Projected && !inScene;

        MusicWorldRig worlds;
        float leftPresence, rightPresence;

        void EnsureWorld()
        {
            worlds ??= new MusicWorldRig(performanceRoot, lyricSlots[1].font);
            worlds.Select(theme);
        }

        void CloseWorld() => worlds?.Close();

        void ReleaseWorlds()
        {
            worlds?.Release();
            worlds = null;
        }

        void UpdateWorld(float dt)
        {
            Transform center = ResolveEyeTransform();
            var rig = CommonData.GetOVRCameraRig();
            Vector3 eye = center ? center.position : stageRoot.position, apart = center ? center.right * .032f : Vector3.zero;
            Vector3 left = rig && rig.leftEyeAnchor ? rig.leftEyeAnchor.position : eye - apart;
            Vector3 right = rig && rig.rightEyeAnchor ? rig.rightEyeAnchor.position : eye + apart;
            var song = audioCtrl ? audioCtrl.Song : null;
            worlds.Tick(new MusicFrame
            {
                dt = dt, fade = stageFade, playing = audioCtrl && audioCtrl.State == 2, passthrough = mrPassthrough, words = Projected,
                positionMs = audioCtrl ? audioCtrl.VisualScorePositionMs : 0,
                lyricPositionMs = audioCtrl ? audioCtrl.LyricPositionMs : 0,
                hasLyricPosition = true,
                audioLatencyMs = 0,
                durationMs = audioCtrl ? audioCtrl.DurationMs : 0,
                a = curColorA, b = curColorB, c = curColorC,
                leftHand = Palm(CommonData.getLeftHand(), CommonData.getLeftController(), ref leftPresence, dt),
                rightHand = Palm(CommonData.getRightHand(), CommonData.getRightController(), ref rightPresence, dt),
                leftEye = stageRoot.InverseTransformPoint(left), rightEye = stageRoot.InverseTransformPoint(right)
            }, smoothSpectrum, audioCtrl ? audioCtrl.Lyrics : null, song?.Title ?? "", song?.Artist ?? "", audioCtrl ? audioCtrl.Score : null);
        }

        // A bare palm or a held controller, whichever is tracked. Presence fades so that a hand
        // leaving the cameras' view does not switch its light off.
        Vector4 Palm(Hand hand, Controller controller, ref float presence, float dt)
        {
            Vector3 position = Vector3.zero;
            bool seen = false;
            if (hand && hand.IsTrackedDataValid && hand.GetJointPose(HandJointId.HandMiddle1, out var joint))
            {
                position = joint.position;
                seen = true;
            }
            else if (controller && controller.IsPoseValid && controller.TryGetPose(out var held))
            {
                position = held.position;
                seen = true;
            }
            presence = seen ? Mathf.MoveTowards(presence, 1, dt * 4) : 0;
            if (!seen) return Vector4.zero;
            Vector4 palm = stageRoot.InverseTransformPoint(position);
            palm.w = presence;
            return palm;
        }
    }
}
