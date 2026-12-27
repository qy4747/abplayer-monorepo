using System;
using System.Collections;
using System.Collections.Generic;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace ABPlayer
{
    // A receipt is derived only from the requested items of this one packet.
    // The packet, tokens and cookie never go into a log or the receipt.
    internal sealed class DesktopPairing
    {
        const int Protocol = 2;

        sealed class Item
        {
            internal bool Requested, Saved, Verified;
            internal string Message = "";
            internal bool Failed => Requested && !(Saved && Verified);
            internal JObject Receipt() => new JObject
            {
                ["requested"] = Requested, ["saved"] = Saved,
                ["verified"] = Verified, ["message"] = Message
            };
        }

        readonly Item avm = new(), spatial = new(), bili = new(), external = new(), cloud = new(), emby = new();
        string desktopId, desktopName, sessionId, avmOrigin, spatialOrigin, token, cookie, biliAccessKey;
        string extName, extOrigin, extDialect, extAuthMode, extSecret;
        readonly List<(CloudDriveEntry Entry, string Secret)> cloudDrives = new();
        readonly List<(EmbyServerEntry Entry, string Secret)> embyServers = new();
        bool trustedUsb;
        bool? avmEnabled, cloudDriveEnabled, embyEnabled;
        Guid desktop;

        static bool ValidField(string value, int limit)
        {
            if (value == null || value.Length > limit) return false;
            foreach (char c in value)
                if (char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format)
                    return false;
            return true;
        }

        internal static DesktopPairing Parse(string body)
        {
            if (string.IsNullOrEmpty(body) || !RemoteMediaRules.FitsPairingPayloadLimit(body)) return null;
            JObject json;
            try
            {
                json = JObject.Parse(body, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            }
            catch (JsonException) { return null; }
            if (json["protocol_version"]?.Type != JTokenType.Integer || json["protocol_version"].ToString() != Protocol.ToString())
                return null;
            string Read(string key) => json[key] == null ? "" : json[key].Type == JTokenType.String ? (string)json[key] : null;
            bool? parsedAvmEnabled = null;
            var avmEnabledToken = json["avm_enabled"];
            if (avmEnabledToken != null)
            {
                if (avmEnabledToken.Type != JTokenType.Boolean) return null;
                parsedAvmEnabled = (bool)avmEnabledToken;
            }
            bool? parsedCloudEnabled = null;
            var cloudEnabledToken = json["cloud_drive_enabled"];
            if (cloudEnabledToken != null)
            {
                if (cloudEnabledToken.Type != JTokenType.Boolean) return null;
                parsedCloudEnabled = (bool)cloudEnabledToken;
            }
            bool? parsedEmbyEnabled = null;
            var embyEnabledToken = json["emby_enabled"];
            if (embyEnabledToken != null)
            {
                if (embyEnabledToken.Type != JTokenType.Boolean) return null;
                parsedEmbyEnabled = (bool)embyEnabledToken;
            }
            var packet = new DesktopPairing
            {
                sessionId = Read("session_id"), desktopId = Read("desktop_id"), desktopName = Read("desktop_name"),
                avmOrigin = Read("avm_origin"), spatialOrigin = Read("spatial_origin"),
                token = Read("avm_token"), cookie = Read("bilibili_cookie"), biliAccessKey = Read("bilibili_access_key"),
                extName = Read("ext_source_name"), extOrigin = Read("ext_source_origin"),
                extDialect = Read("ext_source_dialect"), extAuthMode = Read("ext_source_auth_mode"),
                extSecret = Read("ext_source_secret"),
                trustedUsb = json["trusted_usb"]?.Type == JTokenType.Boolean && (bool)json["trusted_usb"],
                avmEnabled = parsedAvmEnabled,
                cloudDriveEnabled = parsedCloudEnabled,
                embyEnabled = parsedEmbyEnabled
            };
            if (!ParseCloudDrives(json["cloud_drives"], packet.cloudDrives)) return null;
            if (!ParseEmbyServers(json["emby_servers"], packet.embyServers)) return null;
            if (!Guid.TryParseExact(packet.desktopId, "D", out packet.desktop) || packet.desktop == Guid.Empty
                || !ValidField(packet.sessionId, 128) || string.IsNullOrWhiteSpace(packet.sessionId)
                || !ValidField(packet.desktopName, 128) || string.IsNullOrWhiteSpace(packet.desktopName)
                || !ValidField(packet.avmOrigin, 512) || !ValidField(packet.spatialOrigin, 512)
                || !ValidField(packet.token, 4096) || !ValidField(packet.cookie, 32768)
                || !ValidField(packet.biliAccessKey, 512)
                || !ValidField(packet.extName, 64) || !ValidField(packet.extOrigin, 512)
                || !ValidField(packet.extDialect, 64) || !ValidField(packet.extAuthMode, 32)
                || !ValidField(packet.extSecret, 4096)) return null;
            packet.avm.Requested = packet.avmOrigin.Length > 0;
            packet.spatial.Requested = packet.spatialOrigin.Length > 0;
            packet.bili.Requested = packet.cookie.Length > 0;
            packet.external.Requested = packet.extOrigin.Length > 0;
            packet.cloud.Requested = packet.cloudDrives.Count > 0 || packet.cloudDriveEnabled.HasValue;
            packet.emby.Requested = packet.embyServers.Count > 0 || packet.embyEnabled.HasValue;
            if (!packet.bili.Requested && packet.biliAccessKey.Length > 0)
                return null;
            if (!packet.external.Requested && packet.extSecret.Length > 0)
                return null;
            if (!packet.avm.Requested && (packet.token.Length > 0 || !(packet.spatial.Requested || packet.bili.Requested || packet.external.Requested || packet.cloud.Requested || packet.emby.Requested)))
                return null;
            ConnectionSettingsStore.TryOrigin(packet.avmOrigin, out packet.avmOrigin);
            ConnectionSettingsStore.TryOrigin(packet.spatialOrigin, out packet.spatialOrigin);
            if (packet.external.Requested)
                ExternalSourceRules.TryNormalizeOrigin(packet.extOrigin, out packet.extOrigin);
            return packet;
        }

        internal bool NeedsConsent(
            ConnectionSettingsStore store,
            bool loopbackTransport = false,
            ExternalSourceStore externalStore = null,
            CloudDriveStore cloudStore = null,
            EmbyStore embyStore = null)
        {
            if (loopbackTransport && trustedUsb) return false;
            if (!store.IsTrusted(desktop)
                || (avm.Requested && (avmOrigin.Length == 0 || avmOrigin != store.AvmOrigin))
                || (spatial.Requested && (spatialOrigin.Length == 0 || spatialOrigin != store.SpatialOrigin))
                || (external.Requested && (extOrigin.Length == 0 || externalStore == null || extOrigin != externalStore.RemoteOrigin || ExternalSourceRules.NormalizeAuthMode(extAuthMode) != externalStore.RemoteAuthMode)))
                return true;
            if (cloud.Requested)
            {
                for (int i = 0; i < cloudDrives.Count; i++)
                {
                    var d = cloudDrives[i].Entry;
                    var ex = cloudStore?.FindById(d.Id);
                    if (ex == null || ex.Kind != d.Kind || ex.BaseUrl != d.BaseUrl || ex.AuthMode != d.AuthMode)
                        return true;
                }
            }
            if (emby.Requested)
            {
                for (int i = 0; i < embyServers.Count; i++)
                {
                    var s = embyServers[i].Entry;
                    var ex = embyStore?.FindById(s.Id);
                    if (ex == null || ex.Kind != s.Kind || ex.BaseUrl != s.BaseUrl)
                        return true;
                }
            }
            return false;
        }

        internal string ConsentText(string pairUrl)
        {
            var lines = new List<string> { desktopName + "   ·   " + new Uri(pairUrl).Authority };
            if (avm.Requested) lines.Add((avmEnabled == false ? "PC 文件夹服务" : "AVM 片匣") + (token.Length > 0 ? "与令牌" : "") + "   " + Display(avmOrigin));
            if (spatial.Requested) lines.Add("PC 3D 转换   " + Display(spatialOrigin));
            if (bili.Requested) lines.Add("B站账号同步（登录态）");
            if (external.Requested) lines.Add("第三方源" + (extSecret.Length > 0 ? "与鉴权" : "") + "   " + Display(extOrigin));
            if (cloud.Requested)
            {
                var names = new List<string>(cloudDrives.Count);
                for (int i = 0; i < cloudDrives.Count; i++)
                    names.Add($"{cloudDrives[i].Entry.Name}({cloudDrives[i].Entry.BaseUrl})");
                lines.Add(names.Count > 0 ? RemoteMediaRules.FormatConsentSummary("网盘", names, 3) : $"网盘侧栏开关：{(cloudDriveEnabled == true ? "开" : "关")}");
            }
            if (emby.Requested)
            {
                var names = new List<string>(embyServers.Count);
                for (int i = 0; i < embyServers.Count; i++)
                    names.Add($"{embyServers[i].Entry.Name}({embyServers[i].Entry.BaseUrl})");
                lines.Add(names.Count > 0 ? RemoteMediaRules.FormatConsentSummary("Emby", names, 3) : $"Emby 侧栏开关：{(embyEnabled == true ? "开" : "关")}");
            }
            return string.Join("\n", lines);
        }

        static string Display(string origin) => string.IsNullOrEmpty(origin) ? "无效地址" : origin;

        static IEnumerator Probe(Item item, string origin, string accessToken, bool isAvm, Action<Guid> onVerified)
        {
            item.Message = isAvm ? "AVM 片匣验证失败" : "PC 3D 转换验证失败";
            if (origin.Length == 0) yield break;
            using var request = UnityWebRequest.Get(origin + (isAvm ? "/api/quest/verify" : "/api/spatial/health"));
            request.timeout = 6;
            request.redirectLimit = 0;
            if (accessToken.Length > 0) request.SetRequestHeader("X-Access-Token", accessToken);
            yield return request.SendWebRequest();
            if (request.result != UnityWebRequest.Result.Success || request.responseCode != 200) yield break;
            JObject json;
            try { json = JObject.Parse(request.downloadHandler.text ?? ""); }
            catch (JsonException) { yield break; }
            bool True(string key) => json[key]?.Type == JTokenType.Boolean && (bool)json[key];
            var id = json[isAvm ? "library_id" : "avm_library_id"];
            if (!True("ok") || (!isAvm && !True("avm_library_match")) || id?.Type != JTokenType.String
                || !Guid.TryParseExact((string)id, "D", out var library) || library == Guid.Empty) yield break;
            item.Verified = true;
            item.Message = "";
            onVerified(library);
        }

        internal IEnumerator Apply(NetworkManager network)
        {
            var store = network.Connections;
            Guid avmLibrary = default, spatialLibrary = default;
            if (avm.Requested)
                yield return Probe(avm, avmOrigin, token.Length > 0 ? token : store.TokenFor(avmOrigin),
                    true, id => avmLibrary = id);
            if (spatial.Requested)
            {
                string paired = avm.Requested ? avmOrigin : store.AvmOrigin;
                string credential = avm.Verified && token.Length > 0 ? token : store.TokenFor(paired);
                if (ConnectionSettingsStore.PairedHost(paired, spatialOrigin) && credential.Length > 0)
                    yield return Probe(spatial, spatialOrigin, credential, false, id => spatialLibrary = id);
                else spatial.Message = "请先配对同一台电脑的 AVM 片匣";
            }

            if (avm.Verified && spatial.Verified && avmLibrary != spatialLibrary)
            {
                avm.Verified = spatial.Verified = false;
                avm.Message = spatial.Message = "两个服务连接的 AVM 片匣不一致";
            }
            if (avm.Verified && !(avm.Saved = store.TrySaveAvm(avmOrigin, token, out _)))
                avm.Message = "AVM 片匣设置保存失败";
            if (spatial.Verified && !(spatial.Saved = store.TrySaveSpatial(spatialOrigin, out _)))
                spatial.Message = "PC 3D 转换设置保存失败";
            bool appliedAvmEnabled = false;
            if (avmEnabled.HasValue && (avm.Saved || (!avm.Requested && spatial.Saved)))
            {
                store.AvmEnabled = avmEnabled.Value;
                appliedAvmEnabled = true;
            }
            if (avm.Saved || spatial.Saved || appliedAvmEnabled) network.ApplyConnectionSettings();

            if (bili.Requested)
            {
                BilibiliQrPollResult login = null;
                yield return network.Catalog.Bilibili.CompleteCookieHeaderLogin(cookie, biliAccessKey, result => login = result);
                bili.Verified = login?.Verified == true;
                bili.Saved = login?.Status == "confirmed";
                if (bili.Failed) bili.Message = bili.Verified ? "B站登录态加密保存失败" : "B站登录态验证失败";
            }
            if (!appliedAvmEnabled && avmEnabled.HasValue && !avm.Requested && !spatial.Requested && bili.Saved)
            {
                store.AvmEnabled = avmEnabled.Value;
                network.ApplyConnectionSettings();
            }
            if (external.Requested)
            {
                bool extOk = false;
                string extMsg = "";
                yield return network.ExternalSources.VerifyRemoteEndpoint(extOrigin, extAuthMode, extSecret, (ok, msg) => { extOk = ok; extMsg = msg; });
                external.Verified = extOk;
                if (extOk)
                {
                    external.Saved = network.ExternalSources.TrySaveRemote(extName, extOrigin, extDialect, extAuthMode, extSecret, out var saveMsg);
                    external.Message = external.Saved ? "" : saveMsg;
                }
                else
                {
                    external.Message = string.IsNullOrEmpty(extMsg) ? "第三方源验证失败" : extMsg;
                }
            }
            if (cloud.Requested)
                yield return ApplyCloudDrives(network);
            if (emby.Requested)
                yield return ApplyEmbyServers(network);
            if ((avm.Saved || spatial.Saved || bili.Saved || external.Saved || cloud.Saved || emby.Saved) && !store.IsTrusted(desktop))
                store.Trust(desktop);
        }

        IEnumerator ApplyCloudDrives(NetworkManager network)
        {
            if (cloudDrives.Count == 0)
            {
                if (cloudDriveEnabled.HasValue) network.SetCloudDriveEnabled(cloudDriveEnabled.Value);
                cloud.Saved = true;
                cloud.Verified = true;
                yield break;
            }
            if (network.CloudDrives.IsVaultLocked)
            {
                cloud.Message = "头显密钥库暂时不可用，已锁定网盘凭据写入";
                yield break;
            }
            int n = cloudDrives.Count;
            var okFlags = new bool[n];
            var msgs = new string[n];
            yield return RunBoundedProbes(network, cloudDrives, 4, 30f, (pair, done) =>
            {
                var ex = network.CloudDrives.FindById(pair.Entry.Id);
                string probeSec = pair.Secret;
                if (ex != null && RemoteMediaRules.ShouldPreserveSecret(ex.Kind, ex.BaseUrl, ex.AuthMode,
                    pair.Entry.Kind, pair.Entry.BaseUrl, pair.Entry.AuthMode, probeSec))
                    probeSec = ex.Secret;
                return network.CloudClient.Probe(pair.Entry, probeSec, done);
            }, okFlags, msgs);

            var verified = new List<(CloudDriveEntry Entry, string Secret)>(n);
            int failed = 0;
            string firstErr = "";
            for (int i = 0; i < n; i++)
            {
                if (okFlags[i]) verified.Add(cloudDrives[i]);
                else { failed++; if (string.IsNullOrEmpty(firstErr)) firstErr = string.IsNullOrEmpty(msgs[i]) ? "验证失败" : msgs[i]; }
            }
            int savedCount = 0;
            string saveErr = "";
            if (verified.Count > 0)
                network.CloudDrives.TryUpsertBatch(verified, out savedCount, out saveErr);
            if (cloudDriveEnabled.HasValue) network.SetCloudDriveEnabled(cloudDriveEnabled.Value);

            cloud.Saved = savedCount > 0;
            cloud.Verified = failed == 0 && savedCount == n;
            if (!string.IsNullOrEmpty(saveErr)) cloud.Message = saveErr;
            else if (failed > 0) cloud.Message = $"网盘已保存 {savedCount}/{n}，{failed} 项失败：{firstErr}";
        }

        IEnumerator ApplyEmbyServers(NetworkManager network)
        {
            if (embyServers.Count == 0)
            {
                if (embyEnabled.HasValue) network.SetEmbyEnabled(embyEnabled.Value);
                emby.Saved = true;
                emby.Verified = true;
                yield break;
            }
            if (network.EmbyServers.IsVaultLocked)
            {
                emby.Message = "头显密钥库暂时不可用，已锁定 Emby 凭据写入";
                yield break;
            }
            int n = embyServers.Count;
            var okFlags = new bool[n];
            var msgs = new string[n];
            var resolved = new (EmbyServerEntry Entry, string Secret)[n];
            yield return RunBoundedProbes(network, embyServers, 4, 30f, (pair, done) =>
                ProbeAndExchangeEmby(network, pair.Entry, pair.Secret, (ok, msg, outEntry, outSec) =>
                {
                    if (ok)
                    {
                        for (int k = 0; k < n; k++)
                            if (ReferenceEquals(embyServers[k].Entry, pair.Entry)) { resolved[k] = (outEntry, outSec); break; }
                    }
                    done(ok, msg);
                }), okFlags, msgs);

            var verified = new List<(EmbyServerEntry Entry, string Secret)>(n);
            int failed = 0;
            string firstErr = "";
            for (int i = 0; i < n; i++)
            {
                if (okFlags[i] && resolved[i].Entry != null) verified.Add(resolved[i]);
                else { failed++; if (string.IsNullOrEmpty(firstErr)) firstErr = string.IsNullOrEmpty(msgs[i]) ? "验证失败" : msgs[i]; }
            }
            int savedCount = 0;
            string saveErr = "";
            if (verified.Count > 0)
                network.EmbyServers.TryUpsertBatch(verified, out savedCount, out saveErr);
            if (embyEnabled.HasValue) network.SetEmbyEnabled(embyEnabled.Value);

            emby.Saved = savedCount > 0;
            emby.Verified = failed == 0 && savedCount == n;
            if (!string.IsNullOrEmpty(saveErr)) emby.Message = saveErr;
            else if (failed > 0) emby.Message = $"Emby 已保存 {savedCount}/{n}，{failed} 项失败：{firstErr}";
        }

        static IEnumerator ProbeAndExchangeEmby(
            NetworkManager network,
            EmbyServerEntry entry,
            string incomingSecret,
            Action<bool, string, EmbyServerEntry, string> done)
        {
            var ex = network.EmbyServers.FindById(entry.Id);
            string probeSec = incomingSecret;
            if (ex != null && RemoteMediaRules.ShouldPreserveSecret(ex.Kind, ex.BaseUrl, ex.AuthMode,
                entry.Kind, entry.BaseUrl, entry.AuthMode, probeSec))
                probeSec = ex.Secret;
            EmbyAuthResult res = null;
            yield return network.EmbyClient.AuthenticateAndProbe(entry, probeSec, 5, r => res = r);
            if (res == null || !res.Ok)
            {
                done(false, res?.Error ?? "Emby 验证失败", null, "");
                yield break;
            }
            var finalEntry = entry.CloneMeta();
            finalEntry.Kind = res.DetectedKind;
            finalEntry.UserId = res.UserId;
            // Never persist raw password on headset.
            finalEntry.AuthMode = entry.AuthMode == RemoteMediaRules.AuthApiKey ? RemoteMediaRules.AuthApiKey : RemoteMediaRules.AuthToken;
            if (string.IsNullOrWhiteSpace(finalEntry.Name) && !string.IsNullOrWhiteSpace(res.ServerName))
                finalEntry.Name = res.ServerName;
            done(true, "", finalEntry, res.AccessToken);
        }

        static IEnumerator RunBoundedProbes<T>(
            MonoBehaviour runner,
            IReadOnlyList<T> items,
            int maxConcurrency,
            float totalBudgetSec,
            Func<T, Action<bool, string>, IEnumerator> probeFn,
            bool[] okFlags,
            string[] messages)
        {
            int n = items.Count;
            var completed = new bool[n];
            int next = 0, inFlight = 0, doneCount = 0;
            bool timedOut = false;
            double started = Time.realtimeSinceStartupAsDouble;

            while (doneCount < n)
            {
                while (inFlight < maxConcurrency && next < n)
                {
                    int idx = next++;
                    inFlight++;
                    runner.StartCoroutine(probeFn(items[idx], (ok, msg) =>
                    {
                        if (timedOut || completed[idx]) return;
                        completed[idx] = true;
                        okFlags[idx] = ok;
                        messages[idx] = msg ?? "";
                        inFlight--;
                        doneCount++;
                    }));
                }
                if (Time.realtimeSinceStartupAsDouble - started >= totalBudgetSec)
                {
                    timedOut = true;
                    for (int i = 0; i < n; i++)
                        if (!completed[i]) { okFlags[i] = false; messages[i] = "验证超时"; }
                    yield break;
                }
                yield return null;
            }
        }

        static bool ParseCloudDrives(JToken token, List<(CloudDriveEntry Entry, string Secret)> dest)
        {
            if (token == null) return true;
            if (token is not JArray arr || arr.Count > RemoteMediaRules.MaxEntriesPerKind) return false;
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i] is not JObject obj) return false;
                string Str(string k) => obj[k] == null ? "" : obj[k].Type == JTokenType.String ? (string)obj[k] : null;
                string id = Str("id"), kind = Str("kind"), name = Str("name"), baseUrl = Str("base_url");
                string user = Str("username"), cid = Str("client_id"), auth = Str("auth_mode"), sec = Str("secret"), root = Str("root_path");
                if (id == null || kind == null || name == null || baseUrl == null || user == null || cid == null || auth == null || sec == null || root == null)
                    return false;
                var raw = new CloudDriveEntry { Id = id, Kind = kind, Name = name, BaseUrl = baseUrl, Username = user, ClientId = cid, AuthMode = auth, RootPath = root };
                if (!CloudDriveStore.ValidateAndNormalize(raw, sec, out var clean, out _)) return false;
                dest.Add((clean, sec));
            }
            return true;
        }

        static bool ParseEmbyServers(JToken token, List<(EmbyServerEntry Entry, string Secret)> dest)
        {
            if (token == null) return true;
            if (token is not JArray arr || arr.Count > RemoteMediaRules.MaxEntriesPerKind) return false;
            for (int i = 0; i < arr.Count; i++)
            {
                if (arr[i] is not JObject obj) return false;
                string Str(string k) => obj[k] == null ? "" : obj[k].Type == JTokenType.String ? (string)obj[k] : null;
                string id = Str("id"), kind = Str("kind"), name = Str("name"), baseUrl = Str("base_url");
                string auth = Str("auth_mode"), user = Str("username"), uid = Str("user_id"), sec = Str("secret");
                if (id == null || kind == null || name == null || baseUrl == null || auth == null || user == null || uid == null || sec == null)
                    return false;
                var raw = new EmbyServerEntry { Id = id, Kind = kind, Name = name, BaseUrl = baseUrl, AuthMode = auth, Username = user, UserId = uid };
                if (!EmbyStore.ValidateAndNormalize(raw, sec, out var clean, out _)) return false;
                dest.Add((clean, sec));
            }
            return true;
        }

        internal JObject Receipt(string decision)
        {
            bool ok = decision == "allow" && !avm.Failed && !spatial.Failed && !bili.Failed && !external.Failed && !cloud.Failed && !emby.Failed;
            string status = decision == "allow" ? (ok ? "applied" : "partial") : decision;
            string message = status switch
            {
                "applied" => "同步成功",
                "rejected" => "已拒绝本次同步",
                "cancelled" => "本次同步已取消",
                _ => avm.Failed ? avm.Message : spatial.Failed ? spatial.Message : bili.Failed ? bili.Message : external.Failed ? external.Message : cloud.Failed ? cloud.Message : emby.Message
            };
            var results = new JObject
            {
                ["avm"] = avm.Receipt(), ["spatial"] = spatial.Receipt(), ["bilibili"] = bili.Receipt()
            };
            if (external.Requested) results["external_source"] = external.Receipt();
            if (cloud.Requested) results["cloud_drive"] = cloud.Receipt();
            if (emby.Requested) results["emby"] = emby.Receipt();
            return new JObject
            {
                ["protocol_version"] = Protocol, ["session_id"] = sessionId,
                ["desktop_id"] = desktopId, ["desktop_name"] = desktopName,
                ["ok"] = ok, ["status"] = status, ["message"] = message,
                ["results"] = results
            };
        }
    }
}
