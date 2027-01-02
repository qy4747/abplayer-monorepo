using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;

namespace ABPlayer
{
    public enum AbLoopEndedAction
    {
        None = 0,
        JumpToA = 1,
        SuppressCompletion = 2
    }

    /// <summary>
    /// Pure deterministic A-B loop state machine with auto-swap (B &lt; A), minimum span
    /// enforcement (&gt;= 1000ms), cooldown, and manual-seek-outside guard to prevent
    /// infinite seek loops or unwanted snap-backs.
    /// </summary>
    public sealed class AbLoopStateMachine
    {
        public const long MinSpanMs = 1000L;
        public const double LoopCooldownSec = 0.65;
        public const double ReturnGuardTimeoutSec = 1.50;
        public const double ManualSeekSettleGraceSec = 0.80;
        public const long ManualSeekToleranceMs = 500L;
        public const int MaxConsecutiveJumpRetries = 3;

        long? startMs;
        long? endMs;
        bool enabled;
        bool waitingForReturnToA;
        bool manualOutsideSuppressed;
        bool waitingForManualSeekSettle;
        double manualSeekSettleStartSec = -1.0;
        double lastJumpAtSec = -1000.0;
        int consecutiveJumpAttempts;
        bool autoPausedAfterRetryLimit;
        bool pendingEndedRetry;
        long pendingEndedDurationMs;

        public long? StartMs => startMs;
        public long? EndMs => endMs;
        public bool Enabled => enabled;
        public bool HasPointA => startMs.HasValue;
        public bool HasPointB => endMs.HasValue;
        public bool IsValidRange => startMs.HasValue && endMs.HasValue && (endMs.Value - startMs.Value) >= MinSpanMs;
        public bool IsSuppressedByManualSeekOutside => manualOutsideSuppressed;
        public bool AutoPausedAfterRetryLimit => autoPausedAfterRetryLimit;
        public bool HasPendingEndedRetry => pendingEndedRetry;

        public bool SetPointA(long positionMs, long durationMs)
        {
            long pos = ClampToDuration(positionMs, durationMs);
            startMs = pos;
            waitingForReturnToA = false;
            manualOutsideSuppressed = false;
            if (endMs.HasValue)
            {
                if (!NormalizePair(durationMs))
                {
                    enabled = false;
                    return false;
                }
                enabled = true;
                return true;
            }
            enabled = false;
            return true;
        }

        public bool SetPointB(long positionMs, long durationMs)
        {
            long pos = ClampToDuration(positionMs, durationMs);
            endMs = pos;
            waitingForReturnToA = false;
            manualOutsideSuppressed = false;
            if (startMs.HasValue)
            {
                if (!NormalizePair(durationMs))
                {
                    enabled = false;
                    return false;
                }
                enabled = true;
                return true;
            }
            enabled = false;
            return true;
        }

        public bool SetRange(long aMs, long bMs, long durationMs, bool enable = true)
        {
            startMs = ClampToDuration(aMs, durationMs);
            endMs = ClampToDuration(bMs, durationMs);
            waitingForReturnToA = false;
            manualOutsideSuppressed = false;
            if (!NormalizePair(durationMs))
            {
                startMs = null;
                endMs = null;
                enabled = false;
                return false;
            }
            enabled = enable;
            return true;
        }

        public bool Toggle()
        {
            if (!IsValidRange)
            {
                enabled = false;
                return false;
            }
            enabled = !enabled;
            if (enabled)
            {
                waitingForReturnToA = false;
                waitingForManualSeekSettle = false;
                manualSeekSettleStartSec = -1.0;
                manualOutsideSuppressed = false;
                consecutiveJumpAttempts = 0;
                autoPausedAfterRetryLimit = false;
            }
            return enabled;
        }

        public void SetEnabled(bool value)
        {
            if (!value || !IsValidRange)
            {
                enabled = false;
                return;
            }
            enabled = true;
            waitingForReturnToA = false;
            waitingForManualSeekSettle = false;
            manualSeekSettleStartSec = -1.0;
            manualOutsideSuppressed = false;
            consecutiveJumpAttempts = 0;
            autoPausedAfterRetryLimit = false;
        }

        public void Clear()
        {
            startMs = null;
            endMs = null;
            enabled = false;
            waitingForReturnToA = false;
            waitingForManualSeekSettle = false;
            manualSeekSettleStartSec = -1.0;
            manualOutsideSuppressed = false;
            consecutiveJumpAttempts = 0;
            autoPausedAfterRetryLimit = false;
            pendingEndedRetry = false;
            pendingEndedDurationMs = 0L;
            lastJumpAtSec = -1000.0;
        }

