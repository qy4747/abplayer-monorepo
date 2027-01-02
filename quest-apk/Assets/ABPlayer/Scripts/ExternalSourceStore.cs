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
    public enum ExternalEndpointKind
    {
        RemoteHttp = 0,
        LocalBoundService = 1
    }

    public sealed class ExternalSourceEndpoint
    {
        public string Id = "";
        public ExternalEndpointKind Kind;
        public string Name = ExternalSourceRules.DefaultDisplayName;
        public string Dialect = ExternalSourceRules.DialectTvCore1;
        public string Origin = "";
        public string MediaOrigin = "";
        public string AuthMode = ExternalSourceRules.AuthPassword;
        // Remote secret or ephemeral local bearer token; never logged or persisted in plaintext.
        internal string Secret = "";
        // LocalBoundService metadata.
        public string PackageName = "";
        public string ServiceName = "";
        public bool HasAuthUi;
        public string[] AuthModes = Array.Empty<string>();
        public bool IsBound;
#if ABPLAYER_PICO && !UNITY_EDITOR
        internal float RebindAfter;
#endif
        internal int BindingRevision;
        internal bool NeedsForceRefresh;
        public string LastError = "";
    }

    /// <summary>
    /// Manages configured remote HTTP external sources (with Android Keystore AES-GCM secret storage)
    /// and discovered standalone local Android Bound Service plugin APKs.
    /// </summary>
    public sealed class ExternalSourceStore
    {
        const string RemotePrefsKey = "ABPlayer.ExternalSource.Remote.v1";
        const string ActiveEndpointPrefsKey = "ABPlayer.ExternalSource.ActiveId.v1";
        const string EndpointOrderPrefsKey = "ABPlayer.ExternalSource.Order.v1";
        const string ActiveModePrefsKey = "ABPlayer.ExternalSource.ActiveModeByEndpoint.v1";
        const string ModeOrderPrefsKey = "ABPlayer.ExternalSource.ModeOrderByEndpoint.v1";
        const string HiddenModesPrefsKey = "ABPlayer.ExternalSource.HiddenModesByEndpoint.v1";
        const string ScopedOrderPrefsKey = "ABPlayer.ExternalSource.ScopedOrder.v1";
        const string ScopedSelectionPrefsKey = "ABPlayer.ExternalSource.ScopedSelection.v1";
        const string PreviewCredentialKey = "fixture.ext.credential";

        readonly Dictionary<string, string> preview;
        readonly List<ExternalSourceEndpoint> endpoints = new();
        ExternalSourceEndpoint remoteEndpoint;
        readonly List<ExternalSourceEndpoint> localEndpoints = new();
        string activeEndpointId = "";
        string sessionCookieOrigin = "";
        string sessionCookieValue = "";
        int stateVersion = 1;

        public event Action Changed;
        public int StateVersion => stateVersion;
        public IReadOnlyList<ExternalSourceEndpoint> Endpoints => endpoints;
        public bool HasAnyEndpoint => endpoints.Count > 0;
        public bool HasRemoteEndpoint => remoteEndpoint != null;
        public string RemoteOrigin => remoteEndpoint?.Origin ?? "";
        public string RemoteAuthMode => remoteEndpoint?.AuthMode ?? ExternalSourceRules.AuthPassword;
        public string RemoteName => remoteEndpoint?.Name ?? "";
        public ExternalSourceEndpoint ActiveEndpoint => FindById(activeEndpointId) ?? (endpoints.Count > 0 ? endpoints[0] : null);
        internal bool IsPreview => preview != null;

        internal ExternalSourceStore(Dictionary<string, string> preview = null)
        {
            this.preview = preview;
            LoadRemoteFromPrefs();
            RebuildEndpointList(notify: false);
        }

        public ExternalSourceEndpoint FindById(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            for (int i = 0; i < endpoints.Count; i++)
                if (string.Equals(endpoints[i].Id, id, StringComparison.Ordinal))
                    return endpoints[i];
            return null;
        }

        public void SelectEndpoint(string id)
        {
            var next = FindById(id);
            if (next == null) return;
            var prev = ActiveEndpoint;
            if (prev == next && GetPref(ActiveEndpointPrefsKey) == next.Id) return;
            if (prev != null && prev.Kind == ExternalEndpointKind.LocalBoundService && prev.Id != next.Id)
                UnbindActiveLocal();
            activeEndpointId = next.Id;
            SetPref(ActiveEndpointPrefsKey, activeEndpointId);
            FlushPrefs();
            if (prev == next) return;
            ClearSessionCookie();
            stateVersion++;
            Changed?.Invoke();
        }

        public void MoveEndpoint(string id, int step)
        {
            int from = endpoints.FindIndex(ep => ep.Id == id);
            int to = from + step;
            if (from < 0 || (step != -1 && step != 1) || to < 0 || to >= endpoints.Count) return;
            (endpoints[from], endpoints[to]) = (endpoints[to], endpoints[from]);
            SetPref(EndpointOrderPrefsKey, string.Join("\n", endpoints.ConvertAll(ep => ep.Id)));
            FlushPrefs();
        }

        public string GetSavedMode(string endpointId)
        {
            if (string.IsNullOrEmpty(endpointId)) return "";
            var map = ReadPrefObject(ActiveModePrefsKey);
            return ((string)map[endpointId] ?? "").Trim();
        }

        public void SetSavedMode(string endpointId, string modeId)
        {
            if (string.IsNullOrEmpty(endpointId) || string.IsNullOrEmpty(modeId)) return;
            var map = ReadPrefObject(ActiveModePrefsKey);
            if (string.Equals((string)map[endpointId], modeId, StringComparison.Ordinal)) return;
            map[endpointId] = modeId;
            SetPref(ActiveModePrefsKey, map.ToString(Formatting.None));
            FlushPrefs();
        }

        public bool HasSavedModeOrder(string endpointId)
        {
            if (string.IsNullOrEmpty(endpointId)) return false;
            var map = ReadPrefObject(ModeOrderPrefsKey);
            return map[endpointId] is JArray arr && arr.Count > 0;
        }

        public List<string> GetSavedModeOrder(string endpointId)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(endpointId)) return list;
            var map = ReadPrefObject(ModeOrderPrefsKey);
            if (map[endpointId] is JArray arr)
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    string id = ((string)arr[i] ?? "").Trim();
                    if (id.Length > 0 && !list.Contains(id)) list.Add(id);
                }
            }
            return list;
        }

        public List<string> OrderModeIds(string endpointId, IReadOnlyList<string> currentModeIds)
        {
            if (currentModeIds == null || currentModeIds.Count == 0) return new List<string>();
            if (string.IsNullOrEmpty(endpointId)) return ExternalSourceRules.ApplySavedOrder(currentModeIds, null);
            return ExternalSourceRules.ApplySavedOrder(currentModeIds, GetSavedModeOrder(endpointId));
        }

        public List<string> MoveModeId(string endpointId, IReadOnlyList<string> currentModeIds, string modeId, int targetIndex)
        {
            var ordered = OrderModeIds(endpointId, currentModeIds);
            if (string.IsNullOrEmpty(endpointId) || ordered.Count <= 1 || string.IsNullOrEmpty(modeId))
                return ordered;
            var next = ExternalSourceRules.ReorderId(ordered, modeId, targetIndex);
            bool changed = next.Count == ordered.Count;
            if (changed)
            {
                changed = false;
                for (int i = 0; i < next.Count; i++)
                {
                    if (!string.Equals(next[i], ordered[i], StringComparison.Ordinal))
                    {
                        changed = true;
                        break;
                    }
                }
            }
            if (changed) SaveModeOrder(endpointId, next);
            return next;
        }

        internal void ApplyModeOrder(string endpointId, List<ExternalModeInfo> modes)
        {
            if (string.IsNullOrEmpty(endpointId) || modes == null || modes.Count <= 1) return;
            var currentIds = new List<string>(modes.Count);
            var byId = new Dictionary<string, ExternalModeInfo>(StringComparer.Ordinal);
            for (int i = 0; i < modes.Count; i++)
            {
                var m = modes[i];
                if (m == null || string.IsNullOrEmpty(m.Id) || byId.ContainsKey(m.Id)) continue;
                currentIds.Add(m.Id);
                byId[m.Id] = m;
            }
            var orderedIds = OrderModeIds(endpointId, currentIds);
            modes.Clear();
            for (int i = 0; i < orderedIds.Count; i++)
                if (byId.TryGetValue(orderedIds[i], out var item))
                    modes.Add(item);
        }

        internal bool MoveMode(string endpointId, List<ExternalModeInfo> modes, string modeId, int targetIndex)
        {
            if (string.IsNullOrEmpty(endpointId) || modes == null || modes.Count <= 1 || string.IsNullOrEmpty(modeId))
                return false;
            int from = modes.FindIndex(m => m != null && string.Equals(m.Id, modeId, StringComparison.Ordinal));
            if (from < 0) return false;
            int to = Mathf.Clamp(targetIndex, 0, modes.Count - 1);
            if (from == to) return false;
            var item = modes[from];
            modes.RemoveAt(from);
            modes.Insert(to, item);
            var ids = new List<string>(modes.Count);
            for (int i = 0; i < modes.Count; i++)
                if (modes[i] != null && !string.IsNullOrEmpty(modes[i].Id))
                    ids.Add(modes[i].Id);
            SaveModeOrder(endpointId, ids);
            return true;
        }

        public void ClearModeOrder(string endpointId)
        {
            if (string.IsNullOrEmpty(endpointId)) return;
            var map = ReadPrefObject(ModeOrderPrefsKey);
            if (!map.Remove(endpointId)) return;
            SetPref(ModeOrderPrefsKey, map.ToString(Formatting.None));
            FlushPrefs();
        }

        void SaveModeOrder(string endpointId, IReadOnlyList<string> orderedIds)
        {
            var map = ReadPrefObject(ModeOrderPrefsKey);
            var arr = new JArray();
            for (int i = 0; i < orderedIds.Count; i++)
                if (!string.IsNullOrEmpty(orderedIds[i]))
                    arr.Add(orderedIds[i]);
            map[endpointId] = arr;
            SetPref(ModeOrderPrefsKey, map.ToString(Formatting.None));
            FlushPrefs();
        }

        internal void SaveExplicitModeOrder(string endpointId, IReadOnlyList<ExternalModeInfo> modes)
        {
            if (string.IsNullOrEmpty(endpointId) || modes == null || modes.Count == 0) return;
            var ids = new List<string>(modes.Count);
            for (int i = 0; i < modes.Count; i++)
                if (modes[i] != null && !string.IsNullOrEmpty(modes[i].Id) && !ids.Contains(modes[i].Id))
                    ids.Add(modes[i].Id);
            SaveModeOrder(endpointId, ids);
        }

        public bool HasHiddenModes(string endpointId) => GetHiddenModes(endpointId).Count > 0;

        public HashSet<string> GetHiddenModes(string endpointId)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(endpointId)) return set;
            var map = ReadPrefObject(HiddenModesPrefsKey);
            if (map[endpointId] is JArray arr)
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    string id = ((string)arr[i] ?? "").Trim();
                    if (id.Length > 0) set.Add(id);
                }
            }
            return set;
        }

        public bool SetModeHidden(string endpointId, string modeId, bool hidden)
        {
            if (string.IsNullOrEmpty(endpointId) || string.IsNullOrEmpty(modeId)) return false;
            var set = GetHiddenModes(endpointId);
            bool changed = hidden ? set.Add(modeId) : set.Remove(modeId);
            if (!changed) return false;
            var map = ReadPrefObject(HiddenModesPrefsKey);
            if (set.Count == 0) map.Remove(endpointId);
            else
            {
                var arr = new JArray();
                foreach (var id in set) arr.Add(id);
                map[endpointId] = arr;
            }
            SetPref(HiddenModesPrefsKey, map.ToString(Formatting.None));
            FlushPrefs();
            return true;
        }

        public void ClearHiddenModes(string endpointId)
        {
            if (string.IsNullOrEmpty(endpointId)) return;
            var map = ReadPrefObject(HiddenModesPrefsKey);
            if (!map.Remove(endpointId)) return;
            SetPref(HiddenModesPrefsKey, map.ToString(Formatting.None));
            FlushPrefs();
        }

        public bool HasSavedScopedOrder(string scopeKey)
        {
            if (string.IsNullOrEmpty(scopeKey)) return false;
            var map = ReadPrefObject(ScopedOrderPrefsKey);
            return map[scopeKey] is JArray arr && arr.Count > 0;
        }

        public List<string> GetSavedScopedOrder(string scopeKey)
        {
            var list = new List<string>();
            if (string.IsNullOrEmpty(scopeKey)) return list;
            var map = ReadPrefObject(ScopedOrderPrefsKey);
            if (map[scopeKey] is JArray arr)
            {
                for (int i = 0; i < arr.Count; i++)
                {
                    string id = ((string)arr[i] ?? "").Trim();
                    if (id.Length > 0 && !list.Contains(id)) list.Add(id);
                }
            }
            return list;
        }

        public List<string> OrderScopedIds(string scopeKey, IReadOnlyList<string> currentIds)
        {
            if (currentIds == null || currentIds.Count == 0) return new List<string>();
            if (string.IsNullOrEmpty(scopeKey)) return ExternalSourceRules.ApplySavedOrder(currentIds, null);
            return ExternalSourceRules.ApplySavedOrder(currentIds, GetSavedScopedOrder(scopeKey));
        }

        public bool MoveScopedId(string scopeKey, IReadOnlyList<string> currentIds, string targetId, int targetIndex, out List<string> reordered)
        {
            reordered = OrderScopedIds(scopeKey, currentIds);
            if (string.IsNullOrEmpty(scopeKey) || reordered.Count <= 1 || string.IsNullOrEmpty(targetId))
                return false;
            var next = ExternalSourceRules.ReorderId(reordered, targetId, targetIndex);
            bool changed = next.Count == reordered.Count;
            if (changed)
            {
                changed = false;
                for (int i = 0; i < next.Count; i++)
                {
                    if (!string.Equals(next[i], reordered[i], StringComparison.Ordinal))
                    {
                        changed = true;
                        break;
                    }
                }
            }
            if (!changed) return false;
            reordered = next;
            var map = ReadPrefObject(ScopedOrderPrefsKey);
            var arr = new JArray();
            for (int i = 0; i < next.Count; i++)
                if (!string.IsNullOrEmpty(next[i])) arr.Add(next[i]);
            map[scopeKey] = arr;
            SetPref(ScopedOrderPrefsKey, map.ToString(Formatting.None));
            FlushPrefs();
            return true;
        }

        public void ClearScopedOrder(string scopeKey)
        {
            if (string.IsNullOrEmpty(scopeKey)) return;
            var map = ReadPrefObject(ScopedOrderPrefsKey);
            if (!map.Remove(scopeKey)) return;
            SetPref(ScopedOrderPrefsKey, map.ToString(Formatting.None));
            FlushPrefs();
        }

        public string GetSavedScopedSelection(string scopeKey)
        {
            if (string.IsNullOrEmpty(scopeKey)) return "";
            var map = ReadPrefObject(ScopedSelectionPrefsKey);
            return ((string)map[scopeKey] ?? "").Trim();
        }

        public void SetSavedScopedSelection(string scopeKey, string selectedId)
        {
            if (string.IsNullOrEmpty(scopeKey) || string.IsNullOrEmpty(selectedId)) return;
            var map = ReadPrefObject(ScopedSelectionPrefsKey);
            if (string.Equals((string)map[scopeKey], selectedId, StringComparison.Ordinal)) return;
            map[scopeKey] = selectedId;
            SetPref(ScopedSelectionPrefsKey, map.ToString(Formatting.None));
            FlushPrefs();
        }

        JObject ReadPrefObject(string key)
        {
            string raw = GetPref(key);
            if (string.IsNullOrWhiteSpace(raw)) return new JObject();
            try
            {
                return JObject.Parse(raw);
            }
            catch (JsonException)
            {
                return new JObject();
            }
        }

        internal string GetSessionCookieFor(string origin) =>
            !string.IsNullOrEmpty(sessionCookieValue) &&
            string.Equals(sessionCookieOrigin, origin ?? "", StringComparison.OrdinalIgnoreCase)
                ? sessionCookieValue
                : "";

        internal void SetSessionCookie(string origin, string cookieValue)
        {
            sessionCookieOrigin = origin ?? "";
            sessionCookieValue = cookieValue ?? "";
        }

        internal void ClearSessionCookie()
        {
            if (!string.IsNullOrEmpty(sessionCookieOrigin))
                ClearOriginCookieCache(sessionCookieOrigin);
            sessionCookieOrigin = "";
            sessionCookieValue = "";
        }

        internal void ClearOriginCookieCache(string origin)
        {
            if (preview != null || string.IsNullOrWhiteSpace(origin)) return;
            try
            {
                if (Uri.TryCreate(origin, UriKind.Absolute, out var uri))
                    UnityWebRequest.ClearCookieCache(uri);
            }
            catch (Exception) { }
        }

        public bool TryGetAuthHeader(ExternalSourceEndpoint ep, string targetUrl, out string headerName, out string headerValue)
        {
            headerName = "";
            headerValue = "";
            if (ep == null || !ExternalSourceRules.HasAllowedAuthOrigin(ep.Origin, ep.MediaOrigin, ep.AuthMode, targetUrl))
                return false;
            if (ep.AuthMode == ExternalSourceRules.AuthBearer && !string.IsNullOrEmpty(ep.Secret))
            {
                headerName = "Authorization";
                headerValue = "Bearer " + ep.Secret;
                return true;
            }
            if (ep.AuthMode == ExternalSourceRules.AuthPassword)
            {
                string ck = GetSessionCookieFor(ep.Origin);
                if (!string.IsNullOrEmpty(ck))
                {
                    headerName = "Cookie";
                    headerValue = ck;
                    return true;
                }
            }
            return false;
        }

        public bool TryGetImageRequestAuth(string targetUrl, out string headerName, out string headerValue, out bool isExternal)
        {
            headerName = "";
            headerValue = "";
            isExternal = false;
            var ep = ActiveEndpoint;
            if (ep == null || string.IsNullOrWhiteSpace(targetUrl)) return false;
            if (!string.IsNullOrEmpty(ep.Origin) && ExternalSourceRules.IsSameOrigin(ep.Origin, targetUrl))
            {
                isExternal = true;
                return TryGetAuthHeader(ep, targetUrl, out headerName, out headerValue);
            }
            if (!string.IsNullOrEmpty(ep.MediaOrigin) && ExternalSourceRules.IsSameOrigin(ep.MediaOrigin, targetUrl))
            {
                isExternal = true;
                return TryGetAuthHeader(ep, targetUrl, out headerName, out headerValue);
            }
            return false;
        }

        public bool TrySaveRemote(string name, string origin, string dialect, string authMode, string secret, out string message)
        {
            message = "";
            if (!ExternalSourceRules.TryNormalizeOrigin(origin, out var normOrigin))
            {
                message = "外部源地址格式无效";
                return false;
            }
            string cleanName = (name ?? "").Trim();
            if (cleanName.Length > 48) cleanName = cleanName.Substring(0, 48);
            if (ExternalSourceRules.HasControlOrFormat(cleanName))
            {
                message = "外部源名称包含非法字符";
                return false;
            }
            if (string.IsNullOrEmpty(cleanName)) cleanName = ExternalSourceRules.DefaultDisplayName;
            string normDialect = ExternalSourceRules.NormalizeDialect(dialect);
            string normAuth = ExternalSourceRules.NormalizeAuthMode(authMode);
            string cleanSecret = (secret ?? "").Trim();
            if (ExternalSourceRules.HasControlOrFormat(cleanSecret))
            {
                message = "外部源凭据包含非法字符";
                return false;
            }
            if (cleanSecret.Length == 0 && normAuth != ExternalSourceRules.AuthNone &&
                remoteEndpoint != null && string.Equals(remoteEndpoint.Origin, normOrigin, StringComparison.OrdinalIgnoreCase))
            {
                cleanSecret = remoteEndpoint.Secret ?? "";
            }
            string envelope = (normAuth == ExternalSourceRules.AuthNone || cleanSecret.Length == 0)
                ? ""
                : normOrigin + "\n" + normAuth + "\n" + cleanSecret;
            if (!WriteCredentialEnvelope(envelope))
            {
                message = "外部源凭据加密保存失败";
                return false;
            }
            var meta = new JObject
            {
                ["name"] = cleanName,
                ["origin"] = normOrigin,
                ["dialect"] = normDialect,
                ["authMode"] = normAuth
            };
            SetPref(RemotePrefsKey, meta.ToString(Formatting.None));
            FlushPrefs();

            remoteEndpoint = new ExternalSourceEndpoint
            {
                Id = "remote",
                Kind = ExternalEndpointKind.RemoteHttp,
                Name = cleanName,
                Dialect = normDialect,
                Origin = normOrigin,
                AuthMode = normAuth,
                Secret = normAuth == ExternalSourceRules.AuthNone ? "" : cleanSecret
            };
            ClearSessionCookie();
            activeEndpointId = "remote";
            SetPref(ActiveEndpointPrefsKey, activeEndpointId);
            FlushPrefs();
            RebuildEndpointList(notify: true);
            message = "外部源已保存";
            return true;
        }

        public bool ClearRemote()
        {
            WriteCredentialEnvelope("");
            DeletePref(RemotePrefsKey);
            if (activeEndpointId == "remote") DeletePref(ActiveEndpointPrefsKey);
            FlushPrefs();
            bool had = remoteEndpoint != null;
            remoteEndpoint = null;
            ClearSessionCookie();
            if (had) RebuildEndpointList(notify: true);
            return true;
        }

        public IEnumerator VerifyRemoteEndpoint(string origin, string authMode, string secret, Action<bool, string> done)
        {
            if (!ExternalSourceRules.TryNormalizeOrigin(origin, out var normOrigin))
            {
                done?.Invoke(false, "外部源地址格式无效");
                yield break;
            }
            string normAuth = ExternalSourceRules.NormalizeAuthMode(authMode);
            string cleanSecret = (secret ?? "").Trim();
            if (cleanSecret.Length == 0 && normAuth != ExternalSourceRules.AuthNone &&
                remoteEndpoint != null && string.Equals(remoteEndpoint.Origin, normOrigin, StringComparison.OrdinalIgnoreCase))
            {
                cleanSecret = remoteEndpoint.Secret ?? "";
            }
            string cookieVal = "";
            if (normAuth == ExternalSourceRules.AuthPassword && cleanSecret.Length > 0)
            {
                ClearOriginCookieCache(normOrigin);
                string payload = new JObject { ["password"] = cleanSecret }.ToString(Formatting.None);
                using var loginReq = new UnityWebRequest(normOrigin + "/login", UnityWebRequest.kHttpVerbPOST);
                loginReq.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(payload));
                loginReq.downloadHandler = new DownloadHandlerBuffer();
                loginReq.SetRequestHeader("Content-Type", "application/json");
                loginReq.timeout = 6;
                loginReq.redirectLimit = 0;
                yield return loginReq.SendWebRequest();
                if (loginReq.responseCode == 401 || loginReq.responseCode == 403)
                {
                    done?.Invoke(false, "外部源访问口令错误");
                    yield break;
                }
                if (loginReq.result != UnityWebRequest.Result.Success || (loginReq.responseCode != 200 && loginReq.responseCode != 204))
                {
                    done?.Invoke(false, $"无法登录外部源（HTTP {loginReq.responseCode}）");
                    yield break;
                }
                cookieVal = ExternalSourceRules.TryParseCookieHeader(loginReq.GetResponseHeader("Set-Cookie"));
                ClearOriginCookieCache(normOrigin);
            }

            using var healthReq = UnityWebRequest.Get(normOrigin + "/api/v1/health");
            healthReq.timeout = 6;
            healthReq.redirectLimit = 0;
            if (normAuth == ExternalSourceRules.AuthBearer && cleanSecret.Length > 0)
                healthReq.SetRequestHeader("Authorization", "Bearer " + cleanSecret);
            else if (cookieVal.Length > 0)
                healthReq.SetRequestHeader("Cookie", cookieVal);
            yield return healthReq.SendWebRequest();

            if (healthReq.responseCode == 401 || healthReq.responseCode == 403)
            {
                done?.Invoke(false, "外部源鉴权失败，请检查口令或令牌");
                yield break;
            }
            if (healthReq.result != UnityWebRequest.Result.Success || healthReq.responseCode != 200)
            {
                done?.Invoke(false, "无法连接外部源，请确认头显与服务在同一网络");
                yield break;
            }
            try
            {
                var json = JObject.Parse(healthReq.downloadHandler.text ?? "");
                bool ok = json["ok"]?.Type == JTokenType.Boolean && (bool)json["ok"];
                string version = (string)json["version"] ?? "";
                if (!ok || !ExternalSourceRules.IsSupportedProtocolVersion(version))
                {
                    done?.Invoke(false, "外部源响应无效或协议版本不兼容");
                    yield break;
                }
            }
            catch (JsonException)
            {
                done?.Invoke(false, "外部源响应格式无效");
                yield break;
            }
            done?.Invoke(true, "");
        }

        public void RefreshLocalProviders(bool notify = true)
        {
            if (preview != null) return;
            var next = new List<ExternalSourceEndpoint>();
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
                using var bridge = new AndroidJavaClass("com.abplayer.xr.ExternalProviderBridge");
                string raw = bridge.CallStatic<string>("discoverProvidersJson", activity) ?? "[]";
                var arr = JArray.Parse(raw);
                for (int i = 0; i < arr.Count; i++)
                {
                    if (arr[i] is not JObject obj) continue;
                    string pkg = ((string)obj["packageName"] ?? "").Trim();
                    string svc = ((string)obj["serviceName"] ?? "").Trim();
                    if (pkg.Length == 0 || svc.Length == 0) continue;
                    string label = ((string)obj["label"] ?? "").Trim();
                    if (label.Length == 0) label = pkg;
                    string dialect = ExternalSourceRules.NormalizeDialect((string)obj["dialect"]);
                    bool hasAuthUi = (bool?)obj["hasAuthUi"] == true;
                    var authModesList = new List<string>();
                    if (obj["authModes"] is JArray ama)
                    {
                        for (int m = 0; m < ama.Count; m++)
                        {
                            string ms = ((string)ama[m] ?? "").Trim().ToLowerInvariant();
                            if (ms.Length > 0 && !ExternalSourceRules.HasControlOrFormat(ms) && !authModesList.Contains(ms))
                                authModesList.Add(ms);
                        }
                    }
                    string id = "local:" + pkg + "/" + svc;
                    var existing = localEndpoints.Find(e => e.Id == id);
                    next.Add(new ExternalSourceEndpoint
                    {
                        Id = id,
                        Kind = ExternalEndpointKind.LocalBoundService,
                        Name = label,
                        Dialect = dialect,
                        PackageName = pkg,
                        ServiceName = svc,
                        HasAuthUi = hasAuthUi,
                        AuthModes = authModesList.ToArray(),
                        Origin = existing?.Origin ?? "",
                        MediaOrigin = existing?.MediaOrigin ?? "",
                        AuthMode = existing?.AuthMode ?? ExternalSourceRules.AuthBearer,
                        Secret = existing?.Secret ?? "",
                        IsBound = existing?.IsBound == true,
#if ABPLAYER_PICO && !UNITY_EDITOR
                        RebindAfter = existing?.RebindAfter ?? 0,
#endif
                        BindingRevision = existing?.BindingRevision ?? 0,
                        NeedsForceRefresh = existing?.NeedsForceRefresh == true,
                        LastError = existing?.LastError ?? ""
                    });
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[ExternalSource] discover failed: {ex.GetType().Name}");
            }
#endif
            bool changed = next.Count != localEndpoints.Count;
            if (!changed)
            {
                for (int i = 0; i < next.Count; i++)
                {
                    if (next[i].Id != localEndpoints[i].Id
                        || next[i].Name != localEndpoints[i].Name
                        || next[i].HasAuthUi != localEndpoints[i].HasAuthUi
                        || !StringArrayEquals(next[i].AuthModes, localEndpoints[i].AuthModes))
                    {
                        changed = true;
                        break;
                    }
                }
            }
            // Keep existing endpoint object instances intact when discovery output is unchanged.
            if (!changed) return;
            localEndpoints.Clear();
            localEndpoints.AddRange(next);
            RebuildEndpointList(notify);
        }

        internal void MarkLocalBindingStale(ExternalSourceEndpoint ep, int seenRevision, bool forceRefresh = true)
        {
            if (ep == null || ep.Kind != ExternalEndpointKind.LocalBoundService) return;
            if (seenRevision >= 0 && ep.BindingRevision != seenRevision) return;
            ep.IsBound = false;
            if (forceRefresh) ep.NeedsForceRefresh = true;
        }

        internal bool SyncLocalBindingState(ExternalSourceEndpoint ep)
        {
            if (ep == null || ep.Kind != ExternalEndpointKind.LocalBoundService) return true;
#if ABPLAYER_PICO && !UNITY_EDITOR
            if (ep.RebindAfter > 0f) return false;
#endif
            if (!ep.IsBound || ep.NeedsForceRefresh || string.IsNullOrEmpty(ep.Origin)) return false;
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var bridge = new AndroidJavaClass("com.abplayer.xr.ExternalProviderBridge");
                string raw = bridge.CallStatic<string>("getBoundStateJson") ?? "{}";
                var obj = JObject.Parse(raw);
                string pkg = (string)obj["packageName"] ?? "";
                string svc = (string)obj["serviceName"] ?? "";
                string st = (string)obj["state"] ?? "";
                string origin = (string)obj["origin"] ?? "";
                if (pkg != ep.PackageName || svc != ep.ServiceName || st != "ready" || !ExternalSourceRules.IsLoopbackOrigin(origin))
                {
                    ep.IsBound = false;
                    return false;
                }
                ep.Origin = origin;
                ep.MediaOrigin = (string)obj["mediaOrigin"] ?? "";
                ep.Dialect = ExternalSourceRules.NormalizeDialect((string)obj["dialect"]);
                ep.AuthMode = ExternalSourceRules.NormalizeAuthMode((string)obj["authMode"]);
                ep.Secret = (string)obj["token"] ?? "";
                string lbl = ((string)obj["label"] ?? "").Trim();
                if (lbl.Length > 0) ep.Name = lbl;
                return true;
            }
            catch (Exception)
            {
                ep.IsBound = false;
                return false;
            }
