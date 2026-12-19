using System;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace ABPlayer
{
    public sealed class CloudDriveEntry
    {
        public string Id = "";
        public string Kind = RemoteMediaRules.KindWebDav;
        public string Name = "";
        public string BaseUrl = "";
        public string Username = "";
        public string ClientId = "";
        public string AuthMode = RemoteMediaRules.AuthBasic;
        public string RootPath = "/";
        // Never serialized to PlayerPrefs or logs.
        [JsonIgnore] internal string Secret = "";

        public CloudDriveEntry CloneMeta() => new CloudDriveEntry
        {
            Id = Id,
            Kind = Kind,
            Name = Name,
            BaseUrl = BaseUrl,
            Username = Username,
            ClientId = ClientId,
            AuthMode = AuthMode,
            RootPath = RootPath
        };
    }

    public sealed class CloudRecentEntry
    {
        public string DriveId = "";
        public string ItemId = "";
        public string Title = "";
        public long FileBytes;
        public long UpdatedAt;
    }

    /// <summary>
    /// Stores non-sensitive cloud-drive metadata in PlayerPrefs and secrets in
    /// Android Keystore AES-256-GCM (BiliAccountBridge) with explicit vault status.
    /// Locks writes on transient keystore errors so valid sibling secrets are never wiped.
    /// </summary>
    public sealed class CloudDriveStore
    {
        const string MetaPrefsKey = "ABPlayer.CloudDrives.v1";
        const string ActivePrefsKey = "ABPlayer.CloudDrives.ActiveId.v1";
        const string RecentPrefsKey = "ABPlayer.CloudDrives.Recent.v1";
        const string PreviewVaultKey = "fixture.cloud_drives.vault";
        const int MaxRecentItems = 50;

        sealed class SecretEnvelope
        {
            public string kind = "";
            public string base_url = "";
            public string auth_mode = "";
            public string secret = "";
        }

        readonly Dictionary<string, string> preview;
        readonly List<CloudDriveEntry> drives = new();
        readonly List<CloudRecentEntry> recents = new();
        readonly Dictionary<string, SecretEnvelope> vault = new(StringComparer.Ordinal);
        string activeDriveId = "";
        string vaultStatus = "empty";
        int authVersion = 1;

        public event Action Changed;
        public IReadOnlyList<CloudDriveEntry> Drives => drives;
        public IReadOnlyList<CloudRecentEntry> Recents => recents;
        public string VaultStatus => vaultStatus;
        public bool IsVaultLocked => vaultStatus == "transient_error";
        public int AuthVersion => authVersion;
        public string ActiveDriveId => activeDriveId;
        public CloudDriveEntry ActiveDrive => FindById(activeDriveId) ?? (drives.Count > 0 ? drives[0] : null);

        internal CloudDriveStore(Dictionary<string, string> preview = null)
        {
            this.preview = preview;
            Reload(notify: false);
        }

        public static string GetDefault115ClientId()
        {
            var asset = Resources.Load<TextAsset>(CloudDriveRules.Open115DefaultClientIdResource);
            string raw = asset ? (asset.text ?? "").Trim() : "";
            return RemoteMediaRules.IsValidOptionalField(raw, RemoteMediaRules.MaxIdentityLength) ? raw : "";
        }

        public CloudDriveEntry FindById(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            for (int i = 0; i < drives.Count; i++)
                if (string.Equals(drives[i].Id, id, StringComparison.Ordinal)) return drives[i];
            return null;
        }

        public void SetActive(string id)
        {
            var found = FindById(id);
            string next = found != null ? found.Id : "";
            if (string.Equals(activeDriveId, next, StringComparison.Ordinal)) return;
            activeDriveId = next;
            SetPref(ActivePrefsKey, activeDriveId);
            FlushPrefs();
            Changed?.Invoke();
        }

        public bool TryRetryUnlockVault()
        {
            LoadVault();
            BindSecretsToDrives();
            Changed?.Invoke();
            return !IsVaultLocked;
        }

        public bool ForceResetVault()
        {
            vault.Clear();
            for (int i = 0; i < drives.Count; i++) drives[i].Secret = "";
            if (!WriteVault("")) return false;
            vaultStatus = "empty";
            authVersion++;
            Changed?.Invoke();
            return true;
        }

        public bool TrySave(CloudDriveEntry candidate, string incomingSecret, bool preserveExistingSecret, out string error)
        {
            error = "";
            if (IsVaultLocked)
            {
                error = "系统密钥库暂时不可用，已锁定写入以保护既有凭据，请先重试解锁";
                return false;
            }
            if (!ValidateAndNormalize(candidate, incomingSecret, out var clean, out error))
                return false;

            var existing = FindById(clean.Id);
            if (existing == null && drives.Count >= RemoteMediaRules.MaxEntriesPerKind)
            {
                error = $"最多支持保存 {RemoteMediaRules.MaxEntriesPerKind} 个网盘连接";
                return false;
            }

            string finalSecret = incomingSecret ?? "";
            if (preserveExistingSecret && existing != null &&
                RemoteMediaRules.ShouldPreserveSecret(existing.Kind, existing.BaseUrl, existing.AuthMode,
                    clean.Kind, clean.BaseUrl, clean.AuthMode, finalSecret))
            {
                finalSecret = existing.Secret ?? "";
            }
            if (clean.AuthMode == RemoteMediaRules.AuthNone)
                finalSecret = "";

            var nextVault = CloneVault();
            if (string.IsNullOrEmpty(finalSecret))
                nextVault.Remove(clean.Id);
            else
                nextVault[clean.Id] = new SecretEnvelope
                {
                    kind = clean.Kind,
                    base_url = clean.BaseUrl,
                    auth_mode = clean.AuthMode,
                    secret = finalSecret
                };

            if (!PersistVault(nextVault))
            {
                error = "加密保存网盘凭据失败";
                return false;
            }

            clean.Secret = finalSecret;
            if (existing != null)
            {
                int idx = drives.IndexOf(existing);
                drives[idx] = clean;
            }
            else
            {
                drives.Add(clean);
                if (string.IsNullOrEmpty(activeDriveId))
                {
                    activeDriveId = clean.Id;
                    SetPref(ActivePrefsKey, activeDriveId);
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
                error = "更新网盘加密凭据失败";
                return false;
            }
            drives.Remove(existing);
            if (string.Equals(activeDriveId, existing.Id, StringComparison.Ordinal))
            {
                activeDriveId = drives.Count > 0 ? drives[0].Id : "";
                SetPref(ActivePrefsKey, activeDriveId);
            }
            ReplaceVault(nextVault);
            PersistMeta();
            authVersion++;
            Changed?.Invoke();
            return true;
        }

        public bool UpdateRuntimeSecret(string driveId, string newSecret)
        {
            if (IsVaultLocked) return false;
            var existing = FindById(driveId);
            if (existing == null || string.IsNullOrEmpty(newSecret)) return false;
            var nextVault = CloneVault();
            nextVault[existing.Id] = new SecretEnvelope
            {
                kind = existing.Kind,
                base_url = existing.BaseUrl,
                auth_mode = existing.AuthMode,
                secret = newSecret
            };
            if (!PersistVault(nextVault)) return false;
            existing.Secret = newSecret;
            ReplaceVault(nextVault);
            authVersion++;
            return true;
        }

        public bool TryUpsertBatch(
            IReadOnlyList<(CloudDriveEntry Entry, string Secret)> incoming,
            out int savedCount,
            out string error)
        {
            savedCount = 0;
            error = "";
            if (incoming == null || incoming.Count == 0) return true;
            if (IsVaultLocked)
            {
                error = "头显密钥库暂时不可用，无法写入网盘凭据";
                return false;
            }

            var nextVault = CloneVault();
            var normalizedIncoming = new List<CloudDriveEntry>(incoming.Count);
            var incomingSecrets = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < incoming.Count; i++)
            {
                var pair = incoming[i];
                if (!ValidateAndNormalize(pair.Entry, pair.Secret, out var clean, out var itemErr))
                {
                    if (string.IsNullOrEmpty(error)) error = itemErr;
                    continue;
                }
                normalizedIncoming.Add(clean);
                incomingSecrets[clean.Id] = pair.Secret ?? "";
            }

            int mergedCount = 0;
            var merged = RemoteMediaRules.UpsertById(
                drives,
                normalizedIncoming,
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
                    }
                    else if (oldEntry != null && newEntry.Kind == RemoteMediaRules.Kind115Open &&
                             string.IsNullOrEmpty(incSecret) &&
                             oldEntry.Kind == RemoteMediaRules.Kind115Open)
                    {
                        finalSecret = oldEntry.Secret ?? "";
                    }
                    if (newEntry.AuthMode == RemoteMediaRules.AuthNone) finalSecret = "";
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
                error = "加密保存网盘凭据失败";
                return false;
            }
            savedCount = mergedCount;
            drives.Clear();
            drives.AddRange(merged);
            if (FindById(activeDriveId) == null)
            {
                activeDriveId = drives.Count > 0 ? drives[0].Id : "";
                SetPref(ActivePrefsKey, activeDriveId);
            }
            ReplaceVault(nextVault);
            PersistMeta();
            authVersion++;
            Changed?.Invoke();
            return true;
        }

        public void RecordRecent(string driveId, string itemId, string title, long fileBytes)
        {
            if (string.IsNullOrEmpty(driveId) || string.IsNullOrEmpty(itemId)) return;
            recents.RemoveAll(r => r.DriveId == driveId && r.ItemId == itemId);
            recents.Insert(0, new CloudRecentEntry
            {
                DriveId = driveId,
                ItemId = itemId,
                Title = title ?? "",
                FileBytes = Math.Max(0L, fileBytes),
                UpdatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            });
            if (recents.Count > MaxRecentItems) recents.RemoveRange(MaxRecentItems, recents.Count - MaxRecentItems);
            PersistRecents();
        }

        public void ClearRecents()
        {
            if (recents.Count == 0) return;
            recents.Clear();
            PersistRecents();
            Changed?.Invoke();
        }

        public static bool ValidateAndNormalize(CloudDriveEntry raw, string secret, out CloudDriveEntry clean, out string error)
        {
            clean = null;
            error = "";
            if (raw == null) { error = "网盘配置为空"; return false; }
            string kind = RemoteMediaRules.NormalizeCloudKind(raw.Kind);
            string authMode = RemoteMediaRules.NormalizeAuthMode(raw.AuthMode);
            if (!RemoteMediaRules.IsAllowedCloudAuth(kind, authMode))
            {
                error = $"不支持的网盘协议或鉴权方式：{raw.Kind}/{raw.AuthMode}";
                return false;
            }
            string id = string.IsNullOrWhiteSpace(raw.Id) ? Guid.NewGuid().ToString("D") : raw.Id.Trim();
            if (!RemoteMediaRules.IsValidRequiredField(id, RemoteMediaRules.MaxIdLength))
            {
                error = "网盘标识无效";
                return false;
            }
            string name = (raw.Name ?? "").Trim();
            if (name.Length == 0)
                name = kind == RemoteMediaRules.Kind115Open ? "115 网盘" : (kind == RemoteMediaRules.KindOpenList ? "OpenList" : "WebDAV");
            if (!RemoteMediaRules.IsValidRequiredField(name, RemoteMediaRules.MaxNameLength))
            {
                error = "网盘名称过长或包含非法字符";
                return false;
            }
            string baseUrl;
            if (kind == RemoteMediaRules.Kind115Open)
            {
                baseUrl = CloudDriveRules.Open115ApiBase;
            }
            else if (!RemoteMediaRules.TryNormalizeBaseUrl(raw.BaseUrl, out baseUrl))
            {
                error = "网盘地址无效，请填写 http(s)://主机[:端口][/路径]";
                return false;
            }
            string username = (raw.Username ?? "").Trim();
            string clientId = (raw.ClientId ?? "").Trim();
            string rootPath = kind == RemoteMediaRules.Kind115Open ? "0" : CloudDriveRules.NormalizePath(raw.RootPath);
            if (!RemoteMediaRules.IsValidOptionalField(username, RemoteMediaRules.MaxIdentityLength) ||
                !RemoteMediaRules.IsValidOptionalField(clientId, RemoteMediaRules.MaxIdentityLength) ||
                !RemoteMediaRules.IsValidOptionalField(rootPath, RemoteMediaRules.MaxPathLength) ||
                !RemoteMediaRules.IsValidOptionalField(secret, RemoteMediaRules.MaxSecretLength))
            {
                error = "网盘字段过长或包含非法控制字符";
                return false;
            }
            clean = new CloudDriveEntry
            {
                Id = id,
                Kind = kind,
                Name = name,
                BaseUrl = baseUrl,
                Username = username,
                ClientId = clientId,
                AuthMode = authMode,
                RootPath = rootPath
            };
            return true;
        }

        public void Reload(bool notify = true)
        {
            drives.Clear();
            string raw = GetPref(MetaPrefsKey);
            if (!string.IsNullOrWhiteSpace(raw))
            {
                try
                {
                    var list = JsonConvert.DeserializeObject<List<CloudDriveEntry>>(raw);
                    if (list != null)
                    {
                        for (int i = 0; i < list.Count && drives.Count < RemoteMediaRules.MaxEntriesPerKind; i++)
                            if (ValidateAndNormalize(list[i], "", out var clean, out _))
                                drives.Add(clean);
                    }
                }
                catch (JsonException) { }
            }
            activeDriveId = GetPref(ActivePrefsKey);
            if (FindById(activeDriveId) == null)
                activeDriveId = drives.Count > 0 ? drives[0].Id : "";
            LoadRecents();
            LoadVault();
            BindSecretsToDrives();
            if (notify) Changed?.Invoke();
        }

        void BindSecretsToDrives()
        {
            for (int i = 0; i < drives.Count; i++)
            {
                var d = drives[i];
                d.Secret = "";
                if (d.AuthMode == RemoteMediaRules.AuthNone) continue;
                if (vault.TryGetValue(d.Id, out var env) && env != null &&
                    string.Equals(env.kind, d.Kind, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(env.auth_mode, d.AuthMode, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(env.base_url, d.BaseUrl, StringComparison.Ordinal))
                {
                    d.Secret = env.secret ?? "";
                }
            }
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

        bool PersistVault(Dictionary<string, SecretEnvelope> next)
        {
            if (next.Count == 0) return WriteVault("");
            return WriteVault(JsonConvert.SerializeObject(next, Formatting.None));
        }

        void PersistMeta()
        {
            SetPref(MetaPrefsKey, JsonConvert.SerializeObject(drives, Formatting.None));
            FlushPrefs();
        }

        void LoadRecents()
        {
            recents.Clear();
            string raw = GetPref(RecentPrefsKey);
            if (string.IsNullOrWhiteSpace(raw)) return;
            try
            {
                var list = JsonConvert.DeserializeObject<List<CloudRecentEntry>>(raw);
                if (list != null) recents.AddRange(list);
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
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
                using var bridge = new AndroidJavaClass("com.abplayer.xr.BiliAccountBridge");
                return bridge.CallStatic<string>("loadCloudDriveCredentialsStatusJson", activity) ?? "{\"status\":\"transient_error\",\"json\":\"\"}";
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
                return bridge.CallStatic<bool>("saveCloudDriveCredentials", activity, plainJson ?? "");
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