        public void ResetForMediaChange() => Clear();

        public void NotifyManualSeek(long seekTargetMs)
        {
            waitingForReturnToA = false;
            manualSeekSettleStartSec = -1.0;
            consecutiveJumpAttempts = 0;
            pendingEndedRetry = false;
            pendingEndedDurationMs = 0L;
            if (!enabled || !IsValidRange) return;
            long a = startMs.Value;
            long b = endMs.Value;
            if (seekTargetMs < a - ManualSeekToleranceMs || seekTargetMs > b + ManualSeekToleranceMs)
            {
                manualOutsideSuppressed = true;
                waitingForManualSeekSettle = false;
            }
            else
            {
                manualOutsideSuppressed = false;
                // Wait until observed position actually lands below B (or brief grace window elapses)
                // so a stale pre-seek frame past B never immediately overwrites the manual seek.
                waitingForManualSeekSettle = seekTargetMs < b;
            }
        }

        public bool Evaluate(long positionMs, bool isPlaying, double nowSec, out long jumpTargetMs)
            => Evaluate(positionMs, isPlaying, nowSec, out jumpTargetMs, out _);

        public bool Evaluate(long positionMs, bool isPlaying, double nowSec, out long jumpTargetMs, out bool autoPaused)
        {
            jumpTargetMs = -1L;
            autoPaused = false;
            if (!enabled || !IsValidRange || !isPlaying || manualOutsideSuppressed)
                return false;

            long a = startMs.Value;
            long b = endMs.Value;
            long returnThreshold = b - Math.Min(250L, (b - a) / 2L);

            if (positionMs < returnThreshold)
            {
                waitingForReturnToA = false;
                waitingForManualSeekSettle = false;
                manualSeekSettleStartSec = -1.0;
                consecutiveJumpAttempts = 0;
                return false;
            }

            if (waitingForManualSeekSettle)
            {
                if (manualSeekSettleStartSec < 0.0)
                {
                    manualSeekSettleStartSec = nowSec;
                    return false;
                }
                if (nowSec - manualSeekSettleStartSec < ManualSeekSettleGraceSec)
                    return false;
                waitingForManualSeekSettle = false;
                manualSeekSettleStartSec = -1.0;
            }

            if (waitingForReturnToA)
            {
                if (nowSec - lastJumpAtSec < ReturnGuardTimeoutSec)
                    return false;
                waitingForReturnToA = false;
            }

            if (nowSec - lastJumpAtSec < LoopCooldownSec)
                return false;

            if (positionMs >= b)
            {
                if (consecutiveJumpAttempts >= MaxConsecutiveJumpRetries)
                {
                    enabled = false;
                    waitingForReturnToA = false;
                    consecutiveJumpAttempts = 0;
                    autoPausedAfterRetryLimit = true;
                    autoPaused = true;
                    return false;
                }

                consecutiveJumpAttempts++;
                lastJumpAtSec = nowSec;
                waitingForReturnToA = true;
                jumpTargetMs = a;
                return true;
            }

            return false;
        }

        public bool EvaluateOnPlaybackEnded(long durationMs, out long jumpTargetMs)
            => EvaluateOnPlaybackEndedState(durationMs, lastJumpAtSec + LoopCooldownSec + 0.1, out jumpTargetMs, out _) == AbLoopEndedAction.JumpToA;

        public bool EvaluateOnPlaybackEnded(long durationMs, double nowSec, out long jumpTargetMs, out bool autoPaused)
            => EvaluateOnPlaybackEndedState(durationMs, nowSec, out jumpTargetMs, out autoPaused) == AbLoopEndedAction.JumpToA;

