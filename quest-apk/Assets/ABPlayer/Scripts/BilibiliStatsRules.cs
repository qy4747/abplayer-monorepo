using System;
using System.Collections.Generic;
using System.Globalization;

namespace ABPlayer
{
    public sealed class BilibiliMediaStats
    {
        public long Views = -1;
        public long Danmaku = -1;
        public long Replies = -1;
        public long Likes = -1;
        public long Coins = -1;
        public long Favorites = -1;
        public long Shares = -1;
        public long PubDateUtc;
        public string ViewsText = "";
        public string DanmakuText = "";
        public string ScoreText = "";
        public bool IsLive;
        public bool IsLiveWatched;
        public bool IsPgc;
        public int Revision;

        public bool HasAny =>
            Views >= 0 || Danmaku >= 0 || Replies >= 0 || Likes >= 0 ||
            Coins >= 0 || Favorites >= 0 || Shares >= 0 || PubDateUtc > 0 ||
            !string.IsNullOrWhiteSpace(ViewsText) ||
            !string.IsNullOrWhiteSpace(DanmakuText) ||
            !string.IsNullOrWhiteSpace(ScoreText);

        public BilibiliMediaStats Clone() => new BilibiliMediaStats
        {
            Views = Views,
            Danmaku = Danmaku,
            Replies = Replies,
            Likes = Likes,
            Coins = Coins,
            Favorites = Favorites,
            Shares = Shares,
            PubDateUtc = PubDateUtc,
            ViewsText = ViewsText ?? "",
            DanmakuText = DanmakuText ?? "",
            ScoreText = ScoreText ?? "",
            IsLive = IsLive,
            IsLiveWatched = IsLiveWatched,
            IsPgc = IsPgc,
            Revision = Revision
        };

        public bool MergeFrom(BilibiliMediaStats source)
        {
            if (source == null) return false;
            bool changed = false;
            if (source.Views >= 0 && source.Views != Views) { Views = source.Views; changed = true; }
            if (source.Danmaku >= 0 && source.Danmaku != Danmaku) { Danmaku = source.Danmaku; changed = true; }
            if (source.Replies >= 0 && source.Replies != Replies) { Replies = source.Replies; changed = true; }
            if (source.Likes >= 0 && source.Likes != Likes) { Likes = source.Likes; changed = true; }
            if (source.Coins >= 0 && source.Coins != Coins) { Coins = source.Coins; changed = true; }
            if (source.Favorites >= 0 && source.Favorites != Favorites) { Favorites = source.Favorites; changed = true; }
            if (source.Shares >= 0 && source.Shares != Shares) { Shares = source.Shares; changed = true; }
            if (source.PubDateUtc > 0 && source.PubDateUtc != PubDateUtc) { PubDateUtc = source.PubDateUtc; changed = true; }
            if (!string.IsNullOrWhiteSpace(source.ViewsText) && !string.Equals(source.ViewsText, ViewsText, StringComparison.Ordinal))
            {
                ViewsText = source.ViewsText.Trim();
                changed = true;
            }
            if (!string.IsNullOrWhiteSpace(source.DanmakuText) && !string.Equals(source.DanmakuText, DanmakuText, StringComparison.Ordinal))
            {
                DanmakuText = source.DanmakuText.Trim();
                changed = true;
            }
            if (!string.IsNullOrWhiteSpace(source.ScoreText) && !string.Equals(source.ScoreText, ScoreText, StringComparison.Ordinal))
            {
                ScoreText = source.ScoreText.Trim();
                changed = true;
            }
            if (source.IsLive && !IsLive) { IsLive = true; changed = true; }
            if (source.IsLiveWatched && !IsLiveWatched) { IsLiveWatched = true; changed = true; }
            if (source.IsPgc && !IsPgc) { IsPgc = true; changed = true; }
            if (changed) Revision++;
            return changed;
        }
    }

