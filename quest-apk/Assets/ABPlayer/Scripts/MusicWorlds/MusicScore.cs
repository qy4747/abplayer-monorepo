using System;
using System.Collections.Generic;

namespace ABPlayer
{
    public enum MusicScoreState
    {
        None = 0,
        Preparing = 1,
        Ready = 2,
        Fallback = 3,
        Failed = 4
    }

    public enum ScoreBeatKind : byte
    {
        Normal = 0,
        Downbeat = 1,
        Accent = 2
    }

    public enum ScoreSectionKind : byte
    {
        Intro = 0,
        Verse = 1,
        Build = 2,
        Chorus = 3,
        Break = 4,
        Bridge = 5,
        Outro = 6
    }

    public enum ScoreCueKind : byte
    {
        Drop = 0,
        Climax = 1,
        Breakdown = 2
    }

    public readonly struct ScoreBeat
    {
        public readonly int TimeMs;
        public readonly float Strength;
        public readonly byte IndexInBar;
        public readonly ScoreBeatKind Kind;

        public bool IsDownbeat => IndexInBar == 0 || Kind == ScoreBeatKind.Downbeat;
        public bool IsAccent => Kind == ScoreBeatKind.Accent;

        public ScoreBeat(int timeMs, float strength, byte indexInBar, ScoreBeatKind kind)
        {
            TimeMs = timeMs;
            Strength = strength;
            IndexInBar = indexInBar;
            Kind = kind;
        }
    }

    public readonly struct ScoreSection
    {
        public readonly int StartMs;
        public readonly int EndMs;
        public readonly ScoreSectionKind Kind;
        public readonly float Energy;
        public readonly float PeakEnergy;
        public readonly float Dynamics;
        public readonly float Centroid;
        public readonly bool HasLyricChorus;

        public int DurationMs => Math.Max(0, EndMs - StartMs);
        public bool IsChorusLike => Kind == ScoreSectionKind.Chorus || HasLyricChorus;

        public ScoreSection(
            int startMs, int endMs, ScoreSectionKind kind,
            float energy, float peakEnergy, float dynamics, float centroid,
            bool hasLyricChorus = false)
        {
            StartMs = startMs;
            EndMs = Math.Max(startMs, endMs);
            Kind = kind;
            Energy = energy;
            PeakEnergy = peakEnergy;
            Dynamics = dynamics;
            Centroid = centroid;
            HasLyricChorus = hasLyricChorus;
        }
    }

    public readonly struct ScoreCue
    {
        public readonly int TimeMs;
        public readonly float Intensity;
        public readonly float BuildupSec;
        public readonly ScoreCueKind Kind;

        public ScoreCue(int timeMs, float intensity, float buildupSec, ScoreCueKind kind)
        {
            TimeMs = timeMs;
            Intensity = intensity;
            BuildupSec = buildupSec;
            Kind = kind;
        }
    }

    /// <summary>
    /// Globally normalized perceptual audio features sampled at any timestamp (including lookahead).
    /// All intensities live in [0, 1] normalized across the full song so quiet intros stay restrained
    /// and the real climax hits full scale.
    /// </summary>
    public readonly struct ScoreSample
    {
        public readonly float Bass;
        public readonly float LowMid;
        public readonly float Mid;
        public readonly float High;
        public readonly float Energy;
        public readonly float Onset;
        public readonly float BassOnset;
        public readonly float Contour;
        public readonly float Vocal;
        public readonly float Novelty;
        public readonly float Crispness;
        public readonly byte Flags;
        // ABMS v2: separated drums (Kick = BassOnset, Snare, HiHat) + 12-bin Chroma harmony.
        public readonly float Snare;
        public readonly float HiHat;
        public readonly float ChordChange;
        public readonly float ChordHue;

        public float Kick => BassOnset;
        public float Melody => Contour;
        public bool IsBeat => (Flags & MusicScore.FlagBeat) != 0;
        public bool IsDownbeat => (Flags & MusicScore.FlagDownbeat) != 0;
        public bool IsAccent => (Flags & MusicScore.FlagAccent) != 0;
        public bool IsSilence => (Flags & MusicScore.FlagSilence) != 0;
        public bool IsChordChange => (Flags & MusicScore.FlagChordChange) != 0;
        public bool IsSnare => (Flags & MusicScore.FlagSnare) != 0;

        public ScoreSample(
            float bass, float lowMid, float mid, float high,
            float energy, float onset, float bassOnset,
            float contour, float vocal, float novelty, float crispness, byte flags)
            : this(bass, lowMid, mid, high, energy, onset, bassOnset, contour, vocal, novelty, crispness, flags,
                snare: Math.Clamp(onset * 0.72f * (1f - bassOnset * 0.45f), 0f, 1f),
                hiHat: Math.Clamp(high * crispness, 0f, 1f),
                chordChange: Math.Clamp(novelty * 0.45f, 0f, 1f),
                chordHue: contour)
        {
        }

        public ScoreSample(
            float bass, float lowMid, float mid, float high,
            float energy, float onset, float bassOnset,
            float contour, float vocal, float novelty, float crispness, byte flags,
            float snare, float hiHat, float chordChange, float chordHue)
        {
            Bass = bass;
            LowMid = lowMid;
            Mid = mid;
            High = high;
            Energy = energy;
            Onset = onset;
            BassOnset = bassOnset;
            Contour = contour;
            Vocal = vocal;
            Novelty = novelty;
            Crispness = crispness;
            Flags = flags;
            Snare = snare;
            HiHat = hiHat;
            ChordChange = chordChange;
            ChordHue = chordHue;
        }
    }

    /// <summary>
    /// Allocation-free per-frame choreography snapshot produced by <see cref="MusicScore.QueryAt"/>.
    /// Gives fountain nozzles and music worlds beat/bar phase, macro section progress, and exact
    /// countdowns to upcoming beats, downbeats, and drops.
    /// </summary>
    public readonly struct ScoreMoment
    {
        public readonly bool Valid;
        public readonly long TimeMs;
        public readonly ScoreSample Sample;

        public readonly int SectionIndex;
        public readonly ScoreSection Section;
        public readonly float SectionProgress;
        public readonly float SectionRemainingSec;

        public readonly bool HasNextSection;
        public readonly ScoreSection NextSection;
        public readonly float SecondsToNextSection;

        public readonly float Chorus;
        public readonly float Build;
        public readonly float DropAgeSec;
        public readonly float SecondsToNextDrop;
        public readonly float NextDropIntensity;

        public readonly int BeatIndex;
        public readonly int BarIndex;
        public readonly int BeatInBar;
        public readonly float BeatPhase;
        public readonly float BarPhase;
        public readonly float BeatPulse;
        public readonly float DownbeatPulse;
        public readonly float CurrentBeatStrength;
        public readonly float SecondsToNextBeat;
        public readonly float NextBeatStrength;
        public readonly bool NextBeatIsDownbeat;
        public readonly float SecondsToNextDownbeat;

        public ScoreMoment(
            bool valid, long timeMs, ScoreSample sample,
            int sectionIndex, ScoreSection section, float sectionProgress, float sectionRemainingSec,
            bool hasNextSection, ScoreSection nextSection, float secondsToNextSection,
            float chorus, float build, float dropAgeSec, float secondsToNextDrop, float nextDropIntensity,
            int beatIndex, int barIndex, int beatInBar, float beatPhase, float barPhase, float beatPulse,
            float currentBeatStrength,
            float secondsToNextBeat, float nextBeatStrength, bool nextBeatIsDownbeat, float secondsToNextDownbeat,
            float downbeatPulse = 0f)
        {
            Valid = valid;
            TimeMs = timeMs;
            Sample = sample;
            SectionIndex = sectionIndex;
            Section = section;
            SectionProgress = sectionProgress;
            SectionRemainingSec = sectionRemainingSec;
            HasNextSection = hasNextSection;
            NextSection = nextSection;
            SecondsToNextSection = secondsToNextSection;
            Chorus = chorus;
            Build = build;
            DropAgeSec = dropAgeSec;
            SecondsToNextDrop = secondsToNextDrop;
            NextDropIntensity = nextDropIntensity;
            BeatIndex = beatIndex;
            BarIndex = barIndex;
            BeatInBar = beatInBar;
            BeatPhase = beatPhase;
            BarPhase = barPhase;
            BeatPulse = beatPulse;
            DownbeatPulse = downbeatPulse;
            CurrentBeatStrength = currentBeatStrength;
            SecondsToNextBeat = secondsToNextBeat;
            NextBeatStrength = nextBeatStrength;
            NextBeatIsDownbeat = nextBeatIsDownbeat;
            SecondsToNextDownbeat = secondsToNextDownbeat;
        }
    }