        public AbLoopEndedAction EvaluateOnPlaybackEndedState(long durationMs, double nowSec, out long jumpTargetMs, out bool autoPaused)
        {
            jumpTargetMs = -1L;
            autoPaused = false;
            if (!enabled || !IsValidRange || manualOutsideSuppressed)
            {
                pendingEndedRetry = false;
                return AbLoopEndedAction.None;
            }
            if (durationMs > 0L && endMs.Value < durationMs - 1500L)
            {
                pendingEndedRetry = false;
                return AbLoopEndedAction.None;
            }
            if (waitingForManualSeekSettle)
            {
                if (manualSeekSettleStartSec < 0.0) manualSeekSettleStartSec = nowSec;
                if (nowSec - manualSeekSettleStartSec < ManualSeekSettleGraceSec)
                {
                    // Stale EOS arrived before an in-flight manual seek into [A, B] settled; suppress completion
                    // without overwriting the user's manual seek target.
                    return AbLoopEndedAction.SuppressCompletion;
                }
                waitingForManualSeekSettle = false;
                manualSeekSettleStartSec = -1.0;
            }
            if (nowSec - lastJumpAtSec < LoopCooldownSec)
            {
                pendingEndedRetry = true;
                pendingEndedDurationMs = durationMs;
                return AbLoopEndedAction.SuppressCompletion;
            }
            pendingEndedRetry = false;
            pendingEndedDurationMs = 0L;
            if (consecutiveJumpAttempts >= MaxConsecutiveJumpRetries)
            {
                enabled = false;
                waitingForReturnToA = false;
                consecutiveJumpAttempts = 0;
                autoPausedAfterRetryLimit = true;
                autoPaused = true;
                return AbLoopEndedAction.None;
            }

            consecutiveJumpAttempts++;
            lastJumpAtSec = nowSec;
            waitingForReturnToA = true;
            waitingForManualSeekSettle = false;
            manualSeekSettleStartSec = -1.0;
            jumpTargetMs = startMs.Value;
            return AbLoopEndedAction.JumpToA;
        }

        /// <summary>
        /// Drives a deferred EOS loop jump that was suppressed during cooldown, independent of IsPlaying
        /// (since Media3 enters ended/!IsPlaying after emitting EOS once).
        /// </summary>
        public AbLoopEndedAction TickPendingEndedRetry(long rawPositionMs, double nowSec, out long jumpTargetMs, out bool autoPaused)
        {
            jumpTargetMs = -1L;
            autoPaused = false;
            if (!pendingEndedRetry) return AbLoopEndedAction.None;
            if (!enabled || !IsValidRange || manualOutsideSuppressed)
            {
                pendingEndedRetry = false;
                pendingEndedDurationMs = 0L;
                return AbLoopEndedAction.None;
            }
            if (rawPositionMs >= 0L && rawPositionMs < endMs.Value - 150L)
            {
                // Decoder already landed back inside [A, B); clear pending ended retry cleanly.
                pendingEndedRetry = false;
                pendingEndedDurationMs = 0L;
                waitingForReturnToA = false;
                waitingForManualSeekSettle = false;
                manualSeekSettleStartSec = -1.0;
                consecutiveJumpAttempts = 0;
                return AbLoopEndedAction.None;
            }
            if (nowSec - lastJumpAtSec < LoopCooldownSec)
                return AbLoopEndedAction.SuppressCompletion;

            long dur = pendingEndedDurationMs;
            return EvaluateOnPlaybackEndedState(dur, nowSec, out jumpTargetMs, out autoPaused);
        }

        bool NormalizePair(long durationMs)
        {
            if (!startMs.HasValue || !endMs.HasValue) return false;
            if (durationMs > 0L && durationMs < MinSpanMs) return false;

            long a = startMs.Value;
            long b = endMs.Value;
            if (b < a)
            {
                long tmp = a;
                a = b;
                b = tmp;
            }

            if (b - a < MinSpanMs)
            {
                long expandedB = a + MinSpanMs;
                if (durationMs > 0L && expandedB > durationMs)
                {
                    b = durationMs;
                    a = Math.Max(0L, durationMs - MinSpanMs);
                }
                else
                {
                    b = expandedB;
                }
            }

            if (b - a < MinSpanMs) return false;
            startMs = a;
            endMs = b;
            return true;
        }

        static long ClampToDuration(long positionMs, long durationMs)
        {
            long pos = positionMs < 0L ? 0L : positionMs;
            if (durationMs > 0L && pos > durationMs) return durationMs;
            return pos;
        }
    }

    public sealed class TimestampBookmark
    {
        public long PositionMs;
        public string Label = "";
        public long CreatedAtUnixMs;

        public TimestampBookmark() { }

        public TimestampBookmark(long positionMs, string label, long createdAtUnixMs)
        {
            PositionMs = positionMs < 0L ? 0L : positionMs;
            Label = label ?? "";
            CreatedAtUnixMs = createdAtUnixMs;
        }

        public TimestampBookmark Clone()
        {
            return new TimestampBookmark(PositionMs, Label, CreatedAtUnixMs);
        }
    }

    /// <summary>
    /// Pure rules for per-video timestamp bookmarks: sorted ascending by PositionMs,
    /// deduplicated within 2000ms, capped at 32 per video.
    /// </summary>
    public static class TimestampBookmarkRules
    {
        public const int MaxBookmarksPerVideo = 32;
        public const long DedupeWindowMs = 2000L;
        public const int MaxLabelLength = 40;

