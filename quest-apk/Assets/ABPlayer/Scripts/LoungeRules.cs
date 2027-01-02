using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text.RegularExpressions;

namespace ABPlayer
{
    internal static class LoungeRules
    {
        internal const int MaxImageBytes = 24 * 1024 * 1024;
        internal const int MaxLyricsBytes = 1024 * 1024;

        internal static string RecognizedSongTitle(string musicTitle) =>
            Regex.Match(musicTitle ?? "", @"^发现《([^《》<>\p{C}]{1,80})》$").Groups[1].Value.Trim();

        internal static LoungeLyrics MatchSyncedLyrics(string title, string videoTitle, int seconds,
            IEnumerable<(string name, string artist, double duration, string lrc)> candidates)
        {
            if (string.IsNullOrWhiteSpace(title) || string.IsNullOrWhiteSpace(videoTitle) || seconds <= 0) return null;
            LoungeLyrics best = null;
            double bestDelta = double.MaxValue;
            foreach (var row in candidates)
            {
                double delta = Math.Abs(row.duration - seconds);
                if (!double.IsFinite(delta) || delta > 2 || delta >= bestDelta ||
                    !string.Equals(title, row.name, StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(row.artist) || !videoTitle.Contains(row.artist, StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(row.lrc)) continue;
                var lyrics = LoungeLyrics.Parse(row.lrc);
                if (lyrics.Lines.Count < 3 || lyrics.Lines[^1].ms > (seconds + 2L) * 1000 ||
                    lyrics.Lines[^1].ms <= lyrics.Lines[0].ms) continue;
                best = lyrics;
                bestDelta = delta;
            }
            return best;
        }
        internal const int MaxEdge = 4096;
        internal const int ComicMaxEdge = 2048;
        internal const int MaxRequests = 5;
        internal const float ComicBaseWidth = 1.92f;
        internal const float ComicBaseHeight = 1.08f;
        internal const float ComicChromeMinScale = 1.0f;
        internal const float ComicChromeMaxScale = 1.45f;
        internal const float ComicSwipeBasePx = 72f;
        internal const float ComicSwipeMinPx = 18f;
        internal const float ComicSwipeReferenceScale = 0.58f;
        internal const float ComicTapDragBasePx = 15f;
        internal const float ComicTapDragMinPx = 5f;
        internal static readonly int[] PagePrefetchOffsets = { 0, 1, -1, 2, -2, 3 };
        internal static readonly int[] WebtoonPrefetchOffsets = { 0, 1, 2, 3, 4, 5, 6, 7, 8, -1, -2, -3 };
        internal static bool InWindow(int index, int current) => index >= current - 2 && index <= current + 3;

        internal static float ResolveComicSwipeThresholdPx(
            float combinedScale,
            float baseThresholdPx = ComicSwipeBasePx,
            float minThresholdPx = ComicSwipeMinPx)
        {
            float safeBase = float.IsFinite(baseThresholdPx) && baseThresholdPx > 0f ? baseThresholdPx : ComicSwipeBasePx;
            float safeMin = float.IsFinite(minThresholdPx) && minThresholdPx > 0f
                ? Math.Min(minThresholdPx, safeBase)
                : Math.Min(ComicSwipeMinPx, safeBase);
            if (!float.IsFinite(combinedScale) || combinedScale <= ComicSwipeReferenceScale)
                return safeBase;
            float scaled = safeBase * (ComicSwipeReferenceScale / combinedScale);
            return scaled < safeMin ? safeMin : scaled;
        }
        internal static bool InComicWindow(int index, int current, bool webtoon) =>
            webtoon ? (index >= current - 3 && index <= current + 8) : InWindow(index, current);

        /// <summary>
        /// Resolves (mode, webtoon, autoDecided) when opening a chapter.
        /// Mode encoding: 0 = auto, 1 = spread, 2 = webtoon, 3 = single.
        /// Preserves the active reading mode across chapters of the same work and restores saved
        /// per-work preference on reopen instead of resetting back to auto-spread.
        /// </summary>
        internal static void ResolveChapterReadingMode(
            bool sameWork,
            int currentMode,
            bool currentWebtoon,
            int savedMode,
            string chapterModeHint,
            out int resolvedMode,
            out bool resolvedWebtoon,
            out bool resolvedAutoDecided)
        {
            int candidate = sameWork ? currentMode : savedMode;
            resolvedMode = candidate >= 0 && candidate <= 3 ? candidate : 0;
            if (resolvedMode == 2)
            {
                resolvedWebtoon = true;
                resolvedAutoDecided = true;
                return;
            }
            if (resolvedMode == 1 || resolvedMode == 3)
            {
                resolvedWebtoon = false;
                resolvedAutoDecided = true;
                return;
            }
            if (chapterModeHint == "webtoon")
            {
                resolvedWebtoon = true;
                resolvedAutoDecided = true;
            }
            else if (chapterModeHint == "page")
            {
                resolvedWebtoon = false;
                resolvedAutoDecided = true;
            }
            else if (sameWork && currentWebtoon)
            {
                resolvedWebtoon = true;
                resolvedAutoDecided = true;
            }
            else
            {
                resolvedWebtoon = false;
                resolvedAutoDecided = false;
            }
        }

        internal static float ComputeWebtoonRemainingHeight(int pageCount, int page, float ratio, Func<int, float> heightOf)
        {
            if (pageCount <= 0 || heightOf == null) return 0f;
            page = Math.Max(0, Math.Min(pageCount - 1, page));
            float clampedRatio = float.IsFinite(ratio) ? Math.Max(0f, Math.Min(1f, ratio)) : 0f;
            float h0 = Math.Max(1f, heightOf(page));
            float remain = (1f - clampedRatio) * h0;
            for (int i = page + 1; i < pageCount; i++)
                remain += Math.Max(1f, heightOf(i));
            return remain;
        }

        /// <summary>
        /// Advances and clamps webtoon scroll position while preventing short tail slices from
        /// leaving an empty gap at the bottom of the viewport. Returns positive overscroll px when
        /// scrolling downward past the chapter end.
        /// </summary>
        internal static float StepWebtoonScroll(
            int pageCount,
            ref int page,
            ref float ratio,
            float delta,
            float viewportHeight,
            Func<int, float> heightOf,
            out bool hitStart,
            out bool hitEnd)
        {
            hitStart = false;
            hitEnd = false;
            if (pageCount <= 0 || heightOf == null) return 0f;
            page = Math.Max(0, Math.Min(pageCount - 1, page));
            float clampedRatio = float.IsFinite(ratio) ? Math.Max(0f, Math.Min(1f, ratio)) : 0f;
            float top = clampedRatio * Math.Max(1f, heightOf(page)) + delta;
            while (top >= Math.Max(1f, heightOf(page)) && page < pageCount - 1)
                top -= Math.Max(1f, heightOf(page++));
            while (top < 0f && page > 0)
                top += Math.Max(1f, heightOf(--page));

            if (page == 0 && top < 0f)
            {
                top = 0f;
                hitStart = true;
            }

            float curH = Math.Max(1f, heightOf(page));
            float remain = Math.Max(0f, curH - top);
            for (int i = page + 1; i < pageCount; i++)
                remain += Math.Max(1f, heightOf(i));

            float overscroll = 0f;
            if (remain < viewportHeight)
            {
                float pullBack = viewportHeight - remain;
                overscroll = Math.Max(0f, pullBack);
                top -= pullBack;
                while (top < 0f && page > 0)
                    top += Math.Max(1f, heightOf(--page));
                if (page == 0 && top < 0f)
                    top = 0f;
                hitEnd = true;
            }
            else if (delta > 0f && remain <= viewportHeight + 0.5f)
            {
                hitEnd = true;
            }

            float finalH = Math.Max(1f, heightOf(page));
            ratio = Math.Max(0f, Math.Min(1f, top / finalH));
            return hitEnd && delta > 0f ? Math.Min(delta, overscroll) : 0f;
        }

        internal static void ComputeComicChromeLayout(
            float readerScale,
            out float chromeWidth,
            out float chromeHeight,
            out float sizeHandleX,
            out float sizeHandleY,
            out float positionBarY)
        {
            float clamped = float.IsFinite(readerScale) ? readerScale : ComicChromeMinScale;
            if (clamped < ComicChromeMinScale) clamped = ComicChromeMinScale;
            else if (clamped > ComicChromeMaxScale) clamped = ComicChromeMaxScale;
            chromeWidth = ComicBaseWidth * clamped;
            chromeHeight = ComicBaseHeight * clamped;
            sizeHandleX = 0.5f * chromeWidth - 0.05f;
            sizeHandleY = -0.5f * chromeHeight - 0.031f;
            positionBarY = -0.5f * chromeHeight - 0.06f;
        }

        internal static bool TryParseRawRgbaHeader(sbyte[] packet, int maxEdge, out int width, out int height, int maxHeight = 0)
        {
            width = height = 0;
            if (packet == null || packet.Length < 12) return false;
            int w = ((byte)packet[0]) | (((byte)packet[1]) << 8) | (((byte)packet[2]) << 16) | (((byte)packet[3]) << 24);
            int h = ((byte)packet[4]) | (((byte)packet[5]) << 8) | (((byte)packet[6]) << 16) | (((byte)packet[7]) << 24);
            if (w <= 0 || h <= 0 || w > maxEdge || h > (maxHeight > 0 ? maxHeight : maxEdge) ||
                (long)w * h > (long)maxEdge * maxEdge) return false;
            long expected = 8L + (long)w * h * 4L;
            if (expected != packet.Length) return false;
            width = w;
            height = h;
            return true;
        }

        internal static int ResolveComicSlideSign(int pageDelta, bool rtl)
        {
            if (pageDelta == 0) return 0;
            int sign = pageDelta > 0 ? 1 : -1;
            return rtl ? -sign : sign;
        }

        internal static float CubicEaseOut(float t)
        {
            if (t <= 0f) return 0f;
            if (t >= 1f) return 1f;
            float u = 1f - t;
            return 1f - u * u * u;
        }

        internal static bool IsTrack(string kind, int count) =>
            string.IsNullOrWhiteSpace(kind) ? count <= 1 : kind.Equals("track", StringComparison.OrdinalIgnoreCase);
        internal static bool IsPicture(string name) =>
            Path.GetExtension(name)?.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp";
        internal static bool IsArchive(string name) =>
            Path.GetExtension(name)?.ToLowerInvariant() is ".zip" or ".cbz";
        internal static bool IsMusic(string name) =>
            Path.GetExtension(name)?.ToLowerInvariant() is ".mp3" or ".flac" or ".m4a" or ".aac" or ".ogg" or ".wav";
        internal static bool IsFile(string name) => IsMusic(name) || IsArchive(name) || IsPicture(name) ||
            name.EndsWith(".lrc", StringComparison.OrdinalIgnoreCase);

        // Compare digit runs by significant length first. Even long catalogue numbers need no conversion to int.
        internal static int Natural(string a, string b)
        {
            int i = 0, j = 0;
            bool Digit(char c) => c >= '0' && c <= '9';
            while (i < a.Length && j < b.Length)
            {
                if (Digit(a[i]) && Digit(b[j]))
                {
                    while (i < a.Length && a[i] == '0') i++;
                    while (j < b.Length && b[j] == '0') j++;
                    int p = i, q = j;
                    while (i < a.Length && Digit(a[i])) i++;
                    while (j < b.Length && Digit(b[j])) j++;
                    int d = (i - p).CompareTo(j - q);
                    if (d == 0) d = string.CompareOrdinal(a, p, b, q, i - p);
                    if (d != 0) return d;
                }
                else
                {
                    int d = char.ToUpperInvariant(a[i++]).CompareTo(char.ToUpperInvariant(b[j++]));
                    if (d != 0) return d;
                }
            }
            int rest = (a.Length - i).CompareTo(b.Length - j);
            return rest != 0 ? rest : string.CompareOrdinal(a, b);
        }

        internal static bool Webtoon(string mode, IEnumerable<float> ratios)
        {
            if (mode == "webtoon") return true;
            if (mode == "page") return false;
            var sample = ratios.Where(r => r > 0 && float.IsFinite(r)).OrderBy(r => r).ToArray();
            int n = sample.Length;
            return n > 0 && (sample[n / 2] + sample[(n - 1) / 2]) * .5f >= 2.2f;
        }

        internal static string PagesPath(string mode, string item, string chapter, int chapterIndex,
            string route, string episodeExtra, string cardExtra)
        {
            string Escape(string value) => Uri.EscapeDataString(value ?? "");
            string extra = string.IsNullOrEmpty(episodeExtra) ? cardExtra : episodeExtra;
            return "/api/v1/modes/" + Escape(mode) + "/pages?id=" + Escape(item)
                + "&chapterId=" + Escape(chapter) + "&chapterIndex=" + chapterIndex.ToString(CultureInfo.InvariantCulture)
                + (string.IsNullOrEmpty(route) ? "" : "&routeId=" + Escape(route))
                + (string.IsNullOrEmpty(extra) ? "" : "&extra=" + Escape(extra));
        }

        internal static bool TryExtractIdjPluginId(string channelId, out string pluginId)
        {
            pluginId = "";
            if (string.IsNullOrEmpty(channelId) || !channelId.StartsWith("p:", StringComparison.Ordinal))
                return false;
            string raw = channelId.Substring(2).Trim();
            if (raw.Length == 0) return false;
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (char.IsWhiteSpace(c) || char.IsControl(c)) return false;
            }
            pluginId = raw;
            return true;
        }

        internal static string PluginAuthPath(string pluginId, bool forceRefresh = false) =>
            "/api/v1/idj/plugins/" + Uri.EscapeDataString(pluginId ?? "") + "/auth" + (forceRefresh ? "?refresh=1" : "");

        internal static string PluginQrStartPath(string pluginId) =>
            "/api/v1/idj/plugins/" + Uri.EscapeDataString(pluginId ?? "") + "/auth/qr/start";

        internal static string PluginQrPollPath(string pluginId, string sessionId) =>
            "/api/v1/idj/plugins/" + Uri.EscapeDataString(pluginId ?? "") + "/auth/qr/poll?sessionId=" + Uri.EscapeDataString(sessionId ?? "");

        internal static string PluginLogoutPath(string pluginId) =>
            "/api/v1/idj/plugins/" + Uri.EscapeDataString(pluginId ?? "") + "/auth/logout";

        internal const string BiliSourceOptionId = "__bili__";
        internal const string BiliSourceOptionLabel = "B站收藏夹";
        internal const string LocalSourceOptionId = "__local__";
        internal const string LocalSourceOptionLabel = "本机目录";

        internal static List<(string id, string label)> BuildFlatSourceTabs(
            bool musicMode,
            IReadOnlyList<(string id, string label)> onlineChannels)
        {
            var tabs = new List<(string id, string label)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (musicMode && seen.Add(BiliSourceOptionId))
                tabs.Add((BiliSourceOptionId, BiliSourceOptionLabel));

            if (onlineChannels != null)
            {
                for (int i = 0; i < onlineChannels.Count; i++)
                {
                    string id = (onlineChannels[i].id ?? "").Trim();
                    string label = (onlineChannels[i].label ?? "").Trim();
                    if (id.Length == 0 ||
                        id == BiliSourceOptionId ||
                        id == LocalSourceOptionId ||
                        id == ComicFavoriteRules.SourceOptionId ||
                        id == "__online__")
                        continue;
                    if (seen.Add(id))
                        tabs.Add((id, label.Length > 0 ? label : id));
                }
            }

            if (seen.Add(LocalSourceOptionId))
                tabs.Add((LocalSourceOptionId, LocalSourceOptionLabel));
            return tabs;
        }

        internal static string ResolveActiveFlatSourceId(
            bool musicMode,
            bool comicFavMode,
            bool biliMode,
            bool localMode,
            string activeOnlineChannelId,
            int onlineChannelCount)
        {
            if (!musicMode && comicFavMode) return "";
            if (musicMode && biliMode) return BiliSourceOptionId;
            if (localMode) return LocalSourceOptionId;
            if (onlineChannelCount > 0 && !string.IsNullOrWhiteSpace(activeOnlineChannelId))
                return activeOnlineChannelId;
            return "";
        }

        internal static bool ShouldExpandRow3(
            bool playlistActive,
            bool comicFavMode,
            bool biliMode,
            bool localMode,
            int localDepth,
            string searchQuery,
            bool hasNonEmptyOnlineFilters)
        {
            if (playlistActive || comicFavMode || biliMode || !string.IsNullOrWhiteSpace(searchQuery))
                return false;
            if (localMode)
                return localDepth > 0;
            return hasNonEmptyOnlineFilters;
        }

        internal static bool IsOnlineMetadataPending(
            bool hasEndpoint,
            bool modesLoaded,
            bool activeModeReady,
            bool channelsLoaded,
            bool metadataFailed)
        {
            if (!hasEndpoint || metadataFailed) return false;
            if (!modesLoaded) return true;
            return activeModeReady && !channelsLoaded;
        }

        internal static string ResolveOnlineStatusHint(
            bool hasEndpoint,
            bool musicMode,
            bool metadataPending,
            bool metadataFailed = false)
        {
            if (!hasEndpoint) return "";
            if (metadataPending)
                return musicMode ? "正在连接插件读取音乐源…" : "正在连接插件读取漫画源…";
            if (metadataFailed)
                return musicMode
                    ? "读取音乐源失败，可点右侧「刷新」重试"
                    : "读取漫画源失败，可点右侧「刷新」重试";
            return musicMode
                ? "尚未启用在线音乐源，可点右侧「订阅管理」导入"
                : "尚未启用在线漫画源，可点右侧「订阅管理」导入";
        }

        internal readonly struct FlatSourceRowPlan
        {
            internal int ShownCount { get; }
            internal bool HasActionButton { get; }
            internal bool IsOverflow { get; }
            internal bool SelectedHidden { get; }
            internal string ActionLabel { get; }
            internal float ActionWidth { get; }

            internal FlatSourceRowPlan(
                int shownCount,
                bool hasActionButton,
                bool isOverflow,
                bool selectedHidden,
                string actionLabel,
                float actionWidth)
            {
                ShownCount = shownCount;
                HasActionButton = hasActionButton;
                IsOverflow = isOverflow;
                SelectedHidden = selectedHidden;
                ActionLabel = actionLabel;
                ActionWidth = actionWidth;
            }
        }

        internal static float MeasureFlatSourceTabWidth(string label, float labelSize) =>
            Math.Max(86f, Math.Min(184f, (label ?? "").Length * labelSize + 30f));

        internal static float MeasureOverflowActionWidth(string label, float labelSize) =>
            Math.Max(102f, Math.Min(176f, (label ?? "").Length * labelSize + 44f));

        internal static FlatSourceRowPlan PlanFlatSourceRow(
            IReadOnlyList<(string id, string label)> sources,
            string activeId,
            float availableWidth,
            float labelSize,
            float gap)
        {
            if (sources == null || sources.Count == 0 || availableWidth <= 0f)
                return default;

            int count = sources.Count;
            var prefixWidths = new float[count + 1];
            for (int i = 0; i < count; i++)
            {
                float w = MeasureFlatSourceTabWidth(sources[i].label, labelSize);
                prefixWidths[i + 1] = prefixWidths[i] + w + (i > 0 ? gap : 0f);
            }

            if (count == 1)
            {
                int shown = prefixWidths[1] <= availableWidth + 4f ? 1 : 0;
                return new FlatSourceRowPlan(shown, false, false, false, "", 0f);
            }

            const float sortWidth = 86f;
            if (prefixWidths[count] + gap + sortWidth <= availableWidth + 4f)
                return new FlatSourceRowPlan(count, true, false, false, "排序", sortWidth);

            int activeIdx = -1;
            if (!string.IsNullOrEmpty(activeId))
            {
                for (int i = 0; i < count; i++)
                {
                    if (string.Equals(sources[i].id, activeId, StringComparison.Ordinal))
                    {
                        activeIdx = i;
                        break;
                    }
                }
            }

            for (int shown = count - 1; shown >= 0; shown--)
            {
                bool selectedHidden = activeIdx >= shown;
                string actionLbl = selectedHidden ? sources[activeIdx].label : "更多";
                float actionW = MeasureOverflowActionWidth(actionLbl, labelSize);
                float usedBeforeAction = shown > 0 ? prefixWidths[shown] + gap : 0f;
                if (usedBeforeAction + actionW <= availableWidth + 4f)
                    return new FlatSourceRowPlan(shown, true, true, selectedHidden, actionLbl, actionW);
            }

            bool fallbackHidden = activeIdx >= 0;
            string fallbackLbl = fallbackHidden ? sources[activeIdx].label : "更多";
            float clampedW = Math.Min(MeasureOverflowActionWidth(fallbackLbl, labelSize), availableWidth);
            bool canShowFallback = clampedW >= 72f;
            return new FlatSourceRowPlan(0, canShowFallback, true, fallbackHidden, fallbackLbl, canShowFallback ? clampedW : 0f);
        }

        internal static string FormatPluginAccountBadge(string nickname, string subtitle)
        {
            string nick = (nickname ?? "").Trim();
            string sub = (subtitle ?? "").Trim();
            bool isVip = sub.IndexOf("VIP", StringComparison.OrdinalIgnoreCase) >= 0;
            if (nick.Length == 0) return isVip ? "✓ VIP" : "✓ 已登录";
            int maxLen = isVip ? 6 : 8;
            if (nick.Length > maxLen) nick = nick.Substring(0, maxLen) + "…";
            return isVip ? $"✓ {nick}·VIP" : $"✓ {nick}";
        }

        internal static string[] ListPages(Stream input)
        {
            using var zip = new ZipArchive(input, ZipArchiveMode.Read);
            var pages = new List<string>();
            foreach (var entry in zip.Entries)
            {
                string name = entry.FullName.Replace('\\', '/');
                if (!IsPicture(name) || name.StartsWith("/") || name.Split('/').Any(
                    p => p.Length == 0 || p.StartsWith(".") || p == "__MACOSX")) continue;
                pages.Add(entry.FullName);
            }
            pages.Sort(Natural);
            return pages.ToArray();
        }

        internal static byte[] ReadPage(Stream input, string name)
        {
            using var zip = new ZipArchive(input, ZipArchiveMode.Read);
            var entry = zip.GetEntry(name);
            if (entry == null) throw new InvalidDataException("漫画页已变动，请重新打开");
            using var data = entry.Open();
            return ReadBytes(data, entry.Length, MaxImageBytes);
        }

        internal static byte[] ReadBytes(Stream input, long length, int limit)
        {
            if (length < 1 || length > limit) throw new InvalidDataException("文件过大或为空");
            var bytes = new byte[(int)length];
            int offset = 0;
            while (offset < bytes.Length)
            {
                int count = input.Read(bytes, offset, bytes.Length - offset);
                if (count <= 0) throw new EndOfStreamException();
                offset += count;
            }
            if (input.ReadByte() != -1) throw new InvalidDataException("文件长度有变动");
            return bytes;
        }
    }

