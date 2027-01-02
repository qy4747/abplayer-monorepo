using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

namespace ABPlayer
{
    /// <summary>
    /// Non-blocking real-time translator for PICO Space Pro offline ASR cues.
    /// Supports FreeWeb (no PC server required) and CustomApi (OpenAI-compatible / LibreTranslate),
    /// origin-bound API key storage (cleared on origin switch, HTTPS enforced off-LAN),
    /// strict bounded concurrency, short timeouts, response-size cap, config-version fencing,
    /// and circuit-breaker degradation to original-only subtitles.
    /// </summary>
    public sealed class OfflineAsrTranslator
    {
        const string ModePrefsKey = "ABPlayer.OfflineAsr.TranslateMode";
        const string TargetLangPrefsKey = "ABPlayer.OfflineAsr.TranslateTargetLang";
        const string CustomEndpointPrefsKey = "ABPlayer.OfflineAsr.TranslateCustomUrl";
        const string CustomModelPrefsKey = "ABPlayer.OfflineAsr.TranslateCustomModel";
        const string KeyFileName = ".translator_secret.dat";
        const int MaxMemoEntries = 512;
        const ulong MaxResponseBytes = 64 * 1024;

        sealed class PendingItem
        {
            public int Generation;
            public int SeekEpoch;
            public int ConfigVersion;
            public string CueId;
            public string SourceText;
            public string SourceLanguage;
            public string TargetLanguage;
            public string MemoKey;
        }

        sealed class BoundedDownloadHandler : DownloadHandlerScript
        {
            readonly int maxBytes;
            readonly MemoryStream buffer = new MemoryStream(1024);

            public bool Overflowed { get; private set; }

            public BoundedDownloadHandler(int maxBytes) : base(new byte[8192])
            {
                this.maxBytes = Math.Max(1024, maxBytes);
            }

            protected override bool ReceiveData(byte[] data, int dataLength)
            {
                if (data == null || dataLength <= 0) return true;
                if (buffer.Length + dataLength > maxBytes)
                {
                    Overflowed = true;
                    return false;
                }
                buffer.Write(data, 0, dataLength);
                return true;
            }

            public byte[] GetBoundedBytes() => Overflowed ? null : buffer.ToArray();
        }

        sealed class InFlightItem
        {
            public PendingItem Item;
            public UnityWebRequest Request;
            public BoundedDownloadHandler Handler;
            public UnityWebRequestAsyncOperation Operation;
            public OfflineAsrTranslationMode Mode;
            public bool UsedFallback;
            public double DeadlineRealtimeSec;
        }

        readonly Queue<PendingItem> pending = new Queue<PendingItem>();
        readonly List<InFlightItem> inFlight = new List<InFlightItem>(OfflineAsrRules.MaxInFlightTranslations);
        readonly Dictionary<string, string> memo = new Dictionary<string, string>(StringComparer.Ordinal);
        readonly Queue<string> memoOrder = new Queue<string>();
        readonly OfflineAsrTranslationCircuitBreaker circuitBreaker = new OfflineAsrTranslationCircuitBreaker();

        OfflineAsrTranslationConfig config = new OfflineAsrTranslationConfig();
        string customApiKeyOrigin = "";
        int configVersion = 1;
        string lastDegradeNotice = "";