        public static string FormatTimestampMs(long ms)
        {
            long clamped = ms < 0L ? 0L : ms;
            long totalSec = clamped / 1000L;
            long hours = totalSec / 3600L;
            long mins = (totalSec % 3600L) / 60L;
            long secs = totalSec % 60L;
            if (hours > 0L)
                return hours.ToString() + ":" + mins.ToString("D2") + ":" + secs.ToString("D2");
            return mins.ToString("D2") + ":" + secs.ToString("D2");
        }

        public static string CleanLabel(string rawLabel, long positionMs)
        {
            string s = (rawLabel ?? "").Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
            if (s.Length > MaxLabelLength) s = s.Substring(0, MaxLabelLength).Trim();
            return s.Length > 0 ? s : "书签 " + FormatTimestampMs(positionMs);
        }

        public static List<TimestampBookmark> AddOrUpdate(
            IReadOnlyList<TimestampBookmark> existing,
            long positionMs,
            long durationMs,
            string label,
            long nowUnixMs,
            out TimestampBookmark addedOrUpdated,
            out bool replacedExisting)
        {
            var list = Normalize(existing, durationMs);
            long pos = positionMs < 0L ? 0L : positionMs;
            if (durationMs > 0L && pos > durationMs) pos = durationMs;
            string cleanLabel = CleanLabel(label, pos);

            int matchIndex = -1;
            long bestDist = long.MaxValue;
            for (int i = 0; i < list.Count; i++)
            {
                long dist = Math.Abs(list[i].PositionMs - pos);
                if (dist <= DedupeWindowMs && dist < bestDist)
                {
                    bestDist = dist;
                    matchIndex = i;
                }
            }

            if (matchIndex >= 0)
            {
                var updated = new TimestampBookmark(pos, cleanLabel, nowUnixMs);
                list[matchIndex] = updated;
                replacedExisting = true;
                list = Normalize(list, durationMs);
                addedOrUpdated = FindClosestOrFallback(list, pos, updated);
                return list;
            }

            var created = new TimestampBookmark(pos, cleanLabel, nowUnixMs);
            list.Add(created);
            replacedExisting = false;

            while (list.Count > MaxBookmarksPerVideo)
            {
                int evictIdx = FindOldestIndex(list, created);
                list.RemoveAt(evictIdx);
            }

            list = Normalize(list, durationMs);
            addedOrUpdated = FindClosestOrFallback(list, pos, created);
            return list;
        }

        static TimestampBookmark FindClosestOrFallback(List<TimestampBookmark> list, long targetPosMs, TimestampBookmark fallback)
        {
            TimestampBookmark best = null;
            long bestDist = long.MaxValue;
            for (int i = 0; i < list.Count; i++)
            {
                long dist = Math.Abs(list[i].PositionMs - targetPosMs);
                if (dist < bestDist)
                {
                    bestDist = dist;
                    best = list[i];
                }
            }
            return best != null ? best.Clone() : fallback.Clone();
        }

        public static List<TimestampBookmark> RemoveAt(IReadOnlyList<TimestampBookmark> existing, int index)
        {
            var list = Normalize(existing, 0L);
            if (index >= 0 && index < list.Count)
                list.RemoveAt(index);
            return list;
        }

        public static List<TimestampBookmark> RemoveNear(
            IReadOnlyList<TimestampBookmark> existing,
            long positionMs,
            long toleranceMs = DedupeWindowMs)
        {
            var list = Normalize(existing, 0L);
            long tol = toleranceMs < 0L ? 0L : toleranceMs;
            int bestIdx = -1;
            long bestDist = long.MaxValue;
            for (int i = 0; i < list.Count; i++)
            {
                long dist = Math.Abs(list[i].PositionMs - positionMs);
                if (dist <= tol && dist < bestDist)
                {
                    bestDist = dist;
                    bestIdx = i;
                }
            }
            if (bestIdx >= 0) list.RemoveAt(bestIdx);
            return list;
        }

