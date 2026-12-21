using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace ABPlayer
{
    internal sealed class ExternalModeInfo
    {
        public string Id = "";
        public string Name = "";
        public string Label = "";
        public string Group = "";
        public bool IsVertical;
        public bool Ready = true;
        public bool SignedIn;
        public bool NeedsLogin;
        public bool CanQr;
        public bool CanImport;
        public string Account = "";
        public string[] Capabilities = Array.Empty<string>();

        public string DisplayName => !string.IsNullOrEmpty(Label) ? Label : (!string.IsNullOrEmpty(Name) ? Name : Id);

        public bool HasCapability(string cap)
        {
            if (Capabilities == null || string.IsNullOrEmpty(cap)) return false;
            for (int i = 0; i < Capabilities.Length; i++)
                if (string.Equals(Capabilities[i], cap, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }
    }

    internal sealed class ExternalChannelTab
    {
        public string Id = "";
        public string Title = "";
        public string Kind = "";
        public string DisplayName => !string.IsNullOrEmpty(Title) ? Title : Id;
    }

    internal sealed class ExternalFilterGroup
    {
        internal string Key, Label;
        internal readonly List<(string id, string label)> Options = new();

        internal static List<ExternalFilterGroup> Parse(JArray rows)
        {
            var result = new List<ExternalFilterGroup>();
            if (rows == null) return result;
            foreach (var token in rows)
            {
                if (token is not JObject row || row["options"] is not JArray options ||
                    row["key"]?.Type != JTokenType.String) continue;
                string key = ((string)row["key"]).Trim();
                if (key.Length == 0 || result.Exists(g => g.Key == key)) continue;
                var group = new ExternalFilterGroup { Key = key, Label = row["label"]?.ToString().Trim() };
                foreach (var opt in options)
                {
                    if (opt is not JObject item || item["label"]?.Type != JTokenType.String ||
                        item["value"] == null || item["value"].HasValues) continue;
                    string id = item["value"].ToString(), label = ((string)item["label"]).Trim();
                    if (label.Length > 0 && !group.Options.Exists(o => o.id == id)) group.Options.Add((id, label));
                }
                if (group.Options.Count > 0) result.Add(group);
            }
            return result;
        }
    }

    internal sealed class ExternalEpisodeInfo
    {
        public int Index;
        public string Id = "";
        public string Title = "";
        public int DurationSec;
        public bool Watched;
        public string ExtraJson = "";
        public string DisplayName => !string.IsNullOrEmpty(Title) ? Title : $"第 {Index + 1} 集";
    }

    internal sealed class ExternalRouteInfo
    {
        public string Id = "";
        public string Name = "";
        public readonly List<ExternalEpisodeInfo> Episodes = new();
    }

    internal sealed class ExternalDetailInfo
    {
        public string ModeId = "";
        public string ItemId = "";
        public string Title = "";
        public string Author = "";
        public string Cover = "";
        public string Description = "";
        public string Year = "";
        public string Area = "";
        public string ResumeRouteId = "";
        public int ResumeEpisodeIndex;
        public int ResumePositionSec;
        public int ResumePageIndex;
        public string ReadingMode, ReadingDirection, ExtraJson;
        public readonly List<ExternalRouteInfo> Routes = new();
    }

    internal sealed class ExternalItemMeta
    {
        public string ModeId = "";
        public string ItemId = "";
        public string RouteId = "";
        public int EpisodeIndex = -1;
        public string EpisodeId = "";
        public string ExtraJson = "";
        public string Aspect = "";
        public string Badge = "";
        public string Subtitle = "";
        public bool IsLive;
        public bool IsVertical;
        public int Episode;
        public int TotalEpisodes;
        public string MediaKind, Album, Entitlement, Artist;
    }

    internal sealed class ExternalQrStartResult
    {
        public bool Ok;
        public string SessionId = "";
        public string QrUrl = "";
        public string UserCode = "";
        public string VerificationUrl = "";
        public string Hint = "";
        public int ExpiresInSec = 180;
        public int PollIntervalSec = 2;
        public string Error = "";
    }

    internal sealed class ExternalQrPollResult
    {
        public bool Ok;
        public string Status = ""; // waiting | scanned | confirmed | expired | failed
        public string Account = "";
        public string Message = "";
        public string Error = "";
    }

    /// <summary>
    /// Neutral HTTP client for the tvcore-1 media-source wire contract.
    /// Supports gateway password login (/login cookie) and direct Bearer token auth.
    /// Credentials are strictly scoped to the active endpoint's exact origin.
    /// </summary>
    internal sealed partial class ExternalSourceClient
    {
        const int MaxCachedItems = 1024;
        readonly ExternalSourceStore store;
        readonly Dictionary<string, ExternalItemMeta> itemMeta = new(StringComparer.Ordinal);
        readonly Queue<string> itemMetaOrder = new();
        readonly Dictionary<string, List<ExternalEpisodeInfo>> cachedEpisodes = new(StringComparer.Ordinal);
        readonly Dictionary<string, List<ExternalChannelTab>> cachedChannels = new(StringComparer.Ordinal);
        readonly List<ExternalModeInfo> cachedModes = new();
        readonly Dictionary<string, string> qualityIds = new(StringComparer.Ordinal);
        string qualityMode;
        int cachedStoreVersion = -1;
#if ABPLAYER_PICO && !UNITY_EDITOR
        int localPlayRequest;
#endif
        readonly bool lounge;

        public ExternalSourceClient(ExternalSourceStore store, bool lounge = false)
        {
            this.store = store;
            this.lounge = lounge;
        }

        public void ClearCache()
        {
            qualityIds.Clear();
            qualityMode = null;
            cachedModes.Clear();
            cachedChannels.Clear();
            cachedEpisodes.Clear();
            itemMeta.Clear();
            itemMetaOrder.Clear();
            cachedStoreVersion = store.StateVersion;
        }

        void SyncVersion()
        {
            if (cachedStoreVersion != store.StateVersion)
                ClearCache();
        }

        public ExternalItemMeta GetMeta(CatalogMedia media)
        {
            SyncVersion();
            if (media == null) return null;
            return itemMeta.TryGetValue(media.CanonicalKey, out var meta) ? meta : null;
        }

        internal void RegisterMeta(CatalogMedia media, ExternalItemMeta meta)
        {
            if (media == null || meta == null) return;
            string key = media.CanonicalKey;
            if (!itemMeta.ContainsKey(key))
            {
                itemMetaOrder.Enqueue(key);
                while (itemMetaOrder.Count > MaxCachedItems)
                {
                    string oldest = itemMetaOrder.Dequeue();
                    itemMeta.Remove(oldest);
                }
            }
            itemMeta[key] = meta;
        }

        public IEnumerator EnsureReady(Action<ExternalSourceEndpoint, string> done)
        {
            SyncVersion();
            var ep = store.ActiveEndpoint;
            if (ep == null)
            {
                done?.Invoke(null, "未配置或未发现外部媒体源");
                yield break;
            }
#if ABPLAYER_PICO && !UNITY_EDITOR
            // Check the bridge as well as the cached URL. A live binder takes
            // the fast path without waking or sending a message to the plugin.
            if (ep.Kind == ExternalEndpointKind.LocalBoundService)
#else
            if (ep.Kind == ExternalEndpointKind.LocalBoundService && !ep.IsBound)
#endif
            {
                bool ok = false;
                string err = "";
                yield return store.EnsureLocalBound(ep, (s, m) => { ok = s; err = m; });
                if (!ok)
                {
                    done?.Invoke(null, string.IsNullOrEmpty(err) ? "插件服务启动失败" : err);
                    yield break;
                }
            }
            if (string.IsNullOrEmpty(ep.Origin))
            {
                done?.Invoke(null, "外部媒体源地址无效");
                yield break;
            }
            if (ep.AuthMode == ExternalSourceRules.AuthPassword &&
                !string.IsNullOrEmpty(ep.Secret) &&
                string.IsNullOrEmpty(store.GetSessionCookieFor(ep.Origin)))
            {
                bool ok = false;
                string err = "";
                yield return LoginGateway(ep, (s, m) => { ok = s; err = m; });
                if (!ok)
                {
                    done?.Invoke(null, err);
                    yield break;
                }
            }
            done?.Invoke(ep, "");
        }

        IEnumerator LoginGateway(ExternalSourceEndpoint ep, Action<bool, string> done)
        {
            store.ClearOriginCookieCache(ep.Origin);
            string payload = new JObject { ["password"] = ep.Secret ?? "" }.ToString(Formatting.None);
            using var req = new UnityWebRequest(ep.Origin + "/login", UnityWebRequest.kHttpVerbPOST);
            req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(payload));
            req.downloadHandler = new DownloadHandlerBuffer();
            req.SetRequestHeader("Content-Type", "application/json");
            req.timeout = 8;
            req.redirectLimit = 0;
            yield return req.SendWebRequest();
            if (req.responseCode == 401 || req.responseCode == 403)
            {
                store.ClearSessionCookie();
                done?.Invoke(false, "外部源访问口令错误，请在桌面端更新后重新同步");
                yield break;
            }
            if (req.result != UnityWebRequest.Result.Success || (req.responseCode != 200 && req.responseCode != 204))
            {
                done?.Invoke(false, $"外部源连接失败（HTTP {req.responseCode}）");
                yield break;
            }
            string ck = ExternalSourceRules.TryParseCookieHeader(req.GetResponseHeader("Set-Cookie"));
            store.ClearOriginCookieCache(ep.Origin);
            store.SetSessionCookie(ep.Origin, ck);
            done?.Invoke(true, "");
        }

        IEnumerator SendJson(string method, string pathAndQuery, string jsonBody, int timeoutSec, Action<JObject, long, string> done)
        {
#if ABPLAYER_PICO && !UNITY_EDITOR
            var selected = store.ActiveEndpoint;
            int version = store.StateVersion;
            bool local = selected?.Kind == ExternalEndpointKind.LocalBoundService;
            bool playing = local && pathAndQuery == "/api/v1/play";
            int playRequest = playing ? ++localPlayRequest : 0;
            bool Superseded() => local && (store.ActiveEndpoint != selected || store.StateVersion != version ||
                (playing && playRequest != localPlayRequest));
#endif
            ExternalSourceEndpoint ep = null;
            string readyErr = "";
            yield return EnsureReady((e, err) => { ep = e; readyErr = err; });
            if (ep == null)
            {
                done?.Invoke(null, 0, readyErr);
                yield break;
            }

            for (int attempt = 0; attempt < 2; attempt++)
            {
#if ABPLAYER_PICO && !UNITY_EDITOR
                if (Superseded())
                {
                    done?.Invoke(null, 0, "外部源请求已更新");
                    yield break;
                }
                int bindingRevision = ep.BindingRevision;
#endif
                string url = ep.Origin + pathAndQuery;
                using var req = new UnityWebRequest(url, method);
                if (jsonBody != null)
                {
                    req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(jsonBody));
                    req.SetRequestHeader("Content-Type", "application/json");
                }
                req.downloadHandler = new DownloadHandlerBuffer();
                req.timeout = timeoutSec;
                req.redirectLimit = 0;
                if (store.TryGetAuthHeader(ep, url, out var hName, out var hVal))
                    req.SetRequestHeader(hName, hVal);
                yield return req.SendWebRequest();

                if (lounge && ep != store.ActiveEndpoint)
                {
                    done?.Invoke(null, 0, "媒体源已变更，请重新选择");
                    yield break;
                }

                bool connectionError = req.result == UnityWebRequest.Result.ConnectionError || req.responseCode == 0;
                bool authError = req.responseCode == 401 || req.responseCode == 403;
                string text = req.downloadHandler?.text ?? "";
                JObject parsed = null;
                if (!string.IsNullOrWhiteSpace(text))
                {
                    try { parsed = JObject.Parse(text); }
                    catch (JsonException) { }
                }
                if (lounge && authError && ((string)parsed?["code"] == "need_login" || (string)parsed?["action"] == "login"))
                {
                    done?.Invoke(parsed, req.responseCode, LoungeError(parsed, "请进入插件登录"));
                    yield break;
                }
                bool retryLocal = connectionError || authError;
                bool forceRefresh = true;
#if ABPLAYER_PICO && !UNITY_EDITOR
                if (Superseded())
                {
                    done?.Invoke(null, 0, "外部源请求已更新");
                    yield break;
                }
                if (local)
                {
                    var failure = parsed?["error"] as JObject;
                    retryLocal = ExternalSourceRules.CanRetryLocalRequest(method, pathAndQuery,
                        connectionError ? 0 : req.responseCode, (string)failure?["code"], (string)failure?["action"]);
                    forceRefresh = bindingRevision == ep.BindingRevision;
                    if (authError && !retryLocal)
                    {
                        done?.Invoke(parsed, req.responseCode, ExtractServerError(parsed, "请检查外部源登录状态"));
                        yield break;
                    }
                    if (connectionError && !retryLocal && forceRefresh)
                        store.RecheckLocalBindingOnNextRequest();
                }
#endif
                if (attempt == 0 && ep.Kind == ExternalEndpointKind.LocalBoundService && retryLocal)
                {
                    bool rebound = false;
                    string bindError = "";
                    yield return store.EnsureLocalBound(ep, (s, e) => { rebound = s; bindError = e; }, forceRefresh);
                    if (rebound && !string.IsNullOrEmpty(ep.Origin)) continue;
                    done?.Invoke(null, req.responseCode, string.IsNullOrEmpty(bindError) ? "无法连接本机插件服务，请重试" : bindError);
                    yield break;
                }
                if (authError && attempt == 0 && ep.Kind == ExternalEndpointKind.RemoteHttp &&
                    ep.AuthMode == ExternalSourceRules.AuthPassword && !string.IsNullOrEmpty(ep.Secret))
                {
                    store.ClearSessionCookie();
                    bool loginOk = false;
                    string loginErr = "";
                    yield return LoginGateway(ep, (s, m) => { loginOk = s; loginErr = m; });
                    if (loginOk) continue;
                    done?.Invoke(null, req.responseCode, loginErr);
                    yield break;
                }

                if (connectionError)
                {
                    done?.Invoke(null, 0, ep.Kind == ExternalEndpointKind.LocalBoundService
                        ? "无法连接本机插件服务，请重试"
                        : "无法连接外部媒体源，请确认服务已启动且处于同一网络");
                    yield break;
                }

                if (authError)
                {
                    done?.Invoke(null, req.responseCode, "外部源鉴权失败，请检查口令或令牌");
                    yield break;
                }

                if (req.responseCode < 200 || req.responseCode >= 300)
                {
                    string serverMsg = ExtractServerError(parsed, $"请求失败（HTTP {req.responseCode}）");
#if ABPLAYER_PICO && !UNITY_EDITOR
                    // Go transport errors may include a full signed origin URL.
                    if (local && serverMsg.IndexOf("://", StringComparison.Ordinal) >= 0)
                        serverMsg = $"插件访问上游服务失败，请稍后刷新（HTTP {req.responseCode}）";
#endif
                    done?.Invoke(parsed, req.responseCode, lounge ? LoungeError(parsed, serverMsg) : serverMsg);
                    yield break;
                }

                done?.Invoke(parsed ?? new JObject(), req.responseCode, lounge && parsed == null ? "媒体源返回内容无效" : "");
                yield break;
            }
        }

        static string ExtractServerError(JObject obj, string fallback)
        {
            if (obj == null) return fallback;
            string msg = (string)(obj["error"] as JObject)?["message"]
                ?? (string)obj["message"]
                ?? (obj["error"]?.Type == JTokenType.String ? (string)obj["error"] : null);
            msg = (msg ?? "").Trim();
            return msg.Length > 0 ? msg : fallback;
        }

        public IEnumerator FetchModes(bool forceRefresh, Action<List<ExternalModeInfo>, string> done)
        {
            SyncVersion();
            if (!forceRefresh && cachedModes.Count > 0)
            {
                done?.Invoke(new List<ExternalModeInfo>(cachedModes), "");
                yield break;
            }
            JObject json = null;
            string err = "";
            yield return SendJson(UnityWebRequest.kHttpVerbGET, "/api/v1/modes", null, 10, (j, _, e) => { json = j; err = e; });
            if (!string.IsNullOrEmpty(err))
            {
                done?.Invoke(new List<ExternalModeInfo>(), err);
                yield break;
            }
            var list = new List<ExternalModeInfo>();
            if (json?["modes"] is JArray arr)
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is not JObject row) continue;
                    string id = ((string)row["id"] ?? "").Trim();
                    if (id.Length == 0) continue;
                    string group = (string)row["group"] ?? "";
                    var capsList = new List<string>();
                    if (row["capabilities"] is JArray ca)
                    {
                        for (int c = 0; c < ca.Count; c++)
                        {
                            string cs = ((string)ca[c] ?? "").Trim();
                            if (cs.Length > 0) capsList.Add(cs);
                        }
                    }
                    var caps = capsList.ToArray();
                    if (lounge ? !ExternalSourceRules.IsLoungeMode(group, caps)
                               : !ExternalSourceRules.IsVideoMode(group, caps)) continue;
                    list.Add(new ExternalModeInfo
                    {
                        Id = id,
                        Name = (string)row["name"] ?? "",
                        Label = (string)row["label"] ?? "",
                        Group = group,
                        IsVertical = (bool?)row["isVertical"] == true,
                        Ready = (bool?)row["ready"] != false,
                        SignedIn = (bool?)row["signedIn"] == true,
                        NeedsLogin = (bool?)row["needsLogin"] == true,
                        Capabilities = caps
                    });
                }
            }
            if (!lounge && list.Count > 0)
            {
                JObject authJson = null;
                yield return SendJson(UnityWebRequest.kHttpVerbGET, "/api/v1/auth/status", null, 5, (j, _, _) => authJson = j);
                if (authJson?["modes"] is JObject authModes)
                {
                    for (int i = 0; i < list.Count; i++)
                    {
                        var mode = list[i];
                        if (authModes[mode.Id] is not JObject st) continue;
                        if (st["signedIn"] != null) mode.SignedIn = (bool?)st["signedIn"] == true;
                        mode.CanQr = (bool?)st["canQr"] == true;
                        mode.CanImport = (bool?)st["canImport"] == true;
                        mode.Account = ((string)st["account"] ?? "").Trim();
                    }
                }
            }
            cachedModes.Clear();
            cachedModes.AddRange(list);
            done?.Invoke(new List<ExternalModeInfo>(list), "");
        }

        public IEnumerator FetchChannels(string modeId, bool forceRefresh, Action<List<ExternalChannelTab>, string> done)
        {
            SyncVersion();
            if (string.IsNullOrEmpty(modeId))
            {
                done?.Invoke(new List<ExternalChannelTab>(), "");
                yield break;
            }
            if (!forceRefresh && cachedChannels.TryGetValue(modeId, out var hit) && hit.Count > 0)
            {
                done?.Invoke(new List<ExternalChannelTab>(hit), "");
                yield break;
            }
            JObject json = null;
            string err = "";
            string path = $"/api/v1/modes/{Uri.EscapeDataString(modeId)}/channels";
            yield return SendJson(UnityWebRequest.kHttpVerbGET, path, null, 10, (j, _, e) => { json = j; err = e; });
            if (!string.IsNullOrEmpty(err))
            {
                done?.Invoke(new List<ExternalChannelTab>(), err);
                yield break;
            }
            var list = new List<ExternalChannelTab>();
            if (json?["channels"] is JArray arr)
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is not JObject row) continue;
                    string id = ((string)row["id"] ?? "").Trim();
                    string title = ((string)row["title"] ?? "").Trim();
                    string kind = ((string)row["kind"] ?? "").Trim().ToLowerInvariant();
                    if (id.Length == 0 && title.Length == 0) continue;
                    if (!lounge && (kind == "sources" || kind == "disk")) continue;
                    list.Add(new ExternalChannelTab { Id = id, Title = title, Kind = kind });
                }
            }
            cachedChannels[modeId] = list;
            done?.Invoke(new List<ExternalChannelTab>(list), "");
        }

        public IEnumerator FetchFeed(string modeId, string channelId, string cursor,
            IReadOnlyDictionary<string, string> selections, Action<CatalogPage, List<ExternalFilterGroup>> done)
        {
            SyncVersion();
            string path = ExternalSourceRules.FeedPath(modeId, channelId, cursor, selections);
            int version = store.StateVersion;
            JObject json = null;
            string err = "";
            yield return SendJson(UnityWebRequest.kHttpVerbGET, path, null, 14, (j, _, e) => { json = j; err = e; });
            if (version != store.StateVersion)
            {
                if (lounge) done?.Invoke(new CatalogPage { Message = "媒体源已变更，请重新选择" }, null);
                yield break;
            }
            if (!string.IsNullOrEmpty(err))
            {
                done?.Invoke(new CatalogPage { Message = err }, null);
                yield break;
            }
            var origin = store.ActiveEndpoint?.Origin ?? "";
            var page = new CatalogPage();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            void Collect(JObject cardObj)
            {
                var m = ParseMediaCard(cardObj, modeId, origin, out var meta);
                if (m == null || !seen.Add(m.CanonicalKey)) return;
                RegisterMeta(m, meta);
                page.Items.Add(m);
            }
            if (json?["hero"] is JObject hero) Collect(hero);
            if (json?["items"] is JArray items)
                for (int i = 0; i < items.Count; i++)
                    if (items[i] is JObject c) Collect(c);
            if (json?["shelves"] is JArray shelves)
            {
                for (int s = 0; s < shelves.Count; s++)
                {
                    if (shelves[s] is JObject shelf && shelf["items"] is JArray sItems)
                        for (int i = 0; i < sItems.Count; i++)
                            if (sItems[i] is JObject c) Collect(c);
                }
            }
            bool hasMore = (bool?)json?["hasMore"] == true;
            string nextCursor = (string)json?["nextCursor"] ?? "";
            page.Next = hasMore && !string.IsNullOrEmpty(nextCursor) ? nextCursor : "";
            done?.Invoke(page, string.IsNullOrEmpty(cursor) && json?["filters"] is JArray filterRows
                ? ExternalFilterGroup.Parse(filterRows)
                : null);
        }

        public IEnumerator Search(string modeId, string query, string cursor, Action<CatalogPage> done)
        {
            SyncVersion();
            var sb = new StringBuilder("/api/v1/search?q=").Append(Uri.EscapeDataString(query ?? ""));
            if (!string.IsNullOrEmpty(modeId))
                sb.Append("&mode=").Append(Uri.EscapeDataString(modeId));
            if (!string.IsNullOrEmpty(cursor))
                sb.Append("&cursor=").Append(Uri.EscapeDataString(cursor));

            JObject json = null;
            string err = "";
            yield return SendJson(UnityWebRequest.kHttpVerbGET, sb.ToString(), null, 15, (j, _, e) => { json = j; err = e; });
            if (!string.IsNullOrEmpty(err))
            {
                done?.Invoke(new CatalogPage { Message = err });
                yield break;
            }
            var origin = store.ActiveEndpoint?.Origin ?? "";
            var page = new CatalogPage();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string firstSectionErr = "";
            string nextCursor = "";
            if (json?["sections"] is JArray sections)
            {
                for (int s = 0; s < sections.Count; s++)
                {
                    if (sections[s] is not JObject sec) continue;
                    string secMode = ((string)sec["source"] ?? modeId ?? "").Trim();
                    if (lounge && secMode != modeId) continue;
                    string secErr = ((string)sec["error"] ?? "").Trim();
                    if (secErr.Length > 0 && firstSectionErr.Length == 0) firstSectionErr = secErr;
                    if (nextCursor.Length == 0)
                    {
                        string nc = (string)sec["nextCursor"] ?? "";
                        if (nc.Length > 0) nextCursor = nc;
                    }
                    if (sec["items"] is JArray items)
                    {
                        for (int i = 0; i < items.Count; i++)
                        {
                            if (items[i] is not JObject c) continue;
                            var m = ParseMediaCard(c, secMode, origin, out var meta);
                            if (m == null || !seen.Add(m.CanonicalKey)) continue;
                            RegisterMeta(m, meta);
                            page.Items.Add(m);
                        }
                    }
                }
            }
            if (page.Items.Count == 0 && firstSectionErr.Length > 0)
                page.Message = firstSectionErr;
            page.Next = nextCursor;
            done?.Invoke(page);
        }

        public IEnumerator FetchDetail(string modeId, string itemId, string extraJson, Action<ExternalDetailInfo, string> done)
        {
            SyncVersion();
            var sb = new StringBuilder();
            sb.Append("/api/v1/modes/").Append(Uri.EscapeDataString(modeId)).Append("/detail?id=")
              .Append(Uri.EscapeDataString(itemId ?? ""));
            if (!string.IsNullOrEmpty(extraJson))
                sb.Append("&extra=").Append(Uri.EscapeDataString(extraJson));

            JObject json = null;
            string err = "";
            yield return SendJson(UnityWebRequest.kHttpVerbGET, sb.ToString(), null, 14, (j, _, e) => { json = j; err = e; });
            if (!string.IsNullOrEmpty(err))
            {
                done?.Invoke(null, err);
                yield break;
            }
            var origin = store.ActiveEndpoint?.Origin ?? "";
            var card = json?["card"] as JObject;
            var detail = new ExternalDetailInfo
            {
                ModeId = modeId,
                ItemId = ((string)card?["id"] ?? itemId ?? "").Trim(),
                Title = ((string)card?["title"] ?? "").Trim(),
                Author = ((string)card?["author"] ?? "").Trim(),
                Cover = ExternalSourceRules.ResolveMediaUrl(origin, lounge ? store.ActiveEndpoint?.MediaOrigin : null, (string)card?["cover"] ?? ""),
                Description = ((string)json?["description"] ?? "").Trim(),
                Year = ((string)json?["year"] ?? "").Trim(),
                Area = ((string)json?["area"] ?? "").Trim(),
                ResumeRouteId = (string)json?["resumeRouteId"] ?? "",
                ResumePageIndex = Math.Max(0, (int?)json?["resumePageIndex"] ?? 0),
                ReadingMode = (string)json?["readingMode"],
                ReadingDirection = (string)json?["readingDirection"],
                ExtraJson = (card?["extra"] as JObject)?.ToString(Formatting.None),
                ResumeEpisodeIndex = Math.Max(0, (int?)json?["resumeEpisodeIndex"] ?? 0),
                ResumePositionSec = Math.Max(0, (int?)json?["resumePositionSec"] ?? 0)
            };
            if (json?["routes"] is JArray routes)
            {
                for (int r = 0; r < routes.Count; r++)
                {
                    if (routes[r] is not JObject rObj) continue;
                    var route = new ExternalRouteInfo
                    {
                        Id = (string)rObj["id"] ?? "",
                        Name = ((string)rObj["name"] ?? "").Trim()
                    };
                    if (string.IsNullOrEmpty(route.Name)) route.Name = $"线路 {r + 1}";
                    if (rObj["episodes"] is JArray eps)
                    {
                        for (int e = 0; e < eps.Count; e++)
                        {
                            var ep = ParseEpisode(eps[e] as JObject, e);
                            if (ep != null) route.Episodes.Add(ep);
                        }
                    }
                    if (route.Episodes.Count > 0)
                    {
                        detail.Routes.Add(route);
                        cachedEpisodes[EpisodeCacheKey(modeId, detail.ItemId, route.Id)] = new List<ExternalEpisodeInfo>(route.Episodes);
                    }
                }
            }
            done?.Invoke(detail, "");
        }

        public IEnumerator ResolveOnlineSource(CatalogMedia media, int partPage, string preferredQuality, Action<PlaybackSourceDescriptor> done, bool forceRefresh = false)
        {
            SyncVersion();
            if (media == null || !ExternalSourceRules.TryParseItemUri(media.Uri, out var modeId, out var itemId, out var uriRouteId, out int uriEpIndex))
            {
                done?.Invoke(new PlaybackSourceDescriptor { Error = "外部源条目标识无效" });
                yield break;
            }
            var meta = GetMeta(media);
            string routeId = !string.IsNullOrEmpty(meta?.RouteId) ? meta.RouteId : uriRouteId;
            int epIndex = partPage > 0 ? partPage - 1 : (meta != null && meta.EpisodeIndex >= 0 ? meta.EpisodeIndex : Math.Max(0, uriEpIndex));
            cachedEpisodes.TryGetValue(EpisodeCacheKey(modeId, itemId, routeId), out var knownEps);
            var episode = knownEps?.Find(e => e.Index == epIndex);
            // A route can have gaps. Never send another episode's ID or playback parameters.
            bool matchingMeta = meta != null && (meta.EpisodeIndex < 0 || meta.EpisodeIndex == epIndex);
            string epId = !string.IsNullOrEmpty(episode?.Id) ? episode.Id : matchingMeta ? meta.EpisodeId : "";

            var body = new JObject
            {
                ["source"] = modeId,
                ["id"] = itemId,
                ["episodeIndex"] = epIndex
            };
            if (!string.IsNullOrEmpty(routeId)) body["routeId"] = routeId;
            if (!string.IsNullOrEmpty(epId)) body["episodeId"] = epId;
            string qualityId = ExternalSourceRules.ProviderQualityId(preferredQuality, modeId == qualityMode ? qualityIds : null);
            if (qualityId.Length > 0) body["quality"] = qualityId;
            string extraToSend = !string.IsNullOrEmpty(episode?.ExtraJson) ? episode.ExtraJson : matchingMeta ? meta.ExtraJson : "";
            if (!string.IsNullOrEmpty(extraToSend))
            {
                try { body["extra"] = JObject.Parse(extraToSend); }
                catch (JsonException) { }
            }

            JObject json = null;
            string err = "";
            yield return SendJson(UnityWebRequest.kHttpVerbPOST, "/api/v1/play", body.ToString(Formatting.None), 18, (j, _, e) => { json = j; err = e; });
            if (!string.IsNullOrEmpty(err))
            {
                done?.Invoke(new PlaybackSourceDescriptor { Error = err });
                yield break;
            }
            var ep = store.ActiveEndpoint;
            if (ep == null)
            {
                done?.Invoke(new PlaybackSourceDescriptor { Error = "外部媒体源已断开" });
                yield break;
            }

            string rawStream = (string)json?["streamUrl"] ?? "";
            string streamUrl = ExternalSourceRules.ResolveMediaUrl(ep.Origin, ep.MediaOrigin, rawStream);
            if (string.IsNullOrEmpty(streamUrl))
            {
                done?.Invoke(new PlaybackSourceDescriptor { Error = "外部源未返回可播放的媒体地址" });
                yield break;
            }
            string rawAudio = (string)json?["audioUrl"] ?? "";
            string audioUrl = ExternalSourceRules.ResolveMediaUrl(ep.Origin, ep.MediaOrigin, rawAudio);
            string streamType = (string)json?["streamType"] ?? "";
            string mime = ExternalSourceRules.MimeTypeForStreamType(streamType);
            bool isLive = (bool?)json?["isLive"] == true;
            int durSec = Math.Max(0, (int?)json?["durationSec"] ?? 0);
            int resumeSec = Math.Max(0, (int?)json?["resumePositionSec"] ?? 0);
            int curEpIdx = Math.Max(0, (int?)json?["currentEpisodeIndex"] ?? epIndex);

            var desc = new PlaybackSourceDescriptor
            {
                ContentKey = media.CanonicalKey,
                Source = ExternalSourceRules.SourceId,
                Title = ((string)json?["title"] ?? media.Title ?? "").Trim(),
                Author = ((string)json?["author"] ?? media.Author ?? "").Trim(),
                AuthorAvatarUrl = ExternalSourceRules.ResolveUrl(ep.Origin, (string)json?["authorAvatar"] ?? media.Avatar ?? ""),
                CoverUrl = ExternalSourceRules.ResolveUrl(ep.Origin, (string)json?["cover"] ?? media.Cover ?? ""),
                ViewType = "flat",
                StereoMode = "mono",
                MimeType = mime,
                Seekable = !isLive,
                BypassCache = true,
                AllowPcRtx3D = false,
                DurationSeconds = durSec,
                StartPositionMs = isLive ? 0L : resumeSec * 1000L,
                PartPage = curEpIdx + 1,
                VideoTrack = new PlaybackTrackSpec
                {
                    MimeType = mime,
                    Codec = (string)json?["videoCodec"] ?? "",
                    BypassCache = true,
                    StrictOriginHeaders = true,
                    DurationMs = durSec * 1000L
                }
            };
            desc.VideoTrack.Urls.Add(streamUrl);
            var serverHeaders = json?["headers"] as JObject;
            CopyHeaders(serverHeaders, desc.VideoTrack.Headers);
            AttachEndpointAuth(ep, streamUrl, desc.VideoTrack.Headers);

            if (!string.IsNullOrEmpty(audioUrl))
            {
                desc.AudioTrack = new PlaybackTrackSpec
                {
                    BypassCache = true,
                    StrictOriginHeaders = true,
                    DurationMs = durSec * 1000L
                };
                desc.AudioTrack.Urls.Add(audioUrl);
                CopyHeaders(serverHeaders, desc.AudioTrack.Headers);
                AttachEndpointAuth(ep, audioUrl, desc.AudioTrack.Headers);
            }

            qualityIds.Clear();
            qualityMode = modeId;
            if (json?["qualities"] is JArray quals)
            {
                for (int i = 0; i < quals.Count; i++)
                {
                    if (quals[i] is not JObject q) continue;
                    string qId = (string)q["id"] ?? "";
                    string qLbl = (string)q["label"] ?? qId;
                    bool active = (bool?)q["active"] == true;
                    if (string.IsNullOrEmpty(qId)) continue;
                    // Keep the same first entry as the quality picker when aliases coincide.
                    qualityIds.TryAdd(MyVulkanSurfacePlugin.NormalizeQualityKey(qId), qId);
                    desc.Qualities.Add(new PlaybackQualityOption
                    {
                        Key = qId,
                        Label = qLbl,
                        Available = true
                    });
                    if (active) desc.ActiveQuality = qId;
                }
            }

            if (json?["episodes"] is JArray eps && eps.Count > 1)
            {
                var epList = new List<ExternalEpisodeInfo>();
                for (int i = 0; i < eps.Count; i++)
                {
                    var parsedEp = ParseEpisode(eps[i] as JObject, i);
                    if (parsedEp == null) continue;
                    epList.Add(parsedEp);
                    desc.Parts.Add(new PlaybackPartInfo
                    {
                        Page = parsedEp.Index + 1,
                        Label = parsedEp.DisplayName,
                        DurationSeconds = parsedEp.DurationSec
                    });
                }
                if (epList.Count > 0)
                    cachedEpisodes[EpisodeCacheKey(modeId, itemId, routeId)] = epList;
            }
            else if (knownEps != null && knownEps.Count > 1)
            {
                for (int i = 0; i < knownEps.Count; i++)
                {
                    desc.Parts.Add(new PlaybackPartInfo
                    {
                        Page = knownEps[i].Index + 1,
                        Label = knownEps[i].DisplayName,
                        DurationSeconds = knownEps[i].DurationSec
                    });
                }
            }

            if (json?["subtitles"] is JArray subs)
            {
                for (int i = 0; i < subs.Count; i++)
                {
                    if (subs[i] is not JObject s) continue;
                    string subUrl = ExternalSourceRules.ResolveUrl(ep.Origin, (string)s["url"] ?? "");
                    if (string.IsNullOrEmpty(subUrl)) continue;
                    string fmt = ((string)s["format"] ?? "").Trim().ToLowerInvariant();
                    string subMime = fmt == "srt" ? "application/x-subrip" : fmt == "vtt" ? "text/vtt" : "";
                    var spec = new ExternalSubtitleSpec
                    {
                        Uri = subUrl,
                        Label = ((string)s["label"] ?? "").Trim(),
                        Language = ((string)s["lang"] ?? "").Trim(),
                        MimeType = subMime
                    };
                    AttachEndpointAuth(ep, subUrl, spec.Headers);
                    desc.ExternalSubtitles.Add(spec);
                }
            }

            // tvcore-1 automatically closes/replaces the previous non-live session when KeepLive is false.
            done?.Invoke(desc);
        }

        public IEnumerator StartQrLogin(string modeId, Action<ExternalQrStartResult> done)
        {
            SyncVersion();
            JObject json = null;
            string err = "";
            string path = $"/api/v1/auth/{Uri.EscapeDataString(modeId ?? "")}/qr/start";
            yield return SendJson(UnityWebRequest.kHttpVerbPOST, path, "{}", 12, (j, _, e) => { json = j; err = e; });
            if (!string.IsNullOrEmpty(err))
            {
                done?.Invoke(new ExternalQrStartResult { Ok = false, Error = err });
                yield break;
            }
            var res = new ExternalQrStartResult
            {
                Ok = true,
                SessionId = (string)json?["sessionId"] ?? "",
                QrUrl = (string)json?["qrUrl"] ?? "",
                UserCode = (string)json?["userCode"] ?? "",
                VerificationUrl = (string)json?["verificationUrl"] ?? "",
                Hint = (string)json?["hint"] ?? "",
                ExpiresInSec = Math.Max(30, (int?)json?["expiresInSec"] ?? 180),
                PollIntervalSec = Mathf.Clamp((int?)json?["pollIntervalSec"] ?? 2, 2, 6)
            };
            if (string.IsNullOrEmpty(res.SessionId))
            {
                res.Ok = false;
                res.Error = "服务端未返回登录二维码会话";
            }
            done?.Invoke(res);
        }

        public IEnumerator PollQrLogin(string modeId, string sessionId, Action<ExternalQrPollResult> done)
        {
            SyncVersion();
            JObject json = null;
            string err = "";
            string path = $"/api/v1/auth/{Uri.EscapeDataString(modeId ?? "")}/qr/poll?sessionId={Uri.EscapeDataString(sessionId ?? "")}";
            yield return SendJson(UnityWebRequest.kHttpVerbGET, path, null, 10, (j, _, e) => { json = j; err = e; });
            if (!string.IsNullOrEmpty(err))
            {
                done?.Invoke(new ExternalQrPollResult { Ok = false, Error = err });
                yield break;
            }
            done?.Invoke(new ExternalQrPollResult
            {
                Ok = true,
                Status = ((string)json?["status"] ?? "").Trim().ToLowerInvariant(),
                Account = (string)json?["account"] ?? "",
                Message = (string)json?["message"] ?? ""
            });
        }

        public IEnumerator LogoutMode(string modeId, Action<bool, string> done)
        {
            SyncVersion();
            string err = "";
            string path = $"/api/v1/auth/{Uri.EscapeDataString(modeId ?? "")}/logout";
            yield return SendJson(UnityWebRequest.kHttpVerbPOST, path, "{}", 10, (_, _, e) => err = e);
            if (string.IsNullOrEmpty(err)) cachedModes.Clear();
            done?.Invoke(string.IsNullOrEmpty(err), err);
        }

        static string EpisodeCacheKey(string modeId, string itemId, string routeId) =>
            (modeId ?? "") + "|" + (itemId ?? "") + "|" + (routeId ?? "");

        static ExternalEpisodeInfo ParseEpisode(JObject obj, int fallbackIndex)
        {
            if (obj == null) return null;
            return new ExternalEpisodeInfo
            {
                Index = (int?)obj["index"] ?? fallbackIndex,
                Id = (string)obj["id"] ?? "",
                Title = ((string)obj["title"] ?? "").Trim(),
                DurationSec = Math.Max(0, (int?)obj["durationSec"] ?? 0),
                Watched = (bool?)obj["watched"] == true,
                ExtraJson = obj["extra"] is JObject ex && ex.HasValues ? ex.ToString(Formatting.None) : ""
            };
        }

        CatalogMedia ParseMediaCard(JObject row, string fallbackMode, string origin, out ExternalItemMeta meta)
        {
            meta = null;
            if (row == null) return null;
            string id = ((string)row["id"] ?? "").Trim();
            if (id.Length == 0) return null;
            string mode = ((string)row["source"] ?? fallbackMode ?? "").Trim();
            if (mode.Length == 0) return null;
            string title = ((string)row["title"] ?? "").Trim();
            string subtitle = ((string)row["subtitle"] ?? "").Trim();
            string author = ((string)row["author"] ?? "").Trim();
            string badge = ((string)row["badge"] ?? "").Trim();
            bool isLive = (bool?)row["isLive"] == true;
            bool isVertical = (bool?)row["isVertical"] == true;
            string aspect = ((string)row["aspect"] ?? "").Trim();
            int totalEps = Math.Max(0, (int?)row["totalEpisodes"] ?? 0);
            int epNum = Math.Max(0, (int?)row["episode"] ?? 0);

            string displayAuthor = author;
            if (string.IsNullOrEmpty(displayAuthor)) displayAuthor = subtitle;
            if (isLive) displayAuthor = string.IsNullOrEmpty(displayAuthor) ? "直播" : "直播 · " + displayAuthor;
            else if (totalEps > 1) displayAuthor = string.IsNullOrEmpty(displayAuthor) ? $"共 {totalEps} 集" : $"{displayAuthor} · {totalEps}集";
            else if (!string.IsNullOrEmpty(badge) && displayAuthor.Length < 14) displayAuthor = string.IsNullOrEmpty(displayAuthor) ? badge : $"{displayAuthor} · {badge}";

            meta = new ExternalItemMeta
            {
                ModeId = mode,
                ItemId = id,
                ExtraJson = row["extra"] is JObject ex && ex.HasValues ? ex.ToString(Formatting.None) : "",
                Aspect = aspect,
                Badge = badge,
                Subtitle = subtitle,
                IsLive = isLive,
                IsVertical = isVertical,
                Episode = epNum,
                TotalEpisodes = totalEps,
                MediaKind = (string)row["mediaKind"],
                Artist = author,
                Album = (string)row["album"],
                Entitlement = (string)row["entitlement"]
            };
            return new CatalogMedia
            {
                Source = ExternalSourceRules.SourceId,
                Uri = ExternalSourceRules.BuildItemUri(mode, id),
                ExternalCoverAspect = ExternalSourceRules.CoverAspect(aspect, isVertical),
                ExternalAuthorChannel = id.StartsWith("user:", StringComparison.Ordinal) && id.Length > 5
                    && id.Substring(5) == (string)row["authorId"] ? "author:" + id.Substring(5) : null,
                Title = title.Length > 0 ? title : id,
                Author = displayAuthor,
                Cover = ExternalSourceRules.ResolveMediaUrl(origin, lounge ? store.ActiveEndpoint?.MediaOrigin : null, (string)row["cover"] ?? ""),
                Avatar = ExternalSourceRules.ResolveUrl(origin, (string)row["avatar"] ?? ""),
                Duration = Math.Max(0, (int?)row["durationSec"] ?? 0),
                Native = false,
                Layout = "mono",
                Projection = "flat"
            };
        }

        static void CopyHeaders(JObject src, Dictionary<string, string> dst)
        {
            if (src == null || dst == null) return;
            foreach (var prop in src.Properties())
            {
                string key = (prop.Name ?? "").Trim();
                if (PlaybackSourceDescriptor.IsForbiddenHeader(key)) continue;
                if (prop.Value == null || prop.Value.Type == JTokenType.Null) continue;
                string val = prop.Value.ToString().Replace("\r", "").Replace("\n", "").Replace("\0", "");
                dst[key] = val;
            }
        }

        void AttachEndpointAuth(ExternalSourceEndpoint ep, string url, Dictionary<string, string> dst)
        {
            if (dst == null || !store.TryGetAuthHeader(ep, url, out var hName, out var hVal)) return;
            dst[hName] = hVal;
        }
    }
}
