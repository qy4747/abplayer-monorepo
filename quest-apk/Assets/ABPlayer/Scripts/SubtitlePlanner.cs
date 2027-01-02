using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace ABPlayer
{
    public enum SubtitlePlacementMode
    {
        Auto = 0,
        Fixed = 1,
        Overlay = 2
    }

    public sealed class SubtitleCue
    {
        public int Ordinal;
        public string Id;
        public long StartMs;
        public long EndMs;
        public string Text;
        public string Translation;
    }

    public sealed class SubtitleDepthFrame
    {
        public long PtsMs;
        public int? Shot;
        public string Units;
        public float Confidence;
        public int Cols;
        public int Rows;
        public float?[] Values;
    }

    public sealed class SubtitleTrack
    {
        public string Id = "";
        public string SourceId = "";
        public string Kind = "";
        public string Language = "";
        public string TranslationLanguage = "";
        public string Label = "";
        public string JsonUrl = "";
        public string VttUrl = "";
        public readonly List<SubtitleCue> Cues = new();
        public readonly List<SubtitleDepthFrame> DepthFrames = new();

        long[] prefixMaxEnd = Array.Empty<long>();
        public int Revision { get; private set; }

        public void RebuildIndex()
        {
            Cues.Sort((a, b) =>
            {
                int cmp = a.StartMs.CompareTo(b.StartMs);
                return cmp != 0 ? cmp : a.EndMs.CompareTo(b.EndMs);
            });
            prefixMaxEnd = new long[Cues.Count];
            long maxEnd = 0;
            for (int i = 0; i < Cues.Count; i++)
            {
                Cues[i].Ordinal = i + 1;
                if (Cues[i].EndMs > maxEnd) maxEnd = Cues[i].EndMs;
                prefixMaxEnd[i] = maxEnd;
            }
            DepthFrames.Sort((a, b) => a.PtsMs.CompareTo(b.PtsMs));
            Revision++;
        }

        /// <summary>
        /// Returns all cues active at <paramref name="ptsMs"/> using half-open [start_ms, end_ms) intervals,
        /// preserving ascending start order for overlapping speakers.
        /// </summary>
        public void GetActiveCues(long ptsMs, List<SubtitleCue> results)
        {
            results.Clear();
            int count = Cues.Count;
            if (count == 0) return;
            if (prefixMaxEnd.Length != count) RebuildIndex();

            int lo = 0, hi = count;
            while (lo < hi)
            {
                int mid = (lo + hi) >> 1;
                if (Cues[mid].StartMs <= ptsMs) lo = mid + 1;
                else hi = mid;
            }
            for (int i = lo - 1; i >= 0 && prefixMaxEnd[i] > ptsMs; i--)
            {
                if (Cues[i].EndMs > ptsMs) results.Add(Cues[i]);
            }
            results.Reverse();
        }

        /// <summary>
        /// Evaluates active cues for <paramref name="playbackMs"/> shifted by an independent
        /// <paramref name="offsetMs"/>. Clears results when playbackMs - offsetMs &lt; 0 so 0ms cues never show early.
        /// </summary>
        public void GetActiveCuesWithOffset(long playbackMs, int offsetMs, List<SubtitleCue> results)
        {
            if (!DualSubtitleRules.TryComputeEffectiveQueryTimeMs(playbackMs, offsetMs, out long effectiveMs))
            {
                results.Clear();
                return;
            }
            GetActiveCues(effectiveMs, results);
        }

        /// <summary>
        /// Parses an SRT, WebVTT, or ASS/SSA subtitle document directly in C# into an indexed SubtitleTrack.
        /// </summary>
        public static SubtitleTrack FromText(
            string content,
            string formatHint = "",
            string id = "",
            string sourceId = "",
            string kind = "sidecar",
            string language = "",
            string label = "")
        {
            var parsed = DualSubtitleRules.ParseTextCues(content, formatHint);
            if (parsed == null || parsed.Count == 0) return null;

            var track = new SubtitleTrack
            {
                Id = id ?? "",
                SourceId = sourceId ?? "",
                Kind = string.IsNullOrEmpty(kind) ? "sidecar" : kind,
                Language = language ?? "",
                Label = label ?? ""
            };
            for (int i = 0; i < parsed.Count; i++)
            {
                var c = parsed[i];
                track.Cues.Add(new SubtitleCue
                {
                    Id = c.Id,
                    StartMs = c.StartMs,
                    EndMs = c.EndMs,
                    Text = c.Text,
                    Translation = c.Translation
                });
            }
            track.RebuildIndex();
            return track;
        }

        public static SubtitleTrack FromJson(JObject json, string jsonUrl = "", string vttUrl = "")
        {
            if (json == null) return null;
            var track = new SubtitleTrack
            {
                Id = (string)json["id"] ?? "",
                SourceId = (string)json["source_id"] ?? "",
                Kind = (string)json["kind"] ?? "",
                Language = (string)json["language"] ?? "",
                TranslationLanguage = (string)json["translation_language"] ?? "",
                JsonUrl = !string.IsNullOrEmpty(jsonUrl) ? jsonUrl : ((string)json["json_url"] ?? ""),
                VttUrl = !string.IsNullOrEmpty(vttUrl) ? vttUrl : ((string)json["vtt_url"] ?? "")
            };
            if (json["cues"] is JArray cues)
            {
                for (int i = 0; i < cues.Count; i++)
                {
                    if (cues[i] is not JObject row) continue;
                    long start = (long?)row["start_ms"] ?? 0;
                    long end = (long?)row["end_ms"] ?? 0;
                    string text = ((string)row["text"] ?? "").Trim();
                    string translation = ((string)row["translation"] ?? "").Trim();
                    if (end <= start || (string.IsNullOrEmpty(text) && string.IsNullOrEmpty(translation))) continue;
                    track.Cues.Add(new SubtitleCue
                    {
                        Id = (string)row["id"] ?? (i + 1).ToString(),
                        StartMs = Math.Max(0L, start),
                        EndMs = end,
                        Text = text,
                        Translation = translation
                    });
                }
            }
            if (json["depthFrames"] is JArray frames)
            {
                for (int i = 0; i < frames.Count; i++)
                {
                    if (frames[i] is not JObject row) continue;
                    int cols = (int?)row["cols"] ?? 0;
                    int rows = (int?)row["rows"] ?? 0;
                    if (cols <= 0 || rows <= 0 || row["values"] is not JArray vals || vals.Count != cols * rows) continue;
                    var parsed = new float?[vals.Count];
                    for (int k = 0; k < vals.Count; k++)
                    {
                        var tok = vals[k];
                        if (tok != null && (tok.Type == JTokenType.Float || tok.Type == JTokenType.Integer))
                            parsed[k] = tok.Value<float>();
                    }
                    track.DepthFrames.Add(new SubtitleDepthFrame
                    {
                        PtsMs = (long?)row["ptsMs"] ?? (long?)row["pts_ms"] ?? 0,
                        Shot = (int?)row["shot"],
                        Units = (string)row["units"] ?? "",
                        Confidence = (float?)row["confidence"] ?? 0f,
                        Cols = cols,
                        Rows = rows,
                        Values = parsed
                    });
                }
            }
            track.RebuildIndex();
            return track;
        }
    }

    public struct StereoSubtitleGeometry
    {
        public float ScreenM;
        public float WidthM;
        public float IpdM;
        public float NearM;
        public float MaxVergenceDeg;
        public float ClearanceDeg;
        public float Confidence;
        public int MaxGapMs;
        public float ApproachDegS;
        public float RetreatDegS;
        public float DeadbandDeg;
        public SubtitlePlacementMode Mode;
        public bool SeatedScreenFrame;

        public static StereoSubtitleGeometry Defaults => new()
        {
            ScreenM = 2f,
            WidthM = 2.3f,
            IpdM = 0.064f,
            NearM = 1f,
            MaxVergenceDeg = 0.45f,
            ClearanceDeg = 0.04f,
            Confidence = 0.75f,
            MaxGapMs = 300,
            ApproachDegS = 0.6f,
            RetreatDegS = 0.2f,
            DeadbandDeg = 0.04f,
            Mode = SubtitlePlacementMode.Auto
        };
    }

    public struct SubtitleCuePlan
    {
        public bool InPicture;
        public string Reason;
        public float ZM;
        public float Disparity;
        public float AngleDeg;
        public int? Shot;
        public long EndMs;
    }

    /// <summary>
    /// Quest 3 stereo subtitle depth and comfort planner matching shader-prototypes/vr-subtitle/stereo.js.
    /// Keeps subtitles out of stereo depth conflict with near foreground objects via 2x2 ROI 95th-percentile
    /// foreground estimation, vergence budget limits, angular slew limits, and automatic band fallback.
    /// </summary>
    public static class SubtitlePlanner
    {
        const double RadToDeg = 180.0 / Math.PI;
        const double DegToRad = Math.PI / 180.0;

        public static float VergenceDeg(float zM, float ipdM) =>
            (float)(2.0 * Math.Atan(ipdM / (2.0 * zM)) * RadToDeg);

        public static float DistanceFromVergence(float angleDeg, float ipdM) =>
            (float)(ipdM / (2.0 * Math.Tan(angleDeg * 0.5 * DegToRad)));

        public static float Disparity(float zM, in StereoSubtitleGeometry g) =>
            g.IpdM * (g.ScreenM / zM - 1f) / g.WidthM;

        public static float DistanceFromDisparity(float d, in StereoSubtitleGeometry g) =>
            g.ScreenM / (1f + d * g.WidthM / g.IpdM);

        /// <summary>
        /// Estimates the nearest foreground disparity inside single-eye UV ROI (u0, v0, u1, v1)
        /// by taking the maximum of 95th percentiles across 2x2 sub-tiles.
        /// </summary>
        public static float? ForegroundDisparity(SubtitleDepthFrame frame, Vector4 roi, in StereoSubtitleGeometry g)
        {
            if (frame == null || frame.Confidence < g.Confidence) return null;
            bool isDisparity = string.Equals(frame.Units, "disparity", StringComparison.Ordinal);
            bool isMetres = string.Equals(frame.Units, "metres", StringComparison.Ordinal);
            if (!isDisparity && !isMetres) return null;
            if (frame.Cols <= 0 || frame.Rows <= 0 || frame.Values == null || frame.Values.Length != frame.Cols * frame.Rows)
                return null;

            float u0 = roi.x, v0 = roi.y, u1 = roi.z, v1 = roi.w;
            if (!(u0 >= 0f && v0 >= 0f && u1 <= 1f && v1 <= 1f && u1 > u0 && v1 > v0)) return null;

            var regions = new[] { new List<float>(), new List<float>(), new List<float>(), new List<float>() };
            int yStart = Mathf.FloorToInt(v0 * frame.Rows);
            int yEnd = Mathf.CeilToInt(v1 * frame.Rows);
            int xStart = Mathf.FloorToInt(u0 * frame.Cols);
            int xEnd = Mathf.CeilToInt(u1 * frame.Cols);
            int samples = 0, valid = 0;

            for (int y = yStart; y < yEnd; y++)
            {
                if (y < 0 || y >= frame.Rows) continue;
                for (int x = xStart; x < xEnd; x++)
                {
                    if (x < 0 || x >= frame.Cols) continue;
                    samples++;
                    float? raw = frame.Values[y * frame.Cols + x];
                    if (!raw.HasValue || !float.IsFinite(raw.Value) || (isMetres && raw.Value <= 0f)) continue;
                    float d = isMetres ? Disparity(raw.Value, g) : raw.Value;
                    if (!(1f + d * g.WidthM / g.IpdM > 0f)) continue;
                    valid++;
                    int right = (x + 0.5f) / frame.Cols >= (u0 + u1) * 0.5f ? 1 : 0;
                    int bottom = (y + 0.5f) / frame.Rows >= (v0 + v1) * 0.5f ? 1 : 0;
                    regions[right + 2 * bottom].Add(d);
                }
            }
            if (samples == 0 || valid == 0 || (float)valid / samples < 0.8f) return null;

            float nearest = float.NegativeInfinity;
            for (int i = 0; i < 4; i++)
            {
                var tile = regions[i];
                if (tile.Count == 0) continue;
                tile.Sort();
                int idx = Mathf.Clamp(Mathf.CeilToInt(0.95f * tile.Count) - 1, 0, tile.Count - 1);
                if (tile[idx] > nearest) nearest = tile[idx];
            }
            return float.IsFinite(nearest) ? nearest : (float?)null;
        }

        public static SubtitleCuePlan PlanCue(SubtitleCue cue, IReadOnlyList<SubtitleDepthFrame> frames, Vector4 roi,
            in StereoSubtitleGeometry geometry, bool isStereoVideo, SubtitleCuePlan? previous = null, bool reset = false)
        {
            var g = geometry;
            if (!float.IsFinite(g.ScreenM) || g.ScreenM <= 0f) g.ScreenM = 2f;
            if (!float.IsFinite(g.WidthM) || g.WidthM <= 0f) g.WidthM = 2.3f;
            if (!float.IsFinite(g.IpdM) || g.IpdM <= 0f) g.IpdM = 0.064f;
            if (!float.IsFinite(g.NearM) || g.NearM <= 0f) g.NearM = 1f;

            float baseAngle = VergenceDeg(g.ScreenM, g.IpdM);
            float gapSeconds = previous.HasValue ? Mathf.Max(0f, (cue.StartMs - previous.Value.EndMs) * 0.001f) : 0f;

            SubtitleCuePlan Band(string reason, int? shot)
            {
                float angle = VergenceDeg(Mathf.Max(g.ScreenM, g.NearM), g.IpdM) - baseAngle;
                if (!reset && previous.HasValue && shot.HasValue && previous.Value.Shot.HasValue && shot.Value == previous.Value.Shot.Value)
                    angle = Mathf.Max(angle, previous.Value.AngleDeg - g.RetreatDegS * gapSeconds);
                float zM = DistanceFromVergence(baseAngle + angle, g.IpdM);
                return new SubtitleCuePlan
                {
                    InPicture = false,
                    Reason = reason,
                    ZM = zM,
                    Disparity = Disparity(zM, g),
                    AngleDeg = angle,
                    Shot = shot,
                    EndMs = cue.EndMs
                };
            }

            if (g.Mode == SubtitlePlacementMode.Fixed)
                return Band("fixed", null);

            if (g.Mode == SubtitlePlacementMode.Overlay)
            {
                float zOverlay = Mathf.Max(g.NearM, g.ScreenM - 0.02f);
                return new SubtitleCuePlan
                {
                    InPicture = true,
                    Reason = "overlay",
                    ZM = zOverlay,
                    Disparity = Disparity(zOverlay, g),
                    AngleDeg = VergenceDeg(zOverlay, g.IpdM) - baseAngle,
                    Shot = null,
                    EndMs = cue.EndMs
                };
            }

            // 2D flat playback has zero stereo foreground conflict: place cleanly on the screen plane.
            if (!isStereoVideo)
            {
                float z2d = Mathf.Max(g.NearM, g.ScreenM);
                return new SubtitleCuePlan
                {
                    InPicture = true,
                    Reason = "2d-screen",
                    ZM = z2d,
                    Disparity = Disparity(z2d, g),
                    AngleDeg = VergenceDeg(z2d, g.IpdM) - baseAngle,
                    Shot = null,
                    EndMs = cue.EndMs
                };
            }

            SubtitleCuePlan MissingDepthFallback()
            {
                if (ScreenCurvatureRules.ShouldKeepAutoStereoSubtitleInPicture(
                        isStereoVideo, hasDepthSamples: false, g.SeatedScreenFrame))
                {
                    float zSeated = ScreenCurvatureRules.ComputeSeatedStereoFallbackSubtitleZ(g.ScreenM, g.NearM);
                    return new SubtitleCuePlan
                    {
                        InPicture = true,
                        Reason = "seated-in-picture",
                        ZM = zSeated,
                        Disparity = Disparity(zSeated, g),
                        AngleDeg = VergenceDeg(zSeated, g.IpdM) - baseAngle,
                        Shot = null,
                        EndMs = cue.EndMs
                    };
                }
                return Band("missing", null);
            }

            if (frames == null || frames.Count == 0)
                return MissingDepthFallback();

            var samples = new List<SubtitleDepthFrame>();
            for (int i = 0; i < frames.Count; i++)
            {
                var f = frames[i];
                if (f != null && f.PtsMs >= cue.StartMs && f.PtsMs < cue.EndMs)
                    samples.Add(f);
            }
            if (samples.Count == 0) return MissingDepthFallback();
            samples.Sort((a, b) => a.PtsMs.CompareTo(b.PtsMs));

            int? shot = samples[0].Shot;
            if (!shot.HasValue) return MissingDepthFallback();
            int? lastShot = samples[samples.Count - 1].Shot;
            for (int i = 1; i < samples.Count; i++)
            {
                if (!samples[i].Shot.HasValue || samples[i].Shot.Value != shot.Value)
                    return Band("cut", lastShot);
            }

            long last = cue.StartMs;
            float peak = float.NegativeInfinity;
            for (int i = 0; i < samples.Count; i++)
            {
                var frame = samples[i];
                if (frame.PtsMs - last > g.MaxGapMs) return Band("missing", shot);
                float? d = ForegroundDisparity(frame, roi, g);
                if (!d.HasValue) return Band("confidence", shot);
                if (d.Value > peak) peak = d.Value;
                last = frame.PtsMs;
            }
            if (cue.EndMs - last > g.MaxGapMs) return Band("missing", shot);

            float required = Mathf.Max(0f, VergenceDeg(DistanceFromDisparity(peak, g), g.IpdM) - baseAngle + g.ClearanceDeg);
            if (required > g.MaxVergenceDeg || DistanceFromVergence(baseAngle + required, g.IpdM) < g.NearM)
                return Band("limit", shot);

            float angle = required;
            if (!reset && previous.HasValue && previous.Value.Shot.HasValue && previous.Value.Shot.Value == shot.Value)
            {
                if (required > previous.Value.AngleDeg + g.ApproachDegS * gapSeconds + 1e-6f)
                    return Band("transition", shot);
                if (required < previous.Value.AngleDeg)
                {
                    angle = previous.Value.AngleDeg - required <= g.DeadbandDeg
                        ? previous.Value.AngleDeg
                        : Mathf.Max(required, previous.Value.AngleDeg - g.RetreatDegS * gapSeconds);
                }
            }

            float zM = DistanceFromVergence(baseAngle + angle, g.IpdM);
            return new SubtitleCuePlan
            {
                InPicture = true,
                Reason = "adapted",
                ZM = zM,
                Disparity = Disparity(zM, g),
                AngleDeg = angle,
                Shot = shot,
                EndMs = cue.EndMs
            };
        }
    }
}