    /// <summary>
    /// Immutable whole-song musical score ("喷泉总谱") scanned offline before playback.
    /// Unity-free and .NET Standard 2.1 compatible so both Quest APK and PlaybackRules.Tests share it.
    /// </summary>
    public sealed class MusicScore
    {
        public const int Magic = 0x534D4241; // "ABMS" little-endian
        public const int Version1 = 1;
        public const int Version = 2;
        public const int HeaderBytes = 40;
        public const int FrameStrideV1 = 12;
        public const int FrameStride = 16;
        public const int DefaultHopMs = 20;

        public const byte FlagBeat = 1;
        public const byte FlagDownbeat = 2;
        public const byte FlagAccent = 4;
        public const byte FlagSilence = 8;
        public const byte FlagChordChange = 16;
        public const byte FlagSnare = 32;

        const float Inv255 = 1f / 255f;

        readonly byte[] frames; // frameCount * frameStride bytes
        readonly int frameStride;
        readonly ScoreBeat[] beats;
        readonly ScoreSection[] sections;
        readonly ScoreCue[] cues;
        readonly (long start, long end)[] chorusSpans;

        public int FormatVersion => frameStride >= FrameStride ? Version : Version1;

        public long DurationMs { get; }
        public int HopMs { get; }
        public int FrameCount { get; }
        public float Bpm { get; }
        public float BeatPhaseMs { get; }
        public float BeatConfidence { get; }
        public bool HasLyricFusion { get; }

        public bool IsReady => FrameCount > 0 && DurationMs > 0;
        public bool HasBeatGrid => beats.Length >= 2 && Bpm > 20f && BeatConfidence >= 0.08f;
        public float BeatPeriodSec => Bpm > 20f ? 60f / Bpm : 0f;

        public IReadOnlyList<ScoreBeat> Beats => beats;
        public IReadOnlyList<ScoreSection> Sections => sections;
        public IReadOnlyList<ScoreCue> Cues => cues;
        public IReadOnlyList<(long start, long end)> ChorusSpans => chorusSpans;

        float levelMedian = -1f, levelHigh;

        /// <summary>Band mix the director uses for loudness, shared so song-wide statistics match it.</summary>
        public static float BandLevel(in ScoreSample s) =>
            0.34f * s.Energy + 0.24f * s.Bass + 0.24f * s.Mid + 0.18f * s.High;

        /// <summary>
        /// The song's own loudness spread (median and 90th percentile of <see cref="BandLevel"/> over all
        /// frames). A climax is judged against these, so a song that is loud from start to finish
        /// still has a resting state and only its own louder sections read as the peak. Frames flagged as
        /// silence are kept: the flag comes from the song-normalized energy, so a steady verse can carry it.
        /// </summary>
        public (float median, float high) LevelSpread
        {
            get
            {
                if (levelMedian < 0f) ComputeLevelSpread();
                return (levelMedian, levelHigh);
            }
        }

        void ComputeLevelSpread()
        {
            var histogram = new int[256];
            int audible = 0;
            for (int i = 0; i < FrameCount; i++)
            {
                var s = ReadFrame(i);
                histogram[Math.Clamp((int)(BandLevel(s) * 255f + 0.5f), 0, 255)]++;
                audible++;
            }
            if (audible == 0)
            {
                levelHigh = 0.3f;
                levelMedian = 0f;
                return;
            }
            float Percentile(float q)
            {
                int want = (int)Math.Ceiling(q * audible), seen = 0;
                for (int b = 0; b < 256; b++)
                    if ((seen += histogram[b]) >= want) return b / 255f;
                return 1f;
            }
            levelHigh = Percentile(0.9f);
            levelMedian = Percentile(0.5f);
        }

        MusicScore(
            long durationMs, int hopMs, int frameCount, int frameStride,
            float bpm, float beatPhaseMs, float beatConfidence,
            byte[] frames, ScoreBeat[] beats, ScoreSection[] sections, ScoreCue[] cues,
            (long start, long end)[] chorusSpans, bool hasLyricFusion)
        {
            DurationMs = Math.Max(0L, durationMs);
            HopMs = Math.Max(1, hopMs);
            FrameCount = Math.Max(0, frameCount);
            this.frameStride = frameStride >= FrameStride ? FrameStride : FrameStrideV1;
            Bpm = float.IsFinite(bpm) && bpm > 0f ? bpm : 0f;
            BeatPhaseMs = float.IsFinite(beatPhaseMs) && beatPhaseMs >= 0f ? beatPhaseMs : 0f;
            BeatConfidence = Clamp01(beatConfidence);
            this.frames = frames ?? Array.Empty<byte>();
            this.beats = beats ?? Array.Empty<ScoreBeat>();
            this.sections = sections ?? Array.Empty<ScoreSection>();
            this.cues = cues ?? Array.Empty<ScoreCue>();
            this.chorusSpans = chorusSpans ?? Array.Empty<(long, long)>();
            HasLyricFusion = hasLyricFusion;
        }