        public static List<TimestampBookmark> Normalize(IReadOnlyList<TimestampBookmark> raw, long durationMs = 0L)
        {
            var list = new List<TimestampBookmark>();
            if (raw == null || raw.Count == 0) return list;

            var sortedInput = new List<TimestampBookmark>(raw.Count);
            for (int i = 0; i < raw.Count; i++)
            {
                var item = raw[i];
                if (item == null) continue;
                long pos = item.PositionMs < 0L ? 0L : item.PositionMs;
                if (durationMs > 0L && pos > durationMs) pos = durationMs;
                sortedInput.Add(new TimestampBookmark(pos, CleanLabel(item.Label, pos), item.CreatedAtUnixMs));
            }

            sortedInput.Sort(CompareByPosition);

            for (int i = 0; i < sortedInput.Count; i++)
            {
                var candidate = sortedInput[i];
                if (list.Count > 0 && Math.Abs(candidate.PositionMs - list[list.Count - 1].PositionMs) <= DedupeWindowMs)
                {
                    // Keep the newer bookmark when deduplicating close entries.
                    if (candidate.CreatedAtUnixMs >= list[list.Count - 1].CreatedAtUnixMs)
                        list[list.Count - 1] = candidate;
                    continue;
                }
                list.Add(candidate);
            }

            while (list.Count > MaxBookmarksPerVideo)
            {
                int evictIdx = FindOldestIndex(list, null);
                list.RemoveAt(evictIdx);
            }

            list.Sort(CompareByPosition);
            return list;
        }

        public static TimestampBookmark FindNext(IReadOnlyList<TimestampBookmark> sorted, long currentPositionMs, long marginMs = 500L)
        {
            if (sorted == null || sorted.Count == 0) return null;
            long threshold = currentPositionMs + Math.Max(0L, marginMs);
            for (int i = 0; i < sorted.Count; i++)
            {
                if (sorted[i] != null && sorted[i].PositionMs > threshold)
                    return sorted[i];
            }
            return null;
        }

        public static TimestampBookmark FindPrevious(IReadOnlyList<TimestampBookmark> sorted, long currentPositionMs, long marginMs = 1500L)
        {
            if (sorted == null || sorted.Count == 0) return null;
            long threshold = currentPositionMs - Math.Max(0L, marginMs);
            for (int i = sorted.Count - 1; i >= 0; i--)
            {
                if (sorted[i] != null && sorted[i].PositionMs < threshold)
                    return sorted[i];
            }
            return null;
        }

        static int FindOldestIndex(List<TimestampBookmark> list, TimestampBookmark protect)
        {
            int oldestIdx = 0;
            long oldestTs = long.MaxValue;
            for (int i = 0; i < list.Count; i++)
            {
                if (ReferenceEquals(list[i], protect)) continue;
                if (list[i].CreatedAtUnixMs < oldestTs)
                {
                    oldestTs = list[i].CreatedAtUnixMs;
                    oldestIdx = i;
                }
            }
            return oldestIdx;
        }

        static int CompareByPosition(TimestampBookmark a, TimestampBookmark b)
        {
            if (ReferenceEquals(a, b)) return 0;
            if (a == null) return -1;
            if (b == null) return 1;
            int cmp = a.PositionMs.CompareTo(b.PositionMs);
            if (cmp != 0) return cmp;
            return a.CreatedAtUnixMs.CompareTo(b.CreatedAtUnixMs);
        }
    }

    public sealed class SkipIntroOutroConfig
    {
        public int IntroSeconds;
        public int OutroSeconds;
        public long UpdatedAtUnixMs;

        public SkipIntroOutroConfig() { }

        public SkipIntroOutroConfig(int introSeconds, int outroSeconds, long updatedAtUnixMs = 0L)
        {
            IntroSeconds = SkipIntroOutroRules.ClampSeconds(introSeconds);
            OutroSeconds = SkipIntroOutroRules.ClampSeconds(outroSeconds);
            UpdatedAtUnixMs = updatedAtUnixMs;
        }

        public bool IsConfigured => IntroSeconds > 0 || OutroSeconds > 0;

        public SkipIntroOutroConfig Clone()
        {
            return new SkipIntroOutroConfig(IntroSeconds, OutroSeconds, UpdatedAtUnixMs);
        }
    }

    public enum SkipActionKind
    {
        None = 0,
        SkipIntro = 1,
        SkipOutro = 2
    }

    public readonly struct SkipEvaluation
    {
        public readonly SkipActionKind Kind;
        public readonly long TargetMs;

        public SkipEvaluation(SkipActionKind kind, long targetMs)
        {
            Kind = kind;
            TargetMs = targetMs;
        }
    }

    public static class SkipIntroOutroRules
    {
        public const int MinSkipSeconds = 0;
        public const int MaxSkipSeconds = 300;
        public const long MinDurationHeadroomMs = 30_000L;
        public const long FreshStartMaxPositionMs = 5_000L;

        public static int ClampSeconds(int seconds)
        {
            if (seconds < MinSkipSeconds) return MinSkipSeconds;
            if (seconds > MaxSkipSeconds) return MaxSkipSeconds;
            return seconds;
        }