        public OfflineAsrTranslationConfig Config => config;
        public int ConfigVersion => configVersion;
        public string LastDegradeNotice => lastDegradeNotice;
        public bool IsCircuitOpen => !circuitBreaker.CanAttempt(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        public int InFlightCount => inFlight.Count;
        public int PendingCount => pending.Count;

        // (generation, seekEpoch, configVersion, cueId, translatedText, targetLanguage)
        public event Action<int, int, int, string, string, string> CueTranslated;
        public event Action ConfigChanged;
        public event Action DegradeNoticeChanged;

        void SetDegradeNotice(string notice, string diagnostic = null)
        {
            string safe = notice ?? "";
            bool changed = !string.Equals(lastDegradeNotice, safe, StringComparison.Ordinal);
            lastDegradeNotice = safe;
            if (!string.IsNullOrEmpty(diagnostic))
                Debug.LogWarning("[OfflineAsr] " + diagnostic);
            if (changed)
                DegradeNoticeChanged?.Invoke();
        }

        public OfflineAsrTranslator()
        {
            LoadPreferences();
        }

        static bool CanPersist()
        {
            try
            {
                var net = PlayerApp.GetNetworkManager();
                return net == null || net.Connections == null || !net.Connections.IsPreview;
            }
            catch
            {
                return false;
            }
        }

        static string ResolveKeyFilePath()
        {
            try
            {
                string root = Application.persistentDataPath;
                if (!string.IsNullOrEmpty(root))
                    return Path.Combine(root, "offline_asr", KeyFileName);
            }
            catch { }
            return "";
        }

        void LoadPreferences()
        {
            if (!CanPersist()) return;
            try
            {
                int rawMode = PlayerPrefs.GetInt(ModePrefsKey, (int)OfflineAsrTranslationMode.Off);
                config.Mode = Enum.IsDefined(typeof(OfflineAsrTranslationMode), rawMode)
                    ? (OfflineAsrTranslationMode)rawMode
                    : OfflineAsrTranslationMode.Off;
                config.TargetLanguage = PlayerPrefs.GetString(TargetLangPrefsKey, "zh-Hans");
                if (string.IsNullOrWhiteSpace(config.TargetLanguage)) config.TargetLanguage = "zh-Hans";
                config.CustomEndpointUrl = PlayerPrefs.GetString(CustomEndpointPrefsKey, "");
                config.CustomModel = PlayerPrefs.GetString(CustomModelPrefsKey, "gpt-4o-mini");
                if (string.IsNullOrWhiteSpace(config.CustomModel)) config.CustomModel = "gpt-4o-mini";
                LoadOriginBoundKey();
            }
            catch { }
        }

        void LoadOriginBoundKey()
        {
            config.CustomApiKey = "";
            customApiKeyOrigin = "";
            if (!OfflineAsrRules.TryExtractHttpOrigin(config.CustomEndpointUrl, out string curOrigin))
                return;

#if UNITY_ANDROID && !UNITY_EDITOR
            try
            {
                using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                using var cls = new AndroidJavaClass("com.abplayer.xr.NativeAsrJni");
                string loaded = cls.CallStatic<string>("loadTranslatorSecret", activity, curOrigin);
                if (!string.IsNullOrEmpty(loaded))
                {
                    customApiKeyOrigin = curOrigin;
                    config.CustomApiKey = loaded;
                }
            }
            catch { }

            // One-time migration: move any legacy plaintext key out of external persistentDataPath into Android KeyStore.
            // Only delete the legacy file once KeyStore already holds a key or the new encrypted write succeeds!
            string legacyPath = ResolveKeyFilePath();
            if (!string.IsNullOrEmpty(legacyPath) && File.Exists(legacyPath))
            {
                try
                {
                    bool safeToDeleteLegacy = !string.IsNullOrEmpty(config.CustomApiKey);
                    if (!safeToDeleteLegacy)
                    {
                        string[] lines = File.ReadAllLines(legacyPath, Encoding.UTF8);
                        if (lines.Length >= 2)
                        {
                            string savedOrigin = (lines[0] ?? "").Trim();
                            string savedKey = (lines[1] ?? "").Trim();
                            if (string.Equals(savedOrigin, curOrigin, StringComparison.OrdinalIgnoreCase) && savedKey.Length > 0)
                            {
                                customApiKeyOrigin = savedOrigin;
                                config.CustomApiKey = savedKey;
                                safeToDeleteLegacy = SaveOriginBoundKey();
                            }
                        }
                    }
                    if (safeToDeleteLegacy && File.Exists(legacyPath))
                        File.Delete(legacyPath);
                }
                catch { }
            }
#else
            string path = ResolveKeyFilePath();
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            try
            {
                string[] lines = File.ReadAllLines(path, Encoding.UTF8);
                if (lines.Length >= 2)
                {
                    string savedOrigin = (lines[0] ?? "").Trim();
                    string savedKey = (lines[1] ?? "").Trim();
                    if (string.Equals(savedOrigin, curOrigin, StringComparison.OrdinalIgnoreCase) &&
                        savedKey.Length > 0)
                    {
                        customApiKeyOrigin = savedOrigin;
                        config.CustomApiKey = savedKey;
                    }
                }
            }
            catch { }
#endif
        }

        bool SaveOriginBoundKey()
        {
            if (!CanPersist()) return true;
#if UNITY_ANDROID && !UNITY_EDITOR
            bool persisted = false;
            try
            {
                using var unityPlayer = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
                using var activity = unityPlayer.GetStatic<AndroidJavaObject>("currentActivity");
                using var cls = new AndroidJavaClass("com.abplayer.xr.NativeAsrJni");
                if (string.IsNullOrEmpty(config.CustomApiKey) || string.IsNullOrEmpty(customApiKeyOrigin))
                    persisted = cls.CallStatic<bool>("clearTranslatorSecret", activity);
                else
                    persisted = cls.CallStatic<bool>("saveTranslatorSecret", activity, customApiKeyOrigin, config.CustomApiKey);
            }
            catch { persisted = false; }
            if (persisted)
            {
                // Remove legacy plaintext file only after encrypted KeyStore persistence succeeds.
                try
                {
                    string legacyPath = ResolveKeyFilePath();
                    if (!string.IsNullOrEmpty(legacyPath) && File.Exists(legacyPath))
                        File.Delete(legacyPath);
                }
                catch { }
            }
            return persisted;
#else
            string path = ResolveKeyFilePath();
            if (string.IsNullOrEmpty(path)) return false;
            try
            {
                if (string.IsNullOrEmpty(config.CustomApiKey) || string.IsNullOrEmpty(customApiKeyOrigin))
                {
                    if (File.Exists(path)) File.Delete(path);
                    return true;
                }
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, customApiKeyOrigin + "\n" + config.CustomApiKey, Encoding.UTF8);
                if (File.Exists(path))
                {
                    try { File.Replace(tmp, path, null); }
                    catch { File.Delete(path); File.Move(tmp, path); }
                }
                else
                {
                    File.Move(tmp, path);
                }
                return true;
            }
            catch { return false; }
#endif
        }