        /// <summary>Parses compact little-endian ABMS v1 (12 B/frame) or ABMS v2 (16 B/frame) binaries.</summary>
        public static MusicScore FromBinary(byte[] data)
        {
            if (data == null || data.Length < HeaderBytes) return null;
            int magic = ReadInt32LE(data, 0);
            int version = ReadUInt16LE(data, 4);
            int stride = ReadUInt16LE(data, 6);
            bool validV1 = version == Version1 && stride == FrameStrideV1;
            bool validV2 = version == Version && stride == FrameStride;
            if (magic != Magic || (!validV1 && !validV2)) return null;

            int durationMs = ReadInt32LE(data, 8);
            int hopMs = ReadInt32LE(data, 12);
            int frameCount = ReadInt32LE(data, 16);
            float bpm = ReadFloatLE(data, 20);
            float beatPhaseMs = ReadFloatLE(data, 24);
            float beatConf = ReadFloatLE(data, 28);
            int beatCount = ReadUInt16LE(data, 32);
            int sectionCount = ReadUInt16LE(data, 34);
            int cueCount = ReadUInt16LE(data, 36);

            if (durationMs < 0 || hopMs <= 0 || frameCount < 0 || frameCount > 100_000) return null;

            long frameBytes = (long)frameCount * stride;
            long beatBytes = (long)beatCount * 8L;
            long sectionBytes = (long)sectionCount * 16L;
            long cueBytes = (long)cueCount * 8L;
            long expected = HeaderBytes + frameBytes + beatBytes + sectionBytes + cueBytes;
            if (expected > data.Length || expected > int.MaxValue) return null;

            int off = HeaderBytes;
            var frameBuf = new byte[frameBytes];
            if (frameBytes > 0)
            {
                Buffer.BlockCopy(data, off, frameBuf, 0, (int)frameBytes);
                off += (int)frameBytes;
            }

            var beatArr = new ScoreBeat[beatCount];
            for (int i = 0; i < beatCount; i++)
            {
                int t = ReadInt32LE(data, off);
                float str = data[off + 4] * Inv255;
                byte barIdx = data[off + 5];
                var kind = data[off + 6] <= 2 ? (ScoreBeatKind)data[off + 6] : ScoreBeatKind.Normal;
                beatArr[i] = new ScoreBeat(t, str, barIdx, kind);
                off += 8;
            }

            var secArr = new ScoreSection[sectionCount];
            for (int i = 0; i < sectionCount; i++)
            {
                int s = ReadInt32LE(data, off);
                int e = ReadInt32LE(data, off + 4);
                var kind = data[off + 8] <= 6 ? (ScoreSectionKind)data[off + 8] : ScoreSectionKind.Verse;
                float en = data[off + 9] * Inv255;
                float pk = data[off + 10] * Inv255;
                float dyn = data[off + 11] * Inv255;
                float cen = Clamp01(ReadFloatLE(data, off + 12));
                secArr[i] = new ScoreSection(s, e, kind, en, pk, dyn, cen, hasLyricChorus: false);
                off += 16;
            }

            var cueArr = new ScoreCue[cueCount];
            for (int i = 0; i < cueCount; i++)
            {
                int t = ReadInt32LE(data, off);
                float inten = data[off + 4] * Inv255;
                float buildup = data[off + 5] * 0.1f;
                var kind = data[off + 6] <= 2 ? (ScoreCueKind)data[off + 6] : ScoreCueKind.Drop;
                cueArr[i] = new ScoreCue(t, inten, buildup, kind);
                off += 8;
            }

            var spans = DeriveChorusSpans(secArr, null);
            return new MusicScore(durationMs, hopMs, frameCount, stride, bpm, beatPhaseMs, beatConf,
                frameBuf, beatArr, secArr, cueArr, spans, hasLyricFusion: false);
        }

        /// <summary>
        /// Returns a lyric-enriched view of this score that merges audio novelty/energy sections
        /// with explicit chorus markers or fuzzy-matched repeated lyric spans, splitting repeated
        /// quiet pre-choruses from the true energetic chorus drop. Original score remains immutable.
        /// </summary>
        public MusicScore WithLyrics(
            IReadOnlyList<(long ms, string text, string translation)> lines,
            string songTitle = null,
            IReadOnlyList<(long start, long end)> explicitHints = null)
        {
            if (!IsReady) return this;
            var lyricChoruses = MusicDirector.FindChorusesWithSource(lines, songTitle, explicitHints, out bool fromExplicitHints);
            if (lyricChoruses.Count == 0 && !HasLyricFusion) return this;

            // Refine fuzzy lyric repeat spans with audio energy: in Mandarin/pop songs, the Pre-Chorus
            // often repeats before both choruses. Split leading quiet Pre-Chorus lines off so Build
            // ramps during the Pre-Chorus and Chorus + Drop explode right where the music lifts!
            if (!fromExplicitHints && lyricChoruses.Count > 0 && lines != null && lines.Count >= 6)
            {
                var refined = new List<(long start, long end)>(lyricChoruses.Count);
                for (int i = 0; i < lyricChoruses.Count; i++)
                {
                    var (start, end) = lyricChoruses[i];
                    if (end - start >= 14_000L)
                    {
                        var inside = new List<long>();
                        for (int k = 0; k < lines.Count; k++)
                        {
                            long ms = lines[k].ms;
                            if (ms >= start && ms < end) inside.Add(ms);
                        }
                        if (inside.Count >= 3)
                        {
                            long bestSplit = -1;
                            float bestJump = 0f;
                            for (int k = 1; k < inside.Count; k++)
                            {
                                long splitMs = inside[k];
                                if (splitMs - start < 4000L || end - splitMs < 6000L) continue;
                                float leadE = SampleAverageEnergy(start, splitMs);
                                float trailE = SampleAverageEnergy(splitMs, end);
                                float jump = trailE - leadE;
                                if (jump >= 0.13f && trailE >= 0.50f && jump > bestJump)
                                {
                                    bestJump = jump;
                                    bestSplit = splitMs;
                                }
                            }
                            if (bestSplit > start) start = bestSplit;
                        }
                    }
                    refined.Add((start, end));
                }
                lyricChoruses = refined;
            }

            var mergedSections = new ScoreSection[sections.Length];
            for (int i = 0; i < sections.Length; i++)
            {
                var s = sections[i];
                bool lyricHit = false;
                for (int c = 0; c < lyricChoruses.Count; c++)
                {
                    long ovStart = Math.Max(s.StartMs, lyricChoruses[c].start);
                    long ovEnd = Math.Min(s.EndMs, lyricChoruses[c].end);
                    if (ovEnd - ovStart >= Math.Min(4000L, Math.Max(1500L, s.DurationMs / 3L)))
                    {
                        lyricHit = true;
                        break;
                    }
                }
                var kind = lyricHit
                    ? (s.Kind is ScoreSectionKind.Verse or ScoreSectionKind.Bridge or ScoreSectionKind.Build ? ScoreSectionKind.Chorus : s.Kind)
                    : (lyricChoruses.Count > 0 && s.Kind == ScoreSectionKind.Chorus ? ScoreSectionKind.Verse : s.Kind);
                mergedSections[i] = new ScoreSection(s.StartMs, s.EndMs, kind, s.Energy, s.PeakEnergy, s.Dynamics, s.Centroid, lyricHit);
            }

            // When lyrics confirmed the real choruses, discard false audio-only Drop cues far outside
            // any chorus start so Build never darkens the room in the middle of a quiet verse.
            var mergedCues = new List<ScoreCue>(cues.Length + lyricChoruses.Count);
            for (int j = 0; j < cues.Length; j++)
            {
                var c = cues[j];
                if (c.Kind != ScoreCueKind.Drop || lyricChoruses.Count == 0)
                {
                    mergedCues.Add(c);
                    continue;
                }
                bool matchesChorus = false;
                for (int i = 0; i < lyricChoruses.Count; i++)
                {
                    long diff = c.TimeMs - lyricChoruses[i].start;
                    if (diff >= -1500L && diff <= 2500L) { matchesChorus = true; break; }
                }
                if (matchesChorus) mergedCues.Add(c);
            }

            for (int i = 0; i < lyricChoruses.Count; i++)
            {
                long start = lyricChoruses[i].start;
                bool covered = false;
                for (int j = 0; j < mergedCues.Count; j++)
                {
                    if (mergedCues[j].Kind == ScoreCueKind.Drop && Math.Abs(mergedCues[j].TimeMs - start) <= 2200L)
                    {
                        covered = true;
                        break;
                    }
                }
                if (!covered)
                {
                    SamplePeak(Math.Max(0L, start - 350L), start + 1800L, out float pkE, out float pkO, out long pkT);
                    int landMs = pkO > 0.42f ? (int)pkT : (int)start;
                    if (TryFindNextBeat(Math.Max(0L, start - 250L), 1.4f, out var downbeat, minStrength: 0.45f, downbeatOnly: true)
                        && Math.Abs(downbeat.TimeMs - landMs) <= 450)
                    {
                        landMs = downbeat.TimeMs;
                    }
                    mergedCues.Add(new ScoreCue(landMs, Clamp01(0.58f + 0.42f * pkE), 4.5f, ScoreCueKind.Drop));
                }
            }
            mergedCues.Sort((a, b) => a.TimeMs.CompareTo(b.TimeMs));

            var spans = DeriveChorusSpans(mergedSections, lyricChoruses);
            return new MusicScore(DurationMs, HopMs, FrameCount, frameStride, Bpm, BeatPhaseMs, BeatConfidence,
                frames, beats, mergedSections, mergedCues.ToArray(), spans, hasLyricFusion: lyricChoruses.Count > 0);
        }

