using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;

namespace ABPlayer
{
    /// <summary>
    /// Extensible per-video memory record covering Phase 1 playback controls and
    /// Wave 1B display/subtitle/chroma settings.
    /// </summary>
    public sealed class PerVideoSettingsRecord
    {
        public int? StereoModeOverride;
        public bool? StereoEyesSwapped;
        public float? Vr180VerticalOffset;
        public float? DepthStrength;
        public int? SubtitleOffsetMs;
        public int? SecondarySubtitleOffsetMs;
        public int? ChromaKeyMode;
        public List<TimestampBookmark> Bookmarks = new List<TimestampBookmark>();
        public long? AbLoopStartMs;
        public long? AbLoopEndMs;
        public float? PlaybackSpeed;
        public long LastUpdatedUnixMs;

        public bool IsEmpty()
        {
            return !StereoModeOverride.HasValue &&
                   !StereoEyesSwapped.HasValue &&
                   !Vr180VerticalOffset.HasValue &&
                   !DepthStrength.HasValue &&
                   !SubtitleOffsetMs.HasValue &&
                   !SecondarySubtitleOffsetMs.HasValue &&
                   !ChromaKeyMode.HasValue &&
                   (Bookmarks == null || Bookmarks.Count == 0) &&
                   !AbLoopStartMs.HasValue &&
                   !AbLoopEndMs.HasValue &&
                   !PlaybackSpeed.HasValue;
        }

        public PerVideoSettingsRecord Clone()
        {
            var copy = new PerVideoSettingsRecord
            {
                StereoModeOverride = StereoModeOverride,
                StereoEyesSwapped = StereoEyesSwapped,
                Vr180VerticalOffset = Vr180VerticalOffset,
                DepthStrength = DepthStrength,
                SubtitleOffsetMs = SubtitleOffsetMs,
                SecondarySubtitleOffsetMs = SecondarySubtitleOffsetMs,
                ChromaKeyMode = ChromaKeyMode,
                AbLoopStartMs = AbLoopStartMs,
                AbLoopEndMs = AbLoopEndMs,
                PlaybackSpeed = PlaybackSpeed,
                LastUpdatedUnixMs = LastUpdatedUnixMs
            };
            if (Bookmarks != null && Bookmarks.Count > 0)
            {
                copy.Bookmarks = new List<TimestampBookmark>(Bookmarks.Count);
                for (int i = 0; i < Bookmarks.Count; i++)
                {
                    if (Bookmarks[i] != null)
                        copy.Bookmarks.Add(Bookmarks[i].Clone());
                }
            }
            return copy;
        }
    }

    public sealed class PerVideoSettingsDocument
    {
        public int Version = PerVideoSettingsRules.CurrentSchemaVersion;
        public Dictionary<string, PerVideoSettingsRecord> Videos = new Dictionary<string, PerVideoSettingsRecord>(StringComparer.Ordinal);
        public Dictionary<string, SkipIntroOutroConfig> SeriesSkip = new Dictionary<string, SkipIntroOutroConfig>(StringComparer.Ordinal);
    }

    /// <summary>
    /// Pure rules for bounded LRU per-video settings and folder/series skip-intro/outro
    /// persistence, media-key hashing (never stores raw URLs or secrets), and
    /// dependency-free RFC-8259 JSON round-trip serialization (.NET Standard 2.1 safe).
    /// </summary>
    public static class PerVideoSettingsRules
    {
        public const int CurrentSchemaVersion = 1;
        public const int DefaultMaxVideoEntries = 500;
        public const int DefaultMaxSeriesEntries = 200;

        public static string NormalizeMediaKey(string rawKey)
        {
            string trimmed = (rawKey ?? "").Trim();
            if (trimmed.Length == 0) return "";
            if (IsHashedMediaKey(trimmed)) return trimmed;

            string canonical = StripUrlSecrets(trimmed).ToLowerInvariant();
            return "m:" + FolderSeriesKeyRules.HashHex24(canonical);
        }

        public static bool AdoptEmbyPage(PerVideoSettingsDocument doc, string episodeKey, int page)
        {
            if (doc?.Videos == null || page <= 1 || string.IsNullOrEmpty(episodeKey) ||
                !episodeKey.StartsWith("emby|emby:", StringComparison.Ordinal)) return false;
            string current = NormalizeMediaKey(episodeKey);
            string old = NormalizeMediaKey(episodeKey + ":p:" + page);
            if (doc.Videos.ContainsKey(current) || !doc.Videos.TryGetValue(old, out var record)) return false;
            doc.Videos[current] = record;
            doc.Videos.Remove(old);
            return true;
        }

        public static string NormalizeSeriesKey(string rawSeriesKey)
        {
            string trimmed = (rawSeriesKey ?? "").Trim();
            if (trimmed.Length == 0) return "";

            if (trimmed.StartsWith("emby-series:", StringComparison.Ordinal) ||
                trimmed.StartsWith("bili-season:", StringComparison.Ordinal) ||
                trimmed.StartsWith("bili-video:", StringComparison.Ordinal) ||
                trimmed.StartsWith("avm-movie:", StringComparison.Ordinal) ||
                trimmed.StartsWith("pc-file:", StringComparison.Ordinal) ||
                trimmed.StartsWith("folder:", StringComparison.Ordinal) ||
                trimmed.StartsWith("group:", StringComparison.Ordinal) ||
                trimmed.StartsWith("series:", StringComparison.Ordinal))
            {
                if (trimmed.IndexOf("http://", StringComparison.OrdinalIgnoreCase) < 0 &&
                    trimmed.IndexOf("https://", StringComparison.OrdinalIgnoreCase) < 0 &&
                    trimmed.IndexOf('?') < 0 &&
                    trimmed.Length <= 128)
                {
                    return trimmed.ToLowerInvariant();
                }
            }

            string canonical = StripUrlSecrets(trimmed).ToLowerInvariant();
            return "series:" + FolderSeriesKeyRules.HashHex24(canonical);
        }

