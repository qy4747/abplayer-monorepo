using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Xml;

namespace ABPlayer
{
    public sealed class WebDavEntry
    {
        public string Href = "";
        public string RelativePath = "";
        public string Name = "";
        public bool IsCollection;
        public long ContentLength;
        public long ModifiedUtcMs;
        public string ContentType = "";
    }

    /// <summary>
    /// XXE-safe WebDAV 207 Multi-Status parser and URL helper (.NET Standard 2.1).
    /// </summary>
    public static class WebDavXmlParser
    {
        public const int MaxResponseBytes = 8 * 1024 * 1024;
        public const int MaxEntries = CloudDriveRules.MaxDirectoryEntries;

        public const string PropfindBody =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
            "<d:propfind xmlns:d=\"DAV:\"><d:prop>" +
            "<d:displayname/><d:resourcetype/><d:getcontentlength/><d:getcontenttype/><d:getlastmodified/>" +
            "</d:prop></d:propfind>";

        public static bool TryParseMultiStatus(
            string xml,
            string baseUrl,
            string requestedRelativePath,
            out List<WebDavEntry> entries,
            out bool truncated,
            out string error)
        {
            entries = new List<WebDavEntry>();
            truncated = false;
            error = "";
            if (string.IsNullOrWhiteSpace(xml))
            {
                error = "WebDAV 返回为空";
                return false;
            }
            if (Encoding.UTF8.GetByteCount(xml) > MaxResponseBytes)
            {
                error = "WebDAV 目录响应过大";
                return false;
            }
            if (!RemoteMediaRules.TryNormalizeBaseUrl(baseUrl, out string normBase) ||
                !Uri.TryCreate(normBase + "/", UriKind.Absolute, out var baseUri))
            {
                error = "WebDAV 地址无效";
                return false;
            }

            string basePathDecoded = DecodePathNormalized(baseUri.AbsolutePath);
            string reqRel = CloudDriveRules.NormalizePath(requestedRelativePath);
            string reqFullDecoded = JoinDecoded(basePathDecoded, reqRel);

            var settings = new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreWhitespace = true,
                MaxCharactersInDocument = MaxResponseBytes,
                MaxCharactersFromEntities = 1024
            };

            try
            {
                using var sr = new StringReader(xml);
                using var reader = XmlReader.Create(sr, settings);
                while (reader.Read())
                {
                    if (reader.NodeType != XmlNodeType.Element ||
                        !string.Equals(reader.LocalName, "response", StringComparison.OrdinalIgnoreCase))
                        continue;

                    using var sub = reader.ReadSubtree();
                    var entry = ReadResponse(sub);
                    if (entry == null || string.IsNullOrWhiteSpace(entry.Href)) continue;

                    if (!TryMapHrefToRelativePath(baseUri, basePathDecoded, entry.Href, out string relPath))
                        continue;

                    string entryFullDecoded = JoinDecoded(basePathDecoded, relPath);
                    if (string.Equals(entryFullDecoded, reqFullDecoded, StringComparison.Ordinal))
                        continue;

                    entry.RelativePath = relPath;
                    if (string.IsNullOrWhiteSpace(entry.Name))
                    {
                        int slash = relPath.LastIndexOf('/');
                        entry.Name = slash >= 0 ? relPath.Substring(slash + 1) : relPath;
                    }
                    entry.Name = entry.Name.Trim();
                    if (entry.Name.Length == 0) continue;

                    if (entries.Count >= MaxEntries)
                    {
                        truncated = true;
                        break;
                    }
                    entries.Add(entry);
                }
                return true;
            }
            catch (XmlException)
            {
                entries.Clear();
                error = "无法解析 WebDAV XML 响应";
                return false;
            }
        }