    internal sealed class LoungeLyrics
    {
        internal readonly List<(long ms, string text, string translation)> Lines = new();
        internal readonly List<(long start, long end)> ChorusHints = new();
        static readonly Regex Stamp = new(@"\[(\d{1,4}):([0-5]\d)(?:\.(\d{1,3}))?\]");
        static readonly Regex Offset = new(@"\[offset:\s*([+-]?\d+)\]", RegexOptions.IgnoreCase);
        static readonly Regex ChorusTag = new(@"\[(?:chorus|climax|highlight)\s*:\s*(\d{1,4}):([0-5]\d)(?:\.(\d{1,3}))?\s*[-~–]\s*(\d{1,4}):([0-5]\d)(?:\.(\d{1,3}))?\]", RegexOptions.IgnoreCase);
        internal static LoungeLyrics Parse(string lrc, string translated = null, bool plain = false)
        {
            var result = new LoungeLyrics();
            var translations = new Dictionary<long, string>();
            void Read(string source, bool isTranslation)
            {
                if (string.IsNullOrWhiteSpace(source)) return;
                int.TryParse(Offset.Match(source).Groups[1].Value, out int offset);
                if (!isTranslation)
                {
                    foreach (Match cm in ChorusTag.Matches(source))
                    {
                        long s = int.Parse(cm.Groups[1].Value) * 60000L + int.Parse(cm.Groups[2].Value) * 1000L
                            + int.Parse(cm.Groups[3].Value.PadRight(3, '0')) - offset;
                        long e = int.Parse(cm.Groups[4].Value) * 60000L + int.Parse(cm.Groups[5].Value) * 1000L
                            + int.Parse(cm.Groups[6].Value.PadRight(3, '0')) - offset;
                        if (e > s + 2000L) result.ChorusHints.Add((Math.Max(0L, s), Math.Max(0L, e)));
                    }
                }
                foreach (string row in source.TrimStart('\uFEFF').Split('\n'))
                {
                    var matches = Stamp.Matches(row);
                    string text = Stamp.Replace(row, "").Trim();
                    if (text.Length == 0) continue;
                    foreach (Match match in matches)
                    {
                        long ms = int.Parse(match.Groups[1].Value) * 60000L + int.Parse(match.Groups[2].Value) * 1000L
                            + int.Parse(match.Groups[3].Value.PadRight(3, '0')) - offset;
                        if (isTranslation) translations[ms] = text;
                        else result.Lines.Add((ms, text, translations.TryGetValue(ms, out var trans) ? trans : ""));
                    }
                }
            }
            if (!plain)
            {
                Read(translated, true);
                Read(lrc, false);
            }
            result.Lines.Sort((a, b) => a.ms.CompareTo(b.ms));
            result.ChorusHints.Sort((a, b) => a.start.CompareTo(b.start));
            if (result.Lines.Count == 0 && !string.IsNullOrWhiteSpace(lrc))
                result.Lines.Add((0, lrc.Trim(), ""));
            return result;
        }

        internal int IndexAt(long ms)
        {
            int lo = 0, hi = Lines.Count;
            while (lo < hi)
            {
                int mid = (lo + hi) / 2;
                if (Lines[mid].ms <= ms) lo = mid + 1;
                else hi = mid;
            }
            return lo - 1;
        }
    }
}