        public static bool IsDurationEligible(long durationMs, int introSeconds, int outroSeconds)
        {
            if (durationMs <= 0L) return false;
            long introMs = ClampSeconds(introSeconds) * 1000L;
            long outroMs = ClampSeconds(outroSeconds) * 1000L;
            if (introMs <= 0L && outroMs <= 0L) return false;
            return durationMs > introMs + outroMs + MinDurationHeadroomMs;
        }
    }

    /// <summary>
    /// Pure runtime evaluator for Folder / Series Skip Intro &amp; Outro.
    /// Triggers intro skip once near start on a fresh start (never after manual seek back
    /// into intro), triggers outro skip once entering [duration - outro, duration], and
    /// refuses to trigger on short clips where duration &lt;= intro + outro + 30s.
    /// </summary>
    public sealed class SkipIntroOutroStateMachine
    {
        bool introHandled;
        bool outroHandled;
        bool startedFresh;

        public bool IntroHandled => introHandled;
        public bool OutroHandled => outroHandled;
        public bool StartedFresh => startedFresh;

        public void BeginItem(bool isFreshStart, long initialPositionMs = 0L, long durationMs = 0L, SkipIntroOutroConfig config = null)
        {
            startedFresh = isFreshStart && initialPositionMs <= SkipIntroOutroRules.FreshStartMaxPositionMs;
            introHandled = !startedFresh;
            outroHandled = false;

            if (!startedFresh && config != null && config.OutroSeconds > 0 && durationMs > 0L)
            {
                long outroStartMs = durationMs - SkipIntroOutroRules.ClampSeconds(config.OutroSeconds) * 1000L;
                if (initialPositionMs >= outroStartMs)
                    outroHandled = true;
            }
        }

        public void NotifyManualSeek(long seekTargetMs, long durationMs, SkipIntroOutroConfig config)
        {
            if (config == null) return;
            long introMs = SkipIntroOutroRules.ClampSeconds(config.IntroSeconds) * 1000L;
            if (introMs > 0L && seekTargetMs < introMs)
                introHandled = true;

            long outroMs = SkipIntroOutroRules.ClampSeconds(config.OutroSeconds) * 1000L;
            if (outroMs > 0L && durationMs > 0L && seekTargetMs >= durationMs - outroMs)
                outroHandled = true;
        }

        public void RevertOutroHandled()
        {
            outroHandled = false;
        }

        public SkipEvaluation Evaluate(
            long positionMs,
            long durationMs,
            bool isPlaying,
            bool canSeek,
            bool isLive,
            SkipIntroOutroConfig config,
            bool abLoopActive = false,
            long maxSeekableMs = -1L)
        {
            if (!isPlaying || isLive || abLoopActive || config == null || durationMs <= 0L)
                return new SkipEvaluation(SkipActionKind.None, 0L);

            int introSec = SkipIntroOutroRules.ClampSeconds(config.IntroSeconds);
            int outroSec = SkipIntroOutroRules.ClampSeconds(config.OutroSeconds);
            if (!SkipIntroOutroRules.IsDurationEligible(durationMs, introSec, outroSec))
                return new SkipEvaluation(SkipActionKind.None, 0L);

            long introMs = introSec * 1000L;
            if (introMs > 0L && !introHandled)
            {
                if (positionMs >= 0L && positionMs < introMs)
                {
                    if (!canSeek)
                        return new SkipEvaluation(SkipActionKind.None, 0L);
                    if (maxSeekableMs >= 0L && maxSeekableMs < introMs)
                        return new SkipEvaluation(SkipActionKind.None, 0L);
                    introHandled = true;
                    return new SkipEvaluation(SkipActionKind.SkipIntro, introMs);
                }
                if (positionMs >= introMs)
                {
                    introHandled = true;
                }
            }

            long outroMs = outroSec * 1000L;
            if (outroMs > 0L && !outroHandled)
            {
                long outroStartMs = durationMs - outroMs;
                if (positionMs >= outroStartMs && positionMs <= durationMs)
                {
                    outroHandled = true;
                    return new SkipEvaluation(SkipActionKind.SkipOutro, outroStartMs);
                }
            }

            return new SkipEvaluation(SkipActionKind.None, 0L);
        }

        public void Reset()
        {
            introHandled = false;
            outroHandled = false;
            startedFresh = false;
        }
    }