        public static void SanitizeRecord(PerVideoSettingsRecord record)
        {
            if (record == null) return;
            if (record.Vr180VerticalOffset.HasValue && (float.IsNaN(record.Vr180VerticalOffset.Value) || float.IsInfinity(record.Vr180VerticalOffset.Value)))
                record.Vr180VerticalOffset = null;
            if (record.DepthStrength.HasValue && (float.IsNaN(record.DepthStrength.Value) || float.IsInfinity(record.DepthStrength.Value)))
                record.DepthStrength = null;
            if (record.PlaybackSpeed.HasValue)
            {
                float sp = HoldSpeedStateMachine.ClampPlaybackSpeed(record.PlaybackSpeed.Value);
                record.PlaybackSpeed = Math.Abs(sp - 1.0f) < 0.005f ? (float?)null : sp;
            }
            if (record.AbLoopStartMs.HasValue && record.AbLoopStartMs.Value < 0L)
                record.AbLoopStartMs = 0L;
            if (record.AbLoopEndMs.HasValue && record.AbLoopEndMs.Value < 0L)
                record.AbLoopEndMs = 0L;
            if (record.AbLoopStartMs.HasValue && record.AbLoopEndMs.HasValue)
            {
                long a = record.AbLoopStartMs.Value;
                long b = record.AbLoopEndMs.Value;
                if (b < a)
                {
                    long tmp = a;
                    a = b;
                    b = tmp;
                }
                if (b - a < AbLoopStateMachine.MinSpanMs)
                {
                    record.AbLoopStartMs = null;
                    record.AbLoopEndMs = null;
                }
                else
                {
                    record.AbLoopStartMs = a;
                    record.AbLoopEndMs = b;
                }
            }
            else
            {
                // Persist only complete A-B pairs.
                record.AbLoopStartMs = null;
                record.AbLoopEndMs = null;
            }
            record.Bookmarks = TimestampBookmarkRules.Normalize(record.Bookmarks, 0L);
        }

        public static bool TryGetVideo(
            PerVideoSettingsDocument doc,
            string rawMediaKey,
            out PerVideoSettingsRecord record,
            long nowUnixMs = 0L,
            bool touchLru = false)
        {
            record = null;
            if (doc == null || doc.Videos == null) return false;
            string key = NormalizeMediaKey(rawMediaKey);
            if (key.Length == 0) return false;
            if (!doc.Videos.TryGetValue(key, out PerVideoSettingsRecord found) || found == null)
                return false;
            if (touchLru && nowUnixMs > 0L)
                found.LastUpdatedUnixMs = nowUnixMs;
            record = found.Clone();
            return true;
        }

        public static bool UpsertVideo(
            PerVideoSettingsDocument doc,
            string rawMediaKey,
            Action<PerVideoSettingsRecord> mutator,
            long nowUnixMs,
            int maxEntries = DefaultMaxVideoEntries)
        {
            if (doc == null || mutator == null) return false;
            if (doc.Videos == null)
                doc.Videos = new Dictionary<string, PerVideoSettingsRecord>(StringComparer.Ordinal);
            string key = NormalizeMediaKey(rawMediaKey);
            if (key.Length == 0) return false;

            PerVideoSettingsRecord record = doc.Videos.TryGetValue(key, out PerVideoSettingsRecord existing) && existing != null
                ? existing.Clone()
                : new PerVideoSettingsRecord();

            mutator(record);
            SanitizeRecord(record);

            if (record.IsEmpty())
            {
                return doc.Videos.Remove(key);
            }

            record.LastUpdatedUnixMs = nowUnixMs;
            doc.Videos[key] = record;
            EnforceVideoLruBound(doc, maxEntries);
            return true;
        }

        public static bool RemoveVideo(PerVideoSettingsDocument doc, string rawMediaKey)
        {
            if (doc == null || doc.Videos == null) return false;
            string key = NormalizeMediaKey(rawMediaKey);
            return key.Length > 0 && doc.Videos.Remove(key);
        }

        public static bool TryGetSeriesSkip(
            PerVideoSettingsDocument doc,
            string rawSeriesKey,
            out SkipIntroOutroConfig config,
            long nowUnixMs = 0L,
            bool touchLru = false)
        {
            config = null;
            if (doc == null || doc.SeriesSkip == null) return false;
            string key = NormalizeSeriesKey(rawSeriesKey);
            if (key.Length == 0) return false;
            if (!doc.SeriesSkip.TryGetValue(key, out SkipIntroOutroConfig found) || found == null)
                return false;
            if (touchLru && nowUnixMs > 0L)
                found.UpdatedAtUnixMs = nowUnixMs;
            config = found.Clone();
            return true;
        }

        public static bool UpsertSeriesSkip(
            PerVideoSettingsDocument doc,
            string rawSeriesKey,
            int introSeconds,
            int outroSeconds,
            long nowUnixMs,
            int maxEntries = DefaultMaxSeriesEntries)
        {
            if (doc == null) return false;
            if (doc.SeriesSkip == null)
                doc.SeriesSkip = new Dictionary<string, SkipIntroOutroConfig>(StringComparer.Ordinal);
            string key = NormalizeSeriesKey(rawSeriesKey);
            if (key.Length == 0) return false;

            int intro = SkipIntroOutroRules.ClampSeconds(introSeconds);
            int outro = SkipIntroOutroRules.ClampSeconds(outroSeconds);
            if (intro <= 0 && outro <= 0)
                return doc.SeriesSkip.Remove(key);

            doc.SeriesSkip[key] = new SkipIntroOutroConfig(intro, outro, nowUnixMs);
            EnforceSeriesLruBound(doc, maxEntries);
            return true;
        }

        public static bool UpdateSeriesSkip(
            PerVideoSettingsDocument doc,
            string rawSeriesKey,
            Func<SkipIntroOutroConfig, SkipIntroOutroConfig> mutator,
            long nowUnixMs,
            int maxEntries = DefaultMaxSeriesEntries)
        {
            if (doc == null || mutator == null) return false;
            if (doc.SeriesSkip == null)
                doc.SeriesSkip = new Dictionary<string, SkipIntroOutroConfig>(StringComparer.Ordinal);
            string key = NormalizeSeriesKey(rawSeriesKey);
            if (key.Length == 0) return false;

            SkipIntroOutroConfig existing = doc.SeriesSkip.TryGetValue(key, out SkipIntroOutroConfig found) && found != null
                ? found.Clone()
                : new SkipIntroOutroConfig();
            SkipIntroOutroConfig updated = mutator(existing) ?? new SkipIntroOutroConfig();
            return UpsertSeriesSkip(doc, key, updated.IntroSeconds, updated.OutroSeconds, nowUnixMs, maxEntries);
        }