        /// <summary>Linearly interpolates the globally normalized score features at any timestamp.</summary>
        public ScoreSample SampleAt(long timeMs)
        {
            if (FrameCount <= 0) return default;
            if (timeMs <= 0L) return ReadFrame(0);
            double pos = (double)timeMs / HopMs;
            int i0 = (int)Math.Floor(pos);
            if (i0 >= FrameCount - 1) return ReadFrame(FrameCount - 1);
            float t = (float)(pos - i0);
            int o0 = i0 * frameStride;
            int o1 = o0 + frameStride;
            byte flags = t < 0.5f ? frames[o0 + 11] : frames[o1 + 11];
            float bass = LerpByte(frames[o0], frames[o1], t);
            float lowMid = LerpByte(frames[o0 + 1], frames[o1 + 1], t);
            float mid = LerpByte(frames[o0 + 2], frames[o1 + 2], t);
            float high = LerpByte(frames[o0 + 3], frames[o1 + 3], t);
            float energy = LerpByte(frames[o0 + 4], frames[o1 + 4], t);
            float onset = LerpByte(frames[o0 + 5], frames[o1 + 5], t);
            float kick = LerpByte(frames[o0 + 6], frames[o1 + 6], t);
            float contour = LerpByte(frames[o0 + 7], frames[o1 + 7], t);
            float vocal = LerpByte(frames[o0 + 8], frames[o1 + 8], t);
            float novelty = LerpByte(frames[o0 + 9], frames[o1 + 9], t);
            float crisp = LerpByte(frames[o0 + 10], frames[o1 + 10], t);
            if (frameStride >= FrameStride)
            {
                float snare = LerpByte(frames[o0 + 12], frames[o1 + 12], t);
                float hiHat = LerpByte(frames[o0 + 13], frames[o1 + 13], t);
                float chordChg = LerpByte(frames[o0 + 14], frames[o1 + 14], t);
                float chordHue = LerpHue(frames[o0 + 15] * Inv255, frames[o1 + 15] * Inv255, t);
                return new ScoreSample(bass, lowMid, mid, high, energy, onset, kick, contour, vocal, novelty, crisp, flags,
                    snare, hiHat, chordChg, chordHue);
            }
            return new ScoreSample(bass, lowMid, mid, high, energy, onset, kick, contour, vocal, novelty, crisp, flags);
        }

        /// <summary>
        /// Samples smooth bands via linear interpolation while holding local 3-frame peaks (±1 hop = ±20 ms)
        /// for percussive transients (Kick, Snare, HiHat, ChordChange) so 72/90 Hz rendering never misses
        /// or half-clips a single-hop 20 ms drum hit.
        /// </summary>
        ScoreSample SampleWithTransientHold(long timeMs)
        {
            var s = SampleAt(timeMs);
            if (FrameCount <= 1) return s;
            int center = ClampInt((int)Math.Round((double)timeMs / HopMs), 0, FrameCount - 1);
            int lo = Math.Max(0, center - 1);
            int hi = Math.Min(FrameCount - 1, center + 1);
            float kick = s.BassOnset;
            float onset = s.Onset;
            float snare = s.Snare;
            float hiHat = s.HiHat;
            float chord = s.ChordChange;
            byte flags = s.Flags;
            for (int f = lo; f <= hi; f++)
            {
                int o = f * frameStride;
                float on = frames[o + 5] * Inv255;
                float k = frames[o + 6] * Inv255;
                if (on > onset) onset = on;
                if (k > kick) kick = k;
                byte fl = frames[o + 11];
                flags |= (byte)(fl & (FlagBeat | FlagDownbeat | FlagAccent | FlagChordChange | FlagSnare));
                if (frameStride >= FrameStride)
                {
                    float sn = frames[o + 12] * Inv255;
                    float hh = frames[o + 13] * Inv255;
                    float cc = frames[o + 14] * Inv255;
                    if (sn > snare) snare = sn;
                    if (hh > hiHat) hiHat = hh;
                    if (cc > chord) chord = cc;
                }
            }
            return new ScoreSample(
                s.Bass, s.LowMid, s.Mid, s.High, s.Energy, onset, kick,
                s.Contour, s.Vocal, s.Novelty, s.Crispness, flags,
                snare, hiHat, chord, s.ChordHue);
        }

        /// <summary>
        /// Lookahead feature sampling (e.g. leadSeconds = water jet flight time so fountain
        /// jets launch early and crest exactly on the audible beat).
        /// </summary>
        public ScoreSample SampleAhead(long currentMs, float leadSeconds)
        {
            long target = currentMs + (long)Math.Round(leadSeconds * 1000.0);
            return SampleAt(Math.Max(0L, target));
        }

        /// <summary>Computes average normalized energy over [startMs, endMs] for pump pre-pressurization.</summary>
        public float SampleAverageEnergy(long startMs, long endMs)
        {
            if (FrameCount <= 0) return 0f;
            if (endMs < startMs) (startMs, endMs) = (endMs, startMs);
            int f0 = ClampInt((int)(startMs / HopMs), 0, FrameCount - 1);
            int f1 = ClampInt((int)(endMs / HopMs), f0, FrameCount - 1);
            float sum = 0f;
            for (int i = f0; i <= f1; i++) sum += frames[i * frameStride + 4] * Inv255;
            return sum / Math.Max(1, f1 - f0 + 1);
        }

        /// <summary>Finds peak energy and peak onset inside a window [startMs, endMs].</summary>
        public void SamplePeak(long startMs, long endMs, out float peakEnergy, out float peakOnset, out long peakTimeMs)
        {
            peakEnergy = 0f;
            peakOnset = 0f;
            peakTimeMs = Math.Max(0L, startMs);
            if (FrameCount <= 0) return;
            if (endMs < startMs) (startMs, endMs) = (endMs, startMs);
            int f0 = ClampInt((int)(startMs / HopMs), 0, FrameCount - 1);
            int f1 = ClampInt((int)(endMs / HopMs), f0, FrameCount - 1);
            int bestFrame = f0;
            float bestScore = -1f;
            for (int i = f0; i <= f1; i++)
            {
                int o = i * frameStride;
                float e = frames[o + 4] * Inv255;
                float on = frames[o + 5] * Inv255;
                if (e > peakEnergy) peakEnergy = e;
                if (on > peakOnset) peakOnset = on;
                float combined = on * 0.65f + e * 0.35f;
                if (combined > bestScore)
                {
                    bestScore = combined;
                    bestFrame = i;
                }
            }
            peakTimeMs = (long)bestFrame * HopMs;
        }