    /// <summary>
    /// Extracts deterministic, privacy-safe normalized folder/series keys for Skip Intro/Outro.
    /// Priority: Emby SeriesId -&gt; Bilibili SeasonId -&gt; AVM MovieId -&gt; Parent directory of file path
    /// -&gt; Parent directory / series stem of contentKey or mediaUri.
    /// Never preserves query strings, credentials, or raw URLs in the returned key.
    /// </summary>
    public static class FolderSeriesKeyRules
    {
        public static string ResolveKey(
            string source,
            string embyServerId,
            string embySeriesId,
            long bilibiliSeasonId,
            int avmMovieId,
            string contentKey,
            string mediaUri,
            string filePath,
            string folderGroup = "",
            string avmLibraryId = "",
            bool isPcFolderFile = false,
            string pcFolderId = "")
        {
            string normSource = NormalizeToken(source);
            string normEmbySeries = NormalizeToken(embySeriesId);
            if (normEmbySeries.Length > 0)
            {
                string normServer = NormalizeToken(embyServerId);
                return normServer.Length > 0
                    ? "emby-series:" + normServer + ":" + normEmbySeries
                    : "emby-series:" + normEmbySeries;
            }

            if (bilibiliSeasonId > 0L)
                return "bili-season:" + bilibiliSeasonId.ToString();

            bool isBilibili = normSource == "bilibili" ||
                              IsBilibiliUrlOrKey(mediaUri) ||
                              IsBilibiliUrlOrKey(contentKey);
            if (isBilibili)
            {
                // Standalone Bilibili BVs without a season/collection ID must NEVER hash
                // https://www.bilibili.com/video/ into a shared folder key.
                string bvid = TryExtractBvid(contentKey);
                if (bvid.Length == 0) bvid = TryExtractBvid(mediaUri);
                if (bvid.Length > 0)
                    return "bili-video:" + HashHex24("bilibili|" + bvid);

                string biliStem = StripEpisodeSuffix(contentKey);
                if (biliStem.Length == 0) biliStem = StripEpisodeSuffix(mediaUri);
                if (biliStem.Length == 0) return "";
                return "bili-video:" + HashHex24("bilibili|" + biliStem);
            }

            string normLib = NormalizeToken(avmLibraryId);
            if (avmMovieId > 0)
            {
                if (isPcFolderFile)
                {
                    string normFolderId = NormalizeToken(pcFolderId);
                    if (normFolderId.Length > 0)
                        return "folder:" + HashHex24("pc-folder|" + normLib + "|" + normFolderId);
                    string pcParent = ExtractNormalizedParentDirectory(filePath);
                    if (pcParent.Length > 0)
                        return "folder:" + HashHex24("pc|" + normLib + "|" + pcParent);
                    string pcGroup = NormalizeToken(folderGroup);
                    if (pcGroup.Length > 0 && pcGroup != "folders")
                        return "folder:" + HashHex24("pc|" + normLib + "|" + pcGroup);
                    return "pc-file:" + HashHex24(normLib + "|" + avmMovieId.ToString());
                }

                return normLib.Length > 0
                    ? "avm-movie:" + HashHex24(normLib) + ":" + avmMovieId.ToString()
                    : "avm-movie:" + avmMovieId.ToString();
            }

            string parentFromPath = ExtractNormalizedParentDirectory(filePath);
            if (parentFromPath.Length > 0)
                return "folder:" + HashHex24(normSource + "|" + normLib + "|" + parentFromPath);

            string parentFromUri = ExtractNormalizedParentDirectory(mediaUri);
            if (parentFromUri.Length > 0)
                return "folder:" + HashHex24(normSource + "|" + normLib + "|" + parentFromUri);

            string parentFromContentKey = ExtractNormalizedParentDirectory(contentKey);
            if (parentFromContentKey.Length > 0)
                return "folder:" + HashHex24(normSource + "|" + normLib + "|" + parentFromContentKey);

            string group = NormalizeToken(folderGroup);
            if (group.Length > 0)
                return "group:" + HashHex24(normSource + "|" + normLib + "|" + group);

            string stem = StripEpisodeSuffix(contentKey);
            if (stem.Length == 0) stem = StripEpisodeSuffix(mediaUri);
            if (stem.Length == 0) return "";
            return "series:" + HashHex24(normSource + "|" + normLib + "|" + stem);
        }