        public static bool RemoveSeriesSkip(PerVideoSettingsDocument doc, string rawSeriesKey)
        {
            if (doc == null || doc.SeriesSkip == null) return false;
            string key = NormalizeSeriesKey(rawSeriesKey);
            return key.Length > 0 && doc.SeriesSkip.Remove(key);
        }

        public enum PendingOpKind
        {
            UpsertVideo = 0,
            RemoveVideo = 1,
            UpsertSeriesSkip = 2,
            RemoveSeriesSkip = 3,
            UpdateSeriesSkip = 4
        }

        public sealed class PendingOperation
        {
            public readonly PendingOpKind Kind;
            public readonly string Key;
            public readonly Action<PerVideoSettingsRecord> VideoMutator;
            public readonly Func<SkipIntroOutroConfig, SkipIntroOutroConfig> SeriesMutator;
            public readonly int IntroSeconds;
            public readonly int OutroSeconds;
            public readonly long TimestampUnixMs;

            PendingOperation(
                PendingOpKind kind,
                string key,
                Action<PerVideoSettingsRecord> videoMutator,
                Func<SkipIntroOutroConfig, SkipIntroOutroConfig> seriesMutator,
                int introSeconds,
                int outroSeconds,
                long timestampUnixMs)
            {
                Kind = kind;
                Key = key ?? "";
                VideoMutator = videoMutator;
                SeriesMutator = seriesMutator;
                IntroSeconds = introSeconds;
                OutroSeconds = outroSeconds;
                TimestampUnixMs = timestampUnixMs;
            }

            public static PendingOperation ForUpsertVideo(string normalizedKey, Action<PerVideoSettingsRecord> mutator, long timestampUnixMs) =>
                new PendingOperation(PendingOpKind.UpsertVideo, normalizedKey, mutator, null, 0, 0, timestampUnixMs);

            public static PendingOperation ForRemoveVideo(string normalizedKey) =>
                new PendingOperation(PendingOpKind.RemoveVideo, normalizedKey, null, null, 0, 0, 0L);

            public static PendingOperation ForUpsertSeriesSkip(string normalizedKey, int introSeconds, int outroSeconds, long timestampUnixMs) =>
                new PendingOperation(PendingOpKind.UpsertSeriesSkip, normalizedKey, null, null, introSeconds, outroSeconds, timestampUnixMs);

            public static PendingOperation ForUpdateSeriesSkip(string normalizedKey, Func<SkipIntroOutroConfig, SkipIntroOutroConfig> mutator, long timestampUnixMs) =>
                new PendingOperation(PendingOpKind.UpdateSeriesSkip, normalizedKey, null, mutator, 0, 0, timestampUnixMs);

            public static PendingOperation ForRemoveSeriesSkip(string normalizedKey) =>
                new PendingOperation(PendingOpKind.RemoveSeriesSkip, normalizedKey, null, null, 0, 0, 0L);
        }

        public static PerVideoSettingsDocument ReplayPendingOperations(
            PerVideoSettingsDocument baseDoc,
            IReadOnlyList<PendingOperation> operations,
            int maxVideoEntries = DefaultMaxVideoEntries,
            int maxSeriesEntries = DefaultMaxSeriesEntries)
        {
            var merged = new PerVideoSettingsDocument();
            if (baseDoc != null)
            {
                if (baseDoc.Videos != null)
                {
                    foreach (var kv in baseDoc.Videos)
                    {
                        if (!string.IsNullOrEmpty(kv.Key) && kv.Value != null)
                            merged.Videos[kv.Key] = kv.Value.Clone();
                    }
                }
                if (baseDoc.SeriesSkip != null)
                {
                    foreach (var kv in baseDoc.SeriesSkip)
                    {
                        if (!string.IsNullOrEmpty(kv.Key) && kv.Value != null)
                            merged.SeriesSkip[kv.Key] = kv.Value.Clone();
                    }
                }
            }

            if (operations != null)
            {
                for (int i = 0; i < operations.Count; i++)
                {
                    PendingOperation op = operations[i];
                    if (op == null || string.IsNullOrEmpty(op.Key)) continue;
                    switch (op.Kind)
                    {
                        case PendingOpKind.UpsertVideo:
                            if (op.VideoMutator != null)
                                UpsertVideo(merged, op.Key, op.VideoMutator, op.TimestampUnixMs, maxVideoEntries);
                            break;
                        case PendingOpKind.RemoveVideo:
                            RemoveVideo(merged, op.Key);
                            break;
                        case PendingOpKind.UpsertSeriesSkip:
                            UpsertSeriesSkip(merged, op.Key, op.IntroSeconds, op.OutroSeconds, op.TimestampUnixMs, maxSeriesEntries);
                            break;
                        case PendingOpKind.UpdateSeriesSkip:
                            if (op.SeriesMutator != null)
                                UpdateSeriesSkip(merged, op.Key, op.SeriesMutator, op.TimestampUnixMs, maxSeriesEntries);
                            break;
                        case PendingOpKind.RemoveSeriesSkip:
                            RemoveSeriesSkip(merged, op.Key);
                            break;
                    }
                }
            }

            EnforceVideoLruBound(merged, maxVideoEntries);
            EnforceSeriesLruBound(merged, maxSeriesEntries);
            return merged;
        }

