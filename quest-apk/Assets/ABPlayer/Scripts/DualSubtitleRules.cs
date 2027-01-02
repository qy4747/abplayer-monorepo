using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ABPlayer
{
    /// <summary>
    /// Supported text subtitle formats parsed in pure C# without Java / Media3 coupling.
    /// </summary>
    public enum SubtitleTextFormat
    {
        Auto = 0,
        Srt = 1,
        Vtt = 2,
        Ass = 3
    }

    /// <summary>
    /// Selectable subtitle track descriptor shared across Bilibili, sidecar text, and Spatial sources.
    /// </summary>
    public sealed class SubtitleTrackOption
    {
        public string Key = "";
        public string Label = "";
        public string Language = "";
        public string SourceKind = "";
        public int SourceIndex = -1;
    }

    /// <summary>
    /// Pure C# subtitle cue representation for Unity-free parsing and rule verification.
    /// </summary>
    public sealed class ParsedSubtitleCue
    {
        public int Ordinal;
        public string Id = "";
        public long StartMs;
        public long EndMs;
        public string Text = "";
        public string Translation = "";
    }

    /// <summary>
    /// Result of resolving or updating primary + optional secondary subtitle track selection.
    /// </summary>
    public sealed class DualSubtitleSelectionResult
    {
        public string PrimaryTrackKey = "";
        public string SecondaryTrackKey = "";
        public bool SecondaryClearedDueToConflict;
        public bool RejectedDuplicate;
        public bool HasSecondary => !string.IsNullOrEmpty(SecondaryTrackKey);
    }

    /// <summary>
    /// Composed display text for single-track or dual-track subtitle rendering.
    /// </summary>
    public struct DualSubtitleComposedFrame
    {
        public string PrimaryLine;
        public string SecondaryLine;
        public bool IsDualTrackMode;
        public bool WasDeduplicated;
        public bool SecondaryFromPrimaryFallback;

        public bool HasPrimary => !string.IsNullOrEmpty(PrimaryLine);
        public bool HasSecondary => !string.IsNullOrEmpty(SecondaryLine);
        public bool HasAnyText => HasPrimary || HasSecondary;
        public bool IsDualLine => HasPrimary && HasSecondary;
        public bool SecondaryOnly => !HasPrimary && HasSecondary;
    }

    /// <summary>
    /// Pure, Unity-free (.NET Standard 2.1) dual-subtitle rules:
    /// - Primary + optional secondary track conflict guards
    /// - Independent timing offsets (-30000..+30000 ms) and effective query time evaluation
    /// - Dual-line layout composition & deduplication (preserving single-track output bit-for-bit)
    /// - SRT / WebVTT / ASS(SSA) pure C# text subtitle parser
    /// Compiled into both the Unity project and Tools/PlaybackRules.Tests.
    /// </summary>
    public static class DualSubtitleRules
    {
        public const int MinOffsetMs = -30000;
        public const int MaxOffsetMs = 30000;
        public const int DefaultOffsetStepMs = 250;
        public const int FineOffsetStepMs = 100;
        public const int MaxSubtitleBytes = 4 * 1024 * 1024;

        public static int ClampOffsetMs(int offsetMs)
        {
            if (offsetMs < MinOffsetMs) return MinOffsetMs;
            if (offsetMs > MaxOffsetMs) return MaxOffsetMs;
            return offsetMs;
        }

        public static int StepOffsetMs(int currentOffsetMs, int deltaMs)
        {
            long sum = (long)ClampOffsetMs(currentOffsetMs) + deltaMs;
            if (sum < MinOffsetMs) return MinOffsetMs;
            if (sum > MaxOffsetMs) return MaxOffsetMs;
            return (int)sum;
        }

        /// <summary>
        /// Computes effective subtitle timeline position for a track with an independent offset.
        /// Positive offset delays cues (shows later); negative offset advances cues (shows earlier).
        /// Returns false when playbackMs - offsetMs &lt; 0 so cues starting at 0ms are not displayed early.
        /// </summary>
        public static bool TryComputeEffectiveQueryTimeMs(long playbackMs, int offsetMs, out long effectiveMs)
        {
            long safePlayback = playbackMs < 0L ? 0L : playbackMs;
            long clampedOffset = ClampOffsetMs(offsetMs);
            long raw = safePlayback - clampedOffset;
            if (raw < 0L)
            {
                effectiveMs = 0L;
                return false;
            }
            effectiveMs = raw;
            return true;
        }

        /// <summary>
        /// Clamped convenience wrapper (>= 0). Prefer <see cref="TryComputeEffectiveQueryTimeMs"/>
        /// for cue evaluation so 0ms cues are not shown prematurely under positive offsets.
        /// </summary>
        public static long ComputeEffectiveQueryTimeMs(long playbackMs, int offsetMs)
        {
            return TryComputeEffectiveQueryTimeMs(playbackMs, offsetMs, out long effectiveMs) ? effectiveMs : 0L;
        }

        /// <summary>
        /// Resolves the authorized HTTP(S) origin for subtitle auth headers.
        /// Prefers explicit <paramref name="headerScopeOrigin"/> (e.g. Emby server base URL even when
        /// media streams from a CDN host), falling back to video/media URLs only when absent.
        /// </summary>
        public static string ResolveAuthorizedHeaderOrigin(
            string headerScopeOrigin,
            string primaryVideoUrl,
            string fallbackMediaUrl = "")
        {
            if (IsHttpOrHttpsUrl(headerScopeOrigin)) return headerScopeOrigin.Trim();
            if (IsHttpOrHttpsUrl(primaryVideoUrl)) return primaryVideoUrl.Trim();
            if (IsHttpOrHttpsUrl(fallbackMediaUrl)) return fallbackMediaUrl.Trim();
            return "";
        }

        static bool IsHttpOrHttpsUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            string trimmed = url.Trim();
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri)) return false;
            return uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps;
        }

        /// <summary>
        /// Returns whether an HTTP header may be attached to a subtitle request.
        /// Sensitive auth headers (Authorization, Cookie, X-Emby-Token, etc.) are only allowed
        /// when the subtitle URL shares the exact HTTP(S) origin (scheme, host, port) of the active media URL.
        /// </summary>
        public static bool ShouldAttachSubtitleHeader(string subtitleUrl, string activeMediaUrl, string headerName)
        {
            if (string.IsNullOrWhiteSpace(headerName)) return false;
            if (!IsSensitiveSubtitleAuthHeader(headerName)) return true;
            return IsSameHttpOrigin(subtitleUrl, activeMediaUrl);
        }

        public static bool IsSensitiveSubtitleAuthHeader(string headerName)
        {
            if (string.IsNullOrWhiteSpace(headerName)) return false;
            string trimmed = headerName.Trim();
            return trimmed.Equals("Authorization", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("Cookie", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("X-Access-Token", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("X-Emby-Token", StringComparison.OrdinalIgnoreCase)
                || trimmed.Equals("X-MediaBrowser-Token", StringComparison.OrdinalIgnoreCase);
        }

        public static bool IsSameHttpOrigin(string urlA, string urlB)
        {
            if (string.IsNullOrWhiteSpace(urlA) || string.IsNullOrWhiteSpace(urlB)) return false;
            if (!Uri.TryCreate(urlA.Trim(), UriKind.Absolute, out var a) ||
                !Uri.TryCreate(urlB.Trim(), UriKind.Absolute, out var b))
                return false;
            if ((a.Scheme != Uri.UriSchemeHttp && a.Scheme != Uri.UriSchemeHttps) ||
                (b.Scheme != Uri.UriSchemeHttp && b.Scheme != Uri.UriSchemeHttps))
                return false;
            return string.Equals(a.Scheme, b.Scheme, StringComparison.OrdinalIgnoreCase)
                && string.Equals(a.Host, b.Host, StringComparison.OrdinalIgnoreCase)
                && a.Port == b.Port;
        }

        /// <summary>
        /// Splits a vertical pixel budget between primary and secondary subtitle boxes in dual-line mode
        /// so combined content + gap never exceeds <paramref name="maxContentHeight"/>.
        /// </summary>
        public static void ComputeDualVerticalBudget(
            float primaryPreferredH,
            float secondaryPreferredH,
            float maxContentHeight,
            float lineGap,
            out float primaryBoxH,
            out float secondaryBoxH)
        {
            float safeMax = float.IsFinite(maxContentHeight) && maxContentHeight > 16f ? maxContentHeight : 200f;
            float safeGap = float.IsFinite(lineGap) && lineGap >= 0f ? Math.Min(lineGap, safeMax * 0.25f) : 0f;
            float pPref = float.IsFinite(primaryPreferredH) && primaryPreferredH > 1f ? primaryPreferredH : 1f;
            float sPref = float.IsFinite(secondaryPreferredH) && secondaryPreferredH > 1f ? secondaryPreferredH : 1f;

            float avail = Math.Max(2f, safeMax - safeGap);
            if (pPref + sPref <= avail)
            {
                primaryBoxH = pPref;
                secondaryBoxH = sPref;
                return;
            }

            float pShare = Math.Min(pPref, avail * 0.56f);
            float sShare = Math.Min(sPref, Math.Max(1f, avail - pShare));
            float leftover = avail - (pShare + sShare);
            if (leftover > 0.5f)
            {
                if (pShare < pPref)
                {
                    float addP = Math.Min(leftover, pPref - pShare);
                    pShare += addP;
                    leftover -= addP;
                }
                if (leftover > 0.5f && sShare < sPref)
                {
                    sShare += Math.Min(leftover, sPref - sShare);
                }
            }
            primaryBoxH = pShare;
            secondaryBoxH = sShare;
        }

        public static string FormatOffsetLabel(int offsetMs)
        {
            int clamped = ClampOffsetMs(offsetMs);
            if (clamped == 0) return "0.0s";
            string sign = clamped > 0 ? "+" : "-";
            int absMs = Math.Abs(clamped);
            double sec = absMs / 1000.0;
            string fmt = (absMs % 100 == 0) ? "0.0" : "0.00";
            return sign + sec.ToString(fmt, CultureInfo.InvariantCulture) + "s";
        }

        public static string NormalizeTrackKey(string trackKey)
        {
            return string.IsNullOrWhiteSpace(trackKey) ? "" : trackKey.Trim();
        }

        public static string BuildBilibiliTrackKey(string id, string language, int index)
        {
            string normId = NormalizeTrackKey(id);
            if (normId.Length > 0) return "bili:" + normId;
            string normLang = NormalizeTrackKey(language).ToLowerInvariant();
            if (normLang.Length > 0) return "bili:" + normLang + ":" + Math.Max(0, index).ToString(CultureInfo.InvariantCulture);
            return "bili:" + Math.Max(0, index).ToString(CultureInfo.InvariantCulture);
        }

        public static string BuildExternalTrackKey(string uri, string label, string language, int index)
        {
            string normLabel = NormalizeTrackKey(label);
            if (normLabel.Length > 0) return "ext:" + normLabel.ToLowerInvariant();
            string normUri = NormalizeTrackKey(uri);
            if (normUri.Length > 0)
            {
                int q = normUri.IndexOf('?');
                string clean = q >= 0 ? normUri.Substring(0, q) : normUri;
                int slash = Math.Max(clean.LastIndexOf('/'), clean.LastIndexOf('\\'));
                string tail = slash >= 0 && slash < clean.Length - 1 ? clean.Substring(slash + 1) : clean;
                if (tail.Length > 0) return "ext:" + tail.ToLowerInvariant();
            }
            string normLang = NormalizeTrackKey(language).ToLowerInvariant();
            if (normLang.Length > 0) return "ext:" + normLang + ":" + Math.Max(0, index).ToString(CultureInfo.InvariantCulture);
            return "ext:" + Math.Max(0, index).ToString(CultureInfo.InvariantCulture);
        }

        public static bool IsSupportedTextSubtitle(string uriOrName, string mimeType = "")
        {
            string mime = NormalizeTrackKey(mimeType).ToLowerInvariant();
            if (mime == "application/x-subrip" || mime == "text/srt" || mime == "text/x-srt" ||
                mime == "text/vtt" || mime == "text/x-ssa" || mime == "text/x-ass")
                return true;

            string raw = NormalizeTrackKey(uriOrName);
            if (raw.Length == 0) return false;
            int q = raw.IndexOf('?');
            if (q >= 0) raw = raw.Substring(0, q);
            int frag = raw.IndexOf('#');
            if (frag >= 0) raw = raw.Substring(0, frag);
            int dot = raw.LastIndexOf('.');
            if (dot < 0 || dot >= raw.Length - 1) return false;
            string ext = raw.Substring(dot).ToLowerInvariant();
            return ext == ".srt" || ext == ".vtt" || ext == ".ass" || ext == ".ssa";
        }

        public static bool CanSelectAsSecondary(string primaryTrackKey, string candidateTrackKey, bool allowDuplicate = false)
        {
            string candidate = NormalizeTrackKey(candidateTrackKey);
            if (candidate.Length == 0) return true; // Off is always valid.
            if (allowDuplicate) return true;
            string primary = NormalizeTrackKey(primaryTrackKey);
            if (primary.Length == 0) return true;
            return !string.Equals(primary, candidate, StringComparison.OrdinalIgnoreCase);
        }

        public static DualSubtitleSelectionResult ResolveSelection(
            string primaryTrackKey,
            string secondaryTrackKey,
            bool allowDuplicate = false)
        {
            string primary = NormalizeTrackKey(primaryTrackKey);
            string secondary = NormalizeTrackKey(secondaryTrackKey);
            if (secondary.Length == 0)
            {
                return new DualSubtitleSelectionResult
                {
                    PrimaryTrackKey = primary,
                    SecondaryTrackKey = ""
                };
            }
            if (!allowDuplicate && primary.Length > 0 &&
                string.Equals(primary, secondary, StringComparison.OrdinalIgnoreCase))
            {
                return new DualSubtitleSelectionResult
                {
                    PrimaryTrackKey = primary,
                    SecondaryTrackKey = "",
                    SecondaryClearedDueToConflict = true
                };
            }
            return new DualSubtitleSelectionResult
            {
                PrimaryTrackKey = primary,
                SecondaryTrackKey = secondary
            };
        }

        public static DualSubtitleSelectionResult SelectPrimary(
            string currentPrimaryKey,
            string currentSecondaryKey,
            string newPrimaryKey,
            bool allowDuplicate = false)
        {
            return ResolveSelection(newPrimaryKey, currentSecondaryKey, allowDuplicate);
        }

        public static DualSubtitleSelectionResult SelectSecondary(
            string currentPrimaryKey,
            string currentSecondaryKey,
            string newSecondaryKey,
            bool allowDuplicate = false)
        {
            string primary = NormalizeTrackKey(currentPrimaryKey);
            string prevSecondary = NormalizeTrackKey(currentSecondaryKey);
            string nextSecondary = NormalizeTrackKey(newSecondaryKey);

            if (nextSecondary.Length == 0)
            {
                return new DualSubtitleSelectionResult
                {
                    PrimaryTrackKey = primary,
                    SecondaryTrackKey = ""
                };
            }

            if (!allowDuplicate && primary.Length > 0 &&
                string.Equals(primary, nextSecondary, StringComparison.OrdinalIgnoreCase))
            {
                bool prevStillValid = prevSecondary.Length > 0 &&
                    !string.Equals(primary, prevSecondary, StringComparison.OrdinalIgnoreCase);
                return new DualSubtitleSelectionResult
                {
                    PrimaryTrackKey = primary,
                    SecondaryTrackKey = prevStillValid ? prevSecondary : "",
                    RejectedDuplicate = true
                };
            }

            return new DualSubtitleSelectionResult
            {
                PrimaryTrackKey = primary,
                SecondaryTrackKey = nextSecondary
            };
        }

        /// <summary>
        /// Composes primary and optional secondary subtitle text into a two-slot frame.
        /// When <paramref name="hasSecondaryTrack"/> is false, preserves single-track output bit-for-bit.
        /// When active, deduplicates identical text and handles primary-only / secondary-only gaps cleanly.
        /// </summary>
        public static DualSubtitleComposedFrame Compose(
            string primaryText,
            string primaryTranslation,
            string secondaryText,
            bool hasSecondaryTrack)
        {
            if (!hasSecondaryTrack)
            {
                return new DualSubtitleComposedFrame
                {
                    PrimaryLine = primaryText ?? "",
                    SecondaryLine = primaryTranslation ?? "",
                    IsDualTrackMode = false,
                    WasDeduplicated = false
                };
            }

            string p = TrimBlock(primaryText);
            string pTrans = TrimBlock(primaryTranslation);
            string s = TrimBlock(secondaryText);

            if (s.Length == 0)
            {
                if (p.Length > 0 && pTrans.Length > 0 && AreEquivalentLines(p, pTrans))
                {
                    return new DualSubtitleComposedFrame
                    {
                        PrimaryLine = p,
                        SecondaryLine = "",
                        IsDualTrackMode = true,
                        WasDeduplicated = true
                    };
                }
                return new DualSubtitleComposedFrame
                {
                    PrimaryLine = p,
                    SecondaryLine = pTrans,
                    IsDualTrackMode = true,
                    WasDeduplicated = false,
                    SecondaryFromPrimaryFallback = pTrans.Length > 0
                };
            }

            if (p.Length == 0)
            {
                if (pTrans.Length > 0 && !AreEquivalentLines(pTrans, s))
                {
                    return new DualSubtitleComposedFrame
                    {
                        PrimaryLine = pTrans,
                        SecondaryLine = s,
                        IsDualTrackMode = true,
                        WasDeduplicated = false
                    };
                }
                return new DualSubtitleComposedFrame
                {
                    PrimaryLine = "",
                    SecondaryLine = s,
                    IsDualTrackMode = true,
                    WasDeduplicated = pTrans.Length > 0
                };
            }

            if (AreEquivalentLines(p, s))
            {
                return new DualSubtitleComposedFrame
                {
                    PrimaryLine = p,
                    SecondaryLine = "",
                    IsDualTrackMode = true,
                    WasDeduplicated = true
                };
            }

            return new DualSubtitleComposedFrame
            {
                PrimaryLine = p,
                SecondaryLine = s,
                IsDualTrackMode = true,
                WasDeduplicated = false
            };
        }

        public static void EvaluateActiveCues(
            IReadOnlyList<ParsedSubtitleCue> cues,
            long playbackMs,
            int offsetMs,
            List<ParsedSubtitleCue> results)
        {
            results.Clear();
            if (cues == null || cues.Count == 0) return;
            if (!TryComputeEffectiveQueryTimeMs(playbackMs, offsetMs, out long ptsMs)) return;
            for (int i = 0; i < cues.Count; i++)
            {
                var cue = cues[i];
                if (cue == null) continue;
                if (cue.StartMs <= ptsMs && cue.EndMs > ptsMs)
                    results.Add(cue);
            }
        }

        public static long[] BuildPrefixMaxEnd(IReadOnlyList<ParsedSubtitleCue> sortedCues)
        {
            if (sortedCues == null || sortedCues.Count == 0) return Array.Empty<long>();
            var prefix = new long[sortedCues.Count];
            long maxEnd = 0L;
            for (int i = 0; i < sortedCues.Count; i++)
            {
                long end = sortedCues[i] != null ? sortedCues[i].EndMs : 0L;
                if (end > maxEnd) maxEnd = end;
                prefix[i] = maxEnd;
            }
            return prefix;
        }

        /// <summary>
        /// Binary-search + prefixMaxEnd active cue lookup matching SubtitleTrack.GetActiveCues,
        /// returning active cues in ascending start order for half-open [StartMs, EndMs) intervals.
        /// </summary>
        public static void EvaluateActiveCuesIndexed(
            IReadOnlyList<ParsedSubtitleCue> sortedCues,
            long[] prefixMaxEnd,
            long playbackMs,
            int offsetMs,
            List<ParsedSubtitleCue> results)
        {
            results.Clear();
            if (sortedCues == null || sortedCues.Count == 0) return;
            if (!TryComputeEffectiveQueryTimeMs(playbackMs, offsetMs, out long ptsMs)) return;
            int count = sortedCues.Count;
            long[] prefix = (prefixMaxEnd != null && prefixMaxEnd.Length == count)
                ? prefixMaxEnd
                : BuildPrefixMaxEnd(sortedCues);

            int lo = 0, hi = count;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (sortedCues[mid].StartMs <= ptsMs) lo = mid + 1;
                else hi = mid;
            }
            for (int i = lo - 1; i >= 0 && prefix[i] > ptsMs; i--)
            {
                if (sortedCues[i].EndMs > ptsMs) results.Add(sortedCues[i]);
            }
            results.Reverse();
        }

        public static string JoinCueText(IReadOnlyList<ParsedSubtitleCue> cues, bool useTranslation = false)
        {
            if (cues == null || cues.Count == 0) return "";
            var sb = new StringBuilder();
            for (int i = 0; i < cues.Count; i++)
            {
                var cue = cues[i];
                if (cue == null) continue;
                string piece = useTranslation ? cue.Translation : cue.Text;
                if (string.IsNullOrEmpty(piece)) continue;
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(piece);
            }
            return sb.ToString();
        }

        static string TrimBlock(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return "";
            return text.Trim();
        }

        static bool AreEquivalentLines(string a, string b)
        {
            if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;
            return string.Equals(NormalizeForDedup(a), NormalizeForDedup(b), StringComparison.OrdinalIgnoreCase);
        }

        static string NormalizeForDedup(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            bool prevSpace = false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsWhiteSpace(c))
                {
                    if (sb.Length > 0 && !prevSpace)
                    {
                        sb.Append(' ');
                        prevSpace = true;
                    }
                }
                else
                {
                    sb.Append(c);
                    prevSpace = false;
                }
            }
            int len = sb.Length;
            while (len > 0 && sb[len - 1] == ' ') len--;
            return len == sb.Length ? sb.ToString() : sb.ToString(0, len);
        }

        // ==================== SRT / WebVTT / ASS(SSA) Parser ====================

        public static SubtitleTextFormat DetectFormat(string content, string formatHint = "")
        {
            string hint = NormalizeTrackKey(formatHint).ToLowerInvariant();
            if (hint.EndsWith(".vtt", StringComparison.Ordinal) || hint == "vtt" || hint == "text/vtt")
                return SubtitleTextFormat.Vtt;
            if (hint.EndsWith(".ass", StringComparison.Ordinal) || hint.EndsWith(".ssa", StringComparison.Ordinal) ||
                hint == "ass" || hint == "ssa" || hint == "text/x-ssa" || hint == "text/x-ass")
                return SubtitleTextFormat.Ass;
            if (hint.EndsWith(".srt", StringComparison.Ordinal) || hint == "srt" ||
                hint == "application/x-subrip" || hint == "text/srt")
                return SubtitleTextFormat.Srt;

            if (string.IsNullOrWhiteSpace(content)) return SubtitleTextFormat.Auto;
            string sample = StripBom(content).TrimStart();
            if (sample.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase))
                return SubtitleTextFormat.Vtt;
            if (sample.IndexOf("[Script Info]", StringComparison.OrdinalIgnoreCase) >= 0 ||
                (sample.IndexOf("[Events]", StringComparison.OrdinalIgnoreCase) >= 0 &&
                 sample.IndexOf("Dialogue:", StringComparison.OrdinalIgnoreCase) >= 0))
                return SubtitleTextFormat.Ass;
            if (sample.IndexOf("-->", StringComparison.Ordinal) >= 0)
                return SubtitleTextFormat.Srt;
            return SubtitleTextFormat.Auto;
        }

        public static List<ParsedSubtitleCue> ParseTextCues(string content, string formatHint = "")
        {
            var cues = new List<ParsedSubtitleCue>();
            if (string.IsNullOrWhiteSpace(content)) return cues;

            string normalized = NormalizeLineEndings(StripBom(content));
            var fmt = DetectFormat(normalized, formatHint);

            // Allow content signature to override a wrong/generic hint when unmistakable.
            string trimmedStart = normalized.TrimStart();
            if (fmt == SubtitleTextFormat.Srt && trimmedStart.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase))
                fmt = SubtitleTextFormat.Vtt;
            else if (fmt != SubtitleTextFormat.Ass &&
                     trimmedStart.IndexOf("[Events]", StringComparison.OrdinalIgnoreCase) >= 0 &&
                     trimmedStart.IndexOf("Dialogue:", StringComparison.OrdinalIgnoreCase) >= 0)
                fmt = SubtitleTextFormat.Ass;

            switch (fmt)
            {
                case SubtitleTextFormat.Vtt:
                    ParseSrtOrVtt(normalized, isVtt: true, cues);
                    break;
                case SubtitleTextFormat.Ass:
                    ParseAss(normalized, cues);
                    break;
                case SubtitleTextFormat.Srt:
                    ParseSrtOrVtt(normalized, isVtt: false, cues);
                    break;
                default:
                    if (normalized.IndexOf("-->", StringComparison.Ordinal) >= 0)
                        ParseSrtOrVtt(normalized, isVtt: false, cues);
                    break;
            }

            cues.Sort((a, b) =>
            {
                int cmp = a.StartMs.CompareTo(b.StartMs);
                return cmp != 0 ? cmp : a.EndMs.CompareTo(b.EndMs);
            });
            for (int i = 0; i < cues.Count; i++)
                cues[i].Ordinal = i + 1;
            return cues;
        }

        static string StripBom(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s[0] == '\uFEFF' ? s.Substring(1) : s;
        }

        static string NormalizeLineEndings(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            if (s.IndexOf('\r') < 0) return s;
            return s.Replace("\r\n", "\n").Replace('\r', '\n');
        }

        static void ParseSrtOrVtt(string text, bool isVtt, List<ParsedSubtitleCue> output)
        {
            string[] lines = text.Split('\n');
            int i = 0;
            int n = lines.Length;

            if (isVtt)
            {
                while (i < n && string.IsNullOrWhiteSpace(lines[i])) i++;
                if (i < n && lines[i].TrimStart().StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase))
                {
                    i++;
                    // Skip header metadata lines until first blank line.
                    while (i < n && !string.IsNullOrWhiteSpace(lines[i])) i++;
                }
            }

            int seq = 0;
            var body = new StringBuilder();

            while (i < n)
            {
                while (i < n && string.IsNullOrWhiteSpace(lines[i])) i++;
                if (i >= n) break;

                string firstLine = lines[i].Trim();
                if (isVtt && (firstLine.StartsWith("NOTE", StringComparison.OrdinalIgnoreCase) &&
                              (firstLine.Length == 4 || char.IsWhiteSpace(firstLine[4])) ||
                              string.Equals(firstLine, "STYLE", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(firstLine, "REGION", StringComparison.OrdinalIgnoreCase)))
                {
                    i++;
                    while (i < n && !string.IsNullOrWhiteSpace(lines[i])) i++;
                    continue;
                }

                string cueId = "";
                string timingLine = lines[i];
                if (timingLine.IndexOf("-->", StringComparison.Ordinal) < 0)
                {
                    if (i + 1 < n && lines[i + 1].IndexOf("-->", StringComparison.Ordinal) >= 0)
                    {
                        cueId = firstLine;
                        i++;
                        timingLine = lines[i];
                    }
                    else
                    {
                        // Malformed block without timing line: skip until blank line.
                        i++;
                        while (i < n && !string.IsNullOrWhiteSpace(lines[i])) i++;
                        continue;
                    }
                }

                i++;
                if (!TryParseTimingRange(timingLine, out long startMs, out long endMs))
                {
                    while (i < n && !string.IsNullOrWhiteSpace(lines[i])) i++;
                    continue;
                }

                body.Clear();
                while (i < n && !string.IsNullOrWhiteSpace(lines[i]))
                {
                    // Guard against adjacent SRT blocks missing a blank separator line.
                    if (lines[i].IndexOf("-->", StringComparison.Ordinal) >= 0 &&
                        TryParseTimingRange(lines[i], out _, out _))
                        break;
                    if (i + 1 < n && IsAllAsciiDigits(lines[i].Trim()) &&
                        lines[i + 1].IndexOf("-->", StringComparison.Ordinal) >= 0 &&
                        TryParseTimingRange(lines[i + 1], out _, out _))
                        break;

                    if (body.Length > 0) body.Append('\n');
                    body.Append(lines[i]);
                    i++;
                }

                if (endMs <= startMs) continue;
                string cleaned = CleanSrtVttText(body.ToString());
                if (cleaned.Length == 0) continue;

                seq++;
                output.Add(new ParsedSubtitleCue
                {
                    Id = cueId.Length > 0 ? cueId : seq.ToString(CultureInfo.InvariantCulture),
                    StartMs = startMs,
                    EndMs = endMs,
                    Text = cleaned,
                    Translation = ""
                });
            }
        }

        static bool TryParseTimingRange(string line, out long startMs, out long endMs)
        {
            startMs = 0L;
            endMs = 0L;
            if (string.IsNullOrWhiteSpace(line)) return false;
            int arrow = line.IndexOf("-->", StringComparison.Ordinal);
            if (arrow < 0) return false;

            string left = line.Substring(0, arrow).Trim();
            string rightFull = line.Substring(arrow + 3).Trim();
            // Strip trailing cue settings (VTT "align:start line:90%" or SRT "X1:40").
            string right = ExtractFirstToken(rightFull);

            return TryParseTimestampMs(left, out startMs) && TryParseTimestampMs(right, out endMs);
        }

        static string ExtractFirstToken(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            int end = 0;
            while (end < s.Length && !char.IsWhiteSpace(s[end])) end++;
            return s.Substring(0, end);
        }

        static bool IsAllAsciiDigits(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < s.Length; i++)
            {
                if (s[i] < '0' || s[i] > '9') return false;
            }
            return true;
        }

        public static bool TryParseTimestampMs(string token, out long ms)
        {
            ms = 0L;
            if (string.IsNullOrWhiteSpace(token)) return false;
            string s = token.Trim();
            string[] parts = s.Split(':');
            if (parts.Length != 2 && parts.Length != 3) return false;

            int hours = 0;
            int minutes;
            string secPart;
            if (parts.Length == 3)
            {
                if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out hours)) return false;
                if (!int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out minutes)) return false;
                secPart = parts[2];
            }
            else
            {
                if (!int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out minutes)) return false;
                secPart = parts[1];
            }
            if (minutes < 0 || minutes > 59 || hours < 0) return false;

            int sep = secPart.IndexOfAny(new[] { ',', '.' });
            int seconds;
            int millis = 0;
            if (sep < 0)
            {
                if (!int.TryParse(secPart, NumberStyles.None, CultureInfo.InvariantCulture, out seconds)) return false;
            }
            else
            {
                string whole = secPart.Substring(0, sep);
                string frac = secPart.Substring(sep + 1);
                if (!int.TryParse(whole, NumberStyles.None, CultureInfo.InvariantCulture, out seconds)) return false;
                if (frac.Length > 0)
                {
                    if (!ParseFractionalMillis(frac, out millis)) return false;
                }
            }
            if (seconds < 0 || seconds > 59) return false;

            ms = ((long)hours * 3600L + (long)minutes * 60L + seconds) * 1000L + millis;
            return true;
        }

        static bool ParseFractionalMillis(string frac, out int millis)
        {
            millis = 0;
            int digits = 0;
            int value = 0;
            for (int i = 0; i < frac.Length; i++)
            {
                char c = frac[i];
                if (c < '0' || c > '9') return false;
                if (digits < 3)
                {
                    value = value * 10 + (c - '0');
                    digits++;
                }
            }
            if (digits == 0) return false;
            if (digits == 1) value *= 100;
            else if (digits == 2) value *= 10;
            millis = value;
            return true;
        }

        static string CleanSrtVttText(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            var sb = new StringBuilder(raw.Length);
            int cachedCloseAngle = -2;
            int cachedCloseBrace = -2;
            int i = 0;
            while (i < raw.Length)
            {
                if (cachedCloseAngle == -1 && cachedCloseBrace == -1)
                {
                    sb.Append(raw, i, raw.Length - i);
                    break;
                }
                char c = raw[i];
                if (c == '<' && cachedCloseAngle != -1)
                {
                    if (cachedCloseAngle == -2 || cachedCloseAngle <= i)
                        cachedCloseAngle = raw.IndexOf('>', i + 1);
                    if (cachedCloseAngle > i && LooksLikeMarkupTag(raw, i + 1, cachedCloseAngle))
                    {
                        i = cachedCloseAngle + 1;
                        continue;
                    }
                }
                else if (c == '{' && cachedCloseBrace != -1 && i + 1 < raw.Length && raw[i + 1] == '\\')
                {
                    if (cachedCloseBrace == -2 || cachedCloseBrace <= i + 1)
                        cachedCloseBrace = raw.IndexOf('}', i + 2);
                    if (cachedCloseBrace > i)
                    {
                        i = cachedCloseBrace + 1;
                        continue;
                    }
                }
                sb.Append(c);
                i++;
            }

            string decoded = DecodeBasicEntities(sb.ToString());
            return NormalizeMultilineCue(decoded);
        }

        static bool LooksLikeMarkupTag(string s, int start, int end)
        {
            if (start >= end) return false;
            char first = s[start];
            if (first == '/')
            {
                return start + 1 < end && char.IsLetter(s[start + 1]);
            }
            if (char.IsLetter(first)) return true;
            // VTT inline timestamp tag e.g. <00:01:02.345>
            if (char.IsDigit(first) && s.IndexOf(':', start, end - start) > start) return true;
            return false;
        }

        static string DecodeBasicEntities(string s)
        {
            if (s.IndexOf('&') < 0) return s;
            return s.Replace("&nbsp;", " ")
                    .Replace("&amp;", "&")
                    .Replace("&lt;", "<")
                    .Replace("&gt;", ">")
                    .Replace("&quot;", "\"")
                    .Replace("&#39;", "'")
                    .Replace("&apos;", "'");
        }

        static void ParseAss(string text, List<ParsedSubtitleCue> output)
        {
            string[] lines = text.Split('\n');
            bool inEvents = false;
            int startCol = 1;
            int endCol = 2;
            int textCol = 9;
            int seq = 0;

            for (int i = 0; i < lines.Length; i++)
            {
                string line = lines[i].Trim();
                if (line.Length == 0 || line[0] == ';') continue;

                if (line[0] == '[' && line[line.Length - 1] == ']')
                {
                    inEvents = string.Equals(line, "[Events]", StringComparison.OrdinalIgnoreCase);
                    continue;
                }

                if (!inEvents) continue;

                if (line.StartsWith("Format:", StringComparison.OrdinalIgnoreCase))
                {
                    string[] cols = line.Substring(7).Split(',');
                    int foundStart = -1, foundEnd = -1, foundText = -1;
                    for (int c = 0; c < cols.Length; c++)
                    {
                        string name = cols[c].Trim();
                        if (string.Equals(name, "Start", StringComparison.OrdinalIgnoreCase)) foundStart = c;
                        else if (string.Equals(name, "End", StringComparison.OrdinalIgnoreCase)) foundEnd = c;
                        else if (string.Equals(name, "Text", StringComparison.OrdinalIgnoreCase)) foundText = c;
                    }
                    if (foundStart >= 0) startCol = foundStart;
                    if (foundEnd >= 0) endCol = foundEnd;
                    if (foundText >= 0) textCol = foundText;
                    continue;
                }

                if (!line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase))
                    continue;

                string payload = line.Substring(9).TrimStart();
                int requiredSplits = Math.Max(textCol, Math.Max(startCol, endCol));
                string[] fields = SplitUpTo(payload, ',', requiredSplits + 1);
                if (fields.Length <= requiredSplits) continue;

                if (!TryParseTimestampMs(fields[startCol].Trim(), out long startMs) ||
                    !TryParseTimestampMs(fields[endCol].Trim(), out long endMs))
                    continue;
                if (endMs <= startMs) continue;

                string cleaned = CleanAssText(fields[textCol]);
                if (cleaned.Length == 0) continue;

                seq++;
                output.Add(new ParsedSubtitleCue
                {
                    Id = "ass:" + seq.ToString(CultureInfo.InvariantCulture),
                    StartMs = startMs,
                    EndMs = endMs,
                    Text = cleaned,
                    Translation = ""
                });
            }
        }

        static string[] SplitUpTo(string input, char sep, int maxParts)
        {
            if (maxParts <= 1) return new[] { input };
            var parts = new List<string>(maxParts);
            int start = 0;
            for (int p = 0; p < maxParts - 1; p++)
            {
                int idx = input.IndexOf(sep, start);
                if (idx < 0) break;
                parts.Add(input.Substring(start, idx - start));
                start = idx + 1;
            }
            parts.Add(input.Substring(start));
            return parts.ToArray();
        }

        static string CleanAssText(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            var sb = new StringBuilder(raw.Length);
            int drawingLevel = 0;
            bool noMoreCloseBrace = false;
            int i = 0;

            while (i < raw.Length)
            {
                char c = raw[i];
                if (c == '{' && !noMoreCloseBrace)
                {
                    int close = raw.IndexOf('}', i + 1);
                    if (close < 0)
                    {
                        noMoreCloseBrace = true;
                    }
                    else
                    {
                        UpdateAssDrawingLevel(raw, i + 1, close, ref drawingLevel);
                        i = close + 1;
                        continue;
                    }
                }
                if (drawingLevel > 0)
                {
                    i++;
                    continue;
                }
                if (c == '\\' && i + 1 < raw.Length)
                {
                    char next = raw[i + 1];
                    if (next == 'N' || next == 'n')
                    {
                        sb.Append('\n');
                        i += 2;
                        continue;
                    }
                    if (next == 'h')
                    {
                        sb.Append(' ');
                        i += 2;
                        continue;
                    }
                }
                sb.Append(c);
                i++;
            }

            return NormalizeMultilineCue(sb.ToString());
        }

        static void UpdateAssDrawingLevel(string s, int start, int end, ref int drawingLevel)
        {
            for (int k = start; k < end - 1; k++)
            {
                if (s[k] == '\\' && (s[k + 1] == 'p' || s[k + 1] == 'P'))
                {
                    int digitIdx = k + 2;
                    if (digitIdx < end && s[digitIdx] >= '0' && s[digitIdx] <= '9')
                    {
                        // Ensure it's \p0 / \p1 (not \pbo or \pos).
                        drawingLevel = s[digitIdx] - '0';
                    }
                }
            }
        }

        static string NormalizeMultilineCue(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string[] lines = raw.Split('\n');
            var sb = new StringBuilder(raw.Length);
            for (int i = 0; i < lines.Length; i++)
            {
                string trimmed = lines[i].Trim();
                if (trimmed.Length == 0) continue;
                if (sb.Length > 0) sb.Append('\n');
                sb.Append(trimmed);
            }
            return sb.ToString();
        }
    }
}
