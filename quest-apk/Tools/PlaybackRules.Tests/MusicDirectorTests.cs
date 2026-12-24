using System;
using System.Collections.Generic;
using System.Linq;
using ABPlayer;
using Xunit;

public class MusicDirectorTests
{
    const float Dt = 1f / 72;

    static List<(long ms, string text, string translation)> Song()
    {
        var lines = new List<(long, string, string)>();
        void Add(long s, string t) => lines.Add((s * 1000, t, ""));
        Add(5, "夜色落在海面上"); Add(9, "我听见远方的呼吸"); Add(13, "一盏灯慢慢亮起"); Add(17, "等你回头看");
        Add(20, "回声之海 请带我走"); Add(25, "穿过没有名字的宇宙"); Add(30, "Let it echo, echo on"); Add(35, "直到光把我们淹没");
        Add(45, "第二个夜晚更安静"); Add(50, "所有的星都沉下来");
        Add(55, "回声之海，请带我走"); Add(60, "穿过没有名字的宇宙"); Add(65, "let it echo echo on"); Add(70, "直到光把我们淹没");
        Add(78, "晚安");
        return lines;
    }

    static void Run(MusicDirector d, long from, long to, float level = .4f)
    {
        for (float t = from; t < to; t += Dt * 1000) d.Step((long)t, level, level, level, 0, Dt);
    }

    // A section that is genuinely loud and moving: bands swing around the level with a kick every 0.5 s.
    static void RunLive(MusicDirector d, long from, long to, float level, float swing)
    {
        for (float t = from; t < to; t += Dt * 1000)
        {
            float phase = (t % 500) / 500f;
            float kick = phase < .12f ? 1f : 0f;
            float v = Math.Clamp(level + swing * (kick > 0 ? 1 : -1) * .5f + swing * .3f * MathF.Sin(t * .013f), 0f, 1f);
            d.Step((long)t, v, Math.Clamp(level + swing * .4f * MathF.Sin(t * .021f), 0f, 1f), v * .9f, kick * .9f, Dt);
        }
    }

    [Fact]
    public void ContourFollowsTheMidrangeWhileBassShapesTheAccent()
    {
        var c = new SpectrumContrast();
        var raw = new float[LoungeStageRules.SpectrumPacketLength];
        void Hold(int frames) { for (int i=0; i<frames; i++) c.Step(raw, Dt); }
        raw[9] = .8f;
        Hold(48);
        Assert.True(c.Contour < .2f && c.Phrase > .37f);
        raw[9] = 0;
        raw[17] = .8f;
        Hold(48);
        Assert.True(c.Contour > .72f);
        float high = c.Contour;
        raw[2] = raw[0] = raw[1] = raw[LoungeStageRules.BeatIndex] = 1;
        Hold(10);
        Assert.True(c.Accent > .4f && c.Contour >= high);
        Hold(72);
        Assert.True(c.Accent < .25f && c.Phrase > .4f);
        float held = c.Phrase;
        System.Array.Clear(raw);
        c.Step(raw, 0);
        Assert.Equal(held, c.Phrase);
        Hold(100);
        Assert.True(c.Phrase < .02f && c.Accent < .01f);
        c.Reset();
        Assert.Equal(.5f, c.Contour);
    }

    [Fact]
    public void GardenWaitsForBassAfterThePickupAndRetainsTheFirstBloom()
    {
        var director = new MusicDirector();
        director.SetLyrics(Song());
        var garden = new BloomScore();
        void Frame(long pos, float bass, float beat, float dt = Dt)
        {
            director.Step(pos, bass, .4f, .28f, beat, dt);
            garden.Step(director, pos, bass, beat, dt);
        }
        Frame(19500,.22f,0);
        Assert.True(garden.Anticipation > .85f);
        Frame(20000,.28f,1);
        Assert.True(garden.Waiting);
        Assert.Equal(0,garden.Open);
        Frame(20980,.28f,0);
        Frame(21000,.84f,.88f);
        float first = garden.Open;
        Assert.InRange(first, .42f,.74f);
        Assert.True(garden.Strength >= .75f);
        Assert.Equal(0,garden.WaveAge);
        Frame(21500,.7f,1);
        Assert.Equal(.5f,garden.WaveAge);
        Frame(21900,.85f,1,0);
        Assert.Equal(.5f,garden.WaveAge);
        for (int i=22; i<55; i++) Frame(i*1000,.2f,0);
        Assert.Equal(first,garden.Open);
        Frame(55000,.94f,.84f);
        Assert.Equal(first,garden.Before);
        Assert.Equal(1,garden.Open);
        Frame(60000,.95f,1);
        Assert.Equal(99,garden.WaveAge);
        Assert.Equal(1,garden.Open);
        Frame(7800,.4f,.9f);
        Assert.Equal(0,garden.Open);
        Assert.Equal(99,garden.WaveAge);
    }

