using System;
using UnityEngine;

namespace ABPlayer
{
    // A media clock for the rooftop. Never advance the approach on wall time:
    // seeking, buffering, playback speed and pause all belong to the decoder.
    public sealed class LastBell
    {
        public const string Id = "last-bell";
        public const float Scale = 1.25f;
        public const float BreakupAltitude = 37.5f, BreakupBearing = 11;
        public static readonly Vector3 Centre = new(0, 1.90f, 4.05f);
        static readonly int Sky = Shader.PropertyToID("_BellSky");
        static readonly int Clock = Shader.PropertyToID("_BellClock");
        static readonly int Flight = Shader.PropertyToID("_BellFlight");
        static readonly int Axis = Shader.PropertyToID("_BellAxis");

        public readonly struct Moment
        {
            public readonly float Dusk, Approach, Split, Wind;
            public readonly long Seconds;

            public Moment(long position, long duration, double? visualPosition = null)
            {
                bool timed = duration > 0 && position >= 0;
                long left = timed ? Math.Max(0, duration - position) : 0;
                Seconds = timed ? left / 1000 + (left % 1000 == 0 ? 0 : 1) : -1;
                // The player has no universal credits marker. Allocate the last
                // 4% (at most 150s), with a brief unfurl and a long afterglow.
                double credits = Math.Min(150000d, duration * .04d);
                double visualLeft = visualPosition.HasValue ? Math.Max(0, duration - visualPosition.Value) : left;
                float progress = timed ? 1f - Mathf.Clamp01((float)(visualLeft / duration)) : 0;
                float approach = timed ? Mathf.Clamp01(1f - (float)((visualLeft - credits) / (duration - credits))) : 0;
                Dusk = Mathf.SmoothStep(0, 1, (progress - .32f) / .62f);
                Approach = approach * (.22f + .78f * approach * approach);
                Split = timed ? Mathf.SmoothStep(0, 1, (float)((credits - visualLeft) / Math.Min(12000d, credits * .8d))) : 0;
                Wind = (.69f + .31f * Approach) * (1f - Split);
            }

            public void Apply(MaterialPropertyBlock block, float time)
            {
                // Real clock digits only, '--:--:--' for stills / live video.
                block.SetVector(Clock, new Vector4(Seconds < 0 ? -1 : Math.Min(99, Seconds / 3600),
                    Seconds / 60 % 60, Seconds % 60, time));
                block.SetVector(Sky, new Vector4(Dusk, Approach, Split, Wind));
                Quaternion path = Quaternion.Euler(-Mathf.Lerp(27, BreakupAltitude, Approach),
                    Mathf.Lerp(40, BreakupBearing, Approach), 30f);
                Vector3 direction = path * Vector3.forward;
                float radius = .021f / (1f - .82f * Approach);
                block.SetVector(Flight, new Vector4(direction.x, direction.y, direction.z, radius));
                block.SetVector(Axis, path * Vector3.right);
            }
        }

        float time;
        bool finished;
        double visualMs;
        string session;
        int seek;
        Moment current = new(-1, 0);
        internal float AmbienceGain => 1f - current.Split;
        internal void Finish()
        {
            if (current.Seconds >= 0) finished = true;
        }

        internal void Tick(MaterialPropertyBlock block, MyVulkanSurfacePlugin player, bool feed, bool photo)
        {
            bool video = feed && player && player.HasFrame;
            bool playing = video && player.IsPlaying.Value;
            bool changed = video && (session != player.currentTrackedPlaySessionId || seek != player.ManualSeekCount);
            if (playing || photo || changed) finished = false;
            if (finished) current = new Moment(1, 1);
            else if (video)
            {
                var media = PlayerApp.GetVideoPlayerManager()?.CurrentPlayingFeed;
                bool live = media?.sourceDescriptor?.IsBilibiliLive == true ||
                    (media?.catalogMedia?.Source == ExternalSourceRules.SourceId && media.sourceDescriptor?.Seekable == false);
                // Decode timestamps arrive in steps. Interpolate only between
                // confirmed samples, snapping on seek, pause, loop or source change.
                double delta = player.PositionMs - visualMs;
                if (!playing || changed || delta < 0 || delta > 1000) visualMs = player.PositionMs;
                else visualMs += delta * (1 - Math.Exp(-Time.unscaledDeltaTime * 8));
                session = player.currentTrackedPlaySessionId;
                seek = player.ManualSeekCount;
                current = new Moment(player.PositionMs, live ? 0 : player.currentTrackedDurationMs, visualMs);
            }
            else if (!feed) current = new Moment(-1, 0);
            if (!feed || playing) time += Mathf.Min(Time.unscaledDeltaTime, .08f);
            current.Apply(block, time);
        }
    }
}
