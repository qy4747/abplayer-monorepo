using System;
using System.Collections.Generic;
using UnityEngine;

namespace ABPlayer
{
    internal sealed class ConnectionSettingsStore
    {
        const string AvmKey = "avm_origin", SpatialKey = "spatial_origin", AvmEnabledKey = "avm_enabled";
        const string CloudDriveEnabledKey = "cloud_drive_enabled", EmbyEnabledKey = "emby_enabled";
        const string RailOrderKey = "rail_order_v1", RailDisabledKey = "rail_disabled_v1";
        const string LegacyTokenKey = "avm_token", LegacyOriginKey = "avm_token_origin";
        const string PreviewCredential = "fixture.avm.credential";
        string tokenOrigin = "", tokenValue = "";
        readonly Dictionary<string, string> preview;
        internal bool IsPreview => preview != null;
        readonly string defaultAvm, defaultSpatial;
        internal string AvmOrigin => ReadOrigin(AvmKey, defaultAvm);
        internal string SpatialOrigin => ReadOrigin(SpatialKey, defaultSpatial);
        internal bool IsAvmConfigured => !string.IsNullOrWhiteSpace(AvmOrigin);
        internal bool IsSpatialConfigured => !string.IsNullOrWhiteSpace(SpatialOrigin);
        internal bool AvmEnabled
        {
            get => !Has(AvmEnabledKey) || Get(AvmEnabledKey) != "0";
            set
            {
                Set(AvmEnabledKey, value ? "1" : "0");
                Flush();
            }
        }
        internal bool CloudDriveEnabled
        {
            get => !Has(CloudDriveEnabledKey) || Get(CloudDriveEnabledKey) != "0";
            set
            {
                Set(CloudDriveEnabledKey, value ? "1" : "0");
                Flush();
            }
        }
        internal bool EmbyEnabled
        {
            get => !Has(EmbyEnabledKey) || Get(EmbyEnabledKey) != "0";
            set
            {
                Set(EmbyEnabledKey, value ? "1" : "0");
                Flush();
            }
        }

        internal string[] GetRailOrder()
        {
            string raw = Get(RailOrderKey);
            if (string.IsNullOrWhiteSpace(raw)) return Array.Empty<string>();
            var list = new List<string>();
            foreach (var part in raw.Split('\n'))
            {
                string r = CatalogRailRules.NormalizeRoute(part);
                if (r.Length > 0 && CatalogRailRules.IsKnownRoute(r) && !list.Contains(r))
                    list.Add(r);
            }
            return list.ToArray();
        }

        internal void SetRailOrder(IReadOnlyList<string> orderedRoutes)
        {
            if (orderedRoutes == null || orderedRoutes.Count == 0)
            {
                Delete(RailOrderKey);
                Flush();
                return;
            }
            var clean = new List<string>(orderedRoutes.Count);
            for (int i = 0; i < orderedRoutes.Count; i++)
            {
                string r = CatalogRailRules.NormalizeRoute(orderedRoutes[i]);
                if (r.Length > 0 && CatalogRailRules.IsKnownRoute(r) && !clean.Contains(r))
                    clean.Add(r);
            }
            Set(RailOrderKey, string.Join("\n", clean));
            Flush();
        }

        internal HashSet<string> GetDisabledRailRoutes()
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            if (!AvmEnabled) set.Add("local");
            if (!CloudDriveEnabled) set.Add("cloud_drive");
            if (!EmbyEnabled) set.Add("emby");
            string raw = Get(RailDisabledKey);
            if (!string.IsNullOrWhiteSpace(raw))
            {
                foreach (var part in raw.Split('\n'))
                {
                    string r = CatalogRailRules.NormalizeRoute(part);
                    if (r.Length > 0 && CatalogRailRules.CanHideRoute(r) &&
                        r is not ("local" or "cloud_drive" or "emby"))
                        set.Add(r);
                }
            }
            return set;
        }

        internal bool IsRailRouteEnabled(string route)
        {
            string r = CatalogRailRules.NormalizeRoute(route);
            if (string.IsNullOrEmpty(r) || !CatalogRailRules.CanHideRoute(r)) return true;
            if (r == "local") return AvmEnabled;
            if (r == "cloud_drive") return CloudDriveEnabled;
            if (r == "emby") return EmbyEnabled;
            return !GetDisabledRailRoutes().Contains(r);
        }