        void SavePreferences()
        {
            if (!CanPersist()) return;
            try
            {
                PlayerPrefs.SetInt(ModePrefsKey, (int)config.Mode);
                PlayerPrefs.SetString(TargetLangPrefsKey, config.TargetLanguage ?? "zh-Hans");
                PlayerPrefs.SetString(CustomEndpointPrefsKey, config.CustomEndpointUrl ?? "");
                PlayerPrefs.SetString(CustomModelPrefsKey, config.CustomModel ?? "gpt-4o-mini");
                PlayerPrefs.Save();
            }
            catch { }
        }

        public void SetMode(OfflineAsrTranslationMode mode)
        {
            if (config.Mode == mode) return;
            config.Mode = mode;
            configVersion++;
            lastDegradeNotice = "";
            circuitBreaker.Reset();
            CancelAll();
            SavePreferences();
            ConfigChanged?.Invoke();
        }

        public void CycleMode()
        {
            var next = config.Mode switch
            {
                OfflineAsrTranslationMode.Off => OfflineAsrTranslationMode.FreeWeb,
                OfflineAsrTranslationMode.FreeWeb => OfflineAsrTranslationMode.CustomApi,
                _ => OfflineAsrTranslationMode.Off
            };
            SetMode(next);
        }

        public void SetTargetLanguage(string targetLang)
        {
            string norm = string.IsNullOrWhiteSpace(targetLang) ? "zh-Hans" : targetLang.Trim();
            if (string.Equals(config.TargetLanguage, norm, StringComparison.OrdinalIgnoreCase)) return;
            config.TargetLanguage = norm;
            configVersion++;
            lastDegradeNotice = "";
            circuitBreaker.Reset();
            CancelAll();
            SavePreferences();
            ConfigChanged?.Invoke();
        }