    [Fact]
    public void GardenCanFlowerWithoutDrumsOrLyrics()
    {
        var d = new MusicDirector();
        var garden = new BloomScore();
        d.SetLyrics(Song());
        for (int i=19000;i<=22500;i+=20)
        {
            d.Step(i,.16f,.31f,.42f,0,.02f);
            garden.Step(d,i,.16f,0,.02f);
        }
        Assert.True(garden.Open > .5f);
        Assert.InRange(garden.Strength,.1f,.4f);
        Assert.False(garden.Waiting);
        d.Reset();
        d.SetLyrics(null);
        garden.Reset();
        for (int i=0;i<12000;i+=20)
        {
            float volume=i<8000 ? .15f : .8f;
            d.Step(i,volume,volume,volume,0,.02f);
            garden.Step(d,i,volume,0,.02f);
        }
        Assert.InRange(garden.Open,.4f,.6f);
        Assert.True(garden.WaveAge > 1);
    }

    [Fact]
    public void ChorusIsTheRunOfLinesThatReturns()
    {
        var found = MusicDirector.FindChoruses(Song());
        Assert.Equal(2, found.Count);
        Assert.Equal((20000L, 42000L), found[0]);
        Assert.Equal((55000L, 77000L), found[1]);
    }

    [Fact]
    public void SongsWithoutContrastHaveNoStagedChorus()
    {
        Assert.Empty(MusicDirector.FindChoruses(null!));
        Assert.Empty(MusicDirector.FindChoruses(Song().Take(5).ToList()));

        // 同一句连着唱两遍不算副歌。
        var hook = Song().Take(8).ToList();
        hook.Insert(5, (22000, hook[4].text, ""));
        Assert.Empty(MusicDirector.FindChoruses(hook));

        // 整首歌都在重复时没有主副歌反差，退回按响度判断。
        var loop = Enumerable.Range(0, 20).Select(i => (i * 5000L, "around the world " + i % 4, "")).ToList();
        Assert.Empty(MusicDirector.FindChoruses(loop));
    }

    [Fact]
    public void BuildRisesBeforeTheChorusAndCollapsesWhenItLands()
    {
        var d = new MusicDirector();
        d.SetLyrics(Song());
        Run(d, 5000, 14000);
        Assert.Equal(0, d.Build);
        Assert.InRange(d.NextChorus, 5.9f, 6.1f);
        Run(d, 14000, 19900);
        Assert.InRange(d.Build, .9f, 1f);
        Assert.InRange(d.Chorus, 0f, .08f);
        RunLive(d, 19900, 22000, .78f, .3f);
        Assert.InRange(d.Build, 0f, .05f);
        Assert.InRange(d.Chorus, .8f, 1f);
        Assert.InRange(d.DropAge, 1.6f, 2.05f);
        Assert.InRange(d.NextChorus, 32.9f, 33.1f);
        Run(d, 22000, 50000);
        Assert.InRange(d.Chorus, 0f, .08f);
        Run(d, 50000, 80000);
        Assert.Equal(float.MaxValue, d.NextChorus);
    }

    [Fact]
    public void SeekingLandsInTheRightSectionAtOnce()
    {
        var d = new MusicDirector();
        d.SetLyrics(Song());
        Run(d, 5000, 7000);
        d.Step(60000, .85f, .85f, .85f, .6f, Dt);
        Assert.Equal(1, d.Chorus);
        Assert.Equal(5, d.DropAge, 2);
        d.Step(46000, .4f, .4f, .4f, 0, Dt);
        Assert.InRange(d.Chorus, 0f, .1f);
        Assert.Equal(0, d.Build);
    }

    [Fact]
    public void LyricChorusesAloneCannotLightUpSilenceOrAQuietBallad()
    {
        // Pre-scan pending or failed: only the lyrics know where the chorus is.
        var d = new MusicDirector();
        d.SetLyrics(Song());
        Assert.Equal(2, d.Choruses.Count);
        float peakChorus = 0, peakBuild = 0, nearestDrop = 99;
        for (float t = 0; t < 80000; t += Dt * 1000)
        {
            d.Step((long)t, 0, 0, 0, 0, Dt);
            peakChorus = Math.Max(peakChorus, d.Chorus);
            peakBuild = Math.Max(peakBuild, d.Build);
            nearestDrop = Math.Min(nearestDrop, d.DropAge);
        }
        Assert.True(peakChorus < .02f, $"silence bloomed to {peakChorus}");
        Assert.True(peakBuild < .02f, $"silence held its breath at {peakBuild}");
        Assert.True(nearestDrop > 50, $"silence announced a drop {nearestDrop}s old");
        Assert.All(d.ShellAge, a => Assert.Equal(99, a));

        // A hushed ballad keeps its chorus as a faint hint, never a climax.
        d.Reset();
        peakChorus = 0;
        for (float t = 0; t < 80000; t += Dt * 1000)
        {
            d.Step((long)t, .18f, .22f, .14f, 0, Dt);
            peakChorus = Math.Max(peakChorus, d.Chorus);
        }
        Assert.True(peakChorus < .2f, $"quiet ballad bloomed to {peakChorus}");
    }