        /// <summary>
        /// Binary-searches the next beat in (fromMs, fromMs + maxHorizonSec*1000] matching the filter.
        /// Ideal for triggering physical fountain launches ahead of impact.
        /// </summary>
        public bool TryFindNextBeat(long fromMs, float maxHorizonSec, out ScoreBeat beat, float minStrength = 0f, bool downbeatOnly = false)
        {
            beat = default;
            if (beats.Length == 0 || maxHorizonSec <= 0f) return false;
            long limitMs = fromMs + (long)Math.Round(maxHorizonSec * 1000.0);
            int idx = LowerBoundBeat(fromMs + 1L);
            for (int i = idx; i < beats.Length; i++)
            {
                var b = beats[i];
                if (b.TimeMs > limitMs) break;
                if (downbeatOnly && !b.IsDownbeat) continue;
                if (b.Strength < minStrength) continue;
                beat = b;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Binary-searches the next structural cue (Drop / Climax / Breakdown) in (fromMs, fromMs + maxHorizonSec*1000].
        /// </summary>
        public bool TryFindNextCue(long fromMs, float maxHorizonSec, out ScoreCue cue, ScoreCueKind? kindFilter = null)
        {
            cue = default;
            if (cues.Length == 0 || maxHorizonSec <= 0f) return false;
            long limitMs = fromMs + (long)Math.Round(maxHorizonSec * 1000.0);
            for (int i = 0; i < cues.Length; i++)
            {
                var c = cues[i];
                if (c.TimeMs <= fromMs) continue;
                if (c.TimeMs > limitMs) break;
                if (kindFilter.HasValue && c.Kind != kindFilter.Value) continue;
                cue = c;
                return true;
            }
            return false;
        }

        /// <summary>
        /// Computes a complete allocation-free choreography snapshot at <paramref name="timeMs"/>.
        /// </summary>
        public ScoreMoment QueryAt(long timeMs, float buildupHorizonSec = MusicDirector.BuildSeconds)
        {
            if (!IsReady) return default;
            long tMs = Math.Max(0L, Math.Min(DurationMs, timeMs));
            var sample = SampleWithTransientHold(tMs);

            // 1. Current and next section.
            int secIdx = -1;
            ScoreSection curSec = default;
            ScoreSection nextSec = default;
            bool hasNextSec = false;
            float secProg = 0f;
            float secRem = 0f;
            float toNextSec = float.MaxValue;
            if (sections.Length > 0)
            {
                secIdx = FindSectionIndex(tMs);
                curSec = sections[secIdx];
                float dur = Math.Max(1f, curSec.DurationMs);
                secProg = Clamp01((tMs - curSec.StartMs) / dur);
                secRem = Math.Max(0f, (curSec.EndMs - tMs) * 0.001f);
                if (secIdx + 1 < sections.Length)
                {
                    hasNextSec = true;
                    nextSec = sections[secIdx + 1];
                    toNextSec = Math.Max(0f, (nextSec.StartMs - tMs) * 0.001f);
                }
            }

            // 2. Chorus intensity, Build anticipation, DropAge, and next Drop countdown.
            bool inChorus = false;
            float chorusVal = 0f;
            float dropAge = 99f;
            float toNextDrop = float.MaxValue;
            float nextDropIntensity = 0f;
            for (int i = 0; i < chorusSpans.Length; i++)
            {
                var (start, end) = chorusSpans[i];
                if (tMs >= start && tMs < end)
                {
                    inChorus = true;
                    // Smooth 0.35s entry and 0.6s exit feathering for fluid visuals.
                    float inFade = Clamp01((tMs - start) / 350f);
                    float outFade = Clamp01((end - tMs) / 600f);
                    chorusVal = Math.Max(chorusVal, Math.Min(inFade, outFade));
                    dropAge = Math.Min(dropAge, (tMs - start) * 0.001f);
                }
                else if (tMs < start)
                {
                    float ahead = (start - tMs) * 0.001f;
                    if (ahead < toNextDrop)
                    {
                        toNextDrop = ahead;
                        // How hard the chorus lands is measured from its own opening seconds, so a chorus
                        // that only exists in the lyrics (or a hushed one) promises no drop.
                        float landing = Math.Max(SampleAt(start + 400).Energy, SampleAt(start + 1600).Energy);
                        nextDropIntensity = Math.Max(nextDropIntensity, 0.25f + 0.75f * landing);
                    }
                }
            }

            // Also honor explicit Drop cues (e.g. instrumental drops that may align slightly after section start).
            float horizon = Math.Max(0.5f, buildupHorizonSec);
            for (int i = 0; i < cues.Length; i++)
            {
                var c = cues[i];
                if (c.Kind != ScoreCueKind.Drop) continue;
                if (c.TimeMs <= tMs)
                {
                    float age = (tMs - c.TimeMs) * 0.001f;
                    if (age < dropAge) dropAge = age;
                }
                else
                {
                    float ahead = (c.TimeMs - tMs) * 0.001f;
                    if (ahead < toNextDrop)
                    {
                        toNextDrop = ahead;
                        nextDropIntensity = c.Intensity;
                        if (c.BuildupSec > 0.5f)
                            horizon = Math.Min(Math.Max(2.5f, buildupHorizonSec), Math.Max(2.5f, c.BuildupSec));
                    }
                }
            }

            float build = 0f;
            if (!inChorus)
            {
                if (toNextDrop < horizon)
                {
                    float ramp = 1f - toNextDrop / horizon;
                    build = Clamp01(MathF.Pow(ramp, 1.45f) * (0.72f + 0.28f * sample.Energy));
                }
                else if (secIdx >= 0 && curSec.Kind == ScoreSectionKind.Build)
                {
                    build = Clamp01(secProg * 0.55f);
                }
            }

            // 3. Beat & Bar grid phase.
            int beatIdx = -1;
            int barIdx = 0;
            int beatInBar = 0;
            float beatPhase = 0f;
            float barPhase = 0f;
            float beatPulse = 0f;
            float downbeatPulse = 0f;
            float curBeatStrength = 0f;
            float toNextBeat = float.MaxValue;
            float nextBeatStr = 0f;
            bool nextBeatDown = false;
            float toNextDownbeat = float.MaxValue;

            if (beats.Length > 0)
            {
                int nextIdx = LowerBoundBeat(tMs + 1L);
                int prevIdx = nextIdx - 1;
                if (prevIdx >= 0)
                {
                    var prev = beats[prevIdx];
                    beatIdx = prevIdx;
                    beatInBar = prev.IndexInBar & 3;
                    barIdx = prevIdx / 4;
                    curBeatStrength = prev.Strength;
                    float sinceBeat = (tMs - prev.TimeMs) * 0.001f;
                    float span = nextIdx < beats.Length
                        ? Math.Max(0.12f, (beats[nextIdx].TimeMs - prev.TimeMs) * 0.001f)
                        : (BeatPeriodSec > 0.1f ? BeatPeriodSec : 0.5f);
                    beatPhase = Clamp01(sinceBeat / span);
                    barPhase = Clamp01((beatInBar + beatPhase) * 0.25f);
                    beatPulse = prev.Strength * MathF.Exp(-sinceBeat * 7.8f);
                    if (prev.IsDownbeat) downbeatPulse = prev.Strength * MathF.Exp(-sinceBeat * 5.2f);
                }
                if (nextIdx < beats.Length)
                {
                    var next = beats[nextIdx];
                    toNextBeat = Math.Max(0f, (next.TimeMs - tMs) * 0.001f);
                    nextBeatStr = next.Strength;
                    nextBeatDown = next.IsDownbeat;
                    for (int k = nextIdx; k < beats.Length && k < nextIdx + 8; k++)
                    {
                        if (beats[k].IsDownbeat)
                        {
                            toNextDownbeat = Math.Max(0f, (beats[k].TimeMs - tMs) * 0.001f);
                            break;
                        }
                    }
                }
            }

            return new ScoreMoment(
                valid: true, timeMs: tMs, sample: sample,
                sectionIndex: secIdx, section: curSec, sectionProgress: secProg, sectionRemainingSec: secRem,
                hasNextSection: hasNextSec, nextSection: nextSec, secondsToNextSection: toNextSec,
                chorus: chorusVal, build: build, dropAgeSec: Math.Min(99f, dropAge),
                secondsToNextDrop: toNextDrop, nextDropIntensity: nextDropIntensity,
                beatIndex: beatIdx, barIndex: barIdx, beatInBar: beatInBar,
                beatPhase: beatPhase, barPhase: barPhase, beatPulse: beatPulse,
                currentBeatStrength: curBeatStrength,
                secondsToNextBeat: toNextBeat, nextBeatStrength: nextBeatStr,
                nextBeatIsDownbeat: nextBeatDown, secondsToNextDownbeat: toNextDownbeat,
                downbeatPulse: downbeatPulse);
        }

        /// <summary>
        /// Builds a complete MusicScore from a pre-recorded 36-float spectrum timeline (such as MusicWorldLab's
        /// spectrum.f32), so offline lab renders and unit tests run against the exact same choreography API.
        /// </summary>
        public static MusicScore FromSpectrumTimeline(
            float[] packed36Frames, float framesPerSecond,
            IReadOnlyList<(long ms, string text, string translation)> lyrics = null)
        {
            if (packed36Frames == null || framesPerSecond <= 1f) return null;
            int srcCount = packed36Frames.Length / LoungeStageRules.SpectrumPacketLength;
            if (srcCount < 2) return null;

            long durationMs = (long)Math.Round(srcCount * 1000.0 / framesPerSecond);
            int hopMs = DefaultHopMs;
            int frameCount = Math.Max(1, (int)(durationMs / hopMs));

            var bass = new float[frameCount];
            var lowMid = new float[frameCount];
            var mid = new float[frameCount];
            var high = new float[frameCount];
            var energy = new float[frameCount];
            var onset = new float[frameCount];
            var bassOnset = new float[frameCount];
            var centroid = new float[frameCount];
            var vocal = new float[frameCount];
            var crisp = new float[frameCount];

            for (int i = 0; i < frameCount; i++)
            {
                int src = ClampInt((int)Math.Floor((i * hopMs * 0.001) * framesPerSecond), 0, srcCount - 1);
                int b = src * LoungeStageRules.SpectrumPacketLength;
                float bs = Clamp01(packed36Frames[b + LoungeStageRules.BassIndex]);
                float md = Clamp01(packed36Frames[b + LoungeStageRules.MidIndex]);
                float hi = Clamp01(packed36Frames[b + LoungeStageRules.HighIndex]);
                float bt = Clamp01(packed36Frames[b + LoungeStageRules.BeatIndex]);

                float lm = 0f;
                for (int k = 4; k < 10; k++) lm += Clamp01(packed36Frames[b + k]);
                lm /= 6f;

                float cMass = 0f, cW = 0f, vPeak = 0f, vSum = 0f;
                for (int k = 0; k < LoungeStageRules.SpectrumBands; k++)
                {
                    float v = Clamp01(packed36Frames[b + k]);
                    float w = v * v;
                    cMass += w;
                    cW += w * (k / 31f);
                    if (k >= 8 && k < 20)
                    {
                        vSum += v;
                        if (v > vPeak) vPeak = v;
                    }
                }

                bass[i] = bs;
                lowMid[i] = lm;
                mid[i] = md;
                high[i] = hi;
                energy[i] = Clamp01(0.36f * bs + 0.44f * md + 0.20f * hi);
                onset[i] = bt;
                bassOnset[i] = bt * (0.35f + 0.65f * bs);
                centroid[i] = cMass > 1e-5f ? Clamp01(cW / cMass) : 0.5f;
                vocal[i] = Clamp01(0.55f * vPeak + 0.45f * (vSum / 12f));
                crisp[i] = Clamp01(bt * 0.6f + hi * 0.4f);
            }

            NormalizeArray(bass, 0.05f, 0.98f);
            NormalizeArray(lowMid, 0.05f, 0.98f);
            NormalizeArray(mid, 0.05f, 0.98f);
            NormalizeArray(high, 0.05f, 0.98f);
            NormalizeArray(energy, 0.04f, 0.985f);

            // Detect beats from rising peaks in onset.
            var beatList = new List<ScoreBeat>();
            int refractory = 12; // 240 ms
            int lastBeat = -refractory;
            for (int i = 1; i < frameCount - 1; i++)
            {
                if (i - lastBeat < refractory) continue;
                float v = onset[i];
                if (v >= 0.42f && v >= onset[i - 1] && v > onset[i + 1])
                {
                    byte barIdx = (byte)(beatList.Count & 3);
                    var kind = barIdx == 0 ? ScoreBeatKind.Downbeat
                        : (v > 0.78f ? ScoreBeatKind.Accent : ScoreBeatKind.Normal);
                    beatList.Add(new ScoreBeat(i * hopMs, Clamp01(v), barIdx, kind));
                    lastBeat = i;
                }
            }

            float bpm = EstimateMedianBpm(beatList);
            float phaseMs = beatList.Count > 0 ? beatList[0].TimeMs : 0f;
            float conf = beatList.Count >= 4 && bpm > 0f ? 0.75f : 0f;

            var novelty = ComputeSimpleNovelty(frameCount, energy, centroid, bass);
            var frameBuf = PackFrames(frameCount, bass, lowMid, mid, high, energy, onset, bassOnset, centroid, vocal, novelty, crisp, beatList);
            var secList = BuildSectionsFromEnergy(frameCount, hopMs, energy, onset, centroid, novelty);
            var cueList = BuildCuesFromSections(secList, frameCount, hopMs, energy, bassOnset);
            var spans = DeriveChorusSpans(secList, null);

            var score = new MusicScore(durationMs, hopMs, frameCount, FrameStride, bpm, phaseMs, conf,
                frameBuf, beatList.ToArray(), secList, cueList, spans, hasLyricFusion: false);
            return lyrics != null && lyrics.Count > 0 ? score.WithLyrics(lyrics) : score;
        }

        /// <summary>
        /// Deterministic preview score for Unity Editor without Android Media3.
        /// Produces a realistic Intro -> Verse -> Build -> Chorus -> Break -> Chorus -> Outro arc.
        /// </summary>
        public static MusicScore CreatePreviewScore(long durationMs, float bpm = 120f)
        {
            long dur = Math.Max(16_000L, durationMs > 0L ? durationMs : 180_000L);
            float safeBpm = Math.Clamp(bpm, 60f, 180f);
            int hopMs = DefaultHopMs;
            int frameCount = (int)Math.Min(45_000L, Math.Max(1L, dur / hopMs));
            float beatSec = 60f / safeBpm;

            var secList = new[]
            {
                new ScoreSection(0, (int)(dur * 0.10), ScoreSectionKind.Intro, 0.24f, 0.36f, 0.25f, 0.42f),
                new ScoreSection((int)(dur * 0.10), (int)(dur * 0.28), ScoreSectionKind.Verse, 0.46f, 0.62f, 0.48f, 0.48f),
                new ScoreSection((int)(dur * 0.28), (int)(dur * 0.36), ScoreSectionKind.Build, 0.64f, 0.82f, 0.72f, 0.58f),
                new ScoreSection((int)(dur * 0.36), (int)(dur * 0.58), ScoreSectionKind.Chorus, 0.90f, 1.00f, 0.88f, 0.66f),
                new ScoreSection((int)(dur * 0.58), (int)(dur * 0.68), ScoreSectionKind.Break, 0.30f, 0.44f, 0.30f, 0.44f),
                new ScoreSection((int)(dur * 0.68), (int)(dur * 0.88), ScoreSectionKind.Chorus, 0.94f, 1.00f, 0.92f, 0.70f),
                new ScoreSection((int)(dur * 0.88), (int)dur, ScoreSectionKind.Outro, 0.22f, 0.38f, 0.20f, 0.40f)
            };

            var beatList = new List<ScoreBeat>();
            for (int idx = 0; ; idx++)
            {
                int ms = (int)Math.Round(idx * beatSec * 1000.0);
                if (ms >= dur) break;
                byte barIdx = (byte)(idx & 3);
                float secEnergy = secList[FindSectionInArray(secList, ms)].Energy;
                float strength = Clamp01(0.45f + 0.55f * secEnergy * (barIdx == 0 ? 1f : 0.78f));
                var kind = barIdx == 0 ? ScoreBeatKind.Downbeat : ScoreBeatKind.Normal;
                beatList.Add(new ScoreBeat(ms, strength, barIdx, kind));
            }

            var frameBuf = new byte[frameCount * FrameStride];
            for (int i = 0; i < frameCount; i++)
            {
                int ms = i * hopMs;
                float t = ms * 0.001f;
                var sec = secList[FindSectionInArray(secList, ms)];
                float beatPos = (t / beatSec) % 1f;
                int beatNum = (int)(t / beatSec);
                float kick = MathF.Exp(-beatPos * 7.5f) * (0.4f + 0.6f * sec.Energy);
                float snare = (beatNum & 1) == 1 ? MathF.Exp(-beatPos * 10f) * (0.35f + 0.65f * sec.Energy) : 0f;
                float hat = MathF.Exp(-((beatPos * 2f) % 1f) * 11f) * (0.3f + 0.55f * sec.Energy);
                float barPos = ((t / (beatSec * 4f)) % 1f);
                float chordChg = MathF.Exp(-barPos * 12f) * (0.4f + 0.6f * sec.Energy);
                float chordHue = ((int)(t / (beatSec * 4f)) % 4) * 0.25f;
                float en = Clamp01(sec.Energy * (0.78f + 0.22f * kick));
                float bs = Clamp01(kick * 0.85f + sec.Energy * 0.25f);
                float lm = Clamp01(sec.Energy * 0.7f + 0.15f * MathF.Sin(t * 1.4f));
                float md = Clamp01(sec.Energy * (0.65f + 0.25f * MathF.Sin(t * 2.1f)));
                float hi = Clamp01(sec.Energy * 0.6f + 0.3f * hat);
                float contour = Clamp01(0.5f + 0.34f * MathF.Sin(t * 0.9f) + 0.12f * MathF.Cos(t * 2.3f));
                int o = i * FrameStride;
                frameBuf[o] = ToByte(bs);
                frameBuf[o + 1] = ToByte(lm);
                frameBuf[o + 2] = ToByte(md);
                frameBuf[o + 3] = ToByte(hi);
                frameBuf[o + 4] = ToByte(en);
                frameBuf[o + 5] = ToByte(Math.Max(kick, snare));
                frameBuf[o + 6] = ToByte(kick * bs);
                frameBuf[o + 7] = ToByte(contour);
                frameBuf[o + 8] = ToByte(md * 0.85f);
                frameBuf[o + 9] = ToByte(Math.Abs(ms - sec.StartMs) < 500 ? 0.85f : 0.1f);
                frameBuf[o + 10] = ToByte(0.35f + 0.5f * Math.Max(kick, snare));
                frameBuf[o + 11] = en < 0.08f ? FlagSilence : (byte)0;
                frameBuf[o + 12] = ToByte(snare);
                frameBuf[o + 13] = ToByte(hat);
                frameBuf[o + 14] = ToByte(chordChg);
                frameBuf[o + 15] = ToByte(chordHue);
            }
            foreach (var b in beatList)
            {
                int idx = ClampInt(b.TimeMs / hopMs, 0, frameCount - 1);
                frameBuf[idx * FrameStride + 11] |= FlagBeat;
                if (b.IsDownbeat) frameBuf[idx * FrameStride + 11] |= FlagDownbeat;
            }

            var cues = new[]
            {
                new ScoreCue(secList[3].StartMs, 0.92f, 5.0f, ScoreCueKind.Drop),
                new ScoreCue(secList[4].StartMs, 0.72f, 1.5f, ScoreCueKind.Breakdown),
                new ScoreCue(secList[5].StartMs, 0.98f, 4.5f, ScoreCueKind.Drop)
            };
            var spans = DeriveChorusSpans(secList, null);
            return new MusicScore(dur, hopMs, frameCount, FrameStride, safeBpm, 0f, 0.95f,
                frameBuf, beatList.ToArray(), secList, cues, spans, hasLyricFusion: false);
        }

        ScoreSample ReadFrame(int index)
        {
            int o = index * frameStride;
            if (frameStride >= FrameStride)
            {
                return new ScoreSample(
                    frames[o] * Inv255, frames[o + 1] * Inv255, frames[o + 2] * Inv255, frames[o + 3] * Inv255,
                    frames[o + 4] * Inv255, frames[o + 5] * Inv255, frames[o + 6] * Inv255, frames[o + 7] * Inv255,
                    frames[o + 8] * Inv255, frames[o + 9] * Inv255, frames[o + 10] * Inv255, frames[o + 11],
                    frames[o + 12] * Inv255, frames[o + 13] * Inv255, frames[o + 14] * Inv255, frames[o + 15] * Inv255);
            }
            return new ScoreSample(
                frames[o] * Inv255, frames[o + 1] * Inv255, frames[o + 2] * Inv255, frames[o + 3] * Inv255,
                frames[o + 4] * Inv255, frames[o + 5] * Inv255, frames[o + 6] * Inv255, frames[o + 7] * Inv255,
                frames[o + 8] * Inv255, frames[o + 9] * Inv255, frames[o + 10] * Inv255, frames[o + 11]);
        }

        int LowerBoundBeat(long targetMs)
        {
            int lo = 0, hi = beats.Length;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (beats[mid].TimeMs < targetMs) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        int FindSectionIndex(long tMs) => FindSectionInArray(sections, tMs);

        static int FindSectionInArray(ScoreSection[] arr, long tMs)
        {
            int lo = 0, hi = arr.Length - 1;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo + 1) >> 1);
                if (arr[mid].StartMs <= tMs) lo = mid;
                else hi = mid - 1;
            }
            return lo;
        }

