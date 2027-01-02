using UnityEngine;

namespace ABPlayer
{
    public sealed class StarseaShow
    {
        static readonly int Stage = Shader.PropertyToID("_StarStage");
        static readonly int Finale = Shader.PropertyToID("_StarFinale");
        static readonly int Left = Shader.PropertyToID("_StarSweepLeft");
        static readonly int Right = Shader.PropertyToID("_StarSweepRight");
        float motion, clock, pollAt, pulse, tension, excitement, lastKick, interval, lastBurst;
        readonly SceneMood meter = new SceneMood();
        int kicks, sequence;
        bool high, fired, rolling;
        long position;
        LoungeSong song;
        float[] spectrum;

        public StarseaShow() => Reset();

        public void Reset()
        {
            meter.Reset();
            ResetCues();
        }

        void ResetCues()
        {
            rolling = high = fired = false;
            pollAt = clock = pulse = tension = excitement = interval = 0;
            lastKick = lastBurst = -60;
            kicks = 0;
            song = null;
        }

        internal void Tick(MaterialPropertyBlock block, MyVulkanSurfacePlugin player, bool video,
            bool visible, in EnvironmentFilmFrame frame)
        {
            var music = LoungeAudioController.Instance;
            bool playing = video ? SceneMood.Playing(player, in frame)
                : music && music.State == 2 && music.Song != null;
            if (!visible || !playing || !frame.FilmLinkEnabled || VirtualEnvironmentManager.ScreenHiddenForTransition)
            {
                if (rolling) Reset();
                motion += Time.unscaledDeltaTime;
                SetLights(block);
                block.SetVector(Finale, Vector4.zero);
                return;
            }
            if (video)
            {
                if (meter.Poll(player, Time.unscaledDeltaTime)) ResetCues();
                rolling = true;
                Advance(block, Time.unscaledDeltaTime, meter.Flags, DanmakuController.ActiveCrowdPulse, energy: meter.Energy);
                return;
            }
            long now = music.VisualScorePositionMs;
            if (!rolling || song != music.Song || now < position-300 || now > position+1200)
            {
                Reset();
                rolling = true;
                song = music.Song;
            }
            position = now;
            var score = music.Score is { IsReady: true } ready ? ready.QueryAt(now) : default;
            if (!score.Valid && (clock >= pollAt || spectrum == null))
            {
                pollAt = clock + .035f;
                music.PollSpectrum(spectrum ??= new float[LoungeStageRules.SpectrumPacketLength]);
            }
            float beat = score.Valid ? Mathf.Max(score.BeatPulse, score.Sample.Kick)
                : spectrum[LoungeStageRules.BeatIndex] * spectrum[LoungeStageRules.BassIndex];
            Advance(block, Time.unscaledDeltaTime, 0, default,
                beat, score.Valid ? score.Chorus : null, score.Build,
                score.Valid && score.DropAgeSec < .15f && score.Sample.Energy > .55f);
        }

        // Each eye, beam and illuminated surface must use exactly the same world-space aim.
        void SetLights(MaterialPropertyBlock block)
        {
            Vector4 Aim(float phase)
            {
                float t = .94f*motion + phase;
                float z = 7.65f + 3.55f*Mathf.Sin(t);
                float x = z*(.745f + .167f*Mathf.Cos(t+.3f)) + 1.3f;
                float angle = .871f + .19f*Mathf.Sin(.88f*t-1.5f);
                return new Vector4(x,z,31.2f*Mathf.Sin(angle),31.2f*Mathf.Cos(angle));
            }
            block.SetVector(Stage,new Vector4(motion,pulse,excitement,tension));
            block.SetVector(Left,Aim(0));
            block.SetVector(Right,Aim(.78f));
        }