        public bool SetCustomEndpoint(string endpointUrl, out string error)
        {
            if (!OfflineAsrRules.ValidateCustomEndpointUrl(endpointUrl, out string normalized, out error))
                return false;

            string prevOrigin = "";
            OfflineAsrRules.TryExtractHttpOrigin(config.CustomEndpointUrl, out prevOrigin);
            OfflineAsrRules.TryExtractHttpOrigin(normalized, out string nextOrigin);

            // Origin change MUST clear any previously stored API key so credentials never cross origins (P1-12).
            if (!string.Equals(prevOrigin, nextOrigin, StringComparison.OrdinalIgnoreCase))
            {
                config.CustomApiKey = "";
                customApiKeyOrigin = "";
                SaveOriginBoundKey();
            }

            config.CustomEndpointUrl = normalized;
            configVersion++;
            lastDegradeNotice = "";
            circuitBreaker.Reset();
            CancelAll();
            SavePreferences();
            ConfigChanged?.Invoke();
            return true;
        }

        public bool SetCustomApiKey(string apiKey, out string error)
        {
            error = "";
            string trimmed = (apiKey ?? "").Trim();
            if (trimmed.Length == 0)
            {
                string prevClearKey = config.CustomApiKey;
                string prevClearOrigin = customApiKeyOrigin;
                config.CustomApiKey = "";
                customApiKeyOrigin = "";
                if (!SaveOriginBoundKey())
                {
                    config.CustomApiKey = prevClearKey;
                    customApiKeyOrigin = prevClearOrigin;
                    error = "密钥清除失败，请重试";
                    lastDegradeNotice = error;
                    DegradeNoticeChanged?.Invoke();
                    return false;
                }
                configVersion++;
                SavePreferences();
                ConfigChanged?.Invoke();
                return true;
            }
            if (!OfflineAsrRules.IsApiKeyAllowedForEndpoint(config.CustomEndpointUrl, out error))
            {
                lastDegradeNotice = error;
                return false;
            }
            string prevKey = config.CustomApiKey;
            string prevOrigin = customApiKeyOrigin;
            OfflineAsrRules.TryExtractHttpOrigin(config.CustomEndpointUrl, out customApiKeyOrigin);
            config.CustomApiKey = trimmed;
            if (!SaveOriginBoundKey())
            {
                config.CustomApiKey = prevKey;
                customApiKeyOrigin = prevOrigin;
                error = "密钥安全存储失败，请重试";
                lastDegradeNotice = error;
                DegradeNoticeChanged?.Invoke();
                return false;
            }
            configVersion++;
            lastDegradeNotice = "";
            circuitBreaker.Reset();
            SavePreferences();
            ConfigChanged?.Invoke();
            return true;
        }

        public void SetCustomModel(string model)
        {
            config.CustomModel = string.IsNullOrWhiteSpace(model) ? "gpt-4o-mini" : model.Trim();
            configVersion++;
            SavePreferences();
            ConfigChanged?.Invoke();
        }

