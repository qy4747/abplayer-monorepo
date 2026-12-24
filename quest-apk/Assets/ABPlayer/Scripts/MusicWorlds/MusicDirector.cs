using System;
using System.Collections.Generic;
using System.Text;

namespace ABPlayer
{
    /// <summary>
    /// The analyser's log-compressed bands idle around two thirds of full scale in any mastered
    /// track, which leaves visuals permanently lit. Each band is stretched over the range it has
    /// actually used recently, so silence is dark and a kick is unmistakable.
    /// </summary>
    public sealed class SpectrumContrast
    {
        const int Bands = LoungeStageRules.SpectrumBands;
        readonly float[] low = new float[Bands], high = new float[Bands];
        public readonly float[] Values = new float[LoungeStageRules.SpectrumPacketLength];
        public float Contour { get; private set; } = .5f;
        public float Phrase { get; private set; }
        public float Accent { get; private set; }
        float recentHit;
        bool primed;

        public void Reset()
        {
            primed = false;
            Contour = .5f;
            Phrase = Accent = recentHit = 0;
            Array.Clear(Values, 0, Values.Length);
        }

        public void Step(float[] spectrum, float dt)
        {
            Step(spectrum, dt, default);
        }

        public void Step(float[] spectrum, float dt, in ScoreMoment moment)
        {
            if (!(dt > 0)) return;
            bool scored = moment.Valid;
            // Anchor per-band local contrast to the whole song's global loudness envelope while
            // keeping verses lively enough that rhythmic accents and bass kicks read unmistakably.
            float macroScale = scored
                ? Math.Clamp((0.58f + 0.44f * MathF.Sqrt(moment.Sample.Energy)) * (1f - 0.10f * moment.Build) + 0.10f * moment.Chorus, 0.48f, 1.12f)
                : 1f;
            for (int i = 0; i < Bands; i++)
            {
                float v = spectrum[i];
                if (!primed) { low[i] = v * .6f; high[i] = Math.Max(v, .35f); }
                low[i] = Math.Min(v, low[i] + dt * .035f);
                high[i] = Math.Max(v, high[i] - dt * .012f);
                float range = Math.Max(.24f, high[i] - low[i]);
                float open = Math.Clamp((v - low[i]) / range, 0, 1);
                Values[i] = Math.Clamp((float)Math.Pow(open, 1.5) * Math.Min(1, v * 1.35f) * macroScale, 0f, 1f);
            }
            primed = true;
            float bassVal = Mean(0, 6);
            float midVal = Mean(6, 20);
            float highVal = Mean(20, Bands);
            float beatVal = Math.Clamp(spectrum[LoungeStageRules.BeatIndex], 0, 1);
            if (scored)
            {
                bassVal = Math.Clamp(bassVal * 0.68f + moment.Sample.Bass * 0.32f + moment.Sample.BassOnset * 0.22f, 0f, 1f);
                midVal = Math.Clamp(midVal * 0.72f + moment.Sample.Mid * 0.28f, 0f, 1f);
                highVal = Math.Clamp(highVal * 0.72f + moment.Sample.High * 0.28f, 0f, 1f);
                // Reinforce every genuine rhythmic beat from the score while keeping truly silent/drumless passages calm.
                if (moment.CurrentBeatStrength >= 0.22f)
                    beatVal = Math.Clamp(Math.Max(beatVal * 0.88f, moment.BeatPulse), 0f, 1f);
                else if (moment.Sample.IsSilence)
                    beatVal *= 0.25f;
                else
                    beatVal *= Math.Clamp(0.62f + 0.38f * moment.Sample.Energy, 0.50f, 1f);
            }
            Values[LoungeStageRules.BassIndex] = bassVal;
            Values[LoungeStageRules.MidIndex] = midVal;
            Values[LoungeStageRules.HighIndex] = highVal;
            Values[LoungeStageRules.BeatIndex] = beatVal;

            // shortcut: middle-band motion estimates melodic contour; blend with pre-scanned contour when available.
            float mass = 0, weighted = 0, peak = 0;
            for (int i = 8; i < 20; i++)
            {
                float v = Values[i], weight = v*v*v;
                mass += weight;
                weighted += weight * (i-8);
                peak = Math.Max(peak, v);
            }
            float height = mass > .004f ? weighted / (11 * mass) : .5f;
            if (scored) height = height * 0.65f + moment.Sample.Contour * 0.35f;
            float level = .58f*peak + .42f*Values[LoungeStageRules.MidIndex];
            if (scored) level = Math.Clamp(level * 0.72f + Math.Max(moment.Sample.Vocal, moment.Sample.Energy * 0.7f) * 0.28f, 0f, 1f);
            float hit = Values[LoungeStageRules.BeatIndex] * (.28f + .72f*Values[LoungeStageRules.BassIndex]);
            Contour += (height-Contour) * (1-MathF.Exp(-dt*7));
            Phrase += (level-Phrase) * (1-MathF.Exp(-dt*3.4f));
            // Leave room for the next kick even when a bass note sustains underneath it.
            float strike = Math.Clamp(2.10f*(hit-.84f*recentHit), 0, 1);
            recentHit += (hit-recentHit) * (1-MathF.Exp(-dt*6.2f));
            Accent += (strike-Accent) * (1-MathF.Exp(-dt*(strike>Accent ? 20 : 10)));
        }