#else
            return true;
#endif
        }

#if ABPLAYER_PICO && !UNITY_EDITOR
        internal void RecheckLocalBindingOnNextRequest()
        {
            try
            {
                using var bridge = new AndroidJavaClass("com.abplayer.xr.ExternalProviderBridge");
                if (bridge.CallStatic<bool>("wasRecentlyWoken")) return;
            }
            catch (Exception) { }
            var ep = ActiveEndpoint;
            // Coalesce Android and XR callbacks. On Swan the freeze/unbind can
            // finish just after focus returns. Never wake an unused provider.
            if (ep?.Kind == ExternalEndpointKind.LocalBoundService && ep.IsBound)
                ep.RebindAfter = Time.realtimeSinceStartup + .25f;
        }
#endif

        public IEnumerator EnsureLocalBound(ExternalSourceEndpoint ep, Action<bool, string> done, bool forceRefresh = false)
        {
            if (ep == null || ep.Kind != ExternalEndpointKind.LocalBoundService)
            {
                done?.Invoke(true, "");
                yield break;
            }
#if UNITY_ANDROID && !UNITY_EDITOR
            int revision = ep.BindingRevision;
#if ABPLAYER_PICO
            while (ep.RebindAfter > Time.realtimeSinceStartup && ActiveEndpoint == ep)
                yield return null;
#endif
            if (ActiveEndpoint != ep)
            {
                done?.Invoke(false, "已切换外部源");
                yield break;
            }
#if ABPLAYER_PICO
            bool rebindPending = ep.RebindAfter > 0f;
            ep.RebindAfter = 0f;
#else
            const bool rebindPending = false;
#endif
            // A concurrent request may already have started a fresh bind; avoid tearing it down.
            forceRefresh = rebindPending || ep.NeedsForceRefresh || (forceRefresh && revision == ep.BindingRevision);
            ep.NeedsForceRefresh = false;
            if (forceRefresh)
            {
                ep.IsBound = false;
                ep.BindingRevision++;
            }
            try
            {
                using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
                using var bridge = new AndroidJavaClass("com.abplayer.xr.ExternalProviderBridge");
#if ABPLAYER_PICO
                const string bind = "bindProviderWithWake";
                const string failed = "启动本机插件服务失败，请确认插件支持前台唤醒";
#else
                const string bind = "bindProvider";
                const string failed = "启动本机插件服务失败";
#endif
                if (!bridge.CallStatic<bool>(bind, activity, ep.PackageName, ep.ServiceName, forceRefresh))
                {
                    ep.IsBound = false;
                    ep.LastError = failed;
                    done?.Invoke(false, ep.LastError);
                    yield break;
                }
            }
            catch (Exception ex)
            {
                ep.IsBound = false;
                ep.LastError = $"绑定插件失败：{ex.GetType().Name}";
                done?.Invoke(false, ep.LastError);
                yield break;
            }

#if ABPLAYER_PICO
            // Allow the foreground wake (9s) and the normal Messenger handshake (8s).
            float deadline = Time.realtimeSinceStartup + 17f;
#else
            float deadline = Time.realtimeSinceStartup + 8f;
#endif
            while (Time.realtimeSinceStartup < deadline)
            {
                if (ActiveEndpoint != ep)
                {
                    done?.Invoke(false, "已切换外部源");
                    yield break;
                }
                string raw = "{}";
                try
                {
                    using var bridge = new AndroidJavaClass("com.abplayer.xr.ExternalProviderBridge");
                    raw = bridge.CallStatic<string>("getBoundStateJson") ?? "{}";
                }
                catch (Exception) { }
                try
                {
                    var obj = JObject.Parse(raw);
                    string pkg = (string)obj["packageName"] ?? "";
                    string st = (string)obj["state"] ?? "";
                    bool sameService = pkg == ep.PackageName && (string)obj["serviceName"] == ep.ServiceName;
                    if (sameService && st == "ready")
                    {
                        string origin = (string)obj["origin"] ?? "";
                        if (!ExternalSourceRules.IsLoopbackOrigin(origin))
                        {
                            ep.IsBound = false;
                            ep.LastError = "插件返回了非本机回环地址";
                            done?.Invoke(false, ep.LastError);
                            yield break;
                        }
                        ep.Origin = origin;
                        ep.MediaOrigin = (string)obj["mediaOrigin"] ?? "";
                        ep.Dialect = ExternalSourceRules.NormalizeDialect((string)obj["dialect"]);
                        ep.AuthMode = ExternalSourceRules.NormalizeAuthMode((string)obj["authMode"]);
                        ep.Secret = (string)obj["token"] ?? "";
                        string lbl = ((string)obj["label"] ?? "").Trim();
                        if (lbl.Length > 0) ep.Name = lbl;
                        ep.IsBound = true;
                        ep.NeedsForceRefresh = false;
                        ep.LastError = "";
                        done?.Invoke(true, "");
                        yield break;
                    }
                    if (sameService && st == "error")
                    {
                        ep.IsBound = false;
                        ep.LastError = ((string)obj["error"] ?? "").Trim();
                        if (ep.LastError.Length == 0) ep.LastError = "插件服务初始化失败";
                        done?.Invoke(false, ep.LastError);
                        yield break;
                    }
                }
                catch (JsonException) { }
                yield return new WaitForSecondsRealtime(0.12f);
            }
            ep.IsBound = false;
            ep.NeedsForceRefresh = true;
            ep.LastError = "等待插件服务就绪超时";
            done?.Invoke(false, ep.LastError);
#else
            done?.Invoke(false, "仅支持在 Android 头显绑定本机插件 APK");
            yield break;
#endif
        }

        static bool StringArrayEquals(string[] a, string[] b)
        {
            int la = a?.Length ?? 0;
            int lb = b?.Length ?? 0;
            if (la != lb) return false;
            for (int i = 0; i < la; i++)
                if (!string.Equals(a[i], b[i], StringComparison.Ordinal)) return false;
            return true;
        }

        public bool LaunchLocalAuth(ExternalSourceEndpoint ep, string modeId)
        {
            if (preview != null || ep == null || ep.Kind != ExternalEndpointKind.LocalBoundService || string.IsNullOrEmpty(ep.PackageName))
                return false;
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
                using var bridge = new AndroidJavaClass("com.abplayer.xr.ExternalProviderBridge");
                return bridge.CallStatic<bool>("launchAuth", activity, ep.PackageName, modeId ?? "");
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[ExternalSource] launchAuth failed: {ex.GetType().Name}");
                return false;
            }