    [Fact]
    public void ScoredSilenceWithLyricChorusesStaysDark()
    {
        var packed = new float[80 * 72 * LoungeStageRules.SpectrumPacketLength];
        var score = MusicScore.FromSpectrumTimeline(packed, 72f);
        Assert.NotNull(score);
        var d = new MusicDirector();
        d.SetScore(score);
        d.SetLyrics(Song());
        Assert.True(d.HasScore);
        float peakChorus = 0, peakBuild = 0, nearestDrop = 99;
        for (float t = 0; t < 79000; t += Dt * 1000)
        {
            d.Step((long)t, 0, 0, 0, 0, Dt);
            peakChorus = Math.Max(peakChorus, d.Chorus);
            peakBuild = Math.Max(peakBuild, d.Build);
            nearestDrop = Math.Min(nearestDrop, d.DropAge);
        }
        Assert.True(peakChorus < .02f, $"scored silence bloomed to {peakChorus}");
        Assert.True(peakBuild < .02f, $"scored silence held its breath at {peakBuild}");
        Assert.True(nearestDrop > 50, $"scored silence announced a drop {nearestDrop}s old");
        Assert.All(d.ShellAge, a => Assert.Equal(99, a));
    }

    [Fact]
    public void InstrumentalsUseLoudnessAndPausingFreezesTheScene()
    {
        var d = new MusicDirector();
        Run(d, 0, 20000, .2f);
        Assert.InRange(d.Chorus, 0f, .01f);
        Run(d, 20000, 23000, .8f);
        Assert.InRange(d.Chorus, .8f, 1f);
        float chorus = d.Chorus, age = d.ShellAge[0];
        d.Step(23000, 1, 1, 1, 1, 0);
        Assert.Equal(chorus, d.Chorus);
        Assert.Equal(age, d.ShellAge[0]);
    }

    [Fact]
    public void EachBeatSendsOneShell()
    {
        var d = new MusicDirector();
        d.Step(0, .4f, .4f, .4f, 0, Dt);
        for (int i = 0; i < 6; i++) d.Step(20, .4f, .4f, .4f, .9f, Dt);
        Assert.Single(d.ShellAge, a => a < 1);
        for (int i = 0; i < 30; i++) d.Step(200, .4f, .4f, .4f, 0, Dt);
        d.Step(700, .4f, .4f, .4f, .9f, Dt);
        Assert.Equal(2, d.ShellAge.Count(a => a < 1));
    }

    [Fact]
    public void ALoudSongRestsLowAndPeaksOnlyOnItsOwnLouderSection()
    {
        // No pre-scan, no lyrics: a track that is loud and busy from the first second.
        var d = new MusicDirector();
        RunLive(d, 0, 40000, .68f, .3f);
        Assert.True(d.Chorus < .35f, $"a loud verse should rest, got {d.Chorus}");
        RunLive(d, 40000, 44000, .92f, .35f);
        Assert.True(d.Chorus > .7f, $"its louder chorus should peak, got {d.Chorus}");
        RunLive(d, 44000, 60000, .68f, .3f);
        Assert.True(d.Chorus < .4f, $"back to the verse it should settle, got {d.Chorus}");
    }

    [Fact]
    public void ScoredLoudSongIsJudgedAgainstItsOwnSpread()
    {
        const int fps = 72;
        int frames = 90 * fps;
        var packed = new float[frames * LoungeStageRules.SpectrumPacketLength];
        float Level(float t) => t >= 70 && t < 82 ? .95f : .7f;
        for (int i = 0; i < frames; i++)
        {
            float t = i / (float)fps, beat = (t * 2) % 1 < .12f ? 1 : 0, lv = Level(t);
            int o = i * LoungeStageRules.SpectrumPacketLength;
            for (int b = 0; b < LoungeStageRules.SpectrumBands; b++)
                packed[o + b] = Math.Clamp(lv * (.7f + .3f * MathF.Sin(t * 3 + b)) + .2f * beat, 0, 1);
            packed[o + LoungeStageRules.BassIndex] = packed[o + LoungeStageRules.MidIndex] = packed[o + LoungeStageRules.HighIndex] = lv;
            packed[o + LoungeStageRules.BeatIndex] = beat;
        }
        var score = MusicScore.FromSpectrumTimeline(packed, fps);
        Assert.NotNull(score);
        var d = new MusicDirector();
        d.SetScore(score);
        float Step(long from, long to)
        {
            for (float t = from; t < to; t += Dt * 1000)
            {
                float lv = Level(t / 1000f), beat = (t / 1000f * 2) % 1 < .12f ? .9f : 0;
                d.Step((long)t, lv, lv * .95f, lv * .85f, beat, Dt);
            }
            return d.Chorus;
        }
        float verse = Step(0, 60000);
        float peak = Step(60000, 78000);
        Assert.True(verse < .35f, $"loud scored verse should rest, got {verse}");
        Assert.True(peak > .6f, $"its louder section should peak, got {peak}");
    }

