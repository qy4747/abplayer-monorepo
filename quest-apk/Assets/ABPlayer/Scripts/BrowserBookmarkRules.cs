using System;
using System.Collections.Generic;
using System.Text;

namespace ABPlayer
{
    public sealed class BrowserBookmark
    {
        public string Name;
        public string Url;
        public string Note;
        public bool BuiltIn;

        public BrowserBookmark() { }

        public BrowserBookmark(string name, string url, string note = "", bool builtIn = false)
        {
            Name = name ?? "";
            Url = url ?? "";
            Note = note ?? "";
            BuiltIn = builtIn;
        }
    }

    public enum BrowserBackAction
    {
        None = 0,
        ResumePage = 1,
        WebBack = 2,
        ShowHome = 3,
    }

    public enum BrowserForwardAction
    {
        None = 0,
        WebForward = 1,
        ResumeAndWebForward = 2,
    }

    public readonly struct BrowserNavControlState
    {
        public readonly bool BackInteractable;
        public readonly bool ForwardInteractable;
        public readonly bool ReloadInteractable;
        public readonly bool WebInputEnabled;
        public readonly bool ShowBiliHandoff;
        public readonly BrowserBackAction BackAction;
        public readonly BrowserForwardAction ForwardAction;

        public BrowserNavControlState(
            BrowserBackAction backAction,
            BrowserForwardAction forwardAction,
            bool reloadInteractable,
            bool webInputEnabled,
            bool showBiliHandoff)
        {
            BackAction = backAction;
            ForwardAction = forwardAction;
            BackInteractable = backAction != BrowserBackAction.None;
            ForwardInteractable = forwardAction != BrowserForwardAction.None;
            ReloadInteractable = reloadInteractable;
            WebInputEnabled = webInputEnabled;
            ShowBiliHandoff = showBiliHandoff;
        }
    }

    public static class BrowserBookmarkRules
    {
        public const string PrefsKey = "ABPlayer.Browser.CustomBookmarks";
        public const int MaxCustomBookmarks = 24;
        public const int MaxNameLength = 24;
        public const int MaxUrlLength = 2048;

        public static readonly BrowserBookmark[] BuiltInPresets =
        {
            new("B站", "https://www.bilibili.com", "支持转大屏", builtIn: true),
            new("YouTube", "https://www.youtube.com", "全球视频", builtIn: true),
            new("腾讯视频", "https://v.qq.com", "电影/剧集", builtIn: true),
            new("爱奇艺", "https://www.iqiyi.com", "剧集/综艺", builtIn: true),
            new("优酷", "https://www.youku.com", "剧集/动漫", builtIn: true),
            new("芒果TV", "https://www.mgtv.com", "综艺/剧集", builtIn: true),
            new("抖音网页", "https://www.douyin.com", "短视频/直播", builtIn: true),
            new("央视网", "https://tv.cctv.com", "直播/纪录片", builtIn: true),
            new("必应搜索", "https://www.bing.com", "网页搜索", builtIn: true),
        };

        public static bool TryNormalizeUrl(string rawUrl, out string normalized)
        {
            normalized = "";
            string trimmed = (rawUrl ?? "").Trim();
            if (trimmed.Length == 0 || trimmed.Length > MaxUrlLength || trimmed.IndexOf('\\') >= 0)
                return false;
            if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
                return false;
            if (!string.Equals(uri.Scheme, "http", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase))
                return false;
            if (string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo))
                return false;
            normalized = uri.AbsoluteUri;
            return true;
        }

        public static string CanonicalCompareKey(string rawUrl)
        {
            if (!TryNormalizeUrl(rawUrl, out string normalized)) return "";
            var uri = new Uri(normalized);
            string scheme = uri.Scheme.ToLowerInvariant();
            string host = uri.Host.ToLowerInvariant();
            string port = uri.IsDefaultPort ? "" : ":" + uri.Port;
            string path = uri.AbsolutePath;
            if (path.Length > 1 && path.EndsWith("/", StringComparison.Ordinal))
                path = path.TrimEnd('/');
            if (path == "/") path = "";
            return scheme + "://" + host + port + path + uri.Query;
        }

        public static string CleanName(string rawTitle, string normalizedUrl)
        {
            string s = (rawTitle ?? "").Replace('\t', ' ').Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (s.Length == 0 && Uri.TryCreate(normalizedUrl, UriKind.Absolute, out var uri))
            {
                s = uri.Host;
                if (s.StartsWith("www.", StringComparison.OrdinalIgnoreCase))
                    s = s.Substring(4);
            }
            if (s.Length > MaxNameLength) s = s.Substring(0, MaxNameLength).Trim();
            return s.Length == 0 ? "网页书签" : s;
        }

        public static string HostDisplay(string rawUrl)
        {
            if (!Uri.TryCreate(rawUrl ?? "", UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host))
                return "";
            string h = uri.Host.ToLowerInvariant();
            return h.StartsWith("www.", StringComparison.Ordinal) ? h.Substring(4) : h;
        }