        static bool IsBilibiliUrlOrKey(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim();
            return s.StartsWith("bili:", StringComparison.OrdinalIgnoreCase) ||
                   s.IndexOf("bilibili.com", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   s.IndexOf("b23.tv", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        static string TryExtractBvid(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            for (int i = 0; i <= raw.Length - 12; i++)
            {
                if ((raw[i] == 'B' || raw[i] == 'b') && (raw[i + 1] == 'V' || raw[i + 1] == 'v'))
                {
                    if (i > 0 && IsAsciiAlphaNum(raw[i - 1])) continue;
                    bool ok = true;
                    for (int j = 2; j < 12; j++)
                    {
                        if (!IsAsciiAlphaNum(raw[i + j])) { ok = false; break; }
                    }
                    if (!ok) continue;
                    if (i + 12 < raw.Length && IsAsciiAlphaNum(raw[i + 12])) continue;
                    return raw.Substring(i, 12).ToLowerInvariant();
                }
            }
            return "";
        }

        static bool IsAsciiAlphaNum(char c)
        {
            return (c >= '0' && c <= '9') || (c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z');
        }

        public static string ExtractNormalizedParentDirectory(string rawPathOrUri)
        {
            string trimmed = (rawPathOrUri ?? "").Trim();
            if (trimmed.Length == 0) return "";

            // Strip query and fragment first so tokens/signatures never enter the key.
            int qIdx = trimmed.IndexOf('?');
            if (qIdx >= 0) trimmed = trimmed.Substring(0, qIdx);
            int hashIdx = trimmed.IndexOf('#');
            if (hashIdx >= 0) trimmed = trimmed.Substring(0, hashIdx);

            string prefix = "";
            string pathPart = trimmed;

            if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri uri) &&
                !string.Equals(uri.Scheme, "file", StringComparison.OrdinalIgnoreCase) &&
                trimmed.IndexOf("://", StringComparison.Ordinal) > 0)
            {
                // Keep scheme + host + port (never userinfo!) + normalized parent path.
                string host = (uri.Host ?? "").ToLowerInvariant();
                string port = uri.IsDefaultPort ? "" : ":" + uri.Port.ToString();
                prefix = uri.Scheme.ToLowerInvariant() + "://" + host + port;
                pathPart = uri.AbsolutePath ?? "";
            }
            else if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
            {
                pathPart = trimmed.Substring(7);
                if (pathPart.Length >= 3 && pathPart[0] == '/' && pathPart[2] == ':')
                    pathPart = pathPart.Substring(1);
            }

            pathPart = pathPart.Replace('\\', '/');
            while (pathPart.IndexOf("//", StringComparison.Ordinal) >= 0)
                pathPart = pathPart.Replace("//", "/");

            if (pathPart.Length > 1 && pathPart.EndsWith("/", StringComparison.Ordinal))
                pathPart = pathPart.TrimEnd('/');

            int lastSlash = pathPart.LastIndexOf('/');
            if (lastSlash <= 0)
                return "";

            string parent = pathPart.Substring(0, lastSlash);
            if (parent.Length == 0 || parent == "/")
                return "";

            return (prefix + parent).ToLowerInvariant();
        }

        internal static string StripEpisodeSuffix(string raw)
        {
            string s = (raw ?? "").Trim();
            if (s.Length == 0) return "";
            int qIdx = s.IndexOf('?');
            if (qIdx >= 0) s = s.Substring(0, qIdx);
            int hIdx = s.IndexOf('#');
            if (hIdx >= 0) s = s.Substring(0, hIdx);

            // Handle both legacy ":cid:123" / ":p:2" and BilibiliClient.Playback ":p1:cid123" suffixes.
            bool stripped = true;
            while (stripped && s.Length > 0)
            {
                stripped = false;
                if (TryStripTrailingTaggedDigits(s, ":cid:", out string next) ||
                    TryStripTrailingTaggedDigits(s, ":cid", out next) ||
                    TryStripTrailingTaggedDigits(s, ":p:", out next) ||
                    TryStripTrailingTaggedDigits(s, ":p", out next))
                {
                    s = next;
                    stripped = true;
                }
            }
            return s.ToLowerInvariant();
        }

        static bool TryStripTrailingTaggedDigits(string input, string marker, out string stripped)
        {
            stripped = input;
            int idx = input.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (idx <= 0) return false;
            int digitsStart = idx + marker.Length;
            if (digitsStart >= input.Length) return false;
            for (int i = digitsStart; i < input.Length; i++)
            {
                if (input[i] < '0' || input[i] > '9') return false;
            }
            stripped = input.Substring(0, idx);
            return true;
        }

        static string NormalizeToken(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            return raw.Trim().ToLowerInvariant();
        }

        internal static string HashHex24(string input)
        {
            using (SHA256 sha = SHA256.Create())
            {
                byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(input ?? ""));
                var sb = new StringBuilder(24);
                for (int i = 0; i < 12; i++)
                    sb.Append(bytes[i].ToString("x2"));
                return sb.ToString();
            }
        }
    }
}