        static WebDavEntry ReadResponse(XmlReader sub)
        {
            var entry = new WebDavEntry();
            bool inPropStat = false;
            bool propStatOk = true;
            bool inProp = false;
            bool inResourceType = false;
            string currentHref = "";

            string bestName = "";
            bool bestIsCollection = false;
            long bestLength = 0;
            string bestType = "";

            string curName = "";
            bool curIsCollection = false;
            long curLength = 0;
            long curModified = 0;
            string curType = "";
            bool hasGoodPropStat = false;
            bool skipRead = false;

            while (skipRead || sub.Read())
            {
                skipRead = false;
                if (sub.NodeType == XmlNodeType.Element)
                {
                    string local = sub.LocalName;
                    bool empty = sub.IsEmptyElement;
                    if (string.Equals(local, "href", StringComparison.OrdinalIgnoreCase) && !inProp)
                    {
                        if (!empty) { currentHref = (sub.ReadElementContentAsString() ?? "").Trim(); skipRead = true; }
                    }
                    else if (string.Equals(local, "propstat", StringComparison.OrdinalIgnoreCase))
                    {
                        inPropStat = !empty;
                        propStatOk = true;
                        curName = "";
                        curIsCollection = false;
                        curLength = 0;
                        curModified = 0;
                        curType = "";
                    }
                    else if (inPropStat && string.Equals(local, "status", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!empty)
                        {
                            string st = sub.ReadElementContentAsString() ?? "";
                            propStatOk = st.IndexOf(" 200", StringComparison.Ordinal) >= 0;
                            skipRead = true;
                        }
                    }
                    else if (inPropStat && string.Equals(local, "prop", StringComparison.OrdinalIgnoreCase))
                    {
                        inProp = !empty;
                    }
                    else if (inProp && string.Equals(local, "resourcetype", StringComparison.OrdinalIgnoreCase))
                    {
                        inResourceType = !empty;
                    }
                    else if (inResourceType && string.Equals(local, "collection", StringComparison.OrdinalIgnoreCase))
                    {
                        curIsCollection = true;
                    }
                    else if (inProp && string.Equals(local, "displayname", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!empty) { curName = (sub.ReadElementContentAsString() ?? "").Trim(); skipRead = true; }
                    }
                    else if (inProp && string.Equals(local, "getcontentlength", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!empty)
                        {
                            string rawLen = (sub.ReadElementContentAsString() ?? "").Trim();
                            if (long.TryParse(rawLen, NumberStyles.Integer, CultureInfo.InvariantCulture, out long len) && len >= 0)
                                curLength = len;
                            skipRead = true;
                        }
                    }
                    else if (inProp && string.Equals(local, "getlastmodified", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!empty)
                        {
                            curModified = CloudDriveRules.ModifiedUtcMs(sub.ReadElementContentAsString());
                            skipRead = true;
                        }
                    }
                    else if (inProp && string.Equals(local, "getcontenttype", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!empty) { curType = (sub.ReadElementContentAsString() ?? "").Trim(); skipRead = true; }
                    }
                }
                else if (sub.NodeType == XmlNodeType.EndElement)
                {
                    string local = sub.LocalName;
                    if (string.Equals(local, "resourcetype", StringComparison.OrdinalIgnoreCase))
                        inResourceType = false;
                    else if (string.Equals(local, "prop", StringComparison.OrdinalIgnoreCase))
                        inProp = false;
                    else if (string.Equals(local, "propstat", StringComparison.OrdinalIgnoreCase))
                    {
                        if (propStatOk)
                        {
                            if (curModified > 0) entry.ModifiedUtcMs = curModified;
                            if (!hasGoodPropStat || (!bestIsCollection && curIsCollection) || (bestLength == 0 && curLength > 0))
                            {
                                hasGoodPropStat = true;
                                if (!string.IsNullOrEmpty(curName)) bestName = curName;
                                bestIsCollection = bestIsCollection || curIsCollection;
                                if (curLength > 0) bestLength = curLength;
                                if (!string.IsNullOrEmpty(curType)) bestType = curType;
                            }
                        }
                        inPropStat = false;
                        inProp = false;
                        inResourceType = false;
                    }
                }
            }

            if (string.IsNullOrEmpty(currentHref)) return null;
            entry.Href = currentHref;
            entry.Name = bestName;
            entry.IsCollection = bestIsCollection || currentHref.EndsWith("/", StringComparison.Ordinal);
            entry.ContentLength = bestLength;
            entry.ContentType = bestType;
            return entry;
        }

        static bool TryMapHrefToRelativePath(Uri baseUri, string basePathDecoded, string href, out string relPath)
        {
            relPath = "/";
            string rawPath;
            if (href.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                href.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                if (!Uri.TryCreate(href, UriKind.Absolute, out var target)) return false;
                if (!string.Equals(baseUri.Host, target.Host, StringComparison.OrdinalIgnoreCase)) return false;
                rawPath = target.AbsolutePath;
            }
            else if (href.StartsWith("/", StringComparison.Ordinal))
            {
                int q = href.IndexOfAny(new[] { '?', '#' });
                rawPath = q >= 0 ? href.Substring(0, q) : href;
            }
            else
            {
                if (!Uri.TryCreate(baseUri, href, out var resolved)) return false;
                if (!string.Equals(baseUri.Host, resolved.Host, StringComparison.OrdinalIgnoreCase)) return false;
                rawPath = resolved.AbsolutePath;
            }

            string decoded = DecodePathNormalized(rawPath);
            if (decoded == null) return false;
            if (basePathDecoded == "/")
            {
                relPath = decoded;
                return true;
            }
            if (string.Equals(decoded, basePathDecoded, StringComparison.Ordinal))
            {
                relPath = "/";
                return true;
            }
            if (!decoded.StartsWith(basePathDecoded + "/", StringComparison.Ordinal))
                return false;
            relPath = decoded.Substring(basePathDecoded.Length);
            return true;
        }

        static string DecodePathNormalized(string rawPath)
        {
            if (string.IsNullOrEmpty(rawPath)) return "/";
            string[] parts = rawPath.Split('/');
            var kept = new List<string>(parts.Length);
            for (int i = 0; i < parts.Length; i++)
            {
                string seg = parts[i];
                if (seg.Length == 0) continue;
                string dec;
                try { dec = Uri.UnescapeDataString(seg); }
                catch (UriFormatException) { return null; }
                if (dec == "." || dec == ".." || dec.IndexOf('/') >= 0 || dec.IndexOf('\\') >= 0) return null;
                kept.Add(dec);
            }
            return kept.Count == 0 ? "/" : "/" + string.Join("/", kept);
        }

        static string JoinDecoded(string basePath, string relPath)
        {
            if (basePath == "/") return relPath;
            if (relPath == "/") return basePath;
            return basePath + relPath;
        }

        public static string BuildItemUrl(string baseUrl, string relativePath)
        {
            if (!RemoteMediaRules.TryNormalizeBaseUrl(baseUrl, out string normBase)) return "";
            string rel = CloudDriveRules.NormalizePath(relativePath);
            if (rel == "/") return normBase + "/";
            string[] segs = rel.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries);
            var sb = new StringBuilder(normBase);
            for (int i = 0; i < segs.Length; i++)
            {
                sb.Append('/').Append(Uri.EscapeDataString(segs[i]));
            }
            return sb.ToString();
        }
    }
}