        static (long start, long end)[] DeriveChorusSpans(ScoreSection[] secs, List<(long start, long end)> lyrics)
        {
            if (lyrics != null && lyrics.Count > 0) return lyrics.ToArray();
            var list = new List<(long, long)>();
            for (int i = 0; i < secs.Length; i++)
            {
                if (!secs[i].IsChorusLike) continue;
                if (list.Count > 0 && secs[i].StartMs - list[list.Count - 1].Item2 <= 1500L)
                    list[list.Count - 1] = (list[list.Count - 1].Item1, secs[i].EndMs);
                else
                    list.Add((secs[i].StartMs, secs[i].EndMs));
            }
            return list.ToArray();
        }

        static float EstimateMedianBpm(List<ScoreBeat> list)
        {
            if (list.Count < 4) return 0f;
            var diffs = new List<int>(list.Count - 1);
            for (int i = 1; i < list.Count; i++)
            {
                int d = list[i].TimeMs - list[i - 1].TimeMs;
                if (d >= 300 && d <= 1100) diffs.Add(d);
            }
            if (diffs.Count < 3) return 0f;
            diffs.Sort();
            int med = diffs[diffs.Count / 2];
            return med > 0 ? 60_000f / med : 0f;
        }

        static void NormalizeArray(float[] data, float pLo, float pHi)
        {
            int n = data.Length;
            if (n == 0) return;
            var copy = new float[n];
            Array.Copy(data, copy, n);
            Array.Sort(copy);
            float lo = copy[ClampInt((int)(pLo * (n - 1)), 0, n - 1)];
            float hi = copy[ClampInt((int)(pHi * (n - 1)), 0, n - 1)];
            float span = Math.Max(0.12f, hi - lo);
            float inv = 1f / span;
            for (int i = 0; i < n; i++) data[i] = Clamp01((data[i] - lo) * inv);
        }