        internal bool SetRailRouteEnabled(string route, bool enabled)
        {
            string normRoute = CatalogRailRules.NormalizeRoute(route);
            if (string.IsNullOrEmpty(normRoute) || !CatalogRailRules.CanHideRoute(normRoute)) return false;
            if (normRoute == "local") { if (AvmEnabled == enabled) return false; AvmEnabled = enabled; return true; }
            if (normRoute == "cloud_drive") { if (CloudDriveEnabled == enabled) return false; CloudDriveEnabled = enabled; return true; }
            if (normRoute == "emby") { if (EmbyEnabled == enabled) return false; EmbyEnabled = enabled; return true; }

            var extraDisabled = new List<string>();
            string raw = Get(RailDisabledKey);
            if (!string.IsNullOrWhiteSpace(raw))
            {
                foreach (var part in raw.Split('\n'))
                {
                    string r = CatalogRailRules.NormalizeRoute(part);
                    if (r.Length > 0 && CatalogRailRules.CanHideRoute(r) &&
                        r is not ("local" or "cloud_drive" or "emby") && !extraDisabled.Contains(r))
                        extraDisabled.Add(r);
                }
            }
            bool currentlyDisabled = extraDisabled.Contains(normRoute);
            if (currentlyDisabled == !enabled) return false;
            if (enabled) extraDisabled.Remove(normRoute);
            else extraDisabled.Add(normRoute);

            if (extraDisabled.Count == 0) Delete(RailDisabledKey);
            else Set(RailDisabledKey, string.Join("\n", extraDisabled));
            Flush();
            return true;
        }

        internal bool HasCustomRailConfig =>
            !AvmEnabled || !CloudDriveEnabled || !EmbyEnabled || Has(RailOrderKey) || Has(RailDisabledKey);

        internal void ResetRailConfig()
        {
            Set(AvmEnabledKey, "1");
            Set(CloudDriveEnabledKey, "1");
            Set(EmbyEnabledKey, "1");
            Delete(RailOrderKey);
            Delete(RailDisabledKey);
            Flush();
        }

        internal string RailSignature =>
            $"{(AvmEnabled ? 1 : 0)}:{(CloudDriveEnabled ? 1 : 0)}:{(EmbyEnabled ? 1 : 0)}:{Get(RailOrderKey)}:{Get(RailDisabledKey)}";

        internal ConnectionSettingsStore(string avm, string spatial, Dictionary<string, string> preview = null)
        {
            defaultAvm = avm;
            defaultSpatial = spatial;
            this.preview = preview;
            string credential = ReadCredential();
            int separator = credential.IndexOf('\n');
            if (separator > 0 && TryOrigin(credential.Substring(0, separator), out var stored))
            {
                tokenOrigin = stored;
                tokenValue = credential.Substring(separator + 1);
            }
            if (Has(LegacyTokenKey) || Has(LegacyOriginKey))
            {
                // Only migrate credentials scoped to the explicitly saved origin.
                // A failed or ambiguous migration requires re-pairing, never a plaintext fallback.
                string legacy = Get(LegacyTokenKey).Trim();
                if (tokenValue.Length == 0 && legacy.Length > 0 && !HasControl(legacy)
                    && TryOrigin(Get(AvmKey), out var origin)
                    && (!Has(LegacyOriginKey) || (TryOrigin(Get(LegacyOriginKey), out var scope) && scope == origin)))
                    WriteCredential(origin, legacy);
                Delete(LegacyTokenKey);
                Delete(LegacyOriginKey);
                Flush();
            }
        }

        static bool HasControl(string value)
        {
            foreach (char c in value) if (char.IsControl(c)) return true;
            return false;
        }