#else
            return false;
#endif
        }

        public void TrimLocalProviderMemory()
        {
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var bridge = new AndroidJavaClass("com.abplayer.xr.ExternalProviderBridge");
                bridge.CallStatic("trimMemory");
            }
            catch (Exception) { }
#endif
        }

        public void UnbindActiveLocal()
        {
            for (int i = 0; i < localEndpoints.Count; i++)
            {
                localEndpoints[i].IsBound = false;
#if ABPLAYER_PICO && !UNITY_EDITOR
                localEndpoints[i].RebindAfter = 0;
#endif
                localEndpoints[i].NeedsForceRefresh = false;
                localEndpoints[i].BindingRevision++;
                localEndpoints[i].Origin = "";
                localEndpoints[i].MediaOrigin = "";
                localEndpoints[i].Secret = "";
            }
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
                using var bridge = new AndroidJavaClass("com.abplayer.xr.ExternalProviderBridge");
                bridge.CallStatic("unbindProvider", activity);
            }
            catch (Exception) { }
#endif
        }

        void LoadRemoteFromPrefs()
        {
            remoteEndpoint = null;
            string raw = GetPref(RemotePrefsKey);
            if (string.IsNullOrWhiteSpace(raw)) return;
            try
            {
                var obj = JObject.Parse(raw);
                string originRaw = (string)obj["origin"] ?? "";
                if (!ExternalSourceRules.TryNormalizeOrigin(originRaw, out var origin)) return;
                string name = ((string)obj["name"] ?? "").Trim();
                if (name.Length == 0) name = ExternalSourceRules.DefaultDisplayName;
                string dialect = ExternalSourceRules.NormalizeDialect((string)obj["dialect"]);
                string authMode = ExternalSourceRules.NormalizeAuthMode((string)obj["authMode"]);
                string secret = "";
                if (authMode != ExternalSourceRules.AuthNone)
                {
                    string env = ReadCredentialEnvelope();
                    if (!string.IsNullOrEmpty(env))
                    {
                        string[] parts = env.Split(new[] { '\n' }, 3);
                        if (parts.Length == 3 &&
                            ExternalSourceRules.TryNormalizeOrigin(parts[0], out var storedOrigin) &&
                            string.Equals(storedOrigin, origin, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(ExternalSourceRules.NormalizeAuthMode(parts[1]), authMode, StringComparison.Ordinal))
                        {
                            secret = parts[2];
                        }
                    }
                }
                remoteEndpoint = new ExternalSourceEndpoint
                {
                    Id = "remote",
                    Kind = ExternalEndpointKind.RemoteHttp,
                    Name = name,
                    Dialect = dialect,
                    Origin = origin,
                    AuthMode = authMode,
                    Secret = secret
                };
            }
            catch (JsonException) { }
        }

        void RebuildEndpointList(bool notify)
        {
            endpoints.Clear();
            for (int i = 0; i < localEndpoints.Count; i++) endpoints.Add(localEndpoints[i]);
            if (remoteEndpoint != null) endpoints.Add(remoteEndpoint);
            int slot = 0;
            foreach (var id in GetPref(EndpointOrderPrefsKey).Split('\n'))
            {
                var ep = FindById(id);
                if (ep == null || endpoints.IndexOf(ep) < slot) continue;
                endpoints.Remove(ep);
                endpoints.Insert(slot++, ep);
            }
            // Local plugins are discovered after construction. Recheck the saved ID once they arrive.
            string preferred = GetPref(ActiveEndpointPrefsKey);
            if (FindById(preferred) != null) activeEndpointId = preferred;
            else if (FindById(activeEndpointId) == null)
                activeEndpointId = endpoints.Count > 0 ? endpoints[0].Id : "";
            stateVersion++;
            if (notify) Changed?.Invoke();
        }

        string ReadCredentialEnvelope()
        {
            if (preview != null) return GetPref(PreviewCredentialKey);
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
                using var bridge = new AndroidJavaClass("com.abplayer.xr.BiliAccountBridge");
                return bridge.CallStatic<string>("loadExternalSourceCredential", activity) ?? "";
            }
            catch (Exception) { return ""; }
#else
            return "";
#endif
        }

        bool WriteCredentialEnvelope(string envelope)
        {
            if (preview != null)
            {
                if (string.IsNullOrEmpty(envelope)) preview.Remove(PreviewCredentialKey);
                else preview[PreviewCredentialKey] = envelope;
                return true;
            }
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
                using var bridge = new AndroidJavaClass("com.abplayer.xr.BiliAccountBridge");
                if (!bridge.CallStatic<bool>("saveExternalSourceCredential", activity, envelope ?? ""))
                    return false;
                return string.IsNullOrEmpty(envelope) || ReadCredentialEnvelope() == envelope;
            }
            catch (Exception) { return false; }
#else
            return true;
#endif
        }

        string GetPref(string key) => preview != null
            ? (preview.TryGetValue(key, out var val) ? val : "")
            : PlayerPrefs.GetString(key, "");
        void SetPref(string key, string value)
        {
            if (preview != null) preview[key] = value;
            else PlayerPrefs.SetString(key, value);
        }
        void DeletePref(string key)
        {
            if (preview != null) preview.Remove(key);
            else PlayerPrefs.DeleteKey(key);
        }
        void FlushPrefs()
        {
            if (preview == null) PlayerPrefs.Save();
        }
    }
}