        static float[] ComputeSimpleNovelty(int n, float[] energy, float[] centroid, float[] bass)
        {
            var nov = new float[n];
            int win = Math.Min(150, Math.Max(15, n / 6));
            var pE = Prefix(energy);
            var pC = Prefix(centroid);
            var pB = Prefix(bass);
            for (int i = 0; i < n; i++)
            {
                int l0 = Math.Max(0, i - win), r1 = Math.Min(n, i + win);
                int lc = i - l0, rc = r1 - i;
                if (lc < 8 || rc < 8) continue;
                float de = (float)((pE[r1] - pE[i]) / rc - (pE[i] - pE[l0]) / lc);
                float dc = (float)((pC[r1] - pC[i]) / rc - (pC[i] - pC[l0]) / lc);
                float db = (float)((pB[r1] - pB[i]) / rc - (pB[i] - pB[l0]) / lc);
                nov[i] = MathF.Sqrt(de * de * 1.8f + dc * dc + db * db * 1.2f);
            }
            NormalizeArray(nov, 0.05f, 0.99f);
            return nov;
        }

        static double[] Prefix(float[] a)
        {
            var p = new double[a.Length + 1];
            for (int i = 0; i < a.Length; i++) p[i + 1] = p[i] + a[i];
            return p;
        }