    /// <summary>
    /// Pure formatting and parsing helpers for Bilibili engagement statistics across
    /// catalog cards, playback toolbar comment counters, and detail drawer summaries.
    /// </summary>
    public static class BilibiliStatsRules
    {
        public static bool TryParseCount(string raw, out long value)
        {
            value = -1;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim();
            if (s == "-" || s == "--") return false;
            if (long.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed) && parsed >= 0)
            {
                value = parsed;
                return true;
            }
            return false;
        }

        public static string FormatCount(long count)
        {
            if (count < 0) return "";
            if (count < 10_000L)
                return count.ToString(CultureInfo.InvariantCulture);
            if (count < 100_000_000L)
            {
                if (count >= 10_000_000L)
                    return (count / 10_000L).ToString(CultureInfo.InvariantCulture) + "万";
                long tenths = count / 1_000L;
                long whole = tenths / 10L;
                long frac = tenths % 10L;
                return frac == 0L
                    ? whole.ToString(CultureInfo.InvariantCulture) + "万"
                    : string.Concat(whole.ToString(CultureInfo.InvariantCulture), ".", frac.ToString(CultureInfo.InvariantCulture), "万");
            }
            long yiTenths = count / 10_000_000L;
            long yiWhole = yiTenths / 10L;
            long yiFrac = yiTenths % 10L;
            return yiFrac == 0L
                ? yiWhole.ToString(CultureInfo.InvariantCulture) + "亿"
                : string.Concat(yiWhole.ToString(CultureInfo.InvariantCulture), ".", yiFrac.ToString(CultureInfo.InvariantCulture), "亿");
        }

        public static string FormatCountOrText(long count, string fallbackText)
        {
            if (count >= 0) return FormatCount(count);
            return NormalizeFormattedCount(fallbackText);
        }

        public static string NormalizeFormattedCount(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = raw.Trim();
            if (s == "-" || s == "--") return "";
            if (TryParseCount(s, out long parsed))
                return FormatCount(parsed);
            return s;
        }

        public static string FormatPgcOrderLabel(long views, string rawOrder)
        {
            if (views >= 0)
                return FormatCount(views) + "播放";
            if (string.IsNullOrWhiteSpace(rawOrder)) return "";
            string s = rawOrder.Trim();
            if (s == "-" || s == "--") return "";
            if (s.EndsWith("次播放", StringComparison.Ordinal))
                return s.Substring(0, s.Length - 3) + "播放";
            if (s.EndsWith("播放", StringComparison.Ordinal) ||
                s.Contains("追番", StringComparison.Ordinal) ||
                s.Contains("追剧", StringComparison.Ordinal) ||
                s.Contains("看过", StringComparison.Ordinal))
                return s;
            if (TryParseCount(s, out long parsed))
                return FormatCount(parsed) + "播放";
            return s;
        }