        public void Enqueue(int generation, int seekEpoch, string cueId, string sourceText, string sourceLanguage)
        {
            if (config.Mode == OfflineAsrTranslationMode.Off) return;
            if (string.IsNullOrWhiteSpace(cueId) || string.IsNullOrWhiteSpace(sourceText)) return;

            string trimmed = sourceText.Trim();
            string target = string.IsNullOrWhiteSpace(config.TargetLanguage) ? "zh-Hans" : config.TargetLanguage;
            string memoKey = OfflineAsrRules.BuildTranslationMemoKey(trimmed, sourceLanguage, target);
            int curCfgVer = configVersion;

            if (memo.TryGetValue(memoKey, out string cached))
            {
                CueTranslated?.Invoke(generation, seekEpoch, curCfgVer, cueId, cached, target);
                return;
            }

            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (!circuitBreaker.CanAttempt(nowMs))
            {
                lastDegradeNotice = "翻译超时已降级为仅原文";
                return;
            }

            if (config.Mode == OfflineAsrTranslationMode.CustomApi)
            {
                if (!OfflineAsrRules.ValidateCustomEndpointUrl(config.CustomEndpointUrl, out _, out string err))
                {
                    lastDegradeNotice = err;
                    return;
                }
                if (!string.IsNullOrEmpty(config.CustomApiKey) &&
                    !OfflineAsrRules.IsApiKeyAllowedForEndpoint(config.CustomEndpointUrl, out string keyErr))
                {
                    lastDegradeNotice = keyErr;
                    return;
                }
            }

            // Avoid duplicate queued requests for the same cue under the same config version.
            foreach (var p in pending)
            {
                if (p.Generation == generation && p.SeekEpoch == seekEpoch && p.ConfigVersion == curCfgVer &&
                    string.Equals(p.CueId, cueId, StringComparison.Ordinal))
                    return;
            }
            for (int i = 0; i < inFlight.Count; i++)
            {
                var p = inFlight[i].Item;
                if (p.Generation == generation && p.SeekEpoch == seekEpoch && p.ConfigVersion == curCfgVer &&
                    string.Equals(p.CueId, cueId, StringComparison.Ordinal))
                    return;
            }

            while (pending.Count >= OfflineAsrRules.MaxPendingTranslations)
                pending.Dequeue();

            pending.Enqueue(new PendingItem
            {
                Generation = generation,
                SeekEpoch = seekEpoch,
                ConfigVersion = curCfgVer,
                CueId = cueId,
                SourceText = trimmed,
                SourceLanguage = sourceLanguage ?? "auto",
                TargetLanguage = target,
                MemoKey = memoKey
            });
        }

        public void CancelAll()
        {
            pending.Clear();
            for (int i = 0; i < inFlight.Count; i++)
            {
                var req = inFlight[i]?.Request;
                if (req != null)
                {
                    try { req.Abort(); } catch { }
                    try { req.Dispose(); } catch { }
                }
            }
            inFlight.Clear();
        }