        float Mean(int from, int to)
        {
            float sum = 0;
            for (int i = from; i < to; i++) sum += Values[i];
            return sum / (to - from);
        }
    }

    /// <summary>
    /// Turns lyric timing and loudness into a performance arc: how close the chorus is,
    /// whether it has landed, and which beats are still travelling through the room.
    /// Unity-free so Tools/PlaybackRules.Tests can compile it.
    /// </summary>
    public sealed class MusicDirector
    {
        public const float BuildSeconds = 5.5f;
        public const int ShellCount = 4;
        const long RepeatGapMs = 15000;
        const long GroupGapMs = 16000;

        readonly List<(long start, long end)> choruses = new();
        public readonly float[] ShellAge = { 99, 99, 99, 99 };
        public readonly float[] ShellPower = new float[ShellCount];

        IReadOnlyList<(long ms, string text, string translation)> lyricLines;
        string lyricTitle;
        IReadOnlyList<(long start, long end)> lyricChorusHints;
        MusicScore baseScore;
        int lastScoreBeatIndex = -1;

        float shortLevel, longLevel, surgeHold, elapsed, rising, sinceDrop = 99, previousBeat;
        float prevBassLive, prevMidLive, prevHighLive;
        float specHeight, specVolatility, specFloor;
        // Where this song usually sits: score level (smoothed) against the pre-scan spread, or a running
        // song-so-far level without one.
        float scoreLevel, songLevel, songTime;
        bool dropArmed = true;
        int nextShell;
        long lastPosition = long.MinValue;

        public MusicScore Score { get; private set; }
        public ScoreMoment Moment { get; private set; }
        public bool HasScore => Score != null && Score.IsReady;

        /// <summary>Per-frame smooth envelopes for Kick, Snare, HiHat, Downbeat, ChordChange, ChordHue, Melody.</summary>
        public float Kick { get; private set; }
        public float Snare { get; private set; }
        public float HiHat { get; private set; }
        public float DownbeatPulse { get; private set; }
        public float ChordChange { get; private set; }
        public float ChordHue { get; private set; } = 0.5f;
        public float Melody { get; private set; } = 0.5f;
        /// <summary>Smoothed spectral elevation (0..1) and fluctuation intensity (0..1).</summary>
        public float SpectralEnergy => specHeight;
        public float SpectralVolatility => specVolatility;

        public IReadOnlyList<(long start, long end)> Choruses => choruses;
        /// <summary>0 in a verse, 1 in a chorus or a sustained surge.</summary>
        public float Chorus { get; private set; }
        /// <summary>Rises over the seconds before a known chorus and collapses when it lands.</summary>
        public float Build { get; private set; }
        /// <summary>Seconds since the last chorus or surge landed.</summary>
        public float DropAge => sinceDrop;

        /// <summary>Seconds until the next chorus begins, or float.MaxValue when none is known.</summary>
        public float NextChorus { get; private set; } = float.MaxValue;

        public void SetScore(MusicScore score)
        {
            baseScore = score != null && score.IsReady ? score : null;
            RebuildTimeline();
        }

        public void SetLyrics(
            IReadOnlyList<(long ms, string text, string translation)> lines,
            string songTitle = null,
            IReadOnlyList<(long start, long end)> chorusHints = null)
        {
            lyricLines = lines;
            lyricTitle = songTitle;
            lyricChorusHints = chorusHints;
            RebuildTimeline();
        }

        void RebuildTimeline()
        {
            bool hasLyrics = (lyricLines != null && lyricLines.Count > 0) ||
                (lyricChorusHints != null && lyricChorusHints.Count > 0);
            Score = baseScore != null
                ? (hasLyrics ? baseScore.WithLyrics(lyricLines, lyricTitle, lyricChorusHints) : baseScore)
                : null;
            choruses.Clear();
            if (Score != null)
                choruses.AddRange(Score.ChorusSpans);
            else
                choruses.AddRange(FindChoruses(lyricLines, lyricTitle, lyricChorusHints));
            lastScoreBeatIndex = -1;
        }

        public ScoreSample SampleAhead(long currentMs, float leadSeconds) =>
            HasScore ? Score.SampleAhead(currentMs, leadSeconds) : default;

        public bool TryFindNextBeat(long fromMs, float maxHorizonSec, out ScoreBeat beat, float minStrength = 0f, bool downbeatOnly = false)
        {
            if (HasScore) return Score.TryFindNextBeat(fromMs, maxHorizonSec, out beat, minStrength, downbeatOnly);
            beat = default;
            return false;
        }

        public bool TryFindNextCue(long fromMs, float maxHorizonSec, out ScoreCue cue, ScoreCueKind? kindFilter = null)
        {
            if (HasScore) return Score.TryFindNextCue(fromMs, maxHorizonSec, out cue, kindFilter);
            cue = default;
            return false;
        }

        public void Reset()
        {
            shortLevel = longLevel = surgeHold = elapsed = rising = previousBeat = prevBassLive = prevMidLive = prevHighLive = 0;
            specHeight = specVolatility = specFloor = 0;
            scoreLevel = songLevel = songTime = 0;
            dropArmed = true;
            Chorus = Build = Kick = Snare = HiHat = DownbeatPulse = ChordChange = 0;
            ChordHue = Melody = 0.5f;
            NextChorus = float.MaxValue;
            sinceDrop = 99;
            lastPosition = long.MinValue;
            lastScoreBeatIndex = -1;
            Moment = default;
            for (int i = 0; i < ShellCount; i++) { ShellAge[i] = 99; ShellPower[i] = 0; }
        }