        public static string FormatScoreLabel(string rawScore)
        {
            if (string.IsNullOrWhiteSpace(rawScore)) return "";
            string s = rawScore.Trim();
            if (s == "-" || s == "--") return "";
            if (s.EndsWith("分", StringComparison.Ordinal))
                s = s.Substring(0, s.Length - 1).Trim();
            if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out double score))
            {
                if (score <= 0d) return "";
                return score.ToString("0.0", CultureInfo.InvariantCulture) + "分";
            }
            return "";
        }

        /// <summary>
        /// Compact single-line badge shown at the bottom-left of a Bilibili catalog cover.
        /// Mirrors Bilibili's own feed cards: views + danmaku for UGC, views + score for PGC,
        /// watched/popularity count for live streams.
        /// </summary>
        public static string FormatCardOverlay(BilibiliMediaStats stats)
        {
            if (stats == null) return "";

            if (stats.IsLive)
            {
                if (stats.IsLiveWatched)
                {
                    string watched = FormatLiveMetric(stats.Views, stats.ViewsText);
                    return watched.Length > 0 ? watched + "看过" : "";
                }
                string online = FormatLiveMetric(stats.Views, stats.ViewsText);
                return online.Length > 0 ? online + "人气" : "";
            }

            if (stats.IsPgc)
            {
                string order = FormatPgcOrderLabel(stats.Views, stats.ViewsText);
                string score = FormatScoreLabel(stats.ScoreText);
                if (order.Length > 0 && score.Length > 0) return order + " · " + score;
                if (order.Length > 0)
                {
                    string dm = FormatCountOrText(stats.Danmaku, stats.DanmakuText);
                    return dm.Length > 0 ? order + " · " + dm + "弹幕" : order;
                }
                return score;
            }

            string views = FormatCountOrText(stats.Views, stats.ViewsText);
            string danmaku = FormatCountOrText(stats.Danmaku, stats.DanmakuText);
            if (views.Length > 0 && danmaku.Length > 0)
                return views + "播放 · " + danmaku + "弹幕";
            if (views.Length > 0)
                return views + "播放";
            if (danmaku.Length > 0)
                return danmaku + "弹幕";
            return "";
        }

        static string FormatLiveMetric(long numeric, string text)
        {
            string normalized = NormalizeFormattedCount(text);
            if (normalized.Length > 0 && normalized != "0")
                return normalized;
            return numeric > 0 ? FormatCount(numeric) : "";
        }

        public static string FormatCommentsButtonLabel(BilibiliMediaStats stats)
        {
            if (stats != null && stats.Replies > 0)
                return "评论 " + FormatCount(stats.Replies);
            return "评论";
        }

        /// <summary>
        /// Builds structured summary lines for the playback drawer's introduction tab.
        /// Returns 0 to 3 lines: primary metrics (views/danmaku/replies or score),
        /// engagement metrics (likes/coins/favorites/shares), and publish timestamp.
        /// </summary>
        public static List<string> FormatIntroSummaryLines(BilibiliMediaStats stats, TimeSpan? localUtcOffset = null)
        {
            var lines = new List<string>(3);
            if (stats == null) return lines;

            var primary = new List<string>(4);
            if (stats.IsPgc)
            {
                string order = FormatPgcOrderLabel(stats.Views, stats.ViewsText);
                if (order.Length > 0) primary.Add(order);
                string dm = FormatCountOrText(stats.Danmaku, stats.DanmakuText);
                if (dm.Length > 0) primary.Add(dm + "弹幕");
                if (stats.Replies >= 0) primary.Add(FormatCount(stats.Replies) + "评论");
                string score = FormatScoreLabel(stats.ScoreText);
                if (score.Length > 0) primary.Add("评分 " + score);
            }
            else if (stats.IsLive)
            {
                string metric = FormatCardOverlay(stats);
                if (metric.Length > 0) primary.Add(metric);
            }
            else
            {
                string views = FormatCountOrText(stats.Views, stats.ViewsText);
                if (views.Length > 0) primary.Add(views + "播放");
                string dm = FormatCountOrText(stats.Danmaku, stats.DanmakuText);
                if (dm.Length > 0) primary.Add(dm + "弹幕");
                if (stats.Replies >= 0) primary.Add(FormatCount(stats.Replies) + "评论");
            }
            if (primary.Count > 0)
                lines.Add(string.Join("  ·  ", primary));

            var engagement = new List<string>(4);
            if (stats.Likes >= 0) engagement.Add(FormatCount(stats.Likes) + "赞");
            if (stats.Coins >= 0) engagement.Add(FormatCount(stats.Coins) + "投币");
            if (stats.Favorites >= 0) engagement.Add(FormatCount(stats.Favorites) + "收藏");
            if (stats.Shares >= 0) engagement.Add(FormatCount(stats.Shares) + "分享");
            if (engagement.Count > 0)
                lines.Add(string.Join("  ·  ", engagement));

            if (stats.PubDateUtc > 0)
            {
                try
                {
                    var utc = DateTimeOffset.FromUnixTimeSeconds(stats.PubDateUtc);
                    var display = localUtcOffset.HasValue ? utc.ToOffset(localUtcOffset.Value) : utc.ToLocalTime();
                    lines.Add("发布于 " + display.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
                }
                catch (ArgumentOutOfRangeException)
                {
                    // Ignore malformed timestamps outside DateTimeOffset bounds.
                }
            }

            return lines;
        }
    }
}
