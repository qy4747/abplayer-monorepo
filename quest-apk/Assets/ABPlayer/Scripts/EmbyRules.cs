using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ABPlayer
{
    /// <summary>
    /// Pure, Unity-free (.NET Standard 2.1) helpers for Emby and Jellyfin compatibility.
    /// </summary>
    public static class EmbyRules
    {
        public const long TicksPerSecond = 10_000_000L;
        public const long TicksPerMillisecond = 10_000L;

        public static long TicksToMs(long ticks) => ticks <= 0 ? 0L : ticks / TicksPerMillisecond;

        public static double TicksToSeconds(long ticks) => ticks <= 0 ? 0d : (double)ticks / TicksPerSecond;

        public static long MsToTicks(long ms) => ms <= 0 ? 0L : ms * TicksPerMillisecond;

        public static string SanitizeHeaderToken(string value, string fallback = "ABPlayer")
        {
            if (string.IsNullOrWhiteSpace(value)) return fallback;
            var sb = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c < 0x20 || c >= 0x7f || c == '"' || c == '\\' || c == ',') continue;
                sb.Append(c);
            }
            string cleaned = sb.ToString().Trim();
            return cleaned.Length > 0 ? cleaned : fallback;
        }

        public static string BuildAuthorizationHeader(
            string client, string device, string deviceId, string version, string token = "")
        {
            var sb = new StringBuilder("MediaBrowser ");
            sb.Append("Client=\"").Append(SanitizeHeaderToken(client, "ABPlayer")).Append("\", ");
            sb.Append("Device=\"").Append(SanitizeHeaderToken(device, "Quest")).Append("\", ");
            sb.Append("DeviceId=\"").Append(SanitizeHeaderToken(deviceId, "abplayer-device")).Append("\", ");
            sb.Append("Version=\"").Append(SanitizeHeaderToken(version, "1.0.0")).Append('"');
            if (!string.IsNullOrWhiteSpace(token))
            {
                string cleanToken = SanitizeHeaderToken(token, "");
                if (cleanToken.Length > 0)
                    sb.Append(", Token=\"").Append(cleanToken).Append('"');
            }
            return sb.ToString();
        }

        public static string BuildEndpointUrl(string baseUrl, string relativePath)
        {
            if (!RemoteMediaRules.TryNormalizeBaseUrl(baseUrl, out string normBase)) return "";
            string rel = (relativePath ?? "").Trim();
            if (rel.Length == 0) return normBase;
            if (!rel.StartsWith("/", StringComparison.Ordinal)) rel = "/" + rel;
            return normBase + rel;
        }

        public static string BuildPrimaryImageUrl(string baseUrl, string itemId, string tag = "", int maxWidth = 480)
        {
            if (string.IsNullOrWhiteSpace(itemId)) return "";
            string url = BuildEndpointUrl(baseUrl, "/Items/" + Uri.EscapeDataString(itemId.Trim()) +
                "/Images/Primary?format=jpg&quality=88&maxWidth=" +
                Math.Max(64, maxWidth).ToString(CultureInfo.InvariantCulture));
            if (url.Length == 0) return "";
            if (!string.IsNullOrWhiteSpace(tag))
                url += "&tag=" + Uri.EscapeDataString(tag.Trim());
            return url;
        }

        public static string BuildThumbOrPrimaryImageUrl(string baseUrl, string itemId, string thumbTag, string primaryTag, int maxWidth = 640)
        {
            if (!string.IsNullOrWhiteSpace(thumbTag))
            {
                string url = BuildEndpointUrl(baseUrl, "/Items/" + Uri.EscapeDataString(itemId.Trim()) +
                    "/Images/Thumb?format=jpg&quality=88&maxWidth=" +
                    Math.Max(64, maxWidth).ToString(CultureInfo.InvariantCulture));
                if (url.Length > 0) return url + "&tag=" + Uri.EscapeDataString(thumbTag.Trim());
            }
            return BuildPrimaryImageUrl(baseUrl, itemId, primaryTag, maxWidth);
        }

        public static string BuildBackdropImageUrl(string baseUrl, string itemId, string tag = "", int maxWidth = 1280)
        {
            if (string.IsNullOrWhiteSpace(itemId)) return "";
            string url = BuildEndpointUrl(baseUrl, "/Items/" + Uri.EscapeDataString(itemId.Trim()) +
                "/Images/Backdrop/0?format=jpg&quality=85&maxWidth=" +
                Math.Max(128, maxWidth).ToString(CultureInfo.InvariantCulture));
            if (url.Length == 0) return "";
            if (!string.IsNullOrWhiteSpace(tag))
                url += "&tag=" + Uri.EscapeDataString(tag.Trim());
            return url;
        }

        public static string BuildChapterImageUrl(string baseUrl, string itemId, int chapterIndex, string imageTag = "", int maxWidth = 480)
        {
            if (string.IsNullOrWhiteSpace(itemId) || chapterIndex < 0) return "";
            string url = BuildEndpointUrl(baseUrl, "/Items/" + Uri.EscapeDataString(itemId.Trim()) +
                "/Images/Chapter/" + chapterIndex.ToString(CultureInfo.InvariantCulture) +
                "?format=jpg&quality=88&maxWidth=" +
                Math.Max(64, maxWidth).ToString(CultureInfo.InvariantCulture));
            if (url.Length == 0) return "";
            if (!string.IsNullOrWhiteSpace(imageTag))
                url += "&tag=" + Uri.EscapeDataString(imageTag.Trim());
            return url;
        }

        public static string BuildTrickplayTileUrl(string baseUrl, string itemId, int width, int tileIndex, string mediaSourceId = "")
        {
            if (string.IsNullOrWhiteSpace(itemId) || width <= 0 || tileIndex < 0) return "";
            string rel = "/Videos/" + Uri.EscapeDataString(itemId.Trim()) +
                "/Trickplay/" + width.ToString(CultureInfo.InvariantCulture) +
                "/" + tileIndex.ToString(CultureInfo.InvariantCulture) + ".jpg";
            if (!string.IsNullOrWhiteSpace(mediaSourceId))
                rel += "?mediaSourceId=" + Uri.EscapeDataString(mediaSourceId.Trim());
            return BuildEndpointUrl(baseUrl, rel);
        }

        public static string BuildBifUrl(string baseUrl, string itemId, int width = 320, string mediaSourceId = "")
        {
            if (string.IsNullOrWhiteSpace(itemId)) return "";
            int safeWidth = Math.Max(64, width);
            string rel = "/Videos/" + Uri.EscapeDataString(itemId.Trim()) +
                "/index.bif?width=" + safeWidth.ToString(CultureInfo.InvariantCulture);
            if (!string.IsNullOrWhiteSpace(mediaSourceId))
                rel += "&mediaSourceId=" + Uri.EscapeDataString(mediaSourceId.Trim());
            return BuildEndpointUrl(baseUrl, rel);
        }

        public static string ResolveEmbyPlayUrl(string baseUrl, string rawUrl)
        {
            if (string.IsNullOrWhiteSpace(rawUrl)) return "";
            string trimmed = rawUrl.Trim();
            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                return trimmed;
            if (!trimmed.StartsWith("/", StringComparison.Ordinal)) return "";
            if (!RemoteMediaRules.TryNormalizeBaseUrl(baseUrl, out string normBase)) return "";
            // Emby transcoding URLs may already include the reverse-proxy subpath.
            if (Uri.TryCreate(normBase, UriKind.Absolute, out var baseUri))
            {
                string basePath = baseUri.AbsolutePath.TrimEnd('/');
                if (!string.IsNullOrEmpty(basePath) &&
                    trimmed.StartsWith(basePath + "/", StringComparison.Ordinal))
                    return baseUri.GetLeftPart(UriPartial.Authority) + trimmed;
            }
            return normBase + trimmed;
        }

        public static bool MapVideo3DFormat(string video3DFormat, out string projection, out string layout)
        {
            projection = "flat";
            layout = "mono";
            if (string.IsNullOrWhiteSpace(video3DFormat)) return false;
            string f = video3DFormat.Trim().ToLowerInvariant();
            if (f == "halfsidebyside" || f == "fullsidebyside" || f == "sbs" || f == "mvc")
            {
                layout = "sbs";
                return true;
            }
            if (f == "halftopandbottom" || f == "fulltopandbottom" || f == "tab" || f == "ou")
            {
                layout = "tb";
                return true;
            }
            return false;
        }

        public static string InferSubtitleMimeType(string codecOrExt)
        {
            string c = (codecOrExt ?? "").Trim().TrimStart('.').ToLowerInvariant();
            if (c == "srt" || c == "subrip") return "application/x-subrip";
            if (c == "vtt" || c == "webvtt") return "text/vtt";
            if (c == "ass" || c == "ssa") return "text/x-ssa";
            if (c == "ttml" || c == "dfxp") return "application/ttml+xml";
            return "";
        }

        public static bool IsPortraitCollectionType(string collectionType)
        {
            string c = (collectionType ?? "").Trim().ToLowerInvariant();
            return c == "movies" || c == "tvshows" || c == "boxsets" || c == "anime";
        }

        public static int PickDefaultSeasonIndex(IReadOnlyList<int> seasonIndexNumbers)
        {
            if (seasonIndexNumbers == null || seasonIndexNumbers.Count == 0) return 0;
            for (int i = 0; i < seasonIndexNumbers.Count; i++)
                if (seasonIndexNumbers[i] > 0) return i;
            return 0;
        }

        public static string FormatEpisodeShortLabel(int indexNumber, int indexNumberEnd, string name, int fallbackOrdinal)
        {
            if (indexNumber > 0)
                return indexNumberEnd > indexNumber ? $"第{indexNumber}-{indexNumberEnd}集" : $"第{indexNumber}集";
            string trimmed = (name ?? "").Trim();
            if (trimmed.Length > 0)
                return trimmed.Length > 8 ? trimmed.Substring(0, 8) + "…" : trimmed;
            return $"SP {Math.Max(1, fallbackOrdinal)}";
        }

        public static string FormatEpisodePartLabel(int seasonNumber, int indexNumber, int indexNumberEnd, string name, int fallbackOrdinal)
        {
            string trimmed = (name ?? "").Trim();
            if (indexNumber > 0)
            {
                string epTag = indexNumberEnd > indexNumber ? $"第{indexNumber}-{indexNumberEnd}集" : $"第{indexNumber}集";
                if (trimmed.Length == 0 || string.Equals(trimmed, epTag, StringComparison.OrdinalIgnoreCase))
                    return epTag;
                return epTag + " " + trimmed;
            }
            string spPrefix = seasonNumber == 0 ? "SP" : $"P{Math.Max(1, fallbackOrdinal)}";
            return trimmed.Length > 0 ? spPrefix + " " + trimmed : spPrefix;
        }

        public static string FormatEpisodeSubhead(string seriesName, int seasonNumber, int indexNumber, int indexNumberEnd)
        {
            string s = (seriesName ?? "").Trim();
            string epTag = "";
            if (seasonNumber > 0 && indexNumber > 0)
                epTag = indexNumberEnd > indexNumber
                    ? $"S{seasonNumber:00}E{indexNumber:00}-E{indexNumberEnd:00}"
                    : $"S{seasonNumber:00}E{indexNumber:00}";
            else if (indexNumber > 0)
                epTag = indexNumberEnd > indexNumber ? $"第{indexNumber}-{indexNumberEnd}集" : $"第{indexNumber}集";
            if (s.Length > 0 && epTag.Length > 0) return $"{s} · {epTag}";
            return s.Length > 0 ? s : epTag;
        }
    }
}