        /// <summary>
        /// Identifies chorus spans from explicit provider/LRC chorus markers or returning lyric runs
        /// (with fuzzy CJK/English matching, duet prefix stripping, credit filtering, and ballad spacing).
        /// </summary>
        public static List<(long start, long end)> FindChoruses(IReadOnlyList<(long ms, string text, string translation)> lines) =>
            FindChorusesWithSource(lines, null, null, out _);

        public static List<(long start, long end)> FindChoruses(
            IReadOnlyList<(long ms, string text, string translation)> lines,
            string songTitle,
            IReadOnlyList<(long start, long end)> explicitHints = null) =>
            FindChorusesWithSource(lines, songTitle, explicitHints, out _);

        internal static List<(long start, long end)> FindChorusesWithSource(
            IReadOnlyList<(long ms, string text, string translation)> lines,
            string songTitle,
            IReadOnlyList<(long start, long end)> explicitHints,
            out bool fromExplicitHints)
        {
            fromExplicitHints = false;
            var found = new List<(long start, long end)>();

            // 1. Explicit chorus ranges supplied by provider metadata or [chorus:mm:ss-mm:ss] LRC tags.
            if (explicitHints != null && explicitHints.Count > 0)
            {
                var sorted = new List<(long start, long end)>(explicitHints.Count);
                for (int i = 0; i < explicitHints.Count; i++)
                {
                    var h = explicitHints[i];
                    if (h.end > h.start + 2000L) sorted.Add((Math.Max(0L, h.start), h.end));
                }
                if (sorted.Count > 0)
                {
                    sorted.Sort((a, b) => a.start.CompareTo(b.start));
                    for (int i = 0; i < sorted.Count; i++)
                    {
                        if (found.Count > 0 && sorted[i].start <= found[found.Count - 1].end + 1500L)
                            found[found.Count - 1] = (found[found.Count - 1].start, Math.Max(found[found.Count - 1].end, sorted[i].end));
                        else
                            found.Add(sorted[i]);
                    }
                    fromExplicitHints = true;
                    return found;
                }
            }

            if (lines == null || lines.Count == 0) return found;

            // 2. Explicit inline/standalone LRC section tags ([Chorus], [副歌], [高潮], [Verse], [主歌], [桥段]...).
            var tagged = FindTaggedChoruses(lines);
            if (tagged.Count > 0)
            {
                fromExplicitHints = true;
                return tagged;
            }

            if (lines.Count < 6) return found;

            // 3. Fuzzy repeating lyric matcher (tolerant of duet prefixes, punctuation, and minor wording changes).
            int n = lines.Count;
            var keys = new string[n];
            var cores = new string[n];
            for (int i = 0; i < n; i++)
            {
                string raw = lines[i].text ?? "";
                if (IsCreditOrNoise(raw))
                {
                    keys[i] = cores[i] = "";
                    continue;
                }
                string stripped = StripSpeakerAndTagPrefix(raw);
                string norm = Normalize(stripped);
                keys[i] = norm;
                cores[i] = TrimTrailingParticles(norm);
            }

            var returns = new bool[n];
            var repeatHits = new int[n];
            for (int i = 0; i < n; i++)
            {
                if (cores[i].Length < 2) continue;
                for (int j = i + 1; j < n; j++)
                {
                    if (cores[j].Length < 2) continue;
                    if (lines[j].ms - lines[i].ms < RepeatGapMs) continue;
                    if (LinesMatch(cores[i], cores[j]))
                    {
                        returns[i] = true;
                        returns[j] = true;
                        repeatHits[i]++;
                        repeatHits[j]++;
                    }
                }
            }

            long covered = 0;
            for (int i = 0; i < n; i++)
            {
                if (!returns[i]) continue;
                int last = i, count = 1;
                for (int j = i + 1; j < n && j <= last + 2 && lines[j].ms - lines[last].ms < GroupGapMs; j++)
                {
                    // Never merge a new chorus cycle into the previous one when the opening line repeats.
                    if (lines[j].ms - lines[i].ms >= RepeatGapMs && LinesMatch(cores[j], cores[i])) break;
                    if (returns[j]) { last = j; count++; }
                }
                long end = last + 1 < n ? Math.Min(lines[last + 1].ms, lines[last].ms + 7000) : lines[last].ms + 6000;
                if (count >= 2 && end - lines[i].ms >= 6000)
                {
                    found.Add((lines[i].ms, end));
                    covered += end - lines[i].ms;
                }
                i = last;
            }

            // 4. Fallback for single-line strong refrain / song-title hooks when no multi-line chorus block matched.
            if (found.Count == 0)
            {
                string normTitle = Normalize(songTitle);
                for (int i = 0; i < n; i++)
                {
                    if (!returns[i] || cores[i].Length < 4) continue;
                    bool titleHook = normTitle.Length >= 2 &&
                        (cores[i].Contains(normTitle, StringComparison.Ordinal) ||
                         (normTitle.Length >= 4 && normTitle.Contains(cores[i], StringComparison.Ordinal)));
                    if (repeatHits[i] < 2 && !titleHook) continue;
                    long start = lines[i].ms;
                    long end = i + 1 < n ? Math.Min(lines[i + 1].ms, start + 8000) : start + 7000;
                    if (end - start < 4000) end = start + 6000;
                    if (found.Count > 0 && start - found[found.Count - 1].end < 8000)
                        found[found.Count - 1] = (found[found.Count - 1].start, Math.Max(found[found.Count - 1].end, end));
                    else
                        found.Add((start, end));
                }
                covered = 0;
                for (int i = 0; i < found.Count; i++) covered += found[i].end - found[i].start;
            }

            long total = lines[n - 1].ms - lines[0].ms;
            if (total > 0 && covered > total * .72f) found.Clear();
            return found;
        }