        public static int EnforceVideoLruBound(PerVideoSettingsDocument doc, int maxEntries = DefaultMaxVideoEntries)
        {
            if (doc == null || doc.Videos == null) return 0;
            int cap = maxEntries < 1 ? 1 : maxEntries;
            if (doc.Videos.Count <= cap) return 0;

            var entries = new List<KeyValuePair<string, long>>(doc.Videos.Count);
            foreach (var kv in doc.Videos)
                entries.Add(new KeyValuePair<string, long>(kv.Key, kv.Value != null ? kv.Value.LastUpdatedUnixMs : long.MinValue));

            entries.Sort(CompareLruAscending);
            int toRemove = doc.Videos.Count - cap;
            for (int i = 0; i < toRemove; i++)
                doc.Videos.Remove(entries[i].Key);
            return toRemove;
        }

        public static int EnforceSeriesLruBound(PerVideoSettingsDocument doc, int maxEntries = DefaultMaxSeriesEntries)
        {
            if (doc == null || doc.SeriesSkip == null) return 0;
            int cap = maxEntries < 1 ? 1 : maxEntries;
            if (doc.SeriesSkip.Count <= cap) return 0;

            var entries = new List<KeyValuePair<string, long>>(doc.SeriesSkip.Count);
            foreach (var kv in doc.SeriesSkip)
                entries.Add(new KeyValuePair<string, long>(kv.Key, kv.Value != null ? kv.Value.UpdatedAtUnixMs : long.MinValue));

            entries.Sort(CompareLruAscending);
            int toRemove = doc.SeriesSkip.Count - cap;
            for (int i = 0; i < toRemove; i++)
                doc.SeriesSkip.Remove(entries[i].Key);
            return toRemove;
        }

        public static string SerializeJson(
            PerVideoSettingsDocument doc,
            int maxVideoEntries = DefaultMaxVideoEntries,
            int maxSeriesEntries = DefaultMaxSeriesEntries)
        {
            var safeDoc = doc ?? new PerVideoSettingsDocument();
            EnforceVideoLruBound(safeDoc, maxVideoEntries);
            EnforceSeriesLruBound(safeDoc, maxSeriesEntries);

            var sb = new StringBuilder(512);
            sb.Append("{\"version\":");
            sb.Append(CurrentSchemaVersion);
            sb.Append(",\"videos\":{");

            if (safeDoc.Videos != null && safeDoc.Videos.Count > 0)
            {
                var keys = new List<string>(safeDoc.Videos.Keys);
                keys.Sort(StringComparer.Ordinal);
                bool firstVideo = true;
                for (int i = 0; i < keys.Count; i++)
                {
                    string k = keys[i];
                    PerVideoSettingsRecord rec = safeDoc.Videos[k];
                    if (rec == null) continue;
                    SanitizeRecord(rec);
                    if (rec.IsEmpty()) continue;

                    if (!firstVideo) sb.Append(',');
                    firstVideo = false;
                    AppendJsonString(sb, k);
                    sb.Append(':');
                    AppendRecordJson(sb, rec);
                }
            }

            sb.Append("},\"seriesSkip\":{");
            if (safeDoc.SeriesSkip != null && safeDoc.SeriesSkip.Count > 0)
            {
                var keys = new List<string>(safeDoc.SeriesSkip.Keys);
                keys.Sort(StringComparer.Ordinal);
                bool firstSeries = true;
                for (int i = 0; i < keys.Count; i++)
                {
                    string k = keys[i];
                    SkipIntroOutroConfig cfg = safeDoc.SeriesSkip[k];
                    if (cfg == null) continue;
                    int intro = SkipIntroOutroRules.ClampSeconds(cfg.IntroSeconds);
                    int outro = SkipIntroOutroRules.ClampSeconds(cfg.OutroSeconds);
                    if (intro <= 0 && outro <= 0) continue;

                    if (!firstSeries) sb.Append(',');
                    firstSeries = false;
                    AppendJsonString(sb, k);
                    sb.Append(":{\"introSeconds\":");
                    sb.Append(intro);
                    sb.Append(",\"outroSeconds\":");
                    sb.Append(outro);
                    sb.Append(",\"updatedAtUnixMs\":");
                    sb.Append(cfg.UpdatedAtUnixMs);
                    sb.Append('}');
                }
            }

            sb.Append("}}");
            return sb.ToString();
        }

        public static PerVideoSettingsDocument DeserializeJson(
            string json,
            int maxVideoEntries = DefaultMaxVideoEntries,
            int maxSeriesEntries = DefaultMaxSeriesEntries)
        {
            TryDeserializeJson(json, out PerVideoSettingsDocument doc, maxVideoEntries, maxSeriesEntries);
            return doc;
        }

        public static bool TryDeserializeJson(
            string json,
            out PerVideoSettingsDocument document,
            int maxVideoEntries = DefaultMaxVideoEntries,
            int maxSeriesEntries = DefaultMaxSeriesEntries)
        {
            document = new PerVideoSettingsDocument();
            if (string.IsNullOrWhiteSpace(json)) return false;

            if (!MiniJsonParser.TryParse(json, out object parsed) || !(parsed is Dictionary<string, object> root))
                return false;

            if (!TryGetExactInt(root, "version", out int ver) || ver < 1)
                return false;
            document.Version = ver;

            if (!root.TryGetValue("videos", out object videosObj) || !(videosObj is Dictionary<string, object> videosDict))
                return false;
            foreach (var kv in videosDict)
            {
                string key = NormalizeMediaKey(kv.Key);
                if (key.Length == 0) continue;
                if (!(kv.Value is Dictionary<string, object> recDict)) continue;

                var rec = ParseRecord(recDict);
                SanitizeRecord(rec);
                if (!rec.IsEmpty())
                    document.Videos[key] = rec;
            }

            if (!root.TryGetValue("seriesSkip", out object seriesObj) || !(seriesObj is Dictionary<string, object> seriesDict))
                return false;
            foreach (var kv in seriesDict)
            {
                string key = NormalizeSeriesKey(kv.Key);
                if (key.Length == 0) continue;
                if (!(kv.Value is Dictionary<string, object> cfgDict)) continue;

                int intro = TryGetInt(cfgDict, "introSeconds", out int iv) ? SkipIntroOutroRules.ClampSeconds(iv) : 0;
                int outro = TryGetInt(cfgDict, "outroSeconds", out int ov) ? SkipIntroOutroRules.ClampSeconds(ov) : 0;
                long updated = TryGetLong(cfgDict, "updatedAtUnixMs", out long uv) ? uv : 0L;
                if (intro > 0 || outro > 0)
                    document.SeriesSkip[key] = new SkipIntroOutroConfig(intro, outro, updated);
            }

            EnforceVideoLruBound(document, maxVideoEntries);
            EnforceSeriesLruBound(document, maxSeriesEntries);
            return true;
        }