        public static List<BrowserBookmark> DeserializeCustom(string raw)
        {
            var result = new List<BrowserBookmark>();
            if (string.IsNullOrWhiteSpace(raw)) return result;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string[] lines = raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < lines.Length && result.Count < MaxCustomBookmarks; i++)
            {
                int tab = lines[i].IndexOf('\t');
                if (tab <= 0 || tab >= lines[i].Length - 1) continue;
                string rawName = lines[i].Substring(0, tab);
                string rawUrl = lines[i].Substring(tab + 1);
                if (!TryNormalizeUrl(rawUrl, out string normalized)) continue;
                string key = CanonicalCompareKey(normalized);
                if (!seen.Add(key)) continue;
                result.Add(new BrowserBookmark(CleanName(rawName, normalized), normalized, HostDisplay(normalized), builtIn: false));
            }
            return result;
        }

        public static string SerializeCustom(IReadOnlyList<BrowserBookmark> custom)
        {
            if (custom == null || custom.Count == 0) return "";
            var sb = new StringBuilder();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int written = 0;
            for (int i = 0; i < custom.Count && written < MaxCustomBookmarks; i++)
            {
                var item = custom[i];
                if (item == null || item.BuiltIn) continue;
                if (!TryNormalizeUrl(item.Url, out string normalized)) continue;
                string key = CanonicalCompareKey(normalized);
                if (!seen.Add(key)) continue;
                if (written > 0) sb.Append('\n');
                sb.Append(CleanName(item.Name, normalized)).Append('\t').Append(normalized);
                written++;
            }
            return sb.ToString();
        }

        public static bool Contains(IReadOnlyList<BrowserBookmark> list, string rawUrl)
        {
            string targetKey = CanonicalCompareKey(rawUrl);
            if (targetKey.Length == 0 || list == null) return false;
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i] != null && string.Equals(CanonicalCompareKey(list[i].Url), targetKey, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        public static bool ToggleCustom(
            IReadOnlyList<BrowserBookmark> existing,
            string rawUrl,
            string rawTitle,
            out List<BrowserBookmark> updated,
            out bool added)
        {
            updated = new List<BrowserBookmark>();
            added = false;
            if (!TryNormalizeUrl(rawUrl, out string normalized))
            {
                if (existing != null) updated.AddRange(existing);
                return false;
            }

            string targetKey = CanonicalCompareKey(normalized);
            bool removed = false;
            if (existing != null)
            {
                for (int i = 0; i < existing.Count; i++)
                {
                    var item = existing[i];
                    if (item == null || item.BuiltIn) continue;
                    if (string.Equals(CanonicalCompareKey(item.Url), targetKey, StringComparison.Ordinal))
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

            updated.Insert(0, new BrowserBookmark(CleanName(rawTitle, normalized), normalized, HostDisplay(normalized), builtIn: false));
            if (updated.Count > MaxCustomBookmarks)
                updated.RemoveRange(MaxCustomBookmarks, updated.Count - MaxCustomBookmarks);
            added = true;
            return true;
        }

        public static List<BrowserBookmark> RemoveCustom(IReadOnlyList<BrowserBookmark> existing, string rawUrl)
        {
            var updated = new List<BrowserBookmark>();
            string targetKey = CanonicalCompareKey(rawUrl);
            if (existing == null) return updated;
            for (int i = 0; i < existing.Count; i++)
            {
                var item = existing[i];
                if (item == null || item.BuiltIn) continue;
                if (targetKey.Length > 0 && string.Equals(CanonicalCompareKey(item.Url), targetKey, StringComparison.Ordinal))
                    continue;
                updated.Add(item);
            }
            return updated;
        }

        public static List<BrowserBookmark> MergeDisplayList(IReadOnlyList<BrowserBookmark> custom)
        {
            var merged = new List<BrowserBookmark>(BuiltInPresets.Length + (custom?.Count ?? 0));
            var seen = new HashSet<string>(StringComparer.Ordinal);
            if (custom != null)
            {
                for (int i = 0; i < custom.Count; i++)
                {
                    var item = custom[i];
                    if (item == null || !TryNormalizeUrl(item.Url, out string normalized)) continue;
                    string key = CanonicalCompareKey(normalized);
                    if (!seen.Add(key)) continue;
                    merged.Add(new BrowserBookmark(CleanName(item.Name, normalized), normalized,
                        string.IsNullOrEmpty(item.Note) ? HostDisplay(normalized) : item.Note, builtIn: false));
                }
            }
            for (int i = 0; i < BuiltInPresets.Length; i++)
            {
                var preset = BuiltInPresets[i];
                string key = CanonicalCompareKey(preset.Url);
                if (!seen.Add(key)) continue;
                merged.Add(preset);
            }
            return merged;
        }

        public static BrowserNavControlState ResolveNavControls(
            bool showingWelcome,
            bool hasPage,
            bool webCanGoBack,
            bool webCanGoForward)
        {
            if (showingWelcome)
            {
                return new BrowserNavControlState(
                    backAction: hasPage ? BrowserBackAction.ResumePage : BrowserBackAction.None,
                    forwardAction: hasPage && webCanGoForward ? BrowserForwardAction.ResumeAndWebForward : BrowserForwardAction.None,
                    reloadInteractable: false,
                    webInputEnabled: false,
                    showBiliHandoff: false);
            }

            return new BrowserNavControlState(
                backAction: webCanGoBack ? BrowserBackAction.WebBack :
                    hasPage ? BrowserBackAction.ShowHome : BrowserBackAction.None,
                forwardAction: webCanGoForward ? BrowserForwardAction.WebForward : BrowserForwardAction.None,
                reloadInteractable: hasPage,
                webInputEnabled: hasPage,
                showBiliHandoff: hasPage);
        }
    }
}