        static List<(long start, long end)> FindTaggedChoruses(IReadOnlyList<(long ms, string text, string translation)> lines)
        {
            var found = new List<(long start, long end)>();
            int n = lines.Count;
            bool inChorus = false;
            long chorusStart = 0;
            long lastLyricMs = 0;
            bool hasContent = false;

            void CloseChorus(long boundaryMs)
            {
                if (!inChorus) return;
                long end = boundaryMs > chorusStart ? boundaryMs : lastLyricMs + 6000L;
                if (hasContent && end - chorusStart >= 4000L)
                {
                    if (found.Count > 0 && chorusStart <= found[found.Count - 1].end + 1500L)
                        found[found.Count - 1] = (found[found.Count - 1].start, Math.Max(found[found.Count - 1].end, end));
                    else
                        found.Add((chorusStart, end));
                }
                inChorus = false;
                hasContent = false;
            }

            for (int i = 0; i < n; i++)
            {
                long ms = lines[i].ms;
                string raw = (lines[i].text ?? "").Trim();
                bool isTag = TryParseSectionTag(raw, out bool isChorusTag, out bool isEndTag, out string remainder);
                if (isTag)
                {
                    if (isChorusTag)
                    {
                        if (inChorus && ms - lastLyricMs > 12_000L) CloseChorus(Math.Min(ms, lastLyricMs + 7000L));
                        if (!inChorus)
                        {
                            inChorus = true;
                            hasContent = remainder.Length >= 2;
                            chorusStart = hasContent ? ms
                                : (i + 1 < n && lines[i + 1].ms - ms <= 8000L ? lines[i + 1].ms : ms);
                            lastLyricMs = chorusStart;
                        }
                        else if (remainder.Length >= 2)
                        {
                            hasContent = true;
                            lastLyricMs = ms;
                        }
                    }
                    else if (isEndTag)
                    {
                        CloseChorus(Math.Min(ms, lastLyricMs + 7000L));
                    }
                    continue;
                }
                if (inChorus)
                {
                    if (hasContent && ms - lastLyricMs > 18_000L)
                    {
                        CloseChorus(Math.Min(ms, lastLyricMs + 7000L));
                    }
                    else if (!IsCreditOrNoise(raw) && Normalize(raw).Length >= 1)
                    {
                        hasContent = true;
                        lastLyricMs = ms;
                    }
                }
            }
            CloseChorus(lastLyricMs + 7000L);
            return found;
        }

        static bool TryParseSectionTag(string text, out bool isChorusTag, out bool isEndTag, out string remainder)
        {
            isChorusTag = false;
            isEndTag = false;
            remainder = "";
            if (string.IsNullOrWhiteSpace(text)) return false;
            string s = text.Trim();
            string token = "";

            // Bracketed/parenthesized section markers: [Chorus], [副歌], 【高潮】, (Chorus 1), （主歌）
            char open = s[0];
            char close = open switch { '[' => ']', '【' => '】', '(' => ')', '（' => '）', _ => '\0' };
            if (close != '\0')
            {
                int end = s.IndexOf(close, 1);
                if (end > 1 && end <= 24)
                {
                    token = s.Substring(1, end - 1).Trim();
                    remainder = s.Substring(end + 1).TrimStart(' ', ':', '：', '-', '—', '·');
                }
            }
            else
            {
                // Label-colon markers: "Chorus:", "副歌：", "高潮："
                int colon = s.IndexOfAny(new[] { ':', '：' });
                if (colon > 0 && colon <= 14)
                {
                    token = s.Substring(0, colon).Trim();
                    remainder = s.Substring(colon + 1).Trim();
                }
            }

            if (string.IsNullOrEmpty(token)) return false;
            string clean = Normalize(token);
            if (clean.Length == 0) return false;

            // Check Pre-Chorus first so "prechorus" / "预副歌" is treated as non-chorus boundary!
            if (clean.StartsWith("prechorus", StringComparison.Ordinal) ||
                clean.Contains("预副歌", StringComparison.Ordinal) ||
                clean.Contains("导歌", StringComparison.Ordinal) ||
                clean.StartsWith("verse", StringComparison.Ordinal) ||
                clean.StartsWith("主歌", StringComparison.Ordinal) ||
                clean.StartsWith("bridge", StringComparison.Ordinal) ||
                clean.StartsWith("桥段", StringComparison.Ordinal) ||
                clean.StartsWith("过渡", StringComparison.Ordinal) ||
                clean.StartsWith("interlude", StringComparison.Ordinal) ||
                clean.StartsWith("间奏", StringComparison.Ordinal) ||
                clean.StartsWith("intro", StringComparison.Ordinal) ||
                clean.StartsWith("前奏", StringComparison.Ordinal) ||
                clean.StartsWith("outro", StringComparison.Ordinal) ||
                clean.StartsWith("尾声", StringComparison.Ordinal) ||
                clean.StartsWith("solo", StringComparison.Ordinal) ||
                clean.StartsWith("独奏", StringComparison.Ordinal))
            {
                isEndTag = true;
                return true;
            }

            if (clean.StartsWith("chorus", StringComparison.Ordinal) ||
                clean.StartsWith("postchorus", StringComparison.Ordinal) ||
                clean.StartsWith("refrain", StringComparison.Ordinal) ||
                clean.StartsWith("hook", StringComparison.Ordinal) ||
                clean.StartsWith("drop", StringComparison.Ordinal) ||
                clean.StartsWith("climax", StringComparison.Ordinal) ||
                clean.StartsWith("副歌", StringComparison.Ordinal) ||
                clean.StartsWith("高潮", StringComparison.Ordinal))
            {
                isChorusTag = true;
                return true;
            }
            return false;
        }