        // A single impact can light the rig, but a celebration needs a phrase or a crowd response.
        void Advance(MaterialPropertyBlock block, float dt, int flags, DanmakuCrowdPulse crowd,
            float beat = 0, float? chorus = null, float build = 0, bool drop = false, float energy = 0)
        {
            dt = Mathf.Clamp(dt, 0, .1f);
            clock += dt;
            motion += dt;
            float kick = Mathf.Max(beat, ((flags >> 2) & 63) / 63f);
            float impact = (flags & 1) != 0 ? ((flags >> 8) & 255) / 255f : 0;
            float bass = ((flags >> 24) & 127) / 127f;
            float drone = (flags & 2) != 0 ? ((flags >> 16) & 255) / 255f : 0;
            bool onset = !high && kick > .36f && clock-lastKick > .19f;
            high = kick > (high ? .23f : .36f);
            if (onset)
            {
                float gap = clock - lastKick;
                bool regular = gap < 1.05f && (kicks < 2 || Mathf.Abs(gap-interval) < .16f);
                kicks = regular ? Mathf.Min(kicks+1, 9) : 1;
                interval = gap;
                lastKick = clock;
            }
            if (clock-lastKick > 1.1f) kicks = 0;
            float rhythm = Mathf.Clamp01((kicks-1)*.20f);
            float suspense = Mathf.Max(crowd.Tension, Mathf.Max(build, Mathf.Max(bass*.78f,drone)*(1-crowd.Hype)));
            if (crowd.Mood == DanmakuReaction.Moved) suspense = Mathf.Max(suspense,.42f);
            float cheer = Mathf.Max(crowd.Hype, crowd.Mood == DanmakuReaction.Laugh ? .5f : crowd.Density*.28f);
            float lift = Mathf.Max(chorus ?? rhythm, cheer)*(1-suspense);
            float accent = Mathf.Max(Mathf.Max(kick,impact), energy*.66f);
            pulse = Mathf.Lerp(pulse, accent, 1-Mathf.Exp(-dt*(accent>pulse ? 28 : 7)));
            tension = Mathf.Lerp(tension, suspense, 1-Mathf.Exp(-dt*3));
            excitement = Mathf.Lerp(excitement, lift, 1-Mathf.Exp(-dt*2.1f));
            if (lift < .34f && excitement < .4f) fired = false;
            bool crowdPeak = crowd.Hype >= .98f ||
                (crowd.Hype >= .72f && (impact > .38f || onset || crowd.Density > .55f)) ||
                (crowd.Hype >= .36f && impact > .70f);
            bool peak = drop || (chorus > .64f && onset) ||
                (crowdPeak && crowd.Mood != DanmakuReaction.Moved && crowd.Mood != DanmakuReaction.Laugh) ||
                (!chorus.HasValue && onset && kicks >= 6 && kick > .38f && suspense < .5f);
            if (peak && (!fired || drop) && clock > 1.2f && clock-lastBurst >= 16f && crowd.Tension < .55f)
            {
                fired = true;
                lastBurst = clock;
                sequence = (sequence+1)%7;
            }
            SetLights(block);
            float age = clock-lastBurst;
            float glow = Mathf.SmoothStep(0,1,age/.22f)*Mathf.SmoothStep(1,0,(age-1.88f)/1.15f);
            block.SetVector(Finale,age < 6 ? new Vector4(age,1,sequence,glow) : Vector4.zero);
        }

#if UNITY_EDITOR
        public static void CheckSignals()
        {
            var rig = new StarseaShow();
            var block = new MaterialPropertyBlock();
            bool Active() => block.GetVector(Finale).y > 0;
            const int kick = 55 << 2, hit = 1 | (210 << 8);
            for (int i=0; i<60; ++i) rig.Advance(block,.05f, i==40 ? hit : 0, default);
            if (Active()) throw new System.Exception("Single hit triggered Starsea fireworks");
            var start=block.GetVector(Left);
            var dark = new DanmakuCrowdPulse(1,0,.8f,8);
            for (int i=0; i<80; ++i) rig.Advance(block,.05f,i%10<2 ? kick : 0,dark);
            if (start == block.GetVector(Left) || block.GetVector(Left) == block.GetVector(Right))
                throw new System.Exception("Starsea audience lights lost their independent sweep");
            if (Active() || block.GetVector(Stage).w < .7f || block.GetVector(Stage).z > .3f)
                throw new System.Exception("Starsea tension did not suppress celebration");
            rig.Reset();
            for (int i=0; i<60; ++i) rig.Advance(block,.05f,i%10<2 ? kick : 0,default,chorus:0);
            if (Active()) throw new System.Exception("Starsea fired before the scored chorus");
            rig.Advance(block,.05f,kick,default,chorus:.9f);
            if (!Active()) throw new System.Exception("Starsea missed scored chorus");
            rig.Reset();
            for (int i=0; i<60; ++i) rig.Advance(block,.05f,(127<<24) | (i%10<2 ? kick : 0),default);
            if (Active()) throw new System.Exception("Starsea fired during sustained bass");
            rig.Reset();
            for (int i=0; i<=50; ++i) rig.Advance(block,.05f,i%10<2 ? kick : 0,default);
            if (!Active()) throw new System.Exception("Starsea missed six regular kicks");
            for (int i=0; i<140; ++i) rig.Advance(block,.05f,0,default);
            var crowd = new DanmakuCrowdPulse(.9f,.85f,0,7);
            rig.Advance(block,.05f,hit,crowd);
            if (Active()) throw new System.Exception("Starsea burst cooldown failed");
            rig.Reset();
            for (int i=0; i<35; ++i) rig.Advance(block,.05f,0,default);
            rig.Advance(block,.05f,hit,crowd);
            if (!Active()) throw new System.Exception("Starsea missed crowd swell");
            rig.Reset();
            rig.Advance(block,.05f,0,default);
            if (Active() || block.GetVector(Stage).y != 0)
                throw new System.Exception("Starsea cue survived seek");

            var comments = new DanmakuLayoutEngine();
            comments.AddItems(new[] {
                new DanmakuItem { Id=1, ProgressMs=2000, Content="开口跪" },
                new DanmakuItem { Id=2, ProgressMs=2400, Content="好听" },
                new DanmakuItem { Id=3, ProgressMs=2900, Content="封神" }
            });
            if (comments.SampleCrowdPulse(1999,true).Hype != 0) throw new System.Exception("Early crowd cue");
            for (int ms=0;ms<2900;ms+=50) rig.Advance(block,.05f,0,comments.SampleCrowdPulse(ms,true));
            if (Active() || block.GetVector(Stage).z < .3f) throw new System.Exception("Missing small crowd response");
            rig.Advance(block,.05f,0,comments.SampleCrowdPulse(2900,true));
            if (!Active()) throw new System.Exception("Missed live cheer cluster");
            rig.Reset();
            for (int i=0;i<=50;i++) rig.Advance(block,.05f,i%10<2 ? 25<<2 : 0,default);
            if (!Active()) throw new System.Exception("Missed moderate repeating beat");
            var wash = new SceneMood();
            var reaction = comments.SampleCrowdPulse(2000,true);
            wash.Wash(.05f,reaction);
            Vector4 ink = default;
            for (int i=0;i<18;i++) ink = wash.Wash(.05f,default);
            if (ink.x!=2 || ink.y<.8f || ink.z<.7f) throw new System.Exception("Interrupted ink stroke");
            wash.Reset();
            if (wash.Wash(.05f,default).z!=0) throw new System.Exception("Ink survived seek");
        }
#endif
    }
}