        static bool TryGetExactInt(Dictionary<string, object> dict, string key, out int value)
        {
            value = 0;
            if (dict == null || !dict.TryGetValue(key, out object obj) || !(obj is long lv))
                return false;
            if (lv < int.MinValue || lv > int.MaxValue) return false;
            value = (int)lv;
            return true;
        }

        static PerVideoSettingsRecord ParseRecord(Dictionary<string, object> dict)
        {
            var rec = new PerVideoSettingsRecord();
            if (TryGetInt(dict, "stereoModeOverride", out int stereo)) rec.StereoModeOverride = stereo;
            if (TryGetBool(dict, "stereoEyesSwapped", out bool eyeSwap)) rec.StereoEyesSwapped = eyeSwap;
            if (TryGetFloat(dict, "vr180VerticalOffset", out float voff)) rec.Vr180VerticalOffset = voff;
            if (TryGetFloat(dict, "depthStrength", out float depth)) rec.DepthStrength = depth;
            if (TryGetInt(dict, "subtitleOffsetMs", out int subOff)) rec.SubtitleOffsetMs = subOff;
            if (TryGetInt(dict, "secondarySubtitleOffsetMs", out int secSubOff)) rec.SecondarySubtitleOffsetMs = secSubOff;
            if (TryGetInt(dict, "chromaKeyMode", out int chroma)) rec.ChromaKeyMode = chroma;
            if (TryGetLong(dict, "abLoopStartMs", out long abStart)) rec.AbLoopStartMs = abStart;
            if (TryGetLong(dict, "abLoopEndMs", out long abEnd)) rec.AbLoopEndMs = abEnd;
            if (TryGetFloat(dict, "playbackSpeed", out float speed)) rec.PlaybackSpeed = speed;
            if (TryGetLong(dict, "lastUpdatedUnixMs", out long updated)) rec.LastUpdatedUnixMs = updated;

            if (dict.TryGetValue("bookmarks", out object bmObj) && bmObj is List<object> bmList)
            {
                var parsed = new List<TimestampBookmark>(bmList.Count);
                for (int i = 0; i < bmList.Count; i++)
                {
                    if (!(bmList[i] is Dictionary<string, object> item)) continue;
                    if (!TryGetLong(item, "positionMs", out long pos)) continue;
                    string label = item.TryGetValue("label", out object lblObj) ? lblObj as string : "";
                    long created = TryGetLong(item, "createdAtUnixMs", out long cTs) ? cTs : 0L;
                    parsed.Add(new TimestampBookmark(pos, label, created));
                }
                rec.Bookmarks = parsed;
            }
            return rec;
        }

        static void AppendRecordJson(StringBuilder sb, PerVideoSettingsRecord rec)
        {
            sb.Append('{');
            bool first = true;

            if (rec.StereoModeOverride.HasValue) AppendIntField(sb, ref first, "stereoModeOverride", rec.StereoModeOverride.Value);
            if (rec.StereoEyesSwapped.HasValue) AppendBoolField(sb, ref first, "stereoEyesSwapped", rec.StereoEyesSwapped.Value);
            if (rec.Vr180VerticalOffset.HasValue) AppendFloatField(sb, ref first, "vr180VerticalOffset", rec.Vr180VerticalOffset.Value);
            if (rec.DepthStrength.HasValue) AppendFloatField(sb, ref first, "depthStrength", rec.DepthStrength.Value);
            if (rec.SubtitleOffsetMs.HasValue) AppendIntField(sb, ref first, "subtitleOffsetMs", rec.SubtitleOffsetMs.Value);
            if (rec.SecondarySubtitleOffsetMs.HasValue) AppendIntField(sb, ref first, "secondarySubtitleOffsetMs", rec.SecondarySubtitleOffsetMs.Value);
            if (rec.ChromaKeyMode.HasValue) AppendIntField(sb, ref first, "chromaKeyMode", rec.ChromaKeyMode.Value);
            if (rec.AbLoopStartMs.HasValue) AppendLongField(sb, ref first, "abLoopStartMs", rec.AbLoopStartMs.Value);
            if (rec.AbLoopEndMs.HasValue) AppendLongField(sb, ref first, "abLoopEndMs", rec.AbLoopEndMs.Value);
            if (rec.PlaybackSpeed.HasValue) AppendFloatField(sb, ref first, "playbackSpeed", rec.PlaybackSpeed.Value);

            if (rec.Bookmarks != null && rec.Bookmarks.Count > 0)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append("\"bookmarks\":[");
                for (int i = 0; i < rec.Bookmarks.Count; i++)
                {
                    var bm = rec.Bookmarks[i];
                    if (i > 0) sb.Append(',');
                    sb.Append("{\"positionMs\":");
                    sb.Append(bm.PositionMs);
                    sb.Append(",\"label\":");
                    AppendJsonString(sb, bm.Label ?? "");
                    sb.Append(",\"createdAtUnixMs\":");
                    sb.Append(bm.CreatedAtUnixMs);
                    sb.Append('}');
                }
                sb.Append(']');
            }

            AppendLongField(sb, ref first, "lastUpdatedUnixMs", rec.LastUpdatedUnixMs);
            sb.Append('}');
        }

        static void AppendIntField(StringBuilder sb, ref bool first, string name, int value)
        {
            if (!first) sb.Append(',');
            first = false;
            AppendJsonString(sb, name);
            sb.Append(':');
            sb.Append(value.ToString(CultureInfo.InvariantCulture));
        }

        static void AppendBoolField(StringBuilder sb, ref bool first, string name, bool value)
        {
            if (!first) sb.Append(',');
            first = false;
            AppendJsonString(sb, name);
            sb.Append(':');
            sb.Append(value ? "true" : "false");
        }