        static bool IsCreditOrNoise(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return true;
            string s = text.Trim();
            if (s.Equals("纯音乐", StringComparison.Ordinal) ||
                s.Equals("纯音乐请欣赏", StringComparison.Ordinal) ||
                s.StartsWith("纯音乐，请欣赏", StringComparison.Ordinal) ||
                s.Equals("music", StringComparison.OrdinalIgnoreCase))
                return true;

            int colon = s.IndexOfAny(new[] { ':', '：' });
            if (colon > 0 && colon <= 10)
            {
                string head = s.Substring(0, colon).Trim();
                if (head.Contains("作词") || head.Contains("作曲") || head.Contains("编曲") ||
                    head.Contains("制作") || head.Contains("混音") || head.Contains("监制") ||
                    head.Contains("录音") || head.Contains("母带") || head.Contains("和声") ||
                    head.Contains("吉他") || head.Contains("贝斯") || head.Contains("出品") ||
                    head.Contains("发行") || head.Contains("演唱") || head.Contains("原唱") ||
                    head.Equals("词", StringComparison.Ordinal) || head.Equals("曲", StringComparison.Ordinal) ||
                    head.Equals("词曲", StringComparison.Ordinal) || head.Equals("词/曲", StringComparison.Ordinal) ||
                    head.Equals("OP", StringComparison.OrdinalIgnoreCase) || head.Equals("SP", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            if (s.Contains("QQ音乐") || s.Contains("网易云音乐") || s.Contains("酷狗音乐")) return true;
            return false;
        }

        static string StripSpeakerAndTagPrefix(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            string s = text.Trim();
            if (TryParseSectionTag(s, out _, out _, out string rem)) s = rem;
            // Strip leading duet/singer prefixes: "男：", "女：", "合：", "(合)", "【男】", "A:"
            for (int pass = 0; pass < 2 && s.Length > 2; pass++)
            {
                char open = s[0];
                char close = open switch { '(' => ')', '（' => '）', '【' => '】', '[' => ']', _ => '\0' };
                if (close != '\0')
                {
                    int end = s.IndexOf(close, 1);
                    if (end > 1 && end <= 5)
                    {
                        string inner = s.Substring(1, end - 1).Trim();
                        if (inner is "男" or "女" or "合" or "合唱" or "齐" or "A" or "B" or "All")
                        {
                            s = s.Substring(end + 1).TrimStart(' ', ':', '：');
                            continue;
                        }
                    }
                }
                int colon = s.IndexOfAny(new[] { ':', '：' });
                if (colon > 0 && colon <= 3)
                {
                    string prefix = s.Substring(0, colon).Trim();
                    if (prefix is "男" or "女" or "合" or "合唱" or "齐" or "A" or "B" or "M" or "F")
                    {
                        s = s.Substring(colon + 1).Trim();
                        continue;
                    }
                }
                break;
            }
            return s;
        }

        static string TrimTrailingParticles(string norm)
        {
            if (string.IsNullOrEmpty(norm) || norm.Length < 5) return norm;
            int end = norm.Length;
            while (end > 4)
            {
                char c = norm[end - 1];
                if (c is '啊' or '呀' or '呢' or '吧' or '哦' or '啦' or '哇' or '嘛' or '呐' or '哈' or '噢' or '喔')
                    end--;
                else
                    break;
            }
            return end == norm.Length ? norm : norm.Substring(0, end);
        }

        static bool LinesMatch(string a, string b)
        {
            if (a.Length < 2 || b.Length < 2) return false;
            if (a.Equals(b, StringComparison.Ordinal)) return true;
            int minLen = Math.Min(a.Length, b.Length);
            int maxLen = Math.Max(a.Length, b.Length);
            if (minLen < 4 || minLen * 100 < maxLen * 62) return false;
            if (minLen * 100 >= maxLen * 65 &&
                (a.Length >= b.Length ? a.Contains(b, StringComparison.Ordinal) : b.Contains(a, StringComparison.Ordinal)))
                return true;

            // Character bigram Dice similarity: tolerates 1-2 character variations in CJK or English lyrics.
            int aBigrams = a.Length - 1;
            int bBigrams = b.Length - 1;
            if (aBigrams <= 0 || bBigrams <= 0) return false;
            Span<bool> used = bBigrams <= 128 ? stackalloc bool[bBigrams] : new bool[bBigrams];
            int common = 0;
            for (int i = 0; i < aBigrams; i++)
            {
                char c0 = a[i], c1 = a[i + 1];
                for (int j = 0; j < bBigrams; j++)
                {
                    if (!used[j] && b[j] == c0 && b[j + 1] == c1)
                    {
                        used[j] = true;
                        common++;
                        break;
                    }
                }
            }
            float dice = (2f * common) / (aBigrams + bBigrams);
            return dice >= 0.68f;
        }

        static string Normalize(string text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var clean = new StringBuilder(text.Length);
            foreach (char c in text)
                if (char.IsLetterOrDigit(c)) clean.Append(char.ToLowerInvariant(c));
            return clean.ToString();
        }

        public void Step(long positionMs, float bass, float mid, float high, float beat, float dt)
        {
            if (!(dt > 0)) return;
            bool jumped = lastPosition != long.MinValue && Math.Abs(positionMs - lastPosition) > 1500;
            lastPosition = positionMs;

            if (HasScore)
            {
                var moment = Score.QueryAt(positionMs, BuildSeconds);
                Moment = moment;
                NextChorus = moment.SecondsToNextDrop;

                // Measure real-time + score spectral elevation and fluctuation volatility.
                // Climax/full-screen bloom follows genuine spectral rise + wild fluctuation rather than
                // forcing gentle ballads to explode just because a lyric line repeats.
                // A seek is not a musical change, so it contributes no flux.
                float bassFlux = jumped ? 0f : Math.Abs(bass - prevBassLive);
                float midFlux = jumped ? 0f : Math.Abs(mid - prevMidLive);
                float highFlux = jumped ? 0f : Math.Abs(high - prevHighLive);
                float midRise = Math.Max(0f, mid - prevMidLive) * 2.2f;
                float highRise = Math.Max(0f, high - prevHighLive) * 2.4f;
                prevBassLive = bass;
                prevMidLive = mid;
                prevHighLive = high;

                var smp = moment.Sample;
                float scoreBandAvg = 0.34f * smp.Energy + 0.24f * smp.Bass + 0.24f * smp.Mid + 0.18f * smp.High;
                float liveBandAvg = 0.36f * bass + 0.40f * mid + 0.24f * high;
                // The ceiling must be absolute loudness. Score features are normalised per song (a whisper
                // ballad's chorus reads 1.0 there), so they mostly decide the song-relative position below.
                float instHeight = Math.Clamp(scoreBandAvg * 0.3f + liveBandAvg * 0.7f, 0f, 1f);
                float instVol = Math.Clamp(
                    smp.Onset * 0.42f + smp.Kick * 0.28f + smp.Snare * 0.24f + smp.HiHat * 0.14f
                    + (bassFlux + midFlux + highFlux) * 1.45f, 0f, 1f);

                StepSpectral(instHeight, instVol, dt, jumped);
                float scoreNow = MusicScore.BandLevel(smp);
                scoreLevel = jumped || scoreLevel == 0f ? scoreNow
                    : scoreLevel + (scoreNow - scoreLevel) * Blend(dt, scoreNow > scoreLevel ? 2.2f : 1.0f);
                var (median, upper) = Score.LevelSpread;
                float relative = SmoothStep(median, median + Math.Max(0.06f, (upper - median) * 0.6f), scoreLevel);
                float targetChorus = ArcTarget(moment.Chorus, relative);

                // Darken before a drop only when the drop is acoustically real (its own energy, not a lyric
                // label) and something is actually sounding now. Silence never holds its breath.
                float targetBuild = moment.Build * SmoothStep(0.35f, 0.75f, moment.NextDropIntensity)
                    * SmoothStep(0.06f, 0.24f, specHeight + 0.5f * specVolatility);
                Chorus = jumped ? targetChorus : Chorus + (targetChorus - Chorus) * Blend(dt, targetChorus > Chorus ? 2.1f : 0.9f);
                Build = jumped ? targetBuild : Build + (targetBuild - Build) * Blend(dt, targetBuild > Build ? 3.2f : 5.5f);
                TrackDrop(jumped, moment.DropAgeSec < 98f ? moment.DropAgeSec : -1f, dt);

                // Silky, zero-jitter envelopes for Kick/Snare/HiHat/Downbeat/Harmony (no forced fake kicks on gentle songs).
                float bassPresence = SmoothStep(0.16f, 0.55f, Math.Max(smp.Bass, bass));
                float beatAccent = moment.CurrentBeatStrength >= 0.30f ? moment.BeatPulse * bassPresence * 0.42f : 0f;
                float tgtKick = Math.Clamp(Math.Max(smp.Kick * 0.88f + beatAccent, beat * bass * 0.72f), 0f, 1f);
                float tgtSnare = Math.Clamp(Math.Max(smp.Snare * 0.86f, midRise * 0.45f), 0f, 1f);
                float tgtHat = Math.Clamp(Math.Max(smp.HiHat * 0.84f, highRise * 0.45f), 0f, 1f);
                float tgtDown = moment.DownbeatPulse * bassPresence;
                float tgtChord = smp.ChordChange;

                Kick = tgtKick > Kick ? Kick + (tgtKick - Kick) * Blend(dt, 22f) : Kick * MathF.Exp(-dt * 5.8f);
                Snare = tgtSnare > Snare ? Snare + (tgtSnare - Snare) * Blend(dt, 24f) : Snare * MathF.Exp(-dt * 7.2f);
                HiHat = tgtHat > HiHat ? HiHat + (tgtHat - HiHat) * Blend(dt, 26f) : HiHat * MathF.Exp(-dt * 9.5f);
                DownbeatPulse = tgtDown > DownbeatPulse ? DownbeatPulse + (tgtDown - DownbeatPulse) * Blend(dt, 18f) : DownbeatPulse * MathF.Exp(-dt * 3.6f);
                ChordChange = tgtChord > ChordChange ? ChordChange + (tgtChord - ChordChange) * Blend(dt, 12f) : ChordChange * MathF.Exp(-dt * 1.6f);
                // Smooth circular wrap on Circle-of-Fifths hue so harmonic color tides glide naturally.
                float hd = smp.ChordHue - ChordHue;
                if (hd > 0.5f) hd -= 1f;
                else if (hd < -0.5f) hd += 1f;
                ChordHue = (ChordHue + hd * Blend(dt, 2.4f) + 1f) % 1f;
                Melody += (smp.Melody - Melody) * Blend(dt, 4.8f);

                for (int i = 0; i < ShellCount; i++) ShellAge[i] = Math.Min(99, ShellAge[i] + dt);
                bool scoreBeatLanded = false;
                float scoreBeatPower = 0f;
                if (moment.BeatIndex >= 0)
                {
                    if (!jumped && lastScoreBeatIndex >= 0 && moment.BeatIndex > lastScoreBeatIndex
                        && moment.CurrentBeatStrength >= 0.30f && (smp.Kick >= 0.22f || smp.Onset >= 0.28f || smp.Energy >= 0.42f))
                    {
                        scoreBeatLanded = true;
                        bool isDown = moment.BeatInBar == 0 || smp.IsDownbeat;
                        float roleWeight = isDown ? 0.95f
                            : ((moment.BeatInBar == 1 || moment.BeatInBar == 3) ? 0.76f : 0.58f);
                        scoreBeatPower = Math.Clamp((0.36f + 0.58f * moment.CurrentBeatStrength) * roleWeight, 0.35f, 0.95f);
                    }
                    lastScoreBeatIndex = moment.BeatIndex;
                }
                // Fire a shockwave shell on every verified score beat, while still allowing strong
                // syncopated fills/drops from live FFT without double-firing on the same kick.
                float lastShellAge = ShellAge[(nextShell + ShellCount - 1) % ShellCount];
                bool liveBeatHit = Score.HasBeatGrid
                    ? (beat > previousBeat + .18f && beat > .62f && lastShellAge > .24f)
                    : (beat > previousBeat + .14f && beat > .38f && lastShellAge > .22f);
                if ((scoreBeatLanded && lastShellAge > .18f) || liveBeatHit)
                {
                    ShellAge[nextShell] = 0;
                    ShellPower[nextShell] = Math.Min(1, scoreBeatLanded ? scoreBeatPower : Math.Max(0.5f, beat));
                    nextShell = (nextShell + 1) % ShellCount;
                }
                previousBeat = beat;
                return;
            }

            Moment = default;
            float liveMidRise = Math.Max(0f, mid - prevMidLive) * 3.0f;
            float liveHighRise = Math.Max(0f, high - prevHighLive) * 3.2f;
            float liveFlux = jumped ? 0f : Math.Abs(bass - prevBassLive) + Math.Abs(mid - prevMidLive) + Math.Abs(high - prevHighLive);
            prevBassLive = bass;
            prevMidLive = mid;
            prevHighLive = high;
            StepSpectral(Math.Clamp(0.36f * bass + 0.40f * mid + 0.24f * high, 0f, 1f),
                Math.Clamp(liveFlux * 1.45f + 0.35f * beat * bass, 0f, 1f), dt, jumped);
            // Song-so-far level: a running mean over the audible part, quick at first, then about 30 s.
            if (specHeight >= 0.03f)
            {
                songTime += dt;
                songLevel = songTime <= dt ? specHeight
                    : songLevel + (specHeight - songLevel) * Blend(dt, 1f / Math.Clamp(songTime, 3f, 30f));
            }
            float liveRelative = SmoothStep(songLevel - 0.01f, songLevel + 0.14f, specHeight);
            float liveKick = Math.Clamp(beat * (0.4f + 0.6f * bass), 0f, 1f);
            Kick = liveKick > Kick ? liveKick : Kick * MathF.Exp(-dt * 9.5f);
            Snare = liveMidRise > Snare ? Math.Clamp(liveMidRise, 0f, 1f) : Snare * MathF.Exp(-dt * 12f);
            HiHat = liveHighRise > HiHat ? Math.Clamp(liveHighRise, 0f, 1f) : HiHat * MathF.Exp(-dt * 15f);
            DownbeatPulse *= MathF.Exp(-dt * 5.8f);
            ChordChange *= MathF.Exp(-dt * 2.6f);
            Melody += (Math.Clamp(0.25f + 0.55f * high + 0.20f * mid, 0f, 1f) - Melody) * Blend(dt, 4f);
            float level = .4f * bass + .42f * mid + .18f * high;
            if (elapsed == 0) shortLevel = longLevel = level;
            elapsed += dt;
            shortLevel += (level - shortLevel) * Blend(dt, 2.4f);
            longLevel += (level - longLevel) * Blend(dt, .09f);
            rising = shortLevel > longLevel * 1.16f + .03f ? rising + dt : 0;
            if (elapsed > 6 && rising > .8f) surgeHold = 6;
            surgeHold -= dt;

            bool staged = choruses.Count > 0, inside = false;
            float ahead = float.MaxValue, landed = 99;
            foreach (var (start, end) in choruses)
            {
                if (positionMs >= start && positionMs < end)
                {
                    inside = true;
                    landed = (positionMs - start) * .001f;
                }
                else if (positionMs < start) ahead = Math.Min(ahead, (start - positionMs) * .001f);
            }
            NextChorus = ahead;
            if (!staged) inside = surgeHold > 0;

            // Without a pre-scan the lyric chorus is only a structural hint. How far it blooms is decided
            // by what is actually sounding, exactly like the scored path: silence stays dark.
            float target = ArcTarget(inside ? 1 : 0, liveRelative);
            Chorus = jumped ? target : Chorus + (target - Chorus) * Blend(dt, target > Chorus ? 2.6f : .8f);
            TrackDrop(jumped, inside && staged ? landed : -1f, dt);

            float anticipation = !inside && ahead < BuildSeconds ? 1 - ahead / BuildSeconds : 0;
            anticipation *= SmoothStep(.08f, .28f, longLevel);
            Build = anticipation > 0 ? anticipation : jumped ? 0 : Build * (1 - Blend(dt, 7));

            for (int i = 0; i < ShellCount; i++) ShellAge[i] = Math.Min(99, ShellAge[i] + dt);
            if (beat > previousBeat + .16f && beat > .42f && ShellAge[(nextShell + ShellCount - 1) % ShellCount] > .26f)
            {
                ShellAge[nextShell] = 0;
                ShellPower[nextShell] = Math.Min(1, beat);
                nextShell = (nextShell + 1) % ShellCount;
            }
            previousBeat = beat;
        }

        void StepSpectral(float instHeight, float instVol, float dt, bool jumped)
        {
            if (jumped || (specHeight == 0f && specFloor == 0f))
            {
                specHeight = instHeight;
                specVolatility = instVol;
                specFloor = Math.Min(instHeight, 0.42f);
                return;
            }
            specHeight += (instHeight - specHeight) * Blend(dt, instHeight > specHeight ? 2.2f : 1.0f);
            specVolatility += (instVol - specVolatility) * Blend(dt, instVol > specVolatility ? 2.4f : 0.9f);
            specFloor += (instHeight - specFloor) * Blend(dt, 0.12f);
        }

        /// <summary>
        /// Climax target from a structural hint (lyric/score chorus, 0..1), the measured sound, and how far
        /// above this song's own usual level the moment sits (0..1). The sound sets the ceiling, so silence
        /// or a hushed ballad stays near zero; the song-relative position decides how much of it is used,
        /// so a track that is loud throughout rests low and only its own louder sections reach the peak.
        /// </summary>
        float ArcTarget(float structural, float relative)
        {
            float loudGate = SmoothStep(0.32f, 0.78f, specHeight);
            float fluxGate = SmoothStep(0.14f, 0.56f, specVolatility);
            float liftGate = SmoothStep(0.06f, 0.26f, Math.Max(0f, specHeight - specFloor));
            float spectralSurge = Math.Clamp(loudGate * (0.45f + 0.55f * fluxGate) + liftGate * 0.28f * loudGate, 0f, 1f);
            float acousticDrive = SmoothStep(0.20f, 0.70f, specHeight * 0.62f + specVolatility * 0.58f);
            // A faint structural floor is allowed only while something is audible.
            float floor = 0.14f * SmoothStep(0.05f, 0.20f, specHeight);
            float bloom = structural * (floor + (1f - floor) * acousticDrive);
            float target = Math.Max(bloom, spectralSurge);
            if (structural > 0.25f && spectralSurge > 0.35f) target += 0.12f * structural * acousticDrive;
            return Math.Clamp(target * (0.25f + 0.75f * Math.Clamp(relative, 0f, 1f)), 0f, 1f);
        }

        /// <summary>
        /// A drop is when the measured climax actually crosses up through half, never a lyric timestamp on
        /// its own. A known section start keeps the age exact when the swell lands with it (or after a seek).
        /// </summary>
        void TrackDrop(bool jumped, float landed, float dt)
        {
            if (jumped) dropArmed = true;
            if (dropArmed && Chorus > .5f)
            {
                sinceDrop = landed >= 0f && (jumped || landed < 1.5f) ? landed : 0f;
                dropArmed = false;
            }
            else sinceDrop = Math.Min(99, sinceDrop + dt);
            if (Chorus < .25f) dropArmed = true;
        }

        static float Blend(float dt, float rate) => 1 - (float)Math.Exp(-dt * rate);

        static float SmoothStep(float edge0, float edge1, float x)
        {
            if (edge1 <= edge0) return x >= edge1 ? 1f : 0f;
            float t = Math.Clamp((x - edge0) / (edge1 - edge0), 0f, 1f);
            return t * t * (3f - 2f * t);
        }
    }
}