    [Fact]
    public void ScoredWhisperBalladStaysLowEvenThoughItsScoreIsNormalised()
    {
        const int fps = 72;
        int frames = 60 * fps;
        var packed = new float[frames * LoungeStageRules.SpectrumPacketLength];
        float Level(float t) => t >= 30 && t < 45 ? .26f : .14f; // a soft verse and a slightly fuller chorus
        for (int i = 0; i < frames; i++)
        {
            float t = i / (float)fps, lv = Level(t);
            int o = i * LoungeStageRules.SpectrumPacketLength;
            for (int b = 0; b < LoungeStageRules.SpectrumBands; b++) packed[o + b] = lv * (.8f + .2f * MathF.Sin(t + b));
            packed[o + LoungeStageRules.BassIndex] = packed[o + LoungeStageRules.MidIndex] = packed[o + LoungeStageRules.HighIndex] = lv;
        }
        var d = new MusicDirector();
        d.SetScore(MusicScore.FromSpectrumTimeline(packed, fps));
        Assert.True(d.HasScore);
        float peak = 0;
        for (float t = 0; t < 58000; t += Dt * 1000)
        {
            float lv = Level(t / 1000f);
            d.Step((long)t, lv, lv, lv, 0, Dt);
            peak = Math.Max(peak, d.Chorus);
        }
        Assert.True(peak < .3f, $"a whisper ballad's chorus should stay gentle, got {peak}");
    }

    [Fact]
    public void StageSpectrumCapsHoldThenFallWhileTheBodyLags()
    {
        int n = LoungeStageRules.SpectrumBands;
        float[] level = new float[n], peak = new float[n], hold = new float[n], body = new float[n];
        level[3] = .9f;
        LoungeStageRules.StepSpectrumPeaks(level, peak, hold, body, Dt);
        Assert.Equal(.9f, peak[3]);
        Assert.InRange(body[3], .01f, .1f);
        level[3] = .1f;
        for (int i = 0; i < 9; i++) LoungeStageRules.StepSpectrumPeaks(level, peak, hold, body, Dt);
        Assert.Equal(.9f, peak[3]);           // still resting on the cap
        for (int i = 0; i < 36; i++) LoungeStageRules.StepSpectrumPeaks(level, peak, hold, body, Dt);
        Assert.InRange(peak[3], .45f, .75f);  // falling at a constant speed
        for (int i = 0; i < 144; i++) LoungeStageRules.StepSpectrumPeaks(level, peak, hold, body, Dt);
        Assert.Equal(.1f, peak[3], 3);        // lands on the bar, never below it
        Assert.InRange(body[3], .09f, .2f);
        float frozen = peak[3];
        LoungeStageRules.StepSpectrumPeaks(level, peak, hold, body, 0);
        Assert.Equal(frozen, peak[3]);        // paused music freezes the caps
        Assert.All(peak, p => Assert.InRange(p, 0f, 1f));
    }

    [Fact]
    public void ContrastDarkensASteadyFloorAndKeepsKicks()
    {
        var c = new SpectrumContrast();
        var spectrum = new float[LoungeStageRules.SpectrumPacketLength];
        for (int i = 0; i < 1440; i++)
        {
            bool kick = i % 45 < 4;
            for (int b = 0; b < LoungeStageRules.SpectrumBands; b++) spectrum[b] = kick ? .95f : .62f;
            c.Step(spectrum, Dt);
            Assert.All(c.Values, v => Assert.InRange(v, 0f, 1f));
        }
        Assert.InRange(c.Values[LoungeStageRules.BassIndex], 0f, .15f);
        for (int b = 0; b < LoungeStageRules.SpectrumBands; b++) spectrum[b] = .95f;
        c.Step(spectrum, Dt);
        Assert.InRange(c.Values[LoungeStageRules.BassIndex], .85f, 1f);
        c.Reset();
        Assert.All(c.Values, v => Assert.Equal(0, v));
    }
}
