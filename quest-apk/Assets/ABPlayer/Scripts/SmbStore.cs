using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace ABPlayer
{
    public sealed class SmbServerEntry
    {
        public string Id = "";
        public string Name = "";
        public string Host = "";
        public int Port = SmbRules.DefaultPort;
        public string DefaultShare = "";
        public string AuthMode = SmbRules.AuthGuest;
        public string Domain = "";
        public string Username = "";
        // Never serialized to PlayerPrefs, URI, or logs.
        [JsonIgnore] internal string Password = "";

        public SmbServerEntry CloneMeta() => new SmbServerEntry
        {
            Id = Id,
            Name = Name,
            Host = Host,
            Port = Port,
            DefaultShare = DefaultShare,
            AuthMode = AuthMode,
            Domain = Domain,
            Username = Username
        };
    }

    public sealed class SmbRecentEntry
    {
        public string ServerId = "";
        public string Share = "";
        public string RelativePath = "";
        public string Title = "";
        public long FileBytes;
        public long UpdatedAt;
    }

    /// <summary>
    /// Stores non-sensitive SMB server metadata and playback history in PlayerPrefs,
    /// while persisting passwords exclusively in Android Keystore AES-256-GCM (SmbBridge)
    /// and syncing credentials into the in-memory native SmbConnectionPool without putting
    /// passwords in URIs, descriptor JSON, or logs.
    /// </summary>
    public sealed class SmbStore
    {
        const string MetaPrefsKey = "ABPlayer.SmbServers.v1";
        const string ActivePrefsKey = "ABPlayer.SmbServers.ActiveId.v1";
        const string RecentPrefsKey = "ABPlayer.SmbServers.Recent.v1";
        const string PreviewVaultKey = "fixture.smb_servers.vault";

        sealed class SecretEnvelope
        {
            public string host = "";
            public int port = SmbRules.DefaultPort;
            public string auth_mode = "";
            public string domain = "";
            public string username = "";
            public string password = "";
        }

        readonly Dictionary<string, string> preview;
        readonly List<SmbServerEntry> servers = new();
        readonly List<SmbRecentEntry> recents = new();
        readonly Dictionary<string, SecretEnvelope> vault = new(StringComparer.Ordinal);
        string activeServerId = "";
        string vaultStatus = "empty";
        int authVersion = 1;

        public event Action Changed;
        public IReadOnlyList<SmbServerEntry> Servers => servers;
        public IReadOnlyList<SmbRecentEntry> Recents => recents;
        public string VaultStatus => vaultStatus;
        public bool IsVaultLocked => vaultStatus == "transient_error";
        public int AuthVersion => authVersion;
        public string ActiveServerId => activeServerId;
        public SmbServerEntry ActiveServer => FindById(activeServerId) ?? (servers.Count > 0 ? servers[0] : null);

        internal SmbStore(Dictionary<string, string> preview = null)
        {
            this.preview = preview;
            Reload(notify: false);
        }

        public SmbServerEntry FindById(string id)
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
            BindSecretsAndSyncNative();
            Changed?.Invoke();
            return !IsVaultLocked;
        }

        public bool ForceResetVault()
        {
            vault.Clear();
            for (int i = 0; i < servers.Count; i++) servers[i].Password = "";
            if (!WriteVault("")) return false;
            vaultStatus = "empty";
            SyncAllToNativeRegistry();
            authVersion++;
            Changed?.Invoke();
            return true;
        }

        public bool TrySave(SmbServerEntry candidate, string incomingPassword, bool preserveExistingSecret, out string error)
        {
            error = "";
            if (IsVaultLocked)
            {
                error = "系统密钥库暂时不可用，已锁定写入以保护既有 SMB 凭据，请先重试解锁";
                return false;
            }
            if (!ValidateAndNormalize(candidate, incomingPassword, out var clean, out error))
                return false;

            var existing = FindById(clean.Id);
            if (existing == null && servers.Count >= SmbRules.MaxServers)
            {
                error = $"最多支持保存 {SmbRules.MaxServers} 台 SMB 服务器";
                return false;
            }

            string finalPassword = incomingPassword ?? "";
            if (preserveExistingSecret && existing != null &&
                SmbRules.ShouldPreserveSecret(
                    existing.Host, existing.Port, existing.AuthMode, existing.Domain, existing.Username,
                    clean.Host, clean.Port, clean.AuthMode, clean.Domain, clean.Username,
                    finalPassword))
            {
                finalPassword = existing.Password ?? "";
            }
            if (clean.AuthMode == SmbRules.AuthGuest)
                finalPassword = "";

            string oldId = existing != null ? existing.Id : null;
            bool endpointChanged = existing != null && !SmbRules.IsSameServerIdentity(
                existing.Host, existing.Port, existing.AuthMode, existing.Domain, existing.Username,
                clean.Host, clean.Port, clean.AuthMode, clean.Domain, clean.Username);
            if (endpointChanged)
            {
                // Rotate server UUID when endpoint/identity changes so old resume keys & ContentKeys never bleed onto the new server.
                clean.Id = Guid.NewGuid().ToString("D");
            }

            var nextVault = CloneVault();
            if (endpointChanged && !string.IsNullOrEmpty(oldId))
                nextVault.Remove(oldId);
            if (string.IsNullOrEmpty(finalPassword))
                nextVault.Remove(clean.Id);
            else
                nextVault[clean.Id] = new SecretEnvelope
                {
                    host = clean.Host,
                    port = clean.Port,
                    auth_mode = clean.AuthMode,
                    domain = clean.Domain,
                    username = clean.Username,
                    password = finalPassword
                };

            if (!PersistVault(nextVault))
            {
                error = "加密保存 SMB 凭据失败";
                return false;
            }

            clean.Password = finalPassword;
            if (existing != null)
            {
                servers[servers.IndexOf(existing)] = clean;
                if (endpointChanged && !string.IsNullOrEmpty(oldId))
                {
                    if (candidate != null) candidate.Id = clean.Id;
                    if (recents.RemoveAll(r => string.Equals(r.ServerId, oldId, StringComparison.Ordinal)) > 0)
                        PersistRecents();
                    if (string.Equals(activeServerId, oldId, StringComparison.Ordinal))
                    {
                        activeServerId = clean.Id;
                        SetPref(ActivePrefsKey, activeServerId);
                    }
                    UnregisterNativeServer(oldId);
                }
            }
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
            SyncServerToNativeRegistry(clean);
            authVersion++;
            Changed?.Invoke();
            return true;
        }

        public bool TryRemove(string id, out string error)
        {
            error = "";
            if (IsVaultLocked)
            {
                error = "系统密钥库暂时不可用，已锁定写入以保护既有 SMB 凭据，请先重试解锁";
                return false;
            }
            var existing = FindById(id);
            if (existing == null) return true;
            var nextVault = CloneVault();
            nextVault.Remove(existing.Id);
            if (!PersistVault(nextVault))
            {
                error = "更新 SMB 加密凭据失败";
                return false;
            }
            servers.Remove(existing);
            recents.RemoveAll(r => string.Equals(r.ServerId, existing.Id, StringComparison.Ordinal));
            PersistRecents();
            if (string.Equals(activeServerId, existing.Id, StringComparison.Ordinal))
            {
                activeServerId = servers.Count > 0 ? servers[0].Id : "";
                SetPref(ActivePrefsKey, activeServerId);
            }
            ReplaceVault(nextVault);
            PersistMeta();
            UnregisterNativeServer(existing.Id);
            authVersion++;
            Changed?.Invoke();
            return true;
        }

        public void RecordRecent(string serverId, string share, string relativePath, string title, long fileBytes)
        {
            if (string.IsNullOrEmpty(serverId) || string.IsNullOrEmpty(share) || string.IsNullOrEmpty(relativePath))
                return;
            if (!SmbRules.TryNormalizeShareName(share, out string cleanShare)) return;
            if (!SmbRules.TryNormalizeRelativePath(relativePath, out string cleanPath) || cleanPath.Length == 0) return;

            recents.RemoveAll(r =>
                string.Equals(r.ServerId, serverId, StringComparison.Ordinal) &&
                string.Equals(r.Share, cleanShare, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(r.RelativePath, cleanPath, StringComparison.OrdinalIgnoreCase));
            recents.Insert(0, new SmbRecentEntry
            {
                ServerId = serverId,
                Share = cleanShare,
                RelativePath = cleanPath,
                Title = string.IsNullOrWhiteSpace(title) ? SmbRules.ExtractFileName(cleanPath) : title.Trim(),
                FileBytes = Math.Max(0L, fileBytes),
                UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            });
            if (recents.Count > SmbRules.MaxRecentItems)
                recents.RemoveRange(SmbRules.MaxRecentItems, recents.Count - SmbRules.MaxRecentItems);
            PersistRecents();
        }

        public void ClearRecents()
        {
            if (recents.Count == 0) return;
            recents.Clear();
            PersistRecents();
            Changed?.Invoke();
        }

        public static bool ValidateAndNormalize(SmbServerEntry raw, string password, out SmbServerEntry clean, out string error)
        {
            clean = null;
            error = "";
            if (raw == null)
            {
                error = "SMB 配置为空";
                return false;
            }
            string id = string.IsNullOrWhiteSpace(raw.Id) ? Guid.NewGuid().ToString("D") : raw.Id.Trim();
            if (!SmbRules.IsValidRequiredField(id, SmbRules.MaxIdLength))
            {
                error = "SMB 服务器标识无效";
                return false;
            }
            if (!SmbRules.TryNormalizeHost(raw.Host, out string host))
            {
                error = "SMB 主机名或 IP 无效";
                return false;
            }
            if (!SmbRules.TryNormalizePort(raw.Port, out int port))
            {
                error = "SMB 端口无效（范围 1-65535，默认 445）";
                return false;
            }
            string defaultShare = "";
            if (!string.IsNullOrWhiteSpace(raw.DefaultShare))
            {
                if (!SmbRules.TryNormalizeShareName(raw.DefaultShare, out defaultShare))
                {
                    error = "默认共享目录名包含非法字符";
                    return false;
                }
            }
            string authMode = SmbRules.NormalizeAuthMode(raw.AuthMode);
            string domain = (raw.Domain ?? "").Trim();
            string username = (raw.Username ?? "").Trim();
            if (!SmbRules.ValidateCredentials(authMode, domain, username, password, out error))
                return false;
            if (authMode == SmbRules.AuthGuest)
            {
                domain = "";
                username = "";
            }
            string name = (raw.Name ?? "").Trim();
            if (name.Length == 0) name = host;
            if (!SmbRules.IsValidRequiredField(name, SmbRules.MaxNameLength))
            {
                error = "服务器名称过长或包含非法字符";
                return false;
            }
            clean = new SmbServerEntry
            {
                Id = id,
                Name = name,
                Host = host,
                Port = port,
                DefaultShare = defaultShare,
                AuthMode = authMode,
                Domain = domain,
                Username = username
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
                    var list = JsonConvert.DeserializeObject<List<SmbServerEntry>>(raw);
                    if (list != null)
                    {
                        for (int i = 0; i < list.Count && servers.Count < SmbRules.MaxServers; i++)
                            if (ValidateAndNormalize(list[i], "", out var clean, out _))
                                servers.Add(clean);
                    }
                }
                catch (JsonException) { }
            }
            activeServerId = GetPref(ActivePrefsKey);
            if (FindById(activeServerId) == null)
                activeServerId = servers.Count > 0 ? servers[0].Id : "";
            LoadRecents();
            LoadVault();
            BindSecretsAndSyncNative();
            if (notify) Changed?.Invoke();
        }

        void BindSecretsAndSyncNative()
        {
            for (int i = 0; i < servers.Count; i++)
            {
                var s = servers[i];
                s.Password = "";
                if (s.AuthMode == SmbRules.AuthGuest) continue;
                if (vault.TryGetValue(s.Id, out var env) && env != null &&
                    string.Equals(env.host, s.Host, StringComparison.OrdinalIgnoreCase) &&
                    env.port == s.Port &&
                    string.Equals(env.auth_mode, s.AuthMode, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(env.domain ?? "", s.Domain ?? "", StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(env.username ?? "", s.Username ?? "", StringComparison.Ordinal))
                {
                    s.Password = env.password ?? "";
                }
            }
            SyncAllToNativeRegistry();
        }

        internal void SyncAllToNativeRegistry()
        {
            for (int i = 0; i < servers.Count; i++)
                SyncServerToNativeRegistry(servers[i]);
        }

        internal void SyncServerToNativeRegistry(SmbServerEntry s)
        {
            if (s == null || preview != null) return;
            // Never register a password-protected server with an empty password while Keystore is transiently locked.
            if (IsVaultLocked && s.AuthMode != SmbRules.AuthGuest)
            {
                UnregisterNativeServer(s.Id);
                return;
            }
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var bridge = new AndroidJavaClass("com.abplayer.xr.SmbBridge");
                bridge.CallStatic("registerRuntimeServer",
                    s.Id, s.Host, s.Port, s.AuthMode, s.Domain ?? "", s.Username ?? "", s.Password ?? "");
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[SmbStore] registerRuntimeServer failed: " + ex.GetType().Name);
            }
#endif
        }

        void UnregisterNativeServer(string serverId)
        {
            if (string.IsNullOrEmpty(serverId) || preview != null) return;
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var bridge = new AndroidJavaClass("com.abplayer.xr.SmbBridge");
                bridge.CallStatic("unregisterRuntimeServer", serverId);
            }
            catch (Exception ex)
            {
                Debug.LogWarning("[SmbStore] unregisterRuntimeServer failed: " + ex.GetType().Name);
            }
#endif
        }

        internal void DisposeNativeConnections()
        {
            if (preview != null) return;
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var bridge = new AndroidJavaClass("com.abplayer.xr.SmbBridge");
                bridge.CallStatic("clearAllRuntimeServers");
            }
            catch (Exception) { }
#endif
        }

        void LoadVault()
        {
            vault.Clear();
            string statusJson = ReadVaultStatusJson();
            if (string.IsNullOrWhiteSpace(statusJson))
            {
                vaultStatus = "empty";
                return;
            }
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
            catch (JsonException)
            {
                vaultStatus = "corrupt";
            }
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

        void LoadRecents()
        {
            recents.Clear();
            string raw = GetPref(RecentPrefsKey);
            if (string.IsNullOrWhiteSpace(raw)) return;
            try
            {
                var list = JsonConvert.DeserializeObject<List<SmbRecentEntry>>(raw);
                if (list != null)
                {
                    for (int i = 0; i < list.Count && recents.Count < SmbRules.MaxRecentItems; i++)
                    {
                        var r = list[i];
                        if (r != null && !string.IsNullOrWhiteSpace(r.ServerId) &&
                            SmbRules.TryNormalizeShareName(r.Share, out string sh) &&
                            SmbRules.TryNormalizeRelativePath(r.RelativePath, out string rel) &&
                            rel.Length > 0)
                        {
                            r.Share = sh;
                            r.RelativePath = rel;
                            recents.Add(r);
                        }
                    }
                }
            }
            catch (JsonException) { }
        }

        void PersistRecents()
        {
            SetPref(RecentPrefsKey, JsonConvert.SerializeObject(recents, Formatting.None));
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
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
                using var bridge = new AndroidJavaClass("com.abplayer.xr.SmbBridge");
                return bridge.CallStatic<string>("loadSmbCredentialsStatusJson", activity)
                    ?? "{\"status\":\"transient_error\",\"json\":\"\"}";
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
#if ABPLAYER_PICO && UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
                using var bridge = new AndroidJavaClass("com.abplayer.xr.SmbBridge");
                return bridge.CallStatic<bool>("saveSmbCredentials", activity, plainJson ?? "");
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