        static void AppendLongField(StringBuilder sb, ref bool first, string name, long value)
        {
            if (!first) sb.Append(',');
            first = false;
            AppendJsonString(sb, name);
            sb.Append(':');
            sb.Append(value.ToString(CultureInfo.InvariantCulture));
        }

        static void AppendFloatField(StringBuilder sb, ref bool first, string name, float value)
        {
            if (!first) sb.Append(',');
            first = false;
            AppendJsonString(sb, name);
            sb.Append(':');
            sb.Append(value.ToString("R", CultureInfo.InvariantCulture));
        }

        static void AppendJsonString(StringBuilder sb, string value)
        {
            sb.Append('"');
            if (!string.IsNullOrEmpty(value))
            {
                for (int i = 0; i < value.Length; i++)
                {
                    char c = value[i];
                    switch (c)
                    {
                        case '"': sb.Append("\\\""); break;
                        case '\\': sb.Append("\\\\"); break;
                        case '\b': sb.Append("\\b"); break;
                        case '\f': sb.Append("\\f"); break;
                        case '\n': sb.Append("\\n"); break;
                        case '\r': sb.Append("\\r"); break;
                        case '\t': sb.Append("\\t"); break;
                        default:
                            if (c < 0x20)
                                sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                            else
                                sb.Append(c);
                            break;
                    }
                }
            }
            sb.Append('"');
        }

        static bool IsHashedMediaKey(string s)
        {
            if (s.Length != 26 || s[0] != 'm' || s[1] != ':') return false;
            for (int i = 2; i < s.Length; i++)
            {
                char c = s[i];
                bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
                if (!hex) return false;
            }
            return true;
        }

