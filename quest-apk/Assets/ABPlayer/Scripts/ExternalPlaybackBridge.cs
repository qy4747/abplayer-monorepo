using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace ABPlayer
{
    /// <summary>
    /// Receives Horizon OS / Android external playback launches from AbPlayerActivity
    /// across both cold start (onCreate) and hot singleTask delivery (onNewIntent),
    /// deduplicating by monotonic deliveryId and routing into VideoPlayerManager.
    /// </summary>
    [DefaultExecutionOrder(120)]
    public sealed class ExternalPlaybackBridge : MonoBehaviour
    {
        const string BridgeObjectName = "ABPlayerExternalLaunchBridge";
        const string ActivityClassName = "com.abplayer.xr.AbPlayerActivity";

        public static ExternalPlaybackBridge Instance { get; private set; }

        static ExternalLaunchRequest pendingRequest;
        static int lastHandledDeliveryId;
        static ExternalConfigRequest pendingConfigRequest;
        static int lastHandledConfigDeliveryId;
        bool configSyncInFlight;
        PairingPrompt prompt, feedback;
        float feedbackUntil;

        public sealed class ExternalConfigRequest
        {
            public int DeliveryId;
            public string Url;
            public string Code;
            public bool Invalid;
        }

        public static int LastHandledDeliveryId => lastHandledDeliveryId;

        public static ExternalPlaybackBridge EnsureInstance()
        {
            if (Instance) return Instance;
            var existing = FindFirstObjectByType<ExternalPlaybackBridge>(FindObjectsInactive.Include);
            if (existing)
            {
                Instance = existing;
                return existing;
            }
            var host = new GameObject(BridgeObjectName);
            if (Application.isPlaying) DontDestroyOnLoad(host);
            Instance = host.AddComponent<ExternalPlaybackBridge>();
            return Instance;
        }

        public static bool HasPendingExternalLaunch()
        {
            if (pendingRequest != null && (pendingRequest.DeliveryId <= 0 || pendingRequest.DeliveryId > lastHandledDeliveryId))
                return true;
            if (Application.platform != RuntimePlatform.Android) return false;
            try
            {
                using var cls = new AndroidJavaClass(ActivityClassName);
                return cls.CallStatic<bool>("HasPendingLaunch");
            }
            catch (Exception)
            {
                return false;
            }
        }

        public static bool InjectTestLaunchJson(string json)
        {
            var req = ParseLaunchJson(json);
            return InjectTestLaunch(req);
        }

        public static bool InjectTestLaunch(ExternalLaunchRequest request)
        {
            if (request == null || string.IsNullOrWhiteSpace(request.VideoUrl)) return false;
            if (request.DeliveryId > 0 && request.DeliveryId <= lastHandledDeliveryId) return false;
            pendingRequest = request;
            if (Instance) Instance.TryDispatchPending();
            return true;
        }

        public static void ResetTestState()
        {
            pendingRequest = null;
            lastHandledDeliveryId = 0;
            pendingConfigRequest = null;
            lastHandledConfigDeliveryId = 0;
        }

        void Awake()
        {
            if (Instance && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
            if (Application.isPlaying) DontDestroyOnLoad(gameObject);
        }

        void Start()
        {
            RegisterNativeReceiver();
            PollNativePendingLaunch();
            PollNativePendingConfig();
            TryDispatchPending();
            TryDispatchPendingConfig();
        }

        void Update()
        {
            if (feedback != null && Time.realtimeSinceStartup >= feedbackUntil) ClearFeedback();
            if (pendingRequest != null)
            {
                TryDispatchPending();
            }
            if (pendingConfigRequest != null && !configSyncInFlight)
            {
                TryDispatchPendingConfig();
            }
        }

        void OnApplicationFocus(bool hasFocus)
        {
            if (!hasFocus) return;
            PollNativePendingLaunch();
            PollNativePendingConfig();
            TryDispatchPending();
            TryDispatchPendingConfig();
        }

        void OnApplicationPause(bool paused)
        {
            if (paused) return;
            PollNativePendingLaunch();
            PollNativePendingConfig();
            TryDispatchPending();
            TryDispatchPendingConfig();
        }

        void OnDestroy()
        {
            if (Instance == this)
            {
                prompt?.Dispose();
                prompt = null;
                ClearFeedback();
                UnregisterNativeReceiver();
                Instance = null;
            }
        }

        [UnityEngine.Scripting.Preserve]
        public void OnExternalLaunchJson(string json)
        {
            if (EnqueueLaunchJson(json))
            {
                TryDispatchPending();
            }
        }

        [UnityEngine.Scripting.Preserve]
        public void OnExternalConfigJson(string json)
        {
            if (EnqueueConfigJson(json))
            {
                TryDispatchPendingConfig();
            }
        }

        [UnityEngine.Scripting.Preserve]
        public void OnPairingKey(string key) => prompt?.HandleKey(key);

        void ClearFeedback()
        {
            feedback?.Dispose();
            feedback = null;
        }

        void ShowPairingFeedback(string message)
        {
            ClearFeedback();
            var eye = PlayerApp.GetPanoModeController()?.centerEyeAnchor;
            if (!eye) return;
            feedback = new PairingPrompt(this, eye, message);
            feedbackUntil = Time.realtimeSinceStartup + 3f;
        }

        void RegisterNativeReceiver()
        {
            if (Application.platform != RuntimePlatform.Android) return;
            try
            {
                using var cls = new AndroidJavaClass(ActivityClassName);
                cls.CallStatic("RegisterUnityReceiver", gameObject.name);
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[ExternalPlaybackBridge] RegisterUnityReceiver failed: {e.Message}");
            }
        }

        void UnregisterNativeReceiver()
        {
            if (Application.platform != RuntimePlatform.Android) return;
            try
            {
                using var cls = new AndroidJavaClass(ActivityClassName);
                cls.CallStatic("RegisterUnityReceiver", "");
            }
            catch (Exception) { }
        }

        void PollNativePendingLaunch()
        {
            if (Application.platform != RuntimePlatform.Android) return;
            try
            {
                using var cls = new AndroidJavaClass(ActivityClassName);
                string json = cls.CallStatic<string>("TakePendingLaunchJson");
                if (!string.IsNullOrWhiteSpace(json))
                {
                    EnqueueLaunchJson(json);
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[ExternalPlaybackBridge] TakePendingLaunchJson failed: {e.Message}");
            }
        }

        static void AcknowledgeNative(int deliveryId)
        {
            if (deliveryId <= 0 || Application.platform != RuntimePlatform.Android) return;
            try
            {
                using var cls = new AndroidJavaClass(ActivityClassName);
                cls.CallStatic("AcknowledgeLaunch", deliveryId);
            }
            catch (Exception) { }
        }

        static bool EnqueueLaunchJson(string json)
        {
            var req = ParseLaunchJson(json);
            if (req == null) return false;
            if (req.DeliveryId > 0 && req.DeliveryId <= lastHandledDeliveryId)
            {
                AcknowledgeNative(req.DeliveryId);
                return false;
            }
            pendingRequest = req;
            return true;
        }

        void TryDispatchPending()
        {
            if (LoungeHost.Busy) return;
            var req = pendingRequest;
            if (req == null) return;
            if (req.DeliveryId > 0 && req.DeliveryId <= lastHandledDeliveryId)
            {
                pendingRequest = null;
                AcknowledgeNative(req.DeliveryId);
                return;
            }
            var manager = PlayerApp.GetVideoPlayerManager();
            var plugin = MyVulkanSurfacePlugin.Instance;
            if (!manager || !plugin) return;

            pendingRequest = null;
            if (req.DeliveryId > 0) lastHandledDeliveryId = req.DeliveryId;
            AcknowledgeNative(req.DeliveryId);
            manager.PlayExternalLaunch(req);
        }

        public static ExternalLaunchRequest ParseLaunchJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            JObject root;
            try
            {
                root = JObject.Parse(json);
            }
            catch (Exception)
            {
                return null;
            }

            string videoUrl = ((string)root["videoUrl"] ?? (string)root["video_url"] ?? "").Trim();
            if (string.IsNullOrEmpty(videoUrl)) return null;

            long startPositionMs = (long?)root["startPositionMs"] ?? (long?)root["start_position_ms"] ?? (long?)root["position"] ?? 0L;
            if (startPositionMs < 0) startPositionMs = 0L;

            var req = new ExternalLaunchRequest
            {
                DeliveryId = (int?)root["deliveryId"] ?? 0,
                Action = (string)root["action"] ?? "",
                VideoUrl = videoUrl,
                AudioUrl = ((string)root["audioUrl"] ?? (string)root["audio_url"] ?? "").Trim(),
                Title = ((string)root["title"] ?? "").Trim(),
                MimeType = ((string)root["mimeType"] ?? (string)root["mime_type"] ?? "").Trim(),
                Seekable = (bool?)root["seekable"] ?? true,
                StartPositionMs = startPositionMs
            };

            ReadSanitizedHeaders(root["headers"] as JObject, req.Headers);
            ReadSanitizedHeaders(root["audioHeaders"] as JObject ?? root["audio_headers"] as JObject, req.AudioHeaders);
            bool? explicitAudioFlag = (bool?)root["hasExplicitAudioHeaders"] ?? (bool?)root["has_explicit_audio_headers"];
            req.HasExplicitAudioHeaders = explicitAudioFlag ?? (req.AudioHeaders.Count > 0);

            if (root["subtitles"] is JArray subs)
            {
                for (int i = 0; i < subs.Count; i++)
                {
                    if (subs[i] is JObject subObj)
                    {
                        string subUri = ((string)subObj["uri"] ?? (string)subObj["url"] ?? "").Trim();
                        if (string.IsNullOrEmpty(subUri)) continue;
                        var spec = new ExternalSubtitleSpec
                        {
                            Uri = subUri,
                            Label = ((string)subObj["label"] ?? (string)subObj["name"] ?? "").Trim(),
                            Language = ((string)subObj["language"] ?? (string)subObj["lang"] ?? "").Trim(),
                            MimeType = ((string)subObj["mimeType"] ?? (string)subObj["mime"] ?? "").Trim()
                        };
                        ReadSanitizedHeaders(subObj["headers"] as JObject, spec.Headers);
                        req.Subtitles.Add(spec);
                    }
                    else if (subs[i]?.Type == JTokenType.String)
                    {
                        string subUri = ((string)subs[i] ?? "").Trim();
                        if (!string.IsNullOrEmpty(subUri))
                            req.Subtitles.Add(new ExternalSubtitleSpec { Uri = subUri });
                    }
                }
            }

            return req;
        }

        static void ReadSanitizedHeaders(JObject src, Dictionary<string, string> dst)
        {
            if (src == null || dst == null) return;
            foreach (var prop in src.Properties())
            {
                string key = (prop.Name ?? "").Trim();
                if (PlaybackSourceDescriptor.IsForbiddenHeader(key)) continue;
                if (prop.Value == null || prop.Value.Type == JTokenType.Null) continue;
                string value = prop.Value.ToString().Replace("\r", "").Replace("\n", "").Replace("\0", "");
                dst[key] = value;
            }
        }

        void PollNativePendingConfig()
        {
            if (Application.platform != RuntimePlatform.Android) return;
            try
            {
                using var cls = new AndroidJavaClass(ActivityClassName);
                string json = cls.CallStatic<string>("TakePendingConfigJson");
                if (!string.IsNullOrWhiteSpace(json))
                {
                    EnqueueConfigJson(json);
                }
            }
            catch (Exception e)
            {
                Debug.LogWarning($"[ExternalPlaybackBridge] TakePendingConfigJson failed: {e.Message}");
            }
        }

        static void AcknowledgeNativeConfig(int deliveryId)
        {
            if (deliveryId <= 0 || Application.platform != RuntimePlatform.Android) return;
            try
            {
                using var cls = new AndroidJavaClass(ActivityClassName);
                cls.CallStatic("AcknowledgeConfig", deliveryId);
            }
            catch (Exception) { }
        }

        static bool EnqueueConfigJson(string json)
        {
            var req = ParseConfigJson(json);
            if (req == null)
            {
                // Never propagate invalid URI text or the pairing code to feedback.
                int delivery = 0;
                try { delivery = (int?)JObject.Parse(json)?["deliveryId"] ?? 0; }
                catch (Exception) { }
                req = new ExternalConfigRequest { DeliveryId = delivery, Invalid = true };
            }
            if (req.DeliveryId > 0 && req.DeliveryId <= lastHandledConfigDeliveryId)
            {
                AcknowledgeNativeConfig(req.DeliveryId);
                return false;
            }
            if (pendingConfigRequest == null || req.DeliveryId >= pendingConfigRequest.DeliveryId)
                pendingConfigRequest = req;
            return true;
        }

        void TryDispatchPendingConfig()
        {
            if (LoungeHost.Busy) return;
            var req = pendingConfigRequest;
            if (req == null || configSyncInFlight) return;
            if (req.DeliveryId > 0 && req.DeliveryId <= lastHandledConfigDeliveryId)
            {
                pendingConfigRequest = null;
                AcknowledgeNativeConfig(req.DeliveryId);
                return;
            }
            var network = PlayerApp.GetNetworkManager();
            if (!network || !PlayerApp.GetPanoModeController()?.centerEyeAnchor) return;

            pendingConfigRequest = null;
            if (req.DeliveryId > 0) lastHandledConfigDeliveryId = req.DeliveryId;
            AcknowledgeNativeConfig(req.DeliveryId);
            ClearFeedback();
            if (req.Invalid)
            {
                Debug.LogWarning("[Pairing] invalid_link");
                ShowPairingFeedback("配对链接无效，请在电脑上重新发起同步");
                return;
            }
            StartCoroutine(FetchAndApplyConfigRoutine(network, req));
        }

        IEnumerator FetchAndApplyConfigRoutine(NetworkManager network, ExternalConfigRequest req)
        {
            configSyncInFlight = true;
            try
            {
                using var webReq = UnityWebRequest.Get(req.Url);
                webReq.timeout = 8;
                webReq.redirectLimit = 0;
                webReq.SetRequestHeader("X-Pair-Token", req.Code);
                yield return webReq.SendWebRequest();

                if (webReq.result != UnityWebRequest.Result.Success || webReq.responseCode != 200)
                {
                    ShowPairingFeedback("无法连接电脑，或配对已过期");
                    yield break;
                }
                var packet = DesktopPairing.Parse(webReq.downloadHandler.text);
                if (packet == null)
                {
                    ShowPairingFeedback("电脑配对信息无效，请更新后重试");
                    yield break;
                }
                string decision = "allow";
                if (packet.NeedsConsent(network.Connections, IsLoopbackPairingUrl(req.Url), network.ExternalSources, network.CloudDrives, network.EmbyServers) && pendingConfigRequest == null)
                {
                    var eye = PlayerApp.GetPanoModeController().centerEyeAnchor;
                    prompt = new PairingPrompt(this, eye, packet.ConsentText(req.Url), req.DeliveryId);
                    double deadline = Time.realtimeSinceStartupAsDouble + 80;
                    while (prompt.Decision == null && pendingConfigRequest == null && Time.realtimeSinceStartupAsDouble < deadline)
                        yield return null;
                    decision = prompt.Decision ?? "cancelled";
                    prompt.Dispose();
                    prompt = null;
                }
                if (pendingConfigRequest != null) decision = "cancelled";
                if (decision == "allow") yield return packet.Apply(network);

                var ack = packet.Receipt(decision);
                Debug.Log("[Pairing] " + (string)ack["status"]);
                using var ackReq = new UnityWebRequest(BuildAckUrl(req.Url), UnityWebRequest.kHttpVerbPOST);
                ackReq.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(ack.ToString(Newtonsoft.Json.Formatting.None)));
                ackReq.downloadHandler = new DownloadHandlerBuffer();
                ackReq.timeout = 4;
                ackReq.redirectLimit = 0;
                ackReq.SetRequestHeader("Content-Type", "application/json");
                ackReq.SetRequestHeader("X-Pair-Token", req.Code);
                yield return ackReq.SendWebRequest();
                if (pendingConfigRequest == null)
                    ShowPairingFeedback(ackReq.result == UnityWebRequest.Result.Success
                        ? (string)ack["message"] : "回执发送失败，请在电脑上重新同步");
            }
            finally
            {
                prompt?.Dispose();
                prompt = null;
                configSyncInFlight = false;
            }
        }

        public static ExternalConfigRequest ParseConfigJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return null;
            try
            {
                var root = JObject.Parse(json);
                if (root["error"] != null || root["url"]?.Type != JTokenType.String || root["code"]?.Type != JTokenType.String)
                    return null;
                string url = (string)root["url"], code = (string)root["code"];
                if (!IsAllowedPairingUrl(url) || !System.Text.RegularExpressions.Regex.IsMatch(code, @"\A[A-Za-z0-9._~-]{1,256}\z"))
                    return null;
                int id = (int?)root["deliveryId"] ?? 0;
                return id > 0 ? new ExternalConfigRequest { DeliveryId = id, Url = url, Code = code } : null;
            }
            catch (Exception)
            {
                return null;
            }
        }

        public static bool IsAllowedPairingUrl(string rawUrl)
        {
            if (string.IsNullOrWhiteSpace(rawUrl) || rawUrl.Length > 512) return false;
            if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)) return false;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return false;
            if (!string.IsNullOrEmpty(uri.UserInfo) || uri.Port == 0 || uri.Query.Length > 0
                || uri.Fragment.Length > 0 || rawUrl.Contains("\\") || rawUrl.Contains("@")) return false;
            if (!string.Equals(uri.AbsolutePath, "/pair", StringComparison.Ordinal)) return false;
            string host = (uri.Host ?? "").ToLowerInvariant();
            if (host == "127.0.0.1" || host == "localhost") return true;
            string[] parts = host.Split('.');
            if (parts.Length != 4) return false;
            if (!int.TryParse(parts[0], out int a) || !int.TryParse(parts[1], out int b) ||
                !int.TryParse(parts[2], out int c) || !int.TryParse(parts[3], out int d))
                return false;
            if (a < 0 || a > 255 || b < 0 || b > 255 || c < 0 || c > 255 || d < 0 || d > 255)
                return false;
            return a == 10 || (a == 192 && b == 168) || (a == 172 && b >= 16 && b <= 31);
        }

        public static bool IsLoopbackPairingUrl(string rawUrl)
        {
            if (!IsAllowedPairingUrl(rawUrl) || !Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri)) return false;
            string host = (uri.Host ?? "").ToLowerInvariant();
            return host == "127.0.0.1" || host == "localhost";
        }

        static string BuildAckUrl(string pairUrl)
        {
            if (!Uri.TryCreate(pairUrl, UriKind.Absolute, out var uri)) return "";
            return uri.GetLeftPart(UriPartial.Authority) + "/ack";
        }
    }
}
