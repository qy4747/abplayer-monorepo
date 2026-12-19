using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace ABPlayer
{
    public sealed class EmbyServerEntry
    {
        public string Id = "";
        public string Kind = RemoteMediaRules.KindEmby;
        public string Name = "";
        public string BaseUrl = "";
        public string AuthMode = RemoteMediaRules.AuthApiKey; // api_key | token (password exchanged to token)
        public string Username = "";
        public string UserId = "";
        [JsonIgnore] internal string Secret = ""; // API Key or AccessToken (never plaintext password on disk)

        public EmbyServerEntry CloneMeta() => new EmbyServerEntry
        {
            Id = Id,
            Kind = Kind,
            Name = Name,
            BaseUrl = BaseUrl,
            AuthMode = AuthMode,
            Username = Username,
            UserId = UserId
        };
    }

    /// <summary>
    /// Stores non-sensitive Emby/Jellyfin server metadata in PlayerPrefs and
    /// API keys / access tokens in Android Keystore AES-256-GCM (BiliAccountBridge)
    /// with explicit vault status to guard against transient keystore errors.
    /// </summary>
    public sealed class EmbyStore
    {
        const string MetaPrefsKey = "ABPlayer.EmbyServers.v1";
        const string ActivePrefsKey = "ABPlayer.EmbyServers.ActiveId.v1";
        const string DeviceIdPrefsKey = "ABPlayer.Emby.DeviceId.v1";
        const string PreviewVaultKey = "fixture.emby_servers.vault";

        sealed class SecretEnvelope
        {
            public string kind = "";
            public string base_url = "";
            public string auth_mode = "";
            public string secret = "";
        }

        readonly Dictionary<string, string> preview;
        readonly List<EmbyServerEntry> servers = new();
        readonly Dictionary<string, SecretEnvelope> vault = new(StringComparer.Ordinal);
        string activeServerId = "";
        string deviceId = "";
        string vaultStatus = "empty";
        int authVersion = 1;

        public event Action Changed;
        public IReadOnlyList<EmbyServerEntry> Servers => servers;
        public string VaultStatus => vaultStatus;
        public bool IsVaultLocked => vaultStatus == "transient_error";
        public int AuthVersion => authVersion;
        public string ActiveServerId => activeServerId;
        public EmbyServerEntry ActiveServer => FindById(activeServerId) ?? (servers.Count > 0 ? servers[0] : null);

        public string DeviceId
        {
            get
            {
                if (!string.IsNullOrEmpty(deviceId)) return deviceId;
                deviceId = GetPref(DeviceIdPrefsKey);
                if (string.IsNullOrWhiteSpace(deviceId))
                {
                    deviceId = Guid.NewGuid().ToString("D");
                    SetPref(DeviceIdPrefsKey, deviceId);
                    FlushPrefs();
                }
                return deviceId;
            }
        }

        internal EmbyStore(Dictionary<string, string> preview = null)
        {
            this.preview = preview;
            Reload(notify: false);
        }

        public EmbyServerEntry FindById(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            for (int i = 0; i < servers.Count; i++)
                if (string.Equals(servers[i].Id, id, StringComparison.Ordinal)) return servers[i];
            return null;
        }

        public void SetActive(string id)
        {
            var found = FindById(id);
            string next = found != null ? found.Id : "";
            if (string.Equals(activeServerId, next, StringComparison.Ordinal)) return;
            activeServerId = next;
            SetPref(ActivePrefsKey, activeServerId);
            FlushPrefs();
            Changed?.Invoke();
        }

        public bool TryRetryUnlockVault()
        {
            LoadVault();
            BindSecrets();
            Changed?.Invoke();
            return !IsVaultLocked;
        }

        public bool ForceResetVault()
        {
            vault.Clear();
            for (int i = 0; i < servers.Count; i++) servers[i].Secret = "";
            if (!WriteVault("")) return false;
            vaultStatus = "empty";
            authVersion++;
            Changed?.Invoke();
            return true;
        }

        public bool TrySave(EmbyServerEntry candidate, string incomingSecret, bool preserveExistingSecret, out string error)
        {
            error = "";
            if (IsVaultLocked)
            {
                error = "系统密钥库暂时不可用，已锁定写入以保护既有凭据，请先重试解锁";
                return false;
            }
            if (!ValidateAndNormalize(candidate, incomingSecret, out var clean, out error))
                return false;
            // Never persist raw password mode; caller must exchange password for token first.
            if (clean.AuthMode == RemoteMediaRules.AuthPassword)
            {
                error = "请先验证密码登录以换取访问令牌后再保存";
                return false;
            }
            var existing = FindById(clean.Id);
            if (existing == null && servers.Count >= RemoteMediaRules.MaxEntriesPerKind)
            {
                error = $"最多支持保存 {RemoteMediaRules.MaxEntriesPerKind} 台 Emby 服务器";
                return false;
            }

            string finalSecret = incomingSecret ?? "";
            if (preserveExistingSecret && existing != null &&
                RemoteMediaRules.ShouldPreserveSecret(existing.Kind, existing.BaseUrl, existing.AuthMode,
                    clean.Kind, clean.BaseUrl, clean.AuthMode, finalSecret))
            {
                finalSecret = existing.Secret ?? "";
            }

            var nextVault = CloneVault();
            if (string.IsNullOrEmpty(finalSecret)) nextVault.Remove(clean.Id);
            else nextVault[clean.Id] = new SecretEnvelope
            {
                kind = clean.Kind,
                base_url = clean.BaseUrl,
                auth_mode = clean.AuthMode,
                secret = finalSecret
            };
            if (!PersistVault(nextVault))
            {
                error = "加密保存 Emby 凭据失败";
                return false;
            }
            clean.Secret = finalSecret;
            if (existing != null) servers[servers.IndexOf(existing)] = clean;
            else
            {
                servers.Add(clean);
                if (string.IsNullOrEmpty(activeServerId))
                {
                    activeServerId = clean.Id;
                    SetPref(ActivePrefsKey, activeServerId);
                }
            }
            ReplaceVault(nextVault);
            PersistMeta();
            authVersion++;
            Changed?.Invoke();
            return true;
        }

        public bool TryRemove(string id, out string error)
        {
            error = "";
            if (IsVaultLocked)
            {
                error = "系统密钥库暂时不可用，已锁定写入以保护既有凭据，请先重试解锁";
                return false;
            }
            var existing = FindById(id);
            if (existing == null) return true;
            var nextVault = CloneVault();
            nextVault.Remove(existing.Id);
            if (!PersistVault(nextVault))
            {
                error = "更新 Emby 加密凭据失败";
                return false;
            }
            servers.Remove(existing);
            if (string.Equals(activeServerId, existing.Id, StringComparison.Ordinal))
            {
                activeServerId = servers.Count > 0 ? servers[0].Id : "";
                SetPref(ActivePrefsKey, activeServerId);
            }
            ReplaceVault(nextVault);
            PersistMeta();
            authVersion++;
            Changed?.Invoke();
            return true;
        }

        public bool TryUpsertBatch(
            IReadOnlyList<(EmbyServerEntry Entry, string Secret)> incoming,
            out int savedCount,
            out string error)
        {
            savedCount = 0;
            error = "";
            if (incoming == null || incoming.Count == 0) return true;
            if (IsVaultLocked)
            {
                error = "头显密钥库暂时不可用，无法写入 Emby 凭据";
                return false;
            }

            var nextVault = CloneVault();
            var normalized = new List<EmbyServerEntry>(incoming.Count);
            var incomingSecrets = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < incoming.Count; i++)
            {
                var pair = incoming[i];
                if (!ValidateAndNormalize(pair.Entry, pair.Secret, out var clean, out var itemErr))
                {
                    if (string.IsNullOrEmpty(error)) error = itemErr;
                    continue;
                }
                if (clean.AuthMode == RemoteMediaRules.AuthPassword) continue;
                normalized.Add(clean);
                incomingSecrets[clean.Id] = pair.Secret ?? "";
            }

            int mergedCount = 0;
            var merged = RemoteMediaRules.UpsertById(
                servers,
                normalized,
                e => e.Id,
                (oldEntry, newEntry) =>
                {
                    string incSecret = incomingSecrets.TryGetValue(newEntry.Id, out var s) ? s : "";
                    string finalSecret = incSecret;
                    if (oldEntry != null && RemoteMediaRules.ShouldPreserveSecret(
                        oldEntry.Kind, oldEntry.BaseUrl, oldEntry.AuthMode,
                        newEntry.Kind, newEntry.BaseUrl, newEntry.AuthMode, incSecret))
                    {
                        finalSecret = oldEntry.Secret ?? "";
                        if (string.IsNullOrEmpty(newEntry.UserId)) newEntry.UserId = oldEntry.UserId;
                    }
                    newEntry.Secret = finalSecret;
                    if (string.IsNullOrEmpty(finalSecret)) nextVault.Remove(newEntry.Id);
                    else nextVault[newEntry.Id] = new SecretEnvelope
                    {
                        kind = newEntry.Kind,
                        base_url = newEntry.BaseUrl,
                        auth_mode = newEntry.AuthMode,
                        secret = finalSecret
                    };
                    mergedCount++;
                    return newEntry;
                },
                RemoteMediaRules.MaxEntriesPerKind);

            if (!PersistVault(nextVault))
            {
                savedCount = 0;
                error = "加密保存 Emby 凭据失败";
                return false;
            }
            savedCount = mergedCount;
            servers.Clear();
            servers.AddRange(merged);
            if (FindById(activeServerId) == null)
            {
                activeServerId = servers.Count > 0 ? servers[0].Id : "";
                SetPref(ActivePrefsKey, activeServerId);
            }
            ReplaceVault(nextVault);
            PersistMeta();
            authVersion++;
            Changed?.Invoke();
            return true;
        }

        public static bool ValidateAndNormalize(EmbyServerEntry raw, string secret, out EmbyServerEntry clean, out string error)
        {
            clean = null;
            error = "";
            if (raw == null) { error = "Emby 配置为空"; return false; }
            string kind = RemoteMediaRules.NormalizeEmbyKind(string.IsNullOrWhiteSpace(raw.Kind) ? RemoteMediaRules.KindEmby : raw.Kind);
            string authMode = RemoteMediaRules.NormalizeAuthMode(raw.AuthMode);
            if (!RemoteMediaRules.IsAllowedEmbyAuth(kind, authMode))
            {
                error = $"不支持的媒体库类型或鉴权方式：{raw.Kind}/{raw.AuthMode}";
                return false;
            }
            string id = string.IsNullOrWhiteSpace(raw.Id) ? Guid.NewGuid().ToString("D") : raw.Id.Trim();
            if (!RemoteMediaRules.IsValidRequiredField(id, RemoteMediaRules.MaxIdLength))
            {
                error = "服务器标识无效";
                return false;
            }
            string name = (raw.Name ?? "").Trim();
            if (name.Length == 0) name = kind == RemoteMediaRules.KindJellyfin ? "Jellyfin" : "Emby";
            if (!RemoteMediaRules.IsValidRequiredField(name, RemoteMediaRules.MaxNameLength))
            {
                error = "服务器名称过长或包含非法字符";
                return false;
            }
            if (!RemoteMediaRules.TryNormalizeBaseUrl(raw.BaseUrl, out string baseUrl))
            {
                error = "服务器地址无效，请填写 http(s)://主机[:端口][/emby]";
                return false;
            }
            string username = (raw.Username ?? "").Trim();
            string userId = (raw.UserId ?? "").Trim();
            if (!RemoteMediaRules.IsValidOptionalField(username, RemoteMediaRules.MaxIdentityLength) ||
                !RemoteMediaRules.IsValidOptionalField(userId, RemoteMediaRules.MaxIdentityLength) ||
                !RemoteMediaRules.IsValidOptionalField(secret, RemoteMediaRules.MaxSecretLength))
            {
                error = "服务器字段过长或包含非法控制字符";
                return false;
            }
            clean = new EmbyServerEntry
            {
                Id = id,
                Kind = kind,
                Name = name,
                BaseUrl = baseUrl,
                AuthMode = authMode,
                Username = username,
                UserId = userId
            };
            return true;
        }

        public void Reload(bool notify = true)
        {
            servers.Clear();
            string raw = GetPref(MetaPrefsKey);
            if (!string.IsNullOrWhiteSpace(raw))
            {
                try
                {
                    var list = JsonConvert.DeserializeObject<List<EmbyServerEntry>>(raw);
                    if (list != null)
                        for (int i = 0; i < list.Count && servers.Count < RemoteMediaRules.MaxEntriesPerKind; i++)
                            if (ValidateAndNormalize(list[i], "", out var clean, out _) && clean.AuthMode != RemoteMediaRules.AuthPassword)
                                servers.Add(clean);
                }
                catch (JsonException) { }
            }
            activeServerId = GetPref(ActivePrefsKey);
            if (FindById(activeServerId) == null)
                activeServerId = servers.Count > 0 ? servers[0].Id : "";
            LoadVault();
            BindSecrets();
            if (notify) Changed?.Invoke();
        }

        void BindSecrets()
        {
            for (int i = 0; i < servers.Count; i++)
            {
                var s = servers[i];
                s.Secret = "";
                if (vault.TryGetValue(s.Id, out var env) && env != null &&
                    string.Equals(env.kind, s.Kind, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(env.auth_mode, s.AuthMode, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(env.base_url, s.BaseUrl, StringComparison.Ordinal))
                {
                    s.Secret = env.secret ?? "";
                }
            }
        }

        void LoadVault()
        {
            vault.Clear();
            string statusJson = ReadVaultStatusJson();
            if (string.IsNullOrWhiteSpace(statusJson)) { vaultStatus = "empty"; return; }
            try
            {
                var obj = JObject.Parse(statusJson);
                vaultStatus = ((string)obj["status"] ?? "transient_error").Trim();
                string payload = (string)obj["json"] ?? "";
                if (vaultStatus == "ok" && !string.IsNullOrWhiteSpace(payload))
                {
                    var map = JsonConvert.DeserializeObject<Dictionary<string, SecretEnvelope>>(payload);
                    if (map != null)
                        foreach (var kv in map)
                            if (!string.IsNullOrEmpty(kv.Key) && kv.Value != null) vault[kv.Key] = kv.Value;
                }
            }
            catch (JsonException) { vaultStatus = "corrupt"; }
        }

        Dictionary<string, SecretEnvelope> CloneVault()
        {
            var copy = new Dictionary<string, SecretEnvelope>(StringComparer.Ordinal);
            foreach (var kv in vault) copy[kv.Key] = kv.Value;
            return copy;
        }

        void ReplaceVault(Dictionary<string, SecretEnvelope> next)
        {
            vault.Clear();
            foreach (var kv in next) vault[kv.Key] = kv.Value;
            vaultStatus = vault.Count == 0 ? "empty" : "ok";
        }

        bool PersistVault(Dictionary<string, SecretEnvelope> next) =>
            WriteVault(next.Count == 0 ? "" : JsonConvert.SerializeObject(next, Formatting.None));

        void PersistMeta()
        {
            SetPref(MetaPrefsKey, JsonConvert.SerializeObject(servers, Formatting.None));
            FlushPrefs();
        }

        string ReadVaultStatusJson()
        {
            if (preview != null)
            {
                if (preview.TryGetValue(PreviewVaultKey, out var v) && !string.IsNullOrEmpty(v))
                    return new JObject { ["status"] = "ok", ["json"] = v }.ToString(Formatting.None);
                return "{\"status\":\"empty\",\"json\":\"\"}";
            }
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
                using var bridge = new AndroidJavaClass("com.abplayer.xr.BiliAccountBridge");
                return bridge.CallStatic<string>("loadEmbyCredentialsStatusJson", activity) ?? "{\"status\":\"transient_error\",\"json\":\"\"}";
            }
            catch (Exception) { return "{\"status\":\"transient_error\",\"json\":\"\"}"; }
#else
            return "{\"status\":\"empty\",\"json\":\"\"}";
#endif
        }

        bool WriteVault(string plainJson)
        {
            if (preview != null)
            {
                if (string.IsNullOrEmpty(plainJson)) preview.Remove(PreviewVaultKey);
                else preview[PreviewVaultKey] = plainJson;
                return true;
            }
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
                using var bridge = new AndroidJavaClass("com.abplayer.xr.BiliAccountBridge");
                return bridge.CallStatic<bool>("saveEmbyCredentials", activity, plainJson ?? "");
            }
            catch (Exception) { return false; }
#else
            return true;
#endif
        }

        string GetPref(string key) => preview != null ? (preview.TryGetValue(key, out var v) ? v : "") : PlayerPrefs.GetString(key, "");
        void SetPref(string key, string val) { if (preview != null) preview[key] = val ?? ""; else PlayerPrefs.SetString(key, val ?? ""); }
        void FlushPrefs() { if (preview == null) PlayerPrefs.Save(); }
    }
}