        static string StripUrlSecrets(string raw)
        {
            if (Uri.TryCreate(raw, UriKind.Absolute, out Uri uri) &&
                (string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)))
            {
                string port = uri.IsDefaultPort ? "" : ":" + uri.Port.ToString(CultureInfo.InvariantCulture);
                return uri.Scheme.ToLowerInvariant() + "://" + uri.Host.ToLowerInvariant() + port + uri.AbsolutePath;
            }
            return raw;
        }

        static int CompareLruAscending(KeyValuePair<string, long> a, KeyValuePair<string, long> b)
        {
            int cmp = a.Value.CompareTo(b.Value);
            if (cmp != 0) return cmp;
            return StringComparer.Ordinal.Compare(a.Key, b.Key);
        }

        static bool TryGetBool(Dictionary<string, object> dict, string key, out bool value)
        {
            value = false;
            if (dict == null || !dict.TryGetValue(key, out object obj) || obj == null) return false;
            if (obj is bool b) { value = b; return true; }
            return false;
        }

        static bool TryGetInt(Dictionary<string, object> dict, string key, out int value)
        {
            value = 0;
            if (!TryGetLong(dict, key, out long lv)) return false;
            if (lv < int.MinValue || lv > int.MaxValue) return false;
            value = (int)lv;
            return true;
        }

        static bool TryGetLong(Dictionary<string, object> dict, string key, out long value)
        {
            value = 0L;
            if (dict == null || !dict.TryGetValue(key, out object obj) || obj == null) return false;
            if (obj is long l) { value = l; return true; }
            if (obj is double d && !double.IsNaN(d) && !double.IsInfinity(d))
            {
                if (d >= long.MinValue && d <= long.MaxValue)
                {
                    value = (long)Math.Round(d);
                    return true;
                }
            }
            return false;
        }

        static bool TryGetFloat(Dictionary<string, object> dict, string key, out float value)
        {
            value = 0f;
            if (dict == null || !dict.TryGetValue(key, out object obj) || obj == null) return false;
            if (obj is double d && !double.IsNaN(d) && !double.IsInfinity(d)) { value = (float)d; return true; }
            if (obj is long l) { value = l; return true; }
            return false;
        }

        /// <summary>
        /// Minimal strict RFC-8259 JSON parser (dependency-free, .NET Standard 2.1 safe).
        /// </summary>
        sealed class MiniJsonParser
        {
            const int MaxDepth = 32;
            readonly string src;
            int pos;

            MiniJsonParser(string source) { src = source; }

            public static bool TryParse(string json, out object value)
            {
                value = null;
                if (string.IsNullOrEmpty(json)) return false;
                var parser = new MiniJsonParser(json);
                if (!parser.ParseValue(0, out value)) return false;
                parser.SkipWhitespace();
                return parser.pos == parser.src.Length;
            }

            bool ParseValue(int depth, out object value)
            {
                value = null;
                if (depth > MaxDepth) return false;
                SkipWhitespace();
                if (pos >= src.Length) return false;

                char c = src[pos];
                if (c == '{') return ParseObject(depth + 1, out value);
                if (c == '[') return ParseArray(depth + 1, out value);
                if (c == '"')
                {
                    if (!ParseString(out string s)) return false;
                    value = s;
                    return true;
                }
                if (c == 't') return MatchLiteral("true", true, out value);
                if (c == 'f') return MatchLiteral("false", false, out value);
                if (c == 'n') return MatchLiteral("null", null, out value);
                if (c == '-' || (c >= '0' && c <= '9')) return ParseNumber(out value);
                return false;
            }

            bool ParseObject(int depth, out object value)
            {
                value = null;
                pos++; // '{'
                var dict = new Dictionary<string, object>(StringComparer.Ordinal);
                SkipWhitespace();
                if (pos < src.Length && src[pos] == '}')
                {
                    pos++;
                    value = dict;
                    return true;
                }

                while (pos < src.Length)
                {
                    SkipWhitespace();
                    if (pos >= src.Length || src[pos] != '"') return false;
                    if (!ParseString(out string key)) return false;
                    SkipWhitespace();
                    if (pos >= src.Length || src[pos] != ':') return false;
                    pos++;
                    if (!ParseValue(depth, out object item)) return false;
                    dict[key] = item;
                    SkipWhitespace();
                    if (pos >= src.Length) return false;
                    if (src[pos] == ',') { pos++; continue; }
                    if (src[pos] == '}') { pos++; value = dict; return true; }
                    return false;
                }
                return false;
            }

            bool ParseArray(int depth, out object value)
            {
                value = null;
                pos++; // '['
                var list = new List<object>();
                SkipWhitespace();
                if (pos < src.Length && src[pos] == ']')
                {
                    pos++;
                    value = list;
                    return true;
                }

                while (pos < src.Length)
                {
                    if (!ParseValue(depth, out object item)) return false;
                    list.Add(item);
                    SkipWhitespace();
                    if (pos >= src.Length) return false;
                    if (src[pos] == ',') { pos++; continue; }
                    if (src[pos] == ']') { pos++; value = list; return true; }
                    return false;
                }
                return false;
            }

            bool ParseString(out string result)
            {
                result = null;
                if (pos >= src.Length || src[pos] != '"') return false;
                pos++;
                var sb = new StringBuilder();
                while (pos < src.Length)
                {
                    char c = src[pos++];
                    if (c == '"') { result = sb.ToString(); return true; }
                    if (c < 0x20) return false; // RFC 8259 forbids unescaped control characters in strings.
                    if (c == '\\')
                    {
                        if (pos >= src.Length) return false;
                        char esc = src[pos++];
                        switch (esc)
                        {
                            case '"': sb.Append('"'); break;
                            case '\\': sb.Append('\\'); break;
                            case '/': sb.Append('/'); break;
                            case 'b': sb.Append('\b'); break;
                            case 'f': sb.Append('\f'); break;
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            case 'u':
                                if (pos + 4 > src.Length) return false;
                                if (!int.TryParse(src.Substring(pos, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int code))
                                    return false;
                                sb.Append((char)code);
                                pos += 4;
                                break;
                            default:
                                return false;
                        }
                    }
                    else
                    {
                        sb.Append(c);
                    }
                }
                return false;
            }

            bool ParseNumber(out object value)
            {
                value = null;
                int start = pos;
                bool isFloat = false;
                if (src[pos] == '-') pos++;
                int digitsStart = pos;
                if (pos < src.Length && src[pos] == '0')
                {
                    pos++;
                    // RFC 8259 forbids leading zeros on multi-digit integer parts (e.g. 01, -00).
                    if (pos < src.Length && src[pos] >= '0' && src[pos] <= '9')
                        return false;
                }
                else
                {
                    while (pos < src.Length && src[pos] >= '0' && src[pos] <= '9') pos++;
                }
                if (pos == digitsStart) return false;
                if (pos < src.Length && src[pos] == '.')
                {
                    isFloat = true;
                    pos++;
                    int fracStart = pos;
                    while (pos < src.Length && src[pos] >= '0' && src[pos] <= '9') pos++;
                    if (pos == fracStart) return false;
                }
                if (pos < src.Length && (src[pos] == 'e' || src[pos] == 'E'))
                {
                    isFloat = true;
                    pos++;
                    if (pos < src.Length && (src[pos] == '+' || src[pos] == '-')) pos++;
                    int expStart = pos;
                    while (pos < src.Length && src[pos] >= '0' && src[pos] <= '9') pos++;
                    if (pos == expStart) return false;
                }

                string token = src.Substring(start, pos - start);
                if (!isFloat && long.TryParse(token, NumberStyles.Integer, CultureInfo.InvariantCulture, out long lv))
                {
                    value = lv;
                    return true;
                }
                if (double.TryParse(token, NumberStyles.Float, CultureInfo.InvariantCulture, out double dv) &&
                    !double.IsNaN(dv) && !double.IsInfinity(dv))
                {
                    value = dv;
                    return true;
                }
                return false;
            }

            bool MatchLiteral(string literal, object literalValue, out object value)
            {
                value = null;
                if (pos + literal.Length > src.Length) return false;
                if (string.Compare(src, pos, literal, 0, literal.Length, StringComparison.Ordinal) != 0)
                    return false;
                pos += literal.Length;
                value = literalValue;
                return true;
            }

            void SkipWhitespace()
            {
                while (pos < src.Length)
                {
                    char c = src[pos];
                    if (c == ' ' || c == '\t' || c == '\r' || c == '\n') pos++;
                    else break;
                }
            }
        }
    }

    public enum PerVideoStoreLoadStatus
    {
        Ok = 0,
        RecoveredFromBackup = 1,
        CorruptResetEmpty = 2,
        TransientIoError = 3
    }

    /// <summary>
    /// Unity-free atomic file IO and corrupt-primary quarantine/backup recovery helper
    /// shared by PerVideoSettingsStore and PlaybackRules.Tests (.NET Standard 2.1 safe).
    /// </summary>
    public static class PerVideoSettingsFileIo
    {
        public const long MaxStoreFileBytes = 4L * 1024L * 1024L;
        static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        public static string GetBackupPath(string filePath) => string.IsNullOrEmpty(filePath) ? "" : filePath + ".bak";
        public static string GetCorruptPath(string filePath) => string.IsNullOrEmpty(filePath) ? "" : filePath + ".corrupt";

        public static PerVideoStoreLoadStatus LoadWithRecovery(
            string filePath,
            out PerVideoSettingsDocument doc,
            out string diagnosticErrorType,
            int maxVideoEntries = PerVideoSettingsRules.DefaultMaxVideoEntries,
            int maxSeriesEntries = PerVideoSettingsRules.DefaultMaxSeriesEntries)
        {
            doc = new PerVideoSettingsDocument();
            diagnosticErrorType = "";
            if (string.IsNullOrEmpty(filePath)) return PerVideoStoreLoadStatus.Ok;

            string backupPath = GetBackupPath(filePath);
            string corruptPath = GetCorruptPath(filePath);

            if (!File.Exists(filePath))
            {
                if (TryLoadBackupDoc(backupPath, maxVideoEntries, maxSeriesEntries, out var recovered, out bool bakIoError, out diagnosticErrorType))
                {
                    doc = recovered;
                    return PerVideoStoreLoadStatus.RecoveredFromBackup;
                }
                return bakIoError ? PerVideoStoreLoadStatus.TransientIoError : PerVideoStoreLoadStatus.Ok;
            }

            try
            {
                var info = new FileInfo(filePath);
                if (info.Length > MaxStoreFileBytes)
                {
                    diagnosticErrorType = "OversizedPrimary";
                    return HandleCorruptPrimary(filePath, backupPath, corruptPath, maxVideoEntries, maxSeriesEntries, out doc, out diagnosticErrorType);
                }

                string json = File.ReadAllText(filePath, Encoding.UTF8);
                if (PerVideoSettingsRules.TryDeserializeJson(json, out var parsed, maxVideoEntries, maxSeriesEntries))
                {
                    doc = parsed;
                    return PerVideoStoreLoadStatus.Ok;
                }

                diagnosticErrorType = "CorruptPrimaryJson";
                return HandleCorruptPrimary(filePath, backupPath, corruptPath, maxVideoEntries, maxSeriesEntries, out doc, out diagnosticErrorType);
            }
            catch (IOException ex)
            {
                diagnosticErrorType = ex.GetType().Name;
                return PerVideoStoreLoadStatus.TransientIoError;
            }
            catch (UnauthorizedAccessException ex)
            {
                diagnosticErrorType = ex.GetType().Name;
                return PerVideoStoreLoadStatus.TransientIoError;
            }
            catch (Exception ex)
            {
                diagnosticErrorType = ex.GetType().Name;
                return PerVideoStoreLoadStatus.TransientIoError;
            }
        }

        public static bool WriteAtomicWithBackup(string targetPath, string content, out string diagnosticErrorType)
        {
            diagnosticErrorType = "";
            if (string.IsNullOrEmpty(targetPath)) return false;
            string backupPath = GetBackupPath(targetPath);
            string tmpPath = targetPath + ".tmp." + Guid.NewGuid().ToString("N");
            try
            {
                string dir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                byte[] bytes = Utf8NoBom.GetBytes(content ?? "{}");
                using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes, 0, bytes.Length);
                    fs.Flush(true);
                }

                if (File.Exists(targetPath))
                {
                    try
                    {
                        File.Replace(tmpPath, targetPath, string.IsNullOrEmpty(backupPath) ? null : backupPath, ignoreMetadataErrors: true);
                    }
                    catch (PlatformNotSupportedException)
                    {
                        SwapViaBackupMove(tmpPath, targetPath, backupPath);
                    }
                }
                else
                {
                    File.Move(tmpPath, targetPath);
                }
                return true;
            }
            catch (Exception ex)
            {
                diagnosticErrorType = ex.GetType().Name;
                TryDeleteTempFile(tmpPath);
                return false;
            }
        }

        static PerVideoStoreLoadStatus HandleCorruptPrimary(
            string filePath,
            string backupPath,
            string corruptPath,
            int maxVideoEntries,
            int maxSeriesEntries,
            out PerVideoSettingsDocument doc,
            out string diagnosticErrorType)
        {
            doc = new PerVideoSettingsDocument();
            // Move corrupt primary out of filePath so the next atomic save cannot rotate it into .bak.
            if (!TryQuarantineCorruptFile(filePath, corruptPath, out diagnosticErrorType))
                return PerVideoStoreLoadStatus.TransientIoError;

            if (TryLoadBackupDoc(backupPath, maxVideoEntries, maxSeriesEntries, out var recovered, out bool bakIoError, out diagnosticErrorType))
            {
                doc = recovered;
                return PerVideoStoreLoadStatus.RecoveredFromBackup;
            }
            if (bakIoError)
                return PerVideoStoreLoadStatus.TransientIoError;

            return PerVideoStoreLoadStatus.CorruptResetEmpty;
        }

        static bool TryLoadBackupDoc(
            string backupPath,
            int maxVideoEntries,
            int maxSeriesEntries,
            out PerVideoSettingsDocument recovered,
            out bool transientIoError,
            out string diagnosticErrorType)
        {
            recovered = null;
            transientIoError = false;
            diagnosticErrorType = "";
            if (string.IsNullOrEmpty(backupPath) || !File.Exists(backupPath)) return false;
            try
            {
                var bakInfo = new FileInfo(backupPath);
                if (bakInfo.Length > MaxStoreFileBytes) return false;
                string bakJson = File.ReadAllText(backupPath, Encoding.UTF8);
                return PerVideoSettingsRules.TryDeserializeJson(bakJson, out recovered, maxVideoEntries, maxSeriesEntries);
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            catch (IOException ex)
            {
                diagnosticErrorType = ex.GetType().Name;
                transientIoError = true;
                return false;
            }
            catch (UnauthorizedAccessException ex)
            {
                diagnosticErrorType = ex.GetType().Name;
                transientIoError = true;
                return false;
            }
            catch
            {
                return false;
            }
        }

        static bool TryQuarantineCorruptFile(string sourcePath, string corruptPath, out string diagnosticErrorType)
        {
            diagnosticErrorType = "";
            try
            {
                if (string.IsNullOrEmpty(sourcePath) || string.IsNullOrEmpty(corruptPath) || !File.Exists(sourcePath))
                    return true;
                if (File.Exists(corruptPath))
                    File.Delete(corruptPath);
                File.Move(sourcePath, corruptPath);
                return true;
            }
            catch (Exception ex)
            {
                diagnosticErrorType = ex.GetType().Name;
                return false;
            }
        }

        static void SwapViaBackupMove(string tmpPath, string targetPath, string backupPath)
        {
            if (!string.IsNullOrEmpty(backupPath))
            {
                if (File.Exists(backupPath))
                    File.Delete(backupPath);
                File.Move(targetPath, backupPath);
                try
                {
                    File.Move(tmpPath, targetPath);
                }
                catch
                {
                    if (File.Exists(backupPath) && !File.Exists(targetPath))
                    {
                        try { File.Move(backupPath, targetPath); }
                        catch { }
                    }
                    throw;
                }
            }
            else
            {
                File.Replace(tmpPath, targetPath, null);
            }
        }

        static void TryDeleteTempFile(string tmpPath)
        {
            try
            {
                if (!string.IsNullOrEmpty(tmpPath) && File.Exists(tmpPath))
                    File.Delete(tmpPath);
            }
            catch { }
        }
    }
}
