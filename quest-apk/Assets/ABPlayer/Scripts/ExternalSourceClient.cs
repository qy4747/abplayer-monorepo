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
        public string AuthorId = "";
        public string MediaKind, Album, Entitlement, Artist;
#if ABPLAYER_PICO
        internal long DouyinLikes = -1;
        internal bool HasPhotos;
#endif
    }

    internal sealed class ExternalAuthorProfile
    {
        public string AuthorId = "";
        public string Name = "";
        public string Avatar = "";
        public string Subtitle = "";
        public string Signature = "";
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
        int playRequestSeq;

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
            playRequestSeq++;
#if ABPLAYER_PICO
            douyinVersion++;
#endif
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
            if (ep.Kind == ExternalEndpointKind.LocalBoundService && !store.SyncLocalBindingState(ep))
            {
                bool ok = false;
                string err = "";
                yield return store.EnsureLocalBound(ep, (s, m) => { ok = s; err = m; }, forceRefresh: ep.NeedsForceRefresh);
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

        IEnumerator SendJson(string method, string pathAndQuery, string jsonBody, int timeoutSec, Action<JObject, long, string> done, Func<bool> isCancelled = null)
        {
            SyncVersion();
            var selected = store.ActiveEndpoint;
            int version = store.StateVersion;
            bool playing = string.Equals(method, UnityWebRequest.kHttpVerbPOST, StringComparison.OrdinalIgnoreCase) &&
                           pathAndQuery == "/api/v1/play";
            int playRequest = playing ? ++playRequestSeq : 0;
            bool Cancelled() => isCancelled != null && isCancelled();
            bool Superseded(ExternalSourceEndpoint current)
            {
                bool endpointChanged = current != store.ActiveEndpoint || store.StateVersion != version;
                bool trackEndpoint = playing || current?.Kind == ExternalEndpointKind.LocalBoundService;
                return ExternalSourceRules.IsRequestSuperseded(trackEndpoint && endpointChanged, playing, playRequest, playRequestSeq, Cancelled());
            }
            if (Cancelled())
            {
                done?.Invoke(null, 0, "外部源请求已更新");
                yield break;
            }
            ExternalSourceEndpoint ep = null;
            string readyErr = "";
            yield return EnsureReady((e, err) => { ep = e; readyErr = err; });
            if (Cancelled())
            {
                done?.Invoke(null, 0, "外部源请求已更新");
                yield break;
            }
            if (ep == null)
            {
                done?.Invoke(null, 0, readyErr);
                yield break;
            }
            if (selected != null && ep != selected && (playing || ep.Kind == ExternalEndpointKind.LocalBoundService))
            {
                done?.Invoke(null, 0, lounge ? "媒体源已变更，请重新选择" : "外部源请求已更新");
                yield break;
            }

            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (lounge && ep != store.ActiveEndpoint)
                {
                    done?.Invoke(null, 0, "媒体源已变更，请重新选择");
                    yield break;
                }
                if (Superseded(ep))
                {
                    done?.Invoke(null, 0, "外部源请求已更新");
                    yield break;
                }
                int bindingRevision = ep.BindingRevision;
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
                if (isCancelled == null)
                {
                    yield return req.SendWebRequest();
                }
                else
                {
                    var op = req.SendWebRequest();
                    while (!op.isDone)
                    {
                        if (Cancelled())
                        {
                            req.Abort();
                            done?.Invoke(null, 0, "外部源请求已更新");
                            yield break;
                        }
                        yield return null;
                    }
                }

                if (lounge && ep != store.ActiveEndpoint)
                {
                    done?.Invoke(null, 0, "媒体源已变更，请重新选择");
                    yield break;
                }
                if (Superseded(ep))
                {
                    done?.Invoke(null, 0, "外部源请求已更新");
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
                bool local = ep.Kind == ExternalEndpointKind.LocalBoundService;
                bool retryLocal = connectionError || authError;
                bool forceRefresh = true;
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
                    if (ExternalSourceRules.ShouldInvalidateLocalBinding(local, connectionError, authError, retryLocal, attempt))
                        store.MarkLocalBindingStale(ep, bindingRevision, forceRefresh: true);
                }
                if (attempt == 0 && local && retryLocal)
                {
                    bool rebound = false;
                    string bindError = "";
                    yield return store.EnsureLocalBound(ep, (s, e) => { rebound = s; bindError = e; }, forceRefresh);
                    if (Superseded(ep))
                    {
                        done?.Invoke(null, 0, "外部源请求已更新");
                        yield break;
                    }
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

        public IEnumerator FetchChannels(string modeId, bool forceRefresh, Action<List<ExternalChannelTab>, string> done, Func<bool> isCancelled = null)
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
            yield return SendJson(UnityWebRequest.kHttpVerbGET, path, null, 10, (j, _, e) => { json = j; err = e; }, isCancelled);
            if (isCancelled != null && isCancelled())
                yield break;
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

        static bool? ReadOptionalBool(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Undefined) return null;
            if (token.Type == JTokenType.Boolean) return (bool)token;
            if (token.Type == JTokenType.Integer)
                return ExternalSourceRules.TryParseIntegerBool(ReadStringToken(token));
            if (token.Type == JTokenType.String)
            {
                string s = ((string)token ?? "").Trim();
                if (string.Equals(s, "true", StringComparison.OrdinalIgnoreCase) || s == "1") return true;
                if (string.Equals(s, "false", StringComparison.OrdinalIgnoreCase) || s == "0") return false;
            }
            return null;
        }

        static string ReadStringToken(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Undefined) return "";
            if (token.Type == JTokenType.String) return (string)token ?? "";
            if (token.Type == JTokenType.Integer)
            {
                if (token is JValue jv)
                    return ExternalSourceRules.FormatIntegerTokenValue(jv.Value);
                return token.ToString(Newtonsoft.Json.Formatting.None);
            }
            return "";
        }

        static int ReadIntToken(JToken token, int fallback = 0)
        {
            if (token == null || token.Type == JTokenType.Null || token.Type == JTokenType.Undefined) return fallback;
            if (token.Type == JTokenType.Integer)
                return ExternalSourceRules.TryParseBoundedInt(ReadStringToken(token), fallback);
            if (token.Type == JTokenType.Float)
            {
                try
                {
                    double d = token.Value<double>();
                    return double.IsFinite(d) && d >= int.MinValue && d <= int.MaxValue ? (int)d : fallback;
                }
                catch
                {
                    return fallback;
                }
            }
            if (token.Type == JTokenType.String)
                return ExternalSourceRules.TryParseBoundedInt((string)token, fallback);
            return fallback;
        }

        // Personal feeds, detail lookups, and playback resolution may fall back to on-device
        // WebView signing (20s default budget after an initial direct probe); keep a 25s ceiling
        // so cold-start WebView signing finishes without stalling unrelated sources indefinitely.
        const int WebSignedRequestTimeoutSec = 25;

        public IEnumerator FetchFeed(string modeId, string channelId, string cursor,
            IReadOnlyDictionary<string, string> selections, Action<CatalogPage, List<ExternalFilterGroup>> done,
            Action<ExternalAuthorProfile> onAuthor = null, Func<bool> isCancelled = null)
        {
            SyncVersion();
            string path = ExternalSourceRules.FeedPath(modeId, channelId, cursor, selections);
            int version = store.StateVersion;
            JObject json = null;
            string err = "";
            yield return SendJson(UnityWebRequest.kHttpVerbGET, path, null, WebSignedRequestTimeoutSec, (j, _, e) => { json = j; err = e; }, isCancelled);
            if (isCancelled != null && isCancelled())
                yield break;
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
            if (json?["hero"] is JObject hero)
            {
                string heroId = ReadStringToken(hero["id"]).Trim();
                string heroAuthorId = ReadStringToken(hero["authorId"]).Trim();
                if (ExternalSourceRules.IsAuthorHeroCard(heroId, heroAuthorId, channelId))
                {
                    var heroExtra = hero["extra"] as JObject;
                    string heroAvatarRaw = ReadStringToken(hero["cover"]).Trim();
                    if (heroAvatarRaw.Length == 0) heroAvatarRaw = ReadStringToken(hero["avatar"]).Trim();
                    if (heroAvatarRaw.Length == 0) heroAvatarRaw = ReadStringToken(hero["authorAvatar"]).Trim();
                    if (heroAvatarRaw.Length == 0 && heroExtra != null) heroAvatarRaw = ReadStringToken(heroExtra["authorAvatar"]).Trim();
                    string heroName = ReadStringToken(hero["title"]).Trim();
                    if (heroName.Length == 0) heroName = ReadStringToken(hero["author"]).Trim();
                    onAuthor?.Invoke(new ExternalAuthorProfile
                    {
                        AuthorId = heroAuthorId,
                        Name = heroName,
                        Avatar = ExternalSourceRules.ResolveUrl(origin, heroAvatarRaw),
                        Subtitle = ReadStringToken(hero["subtitle"]).Trim(),
                        Signature = heroExtra != null ? ReadStringToken(heroExtra["signature"]).Trim() : ""
                    });
                }
                else
                {
                    Collect(hero);
                }
            }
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
            page.Next = ExternalSourceRules.ResolveNextCursor(ReadOptionalBool(json?["hasMore"]), ReadStringToken(json?["nextCursor"]));
            done?.Invoke(page, string.IsNullOrEmpty(cursor) && json?["filters"] is JArray filterRows
                ? ExternalFilterGroup.Parse(filterRows)
                : null);
        }

        public IEnumerator Search(string modeId, string query, string cursor, Action<CatalogPage> done, Func<bool> isCancelled = null)
        {
            SyncVersion();
            var sb = new StringBuilder("/api/v1/search?q=").Append(Uri.EscapeDataString(query ?? ""));
            if (!string.IsNullOrEmpty(modeId))
                sb.Append("&mode=").Append(Uri.EscapeDataString(modeId));
            if (!string.IsNullOrEmpty(cursor))
                sb.Append("&cursor=").Append(Uri.EscapeDataString(cursor));

            int version = store.StateVersion;
            JObject json = null;
            string err = "";
            // Core search bounds itself to 12s internally; keep 15s here rather than stretching all sources.
            yield return SendJson(UnityWebRequest.kHttpVerbGET, sb.ToString(), null, 15, (j, _, e) => { json = j; err = e; }, isCancelled);
            if (isCancelled != null && isCancelled())
                yield break;
            if (version != store.StateVersion)
            {
                if (lounge) done?.Invoke(new CatalogPage { Message = "媒体源已变更，请重新选择" });
                yield break;
            }
            if (!string.IsNullOrEmpty(err))
            {
                done?.Invoke(new CatalogPage { Message = err });
                yield break;
            }
            var origin = store.ActiveEndpoint?.Origin ?? "";
            var page = new CatalogPage();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            string firstSectionErr = "";
            var sectionCursors = new List<(string modeId, bool? hasMore, string nextCursor)>();
            if (json?["sections"] is JArray sections)
            {
                for (int s = 0; s < sections.Count; s++)
                {
                    if (sections[s] is not JObject sec) continue;
                    string secMode = (ReadStringToken(sec["source"]).Length > 0 ? ReadStringToken(sec["source"]) : (modeId ?? "")).Trim();
                    if (lounge && secMode != modeId) continue;
                    string secErr = ReadStringToken(sec["error"]).Trim();
                    if (secErr.Length > 0 && firstSectionErr.Length == 0) firstSectionErr = secErr;
                    sectionCursors.Add((secMode, ReadOptionalBool(sec["hasMore"]), ReadStringToken(sec["nextCursor"])));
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
            page.Next = ExternalSourceRules.ResolveSearchNextCursor(
                modeId, sectionCursors, ReadOptionalBool(json?["hasMore"]), ReadStringToken(json?["nextCursor"]));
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
            yield return SendJson(UnityWebRequest.kHttpVerbGET, sb.ToString(), null, WebSignedRequestTimeoutSec, (j, _, e) => { json = j; err = e; });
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

        internal void RememberQualities(PlaybackSourceDescriptor desc)
        {
            qualityIds.Clear();
            qualityMode = desc.ExternalModeId;
            // Keep the same first entry as the quality picker when aliases coincide.
            foreach (var quality in desc.Qualities)
                qualityIds.TryAdd(MyVulkanSurfacePlugin.NormalizeQualityKey(quality.Key), quality.Key);
        }

        public IEnumerator ResolveOnlineSource(CatalogMedia media, int partPage, string preferredQuality, Action<PlaybackSourceDescriptor> done, bool forceRefresh = false, bool preparing = false)
        {
            if (media != null && !string.IsNullOrEmpty(media.ExternalEndpointId))
            {
                var targetEp = store.FindById(media.ExternalEndpointId);
                if (targetEp == null && store.HasAnyEndpoint)
                {
                    string epTitle = string.IsNullOrEmpty(media.ExternalEndpointName) ? media.ExternalEndpointId : media.ExternalEndpointName;
                    done?.Invoke(new PlaybackSourceDescriptor { Error = $"未找到该视频所属的第三方源插件「{epTitle}」" });
                    yield break;
                }
                if (targetEp != null && store.ActiveEndpoint != targetEp)
                {
                    if (preparing) yield break;
                    store.SelectEndpoint(targetEp.Id);
                }
            }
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
            string epId = !string.IsNullOrEmpty(episode?.Id)
                ? episode.Id
                : matchingMeta && !string.IsNullOrEmpty(meta.EpisodeId)
                    ? meta.EpisodeId
                    : (uriEpIndex == epIndex && !string.IsNullOrEmpty(media.ExternalEpisodeId) ? media.ExternalEpisodeId : "");

            if ((uriEpIndex >= 0 || partPage > 0) && string.IsNullOrEmpty(epId) && knownEps == null)
            {
                string detailExtra = !string.IsNullOrEmpty(media.ExternalCardExtraJson)
                    ? media.ExternalCardExtraJson
                    : (media.ExternalExtraJson ?? "");
                yield return FetchDetail(modeId, itemId, detailExtra, (_, _) => { });
                cachedEpisodes.TryGetValue(EpisodeCacheKey(modeId, itemId, routeId), out knownEps);
                episode = knownEps?.Find(e => e.Index == epIndex);
                if (!string.IsNullOrEmpty(episode?.Id))
                    epId = episode.Id;
            }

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
            string extraToSend = !string.IsNullOrEmpty(episode?.ExtraJson)
                ? episode.ExtraJson
                : matchingMeta && !string.IsNullOrEmpty(meta.ExtraJson)
                    ? meta.ExtraJson
                    : (media.ExternalExtraJson ?? "");
            if (!string.IsNullOrEmpty(extraToSend))
            {
                try { body["extra"] = JObject.Parse(extraToSend); }
                catch (JsonException) { }
            }

            JObject json = null;
            string err = "";
            yield return SendJson(UnityWebRequest.kHttpVerbPOST, "/api/v1/play", body.ToString(Formatting.None), WebSignedRequestTimeoutSec, (j, _, e) => { json = j; err = e; });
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
                ExternalAuthorId = ((string)json?["authorId"] ?? media.ExternalAuthorId ?? "").Trim(),
                ExternalModeId = modeId,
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

            if (json?["qualities"] is JArray quals)
            {
                for (int i = 0; i < quals.Count; i++)
                {
                    if (quals[i] is not JObject q) continue;
                    string qId = (string)q["id"] ?? "";
                    string qLbl = (string)q["label"] ?? qId;
                    bool active = (bool?)q["active"] == true;
                    if (string.IsNullOrEmpty(qId)) continue;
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

#if ABPLAYER_PICO
            if (!isLive && DouyinSession.Supports(ep, modeId))
                desc.Douyin = DouyinSession.Read(json, itemId, desc.ExternalAuthorId, douyinVersion);
#endif
            if (!preparing) RememberQualities(desc);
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
            string id = ReadStringToken(row["id"]).Trim();
            if (id.Length == 0) return null;
            string rawSource = ReadStringToken(row["source"]).Trim();
            string mode = (rawSource.Length > 0 ? rawSource : (fallbackMode ?? "")).Trim();
            if (mode.Length == 0) return null;
            string title = ReadStringToken(row["title"]).Trim();
            string subtitle = ReadStringToken(row["subtitle"]).Trim();
            string author = ReadStringToken(row["author"]).Trim();
            string badge = ReadStringToken(row["badge"]).Trim();
            bool isLive = ReadOptionalBool(row["isLive"]) == true;
            bool isVertical = ReadOptionalBool(row["isVertical"]) == true;
            string aspect = ReadStringToken(row["aspect"]).Trim();
            int totalEps = Math.Max(0, ReadIntToken(row["totalEpisodes"]));
            int epNum = Math.Max(0, ReadIntToken(row["episode"]));

            string displayAuthor = author;
            if (string.IsNullOrEmpty(displayAuthor)) displayAuthor = subtitle;
            if (isLive) displayAuthor = string.IsNullOrEmpty(displayAuthor) ? "直播" : "直播 · " + displayAuthor;
            else if (totalEps > 1) displayAuthor = string.IsNullOrEmpty(displayAuthor) ? $"共 {totalEps} 集" : $"{displayAuthor} · {totalEps}集";
            else if (!string.IsNullOrEmpty(badge) && displayAuthor.Length < 14) displayAuthor = string.IsNullOrEmpty(displayAuthor) ? badge : $"{displayAuthor} · {badge}";

            var extraObj = row["extra"] as JObject;
            string mediaKind = ReadStringToken(row["mediaKind"]);
            string album = ReadStringToken(row["album"]);
            string entitlement = ReadStringToken(row["entitlement"]);
            string authorId = ReadStringToken(row["authorId"]).Trim();
            string coverRaw = ReadStringToken(row["cover"]);
            string avatarRaw = ReadStringToken(row["avatar"]).Trim();
            if (avatarRaw.Length == 0) avatarRaw = ReadStringToken(row["authorAvatar"]).Trim();
            if (avatarRaw.Length == 0 && extraObj != null) avatarRaw = ReadStringToken(extraObj["authorAvatar"]).Trim();
            int durationSec = Math.Max(0, ReadIntToken(row["durationSec"]));

            meta = new ExternalItemMeta
            {
                ModeId = mode,
                ItemId = id,
                ExtraJson = extraObj != null && extraObj.HasValues ? extraObj.ToString(Formatting.None) : "",
#if ABPLAYER_PICO
                DouyinLikes = mode == "douyin" && extraObj?["likes"] != null ? DouyinSession.Count(extraObj["likes"]) : -1,
                HasPhotos = DouyinSession.Count(extraObj?["photoCount"]) > 0,
#endif
                Aspect = aspect,
                Badge = badge,
                Subtitle = subtitle,
                IsLive = isLive,
                IsVertical = isVertical,
                Episode = epNum,
                TotalEpisodes = totalEps,
                AuthorId = authorId,
                MediaKind = mediaKind.Length > 0 ? mediaKind : null,
                Artist = author,
                Album = album.Length > 0 ? album : null,
                Entitlement = entitlement.Length > 0 ? entitlement : null
            };
            var activeEp = store.ActiveEndpoint;
            return new CatalogMedia
            {
                Source = ExternalSourceRules.SourceId,
                Uri = ExternalSourceRules.BuildItemUri(mode, id),
                ExternalEndpointId = activeEp?.Id,
                ExternalEndpointName = activeEp?.Name,
                ExternalCoverAspect = ExternalSourceRules.CoverAspect(aspect, isVertical),
                ExternalAuthorChannel = ExternalSourceRules.TryParseAuthorCardChannel(id, authorId),
                ExternalAuthorId = authorId,
                ExternalModeId = mode,
                ExternalRawAuthor = author,
                ExternalExtraJson = meta.ExtraJson,
                ExternalTotalEpisodes = totalEps,
                Title = title.Length > 0 ? title : id,
                Author = displayAuthor,
                Cover = ExternalSourceRules.ResolveMediaUrl(origin, lounge ? activeEp?.MediaOrigin : null, coverRaw),
                Avatar = ExternalSourceRules.ResolveUrl(origin, avatarRaw),
                Duration = durationSec,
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