        string ReadCredential()
        {
            if (preview != null) return Get(PreviewCredential);
#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
                using var bridge = new AndroidJavaClass("com.abplayer.xr.BiliAccountBridge");
                return bridge.CallStatic<string>("loadAvmCredential", activity) ?? "";
            }
            catch (Exception) { return ""; }
#else
            return "";
#endif
        }

        bool WriteCredential(string origin, string token)
        {
            string credential = token.Length == 0 ? "" : origin + "\n" + token;
            if (preview != null)
            {
                if (credential.Length == 0) preview.Remove(PreviewCredential);
                else preview[PreviewCredential] = credential;
            }
#if UNITY_ANDROID && !UNITY_EDITOR
            else
            {
                try
                {
                    using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                    using var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
                    using var bridge = new AndroidJavaClass("com.abplayer.xr.BiliAccountBridge");
                    if (!bridge.CallStatic<bool>("saveAvmCredential", activity, credential)
                        || (credential.Length > 0 && ReadCredential() != credential)) return false;
                }
                catch (Exception) { return false; }
            }
#endif
            tokenOrigin = origin;
            tokenValue = token;
            return true;
        }

        internal bool IsTrusted(Guid desktopId) => Has("paired_desktop." + desktopId.ToString("N"));
        internal void Trust(Guid desktopId)
        {
            Set("paired_desktop." + desktopId.ToString("N"), "1");
            Flush();
        }

        internal static bool TryOrigin(string value, out string origin)
        {
            origin = "";
            if (string.IsNullOrWhiteSpace(value)) return false;
            value = value.Trim();
            foreach (char c in value)
                if (char.IsWhiteSpace(c) || char.IsControl(c) || c == '@' || c == '\\') return false;
            if (!value.Contains("://")) value = "http://" + value;
            if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
                || uri.Host.Length == 0 || uri.Port == 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0)
                return false;
            origin = uri.GetLeftPart(UriPartial.Authority);
            return true;
        }

        string ReadOrigin(string key, string fallback) =>
            TryOrigin(Has(key) ? Get(key) : fallback, out var value) ? value : "";

        internal bool HasTokenFor(string avm) => TryOrigin(avm, out var origin)
            && tokenValue.Length > 0 && string.Equals(origin, tokenOrigin, StringComparison.OrdinalIgnoreCase);

        internal string TokenFor(string avm) => HasTokenFor(avm) ? tokenValue : "";

        internal static bool PairedHost(string avm, string spatial) =>
            TryOrigin(avm, out var first) && TryOrigin(spatial, out var second) &&
            Uri.Compare(new Uri(first), new Uri(second), UriComponents.Scheme | UriComponents.Host,
                UriFormat.UriEscaped, StringComparison.OrdinalIgnoreCase) == 0;

        internal string TokenForRequest(string activeAvm, string url)
        {
            if (!HasTokenFor(activeAvm) || !Uri.TryCreate(url, UriKind.Absolute, out var target)
                || !string.IsNullOrEmpty(target.UserInfo) || url.Contains("\\"))
                return "";
            var authority = target.GetLeftPart(UriPartial.Authority);
            if (authority == tokenOrigin) return tokenValue;
            return authority == SpatialOrigin && PairedHost(tokenOrigin, authority) ? tokenValue : "";
        }

        internal static bool SameMediaOrigin(Uri manifest, Uri target) =>
            target.UserInfo.Length == 0 && manifest.GetLeftPart(UriPartial.Authority) == target.GetLeftPart(UriPartial.Authority);

        internal Dictionary<string,string> MediaHeaders(string avm, string manifest, string target = null)
        {
            string token = TokenForRequest(avm, manifest);
            if (token.Length == 0 || (target != null &&
                (!Uri.TryCreate(target, UriKind.Absolute, out var child) || !SameMediaOrigin(new Uri(manifest), child))))
                return null;
            return new Dictionary<string,string> { ["X-Access-Token"] = token };
        }

        internal bool TrySave(string avm, string spatial, string token, out string message)
        {
            if (!TryOrigin(avm, out var nextAvm) && !string.IsNullOrWhiteSpace(avm))
                { message = "AVM 片匣地址格式无效，请勿包含路径或查询参数"; return false; }
            if (!TryOrigin(spatial, out var nextSpatial) && !string.IsNullOrWhiteSpace(spatial))
                { message = "PC 3D 转换地址格式无效，请勿包含路径或查询参数"; return false; }
            token = (token ?? "").Trim();
            if (token.Length > 0 && nextAvm.Length == 0)
                { message = "保存访问令牌前请先填写 AVM 片匣地址"; return false; }
            if (HasControl(token)) { message = "访问令牌不能包含换行或控制字符"; return false; }
            if (token.Length > 0 ? !WriteCredential(nextAvm, token)
                : tokenValue.Length > 0 && !HasTokenFor(nextAvm) && !ClearToken())
                { message = "无法安全保存 AVM 片匣令牌"; return false; }
            Set(AvmKey, nextAvm);
            Set(SpatialKey, nextSpatial);
            Flush();
            message = "连接设置已生效";
            return true;
        }

        internal bool TrySaveAvm(string avm, string token, out string message) =>
            TrySave(avm, SpatialOrigin, token, out message);

        internal bool TrySaveSpatial(string spatial, out string message) =>
            TrySave(AvmOrigin, spatial, "", out message);

        internal bool ClearAvm() => TrySaveAvm("", "", out _);

        internal void ClearSpatial()
        {
            Set(SpatialKey, "");
            Flush();
        }

        internal bool ClearToken() => WriteCredential("", "");

        bool Has(string key) => preview != null ? preview.ContainsKey(key) : PlayerPrefs.HasKey(key);
        string Get(string key) => preview != null
            ? (preview.TryGetValue(key, out var value) ? value : "") : PlayerPrefs.GetString(key, "");
        void Set(string key, string value) { if (preview != null) preview[key] = value; else PlayerPrefs.SetString(key, value); }
        void Delete(string key) { if (preview != null) preview.Remove(key); else PlayerPrefs.DeleteKey(key); }
        void Flush() { if (preview == null) PlayerPrefs.Save(); }
    }

    public partial class NetworkManager
    {
        ConnectionSettingsStore connections;
#if UNITY_EDITOR
        public static bool VerifySpatialHeaders()
        {
            const string avm = "http://paired.test:18770", spatial = "http://paired.test:18790";
            const string manifest = spatial + "/api/spatial/media/abc/index.m3u8";
            var store = new ConnectionSettingsStore("", "", new Dictionary<string,string>());
            return store.TrySave(avm, spatial, "fixture", out _) &&
                store.MediaHeaders(avm, manifest, spatial + "/api/spatial/media/abc/000.ts")?["X-Access-Token"] == "fixture" &&
                store.MediaHeaders(avm, manifest, avm + "/000.ts") == null &&
                store.MediaHeaders(avm, manifest, "http://other.test:18790/000.ts") == null &&
                store.MediaHeaders(avm, "http://paired.test:18791/000.ts") == null &&
                store.MediaHeaders(avm, "https://paired.test:18790/000.ts") == null &&
                store.TrySaveSpatial("http://other.test:18790", out _) &&
                store.MediaHeaders(avm, "http://other.test:18790/000.ts") == null;
        }
#endif
        internal ConnectionSettingsStore Connections
        {
            get { if (connections == null) InitializeConnectionSettings(); return connections; }
        }

        public bool TryUpdateConnectionSettings(string avm, string spatial, string token, out string message)
        {
            if (!Connections.TrySave(avm, spatial, token, out message))
                return false;
            ApplyConnectionSettings();
            return true;
        }

        public void SetAvmEnabled(bool enabled)
        {
            if (Connections.AvmEnabled == enabled) return;
            Connections.AvmEnabled = enabled;
            Catalog.NotifyAvmEnabledChanged();
            ConnectionsChanged?.Invoke();
        }
        public void SetCloudDriveEnabled(bool enabled)
        {
            if (Connections.CloudDriveEnabled == enabled) return;
            Connections.CloudDriveEnabled = enabled;
            Catalog.NotifyAvmEnabledChanged();
            ConnectionsChanged?.Invoke();
        }
        public void SetEmbyEnabled(bool enabled)
        {
            if (Connections.EmbyEnabled == enabled) return;
            Connections.EmbyEnabled = enabled;
            Catalog.NotifyAvmEnabledChanged();
            ConnectionsChanged?.Invoke();
        }
        public void SetRailRouteEnabled(string route, bool enabled)
        {
            if (!Connections.SetRailRouteEnabled(route, enabled)) return;
            Catalog.NotifyAvmEnabledChanged();
            ConnectionsChanged?.Invoke();
        }
        public void SetRailOrder(IReadOnlyList<string> orderedRoutes)
        {
            Connections.SetRailOrder(orderedRoutes);
            Catalog.NotifyAvmEnabledChanged();
            ConnectionsChanged?.Invoke();
        }
        public void ResetRailCustomization()
        {
            Connections.ResetRailConfig();
            Catalog.NotifyAvmEnabledChanged();
            ConnectionsChanged?.Invoke();
        }
        void InitializeConnectionSettings()
        {
            if (connections != null) return;
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            string preview = XrReplay.FixtureOrigin;
#if UNITY_EDITOR
            if (string.IsNullOrEmpty(preview)) preview = Environment.GetEnvironmentVariable("ABPLAYER_PREVIEW_ORIGIN");
#endif
            if (!string.IsNullOrEmpty(preview))
            {
                spatialOrigin = preview;
#if UNITY_EDITOR
                avmOrigin = Environment.GetEnvironmentVariable("ABPLAYER_PREVIEW_AVM_ORIGIN") ?? preview;
#else
                avmOrigin = "http://127.0.0.1:18792";
#endif
                connections = new ConnectionSettingsStore(avmOrigin, spatialOrigin, new Dictionary<string, string>());
                connections.TrySave(avmOrigin, spatialOrigin, "abplayer-loopback-fixture", out _);
                return;
            }
#endif
            string fallbackAvm = string.IsNullOrEmpty(avmOrigin) ? DevDefaults.AvmOrigin : avmOrigin;
            string fallbackSpatial = string.IsNullOrEmpty(spatialOrigin) ? DevDefaults.SpatialOrigin : spatialOrigin;
            connections = new ConnectionSettingsStore(fallbackAvm, fallbackSpatial);
            avmOrigin = connections.AvmOrigin;
            spatialOrigin = connections.SpatialOrigin;
        }
    }
}