        static byte[] PackFrames(
            int n, float[] bass, float[] lowMid, float[] mid, float[] high,
            float[] energy, float[] onset, float[] bassOnset, float[] centroid,
            float[] vocal, float[] novelty, float[] crisp, List<ScoreBeat> beats)
        {
            var buf = new byte[n * FrameStride];
            for (int i = 0; i < n; i++)
            {
                int o = i * FrameStride;
                buf[o] = ToByte(bass[i]);
                buf[o + 1] = ToByte(lowMid[i]);
                buf[o + 2] = ToByte(mid[i]);
                buf[o + 3] = ToByte(high[i]);
                buf[o + 4] = ToByte(energy[i]);
                buf[o + 5] = ToByte(onset[i]);
                buf[o + 6] = ToByte(bassOnset[i]);
                buf[o + 7] = ToByte(centroid[i]);
                buf[o + 8] = ToByte(vocal[i]);
                buf[o + 9] = ToByte(novelty[i]);
                buf[o + 10] = ToByte(crisp[i]);
                buf[o + 11] = energy[i] < 0.08f ? FlagSilence : (byte)0;
                buf[o + 12] = ToByte(Math.Clamp(onset[i] * 0.75f * (1f - bassOnset[i] * 0.45f), 0f, 1f));
                buf[o + 13] = ToByte(Math.Clamp(high[i] * crisp[i], 0f, 1f));
                buf[o + 14] = ToByte(Math.Clamp(novelty[i] * 0.55f, 0f, 1f));
                buf[o + 15] = ToByte(centroid[i]);
            }
            for (int i = 0; i < beats.Count; i++)
            {
                int idx = ClampInt(beats[i].TimeMs / DefaultHopMs, 0, n - 1);
                buf[idx * FrameStride + 11] |= FlagBeat;
                if (beats[i].IsDownbeat) buf[idx * FrameStride + 11] |= FlagDownbeat;
                if (beats[i].IsAccent) buf[idx * FrameStride + 11] |= FlagAccent;
            }
            return buf;
        }

        static ScoreSection[] BuildSectionsFromEnergy(int n, int hopMs, float[] energy, float[] onset, float[] centroid, float[] novelty)
        {
            int minGap = 400; // 8 s
            var bounds = new List<int> { 0 };
            for (int i = minGap / 2; i < n - minGap / 2; i++)
            {
                if (novelty[i] < 0.45f) continue;
                if (novelty[i] >= novelty[i - 1] && novelty[i] > novelty[i + 1])
                {
                    if (i - bounds[bounds.Count - 1] >= minGap) bounds.Add(i);
                }
            }
            bounds.Add(n);
            var list = new ScoreSection[bounds.Count - 1];
            float meanE = 0f, maxE = 0f;
            for (int s = 0; s < list.Length; s++)
            {
                int a = bounds[s], b = bounds[s + 1];
                float es = 0f, ep = 0f, os = 0f, cs = 0f;
                for (int i = a; i < b; i++)
                {
                    es += energy[i];
                    if (energy[i] > ep) ep = energy[i];
                    os += onset[i];
                    cs += centroid[i];
                }
                int cnt = Math.Max(1, b - a);
                float e = Clamp01(es / cnt);
                list[s] = new ScoreSection(a * hopMs, b * hopMs, ScoreSectionKind.Verse, e, Clamp01(ep), Clamp01(os / cnt * 2f), Clamp01(cs / cnt));
                meanE += e;
                if (e > maxE) maxE = e;
            }
            meanE /= Math.Max(1, list.Length);
            float chorusFloor = Math.Max(meanE * 1.12f, maxE * 0.78f);
            for (int s = 0; s < list.Length; s++)
            {
                var cur = list[s];
                var kind = cur.Kind;
                if (s == 0 && cur.Energy < chorusFloor * 0.88f) kind = ScoreSectionKind.Intro;
                else if (s == list.Length - 1 && cur.Energy < chorusFloor * 0.88f) kind = ScoreSectionKind.Outro;
                else if (cur.Energy >= chorusFloor) kind = ScoreSectionKind.Chorus;
                else if (cur.Energy < meanE * 0.68f) kind = ScoreSectionKind.Break;
                list[s] = new ScoreSection(cur.StartMs, cur.EndMs, kind, cur.Energy, cur.PeakEnergy, cur.Dynamics, cur.Centroid);
            }
            return list;
        }

        static ScoreCue[] BuildCuesFromSections(ScoreSection[] secs, int n, int hopMs, float[] energy, float[] bassOnset)
        {
            var list = new List<ScoreCue>();
            for (int i = 1; i < secs.Length; i++)
            {
                if (secs[i].Kind == ScoreSectionKind.Chorus && secs[i - 1].Kind != ScoreSectionKind.Chorus)
                    list.Add(new ScoreCue(secs[i].StartMs, secs[i].PeakEnergy, 4.5f, ScoreCueKind.Drop));
                else if (secs[i].Kind == ScoreSectionKind.Break && secs[i - 1].Energy - secs[i].Energy > 0.22f)
                    list.Add(new ScoreCue(secs[i].StartMs, Clamp01((secs[i - 1].Energy - secs[i].Energy) * 1.5f), 1.5f, ScoreCueKind.Breakdown));
            }
            return list.ToArray();
        }

        static float LerpByte(byte a, byte b, float t) => (a + (b - a) * t) * Inv255;
        static float LerpHue(float a, float b, float t)
        {
            float d = b - a;
            if (d > 0.5f) d -= 1f;
            else if (d < -0.5f) d += 1f;
            float v = a + d * t;
            return v < 0f ? v + 1f : (v >= 1f ? v - 1f : v);
        }
        static float Clamp01(float v) => !float.IsFinite(v) || v < 0f ? 0f : (v > 1f ? 1f : v);
        static byte ToByte(float v) => (byte)Math.Round(Clamp01(v) * 255f);
        static int ClampInt(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);

        static int ReadInt32LE(byte[] b, int o) =>
            b[o] | (b[o + 1] << 8) | (b[o + 2] << 16) | (b[o + 3] << 24);

        static int ReadUInt16LE(byte[] b, int o) => b[o] | (b[o + 1] << 8);

        static float ReadFloatLE(byte[] b, int o)
        {
            if (BitConverter.IsLittleEndian) return BitConverter.ToSingle(b, o);
            var tmp = new byte[] { b[o + 3], b[o + 2], b[o + 1], b[o] };
            return BitConverter.ToSingle(tmp, 0);
        }
    }
}
