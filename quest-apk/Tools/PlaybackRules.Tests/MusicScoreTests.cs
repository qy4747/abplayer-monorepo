using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using ABPlayer;
using Xunit;

public class MusicScoreTests
{
    static byte[] BuildBinaryScore(
        int durationMs, int hopMs, int frameCount,
        float bpm, float phaseMs, float confidence,
        Action<BinaryWriter> writeFrames,
        (int timeMs, byte strength, byte barIdx, byte kind)[] beats,
        (int startMs, int endMs, byte kind, byte energy, byte peak, byte dyn, float centroid)[] sections,
        (int timeMs, byte intensity, byte buildupDeci, byte kind)[] cues,
        ushort version = MusicScore.Version1,
        ushort stride = MusicScore.FrameStrideV1)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        w.Write(MusicScore.Magic);
        w.Write(version);
        w.Write(stride);
        w.Write(durationMs);
        w.Write(hopMs);
        w.Write(frameCount);
        w.Write(bpm);
        w.Write(phaseMs);
        w.Write(confidence);
        w.Write((ushort)beats.Length);
        w.Write((ushort)sections.Length);
        w.Write((ushort)cues.Length);
        w.Write((ushort)0);

        writeFrames(w);

        foreach (var b in beats)
        {
            w.Write(b.timeMs);
            w.Write(b.strength);
            w.Write(b.barIdx);
            w.Write(b.kind);
            w.Write((byte)0);
        }
        foreach (var s in sections)
        {
            w.Write(s.startMs);
            w.Write(s.endMs);
            w.Write(s.kind);
            w.Write(s.energy);
            w.Write(s.peak);
            w.Write(s.dyn);
            w.Write(s.centroid);
        }
        foreach (var c in cues)
        {
            w.Write(c.timeMs);
            w.Write(c.intensity);
            w.Write(c.buildupDeci);
            w.Write(c.kind);
            w.Write((byte)0);
        }
        w.Flush();
        return ms.ToArray();
    }

    static MusicScore CreateStructuredBinaryScore()
    {
        const int hopMs = 20;
        const int durationMs = 60_000;
        const int frames = durationMs / hopMs;
        var beats = new List<(int, byte, byte, byte)>();
        for (int i = 0; i < 120; i++)
        {
            int t = i * 500; // 120 BPM
            byte barIdx = (byte)(i & 3);
            byte kind = barIdx == 0 ? (byte)ScoreBeatKind.Downbeat : (byte)ScoreBeatKind.Normal;
            byte str = barIdx == 0 ? (byte)230 : (byte)160;
            beats.Add((t, str, barIdx, kind));
        }

        var sections = new[]
        {
            (0, 15_000, (byte)ScoreSectionKind.Intro, (byte)60, (byte)90, (byte)50, 0.35f),
            (15_000, 20_000, (byte)ScoreSectionKind.Build, (byte)140, (byte)210, (byte)180, 0.55f),
            (20_000, 42_000, (byte)ScoreSectionKind.Chorus, (byte)235, (byte)255, (byte)230, 0.72f),
            (42_000, 60_000, (byte)ScoreSectionKind.Outro, (byte)55, (byte)85, (byte)45, 0.30f)
        };
        var cues = new[]
        {
            (20_000, (byte)245, (byte)50, (byte)ScoreCueKind.Drop),
            (42_000, (byte)190, (byte)15, (byte)ScoreCueKind.Breakdown)
        };

        byte[] raw = BuildBinaryScore(
            durationMs, hopMs, frames, 120f, 0f, 0.92f,
            w =>
            {
                for (int i = 0; i < frames; i++)
                {
                    int tMs = i * hopMs;
                    bool inChorus = tMs >= 20_000 && tMs < 42_000;
                    bool onBeat = (tMs % 500) == 0;
                    byte e = inChorus ? (byte)230 : (tMs >= 15_000 && tMs < 20_000 ? (byte)150 : (byte)50);
                    byte onset = onBeat ? (byte)240 : (byte)20;
                    w.Write(inChorus ? (byte)220 : (byte)60); // bass
                    w.Write(inChorus ? (byte)190 : (byte)55); // lowMid
                    w.Write(inChorus ? (byte)210 : (byte)80); // mid
                    w.Write(inChorus ? (byte)180 : (byte)40); // high
                    w.Write(e);                                // energy
                    w.Write(onset);                            // onset
                    w.Write(onBeat && inChorus ? (byte)240 : (byte)10); // bassOnset
                    w.Write(inChorus ? (byte)190 : (byte)90); // centroid
                    w.Write(inChorus ? (byte)200 : (byte)70); // vocal
                    w.Write(Math.Abs(tMs - 20_000) < 100 ? (byte)250 : (byte)15); // novelty
                    w.Write(onBeat ? (byte)210 : (byte)80);   // crispness
                    byte fl = (byte)(onBeat ? MusicScore.FlagBeat : 0);
                    if (onBeat && (tMs % 2000) == 0) fl |= MusicScore.FlagDownbeat;
                    w.Write(fl);
                }
            },
            beats.ToArray(), sections, cues);

        var score = MusicScore.FromBinary(raw);
        Assert.NotNull(score);
        return score!;
    }

    [Fact]
    public void BinaryParsingValidatesHeaderAndRejectsCorruptPayloads()
    {
        Assert.Null(MusicScore.FromBinary(null!));
        Assert.Null(MusicScore.FromBinary(new byte[10]));
        var badMagic = new byte[MusicScore.HeaderBytes];
        Assert.Null(MusicScore.FromBinary(badMagic));

        var score = CreateStructuredBinaryScore();
        Assert.True(score.IsReady);
        Assert.True(score.HasBeatGrid);
        Assert.Equal(60_000, score.DurationMs);
        Assert.Equal(20, score.HopMs);
        Assert.Equal(120f, score.Bpm, 2);
        Assert.Equal(0.5f, score.BeatPeriodSec, 3);
        Assert.Equal(120, score.Beats.Count);
        Assert.Equal(4, score.Sections.Count);
        Assert.Equal(2, score.Cues.Count);
    }

    [Fact]
    public void LookaheadSamplingAndQueriesSupportFountainFlightTime()
    {
        var score = CreateStructuredBinaryScore();

        // Linear interpolation between quiet frame (19980 ms) and chorus beat frame (20000 ms).
        var mid = score.SampleAt(19_990);
        Assert.InRange(mid.Energy, 0.65f, 0.85f);

        // Fountain jet with 0.45s flight time queries ahead at 19550 ms and sees the 20000 ms drop beat!
        var ahead = score.SampleAhead(19_550, 0.45f);
        Assert.True(ahead.Energy > 0.85f);
        Assert.True(ahead.BassOnset > 0.85f);

        // Next downbeat lookup from 19550 ms within 0.6s finds exact 20000 ms downbeat.
        Assert.True(score.TryFindNextBeat(19_550, 0.6f, out var nextDown, minStrength: 0.7f, downbeatOnly: true));
        Assert.Equal(20_000, nextDown.TimeMs);
        Assert.True(nextDown.IsDownbeat);

        // Next Drop cue lookup from 18000 ms within 3s finds 20000 ms drop.
        Assert.True(score.TryFindNextCue(18_000, 3.0f, out var dropCue, ScoreCueKind.Drop));
        Assert.Equal(20_000, dropCue.TimeMs);
        Assert.True(dropCue.Intensity > 0.9f);

        // Window average energy and peak queries.
        float introAvg = score.SampleAverageEnergy(2_000, 6_000);
        float chorusAvg = score.SampleAverageEnergy(22_000, 26_000);
        Assert.True(chorusAvg > introAvg + 0.5f);
        score.SamplePeak(19_600, 20_200, out float pkE, out float pkO, out long pkT);
        Assert.True(pkE > 0.85f && pkO > 0.85f);
        Assert.Equal(20_000, pkT);
    }

    [Fact]
    public void QueryAtTracksBeatBarPhaseBuildAndDropContinuously()
    {
        var score = CreateStructuredBinaryScore();

        // 19.25s: 0.75s before the 20s drop -> Build high, Chorus 0, beat 2 of 4 (barPhase 0.625).
        var pre = score.QueryAt(19_250);
        Assert.True(pre.Valid);
        Assert.Equal(ScoreSectionKind.Build, pre.Section.Kind);
        Assert.True(pre.HasNextSection && pre.NextSection.Kind == ScoreSectionKind.Chorus);
        Assert.InRange(pre.SecondsToNextDrop, 0.74f, 0.76f);
        Assert.True(pre.Build > 0.6f);
        Assert.Equal(0f, pre.Chorus);
        Assert.InRange(pre.BeatPhase, 0.48f, 0.52f);
        Assert.InRange(pre.SecondsToNextBeat, 0.24f, 0.26f);
        Assert.InRange(pre.SecondsToNextDownbeat, 0.74f, 0.76f);

        // 21.0s: 1s inside Chorus -> Chorus 1, Build 0, DropAge 1.0s, BeatInBar = 2.
        var inside = score.QueryAt(21_000);
        Assert.Equal(ScoreSectionKind.Chorus, inside.Section.Kind);
        Assert.InRange(inside.Chorus, 0.98f, 1.0f);
        Assert.Equal(0f, inside.Build);
        Assert.InRange(inside.DropAgeSec, 0.99f, 1.01f);
        Assert.Equal(2, inside.BeatInBar);
        Assert.InRange(inside.BarPhase, 0.49f, 0.51f);
    }

    [Fact]
    public void WithLyricsFusesLyricChorusWithoutMutatingOriginal()
    {
        var baseScore = CreateStructuredBinaryScore();
        var lyrics = new List<(long ms, string text, string translation)>
        {
            (2000, "前奏轻声开口", ""),
            (6000, "风吹过水面", ""),
            (10000, "等待灯火亮起", ""),
            (20000, "喷泉升向夜空", ""),
            (25000, "万道水柱如银河", ""),
            (30000, "在鼓点里绽放", ""),
            (44000, "喷泉升向夜空", ""),
            (49000, "万道水柱如银河", ""),
            (54000, "在鼓点里绽放", "")
        };

        var fused = baseScore.WithLyrics(lyrics);
        Assert.False(baseScore.HasLyricFusion);
        Assert.True(fused.HasLyricFusion);
        Assert.Equal(2, fused.ChorusSpans.Count);
        Assert.True(fused.TryFindNextCue(40_000, 8.0f, out var secondDrop, ScoreCueKind.Drop));
        Assert.InRange(secondDrop.TimeMs, 43_500, 46_500);
    }

    [Fact]
    public void DirectorUsesPreScannedScoreAndFallsBackCleanlyWhenCleared()
    {
        var score = CreateStructuredBinaryScore();
        var d = new MusicDirector();
        d.SetScore(score);
        Assert.True(d.HasScore);

        // Advance near the 20s drop without passing live beat spikes; score drives Build & Drop!
        for (long t = 15_000; t < 19_800; t += 20)
            d.Step(t, 0.2f, 0.2f, 0.2f, 0f, 0.02f);

        Assert.True(d.Build > 0.7f);
        Assert.InRange(d.NextChorus, 0.15f, 0.30f);
        Assert.True(d.TryFindNextBeat(19_800, 0.5f, out var nextBeat, downbeatOnly: true));
        Assert.Equal(20_000, nextBeat.TimeMs);
        Assert.True(d.SampleAhead(19_600, 0.4f).Energy > 0.85f);

        // Seek straight into chorus -> immediate Chorus=1 and valid Moment.
        d.Step(25_000, 0.2f, 0.2f, 0.2f, 0f, 0.02f);
        Assert.InRange(d.Chorus, 0.95f, 1.0f);
        Assert.True(d.Moment.Valid);
        Assert.Equal(ScoreSectionKind.Chorus, d.Moment.Section.Kind);

        // Clearing score restores live fallback behavior without error.
        d.SetScore(null);
        Assert.False(d.HasScore);
        d.Step(25_020, 0.2f, 0.2f, 0.2f, 0f, 0.02f);
        Assert.False(d.Moment.Valid);
    }

    [Fact]
    public void SpectrumTimelineAndPreviewBuildersProduceUsableScores()
    {
        var preview = MusicScore.CreatePreviewScore(120_000, 128f);
        Assert.True(preview.IsReady && preview.HasBeatGrid);
        Assert.Equal(128f, preview.Bpm, 1);
        Assert.True(preview.Sections.Count >= 5);
        Assert.True(preview.Cues.Count >= 2);

        // Build from a 30s 72-fps synthetic 36-float spectrum timeline (same format as MusicWorldLab).
        int fps = 72;
        int packets = 30 * fps;
        var packed = new float[packets * LoungeStageRules.SpectrumPacketLength];
        var pkt = new float[LoungeStageRules.SpectrumPacketLength];
        for (int i = 0; i < packets; i++)
        {
            float t = i / (float)fps;
            LoungeStageRules.SynthesizePreviewSpectrum(t, pkt);
            // Make second half much louder so novelty segments a chorus.
            float gain = t >= 12f && t < 24f ? 1f : 0.3f;
            for (int k = 0; k < 35; k++) pkt[k] *= gain;
            Array.Copy(pkt, 0, packed, i * LoungeStageRules.SpectrumPacketLength, LoungeStageRules.SpectrumPacketLength);
        }

        var fromSpec = MusicScore.FromSpectrumTimeline(packed, fps);
        Assert.NotNull(fromSpec);
        Assert.True(fromSpec!.IsReady);
        Assert.True(fromSpec.Beats.Count >= 20);
        Assert.InRange(fromSpec.Bpm, 110f, 130f);
    }

    [Fact]
    public void SpectrumContrastAnchorsQuietIntroBelowChorusWhenScoreIsPresent()
    {
        var score = CreateStructuredBinaryScore();
        var cIntro = new SpectrumContrast();
        var cChorus = new SpectrumContrast();
        var raw = new float[LoungeStageRules.SpectrumPacketLength];
        for (int b = 0; b < LoungeStageRules.SpectrumBands; b++) raw[b] = 0.72f;
        raw[LoungeStageRules.BassIndex] = 0.72f;
        raw[LoungeStageRules.MidIndex] = 0.72f;
        raw[LoungeStageRules.HighIndex] = 0.72f;
        raw[LoungeStageRules.BeatIndex] = 0.30f;

        var introMoment = score.QueryAt(5_000);
        var chorusMoment = score.QueryAt(25_000);
        for (int i = 0; i < 60; i++)
        {
            cIntro.Step(raw, 1f / 72f, introMoment);
            cChorus.Step(raw, 1f / 72f, chorusMoment);
        }

        Assert.True(cChorus.Values[LoungeStageRules.BassIndex] > cIntro.Values[LoungeStageRules.BassIndex] + 0.15f);
        Assert.True(cChorus.Values[LoungeStageRules.MidIndex] > cIntro.Values[LoungeStageRules.MidIndex] + 0.15f);
    }

    [Fact]
    public void BloomScoreLocksToScoreDropEvenWithoutHeavyLiveBass()
    {
        var score = CreateStructuredBinaryScore();
        var director = new MusicDirector();
        director.SetScore(score);
        var garden = new BloomScore();

        // Advance right up to the 20s drop -> Anticipation rises smoothly.
        for (long t = 18_500; t < 19_960; t += 20)
        {
            director.Step(t, 0.2f, 0.2f, 0.2f, 0f, 0.02f);
            garden.Step(director, t, 0.2f, 0f, 0.02f);
        }
        Assert.True(garden.Anticipation > 0.75f);
        Assert.Equal(0f, garden.Open);

        // Cross the exact 20000 ms drop -> BloomScore opens immediately at full strength via score cue!
        director.Step(20_000, 0.25f, 0.25f, 0.25f, 0f, 0.02f);
        garden.Step(director, 20_000, 0.25f, 0f, 0.02f);
        Assert.False(garden.Waiting);
        Assert.True(garden.Open > 0.9f);
        Assert.True(garden.Strength >= 0.75f);
        Assert.Equal(0f, garden.WaveAge);
    }

    [Fact]
    public void DirectorSuppressesGhostBeatsInDrumlessSlowBurnIntros()
    {
        // Build a score whose intro beats (0..15s) have Strength=0 (drumless), and chorus beats (20..40s) have Strength=0.88.
        const int hopMs = 20;
        const int durationMs = 45_000;
        const int frames = durationMs / hopMs;
        var beats = new List<(int, byte, byte, byte)>();
        for (int i = 0; i < 60; i++)
        {
            int t = i * 750; // 80 BPM slow ballad
            bool hasDrums = t >= 20_000;
            byte str = hasDrums ? (byte)225 : (byte)0;
            beats.Add((t, str, (byte)(i & 3), (byte)((i & 3) == 0 ? ScoreBeatKind.Downbeat : ScoreBeatKind.Normal)));
        }
        var sections = new[]
        {
            (0, 20_000, (byte)ScoreSectionKind.Intro, (byte)45, (byte)70, (byte)20, 0.40f),
            (20_000, 45_000, (byte)ScoreSectionKind.Chorus, (byte)220, (byte)250, (byte)210, 0.65f)
        };
        var cues = new[] { (20_000, (byte)240, (byte)40, (byte)ScoreCueKind.Drop) };
        byte[] raw = BuildBinaryScore(durationMs, hopMs, frames, 80f, 0f, 0.85f,
            w =>
            {
                for (int i = 0; i < frames; i++)
                {
                    bool ch = i * hopMs >= 20_000;
                    for (int k = 0; k < 11; k++) w.Write(ch ? (byte)210 : (byte)40);
                    w.Write((byte)0);
                }
            },
            beats.ToArray(), sections, cues);

        var score = MusicScore.FromBinary(raw)!;
        var d = new MusicDirector();
        d.SetScore(score);

        // Traverse 10 seconds of drumless intro: zero ghost beat shells should fire!
        for (long t = 1_000; t < 11_000; t += 20)
            d.Step(t, 0.15f, 0.20f, 0.12f, 0f, 0.02f);
        Assert.All(d.ShellAge, a => Assert.True(a >= 99f));

        // Enter chorus at 20s..23s: real accented beats fire shells!
        for (long t = 19_500; t < 23_000; t += 20)
            d.Step(t, 0.6f, 0.5f, 0.4f, 0f, 0.02f);
        Assert.Contains(d.ShellAge, a => a < 1f);
    }

    [Fact]
    public void LyricOffsetClampsAndShiftsClockCleanly()
    {
        Assert.Equal(-5000, LoungeStageRules.ClampLyricOffsetMs(-9999));
        Assert.Equal(5000, LoungeStageRules.ClampLyricOffsetMs(8200));
        Assert.Equal(1500L, LoungeStageRules.ApplyLyricOffset(1000L, 500));
        Assert.Equal(0L, LoungeStageRules.ApplyLyricOffset(200L, -500));
        Assert.Equal("同步 0.0s", LoungeStageRules.FormatLyricOffset(0));
        Assert.Equal("提前 +0.3s", LoungeStageRules.FormatLyricOffset(300));
        Assert.Equal("延后 -0.5s", LoungeStageRules.FormatLyricOffset(-500));
    }

    [Fact]
    public void DirectorFiresPunchyShellsOnModerateVerseBeats()
    {
        const int hopMs = 20;
        const int durationMs = 20_000;
        const int frames = durationMs / hopMs;
        var beats = new List<(int, byte, byte, byte)>();
        for (int i = 0; i < 32; i++)
            beats.Add((i * 500, (byte)80, (byte)(i & 3), (byte)((i & 3) == 0 ? ScoreBeatKind.Downbeat : ScoreBeatKind.Normal)));
        var sections = new[] { (0, durationMs, (byte)ScoreSectionKind.Verse, (byte)110, (byte)150, (byte)90, 0.50f) };
        byte[] raw = BuildBinaryScore(durationMs, hopMs, frames, 120f, 0f, 0.90f,
            w =>
            {
                for (int i = 0; i < frames; i++)
                {
                    for (int k = 0; k < 11; k++) w.Write((byte)110);
                    w.Write((byte)0);
                }
            },
            beats.ToArray(), sections, Array.Empty<(int, byte, byte, byte)>());

        var score = MusicScore.FromBinary(raw)!;
        var d = new MusicDirector();
        d.SetScore(score);
        for (long t = 0; t <= 2200; t += 20)
            d.Step(t, 0.35f, 0.35f, 0.25f, 0.2f, 0.02f);

        Assert.Contains(d.ShellAge, a => a < 0.6f);
        Assert.Contains(d.ShellPower, p => p >= 0.45f);
    }

    [Fact]
    public void DirectorRecognizesExplicitChorusTagsAndMetadataHints()
    {
        var tagged = new List<(long ms, string text, string translation)>
        {
            (1_000, "作词：林夕", ""),
            (3_000, "作曲：陈辉阳", ""),
            (10_000, "[主歌]", ""),
            (12_000, "街灯亮起的时候", ""),
            (25_000, "[预副歌]", ""),
            (26_000, "空气开始慢慢静止", ""),
            (38_000, "【副歌】", ""),
            (40_000, "这一次我不再回头", ""),
            (46_000, "穿过漫长的黑夜", ""),
            (54_000, "[桥段]", ""),
            (56_000, "安静听风吹过", ""),
            (72_000, "Chorus: 这一次我不再回头", ""),
            (78_000, "穿过漫长的黑夜", ""),
            (86_000, "[尾声]", ""),
            (88_000, "晚安", "")
        };

        var choruses = MusicDirector.FindChoruses(tagged);
        Assert.Equal(2, choruses.Count);
        Assert.Equal(40_000L, choruses[0].start);
        Assert.InRange(choruses[0].end, 52_000L, 54_000L);
        Assert.Equal(72_000L, choruses[1].start);
        Assert.InRange(choruses[1].end, 84_000L, 86_000L);

        // Explicit [chorus:mm:ss-mm:ss] metadata in raw LRC is also parsed into ChorusHints.
        string rawLrc = "[chorus:00:42.00-01:08.50]\n[00:10.00]第一句\n[00:42.00]高潮第一句\n";
        var parsed = LoungeLyrics.Parse(rawLrc);
        Assert.Single(parsed.ChorusHints);
        Assert.Equal((42_000L, 68_500L), parsed.ChorusHints[0]);
        var fromHints = MusicDirector.FindChoruses(parsed.Lines, null, parsed.ChorusHints);
        Assert.Single(fromHints);
        Assert.Equal((42_000L, 68_500L), fromHints[0]);
    }

    [Fact]
    public void DirectorFuzzyMatchesDuetPrefixesMinorVariationsAndSlowBallads()
    {
        var lines = new List<(long ms, string text, string translation)>
        {
            (1_000, "作词：方文山", ""),
            (3_000, "作曲：周杰伦", ""),
            (8_000, "男：窗外的雨滴落在青石板", ""),
            (22_000, "女：思念沿着屋檐慢慢滑落", ""),
            (36_000, "男：因为爱情不会轻易悲伤啊", ""),
            (50_000, "女：所以一切都是幸福的模样", ""),
            (64_000, "男：安静走过下一个路口", ""),
            (78_000, "女：风把回忆吹向远方", ""),
            (92_000, "合：因为爱情不会轻易悲伤", ""),
            (106_000, "合：所以一切都是幸福的模样呀", ""),
            (122_000, "作词：方文山", "") // Repeated credit line should never trigger chorus!
        };

        var choruses = MusicDirector.FindChoruses(lines);
        Assert.Equal(2, choruses.Count);
        Assert.Equal(36_000L, choruses[0].start);
        Assert.Equal(92_000L, choruses[1].start);
    }

    [Fact]
    public void WithLyricsSplitsRepeatedQuietPreChorusAndPrunesFalseVerseDrops()
    {
        // Audio has quiet Verse (0..22s), quiet repeated Pre-Chorus (22..32s & 62..72s),
        // and loud explosive Chorus (32..50s & 72..90s), PLUS a false audio Drop cue at 12s!
        const int hopMs = 20;
        const int durationMs = 100_000;
        const int frames = durationMs / hopMs;
        var beats = new List<(int, byte, byte, byte)>();
        for (int i = 0; i < 200; i++)
            beats.Add((i * 500, (byte)200, (byte)(i & 3), (byte)((i & 3) == 0 ? ScoreBeatKind.Downbeat : ScoreBeatKind.Normal)));
        var sections = new[]
        {
            (0, 22_000, (byte)ScoreSectionKind.Verse, (byte)70, (byte)95, (byte)55, 0.42f),
            (22_000, 32_000, (byte)ScoreSectionKind.Build, (byte)95, (byte)120, (byte)75, 0.48f),
            (32_000, 50_000, (byte)ScoreSectionKind.Chorus, (byte)225, (byte)250, (byte)215, 0.68f),
            (50_000, 62_000, (byte)ScoreSectionKind.Verse, (byte)75, (byte)100, (byte)60, 0.44f),
            (62_000, 72_000, (byte)ScoreSectionKind.Build, (byte)95, (byte)120, (byte)75, 0.48f),
            (72_000, 90_000, (byte)ScoreSectionKind.Chorus, (byte)230, (byte)255, (byte)220, 0.70f),
            (90_000, 100_000, (byte)ScoreSectionKind.Outro, (byte)55, (byte)80, (byte)40, 0.38f)
        };
        // Intentionally inject a bogus audio Drop cue at 12_000ms (inside quiet verse)!
        var cues = new[]
        {
            (12_000, (byte)180, (byte)45, (byte)ScoreCueKind.Drop),
            (32_000, (byte)245, (byte)45, (byte)ScoreCueKind.Drop),
            (72_000, (byte)250, (byte)45, (byte)ScoreCueKind.Drop)
        };

        byte[] raw = BuildBinaryScore(durationMs, hopMs, frames, 120f, 0f, 0.92f,
            w =>
            {
                for (int i = 0; i < frames; i++)
                {
                    int ms = i * hopMs;
                    bool loudChorus = (ms >= 32_000 && ms < 50_000) || (ms >= 72_000 && ms < 90_000);
                    bool preChorus = (ms >= 22_000 && ms < 32_000) || (ms >= 62_000 && ms < 72_000);
                    byte e = loudChorus ? (byte)230 : (preChorus ? (byte)95 : (byte)68);
                    byte onset = (ms == 32_000 || ms == 72_000) ? (byte)245 : (loudChorus ? (byte)150 : (byte)50);
                    w.Write(e); w.Write(e); w.Write(e); w.Write(e);
                    w.Write(e); w.Write(onset); w.Write(onset);
                    w.Write((byte)128); w.Write(e); w.Write((byte)40); w.Write((byte)90);
                    w.Write((byte)0);
                }
            },
            beats.ToArray(), sections, cues);

        var baseScore = MusicScore.FromBinary(raw)!;
        var lyrics = new List<(long ms, string text, string translation)>
        {
            (4_000, "夜色刚刚落下来", ""),
            (10_000, "街角只剩一盏灯", ""),
            // Repeated quiet Pre-Chorus:
            (22_000, "深呼吸数到三", ""),
            (27_000, "心跳已经藏不住", ""),
            // Explosive Chorus:
            (32_000, "冲破这片沉默的夜空", ""),
            (38_000, "让所有星光同时坠落", ""),
            (44_000, "听见大海在耳边呼啸", ""),
            (52_000, "第二段故事换了风景", ""),
            // Repeated quiet Pre-Chorus 2:
            (62_000, "深呼吸数到三", ""),
            (67_000, "心跳已经藏不住", ""),
            // Explosive Chorus 2:
            (72_000, "冲破这片沉默的夜空", ""),
            (78_000, "让所有星光同时坠落", ""),
            (84_000, "听见大海在耳边呼啸", ""),
            (92_000, "灯火慢慢熄灭", "")
        };

        var fused = baseScore.WithLyrics(lyrics);
        Assert.True(fused.HasLyricFusion);
        Assert.Equal(2, fused.ChorusSpans.Count);
        // Leading quiet Pre-Chorus (22..32s & 62..72s) MUST be split off so Chorus lands at 32s & 72s!
        Assert.Equal(32_000L, fused.ChorusSpans[0].start);
        Assert.Equal(72_000L, fused.ChorusSpans[1].start);

        // Bogus verse drop at 12s MUST be pruned -> Build at 11s is 0!
        var atVerse = fused.QueryAt(11_000);
        Assert.Equal(0f, atVerse.Build);
        Assert.Equal(0f, atVerse.Chorus);

        // Pre-chorus right before 32s builds smoothly, and 32.5s is full Chorus!
        var atPre = fused.QueryAt(30_500);
        Assert.True(atPre.Build > 0.45f);
        Assert.Equal(0f, atPre.Chorus);
        var atChorus = fused.QueryAt(32_500);
        Assert.True(atChorus.Chorus > 0.95f);
    }

    [Fact]
    public void ParsesAbmsV2DrumsChromaHarmonyAndDrivesDirectorChannels()
    {
        const int hopMs = 20;
        const int durationMs = 12_000;
        const int frames = durationMs / hopMs;
        var beats = new[]
        {
            (1000, (byte)230, (byte)0, (byte)ScoreBeatKind.Downbeat),
            (1500, (byte)190, (byte)1, (byte)ScoreBeatKind.Normal),
            (2000, (byte)170, (byte)2, (byte)ScoreBeatKind.Normal),
            (2500, (byte)200, (byte)3, (byte)ScoreBeatKind.Normal)
        };
        var sections = new[] { (0, durationMs, (byte)ScoreSectionKind.Chorus, (byte)200, (byte)240, (byte)180, 0.6f) };
        byte[] raw = BuildBinaryScore(durationMs, hopMs, frames, 120f, 1000f, 0.95f,
            w =>
            {
                for (int i = 0; i < frames; i++)
                {
                    int ms = i * hopMs;
                    byte kick = ms == 1000 ? (byte)240 : (byte)20;
                    byte snare = ms == 1500 ? (byte)235 : (byte)10;
                    byte hat = (ms % 250) == 0 ? (byte)210 : (byte)15;
                    byte chord = ms == 2000 ? (byte)245 : (byte)12;
                    byte hue = ms < 2000 ? (byte)30 : (byte)190;
                    byte mel = ms < 2000 ? (byte)64 : (byte)220;
                    w.Write((byte)180); w.Write((byte)140); w.Write((byte)160); w.Write((byte)150);
                    w.Write((byte)190); w.Write((byte)200); w.Write(kick); w.Write(mel);
                    w.Write((byte)170); w.Write((byte)40); w.Write((byte)140);
                    byte flags = ms == 2000 ? MusicScore.FlagChordChange : (ms == 1500 ? MusicScore.FlagSnare : (byte)0);
                    w.Write(flags);
                    w.Write(snare); w.Write(hat); w.Write(chord); w.Write(hue);
                }
            },
            beats, sections, Array.Empty<(int, byte, byte, byte)>(),
            version: MusicScore.Version, stride: MusicScore.FrameStride);

        var score = MusicScore.FromBinary(raw)!;
        Assert.Equal(MusicScore.Version, score.FormatVersion);

        var atDownbeat = score.QueryAt(1000);
        Assert.True(atDownbeat.DownbeatPulse > 0.85f);
        Assert.True(atDownbeat.Sample.Kick > 0.9f);

        var atSnare = score.QueryAt(1500);
        Assert.Equal(0f, atSnare.DownbeatPulse);
        Assert.True(atSnare.Sample.Snare > 0.85f);
        Assert.True(atSnare.Sample.IsSnare);

        var atChord = score.QueryAt(2000);
        Assert.True(atChord.Sample.ChordChange > 0.9f);
        Assert.True(atChord.Sample.IsChordChange);
        Assert.True(atChord.Sample.Melody > 0.8f);

        var director = new MusicDirector();
        director.SetScore(score);
        for (long t = 900; t <= 2020; t += 20)
            director.Step(t, 0.4f, 0.4f, 0.4f, 0.2f, 0.02f);
        Assert.True(director.ChordChange > 0.25f);
        Assert.True(director.Melody > 0.25f);

        // Verify 72/90Hz off-hop transient peak hold + smooth non-jittery attack.
        var offHop = score.QueryAt(1511); // 11ms after single-hop 1500ms snare
        Assert.True(offHop.Sample.Snare > 0.85f);
        var fastDir = new MusicDirector();
        fastDir.SetScore(score);
        fastDir.Step(1485, 0.2f, 0.2f, 0.2f, 0.1f, 1f / 72f);
        fastDir.Step(1511, 0.2f, 0.2f, 0.2f, 0.1f, 1f / 72f);
        Assert.True(fastDir.Snare > 0.20f && fastDir.Snare < 0.80f);
    }

    [Fact]
    public void GentleLyricChorusStaysRestrainedWhileIntenseSpectralFluctuationBlooms()
    {
        const int hopMs = 20;
        const int durationMs = 24_000;
        const int frames = durationMs / hopMs;
        // Section 0 (0..12s): marked Chorus by lyrics, but acoustically gentle (low energy, calm onset).
        // Section 1 (12..24s): marked Verse/Bridge, but high spectrum energy + strong drum/spectral fluctuation!
        var sections = new[]
        {
            (0, 12_000, (byte)ScoreSectionKind.Chorus, (byte)70, (byte)90, (byte)30, 0.4f),
            (12_000, 24_000, (byte)ScoreSectionKind.Verse, (byte)220, (byte)250, (byte)210, 0.7f)
        };
        byte[] raw = BuildBinaryScore(durationMs, hopMs, frames, 100f, 0f, 0.8f,
            w =>
            {
                for (int i = 0; i < frames; i++)
                {
                    bool intense = i * hopMs >= 12_000;
                    byte b = intense ? (byte)((i % 4 == 0) ? 235 : 165) : (byte)55;
                    byte m = intense ? (byte)((i % 3 == 0) ? 220 : 155) : (byte)65;
                    byte h = intense ? (byte)((i % 2 == 0) ? 205 : 135) : (byte)45;
                    byte e = intense ? (byte)225 : (byte)65;
                    byte on = intense ? (byte)((i % 4 == 0) ? 230 : 140) : (byte)20;
                    byte kick = intense ? (byte)((i % 4 == 0) ? 220 : 40) : (byte)10;
                    byte sn = intense ? (byte)((i % 4 == 2) ? 210 : 30) : (byte)8;
                    byte hh = intense ? (byte)((i % 2 == 0) ? 180 : 40) : (byte)8;
                    w.Write(b); w.Write(m); w.Write(m); w.Write(h);
                    w.Write(e); w.Write(on); w.Write(kick); w.Write((byte)128);
                    w.Write((byte)100); w.Write((byte)50); w.Write((byte)90); w.Write((byte)0);
                    w.Write(sn); w.Write(hh); w.Write((byte)30); w.Write((byte)120);
                }
            },
            Array.Empty<(int, byte, byte, byte)>(), sections, Array.Empty<(int, byte, byte, byte)>(),
            version: MusicScore.Version, stride: MusicScore.FrameStride);

        var score = MusicScore.FromBinary(raw)!;
        var dir = new MusicDirector();
        dir.SetScore(score);

        // Run through gentle lyric chorus (0..10s): must stay restrained!
        for (long t = 0; t <= 10_000; t += 20)
            dir.Step(t, 0.22f, 0.25f, 0.18f, 0.05f, 0.02f);
        float gentleChorus = dir.Chorus;
        Assert.True(gentleChorus < 0.45f, $"Gentle lyric chorus should stay restrained, got {gentleChorus}");

        // Run through intense fluctuating non-chorus (12..20s): must bloom cleanly!
        for (long t = 12_000; t <= 20_000; t += 20)
        {
            float pulse = (t / 20) % 4 == 0 ? 0.90f : 0.45f;
            dir.Step(t, pulse, 0.78f, 0.70f, pulse * 0.8f, 0.02f);
        }
        float intenseBloom = dir.Chorus;
        Assert.True(intenseBloom > 0.68f, $"Intense spectral fluctuation should bloom even outside lyric chorus, got {intenseBloom}");
    }
}
