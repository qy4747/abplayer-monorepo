using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace ABPlayer
{
    public sealed partial class BilibiliClient
    {
        // ---------------------------------------------------------------------
        // Session Restore, QR Login, Logout & Playback Heartbeat
        // ---------------------------------------------------------------------

        static bool IsExplicitUnauthenticatedNav(JObject nav, long statusCode)
        {
            if (nav == null || statusCode == 0 || statusCode >= 500) return false;
            if (!TryReadInt(nav["code"], out int code)) return false;
            if (code == -101) return true;
            var data = nav["data"] as JObject;
            return statusCode == 200 && code == 0 && data != null &&
                   TryReadBool(data["isLogin"], out bool isLogin) && !isLogin;
        }

        public IEnumerator VerifyPersistedSession()
        {
            if (!HasAuthCookie(cookies))
            {
                FlushPendingPersistedClear();
                int removedOrphans = cookies.RemoveAll(c => c != null && BilibiliAppFeedRules.IsInternalTokenCookie(c.name, c.domain));
                if (removedOrphans > 0) SavePersistedCookies();
                SessionVerified = true;
                if (LoggedIn || IsVip || Mid != 0)
                {
                    LoggedIn = false;
                    IsVip = false;
                    Mid = 0;
                    UserName = "";
                    AuthChanged?.Invoke();
                }
                yield break;
            }

            int authSnap = AuthVersion;
            int verifiedSnap = navVerifiedEpoch;
            JObject nav = null;
            long statusCode = 0;
            // Always fetch a fresh /nav probe rather than relying on a cached result when checking revocation.
            yield return FetchNavDeduplicated(forceRefresh: true, (j, c) => { nav = j; statusCode = c; }, timeoutSec: 8);
            if (authSnap != AuthVersion)
            {
                yield break;
            }

            // Offline / transient network error on cold start: preserve stored state without revoking.
            if (nav == null || statusCode == 0 || statusCode >= 500)
            {
                Debug.LogWarning($"[BiliAuth] verify_preserve reason=transport http={statusCode} hasJson={nav != null}");
                yield break;
            }

            var data = nav["data"] as JObject;
            UpdateWbiKeysFromNavData(data);
            if (TryParseVerifiedNav(nav, statusCode, out var verifiedData, out _))
            {
                SessionVerified = true;
                bool wasLoggedIn = LoggedIn;
                LoggedIn = true;
                SyncVerifiedNavIdentity(verifiedData);
                if (!wasLoggedIn)
                    AuthChanged?.Invoke();
                yield break;
            }

            if (verifiedSnap != navVerifiedEpoch)
            {
                // A newer concurrent /nav already verified this account while our probe was in flight.
                yield break;
            }

            bool hasCode = TryReadInt(nav["code"], out int code);
            if (!IsExplicitUnauthenticatedNav(nav, statusCode))
            {
                // Anti-risk-control (-352/-412/-509/-400), malformed/captive-portal JSON, or non-200 error:
                // preserve persisted cookies so switching Wi-Fi/proxy never wipes a valid session.
                Debug.LogWarning($"[BiliAuth] verify_preserve reason=non_explicit_unauth http={statusCode} code={(hasCode ? code.ToString(CultureInfo.InvariantCulture) : "non_int")}");
                yield break;
            }

            // Confirm once through the clean cookie-override transport before permanently wiping Keystore.
            yield return ConfirmUnauthenticatedAndClear("verify_persisted", authSnap, verifiedSnap, null);
        }

        IEnumerator ConfirmUnauthenticatedAndClear(string source, int expectedAuthVersion, int expectedVerifiedEpoch, Action<bool> done)
        {
            if (expectedAuthVersion != AuthVersion || expectedVerifiedEpoch != navVerifiedEpoch || !HasAuthCookie(cookies))
            {
                done?.Invoke(false);
                yield break;
            }

            var snapshot = SnapshotCookies();
            JObject confirmNav = null;
            long confirmStatus = 0;
            yield return SendJsonGet(
                ApiOrigin + "/x/web-interface/nav",
                (j, c, _, __) => { confirmNav = j; confirmStatus = c; },
                cookieJarOverride: snapshot,
                captureSetCookies: false,
                timeoutSec: 8,
                trackAsInteractiveAuth: false);

            if (expectedAuthVersion != AuthVersion || expectedVerifiedEpoch != navVerifiedEpoch)
            {
                done?.Invoke(false);
                yield break;
            }

            if (confirmNav == null || confirmStatus == 0 || confirmStatus >= 500)
            {
                Debug.LogWarning($"[BiliAuth] confirm_preserve source={source} reason=transport http={confirmStatus} hasJson={confirmNav != null}");
                done?.Invoke(false);
                yield break;
            }

            var data = confirmNav["data"] as JObject;
            UpdateWbiKeysFromNavData(data);
            if (TryParseVerifiedNav(confirmNav, confirmStatus, out var verifiedData, out _))
            {
                CacheVerifiedNav(confirmNav, confirmStatus);
                SessionVerified = true;
                bool wasLoggedIn = LoggedIn;
                LoggedIn = true;
                SyncVerifiedNavIdentity(verifiedData);
                if (!wasLoggedIn)
                    AuthChanged?.Invoke();
                Debug.LogWarning($"[BiliAuth] confirm_recovered source={source}");
                done?.Invoke(false);
                yield break;
            }

            bool hasCode = TryReadInt(confirmNav["code"], out int code);
            if (!IsExplicitUnauthenticatedNav(confirmNav, confirmStatus))
            {
                Debug.LogWarning($"[BiliAuth] confirm_preserve source={source} reason=non_explicit_unauth http={confirmStatus} code={(hasCode ? code.ToString(CultureInfo.InvariantCulture) : "non_int")}");
                done?.Invoke(false);
                yield break;
            }

            // Server explicitly confirmed the stored cookies are revoked or expired.
            ClearAuthState(clearPersistentStore: true, reason: $"{source}_confirmed_unauth(http={confirmStatus},code={code})");
            done?.Invoke(true);
        }

        public void Logout()
        {
            ClearAuthState(clearPersistentStore: true, reason: "user_logout");
        }

        bool ClearAuthState(bool clearPersistentStore, string reason = "unspecified")
        {
            authOpGeneration++;
            if (clearPersistentStore || LoggedIn)
                Debug.LogWarning($"[BiliAuth] clear_auth persist={clearPersistentStore} reason={reason}");

            // Keep visitor buvid3/buvid4/b_nut identity; remove all auth cookies.
            cookies.RemoveAll(c => c == null || !IsVisitorCookieName(c.name));
            UnityWebRequest.ClearCookieCache();
            bool persistCleared = true;
            if (clearPersistentStore)
            {
                // Always purge the persisted auth vault FIRST (removing the preference does not require Keystore
                // encryption/decryption), so transient keystore errors during logout can never leave old SESSDATA
                // behind to resurrect the account on next launch. Visitor cookies are re-saved best-effort afterwards.
                persistCleared = ClearPersistedCookies();
                if (persistCleared)
                {
                    persistedCookieStoreUncertain = false;
                    persistedClearPending = false;
                    if (cookies.Count > 0)
                        SavePersistedCookies();
                }
                else
                {
                    persistedClearPending = true;
                    Debug.LogWarning($"[BiliAuth] clear_persist_failed reason={reason}");
                }
                LastPersistClearSucceeded = persistCleared;
            }

            LoggedIn = false;
            IsVip = false;
            Mid = 0;
            UserName = "";
            SessionVerified = true;
            AuthVersion++;
            lastNavJson = null;
            lastNavAuthVersion = -1;
            lastNavResultJson = null;
            lastNavResultAuthVersion = -1;
            favoriteFolders.Clear();
            favFoldersLoaded = false;
            favFoldersAuthVersion = -1;
            viewCache.Clear();
            dashCache.Clear();
            regionRankCache.Clear();
            recommendRecentAids.Clear();
            recommendFreshIdx = 0;
            regionFeedDisplayId = 0;
            ResetAppRecommendBackoff();
            AuthChanged?.Invoke();
            return persistCleared;
        }

        public IEnumerator StartQrLogin(Action<BilibiliQrStartResult> done)
        {
            int opGen = ++authOpGeneration;
            var res = new BilibiliQrStartResult();

            // Prefer Bilibili TV/HD QR login so one scan yields BOTH App access_key (mobile recommendation feed)
            // and full Web cookies; automatically fall back to Web QR if the TV endpoint is unavailable.
            string tvUrl = PassportOrigin + "/x/passport-tv-login/qrcode/auth_code";
            string tvForm = BilibiliAppFeedRules.SignAppParams(
                BilibiliAppFeedRules.BuildTvQrAuthCodeParams(),
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                out _);
            JObject tvJson = null;
            long tvHttpCode = 0;
            yield return SendRawFormPost(
                tvUrl,
                tvForm,
                (j, c, _, __) => { tvJson = j; tvHttpCode = c; },
                timeoutSec: 8,
                sendCookies: false,
                sendOrigin: false,
                trackAsInteractiveAuth: true,
                refererOverride: "",
                userAgentOverride: BilibiliAppFeedRules.AppUserAgent);

            if (opGen != authOpGeneration)
            {
                res.Ok = false;
                res.Error = "登录已取消";
                done?.Invoke(res);
                yield break;
            }

            if (tvJson != null && TryReadInt(tvJson["code"], out int tvApiCode) && tvApiCode == 0)
            {
                var tvData = tvJson["data"] as JObject;
                string authCode = TryReadString(tvData?["auth_code"]).Trim();
                string scanUrl = TryReadString(tvData?["url"]).Trim();
                if (!string.IsNullOrEmpty(authCode) && !string.IsNullOrEmpty(scanUrl))
                {
                    res.Ok = true;
                    res.QrCodeKey = BilibiliAppFeedRules.FormatTvQrKey(authCode);
                    res.Url = scanUrl;
                    done?.Invoke(res);
                    yield break;
                }
            }

            string url = PassportOrigin + "/x/passport-login/web/qrcode/generate";
            JObject json = null;
            long code = 0;
            yield return SendJsonGet(url, (j, c, _, __) => { json = j; code = c; }, timeoutSec: 8, trackAsInteractiveAuth: true);

            if (opGen != authOpGeneration)
            {
                res.Ok = false;
                res.Error = "登录已取消";
                done?.Invoke(res);
                yield break;
            }

            var data = json?["data"] as JObject;
            string qrKey = (string)data?["qrcode_key"] ?? "";
            string qrUrl = (string)data?["url"] ?? "";
            if (!string.IsNullOrEmpty(qrKey) && !string.IsNullOrEmpty(qrUrl))
            {
                res.Ok = true;
                res.QrCodeKey = qrKey;
                res.Url = qrUrl;
            }
            else
            {
                res.Ok = false;
                string msg = (string)json?["message"] ?? (string)tvJson?["message"] ?? "";
                long errCode = code != 0 ? code : tvHttpCode;
                res.Error = !string.IsNullOrEmpty(msg) ? msg : (errCode == 0 ? "无法连接 B站登录服务，请检查网络" : $"登录码获取失败 (HTTP {errCode})");
            }
            done?.Invoke(res);
        }

        public IEnumerator PollQrLogin(string qrcodeKey, Action<BilibiliQrPollResult> done)
        {
            int opGen = ++authOpGeneration;
            var res = new BilibiliQrPollResult();
            if (string.IsNullOrWhiteSpace(qrcodeKey))
            {
                res.Status = "expired";
                res.Message = "登录码已失效，请重新获取";
                done?.Invoke(res);
                yield break;
            }

            if (BilibiliAppFeedRules.IsTvQrKey(qrcodeKey, out string authCode))
            {
                yield return PollTvQrLogin(authCode, opGen, res);
                done?.Invoke(res);
                yield break;
            }

            string pollUrl = PassportOrigin + "/x/passport-login/web/qrcode/poll?qrcode_key=" + Uri.EscapeDataString(qrcodeKey);
            JObject json = null;
            long httpCode = 0;
            List<string> setCookies = null;
            yield return SendJsonGet(pollUrl, (j, c, sc, _) => { json = j; httpCode = c; setCookies = sc; },
                captureSetCookies: true, timeoutSec: 8, trackAsInteractiveAuth: true);

            if (opGen != authOpGeneration)
            {
                res.Status = "cancelled";
                res.Message = "登录已取消";
                done?.Invoke(res);
                yield break;
            }

            if (json == null)
            {
                res.Status = "error";
                res.Message = httpCode == 0 ? "网络连接异常，请稍候" : $"状态查询失败 (HTTP {httpCode})";
                done?.Invoke(res);
                yield break;
            }

            var data = json["data"] as JObject;
            int qrCode = TryReadInt(data?["code"], out int parsedQrCode) ? parsedQrCode : -1;
            string msg = (string)data?["message"] ?? "";

            if (qrCode == 86101)
            {
                res.Status = "waiting";
                res.Message = string.IsNullOrEmpty(msg) ? "请用哔哩哔哩手机客户端扫码" : msg;
                done?.Invoke(res);
                yield break;
            }
            if (qrCode == 86090)
            {
                res.Status = "scanned";
                res.Message = string.IsNullOrEmpty(msg) ? "已扫码，请在手机上确认" : msg;
                done?.Invoke(res);
                yield break;
            }
            if (qrCode == 86038)
            {
                res.Status = "expired";
                res.Message = string.IsNullOrEmpty(msg) ? "登录码已过期，请重新获取" : msg;
                done?.Invoke(res);
                yield break;
            }
            if (qrCode != 0)
            {
                res.Status = "waiting";
                res.Message = string.IsNullOrEmpty(msg) ? $"等待确认 ({qrCode})" : msg;
                done?.Invoke(res);
                yield break;
            }

            // Confirmed (code == 0): capture ALL Set-Cookie headers + fallback query params on confirmation url.
            var candidateJar = new List<BilibiliCookieEntry>();
            // Carry over existing visitor buvid3/buvid4/b_nut identity.
            foreach (var existing in cookies)
            {
                if (existing != null && IsVisitorCookieName(existing.name))
                    UpsertCookie(candidateJar, existing);
            }

            if (setCookies != null)
            {
                for (int i = 0; i < setCookies.Count; i++)
                {
                    var parsed = ParseSetCookie(setCookies[i], ".bilibili.com");
                    if (parsed != null) UpsertCookie(candidateJar, parsed);
                }
            }

            // Fallback: extract auth cookies from confirmation redirect url query parameters if missing.
            string confirmUrl = (string)data?["url"] ?? "";
            if (!string.IsNullOrEmpty(confirmUrl) && Uri.TryCreate(confirmUrl, UriKind.Absolute, out var confirmUri))
            {
                var qParams = ParseQueryString(confirmUri.Query, plusAsSpace: false);
                long fallbackExp = 0;
                if (qParams.TryGetValue("Expires", out string expStr) &&
                    long.TryParse(expStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out long expVal) && expVal > 0)
                {
                    fallbackExp = expVal < 1_000_000_000L
                        ? DateTimeOffset.UtcNow.ToUnixTimeSeconds() + expVal
                        : expVal;
                }
                string[] knownAuthCookies = { "SESSDATA", "bili_jct", "DedeUserID", "DedeUserID__ckMd5", "sid" };
                for (int i = 0; i < knownAuthCookies.Length; i++)
                {
                    string ck = knownAuthCookies[i];
                    if (string.IsNullOrEmpty(GetCookieValue(candidateJar, ck)) &&
                        qParams.TryGetValue(ck, out string val) && !string.IsNullOrEmpty(val))
                    {
                        if (ck.Equals("SESSDATA", StringComparison.OrdinalIgnoreCase) && val.IndexOf(',') >= 0)
                            val = val.Replace(",", "%2C");
                        UpsertCookie(candidateJar, new BilibiliCookieEntry
                        {
                            name = ck,
                            value = val,
                            domain = ".bilibili.com",
                            path = "/",
                            secure = true,
                            expiresAtEpochSec = fallbackExp
                        });
                    }
                }
            }

            if (!HasAuthCookie(candidateJar))
            {
                res.Status = "failed";
                res.Message = "未收到有效登录凭据，请重试";
                done?.Invoke(res);
                yield break;
            }

            yield return VerifyAndCommitCandidateJar(candidateJar, res, "登录态校验未通过，请重试", opGen);
            done?.Invoke(res);
        }

        IEnumerator PollTvQrLogin(string authCode, int opGen, BilibiliQrPollResult res)
        {
            string pollUrl = PassportOrigin + "/x/passport-tv-login/qrcode/poll";
            string pollForm = BilibiliAppFeedRules.SignAppParams(
                BilibiliAppFeedRules.BuildTvQrPollParams(authCode),
                DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                out _);
            JObject json = null;
            long httpCode = 0;
            List<string> setCookies = null;
            yield return SendRawFormPost(
                pollUrl,
                pollForm,
                (j, c, sc, _) => { json = j; httpCode = c; setCookies = sc; },
                timeoutSec: 8,
                sendCookies: false,
                sendOrigin: false,
                captureSetCookies: true,
                trackAsInteractiveAuth: true,
                refererOverride: "",
                userAgentOverride: BilibiliAppFeedRules.AppUserAgent);

            if (opGen != authOpGeneration)
            {
                res.Status = "cancelled";
                res.Message = "登录已取消";
                yield break;
            }

            if (json == null)
            {
                res.Status = "error";
                res.Message = httpCode == 0 ? "网络连接异常，请稍候" : $"状态查询失败 (HTTP {httpCode})";
                yield break;
            }

            int apiCode = TryReadInt(json["code"], out int parsedCode) ? parsedCode : -1;
            string msg = TryReadString(json["message"]);
            string kind = BilibiliAppFeedRules.ClassifyTvQrPollCode(apiCode);
            if (kind == "waiting")
            {
                res.Status = "waiting";
                res.Message = "请用哔哩哔哩手机客户端扫码";
                yield break;
            }
            if (kind == "scanned")
            {
                res.Status = "scanned";
                res.Message = "已扫码，请在手机上确认";
                yield break;
            }
            if (kind == "expired")
            {
                res.Status = "expired";
                res.Message = "登录码已过期，请重新获取";
                yield break;
            }
            if (kind != "confirmed")
            {
                res.Status = "waiting";
                res.Message = string.IsNullOrEmpty(msg) ? $"等待确认 ({apiCode})" : msg;
                yield break;
            }

            var data = json["data"] as JObject;
            var candidateJar = new List<BilibiliCookieEntry>();
            foreach (var existing in cookies)
            {
                if (existing != null && IsVisitorCookieName(existing.name))
                    UpsertCookie(candidateJar, existing);
            }

            long nowSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long defaultExp = nowSec + 180L * 86400L;
            var cookieList = (data?["cookie_info"] as JObject)?["cookies"] as JArray;
            if (cookieList != null)
            {
                for (int i = 0; i < cookieList.Count; i++)
                {
                    if (cookieList[i] is not JObject item) continue;
                    string ckName = TryReadString(item["name"]).Trim();
                    string ckVal = TryReadString(item["value"]).Trim();
                    if (string.IsNullOrEmpty(ckName) || string.IsNullOrEmpty(ckVal)) continue;
                    if (BilibiliAppFeedRules.IsInternalTokenCookie(ckName, ".bilibili.com")) continue;
                    if (ckName.Equals("SESSDATA", StringComparison.OrdinalIgnoreCase) && ckVal.IndexOf(',') >= 0)
                        ckVal = ckVal.Replace(",", "%2C");
                    long exp = TryReadLong(item["expires"], out long parsedExp) && parsedExp > nowSec ? parsedExp : defaultExp;
                    bool isSec = (TryReadInt(item["secure"], out int secInt) && secInt != 0) ||
                                 (TryReadBool(item["secure"], out bool secBool) && secBool);
                    UpsertCookie(candidateJar, new BilibiliCookieEntry
                    {
                        name = ckName,
                        value = ckVal,
                        domain = ".bilibili.com",
                        path = "/",
                        secure = isSec,
                        expiresAtEpochSec = exp
                    });
                }
            }

            if (setCookies != null)
            {
                for (int i = 0; i < setCookies.Count; i++)
                {
                    var parsed = ParseSetCookie(setCookies[i], ".bilibili.com");
                    if (parsed != null && !BilibiliAppFeedRules.IsInternalTokenCookie(parsed.name, parsed.domain) &&
                        string.IsNullOrEmpty(GetCookieValue(candidateJar, parsed.name)))
                        UpsertCookie(candidateJar, parsed);
                }
            }

            var tokenInfo = data?["token_info"] as JObject;
            string accessToken = TryReadString(data?["access_token"]).Trim();
            if (string.IsNullOrEmpty(accessToken))
                accessToken = TryReadString(tokenInfo?["access_token"]).Trim();
            string refreshToken = TryReadString(data?["refresh_token"]).Trim();
            if (string.IsNullOrEmpty(refreshToken))
                refreshToken = TryReadString(tokenInfo?["refresh_token"]).Trim();
            long expiresIn = TryReadLong(data?["expires_in"], out long topExp) && topExp > 0L
                ? topExp
                : (TryReadLong(tokenInfo?["expires_in"], out long nestedExp) && nestedExp > 0L ? nestedExp : 180L * 86400L);
            long tokenExp = nowSec + expiresIn;
            if (!string.IsNullOrEmpty(accessToken))
                UpsertInternalToken(candidateJar, BilibiliAppFeedRules.InternalAccessKeyName, accessToken, tokenExp);
            if (!string.IsNullOrEmpty(refreshToken))
                UpsertInternalToken(candidateJar, BilibiliAppFeedRules.InternalRefreshTokenName, refreshToken, tokenExp);

            if (!HasAuthCookie(candidateJar))
            {
                res.Status = "failed";
                res.Message = "未收到有效登录凭据，请重试";
                yield break;
            }

            yield return VerifyAndCommitCandidateJar(candidateJar, res, "登录态校验未通过，请重试", opGen);
        }

        /// <summary>
        /// Builds a semicolon-delimited visitor cookie header (buvid3/buvid4/b_nut) to pre-seed
        /// the offscreen login WebView so Bilibili's passport risk checks see a consistent device session.
        /// </summary>
        public string GetVisitorCookieSeedHeader()
        {
            PruneExpiredCookies(cookies);
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < cookies.Count; i++)
            {
                var c = cookies[i];
                if (c == null || !IsVisitorCookieName(c.name) || string.IsNullOrEmpty(c.value)) continue;
                if (sb.Length > 0) sb.Append("; ");
                sb.Append(c.name).Append('=').Append(c.value);
            }
            return sb.ToString();
        }

        /// <summary>
        /// Validates and commits a semicolon-delimited Cookie header captured from the in-headset
        /// Bilibili WebView login flow, encrypting verified cookies into Android Keystore.
        /// </summary>
        public IEnumerator CompleteCookieHeaderLogin(string rawCookieHeader, Action<BilibiliQrPollResult> done) =>
            CompleteCookieHeaderLogin(rawCookieHeader, "", done);

        /// <summary>
        /// Validates and commits a semicolon-delimited Cookie header plus an optional App access_key
        /// (from desktop TV QR sync), encrypting verified credentials atomically into Android Keystore.
        /// </summary>
        public IEnumerator CompleteCookieHeaderLogin(string rawCookieHeader, string accessKey, Action<BilibiliQrPollResult> done)
        {
            int opGen = ++authOpGeneration;
            var res = new BilibiliQrPollResult();
            if (string.IsNullOrWhiteSpace(rawCookieHeader))
            {
                res.Status = "failed";
                res.Message = "未收到有效登录凭据";
                done?.Invoke(res);
                yield break;
            }

            var candidateJar = new List<BilibiliCookieEntry>();
            foreach (var existing in cookies)
            {
                if (existing != null && IsVisitorCookieName(existing.name))
                    UpsertCookie(candidateJar, existing);
            }

            long defaultExp = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 180L * 86400L;
            string[] pairs = rawCookieHeader.Split(';');
            for (int i = 0; i < pairs.Length; i++)
            {
                string part = pairs[i].Trim();
                int eq = part.IndexOf('=');
                if (eq <= 0) continue;
                string ckName = part.Substring(0, eq).Trim();
                string ckVal = part.Substring(eq + 1).Trim();
                if (string.IsNullOrEmpty(ckName) || string.IsNullOrEmpty(ckVal)) continue;
                if (BilibiliAppFeedRules.IsInternalTokenCookie(ckName, ".bilibili.com")) continue;
                if (ckName.Equals("Domain", StringComparison.OrdinalIgnoreCase) ||
                    ckName.Equals("Path", StringComparison.OrdinalIgnoreCase) ||
                    ckName.Equals("Expires", StringComparison.OrdinalIgnoreCase) ||
                    ckName.Equals("Max-Age", StringComparison.OrdinalIgnoreCase) ||
                    ckName.Equals("SameSite", StringComparison.OrdinalIgnoreCase) ||
                    ckName.Equals("Secure", StringComparison.OrdinalIgnoreCase) ||
                    ckName.Equals("HttpOnly", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (ckName.Equals("SESSDATA", StringComparison.OrdinalIgnoreCase) && ckVal.IndexOf(',') >= 0)
                    ckVal = ckVal.Replace(",", "%2C");
                UpsertCookie(candidateJar, new BilibiliCookieEntry
                {
                    name = ckName,
                    value = ckVal,
                    domain = ".bilibili.com",
                    path = "/",
                    secure = true,
                    expiresAtEpochSec = defaultExp
                });
            }

            string trimmedAccessKey = (accessKey ?? "").Trim();
            if (!string.IsNullOrEmpty(trimmedAccessKey))
                UpsertInternalToken(candidateJar, BilibiliAppFeedRules.InternalAccessKeyName, trimmedAccessKey, defaultExp);

            if (!HasAuthCookie(candidateJar))
            {
                res.Status = "failed";
                res.Message = "未检测到 B站登录 Cookie";
                done?.Invoke(res);
                yield break;
            }

            yield return VerifyAndCommitCandidateJar(candidateJar, res, "登录态校验未通过，请重新登录", opGen);
            done?.Invoke(res);
        }

        IEnumerator VerifyAndCommitCandidateJar(List<BilibiliCookieEntry> candidateJar, BilibiliQrPollResult res, string failMessage, int expectedAuthOpGen)
        {
            JObject navJson = null;
            long navStatus = 0;
            yield return SendJsonGet(ApiOrigin + "/x/web-interface/nav", (j, c, _, __) => { navJson = j; navStatus = c; },
                cookieJarOverride: candidateJar, timeoutSec: 8, trackAsInteractiveAuth: true);

            if (expectedAuthOpGen != authOpGeneration)
            {
                res.Status = "cancelled";
                res.Message = "登录已取消";
                yield break;
            }

            UpdateWbiKeysFromNavData(navJson?["data"] as JObject);
            if (!TryParseVerifiedNav(navJson, navStatus, out var navData, out long verifiedMid))
            {
                res.Status = "failed";
                res.Message = failMessage;
                yield break;
            }

            string verifiedName = ((string)navData["uname"] ?? "").Trim();
            if (string.IsNullOrEmpty(verifiedName)) verifiedName = "UID " + verifiedMid;
            bool verifiedVip = ParseIsVip(navData);

            // Always align DedeUserID with the nav-verified Mid so missing or stale mismatched UIDs
            // from imported/synced cookies can never cause cold-start Mid==0 or cross-account favorites.
            string verifiedMidStr = verifiedMid.ToString(CultureInfo.InvariantCulture);
            string existingUid = GetCookieValue(candidateJar, "DedeUserID");
            if (!string.Equals(existingUid, verifiedMidStr, StringComparison.Ordinal))
            {
                if (!string.IsNullOrEmpty(existingUid))
                {
                    candidateJar.RemoveAll(c => c != null &&
                        (string.Equals(c.name, "DedeUserID__ckMd5", StringComparison.OrdinalIgnoreCase) ||
                         BilibiliAppFeedRules.IsInternalTokenCookie(c.name, c.domain)));
                }
                UpsertCookie(candidateJar, new BilibiliCookieEntry
                {
                    name = "DedeUserID",
                    value = verifiedMidStr,
                    domain = ".bilibili.com",
                    path = "/",
                    secure = true,
                    expiresAtEpochSec = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 180L * 86400L
                });
            }

            res.Verified = true;
            if (!SavePersistedCookies(candidateJar))
            {
                Debug.LogWarning($"[BiliAuth] commit_login_save_failed entries={candidateJar.Count}");
                res.Status = "failed";
                res.Message = "B站登录态加密保存失败";
                yield break;
            }
            authOpGeneration++;
            Debug.Log($"[BiliAuth] commit_login_ok entries={candidateJar.Count} vip={verifiedVip}");
            UnityWebRequest.ClearCookieCache();
            cookies.Clear();
            cookies.AddRange(candidateJar);

            LoggedIn = true;
            IsVip = verifiedVip;
            Mid = verifiedMid;
            UserName = verifiedName;
            SessionVerified = true;
            AuthVersion++;
            navVerifiedEpoch++;
            CacheVerifiedNav(navJson, navStatus);
            favoriteFolders.Clear();
            favFoldersLoaded = false;
            favFoldersAuthVersion = -1;
            viewCache.Clear();
            dashCache.Clear();
            regionRankCache.Clear();
            recommendRecentAids.Clear();
            recommendFreshIdx = 0;
            regionFeedDisplayId = 0;
            ResetAppRecommendBackoff();
            AuthChanged?.Invoke();

            res.Status = "confirmed";
            res.LoggedIn = true;
            res.Mid = verifiedMid;
            res.UserName = verifiedName;
            res.Message = "B站登录成功：" + verifiedName;
        }

        public IEnumerator ReportPlaybackHeartbeat(long aid, long cid, long playedSeconds, long epId = 0, long seasonId = 0)
        {
            if (!LoggedIn || cid <= 0 || (aid <= 0 && epId <= 0)) yield break;
            string csrf = GetCookieValue(cookies, "bili_jct");
            if (string.IsNullOrEmpty(csrf)) yield break;

            var form = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["cid"] = cid.ToString(CultureInfo.InvariantCulture),
                ["played_time"] = Math.Max(0L, playedSeconds).ToString(CultureInfo.InvariantCulture),
                ["csrf"] = csrf
            };
            if (aid > 0)
                form["aid"] = aid.ToString(CultureInfo.InvariantCulture);
            if (epId > 0)
            {
                form["epid"] = epId.ToString(CultureInfo.InvariantCulture);
                if (seasonId > 0)
                    form["sid"] = seasonId.ToString(CultureInfo.InvariantCulture);
                form["type"] = "4";
                form["sub_type"] = "1";
            }

            yield return SendFormPost(ApiOrigin + "/x/click-interface/web/heartbeat", form, null, timeoutSec: 8);
        }
    }
}
