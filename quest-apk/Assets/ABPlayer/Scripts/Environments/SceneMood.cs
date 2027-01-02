using UnityEngine;

namespace ABPlayer
{
    // One meter per active show. It never consumes the player's PCM or changes the output gain.
    internal sealed class SceneMood
    {
        long position;
        string session, track;
        int seeks;
        bool bound, unavailable;
#if ABPLAYER_FIELD_DEBUG
        float nextTrace;
#endif
        float pollIn, level, age, strength;
        DanmakuReaction mood;
        public int Flags { get; private set; }
        public float Energy { get; private set; }

        public static bool Playing(MyVulkanSurfacePlugin player, in EnvironmentFilmFrame frame) =>
            player && player.IsPlaying.Value && !player.resumeTransitionActive && frame.FilmLinkEnabled &&
            !VirtualEnvironmentManager.ScreenHiddenForTransition &&
            // A PICO flat quad can already have an image before the lighting copy reaches Unity.
            (frame.HasVideo || (player.HasFrame && !Relighted.GetNotInFeedOrJustSwitchedToAFeedButNoVideoPlaying()));

        public void Reset()
        {
            bound = false;
            Flags = 0;
            pollIn = level = age = strength = Energy = 0;
            mood = DanmakuReaction.Speech;
        }

        public bool Poll(MyVulkanSurfacePlugin player, float dt)
        {
            long now = player.PositionMs;
            bool changed = !bound || player.ManualSeekCount != seeks || player.currentTrackedPlaySessionId != session ||
                player.CurrentTrackId != track || now < position - 300 || now > position + 1200;
            if (changed)
            {
                Reset();
                bound = true;
                session = player.currentTrackedPlaySessionId;
                track = player.CurrentTrackId;
                seeks = player.ManualSeekCount;
            }
            position = now;
            pollIn -= dt;
            if (pollIn <= 0 && !unavailable && Application.platform == RuntimePlatform.Android)
            {
                pollIn = .035f;
                try
                {
                    long packet = player.PlayerAPI?.Call<long>("pollSceneDynamics") ?? 0;
                    Flags = (int)packet;
                    level = ((packet >> 32) & 255) / 255f;
                }
                catch (AndroidJavaException e)
                {
                    unavailable = true;
                    Flags = 0;
                    level = 0;
                    Debug.LogWarning("[SceneMood] Audio meter unavailable: " + e.Message);
                }
            }
            float transient = Mathf.Max(((Flags >> 2) & 63) / 63f, (Flags & 1) != 0 ? ((Flags >> 8) & 255) / 255f : 0);
            float target = Mathf.Clamp01(.56f * level + .75f * transient);
            Energy = Mathf.Lerp(Energy, target, 1 - Mathf.Exp(-dt * (target > Energy ? 14f : 3f)));
#if ABPLAYER_FIELD_DEBUG
            if (Time.unscaledTime >= nextTrace)
            {
                nextTrace = Time.unscaledTime + 3;
                var pulse = DanmakuController.ActiveCrowdPulse;
                Debug.LogFormat(LogType.Log, LogOption.NoStacktrace, null,
                    "[SceneMood] pos={0} level={1:F2} energy={2:F2} comments/s={3:F1} mood={4} hype={5:F2} tension={6:F2}",
                    now, level, Energy, pulse.RawPerSec, pulse.Mood, pulse.Hype, pulse.Tension);
            }
#endif
            return changed;
        }

        public Vector4 Wash(float dt, DanmakuCrowdPulse crowd)
        {
            // A brush stroke needs time to spread even when new chat arrives every frame.
            age = Mathf.Min(8, age + dt);
            if (mood != crowd.Mood && strength == 0)
            {
                mood = crowd.Mood;
                age = 0;
            }
            float target = mood == DanmakuReaction.Speech ? crowd.Density * .55f : .85f + .15f * crowd.Density;
            if (mood != crowd.Mood && (mood == DanmakuReaction.Speech || age >= 1.15f)) target = 0;
            strength = Mathf.MoveTowards(strength, target, dt * (target > strength ? 4f : 1.8f));
            return new Vector4(1 + (int)mood, age, strength, Energy);
        }
    }
}
