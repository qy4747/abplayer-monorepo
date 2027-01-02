using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ABPlayer
{
    public enum ComicFavoriteKind
    {
        Online = 0,
        LoungeLocal = 1,
        DeviceArchive = 2,
        DeviceImageFolder = 3,
    }

    public sealed class ComicFavoriteEntry
    {
        public ComicFavoriteKind Kind;
        public string Key = "";
        public string Title = "";
        public string Author = "";
        public string SourceLabel = "";
        public string Cover = "";
        public string EndpointId = "";
        public string EndpointName = "";
        public string ModeId = "";
        public string ItemId = "";
        public string ExtraJson = "";
        public string LocalPath = "";
        public string DeviceUri = "";
        public string ContentUri = "";
        public string FolderKey = "";
        public List<string> PageUris;
        public long SavedAtUtcMs;

        public ComicFavoriteEntry Clone()
        {
            var copy = (ComicFavoriteEntry)MemberwiseClone();
            if (PageUris != null)
                copy.PageUris = new List<string>(PageUris);
            return copy;
        }
    }

    public static class ComicFavoriteRules
    {
        public const string PrefsKey = "ABPlayer.Lounge.ComicFavorites.v1";
        public const string SourceOptionId = "__comic_fav__";
        public const string SourceOptionLabel = "机内收藏";
        public const int MaxFavorites = 200;
        public const int MaxStoredPageUris = 400;
        const string FormatHeader = "#abp-comic-fav-v1";

        public static string NormalizePathKey(string rawPath)
        {
            if (string.IsNullOrWhiteSpace(rawPath)) return "";
            string s = rawPath.Trim().Replace('\\', '/');
            while (s.Contains("//", StringComparison.Ordinal))
                s = s.Replace("//", "/", StringComparison.Ordinal);
            if (s.Length > 1 && !(s.Length == 3 && char.IsLetter(s[0]) && s[1] == ':' && s[2] == '/'))
                s = s.TrimEnd('/');
            if (s.Length >= 2 && char.IsLetter(s[0]) && s[1] == ':')
                s = char.ToUpperInvariant(s[0]) + s.Substring(1);
            return s;
        }

        public static string BuildCanonicalKey(ComicFavoriteEntry entry)
        {
            if (entry == null) return "";
            switch (entry.Kind)
            {
                case ComicFavoriteKind.Online:
                {
                    string ep = (entry.EndpointId ?? "").Trim();
                    string mode = (entry.ModeId ?? "").Trim();
                    string item = (entry.ItemId ?? "").Trim();
                    if (ep.Length == 0 || mode.Length == 0 || item.Length == 0) return "";
                    return "online|" + ep + "|" + mode + "|" + item;
                }
                case ComicFavoriteKind.LoungeLocal:
                {
                    string path = NormalizePathKey(entry.LocalPath);
                    return path.Length == 0 ? "" : "lounge_local|" + path;
                }
                case ComicFavoriteKind.DeviceArchive:
                {
                    string path = NormalizePathKey(entry.LocalPath);
                    if (path.Length > 0) return "device_archive|" + path;
                    string uri = !string.IsNullOrWhiteSpace(entry.ContentUri)
                        ? entry.ContentUri.Trim()
                        : (entry.DeviceUri ?? "").Trim();
                    return uri.Length == 0 ? "" : "device_archive|" + uri;
                }
                case ComicFavoriteKind.DeviceImageFolder:
                {
                    string path = NormalizePathKey(entry.LocalPath);
                    if (path.Length > 0) return "device_images|" + path;
                    string fk = (entry.FolderKey ?? "").Trim();
                    return fk.Length == 0 ? "" : "device_images|" + fk;
                }
                default:
                    return "";
            }
        }

        public static bool TryNormalizeEntry(ComicFavoriteEntry raw, out ComicFavoriteEntry normalized)
        {
            normalized = null;
            if (raw == null) return false;
            string key = BuildCanonicalKey(raw);
            if (key.Length == 0) return false;

            string title = CleanSingleLine(raw.Title, 120);
            if (title.Length == 0)
                title = CleanSingleLine(raw.ItemId, 80);
            if (title.Length == 0)
                title = "未命名漫画";

            var clean = raw.Clone();
            clean.Key = key;
            clean.Title = title;
            clean.Author = CleanSingleLine(raw.Author, 80);
            clean.SourceLabel = CleanSingleLine(raw.SourceLabel, 48);
            clean.Cover = (raw.Cover ?? "").Trim();
            clean.EndpointId = (raw.EndpointId ?? "").Trim();
            clean.EndpointName = CleanSingleLine(raw.EndpointName, 48);
            clean.ModeId = (raw.ModeId ?? "").Trim();
            clean.ItemId = (raw.ItemId ?? "").Trim();
            clean.ExtraJson = (raw.ExtraJson ?? "").Trim();
            clean.LocalPath = (raw.LocalPath ?? "").Trim();
            clean.DeviceUri = (raw.DeviceUri ?? "").Trim();
            clean.ContentUri = (raw.ContentUri ?? "").Trim();
            clean.FolderKey = (raw.FolderKey ?? "").Trim();
            if (clean.PageUris != null)
            {
                var pages = new List<string>(Math.Min(clean.PageUris.Count, MaxStoredPageUris));
                for (int i = 0; i < clean.PageUris.Count && pages.Count < MaxStoredPageUris; i++)
                {
                    string u = (clean.PageUris[i] ?? "").Trim();
                    if (u.Length > 0) pages.Add(u);
                }
                clean.PageUris = pages.Count > 0 ? pages : null;
            }
            normalized = clean;
            return true;
        }

        public static ComicFavoriteEntry CreateOnlineEntry(
            string endpointId,
            string endpointName,
            string endpointOrigin,
            string endpointMediaOrigin,
            string modeId,
            string sourceLabel,
            string itemId,
            string title,
            string author,
            string rawCoverUrl,
            string extraJson)
        {
            var entry = new ComicFavoriteEntry
            {
                Kind = ComicFavoriteKind.Online,
                EndpointId = endpointId ?? "",
                EndpointName = endpointName ?? "",
                ModeId = modeId ?? "",
                SourceLabel = string.IsNullOrWhiteSpace(sourceLabel) ? (endpointName ?? "") : sourceLabel,
                ItemId = itemId ?? "",
                Title = title ?? "",
                Author = author ?? "",
                Cover = DehydrateEndpointCover(rawCoverUrl, endpointOrigin, endpointMediaOrigin),
                ExtraJson = extraJson ?? ""
            };
            entry.Key = BuildCanonicalKey(entry);
            return entry;
        }

        public static ComicFavoriteEntry CreateLoungeLocalEntry(string folderPath, string title, string coverPathOrUrl)
        {
            var entry = new ComicFavoriteEntry
            {
                Kind = ComicFavoriteKind.LoungeLocal,
                LocalPath = folderPath ?? "",
                Title = string.IsNullOrWhiteSpace(title) ? "本机漫画" : title,
                SourceLabel = "本机目录",
                Cover = coverPathOrUrl ?? ""
            };
            entry.Key = BuildCanonicalKey(entry);
            return entry;
        }

        public static ComicFavoriteEntry CreateDeviceArchiveEntry(
            string localPath,
            string contentUri,
            string deviceUri,
            string title,
            string folderAuthor)
        {
            var entry = new ComicFavoriteEntry
            {
                Kind = ComicFavoriteKind.DeviceArchive,
                LocalPath = localPath ?? "",
                ContentUri = contentUri ?? "",
                DeviceUri = deviceUri ?? "",
                Title = string.IsNullOrWhiteSpace(title) ? "本地漫画包" : title,
                Author = string.IsNullOrWhiteSpace(folderAuthor) ? "" : folderAuthor,
                SourceLabel = "头显本地"
            };
            entry.Key = BuildCanonicalKey(entry);
            return entry;
        }

        public static ComicFavoriteEntry CreateDeviceImageFolderEntry(
            string localFolderPath,
            string folderKey,
            string title,
            string coverPathOrUri,
            IReadOnlyList<string> fallbackPageUris = null)
        {
            List<string> pages = null;
            if (string.IsNullOrWhiteSpace(localFolderPath) && fallbackPageUris != null && fallbackPageUris.Count > 0)
            {
                pages = new List<string>(Math.Min(fallbackPageUris.Count, MaxStoredPageUris));
                for (int i = 0; i < fallbackPageUris.Count && pages.Count < MaxStoredPageUris; i++)
                {
                    string u = (fallbackPageUris[i] ?? "").Trim();
                    if (u.Length > 0) pages.Add(u);
                }
            }
            var entry = new ComicFavoriteEntry
            {
                Kind = ComicFavoriteKind.DeviceImageFolder,
                LocalPath = localFolderPath ?? "",
                FolderKey = folderKey ?? "",
                Title = string.IsNullOrWhiteSpace(title) ? "头显本地图片" : title,
                SourceLabel = "头显本地",
                Cover = coverPathOrUri ?? "",
                PageUris = pages
            };
            entry.Key = BuildCanonicalKey(entry);
            return entry;
        }

        /// <summary>
        /// Strips endpoint-specific authority (ephemeral localhost port or LAN IP) from plugin-proxied
        /// cover URLs so covers remain valid across LocalBoundService restarts and Wi-Fi changes.
        /// External CDN URLs are preserved verbatim.
        /// </summary>
        public static string DehydrateEndpointCover(string rawCoverUrl, string endpointOrigin, string endpointMediaOrigin) =>
            ExternalSourceRules.DehydrateBookmarkMediaUrl(rawCoverUrl, endpointOrigin, endpointMediaOrigin);

        public static string RehydrateCover(ComicFavoriteEntry entry, string liveOrigin, string liveMediaOrigin)
        {
            if (entry == null) return "";
            string raw = (entry.Cover ?? "").Trim();
            if (raw.Length == 0) return "";

            if (entry.Kind == ComicFavoriteKind.Online)
                return ExternalSourceRules.RehydrateBookmarkMediaUrl(raw, liveOrigin, liveMediaOrigin);

            return ToLocalCoverUri(raw);
        }

        public static string ToLocalCoverUri(string rawPathOrUri)
        {
            string s = (rawPathOrUri ?? "").Trim();
            if (s.Length == 0) return "";
            if (s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ||
                s.StartsWith("content://", StringComparison.OrdinalIgnoreCase))
            {
                return s;
            }
            if (s.StartsWith("/", StringComparison.Ordinal))
            {
                string[] parts = s.Split('/', StringSplitOptions.RemoveEmptyEntries);
                var sb = new StringBuilder("file://");
                for (int i = 0; i < parts.Length; i++)
                    sb.Append('/').Append(Uri.EscapeDataString(parts[i]));
                return sb.ToString();
            }
            if (s.Length >= 3 && char.IsLetter(s[0]) && s[1] == ':' && (s[2] == '\\' || s[2] == '/') &&
                Uri.TryCreate(s, UriKind.Absolute, out var winUri))
            {
                return winUri.AbsoluteUri;
            }
            return s;
        }

        public static string FormatToolbarBadge(int count) =>
            count > 0 ? $"{SourceOptionLabel}({count})" : SourceOptionLabel;

        public static string FormatCardSubtitle(ComicFavoriteEntry entry)
        {
            if (entry == null) return "";
            string src = !string.IsNullOrWhiteSpace(entry.SourceLabel)
                ? entry.SourceLabel.Trim()
                : !string.IsNullOrWhiteSpace(entry.EndpointName)
                    ? entry.EndpointName.Trim()
                    : entry.Kind switch
                    {
                        ComicFavoriteKind.LoungeLocal => "本机目录",
                        ComicFavoriteKind.DeviceArchive or ComicFavoriteKind.DeviceImageFolder => "头显本地",
                        _ => "在线漫画"
                    };
            string author = (entry.Author ?? "").Trim();
            if (author.Length == 0 || string.Equals(author, src, StringComparison.OrdinalIgnoreCase))
                return src;
            return src + " · " + author;
        }

        public static bool MatchesSearch(ComicFavoriteEntry entry, string query)
        {
            if (entry == null) return false;
            string q = (query ?? "").Trim();
            if (q.Length == 0) return true;
            return ContainsIgnoreCase(entry.Title, q) ||
                   ContainsIgnoreCase(entry.Author, q) ||
                   ContainsIgnoreCase(entry.SourceLabel, q) ||
                   ContainsIgnoreCase(entry.EndpointName, q);
        }

        public static bool Contains(IReadOnlyList<ComicFavoriteEntry> entries, string canonicalKey)
        {
            if (entries == null || string.IsNullOrEmpty(canonicalKey)) return false;
            for (int i = 0; i < entries.Count; i++)
            {
                var item = entries[i];
                if (item != null && string.Equals(item.Key, canonicalKey, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        public static bool Toggle(
            IReadOnlyList<ComicFavoriteEntry> existing,
            ComicFavoriteEntry candidate,
            long nowUtcMs,
            out List<ComicFavoriteEntry> updated,
            out bool added)
        {
            updated = new List<ComicFavoriteEntry>();
            added = false;
            if (!TryNormalizeEntry(candidate, out var clean))
            {
                if (existing != null) updated.AddRange(existing);
                return false;
            }

            bool removed = false;
            if (existing != null)
            {
                for (int i = 0; i < existing.Count; i++)
                {
                    var item = existing[i];
                    if (item == null) continue;
                    string itemKey = string.IsNullOrEmpty(item.Key) ? BuildCanonicalKey(item) : item.Key;
                    if (string.Equals(itemKey, clean.Key, StringComparison.Ordinal))
                    {
                        removed = true;
                        continue;
                    }
                    updated.Add(item);
                }
            }

            if (removed)
            {
                added = false;
                return true;
            }

            clean.SavedAtUtcMs = nowUtcMs > 0L ? nowUtcMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            updated.Insert(0, clean);
            if (updated.Count > MaxFavorites)
                updated.RemoveRange(MaxFavorites, updated.Count - MaxFavorites);
            added = true;
            return true;
        }

        public static List<ComicFavoriteEntry> Remove(IReadOnlyList<ComicFavoriteEntry> existing, string canonicalKey)
        {
            var updated = new List<ComicFavoriteEntry>();
            if (existing == null) return updated;
            for (int i = 0; i < existing.Count; i++)
            {
                var item = existing[i];
                if (item == null) continue;
                string itemKey = string.IsNullOrEmpty(item.Key) ? BuildCanonicalKey(item) : item.Key;
                if (!string.IsNullOrEmpty(canonicalKey) && string.Equals(itemKey, canonicalKey, StringComparison.Ordinal))
                    continue;
                updated.Add(item);
            }
            return updated;
        }

        public static bool UpsertMetadataIfSaved(
            IReadOnlyList<ComicFavoriteEntry> existing,
            ComicFavoriteEntry refreshed,
            out List<ComicFavoriteEntry> updated)
        {
            updated = new List<ComicFavoriteEntry>();
            if (existing == null || existing.Count == 0 || !TryNormalizeEntry(refreshed, out var clean))
            {
                if (existing != null) updated.AddRange(existing);
                return false;
            }

            bool changed = false;
            for (int i = 0; i < existing.Count; i++)
            {
                var cur = existing[i];
                if (cur == null) continue;
                string curKey = string.IsNullOrEmpty(cur.Key) ? BuildCanonicalKey(cur) : cur.Key;
                if (!string.Equals(curKey, clean.Key, StringComparison.Ordinal))
                {
                    updated.Add(cur);
                    continue;
                }

                var merged = cur.Clone();
                merged.Key = clean.Key;
                if (!string.IsNullOrWhiteSpace(clean.Title) && clean.Title != "未命名漫画")
                    merged.Title = clean.Title;
                if (!string.IsNullOrWhiteSpace(clean.Author))
                    merged.Author = clean.Author;
                if (!string.IsNullOrWhiteSpace(clean.SourceLabel))
                    merged.SourceLabel = clean.SourceLabel;
                if (!string.IsNullOrWhiteSpace(clean.Cover))
                    merged.Cover = clean.Cover;
                if (!string.IsNullOrWhiteSpace(clean.EndpointName))
                    merged.EndpointName = clean.EndpointName;
                if (!string.IsNullOrWhiteSpace(clean.ExtraJson))
                    merged.ExtraJson = clean.ExtraJson;
                if (clean.PageUris != null && clean.PageUris.Count > 0)
                    merged.PageUris = new List<string>(clean.PageUris);

                changed |= !EntriesMetadataEqual(cur, merged);
                updated.Add(merged);
            }
            return changed;
        }

        static bool EntriesMetadataEqual(ComicFavoriteEntry a, ComicFavoriteEntry b)
        {
            if (ReferenceEquals(a, b)) return true;
            if (a == null || b == null) return false;
            if (!string.Equals(a.Title, b.Title, StringComparison.Ordinal) ||
                !string.Equals(a.Author, b.Author, StringComparison.Ordinal) ||
                !string.Equals(a.SourceLabel, b.SourceLabel, StringComparison.Ordinal) ||
                !string.Equals(a.Cover, b.Cover, StringComparison.Ordinal) ||
                !string.Equals(a.EndpointName, b.EndpointName, StringComparison.Ordinal) ||
                !string.Equals(a.ExtraJson, b.ExtraJson, StringComparison.Ordinal))
                return false;
            int ac = a.PageUris?.Count ?? 0;
            int bc = b.PageUris?.Count ?? 0;
            if (ac != bc) return false;
            for (int i = 0; i < ac; i++)
                if (!string.Equals(a.PageUris[i], b.PageUris[i], StringComparison.Ordinal))
                    return false;
            return true;
        }

        public static string Serialize(IReadOnlyList<ComicFavoriteEntry> entries)
        {
            if (entries == null || entries.Count == 0) return "";
            var sb = new StringBuilder();
            sb.Append(FormatHeader);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int written = 0;
            for (int i = 0; i < entries.Count && written < MaxFavorites; i++)
            {
                if (!TryNormalizeEntry(entries[i], out var item)) continue;
                if (!seen.Add(item.Key)) continue;
                sb.Append('\n');
                sb.Append(((int)item.Kind).ToString(CultureInfo.InvariantCulture)).Append('\t');
                sb.Append(item.SavedAtUtcMs.ToString(CultureInfo.InvariantCulture)).Append('\t');
                sb.Append(EscapeField(item.Title)).Append('\t');
                sb.Append(EscapeField(item.Author)).Append('\t');
                sb.Append(EscapeField(item.SourceLabel)).Append('\t');
                sb.Append(EscapeField(item.Cover)).Append('\t');
                sb.Append(EscapeField(item.EndpointId)).Append('\t');
                sb.Append(EscapeField(item.EndpointName)).Append('\t');
                sb.Append(EscapeField(item.ModeId)).Append('\t');
                sb.Append(EscapeField(item.ItemId)).Append('\t');
                sb.Append(EscapeField(item.ExtraJson)).Append('\t');
                sb.Append(EscapeField(item.LocalPath)).Append('\t');
                sb.Append(EscapeField(item.DeviceUri)).Append('\t');
                sb.Append(EscapeField(item.ContentUri)).Append('\t');
                sb.Append(EscapeField(item.FolderKey)).Append('\t');
                sb.Append(SerializeStringList(item.PageUris));
                written++;
            }
            return written == 0 ? "" : sb.ToString();
        }

        public static List<ComicFavoriteEntry> Deserialize(string raw)
        {
            var result = new List<ComicFavoriteEntry>();
            if (string.IsNullOrWhiteSpace(raw)) return result;
            string[] lines = raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0 || !string.Equals(lines[0].Trim(), FormatHeader, StringComparison.Ordinal))
                return result;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 1; i < lines.Length && result.Count < MaxFavorites; i++)
            {
                string[] cols = lines[i].Split('\t');
                if (cols.Length < 15) continue;
                if (!int.TryParse(cols[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int kindInt) ||
                    kindInt < (int)ComicFavoriteKind.Online || kindInt > (int)ComicFavoriteKind.DeviceImageFolder)
                    continue;
                long.TryParse(cols[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long savedAt);
                var candidate = new ComicFavoriteEntry
                {
                    Kind = (ComicFavoriteKind)kindInt,
                    SavedAtUtcMs = savedAt,
                    Title = UnescapeField(cols[2]),
                    Author = UnescapeField(cols[3]),
                    SourceLabel = UnescapeField(cols[4]),
                    Cover = UnescapeField(cols[5]),
                    EndpointId = UnescapeField(cols[6]),
                    EndpointName = UnescapeField(cols[7]),
                    ModeId = UnescapeField(cols[8]),
                    ItemId = UnescapeField(cols[9]),
                    ExtraJson = UnescapeField(cols[10]),
                    LocalPath = UnescapeField(cols[11]),
                    DeviceUri = UnescapeField(cols[12]),
                    ContentUri = UnescapeField(cols[13]),
                    FolderKey = UnescapeField(cols[14]),
                    PageUris = cols.Length >= 16 ? DeserializeStringList(cols[15]) : null
                };
                if (!TryNormalizeEntry(candidate, out var clean)) continue;
                if (!seen.Add(clean.Key)) continue;
                result.Add(clean);
            }
            return result;
        }

        static string CleanSingleLine(string value, int maxLength)
        {
            if (string.IsNullOrWhiteSpace(value)) return "";
            string s = value.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ').Trim();
            if (s.Length > maxLength) s = s.Substring(0, maxLength).Trim();
            return s;
        }

        static bool ContainsIgnoreCase(string haystack, string needle) =>
            !string.IsNullOrEmpty(haystack) && haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;

        static string EscapeField(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '\\': sb.Append(@"\\"); break;
                    case '\t': sb.Append(@"\t"); break;
                    case '\n': sb.Append(@"\n"); break;
                    case '\r': sb.Append(@"\r"); break;
                    case '|': sb.Append(@"\|"); break;
                    default: sb.Append(c); break;
                }
            }
            return sb.ToString();
        }

        static string UnescapeField(string s)
        {
            if (string.IsNullOrEmpty(s) || s.IndexOf('\\') < 0) return s ?? "";
            var sb = new StringBuilder(s.Length);
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (c == '\\' && i + 1 < s.Length)
                {
                    char next = s[++i];
                    sb.Append(next switch
                    {
                        '\\' => '\\',
                        't' => '\t',
                        'n' => '\n',
                        'r' => '\r',
                        '|' => '|',
                        _ => next
                    });
                }
                else sb.Append(c);
            }
            return sb.ToString();
        }

        static string SerializeStringList(List<string> list)
        {
            if (list == null || list.Count == 0) return "";
            var sb = new StringBuilder();
            int count = Math.Min(list.Count, MaxStoredPageUris);
            for (int i = 0; i < count; i++)
            {
                if (i > 0) sb.Append('|');
                sb.Append(EscapeField(list[i]));
            }
            return sb.ToString();
        }

        static List<string> DeserializeStringList(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return null;
            var list = new List<string>();
            var cur = new StringBuilder();
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (c == '\\' && i + 1 < raw.Length)
                {
                    cur.Append(c).Append(raw[++i]);
                }
                else if (c == '|')
                {
                    string v = UnescapeField(cur.ToString()).Trim();
                    if (v.Length > 0 && list.Count < MaxStoredPageUris) list.Add(v);
                    cur.Clear();
                }
                else cur.Append(c);
            }
            if (cur.Length > 0 && list.Count < MaxStoredPageUris)
            {
                string v = UnescapeField(cur.ToString()).Trim();
                if (v.Length > 0) list.Add(v);
            }
            return list.Count > 0 ? list : null;
        }
    }
}