        public void Tick(double nowRealtimeSec, int activeGeneration, int activeSeekEpoch)
        {
            long nowUnixMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            int curCfgVer = configVersion;

            for (int i = inFlight.Count - 1; i >= 0; i--)
            {
                var active = inFlight[i];
                bool stale = active.Item.Generation != activeGeneration
                    || active.Item.SeekEpoch != activeSeekEpoch
                    || active.Item.ConfigVersion != curCfgVer
                    || config.Mode == OfflineAsrTranslationMode.Off;
                bool timedOut = !active.Operation.isDone && nowRealtimeSec >= active.DeadlineRealtimeSec;
                bool oversized = (active.Handler != null && active.Handler.Overflowed)
                    || (active.Request != null && active.Request.downloadedBytes > MaxResponseBytes);

                if (stale)
                {
                    AbortAndDispose(active);
                    inFlight.RemoveAt(i);
                    continue;
                }

                if (timedOut || oversized)
                {
                    AbortAndDispose(active);
                    inFlight.RemoveAt(i);
                    if (active.Mode == OfflineAsrTranslationMode.FreeWeb && !active.UsedFallback)
                    {
                        Debug.LogWarning($"[OfflineAsr] Primary FreeWeb translation {(oversized ? "oversized" : "timeout")} (src={active.Item.SourceLanguage}, tgt={active.Item.TargetLanguage}); trying fallback");
                        LaunchRequest(active.Item, nowRealtimeSec, useFreeWebFallback: true);
                        continue;
                    }
                    circuitBreaker.RecordFailure(nowUnixMs);
                    string reason = oversized ? "翻译响应过大，已保留原文" : "翻译超时，已保留原文";
                    SetDegradeNotice(reason, $"Translation degraded ({active.Mode}, fallback={active.UsedFallback}): {(oversized ? "oversized" : "timeout")}");
                    continue;
                }

                if (!active.Operation.isDone) continue;

                bool ok = false;
                string translated = "";
                long httpCode = 0;
                string reqErr = "";
                string bodySnippet = "";
                try
                {
                    httpCode = active.Request.responseCode;
                    reqErr = active.Request.error ?? "";
                    if (active.Request.result == UnityWebRequest.Result.Success &&
                        (active.Handler == null || !active.Handler.Overflowed))
                    {
                        byte[] raw = active.Handler != null ? active.Handler.GetBoundedBytes() : null;
                        if (raw != null && raw.Length > 0 && (ulong)raw.Length <= MaxResponseBytes)
                        {
                            string body = Encoding.UTF8.GetString(raw);
                            ok = active.Mode == OfflineAsrTranslationMode.FreeWeb
                                ? OfflineAsrRules.TryParseFreeWebTranslateResponse(body, out translated)
                                : OfflineAsrRules.TryParseCustomTranslateResponse(body, out translated);
                            if (!ok)
                            {
                                string single = body.Replace('\r', ' ').Replace('\n', ' ').Trim();
                                bodySnippet = single.Length > 140 ? single.Substring(0, 140) : single;
                            }
                        }
                    }
                }
                catch
                {
                    ok = false;
                }
                finally
                {
                    try { active.Request.Dispose(); } catch { }
                    inFlight.RemoveAt(i);
                }

                if (ok && !string.IsNullOrWhiteSpace(translated))
                {
                    circuitBreaker.RecordSuccess();
                    SetDegradeNotice("");
                    RememberMemo(active.Item.MemoKey, translated);
                    CueTranslated?.Invoke(
                        active.Item.Generation,
                        active.Item.SeekEpoch,
                        active.Item.ConfigVersion,
                        active.Item.CueId,
                        translated,
                        active.Item.TargetLanguage);
                }
                else if (active.Mode == OfflineAsrTranslationMode.FreeWeb && !active.UsedFallback)
                {
                    Debug.LogWarning($"[OfflineAsr] Primary FreeWeb translation rejected (http={httpCode}, err={reqErr}, src={active.Item.SourceLanguage}, tgt={active.Item.TargetLanguage}, body={bodySnippet}); trying fallback");
                    LaunchRequest(active.Item, nowRealtimeSec, useFreeWebFallback: true);
                }
                else
                {
                    circuitBreaker.RecordFailure(nowUnixMs);
                    SetDegradeNotice("翻译失败，仅显示原文", $"Translation failed ({active.Mode}, fallback={active.UsedFallback}, http={httpCode}, err={reqErr})");
                }
            }

            if (config.Mode == OfflineAsrTranslationMode.Off)
            {
                pending.Clear();
                return;
            }

            while (inFlight.Count < OfflineAsrRules.MaxInFlightTranslations && pending.Count > 0)
            {
                var next = pending.Dequeue();
                if (next.Generation != activeGeneration || next.SeekEpoch != activeSeekEpoch || next.ConfigVersion != curCfgVer)
                    continue;
                if (memo.TryGetValue(next.MemoKey, out string cached))
                {
                    CueTranslated?.Invoke(next.Generation, next.SeekEpoch, next.ConfigVersion, next.CueId, cached, next.TargetLanguage);
                    continue;
                }
                if (!circuitBreaker.CanAttempt(nowUnixMs))
                {
                    pending.Clear();
                    SetDegradeNotice("翻译超时已降级为仅原文", "Translation circuit breaker open; degraded to original-only subtitles");
                    break;
                }
                LaunchRequest(next, nowRealtimeSec, useFreeWebFallback: false);
            }
        }

