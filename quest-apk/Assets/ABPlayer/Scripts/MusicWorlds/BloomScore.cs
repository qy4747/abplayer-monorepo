using System;

namespace ABPlayer
{
    // A repeated lyric is an invitation to flower. Wait for the downbeat after a vocal pickup.
    // Fractions describe populations of buds. Once a patch flowers it stays in the meadow.
    public sealed class BloomScore
    {
        const float Pickup = 2.2f;
        long previous = -1, releasedAt = -1;
        int sections, knownCount = -1;
        float lastDrop = 99;
        public float Before { get; private set; }
        public float Open { get; private set; }
        public float WaveAge { get; private set; } = 99;
        public float Strength { get; private set; }
        public float Anticipation { get; private set; }
        public bool Waiting { get; private set; }

        public void Reset()
        {
            previous = releasedAt = -1;
            knownCount = -1;
            sections = 0;
            Before = Open = Anticipation = Strength = 0;
            WaveAge = lastDrop = 99;
            Waiting = false;
        }

        static float Fraction(int n, int count) =>
            n == 0 ? 0 : n >= count ? 1 : .22f + .78f * n / count;

        void Release(long ms, float target, float strength)
        {
            Before = Open;
            Open = target;
            Strength = strength;
            releasedAt = ms;
            Waiting = false;
        }

        public void Step(MusicDirector director, long ms, float bass, float beat, float dt)
        {
            if (dt <= 0) return;
            bool jump = previous >= 0 && (ms < previous - 350 || ms > previous + 1500);
            var timeline = director.Choruses;
            int count = timeline.Count;
            if (jump || count != knownCount)
            {
                Reset();
                knownCount = count;
            }
            if (count != 0)
            {
                int entered = 0;
                while (entered < count && ms >= timeline[entered].start) entered++;
                float age = entered == 0 ? 99 : (ms - timeline[entered - 1].start) * .001f;
                if (entered > sections)
                {
                    sections = entered;
                    // Never replay a whole succession of waves after seeking or changing worlds.
                    Waiting = !jump && age < Pickup && (previous >= 0 || age < .15f);
                    Before = Open = Fraction(entered - (Waiting ? 1 : 0), count);
                    releasedAt = -1;
                }
                if (Waiting)
                {
                    // The FFT also sees consonants and bright piano attacks. Require low end
                    // on the accent, with a small allowance for the bass envelope catching up.
                    bool pulse = beat >= .46f;
                    for (int i = 0; i < MusicDirector.ShellCount; i++)
                        if (director.ShellAge[i] <= Math.Min(.105f, age + .055f) && director.ShellPower[i] >= .48f)
                            pulse = true;
                    bool accent = pulse && bass >= .5f;
                    // When a whole-song score is available, lock directly onto its verified drop or strong downbeat.
                    float scorePower = 0f;
                    if (director.HasScore && director.Moment.Valid)
                    {
                        var m = director.Moment;
                        bool scoreHit = (m.DropAgeSec <= 0.14f && m.Sample.Energy >= 0.55f)
                            || (m.BeatPulse >= 0.56f && (m.Sample.IsDownbeat || m.Sample.BassOnset >= 0.40f));
                        if (scoreHit)
                        {
                            accent = true;
                            scorePower = Math.Clamp(0.45f * m.Sample.Energy + 0.55f * Math.Max(m.BeatPulse, m.Sample.BassOnset), 0.75f, 1f);
                        }
                    }
                    // Legato choruses still get a slow opening even without percussion.
                    // A silent or inaudible chorus quietly stops waiting instead of releasing a wave.
                    bool audible = director.SpectralEnergy >= .12f || director.Chorus >= .3f;
                    if (!accent && age >= Pickup && !audible) Waiting = false;
                    else if (accent || age >= Pickup)
                    {
                        float strength = accent
                            ? Math.Max(scorePower, Math.Clamp(.5f * bass + .5f * beat, .75f, 1f))
                            : .24f;
                        Release(ms, Fraction(sections, count), strength);
                    }
                }
            }
            else if (!jump && director.DropAge < .18f && lastDrop > .5f)
            {
                // Instrumentals can only announce a surge after it has begun.
                Release(ms, Math.Min(1, Open + .48f), .68f);
            }
            lastDrop = director.DropAge;
            previous = ms;
            WaveAge = releasedAt < 0 ? 99 : Math.Clamp((ms - releasedAt) * .001f, 0, 99);
            float unwind = Math.Clamp(1-WaveAge/.75f, 0, 1);
            Anticipation = Waiting ? 1 : Math.Max(director.Build, count > 0 ? unwind*unwind : 0);
        }
    }
}