        void LaunchRequest(PendingItem item, double nowRealtimeSec, bool useFreeWebFallback)
        {
            int timeoutMs = OfflineAsrRules.ClampTranslationTimeoutMs(config.TimeoutMs);
            if (config.Mode == OfflineAsrTranslationMode.FreeWeb && !useFreeWebFallback && timeoutMs < 6000)
                timeoutMs = 6000;
            int timeoutSec = Math.Max(2, (timeoutMs + 999) / 1000);
            UnityWebRequest req = null;
            BoundedDownloadHandler handler = null;
            OfflineAsrTranslationMode mode = config.Mode;

            try
            {
                if (mode == OfflineAsrTranslationMode.FreeWeb)
                {
                    string url = useFreeWebFallback
                        ? OfflineAsrRules.BuildFreeWebTranslateUrl(item.SourceText, item.SourceLanguage, item.TargetLanguage)
                        : OfflineAsrRules.BuildMyMemoryTranslateUrl(item.SourceText, item.SourceLanguage, item.TargetLanguage);
                    if (string.IsNullOrEmpty(url))
                    {
                        // Source and target languages match; no translation needed.
                        return;
                    }
                    req = new UnityWebRequest(url, UnityWebRequest.kHttpVerbGET);
                    handler = new BoundedDownloadHandler((int)MaxResponseBytes);
                    req.downloadHandler = handler;
                    req.SetRequestHeader("Accept", "application/json");
                }
                else if (mode == OfflineAsrTranslationMode.CustomApi)
                {
                    if (!OfflineAsrRules.ValidateCustomEndpointUrl(config.CustomEndpointUrl, out string normalizedUrl, out string err))
                    {
                        SetDegradeNotice(err, "Invalid custom translation endpoint: " + err);
                        return;
                    }
                    string jsonBody = OfflineAsrRules.BuildCustomTranslateRequestBody(
                        normalizedUrl, item.SourceText, item.SourceLanguage, item.TargetLanguage, config.CustomModel);
                    req = new UnityWebRequest(normalizedUrl, UnityWebRequest.kHttpVerbPOST);
                    req.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(jsonBody));
                    handler = new BoundedDownloadHandler((int)MaxResponseBytes);
                    req.downloadHandler = handler;
                    req.SetRequestHeader("Content-Type", "application/json");
                    req.SetRequestHeader("Accept", "application/json");

                    // Only attach Bearer key when bound to the exact current origin and allowed transport (P1-12).
                    if (!string.IsNullOrWhiteSpace(config.CustomApiKey) &&
                        OfflineAsrRules.TryExtractHttpOrigin(normalizedUrl, out string curOrigin) &&
                        string.Equals(curOrigin, customApiKeyOrigin, StringComparison.OrdinalIgnoreCase) &&
                        OfflineAsrRules.IsApiKeyAllowedForEndpoint(normalizedUrl, out _))
                    {
                        req.SetRequestHeader("Authorization", "Bearer " + config.CustomApiKey.Trim());
                        req.redirectLimit = 0;
                    }
                }
                else
                {
                    return;
                }

                req.timeout = timeoutSec;
                var op = req.SendWebRequest();
                inFlight.Add(new InFlightItem
                {
                    Item = item,
                    Request = req,
                    Handler = handler,
                    Operation = op,
                    Mode = mode,
                    UsedFallback = useFreeWebFallback,
                    DeadlineRealtimeSec = nowRealtimeSec + (timeoutMs / 1000.0)
                });
            }
            catch (Exception ex)
            {
                try { req?.Dispose(); } catch { }
                SetDegradeNotice("翻译请求异常，仅显示原文", "Translation request launch exception: " + ex.Message);
            }
        }

        void RememberMemo(string key, string value)
        {
            if (string.IsNullOrEmpty(key) || string.IsNullOrEmpty(value)) return;
            if (memo.ContainsKey(key))
            {
                memo[key] = value;
                return;
            }
            while (memo.Count >= MaxMemoEntries && memoOrder.Count > 0)
            {
                string old = memoOrder.Dequeue();
                memo.Remove(old);
            }
            memo[key] = value;
            memoOrder.Enqueue(key);
        }

        static void AbortAndDispose(InFlightItem item)
        {
            if (item?.Request == null) return;
            try { item.Request.Abort(); } catch { }
            try { item.Request.Dispose(); } catch { }
        }
    }
}
